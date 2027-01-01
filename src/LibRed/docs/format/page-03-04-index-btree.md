# Index B-tree pages — types 0x0103 / 0x0104

> Part of the [LibRed Jet / ACE file-format reference](README.md). Cross-references use the original **§-numbers**; the [section map](README.md#section-map) says which file each lives in.

## 10. Index B-tree pages — types `0x0103` (node) and `0x0104` (leaf)

### 10.1 Header

| Offset | Size | Meaning |
| --- | --- | --- |
| `0x00` | 2 | Page type (`0x0103` node / `0x0104` leaf; bytes `03 01` / `04 01`) |
| `0x02` | 2 | Free-space count — bytes still free on the page |
| `0x04` | 4 | Owning table TDEF page |
| `0x08` | 4 | **The 4-byte field Jet4 inserted** right after the owner — purpose unknown, **`0` observed** on every ACE- and LibRed-written index page. ACE does not read it, and a compact writes zero (verified). Inserting it here is what pushes prev/next/tail/compress down by 4 vs Jet3 (see the Jet3→Jet4 note under `0x1B`). |
| `0x0C` | 4 | **Previous leaf page** (`0` on the first/leftmost leaf), little-endian. **Verified against ACE:** on an ACE-built split index the higher-key leaf's `0x0C` points back at the lower-key leaf. A node that has split carries the same link to its left sibling at the same level (§10.5); the root never has one. |
| `0x10` | 4 | **Next leaf page** (`0` on the last/rightmost leaf), little-endian; on a split node, its right sibling. **Verified against ACE — and load-bearing:** Access's full-table `COUNT(*)`/scan descends to the leftmost leaf and walks this forward chain. If it is wrong (e.g. `next` written at `0x0C`), Access stops after the first leaf and **silently sees only those rows** — a data-loss/corruption hazard, since it then treats the rest of the table's space as free. LibRed maintains `0x0C`/`0x10` across splits (§10.5). (This is **Jet3's `0x0C` next-pointer shifted +4**; the child-tail that mdbtools lists at `0x10` is the *Jet3* tail position — in Jet4 it too shifted to `0x14`.) |
| `0x14` | 4 | **Child-tail** page (node pages: the rightmost child, referenced by no entry). **Verified** for Jet4/ACE: the tail pointer read here drives correct multi-level traversal. This is **Jet3's `0x10` tail shifted +4** by the `0x08` insertion, which is exactly why mdbtools (Jet3) documents the tail at `0x10`. |
| `0x18` | 2 | Compressed-byte count (shared key prefix length, §10.3). Jet3's `0x14`, shifted +4. |
| `0x1A` | 1 | The **1-byte field Jet4 inserted** just before the bitmask. The page's **height above the leaves**: `0` on a leaf, `1` on a node over leaves, `2` on the node over those (verified to height 2). **Required only for leaves (verified):** writing `0x01` on a *leaf* makes ACE fail to open the whole database (`"could not find the object 'Databases'"`). **Node value is cosmetic (verified):** with correct leaf-chain offsets, nodes written with `0x1A=0` *and* prefix-compressed still give ACE the right `COUNT`/`SUM`, so Access reads a node's tail child regardless; leaf vs node is told by the page type at `0x00`. LibRed still writes the height to match ACE byte-for-byte, but the only hard requirements are the leaf-chain offsets and a *leaf's* `0x1A=0`. |
| `0x1B` | … | Entry-position bitmask. mdbtools **version-labels** this: bitmask at `0x16` (Jet3) / **`0x1B` (Jet4)**. The `+5` Jet3→Jet4 shift is **fully decomposed**: a **4-byte field inserted at `0x08`** (right after the owner) plus the **1-byte B-tree level at `0x1A`** = `+5`. Everything between is Jet3's field shifted by 4 (Jet3 → Jet4): prev `0x08`→`0x0C`, next `0x0C`→`0x10`, child-tail `0x10`→`0x14`, compressed count `0x14`→`0x18`, and the mask `0x16`→`0x1B`, the level accounting for its extra `+1`. No unexplained bytes remain in this header. (The Jet4 *positions* are ACE-verified; that these are exactly the bytes Jet3 lacks is not yet confirmed against a real Jet3 index page.) |
| `0x1E0` | — | Start of entry data |

> **"Lower-key" and "higher-key" above mean the stored key bytes, not the column value.** A descending key
> is the ascending key with every byte inverted (§10.4), so a DESC index's chain runs from the greatest
> value at the leftmost leaf to the least at the rightmost, and a range stated in values enters the tree at
> its **upper** bound. Entering at the lower bound instead lands past the range's entries, which are all
> behind it in the chain.

### 10.2 Entries

The entry bitmask (`0x1B` up to `0x1E0`) is a bitmap whose set bits, read in order, give the
**end offsets** of successive entries within the entry-data region. Entry `n` spans
`[prevEnd, end_n)` relative to `0x1E0` (first entry starts at 0).

**The bits run LSB-first within each byte**: bit `i` of the byte at `0x1B + i/8` is `i & 7`, so offset 0 is
the low bit of `0x1B` and offset 7 its high bit, offset 8 the low bit of `0x1C`, and so on.

Each entry ends with a **4-byte big-endian** trailing pointer:
- **Leaf:** `pointer` is a row id — page = `pointer >> 8`, row = `pointer & 0xFF`.
- **Node:** the trailing 4 bytes are the **child page**; recurse into it. After all entries,
  also recurse into the header's child-tail page (`0x14`).

> **Reader/traversal guardrails.** LibRed validates every page number before I/O, requires page type
> `0x0103`/`0x0104` and a consistent owning TDEF, bounds every bitmask-derived entry before reading its
> 4-byte trailer *after reconstruction* (§10.3), and requires the compressed prefix to fit the first
> entry. Node child/tail, leaf
> previous/next, and indexed-row page pointers are checked against the file's page range; optional leaf
> links must be zero or name an in-file page. Point/range seeks bound the walk by counting rather than by
> remembering pages: a descent deeper than any real tree, or a leaf chain longer than the file has pages, is a
> cycle. The full index cursor uses an iterative ordered walk that rejects a repeated page, avoiding recursive
> stack exhaustion. Keys must not descend wherever they are decoded — every page a seek reads and every leaf
> the cursor walks. A followed leaf link must
> resolve to another leaf of the same owner. Insert, delete, split propagation, and leaf-link mutation
> revalidate the target page at the final read-modify-write boundary, including its expected leaf/node
> role; this avoids relying on an earlier descent check if the file changed between reads. Violations
> are reported as `InvalidDataException`.

### 10.3 Prefix compression

Entries on a page share a leading prefix of `compressedByteCount` (`0x18`) bytes. The **first** entry is
stored in full; its first `compressedByteCount` bytes are the shared prefix, which every subsequent entry
omits. Reconstruct: `fullEntry = prefix ++ stored`.

> **The prefix covers the entry whole — it can reach into the trailer.** A reader that assumes the trailing
> pointer is never compressed rejects pages ACE writes. When many rows share a key they are also
> consecutive on one data page, so the trailer's leading bytes are common too and ACE compresses them away.
> A leaf holding 500 rows all keyed `"same"`:
>
> ```
> compressedByteCount = 9
> entry 0 (11 bytes)   7F 6B 4A 60 51 01 00 | 00 01 62 00     key "same", then row (page 354, row 0)
> entry 1  (2 bytes)                     62 01               → prefix ++ 62 01 = … 00 01 62 01, row 1
> entry 2  (2 bytes)                     62 02               → row 2
> ```
>
> The prefix `7F 6B 4A 60 51 01 00 00 01` is the seven-byte key **plus the first two bytes of the trailer**,
> leaving two stored bytes per entry. So **size limits apply to the reconstructed entry, never to what is
> stored** — a stored entry may be shorter than the 4-byte trailer, and the key may be empty. Take both the
> key and the trailer from the reconstruction. Likewise `compressedByteCount` is bounded by the first
> entry's **whole** length, not by its key. A reader that bounds it by the key refuses any index with ~500 or
> more equal keys, which is ordinary for a non-unique index.

> **Compression is optional on leaves.** A `compressedByteCount` of 0 (every entry stored in full)
> is a valid *leaf* that Access reads without complaint (verified). **Node (`0x0103`) pages follow the same cycle as leaves** (below): a node is written
> uncompressed until it fills, compressed in place when it does, and split when that is not enough, both halves
> then written at the largest prefix they share. So the node of a small two-level tree reads `0x18 = 0` — it has
> never filled — while the halves of a split node carry a prefix (verified: 16 separators at prefix 0 with 176
> bytes free, then a 17th splits it into two nodes of 8 at prefix 1). Compression is not load-bearing on a node
> either: with correct leaf-chain offsets, nodes compressed and `0x1A=0` still give Access the right
> `COUNT`/`SUM`, and a broken tail descent points at the leaf-chain offsets (§10.1), not at node compression.
>
> **A leaf with ≤ 1 entry writes `0x18 = 0`.** Prefix compression describes a prefix *shared across
> entries*, so with zero or one entry there is nothing to share — ACE writes `compressedByteCount = 0`,
> not the sole key's whole length (which is what a naive `CommonPrefixLength(key, key)` gives) — a fresh
> root leaf holding a single key, e.g. the rebuild in §3.8 (verified vs ACE). A **delete** is different: a leaf
> keeps the prefix it is stored at however few entries are left — one entry at prefix 3 stays at 3 — and one a
> delete empties is written once more, holding no entry at that prefix with its mask clear, before it leaves
> the tree (measured; §10.4d).
>
> **A leaf is compressed only when it fills, and split only when compressing is not enough.** The prefix is
> not a property recomputed on every write; it is applied once, in place, at the moment the page can no
> longer take the next entry. A sequential load runs the cycle twice:
>
> | after | page | prefix | entries | free |
> | ---: | --- | ---: | ---: | ---: |
> | 400 rows | `p353` | 0 | 400 | 16 |
> | 410 rows | `p353` | **3** | 410 | **1153** |
> | 600 rows | `p353` | 3 | 600 | 13 |
> | 610 rows | `p359` / `p360` | 3 / **0** | 602 / 8 | 1 / 3544 |
> | 1000 rows | `p360` | 0 | 398 | 34 |
> | 1010 rows | `p360` | **3** | 408 | **1165** |
> | 1210 rows | `p360` / `p364` | 3 / **0** | 602 / 6 | 1 / 3562 |
>
> So: fill uncompressed at 9 bytes an entry; at ~400 entries the page is full, so **rewrite it in place**
> with the shared prefix, which drops entries to 6 bytes and hands back about 1,150 of the 4,080; keep
> filling to ~602; then split. The split is the right-edge one (§10.5), so the old page stays full and the
> new one starts **empty and uncompressed**, beginning the cycle again. Compressing buys roughly 50% more
> entries before a split, and a page that never fills never pays for compression at all.
>
> This is why a sequentially loaded index reads `3, 3, 0` — two pages through the full cycle, and a tail
> still in its uncompressed phase. Descending and random loads read `3, 3, 3, 3`, because a middle split
> computes the prefix for both halves as it writes them.
>
> End state alone misleads: a leaf that has never filled is uncompressed under ACE too. And recomputing the
> prefix on split while keeping it on append is wrong — pages then fill uncompressed and split without ever
> being compressed, giving 4 leaves and 11,820 bytes against ACE's 3 and 11,334.
>
> **A new maximum that would lower a compressed leaf's prefix splits it.** Once a leaf is compressed, an entry
> appended at its right edge that shares less with its first entry than the stored prefix does not bring the
> page down to the shorter prefix, even where every entry would fit there: the page keeps its entries at its
> prefix and the right-edge split starts the next page with the new entry (measured: a leaf of one key at
> prefix 7, given the next key, ends at the old key's last entry; a leaf at prefix 6 holding 594 entries of one
> key does the same, where prefix 4 would have taken 128 more). Where the shorter
> prefix would not fit either, the split falls in the same place, so this only shows when it would.
>
> **Building an index follows the same rule** (verified): `CREATE INDEX` over a table's rows writes each leaf
> at the prefix its filling reached, so an index whose entries all fit one page uncompressed is written
> uncompressed — eleven text keys sharing ten bytes land at prefix `0` — however much they share. The whole
> tree it writes is the one sequential inserts leave (§10.5).

### 10.4 Key encoding (order-preserving)

Each key column is encoded so that raw byte comparison equals value comparison. LibRed both
**decodes** and **encodes** these keys through `IndexKeyCodec`, which also owns their layout,
length limit and truncation checksum, so it can insert
into an index. The encoder is verified **byte-for-byte against Access**: re-encoding the value
decoded from Access's own stored key reproduces the exact bytes, and after a LibRed insert
Access satisfies an indexed primary-key seek over the entry LibRed wrote.

> **The text weights below are one specific collation: General, version 0.** A text column's collation is
> the `(LANGID, sort id, version)` triple in its descriptor at `0x0B`–`0x0E` (§3.4) — here
> (1033, 0, **0**), the Access 2000–2007 order Access later renamed "General legacy". The other orders use
> the *same framing* and different weights: see **Two General orders** and **Locale-specific orders** below.
> Encoding must **gate on the whole triple** rather than assume, which is what `IndexKeyCodec` does — it
> throws on anything it has no table for instead of emitting General bytes. That matters more than it
> sounds: a wrong key does not fail, it silently disagrees with ACE's.

Every column — Yes/No included — is prefixed by a **flag byte**:

| | Ascending | Descending |
| --- | --- | --- |
| value present | `0x7F` | `0x80` |
| null | `0x00` | `0xFF` |

Then the value, transformed. **The value keyed is the value the row stores** (verified vs ACE): a Boolean in a
numeric column keys as the `-1`/`0` the row holds, and a short value in a fixed `BINARY(n)` column keys zero-padded
to `n` bytes, as page-01 stores it. LibRed builds the row and every key from one conversion,
`JetTypeCodec.ToStoredValue`.

- **Integers** (Int16/Int32) and **Currency** (int64): big-endian, with the **sign bit of
  the first byte flipped**. Descending additionally inverts all bytes. (Decode reverses this.)
- **Byte**: the raw byte, with **no** sign flip — Jet's `BYTE` is unsigned, so flipping would sort 128–255
  before 0–127. Verified against ACE on an indexed `BYTE` column, values either side of 128.
- **Single / Double / DateTime** (IEEE): if non-negative, flip the first bit; if negative,
  invert all bytes (ascending). Decode: first byte's top bit set ⇒ was positive (un-flip);
  else ⇒ was negative (invert all). DateTime is the resulting double via the OLE epoch.
- **FixedPoint (Numeric/Decimal)**: a 17-byte body — a **sign byte** followed by the value's
  **16-byte big-endian unscaled magnitude** (`|value| × 10^scale`, the same integer the row codec
  stores; §5). A non-negative value uses sign `0xFF`; a **negative value is the bitwise complement
  of the whole 17-byte positive form** (sign becomes `0x00`, magnitude one's-complemented). Byte
  order therefore equals numeric order: negatives (`0x00`) precede non-negatives (`0xFF`), and
  complementing makes a larger magnitude sort earlier among the negatives. Zero encodes as positive,
  **except a negative zero**: a value too small for the scale (`-0.00001` in `DECIMAL(18,4)`) truncates to
  magnitude 0 and ACE keeps its sign, in the row (sign byte `0x80`, §5) and in the key (`7F 00 FF…FF`)
  (verified). ACE's own `= 0` and `< 0` both exclude that row. Descending inverts all bytes as usual.
  Verified byte-for-byte vs ACE, ascending and descending; e.g. at scale 4, `1.0` → `7F FF 00…002710` (10000) and
  `-1.0` → `7F 00 FF…FFD8EF` (`~10000`).
- **Boolean (Yes/No):** the flag byte, then one byte: ascending `7F 00` = true, `7F FF` = false (true
  sorts first); descending inverts both, `80 FF` = true, `80 00` = false (verified vs ACE, byte for byte in
  both directions). The value is Access truthiness: `-1`, `1` and `7` all key as true. A Yes/No column
  cannot be null, so the null flag does not occur.
- **Memo (Long Text)** is **indexable** in Access (`CREATE INDEX` on a memo column succeeds — only
  `OLE Object` and BigBinary are rejected, *"Invalid field definition … in definition of index or
  relationship"*). ACE refuses an OLE column on **every** route into an index: `CREATE INDEX`, a
  `PRIMARY KEY` or `UNIQUE` constraint in `CREATE TABLE` or added by `ALTER TABLE`, a foreign key in either
  place (before its type match is checked), and `ALTER COLUMN` of an indexed column to OLE. It refuses up
  front and leaves nothing behind — no table from a refused `CREATE TABLE`, the column and its index unchanged
  after a refused `ALTER`. A BigBinary column (`0x11`, [§6](data-types.md)) is refused the same way on
  `CREATE INDEX`, `PRIMARY KEY` and `UNIQUE` in `CREATE TABLE`, a foreign key, and `ALTER COLUMN` to it.
  Its key is the **ordinary Text collation key over the value's first 255 characters** — verified
  byte-for-byte vs ACE: a 256- or 300-character memo yields exactly the key of
  its 255-character prefix, so two memos differing only past character 255 share a key (fine for a
  non-unique index). Index keys are therefore encoded from the **logical** row values, before memo/OLE
  values are materialised into their `LongValueStore.DescriptorValue`s.
> **Two General orders, two weight tables.** Everything in this Text section describes **General-Legacy**
> (sort-order version `0`). The Access-2010+ **General** order (version `1`, the byte at column `0x0E` /
> page-0 `0x71`) uses the *same framing* — start flag, primary weights, `0x01`, secondary section, inline
> word-sort records, `0x00` — but different weights:
>
> | | General-Legacy (v0) | General (v1) |
> |---|---|---|
> | primary | **1 byte**, a Jet-era compaction | **2 bytes**: the Windows NLS `(Script Member, Alphabetic Weight)` verbatim |
> | secondary | the NLS Diacritic Weight | the same |
> | inline position | counts primary **weights** | the same (so `O'Brien` is `0x0B` in both, though v1 has emitted twice as many bytes) |
> | soft hyphen | inline record, code `0x83` | wholly ignorable, no record |
>
> **v0 is the NT4-era NLS order, renumbered into one byte.** v1 could be *identified* because its primaries
> are the NLS `(SM, AW)` pair verbatim; v0's are a Jet-specific compaction, so its table is measured
> character by character instead. But the compaction is **order-preserving** against the primaries of the
> **Windows NT 4.0 – Server 2003** table (the generation contemporary with Jet 3.5/Access 97 and Jet 4/Access
> 2000): v0's bytes keep nearly every NT4 strict ordering and nearly every NT4 tie. By block:
>
> | | agreement |
> |---|---|
> | Cyrillic, Greek, Hebrew, both Latin extensions, punctuation, currency, letterlike, number forms, spacing modifiers, fullwidth | **100%** — every block, every pair |
> | Latin-1 + ASCII | all but one pair; the single exception is `U+0651`, whose `FF FF` is not a primary at all — see the shadda rule below |
> | Arabic | all but two pairs — the only script where Jet genuinely renumbered against NLS |
>
> So the `+2` stride, the gaps that became language-letter insertion slots, and the `0x79` page for
> non-Latin scripts are all one decision: **compact the NT4 primary order into a byte, leaving room**.
> Jet also *narrowed* it — most characters v0 treats as ignorable are unweighted in the NT4 table too, but
> about one in six is weighted by NLS and dropped by Jet, an editorial choice of Jet's own.
>
> v1's table is **very nearly** the Windows Server 2008 sorting weight table, frozen. The discriminators
> against neighbouring Windows tables include `1` = `13 25` vs `13 26`, its DW `2` vs `3`, and `½` =
> `13 24 214` vs `13 17 2`. Access 2010 shipped with the then-current weights and froze them when Windows 7/8
> moved them — the "major NLS version, re-index everything" event described in [MS-UCODEREF] and *Handling
> Sorting in Your Applications*.
>
> **"Very nearly" is load-bearing.** Across the BMP the published file is not what ACE carries everywhere: it
> is wrong about 501 characters, plus 5,082 that ACE treats as wholly ignorable and the published file has no
> entry for at all. The disagreements are concentrated in scripts added or reweighted after Server 2008 — ACE
> gives Balinese and Canadian syllabics *Latin* weights — and in the Arabic harakat and several ligature
> blocks. LibRed therefore embeds the differences as **measured overrides** (`SortKeyTableV1Overrides.bin`,
> 2.0 KB) on top of the published table.
>
> An override records the primary and secondary bytes **raw**, not as `(SM, AW, DW)` weights, because that
> reading assumes every primary is a two-byte pair carrying one secondary and ACE breaks it both ways: the
> Arabic harakat have a secondary and *no primary* (`U+064C` is `7F 01 56 00`), and the Lao vowel signs take
> a **one-byte** primary (`U+0EB0` is `7F 41 01 0A 00`). A primary byte can even *be* `0x01`: `U+0385`,
> `U+1B3B` and `U+FC25` weigh `07 53 01`, and `U+FC33` and `U+FCC2` weigh `29 0B 01`, so the section
> delimiter is the **last** `0x01` in a key, not the first. Splitting at the first makes those five look like
> a key with an extra section bolted on; in combination (`aX`, `Xa`, `XaX`) they are ordinary two-weight
> expansions.
>
> This also explains the framing generally: **script member 6 is the word-sort class**, and the apostrophe's
> `0x80` and hyphen's `0x82` inline codes are simply their Alphabetic Weights — so the inline record is
> `<position:16> <SM> <AW>`, not a bespoke Access encoding. And because the NLS **Case Weight** is the
> tertiary section this format truncates, case *and* character width fold for free (`Ａ` U+FF21 and `A` share
> the primary `0E02` and differ only in that discarded weight).
>
> **The position is a 16-bit field, big-endian, with bit 15 set** — `0x80` is not a marker byte.
> [MS-UCODEREF]'s *GetWindowsSortKey* pseudocode states it: `SpecialWeightType` is `(Position: 16 bit
> integer, ScriptMember, PrimaryWeight)`, emitted as `Byte1 = Position >> 8`, `Byte2 = Position & 0xff`, then
> the two weights.
>
> The two readings agree below `0x100` and diverge above it, and the offset `0x07 + 4 x position` passes
> `0xFF` at position 62. So a hyphen at character 63 is `81 03`, at 200 `83 27`, at 250 `83 EF` — verified
> against ACE under both orders.
>
> Reading `0x80` as a marker byte and truncating the position gives the right key for every single character
> and every short string — the field only overflows past character 62 — and a silently wrong key for any
> longer value containing an apostrophe or hyphen. A hyphenated name in a 255-character column is enough, and
> no per-character sweep can show it.
>
> **French is the diacritic section written BACKWARDS — no tailored letter at all.** The same pseudocode has
> an `IsReverseDW` flag whose rule is: drop the run of default diacritics from the **left** rather than the
> right, and write what remains **right to left**. Verified against ACE byte for byte:
>
> | | diacritics | trimmed | stored |
> |---|---|---|---|
> | `coté` | `02 02 02 0E` | `0E` | `01 0E 00` |
> | `côte` | `02 12 02 02` | `12 02 02` | `01 02 02 12 00` |
> | `côté` | `02 12 02 0E` | `12 02 0E` | `01 0E 02 12 00` |
>
> So French orders by the LAST accent — `cote < côte < coté < côté`, where General gives
> `cote < coté < côte < côté`. LibRed matches ACE (verified).
>
> A word with ONE accent encodes identically under French and General, so only a multi-accent word shows the
> difference — the same shape of blind spot as the inline position field above.
>
> **And the `01 01 01` before a word-sort record is three SECTION SEPARATORS, not an introducer.** The same
> pseudocode gives the full frame as
>
> ```
> primaries  01  diacritics  01  case-weights  01  extra-weights  01  special-weights  00
> ```
>
> Access emits that frame with the **case-weight section empty**, which is why case and character width fold:
> width lives in bit 0 of the Case Weight, and Access never writes that section. So the run of three is
> end-of-diacritics, an empty case section, an empty extra section — and it shortens to `FF 01` when a kana section fills the extra slot.
> `MIN_DW = 2` in the same source is the `0x02` default secondary whose trailing run gets trimmed.
>
> Three more things that source settles, or usefully fails to:
>
> - **The contraction limit corroborates v0's provenance.** It supports only 2- and 3-character
>   contractions on NT4 through Server 2003, and 4- to 8-character ones from Vista. Every v0 tailoring tops
>   out at three (Hungarian `ggy`), matching the generation the weight-table comparison identifies.
> - **The `FD FF` Han primary is NOT the Windows 7 three-byte weight.** That feature emits `SM PW DW` —
>   *three* bytes, with the diacritic moved into the primary and omitted from its own section — and arrived
>   in Windows 7 / Server 2008 R2, *after* the table Access froze. ACE's is four bytes and is the older
>   extension-marker shape, alongside `SCRIPT_MEMBER_EXT_A` / `PRIMARY_WEIGHT_EXT_A`. Consistent with the
>   freeze; the measured bytes stand.
> - **Access PACKS the East Asia extra weights where Windows does not.** The specification gives one byte per
>   character per group (`W6`, `W7`, trailing `0xE4` trimmed, `0xFF` between). Access instead packs the kana
>   flags three to a byte (below). So the kana section is a compacted variant of the documented structure
>   rather than the structure itself.
>
> **Nothing in that source covers the 510-byte cap, truncation or the checksum below.** Those are Jet/ACE
> inventions with no Windows counterpart.
>
> LibRed encodes both: `JetTextCollation` (v0, a measured table) and `JetTextCollationV1` (v1, the published
> table plus the measured overrides — see `tools/sortkey-table/generate.ps1`), sharing `JetKanaSection`.
> **Both cover the whole Basic Multilingual Plane**: every key byte-for-byte what ACE stores, nothing refused
> and nothing left unhandled. Under v1 only the six orders with a version-1 table are encodable; any other
> LANGID declared at version 1 is refused. ACE resolves such a declaration to a version-0 order instead, not to
> General v1, but nothing ACE produces carries one ([§3.4](page-02b-columns.md#34-column-descriptor-25-bytes)).
>
> **Above the BMP** the two orders disagree completely. **v0 ignores astral characters entirely** — every one
> gets the empty key `7F 01 00`, so under General Legacy an astral character is invisible to the index. **v1 weighs both surrogate halves**, each
> looked up in the table like any other character: `U+10000` is `7F B002 B4F8 01 3F 3F 00`, the high surrogate
> `D800` weighing `B002` and the low `DC00` weighing `B4F8`.
>
> Only the high surrogates up to `U+D87F` carry weights. From **plane 3 upward the high half is ignorable**
> and the low one stands alone — `U+30000` is `7F B4F8 01 3F 00`, and `U+31000`, `U+34000` and `U+40000` give
> the same. So planes 1 and 2 are fully distinguished, while planes 3 to 16 collapse onto **1,024 keys** and
> any two code points there congruent mod `0x400` share one.
>
> So a v1 encoder treats an **unweighted surrogate as ignorable rather than an error**. The tempting reading
> of planes 3 and up — "the high surrogate contributes nothing" — is wrong: skipping every high surrogate
> breaks every character of planes 1 and 2.

- **Text:** Jet's "General" collation. The key is the start flag, then one or two
  **primary-weight** bytes per character, then a `01 00` terminator. Weights are **case-folded**
  (lowercase weighs the same as uppercase), **trailing spaces are dropped**, and an internal
  space weighs `0x07`. Most characters weigh one byte; `^ _ \` { | } ~` weigh two (sharing the
  `0x2B` page). The weight table is a fixed lookup (A=`4A`, B=`4C`, C=`4D`, …, digits step by two
  from `0x36`), **verified byte-for-byte against the ACE engine** over printable ASCII and
  implemented by `JetTextCollation` — so LibRed can *write* ASCII text index keys (e.g. a
  string primary key). Decoding remains lossy (case is discarded — that is why a text primary key
  treats `'A'` and `'a'` as duplicates).

  **Twenty characters are "ignorable"** (so `O'Brien` sorts next to `OBrien`): they add **no
  primary weight**, but each appends an inline record to a trailing section.

  > Sixty across the BMP — the twenty below, and forty more in the embedded table (CJK and fullwidth
  > punctuation, further dashes and quotation forms).
  >
  > The twenty and their codes, verified alone and inside a word: apostrophe `0x80`, hyphen `0x82`, soft
  > hyphen `0x83`, `U+2010` `0x84`, `U+2011` `0x85`, `U+2027` `0x86`, `U+2043` `0x87`, `U+2012` `0x88`,
  > `U+2013` `0x89`, `U+2014` `0x8B`, `U+2015` `0x8C`, and the Arabic harakat `U+064B`–`U+0650` and `U+0652`
  > running `0xA0`–`0xA6`. **The fullwidth apostrophe and hyphen share their ASCII counterparts' codes
  > exactly** (`U+FF07` = `0x80`, `U+FF0D` = `0x82`) — the one place fullwidth really does collapse onto
  > ASCII, unlike the letters. `0x8A` is unused by any measured character.

  After the primary's `0x01` end marker, if any ignorable char is present the key adds `01 01 01` once,
  then per ignorable char four bytes `80 <pos> 06 <code>`, then the final `00`. `<pos> = 0x07 + 4 × (count
  of **primary weights** emitted before it)` and `<code>` is `0x80` for apostrophe / `0x82` for
  hyphen — verified against ACE (e.g. `ANNE-MARIE` → `… 80 17 06 82 …`, the hyphen at position 4;
  `Aß-B` → `7F 4A 6B 6B 4C 01 01 01 01 80 13 06 82 00`, hyphen at position **3** because ß expands to
  two weights `S`+`S`).

  > **Weights, not bytes.** The two agree for everything Latin, so only a two-byte weight tells them apart:
  > `£-` puts the hyphen at `0x0B` (`0x07 + 4×1`) although `£` is `34 A7`, and `©`, `½`, `Ω`, `б` all behave
  > the same, while `£A-` is `0x0F`. So both the secondary section and this one index by weight.
  >
  > **A combining mark with nothing before it takes no position.** Its secondary goes to the first weight in
  > place of that weight's default — U+0301 + `a` is `7F 4A 01 0C`, U+0301 twice + `a` is `… 01 18`, and U+0301
  > alone `7F 01 0C 00`. A first letter with an accent of its own keeps it, and the marks' secondary stands before
  > it as a slot of its own: U+0301 + `á` is `… 01 0C 0E`, U+0301 + `ä` `… 01 0C 13`, U+0308 twice + `á`
  > `… 01 22 0E`. Either way an apostrophe or hyphen after U+0301 + `a` sits at `0x0B`, as after `a` alone
  > (measured, both orders). A mark after a base folds into it and takes none either (`x`+U+0301+`a'b` puts the apostrophe
  > at `0x0F`).
  >
  > **Except a version-1 Han character, which counts twice here.** Its four-byte `FD FF AW DW` primary takes
  > two positions — `人-` puts the hyphen at `0x0F`, `人人-` at `0x17` — though it takes a single secondary
  > slot. It is not a byte count halved: a one-byte version-1 primary (a Lao vowel) still counts once, and a
  > Hangul syllable, a jamo and a kana once each. Version 0's Han weights are two bytes and count once.

  > **Why those two characters specifically:** this is Windows' documented **word sort**, the default for
  > the NLS sorting functions — *"all punctuation marks and other nonalphanumeric characters, except for the
  > hyphen and the apostrophe, come before any alphanumeric character. The hyphen and the apostrophe are
  > treated differently … to ensure that words such as 'coop' and 'co-op' stay together in a sorted list"*
  > ([Handling Sorting in Your Applications](https://learn.microsoft.com/en-us/windows/win32/intl/handling-sorting-in-your-applications)).
  > The alternative, `SORT_STRINGSORT`, treats both as ordinary punctuation sorting before alphanumerics —
  > which is *not* what ACE's keys show. So the ignorable pair is the platform default rather than an Access
  > invention. (The soft hyphen `U+00AD`, code `0x83`, is ignorable for a different reason: it carries no
  > weight of its own. The same page notes the Arabic kashida likewise produces no sort-key value.)

  **The shadda `U+0651` doubles the preceding weight.** The Arabic harakat `U+064B`–`U+0650` and `U+0652`
  are ordinary ignorables with inline codes `0xA0`–`0xA6`. `U+0651`, sitting in the middle of that run, is
  not: it marks a **doubled consonant**, and ACE sorts it as exactly that — it re-emits, in the primary
  section, whatever the character immediately before it contributed, carrying the default secondary `0x02`:

  | | ACE key | the shadda's own weight |
  |---|---|---|
  | `U+0645 U+0651` | `7F 79C6 79C6 01 08 00` | `79 C6` — the meem's primary |
  | `U+0627 U+0651` | `7F 79AB 79AB 01 08 00` | `79 AB` — the alef's, so it is not one fixed value |
  | `U+0645 U+064E U+0651` | `7F 79C6 06A3 01 08 01 01 01 800B 06A3 00` | `06 A3` — the **fatha's inline `<06 code>` pair**, lifted out of the trailing record |
  | `U+0645 U+0651 U+0651` | `7F 79C6 79C6 79C6 01 08 00` | each shadda doubles what now precedes it |
  | `U+0651 U+0645` | `7F FFFF 79C6 01 08 00` | nothing precedes: `FF FF`, and **no secondary slot** — one secondary for two primaries |

  So `FF FF` is what a shadda weighs only when there is nothing to double, which is the one form a
  per-character table can hold for it — and why it appears as an anomaly against NLS above. Same shape as
  the kana prolonged sound mark: a mark whose weight is a function of its neighbour cannot be tabulated per
  character. Verified against ACE.

  **Latin-1 punctuation and symbols** weigh two bytes, in groups that mirror the Win32 NLS primary order
  in ACE's own compacted numbering — measured from ACE's stored keys character by character:
  `¡ ¦ ¨ ¯ ´ ¸ ¿` = `2B 10`…`2B 16` (continuing the `^_\`{|}~` group);
  `± « » × ÷` = `33 04/05/07/09/0A`; `¢ £ ¤ ¥ § © ¬ ® ° µ ¶ ·` = `34 A6`…`34 B1`;
  `¼ ½ ¾` = `37 12/16/1A`. The **ordinal indicators** `ª`/`º` are not symbols at all: they take their base
  letter's primary with a distinguishing **secondary** `0x03` (`ª` = `7F 4A 01 03 00`), like an accent.
  The **superscript digits** `¹ ² ³` take the *same* primary as `1 2 3` with no distinguishing secondary, so
  ACE sorts and compares them **equal** to the base digit (`¹` and `1` are both `7F 38 01 00`) — which makes
  them duplicates in a unique index. The **soft hyphen** `U+00AD` is a third ignorable, code `0x83`
  (alongside apostrophe `0x80` and hyphen `0x82`).

  > **Width and case insensitivity are a consequence of the truncated key, not a normalisation pass.**
  > A Win32 NLS sort key carries case *and* width in its **tertiary** section, which this format discards:
  > `LCMapStringEx` gives `Ａ` (U+FF21) and `A` the identical primary `0E02`, differing only at the tertiary
  > weight. So full-width forms, half-width katakana, and case all collapse for free. ACE does **not**
  > pre-map with `LCMAP_HALFWIDTH`: `U+3000` (ideographic space) keeps its own key `7F 07 01 00` rather than
  > becoming a space and being dropped by the trailing-space trim, which is what a width pre-mapping would
  > produce. Ligatures need no special handling either — NLS itself expands `ﬁ` to `f` + `i`.

  **The long s `ſ` (U+017F) is a letter of its own**, not a fold onto `s`: it takes the two-byte primary
  `6C 06` — the S–T gap — in **every** v0 order measured, General included.
  Uppercasing it invariantly gives `S`, so it has to be matched on the original character or the
  distinction is lost.

  **A few letters expand to multiple base letters** (each expanded letter weighs its normal primary,
  no accent): `ß`→`SS`, `Þ`/`þ`→`TH`, `Æ`→`AE` — verified against ACE (`ß` = `7F 6B 6B 01 00`, same as
  `SS`). Because the ignorable-position count is by primary byte, an expansion counts as its expanded
  length (above).

  > **General v0 covers the whole Basic Multilingual Plane.** Every character ACE stores a key for, LibRed
  > encodes identically.
  >
  > **The control characters, DEL and `U+FEFF` are outside the measured table** and follow three rules,
  > verified against ACE for all 66, alone and between two letters:
  >
  > | | v0 key |
  > |---|---|
  > | `U+0000`, `U+FEFF` | wholly ignorable — no weight and no record, so `a␀b` keys as `ab` |
  > | tab, LF, VT, FF, CR (`U+0009`–`000D`) | a two-byte primary `08 03`–`08 07`, default secondary |
  > | the other 60 (`U+0001`–`0008`, `U+000E`–`001F`, `U+007F`, `U+0080`–`009F`) | word-sort ignorables: an inline record `80 <pos> 06 <code>`, codes `0x03`–`0x3D` consecutive in code-point order |
  >
  > So `U+0001` is `7F 01 01 01 01 80 07 06 03 00` alone and tab is `7F 08 03 01 00`. General v1 keys all 66
  > from the published table, also verified against ACE.
  > The weights are in an embedded resource (`SortKeyTableV0.bin`, 74 KB): 63,105 of them, 19,186 ignorable,
  > plus 40 word-sort ignorables and 276 kana — far past anything hand-maintainable. Most of v1's table can
  > be embedded from a published Microsoft file; v0's cannot at all, since its primaries are a Jet compaction
  > rather than the NLS weights, so **ACE itself is the source**: the table is ACE's stored key for every code
  > point in an indexed text column. Non-Latin scripts nearly all live on the same **two-byte `0x79` page**
  > the locale tailorings use for letters sorting after Z.
  >
  > Regenerating either table must run with the resource being replaced **suppressed**
  > (`JetTextCollationV1Overrides.Suppressed`): v1's records where the encoder *disagrees* with ACE, so an
  > encoder that already consults it finds no disagreements and writes an empty file.
  >
  > **ACE weighs every CJK ideograph and the entire private-use area** — `U+5000`–`8FFF`, `B000`–`CFFF` and
  > `E000`–`EFFF` are 4,096 for 4,096, none of it ignorable. And across all 65,536 code points **ACE refuses
  > exactly one**.
  >
  > **Kana are their own mechanism.** A kana takes the two-byte primary `7F <sound>`, and the key gains a
  > section of its own — so a single kana changes the shape of the whole key:
  >
  > ```
  > U+3042 あ    7F 7F 02 01 01 01 FF 02 80 FF 80 00
  > U+30A2 ア    7F 7F 02 01 01 01 FF 02 80 FF 80 00   identical: the two scripts fold together
  > U+FF71 ｱ    7F 7F 02 01 01 01 FF 02 80 FF 80 00   as does the halfwidth form
  > U+3041 ぁ    7F 7F 02 01 01 01 A0 FF 02 80 FF 80 00   the small form adds a flag byte
  > ```
  >
  > Hiragana, katakana and halfwidth katakana share a sound, so what separates them lives in a level this
  > format truncates — the same reason case and width fold. **Voicing is an ordinary secondary**: `03`
  > dakuten, `04` handakuten, so `かが` is secondaries `02 03`.
  >
  > **The small/normal flags are bit-packed.** Trailing normal forms are dropped, then what remains goes
  > three per byte, two bits each, most significant first, under a `10` marker in the byte's top two bits —
  > `11` normal, `10` small, `00` padding. One small kana is `A0`, "normal small" is `B8`, four kana take two
  > bytes with the marker repeated. Verified for every combination up to four kana.
  >
  > Two rules that only appear in multi-character strings. The **halfwidth voicing marks `U+FF9E`/`U+FF9F`
  > are combining** — measured alone they look ignorable, but ACE folds them into the preceding kana's
  > secondary, so `ﾆﾎﾝｺﾞ` is four primaries with secondaries `02 02 02 03`. And when a kana section is
  > present the **inline word-sort section is introduced by `FF 01`** rather than `01 01 01`.
  >
  > **The prolonged sound mark lengthens the preceding kana's VOWEL**, which is exactly what the character
  > means — `がー` is `7F 0A` then `7F 02`, "ga" lengthened by "a", *not* by "ga". So the vowel is a property
  > of each kana and has to be measured per character rather than derived. `ー` also inherits the preceding
  > kana's small flag (`ぁー` packs as small+small), and marks itself in **a second packed section** using
  > the same three-per-byte scheme with its own codes — ordinary `01`, prolonged `11`:
  >
  > ```
  > あー      [01,11]        10|01 11 00 = 9C          あーー    [01,11,11]  = 9F
  > あいー    [01,01,11]     10|01 01 11 = 97          あああー  [01,01,01,11] = 95 B0
  > ```
  >
  > So the section is `01 01 <small flags> FF <mark codes> 02 80 FF 80`. With no kana before it, `ー` is an
  > iteration mark instead (below).
  >
  > **Iteration marks repeat the weight before them.** `々`, `ゝ`/`ヽ`/`〱` and their voiced forms
  > `ゞ`/`ヾ`/`〲` — and, in version 1 only, `〻` and the Yi `ꀕ`, which version 0 ignores — weigh as a
  > **copy of the one weight the character before them contributed**, carrying the mark's *own* secondary:
  > `々` `05`, `ゝ` `02`, `ゞ` `03`, `〻` `05`, `ꀕ` `07`. The copy does not inherit the secondary it repeats:
  > `がゝ` is `が` twice with secondaries `03 02`, `é々` is `e` twice with `0E 05`. `ー` is one wherever it has
  > no kana to lengthen — `人ー` and `aー` double the character before. The rules, all measured against ACE
  > under both versions:
  >
  > - **After a kana the copy is a kana**: it joins the kana section with mark code `10` (`かゝ` closes
  >   `FF 98`, where `かー` closes `FF 9C`), inherits the small flag (`ゃゝ` packs small+small), and a
  >   following halfwidth voicing mark or long vowel mark reaches it (`ｶヽﾞ` voices the copy, `かゝー`
  >   lengthens it). `々` after a kana is a kana repeat too, with its own `05`.
  > - **A mark leaves what it copies unchanged**, so a chain repeats the same weight (`人々々`, `かゝゝ`), and
  >   a kana repeat after `ー` copies the last kana *letter*, not the vowel (`かーゝ` = `か`,`あ`,`か`).
  > - **Only a character that contributed exactly one weight can be copied** — or one inline record, whose
  >   `06 xx` pair then moves into the primaries (`'々`). After an expansion (`ß`, `æ`, a ligature), at the
  >   start of the string, or after a mark that found nothing, the mark weighs alone as its table's `FF FF`
  >   and leaves nothing to copy after it: `ß々`, `々々` and `ー々` keep `FF FF`. A character contributing
  >   nothing — a combining accent folding into the letter before, or an astral character in version 0 — is
  >   transparent: `e`+U+0301+`々` and `a𐀀々` copy the letter.
  > - **Version 1 copies the table's (script member, alphabetic weight) pair**, which is the primary itself
  >   except where the encoding rearranges it: a Han character encodes as `FD FF AW DW` and is copied as
  >   `05 AW` (`人々` = `FDFF3D26 053D`), a jamo encodes as `AW DW` and is copied as `04 AW` (`ᄀ々` =
  >   `C002 04C0`).
  > - **A locale that weighs the mark as a character of its own wins**: Japanese radical/stroke order gives
  >   `々` a radical weight, and `人々` is then two different weights.
  >
  > **Version 1 builds the kana section identically** — same sound weights, same framing, byte for byte:
  > ACE encodes `U+304C` as `7F 7F0A 01 03 0101 FF 02 80 FF 80 00` under both orders. The two versions
  > disagree about a great deal in the base table and about kana almost not at all, so `JetKanaSection` is
  > shared rather than duplicated. Two differences remain, both narrow:
  >
  > - A **compatibility form takes its base kana's sound in v1** and its own in v0. The circled katakana are
  >   the case: v1 weighs `㋐` as `ア` (`02`), where the v0 table holds `03` for it, and `46` and `2A` where
  >   v1 wants `03` and `04`. The enclosure itself rides along as the secondary, `EE`.
  > - Five kana are absent from the measured v0 table — the small hiragana ka and ke, and the katakana
  >   phonetic extensions. v1's own table classifies them under **script member 3**, whose `(AW, DW)` are the
  >   sound and voicing. The one fact it does not supply is the small flag, and that cannot be inferred from
  >   reaching that path: script member 3 also collects the circled forms, which are *not* small, and the
  >   iteration marks, the lone prolonged mark and the double hyphen, which are not kana letters at all and
  >   which ACE gives the unweighted `FF FF` primary and no kana section when they stand alone.
  >
  > **The closing `02 80 FF 80` grows with the kana** (measured to 44 kana, both orders): `02`, then one `80`
  > for every seven kana or part of seven, `FF`, and the same `80`s again — `02 80 FF 80` up to seven kana,
  > `02 8080 FF 8080` up to fourteen, `02 808080 FF 808080` up to 21. The count is of the kana entries alone, a
  > prolonged `ー` among them (`(かー)×8` is 16 entries and three `80`s), whatever else the string holds
  > (`a` + seven kana keeps one). Each `80` reads as seven one-bit codes under the `10` marker, all clear in every
  > string measured — hiragana, katakana, halfwidth, small and voiced alike; what they record is not established.
  >
  > Three categories that the Latin-1 range does not show:
  > - **Ignorable** — ACE stores *nothing at all* (key `7F 01 00`): no primary, not even a secondary slot.
  >   Romanian's comma-below `ș`/`ț` are in this class, which is why they appear to "keep General's weights":
  >   General has none for them. Ignorability held in every order measured.
  > - **Secondary-only** — a combining mark contributes a secondary and *no* primary (`7F 01 ss 00`). All of
  >   Hebrew's niqqud, the Cyrillic combining marks and three Greek ones work this way.
  > - **Locale-dependent expansion** — `Ǆ` is `D`+`Ž` (two weights, the caron on the second: `7F 4F 78 01 02
  >   14 00`), and `Ǣ` is `Æ` with a macron whose letters differ per locale — Icelandic gives it its own `Æ`
  >   at `79 04`. One weight where ACE uses two is silently wrong in any string with a later accent, so these
  >   are encoded by decomposition (below), never approximated.
  >
  > **Locales share the block tables**, because the departures from General are tiny: **27 entries in total
  > across every locale**, and most add only one or two over the entire extended range (Croatian eleven, the
  > outlier). Each is listed in that locale's tailoring, which is consulted first — Lithuanian retailors
  > fullwidth `Ｙ`, Ukrainian moves `ь`, Swedish puts wynn on `v` because it makes `w` a variant of `v`.
  > Estonian, by contrast, leaves fullwidth `Ｖ` on General's weight, so these really are per-locale facts
  > rather than a rule.
  >
  > **A ligature character weighs as its decomposition**, one component at a time — there is no ligature
  > mechanism in the format at all. `Ǆ` encodes exactly as the string `DŽ` (`7F 4F 78 01 02 14 00`), `Ǉ` as
  > `LJ`, `Ǳ` as `DZ`, and `Ǣ` as `ĀĒ` — the macron landing on *both* letters, hence `01 17 17`. Upper, title
  > and lower case forms are identical, case having folded. Appending an accented letter proves the weight
  > count: `Ǆé` is `7F 4F 78 51 01 02 14 0E 00`, three primaries and three secondaries.
  >
  > Two rules make this work under a tailoring. The components are weighed **individually and never re-enter
  > the contraction matcher** — expand `Ǳ` in a Hungarian database and its `dz` digraph would fire, giving
  > `50 03` where ACE stores `4F 78`. And the decomposition sits **below** the tailoring, because some locales
  > do not decompose: Icelandic's `Ǣ` is its own `Æ` plus a secondary, and Croatian's `Ǆ` is its single-letter
  > `dž`. The components do take the locale's letters, though — Slovenian's `Ǆ` is `D` plus *Slovenian's* `ž`.
  >
  > **Coverage is complete over that range: every character ACE encodes, for every order listed below.**
  > Nothing in it is refused and nothing disagrees with ACE.

  **Diacritic secondary weights**, each depending only on the mark and not the base letter — derived from
  ACE: acute `0x0E`, grave `0x0F`, **dot above `0x10`**, circumflex `0x12`,
  diaeresis `0x13`, **caron `0x14`**, **breve `0x15`**, **macron `0x17`**, tilde `0x19`, ring `0x1A`,
  **ogonek `0x1B`**, cedilla `0x1C`, **double acute `0x1D`**. Atomic letters that do not decompose carry one
  directly: `Ø`→`O`+`0x21`, `Ð`→`D`+`0x68`, **stroke** `Đ`→`D`+`0x1E`, `Ħ`→`H`+`0x1E`, `Ł`→`L`+`0x1F`,
  `Ŀ`→`L`+`0x11`, `ĸ`→`K`+`0x03`, `ŉ`→`N`+`0x48`. **Expansions**: `Æ`→`AE`, `ß`→`SS`, `Þ`→`TH`, `Ĳ`→`IJ`,
  `Œ`→`OE`. **Own primaries**: `ſ` `6C 06`, `ŋ` `63 05`, `ŧ` `6E 06`+`0x1E`, `ı` `59`+`0x03`, and
  NBSP `08 02` (against the ordinary space's `0x07`).

  **Accented letters** sort with their **base letter's primary weight** and record the accent in a
  **secondary section**. Each character has a secondary weight (default `0x02`); an accented letter carries
  the weight of its diacritic instead — the weights above (verified against ACE).

  > **The secondary section has one entry per primary *weight*, not per primary *byte*.** A weight may be
  > one byte or two, and a two-byte weight still takes a single slot — Norwegian `ö` is
  > `7F 79 06 01 13 00`: two primary bytes, one secondary. This is visible only where two-byte primaries and
  > accents appear together (`Ångström` in Norwegian, where `å` and `ö` are both two-byte). The **inline**
  > apostrophe/hyphen section below counts weights as well, so both sections index the same way. An expansion is several *weights*
  > (`ß`→`SS` is two one-byte weights), so it takes two slots.

  The section is emitted only when some character is accented: after the primary's `0x01` end marker it
  lists the secondary weight of **every weight from the first up to and including the last accented one**,
  e.g. `México D.F.` →
  `7F 60 51 75 59 4D 64 07 4F 1C 53 1C 01 02 0E 00` (é = primary `0x51` = E, secondary `0x0E`), and
  `Montréal` (é at position 5) → `… 01 02 02 02 02 02 0E 00`. LibRed decomposes via Unicode NFD (base
  letter + combining mark) plus the small atomic table above; `JetTextCollation` reproduces these keys
  **byte-for-byte vs ACE**.

  **Descending** text keys are the **bitwise inverse of the ascending key, with a `0x00`
  appended** — verified against ACE (e.g. ascending `A` = `7F 4A 01 00` → descending
  `80 B5 FE FF 00`). The inverted start flag is `~0x7F = 0x80`, matching the descending flag of
  the fixed-type keys.

  **Locale-specific orders.** A database can be created with a sort order other than General; Access exposes
  them as the "New Database Sort Order" list. Verified against ACE for **every entry in that list** but the
  two Unicode CJK orders ACE will not open, each compared against General of its version (plus orders only
  DAO can name):

  - The stored value is a **true LCID**, not a small enum — Spanish Traditional is `1034` (`0x040A`) and
    Spanish **Modern** is `3082` (`0x0C0A`). DAO's `CollatingOrderEnum` lists only `dbSortSpanish = 1034`;
    the Modern order postdates it and has no DAO name. Both are **sort-order version `0`**, so the
    version is **orthogonal to the locale** — though in practice few locales have both generations. Access's
    "New Database Sort Order" list names a legacy order separately (`General - Legacy`, `Romanian - Legacy`,
    `Croatian - Legacy`, `Japanese - Legacy`), and **neither Spanish order has a `- Legacy` twin**: a second
    generation exists only where the Windows tailoring actually changed.

  - **Version 1 is not a General-only thing.** Five orders in the list stamp version `1` — Bosnian, Croatian,
    Indic, Romanian, Serbian — and all encode with **2-byte NLS primaries** exactly as General v1 does
    (`a` = `7F 0E 02 01 00`, `c` = `7F 0E 0A 01 00`, `d` = `7F 0E 1A 01 00`). Every key differs from
    General v0, because the whole key shape changes rather than individual letters moving. Croatian and
    Romanian are the ones Access offers in both generations, and their `- Legacy` twins are ordinary v0 files
    with the same LANGID; Bosnian, Indic and Serbian have no legacy twin at all.

  - **The whole four-byte field is one 32-bit LCID** (§3.4). Several entries in Access's list are Windows
    *alternate sort orders*, which live in the LCID's high word and share their LANGID with the base locale:

    | order | raw `0x6E`..`0x71` | LANGID | sort id | version | LCID |
    |---|---|---|---|---|---|
    | `German Phone Book` | `07 04 01 00` | 1031 | `01` | 0 | `0x00010407` |
    | `Hungarian Technical` | `0E 04 01 00` | 1038 | `01` | 0 | `0x0001040E` |
    | `Hungarian` | `0E 04 00 00` | 1038 | `00` | 0 | `0x0000040E` |
    | `Georgian Modern` | `37 04 01 00` | 1079 | `01` | 0 | `0x00010437` |
    | `Croatian` / `Croatian - Legacy` | `1A 04 00 01` / `1A 04 00 00` | 1050 | `00` | 1 / 0 | `0x0000041A` |

    Hungarian and Hungarian Technical differ **only** in the sort id, so an implementation that reads the
    LANGID alone cannot tell them apart.

  - **German Phone Book is an expansion, not an insertion**: `ä` = `7F 4A 51 01 00`, i.e. primaries `a` + `e`
    (General has `7F 4A 01 13 00`, `a` + umlaut secondary); likewise `ö` → `o`+`e` and `ü` → `u`+`e`. It uses
    the same primitive as `ß`→`SS` above, so it needs no new machinery.
  - The **framing is unchanged**: start flag, primaries, `0x01`, secondaries, `0x00`. Only the weights move.

  - **A language letter takes a two-byte primary — a free value from the letter table, plus a sub-position.**
    The General letter table steps by +2 almost everywhere (only `B→C`, `Q→R` and `X→Y` are consecutive), and
    tailorings land in those gaps, always in the linguistically correct place:

    | locale | letter | key | slot sits between |
    |---|---|---|---|
    | Spanish Traditional | `ch` | `7F 4E 04 01 00` | C `4D`, D `4F` |
    | Spanish Traditional | `ll` | `7F 5F 04 01 00` | L `5E`, M `60` |
    | Spanish (both) | `ñ` | `7F 63 04 01 00` | N `62`, O `64` — General has `7F 62 01 19 00`, `n` + tilde |
    | Czech / Slovak | `ch` | `7F 58 03 01 00` | H `57`, I `59` — Czech sorts `ch` after `h`, not after `c` |
    | Turkish | `ı` | `7F 58 06 01 00` | H `57`, I `59` — dotless `ı` before `i` |
    | Lithuanian | `y` | `7F 5A 02 01 00` | I `59`, J `5B` — Lithuanian `y` follows `į` |
    | Estonian | `z` | `7F 6C 07 01 00` | S `6B`, T `6D` — Estonian `z` sits between `s` and `t` |
    | Croatian Legacy | `lj` / `nj` | `7F 5F 03 01 00` / `7F 63 04 01 00` | L–M, N–O |

    **The second byte orders letters that share a slot.** That is settled by the locales which put several
    into one: Hungarian Technical fits five in the A–B gap `0x4B` — `á` `02`, `â` `03`, `ä` `04`, `ă` `05`,
    `ą` `06` — and three in `0x4E` (`ç` `02`, `ć` `03`, `č` `04`). Estonian's `0x6C` holds `š` `06`, `z` `07`,
    `ž` `08`, in exactly Estonian alphabet order. Swedish/Finnish and Norwegian/Danish both stack their three
    extra vowels after Z: `å` `05` / `ä` `07` / `ö` `08` for Swedish, `æ` `04` / `ø` `06` / `å` `09` for
    Norwegian — each language's own order. The second byte is a per-locale ordinal, not a fixed marker, which
    is why locales disagree on it. How a specific value is chosen is still unknown — they are ordered but not
    dense, and Latvian uses `0x12` for `ķ` and `0x0C` for `ņ`.

  - **The after-Z letters use the `0x79` page**, which is where General already keeps Greek and Cyrillic:
    Czech `ž` = `79 05`, Polish `ż` = `79 04`, Icelandic `þ` `03` / `æ` `04` / `ö` `05`. Same two-byte
    primary + sub-position shape.

  - **Tailoring is not only insertion.** Five other devices appear, all within the existing framing:

    - **Contraction** — two characters, one primary. The Spanish and Croatian digraphs above; Hungarian's
      full set (`cs` `4E 05`, `gy` `56 03`, `ny` `63 06`, `sz` `6C 08`, `zs` `79 09`, `ty` `6E 06`).

      Matching is **greedy longest-first**, left to right, and does not backtrack: Hungarian `dzs` is the
      three-character letter `50 05`, not `dz`+`s`; Spanish `lll` is `ll`+`l` (`5F 04 5E`) and `llll` is
      `ll`+`ll`. **Only Hungarian doubles** — a doubled digraph is written by doubling its first letter, so
      `ggy` is `gy`+`gy` (`56 03 56 03`) and `ssz` is `sz`+`sz`, while Czech `cch` is plainly `c`+`ch`
      (`4D 58 03`) and Spanish `cch` is `c`+`ch`. Doubling has to be tested *before* the plain longest match,
      or `ggy` degrades to `g`+`gy`. **A contraction matches only in lowercase, uppercase or title case**; any
      other case mix falls to a shorter match: `cS`, `sZ`, `gY`, `cH`, `lL`, `lJ` and `dŽ` are two letters each,
      Hungarian `dzS` is `dz`+`S`, `dZs` is `d`+`zs` and `DZs` is `DZ`+`s` — while `Cs`, `CS`, `Ch`, `Lj`, `Dž`,
      `Dzs` and `DZS` contract, and so does a doubled `cCs`; a doubled `dDZs` is `dz`+`dz`+`s` (verified in every
      case mix of every contraction). Case is matched by ACE's own case table — the one `UCase` and `LIKE` use —
      except that a titlecase letter matches its uppercase: a long s `ſ` is a letter of its own, so Hungarian
      `ſz` is `ſ` (`6C 06`) then `z` (`78`), never `sz` (`6C 08`), and `ſsz` is `ſ`+`sz`; Croatian `ǅ`, `ǈ` and
      `ǋ` weigh as `Ǆ`, `Ǉ` and `Ǌ` (verified). A contraction can carry a secondary of its own: Croatian `dž` is
      `50 04` with secondary `04`, Danish `aa` is `å`'s primary with secondary `03`.
    - **Expansion** — one character, several primaries. German Phone Book: `ä` = `7F 4A 51 01 00`, primaries
      `a`+`e` (General has `a` + umlaut secondary); likewise `ö`→`o`+`e`, `ü`→`u`+`e`. Same primitive as
      `ß`→`SS` above, so it needs no new machinery.
    - **Secondary retune** — a letter stays on a base primary but changes its *secondary*. Swedish/Finnish
      makes `w` a variant of `v` (`7F 71 01 03 00`, `v`'s primary plus secondary `03`) and `ü` a variant of
      `y`; Estonian does the same for `w`. Danish folds `aa` onto `å` (`79 09 01 03`). Lithuanian leaves its
      ogonek letters as secondaries but *changes the weight* from `0x1B` to `0x0F`. Slovak and Croatian Legacy
      go the other way and **demote** letters General gives distinct diacritics.
    - **Remapping the base table.** Estonian is the extreme: `v` moves to `70 03`, and `õ` and `ö` take over
      the *bare* one-byte primaries `0x71` and `0x73` that General uses for `v` and `w`. So a locale can
      rewrite the base alphabet, not merely extend it.
    - **Reordering.** Thai is the only order here that changes a *sequence* rather than weights: `เ` and `ก`
      each match General on their own, but the pair `เก` is `7F 7C 99 01 03 00` against General's
      `7F 7C 93 7C 98 01 03 03 00` — the leading vowel, written before the consonant it follows
      phonetically, is folded with it.

  - Promotion is selective, and non-promoted letters keep the ordinary base-plus-secondary form: `ż` is a
    letter in Polish (`7F 79 04 01 00`) but merely `z` + accent in Czech (`7F 78 01 04 00`). **Turkish**
    resolves case in the tailoring rather than by folding: `ı` takes its own slot, and `İ` collapses onto
    plain `i` (`7F 59 01 00`, no secondary at all) where General gives it a secondary `0x10`.

  - **Every order is General plus a small tailoring** — including the version-1 ones. Compared against the
    General order of **its own version** (the v1 baseline is a database LibRed creates with
    `Collation.General`, which ACE then encodes into), no order departs in more than 47 of 193 sample
    values, and a version-1 order is *not* a wholesale reweighting — it only looks like one against a v0
    baseline, because the key shape changes.

    | departure (of 193) | orders |
    |---|---|
    | 47 | Hungarian Technical |
    | 14–16 | Bosnian, Croatian, Croatian Legacy, Estonian, Serbian (16), Slovak (15), Czech, Hungarian (14) |
    | 6–11 | Icelandic (11), Lithuanian, Norwegian/Danish, Polish, Vietnamese (9), Latvian, Slovenian, Swedish/Finnish (8), Romanian (7), Turkish (6) |
    | 1–4 | Romanian Legacy (4), German Phone Book, Spanish Traditional (3), Macedonian (2), French, Spanish Modern, Thai, Ukrainian (1) |
    | **0 — indistinguishable from General** | **Georgian Modern**, **Indic** |

    Croatian, Bosnian and Serbian depart in the same 16 as Croatian Legacy — the same letter set tailored in
    both generations, so a locale's *character list* is version-independent even though its weights are not.

    A sample is not an alphabet: `0` means *indistinguishable over these values*, not identical. French's
    single departure is in the *secondary section*, consistent with its reversed diacritic section (above).

  - **Some orders are recorded but unimplemented — including one Access itself lists.** `Arabic` (1025),
    `Greek` (1032), `Hebrew` (1037), `Dutch` (1043) and `Cyrillic` (1049) are created happily by DAO, land on
    page 0 with the right LCID, get stamped onto the columns ACE itself creates, and ACE opens and runs DDL
    against them — yet the keys are **byte-identical to General**, including for what a tailoring would
    actually move (Greek tonos and final sigma, Cyrillic `ё`/`й`/`ь`/`ъ`, Hebrew final forms, Arabic hamza
    forms, the `ĳ` ligature). Access's list offers none of those five. But `Georgian Modern` **is** in the
    list, carries sort id `0x01`, and is likewise indistinguishable from General — so appearing in the UI does
    not imply an implementation, and the sort id can be recorded for an order that does nothing.

  - **DAO can author a locale order**, even though it cannot author a sort-order *version*: a DAO-created
    `LANGID=0x040A` database produces the same keys, byte-for-byte, as an Access-authored Spanish Traditional
    one.
  - `ñ` is a **letter in both Spanish orders** and an accented `n` in General — so **Modern = General plus
    that one letter**, and **Traditional = Modern plus the two digraphs**. Every other sample encodes
    byte-identically across all three orders.
  - Traditional's digraphs are a **contraction**: two characters producing one primary, the inverse of the
    expansions above. `chico` is `7F 4E 04 59 4D 64 01 00` — five characters, four primaries. Case folds as
    usual, so `ch`, `Ch` and `CH` share a key.

  **LibRed implements the tailorings below** — `JetLocaleTailoring`, a per-locale override from a character
  or a character sequence (digraph, contraction) to primaries, matched longest-first ahead of the General
  tables and looked up by the *original* character before the uppercased one, uppercased by the rule above
  (which is what lets Turkish disagree with that casing, where `I` is the dotless letter). (Verified.)

  | order | tailoring |
  |---|---|
  | Spanish Modern | `ñ` |
  | Spanish Traditional | `ñ`, and the digraphs `ch` `ll` |
  | German Phone Book | `ä ö ü` as expansions |
  | Romanian Legacy | `ă î ş ţ` |
  | Turkish | `ç ğ ö ş ü`, `ı`/`I` dotless and `İ`/`i` dotted, and the `ĳ` ligature following that casing |
  | Polish | `ą ć ę ł ń ó ś ź ż` |
  | Czech | the digraph `ch`, four letters, and twelve accent retunes (the diaeresis moves `0x13`→`0x05`) |
  | Slovak | Czech's `ch`, plus `ä ô` of its own |
  | Croatian Legacy | the digraphs `lj nj dž`, five letters, twelve accent retunes |
  | Slovenian | Croatian's letters at different sub-positions |
  | Norwegian/Danish | `æ ø å`, the contraction `aa`→`å`, and `ä ö ü ő ű` riding on them |
  | Swedish/Finnish | `å ä ö`, `w` as a variant of `v`, `ü` on `y` |
  | Icelandic | ten letters; `þ æ ö` close the alphabet after `z` |
  | Estonian | rewrites the base alphabet — see above |
  | Latvian | seven letters, the widest sub-positions seen (`ķ` at `0x12`) |
  | Lithuanian | `y` after `i`, and the ogonek retuned `0x1B`→`0x0F` |
  | Vietnamese | nine digraphs, and `p r` shifted to make room |
  | Hungarian | the nine digraphs, doubling, and `ö ü ő ű` |
  | Hungarian Technical | 46 individual letters and **no digraphs at all** |
  | Ukrainian | `ь` — one entry |
  | Macedonian | `ѓ ќ` |
  | Georgian Modern, Indic | *empty* — measured to be indistinguishable from General |

  An **empty** tailoring is meaningful and different from none: it says the order was measured to need no
  change, so the order can be encoded rather than refused.

  **One order can wear several LCIDs.** Further orders need no tailoring of their own, because their keys are
  byte-identical, verified against ACE, to one already listed. They live in `JetLocaleTailoring.Aliases`,
  and an alias is looked up as the order it names — a tailoring or a CJK table alike — so the weights exist
  once and two LCIDs cannot drift apart:

  | is | LCIDs |
  |---|---|
  | Norwegian/Danish (1044) | 1030 Danish, 2068 Nynorsk, neutral `da` (6), neutral `no` (20) |
  | Swedish/Finnish (1053) | 1035 Finnish, 2077 Swedish (Finland), neutral `fi` (11), neutral `sv` (29) |
  | French (1036) | 2060 Belgium, 3084 Canada, 4108 Switzerland, 5132 Luxembourg, 6156 Monaco, neutral `fr` (12) |
  | Spanish **Traditional** (1034) | 2058 Mexico, neutral `es` (10) |
  | Spanish **Modern** (3082) | seventeen Latin-American locales, 4106 Guatemala through 20490 Puerto Rico |
  | its own language's order | the neutral `cs` `hr` `hu` `is` `pl` `ro` `sk` `sl` `et` `lv` `lt` `vi` `th` `tr` `uk` `mk` |
  | Chinese Traditional stroke count (1028) | neutral `zh-Hans` (4) — Traditional's order, not Simplified's |
  | Japanese (1041), Korean (1042) | neutral `ja` (17), neutral `ko` (18) |

  > **Mexico is the warning against reasoning from names.** It takes Spanish *Traditional* while seventeen of
  > its siblings take *Modern* and three take neither; Modern is 14 departures away from it, not a near tie.

  > **Danish 1030 vs Norwegian 1044 is not a typo.** DAO's own `dbSortNorwDan` constant is 1030, while the
  > order Access calls "Norwegian/Danish" — and which LibRed's `Norwegian` member names — is 1044. The two
  > LCIDs carry the same order, measured rather than inferred from the names.

  > **"Technical" is not a variant of the digraph order.** Hungarian Technical tailors plain `g` to `56 03`,
  > so its `gy` is that tailored `g` followed by an ordinary `y` — not a contraction. It is the largest
  > single-character tailoring measured and contains no multi-character entry.

  > **A single-character sweep cannot find a digraph.** Vietnamese looks like a single-character order until a
  > word contains one: `ng` and `tr` each weigh as one letter (`Ångström` is three weights short). Its set is
  > `ch gi kh ng nh ph qu th tr` — and note `gh` and `ngh` are *not* letters, they fall out of greedy
  > matching as `g`+`h` and `ng`+`h`, which is exactly what ACE stores.

  Everything else stays refused — `Collation.IsIndexKeyEncodable` gates on it, because a wrong key is silent.
  That gate is **default-closed on purpose**: an order absent from `JetLocaleTailoring` is refused rather
  than encoded with the English table, because encoding it wrongly would not fail, it would quietly disagree
  with ACE about where rows sort. Widening it is therefore always a matter of adding a measurement, never of
  adding a fallback.

  **The orders with no tailoring at all.** Every other locale DAO will create — Bulgarian, Russian,
  Greek, Hebrew, Arabic, the Indic scripts, Khmer, Yi, all fourteen Arabic and thirteen English
  sublanguages, all eight Sami, and the rest — produces index keys **byte-identical to General v0**,
  verified over its own script's whole Unicode block plus a Latin baseline. They carry no
  weights and are admitted by `JetLocaleTailoring.GeneralV0`, a set of orders rather than a dictionary of
  tailorings, since the fact recorded is about the order and not about anything it does.

  > **The reachable set is far wider than Access's dropdown, in two unexpected directions.** DAO takes a raw
  > LANGID, and all but three of the LANGIDs Windows defines a culture for create.
  >
  > **Neutral LANGIDs are real orders.** `0x0001`–`0x0091`, and the script-neutral `0x64xx`–`0x7Cxx` forms,
  > are all accepted and stored verbatim as collating orders `1`–`145` and `25626`–`31847` — numbers no
  > locale picker will ever show. Each resolves to *its language's own order*, not to General: `cs` (5) is
  > Czech, `hr` (26) is Croatian, `th` (30) is Thai. The opposite of what "neutral" suggests. Chinese is the
  > exception both ways: `zh-Hans` (4) takes Chinese *Traditional*'s stroke order, and `zh` (30724) and `zh-Hant`
  > (31748) take no ideograph order at all — General v0.
  >
  > **Sublanguages do not inherit.** **Spanish splits three ways**: `es` and es-MX take Traditional, seventeen Latin-American locales take Modern, and
  > es-US, es-419 and es-CU take no tailoring at all. **French splits two ways**: fr-CH, fr-LU and fr-MC take
  > the French order, while fr-CD, fr-SN, fr-CI, fr-ML, fr-MA, fr-HT, fr-CM, fr-RE and fr-029 are plain
  > General. Same language, same script, opposite answers — and no rule derivable from the names predicts it.

  > That set is a list of **measurements, not a fallback**, and the difference is the whole design. It would
  > be one line to say "any version-0 order behaves as General" and it would be wrong: Danish, Finnish,
  > French (Belgium and Canada) and Spanish (Mexico) are all version-0 orders reaching the same code path
  > that do *not*, which is why they are aliased instead. The guard is on version **and** sort id, because
  > Georgian is the live counterexample on the second axis — `1079` at sort id 0 is in the set, `1079` at
  > sort id 1 is Georgian Modern with a tailoring of its own.

  **The Chinese, Japanese and Korean orders.** Access offers fourteen, told apart by LANGID, sort id and
  version:

  | order | LCID | versions |
  |---|---|---|
  | Chinese Pronunciation | `0x00000804` | 1, 0 (`- Legacy`) |
  | Chinese Stroke Count | `0x00020804` | 1, 0 |
  | Chinese (Taiwan) Bopomofo | `0x00030404` | 1, 0 |
  | Chinese (Taiwan) Stroke Count | `0x00000404` | 1, 0 |
  | Japanese | `0x00000411` | 1, 0 |
  | Japanese Radical/Stroke Count | `0x00040411` | 1 |
  | Japanese Unicode | `0x00010411` | 0 |
  | Korean | `0x00000412` | 0 |
  | Korean Unicode | `0x00010412` | 0 |

  Measured character by character over the **whole BMP** against ACE, every character the twelve ACE opens
  weigh differently from General of their own version gets **one weight** in place of General's:

  - The **ideographs** move, into the order's own sequence — pronunciation, stroke count, Bopomofo,
    radical. The Chinese orders move 16,679 to 20,935 characters at version 0 and 24,144 to 27,752 at
    version 1; Japanese 7,072 at either version, and Japanese Radical/Stroke Count 13,094. A version-0 entry
    is a two-byte primary; a version-1 entry a two-byte primary **and a secondary** (`一` in Chinese Stroke
    Count is `C0 02` with `10`), replacing General v1's `FD FF` Han weight. Japanese v0 and v1 depart at the
    same code points, the v0 primary being the v1 one with a compacted lead byte (`一` is `81 56` against
    `C4 56`).
  - A few **symbols** move with them. The Japanese orders weigh `\` as `¥` (fullwidth `＼` keeps General's
    weight), and give `―` (U+2015) the unweighted `FF FF` where General records it as a word-sort
    ignorable; Japanese also moves the kanbun marks (U+3192–319F), the parenthesised and circled ideographs
    (`㈠` is `C4 59`, beside `一`'s `C4 56`) and the era squares (U+337B–337F). Japanese Radical/Stroke
    Count gives `〃々〆〇` weights of their own ahead of `一` (`々` is `C0 04` with `0D`), so there `人々` is
    two different weights and not an iteration.
  - **A decomposition does not reach the table.** Version 1's base table expands the CJK radicals and the
    compatibility ideographs to the unified ideograph they stand for (`⼀` U+2F00 to `一`), and ACE weighs
    them as General does — never with the order's weight for that ideograph. A Latin locale is the opposite:
    Croatian's `Ǆ` = `D` + *Croatian's* `Ž`.
  - An **iteration mark** copies the tailored weight of the ideograph before it.

  **Korean** is General v0 plus a table, but also a **reordering of scripts**: Hangul sorts first, so the
  lead byte of every weight General contributes moves — `81`–`F2` down `0x37`, `4A`–`80` (Latin, Greek,
  Cyrillic, the other scripts, kana, Bopomofo) up `0x72`, everything below `4A` in place. `A` is `BC`, `가`
  is `4A 03`. It moves each **weight**, not each byte: `ᄀ` `81 02` is `4A 02`, and `Ĳ`'s two weights `59 5B`
  are `CB CD`. Every weight General gives the BMP moves by that rule, with no exception in either band. The
  table then holds the **hanja**, weighed by their Hangul reading — the syllable's primary, and a secondary
  telling apart the hanja that share it (`一` is `66 57` with `41`, `㈠` `66 57` with `47`) — and gives `\`
  the weight of `₩`. A tailored weight and an iteration mark's copy are already final and do not move
  again.

  **"Japanese Unicode" and "Korean Unicode" cannot be measured.** Access 365 creates a database in either —
  creating a file needs no collation — but ACE refuses to open one: *"Selected collating sequence not
  supported by the operating system"*, because Windows no longer supports those alternate sorts. With no
  engine to measure against, they stay refused.

  **Irish 1084 cannot be measured either** (verified). ACE creates a database in it, and tables and indexes in
  that database, but refuses every row written into any of its tables, indexed or not, with *"Selected collating
  sequence not supported by the operating system"*. So ACE never writes a key in it, and it stays refused.

  Three orders — Serbian Latin 2074, Bosnian Latin 5146 and Hindi 1081 — are unreachable at version 0 by
  construction: Jet refuses them with *"Incorrect collating sequence."*, and they are exactly the three already
  implemented at version 1.

  > **Everything above is verified by creation too.** For every combination `IsIndexKeyEncodable` accepts —
  > every accepted order at version 0 plus every order with a version-1 table — a database LibRed
  > synthesises in that order, indexed by ACE, holds keys matching LibRed's byte for byte. A wrong LCID
  > cannot pass quietly: ACE indexes with whatever order that LCID really names.

  *Not handled, because ACE writes no keys in them:* **Irish 1084** and the two **Unicode** CJK orders (above).
  **Six** version-1 collations besides the CJK ones are implemented — General v1, Indic v1, Romanian v1, and Croatian / Bosnian / Serbian
  v1 sharing one table. Any other LANGID at version 1 is refused rather than encoded as General v1, which ACE
  does not do either: it resolves the declaration to a version-0 order
  ([§3.4](page-02b-columns.md#34-column-descriptor-25-bytes)). DAO writes version 0 for every LANGID it accepts,
  so a v1 database needs another authoring route.
- **GUID:** the start flag `0x7F`, then the 16 GUID bytes in **canonical string order** (i.e.
  `guid.ToString("N")` bytes — **not** the mixed-endian `.ToByteArray()` storage layout), split into two
  8-byte halves by a constant `0x09` marker, and terminated by `0x08` — a fixed **19-byte** key. Data
  bytes equal to `0x08`/`0x09` need no escaping (every field is at a fixed offset). Verified byte-for-byte
  against ACE; ACE also opens a LibRed-written GUID-PK
  table and seeks a row by its key. Encoded/decoded by `IndexKeyCodec`. Example:
  `01020304-0506-0708-090a-0b0c0d0e0f10` → `7F 0102030405060708 09 090A0B0C0D0E0F10 08`.
  **Descending** inverts every byte of the ascending key **except the `0x09` field marker** (kept constant
  so the structure stays parseable — and it doesn't affect ordering since it's equal in every key): the
  start flag becomes `0x80` and the `0x08` terminator becomes `0xF7`, but the middle `0x09` is unchanged.
  Verified against ACE (`CREATE INDEX … (K DESC)`), e.g. `00000000-…-0` → `80 FFFFFFFFFFFFFFFF 09
  FFFFFFFFFFFFFFFF F7`. No trailing `0x00` (unlike descending text keys).
- **Binary (general):** the start flag (`0x7F` asc / `0x80` desc), then the raw bytes in **8-byte
  chunks**. A genuinely **zero-length Binary value** is the start flag alone (`7F` ascending / `80`
  descending). A non-empty value—including an all-zero value—uses normal chunks. Each chunk is
  8 bytes — real bytes left-aligned,
  **zero-padded on the right** — followed by
  a **control byte**: `0x09` when a further chunk follows (a full 8-byte chunk with more data to come),
  otherwise the **real-byte count of this final chunk** (`0x01…0x08`; `0x08` for a full final chunk).
  The count `≤ 8 < 0x09`, so control values never collide. This is exactly the
  GUID chunking generalised to any length: a 16-byte value is two chunks (`… 09 … 08`), and the fixed
  4-byte MSysQueries.Order key is the single-chunk form `7F <4B> 00000000 04`. The trailing
  length-terminator makes shorter values sort before longer ones that share a prefix (correct binary
  prefix order). **Descending** inverts every byte **except the `0x09` continuation markers** (mirrors
  GUID): flag → `0x80`, data bytes and the terminator inverted, markers unchanged. Both directions are verified
  byte-for-byte against ACE-written keys, single- and multi-chunk; an empty value in a DESC index keys as the
  lone `80` start marker. `IndexKeyCodec.EncodeBinaryChunked`.

### 10.4a Entry removal — a leaf is rewritten, not repacked

Removing an entry rewrites the leaf **without changing how the survivors are stored**. Two rules together
make a delete byte-identical to ACE's:

- **The page keeps its stored `compressedByteCount`.** A delete never recomputes the prefix. Dropping an
  entry can only widen what the rest share, so compressing to the largest prefix now available would be
  legal — and is not what ACE writes. This is the removal-side half of §10.3's "compressed only when it
  fills": a delete never fills a page, so a delete never re-compresses (measured).
- **Bytes past the new free-space boundary keep their previous contents** (§10.4c).

Keeping the stored count means the rewrite has to re-store the survivors at a prefix it did not choose, and
that prefix may reach past the key into the row pointer (§10.3). Each survivor is therefore stored as the
tail of the **whole** entry, `key ++ trailer` — the same concatenation the read side reconstructs — and a
stored entry can again be shorter than four bytes. Taking the tail of the key alone is not merely a different
packing: where the prefix is longer than the key, there are no key bytes left to take (verified).

Both engines then agree byte for byte: LibRed touches no page ACE does not (verified).

> **An entry the row says is there, and is not.** The entry to remove is found by the key the row's stored
> values encode to. When the index holds the row under another key — the file's index and table disagree —
> ACE refuses the `UPDATE` that would move the entry, and the `DELETE` that would remove it, with *"The search
> key was not found in any record."* and changes nothing (verified, on a `Customers` row whose `City` reads
> another column's slot, §3 of [page-02b](page-02b-columns.md)). LibRed refuses both with
> `InvalidDataException` and rolls the statement back.

### 10.4d A leaf the removal empties leaves the tree

An underfull leaf is left alone (§10.4a), but a leaf whose **last** entry is removed is taken out of the tree
rather than kept empty: it is written once more, holding no entry at its stored prefix (§10.3), and then
unlinked. Three things change together:

- **The leaf chain closes over it.** Its left neighbour's `nextPage` (`0x10`) takes its `nextPage`, and its
  right neighbour's `prevPage` (`0x0C`) takes its `prevPage`. A leaf that was the chain's head therefore
  leaves the next leaf reading `prevPage = 0`.
- **The parent node loses the child pointer.** Where the leaf was an entry's trailer, that separator entry
  goes and the child-tail (`0x14`) is untouched. Where it was the child-tail, the last entry's child becomes
  the tail and that entry goes. A node is left with **no entries and only its child-tail** rather than
  collapsed into its remaining child: `entryCount = 0` over a live `0x14` is a valid node. It **keeps its
  compressed-byte count** (`0x18`) — a node stored at prefix 3 that loses its last separator reads
  `0x18 = 3` with its mask clear and `free = 0x0E20` (4096-byte page), and stays reachable from its parent.
  So an index page with no entries and a non-zero `0x18` is ordinary for a node.
- **The page is released** — cleared from the index's own pages map (`+0x22` of its data block) and returned
  to the global map. Its **type stays `0x0104`**: unlike a released data page ([page-09](page-09-released-data.md))
  an index page carries no released-page marker, and the release itself changes none of its bytes.

**A leaf that is its parent's only child takes the parent with it.** When the emptied leaf is the child-tail
of a node that has no entries left, the node leaves too, the same way, one level up:

- the node is written once more with **`0x14 = 0`** — no child at all — and every other byte as it was (its
  `0x18`, its `prev`/`next`, its dead bytes);
- its neighbours at its own level close over it — the left node's `0x10` takes its `next`, the right node's
  `0x0C` its `prev` — exactly as leaves do;
- its parent loses its pointer by the rules above (separator gone, or the last separator's child becoming the
  tail), and the node page is released, type `0x0103` kept;
- if that leaves the parent in the same state, the parent goes as well.

When the node that loses its only child is the **root**, the root is what remains of an index with no keys: it
becomes an **empty leaf** — the same header a `DELETE` with no `WHERE` leaves (`0x0104`, `0x18 = 0`, `0x1A = 0`,
mask clear, links and tail 0, the old entry bytes standing past `0x1E0`) — and the pages under it are released.

So only one shape keeps an empty leaf in the tree: a leaf that **is** the root — an index with no rows is one
empty leaf, stored at `0x18 = 0`.

A `DELETE` with no `WHERE` removes no entry at all: it resets the root to an empty-leaf header over its old
entry bytes and releases every other page of the tree untouched — see
[page-09](page-09-released-data.md#a-delete-with-no-where).

### 10.4c Dead bytes past the free-space boundary

**A page is zero-filled when it is allocated and never cleared again.** Every later rewrite moves the
free-space field (`0x02`) and leaves whatever the vacated bytes held — so a page normally carries the tail of
a longer earlier generation of itself, which no reader reaches.

> On an index page ACE rewrites in place — leaf or node — the region past the new live end still holds the
> pre-insert bytes; on a page ACE takes fresh from the allocator, even one recycled from another table's data
> page, that region is zero (measured).

A writer that instead builds each page in a clean buffer produces correct, readable files that differ from
ACE's across the whole vacated region. The rule is cheap to honour: build as normal, then copy the
destination's bytes from the new live end to the end of the page — but only when the destination is already
this index's own page of the same type, since a recycled page is the zero-fill case.

### 10.4b The 510-byte index key limit

**ACE stores an index key of at most 510 bytes as built.** At exactly 510 it comes back byte-for-byte; a
value that would need 511 comes back as 510: the first **508** bytes kept, and the rest replaced by a
two-byte **checksum over the bytes that were dropped**. That is why two long values sharing a 508-byte
prefix still sort apart instead of colliding.

The 510 counts the **key alone** — the concatenated column weights — and the 4-byte row pointer that follows
it is on top, so the longest entry on a leaf page is 514 bytes. The cap is on the whole key rather than on
each column: two 200-character text columns weigh about 404 bytes each and are truncated as a pair.

#### The checksum

A 16-bit fold over the **discarded run** — every byte from offset 508 to the end of the untruncated key —
stored big-endian in the last two bytes. Each byte is XORed into the **high** half and the state is then
folded; the fold happens *between* bytes, so the last byte of the run contributes its XOR and nothing else:

```
crc = 0
for each byte b of the discarded run:
    crc ^= b << 8
    if b is not the last:  crc = (crc >> 8) ^ T[crc & 0xFF]
```

with no initial value and no final XOR. The step table is

```
T[1<<i] = 0580 0F80 1B80 3380 6380 C380 8381 0383      (i = 0..7)
```

Note the framing rather than the polynomial is the unusual part: a standard reflected CRC updates as
`crc = (crc >> 8) ^ T[(crc ^ b) & 0xFF]`, passing the byte **through** the table; no conventional CRC
framing reproduces it.

The function is **affine over GF(2)** — tails differing in one byte give `L(0xA3) = CA03`, `L(0x13) = 6980`,
`L(0xB0) = A383`, and `CA03 ^ 6980 = A383` exactly — and **shift-invariant**, so a byte at distance *d* from
the end contributes `S^(d-1)` of itself whatever the message length. The eight table rows above follow from
those contributions.

Equivalently, and how `IndexKeyCodec` implements it: fold every byte but the last in the form
`crc = (crc >> 8) ^ T[crc & 0xFF] ^ b`, then XOR the last byte's `b << 8` into the result. The two are the
same function.

**The discarded run is 3 bytes at minimum** (truncation triggers only above 510, and the run is
`length − 508`), and the rule is keyed to the run's *last byte*, not to a fixed offset in the key (verified
for runs of 3 through 13 bytes).

ACE does not reposition an inline **word-sort record** when truncating, so it reconstructs exactly. **Nothing
is refused**; every key past the cap is truncated the way ACE truncates it. (Verified.)

> The "fold between bytes" framing matters, and is easy to get wrong in a way no all-text test can catch.
> Writing the loop as "fold every byte except the last" — reading the skipped byte as the text terminator —
> gives the identical answer whenever that byte is `0x00`, which it always is when the key ends in text. The
> two readings part company the moment the last key column is numeric. See
> [`docs/design/index-key-checksum.md`](../design/index-key-checksum.md).

Because it limits **weights** rather than characters, the text it buys depends on collation and script — and
this is the practical cost of General over General Legacy, invisible in the schema:

| | bytes per character | characters indexed in full |
|---|---|---|
| v0, Latin | 1 primary | **255** — the column limit is reached first |
| v0, accented / CJK | 2 | **254** |
| v1, Latin | 2 primary | **253** |
| v1, accented | 3 | **169** |
| v1, Han | 4 (`FD FF AW DW`) | **127** |

### 10.5 Insertion and splitting

To insert a key, descend from the index root (§3.5 offset `0x26`) following node separators — a
separator is the **maximum key of its child subtree**, stored as a full leaf key (column key ++
4-byte row pointer), so descend into the first child whose separator `≥` the new full key, else the
child-tail (`0x14`). Slot the new entry into the target leaf in key order and rewrite the page.

When a page would overflow, **split** it (LibRed's `IndexTree`). In a multi-level tree LibRed writes, every
row is reachable both by the tree and by the leaf-chain scan Access uses (verified against ACE).

The split mechanics:

- **Compress, then split.** A page the new entry does not fit is first rewritten **in place** with its old
  entries at the largest prefix they share (§10.3), and only when that still leaves no room is it split — over
  that compressed image. Nothing reads the image once the split is written, but it is what stands past each
  half's live end (see *Dead bytes* below). Verified on leaves and nodes.
- **Leaf split:** partition the sorted entries in two; the lower part stays on the original page,
  the upper part goes to a newly allocated page. **The cut is taken over the entries the page held *before*
  the insert — every old entry that *starts* before the byte midpoint of the compressed old page stays left,
  so the entry straddling the midpoint does too — and the new entry then joins whichever side its key falls
  in**: left when its position is below the number of old entries kept, right otherwise. With equal-length
  entries that is the old entries halved, the odd one left. Measured against ACE:

  | leaf | new key at | ACE keeps left |
  | --- | --- | --- |
  | 17 equal entries (root or not) | position 1–8 | 10 |
  | 17 equal entries | position 9–16 | 9 |
  | 602 equal entries | position 1 or 50 | 302 |
  | 602 equal entries | position 301, 302 or 400 | 301 |
  | 91 entries of 38–40 bytes | position 52 | **45** — a count would keep 46 |

  **A new *first* entry is the exception**: then the entries *including* it are halved by count, rounding up
  — 9 of 18 (keys of 207 and 211 bytes alike) and 302 of 603 — **but no more stay left than fit there whole**,
  since that half is written at prefix 0 (below): a leaf of 1,804 entries of one duplicated key, stored at
  prefix 7 in two bytes each, takes a smaller key by keeping 401 whole 9-byte entries left (7 bytes free) and
  moving 1,404 right, at prefix 7 (verified). Whether the parent node splits in the same insert makes no
  difference. The doubly-linked leaf chain is maintained — the
  new right page's *prev* (`0x0C`) points at the left, its *next* (`0x10`) inherits the left's old
  next, the left's *next* becomes the right, and the old next leaf's *prev* is repointed to the
  right. **Getting these offsets right is essential** — Access's scan walks the `0x10` next-chain
  from the leftmost leaf, so a mis-placed pointer makes it lose every row past the first leaf. The
  promoted separator is the **left half's maximum full key**, which stays in the leaf (a copy is
  promoted, B+tree-style). **The left half keeps the prefix the page was stored at** (after the
  compress step) and the right half is written at the largest prefix its entries share — except that when
  the new entry became the left half's first, the left half is written **whole, at prefix 0**, though its
  entries still share bytes. This is specific to a split: a new first entry that fits keeps the page's prefix
  (verified: a 410-entry leaf at prefix 3 takes a key below all of them and stays at 3).
- **Node split:** partition on a **middle entry** whose key is *promoted* (removed from the node);
  its child becomes the left node's child-tail, and the old tail stays the right node's tail. A node
  fills, compresses in place and splits exactly as a leaf does (§10.3), and both halves are written at the
  largest prefix they share. Nodes carry **sibling links** too: the halves point at each other through
  `0x0C`/`0x10` and the old right neighbour's `0x0C` is repointed, as on a leaf (verified). Before promoting it, the child that split is repointed to its new right half, and that
  repointed node is what the compress step writes. **A node has a right-edge split too:** when the new
  separator is the node's last entry — the child that split was its tail, as on every split of an ascending
  load — the left node keeps every old entry but the last, that one is promoted (its child becoming the left
  node's tail), and the new separator starts the right node alone. Verified: a node of 16 separators taking a
  17th is cut 15, promote 1, 1. A node carries `0x1A` set to its height above the leaves,
  as ACE writes it, though (unlike the leaf-chain offsets) that is not *verified* to be required — see §10.1.
- **Right-edge split.** When the incoming key is the highest on the page, both engines leave that page full
  and start a new one holding the new entry alone, instead of halving it: nothing sorts below a maximum key,
  so a middle split there strands half a page for ever. A writer that always splits down the middle spends
  about 1.8x the leaves on a sequential load — the ordinary case, since AutoNumber and identity keys ascend by
  construction. Leaf count and free space (sorted) after 1500 rows:

  | inserted | ACE | middle split only | with right-edge split (LibRed) |
  | --- | --- | --- | --- |
  | ascending | 3 leaves — `1, 1, 952` | 4 — `31, 1807, 1807, 1807` | 3 — `1, 1, 1837` |
  | descending | 4 — `31, 1807, 1807, 1807` | 4 — `49, 1801, 1801, 1801` | unchanged |
  | random | 4 — `1267, 1369, 1405, 1411` | 4 — `1291, 1357, 1387, 1417` | unchanged |

  The rule is **right-edge only**: descending inserts get an ordinary middle split from ACE too, and on
  random keys both settle near two-thirds full — the classic B-tree equilibrium. Its condition cannot fire
  when the new key is not the page maximum, so the general behaviour is untouched.

  The obvious objection — that a page packed to capacity must split as soon as anything lands in its range —
  does not show up in a gapped load backfilled ascending (ACE: 5 leaves, `1, 1, 1, 7, 55`), because an
  ascending backfill keeps meeting the right edge of a subtree. A *scrambled* backfill into pre-packed pages
  — keys landing between packed ones in no particular order — splits as ACE's does too, byte for byte
  (verified).

- **Propagation:** the promoted separator `[key → left page]` is inserted into the parent, whose
  pointer to the just-split page is repointed to the new right page; if the parent overflows it
  splits in turn, up to the root.
- **Root growth — the root never moves.** When the root itself splits, **both** halves go to newly allocated
  pages, the left one allocated first, and the root page is rewritten in place as a node holding one entry
  `[promoted → left]` with the right page as its child-tail. The index-data block's root pointer (§3.5
  `0x26`) is therefore unchanged by any split — a leaf root turns node on its first overflow, keeping its page
  number. Verified for a leaf root and for a node root.
- **Dead bytes.** A split leaves bytes past each half's live end, and ACE's are reproducible:
  - a page rewritten in place (the left half of an ordinary split, a root turned node) keeps what the
    compressed image held there;
  - the left half of a **root** split is a new page, but it too holds the root's compressed image past its
    live end, as if the root had been copied there and cut;
  - the right half is a new page's zeros — except when the new entry became the left half's first, when it
    too holds the split page's image;
  - a **node's** left half additionally holds the promoted middle entry just past its live end, stored at the
    page's prefix: ACE writes it into the page and then ends the page before it.

  Each verified byte for byte.
- **`CREATE INDEX` over existing rows** writes the tree that inserting the keys one at a time in key order
  would: every insert lands on the right edge, so the root keeps the page the index was created with, each
  leaf fills uncompressed, is compressed in place when full and splits at the right edge, the nodes above do
  the same, and pages are allocated in the order those splits happen, leaves and nodes interleaved. Verified
  byte for byte, dead bytes included, to two node levels.
  The build takes its pages as an owner continuing in its own group does, in order, so its leaves are numbered
  one after another — not by the two groups an insert's B-tree works against the table's data
  ([page-05](page-05-usage-maps.md)) (measured).

> Newly allocated split pages are taken from the global free-page map ([page-05 §9.1](page-05-usage-maps.md)) and are registered in the
> *index's own* owned-pages usage map as Access does — `IndexTree.AllocateIndexPage` sets the bit for
> every page it hands out, so the map covers the whole B-tree rather than just the root. See
> [page-05 §9](page-05-usage-maps.md), which owns that rule.


> **Indexable types — coverage vs ACE (§10.4).** `IndexKeyCodec` encodes **every type ACE lets you
> index**, all byte-verified: Boolean, Byte, Int16, Int32, Currency, Single, Double, DateTime, Text, GUID,
> Binary, FixedPoint, Memo (its first 255 chars), **`Int64`/BIGINT** (`0x13`) and
> **`DateTimeExtended`/DATETIME2** (`0x14`). ACE **refuses** to index `OLE` (`0x0B`) and BigBinary (`0x11`).
> A `Complex` (`0x12`) column it does index (verified, on attachment, multi-value Long and multi-value Text
> columns): `CREATE INDEX` and `CREATE UNIQUE INDEX` over one, a composite including one, `ADD CONSTRAINT …
> UNIQUE`, a foreign key from one complex column to another and DAO's `CreateIndex` are all accepted, through
> DAO and OLE DB alike, and rows insert with those indexes in place. LibRed takes the same statements and
> gives each index the same flags and a data block of its own, and ACE reads and writes the result. Every complex column already has the index Access gives it when the column is made
> ([page-02d §3.5](page-02d-constraints.md), flags `0x0289`), keyed on the row's Int32 complex id exactly as an
> Int32 is (verified).
>
> `Int64`/BIGINT keys exactly as Currency does — an int64, sign bit flipped, big-endian — verified against ACE
> including both extremes, ascending and descending. Note its **variable-length storage does not change
> this**: the key dispatch is on the column's type, not on where the row keeps the bytes.
>
> `DateTimeExtended` is **not** a fixed-width numeric key. ACE runs its whole 42-byte stored value through the
> Binary chunking above — start flag, 8 bytes, `0x09` while more follow, then the final chunk and its
> real-byte count — instead of folding it to a number the way `DateTime` folds to its OA double. That works
> for canonical ASCII values at the same precision (both fields zero-padded to 19 digits), and it means
> the value's trailing NUL is part of the key ([data-types](data-types.md)). Descending inverts every byte
> except the `0x09` markers, exactly as for Binary. Verified against ACE in both directions.
> Index backfill, uniqueness checks, key moves and deletes use the entire original field, including the
> precision digit and any bytes after a DAO terminator. `IndexKeyCodec` can decode a complete
> 42-byte field from either direction and continue with the next component of a composite key.
> Assigning an indexed `DATETIME2` to itself counts as a key move in the TDEF statistics even when the
> new field is byte-for-byte identical. An update of an unrelated column preserves the key.
> A decoded DATETIME2 key can be re-encoded with its original bytes, including when other columns
> follow it in the index. For the endpoint `9999-12-31 24:00`, the decoded component is the 42-byte field.
