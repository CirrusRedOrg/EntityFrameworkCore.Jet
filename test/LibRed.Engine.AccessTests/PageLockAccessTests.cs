using System.Data.OleDb;
using System.Diagnostics;
using LibRed.Core.Tests;
using LibRed.IO;
using Xunit;

namespace LibRed.Engine.Tests;

// LibRed and ACE writing one file at once through ACE's page locks (docs/format/locking.md §4, §6, §8): each is refused
// a page the other holds, with ACE's 3218 once the retries are spent, and goes ahead once the other lets go — on top of
// the other's change, never over it. ACE runs on the test's own thread throughout: its objects are created and used on
// one thread, and one connection per test, since ACE is unstable under connection churn.
[Collection(AceCollection.Name)]
public class PageLockAccessTests
{
    private const string CurrentlyLocked = "Could not update; currently locked.";

    // How often each side runs one statement again on a 3218 before the test gives up on it.
    private const int MaxAttempts = 10;

    private static string Northwind => Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb");

    [Fact]
    public void A_page_ACE_holds_in_a_transaction_refuses_LibReds_UPDATE_until_ACE_commits()
    {
        string path = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        try
        {
            using JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default);
            var engine = new QueryEngine(database);
            CreateRows(engine, 2);

            using OleDbConnection ace = AceTestDatabase.Open(path);
            using (OleDbTransaction transaction = ace.BeginTransaction())
            {
                Exec(ace, "UPDATE T SET A = 'ace' WHERE Id = 2", transaction);

                var wait = Stopwatch.StartNew();
                var refused = Assert.Throws<InvalidOperationException>(
                    () => engine.ExecuteNonQuery("UPDATE T SET A = 'libred' WHERE Id = 1"));
                wait.Stop();
                Assert.Equal(CurrentlyLocked, refused.Message);
                Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);

                transaction.Commit();
            }

            Assert.Equal(1, engine.ExecuteNonQuery("UPDATE T SET A = 'libred' WHERE Id = 1"));
            Assert.Equal(["libred", "ace"], Values(engine, 2));
            Assert.True(TestDatabases.WaitUntil(TestDatabases.AceSees, () => Value(ace, 1) == "libred"), "ACE did not read LibRed's update.");
            Assert.Equal("ace", Value(ace, 2));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void A_page_LibRed_holds_in_a_transaction_refuses_ACEs_UPDATE_with_3218_until_LibRed_commits()
    {
        string path = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        try
        {
            using JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default);
            var engine = new QueryEngine(database);
            CreateRows(engine, 2);

            using OleDbConnection ace = AceTestDatabase.Open(path);
            engine.ExecuteNonQuery("BEGIN TRANSACTION");
            engine.ExecuteNonQuery("UPDATE T SET A = 'libred' WHERE Id = 1");

            var refused = Assert.Throws<OleDbException>(() => Exec(ace, "UPDATE T SET A = 'ace' WHERE Id = 2"));
            Assert.Equal("3218", refused.Errors[0].SQLState);
            Assert.Contains(CurrentlyLocked, refused.Message, StringComparison.Ordinal);

            engine.ExecuteNonQuery("COMMIT");
            Exec(ace, "UPDATE T SET A = 'ace' WHERE Id = 2");

            Assert.Equal("libred", Value(ace, 1));
            Assert.Equal("ace", Value(ace, 2));
            Assert.True(TestDatabases.WaitUntil(TestDatabases.AceSees, () => Values(engine, 2).SequenceEqual(["libred", "ace"])),
                "LibRed did not read ACE's update.");
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A row set to the values it holds is locked as one that changes (measured: ACE's UPDATE … SET V = V locks the row's
    // data page and holds it to COMMIT): each engine's, in a transaction, refuses the other's UPDATE of another row on
    // the page with 3218 until it commits.
    [Fact]
    public void A_row_set_to_its_own_values_in_a_transaction_refuses_the_other_engines_UPDATE_of_its_page_until_COMMIT()
    {
        string path = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        try
        {
            using JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default);
            var engine = new QueryEngine(database);
            CreateRows(engine, 2);
            using OleDbConnection ace = AceTestDatabase.Open(path);

            engine.ExecuteNonQuery("BEGIN TRANSACTION");
            Assert.Equal(1, engine.ExecuteNonQuery("UPDATE T SET A = A WHERE Id = 1"));
            var aceRefused = Assert.Throws<OleDbException>(() => Exec(ace, "UPDATE T SET A = 'ace' WHERE Id = 2"));
            Assert.Equal("3218", aceRefused.Errors[0].SQLState);
            engine.ExecuteNonQuery("COMMIT");
            Exec(ace, "UPDATE T SET A = 'ace' WHERE Id = 2");
            Thread.Sleep(1000);   // ACE's deferred write of that, and its lock, are gone

            using (OleDbTransaction transaction = ace.BeginTransaction())
            {
                Exec(ace, "UPDATE T SET A = A WHERE Id = 2", transaction);
                var wait = Stopwatch.StartNew();
                var refused = Assert.Throws<InvalidOperationException>(
                    () => engine.ExecuteNonQuery("UPDATE T SET A = 'libred' WHERE Id = 1"));
                wait.Stop();
                Assert.Equal(CurrentlyLocked, refused.Message);
                Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);
                transaction.Commit();
            }
            Assert.Equal(1, engine.ExecuteNonQuery("UPDATE T SET A = 'libred' WHERE Id = 1"));
            Assert.Equal(["libred", "ace"], Values(engine, 2));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void LibReds_UPDATE_right_after_ACEs_waits_for_ACEs_deferred_write_and_loses_neither()
    {
        string path = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        try
        {
            using JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default);
            var engine = new QueryEngine(database);
            CreateRows(engine, 2);

            using OleDbConnection ace = AceTestDatabase.Open(path);
            Assert.Equal("row1", Value(ace, 1));   // ACE has the page
            Exec(ace, "UPDATE T SET A = 'ace' WHERE Id = 2");   // returns; the write goes out about 500 ms later
            Assert.Equal(1, engine.ExecuteNonQuery("UPDATE T SET A = 'libred' WHERE Id = 1"));

            Assert.Equal(["libred", "ace"], Values(engine, 2));
            Assert.True(TestDatabases.WaitUntil(TestDatabases.AceSees, () => Value(ace, 1) == "libred"), "ACE did not read LibRed's update.");
            Assert.Equal("ace", Value(ace, 2));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // The other way round: LibRed's UPDATE on its own returns with its page unwritten and locked, as ACE's does, and
    // writes it about 500 ms later; ACE's UPDATE of another row of the page, made at once, waits that out inside its
    // retries and goes ahead on top of it, as it does beside another ACE user (measured: two ACE connections writing in
    // turn with no transaction wait for each other's deferred write, about 540 ms).
    [Fact]
    public void ACEs_UPDATE_right_after_LibReds_waits_for_LibReds_deferred_write_and_loses_neither()
    {
        string path = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        try
        {
            using JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default);
            var engine = new QueryEngine(database);
            CreateRows(engine, 2);

            using OleDbConnection ace = AceTestDatabase.Open(path);
            Assert.Equal("row2", Value(ace, 2));   // ACE has the page
            int user = database.Channel.UserNumber!.Value, slot = TestDatabases.CommitSlot(path, user);
            Assert.Equal(1, engine.ExecuteNonQuery("UPDATE T SET A = 'libred' WHERE Id = 1"));
            Assert.False(TestDatabases.NoPageIsLocked(path));   // LibRed's page waits, locked
            Assert.Equal(slot, TestDatabases.CommitSlot(path, user));
            var wait = Stopwatch.StartNew();
            Exec(ace, "UPDATE T SET A = 'ace' WHERE Id = 2");
            wait.Stop();
            TestContext.Current.TestOutputHelper?.WriteLine($"ACE's UPDATE took {wait.ElapsedMilliseconds} ms.");
            Assert.InRange(wait.ElapsedMilliseconds, 200, 1900);
            Assert.Equal(slot + 1, TestDatabases.CommitSlot(path, user));   // LibRed's batch is in the file

            Assert.True(TestDatabases.WaitUntil(TestDatabases.AceSees, () => Values(engine, 2).SequenceEqual(["libred", "ace"])),
                $"LibRed reads: {string.Join(", ", Values(engine, 2))}");
            Assert.True(TestDatabases.WaitUntil(TestDatabases.AceSees, () => Value(ace, 1) == "libred"), "ACE did not read LibRed's update.");
            Assert.Equal("ace", Value(ace, 2));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void ACE_and_LibRed_updating_one_table_in_turn_and_then_at_once_lose_no_update()
    {
        const int rows = 50, half = rows / 2, alternating = 10;
        string path = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        try
        {
            int libRedRetries = 0, aceRetries = 0;
            using (JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default))
            {
                var engine = new QueryEngine(database);
                CreateRows(engine, rows);

                using OleDbConnection ace = AceTestDatabase.Open(path);
                var clock = Stopwatch.StartNew();
                var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
                string Log() => string.Join(Environment.NewLine, log);
                void AceUpdate(int id)
                {
                    for (int attempt = 1; ; attempt++)
                    {
                        try
                        {
                            Exec(ace, $"UPDATE T SET A = 'ace{id}' WHERE Id = {id}");
                            log.Enqueue($"{clock.ElapsedMilliseconds,6} ace    {id} ok");
                            return;
                        }
                        catch (OleDbException e) when (e.Errors[0].SQLState == "3218" && attempt < MaxAttempts)
                        {
                            log.Enqueue($"{clock.ElapsedMilliseconds,6} ace    {id} 3218");
                            aceRetries++;
                        }
                    }
                }
                void LibRedUpdate(int id)
                {
                    for (int attempt = 1; ; attempt++)
                    {
                        try
                        {
                            Assert.Equal(1, engine.ExecuteNonQuery($"UPDATE T SET A = 'libred{id}' WHERE Id = {id}"));
                            log.Enqueue($"{clock.ElapsedMilliseconds,6} libred {id} ok");
                            return;
                        }
                        catch (InvalidOperationException e) when (e.Message == CurrentlyLocked && attempt < MaxAttempts)
                        {
                            log.Enqueue($"{clock.ElapsedMilliseconds,6} libred {id} {e.GetType().Name}");
                            libRedRetries++;
                        }
                    }
                }

                // In turn: ACE row 1, LibRed row 26, ACE row 2, ... Each ACE update is followed by an ACE read: an ACE
                // UPDATE that starts right after another user's commit keeps its page and its write until ACE's next
                // statement (measured, locking.md §8.2), and on this one thread LibRed waiting for it would be waiting
                // for itself.
                try
                {
                    for (int i = 1; i <= alternating; i++)
                    {
                        AceUpdate(i);
                        Assert.Equal($"ace{i}", Value(ace, i));
                        LibRedUpdate(half + i);
                    }
                }
                catch (Exception e) when (e is OleDbException or InvalidOperationException)
                {
                    Assert.Fail($"In turn: {e.Message}{Environment.NewLine}{Log()}");
                }

                // At once: LibRed on a thread of its own, ACE on this one.
                Exception? libRedFailure = null;
                var libRed = new Thread(() =>
                {
                    try
                    {
                        for (int i = alternating + 1; i <= half; i++) LibRedUpdate(half + i);
                    }
                    catch (Exception e) { libRedFailure = e; }
                });
                libRed.Start();
                Exception? aceFailure = null;
                try
                {
                    for (int i = alternating + 1; i <= half; i++) AceUpdate(i);
                    // ACE's last write goes out with its next statement (see above), which LibRed may be waiting for.
                    Assert.Equal($"ace{half}", Value(ace, half));
                }
                catch (Exception e) { aceFailure = e; }
                libRed.Join();
                TestContext.Current.TestOutputHelper?.WriteLine(Log());
                Assert.True(aceFailure is null && libRedFailure is null,
                    $"ACE: {aceFailure?.Message}{Environment.NewLine}LibRed: {libRedFailure?.Message}{Environment.NewLine}{Log()}");

                string[] expected = [.. Enumerable.Range(1, half).Select(i => $"ace{i}"),
                    .. Enumerable.Range(half + 1, half).Select(i => $"libred{i}")];
                Assert.True(TestDatabases.WaitUntil(TestDatabases.AceSees, () => Values(engine, rows).SequenceEqual(expected)),
                    $"LibRed reads: {string.Join(", ", Values(engine, rows))}");
                Assert.True(TestDatabases.WaitUntil(TestDatabases.AceSees, () => AceValues(ace, rows).SequenceEqual(expected)),
                    $"ACE reads: {string.Join(", ", AceValues(ace, rows))}");
            }

            // The file both wrote, read by each afresh.
            string[] all = [.. Enumerable.Range(1, half).Select(i => $"ace{i}"),
                .. Enumerable.Range(half + 1, half).Select(i => $"libred{i}")];
            using (OleDbConnection ace = AceTestDatabase.Open(path))
                Assert.Equal(all, AceValues(ace, rows));
            using (JetDatabase reopened = JetDatabase.Open(path, JetOpenMode.Default))
            {
                Assert.Equal(all, Values(new QueryEngine(reopened), rows));
                TestDatabases.AssertPageOwnership(reopened);
            }
            TestContext.Current.TestOutputHelper?.WriteLine($"Retries on 3218: LibRed {libRedRetries}, ACE {aceRetries}.");
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // ACE and LibRed each insert, update and delete rows of their own in one table and its child table at once, on their
    // own or in transactions, the rows of both on the same data pages and in the same indexes. What is refused a lock is
    // run again; nothing else may fail, and the file must then hold exactly the rows each engine left, read by both. They
    // read meanwhile too: LibRed every row of the other's whole, as it was committed at some time.
    //
    // A refused statement is run again after a pause of varying length: two that each hold a page the other needs refuse
    // each other a round at a time, and after one fixed pause can stay in step and do so round after round (measured,
    // locking.md §4.1).
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    public void ACE_and_LibRed_inserting_updating_and_deleting_rows_of_one_table_at_once_leave_each_its_rows(int seed, bool transactions)
    {
        string path = TemporaryDatabase.CopyPath(Northwind, "libred-mixedload-");
        try
        {
            LoadState aceLeft = new(), libRedLeft = new();
            var done = new System.Collections.Concurrent.ConcurrentQueue<string>();   // whose group was done, in turn
            var written = new System.Collections.Concurrent.ConcurrentDictionary<LoadRow, bool>();   // every row as committed
            var errors = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
            var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();
            int Turns() => done.Zip(done.Skip(1)).Count(pair => pair.First != pair.Second);
            string Report() => $"Seed {seed}, {Turns()} turns{Environment.NewLine}"
                + string.Join(Environment.NewLine, errors.OrderBy(e => e.Key).Select(e => $"  {e.Value,5} x {e.Key}"))
                + Environment.NewLine + string.Join(Environment.NewLine, failures);

            using (JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default))
            {
                var engine = new QueryEngine(database);
                engine.ExecuteNonQuery("CREATE TABLE S (Id LONG CONSTRAINT pkS PRIMARY KEY, A COUNTER, K TEXT(40), N LONG, F TEXT(255), M MEMO)");
                engine.ExecuteNonQuery("CREATE UNIQUE INDEX ixA ON S (A)");
                engine.ExecuteNonQuery("CREATE INDEX ixK ON S (K)");
                engine.ExecuteNonQuery("CREATE INDEX ixN ON S (N)");
                engine.ExecuteNonQuery("CREATE TABLE C (Id LONG CONSTRAINT pkC PRIMARY KEY, SId LONG CONSTRAINT fkC REFERENCES S (Id))");
                TestDatabases.AwaitDeferredWrite(database);

                using OleDbConnection ace = AceTestDatabase.Open(path);
                string[] aceRefusals = ["3218", "3202", "3260", "3046", "3188", "3189", "3186", "3187", "3158", "3008", "3009", "3211", "3624"];
                var libRed = new Thread(() => libRedLeft = Load(seed, 0, "lib", transactions, sql => engine.ExecuteNonQuery(sql),
                    sql => LoadRows(engine, sql),
                    e => e is InvalidOperationException && e.Message.Contains("lock", StringComparison.Ordinal) ? e.Message : null,
                    written, done, errors, failures));
                libRed.Start();
                aceLeft = Load(seed + 1000, 1_000_000, "ace", transactions, sql =>
                    {
                        using OleDbCommand command = ace.CreateCommand();
                        command.CommandText = sql;
                        return command.ExecuteNonQuery();
                    },
                    sql => LoadRows(ace, sql),
                    e => e is OleDbException { Errors.Count: > 0 } o && aceRefusals.Contains(o.Errors[0].SQLState) ? o.Errors[0].SQLState : null,
                    written, done, errors, failures);
                libRed.Join();
                Scalar(ace, "SELECT COUNT(*) FROM S");   // ACE's last write goes out with its next statement
            }
            Assert.True(failures.IsEmpty, Report());
            Assert.True(Turns() >= 20, $"The two hardly ran at once.{Environment.NewLine}{Report()}");

            LoadRow[] expected = [.. aceLeft.Rows.Concat(libRedLeft.Rows).OrderBy(r => r.Key).Select(r => r.Value with { Id = r.Key })];
            (int, int)[] children = [.. aceLeft.Children.Concat(libRedLeft.Children).OrderBy(c => c.Key).Select(c => (c.Key, c.Value))];
            string[] orders = ["Id", "K, Id", "N, Id"];
            const string childRows = "SELECT C.Id, S.Id FROM C INNER JOIN S ON C.SId = S.Id ORDER BY C.Id";
            const string repeatedCounters = "SELECT COUNT(*) FROM (SELECT A FROM S GROUP BY A HAVING COUNT(*) > 1) AS R";
            using (OleDbConnection ace = AceTestDatabase.Open(path))
            {
                foreach (string order in orders)
                {
                    string? differ = Differences(expected, LoadRows(ace, $"SELECT Id, K, N, F, M FROM S ORDER BY {order}"));
                    Assert.True(differ is null, $"ACE by {order}: {differ}{Environment.NewLine}{Report()}");
                }
                foreach (LoadRow row in expected)
                    Assert.True(Convert.ToInt32(Scalar(ace, $"SELECT COUNT(*) FROM S WHERE K = '{row.K}' AND Id = {row.Id}")) == 1,
                        $"ACE finds no row {row.Id} by K.{Environment.NewLine}{Report()}");
                using OleDbCommand joined = ace.CreateCommand();
                joined.CommandText = childRows;
                using OleDbDataReader childReader = joined.ExecuteReader();
                var found = new List<(int, int)>();
                while (childReader.Read()) found.Add((childReader.GetInt32(0), childReader.GetInt32(1)));
                Assert.Equal(children, found);
                Assert.Equal(children.Length, Convert.ToInt32(Scalar(ace, "SELECT COUNT(*) FROM C")));
                Assert.Equal(0, Convert.ToInt32(Scalar(ace, repeatedCounters)));
            }
            using (JetDatabase reopened = JetDatabase.Open(path, JetOpenMode.Default))
            {
                var engine = new QueryEngine(reopened);
                foreach (string order in orders)
                {
                    string? differ = Differences(expected, LoadRows(engine, $"SELECT Id, K, N, F, M FROM S ORDER BY {order}"));
                    Assert.True(differ is null, $"LibRed by {order}: {differ}{Environment.NewLine}{Report()}");
                }
                foreach (LoadRow row in expected)
                {
                    Assert.True(engine.ExecuteQuery($"SELECT Id FROM S WHERE K = '{row.K}' AND Id = {row.Id}").Rows.Count() == 1,
                        $"LibRed finds no row {row.Id} by K.{Environment.NewLine}{Report()}");
                    Assert.True(engine.ExecuteQuery($"SELECT Id FROM S WHERE N = {row.N} AND Id = {row.Id}").Rows.Count() == 1,
                        $"LibRed finds no row {row.Id} by N.{Environment.NewLine}{Report()}");
                }
                Assert.Equal(children, engine.ExecuteQuery(childRows).Rows.Select(r => (Convert.ToInt32(r[0]), Convert.ToInt32(r[1]))));
                Assert.Equal(children.Length, Convert.ToInt32(engine.ExecuteQuery("SELECT COUNT(*) FROM C").Rows.Single()[0]));
                Assert.Equal(0, Convert.ToInt32(engine.ExecuteQuery(repeatedCounters).Rows.Single()[0]));
                TestDatabases.AssertPageOwnership(reopened);
            }
            TestContext.Current.TestOutputHelper?.WriteLine(Report());
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    private sealed record LoadRow(int Id, string K, int N, string? F, string? M);

    private static List<LoadRow> LoadRows(QueryEngine engine, string sql) =>
        [.. engine.ExecuteQuery(sql).Rows.Select(r =>
            new LoadRow(Convert.ToInt32(r[0]), (string)r[1]!, Convert.ToInt32(r[2]), (string?)r[3], (string?)r[4]))];

    private static List<LoadRow> LoadRows(OleDbConnection ace, string sql)
    {
        using OleDbCommand command = ace.CreateCommand();
        command.CommandText = sql;
        using OleDbDataReader reader = command.ExecuteReader();
        var read = new List<LoadRow>();
        while (reader.Read())
            read.Add(new(reader.GetInt32(0), reader.GetString(1), reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4)));
        return read;
    }

    // What the rows read differ from those expected in; null when in nothing.
    private static string? Differences(LoadRow[] expected, List<LoadRow> read)
    {
        string Ids(IEnumerable<int> ids) => string.Join(", ", ids.Take(20));
        var byId = read.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.ToArray());
        int[] missing = [.. expected.Where(e => !byId.ContainsKey(e.Id)).Select(e => e.Id)];
        int[] extra = [.. byId.Keys.Except(expected.Select(e => e.Id)).Order()];
        int[] twice = [.. byId.Where(g => g.Value.Length > 1).Select(g => g.Key).Order()];
        int[] different = [.. expected.Where(e => byId.TryGetValue(e.Id, out LoadRow[]? rows) && rows[0] != e).Select(e => e.Id)];
        return missing.Length + extra.Length + twice.Length + different.Length == 0 ? null
            : $"{read.Count} rows for {expected.Length}. Missing {missing.Length}: {Ids(missing)}. Not expected {extra.Length}: "
            + $"{Ids(extra)}. Twice {twice.Length}: {Ids(twice)}. Other values {different.Length}: {Ids(different)}.";
    }

    // What one engine's statements have left: its rows of S, and its rows of C with the row of S each refers to.
    private sealed class LoadState
    {
        public Dictionary<int, LoadRow> Rows { get; init; } = [];
        public Dictionary<int, int> Children { get; init; } = [];
        public LoadState Copy() => new() { Rows = new(Rows), Children = new(Children) };
    }

    // One engine's statements, on rows of its own chosen by the seed: each on its own, or up to five in a transaction, one
    // transaction in four rolled back. A statement refused a lock is run again, in a transaction by rolling it back and
    // running all of it again; the first that fails otherwise, or changes another number of rows, ends the load. After
    // each, and before a transaction's end, it reads: its own rows as it has left them, and of the other's, which it may
    // read as they were up to a poll ago, none that was never committed.
    private static LoadState Load(int seed, int firstId, string owner, bool transactions,
        Func<string, int> run, Func<string, List<LoadRow>> read, Func<Exception, string?> refusal,
        System.Collections.Concurrent.ConcurrentDictionary<LoadRow, bool> written, System.Collections.Concurrent.ConcurrentQueue<string> done,
        System.Collections.Concurrent.ConcurrentDictionary<string, int> errors, System.Collections.Concurrent.ConcurrentQueue<string> failures)
    {
        const int groups = 250, maxAttempts = 40;
        var state = new LoadState();
        var random = new Random(seed);
        var pause = new Random();   // not the seed's: the statements are the same whatever was refused
        string Letters(int length) => new([.. Enumerable.Range(0, length).Select(_ => (char)('a' + random.Next(26)))]);
        string? Filler() => random.Next(3) switch { 0 => null, 1 => Letters(100), _ => Letters(250) };
        string? Memo() => random.Next(4) switch { 0 => null, 1 => Letters(50), 2 => Letters(3000), _ => Letters(9000) };
        static string Text(string? value) => value is null ? "NULL" : $"'{value}'";

        // The next statement and the rows it changes, made to the state given: a parent's DELETE after its children's.
        int next = firstId;
        IEnumerable<(string Sql, int Rows)> Next(LoadState made)
        {
            int kind = made.Rows.Count < 5 ? 0 : random.Next(12);
            int id = kind < 4 ? ++next : made.Rows.Keys.Order().ElementAt(random.Next(made.Rows.Count));
            if (kind < 7)
            {
                var row = new LoadRow(0, owner + Letters(1 + random.Next(35)), random.Next(50), Filler(), Memo());
                made.Rows[id] = row;
                yield return (kind < 4
                    ? $"INSERT INTO S (Id, K, N, F, M) VALUES ({id}, '{row.K}', {row.N}, {Text(row.F)}, {Text(row.M)})"
                    : $"UPDATE S SET K = '{row.K}', N = {row.N}, F = {Text(row.F)}, M = {Text(row.M)} WHERE Id = {id}", 1);
            }
            else if (kind < 10)
            {
                made.Children.Add(++next, id);
                yield return ($"INSERT INTO C (Id, SId) VALUES ({next}, {id})", 1);
            }
            else
            {
                int[] children = [.. made.Children.Where(c => c.Value == id).Select(c => c.Key)];
                foreach (int child in children) made.Children.Remove(child);
                made.Rows.Remove(id);
                if (children.Length > 0) yield return ($"DELETE FROM C WHERE SId = {id}", children.Length);
                yield return ($"DELETE FROM S WHERE Id = {id}", 1);
            }
        }

        bool ace = owner == "ace";
        bool Own(int id) => id >= firstId && id < firstId + 1_000_000;
        void Read(LoadState left, string when)
        {
            int n = pause.Next(50);
            (string where, Func<LoadRow, bool> matches) = pause.Next(4) switch
            {
                0 => ("", _ => true),
                1 => ($" WHERE Id BETWEEN {firstId} AND {firstId + 999_999}", r => Own(r.Id)),
                2 => ($" WHERE N = {n}", r => r.N == n),
                _ => (" ORDER BY K", (Func<LoadRow, bool>)(_ => true)),
            };
            if (Rows(where) is not { } rows) return;
            LoadRow[] own = [.. left.Rows.Select(r => r.Value with { Id = r.Key }).Where(matches)];
            LoadRow[] ownRead = [.. rows.Where(r => Own(r.Id))];
            // A scan of ACE's can leave out a row of its own until its next poll (measured, two ACE connections).
            if (ace) own = [.. own.Where(o => ownRead.Any(r => r.Id == o.Id))];
            if (Differences(own, [.. ownRead]) is { } differ)
                failures.Enqueue($"{owner} {when}, its own rows{where}: {differ}");

            LoadRow[] others = [.. rows.Where(r => !Own(r.Id))];
            // ACE's provider gives a chained Memo it was refused once and then granted as the last Memo it read, of another
            // row (measured, ACE alone, locking.md §6.5). Asked again, the row must be as it was written.
            foreach (LoadRow odd in others.Where(r => !Written(r)))
                if (ace && Enumerable.Range(0, 3).Any(_ => Rows($" WHERE Id = {odd.Id}") is { } again && again.All(Written)))
                    Count("another row's Memo");
                else failures.Enqueue($"{owner} {when}, the other's row {odd.Id}{where}: never written so");
            if (others.DistinctBy(r => r.Id).Count() != others.Length)
                failures.Enqueue($"{owner} {when}, the other's rows{where}: one read twice");
        }

        // The rows, or null where the read is refused a lock or meets a row the other has deleted since the cache led to it
        // (3167, locking.md §9.3). Any other error is a failure — of ACE's, only when it comes three times running: its
        // provider leaves a chained Memo it was refused unavailable, with an error of its own (measured, locking.md §6.5).
        List<LoadRow>? Rows(string where)
        {
            for (int attempt = 1; ; attempt++)
                try
                {
                    List<LoadRow> rows = read("SELECT Id, K, N, F, M FROM S" + where);
                    Count("reads");
                    return rows;
                }
                catch (Exception e)
                {
                    string? refused = refusal(e) ?? (e.Message == "Record is deleted." ? "3167" : null);
                    Count($"reading: {refused ?? e.GetType().Name + ": " + e.Message}");
                    if (refused is not null) return null;
                    if (ace && attempt < 3) continue;
                    failures.Enqueue($"{owner}, reading{where}: {e.Message}{Environment.NewLine}{e.StackTrace}");
                    return null;
                }
        }

        // Whether the row is one the other has committed. ACE can return the Memo a row has now beside the columns it had
        // (measured, locking.md §9.3).
        bool Written(LoadRow row) => written.ContainsKey(row)
            || ace && written.Keys.Any(w => w with { M = row.M } == row) && written.Keys.Any(w => w.Id == row.Id && w.M == row.M);

        void Count(string what) => errors.AddOrUpdate($"{owner} {what}", 1, (_, n) => n + 1);

        for (int group = 0; group < groups && failures.IsEmpty; group++)
        {
            Thread.Sleep(pause.Next(0, 30));   // or one engine is done with its load while the other waits out one round
            LoadState made = state.Copy();
            (string Sql, int Rows)[] statements =
                [.. Enumerable.Range(0, transactions ? 1 + random.Next(5) : 1).SelectMany(_ => Next(made))];
            bool commit = !transactions || random.Next(4) != 0;
            // Before the commit: the other may read them as soon as they are in the file.
            if (commit) foreach ((int id, LoadRow row) in made.Rows) written[row with { Id = id }] = true;
            bool open = false;
            string sql = "";
            string Where(int attempt) => $"{owner} group {group}, attempt {attempt}, {(sql.Length <= 90 ? sql : sql[..90] + "…")}";
            for (int attempt = 1, at = 0; failures.IsEmpty; attempt++)
            {
                try
                {
                    if (transactions)
                    {
                        run(sql = "BEGIN TRANSACTION");
                        open = true;
                        at = 0;
                    }
                    for (; at < statements.Length && failures.IsEmpty; at++)
                    {
                        int affected = run(sql = statements[at].Sql);
                        if (affected != statements[at].Rows)
                            failures.Enqueue($"{Where(attempt)}: {affected} rows affected, not {statements[at].Rows}");
                    }
                    if (at < statements.Length) return state;   // the other has failed, and this group is not all done
                    if (transactions)
                    {
                        Read(made, $"group {group}, before its {(commit ? "COMMIT" : "ROLLBACK")}");
                        run(sql = commit ? "COMMIT" : "ROLLBACK");
                        open = false;
                    }
                    if (commit) state = made;
                    Read(state, $"after group {group}");
                    done.Enqueue(owner);
                    break;
                }
                catch (Exception e)
                {
                    // A COMMIT refused is no refusal to run again: what it left is not known.
                    string? refused = sql == "COMMIT" ? null : refusal(e);
                    Count(refused ?? e.GetType().Name + ": " + e.Message);
                    if (refused is null || attempt == maxAttempts)
                        failures.Enqueue($"{Where(attempt)}: {e.Message}{Environment.NewLine}{e.StackTrace}");
                    if (open)
                    {
                        open = false;
                        try { run("ROLLBACK"); }
                        catch (Exception r) { failures.Enqueue($"{Where(attempt)}, its ROLLBACK: {r.Message}"); }
                    }
                    if (failures.IsEmpty) Thread.Sleep(pause.Next(20, 500));
                }
            }
        }
        // What the last read left held goes with a statement that reads no Memo: an ACE connection then idle can keep it.
        if (failures.IsEmpty) read("SELECT Id, K, N, F, M FROM S WHERE Id = 0");
        return state;
    }

    // A chained memo: ACE's UPDATE of it locks the old chain's first page exclusively and lets it go about 500 ms after
    // the statement, inside a transaction too (measured); LibRed's read waits for it, and reads the value committed.
    [Fact]
    public void LibReds_read_of_a_chained_memo_ACE_is_updating_waits_for_the_chain_and_reads_the_committed_value()
    {
        string path = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        try
        {
            using JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default);
            var engine = new QueryEngine(database);
            CreateMemo(engine);

            using OleDbConnection ace = AceTestDatabase.Open(path);
            using (OleDbTransaction transaction = ace.BeginTransaction())
            {
                UpdateMemo(ace, AceMemo, transaction);
                var wait = Stopwatch.StartNew();
                Assert.Equal(LibRedMemo, Memo(engine));
                wait.Stop();
                TestContext.Current.TestOutputHelper?.WriteLine($"LibRed's read waited {wait.ElapsedMilliseconds} ms.");
                Assert.InRange(wait.ElapsedMilliseconds, 100, 1900);
                transaction.Commit();
            }

            Assert.True(TestDatabases.WaitUntil(TestDatabases.AceSees, () => Memo(engine) == AceMemo), "LibRed did not read ACE's update.");
            Assert.Equal(AceMemo, AceMemoValue(ace));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // LibRed holds its shared byte on the chain's first page for its statement, and ACE's UPDATE of the memo is refused
    // it with ACE's own 3202 once its retries are spent, as against another ACE reader (measured).
    [Fact]
    public void ACEs_UPDATE_of_a_chained_memo_LibRed_is_reading_is_refused_with_3202_and_goes_ahead_after()
    {
        string path = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        try
        {
            using JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default);
            var engine = new QueryEngine(database);
            CreateMemo(engine);

            using OleDbConnection ace = AceTestDatabase.Open(path);
            database.ReadConsistent(() =>
            {
                Assert.Equal(LibRedMemo, Memo(engine));
                var refused = Assert.Throws<OleDbException>(() => UpdateMemo(ace, AceMemo));
                Assert.Equal("3202", refused.Errors[0].SQLState);
                return 0;
            });

            UpdateMemo(ace, AceMemo);
            Assert.Equal(AceMemo, AceMemoValue(ace));
            Assert.True(TestDatabases.WaitUntil(TestDatabases.AceSees, () => Memo(engine) == AceMemo), "LibRed did not read ACE's update.");
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A LibRed result holds its shared byte on the chain of the row its reading is on, as ACE's reader holds the byte of
    // the row it has fetched (measured), so ACE's UPDATE of that memo is refused with its own 3202 while the result stays
    // on the row, and goes ahead once it has moved to the next.
    [Fact]
    public void ACEs_UPDATE_of_the_chained_memo_of_the_row_a_LibRed_result_is_on_is_refused_with_3202_until_it_moves_on()
    {
        string path = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        try
        {
            using JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default);
            var engine = new QueryEngine(database);
            CreateMemo(engine);
            engine.ExecuteNonQuery("INSERT INTO M (Id, Notes) VALUES (2, 'short')");

            using OleDbConnection ace = AceTestDatabase.Open(path);
            using (IEnumerator<object?[]> rows = engine.ExecuteQuery("SELECT Id, Notes FROM M").Rows.GetEnumerator())
            {
                Assert.True(rows.MoveNext());
                Assert.Equal(LibRedMemo, rows.Current[1]);
                var refused = Assert.Throws<OleDbException>(() => UpdateMemo(ace, AceMemo));
                Assert.Equal("3202", refused.Errors[0].SQLState);

                Assert.True(rows.MoveNext());
                UpdateMemo(ace, AceMemo);
            }
            Assert.Equal(AceMemo, AceMemoValue(ace));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // ACE's read of a chained memo keeps its shared byte on the chain's first page about 500 ms after the statement
    // (measured); LibRed's UPDATE replacing the memo locks that page exclusively, so it waits for ACE to let go, and then
    // goes ahead.
    [Fact]
    public void LibReds_UPDATE_of_a_chained_memo_ACE_has_just_read_waits_for_ACEs_read_lock_and_goes_ahead()
    {
        string path = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        try
        {
            using JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default);
            var engine = new QueryEngine(database);
            CreateMemo(engine);

            using OleDbConnection ace = AceTestDatabase.Open(path);
            Assert.Equal(LibRedMemo, AceMemoValue(ace));
            var wait = Stopwatch.StartNew();
            Assert.Equal(1, engine.ExecuteNonQuery("UPDATE M SET Notes = @p WHERE Id = 1",
                new Dictionary<string, object?> { ["@p"] = AceMemo }));
            wait.Stop();
            TestContext.Current.TestOutputHelper?.WriteLine($"LibRed's UPDATE waited {wait.ElapsedMilliseconds} ms.");
            Assert.InRange(wait.ElapsedMilliseconds, 100, 1900);

            Assert.Equal(AceMemo, Memo(engine));
            Assert.True(TestDatabases.WaitUntil(TestDatabases.AceSees, () => AceMemoValue(ace) == AceMemo), "ACE did not read LibRed's update.");
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A DELETE whose row's chained memo another user is reading waits out the retries and deletes the row, leaving the
    // chain allocated and the column's (measured): LibRed's leaves the file byte for byte as ACE's does.
    [Fact]
    public void LibReds_and_ACEs_DELETE_of_a_chained_memo_another_user_is_reading_leave_the_same_file()
    {
        string seed = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        string byAce = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        string byLibRed = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        try
        {
            string chained = new string('币', 1000) + new string('市', 4000);   // its first page alone holds 币
            using (JetDatabase database = JetDatabase.Open(seed, JetOpenMode.Default))
            {
                var engine = new QueryEngine(database);
                engine.ExecuteNonQuery("CREATE TABLE M (Id INTEGER PRIMARY KEY, Tag INTEGER, Notes MEMO)");
                engine.ExecuteNonQuery("INSERT INTO M (Id, Tag, Notes) VALUES (1, 0, @p)", new Dictionary<string, object?> { ["@p"] = chained });
                engine.ExecuteNonQuery("INSERT INTO M (Id, Tag, Notes) VALUES (2, 0, 'x')");
            }
            File.Copy(seed, byAce, overwrite: true);
            File.Copy(seed, byLibRed, overwrite: true);
            int first = ChainFirstPage(seed, '币');

            using (OleDbConnection ace = AceTestDatabase.Open(byAce))
            {
                Assert.Equal("x", (string?)Scalar(ace, "SELECT Notes FROM M WHERE Id = 2"));
                Thread.Sleep(1000);   // ACE's own locks of that read are gone
                using JetLockFile other = JetLockFile.Open(JetLockFile.PathFor(byAce)!, createIfMissing: false);
                long reading = JetLockLayout.SharedByte(JetLockRegion.WriteRead, first, OtherUser);
                Assert.True(other.TryLock(reading, 1));
                var wait = Stopwatch.StartNew();
                Exec(ace, "DELETE FROM M WHERE Id = 1");
                Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);
                other.Unlock(reading, 1);
                Assert.Equal(1, Convert.ToInt32(Scalar(ace, "SELECT COUNT(*) FROM M"), System.Globalization.CultureInfo.InvariantCulture));
                Thread.Sleep(1000);
            }

            using (JetDatabase database = JetDatabase.Open(byLibRed, JetOpenMode.Default))
            {
                using JetLockFile other = JetLockFile.Open(JetLockFile.PathFor(byLibRed)!, createIfMissing: false);
                long reading = JetLockLayout.SharedByte(JetLockRegion.WriteRead, first, OtherUser);
                Assert.True(other.TryLock(reading, 1));
                var wait = Stopwatch.StartNew();
                Assert.Equal(1, new QueryEngine(database).ExecuteNonQuery("DELETE FROM M WHERE Id = 1"));
                Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);
                other.Unlock(reading, 1);
            }
            AceTestDatabase.ReleaseAbandonedComObjects();

            byte[] aceFile = File.ReadAllBytes(byAce), libRedFile = File.ReadAllBytes(byLibRed);
            Assert.Equal(aceFile.Length, libRedFile.Length);
            int[] differing = [.. Enumerable.Range(0, aceFile.Length).Where(i => aceFile[i] != libRedFile[i])];
            Assert.True(differing.Length == 0,
                $"Bytes differ at {string.Join(", ", differing.Take(20).Select(i => $"page {i / 4096} 0x{i % 4096:X3}"))}.");
        }
        finally
        {
            TemporaryDatabase.Delete(seed);
            TemporaryDatabase.Delete(byAce);
            TemporaryDatabase.Delete(byLibRed);
        }
    }

    // An UPDATE writes what its SET names, changed or not — the row's page, the leaf of each index on a column named,
    // a long value named — counts a key moved in each such index, and holds a referenced key named to its relationship's
    // rule (measured, the file calls traced: locking.md §7): after the same statements on the same file, LibRed's file is
    // byte for byte ACE's, its commit slot — one batch a statement — and each index's counts included, and the one
    // statement ACE refuses LibRed refuses in ACE's words.
    [Fact]
    public void LibReds_and_ACEs_UPDATEs_of_rows_to_the_values_they_hold_leave_the_same_file()
    {
        string seed = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        string byAce = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        string byLibRed = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        const string related = "The record cannot be deleted or changed because table 'UR' includes related records.";
        string[] statements =
        [
            "UPDATE U SET V = V WHERE Id = 1",
            "UPDATE U SET A = A WHERE Id = 1",
            "UPDATE U SET B = B WHERE Id IN (2, 3)",
            "UPDATE U SET Id = Id WHERE Id = 2",
            "UPDATE U SET A = 50, V = V WHERE Id = 3",
            "UPDATE U SET Notes = Notes WHERE Id = 1",
            "UPDATE U SET Notes = Notes WHERE Id = 2",
            "UPDATE U SET V = 1 WHERE Id = 99",
            "UPDATE UP SET Id = Id WHERE Id = 1",
            "UPDATE UC SET P = P WHERE Id = 10",
            "UPDATE UQ SET Id = Id WHERE Id = 2",
            "UPDATE UQ SET Id = Id WHERE Id = 1",   // a row with a child and no cascade: refused
            "UPDATE UR SET Q = Q WHERE Id = 10",
        ];
        try
        {
            // Built by ACE, the indexes on A over the rows: their totals count, where the primary key's reads 0.
            using (OleDbConnection ace = AceTestDatabase.Open(seed))
            {
                Exec(ace, "CREATE TABLE U (Id LONG CONSTRAINT pkU PRIMARY KEY, A LONG, B LONG, V LONG, Notes MEMO)");
                for (int i = 1; i <= 3; i++) Exec(ace, $"INSERT INTO U (Id, A, B, V) VALUES ({i}, {i * 10}, {i}, 0)");
                Exec(ace, "UPDATE U SET Notes = String(1000, 'y') WHERE Id = 1");
                Exec(ace, "UPDATE U SET Notes = 'short' WHERE Id = 2");
                Exec(ace, "CREATE INDEX ixA ON U (A)");
                Exec(ace, "CREATE INDEX ixAB ON U (A, B)");
                Exec(ace, "CREATE TABLE UP (Id LONG CONSTRAINT pkUP PRIMARY KEY, N TEXT(10))");
                Exec(ace, "CREATE TABLE UC (Id LONG CONSTRAINT pkUC PRIMARY KEY, P LONG, "
                    + "CONSTRAINT fkUC FOREIGN KEY (P) REFERENCES UP (Id) ON UPDATE CASCADE)");
                Exec(ace, "CREATE TABLE UQ (Id LONG CONSTRAINT pkUQ PRIMARY KEY, N TEXT(10))");
                Exec(ace, "CREATE TABLE UR (Id LONG CONSTRAINT pkUR PRIMARY KEY, Q LONG, CONSTRAINT fkUR FOREIGN KEY (Q) REFERENCES UQ (Id))");
                foreach (string table in (string[])["UP", "UQ"])
                    for (int i = 1; i <= 2; i++) Exec(ace, $"INSERT INTO {table} (Id, N) VALUES ({i}, 'n{i}')");
                Exec(ace, "INSERT INTO UC (Id, P) VALUES (10, 1)");
                Exec(ace, "INSERT INTO UR (Id, Q) VALUES (10, 1)");
            }
            AceTestDatabase.ReleaseAbandonedComObjects();
            File.Copy(seed, byAce, overwrite: true);
            File.Copy(seed, byLibRed, overwrite: true);

            using (OleDbConnection ace = AceTestDatabase.Open(byAce))
                foreach (string statement in statements)
                {
                    if (!statement.Contains("UQ SET Id = Id WHERE Id = 1", StringComparison.Ordinal))
                    {
                        Exec(ace, statement);
                        continue;
                    }
                    var refused = Assert.Throws<OleDbException>(() => Exec(ace, statement));
                    Assert.Equal("3200", refused.Errors[0].SQLState);
                    Assert.Equal(related, refused.Errors[0].Message);
                }

            using (JetDatabase database = JetDatabase.Open(byLibRed, JetOpenMode.Default))
            {
                var engine = new QueryEngine(database);
                foreach (string statement in statements)
                {
                    if (!statement.Contains("UQ SET Id = Id WHERE Id = 1", StringComparison.Ordinal))
                    {
                        engine.ExecuteNonQuery(statement);
                        continue;
                    }
                    Assert.Equal(related, Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery(statement)).Message);
                }
            }
            AceTestDatabase.ReleaseAbandonedComObjects();

            byte[] seedFile = File.ReadAllBytes(seed), aceFile = File.ReadAllBytes(byAce), libRedFile = File.ReadAllBytes(byLibRed);
            Assert.False(seedFile.AsSpan().SequenceEqual(aceFile));
            Assert.Equal(aceFile.Length, libRedFile.Length);
            int[] differing = [.. Enumerable.Range(0, aceFile.Length).Where(i => aceFile[i] != libRedFile[i])];
            Assert.True(differing.Length == 0,
                $"Bytes differ at {string.Join(", ", differing.Take(20).Select(i => $"page {i / 4096} 0x{i % 4096:X3}"))}.");
        }
        finally
        {
            TemporaryDatabase.Delete(seed);
            TemporaryDatabase.Delete(byAce);
            TemporaryDatabase.Delete(byLibRed);
        }
    }

    // What an INSERT and a DELETE count, and what a failed one keeps (measured, the file calls traced: locking.md §7.1,
    // §7.3, §8.5): after the same statements on the same file — rows added one at a time and several at once, with and without
    // an AutoNumber; rows deleted one and several, a cascade over three tables, parent first; a DELETE refused at its
    // fourth row by a relationship, which leaves every row and the counts of the rows before it; an INSERT refused at
    // its first row, and at its third; a DELETE inside a transaction — LibRed's file is byte for byte ACE's, its commit
    // slot and every table's counts included.
    [Fact]
    public void LibReds_and_ACEs_INSERTs_and_DELETEs_leave_the_same_file()
    {
        string seed = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        string byAce = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        string byLibRed = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        (string Sql, bool Refused)[] statements =
        [
            ("INSERT INTO KT (Id, A, B, N) SELECT Id, V, V, 'x' FROM KS", false),
            ("INSERT INTO KA (A) SELECT V FROM KS", false),
            ("INSERT INTO KT VALUES (7, 70, 700, 'seven')", false),
            ("DELETE FROM KT WHERE Id = 7", false),
            ("DELETE FROM KT WHERE Id > 103", false),
            ("DELETE FROM KP WHERE Id IN (1, 3)", false),
            ("DELETE FROM KF", true),                                                             // refused at its fourth row
            ("INSERT INTO KT (Id, A, B, N) SELECT Id, V, V, 'y' FROM KS", true),                  // refused at its first row
            ("INSERT INTO KT (Id, A, B, N) SELECT IIf(Id < 103, Id + 3, Id - 2), V, V, 'z' FROM KS", true),   // at its third
            ("BEGIN TRANSACTION", false),
            ("DELETE FROM KT WHERE Id = 1", false),
            ("DELETE FROM KF", true),
            ("COMMIT", false),
        ];
        try
        {
            // Built by ACE; the indexes made over the rows have totals that count, where the others' read 0.
            using (OleDbConnection ace = AceTestDatabase.Open(seed))
            {
                Exec(ace, "CREATE TABLE KT (Id LONG CONSTRAINT pkKT PRIMARY KEY, A LONG, B LONG, N TEXT(50))");
                Exec(ace, "CREATE INDEX ixA ON KT (A)");
                Exec(ace, "CREATE INDEX ixB ON KT (B)");
                for (int i = 1; i <= 6; i++) Exec(ace, $"INSERT INTO KT VALUES ({i}, {i * 10}, {i * 100}, 'n{i}')");
                Exec(ace, "CREATE INDEX ixN ON KT (N)");
                Exec(ace, "CREATE TABLE KA (Id COUNTER CONSTRAINT pkKA PRIMARY KEY, A LONG)");
                Exec(ace, "CREATE INDEX ixKA ON KA (A)");
                for (int i = 1; i <= 3; i++) Exec(ace, $"INSERT INTO KA (A) VALUES ({i * 10})");
                Exec(ace, "CREATE TABLE KS (Id LONG CONSTRAINT pkKS PRIMARY KEY, V LONG)");
                for (int i = 1; i <= 5; i++) Exec(ace, $"INSERT INTO KS VALUES ({100 + i}, {i})");
                Exec(ace, "CREATE TABLE KP (Id LONG CONSTRAINT pkKP PRIMARY KEY, N LONG)");
                Exec(ace, "CREATE TABLE KC (Id LONG CONSTRAINT pkKC PRIMARY KEY, Pid LONG, "
                    + "CONSTRAINT fkKC FOREIGN KEY (Pid) REFERENCES KP (Id) ON UPDATE CASCADE ON DELETE CASCADE)");
                Exec(ace, "CREATE TABLE KG (Id LONG CONSTRAINT pkKG PRIMARY KEY, Cid LONG, "
                    + "CONSTRAINT fkKG FOREIGN KEY (Cid) REFERENCES KC (Id) ON UPDATE CASCADE ON DELETE CASCADE)");
                for (int i = 1; i <= 5; i++) Exec(ace, $"INSERT INTO KP VALUES ({i}, {i})");
                foreach ((int id, int parent) in ((int, int)[])[(11, 1), (12, 1), (13, 3), (14, 4), (15, 5)])
                    Exec(ace, $"INSERT INTO KC VALUES ({id}, {parent})");
                foreach ((int id, int parent) in ((int, int)[])[(101, 11), (102, 11), (103, 13), (104, 14), (105, 15)])
                    Exec(ace, $"INSERT INTO KG VALUES ({id}, {parent})");
                Exec(ace, "CREATE TABLE KF (Id LONG CONSTRAINT pkKF PRIMARY KEY, N LONG)");
                Exec(ace, "CREATE TABLE KFC (Id LONG CONSTRAINT pkKFC PRIMARY KEY, Pid LONG, CONSTRAINT fkKFC FOREIGN KEY (Pid) REFERENCES KF (Id))");
                Exec(ace, "INSERT INTO KF (Id, N) SELECT Id, Id FROM KS");
                Exec(ace, "CREATE INDEX ixKFN ON KF (N)");
                Exec(ace, "INSERT INTO KFC VALUES (1, 104)");
            }
            AceTestDatabase.ReleaseAbandonedComObjects();
            File.Copy(seed, byAce, overwrite: true);
            File.Copy(seed, byLibRed, overwrite: true);

            using (OleDbConnection ace = AceTestDatabase.Open(byAce))
                foreach ((string statement, bool refused) in statements)
                    if (refused) Assert.Throws<OleDbException>(() => Exec(ace, statement));
                    else Exec(ace, statement);

            using (JetDatabase database = JetDatabase.Open(byLibRed, JetOpenMode.Default))
            {
                var engine = new QueryEngine(database);
                foreach ((string statement, bool refused) in statements)
                    if (refused) Assert.ThrowsAny<InvalidOperationException>(() => engine.ExecuteNonQuery(statement));
                    else engine.ExecuteNonQuery(statement);
            }
            AceTestDatabase.ReleaseAbandonedComObjects();

            byte[] seedFile = File.ReadAllBytes(seed), aceFile = File.ReadAllBytes(byAce), libRedFile = File.ReadAllBytes(byLibRed);
            Assert.False(seedFile.AsSpan().SequenceEqual(aceFile));
            Assert.Equal(aceFile.Length, libRedFile.Length);
            int[] differing = [.. Enumerable.Range(0, aceFile.Length).Where(i => aceFile[i] != libRedFile[i])];
            string tables;
            using (JetDatabase database = JetDatabase.Open(byLibRed, JetOpenMode.Read))
                tables = string.Join(", ", database.Catalog.Tables
                    .Where(t => differing.Any(i => i / 4096 == t.DefinitionPage))
                    .Select(t => $"{t.Name} (rows: ACE {BitConverter.ToInt32(aceFile, t.DefinitionPage * 4096 + 0x10)}, "
                        + $"LibRed {BitConverter.ToInt32(libRedFile, t.DefinitionPage * 4096 + 0x10)})"));
            Assert.True(differing.Length == 0,
                $"Bytes differ at {string.Join(", ", differing.Take(40).Select(i => $"page {i / 4096} 0x{i % 4096:X3}"))}; definition pages of: {tables}.");
        }
        finally
        {
            TemporaryDatabase.Delete(seed);
            TemporaryDatabase.Delete(byAce);
            TemporaryDatabase.Delete(byLibRed);
        }
    }

    // The tables the design-change measurements were made on (locking.md §7.4), built by ACE: T with two indexes made
    // before its rows, TA with an AutoNumber, S, M with chained, one-page and short memos, H.
    private static readonly string[] DesignSeed =
    [
        "CREATE TABLE T (Id LONG CONSTRAINT pkT PRIMARY KEY, A LONG, B LONG, N TEXT(50))",
        "CREATE INDEX ixA ON T (A)",
        "CREATE INDEX ixB ON T (B)",
        "INSERT INTO T VALUES (1, 10, 100, 'one')",
        "INSERT INTO T VALUES (2, 20, 200, 'two')",
        "INSERT INTO T VALUES (3, 30, 300, 'three')",
        "CREATE TABLE TA (Id COUNTER CONSTRAINT pkTA PRIMARY KEY, A LONG)",
        "CREATE INDEX ixTA ON TA (A)",
        "INSERT INTO TA (A) VALUES (10)",
        "INSERT INTO TA (A) VALUES (20)",
        "CREATE TABLE S (Id LONG CONSTRAINT pkS PRIMARY KEY, V LONG)",
        "INSERT INTO S VALUES (101, 1)",
        "INSERT INTO S VALUES (102, 2)",
        "INSERT INTO S VALUES (103, 3)",
        "CREATE TABLE M (Id LONG CONSTRAINT pkM PRIMARY KEY, A LONG, Notes MEMO)",
        "CREATE INDEX ixMA ON M (A)",
        "INSERT INTO M VALUES (1, 10, String(10000, 'a'))",
        "INSERT INTO M VALUES (2, 20, String(10000, 'b'))",
        "INSERT INTO M VALUES (3, 30, String(1000, 'c'))",
        "INSERT INTO M VALUES (4, 40, 'short')",
        "CREATE TABLE H (Id LONG CONSTRAINT pkH PRIMARY KEY, X LONG)",
        "INSERT INTO H VALUES (1, 7)",
        "INSERT INTO H VALUES (2, 8)",
    ];

    // Every design change, on its own and inside a transaction (measured, the file calls traced: locking.md §7.4): after
    // the same statements on the same file LibRed's file is ACE's byte for byte — its commit slot and every definition
    // page's counts included — but for the dates each engine stamps its MSysObjects rows with.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LibReds_and_ACEs_design_changes_leave_the_same_file(bool inTransactions)
    {
        string[] statements =
        [
            "CREATE TABLE N1 (Id LONG, V TEXT(20))",
            "CREATE TABLE N2 (Id LONG CONSTRAINT pkN2 PRIMARY KEY, V TEXT(20))",
            "CREATE TABLE N3 (Id LONG CONSTRAINT pkN3 PRIMARY KEY, Pid LONG, CONSTRAINT fkN3 FOREIGN KEY (Pid) REFERENCES N2 (Id))",
            "CREATE TABLE N4 (Id LONG, Notes MEMO)",
            "CREATE TABLE N5 (Id COUNTER, V LONG)",
            "CREATE UNIQUE INDEX uxS ON S (V)",
            "CREATE INDEX ixT2 ON T (A, B)",
            "DROP INDEX ixT2 ON T",
            "ALTER TABLE S ADD COLUMN C1 LONG",
            "ALTER TABLE S ADD COLUMN C2 TEXT(20) NOT NULL",
            "ALTER TABLE S ADD COLUMN C3 LONG DEFAULT 5",
            "ALTER TABLE S ADD COLUMN C4 MEMO",
            "ALTER TABLE S ADD COLUMN C5 LONG",
            "ALTER TABLE H ADD COLUMN C6 COUNTER",
            "ALTER TABLE M ADD COLUMN C7 LONG",
            "ALTER TABLE T ALTER COLUMN N TEXT(80)",
            "ALTER TABLE T ALTER COLUMN A DOUBLE",
            "ALTER TABLE T ALTER COLUMN B LONG",
            "ALTER TABLE TA ALTER COLUMN Id COUNTER(100, 5)",
            "ALTER TABLE H ALTER COLUMN X SET DEFAULT 7",
            "ALTER TABLE H ALTER COLUMN X DROP DEFAULT",
            "ALTER TABLE M ALTER COLUMN A DOUBLE",
            "DROP INDEX ixB ON T",
            "ALTER TABLE T DROP COLUMN B",
            "ALTER TABLE N1 ADD CONSTRAINT pkN1 PRIMARY KEY (Id)",
            "ALTER TABLE N1 ADD CONSTRAINT uqN1 UNIQUE (V)",
            "ALTER TABLE N1 ADD CONSTRAINT fkN1 FOREIGN KEY (Id) REFERENCES N2 (Id)",
            "ALTER TABLE N1 DROP CONSTRAINT fkN1",
            "ALTER TABLE N1 DROP CONSTRAINT uqN1",
            "ALTER TABLE N1 DROP CONSTRAINT pkN1",
            "CREATE VIEW V1 AS SELECT Id FROM S",
            "DROP VIEW V1",
            "CREATE PROCEDURE P1 AS SELECT Id FROM S",
            "DROP PROCEDURE P1",
            "DROP TABLE N3",
            "DROP TABLE N4",
            "DROP TABLE M",
        ];
        // DROP TABLE inside a transaction is left out: there ACE leaves the dropped table's usage-map records as they
        // were, which LibRed does not (verification-backlog.md).
        // The first statement, which reserves the session's run of pages, stays on its own: inside a transaction
        // LibRed writes page 1 as the statement returns, where ACE writes it about 500 ms after or with the COMMIT.
        if (inTransactions)
            statements = [statements[0], .. statements.Skip(1).Where(statement => !statement.StartsWith("DROP TABLE", StringComparison.Ordinal))
                .SelectMany(statement => (string[])["BEGIN TRANSACTION", statement, "COMMIT"])];
        AssertSameFileAfter(statements);
    }

    // A table that gains a BIGINT or a DATETIME2 column declares the build it needs — the table-level properties
    // FCMinReadVer, FCMinWriteVer and FCMinDesignVer, each written on its own — and an ACE 12 file's version is raised,
    // page 0 written with the statement (measured, the file calls traced: locking.md §7.4, system-catalog §11). After
    // the same statements LibRed's file is ACE's byte for byte, but for the catalog rows' dates.
    [Theory]
    [InlineData("BIGINT", "CREATE TABLE B1 (Id LONG, Big BIGINT)")]
    [InlineData("BIGINT", "ALTER TABLE S ADD COLUMN Big BIGINT")]
    [InlineData("BIGINT", "ALTER TABLE S ALTER COLUMN V BIGINT")]
    [InlineData("BIGINT", "ALTER TABLE M ADD COLUMN Big BIGINT")]
    [InlineData("DATETIME2", "ALTER TABLE S ADD COLUMN D2 DATETIME2")]
    [InlineData("DATETIME2", "CREATE TABLE B1 (Id LONG, D2 DATETIME2)")]
    [InlineData("DATETIME2", "CREATE TABLE B1 (Id LONG, Big BIGINT)|CREATE TABLE B2 (Id LONG, Big BIGINT)|ALTER TABLE H ADD COLUMN Big BIGINT"
        + "|ALTER TABLE B1 ADD COLUMN D2 DATETIME2|CREATE TABLE B3 (Id LONG, D2 DATETIME2)|ALTER TABLE B3 ADD COLUMN Big BIGINT"
        + "|ALTER TABLE B2 DROP COLUMN Big|ALTER TABLE H ALTER COLUMN Big LONG")]
    public void LibReds_and_ACEs_statements_that_raise_the_format_version_leave_the_same_file(string type, string statements)
    {
        Assert.SkipUnless(AceTestDatabase.SupportsColumnType(Northwind, type),
            $"This ACE build cannot create a {type} column.");
        AssertSameFileAfter(statements.Split('|'));
    }

    // Pages given back — by a ROLLBACK, a nested one, a statement that fails, a chain an UPDATE replaces or a DELETE
    // removes, an index dropped — reach the global free map when ACE next looks at the maps: as the next statement on
    // its own begins, with a COMMIT's batch, as a statement that gave a chain back ends, or at close; and a page the
    // free map gives a later statement is one inside the file (measured, the file calls traced: locking.md §5.6,
    // page-05 §9.1). After the same statements LibRed's file is ACE's byte for byte, the commit slot included — every
    // batch each engine wrote.
    [Theory]
    [InlineData("BEGIN TRANSACTION|INSERT INTO M VALUES (10, 100, String(10000, 'x'))|ROLLBACK|INSERT INTO M VALUES (11, 110, String(10000, 'y'))")]
    [InlineData("BEGIN TRANSACTION|INSERT INTO M VALUES (10, 100, String(10000, 'x'))|ROLLBACK")]
    [InlineData("BEGIN TRANSACTION|INSERT INTO M VALUES (10, 100, String(10000, 'x'))|ROLLBACK|DELETE FROM S WHERE Id = 99999")]
    [InlineData("BEGIN TRANSACTION|INSERT INTO M VALUES (10, 100, String(10000, 'x'))|ROLLBACK|BEGIN TRANSACTION|UPDATE S SET V = 9 WHERE Id = 101|COMMIT")]
    [InlineData("INSERT INTO M VALUES (10, 100, String(10000, 'x'))|!INSERT INTO M VALUES (10, 101, String(10000, 'z'))"
        + "|INSERT INTO M VALUES (12, 101, String(10000, 'w'))")]
    [InlineData("UPDATE M SET Notes = String(10000, 'q') WHERE Id = 2|UPDATE M SET Notes = String(10000, 'r'), A = 21 WHERE Id = 2"
        + "|BEGIN TRANSACTION|UPDATE M SET Notes = String(10000, 's') WHERE Id = 1|DELETE FROM M WHERE Id = 2|COMMIT|DELETE FROM S WHERE Id = 99999")]
    [InlineData("DELETE FROM M WHERE Id = 1|INSERT INTO M VALUES (11, 110, String(10000, 'y'))")]
    [InlineData("DROP INDEX ixMA ON M|DELETE FROM S WHERE Id = 99999|DELETE FROM M WHERE Id = 1|INSERT INTO M VALUES (11, 110, String(10000, 'y'))")]
    public void LibReds_and_ACEs_given_back_pages_leave_the_same_file(string statements) =>
        AssertSameFileAfter(statements.Split('|'), chainStamps: true);

    // Runs the statements through ACE on one copy of a seed ACE built (DesignSeed) and through LibRed on another, and
    // compares the files: every byte but the dates of MSysObjects' rows, which are the moment each engine ran. A
    // statement written after a '!' is one each engine is to refuse. With chainStamps, the stamp each engine mints for
    // a chained long value it writes — at 0x08 of the chain's first page, and again in the row's descriptor
    // (long-values.md) — may differ too.
    private static void AssertSameFileAfter(string[] statements, bool chainStamps = false)
    {
        string seed = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        string byAce = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        string byLibRed = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        try
        {
            using (OleDbConnection ace = AceTestDatabase.Open(seed))
                foreach (string statement in DesignSeed) Exec(ace, statement);
            AceTestDatabase.ReleaseAbandonedComObjects();
            File.Copy(seed, byAce, overwrite: true);
            File.Copy(seed, byLibRed, overwrite: true);

            using (OleDbConnection ace = AceTestDatabase.Open(byAce))
                foreach (string statement in statements)
                {
                    if (statement[0] == '!') Assert.Throws<OleDbException>(() => Exec(ace, statement[1..]));
                    else Exec(ace, statement);
                }
            using (JetDatabase database = JetDatabase.Open(byLibRed, JetOpenMode.Default))
            {
                var engine = new QueryEngine(database);
                foreach (string statement in statements)
                {
                    if (statement[0] == '!') Assert.ThrowsAny<InvalidOperationException>(() => engine.ExecuteNonQuery(statement[1..]));
                    else engine.ExecuteNonQuery(statement);
                }
            }
            AceTestDatabase.ReleaseAbandonedComObjects();

            byte[] aceFile = File.ReadAllBytes(byAce), libRedFile = File.ReadAllBytes(byLibRed);
            Assert.False(File.ReadAllBytes(seed).AsSpan().SequenceEqual(aceFile));
            Assert.Equal(aceFile.Length, libRedFile.Length);

            // The dates: on MSysObjects' data pages alone, a run of differing bytes no longer than two dates side by
            // side (a new row's DateCreate and DateUpdate), and the rows the same without them.
            const int pageSize = 4096;
            int[] differing = [.. Enumerable.Range(0, aceFile.Length).Where(i => aceFile[i] != libRedFile[i])];
            if (chainStamps)
            {
                // Each stamp that differs at a data page's 0x08, and the same four bytes of each file wherever a row
                // holds them.
                (int Ace, int LibRed)[] stamps = [.. differing.Where(i => i % pageSize is >= 8 and < 12 && aceFile[i / pageSize * pageSize] == 0x01)
                    .Select(i => i / pageSize * pageSize + 8).Distinct()
                    .Select(at => (BitConverter.ToInt32(aceFile, at), BitConverter.ToInt32(libRedFile, at)))];
                differing = [.. differing.Where(i => !Enumerable.Range(Math.Max(0, i - 3), 4).Any(at => at + 4 <= aceFile.Length
                    && stamps.Contains((BitConverter.ToInt32(aceFile, at), BitConverter.ToInt32(libRedFile, at)))))];
            }
            // A Date/Time Extended column's fractional precision, at 0x0C of its descriptor on a definition page: ACE's SQL
            // DDL writes 0, LibRed Access's 7 by decision, as a 0 has ACE's own UPDATE drop every fraction (measured;
            // appendix-structures.md, column descriptor).
            differing = [.. differing.Where(i => !(aceFile[i / pageSize * pageSize] == 0x02 && i % pageSize >= 0x0C
                && aceFile[i] == 0 && libRedFile[i] == 7 && libRedFile[i - 0x0C] == 0x14 && aceFile[i - 0x0C] == 0x14))];
            string where = string.Join(", ", differing.Take(40).Select(i => $"page {i / pageSize} 0x{i % pageSize:X3}"));
            Assert.All(differing, i => Assert.True(
                aceFile[i / pageSize * pageSize] == 0x01 && BitConverter.ToInt32(aceFile, i / pageSize * pageSize + 4) == 2,
                $"Bytes differ off MSysObjects' data pages: {where}."));
            for (int k = 0, start = 0; k < differing.Length; k++)
            {
                if (k > 0 && differing[k] - differing[k - 1] >= 8) start = k;
                Assert.True(differing[k] - differing[start] < 16, $"More than a row's dates differ: {where}.");
            }
            Assert.Equal(CatalogRows(byAce), CatalogRows(byLibRed));
        }
        finally
        {
            TemporaryDatabase.Delete(seed);
            TemporaryDatabase.Delete(byAce);
            TemporaryDatabase.Delete(byLibRed);
        }
    }

    // MSysObjects' rows without their dates, each as text, in the order the table gives them.
    private static string[] CatalogRows(string path)
    {
        using JetDatabase database = JetDatabase.Open(path, JetOpenMode.Read);
        Storage.Table objects = database.OpenTable("MSysObjects");
        int[] columns = [.. objects.Definition.Columns.Where(c => c.Name is not ("DateCreate" or "DateUpdate")).Select(c => c.Index)];
        return [.. objects.Rows().Select(row => string.Join("|", columns.Select(c => row[c] switch
        {
            byte[] bytes => Convert.ToHexString(bytes),
            null => "",
            object value => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture),
        })))];
    }

    // A child row's foreign-key check holds the shared byte on the parent's index page holding the key until COMMIT, as
    // ACE's does (measured), so ACE's DELETE of the parent — which writes that page — is refused with 3218 meanwhile, and
    // after the COMMIT with 3200, the child row found.
    [Fact]
    public void LibReds_child_INSERT_in_a_transaction_refuses_ACEs_parent_DELETE_with_3218_and_after_COMMIT_3200()
    {
        string path = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        try
        {
            using JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default);
            var engine = new QueryEngine(database);
            CreateParentsAndChildren(engine);

            using OleDbConnection ace = AceTestDatabase.Open(path);
            Assert.Equal(2, Convert.ToInt32(Scalar(ace, "SELECT COUNT(*) FROM Parents")));
            engine.ExecuteNonQuery("BEGIN TRANSACTION");
            engine.ExecuteNonQuery("INSERT INTO Children (Id, ParentId) VALUES (10, 1)");

            var wait = Stopwatch.StartNew();
            var refused = Assert.Throws<OleDbException>(() => Exec(ace, "DELETE FROM Parents WHERE Id = 1"));
            wait.Stop();
            Assert.Equal("3218", refused.Errors[0].SQLState);
            Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);

            engine.ExecuteNonQuery("COMMIT");
            var related = Assert.Throws<OleDbException>(() => Exec(ace, "DELETE FROM Parents WHERE Id = 1"));
            Assert.Equal("3200", related.Errors[0].SQLState);
            Assert.Equal(2, Convert.ToInt32(Scalar(ace, "SELECT COUNT(*) FROM Parents")));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void ACEs_child_INSERT_in_a_transaction_refuses_LibReds_parent_DELETE_with_3218_and_after_COMMIT_the_cached_look_finds_no_child()
    {
        string path = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        try
        {
            using JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default);
            var engine = new QueryEngine(database);
            CreateParentsAndChildren(engine);

            using OleDbConnection ace = AceTestDatabase.Open(path);
            using (OleDbTransaction transaction = ace.BeginTransaction())
            {
                Exec(ace, "INSERT INTO Children (Id, ParentId) VALUES (10, 1)", transaction);

                var wait = Stopwatch.StartNew();
                var refused = Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery("DELETE FROM Parents WHERE Id = 1"));
                wait.Stop();
                Assert.Equal(CurrentlyLocked, refused.Message);
                Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);

                transaction.Commit();
            }

            // LibRed made the tables and has the child's index cached, with no child in it: its look for the parent's
            // children reads that cache until its poll, finds none, and the parent goes, the child left with no parent
            // — as ACE's does (measured, ACE 16, these tables, the deleting connection the one that made them and
            // another inserting the child in a transaction: 3218 beside it, and after its COMMIT the DELETE of one row,
            // the child still there six seconds on; locking.md §9.3, a parent's look for its children reads the cache).
            Assert.Equal(1, engine.ExecuteNonQuery("DELETE FROM Parents WHERE Id = 1"));
            Assert.Equal(1, Convert.ToInt32(engine.ExecuteQuery("SELECT COUNT(*) FROM Parents").Rows.Single()[0]));
            Assert.Equal(1, Convert.ToInt32(Scalar(ace, "SELECT ParentId FROM Children")));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A child row's check holds its shared byte on every page its seek goes down the parent's index, the root included
    // (docs/format/locking.md §6.4), so beside either engine's child INSERT in a transaction the other's DELETE of a parent
    // row whose key is on ANOTHER leaf is refused too, with 3218 — and one refused its check after the key was looked up
    // keeps the bytes; a child through a NO INDEX relationship holds nothing of the index, and the other's DELETE of a
    // parent with no child goes ahead beside it. The parent's index is ACE's own, of TEXT(255) keys, two levels or more.
    [Fact]
    public void A_child_INSERT_in_a_transaction_holds_the_root_of_the_parents_index_against_the_other_engines_parent_DELETE()
    {
        string path = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        try
        {
            using (OleDbConnection setup = AceTestDatabase.Open(path))
            {
                Exec(setup, "CREATE TABLE FP (K TEXT(255) CONSTRAINT pkFP PRIMARY KEY, I LONG)");
                Exec(setup, "INSERT INTO FP (K, I) VALUES (Format(1, '0000') & String(240, 'k'), 1)");
                for (int n = 1; n < 64; n *= 2)
                    Exec(setup, $"INSERT INTO FP (K, I) SELECT Format(I + {n}, '0000') & String(240, 'k'), I + {n} FROM FP");
                Exec(setup, "CREATE TABLE FC (Id LONG CONSTRAINT pkFC PRIMARY KEY, K TEXT(255), CONSTRAINT fkFC FOREIGN KEY (K) REFERENCES FP (K))");
                Exec(setup, "CREATE TABLE FN (Id LONG CONSTRAINT pkFN PRIMARY KEY, K TEXT(255), CONSTRAINT fkFN FOREIGN KEY NO INDEX (K) REFERENCES FP (K))");
            }

            static string Key(int n) => $"Format({n}, '0000') & String(240, 'k')";
            using JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default);
            var engine = new QueryEngine(database);
            using OleDbConnection ace = AceTestDatabase.Open(path);
            Assert.Equal(64, Convert.ToInt32(Scalar(ace, "SELECT COUNT(*) FROM FP"), System.Globalization.CultureInfo.InvariantCulture));

            // LibRed's child of key 2, and a row refused for a missing parent: ACE's DELETE of key 60 is refused.
            engine.ExecuteNonQuery("BEGIN TRANSACTION");
            engine.ExecuteNonQuery($"INSERT INTO FC (Id, K) VALUES (1, {Key(2)})");
            Assert.ThrowsAny<Exception>(() => engine.ExecuteNonQuery("INSERT INTO FC (Id, K) VALUES (2, 'nokey')"));
            var wait = Stopwatch.StartNew();
            var refused = Assert.Throws<OleDbException>(() => Exec(ace, $"DELETE FROM FP WHERE K = {Key(60)}"));
            wait.Stop();
            Assert.Equal("3218", refused.Errors[0].SQLState);
            Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);
            engine.ExecuteNonQuery("ROLLBACK");
            Exec(ace, $"DELETE FROM FP WHERE K = {Key(60)}");
            Thread.Sleep(1000);   // ACE's deferred write of that DELETE has gone out, and its locks with it

            // A NO INDEX relationship's child holds nothing of the index.
            engine.ExecuteNonQuery("BEGIN TRANSACTION");
            engine.ExecuteNonQuery($"INSERT INTO FN (Id, K) VALUES (1, {Key(2)})");
            Exec(ace, $"DELETE FROM FP WHERE K = {Key(59)}");
            engine.ExecuteNonQuery("ROLLBACK");
            Thread.Sleep(1000);

            // The other way round.
            using (OleDbTransaction transaction = ace.BeginTransaction())
            {
                Exec(ace, $"INSERT INTO FC (Id, K) VALUES (3, {Key(3)})", transaction);
                wait.Restart();
                var locked = Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery($"DELETE FROM FP WHERE K = {Key(58)}"));
                wait.Stop();
                Assert.Equal(CurrentlyLocked, locked.Message);
                Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);
                transaction.Rollback();
            }
            using (OleDbTransaction transaction = ace.BeginTransaction())
            {
                Exec(ace, $"INSERT INTO FN (Id, K) VALUES (3, {Key(3)})", transaction);
                Assert.Equal(1, engine.ExecuteNonQuery($"DELETE FROM FP WHERE K = {Key(58)}"));
                transaction.Rollback();
            }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // MSysObjects' definition page (docs/format/locking.md §7.5). An ACE session that has created a table locks it in every
    // INSERT, but goes on at once when another user holds it: ACE's INSERT neither waits nor fails. A transaction that
    // created a table does not hold the page — ACE's leaves every definition page to its COMMIT (measured, this file
    // and these statements: with ACE's own BEGIN, CREATE TABLE LibRedMade (Id LONG) open, another handle is granted
    // user 2's byte and the whole window on page 2), and so does LibRed's — so the page is held here from a handle of
    // its own, as a third user.
    [Fact]
    public void ACEs_switched_on_INSERT_beside_LibRed_holding_the_catalog_definition_page_goes_ahead_at_once()
    {
        string path = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        try
        {
            using JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default);
            var engine = new QueryEngine(database);
            CreateRows(engine, 2);
            int objects = database.Catalog.FindTable("MSysObjects")!.DefinitionPage;

            using OleDbConnection ace = AceTestDatabase.Open(path);
            Exec(ace, "CREATE TABLE AceMade (Id LONG)");
            Exec(ace, "INSERT INTO AceMade (Id) VALUES (1)");
            Thread.Sleep(1000);   // ACE's deferred write of that INSERT has gone out

            engine.ExecuteNonQuery("BEGIN TRANSACTION");
            engine.ExecuteNonQuery("CREATE TABLE LibRedMade (Id LONG)");
            using JetLockFile third = JetLockFile.Open(JetLockFile.PathFor(path)!, createIfMissing: false);
            (long offset, long length) = JetLockLayout.ExclusiveRange(JetLockRegion.WriteRead, objects, 3);
            Assert.True(third.TryLock(offset, length));

            var wait = Stopwatch.StartNew();
            Exec(ace, "INSERT INTO AceMade (Id) VALUES (2)");
            wait.Stop();
            Assert.InRange(wait.ElapsedMilliseconds, 0, 1000);

            third.Unlock(offset, length);
            engine.ExecuteNonQuery("COMMIT");
            Assert.Equal(2, Convert.ToInt32(Scalar(ace, "SELECT COUNT(*) FROM AceMade"), System.Globalization.CultureInfo.InvariantCulture));
            // The table ACE made after LibRed connected is not in LibRed's catalog until its poll, as one LibRed makes is
            // not in ACE's (3078 meanwhile, measured both ways).
            Assert.True(TestDatabases.WaitUntil(TestDatabases.AceSees, () =>
            {
                try
                {
                    return Convert.ToInt32(engine.ExecuteQuery("SELECT COUNT(*) FROM AceMade").Rows.Single()[0],
                        System.Globalization.CultureInfo.InvariantCulture) == 2;
                }
                catch (LibRed.Sql.Binding.SqlBindException) { return false; }
            }), "LibRed did not read ACE's rows.");
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // The other way round: ACE's INSERT in a session that has created a table holds the page about 500 ms after it
    // returns (measured), and LibRed's INSERT in a session that has created one, made meanwhile, goes on without it at
    // once, as ACE's does — no retries, no error — and each reads the other's row.
    [Fact]
    public void LibReds_switched_on_INSERT_beside_ACE_holding_the_catalog_definition_page_goes_ahead_at_once()
    {
        string path = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        try
        {
            using JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default);
            var engine = new QueryEngine(database);
            CreateRows(engine, 2);
            int objects = database.Catalog.FindTable("MSysObjects")!.DefinitionPage;

            using OleDbConnection ace = AceTestDatabase.Open(path);
            Exec(ace, "CREATE TABLE AceMade (Id LONG)");
            Thread.Sleep(1000);
            Exec(ace, "INSERT INTO AceMade (Id) VALUES (1)");
            bool aceHeldIt;
            using (JetLockFile probe = JetLockFile.Open(JetLockFile.PathFor(path)!, createIfMissing: false))
            {
                long at = JetLockLayout.SharedByte(JetLockRegion.WriteRead, objects, OtherUser);
                aceHeldIt = !probe.TryLock(at, 1);
                if (!aceHeldIt) probe.Unlock(at, 1);
            }
            var wait = Stopwatch.StartNew();
            Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO T (Id, A) VALUES (3, 'libred')"));
            wait.Stop();
            TestContext.Current.TestOutputHelper?.WriteLine($"ACE held the page: {aceHeldIt}; LibRed's INSERT took {wait.ElapsedMilliseconds} ms.");
            Assert.True(aceHeldIt, "ACE's INSERT did not hold MSysObjects' definition page after it returned.");
            Assert.InRange(wait.ElapsedMilliseconds, 0, 1000);

            Assert.True(TestDatabases.WaitUntil(TestDatabases.AceSees, () => Value(ace, 3) == "libred"), "ACE did not read LibRed's row.");
            Assert.True(TestDatabases.WaitUntil(TestDatabases.AceSees, () => Convert.ToInt32(engine.ExecuteQuery("SELECT COUNT(*) FROM AceMade").Rows.Single()[0],
                System.Globalization.CultureInfo.InvariantCulture) == 1), "LibRed did not read ACE's row.");
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // An UPDATE of a relocated row locks the page the row was moved to before it reads it, as ACE's does (measured, ACE
    // 16, the file calls traced: a row grown out of its full page, then UPDATE … SET A = 5 of it — the pointer's page
    // locked and read, then the page the row is on locked and read, both written). So beside ACE's transaction holding
    // that page, LibRed's UPDATE waits for it and goes on from the page as ACE's COMMIT left it: ACE's change to another
    // row of the page is kept.
    [Fact]
    public void LibReds_UPDATE_of_a_relocated_row_waits_for_the_page_ACE_holds_and_keeps_ACEs_change_to_it()
    {
        string path = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        try
        {
            using JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default);
            var engine = new QueryEngine(database);
            int neighbour = CreateRelocatedRow(engine);
            Assert.Equal(1, RowA(engine, neighbour));   // the page the row was moved to is cached

            using OleDbConnection ace = AceTestDatabase.Open(path);
            int affected = -1;
            Exception? failure = null;
            var libRed = new Thread(() =>
            {
                try { affected = engine.ExecuteNonQuery("UPDATE R SET A = 5 WHERE Id = 3"); }
                catch (Exception e) { failure = e; }
            });
            using (OleDbTransaction transaction = ace.BeginTransaction())
            {
                Exec(ace, $"UPDATE R SET A = 99 WHERE Id = {neighbour}", transaction);
                libRed.Start();
                Thread.Sleep(400);
                Assert.True(libRed.IsAlive, "LibRed's UPDATE did not wait for the page ACE holds.");   // ACE's value below is what tells a lock taken before the read from one taken at the write
                transaction.Commit();
            }
            libRed.Join();

            Assert.Null(failure);
            Assert.Equal(1, affected);
            Assert.Equal(99, RowA(engine, neighbour));
            Assert.Equal(5, RowA(engine, 3));
            TestDatabases.AwaitDeferredWrite(database);
            Assert.True(TestDatabases.WaitUntil(TestDatabases.AceSees, () => AceRowA(ace, 3) == 5), "ACE did not read LibRed's update.");
            Assert.Equal(99, AceRowA(ace, neighbour));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // The other way round: LibRed's UPDATE of a relocated row in a transaction holds the page the row was moved to to
    // COMMIT — a page the UPDATE writes (the same trace), held as ACE holds every page an explicit transaction writes
    // until COMMIT (locking.md §6.2) — so ACE's UPDATE of another row of that page is refused with 3218 until
    // LibRed commits, and then goes ahead on top of LibRed's change. This pins the hold; it is not what tells a lock
    // taken before the read from one taken at the write — inside a transaction both hold the page to COMMIT.
    [Fact]
    public void LibReds_UPDATE_of_a_relocated_row_holds_the_page_it_was_moved_to_against_ACE_until_it_commits()
    {
        string path = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        try
        {
            using JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default);
            var engine = new QueryEngine(database);
            int neighbour = CreateRelocatedRow(engine);

            using OleDbConnection ace = AceTestDatabase.Open(path);
            engine.ExecuteNonQuery("BEGIN TRANSACTION");
            engine.ExecuteNonQuery("UPDATE R SET A = 5 WHERE Id = 3");
            var refused = Assert.Throws<OleDbException>(() => Exec(ace, $"UPDATE R SET A = 99 WHERE Id = {neighbour}"));
            Assert.Equal("3218", refused.Errors[0].SQLState);

            engine.ExecuteNonQuery("COMMIT");
            Exec(ace, $"UPDATE R SET A = 99 WHERE Id = {neighbour}");
            Assert.Equal(5, AceRowA(ace, 3));
            Assert.Equal(99, AceRowA(ace, neighbour));
            Assert.True(TestDatabases.WaitUntil(TestDatabases.AceSees, () => RowA(engine, neighbour) == 99), "LibRed did not read ACE's update.");
            Assert.Equal(5, RowA(engine, 3));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // ACE's own UPDATE of a relocated row that another connection changed after this one read it — the change made where
    // the row was moved to, the pointer's page left as it was: ACE goes on from the row as read under the lock, keeps the
    // other connection's change and writes its own SET on top. Two ACE connections, each a user of its own; the first has
    // both pages cached, and its UPDATE comes within 5 s of its open, before its poll, and 1.5 s after the second's
    // UPDATE — the second's batch written by then, and by its close.
    [Fact]
    public void ACEs_UPDATE_of_a_relocated_row_goes_on_from_the_row_another_user_changed_where_it_was_moved_to()
    {
        string path = TemporaryDatabase.CopyPath(Northwind, "libred-pagelock-ace-");
        try
        {
            using (JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default))
                CreateRelocatedRow(new QueryEngine(database));

            int affected;
            using (OleDbConnection first = AceTestDatabase.Open(path))
            {
                Assert.Equal(new string('p', 255), Scalar(first, "SELECT T1 FROM R WHERE Id = 3"));   // both pages cached
                using (OleDbConnection second = AceTestDatabase.Open(path))
                {
                    Exec(second, "UPDATE R SET T1 = String(255, 'z') WHERE Id = 3");
                    Thread.Sleep(1500);
                }
                using OleDbCommand update = first.CreateCommand();
                update.CommandText = "UPDATE R SET A = 5 WHERE Id = 3";
                affected = update.ExecuteNonQuery();
            }   // the close writes the first's batch
            Assert.Equal(1, affected);

            using OleDbConnection after = AceTestDatabase.Open(path);
            Assert.Equal(new string('z', 255), Scalar(after, "SELECT T1 FROM R WHERE Id = 3"));
            Assert.Equal(5, AceRowA(after, 3));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A table R whose row 3 has been moved out of its full page by LibRed; returns another row on the page it was moved
    // to. The file has it, for ACE to read, when this returns.
    private static int CreateRelocatedRow(QueryEngine engine)
    {
        JetDatabase database = engine.Database;
        engine.ExecuteNonQuery("CREATE TABLE R (Id LONG CONSTRAINT pkR PRIMARY KEY, A LONG, T1 TEXT(255), T2 TEXT(255))");
        for (int id = 1; id <= 50; id++)
            engine.ExecuteNonQuery($"INSERT INTO R (Id, A, T1, T2) VALUES ({id}, 1, String(40, 'x'), String(40, 'y'))");
        engine.ExecuteNonQuery("UPDATE R SET T1 = String(255, 'p'), T2 = String(255, 'q') WHERE Id = 3");
        (int pointer, int moved) = TestDatabases.Relocation(database, "R", 3);
        Assert.NotEqual(pointer, moved);
        int neighbour = database.ReadConsistent(() => Convert.ToInt32(
            database.OpenTable("R").Rows().WithIds().First(r => r.Id.Page == moved).Values[0],
            System.Globalization.CultureInfo.InvariantCulture));
        TestDatabases.AwaitDeferredWrite(database);
        return neighbour;
    }

    private static int RowA(QueryEngine engine, int id) => Convert.ToInt32(
        engine.ExecuteQuery($"SELECT A FROM R WHERE Id = {id}").Rows.Single()[0], System.Globalization.CultureInfo.InvariantCulture);

    private static int AceRowA(OleDbConnection ace, int id) =>
        Convert.ToInt32(Scalar(ace, $"SELECT A FROM R WHERE Id = {id}"), System.Globalization.CultureInfo.InvariantCulture);

    private static void CreateParentsAndChildren(QueryEngine engine)
    {
        engine.ExecuteNonQuery("CREATE TABLE Parents (Id LONG PRIMARY KEY)");
        engine.ExecuteNonQuery("CREATE TABLE Children (Id LONG PRIMARY KEY, ParentId LONG REFERENCES Parents (Id))");
        engine.ExecuteNonQuery("INSERT INTO Parents (Id) VALUES (1)");
        engine.ExecuteNonQuery("INSERT INTO Parents (Id) VALUES (2)");
        TestDatabases.AwaitDeferredWrite(engine.Database);   // the file has it, for ACE to read, ~500 ms after
    }

    // The one page holding the start of a chain written with text no compression shortens.
    private static int ChainFirstPage(string path, char first)
    {
        byte[] file = File.ReadAllBytes(path);
        byte[] needle = System.Text.Encoding.Unicode.GetBytes(new string(first, 2));
        return Assert.Single(Enumerable.Range(1, file.Length / 4096 - 1),
            p => file.AsSpan(p * 4096, 4096).IndexOf(needle) >= 0);
    }

    private static object? Scalar(OleDbConnection ace, string sql)
    {
        using OleDbCommand command = ace.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private const int OtherUser = 5;

    // Values a chain holds (over two pages): text no compression shortens.
    private static readonly string LibRedMemo = new('币', 3000);
    private static readonly string AceMemo = new('市', 3000);

    private static void CreateMemo(QueryEngine engine)
    {
        engine.ExecuteNonQuery("CREATE TABLE M (Id INTEGER PRIMARY KEY, Notes MEMO)");
        engine.ExecuteNonQuery("INSERT INTO M (Id, Notes) VALUES (1, @p)", new Dictionary<string, object?> { ["@p"] = LibRedMemo });
        TestDatabases.AwaitDeferredWrite(engine.Database);   // the file has it, for ACE to read, ~500 ms after
    }

    private static string? Memo(QueryEngine engine) =>
        (string?)engine.ExecuteQuery("SELECT Notes FROM M WHERE Id = 1").Rows.Single()[0];

    private static string? AceMemoValue(OleDbConnection ace)
    {
        using OleDbCommand command = ace.CreateCommand();
        command.CommandText = "SELECT Notes FROM M WHERE Id = 1";
        return (string?)command.ExecuteScalar();
    }

    private static void UpdateMemo(OleDbConnection ace, string value, OleDbTransaction? transaction = null)
    {
        using OleDbCommand command = ace.CreateCommand();
        command.CommandText = "UPDATE M SET Notes = ? WHERE Id = 1";
        command.Transaction = transaction;
        command.Parameters.Add("notes", OleDbType.LongVarWChar).Value = value;
        command.ExecuteNonQuery();
    }

    private static void CreateRows(QueryEngine engine, int count)
    {
        engine.ExecuteNonQuery("CREATE TABLE T (Id INTEGER PRIMARY KEY, A TEXT(20))");
        for (int id = 1; id <= count; id++)
            engine.ExecuteNonQuery($"INSERT INTO T (Id, A) VALUES ({id}, 'row{id}')");
        TestDatabases.AwaitDeferredWrite(engine.Database);   // the file has the last, for ACE to read, ~500 ms after
    }

    private static string[] Values(QueryEngine engine, int count) =>
        [.. engine.ExecuteQuery($"SELECT A FROM T WHERE Id <= {count} ORDER BY Id").Rows.Select(r => (string)r[0]!)];

    private static string? Value(OleDbConnection ace, int id)
    {
        using OleDbCommand command = ace.CreateCommand();
        command.CommandText = $"SELECT A FROM T WHERE Id = {id}";
        return (string?)command.ExecuteScalar();
    }

    private static string[] AceValues(OleDbConnection ace, int count)
    {
        using OleDbCommand command = ace.CreateCommand();
        command.CommandText = $"SELECT A FROM T WHERE Id <= {count} ORDER BY Id";
        using OleDbDataReader reader = command.ExecuteReader();
        var values = new List<string>();
        while (reader.Read()) values.Add(reader.GetString(0));
        return [.. values];
    }

    private static void Exec(OleDbConnection ace, string sql, OleDbTransaction? transaction = null)
    {
        using OleDbCommand command = ace.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        command.ExecuteNonQuery();
    }
}
