using System.Buffers.Binary;

namespace LibRed.IO;

/// <summary>The TDEF counters a channel's open transaction keeps through a rollback, of the transaction or to a
/// savepoint — by page and offset, the last value written — which the rollback writes back over the restored page
/// (<see cref="PageChannel.KeepThroughRollback"/>). ACE never reissues an id it has drawn, whether the insert that drew
/// it commits, fails or is rolled back, and keeps MSysObjects' and MSysACEs' row and index counts through any rollback;
/// a statement that fails keeps every table's counts as it left them, where a ROLLBACK takes an ordinary table's back
/// (failed only) (measured). One per <see cref="PageChannel"/> (<see cref="PageChannel.Counters"/>), owned by the
/// channel's own thread, as the overlay is.</summary>
/// <remarks>Each counter's baseline is the committed value the transaction started from: the transaction's rollback
/// writes back its change on top of what is committed then, which another handle may have moved on — and nothing for a
/// table the transaction created (no baseline). A counter only a failure keeps is pending from when it is written until
/// a statement accepts it (<see cref="Accept"/>); a key can be both kept, with the value last accepted, and pending,
/// with one written since.</remarks>
internal sealed class TdefCounters
{
    // The counters kept, with the baseline, the value last written or accepted, and whether only a failure keeps it.
    private readonly Dictionary<(int Page, int Offset), (int? Baseline, int Value, bool FailedOnly)> _kept = [];
    // The counters only a failure keeps written since a statement last accepted them (Accept).
    private readonly Dictionary<(int Page, int Offset), (int? Baseline, int Value)> _pending = [];

    /// <summary>The baseline already noted for the counter at <paramref name="offset"/> of page <paramref name="page"/>,
    /// kept or pending; false when the transaction has noted none for it.</summary>
    internal bool TryGetBaseline(int page, int offset, out int? baseline)
    {
        if (_kept.TryGetValue((page, offset), out var kept))
        {
            baseline = kept.Baseline;
            return true;
        }
        if (_pending.TryGetValue((page, offset), out var pending))
        {
            baseline = pending.Baseline;
            return true;
        }
        baseline = null;
        return false;
    }

    /// <summary>Notes <paramref name="value"/> as the counter at <paramref name="offset"/> of page
    /// <paramref name="page"/>, from <paramref name="baseline"/>: kept through every rollback, or with
    /// <paramref name="failedOnly"/> pending until <see cref="Accept"/>.</summary>
    internal void Note(int page, int offset, int? baseline, int value, bool failedOnly)
    {
        if (failedOnly) _pending[(page, offset)] = (baseline, value);
        else _kept[(page, offset)] = (baseline, value, false);
    }

    /// <summary>Accepts the counters written since the last acceptance: a row the statement has finished with, or
    /// the counting ACE does for a row it refuses at an index, which a failure of the statement later on then leaves
    /// standing — where a row refused before that, by a CHECK say, has its counting taken back (measured).</summary>
    internal void Accept()
    {
        foreach (((int page, int offset), (int? baseline, int value)) in _pending)
            _kept[(page, offset)] = (baseline, value, true);
        _pending.Clear();
    }

    /// <summary>Forgets the counters written since the last acceptance: the row they counted is one the statement was
    /// refused at, whose counting a failure does not keep.</summary>
    internal void Refuse() => _pending.Clear();

    // What a ROLLBACK kept of MSysObjects' and MSysACEs' counts and has not written: by page and offset, how far the
    // counter is to move when the page is next written (Carry). The session's, not a transaction's.
    private readonly Dictionary<(int Page, int Offset), int> _carried = [];

    /// <summary>Forgets every counter: the transaction they were noted in has ended. What is carried stays.</summary>
    internal void Clear()
    {
        _kept.Clear();
        _pending.Clear();
    }

    /// <summary>Leaves a count a <c>ROLLBACK</c> keeps to the session's next write of <paramref name="page"/>, which
    /// moves the counter at <paramref name="offset"/> by <paramref name="change"/> more: ACE's <c>ROLLBACK</c> of a
    /// design change writes nothing, and the counts of MSysObjects and MSysACEs it keeps go with the next batch that
    /// writes each page — a statement's, a <c>COMMIT</c>'s or the close's — those of several rollbacks together
    /// (measured, locking.md §7.4).</summary>
    internal void Carry(int page, int offset, int change) =>
        _carried[(page, offset)] = unchecked(_carried.GetValueOrDefault((page, offset)) + change);

    /// <summary><paramref name="image"/>, a batch's image of <paramref name="page"/>, with the counts carried to the
    /// page's next write (<see cref="Carry"/>) added; <paramref name="image"/> itself when none is.</summary>
    internal byte[] WithCarried(int page, byte[] image)
    {
        byte[]? counted = null;
        foreach (((int carried, int offset), int change) in _carried)
        {
            if (carried != page) continue;
            counted ??= (byte[])image.Clone();
            BinaryPrimitives.WriteInt32LittleEndian(counted.AsSpan(offset), unchecked(
                BinaryPrimitives.ReadInt32LittleEndian(counted.AsSpan(offset)) + change));
        }
        return counted ?? image;
    }

    /// <summary>A batch has taken <paramref name="page"/> with what was carried to it: nothing is carried to it now.</summary>
    internal void CarriedWritten(int page)
    {
        foreach ((int Page, int Offset) key in _carried.Keys.Where(k => k.Page == page).ToArray()) _carried.Remove(key);
    }

    /// <summary>The pages counters are noted on — the transaction's tables' definition pages — kept ones first.</summary>
    internal int[] Pages() => [.. _kept.Keys.Concat(_pending.Keys).Select(k => k.Page).Distinct()];

    /// <summary>The offsets on <paramref name="page"/> of the counters noted there, kept ones first.</summary>
    internal IEnumerable<int> Offsets(int page) =>
        _kept.Keys.Concat(_pending.Keys).Where(k => k.Page == page).Select(k => k.Offset).Distinct();

    /// <summary>The offsets on <paramref name="page"/> of the counters every rollback keeps.</summary>
    internal IEnumerable<int> KeptThroughEveryRollback(int page)
    {
        foreach (((int counter, int offset), (_, _, bool failedOnly)) in _kept)
            if (counter == page && !failedOnly) yield return offset;
    }

    /// <summary>Notes that <paramref name="page"/> has been published with the counters every rollback keeps on it:
    /// those are the file's now, with nothing left of them for a rollback to write.</summary>
    internal void Published(int page)
    {
        foreach (((int counted, int offset), (_, int value, bool failedOnly)) in _kept.ToArray())
            if (counted == page && !failedOnly) _kept[(counted, offset)] = (value, value, false);
    }

    /// <summary>Moves each counter noted on <paramref name="page"/> — kept, then pending — by as far as another user has
    /// moved it from <paramref name="published"/>, what the transaction published of the page ahead of COMMIT, to
    /// <paramref name="committed"/>, the page as the file has it now: each stays the transaction's change on top of what
    /// is committed.</summary>
    internal void Move(int page, byte[] published, byte[] committed)
    {
        foreach ((int counted, int offset) in _kept.Keys.Where(k => k.Page == page).ToArray())
        {
            int moved = CounterMove(offset, published, committed);
            (int? baseline, int value, bool failedOnly) = _kept[(counted, offset)];
            _kept[(counted, offset)] = (baseline + moved, unchecked(value + moved), failedOnly);
        }
        foreach ((int counted, int offset) in _pending.Keys.Where(k => k.Page == page).ToArray())
        {
            int moved = CounterMove(offset, published, committed);
            (int? baseline, int value) = _pending[(counted, offset)];
            _pending[(counted, offset)] = (baseline + moved, unchecked(value + moved));
        }
    }

    /// <summary>The counters a rollback writes back, with <paramref name="only"/> only those only a failure keeps
    /// (true) or only those every rollback keeps (false), each as its page, offset, baseline and value. Enumerating it
    /// forgets the pending counters first, and — for a rollback no statement's failure caused
    /// (<paramref name="failed"/> false) — each counter only a failure keeps as it is reached, which no later rollback
    /// then writes back either.</summary>
    internal IEnumerable<(int Page, int Offset, int? Baseline, int Value)> ToRestore(bool failed, bool? only)
    {
        _pending.Clear();
        foreach (((int page, int offset), (int? baseline, int value, bool failedOnly)) in _kept.ToArray())
        {
            if (failedOnly && !failed)
            {
                _kept.Remove((page, offset));
                continue;
            }
            if (only is { } kind && failedOnly != kind) continue;
            yield return (page, offset, baseline, value);
        }
    }

    /// <summary><paramref name="image"/> — the transaction's image of TDEF page <paramref name="page"/>, derived from
    /// <paramref name="published"/>, what it published of it ahead of COMMIT — put on top of
    /// <paramref name="committed"/>, the page as the file has it now: each counter noted there as its change added to
    /// the file's value, every other byte the transaction has left as published as the file has it.</summary>
    internal byte[] Rebased(int page, ReadOnlySpan<byte> image, byte[] published, byte[] committed)
    {
        byte[] rebased = image[..published.Length].ToArray();
        for (int i = 0; i < rebased.Length; i++)
            if (rebased[i] == published[i]) rebased[i] = committed[i];
        foreach (int offset in Offsets(page))
            BinaryPrimitives.WriteInt32LittleEndian(rebased.AsSpan(offset), unchecked(
                BinaryPrimitives.ReadInt32LittleEndian(image[offset..]) + CounterMove(offset, published, committed)));
        return rebased;
    }

    /// <summary>How far another user has moved the counter at <paramref name="offset"/> from the image the transaction
    /// published to the page as the file has it now.</summary>
    private static int CounterMove(int offset, byte[] published, byte[] committed) => unchecked(
        BinaryPrimitives.ReadInt32LittleEndian(committed.AsSpan(offset)) - BinaryPrimitives.ReadInt32LittleEndian(published.AsSpan(offset)));
}
