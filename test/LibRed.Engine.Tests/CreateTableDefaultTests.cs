using LibRed;
using LibRed.Engine;
using Xunit;

namespace LibRed.Engine.Tests;

public class CreateTableDefaultTests
{
    private static string Fresh()
    {
        string path = TemporaryDatabase.CopyPath(Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "def-");
        return path;
    }

    // A DEFAULT its column cannot hold fails the statement in ACE's words: past the type's range "Overflow", a written
    // whole number past a Long's range and text that is no number "Type mismatch" (verified vs ACE, each statement).
    [Theory]
    [InlineData("CREATE TABLE D (C BYTE DEFAULT 300)", "Overflow")]
    [InlineData("CREATE TABLE D (C BYTE DEFAULT -1)", "Overflow")]
    [InlineData("CREATE TABLE D (C BYTE DEFAULT True)", "Overflow")]
    [InlineData("CREATE TABLE D (C BYTE DEFAULT CCur(300))", "Overflow")]
    [InlineData("CREATE TABLE D (C BYTE DEFAULT #1/1/2000#)", "Overflow")]
    [InlineData("CREATE TABLE D (C SHORT DEFAULT 70000)", "Overflow")]
    [InlineData("CREATE TABLE D (C YESNO DEFAULT 32768)", "Overflow")]
    [InlineData("CREATE TABLE D (C LONG DEFAULT CDbl(3000000000))", "Overflow")]
    [InlineData("CREATE TABLE D (C BYTE DEFAULT 3000000000)", "Type mismatch")]
    [InlineData("CREATE TABLE D (C SHORT DEFAULT 3000000000)", "Type mismatch")]
    [InlineData("CREATE TABLE D (C LONG DEFAULT 3000000000)", "Type mismatch")]
    [InlineData("CREATE TABLE D (C BYTE DEFAULT 'abc')", "Type mismatch")]
    [InlineData("CREATE TABLE D (C LONG DEFAULT 'abc')", "Type mismatch")]
    [InlineData("ALTER TABLE D7 ADD COLUMN B BYTE DEFAULT 300", "Overflow")]
    [InlineData("ALTER TABLE D7 ALTER COLUMN C BYTE DEFAULT 300", "Overflow")]
    public void A_default_its_column_cannot_hold_is_refused_in_aces_words(string sql, string message)
    {
        string path = Fresh();
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var e = new QueryEngine(db);
            e.ExecuteNonQuery("CREATE TABLE D7 (C LONG)");
            var ex = Assert.Throws<InvalidOperationException>(() => e.ExecuteNonQuery(sql));
            Assert.Equal(message, ex.Message);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // Rnd is called without its parentheses, as Now is: a DEFAULT of it stores a number, not the word, and a row takes
    // a fresh one (verified vs ACE, CREATE TABLE, ADD COLUMN and SET DEFAULT alike; ACE's own number is random per
    // session, so only its range is compared).
    [Theory]
    [InlineData("CREATE TABLE R (Id LONG, A DOUBLE DEFAULT Rnd)", 1)]
    [InlineData("CREATE TABLE R (Id LONG, A DOUBLE DEFAULT Rnd*10)", 10)]
    [InlineData("CREATE TABLE R (Id LONG, A TEXT(50) DEFAULT Rnd)", 1)]
    [InlineData("CREATE TABLE R (Id LONG) ;; ALTER TABLE R ADD COLUMN A DOUBLE DEFAULT Rnd", 1)]
    [InlineData("CREATE TABLE R (Id LONG, A DOUBLE) ;; ALTER TABLE R ALTER COLUMN A SET DEFAULT Rnd", 1)]
    public void A_bare_rnd_default_stores_a_number(string ddl, double below)
    {
        string path = Fresh();
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var e = new QueryEngine(db);
            foreach (string statement in ddl.Split(" ;; ")) e.ExecuteNonQuery(statement);
            e.ExecuteNonQuery("INSERT INTO R (Id) VALUES (1)");
            object? stored = e.ExecuteQuery("SELECT A FROM R").Rows.Single()[0];
            Assert.InRange(Convert.ToDouble(stored, System.Globalization.CultureInfo.InvariantCulture), 0, below);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // EF Core emits column DEFAULT values (which the ACE CREATE TABLE grammar accepts as a field
    // attribute). We parse every common form so the statement no longer fails; the table is created and
    // usable (defaults are captured but not yet persisted — EF supplies values on its own inserts).
    [Theory]
    [InlineData("`N` INTEGER DEFAULT 0")]
    [InlineData("`N` INTEGER DEFAULT -1")]
    [InlineData("`N` INTEGER DEFAULT 0 NOT NULL")]           // DEFAULT before NOT NULL
    [InlineData("`N` INTEGER NOT NULL DEFAULT 5")]           // and after
    [InlineData("`S` VARCHAR(20) DEFAULT 'hi'")]
    [InlineData("`B` SMALLINT DEFAULT TRUE")]
    [InlineData("`D` DOUBLE DEFAULT 3.14")]
    public void Column_default_parses_and_table_is_created(string columnDdl)
    {
        string path = Fresh();
        try
        {
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
                new QueryEngine(db).ExecuteNonQuery($"CREATE TABLE `T` (`Id` INTEGER PRIMARY KEY, {columnDdl})");
            using (var db = JetDatabase.Open(path))
                Assert.NotNull(db.Catalog.FindTable("T"));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A DEFAULT is persisted to the table's LvProp property blob, read back onto the column, and applied
    // when an insert omits the column (EF Core relies on the store default rather than supplying a value).
    [Fact]
    public void Default_persists_reads_back_and_applies_on_insert()
    {
        string path = Fresh();
        try
        {
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
                new QueryEngine(db).ExecuteNonQuery(
                    "CREATE TABLE `T` (`Id` INTEGER PRIMARY KEY, `Age` INTEGER DEFAULT 42, `Nm` VARCHAR(20) DEFAULT 'hi')");

            // Reopen: the defaults are read back onto the columns.
            using (var db = JetDatabase.Open(path))
            {
                var t = db.Catalog.FindTable("T")!;
                Assert.Equal("42", t.FindColumn("Age")!.DefaultValue);
                Assert.Equal("'hi'", t.FindColumn("Nm")!.DefaultValue);
                Assert.Null(t.FindColumn("Id")!.DefaultValue);
            }

            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                var e = new QueryEngine(db);
                e.ExecuteNonQuery("INSERT INTO `T` (`Id`) VALUES (1)");            // omits Age, Nm → defaults
                e.ExecuteNonQuery("INSERT INTO `T` (`Id`, `Age`) VALUES (2, 99)"); // Age explicit, Nm default
                e.ExecuteNonQuery("INSERT INTO `T` (`Id`, `Nm`) VALUES (3, NULL)"); // explicit NULL stays NULL

                var r1 = e.ExecuteQuery("SELECT `Age`, `Nm` FROM `T` WHERE `Id` = 1").Rows.Single();
                Assert.Equal(42, Convert.ToInt32(r1[0]));
                Assert.Equal("hi", r1[1]);

                var r2 = e.ExecuteQuery("SELECT `Age`, `Nm` FROM `T` WHERE `Id` = 2").Rows.Single();
                Assert.Equal(99, Convert.ToInt32(r2[0]));
                Assert.Equal("hi", r2[1]);

                var r3 = e.ExecuteQuery("SELECT `Nm` FROM `T` WHERE `Id` = 3").Rows.Single();
                Assert.Null(r3[0]); // explicit NULL, not the default
            }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // `INSERT INTO t DEFAULT VALUES` (EF emits it for an all-store-generated/all-default row): one row is
    // inserted where the AutoNumber is assigned, DEFAULT columns take their default, and the rest are NULL.
    [Fact]
    public void Insert_default_values_inserts_one_all_defaults_row()
    {
        string path = Fresh();
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var e = new QueryEngine(db);
            e.ExecuteNonQuery(
                "CREATE TABLE `Offers` (`Id` counter PRIMARY KEY, `Kind` VARCHAR(20) DEFAULT 'std', `Note` VARCHAR(20))");

            Assert.Equal(1, e.ExecuteNonQuery("INSERT INTO `Offers` DEFAULT VALUES"));
            Assert.Equal(1, e.ExecuteNonQuery("INSERT INTO `Offers` DEFAULT VALUES")); // second row → next AutoNumber

            var rows = e.ExecuteQuery("SELECT `Id`, `Kind`, `Note` FROM `Offers`").Rows.ToList();
            Assert.Equal(2, rows.Count);
            Assert.Equal([1, 2], rows.Select(r => Convert.ToInt32(r[0])).OrderBy(x => x).ToArray());
            Assert.All(rows, r => Assert.Equal("std", r[1])); // DEFAULT applied
            Assert.All(rows, r => Assert.Null(r[2]));          // no default → NULL
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A NOT NULL column with no default that an insert leaves unset is rejected — matching Access
    // ("You must enter a value in the 'T.Req' field."), for both an explicit insert and DEFAULT VALUES.
    [Fact]
    public void Insert_leaving_a_required_column_null_throws()
    {
        string path = Fresh();
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var e = new QueryEngine(db);
            e.ExecuteNonQuery("CREATE TABLE `T` (`Id` counter PRIMARY KEY, `Req` int NOT NULL, `Opt` int)");

            // Omit the required column.
            var ex = Assert.Throws<InvalidOperationException>(() => e.ExecuteNonQuery("INSERT INTO `T` (`Opt`) VALUES (5)"));
            Assert.Contains("T.Req", ex.Message);
            // Explicit NULL into the required column is likewise rejected.
            Assert.Throws<InvalidOperationException>(() => e.ExecuteNonQuery("INSERT INTO `T` (`Req`) VALUES (NULL)"));
            // DEFAULT VALUES can't satisfy a required, default-less column either.
            Assert.Throws<InvalidOperationException>(() => e.ExecuteNonQuery("INSERT INTO `T` DEFAULT VALUES"));

            // Providing the value succeeds.
            Assert.Equal(1, e.ExecuteNonQuery("INSERT INTO `T` (`Req`) VALUES (7)"));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void Update_setting_a_required_column_null_throws_without_mutating_the_row()
    {
        string path = Fresh();
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var e = new QueryEngine(db);
            e.ExecuteNonQuery("CREATE TABLE `T` (`Id` int PRIMARY KEY, `Req` varchar(20) NOT NULL)");
            e.ExecuteNonQuery("INSERT INTO `T` (`Id`, `Req`) VALUES (1, 'kept')");

            var ex = Assert.Throws<InvalidOperationException>(() =>
                e.ExecuteNonQuery("UPDATE `T` SET `Req` = NULL WHERE `Id` = 1"));

            Assert.Contains("T.Req", ex.Message);
            Assert.Equal("kept", e.ExecuteQuery("SELECT `Req` FROM `T` WHERE `Id` = 1").Rows.Single()[0]);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // DEFAULT VALUES succeeds when every required column is covered by a DEFAULT (or is the AutoNumber).
    [Fact]
    public void Insert_default_values_succeeds_when_required_columns_have_defaults()
    {
        string path = Fresh();
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var e = new QueryEngine(db);
            e.ExecuteNonQuery("CREATE TABLE `T` (`Id` counter PRIMARY KEY, `Kind` int DEFAULT 3 NOT NULL)");
            Assert.Equal(1, e.ExecuteNonQuery("INSERT INTO `T` DEFAULT VALUES"));
            Assert.Equal(3, Convert.ToInt32(e.ExecuteQuery("SELECT `Kind` FROM `T`").Rows.Single()[0]));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // Creating a table whose name already exists (case-insensitively) is rejected, rather than writing a
    // second MSysObjects row that shadows the existing table.
    [Fact]
    public void Duplicate_table_name_throws()
    {
        string path = Fresh();
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var e = new QueryEngine(db);
            e.ExecuteNonQuery("CREATE TABLE `Widget` (`Id` INTEGER PRIMARY KEY)");
            var ex = Assert.Throws<SchemaObjectExistsException>(() =>
                e.ExecuteNonQuery("CREATE TABLE `widget` (`Id` INTEGER PRIMARY KEY)")); // different case
            Assert.Contains("already exists", ex.Message);
            Assert.Equal("widget", ex.ObjectName);
            // An existing Northwind table is also protected.
            Assert.Throws<SchemaObjectExistsException>(() =>
                e.ExecuteNonQuery("CREATE TABLE `Shippers` (`Id` INTEGER PRIMARY KEY)"));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A table shares its name space with the queries and linked tables of the Tables container, and with nothing
    // else — ACE's rule, and its message. A relationship's name is free for a table.
    [Fact]
    public void Table_name_colliding_with_a_query_throws_but_a_relationship_name_is_free()
    {
        string path = Fresh();
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var e = new QueryEngine(db);
            e.ExecuteNonQuery("CREATE VIEW `WidgetView` AS SELECT `ShipperID` FROM `Shippers`");
            var ex = Assert.Throws<SchemaObjectExistsException>(() =>
                e.ExecuteNonQuery("CREATE TABLE `widgetview` (`Id` INTEGER)"));
            Assert.Equal("Table 'widgetview' already exists.", ex.Message);

            e.ExecuteNonQuery("CREATE TABLE `Widget` (`Id` INTEGER PRIMARY KEY, `ShipperID` INTEGER, " +
                              "CONSTRAINT `WidgetShipper` FOREIGN KEY (`ShipperID`) REFERENCES `Shippers` (`ShipperID`))");
            e.ExecuteNonQuery("CREATE TABLE `WidgetShipper` (`Id` INTEGER)");
            Assert.Contains(db.Catalog.Tables, t => t.Name == "WidgetShipper");
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void Temporary_table_throws_not_supported()
    {
        string path = Fresh();
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var ex = Assert.Throws<NotSupportedException>(() =>
                new QueryEngine(db).ExecuteNonQuery("CREATE TEMPORARY TABLE `T` (`Id` INTEGER)"));
            Assert.Contains("TEMPORARY", ex.Message);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Theory]
    [InlineData("VARCHAR(20)")]
    [InlineData("LONGTEXT")]
    public void With_compression_sets_the_capable_flag(string type)
    {
        string path = Fresh();
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            new QueryEngine(db).ExecuteNonQuery($"CREATE TABLE `T` (`S` {type} WITH COMPRESSION)");

            Assert.True(db.Catalog.FindTable("T")!.FindColumn("S")!.SupportsCompressedUnicode);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // The attribute is only meaningful on the types ACE accepts it for; Access rejects it elsewhere rather
    // than ignoring it, so the request is refused rather than silently dropped.
    [Fact]
    public void With_compression_on_a_non_text_column_throws()
    {
        string path = Fresh();
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var ex = Assert.Throws<NotSupportedException>(() =>
                new QueryEngine(db).ExecuteNonQuery("CREATE TABLE `T` (`N` LONG WITH COMPRESSION)"));
            Assert.Contains("COMPRESSION", ex.Message);
        }
        finally { TemporaryDatabase.Delete(path); }
    }
}
