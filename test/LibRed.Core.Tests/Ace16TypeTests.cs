using LibRed;
using LibRed.Catalog;
using LibRed.Formats;
using LibRed.Storage;
using System.Text;
using Xunit;

namespace LibRed.Core.Tests;

public class Ace16TypeTests
{
    [Fact]
    public void Database_is_the_newer_ace_format()
    {
        using var db = JetDatabase.Open(TestDatabases.Ace16TypesAccdb);

        // The ACE 16 provider creates the newer format (version byte 0x06).
        Assert.Equal(JetVersion.Version17_2019, db.Format.Version);
        Assert.True(db.Format.IsAccdb);
    }

    [Fact]
    public void Decodes_bigint_columns()
    {
        using var db = JetDatabase.Open(TestDatabases.Ace16TypesAccdb);

        var table = db.OpenTable("T");
        var big = table.Definition.Columns.First(c => c.Name == "Big");
        Assert.Equal(JetDataType.Int64, big.Type);

        var values = table.Rows().Select(r => r[big.Index]).ToList();
        Assert.All(values, v => Assert.IsType<long>(v));
        Assert.Equal([9223372036854775807L, -42L, 0L, 1234567890123456789L], values.Cast<long>());
    }

    [Fact]
    public void Decodes_datetime2_columns_with_subsecond_precision()
    {
        using var db = JetDatabase.Open(TestDatabases.Ace16TypesAccdb);

        var table = db.OpenTable("T");
        var dt = table.Definition.Columns.First(c => c.Name == "Dt");
        Assert.Equal(JetDataType.DateTimeExtended, dt.Type);

        var values = table.Rows().Select(r => (DateTime)r[dt.Index]!).ToList();
        Assert.Equal(
            [
                new DateTime(2020, 6, 15, 13, 45, 30),
                new DateTime(1899, 12, 30, 0, 0, 0),     // the Jet epoch
                new DateTime(2000, 1, 1, 12, 0, 0),
                new DateTime(2021, 3, 4, 9, 8, 7).AddTicks(1234567), // 100-ns precision
            ],
            values);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Different_stored_forms_of_one_instant_have_distinct_keys(bool descending)
    {
        using var fixture = TemporaryDatabase.CopyOf(TestDatabases.Ace16TypesAccdb, "dt2-key-");
        using var db = fixture.Open();
        db.CreateTable("Dates", [new("Id", JetDataType.Int32, 4, true), new("K", JetDataType.DateTimeExtended, 42, true, Scale: 0)]);
        var table = db.OpenTable("Dates");
        var instant = new DateTime(2021, 3, 4, 5, 6, 7);
        byte[] whole = Encoding.ASCII.GetBytes("0000000000000737852:0000000000000018367:0\0");
        byte[] shortDay = new byte[42];
        Encoding.ASCII.GetBytes("000000000737852:0000000000000018367:0\0", shortDay);
        shortDay[^1] = 0xA5;
        byte[] binary = new byte[42];
        Convert.FromHexString("E5070300040005000600070000000000").CopyTo(binary, 0);
        object[] forms = [instant, whole, shortDay, binary];
        for (int i = 0; i < forms.Length; i++) table.Insert([i, forms[i]]);
        table.Insert([4, null]);
        db.CreateIndex("Dates", "UK", [("K", descending)], isUnique: true, ignoreNulls: true);
        table = db.OpenTable("Dates");
        IndexDef key = Assert.Single(table.Definition.Indexes);
        for (int i = 0; i < forms.Length; i++)
        {
            object?[] bound = [null, forms[i]];
            object?[] row = Assert.Single(table.SeekRows(key, bound));
            Assert.Equal(i, row[0]);
            Assert.Equal(instant, row[1]);
            Assert.Equal(i, Assert.Single(table.SeekRangeRows(key, bound, bound))[0]);
            (ColumnDef, bool)[] components = [key.Columns[0], (table.Definition.RequireColumn("Id"), true)];
            byte[] encoded = IndexKeyCodec.Encode(components, [i, forms[i]]);
            object?[] decoded = IndexKeyCodec.Decode(components, encoded);
            Assert.Equal(new object?[] { instant, i }, decoded);
            Assert.Equal(encoded, IndexKeyCodec.Encode(components, [decoded[1], decoded[0]]));
        }
        Assert.Empty(table.SeekRows(key, [null, null]));
        var (id, first) = table.Rows().WithIds().First();
        Assert.Throws<ConstraintViolationException>(() => table.Update(id, first, new HashSet<int>(), new HashSet<int> { 1 }));
        Assert.Equal(0, Assert.Single(table.SeekRows(key, [null, instant]))[0]);
        Assert.Equal(1, Assert.Single(table.SeekRows(key, [null, whole]))[0]);
        db.BeginTransaction();
        table.Delete(id);
        Assert.Empty(table.SeekRows(key, [null, instant]));
        db.Rollback();
        table = db.OpenTable("Dates");
        Assert.Equal(0, Assert.Single(table.SeekRows(key, [null, instant]))[0]);
    }

    [Fact]
    public void Rounded_end_of_year_9999_can_be_indexed_copied_updated_and_deleted()
    {
        using var fixture = TemporaryDatabase.CopyOf(TestDatabases.Ace16TypesAccdb, "dt2-limit-");
        using var db = fixture.Open();
        db.CreateTable("Dates", [new("K", JetDataType.DateTimeExtended, 42, true), new("N", JetDataType.Int32, 4, true)]);
        Table table = db.OpenTable("Dates");
        Assert.Equal(7, table.Definition.RequireColumn("K").Scale);
        table.Insert(["9999-12-31 23:59:59.99999995", 1]);
        db.CreateIndex("Dates", "PK", [("K", false)], isPrimary: true, isUnique: true);
        table = db.OpenTable("Dates");
        var (id, row) = Assert.Single(new TableCursor(table) { StoredDateTimes = true }.WithIds());
        byte[] raw = Assert.IsType<byte[]>(row[0]);
        Assert.Equal("0000000000003652058:0000000864000000000:7\0", Encoding.ASCII.GetString(raw));
        Assert.Equal(raw, Assert.IsType<byte[]>(table.GetRow(id)![0]));
        Assert.Throws<OverflowException>(() => LibRed.Storage.Types.JetTypeCodec.Decode(table.Definition.RequireColumn("K"), raw));
        db.CreateIndex("Dates", "KN", [("K", true), ("N", false)]);
        table = db.OpenTable("Dates");
        IndexDef compound = table.Definition.Indexes.Single(i => i.Name == "KN");
        var cursor = new IndexCursor(table.Channel, compound.RootPage);
        var entry = Assert.Single(cursor.Entries(compound.Columns));
        Assert.Equal(id, entry.Row);
        Assert.Equal(raw, Assert.IsType<byte[]>(entry.Key[0]));
        Assert.Equal(1, entry.Key[1]);
        Assert.Equal(Assert.Single(cursor.RawEntries()).Key, IndexKeyCodec.Encode(compound.Columns, entry.Key));
        Assert.Equal(1, Assert.Single(table.SeekRows(table.Definition.Indexes.Single(i => i.IsPrimaryKey), [raw, null], table.DecodeOnly([1])))[1]);
        row[1] = 2;
        table.Update(id, row, new HashSet<int> { 1 });
        table.Update(id, row, new HashSet<int>(), new HashSet<int> { 0 });
        Assert.Equal(raw, Assert.Single(new TableCursor(table) { StoredDateTimes = true })[0]);
        table.Delete(id);
        Assert.Empty(table.Rows());
    }

    [Fact]
    public void Malformed_field_is_rejected_before_a_row_or_key_can_change()
    {
        using var fixture = TemporaryDatabase.CopyOf(TestDatabases.Ace16TypesAccdb, "dt2-invalid-");
        using var db = fixture.Open();
        db.CreateTable("Dates", [new("K", JetDataType.DateTimeExtended, 42, true)], primaryKey: ["K"]);
        var table = db.OpenTable("Dates");
        var instant = new DateTime(2021, 3, 4);
        table.Insert([instant]);
        var (id, _) = Assert.Single(table.Rows().WithIds());
        foreach (byte[] field in new[] { new byte[42], new byte[41],
            Encoding.ASCII.GetBytes("0000000000000000000:0000000000000000000:8\0") })
        {
            Assert.Throws<InvalidDataException>(() => table.Insert([field]));
            Assert.Throws<InvalidDataException>(() => table.Update(id, [field]));
        }
        Assert.Equal(1, table.RowCount);
        Assert.Equal(instant, Assert.Single(table.SeekRows(Assert.Single(table.Definition.Indexes), [instant]))[0]);
    }

    [Fact]
    public void Update_validators_seek_the_key_the_row_will_store()
    {
        using var fixture = TemporaryDatabase.CopyOf(TestDatabases.Ace16TypesAccdb, "dt2-constraints-");
        using var db = fixture.Open();
        ColumnSpec[] columns = [new("K", JetDataType.DateTimeExtended, 42, true, Scale: 0)];
        db.CreateTable("ParentDates", columns, primaryKey: ["K"]);
        db.CreateTable("ChildDates", columns, primaryKey: ["K"]);
        Table parent = db.OpenTable("ParentDates"), child = db.OpenTable("ChildDates");
        var key = Assert.Single(parent.Definition.Indexes);
        var unique = Assert.Single(child.Definition.Indexes);
        var instant = new DateTime(2021, 3, 4, 5, 6, 7);
        parent.Insert([instant]);
        child.Insert([instant]);
        child.Insert([instant.AddDays(1)]);
        var (id, _) = child.Rows().WithIds().Last();
        var changed = new HashSet<int> { 0 };
        void Validate(object?[] row)
        {
            Assert.False(child.HasDuplicateKey(unique, row, id));
            if (!parent.SeekRows(key, row).Any()) throw new KeyNotFoundException();
        }
        Assert.Throws<KeyNotFoundException>(() => child.Update(id, [instant], changed, validate: Validate));
        Assert.Equal(instant.AddDays(1), child.GetRow(id)![0]);
        var (parentId, parentRow) = Assert.Single(parent.Rows().WithIds());
        parent.Update(parentId, parentRow, changed);
        child.Update(id, [instant], changed, validate: Validate);
        Assert.Equal(id, Assert.Single(child.SeekRowsWithIds(unique, parent.GetRow(parentId)!)).Id);
    }

    [Theory]
    [InlineData(41, 7)]
    [InlineData(43, 7)]
    [InlineData(42, 8)]
    [InlineData(42, 255)]
    public void Invalid_extended_field_declaration_leaves_the_file_at_its_original_version(int width, byte scale)
    {
        using var fixture = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "dt2-decl-");
        using var db = fixture.Open();
        JetVersion version = db.Format.Version;
        Assert.Throws<NotSupportedException>(() => db.CreateTable("Dates",
            [new("K", JetDataType.DateTimeExtended, width, true, Scale: scale)]));
        Assert.Null(db.Catalog.FindTable("Dates"));
        Assert.Equal(version, db.Format.Version);
    }

    [Fact]
    public void A_variable_length_extended_field_declaration_is_refused_and_leaves_the_file_at_its_original_version()
    {
        using var fixture = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "dt2-variable-");
        using var db = fixture.Open();
        JetVersion version = db.Format.Version;
        ColumnSpec variable = new("K", JetDataType.DateTimeExtended, 42, false, Scale: 7);
        Assert.Throws<NotSupportedException>(() => db.CreateTable("Dates", [variable]));
        Assert.Null(db.Catalog.FindTable("Dates"));
        db.CreateTable("Shape", [new("Id", JetDataType.Int32, 4, true), new("T", JetDataType.Text, 20, false)]);
        Assert.Throws<NotSupportedException>(() => db.AddColumn("Shape", variable));
        Assert.Throws<NotSupportedException>(() => db.AlterColumn("Shape", "T", variable));
        Assert.Throws<NotSupportedException>(() => db.AlterColumnTypeInPlace("Shape", "T", variable));
        Assert.Equal(JetDataType.Text, db.OpenTable("Shape").Definition.RequireColumn("T").Type);
        Assert.Equal(version, db.Format.Version);
    }

    [Fact]
    public void Existing_foreign_keys_match_the_physical_parent_key()
    {
        using var fixture = TemporaryDatabase.CopyOf(TestDatabases.Ace16TypesAccdb, "dt2-fk-");
        using var db = fixture.Open();
        ColumnSpec[] columns = [new("K", JetDataType.DateTimeExtended, 42, true, Scale: 0)];
        db.CreateTable("ParentDates", columns, primaryKey: ["K"]);
        db.CreateTable("ChildDates", columns);
        var fk = new RelationshipSpec("DateFK", "ParentDates", [("K", "K")], true, false, false);
        var instant = new DateTime(2021, 3, 4, 5, 6, 7);
        Table parent = db.OpenTable("ParentDates");
        parent.Insert([instant]);
        var (id, row) = Assert.Single(parent.Rows().WithIds());
        parent.Update(id, row, new HashSet<int>(), new HashSet<int> { 0 });
        Table child = db.OpenTable("ChildDates");
        child.Insert([instant]);
        Assert.ThrowsAny<InvalidOperationException>(() => db.AddForeignKey("ChildDates", fk));
        (id, row) = Assert.Single(child.Rows().WithIds());
        child.Update(id, row, new HashSet<int>(), new HashSet<int> { 0 });
        db.AddForeignKey("ChildDates", fk);
        Assert.Single(db.OpenTable("ChildDates").Definition.Indexes);
    }

    [Fact]
    public void A_self_reference_requires_the_exact_stored_key()
    {
        using var fixture = TemporaryDatabase.CopyOf(TestDatabases.Ace16TypesAccdb, "dt2-self-fk-");
        using var db = fixture.Open();
        db.CreateTable("Dates", [new("Id", JetDataType.DateTimeExtended, 42, true),
            new("Parent", JetDataType.DateTimeExtended, 42, true)], primaryKey: ["Id"]);
        db.AddForeignKey("Dates", new("DateFK", "Dates", [("Parent", "Id")], true, false, false));
        Table table = db.OpenTable("Dates");
        var instant = new DateTime(2021, 3, 4, 5, 6, 7);
        byte[] whole = Encoding.ASCII.GetBytes("0000000000000737852:0000000000000018367:0\0");
        Assert.Throws<InvalidOperationException>(() => table.Insert([instant, whole]));
        table.Insert([instant, instant]);
        table.Insert([whole, whole]);
        Assert.Equal(2, table.Rows().Count());
    }

    [Fact]
    public void A_precision_change_rechecks_its_parent_at_commit()
    {
        using var fixture = TemporaryDatabase.CopyOf(TestDatabases.Ace16TypesAccdb, "dt2-fk-commit-");
        using var writer = fixture.Open();
        ColumnSpec[] columns = [new("K", JetDataType.DateTimeExtended, 42, true, Scale: 0)];
        writer.CreateTable("ParentDates", columns, primaryKey: ["K"]);
        writer.CreateTable("ChildDates", columns);
        writer.AddForeignKey("ChildDates", new("DateFK", "ParentDates", [("K", "K")], true, false, false));
        var instant = new DateTime(2021, 3, 4, 5, 6, 7);
        Table parent = writer.OpenTable("ParentDates");
        parent.Insert([instant]);
        var (parentId, parentRow) = Assert.Single(parent.Rows().WithIds());
        parent.Update(parentId, parentRow);
        parent.Insert([instant]);
        Table child = writer.OpenTable("ChildDates");
        child.Insert([instant]);
        var (childId, row) = Assert.Single(child.Rows().WithIds());

        using var concurrent = JetDatabase.Open(fixture.Path, JetOpenMode.Default);
        writer.BeginTransaction();
        child.Update(childId, row, new HashSet<int>(), new HashSet<int> { 0 });

        if (writer.Channel.UserNumber is not null)
        {
            // Two Jet users: the child's check holds the shared byte on the parents' index page until COMMIT, and the
            // other connection's delete — which writes that page — is refused, as in
            // A_child_insert_cannot_commit_after_its_parent_is_deleted_by_another_connection (ACE measured there, on a
            // LONG key).
            var refused = Assert.Throws<InvalidOperationException>(() => concurrent.OpenTable("ParentDates").Delete(parentId));
            Assert.Equal(IO.JetUserRegistration.CurrentlyLockedMessage, refused.Message);
            writer.Commit();
            return;
        }

        concurrent.OpenTable("ParentDates").Delete(parentId);
        Assert.Throws<InvalidOperationException>(() => writer.Commit());
        writer.Rollback();

        writer.BeginTransaction();
        Assert.Throws<InvalidOperationException>(() => child.Update(childId, row, new HashSet<int>(), new HashSet<int> { 0 }));
        writer.Commit();
        Assert.Single(child.SeekRows(Assert.Single(child.Definition.Indexes), [instant]));
    }
}
