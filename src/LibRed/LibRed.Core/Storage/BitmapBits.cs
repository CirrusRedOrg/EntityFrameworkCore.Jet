using System.Buffers.Binary;
using System.Numerics;

namespace LibRed.Storage;

/// <summary>
/// The bits of the format's bitmaps, which all number their bits the same way — bit <c>i</c> of byte <c>n</c> is
/// bit <c>n×8 + i</c>, least significant first: a usage map's (bit <c>k</c> marking page <c>basePage + k</c>,
/// page-05 §9), a row's null bitmap (bit <c>k</c> for column id <c>k</c>, page-01 §5) and an index page's
/// entry-position mask (bit <c>k</c> ending an entry at offset <c>k</c>, page-03-04 §10.2). Every read and write of
/// a bit in any of them comes through here; the caller passes the bitmap without whatever header carried it.
/// </summary>
internal static class BitmapBits
{
    /// <summary>The bytes a bitmap of <paramref name="bits"/> bits takes.</summary>
    public static int ByteCount(int bits) => (bits + 7) >> 3;

    /// <summary>Whether <paramref name="bit"/> is set.</summary>
    public static bool Get(ReadOnlySpan<byte> bitmap, int bit) => (bitmap[bit >> 3] & (1 << (bit & 7))) != 0;

    /// <summary>Sets or clears <paramref name="bit"/>.</summary>
    public static void Set(Span<byte> bitmap, int bit, bool value)
    {
        byte mask = (byte)(1 << (bit & 7));
        if (value) bitmap[bit >> 3] |= mask;
        else bitmap[bit >> 3] &= (byte)~mask;
    }

    /// <summary>The lowest set bit at or above <paramref name="from"/>, or -1 when there is none.</summary>
    public static int NextSetBit(ReadOnlySpan<byte> bitmap, int from)
    {
        int i = from >> 3;
        if (i >= bitmap.Length) return -1;
        int bits = bitmap[i] & (0xFF << (from & 7));
        if (bits == 0)
        {
            int clear = bitmap[++i..].IndexOfAnyExcept((byte)0);
            if (clear < 0) return -1;
            bits = bitmap[i += clear];
        }
        return i * 8 + BitOperations.TrailingZeroCount(bits);
    }

    /// <summary>The set bit with <paramref name="before"/> set bits below it, or -1 when there are not that many.</summary>
    public static int SetBitAfter(ReadOnlySpan<byte> bitmap, int before)
    {
        for (int i = 0; i < bitmap.Length; i += sizeof(ulong))
        {
            ulong bits = Load(bitmap[i..]);
            int count = BitOperations.PopCount(bits);
            if (before >= count)
            {
                before -= count;
                continue;
            }
            for (; before > 0; before--) bits &= bits - 1;
            return i * 8 + BitOperations.TrailingZeroCount(bits);
        }
        return -1;
    }

    // Up to eight bytes from the start of the bitmap, as the number whose bit k is its bit k.
    private static ulong Load(ReadOnlySpan<byte> bitmap)
    {
        if (bitmap.Length >= sizeof(ulong)) return BinaryPrimitives.ReadUInt64LittleEndian(bitmap);
        ulong bits = 0;
        for (int i = 0; i < bitmap.Length; i++) bits |= (ulong)bitmap[i] << (i * 8);
        return bits;
    }

    /// <summary>Sets in <paramref name="target"/>, from bit <paramref name="to"/> on, each bit set among the
    /// <paramref name="count"/> of <paramref name="source"/> from <paramref name="from"/> on. Clears none.</summary>
    public static void Copy(ReadOnlySpan<byte> source, int from, int count, Span<byte> target, int to)
    {
        const int Most = 56; // what eight bytes hold of a run starting at any bit of the first
        for (; count > 0; from += Most, to += Most, count -= Most)
        {
            ulong bits = Load(source[(from >> 3)..]) >> (from & 7) & (1UL << Math.Min(count, Most)) - 1;
            Span<byte> at = target[(to >> 3)..];
            for (bits <<= to & 7; bits != 0; bits >>= 8, at = at[1..]) at[0] |= (byte)bits;
        }
    }

    /// <summary>The highest set bit, or -1 when there is none.</summary>
    public static int LastSetBit(ReadOnlySpan<byte> bitmap)
    {
        int i = bitmap.LastIndexOfAnyExcept((byte)0);
        return i < 0 ? -1 : i * 8 + 31 - BitOperations.LeadingZeroCount((uint)bitmap[i]);
    }

    /// <summary>
    /// Appends the pages a usage-map <paramref name="bitmap"/> marks to <paramref name="pages"/>, once
    /// <see cref="CheckPages"/> has passed them.
    /// </summary>
    /// <param name="pages">Collects the page numbers, in ascending order.</param>
    /// <param name="bitmap">The map's bits, without whatever header carried them.</param>
    /// <param name="basePage">The page bit 0 stands for.</param>
    /// <param name="rejectBeyond">See <see cref="CheckPages"/>.</param>
    /// <param name="what">Names the map in the rejection message.</param>
    public static void AppendPages(
        List<int> pages, ReadOnlySpan<byte> bitmap, int basePage, int? rejectBeyond, string what)
    {
        CheckPages(bitmap, basePage, rejectBeyond, what);
        for (int bit = NextSetBit(bitmap, 0); bit >= 0; bit = NextSetBit(bitmap, bit + 1))
            pages.Add(basePage + bit);
    }

    /// <summary>Rejects a usage-map <paramref name="bitmap"/> that marks a page it cannot: the bits are in page order,
    /// so the lowest and the highest answer for every page between.</summary>
    /// <param name="bitmap">The map's bits, without whatever header carried them.</param>
    /// <param name="basePage">The page bit 0 stands for.</param>
    /// <param name="rejectBeyond">
    /// The file's page count, to reject a bit naming a page outside it — or null to keep every bit.
    /// <para>Which of those is right is a property of the caller, not an oversight. A map <b>read</b> feeds
    /// its numbers straight into page reads, so one outside the file is corruption and says so. A map being
    /// <b>rewritten</b> must keep bits it cannot currently represent: a free map's window slides with the
    /// append tail and can sit above a page it still has to record, so the record widens rather than dropping
    /// them (page-05 §9). Rejecting there is not theoretical — it failed an ordinary DROP TABLE on
    /// <c>complex1.accdb</c>, whose <c>MSysObjects</c> free map starts at page 2288 while its catalog rows
    /// live at page 17.</para>
    /// </param>
    /// <param name="what">Names the map in the rejection message.</param>
    public static void CheckPages(ReadOnlySpan<byte> bitmap, int basePage, int? rejectBeyond, string what)
    {
        int first = NextSetBit(bitmap, 0);
        if (first < 0) return;
        long lowest = (long)basePage + first, highest = (long)basePage + LastSetBit(bitmap);
        // Keeping every bit keeps pages past the file's end, never a page no file can have: a negative one
        // would be taken for a bit index below the bitmap's first byte.
        if (lowest < 0 || highest > int.MaxValue)
            throw new InvalidDataException($"{what} names page {(lowest < 0 ? lowest : highest)}, which no file can hold.");
        if (rejectBeyond is { } pageCount && (lowest <= 1 || highest >= pageCount))
            throw new InvalidDataException(
                $"{what} names page {(lowest <= 1 ? lowest : highest)}, outside the file's 2..{pageCount - 1} range.");
    }
}