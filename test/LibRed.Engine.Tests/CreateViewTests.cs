using LibRed;
using LibRed.Engine;
using Xunit;

namespace LibRed.Engine.Tests;

public class CreateViewTests
{
    private static string Fresh()
    {
        string path = TemporaryDatabase.CopyPath(Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "view-");
        return path;
    }

    [Fact]
    public void Create_view_executes()
    {
        string path = Fresh();
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var e = new QueryEngine(db);
            e.ExecuteNonQuery("CREATE VIEW `LondonCust` AS SELECT `CustomerID`, `CompanyName` FROM `Customers` WHERE `City` = 'London'");
            e.ExecuteNonQuery("CREATE VIEW `CustOrders` AS SELECT `c`.`CustomerID`, `o`.`OrderID` FROM `Customers` AS `c` INNER JOIN `Orders` AS `o` ON `c`.`CustomerID` = `o`.`CustomerID`");
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A body with no FROM at all. Access stores and runs one — the rows are an ordinary query's minus the
    // table rows — so this must store, read back and run rather than fail. It used to throw a bare
    // NullReferenceException out of the decomposer.
    [Theory]
    [InlineData("CREATE VIEW `Const` AS SELECT 1 AS `n`")]
    [InlineData("CREATE PROCEDURE `Const` AS SELECT 1 AS `n`")]
    public void A_from_less_body_is_stored_and_queryable(string sql)
    {
        string path = Fresh();
        try
        {
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
                new QueryEngine(db).ExecuteNonQuery(sql);

            using (var db = JetDatabase.Open(path)) // fresh open: read from the file
            {
                Assert.Equal("SELECT 1 AS [n]", db.Catalog.FindQuery("Const")!.Sql);
                Assert.Equal(1, new QueryEngine(db).ExecuteQuery("SELECT `n` FROM `Const`").Rows.Single()[0]);
            }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // CREATE VIEW drops a leading space from the name, where CREATE PROCEDURE refuses one — both measured against
    // ACE (RenameNameValidationAccessTests).
    [Fact]
    public void A_leading_space_is_dropped_from_a_view_name_and_refused_in_a_procedure_name()
    {
        string path = Fresh();
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var e = new QueryEngine(db);
            e.ExecuteNonQuery("CREATE VIEW [ Spaced] AS SELECT 1 AS [n]");
            Assert.Contains("Spaced", db.Catalog.Queries.Keys);

            Assert.Throws<ArgumentException>(() => e.ExecuteNonQuery("CREATE PROCEDURE [ Proc] AS SELECT 1 AS [n]"));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A view is read back from the file (its MSysQueries rows), reconstructed to SQL, and resolved as a
    // derived table when queried through LibRed's own engine.
    [Fact]
    public void View_is_queryable_through_libred()
    {
        string path = Fresh();
        try
        {
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                var e = new QueryEngine(db);
                e.ExecuteNonQuery("CREATE VIEW `LondonCust` AS SELECT `CustomerID`, `CompanyName` FROM `Customers` WHERE `City` = 'London'");
                e.ExecuteNonQuery("CREATE VIEW `CustOrders` AS SELECT `c`.`CustomerID`, `o`.`OrderID` FROM `Customers` AS `c` INNER JOIN `Orders` AS `o` ON `c`.`CustomerID` = `o`.`CustomerID`");
            }
            using (var db = JetDatabase.Open(path)) // fresh open: the view is read from the file
            {
                var e = new QueryEngine(db);

                var viaView = e.ExecuteQuery("SELECT `CustomerID` FROM `LondonCust`").Rows.Select(r => r[0]).OrderBy(x => x).ToList();
                var viaTable = e.ExecuteQuery("SELECT `CustomerID` FROM `Customers` WHERE `City` = 'London'").Rows.Select(r => r[0]).OrderBy(x => x).ToList();
                Assert.Equal(6, viaView.Count);
                Assert.Equal(viaTable, viaView);

                // A predicate applied on top of the view.
                int filtered = e.ExecuteQuery("SELECT `CustomerID` FROM `LondonCust` WHERE `CustomerID` = 'AROUT'").Rows.Count();
                Assert.Equal(1, filtered);

                // The join view runs and returns the same count as the underlying join.
                int viaJoinView = e.ExecuteQuery("SELECT `CustomerID` FROM `CustOrders`").Rows.Count();
                int viaJoin = e.ExecuteQuery("SELECT `c`.`CustomerID` FROM `Customers` AS `c` INNER JOIN `Orders` AS `o` ON `c`.`CustomerID` = `o`.`CustomerID`").Rows.Count();
                Assert.Equal(830, viaJoinView);
                Assert.Equal(viaJoin, viaJoinView);
            }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // What is left that a view cannot be decomposed into: ACE refuses a UNION view in its words for it (verified, this
    // statement), and a parenthesised body has no query specification to take apart.
    [Theory]
    [InlineData("CREATE VIEW `V` AS SELECT `CustomerID` FROM `Customers` UNION SELECT `CustomerID` FROM `Customers`", "Unions not allowed in a subquery.")]
    [InlineData("CREATE VIEW `V` AS (SELECT `CustomerID` FROM `Customers`)", "parenthesised")]
    public void Non_simple_view_throws(string sql, string expected)
    {
        string path = Fresh();
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var ex = Assert.Throws<NotSupportedException>(() => new QueryEngine(db).ExecuteNonQuery(sql));
            Assert.Contains(expected, ex.Message);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A UNION is not a view, but a procedure keeps one: stored as two segment rows, read back as the query it was,
    // and queryable as a source. The counts are what ACE returns for the same query on the same data, and a TABLE
    // operand reads as every column of its table.
    [Theory]
    [InlineData("SELECT CompanyName FROM Shippers UNION SELECT CompanyName FROM Customers", 94)]
    [InlineData("SELECT CompanyName FROM Shippers UNION SELECT CompanyName FROM Customers UNION ALL SELECT CompanyName FROM Suppliers", 123)]
    [InlineData("TABLE Shippers UNION TABLE Shippers", 3)]
    public void A_union_procedure_round_trips(string body, int rows)
    {
        string path = Fresh();
        try
        {
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
                new QueryEngine(db).ExecuteNonQuery($"CREATE PROCEDURE `U` AS {body}");

            using (var db = JetDatabase.Open(path))
            {
                Assert.Equal(body, db.Catalog.FindQuery("U")!.Sql);
                Assert.Equal(rows, new QueryEngine(db).ExecuteQuery("SELECT * FROM `U`").Rows.Count());
            }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void A_group_by_totals_view_round_trips()
    {
        string path = Fresh();
        try
        {
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
                new QueryEngine(db).ExecuteNonQuery(
                    "CREATE VIEW `Subtotals` AS SELECT `Order Details`.OrderID, " +
                    "Sum(CCur(`Order Details`.UnitPrice*Quantity*(1-Discount)/100)*100) AS Subtotal " +
                    "FROM `Order Details` GROUP BY `Order Details`.OrderID");

            using (var db = JetDatabase.Open(path))
            {
                var e = new QueryEngine(db);
                Assert.Equal(830, e.ExecuteQuery("SELECT * FROM `Subtotals`").Rows.Count()); // one row per order
                Assert.Equal(440.00m, Convert.ToDecimal(
                    e.ExecuteQuery("SELECT Subtotal FROM `Subtotals` WHERE OrderID = 10248").Rows.First()[0]));
            }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A totals view whose groups are filtered: the HAVING is stored as its own row beside the GROUP BY ones,
    // and has to come back in the same place. Filtering on the grouping key pins exact values; the aggregate
    // form is checked against the same query written inline, which is the only thing it must agree with.
    [Fact]
    public void A_having_totals_view_round_trips()
    {
        const string subtotal = "Sum(CCur(`Order Details`.UnitPrice*Quantity*(1-Discount)/100)*100)";
        string path = Fresh();
        try
        {
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                var e = new QueryEngine(db);
                e.ExecuteNonQuery(
                    $"CREATE VIEW `OneSubtotal` AS SELECT `Order Details`.OrderID, {subtotal} AS Subtotal " +
                    "FROM `Order Details` GROUP BY `Order Details`.OrderID HAVING `Order Details`.OrderID = 10248");
                e.ExecuteNonQuery(
                    $"CREATE VIEW `BigSubtotals` AS SELECT `Order Details`.OrderID, {subtotal} AS Subtotal " +
                    $"FROM `Order Details` GROUP BY `Order Details`.OrderID HAVING {subtotal} > 5000");
            }

            using (var db = JetDatabase.Open(path))
            {
                var e = new QueryEngine(db);

                object?[] only = e.ExecuteQuery("SELECT OrderID, Subtotal FROM `OneSubtotal`").Rows.Single();
                Assert.Equal(10248, Convert.ToInt32(only[0]));
                Assert.Equal(440.00m, Convert.ToDecimal(only[1]));

                var viaView = e.ExecuteQuery("SELECT OrderID FROM `BigSubtotals`")
                    .Rows.Select(r => Convert.ToInt32(r[0])).OrderBy(x => x).ToList();
                var inline = e.ExecuteQuery(
                        $"SELECT `Order Details`.OrderID FROM `Order Details` " +
                        $"GROUP BY `Order Details`.OrderID HAVING {subtotal} > 5000")
                    .Rows.Select(r => Convert.ToInt32(r[0])).OrderBy(x => x).ToList();
                Assert.Equal(inline, viaView);

                // The comparison above proves nothing if the HAVING dropped everything or nothing.
                Assert.NotEmpty(viaView);
                Assert.True(viaView.Count < 830, $"HAVING filtered nothing: {viaView.Count} groups.");
            }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A column list names the view's columns in turn: each output column row takes its name as its alias, in place of
    // any the select list gives, and a * is stored as the columns it stands for, qualified by their table. The rows are
    // the ones ACE stores for the same statements (verified, reading ACE's MSysQueries rows back).
    [Theory]
    [InlineData("SELECT CustomerID, CompanyName FROM Customers", "A,B", "CustomerID AS A|CompanyName AS B")]
    [InlineData("SELECT CustomerID AS X, CompanyName FROM Customers", "A,B", "CustomerID AS A|CompanyName AS B")]
    [InlineData("SELECT * FROM Shippers", "A,B,C", "Shippers.ShipperID AS A|Shippers.CompanyName AS B|Shippers.Phone AS C")]
    public void A_column_list_names_the_views_columns(string body, string names, string rows)
    {
        string path = Fresh();
        try
        {
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
                new QueryEngine(db).ExecuteNonQuery($"CREATE VIEW V ({names.Replace(",", ", ")}) AS {body}");

            using (var db = JetDatabase.Open(path))
            {
                var e = new QueryEngine(db);
                var stored = e.ExecuteQuery(
                    "SELECT q.Expression, q.Name1 FROM MSysQueries AS q INNER JOIN MSysObjects AS o ON q.ObjectId = o.Id " +
                    "WHERE o.Name = 'V' AND q.Attribute = 6").Rows.Select(r => $"{r[0]} AS {r[1]}");
                Assert.Equal(rows, string.Join("|", stored));
                Assert.Equal(names, string.Join(",", e.ExecuteQuery("SELECT TOP 1 * FROM V").ColumnNames));
            }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A list naming more or fewer columns than the query returns is refused, a * counting as its table's columns, and
    // no view is stored (verified vs ACE).
    [Theory]
    [InlineData("CREATE VIEW V (A) AS SELECT CustomerID, CompanyName FROM Customers")]
    [InlineData("CREATE VIEW V (A, B, C) AS SELECT CustomerID, CompanyName FROM Customers")]
    [InlineData("CREATE VIEW V (A) AS SELECT * FROM Shippers")]
    public void A_column_list_of_the_wrong_length_is_refused(string sql)
    {
        string path = Fresh();
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var ex = Assert.Throws<InvalidOperationException>(() => new QueryEngine(db).ExecuteNonQuery(sql));
            Assert.Equal("The number of aliases specified shall be the same as the number of output columns.", ex.Message);
            Assert.Null(db.Catalog.FindQuery("V"));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // ACE resolves a view's sources when it creates it: one it cannot find — in the FROM, a join, a subquery, or
    // through a view that reads it — refuses the CREATE, before a column list is counted (verified vs ACE).
    [Theory]
    [InlineData("CREATE VIEW V AS SELECT * FROM NoSuchTable", "NoSuchTable")]
    [InlineData("CREATE VIEW V AS SELECT * FROM Customers INNER JOIN NoSuch ON Customers.CustomerID = NoSuch.X", "NoSuch")]
    [InlineData("CREATE VIEW V AS SELECT * FROM Customers WHERE EXISTS (SELECT * FROM NoSuch)", "NoSuch")]
    [InlineData("CREATE VIEW V AS SELECT * FROM Customers WHERE CustomerID IN (SELECT CustomerID FROM NoSuch)", "NoSuch")]
    [InlineData("CREATE VIEW V (A) AS SELECT CustomerID, CompanyName FROM NoSuchTable", "NoSuchTable")]
    [InlineData("CREATE VIEW V AS SELECT * FROM V", "V")]
    public void A_view_over_a_missing_source_is_refused(string sql, string missing)
    {
        string path = Fresh();
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var ex = Assert.Throws<LibRed.Sql.Binding.SqlBindException>(() => new QueryEngine(db).ExecuteNonQuery(sql));
            Assert.Equal(LibRed.Sql.Binding.SqlBindException.InputNotFound(missing), ex.Message);
            Assert.Null(db.Catalog.FindQuery("V"));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A view over a view that reads a dropped one is refused for the dropped one (verified vs ACE).
    [Fact]
    public void A_view_over_a_view_whose_source_is_gone_is_refused()
    {
        string path = Fresh();
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var e = new QueryEngine(db);
            e.ExecuteNonQuery("CREATE TABLE T (K LONG)");
            e.ExecuteNonQuery("CREATE VIEW V1 AS SELECT * FROM T");
            e.ExecuteNonQuery("CREATE VIEW V2 AS SELECT * FROM V1");
            e.ExecuteNonQuery("DROP VIEW V1");
            var ex = Assert.Throws<LibRed.Sql.Binding.SqlBindException>(() => e.ExecuteNonQuery("CREATE VIEW V3 AS SELECT * FROM V2"));
            Assert.Equal(LibRed.Sql.Binding.SqlBindException.InputNotFound("V1"), ex.Message);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void View_name_colliding_with_an_object_throws()
    {
        string path = Fresh();
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            // Northwind already has a Customers table.
            var ex = Assert.Throws<SchemaObjectExistsException>(() =>
                new QueryEngine(db).ExecuteNonQuery("CREATE VIEW `Customers` AS SELECT `CustomerID` FROM `Customers`"));
            Assert.Equal("Object 'Customers' already exists.", ex.Message);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A view collides only with the tables, queries and linked tables of the Tables container, as in ACE — a
    // relationship lives in another container, so its name is free for a view.
    [Fact]
    public void View_may_take_a_relationships_name()
    {
        string path = Fresh();
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var e = new QueryEngine(db);
            e.ExecuteNonQuery("CREATE TABLE `Widget` (`Id` INTEGER PRIMARY KEY, `ShipperID` INTEGER, " +
                              "CONSTRAINT `WidgetShipper` FOREIGN KEY (`ShipperID`) REFERENCES `Shippers` (`ShipperID`))");
            e.ExecuteNonQuery("CREATE VIEW `WidgetShipper` AS SELECT `Id` FROM `Widget`");
            Assert.Empty(e.ExecuteQuery("SELECT * FROM `WidgetShipper`").Rows);
        }
        finally { TemporaryDatabase.Delete(path); }
    }
}