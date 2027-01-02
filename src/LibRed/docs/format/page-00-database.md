# Page 0 — database definition

> Part of the [LibRed Jet / ACE file-format reference](README.md). Cross-references use the original **§-numbers**; the [section map](README.md#section-map) says which file each lives in.

## 2. Page 0 — database definition

| Offset | Size | Meaning |
| --- | --- | --- |
| `0x00` | 2 | Page type `0x0100` (bytes `00 01`) — the 16-bit type every page starts with ([README](README.md)) |
| `0x02` | 2 | Unknown, and **validated**: any non-zero value makes ACE refuse the file (*"Unrecognized database format"*; verified). Write zero |
| `0x04` | 15 | Format identifier ASCII: `Standard Jet DB` or `Standard ACE DB` |
| `0x13` | 1 | NUL terminator of the identifier string |
| `0x14` | 1 | Version byte (see below). mdbtools reads `jet_version` as a 4-byte word at `0x14`; the version is its low byte |
| `0x15` | 1 | Version **minor** byte, signed. **`0x01` on a database created in the 2010 format (version `0x03`)**, `0x00` when created in any other; writes keep it, and **a version raise writes `0x00`** whatever the target — including a raise *onto* `0x03`. ACE validates it on open (verified): at version `0x01` or `0x02` it must be `0x00` (*"Unrecognized database format"*), at `0x03` at most `0x02` (*"requires a newer version"*), at `0x05` and `0x06` anything. A compact writes `0x01` at version `0x03` and `0x00` at any other, and refuses `0x02`–`0x7F` at `0x03` or `0x05`. LibRed refuses on open what ACE refuses (`JetFormatBase.Detect`). Purpose otherwise unknown |
| `0x16` | 2 | Unknown. ACE ignores a non-zero value and keeps it; a compact writes zero (verified) |
| `0x18`–`0x98` | 128 | **Obfuscated header** — XOR'd with the RC4 keystream of the key `C7 DA 39 6B` (§2.1). Jet 3 masks 126 bytes. Fields below are offsets into it. |
| `0x18` | 4 | **Global free-pages map pointer** — `[row:1][page:3]`; `0x00000100` = page 1 row 0 where ACE creates it; ACE follows the pointer wherever it points ([page-05 §9.1](page-05-usage-maps.md)) |
| `0x1C` | 4 | **Global released-pages map pointer** — `[row:1][page:3]`; `0x00000101` = page 1 row 1 where ACE creates it ([page-05 §9.1](page-05-usage-maps.md)) |
| `0x20`–`0x2C` | 4×4 | **System-catalog bootstrap pointers**: TDEF pages of `MSysObjects` / `MSysACEs` / `MSysQueries` / `MSysRelationships` — wherever the creator put them (`2, 3, 4, 5` in a file the reference engine creates). `0x20` is the **catalog root** (how the engine finds `MSysObjects`). |
| `0x30`–`0x3B` | 12 | In a workgroup file (`Jet System DB`), `0x30`/`0x34` hold the TDEF pages of `MSysAccounts`/`MSysGroups`; zero in an ordinary database, which has neither table. ACE range-checks `0x30` and `0x34` as `[row:1][page:3]` pointers, against the largest possible page only (see below) |
| `0x3C` | 2 | **ANSI code page** of the collation's language — LE (`0x04E4` = 1252, `0x04E2` = 1250, `0` = none); see below |
| `0x3E` | 4 | **Database (encryption) key** — 0 when there is no password |
| `0x42` | 40 | **Password** (Jet 4; Jet 3 = 20 bytes) — additionally masked by a creation-date-derived value, so an empty password does not read as zeroes. On an `.accdb`, 40 × the database key's low byte instead (§2) |
| `0x6A` | 4 | **Creating engine's build number** — `0x000011A6` (4518) on everything ACE writes, but **not a constant**: Jet-4-authored files carry the build of the `msjet40.dll` that created them (see below) |
| `0x6E` | 4 | **Default text collating sort order** — a 32-bit LCID with the version in its unused top byte: LANGID (2, LE, `0x0409` = 1033 en-US), **sort id** at `0x70`, **sort-order version** at `0x71` (0 = legacy table, 1 = the Access-2010 order). Byte-for-byte the same layout as a column descriptor's `0x0B`–`0x0E` |
| `0x72` | 8 | **Database creation timestamp** — OLE automation `double` (days from 1899-12-30) |
| `0x98` | 4 | **Past the masked window** (cleartext). Fixed constant `0x00000654` (1620), undecoded. ACE does not read it, and a compact writes `0x654` back (verified) |
| `0x9C` | 4 | ASCII **engine/format version string `"4.0"`** (NUL-terminated) — the Jet **4.0** version, present in both `.mdb` (Jet 4) and `.accdb` (ACE, which is Jet-4-based) |
| `0xA0`–`0x298` | … | Zero padding |
| `0x299` | 2 | **`EncryptionInfo` blob length** (LE) — Access's *"is this file encrypted?"* signal; `0` when unencrypted. Only meaningful for ACE `.accdb` (§2.5/§2.6) |
| `0x29B` | *len* | **`EncryptionInfo` descriptor** — present only when `0x299 ≠ 0`: a **binary** header for Office "Standard"/CryptoAPI (RC4/AES, §2.5) or an `04 00 04 00`-prefixed **XML** descriptor for Agile (§2.6). `len` bytes as given at `0x299` |
| `0x29B+len`–`0xDFF` | … | Zero padding |
| **`0xE00`–`0xFFF`** | **512** | **User commit-byte table** — 256 users × 2 bytes; per-user commit/lock status (see §2.2) |

Version byte → format:

| `0x14` | Version | Page size | Family |
| --- | --- | --- | --- |
| `0x00` | Jet 3 (Access 97) | 2048 | MDB |
| `0x01` | Jet 4 (Access 2000–2003) | 4096 | MDB |
| `0x02` | ACE 12 (Access 2007) | 4096 | ACCDB |
| `0x03` | ACE 14 (Access 2010) | 4096 | ACCDB |
| `0x04` | ACE 15 (Access 2013) — **never emitted, and ACE refuses to open a file carrying it** | 4096 | ACCDB |
| `0x05` | ACE 16 (Access 2016) — triggered by **Large Number** | 4096 | ACCDB |
| `0x06` | ACE 17 (Access 2019+) — triggered by **Date/Time Extended** | 4096 | ACCDB |

The identifier and version are one discriminator, not independent hints: `Standard Jet DB` uses version
`0x00`/`0x01`, `Jet System DB` uses `0x01`, and `Standard ACE DB` uses `0x02` or later. LibRed rejects
mismatched pairs before selecting offsets. It also deliberately rejects Jet 3 (`0x00`) until the distinct
2 KB page, TDEF, column-descriptor, and row layouts listed in [README §12](README.md#version-differences)
are implemented; recognizing the byte is not sufficient to read it safely.

The version byte is **"the minimum ACE engine whose format features this file uses,"** and Microsoft allocates one
byte per engine release whether or not that release adds a format-forcing feature. The only features that push
past `0x03` are the two new *data types*: **Large Number** (Int64) → `0x05`, and **Date/Time Extended** (datetime2)
→ `0x06`. Access **2010 through 2019 all default to `0x03`** unless a file actually uses one of those types.
**`0x04` (ACE 15 / Access 2013) is never stamped** — 2013 added no format-forcing data type, so its
files fall back to `0x03` (verified; Access 2013 defaults to the 2007-2016 format). LibRed maps `0x04` to the
`0x03` (2010) layout rather than a clone class.

> **ACE does not merely avoid `0x04` — it refuses it.** An otherwise well-formed, *empty* database carrying the
> byte cannot be opened by any provider; restamping `0x14` to `0x03` makes the identical bytes open.
>
> The format at `0x04` is otherwise exactly `0x03`, so LibRed is deliberately **asymmetric**: `FromVersionByte`
> accepts the byte and reads the 2010 layout, while `JetDatabase.Create` refuses to write it and points
> the caller at `Version14_2010`.

A genuinely **unknown** version byte on an `.accdb` that still carries the cleartext `"4.0"` engine string at
`0x9C` is read as the **latest known ACE** layout (currently ACE 17) — the format grows conservatively, so an
unrecognised byte is almost certainly a newer 4KB ACE variant; the `"4.0"` guard stops a genuinely different
future engine (e.g. a `"5.0"` string) from being mis-read as ACE.

The byte is **sufficient, not merely necessary**: writing `0x06` to `0x14` by hand upgrades an ACE 12 file in
place. ACE then opens it, data written before the flip is still readable, and `ALTER TABLE … ADD COLUMN …
DATETIME2`, `INSERT`, `SELECT` and `CREATE TABLE` with the type all work — ACE adding nothing further to page 0
of its own. ACE's DDL accepts only the bare spelling **`DATETIME2`**; `DATETIME2(7)`, `DATETIMEEXTENDED`,
`DATE/TIME EXTENDED` and `DATETIMEOFFSET` are all syntax errors.

The `0x05` / **Large Number** route behaves the same way (verified): a `CREATE TABLE … BIGINT` issued through
ACE against an ACE 12 file moves `0x14` from `0x02` to **`0x05`** — not to `0x06`; the two types sit at
different formats.

A **calculated column** is the third of these, and the lowest: it declares Access 2010 as its floor (the
`FCMinReadVer`/`FCMinWriteVer`/`FCMinDesignVer` properties, [system-catalog §3.4a](system-catalog.md)), so
adding one to an ACE 12 file raises `0x14` to **`0x03`**. Three features, three different thresholds.

**The table declares the build as well.** A table that gains a `BIGINT` or a `DATETIME2` column — created with
it, given it by `ADD COLUMN`, or by `ALTER COLUMN` to the type — carries three table-level properties in its
`MSysObjects.LvProp` blob ([system-catalog §11](system-catalog.md), *Property blob*): `FCMinReadVer`,
`FCMinWriteVer` and `FCMinDesignVer`, each Text with the flag byte `0x00`, each **`16.0.7124.1000`** for `BIGINT`
and **`16.0.12600.10000`** for `DATETIME2` (verified; a calculated column's are `14.0.0000.0000`). They are written
whether or not the statement raises `0x14` — a second such table in a file already raised gets them — and each
by a write of its own: the blob is stored again and the one before it freed, so a blob on a long-value page
leaves two zero-length records behind it. `CREATE TABLE` writes them when it reaches the column, after the
earlier columns' properties and ahead of the column's own (`Id` `DefaultValue`, the three, `Big` `Required`);
`ADD COLUMN` ahead of the column's `DefaultValue`. A table that already declares a build at least as high is left
alone — a `BIGINT` added to a table with a `DATETIME2` column writes no property — and a higher one replaces the
three. Dropping the column, or altering it to another type, leaves them. LibRed writes them the same
(`SchemaEditor.DeclareMinimumVersion`).

**LibRed performs this upgrade itself**, as ACE does: DDL introducing a type the open file is too old for
raises the version byte, and clears the minor, instead of refusing (`SchemaEditor.RaiseFormatFor` →
`PageChannel.RaiseFormatVersion`, in CREATE TABLE, ADD COLUMN and ALTER COLUMN once the statement's checks —
the read-only refusal among them — have passed). Three properties are worth recording, because each is a place the
obvious implementation goes wrong:

- **A raise stays.** In ACE a statement that fails after it has raised the version leaves the file raised — a
  `CREATE TABLE` naming a missing table in a `FOREIGN KEY`, declaring two primary keys or naming a column twice,
  an `ALTER COLUMN` whose `REFERENCES` names a missing table — and so does a `ROLLBACK` of an `ADD COLUMN` that
  succeeded. A statement refused before the raise leaves the version as it was: a `CREATE TABLE` of a name in
  use, an `ADD COLUMN` of a name the table has. LibRed keeps the raise the same way: the write goes through
  `PageChannel.WritePage` and joins the statement's transaction, and a rollback of that transaction, or of the
  statement inside it, makes the raise again (`PageChannel.RollbackTransaction`, `RollbackToSavepoint`). Not
  matched: LibRed refuses two primary keys as it parses the statement, before any raise.
- The in-memory `Format` is *not* transactional on its own, so both rollback paths re-derive it from the version
  byte then visible before they make the raise again, and `JetDatabase` re-reads `DefinitionPage` whenever its
  version byte no longer matches that `Format`. Getting only the disk half right leaves an open database
  claiming a version its file does not have.
- It is one-way: there is no downgrade, and an Access older than the new format can no longer open the file.
  That is inherent — the column it would find is one it could not read either.

Verified against the real engine: ACE opens a file LibRed upgraded in place and reads the value that forced
the upgrade. A saved query's *parameter* type is deliberately excluded — it declares no storage, and ACE stores a `BIGINT` or `DATETIME2` parameter with its type on an older file and leaves the version byte alone (verified; [system-catalog](system-catalog.md)).

**Allocation bootstrap.** `0x18` and `0x1C` are the two things an engine needs before it can allocate a page,
and so cannot look up through the catalog: record pointers to the global free-pages map and the global
released-pages map. They are `[row:1][page:3]` pointers, like a TDEF's usage-map pointers, because a usage
map is a record on a data page; the catalog pointers that follow are plain page numbers because a table
definition is a page. What the maps hold, and how ACE validates and follows the pointers, is
[page-05 §9.1](page-05-usage-maps.md).

**`0x30` and `0x34` are range-checked, `0x38` is not (verified).** Read as `[row:1][page:3]`, either of the first
two may name any page up to the largest a file can have: `0x080000FF` (page 524,288, row 255) opens and
`0x08000100` (page 524,289) makes the database unopenable. The file's own length is **not** consulted — a page
past the end of the file opens as readily — which is looser than the "page must
exist" check `0x18` and `0x1C` get. `0x38` takes any value at all.

**What they point at (verified):** the workgroup tables. In a workgroup file `0x30` holds the TDEF page of
`MSysAccounts` and `0x34` that of `MSysGroups` — wherever the creator put them (straight after the four catalog
TDEFs where Jet creates a workgroup file) — each with the row byte zero, so they read the same as a plain page number or as `[row][page]`.
`0x38` is zero there too. An ordinary database has neither table and carries zero in both; zero is accepted,
and a compact zeroes a non-zero value in one. A writer must leave all three as it found them.

**Catalog bootstrap.** Reading the database is a two-step hop from page 0: the pointer at `0x20` gives the
`MSysObjects` TDEF page, and `MSysObjects` then lists every other object (each table's row `Id` is *its*
TDEF page). LibRed reads `0x20` into `DatabaseDefinitionPage.CatalogRootPage` and hands it to `JetCatalog`,
with no fallback: `MSysObjects`' own row `Id` names the same page, but that row can only be read once the
table has been found. Verified: the four pointer values equal the objects'
`MSysObjects.Id` and each names a real TDEF page.

> **Creation from scratch (implemented — `JetDatabase.Create`).** Catalog bootstrap definitions and initial
> registration live in `JetCatalog`; the global usage-map builder lives in `UsageMap`.
> A minimal bootable page 0 needs the mask, the
> code page / collation / creation date, and this pointer block aimed at the four core system tables
> (`MSysObjects`, `MSysACEs`, `MSysQueries`, `MSysRelationships`) — the minimum catalog a new file must
> contain. LibRed synthesises all of this natively (no DAO/ADOX, no template copy) and the result opens
> **clean in the Access desktop GUI** (no permission popups, no auto-compact error). Two requirements are
> non-obvious: the **creation date is bound to the on-disk security SIDs** (§2.3), and the file must **not**
> hand-create the `MSysAccessStorage` / `MSysNavPane*` tables — real DAO files omit them and Access adds them
> (with the nav-pane long SID) on first open (verified).

> **How the reference engine lays out a new file** (DAO-created ACE 12, 42 pages).
> **None of these placements is part of the format.** Every structure here is found through a pointer — the
> global maps through `0x18`/`0x1C`, the core TDEFs through `0x20`–`0x2C`, each table's usage maps through its
> TDEF's `0x37`/`0x3B`, each index root through its index-data block, every other TDEF through its
> `MSysObjects.Id` — so any of them may sit on any page. This is only the order ACE allocates in when it
> creates a file, and a reader or writer must follow the pointers rather than assume it.
> Per table the allocation order is **TDEF → usage-map page → one page per index root**, in table-creation
> order; both usage maps share one page (owned = row 0, free = row 1, inline), which is what every TDEF's
> `0x37`/`0x3B` pointers show. A **foreign key's** index root comes after its relationship's
> `MSysRelationships` rows (verified: a database's first relationship takes that table's first data page, and
> the key's index root the page after). **Data pages are allocated lazily on first insert**, so they appear out of
> sequence and an empty table has none at all.
>
> **A table with extended properties** (`DEFAULT`, `NOT NULL`, a calculated column) writes them **one property at
> a time** after its `MSysObjects` row, in column order, a column's `DefaultValue` and `Required` in the order its
> declaration gives them (system-catalog.md): each write stores
> the whole blob so far — inline in the row while it fits in 64 bytes, on a packed LvProp page after — and frees
> the version it replaces, so four `DEFAULT`s leave three zero-length tombstones ahead of the live blob. A key's
> index root comes after the properties of every column declared before it (its own column included, for an
> inline constraint): a `PRIMARY KEY` on a first column with no properties takes its root first, while a
> `UNIQUE` declared inline after a `DEFAULT`, or at the end of the statement, takes it after the property page
> (verified). A `CHECK`, a table property, is written after the
> columns'; declared before or after a table-level `UNIQUE`, or ahead of a table-level `PRIMARY KEY`, LibRed's
> placement is ACE's byte for byte (verified).
>
> | pages | contents |
> | --- | --- |
> | `0`, `1` | database definition; the global free-pages (row 0) and released-pages (row 1) maps |
> | `2`–`5` | the four core TDEFs — here by allocation order alone; page 0's bootstrap pointers are what name them |
> | `6`, `9`, `11`, `13` | usage maps for MSysObjects / MSysACEs / MSysQueries / MSysRelationships |
> | `7`, `8`, `10`, `12`, `14`–`16` | their index roots (2 + 1 + 1 + 3), each a leaf page |
> | `17` | MSysObjects' first data page — the catalog rows |
> | `18`–`22` | MSysComplexColumns: TDEF, usage map, three index roots |
> | `23`–`40` | the nine `MSysComplexType_*` tables: TDEF, then usage map, in pairs |
> | `41` | MSysACEs' data page — the ACL rows |
>
> MSysQueries and MSysRelationships are empty in a fresh database and own no data page.
>
> **Column descriptors are stored sorted by name, while column ids follow creation order** — the two do not
> agree, and code that treats a column's position as its id is wrong wherever the TDEF is keyed by id (the
> long-value usage-map block is). E.g. `MSysComplexColumns.ComplexID` is the 2nd descriptor with id 4, and
> `MSysComplexType_Attachment.FileURL` is the last descriptor with id 0. Sorting is by name, not
> fixed-before-variable: `ColumnName` is variable-length and still sorts first.

### `0x6A` — the creating engine's build number

The build number of the engine that created the file, stamped once and preserved across copy and compact.
Observed values:

| value | engine build |
| --- | --- |
| `0x000011A6` (4518) | ACE `12.0.4518` — Office 2007 RTM |
| `0x00002649` (9801) | Jet `4.0.9801` |
| `0x0000261C` (9756) | Jet `4.0.9756` |
| `0x000021AA` (8618) | Jet `4.0.8618` |
| `0x00000B6F` (2927) | Jet `4.0.2927` — SP3 |
| `0x000009D9` (2521) | Jet `4.0.2521` — RTM |

**ACE writes 4518 unconditionally** — every ACE version (12/14/16/17) stamps its own RTM build, including when
writing a Jet 4 `.mdb`. A Jet 4 build is stamped by `msjet40.dll`, and is that engine's service-pack build.

### 2.1 The obfuscated header (`0x18`–`0x98`)

From `0x18` for **128 bytes** (Jet 4 / ACE; 126 for Jet 3), page 0 is obfuscated by XOR-ing the
plaintext with an **RC4 keystream under the fixed 4-byte key `C7 DA 39 6B`** — the same for every file,
not a per-file salt. Past the window the bytes are in the clear: a fixed constant `0x00000654` at `0x98`,
the NUL-terminated ASCII engine-version string **`"4.0"`** at `0x9C` (the Jet 4.0 version — identical in
`.mdb` and `.accdb`), then zero padding.

**The mask.** The keystream's first 128 bytes are below. RC4 under `C7 DA 39 6B` reproduces them exactly
(verified), so LibRed generates the mask from the key and length its format names
(`JetFormatBase.PageZeroHeaderMask`) and de-obfuscates the whole region once in `DatabaseDefinitionPage.Read`:

```
B5 6F 03 62 61 08 C2 55 EB A9 67 72 43 3F 00 9C   ; 0x18
7A 9F 90 FF 80 9A 31 C5 79 BA ED 30 BC DF CC 9D   ; 0x28
63 D9 E4 C3 7B 42 FB 8A BC 4E 86 FB EC 37 5D 44   ; 0x38  (7B 42 @0x3C = code page)
9C FA C6 5E 28 E6 13 B6 8A 60 54 94 7B 36 F5 72   ; 0x48
DF B1 77 F4 13 43 CF AF B1 33 34 61 79 5B 92 B5   ; 0x58
7C 2A 05 F1 7C 99 01 1B 98 FD 12 4F 4A 94 6C 3E   ; 0x68  (01 1B @0x6E = LCID; 12 4F.. @0x72 = date)
60 26 5F 95 F8 D0 89 24 85 67 C6 1F 27 44 D2 EE   ; 0x78
CF 65 ED FF 07 C7 46 A1 78 16 0C ED E9 2D 62 D4   ; 0x88
```

**Verified:** at the code page (`mask[0x3C]=7B,42`) the mask yields the canonical
Windows code page of the collation's language; at the collation LCID (`mask[0x6E]=01,1B`) it agrees with each
column descriptor's own locale at `0x0B`–`0x0C`; at the creation date (`mask[0x72]=12 4F 4A 94 6C 3E 60 26`)
it matches `MSysObjects.DateCreate` to the second. Applied whole, it also yields a zero database key on
no-password files and an empty password that unmasks to the creation-date-derived pattern (below).

**Decoded fields** (all little-endian; `DatabaseDefinitionPage` → `JetDatabase`):

- **Code page (`0x3C`, 2 bytes)** → `CodePage`. The Windows ANSI code page of the **language** of the
  database's collation (`0x6E`): 1252 for English and Western Europe, 1250 Central Europe, 1251 Cyrillic,
  1253 Greek, 1254 Turkish and Azerbaijani, 1255 Hebrew, 1256 Arabic, 1257 Baltic, 1258 Vietnamese, 874 Thai,
  932 Japanese, 936 Chinese Simplified, 949 Korean, 950 Chinese Traditional — and **`0`** for a language
  with no ANSI code page (Georgian, Armenian, Hindi and the other Indic languages, Khmer, …). It follows the
  LANGID alone: every sort id of a language stamps the same value (Chinese Pronunciation and Stroke Count
  are both 936, Georgian and Georgian Modern both 0), and so do both collation versions. A creator does not
  choose it — DAO's `CreateDatabase` takes a `CP=` in its locale string and ignores it, stamping the
  language's code page whatever is passed.
- **Database key (`0x3E`, 4 bytes)** → `DatabaseKey`. **Zero ⇒ the data pages are unencrypted;
  nonzero ⇒ the file is ACE-encrypted** (Access 2007+ "Set Database Password" encrypts the whole
  database). Verified: an unprotected file reads `0`; a password-protected `.accdb` reads a nonzero
  key and its data pages are encrypted. **Page 0's header itself is never page-encrypted — only
  base-masked — so the creation date, code page, LCID, etc. stay readable even on an encrypted file**
  (they must, to bootstrap decryption).
- **Password (`0x42`, 40 bytes)** — the two families differ:
  - **Jet 4 `.mdb`**: light access-control obfuscation only — the field is the password XOR the base
    mask XOR an **additional 4-byte mask = `(int)creationDate`** (repeated). An empty password
    therefore unmasks to that creation-date pattern, not zeroes — the per-file variation is this mask,
    not a signature (there is no ESE-style machine signature here). The plaintext is recoverable, as
    mdbtools does. **`(int)creationDate` = the 8-byte creation-date double at `0x72` truncated to a 32-bit
    int, written little-endian and cycled over the 40-byte field** (the high 2 bytes are usually 0, so half
    the field is plaintext UTF-16). The mask depends on the creation date alone, not on the password.
    **Setting/removing this password is implemented** (`DatabaseEncryption.SetJetPassword` /
    `RemoveJetPassword`): write `UTF-16LE(password)` zero-padded to 40 bytes, XOR the date mask, then the
    base header mask — the exact inverse of the read. **Verified byte-identical to Access's own output** in
    the `0x42` field. This is password-only obfuscation — the data pages stay plaintext (`0x3E` key = 0);
    it is a *different* feature from Jet RC4 page encryption (§2.4), which the "Encode/Encrypt" menu applies.
    **Opening:** the field decodes (base mask, then date mask) to `UTF-16LE(password)` plus zero padding,
    and the password guards the open alone. Verified against ACE (OLE DB, `Jet OLEDB:Database Password`): a
    file whose field decodes non-empty opens only with a password equal to it exactly — the comparison is
    case-sensitive and spaces count (`abc` refuses `ABC`, `ab`, `abc ` and ` abc`; a file set to `abc `
    opens with `abc ` and refuses `abc`) — and a missing, empty or wrong password is refused with
    *"Not a valid password."*. A file whose field decodes empty opens with any password, `abc` and the
    empty one included.
  - **ACE `.accdb`**: the password is not here — it lives in the EncryptionInfo descriptor at `0x299`
    (§2.5). Under the same date and base masks the field decodes to **40 copies of the low byte of the
    database key at `0x3E`**, and to zeroes while the file is unencrypted (verified vs Access). The field
    changes with every new key, so Access's encryption moves the SID keystream (§2.3). `DatabaseEncryption`
    writes it the same way on every `.accdb` set, change and removal.
- **Writing it:** `JetDatabase.Create(path, version, collation)` (and
  `LibRedConnection.CreateDatabase(connectionString, collation)`) set this pair, defaulting to General-Legacy.
  The chosen collation goes into page 0 *and* into the system tables' column descriptors, and
  `JetDatabase.Collation` reads it back so every table created later inherits it — matching Access, which
  writes v1 descriptors on `MSys*` in a General database. LibRed is currently the only way to create a v1
  database programmatically: DAO writes v0 whatever the application setting says, and Access honours its
  "New database sort order" option only through its own UI.
- **Collation sort order (`0x6E`, 4 bytes)** → `DefaultCollationLcid` (the LANGID at `0x6E`),
  `DefaultCollationSortId` (`0x70`) and `DefaultCollationVersion` (`0x71`), assembled by
  `DatabaseDefinitionPage.Collation`. This is **byte-for-byte the same four-field block as a column
  descriptor's `0x0B`–`0x0E`**, and the two agree: the sort order lives both database-wide here and per
  column. The block's semantics — what a non-zero sort id means, which version is which — belong to that
  descriptor field and are [page-02b §3.4](page-02b-columns.md).
- **Creation date (`0x72`, 8 bytes)** → `CreationDate` — an OLE `double`. Matches the earliest
  `MSysObjects.DateCreate`; on an *edited* database it is the **file's** creation instant and can
  differ from the first object's by minutes. **Unlike a normal Jet/ACE `DateTime` column (whole-second
  resolution), this header stamp carries sub-second precision** (verified): a value sits a whole
  number of milliseconds off a whole second, i.e. ~1 ms resolution,
  consistent with a Windows `SYSTEMTIME`. The column codec truncates to seconds; this field is written
  straight from the OS clock and keeps the milliseconds. See §2.3 — those low bits matter because the
  security SIDs are bound to them.

### 2.2 The user commit-byte table (`0xE00`–`0xFFF`)

The last 512 bytes of page 0 are a **per-user commit-byte table**: 256 possible users × 2 bytes. This is
the Jet 3.x locking structure (documented in Microsoft's Jet locking white paper, written for Jet 2.x/3.x)
relocated to the end of the larger 4 KB page:

- Jet 2.x: `0x700`–`0x800` (256 × 1 byte, end of the 2 KB page)
- Jet 3.x: `0x600`–`0x800` (256 × 2 bytes, end of the 2 KB page)
- **Jet 4 / ACE: `0xE00`–`0x1000`** (256 × 2 bytes, end of the 4 KB page) — same structure, same "end of
  header page" placement, scaled to the bigger page.

The first slot (`0xE00`) is the **exclusive-mode** commit state; the remaining 255 are shared-mode users,
**user *n* at `0xE00 + 2n`** — so the first shared user is `0xE02`. A user's number is its own: it comes from
the position the connection takes in the `.ldb`/`.laccdb` when it registers, which is what ties this table to
the lock file and why neither can be written without the other ([locking.md](locking.md) has the lock file and
its protocol). Each 2-byte value is a commit/lock status Jet
uses (with the matching user lock in the `.ldb`/`.laccdb`) to coordinate concurrency — this table is only the
per-user *overall status*; the lock file holds the actual page-level read/write registration. **`00 00` means "mid-write to disk"** (the white paper's meaning; ACE 16 writes it around a multi-page batch, [below](#22-the-user-commit-byte-table-0xe00-0xfff)), and `01 00` means
"accessed a corrupted page". ACE 16 (measured) refuses to open a file with either: a slot at `01 00` at once, a
slot at `00 00` unless the user of that number is connected — its group-0 byte in the lock file held — and an
exclusive open, which has no lock file to ask, for either; the error is *"Unrecognized database format"*
(3343). No user takes a number whose slot holds less than `00 01`
([locking.md §5.2, §8.7](locking.md#87-a-slot-below-00-01)).

ACE writes `01 00` to the user's slot on two occasions (measured): a global usage-map pointer at `0x18`/`0x1C`
naming a page past the end of the file ([page-05 §9.1](page-05-usage-maps.md)), and a read of a row whose
relocation pointer names a page the file does not hold ([page-01](page-01-data-and-rows.md), *Relocated
rows*). Either way every later open fails with *"Unrecognized database format"*.

#### The slot is a little-endian commit counter (verified)

Above those low reserved values, a slot is **one 16-bit little-endian counter of that user's committed
writes** — not an enumerated state. Slot 1 (`0xE02`, the first shared user) across a sequence of
statements on one ACE connection:

| | slot 1 | as LE16 |
| --- | --- | --- |
| baseline | `D2 02` | 722 |
| after `SELECT` | `D2 02` | 722 — **reads never move it** |
| after `CREATE TABLE` | `D3 02` | 723 |
| after 3 × `INSERT` | `D5 02` | 725 |
| after `UPDATE`, after `DELETE` | `D6 02`, `D7 02` | 726, 727 |
| after `CREATE INDEX` | `D9 02` | 729 |
| +40 inserts | `01 03` | 769 — exactly +40 |
| +240 more | `F1 03` | 1009 — exactly +240 |

Four properties follow:

- **The two bytes are one value.** Driving the low byte past `0xFF` carries into the high byte —
  `0x03F1` + 16 = `0x0401` — which independent bytes would not do. It also explains why a well-used file
  shows a high byte of `02`/`03`/`04` rather than the `01` of an untouched slot: the low byte has wrapped
  that many times.
- **The idle `00 01` is that counter's start value**, 256 — not a magic constant. It sits just above the
  reserved `00 00`/`01 00` status codes, and a freshly compacted file starts there (below).
- **The on-disk value lags the last write by one.** A statement's increment is not flushed until the *next*
  write, or until the connection closes (which lands the pending one plus its own). So a burst of *n* inserts
  reads as *n−1* until something follows it. The increment is stored by a batch's closing slot write, and an
  autocommit statement's batch goes out with its deferred page writes — after the statement has returned — or
  when the next statement runs ([locking.md §8.2](locking.md#82-the-waiting-batch)).
- **Every committed write costs exactly one**, DDL included. The lag makes this easy to misread: in the
  sequence above `CREATE INDEX` appears to move it by 2 and the first `INSERT` by 0, but the whole
  seven-statement sequence is 722 → 729, exactly +7. The same five inserts with and without a
  `CREATE INDEX` differ by one.

**Which slot, and the tie to the lock file (measured: ACE 16, two users).** A user writes **only its own** 2-byte
slot: `0xE00 + 2n` when it is shared user *n*, `0xE00` when it holds the file exclusively. Each shared user
writes none but its own slot. The number *n* is the user's number in the lock file — its 64-byte record sits at
`(n − 1) × 64` and its user locks are the bytes `n` and `n − 1` of groups 0 and 1 of lock region 1 — so the table
and the lock file are indexed by one number ([locking.md](locking.md)). An exclusive holder creates no lock file
and takes no lock.

**When the slot is written (measured: ACE 16).** A batch of page writes reaches the
file in one of two shapes, by how many *existing* pages it holds:

- **one existing page:** the page, then the slot (counter + 1) — `00 00` never appears;
- **two or more existing pages:** the slot (`00 00`), the pages, the slot (counter + 1).

So the slot reads `00 00` for exactly as long as a multi-page batch's pages are being written — the white paper's
"mid-write to disk" state. **New** pages — taken from the free pages or a reserved run, past the end of the file
or inside it — are written first: a 1-byte write at the last byte of the highest new page, then the new pages in
full, before that leading slot write (`00 00`). Every batch **ends with a
slot write** storing the user's commit counter plus one, and the batch's page locks are released after it. This
holds for a lone statement, an explicit transaction's commit (two or more existing pages: `00 00`, pages,
counter + 1) and the final writes at close (a one-page batch: counter + 1 only). The counter rises by exactly one
per batch, and from `FF FF` goes to `00 01`; the other users' slots and slot 0 are untouched. The counter is the
user's own, read from its slot as it connects and kept in memory from then on. An exclusive holder writes slot 0
by the same rules ([locking.md §8.1](locking.md#81-commit-slots-and-batches)).

**A failed statement** moves the slot only by the batches it still writes (measured: ACE 16): none for an
`UPDATE` refused at its first row; one, after the statement has returned, for a multi-row `UPDATE` refused at a
later row — the rows before it, which ACE keeps; one for a refused `INSERT`'s AutoNumber, written before the
statement returns, and one more after it when the row was refused at a unique index. The cases are in
[locking.md §8.5](locking.md#85-a-failed-statement).

**The poll.** A shared user reads the whole 512-byte table every 5 seconds from its connect, idle or inside a
statement, and compares every slot but its own with what it last read there: one that moved drops its page cache
(measured, [locking.md §9.1](locking.md#91-the-poll)).

**Reopening does not reset it; compacting does.** The counter carries straight across a close and reopen. A
DAO `CompactDatabase` writes a whole new file and its slot 1 starts at **256**, the idle value, then counts
normally from there.

**LibRed** writes its own slot with the same rule — slot *n* as shared user *n*, slot 0 holding the file
exclusively, none when it is neither. A write of page 0 itself is the whole page, as ACE's is (verified, ACE
16: a format-version raise writes all 4,096 bytes); LibRed takes the table from the file as it writes, so every
other user's slot stays as the file had it. A registered LibRed user reads the table every 5 seconds from its open, as ACE's does, and
drops its cached pages when a slot other than its own has moved ([locking.md §9.1](locking.md#91-the-poll)).
After `FF FF` it goes on from `00 01`, as ACE does.

mdbtools does not document this region. The Microsoft **LDBView** utility (Jet 2/3 only) shows `1` for every
unregistered slot — matching the idle `00 01`.

> **Creation must seed this.** A freshly created file has no users, so every slot must be the neutral
> `00 01`, **not** zero — an all-zero table reads as "every user is mid-write," which Access rejects as
> corrupt. `DatabaseDefinitionPage.Build` fills `0xE00`–`0xFFF` with the repeating `00 01`.

### 2.3 Creation date ⇄ security-SID coupling (verified)

Access opens the **workgroup file** (`System.mdw`, in `%AppData%\Microsoft\Access`) *before* the database and
authenticates the current user against it. `System.mdw` is itself a Jet 4 DB (identifier `"Jet System DB"`,
version byte `0x01`) with **legacy Jet RC4 page encryption** (§2.4); LibRed reads it directly. Its
`MSysAccounts`/`MSysGroups` hold the **default-workgroup account SIDs**, which LibRed decodes to exactly the
values Access shows in the `SID` column:

| Account | kind | SID |
|---|---|---|
| `admin` | user | `03-01` |
| `Users` | group | `02-01` |
| `Engine` | — | `02-03` |
| `Creator` | — | `02-04` |
| `Admins` | group | `01-DB-87-93-20-81-4F-AB-38-…` (102 bytes) |

These short SIDs are the well-known Access defaults (identical on every stock install — which is why a captured
SID cluster opens cross-PC). In a database, **Engine** owns the system tables and the DAO containers; the
**admin** user owns the objects it creates and `MSysDb`, and holds the read grants on the system tables; the
**Users** group is the full-rights grantee; and **Creator** stands, in a container's inheritable grant, for
whoever creates an object there. Any other account of the workgroup — `Admins`, or a user or group added to
it — appears under its own `MSysAccounts` SID in the same way.

**An on-disk SID in `MSysACEs.SID` / `MSysObjects.Owner` is the account's SID XOR a per-file RC4 keystream**,
from its first byte, whatever its length (verified, short and 102-byte alike: every owner and grantee decodes to
its workgroup's `MSysAccounts` entry exactly). Every SID in a file shares the one keystream, so against the short SIDs it reads
as a **2-byte mask**. E.g. with mask `25-CC`: `Users 02-01 ^ 25-CC = 27-CD` (full grantee), `admin 03-01 ^ 25-CC
= 26-CD` (owner, read grantee), `Engine 02-03 ^ 25-CC = 27-CF` (system-object owner), `Creator 02-04 ^ 25-CC =
27-C8` (inheritable container grant).

**102-byte SIDs** use the same keystream over their full length. The default workgroup's `Admins` group
(`01-DB-87-93-…`) is the usual one; another workgroup's account appears in a file used under that workgroup,
beside the default one.

**The mask is recoverable from the file, even though it is stored nowhere (verified).** `MSysObjects` is owned
by the `Engine` account (`02-03`) in every file, so `mask = MSysObjects.Owner ^ 02-03`, and every other short
account follows from it: an owner of `680E` gives mask `6A-0D`, under which `690C` / `680C` / `6809`
are `admin` / `Users` / `Creator`. That is how a writer adding an object to a file it did not create gets the
SIDs right ([system-catalog §11](system-catalog.md)). The whole keystream also follows from page 0 alone, by the
derivation below — and only page 0 is sure to: after a key change Access can leave `MSysObjects`' own owner
un-re-masked (below), so its row then gives the old mask. LibRed takes every SID from page 0.

The keystream is **bound to the exact millisecond-precise creation-date `double`** at `0x72`: a file with
self-consistent SIDs but a *different* creation date is rejected with *"Record(s) cannot be read; no read
permission on 'MSysObjects'/'MSysACEs'"* (Jet 3112). The date and the SIDs move together: replacing both with
another file's opens clean, and replacing either alone fails. Dates within the same second give unrelated keystreams.

#### Deriving the RC4 key (verified)

The key is folded from the **decoded header**, not from the date alone. The same algorithm is in
[Jackcess Encrypt's `JetPasswordHandler.createSidKey`](https://github.com/jahlborn/jackcessencrypt/blob/master/src/main/java/com/healthmarketscience/jackcess/crypt/impl/JetPasswordHandler.java),
with the region preparation in
[`BaseCryptCodecHandler.readPasswordRegion`](https://github.com/jahlborn/jackcessencrypt/blob/master/src/main/java/com/healthmarketscience/jackcess/crypt/impl/BaseCryptCodecHandler.java).
It holds for Jet 4 `.mdb` and ACE `.accdb` files alike (verified): the page-0 header it reads is the Jet 4
family's, shared by both.

1. Remove the fixed header mask (§2.1), yielding decoded page bytes `H`.
2. Copy **80 bytes** `H[0x42..0x92)` into `R`: the 40-byte password field **and 40 bytes after it**.
3. Remove the additional password mask from **only `R[0..40)`**: XOR with the repeating four
   little-endian bytes of `(int)LEDouble(H[0x72..0x7A))`. Do not apply it to the second half.
4. Seed a 32-bit unsigned accumulator with `LE32(H[0x72..0x76))`: the **low four raw bytes of the
   creation-date double**, not its integer day count.
5. For `i = 0..39`, fold `K ^= (uint)R[2*i] << (i % 24)`.
6. Encode `K` as **four little-endian bytes**, use those as a standard RC4 key, and generate the
   keystream from byte zero. Each SID starts at byte zero again, irrespective of its length.

The unusual part is step 5: it reads every **even byte of an 80-byte region**, not every byte of the
40-byte password field. Thus it also folds bytes from the engine build, collation, creation date and
following header area. For an empty password the first 40 prepared bytes are zero, but the second half
still contributes, so neither half of the date is itself the RC4 key.

For date bits `0x40E68F1E8943D217` the fold produces key **`0x8163D5CE`**, encoded
**`CE D5 63 81`**, whose RC4 stream begins **`25 CC`**: an `MSysObjects` owner of `27 CF` is Engine `02 03`.

**A change of key re-masks every stored SID (verified).** Each SID — short and 102-byte alike — becomes
`stored XOR oldStream XOR newStream` over its whole length, which needs no knowledge of its plaintext.
Setting or removing the legacy database password changes the 40-byte field the fold reads, so it changes the
key, and Access's own password change (DAO `NewPassword`) re-masks exactly so — every SID in
`MSysObjects.Owner` and `MSysACEs.SID`, the 102-byte ones over their full length. An `.accdb`'s whole-file
encryption changes the same field (it carries the database key's low byte, §2), so Access re-masks there
too; but there it can leave some `MSysObjects.Owner` values — the system tables' among them — un-re-masked,
so in an Access-encrypted `.accdb` an owner need not decode to any account. LibRed re-masks every SID.

**Creation.** A new database is dated when it is created. Its page 0 is built complete first — creation
timestamp, collation, empty password field — and its SIDs are the default workgroup's XOR the stream that
header gives. Nothing the fold reads may change after the SIDs are derived. Creating a database under any other
workgroup is unverified.

Opening a file through ACE's OLE DB provider is **not** a check of its SIDs: it also opens a file whose SIDs
belong to a different date. LibRed's SIDs agree byte for byte with those Access itself writes, and Access
desktop's own permission-sensitive open accepts a LibRed-created database, its system tables, table definitions
and rows (verified).

### 2.4 Legacy Jet 3/4 RC4 page encryption (verified)

The pre-ACE engine-level encryption (used by *encoded* `.mdb` files and *always* by the `.mdw`
workgroup file, which is why its account/password data isn't readable in a hex editor). The 4-byte **database
key** at page-0 `0x3E` is the whole secret — there is **no password or key derivation** (unlike ACE Agile,
§2.6 below). Every page **except page 0** is RC4-encrypted with a per-page key of

```
key = LE32(pageNumber XOR databaseKey)
```

and the page bytes are the RC4 keystream XOR'd over the plaintext. This is the same per-page key mixing ACE
Agile uses (`LE32(pageNumber XOR databaseKey)`), just feeding RC4 directly instead of deriving an AES IV.
The page-number mixing is XOR, not ADD (verified). Implemented as `LibRed.Crypto.JetLegacyEncryption`;
`PageChannel` selects it for non-ACE (`!IsAccdb`) files with a nonzero database key.

**Creating/removing the encoding (implemented).** `DatabaseEncryption.SetJetEncoding` picks a fresh random
`0x3E` key, writes it (header-masked), and RC4s every page `1..n`; `RemoveJetEncoding` decrypts and clears
the key (RC4 is symmetric, so this reuses the read codec). This is the "Encode Database" feature and is
**completely independent of the database password** (§2, the `0x42` field): legacy Jet4 stores the encoding key
plainly at `0x3E` — it is *not* password-derived (verified: an encoded file carries a nonzero `0x3E` key and an
*empty* password; MSISAM/Money's password-derived key is a different format). A file may carry both — encoding
scrambles the pages, the password gates opening — and the `0x42` field lives on page 0 which is never
page-encrypted, so the two don't interact: the password field survives encoding unchanged (verified). Jet 3 (`version byte 0x14 == 0`,
2048-byte pages) is rejected — unsupported.

**Combined encode + password (verified vs Access):** the RC4 page encoding is the same as on a file without a
password, and the `0x42` password field is byte-identical to the same password on an unencoded file. The encoding key
is opaque per file, read straight from `0x3E`. Setting a password on an already-encoded file is identical to on
a plain file, since `0x42` is on the never-encrypted page 0. Access's "Encode Database" **also compacts** (adding
a password does not), so a byte-for-byte reproduction from an un-compacted source isn't achievable — LibRed's
`SetJetEncoding` is a pure RC4 re-encode, a valid encoding without the compact.

> **Setting, changing or clearing a password takes the file exclusively (verified).** ACE refuses
> `ALTER DATABASE PASSWORD` on a shared connection even when nobody else is attached — *"Cannot change
> password on a shared open database."* — so the requirement is on the writer's own open mode, not merely on
> the absence of other users. Opened exclusively while another user is attached, the **open itself** fails,
> naming the user and machine holding it, which it reads from the `.laccdb` (§2.2). Exclusive and alone, the
> change is accepted and the file then opens only with the password. The same holds for clearing it. A writer
> may therefore treat these operations as single-user by construction: take the file exclusively or refuse.

### 2.5 Office "Standard"/CryptoAPI page encryption (verified)

> **Why RC4 (background).** Access 2007 encrypts at **page level but writes at record level** (record-level
> locking rewrites a single record, not the whole 4096-byte page), so it needs a **stream cipher** (encrypts
> byte-by-byte). Block ciphers (AES) can't do
> partial-page writes, and RC4 is the only stream cipher in the standard Windows CSPs — hence Access 2007 is
> RC4-only. **Access 2010's AES works only by forcibly disabling record-level locking**, and that path is Agile
> (XML descriptor), *not* this binary AES-"Standard" descriptor. The default is Base provider / **RC4-40 / SHA-1**;
> the Base provider caps at RC4-56, Enhanced providers reach RC4-128. A file keeps its own provider+algorithm
> regardless of the registry `DefaultEncryption` CSP, and opens wherever that CSP is installed (the Enhanced RSA/AES
> and Enhanced v1.0 CSPs are universal on modern Windows — "effectively the same algorithm, different package").

The pre-Agile `.accdb` encryption, carried by a **binary** `EncryptionInfo` header (version x.2, no XML) rather
than the Agile XML — covering **RC4-CryptoAPI** and an **AES "non-standard"** variant. `LibRed.Crypto.
OfficeStandardEncryption`; `PageChannel` selects it for an ACE file when no Agile descriptor is present.
Algorithm (verified):

The **hashing algorithm is parameterised by the header `AlgIDHash` field** (offset `h+12`), *not* fixed to SHA-1:
Access and third-party tools let the encryptor pick it independently of the cipher. Verified values: `0x8003`
MD5, `0x8004` SHA-1, `0x800c` SHA-256, `0x800d` SHA-384, `0x800e` SHA-512 (MD2 `0x8001` / MD4 `0x8002` have no managed implementation → unsupported). The same
algorithm is used for `baseHash`, the per-block `H`, and the AES `0x36`/`0x5C` expansion. Let `hash = f(AlgIDHash)`:

- `baseHash = hash(salt ‖ UTF16LE(password))`.
- per-block key: `iterHash = iterate(baseHash, N)` where `N` = **0** for RC4-CryptoAPI and the AES non-standard
  variant, **50000** for ECMA-standard AES (`iterate` folds `hash(LE32(i) ‖ H)`); `H = hash(iterHash ‖ block)`.
- **key derivation (CryptDeriveKey): RC4 truncates; AES is one of two forms, tried both, verifier selects.**
  - RC4 always uses the plainly truncated hash: `key = H[:keyLen]`.
  - AES is *either* the truncated hash `H[:keyLen]` *or* the `0x36`/`0x5C` expansion
    `key = (hash(0x36pad⊕H) ‖ hash(0x5Cpad⊕H))[:keyLen]`. **The choice does NOT follow a clean keyLen-vs-hashLen
    rule** — verified counterexamples: AES-128 from MD5 (16==16) *expands*, yet AES-256 from SHA-256 (32==32)
    *truncates*; AES-256 from SHA-1/MD5 expands, from SHA-384/512 truncates. LibRed tries both and keeps whichever
    authenticates the verifier (a wrong derivation matching the verifier is cryptographically infeasible). The
    expansion pad buffer is a **fixed 64 bytes for every hash** (not HMAC — SHA-384/512 do *not* use a 128-byte block).
- **`KeySize` (header `h+16`) of `0` means "the algorithm default"** — the descriptor doesn't spell the length out.
  LibRed resolves it by trying the standard defaults (RC4 → 40 or 128 bits; AES → 128/192/256) and keeping
  whichever authenticates the verifier. **RC4 keys shorter than 128 bits are zero-padded to 16 bytes** by the base
  CryptoAPI provider (verified: RC4-40 and RC4-120 both pad to 16); this is also tried as a candidate.
- verifier block = `LE32(0)`; per-page block = `LE32(pageNumber) XOR databaseKey` (the `0x3E` key) — the same
  page mixing as Agile/legacy.
- cipher: RC4 (re-keyed per page; the verifier + verifier-hash decrypt as one continuous stream) or **AES-ECB**.

The applicable `(key length, RC4 pad, AES iteration count)` is decided by whichever authenticates the verifier.
Verified across **RC4 and AES-128/192/256 × MD5/SHA-1/SHA-256/SHA-384/SHA-512 × `KeySize=0`**; unsupported
ciphers and hashes are rejected cleanly.

> **LibRed reads more than Access opens.** Verified: **AES-128/AES-256 with MD5 or SHA-512 hashing**
> authenticate and decode correctly in LibRed, but **Access refuses them** ("your encryption settings are not valid — reinstall Microsoft Access"). Those files *are* validly
> encrypted; Access's open path just whitelists cipher/hash combinations. Genuinely unsupported by both (LibRed
> throws a clean `NotSupportedException`, never mis-reads ciphertext as plaintext): **3DES-168** (`0x6603`),
> **3DES-112** (`0x6609`), **DES** (`0x6601`), **RC2** (`0x6602`), and **MD2 hashing** (`0x8001`, no managed impl).
> These are weak legacy algorithms — deliberately not implemented.
>
> **What a stock Access install opens (observed).** The `EncryptionEnhancer` add-in is required **only for the
> block ciphers** (AES/DES/3DES/RC2) — **RC4 always opens natively**:
> - **RC4, every key length (40–128) and every hash (MD2/MD4/MD5/SHA-1/SHA-256/384/512): opens with no add-in**
>   (verified). The descriptor may name the Enhanced RSA/AES *provider* (for >56-bit or SHA-2), but that CSP
>   ships with Windows, so Access reads it fine.
> - **AES/DES/3DES/RC2 (binary "Standard" descriptor): require the withdrawn EncryptionEnhancer COM add-in** to open
>   in Access. These are **validly encrypted** — a plain Access install refusing them (returning "incorrect
>   password" / "settings not valid") is a **deliberate guard**, not a validity failure: the add-in made Access
>   reject block-cipher files unless the add-in is present, precisely so Access can't corrupt them by writing
>   partial pages under record-level locking (block ciphers need whole-page writes). The add-in forced page-level
>   locking on; **Access 2010 does the same thing natively** for block ciphers — and that path is Agile, not this
>   binary AES-Standard descriptor.
>
> So vs LibRed: **LibRed reads the AES-Standard files that need the add-in** (128/192/256 × MD5/SHA-1/256/384/512) —
> effectively a modern, cross-platform equivalent of that (WOW64-incompatible, withdrawn) add-in. And because LibRed
> always writes whole 4096-byte pages (`EncryptPage`/`WritePage` are page-at-a-time), it has none of the
> record-level-locking corruption risk, so it can safely **read and write** these files. The only files LibRed does
> **not** read that Access opens are
> **RC4 + MD2/MD4** (`AlgIDHash 0x8001/0x8002`): .NET has no MD2/MD4, so those throw `NotSupported`. Implementing
> the two hashes would close the gap; **deferred** as 1980s hashes unlikely in any real database. (Modern Access
> AES is Agile, not this binary AES-Standard descriptor — a separate codec.)

An encrypted file (`databaseKey != 0`) whose descriptor no codec recognises fails with a clear
`NotSupportedException` in `PageChannel.Open` instead of decoding ciphertext as plaintext.
Remaining unsupported: **Jet 3** (Access 97) encryption, which also needs Jet 3 format support (2048-byte pages).

**Descriptor placement + the encryption signal (verified).** For a binary-descriptor ACE file the
`EncryptionInfo` sits at a **fixed page-0 offset `0x29B`**, immediately preceded by a **2-byte blob length at
`0x299`**. That length is **Access's "is this file encrypted?" signal**: on open Access reads `len@0x299` and, if
nonzero, parses `len` bytes of `EncryptionInfo` at `0x29B`; if **zero it treats the file as unencrypted** — even
with a nonzero `0x3E` key and a valid descriptor present. Verified: the length equals the exact blob size, and a
file with the key + descriptor but `len@0x299 = 0` makes Access read ciphertext as plaintext and offer to
"recover"; writing the length makes it prompt for the password and open. LibRed likewise treats the length as
authoritative: binary or XML content outside the declared frame is ignored, and a frame extending beyond page 0
is rejected as malformed.
The Agile XML descriptor uses the same `len@0x299` + blob-at-`0x29B` framing.

> **Creating encryption from scratch (implemented — Office Standard).** `LibRed.Crypto.DatabaseEncryption`
> (`SetPassword`/`RemovePassword`/`ChangePassword`, scheme via `AccessEncryption`) encrypts a plaintext `.accdb`
> with no Access/COM: generate a random `0x3E` key + salt + verifier, build the `EncryptionInfo` **byte-for-byte
> as Access writes it** (`EncryptionHeader` incl. `ProviderType` + the CSP-name string — AES `"Microsoft Enhanced
> RSA and AES Cryptographic Provider"`/RC4 `"Microsoft Base Cryptographic Provider v1.0"`), write the `0x299`
> length signal, and encrypt every page. **Verified: AES-256, RC4-40, and Agile files created this way open in
> the Access desktop GUI with the password.** For **Agile**, the same path emits the XML descriptor (version 4.4
> prefix `04 00 04 00 40 00 00 00` + UTF-8 XML) with a random data key wrapped via the 100000-spin SHA-512 KDF —
> Access's `.accdb` Agile has **no `<dataIntegrity>` element** (verified), so
> none is emitted. `ChangePassword` = decrypt + re-encrypt. **Jet 3 remains unimplemented.** Legacy Jet is
> implemented, but under its own names rather than through `SetPassword`: an `.mdb` has two independent
> mechanisms — the database password at `0x42` (`SetJetPassword`/`RemoveJetPassword`) and RC4 page encoding
> keyed by `0x3E` (`SetJetEncoding`/`RemoveJetEncoding`) — so the single `AccessEncryption.LegacyJet` scheme
> cannot say which is meant, and directs the caller to the pair.
>
> **RC4 key length + hash are caller-selectable** via `DatabaseEncryption.SetPasswordRc4(database, password, keyBits =
> 40, hash = StandardHash.Sha1)` / `ChangePasswordRc4` — `keyBits` 40–128 (multiple of 8), `hash` ∈ MD5/SHA-1/
> SHA-256/384/512 (`StandardHash` enum; MD2/MD4 excluded, no managed impl). The descriptor's `ProviderType`/CSP
> name follows the CryptoAPI split: Base provider for RC4 ≤56-bit with MD5/SHA-1, else Enhanced RSA/AES. RC4 always
> uses the truncated hash (no `0x36/0x5C` expansion) and only the 40-bit case zero-pads to 128. `keyBits == 40`,
> `Sha1` reproduces the byte-identical Access-2007-default RC4-40 descriptor. **Every RC4 combo produced this way
> opens natively in Access** — no add-in needed (the add-in is only for the block ciphers).

> **Writing to an existing encrypted database (implemented).** `IPageCodec.EncryptPage` is the inverse of
> `DecryptPage`, so `PageChannel.WritePage` encrypts each page on the way to disk (page 0 stays clear) while the
> page cache holds plaintext — a symmetric mirror of the read path. RC4 is self-inverse; AES flips CBC/ECB
> decrypt→encrypt (verified for all four schemes: legacy RC4, Standard RC4, Standard AES-ECB, Agile AES-CBC).
> *Creating* a new encrypted database from scratch is also
> implemented — see the "Creating encryption from scratch" note above (§2.5) and §2.6 for Agile.

### 2.6 ACE Agile page encryption (verified)

Access 2010+ "Set Database Password" on an `.accdb` uses **Office Agile encryption** (MS-OFFCRYPTO §2.3.4): an
`EncryptionInfo` **XML** descriptor sits in the clear in page 0 (framed by `len@0x299` and the blob at `0x29B`), carrying the AES-256-CBC
+ SHA-512 parameters, salts, and the password verifier. `LibRed.Crypto.AgileEncryption` derives the data key from
the password (SHA-512 KDF, 100 000-spin), validates the verifier (wrong password → `UnauthorizedAccessException`),
then decrypts each data page. **Access's one deviation from stock Agile:** the per-page IV block key is
`LE32(pageNumber) XOR databaseKey` (the 4-byte key at `0x3E`), so `IV = SHA512(keyDataSalt ‖ blockKey)[:blockSize]`
and the page is `AES-256-CBC(dataKey, IV)`. Page 0 is never page-encrypted. Decrypted pages match the
unencrypted original (verified).

LibRed supports the exact profile Access writes (verified):
AES-256-CBC, SHA-512, 16-byte salts/blocks, and `spinCount=100000`. These cleartext dimensions are validated
before allocation, KDF work, or AES setup; the encrypted verifier/key fields must be exactly 16/64/32 bytes.
The reader also cross-checks redundant `saltSize`/`hashSize` attributes and requires `keyData` and `encryptedKey`
to agree. Unsupported or malformed profiles throw `NotSupportedException`, while a structurally valid profile
with the wrong password throws `UnauthorizedAccessException`. XML outside the declared `0x299`/`0x29B`
descriptor frame is ignored. This is the scheme Access 2010+ writes by default; the pre-2010 binary-descriptor
schemes are §2.4/§2.5. Creating Agile encryption from scratch is implemented (§2.5's note).
