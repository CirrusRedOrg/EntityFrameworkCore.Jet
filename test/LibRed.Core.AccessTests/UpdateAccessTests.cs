using System.Data.OleDb;
using LibRed;
using LibRed.Catalog;
using LibRed.Storage;
using Xunit;

namespace LibRed.Core.Tests;

/// <summary>
/// LibRed rewrites a row in place (row id preserved) and Access reads the updated values back — including a
/// memo that grew onto an LVAL page and a variable-text column that grew the row (page repacked in place).
/// </summary>
[Collection(AceCollection.Name)]
public class UpdateAccessTests
{
    private static OleDbConnection OpenOleDb(string path) => AceTestDatabase.Open(path);

    [Fact]
    public void Access_reads_a_libred_in_place_update_including_memo_growth()
    {
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "upd-ace-");
        string big = new('x', 5000);
        try
        {
            RowId before, after;
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                db.CreateTable("T",
                [
                    new("Id", JetDataType.Int32, 4, IsFixedLength: true, IsAutoNumber: true),
                    new("N", JetDataType.Int32, 4, IsFixedLength: true),
                    new("S", JetDataType.Text, 200 * 2, IsFixedLength: false),
                    new("M", JetDataType.Memo, 0, IsFixedLength: false),
                ], primaryKey: ["Id"]);

                var table = db.OpenTable("T");
                for (int i = 0; i < 3; i++) table.Insert([null, i, $"short{i}", $"m{i}"]);

                var def = table.Definition;
                int idIdx = def.FindColumn("Id")!.Index;
                (before, var values) = table.Rows().WithIds().First(r => Convert.ToInt32(r.Values[idIdx]) == 2);

                var updated = (object?[])values.Clone();
                updated[def.FindColumn("N")!.Index] = 101;
                updated[def.FindColumn("S")!.Index] = "a considerably longer string value that grows the row well past its original size";
                updated[def.FindColumn("M")!.Index] = big;
                table.Update(before, updated);

                // Re-read: the row id (page + slot) is unchanged — an in-place rewrite.
                after = table.Rows().WithIds().First(r => Convert.ToInt32(r.Values[idIdx]) == 2).Id;
            }
            Assert.Equal(before, after);

            // Access opens the file and reads the updated values, memo included.
            using var conn = OpenOleDb(path);
            using var c = conn.CreateCommand();
            c.CommandText = "SELECT N, S, M FROM T WHERE Id = 2";
            using var r = c.ExecuteReader();
            Assert.True(r.Read());
            Assert.Equal(101, Convert.ToInt32(r[0]));
            Assert.StartsWith("a considerably longer", (string)r[1]);
            Assert.Equal(big, (string)r[2]);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void Access_reads_a_libred_relocated_row()
    {
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "reloc-lr-");
        string mid = new('m', 80), big = new('X', 255);
        try
        {
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                db.CreateTable("T",
                [
                    new("Id", JetDataType.Int32, 4, IsFixedLength: true, IsAutoNumber: true),
                    new("A", JetDataType.Text, 255 * 2, IsFixedLength: false),
                    new("B", JetDataType.Text, 255 * 2, IsFixedLength: false),
                    new("C", JetDataType.Text, 255 * 2, IsFixedLength: false),
                ], primaryKey: ["Id"]);
                var table = db.OpenTable("T");
                for (int i = 0; i < 7; i++) table.Insert([null, mid, mid, mid]); // ~fill a page

                int idIdx = table.Definition.FindColumn("Id")!.Index;
                (RowId id, object?[] old) = table.Rows().WithIds().First(x => Convert.ToInt32(x.Values[idIdx]) == 3);
                var updated = (object?[])old.Clone();
                foreach (var col in new[] { "A", "B", "C" }) updated[table.Definition.FindColumn(col)!.Index] = big;
                table.Update(id, updated); // grows past the page → relocates
            }

            using var conn = OpenOleDb(path);
            using (var c = conn.CreateCommand())
            { c.CommandText = "SELECT COUNT(*) FROM T"; Assert.Equal(7, Convert.ToInt32(c.ExecuteScalar())); }
            using (var c = conn.CreateCommand())
            { c.CommandText = "SELECT A FROM T WHERE Id = 3"; Assert.Equal(big, c.ExecuteScalar()); }        // the relocated row
            using (var c = conn.CreateCommand())
            { c.CommandText = "SELECT A FROM T WHERE Id = 4"; Assert.Equal(mid, c.ExecuteScalar()); }        // a neighbour
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void Libred_reads_an_access_relocated_row()
    {
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "reloc-ace-");
        string mid = new('m', 80), big = new('X', 255);
        try
        {
            using (var conn = OpenOleDb(path))
            {
                Exec(conn, "CREATE TABLE T (Id counter PRIMARY KEY, A text(255), B text(255), C text(255))");
                for (int i = 0; i < 7; i++) Exec(conn, $"INSERT INTO T (A,B,C) VALUES ('{mid}','{mid}','{mid}')");
                Exec(conn, $"UPDATE T SET A='{big}', B='{big}', C='{big}' WHERE Id = 3"); // ACE relocates it
            }

            // LibRed follows ACE's forward pointer and reads every row, including the relocated one.
            using var db = JetDatabase.Open(path);
            var table = db.OpenTable("T");
            int idIdx = table.Definition.FindColumn("Id")!.Index, aIdx = table.Definition.FindColumn("A")!.Index;
            var rows = table.Rows().WithIds().ToList();
            Assert.Equal(7, rows.Count);
            Assert.Equal(big, rows.Single(r => Convert.ToInt32(r.Values[idIdx]) == 3).Values[aIdx]);
            Assert.Equal(mid, rows.Single(r => Convert.ToInt32(r.Values[idIdx]) == 4).Values[aIdx]);

            static void Exec(OleDbConnection c, string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void Access_reads_a_memo_after_libred_reclaims_and_reuses_lval_pages()
    {
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "upd-reclaim-");
        string Big(char c) => new(c, 20000); // chained (dedicated pages), so each update frees + reuses pages
        try
        {
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                db.CreateTable("T",
                    [new("Id", JetDataType.Int32, 4, IsFixedLength: true, IsAutoNumber: true), new("M", JetDataType.Memo, 0, IsFixedLength: false)],
                    primaryKey: ["Id"]);
                var table = db.OpenTable("T");
                int mIdx = table.Definition.FindColumn("M")!.Index;
                table.Insert([null, Big('a')]);

                for (int i = 0; i < 6; i++)
                {
                    (RowId id, object?[] values) = table.Rows().WithIds().First();
                    var updated = (object?[])values.Clone();
                    updated[mIdx] = Big((char)('b' + i));
                    table.Update(id, updated, new HashSet<int> { mIdx }); // frees the old chained pages, reuses them
                }
            }

            // The pages were freed and reused across updates; Access must still open the file and read the
            // final memo intact (a dangling reference or double-used page would corrupt it).
            using var conn = OpenOleDb(path);
            using (var c = conn.CreateCommand())
            { c.CommandText = "SELECT COUNT(*) FROM T"; Assert.Equal(1, Convert.ToInt32(c.ExecuteScalar())); }
            using (var c = conn.CreateCommand())
            { c.CommandText = "SELECT M FROM T"; Assert.Equal(Big('g'), c.ExecuteScalar()); } // 'b'+5 = 'g'
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void Access_scans_every_value_after_repeated_mixed_long_value_replacement()
    {
        const int rowCount = 18, columns = 3, replacements = 240;
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "mixed-lval-churn-");
        var expected = new Dictionary<int, string[]>();

        static string Value(int row, int column, int generation)
        {
            int length = (row * 17 + column * 31 + generation * 13) % 4 switch
            {
                0 => 30,       // inline
                1 => 350,      // packed LVAL
                2 => 5_000,    // chained LVAL
                _ => 20_000,   // multi-page chain
            };
            return $"r{row}-c{column}-g{generation}:" + new string((char)('a' + (row + column + generation) % 26), length);
        }

        try
        {
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                db.CreateTable("LvalChurn",
                [
                    new("Id", JetDataType.Int32, 4, IsFixedLength: true),
                    new("M0", JetDataType.Memo, 0, IsFixedLength: false),
                    new("M1", JetDataType.Memo, 0, IsFixedLength: false),
                    new("M2", JetDataType.Memo, 0, IsFixedLength: false),
                ], primaryKey: ["Id"]);
                Table table = db.OpenTable("LvalChurn");
                for (int row = 1; row <= rowCount; row++)
                {
                    string[] values = Enumerable.Range(0, columns).Select(column => Value(row, column, 0)).ToArray();
                    expected.Add(row, values);
                    table.Insert([row, .. values]);
                }

                var random = new Random(20260912);
                for (int generation = 1; generation <= replacements; generation++)
                {
                    int row = random.Next(1, rowCount + 1), column = random.Next(columns);
                    RowId id = table.Rows().WithIds()
                        .Single(item => Convert.ToInt32(item.Values[0]) == row).Id;
                    object?[] values = table.GetRow(id)!;
                    string replacement = Value(row, column, generation);
                    values[column + 1] = replacement;
                    expected[row][column] = replacement;
                    table.Update(id, values, new HashSet<int> { column + 1 });
                }
            }

            using var connection = OpenOleDb(path);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Id, M0, M1, M2 FROM LvalChurn ORDER BY Id";
            using OleDbDataReader reader = command.ExecuteReader();
            for (int row = 1; row <= rowCount; row++)
            {
                Assert.True(reader.Read());
                Assert.Equal(row, reader.GetInt32(0));
                for (int column = 0; column < columns; column++)
                    Assert.Equal(expected[row][column], reader.GetString(column + 1));
            }
            Assert.False(reader.Read());
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void Access_seeks_a_libred_updated_primary_key()
    {
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "upd-key-");
        try
        {
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                db.CreateTable("T",
                    [new("Id", JetDataType.Int32, 4, IsFixedLength: true), new("N", JetDataType.Int32, 4, IsFixedLength: true)],
                    primaryKey: ["Id"]);
                var table = db.OpenTable("T");
                for (int i = 1; i <= 5; i++) table.Insert([i, i * 10]);

                var def = table.Definition;
                int idIdx = def.FindColumn("Id")!.Index;
                var pk = def.Indexes.First(i => i.IsPrimaryKey);
                (RowId id, object?[] old) = table.Rows().WithIds().First(x => Convert.ToInt32(x.Values[idIdx]) == 2);

                var updated = (object?[])old.Clone();
                updated[idIdx] = 20;
                table.Update(id, updated);
            }

            // Access seeks the row by its NEW primary key (using the index we moved) and no longer by the old.
            using var conn = OpenOleDb(path);
            using (var c = conn.CreateCommand())
            { c.CommandText = "SELECT N FROM T WHERE Id = 20"; Assert.Equal(20, Convert.ToInt32(c.ExecuteScalar())); }
            using (var c = conn.CreateCommand())
            { c.CommandText = "SELECT COUNT(*) FROM T WHERE Id = 2"; Assert.Equal(0, Convert.ToInt32(c.ExecuteScalar())); }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // ACE counts a key move in an index's statistics for every UPDATE that writes a column the index holds — the
    // value it already had included, whatever the column's type — and counts it before it checks the new key against
    // the indexes, so a write a unique, primary or DISALLOW NULL index then refuses has counted it too. Each step is
    // one statement (WHERE Id = n) run through ACE on one copy of the file and through Table.Update on the other.
    [Theory]
    [InlineData("LONG", "", true)]
    [InlineData("LONG", "UNIQUE", true)]
    [InlineData("LONG", "PRIMARY", true)]
    [InlineData("LONG", "DISALLOW", true)]
    [InlineData("LONG", "UNIQUE", false)]
    [InlineData("DATETIME", "", true)]
    [InlineData("DATETIME", "UNIQUE", true)]
    [InlineData("DATETIME", "PRIMARY", true)]
    [InlineData("DATETIME", "DISALLOW", true)]
    [InlineData("TEXT(20)", "", true)]
    [InlineData("TEXT(20)", "UNIQUE", true)]
    [InlineData("DOUBLE", "", true)]
    [InlineData("DOUBLE", "PRIMARY", true)]
    [InlineData("CURRENCY", "UNIQUE", true)]
    [InlineData("DATETIME2", "UNIQUE", true)]
    [InlineData("DATETIME2", "PRIMARY", true)]
    public void Self_assigned_and_refused_updates_count_key_moves_as_ACE_does(string type, string kind, bool rowsFirst)
    {
        if (type == "DATETIME2")
            Assert.SkipUnless(AceTestDatabase.SupportsColumnType(TestDatabases.NorthwindAccdb, "DATETIME2"),
                AceTestDatabase.UnsupportedColumnTypeReason("DATETIME2"));
        (Func<int, string> literal, Func<int, object> value) = type switch
        {
            "LONG" => ((Func<int, string>)(i => $"{i * 10}"), (Func<int, object>)(i => i * 10)),
            "DATETIME" => (i => $"#2020-01-{i:00}#", i => new DateTime(2020, 1, i)),
            "DATETIME2" => (i => $"'2020-01-{i:00} 00:00:00'", i => new DateTime(2020, 1, i)),
            "DOUBLE" => (i => $"{i}.5", i => i + 0.5),
            "CURRENCY" => (i => $"{i}.25", i => i + 0.25m),
            _ => (i => $"'t{i}'", i => $"t{i}"),
        };
        string index = kind switch
        {
            "UNIQUE" => "CREATE UNIQUE INDEX IX ON T (K)",
            "PRIMARY" => "CREATE UNIQUE INDEX IX ON T (K) WITH PRIMARY",
            "DISALLOW" => "CREATE INDEX IX ON T (K) WITH DISALLOW NULL",
            _ => "CREATE INDEX IX ON T (K)",
        };

        // Id, then the SQL literal and the value the statement assigns to K (NULL is a null).
        (int Id, string Sql, object? Value)[] steps =
        [
            (1, literal(1), value(1)),          // the value it holds: accepted, counts
            (2, literal(3), value(3)),          // another row's key: refused by a unique index
            (3, "NULL", null),                  // refused by a primary or DISALLOW NULL index, accepted otherwise
            (4, literal(4), value(4)),
            (5, literal(9), value(9)),          // a key nothing holds
            (6, "NULL", null),
        ];

        using var native = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "upd-count-ace-");
        if (type == "DATETIME2")
            using (var db = JetDatabase.Open(native.Path, JetOpenMode.Default)) db.EnsureFormatAtLeast(Formats.JetVersion.Version17_2019);
        using (var connection = OpenOleDb(native.Path))
        {
            Exec(connection, $"CREATE TABLE T (Id LONG, K {type}, Txt TEXT(20))");
            if (!rowsFirst) Exec(connection, index);
            for (int i = 1; i <= 8; i++) Exec(connection, $"INSERT INTO T (Id, K, Txt) VALUES ({i}, {literal(i)}, 'x')");
            if (rowsFirst) Exec(connection, index);
        }
        using var managed = TemporaryDatabase.CopyOf(native.Path, "upd-count-lr-");

        using (var db = JetDatabase.Open(managed.Path, JetOpenMode.Default))
        {
            Table table = db.OpenTable("T");
            int idColumn = table.Definition.RequireColumn("Id").Index, k = table.Definition.RequireColumn("K").Index;
            foreach ((int id, string sql, object? assigned) in steps)
            {
                bool aceRefused = false;
                using (var connection = OpenOleDb(native.Path))
                    try { Exec(connection, $"UPDATE T SET K={sql} WHERE Id={id}"); }
                    catch (OleDbException) { aceRefused = true; }

                (RowId row, object?[] values) = table.Rows().WithIds().Single(r => Convert.ToInt32(r.Values[idColumn]) == id);
                object? held = values[k];
                values[k] = assigned;
                bool refused = false;
                try { table.Update(row, values, Equals(held, assigned) ? new HashSet<int>() : new HashSet<int> { k }, new HashSet<int> { k }); }
                catch (InvalidOperationException) { refused = true; }
                Assert.Equal(aceRefused, refused);
            }
        }
        Assert.Equal(AceTestDatabase.IndexCounts(native.Path, "T"), AceTestDatabase.IndexCounts(managed.Path, "T"));
        Assert.Equal(Rows(native.Path), Rows(managed.Path));

        // Each record as stored, and each index's pages as they are.
        static string[] Rows(string path)
        {
            using var db = JetDatabase.Open(path);
            Table table = db.OpenTable("T");
            var snapshot = table.Rows().WithIds()
                .Select(r => Convert.ToHexString(db.ReadDataPage(r.Id.Page).GetRow(r.Id.Row))).ToList();
            foreach (IndexDef index in table.Definition.RealIndexes)
                foreach (int page in new UsageMap(db.Channel, table.Definition).PagesInMap(index.UsageMap.Row, index.UsageMap.Page).Order())
                    snapshot.Add($"{page}:{Convert.ToHexString(db.Channel.ReadPage(page).Span)}");
            return [.. snapshot];
        }
    }

    // Written with the value it holds, a column an index holds still moves its key in the statistics — and where the
    // index is one of several, only that one; a column no index holds moves none.
    [Fact]
    public void Self_assigning_counts_only_the_indexes_that_hold_the_column_as_ACE_does()
    {
        using var native = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "upd-self-ace-");
        using (var connection = OpenOleDb(native.Path))
        {
            Exec(connection, "CREATE TABLE T (Id LONG, K LONG, K2 LONG, Txt TEXT(20))");
            for (int i = 1; i <= 6; i++) Exec(connection, $"INSERT INTO T (Id, K, K2, Txt) VALUES ({i}, {i * 10}, {i}, 'x')");
            Exec(connection, "CREATE INDEX IA ON T (K)");
            Exec(connection, "CREATE INDEX IB ON T (K2)");
            Exec(connection, "CREATE INDEX IC ON T (K, K2)");
        }
        using var managed = TemporaryDatabase.CopyOf(native.Path, "upd-self-lr-");

        // Columns written by each statement: K, then Txt alone, then K2, then both.
        (string Sql, string[] Columns)[] steps =
        [
            ("K=K", ["K"]), ("Txt=Txt", ["Txt"]), ("K2=K2", ["K2"]), ("K=K, K2=K2", ["K", "K2"]), ("K=K, Txt=Txt", ["K", "Txt"]),
        ];
        using (var db = JetDatabase.Open(managed.Path, JetOpenMode.Default))
        {
            Table table = db.OpenTable("T");
            foreach ((string sql, string[] columns) in steps)
            {
                using (var connection = OpenOleDb(native.Path)) Exec(connection, $"UPDATE T SET {sql} WHERE Id=1");
                (RowId row, object?[] values) = table.Rows().WithIds().First();
                table.Update(row, values, new HashSet<int>(), columns.Select(c => table.Definition.RequireColumn(c).Index).ToHashSet());
            }
        }
        Assert.Equal(AceTestDatabase.IndexCounts(native.Path, "T"), AceTestDatabase.IndexCounts(managed.Path, "T"));
    }

    private static void Exec(OleDbConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}