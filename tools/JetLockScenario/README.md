# jetlockscenario

Drives the real Access engine (ACE) over OLE DB one command at a time, so a person can run two copies side by side in
two consoles, interleave steps by hand, and capture how ACE places byte-range locks with Process Monitor. Decode the
capture with [`tools/JetLockTrace`](../JetLockTrace/README.md). Windows only; needs an ACE OLE DB provider
(`Microsoft.ACE.OLEDB.16.0`, else `12.0`).

**Work on a copy.** ACE writes to any file it opens. The tool refuses a path containing `JetProviderExceptionTests`
(where the Northwind fixture lives).

## Build and run

x64 by default; the process bitness must match the installed ACE, so build x86 when that is what you have.

```
dotnet build tools/JetLockScenario                      # x64  -> bin\x64\Debug\net11.0-windows7.0\
dotnet build tools/JetLockScenario -p:Platform=x86      # x86  -> bin\x86\Debug\net11.0-windows7.0\

jetlockscenario <database> [--exclusive] [--read-only] [--locking page|row] [--name <label>] [--trace <file.csv>]
                [--extra <text>] [--hold <offset>:<length>]... [--hold-share <share>] [--hold-db <share>] [--dao-first]
                [--computer-name <hex>] [--delete-lock-file-after-close <n>] [--poke <offset>:<hex>]...
jetlockscenario --merge <out.csv> <trace.csv> <trace.csv>...
```

| Option | |
|---|---|
| `--exclusive` | `Mode=Share Exclusive`. |
| `--read-only` | `Mode=Read`. |
| `--locking page\|row` | `Jet OLEDB:Database Locking Mode` 0 (page) or 1 (row). ACE honours it for the first opener of the file only. |
| `--name <label>` | Names this copy in the markers. Default: the process ID. |
| `--trace <file.csv>` | Record ACE's own file calls to `<file.csv>`: see [Tracing without ProcMon](#tracing-without-procmon). |
| `--extra <text>` | Text added to the connection string, e.g. `"Jet OLEDB:System database=wg.mdw;User ID=Zoë"`. |
| `--hold <offset>:<length>` | Before the first connection, open the lock file on a handle of the tool's own (creating it when missing) and lock this range on it: "another user" in the process, whose locks ACE's connections meet as another process's. Repeatable; the offset decimal or `0x` hex. |
| `--hold-share none\|read\|readwrite` | Open that handle sharing the lock file so (default `readwrite`): a lock file ACE cannot open. |
| `--hold-db none\|read\|readwrite` | Before the first connection, open the database for reading on a handle of the tool's own, sharing it so: another program that has the file open. |
| `--dao-first` | Open a DAO database on the file before the first OLE DB connection (`dao-open` opens one after it). |
| `--main <database>` | Open the OLE DB connection on this other database, leaving the scenario's own to DAO: with `--dao-first --exclusive`, DAO then opens it exclusively and alone (an exclusive DAO open and an OLE DB connection of one process refuse each other, 3045). |
| `--computer-name <hex>` | With `--trace`: give ACE these bytes as the computer name (`GetComputerNameA`) — the one call whose answer the tracer changes — to see what it writes in its lock-file record. |
| `--delete-lock-file-after-close <n>` | With `--trace`: delete the lock file right after ACE's `n`th close of a handle on it — another user's close landing between ACE's two opens of the lock file. |
| `--poke <offset>:<hex>` | Before anything opens the database, write these bytes into it at `offset` (decimal or `0x` hex): a commit slot left at a value of interest, e.g. `--poke 0xE02:0000`. Repeatable. |
| `--merge <out> <in>...` | Instead of running a scenario, merge trace files into one in time order. |

It opens one `OleDbConnection` (`main`) and keeps it for the whole session, and prints the provider, the exact
connection string and the process ID. `connect <name>` opens further connections in the same process. Commands are
read from stdin, one per line, so a scenario file can be piped in and run unattended; the open itself is bracketed
by `open` markers.

## Commands

| Command | |
|---|---|
| `setup` | Create `LockT (Id AUTOINCREMENT PRIMARY KEY, Grp LONG, Txt TEXT(50), Notes MEMO)` with an index on `Grp` and 200 rows of ~3000-character memos. Skipped if the table exists. |
| `select [table]` | `SELECT *`, reading every row and every column (default `LockT`); prints the row count. |
| `memo <id>` | Read `Notes` of one row. |
| `update <id>` | `UPDATE LockT SET Txt = ... WHERE Id = <id>`. |
| `insert [n]` | `n` single-row INSERTs (default 1); prints `@@IDENTITY`. |
| `delete <id>` | Delete one row. |
| `begin` / `commit` / `rollback` | An `OleDbTransaction`; later commands run inside it until committed or rolled back. |
| `nest` | Begin a transaction nested in the open one (`OleDbTransaction.Begin`); `commit` / `rollback` then end the innermost. Do not switch connections while one is open. |
| `disconnect <name>` | Close another connection of this process (not the current one): that user leaves while the process goes on. |
| `ddl-index` | `CREATE INDEX` on `LockT(Txt)`. |
| `ddl-alter` | `ALTER TABLE LockT ADD COLUMN` (a new column each time). |
| `ddl-drop` | Create `LockScratch` if absent, then `DROP TABLE` it. |
| `sql <statement>` | Any SQL: a reader when it starts with `SELECT` — its first twelve rows are printed, a text over 20 characters as its length — otherwise `ExecuteNonQuery`. |
| `reader-open [sql]` | `ExecuteReader` (default `SELECT * FROM LockT`), read one row, and keep the command and reader open across later commands. An error if a reader is already open. |
| `reader-exec [sql]` | `ExecuteReader` as `reader-open`, reading no row. |
| `reader-read [n]` | `Read()` `n` more rows of the held reader (default 1), fetching no column. |
| `reader-get <ordinal>` | `GetValue` of one column of the held reader's current row; prints its length or value. |
| `reader-close` | Dispose the held reader and its command. An error if none is open. |
| `scalar <sql>` | `ExecuteScalar`. |
| `dao-rs <name> <table\|dynaset\|snapshot\|forward> [ro] [denywrite] [denyread] [pess\|opt] <source>` | After `dao-open`: `OpenRecordset` of a table or a query, kept open under `name`: read-only with `ro`, `dbDenyWrite` / `dbDenyRead` with those words, and `LockEdits` set true (`pess`) or false (`opt`) once it is open. |
| `dao-rs-move <name> [n]` / `dao-rs-first <name>` / `dao-rs-get <name> <field>` / `dao-rs-close <name>` | `MoveNext` `n` times; `MoveFirst`; read one field of the current row; `Close`. |
| `dao-rs-seek <name> <index> <integer>` | Set the table-type recordset's `Index` and `Seek "="` the key. |
| `dao-rs-edit <name>` / `dao-rs-addnew <name>` / `dao-rs-set <name> <field> <value>` / `dao-rs-update <name>` / `dao-rs-cancel <name>` / `dao-rs-delete <name>` | `Edit`; `AddNew`; assign a field (`null`, an integer, `len:<n>` for a text of `n` characters, or text); `Update`; `CancelUpdate`; `Delete`. |
| `dao-begin` / `dao-commit` / `dao-rollback` | `BeginTrans`, `CommitTrans`, `Rollback` on the DAO engine's default workspace. |
| `dao-exec <sql>` | `Database.Execute` with `dbFailOnError`. |
| `dao-field <table> <column>` / `dao-rename <table> <new name>` | A design change through the DAO database's `TableDef`: append a `LONG` column; rename the table. |
| `dao-table <table> <counter\|random\|complex>` | Through the DAO database, create a table `(Id, V LONG)` whose `Id` is an AutoNumber of that kind — sequential, or random (`GenUniqueID()`) — or, for `complex`, a plain `LONG` beside a multi-value column `Tags`: kinds SQL DDL cannot make. |
| `adox-guid <ado name> <table>` | Through ADOX on an `ado` connection, create a table `(Id, V LONG)` whose `Id` is a replication id: a `GUID` column with `Jet OLEDB:AutoGenerate`, which neither SQL DDL nor DAO makes. |
| `connect <name> [text]` | Open another connection in this process, with the same connection string — `text`, when given, put before it (`connect ro Mode=Read;`) — and make it the current one. Each connection has its own transaction and held reader. |
| `lock <offset> [length]` / `unlock <offset> [length]` | Take or let go of a range of the lock file on the tool's own handle (opened on first use); prints `granted` or `REFUSED`. A refusal of a one-byte range shows ACE holds it. |
| `db-lock <offset> [length]` / `db-unlock <offset> [length]` | Take or let go of a range of the database itself on a handle of the tool's own: ACE's reads and writes of those bytes then fail with `ERROR_LOCK_VIOLATION` — a write the file refuses (`db-lock 0x164000 4096`: page 0x164). |
| `lockfile` | Print the lock file's bytes as hex and text. |
| `poke <offset> <hex>` | Write bytes into the database on a handle of the tool's own while ACE has it open shared: another user's write, e.g. a slot of the commit table (`poke 0xE02 0000`). |
| `peek <offset> [length]` | Print bytes of the database as the file holds them now, and its length (`peek 0xE00 8`: the first four commit slots). |
| `ado <name> [text]` / `ado-close <name>` | Open, or close, an ADO connection in this process, with the same connection string (`text`, when given, put before it): one more user, and the only kind whose session properties can be set once it is open. |
| `ado-prop <name> <property>=<value>` | Set a session property of the Jet provider on an `ado` connection and print what it reads back — an integer, or `true`/`false`; with no value, only read it. E.g. `ado-prop x Jet OLEDB:Flush Transaction Timeout=1500`, `ado-prop x Jet OLEDB:Implicit Commit Sync=true` (also `User Commit Sync`, `Shared Async Delay`, `Exclusive Async Delay`, `Page Timeout`, `Lock Retry`, `Lock Delay`): the engine's settings, for this session. |
| `ado-exec <name> <sql>` | Run a statement on an `ado` connection; a `SELECT`'s rows are read, every field, and the first row printed; any other statement prints its records affected. |
| `ado-refresh <name>` | `JRO.JetEngine.RefreshCache` on an `ado` connection (JRO is not registered beside a 64-bit ACE: the command then prints that error). |
| `dao-idle [refresh]` | `DBEngine.Idle` — with `refresh`, `dbRefreshCache`: the DAO user reads the commit slots at once. |
| `dao-option <number> <value>` | `DBEngine.SetOption`, before or after `dao-open` (6 is `dbPageTimeout`, in milliseconds). |
| `ado-begin <name>` / `ado-commit <name>` / `ado-rollback <name>` | A transaction on an `ado` connection. |
| `control <name> <1\|2>` | Set `Jet OLEDB:Connection Control` on an `ado` connection — 1 bars new connections, 2 admits them — and print the value it reads back. |
| `control-race <rounds> <threads> [open\|@<unix seconds>]` | Threads, each with an ADO connection of its own, setting `Connection Control` to 1 at the same moment and then back to 2, `rounds` times; prints the outcomes. With `open`, each instead opens a connection at that moment and closes it after. With `@<unix seconds>` the setters start at that moment, so that two processes given the same one race each other. |
| `on-unlock <offset> <offset2> [length]` | With `--trace`: the next time ACE unlocks a range starting at `offset`, lock the other range on the tool's own handle before ACE's next call — another user's lock landing between two of ACE's. Once; the result is printed after the command it fired in. |
| `dao-compact <source> <destination>` | `DBEngine.CompactDatabase` of any database into a new file; the trace carries every file's calls. |
| `dao-open` / `dao-close` | Open (and keep) or close a DAO database on the file in this process: one more Jet user, traced like the rest. |
| `dao-calc <table> <column> [memo] <expression>` | Through the DAO database, append a calculated `LONG` column to a table — a design change SQL cannot make. With `memo` the column is a Memo (ACE's OLE DB provider then fails every statement on the table with *"Property not found."*: such a column needs more than its expression). |
| `churn <seconds> [database]` | Open and close connections as fast as they go on three threads at once for that long, on `database` when given (so that every close can be a last user's) or on the scenario's own; prints how many opened and what failed. |
| `use <name>` | Make another connection of this process current; the first is `main`. The prompt shows which is current. |
| `idle <seconds>` | Sleep. |
| `mark <label>` | Emit a marker only. |
| `kill` | Terminate the process at once, closing nothing: a crash, mid-transaction if one is open. |
| `close` / `quit` | Dispose a held reader, close the connection and exit. |
| `help` | List the commands. |

Every command prints what it ran and the time it took. An error prints the full exception text and, for an
`OleDbException`, each error's `NativeError`, `SQLState`, `Source` and message and the HRESULT — for a DAO error
(a `COMException`) the HRESULT and DAO's error number, its low word — and does not end the
session: the exact ACE text on a lock conflict is the thing being measured.

## Markers

Before and after every command (not `help`) the tool probes, with `File.Exists`, a file that does not exist:

```
<database full path>.mark.<name>.<seq>.<begin|end>.<command, non-filename characters as _>
```

ProcMon records it as a `CreateFile`/`QueryOpen` with `NAME NOT FOUND` on a path containing the database file name, so
it lands in the same capture as the locks. Nothing is created. `JetLockTrace` turns these rows into separators, and
with `--held` prints the locks still held at each `end` marker. After `kill` there is a `begin` marker and no `end`.

## Tracing without ProcMon

ACE runs inside the process that uses it, so the tool can record ACE's file calls itself. With `--trace <file.csv>`
it loads the provider before the open and hooks two layers, each hook calling the real function, recording the call
and returning the real result:

- **The file API**, for opens, deletes, file-pointer moves, sizes and flushes: the import-table entries of every
  module that is not Windows', .NET's or its own (ACECORE.DLL, ACEOLEDB.DLL, the `mso*` DLLs, the Click-to-Run
  layer, `oledb32.dll`).
- **The system calls** `NtReadFile`, `NtWriteFile`, `NtLockFile`, `NtUnlockFile` and `NtClose`, for reads, writes,
  byte-range locks and closes: the import-table entries of `kernel32.dll` and `kernelbase.dll`, which every caller
  in the process passes — ACE through its imports, and .NET code (LibRed) through none. Each sits behind a filter of
  x64 machine code that sends on to the hook only a call on a handle whose open was recorded: no other call in the
  process reaches managed code (a thread being torn down still closes handles, and can run none). `NtCreateFile`
  is hooked the same way behind a filter on the calling thread, for a caller that opens files through no import
  table (`AceCallTrace.WatchOpensOfThisThread`, which `test/LibRed.Engine.AccessTests`' `LockOrderParityAccessTests`
  sets around LibRed's open, with `AceCallTrace.Only` naming its database); the tool itself never sets it.

Nothing ACE does is changed, but for the two options that ask for it (`--computer-name`,
`--delete-lock-file-after-close`) and the `on-unlock` command. Rows are kept in memory and written after each
command, never inside a hook; the hooks are removed before the process exits. The trace runs in an **x64 process
only**: the filters are x64 code.

**What it records**, one row per call, in call order per thread:

| Call | Row (`Operation`) | `Detail` |
|---|---|---|
| `NtLockFile` (`LockFileEx`, `LockFile`) | `LockFile` | `Exclusive`, `Offset`, `Length`, `Fail Immediately` |
| `NtUnlockFile` (`UnlockFileEx`, `UnlockFile`) | `UnlockFileSingle` | `Offset`, `Length` |
| `NtReadFile`, `NtWriteFile` (`ReadFile`, `WriteFile`) | `ReadFile`, `WriteFile` | `Offset` (the call's, else the file pointer), `Length` asked, `Bytes` moved, `Data`: the first 32 bytes as hex |
| `CreateFileW/A` | `CreateFile` | access, disposition, flags, share mode |
| `NtClose` (`CloseHandle`, of a file) | `CloseFile` | |
| `DeleteFileW/A` | `SetDispositionInformationFile` | |
| `SetEndOfFile` | `SetEndOfFileInformationFile` | `EndOfFile` |
| `SetFilePointer(Ex)` | `SetPositionInformationFile` | method, distance, new position |
| `GetFileSize(Ex)` | `QueryStandardInformationFile` | `EndOfFile` |
| `FlushFileBuffers` | `FlushBuffersFile` | |

Every row has the time of day to 100 ns (`GetSystemTimePreciseAsFileTime`, taken just before the real call), the
process name, PID, thread ID (`TID`), the path, the result, the handle (in `Detail`) and the call's `Duration` in
seconds. A refused lock is a row with result `NOT GRANTED`, an unlock of nothing `RANGE NOT LOCKED`, as ProcMon words
them. The scenario markers are rows too. `<file.csv>.hooks.txt` lists every import of every module looked at, with
`[HOOKED]` on those recorded.

The file has a ProcMon CSV export's columns, operation names and `Detail` wording, so `tools/JetLockTrace` decodes it
as it decodes a capture:

```
copy test\JetProviderExceptionTests\Northwind.accdb C:\work\scn.accdb
type scenario.txt | tools\JetLockScenario\bin\x64\Debug\net11.0-windows7.0\jetlockscenario.exe C:\work\scn.accdb --name A --trace C:\work\scn.csv

tools\JetLockTrace\bin\Debug\net10.0\jetlocktrace.exe C:\work\scn.csv --locks-only --canonical --out C:\work\scn.canonical.txt
tools\JetLockTrace\bin\Debug\net10.0\jetlocktrace.exe C:\work\scn.csv --held --out C:\work\scn.held.txt
tools\JetLockTrace\bin\Debug\net10.0\jetlocktrace.exe C:\work\scn.csv --out C:\work\scn.all.txt
```

where `scenario.txt` holds one command per line (`setup`, `update 5`, `idle 1`, …, `close`). Put an `idle` after a
statement whose deferred write (about 500 ms later) or 5-second poll should fall inside the trace.

**Two processes.** Give each its own trace file, then merge them by time and decode the merged file; `--process <pid>`
splits it again:

```
jetlockscenario C:\work\scn.accdb --name A --trace C:\work\a.csv < a.txt
jetlockscenario C:\work\scn.accdb --name B --trace C:\work\b.csv < b.txt
jetlockscenario --merge C:\work\both.csv C:\work\a.csv C:\work\b.csv
jetlocktrace C:\work\both.csv --locks-only --out C:\work\both.locks.txt
```

**Two connections in one process** (`connect`, `use`) share one trace file and one PID. Their rows are told apart by
the handle in `Detail` and by the user number the locks decode to; `jetlocktrace --held` keys on PID and file, so it
lists the two connections' locks together.

### What it can and cannot see compared with a ProcMon capture

**More than ProcMon:** the first 32 bytes of every read and write (a commit slot's value, a page's type), the
handle of every call (two connections of one process told apart), the calls in the order each thread made them
with 100 ns times, and the points the tool itself acts at (`on-unlock`, `--delete-lock-file-after-close`). It
needs no elevation and no second program, so a scenario runs unattended, and `tools/JetLockTrace` reads the file
as it reads a capture: the same columns, operation names and `Detail` wording, the scenario's markers as rows.

**Less than ProcMon:** only this process (another program on the file — Access itself, a second
`jetlockscenario` — needs its own trace, merged with `--merge`, or a ProcMon capture); only the calls listed
above; and, of the file-API calls, only those made through a module's import table: an open ACE were to make
through a function found with `GetProcAddress` is not recorded, nor then any call on that handle (ACECORE.DLL
imports none of `ReadFileEx`, `ReadFileScatter` or the file-mapping functions; check `.hooks.txt` after an ACE
update). ACECORE.DLL does not import `CreateFile` itself: the opens of the database and the lock file are recorded
because the module that makes them for it is hooked too. Queries ProcMon shows that
are not in the table above (`GetFileAttributes`, `GetFileInformationByHandle`, `FindFirstFile`) are not recorded.
The opens Windows' own DLLs and .NET make are not recorded, which is why the markers are written as rows by the tool
itself. A module first loaded during the open is hooked only after it, and the tool prints a warning naming it. A
`kill` writes the rows recorded so far first. Measured with x64 ACE 16 (Microsoft 365), whose trace is row for row
the one the file-API hooks of every call gave before reads, writes, locks and closes were recorded at the system
calls; the trace does not run in an x86 process.

## ProcMon

Filter **Path contains** the database file name (that catches the `.laccdb` lock file and the markers), and include all
processes, or only `jetlockscenario.exe`. Enable **Drop Filtered Events**, run the scenario, then **File > Save >
Comma-Separated Values** with the default columns.

## Worked example: a reader and a writer

Copy a fixture somewhere outside `JetProviderExceptionTests`, start ProcMon with the filter above, then:

```
console 1:  jetlockscenario C:\work\scn.accdb --name A
console 2:  jetlockscenario C:\work\scn.accdb --name B
```

```
A> setup
A> begin
A> update 5          # A now holds whatever an uncommitted update holds
B> select           # does B wait, fail, or read? the error text is printed verbatim
B> update 5         # the same row from the other connection: the conflict, with ACE's own message
A> commit
B> update 5         # now succeeds
A> quit
B> quit
```

Stop the capture, save it as `scn.CSV`, then:

```
dotnet run --project tools/JetLockTrace -- scn.CSV --locks-only --canonical      # step by step
dotnet run --project tools/JetLockTrace -- scn.CSV --held                        # locks still held after each step
dotnet run --project tools/JetLockTrace -- scn.CSV --process jetlockscenario.exe --held
```
