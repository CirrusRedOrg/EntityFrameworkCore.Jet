# Locking — how it was measured, and LibRed against ACE

The specification of ACE's locking protocol is [format/locking.md](../format/locking.md). It states what ACE
does; this file keeps what that statement rests on: how the behaviour was measured, the observations whose
numbers carry the rule, and the runs in which LibRed and ACE shared a file. Read it to judge how firm a rule is,
or to measure it again — not to learn the protocol.

## Method

- **Engine.** ACE 16 (`Microsoft.ACE.OLEDB.16.0`, x64) over OLE DB, and DAO for recordsets and workspaces; a
  shared user, a second shared user (in another process, and as a second connection of the same process), and
  exclusive and read-only opens.
- **Instruments.** ACE's file calls — `CreateFile`, `LockFile`/`UnlockFile`, `ReadFile`/`WriteFile`,
  `FlushFileBuffers` — decoded by `tools/JetLockTrace`. They come from `tools/JetLockScenario --trace <file.csv>`,
  which drives ACE one command at a time and records its file calls in-process, or from a ProcMon capture.
  `JetLockTrace` also probes who is connected (`probe`), holds one lock as another user (`hold`) and samples the
  commit slots (`watch`). A held lock "from another handle" in the spec is a second `JetLockFile` handle, or a
  `JetLockScenario` `lock` command, playing another user.
- **LibRed against ACE.** LibRed's behaviour is checked by running the same statements through both engines on
  copies of one file and diffing the whole files, and by tests that take a lock as another user. A rule stated as
  "LibRed's file is ACE's byte for byte" was checked that way.
- **Timing.** Every ACE timing (rounds of ~2.2 s, the ~500 ms deferred write, the 5-second poll) is read off the
  traced calls' timestamps. ACE's statements in a test that waits on ACE's deferred write are kept 1.5 s apart,
  because of the not-written waits below.

## Observations behind rules

### Counts left wrong by a refused definition page (locking §6.2)

After a refused `DELETE` and the hold let go, the same session's next statements counted from the file's values:
an `UPDATE` moving a `TEXT` key took that index's total 196 to 195, a `DELETE` the row count 205 to 204 and the
total to 194, an `INSERT` the row count back to 205 — over 203, then 202, then 203 rows: one row, and one index
entry, too many throughout. A later `DELETE` of another user took 207 to 206 with 205 rows left.

### `COMMIT` adds its count to the file's (locking §8.4)

Another user's `DELETE` beside the open transaction took a 400-row table's count to 399, and the `COMMIT` of the
transaction's one `INSERT` made it 400, of its one `DELETE` 398.

### The waiting batch (locking §8.2)

- `Jet OLEDB:Flush Transaction Timeout` set to 1500: the batch went out 1511 ms after the statement;
  `FlushTransactionTimeout` 0 and `SharedAsyncDelay` 50: 60 ms after; `SharedAsyncDelay` 1000: 1013 ms after.
- An autocommit `UPDATE` and then a transaction's `UPDATE` at once: the first's page went out 511 ms after it, the
  transaction still open.
- An autocommit `UPDATE`, then a transaction's `INSERT` 264 ms later whose early write joined it: one batch,
  513 ms after the `INSERT`.
- A failed `UPDATE`'s foreign-key byte went 511 ms after it.
- A large statement: an `UPDATE` of 65,536 rows on 7,282 pages wrote 22 batches of 18 to 393 pages while it ran,
  only the last 512 ms after it returned; an `INSERT … SELECT` the same.
- DAO: seven `AddNew`/`Update` in a row went out as one batch 510 ms after the last.
- Early write: an `INSERT` 300 ms after another found the definition page still held, took no lock and did not
  start the wait again.

### Waits that do not end (locking §8.2)

- An `UPDATE` every 0.7 s on one connection: 16 of 48 batches stayed to the next statement, two in a row each time;
  every 1.06 s, 10 of 59, singly; every 6.7 s, none of 18; a single statement after a second's pause, none.
- An `INSERT` into a table with a complex column, on its own and inside a transaction, the file calls traced: a
  statement begun 9 to 980 ms after ACE's last deferred write had its batch, or its early write, left unwritten in
  24 runs of 43 (17 of 28 inside a transaction, 7 of 15 on its own), through a 1.5 s idle, with no pattern found in
  the gap. Begun 991 ms to 2.5 s after that write it was written about 510 ms after the statement (29 of 29), as it
  was when begun before that write had gone out (2 of 2), right after the statement before (16 of 16) or beside a
  second connection (8 of 8).
- In one process that had run many other ACE and LibRed connections first, an ACE `INSERT` on its own was not in the
  file after 12 s, its pages still locked, and its next statement wrote it (one run of five timed; in the others it
  came at 523–530 ms).

### Failed statements (locking §8.5)

Measured with ACE 16 as user 1, on files LibRed built; the slot read at the statement's return, about 2 s later and
after close. The memo set by the multi-row `UPDATE` was 24,000 characters; the AutoNumber `INSERT` refused at a
unique index added the index count at `0x43` of that table; the `INSERT … SELECT` that had reserved a run was 40
wide rows refused at the 23rd. The run-reserving `ROLLBACK` was measured with 1,290 `INSERT`s, and with a
24,000-character memo `UPDATE` and a 28,000-character `INSERT`.

### A page write the file refuses (locking §8.6)

Measured on ACE 16 x64 with the file calls traced: the deferred write tried 503 ms after the statement and not
again through a 12 s idle (two of its 5-second ticks); a page joining what waited started the wait again and the
timer wrote both 508 ms after it; another connection's `UPDATE` waited out the page lock's retries and failed with
3218 for as long as the first connection idled (9 s).

### `FlushFileBuffers` (locking §8.8)

A tick 2.2 s after the last batch flushed; one 1.99 s after did not.

### A cache that is behind (locking §9)

- A count over a cached root whose leaves another user emptied — 4,096 rows before, 1,195 after — came back 602.
- A `COUNT(*)` answered from a cached index over a table of 3 rows, three deleted by another user, gave 6.
- 3159 after another user's `CREATE INDEX` happens between two ACE processes, so it is ACE's own behaviour, not a
  reaction to anything LibRed writes.

### Other

- An `INSERT … SELECT` locking its definition page once: forty rows over five new data pages.
- A page the free map gives out is written with no lock: an `INSERT`'s chain written onto the pages a `DELETE` had
  freed, the first of them held by another handle throughout, was not refused.
- Another user's byte on an `INSERT`'s own definition page, held from a handle registered as user 5, did not stop
  ACE's `INSERT` (no wait, no error, the row written); whether that table had an AutoNumber was not recorded.

## LibRed and ACE in one file

Each of these ran LibRed and ACE 16 against one file at once, LibRed as user 1 unless said otherwise.

- **Commits.** With their writes taking turns, each read the other's rows within its own poll: ACE under 7 s after
  LibRed's write, and LibRed at the first of its 5-second ticks after ACE's slot moved. ACE's slot rose by exactly
  its number of `INSERT`s, each landed before LibRed read it, and by nothing at close. A file LibRed has written its
  slot in opens, reads and writes in ACE.
- **Page locks.** Each refuses the other's page with 3218, goes ahead once the other lets go, and neither loses the
  other's change on that page.
- **Foreign keys.** ACE's parent `DELETE` beside LibRed's child `INSERT` in a transaction failed with 3218 after
  about 2.2 s, and with 3200 after LibRed's `COMMIT`; LibRed's parent `DELETE` beside ACE's child `INSERT` in a
  transaction the same.
- **Long values.** LibRed's read of a chained memo just after ACE's `UPDATE` of it in an open transaction waited for
  ACE to let the old chain's first page go and read the committed value; ACE's `UPDATE` of a chained memo LibRed was
  reading in a statement was refused with 3202, and went ahead once LibRed had let its byte go; LibRed's `UPDATE` of a
  chained memo ACE had just read waited for ACE's read byte to go, and went ahead.
- **MSysObjects' definition page.** ACE's `INSERT` in a session that had written a system table, beside another
  handle's hold of page 2 — LibRed's open transaction that created a table holds no definition page before its
  `COMMIT`, as ACE's holds none — returned at once and its row was there after; LibRed's `INSERT` in such a session
  made while ACE held page 2 after its own returned at once, and each read the other's row.
- **Table locks.** While ACE held a table in a transaction (an `UPDATE` in it), LibRed's `ALTER TABLE … ADD COLUMN`
  and `CREATE INDEX` were refused, and failed with 3211 once LibRed's retries were spent; after ACE committed both
  succeeded and ACE read the new column on its next statement. LibRed holding a table in a transaction refused ACE's
  `ALTER TABLE`, which failed with ACE's own 3211 after about 2.2 s; after LibRed committed it succeeded, and LibRed's
  next statement read the new column. ACE reading a table in a loop while LibRed added columns to it one statement at
  a time: no statement of either failed, and ACE read each new column on the statement after it.
- **Catalog changes.** A table LibRed creates appeared to ACE within its 5-second refresh, not on its next statement
  (ACE gave 3078 meanwhile), as one another ACE user creates does; one LibRed dropped was gone on ACE's next statement
  (3011). After a LibRed `CREATE INDEX`, ACE refused reads of that table with 3159 until its 5-second refresh, as it
  does after another ACE user's.

**Byte for byte.** After the same statements LibRed's file was ACE's byte for byte for: `UPDATE`s, setting rows to
the values they hold included; `INSERT`s and `DELETE`s — one row and several, a cascade, ones refused part-way, one in
a transaction; the failed statements of locking §8.5 other than a multi-row `UPDATE`; a rolled-back `INSERT`; a
`ROLLBACK` of a transaction that reserved a run; a `DELETE` refused a chain's first page; and the format-version
raises (`CREATE TABLE`, `ADD COLUMN`, `ALTER COLUMN` with `BIGINT` or `DATETIME2`, of a plain table and of a `MEMO`
table). After 37 design changes on their own, and 34 each in a transaction, it was ACE's but for the catalog rows'
dates.
