using System.Buffers.Binary;
using LibRed;
using LibRed.Catalog;
using LibRed.Formats;
using LibRed.IO;
using LibRed.Pages;
using LibRed.Storage;
using Xunit;

namespace LibRed.Core.Tests;

public class RowRelocationCorruptionTests
{
    [Theory]
    [InlineData("short-source")]
    [InlineData("page-outside-file")]
    [InlineData("row-outside-page")]
    [InlineData("target-not-hidden")]
    [InlineData("target-is-overflow")]
    [InlineData("target-wrong-owner")]
    public void Corrupt_relocation_is_rejected_during_table_scan(string corruption)
    {
        (string path, RowId source) = CreateRelocatedRow();
        try
        {
            Corrupt(path, source, corruption);

            using var db = JetDatabase.Open(path);
            Table table = db.OpenTable("T");
            Assert.Throws<InvalidDataException>(() => table.Rows().ToList());
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void Corrupt_relocation_is_rejected_during_index_seek()
    {
        (string path, RowId source) = CreateRelocatedRow();
        try
        {
            Corrupt(path, source, "target-not-hidden");

            using var db = JetDatabase.Open(path);
            Table table = db.OpenTable("T");
            IndexDef primaryKey = table.Definition.Indexes.Single(i => i.IsPrimaryKey);
            Assert.Throws<InvalidDataException>(() => table.SeekRows(primaryKey, [3]).ToList());
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void Corrupt_relocation_is_rejected_before_raw_rewrite()
    {
        (string path, RowId source) = CreateRelocatedRow();
        try
        {
            Corrupt(path, source, "target-not-hidden");

            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            Table table = db.OpenTable("T");
            Assert.Throws<InvalidDataException>(() =>
                new RowInserter(table.Channel, table.Definition, databaseCollation: null).RewriteRowRaw(source, [1, 0, 0]));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A pointer naming a row of its own page, which ACE never leaves and LibRed no longer makes: an UPDATE and a DELETE of
    // the row change the page once, with everything they change on it.
    [Theory]
    [InlineData("shorter")]
    [InlineData("longer")]
    [InlineData("deleted")]
    public void A_row_whose_pointer_names_its_own_page_is_updated_and_deleted(string change)
    {
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "reloc-own-page-");
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            db.CreateTable("T",
            [
                new("Id", JetDataType.Int32, 4, IsFixedLength: true),
                new("A", JetDataType.Text, 510, IsFixedLength: false),
                new("B", JetDataType.Text, 510, IsFixedLength: false),
            ], primaryKey: ["Id"]);
            Table table = db.OpenTable("T");
            // Filled so that a longer row does not fit in its own slot beside its moved copy, and does in the copy's.
            for (int i = 1; i <= 8; i++) table.Insert([i, new string('m', 200), null]);
            RowId id = table.Rows().WithIds().Single(r => Convert.ToInt32(r.Values[0]) == 3).Id;

            JetFormatBase format = db.Channel.Format;
            byte[] page = db.Channel.ReadPage(id.Page).Span.ToArray();
            var parsed = new DataPage();
            parsed.Read(db.Channel.ReadPage(id.Page), format);
            int hidden = parsed.RowCount;
            byte[] pointer = new byte[PageBuffer.RecordPointerSize];
            PageBuffer.WriteRecordPointer(pointer, 0, hidden, id.Page);
            ReadOnlyMemory<byte>[] laid = [.. Enumerable.Range(0, hidden).Select(i => (ReadOnlyMemory<byte>)(i == id.Row ? pointer : parsed.GetRow(i).ToArray())), parsed.GetRow(id.Row).ToArray()];
            RowSlotFlags[] flags = [.. Enumerable.Range(0, hidden).Select(i => i == id.Row ? RowSlotFlags.Overflow : RowSlotFlags.None), RowSlotFlags.Deleted];
            Assert.True(DataPage.LayRows(page, format, laid, flags));
            db.Channel.WritePage(id.Page, page);
            Assert.Equal(8, table.Rows().Count());

            string? a = change == "shorter" ? "new" : new string('n', 255), b = change == "shorter" ? null : new string('o', 255);
            if (change == "deleted") table.Delete(id);
            else table.Update(id, [3, a, b]);

            var rows = table.Rows().ToDictionary(r => Convert.ToInt32(r[0]));
            Assert.Equal(change == "deleted" ? 7 : 8, rows.Count);
            if (change == "deleted") Assert.False(rows.ContainsKey(3));
            else Assert.Equal([a, b], rows[3][1..]);
            Assert.All(rows.Where(r => r.Key != 3), r => Assert.Equal(new string('m', 200), r.Value[1]));
            // The copy's bytes go back to the page, unless the row still lies there: a longer one fits there and not its slot.
            (int kept, _) = DataPage.ReadSlot(db.Channel.ReadPage(id.Page).Span, format, hidden);
            (int before, _) = DataPage.ReadSlot(db.Channel.ReadPage(id.Page).Span, format, hidden - 1);
            Assert.Equal(change == "longer", kept < before);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    private static (string Path, RowId Source) CreateRelocatedRow()
    {
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "reloc-corrupt-");
        string mid = new('m', 80), big = new('X', 255);

        using var db = JetDatabase.Open(path, JetOpenMode.Default);
        db.CreateTable("T",
        [
            new("Id", JetDataType.Int32, 4, IsFixedLength: true, IsAutoNumber: true),
            new("A", JetDataType.Text, 510, IsFixedLength: false),
            new("B", JetDataType.Text, 510, IsFixedLength: false),
            new("C", JetDataType.Text, 510, IsFixedLength: false),
        ], primaryKey: ["Id"]);
        Table table = db.OpenTable("T");
        for (int i = 0; i < 7; i++) table.Insert([null, mid, mid, mid]);

        int idIndex = table.Definition.FindColumn("Id")!.Index;
        (RowId source, object?[] old) = table.Rows().WithIds()
            .First(x => Convert.ToInt32(x.Values[idIndex]) == 3);
        var updated = (object?[])old.Clone();
        foreach (string name in new[] { "A", "B", "C" })
            updated[table.Definition.FindColumn(name)!.Index] = big;
        table.Update(source, updated);
        return (path, source);
    }

    private static void Corrupt(string path, RowId source, string corruption)
    {
        JetFormatBase format = TestDatabases.FormatOf(path);
        int pageSize = format.PageSize;
        byte[] file = File.ReadAllBytes(path);
        Span<byte> sourcePage = file.AsSpan(source.Page * pageSize, pageSize);
        (int sourceOffset, RowSlotFlags sourceFlags) = DataPage.ReadSlot(sourcePage, format, source.Row);
        int sourceEnd = source.Row == 0 ? pageSize : DataPage.ReadSlot(sourcePage, format, source.Row - 1).Offset;
        (int targetRow, int targetPageNumber) = PageBuffer.ReadRecordPointer(sourcePage, sourceOffset);

        switch (corruption)
        {
            case "short-source":
                DataPage.WriteSlot(sourcePage, format, source.Row, sourceEnd - 3, sourceFlags);
                break;
            case "page-outside-file":
                PageBuffer.WriteRecordPointer(sourcePage, sourceOffset, row: 0, file.Length / pageSize + 1);
                break;
            case "row-outside-page":
                PageBuffer.WriteRecordPointer(sourcePage, sourceOffset, row: 0xFF, targetPageNumber);
                break;
            case "target-not-hidden":
            case "target-is-overflow":
            case "target-wrong-owner":
                Span<byte> targetPage = file.AsSpan(targetPageNumber * pageSize, pageSize);
                if (corruption == "target-wrong-owner")
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(targetPage[format.DataOwnerOffset..], 2);
                    break;
                }
                (int targetOffset, RowSlotFlags targetFlags) = DataPage.ReadSlot(targetPage, format, targetRow);
                DataPage.WriteSlot(targetPage, format, targetRow, targetOffset, corruption == "target-not-hidden"
                    ? targetFlags & ~RowSlotFlags.Deleted
                    : targetFlags | RowSlotFlags.Deleted | RowSlotFlags.Overflow);
                break;
        }

        File.WriteAllBytes(path, file);
    }
}