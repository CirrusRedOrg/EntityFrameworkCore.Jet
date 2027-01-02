using LibRed;
using LibRed.Engine;
using Xunit;

namespace LibRed.Engine.Tests;

// LibRed enforces CHECK constraints on INSERT and UPDATE: a row is rejected only when a check evaluates to
// explicitly FALSE (NULL/unknown passes). Checks may reference the row's columns and use subqueries.
public class CheckConstraintEnforcementTests : TempDatabaseTest
{
    private static QueryEngine Fresh()
    {
        string path = TemporaryDatabase.CopyPath(Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "chk-");
        return new QueryEngine(TemporaryDatabase.OpenTracked(path, readOnly: false));
    }

    [Fact]
    public void Simple_check_is_enforced_on_insert()
    {
        var e = Fresh();
        e.ExecuteNonQuery("CREATE TABLE tblInvoices ( ID LONG PRIMARY KEY, Amount DOUBLE, CONSTRAINT CheckAmount CHECK (Amount > 0) )");
        e.ExecuteNonQuery("INSERT INTO tblInvoices (ID, Amount) VALUES (1, 50)");    // passes
        var ex = Assert.Throws<InvalidOperationException>(() =>
            e.ExecuteNonQuery("INSERT INTO tblInvoices (ID, Amount) VALUES (2, -5)")); // violates
        Assert.Contains("CheckAmount", ex.Message);
    }

    [Fact]
    public void Check_is_enforced_on_update()
    {
        var e = Fresh();
        e.ExecuteNonQuery("CREATE TABLE tblInvoices ( ID LONG PRIMARY KEY, Amount DOUBLE, CONSTRAINT CheckAmount CHECK (Amount > 0) )");
        e.ExecuteNonQuery("INSERT INTO tblInvoices (ID, Amount) VALUES (1, 50)");
        var error = Assert.Throws<InvalidOperationException>(() =>
            e.ExecuteNonQuery("UPDATE tblInvoices SET Amount = -1 WHERE ID = 1"));
        Assert.Contains("CheckAmount", error.Message);
        e.ExecuteNonQuery("UPDATE tblInvoices SET Amount = 75 WHERE ID = 1"); // valid update succeeds
        Assert.Equal(75.0, Convert.ToDouble(e.ExecuteQuery("SELECT Amount FROM tblInvoices WHERE ID = 1").Rows.Single()[0]));
    }

    // A row that breaks two rules is refused by its CHECK before any index, and otherwise by the first index, in the
    // table's index order, that refuses it. ACE 16 (measured, these tables — the constraints added in this order —
    // these rows and statements, each in a session of its own): a CHECK beside a missing parent or a duplicate reports
    // the CHECK (3316); a missing parent beside a duplicate in the unique index that follows the relationship's
    // reports the parent (3201); a duplicate primary key beside a missing parent reports the duplicate (3022).
    [Theory]
    [InlineData("INSERT INTO C2 VALUES (11, 7, 11, 5000, 'a')", "validation rule 'ckW'")]
    [InlineData("INSERT INTO C2 VALUES (11, 7, 1, 5, 'a')", "foreign key 'fkC2'")]
    [InlineData("INSERT INTO C2 VALUES (1, 7, 11, 5, 'a')", "the same primary key")]
    [InlineData("INSERT INTO C2 VALUES (11, 1, 1, 5000, 'a')", "validation rule 'ckW'")]
    [InlineData("UPDATE C2 SET Pid = 7, W = 5000 WHERE Id = 2", "validation rule 'ckW'")]
    [InlineData("UPDATE C2 SET Pid = 7, X = 1 WHERE Id = 2", "foreign key 'fkC2'")]
    [InlineData("UPDATE C2 SET Id = 1, Pid = 7 WHERE Id = 2", "the same primary key")]
    [InlineData("UPDATE C2 SET X = 1, W = 5000 WHERE Id = 2", "validation rule 'ckW'")]
    public void A_row_breaking_two_rules_is_refused_by_its_CHECK_first_and_then_by_the_first_index_in_order(string statement, string rule)
    {
        var e = Fresh();
        e.ExecuteNonQuery("CREATE TABLE P (Id LONG CONSTRAINT pkP PRIMARY KEY)");
        e.ExecuteNonQuery("CREATE TABLE C2 (Id LONG CONSTRAINT pkC2 PRIMARY KEY, Pid LONG, X LONG, W LONG, T TEXT(10))");
        e.ExecuteNonQuery("ALTER TABLE C2 ADD CONSTRAINT fkC2 FOREIGN KEY (Pid) REFERENCES P (Id)");
        e.ExecuteNonQuery("ALTER TABLE C2 ADD CONSTRAINT uqX UNIQUE (X)");
        e.ExecuteNonQuery("ALTER TABLE C2 ADD CONSTRAINT ckW CHECK (W < 1000)");
        e.ExecuteNonQuery("INSERT INTO P VALUES (1)");
        e.ExecuteNonQuery("INSERT INTO P VALUES (2)");
        e.ExecuteNonQuery("INSERT INTO C2 VALUES (1, 1, 1, 5, 'a')");
        e.ExecuteNonQuery("INSERT INTO C2 VALUES (2, 2, 2, 5, 'b')");

        // The rule that refuses, named in LibRed's own wording of the three errors.
        Assert.Contains(rule, Assert.ThrowsAny<InvalidOperationException>(() => e.ExecuteNonQuery(statement)).Message);
        Assert.Equal("1,1,1,5,a ; 2,2,2,5,b", string.Join(" ; ",
            e.ExecuteQuery("SELECT Id, Pid, X, W, T FROM C2 ORDER BY Id").Rows.Select(r => string.Join(",", r))));
    }

    [Fact]
    public void Null_value_passes_the_check()
    {
        var e = Fresh();
        e.ExecuteNonQuery("CREATE TABLE tblInvoices ( ID LONG PRIMARY KEY, Amount DOUBLE, CONSTRAINT CheckAmount CHECK (Amount > 0) )");
        // Amount omitted → NULL; (NULL > 0) is unknown, which passes.
        e.ExecuteNonQuery("INSERT INTO tblInvoices (ID) VALUES (1)");
        Assert.Null(e.ExecuteQuery("SELECT Amount FROM tblInvoices WHERE ID = 1").Rows.Single()[0]);
    }

    [Fact]
    public void Subquery_check_is_enforced()
    {
        var e = Fresh();
        e.ExecuteNonQuery("CREATE TABLE tblCreditLimit ( Lmt DOUBLE )");
        e.ExecuteNonQuery("INSERT INTO tblCreditLimit VALUES (100)");
        e.ExecuteNonQuery("CREATE TABLE tblCustomers ( CustomerID LONG PRIMARY KEY, CustomerLimit DOUBLE, " +
            "CONSTRAINT LimitRule CHECK (CustomerLimit <= (SELECT Lmt FROM tblCreditLimit)) )");

        e.ExecuteNonQuery("INSERT INTO tblCustomers (CustomerID, CustomerLimit) VALUES (1, 80)");   // 80 <= 100 → ok
        var ex = Assert.Throws<InvalidOperationException>(() =>
            e.ExecuteNonQuery("INSERT INTO tblCustomers (CustomerID, CustomerLimit) VALUES (2, 200)")); // 200 <= 100 → false
        Assert.Contains("LimitRule", ex.Message);

        // The docs scenario: updating above the limit fails, at/below succeeds.
        var updateError = Assert.Throws<InvalidOperationException>(() =>
            e.ExecuteNonQuery("UPDATE tblCustomers SET CustomerLimit = 200 WHERE CustomerID = 1"));
        Assert.Contains("LimitRule", updateError.Message);
        e.ExecuteNonQuery("UPDATE tblCustomers SET CustomerLimit = 100 WHERE CustomerID = 1");
    }

    // ACE refuses this CREATE TABLE with "Syntax error in CHECK constraint clause." (measured), so the check never
    // reaches a row.
    [Fact]
    public void Check_with_trailing_unparsed_tokens_is_refused_when_created()
    {
        // ACE refuses this exact statement as a syntax error in the CHECK clause (measured).
        var e = Fresh();
        Assert.Throws<LibRed.Sql.Parsing.SqlParseException>(() =>
            e.ExecuteNonQuery("CREATE TABLE T (ID LONG PRIMARY KEY, Amount DOUBLE, " +
                "CONSTRAINT CheckAmount CHECK (Amount > 0 unexpected))"));
    }

    // ACE 16, the calculated column added through DAO and the CHECK through SQL (measured): the second INSERT and the
    // UPDATE are refused with 3316 naming ckK, and the table keeps the one row 1, 2, 4.
    [Fact]
    public void Check_reading_a_calculated_column_is_enforced()
    {
        var e = Fresh();
        e.ExecuteNonQuery("CREATE TABLE K (Id LONG CONSTRAINT pkK PRIMARY KEY, A LONG, C LONG AS ([A]*2))");
        e.ExecuteNonQuery("ALTER TABLE K ADD CONSTRAINT ckK CHECK (C < 10)");
        e.ExecuteNonQuery("INSERT INTO K (Id, A) VALUES (1, 2)");
        var insert = Assert.Throws<InvalidOperationException>(() => e.ExecuteNonQuery("INSERT INTO K (Id, A) VALUES (2, 7)"));
        Assert.Equal("One or more values are prohibited by the validation rule 'ckK' set for 'K'. "
            + "Enter a value that the expression for this field can accept.", insert.Message);
        var update = Assert.Throws<InvalidOperationException>(() => e.ExecuteNonQuery("UPDATE K SET A = 8 WHERE Id = 1"));
        Assert.Equal(insert.Message, update.Message);
        object?[] row = Assert.Single(e.ExecuteQuery("SELECT Id, A, C FROM K").Rows);
        Assert.Equal([1, 2, 4], row.Select(Convert.ToInt32));
    }

    // An UPDATE that writes no column the expression reads leaves the stored result, and the CHECK reads that one. ACE 16
    // (measured, the row written before the CHECK): SET B = 1, SET Id = Id and SET A = A are refused, SET A = 2 and then
    // SET B = 2 pass, leaving 1, 2, 2, 4.
    [Fact]
    public void Check_reads_the_stored_result_of_a_calculated_column_an_update_does_not_recompute()
    {
        var e = Fresh();
        e.ExecuteNonQuery("CREATE TABLE K (Id LONG CONSTRAINT pkK PRIMARY KEY, A LONG, B LONG, C LONG AS ([A]*2))");
        e.ExecuteNonQuery("INSERT INTO K (Id, A, B) VALUES (1, 7, 0)");
        e.ExecuteNonQuery("ALTER TABLE K ADD CONSTRAINT ckK CHECK (C < 10)");
        foreach (string update in (string[])["UPDATE K SET B = 1 WHERE Id = 1", "UPDATE K SET Id = Id", "UPDATE K SET A = A"])
            Assert.Contains("'ckK'", Assert.Throws<InvalidOperationException>(() => e.ExecuteNonQuery(update)).Message);
        e.ExecuteNonQuery("UPDATE K SET A = 2");
        e.ExecuteNonQuery("UPDATE K SET B = 2");
        Assert.Equal([1, 2, 2, 4], Assert.Single(e.ExecuteQuery("SELECT Id, A, B, C FROM K").Rows).Select(Convert.ToInt32));
    }

    // A Memo-backed result (400 bytes of UTF-16, too long to stay in the row). ACE 16 (measured): S of 100 characters
    // passes, 200 is refused on INSERT and on UPDATE.
    [Fact]
    public void Check_reading_a_memo_calculated_column_is_enforced()
    {
        var e = Fresh();
        e.ExecuteNonQuery("CREATE TABLE K (Id LONG CONSTRAINT pkK PRIMARY KEY, S TEXT(255), C MEMO AS ([S] & [S]))");
        e.ExecuteNonQuery("ALTER TABLE K ADD CONSTRAINT ckK CHECK (Len(C) < 300)");
        e.ExecuteNonQuery($"INSERT INTO K (Id, S) VALUES (1, '{new string('x', 100)}')");
        Assert.Contains("'ckK'", Assert.Throws<InvalidOperationException>(() =>
            e.ExecuteNonQuery($"INSERT INTO K (Id, S) VALUES (2, '{new string('y', 200)}')")).Message);
        Assert.Contains("'ckK'", Assert.Throws<InvalidOperationException>(() =>
            e.ExecuteNonQuery($"UPDATE K SET S = '{new string('y', 200)}' WHERE Id = 1")).Message);
        Assert.Equal(200, Assert.IsType<string>(Assert.Single(e.ExecuteQuery("SELECT C FROM K").Rows)[0]).Length);
    }

    // The CHECK reads the result as the row stores it: a Text result cut to the 243 characters a TEXT(255) holds. ACE 16
    // (measured): Len(C) < 300 lets a 400-character result in, and Len(C) <> 243 refuses it.
    [Fact]
    public void Check_reads_a_text_calculated_result_as_stored()
    {
        var e = Fresh();
        e.ExecuteNonQuery("CREATE TABLE K (Id LONG CONSTRAINT pkK PRIMARY KEY, S TEXT(255), C TEXT(255) AS ([S] & [S]))");
        e.ExecuteNonQuery("ALTER TABLE K ADD CONSTRAINT ckK CHECK (Len(C) < 300)");
        e.ExecuteNonQuery($"INSERT INTO K (Id, S) VALUES (1, '{new string('y', 200)}')");
        Assert.Equal(243, Assert.IsType<string>(Assert.Single(e.ExecuteQuery("SELECT C FROM K").Rows)[0]).Length);

        e.ExecuteNonQuery("ALTER TABLE K DROP CONSTRAINT ckK");
        e.ExecuteNonQuery("ALTER TABLE K ADD CONSTRAINT ckK CHECK (Len(C) <> 243)");
        Assert.Contains("'ckK'", Assert.Throws<InvalidOperationException>(() =>
            e.ExecuteNonQuery($"INSERT INTO K (Id, S) VALUES (2, '{new string('y', 200)}')")).Message);
    }
}
