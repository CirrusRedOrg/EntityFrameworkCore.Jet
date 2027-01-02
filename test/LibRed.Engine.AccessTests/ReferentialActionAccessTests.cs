using System.Data.OleDb;
using LibRed;
using LibRed.Engine;
using Xunit;

namespace LibRed.Engine.Tests;

// The ACE half of ReferentialActionTests: the two cascade shapes LibRed cannot decide on its own — a table
// whose parent and child ends are the SAME table, so a cascaded row is also a row the statement itself is
// updating, and a cascade that has to carry on into a grandchild. The same statements run through ACE and
// through LibRed on copies of one file, and the rows are read back through ACE either way, so a row that
// disagrees with its index shows up as a seek that misses.
[Collection(AceCollection.Name)]
public class ReferentialActionAccessTests(ITestOutputHelper output) : TempDatabaseTest
{
    private static string Northwind => Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb");

    private static readonly string[] SelfReference =
    [
        "CREATE TABLE Emp (Id LONG CONSTRAINT pk PRIMARY KEY, MgrId LONG, "
        + "CONSTRAINT fk FOREIGN KEY (MgrId) REFERENCES Emp (Id) ON UPDATE CASCADE)",
        "INSERT INTO Emp (Id, MgrId) VALUES (1, NULL)",
        "INSERT INTO Emp (Id, MgrId) VALUES (2, 1)",
        "UPDATE Emp SET Id = Id + 100",
    ];

    private static readonly string[] TwoLevels =
    [
        "CREATE TABLE P (Id LONG CONSTRAINT pkP PRIMARY KEY)",
        "CREATE TABLE C (Id LONG CONSTRAINT pkC PRIMARY KEY, PId LONG, "
        + "CONSTRAINT fkC FOREIGN KEY (PId) REFERENCES P (Id) ON UPDATE CASCADE)",
        "CREATE TABLE G (Id LONG CONSTRAINT pkG PRIMARY KEY, CId LONG, "
        + "CONSTRAINT fkG FOREIGN KEY (CId) REFERENCES C (Id) ON UPDATE CASCADE)",
        "INSERT INTO P (Id) VALUES (1)",
        "INSERT INTO C (Id, PId) VALUES (10, 1)",
        "INSERT INTO G (Id, CId) VALUES (100, 10)",
        "UPDATE P SET Id = 5",
    ];

    [Fact]
    public void A_self_referencing_cascade_update_leaves_what_ace_leaves()
    {
        string ace = Apply(SelfReference, throughAce: true);
        string libred = Apply(SelfReference, throughAce: false);

        // Read back through ACE: the rows, then the FK index, which is where a row rewritten from the pre-cascade
        // snapshot parts company with the entry the cascade already moved.
        string aceRows = Read(ace, "SELECT Id, MgrId FROM Emp ORDER BY Id");
        string libredRows = Read(libred, "SELECT Id, MgrId FROM Emp ORDER BY Id");
        string aceSeek = Read(ace, "SELECT Id FROM Emp WHERE MgrId = 101");
        string libredSeek = Read(libred, "SELECT Id FROM Emp WHERE MgrId = 101");
        output.WriteLine($"ACE    rows [{aceRows}] seek MgrId=101 [{aceSeek}]");
        output.WriteLine($"LibRed rows [{libredRows}] seek MgrId=101 [{libredSeek}]");

        Assert.Equal("101,null | 102,101", aceRows);
        Assert.Equal(aceRows, libredRows);
        Assert.Equal(aceSeek, libredSeek);
    }

    [Fact]
    public void A_cascade_update_reaches_a_grandchild_as_it_does_in_ace()
    {
        string ace = Apply(TwoLevels, throughAce: true);
        string libred = Apply(TwoLevels, throughAce: false);

        string aceRows = Read(ace, "SELECT P.Id, C.Id, C.PId, G.CId FROM (P INNER JOIN C ON P.Id = C.PId) INNER JOIN G ON C.Id = G.CId");
        string libredRows = Read(libred, "SELECT P.Id, C.Id, C.PId, G.CId FROM (P INNER JOIN C ON P.Id = C.PId) INNER JOIN G ON C.Id = G.CId");
        output.WriteLine($"ACE    [{aceRows}]");
        output.WriteLine($"LibRed [{libredRows}]");

        Assert.Equal("5,10,5,10", aceRows);
        Assert.Equal(aceRows, libredRows);
    }

    // A child row's reference is checked by the relationship's outgoing block in the child's definition: with that
    // block's relationship byte made a plain index's, in a file ACE built and whose MSysRelationships still lists the
    // relationship as enforced, ACE writes a child row with no parent, and so does LibRed; the parent's side, whose
    // incoming block stands, still refuses in both.
    [Fact]
    public void A_child_row_is_checked_by_its_relationship_block_in_ace_and_in_libred()
    {
        string[] build =
        [
            "CREATE TABLE P (Id LONG CONSTRAINT pkP PRIMARY KEY, N LONG)",
            "CREATE TABLE C (Id LONG CONSTRAINT pkC PRIMARY KEY, Pid LONG, CONSTRAINT fkCP FOREIGN KEY (Pid) REFERENCES P (Id))",
            "INSERT INTO P VALUES (1, 1)",
            "INSERT INTO P VALUES (2, 2)",
            "INSERT INTO C VALUES (1, 1)",
        ];
        string[] statements =
        [
            "INSERT INTO C VALUES (50, 99)",
            "UPDATE C SET Pid = 98 WHERE Id = 1",
            "INSERT INTO C VALUES (51, 2)",
            "DELETE FROM P WHERE Id = 2",
        ];
        string built = Apply(build, throughAce: true);
        using (OleDbConnection whole = AceTestDatabase.Open(built))
        {
            using OleDbCommand orphan = whole.CreateCommand();
            orphan.CommandText = statements[0];
            Assert.Throws<OleDbException>(() => orphan.ExecuteNonQuery());   // the relationship as ACE built it
        }
        OleDbConnection.ReleaseObjectPool();
        LibRed.Core.Tests.TestDatabases.MakeRelationshipBlockPlain(built, "C", "fkCP");

        string ace = TemporaryDatabase.CopyPath(built, "refblock-ace-");
        string libred = TemporaryDatabase.CopyPath(built, "refblock-lib-");
        var aceOutcome = new List<string>();
        using (OleDbConnection connection = AceTestDatabase.Open(ace))
            foreach (string statement in statements)
            {
                using OleDbCommand command = connection.CreateCommand();
                command.CommandText = statement;
                try { aceOutcome.Add(command.ExecuteNonQuery().ToString(System.Globalization.CultureInfo.InvariantCulture)); }
                catch (OleDbException) { aceOutcome.Add("refused"); }
            }
        var libredOutcome = new List<string>();
        using (var db = JetDatabase.Open(libred, JetOpenMode.Default))
        {
            var engine = new QueryEngine(db);
            foreach (string statement in statements)
                try { libredOutcome.Add(engine.ExecuteNonQuery(statement).ToString(System.Globalization.CultureInfo.InvariantCulture)); }
                catch (InvalidOperationException) { libredOutcome.Add("refused"); }
        }
        output.WriteLine($"ACE    [{string.Join(", ", aceOutcome)}]");
        output.WriteLine($"LibRed [{string.Join(", ", libredOutcome)}]");

        Assert.Equal(["1", "1", "1", "refused"], aceOutcome);
        Assert.Equal(aceOutcome, libredOutcome);
        Assert.Equal("1,98 | 50,99 | 51,2", Read(ace, "SELECT Id, Pid FROM C ORDER BY Id"));
        Assert.Equal(Read(ace, "SELECT Id, Pid FROM C ORDER BY Id"), Read(libred, "SELECT Id, Pid FROM C ORDER BY Id"));
    }

    // A Null in a relationship's key is a value like any other: a partly Null child needs a parent Null in the same column,
    // an all-Null child needs none, and deleting a parent with a Null in its key, or changing it, applies the rule to its
    // children. Each engine takes or refuses the same statements and leaves the same rows.
    [Theory]
    [InlineData("", "INSERT INTO C VALUES (10, 1, NULL)", "INSERT INTO C VALUES (11, NULL, 1)", "INSERT INTO C VALUES (12, NULL, NULL)", "DELETE FROM P WHERE Id = 1", "UPDATE C SET X = 2 WHERE Id = 10", "UPDATE C SET X = NULL WHERE Id = 10")]
    [InlineData(" ON DELETE CASCADE", "INSERT INTO C VALUES (10, 1, NULL)", "INSERT INTO C VALUES (11, 2, 2)", "DELETE FROM P WHERE Id = 1")]
    [InlineData(" ON DELETE SET NULL", "INSERT INTO C VALUES (10, 1, NULL)", "INSERT INTO C VALUES (11, 2, 2)", "DELETE FROM P WHERE Id = 1")]
    [InlineData(" ON DELETE CASCADE", "INSERT INTO P VALUES (3, NULL, NULL)", "INSERT INTO C VALUES (10, NULL, NULL)", "DELETE FROM P WHERE Id = 3")]
    [InlineData("", "INSERT INTO P VALUES (3, NULL, NULL)", "INSERT INTO C VALUES (10, NULL, NULL)", "DELETE FROM P WHERE Id = 3", "UPDATE P SET A = 9 WHERE Id = 3")]
    [InlineData(" ON UPDATE CASCADE", "INSERT INTO C VALUES (10, 1, NULL)", "UPDATE P SET A = 7 WHERE Id = 1")]
    [InlineData(" ON UPDATE CASCADE", "INSERT INTO P VALUES (3, NULL, NULL)", "INSERT INTO C VALUES (10, NULL, NULL)", "UPDATE P SET A = 7 WHERE Id = 3")]
    [InlineData("", "BEGIN TRANSACTION", "INSERT INTO C VALUES (10, 1, NULL)", "INSERT INTO C VALUES (12, NULL, NULL)", "COMMIT TRANSACTION")]
    public void A_Null_in_a_relationship_key_is_matched_as_ace_matches_it(string action, params string[] statements) => LeavesWhatAceLeaves(
        "P,C",
        [
            "CREATE TABLE P (Id LONG CONSTRAINT pkP PRIMARY KEY, A LONG, B LONG, CONSTRAINT uP UNIQUE (A, B))",
            "CREATE TABLE C (Id LONG CONSTRAINT pkC PRIMARY KEY, X LONG, Y LONG, "
            + $"CONSTRAINT fkC FOREIGN KEY (X, Y) REFERENCES P (A, B){action})",
            "INSERT INTO P VALUES (1, 1, NULL)", "INSERT INTO P VALUES (2, 2, 2)", .. statements,
        ]);

    // A row of a table that is its own parent, Null in both keys: whether the statement gives it a foreign key decides
    // whether it is its own child. Beside another row Null in both it is a parent of that one either way.
    public static TheoryData<string, string, bool> NullInBothKeys
    {
        get
        {
            var data = new TheoryData<string, string, bool>();
            foreach (string action in new[] { "", " ON DELETE CASCADE", " ON DELETE SET NULL", " ON UPDATE CASCADE", " ON UPDATE CASCADE ON DELETE CASCADE" })
                foreach (string set in new[] { "A = Id", "A = Id + 20, X = X", "A = Id + 20, X = NULL", "A = 7, X = NULL", "A = 7, X = 7", "V = 1" })
                {
                    data.Add(action, set, false);
                    data.Add(action, set, true);
                }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(NullInBothKeys))]
    public void A_row_Null_in_both_keys_is_its_own_child_as_in_ace(string action, string set, bool another) => LeavesWhatAceLeaves(
        "S",
        [
            $"CREATE TABLE S (Id LONG PRIMARY KEY, A LONG UNIQUE, X LONG, V LONG, CONSTRAINT fk FOREIGN KEY (X) REFERENCES S (A){action})",
            "INSERT INTO S VALUES (1, NULL, NULL, 0)", another ? "INSERT INTO S VALUES (2, NULL, NULL, 0)" : "INSERT INTO S VALUES (2, 5, 5, 0)",
            $"UPDATE S SET {set} WHERE Id = 1",
        ]);

    // A statement over every row of a table that is its own parent: a row's SET reads the key an earlier row's cascade gave
    // it, a foreign key the SET names is the SET's, and a row a cascade took off a key is no longer that key's child.
    [Theory]
    [InlineData("A = Id + 20, X = NULL")]
    [InlineData("A = Id + 20, X = X")]
    [InlineData("A = Id + 20, V = X")]
    [InlineData("A = Id + 20, V = X, X = NULL")]
    [InlineData("A = Id + 20")]
    [InlineData("X = NULL")]
    [InlineData("V = X")]
    [InlineData("A = A")]
    public void A_cascade_over_the_rows_of_one_statement_leaves_what_ace_leaves(string set)
    {
        foreach (string action in new[] { " ON UPDATE CASCADE", " ON UPDATE CASCADE ON DELETE CASCADE" })
            foreach (string[] keys in new string[][] { ["NULL, NULL", "NULL, NULL"], ["NULL, NULL", "NULL, NULL", "9, NULL", "10, 9"], ["1, NULL", "2, 1", "3, 2"], ["11, NULL", "12, 11", "13, 12", "14, 11"] })
                LeavesWhatAceLeaves(
                    "S",
                    [
                        $"CREATE TABLE S (Id LONG PRIMARY KEY, A LONG UNIQUE, X LONG, V LONG, CONSTRAINT fk FOREIGN KEY (X) REFERENCES S (A){action})",
                        .. keys.Select((k, i) => $"INSERT INTO S VALUES ({i + 1}, {k}, 0)"), $"UPDATE S SET {set}",
                    ]);
    }

    // A parent key the SET names is held to its children even where it is given the value it had.
    [Theory]
    [InlineData("", "UPDATE P SET A = A")]
    [InlineData("", "UPDATE P SET A = 1 WHERE Id = 1")]
    [InlineData("", "UPDATE P SET A = 2 WHERE Id = 2")]
    [InlineData("", "UPDATE P SET V = 5")]
    [InlineData(" ON UPDATE CASCADE", "UPDATE P SET A = A")]
    [InlineData(" ON DELETE CASCADE", "UPDATE P SET A = A WHERE Id = 1")]
    public void A_parent_key_given_its_own_value_is_refused_where_ace_refuses_it(string action, string update) => LeavesWhatAceLeaves(
        "P,C",
        [
            "CREATE TABLE P (Id LONG CONSTRAINT pkP PRIMARY KEY, A LONG UNIQUE, V LONG)",
            $"CREATE TABLE C (Id LONG CONSTRAINT pkC PRIMARY KEY, X LONG, CONSTRAINT fkC FOREIGN KEY (X) REFERENCES P (A){action})",
            "INSERT INTO P VALUES (1, 1, 0)", "INSERT INTO P VALUES (2, 2, 0)", "INSERT INTO C VALUES (10, 1)", update,
        ]);

    // A row that is its own parent holds that key as its child, its own value given back to it included.
    [Theory]
    [InlineData("", "A = A")]
    [InlineData("", "A = X")]
    [InlineData("", "A = 7")]
    [InlineData("", "V = 1")]
    [InlineData(" ON UPDATE CASCADE", "A = A")]
    [InlineData(" ON UPDATE CASCADE", "A = 7")]
    public void A_row_that_is_its_own_parent_is_held_to_its_key_as_in_ace(string action, string set) => LeavesWhatAceLeaves(
        "S",
        [
            $"CREATE TABLE S (Id LONG PRIMARY KEY, A LONG UNIQUE, X LONG, V LONG, CONSTRAINT fk FOREIGN KEY (X) REFERENCES S (A){action})",
            "INSERT INTO S VALUES (1, 5, 5, 0)", $"UPDATE S SET {set}",
        ]);

    // Existing rows are held to a relationship added over them on the same terms.
    [Theory]
    [InlineData("1, NULL")]
    [InlineData("NULL, 1")]
    [InlineData("NULL, NULL")]
    public void A_relationship_added_over_a_Null_key_is_taken_or_refused_as_ace_does(string key) => LeavesWhatAceLeaves(
        "P,C",
        [
            "CREATE TABLE P (Id LONG CONSTRAINT pkP PRIMARY KEY, A LONG, B LONG, CONSTRAINT uP UNIQUE (A, B))",
            "CREATE TABLE C (Id LONG CONSTRAINT pkC PRIMARY KEY, X LONG, Y LONG)",
            "INSERT INTO P VALUES (1, 1, NULL)", $"INSERT INTO C VALUES (10, {key})",
            "ALTER TABLE C ADD CONSTRAINT fkC FOREIGN KEY (X, Y) REFERENCES P (A, B)",
        ]);

    /// <summary>Each engine takes or refuses the same statements, and leaves the same rows in <paramref name="tables"/>.</summary>
    private void LeavesWhatAceLeaves(string tables, string[] statements)
    {
        string Ran(bool throughAce)
        {
            var outcomes = new List<string>();
            string path = Apply(statements, throughAce, outcomes);
            return $"{string.Join(" ", outcomes)} {string.Join(" ", tables.Split(',').Select(t => $"{t} [{Read(path, $"SELECT * FROM {t} ORDER BY Id")}]"))}";
        }
        string ace = Ran(throughAce: true);
        output.WriteLine(ace);
        Assert.Equal(ace, Ran(throughAce: false));
    }

    /// <summary>Runs the statements on a fresh copy, through ACE or through LibRed, and returns the copy's path. Whether each
    /// was taken or refused goes into <paramref name="outcomes"/>; without it, a refusal is thrown.</summary>
    private static string Apply(string[] statements, bool throughAce, List<string>? outcomes = null)
    {
        void Run(Action statement)
        {
            if (outcomes is null) statement();
            else outcomes.Add(Record.Exception(statement) is null ? "ok" : "refused");
        }

        string path = TemporaryDatabase.CopyPath(Northwind, throughAce ? "refaction-ace-" : "refaction-lib-");
        if (throughAce)
        {
            using OleDbConnection connection = AceTestDatabase.Open(path);
            foreach (string statement in statements)
            {
                using OleDbCommand command = connection.CreateCommand();
                command.CommandText = statement;
                Run(() => command.ExecuteNonQuery());
            }
        }
        else
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var engine = new QueryEngine(db);
            foreach (string statement in statements) Run(() => engine.ExecuteNonQuery(statement));
        }
        return path;
    }

    /// <summary>The rows ACE reads for a query, as <c>a,b | c,d</c>.</summary>
    private static string Read(string path, string sql)
    {
        using OleDbConnection connection = AceTestDatabase.Open(path);
        using OleDbCommand command = connection.CreateCommand();
        command.CommandText = sql;
        using OleDbDataReader reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
            rows.Add(string.Join(",", Enumerable.Range(0, reader.FieldCount)
                .Select(i => reader.IsDBNull(i) ? "null" : Convert.ToString(reader.GetValue(i)))));
        return string.Join(" | ", rows);
    }
}
