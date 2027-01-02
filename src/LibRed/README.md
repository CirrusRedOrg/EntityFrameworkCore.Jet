# LibRed — native managed Jet/ACE engine

A from-scratch, fully managed (cross-platform) implementation of the Microsoft
Jet/ACE database engine — the format behind Access `.mdb` and `.accdb` files.
Unlike the `EntityFrameworkCore.Jet` projects (which rely on Windows-only ODBC/OleDb),
LibRed reads and writes the file format directly.

> **Format spec:** [`docs/format/`](docs/format/README.md) is LibRed's authoritative, verified
> reference for the on-disk Jet 4 / ACE format — one file per page type, plus an
> [`appendix-structures.md`](docs/format/appendix-structures.md) field-layout quick reference.
> Treat it as the source of truth (it supersedes ad-hoc reads of other reference implementations) and update
> it whenever the format understanding changes. **Any change to `LibRed.Core`'s read/write code must
> check the relevant `docs/format/` file for needed updates in the same change** — see the rule in
> the repo-root `CLAUDE.md`. Record only facts verified against real files or Access's own engine.
>
> **SQL surface:** [`docs/functions.md`](docs/functions.md) catalogs the supported VBA/Access functions
> and LibRed's extended ones (usable in `SELECT`/`WHERE`/`ORDER BY`/`DEFAULT`/`CHECK`); [`docs/format/page-02c-default-values.md`](docs/format/page-02c-default-values.md)
> covers column `DEFAULT` semantics.

## Projects

| Project | Responsibility | Depends on |
| --- | --- | --- |
| **LibRed.Core** | File format: IO/page channel, version formats, typed pages, catalog, storage (tables, rows, indexes), crypto, memo/OLE | — |
| **LibRed.Sql** | SQL front end: ANTLR grammar, AST, parser, binder. No engine dependency; binds through an injected `ISchemaProvider` | — |
| **LibRed.Engine** | Plans and executes bound statements over Core; bridges the catalog to the SQL binder | Core, Sql |
| **LibRed.Ado** | ADO.NET surface: `DbConnection`/`DbCommand`/`DbDataReader`/`DbParameter`/`DbTransaction`/`DbProviderFactory` | Engine |
| **LibRed.EFCore** | EF Core provider over the ADO layer: `AddEntityFrameworkLibRed()` / `UseLibRed()`, its own options, type mappings, connection, database creator, transactions, convention set builder, history repository, code generator, design-time services, and — in extended mode — its own SQL generator | Ado, EFCore.Jet.Common |

Dependency graph (a clean DAG, no cycles):

```
EFCore → Ado → Engine → Sql
     ↘                ↘ Core
      EFCore.Jet.Common
```

`EntityFrameworkCore.Jet.Common` is outside this folder (`src/EFCore.Jet.Common`) and holds the Jet-dialect
EF Core services **both** providers share. Nothing under `src/LibRed` references `EFCore.Jet` or
`EFCore.Jet.Data`, which is what keeps LibRed off the ACE-bound, Windows-only path.

## Ownership inside LibRed.Core

Each stored structure owns its layout and both directions of its codec. Schema changes use these owners
through `SchemaEditor`; there is one table definition, one database definition and one allocator per channel.

Engine uses Core's public API only. `JetDatabase` owns schema operations, and `Table.Insert`, `Update` and
`Delete` maintain the row and its indexes together; deletion also removes the row's owned complex values.
Raw page writes, allocation, schema writers and separate
index mutations are internal. Published table and catalog metadata collections are read-only views.
SQL expression checks, relationships and cascades are enforced by Engine before calling these storage operations.

| Area | Owners |
| --- | --- |
| Database and data pages | `DatabaseDefinitionPage`, `DataPage` (including released states and relocation targets) |
| Table definitions | `TableDefinition`: metadata, descriptors, index blocks, chain reads and writes |
| Rows and values | `RowCodec` (layout and declaration limits), `JetTypeCodec`, `CalculatedValue`, `LongValueStore` |
| Indexes | `IndexTree` (leaf and intermediate pages), `IndexKeyCodec` (encoding, decoding and truncation checksum), `IndexCursor` (traversal) |
| Maps and allocation | `UsageMap` reads and writes maps; `PageChannel.Allocator` owns page reuse, growth and release |
| Catalog and schema | `JetCatalog`, `SchemaEditor`, `PropertyBlob`, `NameMap`, `StoredQuery`, `ComplexAttachment` |
| File access | `PageChannel`, `PageBuffer`, cache, transactions and locks; Crypto codecs transform pages here |
| Version differences | `JetFormatBase` and its Jet/ACE implementations; format code and flag enums |

Page types `0x0108` and `0x0109` are release states of `TableDefinition` and `DataPage`. The unknown
`0x0106` and `0x0107` layouts have no implementation. See [the format reference](docs/format/README.md).

## Status

Well past scaffolding — LibRed reads, writes and **creates** real `.mdb`/`.accdb` files, runs SQL end-to-end,
and EF Core runs its specification suite against it in two SQL modes.

The cross-platform claim is tested rather than asserted: CI runs the engine and core suites and both EF Core
specification suites on Linux, Windows, macOS, ubuntu-arm and windows-arm, with no Access engine installed on
any of them. The suites that *do* install ACE exist to cross-check LibRed's output against the real engine,
which is a different job.

**Suite snapshot** — 2027-01-01, LibRed 11.0.0 on EF Core 11.0.1. `EFCore.LibRed.Extended.FunctionalTests` is the
broadest of them, exercising the whole feature surface: of **38,904** tests, **38,160 passed, 352 failed, 392 skipped** —
99.1% of everything it attempted. Both LibRed functional suites are `continue-on-error` in CI, so this is a
measurement rather than a gate; what gates a change is whether something that passed before stopped passing.
Treat the number as of its date — an EF Core version bump moves it.

**Working today:**

- **Read** — every page type; catalog bootstrap from `MSysObjects`; full table scan; index B-tree
  traversal (leaf + node, prefix compression); row decode (fixed/variable split, null bitmap,
  in-bitmap booleans); data types incl. Text (compressed-Unicode common case), Memo/OLE long
  values, Currency, DateTime, GUID, Numeric/Decimal, and ACE-16 `BIGINT`/`DATETIME2`; inline and
  reference usage maps. A column whose type code LibRed does not model reads as an opaque placeholder rather
  than failing the open, so one unknown column cannot cost you the database.
- **Views & stored queries** — a query is written the way Access does: an `MSysObjects` type-5 row
  (negative synthetic id) plus the query decomposed byte-faithfully into `MSysQueries` rows — and Access
  opens the file and runs it. Covered: `CREATE VIEW` (`SELECT` with joins, `WHERE`, `DISTINCT`, `BETWEEN`,
  `#date#` literals, column aliases, `Table.*`, nested/parenthesised joins), **GROUP BY totals** with
  `HAVING`, **`TOP`
  + `ORDER BY`**, and **derived-table / `UNION` sources** (the long subquery text lands on an LVAL page so
  Access executes it); **`CREATE PROCEDURE`** (parameterized — bare or parenthesised list, `@name`),
  including **action-query** bodies (`CREATE TABLE`, `INSERT … VALUES`, `INSERT … SELECT`, `UPDATE`, `DELETE`
  and `SELECT … INTO`), **`UNION`** and **crosstab (`TRANSFORM … PIVOT`)** bodies, and a FROM, make-table or
  append naming another file with **`IN externaldatabase`**; and **`EXECUTE`/`EXEC`**.
  LibRed's own engine **reads them all back** — reconstructing the SQL from `MSysQueries` and expanding a
  view referenced in `FROM` (or inside an expression subquery, or anywhere an `INSERT`, `UPDATE` or `DELETE`
  reads, though not as the table one writes) to a derived table — so they run through
  LibRed too. Reading is not limited to what LibRed writes: the `Attribute=1` operation row is read as the
  query **kind** (Access writes it on plain SELECTs as well as on action queries), a query with no column
  rows is Access's `SELECT *`, one with column rows and the output-all-fields bit is a `*` among those columns,
  and `DISTINCTROW`, `TOP … PERCENT` and `WITH OWNERACCESS OPTION` are decoded from their own option bits —
  and written back the same way.
  Measured over a corpus of 49 real-world databases (2026-10-17): 1,297 of 1,314 stored queries are rebuilt, and
  1,259 of those parse. The rest read multi-valued or attachment fields, or are Access's own form and report
  record sources (which need the form), or alias two outputs alike, which ACE refuses too.
- **Write** — row insert with order-preserving index-key encoding and **full B-tree maintenance**
  (descend to the target leaf, insert with prefix compression, **leaf/node splitting and root growth**);
  composite keys, byte-verified against a five-column mixed-type, mixed-direction index ACE itself built
  (`CompositeIndexOrderingAccessTests`); `CREATE TABLE` (heap + primary key) that **Access opens and
  round-trips**; AutoNumber generation and high-water tracking (including the two's-complement wrap past
  `int32`, which ACE does not treat as an error either); unique-index statistics; allocation through the
  global free-pages map; `MSysObjects` / `MSysACEs` catalog rows. `UPDATE`/`DELETE` write in place, relocate
  rows that no longer fit, maintain every index, and reclaim LVAL pages. Freed pages go back to that map
  when the database closes, as ACE holds them — or, with another user connected, into the released-pages map
  for the last user's close — and only a chained long value an `UPDATE` replaces or a `DELETE` removes is
  reusable at once, by the statements after it, from a statement on its own with nobody else connected.
  `DROP TABLE` frees every page the table owns: data and long-value pages (each Memo/OLE column's hang off a
  per-column usage map, and are most of a memo-heavy table), every page of every index, the TDEF and its
  continuation pages, and a reference-form map's bitmap pages. It retires each map's records from their
  holder page in ACE's order and frees the holder once no other map's row is left, marks the released TDEF
  `0x08`, and at close sizes the released-pages map — growing it, moving its window or converting it to
  reference form — as Access does. Whole-file diffs against ACE drops of the same tables — memo, indexed,
  multi-page-index, 255-column and reference-map tables, and across sessions — are **byte-identical** apart
  from page 0's commit slot and the catalog's own pages: MSysObjects' wall-clock dates, and index pages whose
  entries match but which LibRed compacts harder after removing them (spec §10.4a).
- **Encryption** — read *and* write, in every scheme the format has: `DatabaseEncryption` sets, changes and
  removes passwords for Agile, Office Standard AES-256 and RC4 (selectable key length and hash), and the
  legacy Jet 4 database password **byte-identically to Access**; `SetJetEncoding` writes legacy RC4 page
  encoding, which is the route for that scheme rather than `SetPassword`.
- **Calculated columns** (ACE 14) — the whole surface: the `0xC0` descriptor flag and the `Expression` /
  `ResultType` `LvProp` properties on write, evaluation on insert and on recompute when a dependency changes,
  Memo results spilled to LVAL pages, `ALTER`, the SQL `AS (…)` form, and EF Core scaffolding back into
  `ComputedColumnSql`. One may read other calculated columns, and may have a `DATETIME2` result. The declared type is authoritative and the descriptor type is its promotion, which is
  why the two disagree on disk — see [`docs/format/page-02e-calculated-columns.md`](docs/format/page-02e-calculated-columns.md).
- **Append-only memos** — a write of one adds its version to the table's hidden history, as ACE does, and renaming,
  retyping or dropping the memo carries through to that history. LibRed keeps the history of a memo Access made
  append-only; it does not make one (`docs/format/system-catalog.md`).
- **The ACE 16/17 types** — `Int64`/BIGINT (`0x13`) and `DateTimeExtended`/DATETIME2 (`0x14`), end to end:
  read, write, `CREATE TABLE`, index keys (ascending and descending), and native creation at the format each
  one needs. Every step is verified against ACE, ending with Access's own engine reading values out of files
  LibRed synthesised from nothing (`DateTime2CreatedDatabaseAccessTests`, `BigIntCreatedDatabaseAccessTests`).
  Two traps worth knowing: BIGINT is stored **variable**-length despite always being 8 bytes, and the two
  types sit at **different** formats — `0x05` for BIGINT, `0x06` for DATETIME2, so the natural assumption
  that ACE 16 added both at once is wrong.
  The **format auto-upgrade** comes with them: DDL that introduces either type raises the open file's version
  byte rather than refusing, which is what Access itself does (`docs/format/page-00-database.md`, where both
  routes are measured). A raise stays once made, as ACE's does: a `CREATE`/`ALTER` that fails after it,
  or is rolled back, leaves the file raised. ACE opens a file LibRed upgraded this way and reads the value that forced it. The upgrade is
  one-way and unavoidable — an older Access cannot open the result, but neither could it read the column —
  so `CreateDatabase(…, version:)` remains the way to *start* at a format rather than arrive at one.
- **Database creation** — LibRed synthesises a new `.mdb`/`.accdb` page by page, with no DAO, no ADOX and no
  packaged template file, and **Access opens the result cleanly**. Worth knowing that this is the one area
  where the usual reference implementations cannot help: they create a database by copying a packaged empty
  file, so ACE itself was the only oracle. `LibRedConnection.CreateDatabase(…, version:)` picks the format —
  Jet 4 through ACE 17 — defaulting to ACE 12 so an ordinary database still opens in every Access from 2007
  onward.
- **Text collation** — index keys are Windows NLS sort keys, and LibRed encodes them for **both sort-order
  versions across the whole Basic Multilingual Plane**: General Legacy (version 0, Access 2000–2007) and
  General (version 1, the order Access 2010 made default). The v1 table is the Windows Server 2008 sorting
  weight table ACE froze, embedded rather than transcribed — but it is only *nearly* that table, and the
  measured departures are carried as raw overrides. On top of General sit the **locale sort orders**, each a
  tailoring over the base weights rather than a separate table: contractions (Czech `ch`, Hungarian `cs`,
  Thai's leading vowels), doubled digraphs, and a **reversed diacritic section** for French, where no letter
  is retailored at all and a word needs two accents before the order diverges. Covered: French, German
  (incl. Phone Book), Spanish Traditional and Modern, Czech, Slovak, Polish, Hungarian (incl. Technical),
  Croatian, Bosnian, Serbian, Slovenian, Romanian, Turkish, Estonian, Latvian, Lithuanian, Icelandic,
  Norwegian/Danish, Swedish/Finnish, Ukrainian, Macedonian, Vietnamese, Georgian Modern, Indic and Thai —
  and the **Chinese, Japanese and Korean** orders (Pronunciation, Stroke Count, Bopomofo, Radical/Stroke,
  in both versions where Access offers both): General plus a measured table of ideograph weights, and for
  Korean a reordering that sorts Hangul first. The two "Unicode" CJK orders stay refused — Access creates
  them but ACE will not open them. Iteration marks (`々`, `ゝ`, …) repeat the weight before them, as ACE's do.
  The collation itself is **one 32-bit LCID** — LANGID plus a sort id that distinguishes an alternate order
  for the same language (Hungarian Technical from Hungarian, German Phone Book from German) — plus the
  version byte. A database created in an order carries that language's ANSI code page on page 0, as
  Access's do. Five orders DAO still offers (Arabic, Greek, Hebrew, Dutch, Cyrillic) are **inert**: ACE
  records them faithfully and then encodes General keys anyway, verified over 82 samples. Also handled:
  the 510-byte index-entry limit with ACE's own truncation checksum, characters above the BMP, and the
  16-bit inline word-sort position. See `docs/format/page-03-04-index-btree.md` and
  `tools/sortkey-table/generate.ps1`, which generates the tables from ACE rather than transcribing them.
- **Constraints** — `CREATE TABLE` `PRIMARY KEY`, `UNIQUE` (column- and table-level), and foreign keys
  in every documented Access form: table-level `FOREIGN KEY [NO INDEX] (…) REFERENCES …`, column-level
  `… REFERENCES …`, and `ON UPDATE`/`ON DELETE` in either order. A relationship is persisted to
  `MSysRelationships` with a child-side FK index and **byte-faithful** logical-index linkage on both
  tables' TDEFs (Access opens the file and enumerates it). Referential integrity is enforced on `INSERT`, on
  an `UPDATE` of a child's key and on every row a cascade rewrites; `ALTER TABLE … ADD FOREIGN KEY` checks the
  rows already there; and the referential actions — `ON UPDATE CASCADE`, `ON DELETE CASCADE`,
  `ON DELETE SET NULL` — carry on down a chain, since a cascaded row applies its own relationships too. Inside a
  transaction the check is made again at commit from both ends, so neither a child added nor a parent removed
  by another connection meanwhile slips through. `UNIQUE` creates a unique non-primary index, and
  self-referencing foreign keys are handled inline.
  Column `DEFAULT` values are persisted to the table's `LvProp` property blob (on an LVAL page),
  read back onto the column, and applied when an insert omits the column — **and Access honors them too**.
  Table-level `CHECK` constraints are persisted to the `LvProp` `CheckConstraints` property (verbatim
  expression text) and read back onto `TableDefinition.CheckConstraints` — **and Access enforces them**.
  A relationship's 1:1 flag (`grbit` `0x01`) is read and reported as ONE/MANY by `INFORMATION_SCHEMA`, and
  written through the Core API (`RelationshipSpec.IsOneToOne`) as DAO's `dbRelationUnique` writes it — SQL has no
  syntax for it. A column's and a table's `ValidationRule`/`ValidationText` are read off the `LvProp` property
  blob, reported by `INFORMATION_SCHEMA`, kept through a rewrite, and enforced as ACE enforces them on INSERT and
  UPDATE — a field rule's unwritten column, the order against Required, keys and CHECKs, and ACE's messages included
  (`docs/format/page-02c-default-values.md`). Neither can be set through SQL, as in ACE.
- **SQL** — ANTLR front end (parser → binder via `ISchemaProvider` → planner → executor). Statements:
  `CREATE TABLE`, `CREATE [UNIQUE] INDEX … [WITH {PRIMARY|DISALLOW NULL|IGNORE NULL}]`, `CREATE VIEW`,
  `CREATE PROCEDURE`, `ALTER TABLE` (ADD/DROP COLUMN, ADD PK/FK/UNIQUE/CHECK, ALTER COLUMN incl. the
  byte-faithful in-place type change and `SET`/`DROP DEFAULT`, DROP CONSTRAINT, `RENAME TO`/`RENAME COLUMN`/`RENAME INDEX`),
  `DROP {TABLE|INDEX|VIEW|PROCEDURE}`, `INSERT`
  (with AutoNumber) — from `VALUES`, from a multi-row table value constructor, or from a query
  (`INSERT INTO … SELECT`, the append query) — `SELECT … INTO` (the make-table query), `UPDATE`, `DELETE`,
  `EXECUTE`, `IF … THEN`, `BEGIN`/`COMMIT`/`ROLLBACK [TRANSACTION|WORK]`, `SELECT @@IDENTITY`, and `SELECT`
  with `WHERE`, joins, `GROUP BY`/aggregates, `HAVING`, `ORDER BY`, `TOP [PERCENT]`,
  `ALL`/`DISTINCT`/`DISTINCTROW`, `UNION`/`INTERSECT`/`EXCEPT`, subqueries, and parameters.
  A bare `*` may stand among other items (`SELECT *, x AS X`): those come first, then every column none of them
  returns, as ACE orders them; a `*` in a grouped or aggregate query is refused. Output columns are named as ACE
  names them: an unnamed expression is `Expr1000` and up by its place in the list, a column reference written twice
  is an `Expr` name but for its last, two outputs that still share a name are told apart by table (`Orders.CustomerID`),
  and an alias keeps its name, two equal aliases included.
  A comparison with each row of a subquery — `x > ANY (…)`, `SOME`, `ALL`, any comparison — gives ACE's three-valued
  result: ANY holds when one comparison does, ALL when every one does, over no rows ANY is False and ALL True whatever
  `x` is (so `Null IN` an empty subquery is False, as in ACE), and otherwise a Null that leaves it undecided makes it
  Null. **A NOT over one deliberately differs from ACE's:** LibRed negates it, where ACE turns `NOT (x < ALL (…))` into
  `x >= ALL (…)`, which is not the negation, for any comparison but `=`.
  **`TOP n` deliberately differs from ACE's:** it returns exactly n rows, where ACE's `TOP n` (and `TOP n PERCENT`)
  also returns every further row whose `ORDER BY` keys equal the last one's — a stored query ACE wrote included.
  `WITH TIES` asks for ACE's rows (below).
  **Nested joins deliberately differ from ACE's:** they are evaluated as their parentheses nest them, so an INNER JOIN
  on a column of an outer join's optional side (`(a LEFT JOIN b ON …) INNER JOIN c ON b.x = c.x`) and an inner join
  nested as an outer join's operand (`a LEFT JOIN (b INNER JOIN c ON …) ON …`) each return the rows the standard
  defines, where ACE refuses both with "JOIN expression not supported". It refuses an ON that does not reference
  both sides (`… INNER JOIN c ON c.k = 1`) with the same message; LibRed takes any condition in an ON — constants,
  functions and subqueries included — and evaluates it as written.
  **A comparison or other Boolean expression is typed Boolean, deliberately unlike ACE's:** `NOT F`, `F IS NULL`,
  `F = G`, `F AND G`, `IsNull(F)`, `x <> NULL`, and a `UNION` of a Yes/No column with `True` return Boolean
  `True`/`False`, where ACE returns the Int16 `-1`/`0`. The values agree; only the CLR type differs.
  **Aggregates over a Yes/No column and over an Int32 deliberately differ from ACE's in type:** `SUM(F)`, `MIN(F)`
  and `MAX(F)` give `Int32 -1`, `True` and `False`, where ACE gives `Double -1`, `Int16 -1` and `Int16 0`; and
  `SUM` of an Int32 is an Int32, where ACE widens it to a Double. LibRed's numeric aggregates follow the types
  LINQ's `Sum` overloads give, which is what EF Core reads them as (`RunningAggregate`), not ACE's widened ones.
  **A Yes/No column on an outer join's unmatched side is deliberately Null, as the SQL standard pads it, not ACE's
  False** (owner's decision, 2026-12-02; do not restore ACE's reading). ACE returns such a column as False in the
  select list, the expressions over it, `ORDER BY` and `DISTINCT`, while `WHERE`, aggregates and `INSERT … SELECT`
  still see the Null. LibRed gives the Null throughout, which is also what EF Core reads a LEFT JOIN's `bool?` as. So
  `SELECT DISTINCT p.ID, t.F FROM p LEFT JOIN t ON …` returns Null for `t.F` on unmatched rows, and `ORDER BY t.F`
  sorts them first, as Nulls, and `GROUP BY t.F` gives them a Null group of their own, where ACE refuses the query
  with "No current record." (`JoinQueryTests`). A view's Yes/No column from that side, or computed from one, is reported nullable in the
  Columns rowset and scaffolds as `bool?`, where ACE reports it not nullable (`ScaffoldingTests`).
  **A reader's `AllowDBNull` deliberately keeps the column's declared nullability** (owner's decision, 2026-12-02),
  whatever the `CommandBehavior`: a stored column's own (its `Required` property, an AutoNumber, a Yes/No), a computed
  one's type's, and nullable wherever an outer join pads the column. ACE's reader calls every column nullable without
  `KeyInfo`, and with it only a single table's primary key not nullable (`LibRedDataReaderMetadataTests`).
  **A CURRENCY zero deliberately differs from ACE's in scale:** a column defaulting to `0` reads as the Decimal
  `0` from LibRed and `0.0000` from ACE. The values are equal.
  **A DateTime parameter is deliberately a date**, where ACE, under the OLE DB client's default binding
  (and `DbType.DateTime`, `DbType.Date`, `OleDbType.DBDate` and `OleDbType.DBTimeStamp`), receives it as text:
  `VarType(@p)` is 8 and `TypeName(@p)` is `String`, so comparing it with a number or a Yes/No column is a "Data type
  mismatch", or finds no rows where an index answers the comparison (`WHERE ID = @p`). LibRed's parameter is the
  date itself, which is what ACE sees when the parameter is bound as `OleDbType.Date`, and under that binding the
  two agree.
  **Text beside a GUID column deliberately matches with braces or without:** text that reads as a GUID compares with
  the column as that GUID, whatever spaces end it, with an index or without, where ACE takes bare text only through an
  index on the GUID column. A calculated column, and a CHECK that reads no other table, compare as ACE does
  (`GuidLiteralAndTextTests`).
  **A column's nullability follows ACE's OLE DB schema, not DAO's:** DAO reports a Yes/No column and a COUNTER
  column with `Required = False`; ACE's OLE DB Columns rowset reports both not nullable, and so does LibRed's
  `IsNullable`.
  **A column a name would share with another is deliberately refused:** ACE's `ADD COLUMN` and `CREATE TABLE` accept
  a column whose name the database's collation keys equal to one the table has (`pre` and `preț`), after which every
  reference reaches only the first. LibRed refuses such a column, and a reference that matches two columns of a table
  ACE made, rather than read or write the wrong one (docs/format/system-catalog.md).
  `WITH OWNERACCESS OPTION` is taken wherever ACE takes it and changes nothing — LibRed has no users to act for —
  but a stored query keeps it.
  **`TRANSFORM … PIVOT … [IN (…)]`**, the crosstab, with ACE's column naming and ordering, its fixed headings, row
  totals and refusals (no `HAVING`, `TOP` or `*`); a stored one runs by name and as a FROM source.
  **`IN externaldatabase`** after a FROM (every table of that FROM is read from the other file, a stored query of
  that file included; a subquery elsewhere in the statement still reads this one), after a make-table's `INTO`
  (the table is made there) and after an `INSERT INTO`'s target and column list (the rows are appended there, from a
  SELECT or VALUES read here; `@@IDENTITY` is then the other file's new AutoNumber), in each of the forms ACE takes — `IN 'path'`, `IN 'path' 'MS Access;'`,
  `IN 'path' [MS Access;]`, `IN '' [;DATABASE=path]`. Only Access databases are opened: a dBASE, Paradox, Excel or
  text type is refused. ACE itself refuses every one of these unless its `AllowQueryRemoteTables` setting allows them
  (Office updates since December 2025 default it to trusted databases only); LibRed has no such gate. The other file
  stays open for as long as the database that reached it.
  Access's bang notation: `[Table]![Column]` is `Table.Column`, and an unaliased one is named as written, as
  ACE names it. A form control such as `[Forms]![frmMenu]![txtCity]` is reachable only as a parameter the
  query declares; unlike ACE, LibRed does not make an undeclared one an implicit parameter. `Yes`/`On` and
  `No`/`Off` are `True` and `False`; any word, reserved or not, names a column after a `.` or `!`
  (`qryHistory.Key`); and an unbracketed name may be in any script (`Bevételek.Datum`, `Номер`).
  `WITH COMPRESSION` on a Text column is honoured end to end — it maps onto `SupportsCompressedUnicode`,
  `TableDefinition` writes the `0x01` extended-flag bit, and `JetTypeCodec` gates compressed encoding on it.
  Function arguments are arity-checked against a per-function range table, so a wrong count raises rather
  than being silently ignored.
  Plan nodes: Scan / IndexScan / IndexSeek / IndexRangeSeek / Filter / Project / Join / HashJoin / Aggregate /
  Sort / Limit / Distinct / DistinctRow / SetOperation / DerivedTable / Crosstab / Values / Window / SingleRow.
- **SQL beyond what ACE has** — the engine deliberately accepts a superset of the Access dialect, which is
  what extended mode generates against (see the EF Core section below):
  - `CROSS APPLY` / `OUTER APPLY` — a lateral join, with the right side re-evaluated per left row. ACE has
    no syntax for either.
  - **Window functions** — `ROW_NUMBER()`, `RANK()`, `DENSE_RANK()`, `NTILE(n)`, `PERCENT_RANK()`,
    `CUME_DIST()`, `LAG`/`LEAD(x [, offset [, default]])`, and `FIRST_VALUE`, `LAST_VALUE`,
    `NTH_VALUE(x, n) [FROM FIRST | FROM LAST]` and the aggregates (`COUNT`, `SUM`, `AVG`, `MIN`, `MAX`, Access's
    `First`/`Last`, the statistical ones under their Access and standard names, the percentiles, and
    `CORR`/`COVAR_*`/`REGR_*`, `LISTAGG`) with `OVER (PARTITION BY … ORDER BY … [frame])`; the one-argument
    aggregates also take `DISTINCT`, and every aggregate `FILTER (WHERE …)`. Over a grouped query the windows
    run over the groups `HAVING` keeps, so `RANK() OVER (ORDER BY SUM(x) DESC)` and `SUM(SUM(x)) OVER ()` rank
    and total the groups. `LAG`, `LEAD` and the three value functions take
    `RESPECT NULLS` or `IGNORE NULLS` before the `OVER`. The frame is the standard's: `ROWS`, `RANGE` or
    `GROUPS`, `BETWEEN` any of `UNBOUNDED PRECEDING`, `n PRECEDING`, `CURRENT ROW`, `n FOLLOWING` and
    `UNBOUNDED FOLLOWING`, with an optional `EXCLUDE CURRENT ROW | GROUP | TIES | NO OTHERS`. A `RANGE` offset
    measures a number or date `ORDER BY` key (a date in days). Without a frame it is the default: with an ORDER BY
    a running value to the current row and its peers, without one the whole partition. The words these clauses
    add are not reserved, so a column named `Range` or `Current`, or a table named `Last`, still works
    unbracketed. `OVER` hangs off any function call, so adding another function is a registry entry rather than
    a grammar change.
  - **Ordered-set aggregates** — `PERCENTILE_CONT(p)` and `PERCENTILE_DISC(p) WITHIN GROUP (ORDER BY x [DESC])`,
    grouped or over a window. `PERCENTILE_CONT` interpolates between numbers or dates; `PERCENTILE_DISC` returns
    one of the values, so it also takes text. `LISTAGG([DISTINCT] x [, 'separator']) WITHIN GROUP (ORDER BY …)`
    joins the values as text, and SQL Server's `STRING_AGG(x, 'separator')` is the same aggregate with its
    `WITHIN GROUP` optional and its separator required.
  - **`FILTER (WHERE …)`** on any aggregate, grouped or windowed: `COUNT(*) FILTER (WHERE Amount > 100)`.
  - `FULL [OUTER] JOIN` — ACE offers only inner/left/right, and its query designer cannot express a full one.
  - **`OFFSET … ROWS FETCH NEXT … ROWS ONLY`** paging, where the count may be any expression, not just a
    literal. Access has only `TOP n`, and only with a literal.
  - **`TOP n [PERCENT] WITH TIES`** and **`FETCH … ROWS WITH TIES`** — the n rows and every further one whose
    `ORDER BY` keys equal the last one's — the rows ACE's own `TOP n` returns (verified). It needs an
    `ORDER BY` and is refused beside `DISTINCT`, and a view cannot store it.
  - **Standard scalar syntax** ACE lacks: `CASE`, `COALESCE`, `NULLIF`, `GREATEST`/`LEAST` (NULL arguments
    ignored, as SQL Server and PostgreSQL treat them — extended mode translates `Math.Max`/`Math.Min` to
    them), and the `VALUES` table value constructor standing in for a query.
  - **A derived table's column list** — `(VALUES (1, 'a')) AS v(n, s)`, `(SELECT …) AS t(a, b)` — naming its
    columns in order, as EF Core writes an inline collection. A view cannot store one.
  - **Access's `Nz`**, which the Access application has and ACE's OLE DB provider does not, with Access's own
    results — see [functions.md](docs/functions.md#nz).
  - **Arguments ACE's own functions do not take**: `LOG(base, x)` (base first — SQL Server's is the other way
    round), and SQL Server 2022's
    `LTRIM(x, characters)` / `RTRIM(x, characters)`, where the second argument is a set of characters to
    strip rather than a substring.
  - **Set operations in a subquery predicate** — `IN (… UNION …)`, `EXISTS (… EXCEPT …)`, and a scalar
    subquery over a set operation.
  - **`ORDER BY` bound to the query expression**, so it applies to a whole set operation rather than to its
    last operand; an operand carries its own ordering only when parenthesised. ACE silently accepts and then
    ignores an operand's `ORDER BY`, which is a wrong-answer bug rather than an error.
- **ACE defects LibRed does not reproduce** — wrong answers ACE gives, measured, which LibRed answers correctly
  on purpose. A parity probe that shows one of these is showing ACE's defect, not a LibRed gap:
  - **An equality across two tables can match nothing.** Where one side is an expression over the *first*
    table in the FROM clause whose result is a Double and which holds a decimal literal (`a.F * 1.5`,
    `a.D * 1.5` past 28 digits, `a.C * 1.5`, `a.F * 1.11 - a.G`), and the other side is a bare column of a later
    table, ACE returns no rows at all, `0 * 1.5 = 0` included — in `ON` and `WHERE` alike, whichever side of `=`
    the expression is on. Swapping the tables in the FROM clause, making the column side an expression
    (`b.F + 0`), or using `<`, `>` or `<>` gives the right rows, so it is ACE's equality lookup keying on the bare
    column. LibRed matches the same rows in either FROM order (`DecimalEvaluationRuleTests`).
  - **A derived table's constant survives the outer join that pads it with Nulls.** ACE evaluates a derived table's
    select list over the joined row, so on the side a LEFT or RIGHT JOIN pads, a column projecting a constant (`1`,
    `'x'`, `True`, `CLng(1)`) is that constant where every column it reads is Null — projected, compared and under
    `Is Null` alike, through a filter, `TOP`, grouping or a nested derived table (a DISTINCT one is materialised and
    pads as Null). EF Core reads such a column as Null to tell a missing row from a present one
    (`Select_subquery_projecting_single_constant_inside_anonymous`), so LibRed gives the padded side Null, as SQL does,
    and takes that derived table's columns as columns. Elsewhere a derived table's column is the expression it projects,
    as in ACE.
  - **A Large Number's text is cut short in a UNION beside a binary column.** ACE gives a `BIGINT` there as the
    UTF-16 bytes of its text, cut: 123456789 comes back as 8 bytes beside a `BINARY(4)` and as its first 16 bytes
    beside a `BINARY(16)` or `VARBINARY(16)`, while a Decimal's text is not cut. LibRed returns the whole text.
- **ADO.NET** — connection / command / reader / parameter / transaction / factory over the engine, with the
  generated-AutoNumber `@@IDENTITY` round-trip carried up through Engine → Ado → EF Core. The connection string's
  `Mode` opens the file as ACE's OLE DB provider does: `Read`, `ReadWrite`, `Share Deny None`, `Share Deny Write` or
  `Share Exclusive`. Without one, a file that cannot be opened for writing is opened read-only.
  Transactions commit/roll back for real via a deferred-write page overlay in `PageChannel` (writes are
  buffered per transaction and materialise on commit; rollback discards the overlay, so nothing partial ever
  reaches disk) — this is what gives EF Core's shared-database functional tests their per-test isolation.
- **EF Core** — the `LibRed.EFCore` provider (`AddEntityFrameworkLibRed` / `UseLibRed`) over `LibRed.Ado`
  and `EntityFrameworkCore.Jet.Common`, in two SQL modes. Beyond query round-trips and database-first
  scaffolding (`LibRed.EFCore.Tests`), it runs EF Core's own **specification suite** in both modes —
  migrations infrastructure, bulk updates, precompiled queries, complex types, inheritance mapping and the
  Northwind/GearsOfWar query batteries. See the EF Core section below.

**Not yet.** Genuinely open work only — anything closed is described in its area above, not tracked here.
Format-level detail on each on-disk gap lives in `docs/format/`.

*On-disk / write gaps:*

- **`ON UPDATE SET NULL`** — pathway threaded but throws; its Jet storage bytes are unverified because the
  ACE OLE DB provider rejects the DDL (needs a UI/DAO-created sample to probe).
- **Jet 3** format; strict **DAO Compact & Repair** compatibility (checklist captured — only relevant if
  targeting DAO C&R rather than "ACE opens + queries").
- **`CREATE TEMPORARY TABLE`** — parsed only to throw `NotSupportedException`.
- **Linked tables** — a linked table's name is recognised as taken, but its rows are not read or written.

*SQL surface / engine gaps:*

- **Stored pass-through queries** — read back as a *named* refusal rather than executing.
- **A crosstab's columns when describing** (`CommandBehavior.SchemaOnly`) — only the row headings and fixed
  headings, since the rest come from the data.
- **Function surface** — the evaluator's whitelist isn't proven identical to ACE's JES, and `Format`'s named
  date/currency formats are locale-dependent by design (not byte-identical cross-locale).
- **Partial multi-user concurrency** — LibRed tolerates extra open handles and, on Windows, takes part in
  Access's page locking, but it is **not yet a safe concurrent writer for every statement**. `PageChannel.Open`
  opens the file `FileShare.ReadWrite` (a Jet/ACE file is a shared-file database — Access/ODBC/OLE DB all open
  it with multiple handles, and EF's own test infra keeps a store connection open alongside per-context
  connections). On Windows a shared open **registers as a user** in the side-car `.laccdb`/`.ldb` exactly as
  ACE does (user bytes and record; each connection a user of its own, two in one process included, as each ACE
  connection is; every close tries to delete the file, which any other user's handle on it refuses), so Access sees
  LibRed in the file — it refuses an exclusive
  open, naming LibRed's machine. **Two LibRed connections in one process therefore behave toward each other as two
  Access connections do**: a page or table one holds in a transaction refuses the other's statement, after the
  retries, with 3218 or 3211 — not its `COMMIT` — and a connection's own design change of a table it has in use
  (its own open reader, or its transaction having written it) is refused at once with 3211, on every platform. A writer writes its
  own page-0 commit slot around every batch of page writes as ACE does. **Each registered connection has a page
  cache of its own and reads the commit slots every 5 seconds from its open, as an Access connection does**: when
  another user's slot has moved it drops its cache, and until then it runs on what it has read — so it reads
  another connection's commit, one of its own process included, up to 5 s late, exactly as Access does, and meets
  what Access meets meanwhile (a table created meanwhile is not found, one dropped fails with 3011, one given an
  index fails with 3159). It also takes **ACE's page write lock** on every existing page it writes and honours
  Access's: a page the other holds is retried for about 2 s and then refused with ACE's *"Could not update;
  currently locked."*, and a page is read from the file as its lock is taken and the statement goes on from the
  row as read — so LibRed and Access **updating rows at the same time** each wait for the other and neither
  loses the other's change (measured against ACE 16).
  And it takes **ACE's table locks**: a statement holds its shared byte on every table it reads or writes (for
  itself, or for the transaction it runs in), and `ALTER TABLE`, `CREATE`/`DROP INDEX`, `CREATE`/`DROP TABLE`
  lock the table exclusively — so a design change waits for, and after about 2 s is refused with ACE's 3211
  *"…could not lock table 'T' because it is already in use…"* by, Access having the table in a transaction,
  and the reverse; and a statement that waited for a table another user was redesigning opens it as its
  definition page, read under the lock, has it (measured against ACE 16). Its counters and allocation are **ACE's locked
  read-modify-writes**: an `INSERT` locks the table's definition page before anything else and draws its
  AutoNumber under the lock, and every change to the global page maps locks page 1 before reading them — so
  LibRed and Access **inserting into one table at the same time**, long values included, draw distinct
  AutoNumbers, lose no row and never take the same page (measured against ACE 16, as is either inserting while
  the other creates and drops tables). A statement on its own leaves its pages **waiting to be written**, their locks held,
  and they are written about 500 ms after it returns — or sooner by the connection's next statement, `COMMIT`,
  `ROLLBACK` or close — as Access's are; a `COMMIT` and a design change are written inside the call. Inside an
  explicit transaction it writes the pages a statement reserved and the AutoNumbers it drew, and lets page 1 and
  the table's definition page go, about 500 ms after the statement, as Access does; its `COMMIT` locks the definition page again and adds its row and index counts
  to the page as the file has it then, as Access's does. So Access can allocate meanwhile, and its `INSERT` into
  a table the open transaction has inserted into draws the next AutoNumber and is refused with 3218 at the pages
  the transaction holds, as it is between two Access users. It reads a **chained long value** under its shared
  byte on the chain's first page, held for the statement and let go about 500 ms after it, as Access does — so
  its read waits while Access replaces that value (and, the page not let go within ACE's retries, the read is
  refused with ACE's 3624 *"Could not read the record; currently locked by another user."*: a statement reading
  it fails, and so does the read of a result's row holding it, where Access fails that column alone), and
  Access's `UPDATE` of a value LibRed is reading is
  refused with 3202 (measured against ACE 16). Its own `UPDATE` and `DELETE` of a chained value lock the old
  chain's first page as Access's do: an `UPDATE` of a value Access is reading is refused with 3202, and a
  `DELETE` waits about 2 s, deletes the row and leaves the chain allocated — the same file Access's leaves.
  **Freed pages are never reused under another user**: with anyone else connected — ACE's probe of the other
  users' bytes — a statement gives no page back to the free map, and the close parks what it freed in the
  released-pages map for the last user's close to free, as Access does (`page-05-usage-maps.md` §9.1). A
  query's **table locks are held by its result** until the reader is closed, as an open Access reader holds
  them, so Access cannot redesign or drop a table LibRed is still reading, and a table read through the Core API
  is locked while it is read (`docs/format/locking.md` §4, §5). After any user's `CREATE INDEX`, Access — and
  LibRed — refuses reads, updates and deletes of a table it had opened with 3159 for up to 5 s: Access's own
  behaviour between two Access users. On Windows a writable shared open that is
  denied its lock file (a read-only `.laccdb`, permissions, a directory of its name) opens the database read-only,
  and one whose lock file another process holds open without sharing it for writing opens it exclusively, as Access
  does (measured); a read-only open refused either way fails with ACE's 3050, an open with all 255 user numbers
  taken with 3239, and any other failure of the lock file refuses the open: on Windows no shared open is writable
  without being a registered user. Off Windows it registers nothing, watches no
  slot and takes no lock: two processes there are unsafe, and the connections of one process are checked against
  each other only at `COMMIT`, the second to commit a page both wrote being refused with a write conflict. Safe: any number of readers with no writer; one
  writer plus readers when access is **serialized**; concurrent row `UPDATE`s, concurrent `INSERT`s, and a
  design change against readers or writers of the same table, LibRed and Access included (the concurrent cases
  measured). Unmeasured against Access: an `UPDATE` that moves a row and an index page split that
  reserve a run of pages beside another user's writes (each follows the same page-1 rule). Unlike Access still:
  a row's long values are read with the row, not at the column's fetch (`docs/format/locking.md`, `docs/verification-backlog.md`). Unsafe: anything off Windows with a
  second process. What the deferred-write overlay already rules out — a
  reader seeing another handle's uncommitted pages, a rollback discarding another channel's committed work,
  and a stale writer corrupting silently rather than failing its commit — is described in
  `docs/design/transactions.md`.

## SQL pipeline

Always run through the full pipeline, even for trivial queries, so adding features
later (joins, aggregates, subqueries, then newer SQL) means adding node types rather
than rewriting:

```
text → ISqlParser → AST → Binder(ISchemaProvider) → BoundStatement
     → QueryPlanner → PlanNode tree → QueryExecutor → ResultSet
```

### ANTLR grammar

The grammar lives at `LibRed.Sql/Grammar/AccessSql.g4` and **is** the active parser
(`AntlrSqlParser` → `AccessSqlLexer`/`AccessSqlParser`). The lexer/parser/visitor are **pre-generated
and committed** under `Grammar/Generated/`, and only the managed `Antlr4.Runtime.Standard` package is
referenced — so the solution builds without the ANTLR code-generation tool. After editing
`AccessSql.g4`, regenerate the sources with `generate.ps1` and commit them. It needs Java, and downloads
the matching ANTLR jar on first run. **Run it from the `Grammar` directory** — it passes
`-o Generated AccessSql.g4`, both relative to the working directory rather than to the script, so running
it from anywhere else either fails to find the grammar or writes the output to the wrong place.

## EF Core provider (LibRed.EFCore)

`AddEntityFrameworkLibRed()` / `UseLibRed()` register the provider. `EntityFrameworkCore.Jet.Common` holds
the Jet-dialect services **both** providers share and LibRed registers those directly, rather than taking
EFCore.Jet's registrations and overriding them. Where LibRed needs different
behaviour it owns a 1:1 copy rather than subclassing or branching — `LibRedConventionSetBuilder`,
`LibRedHistoryRepository`, `LibRedCodeGenerator`, `LibRedDesignTimeServices`, its own options, type mappings,
connection (`LibRedRelationalConnection` over `LibRed.Ado`), `LibRedDatabaseCreator`, transactions, and the
catalog-backed `LibRedDatabaseModelFactory` scaffolding.

### SQL modes

`UseLibRed` takes an optional `LibRedSqlMode`:

| Mode | SQL generator | Why |
| --- | --- | --- |
| **`Extended`** (default) | `LibRedQuerySqlGenerator` | LibRed owns the engine that parses the result, so the generator has nobody to please. It emits standard SQL. |
| **`Compatible`** | Common's `JetQuerySqlGenerator` | The same SQL the Jet provider emits, so the statements also run against ACE. |

Extended mode exists because most of what a Jet SQL generator does is work around the dialect, and every one
of those workarounds is a place the SQL can be wrong or slow. The method is a strip loop: remove a workaround
from the generator, run the extended suite, and where the plainer SQL is not understood, **extend the engine**
— never paper over it in the generator. Every item under *SQL beyond what ACE has* above came from that loop:
a Jet workaround removed, then a capability added underneath it.

The mode is not visible to the engine. Anything the generator emits is ordinary SQL the parser accepts from
any caller, so a hand-written Access query keeps behaving the way Access does — where the two disagree, the
distinction is carried by **syntax**, not by a mode flag. The mode is read only on the EF side, to choose
what LINQ becomes: `LibRedQuerySqlGeneratorFactory` picks the generator, `LibRedQueryTranslationPostprocessor`
gates the skip/take emulation and ORDER BY lifting, `LibRedMethodCallTranslatorProvider` and
`LibRedSqlTranslatingExpressionVisitorFactory` choose the translations, and `LibRedParameterBasedSqlProcessor`
skips the Jet-dialect rewrites (and `JetCompatibilityExpressionVisitor`, whose rejections — `ROW_NUMBER`,
`CROSS`/`OUTER APPLY`, `EXCEPT`, `INTERSECT` — are exactly what extended mode is for).

Each mode has its own EF Core specification suite, because the same LINQ query produces different SQL and so
needs different baselines: `test/EFCore.LibRed.FunctionalTests` (compatible) and
`test/EFCore.LibRed.Extended.FunctionalTests` (extended). Both run across all five platforms on every push
that touches LibRed.