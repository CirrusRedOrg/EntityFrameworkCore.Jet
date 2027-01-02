using System.Buffers.Binary;
using System.Data.OleDb;
using System.Globalization;
using System.Reflection;
using System.Text;
using LibRed;
using LibRed.Catalog;
using LibRed.Formats;
using LibRed.Pages;
using LibRed.Storage;
using Xunit;

namespace LibRed.Engine.Tests;

/// <summary>
/// A statement corpus run through ACE over OLE DB and through LibRed on copies of one ACE-created empty database,
/// and the files compared byte for byte.
/// </summary>
/// <remarks>
/// Two measurements. The whole run applies every statement in one session per engine and compares the two files at
/// the end — how close LibRed comes over a realistic workload; it reports, since one early placement difference
/// leaves every later page misaligned. Step by step applies one statement at a time, both engines starting from the
/// same file — ACE's result of the step before — so each statement is compared on its own, and it asserts that
/// every statement leaves identical files.
/// <para>Only what differs for reasons other than the format is masked: page 0's user commit-byte table, which
/// counts a lock-file user's writes and LibRed does not keep; the clock values stamped during the run, wherever they
/// lie, dead bytes included — the wall-clock DateCreate and DateUpdate of MSysObjects rows, a data page's write
/// stamp at 0x08, and the tick-count copy of it a chained long value's descriptor carries; and a stored query's
/// LvExtra wherever it holds no parameter's facets, which ACE can leave uninitialised. A query's compiled plan
/// (MSysObjects.Lv) is copied from ACE's file into LibRed's before comparing. A copy opened and closed through ACE with nothing
/// done to it shows what ACE writes merely for holding a session; a byte that alone changes is counted apart rather
/// than as a difference. Calculated and complex columns are left out — ACE's OLE DB DDL cannot create either.</para>
/// </remarks>
[Collection(AceCollection.Name)]
public class WholeFileParityProbeTest(ITestOutputHelper output)
{
    [Theory]
    [InlineData(0)] // The entire current corpus; explicit prefixes locate continuous-session divergence.
    [InlineData(8, Explicit = true)]
    [InlineData(64, Explicit = true)]
    [InlineData(96, Explicit = true)]
    [InlineData(117, Explicit = true)]
    [InlineData(118, Explicit = true)]
    [InlineData(118, 430, Explicit = true)]
    [InlineData(118, 480, Explicit = true)]
    [InlineData(118, 600, Explicit = true)]
    [InlineData(118, 550, Explicit = true)]
    [InlineData(118, 590, Explicit = true)]
    [InlineData(118, 591, Explicit = true)]
    [InlineData(118, 820, Explicit = true)]
    [InlineData(118, 840, Explicit = true)]
    [InlineData(118, 880, Explicit = true)]
    [InlineData(118, 900, Explicit = true)]
    [InlineData(118, 910, Explicit = true)]
    [InlineData(118, 918, Explicit = true)]
    [InlineData(118, -900, Explicit = true)]
    [InlineData(118, 1000, 80, Explicit = true)]
    [InlineData(118, 1000, 120, Explicit = true)]
    [InlineData(118, 550, 120, Explicit = true)]
    [InlineData(118, 580, 120, Explicit = true)]
    [InlineData(118, 590, 120, Explicit = true)]
    [InlineData(118, 591, 120, Explicit = true)]
    [InlineData(118, 610, 120, Explicit = true)]
    [InlineData(118, 1000, 200, Explicit = true)]
    [InlineData(118, 920, Explicit = true)]
    [InlineData(119, Explicit = true)]
    [InlineData(120, Explicit = true)]
    [InlineData(124, Explicit = true)]
    [InlineData(128, Explicit = true)]
    [InlineData(132, Explicit = true)]
    [InlineData(136, Explicit = true)]
    [InlineData(140, Explicit = true)]
    [InlineData(150, Explicit = true)]
    [InlineData(151, Explicit = true)]
    [InlineData(155, Explicit = true)]
    [InlineData(162, Explicit = true)]
    [InlineData(164, Explicit = true)]
    [InlineData(168, Explicit = true)]
    [InlineData(176, Explicit = true)]
    [InlineData(184, Explicit = true)]
    [InlineData(192, Explicit = true)]
    [InlineData(200, Explicit = true)]
    [InlineData(247, Explicit = true)]
    [InlineData(253, Explicit = true)]
    [InlineData(265, Explicit = true)]
    [InlineData(270, Explicit = true)]
    [InlineData(300, Explicit = true)]
    public void The_whole_run_leaves_libred_and_ace_with_the_same_file(int count, int bulkRows = 1000, int payloadLength = 150)
    {
        string[] statements = Statements();
        if (count > 0) statements = statements[..count];
        if (payloadLength != 150)
            statements[117] = statements[117].Replace("String(150, 'p')", $"String({payloadLength}, 'p')", StringComparison.Ordinal);
        if (bulkRows < 0)
        {
            string bulk = statements[117];
            statements[117] = bulk.Replace("ORDER BY 1", $"WHERE a.D * 100 + b.D * 10 + c.D < {-bulkRows} ORDER BY 1", StringComparison.Ordinal);
            statements = [.. statements, bulk.Replace("ORDER BY 1", $"WHERE a.D * 100 + b.D * 10 + c.D >= {-bulkRows} ORDER BY 1", StringComparison.Ordinal)];
        }
        else if (bulkRows != 1000)
            statements[117] = statements[117].Replace("ORDER BY 1", $"WHERE a.D * 100 + b.D * 10 + c.D < {bulkRows} ORDER BY 1", StringComparison.Ordinal);
        string? origin = CreateThroughDao();
        Assert.SkipWhen(origin is null, "DAO is not registered in this bitness.");
        string ace = TemporaryDatabase.CopyPath(origin, "wholefile-ace-");
        string noise = TemporaryDatabase.CopyPath(origin, "wholefile-noise-");
        string libred = TemporaryDatabase.CopyPath(origin, "wholefile-libred-");
        try
        {
            void Snapshot(string path, string label)
            {
                if (bulkRows == 1000 || payloadLength != 150) return;
                Thread.Sleep(3000);
                string snapshot = TemporaryDatabase.CopyPath(path, "continuous-live-");
                try
                {
                    using var database = JetDatabase.Open(snapshot, JetOpenMode.Read);
                    var free = PageGroupProbeTest.GlobalFree(database.OpenTable("Bulk"), 256);
                    output.WriteLine($"{label} live free: {string.Join(",", free.Where(p => p >= 140 && p < 240).Order())}");
                }
                finally { TemporaryDatabase.Delete(snapshot); }
            }
            string?[] aceErrors = RunThroughAce(ace, statements, () => Snapshot(ace, "ACE"));
            using (AceTestDatabase.Open(noise)) { }
            string?[] libredErrors = RunThroughLibRed(libred, statements, () => Snapshot(libred, "LibRed"));

            var report = new StringBuilder();
            report.AppendLine(CultureInfo.InvariantCulture, $"{statements.Length} statements");
            for (int i = 0; i < statements.Length; i++)
                if (aceErrors[i] is not null || libredErrors[i] is not null)
                    report.AppendLine(CultureInfo.InvariantCulture,
                        $"  #{i + 1} {statements[i]}\n      ACE: {aceErrors[i] ?? "ok"}\n      LibRed: {libredErrors[i] ?? "ok"}");
            report.Append(Compare(origin, ace, noise, libred).Report);
            if (statements.Length >= 117)
            {
                report.AppendLine($"ACE placement: {PageGroupProbeTest.Runs(ace)}");
                report.AppendLine($"LibRed placement: {PageGroupProbeTest.Runs(libred)}");
                foreach (string path in new[] { ace, libred })
                {
                    using var database = JetDatabase.Open(path, JetOpenMode.Read);
                    Table bulk = database.OpenTable("Bulk");
                    foreach (var index in bulk.Definition.Indexes)
                        report.AppendLine($"{(path == ace ? "ACE" : "LibRed")} {index.Name} pages: {string.Join(",", bulk.UsageMap.PagesInMap(index.UsageMap.Row, index.UsageMap.Page))}");
                }
            }
            output.WriteLine(report.ToString());
        }
        finally
        {
            foreach (string path in new[] { origin, ace, noise, libred }) TemporaryDatabase.Delete(path);
        }
    }

    /// <summary>The whole run without the statements that create, run or drop a stored query, which asserts the two
    /// files match: those leave ACE's compiled plan in MSysObjects.Lv, a memory image LibRed does not write, and the
    /// pages it takes shift every later allocation. On an ACE 12 file and on a Jet 4 one; and with the statements in
    /// transactions, every other group rolled back and then run again, the rest committed.</summary>
    [Theory]
    [InlineData(Ace12, false)]
    [InlineData(Jet4, false)]
    // Open: a run in transactions refuses DELETE FROM SelfRef in ACE, the table in use (libred-jet-locking).
    [InlineData(Ace12, true, Explicit = true)]
    [InlineData(Ace12, true, 12, Explicit = true)] // prefixes locate where a run in transactions diverges
    [InlineData(Ace12, true, 24, Explicit = true)]
    [InlineData(Ace12, true, 28, Explicit = true)]
    [InlineData(Ace12, true, 32, Explicit = true)]
    [InlineData(Ace12, true, 33, Explicit = true)]
    [InlineData(Ace12, true, 34, Explicit = true)]
    [InlineData(Ace12, true, 35, Explicit = true)]
    [InlineData(Ace12, true, 36, Explicit = true)]
    [InlineData(Ace12, true, 40, Explicit = true)]
    [InlineData(Ace12, true, 44, Explicit = true)]
    [InlineData(Ace12, true, 48, Explicit = true)]
    [InlineData(Ace12, true, 72, Explicit = true)]
    [InlineData(Ace12, true, 76, Explicit = true)]
    [InlineData(Ace12, true, 80, Explicit = true)]
    [InlineData(Ace12, true, 84, Explicit = true)]
    [InlineData(Ace12, true, 85, Explicit = true)]
    [InlineData(Ace12, true, 86, Explicit = true)]
    [InlineData(Ace12, true, 87, Explicit = true)]
    [InlineData(Ace12, true, 88, Explicit = true)]
    [InlineData(Ace12, true, 92, Explicit = true)]
    [InlineData(Ace12, true, 96, Explicit = true)]
    public void The_whole_run_without_stored_queries_leaves_libred_and_ace_with_the_same_file(int version, bool transactions, int count = 0)
    {
        string[] statements = [.. Statements().Where(s => !s.StartsWith("CREATE VIEW", StringComparison.Ordinal)
            && !s.StartsWith("CREATE PROCEDURE", StringComparison.Ordinal) && !s.StartsWith("EXECUTE", StringComparison.Ordinal)
            && !s.StartsWith("DROP VIEW", StringComparison.Ordinal) && !s.StartsWith("DROP PROCEDURE", StringComparison.Ordinal))];
        if (count > 0) statements = statements[..count];
        if (transactions)
        {
            // Groups of up to four, an ALTER or DROP always opening one: ACE cannot lock a table for either once
            // the transaction has used it, a limit of its locking LibRed does not copy.
            var groups = new List<List<string>>();
            foreach (string statement in statements)
            {
                if (groups.Count == 0 || groups[^1].Count == 4
                    || statement.StartsWith("ALTER", StringComparison.Ordinal) || statement.StartsWith("DROP", StringComparison.Ordinal))
                    groups.Add([]);
                groups[^1].Add(statement);
            }
            statements = [.. groups.SelectMany((group, i) => i % 2 == 0
                ? (string[])["BEGIN TRANSACTION", .. group, "ROLLBACK TRANSACTION", .. group]
                : ["BEGIN TRANSACTION", .. group, "COMMIT TRANSACTION"])];
        }
        AssertSameFile(CreateThroughDao(version), statements);
    }

    /// <summary>A key smaller than every key of a leaf full of one duplicated key: the new entry is the leaf's first,
    /// so it splits there, its entries compressed to a byte or two.</summary>
    [Fact]
    public void A_new_first_key_on_a_leaf_of_duplicates_leaves_libred_and_ace_with_the_same_file() =>
        AssertSameFile(CreateThroughDao(Ace12),
        [
            "CREATE TABLE Digit (D INTEGER)",
            .. Enumerable.Range(0, 10).Select(d => $"INSERT INTO Digit (D) VALUES ({d})"),
            "CREATE TABLE T (Id LONG, G LONG)",
            "CREATE INDEX ixG ON T (G)",
            "INSERT INTO T (Id, G) SELECT a.D * 100 + b.D * 10 + c.D, 2 FROM Digit a, Digit b, Digit c ORDER BY 1",
            "INSERT INTO T (Id, G) SELECT 1000 + a.D * 100 + b.D * 10 + c.D, 2 FROM Digit a, Digit b, Digit c ORDER BY 1",
            "INSERT INTO T (Id, G) VALUES (5000, 1)",
        ]);

    /// <summary>An index dropped and another created on the same table — or a row deleted and another inserted — on
    /// their own and in one transaction.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void An_index_swapped_leaves_libred_and_ace_with_the_same_file(bool inTransaction, bool rows = false)
    {
        string[] swap = rows
            ? ["DELETE FROM C WHERE Id = 3", "INSERT INTO C (Name, City) VALUES ('Customer 99', 'City 9')"]
            : ["DROP INDEX ixCity ON C", "CREATE INDEX ixName ON C (Name)"];
        AssertSameFile(CreateThroughDao(Ace12),
        [
            "CREATE TABLE C (Id COUNTER CONSTRAINT pkC PRIMARY KEY, Name TEXT(50), City TEXT(50))",
            "CREATE INDEX ixCity ON C (City)",
            .. Enumerable.Range(1, 12).Select(i => $"INSERT INTO C (Name, City) VALUES ('Customer {i:00}', 'City {i % 5}')"),
            .. inTransaction ? ["BEGIN TRANSACTION", .. swap, "COMMIT TRANSACTION"] : swap,
        ]);
    }

    /// <summary>INSERTs with long values in one transaction, committed or rolled back: a shared LibRed writes the run they
    /// take ahead of COMMIT and lets page 1 go (locking.md §8.3), and ends with the file ACE ends with either way.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void INSERTs_with_long_values_in_a_transaction_leave_libred_and_ace_with_the_same_file(bool commit)
    {
        // 3,000 characters in 250-character literals, as many as ACE takes in one expression (more are "too complex"):
        // forty of them need more pages than one run of 32 holds.
        string memo = string.Join(" & ", Enumerable.Range(0, 12).Select(i => $"'{new string((char)('a' + i), 250)}'"));
        AssertSameFile(CreateThroughDao(Ace12),
        [
            "CREATE TABLE T (Id COUNTER CONSTRAINT pkT PRIMARY KEY, A TEXT(20), M MEMO)",
            "INSERT INTO T (A) VALUES ('one')",
            "INSERT INTO T (A) VALUES ('two')",
            "BEGIN TRANSACTION",
            .. Enumerable.Range(3, 40).Select(i => $"INSERT INTO T (A, M) VALUES ('row {i}', {memo})"),
            commit ? "COMMIT TRANSACTION" : "ROLLBACK TRANSACTION",
        ]);
    }

    /// <summary>Writes to calculated and complex columns, which ACE's DDL cannot create: DAO creates them, with a
    /// complex column's first values, in the file both engines start from — the calculated column raising it to the
    /// 2010 format — and the statements insert, update and delete through them, run through DAO.</summary>
    // Open: the owner table's rows land on other pages through DAO's INSERT than LibRed places them.
    [Fact(Explicit = true)]
    public void Writes_to_calculated_and_complex_columns_leave_libred_and_ace_with_the_same_file()
    {
        string attachment = TemporaryDatabase.CreatePath("wholefile-attachment-") + ".txt";
        File.WriteAllText(attachment, new string('a', 3000));
        try
        {
            string? origin = CreateThroughDao(Ace12, database =>
            {
                object calculated = Invoke(database, "CreateTableDef", "Calc")!;
                object fields = Get(calculated, "Fields");
                Invoke(fields, "Append", Invoke(calculated, "CreateField", "Id", DaoLong)!);
                Invoke(fields, "Append", Invoke(calculated, "CreateField", "Qty", DaoLong)!);
                Invoke(fields, "Append", Invoke(calculated, "CreateField", "Txt", DaoText, 255)!);
                foreach ((string name, int type, string expression) in new[]
                {
                    ("Twice", DaoLong, "[Qty]*2"), ("Label", DaoText, "\"n=\" & [Qty]"), ("Long", DaoMemo, "[Txt] & [Txt] & [Txt] & [Txt]"),
                })
                {
                    object field = Invoke(calculated, "CreateField", name, type)!;
                    Set(field, "Expression", expression);
                    Invoke(fields, "Append", field);
                }
                Invoke(Get(database, "TableDefs"), "Append", calculated);

                object owner = Invoke(database, "CreateTableDef", "Owner")!;
                fields = Get(owner, "Fields");
                Invoke(fields, "Append", Invoke(owner, "CreateField", "Id", DaoLong)!);
                Invoke(fields, "Append", Invoke(owner, "CreateField", "Txt", DaoText, 255)!);
                Invoke(fields, "Append", Invoke(owner, "CreateField", "Numbers", DaoMultiValueLong)!);
                Invoke(fields, "Append", Invoke(owner, "CreateField", "Words", DaoMultiValueText)!);
                Invoke(fields, "Append", Invoke(owner, "CreateField", "Files", DaoAttachment)!);
                Invoke(Get(database, "TableDefs"), "Append", owner);

                object rows = Invoke(database, "OpenRecordset", "Owner")!;
                for (int id = 1; id <= 40; id++)
                {
                    Invoke(rows, "AddNew");
                    Set(Item(Get(rows, "Fields"), "Id"), "Value", id);
                    Set(Item(Get(rows, "Fields"), "Txt"), "Value", new string('t', id * 5));
                    foreach ((string column, object[] values) in new[]
                    {
                        ("Numbers", Enumerable.Range(0, id % 4 + 1).Select(v => (object)(id * 10 + v)).ToArray()),
                        ("Words", Enumerable.Range(0, id % 3).Select(v => (object)new string((char)('a' + v), 40 + id)).ToArray()),
                    })
                    {
                        object child = Get(Item(Get(rows, "Fields"), column), "Value");
                        foreach (object value in values)
                        {
                            Invoke(child, "AddNew");
                            Set(Item(Get(child, "Fields"), "Value"), "Value", value);
                            Invoke(child, "Update");
                        }
                        Invoke(child, "Close");
                    }
                    if (id % 5 == 0)
                    {
                        object files = Get(Item(Get(rows, "Fields"), "Files"), "Value");
                        Invoke(files, "AddNew");
                        Invoke(Item(Get(files, "Fields"), "FileData"), "LoadFromFile", attachment);
                        Invoke(files, "Update");
                        Invoke(files, "Close");
                    }
                    Invoke(rows, "Update");
                }
                Invoke(rows, "Close");
            });
            AssertSameFile(origin,
            [
                "CREATE TABLE Digit (D INTEGER)",
                .. Enumerable.Range(0, 10).Select(d => $"INSERT INTO Digit (D) VALUES ({d})"),
                "INSERT INTO Calc (Id, Qty, Txt) SELECT a.D * 10 + b.D, a.D + b.D, String(a.D * 20 + b.D, 'x') FROM Digit a, Digit b ORDER BY 1",
                "UPDATE Calc SET Qty = Qty + 7 WHERE Id MOD 3 = 0",
                "UPDATE Calc SET Txt = String(250, 'y') WHERE Id MOD 4 = 0",
                "UPDATE Calc SET Txt = 'short' WHERE Id MOD 6 = 0",
                "DELETE FROM Calc WHERE Id MOD 5 = 0",
                "ALTER TABLE Calc ADD COLUMN Extra LONG",
                "CREATE INDEX ixCalcQty ON Calc (Qty)",
                "INSERT INTO Calc (Id, Qty, Txt) SELECT 100 + a.D * 10 + b.D, b.D, String(a.D * 25, 'z') FROM Digit a, Digit b ORDER BY 1",
                "DELETE FROM Owner WHERE Id MOD 4 = 0",
                "UPDATE Owner SET Txt = String(200, 'u') WHERE Id MOD 3 = 0",
                "INSERT INTO Owner (Id, Txt) SELECT 100 + D, 'new' FROM Digit ORDER BY 1",
                "DELETE FROM Owner WHERE Id > 30",
                "DELETE FROM Calc WHERE Id < 50",
                "DELETE FROM Owner",
                "DROP TABLE Calc",
            ], dao: true);
        }
        finally { TemporaryDatabase.Delete(attachment); }
    }

    /// <summary>Writes to tables with a column's and a table's <c>ValidationRule</c>, which only DAO can set: rows the rules
    /// pass and rows they refuse, by INSERT, INSERT … SELECT and UPDATE, with long values and AutoNumbers — a refused row
    /// still uses up its id — over rows that broke a rule before it was set, then DELETE, with and without a WHERE.</summary>
    [Fact]
    public void Writes_against_validation_rules_leave_libred_and_ace_with_the_same_file() =>
        AssertSameFile(CreateThroughDao(Ace12, database =>
        {
            foreach ((string name, string? fieldRule, string? tableRule) in new[]
            {
                ("Ruled", ">= 0", (string?)null), ("Tabled", null, "[V] >= 0 Or [W] Is Null"),
            })
            {
                object table = Invoke(database, "CreateTableDef", name)!;
                object fields = Get(table, "Fields");
                object id = Invoke(table, "CreateField", "Id", DaoLong)!;
                Set(id, "Attributes", 16);   // dbAutoIncrField
                Invoke(fields, "Append", id);
                object v = Invoke(table, "CreateField", "V", DaoLong)!;
                if (fieldRule is not null) Set(v, "ValidationRule", fieldRule);
                Invoke(fields, "Append", v);
                Invoke(fields, "Append", Invoke(table, "CreateField", "W", DaoLong)!);
                Invoke(fields, "Append", Invoke(table, "CreateField", "Body", DaoMemo)!);
                if (tableRule is not null) Set(table, "ValidationRule", tableRule);
                Invoke(Get(database, "TableDefs"), "Append", table);
                object index = Invoke(table, "CreateIndex", "pk" + name)!;
                Set(index, "Primary", true);
                Invoke(Get(index, "Fields"), "Append", Invoke(index, "CreateField", "Id")!);
                Invoke(Get(table, "Indexes"), "Append", index);
                for (int i = 0; i < 6; i++)
                    Invoke(database, "Execute", $"INSERT INTO {name} (V, W, Body) VALUES ({i}, {i}, String({i * 900 + 1}, 'a'))", 128);
            }
            // A rule set over a row that breaks it.
            Invoke(database, "Execute", "CREATE TABLE Late (V LONG, W LONG, Body MEMO)", 128);
            Invoke(database, "Execute", "INSERT INTO Late VALUES (-1, 1, String(2000, 'l'))", 128);
            Invoke(database, "Execute", "INSERT INTO Late VALUES (1, 1, String(2000, 'm'))", 128);
            object defs = Get(database, "TableDefs");
            Invoke(defs, "Refresh");
            Set(Item(Get(Item(defs, "Late"), "Fields"), "V"), "ValidationRule", ">= 0");
        }),
        [
            "INSERT INTO Ruled (V, W, Body) VALUES (10, 10, String(3000, 'b'))",
            "INSERT INTO Ruled (V, W, Body) VALUES (-1, 1, String(3000, 'c'))",
            "INSERT INTO Tabled (V, W, Body) VALUES (-1, 1, String(3000, 'c'))",
            "INSERT INTO Tabled (V, W, Body) VALUES (-1, NULL, String(3000, 'd'))",
            "INSERT INTO Ruled (V, W, Body) SELECT V - 2, W, String(1500, 'e') FROM Ruled",
            "INSERT INTO Ruled (V, W, Body) SELECT V + 20, W, String(1500, 'f') FROM Ruled WHERE V < 3",
            "UPDATE Ruled SET V = -5, Body = String(3500, 'g') WHERE V = 2",
            "UPDATE Ruled SET W = W + 1, Body = String(2500, 'h') WHERE V = 3",
            "UPDATE Tabled SET W = 7 WHERE V = 4",
            "UPDATE Tabled SET V = -9 WHERE V = 1",
            "UPDATE Late SET W = 5",
            "UPDATE Late SET V = V",
            "UPDATE Late SET Body = String(3000, 'n') WHERE V = 1",
            "DELETE FROM Ruled WHERE V = 4",
            "INSERT INTO Ruled (V, W, Body) VALUES (30, 30, String(800, 'i'))",
            "DELETE FROM Tabled",
            "DELETE FROM Late",
            "DELETE FROM Ruled",
        ]);

    /// <summary>A DELETE with no WHERE from a table whose shape decides whether it empties at once or row by row: the
    /// parent of a relationship that is not enforced, a table another table's CHECK reads, and a table with a complex
    /// column (through DAO, as Access deletes it). Each table's rows carry long values on several pages, so the two ways
    /// leave different pages free.</summary>
    [Theory]
    [InlineData("unenforced")]
    [InlineData("check-reads")]
    [InlineData("complex")]
    public void A_delete_without_where_leaves_libred_and_ace_with_the_same_file(string kind)
    {
        string? origin = CreateThroughDao(Ace12, database =>
        {
            void Execute(string sql) => Invoke(database, "Execute", sql, 128);
            switch (kind)
            {
                case "unenforced":
                    Execute("CREATE TABLE P (Id LONG CONSTRAINT pkP PRIMARY KEY, Body MEMO)");
                    Execute("CREATE TABLE C (Id LONG, Pid LONG)");
                    object relation = Invoke(database, "CreateRelation", "relPC", "P", "C", 2)!;   // dbRelationDontEnforce
                    object field = Invoke(relation, "CreateField", "Id")!;
                    Set(field, "ForeignName", "Pid");
                    Invoke(Get(relation, "Fields"), "Append", field);
                    Invoke(Get(database, "Relations"), "Append", relation);
                    for (int i = 1; i <= 6; i++)
                    {
                        Execute($"INSERT INTO P VALUES ({i}, String({i * 700}, 'p'))");
                        Execute($"INSERT INTO C VALUES ({i}, {i})");
                    }
                    break;
                case "check-reads":
                    Execute("CREATE TABLE Audit (Id LONG, Body MEMO)");
                    Execute("CREATE TABLE Setting (Id LONG)");
                    for (int i = 1; i <= 6; i++) Execute($"INSERT INTO Audit VALUES ({i}, String({i * 700}, 'a'))");
                    break;
                default:
                    object owner = Invoke(database, "CreateTableDef", "Owner")!;
                    object fields = Get(owner, "Fields");
                    Invoke(fields, "Append", Invoke(owner, "CreateField", "Id", DaoLong)!);
                    Invoke(fields, "Append", Invoke(owner, "CreateField", "Body", DaoMemo)!);
                    Invoke(fields, "Append", Invoke(owner, "CreateField", "Numbers", DaoMultiValueLong)!);
                    Invoke(Get(database, "TableDefs"), "Append", owner);
                    object rows = Invoke(database, "OpenRecordset", "Owner")!;
                    for (int id = 1; id <= 6; id++)
                    {
                        Invoke(rows, "AddNew");
                        Set(Item(Get(rows, "Fields"), "Id"), "Value", id);
                        Set(Item(Get(rows, "Fields"), "Body"), "Value", new string('o', id * 700));
                        object child = Get(Item(Get(rows, "Fields"), "Numbers"), "Value");
                        for (int v = 0; v < id; v++)
                        {
                            Invoke(child, "AddNew");
                            Set(Item(Get(child, "Fields"), "Value"), "Value", id * 10 + v);
                            Invoke(child, "Update");
                        }
                        Invoke(child, "Close");
                        Invoke(rows, "Update");
                    }
                    Invoke(rows, "Close");
                    break;
            }
        });
        Assert.SkipWhen(origin is null, "DAO is not registered in this bitness.");
        if (kind == "check-reads")
            Assert.All(RunThroughAce(origin, ["ALTER TABLE Setting ADD CONSTRAINT ckSetting CHECK ((SELECT COUNT(*) FROM Audit) >= 0)",
                "INSERT INTO Setting VALUES (1)"]), Assert.Null);
        AssertSameFile(origin, [kind switch { "unenforced" => "DELETE FROM P", "check-reads" => "DELETE FROM Audit", _ => "DELETE FROM Owner" }],
            dao: kind == "complex");
    }

    /// <summary>Writes to append-only memos, each adding a version to the table's hidden history: text of every storage
    /// form, rows refused after their versions are recorded, loads that split the history's three indexes, deletes that
    /// take the versions with their rows or leave them, and the retypes and drops that end a history. Through DAO, as
    /// ACE's OLE DB provider cannot write such a memo.</summary>
    [Theory]
    [InlineData("INSERT INTO T (ID, R, M1, M2) VALUES (1, 1, 'a', 'x')", "UPDATE T SET M1 = 'b'", "UPDATE T SET M2 = 'y', M1 = 'c'",
        "UPDATE T SET M1 = NULL, M2 = ''", "UPDATE T SET N = 5", "INSERT INTO T (ID, R) VALUES (2, 1)")]
    [InlineData("INSERT INTO T (ID, R, M1, M2) SELECT 1, 1, String(40, 'k'), String(300, 'm') FROM One", "UPDATE T SET M1 = M1 & 'z', M2 = M2 & 'z'")]
    [InlineData("INSERT INTO T (ID, R, M1, M2) SELECT 1, 1, String(1500, 'k'), String(1900, 'm') FROM One", "UPDATE T SET M1 = String(1501, 'k'), M2 = String(1901, 'm')",
        "UPDATE T SET M1 = 'short'")]
    [InlineData("INSERT INTO T (ID, R, M1, M2) SELECT 1, 1, String(9000, 'k'), String(7000, 'm') FROM One", "UPDATE T SET M1 = String(9001, 'k'), M2 = String(7001, 'm')",
        "UPDATE T SET M1 = 'short'", "UPDATE T SET M2 = NULL")]
    [InlineData("INSERT INTO T (ID, R, M1) VALUES (1, 1, 'a')", "INSERT INTO T (ID, R, M1) SELECT 1, 1, String(9000, 'k') FROM One",
        "INSERT INTO T (ID, M1, M2) SELECT 2, String(1500, 'k'), 'x' FROM One", "UPDATE T SET M1 = 'b', R = NULL", "INSERT INTO T (ID, R, M1) VALUES (3, 1, 'c')")]
    [InlineData(Load, "DELETE FROM T WHERE ID < 600", LoadMore, "DELETE FROM T", LoadMore)]
    [InlineData("INSERT INTO T (ID, R, M1, M2) VALUES (1, 1, 'a', 'x')", "DROP TABLE T")]
    // Open. Each but the first and the DROP COLUMN differs over plain memos too, if on fewer pages.
    // An UPDATE with no WHERE visits the rows by the primary key through ACE, and one with a WHERE in the table's order;
    // the order shows in the versions. Whether it accounts for every page that differs is not established.
    [InlineData(Load, "UPDATE T SET M1 = M1 & 'z'", Explicit = true)]
    [InlineData(Load, "UPDATE T SET M1 = M1 & 'z', M2 = 'n' WHERE ID MOD 3 = 0", "DELETE FROM T WHERE ID MOD 4 = 0", LoadMore, Explicit = true)]
    // ACE writes a replaced chain's unwritten page when its column's turn comes, after an earlier column's new chain.
    [InlineData("INSERT INTO T (ID, R, M1, M2) SELECT 1, 1, String(1500, 'k'), String(9000, 'm') FROM One",
        "UPDATE T SET M1 = String(9000, 'q'), M2 = String(1500, 'r')", Explicit = true)]
    // The table's definition and properties differ, and its MSysObjects row; the catalog read back agrees
    // (AppendOnlyDropAccessTests). Not traced byte by byte.
    [InlineData(Load, "ALTER TABLE T ALTER COLUMN M1 TEXT(50)", "UPDATE T SET M1 = 'b', M2 = 'y' WHERE ID < 50", Explicit = true)]
    [InlineData(Load, "ALTER TABLE T ALTER COLUMN M1 MEMO", "ALTER TABLE T ALTER COLUMN M2 MEMO", "UPDATE T SET M1 = 'b' WHERE ID < 50", Explicit = true)]
    [InlineData(Load, "ALTER TABLE T DROP COLUMN M1", "UPDATE T SET M2 = 'y' WHERE ID < 50", "ALTER TABLE T DROP COLUMN M2", Explicit = true)]
    // One bit on a page that held the dropped tables' usage maps.
    [InlineData(Load, "DROP TABLE T", Explicit = true)]
    public void Writes_to_append_only_memos_leave_libred_and_ace_with_the_same_file(params string[] statements)
    {
        // Only the Microsoft 365 runtime has DATETIME2, which tells it from ACE 2010 and the 2016 redistributable.
        if (statements.Any(s => s.StartsWith("UPDATE T SET M1 = String(9001", StringComparison.Ordinal)))
            Assert.SkipUnless(AceTestDatabase.SupportsColumnType(Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "DATETIME2"),
                "ACE 2010 cannot update an append-only memo to text that takes more than one page (\"Reserved error (-1517)\").");
        AssertSameFile(CreateThroughDao(Ace12, database =>
        {
            dynamic db = database;
            db.Execute("CREATE TABLE One (D LONG)", 128);
            db.Execute("INSERT INTO One VALUES (1)", 128);
            db.Execute("CREATE TABLE Digit (D LONG)", 128);
            for (int d = 0; d < 10; d++) db.Execute($"INSERT INTO Digit VALUES ({d})", 128);
            db.Execute("CREATE TABLE T (ID LONG CONSTRAINT pkT PRIMARY KEY, M1 MEMO, M2 MEMO, N LONG, R LONG NOT NULL)", 128);
            foreach (string memo in new[] { "M1", "M2" })
            {
                db.TableDefs["T"].Fields[memo].AllowZeroLength = true;
                db.TableDefs["T"].Fields[memo].AppendOnly = true;
            }
        }), statements, dao: true);
    }

    /// <summary>A thousand rows loaded into append-only memos, from each of the eight places a file can end in an
    /// eight-page group: the history gives back its unused group pages after each version, and the table keeps its own.
    /// With <paramref name="width"/> 9 some of the text takes long-value pages among theirs.</summary>
    [Theory]
    [MemberData(nameof(WidthsAndFillers))]
    public void A_load_of_append_only_memos_leaves_libred_and_ace_with_the_same_file(int width, int filler) =>
        AssertSameFile(CreateThroughDao(Ace12, database =>
        {
            dynamic db = database;
            db.Execute("CREATE TABLE Filler (A TEXT(255), B TEXT(255), C TEXT(255), D TEXT(255), E TEXT(255), F TEXT(255), G TEXT(255))", 128);
            string wide = string.Join(", ", Enumerable.Repeat($"'{string.Concat(Enumerable.Repeat("\u0416\u4E2D", 127))}'", 7));
            for (int i = 0; i < filler; i++) db.Execute($"INSERT INTO Filler VALUES ({wide})", 128);
            db.Execute("CREATE TABLE Digit (D LONG)", 128);
            for (int d = 0; d < 10; d++) db.Execute($"INSERT INTO Digit VALUES ({d})", 128);
            db.Execute("CREATE TABLE T (ID LONG CONSTRAINT pkT PRIMARY KEY, M1 MEMO, M2 MEMO, N LONG, R LONG NOT NULL)", 128);
            foreach (string memo in new[] { "M1", "M2" })
            {
                db.TableDefs["T"].Fields[memo].AllowZeroLength = true;
                db.TableDefs["T"].Fields[memo].AppendOnly = true;
            }
        }), [Load.Replace("b.D * 9", $"b.D * {width}", StringComparison.Ordinal)], dao: true);

    public static MatrixTheoryData<int, int> WidthsAndFillers => new([0, 9], [0, 1, 2, 3, 4, 5, 6, 7]);

    private const string Load = "INSERT INTO T (ID, R, M1, M2) SELECT a.D * 100 + b.D * 10 + c.D, 1, 'text ' & a.D & b.D & c.D, String(b.D * 9, 'm') " +
        "FROM Digit a, Digit b, Digit c ORDER BY 1";

    private const string LoadMore = "INSERT INTO T (ID, R, M1) SELECT 2000 + b.D * 10 + c.D, 1, String(c.D * 200, 'k') FROM Digit b, Digit c " +
        "WHERE 2000 + b.D * 10 + c.D NOT IN (SELECT ID FROM T) ORDER BY 1";

    /// <summary>Which free-map page a single-page long value goes to: one of up to 256 bytes takes the map's first page,
    /// a larger one only its last, and a fresh page when the last has no room though an earlier one has — over a map
    /// whose last page is not the one written last, and over the pages a DELETE freed.</summary>
    [Theory]
    [InlineData(false, 100)]
    [InlineData(false, 128)]
    [InlineData(false, 129)]
    [InlineData(false, 200)]
    [InlineData(false, 300)]
    [InlineData(false, 600)]
    [InlineData(true, 128)]
    [InlineData(true, 129)]
    [InlineData(true, 300)]
    [InlineData(true, 600)]
    public void A_single_page_long_value_takes_the_page_ace_gives_it(bool delete, int chars)
    {
        string? origin = CreateThroughDao(Ace12, database =>
        {
            Invoke(database, "Execute", "CREATE TABLE R (Id COUNTER CONSTRAINT pkR PRIMARY KEY, V LONG, W LONG, Body MEMO)", 128);
            foreach (int length in delete ? [1, 901, 1801, 2701, 3601, 4501] : new[] { 1801, 901, 150 })
                Invoke(database, "Execute", $"INSERT INTO R (V, W, Body) VALUES ({length}, 0, String({length}, 'a'))", 128);
        });
        Assert.SkipWhen(origin is null, "DAO is not registered in this bitness.");
        string insert = $"INSERT INTO R (V, W, Body) VALUES (99, 99, String({chars}, 'i'))";
        AssertSameFile(origin, delete ? ["DELETE FROM R WHERE V = 3601", insert] : [insert, insert]);
    }

    /// <summary>Narrow rows fill a page to ACE's 255-row cap: the page stays in the free map while it holds 255, and
    /// leaves it only when the next insert finds it full and moves on — in the same session, in a later one, and
    /// within one INSERT … SELECT (measured, each state read after the session closed).</summary>
    [Theory]
    [InlineData(0, 254)]
    [InlineData(0, 255)]
    [InlineData(0, 256)]
    [InlineData(255, 1)]
    [InlineData(254, 2)]
    [InlineData(0, -600)]
    public void Narrow_rows_at_the_page_row_cap_leave_libred_and_ace_with_the_same_file(int before, int inserts)
    {
        string? origin = CreateThroughDao(Ace12, database =>
        {
            Invoke(database, "Execute", "CREATE TABLE N (B BYTE)", 128);
            Invoke(database, "Execute", "CREATE TABLE Source (B BYTE)", 128);
            for (int i = 0; i < -inserts; i++) Invoke(database, "Execute", $"INSERT INTO Source VALUES ({i % 200})", 128);
            for (int i = 0; i < before; i++) Invoke(database, "Execute", $"INSERT INTO N VALUES ({i % 200})", 128);
        });
        AssertSameFile(origin, inserts > 0
            ? [.. Enumerable.Range(0, inserts).Select(i => $"INSERT INTO N VALUES ({i % 200})")]
            : ["INSERT INTO N (B) SELECT B FROM Source"]);
    }

    /// <summary>A table whose indexes carry properties of their own — set through DAO, in blocks under each index's
    /// name — beside a column's, with the plain index named apart from its column.</summary>
    private static string? IndexPropertiesOrigin() => CreateThroughDao(Ace12, database =>
    {
        dynamic db = database;
        db.Execute("CREATE TABLE P (Id LONG CONSTRAINT pkP PRIMARY KEY)", 128);
        db.Execute("CREATE TABLE T (Id LONG CONSTRAINT pkT PRIMARY KEY, Label TEXT(10), Other TEXT(10), Pid LONG CONSTRAINT fkT REFERENCES P (Id))", 128);
        db.Execute("CREATE INDEX IX_Label ON T (Label)", 128);
        db.Execute("CREATE INDEX IX_Other ON T (Other)", 128);
        db.TableDefs.Refresh();
        dynamic table = db.TableDefs["T"];
        dynamic label = table.Fields["Label"];
        label.Properties.Append(label.CreateProperty("Description", 10, "a column note"));
        foreach ((string index, string note) in new[] { ("fkT", "fk note"), ("pkT", "pk note"), ("IX_Label", "an index note"), ("IX_Other", "other note") })
        {
            dynamic ix = table.Indexes[index];
            ix.Properties.Append(ix.CreateProperty("Note", 10, note));
        }
    });

    /// <summary>DROP INDEX and DROP CONSTRAINT on a key take the index's own property block out of the table's blob,
    /// and a relationship's DROP CONSTRAINT leaves its index's block where it was (measured).</summary>
    [Theory]
    [InlineData("DROP INDEX IX_Label ON T")]
    [InlineData("ALTER TABLE T DROP CONSTRAINT pkT")]
    [InlineData("ALTER TABLE T DROP CONSTRAINT fkT")]
    public void Dropping_an_index_with_properties_leaves_libred_and_ace_with_the_same_file(string statement) =>
        AssertSameFile(IndexPropertiesOrigin(), [statement]);

    /// <summary>Renaming an index — through DAO's <c>Index.Name</c>, as ACE has no SQL for it — re-owns its property
    /// block under the new name; renaming a table — DAO's <c>TableDef.Name</c> — advances its DateUpdate, which the
    /// whole-file comparison masks, so it is checked on its own (measured).</summary>
    [Theory]
    [InlineData("index")]
    [InlineData("table")]
    public void A_rename_leaves_libred_and_ace_with_the_same_file(string kind)
    {
        string? origin = IndexPropertiesOrigin();
        Assert.SkipWhen(origin is null, "DAO is not registered in this bitness.");
        string ace = TemporaryDatabase.CopyPath(origin, "wholefile-ace-");
        string noise = TemporaryDatabase.CopyPath(origin, "wholefile-noise-");
        string libred = TemporaryDatabase.CopyPath(origin, "wholefile-libred-");
        try
        {
            DateTime before = DateUpdate(origin, "T");
            Thread.Sleep(1100);   // DateUpdate counts whole seconds and less; a second apart shows it moved
            dynamic db = Invoke(AceTestDatabase.CreateDaoEngine()!, "OpenDatabase", ace)!;
            try
            {
                if (kind == "index") db.TableDefs["T"].Indexes["IX_Label"].Name = "IX_Renamed";
                else db.TableDefs["T"].Name = "T2";
            }
            finally
            {
                db.Close();
                AceTestDatabase.ReleaseAbandonedComObjects();
            }
            RunThroughAce(noise, [], dao: true);
            Assert.All(RunThroughLibRed(libred, [kind == "index" ? "ALTER TABLE T RENAME INDEX IX_Label TO IX_Renamed" : "ALTER TABLE T RENAME TO T2"]),
                Assert.Null);

            string renamed = kind == "index" ? "T" : "T2";
            Assert.True(DateUpdate(ace, renamed) > before, "ACE's rename did not advance DateUpdate.");
            Assert.True(DateUpdate(libred, renamed) > before, "LibRed's rename did not advance DateUpdate.");
            (string report, int pages) = Compare(origin, ace, noise, libred);
            Assert.True(pages == 0, report);
        }
        finally
        {
            foreach (string path in new[] { origin, ace, noise, libred }) TemporaryDatabase.Delete(path);
        }
    }

    /// <summary>The named object's <c>MSysObjects.DateUpdate</c>.</summary>
    private static DateTime DateUpdate(string path, string name)
    {
        using var database = JetDatabase.Open(path, JetOpenMode.Read);
        Table objects = database.OpenTable("MSysObjects");
        int nameAt = objects.Definition.RequireColumn("Name").Index, updateAt = objects.Definition.RequireColumn("DateUpdate").Index;
        return (DateTime)objects.Rows().Single(v => v[nameAt] as string == name)[updateAt]!;
    }

    /// <summary>A row refused after its long values are stored, then more rows in the same session: a failed statement
    /// gives the pages its single-page values took back to the session's reservation, so the next value takes them
    /// again, where a chained value's pages stay taken, and a ROLLBACK keeps both (measured).</summary>
    [Theory]
    [InlineData("INSERT INTO R VALUES (-1, 1, String(1500, 'c'), NULL)", "INSERT INTO R VALUES (5, 5, String(1500, 'd'), NULL)")]
    [InlineData("INSERT INTO R VALUES (-1, 1, String(500, 'c'), NULL)", "INSERT INTO R VALUES (5, 5, String(1500, 'd'), NULL)")]
    [InlineData("INSERT INTO R VALUES (-1, 1, String(1500, 'c'), NULL)", "INSERT INTO R VALUES (5, 5, String(3000, 'd'), NULL)")]
    [InlineData("INSERT INTO R VALUES (-1, 1, String(3000, 'c'), NULL)", "INSERT INTO R VALUES (5, 5, String(1500, 'd'), NULL)")]
    [InlineData("INSERT INTO R VALUES (-1, 1, String(1500, 'c'), String(1500, 'f'))", "INSERT INTO R VALUES (5, 5, String(1500, 'd'), NULL)",
        "INSERT INTO R VALUES (6, 6, String(1500, 'e'), NULL)")]
    [InlineData("INSERT INTO R VALUES (-1, 1, String(3000, 'c'), String(1500, 'f'))", "INSERT INTO R VALUES (5, 5, String(1500, 'd'), NULL)",
        "INSERT INTO R VALUES (6, 6, String(1500, 'e'), NULL)")]
    [InlineData("INSERT INTO R VALUES (-1, 1, String(1500, 'c'), NULL)", "INSERT INTO R VALUES (-2, 1, String(1500, 'g'), NULL)",
        "INSERT INTO R VALUES (5, 5, String(1500, 'd'), NULL)", "INSERT INTO R VALUES (6, 6, String(1500, 'e'), NULL)")]
    [InlineData("INSERT INTO R VALUES (-1, 1, String(1500, 'c'), NULL)", "INSERT INTO R VALUES (6, 6, NULL, NULL)",
        "INSERT INTO R VALUES (5, 5, String(1500, 'd'), NULL)")]
    [InlineData("INSERT INTO R VALUES (2, 2, 'y', NULL)", "INSERT INTO R VALUES (3, 3, 'y', NULL)", "INSERT INTO R VALUES (-9, 0, 'z', NULL)",
        "INSERT INTO R (V, W, Body) SELECT IIf(V = -9, -1, V + 10), W, String(1500, 'c') FROM R ORDER BY V DESC",
        "INSERT INTO R VALUES (5, 5, String(1500, 'd'), NULL)")]
    [InlineData("BEGIN TRANSACTION", "INSERT INTO R VALUES (-1, 1, String(1500, 'c'), NULL)", "INSERT INTO R VALUES (5, 5, String(1500, 'd'), NULL)",
        "COMMIT TRANSACTION", "INSERT INTO R VALUES (6, 6, String(1500, 'e'), NULL)")]
    [InlineData("BEGIN TRANSACTION", "INSERT INTO R VALUES (4, 1, String(1500, 'c'), NULL)", "ROLLBACK TRANSACTION",
        "INSERT INTO R VALUES (5, 5, String(1500, 'd'), NULL)")]
    [InlineData("BEGIN TRANSACTION", "INSERT INTO R VALUES (4, 1, String(3000, 'c'), NULL)", "ROLLBACK TRANSACTION",
        "INSERT INTO R VALUES (5, 5, String(1500, 'd'), NULL)")]
    public void A_refused_rows_long_values_leave_libred_and_ace_with_the_same_file(params string[] statements)
    {
        string? origin = CreateThroughDao(Ace12);
        Assert.SkipWhen(origin is null, "DAO is not registered in this bitness.");
        Assert.All(RunThroughAce(origin, ["CREATE TABLE R (V LONG, W LONG, Body MEMO, Body2 MEMO, CONSTRAINT ck CHECK (V >= 0))",
            "INSERT INTO R VALUES (1, 1, 'x', NULL)"]), Assert.Null);
        AssertSameFile(origin, statements);
    }

    /// <summary>A calculated Memo whose result is a long value, recomputed by an UPDATE of its input: the old result's
    /// pages, a chained one's and a packed page it empties, are freed where ACE frees them — and, beside it, a plain Memo
    /// written the same values — then a row inserted after them.</summary>
    [Theory]
    [InlineData(8, true)]
    // Open: the insert after the frees. ACE does not take the page the calculated result emptied (64) for the new row's
    // long values and extends the file instead; LibRed takes it. With a plain Memo the two agree.
    [InlineData(9, true, Explicit = true)]
    [InlineData(8, false)]
    [InlineData(9, false)]
    public void A_recomputed_calculated_memo_frees_its_old_result_where_ACE_does(int count, bool calculatedColumn) =>
        AssertSameFile(CreateThroughDao(Ace12, database =>
        {
            object calculated = Invoke(database, "CreateTableDef", "Calc")!;
            object fields = Get(calculated, "Fields");
            Invoke(fields, "Append", Invoke(calculated, "CreateField", "Id", DaoLong)!);
            Invoke(fields, "Append", Invoke(calculated, "CreateField", "Txt", DaoMemo)!);
            object field = Invoke(calculated, "CreateField", "Twice", DaoMemo)!;
            if (calculatedColumn) Set(field, "Expression", "[Txt] & [Txt]");
            Invoke(fields, "Append", field);
            Invoke(Get(database, "TableDefs"), "Append", calculated);
        }),
        new (int Id, string Txt, string Twice, bool Insert)[]
        {
            (1, "String(3000, 'a')", "String(6000, 'a')", true),
            (2, "String(400, 'b')", "String(800, 'b')", true),
            (3, "String(500, 'c')", "String(1000, 'c')", true),
            (4, "String(2500, 'd')", "String(5000, 'd')", true),
            (1, "String(2800, 'e')", "String(5600, 'e')", false),
            (2, "'short'", "'shortshort'", false),
            (3, "'short'", "'shortshort'", false),
            (4, "'short'", "'shortshort'", false),
            (5, "String(2000, 'f')", "String(4000, 'f')", true),
        }[..count].Select(s => (s.Insert, calculatedColumn) switch
        {
            (true, true) => $"INSERT INTO Calc (Id, Txt) VALUES ({s.Id}, {s.Txt})",
            (true, false) => $"INSERT INTO Calc (Id, Txt, Twice) VALUES ({s.Id}, {s.Txt}, {s.Twice})",
            (false, true) => $"UPDATE Calc SET Txt = {s.Txt} WHERE Id = {s.Id}",
            (false, false) => $"UPDATE Calc SET Txt = {s.Txt}, Twice = {s.Twice} WHERE Id = {s.Id}",
        }).ToArray(), dao: true);

    /// <summary>A file grown past the 32,000 pages ACE's inline global free map covers, so the map turns to bitmap
    /// pages and a second bitmap's range is reached, then rows deleted, updated, indexed and added again.</summary>
    [Theory]
    // Open: at 16 one stale bit on page 1, in the inline global map its promotion leaves behind: ACE's primary key had let
    // go of page 27,799 by then, LibRed's still held it. Later statements write over it.
    [InlineData(0)]
    [InlineData(13)] // prefixes locate where the large file diverges
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16, Explicit = true)]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    [InlineData(20)]
    public void A_file_past_the_inline_free_map_leaves_libred_and_ace_with_the_same_file(int count)
    {
        string[] statements = LargeFileStatements();
        AssertSameFile(CreateThroughDao(Ace12), count > 0 ? statements[..count] : statements);
    }

    /// <summary>The large-file run: <paramref name="secondRows"/> rows in the second insert,
    /// <paramref name="fourthRows"/> in the fourth and <paramref name="fifthRows"/> in the fifth, one row to a data
    /// page.</summary>
    private static string[] LargeFileStatements(int secondRows = 10000, int fourthRows = 3000, int fifthRows = 1500)
    {
        string Insert(int from, int rows) => WideInsert(from, rows);
        return
        [
            "CREATE TABLE Digit (D INTEGER)",
            .. Enumerable.Range(0, 10).Select(d => $"INSERT INTO Digit (D) VALUES ({d})"),
            "CREATE TABLE Wide (Id LONG CONSTRAINT pkWide PRIMARY KEY, Grp LONG, A TEXT(255), B TEXT(255), C TEXT(255), "
                + "E TEXT(255), F TEXT(255), G TEXT(255), H TEXT(255))",
            Insert(0, 10000), Insert(10000, secondRows), Insert(20000, 10000), Insert(30000, fourthRows),
            "DELETE FROM Wide WHERE Id MOD 7 = 0",
            "UPDATE Wide SET A = 'short' WHERE Id MOD 11 = 0",
            "CREATE INDEX ixWideGrp ON Wide (Grp)",
            Insert(40000, fifthRows),
            "DELETE FROM Wide WHERE Id >= 31000 AND Id < 32000",
            Insert(50000, 500),
        ];
    }

    /// <summary>Inserts <paramref name="rows"/> rows into the large-file run's Wide from Id <paramref name="from"/>,
    /// Grp the Id's last digit. Seven uncompressed 255-character texts make a row of over 3,500 bytes: one row to a
    /// data page.</summary>
    private static string WideInsert(int from, int rows) =>
        "INSERT INTO Wide (Id, Grp, A, B, C, E, F, G, H) SELECT " +
        $"{from} + a.D * 1000 + b.D * 100 + c.D * 10 + d.D, d.D, " +
        string.Join(", ", Enumerable.Repeat("String(255, 'w')", 7)) +
        $" FROM Digit a, Digit b, Digit c, Digit d WHERE a.D * 1000 + b.D * 100 + c.D * 10 + d.D < {rows} ORDER BY 1";

    // PROBE: a CREATE INDEX on Wide's Grp — ten keys, each held by a tenth of the rows — over rows inserted in one go.
    // After the large-file run's first count statements. With delete, every seventh row goes first; with update, every
    // eleventh row's A is shortened first.
    // PROBE: DELETEs that empty one-row pages away from the table's lowest page — which emptied page each keeps.
    /// <summary>A sequence of Id ranges deleted, one DELETE a range, over 30 one-row pages (Id n on page 48 + n): each
    /// keeps an emptied page only where the free-pages map marks nothing below it.</summary>
    [Theory]
    [InlineData("0-4,10-19")]
    [InlineData("10-24")]
    [InlineData("20-24,10-19")]
    [InlineData("10-19,0-4")]
    [InlineData("10-19,20-24")]
    public void A_delete_keeps_an_emptied_page_with_none_lower_in_the_free_map(string ranges) =>
        AssertSameFile(CreateThroughDao(Ace12),
        [
            .. LargeFileStatements()[..12], WideInsert(0, 30),
            .. ranges.Split(',').Select(r => r.Split('-')).Select(r => $"DELETE FROM Wide WHERE Id >= {r[0]} AND Id <= {r[1]}"),
        ]);

    /// <summary>A range DELETE that empties a middle leaf of a 2,000-row primary key — or, with
    /// <paramref name="keepOne"/>, leaves it one entry: the leaf keeps its prefix, and an emptied one is written
    /// empty before it is freed.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_delete_keeps_an_index_leafs_prefix_down_to_none(bool keepOne)
    {
        const string n = "a.D * 1000 + b.D * 100 + c.D * 10 + d.D";
        AssertSameFile(CreateThroughDao(Ace12),
        [
            .. LargeFileStatements()[..11],
            "CREATE TABLE T (Id LONG CONSTRAINT pkT PRIMARY KEY, X LONG)",
            $"INSERT INTO T (Id, X) SELECT {n}, 1 FROM Digit a, Digit b, Digit c, Digit d WHERE {n} < 2000 ORDER BY 1",
            "DELETE FROM T WHERE Id BETWEEN 500 AND 1400" + (keepOne ? " AND Id <> 900" : ""),
        ]);
    }

    // PROBE: ACE alone, statement by statement: Wide's free-pages map (form, start, the pages it marks) and pages 48-82
    // (type and row count), after each of a sequence of statements over 30 one-row pages.
    [Theory(Explicit = true)]
    [InlineData("D10-19|D20-24")]
    [InlineData("D20-24|D10-19")]
    [InlineData("D10-19|I200|D20-24")]
    [InlineData("D0-4|D10-19")]
    public void Probe_the_free_map_through_deletes(string steps)
    {
        string? origin = CreateThroughDao(Ace12);
        Assert.SkipWhen(origin is null, "DAO is not registered in this bitness.");
        string path = TemporaryDatabase.CopyPath(origin, "freemap-");
        try
        {
            RunThroughAce(path, [.. LargeFileStatements()[..12], WideInsert(0, 30)]);
            output.WriteLine($"start: {State(path)}");
            foreach (string step in steps.Split('|'))
            {
                string sql = step[0] == 'D'
                    ? $"DELETE FROM Wide WHERE Id >= {step[1..].Split('-')[0]} AND Id <= {step[1..].Split('-')[1]}"
                    : WideInsert(int.Parse(step[1..], CultureInfo.InvariantCulture), 1);
                Assert.All(RunThroughAce(path, [sql]), e => Assert.Null(e));
                output.WriteLine($"{step}: {State(path)}");
            }
        }
        finally
        {
            TemporaryDatabase.Delete(origin);
            TemporaryDatabase.Delete(path);
        }

        static string State(string path)
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Read);
            Catalog.TableDefinition wide = db.Catalog.FindTable("Wide")!;
            (int row, int page) = db.Channel.ReadPage(wide.DefinitionPage).ReadRecordPointer(db.Format.TdefFreePagesOffset);
            (IO.PageBuffer holder, _, DataPage.RowSlot slot) = Storage.UsageMap.ReadRecord(db.Channel, row, page, "free");
            byte[] record = holder.Span.Slice(slot.Offset, slot.Length).ToArray();
            string form = Storage.UsageMap.RecordType(record) == UsageMapType.Inline
                ? $"inline start {Storage.UsageMap.StartPage(record, db.Format)}" : "reference";
            var marked = new Storage.UsageMap(db.Channel, wide).FreeDataPages().Order();
            var pages = Enumerable.Range(48, 35).Where(p => p < db.Channel.PageCount).Select(p =>
            {
                ReadOnlySpan<byte> bytes = db.Channel.ReadPage(p).Span;
                return $"{p}:{bytes[0]:X2}{bytes[1]:X2}/{BinaryPrimitives.ReadUInt16LittleEndian(bytes[0x0C..])}";
            });
            return $"free map {form} [{string.Join(",", marked)}]; {string.Join(" ", pages)}";
        }
    }

    /// <summary>Rows inserted in key order, <paramref name="zeros"/> of key 0 then 300 of key 1, into an index made
    /// before them (<paramref name="indexFirst"/>) or built over them after: key 1 arrives at the right edge of a leaf
    /// of key 0's duplicates, which could store it at a smaller prefix or split.</summary>
    [Theory]
    [InlineData(2304, true)]
    [InlineData(2304, false)]
    [InlineData(2604, true)]
    [InlineData(2604, false)]
    public void A_new_key_at_the_right_edge_of_a_leaf_of_duplicates_leaves_libred_and_ace_with_the_same_file(int zeros, bool indexFirst)
    {
        const string n = "a.D * 1000 + b.D * 100 + c.D * 10 + d.D";
        string insert = $"INSERT INTO T (Id, G) SELECT {n}, IIf({n} < {zeros}, 0, 1) FROM Digit a, Digit b, Digit c, Digit d "
            + $"WHERE {n} < {zeros + 300} ORDER BY 2, 1";
        AssertSameFile(CreateThroughDao(Ace12),
        [
            .. LargeFileStatements()[..11],
            "CREATE TABLE T (Id LONG, G LONG)",
            .. indexFirst ? ["CREATE INDEX ixG ON T (G)", insert] : new[] { insert, "CREATE INDEX ixG ON T (G)" },
        ]);
    }

    // Lists the new index's leaves in page order — entries, compressed bytes, first and last trailer — where they differ.
    [Theory(Explicit = true)]
    [InlineData(15)]
    public void Probe_create_index_on_a_duplicated_key(int count, bool delete = false, bool update = false)
    {
        string[] statements = [.. LargeFileStatements()[..count],
            .. delete ? ["DELETE FROM Wide WHERE Id MOD 7 = 0"] : Array.Empty<string>(),
            .. update ? ["UPDATE Wide SET A = 'short' WHERE Id MOD 11 = 0"] : Array.Empty<string>(),
            "CREATE INDEX ixWideGrp ON Wide (Grp)"];
        string? origin = CreateThroughDao(Ace12);
        Assert.SkipWhen(origin is null, "DAO is not registered in this bitness.");
        string ace = TemporaryDatabase.CopyPath(origin, "dupindex-ace-"), libred = TemporaryDatabase.CopyPath(origin, "dupindex-libred-");
        try
        {
            RunThroughAce(ace, statements);
            RunThroughLibRed(libred, statements);
            string[] a = Leaves(ace), l = Leaves(libred);
            output.WriteLine($"leaves: ACE {a.Length}, LibRed {l.Length}");
            for (int i = 0; i < Math.Max(a.Length, l.Length); i++)
                if (i >= a.Length || i >= l.Length || a[i] != l[i])
                    output.WriteLine($"#{i}: ACE {(i < a.Length ? a[i] : "-")} | LibRed {(i < l.Length ? l[i] : "-")}");
        }
        finally
        {
            foreach (string path in new[] { origin, ace, libred }) TemporaryDatabase.Delete(path);
        }

        static string[] Leaves(string path)
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Read);
            Catalog.TableDefinition wide = db.Catalog.FindTable("Wide")!;
            IndexDef grp = wide.Indexes.Single(i => i.Name == "ixWideGrp");
            var result = new List<string>();
            foreach (int number in new Storage.UsageMap(db.Channel, wide).PagesInMap(grp.UsageMap.Row, grp.UsageMap.Page).Order())
            {
                IndexTree.CheckedPage page = IndexTree.Read(db.Channel, number, wide.DefinitionPage);
                if (PageHeader.ReadType(db.Channel.ReadPage(number).Span) != PageType.LeafIndexPage) continue;
                var entries = IndexTree.DecodeEntries(page).ToList();
                result.Add($"{number}: {entries.Count} at {IndexTree.ReadCompressedByteCount(db.Channel.ReadPage(number).Span, db.Format)}, "
                    + $"{entries[0].Trailer:X8}..{entries[^1].Trailer:X8}");
            }
            return [.. result];
        }
    }

    // PROBE: the global maps and Wide's usage maps after the first count statements of the large-file run, in each
    // engine — where each map turns reference form and where its bitmap pages go — with the last pages' layout.
    // With lowFree, a dropped table leaves free pages low in the file and the second insert runs in a session of its
    // own: whether the bitmap page takes one of those or the index group's held page. With splitAt, the statements from
    // there on run in a session of their own.
    [Theory(Explicit = true)]
    [InlineData(10000, false, 17)]
    [InlineData(10000, false, 18)]
    [InlineData(10000, false, 20)]
    public void Probe_large_file_usage_maps(int rows, bool lowFree, int count = 14, int fourthRows = 3000, int splitAt = 0,
        int deleteBelow = 0, int fifthRows = 1500)
    {
        // deleteBelow: the run's DELETE of every seventh row, only below that Id, after the first count statements.
        string[] statements = [.. LargeFileStatements(rows, fourthRows, fifthRows)[..count],
            .. deleteBelow > 0 ? [$"DELETE FROM Wide WHERE Id MOD 7 = 0 AND Id < {deleteBelow}"] : Array.Empty<string>()];
        string[][] sessions = splitAt > 0 ? [statements[..splitAt], statements[splitAt..]] : lowFree
            ?
            [
                [
                    .. statements[..11],
                    "CREATE TABLE Filler (Id LONG, A TEXT(255), B TEXT(255), C TEXT(255), E TEXT(255), F TEXT(255), G TEXT(255), H TEXT(255))",
                    "INSERT INTO Filler (Id, A, B, C, E, F, G, H) SELECT D, " + string.Join(", ", Enumerable.Repeat("String(255, 'f')", 7)) + " FROM Digit",
                    .. statements[11..13],
                    "DROP TABLE Filler",
                ],
                [statements[13]],
            ]
            : [statements];
        string? origin = CreateThroughDao(Ace12);
        Assert.SkipWhen(origin is null, "DAO is not registered in this bitness.");
        string ace = TemporaryDatabase.CopyPath(origin, "largemaps-ace-"), libred = TemporaryDatabase.CopyPath(origin, "largemaps-libred-");
        try
        {
            foreach (string[] session in sessions)
            {
                Assert.All(RunThroughAce(ace, session), e => Assert.Null(e));
                Assert.All(RunThroughLibRed(libred, session), e => Assert.Null(e));
                if (lowFree) output.WriteLine($"ACE free below the end after a session: {FreeBelowEnd(ace)}");
            }
            output.WriteLine($"ACE:    {Maps(ace)}");
            output.WriteLine($"LibRed: {Maps(libred)}");
            output.WriteLine($"ACE free below the end:    {FreeBelowEnd(ace)}");
            output.WriteLine($"LibRed free below the end: {FreeBelowEnd(libred)}");
            foreach ((string name, string path) in new[] { ("ACE", ace), ("LibRed", libred) })
            {
                output.WriteLine($"{name} page 1 below its records: {NonZero(path, 1)[..Math.Min(400, NonZero(path, 1).Length)]}");
                output.WriteLine($"{name} layout: {RollbackAllocationProbeTest.Describe(path, 33148, 33200)}");
            }
        }
        finally
        {
            foreach (string path in new[] { origin, ace, libred }) TemporaryDatabase.Delete(path);
        }

        // The page's slot entries, then each run of non-zero bytes between its slot directory and its lowest record.
        static string NonZero(string path, int number)
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Read);
            JetFormatBase format = db.Format;
            byte[] page = db.Channel.ReadPage(number).Span.ToArray();
            int rows = BinaryPrimitives.ReadUInt16LittleEndian(page.AsSpan(0x0C));
            var slots = Enumerable.Range(0, rows).Select(r => DataPage.ReadSlot(page, format, r)).ToArray();
            int from = 0x0E + 2 * rows, to = slots.Min(s => s.Offset);
            var text = new StringBuilder(string.Join(" ", slots.Select(s => $"{s.Offset:X3}/{(int)s.Flags:X4}")) + " |");
            for (int i = from; i < to; i++)
            {
                if (page[i] == 0) continue;
                int end = i;
                while (end < to && page[end] != 0) end++;
                text.Append($" {i:X3}:{Convert.ToHexString(page, i, end - i)}");
                i = end;
            }
            return text.ToString();
        }

        static string FreeBelowEnd(string path)
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Read);
            int pages = db.Channel.PageCount;
            return string.Join(",", PageGroupProbeTest.GlobalFree(db.OpenTable("MSysObjects"), pages).Where(p => p < pages).Order());
        }

        static string Maps(string path)
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Read);
            JetFormatBase format = db.Format;
            Catalog.TableDefinition wide = db.Catalog.FindTable("Wide")!;
            IO.PageBuffer tdef = db.Channel.ReadPage(wide.DefinitionPage);
            var maps = new Storage.UsageMap(db.Channel, wide);
            var text = new StringBuilder($"{db.Channel.PageCount} pages");
            var page0 = new DatabaseDefinitionPage();
            page0.Read(db.Channel.ReadPageShared(0), format);
            foreach ((string name, (int row, int page)) in new[]
                {
                    ("global free", page0.FreePagesMap),
                    ("global released", page0.ReleasedPagesMap),
                    ("owned", tdef.ReadRecordPointer(format.TdefOwnedPagesOffset)),
                    ("free", tdef.ReadRecordPointer(format.TdefFreePagesOffset)),
                }.Concat(wide.Indexes.GroupBy(i => i.RealIndexOrdinal).Select(g => (g.First().Name, g.First().UsageMap))))
            {
                (IO.PageBuffer holder, _, DataPage.RowSlot slot) = Storage.UsageMap.ReadRecord(db.Channel, row, page, name);
                byte[] record = holder.Span.Slice(slot.Offset, slot.Length).ToArray();
                text.Append($"; {name} @{page}/{row} free {DataPage.ReadFreeSpace(db.Channel.ReadPage(page).Span, format)}: ");
                if (Storage.UsageMap.RecordType(record) == UsageMapType.Inline)
                    text.Append($"inline start {Storage.UsageMap.StartPage(record, format)} length {record.Length}");
                else
                    text.Append("reference [" + string.Join(",", Enumerable.Range(0, format.UsageMapReferenceSlots)
                        .Select(s => Storage.UsageMap.ReferencePointer(record, s, format)).Where(p => p != 0)) + "]");
                if (name == "free")
                    text.Append($" marking {string.Join(",", maps.FreeDataPages().Order().Take(8))}"
                        + $" ({maps.FreeDataPages().Count()} pages)");
            }
            return text.ToString();
        }
    }

    /// <summary>Runs <paramref name="statements"/> through ACE — over OLE DB, or through DAO with
    /// <paramref name="dao"/> — and through LibRed, each in one session on a copy of <paramref name="origin"/>, and
    /// asserts each statement succeeds or fails in both and the files match.</summary>
    private static void AssertSameFile(string? origin, string[] statements, bool dao = false)
    {
        Assert.SkipWhen(origin is null, "DAO is not registered in this bitness.");
        string ace = TemporaryDatabase.CopyPath(origin, "wholefile-ace-");
        string noise = TemporaryDatabase.CopyPath(origin, "wholefile-noise-");
        string libred = TemporaryDatabase.CopyPath(origin, "wholefile-libred-");
        try
        {
            string?[] aceErrors = RunThroughAce(ace, statements, dao: dao);
            RunThroughAce(noise, [], dao: dao);
            string?[] libredErrors = RunThroughLibRed(libred, statements);

            string outcomes = string.Concat(Enumerable.Range(0, statements.Length)
                .Where(i => aceErrors[i] is null != libredErrors[i] is null)
                .Select(i => $"\n#{i + 1} {statements[i]}\n  ACE: {aceErrors[i] ?? "ok"}\n  LibRed: {libredErrors[i] ?? "ok"}"));
            Assert.True(outcomes.Length == 0, outcomes);
            (string report, int pages) = Compare(origin, ace, noise, libred);
            // Each engine's layout — a small file's whole, a large one's around where the pages first differ — shows
            // where an allocation went its own way.
            if (pages > 0)
            {
                int first = System.Text.RegularExpressions.Regex.Matches(report, @"page (\d+):")
                    .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).Where(p => p > 100).DefaultIfEmpty(38).Min();
                (int from, int to) = new FileInfo(ace).Length < 200 * 4096 ? (38, int.MaxValue) : (Math.Max(38, first - 40), first + 60);
                report += $"\nACE layout: {RollbackAllocationProbeTest.Describe(ace, from, to)}" +
                    $"\nLibRed layout: {RollbackAllocationProbeTest.Describe(libred, from, to)}";
            }
            Assert.True(pages == 0, report);
        }
        finally
        {
            foreach (string path in new[] { origin, ace, noise, libred }) TemporaryDatabase.Delete(path);
        }
    }

    /// <summary>Probe: does ACE's write of page 2 change any byte? Mode A runs each of the first <paramref name="count"/>
    /// statements on a copy of ACE's previous result, through ACE and through LibRed, each in a session that is closed
    /// before page 2 is read, and reports page 2's changed bytes per engine. Mode B runs the same statements in one
    /// ACE session, reading page 2 live (shared read) straight after each statement and again after 1.5 s.</summary>
    [Fact(Explicit = true)]
    public void Probe_page_two_bytes_per_statement()
    {
        const int count = 70, PageSize = 4096;
        string[] statements = Statements()[..count];
        string? origin = CreateThroughDao();
        Assert.SkipWhen(origin is null, "DAO is not registered in this bitness.");

        static byte[] Page2(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] page = new byte[PageSize];
            stream.Seek(2L * PageSize, SeekOrigin.Begin);
            stream.ReadExactly(page);
            return page;
        }
        static string Diff(byte[] before, byte[] after)
        {
            var list = new List<string>();
            int n = 0;
            for (int i = 0; i < PageSize; i++)
                if (before[i] != after[i] && ++n <= 60) list.Add($"{i:X3}:{before[i]:X2}->{after[i]:X2}");
            return n == 0 ? "unchanged" : $"CHANGED {n} bytes [{string.Join(' ', list)}]";
        }

        var log = new StringBuilder();
        string current = origin;
        string? aceB = null;
        try
        {
            string decoded = TemporaryDatabase.CopyPath(origin, "p2-cat-");
            try
            {
                using var database = JetDatabase.Open(decoded, JetOpenMode.Read);
                log.AppendLine(CultureInfo.InvariantCulture, $"LibRed catalog root page (page 0 0x20, decoded): {database.DefinitionPage.CatalogRootPage}");
            }
            finally { TemporaryDatabase.Delete(decoded); }
            byte[] p2 = Page2(origin);
            log.AppendLine(CultureInfo.InvariantCulture, $"origin page 2 header: type {p2[0]:X2} {p2[1]:X2}, bytes 4..8 {BitConverter.ToString(p2, 4, 4)}");

            log.AppendLine("=== Mode A: closed session per statement, copy of ACE's previous result");
            for (int i = 0; i < count; i++)
            {
                string ace = TemporaryDatabase.CopyPath(current, $"p2-ace{i}-");
                string libred = TemporaryDatabase.CopyPath(current, $"p2-lib{i}-");
                byte[] before = Page2(current);
                string? aceError = RunThroughAce(ace, [statements[i]])[0];
                byte[] aceAfter = Page2(ace);
                string? libError = RunThroughLibRed(libred, [statements[i]])[0];
                byte[] libAfter = Page2(libred);
                log.AppendLine(CultureInfo.InvariantCulture,
                    $"#{i + 1,-3} ACE p2 {Diff(before, aceAfter)} | LibRed p2 {Diff(before, libAfter)} | ACE==LibRed p2: {aceAfter.AsSpan().SequenceEqual(libAfter)} | err ACE:{aceError ?? "-"} LibRed:{libError ?? "-"} | {Abbreviate(statements[i])}");
                if (current != origin) TemporaryDatabase.Delete(current);
                current = ace;
                TemporaryDatabase.Delete(libred);
            }
            if (current != origin) TemporaryDatabase.Delete(current);

            log.AppendLine("=== Mode B: one ACE session, live reads");
            aceB = TemporaryDatabase.CopyPath(origin, "p2-live-");
            using (OleDbConnection connection = AceTestDatabase.Open(aceB))
            {
                byte[] last = Page2(aceB);
                for (int i = 0; i < count; i++)
                {
                    try
                    {
                        using OleDbCommand command = connection.CreateCommand();
                        command.CommandText = statements[i];
                        command.ExecuteNonQuery();
                    }
                    catch (OleDbException e) { log.AppendLine(CultureInfo.InvariantCulture, $"#{i + 1} ACE error {e.Message}"); }
                    byte[] immediate = Page2(aceB);
                    Thread.Sleep(1500);
                    byte[] settled = Page2(aceB);
                    log.AppendLine(CultureInfo.InvariantCulture,
                        $"#{i + 1,-3} immediate {Diff(last, immediate)} | settled(1.5s) vs immediate {Diff(immediate, settled)}");
                    last = settled;
                }
            }
        }
        finally
        {
            output.WriteLine(log.ToString());
            if (aceB is not null) TemporaryDatabase.Delete(aceB);
            TemporaryDatabase.Delete(origin);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(138)]
    [InlineData(-1)] // The bulk-allocation statement, independent of corpus numbering.
    [InlineData(0, Jet4)]
    public void Each_statement_leaves_libred_and_ace_with_the_same_file(int statement, int version = Ace12)
    {
        string[] statements = Statements();
        string? origin = CreateThroughDao(version);
        Assert.SkipWhen(origin is null, "DAO is not registered in this bitness.");
        string current = origin;
        var summary = new StringBuilder();
        var details = new StringBuilder();
        var outcomes = new string[statements.Length];
        int same = 0;
        try
        {
            for (int i = 0; i < statements.Length; i++)
            {
                string ace = TemporaryDatabase.CopyPath(current, $"stepfile-ace{i}-");
                bool selected = statement == 0 || statement > 0 && i + 1 == statement
                    || statement == -1 && statements[i].StartsWith("INSERT INTO Bulk (Id, Grp, Label, Payload, Amount) SELECT", StringComparison.Ordinal);
                if (!selected)
                {
                    Assert.Null(RunThroughAce(ace, [statements[i]])[0]);
                    if (current != origin) TemporaryDatabase.Delete(current);
                    current = ace;
                    continue;
                }
                string noise = TemporaryDatabase.CopyPath(current, $"stepfile-noise{i}-");
                string libred = TemporaryDatabase.CopyPath(current, $"stepfile-libred{i}-");
                string? aceError = RunThroughAce(ace, [statements[i]])[0];
                using (AceTestDatabase.Open(noise)) { }
                string? libredError = RunThroughLibRed(libred, [statements[i]])[0];
                CopyQueryPlans(ace, libred);

                (string report, int pages) = Compare(current, ace, noise, libred);
                if (statement == -1)
                {
                    output.WriteLine($"ACE placement: {PageGroupProbeTest.Runs(ace)}");
                    output.WriteLine($"LibRed placement: {PageGroupProbeTest.Runs(libred)}");
                }
                // Both refusing is a match, as in the run above; the files must then be the same as well.
                string outcome = aceError is null != libredError is null
                    ? $"ACE: {aceError ?? "ok"} | LibRed: {libredError ?? "ok"}"
                    : pages == 0 ? "identical" : $"{pages} page(s) differ";
                if (outcome == "identical") same++;
                outcomes[i] = outcome;
                string refusals = aceError is not null && libredError is not null
                    ? $" (both refused — ACE: {aceError} | LibRed: {libredError})" : "";
                summary.AppendLine(CultureInfo.InvariantCulture, $"#{i + 1,-3} {outcome,-22} {Abbreviate(statements[i])}{refusals}");
                if (pages > 0)
                    details.AppendLine(CultureInfo.InvariantCulture, $"==== #{i + 1} {statements[i]}").Append(report);

                // The next statement starts from ACE's result, so each is measured on its own.
                if (current != origin) TemporaryDatabase.Delete(current);
                current = ace;
                TemporaryDatabase.Delete(noise);
                TemporaryDatabase.Delete(libred);
                if (statement != 0) break;
            }

            output.WriteLine($"{same} of {statements.Length} statements left identical files\n{summary}\n{details}");

            var unexpected = new List<string>();
            for (int i = 0; i < statements.Length; i++)
            {
                if (outcomes[i] is null) continue;
                if (outcomes[i] != "identical")
                    unexpected.Add($"#{i + 1} {outcomes[i]}: {Abbreviate(statements[i])}");
            }
            Assert.True(unexpected.Count == 0, string.Join("\n", unexpected));
        }
        finally
        {
            if (current != origin) TemporaryDatabase.Delete(current);
            TemporaryDatabase.Delete(origin);
        }
    }

    /// <summary>A table of one row per page, filled alternately with a second table that is then dropped, so free pages
    /// lie in its own groups, in its first group beside pages other objects hold, and past the end; then
    /// <paramref name="rows"/> more rows in a fresh session, taking its own groups lowest first.</summary>
    [Theory]
    [InlineData(Ace12, 12, 3)]
    [InlineData(Ace12, 12, 12)]
    [InlineData(Ace12, 20, 3)]
    [InlineData(Ace12, 30, 6)]
    [InlineData(Jet4, 12, 3)]
    public void New_rows_take_the_tables_own_groups_as_ace_does(int version, int pairs, int rows)
    {
        const string Wide = "W1 TEXT(255), W2 TEXT(255), W3 TEXT(255), W4 TEXT(255), W5 TEXT(255), W6 TEXT(255), W7 TEXT(255)";
        const string Values = "String(255,'a'), String(255,'b'), String(255,'c'), String(255,'d'), String(255,'e'), String(255,'f'), String(255,'g')";
        string? origin = CreateThroughDao(version);
        Assert.SkipWhen(origin is null, "DAO is not registered in this bitness.");
        Assert.All(RunThroughAce(origin, [$"CREATE TABLE A (Id LONG, {Wide})", $"CREATE TABLE B (Id LONG, {Wide})",
            .. Enumerable.Range(0, pairs).SelectMany(i => new[] { $"INSERT INTO A VALUES ({i}, {Values})", $"INSERT INTO B VALUES ({i}, {Values})" })]),
            Assert.Null);
        Assert.All(RunThroughAce(origin, ["DROP TABLE B"]), Assert.Null);
        AssertSameFile(origin, [.. Enumerable.Range(100, rows).Select(i => $"INSERT INTO A VALUES ({i}, {Values})")]);
    }

    /// <summary>Pages released low (a small table dropped) and in the middle of a larger file (a range of one-row pages
    /// deleted) in one session: the close lengthens the released-pages map over the pages released, not to the end of
    /// the file (measured: 89 bytes in a 739-page file, the released pages reaching the 600s).</summary>
    [Theory]
    [InlineData(Jet4, 600)]
    [InlineData(Ace12, 600)]
    [InlineData(Jet4, 0)]
    public void The_released_map_reaches_the_released_pages_not_the_end_of_the_file_as_ace_does(int version, int deleteFrom)
    {
        const string Wide = "W1 TEXT(255), W2 TEXT(255), W3 TEXT(255), W4 TEXT(255), W5 TEXT(255), W6 TEXT(255), W7 TEXT(255)";
        string? origin = CreateThroughDao(version);
        Assert.SkipWhen(origin is null, "DAO is not registered in this bitness.");
        Assert.All(RunThroughAce(origin, ["CREATE TABLE S (Id LONG, B MEMO)", .. Enumerable.Range(0, 6).Select(i => $"INSERT INTO S VALUES ({i}, String(3000, 's'))"),
            $"CREATE TABLE A (Id LONG, {Wide})", .. LargeFileStatements()[..11]]), Assert.Null);
        Assert.All(RunThroughAce(origin, ["INSERT INTO A (Id, W1, W2, W3, W4, W5, W6, W7) SELECT a.D * 100 + b.D * 10 + c.D, " +
            string.Join(", ", Enumerable.Repeat("String(255, 'w')", 7)) + " FROM Digit a, Digit b, Digit c WHERE a.D * 100 + b.D * 10 + c.D < 700 ORDER BY 1"]),
            Assert.Null);
        AssertSameFile(origin, ["DROP TABLE S", .. deleteFrom > 0 ? [$"DELETE FROM A WHERE Id >= {deleteFrom} AND Id < {deleteFrom + 6}"] : Array.Empty<string>()]);
    }

    /// <summary>How the close sizes the released-pages map: the record keeps its length and takes the released pages from
    /// its window's start up, each one past what it covers taking it to seven pages past that page. <paramref name="kind"/>
    /// "run" frees a row-by-row run of <paramref name="width"/> one-page rows, "two" two runs 40 rows apart, both beside a
    /// low table dropped so the window stays at page 0; "onego" empties a new table with no WHERE beside the low table;
    /// "move" drops a 602-page table past page 512 alone, so the window moves to it. <paramref name="shift"/> places the
    /// pages either side of a word: a single page at 664 and 665, a run from 664 and from 665, a page at 663 and at 690
    /// with a second run past it, the one-go data page at 607 and 608, the moved window from 590 and from 591.</summary>
    [Theory]
    [InlineData("run", 2, 5)]
    [InlineData("run", 2, 6)]
    [InlineData("run", 8, 5)]
    [InlineData("run", 8, 6)]
    [InlineData("two", 2, 4)]
    [InlineData("two", 2, 31)]
    [InlineData("onego", 0, 6)]
    [InlineData("onego", 0, 7)]
    [InlineData("move", 0, 3)]
    [InlineData("move", 0, 4)]
    public void The_released_map_takes_the_released_pages_as_ace_does(string kind, int width, int shift)
    {
        const string Wide = "W1 TEXT(255), W2 TEXT(255), W3 TEXT(255), W4 TEXT(255), W5 TEXT(255), W6 TEXT(255), W7 TEXT(255)";
        string Rows(string table, int count) => $"INSERT INTO {table} (Id, W1, W2, W3, W4, W5, W6, W7) SELECT a.D * 1000 + b.D * 100 + c.D * 10 + d.D, "
            + string.Join(", ", Enumerable.Repeat("String(255, 'w')", 7))
            + $" FROM Digit a, Digit b, Digit c, Digit d WHERE a.D * 1000 + b.D * 100 + c.D * 10 + d.D < {count} ORDER BY 1";
        string[] low = ["CREATE TABLE Low (Id LONG, M MEMO)", .. Enumerable.Range(0, 4).Select(i => $"INSERT INTO Low VALUES ({i}, String(3000, 'l'))")];
        string? origin = CreateThroughDao(Ace12);
        Assert.SkipWhen(origin is null, "DAO is not registered in this bitness.");
        string[] session;
        if (kind == "move")
        {
            Assert.All(RunThroughAce(origin, [.. LargeFileStatements()[..11], $"CREATE TABLE F (Id LONG, {Wide})", Rows("F", 540 + shift),
                $"CREATE TABLE M (Id LONG, {Wide})", Rows("M", 600)]), Assert.Null);
            session = ["DROP TABLE M"];
        }
        else if (kind == "onego")
        {
            Assert.All(RunThroughAce(origin, [.. low, .. LargeFileStatements()[..11], $"CREATE TABLE F (Id LONG, {Wide})", Rows("F", 540 + shift)]),
                Assert.Null);
            session = ["DROP TABLE Low", "CREATE TABLE S (Id LONG CONSTRAINT pkS PRIMARY KEY, Body TEXT(200))",
                .. Enumerable.Range(1, 3).Select(i => $"INSERT INTO S VALUES ({i}, String(200, 'a'))"), "DELETE FROM S"];
        }
        else
        {
            Assert.All(RunThroughAce(origin, [.. low, .. LargeFileStatements()[..11], $"CREATE TABLE A (Id LONG, {Wide})", Rows("A", 800)]), Assert.Null);
            int from = 600 + shift;
            session = ["DROP TABLE Low", $"DELETE FROM A WHERE Id >= {from} AND Id < {from + width}",
                .. kind == "two" ? [$"DELETE FROM A WHERE Id >= {from + 40} AND Id < {from + 40 + width}"] : Array.Empty<string>()];
        }
        AssertSameFile(origin, session);
    }


    /// <summary>A row moved off a full page by growing, then rewritten: back on its own page when it fits there again —
    /// the page it moved to released if that empties it, or rewritten without the row if other rows share it — and
    /// rewritten where it moved to when it does not fit: shrunk too little, its own page filled meanwhile by another
    /// row growing there, or grown again.</summary>
    [Theory]
    [InlineData("fits")]
    [InlineData("target-has-rows")]
    [InlineData("still-too-big")]
    [InlineData("home-filled")]
    [InlineData("grows-again")]
    public void A_moved_row_rewritten_goes_home_when_it_fits_as_ace_does(string kind) =>
        AssertSameFile(CreateThroughDao(Ace12),
        [
            "CREATE TABLE T (Id LONG, V TEXT(255), W TEXT(255), X TEXT(255))",
            .. Enumerable.Range(1, kind == "target-has-rows" ? 10 : 14).Select(i => $"INSERT INTO T (Id, V) VALUES ({i}, String(255, 'a'))"),
            "UPDATE T SET W = String(255, 'b') WHERE Id = 3",
            .. kind == "home-filled" ? ["UPDATE T SET W = String(255, 'd') WHERE Id = 4"] : Array.Empty<string>(),
            kind switch
            {
                "still-too-big" => "UPDATE T SET W = String(200, 'c') WHERE Id = 3",
                "grows-again" => "UPDATE T SET X = String(255, 'e') WHERE Id = 3",
                _ => "UPDATE T SET W = NULL WHERE Id = 3",
            },
        ]);

    /// <summary>A statement whose MSysObjects row is the one that does not fit, so the catalog takes a new page during it
    /// and that page's place among what the statement allocates alongside it — index roots, definition continuations,
    /// long-value maps, the parent's side of a relationship — is compared. Filler tables go in through ACE until the
    /// statement, tried on a copy, takes the catalog a new page; the corpus runs reach that state only by chance.</summary>
    [Theory]
    [InlineData(Ace12, "CREATE TABLE Probe (Id LONG CONSTRAINT pkProbe PRIMARY KEY, Name TEXT(20))")]
    [InlineData(Jet4, "CREATE TABLE Probe (Id LONG CONSTRAINT pkProbe PRIMARY KEY, Name TEXT(20))")]
    [InlineData(Ace12, "CREATE TABLE Probe (Id LONG CONSTRAINT pkProbe PRIMARY KEY, Code TEXT(10) CONSTRAINT uqProbe UNIQUE, ParentId LONG CONSTRAINT fkProbe REFERENCES Parent (Id))")]
    [InlineData(Jet4, "CREATE TABLE Probe (Id LONG CONSTRAINT pkProbe PRIMARY KEY, Code TEXT(10) CONSTRAINT uqProbe UNIQUE, ParentId LONG CONSTRAINT fkProbe REFERENCES Parent (Id))")]
    [InlineData(Ace12, "CREATE TABLE Probe (A TEXT(10) DEFAULT 'x', Id LONG CONSTRAINT pkProbe PRIMARY KEY)")]
    [InlineData(Jet4, "CREATE TABLE Probe (A TEXT(10) DEFAULT 'x', Id LONG CONSTRAINT pkProbe PRIMARY KEY)")]
    [InlineData(Ace12, "CREATE TABLE Probe (Id LONG CONSTRAINT pkProbe PRIMARY KEY, M1 MEMO, M2 MEMO)")]
    [InlineData(Jet4, "CREATE TABLE Probe (Id LONG CONSTRAINT pkProbe PRIMARY KEY, M1 MEMO, M2 MEMO)")]
    [InlineData(Ace12, "wide")]
    [InlineData(Jet4, "wide")]
    public void A_statement_that_fills_the_catalog_page_leaves_libred_and_ace_with_the_same_file(int version, string statement)
    {
        if (statement == "wide")
            statement = "CREATE TABLE Probe (Id LONG CONSTRAINT pkProbe PRIMARY KEY, "
                + string.Join(", ", Enumerable.Range(1, 120).Select(i => $"C{i:D3} TEXT(10)")) + ")";
        string? origin = CreateThroughDao(version);
        Assert.SkipWhen(origin is null, "DAO is not registered in this bitness.");
        Assert.All(RunThroughAce(origin, ["CREATE TABLE Parent (Id LONG CONSTRAINT pkParent PRIMARY KEY)"]), Assert.Null);

        static int CatalogPages(string path)
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Read);
            return new UsageMap(db.Channel, db.Catalog.FindTable("MSysObjects")!).DataPages().Count();
        }
        int fillers = 0;
        while (true)
        {
            string trial = TemporaryDatabase.CopyPath(origin, "catalogfill-trial-");
            try
            {
                int before = CatalogPages(trial);
                Assert.Null(RunThroughAce(trial, [statement])[0]);
                if (CatalogPages(trial) > before) break;
            }
            finally { TemporaryDatabase.Delete(trial); }
            Assert.True(fillers < 400, "The catalog never took a new page.");
            Assert.Null(RunThroughAce(origin, [$"CREATE TABLE Fill{fillers++} (Id LONG)"])[0]);
        }
        output.WriteLine($"{fillers} filler table(s) before the statement fills the catalog page.");
        AssertSameFile(origin, [statement]);
    }

    /// <summary>One statement run through ACE three times from the same file: every byte where ACE does not agree
    /// with itself, which no engine could be expected to reproduce.</summary>
    [Theory(Explicit = true)]
    [InlineData(162, 234)]
    [InlineData(247, 69)]
    [InlineData(253, 0)]
    public void Ace_against_itself(int statement, int page)
    {
        string[] statements = Statements();
        string? origin = CreateThroughDao();
        Assert.SkipWhen(origin is null, "DAO is not registered in this bitness.");
        string current = origin;
        var runs = new List<string>();
        try
        {
            for (int i = 0; i < statement - 1; i++)
            {
                string next = TemporaryDatabase.CopyPath(current, $"selfcheck{i}-");
                Assert.Null(RunThroughAce(next, [statements[i]])[0]);
                if (current != origin) TemporaryDatabase.Delete(current);
                current = next;
            }
            for (int run = 0; run < 3; run++)
            {
                runs.Add(TemporaryDatabase.CopyPath(current, $"selfcheck-run{run}-"));
                Assert.Null(RunThroughAce(runs[run], [statements[statement - 1]])[0]);
            }
            byte[][] files = [.. runs.Select(File.ReadAllBytes)];
            output.WriteLine($"#{statement} {statements[statement - 1]}; lengths {string.Join(", ", files.Select(f => f.Length))}");
            for (int at = 0; at < files.Min(f => f.Length); at++)
                if (files[1][at] != files[0][at] || files[2][at] != files[0][at])
                    output.WriteLine($"  page {at / 4096} +0x{at % 4096:X3}: {string.Join(" ", files.Select(f => f[at].ToString("X2", CultureInfo.InvariantCulture)))}");
            if (page > 0)
            {
                byte[] before = File.ReadAllBytes(current);
                for (int line = 0; line < 4096; line += 32)
                {
                    string was = Convert.ToHexString(before, page * 4096 + line, 32), now = Convert.ToHexString(files[0], page * 4096 + line, 32);
                    if (was != now || was.Trim('0').Length > 0)
                        output.WriteLine($"  +0x{line:X3} WAS {was}\n         NOW {now}");
                }
            }
        }
        finally
        {
            foreach (string run in runs) TemporaryDatabase.Delete(run);
            if (current != origin) TemporaryDatabase.Delete(current);
            TemporaryDatabase.Delete(origin);
        }
    }

    /// <summary>Statements over ordinary column types and each kind of
    /// constraint, inserts, updates and deletes, more inserts into the space the deletes freed, a column added,
    /// retyped and dropped, indexes made and dropped, and a table dropped and another made after it. Then what
    /// spans pages: a thousand rows from one <c>INSERT … SELECT</c> over many data pages with a text index grown
    /// past one leaf, a 253-column table whose definition runs onto continuation pages, and long values chained
    /// across pages, grown, shrunk and deleted.</summary>
    private static string[] Statements()
    {
        var s = new List<string>
        {
            "CREATE TABLE Customer (Id COUNTER CONSTRAINT pkCustomer PRIMARY KEY, Name TEXT(50) NOT NULL, City TEXT(30), " +
                "Joined DATETIME, Credit CURRENCY, Active BIT)",
            "CREATE TABLE Product (Code TEXT(10) CONSTRAINT pkProduct PRIMARY KEY, Title TEXT(100), Price DOUBLE, " +
                "Weight REAL, Stock SHORT, Rating BYTE, Notes MEMO)",
            "CREATE TABLE Orders (OrderId LONG CONSTRAINT pkOrders PRIMARY KEY, CustomerId LONG, Placed DATETIME, " +
                "Total DECIMAL(18,4), Ref GUID, CONSTRAINT fkOrderCustomer FOREIGN KEY (CustomerId) REFERENCES Customer (Id))",
            "CREATE TABLE OrderLine (OrderId LONG, LineNo SHORT, ProductCode TEXT(10), Qty LONG, " +
                "CONSTRAINT pkOrderLine PRIMARY KEY (OrderId, LineNo))",
            "CREATE TABLE Scratch (Id LONG, Data VARBINARY(100), Flag BIT, Label TEXT(20))",
            "CREATE INDEX ixCustomerCity ON Customer (City)",
            "CREATE UNIQUE INDEX ixProductTitle ON Product (Title)",
            "CREATE INDEX ixOrderPlaced ON Orders (Placed DESC)",
        };

        string[] cities = ["London", "Paris", "Berlin", "Madrid", "Rome", "Oslo", "Vienna", "Prague", "Lisbon", "Dublin"];
        for (int i = 1; i <= 12; i++)
            s.Add($"INSERT INTO Customer (Name, City, Joined, Credit, Active) VALUES ('Customer {i:D2}', " +
                  $"'{cities[i % cities.Length]}', #2020-{(i % 12) + 1:D2}-{(i % 27) + 1:D2} {i % 24:D2}:15:00#, {i * 125.5m}, {(i % 3 == 0 ? "FALSE" : "TRUE")})");

        for (int i = 1; i <= 10; i++)
            s.Add($"INSERT INTO Product (Code, Title, Price, Weight, Stock, Rating, Notes) VALUES ('P{i:D3}', 'Product number {i}', " +
                  $"{i * 9.99}, {i * 0.25}, {i * 7}, {i * 20 % 256}, '{Notes(i)}')");

        for (int i = 1; i <= 12; i++)
            s.Add($"INSERT INTO Orders (OrderId, CustomerId, Placed, Total, Ref) VALUES ({1000 + i}, {(i % 9) + 1}, " +
                  $"#2021-{(i % 12) + 1:D2}-15#, {i * 101.1234m}, {{guid {{{new Guid(i, 0, 0, [1, 2, 3, 4, 5, 6, 7, (byte)i])}}}}})");

        for (int i = 1; i <= 16; i++)
            s.Add($"INSERT INTO OrderLine (OrderId, LineNo, ProductCode, Qty) VALUES ({1000 + (i % 8) + 1}, {i}, 'P{(i % 10) + 1:D3}', {i % 6})");

        for (int i = 1; i <= 6; i++)
            s.Add($"INSERT INTO Scratch (Id, Data, Flag, Label) VALUES ({i}, 0x{Convert.ToHexString([.. Enumerable.Range(i, 20).Select(b => (byte)b)])}, " +
                  $"{(i % 2 == 0 ? "TRUE" : "FALSE")}, 'scratch {i}')");

        s.AddRange(
        [
            "UPDATE Customer SET City = 'Paris' WHERE Id = 3",
            "UPDATE Customer SET Credit = Credit * 2 WHERE Active = TRUE",
            "UPDATE Product SET Price = Price + 1, Stock = Stock - 1",
            "UPDATE Product SET Notes = 'short note' WHERE Code = 'P002'",
            "UPDATE Orders SET Total = Total + 0.5 WHERE CustomerId = 2",
            "DELETE FROM OrderLine WHERE Qty < 2",
            "DELETE FROM Scratch WHERE Id > 4",
            "DELETE FROM Customer WHERE Id = 12",
            "DELETE FROM Product WHERE Code = 'P010'",
        ]);

        for (int i = 17; i <= 22; i++)
            s.Add($"INSERT INTO OrderLine (OrderId, LineNo, ProductCode, Qty) VALUES ({1000 + (i % 8) + 1}, {i}, 'P{(i % 9) + 1:D3}', {i})");

        s.AddRange(
        [
            "ALTER TABLE Customer ADD COLUMN Email TEXT(80)",
            "UPDATE Customer SET Email = 'c' & Id & '@example.com' WHERE Id < 6",
            "ALTER TABLE Product ALTER COLUMN Stock LONG",
            "ALTER TABLE Scratch DROP COLUMN Flag",
            "INSERT INTO Scratch (Id, Data, Label) VALUES (7, 0x0A0B0C, 'after drop')",
            "DROP INDEX ixCustomerCity ON Customer",
            "CREATE INDEX ixCustomerName ON Customer (Name)",
            "DROP TABLE Scratch",
            "CREATE TABLE Audit (Id COUNTER CONSTRAINT pkAudit PRIMARY KEY, Detail TEXT(255), LoggedOn DATETIME, Charge CURRENCY)",
        ]);

        for (int i = 1; i <= 8; i++)
            s.Add($"INSERT INTO Audit (Detail, LoggedOn, Charge) VALUES ('Audit entry {i} {new string('x', i * 20)}', #2022-03-{i:D2} 08:00:00#, {i * 3.25m})");

        s.AddRange(
        [
            "DELETE FROM Audit WHERE Id IN (2, 4, 6)",
            "INSERT INTO Audit (Detail, LoggedOn, Charge) VALUES ('refill one', #2022-04-01#, 1)",
            "INSERT INTO Audit (Detail, LoggedOn, Charge) VALUES ('refill two', #2022-04-02#, 2)",
            "ALTER TABLE Audit ADD COLUMN Severity BYTE",
            "UPDATE Audit SET Severity = Id MOD 4",
            "UPDATE Customer SET Name = 'Renamed ' & Name WHERE Id MOD 2 = 0",
            "DELETE FROM Orders WHERE OrderId = 1012",
            "INSERT INTO Customer (Name, City, Joined, Credit, Active, Email) VALUES ('Late comer', 'Oslo', #2023-01-01#, 10, TRUE, 'late@example.com')",
        ]);

        // A table over many data pages, filled by one INSERT … SELECT over a cross join, with an index that grows
        // past one leaf; deletes across its pages; and updates that grow rows until they have to move.
        s.Add("CREATE TABLE Digits (D BYTE)");
        for (int d = 0; d <= 9; d++) s.Add($"INSERT INTO Digits (D) VALUES ({d})");
        s.AddRange(
        [
            "CREATE TABLE Bulk (Id LONG CONSTRAINT pkBulk PRIMARY KEY, Grp LONG, Label TEXT(60), Payload TEXT(255), " +
                "Code BINARY(8), Amount DECIMAL(10,2))",
            "CREATE INDEX ixBulkLabel ON Bulk (Label)",
            "INSERT INTO Bulk (Id, Grp, Label, Payload, Amount) SELECT a.D * 100 + b.D * 10 + c.D, a.D, " +
                "'Bulk label number ' & (a.D * 100 + b.D * 10 + c.D) & ' ' & String(30, 'L'), String(150, 'p'), " +
                "a.D + b.D * 0.5 FROM Digits AS a, Digits AS b, Digits AS c ORDER BY 1",
            "DELETE FROM Bulk WHERE Id MOD 7 = 0",
            "UPDATE Bulk SET Payload = Payload & String(100, 'g') WHERE Id MOD 10 = 1",
            "UPDATE Bulk SET Label = 'R ' & Label WHERE Id < 50",
            "UPDATE Bulk SET Code = 0x0102030405060708 WHERE Id < 5",
            "INSERT INTO Bulk (Id, Grp, Label, Payload) VALUES (5000, 1, 'Late bulk', 'late')",
        ]);

        // A 253-column table, whose definition runs onto continuation pages, leaving room for one more column id
        // after a drop — ids are never reused before a compact, and 255 is the lifetime limit.
        string[] wideTypes = ["LONG", "TEXT(20)", "DOUBLE", "DATETIME", "CURRENCY", "BIT"];
        s.Add("CREATE TABLE Wide (Id LONG CONSTRAINT pkWide PRIMARY KEY, " +
              string.Join(", ", Enumerable.Range(1, 252).Select(i => $"Column{i:D3} {wideTypes[i % wideTypes.Length]}")) + ")");
        for (int i = 1; i <= 3; i++)
            s.Add($"INSERT INTO Wide (Id, Column001, Column002, Column252) VALUES ({i}, 'wide {i}', {i * 1.5}, {i})");
        s.AddRange(
        [
            "ALTER TABLE Wide DROP COLUMN Column005",
            "ALTER TABLE Wide ADD COLUMN Extra TEXT(10)",
            "UPDATE Wide SET Extra = 'extra' WHERE Id = 2",
        ]);

        // Long values across pages, the other binary types, and compressed text.
        s.AddRange(
        [
            "CREATE TABLE Doc (Id LONG CONSTRAINT pkDoc PRIMARY KEY, Body MEMO, Packed MEMO WITH COMPRESSION, " +
                "Brief TEXT(100) WITH COMPRESSION, Blob LONGBINARY, Big BIGBINARY(500))",
            $"INSERT INTO Doc VALUES (1, String(5000, 'b'), String(300, 'c'), 'short and compressed', 0x{Hex(6000, 1)}, 0x{Hex(400, 2)})",
            $"INSERT INTO Doc VALUES (2, String(2500, 'd'), 'packed two', 'two', 0x{Hex(100, 3)}, 0x{Hex(50, 4)})",
            "INSERT INTO Doc (Id, Body, Brief) VALUES (3, 'small', 'three')",
            "UPDATE Doc SET Body = String(8000, 'e') WHERE Id = 2",
            "UPDATE Doc SET Body = 'now small' WHERE Id = 1",
            $"UPDATE Doc SET Blob = 0x{Hex(9000, 5)} WHERE Id = 3",
            "DELETE FROM Doc WHERE Id = 2",
            "INSERT INTO Doc (Id, Body) VALUES (4, String(4000, 'f'))",
        ]);

        // Stored queries: views and procedures of each shape, run and dropped.
        s.AddRange(
        [
            "CREATE VIEW vActiveCustomer AS SELECT Name, City FROM Customer WHERE Active = TRUE",
            "CREATE VIEW vOrderTotal AS SELECT c.Name, o.Total FROM Customer AS c INNER JOIN Orders AS o ON c.Id = o.CustomerId",
            "CREATE VIEW vProductLine AS SELECT p.Code, l.Qty FROM Product AS p LEFT JOIN OrderLine AS l ON p.Code = l.ProductCode",
            "CREATE VIEW vCityCount AS SELECT City, COUNT(*) AS Customers FROM Customer GROUP BY City HAVING COUNT(*) > 0",
            "CREATE VIEW vCity AS SELECT DISTINCT City FROM Customer",
            "CREATE VIEW vCheapest AS SELECT TOP 3 Code, Price FROM Product",
            "CREATE VIEW vPriced AS SELECT Code, Price * 2 AS Doubled, Title & '!' AS Shout FROM Product WHERE Price BETWEEN 10 AND 90",
            "CREATE PROCEDURE pByCity (cityName TEXT(30)) AS SELECT Id, Name FROM Customer WHERE City = cityName",
            "CREATE PROCEDURE pSorted AS SELECT Name FROM Customer ORDER BY Name DESC",
            "CREATE PROCEDURE pBump (amount CURRENCY) AS UPDATE Customer SET Credit = Credit + amount WHERE Active = TRUE",
            "CREATE PROCEDURE pPurge AS DELETE FROM Audit WHERE Severity = 0",
            "CREATE PROCEDURE pLog AS INSERT INTO Audit (Detail, LoggedOn, Charge) VALUES ('from a procedure', #2022-05-01#, 1)",
            "CREATE PROCEDURE pCopy AS INSERT INTO Audit (Detail, LoggedOn, Charge) SELECT Name, Joined, Credit FROM Customer WHERE Id < 3",
            "EXECUTE pLog",
            "EXECUTE pPurge",
            "EXECUTE pCopy",
            "DROP VIEW vCheapest",
            "DROP PROCEDURE pPurge",
            "CREATE VIEW vDerived AS SELECT d.City, d.N FROM (SELECT City, COUNT(*) AS N FROM Customer GROUP BY City) AS d WHERE d.N > 0",
            "CREATE PROCEDURE pTyped (since DATETIME, lim LONG) AS SELECT Id FROM Customer WHERE Joined > since AND Id < lim",
            "CREATE PROCEDURE pSized (lim LONG, who TEXT(20)) AS SELECT Id FROM Customer WHERE Id < lim AND Name <> who ORDER BY Id",
            "CREATE PROCEDURE pSizedFirst (who TEXT(20), lim LONG) AS SELECT Id FROM Customer WHERE Id < lim AND Name <> who",
            "CREATE PROCEDURE pRename (who TEXT(20)) AS UPDATE Customer SET Name = who WHERE Id = 999",
            "CREATE PROCEDURE pCopyJoin AS INSERT INTO Audit (Detail, Charge) SELECT c.Name, o.Total FROM Customer AS c " +
                "INNER JOIN Orders AS o ON c.Id = o.CustomerId WHERE o.Total > 0",
            "CREATE PROCEDURE pMake AS SELECT Name, City INTO CustomerNames FROM Customer WHERE Id < 5",
            "CREATE VIEW vDistinctWhere AS SELECT DISTINCT City FROM Customer WHERE Id > 0",
            "CREATE PROCEDURE pMixed AS SELECT DISTINCT TOP 2 c.City FROM Customer AS c INNER JOIN Orders AS o ON c.Id = o.CustomerId " +
                "WHERE o.Total > 0 GROUP BY c.City HAVING COUNT(*) > 0 ORDER BY c.City",
        ]);

        // Reserved words as names, bracketed; defaults; CHECK constraints; a column-level REFERENCES dropped for a
        // cascading one, and the cascades it then makes.
        s.AddRange(
        [
            "CREATE TABLE Setting (Id LONG CONSTRAINT pkSetting PRIMARY KEY, Name TEXT(40) DEFAULT 'unnamed', " +
                "Enabled BIT DEFAULT TRUE, [Level] LONG DEFAULT 3, Created DATETIME DEFAULT Now(), [Note] TEXT(20), " +
                "CONSTRAINT uqSettingName UNIQUE (Name))",
            "INSERT INTO Setting (Id, Created) VALUES (1, #2024-01-01#)",
            "INSERT INTO Setting (Id, Name, Created) VALUES (2, 'second', #2024-01-02#)",
            "INSERT INTO Setting (Id, Name, [Level], Created, [Note]) VALUES (3, 'third', 9, #2024-01-03#, 'a note')",
            "INSERT INTO Setting (Id, Name, Enabled, Created) VALUES (4, 'a name longer than the default', FALSE, #2024-01-04#)",
            "ALTER TABLE Setting ADD CONSTRAINT ckSettingLevel CHECK ([Level] BETWEEN 0 AND 10)",
            "UPDATE Setting SET [Level] = 7 WHERE Id = 2",
            "UPDATE Setting SET Name = 'x' WHERE Id = 3",
            "UPDATE Setting SET [Note] = 'a longer note!' WHERE Id = 3",
            "ALTER TABLE Setting DROP CONSTRAINT ckSettingLevel",
            "ALTER TABLE Setting ADD CONSTRAINT ckSettingPair CHECK ([Level] < Len([Note]) + 20)",
            "ALTER TABLE Setting ADD CONSTRAINT ckSettingOther CHECK ([Level] <= (SELECT COUNT(*) FROM Customer) + 10)",
            "ALTER TABLE Setting ADD CONSTRAINT ckSettingNone CHECK (1 = 1)",
            "ALTER TABLE Setting DROP CONSTRAINT ckSettingPair",
            "ALTER TABLE Setting DROP CONSTRAINT ckSettingNone",
            "ALTER TABLE Setting DROP CONSTRAINT ckSettingOther",
            "ALTER TABLE Setting ADD CONSTRAINT ckSettingOrder CHECK (Len([Note]) < [Level] + 20 OR [Level] > 0)",
            "ALTER TABLE Setting ADD CONSTRAINT ckSettingCredit CHECK ([Level] < (SELECT MAX(Credit) FROM Customer WHERE City = 'Rome') + 10)",
            "ALTER TABLE Setting DROP CONSTRAINT ckSettingOrder",
            "ALTER TABLE Setting DROP CONSTRAINT ckSettingCredit",
            "ALTER TABLE Setting ADD CONSTRAINT ckSettingFirst CHECK ((SELECT COUNT(*) FROM Audit) >= [Level] - 100)",
            "ALTER TABLE Setting DROP CONSTRAINT ckSettingFirst",
            "ALTER TABLE Setting ADD CONSTRAINT ckShared CHECK ([Level] >= 0)",
            "ALTER TABLE Setting DROP CONSTRAINT ckShared",
            "ALTER TABLE Setting ADD CONSTRAINT Customer CHECK ([Level] >= 0)",
            "ALTER TABLE Setting DROP CONSTRAINT Customer",
            "ALTER TABLE Setting ADD CONSTRAINT ckSettingOwn CHECK (Setting.[Level] >= 0 and Setting.[Level]  <  100)",
            "ALTER TABLE Setting ADD CONSTRAINT ckSettingRow CHECK ((SELECT COUNT(*) FROM Customer WHERE Customer.Name = Setting.Name) >= 0)",
            "ALTER TABLE Setting DROP CONSTRAINT ckSettingOwn",
            "ALTER TABLE Setting DROP CONSTRAINT ckSettingRow",
            "CREATE TABLE Ranged (Id LONG, Lo LONG, Hi LONG, CONSTRAINT ckRange CHECK (Lo <= Hi))",
            "INSERT INTO Ranged VALUES (1, 2, 3)",
            "DROP TABLE Ranged",
            "CREATE TABLE Child (Id LONG CONSTRAINT pkChild PRIMARY KEY, SettingId LONG CONSTRAINT fkChildSetting REFERENCES Setting (Id), " +
                "Label TEXT(20))",
            "INSERT INTO Child VALUES (1, 1, 'one')",
            "INSERT INTO Child VALUES (2, 2, 'two')",
            "INSERT INTO Child VALUES (3, 3, 'three')",
            "ALTER TABLE Child DROP CONSTRAINT fkChildSetting",
            "ALTER TABLE Child ADD CONSTRAINT fkChildCascade FOREIGN KEY (SettingId) REFERENCES Setting (Id) ON DELETE CASCADE ON UPDATE CASCADE",
            "DELETE FROM Setting WHERE Id = 2",
            "UPDATE Setting SET Id = 10 WHERE Id = 1",
            "ALTER TABLE Child ADD COLUMN Weight DOUBLE",
            "UPDATE Child SET Weight = Id * 1.5",
            "ALTER TABLE Child ALTER COLUMN Label TEXT(50)",
            "ALTER TABLE Child ALTER COLUMN Weight LONG",
            "CREATE INDEX ixChildLabel ON Child (Label) WITH IGNORE NULL",
            "CREATE UNIQUE INDEX ixChildPair ON Child (SettingId, Label) WITH DISALLOW NULL",
            "DROP INDEX ixChildLabel ON Child",
            "CREATE TABLE Slack (K LONG, A TEXT(20) DEFAULT 'aaaa', B TEXT(20) DEFAULT 'bbbbbbbb', C TEXT(20))",
            "INSERT INTO Slack (K, A, B, C) VALUES (1, 'x', 'y', 'z')",
            "INSERT INTO Slack (K, C, B, A) VALUES (2, 'z', 'y', 'x')",
            "INSERT INTO Slack (K, C) VALUES (3, 'zzzzzzzzzzzzzzzz')",
            "INSERT INTO Slack (K, B) VALUES (4, 'z')",
            "INSERT INTO Slack (K, A, B) VALUES (5, NULL, '')",
            "UPDATE Slack SET A = 'xx', C = 'zzzzzz' WHERE K = 1",
            "UPDATE Slack SET C = 'zzzzzz', A = '' WHERE K = 2",
            "UPDATE Slack SET A = 'xxxxxxxxxxxxxxxxxxxx' WHERE K = 4",
            "UPDATE Slack SET K = 50 WHERE K = 5",
            "CREATE TABLE Prop1 (Id LONG, Name TEXT(40) DEFAULT 'unnamed', Enabled BIT DEFAULT TRUE, Tier LONG DEFAULT 3, " +
                "CONSTRAINT uqProp1 UNIQUE (Name))",
            "CREATE TABLE Prop2 (Id LONG, Name TEXT(40) DEFAULT 'unnamed', Enabled BIT DEFAULT TRUE, Tier LONG DEFAULT 3, " +
                "CONSTRAINT pkProp2 PRIMARY KEY (Id))",
            "CREATE TABLE Prop3 (Id LONG, Name TEXT(40) DEFAULT 'unnamed' CONSTRAINT uqProp3 UNIQUE, Enabled BIT DEFAULT TRUE, " +
                "Tier LONG DEFAULT 3)",
            "CREATE TABLE Prop4 (Id LONG, A TEXT(40) DEFAULT 'unnamed' NOT NULL, B LONG DEFAULT 3 NOT NULL, C TEXT(10) NOT NULL, " +
                "D LONG DEFAULT 4)",
            "CREATE TABLE Prop5 (Id LONG NOT NULL, A TEXT(40) NOT NULL, B LONG NOT NULL, C TEXT(10) NOT NULL, D LONG NOT NULL, " +
                "E LONG NOT NULL)",
            "CREATE TABLE Prop6 (Id LONG CONSTRAINT pkProp6 PRIMARY KEY, A TEXT(10) NOT NULL CONSTRAINT uqProp6 UNIQUE, " +
                "B LONG DEFAULT 1, C TEXT(20) DEFAULT 'a longer default value')",
            "CREATE TABLE [Order] ([Select] LONG CONSTRAINT pkOrder PRIMARY KEY, [From] TEXT(10), [Where] DATETIME, [Money] CURRENCY)",
            "INSERT INTO [Order] VALUES (1, 'here', #2025-02-03#, 12.5)",
            "UPDATE [Order] SET [From] = 'there', [Money] = [Money] * 3 WHERE [Select] = 1",
        ]);

        // Make-table queries, a table emptied and refilled, a primary key replaced, and more retypes.
        s.AddRange(
        [
            "SELECT * INTO CustomerCopy FROM Customer",
            "SELECT Code, Price INTO Cheap FROM Product WHERE Price < 50",
            "SELECT City, COUNT(*) AS N, SUM(Credit) AS Total INTO CityTotals FROM Customer GROUP BY City",
            "DROP TABLE Cheap",
            "DELETE FROM CustomerCopy WHERE Id > 0",
            "INSERT INTO CustomerCopy (Name, City, Joined, Credit, Active) SELECT Name, City, Joined, Credit, Active FROM Customer WHERE Id < 4",
            "ALTER TABLE OrderLine DROP CONSTRAINT pkOrderLine",
            "ALTER TABLE OrderLine ADD CONSTRAINT pkOrderLineAgain PRIMARY KEY (OrderId, LineNo)",
            "CREATE INDEX ixAuditSeverity ON Audit (Severity, LoggedOn DESC)",
            "CREATE UNIQUE INDEX ixOrdersRef ON Orders (Ref)",
            "ALTER TABLE Audit ALTER COLUMN Charge DOUBLE",
            "ALTER TABLE Audit ALTER COLUMN Severity TEXT(5)",
            "ALTER TABLE Audit ALTER COLUMN Detail MEMO",
            "ALTER TABLE Audit ALTER COLUMN LoggedOn DOUBLE",
            "UPDATE Customer SET Joined = DateAdd('m', 1, Joined) WHERE Joined IS NOT NULL",
            "UPDATE Product SET Title = Title & ' (' & Code & ')'",
            "UPDATE Customer SET City = UCase(City), Email = NULL WHERE Id IN (SELECT CustomerId FROM Orders WHERE Total > 500)",
            "DELETE FROM OrderLine WHERE ProductCode NOT IN (SELECT Code FROM Product)",
        ]);

        // Every ordinary type in one table, an AutoNumber with its own seed and step, and compressed text.
        s.AddRange(
        [
            "CREATE TABLE Kinds (Id LONG, Small SHORT, Tiny BYTE, Real4 REAL, Cash CURRENCY, [Exact] DECIMAL(28,10), Flag BIT, " +
                "Moment DATETIME, Ident GUID, Raw BINARY(16), Var VARBINARY(50), Fixed CHAR(5), Packed TEXT(40) WITH COMPRESSION)",
            "INSERT INTO Kinds VALUES (1, -32768, 255, 1.5, 123.4567, -123456789.0123456789, TRUE, #1899-12-30#, " +
                "{guid {00000001-0002-0003-0405-060708090A0B}}, 0x00FF00FF00FF00FF00FF00FF00FF00FF, 0x0102, 'ab', 'plain latin text')",
            "INSERT INTO Kinds (Id) VALUES (2)",
            "INSERT INTO Kinds (Id, Small, Real4, Cash, [Exact], Moment, Packed) VALUES (3, 32767, -3.4E38, -0.0001, 0.0000000001, " +
                "#9999-12-31 23:59:59#, 'ünïcödé — not latin')",
            "UPDATE Kinds SET [Exact] = [Exact] * -1, Cash = Cash * 2 WHERE Id <> 1",
            "UPDATE Kinds SET Fixed = 'abcde', Var = 0x0A0B0C0D, Packed = 'now packed' WHERE Id = 2",
            "CREATE TABLE Seq (Id AUTOINCREMENT(10, 5) CONSTRAINT pkSeq PRIMARY KEY, Label TEXT(10))",
            "INSERT INTO Seq (Label) VALUES ('a')",
            "INSERT INTO Seq (Label) VALUES ('b')",
            "INSERT INTO Seq (Label) VALUES ('c')",
            "DELETE FROM Seq WHERE Id = 15",
            "INSERT INTO Seq (Label) VALUES ('d')",
            "SELECT * INTO SeqCopy FROM Seq",
            "SELECT OrderId, CustomerId * 2 AS Doubled, Total * 1.5 AS Scaled, Placed + 1 AS NextDay, Total > 100 AS Big, " +
                "CustomerId & '' AS AsText, Ref AS SameRef INTO OrderCalc FROM Orders",
            "SELECT CByte(Rating) AS B1, CInt(Stock) AS I2, CLng(Stock) AS L4, CSng(Price) AS S4, CDbl(Price) AS D8, " +
                "CCur(Price) AS C8, CDate(Price) AS T8, CBool(Stock) AS Y1, Price > 10 AS Cmp, Price AS Raw, Code & '' AS Txt " +
                "INTO Casts FROM Product",
            "SELECT Total * 2 AS Dec4, Total / 3 AS DecDiv, CCur(Total) * 2 AS Cur2 INTO MoneyCalc FROM Orders",
            "CREATE TABLE Dz (A DECIMAL(10,2), M CURRENCY)",
            "INSERT INTO Dz VALUES (12.34, 5.5)",
            "SELECT A * 2 AS A2, A / 3 AS A3, A * 1.5 AS A4, M * 2 AS M2, SUM(M) AS M3 INTO DzCalc FROM Dz GROUP BY A, M",
        ]);

        // Every row of a table deleted: with no WHERE, through a WHERE that every row meets, over many pages and
        // two indexes, and over a keyed AutoNumber table; then a table dropped that other objects named.
        s.AddRange(
        [
            "DELETE FROM Digits WHERE D >= 0",
            "DELETE FROM Bulk",
            "DELETE FROM Seq",
            "INSERT INTO Seq (Label) VALUES ('after')",
            "DROP TABLE Child",
            "DROP TABLE Setting",
        ]);

        // A whole table deleted with no WHERE, over each shape: long values chained and packed, no index at all,
        // the DELETE * form, a definition on continuation pages, a table already empty, a composite key, the child
        // and then the parent of a relationship, a cascading parent, and a WHERE that is always true.
        s.AddRange(
        [
            "DELETE FROM Doc",
            "INSERT INTO Doc (Id, Body) VALUES (5, String(3000, 'g'))",
            "DELETE FROM Slack",
            "DELETE * FROM Kinds",
            "DELETE FROM Wide",
            "DELETE FROM Digits",
            "DELETE FROM OrderLine",
            "DELETE FROM Orders",
            "DELETE FROM Customer",
            "INSERT INTO Customer (Name, City) VALUES ('Fresh', 'Rome')",
            "CREATE TABLE Parent (Id LONG CONSTRAINT pkParent PRIMARY KEY, Name TEXT(20))",
            "CREATE TABLE Kid (Id LONG CONSTRAINT pkKid PRIMARY KEY, ParentId LONG, " +
                "CONSTRAINT fkKidParent FOREIGN KEY (ParentId) REFERENCES Parent (Id) ON DELETE CASCADE)",
            "INSERT INTO Parent VALUES (1, 'one')",
            "INSERT INTO Parent VALUES (2, 'two')",
            "INSERT INTO Kid VALUES (10, 1)",
            "INSERT INTO Kid VALUES (20, 2)",
            "INSERT INTO Kid VALUES (21, 2)",
            "DELETE FROM Parent",
            "CREATE TABLE Checked (Id LONG CONSTRAINT pkChecked PRIMARY KEY, Amount LONG, Body MEMO, " +
                "CONSTRAINT ckChecked CHECK (Amount >= 0))",
            "INSERT INTO Checked VALUES (1, 10, String(3000, 'a'))",
            "INSERT INTO Checked VALUES (2, 20, 'short')",
            "INSERT INTO Checked VALUES (3, 30, String(200, 'c'))",
            "DELETE FROM Checked",
            "DELETE FROM SeqCopy WHERE 1 = 1",
            "DELETE FROM CityTotals",
            "DELETE FROM Audit",
        ]);

        // Tables refilled through INSERT … SELECT, then multi-table UPDATE and DELETE through joins; constraints and
        // indexes added and dropped over rows; long values grown and nulled; columns retyped, dropped and added
        // with a default; make-tables with DISTINCT and TOP; reserved names; a fresh AutoNumber memo table; two UNION
    // procedures; and indexes sharing one data block with another index or a relationship, then dropped.
        s.AddRange(
        [
            "INSERT INTO Orders (OrderId, CustomerId, Placed, Total) SELECT 2000 + Id, Id, Joined, Credit FROM Customer",
            "INSERT INTO Customer (Name, City, Credit) VALUES ('Second', 'Oslo', 20)",
            "INSERT INTO Orders (OrderId, CustomerId, Total) SELECT 3000 + Id, Id, 5 FROM Customer",
            "INSERT INTO OrderLine (OrderId, LineNo, ProductCode, Qty) SELECT o.OrderId, p.Stock, p.Code, 3 FROM Orders AS o, Product AS p WHERE p.Price < 40",
            "UPDATE Orders AS o INNER JOIN Customer AS c ON o.CustomerId = c.Id SET o.Total = o.Total + 1, c.City = 'Turin'",
            "DELETE o.* FROM OrderLine AS o INNER JOIN Product AS p ON o.ProductCode = p.Code WHERE p.Price < 20",
            "ALTER TABLE Product ADD COLUMN Discontinued BIT",
            "UPDATE Product SET Discontinued = TRUE WHERE Stock < 30",
            "CREATE UNIQUE INDEX ixProductCodeTitle ON Product (Code, Title DESC)",
            "ALTER TABLE Product ADD CONSTRAINT uqProductWeight UNIQUE (Weight)",
            "ALTER TABLE Product DROP CONSTRAINT uqProductWeight",
            "UPDATE Product SET Notes = String(3000, 'n') WHERE Code = 'P003'",
            "UPDATE Product SET Notes = NULL WHERE Code = 'P004'",
            "INSERT INTO Kinds (Id, Packed) VALUES (10, 'ünïcödé — 中文')",
            "UPDATE Kinds SET Packed = Packed & ' more' WHERE Id = 10",
            "ALTER TABLE Kinds ALTER COLUMN Small LONG",
            "ALTER TABLE Kinds DROP COLUMN Raw",
            "CREATE INDEX ixKindsMoment ON Kinds (Moment DESC, Id)",
            "INSERT INTO Kinds (Id, Moment) VALUES (11, #2001-02-03 04:05:06#)",
            "DROP INDEX ixKindsMoment ON Kinds",
            "ALTER TABLE Seq ADD COLUMN Extra LONG DEFAULT 7",
            "INSERT INTO Seq (Label) VALUES ('def')",
            "SELECT DISTINCT City INTO CityList FROM Customer",
            "SELECT TOP 2 * INTO TopProducts FROM Product ORDER BY Price DESC",
            "INSERT INTO [Order] ([Select], [From]) VALUES (2, 'there')",
            "UPDATE [Order] SET [Where] = #2030-01-01# WHERE [Select] = 2",
            "DELETE FROM [Order] WHERE [Select] = 1",
            "DROP TABLE [Order]",
            "CREATE TABLE Notes2 (Id COUNTER CONSTRAINT pkNotes2 PRIMARY KEY, Body LONGTEXT, Tag TEXT(10) DEFAULT 'none' NOT NULL)",
            "INSERT INTO Notes2 (Body) VALUES ('first')",
            "INSERT INTO Notes2 (Body, Tag) VALUES (String(200, 'x'), 'long')",
            "UPDATE Notes2 SET Body = Body & Body WHERE Id = 2",
            "DELETE FROM Notes2 WHERE Id = 1",
            "INSERT INTO Notes2 (Body) SELECT Name FROM Customer",
            "CREATE PROCEDURE pUnion (who TEXT(20)) AS SELECT Name FROM Customer WHERE Name <> who " +
                "UNION SELECT Code FROM Product ORDER BY Name DESC",
            "CREATE PROCEDURE pUnionAll AS TABLE Seq UNION ALL SELECT Id, Label, Extra FROM Seq WITH OWNERACCESS OPTION",
            "CREATE INDEX ixSeqLabelA ON Seq (Label)",
            "CREATE INDEX ixSeqLabelB ON Seq (Label)",
            "DROP INDEX ixSeqLabelA ON Seq",
            "CREATE INDEX ixOrdersCustomer ON Orders (CustomerId)",
            "DROP INDEX ixOrdersCustomer ON Orders",
            "CREATE INDEX ixOrdersCustomer2 ON Orders (CustomerId)",
            "ALTER TABLE Orders DROP CONSTRAINT fkOrderCustomer",
            "CREATE TABLE ShP (Id LONG CONSTRAINT pkShP PRIMARY KEY)",
            "CREATE TABLE ShC (Id LONG, P LONG)",
            "CREATE INDEX ixShCP ON ShC (P)",
            "ALTER TABLE ShC ADD CONSTRAINT fkShC FOREIGN KEY (P) REFERENCES ShP (Id)",
            "DROP TABLE ShC",
            "CREATE TABLE ShU (K LONG, C TEXT(10), CONSTRAINT u1 UNIQUE (C), CONSTRAINT u2 UNIQUE (C))",
            "CREATE TABLE ShU2 (C TEXT(10) CONSTRAINT u3 UNIQUE, M MEMO, CONSTRAINT u4 UNIQUE (C))",
            "CREATE TABLE ShF (K LONG, P LONG, CONSTRAINT r1 FOREIGN KEY (P) REFERENCES ShP (Id), " +
                "CONSTRAINT r2 FOREIGN KEY (P) REFERENCES Seq (Id))",
            "INSERT INTO ShU (K, C) VALUES (1, 'a')",
            "DROP INDEX u1 ON ShU",
        ]);

        // A CHECK's place among the table-level elements written after the columns' properties: before and after a
        // table-level UNIQUE, and ahead of a table-level primary key. Then a definition written onto a page a dropped
        // table released — each step is its own session, so the drop's pages are back in the free map by the create.
        s.AddRange(
        [
            "CREATE TABLE CkBefore (Id LONG, Code TEXT(10) DEFAULT 'x', CONSTRAINT ckBefore CHECK (Id > 0), CONSTRAINT uqBefore UNIQUE (Code))",
            "CREATE TABLE CkAfter (Id LONG, Code TEXT(10) DEFAULT 'x', CONSTRAINT uqAfter UNIQUE (Code), CONSTRAINT ckAfter CHECK (Id > 0))",
            "CREATE TABLE CkKey (Id LONG, Code TEXT(10), CONSTRAINT ckKey CHECK (Id > 0), CONSTRAINT pkCkKey PRIMARY KEY (Id))",
            "CREATE TABLE Reuse1 (" + string.Join(", ", Enumerable.Range(1, 30).Select(i => $"Wide{i:D2} TEXT(50)")) + ")",
            "DROP TABLE Reuse1",
            "CREATE TABLE Reuse2 (Id LONG)",
        ]);

        // A backfill into leaves an ascending load packed: the odd keys go in after the even ones, in a scrambled
        // order (7919 is coprime with 1000, so every n is visited once). Then a no-WHERE DELETE of a table whose
        // one-leaf index root is compressed — 500 equal keys fill it, which is what makes ACE compress it.
        s.Add("CREATE TABLE Tens (D BYTE)");
        for (int d = 0; d <= 9; d++) s.Add($"INSERT INTO Tens (D) VALUES ({d})");
        s.AddRange(
        [
            "CREATE TABLE Backfill (K LONG)",
            "CREATE INDEX ixBackfill ON Backfill (K)",
            "INSERT INTO Backfill (K) SELECT 2 * (a.D * 100 + b.D * 10 + c.D) + 2 FROM Tens AS a, Tens AS b, Tens AS c ORDER BY 1",
            "INSERT INTO Backfill (K) SELECT 2 * (a.D * 100 + b.D * 10 + c.D) + 1 FROM Tens AS a, Tens AS b, Tens AS c " +
                "ORDER BY ((a.D * 100 + b.D * 10 + c.D) * 7919) MOD 1000",
            "CREATE TABLE Prefixed (K TEXT(100))",
            "CREATE INDEX ixPrefixed ON Prefixed (K)",
            // a.D adds nothing to the text; ACE 2016 can crash on a SELECT list that uses no column of its tables.
            "INSERT INTO Prefixed (K) SELECT 'same' & Left(a.D, 0) FROM Tens AS a, Tens AS b, Tens AS c WHERE a.D < 5",
            "DELETE FROM Prefixed",
        ]);

        // A compressed single-page value goes on a page only if its UNCOMPRESSED bytes fit. A second value swept
        // across the boundary beside a first, each pair in a table of its own so every one starts from the same
        // page, settles whether the directory entry counts on top of those bytes.
        // Then the same pairs where the page's room after the second value crosses the free-pages map's 258-byte
        // cut-off when measured by the uncompressed bytes (n = 1009 | 1010), and single values on a fresh page
        // whose uncompressed image leaves more or less than that.
        foreach (int n in Enumerable.Range(1130, 16).Concat(Enumerable.Range(1006, 7)))
        {
            s.Add($"CREATE TABLE Cmp{n} (Id LONG, M MEMO WITH COMPRESSION)");
            s.Add($"INSERT INTO Cmp{n} (Id, M) VALUES (1, String(1800, 'e'))");
            s.Add($"INSERT INTO Cmp{n} (Id, M) VALUES (2, String({n}, 'f'))");
        }
        foreach (int n in new[] { 1900, 1911, 1912, 1950 })
        {
            s.Add($"CREATE TABLE CmpOne{n} (Id LONG, M MEMO WITH COMPRESSION)");
            s.Add($"INSERT INTO CmpOne{n} (Id, M) VALUES (1, String({n}, 'g'))");
        }

        // The page a table keeps through a row-by-row delete of every row, where its first page and its lowest
        // part company: Kept's first page sits above PadA's, PadA is dropped, and Kept grows into the holes below.
        // Then a free-pages map whose window has slid to 1024 with the append tail, asked to record a page below
        // 512 when a row is deleted there.
        s.AddRange(
        [
            "CREATE TABLE PadA (Id LONG, Body TEXT(255))",
            "INSERT INTO PadA (Id, Body) SELECT a.D * 10 + b.D, String(250, 'p') FROM Tens AS a, Tens AS b ORDER BY 1",
            "CREATE TABLE Kept (Id LONG, Body TEXT(255))",
            "INSERT INTO Kept (Id, Body) VALUES (0, String(250, 'k'))",
            "DROP TABLE PadA",
            "INSERT INTO Kept (Id, Body) SELECT 1 + a.D * 10 + b.D, String(250, 'k') FROM Tens AS a, Tens AS b ORDER BY 1",
            "DELETE FROM Kept WHERE Id >= 0",
            "CREATE TABLE WinMap (Id LONG, A TEXT(255), B TEXT(255), C TEXT(255))",
            "INSERT INTO WinMap (Id, A, B, C) SELECT a.D * 100 + b.D * 10 + c.D, String(255, 'a'), String(255, 'b'), " +
                "String(255, 'c') FROM Tens AS a, Tens AS b, Tens AS c ORDER BY 1",
            "INSERT INTO WinMap (Id, A, B, C) SELECT 1000 + a.D * 100 + b.D * 10 + c.D, String(255, 'a'), String(255, 'b'), " +
                "String(255, 'c') FROM Tens AS a, Tens AS b, Tens AS c WHERE a.D < 6 ORDER BY 1",
            "DELETE FROM WinMap WHERE Id = 5",
        ]);

        // A new table whose pages all lie past the first 512 — its data, index and long-value maps each start out
        // empty at page 0 and are re-based on their first page — grown until its free maps move on.
        s.AddRange(
        [
            "CREATE TABLE Late (Id LONG, W1 TEXT(255), W2 TEXT(255), M MEMO)",
            "CREATE INDEX ixLate ON Late (Id)",
            "INSERT INTO Late (Id, W1, W2, M) VALUES (0, String(255, 'a'), String(255, 'b'), String(100, 'm'))",
            "INSERT INTO Late (Id, W1, W2, M) SELECT 1 + a.D * 100 + b.D * 10 + c.D, String(255, 'a'), String(255, 'b'), " +
                "String(100, 'm') FROM Tens AS a, Tens AS b, Tens AS c ORDER BY 1",
            "INSERT INTO Late (Id, W1, W2, M) SELECT 1001 + a.D * 100 + b.D * 10 + c.D, String(255, 'a'), String(255, 'b'), " +
                "String(100, 'm') FROM Tens AS a, Tens AS b, Tens AS c WHERE a.D < 6 ORDER BY 1",
        ]);

        // A fresh data page joins the free map only if its first row leaves room for another as large: rows of about
        // 2,015 and 2,055 bytes, either side of that edge.
        foreach (int chars in new[] { 1000, 1020 })
        {
            s.Add($"CREATE TABLE Half{chars} (W1 TEXT(255), W2 TEXT(255), W3 TEXT(255), W4 TEXT(255))");
            string row = $"INSERT INTO Half{chars} VALUES (String(255, 'a'), String(255, 'b'), String(255, 'c'), String({chars - 765}, 'd'))";
            s.Add(row);
            s.Add(row);
        }

        // A table only its own relationships reference, emptied with no WHERE: row 3 is a cascade child of row 1, so
        // the rows go in the order read only if the relationships are not walked.
        s.AddRange(
        [
            "CREATE TABLE SelfRef (Id LONG CONSTRAINT pkSelfRef PRIMARY KEY, P LONG, Q LONG, Body TEXT(200), "
                + "CONSTRAINT fkSelfP FOREIGN KEY (P) REFERENCES SelfRef (Id), "
                + "CONSTRAINT fkSelfQ FOREIGN KEY (Q) REFERENCES SelfRef (Id) ON DELETE CASCADE)",
            "INSERT INTO SelfRef VALUES (1, NULL, NULL, String(200, 'a'))",
            "INSERT INTO SelfRef VALUES (2, 1, NULL, String(150, 'b'))",
            "INSERT INTO SelfRef VALUES (3, NULL, 1, String(100, 'c'))",
            "INSERT INTO SelfRef VALUES (4, 3, 2, String(50, 'd'))",
            "DELETE FROM SelfRef",
            // The same with a CHECK, which makes ACE delete the rows one by one.
            "CREATE TABLE SelfChecked (Id LONG CONSTRAINT pkSelfChecked PRIMARY KEY, P LONG, Q LONG, Body TEXT(200), "
                + "CONSTRAINT fkSelfCheckedP FOREIGN KEY (P) REFERENCES SelfChecked (Id), "
                + "CONSTRAINT fkSelfCheckedQ FOREIGN KEY (Q) REFERENCES SelfChecked (Id) ON DELETE CASCADE, "
                + "CONSTRAINT ckSelfChecked CHECK (Id > 0))",
            "INSERT INTO SelfChecked VALUES (1, NULL, NULL, String(200, 'a'))",
            "INSERT INTO SelfChecked VALUES (2, 1, NULL, String(150, 'b'))",
            "INSERT INTO SelfChecked VALUES (3, NULL, 1, String(100, 'c'))",
            "INSERT INTO SelfChecked VALUES (4, 3, 2, String(50, 'd'))",
            "DELETE FROM SelfChecked",
            // A CHECK declared before the foreign keys.
            "CREATE TABLE CheckFirst (Id LONG CONSTRAINT pkCheckFirst PRIMARY KEY, P LONG, "
                + "CONSTRAINT ckCheckFirst CHECK (Id > 0), "
                + "CONSTRAINT fkCheckFirstP FOREIGN KEY (P) REFERENCES CheckFirst (Id), "
                + "CONSTRAINT fkCheckFirstO FOREIGN KEY (P) REFERENCES SelfRef (Id))",
        ]);

        return [.. s];
    }

    /// <summary>Writes the corpus, numbered from 1, one statement per line, so a trace's s0001.. markers can be matched to text.</summary>
    [Fact(Explicit = true)]
    public void Print_the_statements()
    {
        string[] statements = Statements();
        for (int i = 0; i < statements.Length; i++)
            output.WriteLine(FormattableString.Invariant($"S{i + 1:D4}\t{statements[i].Replace('\n', ' ').Replace('\r', ' ')}"));
    }

    /// <summary><paramref name="bytes"/> bytes as hex, a repeating pattern seeded by <paramref name="seed"/>.</summary>
    private static string Hex(int bytes, int seed) =>
        Convert.ToHexString([.. Enumerable.Range(0, bytes).Select(i => (byte)((i * 7 + seed) % 251))]);

    private static string Notes(int i) => string.Concat(Enumerable.Repeat($"Note {i}. ", i * 12));

    /// <summary>Statement 118's bulk insert cut to every row count from 1 to 1,000, each on a fresh copy of the corpus
    /// file after statement 117, through ACE and through LibRed: the pages each owner gains from one row count to the
    /// next are that row's allocations, in order, so every placement decision of the statement is logged with the row
    /// that made it.</summary>
    [Theory(Explicit = true)]
    [InlineData(120, -2)]
    [InlineData(150, -2)]
    [InlineData(200, -2)]
    [InlineData(150, -1)]
    [InlineData(150, 2)]
    [InlineData(150, 4)]
    public void Bulk_insert_page_timeline(int payloadLength, int filler)
    {
        string? origin = CreateThroughDao();
        Assert.SkipWhen(origin is null, "DAO is not registered in this bitness.");
        try
        {
            string[] statements = Statements();
            // -2: statements 1–117 in one session; otherwise each in its own, as the step-by-step run applies them, then
            // a filler table of that many one-page rows (none for -1), as Bulk_insert_alignment_map builds its starts.
            if (filler == -2) RunThroughAce(origin, statements[..117]);
            else
            {
                foreach (string statement in statements[..117]) RunThroughAce(origin, [statement]);
                if (filler >= 0)
                    RunThroughAce(origin, ["CREATE TABLE Filler (Id LONG, W1 TEXT(255), W2 TEXT(255), W3 TEXT(255), W4 TEXT(255), W5 TEXT(255), W6 TEXT(255), W7 TEXT(255))",
                        .. Enumerable.Range(0, filler).Select(i => $"INSERT INTO Filler VALUES ({i}, String(255,'a'), String(255,'b'), " +
                            "String(255,'c'), String(255,'d'), String(255,'e'), String(255,'f'), String(255,'g'))")]);
            }
            output.WriteLine($"before statement 118: {PageGroupProbeTest.Runs(origin)}");
            string bulk = statements[117].Replace("String(150, 'p')", $"String({payloadLength}, 'p')", StringComparison.Ordinal);
            var seen = new Dictionary<string, Dictionary<string, HashSet<int>>> { ["ACE"] = [], ["LibRed"] = [] };
            for (int rows = 1; rows <= 1000; rows++)
            {
                string sql = bulk.Replace("ORDER BY 1", $"WHERE a.D * 100 + b.D * 10 + c.D < {rows} ORDER BY 1", StringComparison.Ordinal);
                var events = new List<string>();
                foreach (string engine in new[] { "ACE", "LibRed" })
                {
                    string copy = TemporaryDatabase.CopyPath(origin, "timeline-");
                    try
                    {
                        if (engine == "ACE") Assert.Null(RunThroughAce(copy, [sql])[0]);
                        else Assert.Null(RunThroughLibRed(copy, [sql])[0]);
                        using var database = JetDatabase.Open(copy, JetOpenMode.Read);
                        Table table = database.OpenTable("Bulk");
                        var owners = new List<(string Name, IEnumerable<int> Pages)> { ("data", table.UsageMap.DataPages()) };
                        owners.AddRange(table.Definition.RealIndexes.Select(i =>
                            (i.Name, table.UsageMap.PagesInMap(i.UsageMap.Row, i.UsageMap.Page))));
                        var parts = new List<string>();
                        foreach ((string name, IEnumerable<int> pages) in owners)
                        {
                            HashSet<int> before = seen[engine].TryGetValue(name, out var known) ? known : [];
                            int[] added = [.. pages.Where(p => !before.Contains(p)).Order()];
                            seen[engine][name] = [.. pages];
                            // An index page's siblings name the page it was split from.
                            string Siblings(int page)
                            {
                                if (name == "data") return "";
                                ReadOnlySpan<byte> bytes = database.Channel.ReadPage(page).Span;
                                return $"({(PageHeader.ReadType(bytes) == PageType.LeafIndexPage ? "leaf" : "node")} " +
                                    $"{BinaryPrimitives.ReadInt32LittleEndian(bytes[database.Format.IndexPrevPageOffset..])}<>" +
                                    $"{BinaryPrimitives.ReadInt32LittleEndian(bytes[database.Format.IndexNextPageOffset..])})";
                            }
                            if (added.Length > 0) parts.Add($"{name} +{string.Join(",", added.Select(p => p + Siblings(p)))}");
                        }
                        if (parts.Count > 0) events.Add($"{engine} {string.Join("; ", parts)}");
                    }
                    finally { TemporaryDatabase.Delete(copy); }
                }
                if (events.Count > 0) output.WriteLine($"row {rows}: {string.Join(" | ", events)}");
            }
        }
        finally
        {
            OleDbConnection.ReleaseObjectPool();
            TemporaryDatabase.Delete(origin);
        }
    }

    /// <summary>A controlled bulk insert: on a fresh database, one statement appends rows in ascending key order to
    /// <c>Indexed (K TEXT(200), P TEXT(n))</c> with an index on K — so every index split is at the rightmost leaf and
    /// the index entries are the same whatever <paramref name="padding"/> is. The padding, not indexed, only changes
    /// how often the data needs a page. Each row's allocations through ACE and LibRed, the first disagreement marked.</summary>
    [Theory(Explicit = true)]
    [InlineData(0)]
    [InlineData(50)]
    [InlineData(100)]
    [InlineData(200)]
    public void Indexed_append_timeline(int padding)
    {
        string? origin = CreateThroughDao();
        Assert.SkipWhen(origin is null, "DAO is not registered in this bitness.");
        try
        {
            RunThroughAce(origin, ["CREATE TABLE Digits (D BYTE)", .. Enumerable.Range(0, 10).Select(d => $"INSERT INTO Digits (D) VALUES ({d})"),
                "CREATE TABLE Source (Id LONG CONSTRAINT pkSource PRIMARY KEY)",
                "INSERT INTO Source (Id) SELECT a.D * 100 + b.D * 10 + c.D FROM Digits AS a, Digits AS b, Digits AS c ORDER BY 1",
                $"CREATE TABLE Indexed (K TEXT(200), P TEXT({Math.Max(padding, 1)}))", "CREATE INDEX ixK ON Indexed (K)"]);
            var seen = new Dictionary<string, Dictionary<string, HashSet<int>>> { ["ACE"] = [], ["LibRed"] = [] };
            bool parted = false;
            for (int rows = 1; rows <= 1000; rows++)
            {
                string sql = $"INSERT INTO Indexed (K, P) SELECT Right('0000' & Id, 4) & String(180, 'x'), String({padding}, 'q') " +
                    $"FROM Source WHERE Id < {rows} ORDER BY Id";
                var events = new Dictionary<string, string>();
                foreach (string engine in new[] { "ACE", "LibRed" })
                {
                    string copy = TemporaryDatabase.CopyPath(origin, "append-");
                    try
                    {
                        Assert.Null((engine == "ACE" ? RunThroughAce(copy, [sql]) : RunThroughLibRed(copy, [sql]))[0]);
                        using var database = JetDatabase.Open(copy, JetOpenMode.Read);
                        Table table = database.OpenTable("Indexed");
                        var owners = new List<(string Name, IEnumerable<int> Pages)> { ("data", table.UsageMap.DataPages()) };
                        owners.AddRange(table.Definition.RealIndexes.Select(i => ("ix", table.UsageMap.PagesInMap(i.UsageMap.Row, i.UsageMap.Page))));
                        var parts = new List<string>();
                        foreach ((string name, IEnumerable<int> pages) in owners)
                        {
                            HashSet<int> before = seen[engine].TryGetValue(name, out var known) ? known : [];
                            int[] added = [.. pages.Where(p => !before.Contains(p)).Order()];
                            seen[engine][name] = [.. pages];
                            // An index page's type and siblings: a new leaf's previous sibling is the leaf it split from.
                            string Shape(int page)
                            {
                                if (name == "data") return "";
                                ReadOnlySpan<byte> bytes = database.Channel.ReadPage(page).Span;
                                return $"({(PageHeader.ReadType(bytes) == PageType.LeafIndexPage ? "leaf" : "node")} " +
                                    $"{BinaryPrimitives.ReadInt32LittleEndian(bytes[database.Format.IndexPrevPageOffset..])}<>" +
                                    $"{BinaryPrimitives.ReadInt32LittleEndian(bytes[database.Format.IndexNextPageOffset..])})";
                            }
                            if (added.Length > 0) parts.Add($"{name} +{string.Join(",", added.Select(p => p + Shape(p)))}");
                        }
                        events[engine] = string.Join("; ", parts);
                    }
                    finally { TemporaryDatabase.Delete(copy); }
                }
                bool differ = events["ACE"] != events["LibRed"];
                if (events["ACE"] != "" || events["LibRed"] != "")
                    output.WriteLine($"{(differ && !parted ? "* " : "  ")}row {rows}: ACE {events["ACE"]} | LibRed {events["LibRed"]}");
                parted |= differ;
            }
        }
        finally
        {
            OleDbConnection.ReleaseObjectPool();
            TemporaryDatabase.Delete(origin);
        }
    }

    /// <summary>The scaffolding test's two indexes over one column, created by ACE and by LibRed: each file's
    /// real (data-block) and logical index counts, and the names each engine's TDEF gives them.</summary>
    [Fact(Explicit = true)]
    public void Two_indexes_on_one_column()
    {
        string? origin = CreateThroughDao();
        Assert.SkipWhen(origin is null, "DAO is not registered in this bitness.");
        string[] ddl =
        [
            "CREATE TABLE IndexTable (Id int, IndexProperty int)",
            "CREATE INDEX IX_One on IndexTable ( IndexProperty )",
            "CREATE INDEX IX_Two on IndexTable ( IndexProperty )",
        ];
        string ace = TemporaryDatabase.CopyPath(origin!, "twoix-ace-");
        string libred = TemporaryDatabase.CopyPath(origin!, "twoix-libred-");
        try
        {
            foreach (string sql in ddl) Assert.Null(RunThroughAce(ace, [sql])[0]);
            foreach (string sql in ddl) Assert.Null(RunThroughLibRed(libred, [sql])[0]);
            foreach ((string engine, string path) in new[] { ("ACE", ace), ("LibRed", libred) })
            {
                using var database = JetDatabase.Open(path, JetOpenMode.Read);
                TableDefinition t = database.OpenTable("IndexTable").Definition;
                output.WriteLine($"{engine}: real {t.IndexCount}, logical {t.LogicalIndexCount}; " +
                    $"data blocks [{string.Join("; ", t.Indexes.Select(i => $"#{i.RealIndexOrdinal} {i.Name} root {i.RootPage}"))}]; " +
                    $"logical [{string.Join("; ", t.LogicalIndexes.Select(l => $"{l.Name} -> #{l.RealIndexOrdinal}"))}]");
            }
        }
        finally
        {
            OleDbConnection.ReleaseObjectPool();
            foreach (string path in new[] { origin!, ace, libred }) TemporaryDatabase.Delete(path);
        }
    }

    /// <summary>The indexes ACE lists for Northwind's tables whose named indexes share data blocks.</summary>
    [Theory(Explicit = true)]
    [InlineData("Order Details")]
    [InlineData("Orders")]
    [InlineData("Products")]
    public void Shared_block_indexes_as_ACE_lists_them(string table)
    {
        string path = TemporaryDatabase.CopyPath(Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "od-indexes-");
        try
        {
            using var connection = AceTestDatabase.Open(path);
            System.Data.DataTable indexes = connection.GetOleDbSchemaTable(OleDbSchemaGuid.Indexes, [null, null, null, null, table])!;
            foreach (string name in indexes.Rows.Cast<System.Data.DataRow>().Select(r => $"{r["INDEX_NAME"]} [{r["COLUMN_NAME"]}] pk={r["PRIMARY_KEY"]}").Distinct())
                output.WriteLine(name);
        }
        finally
        {
            OleDbConnection.ReleaseObjectPool();
            TemporaryDatabase.Delete(path);
        }
    }

    /// <summary>A table whose owned map starts above a page ACE then gives it: Filler fills pages past the first 512,
    /// T is created after it (so its owned map is re-based above 512), Filler is dropped, and T's next rows take the
    /// pages it freed. T's owned-map record — type, start, length — and data pages, before and after.</summary>
    [Fact(Explicit = true)]
    public void Owned_map_given_a_page_below_its_start()
    {
        string? origin = CreateThroughDao();
        Assert.SkipWhen(origin is null, "DAO is not registered in this bitness.");
        const string Wide = "W1 TEXT(255), W2 TEXT(255), W3 TEXT(255), W4 TEXT(255), W5 TEXT(255), W6 TEXT(255), W7 TEXT(255)";
        const string WideValues = "String(255,'a'), String(255,'b'), String(255,'c'), String(255,'d'), String(255,'e'), String(255,'f'), String(255,'g')";
        try
        {
            RunThroughAce(origin, [$"CREATE TABLE Filler (Id LONG, {Wide})",
                .. Enumerable.Range(0, 560).Select(i => $"INSERT INTO Filler VALUES ({i}, {WideValues})"),
                $"CREATE TABLE T (Id LONG, {Wide})", $"INSERT INTO T VALUES (0, {WideValues})"]);
            Report("before the drop");
            RunThroughAce(origin, ["DROP TABLE Filler"]);
            RunThroughAce(origin, [.. Enumerable.Range(1, 3).Select(i => $"INSERT INTO T VALUES ({i}, {WideValues})")]);
            Report("after three more rows");
        }
        finally
        {
            OleDbConnection.ReleaseObjectPool();
            TemporaryDatabase.Delete(origin);
        }

        void Report(string when)
        {
            using var database = JetDatabase.Open(origin!, JetOpenMode.Read);
            Table table = database.OpenTable("T");
            (int row, int page) = database.Channel.ReadPageShared(table.Definition.DefinitionPage)
                .ReadRecordPointer(database.Format.TdefOwnedPagesOffset);
            var holder = new DataPage();
            holder.Read(database.Channel.ReadPageShared(page), database.Format);
            DataPage.RowSlot slot = holder.Rows[row];
            byte[] record = database.Channel.ReadPageShared(page).Span.Slice(slot.Offset, slot.Length).ToArray();
            UsageMapType type = UsageMap.RecordType(record);
            int start = type == UsageMapType.Inline ? UsageMap.StartPage(record, database.Format) : -1;
            output.WriteLine($"{when}: owned map {type}, start {start}, length {slot.Length}; " +
                $"data [{string.Join(",", table.UsageMap.DataPages())}]; file {database.Channel.PageCount}");
        }
    }

    /// <summary>Statement 118 on the chained-sessions starting file shifted by a filler table of 0–10 one-page rows (its
    /// own session): for each shift, whether ACE and LibRed end alike, and where they part the first row that differs
    /// and each engine's pages for that row.</summary>
    [Theory(Explicit = true)]
    [InlineData(150)]
    public void Bulk_insert_alignment_map(int payloadLength)
    {
        string? origin = CreateThroughDao();
        Assert.SkipWhen(origin is null, "DAO is not registered in this bitness.");
        try
        {
            string[] statements = Statements();
            foreach (string statement in statements[..117]) RunThroughAce(origin, [statement]);
            string bulk = statements[117].Replace("String(150, 'p')", $"String({payloadLength}, 'p')", StringComparison.Ordinal);
            string Cut(int rows) => bulk.Replace("ORDER BY 1", $"WHERE a.D * 100 + b.D * 10 + c.D < {rows} ORDER BY 1", StringComparison.Ordinal);
            const string Wide = "W1 TEXT(255), W2 TEXT(255), W3 TEXT(255), W4 TEXT(255), W5 TEXT(255), W6 TEXT(255), W7 TEXT(255)";
            const string WideValues = "String(255,'a'), String(255,'b'), String(255,'c'), String(255,'d'), String(255,'e'), String(255,'f'), String(255,'g')";

            for (int filler = -1; filler <= 10; filler++)
            {
                string start = TemporaryDatabase.CopyPath(origin, "align-");
                try
                {
                    if (filler >= 0)
                        RunThroughAce(start, [$"CREATE TABLE Filler (Id LONG, {Wide})",
                            .. Enumerable.Range(0, filler).Select(i => $"INSERT INTO Filler VALUES ({i}, {WideValues})")]);
                    int startPages;
                    using (var database = JetDatabase.Open(start, JetOpenMode.Read)) startPages = database.Channel.PageCount;

                    // Every page Bulk owns, per owner, and the file's length, after the statement cut to the given rows.
                    string Placement(string engine, int rows, out Dictionary<string, int[]> owners)
                    {
                        string copy = TemporaryDatabase.CopyPath(start, "align-run-");
                        try
                        {
                            Assert.Null((engine == "ACE" ? RunThroughAce(copy, [Cut(rows)]) : RunThroughLibRed(copy, [Cut(rows)]))[0]);
                            using var database = JetDatabase.Open(copy, JetOpenMode.Read);
                            Table table = database.OpenTable("Bulk");
                            owners = new() { ["data"] = [.. table.UsageMap.DataPages()] };
                            foreach (IndexDef index in table.Definition.RealIndexes)
                                owners[index.Name] = [.. table.UsageMap.PagesInMap(index.UsageMap.Row, index.UsageMap.Page)];
                            return $"{database.Channel.PageCount}|" + string.Join("|", owners.Select(o => $"{o.Key}:{string.Join(",", o.Value)}"));
                        }
                        finally { TemporaryDatabase.Delete(copy); }
                    }

                    bool Same(int rows) => Placement("ACE", rows, out _) == Placement("LibRed", rows, out _);
                    if (Same(1000)) { output.WriteLine($"filler {filler} (start {startPages} pages): identical"); continue; }
                    int low = 0, high = 1000; // Same(low) holds, Same(high) does not
                    while (high - low > 1)
                    {
                        int mid = (low + high) / 2;
                        if (Same(mid)) low = mid; else high = mid;
                    }
                    Placement("ACE", low, out var aceBefore);
                    Placement("ACE", high, out var aceAfter);
                    Placement("LibRed", high, out var libredAfter);
                    string Added(Dictionary<string, int[]> after) => string.Join("; ", after
                        .Select(o => (o.Key, New: o.Value.Except(aceBefore.TryGetValue(o.Key, out var b) ? b : []).ToArray()))
                        .Where(o => o.New.Length > 0).Select(o => $"{o.Key} +{string.Join(",", o.New)}"));
                    output.WriteLine($"filler {filler} (start {startPages} pages): first differs at row {high} — ACE {Added(aceAfter)} | LibRed {Added(libredAfter)}");
                    foreach ((string owner, int[] pages) in aceBefore)
                        output.WriteLine($"    before, {owner}: {string.Join(",", pages.Where(p => p >= startPages - 8))}");
                }
                finally { TemporaryDatabase.Delete(start); }
            }
        }
        finally
        {
            OleDbConnection.ReleaseObjectPool();
            TemporaryDatabase.Delete(origin);
        }
    }

    /// <summary>The file statement 118 starts from, built two ways — statements 1–117 in one ACE session, or each in a
    /// session of its own — with each one's free pages below its end and its page layout.</summary>
    [Fact(Explicit = true)]
    public void Bulk_insert_starting_files()
    {
        foreach (bool chained in new[] { false, true })
        {
            string? origin = CreateThroughDao();
            Assert.SkipWhen(origin is null, "DAO is not registered in this bitness.");
            try
            {
                string[] statements = Statements();
                if (chained)
                    foreach (string statement in statements[..117]) RunThroughAce(origin, [statement]);
                else RunThroughAce(origin, statements[..117]);
                using var database = JetDatabase.Open(origin, JetOpenMode.Read);
                Table bulk = database.OpenTable("Bulk");
                int end = database.Channel.PageCount;
                HashSet<int> free = PageGroupProbeTest.GlobalFree(bulk, int.MaxValue);
                output.WriteLine($"{(chained ? "chained" : "one session")}: {end} pages; free below the end " +
                    $"[{string.Join(",", free.Where(p => p < end).Order())}]; free from the end [{string.Join(",", free.Where(p => p >= end).Order().Take(12))}…]");
                output.WriteLine($"  {PageGroupProbeTest.Runs(origin)}");
            }
            finally { TemporaryDatabase.Delete(origin); }
        }
    }

    /// <summary>Statement 118 on the one-session starting file, which has free holes below its end, and on a twin with
    /// only those holes' free bits cleared: where each engine's index pages end up, and the pages each engine holds
    /// — taken while the session is open, free once it closes — after the first rows, around the data's first pages.</summary>
    [Theory(Explicit = true)]
    [InlineData(150)]
    public void Bulk_insert_holes_pair(int payloadLength)
    {
        string? origin = CreateThroughDao();
        Assert.SkipWhen(origin is null, "DAO is not registered in this bitness.");
        string filled = "";
        try
        {
            string[] statements = Statements();
            RunThroughAce(origin, statements[..117]);
            int[] holes;
            using (var database = JetDatabase.Open(origin, JetOpenMode.Read))
            {
                int end = database.Channel.PageCount;
                holes = [.. PageGroupProbeTest.GlobalFree(database.OpenTable("Bulk"), end).Order()];
            }
            filled = TemporaryDatabase.CopyPath(origin, "holes-filled-");
            using (var database = JetDatabase.Open(filled, JetOpenMode.Default))
            {
                (int row, int holderPage) = database.DefinitionPage.FreePagesMap;
                byte[] bytes = database.Channel.ReadPage(holderPage).Span.ToArray();
                var holder = new DataPage();
                holder.Read(database.Channel.ReadPageShared(holderPage), database.Format);
                DataPage.RowSlot slot = holder.Rows[row];
                Span<byte> record = bytes.AsSpan(slot.Offset, slot.Length);
                int start = UsageMap.StartPage(record, database.Format);
                foreach (int hole in holes) BitmapBits.Set(UsageMap.InlineBits(record, database.Format), hole - start, false);
                database.Channel.WritePage(holderPage, bytes);
            }
            output.WriteLine($"holes [{string.Join(",", holes)}]; the twin has them marked used");

            string bulk = statements[117].Replace("String(150, 'p')", $"String({payloadLength}, 'p')", StringComparison.Ordinal);
            string Cut(int rows) => bulk.Replace("ORDER BY 1", $"WHERE a.D * 100 + b.D * 10 + c.D < {rows} ORDER BY 1", StringComparison.Ordinal);
            foreach ((string name, string file) in new[] { ("holes", origin), ("filled", filled) })
            {
                foreach (string engine in new[] { "ACE", "LibRed" })
                {
                    string copy = TemporaryDatabase.CopyPath(file, "holes-run-");
                    try
                    {
                        Assert.Null((engine == "ACE" ? RunThroughAce(copy, [bulk]) : RunThroughLibRed(copy, [bulk]))[0]);
                        using var database = JetDatabase.Open(copy, JetOpenMode.Read);
                        Table table = database.OpenTable("Bulk");
                        output.WriteLine($"{name} {engine} 1,000 rows: {database.Channel.PageCount} pages; " + string.Join("; ",
                            table.Definition.RealIndexes.Select(i => $"{i.Name} [{string.Join(",", table.UsageMap.PagesInMap(i.UsageMap.Row, i.UsageMap.Page))}]")));
                    }
                    finally { TemporaryDatabase.Delete(copy); }
                }
                foreach (int rows in new[] { 1, 2, 10, 11, 19, 20, 28, 29, 37, 38 })
                {
                    var line = new List<string>();
                    foreach (string engine in new[] { "ACE", "LibRed" })
                    {
                        string copy = TemporaryDatabase.CopyPath(file, "holes-run-");
                        string open = TemporaryDatabase.CreatePath("holes-open-");
                        try
                        {
                            void Snapshot()
                            {
                                if (engine == "ACE") Thread.Sleep(3000);
                                using var source = new FileStream(copy, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                                using var target = File.Create(open);
                                source.CopyTo(target);
                            }
                            Assert.Null((engine == "ACE" ? RunThroughAce(copy, [Cut(rows)], Snapshot) : RunThroughLibRed(copy, [Cut(rows)], Snapshot))[0]);
                            OleDbConnection.ReleaseObjectPool();
                            HashSet<int> NotFree(string path)
                            {
                                using var database = JetDatabase.Open(path, JetOpenMode.Read);
                                HashSet<int> free = PageGroupProbeTest.GlobalFree(database.OpenTable("Bulk"), int.MaxValue);
                                return [.. Enumerable.Range(40, 160).Where(p => !free.Contains(p))];
                            }
                            int[] held = [.. NotFree(open).Except(NotFree(copy)).Order()];
                            using var closed = JetDatabase.Open(copy, JetOpenMode.Read);
                            line.Add($"{engine} held [{string.Join(",", held)}] data [{string.Join(",", closed.OpenTable("Bulk").UsageMap.DataPages())}]");
                        }
                        finally
                        {
                            TemporaryDatabase.Delete(copy);
                            TemporaryDatabase.Delete(open);
                        }
                    }
                    output.WriteLine($"{name} row {rows}: {string.Join(" | ", line)}");
                }
            }
        }
        finally
        {
            OleDbConnection.ReleaseObjectPool();
            TemporaryDatabase.Delete(origin);
            if (filled != "") TemporaryDatabase.Delete(filled);
        }
    }

    /// <summary>What ACE still holds after statement 118's bulk insert cut to <paramref name="rows"/> row counts — read
    /// from a copy taken with the session still open, after ACE's flush timeout, since a shared reservation goes back
    /// only at close. Pages taken in the global map but owned by none of Bulk's maps are held; listed with each
    /// owner's pages, around each label-index split of the timeline.</summary>
    [Theory(Explicit = true)]
    [InlineData(120, new[] { 369, 370, 414, 415, 459, 460, 545, 546, 590, 591, 602, 603, 634, 635, 679, 680, 724, 725, 769, 770, 814, 815 }, -2)]
    [InlineData(150, new[] { 500, 510, 520, 530, 540, 545, 546, 547, 590, 591, 602, 603 }, 2)]
    public void Bulk_insert_held_pages(int payloadLength, int[] rows, int filler)
    {
        string? origin = CreateThroughDao();
        Assert.SkipWhen(origin is null, "DAO is not registered in this bitness.");
        try
        {
            string[] statements = Statements();
            // -2: statements 1–117 in one session; otherwise each in its own, then a filler table of that many one-page
            // rows (none for -1), as Bulk_insert_alignment_map builds its starts.
            if (filler == -2) RunThroughAce(origin, statements[..117]);
            else
            {
                foreach (string statement in statements[..117]) RunThroughAce(origin, [statement]);
                if (filler >= 0)
                    RunThroughAce(origin, ["CREATE TABLE Filler (Id LONG, W1 TEXT(255), W2 TEXT(255), W3 TEXT(255), W4 TEXT(255), W5 TEXT(255), W6 TEXT(255), W7 TEXT(255))",
                        .. Enumerable.Range(0, filler).Select(i => $"INSERT INTO Filler VALUES ({i}, String(255,'a'), String(255,'b'), " +
                            "String(255,'c'), String(255,'d'), String(255,'e'), String(255,'f'), String(255,'g'))")]);
            }
            string bulk = statements[117].Replace("String(150, 'p')", $"String({payloadLength}, 'p')", StringComparison.Ordinal);
            foreach (int count in rows)
            {
                string sql = bulk.Replace("ORDER BY 1", $"WHERE a.D * 100 + b.D * 10 + c.D < {count} ORDER BY 1", StringComparison.Ordinal);
                string copy = TemporaryDatabase.CopyPath(origin, "held-");
                string open = TemporaryDatabase.CreatePath("held-open-");
                try
                {
                    Assert.Null(RunThroughAce(copy, [sql], () =>
                    {
                        Thread.Sleep(3000);
                        using var source = new FileStream(copy, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        using var target = File.Create(open);
                        source.CopyTo(target);
                    })[0]);
                    using var database = JetDatabase.Open(open, JetOpenMode.Read);
                    Table table = database.OpenTable("Bulk");
                    var owned = new Dictionary<string, int[]> { ["data"] = [.. table.UsageMap.DataPages().Where(p => p >= 112)] };
                    foreach (IndexDef index in table.Definition.RealIndexes)
                        owned[index.Name] = [.. table.UsageMap.PagesInMap(index.UsageMap.Row, index.UsageMap.Page).Where(p => p >= 112)];
                    HashSet<int> free = PageGroupProbeTest.GlobalFree(table, int.MaxValue);
                    int end = database.Channel.PageCount;
                    int[] held = [.. Enumerable.Range(112, end + 40 - 112).Where(p => !free.Contains(p) && !owned.Values.Any(o => o.Contains(p)))];
                    output.WriteLine($"row {count}: file {end}; held [{string.Join(",", held)}]; " +
                        string.Join("; ", owned.Select(o => $"{o.Key} [{string.Join(",", o.Value)}]")));
                }
                finally
                {
                    OleDbConnection.ReleaseObjectPool();
                    TemporaryDatabase.Delete(copy);
                    TemporaryDatabase.Delete(open);
                }
            }
        }
        finally { TemporaryDatabase.Delete(origin); }
    }

    /// <summary>The bulk insert of statement 118 run inside Access, its label computed by a VBA callback that copies the
    /// file before each sampled row, so the label index's and the data's pages can be read mid-statement; LibRed runs
    /// the same rows on a twin. The rows come from a keyed source table in Id order rather than through ORDER BY,
    /// which would evaluate every callback before the first insert.</summary>
    [Theory(Explicit = true)]
    [InlineData(120)]
    public void Bulk_insert_observed_inside_Access(int payloadLength)
    {
        Type? accessType = Type.GetTypeFromProgID("Access.Application");
        Assert.SkipWhen(accessType is null, "Access automation is unavailable.");
        string origin = TemporaryDatabase.CreatePath("bulk-inside-");
        string prefix = origin + "-inside-";
        string libred = "";
        int[] samples = [.. Enumerable.Range(585, 9)];
        dynamic access = Activator.CreateInstance(accessType)!;
        try
        {
            access.Visible = false;
            // Only this disposable automation instance opens our own generated callback module.
            access.AutomationSecurity = 1;
            access.NewCurrentDatabase(origin);
            dynamic module = access.VBE.ActiveVBProject.VBComponents.Add(1);
            module.Name = "BulkCallback";
            string path = prefix.Replace("\"", "\"\"", StringComparison.Ordinal);
            module.CodeModule.AddFromString($$"""
                Public Function BulkLabel(ByVal id As Long) As String
                    Dim f As Integer, g As Integer, bytes() As Byte
                    BulkLabel = "Bulk label number " & CStr(id) & " " & String$(30, "L")
                    Select Case id
                    Case {{string.Join(", ", samples)}}
                        DBEngine.Idle dbRefreshCache
                        f = FreeFile
                        Open CurrentProject.FullName For Binary Access Read Shared As #f
                        ReDim bytes(0 To LOF(f) - 1)
                        Get #f, 1, bytes
                        Close #f
                        g = FreeFile
                        Open "{{path}}" & CStr(id) & ".accdb" For Binary Access Write As #g
                        Put #g, 1, bytes
                        Close #g
                    End Select
                End Function
                Public Sub BulkCache()
                    DBEngine.SetOption dbMaxBufferSize, 64
                End Sub
                """);
            access.DoCmd.Save(5, "BulkCallback");
            access.Run("BulkLabel", -1);
            access.CloseCurrentDatabase();

            RunThroughAce(origin, [.. Statements()[..117],
                "CREATE TABLE Src (Id LONG CONSTRAINT pkSrc PRIMARY KEY)",
                "INSERT INTO Src (Id) SELECT a.D * 100 + b.D * 10 + c.D FROM Digits AS a, Digits AS b, Digits AS c ORDER BY 1"]);
            libred = TemporaryDatabase.CopyPath(origin, "bulk-inside-lib-");

            string Insert(string label) =>
                $"INSERT INTO Bulk (Id, Grp, Label, Payload, Amount) SELECT Id, Id \\ 100, {label}, String({payloadLength}, 'p'), " +
                "Id \\ 100 + ((Id \\ 10) MOD 10) * 0.5 FROM Src";
            access.OpenCurrentDatabase(origin, false);
            access.Run("BulkLabel", -1);
            // A small buffer, so the statement's pages reach the file while it runs (the final placement is the same).
            access.Run("BulkCache");
            access.CurrentDb().Execute(Insert("BulkLabel(Id)"), 128);
            access.CloseCurrentDatabase();
            using (var database = JetDatabase.Open(libred, JetOpenMode.Default))
                new QueryEngine(database).ExecuteNonQuery(Insert("'Bulk label number ' & Id & ' ' & String(30, 'L')"));

            foreach ((string name, string file) in samples.Select(s => ($"ACE before row {s}", prefix + s.ToString(CultureInfo.InvariantCulture) + ".accdb"))
                .Append(("ACE after", origin)).Append(("LibRed after", libred)))
            {
                if (!File.Exists(file)) { output.WriteLine($"{name}: no snapshot"); continue; }
                // The table's own maps are still cached mid-statement; the pages themselves say what they hold. (Not
                // for the end state, which the maps give, and whose file Access may still hold.)
                if (file != origin && file != libred) output.WriteLine($"{name}: pages {PageGroupProbeTest.Runs(file)}");
                using var snapshot = JetDatabase.Open(file, JetOpenMode.Read);
                Table bulk = snapshot.OpenTable("Bulk");
                IndexDef label = bulk.Definition.Indexes.Single(i => i.Name == "ixBulkLabel");
                HashSet<int> free = PageGroupProbeTest.GlobalFree(bulk, int.MaxValue);
                int low = 136, high = Math.Max(176, snapshot.Channel.PageCount);
                output.WriteLine($"{name}: {snapshot.Channel.PageCount} pages; data [{string.Join(",", bulk.UsageMap.DataPages().Where(p => p >= low))}]; " +
                    $"label index [{string.Join(",", bulk.UsageMap.PagesInMap(label.UsageMap.Row, label.UsageMap.Page).Where(p => p >= low))}]; " +
                    $"not free [{string.Join(",", Enumerable.Range(low, high - low).Where(p => !free.Contains(p)))}]");
            }
        }
        finally
        {
            access.Quit(2);
            System.Runtime.InteropServices.Marshal.FinalReleaseComObject((object)access);
            TemporaryDatabase.Delete(origin);
            if (libred != "") TemporaryDatabase.Delete(libred);
            foreach (int sample in samples) TemporaryDatabase.Delete(prefix + sample.ToString(CultureInfo.InvariantCulture) + ".accdb");
        }
    }

    private static string Abbreviate(string statement) => statement.Length <= 90 ? statement : statement[..87] + "...";

    internal static string?[] RunThroughAce(string path, string[] statements, Action? beforeClose = null, bool dao = false)
    {
        var errors = new string?[statements.Length];
        string full = Path.GetFullPath(path);
        int sequence = 0;
        Mark(full, "ace", ref sequence, "begin", "open");
        if (dao)
        {
            // Through DAO, as Access runs SQL: OLE DB sees a complex column only as Jet 4 did, and leaves its values
            // behind when it deletes the row that owns them.
            object database = Invoke(AceTestDatabase.CreateDaoEngine()!, "OpenDatabase", path)!;
            Mark(full, "ace", ref sequence, "end", "open");
            try
            {
                for (int i = 0; i < statements.Length; i++)
                {
                    Mark(full, "ace", ref sequence, "begin", StatementLabel(i));
                    try { Invoke(database, "Execute", statements[i], 128); }   // dbFailOnError
                    catch (TargetInvocationException e) { errors[i] = e.InnerException?.Message ?? e.Message; }
                    Mark(full, "ace", ref sequence, "end", StatementLabel(i));
                }
                beforeClose?.Invoke();
            }
            finally
            {
                Mark(full, "ace", ref sequence, "begin", "close");
                Invoke(database, "Close");
                AceTestDatabase.ReleaseAbandonedComObjects();
                Mark(full, "ace", ref sequence, "end", "close");
            }
            return errors;
        }
        OleDbConnection connection = AceTestDatabase.Open(path);
        Mark(full, "ace", ref sequence, "end", "open");
        try
        {
            for (int i = 0; i < statements.Length; i++)
            {
                Mark(full, "ace", ref sequence, "begin", StatementLabel(i));
                try
                {
                    using OleDbCommand command = connection.CreateCommand();
                    command.CommandText = statements[i];
                    command.ExecuteNonQuery();
                }
                catch (OleDbException e) { errors[i] = e.Message; }
                Mark(full, "ace", ref sequence, "end", StatementLabel(i));
            }
            beforeClose?.Invoke();
        }
        finally
        {
            Mark(full, "ace", ref sequence, "begin", "close");
            connection.Dispose();
            Mark(full, "ace", ref sequence, "end", "close");
        }
        return errors;
    }

    private static string?[] RunThroughLibRed(string path, string[] statements, Action? beforeClose = null)
    {
        var errors = new string?[statements.Length];
        string full = Path.GetFullPath(path);
        int sequence = 0;
        Mark(full, "libred", ref sequence, "begin", "open");
        JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default);
        Mark(full, "libred", ref sequence, "end", "open");
        try
        {
            var engine = new QueryEngine(database);
            for (int i = 0; i < statements.Length; i++)
            {
                Mark(full, "libred", ref sequence, "begin", StatementLabel(i));
                try { engine.ExecuteNonQuery(statements[i]); }
#pragma warning disable CA1031 // a probe records every refusal, whatever its type, and carries on
                catch (Exception e) { errors[i] = $"{e.GetType().Name}: {e.Message}"; }
#pragma warning restore CA1031
                Mark(full, "libred", ref sequence, "end", StatementLabel(i));
            }
            beforeClose?.Invoke();
        }
        finally
        {
            Mark(full, "libred", ref sequence, "begin", "close");
            database.Dispose();
            Mark(full, "libred", ref sequence, "end", "close");
        }
        return errors;
    }

    /// <summary>The short label a statement's trace markers carry: its 1-based index, as <c>s0123</c>.</summary>
    private static string StatementLabel(int index) => $"s{index + 1:D4}";

    /// <summary>
    /// Marks a step in a ProcMon capture by probing a file that does not exist, in the format
    /// <c>tools/JetLockScenario</c> writes and <c>tools/JetLockTrace</c> reads:
    /// <c>&lt;database&gt;.mark.&lt;name&gt;.&lt;seq&gt;.&lt;begin|end&gt;.&lt;command&gt;</c>. Nothing is created.
    /// </summary>
    private static void Mark(string database, string name, ref int sequence, string phase, string command) =>
        _ = File.Exists($"{database}.mark.{name}.{++sequence:D4}.{phase}.{command}");

    /// <summary>Compares the two results of the same statements applied to <paramref name="originPath"/>: page
    /// counts, then every differing page — page 0 on its own, the rest grouped by page type and owner — with its
    /// differing byte count and the first few differences. Returns the report and how many pages differ.</summary>
    internal static (string Report, int Pages) Compare(string originPath, string acePath, string noisePath, string libredPath)
    {
        byte[] origin = File.ReadAllBytes(originPath), ace = File.ReadAllBytes(acePath),
               noise = File.ReadAllBytes(noisePath), libred = File.ReadAllBytes(libredPath);
        JetFormatBase format = JetFormatBase.Detect(new MemoryStream(origin));
        int pageSize = format.PageSize;
        Dictionary<int, string> owners = Owners(acePath, libredPath);
        HashSet<int>[] masks = [.. Enumerable.Range(0, Math.Max(ace.Length, libred.Length) / pageSize).Select(_ => new HashSet<int>())];
        // A version history the statements dropped left its pages behind, dates and all.
        int[] histories;
        using (var database = JetDatabase.Open(originPath, JetOpenMode.Read))
            histories = [.. database.Catalog.ComplexColumns.Where(c => c.IsVersionHistory).Select(c => c.FlatTable.DefinitionPage)];
        Mask(acePath, ace, masks, histories);
        Mask(libredPath, libred, masks, histories);
        MaskCutVersionDates(ace, libred, masks, histories, format);

        int acePages = ace.Length / pageSize, libredPages = libred.Length / pageSize;
        int identical = 0, housekeeping = 0, differingPages = 0;
        var groups = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        for (int page = 0; page < Math.Max(acePages, libredPages); page++)
        {
            int at = page * pageSize;
            if (page >= acePages || page >= libredPages)
            {
                byte[] only = page >= acePages ? libred : ace;
                Add(groups, "pages in one file only", $"page {page}: {(page >= acePages ? "LibRed" : "ACE")} only, " +
                    $"type 0x{only[at]:X2} {Owner(owners, format, only, at)}");
                differingPages++;
                continue;
            }

            var differing = new List<int>();
            for (int i = 0; i < pageSize; i++)
            {
                if (ace[at + i] == libred[at + i] || masks[page].Contains(i)) continue;
                // A byte ACE writes merely for holding a session, which LibRed need not reproduce.
                if (at + i < origin.Length && at + i < noise.Length && origin[at + i] != noise[at + i]) { housekeeping++; continue; }
                differing.Add(i);
            }
            if (differing.Count == 0) { identical++; continue; }

            differingPages++;
            string detail = string.Join(" ", differing.Take(8).Select(i => $"+0x{i:X3}:{ace[at + i]:X2}/{libred[at + i]:X2}"));
            string kind = page == 0 ? "page 0"
                : $"type 0x{ace[at]:X2}{(ace[at] != libred[at] ? $"/0x{libred[at]:X2}" : "")} {Owner(owners, format, ace, at)}";
            string slots = ace[at] == 0x01
                ? "\n      slots " + string.Join(" ", Enumerable.Range(0, DataPage.ReadRowCount(ace.AsSpan(at, pageSize), format))
                    .Select(r => DataPage.ReadSlot(ace.AsSpan(at, pageSize), format, r))
                    .Select(s => $"{s.Offset:X3}/{(int)s.Flags:X4}"))
                : "";
            Add(groups, kind, $"page {page}: {differing.Count} bytes  {detail}{slots}{Runs(origin, ace, libred, at, differing)}");
        }

        var report = new StringBuilder();
        report.AppendLine(CultureInfo.InvariantCulture,
            $"pages: before {origin.Length / pageSize}, ACE {acePages}, LibRed {libredPages}; identical {identical}; " +
            $"{housekeeping} byte(s) differ only where ACE's session alone writes (ace/libred shown)");
        foreach (var (kind, lines) in groups)
        {
            report.AppendLine(CultureInfo.InvariantCulture, $"-- {kind}: {lines.Count} page(s)");
            foreach (string line in lines) report.AppendLine(CultureInfo.InvariantCulture, $"   {line}");
        }
        return (report.ToString(), differingPages);
    }

    /// <summary>The page's differing bytes as runs — those within four bytes of each other joined, with sixteen bytes
    /// of context either side — the file before the statement, then ACE's line over LibRed's, for the first forty
    /// runs.</summary>
    private static string Runs(byte[] origin, byte[] ace, byte[] libred, int at, List<int> differing)
    {
        var text = new StringBuilder();
        int k = 0, runs = 0;
        while (k < differing.Count && runs++ < 40)
        {
            int start = differing[k], end = start;
            while (k + 1 < differing.Count && differing[k + 1] <= end + 4) end = differing[++k];
            k++;
            int from = Math.Max(0, start - 16), length = Math.Min(Math.Min(end + 17, 4096), ace.Length - at) - from;
            if (at + from + length <= origin.Length)
                text.Append(CultureInfo.InvariantCulture, $"\n      +0x{from:X3} WAS {Convert.ToHexString(origin, at + from, length)}");
            text.Append(CultureInfo.InvariantCulture, $"\n      +0x{from:X3} ACE {Convert.ToHexString(ace, at + from, length)}")
                .Append(CultureInfo.InvariantCulture, $"\n      +0x{from:X3} LIB {Convert.ToHexString(libred, at + from, length)}");
        }
        return text.ToString();
    }

    private static void Add(SortedDictionary<string, List<string>> groups, string kind, string line)
    {
        if (!groups.TryGetValue(kind, out var lines)) groups[kind] = lines = [];
        lines.Add(line);
    }

    /// <summary>What owns a page: for a data or index page the table whose TDEF page its header names, for a TDEF
    /// page its own table, where either file's catalog knows the name.</summary>
    private static string Owner(Dictionary<int, string> owners, JetFormatBase format, byte[] file, int at)
    {
        if (PageHeader.ReadType(file.AsSpan(at)) is PageType.TableDefinition or PageType.ReleasedTableDefinition)
            return owners.TryGetValue(at / format.PageSize, out string? self) ? $"({self})" : "";
        if (PageHeader.ReadType(file.AsSpan(at)) is not (PageType.DataPage or PageType.IntermediateIndexPage or PageType.LeafIndexPage))
            return "";
        ReadOnlySpan<byte> page = file.AsSpan(at, format.PageSize);
        uint ownerField = PageHeader.ReadType(page) == PageType.DataPage
            ? DataPage.ReadOwner(page, format)
            : (uint)IndexTree.ReadOwner(page, format);
        if (ownerField == JetFormatBase.LongValuePageMarker) return "(long values)";
        int owner = (int)ownerField;
        return owners.TryGetValue(owner, out string? name) ? $"({name})" : $"(tdef {owner})";
    }

    private static Dictionary<int, string> Owners(params string[] paths)
    {
        var owners = new Dictionary<int, string>();
        foreach (string path in paths)
        {
            using var database = JetDatabase.Open(path, JetOpenMode.Read);
            foreach (TableDefinition table in database.Catalog.Tables) owners.TryAdd(table.DefinitionPage, table.Name);
        }
        return owners;
    }

    /// <summary>Masks the bytes known to differ for reasons other than the format: page 0's user commit-byte table,
    /// a count of each lock-file user's committed writes that LibRed, keeping no lock file, leaves alone
    /// (page-00-database.md §2.2); the clock values either engine stamps during the run — the wall-clock DateCreate
    /// and DateUpdate on MSysObjects pages and Modified on a version history's, every data page's write stamp, and a chained long value's tick-count
    /// chain stamp — wherever they lie, a record's dead bytes and the free space below the rows included; and a
    /// stored query's LvExtra wherever it holds no parameter's facets.</summary>
    private static void Mask(string path, byte[] file, HashSet<int>[] masks, int[] histories)
    {
        using var database = JetDatabase.Open(path, JetOpenMode.Read);
        JetFormatBase format = database.Format;
        int pageSize = format.PageSize;

        for (int i = format.CommitByteTableOffset; i < pageSize; i++) masks[0].Add(i);

        // The run's clocks: everything either engine stamps happens while this process lives — ACE runs in it.
        DateTime started = System.Diagnostics.Process.GetCurrentProcess().StartTime, now = DateTime.Now;
        double earliest = started.ToOADate(), latest = now.ToOADate();
        uint firstTick = (uint)Environment.TickCount - (uint)(now - started).TotalMilliseconds;
        uint ticks = (uint)Environment.TickCount - firstTick;

        HashSet<int> dated = [database.Catalog.FindTable("MSysObjects")!.DefinitionPage, .. histories];
        int stampAt = format.LongValueDescriptorChainStampOffset;
        for (int page = 1; page < file.Length / pageSize; page++)
        {
            int at = page * pageSize;
            // A released data page as well: a catalog row that moved home leaves its old image on the page it left.
            if (PageHeader.ReadType(file.AsSpan(at)) is not (PageType.DataPage or PageType.ReleasedDataPage)) continue;
            for (int i = format.DataChainStampOffset; i < format.DataChainStampOffset + sizeof(int); i++) masks[page].Add(i);
            ReadOnlySpan<byte> bytes = file.AsSpan(at, pageSize);
            int from = DataPage.DirectoryEnd(format, DataPage.ReadRowCount(bytes, format));

            // A chained long value's descriptor — bytes 8–11 of its twelve the tick count the chain's first page
            // carries at 0x08 (long-values.md) — in a live record or in the bytes an old one left behind.
            for (int d = from; d + format.LongValueDescriptorSize <= pageSize; d++)
            {
                uint head = BinaryPrimitives.ReadUInt32LittleEndian(bytes[d..]);
                uint stamp = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(d + stampAt)..]);
                if ((head & ~(uint)format.LongValueLengthMask) != (uint)LongValueStore.StorageKind.Chained
                    || stamp - firstTick > ticks) continue;
                for (int i = 0; i < sizeof(uint); i++) masks[page].Add(d + stampAt + i);
            }

            if (!dated.Contains((int)DataPage.ReadOwner(bytes, format))) continue;

            // An MSysObjects row's DateCreate and DateUpdate, or a version's Modified, live or in an old record's image.
            var dates = new List<byte[]>();
            for (int p = from; p + sizeof(double) <= pageSize; p++)
            {
                double date = BinaryPrimitives.ReadDoubleLittleEndian(bytes[p..]);
                if (date < earliest || date > latest) continue;
                dates.Add(bytes.Slice(p, sizeof(double)).ToArray());
                for (int i = 0; i < sizeof(double); i++) masks[page].Add(p + i);
            }

            // And an old record's image the next record cut short keeps only the front of its last date — the low
            // bytes, where the clocks differ.
            for (int p = from; p < pageSize; p++)
                foreach (byte[] date in dates)
                {
                    int kept = bytes[p..].CommonPrefixLength(date);
                    if (kept >= sizeof(uint))
                        for (int i = 0; i < kept; i++) masks[page].Add(p + i);
                }
        }

        // A stored query's LvExtra wherever it holds no parameter's facets. ACE can leave it uninitialised, with a
        // value that changes from one ACE process to the next (system-catalog.md): every engine in the WHERE row, and
        // the 2016 redistributable in the rows after a declared parameter too — the FROM row uninitialised, the others
        // carrying an earlier row's value, where the Microsoft 365 runtime writes 0. A text or decimal parameter's
        // facets, and whether a row carries LvExtra at all (its null-bitmap bit), are still compared.
        TableDefinition queries = database.Catalog.FindTable("MSysQueries")!;
        ColumnDef attribute = queries.FindColumn("Attribute")!, flag = queries.FindColumn("Flag")!,
            lvExtra = queries.FindColumn("LvExtra")!;
        if (!lvExtra.IsFixedLength) return;
        Table queryRows = database.OpenTable("MSysQueries");
        foreach ((RowId id, object?[] values) in queryRows.Rows().WithIds())
        {
            if (values[lvExtra.Index] is null) continue;
            if (values[attribute.Index] is byte a && (QueryAttribute)a == QueryAttribute.Parameter
                && values[flag.Index] is short f
                && StoredQuery.UnpackParameterFacets((JetDataType)(byte)f, values[lvExtra.Index] as int?) is not (null, null, null))
                continue;
            var page = new DataPage();
            page.Read(queryRows.Channel.ReadPageShared(id.Page), queryRows.Channel.Format);
            if (page.Rows[id.Row] is not { IsDeleted: false, HasOverflow: false } slot) continue;
            int at = slot.Offset + format.RowColumnCountSize + lvExtra.FixedOffset;
            for (int i = 0; i < sizeof(int); i++) masks[id.Page].Add(at + i);
        }
    }

    /// <summary>Masks the front of a version's date in an old record's image the next record cut short, whose whole date
    /// may be left nowhere in the file, so <see cref="Mask"/> cannot know it: five bytes that, under the three high bytes
    /// every date of the run shares, make one — on a history's page, and at the same place in both files.</summary>
    private static void MaskCutVersionDates(byte[] ace, byte[] libred, HashSet<int>[] masks, int[] histories, JetFormatBase format)
    {
        const int kept = 5;
        long earliest = BitConverter.DoubleToInt64Bits(System.Diagnostics.Process.GetCurrentProcess().StartTime.ToOADate()),
            latest = BitConverter.DoubleToInt64Bits(DateTime.Now.ToOADate());
        int pageSize = format.PageSize;
        for (int page = 1; page < Math.Min(ace.Length, libred.Length) / pageSize; page++)
        {
            int at = page * pageSize;
            if (!OfHistory(ace) || !OfHistory(libred)) continue;
            for (int p = DataPage.DirectoryEnd(format, DataPage.ReadRowCount(ace.AsSpan(at, pageSize), format)); p + sizeof(long) <= pageSize; p++)
                if (CutDate(ace.AsSpan(at + p)) && CutDate(libred.AsSpan(at + p)))
                    for (int i = 0; i < kept; i++) masks[page].Add(p + i);

            bool OfHistory(byte[] file) => PageHeader.ReadType(file.AsSpan(at)) is PageType.DataPage or PageType.ReleasedDataPage
                && histories.Contains((int)DataPage.ReadOwner(file.AsSpan(at, pageSize), format));
        }

        bool CutDate(ReadOnlySpan<byte> bytes)
        {
            long low = BinaryPrimitives.ReadInt64LittleEndian(bytes) & ((1L << 8 * kept) - 1);
            long date = latest >> 8 * kept << 8 * kept | low;
            return date >= earliest && date <= latest;
        }
    }

    /// <summary>Gives each query in LibRed's file the <c>MSysObjects.Lv</c> ACE's has, through LibRed's own row update.
    /// It is ACE's compiled plan, a memory image with heap and code addresses in it that ACE rewrites on every run
    /// (system-catalog.md), so its bytes can never match; only they are taken from ACE — the row's descriptor, the
    /// LVAL page and the maps the value brings are still LibRed's to write, and compared.</summary>
    private static void CopyQueryPlans(string acePath, string libredPath)
    {
        Dictionary<string, byte[]> plans = new(StringComparer.OrdinalIgnoreCase);
        using (var ace = JetDatabase.Open(acePath, JetOpenMode.Read))
            foreach ((string name, byte[]? plan, _, _) in QueryRows(ace))
                if (plan is not null) plans[name] = plan;

        using var libred = JetDatabase.Open(libredPath, JetOpenMode.Default);
        foreach ((string name, byte[]? plan, RowId id, object?[] values) in QueryRows(libred))
        {
            if (!plans.TryGetValue(name, out byte[]? acePlan) || plan is not null && plan.AsSpan().SequenceEqual(acePlan)) continue;
            int lv = libred.Catalog.FindTable("MSysObjects")!.FindColumn("Lv")!.Index;
            values[lv] = acePlan;
            libred.OpenTable("MSysObjects").Update(id, values, new HashSet<int> { lv });
        }
    }

    /// <summary>Every stored query's MSysObjects row: its name, its <c>Lv</c>, its id and its values.</summary>
    private static List<(string Name, byte[]? Plan, RowId Id, object?[] Values)> QueryRows(JetDatabase database)
    {
        TableDefinition objects = database.Catalog.FindTable("MSysObjects")!;
        int name = objects.FindColumn("Name")!.Index, type = objects.FindColumn("Type")!.Index, lv = objects.FindColumn("Lv")!.Index;
        return [.. database.OpenTable("MSysObjects").Rows().WithIds()
            .Where(r => r.Values[type] is short t && t == 5)
            .Select(r => ((string)r.Values[name]!, r.Values[lv] as byte[], r.Id, r.Values))];
    }

    // DAO's CreateDatabase format options and field types.
    private const int Jet4 = 64, Ace12 = 128;
    private const int DaoLong = 4, DaoText = 10, DaoMemo = 12, DaoAttachment = 101, DaoMultiValueLong = 104, DaoMultiValueText = 109;

    /// <summary>A database made by DAO, the path Access itself takes, in <paramref name="version"/>'s format — empty,
    /// or holding what <paramref name="prepare"/> adds through the open DAO database; null where DAO is missing.</summary>
    private static string? CreateThroughDao(int version = Ace12, Action<object>? prepare = null)
    {
        object? engine = AceTestDatabase.CreateDaoEngine();
        if (engine is null) return null;
        string path = TemporaryDatabase.CreatePath("wholefile-origin-");
        object workspace = Invoke(engine, "CreateWorkspace", "", "admin", "", 2)!;
        object database = Invoke(workspace, "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", version)!;
        try { prepare?.Invoke(database); }
        finally
        {
            Invoke(database, "Close");
            AceTestDatabase.ReleaseAbandonedComObjects();
        }
        return path;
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
