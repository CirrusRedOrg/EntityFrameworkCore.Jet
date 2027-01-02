using LibRed.Catalog;
using LibRed.IO;
using LibRed.Pages;
using LibRed.Storage.Types;

namespace LibRed.Storage;

/// <summary>
/// An opened table: pairs a <see cref="TableDefinition"/> with the means to read its rows.
/// The primary entry point for scanning data out of the storage layer.
/// </summary>
public sealed class Table
{
    /// <param name="channel">The channel the table is read and written through.</param>
    /// <param name="definition">The table's definition.</param>
    /// <param name="catalog">The catalog it was found in.</param>
    /// <param name="databaseCollation">The database's collation — a calculated column's text compares in it (see
    /// RowInserter). Required, so a writer cannot leave it out by accident; null only for a system table.</param>
    /// <param name="locked">The table was opened for a statement (<see cref="JetDatabase.OpenTable"/>), which holds its
    /// table locks: writing it takes ACE's table-write locks too. False for the catalog's own reads and writes of its
    /// tables, which ACE makes under page locks alone (locking.md §6.4).</param>
    internal Table(PageChannel channel, TableDefinition definition, JetCatalog catalog, Collation? databaseCollation,
        bool locked = false)
    {
        Channel = channel;
        _catalog = catalog;
        _databaseCollation = databaseCollation;
        Definition = definition;
        UsageMap = new UsageMap(channel, definition);
        _locked = locked;
    }

    internal PageChannel Channel { get; }
    private readonly JetCatalog _catalog;
    private readonly bool _locked;
    private readonly Collation? _databaseCollation;
    public TableDefinition Definition { get; }
    internal UsageMap UsageMap { get; }

    // The buffer this table's updated rows are built in (Update), made on the first.
    private byte[]? _updateBuffer;

    public string Name => Definition.Name;

    /// <summary>The row count the definition page holds now. <see cref="TableDefinition.RowCount"/> is the count when
    /// the definition was read, and a cached definition is not reread for a write.</summary>
    public int RowCount => RowCountOf(Channel, Definition);

    /// <summary>The row count <paramref name="definition"/>'s page holds now, as <see cref="RowCount"/> reads it, for a
    /// caller holding the definition and no open table.</summary>
    internal static int RowCountOf(PageChannel channel, TableDefinition definition) =>
        TableDefinition.ReadRowCount(channel.ReadPageShared(definition.DefinitionPage).Span, channel.Format);

    /// <summary>Returns a forward-only cursor over all rows in the table.</summary>
    /// <param name="decode">Which columns to decode, by <see cref="ColumnDef.Index"/>, or null for all; a column
    /// left out reads as null. For a reader that never looks at it — see <see cref="RowCodec"/>.</param>
    public TableCursor Rows(bool[]? decode = null) => new(this, decode);

    /// <summary>A decode mask for <see cref="Rows"/> and the seeks that reads only <paramref name="columns"/>
    /// (by <see cref="ColumnDef.Index"/>): for a reader that looks at nothing else, such as a key comparison,
    /// which would otherwise decode every other column of every row it passes over for nothing.</summary>
    public bool[] DecodeOnly(IEnumerable<int> columns)
    {
        var mask = new bool[Definition.Columns.Count];
        foreach (int column in columns) mask[column] = true;
        return mask;
    }

    /// <summary>The rows whose <paramref name="keyColumns"/> satisfy <paramref name="match"/>, each read in full.
    /// The search decodes only the key; a match is read again whole, because a caller looking a row up by key
    /// is usually about to rewrite or delete it, which takes every value. Lazy, as <see cref="Rows"/> is.</summary>
    public IEnumerable<(RowId Id, object?[] Values)> RowsWhere(IEnumerable<int> keyColumns, Func<object?[], bool> match)
    {
        foreach ((RowId id, object?[] key) in Rows(DecodeOnly(keyColumns)).WithIds())
            if (match(key))
                yield return (id, GetRow(id)
                    ?? throw new InvalidDataException($"Row {id.Page}:{id.Row} of '{Name}' was read a moment ago and is gone."));
    }

    /// <summary>The rows whose <paramref name="columns"/> hold <paramref name="key"/> (position for position),
    /// each read in full — seeked through a usable index on exactly those columns when the table has one, and found
    /// by <see cref="RowsWhere"/>'s scan otherwise. <paramref name="match"/> decides every row either way:
    /// an index key is lossy (text folds case and trailing spaces), so the seek only narrows.</summary>
    /// <remarks>The key has to be in each column's own kind already, because an index answers only in its
    /// column's kind; a caller that cannot promise that uses <see cref="RowsWhere"/>. A null in the key scans,
    /// since how an index keys a null is not the question a key comparison asks.
    /// <para>Sought in a row's reference check (<see cref="PageChannel.CheckReference"/>), the key is one a foreign key
    /// references, and the index pages the seek goes down are locked as ACE locks them, held for the transaction
    /// (<see cref="SeekRowsWithIds"/>).</para></remarks>
    public IEnumerable<(RowId Id, object?[] Values)> RowsWithKey(
        int[] columns, object?[] key, Func<object?[], bool> match)
    {
        IndexDef? index = key.Any(k => k is null) ? null : Definition.Indexes.FirstOrDefault(i =>
            i.RootPage > 0 && i.Columns.Count == columns.Length && i.Columns.All(c => columns.Contains(c.Column.Index)
                && (c.Column.Type is not (JetDataType.Text or JetDataType.Memo) || c.Column.Collation.IsIndexKeyEncodable)));
        if (index is null)
            return RowsWhere(columns, match);

        // A seek key is addressed by column ordinal, not by position in the index.
        var seekKey = new object?[Definition.Columns.Count];
        for (int i = 0; i < columns.Length; i++)
            seekKey[columns[i]] = key[i];
        return SeekRowsWithIds(index, seekKey).Where(r => match(r.Values));
    }

    /// <summary>A row decoder over this table's columns — reuse one across a seek/scan rather than allocating
    /// per row (each carries a shared <see cref="LongValueStore"/>).</summary>
    internal RowCodec NewDecoder(bool[]? decode = null, bool storedDateTimes = false) =>
        new(Definition.Columns, Channel.Format, Definition.VariableColumnCount, columnIdHighWater: Definition.ColumnIdHighWater,
            longValues: new LongValueStore(Channel) { Table = this }, decode: decode) { StoredDateTimes = storedDateTimes };

    /// <summary>The decoder seeks and unmasked row lookups read with: the last one made, while it was made for the same column
    /// mask (the same array — a caller works one out and passes it to every seek), else a new one.</summary>
    /// <remarks>An index-nested-loop join seeks once per outer row, and building a decoder each time — its column
    /// array copied, a long-value reader made — was a sixth of what such a join allocated. A decoder holds nothing
    /// that changes as it decodes, so one serves every seek, interleaved or not. The mask and its decoder are held
    /// as one object, so no reader can pair one with the other's partner.</remarks>
    private RowCodec SeekDecoder(bool[]? decode)
    {
        if (_seekDecoder is { } held && ReferenceEquals(held.Mask, decode)) return held.Decoder;
        RowCodec decoder = NewDecoder(decode);
        _seekDecoder = new MaskedDecoder(decode, decoder);
        return decoder;
    }

    private sealed record MaskedDecoder(bool[]? Mask, RowCodec Decoder);

    private MaskedDecoder? _seekDecoder;

    /// <summary>The index reader every seek goes through, made once: seeking changes nothing about it.</summary>
    private IndexTree IndexReader => _indexReader ??= new IndexTree(Channel, Definition);

    private IndexTree? _indexReader;

    /// <summary>Decodes the row at <paramref name="id"/> (following an overflow forward-pointer to a
    /// relocated row), or <see langword="null"/> if the slot is empty/deleted. Used by an index seek, which
    /// yields row ids. <paramref name="decode"/> is as for <see cref="Rows"/>.</summary>
    public object?[]? GetRow(RowId id, bool[]? decode = null)
    {
        using OpenResult? held = LockForRead();
        return GetRow(id, decode is null ? SeekDecoder(null) : NewDecoder(decode));
    }

    /// <summary>The table's read lock for one read or enumeration of its rows (<see cref="PageChannel.LockTable"/>):
    /// taken, and owned by the caller, only outside every statement — a Core API read, or a query's rows read after it
    /// returned — and held until the read or the enumeration ends; inside a statement, the statement or its transaction
    /// already holds it. None for the catalog's own reads of its tables.</summary>
    /// <remarks>Inside a statement the channel is asked the first time, and again only once the statement no longer
    /// holds what it was told (<see cref="PageChannel.StatementSerial"/>): a row fetched or a key sought after that
    /// costs a few field reads, not the channel's lookup and its scans of the locks the statement holds. Outside one,
    /// a read made while a result of the channel being read holds the table's read lock — each key sought, each row
    /// fetched for a handed-back result's rows — is covered by that result and takes nothing
    /// (<see cref="ConnectionLocks.ResultReading"/>): the result is found once, and each read after it asks only whether
    /// it still holds its locks. A read nothing covers takes the lock for itself, which covers the reads made while it
    /// holds it; the connection's results are looked through again only once the reading of one has begun since
    /// (<see cref="ConnectionLocks.ReadingsBegun"/>), so a row fetched with nothing covering it costs its own lock and
    /// no more. On a channel that is no Jet user there is no lock to take, and the read of one row outside a statement
    /// asks for nothing; one that lasts (<paramref name="lasting"/>: an enumeration of the table's rows, which its
    /// caller may leave open) is recorded all the same, as a recordset open on the table: the connection's own design
    /// change of the table is refused beside it, on an exclusive open as on a shared one (measured, DAO), and a
    /// rollback of the transaction it began in closes it.</remarks>
    internal OpenResult? LockForRead(bool lasting = false)
    {
        if (!_locked) return null;
        long statement = Channel.StatementSerial;
        if (statement == 0)
        {
            if (_cover is { Held: true } || !lasting && Channel.UserNumber is null) return null;
            ConnectionLocks locks = Channel.Locks;
            if (locks.ReadingsBegun != _readingsSeen
                && (_cover = locks.ResultReading(Definition.DefinitionPage, begun: true)) is not null)
                return null;
            Channel.LockTable(Definition.DefinitionPage, Name, TableUse.Read, out _cover);
            _readingsSeen = locks.ReadingsBegun;
            return _cover;
        }

        int depth = Channel.Statement!.Depth;
        if (statement == _readStatement && depth >= _readDepth) return null;
        Channel.LockTable(Definition.DefinitionPage, Name, TableUse.Read, out OpenResult? none);   // the statement's
        (_readStatement, _readDepth) = (statement, depth);
        return none;
    }

    // The statement, and the scope depth, at which this table was last told its read lock is held; the result its
    // reads outside a statement were last covered by — the connection's, or the lock one of them took for itself — and
    // the connection's count of readings begun when it last had none (LockForRead).
    private long _readStatement;
    private int _readDepth;
    private OpenResult? _cover;
    private int _readingsSeen;

    /// <summary>The result this table's reads outside a statement are made under while it holds the table's read lock
    /// (<see cref="LockForRead"/>) — the one a row's chained long value is read for
    /// (<see cref="ConnectionLocks.ReadLongValue{T}"/>); null with none.</summary>
    internal OpenResult? ReadingUnder => _cover is { Held: true } cover ? cover : null;

    private object?[]? GetRow(RowId id, RowCodec decoder, bool toWrite = false)
    {
        try { return DecodeRow(id, decoder, toWrite); }
        catch (InvalidDataException) when (CanReadAgain) { return ReadAgain(id, decoder, toWrite); }
    }

    private object?[]? DecodeRow(RowId id, RowCodec decoder, bool toWrite) =>
        FindRow(id, toWrite, out ReadOnlySpan<byte> bytes, out _) ? decoder.Decode(bytes) : null;

    /// <summary>Whether a row that cannot be read may be one whose pages this connection has of two times: a Jet user's
    /// pages are as old as its last poll but for those it has read since (locking.md §9). On any other channel the row is
    /// damaged.</summary>
    internal bool CanReadAgain => Channel.UserNumber is not null;

    /// <summary>Reads the row at <paramref name="id"/> again, whole, from the file: what it names — a long value, the page
    /// it was moved to — is not where the pages this connection had say, another user having changed the row since the
    /// connection read one of them. The cache is dropped for it, as ACE drops its own there, inside the statement (measured,
    /// locking.md §9.3). ACE reads such a long value again beside the columns it had read of the old row; here the row comes
    /// back as it is, by the owner's choice.</summary>
    /// <exception cref="InvalidOperationException">The row is gone: ACE's 3167 (measured).</exception>
    /// <exception cref="InvalidDataException">The row as the file has it cannot be read: it is damaged.</exception>
    internal object?[] ReadAgain(RowId id, RowCodec decoder, bool toWrite = false)
    {
        Channel.DropCache();
        return DecodeRow(id, decoder, toWrite) ?? throw new InvalidOperationException(JetUserRegistration.RecordDeletedMessage);
    }

    // The bytes of the row at id — of a relocated row, on the page it was moved to, rowPage — or false when the slot is
    // empty or deleted. With toWrite — a write of the row, its own page locked — the page a relocated row was moved to is
    // locked before it is read (DataPage.ResolveRelocation).
    private bool FindRow(RowId id, bool toWrite, out ReadOnlySpan<byte> bytes, out int rowPage)
    {
        rowPage = id.Page;
        if (id.Page <= 0 || id.Page >= Channel.PageCount)
            throw new InvalidDataException(
                $"Row pointer {id.Page}:{id.Row} is outside the file's 1..{Channel.PageCount - 1} page range.");

        // Read just the one wanted slot straight from the page directory (O(1)), over the shared cache buffer
        // without copying the 4 KB page out — the bytes are consumed immediately by Decode. Both were the
        // seek's per-row hot cost.
        PageBuffer page = Channel.ReadPageShared(id.Page);
        if (!Pages.DataPage.TryReadRow(page, Channel.Format, id.Row, out DataPage.RowSlot slot, out bytes))
            return false;

        uint owner = DataPage.ReadOwner(page.Span, Channel.Format);
        if (owner != (uint)Definition.DefinitionPage)
            throw new InvalidDataException($"Row page {id.Page} belongs to TDEF {owner}, not TDEF {Definition.DefinitionPage}.");

        if (slot.IsDeleted) return false;
        if (slot.HasOverflow)
        {
            DataPage.RelocatedRow target = DataPage.ResolveRelocation(
                Channel, Definition.DefinitionPage, slot, bytes, toWrite);
            bytes = target.Bytes;
            rowPage = target.Buffer.PageNumber;
        }
        return true;
    }

    /// <summary>Yields the rows whose <paramref name="index"/> key equals <paramref name="values"/> — an index
    /// seek (equality) instead of a full scan. May over-return (lossy text/binary keys); the caller re-checks
    /// the predicate. <paramref name="decode"/> is as for <see cref="Rows"/>.</summary>
    public IEnumerable<object?[]> SeekRows(IndexDef index, object?[] values, bool[]? decode = null)
    {
        using OpenResult? held = LockForRead();
        RowCodec decoder = SeekDecoder(decode);
        foreach (RowId id in IndexReader.Seek(index, values))
            if (GetRow(id, decoder) is { } row)
            {
                yield return row;
                held?.NextRow();
            }
    }

    /// <summary>Like <see cref="SeekRows"/> but yields each matching row together with its <see cref="RowId"/> —
    /// for an UPDATE/DELETE join that must know which physical row to rewrite/remove, not just its values.
    /// <paramref name="decode"/> is as for <see cref="Rows"/>: a row that is then written has to be read again
    /// in full. In a row's reference check (<see cref="PageChannel.CheckReference"/>), a seek of a table opened for a
    /// statement is of the key a foreign key references: made under the table's read byte, taken for the seek and let
    /// go after it, as ACE takes and lets go of the parent's (<see cref="TableUse.Reference"/>), and locking the index
    /// pages it goes down as ACE does (<see cref="IndexTree.Seek"/>); the catalog's own tables take no such
    /// lock.</summary>
    public IEnumerable<(RowId Id, object?[] Values)> SeekRowsWithIds(IndexDef index, object?[] values, bool[]? decode = null)
    {
        bool reference = _locked && Channel.CheckingReferences;
        // A reference check's lookup is made under the table's read byte — this seek's to let go, when the connection
        // has one to take (ConnectionLocks.LockTable) — and any other seek under the table's read lock.
        OpenResult? held = null;
        bool momentary = reference && Channel.LockTable(Definition.DefinitionPage, Name, TableUse.Reference, out held);
        if (!reference) held = LockForRead();
        // A NO INDEX relationship's key is held by nothing in ACE, and its lookup under the read byte is all of it.
        if (momentary && !Channel.LockingReferencedKeys) Channel.ReferencedKeyLocked();
        try
        {
            RowCodec decoder = SeekDecoder(decode);
            foreach (RowId id in IndexReader.Seek(index, values, referencedKey: _locked && Channel.LockingReferencedKeys))
                if (GetRow(id, decoder) is { } row)
                {
                    yield return (id, row);
                    held?.NextRow();
                }
        }
        finally
        {
            if (momentary) Channel.Locks.UnlockReferencedTable(Definition.DefinitionPage);
            held?.Dispose();
        }
    }

    /// <summary>Yields the rows whose <paramref name="index"/> key lies in [<paramref name="low"/>,
    /// <paramref name="high"/>] (either bound null = open) — an index range scan. May over-return at the
    /// boundaries; the caller re-checks the predicate. <paramref name="decode"/> is as for <see cref="Rows"/>.</summary>
    public IEnumerable<object?[]> SeekRangeRows(IndexDef index, object?[]? low, object?[]? high, bool[]? decode = null) =>
        SeekRangeRowsWithIds(index, low, high, decode).Select(row => row.Values);

    /// <summary>Like <see cref="SeekRangeRows"/> but yields each row together with its <see cref="RowId"/>, as
    /// <see cref="SeekRowsWithIds"/> does for an equality seek.</summary>
    public IEnumerable<(RowId Id, object?[] Values)> SeekRangeRowsWithIds(
        IndexDef index, object?[]? low, object?[]? high, bool[]? decode = null)
    {
        using OpenResult? held = LockForRead();
        RowCodec decoder = SeekDecoder(decode);
        foreach (RowId id in IndexReader.SeekRange(index, low, high))
            if (GetRow(id, decoder) is { } row)
            {
                yield return (id, row);
                held?.NextRow();
            }
    }

    /// <summary>Inserts a row (values aligned to column <see cref="ColumnDef.Index"/>) into the table.</summary>
    /// <param name="values">The row's values.</param>
    /// <param name="defaults">The table's all-defaults record, which a statement's row is written over, and
    /// <paramref name="order"/>, the columns the statement names in its own order — together what decides the
    /// record's slack (spec §5). Both null for a row written with no defaults.</param>
    /// <param name="order">See <paramref name="defaults"/>. Only these columns are held to their declared width: a
    /// column the statement does not name holds its default, which a BIGBINARY column stores whole past its width
    /// (verified vs ACE). Null holds every column to it.</param>
    /// <param name="validate">The caller's own checks of the row, run once its ids are drawn and its long values are on
    /// their pages, before the row is written — so a row they refuse still uses up its AutoNumber, and the pages its long
    /// values took stay held for the session, as ACE's do (measured).</param>
    /// <param name="reference">The caller's check of the reference the row makes through one of the table's
    /// relationships — a logical index whose <see cref="LogicalIndexDef.ForeignKeyType"/> is outgoing — returning why
    /// the row is refused, or null. Run for each relationship once the row is written, as the row's key is about to go
    /// into that relationship's index, the indexes ahead of it having theirs: where ACE looks the parent up and
    /// refuses a missing one (measured: the refused row has taken its page and the index pages ahead).</param>
    public void Insert(object?[] values, object?[]? defaults = null, IReadOnlyList<int>? order = null,
        Action<object?[]>? validate = null, Func<object?[], LogicalIndexDef, string?>? reference = null)
    {
        // A relationship over a DATETIME2 key is held to the key as it is stored besides, at that relationship's index.
        Func<object?[], LogicalIndexDef, string?>? references = DateTimeRelationships.All(r => r.Link.IsIncomingRelationship)
            ? reference
            : (row, link) => reference?.Invoke(row, link)
                ?? CheckDateTimeRelationships(row, original: null, changed: null, statementValidates: false, cascades: null, link);
        // A memo the statement gives a value, a Null included, starts its history; one left to its default does not. A
        // row written with no statement says which it gives only by the values it holds.
        Action<object?[]>? versions = VersionHistory is not { } history ? null : row => RecordVersions(history, row,
            Definition.Columns.Select(c => c.Index).Where(i => order is null ? row[i] is not (null or DBNull) : order.Contains(i)));
        Write(() => new RowInserter(Channel, Definition, _databaseCollation).Insert(values, updateIndexes: true, defaults, order,
            validate, references, versions));
    }

    // Only a table with a complex column has values elsewhere, so only it asks MSysComplexColumns: on a file whose
    // registry is damaged, ACE deletes from any other table as usual (measured).
    private List<ComplexColumn> ComplexColumns => field ??= Definition.Columns.Any(c => c.Type == JetDataType.Complex)
        ? _catalog.LoadComplexColumns(Definition.DefinitionPage) : [];

    // The table's version history, or null where it has no append-only memo.
    private ComplexColumn? VersionHistory => ComplexColumns.FirstOrDefault(c => c.IsVersionHistory);

    /// <summary>The flat table holding <paramref name="complex"/>'s values and the id it holds those of
    /// <paramref name="row"/> under, or null where the row has none.</summary>
    private (Table Flat, int RecordId)? ValuesOf(ComplexColumn complex, object?[] row) =>
        row[complex.OwnerTable.RequireColumn(complex.ColumnName).Index] is not { } id ? null
            : (new Table(Channel, complex.FlatTable, _catalog, _databaseCollation),
                Convert.ToInt32(id, System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>Adds a version of each append-only memo among the <paramref name="written"/> columns to the table's
    /// version history, in that order, as ACE does (measured): a row of its own for each, dated now, the other memos'
    /// columns Null, and a Null or empty memo written as a NUL — whether or not the value is a new one. ACE records them
    /// before it checks the row, so a row it then refuses leaves the history's ids and counts as the versions took them.</summary>
    private void RecordVersions(ComplexColumn history, object?[] row, IEnumerable<int> written)
    {
        if (ValuesOf(history, row) is not var (flat, recordId)) return;
        foreach (int i in written)
        {
            if (history.VersionColumns.FirstOrDefault(v => _catalog.Names.Equals(v.Name, Definition.Columns[i].Name)) is not { } valueColumn) continue;
            object?[] version = history.FlatRow(recordId, []);
            version[valueColumn.Index] = row[i] is null or DBNull or "" ? "\0" : row[i];
            version[history.VersionTime.Index] = DateTime.Now;
            flat.Insert(version);
            Channel.AcceptCounters();
            Channel.Allocator.ReturnGroups([Channel.ReadPageShared(flat.Definition.DefinitionPage).ReadRecordPointer(Channel.Format.TdefOwnedPagesOffset),
                .. flat.Definition.RealIndexes.Select(x => x.UsageMap)]);
        }
    }

    /// <summary>Every column but the calculated ones — what rewriting or deleting a row reads of it. A calculated
    /// result is never a key and never the caller's to change, and the rewrite carries it over or recomputes it
    /// from the stored bytes; reading it would only refuse a row whose result cannot be read, which ACE still
    /// updates and deletes.</summary>
    // Private and invariant for this table definition, so writes can share its decoder too. A caller's
    // mutable mask passed to GetRow still creates a fresh decoder on every call.
    private bool[] StoredColumns => field ??= DecodeOnly(Definition.Columns.Where(c => !c.IsCalculated).Select(c => c.Index));
    private RowCodec StoredRowDecoder => field ??= NewDecoder(StoredColumns, storedDateTimes: true);

    private (LogicalIndexDef Link, IndexDef Index)[] DateTimeRelationships => field ??=
        [.. from link in Definition.LogicalIndexes
            where link.IsRelationship
            join index in Definition.RealIndexes on link.RealIndexOrdinal equals index.RealIndexOrdinal
            where index.Columns.Any(c => c.Column.Type == JetDataType.DateTimeExtended)
            select (link, index)];

    /// <summary>What rewriting a row that sets <paramref name="set"/>, or deleting one (null), reads of it:
    /// <see cref="StoredColumns"/> without the Memo and OLE columns it has no use for. ACE's <c>UPDATE</c> reads a long
    /// value its <c>SET</c> does not name only to key an index entry again or for a rule that names it, and its
    /// <c>DELETE</c> none it cannot lock: beside another user's lock on a chain's first page an <c>UPDATE</c> of a table
    /// with an index on the memo, or with a calculated column reading it, goes ahead at once when it sets no other column
    /// of that index or expression, and a <c>DELETE</c> deletes the row and leaves the chain (measured, locking.md
    /// §6.5).</summary>
    /// <param name="set">The columns the rewrite sets, or null for a delete.</param>
    /// <param name="rules">The columns the caller reads besides — those a statement names: read whatever they
    /// are.</param>
    internal bool[] ReadToWrite(IReadOnlySet<int>? set, IEnumerable<int>? rules = null)
    {
        // A delete removes every index entry, and computes nothing.
        // A long value the rewrite sets is not read either, unless an index or a calculated column has it (each counts
        // the column among its own): ACE's UPDATE of a memo takes the chain's byte only with the lock on top of it,
        // after the row's page (measured, locking.md §7.2).
        int[] unread = LongValues.Length == 0 ? [] : [.. LongValues.Where(c => set is null ? c.Keyed.Count == 0
            : !c.Keyed.Overlaps(set) && !c.Computed.Overlaps(set)).Select(c => c.Column)];
        bool[] read = unread.Length == 0 ? StoredColumns
            : unread.Length == LongValues.Length ? _storedButLongValues ??= Without(StoredColumns, unread)
            : Without(StoredColumns, unread);
        if (rules is null) return read;
        read = (bool[])read.Clone();
        foreach (int column in rules) read[column] = true;
        return read;
    }

    private static bool[] Without(bool[] mask, int[] columns)
    {
        bool[] without = (bool[])mask.Clone();
        foreach (int column in columns) without[column] = false;
        return without;
    }

    // The stored Memo and OLE columns, each with the columns that, set, have a rewrite read it though it does not set
    // it: those of each index that has it, whose entry is keyed again (Keyed), and those each calculated column
    // reading it reads, which is computed again (Computed).
    private (int Column, HashSet<int> Keyed, HashSet<int> Computed)[] LongValues => field ??= [.. Definition.Columns
        .Where(c => !c.IsCalculated && c.Type is JetDataType.Memo or JetDataType.Ole)
        .Select(c => (c.Index,
            (HashSet<int>)[.. Definition.Indexes.Concat(Definition.RealIndexes).Where(i => i.Columns.Any(k => k.Column.Index == c.Index))
                .SelectMany(i => i.Columns.Select(k => k.Column.Index))],
            (HashSet<int>)[.. Definition.Columns.Where(k => k.IsCalculated).Select(k => CalculatedValue.ReferencedIndexes(k, Definition))
                .Where(reads => reads.Contains(c.Index)).SelectMany(reads => reads)]))];

    private bool[]? _storedButLongValues;

    /// <summary>The row at <paramref name="id"/> as a rewrite of it setting <paramref name="set"/>, or a delete (null),
    /// reads it: the columns of <paramref name="read"/> (<see cref="ReadToWrite"/>), or null if the slot is empty. A
    /// long value it reads only to key an index entry again, or to remove it, is read on a key's terms
    /// (<see cref="ConnectionLocks.ReadingForKey"/>): beside another user's lock on the chain's first page ACE's
    /// <c>UPDATE</c> setting another column of the index, and its <c>DELETE</c>, fail with 3709 (measured, locking.md
    /// §6.5).</summary>
    internal object?[]? ReadRowToWrite(RowId id, IReadOnlySet<int>? set, bool[] read, bool toWrite = false, bool storedDateTimes = false)
    {
        using OpenResult? held = toWrite ? null : LockForRead();   // a write of the row holds the table already
        int[] keys = LongValues.Length == 0 ? [] : [.. LongValues.Where(c => read[c.Column]
            && (set is null ? c.Keyed.Count > 0 : !set.Contains(c.Column) && c.Keyed.Overlaps(set))).Select(c => c.Column)];
        // The write's own read has a DATETIME2 column as the field it stores, which its index keys are made of.
        RowCodec Decoder(bool[] mask) => !storedDateTimes ? NewDecoder(mask)
            : ReferenceEquals(mask, StoredColumns) ? StoredRowDecoder : NewDecoder(mask, storedDateTimes: true);
        if (keys.Length == 0) return GetRow(id, storedDateTimes ? Decoder(read) : SeekDecoder(read), toWrite);
        if (GetRow(id, Decoder(Without(read, keys)), toWrite) is not { } row) return null;
        object?[] keyed = Channel.Locks.ReadingForKey(() => GetRow(id, Decoder(DecodeOnly(keys)), toWrite))!;
        foreach (int column in keys) row[column] = keyed[column];
        return row;
    }

    /// <summary>Rewrites the row at <paramref name="id"/> in place with new values (row id preserved).
    /// <paramref name="setColumns"/> are the columns the caller sets — an <c>UPDATE</c>'s are those its <c>SET</c>
    /// names — whether or not the value it gives one is the value the row holds; a column whose value differs counts
    /// as set too. A memo/OLE column not set keeps its stored descriptor (no re-materialise); one set is written
    /// again and has its old LVAL pages reclaimed. Every row this table object updates is built in one buffer, as ACE
    /// builds a statement's (RowCodec's <c>Encode</c>); a statement opens its own.</summary>
    /// <remarks>What is written follows the columns set, not the bytes that change, as ACE's <c>UPDATE</c> does
    /// (measured, locking.md §7.2): the row's page, though the row comes out as it was; then, for each index on a column
    /// set, in the table's index order, the leaf holding the row's entry, every page from the root down to it locked
    /// on the way; then each entry whose key changed is moved. Each such index counts a key moved, changed or not
    /// (<see cref="CountKeyMoved"/>).
    /// <para><paramref name="reference"/> is the caller's check of the reference the row makes through one of the
    /// table's relationships, as <see cref="Insert"/>'s is, returning why the row is refused, or null: run for each
    /// relationship whose index has a column set — the others are not checked, as ACE checks only the foreign keys an
    /// <c>UPDATE</c> names — once the row's page and every such index's path are locked, and before the entry of that
    /// relationship's index is moved, where ACE looks the parent up (measured).</para>
    /// <para>A column set is held to its declared width, refreshes a calculated column that reads it, and has a
    /// memo/OLE value re-materialised with its old LVAL pages reclaimed (verified vs ACE: <c>SET M = M</c> writes a
    /// memo's chain again). <paramref name="validate"/> is the caller's checks of the row, run as <see cref="Insert"/>
    /// runs its own: once the written long values are on their pages, before the row is rewritten.</para>
    /// <para>An append-only memo set gains a version, the memos in the order <paramref name="order"/> gives the
    /// columns set, which is the statement's.</para></remarks>
    public void Update(RowId id, object?[] values, IReadOnlySet<int> setColumns,
        IReadOnlyCollection<int>? order = null, Action<object?[]>? validate = null,
        Func<object?[], LogicalIndexDef, string?>? reference = null)
    {
        Write(() =>
        {
            Queue<Action>? cascades = DateTimeRelationships.Length == 0 ? null : new();
            UpdateRow(id, values, setColumns, order, reference, validate, cascades, cascade: false);
            while (cascades?.TryDequeue(out Action? apply) == true) apply();
        });
    }

    private void UpdateRow(RowId id, object?[] values, IReadOnlySet<int> setColumns, IReadOnlyCollection<int>? order,
        Func<object?[], LogicalIndexDef, string?>? reference, Action<object?[]>? validate, Queue<Action>? cascades, bool cascade)
    {
        Channel.CatalogRewrite.RowUpdated();
        // The row is a level of its own, as ACE's is — unless it is written inside the level of the row an UPDATE
        // is on (LockRow), as that row itself is, and the rows a cascade of it reaches.
        int? level = Channel.Statement is { RowLevel: not null } ? null : Channel.LevelMark;
        // The row's page is locked before the row is read: the entries its indexes hold are those of the row as
        // the file has it under the lock.
        Channel.LockForUpdate(id.Page);
        var set = new HashSet<int>(setColumns);
        if (order is not null) set.UnionWith(order);   // a column written is set, whatever value it is given
        object?[] original;
        // Read again where a column found to differ is one that has the rewrite read a long value besides.
        for (bool[] stored = ReadToWrite(set); ;)
        {
            original = ReadRowToWrite(id, set, stored, toWrite: true, storedDateTimes: true)
                ?? throw new InvalidOperationException($"Row '{id}' does not exist.");
            int known = set.Count;
            for (int i = 0; i < values.Length; i++)
            {
                if (i < stored.Length && !stored[i] || set.Contains(i)) continue;   // a calculated result, a long value not set: never read
                object? current = values[i];
                if (Definition.Columns[i].Type == JetDataType.DateTimeExtended && current is DateTime)
                    current = JetTypeCodec.EncodeExtendedDateTime(current);
                if (original[i] is byte[] oldBytes && current is byte[] newBytes
                    ? !oldBytes.AsSpan().SequenceEqual(newBytes) : !Equals(original[i], current))
                    set.Add(i);
            }
            if (set.Count == known) break;
            bool[] again = ReadToWrite(set);
            if (again.AsSpan().SequenceEqual(stored)) break;
            stored = again;
        }

        // Writing a column an index holds moves its key in ACE's statistics even with the value it already had. The
        // move is counted before the new key is checked against the indexes, so a write an index refuses has counted
        // it too, in every index the write reaches — the refusing one and those after it (measured).
        IndexDef[] indexes = [.. Definition.RealIndexes.Where(i => IndexTree.HoldsAny(i, set))];
        foreach (IndexDef index in indexes)
            CountKeyMoved(index, original);

        // A column set is always written, in the statement's order.
        List<int> written = [.. (order ?? []).Union(set.Order())];
        var writer = new RowInserter(Channel, Definition, _databaseCollation);
        object?[] keys;
        try
        {
            keys = writer.Update(id, values, set, _updateBuffer ??= new byte[Channel.Format.PageSize], written, validate,
                copyDateTimes: cascade, VersionHistory is not { } history ? null : row => RecordVersions(history, row, written),
                freeLater: true);
            var tree = new IndexTree(Channel, Definition);
            foreach (IndexDef index in indexes)
                tree.RewriteEntry(index, original, id);
            foreach (IndexDef index in indexes)
            {
                if (reference is not null) writer.CheckReferences(index, values, reference, gained: null);
                // A unique index is asked for the row's new key as its entry is about to move, under the write's locks
                // (measured: ACE's UPDATE refuses a key another user added since it read the index, and takes one
                // another user deleted).
                writer.EnforceUnique(tree, index, keys, id.Packed, gained: null);
                MoveIndexEntry(index, original, keys, id);
            }
        }
        catch (ConstraintViolationException)
        {
            Channel.AcceptCounters();
            throw;
        }
        writer.FreeReplaced();   // the long values the row no longer names, after its index entries
        // A catalog row a design change rewrites keeps its pages with the statement, as ACE keeps the usage-map page
        // of a property it stores again among the design change's pages (measured, locking.md §8.9).
        if (level is { } mark) Channel.EndLevel(mark, letGo: !Definition.IsSystem);

        if (cascades is not null)
            CheckDateTimeRelationships(keys, original, set, validate is not null, cascades);
    }

    // A relationship joins two physical indexes. An assigned timestamp can change its key even on SET K=K. With
    // <only>, an inserted row's reference through that relationship alone, its refusal returned for the caller to
    // raise at the relationship's index (RowInserter.CheckReferences).
    private string? CheckDateTimeRelationships(object?[] keys, object?[]? original, HashSet<int>? changed,
        bool statementValidates, Queue<Action>? cascades, LogicalIndexDef? only = null)
    {
        foreach ((LogicalIndexDef link, IndexDef index) in DateTimeRelationships)
        {
            if (only is not null && !ReferenceEquals(link, only)) continue;
            if (original is null ? link.IsIncomingRelationship
                : !index.Columns.Any(c => changed!.Contains(c.Column.Index))
                    || IndexKeyCodec.Encode(index.Columns, original).AsSpan().SequenceEqual(IndexKeyCodec.Encode(index.Columns, keys)))
                continue;

            TableDefinition peer = _catalog.TableWithId(link.Block.FkTablePage)
                ?? throw new InvalidDataException($"Relationship '{link.Name}' names a missing table.");
            var other = new Table(Channel, peer, _catalog, _databaseCollation);
            LogicalIndexDef reciprocal = peer.LogicalIndexes.Single(l => l.Block.Number == link.Block.FkNumber
                && l.Block.FkTablePage == Definition.DefinitionPage && l.Block.FkNumber == link.Block.Number);
            IndexDef target = peer.Indexes.First(i => i.RealIndexOrdinal == reciprocal.RealIndexOrdinal);
            object?[] probe = new object?[peer.Columns.Count];
            object?[] sought = link.IsIncomingRelationship ? original! : keys;
            for (int i = 0; i < index.Columns.Count; i++) probe[target.Columns[i].Column.Index] = sought[index.Columns[i].Column.Index];
            if (index.Columns.All(c => sought[c.Column.Index] is null)) continue;

            // A concurrent transaction can change the other endpoint without touching a page we wrote.
            // Recheck this key at publication, while the relationship still joins these indexes.
            byte[] localKey = IndexKeyCodec.Encode(index.Columns, sought);
            byte[] peerKey = IndexKeyCodec.Encode(target.Columns, probe);
            Channel.DependOn(() =>
            {
                if (_catalog.TableWithId(Definition.DefinitionPage) is not { } current ||
                    current.LogicalIndexes.All(l => l.Block != link.Block) ||
                    _catalog.TableWithId(peer.DefinitionPage) is not { } remote ||
                    remote.LogicalIndexes.All(l => l.Block != reciprocal.Block)) return true;
                bool localHasKey = IndexReader.SeekEncoded(index.RootPage, localKey).Any();
                bool peerHasKey = other.IndexReader.SeekEncoded(target.RootPage, peerKey).Any();
                return link.IsIncomingRelationship ? localHasKey || !peerHasKey : peerHasKey || !localHasKey;
            }, $"Transaction conflict on the relationship between '{Name}' and '{peer.Name}'.",
                (Definition.DefinitionPage, link.Block.Number, peer.DefinitionPage, Convert.ToHexString(localKey)));

            if (!link.IsIncomingRelationship)
            {
                // On INSERT the row already exists, but its own parent index entry is still to be written.
                bool self = original is null && peer.DefinitionPage == Definition.DefinitionPage
                    && peerKey.AsSpan().SequenceEqual(IndexKeyCodec.Encode(target.Columns, keys));
                // The parent's key is sought as a child row's check seeks it, its index pages' bytes held (IndexTree.Seek).
                if (IndexTree.HasNullKey(index, keys)
                    || !(self || other.IndexReader.SeekEncoded(target.RootPage, peerKey, referencedKey: true).Any()))
                {
                    string refusal = $"Foreign key '{link.Name}' on '{Name}' has no matching row in '{peer.Name}'.";
                    // An inserted row's refusal is raised at the relationship's index, the keys it gave the indexes
                    // ahead of it counted (RowInserter.CheckReferences).
                    if (original is null) return refusal;
                    Channel.AcceptCounters();
                    throw new InvalidOperationException(refusal);
                }
                continue;
            }

            if (!other.IndexReader.SeekEncoded(target.RootPage, peerKey).Any()) continue;
            if (link.UpdateAction != Formats.RelationshipAction.Cascade)
            {
                Channel.AcceptCounters();
                throw new InvalidOperationException($"Cannot update '{Name}': related records exist in '{peer.Name}'.");
            }

            // The statement handles changes it can see and assign, applying its cascaded row rules.
            // A precision-only move is invisible to it. Different descriptor scales can also make
            // an ordinary assignment store a different key from the one the cascade must copy.
            if (statementValidates && index.Columns.Any(c =>
                    !System.Collections.StructuralComparisons.StructuralEqualityComparer.Equals(
                        LogicalValue(c.Column, original![c.Column.Index]), LogicalValue(c.Column, keys[c.Column.Index])))
                && index.Columns.Zip(target.Columns).All(pair =>
                    pair.First.Column.Type != JetDataType.DateTimeExtended || keys[pair.First.Column.Index] is not byte[] field
                    || field.AsSpan().SequenceEqual(JetTypeCodec.EncodeExtendedDateTime(field, pair.Second.Column.Scale))))
                continue;

            // Read the affected rows when this link's turn comes. Two cascades may update separate
            // keys of the same row, in which case the second must see the first one's write.
            cascades!.Enqueue(() =>
            {
                int[] columns = [.. target.Columns.Select(c => c.Column.Index)];
                var assigned = columns.ToHashSet();
                foreach (RowId child in other.IndexReader.SeekEncoded(target.RootPage, peerKey).ToArray())
                {
                    object?[] row = other.GetRow(child, other.StoredRowDecoder)
                        ?? throw new InvalidDataException($"Relationship index '{target.Name}' points to a missing row.");
                    for (int i = 0; i < columns.Length; i++) row[columns[i]] = keys[index.Columns[i].Column.Index];
                    other.UpdateRow(child, row, assigned, order: null, reference: null, validate: null, cascades, cascade: true);
                }
            });
        }
        return null;

        static object? LogicalValue(ColumnDef column, object? value) =>
            column.Type == JetDataType.DateTimeExtended && value is byte[] field
                ? JetTypeCodec.ProjectExtendedDateTime(field) : value;
    }

    /// <summary>Rewrites the row treating every column as changed (materialises all long values).</summary>
    public void Update(RowId id, object?[] values) =>
        Update(id, values, new HashSet<int>(System.Linq.Enumerable.Range(0, values.Length)));

    /// <summary>Moves a row's entry in one index when its key changes (remove old key, add new; row id
    /// unchanged). Used by UPDATE of an indexed column.</summary>
    internal void MoveIndexEntry(IndexDef index, object?[] oldValues, object?[] newValues, RowId id) =>
        new IndexTree(Channel, Definition).MoveEntry(index, oldValues, newValues, id);

    /// <summary>Counts a row's key move in the index's statistics as ACE does, whether or not the key changed
    /// (<see cref="RowInserter.CountKeyMoved"/>). An IGNORE NULL index the row was absent from never counted it, so
    /// has nothing to count out. A table opened for a statement has its moves counted as the statement ends, as its
    /// deleted rows are (Delete).</summary>
    internal void CountKeyMoved(IndexDef index, object?[] oldValues)
    {
        if (!IndexTree.LeavesOut(index, oldValues))
            new RowInserter(Channel, Definition, _databaseCollation).CountKeyMoved(index, atStatementEnd: _locked);
    }

    /// <summary>Whether <paramref name="values"/>' key already exists in <paramref name="index"/> for a row
    /// other than <paramref name="excludeRow"/>.</summary>
    public bool HasDuplicateKey(IndexDef index, object?[] values, RowId excludeRow) =>
        new IndexTree(Channel, Definition).KeyExists(index, values, excludeRow.Packed);

    /// <summary>Deletes the row at <paramref name="id"/>: its space reclaimed, its entry removed from every index, its
    /// long values freed and the table's counts lowered (<see cref="RowInserter.Delete"/>).</summary>
    public void Delete(RowId id)
    {
        Write(() =>
        {
            Channel.LockForUpdate(id.Page);   // before the row is read (Update)
            object?[] values = ReadRowToWrite(id, null, ReadToWrite(null), toWrite: true, storedDateTimes: true)
                ?? throw new InvalidOperationException($"Row '{id}' does not exist.");
            foreach (ComplexColumn complex in ComplexColumns)
            {
                if (ValuesOf(complex, values) is not var (flat, recordId)) continue;
                int linkColumn = complex.OwnerLink.Index;
                foreach ((RowId flatId, _) in flat.RowsWithKey([linkColumn], [recordId], row =>
                    row[linkColumn] is { } link
                    && Convert.ToInt32(link, System.Globalization.CultureInfo.InvariantCulture) == recordId).ToList())
                    flat.Delete(flatId);
            }
            // A table opened for a statement has its rows counted as the statement ends; a complex column's flat table,
            // opened here, counts each as it goes (RowInserter.Delete).
            new RowInserter(Channel, Definition, _databaseCollation).Delete(id, values, atStatementEnd: _locked);
        });
    }

    /// <summary>Deletes every row at once, as ACE runs a <c>DELETE</c> with no <c>WHERE</c> — see
    /// <see cref="RowInserter.Truncate"/>. Rows are not visited, so nothing a row reaches is followed — a complex
    /// column's flat rows included, which ACE leaves too: the caller keeps to tables that no relationship names as
    /// its parent and that hold no CHECK constraint.</summary>
    public void Truncate() => Write(() => new RowInserter(Channel, Definition, _databaseCollation).Truncate());

    private void Write(Action action)
    {
        // A read-only database refuses a row written through this API as ACE refuses a DAO recordset's (verified).
        // SQL refuses earlier, with its own messages, before it reaches here.
        Channel.RefuseIfReadOnly(ReadOnlyWrite.DatabaseOrObject);
        bool ownTransaction = !Channel.InTransaction;
        if (ownTransaction) Channel.BeginTransaction();
        // A write a caller's transaction has no savepoint round is undone to this one when it fails: the row a refused
        // insert has written (ACE refuses it at the indexes, after the row) must not stay in the transaction. A
        // statement's write is undone with the statement, whose frame it is in.
        Savepoint? before = !ownTransaction && Channel.Statement is null ? Channel.CreateSavepoint() : null;
        try
        {
            LockForWrite();
            action();
            if (before is { } done) Channel.ReleaseSavepoint(done);
            if (ownTransaction) Channel.CommitTransaction(flush: false);
        }
        catch
        {
            if (ownTransaction) Channel.RollbackTransaction(failed: true);
            else if (before is { } failed)
            {
                Channel.RollbackToSavepoint(failed, failed: true);
                Channel.ReleaseSavepoint(failed);
            }
            throw;
        }
    }

    /// <summary>States that an <c>UPDATE</c> is about to rewrite rows of this table — one it sets a column of — before
    /// it reads a row, and whether its <c>FROM</c> <paramref name="joins"/> more than one source. Refused on a read-only
    /// database with ACE's message for an <c>UPDATE</c>.</summary>
    /// <remarks>The table is opened for writing, as ACE opens it (<see cref="LockForWrite"/>); through a join, the
    /// statement rewrites the catalog's definition page as it ends (<see cref="CatalogRewrite.UpdateThroughJoin"/>).</remarks>
    public void BeginUpdate(bool joins)
    {
        LockForWrite(TableUse.Update);
        if (Channel.Statement is { } statement) statement.Updates = true;
        Channel.RefuseIfReadOnly(ReadOnlyWrite.Row);
        if (joins) Channel.CatalogRewrite.UpdateThroughJoin();
    }

    /// <summary>Asks for the table whole, for a <c>DELETE</c> with no <c>WHERE</c> to empty it (<see cref="Truncate"/>),
    /// as ACE takes the table-read region's whole range for it and no write lock (measured, locking.md §7.3). False when
    /// it is not to be had — another user has the table open, past one round of retries, or this connection has it in
    /// use, or the database is read-only: the statement then deletes row by row (<see cref="BeginDelete"/>), as ACE's
    /// does, and nothing is raised here (measured).</summary>
    public bool BeginEmptying() => !_locked || Channel.LockTable(Definition.DefinitionPage, Name, TableUse.Empty, out _);

    /// <summary>States that a <c>DELETE</c> is about to remove rows of this table, its target, before it reads a row.
    /// Refused on a read-only database with ACE's message for a <c>DELETE</c>.</summary>
    /// <remarks>The table is opened for writing, as ACE opens it (<see cref="LockForWrite"/>) — by a read-only user
    /// too, whose statement is refused once the table is open, as ACE's is (measured: its <c>UPDATE</c>, <c>DELETE</c>
    /// and <c>INSERT</c> take the table's read byte, deny-write lock and table-write byte and then fail, the locks kept
    /// to the end of a transaction).</remarks>
    public void BeginDelete()
    {
        LockForWrite(TableUse.Delete);
        Channel.RefuseIfReadOnly(ReadOnlyWrite.RowDelete);
    }

    /// <summary>Locks the page of the row at <paramref name="id"/>, which a statement is about to update or delete, as
    /// the write of the row locks it, and says whether the statement is to look at the row again: ACE reads the page
    /// from the file under the lock and evaluates the statement on the row as read (measured, locking.md §9.3).</summary>
    /// <param name="id">The row, as the statement read it before the lock.</param>
    /// <param name="asRead">The row as read under the lock, every column of it, when a page so read — the row's, or for
    /// a relocated row the page it was moved to — is not the one the statement read; null when the row is gone from
    /// it — another user deleted it.</param>
    /// <param name="joined">The row is a further table's of the joined row an <c>UPDATE</c> is on: one row of the
    /// statement with those locked before it (<see cref="PageChannel.BeginRow"/>).</param>
    /// <returns>Whether a page read under the lock is another than the statement read — the row's, or a relocated row's
    /// pointer page and then the page it was moved to, locked and read in that order, as ACE locks them (locking.md
    /// §7.2, §7.3): the caller then goes on from <paramref name="asRead"/>. False — the row is as the statement read it
    /// — in every other case, and outside a transaction, where no lock is held past the write.</returns>
    public bool LockRow(RowId id, out object?[]? asRead, bool joined = false)
    {
        asRead = null;
        if (!joined) Channel.BeginRow();   // an UPDATE's row is a level, from its page's lock on
        Channel.LockForRow(id.Page);
        bool found = FindRow(id, toWrite: true, out _, out int rowPage);
        // A relocated row's page it was moved to, which FindRow has locked: held for the row too, so that another row of the
        // statement passed over on it does not let it go while this one is still to be written.
        if (found && rowPage != id.Page) Channel.LockForRow(rowPage);
        if (!Channel.ReadAnew(id.Page) && !(found && Channel.ReadAnew(rowPage))) return false;
        asRead = GetRow(id);
        return true;
    }

    /// <summary>Lets go of the page of the row at <paramref name="id"/> that <see cref="LockRow"/> locked, when the
    /// statement passes the row over and has written nothing on the page, once the statement holds it for no other row:
    /// ACE, row by row, lets the page go at once (measured, locking.md §9.3). A relocated row's page it
    /// was moved to goes with it, on the same terms, as ACE lets go of both (measured).</summary>
    public void PassOver(RowId id) =>
        Channel.LetGoUnwritten(id.Page, FindRow(id, toWrite: false, out _, out int rowPage) && rowPage != id.Page ? rowPage : null);

    /// <summary>States that rows of this table are about to be looked for as the children of a row of a relationship's
    /// parent that a statement deletes or re-keys — the table holding the relationship's foreign key.</summary>
    /// <remarks>The table is opened for writing, as ACE opens each child table to look, whether or not a child is then
    /// found or a cascade writes one, and keeps it open so to the end of the transaction (measured, locking.md §6.4:
    /// <i>The parent's side</i>); refused, with the table's name empty in ACE's error
    /// (<see cref="TableUse.Children"/>).</remarks>
    public void BeginChildSearch() => LockForWrite(TableUse.Children);

    /// <summary>The table's write locks (<see cref="PageChannel.LockTable"/>), taken by each write, and by a statement
    /// for its target before it reads a row (<see cref="BeginUpdate"/>, <see cref="BeginDelete"/>): ACE opens the table
    /// an <c>UPDATE</c> or <c>DELETE</c> names for writing whether or not a row is then written — after one matching no
    /// row, the transaction has the table in use (measured). <paramref name="use"/> is the statement's —
    /// <see cref="TableUse.Update"/> or <see cref="TableUse.Delete"/> for its target, whose refused lock ACE reports by
    /// the statement — or <see cref="TableUse.Write"/>.</summary>
    private void LockForWrite(TableUse use = TableUse.Write)
    {
        if (_locked) Channel.LockTable(Definition.DefinitionPage, Name, use, out _);
    }
}
