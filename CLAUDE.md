# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What This Is

EntityFrameworkCore.Jet is an EF Core provider for Microsoft Jet/ACE databases (Microsoft Access `.mdb`/`.accdb` files). The **Jet** provider runs **Windows only** and bridges EF Core to the Access database engine via either ODBC or OLE DB. Alongside it, **LibRed** (also in this repo, on `master`) is a from-scratch managed engine that reads/writes the file format directly and is **cross-platform** — see the LibRed section below.

Current version: `11.0.1` (`Version.props`) targeting EF Core 11 and `net11.0`; `global.json` pins the 11.0.100 SDK with `rollForward: latestFeature`. The test projects use **xunit v3**, except `EFCore.Jet.Data.Tests` and `EFCore.Jet.IntegrationTests`, which use MSTest.

**One exception to `net11.0`:** `LibRed.Core`, `LibRed.Sql`, `LibRed.Engine` and `LibRed.Ado` multi-target
`$(LibRedTargetFrameworks)` = `net10.0;net11.0`, because none of them depends on an EF Core package. `LibRed.EFCore`
is deliberately **not** in that list — EF Core 11 is `net11.0`-only — and neither is anything under `src/EFCore.Jet*`.

**Every test project stays single-target `net11.0` (the Jet ones as `net11.0-windows7.0`, via
`$(JetTestWindowsOnlyTargetFramework)`), and that is deliberate — don't "fix" it.** The `net10.0`
leg is *compiled*, never run: multi-targeting the suites would double every run locally and on all five CI
platforms, and would need the .NET 10 runtime installed in CI, which the SDK `global.json` pins does not carry.
A solution build (`dotnet build EFCore.Jet.sln`) or a pack compiles the `net10.0` leg; `dotnet test` on a
single suite builds only the `net11.0` leg it runs.

### Which layer am I touching?

- `src/EFCore.Jet.Data`, `src/EFCore.Jet`, `src/EFCore.Jet.Odbc`, `src/EFCore.Jet.OleDb` — Windows-only, ACE driver
  required, tests need a real Access driver. Each of the four applies its own `[SupportedOSPlatform("windows")]`
  assembly attribute; nothing in `Directory.Build.props` stamps it any more.
- `src/EFCore.Jet.Common` — the Jet-dialect services **both** providers share: the query pipeline and expression
  translators, `JetMigrationsSqlGenerator`, conventions, annotations, value generation, `JetStrings`. Cross-platform,
  and it must stay that way — it may **not** reference `EFCore.Jet.Data`, because LibRed depends on it.
- `src/LibRed/*` — no ACE, no COM, runs on Linux/macOS/ARM64; its tests either need no driver at all or exist specifically to cross-check LibRed's output against the real ACE engine.

Neither provider references the other, and nothing under `src/LibRed` is referenced by the Jet provider. Both sit on
Common: `EFCore.Jet` → `EFCore.Jet.Data` + `EFCore.Jet.Common`, and `LibRed.EFCore` → `LibRed.Ado` +
`EFCore.Jet.Common`. So a change in Common has to re-run **both** suites; a change in `EFCore.Jet` or
`EFCore.Jet.Data` no longer affects LibRed at all.

## Build

```powershell
dotnet build EFCore.Jet.sln
```

Assemblies are **strong-name signed** using `Key.snk`. `TreatWarningsAsErrors=True` is set globally — fix all warnings.

`src/Directory.Build.props` also turns on `AnalysisMode=Recommended` and `EnforceCodeStyleInBuild`, so **in `src`
every CA/IDE diagnostic is a build error** (the test projects import the repo-root props and stay on the SDK
default). Fix them rather than suppress them; where a rule's own fix would change behaviour, a `#pragma` carries a
written reason. Two traps: `dotnet format whitespace` handles IDE0055 and `dotnet format style` the other IDE rules,
but **never run either against a single project when the change can touch `src/Shared`** — IDE0005 is evaluated per
project, and formatting one will delete a using the other four consumers still need. The implicit usings those
shared files rely on are declared once in `src/Shared/SharedSource.props`.

### Local EFCore Repository (optional)

To develop against a local EF Core build instead of NuGet packages, copy `Development.props.sample` to `Development.props` and set `LocalEFCoreRepository` to your EF Core checkout. That local build must be compiled with `AssemblyVersion=11.0.0.0` to avoid binding conflicts.

## Tests

**Jet** tests require a real Microsoft Access driver installed (ODBC or OLE DB) and an actual `.accdb` file — no mocks. The EF suites' connection strings (the LibRed ones included, which need no driver) are configured via:
- `test/EFCore.Jet.FunctionalTests/config.json` (OLE DB example present)
- `test/EFCore.Jet.Tests/config.json` (ODBC `DBQ=` form)
- `test/EFCore.LibRed.FunctionalTests/config.json` and
  `test/EFCore.LibRed.Extended.FunctionalTests/config.json` (LibRed connection, one per SQL mode)
- Or env var `EFCoreJet_DefaultConnection` (the Jet suite) / `EFCoreLibRed_DefaultConnection` (both LibRed
  suites)

**LibRed** tests split in two: `LibRed.Core.Tests`, `LibRed.Engine.Tests`, `EFCore.LibRed.FunctionalTests` and `EFCore.LibRed.Extended.FunctionalTests` need **no driver at all** and CI runs them on Linux/Windows/macOS plus ARM64 legs — that matrix is what proves the cross-platform claim, so don't add an ACE dependency to them. `LibRed.Core.AccessTests` and `LibRed.Engine.AccessTests` deliberately cross-check LibRed's output against the real engine over OLE DB, so they need Windows + ACE. `LibRed.Ado.Tests` and `LibRed.EFCore.Tests` use no driver (no OLE DB, no DAO), but CI only runs them in the Windows ACE job for now.

> **The `*.AccessTests` split is by which engine a test needs, not by subject.** A file-format test belongs in
> `LibRed.Core.Tests` if LibRed alone can decide the answer, and in `LibRed.Core.AccessTests` if ACE has to be
> asked — the two halves share a namespace and their helpers (`test/LibRed.Shared/`), so moving a test between
> them is a file move and nothing else. The ACE half runs serially; the plain half runs **in parallel** and
> takes seconds, which is why adding an ACE dependency to it costs more than it looks. Note the dependency is
> not always visible in a name or a `using`: three DAO probes reach ACE through `Type.GetTypeFromProgID`, and
> were only caught because the plain project does not suppress `CA1416`. Leave that suppression off.

**Run all tests** (requires x86 or x64 matching your driver bitness):

```powershell
dotnet test EFCore.Jet.sln --configuration Debug
```

**Run a single test class:**

```powershell
dotnet test test\EFCore.Jet.FunctionalTests\EFCore.Jet.FunctionalTests.csproj --filter "FullyQualifiedName~NorthwindQueryJetTest"
```

**Run a single test method:**

```powershell
dotnet test test\EFCore.Jet.FunctionalTests\EFCore.Jet.FunctionalTests.csproj --filter "FullyQualifiedName=EntityFrameworkCore.Jet.FunctionalTests.Query.NorthwindQueryJetTest.Where_simple"
```

**The user runs the suites and owns the baselines.** Don't run a functional suite. In particular, never run one
to make the baseline rewriter fill in an `AssertSql` — rebaselining is the user's job, and running it yourself
does not help. Build to check that something compiles; run at most the specific tests covering a change you have
just made, and only when asked or when verifying that change.

**Only re-run after changing something.** If a run failed, read the failure output before running anything else —
an unchanged command produces an unchanged result. Reaching for another run instead of reading the one you have
is the most common way to waste minutes here.

**When you do run a suite, capture the failing test *names* in the same run** — don't reduce the output to just the `Passed!/Failed!` count line and then re-run the whole suite to find which failed. Grep a pattern that catches both, e.g. `grep -iE "Passed!|Failed!|\[FAIL\]|error CS"` (xUnit prints `… [FAIL]` and `Failed <FullyQualifiedName>` lines as it goes), or tee the full output to a file and inspect it.

The three EF functional suites run in **fixed order by default** (`FIXED_TEST_ORDER` compile constant, set unless `-p:FixedTestOrder=false`; see `test/Directory.Build.props` — every project gets the constant, but only those suites and the empty
`EFCore.Jet.Tests` act on it) and lock culture to `en-US` via a module initializer (`test/Shared/ModuleInitializer.cs`, compiled into those suites only). The other test projects set culture themselves where it matters, and `LibRed.Core.Tests` runs its collections in parallel.

Tests that require features Jet doesn't support are skipped with a reason on the test.

**`EFCore.Jet.Tests` contains no tests.** Its only test files have been `<Compile Remove>`d since the EF 9 update, so the project builds to an empty assembly and CI does not run it. Most of what was in there is covered by `EFCore.Jet.FunctionalTests` now. Don't read a green run of it as coverage.

### Green-tests baseline

`EFCore.Jet.FunctionalTests` is gated by a committed pass-list rather than by "everything must pass":
`test/EFCore.Jet.FunctionalTests/GreenTests/ace_<version>_<odbc|oledb>_<arch>.txt` lists the tests that passed
previously for that matrix leg. Only two legs have one today — `ace_2010_odbc_x86` and `ace_2010_oledb_x86` — and
the check runs only where the file exists, so the other six legs are not gated. CI merges the shards' `.trx`
files and **fails if any listed test stops passing**; after a successful pull-request run, newly-passing tests are
appended to an existing list and pushed back by the `auto_commit` workflow (it is triggered by
`pull_request.yml`, not by `push.yml`, and never creates a list). So the meaningful question for a
change is "did anything that used to pass stop passing", not the raw failure count.

CI splits the functional suite into four shards (query core / Northwind+GearsOfWar / non-query without
CompiledModel / CompiledModel) and runs a shard up to three times if the runner crashes (on a leg with a
pass-list, a shard that crashes all three times fails it). The two `EFCore.LibRed*.FunctionalTests` suites are
`continue-on-error` for now — they run on every push that touches LibRed, but their remaining failures don't
block.

### Docker images

`.docker/` builds Windows images preloaded with a given ACE version and bitness
(`windows-ace-{12.0,16.0,none}-{x64,x86}.dockerfile`, built by `BuildAllDockerfiles.ps1`) — useful for reproducing a
matrix leg locally without installing that ACE on your own machine.

## Project Structure

```
src/
  EFCore.Jet.Data/      ADO.NET driver — JetConnection, JetCommand, JetDataReader,
                        schema management, DUAL table simulation, connection pooling
  EFCore.Jet/           EF Core provider — the Jet-only half: options, connection,
                        database creator, scaffolding, transactions, type mappings
  EFCore.Jet.Common/    Jet-dialect services shared with LibRed (cross-platform, no
                        EFCore.Jet.Data reference) — query pipeline and translators,
                        migrations SQL generation, conventions, annotations,
                        value generation, JetStrings
  EFCore.Jet.Odbc/      Provider factory for ODBC data access
  EFCore.Jet.OleDb/     Provider factory for OLE DB data access
  Shared/               Shared source files compiled into multiple src projects
  LibRed/               Native, fully-managed Jet/ACE engine (cross-platform) —
                        see "LibRed" section below and src/LibRed/README.md

test/
  EFCore.Jet.Data.Tests/          Unit tests for the ADO.NET driver layer            [Windows + ACE]
  EFCore.Jet.FunctionalTests/     EF Core specification tests (adapted from EF Core's
                                  own suite); owns GreenTests/ and Northwind fixtures [Windows + ACE]
  EFCore.Jet.Tests/               EMPTY — its test files are <Compile Remove>d        [Windows + ACE]
  EFCore.Jet.IntegrationTests/    Integration scenario tests                          [Windows + ACE]
  JetProviderExceptionTests/      Exception-path tests; also hosts Northwind.accdb,
                                  which every LibRed.* test project and LibRed.Benchmarks
                                  link to as their fixture (the EF functional suites
                                  build theirs from test/Northwind.sql)               [Windows + ACE]
  LibRed.Core.Tests/              File-format read/write through LibRed alone      [cross-platform]
  LibRed.Core.AccessTests/        File-format tests cross-checked against ACE          [Windows + ACE]
  LibRed.Engine.Tests/            Planner/executor, no engine dependency           [cross-platform]
  LibRed.Engine.AccessTests/      Engine tests that cross-check against ACE           [Windows + ACE]
  LibRed.Ado.Tests/               ADO.NET surface                       [no driver; CI's Windows ACE job]
  LibRed.EFCore.Tests/            LibRed EF Core provider: query round-trip,
                                  database-first scaffolding            [no driver; CI's Windows ACE job]
  LibRed.Shared/                  Helpers compiled into the Core/Engine test pairs and LibRed.Ado.Tests
                                  (TemporaryDatabase, …; AceTestDatabase into the AccessTests only;
                                  MalformedFile into LibRed.Core.Tests and LibRed.Core.Fuzz)
  EFCore.LibRed.FunctionalTests/  EF Core specification suite over LibRed, compatible
                                  SQL mode (Jet-dialect SQL)                        [cross-platform]
  EFCore.LibRed.Extended.FunctionalTests/
                                  The same suite in extended SQL mode; its own
                                  baselines, because the SQL differs               [cross-platform]
  LibRed.Benchmarks/              BenchmarkDotNet harness over the engine directly — no EF, no
                                  ADO. Suites for end-to-end queries, the parse/plan/execute
                                  split, storage, writes, DDL, catalog, and an opt-in ACE
                                  head-to-head. `-- --validate` checks the SQL corpus.
                                  See its README.md                                [cross-platform]
  LibRed.Core.Fuzz/               SharpFuzz + libFuzzer harness over LibRed.Core: damaged databases
                                  and blob decoders, held to the sweep's leak contract. Not in CI;
                                  needs third-party tools. See its README.md       [cross-platform]
  EfHeadToHead/                   Per-stage timings of the same LINQ queries through EFCore.Jet over ACE and
                                  both LibRed modes. Not in EFCore.Jet.sln             [Windows + ACE]
  Shared/                         For the EF functional suites: ModuleInitializer.cs (locks culture to
                                  en-US) and TestUtilities/ (test orderers, crash detection, conditions)

tools/
  sortkey-table/        Generates the Windows NLS sort-weight table LibRed's index keys use
  JetLockTrace/         Decodes ACE .laccdb/.ldb locking from a trace of its file calls — a ProcMon
                        capture, or JetLockScenario's own; also `probe` (who is connected), `hold`
                        (take one lock as another user) and `watch` (sample the commit slots)
  JetLockScenario/      Drives real ACE over OLE DB one command at a time and marks each step in the
                        trace: a ProcMon capture's, or with `--trace <file.csv>` its own record of
                        ACE's file calls — for measuring ACE's locking         [Windows + ACE]
  Resources.tt          Resource generation template
```

Sibling instruction files: `AGENTS.md` (Codex) and `.github/copilot-instructions.md` mirror parts of this file —
when you change guidance here, check whether they need the same edit.

## Architecture: Two-Layer Design

**Layer 1 — `EFCore.Jet.Data`** wraps the raw ODBC/OLE DB driver:
- `JetConnection` detects whether the connection string is ODBC or OLE DB and delegates to the appropriate inner `DbConnection`.
- `JetCommand` rewrites SQL at runtime: handles `SELECT SKIP`, emulates `@@ROWCOUNT`, rewrites `TOP @param`, parses `IF NOT EXISTS ... THEN ...` syntax, and intercepts stored-procedure creation.
- `JetConfiguration` holds global settings: `TimeSpanOffset` (Jet has no TimeSpan; dates are offset from 1899-12-30), `IntegerNullValue`, `UseConnectionPooling`. The DUAL table name is **not** here — it moved to `JetDualTable` in `EFCore.Jet.Common`, because the shared SQL generator emits it and the scaffolding factory detects it.
- Schema operations (create/drop database, list tables) have three implementations: ADOX, DAO, and Precise, selected based on available COM libraries.

**Layer 2 — `EFCore.Jet` + `EFCore.Jet.Common`** is the EF Core provider. The split is by *what varies per
provider*, not by subject area: anything bound to the ODBC/OLE DB driver or to one provider's identity stays in
`EFCore.Jet` (options, connection, database creator, transactions, execution strategy, scaffolding, type mappings,
`AddEntityFrameworkJet`, `UseJet`), and the dialect itself lives in `EFCore.Jet.Common` so LibRed can register the
very same services. Where LibRed needs different behaviour it owns a 1:1 copy in `LibRed.EFCore` rather than the
shared type subclassing or branching — see `LibRedConventionSetBuilder`, `LibRedHistoryRepository`,
`LibRedCodeGenerator`, `LibRedDesignTimeServices`. The types below are named where they live today:
- `JetServiceCollectionExtensions.AddEntityFrameworkJet()` registers all provider services.
- `JetQuerySqlGenerator` extends `QuerySqlGenerator` to produce Jet-compatible SQL — converts `CAST` to Jet VBA functions (`CBOOL`, `CINT`, `CLNG`, etc.), handles boolean/numeric null semantics.
- `JetQueryTranslationPostprocessor` applies Jet-specific query rewrites in this order: skip/take transformation → base postprocessing → ORDER BY lifting. `JetSkipTakePostprocessor` emulates `SKIP`/`OFFSET` since Jet only supports `SELECT TOP n`. LibRed's copy runs the same two steps but gates both on `LibRedSqlMode.Compatible`.
- `JetMigrationsSqlGenerator` generates DDL for Access. It **does** emit `ALTER TABLE … ALTER COLUMN` (Jet's form folds the default value into the `ALTER COLUMN` rather than taking a separate operation); constraint support is still limited.
- `JetHistoryRepository` implements migration locking via a `__EFMigrationsLock` table with `LockReleaseBehavior.Explicit`.
- `JetRelationalConnection` creates an "empty" (masterless) connection for database creation/drop operations.

## Key Jet SQL Constraints

These shape much of the query pipeline complexity:
- No `OFFSET` — emulated via subquery or `TOP`+skip in the data layer
- `SELECT TOP n` only supports a literal integer, not a parameter (rewritten at command level)
- Subqueries in `SELECT` list are limited; scalar subqueries only work in `FROM`
- No parallel transactions (OLE DB)
- No millisecond precision in `DateTime`
- `CROSS JOIN` and mixed `JOIN`/comma syntax must be ordered correctly
- Booleans stored as `-1`/`0` (numeric), not `TRUE`/`FALSE`
- `GUID` support is indirect
- No `rowversion`, no `DateTimeOffset`, no nullable `BIT`

## Heritage: Jet Is Built on OLE Automation

Most of the constraints above are not arbitrary Jet choices — they are **OLE Automation semantics**, inherited
because Access is a VBA host built on OA/COM types, with DAO and ADOX as COM libraries over the top. Recognising
this makes the behaviour predictable rather than mysterious, and it tells you *where the spec lives*: when Access
and .NET disagree, the OA definition is usually the tiebreaker, and matching Access means matching a mid-90s COM
contract.

- **Dates** — the 1899-12-30 epoch is the OA `DATE` type: a `double`, integer part days, fraction time of day.
  OA has no TimeSpan, hence `JetConfiguration.TimeSpanOffset`.
- **Booleans as `-1`/`0`** — `VARIANT_BOOL`, where `VARIANT_TRUE` is `0xFFFF`. A VARIANT choice, not a storage one.
- **Currency** — OA's `CY`: an `int64` scaled by 10,000, so exactly four decimal places.
- **`GUID` being indirect**, and the general awkwardness of type coercion — everything funnels through VARIANT.
- **VBA functions are OA-era Basic runtime**: `ROUND` widens Currency to Double; `Rnd` is the VB6 24-bit LCG
  (see `SessionState.RandSeed`); `VarType`/`TypeName` return VARTYPE codes and VB type names, where `Integer`
  is Int16 and `Long Integer` is Int32 — a 16-bit-era naming hangover that regularly confuses.

> **Two kinds of OA dependency — know which you are touching.** Behaviour that is *contractually pinned* is safe:
> what we implement ourselves (the epoch constants, CY scaling, `VARIANT_BOOL`, the `Rnd` LCG, `VarType`), and
> BCL APIs defined against an OA type — `DateTime.FromOADate`/`ToOADate` specify the 1899-12-30 epoch and the
> days-plus-fraction double, so they cannot drift without breaking their own contract. The risk is *unspecified
> rounding or precision policy inside a general-purpose coercion* — `Convert.ToDecimal(double)` and friends —
> where the OA behaviour was implementation detail rather than contract, and can therefore change
> underneath us. It did: dotnet/runtime#130566 (.NET 11 preview 7) dropped `Convert.ToDecimal`'s 15-significant-digit
> rounding, which came from OA's own `VarDecFromR8` and had been stable since the 1990s. That turned
> `SUM(ROUND(UnitPrice, 2))` into `58.600000000000001421085471520`. The fix was to own it:
> `src/Shared/Data/JetDecimalConverter.cs` (compiled into both EFCore.Jet.Data and LibRed.Core; every LibRed
> assembly uses the Core copy, and any double/float that can reach a decimal goes through its `ToDecimal`, never
> `Convert.ToDecimal` or a cast). **When a long-stable conversion suddenly misbehaves with no code
> change on our side, suspect the runtime's OA-era compatibility behaviour before suspecting the provider.**

## LibRed — Native Managed Engine

(No longer a side branch — LibRed is on `master` and builds as part of `EFCore.Jet.sln`.)

A from-scratch, **fully managed and cross-platform** reimplementation of the Jet/ACE
engine under `src/LibRed/`. It reads and writes the `.mdb`/`.accdb` file format
**directly** — no ODBC, OLE DB, DAO, or ADOX — so it removes the Windows-only and
driver-bitness constraints that the rest of the repo lives with. Eventually it
subsumes the COM-based database creators (DAO/ADOX) and the OLE DB/ODBC quirk handling
in `EFCore.Jet.Data`.

**Five projects, clean dependency DAG** (`EFCore → Ado → Engine → Sql`, and `Engine → Core`):

```
src/LibRed/
  LibRed.Core/      File format: IO (PageChannel/PageBuffer), Formats (version offsets),
                    Pages, Catalog (MSysObjects → TableDefinition/ColumnDef/IndexDef), Storage
                    (Table/TableCursor/RowCodec/UsageMap), Crypto; JetDatabase entry point
  LibRed.Sql/       SQL front end: ANTLR grammar (AccessSql.g4), AST, parser, binder.
                    NO Jet dependency — binds via the ISchemaProvider abstraction
  LibRed.Engine/    Logical Plan nodes, QueryPlanner, CatalogSchemaProvider (bridges the
                    catalog to the binder), QueryExecutor, QueryEngine facade
  LibRed.Ado/       ADO.NET surface: DbConnection/Command/DataReader/Parameter/Transaction/Factory
  LibRed.EFCore/    EF Core provider over LibRed.Ado + EFCore.Jet.Common (no EFCore.Jet
                    reference): AddEntityFrameworkLibRed/UseLibRed, its own options, type
                    mappings, connection, database creator, transactions, convention set
                    builder, history repository, code generator and design-time services.
                    Two SQL modes, selected by UseLibRed(.., LibRedSqlMode): Extended
                    (the default) uses LibRed's own LibRedQuerySqlGenerator, which emits
                    standard SQL; Compatible uses Common's JetQuerySqlGenerator, so the
                    statements also run against ACE.
```

**Format version gating and auto-upgrade — LibRed already does this.** Don't grep for `JetCapabilities`;
the names are `JetVersion` / `JetDataTypeVersions` / `RaiseFormatFor`:

- `LibRed.Formats.JetVersion` enumerates the on-disk version byte (`Version3` = 0x00 … `Version17_2019` = 0x06).
- `JetDataTypeVersions.Required(type)` is the capability table: `BIGINT` needs `Version16_2016` (0x05),
  `DATETIME2` needs `Version17_2019` (0x06). **Different thresholds** — the natural assumption that ACE 16 added
  both at once is wrong, and it's measured in `docs/format/page-00-database.md`. A calculated column needs
  `Version14_2010`.
- `SchemaEditor.RaiseFormatFor` → `PageChannel.RaiseFormatVersion` **raises the file's version byte** rather than
  refusing the DDL, which is what ACE itself does — in CREATE TABLE, ADD COLUMN and ALTER COLUMN, for the SQL path
  and the Core API alike, once the statement's checks (the read-only refusal among them) have passed. The raise goes
  through `WritePage` and joins the statement's transaction, but it stays once made, as ACE's does (measured): a
  `CREATE`/`ALTER` that fails after it, or is rolled back, leaves the file raised — both rollback paths make the
  raise again, after re-deriving the in-memory `Format` from the version byte then visible — and
  `JetDatabase.DefinitionPage` re-reads itself when its version no longer matches. A Jet MDB cannot take an ACE
  version and is refused. `JetDataTypeVersions.EnsureStorable` (in `TableDefinition`) refuses whatever reaches it
  unraised. A stored query's `BIGINT`/`DATETIME2` *parameter* declares no storage: ACE stores it on an ACE 12 file
  without raising the version (verified), and so does LibRed.

The Jet provider (`src/EFCore.Jet*`) has **no** equivalent — it does no ACE version detection, and
`JetTypeMappingSource` keeps `{"bigint", …}` commented out, so `long` maps to `decimal(20,0)` regardless of the
installed engine. That asymmetry is deliberate for now; don't "fix" one side by assuming the other behaves the same.

**Build configuration:** `src/LibRed/Directory.Build.props` **imports** `src/Directory.Build.props` and adds to it:
`ImplicitUsings`/`Nullable` on, `GenerateDocumentationFile` on (IDE0005 cannot run without it), its own `NoWarn`,
and a LibRed-specific package readme in place of the Jet one the repo root packs. Because it imports rather than
bypasses, the LibRed projects inherit the same `AnalysisMode`/`EnforceCodeStyleInBuild` as the rest of `src`. The
Windows stamp is no longer a reason for any of it: each driver-bound project applies
`[SupportedOSPlatform("windows")]` itself. Strong-naming is preserved.

**SQL pipeline** (always run end-to-end, even for trivial queries, so new features add
node types rather than rewrites):
`text → ISqlParser → AST → Binder(ISchemaProvider) → BoundStatement → QueryPlanner → PlanNode → QueryExecutor → ResultSet`

**Format spec:** `src/LibRed/docs/format/` is LibRed's own verified reference for the on-disk
Jet 4 / ACE format, **split one file per page type** (plus cross-cutting topics). Start at
`format/README.md` — it maps every page type and the original §-numbers to their file, and links
the `appendix-structures.md` bare field-layout reference. It is the source of truth — keep it
updated as the format understanding grows. (`docs/jet-ace-file-format.md` is now just a redirect
stub to that folder.) Alongside it: `docs/functions.md` catalogs the supported VBA/Access function surface,
`docs/design/transactions.md` covers the deferred-write page overlay, `docs/design/catalog-cache.md` what of the
catalog is cached and what is read live, `docs/design/page-allocation.md` the page-allocation measurements,
`docs/format/locking.md` is the measured multi-user protocol — the lock file, lock offsets, commit slots — and
what LibRed does and does not do of it,
`docs/design/index-key-checksum.md` records how the index-key truncation checksum was pinned down (and why the
rule it replaced looked verified for years), and `docs/verification-backlog.md` lists every claim the docs
still call unverified, with how to settle each.

> **Rule — spec sync on every `LibRed.Core` change.** Whenever you touch the actual on-disk
> read/write code in `src/LibRed/LibRed.Core/` (page/row/index/TDEF/usage-map parsing or
> writing, type codecs, key encoding), you **must** check whether the relevant file under
> `src/LibRed/docs/format/` needs updating in the same change, and update it if so — structure/field
> changes in the matching `page-0X-*.md` (and the `appendix-structures.md` table). New offsets,
> structures, type behaviours, or write mechanics go in the spec; only record facts **verified**
> against real files (or Access's own engine) — mark anything assumed as such. If a `LibRed.Core`
> change genuinely needs no spec edit, that's fine — but the check is not optional.

Reference implementations for the binary layouts: **mdbtools** (its `HACKING.md` documents the
on-disk structures) and **Jackcess** — neither is vendored in this repo; consult them upstream.
The project detail and current status live in `src/LibRed/README.md`. ANTLR **is** the active SQL
parser: the lexer/parser are pre-generated and committed under `LibRed.Sql/Grammar/Generated/`
(managed `Antlr4.Runtime.Standard` runtime only, no build-time codegen), regenerated via
`LibRed.Sql/Grammar/generate.ps1` after editing `AccessSql.g4`.

> **LibRed takes part in Jet's multi-user locking on Windows, and nowhere else.** On a shared (non-exclusive)
> open on Windows it does what ACE does, as measured against ACE 16 (`src/LibRed/docs/format/locking.md` is the
> specification): it registers as a Jet user in the `.laccdb`/`.ldb` beside the database, and is refused the open
> while another user bars new connections (connection control), and bars them itself through
> `JetDatabase.BarsNewConnections`; writes its commit slot on
> page 0 around every batch of page writes; leaves a statement on its own waiting to be written, its page locks
> held, and writes it about 500 ms after the statement returns — or sooner at the connection's next statement,
> `COMMIT`, `ROLLBACK` or close — as ACE does (a `COMMIT` and a design change are written inside the call); keeps
> a page cache for each connection, reads the slot table every 5 seconds from the connection's open — at no
> statement, lock or commit — and drops that cache when another user's slot has moved, running meanwhile on what
> it has read, as ACE does; takes ACE's exclusive page lock when a statement first changes
> a page (the table's TDEF page first for an INSERT into a table with an AutoNumber, the global maps' page before
> reserving pages), reads the page from the file as the lock is taken, and goes on from it; and takes
> table locks — shared for reads and writes, exclusive for a design change — reading the table's definition page
> from the file under each. A refused lock is retried as ACE
> retries it and then fails with ACE's own message. No statement is run again. So LibRed and Access can write one
> file at the same time.
>
> - **Where it lives:** `LibRed.Core/IO/JetLockLayout.cs` (the one copy of the lock offsets), `JetLockFile.cs`
>   (the OS range-lock primitive), `JetUserRegistration.cs` (a connection's user, and the table of the locks it
>   holds), and the lock and publish paths in `PageChannel` / `BatchPublisher` / `PageCache`
>   (`BatchPublisher.PublishBatch` is the one place a batch and its slot writes go through, `PageCache.Poll` the one
>   place the slots are read, `PageChannel.ReadUnderLock` the read of a page as its lock is taken); beside them
>   `LockLedger.cs` (which of a connection's statement, transaction frames, waiting batch and results holds each
>   lock — the one record), `TransactionState.cs` (the open transaction's pages), `StatementScope.cs` (the running
>   statement), `ConnectionLocks.cs` (when a connection takes its table, key and long-value locks, and a result's), `TdefCounters.cs`, `CatalogRewrite.cs` and
>   `JetEngineSettings.cs` (ACE's settings by ACE's names). Locking is Core's alone: the Engine, ADO and EF layers
>   hold none of it. One Jet user per connection — per `PageChannel`, each with its own lock-file
>   handle — as each ACE connection is one, two in one process included (measured), each with a `PageCache` of its own;
>   the publish gate is still the process's, and channels that are no Jet user share one cache for each file. `ILockManager` / `MonitorLockManager` are only the in-process seam.
> - **What takes no part:** an exclusive open (no lock file, no range locks — the OS share mode does it, as
>   ACE's does) and every non-Windows platform. There LibRed is still a **single-writer** engine, and two
>   processes writing one file corrupt it. On Windows no shared open is writable without being a registered user:
>   a read-only `.laccdb` makes a writable shared open read-only, one another process holds open sharing nothing
>   makes it exclusive (both measured, as ACE meets them), and any other failure of the lock file refuses the open.
> - **Inside one process, connections are users of their own:** on a shared open on Windows a page or table one
>   connection holds in a transaction refuses another connection's *statement* — ACE's retries, then 3218, 3211 or
>   3008 — exactly as between two ACE connections in one process (measured), and no longer its COMMIT. A
>   connection's own design change of a table it has in use (its own open result, or its transaction having
>   written the table) is refused at once with 3211, on every platform and open mode, as ACE refuses it.
>   Transactions use a **deferred-write overlay** per `PageChannel`, not an undo log: writes buffer until commit
>   and publish under a lock, so a reader cannot see another handle's uncommitted pages. Where there is no Jet user
>   (off Windows) connections stay optimistic among themselves, and a stale writer fails commit with
>   a write-conflict error.
> - **The locking is still being learned; the rest is not.** Page reads and writes and the query pipeline are
>   mature, well tested and understood. The multi-user locking is not: we are still finding out what ACE does. So
>   do not assume the locking's current behaviour is correct, and do not patch over it, work around it, or bolt
>   something onto it to make a case pass. Some of it may need redesigning — and a redesign is **planned in full
>   first**, then implemented, never grown piece by piece out of fixes. Tests of the locking can and probably will
>   change as we learn more (still only to what ACE is measured to do). Tests that are *not* about locking are a
>   different matter: be very careful with them — a locking change that breaks one is far more likely to be wrong
>   than the test is.
> - **Rule — lock a page before you read what you are going to change.** Take the page's lock
>   (`PageChannel.LockForUpdate`) *before* reading the bytes a write derives from — a row, a usage map's bit, an
>   index leaf, a counter — and read them from the file under that lock. Never read first and lock at the write.
>   A path that read first lost rows against ACE (an `INSERT` appending to a page image it had read before its
>   lock), and the run-again machinery that used to cover for such paths only hid them. Where ACE takes no lock on
>   a page it leaves as it is, look first, then lock and read again before changing it.
> - **A connection reads another's commit up to 5 s late, as ACE's does** — one of its own process included.
>   Until its poll a table another connection created is not found, one it dropped fails with 3011, one it gave an
>   index fails with 3159; a test that reads one connection's write through another waits for the poll
>   (`TestDatabases.Poll` / `AwaitPoll`) or opens the second connection afterwards.
> - **Still unlike ACE, or unsafe, even on Windows:** a refused long-value read fails the whole row, where
>   ACE's fails the long-value column; and LibRed's timer always writes a waiting batch, where ACE's leaves about
>   half of the statements begun within a second of its last deferred write to its next statement or close
>   (measured; what decides it is not known). Read
>   `locking.md` and `docs/verification-backlog.md` before relying on any of it — they also list every behaviour
>   chosen without a measurement.
> - **Measuring and testing it:** ACE's behaviour is measured from its file calls, decoded by
>   `tools/JetLockTrace`: `tools/JetLockScenario --trace <file.csv>` drives ACE and records them in-process, and a
>   ProcMon capture (the user runs ProcMon) does the same from outside. A plain test plays
>   another user with a second `JetLockFile` handle, guarded to Windows; a test against real ACE goes in the
>   `*.AccessTests` projects. ACE's deferred write comes about 510 ms after a statement only when that statement
>   begins a second or more after ACE's previous deferred write; begun sooner, ACE may hold it, locks and all,
>   until its next statement — a test that waits on ACE's write keeps ACE's statements 1.5 s apart.
> - **The order of the calls** is held to ACE's by `LockOrderParityAccessTests` (`LibRed.Engine.AccessTests`): each
>   scenario runs through ACE and through LibRed with the recorder of `tools/JetLockScenario/AceCallTrace.cs`
>   hooked in, and their lock, unlock and write calls are compared line by line (`locking.md` §8.9 is the model).
>   A scenario takes about 25 s and there are over a hundred: run the ones a change touches, with
>   `--filter "FullyQualifiedName~LockOrderParityAccessTests&DisplayName~<scenario>"`. Two runs of unlocks are
>   compared as sets, by the owner's decision: the tables a join `UPDATE` closes, and the tables a `COMMIT` closes.
>
> See `src/LibRed/README.md` for the full statement of what is and isn't safe before designing anything concurrent.

## Working in This Repo

**Check before asserting.** Don't state a fact about this codebase — that a feature exists, that a gap is still
open, that a tool can or cannot do something — without having just read the code, the test, or the tool output
that shows it. Plausible-sounding inference presented as established fact is the single most expensive habit
here, because it sends the work off in a direction that has to be unwound later. Two traps in particular: the
**"Not yet" lists in the READMEs go stale** — entries are routinely closed long before anyone removes them, so
verify against the code rather than quoting the list; and a **memory or summary records what was true when it
was written**, not what is true now.

**Change the existing path; don't add one beside it.** A fix reshapes the code that already does the job: split
a method at the point where its callers differ, change what it takes, move a check to where every caller passes
through. It does not add an overload, wrapper, helper, constant or parallel method next to it. Before writing
any new member, find the code that already does that job — by what it does, not by its name: a decode, a lookup,
a layout, a check, a value — and use or reshape it. A second copy is how this codebase got its bugs: two readers
of one field that disagreed, a merged path that lost a check only one copy had, hard-coded page numbers restating
a pointer, test helpers re-implementing Core and drifting from it. A genuinely new member is fine when nothing
existing does the job; say what you checked.

**A duplicate is removed, never noted.** When a change adds a method, local function, overload, wrapper, type,
field, parameter, flag, constant or list of types, either the existing code that does that job is made to serve
and the addition goes, or the concrete input for which the existing code and the addition give different results is
stated, with file:line for both. "Accepted", "left for later", "pre-existing", "that is the pattern here", "not a
pure wrapper" and "they answer different questions" are not reasons. A duplicate found in review is removed in the
same turn or handed to an agent in the same turn; it is never carried forward as a list. A reviewer — an
orchestrating session included — confirms a claimed difference by reading both sites, not from a report.

**One copy of every function — a hard rule.** The VBA/Access and SQL functions live once, in Core's
`LibRed.Core/Storage/Types/ExpressionFunctions.cs` (and its `.Format.cs` partial), an abstract
`ExpressionFunctions<TExpression>` that both evaluators derive from: LibRed.Engine's `Execution/ExpressionEvaluator.cs`
over the SQL AST, and `LibRed.Core/Storage/Calculated/CalculatedEvaluator.cs` over a calculated column's expression.
The engine's behaviour is the authority, Null propagation included. Neither evaluator implements a function:
`ExpressionEvaluator` only resolves aggregates, checks FILTER and arity, and supplies `Evaluate`, `Text`,
`IsCurrency`, `EvaluatePower` and `RandSeed`; `CalculatedEvaluator` only applies the calculated column's gates —
ACE's whitelist, the nine `$` forms it accepts, its measured argument counts and the Null arguments whose cached error LibRed
refuses to write — and then calls the shared function. A function change is made in `ExpressionFunctions` and
nowhere else; adding function logic to either evaluator, or a second copy anywhere, is a hard failure. A
`PostToolUse` hook reminds on every edit to either evaluator.

Two things are kept twice **deliberately**, by the owner's decision (2026-11-23), and are marked `DELIBERATE
DUPLICATE` at both sites — a review does not flag them, but a change to one is made to the other:
- **The operator dispatch.** Each evaluator walks its own tree (`EvaluateBinary`/`EvaluateUnary`/`EvaluateInList`/
  `CompareAsKinds` over the SQL AST, `Binary`/`Unary`/`In`/`CompareAsKinds` over `CalcNode`) and calls the shared
  operator and value helpers in `ExpressionFunctions` (`Concat`, `And`, `Or`, `Not`, `Add`, `Arithmetic`,
  `CompareValues`, `ComparedBooleans`, the Currency steps …). The order of those calls, and the text-column-beside-a-
  computed-number rule, are written in both; the helpers are not. So is the predicate each hands `CompareInService`
  for which operands count as written (`ServiceWritten` in the engine's `CompareAsKinds`, `CalculatedEvaluator.Written`;
  2026-11-28). Where the two differ, ACE does, and the measured differences are listed at `CalculatedEvaluator.Unary`.
- **Number literal typing and the signed-number rule.** `CalculatedExpression.ParseInteger`/`ParseNumber` copy
  `AstBuilder`'s in LibRed.Sql, and `CalculatedExpression.ParsePower`/`IsSignedNumber`/`ParseOperand` copy its
  `SignedNumber`/`PowerChain`/`BuildPower` (a minus written against a digit is part of the number; `^` is
  left-associative), since LibRed.Core cannot reference LibRed.Sql — project references stay as they are.

**Never change a test because a change makes it fail.** A failing test is evidence against the change, not a test
to update. For every failing test, measure what ACE itself produces for that exact query, on that test's own schema
and data — not a similar expression, another table, or a function ACE does not have. If ACE agrees with the test,
the change is wrong: fix the code. Change the test only where it must change to match ACE's measured behaviour
exactly, and say what was measured. A `PostToolUse` hook stops the turn after every edit under `test/` to enforce it.

`.claude/settings.json` installs `PreToolUse` hooks that **deny** four things in `Bash`/`PowerShell`:

- **Changing directory** (`cd`, `chdir`, `pushd`, `Set-Location`) — the shell already starts in the repo root; use
  full paths.
- **Reading files through the shell** (`cat`, `head`, `grep`, `ls`, `find`, `Get-Content`, `Select-String`, …) —
  use `Read`, `Grep`, `Glob` instead. Shell text tools stay allowed on paths containing `scratchpad`, `.log`, `$log` or `/tmp/`.
  `git grep` and `git cat-file` are denied with them: read-only `git` is otherwise pre-allowed, which made them a
  way to spell the same read and skip the prompt. `git diff`/`log`/`show` stay allowed for reviewing history.
- **Editing source files through the shell** (`sed -i`, redirects/`tee` into `.cs`/`.md`/`.csproj`/`.props`/`.json`/
  `.ps1`/`.g4`, and any `python` invocation) — these bypass file checkpointing, so `/rewind` cannot undo them.
  Use `Edit`/`Write`.
- **`LibRed.Core.AccessTests` or `LibRed.Engine.AccessTests` in the foreground with no `--filter`** — they are
  ~12 minutes and well over 50 (`LockOrderParityAccessTests` alone is ~50 minutes), and waiting on them is dead session time. Add a `--filter` naming the tests that cover
  the change, or pass `run_in_background` and carry on working while they run. The other suites are unaffected.

`dotnet build`/`test`/`restore` and, in Bash, `git status`/`diff`/`log`/`show`/`branch`/`add`/`commit`/`push`
are pre-allowed, and PowerShell is allowed wholesale — so don't work around the hooks; the denial message is
telling you which tool to use, not that the action is forbidden. A `PostToolUse` hook also rewrites every file
the `Write` tool writes to CRLF line endings. A `Stop` hook blocks the end of a turn once while `src/` (its
`docs` folders aside) has uncommitted changes, asking for the review in "Change the existing path" above; the
next stop goes through.

## CI

`.github/workflows/push.yml` runs on every branch. A `Changes` job path-filters the push's **own** delta into two
flags — `jet` and `libred` — and skips the jobs that don't apply:

- **BuildAndTest** — the Jet matrix: ACE 2010/365 × x64/x86 × ODBC/OLE DB on `windows-latest`. The x86 legs patch
  `IMAGE_FILE_LARGE_ADDRESS_AWARE` onto `dotnet.exe` and the test hosts, because ACE in a 2GB address space dies
  partway through the largest shard.
- **LibRed** — `LibRed.Engine.Tests` and `LibRed.Core.Tests` on Linux/Windows/macOS + ubuntu-arm/windows-arm,
  no ACE anywhere.
- **LibRedAccess** — the ACE cross-check suites on `windows-latest`, plus `LibRed.Ado.Tests` and
  `LibRed.EFCore.Tests`, which need no driver but run only there for now. Two legs: the 2016 redistributable, and
  the Microsoft 365 Access Runtime installed through the Office Deployment Tool, where the version-guarded cases
  (BIGINT/DATETIME2, backtick CHECKs) actually run. The 365 leg is `continue-on-error` until it proves stable.
- **LibRedFunctional** — both `EFCore.LibRed.FunctionalTests` (compatible mode) and
  `EFCore.LibRed.Extended.FunctionalTests` (extended mode) on the five-platform matrix, `continue-on-error`.
- **NuGet** — packs for `master`, `*-servicing`, `*-wip` and release tags, attaching the packages to the run
  as the `nupkgs` artifact. It pushes to nuget.org on **release tags only**; there is no CI package feed.

## Versioning

`Version.props` owns `VersionPrefix` and `PreReleaseVersionLabel`. Bump `VersionPrefix` after each release. Valid labels: `alpha`, `beta`, `silver`, `preview`, `rc`, `rtm`, `servicing`. CI sets `OfficialVersion`, `ContinuousIntegrationTimestamp`, and `BuildSha` automatically.
