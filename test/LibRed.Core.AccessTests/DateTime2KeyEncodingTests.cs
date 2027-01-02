using System.Data.OleDb;
using System.Globalization;
using LibRed;
using LibRed.Catalog;
using LibRed.Pages;
using LibRed.Storage;
using Xunit;

namespace LibRed.Core.Tests;

// DATETIME2 (Date/Time Extended) index keys, byte-for-byte against ACE.
//
// ACE does permit an index on the type, and it keys the whole 42-byte stored value through the same 8-byte
// chunking it uses for Binary - start flag, 8 bytes, 0x09 while more follow, then the final chunk and its
// real-byte count - rather than folding the value to a number the way an ordinary DATETIME folds to its OA
// double. That works because the stored form is already order-preserving: both numeric fields are zero-padded
// to 19 digits, so byte order is chronological order.
//
// The fixture is Northwind (ACE 12) raised to version byte 0x06, which is the entire upgrade - see
// AceDateTime2UpgradeTests, which proves ACE asks for nothing more.
[Collection(AceCollection.Name)]
public class DateTime2KeyEncodingTests
{
    // Spread across the range, and deliberately including a January date: ACE's own OLE DB reader cannot
    // return January for this type at all, so anything that round-trips a value through ACE rather than
    // reading the page would fail here for a reason that has nothing to do with index keys.
    private static readonly string[] Literals =
    [
        "#2021-03-04 05:06:07#",
        "#2021-01-15 05:06:07#",
        "#1900-01-01 00:00:00#",
        "#2099-12-31 23:59:59#",
    ];

    [Fact]
    public void Encoded_datetime2_keys_match_access_byte_for_byte_ascending()
        => AssertKeysMatchAccess("CREATE INDEX IX_EKey ON EKey (K)");

    [Fact]
    public void Encoded_datetime2_keys_match_access_byte_for_byte_descending()
        => AssertKeysMatchAccess("CREATE INDEX IX_EKey ON EKey (K DESC)");

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void Assigned_precision_and_index_maintenance_match_access(byte scale)
    {
        Assert.SkipUnless(AceTestDatabase.SupportsColumnType(TestDatabases.NorthwindAccdb, "DATETIME2"),
            AceTestDatabase.UnsupportedColumnTypeReason("DATETIME2"));
        using var native = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "dt2-native-");
        using (var db = JetDatabase.Open(native.Path, JetOpenMode.Default))
            db.CreateTable("EKey", [new("Id", JetDataType.Int32, 4, true), new("K", JetDataType.DateTimeExtended, 42, true, Scale: scale)]);
        using var managed = TemporaryDatabase.CopyOf(native.Path, "dt2-managed-");

        string[] inputs = ["2020-02-29 05:06:07.1234567", "1899-12-30 00:00:00", "9999-12-31 23:59:59.9999999"];
        using (var connection = AceTestDatabase.Open(native.Path))
        using (var db = JetDatabase.Open(managed.Path, JetOpenMode.Default))
        {
            Table table = db.OpenTable("EKey");
            Assert.Equal(scale, table.Definition.RequireColumn("K").Scale);
            for (int i = 0; i < inputs.Length; i++)
            {
                Exec(connection, $"INSERT INTO EKey (Id,K) VALUES ({i},'{inputs[i]}')");
                table.Insert([i, inputs[i]]);
            }
            Exec(connection, "INSERT INTO EKey (Id) VALUES (3)");
            table.Insert([3, null]);
            Exec(connection, "UPDATE EKey SET K=K WHERE Id=0");
            var (id, row) = table.Rows().WithIds().First();
            table.Update(id, row, new HashSet<int>(), new HashSet<int> { 1 });
            Exec(connection, "CREATE UNIQUE INDEX IX_K ON EKey (K)");
            db.CreateIndex("EKey", "IX_K", [("K", false)], isUnique: true);
            Exec(connection, "CREATE INDEX IX_KId ON EKey (K DESC, Id)");
            db.CreateIndex("EKey", "IX_KId", [("K", true), ("Id", false)]);
        }
        Assert.Equal(Snapshot(native.Path), Snapshot(managed.Path));

        using (var connection = AceTestDatabase.Open(native.Path))
        using (var db = JetDatabase.Open(managed.Path, JetOpenMode.Default))
        {
            Table table = db.OpenTable("EKey");
            var rows = table.Rows().WithIds().ToArray();
            Exec(connection, "UPDATE EKey SET K='2020-02-29 05:06:07.1234567' WHERE Id=0");
            rows[0].Values[1] = inputs[0];
            table.Update(rows[0].Id, rows[0].Values, new HashSet<int> { 1 });
            rows[0].Values[1] = table.GetRow(rows[0].Id)![1];
            Exec(connection, "UPDATE EKey SET Id=4 WHERE Id=0");
            rows[0].Values[0] = 4;
            table.Update(rows[0].Id, rows[0].Values, new HashSet<int> { 0 });
            Exec(connection, "UPDATE EKey SET K='2000-01-01 12:13:14.7654321' WHERE Id=1");
            rows[1].Values[1] = DateTime.Parse("2000-01-01 12:13:14.7654321", CultureInfo.InvariantCulture);
            table.Update(rows[1].Id, rows[1].Values, new HashSet<int> { 1 });
            Exec(connection, "DELETE FROM EKey WHERE Id=4");
            table.Delete(rows[0].Id);
        }
        Assert.Equal(Snapshot(native.Path), Snapshot(managed.Path));
    }

    private static string[] Snapshot(string path, string name = "EKey")
    {
        using var db = JetDatabase.Open(path);
        Table table = db.OpenTable(name);
        ColumnDef k = table.Definition.RequireColumn("K");
        var snapshot = new List<string>();
        bool[] ids = table.DecodeOnly([table.Definition.RequireColumn("Id").Index]);
        foreach (var (id, row) in table.Rows(ids).WithIds())
        {
            ReadOnlySpan<byte> raw = db.ReadDataPage(id.Page).GetRow(id.Row);
            string field = RowCodec.ParseLayout(table.Definition, db.Format, raw).IsPresent(k.ColumnId)
                ? Convert.ToHexString(raw.Slice(db.Format.RowColumnCountSize + k.FixedOffset, 42)) : "NULL";
            snapshot.Add($"row {row[0]} {field}");
        }
        foreach (IndexDef index in table.Definition.Indexes.OrderBy(i => i.Name, StringComparer.Ordinal))
        {
            snapshot.Add($"{index.Name} count {index.UniqueEntryCount}");
            foreach (var (key, id) in new IndexCursor(table.Channel, index.RootPage).RawEntries())
                snapshot.Add($"{index.Name} {Convert.ToHexString(key)} {table.GetRow(id, ids)![0]}");
        }
        return snapshot.ToArray();
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(true, 7)]
    public void Referenced_key_precision_changes_match_ACE(bool cascade, byte childScale)
    {
        Assert.SkipUnless(AceTestDatabase.SupportsColumnType(TestDatabases.NorthwindAccdb, "DATETIME2"),
            AceTestDatabase.UnsupportedColumnTypeReason("DATETIME2"));
        using var native = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "dt2-reference-");
        using (var db = native.Open())
        {
            foreach (var (name, scale) in new[] { ("ParentDates", (byte)0), ("ChildDates", childScale) })
            {
                db.CreateTable(name, [new("Id", JetDataType.Int32, 4, true),
                    new("K", JetDataType.DateTimeExtended, 42, true, Scale: scale)], primaryKey: ["K"]);
                db.OpenTable(name).Insert([1, new DateTime(2021, 3, 4, 5, 6, 7)]);
            }
            db.AddForeignKey("ChildDates", new("FK_Date", "ParentDates", [("K", "K")], true, cascade, false));
        }
        using var managed = TemporaryDatabase.CopyOf(native.Path, "dt2-reference-");
        using (var db = managed.Open())
        using (var ace = AceTestDatabase.Open(native.Path))
        {
            foreach (string name in new[] { "ChildDates", "ParentDates" })
            {
                Table table = db.OpenTable(name);
                var (id, row) = Assert.Single(table.Rows().WithIds());
                void Assign() => table.Update(id, row, new HashSet<int>(), new HashSet<int> { 1 }, _ => { });
                string sql = $"UPDATE {name} SET K=K";
                if (name == "ChildDates" ? childScale == 0 : !cascade)
                {
                    Assert.Throws<OleDbException>(() => Exec(ace, sql));
                    Assert.ThrowsAny<InvalidOperationException>(Assign);
                }
                else
                {
                    Exec(ace, sql);
                    Assign();
                }
            }
            if (cascade && childScale == 7)
            {
                // A normal assignment into this child would write seven places. The cascade copies
                // the parent's precision-zero field, even when the instant changes as well.
                Exec(ace, "UPDATE ParentDates SET K=#2022-03-04 05:06:07#");
                Table parent = db.OpenTable("ParentDates");
                var (id, row) = Assert.Single(parent.Rows().WithIds());
                row[1] = new DateTime(2022, 3, 4, 5, 6, 7);
                parent.Update(id, row, new HashSet<int> { 1 }, validate: _ => { });
            }
        }
        Assert.Equal(Snapshot(native.Path, "ParentDates"), Snapshot(managed.Path, "ParentDates"));
        Assert.Equal(Snapshot(native.Path, "ChildDates"), Snapshot(managed.Path, "ChildDates"));
    }

    [Fact]
    public void Text_fraction_rounding_matches_the_stored_day_and_time()
    {
        Assert.SkipUnless(AceTestDatabase.SupportsColumnType(TestDatabases.NorthwindAccdb, "DATETIME2"),
            AceTestDatabase.UnsupportedColumnTypeReason("DATETIME2"));
        using var native = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "dt2-round-");
        using (var db = JetDatabase.Open(native.Path, JetOpenMode.Default))
            db.CreateTable("EKey", [new("Id", JetDataType.Int32, 4, true), new("K", JetDataType.DateTimeExtended, 42, true)]);
        using var managed = TemporaryDatabase.CopyOf(native.Path, "dt2-round-");
        string[] inputs =
        [
            "0001-01-01 00:00:00.0000000", "0099-12-31 23:59:59", "0100-01-01 00:00:00",
            "2020-02-29 23:59:59.99999994", "2020-02-29 23:59:59.99999995",
            "2020-01-01 12:34:59.99999995", "2020-01-01 12:34:56.123456749",
            "2020-01-01 12:34:56.123456750", "2020-01-01 12:34:56.123456650",
            "03:04:05.1234567", "23:59:59.99999995",
            "9999-12-31 23:59:59.99999995",
        ];
        using (var connection = AceTestDatabase.Open(native.Path))
        using (var db = JetDatabase.Open(managed.Path, JetOpenMode.Default))
        {
            Table table = db.OpenTable("EKey");
            for (int i = 0; i < inputs.Length; i++)
            {
                Exec(connection, $"INSERT INTO EKey (Id,K) VALUES ({i},'{inputs[i]}')");
                table.Insert([i, inputs[i]]);
            }
            Exec(connection, "CREATE INDEX IX_K ON EKey (K)");
            db.CreateIndex("EKey", "IX_K", [("K", false)]);
        }
        Assert.Equal(Snapshot(native.Path), Snapshot(managed.Path));
        using (var connection = AceTestDatabase.Open(native.Path))
        using (var db = JetDatabase.Open(managed.Path, JetOpenMode.Default))
        {
            Exec(connection, "UPDATE EKey SET K=K");
            Table table = db.OpenTable("EKey");
            foreach (var (id, row) in table.Rows().WithIds().ToArray())
                table.Update(id, row, new HashSet<int>(), new HashSet<int> { 1 });
        }
        Assert.Equal(Snapshot(native.Path), Snapshot(managed.Path));
    }

    [Theory]
    [InlineData("2021-03-04T05:06:07")]
    [InlineData("2021-03-04T05:06:07.1234567")]
    [InlineData("0001-01-01T05:06:07")]
    [InlineData("0001-01-01 05:06:07")]
    [InlineData("05:06:07")]
    [InlineData("5:06 PM")]
    [InlineData("24:00:00")]
    [InlineData("2021-03-04 24:00:00")]
    [InlineData("2021-03-04T24:00:00")]
    public void Text_with_and_without_a_date_stores_what_ACE_stores(string text)
    {
        Assert.SkipUnless(AceTestDatabase.SupportsColumnType(TestDatabases.NorthwindAccdb, "DATETIME2"),
            AceTestDatabase.UnsupportedColumnTypeReason("DATETIME2"));
        using var native = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "dt2-text-");
        using (var db = JetDatabase.Open(native.Path, JetOpenMode.Default))
            db.CreateTable("EKey", [new("Id", JetDataType.Int32, 4, true), new("K", JetDataType.DateTimeExtended, 42, true)]);
        using var managed = TemporaryDatabase.CopyOf(native.Path, "dt2-text-");
        using (var connection = AceTestDatabase.Open(native.Path))
        using (var db = JetDatabase.Open(managed.Path, JetOpenMode.Default))
        {
            Table table = db.OpenTable("EKey");
            try { Exec(connection, $"INSERT INTO EKey (Id,K) VALUES (1,'{text}')"); }
            catch (OleDbException)
            {
                Assert.Throws<FormatException>(() => table.Insert([1, text]));
                return;
            }
            table.Insert([1, text]);
        }
        Assert.Equal(Snapshot(native.Path), Snapshot(managed.Path));
    }

    [Fact]
    public void Assigning_midnight_after_a_rounded_day_moves_the_key_to_the_new_day()
    {
        Assert.SkipUnless(AceTestDatabase.SupportsColumnType(TestDatabases.NorthwindAccdb, "DATETIME2"),
            AceTestDatabase.UnsupportedColumnTypeReason("DATETIME2"));
        using var native = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "dt2-midnight-");
        using (var db = native.Open())
        {
            db.CreateTable("EKey", [new("Id", JetDataType.Int32, 4, true), new("K", JetDataType.DateTimeExtended, 42, true)]);
            db.OpenTable("EKey").Insert([1, "2020-02-29 23:59:59.99999995"]);
            db.CreateIndex("EKey", "IX_K", [("K", true)]);
        }
        using var managed = TemporaryDatabase.CopyOf(native.Path, "dt2-midnight-");
        using (var connection = AceTestDatabase.Open(native.Path))
            Exec(connection, "UPDATE EKey SET K=#2020-03-01 00:00:00#");
        using (var db = managed.Open())
        {
            Table table = db.OpenTable("EKey");
            var (id, row) = Assert.Single(table.Rows().WithIds());
            row[1] = new DateTime(2020, 3, 1);
            table.Update(id, row, new HashSet<int>(), new HashSet<int> { 1 });
        }
        Assert.Equal(Snapshot(native.Path), Snapshot(managed.Path));
    }

    [Fact]
    public void Redeclaring_a_populated_datetime2_column_matches_ACE_storage()
    {
        Assert.SkipUnless(AceTestDatabase.SupportsColumnType(TestDatabases.NorthwindAccdb, "DATETIME2"),
            AceTestDatabase.UnsupportedColumnTypeReason("DATETIME2"));
        using var native = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "dt2-alter-");
        using (var db = JetDatabase.Open(native.Path, JetOpenMode.Default))
            db.EnsureFormatAtLeast(Formats.JetVersion.Version17_2019);
        using (var connection = AceTestDatabase.Open(native.Path))
        {
            Exec(connection, "CREATE TABLE EKey (Id LONG, K DATETIME2)");
            Exec(connection, "INSERT INTO EKey VALUES (1,'2021-03-04 05:06:07.1234567')");
            Exec(connection, "INSERT INTO EKey VALUES (2,'2021-03-04 05:06:07')");
            Exec(connection, "UPDATE EKey SET K=K WHERE Id=2");
            Exec(connection, "CREATE INDEX IX_K ON EKey (K)");
        }
        using var managed = TemporaryDatabase.CopyOf(native.Path, "dt2-alter-");
        using (var connection = AceTestDatabase.Open(native.Path))
            Exec(connection, "ALTER TABLE EKey ALTER COLUMN K DATETIME2");
        using (var db = JetDatabase.Open(managed.Path, JetOpenMode.Default))
            db.AlterColumn("EKey", "K", new("K", JetDataType.DateTimeExtended, 42, true, Scale: 0));
        using var expected = JetDatabase.Open(native.Path);
        using var actual = JetDatabase.Open(managed.Path);
        ColumnDef a = expected.OpenTable("EKey").Definition.RequireColumn("K");
        ColumnDef b = actual.OpenTable("EKey").Definition.RequireColumn("K");
        Assert.Equal((a.ColumnId, a.FixedOffset, a.Scale), (b.ColumnId, b.FixedOffset, b.Scale));
        Assert.Equal(Snapshot(native.Path), Snapshot(managed.Path));
    }

    [Fact]
    public void Retyping_a_legacy_date_matches_ACE_at_fractional_second_boundaries()
    {
        Assert.SkipUnless(AceTestDatabase.SupportsColumnType(TestDatabases.NorthwindAccdb, "DATETIME2"),
            AceTestDatabase.UnsupportedColumnTypeReason("DATETIME2"));
        using var native = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "dt2-from-date-");
        using (var db = JetDatabase.Open(native.Path, JetOpenMode.Default))
        {
            db.EnsureFormatAtLeast(Formats.JetVersion.Version17_2019);
            db.CreateTable("EKey", [new("Id", JetDataType.Int32, 4, true), new("K", JetDataType.DateTime, 8, true)]);
            Table dates = db.OpenTable("EKey");
            DateTime[] days = [new(1899, 12, 29), new(2000, 2, 29), new(9999, 12, 31)];
            int id = 0;
            foreach (DateTime day in days)
                foreach (int ms in new[] { 499, 500, 501, 999 })
                    dates.Insert([++id, day.AddHours(23).AddMinutes(59).AddSeconds(59).AddMilliseconds(ms)]);
        }
        using var managed = TemporaryDatabase.CopyOf(native.Path, "dt2-from-date-");
        using (var connection = AceTestDatabase.Open(native.Path))
            Exec(connection, "ALTER TABLE EKey ALTER COLUMN K DATETIME2");
        using (var db = JetDatabase.Open(managed.Path, JetOpenMode.Default))
            db.AlterColumn("EKey", "K", new("K", JetDataType.DateTimeExtended, 42, true, Scale: 0));
        Assert.Equal(Snapshot(native.Path), Snapshot(managed.Path));
    }

    [Fact]
    public void Mixed_precision_seeks_across_leaf_pages_follow_ACE_key_order()
    {
        Assert.SkipUnless(AceTestDatabase.SupportsColumnType(TestDatabases.NorthwindAccdb, "DATETIME2"),
            AceTestDatabase.UnsupportedColumnTypeReason("DATETIME2"));
        using var native = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "dt2-leaves-");
        using (var db = JetDatabase.Open(native.Path, JetOpenMode.Default))
            db.EnsureFormatAtLeast(Formats.JetVersion.Version17_2019);
        using (var connection = AceTestDatabase.Open(native.Path))
        {
            Exec(connection, "CREATE TABLE EKey (Id LONG, K DATETIME2)");
            for (int i = 0; i < 300; i++)
            {
                DateTime date = new DateTime(2000, 1, 1).AddDays(i * 97 % 300).AddTicks(i);
                string text = date.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture);
                Exec(connection, $"INSERT INTO EKey VALUES ({i},'{text}')");
            }
            Exec(connection, "UPDATE EKey SET K=K WHERE Id<150");
        }
        using var managed = TemporaryDatabase.CopyOf(native.Path, "dt2-leaves-");
        using (var connection = AceTestDatabase.Open(native.Path))
        using (var db = JetDatabase.Open(managed.Path, JetOpenMode.Default))
        {
            Exec(connection, "CREATE INDEX IX_K ON EKey (K)");
            db.CreateIndex("EKey", "IX_K", [("K", false)]);
            Exec(connection, "CREATE INDEX IX_D ON EKey (K DESC)");
            db.CreateIndex("EKey", "IX_D", [("K", true)]);
        }
        Assert.Equal(Snapshot(native.Path), Snapshot(managed.Path));
        using var verified = JetDatabase.Open(managed.Path);
        Table dates = verified.OpenTable("EKey");
        object?[][] fields = new TableCursor(dates) { StoredDateTimes = true }
            .OrderBy(row => Convert.ToHexString((byte[])row[1]!), StringComparer.Ordinal).ToArray();
        foreach (IndexDef index in dates.Definition.Indexes)
        {
            Assert.Equal(PageType.IntermediateIndexPage, PageHeader.ReadType(dates.Channel.ReadPageShared(index.RootPage).Span));
            foreach (object?[] field in fields) Assert.Equal(field[0], Assert.Single(dates.SeekRows(index, field))[0]);
            IEnumerable<object?> expected = fields.Skip(25).Take(241).Select(row => row[0]);
            Assert.Equal(index.Columns[0].Ascending ? expected : expected.Reverse(),
                dates.SeekRangeRows(index, fields[25], fields[265]).Select(row => row[0]));
        }
    }

    [Theory]
    [InlineData("TEXT(60)", "'2021-03-04 05:06:07.7654321'", "DATETIME2")]
    [InlineData("TEXT(60)", "'not a date'", "DATETIME2")]
    [InlineData("DATETIME", "#2021-03-04 05:06:07#", "DATETIME2")]
    [InlineData("LONG", "44500", "DATETIME2")]
    [InlineData("DOUBLE", "44500.5", "DATETIME2")]
    [InlineData("BIT", "TRUE", "DATETIME2")]
    [InlineData("DATETIME2", "'2021-03-04 05:06:07.7654321'", "TEXT(60)")]
    [InlineData("DATETIME2", "'2021-03-04 05:06:07.7654321'", "DATETIME")]
    [InlineData("DATETIME2", "'2021-03-04 05:06:07.7654321'", "LONG")]
    [InlineData("DATETIME2", "'2021-03-04 05:06:07.7654321'", "DOUBLE")]
    [InlineData("DATETIME2", "'2021-03-04 05:06:07.7654321'", "BIT")]
    [InlineData("DATETIME2", "'2021-03-04 05:06:07'", "TEXT(60)")]
    [InlineData("DATETIME2", "'2021-03-04 05:06:07.7654321'", "TEXT(60)", true)]
    [InlineData("DATETIME2", "'2021-03-04 05:06:07.7654321'", "MEMO")]
    [InlineData("DATETIME2", "'2021-03-04 05:06:07.7654321'", "CURRENCY")]
    [InlineData("DATETIME2", "'2021-03-04 05:06:07.7654321'", "DECIMAL(18,4)")]
    [InlineData("DATETIME2", "'2021-03-04 05:06:07.7654321'", "VARBINARY(60)")]
    [InlineData("DATETIME2", "'2021-03-04 05:06:07.7654321'", "OLEOBJECT")]
    [InlineData("DATETIME2", "'0099-12-31 00:00:00'", "DATETIME")]
    [InlineData("MEMO", "'2021-03-04 05:06:07.7654321'", "DATETIME2")]
    [InlineData("TEXT(60)", "''", "DATETIME2")]
    [InlineData("MEMO", "''", "DATETIME2")]
    [InlineData("TEXT(60)", "'   '", "DATETIME2")]
    [InlineData("MEMO", "'   '", "DATETIME2")]
    [InlineData("DATETIME2", "'0001-01-01 00:00:00'", "TEXT(60)")]
    [InlineData("DATETIME2", "'0001-01-01 00:00:00'", "BIT")]
    [InlineData("DATETIME2", "'1899-12-30 00:00:00'", "BIT")]
    [InlineData("DATETIME2", "'1899-12-30 00:00:00.0000001'", "BIT")]
    [InlineData("DATETIME2", "'9999-12-31 23:59:59.99999995'", "TEXT(60)")]
    [InlineData("DATETIME2", "'9999-12-31 23:59:59.99999995'", "DATETIME")]
    [InlineData("DATETIME2", "NULL", "LONG")]
    [InlineData("LONG", "NULL", "DATETIME2")]
    [InlineData("DATETIME2", "'2021-03-04 05:06:07.7654321'", "TEXT(10)")]
    [InlineData("DATETIME2", "'2021-03-04 05:06:07.7654321'", "GUID")]
    [InlineData("GUID", "'{00112233-4455-6677-8899-AABBCCDDEEFF}'", "DATETIME2")]
    public void Altering_a_stored_value_matches_ACE(string source, string literal, string destination, bool selfAssign = false)
    {
        Assert.SkipUnless(AceTestDatabase.SupportsColumnType(TestDatabases.NorthwindAccdb, "DATETIME2"),
            AceTestDatabase.UnsupportedColumnTypeReason("DATETIME2"));
        using var native = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "dt2-convert-");
        using (var db = JetDatabase.Open(native.Path, JetOpenMode.Default))
            db.EnsureFormatAtLeast(Formats.JetVersion.Version17_2019);
        using (var connection = AceTestDatabase.Open(native.Path))
        {
            Exec(connection, $"CREATE TABLE EKey (Id LONG, K {source})");
            Exec(connection, $"CREATE TABLE Shape (K {destination})");
            Exec(connection, $"INSERT INTO EKey VALUES (1,{literal})");
            if (selfAssign) Exec(connection, "UPDATE EKey SET K=K");
        }
        using var managed = TemporaryDatabase.CopyOf(native.Path, "dt2-convert-");
        using var ours = JetDatabase.Open(managed.Path, JetOpenMode.Default);
        ColumnDef target = ours.OpenTable("Shape").Definition.RequireColumn("K");
        var spec = new ColumnSpec("K", target.Type, target.Length, target.IsFixedLength, Precision: target.Precision, Scale: target.Scale);
        using (var connection = AceTestDatabase.Open(native.Path))
        {
            try { Exec(connection, $"ALTER TABLE EKey ALTER COLUMN K {destination}"); }
            catch (OleDbException)
            {
                JetDataType original = ours.OpenTable("EKey").Definition.RequireColumn("K").Type;
                Assert.ThrowsAny<InvalidOperationException>(() => ours.AlterColumn("EKey", "K", spec));
                Assert.Equal(original, ours.OpenTable("EKey").Definition.RequireColumn("K").Type);
                return;
            }
        }
        ours.AlterColumn("EKey", "K", spec);
        using var ace = JetDatabase.Open(native.Path);
        static object? Field(JetDatabase db) => Assert.Single(new TableCursor(db.OpenTable("EKey")) { StoredDateTimes = true })[1];
        Assert.Equal(Field(ace), Field(ours));
    }

    [Fact]
    public void Indexes_and_row_copies_preserve_SQL_DAO_and_recordset_fields()
    {
        Assert.SkipUnless(AceTestDatabase.SupportsColumnType(TestDatabases.NorthwindAccdb, "DATETIME2"),
            AceTestDatabase.UnsupportedColumnTypeReason("DATETIME2"));
        dynamic? engine = AceTestDatabase.CreateDaoEngine();
        Assert.SkipUnless(engine is not null, "DAO is required to write the recordset fixture.");
        using var native = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "dt2-recordset-");
        using (var db = JetDatabase.Open(native.Path, JetOpenMode.Default))
            db.EnsureFormatAtLeast(Formats.JetVersion.Version17_2019);
        using (var connection = AceTestDatabase.Open(native.Path))
        {
            Exec(connection, "CREATE TABLE EKey (Id LONG, K DATETIME2)");
            Exec(connection, "INSERT INTO EKey VALUES (1,'2021-03-04 05:06:07')");
            Exec(connection, "INSERT INTO EKey VALUES (2,'2021-03-04 05:06:07')");
            Exec(connection, "UPDATE EKey SET K=K WHERE Id=2");
        }
        dynamic dao = engine!.OpenDatabase(native.Path);
        try
        {
            dynamic rows = dao.OpenRecordset("EKey");
            try
            {
                rows.AddNew();
                rows.Fields["Id"].Value = 3;
                rows.Fields["K"].Value = "2021-03-04 05:06:07";
                rows.Update();
            }
            finally { rows.Close(); }
        }
        finally { dao.Close(); }
        dynamic ado = Activator.CreateInstance(Type.GetTypeFromProgID("ADODB.Connection", throwOnError: true)!)!;
        ado.Open($"Provider=Microsoft.ACE.OLEDB.16.0;Data Source={native.Path}");
        try
        {
            dynamic rows = Activator.CreateInstance(Type.GetTypeFromProgID("ADODB.Recordset", throwOnError: true)!)!;
            rows.Open("EKey", ado, 1, 3, 2); // keyset, optimistic, table
            try
            {
                rows.AddNew();
                rows.Fields["Id"].Value = 4;
                rows.Fields["K"].Value = new DateTime(2021, 3, 4, 5, 6, 7);
                rows.Update();
            }
            finally { rows.Close(); }
        }
        finally { ado.Close(); }

        using var managed = TemporaryDatabase.CopyOf(native.Path, "dt2-recordset-");
        using (var connection = AceTestDatabase.Open(native.Path))
        using (var db = JetDatabase.Open(managed.Path, JetOpenMode.Default))
        {
            Exec(connection, "CREATE UNIQUE INDEX IX_K ON EKey (K)");
            db.CreateIndex("EKey", "IX_K", [("K", false)], isUnique: true);
            Exec(connection, "CREATE INDEX IX_KId ON EKey (K DESC,Id)");
            db.CreateIndex("EKey", "IX_KId", [("K", true), ("Id", false)]);
        }
        Assert.Equal(Snapshot(native.Path), Snapshot(managed.Path));

        using (var connection = AceTestDatabase.Open(native.Path))
        using (var db = JetDatabase.Open(managed.Path, JetOpenMode.Default))
        {
            Table table = db.OpenTable("EKey");
            Assert.All(table.Rows(), row => Assert.Equal(new DateTime(2021, 3, 4, 5, 6, 7), row[1]));
            Exec(connection, "CREATE TABLE Copies (Id LONG, K DATETIME2)");
            Exec(connection, "INSERT INTO Copies (Id,K) SELECT Id,K FROM EKey");
            db.CreateTable("Copies", [new("Id", JetDataType.Int32, 4, true), new("K", JetDataType.DateTimeExtended, 42, true)]);
            Table copies = db.OpenTable("Copies");
            foreach (object?[] row in table.Rows())
                copies.Insert(row);
            Exec(connection, "UPDATE EKey SET K=K WHERE Id=4");
            var binary = table.Rows().WithIds().Single(r => Equals(r.Values[0], 4));
            table.Update(binary.Id, binary.Values, new HashSet<int>(), new HashSet<int> { 1 });
            Exec(connection, "UPDATE EKey SET Id=Id+10");
            foreach (var (id, row) in table.Rows().WithIds().ToArray())
            {
                row[0] = (int)row[0]! + 10;
                table.Update(id, row, new HashSet<int> { 0 });
            }
        }
        Assert.Equal(Snapshot(native.Path), Snapshot(managed.Path));
        Assert.Equal(Snapshot(native.Path, "Copies"), Snapshot(managed.Path, "Copies"));
        using (var connection = AceTestDatabase.Open(native.Path))
        using (var db = JetDatabase.Open(managed.Path, JetOpenMode.Default))
        {
            Exec(connection, "DELETE FROM EKey WHERE Id>=12");
            Table table = db.OpenTable("EKey");
            foreach (var (id, row) in table.Rows().WithIds().ToArray())
                if ((int)row[0]! >= 12) table.Delete(id);
        }
        Assert.Equal(Snapshot(native.Path), Snapshot(managed.Path));
    }

    [Theory]
    [InlineData("DATETIME2", JetDataType.DateTimeExtended, 42)]
    [InlineData("DATETIME", JetDataType.DateTime, 8)]
    [InlineData("TEXT(60)", JetDataType.Text, 120)]
    [InlineData("MEMO", JetDataType.Memo, 0)]
    public void Redeclaring_a_binary_timestamp_matches_ACE(string ddl, JetDataType type, int width)
    {
        Assert.SkipUnless(AceTestDatabase.SupportsColumnType(TestDatabases.NorthwindAccdb, "DATETIME2"),
            AceTestDatabase.UnsupportedColumnTypeReason("DATETIME2"));
        using var native = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "dt2-binary-alter-");
        using (var db = native.Open())
        {
            db.CreateTable("Dates", [new("K", JetDataType.DateTimeExtended, 42, true)]);
            byte[] field = new byte[42];
            Convert.FromHexString("E5070300040005000600070000000000").CopyTo(field, 0);
            db.OpenTable("Dates").Insert([field]);
        }
        using var managed = TemporaryDatabase.CopyOf(native.Path, "dt2-binary-alter-");
        using var ours = managed.Open();
        var spec = new ColumnSpec("K", type, width, type is JetDataType.DateTime or JetDataType.DateTimeExtended, Scale: 0);
        using (var connection = AceTestDatabase.Open(native.Path))
        {
            string sql = $"ALTER TABLE Dates ALTER COLUMN K {ddl}";
            if (type == JetDataType.DateTime)
            {
                Assert.Throws<OleDbException>(() => Exec(connection, sql));
                Assert.ThrowsAny<InvalidOperationException>(() => ours.AlterColumn("Dates", "K", spec));
            }
            else
            {
                Exec(connection, sql);
                ours.AlterColumn("Dates", "K", spec);
            }
        }
        using var ace = JetDatabase.Open(native.Path);
        Assert.Equal(ace.OpenTable("Dates").Definition.RequireColumn("K").Type, ours.OpenTable("Dates").Definition.RequireColumn("K").Type);
        Assert.Equal(Assert.Single(new TableCursor(ace.OpenTable("Dates")) { StoredDateTimes = true }),
            Assert.Single(new TableCursor(ours.OpenTable("Dates")) { StoredDateTimes = true }));
    }

    // The 42 stored bytes of a hand-written field: the text, then NULs.
    private static byte[] Planted(string text)
    {
        byte[] field = new byte[42];
        System.Text.Encoding.ASCII.GetBytes(text, field);
        return field;
    }

    [Theory]
    [InlineData(3)]
    [InlineData(7)]
    public void Altering_a_day_past_9999_or_a_time_past_24_hours_to_text_matches_ACE(byte scale)
    {
        Assert.SkipUnless(AceTestDatabase.SupportsColumnType(TestDatabases.NorthwindAccdb, "DATETIME2"),
            AceTestDatabase.UnsupportedColumnTypeReason("DATETIME2"));
        using var native = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "dt2-range-text-");
        using (var db = JetDatabase.Open(native.Path, JetOpenMode.Default))
        {
            db.CreateTable("EKey", [new("Id", JetDataType.Int32, 4, true), new("K", JetDataType.DateTimeExtended, 42, true, Scale: scale)]);
            Table table = db.OpenTable("EKey");
            long second = (long)Math.Pow(10, scale);
            (long Day, long Seconds)[] cases =
                [(1041529203, 0), (1041529203, 18367), (3652059, 0), (737852, 86401), (737852, 90000), (3652058, 86400), (737852, 18367)];
            for (int i = 0; i < cases.Length; i++)
                table.Insert([i, Planted($"{cases[i].Day:D19}:{cases[i].Seconds * second:D19}:{scale}")]);
        }
        using var managed = TemporaryDatabase.CopyOf(native.Path, "dt2-range-text-");
        using (var connection = AceTestDatabase.Open(native.Path))
            Exec(connection, "ALTER TABLE EKey ALTER COLUMN K TEXT(60)");
        using (var db = JetDatabase.Open(managed.Path, JetOpenMode.Default))
            db.AlterColumn("EKey", "K", new("K", JetDataType.Text, 120, false));
        using var ace = JetDatabase.Open(native.Path);
        using var ours = JetDatabase.Open(managed.Path);
        Assert.Equal(ace.OpenTable("EKey").Rows().OrderBy(row => (int)row[0]!).Select(row => row[1]),
            ours.OpenTable("EKey").Rows().OrderBy(row => (int)row[0]!).Select(row => row[1]));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(7)]
    public void Days_past_9999_and_times_past_24_hours_read_update_index_and_copy_as_ACE_does(byte scale)
    {
        Assert.SkipUnless(AceTestDatabase.SupportsColumnType(TestDatabases.NorthwindAccdb, "DATETIME2"),
            AceTestDatabase.UnsupportedColumnTypeReason("DATETIME2"));
        // (day number, hours, minutes, seconds): ACE stores the time field as it is given, past 24 hours too, and reads
        // a day past 9999-12-31 as 1899-12-30. An ADO recordset writes day 1041529203 at precision 1 through 7.
        (long Day, int Hours, int Minutes, int Seconds)[] cases =
        [
            (3652059, 0, 0, 0), (3652059, 5, 6, 7), (1041529203, 0, 0, 0), (1041529203, 5, 6, 7), (3652059, 24, 0, 0),
            (737852, 24, 0, 1), (737852, 25, 0, 0), (737852, 48, 0, 0), (3652058, 23, 59, 59), (3652058, 24, 0, 0),
            (3652058, 24, 0, 1), (3652057, 25, 0, 0),
        ];
        using var native = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "dt2-range-");
        using (var db = JetDatabase.Open(native.Path, JetOpenMode.Default))
        {
            db.CreateTable("EKey", [new("Id", JetDataType.Int32, 4, true), new("K", JetDataType.DateTimeExtended, 42, true, Scale: scale)]);
            Table table = db.OpenTable("EKey");
            for (int i = 0; i < cases.Length; i++)
            {
                long time = ((cases[i].Hours * 60L + cases[i].Minutes) * 60 + cases[i].Seconds) * (long)Math.Pow(10, scale);
                table.Insert([i, Planted($"{cases[i].Day:D19}:{time:D19}:{scale}")]);
            }
        }
        using var managed = TemporaryDatabase.CopyOf(native.Path, "dt2-range-");

        var seen = new List<string>();
        using (var connection = AceTestDatabase.Open(native.Path))
        {
            for (int i = 0; i < cases.Length; i++)
            {
                using OleDbCommand command = connection.CreateCommand();
                command.CommandText = $"SELECT Year(K),Month(K),Day(K),Hour(K),Minute(K),Second(K) FROM EKey WHERE Id={i}";
                using OleDbDataReader reader = command.ExecuteReader();
                Assert.True(reader.Read());
                seen.Add(string.Join(",", Enumerable.Range(0, 6).Select(c => reader.GetValue(c))));
            }
        }
        using (var db = JetDatabase.Open(native.Path))
        {
            object?[][] rows = db.OpenTable("EKey").Rows().OrderBy(row => (int)row[0]!).ToArray();
            for (int i = 0; i < cases.Length; i++)
            {
                int[] part = [.. seen[i].Split(',').Select(int.Parse)];
                // Hours are not carried into the day: ACE reports Hour 25 on the day it was stored on.
                long ticks = new DateTime(part[0], part[1], part[2]).Ticks
                    + ((part[3] * 60L + part[4]) * 60 + part[5]) * TimeSpan.TicksPerSecond;
                if (ticks > DateTime.MaxValue.Ticks) Assert.IsType<byte[]>(rows[i][1]);
                else Assert.Equal(new DateTime(ticks), rows[i][1]);
            }
        }

        using (var connection = AceTestDatabase.Open(native.Path))
        using (var db = JetDatabase.Open(managed.Path, JetOpenMode.Default))
        {
            Exec(connection, "UPDATE EKey SET K=K");
            Table table = db.OpenTable("EKey");
            foreach (var (id, row) in table.Rows().WithIds().ToArray())
                table.Update(id, row, new HashSet<int>(), new HashSet<int> { 1 });
            Exec(connection, "CREATE INDEX IX_K ON EKey (K)");
            db.CreateIndex("EKey", "IX_K", [("K", false)]);
            Exec(connection, "CREATE TABLE Copies (Id LONG, K DATETIME2)");
            db.CreateTable("Copies", [new("Id", JetDataType.Int32, 4, true), new("K", JetDataType.DateTimeExtended, 42, true)]);
            Exec(connection, "INSERT INTO Copies (Id,K) SELECT Id,K FROM EKey");
            Table copies = db.OpenTable("Copies");
            foreach (object?[] row in table.Rows()) copies.Insert(row);
        }
        Assert.Equal(Snapshot(native.Path), Snapshot(managed.Path));
        Assert.Equal(Snapshot(native.Path, "Copies"), Snapshot(managed.Path, "Copies"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(7)]
    public void Written_updates_keep_a_field_whose_precision_is_the_columns_scale_as_ACE_does(byte scale)
    {
        Assert.SkipUnless(AceTestDatabase.SupportsColumnType(TestDatabases.NorthwindAccdb, "DATETIME2"),
            AceTestDatabase.UnsupportedColumnTypeReason("DATETIME2"));
        // Canonical fields at precisions 7, 0, 3 and 5, DAO's short-day fields at 7, 3 and 0, and the end-of-day and
        // past-24-hours forms at each. The fields whose precision is the scale stay; the others are written at the scale.
        string[] fields =
        [
            "0000000000000737852:0000000183670000000:7", "0000000000000737852:0000000000000018367:0",
            "0000000000000737852:0000000000018367123:3", "000000000737852:0000000183670000000:7",
            "000000000737852:0000000000018367123:3", "000000000737852:0000000000000018367:0",
            "0000000000000737852:0000000864000000000:7", "0000000000000737852:0000000000086400000:3",
            "0000000000000737852:0000000000000086400:0", "0000000000000737852:0000000900000000000:7",
            "0000000000000737852:0000000000090000000:3", "0000000000000737852:0000000000000090000:0",
            "0000000003652059:0000000183670000000:7", "0000000003652059:0000000000018367123:3",
            "0000000003652058:0000000864000000000:7", "0000000003652058:0000000000086400000:3",
            "0000000000000737852:0000000183671230000:7", "0000000000000737852:0000000183670001230:5",
            "000000000737852:0000000864000000000:7", "000000000737852:0000000000090000000:3",
        ];
        using var native = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "dt2-keep-");
        using (var db = JetDatabase.Open(native.Path, JetOpenMode.Default))
        {
            foreach (var (name, columnScale) in new[] { ("Updated", scale), ("Source", (byte)3), ("Target", scale) })
            {
                db.CreateTable(name, [new("Id", JetDataType.Int32, 4, true), new("K", JetDataType.DateTimeExtended, 42, true, Scale: columnScale)]);
                Table table = db.OpenTable(name);
                for (int i = 0; i < fields.Length; i++)
                    table.Insert([i, name == "Target" ? null : Planted(fields[i])]);
            }
            foreach (var (name, first, second) in new[] { ("Twins", "0000000000000737852:0000000183670000000:7", "000000000737852:0000000183670000000:7") })
            {
                db.CreateTable(name, [new("Id", JetDataType.Int32, 4, true), new("K", JetDataType.DateTimeExtended, 42, true, Scale: scale)]);
                db.OpenTable(name).Insert([0, Planted(first)]);
                db.OpenTable(name).Insert([1, Planted(second)]);
            }
        }
        using var managed = TemporaryDatabase.CopyOf(native.Path, "dt2-keep-");
        using (var connection = AceTestDatabase.Open(native.Path))
        using (var db = JetDatabase.Open(managed.Path, JetOpenMode.Default))
        {
            Exec(connection, "UPDATE Updated SET K=K");
            Table updated = db.OpenTable("Updated");
            foreach (var (id, row) in updated.Rows().WithIds().ToArray())
                updated.Update(id, row, new HashSet<int>(), new HashSet<int> { 1 });

            // A copy from a column of another scale is an assignment too: DAO's field into a column of its own
            // precision is copied verbatim, a canonical field of another precision is written at the scale.
            Exec(connection, "UPDATE Target INNER JOIN Source ON Target.Id=Source.Id SET Target.K=Source.K");
            Table target = db.OpenTable("Target");
            var source = db.OpenTable("Source").Rows().ToDictionary(row => (int)row[0]!, row => row[1]);
            foreach (var (id, row) in target.Rows().WithIds().ToArray())
            {
                row[1] = source[(int)row[0]!];
                target.Update(id, row, new HashSet<int> { 1 });
            }

            Exec(connection, "UPDATE Twins SET K=K");
            Table twins = db.OpenTable("Twins");
            foreach (var (id, row) in twins.Rows().WithIds().ToArray())
                twins.Update(id, row, new HashSet<int>(), new HashSet<int> { 1 });
            bool accepted;
            try { Exec(connection, "CREATE UNIQUE INDEX IX_K ON Twins (K)"); accepted = true; }
            catch (OleDbException) { accepted = false; }
            if (accepted) db.CreateIndex("Twins", "IX_K", [("K", false)], isUnique: true);
            else Assert.ThrowsAny<InvalidOperationException>(() => db.CreateIndex("Twins", "IX_K", [("K", false)], isUnique: true));
            Assert.Equal(scale == 7, accepted);
        }
        foreach (string name in new[] { "Updated", "Target", "Twins" })
            Assert.Equal(Snapshot(native.Path, name), Snapshot(managed.Path, name));
    }

    [Theory]
    [InlineData(0, "TEXT(60)")]
    [InlineData(1, "TEXT(60)")]
    [InlineData(2, "TEXT(60)")]
    [InlineData(3, "TEXT(60)")]
    [InlineData(4, "TEXT(60)")]
    [InlineData(5, "TEXT(60)")]
    [InlineData(6, "TEXT(60)")]
    [InlineData(7, "TEXT(60)")]
    [InlineData(3, "MEMO")]
    [InlineData(5, "MEMO")]
    public void Altering_a_field_stored_below_precision_seven_to_text_matches_ACE(byte scale, string destination)
    {
        Assert.SkipUnless(AceTestDatabase.SupportsColumnType(TestDatabases.NorthwindAccdb, "DATETIME2"),
            AceTestDatabase.UnsupportedColumnTypeReason("DATETIME2"));
        using var native = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "dt2-text-precision-");
        using (var db = JetDatabase.Open(native.Path, JetOpenMode.Default))
            db.CreateTable("EKey", [new("Id", JetDataType.Int32, 4, true), new("K", JetDataType.DateTimeExtended, 42, true, Scale: scale)]);
        using (var connection = AceTestDatabase.Open(native.Path))
        {
            Exec(connection, "INSERT INTO EKey (Id,K) VALUES (1,'2021-03-04 05:06:07.1234567')");
            Exec(connection, "INSERT INTO EKey (Id,K) VALUES (2,'2021-03-04 15:16:17.0000001')");
            Exec(connection, "INSERT INTO EKey (Id,K) VALUES (3,'2021-03-04 15:16:17.9999999')");
            Exec(connection, "UPDATE EKey SET K=K");
        }
        using var managed = TemporaryDatabase.CopyOf(native.Path, "dt2-text-precision-");
        using var ours = JetDatabase.Open(managed.Path, JetOpenMode.Default);
        using (var connection = AceTestDatabase.Open(native.Path))
        {
            Exec(connection, $"CREATE TABLE Shape (K {destination})");
            Exec(connection, $"ALTER TABLE EKey ALTER COLUMN K {destination}");
        }
        ColumnDef shape;
        using (var ace = JetDatabase.Open(native.Path)) shape = ace.OpenTable("Shape").Definition.RequireColumn("K");
        ours.AlterColumn("EKey", "K", new ColumnSpec("K", shape.Type, shape.Length, shape.IsFixedLength, Precision: shape.Precision, Scale: shape.Scale));
        using var expected = JetDatabase.Open(native.Path);
        Assert.Equal(expected.OpenTable("EKey").Rows().OrderBy(row => (int)row[0]!).Select(row => row[1]),
            ours.OpenTable("EKey").Rows().OrderBy(row => (int)row[0]!).Select(row => row[1]));
    }

    [Fact]
    public void A_calculated_datetime2_column_scans_a_table_holding_the_end_of_9999()
    {
        Assert.SkipUnless(AceTestDatabase.SupportsColumnType(TestDatabases.NorthwindAccdb, "DATETIME2"),
            AceTestDatabase.UnsupportedColumnTypeReason("DATETIME2"));
        dynamic? engine = AceTestDatabase.CreateDaoEngine();
        Assert.SkipUnless(engine is not null, "DAO is required to add a calculated DATETIME2 column.");
        using var native = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "dt2-calculated-");
        using (var db = JetDatabase.Open(native.Path, JetOpenMode.Default))
            db.CreateTable("T", [new("Id", JetDataType.Int32, 4, true), new("K", JetDataType.DateTimeExtended, 42, true)]);
        using (var connection = AceTestDatabase.Open(native.Path))
        {
            Exec(connection, "INSERT INTO T (Id,K) VALUES (1,'2021-03-04 05:06:07.1234567')");
            Exec(connection, "INSERT INTO T (Id,K) VALUES (2,'9999-12-31 23:59:59.99999995')");
            Exec(connection, "INSERT INTO T (Id,K) VALUES (3,NULL)");
        }
        dynamic dao = engine!.OpenDatabase(native.Path);
        try
        {
            dynamic td = dao.TableDefs["T"];
            dynamic field = td.CreateField("C", 26);
            field.Expression = "[K]";
            td.Fields.Append(field);
        }
        finally { dao.Close(); }
        AceTestDatabase.ReleaseAbandonedComObjects();

        using var ours = JetDatabase.Open(native.Path);
        Table table = ours.OpenTable("T");
        ColumnDef calculated = table.Definition.RequireColumn("C");
        Assert.Equal(JetDataType.DateTimeExtended, calculated.Type);
        object?[][] rows = table.Rows().OrderBy(row => (int)row[0]!).ToArray();
        Assert.Equal(3, rows.Length);
        Assert.Equal(new DateTime(2021, 3, 4, 5, 6, 7).AddTicks(1234567), rows[0][2]);
        // The end of 9999 is the same raw field in the stored column and in the calculated one that copies it.
        Assert.Equal(Convert.ToHexString(Assert.IsType<byte[]>(rows[1][1])), Convert.ToHexString(Assert.IsType<byte[]>(rows[1][2])));
        Assert.Null(rows[2][2]);
    }

    private static void AssertKeysMatchAccess(string indexDdl)
    {
        // ACE 17 / Access 2019+ only. CI installs the 2016 redistributable, which cannot create the column at
        // all — a failure there would say nothing about LibRed's encoding.
        Assert.SkipUnless(
            AceTestDatabase.SupportsColumnType(TestDatabases.NorthwindAccdb, "DATETIME2"),
            AceTestDatabase.UnsupportedColumnTypeReason("DATETIME2"));

        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "libred-dt2key-");
        try
        {
            using (var raised = JetDatabase.Open(path, JetOpenMode.Default))
                raised.EnsureFormatAtLeast(Formats.JetVersion.Version17_2019);

            using (OleDbConnection connection = AceTestDatabase.Open(path))
            {
                Exec(connection, "CREATE TABLE EKey (K DATETIME2, V LONG)");
                Exec(connection, indexDdl);
                for (int i = 0; i < Literals.Length; i++)
                    Exec(connection, $"INSERT INTO EKey (K, V) VALUES ({Literals[i]}, {i})");
            }

            using var db = JetDatabase.Open(path);
            var table = db.OpenTable("EKey");
            var def = table.Definition;
            IndexDef index = def.Indexes.Single(i => i.Columns.Any(c => c.Column.Name == "K"));
            int kIdx = def.FindColumn("K")!.Index;
            var decoder = new RowCodec(def.Columns, db.Format);

            int checkedKeys = 0;
            foreach ((byte[] accessKey, RowId rowId) in new IndexCursor(table.Channel, index.RootPage).RawEntries())
            {
                var value = (DateTime)decoder.Decode(db.ReadDataPage(rowId.Page).GetRow(rowId.Row))[kIdx]!;

                var values = new object?[def.Columns.Count];
                values[kIdx] = value;
                byte[] ours = IndexKeyCodec.Encode(index.Columns, values);

                Assert.True(accessKey.AsSpan().SequenceEqual(ours),
                    $"{value:O}: access={Convert.ToHexString(accessKey)} ours={Convert.ToHexString(ours)}");
                checkedKeys++;
            }

            Assert.Equal(Literals.Length, checkedKeys);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    private static void Exec(OleDbConnection connection, string sql)
    {
        using OleDbCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
