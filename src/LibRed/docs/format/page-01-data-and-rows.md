# Data pages (type 0x0101) and the row record

> Part of the [LibRed Jet / ACE file-format reference](README.md). Cross-references use the original **§-numbers**; the [section map](README.md#section-map) says which file each lives in.

## 4. Data page — type `0x0101`

| Offset | Size | Meaning |
| --- | --- | --- |
| `0x00` | 2 | Page type `0x0101` (bytes `01 01`). The whole word is the type — the second byte is not a separate flags field ([README](README.md)) |
| `0x02` | 2 | Free-space count — bytes still free on the page |
| `0x04` | 4 | Owning table's TDEF page — **or** the ASCII marker `LVAL` (`0x4C41564C`) for long-value pages |
| `0x08` | 4 | Jet4-only. **Zero on every page except the FIRST page of a multi-page long-value chain**, where it carries a stamp that must equal the pointing descriptor's own `0x08` — see [long-values](long-values.md). Jet3 has the row count here instead (which is why Jet4's row count sits 4 bytes later). LibRed writes it and checks it. |
| `0x0C` | 2 | Row count on this page. **ACE writes at most 255, whatever the free space** — see the slot-count limit below. |
| `0x0E` | 2×N | Row slot directory: one 2-byte entry per row |

> **A data page holds at most 255 rows — a limit the free space does not express.** An index entry addresses a
> row as `page << 8 | row` ([page-03-04-index-btree.md](page-03-04-index-btree.md) §10.2), so the slot number
> occupies exactly one byte and slots `0..255` are all that can ever be named. The field at `0x0C` is two bytes
> wide and the page has room for far more, so nothing in the page format stops a writer going past it.
>
> Only narrow rows get there: 256 rows fit a 4 KB page once each is under about 14 bytes, which in practice
> means an all-fixed-column table of a few small columns. A writer that trusts free space alone will then
> overfill the page, and the rows still scan back through a slot-walking reader, since a scan never forms a
> pointer — which makes it look harmless. It is not: every row past slot 255 is **unaddressable by any
> index**, its entry aliasing a different row on another page, and **ACE cannot read those rows at all**.
> `RowInserter`'s page placer refuses a page at the format's `MaxRowsPerPage` instead of trusting free space
> alone.
>
> > **ACE reads the full 16-bit count and then caps at 256 slots.** Pages of 400 / 400 / 100 rows read back
> > through ACE as **612** rows, exactly 256 + 256 + 100; a reader taking only the low byte would see
> > `0x90` = 144 and return 388, so the high byte is genuinely parsed — the rows beyond slot 255 are simply
> > dropped, with no error. Overfilling a page loses data to Access on a plain table scan, not merely on an
> > indexed read.
>
> **ACE's own ceiling is 255, one below what the pointer allows** (measured): ACE fills a page to exactly
> 255 rows and then starts another. It is not a space limit; a full page of single-`BYTE`-column rows still
> has **2,297 of its 4,096 bytes free**. ACE also **removes the page from the table's free-pages map** once
> it holds 255 rows, treating it exactly as it treats a full page: not by the insert that brings it to 255,
> after which the page stays in the map, but by the next insert, which finds it full and moves on to a new page
> (verified, each state read after ACE's session closed: 255 single-row inserts leave the page in the map, and
> the 256th, in the same session or a later one, clears it and sets the new page's bit; a 600-row
> `INSERT … SELECT` leaves only its last page there). So a reader must not infer remaining room from free
> space, and must not infer it from free-map membership either.
>
> **The row count really is two bytes, though nothing ACE writes proves it.** ACE never sets the high byte
> at `0x0D` — its own counts never exceed 255 — so ACE-written files alone cannot distinguish a two-byte
> field from a one-byte one. ACE nevertheless reads it as two bytes: pages holding **256** rows read back
> correctly (600 rows across three pages), where a one-byte reader would see `0x00` for those pages and
> report 88.
>
> LibRed's `MaxRowsPerPage` (`Jet4Format`) is therefore **255**, matching ACE rather than the pointer's maximum,
> so every page it writes is a shape Access also produces.

Row slot entry: lower 13 bits (`& 0x1FFF`) = the row's byte offset in the page; `0x8000` =
deleted, `0x4000` = overflow/lookup pointer (not an inline row). Rows are packed from the end
of the page backward, so a slot runs from its offset up to where the previous slot's row began.
**Offsets are therefore non-increasing with slot index**, and the rows stored below a given row are exactly
the *later slots* — an ordering the delete path below depends on.

### Deleting a row reclaims its bytes

ACE closes the gap rather than leaving the row in place: the rows below it slide up, their slot offsets
follow, and the emptied slot becomes a **zero-length tombstone flagged deleted + overflow (`0xC000`) whose
offset is the row's former end**. Slot *indices* never move, which is what keeps index entries and row ids
valid. Three 19-byte rows, deleting each position in turn — free space rises by 19 every time:

| deleted | directory after |
| --- | --- |
| first | `D000 0FED 0FDA` — tombstone at the page end (`0x1000`) |
| middle | `0FED CFED 0FDA` — at the row above's start |
| last | `0FED 0FDA CFDA` — nothing below to move |

Pointing the tombstone at the former end rather than at the page end is what preserves the non-increasing
order, which is what makes it zero-length: its offset equals the preceding slot's. A writer that only sets
the deleted flag and leaves the row where it was never reclaims the space: every delete loses the row's
bytes for good.

The **slot directory** is not reclaimed by either engine: a tombstoned slot is never reused, so a page that
has seen thirteen rows carries thirteen slots whatever is live. Only the row bytes come back.

**The freed bytes are not cleared, so the delete order shows (verified).** The space a delete frees keeps
whatever the slide left in it — the old bytes of the lowest row that moved. A statement deleting several rows
of a page deletes them **in the order it finds them**, lowest slot first; deleting the same rows the other way
round leaves the same live rows and directory but different bytes in the free space.

**A relocated row is reclaimed on both pages.** When a slot carries the overflow flag it holds a 4-byte
forward pointer rather than the row, and the row itself sits on another page flagged deleted (§ relocation
below). Deleting it reclaims the target first and then the pointer: ACE brings the target's page back to a
bare `4080` free and returns the pointer's four bytes to the source page. Reclaiming only the pointer
strands the moved row for ever — for a row that relocated because it grew, that is the whole widened row,
hundreds of bytes against the pointer's four.

> **A record is capped at 4060 bytes**, counting everything in the row itself — the leading count, fixed
> data, variable data, the offset table and the null bitmap — but not the payload of a Memo/OLE column,
> which lives on LVAL pages behind a 12-byte descriptor. Past it ACE refuses the insert with *"Record is
> too large."*
>
> **The cap is ACE's, not the page's.** A page holds 4080 (4096 less the 14-byte header and a 2-byte slot),
> and ACE fills a page with records under the cap to within a few bytes of that, so the 20 bytes are a limit on
> the single record, not space kept on the page. 4060 is a constant in the engine, for adding a record and
> replacing one alike, not derived from the page or the row (verified). It does not depend on the row's shape, it is Jet 4.0's on a Jet 4 `.mdb` as well as ACE's, and it is **the same under page-level and
> row-level locking** (`Jet OLEDB:Database Locking Mode` 0 and 1), as it must be — a limit that moved with the
> connection would make a file written by one client unreadable by another opening it differently (verified). That independence is also what lets LibRed,
> which has no locking mode at all, enforce one constant for every caller.
>
> **A record in the 4061–4080 band is worse than one past it.** It fits the page, so nothing fails at write
> time, but the engine reads no value from it — not even its key — whatever the connection's locking or share
> mode. Reading it, updating it, or deleting it through a `WHERE` that reads a column fails with *"you and
> another user are attempting to change the same data at the same time"*, naming a concurrency problem that
> does not exist; `COUNT(*)` counts it, a `DELETE` with no `WHERE` empties the table with it, and the table's
> other rows are unaffected. A `DELETE` that finds it through an index fails as well on an `.accdb`; on a Jet 4
> `.mdb` it removes the row — under ACE and Jet 4.0 alike — when that index is the table's only one, and fails
> with *"Cannot open database ''"* when another index needs a key from the record (verified). Past 4080 the row does
> not fit the page at all. A writer must therefore enforce 4060 rather than the page geometry; LibRed does so in
> `RowInserter` from `JetFormatBase.MaxRecordSize`, and its reader refuses such a record wherever a value is
> read from it (`RowCodec.Decode`), so it counts and truncates one as the engine does — and refuses the index
> delete on a `.mdb` too.

> **Reader guardrails.** LibRed requires an exact format-sized type-`0x0101` page before either a full
> scan or the O(1) index-seek slot path. The row count may not exceed `MaxRowsPerPage` (255) — stricter than
> ACE, which reads a page of 256 and drops the slots past that (above) — and the declared slot directory must
> fit before the heap; every
> masked row offset must lie between the directory end and page end and must not increase relative to
> the previous slot. Equal offsets remain valid because ALTER/relocation can deliberately leave a
> zero-length deleted+overflow tombstone. Violations are reported as `InvalidDataException` before a
> row span is constructed.

### Relocated rows

A live slot with `0x4000` set **begins with** a 4-byte little-endian forward pointer,
`(targetPage << 8) | targetRow`. The target is a nonempty inline row on a type-`0x0101` page owned by
the same table. Its target slot has `0x8000` (deleted/hidden) set and `0x4000` clear: ordinary scans
skip the hidden physical row, while the original row id and its index entries continue to resolve
through the live source slot. A zero-length slot with both flags set is a tombstone, not a relocation
source. These shapes are verified in both directions: Access opens LibRed's relocations and LibRed reads
Access's.

**The slot is normally exactly 4 bytes wide, but not always.** When ACE relocates a row through
ordinary DML it trims the slot down to the pointer, and LibRed does the same — whatever moved the row:
growing or shrinking text, a repeated re-relocation, a page fragmented by deletes and re-inserts, or an OLE
column going from NULL to a value (measured, on ACE x64 and the ACE 2010 runtime on x86).

**A relocated row goes back to its own slot as soon as it fits there (verified).** An `UPDATE` of the row, and an
`ALTER COLUMN` that lays the rows again, put it back on its source page whenever the new record fits that page, though
it would fit where it lies too: the source slot holds the row again, its `0x4000` clear, and the page it leaves keeps a
zero-length tombstone (`0xC000`) as below. So ACE never leaves a pointer naming a row of its own page. LibRed does the
same, and reads, updates and deletes a row whose pointer does name its own page.

**A relocated row that fits neither page moves again**, and the second move is the first one repeated
rather than a chain: the pointer in the source slot is re-aimed at the row's third home, and the page it is
leaving keeps a **zero-length deleted+overflow tombstone** where the hidden row was, its bytes returned to the
page. There is never a pointer that points at a pointer.

**A relocated row rewritten to fit its own page goes back there (verified).** The source slot takes the row
again, its overflow flag cleared, and the hidden row becomes a zero-length deleted+overflow tombstone, whether
or not other rows share its page. A page that leaves empty is released as a delete's emptied page is — stamped
`0x0109`, taken out of the table's owned and free maps, its global bit set — even when it is the lowest page
the table's free-pages map marks, which a delete keeps. A row still too large for its own page is rewritten
where it moved to. The catalog does the same: a CREATE TABLE whose MSysObjects row outgrew its page while its
properties were written inline brings it back once they move to a property page.

Longer slots exist in real files all the same — e.g. live overflow slots of 45–63 bytes in
`MSysAccessStorage`. Their content is the row **as it was before it moved**, with only the leading 4 bytes
replaced by the pointer:

- discount those 4 bytes and every field lands exactly where the row format puts it — the pointer
  covers the 2-byte column count plus the first 2 bytes of the first column, leaving the remaining
  6 bytes of that column at offset 4;
- the remnant's `Id` / `ParentId` / `Type` / `Name` equal those of the row it forwards to;
- the remnant's null bitmap differs from its target's in exactly one bit, the OLE column `Lv` —
  NULL in the remnant, set in the target — which is what grew the row and forced the move;
- every remnant is shorter than its target.

So the slot kept the previous row's width and was stamped with the pointer rather than trimmed.
**What writes them is not known.** SQL DML does not produce the shape on either ACE version — not even
the OLE-column transition the bytes themselves record; Access's own maintenance of its system tables,
which is not reachable through SQL DML, is unexamined. Readers must therefore take the pointer from the
leading 4 bytes and ignore any remainder rather than requiring a width.

**A pointer to a page the file does not hold is corruption, and ACE treats it as such (verified).** The
source slot still counts as a row — `COUNT(*)` includes it, counting slots without following them — but
any read of the row's data fails with *"Unrecognized database format"*, and ACE sets the reading user's
commit slot to `01 00` ("accessed a corrupted page", [page-00 §2.2](page-00-database.md)), after which
every open of the file fails until it is repaired. This is unlike a page missing from a table's owned-pages
map, which ACE's scan skips silently ([README](README.md)): the owned map only lists where rows may be,
while a relocation pointer asserts that one is there.

LibRed follows relocations through one shared resolver used by scans, index seeks, and raw-row
mutation helpers. It validates that the source begins with a 4-byte pointer, plus the in-file page
number, target row, page owner, and source/target flag shapes before exposing target bytes;
malformed pointers — a missing target page among them — fail with `InvalidDataException`. LibRed does
not set its commit slot to `01 00` on such a read: it writes its slot only around its own page writes
([page-00 §2.2](page-00-database.md)).

## 5. Row record format

```
[ colCount : 2 ]                                ← the TDEF's 0x29 id high-water, NOT the live column count
[ fixed-length column data ... ]
[ variable-length column data ... ]             ┐
[ slack : zeros, usually none ]                 │ (record slack, below)
[ variable-offset table : (numVarCols + 1) × 2 ]│ present ONLY when numVarCols > 0
[ numVarCols : 2 ]                              ┘
[ null bitmap : ceil(colCount / 8) bytes ]      ← the very end of the row
```

- **The variable section (offset table + `numVarCols` field) is OMITTED entirely when the table has never had
  a variable column** — when the TDEF's `0x2B` high-water is 0, not merely when no variable column is live
  today. Dropping the last one leaves `0x2B` where it was, and the trailer is still written at that width
  (verified): `T(A LONG, T TEXT(20))` that has lost `T` writes
  `02 00 | 02000000 | 0600 0600 | 0100 | 01` — `numVarCols` 1, one empty slot. An all-fixed row is just
  `[colCount][fixed][nullBitmap]` — verified vs ACE:
  `T(A,B,C LONG)` + row `(11,22,33)` is **15 bytes** `03 00 | 0B000000 16000000 21000000 | 07`, not 19. The
  fixed-region length is recovered from the schema (column offsets), so the row needs no var-data-start pointer. (A reader keyed on fixed offsets +
  null bitmap decodes both forms; a *writer* must omit the section to be byte-faithful.)

- **Which rows carry the section** is not written in the row; a reader decides it from the row's `colCount`
  *n*, as ACE does (verified). The
  question is how many variable slots had been handed out when the row was written, and each live column's
  descriptor `0x07` (page-02b §3.4) records that for its own id:
  - *n* at the `0x29` high-water — every slot ever handed out, `0x2B`;
  - *n* the id of a live column — that column's `0x07`;
  - *n* a dead id — the nearest live column below it: its `0x07`, plus its own slot if it is variable; none if
    there is no live column below.

  The section is present when that count is above 0. The last case is a guess, and ACE's: a variable column
  dropped from between that live column and *n* is not seen, so a row written while it existed is read as
  having no section, and its trailer as fixed data — a re-lay carries that row's chunk, offsets and `numVar` as
  fixed bytes (verified). A trailer-less row whose dead bytes happen to form a valid trailer is not read as having one —
  ACE does not look at the bytes.

- **How long the fixed region is depends on the writer** (verified vs ACE):
  - an **INSERT** writes the region the live columns reach, `max(offset+length)` — a dead slot left at the end
    by a DROP COLUMN or by a retype to a variable type is not kept for new rows, though older rows carry it;
  - an **UPDATE** writes over the old record: the region is the live one or the row's own, whichever is
    longer, holding the old record's bytes position for position past where the new values land — so a dead
    slot stays, a row predating a fixed ADD COLUMN grows with its old variable data or null bitmap in the new
    slot, and a column set to NULL keeps its old bytes. A dropped variable column's chunk and every dead id's
    bit stay too. Past the end of the old record the bytes are what the statement's **row buffer** holds: ACE
    builds every row one UPDATE rewrites, in the order it reaches them, in one buffer per table, zeroed when the
    statement starts and never cleared — the old record copied in, the new one written over it — so a byte
    there holds the last *updated* record that reached that far, and a row the statement only reads does not
    reach the buffer — so a short row predating a fixed ADD COLUMN can get, in its new slots, the text of a
    longer row updated before it. The order ACE reaches the rows in is the order of the index it scans the table
    by, when the statement reads every row and the table has an index it can scan — an IGNORE NULL index it cannot,
    as it holds no row whose key is Null — so a column set to NULL, or a new column assigned a NULL, holds zeros
    where an ascending index puts the Null keys first and the previous row's value where a descending one puts them
    last; without such an index it is the table's own order (verified, `UPDATE T SET K2 = K` over a table whose
    one index is on `K`; which of several indexes it scans is measured for ALTER COLUMN only, page-02b §3.8);
  - an **ALTER COLUMN** re-lay does the same over the old live region plus the new slot, visiting the rows by the
    scanned index too (page-02b §3.8).

- **Record slack: zero bytes between the variable data and the offset table**, outside every offset — the
  offsets still mark where each value really ends. ACE leaves them in a record written over a longer default
  (verified):
  - an **INSERT** is written over the table's **all-defaults record** — every column's evaluated default, a
    supplied column's included; a Text default cut to the column's width, a BigBinary one whole past it
    (`V BIGBINARY(10) DEFAULT 'abcdefghij'` given `0x01` leaves 19 bytes, which a following 15-byte value takes
    down to 4 — verified); a Memo or OLE default no part of it.
    The statement's values go in **in the order its column list names them** (table order with no list): a value
    shorter than the one it replaces leaves the difference as slack, and a longer one takes slack up before the
    record grows. `T(K, A TEXT DEFAULT 'aaaa', B TEXT DEFAULT 'bbbbbbbb', C TEXT)` given `('x','y','z')` keeps 18
    bytes — A and B leave 6 + 14, C's 2 take back 2 — while `(K, C, B, A)` with the same values keeps 20, because C
    grows first. A value longer than every default keeps none, and so does a table without Text defaults;
  - an **UPDATE** keeps the old record's slack, less what the changed values grow by — unless one of them
    **shrinks**, which compacts the record and leaves none. A shrink never *adds* slack on UPDATE: a row without
    any keeps none.

- **An all-fixed row's fixed region is padded out to a minimum of 2 bytes**, so the shortest record ACE writes
  is 5: `[colCount:2][fixed:2][nullBitmap:1]`. It is a **floor, not an alignment** — `T(A,B,C BYTE)` keeps its
  odd 3-byte region (record 6) — and a row with a **variable trailer is exempt**: a `TEXT`-only table's region
  stays 0 and a `BYTE`+`TEXT` one stays 1. Only regions of 0 or 1 are touched, and the pad is zero bytes
  between the fixed values and the null bitmap. Booleans occupy no fixed bytes (below), so a table of nothing
  but Booleans is the shape with a 0-byte region. Verified vs ACE:

  | table | natural | ACE | record |
  |---|---|---|---|
  | `A YESNO` | 3 | **5** | `01 00 \| 00 00 \| 01` |
  | `A BYTE` | 4 | **5** | `01 00 \| 01 00 \| 01` |
  | `A BYTE, B BYTE` | 5 | 5 | `02 00 \| 01 02 \| 03` |
  | `A BYTE, B BYTE, C BYTE` | 6 | 6 | `03 00 \| 01 02 03 \| 07` |
  | 9 × `YESNO` | 4 | **6** | `09 00 \| 00 00 \| FF 01` |
  | `A TEXT(10)` | 13 | 13 | region 0, unpadded |

  The nine-Boolean row is what distinguishes the rule from a flat minimum *record* length: a 5-byte floor on
  the record would leave it at 5, and ACE writes 6. **The TDEF keeps the true, unpadded fixed-row length** —
  ACE stores 1 for a one-`BYTE` table while writing 5-byte rows into it — so this rounding happens at
  row-write time and is not recoverable from the definition.
  - Matching it is **not cosmetic**. Below 4 bytes **ACE misreads the record**: an all-Boolean table of ≤8
    columns encodes to 3 bytes without the pad, and ACE then reports every Boolean in it **False**, whichever
    engine created the table — the fault is in the record, not the TDEF. A 4-byte record reads back correctly (16 Booleans, 2-byte bitmap), so the reader's cliff is one byte below what
    ACE's writer guarantees. **Why** the floor is 2 rather than 1 is not established.

- **`colCount` is the TDEF's `0x29` column-id high-water, not the live column count** — how many ids the table
  has ever handed out. The two coincide only while ids are contiguous (a fresh table, or after ADD COLUMN,
  which keeps ids contiguous) and **diverge** once an id is dead — a burned id from a type-change ALTER, or a
  DROP COLUMN gap — and then `colCount`, and therefore the null-bitmap width, keeps the bit positions of the
  dead ids. Verified: a 3-column table whose `ALTER COLUMN B DOUBLE` burns B's id 1→3 writes `colCount` **4**,
  and a two-column table whose *highest-id* column is dropped still writes **2** (`02 00 | 02000000 | 01`) —
  the high-water, not the highest live id, which would have given 1. A writer that sizes these by the live
  count writes a bit ACE cannot find for any id ≥ live count → ACE reads that column null.
- **A dead id's bit depends on which route wrote the row** (verified). The **ALTER COLUMN re-lay** carries the
  old row's bit forward unchanged: the retyped column's old id stays **present** where the row held a value
  (`0x0F` above) and **clear** where it was NULL. A row **inserted afterwards** leaves it **clear** (`0x0D` on
  the same table), as do the dropped ids after a `DROP COLUMN` (`01` for a live column 0 with ids 1 and 2
  dropped).
- **The padding past the last column follows the same rule.** The final byte's bits above the highest id are
  carried forward by an UPDATE as they were: a row whose second byte reads `0x65` over its one live column (bit
  0) still reads `0x65` after another column is updated or a memo set to Null (verified). An insert leaves them
  clear. In a byte the row did not have before — an UPDATE or an `ALTER COLUMN` re-lay of a row predating an
  `ADD COLUMN` that crossed a byte boundary — the bitmap is written over the row buffer (above; page-02b §3.8),
  so its bits past the last id are that buffer's byte: stale text of the last updated record to reach that
  position, under the bits the row sets (verified). Rows given a BIT column and all updated: the second reads
  `0x49`, the first row's `H` under its one live bit; with only the second and fourth updated, both read `0x01`.
- **Null bitmap** is indexed by **column id**; a **set bit = the value is present** (non-null).
- **Fixed** column value is at `rowStart + 2 + fixedOffset`, `length` bytes.
  - A **fixed-length text** column (`CHAR`/`NCHAR`, not `TEXT`/`VARCHAR`) fills its whole `length`: the value is
    **space-padded** (UTF-16LE `0x20 0x00`) to the fixed byte width, and reads back padded — verified vs ACE
    (`CHAR(50)` of "Eastern" stores + returns 50 chars, trailing spaces; `TEXT(50)` is variable and stores/
    returns the 7 chars). A fixed-length **binary** column is **zero-padded** to its width.
- **Variable** column value: with `varTableStart = rowEnd − nullBitmapSize − 2 − (numVarCols+1)×2`,
  variable column `j` spans `[offset(numVarCols − j), offset(numVarCols − j − 1))`, where
  `offset(k)` is the little-endian 16-bit value at `varTableStart + k×2`. (The table is stored
  end-first, i.e. ascending column-id order maps to descending table index.)
  - **`j` is the column's VARIABLE INDEX** — descriptor byte `0x07` — **not its position among the table's
    live variable columns**, and **`numVarCols` is the TDEF's `0x2B`**, which is a high-water and not a live
    count. The two coincide only while the index space is contiguous and part company after a `DROP COLUMN`:
    see [page-02a §3.1](page-02a-tdef.md#31-header) for why, which is the same place the matching rules for
    `colCount` and for a fixed column's offset live, together with the table of which writers enforce each. Writing the chunks densely instead
    puts every column after the hole one slot too low, and it is silent — ACE and LibRed's own decoder both
    index by variable index, so the row is written and read back happily by nothing at all. `0x2B` is the
    authority even where it exceeds `max(index) + 1` over the live columns: a row one slot short makes the
    `ALTER COLUMN` re-lay (§3.8) append the retyped column past the end of the row, and **ACE then rejects
    the file** with *"A column Id is incorrect."*
  - A variable **text**/**binary** value must **fit its column's declared width**. Where a fixed column pads or
    truncates, ACE **rejects** an over-long variable one — six characters into a `TEXT(5)`, six bytes into a
    `VARBINARY(5)`, both *"The field is too small to accept the amount of data you attempted to add"* (verified
    vs ACE). The bound is the declared width: **characters** for text (`length / 2`, so `TEXT(5)` is 5) and
    **bytes** for binary. A `WITH COMPRESSION` text value is counted in characters too, although it stores one
    byte per Latin-1 character — ACE refuses a sixth and an eighth character in a compressed `TEXT(5)`
    (verified), so a limit taken from the stored bytes would admit up to 8. `Memo`/`OLE` are exempt — their
    inline form is a long-value descriptor whose size is unrelated to `length`. The bound holds a value the
    statement **writes** — an `INSERT`'s supplied columns, every column an `UPDATE`'s `SET` names (`SET V = V`
    included, though the value does not change), an `ALTER COLUMN`'s retyped one — and not one the row carries: a
    `BIGBINARY` default stored past its width ([page-02c](page-02c-default-values.md)) survives an `UPDATE` of
    another column and an `ALTER COLUMN` of another (verified).
- **Booleans** carry **no data** — the value *is* the null-bitmap bit (set = true). Boolean
  columns are never null, and they occupy **no fixed-region bytes**: their descriptor's fixed
  offset is 0 and the fixed offsets of other columns skip over them. (Verified: a Boolean that
  follows several fixed columns is still `fixed@0`. A writer must therefore *not* advance the fixed offset for a Boolean column.) On **write**, the value
  reaches the encoder as a bool *or* a number (a `bit` column is commonly inserted as `1`/`-1`/`0`
  or defaulted from `"0"`), so LibRed coerces it as an SQL statement stores it: **the number rounded half to
  even, not 0, sets the bit** ([data-types.md](data-types.md)). DAO's object model sets it for any non-zero number
  without rounding, 0.4 and 0.5 included (verified, ACE 2010 and Microsoft 365).
- Variable offsets are **always 2 bytes** in Jet 4 / ACE, at any row size. There is **no
  jump table** (that is a Jet 3 construct for its 1-byte offsets).

> **Row-reader guardrails.** LibRed bounds the null bitmap and optional variable trailer before reading
> them. The offset table must fit the row, entry 0 (the variable-data end) must not pass the table start,
> and its end-first offsets must remain within the row and be non-increasing. LibRed permits unused bytes
> between entry 0 and the table itself — the record slack ACE leaves (§5, *Record slack*). A requested variable slot must exist. Fixed values must fit the derived fixed region, and fixed-width scalar codecs require the
> exact widths in §6. A column id beyond an older row's stored `colCount` is absent/null—this preserves
> ADD COLUMN behavior—and the variable trailer is considered present by the `colCount` rule above. This also
> preserves the verified all-fixed form that omits the trailer entirely. Structural violations are reported as
> `InvalidDataException`.

## Writing — inserting a row

Placing an encoded row record (§5) into a data page's heap:

> **Inserting a row** (verified — Access reads the result): place the record at
> `lowestRowOffset − recordLength` (just below the current lowest row, or `pageSize − recordLength`
> on an empty page), append its offset as a new slot at `0x0E + rowCount×2`, increment the row
> count (`0x0C`), and decrease free space (`0x02`) by `recordLength + 2` (record bytes plus the
> slot entry). The new row's **row id** is `(thisPage, oldRowCount)`. The encoded record's fixed region is
> the one the live columns reach (§5) — not one read off an existing row, which can be longer.
> A row is found by **table scan** as soon as it is in the heap, but an **indexed lookup** (and
> Access's PK seek) misses it until it is also added to every index B-tree (§10.4).
