using System.Data;
using System.Data.OleDb;
using System.Diagnostics;
using System.Text;
using JetLockScenario;

// Interactive ACE driver for lock tracing. See README.md.

const string Usage =
    "usage: jetlockscenario <database> [--exclusive] [--read-only] [--locking page|row] [--name <label>] [--trace <file.csv>]\n"
    + "                       [--extra <text>] [--hold <offset>:<length>]... [--hold-share none|read|readwrite]\n"
    + "                       [--hold-db none|read|readwrite] [--dao-first] [--computer-name <hex>]\n"
    + "                       [--delete-lock-file-after-close <n>] [--poke <offset>:<hex>]...\n"
    + "       jetlockscenario --merge <out.csv> <trace.csv> <trace.csv>...";

if (args.Length == 0 || args[0] is "-h" or "--help")
{
    Console.WriteLine(Usage);
    return args.Length == 0 ? 1 : 0;
}

if (args[0] == "--merge")
{
    if (args.Length < 3)
    {
        Console.Error.WriteLine(Usage);
        return 1;
    }

    AceCallTrace.Merge(args[1], args[2..]);
    return 0;
}

string? databaseArg = null;
bool exclusive = false, readOnly = false;
int? lockingMode = null;
string? name = null;
string? traceFile = null;
string extraPart = "";
bool daoFirst = false;
string? mainDatabase = null;   // --main: the database the OLE DB connection opens, when not the scenario's own
FileShare? holdDatabase = null;
bool holdLockFile = false;
FileShare holdShare = FileShare.ReadWrite;
List<(long Offset, long Length)> preLocks = [];
List<(long Offset, byte[] Bytes)> prePokes = [];

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--trace" when i + 1 < args.Length:
            traceFile = Path.GetFullPath(args[++i]);
            break;
        case "--exclusive":
            exclusive = true;
            break;
        case "--read-only":
            readOnly = true;
            break;
        case "--locking" when i + 1 < args.Length:
            string mode = args[++i];
            lockingMode = mode.Equals("page", StringComparison.OrdinalIgnoreCase) ? 0
                : mode.Equals("row", StringComparison.OrdinalIgnoreCase) ? 1
                : null;
            if (lockingMode is null)
            {
                Console.Error.WriteLine("--locking takes 'page' or 'row'.");
                return 1;
            }

            break;
        case "--name" when i + 1 < args.Length:
            name = args[++i];
            break;
        case "--computer-name" when i + 1 < args.Length:
            // Hex, so a name can hold any byte: ACE asks for the name as ANSI bytes.
            AceCallTrace.ComputerName = Convert.FromHexString(args[++i]);
            break;
        case "--delete-lock-file-after-close" when i + 1 < args.Length:
            AceCallTrace.DeleteAfterCloses = int.Parse(args[++i]);
            break;
        case "--hold-db" when i + 1 < args.Length:
            holdDatabase = args[++i].ToLowerInvariant() switch
            {
                "none" => FileShare.None,
                "read" => FileShare.Read,
                _ => FileShare.ReadWrite,
            };
            break;
        case "--dao-first":
            daoFirst = true;
            break;
        case "--main" when i + 1 < args.Length:
            mainDatabase = Path.GetFullPath(args[++i]);
            break;
        case "--extra" when i + 1 < args.Length:
            extraPart = args[++i].TrimEnd(';') + ";";
            break;
        case "--hold-share" when i + 1 < args.Length:
            holdShare = args[++i].ToLowerInvariant() switch
            {
                "none" => FileShare.None,
                "read" => FileShare.Read,
                _ => FileShare.ReadWrite,
            };
            holdLockFile = true;
            break;
        case "--hold" when i + 1 < args.Length:
            preLocks.Add(ParseRange(args[++i].Replace(':', ' ')));
            holdLockFile = true;
            break;
        case "--poke" when i + 1 < args.Length:
            string[] poke = args[++i].Split(':', 2);
            prePokes.Add((ParseRange(poke[0]).Offset, Convert.FromHexString(poke[1])));
            break;
        default:
            if (args[i].StartsWith('-') || databaseArg is not null)
            {
                Console.Error.WriteLine($"Unexpected argument '{args[i]}'.");
                Console.Error.WriteLine(Usage);
                return 1;
            }

            databaseArg = args[i];
            break;
    }
}

if (databaseArg is null || (exclusive && readOnly))
{
    Console.Error.WriteLine(databaseArg is null ? Usage : "--exclusive and --read-only cannot be combined.");
    return 1;
}

string database = Path.GetFullPath(databaseArg);

// ACE writes to any file it opens (it has grown the Northwind fixture before), so never open the fixture itself.
if (database.Contains("JetProviderExceptionTests", StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine(
        "Refusing to open a database under JetProviderExceptionTests: ACE writes to any file it opens. "
        + "Work on a copy.");
    return 1;
}

if (!File.Exists(database))
{
    Console.Error.WriteLine($"'{database}' does not exist.");
    return 1;
}

int pid = Environment.ProcessId;
string label = Sanitize(name ?? pid.ToString(), 40);

// Bytes written into the database before anything opens it (--poke): a commit slot left at a value of interest.
foreach ((long offset, byte[] bytes) in prePokes)
{
    PokeDatabase(database, offset, bytes);
    Console.WriteLine($"poked      : 0x{offset:X} = {Convert.ToHexString(bytes)}");
}

// Same provider order and "OLE DB Services=-4" (no pooling) as test/LibRed.Shared/AceTestDatabase.cs. That file is not
// linked: its Open has no Mode / locking-mode parameters and the file also depends on TemporaryDatabase.cs.
string[] providers = ["Microsoft.ACE.OLEDB.16.0", "Microsoft.ACE.OLEDB.12.0"];
string modePart = exclusive ? "Mode=Share Exclusive;" : readOnly ? "Mode=Read;" : "";
string lockPart = lockingMode is { } lm ? $"Jet OLEDB:Database Locking Mode={lm};" : "";

if (traceFile is not null)
{
    // The ACE modules have to be loaded, and hooked, before the open: the connect sequence is part of the trace.
    // Creating the provider's data-source object loads them without opening anything.
    AceCallTrace.Start(traceFile);
    foreach (string provider in providers)
    {
        if (Type.GetTypeFromProgID(provider) is { } providerType)
        {
            try
            {
                GC.KeepAlive(Activator.CreateInstance(providerType));
                break;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Could not preload {provider}: {ex.Message}");
            }
        }
    }

    Console.WriteLine($"trace      : {traceFile}");
    Console.WriteLine($"hooked     : {string.Join(", ", AceCallTrace.HookLoadedModules())}");
}

// The tool's own handle on the lock file: "another user" in this process, whose ranges ACE's connections meet as they
// meet another process's. Opened before the first connection with --hold / --hold-share, else by the first `lock`.
string lockFilePath = Path.ChangeExtension(
    database, Path.GetExtension(database).ToLowerInvariant() is ".mdb" or ".mdw" ? ".ldb" : ".laccdb");
FileStream? held = null;
if (holdLockFile)
{
    held = new FileStream(lockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, holdShare);
    Console.WriteLine($"holding    : {lockFilePath} (share {holdShare})");
    foreach ((long offset, long length) in preLocks)
    {
        Console.WriteLine($"  lock 0x{offset:X} +{length}: {TryLockRange(held, offset, length)}");
    }
}

// The tool's own read handle on the database, sharing it as --hold-db says: another program that has the file open.
FileStream? heldDatabase = holdDatabase is { } databaseShare
    ? new FileStream(database, FileMode.Open, FileAccess.Read, databaseShare)
    : null;
if (heldDatabase is not null)
{
    Console.WriteLine($"holding    : {database} for reading (share {holdDatabase})");
}

// A DAO database of this process (dao-open), which is one Jet user beside the OLE DB connections.
dynamic? daoEngine = null;
dynamic? dao = null;
int sequence = 0;
if (daoFirst)
{
    daoEngine = Activator.CreateInstance(Type.GetTypeFromProgID("DAO.DBEngine.120")
        ?? throw new InvalidOperationException("DAO.DBEngine.120 is not registered."))!;
    HookDao();
    Marker("begin", "dao-open");
    // Exclusively, with --main: the OLE DB connection is then on another file, and DAO alone has this one.
    dao = daoEngine.OpenDatabase(database, exclusive && mainDatabase is not null, false);
    Marker("end", "dao-open");
    Console.WriteLine("DAO database open before the first connection");
}

OleDbConnection? connection = null;
string connectionString = "";
Exception? openFailure = null;
foreach (string provider in providers)
{
    connectionString = $"Provider={provider};Data Source={mainDatabase ?? database};{modePart}{lockPart}{extraPart}OLE DB Services=-4;";
    try
    {
        connection = new OleDbConnection(connectionString);
        Marker("begin", "open");
        connection.Open();
        Marker("end", "open");
        break;
    }
    catch (Exception ex) when (ex is OleDbException or InvalidOperationException)
    {
        openFailure = ex;
        Console.Error.WriteLine($"Could not open with {provider}:");
        PrintException(ex, Console.Error);
        connection?.Dispose();
        connection = null;
    }
}

if (connection is null)
{
    Console.Error.WriteLine("No ACE OLE DB provider could open the database.");
    _ = openFailure;
    held?.Dispose();
    heldDatabase?.Dispose();
    AceCallTrace.Unhook();
    AceCallTrace.Flush();
    return 1;
}

Console.WriteLine($"process id : {pid}");
Console.WriteLine($"label      : {label}");
Console.WriteLine($"provider   : {connection.Provider} (server version {connection.ServerVersion})");
Console.WriteLine($"connection : {connectionString}");
Console.WriteLine($"bitness    : {(Environment.Is64BitProcess ? "x64" : "x86")}");
if (AceCallTrace.Active)
{
    // A module that only loaded during the open made its first calls unseen: say so rather than pass for complete.
    List<string> late = AceCallTrace.HookLoadedModules();
    if (late.Count > 0)
    {
        Console.WriteLine($"WARNING: hooked only after the open, so their calls during it are missing: {string.Join(", ", late)}");
    }

    AceCallTrace.Flush();
}

Console.WriteLine("type 'help' for commands.");

OleDbTransaction? transaction = null;
Stack<OleDbTransaction> outerTransactions = new();   // the current connection's, under a `nest`ed one
OleDbCommand? heldCommand = null;
OleDbDataReader? heldReader = null;
int alterCounter = 0;
Random random = new(12345);

// The connections of this process other than the current one, by name, each with its transaction and held reader.
string current = "main";
Dictionary<string, (OleDbConnection Connection, OleDbTransaction? Transaction, OleDbCommand? Command, OleDbDataReader? Reader)> parked =
    new(StringComparer.OrdinalIgnoreCase);

// The ADO connections of this process (ado), by name: users whose Connection Control can be set (control).
Dictionary<string, dynamic> adoConnections = new(StringComparer.OrdinalIgnoreCase);

// The DAO recordsets kept open (dao-rs), by name.
Dictionary<string, dynamic> recordsets = new(StringComparer.OrdinalIgnoreCase);

// What an armed on-unlock did, to print after the command it fired in.
string? onUnlockResult = null;

while (true)
{
    Console.Write($"[{label}{(parked.Count == 0 ? "" : ":" + current)}{(transaction is null ? "" : " tx")}]> ");
    string? line = Console.ReadLine();
    if (line is null)
    {
        line = "quit";
        Console.WriteLine(line);
    }

    line = line.Trim();
    if (line.Length == 0)
    {
        continue;
    }

    int space = line.IndexOf(' ');
    string command = (space < 0 ? line : line[..space]).ToLowerInvariant();
    string rest = space < 0 ? "" : line[(space + 1)..].Trim();

    if (command == "help")
    {
        Console.WriteLine(
            """
            setup                  create LockT (Id, Grp, Txt, Notes) + index on Grp, 200 rows with ~3000-char memos
            select [table]         SELECT * reading every row and column (default LockT)
            memo <id>              read Notes of one row
            update <id>            UPDATE LockT SET Txt = ... WHERE Id = <id>
            insert [n]             n single-row INSERTs (default 1); prints @@IDENTITY
            delete <id>            DELETE FROM LockT WHERE Id = <id>
            begin | commit | rollback   a transaction on the connection; later commands run inside it
            ddl-index              CREATE INDEX on LockT(Txt)
            ddl-alter              ALTER TABLE LockT ADD COLUMN (a new one each time)
            ddl-drop               create LockScratch, then DROP TABLE it
            sql <statement>        arbitrary SQL (a reader if it starts with SELECT)
            reader-open [sql]      ExecuteReader (default SELECT * FROM LockT), read one row, keep the reader open
            reader-exec [sql]      ExecuteReader and keep the reader open, reading no row
            reader-read [n]        read n more rows of the held reader (default 1), fetching no column
            reader-get <ordinal>   fetch one column of the held reader's current row
            reader-close           dispose the held reader and its command
            scalar <sql>           ExecuteScalar
            dao-rs <name> <table|dynaset|snapshot|forward> [ro] [denywrite] [denyread] [pess|opt] <source>
                                   open and keep a DAO recordset (after dao-open)
            dao-rs-move <name> [n] | dao-rs-first <name> | dao-rs-get <name> <field> | dao-rs-close <name>
            dao-rs-seek <name> <index> <int> | dao-rs-edit <name> | dao-rs-addnew <name> | dao-rs-delete <name>
            dao-rs-set <name> <field> <null|int|len:n|text> | dao-rs-update <name> | dao-rs-cancel <name>
            dao-begin | dao-commit | dao-rollback   the DAO workspace's transaction
            dao-exec <sql>         Database.Execute (dbFailOnError)
            dao-idle [refresh]     DBEngine.Idle; with refresh, dbRefreshCache
            dao-option <n> <value> DBEngine.SetOption (6 = dbPageTimeout, ms)
            dao-field <t> <c>      through DAO's TableDef, append LONG column <c> to table <t>
            dao-rename <t> <new>   through DAO's TableDef, rename table <t>
            dao-table <t> <kind>   through DAO, create table <t> (Id, V): Id a counter or random AutoNumber,
                                   or, for complex, a LONG beside a multi-value column Tags
            adox-guid <ado> <t>    through ADOX on an ado connection, create table <t> (Id, V): Id a replication id
            connect <name> [text]  open another connection in this process ([text] put before its connection string)
            use <name>             make another connection current (the first is 'main')
            ado <name> [text]      open an ADO connection in this process ([text] put before its connection string)
            control <name> <1|2>   set Jet OLEDB:Connection Control on an ado connection (1 bars new connections)
            ado-close <name>       close an ado connection
            control-race <rounds> <threads> [open|@<unix s>]   threads setting Connection Control 1 at once, each on
                                   its own ado connection ('open': each opening a connection at that moment instead;
                                   '@<unix seconds>': starting then, for two processes to race each other)
            lock <offset> [len]    lock a range of the lock file on the tool's own handle (unlock: let it go)
            db-lock <offset> [len] lock a range of the database itself on the tool's own handle (db-unlock: let it go)
            lockfile               print the lock file's bytes
            poke <offset> <hex>    write bytes into the database on the tool's own handle
            peek <offset> [n]      print n bytes of the database as the file holds them
            on-unlock <o> <o2> [len]   at ACE's next unlock of a range at <o>, lock <o2> on the tool's handle (--trace)
            dao-open | dao-close   open or close a DAO database on the file in this process
            dao-calc <t> <c> <e>   through DAO, append calculated LONG column <c> = <e> to table <t>
            dao-compact <src> <dst>   DBEngine.CompactDatabase of any database into a new file
            churn <s> [database]   open and close connections on three threads at once for <s> seconds
            ado-prop <name> <p>=<v>   set a Jet session property on an ado connection (integer or true/false)
            ado-exec <name> <sql>  run a statement on an ado connection
            ado-begin | ado-commit | ado-rollback <name>   a transaction on an ado connection
            ado-refresh <name>     JRO.JetEngine.RefreshCache on an ado connection
            idle <seconds>         sleep
            mark <label>           emit a trace marker only
            kill                   terminate this process at once, closing nothing (simulates a crash)
            close | quit           close the connection and exit
            """);
        continue;
    }

    Marker("begin", line);
    int exitCode = -1;
    Stopwatch stopwatch = Stopwatch.StartNew();
    try
    {
        switch (command)
        {
            case "setup":
                Setup();
                break;
            case "select":
                Select(rest.Length == 0 ? "LockT" : rest);
                break;
            case "memo":
                Memo(RequireId(rest));
                break;
            case "update":
                Update(RequireId(rest));
                break;
            case "insert":
                Insert(rest.Length == 0 ? 1 : int.Parse(rest));
                break;
            case "delete":
                Execute($"DELETE FROM LockT WHERE Id = {RequireId(rest)}");
                break;
            case "begin":
                if (transaction is not null)
                {
                    throw new InvalidOperationException("A transaction is already open.");
                }

                transaction = connection.BeginTransaction();
                Console.WriteLine("transaction begun");
                break;
            case "nest":
                outerTransactions.Push(RequireTransaction());
                transaction = transaction!.Begin();
                Console.WriteLine($"nested transaction begun (level {outerTransactions.Count + 1})");
                break;
            case "commit":
                RequireTransaction().Commit();
                transaction!.Dispose();
                transaction = outerTransactions.Count > 0 ? outerTransactions.Pop() : null;
                Console.WriteLine("committed");
                break;
            case "rollback":
                RequireTransaction().Rollback();
                transaction!.Dispose();
                transaction = outerTransactions.Count > 0 ? outerTransactions.Pop() : null;
                Console.WriteLine("rolled back");
                break;
            case "disconnect":
                if (!parked.Remove(rest, out var leaving))
                {
                    throw new ArgumentException($"No other connection is named '{rest}'.");
                }

                leaving.Reader?.Dispose();
                leaving.Command?.Dispose();
                leaving.Connection.Close();
                leaving.Connection.Dispose();
                Console.WriteLine($"connection {rest} closed");
                break;
            case "ddl-index":
                Execute("CREATE INDEX IX_LockT_Txt ON LockT (Txt)");
                break;
            case "ddl-alter":
                Execute($"ALTER TABLE LockT ADD COLUMN Extra{++alterCounter}_{pid} LONG");
                break;
            case "ddl-drop":
                if (!TableExists("LockScratch"))
                {
                    Execute("CREATE TABLE LockScratch (Id LONG)");
                }

                Execute("DROP TABLE LockScratch");
                break;
            case "sql":
                if (rest.Length == 0)
                {
                    throw new ArgumentException("sql needs a statement.");
                }

                if (rest.StartsWith("select", StringComparison.OrdinalIgnoreCase))
                {
                    ReadAll(rest);
                }
                else
                {
                    Execute(rest);
                }

                break;
            case "reader-open":
                OpenReader(rest.Length == 0 ? "SELECT * FROM LockT" : rest);
                break;
            case "reader-exec":
                OpenReader(rest.Length == 0 ? "SELECT * FROM LockT" : rest, readFirst: false);
                break;
            case "reader-read":
                // [n]: read n more rows of the held reader (default 1), fetching no column.
                int more = rest.Length == 0 ? 1 : int.Parse(rest);
                int readOn = 0;
                while (readOn < more && RequireReader().Read())
                {
                    readOn++;
                }

                Console.WriteLine($"rows read: {readOn} of {more}");
                break;
            case "reader-get":
                // <ordinal>: fetch one column of the held reader's current row.
                object fetched = RequireReader().GetValue(int.Parse(rest));
                Console.WriteLine($"column {rest}: {(fetched is string text ? $"{text.Length} chars" : fetched is byte[] binary ? $"{binary.Length} bytes" : fetched)}");
                break;
            case "reader-close":
                CloseReader();
                break;
            case "scalar":
                Console.WriteLine($"run: {rest}");
                using (OleDbCommand scalar = NewCommand(rest))
                {
                    object? one = scalar.ExecuteScalar();
                    Console.WriteLine($"scalar: {(one is string s ? s.Length > 40 ? $"{s.Length} chars" : $"'{s}'" : one ?? "null")}");
                }

                break;
            case "dao-rs":
                // <name> <table|dynaset|snapshot|forward> [ro] <source>: open a DAO recordset on the DAO database
                // and keep it (no row is fetched beyond what the open itself fetches).
                string[] rs = rest.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                if (dao is null || rs.Length != 3)
                {
                    throw new ArgumentException("dao-rs needs dao-open first, and <name> <table|dynaset|snapshot|forward> [ro] <source>.");
                }

                int rsOptions = 0;
                bool? lockEdits = null;
                while (true)
                {
                    // Leading words before the source: ro (dbReadOnly), denywrite, denyread, and pess / opt, which
                    // set LockEdits once the recordset is open.
                    string[] word = rs[2].Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                    if (word.Length < 2) break;
                    int option = word[0].ToLowerInvariant() switch { "ro" => 4, "denywrite" => 1, "denyread" => 2, "pess" => -1, "opt" => -2, _ => 0 };
                    if (option == 0) break;
                    if (option > 0) rsOptions |= option;
                    else lockEdits = option == -1;
                    rs[2] = word[1].Trim();
                }

                int rsType = rs[1].ToLowerInvariant() switch
                {
                    "table" => 1,
                    "dynaset" => 2,
                    "snapshot" => 4,
                    "forward" => 8,
                    _ => throw new ArgumentException("A recordset is table, dynaset, snapshot or forward."),
                };
                recordsets[rs[0]] = rsOptions == 0 ? dao.OpenRecordset(rs[2], rsType) : dao.OpenRecordset(rs[2], rsType, rsOptions);
                if (lockEdits is { } pessimistic) recordsets[rs[0]].LockEdits = pessimistic;
                Console.WriteLine($"recordset {rs[0]} open ({rs[1]}, options {rsOptions}{(lockEdits is null ? "" : lockEdits.Value ? ", pessimistic" : ", optimistic")}): {rs[2]}; EOF {recordsets[rs[0]].EOF}");
                break;
            case "dao-rs-edit":
                recordsets[rest].Edit();
                Console.WriteLine($"recordset {rest}: Edit");
                break;
            case "dao-rs-addnew":
                recordsets[rest].AddNew();
                Console.WriteLine($"recordset {rest}: AddNew");
                break;
            case "dao-rs-set":
                // <name> <field> <value>: null, an integer, len:<n> (a text of n characters), or text.
                string[] set = rest.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                object? setValue = set[2] == "null" ? DBNull.Value
                    : int.TryParse(set[2], out int setInt) ? setInt
                    : set[2].StartsWith("len:", StringComparison.Ordinal) ? new string('z', int.Parse(set[2][4..]))
                    : set[2];
                recordsets[set[0]].Fields[set[1]].Value = setValue;
                Console.WriteLine($"recordset {set[0]}.{set[1]} set");
                break;
            case "dao-rs-update":
                recordsets[rest].Update();
                Console.WriteLine($"recordset {rest}: Update");
                break;
            case "dao-rs-cancel":
                recordsets[rest].CancelUpdate();
                Console.WriteLine($"recordset {rest}: CancelUpdate");
                break;
            case "dao-rs-delete":
                recordsets[rest].Delete();
                Console.WriteLine($"recordset {rest}: Delete");
                break;
            case "dao-rs-seek":
                // <name> <index> <integer key>: a table-type recordset's Seek "=".
                string[] seek = rest.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                recordsets[seek[0]].Index = seek[1];
                recordsets[seek[0]].Seek("=", int.Parse(seek[2]));
                Console.WriteLine($"recordset {seek[0]}: Seek {seek[1]} = {seek[2]}; NoMatch {recordsets[seek[0]].NoMatch}");
                break;
            case "dao-rs-first":
                recordsets[rest].MoveFirst();
                Console.WriteLine($"recordset {rest}: MoveFirst; EOF {recordsets[rest].EOF}");
                break;
            case "dao-begin":
                daoEngine!.Workspaces[0].BeginTrans();
                Console.WriteLine("DAO workspace: BeginTrans");
                break;
            case "dao-commit":
                daoEngine!.Workspaces[0].CommitTrans();
                Console.WriteLine("DAO workspace: CommitTrans");
                break;
            case "dao-rollback":
                daoEngine!.Workspaces[0].Rollback();
                Console.WriteLine("DAO workspace: Rollback");
                break;
            case "dao-idle":
                // [refresh]: DBEngine.Idle — with "refresh", dbRefreshCache (8).
                if (rest == "refresh") daoEngine!.Idle(8);
                else daoEngine!.Idle();
                Console.WriteLine($"DAO engine: Idle {rest}");
                break;
            case "dao-option":
                // <option number> <value>: DBEngine.SetOption (6 = dbPageTimeout, in ms), before or after dao-open.
                string[] daoOption = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                daoEngine ??= Activator.CreateInstance(Type.GetTypeFromProgID("DAO.DBEngine.120")
                    ?? throw new InvalidOperationException("DAO.DBEngine.120 is not registered."))!;
                daoEngine.SetOption(int.Parse(daoOption[0]), int.Parse(daoOption[1]));
                Console.WriteLine($"DAO engine option {daoOption[0]} = {daoOption[1]}");
                break;
            case "dao-exec":
                // <sql>: Database.Execute with dbFailOnError.
                dao!.Execute(rest, 128);
                Console.WriteLine($"DAO executed; RecordsAffected {dao.RecordsAffected}");
                break;
            case "dao-field":
                // <table> <column>: through the DAO database's TableDef, append a LONG column — a design change made
                // through the same Database as its recordsets.
                string[] added = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                dynamic addTo = dao!.TableDefs[added[0]];
                addTo.Fields.Append(addTo.CreateField(added[1], 4));
                Console.WriteLine($"appended column {added[1]} to {added[0]}");
                break;
            case "dao-rename":
                // <table> <new name>: TableDef.Name.
                string[] renamed = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                dao!.TableDefs[renamed[0]].Name = renamed[1];
                Console.WriteLine($"renamed {renamed[0]} to {renamed[1]}");
                break;
            case "dao-table":
                // <name> <counter|random|complex>: through the DAO database, create a table whose Id column is an
                // AutoNumber of that kind — a sequential one, a random one (GenUniqueID()) — or, for complex, a plain
                // LONG beside a multi-value column Tags; and a LONG V. SQL DDL makes the first kind only.
                string[] made = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                if (dao is null || made.Length != 2)
                {
                    throw new ArgumentException("dao-table needs dao-open first, and <name> <counter|random|complex>.");
                }

                dynamic newTable = dao.CreateTableDef(made[0]);
                string kind = made[1].ToLowerInvariant();
                dynamic idField = newTable.CreateField("Id", 4);   // dbLong
                switch (kind)
                {
                    case "counter":
                        idField.Attributes = 16;   // dbAutoIncrField
                        break;
                    case "random":
                        idField.Attributes = 16;
                        break;
                    case "complex":
                        break;
                    default:
                        throw new ArgumentException("An Id column is counter, random or complex (adox-guid makes a replication id).");
                }

                newTable.Fields.Append(idField);
                newTable.Fields.Append(newTable.CreateField("V", 4));
                if (kind == "complex") newTable.Fields.Append(newTable.CreateField("Tags", 104));   // dbComplexLong
                dao.TableDefs.Append(newTable);
                // The default that makes an AutoNumber random is stored only once the table exists.
                if (kind == "random") dao.TableDefs[made[0]].Fields["Id"].DefaultValue = "GenUniqueID()";
                Console.WriteLine($"created table {made[0]} ({kind}); Id attributes {(int)dao.TableDefs[made[0]].Fields["Id"].Attributes}, default '{(string)dao.TableDefs[made[0]].Fields["Id"].DefaultValue}'");
                break;
            case "dao-rs-move":
                // <name> [n]: MoveNext n times (default 1).
                string[] move = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                dynamic moved = recordsets[move[0]];
                int steps = move.Length > 1 ? int.Parse(move[1]) : 1;
                for (int step = 0; step < steps && !moved.EOF; step++)
                {
                    moved.MoveNext();
                }

                Console.WriteLine($"recordset {move[0]} moved; EOF {moved.EOF}");
                break;
            case "dao-rs-get":
                // <name> <field>: read one field of the current row.
                string[] get = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                object? field1 = recordsets[get[0]].Fields[get[1]].Value;
                Console.WriteLine($"recordset {get[0]}.{get[1]}: {(field1 is string fs ? $"{fs.Length} chars" : field1 ?? "null")}");
                break;
            case "dao-rs-close":
                recordsets[rest].Close();
                recordsets.Remove(rest);
                Console.WriteLine($"recordset {rest} closed");
                break;
            case "lock":
            case "unlock":
                (long rangeOffset, long rangeLength) = ParseRange(rest);
                held ??= new FileStream(lockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
                if (command == "lock")
                {
                    Console.WriteLine($"lock 0x{rangeOffset:X} +{rangeLength}: {TryLockRange(held, rangeOffset, rangeLength)}");
                }
                else
                {
                    held.Unlock(rangeOffset, rangeLength);
                    Console.WriteLine($"unlocked 0x{rangeOffset:X} +{rangeLength}");
                }

                break;
            case "db-lock":
            case "db-unlock":
                // <offset> [length]: a range of the database itself, locked on a handle of the tool's own — ACE's
                // reads and writes of those bytes then fail (ERROR_LOCK_VIOLATION): a write the file refuses.
                (long dbOffset, long dbLength) = ParseRange(rest);
                heldDatabase ??= new FileStream(database, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (command == "db-lock")
                {
                    Console.WriteLine($"db-lock 0x{dbOffset:X} +{dbLength}: {TryLockRange(heldDatabase, dbOffset, dbLength)}");
                }
                else
                {
                    heldDatabase.Unlock(dbOffset, dbLength);
                    Console.WriteLine($"db-unlocked 0x{dbOffset:X} +{dbLength}");
                }

                break;
            case "lockfile":
                DumpLockFile();
                break;
            case "poke":
                // <offset> <hex>: write bytes into the database on a handle of the tool's own — another user's write.
                string[] pokeArgs = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                PokeDatabase(database, ParseRange(pokeArgs[0]).Offset, Convert.FromHexString(pokeArgs[1].Replace(" ", "")));
                Console.WriteLine($"poked 0x{ParseRange(pokeArgs[0]).Offset:X} = {pokeArgs[1]}");
                break;
            case "peek":
                // <offset> [length]: print bytes of the database as the file holds them.
                (long peekOffset, long peekLength) = ParseRange(rest);
                using (var peekFile = new FileStream(database, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    byte[] peeked = new byte[peekLength];
                    peekFile.Seek(peekOffset, SeekOrigin.Begin);
                    int got = peekFile.Read(peeked);
                    Console.WriteLine($"peek 0x{peekOffset:X} +{peekLength} (file length {peekFile.Length}): {Convert.ToHexString(peeked, 0, got)}");
                }

                break;
            case "on-unlock":
                // <offset> <lock offset> [length]: the next time ACE unlocks a range starting at <offset>, lock the
                // other range on the tool's own handle before ACE's next call — another user's lock landing between
                // two of ACE's. Needs --trace: it is done inside the tracer's hook. Once.
                string[] armed = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                (long watched, _) = ParseRange(armed[0]);
                (long taken, long takenLength) = ParseRange(armed[1]);
                FileStream lockOn = held ??= new FileStream(lockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
                AceCallTrace.AfterUnlock = offset =>
                {
                    if (offset == watched)
                    {
                        AceCallTrace.AfterUnlock = null;
                        onUnlockResult = $"on-unlock 0x{watched:X}: lock 0x{taken:X} +{takenLength}: {TryLockRange(lockOn, taken, takenLength)}";
                    }
                };
                Console.WriteLine($"armed: at ACE's next unlock of 0x{watched:X}, lock 0x{taken:X} +{takenLength}");
                break;
            case "churn":
                // Connections opened and closed as fast as they go, on three threads at once. On another database
                // than the scenario's own — whose main connection stays open — a close can be a last user's, which
                // deletes the lock file, and an open a first user's.
                string[] churn = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                double churnSeconds = double.Parse(churn[0], System.Globalization.CultureInfo.InvariantCulture);
                string churnString = connectionString.Replace(database, churn.Length > 1 ? Path.GetFullPath(churn[1]) : database);
                int opened = 0, failed = 0;
                Dictionary<string, int> failures = [];
                Thread[] threads = [.. Enumerable.Range(0, 3).Select(_ => new Thread(() =>
                {
                    Stopwatch running = Stopwatch.StartNew();
                    while (running.Elapsed.TotalSeconds < churnSeconds)
                    {
                        try
                        {
                            using OleDbConnection c = new(churnString);
                            c.Open();
                            Interlocked.Increment(ref opened);
                        }
                        catch (Exception ex)
                        {
                            Interlocked.Increment(ref failed);
                            lock (failures)
                            {
                                failures[ex.Message] = failures.GetValueOrDefault(ex.Message) + 1;
                            }
                        }
                    }
                }))];
                foreach (Thread thread in threads)
                {
                    thread.Start();
                }

                foreach (Thread thread in threads)
                {
                    thread.Join();
                }

                Console.WriteLine($"churn: {opened} opened, {failed} failed");
                foreach ((string message, int count) in failures)
                {
                    Console.WriteLine($"  {count} x {message}");
                }

                break;
            case "dao-open":
                if (dao is not null)
                {
                    throw new InvalidOperationException("A DAO database is already open.");
                }

                daoEngine ??= Activator.CreateInstance(Type.GetTypeFromProgID("DAO.DBEngine.120")
                    ?? throw new InvalidOperationException("DAO.DBEngine.120 is not registered."))!;
                HookDao();
                dao = daoEngine.OpenDatabase(database, exclusive, readOnly);
                Console.WriteLine("DAO database open");
                break;
            case "dao-calc":
                string[] calc = rest.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                if (dao is null || calc.Length != 3)
                {
                    throw new ArgumentException("dao-calc needs dao-open first, and <table> <column> <expression>.");
                }

                dynamic tableDef = dao.TableDefs[calc[0]];
                bool calcMemo = calc[2].StartsWith("memo ", StringComparison.OrdinalIgnoreCase);
                if (calcMemo) calc[2] = calc[2][5..].Trim();
                dynamic field = tableDef.CreateField(calc[1], calcMemo ? 12 : 4);   // dbMemo, dbLong
                field.Expression = calc[2];
                tableDef.Fields.Append(field);
                Console.WriteLine($"appended calculated column {calc[1]} = {calc[2]} to {calc[0]}");
                break;
            case "dao-compact":
                // <source> <destination>: DBEngine.CompactDatabase, on any database — the scenario's own (in use), or
                // another nobody has open. The trace carries every file's calls.
                string[] compact = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (compact.Length != 2)
                {
                    throw new ArgumentException("dao-compact needs <source> <destination>.");
                }

                daoEngine ??= Activator.CreateInstance(Type.GetTypeFromProgID("DAO.DBEngine.120")
                    ?? throw new InvalidOperationException("DAO.DBEngine.120 is not registered."))!;
                HookDao();
                daoEngine.CompactDatabase(Path.GetFullPath(compact[0]), Path.GetFullPath(compact[1]));
                Console.WriteLine($"compacted {compact[0]} into {compact[1]}");
                break;
            case "dao-close":
                if (dao is null)
                {
                    throw new InvalidOperationException("No DAO database is open.");
                }

                dao.Close();
                dao = null;
                Console.WriteLine("DAO database closed");
                break;
            case "ado":
                // An ADO connection: one more OLE DB user of the process, and the only kind whose session properties
                // can be set once it is open (`control`).
                string adoExtra = "";
                if (rest.IndexOf(' ') is > 0 and int adoNameEnd)
                {
                    adoExtra = rest[(adoNameEnd + 1)..].Trim().TrimEnd(';') + ";";
                    rest = rest[..adoNameEnd];
                }

                if (rest.Length == 0 || adoConnections.ContainsKey(rest))
                {
                    throw new ArgumentException("ado needs a new name.");
                }

                dynamic adoNew = Activator.CreateInstance(Type.GetTypeFromProgID("ADODB.Connection")
                    ?? throw new InvalidOperationException("ADODB.Connection is not registered."))!;
                adoNew.Open(adoExtra + connectionString);
                adoConnections[rest] = adoNew;
                Console.WriteLine($"ADO connection '{rest}' open");
                break;
            case "adox-guid":
                // <ado name> <table>: through ADOX on an ado connection, create a table (Id, V LONG) whose Id is a
                // replication id — a GUID column with Jet OLEDB:AutoGenerate — which neither SQL DDL nor DAO makes.
                string[] adox = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (adox.Length != 2 || !adoConnections.TryGetValue(adox[0], out dynamic? adoxOn))
                {
                    throw new ArgumentException("adox-guid needs the name of an ado connection and a table name.");
                }

                dynamic catalog = Activator.CreateInstance(Type.GetTypeFromProgID("ADOX.Catalog")
                    ?? throw new InvalidOperationException("ADOX.Catalog is not registered."))!;
                catalog.ActiveConnection = adoxOn;
                dynamic guidTable = Activator.CreateInstance(Type.GetTypeFromProgID("ADOX.Table")!)!;
                guidTable.Name = adox[1];
                guidTable.ParentCatalog = catalog;
                guidTable.Columns.Append("Id", 72);   // adGUID
                guidTable.Columns["Id"].Properties["Jet OLEDB:AutoGenerate"].Value = true;
                guidTable.Columns.Append("V", 3);     // adInteger
                catalog.Tables.Append(guidTable);
                Console.WriteLine($"created table {adox[1]} (Id a replication id)");
                break;
            case "control":
                string[] control = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (control.Length != 2 || !adoConnections.TryGetValue(control[0], out dynamic? controlled))
                {
                    throw new ArgumentException("control needs the name of an ado connection and a value.");
                }

                try
                {
                    controlled.Properties["Jet OLEDB:Connection Control"].Value = int.Parse(control[1]);
                }
                finally
                {
                    Console.WriteLine($"Connection Control of '{control[0]}' reads {controlled.Properties["Jet OLEDB:Connection Control"].Value}");
                }

                break;
            case "ado-prop":
                // ado-prop <name> <property>=<value>: a session property of the Jet provider, e.g.
                // `ado-prop x Jet OLEDB:Flush Transaction Timeout=100`. Prints what it reads back.
                int propNameEnd = rest.IndexOf(' ');
                int propEquals = rest.LastIndexOf('=');
                if (propNameEnd <= 0 || propEquals <= propNameEnd
                    || !adoConnections.TryGetValue(rest[..propNameEnd], out dynamic? propOwner))
                {
                    throw new ArgumentException("ado-prop needs the name of an ado connection and <property>=<value>.");
                }

                string propName = rest[(propNameEnd + 1)..propEquals].Trim();
                string propText = rest[(propEquals + 1)..].Trim();
                try
                {
                    if (propText.Length != 0)
                    {
                        propOwner.Properties[propName].Value = bool.TryParse(propText, out bool propFlag)
                            ? (object)propFlag
                            : int.Parse(propText);
                    }
                }
                finally
                {
                    Console.WriteLine($"{propName} of '{rest[..propNameEnd]}' reads {propOwner.Properties[propName].Value}");
                }

                break;
            case "ado-exec":
                // ado-exec <name> <sql>: run a statement on an ado connection; a SELECT's rows are read and counted.
                int execNameEnd = rest.IndexOf(' ');
                if (execNameEnd <= 0 || !adoConnections.TryGetValue(rest[..execNameEnd], out dynamic? executor))
                {
                    throw new ArgumentException("ado-exec needs the name of an ado connection and a statement.");
                }

                string adoSql = rest[(execNameEnd + 1)..].Trim();
                if (adoSql.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
                {
                    dynamic adoRows = executor.Execute(adoSql);
                    int adoCount = 0;
                    var adoFirst = new List<string>();
                    while (!adoRows.EOF)
                    {
                        for (int f = 0; f < adoRows.Fields.Count; f++)
                        {
                            object? adoValue = adoRows.Fields[f].Value;
                            if (adoCount == 0)
                            {
                                adoFirst.Add(adoValue is string adoText && adoText.Length > 40 ? $"{adoText.Length} chars" : $"{adoValue}");
                            }
                        }

                        adoCount++;
                        adoRows.MoveNext();
                    }

                    adoRows.Close();
                    Console.WriteLine($"{adoCount} row(s); first: {string.Join(" | ", adoFirst)}");
                }
                else
                {
                    object adoAffected = 0;
                    executor.Execute(adoSql, ref adoAffected, 0x80 /* adExecuteNoRecords */);
                    Console.WriteLine($"done; records affected: {adoAffected}");
                }

                break;
            case "ado-refresh":
                // ado-refresh <name>: JRO.JetEngine.RefreshCache on an ado connection.
                if (!adoConnections.TryGetValue(rest, out dynamic? adoRefreshing))
                {
                    throw new ArgumentException($"No ado connection is named '{rest}'.");
                }

                dynamic jro = Activator.CreateInstance(Type.GetTypeFromProgID("JRO.JetEngine", throwOnError: true)!)!;
                jro.RefreshCache(adoRefreshing);
                Console.WriteLine("cache refreshed");
                break;
            case "ado-begin":
            case "ado-commit":
            case "ado-rollback":
                if (!adoConnections.TryGetValue(rest, out dynamic? adoTransacting))
                {
                    throw new ArgumentException($"No ado connection is named '{rest}'.");
                }

                if (command == "ado-begin")
                {
                    adoTransacting.BeginTrans();
                }
                else if (command == "ado-commit")
                {
                    adoTransacting.CommitTrans();
                }
                else
                {
                    adoTransacting.RollbackTrans();
                }

                Console.WriteLine("done");
                break;
            case "ado-close":
                if (!adoConnections.Remove(rest, out dynamic? adoClosed))
                {
                    throw new ArgumentException($"No ado connection is named '{rest}'.");
                }

                adoClosed.Close();
                Console.WriteLine($"ADO connection '{rest}' closed");
                break;
            case "control-race":
                // <rounds> <threads> [open|@<unix seconds>]: each thread, an apartment of its own, has an ADO connection of its own.
                // Each round they set Connection Control to 1 at the same moment and then back to 2 — with `open`, each
                // instead opens its connection at that moment and closes it after — so that the trace shows whether
                // one connection's check can fall inside another's.
                string[] race = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                int raceRounds = int.Parse(race[0]), raceThreads = int.Parse(race[1]);
                bool raceOpen = race.Length > 2 && race[2] == "open";

                // "@<unix seconds>": the setters start at that moment, their connections open — so that two processes
                // given the same moment race each other.
                DateTimeOffset? raceAt = race.Length > 2 && race[2].StartsWith('@')
                    ? DateTimeOffset.FromUnixTimeSeconds(long.Parse(race[2][1..]))
                    : null;
                using (Barrier barrier = new(raceThreads))
                {
                    Dictionary<string, int> raceResults = [];
                    Thread[] racers = [.. Enumerable.Range(0, raceThreads).Select(_ =>
                    {
                        Thread thread = new(() =>
                        {
                            Type adoType = Type.GetTypeFromProgID("ADODB.Connection")!;
                            dynamic? racer = null;
                            for (int round = 0; round < raceRounds; round++)
                            {
                                string result = "ok";
                                if (!raceOpen && racer is null)
                                {
                                    racer = Activator.CreateInstance(adoType)!;
                                    racer.Open(connectionString);
                                    if (raceAt is { } at && at > DateTimeOffset.UtcNow)
                                    {
                                        Thread.Sleep(at - DateTimeOffset.UtcNow);
                                    }
                                }

                                barrier.SignalAndWait();
                                try
                                {
                                    if (raceOpen)
                                    {
                                        racer = Activator.CreateInstance(adoType)!;
                                        racer.Open(connectionString);
                                    }
                                    else
                                    {
                                        racer!.Properties["Jet OLEDB:Connection Control"].Value = 1;
                                    }
                                }
                                catch (Exception ex)
                                {
                                    result = ex.Message;
                                }

                                barrier.SignalAndWait();
                                try
                                {
                                    if (raceOpen)
                                    {
                                        racer!.Close();
                                        racer = null;
                                    }
                                    else
                                    {
                                        racer!.Properties["Jet OLEDB:Connection Control"].Value = 2;
                                    }
                                }
                                catch (Exception ex)
                                {
                                    result += " / " + ex.Message;
                                }

                                lock (raceResults)
                                {
                                    raceResults[result] = raceResults.GetValueOrDefault(result) + 1;
                                }
                            }

                            try
                            {
                                racer?.Close();
                            }
                            catch (Exception)
                            {
                                // closed already
                            }
                        });
                        thread.SetApartmentState(ApartmentState.STA);
                        return thread;
                    })];
                    foreach (Thread thread in racers)
                    {
                        thread.Start();
                    }

                    foreach (Thread thread in racers)
                    {
                        thread.Join();
                    }

                    foreach ((string message, int count) in raceResults)
                    {
                        Console.WriteLine($"  {count} x {message}");
                    }
                }

                break;
            case "connect":
            case "use":
                string connectExtra = "";
                if (command == "connect" && rest.IndexOf(' ') is > 0 and int nameEnd)
                {
                    connectExtra = rest[(nameEnd + 1)..].Trim().TrimEnd(';') + ";";
                    rest = rest[..nameEnd];
                }

                if (rest.Length == 0 || rest.Equals(current, StringComparison.OrdinalIgnoreCase)
                    || parked.ContainsKey(rest) != (command == "use"))
                {
                    throw new ArgumentException(
                        command == "use" ? $"No other connection is named '{rest}'." : "connect needs a new name.");
                }

                OleDbConnection next = command == "use"
                    ? parked[rest].Connection
                    : new OleDbConnection(connectExtra + connectionString);
                if (command == "connect")
                {
                    next.Open();
                }

                parked[current] = (connection!, transaction, heldCommand, heldReader);
                (connection, transaction, heldCommand, heldReader) =
                    command == "use" ? parked[rest] : (next, null, null, null);
                parked.Remove(rest);
                current = rest;
                Console.WriteLine($"current connection: {current}");
                break;
            case "idle":
                Console.WriteLine($"sleeping {rest} s");
                Thread.Sleep(TimeSpan.FromSeconds(double.Parse(rest, System.Globalization.CultureInfo.InvariantCulture)));
                break;
            case "mark":
                Console.WriteLine($"marker '{rest}' (the begin/end markers around this command carry it)");
                break;
            case "kill":
                Console.WriteLine("killing the process without closing anything");
                AceCallTrace.Flush();
                Process.GetCurrentProcess().Kill();
                break;
            case "close":
            case "quit":
                exitCode = 0;
                break;
            default:
                Console.WriteLine($"unknown command '{command}'. Try help.");
                break;
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"ERROR in '{line}':");
        PrintException(ex, Console.Out);
    }

    stopwatch.Stop();
    if (Interlocked.Exchange(ref onUnlockResult, null) is { } fired)
    {
        Console.WriteLine(fired);
    }

    Console.WriteLine($"({line}: {stopwatch.Elapsed.TotalMilliseconds:F1} ms)");

    if (exitCode == 0)
    {
        try
        {
            // Closing with a transaction open rolls it back; say so, do not hide it.
            if (transaction is not null)
            {
                Console.WriteLine("closing with a transaction still open (it is rolled back by the close)");
            }

            if (heldReader is not null)
            {
                Console.WriteLine("closing with a reader still open (it is disposed first)");
                CloseReader();
            }

            foreach (dynamic ado in adoConnections.Values)
            {
                ado.Close();
            }

            connection.Close();
            connection.Dispose();
            foreach ((OleDbConnection other, _, OleDbCommand? otherCommand, OleDbDataReader? otherReader) in parked.Values)
            {
                otherReader?.Dispose();
                otherCommand?.Dispose();
                other.Close();
                other.Dispose();
            }

            Console.WriteLine("connection closed");
        }
        catch (Exception ex)
        {
            Console.WriteLine("ERROR closing:");
            PrintException(ex, Console.Out);
        }

        Marker("end", line);
        AceCallTrace.Unhook();
        AceCallTrace.Flush();
        held?.Dispose();
        heldDatabase?.Dispose();
        return 0;
    }

    Marker("end", line);
    AceCallTrace.Flush();
}

// ---------------------------------------------------------------------------------------------------------------

void Marker(string phase, string commandLine)
{
    // Probes a file that does not exist: ProcMon records a CreateFile / QueryOpen with NAME NOT FOUND on a path
    // containing the database file name, and nothing is created.
    string cmd = Sanitize(commandLine, 60);
    string path = $"{database}.mark.{label}.{++sequence:D4}.{phase}.{cmd}";
    try
    {
        AceCallTrace.Marker(path);
        _ = File.Exists(path);
    }
    catch (Exception ex)
    {
        Console.WriteLine($"(marker failed: {ex.Message})");
    }
}

static void PokeDatabase(string path, long offset, byte[] bytes)
{
    using var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
    file.Seek(offset, SeekOrigin.Begin);
    file.Write(bytes);
}

static string Sanitize(string text, int max)
{
    StringBuilder sb = new();
    foreach (char c in text)
    {
        sb.Append(char.IsAsciiLetterOrDigit(c) || c is '-' ? c : '_');
        if (sb.Length >= max)
        {
            break;
        }
    }

    return sb.ToString();
}

static void PrintException(Exception ex, TextWriter output)
{
    for (Exception? e = ex; e is not null; e = e.InnerException)
    {
        output.WriteLine($"  {e.GetType().FullName}: {e.Message}");
        if (e is System.Runtime.InteropServices.COMException com)
        {
            // DAO's error number is the low word of the HRESULT (0x800A0000 + number).
            output.WriteLine($"    HRESULT 0x{com.ErrorCode:X8}: DAO error {com.ErrorCode & 0xFFFF}");
        }

        if (e is OleDbException ole)
        {
            output.WriteLine($"    ErrorCode (HRESULT): 0x{ole.ErrorCode:X8}");
            for (int i = 0; i < ole.Errors.Count; i++)
            {
                OleDbError err = ole.Errors[i];
                output.WriteLine(
                    $"    Errors[{i}]: NativeError={err.NativeError} SQLState={err.SQLState} Source={err.Source}");
                output.WriteLine($"      Message: {err.Message}");
            }
        }
    }
}

// DAO's own module loads with its engine object: hook it before it opens anything.
static void HookDao()
{
    if (AceCallTrace.Active && AceCallTrace.HookLoadedModules() is { Count: > 0 } hooked)
    {
        Console.WriteLine($"hooked     : {string.Join(", ", hooked)}");
    }
}

// "<offset> <length>": the offset decimal or 0x-prefixed hex, the length 1 when left out.
static (long Offset, long Length) ParseRange(string text)
{
    string[] parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length is 0 or > 2)
    {
        throw new ArgumentException("A range is <offset> [length].");
    }

    long offset = parts[0].StartsWith("0x", StringComparison.OrdinalIgnoreCase)
        ? Convert.ToInt64(parts[0][2..], 16)
        : long.Parse(parts[0]);
    return (offset, parts.Length == 2 ? long.Parse(parts[1]) : 1);
}

static string TryLockRange(FileStream file, long offset, long length)
{
    try
    {
        file.Lock(offset, length);
        return "granted";
    }
    catch (IOException)
    {
        return "REFUSED";
    }
}

void DumpLockFile()
{
    if (!File.Exists(lockFilePath))
    {
        Console.WriteLine($"{lockFilePath}: no such file");
        return;
    }

    try
    {
        using FileStream file = new(lockFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        Console.WriteLine($"{lockFilePath}: {bytes.Length} bytes");
        for (int i = 0; i < bytes.Length; i += 16)
        {
            ReadOnlySpan<byte> row = bytes.AsSpan(i, Math.Min(16, bytes.Length - i));
            Console.WriteLine($"  {i:X4}  {Convert.ToHexString(row)}  {Encoding.Latin1.GetString(row).Replace('\0', '.')}");
        }
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        Console.WriteLine($"{lockFilePath}: {ex.Message}");
    }
}

static int RequireId(string text)
    => int.TryParse(text, out int id) ? id : throw new ArgumentException("This command needs a numeric <id>.");

OleDbTransaction RequireTransaction()
    => transaction ?? throw new InvalidOperationException("No transaction is open.");

OleDbCommand NewCommand(string sql)
{
    OleDbCommand cmd = connection!.CreateCommand();
    cmd.CommandText = sql;
    cmd.Transaction = transaction;
    return cmd;
}

void Execute(string sql)
{
    Console.WriteLine($"run: {sql}");
    using OleDbCommand cmd = NewCommand(sql);
    int affected = cmd.ExecuteNonQuery();
    Console.WriteLine($"rows affected: {affected}");
}

OleDbDataReader RequireReader()
    => heldReader ?? throw new InvalidOperationException("No reader is open.");

void OpenReader(string sql, bool readFirst = true)
{
    if (heldReader is not null)
    {
        throw new InvalidOperationException("A reader is already open; reader-close it first.");
    }

    Console.WriteLine($"run: {sql}");
    OleDbCommand cmd = NewCommand(sql);
    try
    {
        OleDbDataReader reader = cmd.ExecuteReader();
        heldCommand = cmd;
        heldReader = reader;
        Console.WriteLine(readFirst
            ? $"reader open; first row read: {reader.Read()} ({reader.FieldCount} columns)"
            : $"reader open; no row read ({reader.FieldCount} columns)");
    }
    catch
    {
        if (heldReader is null)
        {
            cmd.Dispose();
        }

        throw;
    }
}

void CloseReader()
{
    if (heldReader is null)
    {
        throw new InvalidOperationException("No reader is open.");
    }

    heldReader.Dispose();
    heldCommand!.Dispose();
    heldReader = null;
    heldCommand = null;
    Console.WriteLine("reader closed");
}

int ReadAll(string sql)
{
    Console.WriteLine($"run: {sql}");
    using OleDbCommand cmd = NewCommand(sql);
    using OleDbDataReader reader = cmd.ExecuteReader();
    int rows = 0;
    long chars = 0;
    var shown = new List<string>();
    while (reader.Read())
    {
        rows++;
        var fields = new List<string>();
        for (int i = 0; i < reader.FieldCount; i++)
        {
            object value = reader.GetValue(i);
            chars += value is string s ? s.Length : value is byte[] b ? b.Length : 0;
            fields.Add(value is string text && text.Length > 20 ? $"{text.Length}ch" : value is byte[] bytes ? $"{bytes.Length}b" : $"{value}");
        }

        if (rows <= 12)
        {
            shown.Add(string.Join(",", fields));
        }
    }

    Console.WriteLine($"rows read: {rows} ({reader.FieldCount} columns, {chars} chars/bytes of text and binary)");
    if (shown.Count > 0)
    {
        Console.WriteLine($"rows: {string.Join(" ; ", shown)}");
    }
    return rows;
}

bool TableExists(string table)
{
    DataTable tables = connection!.GetOleDbSchemaTable(OleDbSchemaGuid.Tables, [null, null, table, "TABLE"])!;
    return tables.Rows.Count > 0;
}

void Setup()
{
    if (TableExists("LockT"))
    {
        Console.WriteLine("LockT already exists; skipping.");
        return;
    }

    Execute("CREATE TABLE LockT (Id AUTOINCREMENT PRIMARY KEY, Grp LONG, Txt TEXT(50), Notes MEMO)");
    Execute("CREATE INDEX IX_LockT_Grp ON LockT (Grp)");
    Insert(200);
}

void Insert(int count)
{
    Console.WriteLine($"run: {count} x INSERT INTO LockT (Grp, Txt, Notes) VALUES (?, ?, ?)");
    for (int i = 0; i < count; i++)
    {
        using OleDbCommand cmd = NewCommand("INSERT INTO LockT (Grp, Txt, Notes) VALUES (?, ?, ?)");
        int n = random.Next(1, 1000);
        cmd.Parameters.Add("grp", OleDbType.Integer).Value = n % 20;
        cmd.Parameters.Add("txt", OleDbType.VarWChar, 50).Value = $"row {n} from {label}";
        // A literal in Jet SQL tops out at 255 characters, so the memo goes in as a parameter.
        cmd.Parameters.Add("notes", OleDbType.LongVarWChar).Value = new string((char)('a' + n % 26), 3000);
        cmd.ExecuteNonQuery();
    }

    using OleDbCommand identity = NewCommand("SELECT @@IDENTITY");
    Console.WriteLine($"inserted {count}; @@IDENTITY = {identity.ExecuteScalar()}");
}

void Select(string table)
{
    ReadAll($"SELECT * FROM [{table.Trim('[', ']')}]");
}

void Memo(int id)
{
    Console.WriteLine($"run: SELECT Notes FROM LockT WHERE Id = {id}");
    using OleDbCommand cmd = NewCommand($"SELECT Notes FROM LockT WHERE Id = {id}");
    object? value = cmd.ExecuteScalar();
    Console.WriteLine(value is null ? "no such row" : $"Notes: {(value as string)?.Length ?? 0} chars");
}

void Update(int id)
{
    string text = $"upd {label} {DateTime.Now:HH:mm:ss.fff}";
    Execute($"UPDATE LockT SET Txt = '{text}' WHERE Id = {id}");
}
