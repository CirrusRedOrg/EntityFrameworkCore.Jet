using LibRed.Catalog;
using LibRed.Formats;
using LibRed.IO;
using LibRed.Pages;
using System.Buffers.Binary;

namespace LibRed.Storage;

/// <summary>
/// Enumerates the data pages that belong to a table by reading its owned-pages usage map.
/// </summary>
/// <remarks>
/// The TDEF holds a pointer (row + page) to the usage-map record. An inline map
/// (<see cref="UsageMapType.Inline"/>) stores a start page and a bitmap where bit i marks page (startPage + i)
/// as owned. A reference map (<see cref="UsageMapType.Reference"/>, for very large tables) instead stores a list
/// of pointers to dedicated bitmap pages (page type 0x0105); pointer k's bitmap covers the page range starting
/// at k * <see cref="JetFormatBase.UsageMapPagesPerBitmapPage"/>.
/// </remarks>
internal sealed class UsageMap(PageChannel channel, TableDefinition? table = null)
{
    /// <summary>Builds the global map page: two full-width inline maps. Row 0 is the free map — pages &lt;
    /// <paramref name="usedPages"/> are used (bit 0); pages from there to the map's reach are marked <b>free</b>
    /// (bit 1), pre-declaring space beyond the file end so an allocator (LibRed's or Access's) grabs a "free" page
    /// and grows the file. Row 1 is the released map, empty, as real files carry.</summary>
    internal static byte[] BuildGlobalMapPage(JetFormatBase format, int usedPages)
    {
        // The holder's owner field reads 1 on the global map page (observed), where a table's usage-map page has 0.
        byte[] page = UsageMap.NewMapPage(format, mapCount: 2, owner: 1);

        Span<byte> freeMap = UsageMap.InlineBits(
            page.AsSpan(DataPage.ReadSlot(page, format, 0).Offset, format.UsageMapInlineRecordSize), format); // row 0's
        for (int p = usedPages; p < format.UsageMapInlineBitmapSize * 8; p++)
            BitmapBits.Set(freeMap, p, true);
        return page;
    }

    private readonly PageChannel _channel = channel;
    private readonly TableDefinition? _table = table;

    private int DefinitionPage => _table?.DefinitionPage
        ?? throw new InvalidOperationException("A table definition is required to enumerate its data pages.");

    /// <summary>The (row, page) of the table's map whose TDEF pointer is at <paramref name="pointerOffset"/>.</summary>
    internal (int Row, int Page) Pointer(int pointerOffset) => _channel.ReadPageShared(DefinitionPage).ReadRecordPointer(pointerOffset);

    /// <summary>Yields the page numbers of every data page owned by the table, in ascending order.</summary>
    public IEnumerable<int> DataPages(Dictionary<int, ReadOnlyMemory<byte>>? images = null) =>
        PagesAt(_channel.Format.TdefOwnedPagesOffset, images);

    /// <summary>Yields the table's data pages that still have room for a row, in ascending order — the
    /// free-pages map. A strict subset of <see cref="DataPages"/>, and normally just the page currently
    /// being appended to, so it is the map to consult when looking for somewhere to put a new row.</summary>
    public IEnumerable<int> FreeDataPages() => PagesAt(_channel.Format.TdefFreePagesOffset);

    /// <summary>The highest-numbered data page the table owns, or -1 when it owns none.</summary>
    public int MaxDataPage() => EdgeDataPage(_channel.Format.TdefOwnedPagesOffset, fromEnd: true);

    /// <summary>The lowest-numbered page the table's free-pages map marks, or -1 when it marks none.</summary>
    public int MinFreeDataPage() => EdgeDataPage(_channel.Format.TdefFreePagesOffset, fromEnd: false);

    /// <summary>The last (<paramref name="fromEnd"/>) or first page of the TDEF's map at
    /// <paramref name="pointerOffset"/>.</summary>
    /// <remarks>
    /// Scans the bitmap from one end rather than enumerating <see cref="DataPages"/> and taking the extreme:
    /// callers ask this on every page allocation and on every delete that empties a page, and materializing
    /// every owned page each time would make a bulk load quadratic. Cost here is bounded by the bitmap size,
    /// not the table's page count. Both ends share this walk so only the scan direction differs.
    /// </remarks>
    private int EdgeDataPage(int pointerOffset, bool fromEnd)
    {
        JetFormatBase format = _channel.Format;
        (int row, int page) = Pointer(pointerOffset);
        ReadOnlySpan<byte> record = ReadRecordAt(row, page);

        if (RecordType(record) == UsageMapType.Inline)
        {
            int bit = EdgeSetBit(record[format.UsageMapInlineHeaderSize..], fromEnd);
            return bit < 0 ? -1 : StartPage(record, format) + bit;
        }

        for (int k = 0; k < format.UsageMapReferenceSlots; k++)
        {
            int e = fromEnd ? format.UsageMapReferenceSlots - 1 - k : k;
            int bitmapPage = ReferencePointer(record, e, format);
            if (bitmapPage == 0) continue;

            int found = EdgeSetBit(BitmapPageBits(ReadBitmapPage(_channel, bitmapPage).Span, format), fromEnd);
            if (found >= 0) return e * format.UsageMapPagesPerBitmapPage + found;
        }
        return -1;
    }

    private static int EdgeSetBit(ReadOnlySpan<byte> bitmap, bool fromEnd) =>
        fromEnd ? BitmapBits.LastSetBit(bitmap) : BitmapBits.NextSetBit(bitmap, 0);

    /// <summary>Reads the usage map whose (row, page) pointer sits at <paramref name="pointerOffset"/> in
    /// the TDEF. Both maps share the same pointer shape and record format.</summary>
    private IEnumerable<int> PagesAt(int pointerOffset, Dictionary<int, ReadOnlyMemory<byte>>? images = null)
    {
        PageBuffer definition = _channel.ReadPageShared(DefinitionPage);
        if (images is not null) images[DefinitionPage] = definition.Data;
        (int row, int page) = definition.ReadRecordPointer(pointerOffset);
        return PagesInMap(row, page, images);
    }

    /// <summary>The pages recorded by the usage map at a <paramref name="mapPage"/>:<paramref name="mapRow"/>
    /// pointer. The TDEF's own two maps come through here (<see cref="DataPages"/>, <see cref="FreeDataPages"/>),
    /// and so does every other map reached by an explicit pointer — a long-value column's owned and free maps,
    /// whose pointers sit in the TDEF keyed by column id, and an index's own map.</summary>
    public IEnumerable<int> PagesInMap(int mapRow, int mapPage, Dictionary<int, ReadOnlyMemory<byte>>? images = null) =>
        PagesInRecord(_channel, ReadRecordAt(mapRow, mapPage, images), _channel.PageCount, "A usage map", images);

    /// <summary>The pages a map <paramref name="record"/> marks, inline or reference form. Pointer k's bitmap covers
    /// the page range starting at k * UsageMapPagesPerBitmapPage; a zero pointer means the range has no pages in the
    /// map, and a bitmap page belongs to one range only. A page at or past <paramref name="rejectBeyond"/> is
    /// corruption; null keeps every bit, for a map that may name pages past the file's end (see
    /// <see cref="BitmapBits.AppendPages"/>). <paramref name="what"/> names the map in the messages.</summary>
    internal static List<int> PagesInRecord(PageChannel channel, ReadOnlySpan<byte> record, int? rejectBeyond, string what,
        Dictionary<int, ReadOnlyMemory<byte>>? images = null)
    {
        var pages = new List<int>();
        ReadPages(channel, record, rejectBeyond, what, images, pages);
        return pages;
    }

    /// <summary>Checks the map at a <paramref name="mapPage"/>:<paramref name="mapRow"/> pointer as
    /// <see cref="PagesInMap"/> does, for a caller about to write to it: every page it marks is still proven, from the
    /// bits, without listing them — which would make storing a table's long values quadratic.</summary>
    public void CheckMap(int mapRow, int mapPage) =>
        ReadPages(_channel, ReadRecordAt(mapRow, mapPage), _channel.PageCount, "A usage map", images: null, pages: null);

    /// <summary>Whether the map <paramref name="record"/>, in either form, marks <paramref name="page"/>: null where it
    /// has no bit for it.</summary>
    internal static bool? Marks(PageChannel channel, ReadOnlySpan<byte> record, int page)
    {
        JetFormatBase format = channel.Format;
        if (RecordType(record) == UsageMapType.Inline)
        {
            int bit = page - StartPage(record, format);
            ReadOnlySpan<byte> bits = record[format.UsageMapInlineHeaderSize..];
            return bit >= 0 && bit < bits.Length * 8 ? BitmapBits.Get(bits, bit) : null;
        }
        int slot = page / format.UsageMapPagesPerBitmapPage;
        if (slot >= format.UsageMapReferenceSlots) return null;
        int bitmap = ReferencePointer(record, slot, format);
        return bitmap != 0
            ? BitmapBits.Get(BitmapPageBits(ReadBitmapPage(channel, bitmap).Span, format), page % format.UsageMapPagesPerBitmapPage)
            : null;
    }

    // Checks every bitmap of the record, and adds its pages to pages unless that is null.
    private static void ReadPages(PageChannel channel, ReadOnlySpan<byte> record, int? rejectBeyond, string what,
        Dictionary<int, ReadOnlyMemory<byte>>? images, List<int>? pages)
    {
        JetFormatBase format = channel.Format;
        void Read(ReadOnlySpan<byte> bits, int basePage)
        {
            if (pages is null) BitmapBits.CheckPages(bits, basePage, rejectBeyond, what);
            else BitmapBits.AppendPages(pages, bits, basePage, rejectBeyond, what);
        }
        if (RecordType(record) == UsageMapType.Inline)
        {
            Read(record[format.UsageMapInlineHeaderSize..], StartPage(record, format));
            return;
        }

        var bitmapPages = new HashSet<int>();
        for (int e = 0; e < format.UsageMapReferenceSlots; e++)
        {
            int bitmapPage = ReferencePointer(record, e, format);
            if (bitmapPage == 0) continue;
            if (!bitmapPages.Add(bitmapPage))
                throw new InvalidDataException($"{what} repeats bitmap page {bitmapPage}.");
            PageBuffer bitmap = ReadBitmapPage(channel, bitmapPage);
            if (images is not null) images[bitmapPage] = bitmap.Data;
            Read(BitmapPageBits(bitmap.Span, format), e * format.UsageMapPagesPerBitmapPage);
        }
    }

    /// <summary>Drops the cache when the owned-pages map at <paramref name="owned"/>, as a Jet user has it cached, does not
    /// have <paramref name="page"/>, a page of the owner's: another user has added it since this connection read the map.
    /// Asked before the page is given back — the map, behind, would seem to have let it go already and keep it
    /// (<see cref="SetBit"/>), the page in use and free at once — and as a row goes on one.</summary>
    internal void CatchUpWith((int Row, int Page) owned, int page)
    {
        if (_channel.UserNumber is not null && Marks(_channel, ReadRecordAt(owned.Row, owned.Page), page) != true)
            _channel.DropCache();
    }

    /// <summary>The usage-map record a (row, page) pointer out of a TDEF names: <see cref="ReadRecord"/>, and on top
    /// of it an owner-zero holder — a table's, an index's and a long-value column's maps all live on usage-map
    /// pages that belong to no table.</summary>
    /// <remarks>Both halves of the pointer come out of the TDEF, so both are corruption when wrong. Unchecked,
    /// the page number reached the channel as an out-of-range read and the row number reached GetRow as an
    /// index.</remarks>
    internal ReadOnlySpan<byte> ReadRecordAt(int mapRow, int mapPage, Dictionary<int, ReadOnlyMemory<byte>>? images = null)
    {
        (PageBuffer page, _, DataPage.RowSlot slot) = ReadRecord(_channel, mapRow, mapPage, "Usage-map pointer");
        if (DataPage.ReadOwner(page.Span, _channel.Format) != 0)
            throw new InvalidDataException(
                $"Usage-map pointer {mapPage}:{mapRow} does not target an owner-zero usage-map data page.");
        if (images is not null) images[mapPage] = page.Data;
        return page.Slice(slot.Offset, slot.Length);
    }

    /// <summary>
    /// The usage-map record a (row, page) pointer names, after proving the pointer names one: a data page inside the
    /// file, a live, non-empty record on it, and a record of a known type and a valid length. The one place a map
    /// record is located — the TDEF's maps here, page 0's global maps in <see cref="PageAllocator"/>, and every map
    /// <see cref="UsageMap"/> writes; <paramref name="what"/> names the pointer in the messages. The holder
    /// comes back parsed as well, for a writer that repacks it.
    /// </summary>
    internal static (PageBuffer Page, DataPage Holder, DataPage.RowSlot Slot) ReadRecord(
        PageChannel channel, int mapRow, int mapPage, string what)
    {
        JetFormatBase format = channel.Format;
        if (mapPage <= 0 || mapPage >= channel.PageCount)
            throw new InvalidDataException(
                $"{what} names page {mapPage}, outside the file's 1..{channel.PageCount - 1} range.");

        PageBuffer page = channel.ReadPageShared(mapPage);
        if (PageHeader.ReadType(page.Span) != PageType.DataPage)
            throw new InvalidDataException($"{what} names page {mapPage}, which is not a data page.");
        var holder = new DataPage();
        holder.Read(page, format);
        if (mapRow < 0 || mapRow >= holder.RowCount)
            throw new InvalidDataException($"{what} names row {mapPage}:{mapRow}, which does not exist.");
        DataPage.RowSlot slot = holder.Rows[mapRow];
        if (slot.IsDeleted || slot.HasOverflow || slot.Length == 0)
            throw new InvalidDataException($"{what} names row {mapPage}:{mapRow}, which is deleted, overflowed, or empty.");

        ReadOnlySpan<byte> record = page.Slice(slot.Offset, slot.Length);
        switch (RecordType(record))
        {
            case UsageMapType.Inline:
                if (record.Length < format.UsageMapInlineHeaderSize)
                    throw new InvalidDataException(
                        $"An inline usage-map record must contain its {format.UsageMapInlineHeaderSize}-byte header.");
                break;
            case UsageMapType.Reference:
                if (record.Length != format.UsageMapReferenceRecordSize)
                    throw new InvalidDataException(
                        $"A reference usage-map record must be exactly {format.UsageMapReferenceRecordSize} bytes; got {record.Length}.");
                break;
            default:
                throw new InvalidDataException($"{what} names a usage map of unknown type 0x{record[0]:X2}.");
        }
        return (page, holder, slot);
    }

    /// <summary>A record's <see cref="UsageMapType"/>, its first byte.</summary>
    internal static UsageMapType RecordType(ReadOnlySpan<byte> record) => (UsageMapType)record[0];

    /// <summary>A new inline record starting at <paramref name="startPage"/> with <paramref name="bitmapBytes"/> bytes
    /// of bitmap, every bit clear.</summary>
    internal static byte[] NewInlineRecord(JetFormatBase format, int startPage, int bitmapBytes)
    {
        var record = new byte[format.UsageMapInlineHeaderSize + bitmapBytes];
        record[0] = (byte)UsageMapType.Inline;
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(format.UsageMapStartPageOffset, sizeof(int)), startPage);
        return record;
    }

    /// <summary>A new reference record with no bitmap pages.</summary>
    internal static byte[] NewReferenceRecord(JetFormatBase format)
    {
        var record = new byte[format.UsageMapReferenceRecordSize];
        record[0] = (byte)UsageMapType.Reference;
        return record;
    }

    /// <summary>An inline record's bitmap — what follows its header.</summary>
    internal static Span<byte> InlineBits(Span<byte> record, JetFormatBase format) =>
        record[format.UsageMapInlineHeaderSize..];

    /// <summary>An inline record's start page.</summary>
    internal static int StartPage(ReadOnlySpan<byte> record, JetFormatBase format) =>
        BinaryPrimitives.ReadInt32LittleEndian(record.Slice(format.UsageMapStartPageOffset, sizeof(int)));

    /// <summary>A reference record's pointer for range <paramref name="slot"/>; 0 when the range has no bitmap page.</summary>
    internal static int ReferencePointer(ReadOnlySpan<byte> record, int slot, JetFormatBase format) =>
        BinaryPrimitives.ReadInt32LittleEndian(record.Slice(ReferencePointerOffset(slot, format), sizeof(int)));

    /// <summary>Writes a reference record's pointer for range <paramref name="slot"/>.</summary>
    internal static void WriteReferencePointer(Span<byte> record, int slot, JetFormatBase format, int bitmapPage) =>
        BinaryPrimitives.WriteInt32LittleEndian(record.Slice(ReferencePointerOffset(slot, format), sizeof(int)), bitmapPage);

    private static int ReferencePointerOffset(int slot, JetFormatBase format) =>
        format.UsageMapReferencePointersOffset + slot * sizeof(int);

    /// <summary>
    /// The dedicated bitmap page (type 0x0105) a reference record's pointer names, after proving it is one: inside the
    /// file and carrying the bitmap page type. The pointer comes out of the file, so this is the one check every
    /// reader and writer makes before trusting it — the spec states it as mandatory "before any bitmap is expanded
    /// into page numbers", and a writer that skipped it OR'd a bit into an ordinary data, TDEF or index page. Bytes
    /// 2..3 are not checked: ACE does not read them, and keeps whatever they hold (verified).
    /// The bytes are the channel's shared copy; a writer copies them before changing any.
    /// </summary>
    internal static PageBuffer ReadBitmapPage(PageChannel channel, int pageNumber)
    {
        if (pageNumber <= 0 || pageNumber >= channel.PageCount)
            throw new InvalidDataException(
                $"Usage map names bitmap page {pageNumber}, outside the file's 1..{channel.PageCount - 1} range.");
        PageBuffer page = channel.ReadPageShared(pageNumber);
        if (PageHeader.ReadType(page.Span) != PageType.PageUsageBitmap)
            throw new InvalidDataException(
                $"Page {pageNumber} is named as a usage bitmap but is not a bitmap page (type 0x0105).");
        return page;
    }

    /// <summary>A bitmap page's bits — what follows its header.</summary>
    internal static ReadOnlySpan<byte> BitmapPageBits(ReadOnlySpan<byte> page, JetFormatBase format) =>
        page[format.UsageMapBitmapPageHeaderSize..];

    /// <summary>A bitmap page's bits, writable — over a page copy the caller will write back.</summary>
    internal static Span<byte> BitmapPageBits(byte[] page, JetFormatBase format) =>
        page.AsSpan(format.UsageMapBitmapPageHeaderSize);

    /// <summary>A fresh, empty dedicated bitmap page (type 0x0105).</summary>
    internal static byte[] NewBitmapPage(JetFormatBase format)
    {
        var bitmap = new byte[format.PageSize];
        PageHeader.WriteType(bitmap, PageType.PageUsageBitmap);
        return bitmap;
    }

    /// <summary>A usage-map data page holding <paramref name="mapCount"/> empty full-width inline records —
    /// what Access writes for a fresh table that has no data page yet. Each record is <c>[0x00][startPage = 0]
    /// [all-zero bitmap]</c>, row 0 nearest the page end. A table's map page belongs to no table (owner 0); the
    /// global maps' holder carries <paramref name="owner"/> 1.</summary>
    internal static byte[] NewMapPage(JetFormatBase format, int mapCount, uint owner = 0)
    {
        byte[] page = DataPage.NewPage(format, owner);
        // An all-zero record is an empty inline map: inline type, start page 0, zero bitmap.
        var records = Enumerable.Range(0, mapCount).Select(_ => (ReadOnlyMemory<byte>)new byte[format.UsageMapInlineRecordSize]).ToArray();
        DataPage.LayRows(page, format, records, new RowSlotFlags[mapCount]);
        return page;
    }

    /// <summary>How many empty full-width inline records, each with its directory slot, fit in
    /// <paramref name="freeBytes"/> of a usage-map page.</summary>
    internal static int RecordsFitting(JetFormatBase format, int freeBytes) =>
        freeBytes / (format.UsageMapInlineRecordSize + format.DataRowDirectoryEntrySize);

    /// <summary>Sets or clears the bit for <paramref name="targetPage"/> in the usage map at record
    /// <paramref name="mapRow"/> on <paramref name="mapPage"/>.</summary>
    /// <remarks>
    /// Handles both map types. An inline map is grown in place while its record still fits the page; once it
    /// cannot, the map is converted to a reference map — exactly Access's own threshold. A free-pages map is no
    /// different from an owned one here (measured).
    /// </remarks>
    /// <param name="mapRow">The map's record.</param>
    /// <param name="mapPage">The page holding it.</param>
    /// <param name="targetPage">The page whose bit it is.</param>
    /// <param name="set">Whether the bit is set or cleared.</param>
    /// <param name="locked">The map's page is locked and the record is read under the lock: true only for the call
    /// this method makes of itself once it has found the bit is to change.</param>
    public void SetBit(int mapRow, int mapPage, int targetPage, bool set, bool locked = false)
    {
        JetFormatBase format = _channel.Format;
        // The pointer comes out of the file, so the record is located as every reader locates it: a live, non-empty
        // record of a known type and a valid length, or corruption said as such. This writer used to index the slot
        // list bare and fall through on an unknown type byte, mangling the record in place.
        (PageBuffer shared, DataPage holder, DataPage.RowSlot slot) = ReadRecord(_channel, mapRow, mapPage, "Usage-map pointer");
        byte[] page = shared.Span.ToArray();
        int mapOffset = slot.Offset;

        if (RecordType(page.AsSpan(mapOffset)) == UsageMapType.Reference)
        {
            SetReferenceBit(page, mapPage, mapOffset, targetPage, set);
            return;
        }

        int headerSize = format.UsageMapInlineHeaderSize;
        int startPage = StartPage(page.AsSpan(mapOffset), format);
        int bitmapBits = (slot.Length - headerSize) * 8;
        int bitIndex = targetPage - startPage;

        // A bit that already reads as asked leaves the map's page alone: ACE locks a usage-map page only when a bit
        // of it changes (measured: a row deleted from a data page whose free-space bit is set takes no lock on the
        // table's map page — a catalog table's row among them — and one that sets the bit does).
        if (bitIndex >= 0 && bitIndex < bitmapBits && BitmapBits.Get(InlineBits(page.AsSpan(mapOffset, slot.Length), format), bitIndex) == set)
            return;

        // The bit is to change: the page is locked and the record read again under the lock, as ACE locks a page,
        // reads it from the file and then changes it (locking.md §6.2) — another user may have changed the map since
        // this connection last read it.
        if (!locked)
        {
            _channel.LockForUpdate(mapPage);
            SetBit(mapRow, mapPage, targetPage, set, locked: true);
            return;
        }

        // The inline bitmap covers pages [startPage, startPage + bitmapBits). Clearing a bit outside that
        // window is a no-op — it is already 0.
        if (bitIndex < 0 || bitIndex >= bitmapBits)
        {
            if (!set) return;

            // A map that marks no page has nothing to keep, so ACE re-bases it on the target, rounded down to a
            // byte, rather than growing or sliding it — owned, free, index and long-value maps alike (verified: a
            // table whose first page is 605 / 1151 / 1535 starts its maps at 600 / 1144 / 1528, and a free map
            // emptied by a filled page moves to the next tail's byte, not to a 512-page boundary).
            if (!InlineBits(page.AsSpan(mapOffset, slot.Length), format).ContainsAnyExcept((byte)0))
            {
                BinaryPrimitives.WriteInt32LittleEndian(
                    page.AsSpan(mapOffset + format.UsageMapStartPageOffset, sizeof(int)), targetPage / 8 * 8);
                bitIndex = targetPage % 8;
            }
            // A map that marks a page cannot slide: asked for a page below its start, it converts to a reference
            // map (verified: a table whose owned map was re-based on 600, given 42, 44 and 45, holds them in a
            // reference map; a free-pages map at a table's tail near page 1140, given a page near 340, likewise).
            // Asked for one past its end, it grows, a free-pages map too (measured: a DELETE of every seventh row
            // of a one-row-a-page table grows the free-pages map from start page 0, 69 to 77, 89 and 477 bytes).
            else if (bitIndex < 0)
            {
                SetAsReference();
                return;
            }
        }

        // When Access needs to mark a page beyond the window it grows the bitmap record in place (still
        // inline, same startPage), extending it in UsageMapInlineGrowthSize steps.
        if (bitIndex >= bitmapBits)
        {
            int neededBitmapBytes = InlineBitmapBytes(format, bitIndex + 1);
            byte[] grownRecord = new byte[headerSize + neededBitmapBytes]; // extra bitmap bytes stay zero
            page.AsSpan(mapOffset, slot.Length).CopyTo(grownRecord);

            byte[]? grown = ReplaceMapRecord(page, holder, format, mapRow, grownRecord, out mapOffset);
            if (grown is null || DataPage.ReadFreeSpace(grown, format) < format.UsageMapHolderReserve)
            {
                // The record can no longer grow within its page, keeping the holder's reserve free as ACE does
                // (verified: a key-less table's owned map ends inline at 4005 bytes, 4 left, rather than 4009):
                // switch to a reference map and retry there.
                SetAsReference();
                return;
            }

            page = grown;
        }

        BitmapBits.Set(InlineBits(page.AsSpan(mapOffset), format), bitIndex, set);
        _channel.WritePage(mapPage, page);

        void SetAsReference()
        {
            ConvertInlineToReference(mapPage, mapRow);
            (PageBuffer converted, _, DataPage.RowSlot reference) = ReadRecord(_channel, mapRow, mapPage, "Usage-map pointer");
            SetReferenceBit(converted.Span.ToArray(), mapPage, reference.Offset, targetPage, set);
        }
    }

    /// <summary>Sets or clears <paramref name="targetPage"/>'s bit in a reference map: pointer slot
    /// <c>targetPage / UsageMapPagesPerBitmapPage</c> names the bitmap page holding it. A slot's bitmap page is
    /// allocated lazily, only when a bit in its range is first set.</summary>
    private void SetReferenceBit(byte[] page, int mapPage, int mapOffset, int targetPage, bool set)
    {
        JetFormatBase format = _channel.Format;
        int pagesPerBitmap = format.UsageMapPagesPerBitmapPage;
        int slot = targetPage / pagesPerBitmap;
        if (slot >= format.UsageMapReferenceSlots)
            throw new NotSupportedException(
                $"Page {targetPage} lies past the {format.UsageMapReferenceSlots} bitmap slots a usage map can address (Jet's 2 GB file limit).");

        Span<byte> record = page.AsSpan(mapOffset);
        int bitmapPage = ReferencePointer(record, slot, format);
        if (bitmapPage == 0)
        {
            if (!set) return; // the bit is already clear — no need to materialize the bitmap page
            // The record is to change: its page is locked and read again under the lock, as ACE's is — another user
            // may have given the slot its bitmap page meanwhile.
            _channel.LockForUpdate(mapPage);
            page = _channel.ReadPage(mapPage).Span.ToArray();
            record = page.AsSpan(mapOffset);
            bitmapPage = ReferencePointer(record, slot, format);
        }
        if (bitmapPage == 0)
        {
            bitmapPage = AllocateBitmapPage(slot);
            WriteReferencePointer(record, slot, format, bitmapPage);
            _channel.WritePage(mapPage, page);
        }

        // The pointer comes out of the file, so the page is proven to be a bitmap page before a bit goes into it. It is
        // locked before it is read.
        _channel.LockForUpdate(bitmapPage);
        byte[] bitmap = ReadBitmapPage(_channel, bitmapPage).Span.ToArray();
        BitmapBits.Set(BitmapPageBits(bitmap, format), targetPage % pagesPerBitmap, set);
        _channel.WritePage(bitmapPage, bitmap);
    }

    /// <summary>Zeroes the bitmap of every dedicated bitmap page a reference-form <paramref name="record"/> names,
    /// leaving each page's header, and returns them; nothing for an inline record. ACE does this both when it
    /// clears the global released-pages map at close and when it retires a dropped object's map — even the table's
    /// own owned map, whose bits an inline record keeps.</summary>
    internal List<int> ClearBitmapPages(ReadOnlySpan<byte> record)
    {
        JetFormatBase format = _channel.Format;
        var pages = new List<int>();
        if (RecordType(record) != UsageMapType.Reference) return pages;
        for (int slot = 0; slot < format.UsageMapReferenceSlots; slot++)
        {
            int bitmapPage = ReferencePointer(record, slot, format);
            if (bitmapPage == 0) continue;
            byte[] bitmap = ReadBitmapPage(_channel, bitmapPage).Span.ToArray();
            BitmapPageBits(bitmap, format).Clear();
            _channel.WritePage(bitmapPage, bitmap);
            pages.Add(bitmapPage);
        }
        return pages;
    }

    /// <summary>Allocates and initialises an empty dedicated usage-bitmap page (type 0x0105) for reference slot
    /// <paramref name="slot"/>: the shared reservation's next page; with none, the lowest page not in use — free in the
    /// global map, or held by an owner's group — from the slot's range on (measured: a table's owned map turned
    /// reference form takes the lowest free page; with none free, the page an index's group holds; its second range's
    /// bitmap, the first page of that range not in use; a DELETE's free-pages map, the reservation's pages). A free page
    /// opens the reservation round it, whose pages the next rows take.</summary>
    private int AllocateBitmapPage(int slot)
    {
        int pageNumber = _channel.Allocator.Allocate(rangeStart: slot * _channel.Format.UsageMapPagesPerBitmapPage);
        _channel.WritePage(pageNumber, NewBitmapPage(_channel.Format));
        return pageNumber;
    }

    /// <summary>
    /// Rewrites an inline usage map as a reference map: every page the inline bitmap marked is re-marked in a
    /// dedicated bitmap page, and the record shrinks to the fixed-size pointer table. Bits are grouped by slot
    /// so each bitmap page is written once rather than once per page.
    /// </summary>
    private void ConvertInlineToReference(int mapPage, int mapRow)
    {
        JetFormatBase format = _channel.Format;
        (PageBuffer shared, _, DataPage.RowSlot slot) = ReadRecord(_channel, mapRow, mapPage, "Usage-map pointer");
        byte[] page = shared.Span.ToArray();

        int headerSize = format.UsageMapInlineHeaderSize;
        int startPage = StartPage(page.AsSpan(slot.Offset), format);
        ReadOnlySpan<byte> bitmap = page.AsSpan(slot.Offset + headerSize, slot.Length - headerSize);

        // Every bit kept, as above: this is re-expressing a map the file already holds, not reading one.
        var marked = new List<int>();
        BitmapBits.AppendPages(marked, bitmap, startPage, rejectBeyond: null, "An inline usage map");

        byte[] record = NewReferenceRecord(format);

        int pagesPerBitmap = format.UsageMapPagesPerBitmapPage;
        foreach (IGrouping<int, int> group in marked.GroupBy(p => p / pagesPerBitmap))
        {
            if (group.Key >= format.UsageMapReferenceSlots)
                throw new NotSupportedException(
                    $"Page {group.First()} lies past the {format.UsageMapReferenceSlots} bitmap slots a usage map can address (Jet's 2 GB file limit).");

            int bitmapPage = AllocateBitmapPage(group.Key);
            byte[] bits = _channel.ReadPage(bitmapPage).Span.ToArray();
            foreach (int ownedPage in group)
                BitmapBits.Set(BitmapPageBits(bits, format), ownedPage % pagesPerBitmap, true);
            _channel.WritePage(bitmapPage, bits);
            WriteReferencePointer(record, group.Key, format, bitmapPage);
        }

        // Re-read: allocating bitmap pages above may have grown the file, though not this page.
        (PageBuffer fresh, DataPage current, _) = ReadRecord(_channel, mapRow, mapPage, "Usage-map pointer");
        byte[] rewritten = ReplaceMapRecord(fresh.Span.ToArray(), current, format, mapRow, record, out _)
            ?? throw new InvalidOperationException("The reference-map record does not fit its usage-map page.");
        _channel.WritePage(mapPage, rewritten);
    }

    /// <summary>The bitmap bytes an inline record needs to cover <paramref name="pages"/> pages from its start page:
    /// whole bytes, rounded up to <see cref="JetFormatBase.UsageMapInlineGrowthSize"/> steps.</summary>
    internal static int InlineBitmapBytes(JetFormatBase format, int pages)
    {
        int unit = format.UsageMapInlineGrowthSize;
        return (BitmapBits.ByteCount(pages) + unit - 1) / unit * unit;
    }

    /// <summary>Replaces the usage-map record at <paramref name="mapRow"/> with <paramref name="newRecord"/>,
    /// repacking every record on the page from the end backward — the way Access enlarges a table's owned/free
    /// bitmap once it spans past the current window. Records keep their directory order (row 0 nearest the
    /// page end), and are laid over the page as it stands: bytes a moved record vacates are not cleared, as ACE
    /// leaves them. Returns the rewritten page and the record's new offset, or <see langword="null"/> if the
    /// record no longer fits the page.</summary>
    internal static byte[]? ReplaceMapRecord(byte[] page, DataPage holder, JetFormatBase format, int mapRow, byte[] newRecord, out int newOffset)
    {
        int rowCount = holder.Rows.Count;
        var records = new ReadOnlyMemory<byte>[rowCount];
        for (int i = 0; i < rowCount; i++)
            records[i] = page.AsSpan(holder.Rows[i].Offset, holder.Rows[i].Length).ToArray();
        records[mapRow] = newRecord;

        // Carry each slot's flags across, not just its offset. A usage-map page can hold the deleted + overflow
        // tombstone that the index-rebuild recycle deliberately leaves behind (RecycleOwnedMapRow, reproduced
        // byte-for-byte from ACE); rebuilding the entry from the offset alone cleared those two bits and turned
        // that tombstone back into a live zero-length record.
        newOffset = -1;
        byte[] result = [.. page];
        if (!DataPage.LayRows(result, format, records, [.. holder.Rows.Select(DataPage.Flags)])) return null;
        newOffset = DataPage.ReadSlot(result, format, mapRow).Offset;
        return result;
    }

}
