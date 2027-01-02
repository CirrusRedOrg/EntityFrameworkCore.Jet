# LibRed

A from-scratch, fully managed implementation of the Microsoft Jet/ACE database engine — the format behind
Access `.mdb` and `.accdb` files.

LibRed reads, writes and creates those files **directly**. There is no ODBC, no OLE DB, no DAO and no ADOX,
so there is no Access Database Engine to install, no Windows requirement, and no need to match your process
architecture to a driver. It runs on Linux, macOS and ARM64, and its core, engine and EF Core specification
suites run on all of them with no Access engine present anywhere. (A further set of suites exists only to cross-check
LibRed's output against the real Access engine, and runs where that engine is installed.)

It ships with an Entity Framework Core provider.

**[Website and documentation](https://cirrusredorg.github.io/EntityFrameworkCore.Jet/libred/)** |
**[Try it in your browser](https://cirrusredorg.github.io/EntityFrameworkCore.Jet/play/)** — the playground runs the
engine as WebAssembly on a copy of the Northwind sample database, with nothing to install.

## Getting started

```
dotnet add package EntityFrameworkCore.LibRed
```

```csharp
using Microsoft.EntityFrameworkCore;

public class BloggingContext : DbContext
{
    public DbSet<Blog> Blogs => Set<Blog>();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        => optionsBuilder.UseLibRed("data/Blogging.accdb");
}
```

The connection string is the path to the database file — nothing else to configure, and no driver to match.
If the file does not exist, `EnsureCreated()` / `Migrate()` will create it. For a password-protected database,
use the keyed form: `Data Source=data/Blogging.accdb;Password=…`. `Mode` opens the file as it does for ACE's OLE DB
provider: `Mode=Read` opens it read-only, and `Mode=Share Exclusive` keeps everyone else out.

The EF Core provider needs .NET 11 and EF Core 11. The packages beneath it (`LibRed.Ado` and below) also target
.NET 10.

## SQL modes

Because LibRed owns both the SQL generator and the engine that parses the result, it does not have to
restrict itself to what the Access dialect accepts. `UseLibRed` takes an optional `LibRedSqlMode`:

- **`Extended`** (the default) — LibRed's own SQL generator. It emits standard SQL, including constructs
  Access has no syntax for at all: `CROSS`/`OUTER APPLY`, window functions, `OFFSET`/`FETCH` paging,
  `FULL OUTER JOIN`, `CASE`, `COALESCE`, `NULLIF`, and set operations inside subquery predicates.
- **`Compatible`** — the same SQL the `EntityFrameworkCore.Jet` provider generates, so the statements would
  also run against the real Access engine. Use it when the same queries have to work against both.

Either way, a hand-written Access query behaves the way Access does. The mode changes what the provider
generates, not what the engine accepts.

## What works

Reading and writing every page type, full B-tree index maintenance, `CREATE`/`ALTER`/`DROP TABLE`, primary
and foreign keys with referential integrity and cascade actions, `DEFAULT` and table-level `CHECK`
constraints, validation rules set in Access (enforced, not settable through SQL), calculated
columns (they map to EF Core's `ComputedColumnSql`, and scaffold back out of an existing database), views and
stored procedures written the way Access writes them, transactions with real commit and rollback, and text
index keys for both sort-order versions across the whole Basic Multilingual Plane plus the locale sort
orders.

Databases LibRed creates from nothing open cleanly in Access, in any format from Jet 4 (`.mdb`) through
ACE 17, defaulting to the Access 2007 format. Pointed at a database somebody else built, it reads the saved
queries too — an existing Access application's query layer shows up as views.

The ACE 16/17 types `BIGINT` and `DATETIME2` are supported, including raising a file's format version when
DDL introduces one — which is what Access itself does.

Encrypted databases are handled both ways: reading and writing Agile (AES-256-CBC/SHA-512), Office Standard
AES-256 and RC4, and the legacy Jet page encoding, plus setting, changing and removing passwords.

## Status and limitations

11.0 is LibRed's **first stable release**. It is run against Entity Framework Core's own specification suite, but
it has not been through production use.

- **Partial multi-user support.** LibRed tolerates extra open handles. On Windows it registers as a user in
  Access's side-car `.laccdb`/`.ldb`, so Access sees it there and will not open the file exclusively under it;
  it marks its commits in the database header as Access does and notices Access's; and it takes and honours
  Access's page write locks, so LibRed and Access updating rows at the same time wait for each other and lose
  neither change; and its table locks, so a schema change waits for (and is refused, as Access refuses it, while)
  the other has the table in use — a query's results hold the table until they are closed, as Access's do; and
  Access's locks on a table's counters and on the page maps, so LibRed and Access inserting into one table at
  the same time draw distinct AutoNumbers and never take the same page; and Access's locks on a long memo or OLE
  value, so a read waits while the other replaces the value, and a replacement waits for (and is refused, as
  Access refuses it, by) the other's read.
  Inside an open LibRed transaction that inserted into a table, Access cannot insert into that table until it
  commits — as between two Access users, it draws the next AutoNumber and is refused — but can allocate pages
  for other tables. Two LibRed connections in one process on Windows are two users, as two Access connections
  are: a row page or table one holds in a transaction refuses the other's statement, as Access refuses it,
  rather than its commit. And on every platform a connection's own schema change of a table it is still reading,
  or has written in its open transaction, is refused at once, as Access refuses it. Updates that move rows, deletes that free pages and schema changes that allocate pages follow the same
  rules but have not been tested against Access under contention. Off Windows it takes no locks at all. Safe
  for any number of readers with no writer, or one writer with serialized access; not yet the library for a
  busy shared network database.
- Jet 3 (Access 97) files are not supported.
- A column-level `CHECK` (`Col LONG CHECK (Col > 0)`) is refused, as Access refuses it. Declare it at table
  level instead.
- Linked tables are not followed, and `CREATE TEMPORARY TABLE` and `ON UPDATE SET NULL` are refused.

## Packages

`EntityFrameworkCore.LibRed` is the entry point and pulls in the rest:

| Package | Layer |
| --- | --- |
| `EntityFrameworkCore.LibRed` | EF Core provider |
| `LibRed.Ado` | ADO.NET surface — connection, command, reader, transaction |
| `LibRed.Engine` | Query planner and executor |
| `LibRed.Sql` | SQL front end — grammar, parser, binder |
| `LibRed.Core` | The `.mdb`/`.accdb` file format itself |

## Links

- [Website](https://cirrusredorg.github.io/EntityFrameworkCore.Jet/)
- [SQL playground](https://cirrusredorg.github.io/EntityFrameworkCore.Jet/play/)
- [Source and issues](https://github.com/CirrusRedOrg/EntityFrameworkCore.Jet)
- [LibRed documentation](https://github.com/CirrusRedOrg/EntityFrameworkCore.Jet/blob/master/src/LibRed/README.md)
- [On-disk format specification](https://github.com/CirrusRedOrg/EntityFrameworkCore.Jet/blob/master/src/LibRed/docs/format/README.md)

LibRed lives in the `EntityFrameworkCore.Jet` repository alongside the ODBC/OLE DB-based
[`EntityFrameworkCore.Jet`](https://www.nuget.org/packages/EntityFrameworkCore.Jet/) provider, which remains
the option to use when you want the real Access engine doing the work.
