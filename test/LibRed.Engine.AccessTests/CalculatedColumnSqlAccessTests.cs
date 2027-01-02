using LibRed.Catalog;
using LibRed.Storage;
using Xunit;

namespace LibRed.Engine.Tests;

// The SQL surface for calculated columns, which is LibRed's OWN: Access SQL has no syntax for one, and ACE
// can only create them through DAO's object model. So none of this SQL will run against ACE — but the FILE
// it produces has to, and that is what these tests check.
//
// The type is required, unlike SQL Server's computed column, because the declared type IS the result type
// and decides how the cached value is encoded on disk (docs/format/page-02e-calculated-columns.md).
[Collection(AceCollection.Name)]
public class CalculatedColumnSqlAccessTests(ITestOutputHelper output) : TempDatabaseTest
{
    [Fact]
    public void Creates_and_adds_calculated_columns_ace_can_read()
    {
        string path = TemporaryDatabase.CreatePath("calc-sql-");
        try
        {
            JetDatabase.Create(path);
            using (var database = JetDatabase.Open(path, JetOpenMode.Default))
            {
                var engine = new QueryEngine(database);
                engine.ExecuteNonQuery(
                    "CREATE TABLE T (Id LONG, Qty LONG, Doubled LONG AS ([Qty]*2), "
                    + "Label TEXT(40) AS (\"n=\" & [Qty]))");
                engine.ExecuteNonQuery("INSERT INTO T (Id, Qty) VALUES (1, 7)");
                engine.ExecuteNonQuery("ALTER TABLE T ADD COLUMN Tripled LONG AS ([Qty]*3)");
                engine.ExecuteNonQuery("INSERT INTO T (Id, Qty) VALUES (2, 5)");
            }

            using var check = AceTestDatabase.Open(path);
            using var select = check.CreateCommand();
            select.CommandText = "SELECT Id, Doubled, Label, Tripled FROM T ORDER BY Id";
            using var reader = select.ExecuteReader();
            var rows = new List<string>();
            while (reader.Read())
                rows.Add(string.Join(" | ", Enumerable.Range(0, 4)
                    .Select(i => reader.IsDBNull(i) ? "(null)" : Convert.ToString(reader.GetValue(i)))));
            foreach (string row in rows) output.WriteLine($"  {row}");

            // Row 1 predates the ADD COLUMN and still gets its Tripled: a calculated column added to a table
            // with rows is computed for them, as ACE computes one DAO adds (measured: a DAO-added [A]*2 reads
            // back 42 on an existing row with A = 21). It used to read NULL here, with no row rewritten.
            Assert.Equal(["1 | 14 | n=7 | 21", "2 | 10 | n=5 | 15"], rows);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A calculated DATETIME2 through SQL, computed on insert and on update from its source as the column stores it, and
    // keeping a Date/Time's milliseconds.
    [Fact]
    public void Writes_a_calculated_datetime2()
    {
        string path = TemporaryDatabase.CreatePath("calc-sql-dt2-");
        try
        {
            JetDatabase.Create(path);
            using var database = JetDatabase.Open(path, JetOpenMode.Default);
            var engine = new QueryEngine(database);
            engine.ExecuteNonQuery("CREATE TABLE T (Id LONG, K DATETIME2, C DATETIME2 AS ([K]))");
            string[] Read() => [.. engine.ExecuteQuery("SELECT K, C FROM T").Rows.Select(r => $"{r[0]:o} {r[1]:o}")];

            engine.ExecuteNonQuery("INSERT INTO T (Id, K) VALUES (1, '2021-03-04 05:06:07.1234567')");
            Assert.Equal(["2021-03-04T05:06:07.1234567 2021-03-04T05:06:07.1234567"], Read());
            engine.ExecuteNonQuery("UPDATE T SET K = '2022-03-04 05:06:07.7654321'");
            Assert.Equal(["2022-03-04T05:06:07.7654321 2022-03-04T05:06:07.7654321"], Read());
            engine.ExecuteNonQuery("UPDATE T SET K = NULL");
            Assert.Equal([" "], Read());

            database.CreateTable("M", [
                new ColumnSpec("D", JetDataType.DateTime, 8, IsFixedLength: true),
                ColumnSpec.Calculated("C", JetDataType.DateTimeExtended, "[D]"),
            ]);
            var withMilliseconds = new DateTime(2021, 3, 4, 5, 6, 7, 250);
            database.OpenTable("M").Insert([withMilliseconds, null]);
            Assert.Equal(withMilliseconds, Assert.Single(database.OpenTable("M").Rows())[1]);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // The exact shape LibRedMigrationsSqlGenerator emits, backticks and all: EF quotes identifiers that way
    // and passes a HasComputedColumnSql string through verbatim, so both quote styles reach the expression.
    // Backticks are translated to brackets on the way in, because ACE's expression service does not know
    // them -- measured, it reads `Qty` as a field literally named "`Qty`" and cannot find it.
    [Fact]
    public void Accepts_the_sql_ef_core_emits_for_a_computed_column()
    {
        string path = TemporaryDatabase.CreatePath("calc-efsql-");
        try
        {
            JetDatabase.Create(path);
            using (var database = JetDatabase.Open(path, JetOpenMode.Default))
            {
                var engine = new QueryEngine(database);
                engine.ExecuteNonQuery("""
                    CREATE TABLE `People` (
                        `Id` counter NOT NULL,
                        `Sum` varchar(255) AS (`X` + `Y`),
                        `X` integer NOT NULL,
                        `Y` integer NOT NULL,
                        CONSTRAINT `PK_People` PRIMARY KEY (`Id`)
                    )
                    """);
                engine.ExecuteNonQuery("INSERT INTO `People` (`X`, `Y`) VALUES (2, 3)");

                // Stored in the bracket form ACE can evaluate, not as written.
                Assert.Equal("[X] + [Y]",
                    database.OpenTable("People").Definition.FindColumn("Sum")!.CalculatedExpression);
            }

            // A forward reference works too: Sum is declared before the columns it reads.
            using var check = AceTestDatabase.Open(path);
            using var select = check.CreateCommand();
            select.CommandText = "SELECT `Sum` FROM `People`";
            output.WriteLine($"  ACE reads: {select.ExecuteScalar()}");
            Assert.Equal("5", Convert.ToString(select.ExecuteScalar()));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A calculated column's nullability, against ACE's own answer on the same file: its Columns rowset (IS_NULLABLE),
    // which INFORMATION_SCHEMA.COLUMNS, JetStoreType.IsNullable (the scaffolder's source) and LibRed's Columns rowset
    // must all give. A Yes/No result is stored in two bytes, so the descriptor's type is not the one the column reports.
    // A reader's schema deliberately differs from ACE's - it keeps the declared nullability (README) - and is pinned in
    // LibRedDataReaderMetadataTests.
    [Fact]
    public void A_calculated_YesNo_column_is_as_nullable_on_the_catalog_schema_surfaces_as_ACE_reports_it()
    {
        string path = TemporaryDatabase.CreatePath("calc-nullable-");
        try
        {
            JetDatabase.Create(path);
            using (var database = JetDatabase.Open(path, JetOpenMode.Default))
            {
                var engine = new QueryEngine(database);
                engine.ExecuteNonQuery(
                    "CREATE TABLE T (Id LONG PRIMARY KEY, A LONG, B YESNO AS ([A] > 0), L LONG AS ([A]*2), "
                    + "X TEXT(20) AS (\"n\" & [A]))");
                engine.ExecuteNonQuery("INSERT INTO T (Id, A) VALUES (1, 7)");
            }

            static string ColumnsRowset(System.Data.Common.DbConnection c) =>
                string.Join(" ", c.GetSchema("Columns", [null, null, "T", null]).Rows.Cast<System.Data.DataRow>()
                    .OrderBy(r => Convert.ToInt64(r["ORDINAL_POSITION"], System.Globalization.CultureInfo.InvariantCulture))
                    .Select(r => $"{r["COLUMN_NAME"]}:{((bool)r["IS_NULLABLE"] ? "N" : "R")}"));

            string aceRowset;
            using (var ace = AceTestDatabase.Open(path))
                aceRowset = ColumnsRowset(ace);
            System.Data.OleDb.OleDbConnection.ReleaseObjectPool();

            string libredRowset, libredInformationSchema, libredStoreType;
            using (var libred = new LibRed.Data.LibRedConnection($"Data Source={path}"))
            {
                libred.Open();
                libredRowset = ColumnsRowset(libred);
                using var command = libred.CreateCommand();
                command.CommandText =
                    "SELECT COLUMN_NAME, IS_NULLABLE FROM `INFORMATION_SCHEMA.COLUMNS` WHERE TABLE_NAME = 'T' ORDER BY ORDINAL_POSITION";
                using var reader = command.ExecuteReader();
                var rows = new List<string>();
                while (reader.Read()) rows.Add($"{reader.GetString(0)}:{(reader.GetBoolean(1) ? "N" : "R")}");
                libredInformationSchema = string.Join(" ", rows);
            }
            using (var database = JetDatabase.Open(path, JetOpenMode.Read))
                libredStoreType = string.Join(" ", database.Catalog.FindTable("T")!.Columns
                    .Select(c => c.Name + ":" + (Schema.JetStoreType.IsNullable(c) ? "N" : "R")));

            output.WriteLine($"  ACE Columns rowset      : {aceRowset}");
            output.WriteLine($"  LibRed Columns rowset   : {libredRowset}");
            output.WriteLine($"  LibRed INFORMATION_SCHEMA: {libredInformationSchema}");
            output.WriteLine($"  LibRed JetStoreType     : {libredStoreType}");

            Assert.Equal(aceRowset, libredRowset);
            Assert.Equal(aceRowset, libredInformationSchema);
            Assert.Equal(aceRowset, libredStoreType);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // Every facet ACE's Columns rowset reports for a calculated column — data type, character maximum length,
    // numeric precision and nullability — against LibRed's Columns rowset on the same file. Each column's descriptor
    // carries a promoted storage type and a constant declared length, so none of these can be read off the descriptor.
    [Fact]
    public void Calculated_columns_report_the_type_length_precision_and_nullability_ACE_reports()
    {
        string path = TemporaryDatabase.CreatePath("calc-facets-");
        try
        {
            JetDatabase.Create(path);
            using (var database = JetDatabase.Open(path, JetOpenMode.Default))
            {
                var engine = new QueryEngine(database);
                engine.ExecuteNonQuery(
                    "CREATE TABLE T (Id LONG PRIMARY KEY, A LONG, B YESNO AS ([A] > 0), L LONG AS ([A]*2), "
                    + "X TEXT(20) AS (\"n\" & [A]), D DOUBLE AS ([A]/3))");
                engine.ExecuteNonQuery("INSERT INTO T (Id, A) VALUES (1, 7)");
            }

            static string Facets(System.Data.Common.DbConnection c) =>
                string.Join(" ", c.GetSchema("Columns", [null, null, "T", null]).Rows.Cast<System.Data.DataRow>()
                    .OrderBy(r => Convert.ToInt64(r["ORDINAL_POSITION"], System.Globalization.CultureInfo.InvariantCulture))
                    .Select(r => $"{r["COLUMN_NAME"]}:{Facet(r["DATA_TYPE"])}/{Facet(r["CHARACTER_MAXIMUM_LENGTH"])}"
                        + $"/{Facet(r["NUMERIC_PRECISION"])}/{((bool)r["IS_NULLABLE"] ? "N" : "R")}"));

            static string Facet(object value) =>
                value is DBNull ? "-" : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!;

            static string Flags(System.Data.Common.DbConnection c) =>
                string.Join(" ", c.GetSchema("Columns", [null, null, "T", null]).Rows.Cast<System.Data.DataRow>()
                    .OrderBy(r => Convert.ToInt64(r["ORDINAL_POSITION"], System.Globalization.CultureInfo.InvariantCulture))
                    .Select(r => $"{r["COLUMN_NAME"]}:0x{Convert.ToInt64(r["COLUMN_FLAGS"], System.Globalization.CultureInfo.InvariantCulture):X}"));

            string ace, aceFlags;
            using (var connection = AceTestDatabase.Open(path))
            {
                ace = Facets(connection);
                aceFlags = Flags(connection);
            }
            System.Data.OleDb.OleDbConnection.ReleaseObjectPool();

            string libred, libredFlags;
            using (var connection = new LibRed.Data.LibRedConnection($"Data Source={path}"))
            {
                connection.Open();
                libred = Facets(connection);
                libredFlags = Flags(connection);
            }

            output.WriteLine($"  ACE    Columns rowset: {ace}");
            output.WriteLine($"  LibRed Columns rowset: {libred}");
            output.WriteLine($"  ACE    COLUMN_FLAGS  : {aceFlags}");
            output.WriteLine($"  LibRed COLUMN_FLAGS  : {libredFlags}");
            Assert.Equal(ace, libred);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A CHECK constraint is expression text in LvProp too. Measured on this statement: ACE stores
    // `CHECK (`Qty` > 0)` with its backticks, and so does LibRed; this machine's ACE then enforces it — a passing
    // row written, a failing one refused. (ACE 2010 and the 2016 redistributable read `Qty` as a field named with
    // the backticks and fail every insert; see docs/format/page-02c-default-values.md.)
    [Fact]
    public void Stores_a_backtick_quoted_check_as_ace_does()
    {
        Assert.SkipUnless(AceTestDatabase.EnforcesBacktickCheck(
            Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb")), AceTestDatabase.BacktickCheckReason);
        string path = TemporaryDatabase.CreatePath("check-tick-");
        try
        {
            JetDatabase.Create(path);
            using (var database = JetDatabase.Open(path, JetOpenMode.Default))
                new QueryEngine(database).ExecuteNonQuery(
                    "CREATE TABLE `T` (`Id` integer, `Qty` integer, CONSTRAINT `ck` CHECK (`Qty` > 0))");

            using (var database = JetDatabase.Open(path, JetOpenMode.Read))
            {
                (string Name, string Expression) check =
                    Assert.Single(database.Catalog.FindTable("T")!.CheckConstraints);
                output.WriteLine($"  stored: {check.Name} -> {check.Expression}");
                Assert.Equal("`Qty` > 0", check.Expression);
            }

            // The engine that has to evaluate it gets the last word: ACE writes a passing row and rejects a
            // failing one.
            using var connection = AceTestDatabase.Open(path);
            using (var ok = connection.CreateCommand())
            {
                ok.CommandText = "INSERT INTO T (Id, Qty) VALUES (1, 5)";
                Assert.Equal(1, ok.ExecuteNonQuery());
            }
            using (var bad = connection.CreateCommand())
            {
                bad.CommandText = "INSERT INTO T (Id, Qty) VALUES (2, -1)";
                Exception violation = Assert.ThrowsAny<Exception>(() => bad.ExecuteNonQuery());
                output.WriteLine($"  ACE rejects -1: {violation.Message.Trim()}");
            }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A CHECK that reads a calculated column which reads another, in the order it names them in or not: each engine takes
    // or refuses the same writes, on copies of one file, and leaves the same rows.
    [Theory]
    [InlineData("[Y] < 20")]
    [InlineData("[Y] < 20 AND [X] < 100")]
    public void Checks_the_result_of_a_calculated_column_that_reads_another(string rule)
    {
        string path = TemporaryDatabase.CreatePath("calc-chain-check-"), copy = "";
        try
        {
            JetDatabase.Create(path);
            using (var database = JetDatabase.Open(path, JetOpenMode.Default))
                new QueryEngine(database).ExecuteNonQuery(
                    $"CREATE TABLE T (N LONG, B LONG, Y LONG AS ([X]+[B]), X LONG AS ([N]*2), CONSTRAINT ck CHECK ({rule}))");
            copy = TemporaryDatabase.CopyPath(path, "calc-chain-check-libred-");

            using var connection = AceTestDatabase.Open(path);
            using var libred = JetDatabase.Open(copy, JetOpenMode.Default);
            var engine = new QueryEngine(libred);
            foreach (string sql in new[]
                     {
                         "INSERT INTO T (N, B) VALUES (5, 1)", "INSERT INTO T (N, B) VALUES (9, 5)", "UPDATE T SET B = 9",
                         "UPDATE T SET B = 10", "UPDATE T SET N = 6", "UPDATE T SET N = 5, B = 2",
                     })
            {
                using var command = connection.CreateCommand();
                command.CommandText = sql;
                bool ace = Record.Exception(() => command.ExecuteNonQuery()) is null;
                bool ours = Record.Exception(() => engine.ExecuteNonQuery(sql)) is null;
                command.CommandText = "SELECT N & '/' & B & '/' & X & '/' & Y FROM T";
                string aceRow = $"{ace} {command.ExecuteScalar()}";
                output.WriteLine($"{sql}: ACE {aceRow}");
                Assert.Equal(aceRow, $"{ours} {engine.ExecuteQuery(command.CommandText).Rows.Single()[0]}");
            }
        }
        finally
        {
            TemporaryDatabase.Delete(path);
            if (copy != "") TemporaryDatabase.Delete(copy);
        }
    }

    // An index over a calculated column is refused on every route. This is not a divergence from Access: its
    // designer will not offer a calculated column in the Indexes dialog and will not let it be the primary
    // key, and the storage engine refuses every INSERT into a table where one is indexed. ACE's SQL layer is
    // the only one that accepts it, and what it builds is a table no row can ever be written to.
    [Theory]
    [InlineData("CREATE INDEX ix ON T (C)")]
    [InlineData("CREATE UNIQUE INDEX ix ON T (C)")]
    [InlineData("CREATE INDEX ix ON T (Qty, C)")]                     // buried in a composite
    public void Refuses_an_index_over_a_calculated_column(string sql)
    {
        string path = TemporaryDatabase.CreatePath("calc-index-");
        try
        {
            JetDatabase.Create(path);
            using var database = JetDatabase.Open(path, JetOpenMode.Default);
            var engine = new QueryEngine(database);
            engine.ExecuteNonQuery("CREATE TABLE T (Id integer, Qty integer, C integer AS ([Qty]*2))");

            var ex = Assert.ThrowsAny<Exception>(() => { engine.ExecuteNonQuery(sql); });
            output.WriteLine($"  {ex.Message}");
            Assert.Contains("calculated column 'C'", ex.Message, StringComparison.Ordinal);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // The same refusal on the CREATE TABLE route, where the index arrives as a table-level constraint rather
    // than as an index — the inline `col type PRIMARY KEY` form is already refused at the SQL layer.
    [Theory]
    [InlineData("CREATE TABLE T (Qty integer, C integer AS ([Qty]*2), CONSTRAINT pk PRIMARY KEY (C))")]
    [InlineData("CREATE TABLE T (Qty integer, C integer AS ([Qty]*2), CONSTRAINT u UNIQUE (C))")]
    public void Refuses_a_key_over_a_calculated_column(string sql)
    {
        string path = TemporaryDatabase.CreatePath("calc-key-");
        try
        {
            JetDatabase.Create(path);
            using var database = JetDatabase.Open(path, JetOpenMode.Default);
            var ex = Assert.ThrowsAny<Exception>(() => { new QueryEngine(database).ExecuteNonQuery(sql); });
            output.WriteLine($"  {ex.Message}");
            Assert.Contains("calculated column 'C'", ex.Message, StringComparison.Ordinal);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // Each of these would otherwise produce a column that reads one way in the DDL and behaves another, so
    // they are refused rather than ignored. The key case is measured, not defensive: ACE accepts an index on
    // a calculated column and then refuses every insert into that table.
    [Theory]
    [InlineData("CREATE TABLE T (Qty LONG, C LONG AS ([Qty]*2) PRIMARY KEY)", "cannot be both calculated")]
    [InlineData("CREATE TABLE T (Qty LONG, C LONG AS ([Qty]*2) DEFAULT 1)", "cannot have a DEFAULT")]
    [InlineData("CREATE TABLE T (Qty LONG, C LONG AS ([Qty]*2) NOT NULL)", "cannot be NOT NULL")]
    [InlineData("CREATE TABLE T (Qty LONG, C TEXT(40) AS (\"x\") WITH COMPRESSION)", "WITH COMPRESSION")]
    [InlineData("CREATE TABLE T (Qty LONG, C LONG AS (CInt([Qty])))", "cannot be used")]
    [InlineData("CREATE TABLE T (Qty LONG, C LONG AS ([Missing]*2))", "refers to another table")]
    public void Refuses_a_calculated_column_that_cannot_mean_what_it_says(string sql, string expected)
    {
        string path = TemporaryDatabase.CreatePath("calc-sqlbad-");
        try
        {
            JetDatabase.Create(path);
            using var database = JetDatabase.Open(path, JetOpenMode.Default);
            var engine = new QueryEngine(database);
            var ex = Assert.ThrowsAny<Exception>(() => { engine.ExecuteNonQuery(sql); });
            output.WriteLine($"  {ex.Message}");
            Assert.Contains(expected, ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally { TemporaryDatabase.Delete(path); }
    }
}