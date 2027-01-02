using LibRed.Storage;

namespace LibRed.IO;

/// <summary>Opaque handle to a savepoint within a <see cref="Transaction"/> (the frame's stack position).</summary>
public readonly record struct Savepoint(int Index);

/// <summary>What a frame of a <see cref="Transaction"/> records of its channel as it opens: where a rollback to it
/// returns to.</summary>
/// <param name="PageCount">The logical page count — the high-water to restore (pages the frame allocated are
/// dropped).</param>
/// <param name="ReleaseCount">How many pages the transaction had staged for release at close.</param>
/// <param name="DependencyCount">How many read dependencies the transaction had recorded — undone writes depend on
/// nothing.</param>
/// <param name="TableLockCount">How many table and referenced-key locks the transaction held — those its earlier
/// statements took (<c>ConnectionLocks.InUseByThisConnection</c>); a rollback to the frame lets none of the later ones
/// go.</param>
/// <param name="StatementCountCount">How many deleted rows' counting the transaction had left to the statement's end
/// (<c>PageChannel.CountAtStatementEnd</c>): a rollback to the frame drops the later ones, and its release writes
/// them.</param>
/// <param name="Allocation">The allocator's state, to roll it back to.</param>
/// <param name="ChangedCount">How many page changes the transaction had noted for its COMMIT to write
/// (<c>TransactionState.Changed</c>): a rollback to the frame forgets the later ones.</param>
internal readonly record struct FrameMark(int PageCount, int ReleaseCount = 0, int DependencyCount = 0,
    int TableLockCount = 0, int StatementCountCount = 0, PageAllocator.AllocationState? Allocation = null,
    int ChangedCount = 0);

/// <summary>
/// A page-level, in-process transaction implemented with <b>deferred writes</b>: the owning
/// <see cref="PageChannel"/> buffers every transactional page write into a private overlay and publishes it to
/// disk and the shared cache only on commit, so concurrent channels on the same file never observe uncommitted
/// pages (read-committed isolation). A full rollback simply discards the overlay.
///
/// <para>This type tracks only what is needed to roll back <b>to a savepoint</b>: a LIFO stack of frames, each
/// recording — for every page it was the first to write — what the overlay held for that page <i>before</i>
/// this frame touched it. A <c>null</c> before-image means the page was <b>absent</b> from the overlay at the
/// frame's start, so restoring drops it. Each frame also captures the logical page count when it opened, the
/// high-water mark to restore (pages the frame allocated are dropped). The owning channel performs the actual
/// overlay restore; this type is pure bookkeeping.</para>
/// </summary>
public sealed class Transaction
{
    private sealed class Frame(FrameMark mark)
    {
        // page -> overlay bytes before this frame's first write to it; null = the page was not in the overlay.
        public readonly Dictionary<int, byte[]?> Before = [];
        public readonly FrameMark Mark = mark;
    }

    private readonly List<Frame> _frames;

    internal Transaction(FrameMark start) => _frames = [new Frame(start)];

    /// <summary>Nesting depth: 1 with no open savepoint, higher inside savepoints.</summary>
    internal int Depth => _frames.Count;

    /// <summary>Whether the innermost frame still needs to snapshot the overlay state of a page about to be
    /// written (i.e. this frame has not yet recorded a before-image for it).</summary>
    internal bool NeedsBeforeImage(int page) => !_frames[^1].Before.ContainsKey(page);

    /// <summary>Records, in the innermost frame, what the overlay held for <paramref name="page"/> before this
    /// frame's first write to it (<c>null</c> = it was absent). Call only when <see cref="NeedsBeforeImage"/>
    /// returned true.</summary>
    internal void RecordBeforeImage(int page, byte[]? priorOverlay) => _frames[^1].Before[page] = priorOverlay;

    /// <summary>Whether a rollback to an open frame would put an image of <paramref name="page"/> back into the
    /// overlay — some frame recorded one as the page's before-image — rather than only drop the page from it.</summary>
    internal bool RestoresImageOf(int page) => _frames.Any(f => f.Before.TryGetValue(page, out byte[]? image) && image is not null);

    /// <summary>Opens a savepoint over <paramref name="mark"/>, its channel as it stands; returns a handle for
    /// <see cref="MarkAt"/>, <see cref="TakeForRollbackTo"/> and <see cref="Release"/>.</summary>
    internal Savepoint Save(FrameMark mark)
    {
        _frames.Add(new Frame(mark));
        return new Savepoint(_frames.Count - 1);
    }

    /// <summary>What <paramref name="sp"/>'s frame recorded as it opened — <see cref="Savepoint"/> 0 the transaction's
    /// own, as it began.</summary>
    internal FrameMark MarkAt(Savepoint sp)
    {
        ValidateFrame(sp.Index);
        return _frames[sp.Index].Mark;
    }

    /// <summary>Collects the overlay before-images to restore for rolling back to <paramref name="sp"/> (newest
    /// first, so the oldest image wins for a page touched in several frames); the logical page count to restore is
    /// the savepoint's <see cref="FrameMark.PageCount"/>. Discards the frames above the savepoint and empties the
    /// savepoint's own frame, leaving it active for reuse. The caller applies the restore to the overlay.</summary>
    internal List<KeyValuePair<int, byte[]?>> TakeForRollbackTo(Savepoint sp)
    {
        ValidateFrame(sp.Index);
        var before = CollectNewestFirst(sp.Index);
        _frames.RemoveRange(sp.Index + 1, _frames.Count - sp.Index - 1);
        _frames[sp.Index].Before.Clear();
        return before;
    }

    /// <summary>Releases (merges) the innermost savepoint into its parent: the child's changes become part of the
    /// enclosing frame, so a later rollback of the parent still undoes them. Its before-images move down only for
    /// pages the parent hasn't already snapshotted (the parent's older image must win).</summary>
    internal void Release(Savepoint sp)
    {
        if (sp.Index != _frames.Count - 1)
            throw new InvalidOperationException("Only the innermost savepoint can be released.");
        if (sp.Index == 0)
            throw new InvalidOperationException("The transaction root is not a savepoint.");

        Frame child = _frames[^1];
        Frame parent = _frames[^2];
        foreach (var (page, image) in child.Before)
            parent.Before.TryAdd(page, image);
        _frames.RemoveAt(_frames.Count - 1);
    }

    private List<KeyValuePair<int, byte[]?>> CollectNewestFirst(int fromFrame)
    {
        var images = new List<KeyValuePair<int, byte[]?>>();
        for (int i = _frames.Count - 1; i >= fromFrame; i--)
            foreach (var kv in _frames[i].Before)
                images.Add(kv);
        return images;
    }

    private void ValidateFrame(int index)
    {
        if (index < 0 || index >= _frames.Count)
            throw new InvalidOperationException("The savepoint is not open in this transaction.");
    }
}
