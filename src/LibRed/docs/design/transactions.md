# LibRed transaction & concurrency design

Status: **draft / accepted direction** · Date: 2026-07-18

> **Implementation note (2026-07-24) — isolation is a deferred-write overlay, not undo + strict 2PL.**
> Isolation shipped by a simpler route than the write-through-undo-under-held-locks sketch in §3 L1 / §4.
> `PageChannel` now buffers a transaction's writes into a **private per-connection overlay**
> (`page → uncommitted bytes`) instead of writing them through to disk and the shared page cache. Reads on the
> owning channel see the overlay (read-your-writes); every other channel on the file sees only committed
> state — so a concurrent reader never observes an uncommitted page. **Commit** replays the overlay to
> disk + shared cache in the order ACE writes a batch's pages (`format/locking.md` §8.1); **rollback** simply discards it (nothing to restore, truncate,
> or flush); **savepoints** snapshot the prior overlay state per frame (`Transaction`). This gives
> **read-committed** isolation **without holding exclusive locks for the transaction's lifetime** — so the
> writer-serialization / reader-blocking of strict 2PL (§4) is not needed for isolation, and EF's parallel
> shared-store tests (each mutating inside a rolled-back transaction) no longer leak into concurrent readers.
> The overlay is `TransactionState`'s page records. The in-process `ILockManager` page lock is held only for the
> duration of an individual committed page write, not the whole transaction; a Jet user's page lock (§8) is held from
> its first lock to the end of the batch that writes the page. Before publishing, commit compares every page's committed plaintext image with the image
> from which that overlay page was first derived, under a per-file publish gate. Writers touching disjoint pages
> may both commit; if another connection changed an overlapping data/index/TDEF/usage-map page, the stale commit
> fails with a write conflict and remains open for rollback. This prevents silent lost updates without strict
> two-phase locking. (Between connections that are Jet users — a shared open on Windows — the conflict is met
> earlier, at the statement, as a page lock refused with ACE's 3218: §8.) If publication itself fails after writing some pages, that prefix is restored from the
> validated baselines (and appended tail pages are truncated), leaving the transaction open and rollbackable.
> **A page check cannot see what a transaction only read**, which is where write skew gets in: an
> `INSERT` checks its foreign key's parent row and writes no page for it, so a concurrent connection may delete
> that parent, and each transaction's precondition holds at the moment it is checked while the pair of them
> leaves a child referencing nothing. So a transaction also carries a **read set** of the conditions its writes
> depend on (`PageChannel.DependOn`), each re-evaluated under the publication gate before anything is
> published; a commit whose condition has stopped holding is refused like a write conflict. The conditions are
> semantic rather than physical — the FK's parent is sought again, not its page compared — so an unrelated row
> on the same page cannot produce a false conflict. A missing parent only refuses the commit while it is still
> needed: while the relationship survives and a child row still holds the key, so a transaction that later
> deleted or moved its child, or dropped the relationship, commits. The relationship is identified by the
> definition pages of its tables and the ids of its columns, so renames inside the transaction do not lose it,
> and one dropped and added again under the same name over other columns is a different relationship. The same
> hole exists from the parent's end: a `DELETE` of a parent row, or a change to its key, that found no child
> (or cascaded or nulled the ones it found) writes nothing another connection's child insert would conflict
> with, and that insert finds the parent it has not seen deleted. So the parent side registers the same
> condition for the key it removed — no child row may hold it without a parent row holding it too. It is one
> condition from either end, so a condition registered under a key the transaction already holds (the same
> relationship and key) is held once. `ALTER TABLE … ADD FOREIGN KEY` reads the same way, checking every existing child row against its
> parent, so it registers one condition for the relationship: while it survives, every child row still has its
> parent. ACE gets the same guarantee by holding both tables exclusively until the transaction ends. Between Jet
> users the child's check is met earlier, as ACE meets it: the check takes the shared byte on every page of the
> parent's index its seek of the key goes down and holds them to the transaction's end, so the other connection's
> `DELETE` or `INSERT` of a parent row is refused at the statement with 3218, and the child's `INSERT` beside an
> uncommitted parent `DELETE` with 3624 (locking.md §6.4). A reference checked under those bytes is not recorded in
> the read set (`PageChannel.CheckReference`, `DependOn`): the bytes hold it, and the commit reads no parent again,
> as ACE's reads none. The read set stays for connections that take no locks — an exclusive open, off Windows —
> for a reference whose check could not seek through an index, and for the parent's side, a Jet user's included. A savepoint rollback drops the conditions recorded after it, and their keys, along with the writes that
> needed them.
> Schema-changing commits also advance a shared per-file catalog generation; other open
> connections invalidate their parsed table/relationship/view caches on the next catalog access, while ordinary
> DML does not force a catalog reload. The undo log described below is gone, and with it the before-image
> `SavepointStack`: savepoint frames live in `Transaction` and snapshot overlay state. Everything else here — the
> lock-manager layering (L0), the ACE co-residency constraint (§2), commit-byte / cross-process protocol — still
> stands as the roadmap. Of the cascade design in §3 L3, the **delete** cascade is the bounded worklist; an
> **ON UPDATE** cascade recurses one call per level instead (a rewritten child applies its own relationships), and
> terminates because a row already holding the new key is not rewritten again. See `TransactionIsolationTests`.

> **Deferred (2026-09-24) — the commit-byte protocol and the Jet lock manager (§3 L0, phases 7–8).** The two
> are one job, not two: a writer's commit slot is `0xE00 + 2n` for *its own* user number *n*, and that number
> comes from the position it takes in the `.laccdb` — so there is no writing the commit table without first
> doing the lock-file registration. The lock side has since been **measured** (ACE 16, two users): the lock
> offsets and shapes, the `.laccdb` record, its lifecycle, the lock lifetimes, the retry and error behaviour, the
> idle 5-second read of the commit table and the order of a user's own slot writes around a batch of page writes
> are all in [locking.md](../format/locking.md) and [page-00 §2.2](../format/page-00-database.md). Page 0 is
> **not** under a byte-range lock (no byte-range lock is taken on the database file at all). What the 5-second
> read compares is measured too — every slot but the user's own, with what it last read there
> ([locking.md §8.1](../format/locking.md#81-commit-slots-and-batches)). What is still missing is the slot of an exclusive holder and of a
> second concurrent user during a multi-page batch. The values
> themselves are measured: a multi-page batch writes `00 00`, the pages, then the user's counter plus one; a
> one-page batch writes the page then counter plus one only. LibRed now does the **registration** (on Windows):
> a shared or read-only open takes a user number in the lock file exactly as ACE does — the group-0 byte, the
> group-1 byte in row-level locking mode, the 64-byte record — and its close deregisters it and deletes the file,
> which any other user's handle on it refuses
> (`JetUserRegistration`, one per `PageChannel`: every connection is a Jet user of its own, see "Connections of
> one process" below). And it does the **commit slots**: `BatchPublisher.PublishBatch`, which every publication goes through —
> a commit's overlay and a write outside a transaction alike — writes appended pages, then `00 00` before two or
> more existing pages, the pages, and the counter plus one, to slot *n* as shared user *n* or slot 0 holding the
> file exclusively; page 0 is written whole, its table taken from the file as it is written. A registered user's channel has a `PageCache` of
> its own and reads the table on its tick, every 5 seconds from its open, as ACE's user does, and at no statement,
> lock or commit (`BatchPublisher`'s tick, `PageCache.Poll`); when a slot other than its own has moved
> (its own slot does not count, whoever wrote it), it drops every cached page and marks the schema changed. The exclusive holder's use of slot 0 follows the
> shared rule unmeasured — its values cannot be sampled while it holds the file. And it takes **ACE's page write
> locks**: a registered user locks each page already in the file when it first joins the transaction — written, or
> locked before it is read, at the point its commit baseline is recorded, so the baseline is read under the lock;
> outside a transaction, inside the one-page publication — with ACE's exclusive range on the `.laccdb` handle, and
> lets go after the batch that writes it has ended with its slot write, or when the transaction, or the savepoint
> frame that first locked it, is rolled back. An index page a write goes through on its way down to an entry is locked the same and joins the
> overlay as the file has it (`PageChannel.LockOnTheWay`), so it is held and let go as a written page is and no
> batch writes it; and a page an `UPDATE` writes for a row it matched, or for an index on a column it names, is
> one the commit writes though it is as committed (`WritePage`'s `rewrite`, noted in `TransactionState.Changed` as a
> changed page is) — both as ACE does (locking.md §6.2). `LockLedger` is the record of which of the connection's
> owners holds each lock (locking.md §11.1). The OS lock belongs to the channel's own lock-file handle: `JetUserRegistration` counts the channel's holders of each
> lock — its transaction, its statement, a result being read — under a lock of its own, takes the range when the
> count leaves zero and releases it when it returns there. A refused lock is retried as ACE retries it (21
> attempts, 100 ms apart, then ACE's 3218 *"Could not update; currently locked."*), with the statement's publish
> gate held throughout: in-process readers and writers of the file wait with it, up to about 2 s. A lock newly
> taken reads its page from the file (`PageChannel.ReadUnderLock`): the cached image is let go, and what the
> statement then writes is derived from the page as read, as ACE's is. Every writer locks a page before it reads
> the bytes it changes; a row an `UPDATE` or `DELETE` read before its page's lock is read again under it when the
> page differs from the one the connection had (`Table.LockRow`), and the engine evaluates the statement's `WHERE`
> and `SET` on the row as read. No statement is run again. And it takes **ACE's table locks**: `JetDatabase.OpenTable` — where
> every table a statement reads or writes is opened, and the catalog's own reads are not — takes the region-4
> shared byte, and `Table`'s write path the region-5 byte under a momentary region-6 lock; the schema editor's
> table resolution (`DesignTable`, and `DropTable`, `RenameTable`, `Create`) takes region 4 exclusively.
> `PageChannel.LockTable` decides the owner: a table's write and design locks belong to the open transaction — a
> lone writing statement's implicit one included, so its DDL locks go inside it — released at commit and rollback
> and not at a savepoint rollback, as ACE keeps a table a failed or rolled-back statement wrote in use until the
> transaction ends (measured); a statement's read locks, a writing statement's source tables included, belong to
> the statement, the outermost `ReadConsistent`/`WriteExclusive` scope, as does every lock outside a transaction.
> An `UPDATE` and a `DELETE` take their target's write locks before reading a row (`Table.BeginUpdate`,
> `Table.BeginDelete`), as ACE holds a table whose `UPDATE` matched nothing; an `INSERT` opens its target for
> writing (`JetDatabase.BeginInsert`); a relationship's child table is opened for writing as a parent row's
> children are looked for (`Table.BeginChildSearch`). A read-only user's statement opens its target the same way
> and is refused once it has. Outside a statement the Core API is DAO's recordset: a read or enumeration takes the
> table's read byte for itself (`OpenResult`), is refused as `OpenRecordset` is, and is closed by the rollback of
> a transaction it began in; a write opens the table as an updatable recordset does (`TableUse.Write`). The channel's lock table
> (`JetUserRegistration`) carries every lock by region and page with its shared and exclusive holder counts, and
> takes a page's exclusive lock over the channel's own shared byte as ACE's upgrade; a table's design lock is
> always the single range, its first lock of the table, as ACE's is. The per-frame lock count
> `Transaction` keeps says which of the transaction's locks earlier statements took: a design change of a table
> the transaction wrote in an earlier statement — or, through the Core API with no statement, wrote at all — or
> one a result or an enumeration of the connection's own is still reading, is refused at once with 3211 (`ConnectionLocks.InUseByThisConnection`), as ACE refuses it on shared and exclusive
> opens alike — so every channel keeps these lists, registered or not, and only the OS locks are a registered
> user's. A table lock newly taken reads the table's definition page from the file, and the table
> the statement opens is the one that page then says it is (`JetDatabase.OpenTable`) — ACE's own discipline of
> lock, re-read, change. **Counters and allocation are locked read-modify-writes:** `PageChannel.LockForUpdate` — the
> lock-and-baseline step `WritePage` takes before a page's first write in a transaction, split out — is called
> before the read wherever a page's current contents decide the change: `RowInserter` locks the table's TDEF page
> before it reads the counters (an `INSERT` before anything else), and `PageAllocator.ReadGlobalMaps`, the
> allocator's one read of the global maps, locks their holder page first for every caller that may change them
> (a take from the run already reserved changes no map and locks nothing). Held to the end of the transaction, but
> for the global maps' pages in an explicit transaction: a statement that succeeds there, having changed the maps
> only by taking pages (bits cleared in place, `PageAllocator.TakenOnly`), drops those pages from the overlay as it
> returns and leaves them waiting to be written, locked (`PageChannel.PublishAheadOfCommit`; the waiting batch, §5):
> written and let go about 500 ms after it, as ACE writes page 1 and lets it go about 500 ms after an `INSERT`. The allocator records the pages so taken; a rollback,
> of the transaction or to a savepoint, leaves those its undone writes took for the session's next look at the
> maps and keeps the rest of the run
> (`PageAllocator.RollBackTo`). Maps the transaction freed a page in, grew or converted stay in the overlay to
> `COMMIT`. In the same batch go the TDEF pages the transaction has changed only in counters — the offsets
> `KeepThroughRollback` recorded: each is published as its committed image with the AutoNumbers drawn (the counters
> every rollback keeps) and nothing else, as ACE writes it, and let go — after a failed statement too, once its
> savepoint is rolled back, as ACE's failed `INSERT` writes its AutoNumber early (measured). The page stays in the
> overlay with the transaction's counting on it; its `PageRecord.PublishedEarly` keeps the image published, and the
> AutoNumbers' kept entries take it as their baseline (nothing left for a rollback to write). The transaction's next
> `LockForUpdate` of the page — an `INSERT`, a `DELETE`, a design lock (`LockTable`), a write — and its `COMMIT`
> (`PublishTransaction`, before the conflict check) lock it again, read it as the file has it, and rebuild the
> overlay image on top: each counter as its change since the image published added to the file's value, every
> other byte the transaction left as published taken from the file (`TdefCounters.Rebased`), the kept counters moved
> with it (`TdefCounters.Move`); a write made from the image before that is rebuilt the same way. So another user's AutoNumber and
> another user's row count stay, as ACE's `COMMIT` keeps them (measured). A savepoint rollback that drops the page
> from the overlay leaves the file's page, and writes a kept counter onto it as a change, not a value. A TDEF page
> changed in more than counters, a catalog table's, and one a rollback to an open savepoint would put an image of
> back, stay in the overlay to `COMMIT`. A **definition page a design change writes** is in the overlay with no
> region-2 lock at all until the commit (`PageChannel.LockAtCommit`, `LockLeftToCommit`): the table's own, which
> the design lock keeps every other user from, is locked as any written page is — as the statement ends on its own,
> at `COMMIT` inside a transaction — and a catalog table's, written for the counts of the rows the change added to
> or removed from it, is registered as a page published early is (`PageRecord.PublishedEarly`, the image it was counted on),
> tried once at the commit, and its counting rebuilt on the page as the file has it then; held by another user
> then, it is dropped from the batch and the counts are left as the file has them. Page 0, written by a statement
> that raises the format version, is left the same way to where the statement locks it (after the pages its
> table's version properties take), or to the commit. A statement's row and index counts on a table it opened — the rows an
> `INSERT` into a table with no AutoNumber added, the rows a `DELETE` removed, a table one emptied, the keys an
> `UPDATE` moved — are not written as each row goes: `PageChannel.CountAtStatementEnd` keeps them by table, in the
> order they went, and `PageChannel.WriteCounts` writes each table's in one write as a statement on its own commits,
> and inside a caller's transaction as that commits (a savepoint's release writes none), the tables a cascade reached
> before the statement's own and MSysObjects' definition page between them — where ACE locks those pages (measured).
> A rollback to a savepoint drops its frame's; one a statement's failure caused first counts what the statement had
> finished with (`JetDatabase.AcceptCounters`), and of a row a `DELETE` was refused at the index entries alone, onto
> the definition pages for the rollback to keep (`PageChannel.KeepCountsOfFailure`), as ACE's failed `DELETE` and
> `INSERT` keep them. A rollback locks and writes nothing of the global maps: the pages its undone writes took, a
> chain a statement gave back and a rewritten definition's old continuation pages wait for the session's next look
> at the maps (`PageAllocator.Look`: ACE's probe of the other users' bytes, page 1 locked and read under it, the
> pages set in the free map), which a statement on its own makes as it begins, as one that gave pages back ends and
> as it fails, a `COMMIT` for what waited before it, and the close — never refusing the statement: a look refused
> leaves the pages waiting. A page the map has just given the user, past the end of the file or inside it, is its
> own and is written with no lock; a
> page it only stepped over to reach one is never written — the batch's one-byte write at the end of its highest
> new page grows the file over it, as ACE's does — and a failed publication's cut-back is measured against the file. A chained long value is read under the shared byte on
> its first page, held for the statement — or, read for a row of a result or of an enumeration after the statement
> returned, while the reading stays on that row; an `UPDATE` or `DELETE` of one takes that byte and then the
> exclusive lock on top of it, for the statement. A query's table read locks are its own, not its transaction's:
> they pass to its result and go when the result's reader is closed, before `COMMIT`; the write byte of a table a
> transaction wrote while a result of the table was open stays with that result when the transaction ends; and a
> rollback closes the results handed back inside the transaction it rolls back — see
> [locking.md §6.1](../format/locking.md#61-table-locks-regions-4-5-and-6).
> What ships today is the deferred-write overlay, the write-conflict check on commit, process-local page locks,
> the user registration, the commit slots, ACE's page write locks, its long-value read and write locks, its table
> locks, its TDEF-first and page-1 discipline for counters and allocation, and page 1 and the AutoNumbers written
> and let go ahead of an explicit transaction's `COMMIT`.

This is the ground-up design for LibRed's transaction support and the concurrency
infrastructure it sits on. It replaced the ad-hoc page-level undo log that used to be in
`PageChannel`, and is written so the localized atomicity gaps the production audit
found (its P0s) are closed by *one* model rather than
patched site by site.

## 1. Goals and non-goals

**Goals**
- **Statement atomicity.** Every statement is all-or-nothing, even with no explicit
  user transaction. A late constraint/I/O failure never leaves a half-written row,
  index, usage map, LVAL chain, TDEF, or catalog entry.
- **Explicit transactions.** `BEGIN`/`COMMIT`/`ROLLBACK` (and the ADO
  `LibRedTransaction`) group many statements atomically, with **savepoints** (nesting).
- **Cascade correctness.** Cascade delete runs as a bounded worklist inside the
  transaction — no unbounded recursion, no double-mutate on diamond graphs. (Cascade
  update recurses per level; see the implementation note above.)
- **Concurrency infrastructure, built in from day one.** Every read/write flows through
  explicit lock-acquisition seams and per-connection transaction context, so the
  real lock manager is a *fill-in*, not a later rewrite.

**Non-goals (deferred, but not precluded)**
- **Byte-exact ACE lock interop.** The initial lock manager is **self-consistent**
  (LibRed↔LibRed): a correct page-locking protocol using our own offsets. Reproducing
  Jet's exact `LockFileEx` offset bands, the `.laccdb` per-user records, and the
  page-0 commit-byte polling — so a live `MSACCESS.EXE` can share the file — is a later
  swap of *values and detection*, not of *structure*.
- **Crash durability beyond Jet's.** We match Jet's model: detect-and-repair, not a
  write-ahead log. A WAL is actively incompatible with ACE co-residency (§5).
- **Record-level locking.** Page-level only. ACCDB per-page encryption already forces
  whole-page granularity — you cannot sub-page lock what you decrypt as a unit.
- **Multi-writer performance.** Writers serialize for now (priority order:
  correctness → speed → concurrency).

## 2. Why not a WAL / journal (the ACE-co-residency constraint)

The hard requirement is that Access and LibRed can hold the **same file open at the
same time**. That rules out any LibRed-private durability side-channel:

- Access writes pages under *its* protocol and never touches a LibRed journal, so our
  recovery would roll its committed work back — corruption, not safety.
- Jet itself has no WAL. Durability = the page-0 **commit-byte table** (`0xE00`–`0xFFF`,
  256×2 bytes: idle `00 01`, **mid-write `00 00`** (the white paper's meaning; ACE 16 writes it as a multi-page batch's leading slot write), corrupt `01 00`) plus the OS
  byte-range locks. A `00 00` with no matching `.ldb` lock after a crash ⇒ Jet marks the
  DB suspect and repairs.

So LibRed **matches Jet's on-file commit protocol** and provides atomicity/rollback
**in-process** (while the process lives) via the deferred-write overlay (originally an undo log). Cross-process consistency
comes from the lock protocol; crash consistency is Jet's (weak-by-design) detect-and-repair.
We may be *more disciplined* about flush ordering within that protocol, but we add no
structure to the file that Access doesn't understand.

## 3. Layered architecture

```
 L4  ADO surface          LibRedTransaction / LibRedCommand enforce against L2
 L3  Statement layer      QueryEngine: implicit per-statement txn; cascade worklist
 L2  Transaction manager  per-connection Transaction: begin/commit/rollback + savepoints
 L1  PageChannel          write choke point: lock seams + per-transaction write overlay
 L0  Lock manager         page locks, commit-byte map, .ldb — self-consistent now, Jet later
```

The invariant that makes L0 a later fill-in: **L1 already calls
`EnterShared(page)` / `EnterExclusive(page)` (and the matching `Exit…`) around every read/write and threads a
per-connection transaction context.** Today those calls resolve to the process-local `MonitorLockManager`; the
Jet coordinator is dropped in behind the same interface.

### L0 — Lock manager (`ILockManager`)

Owns cross-connection/cross-process coordination. The interface as it ships:

```
public interface ILockManager
{
    void EnterShared(int page);      // read lock; multiple readers
    void ExitShared(int page);
    void EnterExclusive(int page);   // write lock; single writer, excludes readers
    void ExitExclusive(int page);
}
```

The interface stays the **in-process** seam: `MonitorLockManager` behind it, and the test doubles. None of the
cross-process work went into it. Claiming and releasing a user index is `JetUserRegistration`, whose number
`PageChannel.UserNumber` exposes; the commit slot is part of publishing a batch (`BatchPublisher.PublishBatch`), and
watching the other users' slots is the channel's 5-second tick (`BatchPublisher`, `PageCache.Poll`); the
page write locks and the table locks are `JetUserRegistration.Lock` / `Unlock`, each held by an owner in the
connection's `LockLedger` — the page locks taken by `PageChannel.LockForUpdate` when a page first joins the transaction,
held by the frame that took them and let go at commit, rollback, that frame's rollback and the end of a write outside
a transaction, the table locks by `PageChannel.LockTable` and let go at the end of the transaction or the statement.
See the deferral note above.

- **`SelfConsistentLockManager` (initial):** page locks via `FileStream.Lock` on the
  main handle at *our own* deterministic offset band (`page → base + page*stride`);
  a simple in-file or side-file presence map. Correct LibRed↔LibRed, Windows-and-Unix
  where `FileStream.Lock` is supported; a `MonitorLockManager` (process-local
  `ReaderWriterLockSlim` per page) covers single-process / cross-platform.
- **`JetLockManager` (later):** the exact Jet 4/ACE offsets (`(region << 28) | (page << 9) | byte`, regions 1, 2
  and 4–6, on the `.laccdb` handle — [locking.md](../format/locking.md)), the page-0 commit-byte table
  registration/polling, the `.laccdb` 32+32-byte identity records. Windows-only. This is a values+detection swap; the L1
  call sites and L2 semantics do not change.

### L1 — PageChannel (write choke point)

> **Superseded — kept as the original sketch.** The before-image undo and held-to-commit exclusive locks below
> were replaced by the deferred-write overlay (see the implementation note at the top): writes buffer per
> transaction, and the exclusive page lock is held only while a committed page is written.

- `ReadPage(p)`: `using (locks.AcquireShared(p))` → decode/return (existing parsed-page
  cache unchanged).
- `WritePage(p, bytes)` under a transaction:
  1. `AcquireExclusive(p)`,
  2. snapshot the **before-image** into the active transaction's undo set (once per page
     per savepoint frame),
  3. `MarkCommitPending()` on first dirty page of the txn,
  4. write the page (write-through, as today),
  5. keep the exclusive lock until commit/rollback (strict two-phase, §4).
- The undo store moves **off** `PageChannel` (no more single global `_undo`) into the
  per-connection `Transaction` (§4). `PageChannel` becomes stateless w.r.t. transactions
  beyond holding the file/lock handles.

### L2 — Transaction manager

> **Superseded in part.** `Transaction` is per connection as designed, but it holds overlay state rather than
> before-images: a savepoint frame snapshots the overlay, rollback discards it, and there is no truncation to do.
> A savepoint frame does own the page locks first taken in it (`LockLedger`'s frame owners), as the sketch below
> has it: a rollback to the savepoint lets go of those whose page no older frame keeps an image of. The frame stack
> below is the original sketch.

`Transaction` is **per connection** (EF holds several connections on one shared
`PageChannel`; a single global undo log was the original bug). Contents:

- `SavepointStack` — each frame holds its own `Dictionary<int, byte[]>` of before-images
  and the set of exclusive locks first taken in that frame. `Begin` pushes; `Release`
  merges a frame down; `RollbackTo` restores that frame's before-images in reverse and
  releases its locks.
- **Commit:** flush (§5 ordering), `MarkCommitDone()`, release all locks, discard undo.
- **Rollback:** restore before-images newest→oldest, truncate to the transaction's
  original page count (pages allocated in the txn are discarded), `MarkCommitDone()`,
  release locks.
- **Writer serialization:** a transaction that takes its first exclusive lock is the
  writer; others block (or fail-fast per isolation policy) until it ends. Readers proceed
  under shared locks.

### L3 — Statement + cascade layer

- **Implicit transaction:** `QueryEngine.Route` runs each statement inside
  `txn ??= connection.BeginImplicit()`; on success it commits the implicit txn, on any
  throw it rolls back. If an explicit user transaction is open, statements are savepoints
  within it instead. This single change closes the statement-atomicity P0 for *all*
  writers (row insert, DDL, view create, LVAL) without per-site edits.
- **Cascade as a worklist:** delete collects affected child rows into a stack with
  a `visited` (in-progress) set; cycles terminate, diamonds mutate once. An update cascade
  rewrites each child through the same code as a directly updated row, which applies that
  child's own relationships in turn. All mutations are in the one transaction, so a
  mid-cascade failure rolls the whole thing back.

### L4 — ADO surface

- `LibRedConnection.BeginTransaction()` → creates the connection's explicit `Transaction`;
  `LibRedTransaction.Commit/Rollback` drive L2.
- `LibRedCommand` executes inside its connection's active transaction (explicit or the
  per-statement implicit one). The "stored but unenforced transaction" gap is closed:
  a command with a foreign/stale transaction is rejected.

## 4. Transaction semantics

- **Atomicity unit:** the statement (implicit) or the explicit `BEGIN…COMMIT` span.
- **Isolation:** read-committed, from the deferred-write overlay — see the implementation
  note at the top. (The original plan was strict two-phase page locking with exclusive
  locks held to commit; the overlay made that unnecessary.) MVCC/snapshot is a later
  concurrency-phase option and is not designed in here beyond "don't preclude".
- **Savepoints:** nesting via the frame stack; an inner statement inside an explicit txn
  is a frame, so its failure rolls back just that statement, not the user's transaction.
- **A read-only database** begins, commits and rolls back transactions like any other — ACE lets a read-only
  connection `BEGIN` and read inside it (verified) — and nothing can enter the overlay, because a write is refused
  before it reaches a page: each writer refuses where ACE does in the order of its checks, with ACE's message for
  its kind (`PageChannel.RefuseIfReadOnly`), and the page writer refuses anything that gets past that.
- **Nested transactions** (SQL `BEGIN`/`COMMIT`/`ROLLBACK`, and any caller that nests) map
  onto the one savepoint stack — there is a single physical transaction, never truly nested
  ones. A per-connection **transaction controller** holds a depth counter shared by *both*
  front doors (the ADO API and SQL statements), so they can't open parallel transactions:
  - **BEGIN** at depth 0 opens the real L2 transaction; at depth ≥ 1 it pushes a savepoint.
    Depth increments.
  - **COMMIT** at depth 1 commits the real transaction; at depth ≥ 2 it *releases* the
    innermost savepoint (merges its work into the enclosing level). Depth decrements.
  - **ROLLBACK** at depth 1 rolls the transaction back and closes it; at depth ≥ 2 it rolls
    back to the innermost savepoint (undoing just that level). Depth decrements.
  - This follows **Jet/DAO nested semantics** — commit/rollback act on the *innermost* level
    — which is our compatibility target, *not* SQL Server's "unqualified ROLLBACK unwinds
    all levels". A named `SAVE`/`ROLLBACK TRANSACTION <name>` addresses a specific frame.
  No new mechanism is needed: nesting is the Phase-1 savepoint stack, driven by the controller.
- **Durability:** commit writes dirty pages out (to the OS, as ACE does — §5) then clears
  the commit-byte; a crash before
  the clear leaves the Jet "suspect" signal (later, with `JetLockManager`) → repair path. (Measured:
  a user killed inside ACE's ~500 ms deferral after an autocommit `UPDATE` had written nothing — the
  update is lost and the file is not suspect. A kill between the two slot writes of a multi-page
  batch leaves the slot at `00 00`, and every later open — ACE's and LibRed's — is refused with
  *"Unrecognized database format"*, [locking.md §8.7](../format/locking.md#87-a-slot-below-00-01).)
  With the self-consistent manager, recovery is process-local (no cross-process crash
  interop claimed yet).

## 5. Flush / commit ordering (matching Jet, staying ACE-safe)

**What ACE does (measured: ACE 16 over OLE DB, its file calls traced).** ACE forces the OS
cache to disk on a timer alone — `FlushFileBuffers` at the first of the connection's 5-second
ticks that comes 2 seconds or more after its last batch, and never on a statement, on an
explicit `COMMIT`, or at close ([locking.md §8.2](../format/locking.md#82-the-waiting-batch)) — and it opens the file
without write-through. Its durability is the OS file cache, that flush and the commit-byte
protocol, nothing more. What its settings change is only *when* the write reaches the OS:

| Setting (registry default) | Effect |
| --- | --- |
| `ImplicitCommitSync` = **no** | A lone statement's writes are issued *after* the statement returns — its pages wait, locked, and are written when the wait is over or sooner by the connection's next statement on its own, its `COMMIT`, `ROLLBACK` or close. Set to yes, they are written inside the statement (measured) |
| `UserCommitSync` = **yes** | An explicit `BEGIN…COMMIT` writes its pages inside `COMMIT`, before it returns. Set to no, the `COMMIT` returns with its pages waiting as a lone statement's do (measured) |
| `FlushTransactionTimeout` = **500 ms** | How long a waiting batch waits (measured: set to 1500, 1511 ms); at 0 it is `SharedAsyncDelay` (50 ms; measured), on a shared connection |
| `PageTimeout` = **5000 ms** | The period of the connection's read of the commit slots (measured: set to 2000, every 2 s) |
| `LockRetry` = **20**, `LockDelay` = **100 ms** | How many times a refused lock is tried again, and the wait between two attempts (measured: 5 gives 6 attempts; 300 gives attempts 311 ms apart) |

Two orderings hold in every mode, and they are the ones that matter for concurrency:

- **Pages reach the OS before the lock is released.** A page's `.laccdb` lock is released
  only after that page's `WriteFile`, never before — and the batch's commit-slot write
  also precedes the release. Cross-connection visibility therefore
  rests on the write reaching the OS — which every handle on the machine reads through —
  not on it reaching the disk.
- **Every batch ends with a write of the connection's own slot** (`0xE00 + 2n` for user
  *n*). A batch of one existing page is the page then the slot (counter + 1); a batch of two or more is
  the slot (`00 00`), the pages, the slot (counter + 1) ([page-00 §2.2](../format/page-00-database.md)). An
  explicit transaction writes nothing at all until its commit — apart from an `INSERT`'s
  TDEF page (its AutoNumber only) and page 1 (the run it reserved), written about 500 ms after the `INSERT`
  ([locking.md §8.3](../format/locking.md#83-the-early-write-inside-an-explicit-transaction)), or in the `COMMIT`'s batch when that comes first.
- File growth is a 1-byte write at the last byte of the highest new page, then the new pages
  themselves; new pages — appended, or taken from the free pages inside the file — are written
  before a multi-page batch's leading slot write.
- A `COMMIT` writes every page its transaction changed, one changed back included.

**What LibRed does.** The same, deliberately: a commit publishes every page its transaction
changed to the OS under the publish lock, and neither a commit nor a close forces them to disk —
the channel's 5-second tick does, as ACE's (`BatchPublisher`). Each publication is one
batch with ACE's slot writes around it (`BatchPublisher.PublishBatch`, [locking.md §8.1](../format/locking.md#81-commit-slots-and-batches)):
the closing slot write goes to the OS at once, and with it everything the batch wrote. Never
leave a header pointing at pages the OS has not been given. No structure is written that
Access cannot parse — the commit-byte table and lock offsets are the only
concurrency-visible state, exactly as Jet uses them.

**The waiting batch** ([locking.md §8.2](../format/locking.md#82-the-waiting-batch); `JetEngineSettings` holds ACE's settings under ACE's names).
The overlay has a second stage. A transaction's pages are private to it in the overlay until it commits; a
statement's own transaction — an implicit commit, `CommitTransaction(flush: false)` — then commits them not to the
file but into the channel's **waiting batch** (`BatchPublisher.PublishLater`): the page images, the images of them the
file holds, and the page write locks, which stay held. The transaction is over — its table locks go, its allocator
and counter state are the session's — and only the writing is left. Until it is done:

- **the channel reads the batch before the cache** (`ReadPage`, `ReadCommittedPageOrNull`, the parse cache, the page
  count), so the connection reads what it wrote and a transaction it begins derives its pages from the images that
  wait; the file still holds the pages as they were, which is all another connection of the process, or another
  user, can read;
- **it is written** (`WriteWaiting`: one `PublishBatch`, then the locks) by the channel's one-shot timer when the
  wait is over (`FlushTransactionTimeout` from the last time a page joined it), by the connection's next statement on
  its own as it begins (`Statement`), by a read through the Core API with no statement open (a recordset opened), in
  the batch of its `COMMIT` (`PublishNow` writes what waits under the transaction's pages) and of anything else
  written at once — a design change, a `ROLLBACK`'s kept counters, the look — and at close;
- **what else waits with it**: the early write of a transaction (`PublishAheadOfCommit`), what a failed statement
  keeps (the second of `RollbackTransaction`'s two batches), and locks that only wait to be let go
  (`UnlockLater`: a statement's long-value locks, a result's row bytes, a foreign key's bytes).

Thread-safety rests on the publish gate. The batch is added to only by the connection's thread holding the gate
exclusively (a commit), and written only under that gate — by the connection's thread, by the timer's, or by the
thread of another connection of the process whose statement holds the gate while it waits for a lock
(`WaitRefused` → `PageCache.WriteDue`; the waiting statement reads the page from the file once it has its lock). A
reading statement that waits for a lock lets the shared gate go for each wait (`PageCache.Yield`). So a statement never runs while its own
connection's batch is being written: its start writes the batch itself, or waits for the thread that is. Outside
the gate the connection's thread only reads the batch, which no thread changes once another may read it — but for
its parses (a concurrent map) and its locks to let go (`_waitingGate`) — and the stream's position and the page
codec are shared with the writing thread under `_io`.

A write of the waiting batch that fails leaves it waiting, its page locks held. A thread with nobody to tell — the
timer's, or another connection's whose statement holds the gate while it waits for a lock — tries once
(`WriteWaitingUntold`): nothing leaves that thread, nothing of what the write failed with is kept, and no such
thread tries again (`PageBatch.Tried`). Whatever takes the batch next makes the write again on the caller's thread
and fails with what it meets then: the connection's next statement on its own (`WriteWaiting`), and its `COMMIT` or
`ROLLBACK`, whose own batch carries what waits (`PublishNow`) — ACE's 3046 text where the file refused the bytes
(`locking.md` §6). Another connection is told nothing: it finds the batch's pages locked. A page that joins what waits starts the wait,
and the timer's one attempt, again. A close makes its writes (`PageChannel.Closing`): a transaction left open is
rolled back — its rollback's batch carries what waits, and refused with it the close makes no batch of its own,
the allocator not having been put back — then what waits, then the database's own batch, which carries what still waits, or what
waits again when there is none — two attempts, as ACE's close makes (`locking.md` §6) — and what the file refuses
both times is lost with the connection, the batch that was to carry it not written, nothing reported
(`PageChannel.IsFileRefusal`: a refusal by a lock on the bytes, the file left as it was — never a failure of
another kind, nor a batch that could not be taken back). The close then lets go of everything — the open
transaction's locks, the timers, the file, the registration, the cache and lock manager — each whatever the
one before it met, once, whichever thread calls it first, and reports afterwards what its steps met.

A shared open that is no Jet user (off Windows) commits straight to the file: its commit is checked against the
other connections' only as it publishes (below), and a batch refused after its statement had returned would have
nobody to tell. An exclusive open has no other connection, and waits as ACE's does.

## 6. Phased implementation plan

Build correctness first with lock seams stubbed; drop the Jet lock manager in last.

1. **L2 core.** ✅ done, then superseded by the overlay (see the implementation note): the
   before-image undo and `SavepointStack` shipped first and were replaced — a transaction's
   writes now buffer in the overlay, savepoint frames live in `Transaction`, and rollback
   discards pages rather than restoring and truncating them.
2. **L3 statement atomicity.** ✅ done. Wrap every `QueryEngine` statement in an implicit txn;
   convert the audit's non-atomic writers (`RowInserter`, `SchemaEditor`, `JetCatalog`,
   usage-map/LVAL) to rely on it. Regression: inject a late failure mid-statement, assert
   no partial state.
3. **Cascade worklist.** ✅ done for DELETE. Replace recursive cascade delete with the
   stack+visited worklist inside the txn. Tests: cyclic FK, diamond FK, deep chain (former
   stack-overflow). An update cascade recurses per level.
4. **L1 lock seams + `MonitorLockManager`.** ✅ done. Introduce `ILockManager`, route
   read/write through it (cache-hit reads stay lock-free via copy-on-write `Store`), ship
   the process-local monitor implementation.
5. **L4 ADO enforcement.** ✅ done. Wire `LibRedTransaction`/`LibRedCommand` to L2; reject
   stale/foreign transactions; EF savepoint support (`SupportsSavepoints`).
6. **SQL transaction-control statements (with nesting).** ✅ done. Engine-native `BEGIN`/`COMMIT`/
   `ROLLBACK [TRANSACTION|WORK]`. Parse to AST → a new `QueryEngine.Route` branch that drives a
   per-connection **transaction controller** (the §4 depth counter) on the *same* L2 as the
   ADO front door — so a SQL `BEGIN` and an ADO `BeginTransaction` can't open parallel
   transactions, and the controller is the single source of `InTransaction`. Two must-haves:
   (a) transaction-control statements are **exempt from the Phase-2 implicit wrap** — they
   manage the transaction rather than run inside one; (b) nesting reuses the Phase-1 savepoint
   stack (BEGIN→savepoint at depth ≥ 1; COMMIT→release; ROLLBACK→rollback-to). This is the
   audit's deferred "ownership/liveness" item — the controller is where ADO and SQL reconcile.
   Relevant to executing generated migration scripts and raw `BEGIN…COMMIT` batches; the EF
   runtime path keeps using the ADO API. Tests: nested BEGIN/COMMIT/ROLLBACK depth behaviour,
   SQL-then-ADO consistency, control statements not self-wrapped.
7. **L0 `SelfConsistentLockManager`.** Real byte-range page locks (our offsets) + presence
   map; multi-*process* single-writer LibRed↔LibRed.
8. **(Concurrency phase) Jet-exact locking.** Jet-exact offsets, commit-byte polling,
   `.laccdb` records → live co-residency with `MSACCESS.EXE`. The lock bands and shapes, the
   `.laccdb` record, the poll interval (5 s) and the slot write order and values are measured
   ([locking.md](../format/locking.md)). Done: the registration, the commit slots, the page write locks and the
   table locks, page 1 and the TDEF page as an allocation / counter lock, page 1 and the TDEF page's
   AutoNumbers written and let go ahead of `COMMIT` (see the deferral note), the long-value read lock, an
   `UPDATE`'s and a `DELETE`'s lock on a chained value's old chain, and a query's table locks held by its result
   until it is closed, and the 5-second poll with a page cache for each connection. Left: the unknowns — the slot
   of an exclusive holder and of a second user during a multi-page batch.

Steps 1–3 close every transaction-related P0 in the audit (✅). Step 5 completes the
in-process transaction contract (✅), and step 6 adds the SQL front door onto it. Steps 7–8
are the cross-process concurrency ladder and land independently — the seams from step 4
don't move.

## 7. Open questions

- **Reader isolation while a writer commits:** ✅ every statement holds the shared cache's publication gate for
  its complete duration, so a reader sees either the complete pre-commit or complete post-commit page set, never
  a torn mixture while an overlay is being published. The gate is a **reader/writer** lock, not a mutex: a
  statement that cannot write (`SELECT`, a set operation, a system-variable select) takes it **shared**, so
  concurrent readers on one file still run together; everything else takes it **exclusive** for the whole
  statement, which is what makes a multi-page write atomic to readers. Anything not provably read-only takes the
  exclusive scope — the shared scope cannot be upgraded and says so rather than deadlocking. Parsing happens
  before the scope is taken (it touches no pages). See `ReaderWriterIsolationTests`.
- **Implicit-txn cost:** per-statement begin/commit must be cheap for read-only statements
  (no dirty pages ⇒ commit is just lock release). A read-only statement, and a commit with
  nothing in its overlay, publishes no batch and so never touches the commit slot; nor does a commit whose pages
  all hold what is committed (`PublishBatch` writes only a page it changes). A rollback's own writes — the counters
  it keeps, the global maps put right — are gathered in a transaction of their own and published as at most two
  batches, the AutoNumbers drawn first, as ACE's failed statements write them ([locking.md §8.5](../format/locking.md#85-a-failed-statement)).
- **Deadlock policy:** within a process there is a global writer lock (one writing statement at a time per
  file), so no two of its statements wait on each other. Against another user — another process's, or another
  connection of this one with a transaction open — two writers each holding a page the other wants do not
  deadlock forever: each waits out ACE's retries (about 2 s) and fails with 3218, as ACE itself does.
- **`.ldb`/`.laccdb` lifecycle** — measured ([locking.md §2](../format/locking.md#2-the-lock-file)): the lock file is named by
  the database's format (`.laccdb` for an ACE file, `.ldb` for a Jet one, whatever the database's extension),
  created by the first shared user, deleted by every user that closes — the delete going through only when no
  other handle is open on it — and left behind by a kill and reused. LibRed follows it on Windows (a shared open
  creates or reuses it, every close tries the delete, an exclusive open creates none). When the lock file cannot
  be opened the database is opened as ACE then opens it: read-only when access to it is denied, exclusively when
  another process holds it, and a read-only open is refused (3050).

## 8. Connections of one process

Each `PageChannel` — each `JetDatabase`, each ADO connection — that opens a file shared on Windows is a Jet user
of its own: its own `JetUserRegistration`, so its own handle on the lock file, user number, record and commit
slot. That is what ACE does: each OLE DB connection of a process opens the database and the lock file for itself
and takes the next user number, and two of them refuse each other's pages and tables exactly as two processes do
([locking.md §5.3, §8.4](../format/locking.md#53-each-connection-is-a-user)).

Windows arbitrates byte-range locks between handles, not between processes, so with a handle per channel the
operating system decides between two connections of one process as it decides between two processes, and no
process-local table of who holds what exists. The alternative — one user per process, as LibRed had, with a
process-local table giving each channel ownership of its locks and replaying ACE's retries and refusals between
them — would have been a second arbiter beside the operating system, to be kept agreeing with it, and would have
left other processes seeing one user where ACE shows two.

Each registered channel has a **page cache of its own** (`PageCache`), as each ACE connection has: it reads
another connection's commit as it reads another process's, from the file — a page when its lock is newly taken,
everything once its 5-second poll has seen the other's slot move ([locking.md §9](../format/locking.md#9-seeing-other-users-commits)). Channels
that are no Jet user (off Windows) share one cache for each file, and read each other's commits at once.

What the channels of a process still share:

- **The publish gate.** One writing statement at a time per file per process, held through a refused lock's
  retries. So a connection waiting on a page another connection of the process holds in an open transaction
  cannot be overtaken by that connection's `COMMIT` on another thread: the `COMMIT` waits for the statement to
  fail. ACE behaves the same (measured: the `COMMIT` returned when the waiting `UPDATE` had failed with 3218).
  No connection of the process commits while a statement holds the gate; what can be written under it is another
  connection's waiting batch, by the waiting statement's own thread between its attempts (`PageCache.WriteDue`);
  the lock the statement then takes has it read the page from the file, as written.

The commit-time comparison of each overlay page with the committed image it was derived from
(`PublishTransaction`) is unchanged. Between registered connections it no longer decides anything for a page that
was in the file — the page's lock was taken before its baseline was read — and it remains the only arbiter where
there is no Jet user: off Windows. (An exclusive open is alone on its
file: `FileShare.None` refuses a second channel.) There, connections stay optimistic among themselves, and the
transaction that commits second is refused with a write conflict.

A user number is taken per open, and the lock file has 255: with every one taken a further open is refused with
ACE's 3239, "Too many active users.", after ACE's wait of about 1.5 s (measured). `LibRed.Ado` does not pool connections,
so a closed connection gives its number back at once, as an ACE connection does with or without OLE DB pooling
(measured).
