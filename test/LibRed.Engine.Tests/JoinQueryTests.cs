using LibRed;
using LibRed.Engine;
using LibRed.Engine.Execution;
using Xunit;

namespace LibRed.Engine.Tests;

public class JoinQueryTests
{
    private static readonly string Northwind = Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb");

    private static List<object?[]> Query(string sql, out IReadOnlyList<string> columns)
    {
        using var db = JetDatabase.Open(Northwind);
        var rs = new QueryEngine(db).ExecuteQuery(sql);
        columns = rs.ColumnNames;
        return rs.Rows.ToList();
    }

    [Fact]
    public void Order_by_descending()
    {
        var rows = Query("SELECT CategoryName FROM Categories ORDER BY CategoryName DESC", out _);
        Assert.Equal("Seafood", rows[0][0]);
        Assert.Equal("Beverages", rows[^1][0]);
    }

    [Fact]
    public void Mod_operator_in_where()
    {
        var rows = Query("SELECT ProductID FROM Products WHERE ProductID MOD 17 = 5", out _);
        Assert.Equal([5, 22, 39, 56, 73], rows.Select(r => (int)r[0]!).OrderBy(x => x));
    }

    [Fact]
    public void Inner_join_with_aliases_and_qualified_columns()
    {
        var rows = Query(
            "SELECT p.ProductName, c.CategoryName FROM Products AS p " +
            "INNER JOIN Categories AS c ON p.CategoryID = c.CategoryID WHERE p.ProductID = 1",
            out var columns);

        Assert.Equal(["ProductName", "CategoryName"], columns);
        var only = Assert.Single(rows);
        Assert.Equal("Chai", only[0]);
        Assert.Equal("Beverages", only[1]);
    }

    [Fact]
    public void Left_join_over_a_derived_table()
    {
        // The full EF-generated query: LEFT JOIN to a subquery (Order Details INNER JOIN Orders),
        // with backtick identifiers, MOD, a projection alias, and a multi-key ORDER BY.
        const string sql = """
            SELECT `p`.`ProductID`, `p`.`ProductName`, `p`.`UnitPrice`, `s`.`OrderID`, `s`.`ProductID`, `s`.`Quantity`, `s`.`OrderID0`, `s`.`OrderDate`
            FROM `Products` AS `p`
            LEFT JOIN (
                SELECT `o`.`OrderID`, `o`.`ProductID`, `o`.`Quantity`, `o0`.`OrderID` AS `OrderID0`, `o0`.`OrderDate`
                FROM `Order Details` AS `o`
                INNER JOIN `Orders` AS `o0` ON `o`.`OrderID` = `o0`.`OrderID`
            ) AS `s` ON `p`.`ProductID` = `s`.`ProductID`
            WHERE (`p`.`ProductID` MOD 17) = 5 AND `p`.`UnitPrice` < 20.0
            ORDER BY `p`.`ProductID`, `s`.`OrderID`, `s`.`ProductID`
            """;

        var rows = Query(sql, out var columns);

        // The two ProductIDs are told apart by their tables, as ACE names them for this query (verified vs ACE).
        Assert.Equal(["p.ProductID", "ProductName", "UnitPrice", "OrderID", "s.ProductID", "Quantity", "OrderID0", "OrderDate"], columns);

        // Only products 39 and 73 satisfy (id MOD 17 = 5) AND (price < 20).
        Assert.Equal([39, 73], rows.Select(r => (int)r[0]!).Distinct().OrderBy(x => x));
        Assert.All(rows, r => Assert.Equal(r[0], r[4])); // join key: p.ProductID == s.ProductID

        // Ordered by p.ProductID then s.OrderID.
        var keys = rows.Select(r => ((int)r[0]!, (int)r[3]!)).ToList();
        Assert.Equal(keys.OrderBy(k => k.Item1).ThenBy(k => k.Item2), keys);

        // OrderID0 (the alias from the inner Orders join) equals OrderID for every matched row.
        Assert.All(rows, r => Assert.Equal(r[3], r[6]));
    }

    private static QueryEngine LinqDataTypes(JetDatabase db)
    {
        var e = new QueryEngine(db);
        e.ExecuteNonQuery("CREATE TABLE LinqDataTypes (ID int, MoneyValue decimal(10,4), DateTimeValue datetime, DateTimeValue2 datetime, "
            + "BoolValue bit, GuidValue uniqueidentifier, BinaryValue OleObject NULL, SmallIntValue smallint, IntValue int NULL, "
            + "BigIntValue long NULL, StringValue Text(50) NULL)");
        string[] strings = ["NULL", "''", "'1'", "'2'", "'3'", "'4'", "'5'", "'6'", "'7'", "'8'", "'9'", "'0'"];
        string[] bools = ["True", "False", "True", "False", "True", "False", "True", "False", "True", "False", "True", "True"];
        for (int i = 0; i < 12; i++)
            e.ExecuteNonQuery($"INSERT INTO LinqDataTypes (ID, BoolValue, SmallIntValue, StringValue) VALUES ({i + 1}, {bools[i]}, {i + 1}, {strings[i]})");
        return e;
    }

    [Fact]
    public void A_join_whose_left_side_has_no_rows_does_not_evaluate_its_right_side()
    {
        // linq2db's Issue2608 statement and data. [f]'s NOT IN reads '' as a number, a type mismatch, but the
        // contradictory [x] predicates leave no row to join it to. ACE runs this exact statement and returns no
        // rows (measured over OLE DB), while it refuses the same NOT IN on [f] alone.
        const string sql = """
            SELECT
            	[f].[StringValue]
            FROM
            	((([LinqDataTypes] [x]
            		INNER JOIN [LinqDataTypes] [o] ON ([x].[IntValue] = [o].[IntValue] OR [x].[IntValue] IS NULL AND [o].[IntValue] IS NULL))
            		INNER JOIN [LinqDataTypes] [u] ON ([o].[IntValue] = [u].[IntValue] OR [o].[IntValue] IS NULL AND [u].[IntValue] IS NULL))
            		INNER JOIN [LinqDataTypes] [r] ON (([u].[IntValue] = [r].[IntValue] OR [u].[IntValue] IS NULL AND [r].[IntValue] IS NULL) AND [r].[BoolValue] = False))
            		INNER JOIN [LinqDataTypes] [f] ON ([r].[IntValue] = [f].[IntValue] OR [r].[IntValue] IS NULL AND [f].[IntValue] IS NULL)
            WHERE
            	[x].[BoolValue] = False AND
            	[x].[IntValue] = @code AND
            	[x].[IntValue] = @site AND
            	[o].[BoolValue] = False AND
            	[u].[BoolValue] = False AND
            	([f].[StringValue] NOT IN (11, 18, 19, 20, 21, 22, 23, 24, 26, 29, 28) OR [f].[StringValue] IS NULL)
            """;
        string path = TemporaryDatabase.CopyPath(Northwind, "emptyleft-");
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            QueryEngine e = LinqDataTypes(db);
            var parameters = new Dictionary<string, object?> { ["code"] = 1, ["site"] = 2 };

            Assert.Empty(e.ExecuteQuery(sql, parameters).Rows);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // DELIBERATE DIVERGENCE FROM ACE (owner's decision, 2026-12-02; see the README's SQL section): the unmatched side of
    // an outer join is Null in a Yes/No column too, as the SQL standard pads it - in the select list, DISTINCT, ORDER BY
    // and GROUP BY alike. ACE returns False there, and refuses the GROUP BY. Do not change these expectations to ACE's.
    [Fact]
    public void A_YesNo_column_on_the_unmatched_side_of_an_outer_join_is_Null_as_in_standard_SQL()
    {
        string path = TemporaryDatabase.CopyPath(Northwind, "yesnopad-");
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            QueryEngine e = LinqDataTypes(db);
            e.ExecuteNonQuery("CREATE TABLE Parent (ParentID int)");
            for (int i = 1; i <= 7; i++)
                e.ExecuteNonQuery($"INSERT INTO Parent (ParentID) VALUES ({i})");

            // Parents 1-4 match IDs 9-12 (True, False, True, True); 5-7 match nothing. The negation sorts True first,
            // then False, then the Nulls, last under DESC.
            var rows = e.ExecuteQuery("""
                SELECT DISTINCT [p].[ParentID], [t].[BoolValue]
                FROM [Parent] [p]
                    LEFT JOIN [LinqDataTypes] [t] ON ([p].[ParentID] + 8 = [t].[ID])
                ORDER BY -[t].[BoolValue] DESC, [p].[ParentID]
                """).Rows.Select(r => ((int)r[0]!, (bool?)r[1])).ToList();
            Assert.Equal([(1, true), (3, true), (4, true), (2, false), (5, null), (6, null), (7, null)], rows);

            // Sorted by the column itself, the Nulls come first.
            rows = e.ExecuteQuery("""
                SELECT [p].[ParentID], [t].[BoolValue]
                FROM [Parent] [p]
                    LEFT JOIN [LinqDataTypes] [t] ON ([p].[ParentID] + 8 = [t].[ID])
                ORDER BY [t].[BoolValue], [p].[ParentID]
                """).Rows.Select(r => ((int)r[0]!, (bool?)r[1])).ToList();
            Assert.Equal([(5, null), (6, null), (7, null), (1, true), (3, true), (4, true), (2, false)], rows);

            // Grouped by the column, the Nulls are a group of their own.
            var groups = e.ExecuteQuery("""
                SELECT [t].[BoolValue], COUNT(*)
                FROM [Parent] [p]
                    LEFT JOIN [LinqDataTypes] [t] ON ([p].[ParentID] + 8 = [t].[ID])
                GROUP BY [t].[BoolValue]
                ORDER BY [t].[BoolValue]
                """).Rows.Select(r => ((bool?)r[0], Convert.ToInt32(r[1], System.Globalization.CultureInfo.InvariantCulture))).ToList();
            Assert.Equal([(null, 3), (true, 3), (false, 1)], groups);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // DELIBERATE DIVERGENCE FROM ACE, as above: the queries YesNoComparisonAccessTests compared with ACE until LibRed
    // kept the padded Null, on its tables. L's rows 3 and 4 have no match in YS. ACE gives False for each Null here, and
    // refuses each GROUP BY on YS.F or YS.G.
    [Theory]
    [MemberData(nameof(PaddedYesNoQueries))]
    public void A_YesNo_column_on_the_unmatched_side_of_an_outer_join_is_Null_in_every_part_of_a_query(string sql, object?[][] expected)
    {
        string path = TemporaryDatabase.CopyPath(Northwind, "yesnopad-");
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var e = new QueryEngine(db);
            foreach (string statement in (string[])
                [
                    "CREATE TABLE S (ID LONG PRIMARY KEY, Y YESNO)", "INSERT INTO S VALUES (1, True)", "INSERT INTO S VALUES (2, False)",
                    "CREATE TABLE YS (ID LONG PRIMARY KEY, F YESNO, G YESNO, T TEXT(10), N LONG)",
                    "INSERT INTO YS VALUES (1, True, False, 'a', 5)", "INSERT INTO YS VALUES (2, False, True, NULL, NULL)",
                    "CREATE TABLE L (ID LONG PRIMARY KEY)", "INSERT INTO L VALUES (1)", "INSERT INTO L VALUES (2)",
                    "INSERT INTO L VALUES (3)", "INSERT INTO L VALUES (4)",
                    "CREATE VIEW VOJ AS SELECT L.ID, YS.F, YS.T FROM L LEFT JOIN YS ON L.ID = YS.ID",
                ])
                e.ExecuteNonQuery(statement);

            Assert.Equal(expected, e.ExecuteQuery(sql).Rows.ToArray());
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    public static TheoryData<string, object?[][]> PaddedYesNoQueries()
    {
        const string oj = "FROM L LEFT JOIN YS ON L.ID = YS.ID";
        (string Sql, object?[][] Rows)[] cases =
        [
            ($"SELECT L.ID, YS.F, YS.G, YS.T, YS.N {oj} ORDER BY L.ID",
                [[1, true, false, "a", 5], [2, false, true, null, null], [3, null, null, null, null], [4, null, null, null, null]]),
            ($"SELECT * {oj} ORDER BY L.ID",
                [[1, 1, true, false, "a", 5], [2, 2, false, true, null, null], [3, null, null, null, null, null], [4, null, null, null, null, null]]),
            ($"SELECT YS.* {oj} ORDER BY L.ID",
                [[1, true, false, "a", 5], [2, false, true, null, null], [null, null, null, null, null], [null, null, null, null, null]]),
            ($"SELECT L.ID, IIF(YS.F IS NULL, 'n', 'v') {oj} ORDER BY L.ID", [[1, "v"], [2, "v"], [3, "n"], [4, "n"]]),
            // & takes a Null as '', as in ACE.
            ($"SELECT L.ID, YS.F & '' {oj} ORDER BY L.ID", [[1, "-1"], [2, "0"], [3, ""], [4, ""]]),
            ($"SELECT L.ID, YS.F + 0 {oj} ORDER BY L.ID", [[1, -1], [2, 0], [3, null], [4, null]]),
            ($"SELECT L.ID, YS.F {oj} WHERE YS.F IS NULL ORDER BY L.ID", [[3, null], [4, null]]),
            ($"SELECT L.ID, YS.F {oj} ORDER BY YS.F, L.ID", [[3, null], [4, null], [1, true], [2, false]]),
            ($"SELECT L.ID, YS.F {oj} ORDER BY YS.F DESC, L.ID", [[2, false], [1, true], [3, null], [4, null]]),
            ($"SELECT L.ID {oj} ORDER BY YS.F, L.ID DESC", [[4], [3], [1], [2]]),
            ($"SELECT L.ID, YS.F AS X {oj} ORDER BY YS.F, L.ID", [[3, null], [4, null], [1, true], [2, false]]),
            ($"SELECT TOP 1 L.ID {oj} ORDER BY YS.F DESC, L.ID DESC", [[2]]),
            ($"SELECT DISTINCT YS.F {oj}", [[true], [false], [null]]),
            ($"SELECT DISTINCT YS.F, YS.T {oj}", [[true, "a"], [false, null], [null, null]]),
            ($"SELECT D.ID, D.F FROM (SELECT L.ID, YS.F {oj}) AS D ORDER BY D.ID", [[1, true], [2, false], [3, null], [4, null]]),
            ($"SELECT E.ID, E.F FROM (SELECT D.ID, D.F FROM (SELECT L.ID, YS.F {oj}) AS D) AS E ORDER BY E.ID",
                [[1, true], [2, false], [3, null], [4, null]]),
            ("SELECT * FROM VOJ ORDER BY ID", [[1, true, "a"], [2, false, null], [3, null, null], [4, null, null]]),
            ("SELECT L.ID, YS.F FROM YS RIGHT JOIN L ON L.ID = YS.ID ORDER BY L.ID", [[1, true], [2, false], [3, null], [4, null]]),
            ("SELECT L.ID, YS.F FROM L LEFT JOIN YS ON (L.ID = YS.ID AND YS.F = True) ORDER BY L.ID",
                [[1, true], [2, null], [3, null], [4, null]]),
            ("SELECT L.ID, YS.F, S.ID FROM (L LEFT JOIN YS ON L.ID = YS.ID) LEFT JOIN S ON YS.F = S.Y ORDER BY L.ID, S.ID",
                [[1, true, 1], [2, false, 2], [3, null, null], [4, null, null]]),
            ($"SELECT YS.F, COUNT(*) {oj} GROUP BY YS.F", [[null, 2], [true, 1], [false, 1]]),
            ($"SELECT YS.G, COUNT(*) {oj} GROUP BY YS.G", [[null, 2], [true, 1], [false, 1]]),
            ($"SELECT L.ID, YS.F {oj} GROUP BY L.ID, YS.F ORDER BY L.ID", [[1, true], [2, false], [3, null], [4, null]]),
            ($"SELECT L.ID {oj} GROUP BY L.ID, YS.F HAVING YS.F IS NULL ORDER BY L.ID", [[3], [4]]),
        ];
        var data = new TheoryData<string, object?[][]>();
        foreach ((string sql, object?[][] rows) in cases)
            data.Add(sql, rows);
        return data;
    }

    [Fact]
    public void A_right_join_whose_left_side_has_no_rows_keeps_every_right_row()
    {
        string path = TemporaryDatabase.CopyPath(Northwind, "emptyleft-");
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            QueryEngine e = LinqDataTypes(db);
            var rows = e.ExecuteQuery(
                "SELECT [x].[ID], [f].[ID] FROM (SELECT * FROM [LinqDataTypes] WHERE [ID] < 0) AS [x] "
                + "RIGHT JOIN [LinqDataTypes] [f] ON ([x].[IntValue] = [f].[IntValue] OR [x].[IntValue] IS NULL AND [f].[IntValue] IS NULL)")
                .Rows.ToList();

            Assert.All(rows, r => Assert.Null(r[0]));
            Assert.Equal(Enumerable.Range(1, 12), rows.Select(r => (int)r[1]!).Order());
        }
        finally { TemporaryDatabase.Delete(path); }
    }
}
