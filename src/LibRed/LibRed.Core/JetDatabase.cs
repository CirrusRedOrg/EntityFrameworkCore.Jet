using LibRed.Catalog;
using LibRed.Crypto;
using LibRed.Formats;
using LibRed.IO;
using LibRed.Pages;
using LibRed.Storage;

namespace LibRed;

/// <summary>
/// The public entry point to the Core layer: creates and opens Jet/ACE database files and
/// exposes its catalog and tables. This is what the SQL engine and ADO provider
/// build on; consumers wanting raw storage access start here.
/// </summary>
public sealed class JetDatabase : IDisposable
{
    private readonly PageChannel _channel;
    private bool _disposed;

    /// <summary>The channel this database reads and writes through — for the operations that act on the file
    /// as a whole rather than on its contents, such as changing the encryption.</summary>
    internal PageChannel Channel => _channel;

    private JetDatabase(PageChannel channel)
    {
        _channel = channel;

        // A writable open checks page 0's global map pointers now rather than at the first allocation: ACE marks
        // a file corrupt when one names a page past the end, and fails its first allocation when one names
        // anything but a usage map. A read-only open never allocates, so it reads such a file as ACE would.
        if (!channel.IsReadOnly)
            channel.Allocator.ValidateGlobalMaps();

        // Find MSysObjects via the page-0 bootstrap pointer: its page is also its own MSysObjects Id, but that row
        // can only be read once the table has been found.
        Catalog = new JetCatalog(channel, DefinitionPage);
    }

    /// <summary>The decoded database definition page (page 0) — re-read whenever the format version has moved
    /// under it: raised by DDL that needs a newer one, taken back down by a rollback, or raised by another handle,
    /// all of which <see cref="PageChannel.Format"/> already follows. A re-read decodes into a new instance and
    /// replaces the old one, so a reader on another thread never sees one half-decoded.</summary>
    public DatabaseDefinitionPage DefinitionPage
    {
        get
        {
            DatabaseDefinitionPage? page = _definitionPage;
            if (page is not null && page.JetVersion == (byte)_channel.Format.Version) return page;
            page = new DatabaseDefinitionPage();
            page.Read(_channel.ReadPage(0), _channel.Format);
            return _definitionPage = page;
        }
    }

    private DatabaseDefinitionPage? _definitionPage;

    /// <summary>The instant the database file was created, decoded from the obfuscated OLE
    /// timestamp on page 0 (see <see cref="DatabaseDefinitionPage.DatabaseCreationDate"/>).</summary>
    public DateTime CreationDate => DefinitionPage.DatabaseCreationDate;

    /// <summary>The database's ANSI code page (e.g. 1252, 1250), decoded from page 0.</summary>
    public int CodePage => DefinitionPage.CodePage;

    /// <summary>The database's default collation LCID (e.g. 1033 = en-US), decoded from page 0.</summary>
    public int DefaultCollationLcid => DefinitionPage.DefaultCollationLcid;

    /// <summary>The database default sort-order version (0 = the legacy compacted table, 1 = the Access-2010
    /// NLS order), from page 0.</summary>
    public byte DefaultCollationVersion => DefinitionPage.DefaultCollationVersion;

    /// <summary>The database default collation's sort id (page-0 <c>0x70</c>) — the LCID's high word, non-zero
    /// only for a Windows alternate sort order such as German Phone Book or Hungarian Technical.</summary>
    public byte DefaultCollationSortId => DefinitionPage.DefaultCollationSortId;

    /// <summary>The database's default text collating order — the LCID and sort-order version written into
    /// new columns. Read from the page-0 sort order, so a table created in a General (v1) database gets v1
    /// columns, as Access would create them.</summary>
    public Collation Collation => DefinitionPage.Collation;

    /// <summary>Reads and decodes the table definition (TDEF) page at <paramref name="pageNumber"/>.</summary>
    public TableDefinition ReadTableDefinition(int pageNumber)
    {
        var tdef = new TableDefinition { Names = Catalog.Names };
        tdef.Read(_channel, pageNumber);
        return tdef;
    }

    /// <summary>Reads and decodes the data page at <paramref name="pageNumber"/>.</summary>
    public DataPage ReadDataPage(int pageNumber)
    {
        var page = new DataPage();
        page.Read(_channel.ReadPage(pageNumber), _channel.Format);
        return page;
    }

    /// <summary>
    /// Creates a new, empty database at <paramref name="path"/> from scratch — no DAO/ADOX. Hand-builds the
    /// bootstrap for the given <paramref name="version"/> — Jet 4 (<c>0x01</c>, the Access 2000 /
    /// 2002-2003 <c>.mdb</c>) or any ACCDB version — (page 0, the page-1 free map, and the
    /// <c>MSysObjects</c>/<c>MSysACEs</c> TDEFs with their
    /// usage maps + self-registering catalog rows), then the file is a normal LibRed database: further tables
    /// are added through the ordinary writers. The file opens in the Access GUI: the <c>0xE00</c> user
    /// commit-byte table is seeded here, and Access adds the system tables it wants (MSysAccessStorage, the
    /// navigation-pane objects) itself — hand-creating those was tried and made things worse.
    /// </summary>
    /// <param name="path">Where the new file is written.</param>
    /// <param name="version">The format version byte to create it at.</param>
    /// <param name="collation">
    /// The database's default text collating order, written to page 0 and inherited by every column created
    /// in it. Defaults to General-Legacy (LCID 1033, version 0), which is what the engine writes; pass
    /// <see cref="Collation.General"/> for the order Access 2010+ offers as "General".
    /// <para>
    /// Any order <see cref="Collation.IsIndexKeyEncodable"/> accepts can be created — 422 configurations
    /// (410 at version 0, and the twelve orders that have a version-1 table), the
    /// two General orders, every locale in <c>JetLocaleTailoring</c> and the CJK orders, each verified by having ACE build an
    /// index in the created file and agree on the keys (<c>CreatedDatabaseCollationAccessTests</c>). It
    /// cannot be otherwise: the system-table indexes are built here, in this order, so creating a database
    /// REQUIRES encoding its collation. That is why a new locale is unavailable to this method until it is
    /// implemented, and why measuring one for the first time needs DAO to author the file.
    /// </para>
    /// </param>
    public static void Create(string path, byte version = 0x02, Collation? collation = null)
    {
        Collation sortOrder = collation ?? Collation.GeneralLegacy;

        // ACE 15 (0x04) can be read but never created: ACE REFUSES a file carrying the byte, an empty one
        // included, and restamping 0x14 to 0x03 opens the identical bytes
        // (Ace_refuses_the_0x04_version_byte_and_nothing_else_about_the_file). FromVersionByte still maps 0x04
        // onto the 0x03 layout, so reading one stays supported; only writing it is refused.
        if (version == (byte)JetVersion.Version15_2013)
            throw new NotSupportedException(
                $"Cannot create a database at {nameof(JetVersion.Version15_2013)} (version byte 0x04): it is not a "
                + $"valid format for a new database. Use {nameof(JetVersion.Version14_2010)}, the format Access 2013 "
                + "databases use. Existing 0x04 files can still be opened for reading.");

        JetFormatBase format = JetFormatBase.FromVersionByte(version);

        // Page 0 carries the ANSI code page of the order's language, as ACE writes it — not a fixed 1252.
        int codePage = JetCodePages.For(sortOrder) ?? throw new NotSupportedException(
            $"Cannot create a database in {sortOrder}: the code page ACE writes for it has not been measured.");

        // Jet 4 (0x01, the Access 2000 / 2002-2003 `.mdb`) and the ACCDB versions can both be created; the
        // identifier follows the version byte in DatabaseDefinitionPage.Build, so the pair is always consistent and the
        // file reopens. Jet 3 is rejected by FromVersionByte already — DAO cannot create one either
        // ("Could not find installable ISAM"), so there is nothing to compare against.
        //
        // A Jet 4 file needs no other difference: DAO's own dbVersion40 database contains exactly the same
        // four core system tables this method builds. Access adds MSysAccessStorage, the navigation-pane
        // tables and the MSysDb properties (AccessVersion, Build, ProjVer, …) when it first opens the file,
        // for a Jet 4 file just as for an ACCDB — measured by diffing a DAO-created Access 2000 database
        // before and after Access opened it.
        //
        // It adds AccessVersion **09.50** and MSysAccessStorage even to a Jet 4 file. The legacy
        // MSysAccessObjects store (08.50, and the only place the unmodelled 0x11 type appears) comes from
        // Access *creating* the database itself in the Access 2000 generation — a new file from its own New
        // dialog. So the generation is chosen at creation by Access, and a file created by anything else gets
        // the modern one when Access first opens it. Nothing a creator can or should reproduce: DAO does not,
        // and neither does this.
        // A page's number is where it lands as the file is generated, in ACE's order: page 0 (built last, once
        // the pages it points at have numbers), the global usage maps, the four core TDEFs, then their usage maps.
        // Page 0's bootstrap pointers record where they went, and that is how Access finds the catalog.
        var (pages, globalMapPage, objPage, acesPage, queriesPage, relPage) =
            JetCatalog.BuildBootstrap(format, sortOrder);

        // Created now, as Access would. The SIDs are worked out from the finished page 0 — its creation date,
        // collation and empty password field all feed the keystream — so nothing in it may change after this.
        // A database has no MSysAccounts or MSysGroups — those live in a workgroup file — so their pointers are zero.
        byte[] page0 = pages[0] = DatabaseDefinitionPage.Build(version, format.IsAccdb, codePage, sortOrder,
            DateTime.Now.ToOADate(), globalMapPage, objPage, acesPage, queriesPage, relPage,
            accountsPage: 0, groupsPage: 0);
        // The account SIDs as this file stores them: page 0 determines the keystream (page-00 §2.3).
        byte[] sidUsers = SidKeystream.MaskAccount(page0, SidKeystream.UsersAccount, format);
        byte[] sidAdmin = SidKeystream.MaskAccount(page0, SidKeystream.AdminAccount, format);
        byte[] sidEngine = SidKeystream.MaskAccount(page0, SidKeystream.EngineAccount, format);
        byte[] sidCreator = SidKeystream.MaskAccount(page0, SidKeystream.CreatorAccount, format);

        // Creation is an explicit create-new operation. FileMode.Create would silently truncate an existing
        // database before any of the format bootstrap work could validate or fail.
        using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            foreach (byte[]? p in pages) fs.Write(p!, 0, format.PageSize);

        // Reopen through the normal stack and self-register the four core tables, so the catalog then finds
        // them and every other table can go through SchemaEditor.
        using var db = JetDatabase.Open(path, readOnly: false);
        JetCatalog.InitializeBootstrap(db, sidUsers, sidAdmin, sidEngine, sidCreator);
    }

    /// <summary>Opens a database file (read-only by default). For a password-encrypted ACCDB, supply
    /// <paramref name="password"/>; writable opens encrypt modified pages again before publishing them.</summary>
    /// <remarks><c>exclusive</c> takes the file for this database alone, as ACE's <c>Mode=Share Exclusive</c>
    /// does: the open fails while anything else holds it, and nothing else can open it until this one closes.
    /// With <paramref name="readOnly"/> it keeps out writers alone, as ACE's <c>Mode=Share Deny Write</c> does.
    /// Changing the password or the page encoding needs such a database, because it rewrites the whole
    /// file — see <see cref="Crypto.DatabaseEncryption"/>.</remarks>
    public static JetDatabase Open(string path, bool readOnly = true, string? password = null, bool exclusive = false)
    {
        // Coordinate page access between every handle open on this file (EF holds several connections on one
        // .accdb): readers share a page, a writer excludes them. PageChannel shares one per-path manager
        // (refcounted, freed on the last close). Process-local for now; the file-based managers replace it.
        var channel = PageChannel.Open(path, readOnly, password, locks: null, exclusive);
        try
        {
            return new JetDatabase(channel);
        }
        catch
        {
            // PageChannel.Open owns the file handle and shared cache lease. Ownership transfers
            // to JetDatabase only after its page-0/catalog initialization has completed.
            channel.Dispose();
            throw;
        }
    }

    /// <summary>The resolved on-disk format/version of the database.</summary>
    public JetFormatBase Format => _channel.Format;

    /// <summary>
    /// Raises the database's format version to <paramref name="minimum"/> if it is below it, and reports
    /// whether it moved. Writing nothing when the file already qualifies, so callers can call it
    /// unconditionally.
    /// </summary>
    /// <remarks>
    /// The same raise DDL makes for a column type the file is too old for (<c>SchemaEditor.RaiseFormatFor</c>,
    /// docs/format/page-00-database.md), for a caller that wants the file at a version outright.
    /// <para>The upgrade is one-way and there is no downgrade: a raised file cannot be opened by an Access
    /// older than the new format.</para>
    /// <para>It joins the caller's transaction, so it commits with the statement that needed it and is undone
    /// with a statement that fails.</para>
    /// </remarks>
    public bool EnsureFormatAtLeast(JetVersion minimum) => _channel.RaiseFormatVersion((byte)minimum);

    /// <summary>Whether a transaction is currently open.</summary>
    public bool InTransaction => _channel.InTransaction;

    /// <summary>Runs a logical read without allowing a concurrent multi-page commit to publish halfway through.
    /// Shared — reads on this file run concurrently with each other.</summary>
    public T ReadConsistent<T>(Func<T> action) => _channel.ReadConsistent(action);

    /// <summary>Runs a logical write with every other reader and writer on this file excluded, so a reader
    /// never observes it half-published. Writing statements must use this rather than
    /// <see cref="ReadConsistent{T}"/>: the shared scope cannot be upgraded.</summary>
    public T WriteExclusive<T>(Func<T> action) => _channel.WriteExclusive(action);

    /// <summary>Begins a page-level transaction; writes are undoable until <see cref="Commit"/>.</summary>
    public void BeginTransaction() => _channel.BeginTransaction();

    /// <summary>Commits the current transaction (writes are already on disk). <paramref name="flush"/> hands the
    /// writes to the OS before returning, for an explicit user commit; an implicit per-statement autocommit passes
    /// false. Neither forces them to disk, as ACE doesn't.</summary>
    public void Commit(bool flush = true) => _channel.CommitTransaction(flush);

    /// <summary>
    /// Rolls the current transaction back, restoring every touched page and dropping any pages the
    /// transaction allocated. <paramref name="failed"/> says a statement failed, rather than a ROLLBACK asked
    /// for it: ACE keeps the table counters a failed statement left.
    /// </summary>
    public void Rollback(bool failed = false)
    {
        if (!_channel.InTransaction) return;
        _channel.RollbackTransaction(failed);
    }

    /// <inheritdoc cref="IO.PageChannel.AcceptCounters"/>
    public void AcceptCounters() => _channel.AcceptCounters();

    /// <summary>Opens a savepoint within the current transaction (used to make a single statement atomic
    /// inside a larger user transaction). Requires a transaction to be open.</summary>
    public Savepoint CreateSavepoint() => _channel.CreateSavepoint();

    /// <summary>Rolls back to <paramref name="savepoint"/>, undoing writes made since it was created; the
    /// transaction (and savepoint) stay open. <paramref name="failed"/> as for <see cref="Rollback"/>.</summary>
    public void RollbackToSavepoint(Savepoint savepoint, bool failed = false) => _channel.RollbackToSavepoint(savepoint, failed);

    /// <summary>Releases <paramref name="savepoint"/>, merging its writes into the enclosing scope.</summary>
    public void ReleaseSavepoint(Savepoint savepoint) => _channel.ReleaseSavepoint(savepoint);

    /// <inheritdoc cref="PageChannel.DependOn"/>
    public void DependOn(Func<bool> stillHolds, string violation, object? key = null) =>
        _channel.DependOn(stillHolds, violation, key);

    // --- nested transactions (shared by the ADO API and SQL BEGIN/COMMIT/ROLLBACK) ---
    // One physical transaction; nesting maps onto the savepoint stack. The depth counts every open level, so a
    // COMMIT/ROLLBACK at the innermost level releases/rolls back just that level and the outermost commits or
    // rolls back the whole transaction — Jet/DAO nested semantics. See docs/design/transactions.md §4.
    private int _txnDepth;
    private readonly Stack<Savepoint> _nestedSavepoints = new();

    /// <summary>Current transaction nesting depth (0 = none). Shared authority for both front doors.</summary>
    public int TransactionDepth => _txnDepth;

    /// <summary>Opens a transaction level: the outermost begins the real transaction, an inner one pushes a
    /// savepoint.</summary>
    public void BeginNested()
    {
        if (_txnDepth == 0) BeginTransaction();
        else _nestedSavepoints.Push(CreateSavepoint());
        _txnDepth++;
    }

    /// <summary>Commits the innermost level: the outermost commits the transaction, an inner one releases its
    /// savepoint (merging into the enclosing level).</summary>
    public void CommitNested()
    {
        if (_txnDepth == 0) throw new InvalidOperationException("No transaction is in progress.");
        if (_txnDepth == 1) Commit();
        else ReleaseSavepoint(_nestedSavepoints.Pop());
        _txnDepth--;
    }

    /// <summary>Rolls back the entire transaction regardless of nesting depth (all levels at once) and resets the
    /// controller — used when a connection closes with a transaction still open, so its writes don't leak.</summary>
    public void RollbackAll()
    {
        if (_txnDepth == 0) return;
        Rollback(); // a full rollback restores every frame's before-images
        _txnDepth = 0;
        _nestedSavepoints.Clear();
    }

    /// <summary>Rolls back the innermost level: the outermost rolls back the whole transaction, an inner one
    /// rolls back to (and closes) its savepoint.</summary>
    public void RollbackNested()
    {
        if (_txnDepth == 0) throw new InvalidOperationException("No transaction is in progress.");
        if (_txnDepth == 1)
        {
            Rollback();
        }
        else
        {
            Savepoint sp = _nestedSavepoints.Pop();
            RollbackToSavepoint(sp); // undo this level's writes
            ReleaseSavepoint(sp);    // then drop the (now empty) level, returning to the parent
        }
        _txnDepth--;
    }

    /// <summary>The system catalog, used to enumerate and resolve tables.</summary>
    public JetCatalog Catalog { get; }

    /// <summary>
    /// The values a complex (multi-value / attachment) column holds for one record — the rows of the column's
    /// flat table whose owner link is <paramref name="complexId"/>, which is the Int32 that record's row
    /// carries in the column itself.
    /// </summary>
    /// <remarks>An <b>empty result is ordinary</b>, not an error: the id is allocated when the row is created,
    /// so a record that never had a value still has one. Each returned array is positional over
    /// <see cref="ComplexColumn.ValueColumns"/>. For an attachment column, pass the <c>FileData</c> value to
    /// <see cref="ComplexAttachment.Unwrap"/> to get the file itself.</remarks>
    /// <returns>One array per value, in the flat table's row order.</returns>
    public IReadOnlyList<object?[]> ReadComplexValues(ComplexColumn column, int complexId)
    {
        ArgumentNullException.ThrowIfNull(column);
        // Seeked by the owner link, whose index is what identifies the link column in the first place (see
        // JetCatalog), so no other record's values are read to find this one's.
        int link = column.OwnerLink.Index;
        return [.. OpenTable(column.FlatTable.Name)
            .RowsWithKey([link], [complexId], row => row[link] is { } owner
                && Convert.ToInt32(owner, System.Globalization.CultureInfo.InvariantCulture) == complexId)
            .Select(r => (object?[])[.. column.ValueColumns.Select(c => r.Values[c.Index])])];
    }

    /// <summary>
    /// Adds one value to a complex column for the record <paramref name="complexId"/> names —
    /// a row in the column's flat table, linked back by that id.
    /// </summary>
    /// <param name="column">The complex column to add to.</param>
    /// <param name="complexId">The owning record's complex id, as its row carries it in the column.</param>
    /// <param name="value">The value's columns, positional over <see cref="ComplexColumn.ValueColumns"/> —
    /// the same shape <see cref="ReadComplexValues(ComplexColumn, int)"/> returns.</param>
    /// <remarks>
    /// The per-value id fills itself: it is an ordinary AutoNumber on the flat table, so the insert draws it
    /// from that table's own counter. The record's <c>0x1C</c> high-water is <b>not</b> touched — that counts
    /// records, not values (verified: adding three attachments to an existing row left it unchanged).
    /// <para>A record may not hold the same value twice — ACE enforces the flat table's
    /// <c>IdxFKPrimaryScalar</c> over <c>[ownerLink + Value/FileName]</c> and refuses the duplicate. LibRed
    /// enforces it through the same unique index, so the insert is rejected here too.</para>
    /// </remarks>
    public void AddComplexValue(ComplexColumn column, int complexId, params object?[] value)
    {
        ArgumentNullException.ThrowIfNull(column);
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length != column.ValueColumns.Count)
            throw new ArgumentException(
                $"'{column.OwnerTable.Name}.{column.ColumnName}' takes {column.ValueColumns.Count} value column(s), "
                + $"not {value.Length}.", nameof(value));

        Storage.Table flat = OpenTable(column.FlatTable.Name);
        var row = new object?[column.FlatTable.Columns.Count];
        row[column.OwnerLink.Index] = complexId;   // the value id is left null for the AutoNumber to fill
        for (int i = 0; i < value.Length; i++) row[column.ValueColumns[i].Index] = value[i];
        flat.Insert(row);
    }

    /// <summary>
    /// Attaches a file to an attachment column: stores <paramref name="content"/> under
    /// <paramref name="fileName"/> for the record <paramref name="complexId"/> names.
    /// </summary>
    /// <remarks>
    /// <para>Fills the columns as Access does — <c>FileName</c> whole, <c>FileType</c> the extension without
    /// its dot, <c>FileData</c> the packed payload, and <c>FileFlags</c>/<c>FileURL</c>/<c>FileTimeStamp</c>
    /// null, which is what ACE leaves on every attachment measured. A file whose name a record already holds
    /// is rejected — that one is the <b>engine's</b> rule, enforced by the flat table's unique index, and ACE
    /// refuses it too.</para>
    /// <para>The rest of what Access imposes on an attachment is <b>policy, not capability</b>: which
    /// extensions it deflates, its 256 MB per file (the format holds four times that), its name length and
    /// character rules, and the file types ACE refuses to attach — through DAO as well as in Access. The defaults
    /// here follow ACE, because a file Access cannot open is rarely what a caller wants — but
    /// <paramref name="compress"/> and <paramref name="enforceAccessLimits"/> exist so the choice is the caller's.</para>
    /// </remarks>
    /// <param name="column">The attachment column to add to.</param>
    /// <param name="complexId">The owning record's complex id, as its row carries it in the column.</param>
    /// <param name="fileName">The file's name, stored whole in <c>FileName</c>.</param>
    /// <param name="content">The file's bytes.</param>
    /// <param name="compress">Force the stored form, or <see langword="null"/> to follow Access's convention
    /// for the extension. Both forms are valid on disk and ACE reads either.</param>
    /// <param name="enforceAccessLimits">Apply Access's size and naming limits and ACE's blocked file types
    /// (<see cref="ComplexAttachment.ValidateAccessLimits"/>). Off writes what the format permits.</param>
    public void AddAttachment(
        ComplexColumn column, int complexId, string fileName, byte[] content,
        bool? compress = null, bool enforceAccessLimits = true)
    {
        ArgumentNullException.ThrowIfNull(column);
        ArgumentException.ThrowIfNullOrEmpty(fileName);
        ArgumentNullException.ThrowIfNull(content);
        if (!column.IsAttachment)
            throw new InvalidOperationException(
                $"'{column.OwnerTable.Name}.{column.ColumnName}' is not an attachment column.");
        if (enforceAccessLimits) ComplexAttachment.ValidateAccessLimits(fileName, content);

        string extension = Path.GetExtension(fileName).TrimStart('.');
        var value = new object?[column.ValueColumns.Count];
        for (int i = 0; i < value.Length; i++)
            value[i] = column.ValueColumns[i].Name switch
            {
                "FileName" => fileName,
                "FileType" => extension,
                "FileData" => ComplexAttachment.Pack(extension, content, compress),
                _ => null,
            };
        AddComplexValue(column, complexId, value);
    }

    /// <summary>The values a complex column holds for one record, by table and column name. Throws when
    /// <paramref name="column"/> of <paramref name="table"/> is not a complex column.</summary>
    public IReadOnlyList<object?[]> ReadComplexValues(string table, string column, int complexId) =>
        ReadComplexValues(
            Catalog.FindComplexColumn(table, column)
            ?? throw new InvalidOperationException($"'{table}.{column}' is not a complex column."),
            complexId);

    /// <summary>
    /// Creates a new table and registers it in the catalog. An optional primary key creates a
    /// unique index over the named columns. The database must have been opened writable; the
    /// table is usable immediately for inserts and scans.
    /// </summary>
    public void CreateTable(
        string name,
        IReadOnlyList<ColumnSpec> columns,
        IReadOnlyList<string>? primaryKey = null,
        IReadOnlyList<RelationshipSpec>? relationships = null,
        IReadOnlyList<UniqueIndexSpec>? uniqueConstraints = null,
        IReadOnlyList<(string Column, string DefaultSql)>? columnDefaults = null,
        IReadOnlyList<(string Name, string Expression, IReadOnlyList<(string Table, IReadOnlyList<string> Columns)> Reads, int DeclaredAfter)>? checkConstraints = null,
        string? primaryKeyName = null,
        int primaryKeyDeclaredAfter = 0,
        TableType tableType = TableType.User)
    {
        ValidateCalculated(name, columns, [.. columns.Select(c => (c.Name, c.CalculatedResultType ?? c.Type))]);
        new Catalog.SchemaEditor(_channel, Catalog, Collation)
            .Create(name, columns, primaryKey, relationships, uniqueConstraints, columnDefaults, checkConstraints,
                primaryKeyName, primaryKeyDeclaredAfter, tableType);
        Catalog.Invalidate();
    }

    /// <inheritdoc cref="PageChannel.RefuseIfReadOnly"/>
    public void RefuseIfReadOnly(ReadOnlyWrite write, string? objectName = null) => _channel.RefuseIfReadOnly(write, objectName);

    /// <summary>
    /// Adds an index to an existing table — the CREATE INDEX statement, back-filled from the table's rows.
    /// WITH PRIMARY makes it the primary key; WITH DISALLOW NULL marks it required.
    /// </summary>
    public void CreateIndex(string table, string index, IReadOnlyList<(string Column, bool Descending)> columns,
        bool isUnique = false, bool isPrimary = false, bool disallowNull = false, bool ignoreNulls = false)
    {
        new Catalog.SchemaEditor(_channel, Catalog, Collation).AddIndex(table, index, columns, isUnique, isPrimary, disallowNull, ignoreNulls);
        Catalog.Invalidate();
    }

    /// <summary>Adds a foreign key (relationship) to an existing table — ALTER TABLE ADD CONSTRAINT …
    /// FOREIGN KEY. Writes the child backing index, the parent's incoming block and MSysRelationships.</summary>
    public void AddForeignKey(string childTable, RelationshipSpec relationship)
    {
        new Catalog.SchemaEditor(_channel, Catalog, Collation).AddForeignKey(childTable, relationship);
        Catalog.Invalidate();
    }

    /// <summary>Whether every row of <paramref name="relationship"/>'s child table has its parent — the condition
    /// <see cref="AddForeignKey"/> refuses a relationship over.</summary>
    public bool ExistingRowsHaveParents(ForeignKey relationship)
    {
        ArgumentNullException.ThrowIfNull(relationship);
        return new Catalog.SchemaEditor(_channel, Catalog, Collation)
            .ExistingRowsHaveParents(relationship.Table, relationship.ReferencedTable, relationship.Columns);
    }

    /// <summary>Adds a table-level CHECK constraint to an existing table — ALTER TABLE ADD CONSTRAINT … CHECK.
    /// Merges into the table's LvProp CheckConstraints property; the engine enforces it on insert/update.
    /// <paramref name="reads"/> — the tables and columns the expression reads — go into the MSysObjects object ACE
    /// records a check with.</summary>
    public void AddCheckConstraint(string table, string name, string expression,
        IReadOnlyList<(string Table, IReadOnlyList<string> Columns)> reads)
    {
        new Catalog.SchemaEditor(_channel, Catalog, Collation).AddCheckConstraint(table, name, expression, reads);
        Catalog.Invalidate();
    }

    /// <summary>Drops a named table-level CHECK constraint — ALTER TABLE … DROP CONSTRAINT. Removes it from the
    /// LvProp CheckConstraints property. Returns false if no CHECK of that name exists.</summary>
    public bool DropCheckConstraint(string table, string name)
    {
        bool dropped = new Catalog.SchemaEditor(_channel, Catalog, Collation).DropCheckConstraint(table, name);
        if (dropped) Catalog.Invalidate();
        return dropped;
    }

    /// <summary>Changes a column's declared type — ALTER TABLE … ALTER COLUMN. Any type or length change, a text
    /// column's length included, is <see cref="AlterColumnTypeInPlace"/>.</summary>
    public void AlterColumn(string table, string column, ColumnSpec newSpec)
    {
        new Catalog.SchemaEditor(_channel, Catalog, Collation).AlterColumn(table, column, newSpec);
        Catalog.Invalidate();
    }

    /// <summary>Full in-place column type change, byte-for-byte like ACE for every shape (fixed/variable columns
    /// and targets, fixed↔variable, indexed targets, and a Memo/OLE source or target): TDEF edit + row re-lay
    /// preserving the dead old slot + a rebuild of the indexes over the column.</summary>
    public void AlterColumnTypeInPlace(string table, string column, ColumnSpec newSpec)
    {
        new Catalog.SchemaEditor(_channel, Catalog, Collation).AlterColumnTypeInPlace(table, column, newSpec);
        Catalog.Invalidate();
    }

    /// <summary>Sets a column's DEFAULT — ALTER TABLE … ALTER COLUMN … DEFAULT. Replaces the column's
    /// DefaultValue in the LvProp blob; the engine applies it on an omit-insert.</summary>
    public void SetColumnDefault(string table, string column, string defaultSql)
    {
        new Catalog.SchemaEditor(_channel, Catalog, Collation).SetColumnDefault(table, column, defaultSql);
        Catalog.Invalidate();
    }

    /// <summary>Removes a column's DEFAULT — ALTER TABLE … ALTER COLUMN … DROP DEFAULT. Drops only the
    /// DefaultValue property from the LvProp blob; the column's type and Required (NOT NULL) are left intact
    /// (ACE-verified). A no-op if the column had no default.</summary>
    public void DropColumnDefault(string table, string column)
    {
        new Catalog.SchemaEditor(_channel, Catalog, Collation).DropColumnDefault(table, column);
        Catalog.Invalidate();
    }

    /// <summary>Sets or clears a column's Required (NOT NULL) property — ALTER TABLE … ALTER COLUMN … NOT NULL /
    /// NULL. Sets the <c>Required</c> LvProp property to <paramref name="required"/> — adding it to make a column
    /// required, setting a present one to 0 as DAO's <c>Field.Required = False</c> does to make it nullable; the
    /// engine enforces it on insert and ACE reads it byte-faithfully (verified).</summary>
    public void SetColumnRequired(string table, string column, bool required)
    {
        new Catalog.SchemaEditor(_channel, Catalog, Collation).SetColumnRequired(table, column, required);
        Catalog.Invalidate();
    }

    /// <summary>Drops a named FOREIGN KEY constraint from a table — ALTER TABLE … DROP CONSTRAINT. Returns
    /// false if no such relationship exists (e.g. the name is a primary-key/unique index, not yet handled).</summary>
    public bool DropConstraint(string childTable, string name) =>
        new Catalog.SchemaEditor(_channel, Catalog, Collation).DropConstraint(childTable, name);

    /// <summary>Renames a table — ALTER TABLE … RENAME TO. Updates MSysObjects.Name and repoints the by-name
    /// table references in MSysRelationships; indexes and stored queries are left alone, matching ACE. Returns
    /// false if the table doesn't exist; throws if the new name is taken.</summary>
    public bool RenameTable(string oldName, string newName)
    {
        bool renamed = new Catalog.SchemaEditor(_channel, Catalog, Collation).RenameTable(oldName, newName);
        if (renamed) Catalog.Invalidate();
        return renamed;
    }

    /// <summary>Renames a column — ALTER TABLE … RENAME COLUMN … TO. Rewrites the name in the TDEF, repoints
    /// MSysRelationships' by-name column references, and re-owns the column's LvProp properties so it keeps its
    /// DEFAULT. Returns false if the column doesn't exist; throws if the new name is taken on that table.</summary>
    public bool RenameColumn(string table, string oldName, string newName)
    {
        bool renamed = new Catalog.SchemaEditor(_channel, Catalog, Collation).RenameColumn(table, oldName, newName);
        if (renamed) Catalog.Invalidate();
        return renamed;
    }

    /// <summary>Renames an index — ALTER TABLE … RENAME INDEX … TO, as DAO's Index.Name does. Returns false if the
    /// index doesn't exist; throws for the index a relationship created, or a name another index has.</summary>
    public bool RenameIndex(string table, string oldName, string newName)
    {
        bool renamed = new Catalog.SchemaEditor(_channel, Catalog, Collation).RenameIndex(table, oldName, newName);
        if (renamed) Catalog.Invalidate();
        return renamed;
    }

    /// <summary>Drops a column — ALTER TABLE … DROP COLUMN. A metadata-only TDEF edit (survivors and rows are
    /// untouched), except that a memo/OLE column's long-value usage maps are retired with it, as ACE does.
    /// Returns false if the column doesn't exist; throws for an indexed/keyed column (drop the index first).</summary>
    public bool DropColumn(string table, string column) =>
        new Catalog.SchemaEditor(_channel, Catalog, Collation).DropColumn(table, column);

    /// <summary>Adds a column — ALTER TABLE … ADD COLUMN. Appends the descriptor/name and bumps the counts;
    /// existing rows read it as NULL, except that a calculated column is computed for them. A memo/OLE column gets
    /// its long-value usage maps at the same time. Returns false if the column already exists.</summary>
    public bool AddColumn(string table, Catalog.ColumnSpec column, string? defaultValue = null)
    {
        if (column.CalculatedExpression is null)
            return new Catalog.SchemaEditor(_channel, Catalog, Collation).AddColumn(table, column, defaultValue);

        // An added column can read the ones already there, and itself is now among them.
        Catalog.TableDefinition definition = OpenTable(table).Definition;
        ValidateCalculated(definition.Name, [column],
            [.. definition.Columns.Select(c => (c.Name, c.ReportedType)), (column.Name, column.Type)]);

        // One unit, so a row the expression fails on takes the column back out with it.
        bool ownTransaction = !_channel.InTransaction;
        if (ownTransaction) BeginTransaction();
        try
        {
            bool added = new Catalog.SchemaEditor(_channel, Catalog, Collation).AddColumn(table, column, defaultValue);
            if (added)
            {
                // ACE computes the column for the rows already there. An UPDATE that changes nothing recomputes it:
                // a row written before the column existed has no cached result to keep.
                Catalog.Invalidate();
                Table rows = OpenTable(table);
                foreach ((RowId id, object?[] values) in rows.Rows().WithIds().ToList())
                    rows.Update(id, values, new HashSet<int>());
            }
            if (ownTransaction) Commit(flush: false);
            return added;
        }
        catch when (ownTransaction)
        {
            Rollback();
            Catalog.Invalidate();
            throw;
        }
    }


    /// <summary>Validates every calculated column in <paramref name="columns"/> of <paramref name="table"/> against
    /// <paramref name="visible"/> before any of it is written. Runs first because the failure it prevents is
    /// unrecoverable in place: a column whose expression ACE rejects cannot be read or populated at all.</summary>
    private void ValidateCalculated(string table,
        IReadOnlyList<Catalog.ColumnSpec> columns, IReadOnlyCollection<(string Name, Catalog.JetDataType Type)> visible)
    {
        var calculated = new List<(string, Storage.Calculated.CalcNode)>();
        foreach (Catalog.ColumnSpec column in columns)
            if (column.CalculatedExpression is { } expression)
                calculated.Add((column.Name, Storage.Calculated.CalculatedExpression.ParseValidated(
                    expression, visible, column.Name, column.CalculatedResultType ?? column.Type, table, Catalog.Names)));
        Storage.Calculated.CalculatedExpression.RefuseCycle(calculated, Catalog.Names);
    }

    /// <summary>Drops an index — DROP INDEX … ON table. Removes its TDEF blocks and frees its B-tree root.
    /// Returns false if the index doesn't exist; throws if it backs a relationship.</summary>
    public bool DropIndex(string table, string index) =>
        new Catalog.SchemaEditor(_channel, Catalog, Collation).DropIndex(table, index);

    /// <summary>Drops a table — DROP TABLE. Removes its MSysObjects + MSysACEs rows and frees its pages.
    /// Returns false if the table doesn't exist; throws if it is in a relationship.</summary>
    public bool DropTable(string table) =>
        new Catalog.SchemaEditor(_channel, Catalog, Collation).DropTable(table);

    /// <summary>Drops a view or stored procedure — DROP VIEW / DROP PROCEDURE (interchangeable, both target a
    /// type-5 query object). Removes its MSysObjects + MSysQueries + MSysACEs rows. Returns false if absent.</summary>
    public bool DropQueryObject(string name) =>
        new Catalog.SchemaEditor(_channel, Catalog, Collation).DropQueryObject(name);

    /// <summary>Creates a view (a stored SELECT query) — the CREATE VIEW statement. Written the way Access
    /// does: an MSysObjects type-5 row plus the query decomposed into MSysQueries rows.</summary>
    public void CreateView(string name, ViewSpec spec)
    {
        Catalog.CreateView(name, spec);
        Catalog.Invalidate();
    }

    /// <summary>Creates a stored action query — a data-definition (CREATE/DROP TABLE) or append (INSERT)
    /// query, as CREATE PROCEDURE persists them. Written byte-faithfully the way Access does.</summary>
    public void CreateActionQuery(string name, ActionQuerySpec spec)
    {
        Catalog.CreateActionQuery(name, spec);
        Catalog.Invalidate();
    }

    /// <summary>Every <c>MSysNameMap</c> row — Access's Name AutoCorrect map, one row per object it tracks — with
    /// its map decoded; empty when the file has no such table. The engine never maintains these: a row reflects
    /// the names as Access last saw them (docs/format/system-catalog.md §11).</summary>
    public IReadOnlyList<NameMap.CatalogRow> ReadNameMaps() =>
        new Catalog.SchemaEditor(_channel, Catalog, Collation).ReadNameMapRows();

    /// <summary>Replaces the map of the <c>MSysNameMap</c> row for the object whose <c>GUID</c> property is
    /// <paramref name="objectGuid"/> — and the row's name when <paramref name="name"/> is given. Returns false
    /// when there is no such row; one is never added.</summary>
    public bool UpdateNameMap(Guid objectGuid, NameMap map, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(map);
        return new Catalog.SchemaEditor(_channel, Catalog, Collation).WriteNameMapRow(objectGuid, map, name);
    }

    /// <summary>The <c>NameMap</c> property — the object's own copy of its Name AutoCorrect map — of the object
    /// with this name and type — a table, a linked table, a form or a report; null when it has none. Throws when
    /// there is no such object.</summary>
    public NameMap? ReadNameMapProperty(string objectName, Formats.ObjectType objectType) =>
        new Catalog.SchemaEditor(_channel, Catalog, Collation).ReadNameMapProperty(objectName, objectType);

    /// <summary>Sets the object's <c>NameMap</c> property, or removes it when <paramref name="map"/> is null,
    /// leaving every other property as it was. Throws when there is no such object.</summary>
    public void UpdateNameMapProperty(string objectName, Formats.ObjectType objectType, NameMap? map)
    {
        new Catalog.SchemaEditor(_channel, Catalog, Collation).WriteNameMapProperty(objectName, objectType, map);
        Catalog.Invalidate();
    }

    /// <summary>Opens a table directly from its TDEF page, bypassing the catalog — used during database
    /// creation to seed the system tables before they self-register in <c>MSysObjects</c>.</summary>
    internal Storage.Table OpenTableAt(int tdefPage, string name, bool isSystem = true) =>
        new(_channel, Catalog.ReadTableDefinition(tdefPage, name, isSystem, out _), Catalog, databaseCollation: null);

    /// <summary>The other database files this one's statements reached through an IN externaldatabase clause, by
    /// <see cref="FileIdentity.Key"/>: one handle each, writable once anything has written there. Every handle opened
    /// stays open until this one closes, a replaced read-only one too — a query's rows are read lazily, after the
    /// statement that named the file returns.</summary>
    private readonly Dictionary<string, JetDatabase> _external = [];
    private readonly List<JetDatabase> _externalOpened = [];

    /// <summary>
    /// The database at <paramref name="path"/>, as a statement on this one reaches it through an IN externaldatabase
    /// clause: opened on first use and kept for as long as this one is open, writable when <paramref name="writable"/>.
    /// A relative path is taken from the process's current directory, and a missing file is refused with ACE's
    /// message (both verified vs ACE). The file this database is itself is this database.
    /// </summary>
    public JetDatabase External(string path, string? password, bool writable)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string key = FileIdentity.Key(path);
        if (key == FileIdentity.Key(_channel.Path))
            return this;
        if (!File.Exists(path))
            throw new FileNotFoundException(
                $"'{path}' is not a valid path. Make sure that the path name is spelled correctly and that you are "
                + "connected to the server on which the file resides.", path);

        lock (_external)
        {
            if (_external.TryGetValue(key, out JetDatabase? database) && (!writable || !database._channel.IsReadOnly))
                return database;
            _external[key] = database = Open(path, readOnly: !writable, password);
            _externalOpened.Add(database);
            return database;
        }
    }

    /// <summary>Opens a table by name for row access. A missing one is refused with ACE's message for a table a
    /// statement reads — the one DAO's <c>OpenRecordset</c> gives too (verified).</summary>
    public Table OpenTable(string name)
    {
        TableDefinition def = Catalog.FindTable(name)
            ?? throw new ArgumentException(
                $"The Microsoft Access database engine cannot find the input table or query '{name}'. Make sure it "
                + "exists and that its name is spelled correctly.", nameof(name));
        return new Table(_channel, def, Catalog, Collation);
    }

    /// <summary>Closes the database. A writable handle first returns the pages it released to the global free
    /// map, as ACE does only at close (docs/format/page-05-usage-maps.md §9.1). A transaction still open is
    /// discarded, as it would be by the close anyway, so the pages it released stay unreleased.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_external)
        {
            foreach (JetDatabase external in _externalOpened)
                external.Dispose();
            _externalOpened.Clear();
            _external.Clear();
        }
        try
        {
            if (!_channel.IsReadOnly)
            {
                _channel.RollbackTransaction();
                _channel.Allocator.ReturnReleasedPages();
            }
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException)
        {
            // The global maps are damaged, or in a shape LibRed cannot grow, past what the open validated. The
            // release runs in its own transaction, so nothing of it was written: the released pages simply stay
            // unreusable, which Compact reclaims — better than a close that throws out of a using block and hides
            // whatever was already unwinding.
        }
        finally
        {
            _channel.Dispose();
        }
    }
}
