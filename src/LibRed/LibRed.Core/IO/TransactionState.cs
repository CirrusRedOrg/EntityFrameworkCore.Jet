namespace LibRed.IO;

/// <summary>How a page's write lock is left to the transaction's commit (<see cref="PageChannel.LockAtCommit"/>).</summary>
internal enum CommitLock
{
    /// <summary>Locked as it is written.</summary>
    None,
    /// <summary>A definition page a design change writes: locked as the transaction commits, as any written page.</summary>
    Design,
    /// <summary>A system table's definition page written only for its counts: locked at commit, tried once.</summary>
    Counts,
}

/// <summary>What the open transaction has of one page.</summary>
internal sealed class PageRecord(int page)
{
    public readonly int Page = page;

    /// <summary>The transaction's image of the page — what it wrote, or the committed image of a page it holds on its way
    /// down an index — or null for a page it has joined and not written.</summary>
    public byte[]? Image;

    /// <summary>A higher layer's parse of <see cref="Image"/>, private to the transaction as the bytes are.</summary>
    public object? Parsed;

    /// <summary>Whether the page has joined the transaction: locked for it, or noted with no lock of its own
    /// (<see cref="Hold"/>), and the committed image its change derives from read (<see cref="Derived"/>).</summary>
    public bool Joined => Hold is not null;

    /// <summary>The committed image the transaction's change derives from, read as the page joined — under the page's
    /// lock when it has one; null for a page past the end of the committed file. At commit it must still be the file's,
    /// or another user's change would be lost.</summary>
    public byte[]? Derived;

    /// <summary>The frame's hold of the page's write lock — a record with no lock of its own where it has none — while
    /// the page is joined.</summary>
    public Hold? Hold;

    /// <summary>The image the transaction published ahead of its commit and let the page go after: the overlay's image
    /// derives from it, not from the file.</summary>
    public byte[]? PublishedEarly;

    /// <summary>Whether the transaction has changed the page — its commit writes it, though a later write put it back as
    /// committed (locking.md §8.4).</summary>
    public bool Changed;

    /// <summary>The last thing the transaction's writes did to the page's rows (<see cref="BatchPublisher.RowChange"/>):
    /// 1 gained one, −1 lost one, 0 neither yet.</summary>
    public int RowChange;

    /// <summary>How the page's lock is left to the commit.</summary>
    public CommitLock AtCommit;

    /// <summary>Whether the record says nothing: no image, not joined, nothing published, nothing left to the
    /// commit.</summary>
    public bool IsEmpty => Image is null && !Joined && PublishedEarly is null && AtCommit == CommitLock.None && !Changed;
}

/// <summary>Everything the open transaction of a <see cref="PageChannel"/> has: its pages (<see cref="PageRecord"/>), its
/// frames' lock owners, and what its commit writes besides. One per channel, reused; <see cref="Reset"/> is the one place
/// a transaction's state is dropped.</summary>
internal sealed class TransactionState
{
    private readonly Dictionary<int, PageRecord> _records = [];
    private readonly List<LockOwner> _frames = [];

    /// <summary>The open transaction's frames, or null with none open.</summary>
    public Transaction? Active;

    /// <summary>The logical page count: the committed pages and those the transaction has written past them.</summary>
    public int PageCount;

    /// <summary>Whether the transaction has changed the schema.</summary>
    public bool SchemaDirty;

    /// <summary>The format version the transaction has raised the file to (<see cref="PageChannel.RaiseFormatVersion"/>),
    /// which a rollback of it keeps; 0 with none.</summary>
    public byte FormatRaisedTo;

    /// <summary>How many of <see cref="Releasing"/> the statement had staged when it last looked at the global maps for
    /// them (<see cref="PageChannel.LookForGivenBack"/>).</summary>
    public int LookedFor;

    /// <summary>The global free map's holder page as the transaction last had it when its change to it was found to be
    /// more than pages taken, with the committed image it was compared with: not to be published ahead of the commit
    /// while the transaction still has both.</summary>
    public (int Page, byte[] Baseline, byte[] Image)? MapsHeldBack;

    /// <summary>The pages the transaction has changed, in the order first changed (a savepoint's
    /// <see cref="FrameMark.ChangedCount"/>).</summary>
    public readonly List<int> Changed = [];

    /// <summary>The pages whose locks are left to the commit (<see cref="PageRecord.AtCommit"/>), in the order first left
    /// so.</summary>
    public readonly List<int> AtCommitOrder = [];

    /// <summary>The pages the transaction freed, held until it commits: to the session's close, or to its next look at the
    /// maps (<c>AtLook</c>), given back in the commit's own batch when freed by a statement on its own (<c>Own</c>).</summary>
    public readonly List<(int Page, bool AtLook, bool Own)> Releasing = [];

    /// <summary>What the transaction's writes depend on being true of rows it did not write, checked again at commit
    /// (<see cref="PageChannel.DependOn"/>); a condition under a key is held once.</summary>
    public readonly List<(Func<bool> StillHolds, string Violation, object? Key)> Dependencies = [];
    public readonly HashSet<object> DependencyKeys = [];

    /// <summary>The rows whose counting is written as a lone statement ends or the transaction commits
    /// (<see cref="PageChannel.CountAtStatementEnd"/>), in the order they went; and how many of them, from the first, the
    /// statement had finished with when it last said so.</summary>
    public readonly List<(int Page, HashSet<int> Row, PageChannel.StatementCount Count)> Counts = [];
    public int CountsStanding;

    /// <summary>Usage-map records the transaction retired, whose bytes ACE takes back only when it commits.</summary>
    public readonly List<(int Page, int Row)> ReclaimAtCommit = [];

    /// <summary>The record of <paramref name="page"/>, or null when the transaction has none.</summary>
    public PageRecord? Find(int page) => _records.GetValueOrDefault(page);

    /// <summary>The record of <paramref name="page"/>, made when the transaction has none.</summary>
    public PageRecord Get(int page)
    {
        if (!_records.TryGetValue(page, out PageRecord? record)) _records[page] = record = new PageRecord(page);
        return record;
    }

    /// <summary>Forgets <paramref name="record"/> once it says nothing.</summary>
    public void DropIfEmpty(PageRecord record)
    {
        if (record.IsEmpty) _records.Remove(record.Page);
    }

    /// <summary>Every record, in the dictionary's order: the order the pages first had one, until a record is
    /// dropped.</summary>
    public IEnumerable<PageRecord> Records => _records.Values;

    /// <summary>The pages the transaction has an image of, ascending.</summary>
    public int[] ImagedPagesSorted()
    {
        int[] pages = [.. _records.Values.Where(r => r.Image is not null).Select(r => r.Page)];
        Array.Sort(pages);
        return pages;
    }

    /// <summary>The lock owner of each open frame, the transaction's own first: index = <see cref="Savepoint.Index"/>.</summary>
    public IReadOnlyList<LockOwner> Frames => _frames;

    /// <summary>The innermost frame's lock owner: the frame whose rollback lets go of the page locks taken now.</summary>
    public LockOwner Frame => _frames[^1];

    /// <summary>Opens the transaction: its frames, its logical page count.</summary>
    public void Begin(Transaction transaction, int pageCount)
    {
        System.Diagnostics.Debug.Assert(Active is null && _frames.Count == 0, "A transaction is begun on one not reset.");
        Active = transaction;
        PageCount = pageCount;
        _frames.Add(new LockOwner());
    }

    /// <summary>Opens a savepoint's frame.</summary>
    public void PushFrame() => _frames.Add(new LockOwner());

    /// <summary>Drops the frames above <paramref name="index"/>, which stays open; their holds are the caller's, taken out
    /// first.</summary>
    public void DropFramesAbove(int index)
    {
        AssertNoHolds(_frames.Skip(index + 1));
        _frames.RemoveRange(index + 1, _frames.Count - index - 1);
    }

    /// <summary>Closes the innermost frame, whose holds the caller has moved to its parent.</summary>
    public void PopFrame()
    {
        AssertNoHolds([_frames[^1]]);
        _frames.RemoveAt(_frames.Count - 1);
    }

    /// <summary>Drops everything of the transaction: no transaction is open after it.</summary>
    public void Reset()
    {
        AssertNoHolds(_frames);
        Active = null;
        PageCount = 0;
        SchemaDirty = false;
        FormatRaisedTo = 0;
        LookedFor = 0;
        MapsHeldBack = null;
        _records.Clear();
        _frames.Clear();
        Changed.Clear();
        AtCommitOrder.Clear();
        Releasing.Clear();
        Dependencies.Clear();
        DependencyKeys.Clear();
        Counts.Clear();
        CountsStanding = 0;
        ReclaimAtCommit.Clear();
    }

    // A frame dropped with a hold in it would leave a lock held with nothing to let it go.
    private static void AssertNoHolds(IEnumerable<LockOwner> frames)
    {
        foreach (LockOwner frame in frames)
            System.Diagnostics.Debug.Assert(frame.Holds.Count == 0, "A transaction frame is dropped with a lock still in it.");
    }
}
