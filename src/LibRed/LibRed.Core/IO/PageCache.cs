using LibRed.Formats;
using Microsoft.Win32.SafeHandles;

namespace LibRed.IO;

/// <summary>
/// A bounded, write-through buffer pool of raw page bytes for one physical database file. A channel registered as a
/// Jet user of the file has a pool of its own, as each ACE connection has a page cache of its own, two in one process
/// included (measured, docs/format/locking.md §5.3): it reads another connection's commit when its own look at the
/// commit slots finds that connection's slot moved, and not before. The channels that are no Jet user — off Windows,
/// or with no lock file — <b>share one pool per file</b> (see <see cref="Acquire"/>), which is what keeps them
/// coherent: one's committed writes are immediately visible to the others, while transaction-local overlay pages
/// remain private. What every channel on the file shares, registered or not, is the publish gate and the batches
/// waiting to be written (<see cref="Shared"/>).
///
/// <para>A cached image is an array nothing writes into: a write replaces the array rather than changing it
/// (copy-on-write). <see cref="TryRead"/> copies it out and <see cref="Store"/> copies the caller's bytes in;
/// <see cref="TryGetArray"/> hands the array itself to a reader that will not change it, and <see cref="Adopt"/>
/// takes over an array its caller will not write into again. Eviction is LRU, capped at
/// <see cref="CapacityPages"/>. The page map is guarded by a per-cache lock; the file's length and the two
/// generations are read without it.</para>
/// </summary>
internal sealed class PageCache : IDisposable
{
    /// <summary>Max resident pages per file. At a 4 KB page this is ~32 MB, comfortably covering the whole of a
    /// typical Access database (and the benchmark tables); larger databases simply evict LRU.</summary>
    private const int CapacityPages = 8192;

    private sealed class Entry(int page, byte[] bytes)
    {
        public readonly int Page = page;
        public byte[] Bytes = bytes;

        // An optional higher-layer parse of this page (e.g. an index page's decoded entries), cached alongside
        // the raw bytes so it is invalidated by the same write-through/eviction path — whenever the bytes change
        // the parse is stale, so Store() clears it. Opaque to the cache (boxed as object).
        public object? Parsed;
    }

    // What every channel on one file shares, whichever pool it reads through.
    private sealed class Shared : IDisposable
    {
        public void Dispose() => PublishGate.Dispose();

        // Shared for readers, exclusive for publication. Recursive so a writing statement can hold the exclusive
        // scope while each page write re-enters it; an attempted read→write upgrade is rejected explicitly below.
        public readonly ReaderWriterLockSlim PublishGate = new(LockRecursionPolicy.SupportsRecursion);
        // The channels on the file that have a batch waiting to be written (BatchPublisher.PublishLater), for a statement
        // of another channel that holds the exclusive gate while it waits for a lock to write those whose wait is over
        // (WriteDue). Under its own lock.
        public readonly List<PageChannel> WaitingChannels = [];
    }

    private readonly object _gate = new();
    private readonly Shared _shared;
    private long _schemaGeneration;

    private PageCache(Shared shared) => _shared = shared;

    private long _imageGeneration;

    // A decode whose dependencies were checked at this generation needs no repeated page lookups until
    // the pool replaces an image. This is independent of schema: ordinary data writes change counts too.
    public long ImageGeneration => Volatile.Read(ref _imageGeneration);
    // The file's committed length in bytes, shared like the pages: every change to it is made by a channel on this
    // file, which records it here, so measuring the stream again only repeats this number - at the cost of a
    // file-information syscall per measurement, which on Windows made every pointer range check on a read path
    // expensive. Seeded by the first channel to open the file; -1 until then. Read and written without _gate:
    // every range check reads it, and taking the lock every cache hit already takes would add contention
    // between all the connections on the file for a single value.
    private long _fileLength = -1;
    private readonly Dictionary<int, LinkedListNode<Entry>> _map = [];
    private readonly LinkedList<Entry> _lru = new(); // first = most-recently-used

    // How a registered user notices another user's commits (docs/format/locking.md §9.1): every user ends each batch of
    // page writes by changing its own commit slot on page 0, so a slot other than this pool's user's own that differs
    // from what the user last saw means pages here may be behind the file (Poll). `_seenCommitTable`
    // is the table as it stood at the last poll, read each time through the channel's own handle — positionally, which
    // needs none of its stream's buffering — so the pool opens no handle of its own. Null until a registered channel
    // joins (Watch): an exclusive holder is alone, and an unregistered process is not a user anyone's slot speaks
    // to. Set last, and what says the others are.
    private volatile byte[]? _seenCommitTable;
    private long _commitTableOffset;
    private int _commitSlotSize;

    /// <summary>Starts watching the other users' commit slots, for the first registered channel on the file, through
    /// whose handle <paramref name="file"/> the table is first read; does nothing after that. Called under the
    /// registry's lock.</summary>
    private void Watch(SafeFileHandle file, JetFormatBase format)
    {
        if (_seenCommitTable is not null) return;
        try
        {
            var table = new byte[format.CommitByteTableUsers * format.CommitByteSlotSize];
            RandomAccess.Read(file, table, format.CommitByteTableOffset);
            _commitTableOffset = format.CommitByteTableOffset;
            _commitSlotSize = format.CommitByteSlotSize;
            _seenCommitTable = table;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Without the read there is nothing to compare with; the process's users do not look.
        }
    }

    /// <summary>Releases the publication lock. Called when the last channel on the file lets the cache go, so an
    /// open/close cycle leaves nothing behind.</summary>
    public void Dispose() => _shared.Dispose();

    // --- shared registry: one cache per canonical file path, refcounted by the channels using it ---

    private static readonly Dictionary<string, (PageCache Cache, int RefCount)> Registry = [with(StringComparer.Ordinal)];
    private static readonly Lock RegistryGate = new();

    /// <summary>Returns the shared cache for <paramref name="path"/>, creating it on first use; each call must be
    /// paired with a <see cref="Release"/>. The key is <see cref="FileIdentity"/>'s, so relative and absolute opens
    /// of one file share a pool (two pools for one file would reintroduce cross-handle staleness) while two files
    /// whose paths differ only in case, on a platform where that makes them two files, do not.</summary>
    public static PageCache Acquire(string path) => AcquireKey(FileIdentity.Key(path), registered: null);

    /// <summary><see cref="Acquire"/> by a key <see cref="FileIdentity"/> has already given — a channel works its
    /// file's key out once and uses it for every registry it joins and leaves. With <paramref name="registered"/>,
    /// the database handle and format of a channel that has registered as a Jet user of the file
    /// (<see cref="JetUserRegistration"/>), the channel is given a pool of its own, which watches the other users'
    /// commit slots — the process's other channels' among them — and the file's shared pool watches them from then on
    /// for the channels that are no user.</summary>
    /// <remarks>An exclusive open passes null: it holds the file with <c>FileShare.None</c>, so no other channel can
    /// be on the file before it or join it after.</remarks>
    internal static PageCache AcquireKey(string key, (SafeFileHandle File, JetFormatBase Format)? registered)
    {
        lock (RegistryGate)
        {
            PageCache cache;
            if (Registry.TryGetValue(key, out var slot))
            {
                cache = slot.Cache;
                Registry[key] = (cache, slot.RefCount + 1);
            }
            else Registry[key] = (cache = new PageCache(new Shared()), 1);
            if (registered is not { } user) return cache;
            cache.Watch(user.File, user.Format);
            var own = new PageCache(cache._shared);
            own.Watch(user.File, user.Format);
            return own;
        }
    }

    /// <summary>Drops one reference to the cache for <paramref name="path"/>; when the last channel closes, the
    /// pool is discarded so a later re-open re-reads from disk (picking up any external change).</summary>
    public static void Release(string path) => ReleaseKey(FileIdentity.Key(path));

    /// <summary><see cref="Release"/> by a key <see cref="FileIdentity"/> has already given.</summary>
    internal static void ReleaseKey(string key)
    {
        lock (RegistryGate)
        {
            if (!Registry.TryGetValue(key, out var slot)) return;
            if (slot.RefCount <= 1)
            {
                Registry.Remove(key);
                slot.Cache.Dispose();
            }
            else Registry[key] = (slot.Cache, slot.RefCount - 1);
        }
    }

    /// <summary>Copies the cached bytes of <paramref name="page"/> into <paramref name="destination"/> and
    /// returns true on a hit; false (leaving the buffer untouched) on a miss.</summary>
    public bool TryRead(int page, Span<byte> destination)
    {
        lock (_gate)
        {
            if (!_map.TryGetValue(page, out var node)) return false;
            _lru.Remove(node);
            _lru.AddFirst(node);
            node.Value.Bytes.CopyTo(destination);
            return true;
        }
    }

    /// <summary>Returns the cache's own byte array for a resident <paramref name="page"/> without copying it out
    /// — for a read that consumes the bytes immediately (e.g. decoding one row) and never mutates or retains
    /// them. False on a miss. The array is live cache state: treat it read-only and use it before any further
    /// cache operation on the same thread could evict or overwrite it.</summary>
    public bool TryGetArray(int page, out byte[] array)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(page, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                array = node.Value.Bytes;
                return true;
            }
            array = [];
            return false;
        }
    }

    /// <summary>Stores <paramref name="source"/> as the cached image of <paramref name="page"/> (copying it),
    /// used both to fill a read miss and to write through a page write.</summary>
    public void Store(int page, ReadOnlySpan<byte> source) => Adopt(page, source.ToArray());

    /// <summary>Stores <paramref name="bytes"/> as the cached image of <paramref name="page"/> without copying
    /// it. The caller hands the array over: nothing may write into it afterwards, since zero-copy readers are
    /// given it as it stands (see <see cref="TryGetArray"/>). For an array already private to the write — a page
    /// write's own copy, or a transaction's overlay page as it publishes — where copying it again bought nothing.</summary>
    public void Adopt(int page, byte[] bytes)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(page, out var node))
            {
                // Copy-on-write: replace the array rather than overwriting it in place, so a zero-copy reader
                // that already took the old array via TryGetArray keeps a stable (if now slightly stale) image
                // instead of seeing bytes change under it. Reads on a cache hit therefore need no page lock —
                // only the pre-existing _gate — which keeps the hot read path free of coordination overhead.
                node.Value.Bytes = bytes;
                node.Value.Parsed = null; // the bytes changed, so any cached parse of them is stale
                Interlocked.Increment(ref _imageGeneration);
                _lru.Remove(node);
                _lru.AddFirst(node);
                return;
            }

            var entry = new Entry(page, bytes);
            var added = _lru.AddFirst(entry);
            _map[page] = added;
            Interlocked.Increment(ref _imageGeneration);

            if (_map.Count > CapacityPages)
            {
                LinkedListNode<Entry> lruNode = _lru.Last!;
                _lru.RemoveLast();
                _map.Remove(lruNode.Value.Page);
            }
        }
    }

    /// <summary>Removes a page which was appended during a failed commit and subsequently truncated.</summary>
    public void Remove(int page)
    {
        lock (_gate)
        {
            if (!_map.Remove(page, out LinkedListNode<Entry>? node)) return;
            _lru.Remove(node);
            Interlocked.Increment(ref _imageGeneration);
        }
    }

    /// <summary>Notes that <paramref name="channel"/> has a batch waiting to be written.</summary>
    public void Waits(PageChannel channel)
    {
        lock (_shared.WaitingChannels)
            if (!_shared.WaitingChannels.Contains(channel)) _shared.WaitingChannels.Add(channel);
    }

    /// <summary>Notes that <paramref name="channel"/> has nothing waiting to be written any more.</summary>
    public void WaitsNoLonger(PageChannel channel)
    {
        lock (_shared.WaitingChannels) _shared.WaitingChannels.Remove(channel);
    }

    /// <summary>Writes the waiting batch of every channel but <paramref name="except"/> whose wait is over
    /// (<see cref="PageChannel.WriteWaitingIfDue"/>). The caller holds the exclusive publish gate.</summary>
    public void WriteDue(PageChannel except)
    {
        PageChannel[] waiting;
        lock (_shared.WaitingChannels)
        {
            if (_shared.WaitingChannels.Count == 0) return;
            waiting = [.. _shared.WaitingChannels];
        }
        foreach (PageChannel channel in waiting)
            if (!ReferenceEquals(channel, except)) channel.WriteWaitingIfDue();
    }

    /// <summary>Whether the calling thread holds the exclusive publish gate.</summary>
    public bool IsPublishing => _shared.PublishGate.IsWriteLockHeld;

    /// <summary>Sleeps <paramref name="delay"/> with the shared publish gate let go, when the calling thread holds it
    /// and no more — a reading statement waiting for a lock, which a batch waiting to be written may hold — and takes
    /// it again.</summary>
    public void Yield(TimeSpan delay)
    {
        int held = _shared.PublishGate.IsWriteLockHeld ? 0 : _shared.PublishGate.RecursiveReadCount;
        for (int i = 0; i < held; i++) _shared.PublishGate.ExitReadLock();
        try { Thread.Sleep(delay); }
        finally
        {
            for (int i = 0; i < held; i++) _shared.PublishGate.EnterReadLock();
        }
    }

    /// <summary>Serializes committed-page validation and publication for every channel on this file, and
    /// excludes readers for the duration. A transaction validates all pages it derived from and publishes its
    /// overlay while holding this gate; ordinary write-through operations use the same gate, preventing a write
    /// between validation and publish. Writing statements hold it for their whole duration, so a reader never
    /// sees one statement's pages half-written. The gate is recursive: a statement-scoped acquisition nests the
    /// per-page publications inside it. No scope looks at the commit slots: a registered user reads them on its
    /// poll alone, as ACE's does (<see cref="Poll"/>).</summary>
    /// <param name="action">What runs under the gate.</param>
    public void PublishLocked(Action action) => PublishLocked<object?>(() => { action(); return null; });

    /// <inheritdoc cref="PublishLocked(Action)"/>
    public T PublishLocked<T>(Func<T> action)
    {
        // A reader that turns out to write is a statement-classification bug (see QueryEngine): the shared
        // gate cannot be upgraded, so say so rather than surfacing a bare LockRecursionException.
        if (_shared.PublishGate.IsReadLockHeld)
            throw new InvalidOperationException(
                "A page write was attempted inside a shared (read-consistent) scope; the statement should have taken the exclusive scope.");

        _shared.PublishGate.EnterWriteLock();
        try
        {
            return action();
        }
        finally { _shared.PublishGate.ExitWriteLock(); }
    }

    /// <summary>Runs one logical read while excluding a multi-page commit publication, so the caller sees
    /// either the complete pre-commit or complete post-commit page set. Shared: concurrent readers on this file
    /// run together, and only a publication (see <see cref="PublishLocked(Action)"/>) excludes
    /// them. It looks at no slot, as none of ACE's statements does (<see cref="Poll"/>).</summary>
    public T ReadConsistent<T>(Func<T> action)
    {
        _shared.PublishGate.EnterReadLock();
        try { return action(); }
        finally { _shared.PublishGate.ExitReadLock(); }
    }

    /// <summary>A registered user's read of the commit slots, which ACE's user makes every <c>PageTimeout</c> from its
    /// connect on a thread of its own, inside a running statement as between two (measured, docs/format/locking.md
    /// §6): the 512-byte table is read through <paramref name="file"/>, the channel's handle, and a slot other than its
    /// own that moved drops the whole pool at once (<see cref="Drop"/>). One that finds no slot moved changes nothing.
    /// Nothing else looks at the slots.
    /// The slot of <paramref name="user"/>, the pool's own user, does not count, whoever wrote it: its own batches
    /// drop nothing, and neither does its slot overwritten from outside (measured).</summary>
    public void Poll(SafeFileHandle file, int user)
    {
        if (_seenCommitTable is not { } seen) return;
        Span<byte> table = stackalloc byte[seen.Length];
        RandomAccess.Read(file, table, _commitTableOffset);
        lock (_gate)
        {
            table.Slice(user * _commitSlotSize, _commitSlotSize).CopyTo(seen.AsSpan(user * _commitSlotSize));
            if (table.SequenceEqual(seen)) return;
            table.CopyTo(seen);
        }
        Drop(file);
    }

    /// <summary>Drops the whole pool, every page image and parse, measures the file again through
    /// <paramref name="file"/>, since another user may have grown it, and marks the schema changed, so the catalog and
    /// the format are read again: at a poll that finds another user's slot moved; where a row cannot be read from
    /// pages of two times (<see cref="Storage.Table.ReadAgain"/>), with no look at the slots (measured, locking.md
    /// §9.3); and where an owned-pages map is found behind (<see cref="Storage.UsageMap.CatchUpWith"/>).</summary>
    public void Drop(SafeFileHandle file)
    {
        lock (_gate)
        {
            _map.Clear();
            _lru.Clear();
        }
        Interlocked.Increment(ref _drops);
        SetFileLength(RandomAccess.GetLength(file));
        MarkSchemaChanged();
    }

    private long _drops;

    /// <summary>How many times the pool has been dropped (<see cref="Drop"/>): what a connection kept of the file besides its
    /// pages since the last of them is as old as the pages it dropped.</summary>
    public long Drops => Interlocked.Read(ref _drops);

    // Format checks read this on hot row/page paths. The generation is one independently published value;
    // an atomic acquire read is sufficient, without taking the buffer-pool lock for every format access.
    public long SchemaGeneration => Volatile.Read(ref _schemaGeneration);

    public void MarkSchemaChanged()
    {
        Interlocked.Increment(ref _schemaGeneration);
        // Publish after the schema generation: seeing this image generation also requires rechecking
        // schema state, even when the invalidation itself did not replace a resident page.
        Interlocked.Increment(ref _imageGeneration);
    }

    /// <summary>The file's committed length in bytes (see <see cref="SetFileLength"/>).</summary>
    public long FileLength => Interlocked.Read(ref _fileLength);

    /// <summary>Seeds the committed length from the first channel to open the file. A later open keeps the value
    /// already held, which the writes of the channels before it have kept current.</summary>
    public void InitFileLength(long measured) => Interlocked.CompareExchange(ref _fileLength, measured, -1);

    /// <summary>Records a change a channel has just made to the file's length.</summary>
    public void SetFileLength(long length) => Interlocked.Exchange(ref _fileLength, length);

    /// <summary>Returns a previously cached higher-layer parse of <paramref name="page"/> (see
    /// <see cref="SetParsed"/>), or false if the page is not resident or has no parse cached.</summary>
    public bool TryGetParsed(int page, out object? parsed)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(page, out var node) && node.Value.Parsed is { } p)
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                parsed = p;
                return true;
            }
            parsed = null;
            return false;
        }
    }

    /// <summary>Attaches a higher-layer parse to a resident page so later reads can skip re-parsing; a no-op if
    /// the page is not resident (it will simply be re-parsed next time). Cleared automatically when the page's
    /// bytes change (see <see cref="Store"/>) or it is evicted.</summary>
    public void SetParsed(int page, object parsed)
    {
        lock (_gate)
            if (_map.TryGetValue(page, out var node))
                node.Value.Parsed = parsed;
    }
}
