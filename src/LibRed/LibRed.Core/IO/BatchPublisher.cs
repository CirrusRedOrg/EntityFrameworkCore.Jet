using System.Buffers.Binary;
using System.Diagnostics;
using LibRed.Formats;
using LibRed.Pages;

namespace LibRed.IO;

/// <summary>One batch of page writes (<see cref="BatchPublisher"/>): each page's image, the image of it the file holds
/// (null for a page past its end), its parse when one is known, which of the pages are written with the new ones, and the
/// locks that go once the batch has ended.</summary>
internal sealed class PageBatch
{
    public readonly Dictionary<int, byte[]> Images = [];
    public readonly Dictionary<int, byte[]?> Baselines = [];
    // Read and written from the connection's thread while another thread may be writing the batch out.
    public readonly System.Collections.Concurrent.ConcurrentDictionary<int, object> Parsed = new();
    public readonly HashSet<int> New = [];
    // The last thing done to each page's rows (BatchPublisher.RowChange): what places it among the batch's writes.
    public readonly Dictionary<int, int> RowChanges = [];
    // The locks that go once the batch has been written: first those that only wait to be let go
    // (BatchPublisher.UnlockLater), in the order they came to wait; then the write locks of its pages and the keys'
    // bytes, the newest first (measured, locking.md §8.9).
    public readonly LockOwner Later = new();
    public readonly LockOwner Holds = new();
    // The logical page count with the batch's pages: one past the highest page it appends.
    public int PageCount;
    // When the batch is written if nothing writes it sooner (Stopwatch ticks).
    public long Due;
    // Whether a thread with nobody to tell — the timer's, another connection's — has made its one attempt at writing the
    // batch as it waits.
    public volatile bool Tried;

    /// <summary>Puts <paramref name="later"/>'s pages on top of this batch: a page both hold takes the later image and
    /// keeps what this batch knows of the file.</summary>
    public void Add(PageBatch later)
    {
        foreach ((int page, byte[] image) in later.Images)
        {
            if (Images.TryAdd(page, image))
            {
                Baselines[page] = later.Baselines[page];
                if (later.New.Contains(page)) New.Add(page);
            }
            else Images[page] = image;
            if (later.RowChanges[page] != 0 || !RowChanges.ContainsKey(page)) RowChanges[page] = later.RowChanges[page];
            if (later.Parsed.TryGetValue(page, out object? parsed)) Parsed[page] = parsed;
            else Parsed.TryRemove(page, out _);
        }
        PageCount = Math.Max(PageCount, later.PageCount);
    }
}

/// <summary>A <see cref="PageChannel"/>'s batches, as ACE writes them (locking.md §8): each batch and its commit-slot
/// writes, the batch that waits to be written after a statement on its own, the locks that wait with it, and the
/// channel's tick — its look at the commit slots and its flush. The one part of a channel another thread runs: the
/// timer's, and another connection's writing what waits while it waits for a lock.</summary>
internal sealed class BatchPublisher
{
    private static readonly TimeSpan FlushTick = JetEngineSettings.PageTimeout, FlushAfter = TimeSpan.FromSeconds(2);

    private readonly PageChannel _channel;
    private readonly PageCache _cache;
    private readonly LockLedger _ledger;
    // The file offset of the channel's commit slot, or null when it writes none: slot 0 when it holds the file
    // exclusively, its user's slot when it is registered, none otherwise — a read-only channel never publishes a batch.
    private readonly int? _commitSlot;
    // The channel's Jet user number, or null when it is none.
    private readonly int? _user;

    // The channel's commit count: the value its slot held when it first published, and then its own count of its
    // batches — never read from the file again, as ACE keeps its own (measured, locking.md §8.1).
    private ushort? _commitCount;

    // The batch that waits to be written (locking.md §8.2): what a statement on its own committed, as ACE's implicit commit
    // leaves its pages unwritten and locked for FlushTransactionTimeout — the connection reads them here, no other
    // connection or user can — until the timer writes it, or sooner the connection's next statement on its own, its COMMIT
    // or ROLLBACK, or its close. Null with nothing waiting. Set and added to under _waitingGate — a batch by the connection's
    // thread under the exclusive publish gate, a lock (UnlockLater) by any thread a result is let go on — and written out
    // under the publish gate by whichever thread gets there.
    private volatile PageBatch? _waiting;
    // Guards which batch waits and the locks that wait with it, which UnlockLater adds to with no publish gate held while
    // another thread may be writing the batch out.
    private readonly Lock _waitingGate = new();
    private Timer? _waitingTimer;
    // Counts the changes to what waits: with the cache's, the generation of the images the channel reads.
    private long _waitingGeneration;

    // ACE's FlushFileBuffers (measured, locking.md §8.8): a connection ticks every 5 seconds from its open, and a tick that
    // finds pages written since the last flush, the last of them at least 2 seconds ago, flushes the database file; a tick
    // sooner after the last batch leaves it to the next. Nothing else flushes: not a COMMIT, not the close. The tick is the
    // one a registered user reads the commit slots on, as ACE's user does every PageTimeout from its connect (measured,
    // locking.md §9.1). A registered user's timer runs from its open to its close for that; a channel that is no Jet user
    // has nobody to look for, and its timer runs only from a batch to the flush that covers it.
    private readonly long _opened = Stopwatch.GetTimestamp();
    private readonly Lock _flushGate = new();
    private Timer? _tick;
    private long _lastBatch;
    private bool _flushPending, _closed;
    private volatile bool _closing;

    public BatchPublisher(PageChannel channel, PageCache cache, LockLedger ledger, int? commitSlot, int? user, bool defers)
    {
        _channel = channel;
        _cache = cache;
        _ledger = ledger;
        _commitSlot = commitSlot;
        _user = user;
        Defers = defers;
        // A registered user reads the commit slots on its tick, from its open.
        if (user is not null)
            lock (_flushGate) TickNext();
    }

    /// <summary>Whether the channel's implicit commits wait to be written, as ACE's do: a registered user's and an
    /// exclusive holder's (measured for both). A channel that is neither — a shared open off Windows — checks its commit
    /// against the other channels' only as it publishes, so its batch is written while its caller can still be told of a
    /// conflict.</summary>
    public bool Defers { get; }

    /// <summary>Whether the channel is closing: what it commits from then on is written at once, as ACE's close writes it,
    /// and nothing waits.</summary>
    public bool Closing
    {
        get => _closing;
        set => _closing = value;
    }

    /// <summary>The batch that waits to be written, or null.</summary>
    public PageBatch? Waiting => _waiting;

    /// <summary>Counts the changes to what waits to be written.</summary>
    public long WaitingGeneration => Interlocked.Read(ref _waitingGeneration);

    /// <summary>Writes <paramref name="batch"/> now, under the publish gate the caller holds, and with it — in the one
    /// batch — whatever of the channel's waits to be written, as ACE's <c>COMMIT</c> writes the pages that waited with its
    /// own (measured, locking.md §8.2); the locks that waited go after it. Returns whether <paramref name="batch"/> itself
    /// held a page.</summary>
    /// <remarks>A close's own batch that the file refuses with what waited in it is the close's second and last attempt at
    /// what waited, as ACE's is (measured, locking.md §8.6): what waited is lost with the connection.</remarks>
    public bool PublishNow(PageBatch batch, bool synchronous = false)
    {
        if (_waiting is not { } waiting) return PublishBatch(batch, synchronous);
        var both = new PageBatch();
        both.Add(waiting);
        both.Add(batch);
        try { PublishBatch(both, synchronous); }
        catch (Exception refused) when (_closing && PageChannel.IsFileRefusal(refused))
        {
            Waited(waiting);
            throw;
        }
        Waited(waiting);
        return batch.Images.Count != 0;   // what waited was committed before: this publication's own pages count
    }

    /// <summary>Leaves <paramref name="batch"/> to be written later, its locks held meanwhile — with them the locked holds
    /// of <paramref name="alsoLocked"/>, a transaction's frames: on top of what already waits, or as what waits. The wait
    /// (<see cref="JetEngineSettings.WaitingBatchDelay"/>) starts when nothing waited and starts again when a page joins
    /// what waits, as ACE's does (measured, locking.md §8.2). Under the exclusive publish gate. Returns whether the batch
    /// holds a page.</summary>
    public bool PublishLater(PageBatch batch, IReadOnlyList<LockOwner>? alsoLocked = null)
    {
        static bool IsLocked(Hold hold) => hold.Locked;
        if (batch.Images.Count == 0 && _ledger.Count(batch.Holds) == 0
            && (alsoLocked is null || !alsoLocked.Any(owner => _ledger.Any(owner, IsLocked))))
            return false;
        lock (_waitingGate)
        {
            PageBatch? waiting = _waiting;
            bool joins = waiting is null || batch.Images.Keys.Any(page => !waiting.Images.ContainsKey(page));
            if (waiting is null) waiting = batch;
            else
            {
                waiting.Add(batch);
                _ledger.MoveAll(batch.Holds, waiting.Holds);
            }
            if (alsoLocked is not null)
                foreach (LockOwner owner in alsoLocked) _ledger.MoveAll(owner, waiting.Holds, IsLocked);
            if (joins) Wait(waiting);
            _waiting = waiting;
        }
        Interlocked.Increment(ref _waitingGeneration);
        return batch.Images.Count != 0;
    }

    // Starts the wait of what waits to be written, or starts it again — and with it the one attempt made when it is over: a
    // page that joins a batch the file refused has ACE's timer write both, about 500 ms after it (measured, locking.md
    // §8.6). Under _waitingGate.
    private void Wait(PageBatch waiting)
    {
        waiting.Tried = false;
        TimeSpan delay = JetEngineSettings.WaitingBatchDelay;
        Volatile.Write(ref waiting.Due, Stopwatch.GetTimestamp() + (long)(delay.TotalSeconds * Stopwatch.Frequency));
        lock (_flushGate)
        {
            if (!_closed)
            {
                _waitingTimer ??= new Timer(static publisher => ((BatchPublisher)publisher!).WaitingDue(), this,
                    Timeout.Infinite, Timeout.Infinite);
                _waitingTimer.Change(delay, Timeout.InfiniteTimeSpan);
            }
        }
        _cache.Waits(_channel);
    }

    /// <summary>Lets go of <paramref name="hold"/>, a lock of the connection's that ACE keeps until its waiting batch is
    /// written (measured, locking.md §8.2) — the shared byte a statement read a chained long value under, a writer's lock on
    /// the old chain's first page, a foreign key's byte on the parent's index page — with that batch: when the wait is
    /// over, or sooner at what writes the batch sooner (<see cref="WriteWaiting"/>). With nothing waiting the lock waits on
    /// its own, and its wait starts; it never starts a wait again. At once with no lock behind it, with
    /// <see cref="JetEngineSettings.ImplicitCommitSync"/>, and once the channel is closing.</summary>
    public void UnlockLater(Hold hold)
    {
        lock (_waitingGate)
        {
            // Asked under the gate the close's LoseWaiting takes after it sets _closing: a lock is either in what that
            // detaches or let go here, never in a batch nothing is left to write.
            if (!hold.Locked || JetEngineSettings.ImplicitCommitSync || _closing)
            {
                _ledger.Release(hold);
                return;
            }
            PageBatch? waiting = _waiting;
            if (waiting is null)
            {
                waiting = new PageBatch();
                Wait(waiting);
                _waiting = waiting;
            }
            _ledger.Move(hold, waiting.Later);
        }
    }

    /// <summary>Writes what waits to be written now, and lets its locks go: as the connection's next statement on its own
    /// begins, at its <c>COMMIT</c> or <c>ROLLBACK</c>, and as it closes — when ACE writes its waiting batch too (measured,
    /// locking.md §8.2). Nothing waiting, it does nothing.</summary>
    /// <remarks>A write that fails is the caller's failure, and the batch still waits, its locks held, for the
    /// connection's next attempt (locking.md §8.6).</remarks>
    /// <exception cref="InvalidOperationException">The file refused the write
    /// (<see cref="JetUserRegistration.LockViolation"/>): the batch still waits.</exception>
    /// <exception cref="IOException">The write failed otherwise: the batch still waits.</exception>
    public void WriteWaiting()
    {
        if (_waiting is not null) _cache.PublishLocked(WriteWaitingHeld);
    }

    // Under the exclusive publish gate, on whichever thread holds it.
    private void WriteWaitingHeld()
    {
        if (_waiting is not { } waiting) return;
        PublishBatch(waiting);
        Waited(waiting);
    }

    // The same for a thread with nobody to tell — the timer's, another connection's: one attempt, and no second from such a
    // thread while the batch waits, as ACE makes none (measured, locking.md §8.6). Nothing the attempt meets leaves it: the
    // batch still waits, the file as it was, and its own connection's next attempt makes the write again and reports what
    // it meets then.
    private void WriteWaitingUntold()
    {
        if (_waiting is not { Tried: false } waiting) return;
        waiting.Tried = true;
        try { WriteWaitingHeld(); }
        catch (Exception)
        {
            // its connection's next attempt meets it
        }
    }

    // The batch waits no longer: written — the channel reads its pages from the cache from now on, and the locks that
    // waited with it go, after its closing slot write, as ACE's do — or lost with the connection.
    private void Waited(PageBatch waiting)
    {
        Hold[] holds;
        lock (_waitingGate)
        {
            if (ReferenceEquals(_waiting, waiting))
            {
                _waiting = null;
                _cache.WaitsNoLonger(_channel);
                lock (_flushGate) _waitingTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
            // The locks that only waited, in the order they came; then the batch's own, the newest first, as ACE lets
            // them go (measured, locking.md §8.9).
            Hold[] pages = _ledger.Detach(waiting.Holds);
            Array.Reverse(pages);
            holds = [.. _ledger.Detach(waiting.Later), .. pages];
        }
        Interlocked.Increment(ref _waitingGeneration);
        _ledger.Release(holds);
    }

    /// <summary>What still waits is lost with the connection, whose close could not write it: its locks go.</summary>
    public void LoseWaiting()
    {
        PageBatch? lost;
        lock (_waitingGate) lost = _waiting;   // after a lock UnlockLater was putting in a new batch, as the close began
        if (lost is not null) Waited(lost);
    }

    // The timer's: the wait is over, and the batch is written — tried once, as ACE tries once and not again while the
    // connection idles, its 5-second ticks included (measured, locking.md §8.6).
    private void WaitingDue()
    {
        try { _cache.PublishLocked(WriteWaitingUntold); }
        catch (Exception)
        {
            // the gate itself was not to be had — the channel is closing: the close writes what waits
        }
    }

    /// <summary>For another channel of this process, whose statement holds the exclusive publish gate while it waits for a
    /// lock: writes this channel's waiting batch when its wait is over, as its own timer would were the gate free — ACE's is
    /// written while another connection of the process waits out its retries (measured, locking.md §8.2). Tried once, as
    /// the timer's attempt is.</summary>
    public void WriteWaitingIfDue()
    {
        if (_waiting is not { Tried: false } waiting || Stopwatch.GetTimestamp() < Volatile.Read(ref waiting.Due)) return;
        WriteWaitingUntold();
    }

    /// <summary>Where ACE writes an existing page among a batch's (measured, locking.md §8.1), by the last thing done to
    /// its rows (<see cref="RowChange"/>): a long-value page that gained a value, then a table's data page that gained a
    /// row, then every page that is none of the others, then a table's data page that lost a row, then an index page,
    /// and last a long-value page changed in any way but by gaining a value. The pages of one place go in page
    /// order.</summary>
    private int WritePlace(PageBatch batch, int page)
    {
        ReadOnlySpan<byte> image = batch.Images[page];
        PageType type = PageHeader.ReadType(image);
        if (type is PageType.IntermediateIndexPage or PageType.LeafIndexPage) return 4;
        // A usage-map page is a data page of no table (owner 0): its records are not rows gained or lost.
        if (type is not (PageType.DataPage or PageType.ReleasedDataPage)
            || DataPage.ReadOwner(image, _channel.Format) is not (var owner and not 0))
            return 2;
        int change = batch.RowChanges[page];
        if (owner == JetFormatBase.LongValuePageMarker) return change > 0 ? 0 : 5;
        return change > 0 ? 1 : change < 0 ? 3 : 2;
    }

    /// <summary>What one write does to the rows of a data or long-value page, <paramref name="before"/> it and
    /// <paramref name="after"/>: −1 when it loses a row — a slot becomes a deleted one: a row's own, the pointer of a
    /// row moved out of its page, or the moved row itself, whose slot is a deleted one from the start and loses its
    /// bytes; or the page is emptied — else 1 when it gains one, else 0. A write that does both loses: ACE writes a
    /// value written again on its page as a page that lost one (measured).</summary>
    internal static int RowChange(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after, JetFormatBase format)
    {
        PageType type = PageHeader.ReadType(after);
        if (type == PageType.ReleasedDataPage) return -1;
        if (type != PageType.DataPage || PageHeader.ReadType(before) != PageType.DataPage) return 0;
        int rows = DataPage.ReadRowCount(before, format);
        for (int row = 0; row < rows && row < DataPage.ReadRowCount(after, format); row++)
        {
            RowSlotFlags now = DataPage.ReadSlot(after, format, row).Flags;
            if (now.HasFlag(RowSlotFlags.Deleted) && now != DataPage.ReadSlot(before, format, row).Flags) return -1;
        }
        return DataPage.ReadRowCount(after, format) > rows ? 1 : 0;
    }

    /// <summary>
    /// Writes one batch of page writes — a transaction's commit, a write outside one, or what waited to be written — as ACE
    /// does (locking.md §8.1), under the publish gate the caller holds. New pages go first — one byte written at the end of
    /// the highest, then each in full; then, when two or more existing pages follow, the channel's commit slot is set to
    /// <c>00 00</c>; then the existing pages; and the batch ends with the slot set to its counter plus one. A channel with
    /// no slot writes the pages alone, in the same order. <paramref name="synchronous"/> says the batch is a COMMIT's or a
    /// design change's, which ACE writes inside the call.
    /// </summary>
    /// <remarks>
    /// <para>A write that fails part-way is not something ACE can be made to meet, so what follows is LibRed's own failure
    /// handling: the pages already published are put back from the batch's baselines, the file is cut back to where it
    /// ended, and the slot is put back to the value it had — the caller's transaction is still open, to retry or roll back,
    /// and a batch that waited still waits. If a page cannot be put back, the slot is left as the batch left it —
    /// <c>00 00</c> for a batch of two or more existing pages, which says, truthfully, that the file is mid-write — and the
    /// failure says the file is left mid-publish.</para>
    /// <para>Nothing here waits for another user: a registered user already holds the write lock on every existing page the
    /// batch writes, and the batch's owner releases them after the closing slot write.</para>
    /// </remarks>
    /// <returns>Whether there was a batch: false when it held no page, and nothing was written.</returns>
    private bool PublishBatch(PageBatch batch, bool synchronous = false)
    {
        int pageSize = _channel.PageSize;
        // New pages first, ascending, then the existing ones by what the batch does to each, as ACE writes them
        // (locking.md §8.1).
        bool New(int p) => batch.New.Contains(p);
        int[] fresh = [.. batch.Images.Keys.Where(New).Order()];
        int[] ordered = [.. fresh, .. batch.Images.Keys.Where(p => !New(p)).OrderBy(p => WritePlace(batch, p)).ThenBy(p => p)];
        int existing = ordered.Length - fresh.Length;

        ushort? counter = _commitSlot is null
            ? null
            : _commitCount ??= BinaryPrimitives.ReadUInt16LittleEndian(_channel.ReadFilePageOrNull(0).AsSpan(_commitSlot.Value));
        bool slotWritten = false;
        var published = new List<int>(ordered.Length);
        (long From, long To)? grown = null;
        try
        {
            if (fresh.Length > 0)
            {
                // ACE's one-byte write at the last byte of the highest new page, wherever the file ends — which is what grows
                // the file, and what leaves zeros below a page written past its end. Made twice by a COMMIT and by a design
                // change, once otherwise (measured).
                long last = (long)(fresh[^1] + 1) * pageSize - 1;
                long length = _channel.FileLengthOnDisk();
                for (int write = 0; write < (synchronous ? 2 : 1); write++)
                {
                    _channel.WriteAt([0], last);
                    if (last >= length) grown = (length, last + 1);
                }
                if (grown is not null) _cache.SetFileLength(last + 1);
            }

            foreach (int page in ordered)
            {
                if (counter is not null && existing >= 2 && !New(page) && !slotWritten)
                {
                    WriteCommitSlot(0);
                    slotWritten = true;
                }
                byte[] image = batch.Images[page];
                // A page past the end holding zeros is one taken and not written, and is not written here either: the one-byte
                // write above has grown the file over it, as ACE's does over every page it steps over (locking.md §8.1).
                if (batch.Baselines[page] is null && _channel.IsZeroPage(image)) continue;
                _channel.WritePageToFile(page, image);
                // The image is now the committed one, so a parse of it stays true.
                if (batch.Parsed.TryGetValue(page, out object? parsed)) _cache.SetParsed(page, parsed);
                published.Add(page);
            }

            if (counter is { } previous && ordered.Length > 0)
            {
                ushort next = NextCommitCount(previous);
                WriteCommitSlot(next);
                slotWritten = true;   // a slot the file refused holds what it held: there is nothing of it to put back
                _commitCount = next;
            }
            if (ordered.Length > 0) FlushAtNextTick();
        }
        catch (Exception publishFailure)
        {
            // The restore writes to the same file that just failed to accept a write, so it can fail too — and if it does,
            // the original cause must not be swallowed by the cleanup's exception.
            List<Exception>? restoreFailures = null;
            for (int i = published.Count - 1; i >= 0; i--)
            {
                int page = published[i];
                try
                {
                    if (batch.Baselines[page] is { } baseline) _channel.WritePageToFile(page, baseline);
                    else _cache.Remove(page);   // past the end of the file as it was: cut off below, or left unreferenced
                }
                catch (Exception restoreFailure)
                {
                    (restoreFailures ??= []).Add(
                        new IOException($"Could not restore page {page} after a failed commit publication.", restoreFailure));
                }
            }

            // The file this batch grew is cut back to where it ended — while the publish gate excludes this process's other
            // writers — unless another user has grown it further since: then the pages stay, unreferenced.
            if (grown is { } growth)
            {
                try
                {
                    if (_channel.FileLengthOnDisk() <= growth.To) _channel.CutFileBack(growth.From);
                }
                catch (Exception restoreFailure)
                {
                    (restoreFailures ??= []).Add(
                        new IOException("Could not cut the file back after a failed commit publication.", restoreFailure));
                }
            }

            if (restoreFailures is null && slotWritten)
            {
                try { WriteCommitSlot(counter!.Value); }
                catch (Exception restoreFailure)
                {
                    restoreFailures = [new IOException("Could not restore the commit slot after a failed commit publication.", restoreFailure)];
                }
            }

            if (restoreFailures is null) throw;
            throw new AggregateException(
                "A commit publication failed and the already-published pages could not all be restored; " +
                "the file is left mid-publish.", [publishFailure, .. restoreFailures]);
        }
        return ordered.Length != 0;
    }

    /// <summary>The counter a batch stores after <paramref name="previous"/>: one more, little-endian 16-bit (page-00 §2.2),
    /// and after <c>FF FF</c> <c>00 01</c>, the value a fresh file's slot starts at (measured).</summary>
    private static ushort NextCommitCount(ushort previous) =>
        previous == ushort.MaxValue ? JetUserRegistration.FirstCommitCount : (ushort)(previous + 1);

    /// <summary>Writes <paramref name="value"/> to the channel's commit slot: a 2-byte write at its offset in the file,
    /// handed to the OS at once as ACE's is, never by writing page 0 — every other user's slot is theirs — and the same
    /// bytes into the cached image of page 0, so readers in this process see what the file holds.</summary>
    private void WriteCommitSlot(ushort value)
    {
        int offset = _commitSlot!.Value;
        Span<byte> bytes = stackalloc byte[sizeof(ushort)];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, value);
        // By position, past the stream's buffer: bytes the file refuses are not left there to be written later.
        _channel.WriteAt(bytes, offset);
        // Copy-on-write, as every cached image is replaced rather than written into; not resident, the next read takes it
        // from the file, which already has it.
        if (_cache.TryGetArray(0, out byte[] cached))
        {
            byte[] page0 = cached.AsSpan(0, _channel.PageSize).ToArray();
            bytes.CopyTo(page0.AsSpan(offset));
            _cache.Adopt(0, page0);
        }
    }

    // Has the channel tick at its next tick. Under _flushGate.
    private void TickNext()
    {
        _tick ??= new Timer(static publisher => ((BatchPublisher)publisher!).Ticked(), this, Timeout.Infinite, Timeout.Infinite);
        _tick.Change(TimeSpan.FromTicks(FlushTick.Ticks - Stopwatch.GetElapsedTime(_opened).Ticks % FlushTick.Ticks),
            Timeout.InfiniteTimeSpan);
    }

    // Notes a batch written now, to be flushed at the first of the channel's ticks that comes two seconds or more after its
    // last batch.
    private void FlushAtNextTick()
    {
        Volatile.Write(ref _lastBatch, Stopwatch.GetTimestamp());
        lock (_flushGate)
        {
            if (_flushPending || _closed) return;
            _flushPending = true;
            if (_user is null) TickNext();   // a registered user's timer runs already
        }
    }

    /// <summary>A Jet user's read of the commit slots (<see cref="PageCache.Poll"/>), made on its tick — and by a caller
    /// that wants it now, as DAO's <c>DBEngine.Idle dbRefreshCache</c> has an ACE connection make it at once (measured,
    /// locking.md §9.1). Nothing for a channel that is no Jet user.</summary>
    public void Poll()
    {
        if (_user is { } user) _cache.Poll(_channel.Handle, user);
    }

    private void Ticked()
    {
        lock (_flushGate)
        {
            if (_closed) return;
            try { Poll(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // the next tick's poll is made in its turn
            }
            if (_flushPending && Stopwatch.GetElapsedTime(Volatile.Read(ref _lastBatch)) >= FlushAfter)
            {
                _flushPending = false;
                try { _channel.FlushToDisk(); }
                catch (IOException)
                {
                    // the next batch's flush is tried in its turn
                }
            }
            if (_user is not null || _flushPending) TickNext();
        }
    }

    /// <summary>The channel closes: a close flushes nothing, and the timers stop.</summary>
    public void Close()
    {
        lock (_flushGate)
        {
            _closed = true;
            _tick?.Dispose();
            _waitingTimer?.Dispose();
        }
    }
}
