using System.Data.OleDb;
using System.Reflection;
using LibRed;
using Xunit;

namespace LibRed.Engine.Tests;

/// <summary>
/// How a column's or a table's <c>ValidationRule</c> holds, against ACE. ACE's SQL cannot set one, so DAO does, on the
/// file both engines start from.
/// <list type="bullet">
/// <item>A field rule may leave its column unwritten: a comparison, BETWEEN, IN, LIKE or IS starting a term takes the
/// column, and any other term is compared with it for equality.</item>
/// <item>On INSERT every column's rule is checked, on UPDATE only those of the columns written, and the table's rule on
/// both, after Required and before a foreign key, a duplicate key or a CHECK; never on DELETE.</item>
/// <item>A refusal is the rule's ValidationText where it has one; a cascade's is worded for a cascade.</item>
/// </list>
/// </summary>
[Collection(AceCollection.Name)]
public class ValidationRuleEnforcementAccessTests(ITestOutputHelper output)
{
    private const string Long = "CREATE TABLE T (V LONG, W LONG)";
    private const string Text = "CREATE TABLE T (V TEXT(50), W LONG)";
    private const string Hundred = "xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx";

    /// <param name="create">Statements run through ACE before the rules are set, separated by <c>;</c>.</param>
    /// <param name="rules">One per line: <c>Table.Column: rule</c> or <c>Table: rule</c>, then <c> ## text</c> for a
    /// ValidationText; or <c>Table.Column TYPE AS expression</c>, a calculated column.</param>
    /// <param name="steps">What both engines then run.</param>
    [Theory]
    // A field rule's own forms.
    [InlineData(Long, "T.V: >= 0 ## V must not be negative", "INSERT INTO T VALUES (-1, 0)", "INSERT INTO T VALUES (0, 0)", "INSERT INTO T VALUES (NULL, 0)")]
    [InlineData(Long, "T.V: Between 1 And 10", "INSERT INTO T VALUES (0, 0)", "INSERT INTO T VALUES (5, 0)", "INSERT INTO T VALUES (11, 0)")]
    [InlineData(Long, "T.V: In (1, 2, 3)", "INSERT INTO T VALUES (2, 0)", "INSERT INTO T VALUES (4, 0)", "INSERT INTO T VALUES (NULL, 0)")]
    [InlineData(Text, "T.V: Like 'a*'", "INSERT INTO T VALUES ('abc', 0)", "INSERT INTO T VALUES ('Abc', 0)", "INSERT INTO T VALUES (NULL, 0)")]
    [InlineData(Text, "T.V: Like 'a%'", "INSERT INTO T VALUES ('abc', 0)", "INSERT INTO T VALUES ('a%', 0)")]
    [InlineData(Text, "T.V: > 5", "INSERT INTO T VALUES ('10', 0)", "INSERT INTO T VALUES ('3', 0)", "INSERT INTO T VALUES ('x', 0)")]
    [InlineData(Long, "T.V: <> True", "INSERT INTO T VALUES (-1, 0)", "INSERT INTO T VALUES (1, 0)", "INSERT INTO T VALUES (2, 0)")]
    [InlineData(Long, "T.V: = True", "INSERT INTO T VALUES (-1, 0)", "INSERT INTO T VALUES (1, 0)")]
    [InlineData("CREATE TABLE T (V BIT, W LONG)", "T.V: = True", "INSERT INTO T VALUES (True, 0)", "INSERT INTO T VALUES (False, 0)")]
    [InlineData(Long, "T.V: Is Not Null", "INSERT INTO T VALUES (NULL, 0)", "INSERT INTO T VALUES (1, 0)", "INSERT INTO T (W) VALUES (5)")]
    [InlineData("CREATE TABLE T (V DATETIME, W LONG)", "T.V: > #2020-01-01#", "INSERT INTO T VALUES (#2021-01-01#, 0)", "INSERT INTO T VALUES (#2019-01-01#, 0)")]
    [InlineData(Long, "T.V: >= 0 And <= 10", "INSERT INTO T VALUES (5, 0)", "INSERT INTO T VALUES (11, 0)")]
    [InlineData(Long, "T.V: =1 Or =2", "INSERT INTO T VALUES (2, 0)", "INSERT INTO T VALUES (3, 0)")]
    [InlineData(Long, "T.V: Not 5", "INSERT INTO T VALUES (5, 0)", "INSERT INTO T VALUES (6, 0)")]
    [InlineData(Long, "T.V: [V] >= 0", "INSERT INTO T VALUES (-1, 0)", "INSERT INTO T VALUES (1, 0)")]
    [InlineData(Long, "T.V: 5", "INSERT INTO T VALUES (5, 0)", "INSERT INTO T VALUES (6, 0)")]
    [InlineData(Long, "T.V: > Len('abc')", "INSERT INTO T VALUES (3, 0)", "INSERT INTO T VALUES (4, 0)")]
    [InlineData(Long, "T.V: > 1 / [V]", "INSERT INTO T VALUES (0, 0)", "INSERT INTO T VALUES (2, 0)")]
    [InlineData("CREATE TABLE T (V CURRENCY, W LONG)", "T.V: > 1.5", "INSERT INTO T VALUES (1.5, 0)", "INSERT INTO T VALUES (1.50001, 0)", "INSERT INTO T VALUES (2, 0)")]
    // A term that is not a predicate is compared with the column.
    [InlineData("CREATE TABLE T (V BIT, W LONG)", "T.V: True", "INSERT INTO T VALUES (True, 0)", "INSERT INTO T VALUES (False, 0)")]
    [InlineData(Long, "T.V: True", "INSERT INTO T VALUES (-1, 0)", "INSERT INTO T VALUES (1, 0)")]
    [InlineData(Long, "T.V: [V]", "INSERT INTO T VALUES (0, 0)", "INSERT INTO T VALUES (3, 0)")]
    [InlineData(Text, "T.V: IsNumeric([V])", "INSERT INTO T VALUES ('12', 0)", "INSERT INTO T VALUES ('x', 0)")]
    [InlineData(Text, "T.V: Len([V]) > 2", "INSERT INTO T VALUES ('abc', 0)", "INSERT INTO T VALUES ('a', 0)")]
    [InlineData(Long, "T.V: > 0 And [V] < 10", "INSERT INTO T VALUES (5, 0)", "INSERT INTO T VALUES (11, 0)", "INSERT INTO T VALUES (0, 0)")]
    [InlineData(Long, "T.V: Not > 5", "INSERT INTO T VALUES (3, 0)", "INSERT INTO T VALUES (7, 0)")]
    [InlineData(Long, "T.V: Not Between 1 And 3", "INSERT INTO T VALUES (2, 0)", "INSERT INTO T VALUES (5, 0)")]
    [InlineData(Long, "T.V: (> 5 Or < 0) And <> 7", "INSERT INTO T VALUES (7, 0)", "INSERT INTO T VALUES (6, 0)", "INSERT INTO T VALUES (-1, 0)", "INSERT INTO T VALUES (3, 0)")]
    [InlineData(Long, "T.V: 1 + 1", "INSERT INTO T VALUES (2, 0)", "INSERT INTO T VALUES (3, 0)")]
    [InlineData(Long, "T.V: Not Is Null", "INSERT INTO T VALUES (NULL, 0)", "INSERT INTO T VALUES (1, 0)")]
    [InlineData(Long, "T.V: Null", "INSERT INTO T VALUES (NULL, 0)", "INSERT INTO T VALUES (1, 0)")]
    [InlineData(Text, "T.V: 'a' Or 'b'", "INSERT INTO T VALUES ('a', 0)", "INSERT INTO T VALUES ('b', 0)", "INSERT INTO T VALUES ('c', 0)")]
    [InlineData(Text, "T.V: = 'a' & 'b'", "INSERT INTO T VALUES ('ab', 0)", "INSERT INTO T VALUES ('a', 0)")]
    [InlineData(Long, "T.V:   >  5 ", "INSERT INTO T VALUES (6, 0)", "INSERT INTO T VALUES (5, 0)")]
    [InlineData(Long, "T.V: <>5 And <>6", "INSERT INTO T VALUES (5, 0)", "INSERT INTO T VALUES (7, 0)")]
    [InlineData(Long, "T.V: Not In (1, 2)", "INSERT INTO T VALUES (1, 0)", "INSERT INTO T VALUES (3, 0)")]
    [InlineData(Text, "T.V: Not Like 'a%'", "INSERT INTO T VALUES ('ab', 0)", "INSERT INTO T VALUES ('b', 0)")]
    // A number with a leading point; text beside a Null.
    [InlineData("CREATE TABLE T (V DOUBLE, W LONG)", "T.V: > .5", "INSERT INTO T VALUES (0.25, 0)", "INSERT INTO T VALUES (1, 0)")]
    [InlineData(Long, "T: 'abc' * [V] Is Null", "INSERT INTO T VALUES (NULL, 0)", "INSERT INTO T VALUES (1, 0)")]
    // A table's rule.
    [InlineData("CREATE TABLE T (A LONG, B LONG)", "T: [A] < [B] ## A must be below B", "INSERT INTO T VALUES (1, 2)", "INSERT INTO T VALUES (2, 1)", "INSERT INTO T VALUES (NULL, 1)")]
    [InlineData("CREATE TABLE T (A LONG, B LONG)", "T: [A] < [B]", "INSERT INTO T VALUES (2, 1)")]
    [InlineData("CREATE TABLE T (A LONG, B LONG)", "T: [A] = True", "INSERT INTO T VALUES (-1, 0)", "INSERT INTO T VALUES (1, 0)")]
    // UPDATE: a field rule for the columns written, the table's always, over rows that broke it before it was set.
    [InlineData(Long, "T.V: >= 0 ## V must not be negative", "INSERT INTO T VALUES (0, 0)", "UPDATE T SET V = -5 WHERE V = 0", "UPDATE T SET W = 9")]
    [InlineData(Long + ";INSERT INTO T VALUES (-1, 1)", "T.V: >= 0", "UPDATE T SET W = 2", "UPDATE T SET V = V", "UPDATE T SET V = -3")]
    [InlineData("CREATE TABLE T (A LONG, B LONG);INSERT INTO T VALUES (2, 1)", "T: [A] < [B]", "UPDATE T SET B = B", "UPDATE T SET A = 3", "DELETE FROM T")]
    [InlineData(Long + ";INSERT INTO T VALUES (-1, 0)", "T: [V] >= 0", "UPDATE T SET W = 1")]
    // Never on DELETE, though a CHECK is.
    [InlineData(Long + ";INSERT INTO T VALUES (1, 1);INSERT INTO T VALUES (2, 2)", "T.V: Is Not Null", "DELETE FROM T WHERE V = 1", "DELETE FROM T")]
    [InlineData(Long + ";INSERT INTO T VALUES (1, 1);INSERT INTO T VALUES (2, 2)", "T: [V] Is Not Null", "DELETE FROM T WHERE V = 1", "DELETE FROM T")]
    // A refused row uses up its AutoNumber, and one refused row takes back the whole statement.
    [InlineData("CREATE TABLE T (Id COUNTER, V LONG, W LONG)", "T.V: >= 0", "INSERT INTO T (V, W) VALUES (-1, 0)", "INSERT INTO T (V, W) SELECT EmployeeID - 3, 1 FROM Employees",
        "INSERT INTO T (V, W) VALUES (100, 100)")]
    // The order: Required, the field rule, the table rule, a foreign key or duplicate key, a CHECK.
    [InlineData(Long + ";ALTER TABLE T ADD CONSTRAINT ckT CHECK (W > -100)", "T.V: > 0 ## field\nT: [W] > 0 ## table", "INSERT INTO T VALUES (1, -200)", "INSERT INTO T VALUES (-1, -200)")]
    [InlineData("CREATE TABLE T (V LONG NOT NULL, W LONG, CONSTRAINT ckT CHECK (W >= 0))", "T.V: > 0 ## field", "INSERT INTO T VALUES (-1, -1)", "INSERT INTO T VALUES (NULL, 1)")]
    [InlineData("CREATE TABLE P (Id LONG CONSTRAINT pkP PRIMARY KEY);CREATE TABLE T (V LONG CONSTRAINT fkT REFERENCES P (Id), W LONG)", "T.V: < 100 ## field", "INSERT INTO T VALUES (500, 0)")]
    [InlineData("CREATE TABLE T (V LONG, W LONG CONSTRAINT pkT PRIMARY KEY);INSERT INTO T VALUES (1, 1)", "T.V: > 0 ## field", "INSERT INTO T VALUES (-1, 1)")]
    // A cascade's row, in a cascade's words.
    [InlineData("CREATE TABLE P (Id LONG CONSTRAINT pkP PRIMARY KEY);CREATE TABLE T (V LONG CONSTRAINT fkT REFERENCES P (Id) ON UPDATE CASCADE, W LONG);INSERT INTO P VALUES (1);INSERT INTO T VALUES (1, 0)",
        "T.V: < 100 ## cascaded", "UPDATE P SET Id = 200 WHERE Id = 1")]
    [InlineData("CREATE TABLE P (Id LONG CONSTRAINT pkP PRIMARY KEY);CREATE TABLE T (V LONG CONSTRAINT fkT REFERENCES P (Id) ON UPDATE CASCADE, W LONG);INSERT INTO P VALUES (1);INSERT INTO T VALUES (1, 0)",
        "T.V: < 100", "UPDATE P SET Id = 200 WHERE Id = 1")]
    [InlineData("CREATE TABLE P (Id LONG CONSTRAINT pkP PRIMARY KEY);CREATE TABLE T (V LONG CONSTRAINT fkT REFERENCES P (Id) ON UPDATE CASCADE, W LONG);INSERT INTO P VALUES (1);INSERT INTO T VALUES (1, 0)",
        "T: [V] < 100", "UPDATE P SET Id = 200 WHERE Id = 1")]
    // A rule reading a calculated column, a table's or a CHECK, sees its result: the one an INSERT or an UPDATE that
    // writes a column the expression reads works out, as the row stores it, and otherwise the stored one — an error
    // among them, which is an error evaluating the rule.
    [InlineData(Long, "T.C LONG AS [V]*2\nT: [C] < 10", "INSERT INTO T (V, W) VALUES (2, 0)", "INSERT INTO T (V, W) VALUES (7, 0)", "UPDATE T SET V = 8")]
    [InlineData(Long, "T.C DOUBLE AS 10/[V]\nT: [C] < 100", "INSERT INTO T (V, W) VALUES (0, 0)", "INSERT INTO T (V, W) VALUES (5, 0)", "UPDATE T SET W = 1")]
    [InlineData(Long, "T.C LONG AS [V]*2", "ALTER TABLE T ADD CONSTRAINT ckT CHECK (C < 10)", "INSERT INTO T (V, W) VALUES (2, 0)", "INSERT INTO T (V, W) VALUES (7, 0)", "UPDATE T SET V = 8")]
    [InlineData(Long + ";INSERT INTO T VALUES (7, 0)", "T.C LONG AS [V]*2", "ALTER TABLE T ADD CONSTRAINT ckT CHECK (C < 10)", "UPDATE T SET W = 1", "UPDATE T SET V = V", "UPDATE T SET V = 2", "UPDATE T SET W = 2")]
    [InlineData(Long + ";INSERT INTO T VALUES (0, 0)", "T.C DOUBLE AS 10/[V]", "ALTER TABLE T ADD CONSTRAINT ckT CHECK (C < 100)", "UPDATE T SET W = 1", "UPDATE T SET V = 1")]
    [InlineData(Long + ";INSERT INTO T VALUES (0, 0)", "T.C DOUBLE AS 10/[V]", "ALTER TABLE T ADD CONSTRAINT ckT CHECK (C IS NOT NULL)", "UPDATE T SET W = 1", "UPDATE T SET V = 1")]
    [InlineData("CREATE TABLE T (V TEXT(255), W LONG)", "T.C MEMO AS [V] & [V]", "ALTER TABLE T ADD CONSTRAINT ckT CHECK (Len(C) < 300)",
        "INSERT INTO T (V, W) VALUES ('" + Hundred + "', 0)", "INSERT INTO T (V, W) VALUES ('" + Hundred + Hundred + "', 1)", "UPDATE T SET V = '" + Hundred + Hundred + "'")]
    [InlineData("CREATE TABLE T (V TEXT(255), W LONG)", "T.C TEXT AS [V] & [V]", "ALTER TABLE T ADD CONSTRAINT ckT CHECK (Len(C) <> 243)",
        "INSERT INTO T (V, W) VALUES ('" + Hundred + "', 0)", "INSERT INTO T (V, W) VALUES ('" + Hundred + Hundred + "', 1)", "UPDATE T SET V = '" + Hundred + Hundred + "'")]
    public void Libred_enforces_a_validation_rule_as_ace_does(string create, string rules, params string[] steps)
    {
        string origin = TemporaryDatabase.CopyPath(Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "vrule-origin-");
        string ace = "", libred = "";
        try
        {
            using (OleDbConnection connection = AceTestDatabase.Open(origin))
                foreach (string statement in create.Split(';'))
                {
                    using OleDbCommand command = connection.CreateCommand();
                    command.CommandText = statement;
                    command.ExecuteNonQuery();
                }
            SetRules(origin, rules);
            ace = TemporaryDatabase.CopyPath(origin, "vrule-ace-");
            libred = TemporaryDatabase.CopyPath(origin, "vrule-lib-");

            string aceOutcome = Run(steps, Ace(ace)) + " | " + Rows(ace);
            string libredOutcome = Run(steps, Libred(libred)) + " | " + Rows(libred);
            output.WriteLine($"ACE    {aceOutcome}\nLibRed {libredOutcome}");
            Assert.Equal(aceOutcome, libredOutcome);
        }
        finally
        {
            TemporaryDatabase.Delete(origin);
            if (ace != "") TemporaryDatabase.Delete(ace);
            if (libred != "") TemporaryDatabase.Delete(libred);
        }
    }

    /// <summary>A column renamed under a rule: the rule's text is left as written, so one naming the old name refuses every
    /// row with "Could not find field", where one leaving its column implied follows it — whether DAO renames the column,
    /// as Access does, or LibRed's RENAME COLUMN does (measured vs ACE through DAO's <c>Field.Name</c>).</summary>
    [Theory]
    [InlineData("T.V: [V] >= 0", true)]
    [InlineData("T.V: >= 0", true)]
    [InlineData("T: [V] >= 0 And [W] >= 0", true)]
    [InlineData("T.V: [V] >= 0", false)]
    [InlineData("T.V: >= 0", false)]
    [InlineData("T: [V] >= 0 And [W] >= 0", false)]
    public void A_rule_over_a_renamed_column_holds_as_in_ace(string rules, bool daoRenames)
    {
        string origin = TemporaryDatabase.CopyPath(Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "vrule-rename-");
        string ace = "", libred = "";
        try
        {
            Ace(origin)(Long);
            SetRules(origin, rules);
            if (daoRenames)
            {
                object database = Invoke(AceTestDatabase.CreateDaoEngine()!, "OpenDatabase", origin)!;
                try { Set(Item(Get(Item(Get(database, "TableDefs"), "T"), "Fields"), "V"), "Name", "X"); }
                finally
                {
                    Invoke(database, "Close");
                    AceTestDatabase.ReleaseAbandonedComObjects();
                }
            }
            else Libred(origin)("ALTER TABLE T RENAME COLUMN V TO X");
            ace = TemporaryDatabase.CopyPath(origin, "vrule-rename-ace-");
            libred = TemporaryDatabase.CopyPath(origin, "vrule-rename-lib-");

            string[] steps = ["INSERT INTO T (X, W) VALUES (1, 1)", "INSERT INTO T (X, W) VALUES (-1, 1)"];
            string aceOutcome = Run(steps, Ace(ace)) + " | " + Rows(ace);
            string libredOutcome = Run(steps, Libred(libred)) + " | " + Rows(libred);
            output.WriteLine($"ACE    {aceOutcome}\nLibRed {libredOutcome}");
            Assert.Equal(aceOutcome, libredOutcome);
        }
        finally
        {
            TemporaryDatabase.Delete(origin);
            if (ace != "") TemporaryDatabase.Delete(ace);
            if (libred != "") TemporaryDatabase.Delete(libred);
        }
    }

    // A calculated column added over rows already there, by DAO and by LibRed to copies of one file: both refuse it or
    // neither does. The rows go in first, the rule after them.
    [Theory]
    [InlineData("T: [V] > 0", "5", "-1")]
    [InlineData("T: [V] > 0", "5", "NULL")]
    [InlineData("T: 1/[V] > 0", "5", "0")]
    [InlineData("T.V: > 0", "-1")]
    [InlineData("CHECK", "5", "-1")]
    [InlineData("CHECK", "5", "NULL")]
    [InlineData("renamed", "-1")]                         // a table rule naming a column renamed since
    public void A_calculated_column_is_added_over_rows_as_ace_adds_it(string rule, params string[] values)
    {
        string ace = TemporaryDatabase.CreatePath("vrule-calc-ace-"), libred = "";
        try
        {
            JetDatabase.Create(ace);
            Ace(ace)("CREATE TABLE T (Id LONG, V LONG)");
            foreach (string value in values) Ace(ace)($"INSERT INTO T (V) VALUES ({value})");
            if (rule == "CHECK") Ace(ace)("ALTER TABLE T ADD CONSTRAINT ck CHECK (V > 0)");
            else SetRules(ace, rule == "renamed" ? "T: [V] > 0" : rule);
            if (rule == "renamed") Libred(ace)("ALTER TABLE T RENAME COLUMN V TO X");
            OleDbConnection.ReleaseObjectPool();
            libred = TemporaryDatabase.CopyPath(ace, "vrule-calc-lib-");

            string source = rule == "renamed" ? "[X]*2" : "[V]*2";
            string aceOutcome = Run([$"T.C LONG AS {source}"], step =>
            {
                try { SetRules(ace, step); }
                catch (TargetInvocationException e) { throw e.InnerException!; }
            });
            string libredOutcome = Run([$"ALTER TABLE T ADD COLUMN C LONG AS ({source})"], Libred(libred));
            output.WriteLine($"ACE    {aceOutcome}\nLibRed {libredOutcome}");
            Assert.Equal(aceOutcome, libredOutcome);
            Assert.Equal(Rows(ace), Rows(libred));
        }
        finally
        {
            TemporaryDatabase.Delete(ace);
            if (libred != "") TemporaryDatabase.Delete(libred);
        }
    }

    /// <summary>Sets each rule of <paramref name="rules"/> through DAO, the only way to set one — and adds each
    /// calculated column a line declares, which ACE's SQL cannot add either.</summary>
    private static void SetRules(string path, string rules)
    {
        object engine = AceTestDatabase.CreateDaoEngine() ?? throw new InvalidOperationException("DAO is not registered in this bitness.");
        object database = Invoke(engine, "OpenDatabase", path)!;
        try
        {
            object tableDefs = Get(database, "TableDefs");
            foreach (string line in rules.Split('\n'))
            {
                if (line.Split(" AS ", 2) is [var declared, var expression])
                {
                    // Table.Column TYPE AS expression; DAO's type codes, and a Text one as wide as a Text column gets.
                    string[] column = declared.Split(' ');
                    string[] qualified = column[0].Split('.');
                    object table = Item(tableDefs, qualified[0]);
                    object field = column[1] switch
                    {
                        "LONG" => Invoke(table, "CreateField", qualified[1], 4)!,
                        "DOUBLE" => Invoke(table, "CreateField", qualified[1], 7)!,
                        "TEXT" => Invoke(table, "CreateField", qualified[1], 10, 255)!,
                        "MEMO" => Invoke(table, "CreateField", qualified[1], 12)!,
                        _ => throw new ArgumentException($"No DAO type for '{column[1]}'.", nameof(rules)),
                    };
                    Set(field, "Expression", expression);
                    Invoke(Get(table, "Fields"), "Append", field);
                    continue;
                }
                int colon = line.IndexOf(':', StringComparison.Ordinal);
                string target = line[..colon];
                string[] parts = line[(colon + 2)..].Split(" ## ");
                string[] names = target.Split('.');
                object owner = Item(tableDefs, names[0]);
                if (names.Length == 2) owner = Item(Get(owner, "Fields"), names[1]);
                Set(owner, "ValidationRule", parts[0]);
                if (parts.Length == 2) Set(owner, "ValidationText", parts[1]);
            }
        }
        finally
        {
            Invoke(database, "Close");
            AceTestDatabase.ReleaseAbandonedComObjects();
        }
    }

    private static Action<string> Ace(string path) => sql =>
    {
        using OleDbConnection connection = AceTestDatabase.Open(path);
        using OleDbCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    };

    private static Action<string> Libred(string path) => sql =>
    {
        using var db = JetDatabase.Open(path, JetOpenMode.Default);
        new QueryEngine(db).ExecuteNonQuery(sql);
    };

    /// <summary>Each step's outcome: "ok", or the refusal's message.</summary>
    private static string Run(string[] steps, Action<string> execute)
    {
        var parts = new List<string>();
        foreach (string step in steps)
        {
            try { execute(step); parts.Add("ok"); }
            catch (Exception e) { parts.Add($"refused: {e.Message}"); }
        }
        return string.Join("; ", parts);
    }

    private static string Rows(string path)
    {
        using var db = JetDatabase.Open(path);
        return $"rows [{string.Join(" ", new QueryEngine(db).ExecuteQuery("SELECT * FROM T").Rows.Select(r => string.Join(",", r)))}]";
    }

    private static object? Invoke(object target, string member, params object?[] args) =>
        target.GetType().InvokeMember(member, BindingFlags.InvokeMethod, null, target, args);

    private static object Get(object target, string member) =>
        target.GetType().InvokeMember(member, BindingFlags.GetProperty, null, target, null)!;

    private static void Set(object target, string member, object value) =>
        target.GetType().InvokeMember(member, BindingFlags.SetProperty, null, target, [value]);

    private static object Item(object collection, object key) =>
        collection.GetType().InvokeMember("Item", BindingFlags.GetProperty, null, collection, [key])!;
}
