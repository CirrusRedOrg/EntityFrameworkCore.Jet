using LibRed.Storage;

namespace LibRed.IO;

/// <summary>One lock a connection holds in the lock file (locking.md §6): its region, its page — a table's definition
/// page, a chained long value's first page, or a page of a parent's index the seek of a foreign key's referenced key went
/// down — and whether it is exclusive.</summary>
internal readonly record struct HeldLock(JetLockRegion Region, int Page, bool Exclusive);

/// <summary>The rules by which a channel's connection takes and lets go of its table locks, long-value locks and
/// referenced-key locks (locking.md §6), and which of its owners each belongs to: its open transaction
/// (<see cref="LockLedger.Transaction"/>), its running statement (<see cref="LockLedger.Statement"/>), or a result read
/// after its statement returned. One per <see cref="PageChannel"/> (<see cref="PageChannel.Locks"/>), as each channel is a
/// Jet user of its own. The holds themselves are the ledger's (<see cref="LockLedger"/>); only a registered user's are
/// operating-system locks, and every channel keeps the record of what its statement, its transaction and its results have
/// in use.</summary>
/// <remarks>What it asks its channel is the running statement (<see cref="PageChannel.Statement"/>), whether a transaction is
/// open (<see cref="PageChannel.InTransaction"/>) and how many of its locks its earlier statements took
/// (<see cref="PageChannel.StatementFrameTableLocks"/>); and it has the channel read from the file the page a lock is newly
/// taken on (<see cref="PageChannel.ReadUnderLock"/>).</remarks>
internal sealed class ConnectionLocks(PageChannel channel, LockLedger ledger, bool readOnly)
{
    // The transaction's locks — table locks and referenced keys — go when it ends (TransactionEnded), none at a savepoint
    // rollback: ACE keeps a table a failed statement, or one rolled back in a nested transaction, wrote in use until the
    // transaction ends, and the shared bytes a child row's check took on its parent's index pages with it (measured).
    // FrameMark.TableLockCount says how many of them were taken before a frame opened (InUseByThisConnection). The
    // statement's go when its outermost scope ends (StatementEnded), unless a result still to be read takes its table locks
    // over (HandBackStatementTables).

    // The results that hold table locks of their own — a statement's result while it is read, or one read or enumeration of
    // a table outside every statement (OpenResult) — until they let them go, or the channel closes. Under its own lock: a
    // result can be let go of from another thread.
    private readonly List<OpenResult> _heldTableLocks = [];

    /// <summary>How many locks the open transaction holds: what a savepoint notes, for
    /// <see cref="FrameMark.TableLockCount"/>.</summary>
    internal int TransactionLockCount => ledger.Count(ledger.Transaction);

    /// <summary>Takes the table locks ACE takes for <paramref name="use"/> of the table whose definition is on
    /// <paramref name="tdefPage"/> (locking.md §6.1): its shared byte in the table-read region to read it; to write it, that
    /// and the table-write region's shared byte, taken under a momentary exclusive lock in the deny-write region; for a design
    /// change, the table-read region exclusively. A lock the connection already holds is not taken twice. The locks come back
    /// as <c>result</c> when the caller is to own them — a read outside every statement, which holds them until it disposes
    /// them — and it is null otherwise.</summary>
    /// <returns>False when the connection keeps no record of the use, and took nothing: a read-only channel's write other
    /// than as a statement's target, or its design change, or a write or design change outside both a statement and a
    /// transaction. True otherwise.</returns>
    /// <remarks>
    /// <para>A table's write and design locks belong to the open transaction, held until it commits or rolls back — for a
    /// statement on its own, its implicit transaction, so ACE's DDL locks go inside the statement as measured, and in an
    /// explicit one until <c>COMMIT</c>, as ACE holds a table it has written or changed the design of (measured); outside
    /// one, to the statement. A statement's read locks belong to the statement inside a transaction too — a query's, and
    /// those of the tables a writing statement only reads — since ACE's go when the query's reader closes, before
    /// <c>COMMIT</c>, and an <c>INSERT … SELECT</c>'s source is another connection's to alter once the statement has
    /// returned (measured); a query's result can take them over (<see cref="PageChannel.HandBackResult"/>). A design change
    /// of a table this connection itself has in use is refused at once (<see cref="InUseByThisConnection"/>). Outside every
    /// statement — a table read through the Core API, or a query's rows read after it returned, in a transaction or not —
    /// the read lock is the caller's, for the read or the enumeration it makes: a read-only recordset opened for it, which a
    /// rollback of a transaction it was opened in closes (<see cref="RolledBack"/>); a write or design change outside both a
    /// statement and a transaction takes none. Every channel keeps the record of what its statement, its transaction and its
    /// results have in use — an exclusive one and one off Windows too, since ACE refuses a connection's own design change on
    /// an exclusive open as on a shared one (measured) — though a channel that is no Jet user is asked for the caller-owned
    /// read only by one that lasts, an enumeration, not by the read of one row (<see cref="Table.LockForRead"/>). A read-only
    /// channel takes its read locks, and those of the target of an <c>INSERT</c>, <c>UPDATE</c> or <c>DELETE</c>, which
    /// its caller then refuses (<see cref="Table.BeginUpdate"/>).</para>
    /// <para>Refused, each lock is retried one round and then refused with ACE's error for the lock and what opens the
    /// table (measured): the read byte with 3008 naming <paramref name="name"/> — ACE makes two rounds of it for a table a
    /// statement opens for reading, which it opens twice; LibRed opens every table once, by its owner's decision; the
    /// deny-write lock and the table-write byte after one round, an <c>UPDATE</c>'s with 3073 and a
    /// <c>DELETE</c>'s with 3086 — an <c>INSERT</c>'s with 3211 for the deny-write lock and 3008 for the table-write byte,
    /// a write through the Core API's (a recordset's) with 3009 and 3008, and a parent row's child table's with those two
    /// and an empty name; a design lock with 3211. Under a read byte newly taken the table's definition page is read from
    /// the file (<see cref="PageChannel.ReadUnderLock"/>), as ACE reads it under that byte at every statement
    /// (measured).</para>
    /// <para>For <see cref="TableUse.Reference"/> — a child row's lookup of its parent — the read byte alone is taken, for
    /// the lookup: held across it and let go by the caller as soon as it has looked (<see cref="UnlockReferencedTable"/>),
    /// as ACE takes the parent's read byte before the lookup and lets it go right after, for each row it checks (measured).
    /// Refused — another user changing the parent's design — it is retried one round and fails with 3008, the table's name
    /// empty in it, as ACE's does (measured). True when the caller has the byte to let go: false for a channel that is no
    /// Jet user.</para>
    /// </remarks>
    internal bool LockTable(int tdefPage, string name, TableUse use, out OpenResult? result)
    {
        result = null;
        if (use == TableUse.Reference)
        {
            // The one holder more of the table's read byte for the lookup: no lock call when the connection holds the byte
            // already — its statement's, its transaction's or a result's — as ACE makes none (measured).
            if (!ledger.HasUser) return false;
            Hold? lookup = ledger.Take(ledger.Momentary, JetLockRegion.TableRead, tdefPage, exclusive: false,
                JetLockPurpose.TableReference, out bool newlyTaken, table: "");
            try
            {
                if (newlyTaken) channel.ReadUnderLock(tdefPage);
            }
            catch
            {
                if (lookup is not null) ledger.Release(lookup);
                throw;
            }
            return true;
        }

        // A subquery's table is read as any other, and remembered for the order the statement's sources are closed in.
        if (use == TableUse.Subquery)
        {
            _openedForSubquery.Add(tdefPage);
            use = TableUse.Read;
        }
        // A read-only user opens the target of its INSERT, UPDATE or DELETE as a read-write user does, and the statement
        // fails once it has (measured); nothing else of a read-only channel writes.
        if (readOnly && use is not (TableUse.Read or TableUse.Insert or TableUse.Update or TableUse.Delete)) return false;
        // A table the open transaction holds the design lock of is its own: its later statements take no lock of it, to
        // read it or to write it, as ACE's take none (measured).
        if (use != TableUse.Design && ledger.Holds(ledger.Transaction, new(JetLockRegion.TableRead, tdefPage, true))) return true;
        // A table the open transaction has open already is not emptied: the statement deletes from it row by row.
        if (use == TableUse.Empty && ledger.Snapshot(ledger.Transaction).Any(held => held.Page == tdefPage && held.Region != JetLockRegion.WriteRead))
            return false;
        bool write = use is not (TableUse.Read or TableUse.Design or TableUse.Empty);
        bool whole = use is TableUse.Design or TableUse.Empty;   // the table-read region's whole range
        bool inStatement = channel.Statement is not null;
        bool statement = inStatement && (!channel.InTransaction || use == TableUse.Read);
        bool callers = !inStatement && use == TableUse.Read;
        if (!statement && !callers && !channel.InTransaction)
        {
            // Nothing owns a lock here, and none is taken; a design change of a table the connection has in use is refused
            // all the same, as ACE refuses it with no lock call (measured).
            if (use == TableUse.Design && InUseByThisConnection(tdefPage))
                throw new InvalidOperationException(JetUserRegistration.TableInUseMessage(name));
            return false;
        }
        LockOwner owner = statement ? ledger.Statement : callers ? new LockOwner() : ledger.Transaction;
        // Held already by the owner, or — for a statement — by its transaction, which outlasts it.
        bool Holds(JetLockRegion region, bool exclusive) =>
            ledger.Holds(owner, new(region, tdefPage, exclusive))
            || statement && ledger.Holds(ledger.Transaction, new(region, tdefPage, exclusive));

        var added = new List<Hold>(2);
        bool took = false;
        // A parent row's child table is refused with its name empty (measured).
        JetLockPurpose purpose = JetLockPurpose.ForTable(use);
        string named = use == TableUse.Children ? "" : name;
        if (write && use != TableUse.Children) _openedForChildren.Remove(tdefPage);
        try
        {
            if (callers || !Holds(JetLockRegion.TableRead, whole))
            {
                // A table the statement itself opened to read before changing its design is in use too: ACE's design lock is
                // always its first lock of the table, the single range, never an upgrade of a read byte (measured). One to
                // empty that the connection has in use is left as it is, for the statement to delete row by row; the read
                // byte the statement itself opened it with is let go first, as ACE lets its own go before it asks for
                // the range (measured), and taken again by the DELETE's own open should the range be refused.
                if (use == TableUse.Design
                    && (InUseByThisConnection(tdefPage) || ledger.Holds(ledger.Statement, new(JetLockRegion.TableRead, tdefPage, false))))
                    throw new InvalidOperationException(JetUserRegistration.TableInUseMessage(name));
                if (use == TableUse.Empty)
                {
                    if (InUseByThisConnection(tdefPage)) return false;
                    ledger.Release(ledger.Statement, new(JetLockRegion.TableRead, tdefPage, false));
                }
                // A table the statement has open for reading and now opens for writing is one open: its read byte is the
                // transaction's from here on, and goes with the write byte, before it, as ACE closes a table (measured).
                if (owner == ledger.Transaction && !whole
                    && ledger.Find(ledger.Statement, new(JetLockRegion.TableRead, tdefPage, false)) is { } open)
                    ledger.Move(open, owner);
                else if (ledger.Take(owner, JetLockRegion.TableRead, tdefPage, whole, purpose, out bool newly, named)
                    is { } read)
                {
                    added.Add(read);
                    took |= newly;
                }
                else if (use == TableUse.Empty) return false;   // refused: the table is deleted from row by row
            }
            if (write && !Holds(JetLockRegion.TableWrite, exclusive: false))
            {
                Hold? denyWrite = ledger.Take(ledger.Momentary, JetLockRegion.TableDenyWrite, tdefPage, exclusive: true, purpose,
                    out _, named);
                try
                {
                    if (ledger.Take(owner, JetLockRegion.TableWrite, tdefPage, exclusive: false, purpose, out bool newly, named)
                        is { } written)
                    {
                        added.Add(written);
                        took |= newly;
                    }
                    if (use == TableUse.Children) _openedForChildren.Add(tdefPage);
                }
                finally { if (denyWrite is not null) ledger.Release(denyWrite); }
            }

            // The table's definition page is read from the file under its lock, as ACE reads it for every statement,
            // whatever the commit slots say (measured, locking.md §9.2).
            if (took) channel.ReadUnderLock(tdefPage);
        }
        catch
        {
            for (int i = added.Count - 1; i >= 0; i--) ledger.Release(added[i]);
            throw;
        }

        if (callers) result = Keep(owner, started: true, channel.TransactionDepth, OpenResult.RecordsetClosedMessage);
        return true;
    }

    /// <summary>Lets go of the read byte <see cref="LockTable"/> took for a child row's lookup of its parent
    /// (<see cref="TableUse.Reference"/>).</summary>
    internal void UnlockReferencedTable(int tdefPage) =>
        ledger.Release(ledger.Momentary, new(JetLockRegion.TableRead, tdefPage, false));

    // The tables the open transaction opened for writing only to look for a parent row's children (TableUse.Children), none
    // of whose rows it has written since: they are open for writing and not written.
    private readonly HashSet<int> _openedForChildren = [];

    /// <summary>How many distinct tables the open transaction holds table-write locks on among its locks from position
    /// <paramref name="from"/> on — those a frame opened at that count has taken — to write their rows: not a child table
    /// opened only to look for a parent row's children, which ACE's statement does not count as written (measured).</summary>
    internal int TablesWrittenSince(int from) =>
        ledger.Snapshot(ledger.Transaction, from)
            .Where(l => l.Region == JetLockRegion.TableWrite && !_openedForChildren.Contains(l.Page))
            .Select(l => l.Page).Distinct().Count();

    /// <summary>How many distinct tables the running statement and the open transaction hold table locks on: the tables a
    /// statement on its own has open.</summary>
    internal int TablesOpen => ledger.Snapshot(ledger.Transaction).Concat(ledger.Snapshot(ledger.Statement))
        .Where(l => l.Region is JetLockRegion.TableRead or JetLockRegion.TableWrite).Select(l => l.Page).Distinct().Count();

    /// <summary>The table locks the running statement has taken go to a result its caller reads after it returns
    /// (<see cref="PageChannel.HandBackResult"/>), which holds them until it is disposed; null with no table lock the
    /// statement owns (a transaction's are the transaction's).</summary>
    /// <remarks>The result holds them from its hand-back until the reading of its rows is disposed, as ACE's reader holds its
    /// table from <c>ExecuteReader</c> to its close, through the connection's later statements (measured). A result has no
    /// close of its own: one whose reading has not begun by the time the connection's next statement begins lets them go then
    /// (<see cref="StatementBegins"/>). A rollback of a transaction it was opened in closes it (<see cref="RolledBack"/>),
    /// and the channel's close lets go of all of them (<see cref="ChannelClosing"/>).</remarks>
    internal OpenResult? HandBackStatementTables()
    {
        if (!ledger.Any(ledger.Statement, IsTable)) return null;
        var tables = new LockOwner();
        ledger.MoveAll(ledger.Statement, tables, IsTable);
        // Opened inside the frames the transaction had as the statement began (RolledBack).
        return Keep(tables, started: false, channel.Statement!.TransactionDepthAtBegin, OpenResult.ClosedByRollbackMessage);
    }

    /// <summary>As a statement begins: lets go of the locks of every result whose reading never began
    /// (<see cref="HandBackStatementTables"/>).</summary>
    internal void StatementBegins()
    {
        OpenResult[] unread;
        lock (_heldTableLocks)
        {
            if (_heldTableLocks.Count == 0) return;
            unread = [.. _heldTableLocks.Where(h => !h.ReadingBegun)];
        }
        foreach (OpenResult held in unread) Release(held);
    }

    private OpenResult Keep(LockOwner holds, bool started, int openedAtDepth, string closedMessage)
    {
        var held = new OpenResult(this, holds, started, openedAtDepth, closedMessage, followsRows: ledger.HasUser);
        lock (_heldTableLocks)
        {
            _heldTableLocks.Add(held);
            held.Held = true;
        }
        if (started) ReadingBegun();
        return held;
    }

    /// <summary>Lets go of <paramref name="held"/>'s locks, once: its table locks — the read byte and then the write byte a
    /// transaction left it (<see cref="TransactionEnded"/>), as ACE's reader lets them go at its close — and the long-value
    /// locks of the row it is on (<see cref="KeepForRow"/>).</summary>
    internal void Release(OpenResult held)
    {
        Hold[] row;
        lock (_heldTableLocks)
        {
            if (!_heldTableLocks.Remove(held)) return;
            held.Held = false;
            row = held.TakeRowLocks(ledger);
        }
        ledger.ReleaseAll(held.Holds, newestFirst: true);
        UnlockLater(row);
    }

    /// <summary>The shared byte this connection has just taken on <paramref name="page"/>, the first page of a chained long
    /// value read for a row of <paramref name="result"/>, is the result's while its reading stays on that row: let go as the
    /// reading moves to its next row (<see cref="NextRow"/>) or the result lets go of everything (<see cref="Release"/>), as
    /// ACE's reader and its recordsets hold it while they stay on the row (measured, locking.md §6.1). False when the result
    /// holds its locks no longer, and the byte is the caller's to let go.</summary>
    internal bool KeepForRow(OpenResult result, int page)
    {
        lock (_heldTableLocks)
        {
            if (!result.Held
                || ledger.Find(ledger.Momentary, new(JetLockRegion.WriteRead, page, false)) is not { } hold)
                return false;
            ledger.Move(hold, result.RowHolds);
            result.RowLockKept();
            return true;
        }
    }

    /// <summary>The reading of <paramref name="result"/> moves to its next row: lets go of the long-value locks of the row it
    /// was on (<see cref="KeepForRow"/>).</summary>
    /// <exception cref="InvalidOperationException">A rollback closed the result (<see cref="RolledBack"/>).</exception>
    internal void NextRow(OpenResult result)
    {
        Hold[] row;
        lock (_heldTableLocks)
        {
            if (result.Closed) throw new InvalidOperationException(result.ClosedMessage);
            row = result.TakeRowLocks(ledger, moved: true);
        }
        UnlockLater(row);
    }

    // Holds taken out of their owner go with the connection's waiting batch, the newest first: a row's long-value bytes, as
    // ACE's reader lets them go about 0.5 s after it moves to its next row or is closed (measured, locking.md §6.5), and a
    // statement's and a transaction's page bytes.
    private void UnlockLater(Hold[] holds)
    {
        for (int i = holds.Length - 1; i >= 0; i--) channel.UnlockLater(holds[i]);
    }

    /// <summary>As the channel's statement ends — its outermost scope: lets go of the locks the statement owns, the newest
    /// first. Its table locks go now, as ACE's go as the statement returns; its long-value locks — the shared byte it read a
    /// chain under, a writer's lock on the old chain's first page — with the connection's waiting batch, as ACE lets them go
    /// about 500 ms after the statement or at what writes that batch sooner, inside a transaction too (measured, locking.md
    /// §8.2; <see cref="PageChannel.UnlockLater"/>) — not with <paramref name="later"/> false: a design change on its own,
    /// which ACE writes inside the statement, the long-value byte it took let go right after its batch (measured).</summary>
    internal void StatementEnded(bool later)
    {
        LetGoNow(later);
        ledger.ReleaseAll(ledger.Statement, newestFirst: true);   // its tables
        _openedForSubquery.Clear();
    }

    /// <summary>Lets go of what the running statement has let go and then of the long-value bytes it still holds, each
    /// in the order it came: with the connection's waiting batch (<paramref name="later"/>), or now — a statement on
    /// its own written inside the statement lets them go so ahead of the pages it wrote, as ACE's design change lets
    /// page 1 and then its long-value byte go before the pages of its batch (measured, locking.md §8.9).</summary>
    internal void LetGoNow(bool later)
    {
        Hold[] waiting = [.. ledger.Detach(ledger.LetGoEarly), .. ledger.Detach(ledger.Statement, hold => !IsTable(hold))];
        if (!later) ledger.Release(waiting);
        else foreach (Hold hold in waiting) channel.UnlockLater(hold);
    }

    // A table's lock, rather than a page's byte — a long value's, a referenced key's.
    private static bool IsTable(Hold hold) => hold.Lock.Region != JetLockRegion.WriteRead;

    /// <summary>As the open transaction ends, committed or rolled back: lets go of its table and referenced-key locks, as
    /// ACE's go at <c>COMMIT</c> (locking.md §8.2) — but for the write byte of a table a result of the connection still holds
    /// the read byte of, which stays with that result and goes after its read byte as the result lets go: ACE keeps a table a
    /// transaction wrote open for writing until the reader of it is closed, after a <c>COMMIT</c> and after the
    /// <c>ROLLBACK</c> of a transaction begun with the reader open alike (measured).</summary>
    /// <param name="keysTo">The owner the referenced keys' bytes are handed to rather than let go now: the one whose locks
    /// go with the connection's waiting batch, for a statement on its own whose batch waits to be written, as ACE lets
    /// them go (measured, locking.md §5).</param>
    internal void TransactionEnded(LockOwner? keysTo = null)
    {
        lock (_heldTableLocks)
        {
            foreach (HeldLock written in ledger.Snapshot(ledger.Transaction))
            {
                if (written.Region != JetLockRegion.TableWrite) continue;
                foreach (OpenResult result in _heldTableLocks)
                {
                    if (ledger.Find(result.Holds, new(JetLockRegion.TableRead, written.Page, false)) is not { } read
                        || ledger.Holds(result.Holds, written))
                        continue;
                    // Joined, and let go after the read byte (Release goes newest first).
                    ledger.Take(result.Holds, JetLockRegion.TableWrite, written.Page, exclusive: false, JetLockPurpose.Table,
                        out _, before: read);
                }
            }
            // A result handed back inside the transaction that outlives it is inside no transaction any more.
            foreach (OpenResult result in _heldTableLocks)
                if (result.OpenedAtDepth > 0) result.OpenedAtDepth = 0;
        }
        // The referenced keys' bytes first, the newest first, then the tables, the newest first, each closed read byte
        // first and then write byte: ACE's COMMIT lets go of its shared page bytes after the pages it wrote and before any
        // table lock, and closes a table so (measured, locking.md §8.9).
        KeysLetGo(keysTo);
        CloseTables(from: 0);
        _openedForChildren.Clear();
    }

    /// <summary>Lets go of the open transaction's referenced keys' bytes, the newest first, or hands them to
    /// <paramref name="to"/> to wait with its batch (<see cref="TransactionEnded"/>): ahead of its tables, and for a
    /// statement that failed ahead of the definition page whose counts it keeps (measured, locking.md §8.5).</summary>
    internal void KeysLetGo(LockOwner? to)
    {
        if (to is not null) ledger.MoveAll(ledger.Transaction, to, hold => !IsTable(hold));
        else ledger.ReleaseAll(ledger.Transaction, newestFirst: true, hold => !IsTable(hold));
    }

    /// <summary>How many table and referenced-key locks the open transaction holds (<see cref="CloseTables"/>).</summary>
    internal int TransactionLocks => ledger.Count(ledger.Transaction);

    /// <summary>Closes the tables the open transaction has opened since it held <paramref name="from"/> locks
    /// (<see cref="TransactionLocks"/>), but for <paramref name="but"/>: the newest first, each its read byte and then its write
    /// byte, as ACE closes a table (measured, locking.md §8.9). The referenced keys' bytes among them stay.</summary>
    /// <remarks>A statement on its own closes so the child tables it looked in, and what it read its rows from, before
    /// it locks its own table's definition page to count — an <c>UPDATE</c> those of each row as the row ends — where a
    /// transaction keeps them open to its end (measured, locking.md §6.4).</remarks>
    internal void CloseTables(int from, int but = -1)
    {
        int index = 0;
        Hold[] opened = ledger.Detach(ledger.Transaction, hold => index++ >= from && IsTable(hold) && hold.Lock.Page != but);
        foreach (int table in opened.Select(hold => hold.Lock.Page).Reverse().Distinct().ToArray())
            ledger.Release([.. opened.Where(hold => hold.Lock.Page == table).Reverse()
                .OrderBy(hold => hold.Lock.Region == JetLockRegion.TableRead ? 0 : 1)]);
    }

    // The tables the running statement opened for a subquery (TableUse.Subquery).
    private readonly HashSet<int> _openedForSubquery = [];

    /// <summary>Closes the tables the running statement read its rows from, in the order it opened them, and then those
    /// its subqueries read, as ACE's <c>INSERT … SELECT</c> closes its sources before it counts the rows it added
    /// (measured, locking.md §8.9).</summary>
    internal void CloseSources()
    {
        ledger.ReleaseAll(ledger.Statement, newestFirst: false, hold => IsTable(hold) && !_openedForSubquery.Contains(hold.Lock.Page));
        ledger.ReleaseAll(ledger.Statement, newestFirst: false, IsTable);
    }

    /// <summary>The transaction's frame at <paramref name="depth"/> — 1 the transaction itself — has been rolled back, with
    /// every frame inside it: each result handed back inside it is closed, its locks let go, and its reading fails from then
    /// on (<see cref="NextRow"/>), as ACE's <c>ROLLBACK</c> closes the readers opened inside the transaction it rolls back —
    /// their table bytes go at the rollback and their next <c>Read</c> fails — and leaves one opened before it began, or in
    /// an enclosing transaction, open (measured).</summary>
    internal void RolledBack(int depth)
    {
        OpenResult[] inside;
        lock (_heldTableLocks)
        {
            if (_heldTableLocks.Count == 0) return;
            inside = [.. _heldTableLocks.Where(r => r.OpenedAtDepth >= depth)];
            foreach (OpenResult result in inside) result.Close();
        }
        foreach (OpenResult result in inside) Release(result);
    }

    /// <summary>The transaction's frame at <paramref name="depth"/> has been released into the one around it: a result
    /// handed back inside it is from now on one opened in that one.</summary>
    internal void FrameReleased(int depth)
    {
        lock (_heldTableLocks)
            foreach (OpenResult result in _heldTableLocks)
                if (result.OpenedAtDepth >= depth) result.OpenedAtDepth = depth - 1;
    }

    /// <summary>As the channel closes: lets go of every lock its transaction, its statement and its results hold.</summary>
    internal void ChannelClosing()
    {
        ledger.ReleaseAll(ledger.Transaction, newestFirst: true);
        ledger.ReleaseAll(ledger.Statement, newestFirst: true);
        OpenResult[] held;
        lock (_heldTableLocks) held = [.. _heldTableLocks];
        foreach (OpenResult owner in held) Release(owner);
    }

    /// <summary>Whether this connection itself has the table whose definition is on <paramref name="tdefPage"/> in use, which
    /// refuses its own design change of the table at once, with 3211 and no retries, as ACE refuses it (measured, locking.md
    /// §6.1): a result of its own still open on the table, or one read or enumeration of it; or its open transaction, having
    /// written the table in an earlier statement — one that matched no row, failed or was rolled back in a nested
    /// transaction included. Not a table the transaction only read, nor one it created or changed the design of (it then
    /// holds the design lock, and is not asked here).</summary>
    private bool InUseByThisConnection(int tdefPage)
    {
        // The innermost frame is the statement's own (a lone statement's transaction, or its savepoint in an explicit one):
        // what the transaction held when it opened, earlier statements took. A design change made through the Core API
        // inside its caller's transaction has no frame of its own, and everything the transaction holds is from before it —
        // as DAO's design change after its workspace's transaction wrote the table is refused (measured).
        HeldLock[] transaction = ledger.Snapshot(ledger.Transaction);
        int earlier = channel.Statement is { } statement && channel.TransactionDepth > statement.TransactionDepthAtBegin
            ? channel.StatementFrameTableLocks : transaction.Length;
        for (int i = 0; i < earlier && i < transaction.Length; i++)
            if (transaction[i] == new HeldLock(JetLockRegion.TableWrite, tdefPage, false)) return true;
        return ResultReading(tdefPage, begun: false) is not null;
    }

    /// <summary>A result of this connection that holds the read lock of the table whose definition is on
    /// <paramref name="tdefPage"/> — a statement's handed-back result, or one read or enumeration of the table outside every
    /// statement — or null when none does. With <paramref name="begun"/>, only one whose reading has begun: such a result
    /// covers the reads made under it, which take nothing of their own while it holds the lock (<see cref="OpenResult.Held"/>,
    /// <see cref="Table.LockForRead"/>).</summary>
    internal OpenResult? ResultReading(int tdefPage, bool begun)
    {
        lock (_heldTableLocks)
        {
            foreach (OpenResult held in _heldTableLocks)
                if ((!begun || held.ReadingBegun) && ledger.Holds(held.Holds, new(JetLockRegion.TableRead, tdefPage, false)))
                    return held;
            return null;
        }
    }

    // Counts the readings begun of this connection's results (ReadingsBegun).
    private int _readingsBegun;

    /// <summary>Moves each time a result of this connection becomes one whose reading has begun
    /// (<see cref="ResultReading"/>): handed out so, or as a reading of it begins.</summary>
    internal int ReadingsBegun => Volatile.Read(ref _readingsBegun);

    /// <summary>A reading of a result of this connection has begun (<see cref="ReadingsBegun"/>).</summary>
    internal void ReadingBegun() => Interlocked.Increment(ref _readingsBegun);

    /// <summary>Runs <paramref name="read"/>, the read of a chained long value whose first page is
    /// <paramref name="firstPage"/>, under this user's shared byte on that page, as ACE reads one (locking.md §6.5): a writer
    /// holding the page refuses it, retried one round as ACE retries it. Only the first page of a chain is locked
    /// (measured). A value on a single page is read so only when the page as cached does not have it
    /// (<paramref name="again"/>): the page is read from the file as the byte is taken (measured, locking.md §9.3).</summary>
    /// <param name="firstPage">The chain's first page, or the single page.</param>
    /// <param name="cover">The result whose row the value is read for, outside every statement; null with none.</param>
    /// <param name="read">The read.</param>
    /// <param name="again">The value is on a single page whose cached image does not have it: refused the byte for a row of
    /// a statement's result, the page is read without it (<see cref="JetLockPurpose.LongValueAgain"/>).</param>
    /// <exception cref="InvalidOperationException">The byte was refused: ACE's 3624 — after one round of retries for a value
    /// a statement reads, and for one read through the Core API; for a row of a statement's result read after the statement
    /// returned, after three rounds for its first row and two for a later one (measured, locking.md §6.5).</exception>
    /// <remarks>Held for the statement inside an explicit transaction too, since ACE lets it go after the statement there as
    /// outside one. A read outside every scope holds it while its <paramref name="cover"/> stays on the row
    /// (<see cref="KeepForRow"/>), and with nothing covering it for the read alone. Only a registered user, read-only
    /// included.</remarks>
    internal T ReadLongValue<T>(int firstPage, OpenResult? cover, Func<T> read, bool again = false)
    {
        JetLockPurpose purpose = _readingForKey ? JetLockPurpose.LongValueKey
            : channel.Statement is not null || cover is not { OfStatement: true } ? JetLockPurpose.LongValueRead
            : again ? JetLockPurpose.LongValueAgain
            : cover.OnFirstRow ? JetLockPurpose.LongValueFirstRow : JetLockPurpose.LongValueLaterRow;
        LockPage(firstPage, purpose, out bool alone);
        if (!alone || cover is not null && KeepForRow(cover, firstPage)) return read();
        try { return read(); }
        finally { UnlockPage(firstPage, exclusive: false); }
    }

    // Whether the long values read now are read to key an index entry (ReadingForKey).
    private bool _readingForKey;

    /// <summary>Runs <paramref name="read"/>, a read of the long values of a row that a write makes only to key an index
    /// entry holding them: each chained one is read on a key's terms (<see cref="JetLockPurpose.LongValueKey"/>).</summary>
    internal T ReadingForKey<T>(Func<T> read)
    {
        _readingForKey = true;
        try { return read(); }
        finally { _readingForKey = false; }
    }

    /// <summary>Lets go of a page lock <see cref="LockPage"/> left to its caller: the shared byte, or a writer's exclusive
    /// lock and then the shared byte under it. A writer's goes with the connection's waiting batch
    /// (<see cref="PageChannel.UnlockLater"/>), as the lock a recordset's Memo assignment took goes with the deferred write
    /// after its <c>Update</c> (measured, locking.md §10.2).</summary>
    internal void UnlockPage(int page, bool exclusive)
    {
        if (!exclusive)
        {
            ledger.Release(ledger.Momentary, new(JetLockRegion.WriteRead, page, false));
            return;
        }
        // A statement's writer lets the lock go among those the statement has let go: the exclusive lock and then the
        // byte under it take their place there now, as ACE lets a chain go once it is given back, after page 1
        // (measured, locking.md §8.9).
        // Every holder the owner has of each goes: the value was read under the byte besides, as it was given back.
        LockOwner owner = channel.Statement is null ? ledger.Momentary : ledger.Statement;
        foreach (bool exclusively in (ReadOnlySpan<bool>)[true, false])
            foreach (Hold hold in ledger.Detach(owner, held => held.Lock == new HeldLock(JetLockRegion.WriteRead, page, exclusively)))
                if (owner == ledger.Momentary) channel.UnlockLater(hold);
                else ledger.Move(hold, ledger.LetGoEarly);
    }

    /// <summary>Takes this user's lock on <paramref name="page"/> in the page write/read region for something other than
    /// writing it (locking.md §6.5): on the first page of a chained long value, the shared byte to read it, and for an
    /// <c>UPDATE</c> that replaces it or a <c>DELETE</c> that removes it the shared byte and then the exclusive lock on top
    /// of it — ACE's upgrade (measured); on a page of the parent's index a child row's seek of the key it references goes
    /// down, the shared byte for the check (measured). A refusal ends as <see cref="JetLockPurpose"/> says for the purpose; a
    /// removal refused either lock returns false — the caller deletes the row and leaves the chain allocated, as ACE does
    /// (measured). A writer refused its upgrade keeps the shared byte, as ACE's does.</summary>
    /// <param name="page">The chain's first page, or a page of the parent's index on the way to the referenced key.</param>
    /// <param name="purpose">What the page is locked for.</param>
    /// <param name="alone">True when the lock belongs to no statement or transaction — a long-value read or write outside
    /// every statement — and the caller lets it go (<see cref="UnlockPage"/>).</param>
    /// <returns>False for a removal refused; true otherwise, a page no lock is taken on included.</returns>
    /// <remarks>A long-value lock is the statement's, inside an explicit transaction too (measured); outside every statement
    /// it is left to the caller. A referenced key's byte is the transaction's, held as the pages it writes are, taken once per
    /// page in it, and kept through the rollback of a nested transaction or a failed statement (measured). The page is read
    /// from the file under a lock newly taken (<see cref="PageChannel.LockThenRead"/>).</remarks>
    internal bool LockPage(int page, JetLockPurpose purpose, out bool alone)
    {
        alone = false;
        bool exclusive = purpose == JetLockPurpose.LongValueReplace || purpose == JetLockPurpose.LongValueRemove;
        // A referenced key's byte, and that of an index node a write goes down through, are the transaction's: held as the
        // pages it writes are, taken once per page in it.
        bool referenced = purpose == JetLockPurpose.ReferencedKey || purpose == JetLockPurpose.IndexNode;
        if (!ledger.HasUser || page <= 0 || page >= channel.PageCount || exclusive && readOnly) return true;
        bool statement = channel.Statement is not null;
        if (purpose == JetLockPurpose.ReferencedKey && channel.InTransaction) channel.ReferencedKeyLocked();
        if (referenced ? !channel.InTransaction || ledger.Holds(ledger.Transaction, new(JetLockRegion.WriteRead, page, false))
            : !statement && exclusive && !channel.InTransaction)
            return true;   // a write or a referenced key outside every transaction, or a key's page held already

        LockOwner owner = referenced ? ledger.Transaction : statement ? ledger.Statement : ledger.Momentary;
        if (!exclusive)
        {
            if (channel.LockThenRead(owner, page, exclusive: false, purpose) is null) return false;
        }
        else
        {
            Hold? shared = channel.LockThenRead(owner, page, exclusive: false,
                purpose == JetLockPurpose.LongValueReplace ? JetLockPurpose.LongValueRead : JetLockPurpose.LongValueRemoveRead);
            if (shared is null) return false;
            Hold? upgrade = null;
            try { upgrade = channel.LockThenRead(owner, page, exclusive: true, purpose); }
            finally
            {
                // A statement's writer refused its upgrade keeps the byte with the statement; one outside every statement has
                // nothing to keep it for.
                if (upgrade is null && !statement) ledger.Release(shared);
            }
            if (upgrade is null) return false;
        }

        alone = !referenced && !statement;
        return true;
    }
}

/// <summary>What a statement does with a table, which decides the table locks it takes
/// (<see cref="PageChannel.LockTable"/>).</summary>
internal enum TableUse
{
    /// <summary>Reads its rows.</summary>
    Read,
    /// <summary>Looks up in it the key a child row of another table references (<see cref="PageChannel.CheckReference"/>):
    /// its read byte for the lookup alone.</summary>
    Reference,
    /// <summary>Writes its rows as an updatable recordset opened on it does: a write through the Core API
    /// (<see cref="Table"/>'s own writes) (measured: DAO's table-type recordset).</summary>
    Write,
    /// <summary>Looks in it for the rows that reference a row of a relationship's parent a statement deletes or re-keys
    /// (<see cref="Table.BeginChildSearch"/>), and writes those a cascade reaches: opened for writing as ACE opens each child
    /// table to look (measured).</summary>
    Children,
    /// <summary>Writes its rows as an <c>INSERT</c>'s target (<see cref="JetDatabase.BeginInsert"/>), and as
    /// <c>CREATE TABLE</c> writes the catalog's complex-column table: opened once, for writing (measured).</summary>
    Insert,
    /// <summary>Writes its rows as an <c>UPDATE</c>'s target (<see cref="Table.BeginUpdate"/>).</summary>
    Update,
    /// <summary>Writes its rows as a <c>DELETE</c>'s target (<see cref="Table.BeginDelete"/>).</summary>
    Delete,
    /// <summary>Changes its design, creates it or drops it.</summary>
    Design,
    /// <summary>Reads its rows for a subquery of the statement (<see cref="JetDatabase.OpenSubquerySource"/>): locked
    /// as a table read is, and closed after the tables the statement read its rows from
    /// (<see cref="ConnectionLocks.CloseSources"/>).</summary>
    Subquery,
    /// <summary>Empties it, as a <c>DELETE</c> with no <c>WHERE</c> does (<see cref="Table.BeginEmptying"/>): the whole
    /// table-read range, as a design change takes it, and no write lock — refused, nothing is raised and nothing taken,
    /// and the statement deletes row by row (measured).</summary>
    Empty,
}

/// <summary>A result whose rows are read after it is handed back: a statement's result, from its hand-back
/// (<see cref="JetDatabase.HandBackResult"/>) until its caller's reading of it ends, or one read or enumeration of a table
/// outside every statement (<see cref="ConnectionLocks.LockTable"/>). Its caller reports as the reading begins
/// (<see cref="BeginReading"/>) and as it ends (<see cref="Dispose"/>); so does the channel's close.</summary>
/// <remarks>What the connection keeps for it is the table locks its statement or read took, the write byte a transaction
/// that ended meanwhile left it, and the long-value locks of the row its reading is on: its holds and its row's in the
/// connection's ledger. In ACE's terms (measured, locking.md §6.1) a statement's result is an OLE DB reader, and a read or
/// enumeration of a table outside every statement a read-only recordset opened for it.</remarks>
internal sealed class OpenResult : IDisposable
{
    /// <summary>What a reading of a statement's result closed by a rollback fails with: ACE's OLE DB reader, opened inside a
    /// transaction since rolled back, fails its next <c>Read</c> with <c>E_UNEXPECTED</c> and this text (measured).</summary>
    internal const string ClosedByRollbackMessage = "Catastrophic failure";

    /// <summary>What an enumeration of a table begun outside every statement, inside a transaction since rolled back, fails
    /// its next row with: ACE's error 3420 (measured).</summary>
    internal const string RecordsetClosedMessage = "Object invalid or no longer set.";

    private readonly ConnectionLocks _owner;

    internal OpenResult(ConnectionLocks owner, LockOwner holds, bool started, int openedAtDepth, string closedMessage,
        bool followsRows)
    {
        _owner = owner;
        Holds = holds;
        _started = started;
        OfStatement = !started;
        OpenedAtDepth = openedAtDepth;
        ClosedMessage = closedMessage;
        FollowsRows = followsRows;
        _attention = followsRows && OfStatement;   // its first two moves are counted (OnFirstRow)
    }

    /// <summary>What its reading fails with once a rollback has closed it (<see cref="Closed"/>).</summary>
    internal string ClosedMessage { get; }

    /// <summary>Whether it is a statement's result, handed back, rather than a read of a table made outside every
    /// statement.</summary>
    internal bool OfStatement { get; }

    /// <summary>Whether its reading is followed from row to row (<see cref="NextRow"/>): a registered user's, which holds a
    /// row's long-value locks while the reading stays on the row and whose readers a rollback closes, as ACE's (measured,
    /// locking.md §6.5).</summary>
    internal bool FollowsRows { get; }

    /// <summary>Whether the reading of a statement's result has not moved past its first row.</summary>
    internal bool OnFirstRow => _moves < 2;

    private volatile bool _started;
    private volatile bool _held;
    // Whether the reading's move to its next row has something to do: a move to count (OnFirstRow), long-value locks of the
    // row it is on to let go, or a rollback's close to report (NextRow).
    private volatile bool _attention;
    private bool _closed;
    private int _moves;

    /// <summary>Its table locks.</summary>
    internal LockOwner Holds { get; }

    /// <summary>The long-value locks of the row its reading is on.</summary>
    internal LockOwner RowHolds { get; } = new();

    /// <summary>How many frames the connection's transaction had open as the statement that handed the result back began —
    /// 0 with none — which is the frames it was opened inside (<see cref="ConnectionLocks.RolledBack"/>). Under the owner's
    /// gate.</summary>
    internal int OpenedAtDepth { get; set; }

    /// <summary>Whether a rollback closed it (<see cref="ConnectionLocks.RolledBack"/>). Under the owner's gate.</summary>
    internal bool Closed => _closed;

    internal void Close()
    {
        _closed = true;
        _attention = true;
    }

    // A long-value lock has joined the row's (ConnectionLocks.KeepForRow). Under the owner's gate.
    internal void RowLockKept() => _attention = true;

    // Takes the row's long-value locks out, the oldest first, for the owner to let go. Under the owner's gate.
    internal Hold[] TakeRowLocks(LockLedger ledger, bool moved = false)
    {
        if (moved && _moves < 2) _moves++;
        _attention = _closed || FollowsRows && OfStatement && _moves < 2;
        return ledger.Detach(RowHolds);
    }

    /// <summary>The reading moves to its next row: the long-value locks of the row it was on go, and a result a rollback
    /// closed fails (<see cref="ConnectionLocks.NextRow"/>). One field read for a row with neither.</summary>
    internal void NextRow()
    {
        if (_attention) _owner.NextRow(this);
    }

    /// <summary>The rows of this result as its caller reads them: each enumeration begun reports to it as it begins and as it
    /// is disposed (<see cref="BeginReading"/>, <see cref="Dispose"/>), and — where its reading is followed
    /// (<see cref="FollowsRows"/>) — as it moves to each row (<see cref="NextRow"/>).</summary>
    internal IEnumerable<object?[]> Rows(IEnumerable<object?[]> rows) => new ResultRows(rows, this);

    private sealed class ResultRows(IEnumerable<object?[]> rows, OpenResult result) : IEnumerable<object?[]>
    {
        public IEnumerator<object?[]> GetEnumerator()
        {
            result.BeginReading();
            return new Reading(rows.GetEnumerator(), result, result.FollowsRows ? result : null);
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        private sealed class Reading(IEnumerator<object?[]> rows, OpenResult result, OpenResult? followed) : IEnumerator<object?[]>
        {
            public object?[] Current => rows.Current;
            object System.Collections.IEnumerator.Current => rows.Current;

            public bool MoveNext()
            {
                followed?.NextRow();
                return rows.MoveNext();
            }

            public void Reset() => rows.Reset();

            private bool _disposed;

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                try { rows.Dispose(); }
                finally { result.Dispose(); }
            }
        }
    }

    /// <summary>Whether the connection holds its locks now: from the moment it is handed out until it is let go
    /// (<see cref="ConnectionLocks.Release"/>).</summary>
    internal bool Held { get => _held; set => _held = value; }

    /// <summary>Whether the caller's reading of it has begun.</summary>
    internal bool ReadingBegun => _started;

    // How many readings of it have begun and not ended: its rows can be enumerated more than once, the enumerations
    // interleaved, and it covers the reads of each until the last has ended.
    private int _readings;

    /// <summary>The caller begins a reading of it — each enumeration of its rows is one.</summary>
    internal void BeginReading()
    {
        Interlocked.Increment(ref _readings);
        _started = true;
        _owner.ReadingBegun();
    }

    /// <summary>A reading of it has ended — or it is let go unread; the last to end lets go of what is kept for it.</summary>
    public void Dispose()
    {
        if (Interlocked.Decrement(ref _readings) <= 0) _owner.Release(this);
    }
}
