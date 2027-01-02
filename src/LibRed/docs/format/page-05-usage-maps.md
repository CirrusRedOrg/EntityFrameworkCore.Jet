# Usage maps and page allocation

> Part of the [LibRed Jet / ACE file-format reference](README.md). Cross-references use the original **§-numbers**; the [section map](README.md#section-map) says which file each lives in.

## 9. Usage maps

Each table has an *owned-pages* usage map, referenced from TDEF `0x37` (1-byte row + 3-byte
page) pointing at a row on a data page. The first byte of that row is the map type.

**Inline map (type `0x00`):**

| Offset | Size | Meaning |
| --- | --- | --- |
| `0x00` | 1 | Type `0x00` |
| `0x01` | 4 | Start page |
| `0x05` | … | Bitmap; bit `i` ⇒ page `startPage + i` is owned |

**Reference map (type `0x01`, for very large tables):** the row is a list of 4-byte pointers
to dedicated **bitmap pages** (page type `0x0105`). Pointer `k` (zero ⇒ none) points at a bitmap page
covering the page range starting at `k × (pageSize − 4) × 8`; on a bitmap page the bitmap data
begins at **offset 4**.

| Offset | Size | Meaning |
| --- | --- | --- |
| `0x00` | 1 | Type `0x01` |
| `0x01` | 4 × 17 | Bitmap-page pointers, little-endian; `0` ⇒ that page range owns nothing |

The record is exactly **69 bytes** (`1 + 17 × 4`). Seventeen slots is not arbitrary: each bitmap page
covers `(4096 − 4) × 8 = 32,736` pages ≈ 134 MB, so 17 slots span ≈ 2.28 GB — just past Jet's 2 GB
file ceiling. A bitmap page's header is the page type `0x0105` (bytes `05 01`) then two bytes ACE writes as
zero when it creates the page and never reads or rewrites (verified); the bitmap starts at offset 4.
Bitmap pages are allocated **lazily**, only when a bit in their range is first set, and are *not*
themselves marked as owned by the table.

LibRed treats this geometry as mandatory on read: a type-`0x01` record must be exactly 69 bytes,
each nonzero pointer must be within the physical file, and its target must carry the bitmap page type `0x0105`.
This validation happens before any bitmap is expanded into page numbers, so appended pointer-shaped bytes or
pointers to ordinary data pages cannot become ownership data.

> Example (verified vs ACE): an owned map record
> `01 017D0000 E17F0000 00…` — type `0x01`, slot 0 → page 32,001, slot 1 → page 32,737, remaining
> 15 slots zero, record length 69. Bitmap page 32,737's first bitmap byte is `0xFC`: pages 32,736 and
> 32,737 clear (32,737 *is* the bitmap page), 32,738–32,743 set.

> The usage map is authoritative: a brute-force owner-scan can over-count, because deleted/
> orphaned pages can retain a stale owner stamp that the map correctly omits.

### 9.0a Which row each map takes

A table's maps share one **primary usage-map page**, one map per row. Rows `0` and `1` are the table's own
owned and free maps. The rest belong to its indexes (one row each, the index's own pages map, named from its
data block at `+0x22`) and to its long-value columns (two rows each, owned then free, named from the
§3.3.2 list) — and **which row each takes follows the order the `CREATE TABLE` statement declares them**, not
the table's shape:

- a long-value column claims its two rows where its **column** is written;
- an index claims its row where its **constraint** is written — at its column for an inline
  `PRIMARY KEY` / `UNIQUE` / `REFERENCES`, or at the constraint itself for a table-level `CONSTRAINT` clause;
- where the two fall at the same point — an inline constraint, or a table-level one written immediately after
  a column — the **constraint** takes the earlier row.

So the same table written two ways lays out differently, and an index's row cannot be derived from the table:

```
CREATE TABLE T (Id LONG CONSTRAINT pk PRIMARY KEY, M MEMO)     pk row 2,  M rows 3/4
CREATE TABLE T (Id LONG, M MEMO, CONSTRAINT pk PRIMARY KEY (Id))    M rows 2/3,  pk row 4
CREATE TABLE T (M MEMO, A LONG CONSTRAINT u UNIQUE, N MEMO)    M rows 2/3, u row 4, N rows 5/6
```

Index **data blocks** are numbered in the same declaration order (verified): primary key, unique and foreign
key alike take the next ordinal where their constraint is written, not in a fixed order by kind. So among the
indexes, a data-block ordinal and a map row run in the same order.

Once the primary page is full the remaining long-value columns spill to a page of their own (owned = row 0,
free = row 1); an index's map spills the same way rather than being squeezed in.

> **LibRed write behaviour (multi-page growth on insert).** When an insert finds no owned data page
> with room, LibRed allocates a new page (via the global map, §9.1), initialises it as an empty data
> page owned by the table, sets its **owned** bit, and moves the **free** marker to it — but only when the
> record it was taken for leaves room for a second as large (free space after it ≥ the record plus its
> directory entry); a page its first row more than half fills is never marked free at all (verified: a first
> row of 2019 bytes leaves 2061 and the page is marked, one of 2059 leaves 2021 and it is not; whether the
> edge counts the 2-byte directory entry is not established, and LibRed counts it, as its fit test does). Verified:
> Access reads a table LibRed spilled across many data pages and can still insert into it.
> - **Free-pages map = the current append tail only.** Access clears a page from the free-pages map
>   when an insert finds it too full and moves on, so after a sequential fill only the *last* page
>   stays marked free (verified): of equally-full pages only the last is in the free map, because
>   each earlier one had a next-row attempt that didn't fit. LibRed matches this: an insert **clears the free bit
>   of every page in the free map it finds too full** on its way to one with room, and a page it allocates is
>   set when its first row leaves room for another, leaving at most the tail marked free. That holds when the page with room is not the last one tried
>   too: a catalog insert that passes over a full `MSysObjects` page to a later one clears the full page's bit
>   (verified). A page **with room** that another user holds locked is passed over too, and keeps its bit (verified,
>   ACE 16): the row goes to the next page with room, or to an appended page with them all held, and once the page
>   is let go the next insert goes back to it ([locking.md §6.2](locking.md#62-page-write-locks-region-2)); LibRed
>   does the same.
> - **A delete puts the bit back.** Space freed in a page that had none makes that page a candidate again, so
>   its free bit is set when the row's space is reclaimed — otherwise the space is there and nothing looks at
>   it. Verified vs ACE: deleting a row from the **first** of many data pages (full, so its bit had been
>   cleared as the fill moved on) writes the map holder as well as the data page, and LibRed writes the same
>   pages with the same bytes. The bit of a **relocated** row is that of the page the row was moved to, where its
>   bytes lay; the page of its pointer gets none (verified, ACE 16: a row moved from page 429 to 536, deleted,
>   leaves 536 marked and 429 not).
> - **Inline map, grown in place.** LibRed writes the inline map with `startPage = 0` and an initially
>   64-byte bitmap (pages 0–511). When an insert needs to mark a page **past** that window, LibRed grows
>   the bitmap **record in place** — still type `0x00`, same `startPage` — extending it in **32-bit (4-byte)
>   steps** and repacking the usage-map page's records (the `owned`/`free` maps and any index/column maps)
>   from the end backward. So the record length is exactly
>   `5 + roundUp(ceil((maxPage + 1 − startPage) / 8), 4)`.
>   Verified against ACE owned-map lengths, with data pages starting at 353:
>   8,000 data pages → **1053**, 12,000 → **1553**, 16,000 → **2053**, 30,000 → **3801**, 31,000 → **3925** — the
>   formula reproduces every one. The step is **4 bytes, not 32**: a table spanning to page 753 carries a
>   **96**-byte bitmap (record length **101**), which fits either because 96 is a multiple of both, but
>   32-byte rounding would give 1056 / 1568 / 3808 for the larger tables. Access opens a LibRed-grown table,
>   counts every row, and reads one living past page 512.
> - **Inline → reference conversion.** Access keeps growing the inline record until it no longer fits its
>   usage-map page, then rewrites the map as type `0x01` (verified): 8,000 pages → 1053, 12,000 → 1553, 16,000 → 2053, 30,000 → **3801, still type `0x00`**;
>   at 34,000 pages the map is type `0x01`. So the switch is driven purely by *record fits the page*, not
>   by a fixed page-count threshold. LibRed applies the same rule: grow inline while the repacked record
>   fits, otherwise convert — re-marking every previously-owned page into freshly allocated bitmap pages
>   and shrinking the record to the fixed 69 bytes.
>   ACE reads a LibRed-written reference map and counts every row back. **Where a bitmap page goes:** the
>   session's shared reservation's next page, if it holds one; otherwise, for range *k*, the lowest page not in use —
>   free in the global map, or held by an owner's group — from range *k*'s first page on; with the global map in
>   reference form, its search starts no earlier than the selected bitmap, as a new reservation's does (below), so a
>   free page in an earlier range is passed over (measured: a DELETE's free-pages map, with the selected bitmap at
>   range 1, took the free pages past the end of the file over free pages in range 0, and took those in a new
>   session, where the selection starts again at range 0). A free page is taken as any free page is: the free pages
>   round it become the session's reservation, and the next rows take them before their own group's pages. A held
>   page is taken the same way once its group is given back: the group's other pages go free with it, and so into
>   that reservation (measured: an index holding 33,165–33,167, a primary key's range-1 bitmap on 33,165, then the
>   rows on 33,166, 33,167 and the free pages after the next group's first page). Measured with a primary-keyed table whose owned map converted at page ~17,990, with
>   no reservation open: the range-0 bitmap went on page 45, the lowest of the free pages a
>   dropped table had left, and the next rows on 46 onward; with no page free, on 13,927, the page the primary key's
>   group still held from earlier in the same statement. The table's range-1 bitmap went on 32,737, the first page of
>   that range the global map's own bitmap (32,736) left, though a group held pages from 32,625, and the next rows on
>   32,738 onward. The primary key's own map, converting with the global map's range-0 bitmap on 32,000, put its
>   bitmap on 32,001, and the next rows went on 32,002–32,007 before the data group's held pages.
> - **An empty map is re-based, not grown.** Every inline map a table owns — owned and free, data, index and
>   long-value — starts at `startPage = 0` with a 64-byte bitmap and no bit set. Asked to mark a page outside
>   its window while it marks **no** page, ACE moves `startPage` to that page rounded down to 8 and keeps the
>   record's length (verified: a table whose first data page is 605 / 1151 / 1535 starts its owned and free
>   maps at 600 / 1144 / 1528, its index and long-value maps likewise on their own first pages). A page the
>   window already covers is marked where it is, which is why a table below page 512 keeps `startPage = 0`.
>   Its owned map then grows from that start as below; given a page *below* that start, it cannot slide, and ACE
>   converts it to a reference map (verified: an owned map re-based on 600, its table then given 42, 44 and 45).
> - **Movable window (free-pages maps).** A free-pages map's set bits stay clustered at the append tail, so
>   Access never grows it: the page an insert finds full leaves the map before the next tail is marked, so the
>   map is empty at that moment and re-based on the new tail by the rule above. Its window therefore moves to
>   the new tail's page rounded down to 8 — not to a 512-page boundary: a free map starting at 600 moved to
>   1112, one at 1152 to 1664, and a long-value free map at 1152 to 1672 (verified). LibRed re-bases an empty
>   map the same way. A **non-empty** free-pages map does not slide: it is grown and converted exactly as an
>   owned map is. Asked for a page past its end, it grows in place from its start page (measured: a DELETE of
>   every seventh row of a one-row-a-page table grows a table's free-pages map from start page 0, 69 bytes to 77,
>   89 and 477, and it turns reference form only when its page cannot hold it). Asked for a page below its start
>   — its window follows the append tail while a table's older pages stay where they are — it **converts to a
>   reference map** (type `0x01`), so no page it advertised is dropped (verified: a table grown to page ~1140,
>   its free map marking the tail, a row deleted on page ~340). LibRed does both, and is byte-identical in each.
> - **The conversion point is a page-budget calculation, not a constant.** The owned map converts as soon as
>   its next grown record would not fit the usage-map page alongside the page header (14 bytes), the row
>   directory (2 bytes/record) and the *other* records sharing that page. So the threshold moves with the
>   table's shape:
>
>   | Table | Records on the map page | Owned-record budget | Converts at |
>   | --- | --- | --- | --- |
>   | No primary key | owned + free | `4096 − 14 − 4 − 69 − 4` = **4005** | page **32,000** |
>   | Primary key | owned + free + the index's own map | `4096 − 14 − 6 − 69 − index − 4` | page **17,696** with a 1,785-byte index map; **31,424** were it to stay 69 bytes |
>
>   The final **4** is the holder's reserve: a grown record may not leave the page fewer than 4 bytes free, the
>   same rule as the global map's (below). Both rows are verified against ACE to the row, with one-row pages: a
>   key-less table's owned map is inline at 4005 bytes with page 31,995 and reference once it needs page 32,000
>   (4009 bytes would leave 0); a keyed table whose index map is 1,785 bytes is inline at 2217 bytes, 5 bytes
>   left, with page 17,687, and reference at page 17,696 (2221 would leave 1). LibRed converts at the same row
>   in both.
>
>   > Beware comparing thresholds across table shapes: a **primary-keyed** table and a **key-less** one
>   > convert at different page counts under the identical rule, because only the budget differs. A keyed
>   > table's index usage map also *grows* with the index's pages (its own B-tree), further shrinking the
>   > owned map's budget — LibRed matches this (`IndexTree` marks each index page it allocates).

> **Owned-row recycle on an index rebuild (verified vs ACE, §3.8).** When ACE rebuilds an index (e.g. an
> `ALTER COLUMN` on an indexed column) it gives the index a **new** owned-pages usage-map row rather than
> editing the old one in place, in two steps whose leftover is observable on disk: **(1)** append a fresh row
> at the end of the usage-map data page and set the new root's bit — those bytes are then **abandoned** and
> stay behind, stale, in free space; **(2)** **re-lay** the live records with the *old* row's record
> **reclaimed**: its slot becomes a **0-length deleted + overflow tombstone** at the preceding record's
> offset, every later row **keeps its number** while its record slides up by the reclaimed width, and the
> fresh map takes the position freed at the end of the live region under the appended row number. The
> index-data block's usage-map row field (`0x22`, §3.5) is re-pointed to that number; **no other pointer
> changes**, because no other row's number does. LibRed reproduces this exactly (`RecycleOwnedMapRow`),
> abandoned bytes included, byte-for-byte. Measured, with a long-value column's maps sitting below the
> index's:
>
> ```
> before  row2 @3889 pages=[353]   row3 @3820 pages=[]   row4 @3751 pages=[]     free=3727
> after   row2 @3958 TOMBSTONE     row3 @3889 pages=[]   row4 @3820 pages=[]     free=3725
>         row5 @3751 pages=[355]   ← the new map, under the appended row number
>         stale @3731 = 0x08       ← step (1)'s abandoned record, at 3682
> ```
>
> The long-value maps slid up a record width and kept rows 3 and 4; only the index's pointer moved, to row 5.
>
> > **Both steps are part of the page, and they are easy to conflate.** The abandoned copy lies *below* the
> > lowest live record, inside the region free space already covers, so slot offsets and free-space arithmetic
> > both read the page as though it were not there — yet its bytes are on the page. The re-lay is invisible to
> > offsets alone, because a moved record and a slid record occupy the same places; only a record's **content**
> > tells them apart. And the two are indistinguishable altogether when the recycled row is the **last** one —
> > the only kind an ACE-built schema produces, since a long-value column declared in `CREATE TABLE` takes its
> > map rows before the index's. Writing the fresh record into the old row's slot instead matches every last-row
> > shape, but points a slot back **up** the page the moment a Memo/OLE column is added *after* an index —
> > which no reader can walk, a row's extent running to where the previous slot begins.


### 9.1 Global usage maps — free and released pages (page allocation)

Besides the per-table maps, the database has two **global** usage maps, found through page 0 rather than the
catalog ([page-00 §2](page-00-database.md)):

| Page 0 | Map | Where ACE creates it |
| --- | --- | --- |
| `0x18` | **free pages** — a set bit is a page available for allocation | page 1, row 0 |
| `0x1C` | **released pages** — a set bit is a page freed but not yet reusable | page 1, row 1 |

Both are ordinary usage-map records (inline or reference form, §9) on a data page — whose owner field
(`0x04`) reads `0x00000001` where ACE creates it, though nothing checks it (below) — each starting as a
69-byte inline map with start page `0`. In the free map a
**set bit means the page is free / available**, the *opposite* of a per-table owned map (verified).

**ACE follows the pointers; the location is not fixed.** Allocation uses whichever record `0x18` names, row
included: pointed at the released map's row on the same page, ACE allocates from that map and leaves the free
map's row untouched. With both maps
copied to another data page and the pointers aimed there, ACE allocates, releases and reopens entirely on
that page and never reads or writes the original holder; the holder page's owner field (`0x04`) is not checked. The two
pointers must name **different** records — naming the same one clears the free map when the released map
is emptied, and freed pages are lost.

**Both pointers are range-checked on every open, row byte excepted.** A page past the end of the file opens
and reads once, then records `01 00` ("accessed a corrupted page", [page-00 §2.2](page-00-database.md)) in
the opening user's commit slot at close, and every later open fails with *"Unrecognized database format"*.
A far larger page number is refused on the first open — from page 524,289 exactly, as measured on `0x1C`.
Only the page is checked on open — any row byte passes — but a `0x18` naming a record that is not a usage
map (page 0, a TDEF page, an ordinary data page) fails at the first allocation and damages the database.
Aimed at a long-value row instead — row 0 of a 4,076-byte value, whose bytes read as an inline map starting at
page 352,321,631 — the database opens and reads, and every statement needing a page fails *"Cannot open database
''"* with the file left as it was: no page added, the long value untouched. An `INSERT` that had drawn its
AutoNumber keeps it burned (verified). LibRed refuses to grow the file to any page past the 2 GiB limit, which
refuses this one at the same point.

**ACE does not look at the page the free map gives it (verified).** A `0x18` naming a table's own owned-pages
map makes that table's pages free, and so does the page's bit set in the real free map; either way ACE allocates
the page and writes over it. That held for a user table's page, a system table's, a page of the table the
statement itself reads and writes, and one the connection had just scanned — a `CREATE TABLE` writes its
definition there, an `INSERT` needing a long-value page writes one, and the rows on it are lost to a scan while
`COUNT(*)` still answers from the TDEF's row count.

Only some statements fail, and only on some tables' pages:

- **`CREATE TABLE`** fails when it took a page of `MSysObjects` or `MSysACEs` — the two tables it inserts rows
  into — with the write-conflict error ("…you and another user are attempting to change the same data at the
  same time"). The page and the file are left intact. Taking a page of `MSysQueries` or `MSysRelationships`,
  which it writes nothing to, succeeds.
- **An `INSERT` writing a long value** fails with *"Unrecognized database format"* when the page it took is the
  `MSysObjects` page holding its own table's row, or the one holding the database's and containers' rows (with
  `MSysDb`). It fails after drawing the AutoNumber and before writing the row, leaves the page as it was, and
  the file does not open again. Reading the table or its columns, or inserting a short row into it, on the same
  connection first changes nothing. The same `INSERT` taking another `MSysObjects` page succeeds and writes its
  long value over the catalog rows there, as does one taking a page of `MSysACEs` or `MSysRelationships`; so does
  an `INSERT` that needs only data pages, onto any catalog page, its own table's row's included. Which of the
  first page's rows the long-value write goes back to is not established.

So ACE has no check that keeps a live page out of allocation; a statement fails when it goes back to the table
whose page it took. LibRed allocates the same way. Where its statement goes back to such a page through a read
that checks the page — `CREATE TABLE` inserting its catalog row on the `MSysObjects` page it has just made a
definition — it refuses with `InvalidDataException` and rolls back, leaving the file intact as ACE does. Which
page each engine takes, and what each goes back to, differ, so the two do not fail on the same cases: the
`INSERT` that takes an `MSysObjects` page succeeds in LibRed and leaves the catalog damaged.

**Freed pages are released at close, through the released-pages map.** Most pages freed during a session are
not reusable on the same connection: later allocations in that session grow the file instead, and the free map on
disk does not change until the file closes (verified). A handle's freed pages are its own business until then:
on disk they are in neither map, and only the close moves them into the free map — or, with another user connected,
into the released map (below). This holds for the data and
index pages a delete empties, every page of a `DELETE` with no `WHERE` (its long values included), a packed long
value's page a deleted row or an `UPDATE` empties, a dropped Memo column's long values, the pages of a dropped index — by
`DROP INDEX`, by `DROP CONSTRAINT` on a foreign key, or by the index rebuild of an `ALTER COLUMN` — and every page
of a dropped table (verified). A free
made in a transaction that rolls back frees nothing; one that commits stays released even if a later transaction
on the connection rolls back.

Three kinds of page are freed sooner (verified): they are set in the free map the next time the session **looks
at the global maps** with no other user connected ([locking.md §5.6](locking.md#56-the-look-at-the-global-maps)) —
page 1 locked under the presence probe, the bits set, page 1 written with the batch the look belongs to — and are
in neither map until then:

- A **chained long value's** pages, when an `UPDATE` replaces the value or a `DELETE … WHERE` removes its row.
  A statement on its own looks as it ends, so the pages are in the free map with its batch, and later statements
  on the same connection reuse them; the `UPDATE` that frees them does not. An `UPDATE` replacing a chained value
  with one that does not chain — null, inline or single-page — first takes the long-value page the next request
  would get, opening a shared reservation if there is none, and frees it with the old chain without writing it: a
  page past the end of the file stays unwritten. Inside a transaction no statement looks, and the `COMMIT` writes
  no page 1 for the chains its statements gave back: they are set in the free map as the session's next statement
  on its own begins, in a batch of that look's own (page 1, the slot), or at close; a `ROLLBACK` leaves the row,
  the chain and both maps as they were.
- A rewritten definition's **old continuation pages**: each rewrite takes new continuation pages, and the old
  ones are set in the free map as the session's next statement begins — the rewriting statement writes no page 1.
- The pages **the undone writes of a rollback took** from the session's run — a `ROLLBACK`'s, a nested
  transaction's, a failed statement's. The rollback locks and writes nothing and the run is not given them back:
  they are set in the free map at the next look — as the next statement on its own begins, with the next
  `COMMIT`'s batch, or, for a statement that failed on its own, as it fails.

A look that is refused — another user connected, or page 1 held by another lock holder — leaves them waiting for
the next, and the close puts what still waits where it puts the pages it holds (below). A page the free map gives
out again lies inside the file; the session that takes it writes it with no page lock.

**With another user connected, nothing a statement frees reaches the free map** (verified, ACE 16). Before it gives a page back, the user tries to lock every other user's group-0 byte
([locking.md §5.5](locking.md#55-is-anyone-else-connected--the-probe)); refused, it does not lock or write page 1, and the
chain's pages — and the page an `UPDATE` took unwritten, a definition's old continuation pages, a rollback's —
wait: in neither global map, out of the column's maps, their bytes untouched. Once the other user has gone, the
session's next look sets them in the free map. At that user's close — another user still connected — every
page it holds or has waiting is set in the **released-pages map**, the free map is not given them, and the pages
already in the released map stay there; the shared reservation's unused pages still go to the free map. The last
user's close merges the released map into the free map and clears it, as below, an idle close included — when it
knows of the pages: an idle user that closes before its 5-second read has seen the other user's close leaves them
in the released map.

**Page 1 held by another lock holder** (verified, ACE 16; page 1's exclusive write lock held by a handle that is no
user). Alone, a `DELETE` freeing a chain is granted the probe and refused page 1 for the retries of
[locking.md §4.1](locking.md#41-retries); it goes on without page 1, and the chain waits as with another
user connected: the first look made with page 1 free sets it in the free map. Its close, alone, tries page 1 in
rounds of retries; given page 1, it sets the pages in the free map. Beside another user, a close refused page 1 for
one round of retries writes nothing: the pages it held are in **neither map**, and the last user's close does not
find them — they stay unusable, in no map and out of the column's maps, until the file is compacted. A close alone
refused page 1 for three rounds of retries — one, when it has only a run to give back — gives up the same way, what
was left of its run in neither map too.

Measured for each route:

| Freed by | Alone: at the statement | Alone: at close | With another user: at the statement | With another user: at that user's close | Last user's close |
|---|---|---|---|---|---|
| `DELETE` of a row with a chained memo | free map | — | neither map, page 1 not written | released map | free map |
| `UPDATE` setting a chained memo to a short one (the chain, and the page taken unwritten) | free map | — | neither map | released map | free map |
| `DELETE … WHERE` emptying data pages | neither map | free map | neither map | released map | free map |
| `DELETE … WHERE` of rows with single-page memos, emptying their pages | neither map | free map | neither map | released map | free map |
| `DROP TABLE` | neither map | free map | neither map | released map | free map |
| `DROP INDEX` | neither map | free map | neither map | released map | free map |
| `DELETE` in a transaction, committed (data pages, or a chain) | neither map, at the `COMMIT` too; the chain: free map as the next statement on its own begins | free map | neither map | released map | free map |
| A transaction's statement that took pages from the run it reserved, rolled back | page 1 written with the run taken; nothing at `ROLLBACK`; the pages taken: free map as the next statement on its own begins, or with the next `COMMIT` | the pages taken (when no statement followed) and the rest of the run: free map | as alone, but nothing at a later statement | the pages taken: released map; the rest of the run: free map | free map |
| A definition rewritten onto new continuation pages (the old ones) | neither map; free map as the next statement begins | free map | neither map | released map | free map |
| `DELETE` in a transaction, rolled back (the freed pages) | nothing | nothing | nothing | nothing | nothing |

Any page set in the released-pages map is likewise **never allocated**, and at the last user's close its pages are
merged into the free map and the map is left empty — by a close that did nothing else, too: one open and close of a
file whose released map holds a page sets it free and clears the map (verified). Before that merge, the close sizes
the map to cover every page released; a close beside another user sizes it the same way for the pages it sets in
it (verified; pages 1,489–1,494 into a 69-byte record starting at page 0 give start page 1,488, 69 bytes).

**How an inline record is sized.** From a window's start page, the record keeps its length and takes the released
pages from that start up, lowest first: each one past what the record covers takes it to cover **seven pages past
that page** — 5 header bytes plus `roundUp(⌈(page + 8 − start) / 8⌉, 4)` bitmap bytes — and the pages that then
covers take it no further. It never shrinks, and a record that already covers every page released stays as it is.
Measured from page 0 with low pages released alongside: one page released at 664 leaves 84 bitmap bytes and at 665
88; a run 664–670 leaves 84 and 665–671 88 (the lowest page decides, not the highest); page 663 with 702–703 leaves
92, and 690 with 729–730 96 (690 takes it to 88, then 729 past that); a table emptied with no WHERE, its data page at
607, leaves 80; pages below 512 with pages up to 1,969 give a 253-byte record. In order of preference:

- **Lengthen it** — only when its window already reaches the lowest page released: sized as above from its own
  start page, while its holder keeps **4 bytes free**, the same limit as the free map's growth below.
- **Move its window.** When every page released lies past the window, or lengthening is too long, the start page
  becomes the lowest page released rounded down to a multiple of 8, and the record is sized as above from there,
  keeping its length — pages 664–669 released into a 69-byte record starting at page 0 give start page 664 and the
  same 69 bytes; pages 32,819–33,825 give start page 32,816 and a 133-byte record; a 602-page table released from
  590 gives start page 584 and an 81-byte record, from 591 85. Over contiguous pages each one past the record's
  reach starts a new word, so the record ends at the word holding the highest page.
- **Convert it to reference form.** When even the moved window is too long:
  1. the inline record grows at its old start just far enough to cover the highest released page it can reach
     — at most 4,005 bytes beside a 69-byte free map, covering 32,000 pages — and the released pages it covers
     are set in it. Released pages running on past page 32,000 take it to the full 4,005 bytes; with released
     pages only in the first and third ranges it stopped at 3,609;
  2. a bitmap page is allocated for each 32,736-page range the released pages fall in, in range order, from
     the free map as it stands before the released pages are merged into it — the first page past the end of
     the file when nothing is free. A range holding no released page gets none, even between two that do;
  3. a 69-byte reference record naming them replaces the inline one. The records are repacked from the page
     end and the vacated bytes are not cleared, so the long record's bitmap stays on the page below the new
     one.

An inline record whose start page is below 0 is not sized at all: with start page -2,147,483,648 and no bits set,
releasing three pages and closing leaves the record as it was and merges the pages into the free map exactly as
on the undamaged file (verified).

A map already in reference form gains a bitmap page, allocated the same way, for each range holding a released
page that it has none for — a released table-definition page among the free pages is taken like any other, its
type becoming `0x0105`. The merge then clears every bitmap page, each keeping its 4-byte header.

So once the last user has closed the released-pages map has no bits set, though it may have grown, moved its start
page or converted to reference form. Pages set in it are those of users who closed while another user was connected;
the map holds them until a close with nobody else connected. A non-empty one with nobody connected is *inferred* to
be a close of that kind that never came — the last user's interrupted.

**Page allocation works through the free-pages map.** Access does **not** simply grow the file: it finds a
set bit (a free page), **clears it** (marking the page used), and reuses that page — only growing
the file when its selection policy cannot find an eligible page or group. A partial group can therefore
remain free while the file grows. Verified: an ACE `CREATE TABLE` reuses free pages (for the TDEF,
usage map, etc.), and the only change to the free map's holder page is one cleared bit per page taken.

**Free-page selection is stateful, not simply lowest-first (measured).** Each request is served by the first of
these that applies:

1. **The session's shared reservation.** While it holds a page, a request takes its lowest one, whichever owner
   asks — data, index or long value; an existing reservation comes before an owner's group.
2. **A new shared reservation** — for a table's data or a B-tree whose inline owned map names fewer than eight
   pages, and for every long-value allocation whatever its column owns. The lowest free page `p` is taken and
   every free bit of the 32-page window from `p`'s 8-page boundary is reserved: occupied pages are skipped, the
   window is not widened to collect 32 free bits, and it ends at the selected global bitmap's end. The search
   runs through the selected bitmap, then later bitmap slots, skipping a slot with no bitmap page; it does not
   wrap back to an earlier bitmap.
3. **An owner group** — for a table's data or a B-tree at eight pages or more, or with a reference-form owned
   map; the data map and each B-tree map cross that boundary independently. A B-tree continues in the 8-page
   group of its last page. A table's data takes the lowest of **its own groups** — an aligned 8-page group
   holding some of its pages and otherwise only free ones — with a page free: a group that also holds another
   owner's page (a long-value page, a definition, another table's row) is passed over, its free pages
   included, and the group of the data's highest page is not preferred. It does so in a fresh session and
   again each time the group it holds runs out, one own group after another. Either then takes the lowest
   **fully free aligned** 8-page group anywhere in the global map, earlier bitmaps included, holding that
   group's other free pages privately. Partly used groups are skipped, so the file can grow while free pages
   remain below it.
4. **A B-tree works two groups** — its **current** group, whose free remainder it holds, and its **other**
   group, the one it left last, whose remainder is back in the free map. For a new **leaf**:
   - when the table's data has moved to another 8-page group since the index's previous page, the leaf takes
     the lowest page of the two groups not in use;
   - otherwise it takes the other group's lowest free page, or a fresh group (as in 3) when the other has none.

   A **node** page takes the current group's held pages, then the other group's lowest free page, then a fresh
   group. Leaving a group returns its held pages and makes it the other group. These choices come after the
   shared reservation, with one exception: when the data has taken a new group of its own since the index's
   previous page, a leaf counts reserved pages as not in use and, when the lowest is in its other group, takes
   it ahead of the reservation — and the held pages of the group it leaves join the reservation where its
   window covers them.

Unused shared-reservation pages return to the free map at close; an owner's unused group pages return at
statement commit. A version ACE adds to an append-only memo's history is a statement of its own in this: once it is
written the flat table's and its indexes' unused group pages go back, and the writing statement's owners keep theirs
(verified for an `INSERT`; after an `UPDATE` of many rows the placement still differs from ACE's). A reference-form global map's selected bitmap is kept across requests and reset at reopen.

**A rollback keeps the shared reservation (measured).** When a transaction, a nested transaction or a failed
statement is rolled back, its writes go but the session's reservation stays, cleared bits and all, and is not
refilled: the pages the undone writes took from it go to the free map, and the next request takes the
reservation's next page. Those pages are left free below it, as zero pages once the file has grown past them. The
undone writes are never on disk — inside a transaction ACE writes only the reservation's bits to the free map,
about 500 ms after the statement that reserved it and before `COMMIT`; a `ROLLBACK` writes nothing, and the run,
with the pages the undone writes took, goes back to the free map at close ([locking.md §8.4](locking.md#84-commit-and-rollback))
— beside another user, the pages the undone writes took go to the released map instead (§9.1 above).
A refused row has stored its long values by then: ACE checks a Required column, a `ValidationRule` and an index that
disallows Null once the row's long values are on their pages, on `INSERT` and `UPDATE` alike, so a refused row's
chained value takes its pages from the reservation and a later statement of the session goes past them, as after a
refused CHECK (measured). **A failed statement's single-page long values are the exception:** the pages they took from
the reservation go back into it, so the session's next request — a single-page value, a chained one's first page —
takes them again. That holds for every single-page value the statement wrote, the rows of an `INSERT … SELECT` it
finished before the refused one included, and for a statement failing inside a user transaction; a chained value's
pages, written in the same row or not, and the pages of a `ROLLBACK` (single-page values included) stay taken
(measured).
This is allocation policy, not an on-disk requirement; see `docs/design/page-allocation.md`.

> LibRed allocates **through** this map (the `PageChannel`'s single `PageAllocator`, which also owns file growth), found as ACE finds it — through page 0's `0x18`
> pointer, row included — and never takes a page set in the released-pages map named at `0x1C`. A released
> page at the end of the file is materialized, so the file stays contiguous, but not handed out. It takes a
> free page using the shared-reservation and owner-group policy above, growing when no eligible page
> or group is found. Owner positions, groups and the selected global bitmap participate in transaction and
> savepoint rollback; the shared reservation is kept as above, its bits cleared again over the restored map —
> unless it lies in pages that map has no bit for, having come with map growth the rollback undid, when it goes
> too (*unverified* against ACE). A shared user writes the reservation's bits ahead of `COMMIT` too, as the
> statement that took it returns, when all the statement changed of the map is pages taken; a rollback then writes
> nothing, the pages its undone writes took waiting for the session's next look (§9.1) and the rest of the run kept. Free bits at the current file end are the pre-allocated growth region; LibRed materializes
> intervening pages contiguously before returning the selected page — free, released, or reserved, its own
> session's or, with the free bit clear, another handle's. A session's reservation and an owner's group take
> pages from the map before they are written (measured: a reservation opened at the end of the file clears its
> whole window past it, and another owner passes over a group's unwritten held pages). Two users inserting at once
> each append into a run of their own, with unwritten pages between the runs; reserving a run is a
> read-modify-write of the global map's holder page under its write lock, re-read once locked
> ([locking.md §6.2](locking.md#62-page-write-locks-region-2)). An intervening page — another user's, reserved and perhaps written since — is never
> written: the file is grown over it by the one-byte write at the end of the highest new page, as ACE grows it
> ([locking.md §8.1](locking.md#81-commit-slots-and-batches)). A second user's run begins past the window the
> first reserved, written or not (measured).
> Repeated allocations can therefore consume an ACE-authored run
> of future bits without creating a sparse file. For the same reason a covered page past the end of the file
> whose bit is clear is never handed out as unused: when nothing eligible is free, the map is grown past every
> page it covers and the page comes from the new free bits, as ACE does. In reference form
> that is the first range with no bitmap page, whose bitmap is the range's own first page, as ACE places it —
> also when pages an owner's group still holds lie between the end of the file and the range: LibRed writes
> them out and takes the range's first page, as ACE does (verified both ways: 65472 with the file ending at the
> range's start, and with 65465–65471 held by a table's own group while a long value in the same statement
> opened the range). A promotion from inline form places its bitmap pages past every page the inline map
> covered and carries the inline bits into them.
> **Both map forms are handled.** For an inline (`0x00`) map it scans the record's
> bitmap directly; for a **reference (`0x01`)** map — as a very large pre-existing ACE file carries —
> it scans each slot's dedicated bitmap page (type `0x0105`), where a **set bit is a free page** (the
> global map's sense), clears the bit on that bitmap page, and returns `slot × (pageSize−4)×8 + bit`.
> `Free` is the inverse (sets the bit).
>
> **The map covers the whole file (verified).** The global free map grows with the file, by the same in-place
> rule as a table's owned map and always from start page 0, so its coverage is never behind the frontier — a
> file of 1,761 pages carries a 229-byte record, covering 1,792 — and a page freed above the original 512-page
> window is marked in it like any other. A page the map has no bit for is therefore a malformed map, not an
> ordinary state, and cannot be recorded as free: nothing else remembers it, so a writer that drops it there
> loses it for good. LibRed refuses to free such a page into an inline map (`InvalidDataException`); in a
> reference-form map, a page in a range that has no bitmap page is left unrecorded.
>
> **Release at close.** The frees ACE holds go through `Release`, which keeps the page in a list on the handle
> — staged with the open transaction, kept on commit, dropped on rollback or on a rollback to a savepoint
> taken before it. A chained long value's pages, the page an `UPDATE` took unwritten and a rewritten definition's
> old continuation pages are staged the same way, marked for the free map (`Release(page, atLook: true)`) — so
> are the pages of a calculated Memo's old result when an `UPDATE` recomputes it, a packed page it empties
> included — and the
> pages a rollback's undone writes took wait in the allocator: each is set in the free map by the session's next
> look at the maps that is granted (`PageAllocator.Look`), made where ACE makes it — as a statement on its own
> begins, as an `INSERT`, `UPDATE` or `DELETE` on its own that gave pages back ends, as a statement on its own
> fails, and at a `COMMIT` for what waited before it. Closing a
> writable `JetDatabase` makes ACE's calls ([locking.md §5.7](locking.md#57-closing)) and, alone,
> returns the held and waiting pages and any already set in the released-pages map to the free map and clears the
> released map; beside another user it sets them in the released map
> and leaves the rest of it as it is; either way it first sizes the map as above, gives the reservation back to the
> free map, and runs in one transaction. A close with nothing held or waiting, no reservation and an empty released
> map writes nothing. Refused page 1 past the retries, the close writes nothing of the maps and the pages it held,
> and its reservation's, are left in neither map, as ACE leaves them. A connection that is no Jet user — exclusive,
> off Windows, no lock file — is alone by definition; two connections of one process are two users and find each
> other through the probe.
>
> **Where LibRed differs from ACE.** A held page lives in the handle, not on disk, until the close — as ACE's
> does. While a look stays refused LibRed asks again as each statement begins, ends or fails, not at the further
> points inside a statement at which ACE asks; and a write
> made through the Core API in a transaction with no savepoint looks as that transaction commits, a caller ACE does
> not have. And a page a recomputed calculated Memo's result emptied is not taken by a later `INSERT`'s long values
> in the same session in ACE, which extends the file instead; LibRed takes it. With a plain Memo written the same
> values the two agree.
>
> **Global-map growth.** The inline growth rule in §9 applies, but ACE leaves **4 bytes free in the
> holder page** before promoting the global map to reference form. With a 69-byte companion row,
> the final inline record is 4005 bytes, covering 32,000 pages. LibRed matches this transition and
> allocates each required bitmap page before the data page, marking the bitmap itself used.
> Existing file pages are marked used and the remaining new coverage free.
>
> **Allocator mutation guardrails.** Both page-0 pointers must name distinct, live, non-overflow rows on
> data pages inside the file, each an inline record with its complete header or a reference record of
> exactly 69 bytes with unique in-file bitmap pointers to pages of type `0x0105`. A writable
> open checks this before anything else; a read-only open, which never allocates, does not. Page 0, the
> map holder pages, bitmap pages themselves, out-of-file free targets, and non-contiguous growth targets are
> rejected before a free bit is cleared or set.

**Releasing a table means walking every map it owns, not just the data-page one.** A Memo/OLE (or
calculated long-value) column holds its LVAL pages in a **per-column owned map**, whose (row, page) pointer
sits in the TDEF keyed by column id — those pages never appear in the table's own data-page owned map. A
`DROP TABLE` that frees only the data pages therefore strands the entire content of the table. Likewise each
index holds every page of its B-tree — root, intermediate and leaf — in its own owned map, whose pointer sits
in the index's data block (`0x22`); ACE frees them all.

> Measured. A table of 3,000-character memo values can occupy many pages while its data-page map names
> **one**: the row records, each holding a 12-byte descriptor, fit on a single page while the text lives on
> LVAL pages. ACE's drop returns all of them to the global free map at close; freeing only the data pages and
> the TDEF returns almost nothing for reuse — the engine reuses exactly what the global map offers it, and
> nothing else.

**A map's records are retired from their holder, and the holder goes back once nothing else lives on it.**
The records are rows on owner-zero data pages, and one holder can carry records for several columns or
tables. Dropping a table retires each of its map records in turn: it clears the freed pages' bits where it
clears them, tombstones the record's row, and — once no live row is left — frees the holder page itself.
Dropping a memo/OLE column retires that column's two records the same way — step 1 below, for that column
alone ([long-values](long-values.md#dropping-a-long-value-column)).

**Dropping one index is the same act in miniature (verified).** `DROP INDEX`, and `DROP CONSTRAINT` for the
index a relationship owns, free **every page of that index's B-tree** — the pages past the root are recorded
only in the index's own owned map, so freeing the root alone leaves them owned by nothing — and retire that
map's record: bits cleared, row tombstoned, the holder's free space back, and the holder itself freed if
nothing live is left on it. The record's row **number** is not reused afterwards; the next `CREATE INDEX`
appends past it ([long-values](long-values.md)). `DROP CONSTRAINT` additionally deletes the relationship's
`MSysRelationships` rows outright — the row's space returns to its page and the table's row count falls —
rather than only flagging the slots.

**Inside a user transaction the tombstone waits for the commit (verified).** A statement on its own retires each
record at once, as above. Within a transaction of several statements the record's row is flagged but keeps its
bytes until the transaction commits: a record written meanwhile on the same holder goes below it, and at the commit
the retired record is reclaimed, the newer one sliding up over it and leaving its first image behind in free space
— a `DROP INDEX` then `CREATE INDEX` in one transaction leaves the new index's map record, as it stood when
created, below the live records, where the same two statements on their own leave nothing.

Each tombstone slides the records below it up the page, and the bytes they vacate are not cleared, so a moved
record leaves a copy of itself behind. The order is therefore visible on disk, and ACE's is fixed:

1. each long-value column's owned map, then its free map — bits cleared, except for a page still in the
   column's free map (its current append page), whose bit stays set in both records;
2. each index's owned map, in index order — bits cleared;
3. the table's own data owned map — bits cleared — then its free map — bits left set.

A map in reference form has its record retired in the same order; each of its bitmap pages has its bitmap
zeroed and is freed, its 4-byte header left in place.

> Measured. ACE clears the bitmap bytes of the record as it frees each
> page (the zeroing is visible inside the space the row then gives up), tombstones each 69-byte map record
> with a `0xD000` slot, raises the page's free-space field by the bytes they occupied, and returns the page.
> All three are required, in the order above; LibRed does them so, and the holder is **byte-identical** to
> ACE's — including for an indexed table whose second index's record sits below the long-value maps and
> slides twice. Returning the page alone is not enough.
>
> The exclusivity test matters — releasing a holder that still carries another map's row would hand away a
> live page, which is corruption rather than a leak. It is also the case that *only* clearing the bits is
> not enough on a shared holder: the row has to go, or the dropped table's map records outlive it.

**The released definition page is marked.** Access sets the dropped table's TDEF page type to **`0x0108`**
and changes nothing else on it; the other pages a drop frees (data, long-value, map holders, bitmap pages, and
a wide definition's continuation pages) keep their original types. The marker, what survives on the page
and how close a LibRed drop lands to an ACE one are in [page-08](page-08-released-tdef.md).

#### A page emptied of its contents is released on its own terms

Deleting the last live row on a table's data page, or the last value that shared a packed long-value page,
releases the page and stamps it **`0x09`**, clearing it from the owning maps here — the table's for a data
page, the column's for a long-value one. An emptied data page that is the lowest its table's free-pages map
marks is the exception and is kept. That mechanism, and the page it leaves behind, are in
[page-09](page-09-released-data.md).
