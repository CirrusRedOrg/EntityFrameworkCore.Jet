using System.Reflection;
using LibRed.Catalog;
using LibRed.Storage;
using Xunit;

namespace LibRed.Core.Tests;

// Conformance: a calculated column's cached result must decode to the value ACE reads back.
//
// ACE stores the result in the variable-length section wrapped in an envelope (page-02b §3.4a), and the
// descriptor's type is a PROMOTED storage type — the payload's own length is what says how to decode it.
// Neither fact is guessable from the descriptor, so the only way to hold them is to have ACE author a
// column of every type and compare.
//
// LibRed cannot create a calculated column (Access SQL has no syntax for one), so DAO's object model is
// the author here — the same path Access's UI uses. Each column gets its own table because ACE validates
// the expression when the TableDefinition is appended, and one rejected expression would take the rest with it.
[Collection(AceCollection.Name)]
public class CalculatedColumnAccessTests(ITestOutputHelper output)
{
    private const int UseJet = 2;
    private const int DbBoolean = 1, DbByte = 2, DbInteger = 3, DbLong = 4, DbCurrency = 5,
                      DbSingle = 6, DbDouble = 7, DbDate = 8, DbText = 10, DbMemo = 12, DbBigInt = 16, DbDecimal = 20;

    /// <summary>(column, DAO type, text size, expression) — one per type DAO will accept.</summary>
    private static readonly (string Name, int Type, int Size, string Expression)[] Calculated =
    [
        ("CText",  DbText,     40, "[A] & \"-x\""),
        ("CMemo",  DbMemo,      0, "[A] & \"-memo\""),
        ("CLong",  DbLong,      0, "[Qty]*2"),
        ("CInt",   DbInteger,   0, "[Qty]+1"),
        ("CByte",  DbByte,      0, "[Qty]+2"),
        ("CDbl",   DbDouble,    0, "[Qty]/4"),
        ("CSng",   DbSingle,    0, "[Qty]/8"),
        ("CCur",   DbCurrency,  0, "[Price]*2"),
        ("CDate",  DbDate,      0, "[D1]+1"),
        ("CBool",  DbBoolean,   0, "[Qty]>1"),
    ];

    // Row 3 is the one that matters twice over: Qty=0 makes [Qty]>1 store False (whose null-bitmap bit is
    // set anyway), and the NULLs make [D1]+1 evaluate to Null (stored as a zero-length payload).
    private static readonly string[] Seed =
    [
        "INSERT INTO {0} (Id, Qty, Price, A, D1) VALUES (1, 7, 12.5, 'hello', #2003-09-29#)",
        "INSERT INTO {0} (Id, Qty, Price, A, D1) VALUES (2, 3, 0.25, 'zz', #1999-01-02#)",
        "INSERT INTO {0} (Id, Qty, Price, A, D1) VALUES (3, 0, 0, NULL, NULL)",
    ];

    [Fact]
    public void Decodes_the_same_calculated_values_as_ace()
    {
        object? engine = CreateDbEngine();
        Assert.SkipWhen(engine is null, "DAO is unavailable in this process; it authors the fixture.");

        string path = TemporaryDatabase.CreatePath("calculated-");
        try
        {
            string[] created = CreateFixture(engine!, path);
            Assert.NotEmpty(created);
            output.WriteLine($"DAO created: {string.Join(", ", created)}");

            Dictionary<string, List<object?>> ace = SeedAndReadWithAce(path, created);

            // Opening the catalog at all is half the regression: ACE gives a calculated Memo a long-value
            // map entry while declaring it Text, and the catalog reads EVERY table definition — so a guard
            // that rejected the entry made every table in the database unreadable, not just that one.
            using var db = JetDatabase.Open(path, JetOpenMode.Read);
            Assert.NotEmpty(db.Catalog.Tables);

            var mismatches = new List<string>();
            foreach (string name in created)
            {
                Table table = db.OpenTable("T_" + name);
                int index = table.Definition.FindColumn(name)!.Index;
                List<object?> libred = [.. table.Rows().Select(r => r[index])];
                List<object?> expected = ace[name];

                output.WriteLine($"  {name,-6} ACE [{Format(expected)}]  LibRed [{Format(libred)}]");
                if (libred.Count != expected.Count)
                {
                    mismatches.Add($"{name}: {expected.Count} rows from ACE, {libred.Count} from LibRed");
                    continue;
                }
                for (int i = 0; i < expected.Count; i++)
                    if (!Matches(expected[i], libred[i]))
                        mismatches.Add($"{name} row {i + 1}: ACE {Describe(expected[i])}, LibRed {Describe(libred[i])}");
            }

            Assert.Empty(mismatches);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // Every case above has the declared type and the expression's type agreeing, which is the only shape DAO
    // produces by default -- and while they agree, the payload's width is enough to recover its type. CDbl is
    // the one conversion ACE allows in a calculated column, and it accepts it against ANY declared type, so it
    // is the way to build a column where the descriptor (the promoted type of the expression) and the real
    // result type disagree. That is where a width-derived guess reads the wrong type or throws, and only the
    // ResultType property gets it right.
    [Theory]
    [InlineData(DbLong, "Int32")]        // descriptor Double, ResultType Int32,    4-byte payload
    [InlineData(DbCurrency, "Currency")] // descriptor Double, ResultType Currency, 8-byte payload
    [InlineData(DbSingle, "Single")]     // descriptor Double, ResultType Single,   4-byte payload
    [InlineData(DbInteger, "Int16")]     // descriptor Double, ResultType Int16,    2-byte payload
    public void Decodes_a_calculated_column_whose_declared_and_expression_types_differ(int declaredType, string expected)
    {
        object? engine = CreateDbEngine();
        Assert.SkipWhen(engine is null, "DAO is unavailable in this process; it authors the fixture.");

        string path = TemporaryDatabase.CreatePath("calculated-mismatch-");
        try
        {
            CreateTable(engine!, path, "C", declaredType, 0, "CDbl([Qty])");
            using (var connection = AceTestDatabase.Open(path))
            {
                using var insert = connection.CreateCommand();
                insert.CommandText = "INSERT INTO T_C (Id, Qty, Price, A, D1) VALUES (1, 7, 1, 'a', #2003-09-29#)";
                insert.ExecuteNonQuery();
            }

            using var db = JetDatabase.Open(path, JetOpenMode.Read);
            Table table = db.OpenTable("T_C");
            ColumnDef column = table.Definition.FindColumn("C")!;

            output.WriteLine($"descriptor={column.Type} ResultType={column.CalculatedResultType} " +
                             $"expression=\"{column.CalculatedExpression}\"");

            // The descriptor really does disagree -- otherwise this theory proves nothing.
            Assert.Equal(JetDataType.Double, column.Type);
            Assert.Equal(expected, column.CalculatedResultType?.ToString());
            Assert.Equal("CDbl([Qty])", column.CalculatedExpression);

            object? value = table.Rows().Single()[column.Index];
            Assert.NotNull(value);
            Assert.Equal(7m, Convert.ToDecimal(value));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // The write side. A row LibRed inserts must be byte-identical to the one ACE writes for the same inputs:
    // the stored value is a cache neither engine re-derives on read, so anything less than byte parity is a
    // divergence nothing would report.
    [Theory]
    [InlineData("CLong")]
    [InlineData("CInt")]
    [InlineData("CByte")]
    [InlineData("CDbl")]
    [InlineData("CSng")]
    [InlineData("CCur")]
    [InlineData("CBool")]
    [InlineData("CText")]
    // A calculated Memo comparable byte for byte too, as long as its result still inlines: the slot then
    // carries the payload rather than a page number, and nothing in it varies between the two writers.
    [InlineData("CMemo")]
    public void Writes_the_same_envelope_ace_writes(string name)
    {
        object? engine = CreateDbEngine();
        Assert.SkipWhen(engine is null, "DAO is unavailable in this process; it authors the fixture.");

        string path = TemporaryDatabase.CreatePath("calculated-write-");
        try
        {
            (int type, int size, string expression) = Calculated.Single(c => c.Name == name) is var spec
                ? (spec.Type, spec.Size, spec.Expression) : default;
            CreateTable(engine!, path, name, type, size, expression);
            string table = "T_" + name;

            // Row 1 written by ACE, row 2 by LibRed, from identical inputs.
            using (var connection = AceTestDatabase.Open(path))
            {
                using var insert = connection.CreateCommand();
                insert.CommandText =
                    $"INSERT INTO {table} (Id, Qty, Price, A, D1) VALUES (1, 7, 12.5, 'hello', #2003-09-29#)";
                insert.ExecuteNonQuery();
            }

            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                Table t = db.OpenTable(table);
                var values = new object?[t.Definition.Columns.Count];
                values[t.Definition.FindColumn("Id")!.Index] = 2;
                values[t.Definition.FindColumn("Qty")!.Index] = 7;
                values[t.Definition.FindColumn("Price")!.Index] = 12.5m;
                values[t.Definition.FindColumn("A")!.Index] = "hello";
                values[t.Definition.FindColumn("D1")!.Index] = new DateTime(2003, 9, 29);
                t.Insert(values);
            }

            (byte[] fromAce, byte[] fromLibRed) = StoredEnvelopes(path, table, name);
            output.WriteLine($"ACE    {Convert.ToHexString(fromAce)}");
            output.WriteLine($"LibRed {Convert.ToHexString(fromLibRed)}");
            Assert.Equal(fromAce, fromLibRed);

            // And ACE must read its own value back out of the row LibRed wrote.
            using var check = AceTestDatabase.Open(path);
            using var select = check.CreateCommand();
            select.CommandText = $"SELECT [{name}] FROM [{table}] ORDER BY Id";
            using var reader = select.ExecuteReader();
            var read = new List<object?>();
            while (reader.Read()) read.Add(reader.IsDBNull(0) ? null : reader.GetValue(0));
            Assert.Equal(2, read.Count);
            Assert.Equal(Describe(read[0]), Describe(read[1]));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A Decimal result is cached as OLE Automation's 16-byte DECIMAL, VT_DECIMAL-tagged, in the value's own scale --
    // not the 17 bytes a Decimal column stores (page-02e). ACE's OLE DB provider cannot hand the column back at all (its
    // declared precision is 0), so ACE's reading of LibRed's row is taken through CStr.
    [Theory]
    [InlineData("[Qty]*1.5", -7, "-10.5")]   // a Decimal literal: scale 1, negative
    [InlineData("[Qty]/7", 3, "0.428571428571429")] // a Double, converted the OLE Automation way: scale 15
    public void Reads_and_writes_a_calculated_decimal_as_ace_does(string expression, int qty, string expected)
    {
        object? engine = CreateDbEngine();
        Assert.SkipWhen(engine is null, "DAO is unavailable in this process; it authors the fixture.");
        // Only the Microsoft 365 runtime has DATETIME2, which tells it from ACE 2010 and the 2016 redistributable.
        Assert.SkipUnless(AceTestDatabase.SupportsColumnType(TestDatabases.NorthwindAccdb, "DATETIME2"),
            "This ACE's DAO refuses a Decimal field (\"Invalid field data type\"); the Microsoft 365 runtime's makes the fixture.");

        string path = TemporaryDatabase.CreatePath("calculated-decimal-");
        try
        {
            CreateTable(engine!, path, "CDec", DbDecimal, 0, expression);
            using (var connection = AceTestDatabase.Open(path))
            {
                using var insert = connection.CreateCommand();
                insert.CommandText = $"INSERT INTO T_CDec (Id, Qty) VALUES (1, {qty})";
                insert.ExecuteNonQuery();
            }

            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                Table t = db.OpenTable("T_CDec");
                Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
                    (decimal)t.Rows().Single()[t.Definition.FindColumn("CDec")!.Index]!);

                var values = new object?[t.Definition.Columns.Count];
                values[t.Definition.FindColumn("Id")!.Index] = 2;
                values[t.Definition.FindColumn("Qty")!.Index] = qty;
                t.Insert(values);
            }

            (byte[] fromAce, byte[] fromLibRed) = StoredEnvelopes(path, "T_CDec", "CDec");
            output.WriteLine($"ACE    {Convert.ToHexString(fromAce)}");
            output.WriteLine($"LibRed {Convert.ToHexString(fromLibRed)}");
            Assert.Equal(fromAce, fromLibRed);

            Assert.Equal(expected, AceScalar(path, "SELECT CStr([CDec]) FROM T_CDec WHERE Id = 2"));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A calculated Memo result outgrows the row exactly as a plain memo does, and then has to reach an LVAL
    // page. Unlike the value types above, the two slots CANNOT be compared byte for byte -- each descriptor
    // names the page its own value landed on -- so what is asserted is the thing that actually matters: both
    // sides really spilled rather than inlined, and ACE reads its own answer back out of the row LibRed
    // wrote. A wrongly formed payload (or one compressed when ACE would not have) fails that last step.
    [Fact]
    public void Spills_an_oversized_calculated_memo_to_a_long_value_page()
    {
        object? engine = CreateDbEngine();
        Assert.SkipWhen(engine is null, "DAO is unavailable in this process; it authors the fixture.");

        const string name = "CMemoLong";
        const string expected = "hello" + " long enough to outgrow the row";
        string path = TemporaryDatabase.CreatePath("calculated-spill-");
        try
        {
            CreateTable(engine!, path, name, DbMemo, 0, "[A] & \" long enough to outgrow the row\"");
            string table = "T_" + name;

            using (var connection = AceTestDatabase.Open(path))
            {
                using var insert = connection.CreateCommand();
                insert.CommandText =
                    $"INSERT INTO {table} (Id, Qty, Price, A, D1) VALUES (1, 7, 12.5, 'hello', #2003-09-29#)";
                insert.ExecuteNonQuery();
            }

            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                Table t = db.OpenTable(table);
                var values = new object?[t.Definition.Columns.Count];
                values[t.Definition.FindColumn("Id")!.Index] = 2;
                values[t.Definition.FindColumn("Qty")!.Index] = 7;
                values[t.Definition.FindColumn("Price")!.Index] = 12.5m;
                values[t.Definition.FindColumn("A")!.Index] = "hello";
                values[t.Definition.FindColumn("D1")!.Index] = new DateTime(2003, 9, 29);
                t.Insert(values);
            }

            (byte[] fromAce, byte[] fromLibRed) = StoredEnvelopes(path, table, name);
            output.WriteLine($"ACE    {Convert.ToHexString(fromAce)}");
            output.WriteLine($"LibRed {Convert.ToHexString(fromLibRed)}");

            // A bare 12-byte descriptor with a non-inline flag is the proof it spilled; an inline slot would
            // carry its payload with it and the test would be passing on a value that never left the row.
            LibRed.Formats.JetFormatBase format;
            using (var db = JetDatabase.Open(path, JetOpenMode.Read)) format = db.Format;
            Assert.Equal(format.LongValueDescriptorSize, fromAce.Length);
            Assert.Equal(format.LongValueDescriptorSize, fromLibRed.Length);
            Assert.NotEqual(
                LibRed.Storage.LongValueStore.StorageKind.Inline,
                LibRed.Storage.LongValueStore.Read(fromLibRed, format).Storage);

            using var check = AceTestDatabase.Open(path);
            using var select = check.CreateCommand();
            select.CommandText = $"SELECT [{name}] FROM [{table}] ORDER BY Id";
            using var reader = select.ExecuteReader();
            var read = new List<object?>();
            while (reader.Read()) read.Add(reader.IsDBNull(0) ? null : reader.GetValue(0));
            Assert.Equal(2, read.Count);
            Assert.Equal(expected, read[0]);
            Assert.Equal(read[0], read[1]);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // Which text payloads ACE compresses inside a calculated envelope. A calculated TEXT is compressed; a
    // calculated MEMO never is. StoredType folds Memo onto Text, which hid the difference and had LibRed
    // compressing both -- and that is not cosmetic, because compressing shrinks the envelope back under the
    // 64-byte inline limit and so decides whether the value ever reaches a long-value page.
    [Theory]
    [InlineData("PText", DbText, 40, "[A] & \"-x\"", true)]
    [InlineData("PMemoShort", DbMemo, 0, "[A] & \"-memo\"", false)]
    public void Records_when_ace_compresses_a_calculated_text_payload(
        string name, int type, int size, string expression, bool compressed)
    {
        object? engine = CreateDbEngine();
        Assert.SkipWhen(engine is null, "DAO is unavailable in this process; it authors the fixture.");

        string path = TemporaryDatabase.CreatePath("calc-compress-");
        try
        {
            CreateTable(engine!, path, name, type, size, expression);
            string table = "T_" + name;
            using (var connection = AceTestDatabase.Open(path))
            {
                foreach (int id in (int[])[1, 2])
                {
                    using var insert = connection.CreateCommand();
                    insert.CommandText =
                        $"INSERT INTO {table} (Id, Qty, Price, A, D1) "
                        + $"VALUES ({id}, 7, 12.5, 'hello', #2003-09-29#)";
                    insert.ExecuteNonQuery();
                }
            }

            // Both shapes here store the payload in the row, so the compressed-text marker FFFE is visible in
            // the slot itself. It cannot occur by accident: UTF-16LE of ASCII always has 00 in the high byte.
            (byte[] first, _) = StoredEnvelopes(path, table, name);
            string hex = Convert.ToHexString(first);
            output.WriteLine($"{name,-11} {hex}");
            Assert.Equal(compressed, hex.Contains("FFFE", StringComparison.Ordinal));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A calculated column's expression lives in the table's property blob, NOT in its 25-byte descriptor, so
    // a DDL operation that rebuilds the TDEF can carry the 0xC0 flag across and still lose the expression --
    // leaving a column ACE cannot evaluate. ADD COLUMN and DROP COLUMN both rebuild, so both are asked.
    [Theory]
    [InlineData("add")]
    [InlineData("drop")]
    public void Rebuilding_a_tdef_preserves_a_calculated_column(string operation)
    {
        object? engine = CreateDbEngine();
        Assert.SkipWhen(engine is null, "DAO is unavailable in this process; it authors the fixture.");

        const string name = "CLong";
        string path = TemporaryDatabase.CreatePath("calc-rebuild-");
        try
        {
            CreateTable(engine!, path, name, DbLong, 0, "[Qty]*2");
            string table = "T_" + name;
            using (var connection = AceTestDatabase.Open(path))
            {
                using var insert = connection.CreateCommand();
                insert.CommandText =
                    $"INSERT INTO {table} (Id, Qty, Price, A, D1) VALUES (1, 7, 12.5, 'hello', #2003-09-29#)";
                insert.ExecuteNonQuery();
            }

            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                if (operation == "add")
                    db.AddColumn(table, new ColumnSpec("Extra", JetDataType.Int32, 4, IsFixedLength: true));
                else
                    db.DropColumn(table, "Price");
            }

            using (var db = JetDatabase.Open(path, JetOpenMode.Read))
            {
                ColumnDef column = db.OpenTable(table).Definition.FindColumn(name)!;
                output.WriteLine($"after {operation}: calculated={column.IsCalculated} "
                                 + $"expression={column.CalculatedExpression ?? "(lost)"} "
                                 + $"resultType={column.CalculatedResultType?.ToString() ?? "(lost)"}");
                Assert.True(column.IsCalculated);
                Assert.Equal("[Qty]*2", column.CalculatedExpression);
                Assert.Equal(JetDataType.Int32, column.CalculatedResultType);
            }

            // The engine that has to live with the result gets the last word.
            using var check = AceTestDatabase.Open(path);
            using var select = check.CreateCommand();
            select.CommandText = $"SELECT [{name}] FROM [{table}]";
            Assert.Equal(14, Convert.ToInt32(select.ExecuteScalar()));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A calculated column is derived, so writing one directly is refused rather than obeyed or silently
    // dropped. Measured: ACE rejects an INSERT that names one and an UPDATE that sets one alike, with
    // "Cannot update 'x'; field not updateable." LibRed used to accept both and quietly compute the value
    // instead -- which is the worse of the two failures, because the caller's value simply vanishes.
    [Fact]
    public void Refuses_an_explicit_value_for_a_calculated_column()
    {
        object? engine = CreateDbEngine();
        Assert.SkipWhen(engine is null, "DAO is unavailable in this process; it authors the fixture.");

        const string name = "CLong";
        string path = TemporaryDatabase.CreatePath("calc-explicit-");
        try
        {
            CreateTable(engine!, path, name, DbLong, 0, "[Qty]*2");
            string table = "T_" + name;

            using (var connection = AceTestDatabase.Open(path))
            {
                using (var seed = connection.CreateCommand())
                {
                    seed.CommandText =
                        $"INSERT INTO {table} (Id, Qty, Price, A, D1) VALUES (1, 7, 12.5, 'hello', #2003-09-29#)";
                    seed.ExecuteNonQuery();
                }

                string aceInsert = Attempt(connection,
                    $"INSERT INTO {table} (Id, Qty, [{name}]) VALUES (2, 3, 99)");
                string aceUpdate = Attempt(connection,
                    $"UPDATE {table} SET [{name}] = 99 WHERE Id = 1");
                output.WriteLine($"  ACE INSERT: {aceInsert}");
                output.WriteLine($"  ACE UPDATE: {aceUpdate}");
                Assert.Contains("not updateable", aceInsert, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("not updateable", aceUpdate, StringComparison.OrdinalIgnoreCase);
            }

            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                Table t = db.OpenTable(table);
                ColumnDef calculated = t.Definition.FindColumn(name)!;

                var values = new object?[t.Definition.Columns.Count];
                values[t.Definition.FindColumn("Id")!.Index] = 2;
                values[t.Definition.FindColumn("Qty")!.Index] = 5;
                values[calculated.Index] = 99;                  // explicit, and wrong: [Qty]*2 would be 10
                var onInsert = Assert.Throws<InvalidOperationException>(() => t.Insert(values));
                Assert.Contains("not updateable", onInsert.Message, StringComparison.OrdinalIgnoreCase);

                // On UPDATE the slot always holds the cached value -- callers hand back the row they read --
                // so it is naming the column as changed that is refused, not the value being there.
                var (id, row) = t.Rows().WithIds().Single();
                row[calculated.Index] = 99;
                var onUpdate = Assert.Throws<InvalidOperationException>(
                    () => t.Update(id, row, new HashSet<int> { calculated.Index }));
                Assert.Contains("not updateable", onUpdate.Message, StringComparison.OrdinalIgnoreCase);
            }

            // Nothing got through either engine: the seeded row still holds ACE's own answer, alone.
            using var check = AceTestDatabase.Open(path);
            using var select = check.CreateCommand();
            select.CommandText = $"SELECT Id, [{name}] FROM [{table}] ORDER BY Id";
            using var reader = select.ExecuteReader();
            var rows = new List<(int Id, int Value)>();
            while (reader.Read()) rows.Add((reader.GetInt32(0), Convert.ToInt32(reader.GetValue(1))));
            Assert.Equal([(1, 14)], rows);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    private static string Attempt(System.Data.Common.DbConnection connection, string sql)
    {
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
            return "ACCEPTED";
        }
        catch (Exception ex) { return $"refused -- {ex.Message.Trim()}"; }
    }

    // The other direction: a calculated column LibRed AUTHORS, which ACE has to accept, evaluate, and
    // recompute. Access SQL has no syntax for one, so DAO's object model was previously the only way to get
    // one into a file at all -- meaning nothing here can be cross-checked short of asking ACE to read it.
    [Theory]
    [InlineData(JetDataType.Int32, "[Qty]*2", 14, 6)]
    [InlineData(JetDataType.Int16, "[Qty]+1", 8, 4)]
    [InlineData(JetDataType.Double, "[Qty]/4", 1.75, 0.75)]
    // Each expression must give a DIFFERENT answer at Qty=7 and Qty=3, so the re-read below proves ACE
    // recomputed rather than handing back the cache LibRed wrote.
    [InlineData(JetDataType.Boolean, "[Qty]>5", true, false)]
    [InlineData(JetDataType.Text, "\"n=\" & [Qty]", "n=7", "n=3")]
    // A Memo result reaches its value through a long-value descriptor, so this one also exercises the map
    // being created for a column whose DECLARED type is Text.
    [InlineData(JetDataType.Memo, "\"n=\" & [Qty] & \" and a tail long enough to outgrow the row\"",
        "n=7 and a tail long enough to outgrow the row", "n=3 and a tail long enough to outgrow the row")]
    public void Creates_a_calculated_column_ace_accepts(
        JetDataType resultType, string expression, object atSeven, object atThree)
    {
        string path = TemporaryDatabase.CreatePath("calc-create-");
        try
        {
            JetDatabase.Create(path);
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                db.CreateTable("T", [
                    new ColumnSpec("Id", JetDataType.Int32, 4, IsFixedLength: true),
                    new ColumnSpec("Qty", JetDataType.Int32, 4, IsFixedLength: true),
                    ColumnSpec.Calculated("C", resultType, expression),
                ]);

                Table t = db.OpenTable("T");
                var values = new object?[t.Definition.Columns.Count];
                values[t.Definition.FindColumn("Id")!.Index] = 1;
                values[t.Definition.FindColumn("Qty")!.Index] = 7;
                t.Insert(values);
            }

            // A calculated column forces the Access 2010 floor its own FCMinReadVer declares, so the file
            // must have been raised from the 2007 version byte it was created with.
            using (var db = JetDatabase.Open(path, JetOpenMode.Read))
            {
                Assert.True(db.Format.Version >= LibRed.Formats.JetVersion.Version14_2010,
                    $"version {db.Format.Version}");
                ColumnDef c = db.OpenTable("T").Definition.FindColumn("C")!;
                Assert.True(c.IsCalculated);
                Assert.Equal(expression, c.CalculatedExpression);
                Assert.Equal(resultType, c.CalculatedResultType);
            }

            // Compared as text: ACE hands an Int16 result back as Int16 and a Boolean as Boolean, so the
            // CLR type of the InlineData literal is not the thing under test -- the value is.
            using var connection = AceTestDatabase.Open(path);
            using (var select = connection.CreateCommand())
            {
                select.CommandText = "SELECT C FROM T";
                object? read = select.ExecuteScalar();
                output.WriteLine($"{resultType,-8} {expression,-10} Qty=7 -> {read}");
                Assert.Equal(atSeven.ToString(), read?.ToString());
            }

            // And ACE must RECOMPUTE it, not merely read back the cache LibRed wrote.
            using (var update = connection.CreateCommand())
            {
                update.CommandText = "UPDATE T SET Qty = 3";
                update.ExecuteNonQuery();
            }
            using (var select = connection.CreateCommand())
            {
                select.CommandText = "SELECT C FROM T";
                object? read = select.ExecuteScalar();
                output.WriteLine($"{resultType,-8} {expression,-10} Qty=3 -> {read}");
                Assert.Equal(atThree.ToString(), read?.ToString());
            }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // The raise a calculated column forces lands ON the 2010 format, whose created files carry minor byte 0x01
    // -- yet ACE's raise writes 0x00 there. One 2007 base, copied, so ACE's raise and LibRed's start from
    // identical bytes and page 0 can be compared whole -- everything but the commit-byte table from 0xE00,
    // which moves for any write.
    // A BIGINT result needs the 2016 format as well as the calculated column's 2010 one: the raise is to the higher.
    [Theory]
    [InlineData(DbLong, JetDataType.Int32)]
    [InlineData(DbBigInt, JetDataType.Int64)]
    public void A_calculated_column_raises_page_zero_as_ACE_does(int daoType, JetDataType resultType)
    {
        object? engine = CreateDbEngine();
        Assert.SkipWhen(engine is null, "DAO is unavailable in this process; it authors the fixture.");
        if (resultType == JetDataType.Int64)
            Assert.SkipUnless(
                AceTestDatabase.SupportsColumnType(TestDatabases.NorthwindAccdb, "BIGINT"),
                AceTestDatabase.UnsupportedColumnTypeReason("BIGINT"));

        string basePath = TemporaryDatabase.CreatePath("calc-raise-base-");
        string acePath = TemporaryDatabase.CreatePath("calc-raise-ace-");
        string libPath = TemporaryDatabase.CreatePath("calc-raise-lib-");
        try
        {
            JetDatabase.Create(basePath);
            File.Copy(basePath, acePath, overwrite: true);
            File.Copy(basePath, libPath, overwrite: true);

            object workspace = Invoke(engine!, "CreateWorkspace", "", "admin", "", UseJet)!;
            object database = Invoke(workspace, "OpenDatabase", acePath)!;
            AppendCalculatedTable(database, "CLong", daoType, 0, "[Qty]*2");
            Invoke(database, "Close");

            using (var db = JetDatabase.Open(libPath, JetOpenMode.Default))
                db.CreateTable("T_CLong", [
                    new ColumnSpec("Id", JetDataType.Int32, 4, IsFixedLength: true),
                    new ColumnSpec("Qty", JetDataType.Int32, 4, IsFixedLength: true),
                    ColumnSpec.Calculated("CLong", resultType, "[Qty]*2"),
                ]);

            byte[] ace = PageZero(acePath), lib = PageZero(libPath);
            Formats.JetFormatBase format = TestDatabases.FormatOf(acePath);
            int version = Formats.JetFormatBase.VersionOffset, minor = format.MinorVersionOffset;
            output.WriteLine($"ACE: version 0x{ace[version]:X2} minor 0x{ace[minor]:X2}");
            output.WriteLine($"lib: version 0x{lib[version]:X2} minor 0x{lib[minor]:X2}");
            var differences = Enumerable.Range(0, format.CommitByteTableOffset)
                .Where(i => ace[i] != lib[i])
                .Select(i => $"0x{i:X3} ace={ace[i]:X2} lib={lib[i]:X2}")
                .ToList();
            Assert.True(differences.Count == 0, string.Join("; ", differences));
        }
        finally
        {
            TemporaryDatabase.Delete(basePath);
            TemporaryDatabase.Delete(acePath);
            TemporaryDatabase.Delete(libPath);
        }
    }

    private static byte[] PageZero(string path)
    {
        using var channel = LibRed.IO.PageChannel.Open(path, JetOpenMode.Read);
        return channel.ReadPage(0).Span.ToArray();
    }

    // Validation is mandatory, not a courtesy: an expression ACE rejects produces a column it refuses to read
    // at all, so LibRed must never author one. These are the four refusal shapes ACE has.
    [Theory]
    [InlineData("CInt([Qty])", "cannot be used")]          // policy whitelist -- only CDbl converts
    [InlineData("StrConv([A], 1)", "cannot be used")]      // refused by policy in full form too (page-02e)
    [InlineData("TypeName([Qty])", "cannot be used")]
    [InlineData("[Qty]*٣", "Unexpected character")]  // an Arabic-Indic three: ACE's syntax error (see below)
    [InlineData("Abſ([Qty])", "cannot be used")]     // Abs with a long s: no function ACE knows
    [InlineData("Abs$([Qty])", "cannot be used")]          // a '$' form VBA has no such function for
    [InlineData("Now()+0", "cannot be used")]              // volatile
    [InlineData("[C]*2", "refers to itself")]
    [InlineData("[Missing]*2", "refers to another table")]
    public void Refuses_to_author_an_expression_ace_would_reject(string expression, string expected)
    {
        string path = TemporaryDatabase.CreatePath("calc-invalid-");
        try
        {
            JetDatabase.Create(path);
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var ex = Assert.Throws<LibRed.Storage.Calculated.CalculatedExpressionException>(
                () => db.CreateTable("T", [
                new ColumnSpec("Qty", JetDataType.Int32, 4, IsFixedLength: true),
                new ColumnSpec("A", JetDataType.Text, 40, IsFixedLength: false),
                ColumnSpec.Calculated("C", JetDataType.Int32, expression),
                ]));
            output.WriteLine($"{expression,-16} -> {ex.Message}");
            Assert.Contains(expected, ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // Calculated columns that read other calculated columns, in one file each engine writes a copy of: Y reads X, W reads Y,
    // and V, which comes first, reads X. The updates write a column only Y reads, then one X reads, then neither.
    [Theory]
    [InlineData(JetDataType.Int32, "[N]/3", "[X]*3+[B]")]
    [InlineData(JetDataType.Byte, "[N]+0.6", "[X]*2+[B]")]
    [InlineData(JetDataType.Currency, "[N]/3", "[X]/7+[B]")]
    [InlineData(JetDataType.Single, "[N]/3", "[X]/3+[B]")]
    [InlineData(JetDataType.FixedPoint, "[N]/3", "[X]*3+[B]")]
    [InlineData(JetDataType.Double, "[N]/3", "[X]*3+[B]")]
    [InlineData(JetDataType.DateTime, "#1/2/2020#+[N]", "[X]+[B]")]
    [InlineData(JetDataType.Boolean, "[N]>4", "[X] & \"x\" & [B]")]
    [InlineData(JetDataType.Boolean, "[N]>4", "[X]+[B]")]
    [InlineData(JetDataType.Text, "String(300,[A] & \"z\")", "Len([X]) & \"/\" & [B]")]
    [InlineData(JetDataType.Memo, "String(300,[A] & \"z\")", "Len([X]) & \"/\" & [B]")]
    [InlineData(JetDataType.Text, "Left([A],2)", "IsNull([X]) & [B]")]      // an empty text is a Null to the reader
    [InlineData(JetDataType.Memo, "Left([A],2)", "IsNull([X]) & [B]")]
    [InlineData(JetDataType.Int32, "[N]+Len([A])", "IsNull([X]) & [B]")]
    public void Reads_another_calculated_column_as_ace_does(JetDataType type, string x, string y)
    {
        string path = TemporaryDatabase.CreatePath("calc-chain-"), copy = "";
        try
        {
            JetDatabase.Create(path);
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
                db.CreateTable("T", [
                    new ColumnSpec("Id", JetDataType.Int32, 4, IsFixedLength: true),
                    new ColumnSpec("N", JetDataType.Int32, 4, IsFixedLength: true),
                    new ColumnSpec("B", JetDataType.Int32, 4, IsFixedLength: true),
                    new ColumnSpec("A", JetDataType.Text, 40, IsFixedLength: false),
                    ColumnSpec.Calculated("V", JetDataType.Text, "IsNull([X]) & \"v\""),
                    ColumnSpec.Calculated("X", type, x),
                    ColumnSpec.Calculated("Y", JetDataType.Text, y),
                    ColumnSpec.Calculated("W", JetDataType.Text, "[Y] & \"w\""),
                ]);
            copy = TemporaryDatabase.CopyPath(path, "calc-chain-libred-");

            (int Id, int N, string? A)[] rows = [(1, 7, "q"), (2, 1, null), (3, 4, "")];
            using (var connection = AceTestDatabase.Open(path))
                foreach ((int id, int n, string? a) in rows)
                    Execute(connection, $"INSERT INTO T (Id, N, B, A) VALUES ({id}, {n}, 1, {(a is null ? "NULL" : $"'{a}'")})");
            using (var db = JetDatabase.Open(copy, JetOpenMode.Default))
                foreach ((int id, int n, string? a) in rows)
                    db.OpenTable("T").Insert([id, n, 1, a, null, null, null, null]);
            Assert.Equal(Slots(path), Slots(copy));

            foreach ((string column, int value) in new[] { ("B", 2), ("N", 5), ("Id", 9) })
            {
                using (var connection = AceTestDatabase.Open(path)) Execute(connection, $"UPDATE T SET {column} = {value}");
                using (var db = JetDatabase.Open(copy, JetOpenMode.Default))
                {
                    Table t = db.OpenTable("T");
                    int index = t.Definition.FindColumn(column)!.Index;
                    foreach ((RowId id, object?[] values) in t.Rows().WithIds().ToList())
                    {
                        values[index] = value;
                        t.Update(id, values, new HashSet<int> { index });
                    }
                }
                Assert.Equal(Slots(path), Slots(copy));
            }
        }
        finally
        {
            TemporaryDatabase.Delete(path);
            if (copy != "") TemporaryDatabase.Delete(copy);
        }

        // Each row's calculated values; a Memo's by value, since its page is the writer's own.
        static string[] Slots(string file)
        {
            System.Data.OleDb.OleDbConnection.ReleaseObjectPool();
            using var db = JetDatabase.Open(file, JetOpenMode.Read);
            Table t = db.OpenTable("T");
            var reader = new RowInserter(t.Channel, t.Definition, databaseCollation: null);
            return [.. t.Rows().WithIds().Select(r =>
            {
                Dictionary<int, byte[]> slots = RowCodec.CalculatedSlots(t.Definition, t.Channel.Format, reader.ReadRow(r.Id));
                return string.Join(" ", t.Definition.Columns.Where(c => c.IsCalculated)
                    .Select(c => c.Name + "=" + (c.HasLongValueMap ? r.Values[c.Index] : Convert.ToHexString(slots[c.Index]))));
            })];
        }
    }

    // A result cached before the update is what a column reading it reads, right or wrong: C1's is poked to 99, and an
    // update of B recomputes only C2, from it.
    [Fact]
    public void Reads_the_cached_result_of_a_calculated_column_it_does_not_recompute()
    {
        string path = TemporaryDatabase.CreatePath("calc-stale-"), copy = "";
        try
        {
            JetDatabase.Create(path);
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                db.CreateTable("T", [
                    new ColumnSpec("N", JetDataType.Int32, 4, IsFixedLength: true),
                    new ColumnSpec("B", JetDataType.Int32, 4, IsFixedLength: true),
                    ColumnSpec.Calculated("C1", JetDataType.Int32, "[N]+1"),
                    ColumnSpec.Calculated("C2", JetDataType.Int32, "[C1]+[B]"),
                ]);
                Table t = db.OpenTable("T");
                t.Insert([1, 1, null, null]);
                var rows = new RowInserter(t.Channel, t.Definition, databaseCollation: null);
                RowId id = t.Rows().WithIds().Single().Id;
                byte[] row = rows.ReadRow(id);
                byte[] slot = RowCodec.CalculatedSlots(t.Definition, t.Channel.Format, row)[t.Definition.FindColumn("C1")!.Index];
                row[row.AsSpan().IndexOf(slot) + CalculatedValue.HeaderSize + CalculatedValue.LengthSize] = 99;
                rows.RewriteRowRaw(id, row);
            }
            copy = TemporaryDatabase.CopyPath(path, "calc-stale-libred-");

            using (var connection = AceTestDatabase.Open(path)) Execute(connection, "UPDATE T SET B = 5");
            using (var db = JetDatabase.Open(copy, JetOpenMode.Default))
            {
                Table t = db.OpenTable("T");
                (RowId id, object?[] values) = t.Rows().WithIds().Single();
                values[1] = 5;
                t.Update(id, values, new HashSet<int> { 1 });
            }
            foreach (string file in new[] { path, copy })
                Assert.Equal("99/104", AceScalar(file, "SELECT C1 & '/' & C2 FROM T"));
        }
        finally
        {
            TemporaryDatabase.Delete(path);
            if (copy != "") TemporaryDatabase.Delete(copy);
        }
    }

    // How an expression may name a column: by each engine, on copies of one file, refused alike or the same value.
    [Theory]
    [InlineData("T", "Id", "[T].[Id]", "T.Id", "[T]![Id]", "T!Id", "T.[Id]", "[T].Id", "[T]!Id", "t.id", "t!Id", "Ｔ.Id",
        "[t].[Id]", "[t].Id", "[t]!Id", "[Ｔ].[Id]", "[T ].[Id]", "[ T].[Id]", "[Other].[Id]", "Other.Id", "[T].[Nope]")]
    [InlineData("T", "Id", "[T] . [Id]", "[T]. [Id]", "T .Id", "T. Id", "[T].[T].[Id]", "T.T.Id", "[T.Id]", "T.Null", "[T].[Null]",
        "[T].[C]", "T.C", "T.Id*T.Id", "[T].Id+.5", "IsNull([T].[Id])", "T.Left(3)")]
    [InlineData("T", "Id", "[id]", "[Ｉｄ]", "Ｉｄ", "[T].[Ｉｄ]", "[ıd]", "[C]", "[c]", "[Ｃ]")]
    [InlineData("T", "Id", "[Id ]", "[T].[Id ]")]
    [InlineData("My Table", "Id", "[My Table].[Id]", "[my table].[Id]", "[My Table].Id")]
    [InlineData("Straße", "Straße", "[Strasse]", "Strasse", "[Straße].[STRASSE]", "[Strasse].[Straße]", "Strasse.Straße")]
    [InlineData("T", "カナ", "[かな]", "かな", "[ｶﾅ]", "T.ｶﾅ")]
    // A bare name before the column may be any but these words'.
    [InlineData("T", "Id", "Zz!Id", "Zz.[Id]", "Left.Id", "Z$.Id", "Zz.Nope", "Zz.C", "Zz.T.Id", "_z.Id", "[T].1a", "Alike.Id", "All.Id",
        "And.Id", "Any.Id", "Between.Id", "Eqv.Id", "Exists.Id", "False.Id", "IIf.Id", "Imp.Id", "In.Id", "Is.Id")]
    [InlineData("T", "Id", "Like.Id", "Mod.Id", "No.Id", "Not.Id", "Null.Id", "Off.Id", "On.Id", "Or.Id", "Select.Id", "Some.Id", "True.Id",
        "Xor.Id", "Yes.Id", "Date.Id", "Then.Id")]
    [InlineData("T", "_z", "T._z", "[T]._z", "T.[_z]")]
    [InlineData("T", "And", "T.And", "[And]")]
    [InlineData("T", "Left", "T.Left", "[T].[Left]", "[Left]")]
    [InlineData("Null", "Id", "[Null].[Id]", "Null.Id")]
    public void Takes_the_names_ace_takes_for_a_column(string table, string column, params string[] expressions)
    {
        // Only the Microsoft 365 runtime counts a space at the end of the column's name, as LibRed does; only it has
        // DATETIME2, which tells it from ACE 2010 and the 2016 redistributable.
        if (expressions.Any(e => e.EndsWith(" ]", StringComparison.Ordinal)))
            Assert.SkipUnless(AceTestDatabase.SupportsColumnType(TestDatabases.NorthwindAccdb, "DATETIME2"),
                "This ACE finds a column whatever its name's trailing spaces; the Microsoft 365 runtime counts them.");

        string source = TemporaryDatabase.CreatePath("calc-names-");
        try
        {
            JetDatabase.Create(source);
            using (var connection = AceTestDatabase.Open(source))
            {
                Execute(connection, $"CREATE TABLE [{table}] ([{column}] LONG)");
                Execute(connection, $"INSERT INTO [{table}] VALUES (4)");
            }
            System.Data.OleDb.OleDbConnection.ReleaseObjectPool();

            var differences = new List<string>();
            foreach (string expression in expressions)
            {
                string path = TemporaryDatabase.CopyPath(source, "calc-names-ace-"), copy = TemporaryDatabase.CopyPath(source, "calc-names-libred-");
                try
                {
                    string ace = DaoAppend(path, "C", DbDouble, expression, table);
                    string libred = LibRedAdd(copy, ColumnSpec.Calculated("C", JetDataType.Double, expression), table);
                    string aceValue = ace == "ACCEPTED" ? AceScalar(path, $"SELECT C FROM [{table}]") : "refused";
                    string libredValue = libred == "ACCEPTED" ? AceScalar(copy, $"SELECT C FROM [{table}]") : "refused";
                    output.WriteLine($"{expression}: ACE {ace} {aceValue}, LibRed {libred} {libredValue}");
                    if (aceValue != libredValue) differences.Add($"{expression}: ACE {aceValue}, LibRed {libredValue}");
                }
                finally
                {
                    TemporaryDatabase.Delete(path);
                    TemporaryDatabase.Delete(copy);
                }
            }
            Assert.True(differences.Count == 0, string.Join("; ", differences));
        }
        finally { TemporaryDatabase.Delete(source); }
    }

    // A rename LibRed makes repoints the table's name and the column's in an expression that qualifies one, and ACE still
    // evaluates it. After one ACE makes, which leaves the text, the write LibRed cannot evaluate is refused.
    [Fact]
    public void Repoints_a_qualified_reference_on_a_rename()
    {
        string path = TemporaryDatabase.CreatePath("calc-rename-");
        try
        {
            JetDatabase.Create(path);
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                db.CreateTable("A", [
                    new ColumnSpec("A", JetDataType.Int32, 4, IsFixedLength: true),
                    ColumnSpec.Calculated("C", JetDataType.Int32, "[A].[A]*2+a!Ａ+[A]"),
                ]);
                Assert.True(db.RenameTable("A", "New T"));
                Assert.Equal("[New T].[A]*2+a!Ａ+[A]", db.OpenTable("New T").Definition.FindColumn("C")!.CalculatedExpression);
                Assert.True(db.RenameColumn("New T", "A", "B"));
                Assert.Equal("[New T].[B]*2+a!B+[B]", db.OpenTable("New T").Definition.FindColumn("C")!.CalculatedExpression);
            }
            using (var connection = AceTestDatabase.Open(path)) Execute(connection, "INSERT INTO [New T] (B) VALUES (4)");
            Assert.Equal("16", AceScalar(path, "SELECT C FROM [New T]"));
            System.Data.OleDb.OleDbConnection.ReleaseObjectPool();

            object? engine = CreateDbEngine();
            Assert.SkipWhen(engine is null, "DAO is unavailable in this process.");
            object database = Invoke(engine!, "OpenDatabase", path)!;
            try
            {
                object tables = GetProperty(database, "TableDefs")!;
                SetProperty(tables.GetType().InvokeMember("Item", BindingFlags.GetProperty, null, tables, ["New T"])!, "Name", "U");
            }
            finally
            {
                Invoke(database, "Close");
                AceTestDatabase.ReleaseAbandonedComObjects();
            }
            Assert.StartsWith("error", AceScalar(path, "SELECT C FROM U"), StringComparison.Ordinal);
            System.Data.OleDb.OleDbConnection.ReleaseObjectPool();
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
                Assert.Throws<LibRed.Storage.Calculated.CalculatedExpressionException>(() => db.OpenTable("U").Insert([5, null]));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // Which column types an expression may read, by DAO field type: X is appended, then a calculated column reading it.
    [Theory]
    [InlineData(DbBoolean, null)]
    [InlineData(DbLong, null)]
    [InlineData(DbDate, null)]
    [InlineData(DbText, null)]
    [InlineData(DbMemo, null)]
    [InlineData(15, null)]                     // GUID
    [InlineData(9, null)]                      // Binary
    [InlineData(11, null)]                     // OLE
    [InlineData(101, null)]                    // attachment, then the multi-value kinds
    [InlineData(102, null)]
    [InlineData(103, null)]
    [InlineData(104, null)]
    [InlineData(105, null)]
    [InlineData(106, null)]
    [InlineData(107, null)]
    [InlineData(108, null)]
    [InlineData(109, null)]
    [InlineData(DbLong, "[Id]*2")]             // a calculated source counts as its result type
    [InlineData(9, "[A]")]
    [InlineData(DbByte, null)]
    [InlineData(DbInteger, null)]
    [InlineData(DbCurrency, null)]
    [InlineData(DbSingle, null)]
    [InlineData(DbDouble, null)]
    [InlineData(0, "BIGBINARY(600)")]          // added by ACE's SQL instead
    [InlineData(0, "DECIMAL(10,2)")]
    [InlineData(0, "BIGINT")]
    [InlineData(0, "DATETIME2")]
    public void Reads_the_column_types_ace_lets_an_expression_read(int sourceType, string? sourceExpression)
    {
        if (sourceType == 0)
            Assert.SkipUnless(AceTestDatabase.SupportsColumnType(TestDatabases.NorthwindAccdb, sourceExpression!),
                AceTestDatabase.UnsupportedColumnTypeReason(sourceExpression!));
        string path = CreatePlainTable(sourceType == 0 ? [$"ALTER TABLE T ADD COLUMN X {sourceExpression}"] : []), copy = "";
        try
        {
            string source = sourceType == 0 ? "ACCEPTED" : DaoAppend(path, "X", sourceType, sourceExpression);
            Assert.True(source == "ACCEPTED", source);
            copy = TemporaryDatabase.CopyPath(path, "calc-source-");

            string ace = DaoAppend(path, "C", DbBoolean, "IsNull([X])");
            string libred = LibRedAdd(copy, ColumnSpec.Calculated("C", JetDataType.Boolean, "IsNull([X])"));
            output.WriteLine($"ACE: {ace}\nLibRed: {libred}");
            Assert.Equal(ace == "ACCEPTED", libred == "ACCEPTED");
        }
        finally
        {
            TemporaryDatabase.Delete(path);
            if (copy != "") TemporaryDatabase.Delete(copy);
        }
    }

    // A calculated DATETIME2 added by DAO and by LibRed to copies of one file: refused alike, or the same descriptor and
    // the same stored bytes in every row. A row ACE caches an error for is one LibRed refuses. Row 2 is all Null. The
    // descriptor's own type is left out: LibRed promotes the result type there, for every calculated column.
    [Theory]
    [InlineData("[K]")]
    [InlineData("IIf([Id]=1,[K],[K2])")]
    [InlineData("IIf([Id]=1,[K2],Null)")]
    [InlineData("Choose(1,[K2],[K])")]
    [InlineData("[D1]")]
    [InlineData("[D1]+1")]
    [InlineData("#3/4/2020#")]
    [InlineData("DateSerial(2020,1,2)")]
    [InlineData("[A]")]
    [InlineData("[Id]")]                       // a number, a Boolean and text that is no date: errors
    [InlineData("IsNull([A])")]
    [InlineData("\"x\"")]
    [InlineData("+[K]")]
    [InlineData("IIf([Id]=1,+[K],+[K2])")]
    [InlineData("IIf([Id]=1,+[K],[D1])")]
    [InlineData("+Null")]
    [InlineData("-[K]")]                       // over a DATETIME2, errors too
    [InlineData("[K] & \"\"")]
    [InlineData("Left([K],10)")]
    [InlineData("Abs([K])")]
    [InlineData("IIf([K]>[K2],[K],[K2])")]
    [InlineData("IIf([Id]=1,IIf([K]>[K2],[K],[K2]),Null)")]
    [InlineData("DateSerial(Year(IIf([Id]=1,[K],#1/1/2020#)),1,2)")]
    [InlineData("IIf([K] Is Null,#1/1/2020#,#1/2/2020#)")]   // a DATETIME2 read on the way to a date
    [InlineData("IIf(IsNull([K]),#1/1/2020#,#1/2/2020#)")]
    [InlineData("IIf([K]=[K2],#1/1/2020#,#1/2/2020#)")]
    [InlineData("IIf([K]<>[K2],#1/1/2020#,#1/2/2020#)")]
    [InlineData("IIf([K]<[K2],#1/1/2020#,#1/2/2020#)")]
    [InlineData("IIf([K]<=[K2],#1/1/2020#,#1/2/2020#)")]
    [InlineData("IIf([K]>=[K2],#1/1/2020#,#1/2/2020#)")]
    [InlineData("IIf([Id]=1,IIf([K]=Null,#1/1/2020#,#1/2/2020#),Null)")]
    [InlineData("IIf([Id]=1,IIf([K]>[D1],#1/1/2020#,#1/2/2020#),Null)")]
    [InlineData("IIf([Id]=1,IIf([K]>#1/1/2020#,#1/1/2020#,#1/2/2020#),Null)")]
    [InlineData("IIf([Id]=1,IIf([K]<>Null,#1/1/2020#,#1/2/2020#),Null)")]
    [InlineData("IIf([Id]=1,IIf([K]>1,#1/1/2020#,#1/2/2020#),Null)")]
    [InlineData("IIf([Id]=1,IIf([Id]>[K],#1/1/2020#,#1/2/2020#),Null)")]
    [InlineData("IIf([Id]=1,IIf(Null<>[K],#1/1/2020#,#1/2/2020#),Null)")]
    [InlineData("IIf([Id]=1,#1/1/2020#,IIf([Id]=1,Null,Null))")]
    [InlineData("IIf([Id]=1,[K],IIf([Id]=1,Null,Null))")]
    [InlineData("IIf([Id]=1,IIf([Id]=1,Null,Null),Null)")]
    [InlineData("IIf([Id]=1,IIf([Id]=1,[K],Null),[K2])")]
    [InlineData("IIf([K]>IIf([Id]=1,[D1],Null),#1/1/2020#,#1/2/2020#)")]
    [InlineData("IIf([Id]=1,DateSerial(2020,Month([K]),Day([K])),Null)")]
    [InlineData("IIf([Id]=1,TimeSerial(Hour([K]),Minute([K]),Second([K])),Null)")]
    [InlineData("IIf([Id]=1,DateSerial(2020,1,Weekday([K])),Null)")]
    [InlineData("IIf([Id]=1,Null,Null)")]
    [InlineData("Null")]                      // refused by type
    [InlineData("[K]+1")]
    [InlineData("[K]-[K2]")]
    [InlineData("IIf([Id]=1,[K],[D1])")]
    [InlineData("IIf([Id]=1,[K],[K2]+1)")]
    [InlineData("Choose(1,[K],Null)")]
    public void Stores_a_calculated_datetime2_as_ace_does(string expression) =>
        CompareDateTime2(expression, mayRefuse: false,
            "INSERT INTO T (Id, K, K2, D1, A) VALUES (1, '2021-03-04 05:06:07.1234567', '1850-12-31 23:59:59', #3/4/2021 05:06:07#, '5/6/2021 07:08:09.25')",
            "INSERT INTO T (Id) VALUES (2)");

    // A DATETIME2 compared with a Null: an error where the comparison is reached, and none where a guard keeps it away.
    [Theory]
    [InlineData("IIf([K]>[K2],#1/1/2020#,#1/2/2020#)")]
    [InlineData("IIf([K2]=[K],#1/1/2020#,#1/2/2020#)")]
    [InlineData("IIf([K]<>[D1],#1/1/2020#,#1/2/2020#)")]
    [InlineData("IIf([D1]<[K],#1/1/2020#,#1/2/2020#)")]
    [InlineData("IIf([K2] Is Null,[K],IIf([K]>[K2],[K],[K2]))")]
    [InlineData("IIf([K2] Is Not Null And [K]>[K2],[K2],[K])")]
    [InlineData("IIf([K]>[K2] And [K2] Is Not Null,[K2],[K])")]
    [InlineData("IIf([K2] Is Null Or [K]>[K2],[K],[K2])")]
    [InlineData("DateSerial(Year([K2]),1,1)")]
    [InlineData("TimeSerial(1,Minute([K2]),1)")]
    [InlineData("IIf([K2] Is Null,[D1],DateSerial(Year([K2]),1,1))")]
    public void Compares_a_datetime2_with_null_as_ace_does(string expression) =>
        CompareDateTime2(expression, mayRefuse: false, "INSERT INTO T (Id, K) VALUES (1, '2021-03-04 05:06:07.1234567')");

    // What ACE stores for an In over a DATETIME2 and one compared with text, LibRed refuses (page-02e): a Null is In a date.
    [Theory]
    [InlineData("IIf([K] In ([K2]),#1/1/2020#,#1/2/2020#)")]
    [InlineData("IIf([K2] In ([K]),#1/1/2020#,#1/2/2020#)")]
    [InlineData("IIf([K]>[A],#1/1/2020#,#1/2/2020#)")]
    public void Refuses_a_datetime2_comparison_ace_answers_its_own_way(string expression) =>
        CompareDateTime2(expression, mayRefuse: true,
            "INSERT INTO T (Id, K, A) VALUES (1, '2021-03-04 05:06:07.1234567', '5/6/2021 07:08:09')");

    // Text as a DATETIME2, in the regional settings: the date ACE stores, or a refusal, never another date.
    [Theory]
    [InlineData("3/4/2021")]
    [InlineData("3/4/21")]
    [InlineData("2021-03-04")]
    [InlineData("2021-03-04 05:06:07")]
    [InlineData("2021-03-04 05:06:07.1234567")]
    [InlineData("2021-03-04 05:06:07.12345678")]
    [InlineData("2021-03-04T05:06:07")]
    [InlineData("05:06:07")]
    [InlineData("05:06:07.5")]
    [InlineData("4 Mar 2021 5:06 PM")]
    [InlineData("3.4.2021")]
    [InlineData("12.5")]
    [InlineData("12")]
    [InlineData("3/4")]
    [InlineData("13/4/2021")]
    [InlineData("4/13/2021")]
    [InlineData("21-03-04")]
    [InlineData("3/4/99")]
    [InlineData("3/4/099")]
    [InlineData("3/4/5")]
    [InlineData("2021/3/4")]
    [InlineData("March 2021")]
    [InlineData("4 Mar")]
    [InlineData("4 Mar 21")]
    [InlineData("Mar 4, 2021")]
    [InlineData("4-Mar-2021 17:06:07")]
    [InlineData("3 PM")]
    [InlineData("5:06")]
    [InlineData("5:06.5")]
    [InlineData("3/4/2021 5:06.25")]
    [InlineData("5:06:07 3/4/2021")]
    [InlineData("5:06:07 3/4/2021.5")]
    [InlineData("3/4/2021 24:00:00")]
    [InlineData("3/4/2021 23:59:59.99999999")]
    [InlineData(" 3/4/2021 ")]
    [InlineData("3/4/2021 5:06:07 PM")]
    [InlineData("1/2/0001")]
    public void Reads_text_as_a_calculated_datetime2_as_ace_does(string text) =>
        CompareDateTime2("[A]", mayRefuse: true, $"INSERT INTO T (Id, A) VALUES (1, '{text}')");

    private void CompareDateTime2(string expression, bool mayRefuse, params string[] rows)
    {
        Assert.SkipUnless(AceTestDatabase.SupportsColumnType(TestDatabases.NorthwindAccdb, "DATETIME2"),
            AceTestDatabase.UnsupportedColumnTypeReason("DATETIME2"));
        string path = CreatePlainTable(["ALTER TABLE T ADD COLUMN K DATETIME2", "ALTER TABLE T ADD COLUMN K2 DATETIME2", .. rows]);
        string copy = TemporaryDatabase.CopyPath(path, "calc-dt2-");
        try
        {
            string ace = DaoAppend(path, "C", 26, expression);
            string libred = LibRedAdd(copy, ColumnSpec.Calculated("C", JetDataType.DateTimeExtended, expression));
            output.WriteLine($"ACE: {ace}\nLibRed: {libred}");
            if (ace != "ACCEPTED")
            {
                Assert.NotEqual("ACCEPTED", libred);
                return;
            }

            (string column, string[] stored) = Stored(path);
            output.WriteLine($"ACE stores {column} {string.Join(" ", stored)}");
            if (stored.Any(s => !s.StartsWith("00000000", StringComparison.Ordinal)) || mayRefuse && libred != "ACCEPTED")
            {
                Assert.NotEqual("ACCEPTED", libred);
                return;
            }
            Assert.Equal("ACCEPTED", libred);
            (string libredColumn, string[] libredStored) = Stored(copy);
            Assert.Equal(column, libredColumn);
            Assert.Equal(stored, libredStored);
        }
        finally
        {
            TemporaryDatabase.Delete(path);
            TemporaryDatabase.Delete(copy);
        }

        // The descriptor, and each row's envelope in Id order.
        static (string Column, string[] Rows) Stored(string file)
        {
            using var db = JetDatabase.Open(file, JetOpenMode.Read);
            Table t = db.OpenTable("T");
            ColumnDef c = t.Definition.FindColumn("C")!;
            int id = t.Definition.FindColumn("Id")!.Index;
            var reader = new RowInserter(t.Channel, t.Definition, databaseCollation: null);
            byte[] descriptor = TableDefinition.ReadParts(t.Channel, t.Definition.DefinitionPage).Columns[^1].Descriptor;
            return ($"{c.CalculatedResultType} length {c.Length} descriptor {Convert.ToHexString(descriptor.AsSpan(1))}",
                [.. t.Rows(t.DecodeOnly([id])).WithIds().OrderBy(r => r.Values[id]).Select(r =>
                    Convert.ToHexString(RowCodec.CalculatedSlots(t.Definition, t.Channel.Format, reader.ReadRow(r.Id))[c.Index]))]);
        }
    }

    /// <summary>A database whose table T holds Id, D1 and A, with <paramref name="statements"/> run on it by ACE.</summary>
    private static string CreatePlainTable(string[] statements)
    {
        string path = TemporaryDatabase.CreatePath("calc-plain-");
        JetDatabase.Create(path);
        using var connection = AceTestDatabase.Open(path);
        foreach (string sql in (string[])["CREATE TABLE T (Id LONG, D1 DATETIME, A TEXT(40))", .. statements])
            Execute(connection, sql);
        return path;
    }

    /// <summary>Appends a field to T, or <paramref name="to"/>, through DAO, calculated where <paramref name="expression"/>
    /// is given.</summary>
    private static string DaoAppend(string path, string name, int type, string? expression, string to = "T")
    {
        System.Data.OleDb.OleDbConnection.ReleaseObjectPool();
        object? engine = CreateDbEngine();
        Assert.SkipWhen(engine is null, "DAO is unavailable in this process.");
        object database = Invoke(engine!, "OpenDatabase", path)!;
        try
        {
            object tables = GetProperty(database, "TableDefs")!;
            object table = tables.GetType().InvokeMember("Item", BindingFlags.GetProperty, null, tables, [to])!;
            object field = Invoke(table, "CreateField", name, type)!;
            if (expression is not null) SetProperty(field, "Expression", expression);
            Invoke(GetProperty(table, "Fields")!, "Append", field);
            return "ACCEPTED";
        }
        catch (TargetInvocationException e) { return $"refused -- {e.InnerException?.Message.Trim()}"; }
        finally
        {
            Invoke(database, "Close");
            AceTestDatabase.ReleaseAbandonedComObjects();
        }
    }

    private static string LibRedAdd(string path, ColumnSpec column, string to = "T")
    {
        using var db = JetDatabase.Open(path, JetOpenMode.Default);
        try
        {
            return db.AddColumn(to, column) ? "ACCEPTED" : "exists";
        }
        catch (LibRed.Storage.Calculated.CalculatedExpressionException e) { return $"refused -- {e.Message}"; }
    }

    // ACE recomputes a calculated column only when the UPDATE writes a column its expression READS, and
    // leaves the cached value alone otherwise. LibRed has to match both halves: recomputing always would
    // write bytes ACE never would, and never recomputing would leave a value ACE would have refreshed.
    [Fact]
    public void Recomputes_only_when_a_referenced_column_changes()
    {
        object? engine = CreateDbEngine();
        Assert.SkipWhen(engine is null, "DAO is unavailable in this process; it authors the fixture.");

        string path = TemporaryDatabase.CreatePath("calculated-update-");
        try
        {
            CreateTable(engine!, path, "C", DbLong, 0, "[Qty]*2");
            using (var connection = AceTestDatabase.Open(path))
            {
                using var insert = connection.CreateCommand();
                insert.CommandText = "INSERT INTO T_C (Id, Qty, Price, A, D1) VALUES (1, 7, 1, 'a', #2003-09-29#)";
                insert.ExecuteNonQuery();
            }

            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                Table t = db.OpenTable("T_C");
                ColumnDef a = t.Definition.FindColumn("A")!;
                ColumnDef qty = t.Definition.FindColumn("Qty")!;
                ColumnDef c = t.Definition.FindColumn("C")!;

                // 'A' is not referenced by [Qty]*2, so the cache must survive untouched.
                var (id, values) = t.Rows().WithIds().Single();
                values[a.Index] = "changed";
                t.Update(id, values, new HashSet<int> { a.Index });
                Assert.Equal(14, Convert.ToInt32(t.Rows().Single()[c.Index]));

                // 'Qty' is referenced, so this must recompute.
                (id, values) = t.Rows().WithIds().Single();
                values[qty.Index] = 10;
                t.Update(id, values, new HashSet<int> { qty.Index });
                Assert.Equal(20, Convert.ToInt32(t.Rows().Single()[c.Index]));
            }

            // ACE is the arbiter that the rows LibRed rewrote are still coherent.
            using var check = AceTestDatabase.Open(path);
            using var select = check.CreateCommand();
            select.CommandText = "SELECT A, C FROM T_C WHERE Id = 1";
            using var reader = select.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal("changed", reader.GetValue(0));
            Assert.Equal(20, Convert.ToInt32(reader.GetValue(1)));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A zero-length payload is Null for a value type but the EMPTY STRING for a text one -- on disk the two
    // are the same bytes, since an empty string also encodes to nothing, and ACE resolves the ambiguity
    // towards "". Reading it back as null instead would be a silent disagreement about a value that is
    // never recomputed.
    [Theory]
    [InlineData("Left([A],2)", DbText, "")]          // text result over a Null input -> ""
    [InlineData("[D1]+1", DbDate, null)]             // date result over a Null input -> Null
    public void Reads_an_empty_payload_the_way_ace_does(string expression, int declaredType, string? expected)
    {
        object? engine = CreateDbEngine();
        Assert.SkipWhen(engine is null, "DAO is unavailable in this process; it authors the fixture.");

        string path = TemporaryDatabase.CreatePath("calculated-empty-");
        try
        {
            CreateTable(engine!, path, "C", declaredType, declaredType == DbText ? 60 : 0, expression);
            object? fromAce;
            using (var connection = AceTestDatabase.Open(path))
            {
                using var insert = connection.CreateCommand();
                insert.CommandText = "INSERT INTO T_C (Id, Qty, Price, A, D1) VALUES (1, 7, 1, NULL, NULL)";
                insert.ExecuteNonQuery();

                using var select = connection.CreateCommand();
                select.CommandText = "SELECT C FROM T_C WHERE Id = 1";
                object? read = select.ExecuteScalar();
                fromAce = read is DBNull ? null : read;
            }

            using var db = JetDatabase.Open(path, JetOpenMode.Read);
            Table t = db.OpenTable("T_C");
            object? fromLibRed = t.Rows().Single()[t.Definition.FindColumn("C")!.Index];

            output.WriteLine($"ACE {Describe(fromAce)}  LibRed {Describe(fromLibRed)}");
            Assert.Equal(expected, fromLibRed);
            Assert.Equal(fromAce, fromLibRed);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // ACE cuts a calculated Text result to 243 characters -- what the constant 509-byte declared length holds as
    // UTF-16 past the 23-byte envelope -- and cuts a result that compresses too. ACE writes row 1, LibRed row 2,
    // and ACE reads both.
    [Theory]
    [InlineData(DbText, "a", 243)]
    [InlineData(DbText, "Ж", 243)]
    [InlineData(DbText, "😀", 243)]            // String repeats the pair's first half
    [InlineData(DbMemo, "😀", 300)]
    [InlineData(DbMemo, "a", 300)]
    [InlineData(DbMemo, "Ж", 300)]
    public void Stores_as_much_of_a_long_text_result_as_ace_does(int declaredType, string character, int expectedLength)
    {
        object? engine = CreateDbEngine();
        Assert.SkipWhen(engine is null, "DAO is unavailable in this process; it authors the fixture.");

        string path = TemporaryDatabase.CreatePath("calculated-long-text-");
        try
        {
            CreateTable(engine!, path, "C", declaredType, declaredType == DbText ? 255 : 0, "String(300,[A])");
            using (var connection = AceTestDatabase.Open(path))
            {
                using var insert = connection.CreateCommand();
                insert.CommandText = $"INSERT INTO T_C (Id, Qty, Price, A) VALUES (1, 7, 1, '{character}')";
                insert.ExecuteNonQuery();
            }

            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                Table t = db.OpenTable("T_C");
                var values = new object?[t.Definition.Columns.Count];
                values[t.Definition.FindColumn("Id")!.Index] = 2;
                values[t.Definition.FindColumn("Qty")!.Index] = 7;
                values[t.Definition.FindColumn("Price")!.Index] = 1m;
                values[t.Definition.FindColumn("A")!.Index] = character;
                t.Insert(values);
            }

            var fromAce = new List<string>();
            using (var connection = AceTestDatabase.Open(path))
            {
                using var select = connection.CreateCommand();
                select.CommandText = "SELECT C FROM T_C ORDER BY Id";
                using var reader = select.ExecuteReader();
                while (reader.Read()) fromAce.Add(reader.GetString(0));
            }

            using var check = JetDatabase.Open(path, JetOpenMode.Read);
            Table table = check.OpenTable("T_C");
            int index = table.Definition.FindColumn("C")!.Index;
            List<object?> fromLibRed = [.. table.Rows().Select(r => r[index])];

            output.WriteLine($"ACE reads lengths {string.Join(", ", fromAce.Select(s => s.Length))}");
            string expected = new(character[0], expectedLength);
            Assert.Equal([expected, expected], fromAce);
            Assert.Equal([expected, expected], fromLibRed);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    /// <summary>The raw stored slot for the calculated column of rows 1 and 2 — ACE's, then LibRed's.</summary>
    private static (byte[] Ace, byte[] LibRed) StoredEnvelopes(string path, string table, string column)
    {
        using var db = JetDatabase.Open(path, JetOpenMode.Read);
        Table t = db.OpenTable(table);
        int index = t.Definition.FindColumn(column)!.Index;
        ColumnDef id = t.Definition.FindColumn("Id")!;

        // Deliberately NOT t.Rows(): decoding a row whose calculated column holds a cached error throws by
        // design, and the probes that need those bytes are exactly the ones that produce them. Only the raw
        // slot and the Id are wanted here, and Id is a fixed Int32 immediately after the 2-byte column count.
        var byId = new Dictionary<int, byte[]>();
        foreach (int pageNumber in t.UsageMap.DataPages())
        {
            LibRed.Pages.DataPage page = db.ReadDataPage(pageNumber);
            for (int row = 0; row < page.RowCount; row++)
            {
                if (page.Rows[row].IsDeleted) continue;
                byte[] raw = page.GetRow(row).ToArray();
                byId[BitConverter.ToInt32(raw, t.Channel.Format.RowColumnCountSize + id.FixedOffset)] =
                    RowCodec.CalculatedSlots(t.Definition, t.Channel.Format, raw)[index];
            }
        }
        return (byId[1], byId[2]);
    }

    // DELETE does not encode a row, so it is still allowed — but it frees the deleted row's long values,
    // and a calculated Memo reaches its pages through a descriptor while being declared Text. Keying that
    // off the declared type walked past it and orphaned the pages; ACE must still read the table after.
    [Fact]
    public void Deleting_a_row_frees_a_calculated_memo_and_leaves_the_table_readable()
    {
        object? engine = CreateDbEngine();
        Assert.SkipWhen(engine is null, "DAO is unavailable in this process; it authors the fixture.");

        string path = TemporaryDatabase.CreatePath("calculated-delete-");
        try
        {
            string[] created = CreateFixture(engine!, path);
            Assert.Contains("CMemo", created);
            SeedAndReadWithAce(path, ["CMemo"]);

            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                Table table = db.OpenTable("T_CMemo");
                RowId first = table.Rows().WithIds().First().Id;
                table.Delete(first);
            }

            using (var db = JetDatabase.Open(path, JetOpenMode.Read))
            {
                Table table = db.OpenTable("T_CMemo");
                int index = table.Definition.FindColumn("CMemo")!.Index;
                List<object?> remaining = [.. table.Rows().Select(r => r[index])];
                Assert.Equal(["zz-memo", "-memo"], remaining);
            }

            // ACE is the arbiter of whether the delete left the file coherent.
            using var connection = AceTestDatabase.Open(path);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT CMemo FROM T_CMemo ORDER BY Id";
            using var reader = command.ExecuteReader();
            var ace = new List<object?>();
            while (reader.Read()) ace.Add(reader.IsDBNull(0) ? null : reader.GetValue(0));
            Assert.Equal(["zz-memo", "-memo"], ace);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    /// <summary>Builds the database and one table per calculated column, returning those DAO accepted.</summary>
    private string[] CreateFixture(object engine, string path)
    {
        object workspace = Invoke(engine, "CreateWorkspace", "", "admin", "", UseJet)!;
        object database = Invoke(workspace, "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)!;

        var created = new List<string>();
        foreach ((string name, int type, int size, string expression) in Calculated)
        {
            try
            {
                AppendCalculatedTable(database, name, type, size, expression);
                created.Add(name);
            }
            catch (TargetInvocationException ex)
            {
                // A future ACE could narrow what an expression may contain; skip rather than fail on it.
                output.WriteLine($"  {name,-6} rejected by DAO: {ex.InnerException?.Message.Trim()}");
            }
        }

        Invoke(database, "Close");
        return [.. created];
    }

    /// <summary>Each financial function in its shortest legal VBA form and again with every argument
    /// supplied. MSDN says a calculated field must supply every parameter even when VBA makes it optional,
    /// but Round, Weekday, MonthName and WeekdayName are all measured accepted without theirs — so the rule
    /// is per-function and these ten have to be asked rather than assumed.</summary>
    private static readonly (string Name, string Expression)[] FinancialArity =
    [
        ("PmtMin",    "Pmt(0.005, 60, [Qty])"),
        ("PmtFull",   "Pmt(0.005, 60, [Qty], 0, 0)"),
        ("FvMin",     "FV(0.005, 60, [Qty])"),
        ("FvFull",    "FV(0.005, 60, [Qty], 0, 0)"),
        ("PvMin",     "PV(0.005, 60, [Qty])"),
        ("PvFull",    "PV(0.005, 60, [Qty], 0, 0)"),
        ("NPerMin",   "NPer(0.005, -100, [Qty])"),
        ("NPerFull",  "NPer(0.005, -100, [Qty], 0, 0)"),
        ("RateMin",   "Rate(60, -100, [Qty])"),
        ("RateFull",  "Rate(60, -100, [Qty], 0, 0, 0.1)"),
        ("IPmtMin",   "IPmt(0.005, 1, 60, [Qty])"),
        ("IPmtFull",  "IPmt(0.005, 1, 60, [Qty], 0, 0)"),
        ("PPmtMin",   "PPmt(0.005, 1, 60, [Qty])"),
        ("PPmtFull",  "PPmt(0.005, 1, 60, [Qty], 0, 0)"),
        ("DdbMin",    "DDB([Qty], 100, 5, 1)"),
        ("DdbFull",   "DDB([Qty], 100, 5, 1, 2)"),
        ("Sln",       "SLN([Qty], 100, 5)"),          // no optional arguments at all
        ("Syd",       "SYD([Qty], 100, 5, 1)"),       // likewise
    ];

    // Which optional arguments a calculated column lets you leave out decides what LibRed's evaluator must
    // accept. Guessing it the permissive way would let LibRed author an expression ACE then refuses; guessing
    // it strict would refuse one ACE allows. Only ACE can say, so ask it.
    [Fact]
    public void Records_which_financial_functions_accept_an_omitted_optional()
    {
        object? engine = CreateDbEngine();
        Assert.SkipWhen(engine is null, "DAO is unavailable in this process; it authors the fixture.");

        string path = TemporaryDatabase.CreatePath("calc-arity-");
        try
        {
            object workspace = Invoke(engine!, "CreateWorkspace", "", "admin", "", UseJet)!;
            object database = Invoke(workspace, "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)!;

            var accepted = new List<string>();
            foreach ((string name, string expression) in FinancialArity)
            {
                try
                {
                    AppendCalculatedTable(database, name, DbDouble, 0, expression);
                    accepted.Add(name);
                    output.WriteLine($"  {name,-9} ACCEPTED  {expression}");
                }
                catch (TargetInvocationException ex)
                {
                    output.WriteLine($"  {name,-9} refused   {expression}"
                                     + $"  -- {ex.InnerException?.Message.Trim()}");
                }
            }

            Invoke(database, "Close");

            // Measured: ACE accepts all ten in both forms. So Mid and InStr are the EXCEPTIONS to MSDN's
            // "supply every parameter" rule rather than examples of it, and the evaluator is right to take
            // these optionals as optional. The Full rows double as the control -- a refusal there would mean
            // the probe was malformed rather than the arity rule being interesting.
            Assert.Equal(FinancialArity.Select(f => f.Name).ToList(), accepted);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    /// <summary>Creates a database holding a single table with one calculated column.</summary>
    private static void CreateTable(object engine, string path, string name, int type, int size, string expression)
    {
        object workspace = Invoke(engine, "CreateWorkspace", "", "admin", "", UseJet)!;
        object database = Invoke(workspace, "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)!;
        AppendCalculatedTable(database, name, type, size, expression);
        Invoke(database, "Close");
    }

    /// <summary>Appends table <c>T_&lt;name&gt;</c>: the base columns every expression reads from, plus the
    /// one calculated column under test.</summary>
    private static void AppendCalculatedTable(object database, string name, int type, int size, string expression)
    {
        object tdf = Invoke(database, "CreateTableDef", "T_" + name)!;
        object fields = GetProperty(tdf, "Fields")!;
        Invoke(fields, "Append", Invoke(tdf, "CreateField", "Id", DbLong)!);
        Invoke(fields, "Append", Invoke(tdf, "CreateField", "Qty", DbLong)!);
        Invoke(fields, "Append", Invoke(tdf, "CreateField", "Price", DbCurrency)!);
        // DAO defaults AllowZeroLength to False, which makes ACE reject '' outright — and the empty string is
        // exactly what separates "Null" from "empty" in a calculated result, so the fixture has to permit it.
        object textField = Invoke(tdf, "CreateField", "A", DbText, 20)!;
        SetProperty(textField, "AllowZeroLength", true);
        Invoke(fields, "Append", textField);
        Invoke(fields, "Append", Invoke(tdf, "CreateField", "D1", DbDate)!);
        Invoke(fields, "Append", Invoke(tdf, "CreateField", "YN", DbBoolean)!);

        object field = size > 0
            ? Invoke(tdf, "CreateField", name, type, size)!
            : Invoke(tdf, "CreateField", name, type)!;
        SetProperty(field, "Expression", expression);
        Invoke(fields, "Append", field);
        Invoke(GetProperty(database, "TableDefs")!, "Append", tdf);
    }

    /// <summary>Seeds the base columns through ACE — which computes and caches each result — then reads the
    /// calculated values back the same way, so the expectation is ACE's own answer.</summary>
    private static Dictionary<string, List<object?>> SeedAndReadWithAce(string path, string[] created)
    {
        var values = new Dictionary<string, List<object?>>();
        using var connection = AceTestDatabase.Open(path);
        foreach (string name in created)
        {
            foreach (string template in Seed)
            {
                using var insert = connection.CreateCommand();
                insert.CommandText = string.Format(template, "T_" + name);
                insert.ExecuteNonQuery();
            }

            using var select = connection.CreateCommand();
            select.CommandText = $"SELECT [{name}] FROM [T_{name}] ORDER BY Id";
            using var reader = select.ExecuteReader();
            var read = new List<object?>();
            while (reader.Read()) read.Add(reader.IsDBNull(0) ? null : reader.GetValue(0));
            values[name] = read;
        }
        return values;
    }

    /// <summary>Compares across two providers, which disagree about width and decimal scale but not value:
    /// ACE hands back a Currency zero as <c>0.0000</c> where LibRed says <c>0</c>.</summary>
    private static bool Matches(object? ace, object? libred)
    {
        if (ace is null) return libred is null;
        if (libred is null) return false;
        if (ace is string || libred is string) return string.Equals(ace.ToString(), libred.ToString(), StringComparison.Ordinal);
        if (ace is bool || libred is bool) return Convert.ToBoolean(ace) == Convert.ToBoolean(libred);
        if (ace is DateTime || libred is DateTime) return Convert.ToDateTime(ace) == Convert.ToDateTime(libred);
        return Convert.ToDecimal(ace) == Convert.ToDecimal(libred);
    }

    private static string Format(IEnumerable<object?> values) => string.Join(", ", values.Select(Describe));

    private static string Describe(object? value) => value switch
    {
        null => "<null>",
        string s => $"\"{s}\"",
        DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss"),
        _ => $"{value} ({value.GetType().Name})",
    };

    private static object? CreateDbEngine() => AceTestDatabase.CreateDaoEngine();

    // What ACE writes for a conversion over Null. CDbl does NOT propagate Null the way every other function
    // here does -- the VBA conversions raise on it -- so ACE is caching an error state rather than a value,
    // and its own reader then refuses the column. Worth having the bytes: they say whether an "error" is
    // distinguishable on disk from a Null, which is the only way LibRed could reproduce it.
    [Fact]
    public void Records_what_ace_stores_for_a_conversion_over_null()
    {
        object? engine = CreateDbEngine();
        Assert.SkipWhen(engine is null, "DAO is unavailable in this process; it authors the fixture.");

        string path = TemporaryDatabase.CreatePath("calc-cdblnull-");
        try
        {
            object workspace = Invoke(engine!, "CreateWorkspace", "", "admin", "", UseJet)!;
            object database = Invoke(workspace, "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)!;
            AppendCalculatedTable(database, "CvNull", DbDouble, 0, "CDbl([Qty])/3");   // raises on Null
            AppendCalculatedTable(database, "PlainNull", DbDouble, 0, "[Qty]/3");      // propagates Null
            AppendCalculatedTable(database, "CvText", DbDouble, 0, "CDbl([A])");       // raises on non-numeric
            // Does the expression service SHORT-CIRCUIT IIf? VBA's does not -- it evaluates both branches, so
            // this idiom would still raise -- but the expression service is not VBA, and if it does short
            // circuit then this is the guard to point people at.
            AppendCalculatedTable(database, "CvGuard", DbDouble, 0, "IIf(IsNull([Qty]), 0, CDbl([Qty]))");
            Invoke(database, "Close");

            // Row 1 is the good case for each, row 2 the bad one: a Null argument for the first two, and a
            // non-numeric string for the third, which is a DIFFERENT error from the same function.
            using (var connection = AceTestDatabase.Open(path))
                foreach (string table in (string[])["T_CvNull", "T_PlainNull", "T_CvText", "T_CvGuard"])
                    foreach ((int id, string qty, string a) in ((int, string, string)[])
                             [(1, "7", "'12'"), (2, "NULL", "'hello'")])
                    {
                        using var insert = connection.CreateCommand();
                        insert.CommandText = $"INSERT INTO {table} (Id, Qty, Price, A, D1) VALUES "
                            + $"({id}, {qty}, 12.5, {a}, #2003-09-29#)";
                        insert.ExecuteNonQuery();
                    }

            foreach ((string table, string column) in ((string, string)[])
                     [("T_CvNull", "CvNull"), ("T_PlainNull", "PlainNull"), ("T_CvText", "CvText")])
            {
                (byte[] good, byte[] bad) = StoredEnvelopes(path, table, column);
                output.WriteLine($"  {column,-10} ok  {Convert.ToHexString(good)}");
                output.WriteLine($"  {column,-10} bad {Convert.ToHexString(bad)}");
            }

            // The status field carries the VBA error number, and 0 is its success code. 94 is "invalid use
            // of Null" and 13 is "type mismatch" -- the two ways CDbl can fail -- while a function that
            // PROPAGATES Null leaves the field zero and simply stores no payload.
            Assert.Equal(94u, Status(path, "T_CvNull", "CvNull"));
            Assert.Equal(13u, Status(path, "T_CvText", "CvText"));
            Assert.Equal(0u, Status(path, "T_PlainNull", "PlainNull"));

            // And the expression service SHORT-CIRCUITS IIf: the CDbl arm is never reached over a Null, so
            // this stores a clean 0 rather than error 94. (Access's VBA-side IIf does not short circuit, but
            // VBA is not what computes a calculated column.) That makes the guard a real remedy, which is
            // why LibRed's evaluator takes only the selected branch too.
            Assert.Equal(0u, Status(path, "T_CvGuard", "CvGuard"));
            Assert.Equal("0", AceScalar(path, "SELECT CvGuard FROM T_CvGuard WHERE Id = 2"));

            // And LibRed must not read an error back as Null: the payload is empty in both cases, so only
            // the status tells them apart, and a wrong answer here is invisible.
            using var db = JetDatabase.Open(path, JetOpenMode.Read);
            var ex = Assert.Throws<LibRed.Storage.Calculated.CalculatedExpressionException>(
                () => db.OpenTable("T_CvNull").Rows().ToList());
            output.WriteLine($"  LibRed reads it as: {ex.Message}");
            Assert.Contains("invalid use of Null", ex.Message, StringComparison.OrdinalIgnoreCase);

            // The propagating one still reads as a plain Null, so the guard has not swallowed that case.
            Table plain = db.OpenTable("T_PlainNull");
            int index = plain.Definition.FindColumn("PlainNull")!.Index;
            Assert.Null(plain.Rows().Last()[index]);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A division by zero is an error ACE caches as well, so LibRed refuses the write as it does for CDbl over Null.
    // Row 1 divides 0 by 0 and row 2 divides 7 by 0, which VBA itself raises as different errors.
    [Fact]
    public void Records_what_ace_stores_for_a_division_by_zero()
    {
        object? engine = CreateDbEngine();
        Assert.SkipWhen(engine is null, "DAO is unavailable in this process; it authors the fixture.");

        string path = TemporaryDatabase.CreatePath("calc-div0-");
        try
        {
            object workspace = Invoke(engine!, "CreateWorkspace", "", "admin", "", UseJet)!;
            object database = Invoke(workspace, "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)!;
            AppendCalculatedTable(database, "Div0", DbDouble, 0, "[Qty]/0");
            Invoke(database, "Close");

            using (var connection = AceTestDatabase.Open(path))
                foreach ((int id, int qty) in ((int, int)[])[(1, 0), (2, 7)])
                {
                    using var insert = connection.CreateCommand();
                    insert.CommandText = $"INSERT INTO T_Div0 (Id, Qty, Price, A, D1) VALUES ({id}, {qty}, 1, 'a', #2003-09-29#)";
                    insert.ExecuteNonQuery();
                }

            (byte[] zeroByZero, byte[] sevenByZero) = StoredEnvelopes(path, "T_Div0", "Div0");
            output.WriteLine($"  0/0 {Convert.ToHexString(zeroByZero)}");
            output.WriteLine($"  7/0 {Convert.ToHexString(sevenByZero)}");
            // 7/0 is error 11, division by zero; 0/0 is error 6, overflow — as VBA raises them.
            Assert.Equal(11u, BitConverter.ToUInt32(sevenByZero, 0));
            Assert.Equal(6u, BitConverter.ToUInt32(zeroByZero, 0));

            using (var db = JetDatabase.Open(path, JetOpenMode.Read))
            {
                var read = Assert.Throws<LibRed.Storage.Calculated.CalculatedExpressionException>(
                    () => db.OpenTable("T_Div0").Rows().ToList());
                output.WriteLine($"  LibRed reads it as: {read.Message}");
            }

            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                Table t = db.OpenTable("T_Div0");
                var values = new object?[t.Definition.Columns.Count];
                values[t.Definition.FindColumn("Id")!.Index] = 3;
                values[t.Definition.FindColumn("Qty")!.Index] = 7;
                var refused = Assert.Throws<LibRed.Storage.Calculated.CalculatedExpressionException>(() => t.Insert(values));
                output.WriteLine($"  LibRed refuses the write: {refused.Message}");
            }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A Like in a calculated column, read back through DAO, since OLE DB reads no row of one, whoever wrote it. DAO's
    // rows hold the ANSI-89 answer ('hello' Like "h*" True, 'zz' False), and so must LibRed's; rows written over OLE DB
    // hold Null.
    [Fact]
    public void Computes_a_like_as_ace_does_through_dao()
    {
        object? engine = CreateDbEngine();
        Assert.SkipWhen(engine is null, "DAO is unavailable in this process; it authors the fixture.");

        string path = TemporaryDatabase.CreatePath("calc-like-");
        try
        {
            object workspace = Invoke(engine!, "CreateWorkspace", "", "admin", "", UseJet)!;
            object database = Invoke(workspace, "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)!;
            AppendCalculatedTable(database, "LkO", DbBoolean, 0, "[A] Like \"h*\"");
            foreach ((string name, int type, int size, string expression) in LikeColumns)
                AppendCalculatedTable(database, name, type, size, expression);
            // DAO writes rows 1, 2 and 5; LibRed writes 3, 4 and 6, the same A values in the same order.
            var refused = new HashSet<string>();
            foreach ((string name, _, _, _) in LikeColumns)
                foreach ((int id, string a) in ((int, string)[])[(1, "'hello'"), (2, "'zz'"), (5, "NULL")])
                {
                    try { Invoke(database, "Execute", $"INSERT INTO T_{name} (Id, Qty, Price, A, D1) VALUES ({id}, 1, 1, {a}, #2003-09-29#)"); }
                    catch (TargetInvocationException) { refused.Add($"T_{name} {id}"); }
                }
            Invoke(database, "Close");

            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
                foreach ((string name, _, _, _) in LikeColumns)
                {
                    Table t = db.OpenTable("T_" + name);
                    foreach ((int id, string? a) in ((int, string?)[])[(3, "hello"), (4, "zz"), (6, null)])
                    {
                        var values = new object?[t.Definition.Columns.Count];
                        values[t.Definition.FindColumn("Id")!.Index] = id;
                        values[t.Definition.FindColumn("A")!.Index] = a;
                        try { t.Insert(values); }
                        catch (LibRed.Storage.Calculated.CalculatedExpressionException) { refused.Add($"T_{name} {id}"); }
                    }
                }

            string? textOverOleDb = null;
            using (var connection = AceTestDatabase.Open(path))
            {
                foreach ((int id, string a) in ((int, string)[])[(1, "'hello'"), (2, "'zz'")])
                {
                    using var insert = connection.CreateCommand();
                    insert.CommandText = $"INSERT INTO T_LkO (Id, Qty, Price, A, D1) VALUES ({id}, 1, 1, {a}, #2003-09-29#)";
                    insert.ExecuteNonQuery();
                }
                // A Text result over OLE DB.
                using var text = connection.CreateCommand();
                text.CommandText = "INSERT INTO T_LkTx (Id, Qty, Price, A, D1) VALUES (9, 1, 1, 'hello', #2003-09-29#)";
                try { text.ExecuteNonQuery(); textOverOleDb = "accepted"; }
                catch (System.Data.OleDb.OleDbException ex) { textOverOleDb = ex.Message; }
                output.WriteLine($"  OLE DB inserts into T_LkTx: {textOverOleDb}");
            }

            var read = new Dictionary<string, string>();
            database = Invoke(workspace, "OpenDatabase", path)!;
            foreach (string table in (string[])["T_LkO", .. LikeColumns.Select(c => "T_" + c.Name)])
            {
                object recordset = Invoke(database, "OpenRecordset", $"SELECT Id, {table[2..]} FROM {table} ORDER BY Id", 4)!;
                while (!(bool)GetProperty(recordset, "EOF")!)
                {
                    object fields = GetProperty(recordset, "Fields")!;
                    object Field(string name) => fields.GetType().InvokeMember("Item", BindingFlags.GetProperty, null, fields, [name])!;
                    object id = GetProperty(Field("Id"), "Value")!;
                    string value;
                    try { value = Describe(GetProperty(Field(table[2..]), "Value")); }
                    catch (TargetInvocationException ex) { value = $"error -- {ex.InnerException?.Message.Trim()}"; }
                    output.WriteLine($"  {table} row {id}: DAO reads {value}");
                    read[$"{table} {id}"] = value;
                    Invoke(recordset, "MoveNext");
                }
                Invoke(recordset, "Close");
            }
            Invoke(database, "Close");
            string oleDb = AceScalar(path, "SELECT LkD FROM T_LkD WHERE Id = 1");
            output.WriteLine($"  OLE DB reads T_LkD row 1: {oleDb}");

            Assert.Equal("True (Boolean)", read["T_LkD 1"]);
            Assert.Equal("False (Boolean)", read["T_LkD 2"]);
            Assert.Equal(read["T_LkD 1"], read["T_LkD 3"]);   // LibRed's rows, as DAO's
            Assert.Equal(read["T_LkD 2"], read["T_LkD 4"]);
            Assert.StartsWith("error", oleDb, StringComparison.Ordinal);
            // Over OLE DB a Yes/No result caches Null, and a Text one is refused.
            Assert.Equal(" (DBNull)", read["T_LkO 1"]);
            Assert.Equal(" (DBNull)", read["T_LkO 2"]);
            Assert.Contains("CHECK constraint", textOverOleDb, StringComparison.Ordinal);

            // Every column: LibRed's row as DAO's, a refusal as a refusal.
            var mismatches = new List<string>();
            foreach ((string name, _, _, string expression) in LikeColumns)
                foreach ((int dao, int libred) in ((int, int)[])[(1, 3), (2, 4), (5, 6)])
                {
                    string Value(int id) => refused.Contains($"T_{name} {id}") ? "REFUSED" : read.GetValueOrDefault($"T_{name} {id}", "(missing)");
                    output.WriteLine($"  {name,-6} DAO {Value(dao),-28} LibRed {Value(libred)}");
                    if (Value(dao) == "(missing)") mismatches.Add($"{name} row {dao}: DAO wrote nothing");
                    if (Value(dao) != Value(libred)) mismatches.Add($"{name} [{expression}] row {dao}: DAO {Value(dao)}, LibRed {Value(libred)}");
                }
            Assert.Empty(mismatches);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A Like, and the Boolean it gives, through the paths a calculated column can take it.
    private static readonly (string Name, int Type, int Size, string Expression)[] LikeColumns =
    [
        ("LkD",   DbBoolean, 0, "[A] Like \"h*\""),
        ("LkTx",  DbText,   40, "([A] Like \"h*\") & \"\""),
        ("LkStr", DbText,   40, "Str([A] Like \"h*\")"),
        ("LkIif", DbText,   40, "IIf([A] Like \"h*\",\"y\",\"n\")"),
        ("LkLng", DbLong,    0, "[A] Like \"h*\""),
        ("LkCol", DbText,   40, "[A] Like \"h*\""),
        ("LkBT",  DbText,   40, "IIf(IsNull([A]) Like \"T*\",\"y\",\"n\")"),
        ("LkBM",  DbText,   40, "IIf(IsNull([A]) Like \"-1\",\"y\",\"n\")"),
        ("LkByte", DbByte,   0, "[A] Like \"h*\""),
        ("LkAll", DbText,   40, "([A] Like \"*\") & \"\""),
        ("LkAll2", DbText,  40, "([A] Like \"**\") & \"\""),
        // A character class, a negated one and a range.
        ("LkCls", DbText,   40, "([A] Like \"[gh]*\") & \"\""),
        ("LkNeg", DbText,   40, "([A] Like \"[!h]*\") & \"\""),
        ("LkRng", DbText,   40, "([A] Like \"[a-h]*\") & \"\""),
        // '#' against an Arabic-Indic three ('hello') and an ASCII five ('zz').
        ("LkDig", DbText,   40, "(IIf([A] Like \"h*\",\"٣\",\"5\") Like \"#\") & \"\""),
    ];

    /// <summary>The envelope's leading status for the second (bad-input) row of a probe table.</summary>
    private static uint Status(string path, string table, string column)
    {
        (_, byte[] bad) = StoredEnvelopes(path, table, column);
        return bad.Length >= 4 ? BitConverter.ToUInt32(bad, 0) : 0;
    }

    // Does compact-and-repair clear a cached error? It is the reason LibRed refuses to WRITE one: if the
    // only way out of the state is a compact, then writing it is close to unrecoverable for a caller who
    // cannot run Access. Worth knowing whether that assumption holds.
    [Fact]
    public void Records_whether_compacting_clears_a_cached_error()
    {
        object? engine = CreateDbEngine();
        Assert.SkipWhen(engine is null, "DAO is unavailable in this process; it authors the fixture.");

        string path = TemporaryDatabase.CreatePath("calc-compact-");
        string compacted = path.Replace(".accdb", "-c.accdb", StringComparison.OrdinalIgnoreCase);
        try
        {
            CreateTable(engine!, path, "CvNull", DbDouble, 0, "CDbl([Qty])/3");
            using (var connection = AceTestDatabase.Open(path))
                foreach ((int id, string qty) in ((int, string)[])[(1, "7"), (2, "NULL")])
                {
                    using var insert = connection.CreateCommand();
                    insert.CommandText = $"INSERT INTO T_CvNull (Id, Qty, Price, A, D1) VALUES "
                        + $"({id}, {qty}, 12.5, 'hello', #2003-09-29#)";
                    insert.ExecuteNonQuery();
                }

            output.WriteLine($"  before: status {Status(path, "T_CvNull", "CvNull")}, "
                             + $"ACE reads {AceScalar(path, "SELECT CvNull FROM T_CvNull WHERE Id = 2")}");

            string outcome;
            try { Invoke(engine!, "CompactDatabase", path, compacted); outcome = "ACCEPTED"; }
            catch (TargetInvocationException ex)
            { outcome = $"refused -- {ex.InnerException?.Message.Trim()}"; }
            output.WriteLine($"  compact: {outcome}");

            if (outcome != "ACCEPTED") return;
            uint afterCompact = Status(compacted, "T_CvNull", "CvNull");
            output.WriteLine($"  after : status {afterCompact}, "
                             + $"ACE reads {AceScalar(compacted, "SELECT CvNull FROM T_CvNull WHERE Id = 2")}");
            output.WriteLine($"  rows  : {AceScalar(compacted, "SELECT COUNT(*) FROM T_CvNull")}");

            // Compacting does NOT clear it, and the row survives intact. What clears it is an UPDATE that
            // writes a column the expression READS, forcing a recompute -- which works even though the row
            // cannot be SELECTed, because the update never has to read the calculated column.
            output.WriteLine($"  update: {AceExec(compacted, "UPDATE T_CvNull SET Qty = 9 WHERE Id = 2")}");
            uint afterUpdate = Status(compacted, "T_CvNull", "CvNull");
            output.WriteLine($"  fixed : status {afterUpdate}, "
                             + $"ACE reads {AceScalar(compacted, "SELECT CvNull FROM T_CvNull WHERE Id = 2")}");

            // The reason the write-side refusal earns its divergence: the state is STICKY. A compact leaves
            // it, and the only way out is supplying a value for the very column that was Null.
            Assert.Equal(94u, Status(path, "T_CvNull", "CvNull"));
            Assert.Equal(94u, afterCompact);
            Assert.Equal(0u, afterUpdate);
        }
        finally { TemporaryDatabase.Delete(path); TemporaryDatabase.Delete(compacted); }
    }

    // Where ACE's constant declared lengths come from, or at least whether they ever move. 39 for a value
    // type, 509 for Text whatever size was asked for, 0 for a Memo result -- sampled before, swept here
    // across every type DAO will create, three Text sizes, and an expression long enough to rule out any
    // dependence on the expression itself.
    [Fact]
    public void Records_the_declared_length_of_every_calculated_type()
    {
        object? engine = CreateDbEngine();
        Assert.SkipWhen(engine is null, "DAO is unavailable in this process; it authors the fixture.");

        string path = TemporaryDatabase.CreatePath("calc-lengths-");
        try
        {
            object workspace = Invoke(engine!, "CreateWorkspace", "", "admin", "", UseJet)!;
            object database = Invoke(workspace, "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)!;

            const string longExpression = "[Qty]*2+0+0+0+0+0+0+0+0+0+0+0+0+0+0+0+0+0+0+0+0+0+0+0+0+0+0+0+0+0";
            (string Name, int Type, int Size, string Expression)[] cases =
            [
                ("LBool", DbBoolean, 0, "[Qty]>1"), ("LByte", DbByte, 0, "[Qty]+2"),
                ("LInt", DbInteger, 0, "[Qty]+1"),  ("LLong", DbLong, 0, "[Qty]*2"),
                ("LCur", DbCurrency, 0, "[Price]*2"), ("LSng", DbSingle, 0, "[Qty]/8"),
                ("LDbl", DbDouble, 0, "[Qty]/4"),   ("LDate", DbDate, 0, "[D1]+1"),
                ("LTxt1", DbText, 1, "[A] & \"x\""), ("LTxt60", DbText, 60, "[A] & \"x\""),
                ("LTxt255", DbText, 255, "[A] & \"x\""), ("LMemo", DbMemo, 0, "[A] & \"m\""),
                ("LGuid", 15, 0, "[A] & \"g\""),    ("LBin", 9, 0, "[A] & \"b\""),
                ("LLongExpr", DbLong, 0, longExpression),
            ];
            var made = new List<string>();
            foreach ((string name, int type, int size, string expression) in cases)
            {
                try { AppendCalculatedTable(database, name, type, size, expression); made.Add(name); }
                catch (TargetInvocationException ex)
                { output.WriteLine($"  {name,-10} not created: {ex.InnerException?.Message.Trim()}"); }
            }
            Invoke(database, "Close");

            using var db = JetDatabase.Open(path, JetOpenMode.Read);
            var lengths = new List<int>();
            foreach (string name in made)
            {
                ColumnDef c = db.OpenTable("T_" + name).Definition.FindColumn(name)!;
                output.WriteLine($"  {name,-10} descriptor {c.Type,-9} length {c.Length,-4} "
                                 + $"result {c.CalculatedResultType?.ToString() ?? "-"}");
                lengths.Add(c.Length);
            }

            // Nothing moves them: not the requested Text size, not the expression's length, not the type
            // beyond the four-way split. Binary's 510 is the one the earlier sampling missed, because
            // nothing had ever created a calculated Binary column.
            Assert.All(lengths, l => Assert.Contains(l, (int[])[0, 39, 509, 510]));
            Assert.Equal(509, db.OpenTable("T_LTxt255").Definition.FindColumn("LTxt255")!.Length);
            Assert.Equal(510, db.OpenTable("T_LBin").Definition.FindColumn("LBin")!.Length);
            Assert.Equal(39, db.OpenTable("T_LGuid").Definition.FindColumn("LGuid")!.Length);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // ---- value-matrix parity ------------------------------------------------------------------------
    //
    // Byte-parity elsewhere covers one row of ordinary inputs, and the whitelist is enumerated function by
    // function -- but every function is otherwise trusted on its VBA definition rather than measured against
    // ACE per value. This pushes a matrix of the values that actually break things through BOTH engines and
    // requires them to agree: nulls, the empty string, zero, negatives, a tiny Currency, a non-ASCII
    // character, and the pre-epoch dates whose time fraction runs backwards.
    //
    // ACE writes rows 1-5 and LibRed writes 101-105 from identical inputs; ACE then reads all ten, so the
    // comparison is between ACE's own answer and LibRed's, seen through one reader.
    private static readonly (int Id, object? Qty, object? Price, string? A, DateTime? D1)[] Matrix =
    [
        (1, 7, 12.5m, "hello", new DateTime(2003, 9, 29)),
        (2, 0, 0m, "", new DateTime(1899, 12, 30)),                       // zeros, empty string, the epoch
        (3, -5, -3.25m, "  pad  ", new DateTime(1899, 12, 29, 18, 0, 0)), // negatives, padding, pre-epoch PM
        (4, null, null, null, null),                                       // every input Null
        (5, 3, 0.0001m, "ß", new DateTime(1899, 12, 29, 6, 0, 0)),        // tiny Currency, non-ASCII, pre-epoch AM
    ];

    private static readonly (string Name, int Type, int Size, string Expression)[] MatrixColumns =
    [
        ("PQtyX2",  DbLong,     0, "[Qty]*2"),
        ("PQtyDiv", DbDouble,   0, "[Qty]/4"),
        ("PRound",  DbCurrency, 0, "Round([Price]*3, 2)"),    // the OA double->decimal rounding scar
        ("PAmp",    DbText,    40, "[A] & \"-x\""),           // '&' swallows Null
        ("PPlus",   DbText,    40, "[A] + \"-x\""),           // '+' propagates it
        ("PTrim",   DbText,    40, "Trim([A])"),
        ("PLen",    DbLong,     0, "Len([A])"),               // 0 for empty, Null for Null
        ("PDate",   DbDate,     0, "[D1]+1"),
        ("PYear",   DbLong,     0, "Year([D1])"),
        ("PIif",    DbText,    40, "IIf([Qty]>0, \"pos\", \"non\")"),
        ("PSgn",    DbInteger,  0, "Sgn([Qty])"),
        ("PAbs",    DbCurrency, 0, "Abs([Price])"),
        ("PCDbl",   DbDouble,   0, "CDbl([Qty])/3"),
        ("PStr",    DbText,    40, "Str([Qty])"),
        ("PLeft",   DbText,    40, "Left([A],2)"),
        // A '$' form computes what its plain name does, except that ACE refuses the insert where that would be Null.
        ("PLeftD",  DbText,    40, "Left$([A],2)"),
        ("PRightD", DbText,    40, "Right$([A],2)"),
        ("PMidD",   DbText,    40, "Mid$([A],2,2)"),
        ("PLCaseD", DbText,    40, "LCase$([A])"),
        ("PUCaseD", DbText,    40, "UCase$([A])"),
        ("PTrimD",  DbText,    40, "Trim$([A])"),
        ("PSpaceD", DbText,    40, "Space$(3)"),
        ("PStrD",   DbText,    40, "Str$([Qty])"),
        ("PStringD", DbText,   40, "String$(3,[A])"),
        ("PAndF",   DbBoolean,  0, "[Qty] And False"),        // Null And False is False
        ("POrT",    DbBoolean,  0, "[Qty] Or True"),          // Null Or True is True
        ("PAndCut", DbBoolean,  0, "([Id]<0) And (CDbl([Qty])>0)"),   // whether And short-circuits
        ("PAnd2",   DbLong,     0, "[Qty] And 2"),            // logical or bitwise over numbers
        ("PNot",    DbLong,     0, "Not [Qty]"),
        ("PDiv0",   DbDouble,   0, "[Qty]/0"),
        ("PString", DbText,    40, "String(3,65)"),           // a number is a character code
        ("PChoose", DbText,    40, "Choose(1.6,\"a\",\"b\")"),   // the index is truncated
        ("PCatNull",  DbText,    40, "[A] & [A]"),            // Null & Null
        ("PInNull",   DbBoolean,  0, "[Qty] In (1, Null)"),
        ("PEqTrue",   DbBoolean,  0, "[Qty] = True"),          // compared with -1, not the query's truth test
        ("PNeNull",   DbBoolean,  0, "[Qty] <> Null"),
        ("PMulText",  DbDouble,   0, "[A] * [Qty]"),           // text read as a number beside a Null
        ("PCurDbl",   DbCurrency, 0, "[Price] + [Qty]/32"),    // a Double into a Currency
        ("PCmpText",  DbBoolean,  0, "[A] > 1"),
        ("PNegText",  DbDouble,   0, "-[A]"),
        ("PChooseQ",  DbText,    40, "Choose([Qty],\"a\",\"b\")"),
        ("PStringQ",  DbText,    40, "String(3,[Qty])"),
        ("PIsCat",    DbBoolean,  0, "IsNull([A] & [A])"),     // Null & Null, seen through a Boolean
        ("PIsNullTx", DbText,    40, "IsNull([A]) & \"\""),     // a Boolean written as text
        ("PNegPow",   DbDouble,   0, "-2^2"),                  // a minus written against a number
        ("PNegPowQ",  DbDouble,   0, "-[Qty]^2"),
        ("PNegZeroTx", DbText,   40, "(-[Qty]^2) & \"\""),     // a negative zero written as text
        ("PNegZeroSt", DbText,   40, "Str(-[Qty]^2)"),
        ("PPowPow",   DbDouble,   0, "2^3^2"),                 // how ^ associates
        ("PPowNeg",   DbDouble,   0, "2^-2^2"),
        ("PNegSp",    DbDouble,   0, "- 2^2"),                 // a minus with a space
        ("PNegPt",    DbDouble,   0, "-.5^2"),
        ("PPowPlus",  DbDouble,   0, "2^+3"),                  // a plus against the exponent
        ("PPowPlus2", DbDouble,   0, "2^+3^2"),
        ("PNegZeroCol", DbText,  40, "-[Qty]^2"),              // a negative zero stored as text
        ("PCmpTx",    DbText,    40, "([Qty] > 1) & \"\""),
        ("PIsNullStr", DbText,   40, "Str(IsNull([A]))"),       // a real Boolean through the other text paths
        ("PIsNullLen", DbLong,    0, "Len(IsNull([A]))"),
        ("PIsNullIif", DbText,   40, "IIf([Qty]>0, IsNull([A]), IsNull([D1])) & \"\""),
        ("PIsNullPl",  DbText,   40, "IsNull([A]) + \"x\""),
        ("PIsNullEqT", DbBoolean, 0, "IsNull([A]) = \"True\""),
        ("PIsNullEqM", DbBoolean, 0, "IsNull([A]) = \"-1\""),
        ("PIsNullGtE", DbBoolean, 0, "IsNull([A]) > \"\""),
        ("PIsNullEqF", DbBoolean, 0, "IsNull([A]) = \"False\""),
        ("PIsNullMul", DbLong,    0, "IsNull([A]) * 2"),
        ("PIsNullRnd", DbDouble,  0, "Round(IsNull([A]))"),
        ("PIsNullNot", DbText,   40, "(Not IsNull([A])) & \"\""),
        // Every other path a real Boolean (IsNull, IsEmpty) can take in a calculated column; a Like's are in
        // Computes_a_like_as_ace_does_through_dao, since OLE DB neither writes nor reads a calculated Like.
        ("PBUcase",  DbText,    40, "UCase(IsNull([A]))"),
        ("PBLcase",  DbText,    40, "LCase(IsNull([A]))"),
        ("PBTrim",   DbText,    40, "Trim(IsNull([A]))"),
        ("PBLeft",   DbText,    40, "Left(IsNull([A]),2)"),
        ("PBRight",  DbText,    40, "Right(IsNull([A]),2)"),
        ("PBMid",    DbText,    40, "Mid(IsNull([A]),2,2)"),
        ("PBInstr",  DbLong,     0, "InStr(1,IsNull([A]),\"e\")"),
        ("PBInstr2", DbLong,     0, "InStr(1,\"x-1Truex\",IsNull([A]))"),
        ("PBAsc",    DbLong,     0, "Asc(IsNull([A]))"),
        ("PBString", DbText,    40, "String(2,IsNull([A]))"),
        ("PBTxt",    DbText,    40, "IsNull([A])"),
        ("PBMemo",   DbMemo,     0, "IsNull([A])"),
        ("PBCat2",   DbText,    40, "IsNull([A]) & IsNull([A])"),
        ("PBPlus1",  DbText,    40, "(IsNull([A])+1) & \"\""),
        ("PBMinus",  DbText,    40, "(IsNull([A])-1) & \"\""),
        ("PBDiv",    DbText,    40, "(IsNull([A])/2) & \"\""),
        ("PBPow",    DbText,    40, "(IsNull([A])^2) & \"\""),
        ("PBNeg",    DbText,    40, "(-IsNull([A])) & \"\""),
        ("PBBB",     DbText,    40, "(IsNull([A])+IsNull([A])) & \"\""),
        ("PBPlusT",  DbText,    40, "IsNull([A]) + \"1\""),
        ("PBAbs",    DbText,    40, "Abs(IsNull([A])) & \"\""),
        ("PBSgn",    DbText,    40, "Sgn(IsNull([A])) & \"\""),
        ("PBInt",    DbText,    40, "Int(IsNull([A])) & \"\""),
        ("PBFix",    DbText,    40, "Fix(IsNull([A])) & \"\""),
        ("PBCdbl",   DbText,    40, "CDbl(IsNull([A])) & \"\""),
        ("PBRndTx",  DbText,    40, "Round(IsNull([A])) & \"\""),
        ("PBDate",   DbDate,     0, "[D1]+IsNull([A])"),
        ("PBAndT",   DbText,    40, "(IsNull([A]) And True) & \"\""),
        ("PBOrF",    DbText,    40, "(IsNull([A]) Or False) & \"\""),
        ("PBAnd3",   DbText,    40, "(IsNull([A]) And 3) & \"\""),
        ("PBEqTrue", DbBoolean,  0, "IsNull([A]) = True"),
        ("PBEqM1",   DbBoolean,  0, "IsNull([A]) = -1"),
        ("PBLt0",    DbBoolean,  0, "IsNull([A]) < 0"),
        ("PBEqCmp",  DbBoolean,  0, "IsNull([A]) = ([Qty] > 3)"),
        ("PBEqB",    DbBoolean,  0, "IsNull([A]) = IsNull([D1])"),
        ("PBIn",     DbBoolean,  0, "IsNull([A]) In (-1)"),
        ("PBInTx",   DbBoolean,  0, "IsNull([A]) In (\"-1\")"),
        ("PBColCmp", DbBoolean,  0, "[A] > IsNull([D1])"),
        ("PBIifC",   DbText,    40, "IIf(IsNull([A]),\"y\",\"n\")"),
        ("PBChoose", DbText,    40, "Choose(1,IsNull([A])) & \"\""),
        ("PBIifMix", DbText,    40, "IIf([Qty]>0, IsNull([A]), 5) & \"\""),
        ("PBLng",    DbLong,     0, "IsNull([A])"),
        ("PBDbl",    DbDouble,   0, "IsNull([A])"),
        ("PBByte",   DbByte,     0, "IsNull([A])"),
        ("PByteM1",  DbByte,     0, "[Qty]*0-1"),               // whether 255 is the Boolean's or any -1's
        ("PByteCmp", DbByte,     0, "[Qty] > 1"),
        ("PByteNot", DbByte,     0, "Not IsNull([A])"),
        ("PBInt16",  DbInteger,  0, "IsNull([A])"),
        ("PBCur",    DbCurrency, 0, "IsNull([A])"),
        ("PBDate2",  DbDate,     0, "IsNull([A])"),
        ("PBBool",   DbBoolean,  0, "IsNull([A])"),
        ("PBEmpty",  DbText,    40, "IsEmpty([A]) & \"\""),
        ("PBEmptyS", DbText,    40, "Str(IsEmpty([A]))"),
        // A stored Yes/No column (True where Qty > 0): whether it is a real Boolean too.
        ("PYnTx",    DbText,    40, "[YN] & \"\""),
        ("PYnStr",   DbText,    40, "Str([YN])"),
        ("PYnLen",   DbLong,     0, "Len([YN])"),
        ("PYnUc",    DbText,    40, "UCase([YN])"),
        ("PYnAsc",   DbLong,     0, "Asc([YN])"),
        ("PYnEqM",   DbBoolean,  0, "[YN] = \"-1\""),
        ("PYnTxt",   DbText,    40, "[YN]"),
        ("PYnByte",  DbByte,     0, "[YN]"),
        ("PYnNeg",   DbText,    40, "(-[YN]) & \"\""),
        ("PYnIif",   DbText,    40, "IIf([YN],\"y\",\"n\")"),
        ("PYnCmp",   DbText,    40, "([YN] = True) & \"\""),
        ("PTextNull", DbDouble,   0, "\"abc\" * [Qty]"),       // text read before a Null propagates
        ("PNeFalse",  DbBoolean,  0, "[A] <> False"),
        ("PCurDiv",   DbDouble,   0, "[Price]/3"),
        ("PCurSq",    DbCurrency, 0, "[Price]*[Price]*10000"),
        ("PCurX2",    DbCurrency, 0, "[Price]*2"),
        ("PCurLit",   DbCurrency, 0, "[Price]+1.00005"),
        ("PCurRound", DbCurrency, 0, "Round([Price],2) + [Qty]/32"),
        ("PCurRoundD", DbDouble,  0, "Round([Price],2) + [Qty]/32"),  // whether Round keeps the Currency
        ("PQtyBig",   DbDouble,   0, "[Qty]*1000000000"),      // whole numbers past a Long
        ("PCurDec",   DbDouble,   0, "[Price]*1.11"),          // a written decimal beside a Currency
        ("PDblDec",   DbDouble,   0, "([Qty]/32)*1.11"),       // beside a Double
        ("PPowNegCol", DbDouble,  0, "2^-[Qty]^2"),
        ("PSpMinus",  DbBoolean,  0, "[A] > - 1"),             // a spaced minus beside a text column
        ("PAtMinus",  DbBoolean,  0, "[A] > -1"),
        ("POrCut",    DbBoolean,  0, "([Id]>0) Or (CDbl([Qty])>0)"),   // whether Or short-circuits
        ("PInTxt",    DbBoolean,  0, "[A] In ([Qty]+0)"),       // a text column In a computed number
        ("PDecInt",   DbInteger,  0, "0.5000000000000000000000000001+[Qty]*0"),   // a Decimal just past a half, stored
        ("PDecLng",   DbLong,     0, "2.5000000000000000000000000001+[Qty]*0"),
        ("PTxtEq",    DbBoolean,  0, "[A] = [Qty]+0"),
        ("PNumTxtEq", DbBoolean,  0, "[Qty]+0 = [Qty] & \".0\""),   // a computed number beside computed text
        ("PNumTxtGt", DbBoolean,  0, "[Qty]+10 > \"9\""),           // beside written text: "17" < "9"
        ("PNumTxtLt", DbBoolean,  0, "[Qty]+0 < \"05\""),
        ("PIifTxtEq", DbBoolean,  0, "IIf([Qty]>=0,[Qty],0) = [Qty] & \".0\""),   // whether an IIf is taken as a column
        ("PColTxtEq", DbBoolean,  0, "[Qty] = [Qty] & \".0\""),                  // a bare column beside computed text
        ("PIifLitTx", DbBoolean,  0, "IIf([Qty]>=0,0,1) = \"0.0\""),              // an IIf returning a written number
        ("PIifSumTx", DbBoolean,  0, "IIf([Qty]>=0,[Qty]+0,0) = [Qty] & \".0\""), // an IIf returning arithmetic
        ("PIifColWr", DbBoolean,  0, "IIf([Qty]>=0,[Qty],0) = \"7.0\""),          // an IIf returning the column, written text
        ("PColColTx", DbBoolean,  0, "[A] = [Qty]"),                            // a number column beside a text column
        ("PCurEqTxt", DbBoolean,  0, "[Price] = Left(\"1.00005\",7)"),
        // A number written with a leading point.
        ("PLeadPt",   DbDouble,   0, ".5*[Qty]"),
        ("PLeadPtE",  DbDouble,   0, ".5e2+[Qty]"),
        ("PLeadNeg",  DbDouble,   0, "-.5+[Qty]"),
        ("PLeadExp",  DbDouble,   0, ".5E-1*[Qty]"),
        // Text beside a Null: each text, each operator, and text past a Double.
        ("PTxNSub",   DbDouble,   0, "\"abc\" - [Qty]"),
        ("PTxNDiv",   DbDouble,   0, "\"abc\" / [Qty]"),
        ("PTxNAdd",   DbDouble,   0, "\"abc\" + [Qty]"),
        ("PTxNEmpty", DbDouble,   0, "\"\" * [Qty]"),
        ("PTxNSpace", DbDouble,   0, "\" \" * [Qty]"),
        ("PTxNDate",  DbDouble,   0, "\"1/1/2020\" * [Qty]"),
        ("PTxNBig",   DbDouble,   0, "\"1e400\" * [Qty]"),
        // A unary plus gives its operand's value, but computed rather than written.
        ("PPosTx",    DbBoolean,  0, "+\"7.0\" = 7"),
        ("PPosNum",   DbBoolean,  0, "\"7.0\" = +7"),
        ("PPosNumE",  DbBoolean,  0, "+7 = \"7\""),
        ("PPosColTx", DbBoolean,  0, "+[Qty] = \"7\""),
        ("PPosColA",  DbBoolean,  0, "[A] > +1"),
        ("PPosFalse", DbBoolean,  0, "[A] <> +False"),
        ("PPosQty",   DbLong,     0, "+[Qty]"),
        ("PPosPrice", DbDouble,   0, "+[Price] + [Qty]/32"),   // still a Currency
        ("PPosA",     DbText,    40, "+[A]"),
        ("PPosBool",  DbText,    40, "+IsNull([A])"),
        ("PPosBoolX", DbText,    40, "+IsNull([A]) & \"x\""),
        ("PPosDate",  DbDate,     0, "+[D1]"),
    ];

    [Fact]
    public void Computes_the_same_values_as_ace_across_the_matrix()
    {
        object? engine = CreateDbEngine();
        Assert.SkipWhen(engine is null, "DAO is unavailable in this process; it authors the fixture.");

        string path = TemporaryDatabase.CreatePath("calc-matrix-");
        try
        {
            object workspace = Invoke(engine!, "CreateWorkspace", "", "admin", "", UseJet)!;
            object database = Invoke(workspace, "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)!;
            var created = new List<(string Name, string Expression)>();
            foreach ((string name, int type, int size, string expression) in MatrixColumns)
            {
                try { AppendCalculatedTable(database, name, type, size, expression); created.Add((name, expression)); }
                catch (TargetInvocationException ex)
                {
                    output.WriteLine($"  {name,-8} not authored: {ex.InnerException?.Message.Trim()}");
                }
            }
            Invoke(database, "Close");
            Assert.NotEmpty(created);

            var mismatches = new List<string>();
            var olderThan365 = new Lazy<bool>(() => !AceTestDatabase.EnforcesBacktickCheck(TestDatabases.NorthwindAccdb));
            var aceCannotReadItself = new List<string>();
            var aceRefusesItself = new List<string>();
            foreach ((string name, string expression) in created)
            {
                string table = "T_" + name;
                // A Text or Memo result whose expression raises an error is refused by ACE itself ("Error evaluating
                // CHECK constraint"), rather than cached: that row is ACE's refusal, which LibRed must make too.
                var aceRefused = new HashSet<int>();
                using (var connection = AceTestDatabase.Open(path))
                    foreach (var row in Matrix)
                    {
                        using var insert = connection.CreateCommand();
                        insert.CommandText = $"INSERT INTO {table} (Id, Qty, Price, A, D1, YN) VALUES "
                            + $"({row.Id}, {Literal(row.Qty)}, {Literal(row.Price)}, {Literal(row.A)}, {Literal(row.D1)}, {row.Qty is int and > 0})";
                        try { insert.ExecuteNonQuery(); }
                        catch (System.Data.OleDb.OleDbException ex) when (ex.Message.Contains("CHECK constraint", StringComparison.Ordinal))
                        {
                            aceRefused.Add(row.Id);
                        }
                    }

                var refused = new HashSet<int>();
                using (var db = JetDatabase.Open(path, JetOpenMode.Default))
                {
                    Table t = db.OpenTable(table);
                    foreach (var row in Matrix)
                    {
                        var values = new object?[t.Definition.Columns.Count];
                        values[t.Definition.FindColumn("Id")!.Index] = row.Id + 100;
                        values[t.Definition.FindColumn("Qty")!.Index] = row.Qty;
                        values[t.Definition.FindColumn("Price")!.Index] = row.Price;
                        values[t.Definition.FindColumn("A")!.Index] = row.A;
                        values[t.Definition.FindColumn("D1")!.Index] = row.D1;
                        values[t.Definition.FindColumn("YN")!.Index] = row.Qty is int and > 0;
                        // LibRed refuses a row whose calculated value would be a cached ERROR rather than a
                        // value -- see the CDbl-over-Null note below. ACE accepts such a row and writes the
                        // unreadable state, so a refusal here is the divergence, not a failure.
                        try { t.Insert(values); }
                        catch (LibRed.Storage.Calculated.CalculatedExpressionException) { refused.Add(row.Id); }
                    }
                }

                // Read row by row and record a failure as a value: a row ACE cannot read is itself a result,
                // and which SIDE it lands on is the whole point -- ACE's own row failing means the expression
                // is at fault, only LibRed's failing means the bytes are.
                Dictionary<int, string> byId = [];
                using (var connection = AceTestDatabase.Open(path))
                    foreach (int id in Matrix.SelectMany(r => (int[])[r.Id, r.Id + 100]))
                    {
                        using var select = connection.CreateCommand();
                        select.CommandText = $"SELECT [{name}] FROM [{table}] WHERE Id = {id}";
                        try
                        {
                            using var reader = select.ExecuteReader();
                            byId[id] = reader.Read()
                                ? reader.IsDBNull(0) ? "(null)" : Describe(reader.GetValue(0))
                                : "(missing)";
                        }
                        catch (Exception ex) { byId[id] = $"UNREADABLE: {ex.Message.Split('.')[0]}"; }
                    }

                foreach (var row in Matrix)
                {
                    string ace = aceRefused.Contains(row.Id) ? "REFUSED" : byId.GetValueOrDefault(row.Id, "(missing)");
                    string libred = byId.GetValueOrDefault(row.Id + 100, "(missing)");
                    output.WriteLine($"  {name,-8} row {row.Id}  ACE {ace,-28} LibRed {libred}");

                    if (ace == "REFUSED")
                    {
                        aceRefusesItself.Add($"{name} row {row.Id}");
                        if (!refused.Contains(row.Id)) mismatches.Add($"{name} [{expression}] row {row.Id}: ACE refuses it, LibRed wrote {libred}");
                        continue;
                    }
                    if (ace.StartsWith("UNREADABLE", StringComparison.Ordinal))
                    {
                        aceCannotReadItself.Add($"{name} row {row.Id}");
                        // LibRed must not merely disagree here — it must have declined to write the row at
                        // all, which is the whole point of the divergence.
                        if (!refused.Contains(row.Id)) mismatches.Add($"{name} [{expression}] row {row.Id}: ACE caches an error, LibRed wrote {libred}");
                        continue;
                    }
                    // Nothing else may be refused.
                    if (refused.Contains(row.Id)) mismatches.Add($"{name} [{expression}] row {row.Id}: ACE {ace}, LibRed refused it");
                    // LibRed writes a negative zero as Microsoft 365 does, "-0", where ACE 2010 writes "0" (Str " 0"); only
                    // an engine older than Microsoft 365, which a backtick CHECK tells apart, may differ there.
                    bool negativeZero = name.StartsWith("PNegZero", StringComparison.Ordinal) && olderThan365.Value
                        && ace is "\"0\"" or "\" 0\"" && libred == "\"-0\"";
                    if (ace != libred && !negativeZero) mismatches.Add($"{name} [{expression}] row {row.Id}: ACE {ace}, LibRed {libred}");
                }
            }

            Assert.Empty(mismatches);

            // A deliberate LibRed divergence, not an ACE defect. The VBA conversions do NOT propagate Null,
            // they raise on it, so CDbl(Null) is an error rather than a Null result -- and CDbl is the only
            // conversion a calculated column may contain. ACE accepts the row and caches the error, after
            // which its own reader refuses that row and only a compact-and-repair clears it. LibRed refuses
            // the INSERT instead, so the unreadable state never reaches the file. Pinned exactly, so a NEW
            // unreadable case shows up rather than being absorbed into this one. A division by zero is the same:
            // ACE caches the error for every row with a value, 0/0 included, and a Null over 0 is Null. So are text that
            // is not a number read as one (PMulText, PNegText, PTextNull), text compared with a number or False
            // (PCmpText, PNeFalse), a written number beside written text (PIifLitTx, and PIifColWr where its IIf takes
            // the written arm), and a -1 that is not a VBA Boolean stored in a Byte (PByteM1, PByteCmp, PByteNot,
            // PYnByte).
            Assert.Equal([
                "PCDbl row 4", "PDiv0 row 1", "PDiv0 row 2", "PDiv0 row 3", "PDiv0 row 5",
                "PMulText row 1", "PMulText row 2", "PMulText row 3", "PMulText row 5",
                "PCmpText row 1", "PCmpText row 2", "PCmpText row 3", "PCmpText row 5",
                "PNegText row 1", "PNegText row 2", "PNegText row 3", "PNegText row 5",
                "PByteM1 row 1", "PByteM1 row 2", "PByteM1 row 3", "PByteM1 row 5", "PByteCmp row 1", "PByteCmp row 5",
                "PByteNot row 1", "PByteNot row 2", "PByteNot row 3", "PByteNot row 5", "PYnByte row 1", "PYnByte row 5",
                "PTextNull row 1", "PTextNull row 2", "PTextNull row 3", "PTextNull row 4", "PTextNull row 5",
                "PNeFalse row 1", "PNeFalse row 2", "PNeFalse row 3", "PNeFalse row 5",
                "PAtMinus row 1", "PAtMinus row 2", "PAtMinus row 3", "PAtMinus row 5",
                "PIifLitTx row 1", "PIifLitTx row 2", "PIifLitTx row 3", "PIifLitTx row 4", "PIifLitTx row 5",
                "PIifColWr row 3", "PIifColWr row 4",
                // Text that is not a number beside a number or a Null, under -, / and *: an error on every row, the Null
                // row too; under + the Null row is Null.
                "PTxNSub row 1", "PTxNSub row 2", "PTxNSub row 3", "PTxNSub row 4", "PTxNSub row 5",
                "PTxNDiv row 1", "PTxNDiv row 2", "PTxNDiv row 3", "PTxNDiv row 4", "PTxNDiv row 5",
                "PTxNAdd row 1", "PTxNAdd row 2", "PTxNAdd row 3", "PTxNAdd row 5",
                "PTxNEmpty row 1", "PTxNEmpty row 2", "PTxNEmpty row 3", "PTxNEmpty row 4", "PTxNEmpty row 5",
                "PTxNSpace row 1", "PTxNSpace row 2", "PTxNSpace row 3", "PTxNSpace row 4", "PTxNSpace row 5",
                "PTxNDate row 1", "PTxNDate row 2", "PTxNDate row 3", "PTxNDate row 4", "PTxNDate row 5",
                "PTxNBig row 1", "PTxNBig row 2", "PTxNBig row 3", "PTxNBig row 4", "PTxNBig row 5",
            ], aceCannotReadItself);
            // What ACE refuses to write, a Text result whose expression raises an error, pinned the same way: a '$' form
            // over Null, String$ of the empty string, Choose past its arms over Null, and a Boolean plus text that is not
            // a number.
            Assert.Equal([
                "PLeftD row 4", "PRightD row 4", "PMidD row 4", "PLCaseD row 4", "PUCaseD row 4", "PTrimD row 4",
                "PStrD row 4", "PStringD row 2", "PStringD row 4",
                "PChooseQ row 4",
                "PIsNullPl row 1", "PIsNullPl row 2", "PIsNullPl row 3", "PIsNullPl row 4", "PIsNullPl row 5",
            ], aceRefusesItself);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // InStr in a calculated column searches as it does in a query: by ACE's own case table rather than the
    // collation, spelling out the letters its locale ID does — the DATABASE's when the compare argument is left
    // out, which is why each collation gets its own file — and with a Null compare argument a type mismatch.
    // [Qty] is the compare argument of the last column, so each row asks under a different one.
    private static readonly (int Id, int? Qty, string? A)[] SearchRows =
    [
        (1, 0, "ß"), (2, 1, "aßb"), (3, 1033, "þ"), (4, 1041, "ßß"), (5, 3079, "æß"), (6, 1055, "þß"),
        (7, 2, "s"), (8, 2, ""), (9, null, "s"), (10, null, null), (11, 1, null), (12, 1, "ab "), (13, 1, "Æ"),
    ];

    private static readonly (string Name, string Expression)[] SearchColumns =
    [
        ("Sss", "InStr(1,[A],\"ss\")"), ("Ss", "InStr(1,[A],\"s\")"), ("Sth", "InStr(1,[A],\"TH\")"),
        ("Sae", "InStr(1,[A],\"e\")"), ("Ssp", "InStr(1,[A],\"ab  \")"), ("S2", "InStr(2,[A],\"s\")"),
        ("Sss1", "InStr(1,[A],\"ss\",1)"), ("Sss0", "InStr(1,[A],\"ss\",0)"), ("Sss1041", "InStr(1,[A],\"ss\",1041)"),
        ("Ssz3079", "InStr(1,[A],\"sz\",3079)"), ("Slit", "InStr(1,\"ß\",\"ss\")"), ("SQty", "InStr(1,[A],\"s\",[Qty])"),
        ("SQtyEmpty", "InStr(1,[A],\"\",[Qty])"), ("SStartQty", "InStr([Qty],[A],\"s\",[Qty])"),
    ];

    [Theory]
    [InlineData(CollatingOrder.General, 0)]
    [InlineData(CollatingOrder.Japanese, 0)]
    [InlineData(CollatingOrder.NorwegianDanish, 0)]
    [InlineData(CollatingOrder.German, 1)]                // German phone book
    [InlineData(CollatingOrder.Hungarian, 1)]             // Hungarian technical: 0x1040E
    [InlineData(CollatingOrder.Georgian, 1)]              // Georgian modern: 0x10437
    [InlineData(CollatingOrder.GermanLuxembourg, 0)]      // spells nothing out in InStr
    [InlineData(CollatingOrder.ArabicNeutral, 0)]         // locale ID 1: the user's locale
    [InlineData(CollatingOrder.BulgarianNeutral, 0)]      // locale ID 2: InStr without a compare argument is refused
    public void InStr_searches_as_ace_searches_it(CollatingOrder order, byte sortId)
    {
        object? engine = CreateDbEngine();
        Assert.SkipWhen(engine is null, "DAO is unavailable in this process; it authors the fixture.");

        string path = TemporaryDatabase.CreatePath("calc-instr-");
        try
        {
            JetDatabase.Create(path, collation: new Collation(order, 0, sortId));
            object workspace = Invoke(engine!, "CreateWorkspace", "", "admin", "", UseJet)!;
            object database = Invoke(workspace, "OpenDatabase", path)!;
            foreach ((string name, string expression) in SearchColumns)
                AppendCalculatedTable(database, name, DbLong, 0, expression);
            Invoke(database, "Close");

            var mismatches = new List<string>();
            int unreadable = 0;
            foreach ((string name, string expression) in SearchColumns)
            {
                string table = "T_" + name;
                using (var connection = AceTestDatabase.Open(path))
                    foreach (var row in SearchRows)
                    {
                        using var insert = connection.CreateCommand();
                        insert.CommandText = $"INSERT INTO {table} (Id, Qty, A) VALUES ({row.Id}, {Literal(row.Qty)}, {Literal(row.A)})";
                        insert.ExecuteNonQuery();
                    }

                var refused = new HashSet<int>();
                using (var db = JetDatabase.Open(path, JetOpenMode.Default))
                {
                    Table t = db.OpenTable(table);
                    foreach (var row in SearchRows)
                    {
                        var values = new object?[t.Definition.Columns.Count];
                        values[t.Definition.FindColumn("Id")!.Index] = row.Id + 100;
                        values[t.Definition.FindColumn("Qty")!.Index] = row.Qty;
                        values[t.Definition.FindColumn("A")!.Index] = row.A;
                        // Where ACE caches an error, LibRed refuses the row (see the matrix test).
                        try { t.Insert(values); }
                        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { refused.Add(row.Id); }
                    }
                }

                using (var connection = AceTestDatabase.Open(path))
                    foreach (var row in SearchRows)
                    {
                        string ace = Read(connection, row.Id), libred = Read(connection, row.Id + 100);
                        output.WriteLine($"  {name,-9} row {row.Id,2}  ACE {ace,-12} LibRed {libred}");
                        if (ace == "UNREADABLE")
                        {
                            unreadable++;
                            if (!refused.Contains(row.Id)) mismatches.Add($"{expression} row {row.Id}: ACE cached an error, LibRed wrote {libred}");
                        }
                        else if (ace != libred)
                            mismatches.Add($"{expression} row {row.Id}: ACE {ace}, LibRed {libred}");

                        string Read(System.Data.Common.DbConnection c, int id)
                        {
                            using var select = c.CreateCommand();
                            select.CommandText = $"SELECT [{name}] FROM [{table}] WHERE Id = {id}";
                            try
                            {
                                using var reader = select.ExecuteReader();
                                return !reader.Read() ? "(missing)" : reader.IsDBNull(0) ? "(null)" : Describe(reader.GetValue(0));
                            }
                            catch (System.Data.Common.DbException) { return "UNREADABLE"; }
                        }
                    }
            }

            // Each row ACE cannot read is one LibRed refused, and every other row reads the same (both checked above,
            // row by row). The instrument is measuring: some rows — a Null or a non-comparison compare argument —
            // cache an error in every database.
            Assert.Empty(mismatches);
            Assert.True(unreadable > 0, "ACE cached no error at all — the instrument is not measuring");
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    /// <summary>An Access SQL literal for a matrix value, so ACE is seeded with exactly what LibRed is.</summary>
    private static string Literal(object? value) => value switch
    {
        null => "NULL",
        string s => $"'{s.Replace("'", "''", StringComparison.Ordinal)}'",
        DateTime d => $"#{d:yyyy-MM-dd HH:mm:ss}#",
        decimal m => m.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!,
    };

    // Why InStr and CDec fail as a SYNTAX error rather than the policy refusal every other rejected function
    // gets. The standing guess was that the calculated-column parser does not know those names at all -- but
    // InStr in its four-argument form IS accepted, so it must know that one. The discriminator is whether a
    // KNOWN function called with the wrong arity produces the same message as an unknown name: if it does,
    // "syntax error" says nothing about the name, and our grammar should not treat the two differently.
    [Fact]
    public void Records_how_ace_distinguishes_a_syntax_error_from_a_policy_refusal()
    {
        object? engine = CreateDbEngine();
        Assert.SkipWhen(engine is null, "DAO is unavailable in this process; it authors the fixture.");

        string path = TemporaryDatabase.CreatePath("calc-syntax-");
        try
        {
            object workspace = Invoke(engine!, "CreateWorkspace", "", "admin", "", UseJet)!;
            object database = Invoke(workspace, "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)!;

            var accepted = new List<string>();
            Dictionary<string, string> outcomes = [];
            foreach ((string name, string expression) in ((string, string)[])
            [
                ("i2",      "InStr([A],\"a\")"),          // known short: reported as a syntax error
                ("i3",      "InStr(1,[A],\"a\")"),
                ("i3alt",   "InStr([A],\"a\",1)"),
                ("i4",      "InStr(1,[A],\"a\",0)"),      // known accepted
                // With 'H' against "hello" the compare mode is visible: binary gives 0, text gives 1.
                ("i3case",  "InStr(1,[A],\"H\")"),
                ("i4case0", "InStr(1,[A],\"H\",0)"),
                ("i4case1", "InStr(1,[A],\"H\",1)"),
                ("cdec",    "CDec([Qty])"),
                ("unknown", "NotAFunction([Qty])"),        // a name nothing could know
                ("policy",  "CInt([Qty])"),                // known, refused by policy
                ("toomany", "Abs([Qty],2)"),               // whitelisted name, wrong arity
                ("toofew",  "Abs()"),
                ("control", "Abs([Qty])"),                 // whitelisted name, right arity
                // Does the EXPRESSION service accept SQL's backtick identifier quoting? It is not the SQL
                // parser, so it may only know [brackets] -- and that decides whether LibRed can store a
                // backtick expression verbatim or must rewrite it.
                ("backtick", "`Qty`*2"),
                // A digit other than ASCII's, an Arabic-Indic three, where a number literal would be.
                ("digit",   "[Qty]*٣"),
                // Abs spelt with a long s, which ACE's case table keeps apart from s.
                ("longs",   "Abſ([Qty])"),
            ])
            {
                string outcome;
                try { AppendCalculatedTable(database, name, DbLong, 0, expression); outcome = "ACCEPTED"; }
                catch (TargetInvocationException ex)
                { outcome = ex.InnerException?.Message.Trim() ?? ex.Message.Trim(); }
                output.WriteLine($"  {name,-8} {expression,-22} -> {outcome}");
                if (outcome == "ACCEPTED") accepted.Add(name);
                outcomes[name] = outcome;
            }

            Invoke(database, "Close");

            // The discriminator. An UNKNOWN name gets the policy refusal, while a WHITELISTED name called
            // with the wrong number of arguments gets "Syntax error in expression" -- so a syntax error says
            // nothing about whether ACE knows the function, which is the reverse of the obvious reading.
            Assert.Contains("cannot be used", outcomes["unknown"], StringComparison.Ordinal);
            Assert.Contains("cannot be used", outcomes["policy"], StringComparison.Ordinal);
            Assert.Contains("Syntax error", outcomes["toomany"], StringComparison.Ordinal);
            Assert.Contains("Syntax error", outcomes["toofew"], StringComparison.Ordinal);
            Assert.Contains("Syntax error", outcomes["i2"], StringComparison.Ordinal);   // InStr with two
            Assert.Contains("Syntax error", outcomes["cdec"], StringComparison.Ordinal);
            Assert.Contains("Syntax error", outcomes["digit"], StringComparison.Ordinal); // no digit but ASCII's
            Assert.Contains("cannot be used", outcomes["longs"], StringComparison.Ordinal); // Abſ is no Abs
            Assert.Equal("ACCEPTED", outcomes["i3"]);                                     // ...but three is fine
            Assert.Equal("ACCEPTED", outcomes["i4"]);

            // Design-time acceptance has repeatedly not meant usable here -- the '$' variants and an index on
            // a calculated column are both accepted and then reject every insert -- so ask what each accepted
            // form actually DOES with a row before treating it as a shape LibRed must support.
            Dictionary<string, string> values = [];
            foreach (string name in accepted)
            {
                string insert = AceExec(path,
                    $"INSERT INTO T_{name} (Id, Qty, Price, A, D1) VALUES (1, 7, 12.5, 'hello', #2003-09-29#)");
                values[name] = insert == "ACCEPTED" ? AceScalar(path, $"SELECT [{name}] FROM T_{name}") : "-";
                output.WriteLine($"    {name,-8} insert: {insert,-12} value: {values[name]}");
            }

            // Three-argument InStr is genuinely usable, not merely accepted, and its omitted compare defaults
            // to case-INSENSITIVE -- 'H' finds "hello" at 1, while an explicit 0 does not find it at all.
            Assert.Equal("0", values["i3"]);
            Assert.Equal("1", values["i3case"]);
            Assert.Equal("0", values["i4case0"]);
            Assert.Equal("1", values["i4case1"]);

            // The other three-argument shape is the familiar trap: accepted at design time, and then its
            // cached value cannot be read, because 'start' got a non-numeric. Same family as the '$' variants
            // and an index on a calculated column.
            Assert.StartsWith("error", values["i3alt"], StringComparison.Ordinal);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // Is backtick quoting rejected by the EXPRESSION SERVICE generally, or only in a calculated column? ACE's
    // SQL parser accepts backticks everywhere -- EF Core's Jet provider quotes every identifier that way --
    // so if a CHECK constraint (also stored as expression text in LvProp, also evaluated by the service)
    // rejects them too, the difference is the service's lexer rather than anything calculated-specific.
    [Fact]
    public void Records_whether_the_expression_service_knows_backtick_quoting()
    {
        string path = TemporaryDatabase.CreatePath("calc-tick-");
        try
        {
            JetDatabase.Create(path);
            using (var connection = AceTestDatabase.Open(path))
            {
                Execute(connection, "CREATE TABLE T (Id LONG, Qty LONG)");
                Execute(connection, "INSERT INTO T (Id, Qty) VALUES (1, 5)");

                // Query context: the SQL parser, which does know backticks.
                using var select = connection.CreateCommand();
                select.CommandText = "SELECT `Qty` FROM `T` WHERE `Qty` > 1";
                output.WriteLine($"  query  : {select.ExecuteScalar()}");
            }

            // Expression-service context: a CHECK constraint over the same identifier.
            output.WriteLine($"  check `` : {AceExec(path, "ALTER TABLE T ADD CONSTRAINT ck CHECK (`Qty` > 0)")}");
            output.WriteLine($"  check [] : {AceExec(path, "ALTER TABLE T ADD CONSTRAINT ck2 CHECK ([Qty] > 0)")}");
            output.WriteLine($"  insert   : {AceExec(path, "INSERT INTO T (Id, Qty) VALUES (2, 7)")}");
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    private static void Execute(System.Data.Common.DbConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    // ---- ALTER probes -------------------------------------------------------------------------------
    //
    // Three things decide what LibRed's ALTER paths have to do, and none is guessable:
    //   1. renaming a column a calculated expression READS -- does ACE rewrite the stored expression text,
    //      or does it leave a dangling reference?
    //   2. changing the expression on a table that already has rows -- are the cached values recomputed at
    //      once, or left stale until something touches each row?
    //   3. can the result type be changed at all, and can an ordinary column become calculated?
    [Fact]
    public void Records_what_ace_does_when_a_calculated_column_is_altered()
    {
        object? engine = CreateDbEngine();
        Assert.SkipWhen(engine is null, "DAO is unavailable in this process; it authors the fixture.");

        string path = TemporaryDatabase.CreatePath("calc-alter-");
        try
        {
            CreateTable(engine!, path, "CLong", DbLong, 0, "[Qty]*2");
            using (var connection = AceTestDatabase.Open(path))
            {
                using var insert = connection.CreateCommand();
                insert.CommandText =
                    "INSERT INTO T_CLong (Id, Qty, Price, A, D1) VALUES (1, 7, 12.5, 'hello', #2003-09-29#)";
                insert.ExecuteNonQuery();
            }

            object workspace = Invoke(engine!, "CreateWorkspace", "", "admin", "", UseJet)!;

            // Control first: DAO refuses to mutate a field of a SAVED TableDefinition whether or not anything is
            // calculated, so a refusal there says nothing about calculated columns.
            output.WriteLine($"  [control] DAO rename an ordinary column: {DaoField(workspace, path,
                "T_CLong", "A", f => SetProperty(f, "Name", "Renamed"))}");
            output.WriteLine($"  [control] DAO set Expression           : {DaoField(workspace, path,
                "T_CLong", "CLong", f => SetProperty(f, "Expression", "[Qty]*3"))}");

            // What LibRed actually implements is reachable through ACE SQL, so ask about those instead. Each
            // gets its own table, so one refusal cannot decide the next.
            // StillReads: what ACE returns for the calculated column afterwards, or null where the operation
            // leaves it unreadable. ACE does NOT protect the reference -- dropping a column an expression
            // reads is accepted and simply breaks the calculated column, which is worth knowing before
            // deciding whether LibRed should refuse where ACE does not.
            (string Name, string Sql, string? StillReads)[] operations =
            [
                ("AltAdd",     "ALTER TABLE T_AltAdd ADD COLUMN Extra LONG",       "14"),
                ("AltRetype",  "ALTER TABLE T_AltRetype ALTER COLUMN Qty DOUBLE",  "14"),  // a column it READS
                ("AltDropRef", "ALTER TABLE T_AltDropRef DROP COLUMN Qty",         null),  // ditto, removed
                ("AltDropCal", "ALTER TABLE T_AltDropCal DROP COLUMN AltDropCal",  null),  // the calculated one
                ("AltWiden",   "ALTER TABLE T_AltWiden ALTER COLUMN A TEXT(60)",   "14"),  // unrelated column
            ];

            object database = Invoke(workspace, "OpenDatabase", path)!;
            foreach ((string name, _, _) in operations)
                AppendCalculatedTable(database, name, DbLong, 0, "[Qty]*2");
            Invoke(database, "Close");

            foreach ((string name, string sql, string? stillReads) in operations)
            {
                using (var connection = AceTestDatabase.Open(path))
                {
                    using var insert = connection.CreateCommand();
                    insert.CommandText =
                        $"INSERT INTO T_{name} (Id, Qty, Price, A, D1) VALUES (1, 7, 12.5, 'x', #2003-09-29#)";
                    insert.ExecuteNonQuery();
                }

                string outcome = AceExec(path, sql);
                string read = AceScalar(path, $"SELECT [{name}] FROM T_{name}");
                output.WriteLine($"  {name,-11}: {outcome}");
                output.WriteLine($"    expression : {LibRedExpression(path, "T_" + name, name)}");
                output.WriteLine($"    ACE reads  : {read}");

                // Every one of these is ACCEPTED -- including the two that break the calculated column.
                Assert.Equal("ACCEPTED", outcome);
                if (stillReads is not null) Assert.Equal(stillReads, read);
                else Assert.StartsWith("error", read, StringComparison.Ordinal);
            }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // LibRed's OWN alter paths over a table that has a calculated column. ADD and DROP of an unrelated column
    // are covered above; these rebuild around it, rename what it reads, or remove it.
    //
    // The rename case is a fixed bug, and a nasty shape: renaming Qty left the expression saying [Qty]*2, so
    // an operation naming a DIFFERENT column silently made the calculated one unreadable to ACE. Nothing but
    // asking ACE would have shown it -- LibRed read the table back quite happily.
    [Fact]
    public void Libred_alter_keeps_a_calculated_column_working()
    {
        object? engine = CreateDbEngine();
        Assert.SkipWhen(engine is null, "DAO is unavailable in this process; it authors the fixture.");

        string path = TemporaryDatabase.CreatePath("calc-libalter-");
        try
        {
            object workspace = Invoke(engine!, "CreateWorkspace", "", "admin", "", UseJet)!;
            object created = Invoke(workspace, "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)!;
            foreach (string name in (string[])["LibRetype", "LibRename", "LibDropCalc"])
                AppendCalculatedTable(created, name, DbLong, 0, "[Qty]*2");
            Invoke(created, "Close");

            foreach (string name in (string[])["LibRetype", "LibRename", "LibDropCalc"])
                using (var connection = AceTestDatabase.Open(path))
                {
                    using var insert = connection.CreateCommand();
                    insert.CommandText =
                        $"INSERT INTO T_{name} (Id, Qty, Price, A, D1) VALUES (1, 7, 12.5, 'x', #2003-09-29#)";
                    insert.ExecuteNonQuery();
                }

            // Retyping a column the expression reads leaves the expression alone and ACE still evaluates it,
            // which is what ACE's own ALTER COLUMN does.
            Apply("LibRetype", db => db.AlterColumn(
                "T_LibRetype", "Price", new ColumnSpec("Price", JetDataType.Double, 8, IsFixedLength: true)));
            Assert.Equal("[Qty]*2 / Int32", LibRedExpression(path, "T_LibRetype", "LibRetype"));
            Assert.Equal("14", AceScalar(path, "SELECT [LibRetype] FROM T_LibRetype"));

            // Renaming one REPOINTS the expression, so the column keeps working.
            Apply("LibRename", db => db.RenameColumn("T_LibRename", "Qty", "Amount"));
            Assert.Equal("[Amount]*2 / Int32", LibRedExpression(path, "T_LibRename", "LibRename"));
            Assert.Equal("14", AceScalar(path, "SELECT [LibRename] FROM T_LibRename"));

            // And the calculated column itself can be dropped, leaving a table ACE still opens.
            Apply("LibDropCalc", db => db.DropColumn("T_LibDropCalc", "LibDropCalc"));
            Assert.Equal("(column gone)", LibRedExpression(path, "T_LibDropCalc", "LibDropCalc"));
            Assert.Equal("7", AceScalar(path, "SELECT Qty FROM T_LibDropCalc"));

            // Dropping a column an expression READS is refused -- deliberately unlike ACE, which accepts it
            // and leaves a calculated column nothing can evaluate or repair. Dropping the calculated column
            // first is the way through, and then the referenced column goes freely.
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                var refused = Assert.Throws<InvalidOperationException>(
                    () => db.DropColumn("T_LibRetype", "Qty"));
                output.WriteLine($"  drop a referenced column: {refused.Message}");
                Assert.Contains("calculated column that reads", refused.Message, StringComparison.Ordinal);

                db.DropColumn("T_LibRetype", "LibRetype");
                Assert.True(db.DropColumn("T_LibRetype", "Qty"));
            }
            Assert.Equal("1", AceScalar(path, "SELECT Id FROM T_LibRetype"));

            void Apply(string label, Action<JetDatabase> operation)
            {
                using var db = JetDatabase.Open(path, JetOpenMode.Default);
                operation(db);
                output.WriteLine($"  {label} applied");
            }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A Memo/OLE retype takes the full RewriteColumn path rather than the in-place descriptor edit.
    // That rebuild must carry the calculated column's LvProp entries as well as its descriptor: the
    // descriptor's calculated flag alone is not sufficient for ACE to know the cached payload's type.
    [Fact]
    public void Access_reads_a_calculated_column_after_an_unrelated_full_column_rewrite()
    {
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "calc-rewrite-");
        try
        {
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                db.CreateTable("CalcRewrite",
                [
                    new ColumnSpec("Id", JetDataType.Int32, 4, IsFixedLength: true),
                    new ColumnSpec("Qty", JetDataType.Int32, 4, IsFixedLength: true),
                    ColumnSpec.Calculated("TwiceQty", JetDataType.Int32, "[Qty] * 2"),
                    new ColumnSpec("Notes", JetDataType.Memo, 0, IsFixedLength: false),
                ], primaryKey: ["Id"]);
                db.OpenTable("CalcRewrite").Insert([1, 7, null, "before rewrite"]);

                // Memo -> Text cannot be an in-place edit, so it exercises RewriteColumn.
                db.AlterColumn("CalcRewrite", "Notes",
                    new ColumnSpec("Notes", JetDataType.Text, 200, IsFixedLength: false));
            }

            using var connection = AceTestDatabase.Open(path);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT TwiceQty FROM CalcRewrite WHERE Id = 1";
            Assert.Equal(14, Convert.ToInt32(command.ExecuteScalar()));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    /// <summary>Opens the database with DAO, applies <paramref name="mutate"/> to one field of a saved
    /// TableDefinition, and reports what happened.</summary>
    private static string DaoField(object workspace, string path, string table, string column, Action<object> mutate)
    {
        object? database = null;
        try
        {
            database = Invoke(workspace, "OpenDatabase", path)!;
            object tdf = Invoke(GetProperty(database, "TableDefs")!, "Item", table)!;
            object field = Invoke(GetProperty(tdf, "Fields")!, "Item", column)!;
            mutate(field);
            return "ACCEPTED";
        }
        catch (Exception ex)
        {
            return $"refused -- {(ex as TargetInvocationException)?.InnerException?.Message.Trim() ?? ex.Message.Trim()}";
        }
        finally { if (database is not null) try { Invoke(database, "Close"); } catch { /* already closed */ } }
    }

    private static string AceExec(string path, string sql)
    {
        try
        {
            using var connection = AceTestDatabase.Open(path);
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
            return "ACCEPTED";
        }
        catch (Exception ex) { return $"refused -- {ex.Message.Trim()}"; }
    }

    private static string AceScalar(string path, string sql)
    {
        try
        {
            using var connection = AceTestDatabase.Open(path);
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToString(command.ExecuteScalar()) ?? "(null)";
        }
        catch (Exception ex) { return $"error -- {ex.Message.Trim()}"; }
    }

    private static string LibRedExpression(string path, string table, string column)
    {
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Read);
            ColumnDef? c = db.OpenTable(table).Definition.FindColumn(column);
            if (c is null) return "(column gone)";
            return $"{c.CalculatedExpression ?? "(none)"} / {c.CalculatedResultType?.ToString() ?? "(none)"}";
        }
        catch (Exception ex) { return $"error -- {ex.Message.Trim()}"; }
    }

    private static object? Invoke(object target, string member, params object?[] args) =>
        target.GetType().InvokeMember(member, BindingFlags.InvokeMethod, null, target, args);

    private static object? GetProperty(object target, string member) =>
        target.GetType().InvokeMember(member, BindingFlags.GetProperty, null, target, null);

    private static void SetProperty(object target, string member, object? value) =>
        target.GetType().InvokeMember(member, BindingFlags.SetProperty, null, target, [value]);
}