using System.Buffers.Binary;
using System.Data.OleDb;
using LibRed.Catalog;
using LibRed.Storage;
using Xunit;

namespace LibRed.Core.Tests;

// ACE stores at most 4060 bytes per record, excluding anything on LVAL pages, and LibRed now enforces the
// same (JetFormatBase.MaxRecordSize).
//
// Enforcing it is not politeness. The page could hold 4080 - 4096 less the 14-byte header and a 2-byte slot
// - and LibRed used to write into that band happily, producing a row ACE cannot read: it fails while
// materialising the row with "you and another user are attempting to change the same data at the same
// time", a concurrency message with nothing to do with the cause. Above 4080 it did not even get that far,
// throwing ArgumentOutOfRangeException out of the offset arithmetic.
//
// The 20-byte reserve between 4060 and what the page holds is measured, not explained.
[Collection(AceCollection.Name)]
public class RecordSizeAccessTests(ITestOutputHelper output) : TempDatabaseTest
{
    /// <summary>Row overhead for a table of <paramref name="columns"/> TEXT columns plus a LONG key: the
    /// 2-byte count, the fixed key, the variable-offset table, numVar, and the null bitmap.</summary>
    private static int Overhead(int columns) => 2 + 4 + (columns + 1) * 2 + 2 + (columns + 1 + 7) / 8;

    private static List<ColumnSpec> Specs(int columns)
    {
        var specs = new List<ColumnSpec> { new("Id", JetDataType.Int32, 4, IsFixedLength: true) };
        for (int i = 0; i < columns; i++)
            specs.Add(new ColumnSpec($"C{i}", JetDataType.Text, 510, IsFixedLength: false));
        return specs;
    }

    private static string Ddl(int columns) =>
        "CREATE TABLE WideRow (Id LONG PRIMARY KEY, "
        + string.Join(", ", Enumerable.Range(0, columns).Select(i => $"C{i} TEXT(255)")) + ")";

    // The cap is flat: these three shapes differ by 23 bytes of overhead, and the record total lands on the
    // same value each time. That is what rules out a limit derived from the row's layout, and so what makes
    // a single constant the right fix.
    [Theory]
    [InlineData(9)]
    [InlineData(12)]
    [InlineData(20)]
    public void Ace_stores_at_most_the_documented_record_size(int columns)
    {
        const int full = 7;
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "recsize-ace-");
        using OleDbConnection connection = AceTestDatabase.Open(path);
        using (OleDbCommand ddl = connection.CreateCommand())
        {
            ddl.CommandText = Ddl(columns);
            ddl.ExecuteNonQuery();
        }

        int id = 0, accepted = 0, rejected = 0;
        for (int tail = 1; tail <= 255 && rejected == 0; tail++)
        {
            string names = string.Join(", ", Enumerable.Range(0, full + 1).Select(i => $"C{i}"));
            string slots = string.Join(", ", Enumerable.Range(0, full + 1).Select(_ => "?"));
            using OleDbCommand insert = connection.CreateCommand();
            insert.CommandText = $"INSERT INTO WideRow (Id, {names}) VALUES ({++id}, {slots})";
            for (int i = 0; i < full; i++)
                insert.Parameters.Add($"c{i}", OleDbType.VarWChar, 255).Value = new string('a', 255);
            insert.Parameters.Add("t", OleDbType.VarWChar, 255).Value = new string('a', tail);

            int record = full * 510 + tail * 2 + Overhead(columns);
            try { insert.ExecuteNonQuery(); accepted = record; }
            catch (OleDbException) { rejected = record; }
        }

        int cap = TestDatabases.FormatOf(path).MaxRecordSize;
        output.WriteLine($"{columns} columns: accepted up to {accepted}, refused {rejected} (cap {cap})");

        Assert.True(rejected > cap, $"ACE accepted a {rejected}-byte record, above the {cap} cap.");
        // Text steps in 2-byte units, so the last accepted record lands on the cap or one below it.
        Assert.InRange(accepted, cap - 1, cap);
    }

    // A dropped fixed column does not give its bytes back: DROP COLUMN is a metadata edit, every survivor
    // keeps the offset it had, and the gap stays in every row as dead space. So the region a new column has
    // to fit into is where the live columns END, not what they add up to — and counting the sum let a column
    // in that would take the rows past the cap, the very shape ACE refuses to open a database for. ACE is the
    // oracle for both halves: whether it allows the ADD, and whether it can still read the table afterwards.
    [Fact]
    public void Adding_a_column_counts_the_hole_a_dropped_one_left()
    {
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "recsize-hole-");
        using OleDbConnection connection = AceTestDatabase.Open(path);

        // Eight 500-byte binaries fill the fixed region to 4000, leaving no room for a ninth.
        using (OleDbCommand ddl = connection.CreateCommand())
        {
            ddl.CommandText = "CREATE TABLE Holed (Id LONG PRIMARY KEY, "
                + string.Join(", ", Enumerable.Range(0, 8).Select(i => $"B{i} BINARY(500)")) + ")";
            ddl.ExecuteNonQuery();
        }

        // ACE's own answer to dropping one and adding another the same size.
        string? aceRefusal = null;
        // B0 is in the MIDDLE of the fixed region, so the survivors above it keep their offsets and the hole
        // stays. Dropping the last column would simply lower the high-water and prove nothing.
        foreach (string sql in new[] { "ALTER TABLE Holed DROP COLUMN B0", "ALTER TABLE Holed ADD COLUMN B8 BINARY(500)" })
        {
            using OleDbCommand alter = connection.CreateCommand();
            alter.CommandText = sql;
            try { alter.ExecuteNonQuery(); }
            catch (OleDbException e) { aceRefusal = e.Message.Trim(); break; }
        }
        output.WriteLine($"ACE drop-then-add: {aceRefusal ?? "accepted"}");

        string libred = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "recsize-hole-lib-");
        using (var database = JetDatabase.Open(libred, JetOpenMode.Default))
        {
            var specs = new List<ColumnSpec> { new("Id", JetDataType.Int32, 4, IsFixedLength: true) };
            for (int i = 0; i < 8; i++) specs.Add(new ColumnSpec($"B{i}", JetDataType.Binary, 500, IsFixedLength: true));
            database.CreateTable("Holed", specs, primaryKey: ["Id"]);
            Assert.True(database.DropColumn("Holed", "B0"));

            Exception? refused = Record.Exception(() =>
                database.AddColumn("Holed", new ColumnSpec("B8", JetDataType.Binary, 500, IsFixedLength: true)));
            output.WriteLine($"LibRed drop-then-add: {refused?.Message ?? "accepted"}");
            Assert.Equal(aceRefusal is null, refused is null);
        }
        TemporaryDatabase.Delete(libred);
    }

    [Fact]
    public void LibRed_refuses_a_record_ace_would_refuse_and_leaves_the_file_alone()
    {
        const int columns = 12;
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "recsize-refuse-");
        using var database = JetDatabase.Open(path, JetOpenMode.Default);
        database.CreateTable("WideRow", Specs(columns), primaryKey: ["Id"]);
        Table table = database.OpenTable("WideRow");

        // One character past the cap: 7 full columns plus 228 characters is 4062 bytes.
        var values = new object?[columns + 1];
        values[0] = 1;
        for (int i = 0; i < 7; i++) values[i + 1] = new string('a', 255);
        values[8] = new string('a', 228);

        var thrown = Assert.Throws<InvalidOperationException>(() => table.Insert(values));
        Assert.Contains("Record is too large", thrown.Message);
        Assert.Empty(table.Rows());
    }

    // The 20-byte reserve is unexplained, and the error ACE gives for a record inside it names row locking,
    // which is suggestive: row-level locking arrived in Jet 4, the same generation as this reserve.
    //
    // This does not test that theory - if the engine always reserves the space so a file stays portable
    // between clients, both modes behave identically and the theory predicts the null result. What it does
    // test is that assumption of portability, which is what licenses LibRed enforcing one constant for
    // everybody: LibRed has no locking mode at all, so a limit that moved with the mode would mean LibRed
    // had silently picked a side.
    [Theory]
    [InlineData(0)]   // page-level locking
    [InlineData(1)]   // row-level locking
    public void The_record_limit_does_not_move_with_the_locking_mode(int lockingMode)
    {
        const int columns = 12;
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, $"recsize-lock{lockingMode}-");
        using var connection = new OleDbConnection(
            $"Provider=Microsoft.ACE.OLEDB.16.0;Data Source={path};"
            + $"Jet OLEDB:Database Locking Mode={lockingMode};OLE DB Services=-4;");
        connection.Open();

        using (OleDbCommand ddl = connection.CreateCommand())
        {
            ddl.CommandText = Ddl(columns);
            ddl.ExecuteNonQuery();
        }

        int cap = TestDatabases.FormatOf(path).MaxRecordSize;
        foreach (int tail in new[] { 227, 228 })
        {
            string names = string.Join(", ", Enumerable.Range(0, 8).Select(i => $"C{i}"));
            string slots = string.Join(", ", Enumerable.Range(0, 8).Select(_ => "?"));
            using OleDbCommand insert = connection.CreateCommand();
            insert.CommandText = $"INSERT INTO WideRow (Id, {names}) VALUES ({tail}, {slots})";
            for (int i = 0; i < 7; i++)
                insert.Parameters.Add($"c{i}", OleDbType.VarWChar, 255).Value = new string('a', 255);
            insert.Parameters.Add("t", OleDbType.VarWChar, 255).Value = new string('a', tail);

            int record = 7 * 510 + tail * 2 + Overhead(columns);
            Exception? failure = Record.Exception(() => insert.ExecuteNonQuery());
            output.WriteLine($"mode={lockingMode} record={record}: {(failure is null ? "accepted" : "refused")}");
            Assert.Equal(record > cap, failure is not null);
        }
    }

    // UPDATE has to enforce the same cap. It is a separate path: the insert guard sits before the
    // page-search, but an update first tries to rewrite the row where it already is, and a row that grows
    // past the cap while still fitting its page would take that branch and never reach the search.
    [Fact]
    public void An_update_that_grows_a_row_past_the_cap_is_refused()
    {
        const int columns = 12;
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "recsize-update-");
        using var database = JetDatabase.Open(path, JetOpenMode.Default);
        database.CreateTable("WideRow", Specs(columns), primaryKey: ["Id"]);
        Table table = database.OpenTable("WideRow");

        // A small row, well inside the cap and alone on its page.
        var values = new object?[columns + 1];
        values[0] = 1;
        values[1] = "seed";
        table.Insert(values);

        RowId id = table.Rows().WithIds().Single().Id;
        object?[] grown = (object?[])values.Clone();
        for (int i = 0; i < 7; i++) grown[i + 1] = new string('a', 255);
        grown[8] = new string('a', 228);   // 4062 bytes, two past the cap

        var thrown = Assert.Throws<InvalidOperationException>(
            () => table.Update(id, grown, new HashSet<int>(Enumerable.Range(1, 8))));
        Assert.Contains("Record is too large", thrown.Message);

        // The original row survives untouched.
        Assert.Equal("seed", Assert.IsType<string>(table.Rows().Single()[1]));
    }

    // The third writer: RewriteRowRaw takes a pre-built record, so it bypasses RowCodec.Encode and both
    // guarded entry points. Its caller is the in-place ALTER re-lay, which makes rows longer by design, so
    // it is the path most likely to cross the cap rather than the least.
    [Fact]
    public void A_raw_row_rewrite_is_bounded_too()
    {
        const int columns = 12;
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "recsize-raw-");
        using (var database = JetDatabase.Open(path, JetOpenMode.Default))
        {
            database.CreateTable("WideRow", Specs(columns), primaryKey: ["Id"]);
            var values = new object?[columns + 1];
            values[0] = 1;
            values[1] = "seed";
            database.OpenTable("WideRow").Insert(values);
        }

        using var channel = LibRed.IO.PageChannel.Open(path, JetOpenMode.Default);
        var catalog = new JetCatalog(channel);
        TableDefinition definition = catalog.FindTable("WideRow")!;
        var table = new Table(channel, definition, catalog, databaseCollation: null);
        RowId id = table.Rows().WithIds().Single().Id;

        var inserter = new RowInserter(channel, definition, databaseCollation: null);
        var thrown = Assert.Throws<InvalidOperationException>(
            () => inserter.RewriteRowRaw(id, new byte[4062]));
        Assert.Contains("Record is too large", thrown.Message);

        Assert.Equal("seed", Assert.IsType<string>(table.Rows().Single()[1]));
    }

    // A record past the cap, which only another writer can leave: ACE reads no value from it, not even its key, so
    // a scan, a seek, an UPDATE of it and a DELETE that finds it by key all fail, while COUNT(*) counts it, a
    // DELETE with no WHERE empties the table, and the table's other rows read and update as ever. LibRed refuses
    // and allows the same, through the Table operation each statement comes down to.
    [Fact]
    public void A_record_past_the_cap_is_counted_and_truncated_but_never_read()
    {
        const int columns = 12;
        string origin = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "recsize-overcap-");
        (RowId big, RowId small) = PlantOverCapRecord(origin, columns, 4070);

        foreach ((string sql, bool fails) in new[]
        {
            ("SELECT Id FROM WideRow", true),
            ("SELECT Id FROM WideRow WHERE Id = 1", true),
            ("UPDATE WideRow SET Id = 3 WHERE Id = 1", true),
            ("DELETE FROM WideRow WHERE Id = 1", true),
            ("SELECT COUNT(*) FROM WideRow", false),
            ("UPDATE WideRow SET C0 = 'y' WHERE Id = 2", false),
            ("DELETE FROM WideRow", false),
        })
        {
            string copy = TemporaryDatabase.CopyPath(origin, "recsize-overcap-ace-");
            using OleDbConnection connection = AceTestDatabase.Open(copy);
            using OleDbCommand command = connection.CreateCommand();
            command.CommandText = sql;
            Exception? failure = Record.Exception(() =>
            {
                using OleDbDataReader reader = command.ExecuteReader();
                // The provider fetches a value only when it is asked for, and that fetch is what fails.
                while (reader.Read())
                    for (int i = 0; i < reader.FieldCount; i++) reader.GetValue(i);
            });
            output.WriteLine($"ACE {sql}: {failure?.Message.Trim() ?? "ran"}");
            Assert.Equal(fails, failure is not null);
        }

        using var database = JetDatabase.Open(origin, JetOpenMode.Default);
        Table table = database.OpenTable("WideRow");
        Assert.Throws<InvalidDataException>(() => table.Rows().ToList());
        Assert.Throws<InvalidDataException>(() => table.Rows(table.DecodeOnly([0])).ToList());
        Assert.Throws<InvalidDataException>(() => table.GetRow(big));
        Assert.Throws<InvalidDataException>(() => table.Update(big, new object?[columns + 1], new HashSet<int> { 0 }));
        Assert.Throws<InvalidDataException>(() => table.Delete(big));
        Assert.Equal(2, table.Rows(table.DecodeOnly([])).Count());

        object?[] other = table.GetRow(small)!;
        other[1] = "y";
        table.Update(small, other, new HashSet<int> { 1 });
        Assert.Equal("y", table.GetRow(small)![1]);

        table.Truncate();
        Assert.Empty(table.Rows());
    }

    /// <summary>Table WideRow with two rows: Id 2 a small one, and Id 1 a record of exactly <paramref name="size"/>
    /// bytes, past the cap, written by hand onto its own page in place of a full-width seed — LibRed itself refuses
    /// to write one.</summary>
    private static (RowId Big, RowId Small) PlantOverCapRecord(string path, int columns, int size)
    {
        RowId big, small;
        TableDefinition definition;
        using (var database = JetDatabase.Open(path, JetOpenMode.Default))
        {
            database.CreateTable("WideRow", Specs(columns), primaryKey: ["Id"]);
            Table table = database.OpenTable("WideRow");
            var seed = new object?[columns + 1];
            seed[0] = 1;
            for (int i = 0; i < 7; i++) seed[i + 1] = new string('a', 255);
            table.Insert(seed);
            var other = new object?[columns + 1];
            other[0] = 2;
            other[1] = "small";
            table.Insert(other);
            List<(RowId Id, object?[] Values)> rows = [.. table.Rows().WithIds()];
            big = rows.Single(r => (int)r.Values[0]! == 1).Id;
            small = rows.Single(r => (int)r.Values[0]! == 2).Id;
            definition = table.Definition;
        }

        var values = new object?[columns + 1];
        values[0] = 1;
        for (int i = 0; i < 7; i++) values[i + 1] = new string('a', 255);
        values[8] = new string('b', (size - 7 * 510 - Overhead(columns)) / 2);
        byte[] record = new RowCodec(definition.Columns, TestDatabases.FormatOf(path), definition.VariableColumnCount,
            columnIdHighWater: definition.ColumnIdHighWater).Encode(values);
        Assert.Equal(size, record.Length);

        byte[] page = TestDatabases.ReadPage(path, big.Page);
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(page.AsSpan(0x0C)));   // alone on its page
        int offset = page.Length - size;
        Array.Clear(page, 0x10, page.Length - 0x10);
        record.CopyTo(page, offset);
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(0x0E), (ushort)offset);
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(0x02), (ushort)(page.Length - 0x10 - size));
        TestDatabases.WritePage(path, big.Page, page);
        return (big, small);
    }

    [Fact]
    public void Ace_reads_the_largest_record_libred_will_write()
    {
        const int columns = 12;
        string full = new('a', 255);
        string tail = new('b', 227);   // 7 * 510 + 227 * 2 + 36 = 4060, exactly the cap
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "recsize-max-");

        using (var database = JetDatabase.Open(path, JetOpenMode.Default))
        {
            database.CreateTable("WideRow", Specs(columns), primaryKey: ["Id"]);
            var values = new object?[columns + 1];
            values[0] = 1;
            for (int i = 0; i < 7; i++) values[i + 1] = full;
            values[8] = tail;
            database.OpenTable("WideRow").Insert(values);
        }

        using var connection = AceTestDatabase.Open(path);
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT C0, C6, C7 FROM WideRow";
        using OleDbDataReader rows = read.ExecuteReader();
        Assert.True(rows.Read());
        Assert.Equal(full, rows.GetString(0));
        Assert.Equal(full, rows.GetString(1));
        Assert.Equal(tail, rows.GetString(2));
        Assert.False(rows.Read());
    }
}