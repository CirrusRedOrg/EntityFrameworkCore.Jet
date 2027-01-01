using LibRed.Engine;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace LibRed.Data;

/// <summary>
/// ADO.NET connection over a native LibRed engine instance. The connection string's
/// <c>Data Source</c> names the .mdb/.accdb file to open.
/// </summary>
public sealed class LibRedConnection : DbConnection
{
    private string _connectionString = string.Empty;
    private ConnectionState _state = ConnectionState.Closed;
    private JetDatabase? _database;

    public LibRedConnection() { }

    public LibRedConnection(string connectionString) => _connectionString = connectionString ?? string.Empty;

    [AllowNull]
    public override string ConnectionString
    {
        get => _connectionString;
        set
        {
            if (State != ConnectionState.Closed)
                throw new InvalidOperationException("The connection string cannot be changed while the connection is open.");

            _connectionString = value ?? string.Empty;
        }
    }

    /// <summary>The open database, or <c>null</c> when closed. Used by commands.</summary>
    internal QueryEngine? Engine { get; private set; }

    /// <summary>The transaction currently open on this connection, or <c>null</c>.</summary>
    internal LibRedTransaction? CurrentTransaction { get; private set; }

    /// <summary>Commits the page-level transaction and clears it as the active one. Goes through the shared
    /// nested-transaction controller so SQL <c>COMMIT</c> and this ADO commit track one depth.</summary>
    /// <remarks>
    /// Committing closes every level down to the one this handle opened at, not exactly one level. A batch
    /// containing a bare SQL <c>BEGIN</c> pushes a level inside the ADO transaction and may never close it;
    /// a single <c>CommitNested</c> then released only that inner savepoint while the handle was retired
    /// anyway, leaving the real transaction open with nothing able to commit it — so <c>Close</c>'s
    /// <c>RollbackAll</c> discarded work the caller had been told was committed. Unwinding to the opening
    /// depth also keeps the mirror case right, where SQL opened the outer transaction and the ADO handle owns
    /// only an inner level: there the loop runs once and leaves the outer level to its own COMMIT/ROLLBACK.
    /// </remarks>
    internal void CommitTransaction(LibRedTransaction transaction)
    {
        if (!ReferenceEquals(CurrentTransaction, transaction)) return;
        if (_database is not null)
            while (_database.TransactionDepth > transaction.OpenedAtDepth)
                _database.CommitNested();
        CurrentTransaction = null;
    }

    /// <summary>Rolls the page-level transaction back and clears it as the active one.</summary>
    internal void RollbackTransaction(LibRedTransaction transaction)
    {
        if (!ReferenceEquals(CurrentTransaction, transaction)) return;
        _database?.RollbackNested();
        CurrentTransaction = null;
    }

    /// <summary>Keeps an ADO transaction handle honest when SQL COMMIT/ROLLBACK closes its transaction.</summary>
    internal void ReconcileSqlTransactionControl()
    {
        if (_database?.TransactionDepth != 0 || CurrentTransaction is null) return;
        CurrentTransaction.CompleteFromSql();
        CurrentTransaction = null;
    }

    /// <summary>Opens a savepoint in the connection's active transaction (called by
    /// <see cref="LibRedTransaction.Save"/>).</summary>
    internal LibRed.IO.Savepoint CreateSavepoint() =>
        (_database ?? throw new InvalidOperationException("The connection is not open.")).CreateSavepoint();

    /// <summary>Rolls the active transaction back to a savepoint (called by <see cref="LibRedTransaction.Rollback(string)"/>).</summary>
    internal void RollbackToSavepoint(LibRed.IO.Savepoint savepoint) => _database?.RollbackToSavepoint(savepoint);

    /// <summary>Releases a savepoint in the active transaction (called by <see cref="LibRedTransaction.Release"/>).</summary>
    internal void ReleaseSavepoint(LibRed.IO.Savepoint savepoint) => _database?.ReleaseSavepoint(savepoint);

    public override string Database => DataSource;

    public override string DataSource => LibRedConnectionStringBuilder.Parse(_connectionString).DataSource ?? string.Empty;

    public override string ServerVersion => _database?.Format.Version.ToString() ?? string.Empty;

    public override ConnectionState State => _state;

    /// <summary>True if the database file named by <paramref name="connectionString"/> exists.</summary>
    public static bool DatabaseExists(string? connectionString)
    {
        string? path = LibRedConnectionStringBuilder.Parse(connectionString ?? string.Empty).DataSource;
        return !string.IsNullOrEmpty(path) && File.Exists(path);
    }

    /// <summary>
    /// Builds the normalized connection string (see <see cref="LibRedConnectionStringBuilder.Parse"/>) for a bare
    /// file name or a connection string: canonical <c>Data Source=...</c> with the full, expanded path, and
    /// <c>Password</c> where one was given. Empty input gives an empty string.
    /// </summary>
    public static string GetConnectionString(string fileNameOrConnectionString)
        => LibRedConnectionStringBuilder.Parse(fileNameOrConnectionString).ConnectionString;

    /// <summary>
    /// Creates a new, empty Jet/ACE database file at the location named by
    /// <paramref name="connectionString"/> — **natively, no DAO/ADOX, cross-platform**.
    /// </summary>
    /// <remarks>
    /// <see cref="JetDatabase.Create"/> synthesises the file from scratch (page 0,
    /// the free map, and the bootstrap system catalog), then LibRed's ordinary writers populate it.
    /// Produces an <c>.accdb</c> that LibRed reads and writes fully; the remaining Access-compatibility
    /// system tables are still being filled in.
    /// </remarks>
    /// <param name="connectionString">Names the file to create, in the same form a connection uses.</param>
    /// <param name="collation">The database's default text collating order, written to page 0 and inherited
    /// by every column created in it. Defaults to General-Legacy (the order the engine writes); pass
    /// <see cref="Catalog.Collation.General"/> for the "General" order Access 2010+ offers.</param>
    /// <param name="version">The file format to create. Defaults to
    /// <see cref="Formats.JetVersion.Version12_2007"/> (ACE 12), which every Access from 2007 on can open —
    /// raise it only for a database that needs a later type, since an older Access cannot open a newer file
    /// at all. <see cref="Formats.JetVersion.Version16_2016"/> is what <c>BIGINT</c> requires and
    /// <see cref="Formats.JetVersion.Version17_2019"/> what <c>DATETIME2</c> requires; <c>AccessTypeMapper</c>
    /// refuses either type below its version rather than write a file Access could not read.</param>
    public static void CreateDatabase(
        string connectionString,
        Catalog.Collation? collation = null,
        Formats.JetVersion version = Formats.JetVersion.Version12_2007)
    {
        string? path = LibRedConnectionStringBuilder.Parse(connectionString).DataSource;
        if (string.IsNullOrEmpty(path))
            throw new ArgumentException("The connection string is missing a Data Source.", nameof(connectionString));

        JetDatabase.Create(path, (byte)version, collation);
        CreateDualTable(path);
    }

    /// <summary>
    /// The single-row helper table every provider-created database carries. EFCore.Jet's query generator
    /// renders FROM-less scalar queries (All/Any/Count/constant projections) as
    /// <c>FROM (SELECT COUNT(*) FROM `#Dual`)</c>, because Jet has no Oracle-style DUAL. The leading '#'
    /// keeps it out of <c>Catalog.UserTables</c> (so <c>HasUserTables()</c> ignores it) while the binder
    /// still resolves it by name.
    /// </summary>
    /// <remarks>
    /// Spelled out here rather than read from <c>JetConnection.DefaultDualTableName</c>: it is the same
    /// name by necessity — EF's generated SQL is what has to find the table — but sharing one constant was
    /// the last thing tying this assembly to the Windows-only EFCore.Jet.Data, for no benefit beyond a
    /// five-character string.
    /// </remarks>
    public const string DualTableName = "#Dual";

    public bool HasDualTable => _database?.Catalog.FindTable(DualTableName) is not null;

    // The DAO/ADOX creation path created this via ISchemaOperationsProvider.EnsureDualTable; native
    // creation must do the same or those queries fail to bind.
    private static void CreateDualTable(string path)
    {
        using var db = JetDatabase.Open(path, readOnly: false);
        db.CreateTable(
            DualTableName,
            [new LibRed.Catalog.ColumnSpec("ID", LibRed.Catalog.JetDataType.Int32, 4, IsFixedLength: true, IsNullable: false)],
            primaryKey: ["ID"]);
        db.OpenTable(DualTableName).Insert([1]);
    }

    /// <summary>Deletes the database file named by <paramref name="connectionString"/>, if it exists.</summary>
    public static void DropDatabase(string connectionString)
    {
        string? path = LibRedConnectionStringBuilder.Parse(connectionString).DataSource;
        if (!string.IsNullOrEmpty(path) && File.Exists(path))
            File.Delete(path);
    }

    /// <summary>
    /// No-op: LibRed opens/closes the underlying file directly and does not pool connections.
    /// Exists for API parity with <c>JetConnection.ClearPool</c>.
    /// </summary>
    public static void ClearPool(LibRedConnection connection)
    {
    }

    /// <summary>
    /// True if the open database has any user (non-system) tables. Read from LibRed's own catalog —
    /// no INFORMATION_SCHEMA or DAO/ADOX — so schema checks work cross-platform on LibRed files.
    /// </summary>
    public bool HasUserTables()
    {
        if (_database is null)
            throw new InvalidOperationException("The connection is not open.");
        return _database.Catalog.UserTables.Any();
    }

    public override void Open()
    {
        if (_state == ConnectionState.Open) return;

        var builder = LibRedConnectionStringBuilder.Parse(_connectionString);
        string? path = builder.DataSource;
        if (string.IsNullOrEmpty(path))
            throw new InvalidOperationException("Connection string is missing a Data Source.");

        (bool ReadOnly, bool Exclusive)? mode = builder.Mode;
        try
        {
            _database = JetDatabase.Open(path, mode?.ReadOnly ?? false, builder.Password, mode?.Exclusive ?? false);
        }
        // With no Mode, ACE opens read-only a file it cannot open for writing: keeping writers out in its turn where
        // another handle does, and sharing the file where it is the file that cannot be written.
        catch (IOException) when (mode is null)
        {
            _database = JetDatabase.Open(path, readOnly: true, builder.Password, exclusive: true);
        }
        catch (UnauthorizedAccessException) when (mode is null)
        {
            _database = JetDatabase.Open(path, readOnly: true, builder.Password);
        }
        Engine = new QueryEngine(_database);
        _state = ConnectionState.Open;
        OnStateChange(new StateChangeEventArgs(ConnectionState.Closed, ConnectionState.Open));
    }

    public override void Close()
    {
        // An open transaction that was never committed is abandoned: roll it back (all nesting levels) so its
        // writes don't leak onto disk (matches ADO.NET's implicit rollback on connection close). Keyed off the
        // actual transaction depth so a SQL-opened BEGIN with no ADO handle is rolled back too.
        if (_database is { TransactionDepth: > 0 })
        {
            _database.RollbackAll();
            CurrentTransaction = null;
        }

        // The close-time work inside JetDatabase.Dispose can fail on a damaged or unwritable file, and it
        // closes the channel either way — so the connection lets that exception out (a failed close is worth
        // knowing about) but must not also keep pointing at a database that is now shut. Leaving the
        // reference behind left a connection that reported itself Open and failed obscurely on every later
        // call, including the Close that ADO.NET's own Dispose makes next.
        try
        {
            _database?.Dispose();
        }
        finally
        {
            _database = null;
            Engine = null;

            // Only a real transition raises the event. Close() is not guarded against being called on an
            // already closed connection - and Dispose() calls it - so firing unconditionally would report a
            // second close that never happened. EF's connection diagnostics count these.
            if (_state != ConnectionState.Closed)
            {
                _state = ConnectionState.Closed;
                OnStateChange(new StateChangeEventArgs(ConnectionState.Open, ConnectionState.Closed));
            }
        }
    }

    /// <summary>The names of the metadata collections this provider serves.</summary>
    public override DataTable GetSchema() => GetSchema(LibRedSchema.MetaDataCollections, null);

    /// <inheritdoc cref="GetSchema()"/>
    public override DataTable GetSchema(string collectionName) => GetSchema(collectionName, null);

    /// <summary>A metadata collection, filtered by <paramref name="restrictionValues"/>. The collections match
    /// the ones ACE's OLE DB provider serves, column for column, so code written against that provider reads
    /// the same metadata here. A restriction naming a catalog or schema matches everything: a Jet file holds
    /// one nameless catalog and no schemas.</summary>
    public override DataTable GetSchema(string collectionName, string?[]? restrictionValues)
    {
        if (_database is null || _state != ConnectionState.Open)
            throw new InvalidOperationException("The connection must be open to read schema metadata.");
        return LibRedSchema.Get(collectionName, restrictionValues, _database);
    }

    public override void ChangeDatabase(string databaseName) =>
        throw new NotSupportedException("A connection is to a single database file; there is no other database to change to.");

    protected override DbCommand CreateDbCommand() => new LibRedCommand { Connection = this };

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
    {
        if (_database is null || _state != ConnectionState.Open)
            throw new InvalidOperationException("The connection is not open.");
        if (CurrentTransaction is not null)
            throw new InvalidOperationException("A transaction is already in progress on this connection; use SQL BEGIN/COMMIT or savepoints to nest.");

        // The depth BEFORE this handle's level, so Commit knows how far to unwind — see CommitTransaction.
        int openedAtDepth = _database.TransactionDepth;
        _database.BeginNested();
        // Resolve the ADO default (Unspecified) to a concrete level the way real providers do — EF and its
        // TransactionStarted interceptor expect a started transaction to report a real IsolationLevel, not
        // Unspecified. LibRed serialises writers via page-level locking; ReadCommitted is the reported default.
        if (isolationLevel == IsolationLevel.Unspecified)
            isolationLevel = IsolationLevel.ReadCommitted;
        return CurrentTransaction = new LibRedTransaction(this, isolationLevel, openedAtDepth);
    }

    protected override void Dispose(bool disposing)
    {
        // Clearing the connection string is what makes a disposed connection unusable, as ADO.NET requires:
        // Open() then fails its existing "missing a Data Source" guard instead of quietly reopening the file.
        // SqlConnection and JetConnection both do exactly this, and it is why the resulting exception is an
        // InvalidOperationException rather than an ObjectDisposedException. Assigned to the field directly
        // because the property setter refuses to change while the connection is still open.
        _connectionString = string.Empty;

        if (disposing) Close();

        base.Dispose(disposing);
    }

}