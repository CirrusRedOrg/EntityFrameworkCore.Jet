# System catalog (MSys* tables)

> Part of the [LibRed Jet / ACE file-format reference](README.md). Cross-references use the original **§-numbers**; the [section map](README.md#section-map) says which file each lives in.

## 11. System catalog

- **MSysObjects** (its TDEF is the page that page 0's catalog-root pointer at `0x20` names) lists every object. Columns include `Id`, `Name`,
  `Type`, `Flags`, `ParentId`. For a **table** object (`Type == 1`), **`Id` is the table's TDEF
  page number**. An object is excluded from the **user-table** list (as Access's own schema view
  does — it hides system *and* hidden objects) if `Flags & 0x80000002` (system: `0x80000000` +
  `0x00000002`) **or** `Flags & 0x00000008` (**hidden** — observed on nav-pane tables and on
  EFCore.Jet's `#Dual` helper) is set, **or** its name begins with `MSys` / `~` / `#`. Bootstrap:
  build a TableDefinition for MSysObjects from the page `0x20` names ([page-00 §2](page-00-database.md)) and read
  its rows like any table.

  > **Why the hidden bit / `#` prefix matter.** Missing them makes a hidden helper such as
  > EFCore.Jet's `#Dual` (`Flags = 0x08`) count as a *user* table, so a "has any user tables?" check
  > wrongly reports a schema-less database as populated — which makes EF Core's `EnsureCreated` skip
  > creating the model's tables. Real user tables carry `Flags = 0x00000000` — or `0x00040000`, the bit
  > marking a table that has a complex column (§ *Catalog rows for the hidden tables*) — so excluding the
  > system/hidden bits never drops a genuine table.

  > **The same bits name the object kind in a schema rowset** (verified against ACE's `Tables`, which
  > classifies every object by `Flags` rather than by name): the system bit (`0x80000000`) makes it a
  > **`SYSTEM TABLE`** — the engine's own catalog, `MSysObjects` / `MSysQueries` / `MSysRelationships` /
  > `MSysACEs` / `MSysComplexColumns`; the hidden bit (`0x08`) without it makes an **`ACCESS TABLE`** —
  > Access's application tables, the nav-pane group and `MSysResources`; anything carrying `0x00030000`
  > is **not listed at all** (the `MSysComplexType_*` tables, `Flags 0x80030000`); everything else is a
  > **`TABLE`**, which is why `MSysAccessStorage` (`Flags = 0`) appears among the user tables despite its
  > name. A stored query is listed in the same rowset as a **`VIEW`** only when its `0x01` OPERATION row's kind is
  > SELECT (or it has none) and it has no `0x02` parameter rows; every other stored query — a UNION, a crosstab,
  > an action, data-definition or pass-through query, or one declaring parameters — is a **procedure**, listed in
  > ACE's `Procedures` rowset and not in `Tables` or `Views` (verified vs ACE's OLE DB rowsets). A plain SELECT
  > naming a parameter it does not declare is a procedure too, though nothing in `MSysQueries` marks it.

  **Object kinds.** `Type` names the kind and `ParentId` the **container** it sits in; the containers are
  themselves rows, of `Type 3`. Across Access-written files:

  | `Type` | Kind | `ParentId` (container) | Non-null blob/link columns |
  |---|---|---|---|
  | `1` | local table | `Tables` (`0x0F000001`) | `LvProp`, `Owner` |
  | `2` | the database object, `MSysDb` | `Databases` | — |
  | `3` | container: `Tables`, `Databases`, `Relationships`, `Forms`, `Reports`, `Scripts`, `Modules`, `DataAccessPages`, `SysRel`; `Flags` `0` or `0x80000000` | `0x0F000000`, which has no row of its own | — |
  | `5` | query | `Tables` | `Lv`, `LvExtra`, `LvProp` |
  | `6` | linked table; `Flags` `0x00200000` or `0x00B00000` | `Tables` | `Connect`, `Database`, `ForeignName`, `Lv`, `LvProp` |
  | `8` | relationship | `Relationships` (`0x0F000003`) | `LvProp` |
  | `9` | CHECK constraint, and DAO's `SingleRecord` every database is created with; `Flags` `0x10000000`, `Owner` null | `Relationships` | `Connect`, `Database`, `ForeignName` |
  | `-32757` (`0x800B`) | database document: `SummaryInfo`, `UserDefined`, `AccessLayout` | `Databases` | `LvExtra`, `LvProp` |
  | `-32758` (`0x800A`) | a row per user (`Admin`) | `SysRel` | `LvExtra` |
  | `-32761` (`0x8007`) | module | `Modules` | — |
  | `-32764` (`0x8004`) | report | `Reports` | — |
  | `-32766` (`0x8002`) | macro | `Scripts` | — |
  | `-32768` (`0x8000`) | form | `Forms` | — |

  The last column lists what a row of that kind *can* carry, not what every one does: a query or relationship
  written by ACE or LibRed leaves `LvProp` null (below), where Access fills it.

  > **A table's row with a null `Id`, `Name` or `Flags`** (measured, by clearing the column's null-bitmap bit).
  > The database still opens. A null **`Flags`** is no flags: the table reads as usual, and `MSysQueries`, its
  > system bit gone, is listed as a `TABLE`. A null **`Id`** leaves the table listed but unreadable — *"Unrecognized
  > database format"* — and on `MSysQueries` leaves no views at all. A null **`Name`** fails the table list
  > (`E_FAIL`). LibRed reads a null `Flags` as `0` and refuses a table whose row has no `Id` or `Name` as
  > `InvalidDataException`.

  > **A name is unique within its container, and only there.** That is the rule the unique `(ParentId, Name)`
  > index states, and the one ACE applies (verified): a new table (`CREATE TABLE`,
  > `SELECT … INTO`, a rename) or query (`CREATE VIEW` / `CREATE PROCEDURE`) is refused when a table, query or
  > linked table already has its name — *"Table 'X' already exists."* and *"Object 'X' already exists."*
  > respectively — and may take the name of a relationship, form, report, macro, module, database document or
  > container. A relationship's name collides only with another relationship's (§ *Relationships* below).
  >
  > **Two names are the same name when the database's collation keys them equal** — the index's own rule, which
  > ACE also applies to finding a table by name and to finding a column by name (verified in a General-Legacy
  > database; *unverified* in the other collations).
  > So case, width, kana type and the collation's expansions do not tell names apart (`a`/`ａ`, `ア`/`ｱ`,
  > `あ`/`ア`, `ss`/`ß`, `ae`/`æ`, `2`/`²`, `å`/`Å` U+212B), nor do trailing spaces or characters of no weight
  > (`pre`/`preț`, `oraș`/`oraț`, `cd`/`c㐀d`, two names differing only in an emoji); letters the collation weighs
  > apart are different names even where a simple case fold pairs them (`µ`/`Μ`, `ƀ`/`Ƀ`), as is a soft hyphen.
  >
  > **Creating a column does not follow it.** `ALTER TABLE … ADD COLUMN` accepts a column whose name the collation
  > keys equal to one the table already has, except where the two are also equal ignoring case, width and kana
  > type (verified for the cases above; the exact predicate is *unverified*); `CREATE TABLE` accepts two such
  > columns too (verified for names differing only by characters of no weight or by trailing spaces). The table then holds two columns
  > every reference resolves to the first of: `UPDATE … SET [preț] = 2` writes `[pre]`, and `[preț]` itself is
  > reachable only by position, as `SELECT *` shows. That is the Microsoft 365 runtime; ACE 2010 and the ACE 2016
  > redistributable refuse the second column — *"Field 'preț' already exists in table 'T'."* — in `ADD COLUMN` for each
  > of those cases, and in `CREATE TABLE` (verified for `pre`/`preț`). LibRed refuses such a column on create too, and
  > refuses a reference that matches two columns of one table, rather than read or write the wrong one.

  **Writing a table object** (verified against Access-written rows). A complete user-table row sets:
  `Id` = TDEF page; `ParentId` = `0x0F000001` (the database's "Tables" container, constant);
  `Type` = `1`; `Name`; `Flags` = `0`; `Owner` = the 2-byte binary SID of the **admin** user, who creates it,
  *as this file masks it* (see the SID note below — the bytes differ per database); and `DateCreate` /
  `DateUpdate`. A change to the table's definition advances `DateUpdate` and leaves `DateCreate`; so does a
  rename, which changes only the row's `Name` and `DateUpdate` (verified, DAO's `TableDef.Name`). The other
  columns (`Connect`, `Database`, `ForeignName`, `Lv*`, `RmtInfo*`) are null **except `LvProp`**,
  an OLE long-value blob ("MR2"-prefixed) holding the object's **extended properties** — including
  column-level properties such as *Required* (see §3.4) and *DefaultValue*.

  > **Permission rows (`MSysACEs`) — one per object, verified.** Every new object needs
  > `MSysACEs` rows or Access warns about permissions when opening it (a **table** still opens; a **query**
  > opens but pops a permissions warning). The table has exactly **four columns**:
  > `ObjectId` (Int32, the object's id), `SID` (Binary, a security id), `ACM` (Int32, an access mask), and
  > `FInheritable` (Boolean). Each row sets `ObjectId` = the object id, `SID` = a 2-byte binary security id,
  > `ACM` = an access mask, `FInheritable` = false, and the object's `ObjectId` index must be maintained so
  > Access's security check finds them.
  >
  > **A new object's rows are its container's inheritable grants (verified).** Each container —
  > `Tables` (`0x0F000001`, which holds queries too) and `Relationships` (`0x0F000003`) — carries `MSysACEs`
  > rows of its own, some marked `FInheritable`. A new object gets one row per account those inheritable rows
  > name: the **Creator** account's grant becomes the grant to the object's **owner** — the user who created
  > it, the admin user for everything LibRed writes — and every other inheritable grant is copied for its own
  > account, OR'd into the owner's row when it names the owner too. The owner's row comes first. So the masks
  > are the database's, not the object class's:
  > - A fresh DAO/ACE database's `Tables` container grants Creator `0xF00FE` and the Users group `0xFFEFF`
  >   (its admin row, `0x60001`, is not inheritable), so a new table, view or query gets admin `0xF00FE`,
  >   Users `0xFFEFF`.
  > - A database whose `Tables` container also grants admin `0xFFEFF` inheritable has both rows `0xFFEFF`.
  > - The `Relationships` container grants Creator `0xF00FE` and Users `0xFFFFF`, so a relationship
  >   gets admin `0xF00FE`, Users `0xFFFFF`.
  >
  > The route does not matter: ACE's SQL DDL and the Access UI give the same rows in the same database.
  >
  > (System-table `MSysACEs` rows in an existing file carry restricted masks like `0x60000`/`0x14` and a long
  > per-database owner SID; those are the pre-existing catalog's, not what a writer emits for a new object.)

  > **The SIDs are per file, and have to be read out of the file being written (verified).** An on-disk SID is
  > a workgroup account SID XOR'd with a mask that differs per database and is stored nowhere
  > ([page-00 §2.3](page-00-database.md)). It is recoverable all the same: `MSysObjects` is owned by the
  > **Engine** account (`02-03`) in every file, so `mask = MSysObjects.Owner ^ 02-03`, and every other account
  > follows from it — a file whose `MSysObjects.Owner` is `680E` has mask `6A-0D`, under which `690C` is
  > admin `03-01`, `680C` Users `02-01` and `6809` Creator `02-04`. An object written with a **different**
  > file's SIDs carries an owner that names no account in the file it sits in, so a writer adding an object to
  > a database it did not create must take the mask from that database. Page 0 gives the whole keystream too,
  > and is the surer source: after a key change Access can leave `MSysObjects`' own owner un-re-masked
  > ([page-00 §2.3](page-00-database.md)).

  > **Property blob (`LvProp`) format — verified byte-for-byte against ACE.** A 4-byte signature
  > (`MR2\0` on ACE, `KKD\0` on older MDB) then blocks, each `[int length][short type][body]` with the
  > length covering the whole block. Type `0x80` is the **property-name pool** (`[short len][UTF-16
  > name]` repeated, indexed 0,1,…). Other blocks are a **per-owner value map** (owner = a column name,
  > or `""` for the table): `[short ownerRecLen][short 0][short nameLen][owner name]` then property
  > entries `[short entryLen][byte flags][byte dataType][short nameIndex][short valueLen][value]`.
  > The owner record's second field is **always zero** (verified).
  > The per-entry flag byte is a **bit field**. Bit `0x01` marks a **DDL/property-definition property**; an
  > ordinary property has it clear. It is exactly DAO's `DDL` argument (verified): the engine's built-in
  > properties set through DAO — `ValidationRule`, `ValidationText`, `DefaultValue`, `Required`,
  > `AllowZeroLength`, on a column and on the table alike — are written `0x01`, a property appended with
  > `CreateProperty(…, DDL:=True)` is `0x01`, and one appended with `DDL` left at its default (`Caption`,
  > `Description`) is `0x00`. **ACE only recognises a column's `DefaultValue` and `Required` with the bit set**
  > (verified): with it clear, an `INSERT` omitting the column stores NULL rather than the default, and an explicit
  > NULL is accepted into the `NOT NULL` column. The table's `CheckConstraints` entry is enforced either way.
  > LibRed's reader applies `DefaultValue` and `Required` only with the bit set, as ACE does; every writer seen sets
  > the bit on them. **A set bit makes the property part of the definition** (verified): under user-level security a
  > user without `dbSecWriteDef` on the table can change and delete a column's `0x00` property, but is refused
  > *"You do not have the necessary permissions to use the 'T' object"* on a `0x01` one, as on adding a field.
  > LibRed has no user-level security and so enforces none of this. Observed in files too: `CheckConstraints`, `GUID` and `ResultType` are `0x01`,
  > while `Title`, `Author`, `AccessVersion` and datasheet-layout properties are `0x00`. DAO stored a column's
  > `ValidationRule` with a trailing NUL character in the value and the table's without one (observed, not
  > explained). Bit **`0x80`** also occurs in Access-written files, on one property only: `ReplicableBool`,
  > in a stored query's own (`0x00`) block. Appending that property through DAO, or through Access's own
  > `CurrentDb`, writes it `0x00` like any other (verified), so neither API sets the bit; `ReplicableBool`
  > belongs to Jet replication, which `.accdb` does not support, so it is presumably the replication machinery or
  > a conversion from a replicated `.mdb` that writes it (inferred). The flag is independent per entry; it is not a file-version, encryption, owner, or data-type
  > marker. LibRed accepts any flag byte, writes it back unchanged, and defaults newly constructed schema
  > properties to `0x01`. The
  > `dataType` is an ordinary **`JetDataType` code** (the same byte used by column descriptors and
  > MSysQueries), and any owner — the database, a table or its columns, a query, a relationship, Access's own
  > document objects — can carry any of them (verified across Access-written files):
  > - **Text `0x0A` and Memo `0x0C` both hold UTF-16 text**, split by property rather than by owner:
  >   `Description`, `Format`, `InputMask`, `Title` and `ValidationText` are `0x0A`; `DefaultValue`,
  >   `ValidationRule`, `CheckConstraints`, `Caption`, `RowSource` and `Expression` are `0x0C` (with
  >   `DefaultValue` and `RowSource` occasionally `0x0A`).
  > - Boolean `0x01` (`Required`, `AllowZeroLength`, `UnicodeCompression`, `ColumnHidden`), Byte `0x02`
  >   (`ResultType`, `DecimalPlaces`, `IMEMode`), Int16 `0x03` (`ColumnWidth`, `ColumnOrder`, `DisplayControl`),
  >   Int32 `0x04` (`CurrencyLCID`, `Build`), Single `0x06` (the theme `…Tint`/`…Shade` adjustments), DateTime
  >   `0x08` (on `MSysDb`), Binary `0x09` (`GUID`, 16 bytes) and OLE `0x0B` (`NameMap`, `DOL`).
  > - **The type does not fix the value's size; the entry's `valueLen` does.** Some Booleans are 4 bytes
  >   (`TotalsRow` and `HideNewField` always, `AppendOnly` sometimes) and some Int16s are too (`ColumnWidth`
  >   always, `ProjVer`, `ColumnOrder` sometimes). A reader takes the length from the entry, never from the type.
  >   A four-byte Int16 is a signed 32-bit value (`ColumnWidth` `FFFFFFFF` is -1, `18060000` is 1560), and a
  >   Boolean is true when any byte is non-zero — Access writes a one-byte true as both `01` and `FF`.
  >
  > **The name pool outlives its properties.** Access keeps a property's name in the pool after deleting the
  > property itself, in the order the names were first defined — tables carrying `Description`, `Filter` and
  > `OrderBy` names with no entry using them are common (verified across Access-written files). A writer
  > rewriting a blob keeps the pool whole and appends new names; rebuilding it from the surviving entries
  > changes the blob's bytes though nothing it means has changed.
  >
  > The value-block **type** is `0x01` for a column-owned map and `0x00` for the
  > table-owned map (empty owner name), and `0x02` for an **index**-owned map, under the index's own name, not its
  > column's (verified). Access usually names an index for its column, which is why the type, not the name, must decide
  > the owner. LibRed keeps each
  > block's type as read, so a column's properties are only ever those in a `0x01` block of its name.
  >
  > An index's block follows the index (verified, properties set through DAO): renaming the index (DAO's
  > `Index.Name`) re-owns its block under the new name, in place, and `DROP INDEX`, or `DROP CONSTRAINT` on a
  > primary key, removes it, leaving the name pool as it was. `DROP CONSTRAINT` on a relationship removes the
  > child's backing index but **leaves that index's block** in the blob.
  >
  > **An owner need not be spelt as the table stores the column's name, and ACE matches it two ways** (verified,
  > owners respelt in an ACE-built General v0 file). A row write finds the column's `DefaultValue`, `Required` and
  > `AllowZeroLength` by the **database's collation, with trailing spaces counted**: an owner differing in case,
  > width, kana type, or `ß` for `ss` is applied; one differing by a long s for an `s`, a soft hyphen, or a space
  > more or fewer at the end is not (a column's name can end in spaces). Counting those spaces is the Microsoft 365
  > runtime's rule, and LibRed's; ACE 2010 and the ACE 2016 redistributable apply an owner a space more or fewer at the
  > end (verified for `Required` with a space more, `DefaultValue` with one fewer). Where two blocks name one column ACE
  > merges them — one's `Required` applies beside the other's `DefaultValue`, and of two `DefaultValue`s the later
  > wins — but some pairs it refuses at every insert (*"Invalid argument."*): a second block in full width
  > holding a `DefaultValue`, and a second block in another case beside a first holding `Required` and
  > `AllowZeroLength` as well as a `DefaultValue`. Which pairs is not settled; LibRed merges them all. A
  > calculated column's `Expression`, and `ALTER COLUMN … DEFAULT`, `DROP COLUMN` and a rename, find the block by
  > **ACE's case table** (the one `UCase` uses): case folds, width and a long s do not. A table whose calculated
  > column's `Expression` is not found so does not load (*"Property not found."*). The DDL keeps the owner's
  > spelling — a new `DefaultValue` goes into the block found, a rename writes the new name — and where it finds no
  > block, writes one of its own under the column's name, beside the one it did not match, which a full-width
  > owner then makes one of the refused pairs. ACE writes an owner as the column's name is stored. A `DefaultValue` (column property) is the expression's **source
  > text** (e.g. `42`, `'hi'`) — its evaluation semantics (what an expression may contain, the
  > DDL-parser-vs-expression-service split) are in [page-02c-default-values.md](page-02c-default-values.md);
  > table-level `CHECK` constraints are a single **table** property named `CheckConstraints` whose value is a
  > `name\0expression\0` list, terminated by an extra `\0` (verified byte-for-byte vs ACE).
  > The expression names the row it checks by **U+FFFE**, never by the table's name (verified): a column the
  > statement qualified with the table's own name is stored unqualified, or inside a subquery as `U+FFFE.column`
  > — unless that subquery reads the table itself, where the qualifier is the subquery's and is kept. ACE cannot
  > evaluate a stored `table.column` (*"Could not find field"*), so a writer must not leave one.
  > A check is otherwise stored **as written** — spacing, keyword case, `` `backtick` `` quoting and all (which
  > only newer engine builds can evaluate; see [page-02c-default-values.md](page-02c-default-values.md)) — except
  > where a qualifier was dropped outside a subquery: that expression is stored **re-formed** from its parse
  > (verified). No space about `^ * / \ + - = <> < <= > >=`; one either side of `&`, `Mod` and the word operators,
  > spelt `Not And Or Xor Eqv Imp Between In Is Exists`, with `ALike` for `LIKE`; `x <> Null` becomes
  > `x Is Not Null`, while `x = Null` stays. Brackets only where VBA operator precedence needs them — about an
  > operand looser than its operator, or as loose on its right. Names, strings, function names and `0x` literals as
  > written, save `IIf` (always so spelt) and a bare `Now` (written `Now()`); `True Yes On False No Off` each
  > capitalised as its own word; a number in plain decimal with its digits exact (`1.50` → `1.5`, `1E3` → `1000`,
  > `.5` → `0.5`); a date as `#m/d/yyyy#`, plus an unpadded 24-hour `h:n:s` when it has a time, a time alone
  > dated `12/30/1899`. A subquery's own text is kept as written. A comparison with a subquery's rows is spelt
  > `Any`, `Some` or `All` — kept as distinct words, `Some` not made `Any` — after its operator, with a space before
  > the subquery: `A>Any (SELECT …)`, `A<>All (SELECT …)` (verified).
  > `ALTER TABLE … DROP CONSTRAINT <ck>` removes the matching entry from that list and rewrites it (dropping
  > the whole table-level property block when it was the last check) — ACE-verified: after the drop ACE stops enforcing the check. (In
  > Jet/ACE `DROP CONSTRAINT` is polymorphic over the name — FK / PK / unique index / CHECK.)
  >
  > The `MSysDb` object — an `MSysObjects` row of `Type=2` with no table behind it — carries the
  > database-level properties, among them `AccessVersion`. Access writes those, not the engine: a DAO-created
  > database has none, at any `dbVersion`, and Access adds them (with `MSysAccessStorage` and the nav-pane
  > tables) the first time it opens the file. Which is why `JetDatabase` does not write them either. The
  > one place the value matters is [data-types.md](data-types.md), where it says which files carry the
  > legacy `MSysAccessObjects` store and its BigBinary (`0x11`) column.
  >
  > **`ANSI Query Mode`** — an `MSysDb` property, empty owner, `dataType` `0x04` (Int32), holding a 4-byte
  > little-endian `0` or `1`. It is the per-database half of Access's *Object Designers → SQL Server
  > Compatible Syntax (ANSI 92)* option: `0` = ANSI-89, `1` = ANSI-92. (The *"Default for new databases"*
  > checkbox beside it is an application setting and appears nowhere in any file; it only decides what Access
  > stamps into the next database it creates.) The two modes name the `LIKE` wildcard sets — ANSI-89 `*` `?`
  > `#`, ANSI-92 `%` `_` (verified).
  >
  > **The engine does not consult it.** With the property absent, `0` or `1`, across OLE DB, ODBC and ODBC with
  > `ExtendedAnsiSQL=1`, results are identical, for ad-hoc SQL and for
  > a saved query alike, whether the saved query was written by ACE itself or by LibRed. The wildcard set
  > comes from the **connection**: OLE DB is ANSI-92, plain ODBC reads a saved query's pattern as ANSI-89, and
  > ODBC with `ExtendedAnsiSQL=1` — which `JetConnection` sets on every ODBC connection — is ANSI-92 again.
  > So this property records what Access's own UI will do with the file, not what any engine does with it.
  >
  > **Absent is not the same as `0`.** A clear checkbox is recorded as an explicit `0`; absent means nothing
  > ever wrote the property. Neither DAO nor Access-on-first-open writes it: a pristine DAO 2000 file carries
  > an `MSysDb` row with **zero** properties, and after Access opens it the row has nine — still not this one
  > (verified). A populated blob without it is an ordinary state rather than an old-format quirk.
  >
  > LibRed neither reads nor writes it, because acting on it would diverge from the engine: its SQL surface is
  > ANSI-92 throughout, which is what every connection into an ACE database uses. Note the trap — Access's
  > saved queries are full of ANSI-89 `*` patterns, which makes
  > it look as though the file's mode must be driving them. It isn't; the connection is.
  >
  > **Property-reader/writer guardrails.** LibRed validates the signature and consumes the blob exactly to
  > its end. Every block, pooled UTF-16 name, owner record, property entry, name-pool index, and value length
  > must remain within its declared parent and use the exact nested lengths above. `Read`,
  > `AddColumnProperties`, and `RemoveOwner` share this representation. Serialization preflights every
  > 16-bit name, owner-record, entry, value, and name-index field plus the 32-bit block lengths before emitting
  > bytes; unmodelled `RawValue` payloads still round-trip verbatim.
  >
  > **`Required` (NOT NULL)** is a per-column **boolean** property (`dataType 0x01`, one `0x01` byte); a
  > **nullable** column has **no** `Required` property when SQL DDL made it, and a `Required` of 0 when DAO did — on
  > every field it creates, and for `Field.Required = False` (verified). An AutoNumber column follows the same rule: one
  > declared `NOT NULL` (`COUNTER NOT NULL`, `INT NOT NULL IDENTITY`) carries `Required`, and one declared
  > without it has none (verified vs ACE). Within a column's map CREATE TABLE, ADD COLUMN and ALTER COLUMN write
  > `DefaultValue` and `Required` in the order the clauses give — `DEFAULT x NOT NULL` `DefaultValue` first, `NOT NULL
  > DEFAULT x` `Required` first — and of two DEFAULTs keep the last's value in the first's place, so
  > `DEFAULT a NOT NULL DEFAULT b` writes `DefaultValue` b first (verified, each statement); the
  > name-pool order follows first appearance across all properties — **not** alphabetical (verified): names
  > first appearing as `Required`, then `DefaultValue`, then `CheckConstraints` are pooled as
  > `["Required","DefaultValue","CheckConstraints"]`, not `["CheckConstraints","DefaultValue","Required"]`.
  > Example (`Req int NOT NULL, …, Def int DEFAULT 7 NOT NULL`): name pool `["Required","DefaultValue"]`, then `Req`'s `Required`, then `Def`'s `DefaultValue`=`7`
  > and `Required` — reproduced byte-for-byte by `PropertyBlob.Write` (which pools each new name where it first
  > appears, after whatever pool the blob being rewritten already had).
  >
  > **Unmodelled properties round-trip verbatim.** LibRed *interprets* `DefaultValue`, `Required`,
  > `AllowZeroLength`, `CheckConstraints` and the text `ValidationRule`/`ValidationText` (the last two read and
  > enforced, [page-02c](page-02c-default-values.md#validation-rules), and surfaced through
  > `INFORMATION_SCHEMA.{TABLES,COLUMNS}.VALIDATION_RULE/VALIDATION_TEXT` to match EFCore.Jet's ADOX
  > `Jet OLEDB:{Table,Column} Validation Rule/Text`, but not written: ACE's SQL has no syntax for them), while a
  > database-first file may carry many more per column (`Format`, the numeric `DecimalPlaces`, …).
  > `AllowZeroLength` is a Boolean DAO writes on every text field it creates — `0` unless asked for `1` — and a
  > column SQL DDL creates carries none; ACE refuses a zero-length string where it reads `0` ("Field
  > '<table>.<column>' cannot be a zero-length string."), and takes one where it is `1` or absent (verified), as
  > LibRed does (`ColumnDef.AllowZeroLength`). An
  > ALTER that edits one property rewrites the whole blob (`PropertyBlob.Read` → mutate → `Write`), so
  > `PropertyBlob.Property` keeps each value's **exact stored bytes** (`RawValue`) and re-emits them unchanged —
  > a property LibRed doesn't model is never dropped or corrupted by the best-effort UTF-16 value decode (which
  > would mangle a numeric one).
  >
  > LibRed **writes** `DefaultValue`, `Required` and `CheckConstraints` properties (`PropertyBlob.Write`) and
  > **reads** them back (`ColumnDef.DefaultValue`, `ColumnDef.IsNullable`, `TableDefinition.CheckConstraints`),
  > applying the default when an insert omits the column and **rejecting** an insert that leaves a required
  > column null ("You must enter a value in the '<table>.<column>' field.", matching Access). Access
  > **applies the default**, **enforces Required**, and **enforces the CHECK** on its own inserts —
  > including on a LibRed-created table (verified: ACE rejects an insert omitting a LibRed `NOT NULL`
  > column). `LvProp` is stored as any long value is ([long-values.md](long-values.md), *Writing long
  > values*): inline in the row up to 64 bytes, on a packed LVAL page (descriptor flag `0x40`) past that, and
  > chained once it outgrows one page.
  > **Verified:** Access opens the file and **applies the default** on its own insert that omits the column.
  >
  > **`ALTER COLUMN … SET DEFAULT expr` / `DROP DEFAULT`** are LvProp edits only — no TDEF/type change. Both
  > read the `LvProp` blob, mutate the target column's map, and rewrite it: SET replaces that column's
  > `DefaultValue` where it stands — before a `Required`, it stays before it — or adds one (verified, and so does an
  > `ALTER COLUMN … DEFAULT`); DROP removes **only** the `DefaultValue` property, leaving `Required` (and the
  > column's type) intact. ACE-verified: after a LibRed `DROP DEFAULT`, ACE no longer applies the default on
  > an omit-insert yet still rejects a null in a `NOT NULL` column; `SET DEFAULT` is applied on ACE's own
  > insert. (EF Core emits `ALTER COLUMN c DROP DEFAULT` in migrations.)
  >
  > **`ALTER COLUMN … NOT NULL` / `NULL`** is likewise an LvProp edit (verified): NOT NULL sets the boolean
  > `Required` property (the write side of what CREATE does at §3.4) — appended to the column's block, or a
  > `Required` already there (DAO writes `Required` 0) set to 1 where it stands, gaining the DDL flag if it lacked it.
  > Where two blocks name the column, NOT NULL sets the first's `Required` and leaves the second's as it is (a first
  > of 0 becomes 1; two of 1 stay). ACE's own `ALTER COLUMN … NULL`
  > changes nothing — an existing `Required` stays, whether CREATE, ALTER or DAO wrote it, and no SQL statement
  > clears it. DAO's `Field.Required = False` does: it sets the `Required` the column has to 0 where it stands —
  > the first, where two blocks hold one — and the column takes NULL. LibRed's `ALTER COLUMN … NULL` writes what
  > DAO's does. A DEFAULT in the same statement is applied in the order written — a new `NOT NULL DEFAULT x`
  > leaves `Required` before `DefaultValue`, `DEFAULT x NOT NULL` after it.
  >
  > **A column's NULL / NOT NULL / DEFAULT placements** (verified, CREATE TABLE, ADD COLUMN and ALTER COLUMN each):
  > refused as syntax errors are, in this precedence, a `NULL` after the DEFAULT — any, in CREATE TABLE (*"Syntax
  > error in CREATE TABLE statement."*) and ALTER COLUMN (*"… in ALTER TABLE statement."*), and in ADD COLUMN only a
  > `NULL` that another `NULL` or `NOT NULL` follows (*"… in ALTER TABLE statement."*), so ADD COLUMN takes
  > `DEFAULT x NULL` and `DEFAULT x NOT NULL NULL`; `NULL` and `NOT NULL` side by side ahead of the DEFAULT, in any
  > pairing, `NOT NULL NOT NULL` included (*"Syntax error in field definition."*); and `NOT NULL` twice otherwise
  > (*"Syntax error in CONSTRAINT clause."*). `NULL DEFAULT x NOT NULL` is taken by all three.
  >
  > **`ALTER COLUMN c COUNTER(seed, increment)` reseed** (KB 884185 fix) — when `c` is already an AutoNumber
  > of the same type, this changes only the *next* id, so LibRed does an **in-place TDEF header edit** (`0x14`
  > = seed − increment, `0x18` = increment), not a table rebuild; ACE reads the reseeded next id (verified).
  > Both ACE and LibRed **reject** reseeding a counter that participates in a relationship ("Cannot change
  > field 'X'. It is part of one or more relationships." — verified both sides). Changing the numeric type
  > still goes through the full column rewrite.
  >
  > **Promoting a plain int column to a counter** (`ALTER COLUMN <int> COUNTER(seed, inc)`) is a **deliberate
  > superset**, and also an **in-place metadata edit** — a counter is stored identically to a Long Integer, so
  > LibRed only sets the descriptor's `0x04` AutoNumber flag and the header seed/increment (`0x14`/`0x18`); the
  > existing values are untouched, no rebuild. ACE rejects the conversion outright (*"Invalid field data
  > type"*, as does SQL Server); PostgreSQL (`ADD GENERATED AS IDENTITY`) / MySQL (`MODIFY … AUTO_INCREMENT`) /
  > LibRed allow it. Verified: ACE reads the promoted counter and assigns next id = seed. Guards:
  > only one column may draw on the table's seed/increment pair (a second is rejected), and a column in a
  > relationship is rejected (matching ACE).
  >
  > That guard is about the **header pair**, not about the `0x04` flag, and the two are not the same set. A
  > complex column carries `0x04` as well but is allocated from `0x1C`, so a table can hold several columns
  > that all read as AutoNumber: `MSysResources` has two (`Id` and the complex `Data`), and a table with four
  > attachment columns beside an `ID` counter has five. Only the non-complex one is described by `0x14`/`0x18`
  > — applying that pair to the others reports a different counter's seed and increment as theirs.
  >
  > **Demoting a counter to a plain int** (`ALTER COLUMN <counter> LONG`) is the reverse in-place edit — clear
  > the `0x04` flag and reset the header to a non-AutoNumber table's state (`0x14` = 0, `0x18` = 1); values are
  > kept and the column stops auto-assigning. Unlike promotion this is **not** a divergence: ACE allows it too
  > (matching the Access UI's AutoNumber→Number change). Verified: ACE reads the demoted column as a
  > plain int and accepts explicit ids.
  >
  > **Default-value interaction** (a "Random" AutoNumber *is* a counter with a `GenUniqueID()` default, so the
  > flag and default combine). The insert path skips defaults for AutoNumber columns and only reads
  > `GenUniqueID()` to mean "random", so: **promotion** to a sequential `COUNTER(seed)` **clears a surviving
  > `GenUniqueID()` default** (otherwise the column would silently become a Random AutoNumber and ignore the
  > seed); a literal default is inert on a counter and left as-is. **Demotion preserves the default** (matching
  > ACE — ALTER-type keeps it): demoting a Random AutoNumber yields a plain int that still generates random ids
  > via its surviving `GenUniqueID()` default (ACE-verified).
  >
  > **"Random" AutoNumber (New Values = Random) is a `DefaultValue` = `GenUniqueID()`.** An AutoNumber column
  > whose *New Values* property is **Random** (rather than Increment) is stored as an ordinary AutoNumber column
  > (descriptor flag `0x04`, TDEF `0x14`/`0x18` at their plain-counter defaults `0`/`1` and **ignored**) plus a
  > **column `DefaultValue` extended-property** holding the built-in expression **`GenUniqueID()`** — the
  > function that returns a random Long. There is **no** dedicated flag or "New Values" property; the
  > Increment-vs-Random distinction lives entirely in this default expression. Verified: the ID descriptor and
  > TDEF header are **byte-identical** to an increment counter's, so
  > the ordinary DefaultValue read path surfaces it (`ColumnDef.DefaultValue` = `"GenUniqueID()"`) with no
  > special handling. A Random AutoNumber **can** be created in pure SQL (not UI/DAO-only): `CREATE TABLE T
  > (Id COUNTER DEFAULT GenUniqueID(), ...)` — also `AUTOINCREMENT`/`COUNTER PRIMARY KEY` forms — is accepted
  > by ACE and yields genuinely random signed-Long IDs on insert (verified), reading back byte-identical to the
  > UI-authored column. `GenUniqueID()` **is a real ACE default-expression**, not a marker: `SELECT
  > GenUniqueID()` errors ("Undefined function"), yet an **unquoted** `col LONG DEFAULT GenUniqueID()` **is**
  > accepted and generates a **random signed Long per row** (verified). It is accepted **only on a `LONG`
  > (Int32) column** — the same width a `COUNTER` stores; **every other type is rejected** ("Cannot place this
  > validation expression on this field"), verified for BYTE/SHORT/SINGLE/DOUBLE/CURRENCY/DECIMAL/GUID/
  > DATETIME/BIT/TEXT. Quoting it — `DEFAULT 'GenUniqueID()'` — makes it a plain literal string stored
  > verbatim. So a Random AutoNumber is effectively an AutoNumber column carrying the unquoted `GenUniqueID()`
  > default. **LibRed creates and inserts these**: `CREATE TABLE ( Id COUNTER DEFAULT GenUniqueID(), … )`
  > persists the `GenUniqueID()` default to the column's LvProp (byte-identical to a UI/ACE-authored one, so ACE reads it as a Random AutoNumber), and
  > on insert the row takes a random non-zero Int32 in place of the counter's value. **The TDEF high-water (`0x14`)
  > counts all the same**: ACE moves it on by the increment for each id it draws — two `INSERT`s take it from 0 to 2 —
  > sets it to a value the statement names (77, and then −5: the last one named, whichever way it lies), and draws
  > on from there (78; −4); it is written early in a transaction as a sequential AutoNumber's is
  > ([locking §8.3](locking.md#83-the-early-write-inside-an-explicit-transaction)). LibRed counts the same for a drawn id, and for a named one by its sequential rule
  > (it does not lower the counter). `ColumnDef.IsRandomAutoNumber` gates this off the default text.
  > A **plain (non-AutoNumber) `LONG DEFAULT GenUniqueID()`** column works too: `GenUniqueID()` is a real
  > evaluable function in LibRed's expression evaluator (a random non-zero Int32), so an omitted value defaults to
  > a random Long while a supplied value is kept — matching ACE, which reads and applies a LibRed-written one.
  > LibRed also **enforces the LONG-only restriction at CREATE/ADD-COLUMN time** (`GenUniqueID()` on any other
  > type raises "Cannot place this validation expression on this field"), matching ACE.

- **LVAL (long-value) page** — a data page (type `0x0101`) whose owner field (`0x04`) is the ASCII marker
  `"LVAL"` instead of a TDEF page number. A single-page long value stores the whole payload in the
  referenced row (row 0 on a fresh page); the in-row reference descriptor is
  `[length-and-flags:4][row:1][page:3][chain-stamp:4]` (the chain stamp is zero on the inline and single-page
  forms, non-zero only on the chained form — see [long-values.md](long-values.md)). The first word is little-endian, with a 30-bit byte
  length and two flag bits: byte `0x03` masked with `0xC0` gives `0x40` = single page
  (`0x80` = inline, payload follows the descriptor; `0x00` = chained across pages). LibRed writes the
  single-page form (`LongValueStore`) and chained pages for payloads larger than one page.

  > With those fields set, Access **enumerates** a LibRed-created table (it appears in the
  > schema/Tables rowset). Maintaining MSysObjects' indexes (the composite
  > `ParentId+Name` and `Id` indexes) then lets Access **resolve the table by name** and attempt
  > to open it. Opening it then requires the table's own structures to be byte-valid to Access
  > (see §3.7).

- **Views / queries** are `MSysObjects` rows of **Type 5** with a **negative synthetic `Id`** (queries
  increment from `0x80000000`), `ParentId 0x0F000001`, `Flags 0x10000000`, `LvProp` null as ACE writes it
  (Access fills it with the query's properties).

- **Relationships** are `MSysObjects` rows of **Type 8** too — one per relationship, alongside its
  `MSysRelationships` rows (verified vs ACE: every relationship Access or ACE creates has one, whether from
  `ALTER TABLE … ADD CONSTRAINT` or a `CREATE TABLE` foreign key). `Name` is the relationship's name,
  `ParentId 0x0F000003` (the Relationships container), `Flags 0`, `Owner` = the file's admin SID (the SID note
  above), `DateCreate` = `DateUpdate` =
  the creation time, and `LvProp`, `Lv`, `LvExtra`, `LvModule`, `Connect`, `Database`, `ForeignName`,
  `RmtInfoShort`, `RmtInfoLong` all null — for one ACE creates. An Access-written relationship can carry
  `LvProp`, in the ordinary property-blob format (§11 *Property blob*).
  - **`Id`** is the next negative synthetic id: one past the highest in the file, from the sequence queries draw
    on, so relationships and queries interleave (`0x8000002C` relationship, `0x8000002D` view,
    `0x8000002E` relationship), and a dropped relationship's id is taken by the next object.
  - **`MSysACEs` rows** from the `Relationships` container's inheritable grants (§11): where it grants Creator
    `0xF00FE` and Users `0xFFFFF`, the owner (admin) SID with ACM `0xF00FE` and the Users SID with `0xFFFFF`
    (verified vs ACE).
  - **Dropping it** — `DROP CONSTRAINT`, or `DROP TABLE` of the referencing table — removes the object and its
    two `MSysACEs` rows. A `DROP TABLE` removes them after the table's own rows
    ([page-08](page-08-released-tdef.md)).
  - **Its name** must differ from every other relationship's and every CHECK constraint's (*"There is already a
    relationship named '…' in the current database."*, measured), but may equal a table's or a query's.

- **CHECK constraints** are `MSysObjects` rows of **Type 9**, beside the table's `CheckConstraints` property
  (§11), written by both `ALTER TABLE … ADD CONSTRAINT … CHECK` and a `CREATE TABLE` constraint (verified). The
  same shape as the `SingleRecord` row every new database holds:
  - `Name` the check's name, `ParentId 0x0F000003` (the Relationships container), `Flags 0x10000000`,
    **`Owner` null**, **no `MSysACEs` rows**, `Id` the next negative synthetic id from the sequence queries and
    relationships draw on. Its name must differ from every relationship's and every other check's, on whichever
    table (measured) — the unique `(ParentId, Name)` index — but may equal a table's (measured). In a `CREATE
    TABLE` the checks' and the relationships' rows are written in the order the statement declares them
    (measured, whole-file diff: two foreign keys then a CHECK give the relationships the lower ids; a CHECK then two
    foreign keys, the check).
  - **`Connect`** — the expression as the `CheckConstraints` property stores it, `U+FFFE` row qualifier and
    re-formed text included (verified). **`ForeignName`** — the table's name followed by a NUL
    character (`Setting\0`).
  - **`Database`** — what the expression reads, as text built of length-prefix characters: one character counting
    the tables, then for each table a character giving its name's length, the name, a character counting its
    columns, and each column as its length and name. The check's **own table comes first**, then each table a
    subquery names in the order the expression names it; a table's **columns in the table's own order**, each
    once (`Len([Note]) < [Level] + 20 OR [Level] > 0` reads `Level, Note`); a table read for no column
    (`COUNT(*)`) counts `0`. `[Level] < (SELECT MAX(Credit) FROM Customer WHERE City = 'Rome') + 10` on `Setting`
    is `\x02 \x07Setting \x01 \x05Level \x08Customer \x02 \x04City \x06Credit`.
  - Both Memo columns are stored as any Memo value is (data-types §7): an inline value compressed, a page one not,
    and one holding a NUL — a `0`-column count — never.
  - **`CREATE TABLE`** writes the table's own row first and each check's after it. **Dropping** a check removes
    its row; **`DROP TABLE`** removes its checks' rows before its own.
  - Every check has one: a check whose expression does not parse is refused when it is created, in `CREATE TABLE`
    and `ALTER TABLE` alike (measured), so what it reads is always known. The engine parses the expression; the
    Core API takes what it reads from the caller.
  - **What it reads is held** (measured): ACE refuses a `DROP TABLE` of a table another table's check reads — for
    columns or for none (`COUNT(*)`) — and a `DROP COLUMN` or any `ALTER COLUMN` (a re-declaration that changes
    nothing, and a `COUNTER` edit, included) of a column a check reads, the check's own table's included, with
    *"DDL cannot be completed on this table because it is referenced by constraint chkX on table chkX."* — the
    check's name in both places. A column of a read table that no check reads, and a table read only by its own
    checks, are not held. Where several checks read it, the earliest-created is named, whichever
    table it is on. A relationship's refusal, and `DROP COLUMN`'s of an indexed column, come first.
  - A **rename** is held the same way (measured through DAO's `TableDef.Name` and `Field.Name`): a column a check
    reads, its own table's included, and every table a check reads — so a table with any check of its own,
    whatever the check reads, even `CHECK (1 > 0)` — refuse a new name with the same message, a rename to the same
    name or a case-only one included. Nothing is rewritten: the check's text and its `Database` stay as they were.
    A table's refusal comes ahead of a name another object has; a column's comes after one another column has
    (*"Cannot define field more than once."*). A column renamed to its own name, or a case-only change, is not a
    collision with itself.
  - A column's **default and nullability** are **not** held: ACE changes the default (`ALTER COLUMN … SET DEFAULT`,
    `… DROP DEFAULT`) and sets or clears `Required` (DAO's `Field.Required`; Access SQL has no form that changes
    nullability alone) of a column a check reads, on its own table or another. `ALTER COLUMN c LONG NOT NULL` or
    `… LONG DEFAULT 5` re-declares the column and is held.

  > **MSysQueries columns (8, verified).** The table has exactly: `ObjectId` (Int32, the
  > query object's `Id`), `Attribute` (Byte, the row kind — see below), `Flag` (Int16, attribute-specific),
  > `Name1` and `Name2` (Text, attribute-specific names), `Expression` (Memo, attribute-specific text —
  > SQL fragments), `Order` (Binary, a 4-byte big-endian per-attribute sequence counter), and `LvExtra`
  > (Int32) — a declared parameter's facets on its `0x02` row, and null on a query that declares none (below,
  > *A declared parameter's facets* and *`LvExtra` after a sized parameter*). Only index = composite PK
  > `(ObjectId, Attribute, Order)`.

  The query itself is stored in **MSysQueries**, decomposed into rows keyed by `ObjectId`, each with an `Attribute`
  byte (verified vs ACE for the "simple SELECT" a view may contain): `0x00` =
  start record (`Flag 1` = SELECT), **`0x01` = the OPERATION row** (see below), `0x02` = a **declared parameter**
  (`Name1`=parameter name, `Flag`=Jet
  type code — same codes as on-disk column types, e.g. `8`=DateTime; **`Flag 0` is not a type code but Access's
  untyped parameter, rendered as the keyword `Value`**; one row per parameter, `Order`
  1-based), `0x03` = **options** (see below), `0x04` = the **external database** of the FROM (below) — a
  pass-through query keeps its connection string on the operation row instead (below),
  `0x05` = FROM source, `0x06` =
  output column (`Expression`=verbatim text; **`Name1`=the column's output alias** when it has one, e.g.
  `Expression=Customers.CompanyName`, `Name1=CustomerName`; a computed column stores its whole verbatim
  expression, `Expression=(FirstName + ' ' + LastName)`, `Name1=Salesperson`), `0x07` = join
  (`Expression`=condition, `Flag`=kind, and **`Name1`/`Name2`=the two tables named in the condition** —
  `Customers.CustomerID = Orders.CustomerID` → `Name1=Customers`, `Name2=Orders`), `0x08` = WHERE
  (`Expression`), `0x09` = a **GROUP BY** column (`Expression`; one row per group column, in order —
  their presence makes it a "totals" query, and the aggregate output columns are ordinary `0x06` rows,
  e.g. `Expression=Sum(...)`), `0x0A` = a **HAVING** predicate over those groups (`Expression`; one row, and — like the `0x08` WHERE
  row — it carries no `Flag` at all, verified), `0x0B` = an **ORDER BY** key (`Expression`=the sort column, `Name1`=`"d"`
  for **descending**, absent for ascending; one row per key, `Order` 1-based — verified), `0x0C` = **complex-type
  data** (`Flag 1` = long-text version history, `Flag 2` = MVF / attachment), `0xFF` = end. A **FROM source** (`0x05`) is either a **named table**
  (`Name1`=table, `Name2`=alias), a **derived table / subquery** (`Expression`=the verbatim inner
  subquery SQL — outer parens and `AS alias` stripped, whitespace preserved — `Name2`=alias, **no `Name1`**;
  verified), or, on a UNION query, one **UNION segment's
  own SQL** (`Expression`; `Name2` = `X7YZ_____1` or `X7YZ_____2`, no `Name1` — below).

  > **The `0x01` OPERATION row is the query KIND, and SELECT is one of its values** — its presence does *not*
  > mean the query is an action query. Access writes it on plain SELECTs as well, and omits it entirely on
  > others; both shapes are common. `Flag` values against DAO's `QueryDef.Type`:
  >
  > | `Flag` | kind | DAO `QueryDef.Type` | status |
  > |---|---|---|---|
  > | `1` | SELECT | `0` dbQSelect | observed |
  > | `2` | make-table (`SELECT … INTO`; target in `Name1`, external db path in `Name2`, its type or connect string in `Expression`) | `80` dbQMakeTable | observed |
  > | `3` | append (`INSERT`; target table in `Name1`, external db path in `Name2`, its type or connect string in `Expression`) | `64` dbQAppend | observed |
  > | `4` | UPDATE | `48` dbQUpdate | observed |
  > | `5` | DELETE | `32` dbQDelete | observed |
  > | `6` | crosstab (`TRANSFORM`) | `16` dbQCrosstab | observed |
  > | `7` | data definition (whole SQL in `Expression`, leading space) | `96` dbQDDL | observed |
  > | `8` | pass-through (connect string in `Name1`, the SQL verbatim in `Expression`; no `0x04` row, a start row with `Flag 0`, `MSysObjects.Flags` `0x70`) | `112` dbQSQLPassThrough | verified (DAO) |
  > | `9` | UNION | `128` dbQSetOperation | observed |
  >
  > On a crosstab, the `0x06` and `0x09` rows carry the extra structure in their own `Flag`: `0` = the
  > `TRANSFORM` value / an ordinary GROUP BY column, `1` = the `PIVOT` column heading, `2` = a row heading.
  > On an append query, `0x06` `Flag` `-32768` (`0x8000`) marks an `INSERT … VALUES` literal, as against
  > `Flag 0` for a column sourced from an `INSERT … SELECT`. With a column list each row names its target column in
  > `Name2`; without one (`INSERT INTO t SELECT …`) the rows are the SELECT's own, each value's output name — its
  > alias, or the column's name — in `Name1` and no `Name2`, and a `SELECT *` has no column rows and sets the option
  > row's `0x01` bit (verified vs ACE). ACE then fills the target columns by those names, not by position, refusing
  > one the target lacks ("unknown field name"). An `INSERT INTO t VALUES (…)` without a column list has neither
  > `Name1` nor `Name2` on its rows, and its values fill the table's columns in order: ACE stores one of the wrong
  > length and refuses it only when it runs ("Number of query values and destination fields are not the same.").
  > The SELECT is stored as any other: a SELECT with no FROM has no `0x05` rows, and its `GROUP BY`, `HAVING` and
  > `ORDER BY` are `0x09`, `0x0A` and `0x0B` rows after the WHERE — so a stored `TOP` keeps the order that chooses its
  > rows. A make-table's SELECT keeps them the same way (verified vs ACE).
  >
  > **A crosstab (verified vs ACE, `CREATE PROCEDURE` and DAO alike).** The operation row (`Flag 6`) comes straight
  > after the type, end and parameter rows. Then:
  >
  > | Rows | Holds |
  > |---|---|
  > | `0x06` `Order 1`, `Flag 0` | the `TRANSFORM` value, its alias (accepted, naming nothing) in `Name1` |
  > | `0x06` `Order 2…`, `Flag 2` | the SELECT's columns, aggregates such as a row total included, aliases in `Name1` |
  > | `0x09` `Order 1…`, `Flag 2` | the SELECT's GROUP BY keys |
  > | `0x09` last, `Flag 1` | the `PIVOT` field |
  > | `0x06` last, `Flag 1` | the `PIVOT` clause, its `IN (…)` heading list included (`K IN ('a', 'b')`); `Order` is the column rows' count + 1 |
  >
  > They are written in clause order — columns, joins, tables, the external-database row, WHERE, the SELECT's GROUP BY
  > rows, ORDER BY — and only then the pivot's GROUP BY row, its column row and the option row. `DISTINCT` and
  > `WITH OWNERACCESS OPTION` go on the option row as a SELECT's do; a crosstab takes no `HAVING` or `TOP`, and
  > `CREATE VIEW` refuses one ("expected token: SELECT"). `MSysObjects.Flags` carries DAO type `16`.
  >
  > **An external database (verified vs ACE).** A FROM ending in `IN externaldatabase` reads every table of that FROM
  > from another file; the query keeps it as one `0x04` row, written straight after the `0x05` rows: the quoted path in
  > `Name1` (absent when written `''`), and the type or connect string after it in `Expression` — `IN 'C:\x.accdb'` is
  > `Name1` alone, `IN 'C:\x.accdb' 'MS Access;'` and `IN 'C:\x.accdb' [MS Access;]` add `Expression=MS Access;`, and
  > `IN '' [;DATABASE=C:\x.accdb]` is `Expression=;DATABASE=C:\x.accdb` alone. A make-table's `INTO t IN …` and an
  > append's `INSERT INTO t [(…)] IN …` are kept on the operation row instead: the path in `Name2`, the type or connect
  > string in `Expression`. Either names the target's file only — the SELECT's FROM, and a subquery in its WHERE, read
  > the query's own file unless that FROM has an `IN` of its own, a `0x04` row beside the operation row's. ACE takes
  > the append's `IN` after the column list and refuses it before one. A view, a procedure, a make-table's or an
  > append's source and a crosstab's FROM all store the FROM's the same way.
  >
  > **A bare `SELECT *` has no `0x06` rows** and sets the option row's `0x01` bit instead (verified vs ACE, a view and
  > a procedure alike, with and without an external database). **A `*` among other items** (`SELECT *, x AS X`,
  > `SELECT Phone, *, CompanyName`) sets the same bit and writes a `0x06` row for each other item only, in their
  > written order — the `*` itself has no row, however many times it is written (verified vs ACE). Read back, the
  > query returns those items first and then every column of the FROM that none of them returns by a column
  > reference (aliased or not) or a `t.*`. A procedure `TABLE t` is stored exactly as `SELECT * FROM t`. ACE refuses
  > to store a `*` in a grouped or aggregate query ("Cannot group on fields selected with '*'."); LibRed refuses to
  > run one but still stores it. `DISTINCTROW` is the option row's `0x08` bit (below), so `SELECT DISTINCTROW *` is
  > `Flag 9`, and `DISTINCTROW` with explicit columns `Flag 8`, its `TOP` and `PERCENT` adding `0x10` and `0x20` as
  > they do to any SELECT (verified vs ACE).

  > **The `0x03` OPTION row's `Flag` is a bit set, and the bits are cumulative** — one row can carry several,
  > and Access may also split them across rows, so read them as a union of every `0x03` row's `Flag`:
  >
  > | bit | meaning |
  > |---|---|
  > | `0x01` | output-all-fields; set on every UNION query, and part of the record-source form below |
  > | `0x02` | `DISTINCT`; on a UNION query, `UNION` as against `UNION ALL` |
  > | `0x04` | `WITH OWNERACCESS OPTION` |
  > | `0x08` | `DISTINCTROW` |
  > | `0x10` | `TOP` (count as text in `Name1`) |
  > | `0x20` | `PERCENT` — only ever alongside `0x10`, i.e. `48` = `TOP n PERCENT` |
  >
  > So `18` = `DISTINCT TOP`, `24` = `DISTINCTROW TOP`, `50` = `DISTINCT TOP PERCENT`, `56` =
  > `DISTINCTROW TOP PERCENT`. `DISTINCT` and `DISTINCTROW` are separate bits and separate keywords —
  > `DISTINCT` dedupes output rows, `DISTINCTROW` dedupes by contributing base rows. **`Flag 9`
  > (`0x08|0x01`) is what Access writes for its auto-generated form/report record-source queries**, the
  > `~sq_f…` / `~sq_r…` / `~sq_c…` objects, which it renders as `SELECT DISTINCTROW * FROM <table>`.
  >
  > **ACE's `CREATE VIEW` takes a simple SELECT only, where `CREATE PROCEDURE` takes more** (verified): a view with an
  > `ORDER BY` (with or without a `TOP`) or an `INTO` is refused with *"Only simple SELECT queries are allowed in
  > VIEWS."*, and one with a `UNION` with *"Unions not allowed in a subquery."*, as LibRed refuses them; a procedure
  > accepts all three. **Nothing stored tells the two apart** (verified): a SELECT made by `CREATE VIEW` and the same
  > one made by `CREATE PROCEDURE` write identical MSysQueries rows and MSysObjects flags, and both are listed as
  > views.
  >
  > **A `CREATE VIEW v (A, B, …)` column list is stored as the column rows' aliases** (verified): each `0x06` row's
  > `Name1` is the list's name in turn, in place of any `AS` alias the select list gives (`CustomerID AS X` under
  > `(A, B)` stores `CustomerID` / `A`), and nothing else records the list. A `*` under a list is written out as
  > one `0x06` row per column it stands for, each `Expression` qualified by its table (`Shippers.ShipperID` / `A`,
  > `Shippers.CompanyName` / `B`, …), with no output-all-fields option row. A list of the wrong length is refused
  > with *"The number of aliases specified shall be the same as the number of output columns."*, a `*` counting as
  > its columns, and a view whose sources cannot be found — in its FROM, a join, a subquery, or through a view it
  > reads — is refused with ACE's missing-input message before anything is stored.
  >
  > **A UNION query is two segments, however many SELECTs it combines** (verified, through `CREATE PROCEDURE` and
  > DAO alike). It is split at its **last** set operator: the first `0x05` row holds the text before that operator,
  > verbatim and with the whitespace before it, and the second the term after it, so `A UNION B UNION ALL C` is
  > stored as `A UNION B ` and `C`, and `A UNION (B UNION ALL C)` as `A ` and `(B UNION ALL C)`. A `;` ending an
  > operand before its operator, which ACE takes, stays in that text (`A; UNION ALL B` is `A; ` and `B`); one ending
  > the whole query is dropped (verified). A segment is any
  > query ACE takes there — a parenthesised one, `TABLE t` (every column of `t`), a `TOP`, a `GROUP BY`, a join, a
  > `WITH OWNERACCESS OPTION` ending an earlier SELECT, a declared parameter's name. The rest of the query is
  > stored as a SELECT's is: the `0x01` row (`Flag 9`), one `0x03` row (`Flag 3` for `UNION`, `1` for
  > `UNION ALL`, `0x04` added for a `WITH OWNERACCESS OPTION` ending the last SELECT or the query), the `ORDER BY`
  > as `0x0B` rows and the parameters as `0x02` rows; there are no `0x06`, `0x07` or `0x08` rows. ACE refuses
  > `INTERSECT` and `EXCEPT` (*"Syntax error in FROM clause."*), and an `ORDER BY` on anything but the first
  > SELECT's output.
  >
  > **What ACE's own `CREATE VIEW` / `CREATE PROCEDURE` writes is one `0x03` row, `Order 1`, holding every bit the
  > query has**, the `TOP` count in its `Name1`: `DISTINCT TOP 2` is `Flag 18`, and `DISTINCT TOP 25 PERCENT` `50`.
  > A query with none of them has no `0x03` row. A make-table or append query's own SELECT keeps its
  > `DISTINCT` and `TOP` on the same row. LibRed writes the same single row, and reads it back into the statement.
  >
  > **`WITH OWNERACCESS OPTION` (`0x04`) is stored by a view and by every kind of action query**, on that same row:
  > with it, ACE writes exactly the rows it writes without, but for the bit — `DISTINCT` with it is `6`, `TOP` `20`,
  > `DISTINCT TOP` `22`, `DISTINCT TOP … PERCENT` `54`, and an update, delete or append query, which has no other
  > option, gets a `0x03` row of its own, `Flag 4`, `Order 1`. LibRed writes it so, reads it back to the clause at the end of the rebuilt
  > statement, and acts on nothing it says.

  > **A query with no `0x05` rows at all has no FROM clause.** `SELECT 1 AS n` is a query Access stores (as
  > a view or a procedure) and stores exactly as any other, minus the table rows: the type row, one `0x06`
  > column row (`Name1` = the alias, `Expression` = the value) and the end row, with the ordinary view flags
  > `0x10000000`. ACE will **open** such a query and return its row, but refuses to use it as a *source* —
  > `SELECT n FROM [Q]` fails with "Query input must contain at least one table or query" — on its own files
  > as much as on LibRed's. LibRed stores the same rows and is the more permissive of the two: its engine
  > resolves one as a derived table like any other view.
  >
  > **A query with no `0x06` rows at all is `SELECT *`.** The absence of output columns is the encoding, not a
  > sign of an unreadable query — every auto-generated record-source query takes this shape. **Nested / parenthesised joins are stored
  flat** — one `0x05` per base table and one `0x07` per join condition, no grouping — so Access re-derives
  the join tree from the conditions (verified). `Order` is a 4-byte **big-endian**
  per-attribute counter (stored in the Binary `Order` column). MSysQueries' only index is the composite PK
  `(ObjectId Int32, Attribute Byte, Order Binary)`; its Binary key encodes as `0x7F` + the raw bytes +
  `00 00 00 00` + a length byte.

  > **The rows' physical order carries no meaning.** A query is its rows grouped by `Attribute`, each group in
  > `Order` sequence — the primary key's order — so the order the rows sit in on the page is not part of it. ACE
  > reads a query whichever order its rows were written in, a derived table's `0x05` row after the column rows
  > that use its alias included (verified), and LibRed reads it by `Attribute` and `Order` alone. What a
  > derived-table view does need is a subquery `Expression` past 64 bytes on an LVAL page rather than inline
  > (below).
  >
  > **Write order.** ACE writes the type, end and parameter (`0x02`) rows, then the rest in the **statement's
  > clause order**, a FROM's joins before its tables (verified), and LibRed writes the same:
  >
  > | Statement | Order after type, end and parameters |
  > |---|---|
  > | `SELECT` (view or procedure) | columns, joins, tables, where, group-by, having, order-by, then the option row (`0x03`, DISTINCT/TOP) |
  > | `INSERT INTO t (…) VALUES (…)` | operation (`0x01`), values |
  > | `INSERT INTO t (…) SELECT … FROM` | operation, columns, joins, tables, where |
  > | `SELECT … INTO t FROM` | columns, then the operation naming `t`, joins, tables, where |
  > | `UPDATE t SET …`, `DELETE FROM t` | operation, table, assignments, where |
  > | `… UNION …` | first segment, operation, second segment, order-by, then the option row |
  > | `TRANSFORM … PIVOT` | operation, columns, joins, tables, external database, where, group-by, order-by, the pivot's group-by and column rows, then the option row |
  >
  > A FROM's external-database row (`0x04`) follows its tables in every kind.
  >
  > **`LvExtra` after a sized parameter.** Once a parameter row carrying facets in `LvExtra` (a `TEXT(20)`'s
  > length) is written, **every later row of the query carries `LvExtra` too**, `0` where it has nothing of its
  > own — a later parameter without facets, the columns, tables and predicates, an action query's rows alike.
  > `(who TEXT(20), lim LONG)` marks `lim`'s row; `(lim LONG, who TEXT(20))` leaves it null. In
  > `CREATE PROCEDURE p (who TEXT(20)) AS UPDATE Customer SET Name = who WHERE Id = 999` ACE writes an
  > **uninitialised** value, not `0`, in the WHERE row's `LvExtra` (verified): the same in every run within one ACE
  > process and different in the next (`0xDD`, `0x90`, `0xAD`). LibRed writes `0`.
  >
  > **Dropping a query** deletes its rows in key order — `(Attribute, Order)` — whatever order they were written
  > in (verified).
  >
  > **A query's `MSysObjects.Lv` is a value ACE keeps for running it, and nothing reads it but ACE** (verified).
  > ACE writes it whenever it runs the query over a connection that can write, and writes it afresh on every such
  > run; a read-only connection writes none. `CREATE PROCEDURE` writes one at once for an `INSERT … VALUES`, a UNION
  > and a FROM-less SELECT; every other body, `CREATE VIEW` and DAO's `CreateQueryDef` write none until the query
  > runs. Compacting the file drops it, so a compacted file's queries carry none.
  >
  > **It is a packed memory image of the query as ACE compiled it** (layout verified, 64-bit ACE 16), 1–7 KB on
  > LVAL pages:
  >
  > | Offset | Size | Meaning |
  > | --- | --- | --- |
  > | `0x00` | 12 | `FF FF FF FF B8 8A 7D 5F 06 01 00 5C` in every value seen |
  > | `0x0C` | 52 | zero |
  > | `0x40` | 4 | header length, `0x60` |
  > | `0x44` | 4 | length from `0x60` to the end |
  > | `0x48` | 4 | length of the unpacked image |
  > | `0x50` | 8 | the address the image sat at in ACE's memory |
  > | `0x58` | 4 | length of the whole value |
  > | `0x5C` | 4 | zero |
  > | `0x60` | 4 | length of the unpacked image again |
  > | `0x64` | … | the image, packed: a byte `n` below `0x80` is followed by `n` bytes copied as they are, a byte with the top bit set stands for `n & 0x7F` zero bytes, and `00` ends it |
  >
  > The image holds 64-bit pointers into itself — absolute, at the address in `0x50` — and into the rest of ACE's
  > memory, and UTF-16 strings: the query's name, each table it reads, each output column table-qualified
  > (`T.A`) and its output name, the columns its predicate reads, and the index it is answered through (the
  > primary key's name for `WHERE K = 2` or `COUNT(*)`, none for a scan or an `ORDER BY` over an unindexed
  > column). It records the table's row count at the time it was compiled, and the `MSysObjects.DateUpdate` of the
  > query and of each table it reads, to the second, as OLE dates — a table's last `ALTER`, not its creation. Its
  > structures, cut at the offsets its pointers name, keep one order in every image seen:
  >
  > 1. a 472-byte structure at `0x00`, holding pointers to the structures after it — the 512-byte one and the
  >    slot table among them;
  > 2. four arrays from `0x1D8`, 8 bytes per output column each (the third holds `0x409`, which matches the
  >    database's sort order — inferred, not verified), then the names, NUL-terminated UTF-16 and
  >    8-aligned: each output column table-qualified, the column, the table;
  > 3. a 288-byte structure carrying an OLE date;
  > 4. a structure naming the table, 32 bytes plus 32 per output column (64, 96, 128 for one, two, three);
  > 5. a second 288-byte structure, with the same date and the query's own name;
  > 6. 88 bytes per output column, then the table's name again;
  > 7. a 264-byte, a 16-byte and a 128-byte structure;
  > 8. a 512-byte structure, `0xFF` but for its first words;
  > 9. a further 88-byte structure per output column;
  > 10. a 1896–1904-byte table that ends every image: pointers back to the structures above, then the same empty
  >     entry repeated.
  >
  > This is the layout for a query over one table; a join's is **not known**.
  >
  > The rest is per feature: three 48-byte structures and a 192-byte one more for `WHERE A > 1`; a 192-byte
  > structure naming the key and a 440-byte one for a seek on it; a 632-byte one for an `ORDER BY` or a
  > `COUNT(*)`; and a pair of 272-byte ones for the `COUNT(*)`. Some images also hold an address inside ACE's own
  > code (`00007FF8…`). What the fields inside each structure encode is **not known**. Rewritten on every run, it is not the same twice: the image sits
  > at a new address, so every pointer changes, and once those are taken as offsets from `0x50` a rerun on the
  > same data still differs in a counter and in the pointers outside the image, so even its packed length
  > changes.
  >
  > **ACE does not rely on it.** DDL leaves it as it is, ACE's own as much as LibRed's, and the next run returns
  > what the changed schema gives: a column added to a table appears in `SELECT *`, a dropped one fails as a
  > parameter, a table given a new index returns what it did — the same whether ACE or LibRed made the change.
  > LibRed writes none, reads none, and leaves one it finds alone; where ACE writes one, the two files cannot be
  > byte-identical.
  >
  > **Long `Expression` lives on an LVAL page.** `Expression` is a Memo, so a subquery longer than the
  > 64-byte inline limit is written to an LVAL page (§8) — required for Access to *run* the view (an
  > inlined long value opens but won't execute). Verified against Access.
  >
  > **CREATE PROCEDURE** is stored identically to a view (Type-5 `MSysObjects` row + `MSysQueries` rows) —
  > a stored query is a stored query — with one `0x02` parameter row per declared parameter. The Access
  > syntax accepts the parameter list either bare or **parenthesised**, and a parameter may be written
  > `@name`; Access stores the **bare** name (the `@` is stripped — `@Beginning_Date` → `Name1=Beginning_Date`)
  > while the body keeps the `@` reference verbatim. A name declared **in brackets** is stored as written,
  > brackets included (`[@firstName]` → `Name1=[@firstName]`, `[first name]` → `Name1=[first name]`), and
  > DAO's `Parameter.Name` reports it that way. ACE renders the PARAMETERS clause keeping a bracketed `Name1`
  > as it stands and bracketing a bare one that needs it (a stored `first name` renders `[first name]`).
  > The two forms are `CREATE PROCEDURE name (p1 datatype, p2 datatype) AS select` and
  > `CREATE PROCEDURE name p1 datatype AS select`.
  >
  > **Write:** LibRed stores `Name1` as ACE does — a bracketed name with its brackets, a bare `@` dropped —
  > byte-identical for `[@x]`, `[x]`, `x`, `[x y]` and `@x`. Verified: a LibRed-written parameterized query
  > runs in Access and honours supplied parameter values. **Read-back:** LibRed reconstructs a parameterized
  > query with a leading `PARAMETERS name Type, …;` clause (the `0x02` rows), keeping a bracketed `Name1` as it
  > stands and bracketing a bare one; the name a value binds by is the one inside the brackets. Body references
  > to a declared name are lowered into engine parameters, so LibRed's own engine executes the stored procedure
  > when values are supplied.
  >
  > **A parameter's type needs no format raise.** A `BIGINT` or `DATETIME2` parameter on an ACE 12 file is stored
  > with its type (Int64 `0x13`, Date/Time Extended `0x14`) and the version byte stays `0x02` — for a SELECT and an
  > action query alike (verified vs ACE). It declares no storage, so nothing about the file has to change.
  >
  > **A form control is declared as a bang chain and stored as written.** `PARAMETERS [Forms]![frmMenu]![txtCity]
  > Text ( 20 )`, saved through DAO, stores `Name1=[Forms]![frmMenu]![txtCity]` — each part in its own brackets,
  > so a `Name1` that starts with `[` need not be one bracketed name. LibRed writes the same `Name1`, and the
  > query runs in ACE with the value supplied. The name binds by its parts, undelimited and joined by `!`
  > (`Forms!frmMenu!txtCity`): ACE takes `Forms!f!c`, `[Forms]![f]![c]` and `Forms!F!C` as one parameter, and
  > a `.` between parts counts as a `!` — with `Forms!x` declared, `Forms.x` takes its value, and with
  > `Forms!f!c` declared, so do `Forms!f.c` and `Forms.f!c`.
  >
  > **A declared name wins over a column of the same name — and a `@` prefix does not distinguish them.**
  > Verified against ACE: *every* unqualified occurrence of a declared parameter name is the
  > parameter, whether written bare or as `@name`, even where the query's own table has a column by that name.
  > Only a table-qualified reference is read as the column. A query declared
  > `CustomerID Text(5)` with body `WHERE CustomerID = @CustomerID` is therefore a tautology in ACE and returns
  > every row for any supplied value, while a body written `Orders.CustomerID = [CustomerID]` matches only the
  > equal ones. LibRed reproduces all four combinations exactly, so the "obvious" fix of resolving the left-hand
  > name to the column would be a divergence, not a repair.
  >
  > **Complex-column system tables (ACE 12+ only).** Access 2007 introduced multi-value and attachment
  > columns, and with them `MSysComplexColumns` (the registry) plus nine `MSysComplexType_*` flat storage
  > tables. **Jet 4 has none of them.** As the engine creates them (verified, ACE 12):
  >
  > | table | columns (id) | indexes | `MSysObjects.Flags` |
  > | --- | --- | --- | --- |
  > | `MSysComplexColumns` | `ColumnName` Text(510) (0), `ComplexID` Long **AutoNumber** (4), `ComplexTypeObjectID` Long (1), `ConceptualTableID` Long (3), `FlatTableID` Long (2) | `IdxID`(ComplexID, unique+PK), `IdxConceptualTableID`, `IdxFlatTableID` — all required + ignore-nulls | `0x80000000` |
  > | `MSysComplexType_{UnsignedByte,Short,Long,IEEESingle,IEEEDouble,GUID,Decimal,Text}` | a single `Value` of the matching type (0) | none | `0x80030000` |
  > | `MSysComplexType_Attachment` | `FileData` OLE (3), `FileFlags` Long (5), `FileName` Text(510) (1), `FileTimeStamp` DateTime (4), `FileType` Text(510) (2), `FileURL` Memo (0) | none | `0x80030000` |
  >
  > Column **ids are creation order, not descriptor order** — descriptors are stored alphabetically, so the
  > two differ (e.g. `ComplexID` is the 2nd descriptor but id 4). All are `ParentId` = the Tables container,
  > `Type` = 1, owner = the Engine SID.
  >
  > **`MSysComplexColumns` is load-bearing for object creation even when unused.** ACE consults it whenever
  > it creates a new catalog object, and only then (verified):
  >
  > | operation | without `MSysComplexColumns` |
  > | --- | --- |
  > | `SELECT` / `INSERT` / `UPDATE` / `DELETE` | OK |
  > | `CREATE INDEX`, `ALTER TABLE ADD COLUMN`, `DROP TABLE` | OK |
  > | `CREATE TABLE` | *"Cannot find table or constraint."* |
  > | `CREATE VIEW` | *"…could not find the object 'MSysComplexColumns'."* |
  >
  > So it is exactly the two statements that add an `MSysObjects` row that need it — not the DDL surface as a
  > whole, and not a fixed system-table bind (the `CREATE VIEW` error names the table outright). It is
  > **read-only** from ACE's side: `CREATE TABLE` and `CREATE INDEX` leave it at **0 rows**. The dependency is
  > on this table specifically — without `MSysComplexType_Text` the statements still succeed, and without
  > `MSysQueries` they fail with a different error. LibRed creates all ten in `JetDatabase.Create` for version ≥ `0x02`, which is what lets ACE run DDL in a
  > LibRed-created database.
  >
  > **What DDL does to a complex column's three links (verified).** A complex column hangs off its descriptor's
  > `0x0B` (the `MSysComplexColumns.ComplexID`, [page-02b §3.4](page-02b-columns.md)), its catalog row's
  > `ConceptualTableID` (the owning table's TDEF page), and an `f_<GUID>_<column>` flat table holding the
  > values. The three statements that can break them do **not** behave alike:
  >
  > | statement | |
  > | --- | --- |
  > | `DROP TABLE` | takes the complex columns' `MSysComplexColumns` rows **and** their flat tables with it |
  > | `ALTER TABLE … DROP COLUMN <complex>` | accepted; removes the column and its own `<column>_<GUID>` index, and **leaves the catalog row and the flat table orphaned** |
  > | `ALTER TABLE … ALTER COLUMN <other column>` | accepted, with every complex column of the table intact |
  >
  > The middle row is the trap for a writer: the column goes, its index goes, and the two structures that hold
  > its values stay behind with nothing pointing at them. The third is the trap for one that performs an
  > `ALTER COLUMN` by rebuilding the table rather than editing it in place, because a rebuilt table keeps none
  > of this by itself. Five things tie a complex column to its values and all five have to arrive intact: the
  > descriptor's `0x0B`, the catalog row's `ConceptualTableID`, the flat table, the **in-row complex ids** that
  > name each record's values, and the table's **`0x1C`** counter — which a new table starts at zero, so the
  > next row would take an id that already names another record's values.

  > **Action-query procedure bodies** (a CREATE PROCEDURE body that is not a SELECT) are stored with a
  > different MSysObjects `Flags` and an `Attribute=0x01` row (verified vs ACE). **Every kind keeps its
  > sources, predicate and declared parameters exactly where a SELECT keeps them** — one `0x05` row per table,
  > one `0x07` per join condition, `0x08` for the WHERE, `0x02` per declared parameter — and they differ only
  > in the action row and in what the `0x06` column rows mean:
  > - **Data-definition** (CREATE TABLE / DROP TABLE): MSysObjects `Flags=0x10000060`; one `0x01` row with
  >   `Flag 7` and `Expression` = the **whole DDL statement** verbatim (ACE prepends a single space). No other
  >   rows: the statement is not decomposed at all.
  > - **Append** (INSERT): MSysObjects `Flags=0x10000040`; a `0x01` row with `Flag 3` and `Name1` = the
  >   target table, then one `0x06` column row per appended column — `Name2` = target column, `Expression`
  >   = the value; `Flag 0x8000` marks an INSERT … **VALUES** append (an INSERT … **SELECT** instead uses
  >   `Flag 0` on the `0x06` rows plus the usual `0x05` table / `0x08` where rows).
  > - **Update**: the `0x01` action row has `Flag 4` and nothing else on it — the target is the FROM source.
  >   One `0x06` row per SET assignment: **`Name2` = the assigned column**, `Expression` = the new value.
  >   Over a join, `Name2` is **table-qualified** (`Orders.ShipCountry`) and the join is an ordinary `0x07`
  >   row, so an UPDATE over a join stores exactly what the same join in a SELECT stores. ACE writes `Name2`
  >   unquoted however the target was written — `SET [My T].[My Col]` and `` SET `My T`.`My Col` `` are both
  >   `My T.My Col`, an alias's `od.Discount` — and qualified only when the statement qualified it (verified). A
  >   file from an older engine can hold a quoted part (`T.[My Col]`), which reads the same.
  > - **Delete**: the `0x01` action row has `Flag 5`. A `DELETE <table>.* FROM …` keeps that target as a
  >   single `0x06` row whose `Expression` is the verbatim `<table>.*` and which has no `Name2`; a
  >   `DELETE FROM …` (no named target) stores **no** `0x06` row at all, and ACE renders it back as
  >   `DELETE * FROM …`. The Access designer also lists columns as the target (`DELETE t.c FROM t`, `DELETE c FROM
  >   t`, several, or beside `t.*`): each is a `0x06` row of its own, as written, in order. A column names no table —
  >   ACE deletes whole rows of the one table, and over a join refuses a target of columns only ("Specify the table
  >   containing the records you want to delete.") as it refuses no target (verified).
  > - **Make-table** (`SELECT … INTO`): `Flag 2`, with the target table in `Name1` and, when the target is in
  >   another database file, its path in `Name2`. Everything else is stored as the SELECT it is.
  >
  > **The MSysObjects `Flags` low byte is DAO's own `QueryDef.Type`** — not the `0x01` row's `Flag`, which
  > numbers the kinds differently. The low byte is `0x10000000` plus crosstab `0x10`, delete
  > `0x20`, update `0x30`, append `0x40`, make-table `0x50`, data-definition `0x60`, UNION `0x80` — exactly the
  > DAO values in the table above (16/32/48/64/80/96/128).
  >
  > **A declared parameter's facets live in the `0x02` row's `LvExtra`**, and Access renders the PARAMETERS
  > clause from them — a row without them reads back as `Text(255)` (verified vs ACE):
  >
  > | declared | `Flag` | `LvExtra` |
  > |---|---|---|
  > | `Text(50)` | 10 | `50` — the length |
  > | `Decimal(18,4)` / `Numeric(18,4)` | 16 | `262162` = `(scale << 16) \| precision` |
  > | `Numeric(10,2)` | 16 | `131082` = `(2 << 16) \| 10` |
  > | `Binary(10)` | 9 | *nothing* — a sized binary records no facet |
  > | `Long`, and every type with no declared size | its code | *nothing* |
  >
  > On every *other* row `LvExtra` holds nothing: for one statement ACE left it null with no parameter
  > declared and wrote `0` and `226` on those same rows once one was, and a designer-authored query
  > carries `936840680` throughout. Don't model it outside a parameter row.
  >
  > **The `0x02` `Flag` is the Jet on-disk type code**, the same code a column of that type carries — not
  > DAO's type constants, which agree with it only up to `15` (GUID) and then diverge. The codes are:
  > `Bit 1`, `Byte 2`, `Short 3`, `Long 4`, `Currency 5`, `Single 6`, `Double 7`,
  > `DateTime 8`, `Binary 9`, `Text 10`, `LongBinary 11`, `Memo 12`, `GUID 15`, `Decimal 16`, **`BigInt 19`**,
  > **`DateTime2 20`**, and `0` for Access's untyped `Value` parameter. The last two are worth noting twice
  > over: DAO numbers `dbBigInt` 16, which is Decimal's code here, and ACE accepts a `BigInt` or `DateTime2`
  > **parameter** on an ACE 12 file, where a *column* of either type is refused — a parameter declares no
  > storage, so nothing forces the format's hand.
  >
  > (A plain view/SELECT query uses `Flags=0x10000000` and no `0x01` row.) LibRed **writes** every kind it
  > reads: CREATE TABLE verbatim, INSERT from VALUES or from a SELECT, UPDATE (joins included), DELETE (with
  > or without a target), make-table, UNION and crosstab, each with its declared parameters and their facets — row
  > for row what ACE writes for the same statement, including the object flags, and ACE runs the result. **Read-back:** LibRed reconstructs and runs
  > every kind whose statement its engine can execute — DDL (verbatim), INSERT from VALUES or from a SELECT,
  > UPDATE (joins included), DELETE, make-table, UNION and crosstab, the last two returning rows — rebuilt with a
  > leading `PARAMETERS` clause when the query declares parameters, so `EXECUTE name arg, …` binds them. A UNION
  > is its two segments joined by the operator its option row records, then its `ORDER BY`. Pass-through reads
  > back its connection string and its SQL, kept apart from executable SQL since the server's dialect is not Jet's,
  > with an "unsupported" reason naming the kind, and throws when executed.

- **MSysRelationships** defines foreign keys (one row per relationship column): `szRelationship`
  (name), `szObject` (child/referencing table), `szColumn` (child column), `szReferencedObject`
  (parent table), `szReferencedColumn`, `icolumn` (0-based column order within the key),
  `ccolumn` (total column count of the key, repeated on every row), `grbit` (flags: `0x01` one-to-one,
  `0x02` don't-enforce, `0x100` cascade-update, `0x1000` cascade-delete, `0x2000` delete-set-null,
  `0x1000000` join type "all records from the parent" (`szReferencedObject`), `0x2000000` join type "all
  records from the child" (`szObject`); an inner join sets neither). Verified: an enforced, no-cascade
  single-column FK stores `ccolumn = 1`, `icolumn = 0`, `grbit = 0`; a relationship cascading both update
  and delete stores `grbit = 0x1100`; Access's relationship dialog writes each bit above as its option says.

  > **A relationship row with a null column** (measured, by clearing one column's null-bitmap bit in one row). The
  > database opens, every table reads and DDL runs. The foreign-key list leaves out the relationship whose row has
  > a null `szObject` or `szReferencedObject`, and lists it all the same with a null `szRelationship`, `szColumn`,
  > `icolumn` or `grbit`. LibRed reads the relationships the same way. A column of another type than its own — a
  > damaged type byte — fails the foreign-key list instead, *"Cannot perform this operation"*, and LibRed refuses
  > the relationships as `InvalidDataException` ([page-02b §3.4](page-02b-columns.md)).

  > **`grbit` records the relationship; ACE does not act on its cascade bits.** The update and delete actions
  > ACE applies are the ones in the relationship's index-info blocks (§3.6, `0x15`/`0x16`): with the two made
  > to disagree, a parent delete that `grbit` calls cascading but the blocks do not is refused, and one the
  > blocks call cascading but `grbit` does not cascades (verified vs ACE).
  >
  > **`0x01` is set by whoever creates the relationship; ACE never derives it.** A SQL `FOREIGN KEY` stores
  > `0x00` even from one primary key to another, and DAO's `CreateRelation` stores exactly the attributes it
  > is given, `0x01` included on a child column that is not unique. Access's dialog sets it when both sides
  > are unique. On an **enforced** relationship the child's backing index is created **unique** with it, and
  > non-unique without it even when the child column is the table's primary key. What ACE then enforces is
  > that index's unique flag (page-02d §3.5, `0x2E`), not this bit: made to disagree, ACE follows the flag
  > (verified vs ACE). The bit is what Access and DAO report as the relationship's type. A one-to-one differs
  > from the same one-to-many in those two places only — `0x01` on every row of the key, and `0x81` for `0x80` on
  > the child index — and DAO's one-to-many is byte-identical to SQL's `FOREIGN KEY` (verified). DAO refuses a
  > one-to-one over child rows that already share a key (*"…would create duplicate values in the index, primary
  > key, or relationship…"*); rows whose key is null do not collide. The refusal comes after the relationship's
  > `MSysObjects` object and its `MSysACEs` rows are written, so their rollback leaves those two tables'
  > counting behind (page-02a §3.1) and nothing else (verified, whole-file diff).

  > **Writing a relationship.** An **enforced** relationship is `MSysRelationships` rows, an `MSysObjects`
  > row of its own (`Type` = 8, under the relationship container, with the `MSysACEs` rows that container
  > grants, §11) **and** an index of its own on the child table's FK column(s), non-unique unless the
  > relationship is one-to-one (`0x01`) — enforcement requires the child FK to be indexed and the parent key to be
  > uniquely indexed (the parent PK). LibRed writes all of it, including the byte-faithful relationship
  > logical-index linkage in *both* tables' TDEFs (§3.6: outgoing block on the child, incoming block on the
  > parent, cross-referenced by `index_num`) at `CREATE TABLE` time.
  > Verified: a LibRed-created relationship is byte-identical to an ACE-created one (bar index *names*), and
  > Access opens the file without repair and lists the foreign key.
  >
  > **An UNENFORCED relationship (`grbit & 0x02`) is the catalog rows alone** (verified) — no backing index
  > on the child, no outgoing or incoming block in either TDEF, and the referenced parent column need carry
  > no index at all. That is what the "Enforce Referential Integrity" checkbox is on disk: without a unique
  > index on the parent the engine cannot enforce, so it records the relationship as a declaration and stops
  > there. Such a relationship is still fully readable, since the column names are text in
  > `MSysRelationships` — but a reader that resolves relationships through the TDEFs will miss it.
  >
  > **`ALTER TABLE … ADD CONSTRAINT … FOREIGN KEY`** writes the *same* linkage, but **surgically** onto the
  > two existing (empty) TDEFs: it inserts the child's backing index + outgoing block into the child TDEF
  > (the shared index-insert path, name-sorted) and appends the incoming block to the parent TDEF, then the
  > `MSysRelationships` rows — no format difference from the inline case (and the child index is
  > back-filled if the table already has rows). Verified: Access reads and **enforces** a LibRed-`ALTER`-added
  > FK (RI rejects an orphan child row). A **self-reference** (child = parent, e.g. Employees.ReportsTo →
  > EmployeeID) hosts both ends in the one TDEF: the outgoing block links to an incoming block numbered one
  > past it (`Fk_number = outgoing index_num + 1`), and the incoming block's `index_num2` = the table's own
  > referenced-key (PK) data block — verified read+enforced vs ACE. `FOREIGN KEY NO INDEX` via `ALTER` is
  > not written yet.
  >
  > **`DROP INDEX` vs a relationship (ACE-verified).** ACE refuses to drop an index only if it *is* a
  > relationship's enforcement index, keyed on the **specific index**, not its columns: on the child, the
  > FK's own backing index (named after the relationship); on the parent, the referenced unique/primary key.
  > A *redundant* index over the same column(s) — e.g. an explicit `IX_child_col` alongside the FK's index,
  > which EF creates then drops once the FK provides its own — **is** droppable while the relationship
  > stands (`"used in a relationship"` fires only for the enforcement index). LibRed matches this: the
  > `DropIndex` guard protects the child index whose name equals a relationship name and the parent's
  > unique/PK referenced key, and scaffolding hides the child FK index (so a database cleaner drops the
  > relationship via the table, not by dropping that index).
  >
  > **Renaming a table or column (ACE-verified).** Because this table stores its tables and columns **by
  > name**, a rename has to repoint them — and ACE does (verified):
  > renaming a table rewrites `szObject` / `szReferencedObject`, renaming a column rewrites `szColumn` / `szReferencedColumn`, and in both cases the
  > relationship keeps its own `szRelationship` name and its enforcement — the rename is **not** refused for a
  > table in an enforced relationship. Nothing else moves: indexes (including the PK) keep their own names and
  > need no fixup because they reference the table and its columns **by id**, and a renamed column keeps its
  > `DEFAULT` (ACE rewrites the name-keyed entry in the table's `LvProp` blob). Stored queries are **not**
  > rewritten — a view naming the old object is left dangling and fails with *"cannot find the input table or
  > query"* (Name AutoCorrect is an Access *application* feature, so it never runs for an engine-level rename).
  > LibRed reproduces exactly this, deliberately including the dangling query.
  >
  > **Name collisions.** A rename follows the container rule of §11 *Object kinds*: ACE rejects renaming a
  > table onto the name of an existing table *or* an existing query (both verified), the two sharing the
  > `Tables` container. The check has to come before the rename, since the unique `(ParentId, Name)` index
  > would only object once the row is being rewritten — **excluding the object being
  > renamed**, which cannot collide with itself: ACE allows renaming a table to its own name, and allows a
  > case-only change (both verified). The self-rename case is not hypothetical — EF models "move a table to
  > another schema" as a rename, and on a schema-less engine that degrades to `RENAME TO` the *same* name.
  >
  > **Renaming an index (verified, through DAO's `Index.Name` — ACE has no SQL for it).** Only the table's
  > definition changes; this table names no index. A primary key renames even while a relationship references
  > it, the parent's incoming block untouched. Two renames are refused, leaving the file as it was: the index a
  > relationship created on its child table (named after the relationship) — *"Cannot delete this index or table.
  > It is either the current index or is used in a relationship."* — and a name another index of the table has —
  > *"Index already exists."* A case-only change is the same index, and renames. The definition rewrite is in
  > [page-02a](page-02a-tdef.md) §3.2.

- **MSysNameMap** is Access's **Name AutoCorrect** map: for each object Access tracks, the names it and the
  objects it depends on had when the map was last written. Five columns, no indexes: `GUID` (GUID), `Id`
  (Long), `Name` (Text), `NameMap` (OLE), `Type` (Long). One row per object:
  - **`Type`** is the object's `MSysObjects.Type` read as an unsigned 16-bit value — `1` table, `5` query,
    `32768` form, `32772` report.
  - **`Name`** is the object's name as it was when the row was written, stored **with a trailing NUL**.
  - **`GUID`** is the object's own `GUID` property (the 16-byte Binary property in its `LvProp`), though Access
    can leave a row's stale.
  - **`Id`** is **not** the `MSysObjects` Id: it is distinct within a file, not contiguous, and not decoded.
  - **`NameMap`** is a long-value column with an owned-pages map and no free-pages map, so each map over 64
    bytes has an LVAL page to itself ([long-values.md](long-values.md) §3.3.2).

  **`NameMap` blob.** `[int32 version = 5][int32 fixedLen = 48]`, then records back to back, each
  `[int32 length, excluding itself][48 fixed bytes][UTF-16 name, NUL-terminated]`; a map with no records is
  the 8-byte header alone. Every blob parses to its exact end under this rule. The fixed part:

  | Offset | Size | Object record | Field record |
  |---|---|---|---|
  | `+0` | 4 | `0` | `0` |
  | `+4` | 16 | the object's GUID | the field's GUID |
  | `+20` | 4 | a record kind, not decoded (`0`, `1` or `2`) | a record kind, not decoded (`7` on almost every field; `4`, `6`, `13` seen) |
  | `+24` | 16 | an OLE Automation date (`double`, zero in a few), then 8 zero bytes | a GUID — in most records the preceding object record's; not decoded |
  | `+40` | 4 | the object's `MSysObjects.Type` (`1` table, `5` query, `6` linked table, …) | the field's data type code (`4` Long, `10` Text, `12` Memo, …) |
  | `+44` | 4 | **uninitialised** — whatever was in memory; a reader must not interpret it | the same |

  A **table's** blob begins with the table's own object record; where Access has refreshed it since the
  table last changed, a field record per column follows, and nothing else. A **query's** blob never begins
  with the query itself but with an object it reads; forms and reports mostly the same.

  **The engine never maintains any of it (verified).** Through ACE, `CREATE TABLE`, `DROP TABLE`,
  `ADD COLUMN` and `DROP COLUMN`, and a table or field rename through DAO, leave `MSysNameMap` untouched — a
  dropped table's row stays, and a renamed one keeps its old `Name` — and leave the table's `GUID` and
  `NameMap` properties as they were; a table created through SQL or DAO gets neither property. The two
  per-column pieces ACE does keep in step are the column's own property block: `DROP COLUMN` removes it, a
  field rename renames its owner. Updating the map is the Access application's work, done when it
  next runs Name AutoCorrect; a writer below Access leaves it alone, as LibRed does.

  > **The `NameMap` property holds the same records in a second layout.** Tables, linked tables, forms and
  > reports carry a property named `NameMap` in their `LvProp` (OLE, `0x0B`, entry flag `0x00`). After the
  > signature `0A CC 0E 55`, records follow back to back, each the first 40 bytes of an `MSysNameMap` fixed
  > part — `[int32 0][GUID][int32 kind][16-byte slot]` — followed at once by the NUL-terminated UTF-16 name:
  > no length prefix, no type field, no uninitialised field. The list ends with a record of **kind `12`**
  > (`0x0C`) whose GUID is null, whose slot holds an int32 of `2` to `5` then zeros (`5` on every form,
  > report and linked table), and whose name is empty; the blob ends with it. Every blob
  > parses to its exact end this way; an MDB file can instead have no kind-12 record, ending after
  > its last name with two zero bytes. Records with a **null GUID** occur inside the list too, so the end is
  > the kind, never the GUID.
  >
  > Where an object has both, the property and its `MSysNameMap` blob usually list identical records; where
  > they differ, it is in an object record's date or in a name — the two were written at different times. A
  > table's property usually begins with the table itself (its `GUID` property), occasionally with another
  > object. LibRed keeps the property byte for byte like any other; nothing in the engine reads it.


---

## Complex columns (attachment / multi-value) — `MSysComplexColumns`, `MSysComplexType_*`, `f_<GUID>_*`

The Access **Complex** column (on-disk type `0x12`, len 4 — see [data-types](data-types.md)) implements
attachment and multi-value columns. Its in-row value is a 4-byte **complex id**; the actual data lives in a
per-column backing table, wired up through hidden system tables. LibRed reads every piece as an ordinary table: a
row holds the column's complex id as an Int32, and `JetDatabase.ReadComplexValues(table, column, id)` resolves an
id to its values in the backing table.

Four layers — the user table, then three kinds of ordinary hidden/system table:

1. **The user table** holds the `Complex` column; each row's value is the 4-byte complex id.
2. **`MSysComplexColumns`** maps each complex column to its backing table:
   `(ColumnName, ComplexID, ComplexTypeObjectID, ConceptualTableID, FlatTableID)`. E.g.
   `Attachments | 3 | 39 | 79 | 150` = the `Attachments` column of table `79`, element type **39**
   (`MSysComplexType_Attachment`), backed by flat table **150** = `f_<GUID>_Attachments`. A write to a table
   with no `Complex` column does not depend on it: with `ConceptualTableID`'s type byte damaged from Long to
   Byte, ACE inserts, updates and deletes rows of such a table as usual (verified).
3. **`MSysComplexType_*`** — nine schema templates, one per element subtype, matching the DAO `dbComplex*`
   codes: `UnsignedByte, Short, Long, IEEESingle, IEEEDouble, GUID, Decimal, Text, Attachment`.
   `MSysComplexType_Attachment` = `FileData:Ole, FileFlags:Int32, FileName:Text, FileTimeStamp:DateTime,
   FileType:Text, FileURL:Memo`.
4. **`f_<GUID>_<Column>`** — the actual data, one row per value/attachment. Two bookkeeping `Int32` columns
   plus the subtype's value columns:
   - **`_<Column>`** is the **link back to the owning row** — it holds that row's complex id, and it
     **repeats once per value**, which is what makes the column multi-valued. Indexed, **not** unique.
   - **`<Table>_<Column>`** is the **per-value id**: unique, carries the `MSysComplexPKIndex` **primary**
     index, and is an ordinary **AutoNumber** column whose high-water is the flat table's own
     [`0x14`](page-02a-tdef.md) — there is no complex-specific counter on this side.
   - **`IdxFKPrimaryScalar`** is unique over `[_<Column> + <first value column>]` (`Value` for a scalar,
     `FileName` for an attachment): one record cannot hold the same value twice, and **ACE enforces it**
     (verified). Adding a value a record already holds is refused with
     *"You cannot enter that value because it duplicates an existing value in the multi-valued lookup or
     attachment field"*, while a fresh value on the same record is accepted. The same value on a **different**
     record is fine, which is what the composite key says. A writer must therefore
     reject the duplicate itself rather than relying on the value id's own uniqueness.

   For an Attachments column the rows are the real files (`FileData` = OLE `byte[]`, `FileName`, `FileType`);
   a multi-value scalar column is the same shape with a single `Value` column.

> **A unique key on the owner link is excluded.** The owner-link column repeats once per value, so one owner
> can appear on several flat rows — a record holding two values has its complex id on two of them — while
> each value id stays unique.

> **The names are creation-time and do not follow renames.** `<Table>_<Column>` is whatever the table and
> column were called when the complex column was made, and so is the `f_<GUID>_<Column>` table itself: after
> a rename, the value-id column, the owner-link column and the flat table all keep the old names.
> **Never build these names from the current schema** — resolve the table through `MSysComplexColumns.FlatTableID`,
> then the two columns through the index shape (primary index → value id; the lone non-unique single-column
> index → owner link).

> **One record id serves every complex column of the table.** The counter is the table's single `0x1C`, so a
> row gets one id when it is created and all of its complex columns carry that same id — a row with several
> complex columns holds the same id in every one of them. A writer allocates once per row, not once per column.

> **Deleting the owning record cascades to every flat table, and rolls no counter back** (verified through
> DAO). Deleting a record removes its flat rows across every one of the table's complex columns. The owner's
> `0x1C` and each flat table's `0x14` keep their values, so the next row still gets the next id and the freed
> value ids are never reissued. A delete path must therefore remove the flat rows of **every** complex column
> on the table for that id, and must leave both high-waters alone. The exception is a `DELETE` with no `WHERE`,
> which empties the owner in one go and leaves every flat table as it was ([page-09](page-09-released-data.md)).

LibRed's `Table.Delete` performs this cleanup before removing the owner's index entries and row. Each
backing row uses the same table deletion path, including its indexes and long-value reclamation. All writes
join the owner's transaction; a standalone deletion starts a transaction covering the entire operation.

> **Both id spaces are sparse high-water counters**, so neither is dense or ordered. An id is allocated
> when the **row** is created, with or without values — a row can carry an inline id while its flat table is
> empty, which Access renders as `(0)` in that row's attachment cell. A
> non-null inline id is therefore **not** evidence that any value exists.

> **The in-row complex id is an AutoNumber.** The `0x12` column's descriptor carries the auto-number flag
> (`0x0F` bit `0x04`) and its high-water is the owner table's [`0x1C`](page-02a-tdef.md), separate from the
> table's ordinary counter at `0x14`. Its descriptor also names its catalog row: `0x0B`–`0x0E` hold the
> `ComplexID`. See [page-02b-columns.md](page-02b-columns.md).

### Creating a complex column

ACE's SQL has no type for a complex column. Creating one, in a new table or appended to an existing one,
writes the same structure for every element type:

1. **The owner column**: type `0x12`, length 4, flags `0x07`, `0x0B`–`0x0E` the Int32 `ComplexID`. The id is
   `MSysComplexColumns`' AutoNumber, so a dropped column's id is never handed out again. In a new table the
   column is in the table's definition; appended, it is added to it and the table's rows are numbered — see
   [`0x1C`](page-02a-tdef.md). The owner's `MSysObjects.Flags` gains `0x00040000`.
2. **The flat table** `f_<GUID>_<column>`, cut to 64 characters, `Flags` `0x800A0000`, owned by the user SID,
   its two `MSysACEs` rows the owner table's grants with `FInheritable` true. Its columns, stored in name order:
   - the template's value columns, as the template declares them but with ids `0`… in **name** order;
   - `<table>_<column>`, the next id: a variable Int32 AutoNumber, extended flag `0x04`; if that name passes 64
     characters it is `<first character of the table>_<column>`, cut to 64;
   - `_<column>`, the id after: a variable Int32, extended flag `0x08`, cut to 64. It is stored before
     `<table>_<column>` where the two names key equal, as under a table name the collation gives no weight (verified).
     That is the Microsoft 365 runtime, and LibRed; ACE 2010 then names this column and its index
     `_<column>_<GUID>` instead, and stores it after `<table>_<column>` (verified; that the ACE 2016 redistributable
     does the same is *unverified*). ACE 2010 reads the 365 form, and adds a value to a multi-value one (verified).

   Neither bookkeeping column carries a LANGID, and every column has `0x09` zero. Its three indexes, in
   data-block order: `MSysComplexPKIndex` over the value id (primary, `0x0089`), `_<column>` (`0x0088`), and
   `IdxFKPrimaryScalar` over `_<column>` and `Value` — `FileName` for an attachment (`0x0089`).
3. **The registry row**: `ColumnName`, `ComplexID`, `ComplexTypeObjectID` = the template's TDEF page,
   `ConceptualTableID` = the owner's, `FlatTableID` = the flat table's.
4. **The owner's index** over the column, `<column cut to 31 characters>_<GUID>` (a different GUID from the
   flat table's), unique, flags `0x0289`.
5. **The flat table's `LvProp`**: `Required` = false on its first value column in name order (`Value`,
   `FileData`).

The pages are allocated in that order. A multi-value column has no element size or precision of its own: its
`Value` is always the template's.

### Catalog rows for the hidden tables

All three kinds sit under `ParentId` `0x0F000001` (the Tables container) with `Type=1` — they are ordinary
tables as far as the catalog is concerned, distinguished only by `Flags` and `Owner`:

| object | `Flags` | `Owner` |
| --- | --- | --- |
| a **user** table with a complex column | `0x00040000` (`0` without one) | user SID |
| **`f_<GUID>_<col>`** flat table | `0x800A0000` | **the same user SID** |
| **`MSysComplexType_*`** template | `0x80030000` | `NULL` |
| **`MSysComplexColumns`** | `0x80000000` | `NULL` |
| an ordinary **system** table | `0x80000000` | engine SID |

A flat table is thus system-flagged (`0x80000000`) yet owned by the *user* SID, unlike a real system table —
consistent with it holding user data. `0x00020000` is common to flat and template tables; flat adds
`0x00080000` and templates `0x00010000`. **`0x00040000` marks the table that owns complex columns**: it is
set on every table with a complex column and on no table without one, system tables included —
`MSysResources`, whose `Data` is an attachment column, carries `0x0004000A` — and on neither the flat nor
the template tables, which hold the values rather than the column (verified across Access-written ACE
files). A flat table can carry its own `LvProp`.

### Version history — the append-only memo

A memo with the `AppendOnly` property (column-owned Boolean, DDL flag `0x01`; DAO's `Field2.AppendOnly`)
keeps its earlier values in a complex column Access adds for it (verified — DAO setting the property creates
all of the below). While a table has one, the table itself carries `AppendOnly` = 1 too, in its own block.

- **One history per table, whatever its number of append-only memos.** The table gains a hidden `Complex`
  column named **`VersionHistory_F5F8918F-0A3F-4DA9-AE71-184EE5012880`** — the same name in every table —
  with its own complex index (flags `0x0289`), registered in `MSysComplexColumns` like any other.
- Its element type is not one of the nine shared templates but a **template of the table's own**,
  **`MSysComplexTypeVH_<GUID>`** (`Flags` `0x80030000`), holding **one value column per append-only memo,
  named for the memo** (and of its type), plus `Modified_F9B5E312-4155-4c59-9AAE-391C1B295827` (DateTime).
- Its flat table, `f_<GUID>_VersionHistory_F5F8918F-0A3F-` (the name is cut short), has the two bookkeeping
  columns `_VersionHistory_…` and `<Table>_VersionHistory_…` and the template's columns.

**A write of an append-only memo adds a version of it (verified; LibRed does the same).**

- Each memo an `INSERT` gives a value, or an `UPDATE` sets, adds a flat row of its own: the record's complex id, the
  text in that memo's value column, every other memo's column Null, and `Modified_…` the local time of the write, to
  the millisecond. A memo written as Null or empty text is stored as one `U+0000`.
- An `UPDATE` to the value the memo already had adds a version too. A memo an `INSERT` leaves out adds none, even where
  it takes a default, and neither does an `UPDATE` of other columns.
- An `INSERT`'s versions are in the table's column order, whatever order it names them in, and an `UPDATE`'s in the
  order of its `SET`.
- **They are recorded before the row is checked.** A row then refused — for a duplicate key, a Required column, a
  `ValidationRule` or a missing parent — leaves no version, but the flat table's next id, row count and index counts stay
  as the versions took them.
- On the file they come after the record's own chained long values and before its single-page ones, each version's
  text and then its flat row.
- It is the value column that decides, not the property: with `AppendOnly` set back to False the memo goes on gaining
  versions. Making a memo append-only adds no version for the text it already holds.
- **Renaming the memo renames its value column**, in the flat table and the template alike.

ACE's OLE DB provider cannot write such a memo: ACE 2010 refuses the statement (*"Object invalid or no longer set."*)
and the Microsoft 365 runtime faults. DAO can. Two `UPDATE`s that set such a memo do not run through it, and LibRed
runs both (verified):

- one whose `SET` reads a column the statement does not also set, whichever column reads it — `SET M1 = M2`,
  `SET M1 = 'z', N = ID`, where `SET M1 = 'z', N = N + 1` runs — is refused (*"Too few parameters. Expected 1."*), as is
  `SET M1 = M1` alone (*"Could not find field."*), though `SET M1 = M1 & 'z'` runs;
- one through an outer join whose row for the memo's table is missing adds no row, without an error, where the same
  `UPDATE` without the memo adds one.

ACE 2010 also refuses an `UPDATE` to text that takes more than one page (*"Reserved error (-1517)"*), which the
Microsoft 365 runtime runs (verified).

**`DROP COLUMN` of an append-only memo takes its history with it (verified).**

- While **another** append-only memo remains, only the dropped memo's value column goes — from the template
  and from the flat table. The history column, its registration and the table's `AppendOnly` stay.
- When it was the **last**, the history goes entirely: the hidden column and its index, its
  `MSysComplexColumns` row, and the flat table and the template, each released as a dropped table is
  (`0x0108`) — **but their `MSysACEs` rows are left behind**. The table's `AppendOnly` goes, and so does its
  `0x00040000` flag unless another complex column is left on it.

**So does any `ALTER COLUMN` of its type**, one that declares it a memo again included (verified): the history goes in
the same two ways, and the column's own `AppendOnly` stays, as 0.

That is unlike dropping an attachment or multi-value column itself, which leaves its `MSysComplexColumns` row
and flat table behind. LibRed does the same as ACE on every count.

`DROP TABLE` takes the `MSysComplexColumns` rows and flat tables of every complex column the table has, a version
history, multi-value and attachment column alike, and leaves each flat table's two `MSysACEs` rows behind (verified).

### Attachment payload — `FileData`

An attachment's `FileData` is an OLE long value wrapping the file, with an 8-byte outer header, optional
deflate, and a 20-byte inner header naming the extension (verified, in both storage modes):

```
outer header, 8 bytes
  [0..3]  compression flag: 1 = a zlib stream follows, 0 = raw bytes follow
  [4..7]  length of the body once decompressed

body  (inflate when the flag is 1 — the inflated length equals [4..7] exactly)
  inner header, 20 bytes
    [0..3]   = 20, the inner header's own length
    [4..7]   = 1                     (constant)
    [8..11]  = 4                     (extension length in UTF-16 units; 12 + 8 = 20)
    [12..19] extension, UTF-16, null-terminated — "pdf", "mp3", "png"
  then the file's bytes verbatim
```

The stream is standard zlib (RFC 1950, opening `78 5E`), so `ZLibStream` reads it without skipping a header.
`FileFlags` and `FileTimeStamp` are `NULL` on the attachments Access writes (observed).

> **Capability and policy are different here.** The *format* stores a payload either way — the outer flag
> says which, ACE reads both, and a long value's stored length runs to `0x3FFFFFFF` (ACE accepts that and
> rejects `0x40000000`). Everything below is what **Access** chooses on top of that: which extensions it
> deflates, its 256 MB per file — a quarter of what the format holds — its naming rules, and the file types the
> engine refuses to attach. A reader needs none of it; a writer wanting files that look like Access's does.
>
> **When Access compresses is an extension list, not a size rule.** Microsoft documents it on the
> [Attachment object](https://learn.microsoft.com/en-us/office/vba/api/access.attachment): *"Access will
> compress your attached files unless those files are compressed natively."* The listed exceptions are
> `.jpg .jpeg .gif .png .zip .cab .docx .xlsx .xlsb .pptx`; `.tif .exif .bmp .emf .wmf .ico` are compressed,
> and the table is explicitly partial, so anything absent from the exception list is compressed. The
> behaviour is consistent: `png` is on the list and is stored raw, while `pdf` and `mp3` are not on it and are
> deflated despite saving almost
> nothing — which a size rule would not explain. ACE honours the flag either way, so getting it wrong still
> reads; matching it is about writing what Access writes.
>
> The same page gives a writer three more limits: an individual file may not exceed **256 MB**, a name may
> not exceed **255 characters** including the extension, and a name may not contain `? " / \ < > * | :` or a
> paragraph mark. **The engine refuses a long list of file types** (verified through DAO's `LoadFromFile`): each
> fails with `0x800C000E` (urlmon's `INET_E_SECURITY_PROBLEM`), whatever the extension's case — executables and
> scripts (`.exe`, `.bat`, `.cmd`, `.vbs`, `.js`, `.ps1`, `.py`, `.jar`, …), installers and disk images (`.msi`,
> `.msix`, `.cab`, `.iso`, `.vhd`), Access's own files (`.mdb`, `.accdb`, `.accde`, …) and shell types (`.lnk`,
> `.url`, `.theme`, `.library-ms`). Near neighbours pass (`.dll`, `.sys`, `.psm1`, `.htm`, `.svg`, `.vss`,
> `.vst`, `.laccdb`), as does a name with no extension. That ACE asks Windows for its dangerous file types, so the
> list is the machine's rather than the format's, is *inferred* from the urlmon error.

**To materialize**: read the row's `0x12` id → find the column's row in `MSysComplexColumns` (by `ComplexID`
from the descriptor's `0x0B`, or by name) → open `FlatTableID`'s `f_` table → select the rows whose
**owner-link** column equals that id. `JetDatabase.ReadComplexValues` does exactly this.
