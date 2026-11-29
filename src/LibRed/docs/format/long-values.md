# Long values (Memo / OLE) and LVAL pages

> Part of the [LibRed Jet / ACE file-format reference](README.md). Cross-references use the original **§-numbers**; the [section map](README.md#section-map) says which file each lives in.

## 8. Long values (Memo / OLE)

The in-row value for a Memo/OLE column is a **12-byte descriptor**, not the data:

| Offset | Size | Meaning |
| --- | --- | --- |
| `0x00` | 4 | Little-endian word: byte length in bits 0–29, flags in bits 30–31 |
| `0x04` | 1 | Row |
| `0x05` | 3 | Page |
| `0x08` | 4 | **Chain stamp** — must equal the first chain page's header `0x08`. Non-zero only on the multi-page form; zero on inline and single-page |

Flags (byte `0x03` masked with `0xC0`; its low six bits belong to the length):
- `0x80` **inline** — the payload follows the descriptor in the row.
- `0x40` **single LVAL page** — the row at (page, row) *is* the whole payload. Several such values **share**
  a page; deleting one retires its row to a 0-length deleted + overflow tombstone and re-lays the page, and
  the page is released as type `0x0109` once the last of them is gone
  ([page-05 §9](page-05-usage-maps.md)).
- `0x00` **multi-page** — the payload is chained across LVAL pages; each chunk's row begins
  with a 4-byte pointer (`[row:1][page:3]`) to the next chunk (zero on the last), followed by chunk
  data. Each chunk row is **`MAX_LONG_VALUE_ROW_SIZE` = 4076 bytes** (Jet4; Jet3 = 2032) — a 4-byte
  pointer + up to 4072 data bytes — except the last, which is shorter (verified vs ACE).

> **The chain stamp binds a descriptor to its first chain page, and ACE enforces it.** A multi-page
> descriptor's `0x08` and the header `0x08` of the **first** page of its chain hold the same four bytes;
> later chunk pages, single-page (`0x40`) LVAL pages, and ordinary data pages all hold zero. Only the first
> page is bound: ACE ignores the `0x08` of every *later* chunk page, and refuses a first page whose `0x08`
> disagrees with the descriptor. Which is what the check
> is for — the descriptor is the only way into the chain that a stale pointer can arrive by, since every
> chunk after it is reached from a page already validated. ACE writes
> `GetTickCount()` there — milliseconds since the writing machine booted, so it is machine- and
> boot-relative and reproduces nowhere, like the database creation date. **The value is arbitrary; only the
> agreement matters.** Any value — `DEADBEEF`, zero — is accepted when both copies hold it, and a
> disagreement, either side zero included, makes ACE refuse the record. It refuses it as *"you and another user are attempting to change the same data at the
> same time"*, the same misleading concurrency message an
> oversized record gets, and `CompactDatabase` does not repair such a row: it drops the value.
>
> **The tag is minted per write of the chain**, not per write of the row: inserting stamps both copies,
> rewriting the value writes a new chain and a fresh stamp in both — setting it to the value it already holds
> (`SET M = M`) included, which rewrites a 3000-character memo's chain in the same pages and slots with a new
stamp (verified) — updating another column
> of the same row leaves it untouched, and a value that shrinks to the single-page form drops both to zero. The check also
> fires only when the long value is **materialised** — ACE will happily `UPDATE` another column of a row
> whose stamp disagrees, and refuse the moment anything reads the memo.
>
> That reading also explains the choice of clock. A chain's pages can be freed and reused by a later value,
> and a stale descriptor would then point at a page holding someone else's data; a stamp that differs
> between successive uses of the same page catches exactly that, and needs to be distinct rather than
> meaningful. **LibRed writes the same stamp in both places and checks it on read**, refusing a chain whose
> entry page disagrees with the descriptor that reached it. Like the database creation date, the value does
> not reproduce between two runs and is not expected to. LibRed is single-writer and so cannot produce the
> interleaving ACE guards against, but it can be handed a file another engine wrote — and the guard is
> groundwork for multi-user concurrency, where this is exactly the check that has to exist.

ACE accepts an OLE/binary payload of `0x3FFFFFFF` bytes (1 GiB − 1) and rejects `0x40000000`. That is a
**byte** limit, so the Memo **character** limit is it divided by the two bytes a character costs: Jet 4
stores text as UTF-16LE, and compressed Unicode (§7) is an optimisation on top of that rather than a
different encoding.

Both ends measured:

| | bytes | outcome |
| --- | ---: | --- |
| binary `0x3FFFFFFF` | 1,073,741,823 | accepted |
| binary `0x40000000` | 1,073,741,824 | rejected |
| Memo 536,870,911 chars, non-ASCII | 1,073,741,822 | accepted |
| Memo 536,870,912 chars, non-ASCII | 1,073,741,824 | rejected, *"field too small"* |
| Memo 536,870,911 chars, **ASCII** | 1,073,741,822 | accepted |
| Memo 536,870,912 chars, **ASCII** | 1,073,741,824 | rejected |

So a Memo holds at most **536,870,911 characters**, and LibRed's always-UTF-16 writer matches ACE rather
than being half its capacity.

**The limit is content-independent, and that follows from the type.** Jet 4 has one text representation —
**UTF-16LE** — and compressed Unicode (§7) is a space optimisation layered on it, not a second encoding. A
character costs two bytes; whether some of them can be squeezed to one on the way to disk is a property of
the *storage form*, and at this scale the answer is always no, because a chained value is never compressed
(see below) and anything near the ceiling is chained many times over. So "how many characters fit" is the
byte ceiling divided by two, whatever the text holds.

An all-ASCII Memo therefore does **not** reach twice as far: ASCII and non-ASCII agree character for
character at both ends, 536,870,911 accepted and 536,870,912 refused.

> **The rejection is not cheap and not lossy.** ACE does not pre-check the declared length — it processes the
> whole value and fails at the end — and the failed insert rolls back, leaving **zero rows** and no partial
> chain (measured).
>
> Every accepted value, the 1 GiB − 1 binary included, reads back in full (verified) — so the ceiling is
> where values stop being *storable*, not where they stop being retrievable.

> **`WITH COMPRESSION` does not raise that ceiling.** The attribute is reachable from SQL
> (`M MEMO WITH COMP`) and does set the capable flag, but compression is decided *after* the storage form,
> and a **chained** value is never compressed. Anything near the byte ceiling is chained by a wide margin,
> so the character limit is unaffected however the column was declared. LibRed implements the attribute and
> matches ACE's choice byte-for-byte; the eligibility rules are in
> [data-types.md §7](data-types.md#7-compressed-unicode).

**Choosing the storage form.** All three forms are chosen on the value's **uncompressed** UTF-16 length:

| uncompressed length | form | flag |
| --- | --- | --- |
| ≤ 64 bytes | inline, payload follows the descriptor | `0x80` |
| 65 … 3816 bytes | one LVAL page | `0x40` |
| ≥ 3817 bytes | chained across LVAL pages | `0x00` |

> **A row with no room for its inline values moves them to pages** (measured, INSERT). ACE builds the record with
> every value of 64 bytes or less inline and, while it is past the 4060-byte record cap, moves the next one still
> inline, in column order, to a single LVAL page (`0x40`) — the first memo even when a later one is larger, and
> only as many as the record needs. Memo and OLE values move alike; an empty value is never moved and stays inline
> (`0x80`, length 0), the next one moving in its place. With none left to move it refuses: "Record is
> too large." An UPDATE that grows the record past the cap moves nothing and is refused the same way, even where
> moving a value would let the row fit.

> **3816 is not the same number as the 4076-byte chunk row**: a writer that uses 4076 as its single-page
> threshold keeps 3817–4076 byte values on one page where ACE chains them. A plain `LONGCHAR` and a
> `WITH COMP` one behave identically, 1908 characters (3816 bytes) staying single-page and 1909 (3818)
> chaining. **The boundary is a constant, not a budget** (verified): it does not move with the rest of the row —
> other columns, other long values — or with what is already on the column's LVAL page. Why it is 3816, rather
> than the 4076 a row can actually hold, is **not established**.

LVAL pages are data pages (type `0x0101`) whose owner field (`0x04`) is the ASCII marker `LVAL`.

> **Reader and reclamation guardrails.** LibRed requires the complete 12-byte descriptor before reading
> its fields, accepts only the three flags above, and bounds inline data against the bytes actually present.
> Every external pointer must name an in-file type-`0x0101` page with the `LVAL` owner marker and a live,
> ordinary row slot. Chained rows must contain their 4-byte next pointer, make payload progress, never repeat
> a `(page,row)`, terminate at zero exactly when the declared length is reached, and neither underfill nor
> overrun that length. Before reclaiming a replaced chain, LibRed validates the complete chain and requires
> every page to be present in that column's owned-pages map; only then does it begin clearing maps/free bits.
> Those subsequent writes are atomic whenever a transaction is open (`docs/design/transactions.md`), and the
> engine opens one per statement, so a failed reclamation rolls back with the statement. A direct
> `LibRed.Core` caller that opens none gets the same non-atomic behaviour as any other multi-page write.

> **How aggressively the engine reclaims is a setting, and its default differs by engine.** Jet's
> `RecycleLVs` (the OLE DB property `Jet OLEDB:Recycle Long-Valued Pages`) controls whether freed LVAL pages
> are reclaimed aggressively; it ships as **1 on ACE** (both 14 and 16) and **0 on Jet 4.0**. So the same
> delete can leave different free/owned-map state behind depending on which engine wrote the file — a
> difference that comes from the setting, not from the format.

### 3.3.2 Column usage-map list (trailing the index names)

After the index names (in the TDEF body, §3.3) comes a list of per-**long-value-column** (memo/OLE)
usage-map pointers, terminated by a `col_num` of `0xFFFF`. Iterate reading 10-byte records *until*
`col_num == 0xFFFF`:

| Offset | Size | Meaning |
| --- | --- | --- |
| `0x00` | 2 | `col_num` — the column's id (descriptor `0x05`); `0xFFFF` terminates the list |
| `0x02` | 4 | `used_pages` pointer (1-byte row + 3-byte page) to the column's owned-pages usage map |
| `0x06` | 4 | `free_pages` pointer (1-byte row + 3-byte page) to its free-pages usage map |

The **definition length** (`0x08`) points just *past* the terminating `0xFFFF`, so the whole
list (terminator included) counts toward the definition, not free space.

> **LVAL-only, despite mdbtools calling it "Variable Column Tracking".** Only **Memo (`0x0C`) and
> OLE (`0x0B`)** columns appear here — *not* plain **Text (`0x0A`)**, even though Text is
> variable-length — because only memo/OLE have their own long-value (LVAL) page chains that need
> usage maps; Text is stored inline in the row (verified): every entry is a Memo or OLE column, and **a table with Text columns but no memo/OLE has an
> empty list**. So mdbtools' name is imprecise; the list is keyed to long-value columns. The one entry whose
> column is not declared Memo or OLE is a **calculated column with a Memo result**, which ACE declares Text
> and still gives its maps ([page-02b §3.4a](page-02b-columns.md)).

### Dropping a long-value column

`DROP COLUMN` of a memo or OLE column is a metadata edit like any other drop ([page-02a](page-02a-tdef.md)) —
existing rows keep the column's bytes, now dead, and its LVAL pages keep their contents — plus three steps for
the long values:

1. its §3.3.2 entry leaves the definition; the other long-value columns keep theirs, and their map records
   keep their row numbers;
2. its owned-map and free-map records are retired from their holder exactly as `DROP TABLE` retires a
   long-value column's ([page-05 §9](page-05-usage-maps.md)): the owned pages' bits cleared except the page
   still in its free map, then each row tombstoned, the rows below sliding up;
3. every page in its owned map — single-value pages and chain pages alike — goes back to the global free-pages
   map at close.

## Writing long values

> **Writing.** LibRed inlines a memo/OLE value only up to **64 bytes** (same for Jet3/Jet4): the 12-byte
> descriptor with length + the `0x80` flag (bytes `0x04`–`0x0B` zero) then the payload (memo = UTF-16LE,
> OLE = raw bytes). A value of **65–3816 bytes** is written as one row on an **LVAL page** (`0x40`
> descriptor, `LongValueStore`; rows share a page, see below) — `RowInserter` materialises it before
> encoding. This matters for Access, not just LibRed: Access
> tolerates an inline value its reader resolves, but **rejects an over-64-byte value inlined** (e.g. it
> opens the database yet fails to *run* a view whose subquery `Expression` was inlined; on an LVAL page
> it runs — verified, §11). A value of **3817 bytes or more** is written as
> a **chain** (`0x00` descriptor): the payload is split into 4072-byte data chunks,
> each on its own page with a 4-byte next-pointer, matching ACE byte-for-byte (verified, single-page and
> multi-page).
>
> **A row's values are written chains first.** ACE writes every chained value of the row, in column order, and
> only then its single-page values, in column order — so a single-page value in an earlier column takes a
> page after the chains, not before them. A single-page value before a chain is the one pairing that differs
> from plain column order. LibRed writes in the same order, and the pages match ACE's.
>
> **A compressed single-page value is placed by its uncompressed size, and leaves its uncompressed bytes
> behind.** ACE writes the value's uncompressed UTF-16 bytes where they would sit — ending at the page end on a
> fresh page, or at the lowest existing row on a shared one — then the compressed row, ending at the same place,
> over their upper end; the rest of the uncompressed image stays in the page's free space. So a page takes the
> value only if it has room for the *uncompressed* bytes and a directory entry: `String(1800,'e')` then
> `String(1200,'f')` in a `MEMO WITH COMPRESSION` column put the second value on a new page, though its 1,202
> compressed bytes would have fit beside the first; `String(1000,'f')` shared the page. The directory entry counts
> on top of the uncompressed bytes (verified: beside the 1800-character value, 2,278 bytes
> free, `String(1138,'f')` — 2,276 bytes and a 2-byte entry — shares the page and `String(1139,'f')` takes a new
> one). The free-space field counts the compressed row, but **the free-pages map does not**: whether the page
> stays offered is decided on the room the *uncompressed* bytes leave, against the usual 258-byte cut-off
> (verified: `String(1009,'f')` leaves 258 and the page stays in the map, `String(1010,'f')` leaves 256 and it
> goes — though its compressed row left over 1,100 bytes free). A value on a fresh page leaves the page in the
> map whatever its size. A value that does not compress, or a column without compression, leaves nothing
> behind. LibRed does the same, byte for byte.
>
> **LibRed writes the §3.3.2 entry + empty usage maps for every memo/OLE column** — byte-faithful with
> ACE, whose usage-map page lays the records out as: row 0 table-owned, row 1 table-free, then one row
> **per index**, then two rows (owned/free) **per long-value column** (verified vs ACE).
>
> **That order is the DDL's, not a fixed rule — ACE assigns the rows in declaration order.** An *inline*
> `PRIMARY KEY` is declared before the long-value columns and takes row 2, giving the layout above; a
> trailing `CONSTRAINT pk PRIMARY KEY (…)` clause is created *after* them, so on a two-memo table ACE gives
> the columns rows 2–5 and the index row 6 (measured). LibRed lays the rows out in declaration
> order too ([page-05](page-05-usage-maps.md)).
>
> The spill rule applies here too, and to whichever comes last: at 27 memo columns the index still fits the
> primary page (row 56, the 57th record), and at 28 it goes to **row 0 of a page of its own** — the same
> behaviour `CREATE INDEX` shows on an already-full page. **Multi-page distribution (wide tables):**
> a usage-map page holds ~57 of the 69-byte inline records, so a table with many memo/OLE columns can't
> fit all its used/free maps on one page. Access fills the primary page (data + indexes + as many *whole*
> columns as fit — 27 columns alongside a single index), then gives **each remaining long-value column its
> own dedicated usage-map page** with owned = row 0, free = row 1: 27 columns land on the primary page at rows
> 3–56, then one page each for the rest. LibRed reproduces this exactly (verified vs ACE). **`CREATE INDEX` on
> such a table spills too**: with the primary page full, ACE does not compact or reuse it but allocates a page
> holding the new index's map alone, at row 0 (verified). Only when the primary page still has room for
> another 69-byte record does the new index's map go there, appended after the existing rows — **always
> appended, never a reused row**: `DROP INDEX` leaves the dropped index's map row in place, and the next
> `CREATE INDEX` still takes a new row after the last one — a page of rows 0–4 that loses an index and gains
> one grows to 6 rows, with the new index at row 5 (verified). The row therefore cannot be derived from the
> table's shape. Each column's
> §3.3.2 `used_pages`/`free_pages` pointers, and the index blocks' `+0x22` pointers, carry the resolved
> (row, page). For a fresh table all these maps are empty. When LibRed writes a value to an LVAL page (§8),
> it **sets that page's bit in the column's owned-pages *and* free-pages maps** — both §3.3.2
> pointers are parsed from the TDEF (`TableDefinition.LongValueOwnedMaps` / `LongValueFreeMaps`, keyed
> by column id) and the inline bitmap bit is set. **Pages are packed like Access:** a value up to one row
> is appended to a **free-map** page (many small values share a page as separate rows), and which one depends
> on its size, measured by its uncompressed bytes. A value of **256 bytes or fewer** goes to the map's **first**
> page — every page the map offers has room for one. A **larger** value is offered **only the map's last page**,
> and takes a fresh page (owned + free) when that one has no room, even though an earlier page has (verified:
> beside pages with 2,278 and 478 bytes free, 256 bytes went to the first, 258–400 bytes to the last, 600 bytes
> to a new page; beside 478 and 1,976, every size up to 1,200 bytes went to the last, and a second 1,200-byte
> value, once the last page had 774 bytes left, took a new page). The order is the map's page order, not the
> order of writing, and the session's earlier statements do not change it. A page is dropped from the free map
> once it can't hold a **256-byte** value and its 2-byte slot — **257 bytes free or fewer** (verified vs ACE,
> memo and OLE alike: 257 free leaves the map, 258 stays) — not once it can't hold the smallest long value; a
> page is also kept when a value too large for it goes elsewhere. This reproduces Access's
> layout — a column **owns** every page it has filled but **frees** only the current append target, so
> medium memos share a few pages (full ones owned-only, the current one owned+free), not one each. The
> MSysObjects **LvProp** property blob follows the same rules as any long value (via
> `RowInserter.StorePackedLongValue`) — **inline up to 64 bytes**, packed onto a page above that, so two
> tables' larger DEFAULT/CHECK blobs share one LvProp page. Verified against ACE: a table's blob of 51–63
> bytes (a single `Required` or `DefaultValue`) is inline in its MSysObjects row, and one of 65 bytes or more
> is on a page. A chained value uses dedicated pages. A page outside the inline
> map's window is handled by the shared `UsageMap.SetBit`, which grows the inline record in place and
converts it to a reference map when it no longer fits — a long-value column's maps are not a special case,
and `UsageMap.PagesInMap` reads either form back.

**LVAL allocation uses the session's shared free-page reservation** (measured). Packed binary values,
chained binary values and memos all take the shared four-group (32-page) reservation, whether the column
already owns fewer than, exactly or well over eight LVAL pages: the data/index owner's eight-page group-selection switch
does not apply to these column owners, even when their owned/free maps are reference maps. A global
reference map clips the reservation at its bitmap-page coverage boundary; a chain can exhaust the
remainder and continue into a reservation from the next bitmap. The bitmap selection rules are in
[global allocation policy](page-05-usage-maps.md).

> **The terminating `0xFFFF` is mandatory on write — even for a table with no long-value
> columns** (where the list is empty and the `0xFFFF` is the only bytes here). Omitting it makes
> Access reject the whole table with *"Unrecognized database format"* even though every other byte
> of the TDEF is valid (verified vs ACE). LibRed's reader requires it too: it parses the list, and refuses a
> definition whose list does not end with the terminator exactly at the definition's length
> ([page-02a §3.1](page-02a-tdef.md), *Variable-region guardrails*). Reading a value does not go through these
> maps — it follows the in-row LVAL pointer — but every write and free of one does. A table with memo/OLE columns must
> additionally allocate the usage-map records and emit a real `{col_num, used, free}` entry per long-value
> column (verified vs ACE).
>
> **An entry can carry an owned-pages map and no free-pages map** — its free pointer is page 0. Access writes
> exactly two columns that way, `MSysNameMap.NameMap` and `MSysAccessXML.LValue`; every other long-value
> column it writes has both. Such a column **never shares a page**: each value over 64 bytes is on an LVAL
> page of its own, recorded in the owned map alone.
> LibRed writes to one the same way — a fresh page per value, owned bit only, nothing packed — and ACE reads
> the result and keeps it through a compact (verified, single-page and chained values). Retiring a value
> differs by form (verified). A **single-page** value's page is re-laid and,
> once empty, typed `0x09` as released — but it **stays in the owned map and stays allocated** in the global
> map, and the column's next value still takes a fresh page rather than reusing it. A **chained** value's pages
> are freed as in any other column: cleared from the owned map and released.
>
> The §3.3.2 entry is only strictly *required* once a value spills to LVAL pages — an entry-less table
> still round-trips inline values through both LibRed and Access, but Access fails *"Not a valid bookmark"*
> writing a 6000-char value into one (nowhere to record the LVAL page). LibRed writes it regardless, so
> its memo tables match ACE's structure and are already LVAL-ready.
