using System.Data.Common;
using System.Data.OleDb;
using System.Globalization;
using JetLockScenario;
using LibRed.Data;
using LibRed.IO;
using Xunit;

namespace LibRed.Engine.Tests;

// LibRed's calls on the lock file and its writes of the database, against ACE's, call for call and in ACE's order
// (docs/format/locking.md). Each scenario is set up through ACE, and its steps are then run by each engine on its own
// copy of that file, alone on it, with every open, close, write, byte-range lock and unlock of the two files recorded
// where both engines' calls pass (tools/JetLockScenario's AceCallTrace). The two records are compared as they stand, but for the one
// thing LibRed is not to do, by its owner's decision: ACE's first open of the tables a SELECT, UPDATE or DELETE
// reads, which it opens twice.
[Collection(AceCollection.Name)]
public class LockOrderParityAccessTests(ITestOutputHelper output)
{
    // ACE writes what a statement on its own left waiting about 510 ms after it, but only for a statement begun a
    // second or more after its last such write (locking.md §8.2): each step is given this long, so that the next
    // begins 1.5 s after that write (measured: at 1.5 s a step, the second UPDATE of two waited for the close).
    private static readonly TimeSpan BetweenSteps = TimeSpan.FromMilliseconds(2000);

    private static string Northwind => Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb");

    private static readonly string[] Rows =
    [
        "CREATE TABLE T (Id COUNTER CONSTRAINT pkT PRIMARY KEY, G LONG, A TEXT(50), N MEMO)",
        "CREATE INDEX IxG ON T (G)",
        .. Enumerable.Range(1, 12).Select(i => $"INSERT INTO T (G, A, N) VALUES ({i % 4}, 'row{i}', String(6000, 'n'))"),
        "CREATE TABLE P (Id LONG CONSTRAINT pkP PRIMARY KEY, V TEXT(20))",
        .. Enumerable.Range(1, 6).Select(i => $"INSERT INTO P (Id, V) VALUES ({i}, 'p{i}')"),
        "CREATE TABLE C (Id LONG CONSTRAINT pkC PRIMARY KEY, Pid LONG, CONSTRAINT fkC FOREIGN KEY (Pid) REFERENCES P (Id))",
        "INSERT INTO C (Id, Pid) VALUES (11, 1)",
        // Rows over several data pages.
        "CREATE TABLE W (Id LONG CONSTRAINT pkW PRIMARY KEY, F TEXT(255))",
        .. Enumerable.Range(1, 40).Select(i => $"INSERT INTO W (Id, F) VALUES ({i}, String(250, 'w'))"),
        // Rows over several data pages, each with a long value on a page it shares with others.
        "CREATE TABLE M (Id LONG CONSTRAINT pkM PRIMARY KEY, F TEXT(255), N MEMO)",
        .. Enumerable.Range(1, 40).Select(i => $"INSERT INTO M (Id, F, N) VALUES ({i}, String(250, 'm'), String(300, 'n'))"),
        // Short rows filling one data page, to be grown out of it.
        "CREATE TABLE R (Id LONG CONSTRAINT pkR PRIMARY KEY, F TEXT(255))",
        .. Enumerable.Range(1, 60).Select(i => $"INSERT INTO R (Id, F) VALUES ({i}, 'r')"),
        // A parent whose children follow it: L by cascade, S set to Null; and B, a child of two parents.
        "CREATE TABLE K (Id LONG CONSTRAINT pkK PRIMARY KEY, V TEXT(20))",
        .. Enumerable.Range(1, 4).Select(i => $"INSERT INTO K (Id, V) VALUES ({i}, 'k{i}')"),
        "CREATE TABLE L (Id LONG CONSTRAINT pkL PRIMARY KEY, Kid LONG, CONSTRAINT fkL FOREIGN KEY (Kid) REFERENCES K (Id) ON UPDATE CASCADE ON DELETE CASCADE)",
        "INSERT INTO L (Id, Kid) VALUES (1, 1)",
        "INSERT INTO L (Id, Kid) VALUES (2, 1)",
        "INSERT INTO L (Id, Kid) VALUES (3, 2)",
        "CREATE TABLE S (Id LONG CONSTRAINT pkS PRIMARY KEY, Kid LONG, CONSTRAINT fkS FOREIGN KEY (Kid) REFERENCES K (Id) ON DELETE SET NULL)",
        "INSERT INTO S (Id, Kid) VALUES (1, 3)",
        "CREATE TABLE B (Id LONG CONSTRAINT pkB PRIMARY KEY, Pid LONG, Kid LONG, CONSTRAINT fkBP FOREIGN KEY (Pid) REFERENCES P (Id), CONSTRAINT fkBK FOREIGN KEY (Kid) REFERENCES K (Id))",
        // A second child a cascade reaches, of K's fourth row alone.
        "CREATE TABLE Z (Id LONG CONSTRAINT pkZ PRIMARY KEY, Kid LONG, CONSTRAINT fkZ FOREIGN KEY (Kid) REFERENCES K (Id) ON UPDATE CASCADE ON DELETE CASCADE)",
        "INSERT INTO Z (Id, Kid) VALUES (1, 4)",
        "INSERT INTO L (Id, Kid) VALUES (4, 4)",
        // Parents of one, three and five child tables, none with a child row; and a child of the three parents.
        .. new[] { 1, 3, 5 }.SelectMany(children => (string[])
        [
            $"CREATE TABLE A{children} (Id LONG CONSTRAINT pkA{children} PRIMARY KEY)",
            $"INSERT INTO A{children} (Id) VALUES (1)",
            $"INSERT INTO A{children} (Id) VALUES (2)",
            .. Enumerable.Range(1, children).Select(child =>
                $"CREATE TABLE A{children}c{child} (Id LONG CONSTRAINT pkA{children}c{child} PRIMARY KEY, Pid LONG, "
                + $"CONSTRAINT fkA{children}c{child} FOREIGN KEY (Pid) REFERENCES A{children} (Id))"),
        ]),
        // Parents of one and of three child tables that are no other table's.
        .. new[] { 1, 3 }.SelectMany(children => (string[])
        [
            $"CREATE TABLE D{children} (Id LONG CONSTRAINT pkD{children} PRIMARY KEY)",
            $"INSERT INTO D{children} (Id) VALUES (1)",
            .. Enumerable.Range(1, children).Select(child =>
                $"CREATE TABLE D{children}c{child} (Id LONG CONSTRAINT pkD{children}c{child} PRIMARY KEY, Pid LONG, "
                + $"CONSTRAINT fkD{children}c{child} FOREIGN KEY (Pid) REFERENCES D{children} (Id))"),
        ]),
        "CREATE TABLE AX (Id LONG CONSTRAINT pkAX PRIMARY KEY, P1 LONG, P3 LONG, P5 LONG, "
        + "CONSTRAINT fkAX1 FOREIGN KEY (P1) REFERENCES A1 (Id), CONSTRAINT fkAX3 FOREIGN KEY (P3) REFERENCES A3 (Id), "
        + "CONSTRAINT fkAX5 FOREIGN KEY (P5) REFERENCES A5 (Id))",
    ];

    public static TheoryData<string, string[]> Scenarios => new()
    {
        { "open-close", [] },
        { "select", ["SELECT * FROM P"] },
        { "select-memo", ["SELECT * FROM T"] },
        { "select-join", ["SELECT * FROM P INNER JOIN C ON P.Id = C.Pid"] },
        { "update-plain", ["UPDATE T SET A = 'changed' WHERE Id = 5"] },
        { "update-indexed", ["UPDATE T SET G = G WHERE Id = 5"] },
        { "update-key", ["UPDATE T SET G = 9 WHERE Id = 5"] },
        { "update-memo", ["UPDATE T SET N = String(7000, 'm') WHERE Id = 5"] },
        { "update-no-row", ["UPDATE T SET A = 'none' WHERE Id = 999"] },
        { "update-subquery", ["UPDATE P SET V = 'q' WHERE Id IN (SELECT Pid FROM C)"] },
        { "update-every-page", ["UPDATE W SET F = 'z'"] },
        { "update-every-key", ["UPDATE W SET Id = Id + 1000"] },
        { "update-two-rows", ["UPDATE W SET F = 'z' WHERE Id = 1 OR Id = 40"] },
        { "insert-autonumber", ["INSERT INTO T (G, A) VALUES (1, 'new')"] },
        { "insert-plain", ["INSERT INTO P (Id, V) VALUES (50, 'new')"] },
        { "insert-child", ["INSERT INTO C (Id, Pid) VALUES (12, 2)"] },
        { "insert-select", ["INSERT INTO P (Id, V) SELECT Id + 100, 'copy' FROM P"] },
        { "insert-select-other-table", ["INSERT INTO P (Id, V) SELECT Id + 200, 'w' FROM W WHERE Id < 3"] },
        { "insert-select-new-pages", ["UPDATE W SET F = 'z'", "INSERT INTO W (Id, F) SELECT Id + 100, String(200, 'q') FROM W"] },
        { "insert-long-value-pages", ["INSERT INTO T (G, A, N) VALUES (1, 'a', String(300, 'k'))", "INSERT INTO T (G, A, N) VALUES (1, 'b', String(300, 'j'))", "UPDATE T SET N = String(310, 'u') WHERE A = 'a'", "UPDATE T SET N = String(320, 'v'), G = 9 WHERE A = 'a'", "DELETE FROM T WHERE A = 'b'"] },
        { "insert-long-value-page-moved", ["INSERT INTO T (G, A, N) VALUES (1, 'a', String(1500, 'k'))", "INSERT INTO T (G, A, N) VALUES (1, 'b', String(1500, 'j'))", "UPDATE T SET N = String(1400, 'u') WHERE A = 'b'", "DELETE FROM T WHERE A = 'a'"] },
        { "delete", ["DELETE FROM P WHERE Id = 6"] },
        { "delete-memo", ["DELETE FROM T WHERE Id = 7"] },
        { "delete-parent", ["DELETE FROM P WHERE Id = 5"] },
        { "delete-all", ["DELETE FROM C"] },
        { "delete-range", ["DELETE FROM W WHERE Id > 25"] },
        { "delete-every-row", ["DELETE FROM W WHERE Id > 0"] },
        { "transaction-update", ["begin", "UPDATE T SET A = 'changed' WHERE Id = 5", "commit"] },
        { "transaction-update-keys", ["begin", "UPDATE W SET Id = Id + 1000 WHERE Id > 25", "commit"] },
        { "transaction-updates", ["begin", "UPDATE W SET F = 'c' WHERE Id = 40", "UPDATE W SET F = 'a' WHERE Id = 1", "UPDATE W SET F = 'b' WHERE Id = 20", "commit"] },
        { "transaction-insert", ["begin", "INSERT INTO T (G, A) VALUES (1, 'new')", "commit"] },
        { "transaction-rollback", ["begin", "INSERT INTO T (G, A) VALUES (1, 'new')", "rollback"] },
        { "transaction-delete", ["begin", "DELETE FROM P WHERE Id = 6", "commit"] },
        { "transaction-two-tables", ["begin", "INSERT INTO P (Id, V) VALUES (60, 'p')", "INSERT INTO T (G, A) VALUES (1, 't')", "commit"] },
        { "transaction-two-tables-reversed", ["begin", "INSERT INTO T (G, A) VALUES (1, 't')", "INSERT INTO P (Id, V) VALUES (60, 'p')", "commit"] },
        { "transaction-mixed", ["begin", "UPDATE P SET V = 'u' WHERE Id = 1", "DELETE FROM W WHERE Id = 40", "INSERT INTO P (Id, V) VALUES (61, 'p')", "commit"] },
        { "transaction-mixed-rollback", ["begin", "UPDATE P SET V = 'u' WHERE Id = 1", "DELETE FROM W WHERE Id = 40", "INSERT INTO P (Id, V) VALUES (61, 'p')", "rollback"] },
        { "transaction-delete-insert-same-page", ["begin", "DELETE FROM P WHERE Id = 6", "INSERT INTO P (Id, V) VALUES (70, 'x')", "UPDATE W SET F = 'c' WHERE Id = 40", "commit"] },
        { "transaction-insert-select-other-table", ["begin", "INSERT INTO P (Id, V) SELECT Id + 200, 'w' FROM W WHERE Id < 3", "UPDATE W SET F = 'c' WHERE Id = 40", "commit"] },
        { "create-index", ["CREATE INDEX IxA ON T (A)"] },
        { "add-column", ["ALTER TABLE P ADD COLUMN X LONG"] },
        { "create-table", ["CREATE TABLE N (Id LONG CONSTRAINT pkN PRIMARY KEY, V TEXT(20))"] },
        { "add-column-raising-the-version", ["ALTER TABLE P ADD COLUMN B BIGINT"] },
        // No DROP TABLE: its calls are left in LibRed's own order, by its owner's decision (2026-12-21) — locking.md
        // §11.3 lists where ACE's differ.
        { "update-rows-moved", ["UPDATE R SET F = String(255, 'y')", "UPDATE R SET F = String(254, 'x') WHERE Id = 30", "DELETE FROM R WHERE Id = 30"] },
        { "transaction-long-value-page-gain-and-loss", ["INSERT INTO T (G, A, N) VALUES (1, 'a', String(300, 'k'))", "INSERT INTO T (G, A, N) VALUES (1, 'b', String(300, 'j'))", "begin", "DELETE FROM T WHERE A = 'b'", "INSERT INTO T (G, A, N) VALUES (1, 'c', String(300, 'i'))", "commit"] },
        { "long-values-update-every-row", ["UPDATE M SET N = String(310, 'u')"] },
        { "long-values-update-one-row", ["UPDATE M SET N = String(310, 'u') WHERE Id = 20"] },
        { "long-values-update-to-new-pages", ["UPDATE M SET N = String(1500, 'u') WHERE Id < 8"] },
        { "long-values-update-to-new-pages-one-row", ["UPDATE M SET N = String(1500, 'u') WHERE Id = 1"] },
        { "long-values-update-to-new-pages-two-rows", ["UPDATE M SET N = String(1500, 'u') WHERE Id < 3"] },
        { "long-values-update-to-new-pages-three-rows", ["UPDATE M SET N = String(1500, 'u') WHERE Id < 4"] },
        { "long-values-insert-select-to-new-pages", ["INSERT INTO M (Id, F, N) SELECT Id + 100, 'f', String(1500, 'u') FROM M WHERE Id <= 3"] },
        { "transaction-long-values-update-to-new-pages", ["begin", "UPDATE M SET N = String(1500, 'u') WHERE Id < 4", "commit"] },
        { "transaction-update-rows-moved", ["begin", "UPDATE R SET F = String(255, 'y')", "commit"] },
        { "long-values-delete-range", ["DELETE FROM M WHERE Id > 20"] },
        { "long-values-insert-select", ["INSERT INTO M (Id, F, N) SELECT Id + 100, 'f', N FROM M WHERE Id <= 30"] },
        { "transaction-updates-of-one-page-twice", ["begin", "UPDATE W SET F = 'c' WHERE Id = 40", "UPDATE W SET F = 'a' WHERE Id = 1", "UPDATE W SET F = 'd' WHERE Id = 39", "commit"] },
        { "transaction-insert-then-delete-same-page", ["begin", "INSERT INTO P (Id, V) VALUES (80, 'x')", "DELETE FROM P WHERE Id = 6", "UPDATE W SET F = 'c' WHERE Id = 40", "commit"] },
        { "transaction-insert-then-update-same-page", ["begin", "INSERT INTO P (Id, V) VALUES (81, 'x')", "UPDATE P SET V = 'u' WHERE Id = 1", "commit"] },
        { "two-statements", ["UPDATE T SET A = 'one' WHERE Id = 5", "UPDATE T SET A = 'two' WHERE Id = 6"] },
        { "insert-select-autonumber", ["INSERT INTO T (G, A) SELECT Id, 'x' FROM P"] },
        { "insert-memo-chain", ["INSERT INTO T (G, A, N) VALUES (1, 'c', String(7000, 'c'))"] },
        { "insert-select-memo-chain", ["INSERT INTO T (G, A, N) SELECT Id, 'x', String(7000, 'c') FROM P WHERE Id < 3"] },
        { "update-memo-to-inline", ["UPDATE T SET N = 'short' WHERE Id = 5"] },
        { "update-memo-from-packed", ["UPDATE M SET N = String(7000, 'm') WHERE Id = 20"] },
        { "update-memo-two-rows", ["UPDATE T SET N = String(7000, 'm') WHERE Id = 5 OR Id = 6"] },
        { "delete-memo-two-rows", ["DELETE FROM T WHERE Id = 7 OR Id = 8"] },
        { "select-subquery", ["SELECT * FROM W WHERE Id IN (SELECT Pid FROM C)"] },
        { "select-join-subquery", ["SELECT W.Id FROM W INNER JOIN P ON W.Id = P.Id WHERE W.Id IN (SELECT Pid FROM C)"] },
        { "update-join-three-tables", ["UPDATE (P INNER JOIN C ON P.Id = C.Pid) INNER JOIN W ON W.Id = P.Id SET W.F = 'j', P.V = 'j', C.Pid = C.Pid"] },
        { "transaction-delete-all", ["begin", "DELETE FROM C", "commit"] },
        { "transaction-insert-then-delete-all", ["begin", "INSERT INTO C (Id, Pid) VALUES (12, 2)", "DELETE FROM C", "commit"] },
        // The id named moves the AutoNumber on, and the row is refused at another index. One at or below the counter
        // sets ACE's counter to it (KB 884185), which LibRed does not copy, by design (RowInserter.CounterAfter): ACE
        // then writes the definition page for a counter LibRed has not moved (locking.md §11.3).
        { "insert-refused-duplicate", ["CREATE UNIQUE INDEX UxA ON T (A)", "INSERT INTO T (Id, G, A) VALUES (60, 1, 'row5')"] },
        { "insert-named-autonumber", ["INSERT INTO T (Id, G, A) VALUES (50, 1, 'n')"] },
        { "transaction-insert-named-autonumber", ["begin", "INSERT INTO T (Id, G, A) VALUES (50, 1, 'n')", "commit"] },
        { "transaction-insert-named-autonumber-rollback", ["begin", "INSERT INTO T (Id, G, A) VALUES (50, 1, 'n')", "rollback"] },
        { "transaction-insert-refused-duplicate", ["CREATE UNIQUE INDEX UxA ON T (A)", "begin", "INSERT INTO T (Id, G, A) VALUES (60, 1, 'row5')", "commit"] },
        { "transaction-delete-refused-then-commit",["INSERT INTO C (Id, Pid) VALUES (12, 5)", "begin", "DELETE FROM P WHERE Id > 3", "commit"] },
        { "update-join-two-tables-set-reversed", ["UPDATE P INNER JOIN C ON P.Id = C.Pid SET C.Pid = C.Pid, P.V = 'j'"] },
        { "update-join-two-tables-from-reversed", ["UPDATE C INNER JOIN P ON P.Id = C.Pid SET P.V = 'j', C.Pid = C.Pid"] },
        { "update-join-three-tables-set-in-from-order", ["UPDATE (P INNER JOIN C ON P.Id = C.Pid) INNER JOIN W ON W.Id = P.Id SET P.V = 'j', C.Pid = C.Pid, W.F = 'j'"] },
        { "update-join-three-tables-set-rotated", ["UPDATE (P INNER JOIN C ON P.Id = C.Pid) INNER JOIN W ON W.Id = P.Id SET C.Pid = C.Pid, W.F = 'j', P.V = 'j'"] },
        { "update-join-one-of-two", ["UPDATE P INNER JOIN C ON P.Id = C.Pid SET P.V = 'j'"] },
        { "long-values-update-one-row-shorter", ["UPDATE M SET N = String(290, 'u') WHERE Id = 20"] },
        { "long-values-update-one-row-same-length", ["UPDATE M SET N = String(300, 'u') WHERE Id = 20"] },
        { "delete-subquery", ["DELETE FROM W WHERE Id IN (SELECT Id FROM P)"] },
        { "insert-select-subquery", ["INSERT INTO P (Id, V) SELECT Id + 500, 'q' FROM W WHERE Id IN (SELECT Pid FROM C)"] },
        { "delete-two-parents", ["DELETE FROM P WHERE Id >= 5"] },
        { "delete-refused-parent", ["DELETE FROM P WHERE Id = 1"] },
        { "delete-cascade", ["DELETE FROM K WHERE Id = 1"] },
        { "delete-cascade-rows", ["DELETE FROM K WHERE Id < 3"] },
        { "delete-cascade-two-children", ["DELETE FROM K WHERE Id = 4"] },
        { "transaction-delete-cascade-two-children", ["begin", "DELETE FROM K WHERE Id = 4", "commit"] },
        { "delete-set-null", ["DELETE FROM K WHERE Id = 3"] },
        { "update-cascade", ["UPDATE K SET Id = Id + 100 WHERE Id = 1"] },
        { "update-cascade-rows", ["UPDATE K SET Id = Id + 100 WHERE Id < 3"] },
        { "update-join-two-tables", ["UPDATE P INNER JOIN C ON P.Id = C.Pid SET P.V = 'j', C.Pid = C.Pid"] },
        { "update-refused-key", ["UPDATE C SET Pid = 999 WHERE Id = 11"] },
        { "insert-refused-key", ["INSERT INTO C (Id, Pid) VALUES (13, 999)"] },
        { "insert-two-keys", ["INSERT INTO B (Id, Pid, Kid) VALUES (1, 2, 4)"] },
        { "insert-select-join", ["INSERT INTO P (Id, V) SELECT C.Id + 300, 'j' FROM C INNER JOIN W ON C.Id = W.Id"] },
        { "transaction-delete-cascade", ["begin", "DELETE FROM K WHERE Id = 1", "commit"] },
        { "transaction-update-cascade", ["begin", "UPDATE K SET Id = Id + 100 WHERE Id = 1", "commit"] },
        { "transaction-update-memo", ["begin", "UPDATE T SET N = String(7000, 'm') WHERE Id = 5", "commit"] },
        { "transaction-refused-then-commit", ["begin", "INSERT INTO P (Id, V) VALUES (90, 'x')", "INSERT INTO C (Id, Pid) VALUES (13, 999)", "commit"] },
        { "update-long-value-alone-on-its-page", ["INSERT INTO T (G, A, N) VALUES (1, 'a', String(1500, 'k'))", "INSERT INTO T (G, A, N) VALUES (1, 'b', String(1500, 'j'))", "UPDATE T SET N = String(1400, 'u') WHERE A = 'a'"] },
        { "update-long-value-alone-on-its-page-to-short", ["INSERT INTO T (G, A, N) VALUES (1, 'a', String(1500, 'k'))", "INSERT INTO T (G, A, N) VALUES (1, 'b', String(1500, 'j'))", "UPDATE T SET N = String(100, 'u') WHERE A = 'b'"] },
        { "transaction-delete-parent-of-one",["begin", "DELETE FROM A1 WHERE Id = 1", "commit"] },
        { "transaction-delete-parent-of-three", ["begin", "DELETE FROM A3 WHERE Id = 1", "commit"] },
        { "transaction-delete-parent-of-five", ["begin", "DELETE FROM A5 WHERE Id = 1", "commit"] },
        { "transaction-delete-parent-of-five-twice", ["begin", "DELETE FROM A5 WHERE Id = 1", "DELETE FROM A5 WHERE Id = 2", "commit"] },
        { "transaction-delete-two-parents", ["begin", "DELETE FROM A3 WHERE Id = 1", "DELETE FROM A5 WHERE Id = 1", "commit"] },
        { "transaction-delete-parent-of-one-child-alone", ["begin", "DELETE FROM D1 WHERE Id = 1", "commit"] },
        { "transaction-delete-parent-of-three-children-alone", ["begin", "DELETE FROM D3 WHERE Id = 1", "commit"] },
        { "transaction-insert-select-then-delete-parent", ["begin", "INSERT INTO P (Id, V) SELECT Id + 200, 'w' FROM W WHERE Id < 3", "DELETE FROM D3 WHERE Id = 1", "commit"] },
        { "transaction-insert-child-of-three",["begin", "INSERT INTO AX (Id, P1, P3, P5) VALUES (1, 1, 1, 1)", "commit"] },
        { "transaction-update-parent-of-five", ["begin", "UPDATE A5 SET Id = 9 WHERE Id = 1", "commit"] },
    };

    [Theory]
    [MemberData(nameof(Scenarios))]
    public void LibRed_makes_ACEs_lock_and_write_calls_in_ACEs_order(string name, string[] steps)
    {
        Assert.SkipUnless(Environment.Is64BitProcess, "The recorder's filters are x64 code.");
        if (steps.Any(step => step.Contains("BIGINT", StringComparison.Ordinal)))
            Assert.SkipUnless(AceTestDatabase.SupportsColumnType(Northwind, "BIGINT"), AceTestDatabase.UnsupportedColumnTypeReason("BIGINT"));
        string origin = TemporaryDatabase.CopyPath(Northwind, "lockorder-origin-");
        string ace = "", libred = "";
        try
        {
            using (OleDbConnection setup = AceTestDatabase.Open(origin))
                foreach (string statement in Rows) Execute(setup, null, statement);
            ace = TemporaryDatabase.CopyPath(origin, "lockorder-ace-");
            libred = TemporaryDatabase.CopyPath(origin, "lockorder-libred-");

            List<string> aces = WithoutTheFirstOfTwoOpens(Record(name, "ace", ace, steps, () => AceTestDatabase.Open(ace)));
            List<string> ours = Record(name, "libred", libred, steps, () =>
            {
                // LibRed's opens are .NET's, which pass no import table: the recorder is told whose they are.
                AceCallTrace.WatchOpensOfThisThread(true);
                try
                {
                    var connection = new LibRedConnection($"Data Source={libred}");
                    connection.Open();
                    return connection;
                }
                finally { AceCallTrace.WatchOpensOfThisThread(false); }
            });

            // An UPDATE through a join closes its tables in its plan's order (locking.md §8.9), which is ACE's
            // optimiser's choice and not LibRed's to copy, by its owner's decision (2026-12-20): the tables each
            // closes as a statement ends are compared as a set.
            // A COMMIT closes its transaction's tables in the order of ACE's own table handles (locking.md §8.9), which
            // LibRed keeps no copy of, by its owner's decision (2026-12-20): the tables a COMMIT closes are compared
            // as a set too.
            string? only = name.StartsWith("update-join", StringComparison.Ordinal) ? null : "--- commit";
            if (only is null || steps.Contains("commit"))
            {
                aces = TablesClosedInAnyOrder(aces, only);
                ours = TablesClosedInAnyOrder(ours, only);
            }

            output.WriteLine($"SCENARIO {name}");
            for (int i = 0; i < Math.Max(aces.Count, ours.Count); i++)
            {
                string a = i < aces.Count ? aces[i] : "", b = i < ours.Count ? ours[i] : "";
                output.WriteLine($"{(a == b ? " " : "!")} {a,-44} {b}");
            }
            Assert.Equal(aces, ours);
        }
        finally
        {
            TemporaryDatabase.Delete(origin);
            if (ace.Length > 0) TemporaryDatabase.Delete(ace);
            if (libred.Length > 0) TemporaryDatabase.Delete(libred);
        }
    }

    /// <summary>Runs <paramref name="steps"/> on the database at <paramref name="path"/> through one connection, alone
    /// on the file, and returns its calls on the database and its lock file in the order they were made, a line each,
    /// with a line for the beginning of each step.</summary>
    private static List<string> Record(string scenario, string engine, string path, string[] steps, Func<DbConnection> open)
    {
        // The trace is kept beside the temporary files, for jetlocktrace to decode.
        string traces = Path.Combine(Path.GetTempPath(), "libred-lockorder");
        Directory.CreateDirectory(traces);
        AceCallTrace.Only = Path.GetFileNameWithoutExtension(path);
        AceCallTrace.Start(Path.Combine(traces, $"{scenario}.{engine}.csv"));
        AceCallTrace.HookLoadedModules();
        try
        {
            void Step(string label, Action action)
            {
                AceCallTrace.Marker($"{path}.mark.{label}");
                try { action(); }
                catch (Exception e) when (e is DbException or InvalidOperationException)
                {
                    AceCallTrace.Marker($"{path}.mark.failed: {e.Message}");
                }
                // What the step left waiting is written, and its locks let go, inside the step's own lines.
                Thread.Sleep(BetweenSteps);
            }

            DbConnection? connection = null;
            DbTransaction? transaction = null;
            Step("open", () => connection = open());
            foreach (string step in steps)
            {
                switch (step)
                {
                    case "begin": Step(step, () => transaction = connection!.BeginTransaction()); break;
                    case "commit": Step(step, () => { transaction!.Commit(); transaction = null; }); break;
                    case "rollback": Step(step, () => { transaction!.Rollback(); transaction = null; }); break;
                    default: Step(step.Split(' ')[0], () => Execute(connection!, transaction, step)); break;
                }
            }
            Step("close", () => connection!.Dispose());
        }
        finally
        {
            AceCallTrace.Unhook();
        }

        return [.. AceCallTrace.Flush().Select(row => Line(row, path)).OfType<string>()];
    }

    private static void Execute(DbConnection connection, DbTransaction? transaction, string sql)
    {
        using DbCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        if (!sql.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
        {
            command.ExecuteNonQuery();
            return;
        }

        // Every row and every column, as a reader that is read to its end and closed.
        using DbDataReader reader = command.ExecuteReader();
        var values = new object[reader.FieldCount];
        while (reader.Read()) reader.GetValues(values);
    }

    /// <summary>One recorded call as the line it is compared by, or null for a call that is not compared: a read, an
    /// open or a close (ACE's are recorded at the file API and LibRed's at the system call, whose values differ), and
    /// any call on another file.</summary>
    private static string? Line(AceCallTrace.Row row, string database)
    {
        if (row.Detail == "Marker")
        {
            // A step that failed is compared as failed: the engines' words for it are in the trace, and are not the
            // locking's.
            string label = row.Path[(row.Path.IndexOf(".mark.", StringComparison.Ordinal) + 6)..];
            return $"--- {(label.StartsWith("failed:", StringComparison.Ordinal) ? "failed" : label)}";
        }
        bool lockFile = row.Path.EndsWith(JetLockFile.AceExtension, StringComparison.OrdinalIgnoreCase);
        if (!lockFile && !row.Path.Equals(database, StringComparison.OrdinalIgnoreCase)) return null;

        long offset = Number(row.Detail, "Offset: "), length = Number(row.Detail, "Length: ");
        string result = row.Result == "SUCCESS" ? "" : $"  {row.Result}";
        switch (row.Operation)
        {
            case "LockFile" or "UnlockFileSingle":
                JetLockAddress at = JetLockLayout.Decode(offset, length);
                string where = at.Region == JetLockRegion.User
                    ? $"users group {at.Window} byte {at.ByteInWindow}"
                    : $"{at.Region} page {at.Window} byte {at.ByteInWindow}";
                return $"{(row.Operation == "LockFile" ? "lock  " : "unlock")} {where} +{length}{result}";
            case "WriteFile" when lockFile:
                return $"write  record at {offset} +{length}{result}";
            case "WriteFile":
                // A commit slot's write is compared by what it writes: 00 00 before a batch, the count after it.
                int data = row.Detail.IndexOf("Data: ", StringComparison.Ordinal);
                string slot = length == 2 && data >= 0 ? $" = {row.Detail.Substring(data + 6, 4)}" : "";
                return $"write  page {offset / 4096} at {offset % 4096} +{length}{slot}{result}";
            default:
                return null;
        }
    }

    private static long Number(string detail, string field)
    {
        int start = detail.IndexOf(field, StringComparison.Ordinal);
        if (start < 0) return 0;
        start += field.Length;
        // A number is written with thousands separators, whose comma is followed by a digit and no space.
        int end = detail.IndexOf(", ", start, StringComparison.Ordinal);
        return long.Parse(detail.AsSpan(start, (end < 0 ? detail.Length : end) - start), NumberStyles.AllowThousands, CultureInfo.InvariantCulture);
    }

    /// <summary>The lines with each run of table unlocks — the table-read and table-write bytes let go one after
    /// another as a statement closes its tables — put in one order, so that two records agree on a run when they
    /// let go of the same bytes. With <paramref name="step"/>, only the runs of the steps so marked.</summary>
    private static List<string> TablesClosedInAnyOrder(List<string> lines, string? step)
    {
        static bool Closes(string line) =>
            line.StartsWith($"unlock {JetLockRegion.TableRead} ", StringComparison.Ordinal)
            || line.StartsWith($"unlock {JetLockRegion.TableWrite} ", StringComparison.Ordinal);

        var ordered = new List<string>(lines);
        bool inStep = step is null;
        for (int i = 0; i < ordered.Count; i++)
        {
            if (step is not null && ordered[i].StartsWith("--- ", StringComparison.Ordinal))
                inStep = ordered[i].StartsWith(step, StringComparison.Ordinal);
            int end = i;
            while (end < ordered.Count && Closes(ordered[end])) end++;
            if (inStep && end - i > 1) ordered.Sort(i, end - i, StringComparer.Ordinal);
            i = Math.Max(i, end - 1);
        }
        return ordered;
    }

    /// <summary>ACE's lines without the first of the two opens it makes of the tables a SELECT, UPDATE or DELETE reads
    /// (locking.md §6.1): each table's read byte taken, then each let go, right before they are taken again — nothing
    /// but those tables' read bytes between (measured, one table and two). LibRed opens a table once, by its owner's
    /// decision.</summary>
    private static List<string> WithoutTheFirstOfTwoOpens(List<string> lines)
    {
        static bool ReadByte(string line) =>
            line.EndsWith(" +1", StringComparison.Ordinal)
            && (line.StartsWith($"lock   {JetLockRegion.TableRead} ", StringComparison.Ordinal)
                || line.StartsWith($"unlock {JetLockRegion.TableRead} ", StringComparison.Ordinal));

        var dropped = new HashSet<int>();
        for (int i = 0; i < lines.Count; i++)
        {
            if (dropped.Contains(i) || !ReadByte(lines[i]) || !lines[i].StartsWith("lock", StringComparison.Ordinal)) continue;
            string letGo = "unlock" + lines[i][6..];
            int unlocked = -1;
            for (int k = i + 1; k < lines.Count && ReadByte(lines[k]); k++)
            {
                if (dropped.Contains(k)) continue;
                if (unlocked < 0 && lines[k] == letGo) unlocked = k;
                else if (unlocked >= 0 && lines[k] == lines[i])
                {
                    dropped.Add(i);
                    dropped.Add(unlocked);
                    break;
                }
            }
        }
        return [.. lines.Where((_, i) => !dropped.Contains(i))];
    }
}
