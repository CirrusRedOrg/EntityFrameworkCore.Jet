using LibRed;
using LibRed.Formats;
using LibRed.IO;
using LibRed.Pages;
using LibRed.Storage;
using Xunit;

namespace LibRed.Core.Tests;

public class UsageMapTests
{
    [Fact]
    public void Inline_usage_map_lists_owned_data_pages()
    {
        using var db = JetDatabase.Open(TestDatabases.NorthwindAccdb);

        var pages = db.OpenTable("MSysObjects").UsageMap.DataPages().ToList();

        Assert.Equal([17, 274, 323], pages);
    }

    [Fact]
    public void Usage_map_excludes_stale_orphan_pages()
    {
        using var db = JetDatabase.Open(TestDatabases.NorthwindAccdb);

        // MSysNavPaneObjectIDs has an orphan page (stale owner stamp) that a naive
        // owner-scan would double-count. The real usage map excludes it, so the decoded
        // row count matches the TDEF's own count exactly.
        var table = db.OpenTable("MSysNavPaneObjectIDs");
        int tdefRows = db.ReadTableDefinition(table.Definition.DefinitionPage).RowCount;

        Assert.Equal(tdefRows, table.Rows().Count());
    }

    [Fact]
    public void Reference_usage_map_rejects_a_record_larger_than_the_format_shape()
    {
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "bad-usage-map-");
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var table = db.OpenTable("MSysObjects");
            PageBuffer tdef = table.Channel.ReadPage(table.Definition.DefinitionPage);
            (int mapRow, int mapPage) = tdef.ReadRecordPointer(db.Format.TdefOwnedPagesOffset);
            Assert.Equal(0, mapRow); // row 0 ends at the page boundary, making its length deterministic

            byte[] page = table.Channel.ReadPage(mapPage).Span.ToArray();
            int originalOffset = DataPage.ReadSlot(page, db.Format, 0).Offset;
            int oversizedOffset = originalOffset - sizeof(int);
            DataPage.WriteSlot(page, db.Format, 0, oversizedOffset, RowSlotFlags.None);
            page.AsSpan(oversizedOffset, db.Format.PageSize - oversizedOffset).Clear();
            page[oversizedOffset] = (byte)UsageMapType.Reference;
            table.Channel.WritePage(mapPage, page);

            Assert.Throws<InvalidDataException>(() => table.UsageMap.DataPages().ToList());
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    /// <summary>A bitmap lists exactly the pages its bits mark, wherever it starts, and one marking a page outside the
    /// file is refused, whether its pages are listed or only checked.</summary>
    [Fact]
    public void A_bitmap_lists_each_page_it_marks_and_refuses_one_outside_the_file()
    {
        byte[][] bitmaps =
        [
            [], [0x00], [0xFF], [0x01], [0x80], [0x00, 0x00, 0x10, 0x00], [0xFF, 0x00, 0xFF], [0x80, 0xFF, 0x7F],
            [.. new byte[70], 0x04, .. new byte[70]], [0x02, .. new byte[100], 0x40],
        ];
        foreach (byte[] bitmap in bitmaps)
            foreach (int start in (int[])[-8, 0, 1, 2, 5, 8, 4096])
            {
                int[] marked = [.. Enumerable.Range(0, bitmap.Length * 8)
                    .Where(bit => (bitmap[bit / 8] >> (bit % 8) & 1) != 0).Select(bit => start + bit)];
                int last = marked.Length == 0 ? start : marked[^1];
                Assert.Equal(marked.Length == 0 ? -1 : last - start, BitmapBits.LastSetBit(bitmap));

                foreach (int? pageCount in (int?[])[null, last - 1, last, last + 1, last + 2])
                {
                    var pages = new List<int>();
                    void List() => BitmapBits.AppendPages(pages, bitmap, start, pageCount, "The map");
                    void Check() => BitmapBits.CheckPages(bitmap, start, pageCount, "The map");
                    if (Array.Exists(marked, page => page < 0 || pageCount is { } count && (page <= 1 || page >= count)))
                    {
                        Assert.Throws<InvalidDataException>(List);
                        Assert.Throws<InvalidDataException>(Check);
                        continue;
                    }
                    List();
                    Check();
                    Assert.Equal(marked, pages);
                }
            }
    }

    /// <summary>A run of bits is copied to any place in another bitmap, keeping what is set there, and the n-th set bit
    /// is found, as going bit by bit has it.</summary>
    [Fact]
    public void A_bitmap_copies_a_run_and_finds_its_nth_bit_as_bit_by_bit()
    {
        var random = new Random(20261222);
        for (int run = 0; run < 20_000; run++)
        {
            bool[] bits = Random(), target = Random();
            byte[] bitmap = Pack(bits), copied = Pack(target);

            int[] set = [.. Enumerable.Range(0, bits.Length).Where(i => bits[i])];
            for (int n = 0; n <= set.Length; n++)
                Assert.Equal(n < set.Length ? set[n] : -1, BitmapBits.SetBitAfter(bitmap, n));

            int from = random.Next(0, bits.Length + 1), to = random.Next(0, target.Length + 1);
            int count = random.Next(0, Math.Min(bits.Length - from, target.Length - to) + 1);
            for (int i = 0; i < count; i++) target[to + i] |= bits[from + i];
            BitmapBits.Copy(bitmap, from, count, copied, to);
            Assert.Equal(Pack(target), copied);
        }

        bool[] Random()
        {
            int density = random.Next(1, 20);
            return [.. Enumerable.Range(0, 8 * random.Next(1, 40)).Select(_ => random.Next(density) == 0)];
        }

        static byte[] Pack(bool[] bits)
        {
            var bytes = new byte[bits.Length / 8];
            for (int i = 0; i < bits.Length; i++)
                if (bits[i]) bytes[i / 8] |= (byte)(1 << (i % 8));
            return bytes;
        }
    }

    [Fact]
    public void Exact_empty_reference_usage_map_remains_valid()
    {
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "empty-reference-map-");
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var table = db.OpenTable("MSysObjects");
            PageBuffer tdef = table.Channel.ReadPage(table.Definition.DefinitionPage);
            int mapPage = tdef.ReadRecordPointer(db.Format.TdefOwnedPagesOffset).Page;
            byte[] page = table.Channel.ReadPage(mapPage).Span.ToArray();
            int offset = DataPage.ReadSlot(page, db.Format, 0).Offset;
            Assert.Equal(db.Format.UsageMapReferenceRecordSize, db.Format.PageSize - offset);
            UsageMap.NewReferenceRecord(db.Format).CopyTo(page, offset);
            table.Channel.WritePage(mapPage, page);

            Assert.Empty(table.UsageMap.DataPages());
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void Reference_usage_map_rejects_a_pointer_to_a_non_bitmap_page()
    {
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "bad-bitmap-pointer-");
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var table = db.OpenTable("MSysObjects");
            PageBuffer tdef = table.Channel.ReadPage(table.Definition.DefinitionPage);
            int mapPage = tdef.ReadRecordPointer(db.Format.TdefOwnedPagesOffset).Page;
            byte[] page = table.Channel.ReadPage(mapPage).Span.ToArray();
            int offset = DataPage.ReadSlot(page, db.Format, 0).Offset;
            Span<byte> record = page.AsSpan(offset, db.Format.UsageMapReferenceRecordSize);
            UsageMap.NewReferenceRecord(db.Format).CopyTo(record);
            UsageMap.WriteReferencePointer(record, 0, db.Format, mapPage); // data page, not 0x05
            table.Channel.WritePage(mapPage, page);

            Assert.Throws<InvalidDataException>(() => table.UsageMap.DataPages().ToList());
        }
        finally { TemporaryDatabase.Delete(path); }
    }
}