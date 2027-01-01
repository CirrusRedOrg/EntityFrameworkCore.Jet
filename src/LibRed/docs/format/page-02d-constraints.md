# TDEF: indexes, keys and constraints

> Part of the [LibRed Jet / ACE file-format reference](README.md). Cross-references use the original **§-numbers**; the [section map](README.md#section-map) says which file each lives in.

### 3.3.1 Index statistics block (12 bytes, one per real index)

The block at `0x3F`, in the same order as the index-data blocks (§3.5), holds per-index
statistics:

| Offset | Size | Meaning |
| --- | --- | --- |
| `0x00` | 4 | Total entry count — written only when the index is **built** or the file compacted (see note), not on insert |
| `0x04` | 4 | **Unique entry count** — maintained live on insert, set when the index is built (see note) |
| `0x08` | 4 | Reserved (zero observed). ACE does not read it, and writes zero when it rewrites the TDEF (verified) |

**These two fields are maintained very differently (verified vs ACE):**

- **Total entry count (`+0`) is *not* maintained on insert.** Access leaves it unchanged through live
  inserts — but **a delete decrements it** (see "On delete" below), and so does an **update that changes the
  row's key** in that index (see "On update"). It is written when the index
  is **built over the rows present** —
  `CREATE INDEX` (unique or not), a foreign key's backing index, and the rebuild of an index whose column an
  `ALTER COLUMN` changes — to the **number of entries the index then holds** (the rows, less those an
  IGNORE NULL index leaves out); and on **compact/repair**, to the row count. So an index created on an
  empty table and then filled by inserts reads `0`, while one created over six rows reads `6`. A writer must
  **not** set it on insert: that would falsely mark the file as compacted.
- **Unique entry count (`+4`) *is* maintained live** — Access advances it on **INSERT** by one when the row
  brings a key the index **does not hold at that moment**, and lowers it only on a delete that clears the
  last row holding a key, and then only for an index whose total is non-zero (see "On delete"). It equals the
  current distinct-key count only where no delete has left a gap the index never refilled.
  - **Unique or not, an index advances only for a key not already in it.** A unique index gains a new key with
    every row whose key has no Null in it, since that key cannot be there already; but it may hold a key with a
    Null more than once, and a repeat adds nothing (verified).
  - Keys are compared as index keys, so
    collation-equal text (`'a'`, `'A'`) is one key; a **Null is a key** like any other (a second Null adds
    nothing), except in an **IGNORE NULL** index, which does not hold a key whose **every** column is Null and
    so never counts it — a multi-column key with only **some** columns Null is held and counted (verified,
    below). A key whose
    last row was deleted **counts again** when it returns. A multi-column index compares the whole tuple.
  - An **UPDATE never advances it**, even one that gives a row a key no other row has (it can lower it — see
    "On update").
  - It is **one count per real index**: a relationship's logical index sharing a real index (a parent's
    primary key) does not advance it a second time.
  - **Building the index** — the same builds as `+0` above — sets it to the index's **distinct keys among
    the rows present**, discarding any earlier history: after two deletions, rebuilding an index whose
    cumulative count was `4` over rows holding `5, 6, 6, 8` gives `3`.
  - **Nothing else changes either count**: `ADD`/`DROP COLUMN`, `DROP INDEX` (the other blocks keep their
    values), and an `ALTER COLUMN` of a column no index covers all leave every block as it was. The same holds
    for a retype to or from Memo/OLE: only an index over the changed column is rebuilt — a primary key
    included — and a table referencing this one keeps its foreign-key index's counts.

**On delete — and the zero rule that governs both fields.** A delete is the one operation that lowers either
count, and it is gated on the total:

- **A block whose total (`+0`) reads `0` is left entirely alone** — total and unique both. A zero total marks
  an index Access is not maintaining a total for (one built empty and filled by inserts, per the bullet
  above), and Access stops touching the pair rather than taking it negative. This is **not** a clamp at zero:
  an index whose total was `0` and unique `3` comes back from a delete still `0` and `3`, where a clamp would
  have taken unique to `2`.
- **An IGNORE NULL index the row is left out of** (its key is Null in every column) is left alone as well — total
  and unique both: it never counted the row, so a delete does not count it out (a six-key index with one Null-keyed
  row beside them reads 6 and 6 after that row is deleted, then 5 and 5 after a keyed one).
- **Otherwise the total drops by one**, on every real index, for each row removed.
- **And the unique count drops by one** on those indexes where the deleted row was the **last** holder of its
  key — compared as index keys, exactly as on the insert side — **and is then held to no more than the
  total**, as on an update (verified). An index at total `6`, unique `7` over twelve rows of
  distinct keys reads `0`/`0` after they are all deleted — the sixth delete takes the total to `0` and the unique
  count with it, the six after it touch nothing — while its sibling at `0`/`13` stays `0`/`13`.
- **A `DELETE` with no `WHERE` that empties the table in one go** (see
  [page-09](page-09-released-data.md#a-delete-with-no-where)) sets **both** counts of every real index to `0`,
  whatever they read.

> This is why an index built empty and filled by three inserts reads unique `3` before a delete and unique
> `3` after it: its total is `0`, so the delete skips it. The rule is visible only on an index that *was*
> built over rows, where both fields move together.

**On update (verified).** An UPDATE that changes a row's key in an index — its entry moves — counts there
differently from a delete:

- **A block whose total reads `0` is left alone**, as on a delete.
- **Otherwise the total drops by one** for each row whose entry moves, and **the unique count is then held to
  no more than the total** — `unique = min(unique, total)`. Whether the old key had another holder does not
  matter, and the new key advances nothing. So an index at 6/4 reads 5/4 after one row's key changes (to a key
  it already held or to one it did not), one at 11/11 reads 6/6 after five rows' keys change, and changing
  every key of a 6/4 index takes it to 0/0.
- **Writing a column the index holds is a key move, whatever value it is given** — the one the row already has
  included (`SET K = K`), for every column type, in a plain, unique or primary index alike. A column no index
  holds, or one the statement does not write, moves nothing in that index.
- **The move is counted before the new key is checked against the indexes**, so an UPDATE that a unique, primary
  or `DISALLOW NULL` index then refuses has counted it, in **every** index holding a column it writes — those
  ahead of the refusing one in the table, the refusing one, and those after it — and the count stays. Five rows
  refused one after the other leave a five-key index at 0 and 0. A refusal before the indexes are reached — a
  Required column, a validation rule or a value too wide for its field — counts nothing. A statement that refuses its fifth row after four accepted ones
  leaves the five moves counted (a six-key index reads 1 and 1).
- An index the row is absent from before the update — an all-Null key in an IGNORE NULL index — is not touched,
  even when the update brings the row in.

> An index built empty does not show the update rule: its zero total leaves the pair alone whatever the update
> does, so on such an index an UPDATE appears to change neither count.

  LibRed maintains both this way — inserts, deletes and updates in `RowInserter`, builds in `SchemaEditor`'s index
  back-fill, which a retype runs only for the indexes over the changed column, Memo/OLE included — and exposes
  `+4` as `IndexDef.UniqueEntryCount`.


### 3.5 Index-data block (52 bytes)

| Offset | Size | Meaning |
| --- | --- | --- |
| `0x00` | 4 | Marker — `0x00000783` (1923) as ACE and Jet 4.0 write it; ACE never checks it, Jet 4.0 refuses a value above its build, 9801, once a write reaches the index ([page-02a §3.1](page-02a-tdef.md)) |
| `0x04` | 30 | **Exactly 10** column slots × (2-byte column id + 1-byte flags); column id `0xFFFF` = unused; flag `0x01` = ascending. This fixed array (no count field, no continuation) is why a Jet/ACE index — and therefore any `PRIMARY KEY`, `UNIQUE`, or `FOREIGN KEY` built on one — is **limited to 10 columns**. |
| `0x22` | 1 | Usage-map row |
| `0x23` | 3 | Usage-map page |
| `0x26` | 4 | **B-tree root page** |
| `0x2A` | 4 | Unknown / reserved (zero). Not read by ACE, and zeroed when it rewrites the TDEF (verified) |
| `0x2E` | 2 | Flags: `0x01` unique, `0x02` ignore-nulls (`WITH IGNORE NULL` — rows whose key is Null in every column excluded from the index), `0x08` required (`WITH DISALLOW NULL` / part of a primary key), `0x80` always-set (Access 2000+), `0x0200` the index a **complex** (multi-value / attachment) column is made with. Verified vs ACE: a plain index is `0x0080`, `IGNORE NULL` `0x0082`, `DISALLOW NULL` `0x0088`, a PK `0x0089`. The index every complex column gets when it is made is `0x0289` — unique, required, always-set and `0x0200` — and no other index carries `0x0200`: one created over a complex column afterwards is flagged as over any column (`CREATE INDEX` `0x0080`, unique `0x0081`, `DISALLOW NULL` `0x0088`, a foreign key's `0x0080`) and takes a data block of its own, a unique `DISALLOW NULL` one (`0x0089`) included (verified). DAO's `Indexes` collection does not list the `0x0200` index. A foreign key's child block (§3.6) carries `0x01` exactly when the relationship is one-to-one
(`MSysRelationships.grbit` `0x01`), and **this bit, not `grbit`, is what ACE enforces**: made to disagree, a
child index with the bit refuses a second child row with the same key although `grbit` says one-to-many, and
one without it accepts the duplicate although `grbit` says one-to-one (verified vs ACE). There is **no clustered flag**: `CLUSTERED`/`NONCLUSTERED` after `PRIMARY KEY` or `UNIQUE` in a constraint is accepted and stores nothing (the file is byte-identical without it), and DAO's `Index.Clustered` reads `False` even on an index created with it set. |
| `0x30` | 4 | Unknown / reserved (zero observed) — trailing bytes of the 52-byte block. Not read by ACE, and zeroed when it rewrites the TDEF (verified) |

> **The 10-column cap must be enforced on the incremental path too**, as must the 32-index cap below.
> `TableDefinition` rejects an over-wide index when a table is created with its indexes, but `CREATE INDEX` and
> `ADD FOREIGN KEY` on an existing table go through `SchemaEditor.InsertIndex`. A block builder that fills
> its ten slots and marks the rest unused silently stores a 10-column index for an 11-column request. ACE
> refuses outright — *"Cannot have more than 10 fields in an index."*
>
> That failure is quieter than the other overruns, and worse for it. Too many indexes yields a file Access
> cannot open, and an over-long record yields a row it cannot read; a truncated index yields a file ACE
> reads happily, holding an index over different columns from the ones requested.

> **Unique (`0x01`) enforcement treats NULLs as distinct (verified vs ACE).** A `UNIQUE` index (that is
> `WITH IGNORE NULL` or not) rejects a duplicate **non-null** key but permits **multiple NULL** keys — two
> rows may both be null in the indexed column(s). So uniqueness is enforced only over the non-null keys; a
> row with a null in any indexed column is exempt (matching SQL's "nulls are distinct"). LibRed enforces
> this on insert/update (`IndexTree.KeyExists`, skipping null-keyed rows), and rejects
> `CREATE UNIQUE INDEX` when the rows that already exist are not unique — scanned up front, before the
> TDEF is written, so a rejected statement leaves the file untouched. A `WITH IGNORE NULL` index
> (`0x02`) additionally leaves out of the B-tree entirely a row whose key is Null in **every** column; a row
> whose key has only **some** columns Null is held and counted like any other (verified vs ACE: a two-column
> `WITH IGNORE NULL` index over rows `(1, Null)`, `(Null, Null)`, `(1, 2)` holds the first and third rows in
> its leaf, unique entry count 2). The two rules differ on a multi-column key: uniqueness exempts a Null in
> **any** column, IGNORE NULL leaves out only Null in **all**; over one column they coincide. A
> `UNIQUE ... WITH IGNORE NULL` index follows both rules at once (verified vs ACE: over `(A, B)`, the key `(1, Null)`
> is accepted twice and both rows are held in the leaf; statistics are 2 entries / 1 unique when the index is built over
> the two rows and 0 / 1 when filled by the inserts). A PK (`0x08`
> required) forbids nulls, so the question doesn't arise.

> **Required (`0x08`) and the primary key over existing rows (verified vs ACE).** A table has **one** primary
> key: adding a second — by `ALTER TABLE … ADD CONSTRAINT … PRIMARY KEY` or `ADD COLUMN … PRIMARY KEY` — is
> refused with *"Primary key already exists."* A required index (a primary key, by any of the three ways of
> adding one, or `WITH DISALLOW NULL`) over rows that already exist is refused when a row has a NULL key —
> *"Index or primary key cannot contain a Null value."* That is what an `ADD COLUMN … PRIMARY KEY` on a table
> holding rows meets, since the new column is NULL on every old row; the exception is an AutoNumber column,
> which numbers the old rows as it is added (§3.1) and so takes the key. A `WITH IGNORE NULL`
> index is not required and is accepted over the same rows. The rule holds on every later write too: an
> `INSERT` or `UPDATE` that leaves a NULL in any column of a required index is refused with the same message.
>
> **An AutoNumber takes no `UPDATE`** (verified vs ACE) — *"Cannot update 'Id'; field not updateable."* — even
> `SET Id = Id`, whether or not it is a key. On `INSERT` an explicit number is accepted and the counter carries
> on after it (50, then 51); an explicit NULL is refused.
>
> **`ON UPDATE CASCADE` reaches the statement's own rows, and keeps going down.** Where the parent and child
> ends are the same table, a row the cascade rewrites may also be a row the `UPDATE` is itself rewriting:
> `Emp(Id, MgrId → Emp.Id)` holding `(1, null), (2, 1)` under `SET Id = Id + 100` comes out of ACE as
> `(101, null), (102, 101)` — the cascaded key is in the row ACE writes, not overwritten by it. And a cascade
> carries on through a grandchild: `P ← C ← G`, each `ON UPDATE CASCADE`, moves all three on `UPDATE P SET
> Id = 5`. Both verified against ACE.

A table has **at most 32 index-data blocks** (the `0x33` count, §3.1) — the Jet/ACE "32 indexes per
table" limit, counting the indexes that back primary keys, unique constraints and the child side of
relationships. Incoming relationships add *logical* index-info blocks (§3.6) that reuse an existing data
block, so they do not count toward `0x33` — but they are **not** thereby unconstrained. The logical count
at `0x2F` is capped as well, and it is the easier of the two to overrun.

Microsoft documents the limit against the **logical** count, not the physical one:

> Number of indexes in a table: **32**, including indexes created internally to maintain table
> relationships, single-field and composite indexes.

"Indexes created internally to maintain table relationships" are the `0x2F` entries a table gains when
something *references* it. So the budget is:

```
0x33 = every index with its own B-tree
       primary key, UNIQUE, plain CREATE INDEX, and the CHILD side of each foreign key
0x2F = 0x33 + one entry per INCOMING relationship (this table as the referenced end)
```

The child side of a foreign key is a real index and costs one from each count — its **own**, even when a
primary key or unique index already covers exactly those columns, though not when a plain index does (§3.6,
*One data block, several logical indexes*); only the parent end is free of storage, reusing the index already
over the referenced columns. So being *referenced* is what spends the
budget invisibly. A self-reference lands both ends on one table: one data block, two logical blocks.

Because a data block must be named by a logical block, `0x33 ≤ 0x2F` always holds — which makes `0x2F` the
binding constraint and `0x33` derivable from it. It is also why the physical cap cannot be reached in
isolation: 33 plain indexes push both counts to 33 together.

> **Overrunning the logical count writes a file Access cannot read.** ACE's own DDL refuses such a table —
> *"There are too many indexes on table '…'. Delete some of the indexes on the table and try the operation
> again."* A file written with one anyway makes Access log `-1206 Unrecognized database format` plus
> `-1305 … could not find the object '…'` entries into `MSysCompactError`, and the table is absent from the
> object list. Nothing in that failure names indexes or a limit.
>
> **The boundary is exactly 32, on the logical count alone** (verified vs ACE):
>
> | `0x2F` | `0x33` | continuation | ACE |
> | --- | --- | --- | --- |
> | 32 | 1 | none | reads the table |
> | 33 | 1 | none | refuses it |
>
> A continuation page plays no part. A logical count merely *exceeding* the data count is ordinary and
> harmless; only the magnitude matters. Both counts must be validated on the **incremental** write paths,
> not only at create time: a table built one `CREATE INDEX`/`ALTER TABLE` at a time never passes through
> the whole-table check.


### 3.6 Index-info block (28 bytes) — one per *logical* index

| Offset | Size | Meaning |
| --- | --- | --- |
| `0x00` | 4 | Marker — `0x00000659` (1625) as ACE and Jet 4.0 write it; ACE never checks it, Jet 4.0 refuses a value above its build, 9801, once a write reaches the index ([page-02a §3.1](page-02a-tdef.md)) |
| `0x04` | 4 | **Logical index number** (`index_num`) — a unique id per logical index, `0 … logicalCount-1` |
| `0x08` | 4 | **Real index-data block ordinal** (`index_num2`) this logical index uses, `0 … realIndexCount-1` |
| `0x0C` | 1 | Foreign-key index type: `0x00` = none, `0x01` = **incoming** (this table is the parent/referenced end), `0x02` = **outgoing** (this table is the child/referencing end), `0x03` = **outgoing, `FOREIGN KEY NO INDEX`** (verified vs ACE: identical to `0x02` — same data block and same parent incoming `0x01` block — only this type byte differs) |
| `0x0D` | 4 | Foreign-key index number: the `index_num` (`0x04`) of the **matching logical block on the other table**; `0xFFFFFFFF` when not a relationship |
| `0x11` | 4 | Foreign-key table page (the *other* table's TDEF page; non-zero ⇒ a relationship index) |
| `0x15` | 1 | Update action: `0x04` plain index; on a relationship `0x00` = no cascade, `0x01` = cascade update. With `0x16`, what ACE acts on — not `MSysRelationships.grbit` (verified vs ACE: made to disagree, ACE follows these bytes) |
| `0x16` | 1 | Delete action: `0x04` plain index; on a relationship `0x00` = no cascade, `0x01` = cascade delete, `0x02` = **`ON DELETE SET NULL`** (verified vs ACE) |
| `0x17` | 1 | Index type: `0x00` = plain secondary, `0x01` = primary, `0x02` = foreign/relationship |
| `0x18` | 4 | Unknown / reserved (zero observed) — trailing bytes of the 28-byte block. Not read by ACE, and zeroed when it rewrites the TDEF (verified) |

The index **name** read at the same ordinal applies to this logical index. To name the
physical (data-block) index, prefer a real index's name over a foreign-key relationship's
(distinguished by `0x11` ≠ 0), and take `IsPrimaryKey` from the type byte `0x17`.

> **Writing a relationship's logical blocks (verified byte-for-byte vs ACE).** The **child** (referencing)
> table gives its FK-column index a *single* logical block that **is** the relationship: `index_num2` → the FK-column data
> block, `0x0C = 0x02` (outgoing), `0x11` = parent page, `0x17 = 0x02`, name = the constraint name.
> That FK-column data block is a real index of the relationship's own, never shared with a primary key or
> unique index over the same columns (a plain index over them is another matter, below), and it is
> **non-unique unless the relationship is one-to-one**
> (`MSysRelationships.grbit` `0x01`, which SQL never sets): then its unique flag (§3.5, `0x2E` bit `0x01`)
> is set, and ACE refuses a second child row with the same key (verified vs ACE, on a child primary-key column
> and on a plain one).
> The **parent** (referenced) table gains an **extra** logical block beyond its data blocks:
> `index_num2` → its referenced-key (PK) data block, `0x0C = 0x01` (incoming), `0x11` = child page,
> `0x17 = 0x02`, name = the hidden name **`.r` followed by index_num in base 16, with the letters `A`–`P` as
> digits, least significant first** — `.rB` for block 1, `.rP` for 15, `.rAB` for 16, `.rBB` for 17, `.rOB` for
> 30 (verified vs ACE for 1–30 in `CREATE TABLE`, and for 1–3 in `ALTER TABLE`). A one-letter reading, `'A' +
> index_num`, agrees only up to 15. The two ends cross-reference: each block's `0x0D` holds the other block's `index_num`
> (`0x04`). Logical blocks are stored **sorted by name in the database's collation** (page 0's), the order
> index keys in that collation sort in: case ignored, `_` and most punctuation before digits and letters,
> hyphen and apostrophe weighed after the letters, accented letters beside their base letter, each locale's
> own letters where it places them (Spanish `ch` after `cz`; Norwegian/Danish `æ ø å aa` after `z`), and the
> hidden `.r` names first (verified vs ACE under General v0 and v1, Spanish, Swedish/Finnish,
> Norwegian/Danish, Czech, Turkish and French). Names equal in that collation are one name: ACE refuses an
> index `ss` beside `ß`, and `ae` beside `æ` except in Norwegian/Danish, where `æ` is a letter. `index_num` is
> assigned in creation order: within one `CREATE TABLE` the blocks are numbered in the order declared — keys,
> unique constraints and foreign keys alike — a self-reference's incoming block taking the number straight after
> its outgoing one (verified vs ACE: a primary key, a self-referencing FK, a `UNIQUE` and a second self-referencing
> FK are numbered 0; 1 and 2; 3; 4 and 5, so the incoming blocks are `.rC` and `.rF`). A new block —
> an index, an outgoing or an incoming relationship block — takes the **lowest number no block holds**
> (verified vs ACE: with 1 and 2 free below a live 3, a new index takes 1; a parent's incoming block likewise
> takes its lowest free number). Dropping an index or a relationship removes a block *without* renumbering the
> survivors' `index_num` (only their data ordinals shift), so the free numbers are gaps: neither the logical
> block count (which collides with a live block, leaving two blocks claiming the number each end's `0x0D`
> cross-link names) nor `max(index_num) + 1` is the number ACE uses.
>
> **The incoming blocks' stored order — sorted by their `.r` names — is the order ACE applies a deleted or
> re-keyed row's relationships in** (verified vs ACE): a self-referencing table with a NO ACTION and an ON DELETE
> CASCADE relationship, its child row held by both, is deleted when the cascade's incoming block comes first and
> refused when the NO ACTION's does. It is the stored order, not `index_num` order: with the NO ACTION's block
> numbered 2 (`.rC`) and the cascade's 17 (`.rBB`, stored first), the row is deleted. Nor `MSysRelationships` row
> order, nor the child's data-block order: a relationship dropped and added again takes back its freed lowest
> number, so its `.r` name and its place among the incoming blocks, and ACE applies it first again although its
> `MSysRelationships` row and its data block now come last. A key `UPDATE` refused by two NO ACTION children
> names the same first one.
>
> **One data block, several logical indexes.** A new index over exactly the columns, directions and flags
> (§3.5 `0x2E`) of a data block the table already has takes no block of its own: its logical block names that
> one, and nothing else is written — no statistics, no root, no usage-map row (verified vs ACE). What kind each
> index is does not enter into it, only the block: two plain indexes over `(C)` share, as do two unique ones,
> two `IGNORE NULL` ones, two descending ones, a unique index and a `UNIQUE` constraint, a unique
> `DISALLOW NULL` index and the primary key (`0x89` both), two relationships over one column, and a plain index
> and a relationship's child index — whichever of a pair came first, and inside one `CREATE TABLE` as well. A
> flag or a column apart keeps them apart: plain beside unique, `IGNORE NULL` or `DISALLOW NULL`, ascending beside
> descending, a relationship beside a `UNIQUE` or the primary key over its column, a column list beside a prefix
> of it. A **one-to-one** relationship's child index is unique (`0x81`), so it is the `UNIQUE` index over its
> columns that it shares, and it still keeps apart from the primary key (`0x89`) over them (verified vs DAO). Dropping one of the names — `DROP INDEX`, or `DROP CONSTRAINT` for a relationship — takes only its
> logical block and name; the data block, its statistics and its B-tree stay with the name that is left
> (verified). In a `CREATE TABLE` the constraint declared later is the one that shares: it takes no usage-map
> row and no root, so the rows and roots go to the others in declaration order as if it were not there
> (verified). LibRed shares exactly so on `CREATE TABLE`,
> `CREATE INDEX` and `ALTER TABLE … ADD CONSTRAINT`.
>
> The parent key must be a **unique or primary** index over the referenced columns. Over a plain
> non-unique index ACE refuses the relationship — *"No unique index found for the referenced field of the
> primary table"* — while the same shape over a `PRIMARY KEY` succeeds. A self-reference is held to the same
> rule (verified): another relationship's index over the referenced columns, being non-unique, does not serve.
> In its own `CREATE TABLE` only a key declared **earlier** in the statement serves; one declared after the
> reference gets the same refusal (verified), and a referenced column itself declared after the reference is
> refused as *"Invalid field definition '…' in definition of index or relationship."*
>
> **Each child column must have its parent column's storage type** (verified vs ACE over every pairing of the
> column types). Lengths do not matter: `TEXT(5)`, `TEXT(20)` and `CHAR(10)` pair with one another, `DECIMAL`s
> of any precision and scale pair, and `BINARY` pairs with `VARBINARY`. An AutoNumber is a Long on either side.
> Any other pairing is refused — *"Relationship must be on the same number of fields with the same data types."*
> — as is a column count that differs between the two sides.
>
> **A Null in the key is a value like any other** (verified vs ACE): a child row Null in some of the columns needs a
> parent Null in the same ones, one Null in all of them needs no parent, and deleting a parent with a Null in its key,
> or changing that key, applies the relationship's rule to the children holding it. A row of a table that is its own
> parent, given an all-Null foreign key by the same `UPDATE`, is not its own child.
>
> **`REFERENCES table` with no column list references the parent's primary key** (verified vs ACE): the child
> columns pair with the key's columns in order, whatever either side's columns are named, and
> `MSysRelationships` records those key columns. The parent must have a primary key — a unique index does not
> stand in for one — or the relationship is refused with *"Cannot create relationship. Referenced table '…'
> does not have a primary key."* In a table referencing itself, `CREATE TABLE` resolves the reference against a
> primary key declared **earlier** in the statement; with the key declared after the reference, it is refused.
> Cascade `ON UPDATE`/`ON DELETE` set `0x15`/`0x16` to `0x01` on **both** ends' blocks.
>
> **Self-reference** (a table whose FK targets itself): both ends live in the **one** TDEF, each with
> `0x11` = the table's own page — an outgoing `0x02` block (`index_num2` → the FK-column index) and an
> incoming `0x01` block (`index_num2` → the referenced-key index), cross-referenced by `index_num`. In a
> `CREATE TABLE` the incoming block takes the number straight after its outgoing one (verified byte-for-byte vs
> ACE; see the numbering rule above). Added to an existing table, the outgoing
> block takes the lowest free number and the incoming block the next free one above it (verified: with 1 free
> below a live 2, outgoing 1 and incoming 3, named `.rD`).

> **`index_num` (`0x04`) vs `index_num2` (`0x08`) (verified).** `0x04` is the
> logical index's own unique number; `0x08` is the ordinal of the **real index-data block** (§3.5)
> it maps to. They differ because **several logical indexes share one real block**: a relationship
> (`0x11` ≠ 0) reuses the real index on *this table's* side of the foreign key rather than owning its
> own. A referenced table's primary-key block is named both by its own PRIMARY logical block and by
> each **incoming** relationship (same `index_num2`, `fkTablePage` = the child table), while its
> **outgoing** FK relationships map to the child-column real indexes. So `index_num2` points to the real
> index on this table's side — the child FK column for an outgoing FK, the referenced key (PK) for an
> incoming one — which is exactly mdbtools' "index into index cols list". LibRed's reader resolves an index's
> columns, root and name through `0x08` (`LogicalIndexSpec.DataOrdinal`); `0x04` (`Number`) pairs a
> relationship's incoming block with its child's when a parent's relationships are put in order, and the
> writers number a new block and cross-link the two ends by it.

