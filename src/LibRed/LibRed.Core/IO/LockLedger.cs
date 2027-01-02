namespace LibRed.IO;

/// <summary>One lock one owner holds.</summary>
internal sealed class Hold(HeldLock @lock, bool locked)
{
    /// <summary>The lock: its region, its page and its shape.</summary>
    public HeldLock Lock { get; } = @lock;

    /// <summary>Whether an operating-system holder stands behind it (<see cref="JetUserRegistration"/>): false for a
    /// record with no lock of its own — a channel that is no Jet user, a page the allocator handed out, a page past the end
    /// of the committed file or with no committed image.</summary>
    public bool Locked { get; } = locked;

    // Its owner, null once it has been let go or detached; and its place in the owner's holds, the order taken. Under the
    // ledger's gate.
    internal LockOwner? Owner;
    internal LinkedListNode<Hold>? Node;

    // Whether it has been let go: its holder counted out once, never again. Under the ledger's gate.
    internal bool Released;
}

/// <summary>Something in a connection that holds locks, and lets them go together when it ends (locking.md §8.2): the
/// ledger's own (<see cref="LockLedger.Momentary"/>, <see cref="LockLedger.Rows"/>, <see cref="LockLedger.Statement"/>,
/// <see cref="LockLedger.Transaction"/>), each frame of the open transaction, a batch that waits to be written, a result
/// and the row it is on.</summary>
internal sealed class LockOwner
{
    // Its holds, the oldest first. Under the ledger's gate.
    internal readonly LinkedList<Hold> Holds = new();
}

/// <summary>Which of a connection's owners holds each of its locks: the one record of it. It sits over the
/// registration's lock calls (<see cref="JetUserRegistration.Lock"/>, <see cref="JetUserRegistration.Unlock"/>), which
/// count the holders of each operating-system lock; every holder counted there is a <see cref="Hold"/> here, under the
/// owner whose end lets it go. Moving a lock from one owner to another — a transaction's pages to the batch that waits
/// to be written, a statement's table bytes to the result it hands back — is one operation, and makes no lock call. A
/// hold is let go once.</summary>
/// <remarks>
/// <para>Three owners are touched off the connection's thread — a waiting batch's (the timer's thread, another
/// connection's), a result's and its row's (a result can be let go from another thread) — so every owner's holds are
/// under one gate. The gate is never held across a lock call, which sleeps through its retries: a hold is recorded after
/// its lock is taken. A hold is let go under the gate, its holder counted out with it: the registration's unlock never
/// waits.</para>
/// <para>Gates are taken in this order: <see cref="ConnectionLocks"/>' results, <see cref="BatchPublisher"/>'s waiting
/// gate, its flush gate, the ledger's, the registration's. Nothing but a caller's selection of holds and the
/// registration's unlock runs while the ledger's is held, and neither calls back.</para>
/// </remarks>
internal sealed class LockLedger(JetUserRegistration? user)
{
    private readonly Lock _gate = new();

#if DEBUG
    // Every hold that stands for an operating-system holder and has not been let go, in an owner or detached: what the
    // registration counts; and how many locks are being taken, counted by the registration and not yet recorded here
    // (AssertBalanced). Under the gate.
    private readonly HashSet<Hold> _live = [];
    private int _taking;
#endif

    /// <summary>Holds kept across one call and let go by its caller.</summary>
    public LockOwner Momentary { get; } = new();

    /// <summary>The rows the running statement is considering: a hold on each row's page — and a relocated row's on the
    /// page it was moved to — each on top of the hold of the frame that locked the page
    /// (<see cref="PageChannel.LockForRow"/>).</summary>
    public LockOwner Rows { get; } = new();

    /// <summary>The running statement's own locks: its table bytes and its long-value bytes.</summary>
    public LockOwner Statement { get; } = new();

    /// <summary>The locks a statement on its own has let go though its batch is still to be written, in the order it let
    /// them go: they wait for the batch, ahead of the bytes the statement holds to its end and of the pages it still
    /// holds (<see cref="PageChannel.LetGo"/>, locking.md §8.9).</summary>
    public LockOwner LetGoEarly { get; } = new();

    /// <summary>The open transaction's table locks and referenced keys' bytes, to its end.</summary>
    public LockOwner Transaction { get; } = new();

    /// <summary>Whether the connection is a registered Jet user, whose holds are operating-system locks.</summary>
    public bool HasUser => user is not null;

    /// <summary>Takes the lock for one more holder in the connection (<see cref="JetUserRegistration.Lock"/>) and records
    /// it under <paramref name="owner"/>, before <paramref name="before"/> — when that is still one of
    /// <paramref name="owner"/>'s holds — or else as its newest. With no registered user nothing is locked and the use is
    /// recorded all the same. <paramref name="newlyTaken"/> says whether the call took an operating-system lock — false
    /// when the connection held it already, and has only joined it.</summary>
    /// <returns>The hold; null when refused with no exception, nothing recorded. A refusal thrown records
    /// nothing.</returns>
    public Hold? Take(LockOwner owner, JetLockRegion region, int page, bool exclusive, JetLockPurpose purpose,
        out bool newlyTaken, string? table = null, Hold? before = null)
    {
#if DEBUG
        lock (_gate) _taking++;
#endif
        bool? took = null;
        Hold? hold = null;
        try
        {
            took = user is null ? false : user.Lock(region, page, exclusive, purpose, table);
        }
        finally
        {
            lock (_gate)
            {
#if DEBUG
                _taking--;
#endif
                if (took is not null)
                {
                    hold = new Hold(new(region, page, exclusive), locked: user is not null);
#if DEBUG
                    if (hold.Locked) _live.Add(hold);
#endif
                    Attach(hold, owner, before);
                }
            }
        }
        newlyTaken = took == true;
        return hold;
    }

    /// <summary>Records a use of the lock under <paramref name="owner"/> with no lock of its own.</summary>
    public Hold Record(LockOwner owner, JetLockRegion region, int page, bool exclusive)
    {
        var hold = new Hold(new(region, page, exclusive), locked: false);
        lock (_gate) Attach(hold, owner, before: null);
        return hold;
    }

    /// <summary>Lets go of <paramref name="hold"/>: out of its owner, if it still has one, and its lock let go for one
    /// holder.</summary>
    /// <exception cref="InvalidOperationException">The hold has been let go.</exception>
    public void Release(Hold hold)
    {
        lock (_gate) LetGo(hold);
    }

    /// <summary>Lets go of <paramref name="owner"/>'s newest hold of <paramref name="which"/>; false when it has
    /// none.</summary>
    public bool Release(LockOwner owner, HeldLock which)
    {
        lock (_gate)
        {
            if (Newest(owner, which) is not { } hold) return false;
            LetGo(hold);
            return true;
        }
    }

    /// <summary>Lets go of every hold of <paramref name="owner"/> that <paramref name="which"/> selects (all, without
    /// one), the newest first or the oldest first.</summary>
    public void ReleaseAll(LockOwner owner, bool newestFirst, Func<Hold, bool>? which = null)
    {
        lock (_gate) LetGoEach(Selected(owner, which, newestFirst));
    }

    /// <summary>Moves <paramref name="hold"/> to <paramref name="to"/>, before <paramref name="before"/> or else as its
    /// newest. No lock call.</summary>
    /// <exception cref="InvalidOperationException">The hold has been let go.</exception>
    public void Move(Hold hold, LockOwner to, Hold? before = null)
    {
        lock (_gate)
        {
            if (hold.Released) throw new InvalidOperationException("A lock let go cannot be held again.");
            DetachOne(hold);
            Attach(hold, to, before);
        }
    }

    /// <summary>Moves every hold of <paramref name="from"/> that <paramref name="which"/> selects to <paramref name="to"/>,
    /// as its newest, in the order <paramref name="from"/> took them. No lock call.</summary>
    public void MoveAll(LockOwner from, LockOwner to, Func<Hold, bool>? which = null)
    {
        lock (_gate)
            foreach (Hold hold in Selected(from, which, newestFirst: false))
            {
                DetachOne(hold);
                Attach(hold, to, before: null);
            }
    }

    /// <summary>Hands the holds a level took — <paramref name="owner"/>'s from its <paramref name="from"/>th on — over to
    /// <paramref name="to"/>, as its newest, one at a time from the newest: so that they lie there the other way round
    /// (measured, locking.md §8.9). No lock call.</summary>
    public void HandOver(LockOwner owner, int from, LockOwner to)
    {
        lock (_gate)
        {
            Hold[] level = [.. owner.Holds.Skip(from)];
            foreach (Hold hold in level) DetachOne(hold);
            for (int i = level.Length - 1; i >= 0; i--) Attach(level[i], to, before: null);
        }
    }

    /// <summary>Takes every hold of <paramref name="owner"/> that <paramref name="which"/> selects (all, without one) out of
    /// it, the oldest first, still locked: the caller lets them go (<see cref="Release(IReadOnlyList{Hold})"/>) or moves
    /// each (<see cref="Move"/>) once what it does in between is done.</summary>
    public Hold[] Detach(LockOwner owner, Func<Hold, bool>? which = null)
    {
        lock (_gate)
        {
            Hold[] holds = Selected(owner, which, newestFirst: false);
            foreach (Hold hold in holds) DetachOne(hold);
            return holds;
        }
    }

    /// <summary>Lets go of every one of <paramref name="holds"/>, in their order: one that fails to let go stops none of the
    /// others, and the first failure is thrown once all have been tried.</summary>
    public void Release(IReadOnlyList<Hold> holds)
    {
        lock (_gate) LetGoEach(holds);
    }

    /// <summary>The newest hold of <paramref name="which"/> that <paramref name="owner"/> has, or null.</summary>
    public Hold? Find(LockOwner owner, HeldLock which)
    {
        lock (_gate) return Newest(owner, which);
    }

    /// <summary>Whether <paramref name="owner"/> holds <paramref name="which"/>.</summary>
    public bool Holds(LockOwner owner, HeldLock which) => Find(owner, which) is not null;

    /// <summary>Whether <paramref name="owner"/> has a hold <paramref name="which"/> selects.</summary>
    public bool Any(LockOwner owner, Func<Hold, bool> which)
    {
        lock (_gate) return owner.Holds.Any(which);
    }

    /// <summary>How many holds <paramref name="owner"/> has.</summary>
    public int Count(LockOwner owner)
    {
        lock (_gate) return owner.Holds.Count;
    }

    /// <summary>The locks <paramref name="owner"/> holds, the oldest first, from its <paramref name="from"/>th on.</summary>
    public HeldLock[] Snapshot(LockOwner owner, int from = 0)
    {
        lock (_gate) return [.. owner.Holds.Skip(from).Select(h => h.Lock)];
    }

    /// <summary>Checks, in a debug build, that the registration counts exactly the holders the ledger has of each lock: no
    /// lock held for an owner that has gone, none let go under an owner that still has it.</summary>
    [System.Diagnostics.Conditional("DEBUG")]
    public void AssertBalanced()
    {
        if (user is null) return;
#if DEBUG
        lock (_gate)
        {
            if (_taking > 0) return;   // a lock counted by the registration, still to be recorded here
            var counted = _live.GroupBy(h => h.Lock).ToDictionary(g => g.Key, g => g.Count());
            (HeldLock Lock, int Holders)[] registered = user.HolderCounts();
            foreach ((HeldLock held, int holders) in registered)
                System.Diagnostics.Debug.Assert(counted.GetValueOrDefault(held) == holders,
                    $"The registration counts {holders} holders of {held}; the ledger has {counted.GetValueOrDefault(held)}.");
            foreach ((HeldLock held, int holds) in counted)
                System.Diagnostics.Debug.Assert(registered.Any(h => h.Lock == held),
                    $"The ledger has {holds} holds of {held}, which the registration does not count.");
        }
#endif
    }

    // Under the gate.
    private static Hold? Newest(LockOwner owner, HeldLock which)
    {
        for (LinkedListNode<Hold>? node = owner.Holds.Last; node is not null; node = node.Previous)
            if (node.Value.Lock == which) return node.Value;
        return null;
    }

    private static Hold[] Selected(LockOwner owner, Func<Hold, bool>? which, bool newestFirst)
    {
        IEnumerable<Hold> holds = newestFirst ? owner.Holds.Reverse() : owner.Holds;
        return [.. which is null ? holds : holds.Where(which)];
    }

    // A hold given a place before another goes before it only while that one is still the owner's: a result let go
    // meanwhile, say, has the hold appended, and lets it go with the rest.
    private static void Attach(Hold hold, LockOwner owner, Hold? before)
    {
        hold.Owner = owner;
        hold.Node = before?.Owner == owner && before.Node is { } next
            ? owner.Holds.AddBefore(next, hold)
            : owner.Holds.AddLast(hold);
    }

    private static void DetachOne(Hold hold)
    {
        if (hold.Owner is { } owner && hold.Node is { } node) owner.Holds.Remove(node);
        hold.Owner = null;
        hold.Node = null;
    }

    // Under the gate: each hold let go though another fails to, the first failure thrown after.
    private void LetGoEach(IReadOnlyList<Hold> holds)
    {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? first = null;
        foreach (Hold hold in holds)
        {
            try { LetGo(hold); }
            catch (Exception failure) { first ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure); }
        }
        first?.Throw();
    }

    // Under the gate: the registration's unlock never waits.
    private void LetGo(Hold hold)
    {
        if (hold.Released) throw new InvalidOperationException("A lock let go cannot be let go again.");
        DetachOne(hold);
        hold.Released = true;
#if DEBUG
        _live.Remove(hold);
#endif
        if (hold.Locked) user!.Unlock(hold.Lock.Region, hold.Lock.Page, hold.Lock.Exclusive);
    }
}
