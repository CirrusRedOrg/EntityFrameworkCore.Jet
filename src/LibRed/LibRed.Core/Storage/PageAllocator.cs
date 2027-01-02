using LibRed.Formats;
using LibRed.IO;
using LibRed.Pages;
using System.Numerics;

namespace LibRed.Storage;

/// <summary>
/// Allocates database pages the way Access does: through the **global free-pages map**, the usage-map record
/// page 0 names at <c>0x18</c> (an inline or reference map where a set bit marks a free page). Allocation takes a
/// free page, clears its bit (so it is no longer free), and returns it — reusing freed pages rather than always
/// growing the file. Shared reservations and owner-private groups select eligible pages; the file grows
/// when that selection cannot find a reusable page or group.
/// </summary>
/// <remarks>
/// Pages set in the **global released-pages map** (named at <c>0x1C</c>) are never allocated, as ACE never
/// allocates them: they were released by a session that has not yet merged them back into the free map. Both
/// maps are located only through their page-0 pointers, row included — page 1 rows 0 and 1 where ACE creates
/// them, but ACE follows the pointers wherever they lead (docs/format/page-05-usage-maps.md §9.1).
/// Freed pages take one of two routes, as ACE's do (<see cref="Release"/>): to the free map the next time the session
/// looks at the maps with no other user connected (<see cref="Look"/>), or held until <see cref="ReturnReleasedPages"/>
/// runs when the handle closes — and puts them in the free map, or, with another user connected, in the released map.
/// </remarks>
internal sealed class PageAllocator
{
    private readonly PageChannel _channel;
    private int _reservationStart;
    private uint _reservationBits;
    private int _bitmapSlot;
    private Dictionary<(int Row, int Page), int> _owners = [];
    private Dictionary<(int Row, int Page), (int Start, byte Bits)> _groups = [];
    private Dictionary<(int Row, int Page), int> _otherGroups = [];
    private Dictionary<(int Row, int Page), (int Page, int Held)> _dataGroups = [];
    // The pages the open transaction has taken out of the global free map in a publication of its own ahead of COMMIT
    // (PageChannel's early publication of the maps, locking.md §8.3), in the order published: their bits are clear in the
    // committed map because of this session, not another user. A rollback gives back those its undone writes had taken.
    private readonly List<int> _takenEarly = [];
    // The pages this session is to set in the global free map the next time it looks at the maps (Look): those the
    // undone writes of a rollback had taken, and a chain's a committed statement gave back that could not go at once.
    // Clear in the free map and in no table's map: nothing uses them, and a look that is refused leaves them here.
    private readonly List<int> _pending = [];
    // Whether pages have been given back — pending above, or held to close (PageChannel.ReleaseAtClose) — since the
    // session last looked at the maps.
    private bool _lookDue;
    // The pages single-page long values have taken, in the order taken (TookForSingleValue): a failed statement's go
    // back into the reservation (RollBackTo).
    private readonly List<int> _singleValuePages = [];

    /// <summary>Session allocation state captured with a transaction or savepoint's page images. <c>TakenEarly</c> is
    /// how many pages the transaction had taken in an early publication then, and <c>SingleValuePages</c> how many
    /// pages single-page long values had taken by then.</summary>
    internal sealed record AllocationState(int Start, uint Bits, int BitmapSlot, Dictionary<(int Row, int Page), int> Owners,
        Dictionary<(int Row, int Page), (int Start, byte Bits)> Groups, Dictionary<(int Row, int Page), int> OtherGroups,
        Dictionary<(int Row, int Page), (int Page, int Held)> DataGroups, int TakenEarly, int SingleValuePages);

    internal AllocationState State =>
        new(_reservationStart, _reservationBits, _bitmapSlot, new(_owners), new(_groups), new(_otherGroups), new(_dataGroups),
            _takenEarly.Count, _singleValuePages.Count);

    /// <summary>Notes that <paramref name="page"/>, just allocated, holds a single-page long value (see
    /// <see cref="RollBackTo"/>).</summary>
    internal void TookForSingleValue(int page) => _singleValuePages.Add(page);

    /// <summary>
    /// Rolls the session's allocation back to <paramref name="state"/>, as ACE rolls back a transaction: all of it
    /// but the shared reservation, which a rollback does not give back. The pages the undone writes took from the
    /// reservation are not taken again and not given back here: ACE's rollback locks and writes nothing, and gives them
    /// to the global free map the next time the session looks at the maps (<see cref="Look"/>) — so they wait in
    /// <see cref="_pending"/> — and what the reservation still holds stays held, its bits clear (measured).
    /// A statement that <paramref name="failed"/> is the exception for the pages its single-page long values took from
    /// the reservation: those go back into it, and the session's next request takes them again — where a chained
    /// value's pages, a ROLLBACK's and a row's stay taken (measured).
    /// Called once the undone writes are discarded, so the global map is again the one
    /// <paramref name="state"/> was taken with — but for the pages taken since in an early publication (see
    /// <see cref="TakenEarly"/>), which are clear in it because this session took them: those the reservation and the
    /// groups still hold stay held, and the rest, taken for the undone writes, wait with the others.
    /// </summary>
    internal void RollBackTo(AllocationState state, bool failed)
    {
        int start = _reservationStart;
        uint bits = _reservationBits, before = state.Start == start ? state.Bits : 0;
        HashSet<int> takenEarly = [.. _takenEarly.Skip(state.TakenEarly)];
        _takenEarly.RemoveRange(state.TakenEarly, _takenEarly.Count - state.TakenEarly);
        // Locked, where it writes them, by LockGlobalMapsFor before the rollback began.
        (MapRecord free, MapRecord released) = ReadGlobalMaps(claim: false);
        // The reservation stays, unless it lies in pages the restored map has no bit for: then it came with map growth
        // the rollback undid, and goes with it.
        if (Enumerable.Range(0, 32).Any(bit => (bits & 1u << bit) != 0 && FreeBit(start + bit, free) is null))
            (start, bits, before) = (state.Start, state.Bits, state.Bits);
        int noted = Math.Min(state.SingleValuePages, _singleValuePages.Count);
        if (failed)
            foreach (int page in _singleValuePages.Skip(noted))
                if (page >= start && page < start + 32) bits |= 1u << (page - start);
        _singleValuePages.RemoveRange(noted, _singleValuePages.Count - noted);
        _reservationStart = start;
        _reservationBits = bits;
        _bitmapSlot = state.BitmapSlot;
        _owners = new(state.Owners);
        _groups = new(state.Groups);
        _otherGroups = new(state.OtherGroups);
        _dataGroups = new(state.DataGroups);

        // What the undone writes took — from the reservation they started with, and of the pages taken early those the
        // reservation and the groups no longer hold — waits for the session's next look at the maps (Look), which
        // gives it to the free map; a close beside another user puts it in the released map (measured). What the
        // reservation holds that the restored map shows free is reserved again.
        // A page waiting from a rollback before this one that the restored map shows free was taken from a reservation
        // this rollback has undone the taking of: it is free already, and waits for nothing.
        _pending.RemoveAll(page => FreeBit(page, free) == true);
        uint taken = state.Start == start ? state.Bits & ~bits : state.Bits;
        for (int bit = 0; bit < 32; bit++)
        {
            if ((taken & 1u << bit) == 0) continue;
            GiveBackAtLook(state.Start + bit);
            takenEarly.Remove(state.Start + bit);
        }
        foreach (int page in takenEarly.Order().Where(page => !Reserved(page) && !_groups.Values.Any(g => LowestHeld(g, page) == page)))
            GiveBackAtLook(page);
        for (int bit = 0; bit < 32; bit++)
        {
            if ((bits & ~before & 1u << bit) == 0) continue;
            // Unless another handle has committed the page meanwhile: the reservation lets it go. A page this session
            // took early is clear because it took it, and stays reserved.
            if (FreeBit(start + bit, free) == true) WriteMapBit(free, free, released, start + bit, set: false);
            else if (!takenEarly.Contains(start + bit)) _reservationBits &= ~(1u << bit);
        }
    }

    /// <summary>Records <paramref name="pages"/> as taken out of the global free map by a publication of the open
    /// transaction's ahead of its COMMIT (<see cref="RollBackTo"/>); <c>null</c> forgets every page so recorded, once
    /// the transaction has committed or rolled back and the pages are the committed file's.</summary>
    internal void TakenEarly(IEnumerable<int>? pages)
    {
        if (pages is null) _takenEarly.Clear();
        else _takenEarly.AddRange(pages);
    }

    /// <summary>Locks the global maps' holder pages ahead of a rollback to <paramref name="state"/> that will change
    /// them — one that reserves pages again (<see cref="RollBackTo"/>): the shared reservation holds pages
    /// <paramref name="state"/>'s did not, taken in the undone writes and in no early publication, so that the maps as
    /// restored show them free — while the transaction is still open to hold them (<see cref="ReadGlobalMaps"/>). Any
    /// other rollback locks nothing, as ACE's locks nothing (measured). The rollback reads the maps
    /// only after this, so a lock taken after another user committed only drops the cache. Refused past ACE's retries,
    /// it is left to each write of the rollback to wait for the page as it comes, as a write outside a transaction does.</summary>
    internal void LockGlobalMapsFor(AllocationState state)
    {
        uint added = _reservationBits & ~(state.Start == _reservationStart ? state.Bits : 0);
        for (int i = state.TakenEarly; i < _takenEarly.Count; i++)
            if (_takenEarly[i] >= _reservationStart && _takenEarly[i] < _reservationStart + 32)
                added &= ~(1u << (_takenEarly[i] - _reservationStart));
        if (added == 0) return;
        try { ReadGlobalMaps(claim: true); }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException) { }   // the rollback meets it
    }

    internal PageAllocator(PageChannel channel) => _channel = channel;

    /// <summary>
    /// Allocates a fresh page by growing the file by one page, returning its number. Jet also
    /// recycles freed pages via usage maps; appending at the end is always valid since the page
    /// count is simply the file length divided by the page size.
    /// </summary>
    internal int Append()
    {
        if (_channel.IsReadOnly)
            throw new InvalidOperationException("This channel was opened read-only.");

        int pageNumber = _channel.PageCount;
        _channel.WritePage(pageNumber, new byte[_channel.PageSize]);
        return pageNumber;
    }

    /// <summary>One of the two global map records, as read through its page-0 pointer.</summary>
    /// <remarks><paramref name="Page"/> is the channel's shared copy; a writer copies it before changing any.</remarks>
    private sealed record MapRecord(string Name, int PageNumber, int Row, PageBuffer Page, DataPage.RowSlot Slot)
    {
        public ReadOnlySpan<byte> Record => Page.Slice(Slot.Offset, Slot.Length);
        public UsageMapType Type => UsageMap.RecordType(Record);
    }

    // rangeStart: for a usage map's new bitmap page, the first page of the range it covers. With the shared reservation
    // empty, such a page takes the lowest page not in use from there on — free, or held by an owner's group; a free
    // one opens the reservation round it as any other does (measured).
    public int Allocate((int Row, int Page)? owner = null, int previousPage = -1, (int Row, int Page)? data = null,
        bool leaf = false, bool materialize = true, int? rangeStart = null)
    {
        // A page from the shared reservation changes no map, and ACE locks page 1 only when it reserves a new run
        // (locking.md §6.2): only an allocation that may change the maps — every other — locks their page first.
        bool fromReservation = _reservationBits != 0
            && !(data is not null && leaf && owner is { } leafOwner && _groups.ContainsKey(leafOwner));
        (MapRecord free, MapRecord released) = ReadGlobalMaps(claim: !fromReservation);
        // The free-pages map's page is let go as the allocation that locked it ends, as ACE lets page 1 go (locking.md
        // §8.9): nothing else is let go before this returns, so its place among the locks let go is taken here. The
        // released-pages map's, where it is another page, keeps its place (measured).
        if (!fromReservation) _channel.LetGo(free.PageNumber);
        (int Page, int Held) dataGroup = data is { } dataOwner
            ? (_owners.TryGetValue(dataOwner, out int dataPage) ? dataPage & ~7 : -1,
                _groups.TryGetValue(dataOwner, out var dataHeld) ? dataHeld.Start : -1)
            : (-1, -1);
        bool dataMoved = false, dataTookGroup = false;
        if (owner is { } indexOwner && data is not null)
        {
            if (_dataGroups.TryGetValue(indexOwner, out var seen))
                (dataMoved, dataTookGroup) = (seen.Page != dataGroup.Page, seen.Held != dataGroup.Held);
            _dataGroups[indexOwner] = dataGroup;
        }

        // An index works two groups, as ACE does (page-05-usage-maps.md). When the table's data has moved to another
        // group since the index's previous page, a leaf takes the lowest page of both not in use; otherwise it takes
        // the other group's lowest free page, or a fresh group's, and a node page takes the current group's, then the
        // other's. The shared reservation comes first, except that when the data took a new group of its own, a leaf
        // counts reserved pages too and leaves for the other group ahead of it. The group left returns its held pages,
        // to the shared reservation where it covers them, and becomes the other one.
        if (data is not null && owner is { } index && _groups.TryGetValue(index, out var current)
            && (leaf && dataTookGroup || _reservationBits == 0))
        {
            int other = _otherGroups.GetValueOrDefault(index, -1);
            int lowestOther = -1;
            for (int page = other; other >= 0 && page < other + 8 && lowestOther < 0; page++)
                if (IsFree(page, free, released) || leaf && dataTookGroup && Reserved(page)) lowestOther = page;
            int lowestCurrent = LowestHeld(current);
            bool keep = leaf
                ? dataMoved && lowestCurrent >= 0 && (lowestOther < 0 || lowestCurrent < lowestOther)
                : lowestCurrent >= 0 || lowestOther < 0;
            if (!keep && (lowestOther >= 0 || _reservationBits == 0))
            {
                ReturnGroup(current, toReservation: true);
                _groups.Remove(index);
                _otherGroups[index] = current.Start;
                (free, released) = ReadGlobalMaps();
                _channel.LetGo(free.PageNumber);
                if (Reserved(lowestOther))
                {
                    _groups[index] = (lowestOther & ~7, 0);
                    return TakeReserved(lowestOther, free, released, owner);
                }
                if (lowestOther >= 0) return TakePage(lowestOther, free, released, owner, reserve: false);
                _owners[index] = -1; // a fresh group: nothing to continue in, here or after growing the map
            }
        }

        if (_reservationBits != 0)
            return TakeReserved(_reservationStart + BitOperations.TrailingZeroCount(_reservationBits), free, released,
                owner, materialize);
        // For a bitmap page, a page held by an owner's group counts as not in use: the lowest of those and the free
        // pages is taken (measured).
        (int Row, int Page)? holder = null;
        int below = int.MaxValue;
        if (rangeStart is { } from)
            foreach (((int Row, int Page) key, (int Start, byte Bits) held) in _groups)
                if (LowestHeld(held, from) is var page and >= 0 && page < below) (holder, below) = (key, page);

        bool groups = false;
        if (owner is { } pointer)
        {
            if (_groups.TryGetValue(pointer, out var group) && group.Bits != 0) return TakeHeld(pointer, LowestHeld(group), owner);
            var maps = new UsageMap(_channel);
            ReadOnlySpan<byte> record = maps.ReadRecordAt(pointer.Row, pointer.Page);
            if (UsageMap.RecordType(record) == UsageMapType.Reference) groups = true;
            else
            {
                int count = 0;
                foreach (byte bits in record[_channel.Format.UsageMapInlineHeaderSize..])
                    count += BitOperations.PopCount((uint)bits);
                groups = count >= 8;
            }
            // The group the owner continues in. A table's data takes the lowest of its own groups — an aligned eight pages
            // holding its pages and free ones and no other owner's — with a page free, in a fresh session and as each
            // group it held runs out (measured: a free page beside a long-value page in its last page's group is passed
            // over for one beside its own pages lower down, so is a free page in its first group, which other pages
            // share, and one own group follows another ahead of a fully free one). An index continues in the group of
            // its last page.
            int continueIn = -1;
            if (_owners.TryGetValue(pointer, out int last)) previousPage = last;
            else if (previousPage < 0) previousPage = maps.PagesInMap(pointer.Row, pointer.Page).LastOrDefault(-1);
            if (groups && data is null)
                continueIn = LowestOwnGroup(record, free, released);
            else if (previousPage >= 0) continueIn = previousPage & ~7;
            // Unless the global map is in reference form and that group lies before the selected bitmap, which no search
            // goes back to (measured: an index whose last page sat in range 0 took its next statement's pages past range
            // 1's start, its old group's pages still free).
            if (groups && continueIn >= 0 && (free.Type == UsageMapType.Inline
                || continueIn / _channel.Format.UsageMapPagesPerBitmapPage >= _bitmapSlot))
            {
                int first = continueIn;
                for (int page = first; page < first + 8; page++)
                    if (IsFree(page, free, released))
                        return TakePage(page, free, released, owner, reserve: false);
            }
        }
        if (free.Type == UsageMapType.Reference)
            return AllocateFromReferenceMap(free, released, owner, groups, materialize, rangeStart, holder, below);

        JetFormatBase format = _channel.Format;
        int startPage = UsageMap.StartPage(free.Record, format);
        ReadOnlySpan<byte> bitmap = free.Record[format.UsageMapInlineHeaderSize..];
        for (int bit = BitmapBits.NextSetBit(bitmap, Math.Max(0, (rangeStart ?? 0) - startPage)); bit >= 0;
            bit = BitmapBits.NextSetBit(bitmap, bit + 1))
        {
            int allocated = startPage + bit;
            if (allocated > below) break;
            if (IsReleased(allocated, released)) continue; // released, not yet reusable
            if (groups && (allocated % 8 != 0 || bit % 8 != 0 || bitmap[bit / 8] != byte.MaxValue
                || HoldsReleased(allocated, released))) continue;
            return TakePage(allocated, free, released, owner, reserve: !groups, materialize);
        }
        if (holder is { } heldBy) return TakeHeld(heldBy, below, owner);

        if (groups)
        {
            int boundary = (_channel.PageCount + 7) & ~7;
            StepOverTo(boundary);
        }
        // An unrepresented page is not safely recorded as used. Grow the global map before appending.
        return GrowAndAllocate(owner, previousPage);
    }

    /// <summary>The first page of the lowest aligned eight-page group that holds some of the pages the map record
    /// <paramref name="owned"/> marks and otherwise only free pages, one of them at least; -1 when there is none.</summary>
    /// <remarks>Read from the map's bits, never a list of its pages: this runs for every group a table takes, and a list
    /// made filling a table quadratic. A group the table owns none of, or all of, is passed over.</remarks>
    private int LowestOwnGroup(ReadOnlySpan<byte> owned, MapRecord free, MapRecord released)
    {
        JetFormatBase format = _channel.Format;
        if (UsageMap.RecordType(owned) == UsageMapType.Inline)
            return Lowest(owned[format.UsageMapInlineHeaderSize..], UsageMap.StartPage(owned, format));
        for (int slot = 0; slot < format.UsageMapReferenceSlots; slot++)
        {
            int bitmap = UsageMap.ReferencePointer(owned, slot, format);
            if (bitmap != 0 && Lowest(UsageMap.BitmapPageBits(UsageMap.ReadBitmapPage(_channel, bitmap).Span, format),
                    slot * format.UsageMapPagesPerBitmapPage) is var found and >= 0)
                return found;
        }
        return -1;

        int Lowest(ReadOnlySpan<byte> bits, int start)
        {
            BitmapBits.CheckPages(bits, start, _channel.PageCount, "A usage map");
            // Each group's bits in turn, bit k its page k: what the map's byte before left over, then this byte's.
            int into = start & 7, left = 0;
            for (int at = 0; at <= bits.Length; at++)
            {
                int next = (at < bits.Length ? bits[at] : 0) << into, own = (left | next) & 0xFF;
                left = next >> 8;
                if (own is 0 or 0xFF) continue;
                int first = (start & ~7) + at * 8;
                bool foreign = false;
                for (int k = 0; k < 8 && !foreign; k++)
                    foreign = (own & (1 << k)) == 0 && !IsFree(first + k, free, released);
                if (!foreign) return first;
            }
            return -1;
        }
    }

    /// <summary>The lowest page <paramref name="group"/> holds from <paramref name="from"/> on, or -1.</summary>
    private static int LowestHeld((int Start, byte Bits) group, int from = 0)
    {
        int skip = Math.Clamp(from - group.Start, 0, 8);
        uint bits = (uint)group.Bits >> skip << skip;
        return bits == 0 ? -1 : group.Start + BitOperations.TrailingZeroCount(bits);
    }

    /// <summary>Takes <paramref name="page"/>, which the group of <paramref name="holder"/> holds, for
    /// <paramref name="owner"/> — or, with none, for a usage map's bitmap page.</summary>
    private int TakeHeld((int Row, int Page) holder, int page, (int Row, int Page)? owner)
    {
        (int start, byte bits) = _groups[holder];
        // A bitmap page — no owner — gives the holder's group back and takes the page as any free page is taken, the
        // free pages round it becoming the reservation the next rows take (measured: an index's held pages 33165-33167,
        // the bitmap on 33165, then the rows on 33166, 33167 and the free pages after the next group's first page).
        if (owner is null)
        {
            ReturnGroup((start, bits), toReservation: false);
            _groups.Remove(holder);
            (MapRecord free, MapRecord released) = ReadGlobalMaps();
            return TakePage(page, free, released, owner: null, reserve: true);
        }
        EnsurePhysicalAllocation(page);
        _groups[holder] = (start, (byte)(bits & ~(1 << (page - start))));
        _owners[owner.Value] = page;
        _channel.Taken(page);
        return page;
    }

    private bool IsFree(int page, MapRecord free, MapRecord released) =>
        !IsReleased(page, released) && FreeBit(page, free) == true;

    /// <summary>Whether the global released-pages map holds <paramref name="page"/>.</summary>
    private bool IsReleased(int page, MapRecord released) =>
        page >= 0 && UsageMap.Marks(_channel, released.Record, page) == true;

    /// <summary>Whether it holds any page of the eight-page group starting at <paramref name="first"/>.</summary>
    private bool HoldsReleased(int first, MapRecord released)
    {
        for (int page = first; page < first + 8; page++)
            if (IsReleased(page, released)) return true;
        return false;
    }

    /// <summary><paramref name="page"/>'s bit in the global free-pages map, in either form: null where the map has
    /// no bit for it.</summary>
    private bool? FreeBit(int page, MapRecord free) => UsageMap.Marks(_channel, free.Record, page);

    /// <summary>Takes one page or the free portion of its four-group reservation, using either global map form.</summary>
    private int TakePage(int page, MapRecord free, MapRecord released,
        (int Row, int Page)? owner, bool reserve, bool materialize = true)
    {
        JetFormatBase format = _channel.Format;
        int start;
        byte[] bytes;
        Span<byte> bits;
        int holder;
        if (free.Type == UsageMapType.Inline)
        {
            start = UsageMap.StartPage(free.Record, format);
            bytes = free.Page.Span.ToArray();
            holder = free.PageNumber;
            bits = UsageMap.InlineBits(bytes.AsSpan(free.Slot.Offset, free.Slot.Length), format);
        }
        else
        {
            _bitmapSlot = page / format.UsageMapPagesPerBitmapPage;
            start = _bitmapSlot * format.UsageMapPagesPerBitmapPage;
            holder = UsageMap.ReferencePointer(free.Record, _bitmapSlot, format);
            bytes = ValidateBitmapPage(holder, free, released).Span.ToArray();
            bits = UsageMap.BitmapPageBits(bytes, format);
        }
        int first = page & ~7;
        int end = Math.Min(first + (reserve ? 32 : 8), start + bits.Length * 8);
        uint reservation = 0;
        HashSet<int> bitmapPages = ReferenceBitmapPages(free, released);
        for (int candidate = first; candidate < end; candidate++)
        {
            int bit = candidate - start;
            if (bit < 0 || !BitmapBits.Get(bits, bit) || IsReleased(candidate, released)) continue;
            ValidateReusablePage(candidate, "free bit", free, released, Math.Max(candidate, _channel.PageCount));
            if (bitmapPages.Contains(candidate))
                throw new InvalidDataException($"Global free map marks bitmap page {candidate} itself as free.");
            reservation |= 1u << (candidate - first);
        }
        // Validate/materialize before changing any free bits.
        if (materialize) EnsurePhysicalAllocation(page);
        for (int candidate = first; candidate < end; candidate++)
            if ((reservation & (1u << (candidate - first))) != 0)
                BitmapBits.Set(bits, candidate - start, false);
        _channel.WritePage(holder, bytes);
        if (reserve)
        {
            _reservationStart = first;
            _reservationBits = reservation & ~(1u << (page - first));
        }
        if (owner is { } pointer) _owners[pointer] = page;
        if (!reserve && owner is { } groupOwner)
            _groups[groupOwner] = (first, (byte)(reservation & ~(1u << (page - first))));
        _channel.Taken(page);
        return page;
    }

    /// <summary>Returns unused owner-private group pages at statement commit; shared reservations survive. With <paramref name="owners"/>, only theirs: what a statement ACE runs inside another
    /// gives back, the outer one's owners keeping their groups (measured).</summary>
    internal void ReturnGroups(IReadOnlyCollection<(int Row, int Page)>? owners = null)
    {
        foreach ((int Row, int Page) owner in owners ?? [.. _groups.Keys])
        {
            if (_groups.Remove(owner, out var group)) ReturnGroup(group, toReservation: false);
            _otherGroups.Remove(owner);
            _dataGroups.Remove(owner);
        }
        if (owners is not null) return;
        _otherGroups.Clear();
        _dataGroups.Clear();
        _singleValuePages.Clear();
    }

    /// <summary>Returns an owner group's held pages to the free map — or, with <paramref name="toReservation"/>, to
    /// the shared reservation where its window covers them while it lasts.</summary>
    private void ReturnGroup((int Start, byte Bits) group, bool toReservation)
    {
        for (int bit = 0; bit < 8; bit++)
        {
            if ((group.Bits & (1 << bit)) == 0) continue;
            int page = group.Start + bit;
            if (toReservation && _reservationBits != 0 && page >= _reservationStart && page < _reservationStart + 32)
                _reservationBits |= 1u << (page - _reservationStart);
            else Free(page);
        }
    }

    /// <summary>Whether <paramref name="page"/> is in the shared reservation.</summary>
    private bool Reserved(int page) => page >= _reservationStart && page < _reservationStart + 32
        && (_reservationBits & (1u << (page - _reservationStart))) != 0;

    /// <summary>Takes <paramref name="page"/> out of the shared reservation.</summary>
    private int TakeReserved(int page, MapRecord free, MapRecord released,
        (int Row, int Page)? owner, bool materialize = true)
    {
        ValidateReusablePage(page, "session reservation", free, released, Math.Max(page, _channel.PageCount));
        if (IsReleased(page, released))
            throw new InvalidDataException($"Reserved page {page} is also released.");
        if (materialize) EnsurePhysicalAllocation(page);
        _reservationBits &= ~(1u << (page - _reservationStart));
        if (owner is { } reservedOwner) _owners[reservedOwner] = page;
        _channel.Taken(page);
        return page;
    }

    /// <summary>Returns a page to the global free-pages map now (sets its bit), so it can be reused — the
    /// inverse of <see cref="Allocate"/>: under the holder page's lock, at a look at the maps (<see cref="Look"/>) or
    /// at close (<see cref="ReturnReleasedPages"/>) — every freed page waits for one of them (<see cref="Release"/>;
    /// page-05 §9.1) — and for pages taken and not used: a reservation's, a group's.</summary>
    public void Free(int page)
    {
        (MapRecord free, MapRecord released) = ReadGlobalMaps();
        bool reserved = Reserved(page);
        reserved |= _groups.Values.Any(g => page >= g.Start && page < g.Start + 8
            && (g.Bits & (1 << (page - g.Start))) != 0);
        // A page past the end of the file is one taken unwritten (Allocate without materialize); its free bit is the growth
        // region's, as a reserved page's is.
        ValidateReusablePage(page, "page being freed", free, released,
            reserved || page >= _channel.PageCount ? Math.Max(page, _channel.PageCount - 1) : _channel.PageCount - 1);
        WriteMapBit(free, free, released, page, set: true);
    }

    /// <summary>Sets <paramref name="page"/>'s bit in <paramref name="map"/> — the global free-pages map, or the
    /// released-pages map, as read with the other (<paramref name="free"/>, <paramref name="released"/>) — in either
    /// form, to <paramref name="set"/>.</summary>
    private void WriteMapBit(MapRecord map, MapRecord free, MapRecord released, int page, bool set)
    {
        if (map.Type == UsageMapType.Reference)
        {
            WriteReferenceMapBit(map, free, released, page, set);
            return;
        }

        JetFormatBase format = _channel.Format;
        int startPage = UsageMap.StartPage(map.Record, format);
        // The page as it stands, not as the map was read: a rollback writes several bits from one read of the maps.
        byte[] holder = _channel.ReadPageShared(map.PageNumber).Span.ToArray();
        Span<byte> bitmap = UsageMap.InlineBits(holder.AsSpan(map.Slot.Offset, map.Slot.Length), format);
        int bit = page - startPage;
        // A page the map has no bit for cannot be recorded, and dropping it here is how a page is lost for good —
        // nothing else remembers it. It does not arise in a well-formed file: allocation extends the free map to the
        // file's frontier, and ACE's own map covers its whole file (measured: a 1,761-page file carries a 229-byte
        // record from page 0, and records pages freed above the original 512-page window); the released map is sized
        // to its pages first (SizeReleasedMap). So this is a malformed or foreign map, and it says so rather than
        // quietly leaking the page.
        if (bit < 0 || bit >= bitmap.Length * 8)
            throw new InvalidDataException(
                $"Cannot record page {page}: the global {map.Name} map covers pages {startPage} through "
                + $"{startPage + bitmap.Length * 8 - 1}, so the page has no bit in it.");

        BitmapBits.Set(bitmap, bit, set);
        _channel.WritePage(map.PageNumber, holder);
    }

    /// <summary>
    /// Frees a page the way ACE frees a dropped table, a dropped index, a deleted row's packed long value and
    /// the pages a delete empties: it is not reusable while this handle stays open, and goes back to the global
    /// free map — or, with another user connected, into the released-pages map — only when
    /// <see cref="ReturnReleasedPages"/> runs at close. Inside a transaction it is released
    /// only if the transaction commits.
    /// </summary>
    /// <param name="page">The page.</param>
    /// <param name="atLook">The page is a chained long value's, given back by the <c>UPDATE</c> that replaced the value
    /// or the <c>DELETE</c> that removed its row, one such an <c>UPDATE</c> took unwritten, or a rewritten definition's
    /// old continuation page: it goes to the free map when the session next looks at the maps with no other user
    /// connected (<see cref="Look"/>) — as the statement ends, when it is a row's statement on its own — rather than
    /// at close (measured).</param>
    public void Release(int page, bool atLook = false)
    {
        (MapRecord free, MapRecord released) = ReadGlobalMaps(claim: false);   // only checked: the release is held
        // A page past the end of the file is one taken unwritten, held as Free would have freed it.
        ValidateReusablePage(page, "page being released", free, released,
            page >= _channel.PageCount ? page : _channel.PageCount - 1);
        _channel.ReleaseAtClose(page, atLook);
    }

    /// <summary>Notes that <paramref name="page"/>, which nothing uses and whose bit in the global free map is clear,
    /// is this session's to set there at its next look at the maps (<see cref="Look"/>).</summary>
    internal void GiveBackAtLook(int page)
    {
        if (!_pending.Contains(page)) _pending.Add(page);
        _lookDue = true;
    }

    /// <summary>Notes that pages have been given back that the session holds to close
    /// (<see cref="PageChannel.ReleaseAtClose"/>): its next look at the maps is due.</summary>
    internal void LookDue() => _lookDue = true;

    /// <summary>Whether the session has given pages back since it last looked at the maps.</summary>
    internal bool IsLookDue => _lookDue;

    /// <summary>ACE's look at the global maps once pages have been given back (measured, locking.md §5.6): its probe of
    /// the other users' bytes (<see cref="PageChannel.WhileAlone"/>); granted, the maps' holder page locked
    /// (<see cref="ClaimToGiveBack"/>) and read, the pages waiting (<see cref="GiveBackAtLook"/>) and
    /// <paramref name="own"/> — the chains the committing statement gave back — set in the free map, and the probe let
    /// go. The page is written with the open transaction's batch. A look with nothing to set writes nothing. With
    /// another user connected, or page 1 refused past the retries, nothing is given back and the look stays due: the
    /// session asks again at each point it looks — as each statement on its own begins, as one that gave pages back
    /// ends, at a <c>COMMIT</c> and at close.</summary>
    /// <param name="own">Pages given back by the statement whose transaction is committing, not yet waiting.</param>
    /// <returns>Whether the look was made; false leaves <paramref name="own"/> with the caller.</returns>
    internal bool Look(IReadOnlyCollection<int>? own = null)
    {
        bool claimed = false;
        _channel.WhileAlone(() =>
        {
            claimed = ClaimToGiveBack();
            if (!claimed) return;
            foreach (int page in _pending) Free(page);
            foreach (int page in own ?? []) Free(page);
        });
        if (!claimed) return false;
        _pending.Clear();
        _lookDue = false;
        return true;
    }

    /// <summary>
    /// What ACE does at close. Alone on the file, every page this handle released, and every page already set in the
    /// global released-pages map, goes back to the global free-pages map, and the released map is cleared. With another
    /// user connected — ACE's probe of the other users' bytes refused (<see cref="PageChannel.WhileAlone"/>) — the pages
    /// this handle released are set in the released map instead, the free map is not given them, and the pages already
    /// in the released map stay there, for the last user's close (measured). Either way the shared reservation and the
    /// groups go back to the free map, and the released map is first sized to cover the pages it is to hold or merge
    /// (<see cref="SizeReleasedMap"/>), which can convert it to reference form. A close that holds nothing — an idle
    /// one included — still merges a released map another user's close left, when alone (measured); it writes nothing
    /// when there is nothing to merge or hold. Page 1 held by another user past ACE's retries, it gives up and writes
    /// nothing, the pages it held left in neither map, as ACE's close leaves them (measured).
    /// </summary>
    /// <remarks>The calls, as ACE's close makes them (measured, locking.md §5.7). A session whose look at the maps is
    /// due (<see cref="Look"/>) looks first — the probe, page 1 under it — and refused looks once more, after
    /// <paramref name="afterLook"/> has run; an idle one that finds pages in the released map looks once, and refused
    /// has nothing to do. Any other close locks
    /// page 1 without the probe, one round of retries. With page 1 held it probes once when it holds a run to give back
    /// and once when it holds released pages — each of the two when its look was refused — and the last answer decides
    /// between the free map and the released map. The run goes to the free map whoever is connected.</remarks>
    /// <param name="afterLook">What the close does between its look and the rest: ACE locks MSysObjects' definition
    /// page there (<see cref="CatalogRewrite.Close"/>).</param>
    public void ReturnReleasedPages(Action? afterLook = null)
    {
        SortedSet<int> held = [.. _channel.PagesReleasedAtClose];
        bool run = _reservationBits != 0 || _groups.Count != 0;
        if (held.Count == 0 && _pending.Count == 0 && !_lookDue && !run
            && UsageMap.PagesInRecord(_channel, ReadGlobalMaps(claim: false).Released.Record, rejectBeyond: null,
                "The global released-pages map").Count == 0)
        {
            afterLook?.Invoke();
            return;
        }

        // In the file's exclusive scope, as a writing statement runs: the global maps are read, rewritten and
        // committed with no other connection committing between. Outside it, a statement on another connection
        // could commit page 1 after this transaction first wrote it, and the commit would fail as a write conflict.
        _channel.WriteExclusive(() =>
        {
            bool ownTransaction = !_channel.InTransaction;
            if (ownTransaction) _channel.BeginTransaction();
            try
            {
                bool idle = held.Count == 0 && _pending.Count == 0 && !_lookDue && !run;
                bool looked = (_lookDue || idle) && Look();
                afterLook?.Invoke();
                if (!looked && _lookDue) looked = Look();
                bool alone = looked;
                // An idle close that is not alone has nothing to do. Any other without its look locks page 1 now:
                // refused past the retries, ACE closes writing nothing of it, and the pages it held are in neither
                // map, unusable until a compact, as ACE leaves them (measured).
                if (!looked && (idle || !ClaimToGiveBack()))
                {
                    _reservationBits = 0;
                    _owners.Clear();
                    _bitmapSlot = 0;
                    _pending.Clear();
                    _lookDue = false;
                    _channel.ClearPagesReleasedAtClose();
                    if (ownTransaction) _channel.CommitTransaction(flush: false);   // writes nothing of page 1
                    return false;
                }
                bool unlooked = !looked && _lookDue;
                if (run || unlooked) alone = _channel.WhileAlone();
                if (held.Count != 0 || unlooked) alone = _channel.WhileAlone();
                held.UnionWith(_pending);   // what a look refused left waiting goes with the pages held
                _pending.Clear();
                _lookDue = false;
                (_, MapRecord released) = ReadGlobalMaps();
                // Every bit kept, none bounded by the file: a page past its end is one taken unwritten, or never
                // materialized (below).
                SortedSet<int> pages = [.. held];
                pages.UnionWith(UsageMap.PagesInRecord(_channel, released.Record, rejectBeyond: null, "The global released-pages map"));
                if ((alone ? pages : held).Count == 0 && _reservationBits == 0 && _groups.Count == 0)
                {
                    if (ownTransaction) _channel.CommitTransaction(flush: false);   // writes nothing; lets page 1 go
                    return false;
                }

                // Sized before the merge: a conversion allocates its bitmap pages from the free map as it stands,
                // without the pages being released. With another user connected the map is laid again holding every
                // page it is to hold, the others' already there among them.
                if ((alone ? pages : held).Count != 0) SizeReleasedMap(pages);
                ReturnGroups();

                // A page past the end of the file whose bit the free map has is one taken unwritten, and is freed as any
                // other; one past the map, never materialized, is left: the map grows over it as free.
                MapRecord free;
                (free, _) = ReadGlobalMaps();
                if (alone)
                    foreach (int page in pages)
                        if (page < _channel.PageCount || FreeBit(page, free) is not null) Free(page);
                for (int bit = 0; bit < 32; bit++)
                    if ((_reservationBits & (1u << bit)) != 0) Free(_reservationStart + bit);
                _reservationBits = 0;
                _owners.Clear();
                _bitmapSlot = 0;

                (free, released) = ReadGlobalMaps();
                if (alone) ClearReleasedMap(released);
                else if (held.Count != 0)
                    foreach (int page in pages) WriteMapBit(released, free, released, page, set: true);
                _channel.ClearPagesReleasedAtClose();
                if (ownTransaction) _channel.CommitTransaction(flush: false);
            }
            catch
            {
                if (ownTransaction) _channel.RollbackTransaction();
                throw;
            }
            return true;
        });
    }

    /// <summary>
    /// Sizes the released-pages map for <paramref name="pages"/> the way ACE's close does, before they are merged.
    /// An inline record keeps its length and takes the released pages from its window's start up, lowest first: each
    /// one past what it covers takes it to seven pages past that page — the header, then the bitmap in whole growth
    /// steps. Its window stays where it is when it reaches the lowest page released and the record stays short
    /// enough for its holder to keep <see cref="JetFormatBase.UsageMapHolderReserve"/> bytes free; otherwise the
    /// window moves to start at the lowest page released, rounded down to a byte, and is sized the same way from there.
    /// When even that is too long, the record is grown at its old start to cover the highest released page it can
    /// reach, the released pages it covers are marked in it, and it is converted to reference form: a bitmap page is
    /// allocated for each range holding a released page, in range order, and a reference record takes its place, the
    /// longer record's bytes staying on the page below it. A map already in reference form gains a bitmap page for
    /// each range holding a released page that it has none for.
    /// </summary>
    private void SizeReleasedMap(SortedSet<int> pages)
    {
        JetFormatBase format = _channel.Format;
        (_, MapRecord released) = ReadGlobalMaps();
        if (released.Type == UsageMapType.Reference)
        {
            byte[] existing = released.Record.ToArray();
            if (!AddReleasedBitmapPages(existing, pages)) return;
            (_, released) = ReadGlobalMaps();
            LayMapRecord(released, existing);
            return;
        }

        int headerSize = format.UsageMapInlineHeaderSize;
        int start = UsageMap.StartPage(released.Record, format);
        int lowest = pages.Min;
        // A map starting below page 0 is left as it was, and the pages are freed all the same: ACE's close does
        // (measured, start -2,147,483,648).
        if (start < 0) return;

        // The record's length once a window starting at `from` has taken the released pages (measured from page 0: one
        // page released at 664 leaves 84 bitmap bytes, at 665 88; a run 664-670 84 and 665-671 88; page 690 then 729
        // 96; a 602-page table dropped past page 512 moves the window to its lowest page and covers its highest).
        int span = (released.Slot.Length - headerSize) * 8;   // the pages the record covers now
        int Sized(int from)
        {
            int covered = from + span - 1;
            foreach (int page in pages.GetViewBetween(from, int.MaxValue))
                if (page > covered) covered = from + UsageMap.InlineBitmapBytes(format, page + 7 - from + 1) * 8 - 1;
            return headerSize + (covered - from + 1) / 8;
        }
        bool inWindow = lowest >= start && lowest < start + span;
        int lengthened = inWindow ? Sized(start) : 0;
        if (inWindow && lengthened == released.Slot.Length) return;   // it covers them already

        var holder = new DataPage();
        holder.Read(released.Page, format);
        int others = 0;
        for (int row = 0; row < holder.RowCount; row++)
            if (row != released.Row) others += holder.Rows[row].Length;
        int room = format.PageSize - DataPage.DirectoryEnd(format, holder.RowCount) - others - format.UsageMapHolderReserve;
        int growth = format.UsageMapInlineGrowthSize;
        int longest = Math.Max(released.Slot.Length, headerSize + (room - headerSize) / growth * growth);

        // The window stays only when it already reaches the lowest page released; past it, the window moves
        // (verified vs ACE: pages 664-669 released into a 69-byte record at page 0 move it to 664, where pages
        // below 512 released with pages near 1968 lengthen it to 253 bytes).
        if (inWindow && lengthened <= longest)
        {
            LayMapRecord(released, UsageMap.NewInlineRecord(format, start, lengthened - headerSize));
            return;
        }

        int moved = lowest / 8 * 8, movedLength = Sized(moved);
        if (movedLength <= longest)
        {
            LayMapRecord(released, UsageMap.NewInlineRecord(format, moved, movedLength - headerSize));
            return;
        }

        // Grown only as far as the highest released page it can still cover — the whole of its longest length only
        // when released pages reach that far.
        int reach = start + (longest - headerSize) * 8 - 1;
        SortedSet<int> reachable = pages.GetViewBetween(Math.Min(start, reach), reach);
        int covered = reachable.Count == 0 ? released.Slot.Length
            : Math.Max(released.Slot.Length, headerSize + UsageMap.InlineBitmapBytes(format, reachable.Max - start + 1));
        byte[] record = UsageMap.NewInlineRecord(format, start, covered - headerSize);
        foreach (int page in pages.GetViewBetween(start, start + (covered - headerSize) * 8 - 1))
            BitmapBits.Set(UsageMap.InlineBits(record, format), page - start, true);
        LayMapRecord(released, record);

        byte[] reference = UsageMap.NewReferenceRecord(format);
        AddReleasedBitmapPages(reference, pages);
        (_, released) = ReadGlobalMaps();
        LayMapRecord(released, reference);
    }

    /// <summary>Allocates an empty bitmap page, in range order, for every range of <paramref name="pages"/> that
    /// the reference record has no bitmap page for, and writes its pointer into the record. Returns whether any
    /// was added.</summary>
    private bool AddReleasedBitmapPages(byte[] reference, SortedSet<int> pages)
    {
        JetFormatBase format = _channel.Format;
        int pagesPerBitmap = format.UsageMapPagesPerBitmapPage;
        bool added = false;
        foreach (int slot in pages.Select(p => p / pagesPerBitmap).Distinct())
        {
            if (slot >= format.UsageMapReferenceSlots)
                throw new InvalidDataException($"Released page {pages.Max} lies past the global map's bitmap slots.");
            if (UsageMap.ReferencePointer(reference, slot, format) != 0) continue;
            int bitmapPage = Allocate();
            _channel.WritePage(bitmapPage, UsageMap.NewBitmapPage(format));
            UsageMap.WriteReferencePointer(reference, slot, format, bitmapPage);
            added = true;
        }
        return added;
    }

    /// <summary>Replaces a global map record, repacking its holder's records from the page end.</summary>
    private void LayMapRecord(MapRecord map, byte[] record)
    {
        JetFormatBase format = _channel.Format;
        byte[] page = _channel.ReadPage(map.PageNumber).Span.ToArray();
        var holder = new DataPage();
        holder.Read(new PageBuffer(page, map.PageNumber), format);
        byte[] repacked = UsageMap.ReplaceMapRecord(page, holder, format, map.Row, record, out _)
            ?? throw new InvalidDataException($"Global {map.Name} map cannot fit its holder page.");
        _channel.WritePage(map.PageNumber, repacked);
    }

    /// <summary>Clears every bit of the global released-pages map: in place for an inline record, and on each
    /// bitmap page, header kept, for a reference record.</summary>
    private void ClearReleasedMap(MapRecord released)
    {
        if (released.Type == UsageMapType.Reference)
        {
            new UsageMap(_channel).ClearBitmapPages(released.Record);
            return;
        }

        byte[] page = released.Page.Span.ToArray();
        UsageMap.InlineBits(page.AsSpan(released.Slot.Offset, released.Slot.Length), _channel.Format).Clear();
        _channel.WritePage(released.PageNumber, page);
    }

    /// <summary>
    /// Checks that page 0's two global map pointers name distinct, well-formed usage-map records inside the
    /// file. A pointer past the end of the file makes ACE mark the database corrupt, and one naming anything
    /// other than a usage map fails at the first allocation, so a writable open refuses both up front.
    /// </summary>
    public void ValidateGlobalMaps() => ReadGlobalMaps(claim: false);

    /// <summary>Allocates from a reference-type global free map (huge databases): the record is a list of
    /// pointers to dedicated bitmap pages (type 0x0105), pointer <c>k</c> covering the page range starting at
    /// <c>k × UsageMapPagesPerBitmapPage</c>. A **set bit is a free page** (the global map's sense, opposite of a
    /// per-table owned map). Finds the first free page, clears its bit on the bitmap page, and returns it;
    /// grows the file when no bitmap records a free page.</summary>
    private int AllocateFromReferenceMap(MapRecord free, MapRecord released,
        (int Row, int Page)? owner, bool groups, bool materialize, int? rangeStart, (int Row, int Page)? holder, int below)
    {
        JetFormatBase format = _channel.Format;
        ReadOnlySpan<byte> map = free.Record;
        int pagesPerBitmap = format.UsageMapPagesPerBitmapPage;
        HashSet<int> bitmapPages = ReferenceBitmapPages(free, released);

        // A bitmap page's search, like a new reservation's, does not wrap back before the selected bitmap (measured).
        for (int slot = rangeStart is { } from ? Math.Max(from / pagesPerBitmap, _bitmapSlot) : groups ? 0 : _bitmapSlot;
            slot < format.UsageMapReferenceSlots; slot++)
        {
            int bitmapPage = UsageMap.ReferencePointer(map, slot, format);
            if (bitmapPage == 0) continue; // no bitmap page allocated for this range

            ReadOnlySpan<byte> bitmap = UsageMap.BitmapPageBits(ValidateBitmapPage(bitmapPage, free, released).Span, format);
            for (int bit = BitmapBits.NextSetBit(bitmap, Math.Max(0, (rangeStart ?? 0) - slot * pagesPerBitmap)); bit >= 0;
                bit = BitmapBits.NextSetBit(bitmap, bit + 1))
            {
                int allocated = slot * pagesPerBitmap + bit;
                if (allocated > below) return TakeHeld(holder!.Value, below, owner);
                if (IsReleased(allocated, released)) continue; // released, not yet reusable
                if (groups && (bit % 8 != 0 || bitmap[bit / 8] != byte.MaxValue
                    || HoldsReleased(allocated, released))) continue;
                if (bitmapPages.Contains(allocated))
                    throw new InvalidDataException($"Global free map marks bitmap page {allocated} itself as free.");
                return TakePage(allocated, free, released, owner, reserve: !groups, materialize);
            }
        }

        return holder is { } heldBy ? TakeHeld(heldBy, below, owner) : GrowAndAllocate(owner);
    }

    /// <summary>Extends allocation metadata before the physical file: inline growth in
    /// <see cref="JetFormatBase.UsageMapInlineGrowthSize"/> steps, <see cref="JetFormatBase.UsageMapHolderReserve"/>
    /// spare bytes left on the holder page before promoting to reference form, and a reference bitmap allocated
    /// before the first data page in its range. All three measured against ACE and asserted by
    /// <c>GlobalMapGrowthTests</c>.</summary>
    private int GrowAndAllocate((int Row, int Page)? owner = null, int previousPage = -1)
    {
        bool ownTransaction = !_channel.InTransaction;
        if (ownTransaction) _channel.BeginTransaction();
        try
        {
            int result = GrowAndAllocateCore(owner, previousPage);
            if (ownTransaction) _channel.CommitTransaction(flush: false);
            return result;
        }
        catch
        {
            if (ownTransaction) _channel.RollbackTransaction();
            throw;
        }
    }

    private int GrowAndAllocateCore((int Row, int Page)? owner, int previousPage)
    {
        JetFormatBase format = _channel.Format;
        (MapRecord free, MapRecord released) = ReadGlobalMaps();
        byte[] record = free.Record.ToArray();
        int frontier = _channel.PageCount;
        if (free.Type == UsageMapType.Inline)
        {
            int headerSize = format.UsageMapInlineHeaderSize;
            int start = UsageMap.StartPage(record, format);
            if (start != 0)
                throw new NotSupportedException("Cannot grow a global inline map with a nonzero start page.");
            // Grown past every page the map already covers, never handing out a covered one: Allocate found no
            // eligible free page, and a covered page past the end of the file with its bit clear is not unused —
            // a reservation or an owner group took it before it was written — so appending it allocated it twice.
            int covered = (record.Length - headerSize) * 8;
            int bitmapBytes = UsageMap.InlineBitmapBytes(format, Math.Max(frontier, covered) + 1);

            var grown = new byte[headerSize + bitmapBytes];
            // Preserve existing free bits; newly covered physical pages are already used. Only future
            // pages start free. The requested frontier is cleared by the ordinary allocation path.
            record.CopyTo(grown, 0);
            for (int bit = Math.Max(frontier, covered); bit < bitmapBytes * 8; bit++)
                BitmapBits.Set(UsageMap.InlineBits(grown, format), bit, true);
            var holder = new DataPage();
            holder.Read(_channel.ReadPage(free.PageNumber), format);
            byte[]? rewritten = UsageMap.ReplaceMapRecord(free.Page.Span.ToArray(), holder, format, free.Row, grown, out _);
            if (rewritten is not null &&
                DataPage.ReadFreeSpace(rewritten, format) >= format.UsageMapHolderReserve)
            {
                _channel.WritePage(free.PageNumber, rewritten);
                return Allocate(owner, previousPage);
            }

            // Inline exhausted: promote to reference form. Reserve the bitmap pages first so their own bits are
            // clear in the finished map, placing them past every page the inline map covered — a covered page past
            // the end of the file is free or held, never unused — and carry its bits into the new bitmaps.
            byte[] inline = record;
            if (covered > _channel.PageCount) EnsurePhysicalAllocation(covered - 1);
            record = UsageMap.NewReferenceRecord(format);
            int span = format.UsageMapPagesPerBitmapPage;
            for (int range = 0; range <= _channel.PageCount / span; range++)
            {
                if (range >= format.UsageMapReferenceSlots)
                    throw new NotSupportedException("Global allocation map has no remaining bitmap slots.");
                UsageMap.WriteReferencePointer(record, range, format, AppendUnreleasedPage(released));
            }
            for (int range = 0; range < format.UsageMapReferenceSlots; range++)
            {
                int bitmap = UsageMap.ReferencePointer(record, range, format);
                if (bitmap != 0) WriteNewGlobalBitmap(bitmap, range, UsageMap.InlineBits(inline, format));
            }
            LayMapRecord(free, record);
            return Allocate(owner, previousPage);
        }

        // The first range with no bitmap, never handing out a page of a represented one: its pages past the end of
        // the file are free or held, not unused, as in the inline form. The new bitmap is the first page of its
        // range, as ACE places it, the gap before it written out.
        int rangeIndex = frontier / format.UsageMapPagesPerBitmapPage;
        while (rangeIndex < format.UsageMapReferenceSlots && UsageMap.ReferencePointer(record, rangeIndex, format) != 0)
            rangeIndex++;
        if (rangeIndex >= format.UsageMapReferenceSlots)
            throw new NotSupportedException("Global allocation map has no remaining bitmap slots.");
        int rangeStart = rangeIndex * format.UsageMapPagesPerBitmapPage;
        if (rangeStart > _channel.PageCount) EnsurePhysicalAllocation(rangeStart - 1);

        int newBitmap = AppendUnreleasedPage(released);
        UsageMap.WriteReferencePointer(record, rangeIndex, format, newBitmap);
        WriteNewGlobalBitmap(newBitmap, rangeIndex);
        LayMapRecord(free, record);
        return Allocate(owner, previousPage);
    }

    /// <summary>Appends the next page past the end of the file that is not released. Released pages at the
    /// frontier are stepped over, not handed out.</summary>
    private int AppendUnreleasedPage(MapRecord released)
    {
        while (IsReleased(_channel.PageCount, released))
            StepOverTo(_channel.PageCount + 1);
        return Append();
    }

    /// <summary>Has the next page appended be <paramref name="page"/> at the lowest. The pages before it that the file does
    /// not have are handed out to nobody here: free, or reserved by another user or by this session, which writes one when it
    /// takes it (<see cref="EnsurePhysicalAllocation"/>). Inside a transaction they are only counted
    /// (<see cref="PageChannel.CountPagesTo"/>); outside one, where each page is a batch of its own, they are written, zeros,
    /// to keep the file contiguous.</summary>
    private void StepOverTo(int page)
    {
        if (_channel.InTransaction) _channel.CountPagesTo(page);
        else while (_channel.PageCount < page) Append();
    }

    /// <summary>Writes a new global bitmap page for <paramref name="range"/>: the pages below the end of the file
    /// used, the rest free — except those an inline map being promoted covered (<paramref name="inline"/>), which
    /// keep its bits, so a free page stays free and a held one past the end of the file stays held.</summary>
    private void WriteNewGlobalBitmap(int number, int range, ReadOnlySpan<byte> inline = default)
    {
        JetFormatBase format = _channel.Format;
        byte[] bitmap = UsageMap.NewBitmapPage(format);
        Span<byte> bits = UsageMap.BitmapPageBits(bitmap, format);
        int span = format.UsageMapPagesPerBitmapPage;
        int firstFree = Math.Clamp(_channel.PageCount - range * span, 0, span);
        for (int bit = firstFree; bit < span; bit++)
            BitmapBits.Set(bits, bit, true);
        for (int bit = 0; bit < span && range * span + bit < inline.Length * 8; bit++)
            BitmapBits.Set(bits, bit, BitmapBits.Get(inline, range * span + bit));
        _channel.WritePage(number, bitmap);
    }

    /// <summary>Sets a page's bit in a reference-type global map (<paramref name="map"/>, the free or the released one),
    /// on the bitmap page for its range, to <paramref name="set"/>. If that range has no bitmap page (e.g. a page grown
    /// past the map's coverage), the page is left unrecorded — in the free map it simply won't be reused, matching the
    /// pre-existing inline-window behaviour; the released map is given a bitmap page for each range first
    /// (<see cref="SizeReleasedMap"/>).</summary>
    private void WriteReferenceMapBit(MapRecord map, MapRecord free, MapRecord released, int page, bool set)
    {
        JetFormatBase format = _channel.Format;
        ReadOnlySpan<byte> record = map.Record;
        int pagesPerBitmap = format.UsageMapPagesPerBitmapPage;
        int slot = page / pagesPerBitmap;
        if (slot < 0 || slot >= format.UsageMapReferenceSlots) return; // beyond the map's ~2 GB reach

        int bitmapPage = UsageMap.ReferencePointer(record, slot, format);
        if (bitmapPage == 0) return; // range has no bitmap page — nothing to record into

        int bitInRange = page - slot * pagesPerBitmap;
        byte[] bitmap = ValidateBitmapPage(bitmapPage, free, released).Span.ToArray();
        if (page == bitmapPage)
            throw new InvalidDataException($"Usage-map bitmap page {page} cannot be marked in its own map.");
        BitmapBits.Set(UsageMap.BitmapPageBits(bitmap, format), bitInRange, set);
        _channel.WritePage(bitmapPage, bitmap);
    }

    /// <summary>Reads both global map records through page 0's pointers, and refuses pointers that are equal,
    /// name a page outside the file, or name anything other than a usage-map record.</summary>
    /// <remarks>A change to the global maps is a read-modify-write of their holder page — page 1 where ACE creates
    /// them — which ACE makes under that page's write lock, reading the page again once it holds it (locking.md §6.2).
    /// So with <paramref name="claim"/> — every caller that may change the maps — the holder pages are locked
    /// (<see cref="PageChannel.LockForUpdate"/>) before the records are read, and read from the file as they are
    /// locked, so what is read is no older than the lock. Held to the end
    /// of the transaction. Outside one it does nothing, and each map write locks its page as it is written.</remarks>
    private (MapRecord Free, MapRecord Released) ReadGlobalMaps(bool claim = true)
    {
        (var freePointer, var releasedPointer) = ReadMapPointers(_channel.ReadPageShared(0).Span);
        if (freePointer == releasedPointer)
            throw new InvalidDataException(
                $"Page 0 names the same record (page {freePointer.Page}, row {freePointer.Row}) for the global " +
                "free-pages and released-pages maps; they must be distinct.");
        if (claim) Claim(freePointer.Page, releasedPointer.Page, JetLockPurpose.PageWrite);

        MapRecord free = ReadMapRecord("free-pages", freePointer);
        MapRecord released = ReadMapRecord("released-pages", releasedPointer);
        ReferenceBitmapPages(free, released);
        return (free, released);
    }

    /// <summary>Locks the maps' holder pages, <paramref name="free"/>'s and <paramref name="released"/>'s, for
    /// <paramref name="purpose"/> (<see cref="PageChannel.LockForUpdate"/>); false when one whose refusal ends in no lock
    /// was refused.</summary>
    private bool Claim(int free, int released, JetLockPurpose purpose) =>
        free <= 0 || released <= 0
        || (_channel.LockForUpdate(free, purpose) && _channel.LockForUpdate(released, purpose));

    /// <summary>Locks the global maps' holder page — page 1 where ACE creates them — to give pages back into the free
    /// map, as ACE locks it: retried as a page write, and refused once the retries are spent with nothing raised
    /// (<see cref="JetLockPurpose.GiveBack"/>). False then: nothing is locked, and the caller holds the pages, or leaves
    /// them, as ACE does (page-05 §9.1).</summary>
    private bool ClaimToGiveBack()
    {
        (var free, var released) = ReadMapPointers(_channel.ReadPage(0).Span);
        return Claim(free.Page, released.Page, JetLockPurpose.GiveBack);
    }

    /// <summary>The free-pages and released-pages map pointers, (row, page), as page 0 names them.</summary>
    private ((int Row, int Page) Free, (int Row, int Page) Released) ReadMapPointers(ReadOnlySpan<byte> page0)
    {
        JetFormatBase format = _channel.Format;
        return (DatabaseDefinitionPage.ReadMapPointer(page0, format.FreePagesMapPointerOffset, format),
            DatabaseDefinitionPage.ReadMapPointer(page0, format.ReleasedPagesMapPointerOffset, format));
    }

    /// <summary>The pages the global maps are kept on — the two records' holder pages and, for a map in reference form,
    /// its bitmap pages — when <paramref name="claimed"/> says the open transaction holds a holder page, as every change
    /// to the maps does first (<see cref="ReadGlobalMaps"/>); empty otherwise, without reading the maps.</summary>
    internal int[] GlobalMapPages(Func<int, bool> claimed)
    {
        ((int _, int freeHolder), (int _, int releasedHolder)) = ReadMapPointers(_channel.ReadPageShared(0).Span);
        if (!claimed(freeHolder) && !claimed(releasedHolder)) return [];
        (MapRecord free, MapRecord released) = ReadGlobalMaps(claim: false);
        return [.. new[] { free.PageNumber, released.PageNumber }.Concat(ReferenceBitmapPages(free, released)).Distinct()];
    }

    /// <summary>The pages whose bits in the global free-pages map <paramref name="changed"/> clears from
    /// <paramref name="committed"/> — two images of global map page <paramref name="page"/> — when that is all it
    /// changes: no bit set, no record moved or resized, the released-pages map untouched. Null otherwise.</summary>
    /// <remarks>What a transaction can publish of the maps before it commits, as ACE writes page 1 about 500 ms after
    /// an INSERT that reserved a run (locking.md §8.3): the pages it took are then taken for every other user too, and a
    /// rollback gives back those its undone writes had (<see cref="RollBackTo"/>). A page it freed is not: until it
    /// commits, its committed rows still use it.</remarks>
    internal int[]? TakenOnly(int page, byte[] committed, byte[] changed)
    {
        JetFormatBase format = _channel.Format;
        (MapRecord free, _) = ReadGlobalMaps(claim: false);
        byte[] merged = (byte[])committed.Clone();
        Span<byte> before, after;
        int first;
        if (free.PageNumber == page && free.Type == UsageMapType.Inline)
        {
            if (!DataPage.TryReadRow(new PageBuffer(committed, page), format, free.Row, out DataPage.RowSlot slot, out _))
                return null;
            before = UsageMap.InlineBits(merged.AsSpan(slot.Offset, slot.Length), format);
            after = UsageMap.InlineBits(changed.AsSpan(slot.Offset, slot.Length), format);
            first = UsageMap.StartPage(merged.AsSpan(slot.Offset, slot.Length), format);
        }
        else if (free.Type == UsageMapType.Reference && Enumerable.Range(0, format.UsageMapReferenceSlots)
            .FirstOrDefault(s => UsageMap.ReferencePointer(free.Record, s, format) == page, -1) is var range and >= 0)
        {
            before = UsageMap.BitmapPageBits(merged, format);
            after = UsageMap.BitmapPageBits(changed, format);
            first = range * format.UsageMapPagesPerBitmapPage;
        }
        else return _channel.SamePage(page, committed, changed) ? [] : null;

        var taken = new List<int>();
        for (int i = 0; i < before.Length; i++)
        {
            if ((after[i] & ~before[i]) != 0) return null;   // a bit set: a page given back
            for (int bit = 0; bit < 8; bit++)
                if ((before[i] & ~after[i] & 1 << bit) != 0) taken.Add(first + i * 8 + bit);
            before[i] &= after[i];
        }
        return _channel.SamePage(page, merged, changed) ? [.. taken] : null;
    }

    private MapRecord ReadMapRecord(string name, (int Row, int Page) pointer)
    {
        // The global maps' holder belongs to no table either, but its owner field reads 1 rather than 0 (observed),
        // so it takes only the common checks.
        (PageBuffer page, _, DataPage.RowSlot slot) = UsageMap.ReadRecord(
            _channel, pointer.Row, pointer.Page, $"Page 0's global {name} map pointer");
        return new MapRecord(name, pointer.Page, pointer.Row, page, slot);
    }

    /// <summary>The bitmap pages the two reference-form maps own, each validated; a page may belong to only
    /// one slot of one map.</summary>
    private HashSet<int> ReferenceBitmapPages(MapRecord free, MapRecord released)
    {
        JetFormatBase format = _channel.Format;
        var pages = new HashSet<int>();
        foreach (MapRecord map in new[] { free, released })
        {
            if (map.Type != UsageMapType.Reference) continue;
            ReadOnlySpan<byte> record = map.Record;
            for (int slot = 0; slot < format.UsageMapReferenceSlots; slot++)
            {
                int bitmapPage = UsageMap.ReferencePointer(record, slot, format);
                if (bitmapPage == 0) continue;
                ValidateBitmapPage(bitmapPage, free, released);
                if (!pages.Add(bitmapPage))
                    throw new InvalidDataException($"Global reference maps repeat bitmap page {bitmapPage}.");
            }
        }
        return pages;
    }

    private PageBuffer ValidateBitmapPage(int pageNumber, MapRecord free, MapRecord released)
    {
        ValidateReusablePage(pageNumber, "usage-map bitmap pointer", free, released, _channel.PageCount - 1);
        return UsageMap.ReadBitmapPage(_channel, pageNumber);
    }

    /// <summary>Page 0 and the pages holding the two global maps are never allocatable; nor is a page past
    /// <paramref name="maximum"/>.</summary>
    private static void ValidateReusablePage(int page, string source, MapRecord free, MapRecord released, int maximum)
    {
        if (page <= 0 || page == free.PageNumber || page == released.PageNumber || page > maximum)
            throw new InvalidDataException(
                $"Global {source} names page {page}, which is page 0, a global-map holder page " +
                $"({free.PageNumber}/{released.PageNumber}), or past the contiguous range ending at {maximum}.");
    }

    /// <summary>Grows the file to <paramref name="page"/>, stepping over every page before it. A page past the end
    /// of the file is free (the growth region), released, or reserved — by this session or, with its free bit
    /// clear, by another user's shared reservation or owner group, which is taken from the map before it is
    /// written (page-05 §9) — as a second ACE user's pages land past the first's reserved, unwritten run (measured).
    /// So a gap is never a malformed map: its pages stay whose they are (<see cref="StepOverTo"/>), and the batch grows the
    /// file over them (<see cref="BatchPublisher"/>).</summary>
    private void EnsurePhysicalAllocation(int page)
    {
        // A page past the largest file is in no database: ACE refuses to allocate it and leaves the file as it was
        // (measured), where growing towards it would buffer pages up to the 2 GiB limit before WritePage refused one.
        if (page > _channel.PageCount && page >= _channel.MaxPageCount)
            throw new InvalidDataException(
                $"The global free map selected page {page}, past the largest file of {_channel.MaxPageCount} pages.");
        StepOverTo(page);
        // One stepped over before, and now handed out, is there to be written from now on as an appended one is.
        if (!_channel.HasPage(page)) _channel.WritePage(page, new byte[_channel.PageSize]);
    }
}
