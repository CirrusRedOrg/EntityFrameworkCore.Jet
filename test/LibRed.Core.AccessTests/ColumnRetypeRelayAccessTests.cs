using System.Data.OleDb;
using LibRed;
using LibRed.Catalog;
using LibRed.Storage;
using LibRed.Tests.Shared;
using Xunit;

namespace LibRed.Core.Tests;

// ACE's in-place ALTER COLUMN: the descriptor is edited and every row re-laid where it stands, rather than the
// table being rebuilt. The re-lay has to read each row exactly as it is on disk, and a table's rows are not
// uniform — ADD COLUMN is metadata-only, so rows written at different times carry different widths, different
// variable-slot counts, and sometimes no variable trailer at all. Each test below is one of those shapes, with
// ACE asked to read the result, because a mis-laid row is a file ACE rejects rather than one LibRed misreads.
[Collection(AceCollection.Name)]
public class ColumnRetypeRelayAccessTests(ITestOutputHelper output)
{
    // BuildRelaidRecord sized the variable section from the ROW's stored numVar while the retyped column's
    // descriptor takes its index from the TDEF's 0x2B. ADD COLUMN is metadata-only, so every pre-existing row
    // carries fewer slots than 0x2B — and the retyped column then landed on the wrong slot, which is the file
    // ACE rejects with "A column Id is incorrect".
    [Fact]
    public void A_retype_after_adding_a_variable_column_keeps_rows_readable()
    {
        string path = TemporaryDatabase.CreatePath("relay-addcol-");
        try
        {
            CreateWithAce(path, ["CREATE TABLE T (K LONG, A LONG, B TEXT(30))"]);
            using (var connection = AceTestDatabase.Open(path))
                Exec(connection, "INSERT INTO T (K, A, B) VALUES (1, 42, 'b1')");

            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                Assert.True(db.AddColumn("T", new ColumnSpec("C", JetDataType.Text, 30, IsFixedLength: false)));
                db.AlterColumnTypeInPlace("T", "A", new ColumnSpec("A", JetDataType.Text, 20, IsFixedLength: false));
            }

            using var ace = AceTestDatabase.Open(path);
            using var read = ace.CreateCommand();
            read.CommandText = "SELECT A, B FROM T WHERE K = 1";
            using OleDbDataReader reader = read.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal("42", reader.GetString(0));
            Assert.Equal("b1", reader.GetString(1));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // The same function derived hasVar from the schema alone, dropping the "ColumnId < storedCount" qualifier
    // its two siblings carry. A row written before the table's first variable ADD has no variable trailer at
    // all, so parsing it as though it had one reads fixed bytes as an offset table.
    [Fact]
    public void A_retype_reads_rows_written_before_the_first_variable_column()
    {
        string path = TemporaryDatabase.CreatePath("relay-hasvar-");
        try
        {
            CreateWithAce(path, ["CREATE TABLE T (K LONG, A LONG, N LONG)"]);   // all fixed: no trailer
            using (var connection = AceTestDatabase.Open(path))
                Exec(connection, "INSERT INTO T (K, A, N) VALUES (1, 42, 7)");

            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                Assert.True(db.AddColumn("T", new ColumnSpec("M", JetDataType.Text, 30, IsFixedLength: false)));
                db.AlterColumnTypeInPlace("T", "A", new ColumnSpec("A", JetDataType.Double, 8, IsFixedLength: true));
            }

            using var ace = AceTestDatabase.Open(path);
            using var read = ace.CreateCommand();
            read.CommandText = "SELECT A, N FROM T WHERE K = 1";
            using OleDbDataReader reader = read.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal(42d, reader.GetDouble(0));
            Assert.Equal(7, reader.GetInt32(1));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // The re-lay pinned the fixed-region length to rows[0] and applied it to every row. ADD COLUMN of a FIXED
    // column is metadata-only, so a table legitimately holds short rows written before it alongside full-width
    // ones — and one length for both truncates the long rows or drags the short rows' variable data upward.
    [Fact]
    public void A_retype_handles_rows_of_two_different_fixed_widths()
    {
        string path = TemporaryDatabase.CreatePath("relay-mixed-width-");
        try
        {
            CreateWithAce(path, ["CREATE TABLE T (K LONG, A LONG, B TEXT(30))"]);
            using (var connection = AceTestDatabase.Open(path))
                Exec(connection, "INSERT INTO T (K, A, B) VALUES (1, 11, 'first')");

            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                Assert.True(db.AddColumn("T", new ColumnSpec("X", JetDataType.Int32, 4, IsFixedLength: true)));
                Insert(db, "T", ("K", 2), ("A", 22), ("B", "second"), ("X", 99));   // now a WIDER row
                db.AlterColumnTypeInPlace("T", "A", new ColumnSpec("A", JetDataType.Double, 8, IsFixedLength: true));
            }

            using var ace = AceTestDatabase.Open(path);
            using var read = ace.CreateCommand();
            read.CommandText = "SELECT K, A, B, X FROM T ORDER BY K";
            using OleDbDataReader reader = read.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal(11d, reader.GetDouble(1));
            Assert.Equal("first", reader.GetString(2));
            Assert.True(reader.IsDBNull(3));                 // written before X existed
            Assert.True(reader.Read());
            Assert.Equal(22d, reader.GetDouble(1));
            Assert.Equal("second", reader.GetString(2));
            Assert.Equal(99, reader.GetInt32(3));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // The re-lay reaches RowCodec.AssembleRow but never RowCodec.Encode, where the declared-width check
    // used to live — so a narrowing retype wrote values wider than the column declares.
    [Fact]
    public void A_retype_that_would_overflow_the_new_width_is_refused()
    {
        string path = TemporaryDatabase.CreatePath("relay-width-");
        try
        {
            CreateWithAce(path, ["CREATE TABLE T (K LONG, N LONG)"]);
            using (var connection = AceTestDatabase.Open(path))
                Exec(connection, "INSERT INTO T (K, N) VALUES (1, 1234567890)");

            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var error = Assert.Throws<InvalidOperationException>(() => db.AlterColumnTypeInPlace(
                "T", "N", new ColumnSpec("N", JetDataType.Text, 4, IsFixedLength: false)));   // 2 characters
            output.WriteLine(error.Message);
            Assert.Contains("too small to accept", error.Message);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // Narrowing is a retype like any other, so the re-lay's width check refuses a value wider than the new
    // declaration, with ACE's message — rather than leaving exactly what the insert-time check exists to prevent.
    [Fact]
    public void Narrowing_a_column_below_its_stored_values_is_refused()
    {
        string path = TemporaryDatabase.CreatePath("narrow-");
        try
        {
            CreateWithAce(path, ["CREATE TABLE T (K LONG, V TEXT(100))"]);
            using (var connection = AceTestDatabase.Open(path))
                Exec(connection, "INSERT INTO T (K, V) VALUES (1, 'a value far longer than five')");

            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var error = Assert.Throws<InvalidOperationException>(() => db.AlterColumn(
                "T", "V", new ColumnSpec("V", JetDataType.Text, 10, IsFixedLength: false)));
            output.WriteLine(error.Message);
            Assert.Contains("too small to accept", error.Message);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // Retyping AWAY from DECIMAL left precision and scale sitting in the descriptor's LANGID bytes, because
    // only the decimal arm of that type-keyed union was ever written.
    [Fact]
    public void Retyping_away_from_decimal_restores_the_collation_bytes()
    {
        string path = TemporaryDatabase.CreatePath("decimal-union-");
        try
        {
            using var db = JetDatabase.Open(CreateWithAce(path,
                ["CREATE TABLE T (K LONG, D DECIMAL(12,3))"]), JetOpenMode.Default);

            db.AlterColumnTypeInPlace("T", "D", new ColumnSpec("D", JetDataType.Text, 50, IsFixedLength: false));
            db.Catalog.Invalidate();

            ColumnDef retyped = db.Catalog.FindTable("T")!.FindColumn("D")!;
            output.WriteLine($"collation after retype: {retyped.Collation}");
            Assert.Equal(db.Collation, retyped.Collation);   // NOT 0x030C, the old precision/scale pair
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // ACE builds every re-laid row in one buffer it never clears, so a row that writes no value to its new slot (a
    // Null) leaves what the row before it left there — and the row before is the one ACE visited, which is the table's
    // order only when ACE scans no index. It scans the unique one, else the one with the most distinct keys, else the one
    // named last, never an IGNORE NULL one, and the index need not hold the column: K3 below is not the column altered.
    // Each case is compared record for record with ACE's own ALTER over a copy of one starting file.
    [Theory]
    [InlineData("LONG", "DOUBLE", 0, "")]
    [InlineData("LONG", "DOUBLE", 0, "CREATE INDEX IX ON E (K)")]
    [InlineData("LONG", "DOUBLE", 0, "CREATE INDEX IX ON E (K DESC)")]
    [InlineData("LONG", "DOUBLE", 0, "CREATE UNIQUE INDEX IX ON E (K)")]
    [InlineData("LONG", "DOUBLE", 0, "CREATE INDEX IX ON E (K, Id)")]
    [InlineData("LONG", "DOUBLE", 0, "CREATE INDEX IX ON E (Id)")]
    [InlineData("LONG", "DOUBLE", 0, "CREATE INDEX IX ON E (K) WITH IGNORE NULL")]
    [InlineData("LONG", "DOUBLE", 0, "CREATE INDEX IX3 ON E (K3)")]
    [InlineData("LONG", "DOUBLE", 0, "CREATE INDEX IX3 ON E (K3 DESC)")]
    [InlineData("LONG", "DOUBLE", 0, "CREATE INDEX IX ON E (K);CREATE INDEX IX3 ON E (K3)")]
    [InlineData("LONG", "DOUBLE", 0, "CREATE INDEX IX3 ON E (K3);CREATE INDEX IY ON E (Id)")]
    [InlineData("LONG", "DOUBLE", 0, "CREATE UNIQUE INDEX PK ON E (K3) WITH PRIMARY;CREATE INDEX IX ON E (K)")]
    [InlineData("LONG", "DOUBLE", 0, "CREATE UNIQUE INDEX IA ON E (K);CREATE INDEX IB ON E (K3)")]
    [InlineData("LONG", "DOUBLE", 0, "CREATE UNIQUE INDEX IB ON E (K);CREATE INDEX IA ON E (K3)")]
    [InlineData("LONG", "DOUBLE", 1, "CREATE INDEX IA ON E (K);CREATE INDEX IB ON E (K3)")]
    [InlineData("LONG", "DOUBLE", 0, "CREATE INDEX IA ON E (K3);CREATE INDEX IB ON E (Id)")]
    [InlineData("LONG", "DOUBLE", 0, "CREATE INDEX IB ON E (K3);CREATE INDEX IA ON E (Id)")]
    [InlineData("DATETIME", "DOUBLE", 0, "CREATE INDEX IX ON E (K)")]
    [InlineData("DATETIME", "DATETIME2", 0, "")]
    [InlineData("DATETIME", "DATETIME2", 0, "CREATE INDEX IX ON E (K)")]
    [InlineData("DATETIME2", "DATETIME2", 0, "CREATE INDEX IX ON E (K)")]
    [InlineData("DATETIME2", "DATETIME2", 0, "CREATE UNIQUE INDEX IX ON E (K)")]
    [InlineData("DATETIME2", "DATETIME", 0, "")]
    [InlineData("DATETIME2", "DATETIME", 0, "CREATE INDEX IX ON E (K)")]
    public void A_retype_visits_rows_in_the_order_ACE_scans_them_in(string source, string destination, int sharedKey, string indexes)
    {
        bool extended = source == "DATETIME2" || destination == "DATETIME2";
        if (extended)
            Assert.SkipUnless(AceTestDatabase.SupportsColumnType(TestDatabases.NorthwindAccdb, "DATETIME2"),
                AceTestDatabase.UnsupportedColumnTypeReason("DATETIME2"));
        string[] literals = source switch
        {
            "LONG" => ["30", "10", "NULL", "20", "NULL", "50", "40"],
            "DATETIME" => ["#2021-03-04 05:06:07#", "#2021-03-05 05:06:07#", "NULL", "#2021-03-07 05:06:07#", "NULL", "#2021-03-09 05:06:07#", "#2021-03-08 05:06:07#"],
            _ => ["'2021-03-04 05:06:07.1234567'", "'2021-03-05 05:06:07.1234567'", "NULL", "'2021-03-07 05:06:07.1234567'", "NULL", "'2021-03-09 05:06:07.1234567'", "'2021-03-08 05:06:07.1234567'"],
        };
        // K3 is a second column an index can hold: seven distinct keys, or (sharedKey) four.
        int[] k3 = sharedKey == 0 ? [5, 3, 7, 1, 6, 2, 4] : [5, 3, 5, 1, 3, 2, 1];

        using var native = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "retype-order-ace-");
        if (extended)
            using (var db = JetDatabase.Open(native.Path, JetOpenMode.Default)) db.EnsureFormatAtLeast(Formats.JetVersion.Version17_2019);
        using (var connection = AceTestDatabase.Open(native.Path))
        {
            Exec(connection, $"CREATE TABLE E (Id LONG, K {source}, K3 LONG)");
            Exec(connection, $"CREATE TABLE Shape (K {destination})");
            for (int i = 0; i < literals.Length; i++)
                Exec(connection, $"INSERT INTO E (Id, K, K3) VALUES ({i + 1}, {literals[i]}, {k3[i]})");
            foreach (string index in indexes.Split(';', StringSplitOptions.RemoveEmptyEntries)) Exec(connection, index);
        }
        using var managed = TemporaryDatabase.CopyOf(native.Path, "retype-order-lr-");

        using (var connection = AceTestDatabase.Open(native.Path)) Exec(connection, $"ALTER TABLE E ALTER COLUMN K {destination}");
        using (var db = JetDatabase.Open(managed.Path, JetOpenMode.Default))
        {
            ColumnDef shape = db.OpenTable("Shape").Definition.RequireColumn("K");
            db.AlterColumn("E", "K", new ColumnSpec("K", shape.Type, shape.Length, shape.IsFixedLength, Precision: shape.Precision, Scale: shape.Scale));
        }
        Assert.Equal(Records(native.Path), Records(managed.Path));

        static string[] Records(string path)
        {
            using var db = JetDatabase.Open(path);
            Table table = db.OpenTable("E");
            bool[] id = table.DecodeOnly([table.Definition.RequireColumn("Id").Index]);
            return [.. table.Rows(id).WithIds().Select(r => $"{r.Values[0]} {Convert.ToHexString(db.ReadDataPage(r.Id.Page).GetRow(r.Id.Row))}")];
        }
    }

    private static string CreateWithAce(string path, string[] ddl)
    {
        JetDatabase.Create(path);
        using var connection = AceTestDatabase.Open(path);
        foreach (string sql in ddl) Exec(connection, sql);
        return path;
    }

    private static void Insert(JetDatabase db, string table, params (string Column, object Value)[] cells)
    {
        Table t = db.OpenTable(table);
        var values = new object?[t.Definition.Columns.Count];
        foreach ((string column, object value) in cells)
            values[t.Definition.FindColumn(column)!.Index] = value;
        t.Insert(values);
    }

    private static void Exec(OleDbConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}