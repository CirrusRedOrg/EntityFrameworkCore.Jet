using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using LibRed.Core.Tests;
using LibRed.IO;
using LibRed.Pages;
using LibRed.Storage;
using Xunit;

namespace LibRed.Engine.Tests;

// Statements and ACE's page locks (docs/format/locking.md §4, §6, §8): a writing statement locks each page it changes,
// waits as ACE waits for a page another user holds, and — when it gets the lock only after that user committed — runs
// again on the fresh pages rather than writing over the other user's change. "The other user" is a second JetLockFile
// handle as user 2, which conflicts with LibRed's own exactly as another process's would.
public class PageLockStatementTests
{
    private const string WindowsOnly = "Lock-file locking is Windows-only for now.";
    private const string CurrentlyLocked = "Could not update; currently locked.";
    private const string CouldNotRead = "Could not read the record; currently locked by another user.";
    private const string CouldNotSave = "Could not save; currently locked by another user.";
    private const int OtherUser = 2;
    private const string RowOne = "AAAAAAAAAAAA";
    private const string RowTwo = "ZQXJZQXJZQXJ";

    private static string Northwind => Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb");

    [Fact]
    public void An_UPDATE_of_a_page_another_user_holds_fails_after_the_retries()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        int page = CreateTwoRows(engine, database);

        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, page);
        var wait = Stopwatch.StartNew();
        var refused = Assert.Throws<InvalidOperationException>(
            () => engine.ExecuteNonQuery($"UPDATE T SET A = 'BBBBBBBBBBBB' WHERE Id = 1"));
        wait.Stop();
        Assert.Equal(CurrentlyLocked, refused.Message);
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);
        ReleaseExclusive(other, page);

        AssertNothingLocked(other, copy.Path);
        Assert.Equal(RowOne, ValueOf(engine, 1));
    }

    // Two connections of one process are two Jet users, as ACE's are. ACE, two OLE DB connections in one process
    // (measured, an AutoNumber table with a unique index): the first's INSERT in a transaction draws 1; the second's
    // draws 2 and is refused with 3218 after the retries, 2.2 s or more; after the first's COMMIT the second's INSERT
    // goes ahead and draws 3.
    [Fact]
    public void Another_connections_INSERT_beside_an_open_transaction_is_refused_at_the_statement_and_goes_ahead_after_COMMIT()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase firstDb = OpenLogged(copy.Path);
        var first = new QueryEngine(firstDb);
        first.ExecuteNonQuery("CREATE TABLE N (Id COUNTER PRIMARY KEY, K TEXT(30))");
        first.ExecuteNonQuery("CREATE UNIQUE INDEX UxK ON N (K)");
        // Connected once the table is there, as the second was when ACE was measured: a connection reads the catalog as
        // it connects, and finds a table created after that only at its poll.
        using JetDatabase secondDb = OpenLogged(copy.Path);
        var second = new QueryEngine(secondDb);
        Assert.Equal((1, 2), (firstDb.Channel.UserNumber, secondDb.Channel.UserNumber));
        int Identity(QueryEngine engine) => Convert.ToInt32(engine.ExecuteQuery("SELECT @@IDENTITY").Rows.Single()[0]);

        first.ExecuteNonQuery("BEGIN TRANSACTION");
        first.ExecuteNonQuery("INSERT INTO N (K) VALUES ('first')");
        Assert.Equal(1, Identity(first));

        var wait = Stopwatch.StartNew();
        var refused = Assert.Throws<InvalidOperationException>(() => second.ExecuteNonQuery("INSERT INTO N (K) VALUES ('second')"));
        wait.Stop();
        Assert.Equal(CurrentlyLocked, refused.Message);
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);
        // The first's uncommitted row is not the second's to read, and reading waits for nothing.
        Assert.Empty(second.ExecuteQuery("SELECT Id FROM N").Rows.ToList());

        first.ExecuteNonQuery("COMMIT");
        Assert.Equal(1, second.ExecuteNonQuery("INSERT INTO N (K) VALUES ('second')"));
        Assert.Equal(3, Identity(second));
        // The first has the page cached and reads the second's row once its poll has seen the second's slot move, as
        // ACE's does (measured, this sequence, two connections of one process: 1 at once, then 1 and 3).
        int[] Ids(QueryEngine engine) => [.. engine.ExecuteQuery("SELECT Id FROM N ORDER BY Id").Rows.Select(r => Convert.ToInt32(r[0]))];
        Assert.Equal([1, 3], Ids(second));
        Assert.Equal([1], Ids(first));
        TestDatabases.AwaitPoll(() => Ids(first).Length == 2);
        Assert.Equal([1, 3], Ids(first));

        // Each wrote its own commit slot, and nothing is left locked.
        using JetLockFile other = OtherUserOf(copy.Path);
        AssertNothingLocked(other, copy.Path);
    }

    [Fact]
    public void An_UPDATE_waiting_for_a_page_goes_ahead_once_the_other_user_lets_go()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        int page = CreateTwoRows(engine, database);

        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, page);
        Thread release = OnOwnThread(() =>
        {
            Thread.Sleep(500);
            ReleaseExclusive(other, page);
        });

        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE T SET A = 'BBBBBBBBBBBB' WHERE Id = 1"));
        release.Join();
        Assert.Equal("BBBBBBBBBBBB", ValueOf(engine, 1));
        AssertNothingLocked(other, copy.Path);
    }

    [Fact]
    public void An_UPDATE_that_gets_the_page_after_the_other_users_commit_runs_again_and_keeps_both_changes()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        int page = CreateTwoRows(engine, database);

        // The other user has changed the page and holds it until its deferred write goes out.
        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, page);
        int affected = -1;
        Thread update = OnOwnThread(() => affected = engine.ExecuteNonQuery("UPDATE T SET A = 'BBBBBBBBBBBB' WHERE Id = 1"));

        // LibRed has read the page and is waiting for it. The other user's write lands: row 2, in place, on the page
        // LibRed read; then its slot; then it lets go.
        Thread.Sleep(400);
        Assert.True(update.IsAlive);
        RewriteInFile(copy.Path, RowTwo, "YQXJZQXJZQXJ");
        WriteSlot(copy.Path, OtherUser, (ushort)(Slot(copy.Path, OtherUser) + 1));
        ReleaseExclusive(other, page);

        update.Join();
        Assert.Equal(1, affected);
        Assert.Equal("BBBBBBBBBBBB", ValueOf(engine, 1));
        Assert.Equal("YQXJZQXJZQXJ", ValueOf(engine, 2));
        AssertNothingLocked(other, copy.Path);

        // And so the file says, to a reader that has never seen it. The other user goes first: its handle on the lock
        // file is what stops LibRed's last close deleting it, and nothing else would.
        other.Dispose();
        database.Dispose();
        using JetDatabase fresh = JetDatabase.Open(copy.Path);
        var reader = new QueryEngine(fresh);
        Assert.Equal("BBBBBBBBBBBB", ValueOf(reader, 1));
        Assert.Equal("YQXJZQXJZQXJ", ValueOf(reader, 2));
    }

    // The IN subquery takes U's table lock only after the statement has read row 1 of T. The other user changes row 1
    // meanwhile and moves its slot: the statement copies the row as it had read it, as ACE's does (measured, ACE 16,
    // this statement on these tables: with T read before, U's table-read range held by another user who changes row 1
    // and moves a slot before letting go, R holds 'AAAAAAAAAAAA'; ACE reads the new row once its poll has seen the
    // slot move).
    [Fact]
    public void A_statement_waiting_for_a_table_copies_a_row_it_had_read_as_it_read_it()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        CreateTwoRows(engine, database);
        engine.ExecuteNonQuery("CREATE TABLE U (Id INTEGER)");
        engine.ExecuteNonQuery("INSERT INTO U (Id) VALUES (1)");
        engine.ExecuteNonQuery("CREATE TABLE R (A TEXT(20))");

        // The other user is changing U's design, and holds its table-read range until it has written.
        using JetLockFile other = OtherUserOf(copy.Path);
        (long offset, long length) = JetLockLayout.ExclusiveRange(JetLockRegion.TableRead, CatalogDefinition(database, "U"), OtherUser);
        Assert.True(other.TryLock(offset, length));
        int affected = -1;
        Thread insert = OnOwnThread(() =>
            affected = engine.ExecuteNonQuery("INSERT INTO R (A) SELECT A FROM T WHERE Id IN (SELECT Id FROM U)"));

        Thread.Sleep(400);
        Assert.True(insert.IsAlive);
        RewriteInFile(copy.Path, RowOne, "BAAAAAAAAAAA");
        WriteSlot(copy.Path, OtherUser, (ushort)(Slot(copy.Path, OtherUser) + 1));
        other.Unlock(offset, length);

        insert.Join();
        Assert.Equal(1, affected);
        Assert.Equal([RowOne], engine.ExecuteQuery("SELECT A FROM R").Rows.Select(r => (string?)r[0]).ToArray());
        AssertNothingLocked(other, copy.Path);
    }

    // An EXEC's argument is read from S before the stored UPDATE begins, which then waits for T's page and gets it only
    // after the other user has changed both T's row 2 and S's row. The UPDATE goes on with the argument as it was read,
    // on the page as the lock reads it, as a stored query goes on as it was looked up (the test below, measured). A
    // subquery as an EXEC's argument is LibRed's own: ACE refuses it ("Syntax error in parameters clause", measured),
    // so there is no ACE statement to hold this one to.
    [Fact]
    public void An_EXEC_whose_stored_query_waits_for_a_page_runs_on_the_argument_it_read()
    {
        const string before = "SQSQSQSQSQSQ", after = "TQSQSQSQSQSQ";
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        int page = CreateTwoRows(engine, database);
        engine.ExecuteNonQuery("CREATE TABLE S (Id INTEGER, A TEXT(20))");
        engine.ExecuteNonQuery($"INSERT INTO S (Id, A) VALUES (1, '{before}')");
        engine.ExecuteNonQuery("CREATE PROCEDURE SetA p TEXT AS UPDATE T SET A = p WHERE Id = 1");

        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, page);
        int affected = -1;
        Thread exec = OnOwnThread(() => affected = engine.ExecuteNonQuery("EXEC SetA (SELECT A FROM S WHERE Id = 1)"));

        Thread.Sleep(400);
        Assert.True(exec.IsAlive);
        RewriteInFile(copy.Path, RowTwo, "YQXJZQXJZQXJ");
        RewriteInFile(copy.Path, before, after);
        WriteSlot(copy.Path, OtherUser, (ushort)(Slot(copy.Path, OtherUser) + 1));
        ReleaseExclusive(other, page);

        exec.Join();
        Assert.Equal(1, affected);
        Assert.Equal(before, ValueOf(engine, 1));
        Assert.Equal("YQXJZQXJZQXJ", ValueOf(engine, 2));
        AssertNothingLocked(other, copy.Path);
    }

    // A stored action query run by name is looked up before the UPDATE it holds waits for T's page, which it gets only
    // after the other user has changed T's row 2 and the stored query itself — the value it sets, where the catalog
    // keeps it. It goes on with the query as it read it, on the page as the lock reads it, as ACE's does (measured,
    // ACE 16, EXEC SetB on these tables with the page held, row 2 and the stored text changed and a slot moved before
    // the page was let go: 1 row, row 1 'BQBQBQBQBQBQ', row 2 'YQXJZQXJZQXJ').
    [Fact]
    public void A_stored_action_query_that_waits_for_a_page_runs_as_it_was_looked_up()
    {
        const string before = "BQBQBQBQBQBQ", after = "CQBQBQBQBQBQ";
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        int page = CreateTwoRows(engine, database);
        engine.ExecuteNonQuery($"CREATE PROCEDURE SetB AS UPDATE T SET A = '{before}' WHERE Id = 1");

        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, page);
        int affected = -1;
        Thread run = OnOwnThread(() => affected = engine.ExecuteStoredActionQuery("SetB"));

        Thread.Sleep(400);
        Assert.True(run.IsAlive);
        RewriteInFile(copy.Path, RowTwo, "YQXJZQXJZQXJ");
        RewriteInFile(copy.Path, before, after);
        WriteSlot(copy.Path, OtherUser, (ushort)(Slot(copy.Path, OtherUser) + 1));
        ReleaseExclusive(other, page);

        run.Join();
        Assert.Equal(1, affected);
        Assert.Equal(before, ValueOf(engine, 1));
        Assert.Equal("YQXJZQXJZQXJ", ValueOf(engine, 2));
        AssertNothingLocked(other, copy.Path);
    }

    // A statement goes on from the page it reads under the lock, as ACE's does (measured, ACE 16, locking.md §9.3: for a
    // row an UPDATE found through its cache and another user changed before the page's lock was got, the SET is
    // evaluated on the row as read — SET N = N & '!' over another user's 'bbb' gives 'bbb!' — and a row changed so that
    // the WHERE no longer matches is passed over, nothing written, 0 records).
    [Theory]
    [InlineData("UPDATE T SET A = A & '!' WHERE Id = 1", 1, "BAAAAAAAAAAA!")]
    [InlineData("UPDATE T SET A = 'CCCCCCCCCCCC' WHERE A = 'AAAAAAAAAAAA'", 0, "BAAAAAAAAAAA")]
    public void An_UPDATE_that_waited_for_its_rows_page_goes_on_from_the_row_as_read(string update, int records, string rowOne)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        int page = CreateTwoRows(engine, database);
        Assert.Equal(RowOne, ValueOf(engine, 1));   // the page is cached

        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, page);
        int affected = -1;
        Thread run = OnOwnThread(() => affected = engine.ExecuteNonQuery(update));

        Thread.Sleep(400);
        Assert.True(run.IsAlive);
        RewriteInFile(copy.Path, RowOne, "BAAAAAAAAAAA");
        WriteSlot(copy.Path, OtherUser, (ushort)(Slot(copy.Path, OtherUser) + 1));
        ReleaseExclusive(other, page);

        run.Join();
        Assert.Equal(records, affected);
        Assert.Equal(rowOne, ValueOf(engine, 1));
        Assert.Equal(RowTwo, ValueOf(engine, 2));
        TestDatabases.AwaitDeferredWrite(database);
        AssertNothingLocked(other, copy.Path);
    }

    // Both of those on one page (measured, ACE 16, this table and these statements, two connections of one process, the
    // first having read the table): of two rows an UPDATE found through its cache, the one another user changed so that
    // the WHERE no longer matches is passed over, and the one changed so that it still matches is written from the row
    // as read — 1 record, the first row passed over or the second.
    [Theory]
    [InlineData("XXXXXXXXXXXX", "ZZZZZZZZZZZZ", "XXXXXXXXXXXX", "ZZZZZZZZZZZZ!")]
    [InlineData("ZZZZZZZZZZZZ", "XXXXXXXXXXXX", "ZZZZZZZZZZZZ!", "XXXXXXXXXXXX")]
    public void An_UPDATE_passing_over_one_row_of_a_page_writes_the_other_from_the_row_as_read(
        string otherSetsOne, string otherSetsTwo, string rowOne, string rowTwo)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        int page = CreateTwoRows(engine, database);
        Assert.Equal(RowOne, ValueOf(engine, 1));   // the page is cached

        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, page);
        int affected = -1;
        Thread run = OnOwnThread(() => affected = engine.ExecuteNonQuery("UPDATE T SET A = A & '!' WHERE A <> 'XXXXXXXXXXXX'"));

        Thread.Sleep(400);
        Assert.True(run.IsAlive);
        RewriteInFile(copy.Path, RowOne, otherSetsOne);
        RewriteInFile(copy.Path, RowTwo, otherSetsTwo);
        WriteSlot(copy.Path, OtherUser, (ushort)(Slot(copy.Path, OtherUser) + 1));
        ReleaseExclusive(other, page);

        run.Join();
        Assert.Equal(1, affected);
        Assert.Equal(rowOne, ValueOf(engine, 1));
        Assert.Equal(rowTwo, ValueOf(engine, 2));
        TestDatabases.AwaitDeferredWrite(database);
        AssertNothingLocked(other, copy.Path);
    }

    // A statement that locked its rows' page and then failed lets go of it as it fails, on its own and inside a
    // transaction (measured, ACE 16, locking.md §6.4).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_statement_that_locked_its_rows_and_failed_lets_go_of_their_page_at_once(bool inTransaction)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        int page = CreateTwoRows(engine, database);
        TestDatabases.AwaitDeferredWrite(database);
        using JetLockFile other = OtherUserOf(copy.Path);

        if (inTransaction) engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.ThrowsAny<Exception>(() => engine.ExecuteNonQuery("UPDATE T SET Id = 2 WHERE Id >= 1"));
        Assert.True(ExclusiveIsFree(other, page));
        if (inTransaction) engine.ExecuteNonQuery("COMMIT");

        AssertNothingLocked(other, copy.Path);
        Assert.Equal(RowOne, ValueOf(engine, 1));
        Assert.Equal(RowTwo, ValueOf(engine, 2));
    }

    // And one that succeeded in a transaction holds its rows' page to COMMIT (locking.md §6.4, §8.4).
    [Fact]
    public void A_transaction_holds_the_page_of_the_rows_a_statement_wrote_until_COMMIT()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        int page = CreateTwoRows(engine, database);
        TestDatabases.AwaitDeferredWrite(database);
        using JetLockFile other = OtherUserOf(copy.Path);

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Equal(2, engine.ExecuteNonQuery("UPDATE T SET A = A & '!'"));
        Assert.False(ExclusiveIsFree(other, page));

        engine.ExecuteNonQuery("COMMIT");
        AssertNothingLocked(other, copy.Path);
        Assert.Equal(RowOne + "!", ValueOf(engine, 1));
    }

    // And for a row another user deleted (measured, ACE 16, locking.md §9.3): an UPDATE fails with 3197; a DELETE reports
    // the row deleted and writes nothing. The other user is a second connection of the process, whose DELETE holds the
    // page until its deferred write has gone out, while the first has the page cached with the row in it.
    [Theory]
    [InlineData("UPDATE T SET A = 'CCCCCCCCCCCC' WHERE Id = 1", true)]
    [InlineData("DELETE FROM T WHERE Id = 1", false)]
    public void A_row_another_user_deleted_is_refused_an_UPDATE_and_counted_by_a_DELETE(string statement, bool refused)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase firstDb = OpenLogged(copy.Path);
        var first = new QueryEngine(firstDb);
        CreateTwoRows(first, firstDb);
        using JetDatabase secondDb = OpenLogged(copy.Path);
        var second = new QueryEngine(secondDb);
        Assert.Equal(RowOne, ValueOf(first, 1));   // the first has the page cached

        Assert.Equal(1, second.ExecuteNonQuery("DELETE FROM T WHERE Id = 1"));
        if (refused)
        {
            var gone = Assert.Throws<InvalidOperationException>(() => first.ExecuteNonQuery(statement));
            Assert.Equal("The Microsoft Access database engine stopped the process because you and another user are "
                + "attempting to change the same data at the same time.", gone.Message);
        }
        else Assert.Equal(1, first.ExecuteNonQuery(statement));

        TestDatabases.AwaitDeferredWrite(firstDb);
        Assert.Equal([RowTwo], second.ExecuteQuery("SELECT A FROM T").Rows.Select(r => (string?)r[0]).ToArray());
        using JetLockFile other = OtherUserOf(copy.Path);
        AssertNothingLocked(other, copy.Path);
    }

    // The same where the other connection's DELETE emptied the rows' page, which it gave back: a row on a released page is
    // a deleted one (measured, ACE 16, two connections, this table, these rows and statements). The statements after it
    // meet the page as read under its lock, the index still the cached one: a scan finds the 7 rows left, as ACE's does;
    // through the index ACE fails with 3167 where LibRed passes the entries over (locking.md §11.3).
    [Theory]
    [InlineData("UPDATE G SET T2 = 'z' WHERE Id = 9", true)]
    [InlineData("DELETE FROM G WHERE Id = 9", false)]
    public void A_row_on_a_page_another_connection_gave_back_is_a_deleted_row(string statement, bool refused)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase earlier = JetDatabase.Open(copy.Path, JetOpenMode.Default)) CreateGivenBack(new QueryEngine(earlier));
        using JetDatabase firstDb = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        using JetDatabase secondDb = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var first = new QueryEngine(firstDb);
        Assert.Single(first.ExecuteQuery("SELECT T1 FROM G WHERE Id = 9").Rows);
        Assert.Equal(9, first.ExecuteQuery("SELECT Id FROM G WHERE T1 > ''").Rows.Count());
        int page = PageOfRow(firstDb, "G", 10);

        Assert.Equal(2, new QueryEngine(secondDb).ExecuteNonQuery("DELETE FROM G WHERE Id IN (9, 10)"));
        TestDatabases.AwaitDeferredWrite(secondDb);
        Assert.Equal(PageType.ReleasedDataPage, PageHeader.ReadType(TestDatabases.ReadPage(copy.Path, page)));

        if (refused)
        {
            var gone = Assert.Throws<InvalidOperationException>(() => first.ExecuteNonQuery(statement));
            Assert.Equal("The Microsoft Access database engine stopped the process because you and another user are "
                + "attempting to change the same data at the same time.", gone.Message);
        }
        else Assert.Equal(1, first.ExecuteNonQuery(statement));

        Assert.Empty(first.ExecuteQuery("SELECT T1 FROM G WHERE Id = 10").Rows);
        Assert.Equal(7, first.ExecuteQuery("SELECT Id FROM G WHERE T1 > ''").Rows.Count());
        Assert.Equal([7, 8], first.ExecuteQuery("SELECT Id FROM G WHERE Id BETWEEN 7 AND 10").Rows.Select(r => (int)r[0]!).ToArray());
        TestDatabases.AwaitDeferredWrite(firstDb);
        using JetLockFile other = OtherUserOf(copy.Path);
        AssertNothingLocked(other, copy.Path);
    }

    // A row and the page its Memo is on, of two times (measured, ACE 16, two connections, this table, these rows and
    // statements, the file calls traced; locking.md §9.3). The first connection has read the table; the other has then
    // changed rows 2 and 9, and the first's UPDATE of row 1 has read row 2's page again, and not row 9's. Row 2's new
    // Memo is not in the long-value page as cached: the page is read again under its shared byte and has it. Row 9's old
    // one is then no longer there: the cache is dropped and the row read again — replaced, set to Null, or deleted, which
    // fails with 3167. ACE returns the new Memo beside the columns it had read of the old row; LibRed, by its owner's
    // choice, the row as read again.
    [Theory]
    [InlineData("UPDATE L SET K = 'new', M = String(150, 'z') WHERE Id = 9", "1,mine,51;2,k2,140;3,k3,53;4,k4,54;5,k5,55;6,k6,56;7,k7,57;8,k8,58;9,new,150;10,k10,60")]
    [InlineData("UPDATE L SET K = 'new', M = Null WHERE Id = 9", "1,mine,51;2,k2,140;3,k3,53;4,k4,54;5,k5,55;6,k6,56;7,k7,57;8,k8,58;9,new,;10,k10,60")]
    [InlineData("DELETE FROM L WHERE Id = 9", null)]
    public void A_row_whose_Memo_another_connection_replaced_is_read_again_whole(string other, string? rows)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase firstDb = OpenMemosChangedSince(copy.Path, out JetDatabase secondDb, other);
        using JetDatabase second = secondDb;
        var first = new QueryEngine(firstDb);
        string Read(string sql) => string.Join(";", first.ExecuteQuery(sql).Rows.Select(r => string.Join(",", r)));

        const string scan = "SELECT Id, K, Len(M) FROM L";
        if (rows is null)
        {
            Assert.Equal("Record is deleted.", Assert.Throws<InvalidOperationException>(() => Read(scan)).Message);
            rows = "1,mine,51;2,k2,140;3,k3,53;4,k4,54;5,k5,55;6,k6,56;7,k7,57;8,k8,58;10,k10,60";
        }
        else Assert.Equal(rows, Read(scan));
        Assert.Equal(rows, Read(scan));
    }

    // The writes that read such a Memo, each on the first connection as above: in the WHERE, an UPDATE and a DELETE reach
    // both rows; in the SET, and where the SET replaces the Memo, row 2 alone, its page locked first (measured as above).
    [Theory]
    [InlineData("UPDATE L SET F = 'w' WHERE M LIKE 'z%'", 2, "1,mine,51;2,new,150;9,new,150")]
    [InlineData("DELETE FROM L WHERE M LIKE 'z%'", 2, "1,mine,51")]
    [InlineData("UPDATE L SET F = Left(M, 3) WHERE Id = 2", 1, "1,mine,51;2,new,150;9,new,150")]
    [InlineData("UPDATE L SET M = 'own' WHERE Id = 2", 1, "1,mine,51;2,new,3;9,new,150")]
    [InlineData("DELETE FROM L WHERE Id = 2", 1, "1,mine,51;9,new,150")]
    public void A_write_reading_a_Memo_another_connection_replaced_reads_it_again(string statement, int affected, string rows)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase firstDb = OpenMemosChangedSince(copy.Path, out JetDatabase secondDb,
            "UPDATE L SET K = 'new', M = String(150, 'z') WHERE Id = 9", "UPDATE L SET K = 'new', M = String(150, 'z') WHERE Id = 2"))
        using (secondDb)
            Assert.Equal(affected, new QueryEngine(firstDb).ExecuteNonQuery(statement));

        using JetDatabase reopened = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        Assert.Equal(rows, string.Join(";", new QueryEngine(reopened)
            .ExecuteQuery("SELECT Id, K, Len(M) FROM L WHERE Id IN (1, 2, 9) ORDER BY Id").Rows.Select(r => string.Join(",", r))));
        TestDatabases.AssertPageOwnership(reopened);
    }

    // The page such a Memo is looked for on held by another user: one round of retries, and then a row being fetched is
    // read with no lock — the Memo is there — where an UPDATE reading it fails with 3624 (measured as above).
    [Theory]
    [InlineData("SELECT K, M FROM L WHERE Id = 2", false)]
    [InlineData("UPDATE L SET F = 'w' WHERE M LIKE 'w%'", true)]
    [InlineData("UPDATE L SET F = Left(M, 3) WHERE Id = 2", true)]
    public void A_Memo_looked_for_again_on_a_page_another_user_holds_is_fetched_and_refused_to_an_UPDATE(string statement, bool refused)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase firstDb = OpenMemosChangedSince(copy.Path, out JetDatabase secondDb);
        using JetDatabase second = secondDb;
        var first = new QueryEngine(firstDb);
        int pages = FileBytes(copy.Path).Length / PageSize(copy.Path);
        int page = Assert.Single(Enumerable.Range(1, pages - 1), p => TestDatabases.ReadPage(copy.Path, p) is var bytes
            && bytes.AsSpan(4, 4).SequenceEqual("LVAL"u8) && bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(new string('w', 140))) >= 0);
        TestDatabases.AwaitDeferredWrite(firstDb);
        using JetLockFile other = OtherUserOf(copy.Path);

        HoldExclusive(other, page);
        var wait = Stopwatch.StartNew();
        if (refused)
            Assert.Equal(CouldNotRead, Assert.Throws<InvalidOperationException>(() => first.ExecuteNonQuery(statement)).Message);
        else Assert.Equal(new string('w', 140), Assert.Single(first.ExecuteQuery(statement).Rows)[1]);
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 3500);
        ReleaseExclusive(other, page);
    }

    // A row moved out of its page, its pointer and the page it was moved to of two times (measured, ACE 16, two
    // connections, this table, these rows and statements): just moved, the pointer newer than the page; and the page
    // newer than the pointer, the row there changed, moved back, or deleted, which fails with 3167.
    [Theory]
    [InlineData(false, "UPDATE R SET K = 'new', F2 = String(200, 'g') WHERE Id = 3", 1, "3,new,200")]
    [InlineData(true, "UPDATE R SET K = 'new', F2 = String(150, 'h') WHERE Id = 3", 17, "3,new,150")]
    [InlineData(true, "UPDATE R SET K = 'new', F1 = 'x', F2 = Null WHERE Id = 3", 17, "3,new,")]
    [InlineData(true, "DELETE FROM R WHERE Id = 3", 17, null)]
    public void A_moved_row_another_connection_changed_is_read_again_whole(bool moved, string other, int own, string? row)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase earlier = JetDatabase.Open(copy.Path, JetOpenMode.Default))
        {
            var setup = new QueryEngine(earlier);
            setup.ExecuteNonQuery("CREATE TABLE R (Id LONG CONSTRAINT pkR PRIMARY KEY, K TEXT(20), F1 TEXT(255), F2 TEXT(255))");
            for (int i = 1; i <= 18; i++) setup.ExecuteNonQuery($"INSERT INTO R (Id, K, F1) VALUES ({i}, 'k{i}', String(220, 'f'))");
            if (moved) setup.ExecuteNonQuery("UPDATE R SET F2 = String(200, 'g') WHERE Id = 3");
        }

        foreach (string where in new[] { "", " WHERE Id = 3" })
        {
            using var run = TemporaryDatabase.CopyOf(copy.Path, "libred-stmtlock-");
            using JetDatabase firstDb = JetDatabase.Open(run.Path, JetOpenMode.Default);
            using JetDatabase secondDb = JetDatabase.Open(run.Path, JetOpenMode.Default);
            var first = new QueryEngine(firstDb);
            string sql = "SELECT Id, K, Len(F2) FROM R" + where;
            string[] Read() => [.. first.ExecuteQuery(sql).Rows.Select(r => string.Join(",", r))];
            Assert.Equal(18, first.ExecuteQuery("SELECT Id, F1, F2 FROM R").Rows.Count());
            Assert.Single(first.ExecuteQuery("SELECT K FROM R WHERE Id = 3").Rows);
            Assert.Equal(1, new QueryEngine(secondDb).ExecuteNonQuery(other));
            TestDatabases.AwaitDeferredWrite(secondDb);
            Assert.Equal(1, first.ExecuteNonQuery($"UPDATE R SET K = 'mine' WHERE Id = {own}"));

            if (row is null)
            {
                Assert.Equal("Record is deleted.", Assert.Throws<InvalidOperationException>(() => Read()).Message);
                Assert.DoesNotContain(Read(), r => r.StartsWith("3,", StringComparison.Ordinal));
            }
            else
            {
                string[] read = Read();
                Assert.Equal(where.Length == 0 ? 18 : 1, read.Length);
                Assert.Contains(row, read);
            }
        }
    }

    // A row whose Memo the file itself does not have is damaged, and is said to be, by a Jet user too: the row read again
    // from the file is no better.
    [Fact]
    public void A_Memo_missing_from_the_file_is_damage_to_a_shared_connection_too()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase firstDb = OpenMemosChangedSince(copy.Path, out JetDatabase secondDb)) secondDb.Dispose();
        int pages = FileBytes(copy.Path).Length / PageSize(copy.Path);
        int page = Assert.Single(Enumerable.Range(1, pages - 1), p => TestDatabases.ReadPage(copy.Path, p) is var bytes
            && bytes.AsSpan(4, 4).SequenceEqual("LVAL"u8) && bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(new string('w', 140))) >= 0);
        byte[] damaged = TestDatabases.ReadPage(copy.Path, page);
        damaged[14 + 2 * 9 + 1] |= 0xC0;   // the slot of row 10's Memo, the tenth stored: deleted
        TestDatabases.WritePage(copy.Path, page, damaged);

        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        foreach (string sql in new[] { "SELECT Id, M FROM L", "SELECT M FROM L WHERE Id = 10" })
            Assert.Contains("targets a deleted", Assert.Throws<InvalidDataException>(() => engine.ExecuteQuery(sql).Rows.ToList()).Message);
        Assert.Single(engine.ExecuteQuery("SELECT M FROM L WHERE Id = 9").Rows);
    }

    // A row put on a page another connection has added to the table since this one read the table's owned-pages map: the
    // free-pages map, on a bitmap page of its own, is read again under its lock and leads to the page, and the owned map is
    // not. ACE's scans leave such a row of its own out until its poll (measured, locking.md §9.3); by the owner's choice
    // LibRed's do not.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_row_inserted_on_a_page_another_connection_added_is_in_the_connections_next_scan(bool transaction)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        static string Insert(int id) => $"INSERT INTO R (Id, F1, F2) VALUES ({id}, String(250, 'f'), String(250, 'g'))";
        using (JetDatabase earlier = JetDatabase.Open(copy.Path, JetOpenMode.Default))
        {
            var setup = new QueryEngine(earlier);
            setup.ExecuteNonQuery("CREATE TABLE R (Id LONG CONSTRAINT pkR PRIMARY KEY, F1 TEXT(255), F2 TEXT(255))");
            setup.ExecuteNonQuery("BEGIN TRANSACTION");
            for (int i = 1; i <= 701; i++) setup.ExecuteNonQuery(Insert(i));   // past page 512, where the free map starts again
            setup.ExecuteNonQuery("COMMIT");
            setup.ExecuteNonQuery("DELETE FROM R WHERE Id = 1");   // a page below that start: the map turns reference form
        }

        using JetDatabase firstDb = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        using JetDatabase secondDb = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var first = new QueryEngine(firstDb);
        var second = new QueryEngine(secondDb);
        int[] Scanned() => [.. first.ExecuteQuery("SELECT Id FROM R WHERE F1 LIKE 'f%'").Rows.Select(r => Convert.ToInt32(r[0])).Order()];
        int[] Owned(JetDatabase database) => database.ReadConsistent(() => database.OpenTable("R").UsageMap.DataPages().ToArray());
        Assert.Equal(700, Scanned().Length);
        int[] before = Owned(firstDb);
        for (int id = 1000; id < 1010 &&Owned(secondDb).Length == before.Length; id++) second.ExecuteNonQuery(Insert(id));
        TestDatabases.AwaitDeferredWrite(secondDb);
        Assert.Equal(before, Owned(firstDb));   // the first has not read the map since
        Assert.Equal((Formats.UsageMapType.Inline, Formats.UsageMapType.Reference), firstDb.ReadConsistent(() =>
        {
            var definition = firstDb.Catalog.FindTable("R")!;
            Formats.UsageMapType Form(int offset)
            {
                (int row, int page) = firstDb.Channel.ReadPageShared(definition.DefinitionPage).ReadRecordPointer(offset);
                return Storage.UsageMap.RecordType(new Storage.UsageMap(firstDb.Channel, definition).ReadRecordAt(row, page));
            }
            return (Form(firstDb.Channel.Format.TdefOwnedPagesOffset), Form(firstDb.Channel.Format.TdefFreePagesOffset));
        }));

        if (transaction) first.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Equal(1, first.ExecuteNonQuery(Insert(2000)));
        Assert.Single(first.ExecuteQuery("SELECT Id FROM R WHERE Id = 2000").Rows);   // by its key
        Assert.Contains(2000, Scanned());
        if (transaction) first.ExecuteNonQuery("COMMIT");
        Assert.Contains(2000, Scanned());
        int added = firstDb.ReadConsistent(() => firstDb.OpenTable("R").Rows().WithIds().Single(r => Convert.ToInt32(r.Values[0]) == 2000).Id.Page);
        Assert.DoesNotContain(added, before);   // it went on the page the second added
    }

    // A Memo another connection has put on pages it added to the column since this one read the column's maps, taken away
    // here — its row found through the cache, and read again under the row's page lock: the pages go from the column's
    // owned-pages map as they are given back, though the map as cached does not have them.
    [Theory]
    [InlineData(1500, "DELETE FROM V WHERE Id = 1")]
    [InlineData(1500, "UPDATE V SET M = Null WHERE Id = 1")]
    [InlineData(5000, "DELETE FROM V WHERE Id = 1")]
    [InlineData(5000, "UPDATE V SET M = Null WHERE Id = 1")]
    public void A_Memo_another_connection_stored_on_new_pages_is_given_back_whole(int length, string statement)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase firstDb = JetDatabase.Open(copy.Path, JetOpenMode.Default))
        {
            var first = new QueryEngine(firstDb);
            first.ExecuteNonQuery("CREATE TABLE V (Id LONG CONSTRAINT pkV PRIMARY KEY, M MEMO)");
            for (int i = 1; i <= 3; i++) first.ExecuteNonQuery($"INSERT INTO V (Id, M) VALUES ({i}, '{new string('a', 1500)}')");
            TestDatabases.AwaitDeferredWrite(firstDb);
            using (JetDatabase secondDb = JetDatabase.Open(copy.Path, JetOpenMode.Default))
            {
                var second = new QueryEngine(secondDb);
                Assert.Equal(1, second.ExecuteNonQuery($"UPDATE V SET M = '{new string('b', length)}' WHERE Id = 1"));
                TestDatabases.AwaitDeferredWrite(secondDb);
                Assert.Equal(1, first.ExecuteNonQuery(statement));
                TestDatabases.AwaitDeferredWrite(firstDb);
            }
        }
        using JetDatabase reopened = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        TestDatabases.AssertPageOwnership(reopened);
        Assert.Equal(2, new QueryEngine(reopened).ExecuteQuery("SELECT Id FROM V WHERE Len(M) = 1500").Rows.Count());
    }

    // The same for an index's pages: the leaves another connection's UPDATE has put the rows' new keys on, emptied here by a
    // DELETE that finds the rows on the data pages. Their keys are neighbours, and the first leaf they empty is one the
    // other connection added.
    [Fact]
    public void Index_pages_another_connection_added_are_given_back_whole()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase firstDb = JetDatabase.Open(copy.Path, JetOpenMode.Default))
        {
            var first = new QueryEngine(firstDb);
            first.ExecuteNonQuery("CREATE TABLE X (Id LONG, G LONG, K TEXT(250))");
            first.ExecuteNonQuery("CREATE INDEX ixK ON X (K)");
            for (int i = 1; i <= 80; i++) first.ExecuteNonQuery($"INSERT INTO X (Id, G, K) VALUES ({i}, {i.ToString()[0]}, '{i:000}{new string('a', 240)}')");
            // Room on every data page: the DELETE below sets no bit of the table's free map, which would read the index's map,
            // on the same page, again.
            Assert.Equal(16, first.ExecuteNonQuery("DELETE FROM X WHERE Id Mod 5 = 0"));
            TestDatabases.AwaitDeferredWrite(firstDb);
            using (JetDatabase secondDb = JetDatabase.Open(copy.Path, JetOpenMode.Default))
            {
                int[] Leaves(JetDatabase database) => database.ReadConsistent(() =>
                {
                    var index = database.Catalog.FindTable("X")!.RealIndexes.Single();
                    return new Storage.UsageMap(database.Channel).PagesInMap(index.UsageMap.Row, index.UsageMap.Page).ToArray();
                });
                int[] before = Leaves(firstDb);
                Assert.Equal(64, new QueryEngine(secondDb).ExecuteNonQuery($"UPDATE X SET K = 'z' & Id & '{new string('b', 240)}'"));
                TestDatabases.AwaitDeferredWrite(secondDb);
                Assert.NotEmpty(Leaves(secondDb).Except(before));
                Assert.Equal(before, Leaves(firstDb));   // the first has not read the map since
                Assert.Equal(9, first.ExecuteNonQuery("DELETE FROM X WHERE G = 1"));
                TestDatabases.AwaitDeferredWrite(firstDb);
            }
        }
        using JetDatabase reopened = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        TestDatabases.AssertPageOwnership(reopened);
        Assert.Equal(55, new QueryEngine(reopened).ExecuteQuery("SELECT Id FROM X WHERE K LIKE 'z%'").Rows.Count());
    }

    // The pages a transaction's own new pages are placed past, reserved by another connection and not written yet, stay that
    // connection's: what it then writes there the transaction reads once it has polled, as it reads any other commit.
    [Fact]
    public void A_transaction_reads_what_another_connection_writes_on_the_reserved_pages_it_stepped_over()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase earlier = JetDatabase.Open(copy.Path, JetOpenMode.Default))
        {
            var setup = new QueryEngine(earlier);
            setup.ExecuteNonQuery("CREATE TABLE M1 (Id LONG CONSTRAINT pkM1 PRIMARY KEY, M MEMO)");
            setup.ExecuteNonQuery("CREATE TABLE M2 (Id LONG CONSTRAINT pkM2 PRIMARY KEY, M MEMO)");
            setup.ExecuteNonQuery("INSERT INTO M1 (Id) VALUES (1)");
            setup.ExecuteNonQuery("INSERT INTO M2 (Id) VALUES (1)");
        }
        using JetDatabase firstDb = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        using JetDatabase secondDb = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var first = new QueryEngine(firstDb);
        var second = new QueryEngine(secondDb);
        static string Insert(string table, int id, char of) => $"INSERT INTO {table} (Id, M) VALUES ({id}, '{new string(of, 5000)}')";

        // Each takes pages until the second's run ends past the file, and the first then goes past it.
        int reserved = 0, pages = 0;
        for (int id = 2; id < 40 && reserved == 0; id++)
        {
            second.ExecuteNonQuery(Insert("M2", id, 'a'));
            TestDatabases.AwaitDeferredWrite(secondDb);
            TestDatabases.Poll(firstDb);
            pages = FileBytes(copy.Path).Length / PageSize(copy.Path);
            first.ExecuteNonQuery("BEGIN TRANSACTION");
            first.ExecuteNonQuery(Insert("M1", id, 'b'));
            reserved = firstDb.Channel.PageCount - pages - 3;   // past the chain's own pages
            if (reserved <= 0)
            {
                reserved = 0;
                first.ExecuteNonQuery("ROLLBACK");
            }
        }
        Assert.True(reserved > 0, "The first connection stepped over no page.");

        Thread.Sleep(1000);   // the first lets the maps go about 500 ms after its INSERT
        second.ExecuteNonQuery(Insert("M2", 100, 'c'));
        TestDatabases.Poll(secondDb);
        Assert.Single(second.ExecuteQuery("SELECT Id FROM M2 WHERE Id = 1").Rows);   // written: the file has the INSERT
        Assert.True(firstDb.InTransaction);
        TestDatabases.Poll(firstDb);
        Assert.Equal(new string('c', 5000), first.ExecuteQuery("SELECT M FROM M2 WHERE Id = 100").Rows.Single()[0]);

        first.ExecuteNonQuery("COMMIT");
        Assert.Equal(new string('c', 5000), first.ExecuteQuery("SELECT M FROM M2 WHERE Id = 100").Rows.Single()[0]);
        TestDatabases.AssertPageOwnership(firstDb);
    }

    // L: ten rows with a Memo each, the Memos on one long-value page, rows 1 to 8 on the first data page and 9 and 10 on
    // the second. Returns a connection that has read it all before the other made its changes — row 2's Memo replaced
    // unless they say otherwise — and has then updated row 1.
    private static JetDatabase OpenMemosChangedSince(string path, out JetDatabase second, string? other = null,
        string last = "UPDATE L SET M = String(140, 'w') WHERE Id = 2")
    {
        using (JetDatabase earlier = JetDatabase.Open(path, JetOpenMode.Default))
        {
            var setup = new QueryEngine(earlier);
            setup.ExecuteNonQuery("CREATE TABLE L (Id LONG CONSTRAINT pkL PRIMARY KEY, K TEXT(20), F TEXT(255), M MEMO)");
            for (int i = 1; i <= 10; i++)
                setup.ExecuteNonQuery($"INSERT INTO L (Id, K, F, M) VALUES ({i}, 'k{i}', String(220, 'f'), String({50 + i}, 'm'))");
        }
        JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default);
        second = JetDatabase.Open(path, JetOpenMode.Default);
        var first = new QueryEngine(database);
        Assert.Equal(10, first.ExecuteQuery("SELECT Id, K, M FROM L ORDER BY Id").Rows.Count());
        Assert.Equal(PageOfRow(database, "L", 1), PageOfRow(database, "L", 2));
        Assert.NotEqual(PageOfRow(database, "L", 1), PageOfRow(database, "L", 9));
        var engine = new QueryEngine(second);
        if (other is not null) Assert.Equal(1, engine.ExecuteNonQuery(other));
        Assert.Equal(1, engine.ExecuteNonQuery(last));
        TestDatabases.AwaitDeferredWrite(second);
        Assert.Equal(1, first.ExecuteNonQuery("UPDATE L SET K = 'mine' WHERE Id = 1"));
        return database;
    }

    // G: eight rows fill its first data page, the first of them deleted, and rows 9 and 10 are alone on its second, which
    // a DELETE of the two gives back.
    private static void CreateGivenBack(QueryEngine engine)
    {
        engine.ExecuteNonQuery("CREATE TABLE G (Id LONG CONSTRAINT pkG PRIMARY KEY, T1 TEXT(255), T2 TEXT(255))");
        for (int i = 1; i <= 10; i++) engine.ExecuteNonQuery($"INSERT INTO G (Id, T1) VALUES ({i}, String(240, 'a'))");
        engine.ExecuteNonQuery("DELETE FROM G WHERE Id = 1");
    }

    // A DELETE does not ask its WHERE again of a row another user changed before the row's page was locked (measured,
    // ACE 16, these statements, two connections of one process, the first having read the table: its DELETE … WHERE
    // A = 10 deletes the row whose A the other had set to 11, 1 record, and then finds no row of A = 20, the other
    // having deleted it: 0 records).
    [Fact]
    public void A_DELETE_deletes_the_row_it_found_though_another_connection_changed_it_since()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase mainDb = OpenLogged(copy.Path);
        var main = new QueryEngine(mainDb);
        main.ExecuteNonQuery("CREATE TABLE K (Id LONG CONSTRAINT pkK PRIMARY KEY, A LONG, N TEXT(20))");
        for (int i = 1; i <= 6; i++) main.ExecuteNonQuery($"INSERT INTO K (Id, A, N) VALUES ({i}, {i}0, 'n{i}')");
        Assert.Single(main.ExecuteQuery("SELECT 1").Rows);   // written: the file has them
        using JetDatabase firstDb = OpenLogged(copy.Path);
        var first = new QueryEngine(firstDb);
        Assert.Equal(6, first.ExecuteQuery("SELECT Id, A, N FROM K ORDER BY Id").Rows.Count());

        Assert.Equal(1, main.ExecuteNonQuery("UPDATE K SET A = 11 WHERE Id = 1"));
        Assert.Equal(1, main.ExecuteNonQuery("DELETE FROM K WHERE Id = 2"));
        Assert.Single(main.ExecuteQuery("SELECT 1").Rows);   // written: the file has them

        Assert.Equal(1, first.ExecuteNonQuery("DELETE FROM K WHERE A = 10"));
        Assert.Equal(0, first.ExecuteNonQuery("DELETE FROM K WHERE A = 20"));
        Assert.Equal([3, 4, 5, 6], first.ExecuteQuery("SELECT Id FROM K ORDER BY Id").Rows.Select(r => (int)r[0]!).ToArray());
    }

    // A page whose lock was refused is read from the file from then on, before the poll (measured, ACE 16, these
    // statements, two connections of one process: the first reads n1 while its cache is behind, is refused the page the
    // other holds in a transaction with 3218, and then reads main1, which the other had committed before it took the
    // lock, and not main2, which it has not committed).
    [Fact]
    public void A_page_refused_its_lock_is_read_from_the_file_from_then_on()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase mainDb = OpenLogged(copy.Path);
        var main = new QueryEngine(mainDb);
        main.ExecuteNonQuery("CREATE TABLE K (Id LONG CONSTRAINT pkK PRIMARY KEY, A LONG, N TEXT(20))");
        for (int i = 1; i <= 3; i++) main.ExecuteNonQuery($"INSERT INTO K (Id, A, N) VALUES ({i}, {i}0, 'n{i}')");
        Assert.Single(main.ExecuteQuery("SELECT 1").Rows);   // written: the file has them
        using JetDatabase firstDb = OpenLogged(copy.Path);
        var first = new QueryEngine(firstDb);
        string[] Names() => [.. first.ExecuteQuery("SELECT N FROM K ORDER BY Id").Rows.Select(r => (string)r[0]!)];
        Assert.Equal(["n1", "n2", "n3"], Names());

        Assert.Equal(1, main.ExecuteNonQuery("UPDATE K SET N = 'main1' WHERE Id = 1"));
        Assert.Single(main.ExecuteQuery("SELECT 1").Rows);   // written: the file has it
        mainDb.BeginNested();
        Assert.Equal(1, main.ExecuteNonQuery("UPDATE K SET N = 'main2' WHERE Id = 2"));

        Assert.Equal(["n1", "n2", "n3"], Names());
        var refused = Assert.Throws<InvalidOperationException>(() => first.ExecuteNonQuery("UPDATE K SET N = 'first' WHERE Id = 3"));
        Assert.Equal("Could not update; currently locked.", refused.Message);
        Assert.Equal(["main1", "n2", "n3"], Names());
        mainDb.CommitNested();
    }

    // A unique key is looked for in the index as read under the write's locks (measured, ACE 16, these statements, two
    // connections of one process, the first having read the table and sought in its index): a key the other inserted
    // since is a duplicate to the first's UPDATE and INSERT, and a key the other deleted since can be taken by both.
    [Fact]
    public void A_unique_key_another_connection_added_or_removed_is_met_under_the_index_lock()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase mainDb = OpenLogged(copy.Path);
        var main = new QueryEngine(mainDb);
        main.ExecuteNonQuery("CREATE TABLE K (Id LONG CONSTRAINT pkK PRIMARY KEY, A LONG, N TEXT(20))");
        for (int i = 1; i <= 5; i++) main.ExecuteNonQuery($"INSERT INTO K (Id, A, N) VALUES ({i}, {i}0, 'n{i}')");
        Assert.Single(main.ExecuteQuery("SELECT 1").Rows);   // written: the file has them
        using JetDatabase firstDb = OpenLogged(copy.Path);
        var first = new QueryEngine(firstDb);
        string[] Rows() => [.. first.ExecuteQuery("SELECT Id, A, N FROM K ORDER BY Id").Rows.Select(r => string.Join(",", r))];
        Assert.Equal(5, Rows().Length);
        Assert.Single(first.ExecuteQuery("SELECT Id FROM K WHERE Id = 3").Rows);

        Assert.Equal(1, main.ExecuteNonQuery("INSERT INTO K (Id, A, N) VALUES (8, 80, 'n8')"));
        Assert.Equal(1, main.ExecuteNonQuery("DELETE FROM K WHERE Id = 4"));
        Assert.Equal(1, main.ExecuteNonQuery("DELETE FROM K WHERE Id = 5"));
        Assert.Single(main.ExecuteQuery("SELECT 1").Rows);   // written: the file has them

        Assert.Throws<ConstraintViolationException>(() => first.ExecuteNonQuery("UPDATE K SET Id = 8 WHERE Id = 1"));
        Assert.Equal(1, first.ExecuteNonQuery("UPDATE K SET Id = 5 WHERE Id = 2"));
        Assert.Equal(1, first.ExecuteNonQuery("INSERT INTO K (Id, A, N) VALUES (4, 41, 'x4')"));
        Assert.Throws<ConstraintViolationException>(() => first.ExecuteNonQuery("INSERT INTO K (Id, A, N) VALUES (8, 81, 'x8')"));
        string[] expected = ["1,10,n1", "3,30,n3", "4,41,x4", "5,20,n2", "8,80,n8"];
        Assert.Equal(expected, Rows());
        TestDatabases.Poll(firstDb);
        Assert.Equal(expected, Rows());
    }

    [Fact]
    public void An_autocommit_statement_and_a_failed_one_leave_no_lock_behind()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        CreateTwoRows(engine, database);
        using JetLockFile other = OtherUserOf(copy.Path);

        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE T SET A = 'BBBBBBBBBBBB' WHERE Id = 1"));
        TestDatabases.AwaitDeferredWrite(copy.Path);   // its page goes with its deferred write, about 500 ms after it
        AssertNothingLocked(other, copy.Path);

        Assert.ThrowsAny<Exception>(() => engine.ExecuteNonQuery("UPDATE T SET Id = 2, A = 'CCCCCCCCCCCC' WHERE Id = 1"));
        AssertNothingLocked(other, copy.Path);
        Assert.Equal("BBBBBBBBBBBB", ValueOf(engine, 1));
    }

    [Fact]
    public void A_transaction_holds_its_pages_until_COMMIT_and_a_failed_statement_in_it_keeps_the_earlier_ones()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        int page = CreateTwoRows(engine, database);
        using JetLockFile other = OtherUserOf(copy.Path);

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery("UPDATE T SET A = 'BBBBBBBBBBBB' WHERE Id = 1");
        Assert.False(ExclusiveIsFree(other, page));
        Assert.False(SharedIsFree(other, page));

        Assert.ThrowsAny<Exception>(() => engine.ExecuteNonQuery("UPDATE T SET Id = 2 WHERE Id = 1"));
        Assert.False(ExclusiveIsFree(other, page));

        engine.ExecuteNonQuery("COMMIT");
        AssertNothingLocked(other, copy.Path);
        Assert.Equal("BBBBBBBBBBBB", ValueOf(engine, 1));
    }

    // An UPDATE changing a row locks the row's data page and the leaf of the index on a column its SET names, changed or
    // not, and not the primary key's leaf when it sets no key column (measured, ACE 16, this table: UPDATE NI SET G = G,
    // V = 101 WHERE Id = 1 refused with 3218 after one round, about 2.2 s, beside another user holding the data page,
    // and beside one holding the leaf of the index on G; beside one holding the primary key's leaf it went ahead in
    // about 10 ms).
    [Fact]
    public void An_UPDATE_changing_a_row_locks_its_data_page_and_not_the_leaf_of_an_index_it_does_not_set()
    {
        const string update = "UPDATE NI SET G = G, V = 101 WHERE Id = 1";
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        (int data, int primaryKey, int onG) = CreateIndexedRows(engine, database);
        using JetLockFile other = OtherUserOf(copy.Path);

        foreach ((int page, bool refused) in ((int, bool)[])[(data, true), (onG, true), (primaryKey, false)])
        {
            HoldExclusive(other, page);
            var wait = Stopwatch.StartNew();
            if (refused)
            {
                var refusal = Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery(update));
                wait.Stop();
                Assert.Equal(CurrentlyLocked, refusal.Message);
                Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);
            }
            else
            {
                Assert.Equal(1, engine.ExecuteNonQuery(update));
                wait.Stop();
                Assert.True(wait.ElapsedMilliseconds < 1000, $"With page {page} held the UPDATE took {wait.ElapsedMilliseconds} ms.");
            }
            ReleaseExclusive(other, page);
        }
        TestDatabases.AwaitDeferredWrite(copy.Path);   // the last UPDATE's pages go about 500 ms after it
        AssertNothingLocked(other, copy.Path);
    }

    // An UPDATE that matches no row locks nothing and writes nothing (measured, ACE 16: UPDATE LockT SET Grp = Grp WHERE
    // Id = 99999 took its table locks only and wrote nothing; UPDATE T SET A = 5 WHERE Id = 99 beside another user holding
    // the data page went ahead in 1.7 ms, the slot unchanged).
    [Fact]
    public void An_UPDATE_matching_no_row_locks_no_page_and_writes_nothing()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        (int data, _, _) = CreateIndexedRows(engine, database);
        int user = database.Channel.UserNumber!.Value;
        using JetLockFile other = OtherUserOf(copy.Path);

        int slot = Slot(copy.Path, user);
        HoldExclusive(other, data);
        var wait = Stopwatch.StartNew();
        Assert.Equal(0, engine.ExecuteNonQuery("UPDATE NI SET G = G WHERE Id = 99999"));
        wait.Stop();
        Assert.True(wait.ElapsedMilliseconds < 1000, $"The UPDATE took {wait.ElapsedMilliseconds} ms.");
        ReleaseExclusive(other, data);
        Assert.Equal(slot, Slot(copy.Path, user));
        AssertNothingLocked(other, copy.Path);
    }

    // The table ACE's UPDATE of a row to its own values was measured on: NI with an index on G and three rows, which share
    // a data page and one leaf per index; returns the data page and the leaves of the primary key and of the index on G.
    private static (int Data, int PrimaryKey, int OnG) CreateIndexedRows(QueryEngine engine, JetDatabase database)
    {
        engine.ExecuteNonQuery("CREATE TABLE NI (Id LONG CONSTRAINT pkNI PRIMARY KEY, G LONG, V LONG)");
        engine.ExecuteNonQuery("CREATE INDEX ixG ON NI (G)");
        engine.ExecuteNonQuery("INSERT INTO NI (Id, G, V) VALUES (1, 10, 100)");
        engine.ExecuteNonQuery("INSERT INTO NI (Id, G, V) VALUES (2, 20, 200)");
        engine.ExecuteNonQuery("INSERT INTO NI (Id, G, V) VALUES (3, 30, 300)");
        Catalog.TableDefinition table = database.Catalog.FindTable("NI")!;
        int data = database.ReadConsistent(() =>
            database.OpenTable("NI").Rows().WithIds().Select(r => r.Id.Page).Distinct().Single());
        return (data, table.Indexes.Single(i => i.IsPrimaryKey).RootPage, table.Indexes.Single(i => i.Name == "ixG").RootPage);
    }

    // An UPDATE setting a row to the values it holds locks the row's data page and the leaf of each index on a column its
    // SET names (measured, ACE 16, this table and these statements, another user holding each page in turn: the data page
    // refused all three with 3218 after one round, 2.17–2.19 s; the leaf of the index on G refused SET G = G and neither
    // other, which went ahead in under 2 ms; the primary key's leaf SET Id = Id alone).
    [Theory]
    [InlineData("UPDATE NI SET V = V WHERE Id = 1", "data")]
    [InlineData("UPDATE NI SET G = G WHERE Id = 1", "data,ixG")]
    [InlineData("UPDATE NI SET Id = Id WHERE Id = 1", "data,pk")]
    public void An_UPDATE_setting_a_row_to_the_values_it_holds_locks_its_page_and_the_leaves_of_the_indexes_it_names(
        string update, string locked)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        (int data, int primaryKey, int onG) = CreateIndexedRows(engine, database);
        using JetLockFile other = OtherUserOf(copy.Path);

        foreach ((string name, int page) in ((string, int)[])[("data", data), ("ixG", onG), ("pk", primaryKey)])
        {
            TestDatabases.AwaitDeferredWrite(copy.Path);   // an UPDATE that went ahead holds its pages about 500 ms on
            HoldExclusive(other, page);
            var wait = Stopwatch.StartNew();
            if (locked.Split(',').Contains(name))
            {
                var refusal = Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery(update));
                wait.Stop();
                Assert.Equal(CurrentlyLocked, refusal.Message);
                Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);
            }
            else
            {
                Assert.Equal(1, engine.ExecuteNonQuery(update));
                wait.Stop();
                Assert.True(wait.ElapsedMilliseconds < 1000, $"With the {name} page held the UPDATE took {wait.ElapsedMilliseconds} ms.");
            }
            ReleaseExclusive(other, page);
        }
        TestDatabases.AwaitDeferredWrite(copy.Path);   // the last UPDATE's pages go about 500 ms after it
        AssertNothingLocked(other, copy.Path);
    }

    // An UPDATE writes the page of each row it matches and the leaf of each index on a column its SET names though no
    // byte of them changes, and its slot is one higher (measured, ACE 16, this table, the file calls traced: UPDATE NI SET
    // G = G WHERE Id = 1 locked the data page and then the leaf of the index on G and wrote both between two slot writes;
    // SET Id = Id the data page and the primary key's leaf. On a table of the same shape, SET V = V of a column with no
    // index wrote the data page and the slot, SET V = 8, A = A what SET A = A wrote, and one matching no row nothing).
    [Theory]
    [InlineData("UPDATE NI SET V = V WHERE Id = 1", 1, "data")]
    [InlineData("UPDATE NI SET G = G WHERE Id = 1", 1, "data,ixG")]
    [InlineData("UPDATE NI SET Id = Id WHERE Id = 1", 1, "data,pk")]
    [InlineData("UPDATE NI SET G = G, V = 101 WHERE Id = 1", 1, "data,ixG")]
    [InlineData("UPDATE NI SET G = G WHERE Id = 99999", 0, "")]
    public void An_UPDATE_writes_the_page_of_each_row_it_matches_and_the_leaf_of_each_index_it_names(
        string update, int batches, string written)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        (int Data, int PrimaryKey, int OnG) pages;
        using (JetDatabase earlier = OpenLogged(copy.Path))
            pages = CreateIndexedRows(new QueryEngine(earlier), earlier);
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        int before = Slot(copy.Path, 1);

        string[] rewritten = Rewritten(database,
            new() { ["data"] = pages.Data, ["pk"] = pages.PrimaryKey, ["ixG"] = pages.OnG },
            () => engine.ExecuteNonQuery(update));

        Assert.Equal(before + batches, Slot(copy.Path, 1));
        Assert.Equal(written.Split(',', StringSplitOptions.RemoveEmptyEntries).Order(), rewritten.Order());
    }

    // An INSERT, a DELETE and an UPDATE naming the indexed column each lock every index page from the root down to the leaf
    // the entry is on, and hold them as they hold the leaf; the pages above the leaf are not written (measured, ACE 16, a
    // 1,024-row table with two-level indexes, the file calls traced: UPDATE … SET A = A locked the data page, the root of
    // the index on A and then its leaf, and wrote the data page and the leaf; an INSERT and a DELETE locked the root and
    // the leaf of every index. Beside another user holding the root of the index on A, each of the three was refused with
    // 3218 after one round, 2.18–2.19 s, and UPDATE … SET V = V went ahead in about 1 ms. In a transaction the root was
    // let go at COMMIT, with the leaf).
    [Fact]
    public void An_index_page_above_the_leaf_is_locked_on_the_way_down_to_an_entry_and_not_written()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        int root, leaf;
        using (JetDatabase earlier = OpenLogged(copy.Path))
        {
            var setup = new QueryEngine(earlier);
            setup.ExecuteNonQuery("CREATE TABLE W (Id LONG CONSTRAINT pkW PRIMARY KEY, K TEXT(120), V LONG)");
            setup.ExecuteNonQuery("CREATE INDEX ixK ON W (K)");
            for (int i = 1; i <= 200; i++)
                setup.ExecuteNonQuery($"INSERT INTO W (Id, K, V) VALUES ({i}, '{new string('k', 90)}{i:D10}', 0)");
            root = earlier.Catalog.FindTable("W")!.Indexes.Single(i => i.Name == "ixK").RootPage;
        }
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        byte[] file = FileBytes(copy.Path);
        int pageSize = database.Channel.PageSize;
        Assert.Equal(3, file[root * pageSize]);   // a node: the entries are on leaves below it
        // The leaf holding row 5's entry: the one leaf of the table's, the primary key's aside, that points at the row.
        Catalog.TableDefinition table = database.Catalog.FindTable("W")!;
        int primaryKey = table.Indexes.Single(i => i.IsPrimaryKey).RootPage;
        int row = database.ReadConsistent(() =>
            database.OpenTable("W").Rows().WithIds().Single(r => Convert.ToInt32(r.Values[0]) == 5).Id.Packed);
        leaf = Assert.Single(Enumerable.Range(1, file.Length / pageSize - 1), p =>
            file[p * pageSize] == 4 && p != primaryKey
            && Storage.IndexTree.ReadOwner(file.AsSpan(p * pageSize, pageSize), database.Channel.Format) == table.DefinitionPage
            && Storage.IndexTree.Trailers(Storage.IndexTree.Read(database.Channel, p, table.DefinitionPage)).Contains(row));
        using JetLockFile other = OtherUserOf(copy.Path);

        HoldExclusive(other, root);
        foreach (string refused in (string[])["UPDATE W SET K = K WHERE Id = 5",
            $"INSERT INTO W (Id, K, V) VALUES (1000, '{new string('k', 90)}0000001000', 0)", "DELETE FROM W WHERE Id = 6"])
        {
            var wait = Stopwatch.StartNew();
            var refusal = Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery(refused));
            wait.Stop();
            Assert.Equal(CurrentlyLocked, refusal.Message);
            Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);
        }
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE W SET V = V WHERE Id = 5"));
        ReleaseExclusive(other, root);
        Assert.Equal(200, Convert.ToInt32(engine.ExecuteQuery("SELECT COUNT(*) FROM W").Rows.Single()[0]));
        AssertNothingLocked(other, copy.Path);

        int before = Slot(copy.Path, 1);
        string[] rewritten = Rewritten(database, new() { ["root"] = root, ["leaf"] = leaf },
            () => engine.ExecuteNonQuery("UPDATE W SET K = K WHERE Id = 5"));
        Assert.Equal(["leaf"], rewritten);
        Assert.Equal(before + 1, Slot(copy.Path, 1));

        // Held with the leaf to COMMIT, through a later statement that fails.
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery("UPDATE W SET K = K WHERE Id = 5");
        Assert.False(ExclusiveIsFree(other, root));
        Assert.False(ExclusiveIsFree(other, leaf));
        Assert.ThrowsAny<Exception>(() => engine.ExecuteNonQuery("UPDATE W SET Id = 6 WHERE Id = 7"));
        Assert.False(ExclusiveIsFree(other, root));
        engine.ExecuteNonQuery("COMMIT");
        AssertNothingLocked(other, copy.Path);
    }

    // An index on a column the SET names counts a key moved whether or not the key changes, on the table's definition
    // page — locked once, last, after every row's pages, and tried once (measured, ACE 16, indexes built over 1,024 rows:
    // UPDATE … SET A = A of one row took the total and the unique count of each index on A from 1024 to 1023, of two
    // rows to 1022, the definition page locked after the second row's pages and written with the batch; beside another
    // user holding the definition page it tried the page once, went on in 2 ms and left the counts as they were. An index
    // whose total reads 0 is not counted, and with no other named the definition page is neither locked nor written:
    // SET Id = Id, the primary key made with the table).
    [Fact]
    public void An_UPDATE_naming_an_indexed_column_counts_a_key_moved_though_the_key_stays()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase earlier = OpenLogged(copy.Path))
        {
            var setup = new QueryEngine(earlier);
            setup.ExecuteNonQuery("CREATE TABLE NJ (Id LONG CONSTRAINT pkNJ PRIMARY KEY, G LONG, T TEXT(255))");
            for (int i = 1; i <= 12; i++)
                setup.ExecuteNonQuery($"INSERT INTO NJ (Id, G, T) VALUES ({i}, {i * 10}, '{new string('丁', 250)}')");
            setup.ExecuteNonQuery("CREATE INDEX ixG ON NJ (G)");
        }
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        Catalog.TableDefinition table = database.Catalog.FindTable("NJ")!;
        int definition = table.DefinitionPage, ordinal = table.Indexes.Single(i => i.Name == "ixG").RealIndexOrdinal;
        int key = table.Indexes.Single(i => i.IsPrimaryKey).RealIndexOrdinal;
        (int Total, int Unique) Counts(int index) => Catalog.TableDefinition.ReadIndexCounts(
            FileBytes(copy.Path).AsSpan(definition * database.Channel.PageSize, database.Channel.PageSize), database.Channel.Format, index);
        int first = PageOfRow(database, "NJ", 1), last = PageOfRow(database, "NJ", 12);
        Assert.NotEqual(first, last);
        Assert.Equal((12, 12), Counts(ordinal));
        Assert.Equal(0, Counts(key).Total);
        using JetLockFile other = OtherUserOf(copy.Path);

        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE NJ SET G = G WHERE Id = 1"));
        TestDatabases.AwaitDeferredWrite(database);   // the definition page is written with the batch, ~500 ms after
        Assert.Equal((11, 11), Counts(ordinal));

        // Two rows on two pages: waiting for the second row's page, it has not locked the definition page.
        HoldExclusive(other, last);
        int affected = -1;
        Thread update = OnOwnThread(() => affected = engine.ExecuteNonQuery("UPDATE NJ SET G = G WHERE Id IN (1, 12)"));
        Thread.Sleep(600);
        Assert.True(update.IsAlive);
        Assert.False(ExclusiveIsFree(other, first));
        Assert.True(ExclusiveIsFree(other, definition));
        ReleaseExclusive(other, last);
        update.Join();
        Assert.Equal(2, affected);
        TestDatabases.AwaitDeferredWrite(database);
        Assert.Equal((9, 9), Counts(ordinal));

        // The definition page held by another user: tried once, and the counts stay as the file has them.
        HoldExclusive(other, definition);
        int slot = Slot(copy.Path, 1);
        var wait = Stopwatch.StartNew();
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE NJ SET G = G WHERE Id = 1"));
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE NJ SET G = 15 WHERE Id = 1"));
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE NJ SET Id = Id WHERE Id = 1"));
        wait.Stop();
        Assert.True(wait.ElapsedMilliseconds < 1000, $"The UPDATEs took {wait.ElapsedMilliseconds} ms.");
        ReleaseExclusive(other, definition);
        TestDatabases.AwaitDeferredWrite(database);   // the last of the three batches, ~500 ms after its statement
        Assert.Equal(slot + 3, Slot(copy.Path, 1));
        Assert.Equal((9, 9), Counts(ordinal));

        // A total reading 0: the definition page is not written.
        string[] rewritten = Rewritten(database, new() { ["tdef"] = definition },
            () => engine.ExecuteNonQuery("UPDATE NJ SET Id = Id WHERE Id = 2"));
        Assert.Empty(rewritten);
        Assert.Equal(["tdef"], Rewritten(database, new() { ["tdef"] = definition },
            () => engine.ExecuteNonQuery("UPDATE NJ SET G = G WHERE Id = 2")));
        Assert.Equal((8, 8), Counts(ordinal));
        AssertNothingLocked(other, copy.Path);
    }

    // A statement on its own leaves its pages unwritten and locked, and they are written, its slot one higher, and let
    // go about 500 ms after it; its table locks go as it returns. ACE 16 (measured, the file calls traced, this table:
    // UPDATE T SET A = … WHERE Id = 1 took the table's bytes and the data page, let the table's bytes go and returned;
    // 505–514 ms later a pool thread wrote the page and the slot and let the page go; with Flush Transaction Timeout
    // set to 1500 on the session, 1511 ms later). The connection itself reads what it wrote meanwhile.
    [Fact]
    public void A_statement_on_its_own_holds_its_pages_and_writes_them_about_500_ms_after_it_returns()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        int page = CreateTwoRows(engine, database);
        int definition = CatalogDefinition(database, "T");
        using JetLockFile other = OtherUserOf(copy.Path);
        AssertNothingLocked(other, copy.Path);
        int slot = Slot(copy.Path, 1);
        byte[] before = FileBytes(copy.Path);

        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE T SET A = 'BBBBBBBBBBBB' WHERE Id = 1"));
        var waited = Stopwatch.StartNew();
        Assert.False(ExclusiveIsFree(other, page));
        (long tableOffset, long tableLength) = JetLockLayout.ExclusiveRange(JetLockRegion.TableRead, definition, OtherUser);
        Assert.True(other.TryLock(tableOffset, tableLength), "The table's read byte outlived the statement.");
        other.Unlock(tableOffset, tableLength);
        Assert.Equal(before, FileBytes(copy.Path));

        TestDatabases.AwaitDeferredWrite(database);
        Assert.InRange(waited.ElapsedMilliseconds, 300, 300 + (long)TestDatabases.DeferredWriteBound.TotalMilliseconds);
        Assert.Equal(slot + 1, Slot(copy.Path, 1));
        Assert.True(ExclusiveIsFree(other, page));
        Assert.Contains("BBBBBBBBBBBB", Encoding.Unicode.GetString(FileBytes(copy.Path), page * database.Channel.PageSize, database.Channel.PageSize)
            + Encoding.Latin1.GetString(FileBytes(copy.Path), page * database.Channel.PageSize, database.Channel.PageSize));
        AssertNothingLocked(other, copy.Path);
    }

    // What waits is written sooner by the connection's next statement on its own, of any kind, before it takes its
    // first lock; by its COMMIT, in the COMMIT's own batch; by its ROLLBACK; and by its close — and not by a statement
    // inside a transaction. ACE 16 (measured, the file calls traced): UPDATE, then SELECT * FROM S — "W356 Wslot -L356"
    // and then the SELECT's table bytes; a SELECT with no table, one of a missing table, a DDL statement and SQL's
    // BEGIN TRANSACTION the same; UPDATE T, the API's begin, UPDATE S, COMMIT — one batch of both pages; with the
    // transaction left open the first UPDATE's page went out 511 ms after it, alone; ROLLBACK in place of COMMIT let
    // its own page go and wrote the first's; close wrote it and then let the user's bytes go.
    [Theory]
    [InlineData("SELECT", 1)]
    [InlineData("SELECT 1", 1)]
    [InlineData("DDL", 2)]
    [InlineData("COMMIT", 1)]
    [InlineData("ROLLBACK", 1)]
    [InlineData("CLOSE", 1)]
    public void What_waits_to_be_written_is_written_by_the_next_statement_COMMIT_ROLLBACK_or_close(string next, int batches)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase earlier = OpenLogged(copy.Path))
        {
            var setup = new QueryEngine(earlier);
            CreateTwoRows(setup, earlier);
            setup.ExecuteNonQuery("CREATE TABLE S (Id INTEGER PRIMARY KEY, V INTEGER)");
            setup.ExecuteNonQuery("INSERT INTO S (Id, V) VALUES (1, 0)");
        }
        JetDatabase database = OpenLogged(copy.Path);
        try
        {
            var engine = new QueryEngine(database);
            int page = PageOfRow(database, "T", 1), other = PageOfRow(database, "S", 1);
            using JetLockFile user = JetLockFile.Open(JetLockFile.PathFor(copy.Path)!, createIfMissing: false);
            int slot = Slot(copy.Path, 1);

            Assert.Equal(1, engine.ExecuteNonQuery("UPDATE T SET A = 'BBBBBBBBBBBB' WHERE Id = 1"));
            Assert.Equal(slot, Slot(copy.Path, 1));
            switch (next)
            {
                case "SELECT":
                    Assert.Single(engine.ExecuteQuery("SELECT V FROM S").Rows.ToList());
                    break;
                case "SELECT 1":
                    Assert.Single(engine.ExecuteQuery("SELECT 1").Rows.ToList());
                    break;
                case "DDL":
                    engine.ExecuteNonQuery("CREATE TABLE Z (Id INTEGER)");
                    break;
                case "CLOSE":
                    database.Dispose();
                    break;
                default:
                    // A statement inside a transaction writes nothing of what waits, and adds its own page to nothing.
                    database.BeginNested();
                    Assert.Equal("BBBBBBBBBBBB", ValueOf(engine, 1));   // the connection reads what it wrote
                    Assert.Equal(1, engine.ExecuteNonQuery("UPDATE S SET V = 1 WHERE Id = 1"));
                    Assert.Equal(slot, Slot(copy.Path, 1));
                    Assert.False(ExclusiveIsFree(user, page));
                    Assert.False(ExclusiveIsFree(user, other));
                    if (next == "COMMIT") database.CommitNested();
                    else database.RollbackNested();
                    break;
            }
            Assert.Equal(slot + batches, Slot(copy.Path, 1));
            Assert.True(ExclusiveIsFree(user, page));
            Assert.True(ExclusiveIsFree(user, other));
        }
        finally { database.Dispose(); }

        using JetDatabase reopened = JetDatabase.Open(copy.Path);
        Assert.Equal("BBBBBBBBBBBB", ValueOf(new QueryEngine(reopened), 1));
        Assert.Equal(next == "COMMIT" ? 1 : 0,
            Convert.ToInt32(new QueryEngine(reopened).ExecuteQuery("SELECT V FROM S").Rows.Single()[0], System.Globalization.CultureInfo.InvariantCulture));
    }

    // A design change is written, whole, inside the statement, and leaves nothing waiting — no page, no lock (measured,
    // ACE 16, the file calls traced: CREATE TABLE, CREATE INDEX, DROP TABLE, ALTER TABLE in each form wrote their batch
    // and let every lock go before they returned; locking.md §8.2).
    [Fact]
    public void A_design_change_on_its_own_is_written_inside_the_statement_and_leaves_nothing_waiting()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        using JetLockFile other = OtherUserOf(copy.Path);

        foreach (string statement in (string[])
            [
                "CREATE TABLE D (Id LONG CONSTRAINT pkD PRIMARY KEY, A LONG, N TEXT(50), M MEMO)",
                "CREATE INDEX ixA ON D (A)",
                "INSERT INTO D (Id, A, N, M) VALUES (1, 10, 'n', String(10000, 'm'))",
                "ALTER TABLE D ADD COLUMN X LONG",
                "ALTER TABLE D ALTER COLUMN X SHORT",
                "ALTER TABLE D ALTER COLUMN N TEXT(80)",
                "ALTER TABLE D ALTER COLUMN A SET DEFAULT 5",
                "ALTER TABLE D DROP COLUMN X",
                "DROP INDEX ixA ON D",
                "DROP TABLE D",
            ])
        {
            int slot = Slot(copy.Path, 1);
            engine.ExecuteNonQuery(statement);
            if (statement.StartsWith("INSERT", StringComparison.Ordinal))
            {
                Assert.False(AllFree(other, copy.Path), statement);   // its pages wait, locked
                Assert.Equal(slot, Slot(copy.Path, 1));
                continue;
            }
            Assert.True(Slot(copy.Path, 1) > slot, statement);
            Assert.True(AllFree(other, copy.Path), statement);
        }
    }

    // Another connection of the process is another user: it does not read what waits to be written, is refused the
    // pages that wait with it, and goes ahead once they are written — its statement waiting out the other's deferred
    // write inside its own retries. ACE 16 (measured: two OLE DB connections of one process writing in turn with no
    // transaction wait for each other's deferred write, about 540 ms, and go ahead; one's statement does not write the
    // other's waiting batch — each went out about 500 ms after its own statement). Each has a page cache of its own,
    // too, and reads the other's commit of a page it has cached once its poll has seen the other's slot move — or at
    // once where it locks the page (measured, these statements on this table, two connections of one process: the
    // second read row 1 as 'AAAAAAAAAAAA' after the first's batch was written; its UPDATE of row 2 waited 525 ms and
    // it then read both rows as written; the first read row 2 as it had it, and both read both rows as written six
    // seconds on).
    [Fact]
    public void Another_connection_of_the_process_reads_and_writes_what_waited_only_once_it_is_written()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase firstDb = OpenLogged(copy.Path);
        var first = new QueryEngine(firstDb);
        CreateTwoRows(first, firstDb);
        // Connected once the table is there, as the second was when ACE was measured.
        using JetDatabase secondDb = OpenLogged(copy.Path);
        var second = new QueryEngine(secondDb);
        Assert.Equal(RowOne, ValueOf(second, 1));

        Assert.Equal(1, first.ExecuteNonQuery("UPDATE T SET A = 'BBBBBBBBBBBB' WHERE Id = 1"));
        Assert.Equal(RowOne, ValueOf(second, 1));
        Assert.Equal("BBBBBBBBBBBB", ValueOf(first, 1));   // its own statement writes it first
        Assert.Equal(RowOne, ValueOf(second, 1));   // the second has the page cached, and has not polled

        // The second's UPDATE of the other row of the page waits for the first's deferred write and goes ahead on top
        // of it.
        int firstSlot = Slot(copy.Path, firstDb.Channel.UserNumber!.Value);
        Assert.Equal(1, first.ExecuteNonQuery("UPDATE T SET A = 'CCCCCCCCCCCC' WHERE Id = 1"));
        Assert.Equal(firstSlot, Slot(copy.Path, firstDb.Channel.UserNumber!.Value));
        var wait = Stopwatch.StartNew();
        Assert.Equal(1, second.ExecuteNonQuery("UPDATE T SET A = 'DDDDDDDDDDDD' WHERE Id = 2"));
        wait.Stop();
        Assert.InRange(wait.ElapsedMilliseconds, 300, 1900);
        Assert.Equal(firstSlot + 1, Slot(copy.Path, firstDb.Channel.UserNumber!.Value));   // the first's batch is in the file
        TestDatabases.AwaitDeferredWrite(secondDb);
        // The second locked the page and read it under the lock; the first has it as it wrote it until its poll.
        Assert.Equal(["CCCCCCCCCCCC", "DDDDDDDDDDDD"], new[] { ValueOf(second, 1), ValueOf(second, 2) });
        Assert.Equal(["CCCCCCCCCCCC", RowTwo], new[] { ValueOf(first, 1), ValueOf(first, 2) });
        TestDatabases.AwaitPoll(() => ValueOf(first, 2) == "DDDDDDDDDDDD");
        Assert.Equal(["CCCCCCCCCCCC", "DDDDDDDDDDDD"], new[] { ValueOf(first, 1), ValueOf(first, 2) });
    }

    // A user killed inside the deferral had written nothing: the statement is lost, and the file is as it was — no slot
    // left at 00 00, so later opens succeed (measured, ACE 16: killed right after an autocommit UPDATE returned). The
    // file as a killed process leaves it is the file as it is while the batch waits.
    [Fact]
    public void A_kill_while_a_batch_waits_loses_the_statement_and_leaves_the_file_as_it_was()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using var killed = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-killed-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        CreateTwoRows(engine, database);

        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE T SET A = 'BBBBBBBBBBBB' WHERE Id = 1"));
        Assert.False(TestDatabases.NoPageIsLocked(copy.Path));   // the UPDATE's page waits, locked
        File.WriteAllBytes(killed.Path, FileBytes(copy.Path));

        using JetDatabase after = JetDatabase.Open(killed.Path, JetOpenMode.Default);
        Assert.Equal(RowOne, ValueOf(new QueryEngine(after), 1));
    }

    // Inside a transaction the early write — the AutoNumber drawn — waits the same way, and a burst of INSERTs goes out
    // as one batch carrying the counter as the last left it; a COMMIT coming first writes it in its own batch. ACE 16
    // (measured, the file calls traced, a COUNTER table): an INSERT, and 300 ms later another, which found the
    // definition page still held and locked nothing: one write of the page and the slot 514 ms after the first; three
    // back to back one batch; INSERT and COMMIT at once one batch, the definition page in it.
    [Fact]
    public void In_a_transaction_a_burst_of_INSERTs_writes_its_AutoNumbers_as_one_batch_and_a_COMMIT_coming_first_writes_them()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        int definition;
        using (JetDatabase earlier = OpenLogged(copy.Path))
        {
            new QueryEngine(earlier).ExecuteNonQuery("CREATE TABLE N (Id COUNTER PRIMARY KEY, K TEXT(30))");
            definition = CatalogDefinition(earlier, "N");
        }
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        using JetLockFile other = OtherUserOf(copy.Path);
        int slot = Slot(copy.Path, 1);
        int Counter() => BinaryPrimitives.ReadInt32LittleEndian(FileBytes(copy.Path).AsSpan(
            definition * database.Channel.PageSize + database.Channel.Format.TdefLastAutoNumberOffset));

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        for (int i = 1; i <= 3; i++) engine.ExecuteNonQuery($"INSERT INTO N (K) VALUES ('k{i}')");
        Assert.Equal((slot, 0), (Slot(copy.Path, 1), Counter()));
        Assert.False(ExclusiveIsFree(other, definition));
        // The transaction holds its rows' pages on: the early write lets go of the definition page.
        Assert.InRange(TestDatabases.AwaitPageFree(copy.Path, definition).TotalMilliseconds, 200, TestDatabases.DeferredWriteBound.TotalMilliseconds);
        Assert.Equal((slot + 1, 3), (Slot(copy.Path, 1), Counter()));
        Assert.True(ExclusiveIsFree(other, definition));

        engine.ExecuteNonQuery("INSERT INTO N (K) VALUES ('k4')");
        engine.ExecuteNonQuery("COMMIT");
        Assert.Equal((slot + 2, 4), (Slot(copy.Path, 1), Counter()));
        AssertNothingLocked(other, copy.Path);
    }

    private static int PageOfRow(JetDatabase database, string table, int id) => database.ReadConsistent(() =>
        database.OpenTable(table).Rows().WithIds().Single(r => Convert.ToInt32(r.Values[0]) == id).Id.Page);

    // SET Notes = Notes replaces the value, as any other SET of the column does (measured, ACE 16, the file calls traced:
    // of a chained memo it took the reader's shared byte on the chain's first page, then the upgrade, and wrote a new
    // chain, page 1, the column's map page and the row; beside another user's shared byte on that page it was refused
    // with 3202 after one round, 2.2 s, and SET V = V of the row went ahead. Of a value on one page it locked that page
    // and wrote the value again as a new row of it; beside another user holding the page, 3218 after one round. Of a
    // value in its row, and of a Null, it wrote the data page alone).
    [Fact]
    public void An_UPDATE_setting_a_memo_to_itself_replaces_the_value()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        int first, single;
        using (JetDatabase earlier = OpenLogged(copy.Path))
            (first, _, single) = CreateMemos(new QueryEngine(earlier), copy.Path);
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        using JetLockFile other = OtherUserOf(copy.Path);

        long reading = JetLockLayout.SharedByte(JetLockRegion.WriteRead, first, OtherUser);
        Assert.True(other.TryLock(reading, 1));
        var wait = Stopwatch.StartNew();
        var refused = Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery("UPDATE M SET Notes = Notes WHERE Id = 2"));
        wait.Stop();
        Assert.Equal(CouldNotSave, refused.Message);
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE M SET Tag = Tag WHERE Id = 2"));
        other.Unlock(reading, 1);

        HoldExclusive(other, single);
        wait.Restart();
        refused = Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery("UPDATE M SET Notes = Notes WHERE Id = 1"));
        wait.Stop();
        Assert.Equal(CurrentlyLocked, refused.Message);
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);
        ReleaseExclusive(other, single);

        // Let go, each is written again: the one-page value's page, and a chain on other pages than the old one's.
        Assert.Equal(["single"], Rewritten(database, new() { ["single"] = single },
            () => Assert.Equal(1, engine.ExecuteNonQuery("UPDATE M SET Notes = Notes WHERE Id = 1"))));
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE M SET Notes = Notes WHERE Id = 2"));
        TestDatabases.AwaitDeferredWrite(database);   // the new chain is in the file ~500 ms after the UPDATE
        Assert.Equal(2, HoldingText(copy.Path, '币').Length);
        Assert.Equal(OnePage, (string?)engine.ExecuteQuery("SELECT Notes FROM M WHERE Id = 1").Rows.Single()[0]);
        Assert.Equal(Chained, (string?)engine.ExecuteQuery("SELECT Notes FROM M WHERE Id = 2").Rows.Single()[0]);
        TestDatabases.AwaitDeferredWrite(copy.Path);   // the SELECT's byte on the chain goes about 500 ms after it
        AssertNothingLocked(other, copy.Path);
    }

    // The pages of the file holding two of <c> side by side, as text is stored uncompressed.
    private static int[] HoldingText(string path, char c)
    {
        int pageSize = PageSize(path);
        byte[] file = FileBytes(path);
        return [.. Enumerable.Range(1, file.Length / pageSize - 1).Where(p =>
            file.AsSpan(p * pageSize, pageSize).IndexOf(Encoding.Unicode.GetBytes(new string(c, 2))) >= 0)];
    }

    // The file as it is now, read beside the database that has it open.
    private static byte[] FileBytes(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        byte[] file = new byte[stream.Length];
        stream.ReadExactly(file);
        return file;
    }

    // A child row's foreign-key check takes ACE's shared byte on the parent's index page holding the key, and holds it as
    // the statement's page locks are held: to COMMIT or ROLLBACK in a transaction, to the statement's end on its own.
    // Another user's DELETE or INSERT of a parent row there needs the page exclusively, and is refused meanwhile. ACE 16,
    // CapParent/CapChild (measured): the INSERT and the foreign-key UPDATE take the parent's table-read byte, then their
    // shared byte on the parent's primary-key index page, held to COMMIT / ROLLBACK; another user's DELETE of either
    // parent row is refused that page exclusively, 21 attempts, then 3218.
    [Fact]
    public void A_child_rows_foreign_key_check_holds_the_parents_index_page_shared_until_the_transaction_ends()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE P (Id INTEGER PRIMARY KEY)");
        engine.ExecuteNonQuery("CREATE TABLE C (Id INTEGER PRIMARY KEY, P INTEGER REFERENCES P (Id))");
        engine.ExecuteNonQuery("INSERT INTO P (Id) VALUES (1)");
        engine.ExecuteNonQuery("INSERT INTO P (Id) VALUES (2)");
        int leaf = database.Catalog.FindTable("P")!.Indexes.First(i => i.IsPrimaryKey).RootPage;
        long libRedsByte = JetLockLayout.SharedByte(JetLockRegion.WriteRead, leaf, database.Channel.UserNumber!.Value);
        using JetLockFile other = OtherUserOf(copy.Path);

        // On its own, for the statement alone.
        engine.ExecuteNonQuery("INSERT INTO C (Id, P) VALUES (10, 1)");
        TestDatabases.AwaitDeferredWrite(copy.Path);   // with its deferred write, about 500 ms after it
        AssertNothingLocked(other, copy.Path);

        foreach (string end in (string[])["COMMIT", "ROLLBACK"])
        {
            engine.ExecuteNonQuery("BEGIN TRANSACTION");
            engine.ExecuteNonQuery("INSERT INTO C (Id, P) VALUES (11, 2)");
            Assert.False(other.TryLock(libRedsByte, 1));
            Assert.True(SharedIsFree(other, leaf));        // another reader is not in its way
            Assert.False(ExclusiveIsFree(other, leaf));    // another user's write of the page is
            // The connection's own write of the page goes ahead on top of it, and the page is held still.
            engine.ExecuteNonQuery($"INSERT INTO P (Id) VALUES ({(end == "COMMIT" ? 3 : 4)})");
            Assert.False(ExclusiveIsFree(other, leaf));
            engine.ExecuteNonQuery(end);
            AssertNothingLocked(other, copy.Path);
            if (end == "COMMIT") engine.ExecuteNonQuery("DELETE FROM C WHERE Id = 11");
        }

        // A foreign-key UPDATE takes it too.
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE C SET P = 2 WHERE Id = 10"));
        Assert.False(other.TryLock(libRedsByte, 1));
        engine.ExecuteNonQuery("ROLLBACK");
        AssertNothingLocked(other, copy.Path);
    }

    // The lock a child row's check takes is on the parent's index page alone. B's primary key is its foreign key to A,
    // and C references B: a row of B checked against A takes A's page, and no page of C; the lookup of a parent row's
    // children, as its key changes or it is deleted, takes none — of C's rows under B's key, or of B's under A's, found
    // or not — and neither does the commit's re-check of the key, which goes ahead beside another user holding every
    // page of B; nor does a query's seek of a key inside the transaction.
    [Fact]
    public void A_reference_check_locks_only_the_parents_index_page_and_a_lookup_of_children_locks_none()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE A (Id INTEGER CONSTRAINT pkA PRIMARY KEY)");
        engine.ExecuteNonQuery("CREATE TABLE B (Id INTEGER CONSTRAINT pkB PRIMARY KEY, CONSTRAINT fkBA FOREIGN KEY (Id) REFERENCES A (Id))");
        engine.ExecuteNonQuery("CREATE TABLE C (Id INTEGER CONSTRAINT pkC PRIMARY KEY, B INTEGER, CONSTRAINT fkCB FOREIGN KEY (B) REFERENCES B (Id))");
        foreach (int id in (int[])[1, 2, 3, 4]) engine.ExecuteNonQuery($"INSERT INTO A (Id) VALUES ({id})");
        engine.ExecuteNonQuery("INSERT INTO B (Id) VALUES (1)");
        engine.ExecuteNonQuery("INSERT INTO B (Id) VALUES (3)");
        engine.ExecuteNonQuery("INSERT INTO C (Id, B) VALUES (10, 1)");
        int[] IndexPages(string table) =>
            [.. database.Catalog.FindTable(table)!.Indexes.Select(i => i.RootPage).Where(p => p > 0).Distinct()];
        int a = Assert.Single(IndexPages("A"));
        int[] b = IndexPages("B");
        int[] c = IndexPages("C");
        long libRedsByte = JetLockLayout.SharedByte(JetLockRegion.WriteRead, a, database.Channel.UserNumber!.Value);
        using JetLockFile other = OtherUserOf(copy.Path);

        // A row of B inserted, and B's key changed: each is checked against A, and B's old key has no row of C.
        foreach (string statement in (string[])["INSERT INTO B (Id) VALUES (2)", "UPDATE B SET Id = 2 WHERE Id = 3"])
        {
            engine.ExecuteNonQuery("BEGIN TRANSACTION");
            Assert.Equal(1, engine.ExecuteNonQuery(statement));
            Assert.False(other.TryLock(libRedsByte, 1));
            Assert.All(c, page => Assert.True(ExclusiveIsFree(other, page), $"C's page {page} is locked after {statement}."));
            engine.ExecuteNonQuery("ROLLBACK");
            AssertNothingLocked(other, copy.Path);
        }

        // A parent row whose children are found refuses its DELETE or key change: the lookup that found them on the child
        // table's index page took no lock there, which a failed statement inside a transaction would have kept.
        foreach ((string statement, int[] children) in ((string, int[])[])[
            ("DELETE FROM B WHERE Id = 1", c), ("DELETE FROM A WHERE Id = 1", b), ("UPDATE A SET Id = 9 WHERE Id = 1", b)])
        {
            engine.ExecuteNonQuery("BEGIN TRANSACTION");
            Assert.ThrowsAny<Exception>(() => engine.ExecuteNonQuery(statement));
            Assert.All(children, page => Assert.True(ExclusiveIsFree(other, page), $"Page {page} is locked after {statement}."));
            engine.ExecuteNonQuery("ROLLBACK");
            AssertNothingLocked(other, copy.Path);
        }

        // A query's seek of A's key inside the transaction is no reference check.
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Single(engine.ExecuteQuery("SELECT Id FROM A WHERE Id = 1").Rows.ToList());
        Assert.True(other.TryLock(libRedsByte, 1));
        other.Unlock(libRedsByte, 1);
        engine.ExecuteNonQuery("ROLLBACK");

        // A's key changed and a row of A deleted, neither with a row of B under it: nothing of B is locked, and the
        // COMMIT's re-check that no row of B holds either key goes ahead at once with the other user holding B's pages.
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE A SET Id = 5 WHERE Id = 4"));
        Assert.Equal(1, engine.ExecuteNonQuery("DELETE FROM A WHERE Id = 2"));
        Assert.All(b, page => Assert.True(ExclusiveIsFree(other, page), $"B's page {page} is locked."));
        foreach (int page in b) HoldExclusive(other, page);
        var wait = Stopwatch.StartNew();
        engine.ExecuteNonQuery("COMMIT");
        wait.Stop();
        foreach (int page in b) ReleaseExclusive(other, page);
        Assert.True(wait.ElapsedMilliseconds < 1000, $"The COMMIT took {wait.ElapsedMilliseconds} ms.");
        AssertNothingLocked(other, copy.Path);
        Assert.Equal([1, 3, 5], engine.ExecuteQuery("SELECT Id FROM A ORDER BY Id").Rows.Select(r => Convert.ToInt32(r[0])).ToArray());
    }

    // A self-referencing relationship is no different: a row's check finds its parent among the table's own rows under
    // the lock on the primary key's page, and the lookup of a row's children through the index on its foreign key takes
    // none, nor does the COMMIT's re-check of the key it changed.
    [Fact]
    public void A_self_referencing_rows_check_locks_its_parents_index_page_and_a_lookup_of_its_children_locks_none()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE E (Id INTEGER CONSTRAINT pkE PRIMARY KEY, Boss INTEGER, CONSTRAINT fkEE FOREIGN KEY (Boss) REFERENCES E (Id))");
        engine.ExecuteNonQuery("INSERT INTO E (Id) VALUES (1)");
        engine.ExecuteNonQuery("INSERT INTO E (Id, Boss) VALUES (2, 1)");
        engine.ExecuteNonQuery("INSERT INTO E (Id) VALUES (3)");
        Catalog.TableDefinition table = database.Catalog.FindTable("E")!;
        int primaryKey = table.Indexes.Single(i => i.IsPrimaryKey).RootPage;
        int onBoss = table.Indexes.First(i => !i.IsPrimaryKey && i.RootPage > 0 && i.Columns.Any(c => c.Column.Name == "Boss")).RootPage;
        Assert.NotEqual(primaryKey, onBoss);
        long libRedsByte = JetLockLayout.SharedByte(JetLockRegion.WriteRead, primaryKey, database.Channel.UserNumber!.Value);
        using JetLockFile other = OtherUserOf(copy.Path);

        // Its foreign key set: checked against row 1, found on the primary key's page, which the UPDATE does not write.
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE E SET Boss = 1 WHERE Id = 3"));
        Assert.False(other.TryLock(libRedsByte, 1));
        Assert.True(SharedIsFree(other, primaryKey));
        engine.ExecuteNonQuery("ROLLBACK");
        AssertNothingLocked(other, copy.Path);

        // Row 1 has a child, row 2, which refuses its DELETE: the lookup that found it took no lock on the index on Boss,
        // which the failed statement would have kept in the transaction.
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.ThrowsAny<Exception>(() => engine.ExecuteNonQuery("DELETE FROM E WHERE Id = 1"));
        Assert.True(ExclusiveIsFree(other, onBoss));
        engine.ExecuteNonQuery("ROLLBACK");
        AssertNothingLocked(other, copy.Path);

        // Its key changed: no row has it as its Boss, and the index on Boss is neither locked nor needed by the COMMIT.
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE E SET Id = 5 WHERE Id = 3"));
        Assert.True(ExclusiveIsFree(other, onBoss));
        HoldExclusive(other, onBoss);
        var wait = Stopwatch.StartNew();
        engine.ExecuteNonQuery("COMMIT");
        wait.Stop();
        ReleaseExclusive(other, onBoss);
        Assert.True(wait.ElapsedMilliseconds < 1000, $"The COMMIT took {wait.ElapsedMilliseconds} ms.");
        AssertNothingLocked(other, copy.Path);
    }

    // A child row's check takes its shared byte on every page of the parent's index its seek goes down, the root to the
    // leaf, whether the key is then found or not, and the transaction keeps them through a statement that fails and the
    // rollback of a nested transaction. ACE 16 (measured): a four-level index over TEXT(255) keys — the INSERT of a child
    // row takes the user's shared byte on all four pages; an INSERT naming no parent takes it on the four pages down to
    // where the key would be, and fails with 3201; on its own, such a statement lets go of everything as it fails; inside
    // a transaction a statement failing at the check, or after it at a unique index that follows the relationship's,
    // lets go of the pages it wrote and keeps the bytes, and so does the ROLLBACK of a nested transaction; all go at the
    // outer COMMIT or ROLLBACK.
    [Fact]
    public void A_child_rows_check_holds_every_page_its_seek_goes_down_found_or_not_through_failures_and_nested_rollbacks()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        string Key(int n) => $"Format({n}, '0000') & String(240, 'k')";
        engine.ExecuteNonQuery("CREATE TABLE PT (K TEXT(255) CONSTRAINT pkPT PRIMARY KEY, I LONG)");
        engine.ExecuteNonQuery($"INSERT INTO PT (K, I) VALUES ({Key(1)}, 1)");
        for (int n = 1; n < 512; n *= 2)
            engine.ExecuteNonQuery($"INSERT INTO PT (K, I) SELECT Format(I + {n}, '0000') & String(240, 'k'), I + {n} FROM PT");
        engine.ExecuteNonQuery("CREATE TABLE CT (Id LONG CONSTRAINT pkCT PRIMARY KEY, K TEXT(255), X LONG, "
            + "CONSTRAINT fkCT FOREIGN KEY (K) REFERENCES PT (K))");
        engine.ExecuteNonQuery("CREATE UNIQUE INDEX uqCT ON CT (X)");   // after the relationship's index
        engine.ExecuteNonQuery($"INSERT INTO CT (Id, K, X) VALUES (1, {Key(7)}, 1)");
        Catalog.TableDefinition parent = database.Catalog.FindTable("PT")!;
        int root = parent.Indexes.Single(i => i.IsPrimaryKey).RootPage;
        int levels = IndexLevels(copy.Path, root);
        Assert.True(levels >= 3, $"The parent's index has {levels} levels.");
        int[] childPages = [.. database.Catalog.FindTable("CT")!.Indexes.Select(i => i.RootPage).Where(p => p > 0).Distinct()];
        int user = database.Channel.UserNumber!.Value;
        using JetLockFile other = OtherUserOf(copy.Path);
        (int Page, bool Leaf)[] Held() => SharedBytesOnIndexOf(other, copy.Path, parent.DefinitionPage, user);

        // Found: the root, each page below it and the leaf.
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery($"INSERT INTO CT (Id, K, X) VALUES (2, {Key(300)}, 2)");
        (int Page, bool Leaf)[] path = Held();
        Assert.Equal(levels, path.Length);
        Assert.Contains(path, p => p.Page == root);
        Assert.Single(path, p => p.Leaf);
        engine.ExecuteNonQuery("COMMIT");
        AssertNothingLocked(other, copy.Path);

        // Not found, on its own: the parent's index pages and the row's own go as the statement fails, and the table's
        // definition page, which keeps the failure's counting, with its deferred write (measured, ACE 16, a child of
        // this shape and INSERT … 'nokey': the row's pages and the parent's byte let go inside the statement, the
        // definition page locked as it failed and written and let go 510 ms after).
        Assert.ThrowsAny<Exception>(() => engine.ExecuteNonQuery("INSERT INTO CT (Id, K, X) VALUES (3, 'nokey', 3)"));
        Assert.True(TestDatabases.NoPageIsLocked(copy.Path, CatalogDefinition(database, "CT")));
        TestDatabases.AwaitDeferredWrite(copy.Path);
        AssertNothingLocked(other, copy.Path);

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        // Not found, in a transaction: the path down to where the key would be is kept, the pages written let go.
        Assert.ThrowsAny<Exception>(() => engine.ExecuteNonQuery("INSERT INTO CT (Id, K, X) VALUES (3, 'nokey', 3)"));
        (int Page, bool Leaf)[] missing = Held();
        Assert.Equal(levels, missing.Length);
        Assert.Contains(missing, p => p.Page == root);
        Assert.All(childPages, page => Assert.True(ExclusiveIsFree(other, page), $"The child's page {page} is locked."));

        // Found, and refused after the check by the unique index that follows the relationship's: the bytes are kept.
        Assert.Throws<ConstraintViolationException>(() => engine.ExecuteNonQuery($"INSERT INTO CT (Id, K, X) VALUES (4, {Key(7)}, 1)"));
        (int Page, bool Leaf)[] afterFailure = Held();
        Assert.Superset(missing.Select(p => p.Page).ToHashSet(), afterFailure.Select(p => p.Page).ToHashSet());
        Assert.Equal(2, afterFailure.Count(p => p.Leaf));
        Assert.All(childPages, page => Assert.True(ExclusiveIsFree(other, page), $"The child's page {page} is locked."));

        // A nested transaction's rollback keeps the bytes its statements took, and lets go of the pages they wrote.
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery($"INSERT INTO CT (Id, K, X) VALUES (5, {Key(250)}, 5)");
        (int Page, bool Leaf)[] nested = Held();
        Assert.Equal(3, nested.Count(p => p.Leaf));
        engine.ExecuteNonQuery("ROLLBACK");
        Assert.Equal(nested, Held());
        Assert.All(childPages, page => Assert.True(ExclusiveIsFree(other, page), $"The child's page {page} is locked."));

        engine.ExecuteNonQuery("ROLLBACK");
        AssertNothingLocked(other, copy.Path);
        Assert.Equal(2, Convert.ToInt32(engine.ExecuteQuery("SELECT COUNT(*) FROM CT").Rows.Single()[0]));
    }

    // Which parents an UPDATE of a child row checks: those whose foreign key its SET names, the value changed or not,
    // and no other. ACE 16, C(Id, Pid -> P, Qid -> Q, W) (measured): SET Pid = 6 and SET Pid = Pid take the shared bytes
    // on P's index and nothing of Q; SET W = 5 and SET Id = 77 take none; SET Pid = Null takes none; SET Pid = 700,
    // Qid = 2 takes both.
    [Fact]
    public void An_UPDATE_checks_the_parents_of_the_foreign_keys_its_SET_names_and_no_other()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE P (Id LONG CONSTRAINT pkP PRIMARY KEY)");
        engine.ExecuteNonQuery("CREATE TABLE Q (Id LONG CONSTRAINT pkQ PRIMARY KEY)");
        engine.ExecuteNonQuery("CREATE TABLE C (Id LONG CONSTRAINT pkC PRIMARY KEY, Pid LONG, Qid LONG, W LONG, "
            + "CONSTRAINT fkCP FOREIGN KEY (Pid) REFERENCES P (Id), CONSTRAINT fkCQ FOREIGN KEY (Qid) REFERENCES Q (Id))");
        foreach (int id in (int[])[1, 2]) engine.ExecuteNonQuery($"INSERT INTO P (Id) VALUES ({id})");
        foreach (int id in (int[])[1, 2]) engine.ExecuteNonQuery($"INSERT INTO Q (Id) VALUES ({id})");
        engine.ExecuteNonQuery("INSERT INTO C (Id, Pid, Qid, W) VALUES (10, 1, 1, 0)");
        int user = database.Channel.UserNumber!.Value;
        long OnIndexOf(string table) => JetLockLayout.SharedByte(JetLockRegion.WriteRead,
            database.Catalog.FindTable(table)!.Indexes.Single(i => i.IsPrimaryKey).RootPage, user);
        (long p, long q) = (OnIndexOf("P"), OnIndexOf("Q"));
        using JetLockFile other = OtherUserOf(copy.Path);
        bool Holds(long lockByte)
        {
            if (!other.TryLock(lockByte, 1)) return true;
            other.Unlock(lockByte, 1);
            return false;
        }

        foreach ((string set, bool parentP, bool parentQ) in ((string, bool, bool)[])[
            ("Pid = 2", true, false), ("Pid = Pid", true, false), ("Qid = 2", false, true), ("W = 5", false, false),
            ("Id = 77", false, false), ("Pid = Null", false, false), ("Pid = 2, Qid = 2", true, true)])
        {
            engine.ExecuteNonQuery("BEGIN TRANSACTION");
            Assert.Equal(1, engine.ExecuteNonQuery($"UPDATE C SET {set} WHERE Id = 10"));
            Assert.True(Holds(p) == parentP, $"SET {set}: P's index page is {(parentP ? "not " : "")}held.");
            Assert.True(Holds(q) == parentQ, $"SET {set}: Q's index page is {(parentQ ? "not " : "")}held.");
            engine.ExecuteNonQuery("ROLLBACK");
            AssertNothingLocked(other, copy.Path);
        }
    }

    // The parent's table-read byte is taken for the lookup and let go right after it, and the lookup comes where ACE's
    // does: for an INSERT at the relationship's index, after the row's page and the indexes ahead and before that index's
    // own page; for an UPDATE after the row's page and the paths of the indexes its SET names. ACE 16 (measured): INSERT
    // INTO C — data page, primary key, [P's table-read byte, shared bytes down P's index, the table-read byte let go],
    // the relationship's index page, the definition page; UPDATE C SET Pid — data page, the relationship's index page, [the
    // same]; with P's region-4 window held exclusively by another user each fails with 3008, the table's name empty in
    // it, after one round; with the root of P's index held exclusively, with 3624 after one round.
    [Fact]
    public void A_parents_read_byte_is_held_for_the_lookup_alone_which_comes_where_ACEs_does()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE P (Id LONG CONSTRAINT pkP PRIMARY KEY)");
        engine.ExecuteNonQuery("CREATE TABLE C (Id LONG CONSTRAINT pkC PRIMARY KEY, Pid LONG, CONSTRAINT fkCP FOREIGN KEY (Pid) REFERENCES P (Id))");
        foreach (int id in (int[])[1, 2]) engine.ExecuteNonQuery($"INSERT INTO P (Id) VALUES ({id})");
        engine.ExecuteNonQuery("INSERT INTO C (Id, Pid) VALUES (10, 1)");
        TestDatabases.AwaitDeferredWrite(database);   // the file has the last INSERT about 500 ms after it
        Catalog.TableDefinition parent = database.Catalog.FindTable("P")!, child = database.Catalog.FindTable("C")!;
        int parentIndex = parent.Indexes.Single(i => i.IsPrimaryKey).RootPage;
        int primaryKey = child.Indexes.Single(i => i.IsPrimaryKey).RootPage;
        int relationship = child.Indexes.First(i => !i.IsPrimaryKey && i.RootPage > 0).RootPage;
        int dataPage = Assert.Single(HoldingRowsOf(copy.Path, child.DefinitionPage));
        (long designOffset, long designLength) = JetLockLayout.ExclusiveRange(JetLockRegion.TableRead, parent.DefinitionPage, OtherUser);
        using JetLockFile other = OtherUserOf(copy.Path);

        // Waiting for the relationship's index page, the INSERT has looked its parent up already and let the parent's
        // read byte go: another user takes the parent's design lock meanwhile. It holds the parent's index page.
        HoldExclusive(other, relationship);
        bool designFree = false, keyHeld = false;
        Thread probe = OnOwnThread(() =>
        {
            Thread.Sleep(700);
            designFree = other.TryLock(designOffset, designLength);
            if (designFree) other.Unlock(designOffset, designLength);
            keyHeld = !ExclusiveIsFree(other, parentIndex);
        });
        var refused = Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery("INSERT INTO C (Id, Pid) VALUES (11, 2)"));
        probe.Join();
        Assert.Equal(CurrentlyLocked, refused.Message);
        Assert.True(designFree, "The parent's read byte was still held after the lookup.");
        Assert.True(keyHeld, "The parent's index page was not held while the INSERT waited for the relationship's index.");
        ReleaseExclusive(other, relationship);
        AssertNothingLocked(other, copy.Path);

        // The order, by which lock refuses first with two held: an INSERT's primary key before the parent, the parent
        // before the relationship's index; an UPDATE's row page, and the relationship's index, before the parent.
        foreach ((string statement, int[] held, string message) in ((string, int[], string)[])[
            ("INSERT INTO C (Id, Pid) VALUES (11, 2)", [primaryKey, parentIndex], CurrentlyLocked),
            ("INSERT INTO C (Id, Pid) VALUES (11, 2)", [parentIndex, relationship], CouldNotRead),
            ("UPDATE C SET Pid = 2 WHERE Id = 10", [dataPage, parentIndex], CurrentlyLocked),
            ("UPDATE C SET Pid = 2 WHERE Id = 10", [relationship, parentIndex], CurrentlyLocked),
            ("UPDATE C SET Pid = 2 WHERE Id = 10", [parentIndex], CouldNotRead)])
        {
            foreach (int page in held) HoldExclusive(other, page);
            var wait = Stopwatch.StartNew();
            refused = Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery(statement));
            wait.Stop();
            foreach (int page in held) ReleaseExclusive(other, page);
            Assert.Equal(message, refused.Message);
            Assert.InRange(wait.ElapsedMilliseconds, 1900, 4000);   // one round
            AssertNothingLocked(other, copy.Path);
        }

        // The parent's design lock held by another user: one round, and 3008 naming no table.
        Assert.True(other.TryLock(designOffset, designLength));
        foreach (string statement in (string[])["INSERT INTO C (Id, Pid) VALUES (11, 2)", "UPDATE C SET Pid = 2 WHERE Id = 10"])
        {
            var wait = Stopwatch.StartNew();
            refused = Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery(statement));
            wait.Stop();
            Assert.Equal("The table '' is already opened exclusively by another user, or it is already open through the user "
                + "interface and cannot be manipulated programmatically.", refused.Message);
            Assert.InRange(wait.ElapsedMilliseconds, 1900, 4000);
        }

        // A committed child's transaction reads no parent again: its COMMIT goes ahead beside the design lock.
        other.Unlock(designOffset, designLength);
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery("INSERT INTO C (Id, Pid) VALUES (12, 2)");
        Assert.True(other.TryLock(designOffset, designLength));
        var commit = Stopwatch.StartNew();
        engine.ExecuteNonQuery("COMMIT");
        commit.Stop();
        other.Unlock(designOffset, designLength);
        Assert.True(commit.ElapsedMilliseconds < 1000, $"The COMMIT took {commit.ElapsedMilliseconds} ms.");
        AssertNothingLocked(other, copy.Path);
    }

    // A relationship declared NO INDEX is checked under the parent's read byte and no page lock. ACE 16 (measured):
    // C3 (Pid, FOREIGN KEY NO INDEX (Pid) REFERENCES P (Id)) — its INSERT and its UPDATE of Pid take P's table-read byte
    // and let it go, and no byte on a page of P's index; with the root of P's index held exclusively by another user the
    // INSERT goes ahead at once, where one through an indexed relationship fails with 3624.
    [Fact]
    public void A_NO_INDEX_relationships_check_takes_no_lock_on_the_parents_index()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE P (Id LONG CONSTRAINT pkP PRIMARY KEY)");
        engine.ExecuteNonQuery("CREATE TABLE C (Id LONG CONSTRAINT pkC PRIMARY KEY, Pid LONG, CONSTRAINT fkCP FOREIGN KEY NO INDEX (Pid) REFERENCES P (Id))");
        foreach (int id in (int[])[1, 2]) engine.ExecuteNonQuery($"INSERT INTO P (Id) VALUES ({id})");
        int parentIndex = database.Catalog.FindTable("P")!.Indexes.Single(i => i.IsPrimaryKey).RootPage;
        using JetLockFile other = OtherUserOf(copy.Path);

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery("INSERT INTO C (Id, Pid) VALUES (10, 1)");
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE C SET Pid = 2 WHERE Id = 10"));
        Assert.True(ExclusiveIsFree(other, parentIndex));
        engine.ExecuteNonQuery("COMMIT");

        HoldExclusive(other, parentIndex);
        var wait = Stopwatch.StartNew();
        engine.ExecuteNonQuery("INSERT INTO C (Id, Pid) VALUES (11, 1)");
        Assert.ThrowsAny<Exception>(() => engine.ExecuteNonQuery("INSERT INTO C (Id, Pid) VALUES (12, 9)"));
        wait.Stop();
        ReleaseExclusive(other, parentIndex);
        Assert.True(wait.ElapsedMilliseconds < 1000, $"The INSERTs took {wait.ElapsedMilliseconds} ms.");
        TestDatabases.AwaitDeferredWrite(copy.Path);   // the INSERT's pages go about 500 ms after it
        AssertNothingLocked(other, copy.Path);
        Assert.Equal(2, Convert.ToInt32(engine.ExecuteQuery("SELECT COUNT(*) FROM C").Rows.Single()[0]));
    }

    // The bytes are on the pages the seek goes down, not on the page the key is found on. ACE 16 (measured): P's primary
    // key of two leaves, the row whose key is the last of the first leaf deleted and inserted again — its entry is then
    // the first of the second leaf, the root's separator for the first leaf unchanged; a child row of that key takes its
    // shared byte on the root and the FIRST leaf, none on the second, and is inserted; with the first leaf held exclusively
    // by another user it fails with 3624 though the key is on the second.
    [Fact]
    public void A_key_found_on_the_leaf_after_the_one_the_seek_reaches_takes_no_byte_there()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE P (Id LONG CONSTRAINT pkP PRIMARY KEY, N TEXT(255))");
        engine.ExecuteNonQuery("INSERT INTO P (Id, N) VALUES (1, String(200, 'q'))");
        for (int n = 1; n < 1024; n *= 2) engine.ExecuteNonQuery($"INSERT INTO P (Id, N) SELECT Id + {n}, N FROM P");
        engine.ExecuteNonQuery("CREATE TABLE C (Id LONG CONSTRAINT pkC PRIMARY KEY, Pid LONG, CONSTRAINT fkCP FOREIGN KEY (Pid) REFERENCES P (Id))");
        Catalog.TableDefinition parent = database.Catalog.FindTable("P")!;
        int root = parent.Indexes.Single(i => i.IsPrimaryKey).RootPage;
        Assert.Equal(2, IndexLevels(copy.Path, root));
        int pageSize = PageSize(copy.Path);

        // The first leaf, and the key of its last entry: the row its row pointer names.
        byte[] file = FileBytes(copy.Path);
        int[] leaves = [.. Enumerable.Range(1, file.Length / pageSize - 1).Where(p => file[p * pageSize] == 0x04
            && BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(p * pageSize + 4)) == parent.DefinitionPage)];
        Assert.True(leaves.Length >= 2);
        int first = leaves.Single(p => BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(p * pageSize + 0x0C)) == 0
            && BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(p * pageSize + 0x10)) != 0);
        int second = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(first * pageSize + 0x10));
        int entriesEnd = pageSize - BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(first * pageSize + 2));
        int lastPointer = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(first * pageSize + entriesEnd - 4));
        int id = Convert.ToInt32(database.OpenTable("P").GetRow(RowId.FromPacked(lastPointer))![0]);

        engine.ExecuteNonQuery($"DELETE FROM P WHERE Id = {id}");
        engine.ExecuteNonQuery($"INSERT INTO P (Id, N) VALUES ({id}, String(200, 'q'))");
        byte[] pointer = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(pointer, database.OpenTable("P").RowsWithKey([0], [id], _ => true).Single().Id.Packed);
        file = FileBytes(copy.Path);
        Assert.True(file.AsSpan(second * pageSize, pageSize).IndexOf(pointer) >= 0, "The key's entry is not on the second leaf.");
        Assert.True(file.AsSpan(first * pageSize, pageSize).IndexOf(pointer) < 0, "The key's entry is on the first leaf.");

        int user = database.Channel.UserNumber!.Value;
        using JetLockFile other = OtherUserOf(copy.Path);
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Equal(1, engine.ExecuteNonQuery($"INSERT INTO C (Id, Pid) VALUES (1, {id})"));
        Assert.Equal(new[] { root, first }.Order().ToArray(),
            SharedBytesOnIndexOf(other, copy.Path, parent.DefinitionPage, user).Select(p => p.Page).Order().ToArray());
        engine.ExecuteNonQuery("ROLLBACK");
        AssertNothingLocked(other, copy.Path);

        HoldExclusive(other, first);
        var refused = Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery($"INSERT INTO C (Id, Pid) VALUES (1, {id})"));
        ReleaseExclusive(other, first);
        Assert.Equal(CouldNotRead, refused.Message);
        // The row's pages go as the statement fails; the table's definition page and the maps' page, which keep what
        // the failure keeps, go with its deferred write (measured, ACE 16, P and C of this shape, the parent's index
        // page held: 3624 after one round, the row's pages let go, then the definition page and page 1 locked, written
        // 510 ms after and let go).
        Assert.True(TestDatabases.NoPageIsLocked(copy.Path, CatalogDefinition(database, "C"), 1));
        TestDatabases.AwaitDeferredWrite(copy.Path);
        AssertNothingLocked(other, copy.Path);
    }

    // How many levels the index rooted at <root> has, down its last children.
    private static int IndexLevels(string path, int root)
    {
        int pageSize = PageSize(path);
        byte[] file = FileBytes(path);
        int levels = 1;
        for (int page = root; file[page * pageSize] == 0x03; levels++)
            page = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(page * pageSize + 0x14));
        return levels;
    }

    // The index pages of the table whose definition is on <tdef> on which <user> holds its shared byte and no exclusive
    // lock, each with whether it is a leaf.
    private static (int Page, bool Leaf)[] SharedBytesOnIndexOf(JetLockFile other, string path, int tdef, int user)
    {
        int pageSize = PageSize(path);
        byte[] file = FileBytes(path);
        var held = new List<(int, bool)>();
        for (int page = 1; page < file.Length / pageSize; page++)
        {
            ReadOnlySpan<byte> bytes = file.AsSpan(page * pageSize, pageSize);
            if (bytes[0] is not (0x03 or 0x04) || BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]) != tdef) continue;
            long shared = JetLockLayout.SharedByte(JetLockRegion.WriteRead, page, user);
            if (other.TryLock(shared, 1)) other.Unlock(shared, 1);
            else if (SharedIsFree(other, page)) held.Add((page, bytes[0] == 0x04));
        }
        return [.. held];
    }

    // The data pages holding rows of the table whose definition is on <tdef>.
    private static int[] HoldingRowsOf(string path, int tdef)
    {
        int pageSize = PageSize(path);
        byte[] file = FileBytes(path);
        return [.. Enumerable.Range(1, file.Length / pageSize - 1).Where(p =>
            file[p * pageSize] == 0x01 && BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(p * pageSize + 4)) == tdef)];
    }

    // A chained memo is read under the reader's shared byte on the chain's first page, held for the statement and let go
    // when it returns — inside an explicit transaction too (locking.md §6.5, §8.2).
    [Fact]
    public void A_statement_reading_a_chained_memo_holds_its_first_pages_shared_byte_until_it_returns()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        (int first, int[] rest, _) = CreateMemos(engine, copy.Path);
        using JetLockFile other = OtherUserOf(copy.Path);

        database.ReadConsistent(() =>
        {
            Assert.Equal(Chained, (string?)engine.ExecuteQuery("SELECT Notes FROM M WHERE Id = 2").Rows.Single()[0]);
            Assert.False(ExclusiveIsFree(other, first));
            Assert.True(SharedIsFree(other, first));
            foreach (int page in rest) Assert.True(ExclusiveIsFree(other, page));
            return 0;
        });
        // The byte goes with what waits to be written, about 500 ms after the statement (as inside a transaction, below).
        Assert.InRange(TestDatabases.AwaitDeferredWrite(copy.Path).TotalMilliseconds, 200, TestDatabases.DeferredWriteBound.TotalMilliseconds);
        AssertNothingLocked(other, copy.Path);

        // A query's rows read after it returned hold it the same way.
        Assert.Equal(Chained, (string?)engine.ExecuteQuery("SELECT Notes FROM M WHERE Id = 2").Rows.Single()[0]);
        TestDatabases.AwaitDeferredWrite(copy.Path);
        AssertNothingLocked(other, copy.Path);

        // Inside a transaction it goes about 500 ms after the statement, not at COMMIT (measured, ACE 16: a SELECT of a
        // chained memo inside a transaction let its byte go 512 ms after), where the page the statement wrote is held
        // to COMMIT.
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE M SET Tag = 1 WHERE Notes = @p",
            new Dictionary<string, object?> { ["@p"] = Chained }));
        Assert.False(ExclusiveIsFree(other, first));
        Assert.InRange(TestDatabases.AwaitPageFree(copy.Path, first).TotalMilliseconds, 200, TestDatabases.DeferredWriteBound.TotalMilliseconds);
        Assert.True(ExclusiveIsFree(other, first));
        Assert.False(AllFree(other, copy.Path));
        engine.ExecuteNonQuery("COMMIT");
        AssertNothingLocked(other, copy.Path);
    }

    [Fact]
    public void A_chained_memo_whose_first_page_another_user_holds_is_refused_with_3624_after_the_retries()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        (int first, int[] rest, int single) = CreateMemos(engine, copy.Path);
        using JetLockFile other = OtherUserOf(copy.Path);

        HoldExclusive(other, first);
        var wait = Stopwatch.StartNew();
        var refused = Assert.Throws<InvalidOperationException>(
            () => engine.ExecuteQuery("SELECT Notes FROM M WHERE Id = 2").Rows.Single());
        wait.Stop();
        Assert.Equal(CouldNotRead, refused.Message);
        // ACE retries a refused long-value read three rounds of 21, back to back, and fails after about 6.5 s (measured
        // on this table and value).
        Assert.InRange(wait.ElapsedMilliseconds, 6000, 15_000);
        ReleaseExclusive(other, first);

        // The chain's other pages, a value on a single page and the data page holding the rows are read with no lock.
        int dataPage = database.ReadConsistent(() => database.OpenTable("M").Rows().WithIds().Select(r => r.Id.Page).Distinct().Single());
        foreach (int page in (int[])[.. rest, single, dataPage])
        {
            HoldExclusive(other, page);
            var quick = Stopwatch.StartNew();
            Assert.Equal([OnePage, Chained], engine.ExecuteQuery("SELECT Notes FROM M ORDER BY Id").Rows.Select(r => (string?)r[0]));
            Assert.True(quick.ElapsedMilliseconds < 1000, $"Reading with page {page} held took {quick.ElapsedMilliseconds} ms.");
            ReleaseExclusive(other, page);
        }
        TestDatabases.AwaitDeferredWrite(copy.Path);   // the last SELECT's byte on the chain goes about 500 ms after it
        AssertNothingLocked(other, copy.Path);
    }

    [Fact]
    public void A_chained_memo_the_other_user_lets_go_of_during_the_retries_is_read()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        (int first, _, _) = CreateMemos(engine, copy.Path);
        using JetLockFile other = OtherUserOf(copy.Path);

        HoldExclusive(other, first);
        Thread release = OnOwnThread(() =>
        {
            Thread.Sleep(500);
            ReleaseExclusive(other, first);
        });
        var wait = Stopwatch.StartNew();
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE M SET Tag = 1 WHERE Notes = @p",
            new Dictionary<string, object?> { ["@p"] = Chained }));
        Assert.InRange(wait.ElapsedMilliseconds, 400, 1900);
        release.Join();
        TestDatabases.AwaitDeferredWrite(copy.Path);   // the UPDATE's pages go about 500 ms after it
        AssertNothingLocked(other, copy.Path);
    }

    // A result holds the shared byte on the first page of the chained memo of the row its reading is on, through the
    // connection's later statements, until the reading moves to its next row or is disposed; a query naming no
    // long-value column takes none; an enumeration of the table itself holds it the same way (measured: an OLE DB
    // reader holds the byte of the row it has fetched until its Read moves on or it is closed, with an UPDATE and a
    // SELECT run meanwhile; SELECT Id, V takes none; a DAO read-only recordset holds a field's byte while it stays on
    // the row).
    [Fact]
    public void A_result_holds_the_chained_memo_of_the_row_it_is_on_until_it_moves_on_or_is_disposed()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        (int first, _, _) = CreateMemos(engine, copy.Path);
        engine.ExecuteNonQuery("INSERT INTO M (Id, Tag) VALUES (3, 3)");
        using JetLockFile other = OtherUserOf(copy.Path);

        using (IEnumerator<object?[]> rows = engine.ExecuteQuery("SELECT Id, Notes FROM M").Rows.GetEnumerator())
        {
            Assert.True(rows.MoveNext());   // row 1: a value on one page
            AssertNothingLocked(other, copy.Path);
            Assert.True(rows.MoveNext());   // row 2: the chain
            Assert.Equal(Chained, rows.Current[1]);
            Assert.False(ExclusiveIsFree(other, first));
            Assert.True(SharedIsFree(other, first));
            Assert.Equal(1, engine.ExecuteNonQuery("UPDATE M SET Tag = 5 WHERE Id = 1"));
            Assert.Equal(3, engine.ExecuteQuery("SELECT Id FROM M").Rows.Count());
            Assert.False(ExclusiveIsFree(other, first));
            Assert.True(rows.MoveNext());   // row 3
            // Moved on, the byte goes with what waits to be written — the UPDATE's page too — about 500 ms on.
            TestDatabases.AwaitDeferredWrite(copy.Path);
            AssertNothingLocked(other, copy.Path);
        }

        using (IEnumerator<object?[]> rows = engine.ExecuteQuery("SELECT Id, Notes FROM M").Rows.GetEnumerator())
        {
            Assert.True(rows.MoveNext() && rows.MoveNext());
            Assert.False(ExclusiveIsFree(other, first));
        }
        TestDatabases.AwaitDeferredWrite(copy.Path);
        AssertNothingLocked(other, copy.Path);

        using (IEnumerator<object?[]> rows = engine.ExecuteQuery("SELECT Id, Tag FROM M").Rows.GetEnumerator())
        {
            Assert.True(rows.MoveNext() && rows.MoveNext());
            AssertNothingLocked(other, copy.Path);
        }

        Table table = database.OpenTable("M");
        using (IEnumerator<object?[]> rows = table.Rows().GetEnumerator())
        {
            Assert.True(rows.MoveNext() && rows.MoveNext());
            Assert.False(ExclusiveIsFree(other, first));
            Assert.True(rows.MoveNext());
            TestDatabases.AwaitDeferredWrite(copy.Path);
            AssertNothingLocked(other, copy.Path);
        }
        Assert.Equal(3, table.Rows().Count());
        TestDatabases.AwaitDeferredWrite(copy.Path);
        AssertNothingLocked(other, copy.Path);
    }

    // An UPDATE reads no long value its SET does not name, and a DELETE none it cannot lock (measured, with another
    // handle holding the first page of the row's chained memo exclusively: UPDATE … SET V = 9 of the row 1.3 ms; SET
    // Notes = 'x' 3624 after 2.19 s, 21 attempts of the shared byte; DELETE of the row 2.2 s, the row deleted and the
    // chain left).
    [Fact]
    public void An_UPDATE_reads_no_chained_memo_it_does_not_set_and_a_DELETE_goes_ahead_without_one_it_cannot_read()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        (int first, _, _) = CreateMemos(engine, copy.Path);
        using JetLockFile other = OtherUserOf(copy.Path);

        HoldExclusive(other, first);
        var wait = Stopwatch.StartNew();
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE M SET Tag = 2 WHERE Id = 2"));
        Assert.True(wait.ElapsedMilliseconds < 1000, $"The UPDATE took {wait.ElapsedMilliseconds} ms.");

        wait.Restart();
        Assert.Equal(CouldNotRead, Assert.Throws<InvalidOperationException>(
            () => engine.ExecuteNonQuery("UPDATE M SET Notes = 'x' WHERE Id = 2")).Message);
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 6000);

        wait.Restart();
        Assert.Equal(1, engine.ExecuteNonQuery("DELETE FROM M WHERE Id = 2"));
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 6000);
        ReleaseExclusive(other, first);
        Assert.Equal([1], engine.ExecuteQuery("SELECT Id FROM M").Rows.Select(r => Convert.ToInt32(r[0])));
        AssertNothingLocked(other, copy.Path);
    }

    // An UPDATE reads a chained memo its SET does not name only where a rule of the row needs the value. ACE 16
    // (measured, the file calls traced, these tables and this statement, row (2, 1, the chained memo), another handle
    // holding the chain's first page exclusively): with an index on the memo, with the memo NOT NULL, with a calculated
    // column reading it and with a CHECK that does not name it, UPDATE … SET Tag = 2 takes no lock on the chain and
    // succeeds at once (1.5 to 19 ms).
    [Theory]
    [InlineData("CREATE TABLE MI (Id LONG CONSTRAINT pkMI PRIMARY KEY, Tag LONG, Notes MEMO)", "CREATE INDEX ixMI ON MI (Notes)", "MI")]
    [InlineData("CREATE TABLE MN (Id LONG CONSTRAINT pkMN PRIMARY KEY, Tag LONG, Notes MEMO NOT NULL)", null, "MN")]
    [InlineData("CREATE TABLE MK (Id LONG CONSTRAINT pkMK PRIMARY KEY, Tag LONG, Notes MEMO, L LONG AS (Len([Notes])))", null, "MK")]
    [InlineData("CREATE TABLE MC2 (Id LONG CONSTRAINT pkMC2 PRIMARY KEY, Tag LONG, Notes MEMO, CONSTRAINT ckMC2 CHECK (Tag > 0))", null, "MC2")]
    public void An_UPDATE_reads_no_chained_memo_it_does_not_set_for_an_index_a_required_column_a_calculated_column_or_another_columns_CHECK(
        string create, string? index, string table)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery(create);
        if (index is not null) engine.ExecuteNonQuery(index);
        engine.ExecuteNonQuery($"INSERT INTO {table} (Id, Tag, Notes) VALUES (2, 1, @p)", new Dictionary<string, object?> { ["@p"] = Chained });
        TestDatabases.AwaitDeferredWrite(database);
        int first = Assert.Single(HoldingText(copy.Path, '币'));
        using JetLockFile other = OtherUserOf(copy.Path);

        HoldExclusive(other, first);
        var wait = Stopwatch.StartNew();
        Assert.Equal(1, engine.ExecuteNonQuery($"UPDATE {table} SET Tag = 2 WHERE Id = 2"));
        Assert.True(wait.ElapsedMilliseconds < 1000, $"The UPDATE took {wait.ElapsedMilliseconds} ms.");
        ReleaseExclusive(other, first);
        Assert.Equal(2, Convert.ToInt32(engine.ExecuteQuery($"SELECT Tag FROM {table} WHERE Id = 2").Rows.Single()[0], System.Globalization.CultureInfo.InvariantCulture));
    }

    // A DELETE reads no chained memo for a rule of the row. ACE 16 (measured, the file calls traced, these tables and
    // this statement, row (2, 1, the chained memo), another handle holding the chain's first page exclusively): with a
    // CHECK that names the memo, with the memo NOT NULL, with a CHECK that reads the table in a subquery and with a
    // calculated column reading the memo, DELETE … WHERE Id = 2 waits the one round of the chain's own lock (2.2 to
    // 2.3 s), deletes the row and leaves the chain.
    [Theory]
    [InlineData("CREATE TABLE MK (Id LONG CONSTRAINT pkMK PRIMARY KEY, Tag LONG, Notes MEMO, L LONG AS (Len([Notes])))", "MK")]
    [InlineData("CREATE TABLE MC (Id LONG CONSTRAINT pkMC PRIMARY KEY, Tag LONG, Notes MEMO, CONSTRAINT ckMC CHECK (Len(Notes) > 0))", "MC")]
    [InlineData("CREATE TABLE MN (Id LONG CONSTRAINT pkMN PRIMARY KEY, Tag LONG, Notes MEMO NOT NULL)", "MN")]
    [InlineData("CREATE TABLE MS (Id LONG CONSTRAINT pkMS PRIMARY KEY, Tag LONG, Notes MEMO, CONSTRAINT ckMS CHECK ((SELECT COUNT(*) FROM MS) < 5))", "MS")]
    public void A_DELETE_reads_no_chained_memo_for_a_CHECK_or_a_required_column(string create, string table)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery(create);
        engine.ExecuteNonQuery($"INSERT INTO {table} (Id, Tag, Notes) VALUES (2, 1, @p)", new Dictionary<string, object?> { ["@p"] = Chained });
        TestDatabases.AwaitDeferredWrite(database);
        int first = Assert.Single(HoldingText(copy.Path, '币'));
        using JetLockFile other = OtherUserOf(copy.Path);

        HoldExclusive(other, first);
        var wait = Stopwatch.StartNew();
        Assert.Equal(1, engine.ExecuteNonQuery($"DELETE FROM {table} WHERE Id = 2"));
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 3800);
        ReleaseExclusive(other, first);
        Assert.Empty(engine.ExecuteQuery($"SELECT Id FROM {table}").Rows);
        Assert.Single(HoldingText(copy.Path, '币'));
    }

    // Where a statement reads a chained memo it does not set — for a CHECK that names it, or to key an index entry
    // again — and another user holds the chain's first page exclusively, it fails after one round of retries with the
    // error of what asked for the value. ACE 16 (measured, the file calls traced, these tables and statements, row
    // (2, 1, the chained memo)): the CHECK's 3802, naming the first CHECK that names the memo; 3709 for the entry of an
    // index on (Tag, Notes) an UPDATE of Tag keys again; 3709 for a DELETE of a row whose memo an index has. The row is
    // left as it was.
    [Theory]
    [InlineData("CREATE TABLE MC (Id LONG CONSTRAINT pkMC PRIMARY KEY, Tag LONG, Notes MEMO, CONSTRAINT ckMC CHECK (Len(Notes) > 0))",
        null, "UPDATE MC SET Tag = 2 WHERE Id = 2", "Error evaluating ckMC CHECK constraint. ckMC")]
    [InlineData("CREATE TABLE MD (Id LONG CONSTRAINT pkMD PRIMARY KEY, Tag LONG, Notes MEMO, CONSTRAINT ckMD1 CHECK (Tag > 0), CONSTRAINT ckMD2 CHECK (Len(Notes) > 0))",
        null, "UPDATE MD SET Tag = 2 WHERE Id = 2", "Error evaluating ckMD2 CHECK constraint. ckMD2")]
    [InlineData("CREATE TABLE MI2 (Id LONG CONSTRAINT pkMI2 PRIMARY KEY, Tag LONG, Notes MEMO)",
        "CREATE INDEX ixMI2 ON MI2 (Tag, Notes)", "UPDATE MI2 SET Tag = 2 WHERE Id = 2", "The search key was not found in any record.")]
    [InlineData("CREATE TABLE MI (Id LONG CONSTRAINT pkMI PRIMARY KEY, Tag LONG, Notes MEMO)",
        "CREATE INDEX ixMI ON MI (Notes)", "DELETE FROM MI WHERE Id = 2", "The search key was not found in any record.")]
    public void A_chained_memo_read_for_a_CHECK_or_an_index_key_and_refused_fails_with_the_CHECKs_or_the_keys_error(
        string create, string? index, string statement, string error)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery(create);
        if (index is not null) engine.ExecuteNonQuery(index);
        string table = statement.Split(' ')[statement.StartsWith("DELETE", StringComparison.Ordinal) ? 2 : 1];
        engine.ExecuteNonQuery($"INSERT INTO {table} (Id, Tag, Notes) VALUES (2, 1, @p)", new Dictionary<string, object?> { ["@p"] = Chained });
        TestDatabases.AwaitDeferredWrite(database);
        int first = Assert.Single(HoldingText(copy.Path, '币'));
        using JetLockFile other = OtherUserOf(copy.Path);

        HoldExclusive(other, first);
        var wait = Stopwatch.StartNew();
        Assert.Equal(error, Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery(statement)).Message);
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 3800);
        ReleaseExclusive(other, first);
        Assert.Equal("2,1,5000", string.Join(",", engine.ExecuteQuery($"SELECT Id, Tag, Len(Notes) FROM {table}").Rows.Single()));
    }

    // Where an UPDATE that does not set a memo keys an index entry holding it again, the memo is read and stays. ACE 16
    // (measured, these tables, rows and statements): the self-referencing TS with an index on (P, Notes), whose second
    // row's P a cascade sets while the statement is still to write that row, ends as (11, Null, 5, 'root') and
    // (12, 11, 5, the 5000 characters), found by P = 11; MX with an index on (Tag, Notes) ends as (2, 2, the 5000
    // characters), found by Tag = 2, and its DELETE leaves no row. The calculated column of MXK is LibRed's own case:
    // ACE's OLE DB provider writes no row of a table DAO gave such a column.
    [Fact]
    public void An_UPDATE_keying_an_index_or_computing_a_column_from_a_memo_it_does_not_set_keeps_the_memo()
    {
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        var chained = new Dictionary<string, object?> { ["@p"] = Chained };
        string Rows(string sql) => string.Join(" ; ", engine.ExecuteQuery(sql).Rows.Select(r => string.Join(",", r)));

        engine.ExecuteNonQuery("CREATE TABLE TS (Id LONG CONSTRAINT pkTS PRIMARY KEY, P LONG, Tag LONG, Notes MEMO, CONSTRAINT fkTS FOREIGN KEY (P) REFERENCES TS (Id) ON UPDATE CASCADE)");
        engine.ExecuteNonQuery("CREATE INDEX ixTS ON TS (P, Notes)");
        engine.ExecuteNonQuery("INSERT INTO TS (Id, P, Tag, Notes) VALUES (1, NULL, 1, 'root')");
        engine.ExecuteNonQuery("INSERT INTO TS (Id, P, Tag, Notes) VALUES (2, 1, 1, @p)", chained);
        Assert.Equal(2, engine.ExecuteNonQuery("UPDATE TS SET Id = Id + 10, Tag = 5"));
        Assert.Equal("11,,5,4 ; 12,11,5,5000", Rows("SELECT Id, P, Tag, Len(Notes) FROM TS ORDER BY Id"));
        Assert.Equal("12", Rows("SELECT Id FROM TS WHERE P = 11"));

        engine.ExecuteNonQuery("CREATE TABLE MX (Id LONG CONSTRAINT pkMX PRIMARY KEY, Tag LONG, Notes MEMO)");
        engine.ExecuteNonQuery("CREATE INDEX ixMX ON MX (Tag, Notes)");
        engine.ExecuteNonQuery("INSERT INTO MX (Id, Tag, Notes) VALUES (2, 1, @p)", chained);
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE MX SET Tag = 2 WHERE Id = 2"));
        Assert.Equal("2,2,5000", Rows("SELECT Id, Tag, Len(Notes) FROM MX WHERE Tag = 2"));
        // Through the Core API, the column that differs not said to be set: the entry is still keyed again.
        Table mx = database.OpenTable("MX");
        (RowId id, object?[] row) = mx.Rows().WithIds().Single();
        row[1] = 3;
        mx.Update(id, row, new HashSet<int>());
        Assert.Equal("", Rows("SELECT Id FROM MX WHERE Tag = 2"));
        Assert.Equal("2,3,5000", Rows("SELECT Id, Tag, Len(Notes) FROM MX WHERE Tag = 3"));
        Assert.Equal(1, engine.ExecuteNonQuery("DELETE FROM MX WHERE Id = 2"));
        Assert.Equal("0", Rows("SELECT COUNT(*) FROM MX"));

        engine.ExecuteNonQuery("CREATE TABLE MXK (Id LONG CONSTRAINT pkMXK PRIMARY KEY, Tag LONG, Notes MEMO, L LONG AS (Len([Notes])+[Tag]))");
        engine.ExecuteNonQuery("INSERT INTO MXK (Id, Tag, Notes) VALUES (2, 1, @p)", chained);
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE MXK SET Tag = 2 WHERE Id = 2"));
        Assert.Equal("2,5002,5000", Rows("SELECT Tag, L, Len(Notes) FROM MXK"));
    }

    // A writer of a chained memo takes its shared byte on the chain's first page and then the exclusive lock on top of
    // it (measured: DELETE and every UPDATE naming the column lock the user's byte, then the upgrade): refused the
    // upgrade by another user's shared byte, it holds its own byte while it waits.
    [Fact]
    public void A_DELETE_of_a_chained_memo_holds_its_shared_byte_while_it_waits_for_the_upgrade()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        (int first, _, _) = CreateMemos(engine, copy.Path);
        using JetLockFile other = OtherUserOf(copy.Path);

        long reading = JetLockLayout.SharedByte(JetLockRegion.WriteRead, first, OtherUser);
        long libReds = JetLockLayout.SharedByte(JetLockRegion.WriteRead, first, database.Channel.UserNumber!.Value);
        Assert.True(other.TryLock(reading, 1));
        bool? heldMeanwhile = null;
        Thread probe = OnOwnThread(() =>
        {
            Thread.Sleep(800);
            bool free = other.TryLock(libReds, 1);
            if (free) other.Unlock(libReds, 1);
            heldMeanwhile = !free;
        });
        Assert.Equal(1, engine.ExecuteNonQuery("DELETE FROM M WHERE Id = 2"));
        probe.Join();
        other.Unlock(reading, 1);
        Assert.True(heldMeanwhile);
        TestDatabases.AwaitDeferredWrite(copy.Path);   // the DELETE's pages go about 500 ms after it
        AssertNothingLocked(other, copy.Path);
    }

    // An UPDATE replacing a chained memo locks the old chain's first page exclusively, and another user reading the
    // value — its shared byte on that page — refuses it with ACE's 3202 once the retries are spent (measured).
    [Fact]
    public void An_UPDATE_replacing_a_chained_memo_another_user_is_reading_fails_with_3202_after_the_retries()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        (int first, _, _) = CreateMemos(engine, copy.Path);
        using JetLockFile other = OtherUserOf(copy.Path);

        long reading = JetLockLayout.SharedByte(JetLockRegion.WriteRead, first, OtherUser);
        Assert.True(other.TryLock(reading, 1));
        var wait = Stopwatch.StartNew();
        var refused = Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery(
            "UPDATE M SET Notes = @p WHERE Id = 2", new Dictionary<string, object?> { ["@p"] = OnePage + "x" }));
        wait.Stop();
        Assert.Equal(CouldNotSave, refused.Message);
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);

        // Another of the row's columns is no reason to stop.
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE M SET Tag = 2 WHERE Id = 2"));
        other.Unlock(reading, 1);
        Assert.Equal(Chained, (string?)engine.ExecuteQuery("SELECT Notes FROM M WHERE Id = 2").Rows.Single()[0]);

        // Let go, it goes ahead; the lock goes about 500 ms after the statement, inside a transaction too, not at its
        // COMMIT (measured, ACE 16: the upgrade and the byte let go 514 ms after the UPDATE, nothing written).
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE M SET Notes = @p WHERE Id = 2",
            new Dictionary<string, object?> { ["@p"] = OnePage + "x" }));
        Assert.False(ExclusiveIsFree(other, first));
        Assert.InRange(TestDatabases.AwaitPageFree(copy.Path, first).TotalMilliseconds, 200, TestDatabases.DeferredWriteBound.TotalMilliseconds);
        Assert.True(ExclusiveIsFree(other, first));
        engine.ExecuteNonQuery("COMMIT");
        AssertNothingLocked(other, copy.Path);
        Assert.Equal(OnePage + "x", (string?)engine.ExecuteQuery("SELECT Notes FROM M WHERE Id = 2").Rows.Single()[0]);
    }

    // A connection whose cached free-pages map still offers a page another connection has emptied and given back puts no
    // row on it (measured, ACE 16, two connections, this table, these rows and statements, the file calls traced): with the
    // page before it held, it locks the page, reads it released, leaves it unwritten and puts the row on a page appended;
    // with the page before it too full, it clears that one's bit and goes on from the map as read under its lock, which
    // no longer has the released page, and does not lock it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_INSERT_puts_no_row_on_a_page_another_connection_gave_back(bool earlierPageHeld)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase earlier = JetDatabase.Open(copy.Path, JetOpenMode.Default)) CreateGivenBack(new QueryEngine(earlier));

        using (JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default))
        using (JetDatabase second = JetDatabase.Open(copy.Path, JetOpenMode.Default))
        {
            var engine = new QueryEngine(database);
            Assert.Equal(9, engine.ExecuteQuery("SELECT Id FROM G WHERE T1 > ''").Rows.Count());
            int first = PageOfRow(database, "G", 2), last = PageOfRow(database, "G", 10);
            Assert.NotEqual(first, last);
            Assert.Equal(2, new QueryEngine(second).ExecuteNonQuery("DELETE FROM G WHERE Id IN (9, 10)"));
            TestDatabases.AwaitDeferredWrite(second);
            byte[] released = TestDatabases.ReadPage(copy.Path, last);
            Assert.Equal(PageType.ReleasedDataPage, PageHeader.ReadType(released));
            using JetLockFile other = OtherUserOf(copy.Path);

            if (earlierPageHeld) HoldExclusive(other, first);
            Assert.Equal(1, engine.ExecuteNonQuery(earlierPageHeld
                ? "INSERT INTO G (Id, T1) VALUES (20, String(240, 'x'))"
                : "INSERT INTO G (Id, T1, T2) VALUES (20, String(240, 'x'), String(240, 'y'))"));
            Assert.Equal(!earlierPageHeld, ExclusiveIsFree(other, last));
            if (earlierPageHeld) ReleaseExclusive(other, first);
            TestDatabases.AwaitDeferredWrite(database);
            Assert.Equal(released, TestDatabases.ReadPage(copy.Path, last));
        }

        using JetDatabase reopened = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        Assert.Equal("2,3,4,5,6,7,8,20", string.Join(",", new QueryEngine(reopened)
            .ExecuteQuery("SELECT Id FROM G WHERE T1 > '' ORDER BY Id").Rows.Select(r => r[0])));
        TestDatabases.AssertPageOwnership(reopened);
    }

    // The same of a Memo value kept on a page of several: the page another connection emptied is locked, read released and
    // left, and the value goes on a page appended (measured, ACE 16, this table, these rows and statements).
    [Fact]
    public void A_Memo_value_goes_on_no_long_value_page_another_connection_gave_back()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase earlier = JetDatabase.Open(copy.Path, JetOpenMode.Default))
        {
            var setup = new QueryEngine(earlier);
            setup.ExecuteNonQuery("CREATE TABLE L (Id LONG CONSTRAINT pkL PRIMARY KEY, M MEMO)");
            for (int i = 1; i <= 2; i++) setup.ExecuteNonQuery($"INSERT INTO L (Id, M) VALUES ({i}, String(200, 'm'))");
            setup.ExecuteNonQuery("INSERT INTO L (Id) VALUES (3)");
        }

        using (JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default))
        using (JetDatabase second = JetDatabase.Open(copy.Path, JetOpenMode.Default))
        {
            var engine = new QueryEngine(database);
            Assert.Equal(2, engine.ExecuteQuery("SELECT Id FROM L WHERE M > ''").Rows.Count());
            Assert.Equal(2, new QueryEngine(second).ExecuteNonQuery("DELETE FROM L WHERE Id IN (1, 2)"));
            TestDatabases.AwaitDeferredWrite(second);
            int pages = FileBytes(copy.Path).Length / PageSize(copy.Path);
            int page = Assert.Single(Enumerable.Range(1, pages - 1), p => TestDatabases.ReadPage(copy.Path, p) is var bytes
                && PageHeader.ReadType(bytes) == PageType.ReleasedDataPage && bytes.AsSpan(4, 4).SequenceEqual("LVAL"u8));
            byte[] released = TestDatabases.ReadPage(copy.Path, page);
            using JetLockFile other = OtherUserOf(copy.Path);

            Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO L (Id, M) VALUES (20, String(200, 'x'))"));
            Assert.False(ExclusiveIsFree(other, page));
            TestDatabases.AwaitDeferredWrite(database);
            Assert.Equal(released, TestDatabases.ReadPage(copy.Path, page));
        }

        using JetDatabase reopened = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        Assert.Equal(new string('x', 200), new QueryEngine(reopened).ExecuteQuery("SELECT M FROM L WHERE Id = 20").Rows.Single()[0]);
        TestDatabases.AssertPageOwnership(reopened);
    }

    // An UPDATE refused an index page has the old value's chain locked by then. It lets the row's page go as it fails,
    // and the chain's first page about 500 ms after (measured, ACE 16, this table, these rows and this statement, the
    // file calls traced: 515 ms).
    [Fact]
    public void An_UPDATE_refused_an_index_page_lets_the_rows_page_go_and_the_old_chains_first_page_500_ms_after()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE S (Id LONG CONSTRAINT pkS PRIMARY KEY, K TEXT(40), N LONG, F TEXT(255), M MEMO)");
        engine.ExecuteNonQuery("CREATE INDEX ixK ON S (K)");
        engine.ExecuteNonQuery("CREATE INDEX ixN ON S (N)");
        for (int i = 1; i <= 5; i++)
            engine.ExecuteNonQuery($"INSERT INTO S (Id, K, N, F, M) VALUES ({i}, 'k{i}', {i}, 'f', '{new string('m', 3000)}')");
        TestDatabases.AwaitDeferredWrite(database);
        int data = PageOfRow(database, "S", 3);
        int index = database.Catalog.FindTable("S")!.Indexes.Single(i => i.Name == "ixK").RootPage;
        int pages = FileBytes(copy.Path).Length / PageSize(copy.Path);
        int[] longValues = [.. Enumerable.Range(1, pages - 1).Where(p =>
            TestDatabases.ReadPage(copy.Path, p).AsSpan(4, 4).SequenceEqual("LVAL"u8))];
        TestDatabases.AwaitDeferredWrite(database);   // the byte of the read above
        using JetLockFile other = OtherUserOf(copy.Path);

        HoldExclusive(other, index);
        var refused = Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery(
            $"UPDATE S SET K = 'zz', N = 40, F = 'g', M = '{new string('q', 3000)}' WHERE Id = 3"));
        Assert.Equal(CurrentlyLocked, refused.Message);
        Assert.True(ExclusiveIsFree(other, data));
        int chain = Assert.Single(longValues, p => !ExclusiveIsFree(other, p));
        Assert.InRange(TestDatabases.AwaitPageFree(copy.Path, chain).TotalMilliseconds, 200, TestDatabases.DeferredWriteBound.TotalMilliseconds);
        ReleaseExclusive(other, index);
        TestDatabases.AwaitDeferredWrite(database);
        AssertNothingLocked(other, copy.Path);
    }

    // An INSERT never waits for a data page another user holds: ACE puts the row on the next page of the table's free map
    // that has room, in page order, and with all of those held on a page it appends — the full tail's bit cleared as
    // usual, each held page's bit left set — and once they are let go the next INSERT goes back to the first. No error,
    // no wait (9–10 ms, as with nothing held), the slot one higher and the AutoNumbers contiguous (measured, ACE 16, this
    // table: 204 rows of 50 characters on six data pages, five rows deleted from each of the first three).
    [Fact]
    public void An_INSERT_puts_its_row_beside_data_pages_another_user_holds_without_waiting()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase database = OpenLogged(copy.Path))
        {
            var engine = new QueryEngine(database);
            int[] pages = CreateRoomOnThreePages(engine, database);
            Assert.Equal([pages[0], pages[1], pages[2], pages[5]], FreePages(database));
            using JetLockFile other = OtherUserOf(copy.Path);
            int id = 204;
            int Insert()
            {
                var wait = Stopwatch.StartNew();
                Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO BT (Kv, Wide) VALUES (1000, String(50, 'z'))"));
                wait.Stop();
                Assert.True(wait.ElapsedMilliseconds < 1000, $"The INSERT took {wait.ElapsedMilliseconds} ms.");
                Assert.Equal(++id, Convert.ToInt32(engine.ExecuteQuery("SELECT @@IDENTITY").Rows.Single()[0]));
                return PageOf(database, id);
            }

            HoldExclusive(other, pages[0]);
            Assert.Equal(pages[1], Insert());
            Assert.Equal(pages[1], Insert());
            HoldExclusive(other, pages[1]);
            Assert.Equal(pages[2], Insert());
            HoldExclusive(other, pages[2]);
            int appended = Insert();
            Assert.DoesNotContain(appended, pages);
            Assert.Equal(appended, Insert());
            Assert.Equal([pages[0], pages[1], pages[2], appended], FreePages(database));
            TestDatabases.AssertPageOwnership(database);

            foreach (int page in pages[..3]) ReleaseExclusive(other, page);
            Assert.Equal(pages[0], Insert());
            AssertNothingLocked(other, copy.Path);
            other.Dispose();
        }

        using JetDatabase reopened = JetDatabase.Open(copy.Path);
        TestDatabases.AssertPageOwnership(reopened);
        Assert.Equal(195, Convert.ToInt32(new QueryEngine(reopened).ExecuteQuery("SELECT COUNT(*) FROM BT").Rows.Single()[0]));
    }

    // An UPDATE that grows a row out of its page moves it as an INSERT places a row: past a held page to the next in the
    // free map with room, and with those held to a page it appends. No error, no wait (about 9 ms, as with nothing held)
    // (measured, ACE 16, this table: the row of Id 103, on a full page, set to 250 characters).
    [Fact]
    public void An_UPDATE_moving_a_row_puts_it_beside_data_pages_another_user_holds_without_waiting()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase database = OpenLogged(copy.Path))
        {
            var engine = new QueryEngine(database);
            int[] pages = CreateRoomOnThreePages(engine, database);
            using JetLockFile other = OtherUserOf(copy.Path);
            int MovedTo(int id)
            {
                var wait = Stopwatch.StartNew();
                Assert.Equal(1, engine.ExecuteNonQuery($"UPDATE BT SET Wide = String(250, 'y') WHERE Id = {id}"));
                wait.Stop();
                Assert.True(wait.ElapsedMilliseconds < 1000, $"The UPDATE took {wait.ElapsedMilliseconds} ms.");
                Assert.Equal(new string('y', 250), engine.ExecuteQuery($"SELECT Wide FROM BT WHERE Id = {id}").Rows.Single()[0]);
                return TestDatabases.Relocation(database, "BT", id).Moved;
            }

            HoldExclusive(other, pages[0]);
            Assert.Equal(pages[1], MovedTo(103));
            HoldExclusive(other, pages[1]);
            HoldExclusive(other, pages[2]);
            int appended = MovedTo(104);
            Assert.DoesNotContain(appended, pages);
            TestDatabases.AssertPageOwnership(database);
            foreach (int page in pages[..3]) ReleaseExclusive(other, page);
            AssertNothingLocked(other, copy.Path);
            other.Dispose();
        }

        using JetDatabase reopened = JetDatabase.Open(copy.Path);
        TestDatabases.AssertPageOwnership(reopened);
    }

    // An UPDATE of a row that was moved out of its page writes the page holding its pointer with the page it was moved
    // to, though the pointer stays as it is. ACE 16 (measured, the file calls traced: a row of RL grown out of its page,
    // then UPDATE RL SET A = 5 and SET F = String(100, 'q') of it): the pointer's page locked, then the page the row is
    // on, and both written.
    [Fact]
    public void An_UPDATE_of_a_relocated_row_writes_the_page_holding_its_pointer_too()
    {
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        int[] pages = CreateRoomOnThreePages(engine, database);
        int id = database.ReadConsistent(() => Convert.ToInt32(   // a row on a full page
            database.OpenTable("BT").Rows().WithIds().First(r => r.Id.Page == pages[3]).Values[0]));
        Assert.Equal(1, engine.ExecuteNonQuery($"UPDATE BT SET Wide = String(250, 'y') WHERE Id = {id}"));
        (int pointer, int moved) = TestDatabases.Relocation(database, "BT", id);
        Assert.NotEqual(pointer, moved);

        byte pointerMarked = Writes(copy.Path, pointer), movedMarked = Writes(copy.Path, moved);
        Assert.Equal(1, engine.ExecuteNonQuery($"UPDATE BT SET Kv = 5 WHERE Id = {id}"));
        TestDatabases.AwaitDeferredWrite(database);   // both are in the file about 500 ms after the UPDATE
        Assert.NotEqual(movedMarked, Writes(copy.Path, moved));
        Assert.NotEqual(pointerMarked, Writes(copy.Path, pointer));
    }

    // An UPDATE or a DELETE of a relocated row locks the page the row was moved to before it reads anything of it, and
    // goes on from that page as read under the lock. ACE 16 (measured, the file calls traced: a row of R grown out of its
    // full page, then UPDATE R SET A = 5 of it, and DELETE of it): the pointer's page locked and read, then the page the
    // row is on locked and read, both written. So another user's change made while it held that page is kept — to
    // another row of the page, and to the relocated row itself, whose pointer's page that change leaves as it was (ACE
    // 16, two connections: the second's change to the moved row kept, the first's SET on top — locking.md §7.2,
    // PageLockAccessTests).
    [Theory]
    [InlineData("UPDATE BT SET Kv = 5 WHERE Id = {0}", false)]
    [InlineData("DELETE FROM BT WHERE Id = {0}", false)]
    [InlineData("UPDATE BT SET Kv = 5 WHERE Id = {0}", true)]
    public void A_write_of_a_relocated_row_keeps_another_users_change_to_the_page_it_was_moved_to(string statement, bool sameRow)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        int[] pages = CreateRoomOnThreePages(engine, database);
        int id = database.ReadConsistent(() => Convert.ToInt32(   // a row on a full page
            database.OpenTable("BT").Rows().WithIds().First(r => r.Id.Page == pages[3]).Values[0]));
        Assert.Equal(1, engine.ExecuteNonQuery($"UPDATE BT SET Wide = String(250, 'y') WHERE Id = {id}"));
        (int pointer, int moved) = TestDatabases.Relocation(database, "BT", id);
        Assert.NotEqual(pointer, moved);
        int marked = sameRow ? id : database.ReadConsistent(() => Convert.ToInt32(   // another row of the page it was moved to
            database.OpenTable("BT").Rows().WithIds().First(r => r.Id.Page == moved && Convert.ToInt32(r.Values[0]) != id).Values[0]));
        // The moved row keeps a length its own page has no room for: ACE puts the row back in its own slot at 'MARKERAAAAAA'
        // alone, and leaves it where it was moved to with 200 characters more (measured, this table and row).
        string rest = sameRow ? new('y', 200) : "";
        Assert.Equal(1, engine.ExecuteNonQuery($"UPDATE BT SET Wide = 'MARKERAAAAAA{rest}' WHERE Id = {marked}"));
        TestDatabases.AwaitDeferredWrite(database);
        Assert.Equal((pointer, moved), TestDatabases.Relocation(database, "BT", id));   // still moved to that page
        Assert.Equal("MARKERAAAAAA" + rest, engine.ExecuteQuery($"SELECT Wide FROM BT WHERE Id = {marked}").Rows.Single()[0]);   // cached

        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, moved);
        int affected = -1;
        Thread run = OnOwnThread(() => affected = engine.ExecuteNonQuery(
            string.Format(System.Globalization.CultureInfo.InvariantCulture, statement, id)));
        Thread.Sleep(400);
        Assert.True(run.IsAlive);   // waiting for the page the row was moved to
        Assert.False(ExclusiveIsFree(other, pointer));   // the pointer's page locked first, ACE's order
        RewriteInFile(copy.Path, "MARKERAAAAAA", "MARKERBBBBBB");   // the other user's change
        WriteSlot(copy.Path, OtherUser, (ushort)(Slot(copy.Path, OtherUser) + 1));
        ReleaseExclusive(other, moved);

        run.Join();
        Assert.Equal(1, affected);
        TestDatabases.AwaitDeferredWrite(database);
        if (statement.StartsWith("DELETE", StringComparison.Ordinal))
        {
            Assert.Empty(engine.ExecuteQuery($"SELECT Id FROM BT WHERE Id = {id}").Rows);
            Assert.Equal("MARKERBBBBBB", engine.ExecuteQuery($"SELECT Wide FROM BT WHERE Id = {marked}").Rows.Single()[0]);
        }
        else
        {
            Assert.Equal("MARKERBBBBBB" + rest, engine.ExecuteQuery($"SELECT Wide FROM BT WHERE Id = {marked}").Rows.Single()[0]);
            Assert.Equal(5, Convert.ToInt32(engine.ExecuteQuery($"SELECT Kv FROM BT WHERE Id = {id}").Rows.Single()[0]));
        }
        AssertNothingLocked(other, copy.Path);
    }

    // A statement holds the page a relocated row was moved to for that row, so another of its rows passed over on that page
    // does not let it go while the relocated row is still to be written: the row is written under the lock its page was
    // read under (CLAUDE.md, lock before read; locking.md §11.2). The relocated row passed over itself, the page goes
    // with the page of its pointer, at once: ACE 16 (measured, the file calls traced, this table, UPDATE BT SET Kv = 9
    // WHERE Id = 103 AND Kv = 103 in a transaction after another connection set the relocated row's Kv) locks the
    // pointer's page and the page the row was moved to, and lets go of both inside the statement.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_row_passed_over_on_the_page_a_relocated_row_was_moved_to_leaves_that_page_held(bool relocatedPassedOver)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        int[] pages = CreateRoomOnThreePages(engine, database);
        int id = database.ReadConsistent(() => Convert.ToInt32(   // a row on a full page
            database.OpenTable("BT").Rows().WithIds().First(r => r.Id.Page == pages[3]).Values[0]));
        Assert.Equal(1, engine.ExecuteNonQuery($"UPDATE BT SET Wide = String(250, 'y') WHERE Id = {id}"));
        (int pointer, int moved) = TestDatabases.Relocation(database, "BT", id);
        Assert.NotEqual(pointer, moved);
        TestDatabases.AwaitDeferredWrite(database);
        (RowId relocated, RowId besideIt) = database.ReadConsistent(() =>
        {
            var rows = database.OpenTable("BT").Rows().WithIds().ToList();
            return (rows.Single(r => Convert.ToInt32(r.Values[0]) == id).Id,
                rows.First(r => r.Id.Page == moved && Convert.ToInt32(r.Values[0]) != id).Id);
        });
        using JetLockFile other = OtherUserOf(copy.Path);

        database.BeginTransaction();
        database.WriteExclusive(() =>
        {
            Table bt = database.OpenTable("BT");
            bt.LockRow(relocated, out _);
            if (relocatedPassedOver)
            {
                bt.PassOver(relocated);
                Assert.True(ExclusiveIsFree(other, moved));
                Assert.True(ExclusiveIsFree(other, pointer));
            }
            bt.LockRow(besideIt, out _);
            bt.PassOver(besideIt);
            Assert.Equal(relocatedPassedOver, ExclusiveIsFree(other, moved));
            return 0;
        });
        database.Rollback();
        AssertNothingLocked(other, copy.Path);
    }

    // A write goes down an index of more than two levels with its exclusive lock on the root and on the leaf, and its
    // shared byte on each node between them. ACE 16 (measured, the file calls traced, a four-level index on a
    // TEXT(255) column): INSERT — the root exclusively, two nodes with the shared byte, the leaf exclusively — and
    // DELETE and an UPDATE moving the key the same; the bytes go with the statement's pages. With another user's
    // exclusive lock on a node the INSERT and the DELETE are each refused after one round with 3624, "Could not read the
    // record; currently locked by another user."; beside another user's shared byte there they go ahead.
    [Fact]
    public void A_write_goes_down_a_deep_index_with_its_shared_byte_on_the_nodes_between_the_root_and_the_leaf()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE PT (K TEXT(255) CONSTRAINT pkPT PRIMARY KEY, I LONG)");
        engine.ExecuteNonQuery("INSERT INTO PT (K, I) VALUES (Format(1, '0000') & String(240, 'k'), 1)");
        for (int n = 1; n < 512; n *= 2)
            engine.ExecuteNonQuery($"INSERT INTO PT (K, I) SELECT Format(I + {n}, '0000') & String(240, 'k'), I + {n} FROM PT");
        Catalog.TableDefinition table = database.Catalog.FindTable("PT")!;
        int root = table.Indexes.Single(i => i.IsPrimaryKey).RootPage;
        int levels = IndexLevels(copy.Path, root);
        Assert.True(levels >= 3, $"The index has {levels} levels.");
        int user = database.Channel.UserNumber!.Value;
        using JetLockFile other = OtherUserOf(copy.Path);

        // The index's nodes other than the root that LibRed holds in any way: the shared byte, or — a node a split
        // changed — the exclusive lock on top of it, as ACE upgrades it (measured).
        int HeldNodes()
        {
            int pageSize = PageSize(copy.Path);
            byte[] file = FileBytes(copy.Path);
            return Enumerable.Range(1, file.Length / pageSize - 1).Count(p => p != root && file[p * pageSize] == 0x03
                && BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(p * pageSize + 4)) == table.DefinitionPage
                && !ExclusiveIsFree(other, p));
        }

        // A DELETE changes no node: each node on its way holds the shared byte alone.
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Equal(1, engine.ExecuteNonQuery("DELETE FROM PT WHERE I = 300"));
        (int Page, bool Leaf)[] shared = SharedBytesOnIndexOf(other, copy.Path, table.DefinitionPage, user);
        Assert.False(ExclusiveIsFree(other, root));
        Assert.False(SharedIsFree(other, root));   // the root exclusively
        Assert.DoesNotContain(shared, p => p.Leaf || p.Page == root);
        Assert.Equal(levels - 2, shared.Length);
        int node = shared[0].Page;
        engine.ExecuteNonQuery("COMMIT");
        AssertNothingLocked(other, copy.Path);

        foreach (string statement in (string[])
            ["INSERT INTO PT (K, I) VALUES (Format(7, '0000') & String(240, 'j'), 9007)",
             "UPDATE PT SET K = Format(9, '0000') & String(240, 'j') WHERE I = 9007"])
        {
            engine.ExecuteNonQuery("BEGIN TRANSACTION");
            Assert.Equal(1, engine.ExecuteNonQuery(statement));
            Assert.False(SharedIsFree(other, root));
            Assert.True(HeldNodes() >= levels - 2, $"{statement}: {HeldNodes()} nodes held.");
            Assert.DoesNotContain(SharedBytesOnIndexOf(other, copy.Path, table.DefinitionPage, user), p => p.Leaf || p.Page == root);
            engine.ExecuteNonQuery("COMMIT");
            AssertNothingLocked(other, copy.Path);
        }

        // Another user's shared byte on a node stops nothing; its exclusive lock there refuses with ACE's 3624.
        int beside = Convert.ToInt32(engine.ExecuteQuery("SELECT TOP 1 I FROM PT WHERE I < 300 ORDER BY I DESC").Rows.Single()[0]);
        long byteOfOther = JetLockLayout.SharedByte(JetLockRegion.WriteRead, node, OtherUser);
        Assert.True(other.TryLock(byteOfOther, 1));
        Assert.Equal(1, engine.ExecuteNonQuery($"DELETE FROM PT WHERE I = {beside}"));
        other.Unlock(byteOfOther, 1);
        TestDatabases.AwaitDeferredWrite(copy.Path);   // the DELETE holds the node about 500 ms on
        HoldExclusive(other, node);
        var wait = Stopwatch.StartNew();
        var refused = Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery($"DELETE FROM PT WHERE I = {beside - 1}"));
        wait.Stop();
        ReleaseExclusive(other, node);
        Assert.Equal(CouldNotRead, refused.Message);
        Assert.InRange(wait.ElapsedMilliseconds, 1500, 10_000);
        AssertNothingLocked(other, copy.Path);
        Assert.Equal(1, engine.ExecuteNonQuery($"DELETE FROM PT WHERE I = {beside - 1}"));
    }

    // The table ACE's INSERT and UPDATE beside a held data page were measured on: BT, 204 rows of 50 characters filling six
    // data pages, five rows then deleted from each of the first three, so those three and the tail are in its free map;
    // returns the six data pages in page order.
    private static int[] CreateRoomOnThreePages(QueryEngine engine, JetDatabase database)
    {
        engine.ExecuteNonQuery("CREATE TABLE BT (Id AUTOINCREMENT PRIMARY KEY, Kv LONG, Wide TEXT(250))");
        for (int i = 1; i <= 204; i++) engine.ExecuteNonQuery($"INSERT INTO BT (Kv, Wide) VALUES ({i}, String(50, 'x'))");
        int[] onPage = [.. Enumerable.Range(1, 204).Select(id => PageOf(database, id))];
        int[] pages = [.. onPage.Distinct().Order()];
        Assert.Equal(6, pages.Length);
        foreach (int page in pages[..3])
        {
            int[] ids = [.. Enumerable.Range(1, 204).Where(id => onPage[id - 1] == page).Take(5)];
            Assert.Equal(5, engine.ExecuteNonQuery($"DELETE FROM BT WHERE Id IN ({string.Join(", ", ids)})"));
        }
        return pages;
    }

    private static int PageOf(JetDatabase database, int id) => database.ReadConsistent(() =>
        database.OpenTable("BT").Rows().WithIds().Single(r => Convert.ToInt32(r.Values[0]) == id).Id.Page);

    private static int[] FreePages(JetDatabase database) => database.ReadConsistent(() =>
        new Storage.UsageMap(database.Channel, database.Catalog.FindTable("BT")!).FreeDataPages().Order().ToArray());

    // A DELETE whose chained memo another user is reading waits out the retries and deletes the row anyway, leaving the
    // chain where it is: still allocated, still the column's — as ACE's DELETE does (measured, byte for byte, in
    // PageLockAccessTests).
    [Fact]
    public void A_DELETE_of_a_row_whose_chained_memo_another_user_is_reading_waits_and_deletes_it_leaving_the_chain()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        (int first, int[] rest, _) = CreateMemos(engine, copy.Path);
        using JetLockFile other = OtherUserOf(copy.Path);

        long reading = JetLockLayout.SharedByte(JetLockRegion.WriteRead, first, OtherUser);
        Assert.True(other.TryLock(reading, 1));
        var wait = Stopwatch.StartNew();
        Assert.Equal(1, engine.ExecuteNonQuery("DELETE FROM M WHERE Id = 2"));
        wait.Stop();
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);
        other.Unlock(reading, 1);
        TestDatabases.AwaitDeferredWrite(copy.Path);   // the DELETE's pages go about 500 ms after it
        AssertNothingLocked(other, copy.Path);
        Assert.Empty(engine.ExecuteQuery("SELECT Id FROM M WHERE Id = 2").Rows.ToList());

        // The chain's pages are still the column's, and none of them is free.
        other.Dispose();
        database.Dispose();
        using JetDatabase reopened = JetDatabase.Open(copy.Path);
        TestDatabases.AssertPageOwnership(reopened);
        Catalog.TableDefinition table = reopened.Catalog.FindTable("M")!;
        PageChannel channel = reopened.Channel;
        var maps = new Storage.UsageMap(channel, table);
        (int Row, int Page) owned = table.LongValueOwnedMaps.Single().Value;
        HashSet<int> ownedPages = [.. maps.PagesInMap(owned.Row, owned.Page)];
        (_, _, byte[] holder, Pages.DataPage.RowSlot slot) = TestDatabases.GlobalMap(channel, channel.Format.FreePagesMapPointerOffset);
        HashSet<int> free = [.. Storage.UsageMap.PagesInRecord(channel, holder.AsSpan(slot.Offset, slot.Length), null, "free")];
        foreach (int page in (int[])[first, .. rest])
        {
            Assert.Contains(page, ownedPages);
            Assert.DoesNotContain(page, free);
        }
    }

    // MSysObjects' definition page as ACE's session treats it (docs/format/locking.md §7.5, measured against ACE 16): a session
    // that has added or removed no row of a system table never locks or writes it for a row of an ordinary table. Here the
    // tables were made by an earlier connection; this one inserts, deletes and closes, and the page is not written — the
    // byte the other user changed behind the cache is still there.
    [Fact]
    public void A_session_that_has_written_no_system_table_row_does_not_rewrite_the_catalog_definition_page()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase earlier = OpenLogged(copy.Path))
            CreateTwoRows(new QueryEngine(earlier), earlier);

        JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        Assert.Equal(RowOne, ValueOf(engine, 1));
        int objects = CatalogDefinition(database, "MSysObjects");
        byte marked = Writes(copy.Path, objects);
        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO T (Id, A) VALUES (3, 'three')"));
        Assert.Equal(1, engine.ExecuteNonQuery("DELETE FROM T WHERE Id = 3"));
        Assert.Equal(marked, Writes(copy.Path, objects));
        int user = database.Channel.UserNumber!.Value;
        TestDatabases.AwaitDeferredWrite(database);   // the DELETE's batch, about 500 ms after it
        int slot = Slot(copy.Path, user);
        database.Dispose();
        Assert.Equal(marked, Writes(copy.Path, objects));
        Assert.Equal(slot, Slot(copy.Path, user));
    }

    // After the session's CREATE TABLE — committed, or rolled back — an INSERT and a DELETE going row by row lock MSysObjects'
    // definition page and write it with their batch, its bytes as the file had them; an UPDATE in place, a DELETE with
    // no WHERE of a table with no relationship or CHECK and an ADD COLUMN storing no property do not (measured).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void After_a_CREATE_TABLE_rows_added_or_removed_rewrite_the_catalog_definition_page(bool rolledBack)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase earlier = OpenLogged(copy.Path))
            CreateTwoRows(new QueryEngine(earlier), earlier);

        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        if (rolledBack) engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery("CREATE TABLE S (Id INTEGER)");
        if (rolledBack) engine.ExecuteNonQuery("ROLLBACK");
        int objects = CatalogDefinition(database, "MSysObjects");
        Assert.Equal(RowOne, ValueOf(engine, 1));

        byte marked = Writes(copy.Path, objects);
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE T SET A = 'BBBBBBBBBBBB' WHERE Id = 1"));
        engine.ExecuteNonQuery("ALTER TABLE T ADD COLUMN B TEXT(10)");
        Assert.Equal(marked, Writes(copy.Path, objects));

        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO T (Id, A) VALUES (3, 'three')"));
        Assert.NotEqual(marked, Writes(copy.Path, objects));

        marked = Writes(copy.Path, objects);
        Assert.Equal(1, engine.ExecuteNonQuery("DELETE FROM T WHERE Id = 3"));
        Assert.NotEqual(marked, Writes(copy.Path, objects));

        // A design change other than that ADD COLUMN, and an UPDATE through a join, rewrite it too (measured).
        marked = Writes(copy.Path, objects);
        engine.ExecuteNonQuery("CREATE INDEX ixA ON T (A)");
        Assert.NotEqual(marked, Writes(copy.Path, objects));
        marked = Writes(copy.Path, objects);
        engine.ExecuteNonQuery("ALTER TABLE T ADD COLUMN D LONG DEFAULT 7");
        Assert.NotEqual(marked, Writes(copy.Path, objects));
        engine.ExecuteNonQuery("CREATE TABLE J (Id INTEGER, V INTEGER)");
        engine.ExecuteNonQuery("INSERT INTO J (Id, V) VALUES (1, 0)");
        marked = Writes(copy.Path, objects);
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE T INNER JOIN J ON T.Id = J.Id SET T.A = 'joined'"));
        Assert.NotEqual(marked, Writes(copy.Path, objects));

        marked = Writes(copy.Path, objects);
        Assert.Equal(2, engine.ExecuteNonQuery("DELETE FROM T"));
        Assert.Equal(marked, Writes(copy.Path, objects));
        using JetLockFile other = OtherUserOf(copy.Path);
        TestDatabases.AwaitDeferredWrite(copy.Path);   // the DELETE's pages go about 500 ms after it
        AssertNothingLocked(other, copy.Path);
    }

    // A ROLLBACK of a CREATE TABLE keeps MSysObjects' row count one higher and MSysACEs' two, and writes neither: each
    // goes with the session's next write of its page. ACE 16 (measured, the file calls traced, this table and these
    // statements, S made and given a row in an earlier session): the ROLLBACK writes page 1 and its slot and leaves both
    // counts as they were; an INSERT INTO S then writes MSysObjects' definition page with its count one higher, in its
    // batch, and the close MSysACEs' with its count two higher; an UPDATE in place writes neither and the close both;
    // after two such rollbacks a third CREATE TABLE's COMMIT writes them three and six higher. The slot moves by one at
    // the first ROLLBACK and not at a second, by two at the INSERT and at the UPDATE — the look at the maps, then the
    // batch — by one at each later BEGIN TRANSACTION, which looks, and by one at the COMMIT.
    [Theory]
    [InlineData("INSERT INTO S VALUES (201, 1)", 1, 0, 2)]
    [InlineData("UPDATE S SET V = 2 WHERE Id = 1", 0, 0, 2)]
    [InlineData("COMMIT", 3, 6, 3)]
    public void A_ROLLBACK_of_a_CREATE_TABLE_leaves_the_counts_it_keeps_to_the_next_write_of_each_catalog_definition_page(
        string next, int objectsAfter, int acesAfter, int slots)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase earlier = JetDatabase.Open(copy.Path, JetOpenMode.Default))
        {
            var setup = new QueryEngine(earlier);
            setup.ExecuteNonQuery("CREATE TABLE S (Id LONG CONSTRAINT pkS PRIMARY KEY, V LONG)");
            setup.ExecuteNonQuery("INSERT INTO S VALUES (1, 1)");
        }

        JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        int objects = CatalogDefinition(database, "MSysObjects"), aces = CatalogDefinition(database, "MSysACEs");
        int user = database.Channel.UserNumber!.Value, pageSize = PageSize(copy.Path), rowCount = database.Channel.Format.TdefRowCountOffset;
        (int Objects, int Aces) Rows()
        {
            byte[] file = FileBytes(copy.Path);
            return (BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(objects * pageSize + rowCount)),
                BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(aces * pageSize + rowCount)));
        }
        (int Objects, int Aces) before = Rows();
        int slot = Slot(copy.Path, user);

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery("CREATE TABLE ZZ (Id LONG CONSTRAINT pkZZ PRIMARY KEY, V LONG)");
        engine.ExecuteNonQuery("ROLLBACK");
        Assert.Equal(before, Rows());
        Assert.Equal(slot + 1, Slot(copy.Path, user));

        if (next == "COMMIT")
        {
            engine.ExecuteNonQuery("BEGIN TRANSACTION");
            engine.ExecuteNonQuery("CREATE TABLE Z2 (Id LONG CONSTRAINT pkZ2 PRIMARY KEY, V LONG)");
            Assert.Equal(slot + 2, Slot(copy.Path, user));
            engine.ExecuteNonQuery("ROLLBACK");
            Assert.Equal(before, Rows());
            Assert.Equal(slot + 2, Slot(copy.Path, user));
            engine.ExecuteNonQuery("BEGIN TRANSACTION");
            engine.ExecuteNonQuery("CREATE TABLE Z3 (Id LONG CONSTRAINT pkZ3 PRIMARY KEY, V LONG)");
            engine.ExecuteNonQuery("COMMIT");
        }
        else
        {
            Assert.Equal(1, engine.ExecuteNonQuery(next));
            TestDatabases.AwaitDeferredWrite(database);
        }
        Assert.Equal((before.Objects + objectsAfter, before.Aces + acesAfter), Rows());
        Assert.Equal(slot + 1 + slots, Slot(copy.Path, user));

        database.Dispose();
        int created = next == "COMMIT" ? 3 : 1;
        Assert.Equal((before.Objects + created, before.Aces + 2 * created), Rows());
        Assert.Equal(slot + 2 + slots, Slot(copy.Path, user));
    }

    // The counts a rollback keeps of MSysObjects and MSysACEs, step by step: each step with the row count of each
    // definition page and the user's commit slot after it, as the change from the session's start. ACE 16 (measured,
    // this table and these statements, 1.5 s after each, S made and given a row in an earlier session):
    // - a nested transaction's rollback of a CREATE TABLE writes nothing, and the outer COMMIT both counts;
    // - the outer ROLLBACK after it leaves them to the next write of each page, as a ROLLBACK of its own does;
    // - a rolled-back DROP TABLE keeps the counts one and two lower, a rolled-back CREATE VIEW one and two higher;
    // - MSysObjects' definition page held by another user at the close: its count is lost, MSysACEs' written;
    // - held at the INSERT that would write it and let go: the close writes it;
    // - MSysACEs' definition page held at the close: its count is lost, MSysObjects' written.
    [Theory]
    [InlineData("BEGIN TRANSACTION|0|0|0;BEGIN TRANSACTION|0|0|0;CREATE TABLE ZZ (Id LONG CONSTRAINT pkZZ PRIMARY KEY, V LONG)|0|0|1;"
        + "ROLLBACK|0|0|1;COMMIT|1|2|2;INSERT INTO S VALUES (201, 1)|1|2|3;close|1|2|4")]
    [InlineData("BEGIN TRANSACTION|0|0|0;BEGIN TRANSACTION|0|0|0;CREATE TABLE ZZ (Id LONG CONSTRAINT pkZZ PRIMARY KEY, V LONG)|0|0|1;"
        + "ROLLBACK|0|0|1;ROLLBACK|0|0|1;INSERT INTO S VALUES (201, 1)|1|0|3;close|1|2|4")]
    [InlineData("BEGIN TRANSACTION|0|0|0;DROP TABLE S|0|0|0;ROLLBACK|0|0|0;INSERT INTO S VALUES (201, 1)|-1|0|1;close|-1|-2|2")]
    [InlineData("BEGIN TRANSACTION|0|0|0;CREATE VIEW VZ AS SELECT Id FROM S|0|0|0;ROLLBACK|0|0|0;INSERT INTO S VALUES (201, 1)|1|0|1;close|1|2|2")]
    [InlineData("BEGIN TRANSACTION|0|0|0;CREATE TABLE ZZ (Id LONG CONSTRAINT pkZZ PRIMARY KEY, V LONG)|0|0|1;ROLLBACK|0|0|1;hold;close|0|2|2")]
    [InlineData("BEGIN TRANSACTION|0|0|0;CREATE TABLE ZZ (Id LONG CONSTRAINT pkZZ PRIMARY KEY, V LONG)|0|0|1;ROLLBACK|0|0|1;hold;"
        + "INSERT INTO S VALUES (201, 1)|0|0|3;release|0|0|3;close|1|2|4")]
    [InlineData("BEGIN TRANSACTION|0|0|0;CREATE TABLE ZZ (Id LONG CONSTRAINT pkZZ PRIMARY KEY, V LONG)|0|0|1;ROLLBACK|0|0|1;holdAces;close|1|0|2")]
    public void The_catalog_counts_a_rollback_keeps_go_with_each_definition_pages_next_write_step_by_step(string script)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase earlier = JetDatabase.Open(copy.Path, JetOpenMode.Default))
        {
            var setup = new QueryEngine(earlier);
            setup.ExecuteNonQuery("CREATE TABLE S (Id LONG CONSTRAINT pkS PRIMARY KEY, V LONG)");
            setup.ExecuteNonQuery("INSERT INTO S VALUES (1, 1)");
        }

        JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        int objects = CatalogDefinition(database, "MSysObjects"), aces = CatalogDefinition(database, "MSysACEs");
        int user = database.Channel.UserNumber!.Value, pageSize = PageSize(copy.Path), rowCount = database.Channel.Format.TdefRowCountOffset;
        (int Objects, int Aces, int Slot) Now()
        {
            byte[] file = FileBytes(copy.Path);
            return (BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(objects * pageSize + rowCount)),
                BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(aces * pageSize + rowCount)), Slot(copy.Path, user));
        }
        (int Objects, int Aces, int Slot) before = Now();
        JetLockFile? other = null;
        try
        {
            foreach (string[] step in script.Split(';').Select(s => s.Split('|')))
            {
                switch (step[0])
                {
                    case "hold" or "holdAces":
                        HoldExclusive(other = OtherUserOf(copy.Path), step[0] == "hold" ? objects : aces);
                        continue;
                    case "release":
                        ReleaseExclusive(other!, objects);
                        break;
                    case "close":
                        database.Dispose();
                        break;
                    default:
                        engine.ExecuteNonQuery(step[0]);
                        Thread.Sleep(1000);   // what waits about 500 ms after a statement is written, in a transaction too
                        break;
                }
                (int Objects, int Aces, int Slot) now = Now();
                Assert.Equal($"{step[0]}: {step[1]}, {step[2]}, {step[3]}",
                    $"{step[0]}: {now.Objects - before.Objects}, {now.Aces - before.Aces}, {now.Slot - before.Slot}");
            }
        }
        finally
        {
            other?.Dispose();
            database.Dispose();
        }
    }

    // An exclusive connection keeps the counts a rollback keeps the same way. ACE 16 (measured, the file calls traced,
    // Mode=Share Exclusive, this table and these statements, 1.5 s after each): the ROLLBACK of a CREATE TABLE writes
    // no count; an INSERT after it writes MSysObjects' definition page one higher in its batch, an UPDATE in place
    // neither; the close writes both pages, MSysObjects' one higher and MSysACEs' two. Slot 0 ends four higher either
    // way.
    [Theory]
    [InlineData("INSERT INTO S VALUES (201, 1)")]
    [InlineData("UPDATE S SET V = 2 WHERE Id = 1")]
    public void An_exclusive_connections_rollback_leaves_the_counts_it_keeps_to_the_next_write_too(string next)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        int objects, aces, rowCount, pageSize = PageSize(copy.Path);
        using (JetDatabase earlier = JetDatabase.Open(copy.Path, JetOpenMode.Default))
        {
            var setup = new QueryEngine(earlier);
            setup.ExecuteNonQuery("CREATE TABLE S (Id LONG CONSTRAINT pkS PRIMARY KEY, V LONG)");
            setup.ExecuteNonQuery("INSERT INTO S VALUES (1, 1)");
            (objects, aces) = (CatalogDefinition(earlier, "MSysObjects"), CatalogDefinition(earlier, "MSysACEs"));
            rowCount = earlier.Channel.Format.TdefRowCountOffset;
        }
        (int Objects, int Aces, int Slot) Now()
        {
            byte[] file = FileBytes(copy.Path);
            return (BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(objects * pageSize + rowCount)),
                BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(aces * pageSize + rowCount)), Slot(copy.Path, 0));
        }
        (int Objects, int Aces, int Slot) before = Now();

        using (JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.ShareExclusive))
        {
            var engine = new QueryEngine(database);
            foreach (string statement in (string[])
                ["BEGIN TRANSACTION", "CREATE TABLE ZZ (Id LONG CONSTRAINT pkZZ PRIMARY KEY, V LONG)", "ROLLBACK", next])
            {
                engine.ExecuteNonQuery(statement);
                Thread.Sleep(1000);
            }
        }
        Assert.Equal((before.Objects + 1, before.Aces + 2, before.Slot + 4), Now());
    }

    // Once switched on, an ADD COLUMN rewrites MSysObjects' definition page exactly when the table already has a Memo
    // column, whatever column it adds (measured, ACE 16: BIT, LONG and a second MEMO on a Memo table all did; BIT and LONG on
    // an OLE table and on a table with no long-value column did not, nor did adding the first MEMO, and the next ADD COLUMN
    // after it did).
    [Fact]
    public void Once_switched_on_an_ADD_COLUMN_rewrites_the_catalog_definition_page_only_to_a_table_with_a_Memo_column()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE S (Id LONG)");
        engine.ExecuteNonQuery("CREATE TABLE M (Id LONG, N MEMO)");
        engine.ExecuteNonQuery("CREATE TABLE O (Id LONG, B LONGBINARY)");
        engine.ExecuteNonQuery("CREATE TABLE P (Id LONG)");
        int objects = CatalogDefinition(database, "MSysObjects");

        byte marked = Writes(copy.Path, objects);
        foreach (string table in (string[])["O", "P"])
        {
            engine.ExecuteNonQuery($"ALTER TABLE {table} ADD COLUMN Flag BIT");
            engine.ExecuteNonQuery($"ALTER TABLE {table} ADD COLUMN Count LONG");
        }
        engine.ExecuteNonQuery("ALTER TABLE P ADD COLUMN Note MEMO");
        Assert.Equal(marked, Writes(copy.Path, objects));

        engine.ExecuteNonQuery("ALTER TABLE M ADD COLUMN Flag BIT");
        Assert.NotEqual(marked, Writes(copy.Path, objects));
        marked = Writes(copy.Path, objects);
        engine.ExecuteNonQuery("ALTER TABLE M ADD COLUMN Count LONG");
        Assert.NotEqual(marked, Writes(copy.Path, objects));

        // P gained its first Memo column above; from now on it is a Memo table.
        marked = Writes(copy.Path, objects);
        engine.ExecuteNonQuery("ALTER TABLE P ADD COLUMN Count2 LONG");
        Assert.NotEqual(marked, Writes(copy.Path, objects));
        using JetLockFile other = OtherUserOf(copy.Path);
        AssertNothingLocked(other, copy.Path);
    }

    // The format version decides it (measured, ACE 16): in a Jet 4 file (version byte 1) an ADD COLUMN rewrites the page for no
    // table, a Memo table's included; from version 3 (ACE 14) up it rewrites it for every table, a plain one and an OLE one too.
    // It is the version the file has once the statement has raised it: an ADD COLUMN … BIGINT of a plain table in an ACE 12
    // file raises the version byte to 5 and rewrites the page, last (measured: ALTER TABLE T12 ADD COLUMN B BIGINT).
    [Theory]
    [InlineData((byte)0x01, ".mdb", "LONG", false)]
    [InlineData((byte)0x02, ".accdb", "BIGINT", true)]
    [InlineData((byte)0x03, ".accdb", "LONG", true)]
    [InlineData((byte)0x05, ".accdb", "LONG", true)]
    [InlineData((byte)0x06, ".accdb", "LONG", true)]
    public void Once_switched_on_the_file_format_version_decides_whether_an_ADD_COLUMN_rewrites_the_catalog_definition_page(
        byte version, string extension, string type, bool rewrites)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        string path = TemporaryDatabase.CreatePath("libred-stmtlock-", extension);
        JetDatabase.Create(path, version);
        using JetDatabase database = OpenLogged(path);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE S (Id LONG)");
        engine.ExecuteNonQuery("CREATE TABLE M (Id LONG, N MEMO)");
        engine.ExecuteNonQuery("CREATE TABLE O (Id LONG, B LONGBINARY)");
        engine.ExecuteNonQuery("CREATE TABLE P (Id LONG)");
        int objects = CatalogDefinition(database, "MSysObjects");

        // The plain table first: in the raising case its ADD COLUMN is the one that raises the file.
        foreach (string table in (string[])["P", "O", "M"])
        {
            byte marked = Writes(path, objects);
            engine.ExecuteNonQuery($"ALTER TABLE {table} ADD COLUMN Count {type}");
            Assert.Equal(rewrites, marked != Writes(path, objects));
        }
        Assert.Equal(type == "BIGINT" ? (byte)0x05 : version, (byte)database.Format.Version);
    }

    // Once switched on, an UPDATE that only reads another table — in a subquery, or a foreign key's parent it checks — does
    // not rewrite MSysObjects' definition page; one through a join does, writing one of the tables or both (measured, ACE
    // 16: UPDATE … WHERE Id IN (SELECT Id FROM U15) and UPDATE C15 SET P = 2 left page 2 alone; UPDATE … INNER JOIN U15
    // … SET LockT.Txt locked and wrote it).
    [Fact]
    public void Once_switched_on_an_UPDATE_reading_another_table_leaves_the_catalog_definition_page_and_one_through_a_join_rewrites_it()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        CreateTwoRows(engine, database);
        engine.ExecuteNonQuery("CREATE TABLE U (Id INTEGER CONSTRAINT pkU PRIMARY KEY, V INTEGER)");
        engine.ExecuteNonQuery("INSERT INTO U (Id, V) VALUES (1, 0)");
        engine.ExecuteNonQuery("INSERT INTO U (Id, V) VALUES (2, 0)");
        engine.ExecuteNonQuery("CREATE TABLE C (Id INTEGER, P INTEGER, CONSTRAINT fkC FOREIGN KEY (P) REFERENCES U (Id))");
        engine.ExecuteNonQuery("INSERT INTO C (Id, P) VALUES (1, 1)");
        int objects = CatalogDefinition(database, "MSysObjects");

        byte marked = Writes(copy.Path, objects);
        Assert.Equal(2, engine.ExecuteNonQuery("UPDATE T SET A = 'sub' WHERE Id IN (SELECT Id FROM U)"));
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE C SET P = 2 WHERE Id = 1"));
        Assert.Equal(marked, Writes(copy.Path, objects));

        Assert.Equal(2, engine.ExecuteNonQuery("UPDATE T INNER JOIN U ON T.Id = U.Id SET T.A = 'join'"));
        Assert.NotEqual(marked, Writes(copy.Path, objects));
        marked = Writes(copy.Path, objects);
        Assert.Equal(2, engine.ExecuteNonQuery("UPDATE T INNER JOIN U ON T.Id = U.Id SET T.A = 'both', U.V = 1"));
        Assert.NotEqual(marked, Writes(copy.Path, objects));
        using JetLockFile other = OtherUserOf(copy.Path);
        AssertNothingLocked(other, copy.Path);
    }

    // A row-by-row DELETE of several rows locks MSysObjects' definition page, and then the table's definition page for its
    // counts, once, after every row's pages, as ACE's does (measured, ACE 16: DELETE FROM Bulk WHERE Id MOD 7 = 0 locked
    // page 2 and then the table's TDEF page after the last row's data and index pages): waiting on its second row (a
    // chained memo another user is reading) it holds neither. Its batch writes MSysObjects' definition page once the session
    // has created a table, and not before.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_row_by_row_DELETE_of_several_rows_locks_the_catalog_and_table_definition_pages_after_its_rows(bool created)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        int first;
        using (JetDatabase earlier = OpenLogged(copy.Path))
            (first, _, _) = CreateMemos(new QueryEngine(earlier), copy.Path);

        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        if (created) engine.ExecuteNonQuery("CREATE TABLE S (Id INTEGER)");
        int objects = CatalogDefinition(database, "MSysObjects");
        int definition = CatalogDefinition(database, "M");
        byte marked = Writes(copy.Path, objects);
        using JetLockFile other = OtherUserOf(copy.Path);
        long reading = JetLockLayout.SharedByte(JetLockRegion.WriteRead, first, OtherUser);
        Assert.True(other.TryLock(reading, 1));

        int affected = -1;
        Thread delete = OnOwnThread(() => affected = engine.ExecuteNonQuery("DELETE FROM M WHERE Id > 0"));
        Thread.Sleep(600);
        Assert.True(delete.IsAlive);
        Assert.True(ExclusiveIsFree(other, objects));
        Assert.True(ExclusiveIsFree(other, definition));
        other.Unlock(reading, 1);
        delete.Join();
        Assert.Equal(2, affected);
        Assert.Equal(created, marked != Writes(copy.Path, objects));
        Assert.Equal(0, database.ReadConsistent(() => database.OpenTable("M").RowCount));
        AssertNothingLocked(other, copy.Path);
    }

    // A cascading UPDATE and one through a join setting columns of both tables lock MSysObjects' definition page after both
    // tables' data and index pages, as ACE's do (measured): waiting on the second table's data page, the statement holds
    // no lock on it yet.
    [Theory]
    [InlineData("UPDATE CP SET Id = 9 WHERE Id = 1")]
    [InlineData("UPDATE CP INNER JOIN CC ON CP.Id = CC.P SET CP.V = 5, CC.W = 6")]
    public void A_statement_writing_two_tables_locks_the_catalog_definition_page_after_both_tables_rows(string update)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE CP (Id INTEGER CONSTRAINT pkCP PRIMARY KEY, V INTEGER)");
        engine.ExecuteNonQuery("CREATE TABLE CC (Id INTEGER, P INTEGER, W INTEGER, "
            + "CONSTRAINT fkCC FOREIGN KEY (P) REFERENCES CP (Id) ON UPDATE CASCADE)");
        engine.ExecuteNonQuery("INSERT INTO CP (Id, V) VALUES (1, 0)");
        engine.ExecuteNonQuery("INSERT INTO CC (Id, P, W) VALUES (1, 1, 0)");
        int objects = CatalogDefinition(database, "MSysObjects");
        int child = database.ReadConsistent(() =>
            database.OpenTable("CC").Rows().WithIds().Select(r => r.Id.Page).Distinct().Single());
        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, child);

        int affected = -1;
        Thread statement = OnOwnThread(() => affected = engine.ExecuteNonQuery(update));
        Thread.Sleep(600);
        Assert.True(statement.IsAlive);
        Assert.True(ExclusiveIsFree(other, objects));
        ReleaseExclusive(other, child);
        statement.Join();
        Assert.Equal(1, affected);
        TestDatabases.AwaitDeferredWrite(copy.Path);   // the statement's pages go about 500 ms after it
        AssertNothingLocked(other, copy.Path);
    }

    // A design change locks its table's catalog row's page before the table's definition page, as ACE's do (measured); an
    // ADD COLUMN or an ALTER COLUMN of a table with a Memo column in an ACE 12 file locks MSysObjects' definition page
    // between the two, one storing a property to a table with none, and an ALTER COLUMN of one, only as the statement ends
    // (measured, ACE 16: ALTER TABLE Audit ALTER COLUMN LoggedOn DOUBLE once Audit had a Memo, ALTER TABLE Audit ALTER
    // COLUMN Detail MEMO before): waiting on the definition page, the statement holds the catalog row's page, and
    // MSysObjects' definition page only in the first cases.
    [Theory]
    [InlineData("CREATE TABLE M (Id LONG, N MEMO)", "ALTER TABLE M ADD COLUMN Q LONG", true)]
    [InlineData("CREATE TABLE M (Id LONG, N MEMO)", "ALTER TABLE M ALTER COLUMN Id DOUBLE", true)]
    [InlineData("CREATE TABLE S (Id LONG)", "ALTER TABLE S ADD COLUMN N TEXT(5) NOT NULL", false)]
    [InlineData("CREATE TABLE S (Id LONG)", "ALTER TABLE S ALTER COLUMN Id DOUBLE", false)]
    public void A_column_change_locks_the_catalog_row_before_the_definition_page_and_the_catalog_definition_page_where_ACE_does(
        string create, string alter, bool beforeDefinition)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery(create);
        string name = create.Split(' ')[2];
        int objects = CatalogDefinition(database, "MSysObjects");
        int definition = CatalogDefinition(database, name);
        int row = database.ReadConsistent(() =>
        {
            var catalog = database.OpenTable("MSysObjects");
            int id = catalog.Definition.RequireColumn("Id").Index;
            return catalog.Rows().WithIds()
                .First(r => Convert.ToInt32(r.Values[id], System.Globalization.CultureInfo.InvariantCulture) == definition).Id.Page;
        });
        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, definition);

        Thread statement = OnOwnThread(() => engine.ExecuteNonQuery(alter));
        Thread.Sleep(600);
        Assert.True(statement.IsAlive);
        Assert.False(ExclusiveIsFree(other, row));
        Assert.Equal(beforeDefinition, !ExclusiveIsFree(other, objects));
        ReleaseExclusive(other, definition);
        statement.Join();
        Assert.NotNull(database.Catalog.FindTable(name)!.FindColumn(alter.Split(' ')[5]));
        AssertNothingLocked(other, copy.Path);
    }

    // An ADD COLUMN of a Memo or OLE column locks the table's usage-map page, where the column's two map records go, before
    // the catalog row's page and the table's definition page, as ACE's does (measured, ACE 16: the first Memo of a table,
    // its first OLE column, and a second Memo): waiting on the definition page, the statement holds the usage-map page.
    [Theory]
    [InlineData("CREATE TABLE P (Id LONG)", "ALTER TABLE P ADD COLUMN N MEMO")]
    [InlineData("CREATE TABLE P (Id LONG)", "ALTER TABLE P ADD COLUMN B LONGBINARY")]
    [InlineData("CREATE TABLE P (Id LONG, N MEMO)", "ALTER TABLE P ADD COLUMN N2 MEMO")]
    public void An_ADD_COLUMN_of_a_long_value_column_locks_the_usage_map_page_before_the_definition_page(string create, string alter)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery(create);
        int definition = CatalogDefinition(database, "P");
        int map = database.ReadConsistent(() => PageBuffer.ReadRecordPointer(
            database.Channel.ReadPage(definition).Span, database.Channel.Format.TdefOwnedPagesOffset).Page);
        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, definition);

        Thread statement = OnOwnThread(() => engine.ExecuteNonQuery(alter));
        Thread.Sleep(600);
        Assert.True(statement.IsAlive);
        Assert.False(ExclusiveIsFree(other, map));
        ReleaseExclusive(other, definition);
        statement.Join();
        Assert.NotNull(database.Catalog.FindTable("P")!.FindColumn(alter.Split(' ')[5]));
        AssertNothingLocked(other, copy.Path);
    }

    // Inside an explicit transaction the INSERT takes no lock on MSysObjects' definition page and writes nothing; its
    // COMMIT locks it and writes it with the transaction's other pages, as ACE's does (measured).
    [Fact]
    public void Inside_a_transaction_the_catalog_definition_page_is_locked_and_written_at_COMMIT()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        CreateTwoRows(engine, database);
        int objects = CatalogDefinition(database, "MSysObjects");
        using JetLockFile other = OtherUserOf(copy.Path);

        byte marked = Writes(copy.Path, objects);
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO T (Id, A) VALUES (3, 'three')"));
        Assert.True(ExclusiveIsFree(other, objects));
        Assert.Equal(marked, Writes(copy.Path, objects));
        engine.ExecuteNonQuery("COMMIT");
        Assert.NotEqual(marked, Writes(copy.Path, objects));
        AssertNothingLocked(other, copy.Path);

        // A transaction rolled back writes it not at all.
        marked = Writes(copy.Path, objects);
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO T (Id, A) VALUES (4, 'four')"));
        engine.ExecuteNonQuery("ROLLBACK");
        Assert.Equal(marked, Writes(copy.Path, objects));
    }

    // Held by another user, the page is left out and the statement goes on at once, with no error — ACE's INSERT, COMMIT
    // and close do the same beside another user's byte on it (measured: none waited, none failed).
    [Fact]
    public void The_catalog_definition_page_another_user_holds_is_left_out_without_a_wait()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        CreateTwoRows(engine, database);
        int objects = CatalogDefinition(database, "MSysObjects");
        using JetLockFile other = OtherUserOf(copy.Path);

        byte marked = Writes(copy.Path, objects);
        HoldExclusive(other, objects);
        var wait = Stopwatch.StartNew();
        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO T (Id, A) VALUES (3, 'three')"));
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO T (Id, A) VALUES (4, 'four')"));
        engine.ExecuteNonQuery("COMMIT");
        wait.Stop();
        Assert.InRange(wait.ElapsedMilliseconds, 0, 1000);
        Assert.Equal(marked, Writes(copy.Path, objects, heldByTheTest: true));
        ReleaseExclusive(other, objects);
        Assert.Equal(4, Convert.ToInt32(engine.ExecuteQuery("SELECT COUNT(*) FROM T").Rows.Single()[0], System.Globalization.CultureInfo.InvariantCulture));
    }

    // At close the session locks MSysACEs' and then MSysObjects' definition pages and writes them, its slot moved, as
    // ACE's close of such a session does (measured: pages 3, 2 and 1 locked in that order, the slot moved with nothing
    // else to write).
    [Fact]
    public void A_switched_on_sessions_close_rewrites_the_catalog_definition_pages()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE S (Id INTEGER)");
        int objects = CatalogDefinition(database, "MSysObjects"), aces = CatalogDefinition(database, "MSysACEs");
        int user = database.Channel.UserNumber!.Value;
        int slot = Slot(copy.Path, user);
        byte objectsMarked = Writes(copy.Path, objects), acesMarked = Writes(copy.Path, aces);

        database.Dispose();
        Assert.NotEqual(objectsMarked, Writes(copy.Path, objects));
        Assert.NotEqual(acesMarked, Writes(copy.Path, aces));
        Assert.Equal(slot + 1, Slot(copy.Path, user));
    }

    // That close with MSysObjects' definition page held by another user (ACE 16, measured, the file calls traced, after
    // CREATE TABLE in the session): the page is tried once and, refused, left out — the close goes on at once and
    // writes MSysACEs' definition page without it, its slot moved.
    [Fact]
    public void A_switched_on_sessions_close_refused_the_catalog_definition_page_writes_the_other()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE S (Id INTEGER)");
        int objects = CatalogDefinition(database, "MSysObjects"), aces = CatalogDefinition(database, "MSysACEs");
        int user = database.Channel.UserNumber!.Value;
        int slot = Slot(copy.Path, user);
        using JetLockFile other = OtherUserOf(copy.Path);
        byte objectsMarked = Writes(copy.Path, objects), acesMarked = Writes(copy.Path, aces);

        HoldExclusive(other, objects);
        var wait = Stopwatch.StartNew();
        database.Dispose();
        wait.Stop();

        Assert.InRange(wait.ElapsedMilliseconds, 0, 1000);
        Assert.Equal(objectsMarked, Writes(copy.Path, objects, heldByTheTest: true));
        Assert.NotEqual(acesMarked, Writes(copy.Path, aces));
        Assert.Equal(slot + 1, Slot(copy.Path, user));
    }

    // That close with a run of pages to give back and page 1 held by another user (ACE 16, measured, the file calls
    // traced: a CREATE TABLE that reserved a run, then the close): pages 3 and 2 locked, page 1 tried 21 times — one
    // round, with no probe — and the close then writes the two definition pages without it, its slot moved. A session
    // with no run left does not lock page 1 at close (measured: CREATE TABLE onto pages free inside the file).
    [Fact]
    public void A_switched_on_sessions_close_refused_page_1_after_one_round_writes_the_catalog_definition_pages()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE S (Id INTEGER, A MEMO)");
        // A long value of more pages than the file has free inside it: the INSERT reserves a run past its end.
        engine.ExecuteNonQuery("INSERT INTO S (Id, A) VALUES (1, @a)", new Dictionary<string, object?> { ["@a"] = new string('m', 160_000) });
        TestDatabases.AwaitDeferredWrite(database);
        int objects = CatalogDefinition(database, "MSysObjects"), aces = CatalogDefinition(database, "MSysACEs");
        int user = database.Channel.UserNumber!.Value;
        int slot = Slot(copy.Path, user);
        using JetLockFile other = OtherUserOf(copy.Path);
        byte objectsMarked = Writes(copy.Path, objects), acesMarked = Writes(copy.Path, aces);

        HoldExclusive(other, 1);
        var wait = Stopwatch.StartNew();
        database.Dispose();
        wait.Stop();

        Assert.InRange(wait.ElapsedMilliseconds, 1900, 4000);
        Assert.NotEqual(objectsMarked, Writes(copy.Path, objects));
        Assert.NotEqual(acesMarked, Writes(copy.Path, aces));
        Assert.Equal(slot + 1, Slot(copy.Path, user));
    }

    // A rename writes the table's definition page though no byte of it changes (ACE 16, measured, the file calls traced:
    // DAO's TableDef.Name locks the table's region-4 window, the catalog row's page, MSysObjects' index page and then the
    // table's definition page, and writes the three pages — the definition page byte for byte as it was; inside a
    // workspace transaction the definition page is locked and written at CommitTrans).
    [Fact]
    public void A_rename_writes_the_tables_definition_page_as_it_is_and_in_a_transaction_at_COMMIT()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        CreateTwoRows(engine, database);
        int tdef = CatalogDefinition(database, "T");
        using JetLockFile other = OtherUserOf(copy.Path);

        byte marked = Writes(copy.Path, tdef);
        engine.ExecuteNonQuery("ALTER TABLE T RENAME TO U");
        Assert.NotEqual(marked, Writes(copy.Path, tdef));

        marked = Writes(copy.Path, tdef);
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery("ALTER TABLE U RENAME TO V");
        Assert.True(ExclusiveIsFree(other, tdef), "The definition page is locked before COMMIT.");
        engine.ExecuteNonQuery("COMMIT");
        Assert.NotEqual(marked, Writes(copy.Path, tdef));
        Assert.Equal(2, Convert.ToInt32(engine.ExecuteQuery("SELECT COUNT(*) FROM V").Rows.Single()[0], System.Globalization.CultureInfo.InvariantCulture));
        AssertNothingLocked(other, copy.Path);
    }

    // The COMMIT of a design change beside another user's hold of a definition page (ACE 16, measured, the file calls
    // traced). The table's own — BEGIN, CREATE INDEX ixV3 ON D (V), the page held, COMMIT: tried 21 times, and the
    // COMMIT fails with 3218, the transaction left open; let go, a second COMMIT goes through. A catalog table's —
    // BEGIN, CREATE TABLE D2 (Id LONG), MSysACEs' definition page held, COMMIT: tried once, and the COMMIT goes on at
    // once.
    [Fact]
    public void A_COMMIT_of_a_design_change_waits_for_the_tables_definition_page_and_not_for_a_catalog_tables()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE D (Id LONG PRIMARY KEY, V LONG, W LONG)");
        engine.ExecuteNonQuery("INSERT INTO D (Id, V, W) VALUES (1, 1, 1)");
        TestDatabases.AwaitDeferredWrite(database);
        int tdef = database.Catalog.FindTable("D")!.DefinitionPage, aces = CatalogDefinition(database, "MSysACEs");
        using JetLockFile other = OtherUserOf(copy.Path);

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery("CREATE INDEX ixV3 ON D (V)");
        HoldExclusive(other, tdef);
        var wait = Stopwatch.StartNew();
        Assert.Equal(CurrentlyLocked, Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery("COMMIT")).Message);
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 4000);
        ReleaseExclusive(other, tdef);
        engine.ExecuteNonQuery("COMMIT");
        Assert.Contains(database.Catalog.FindTable("D")!.Indexes, i => i.Name == "ixV3");

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery("CREATE TABLE D2 (Id LONG)");
        HoldExclusive(other, aces);
        wait.Restart();
        engine.ExecuteNonQuery("COMMIT");
        Assert.InRange(wait.ElapsedMilliseconds, 0, 1000);
        ReleaseExclusive(other, aces);
        Assert.Empty(engine.ExecuteQuery("SELECT Id FROM D2").Rows.ToList());
        AssertNothingLocked(other, copy.Path);
    }

    // In a session that has written a system table, the COMMIT of a transaction rewrites MSysObjects' definition page
    // once any statement in it opened a table — one that changed a row in place, read only, touched no row or was
    // refused — and not when none ran. ACE 16 (measured, the file calls traced, after CREATE TABLE in the session):
    // BEGIN, then each of UPDATE … SET N = 'x' WHERE Id = 1, an INSERT refused at the primary key, DELETE … WHERE Id =
    // 999, a SELECT alone, then COMMIT: page 2 locked, read and written at the COMMIT, a batch of its own when nothing
    // else is written; BEGIN, COMMIT: nothing; the same UPDATE on its own: its data page and no page 2; a ROLLBACK: nothing.
    [Theory]
    [InlineData("UPDATE T SET A = 'x' WHERE Id = 1", true)]
    [InlineData("INSERT INTO T (Id, A) VALUES (1, 'dup')", true)]
    [InlineData("DELETE FROM T WHERE Id = 999", true)]
    [InlineData("SELECT A FROM T", true)]
    [InlineData(null, false)]
    public void A_transactions_COMMIT_rewrites_the_catalog_definition_page_once_a_statement_in_it_opened_a_table(string? statement, bool rewritten)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        CreateTwoRows(engine, database);
        int objects = CatalogDefinition(database, "MSysObjects");
        using JetLockFile other = OtherUserOf(copy.Path);
        void Run(string sql)
        {
            if (sql.StartsWith("SELECT", StringComparison.Ordinal)) _ = engine.ExecuteQuery(sql).Rows.ToList();
            else if (sql.Contains("'dup'", StringComparison.Ordinal)) Assert.ThrowsAny<Exception>(() => engine.ExecuteNonQuery(sql));
            else engine.ExecuteNonQuery(sql);
        }

        // On its own, a statement that adds or removes no row rewrites nothing of it.
        byte marked = Writes(copy.Path, objects);
        if (statement is not null) Run(statement);
        Assert.Equal(marked, Writes(copy.Path, objects));

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        if (statement is not null) Run(statement);
        Assert.True(ExclusiveIsFree(other, objects));
        Assert.Equal(marked, Writes(copy.Path, objects));
        engine.ExecuteNonQuery("COMMIT");
        Assert.Equal(rewritten, marked != Writes(copy.Path, objects));
        AssertNothingLocked(other, copy.Path);

        marked = Writes(copy.Path, objects);
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        if (statement is not null) Run(statement);
        engine.ExecuteNonQuery("ROLLBACK");
        Assert.Equal(marked, Writes(copy.Path, objects));
    }

    // On its own, a statement rewrites MSysObjects' definition page by what it writes: an UPDATE through a join that
    // writes a row does, and one matching no row does not. ACE 16 (measured, the file calls traced, after CREATE TABLE in
    // the session): UPDATE T INNER JOIN H ON T.Id = H.Id SET T.N = 'j' locks the data page and page 2, and writes both;
    // the same with WHERE T.Id = 99 locks and writes nothing.
    [Fact]
    public void An_UPDATE_through_a_join_rewrites_the_catalog_definition_page_only_when_it_writes_a_row()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        CreateTwoRows(engine, database);
        engine.ExecuteNonQuery("CREATE TABLE H (Id INTEGER PRIMARY KEY, X INTEGER)");
        engine.ExecuteNonQuery("INSERT INTO H (Id, X) VALUES (1, 7)");
        int objects = CatalogDefinition(database, "MSysObjects");

        byte marked = Writes(copy.Path, objects);
        Assert.Equal(0, engine.ExecuteNonQuery("UPDATE T INNER JOIN H ON T.Id = H.Id SET T.A = 'j' WHERE T.Id = 99"));
        Assert.Equal(marked, Writes(copy.Path, objects));
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE T INNER JOIN H ON T.Id = H.Id SET T.A = 'j'"));
        Assert.NotEqual(marked, Writes(copy.Path, objects));
    }

    // Inside a transaction a statement's rows are counted at COMMIT: the statement locks no definition page for its
    // counts, and the COMMIT locks each, tried once. ACE 16 (measured, the file calls traced): BEGIN, DELETE FROM T WHERE
    // Id = 7 locks the data and index pages; COMMIT locks T's definition page and writes it — an INSERT into a table
    // with no AutoNumber, a DELETE with no WHERE and an UPDATE moving a key of a counting index the same. So a
    // definition page another user holds while the statement runs and has let go by the COMMIT is counted on, and one
    // held at the COMMIT is left as the file has it.
    [Theory]
    [InlineData("DELETE FROM N WHERE Id = 2", -1)]
    [InlineData("INSERT INTO N (Id, G) VALUES (9, 9)", 1)]
    public void Inside_a_transaction_a_statements_rows_are_counted_at_COMMIT(string statement, int rows)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase setup = OpenLogged(copy.Path))
        {
            var create = new QueryEngine(setup);
            create.ExecuteNonQuery("CREATE TABLE N (Id LONG CONSTRAINT pkN PRIMARY KEY, G LONG)");
            for (int i = 1; i <= 3; i++) create.ExecuteNonQuery($"INSERT INTO N (Id, G) VALUES ({i}, {i})");
        }
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        int definition = CatalogDefinition(database, "N");
        using JetLockFile other = OtherUserOf(copy.Path);
        int RowCount() => Catalog.TableDefinition.ReadRowCount(
            TestDatabases.ReadPage(copy.Path, definition), TestDatabases.FormatOf(copy.Path));
        Assert.Equal(3, RowCount());

        // Held through the statement, free at the COMMIT: counted.
        HoldExclusive(other, definition);
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Equal(1, engine.ExecuteNonQuery(statement));
        ReleaseExclusive(other, definition);
        Assert.True(ExclusiveIsFree(other, definition));
        engine.ExecuteNonQuery("COMMIT");
        Assert.Equal(3 + rows, RowCount());
        AssertNothingLocked(other, copy.Path);

        // Free through the statement, held at the COMMIT: left as the file has it, and the COMMIT does not wait.
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Equal(1, engine.ExecuteNonQuery(rows < 0 ? "DELETE FROM N WHERE Id = 3" : "INSERT INTO N (Id, G) VALUES (10, 10)"));
        HoldExclusive(other, definition);
        var wait = Stopwatch.StartNew();
        engine.ExecuteNonQuery("COMMIT");
        wait.Stop();
        Assert.InRange(wait.ElapsedMilliseconds, 0, 1000);
        ReleaseExclusive(other, definition);
        Assert.Equal(3 + rows, RowCount());
        Assert.Equal(3 + 2 * rows, Convert.ToInt32(engine.ExecuteQuery("SELECT COUNT(*) FROM N").Rows.Single()[0], System.Globalization.CultureInfo.InvariantCulture));
    }

    // A DELETE locks a row's data page before the pages of its indexes, and a cascade the parent row's pages before a
    // child's. ACE 16 (measured, the file calls traced): DELETE FROM PW WHERE Id IN (1, 20), each parent with two
    // children on other pages — the parent row's data page, its table's usage-map page and its primary key, then each
    // child's data page and indexes, then the next parent row and its children; the child's definition page,
    // MSysObjects' and the parent's last. Waiting on a page held by another user, the statement holds what comes before.
    [Fact]
    public void A_DELETE_locks_the_rows_page_before_its_index_pages_and_a_parents_pages_before_its_childrens()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase setup = OpenLogged(copy.Path))
        {
            var create = new QueryEngine(setup);
            create.ExecuteNonQuery("CREATE TABLE P (Id LONG CONSTRAINT pkP PRIMARY KEY, N LONG)");
            create.ExecuteNonQuery("CREATE TABLE C (Id LONG CONSTRAINT pkC PRIMARY KEY, Pid LONG, "
                + "CONSTRAINT fkC FOREIGN KEY (Pid) REFERENCES P (Id) ON DELETE CASCADE)");
            for (int i = 1; i <= 3; i++) create.ExecuteNonQuery($"INSERT INTO P (Id, N) VALUES ({i}, {i})");
            for (int i = 1; i <= 3; i++) create.ExecuteNonQuery($"INSERT INTO C (Id, Pid) VALUES ({10 + i}, {i})");
        }
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        Catalog.TableDefinition parent = database.Catalog.FindTable("P")!, child = database.Catalog.FindTable("C")!;
        int parentData = PageOfRow(database, "P", 1), childData = PageOfRow(database, "C", 11);
        int parentKey = parent.Indexes.Single(i => i.IsPrimaryKey).RootPage;
        int childKey = child.Indexes.Single(i => i.IsPrimaryKey).RootPage;
        using JetLockFile other = OtherUserOf(copy.Path);

        // Refused the parent's index page, it holds the parent row's data page and nothing of the child.
        HoldExclusive(other, parentKey);
        Thread statement = OnOwnThread(() => Assert.ThrowsAny<Exception>(() => engine.ExecuteNonQuery("DELETE FROM P WHERE Id = 1")));
        Thread.Sleep(600);
        Assert.True(statement.IsAlive);
        Assert.False(ExclusiveIsFree(other, parentData));
        Assert.True(ExclusiveIsFree(other, childData));
        Assert.True(ExclusiveIsFree(other, childKey));
        statement.Join();
        ReleaseExclusive(other, parentKey);

        // Refused the child row's data page, it holds the parent row's data page and index page, and not the child's index.
        HoldExclusive(other, childData);
        statement = OnOwnThread(() => Assert.ThrowsAny<Exception>(() => engine.ExecuteNonQuery("DELETE FROM P WHERE Id = 1")));
        Thread.Sleep(600);
        Assert.True(statement.IsAlive);
        Assert.False(ExclusiveIsFree(other, parentData));
        Assert.False(ExclusiveIsFree(other, parentKey));
        Assert.True(ExclusiveIsFree(other, childKey));
        statement.Join();
        ReleaseExclusive(other, childData);

        Assert.Equal(1, engine.ExecuteNonQuery("DELETE FROM P WHERE Id = 1"));
        Assert.Equal(2, Convert.ToInt32(engine.ExecuteQuery("SELECT COUNT(*) FROM C").Rows.Single()[0], System.Globalization.CultureInfo.InvariantCulture));
        AssertNothingLocked(other, copy.Path);
    }

    // A statement that fails keeps the counting of the rows it had finished with, and of a row it was deleting when a
    // relationship refused it the index entries it had removed. ACE 16 (measured, this schema and these statements):
    // FP's five rows all there after DELETE FROM FP is refused (3200) at its fourth row, its row count 5 -> 2, the index
    // made over the rows (5, 5) -> (1, 1), the primary key's (0, 5) left; a second refused DELETE takes the row count
    // to 0, not below, and the index to (0, 0). T(103 there): INSERT … SELECT refused at its third row leaves the row
    // count two higher and each index's unique count higher by the new keys of the two rows before it.
    [Fact]
    public void A_failed_statement_keeps_the_counts_of_the_rows_before_the_one_it_was_refused_at()
    {
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE S (Id LONG CONSTRAINT pkS PRIMARY KEY, V LONG)");
        for (int i = 1; i <= 5; i++) engine.ExecuteNonQuery($"INSERT INTO S VALUES ({100 + i}, {i})");
        engine.ExecuteNonQuery("CREATE TABLE FP (Id LONG CONSTRAINT pkFP PRIMARY KEY, N LONG)");
        engine.ExecuteNonQuery("CREATE TABLE FC (Id LONG CONSTRAINT pkFC PRIMARY KEY, Pid LONG, CONSTRAINT fkFC FOREIGN KEY (Pid) REFERENCES FP (Id))");
        engine.ExecuteNonQuery("INSERT INTO FP (Id, N) SELECT Id, Id FROM S");
        engine.ExecuteNonQuery("CREATE INDEX ixFPN ON FP (N)");
        engine.ExecuteNonQuery("INSERT INTO FC VALUES (1, 104)");
        engine.ExecuteNonQuery("CREATE TABLE T (Id LONG CONSTRAINT pkT PRIMARY KEY, A LONG, N TEXT(50))");
        engine.ExecuteNonQuery("CREATE INDEX ixA ON T (A)");
        engine.ExecuteNonQuery("INSERT INTO T VALUES (103, 1, 'pre')");

        // A table's row count, then each real index's total and unique counts, in index order.
        string Counts(string table) => database.ReadConsistent(() =>
        {
            Catalog.TableDefinition definition = database.Catalog.FindTable(table)!;
            byte[] page = database.Channel.ReadPage(definition.DefinitionPage).Span.ToArray();
            return Catalog.TableDefinition.ReadRowCount(page, database.Channel.Format) + ":" + string.Concat(
                definition.RealIndexes.Select(i => " " + Catalog.TableDefinition.ReadIndexCounts(page, database.Channel.Format, i.RealIndexOrdinal)));
        });
        Assert.Equal("5: (0, 5) (5, 5)", Counts("FP"));

        Assert.Contains("includes related records", Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery("DELETE FROM FP")).Message, StringComparison.Ordinal);
        Assert.Equal(5, engine.ExecuteQuery("SELECT Id FROM FP").Rows.Count());
        Assert.Equal("2: (0, 5) (1, 1)", Counts("FP"));

        // Inside a transaction too, at its COMMIT; and never below 0.
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery("DELETE FROM FP"));
        engine.ExecuteNonQuery("COMMIT");
        Assert.Equal(5, engine.ExecuteQuery("SELECT Id FROM FP").Rows.Count());
        Assert.Equal("0: (0, 5) (0, 0)", Counts("FP"));

        Assert.Equal("1: (0, 1) (0, 1)", Counts("T"));
        Assert.ThrowsAny<InvalidOperationException>(() => engine.ExecuteNonQuery("INSERT INTO T (Id, A, N) SELECT Id, V, 'x' FROM S"));
        Assert.Equal(1, engine.ExecuteQuery("SELECT Id FROM T").Rows.Count());
        // Rows 101 (A = 1, a key the index holds) and 102 (A = 2, a new one) stood; 103 was refused at the primary key.
        Assert.Equal("3: (0, 3) (0, 2)", Counts("T"));
    }

    private static int CatalogDefinition(JetDatabase database, string table) => database.Catalog.FindTable(table)!.DefinitionPage;

    // The pages the databases on one file write to it, in the order they write them, changed or not: noted as each page
    // write is made, by the in-process page lock manager they are opened with (PageChannel.Open's locks), which is
    // otherwise the one every file has. What the page then holds says nothing of it: a page is read from the file as
    // its lock is taken, as ACE reads it (locking.md §6.2), so one written as it is holds what the file held.
    private sealed class WriteLog : ILockManager
    {
        private readonly MonitorLockManager _pages = new();

        public System.Collections.Concurrent.ConcurrentQueue<int> Pages { get; } = [];

        public void EnterShared(int page) => _pages.EnterShared(page);
        public void ExitShared(int page) => _pages.ExitShared(page);
        public void EnterExclusive(int page)
        {
            _pages.EnterExclusive(page);
            Pages.Enqueue(page);
        }
        public void ExitExclusive(int page) => _pages.ExitExclusive(page);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, WriteLog> WriteLogs = new();

    // Opens the database at <path> for writing, its page writes noted (Writes): JetDatabase.Open, but on a channel
    // opened with the log, which only JetDatabase's own constructor takes.
    private static JetDatabase OpenLogged(string path)
    {
        PageChannel channel = PageChannel.Open(path, JetOpenMode.Default, locks: WriteLogs.GetOrAdd(Path.GetFullPath(path), _ => new WriteLog()));
        try
        {
            return (JetDatabase)Activator.CreateInstance(typeof(JetDatabase),
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, binder: null, [channel], culture: null)!;
        }
        catch
        {
            channel.Dispose();
            throw;
        }
    }

    // How many times the databases opened on <path> (OpenLogged) have written <page> to the file — once nobody holds
    // the page's lock: a statement on its own holds the pages it wrote until its deferred write has gone out, about
    // 500 ms after it (measured, locking.md §8.2) — the wait asserts that bound — and a page it holds no lock on is one
    // it does not write. A page the test itself holds as the other user is held by nobody else, and is counted as it is.
    private static byte Writes(string path, int page, bool heldByTheTest = false)
    {
        if (!heldByTheTest) TestDatabases.AwaitPageFree(path, page);
        return (byte)WriteLogs[Path.GetFullPath(path)].Pages.Count(written => written == page);
    }

    // A memo stored on a single page and one chained over three; text no compression shortens, so the chain's first page
    // is the one holding its first character.
    private static readonly string OnePage = new('丁', 500);
    private static readonly string Chained = new string('币', 1000) + new string('市', 4000);

    // CREATE TABLE M with the two memos as rows 1 and 2; returns the chain's first page, its other pages and the single page.
    private static (int First, int[] Others, int Single) CreateMemos(QueryEngine engine, string path)
    {
        engine.ExecuteNonQuery("CREATE TABLE M (Id INTEGER PRIMARY KEY, Tag INTEGER, Notes MEMO)");
        engine.ExecuteNonQuery("INSERT INTO M (Id, Notes) VALUES (1, @p)", new Dictionary<string, object?> { ["@p"] = OnePage });
        engine.ExecuteNonQuery("INSERT INTO M (Id, Notes) VALUES (2, @p)", new Dictionary<string, object?> { ["@p"] = Chained });
        TestDatabases.AwaitDeferredWrite(engine.Database);   // the file has the last INSERT about 500 ms after it

        int pageSize = PageSize(path);
        byte[] file;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            file = new byte[stream.Length];
            stream.ReadExactly(file);
        }
        int[] Holding(char c) => [.. Enumerable.Range(1, file.Length / pageSize - 1).Where(p =>
            file.AsSpan(p * pageSize, pageSize).IndexOf(Encoding.Unicode.GetBytes(new string(c, 2))) >= 0)];
        int first = Assert.Single(Holding('币'));
        int[] rest = [.. Holding('市').Where(p => p != first)];
        Assert.Equal(2, rest.Length);
        return (first, rest, Assert.Single(Holding('丁')));
    }

    // CREATE TABLE T and two rows, which share a data page; returns that page.
    private static int CreateTwoRows(QueryEngine engine, JetDatabase database)
    {
        engine.ExecuteNonQuery("CREATE TABLE T (Id INTEGER PRIMARY KEY, A TEXT(20))");
        engine.ExecuteNonQuery($"INSERT INTO T (Id, A) VALUES (1, '{RowOne}')");
        engine.ExecuteNonQuery($"INSERT INTO T (Id, A) VALUES (2, '{RowTwo}')");
        return database.ReadConsistent(() =>
            database.OpenTable("T").Rows().WithIds().Select(r => r.Id.Page).Distinct().Single());
    }

    // A design change locks its table's definition page after the catalog row's page and the row, index and map pages
    // it writes, and inside a transaction not at all: the COMMIT locks it. ACE 16 (measured, the file calls traced, each
    // of these statements): on its own the region-4 window, the catalog row's page, [the pages of the rows an ALTER
    // COLUMN lays again, the table's usage-map page], the definition page, MSysObjects' definition page; in a
    // transaction the statement stops before the definition page, and the COMMIT takes it and MSysObjects'.
    [Theory]
    [InlineData("CREATE INDEX ixN ON D (N)", false)]
    [InlineData("DROP INDEX ixA ON D", false)]
    [InlineData("ALTER TABLE D ADD COLUMN X LONG", false)]
    [InlineData("ALTER TABLE D ADD COLUMN X LONG DEFAULT 5", false)]
    [InlineData("ALTER TABLE D ALTER COLUMN N TEXT(80)", true)]
    [InlineData("ALTER TABLE D ALTER COLUMN A DOUBLE", true)]
    [InlineData("ALTER TABLE D DROP COLUMN B", false)]
    [InlineData("ALTER TABLE D ADD CONSTRAINT uqB UNIQUE (B)", false)]
    public void A_design_change_locks_the_definition_page_after_its_other_pages_and_in_a_transaction_at_COMMIT(string statement, bool laysRowsAgain)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE D (Id LONG CONSTRAINT pkD PRIMARY KEY, A LONG, B LONG, N TEXT(50))");
        engine.ExecuteNonQuery("CREATE INDEX ixA ON D (A)");
        for (int i = 1; i <= 3; i++) engine.ExecuteNonQuery($"INSERT INTO D VALUES ({i}, {i * 10}, {i * 100}, 'n{i}')");
        int definition = database.Catalog.FindTable("D")!.DefinitionPage;
        int catalogDefinition = database.Catalog.FindTable("MSysObjects")!.DefinitionPage;
        int data = PageOfRow(database, "D", 1);
        int catalogRow = database.ReadConsistent(() =>
        {
            Table objects = database.OpenTable("MSysObjects");
            int id = objects.Definition.Columns.First(c => c.Name == "Id").Index;
            return objects.Rows().WithIds().Single(r => Convert.ToInt32(r.Values[id], System.Globalization.CultureInfo.InvariantCulture) == definition).Id.Page;
        });
        using JetLockFile other = OtherUserOf(copy.Path);

        // On its own, refused the definition page: it holds the catalog row's page, and the rows' page when it lays
        // them again, by then.
        HoldExclusive(other, definition);
        Thread waiting = OnOwnThread(() => Assert.ThrowsAny<InvalidOperationException>(() => engine.ExecuteNonQuery(statement)));
        Thread.Sleep(600);
        Assert.True(waiting.IsAlive);
        Assert.False(ExclusiveIsFree(other, catalogRow));
        Assert.Equal(!laysRowsAgain, ExclusiveIsFree(other, data));
        waiting.Join();
        ReleaseExclusive(other, definition);
        TestDatabases.AwaitDeferredWrite(copy.Path);   // what the refused statement left waiting goes about 500 ms on
        AssertNothingLocked(other, copy.Path);

        // In a transaction the statement leaves the definition page, and MSysObjects', to the COMMIT.
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery(statement);
        Assert.False(ExclusiveIsFree(other, catalogRow));
        Assert.Equal(!laysRowsAgain, ExclusiveIsFree(other, data));
        Assert.True(ExclusiveIsFree(other, definition));
        Assert.True(ExclusiveIsFree(other, catalogDefinition));
        engine.ExecuteNonQuery("COMMIT");
        AssertNothingLocked(other, copy.Path);
        Assert.Equal(3, Convert.ToInt32(engine.ExecuteQuery("SELECT COUNT(*) FROM D").Rows.Single()[0], System.Globalization.CultureInfo.InvariantCulture));
    }

    // What a COMMIT writes after a statement that failed to drop what is not there. ACE 16 (measured, the file calls
    // traced, this table and these statements): ALTER TABLE D DROP CONSTRAINT nosuch takes the region-4 window, fails,
    // and its COMMIT lets the window go and writes nothing — in a session that has created a table too; DROP INDEX
    // nosuch ON D the same, but in a session that has created a table its COMMIT locks and writes MSysObjects'
    // definition page, the slot one higher.
    [Theory]
    [InlineData(false, 0, 0)]
    [InlineData(true, 0, 1)]
    public void A_failed_DROP_CONSTRAINTs_COMMIT_writes_nothing_and_a_failed_DROP_INDEXs_the_catalog_definition_page_once_switched_on(
        bool switchedOn, int afterConstraint, int afterIndex)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase earlier = JetDatabase.Open(copy.Path, JetOpenMode.Default))
            CreateD(new QueryEngine(earlier));

        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        int user = database.Channel.UserNumber!.Value;
        using JetLockFile other = OtherUserOf(copy.Path);
        if (switchedOn) engine.ExecuteNonQuery("CREATE TABLE Z1 (Id LONG)");
        int slot = Slot(copy.Path, user);

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.ThrowsAny<InvalidOperationException>(() => engine.ExecuteNonQuery("ALTER TABLE D DROP CONSTRAINT nosuch"));
        engine.ExecuteNonQuery("COMMIT");
        Assert.Equal(slot + afterConstraint, Slot(copy.Path, user));
        AssertNothingLocked(other, copy.Path);

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.ThrowsAny<InvalidOperationException>(() => engine.ExecuteNonQuery("DROP INDEX nosuch ON D"));
        engine.ExecuteNonQuery("COMMIT");
        Assert.Equal(slot + afterConstraint + afterIndex, Slot(copy.Path, user));
        AssertNothingLocked(other, copy.Path);
    }

    // A statement that raises the format version inside a transaction locks page 0, and page 0 is written alone about
    // 500 ms after it and let go, ahead of the COMMIT. ACE 16 (measured, the file calls traced, S (Id LONG PRIMARY KEY,
    // V LONG) with a row in an ACE 12 file, these statements): after ALTER TABLE S ADD COLUMN Big BIGINT page 0 is held
    // and nothing written; 1.5 s on the version byte reads 5, the slot is one higher and page 0 is free; the COMMIT
    // then moves the slot once more, and a ROLLBACK in its place writes nothing. A COMMIT or a ROLLBACK that comes at
    // once writes page 0 itself: the slot one higher in all, the version 5.
    [Theory]
    [InlineData(true, "COMMIT", 2)]
    [InlineData(true, "ROLLBACK", 1)]
    [InlineData(false, "COMMIT", 1)]
    [InlineData(false, "ROLLBACK", 1)]
    public void A_format_raise_in_a_transaction_writes_page_0_about_500_ms_after_its_statement(bool waits, string end, int slots)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase earlier = JetDatabase.Open(copy.Path, JetOpenMode.Default))
        {
            var setup = new QueryEngine(earlier);
            setup.ExecuteNonQuery("CREATE TABLE S (Id LONG CONSTRAINT pkS PRIMARY KEY, V LONG)");
            setup.ExecuteNonQuery("INSERT INTO S VALUES (1, 1)");
        }

        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        int user = database.Channel.UserNumber!.Value, slot = Slot(copy.Path, user);
        using JetLockFile other = OtherUserOf(copy.Path);
        byte Version() => Formats.JetFormatBase.ReadVersionByte(FileBytes(copy.Path));
        Assert.Equal(2, Version());

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery("ALTER TABLE S ADD COLUMN Big BIGINT");
        Assert.False(ExclusiveIsFree(other, 0));
        Assert.Equal((2, slot), (Version(), Slot(copy.Path, user)));
        if (waits)
        {
            Thread.Sleep(1000);
            Assert.Equal((5, slot + 1), (Version(), Slot(copy.Path, user)));
            Assert.True(ExclusiveIsFree(other, 0));
        }

        engine.ExecuteNonQuery(end);
        Assert.Equal((5, slot + slots), (Version(), Slot(copy.Path, user)));
        AssertNothingLocked(other, copy.Path);
        Assert.Equal(end == "COMMIT", database.Catalog.FindTable("S")!.FindColumn("Big") is not null);
    }

    // A transaction's UPDATE of a row on a page that a waiting batch is still to append locks that page, past the end
    // of the file. ACE 16 (measured, the file calls traced, M2 made in an earlier session, these statements, the
    // transaction begun through the API): the INSERT of the table's first row leaves its batch waiting, the new data
    // page in it; the UPDATE, at once, writes nothing and locks that page; about 500 ms after the INSERT the batch is
    // written, the file grown to the page and the slot one higher, the page still held; the COMMIT writes the page
    // again, the slot one higher, and lets it go.
    [Fact]
    public void An_UPDATE_in_a_transaction_locks_a_page_a_waiting_batch_is_still_to_append()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase earlier = JetDatabase.Open(copy.Path, JetOpenMode.Default))
            new QueryEngine(earlier).ExecuteNonQuery("CREATE TABLE M2 (Id LONG CONSTRAINT pkM2 PRIMARY KEY, A LONG, T TEXT(200))");

        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        int user = database.Channel.UserNumber!.Value, slot = Slot(copy.Path, user), pageSize = PageSize(copy.Path);
        using JetLockFile other = OtherUserOf(copy.Path);
        int PagesInFile() => FileBytes(copy.Path).Length / pageSize;
        int before = PagesInFile();

        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO M2 VALUES (1, 0, 'first')"));
        database.BeginTransaction();
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE M2 SET A = 1 WHERE Id = 1"));
        int data = PageOfRow(database, "M2", 1);
        Assert.Equal(before, data);
        Assert.Equal((before, slot), (PagesInFile(), Slot(copy.Path, user)));
        Assert.False(ExclusiveIsFree(other, data));

        Thread.Sleep(1000);
        Assert.Equal((before + 1, slot + 1), (PagesInFile(), Slot(copy.Path, user)));
        Assert.False(ExclusiveIsFree(other, data));

        database.Commit();
        Assert.Equal(slot + 2, Slot(copy.Path, user));
        AssertNothingLocked(other, copy.Path);
        Assert.Equal("1", string.Join(",", engine.ExecuteQuery("SELECT A FROM M2 WHERE Id = 1").Rows.Single()));
    }

    // An UPDATE that grows a row out of its page, in a session with no run of pages in hand, locks the global maps'
    // page after the row's page and the table's usage-map page. ACE 16 (measured, the file calls traced, G made and
    // given these fourteen rows in an earlier session, this statement): the row's data page, a second data page, the
    // usage-map page, then page 1; the batch then appends the page the row moves to and writes page 1, the map page
    // and the row's page.
    [Fact]
    public void An_UPDATE_moving_a_row_to_a_new_page_locks_page_1_after_the_rows_page_and_the_usage_map_page()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase earlier = JetDatabase.Open(copy.Path, JetOpenMode.Default))
        {
            var setup = new QueryEngine(earlier);
            setup.ExecuteNonQuery("CREATE TABLE G (Id LONG CONSTRAINT pkG PRIMARY KEY, T1 TEXT(255), T2 TEXT(255), T3 TEXT(255))");
            for (int i = 1; i <= 14; i++) setup.ExecuteNonQuery($"INSERT INTO G (Id, T1) VALUES ({i}, String(240, 'a'))");
        }

        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        int definition = CatalogDefinition(database, "G"), data = PageOfRow(database, "G", 3);
        int map = database.ReadConsistent(() => PageBuffer.ReadRecordPointer(
            database.Channel.ReadPage(definition).Span, database.Channel.Format.TdefOwnedPagesOffset).Page);
        using JetLockFile other = OtherUserOf(copy.Path);
        int pages = FileBytes(copy.Path).Length / PageSize(copy.Path);

        HoldExclusive(other, 1);
        int affected = 0;
        Thread statement = OnOwnThread(() => affected = engine.ExecuteNonQuery(
            "UPDATE G SET T2 = String(255, 'b'), T3 = String(255, 'c') WHERE Id = 3"));
        Thread.Sleep(600);
        Assert.True(statement.IsAlive);
        Assert.False(ExclusiveIsFree(other, data));
        Assert.False(ExclusiveIsFree(other, map));
        ReleaseExclusive(other, 1);
        statement.Join();

        Assert.Equal(1, affected);
        TestDatabases.AwaitDeferredWrite(database);
        AssertNothingLocked(other, copy.Path);
        // The row's pointer stays on its page, and the row is on the page appended for it: the first past the file's end.
        Assert.Equal((data, pages), TestDatabases.Relocation(database, "G", 3));
        Assert.Equal("255,255", string.Join(",", engine.ExecuteQuery("SELECT Len(T2), Len(T3) FROM G WHERE Id = 3").Rows.Single()));
    }

    // D with a primary key, two more indexes and three rows.
    private static void CreateD(QueryEngine engine)
    {
        engine.ExecuteNonQuery("CREATE TABLE D (Id LONG CONSTRAINT pkD PRIMARY KEY, A LONG, B LONG, N TEXT(50))");
        engine.ExecuteNonQuery("CREATE INDEX ixA ON D (A)");
        engine.ExecuteNonQuery("CREATE INDEX ixB ON D (B)");
        for (int i = 1; i <= 3; i++) engine.ExecuteNonQuery($"INSERT INTO D VALUES ({i}, {i * 10}, {i * 100}, 'n{i}')");
    }

    // The catalog's own definition pages too: a CREATE TABLE, a DROP TABLE and a relationship inside a transaction hold
    // the catalog rows' pages and none of MSysObjects', MSysACEs' and MSysRelationships' definition pages, which the
    // COMMIT locks. ACE 16 (measured, the file calls traced): CREATE TABLE in a transaction takes the new table's
    // region-4 window, MSysObjects' data and index pages, MSysComplexColumns' table locks and MSysACEs' data and index
    // pages, and its COMMIT pages 2 and 3; ADD CONSTRAINT … FOREIGN KEY the same and MSysRelationships' pages, its
    // COMMIT pages 3, 2, both tables' definition pages and 5; DROP TABLE its COMMIT pages 3 and 2.
    [Fact]
    public void Inside_a_transaction_the_catalog_definition_pages_are_locked_at_COMMIT()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE P (Id LONG CONSTRAINT pkP PRIMARY KEY, N LONG)");
        Catalog.TableDefinition objects = database.Catalog.FindTable("MSysObjects")!;
        int[] catalogDefinitions =
        [
            objects.DefinitionPage, database.Catalog.FindTable("MSysACEs")!.DefinitionPage,
            database.Catalog.FindTable("MSysRelationships")!.DefinitionPage,
        ];
        int parentDefinition = database.Catalog.FindTable("P")!.DefinitionPage;
        int objectsKey = objects.Indexes.Single(i => i.IsPrimaryKey).RootPage;
        using JetLockFile other = OtherUserOf(copy.Path);

        foreach (string statement in (string[])
            [
                "CREATE TABLE C (Id LONG CONSTRAINT pkC PRIMARY KEY, Pid LONG)",
                "ALTER TABLE C ADD CONSTRAINT fkC FOREIGN KEY (Pid) REFERENCES P (Id)",
                "ALTER TABLE C DROP CONSTRAINT fkC",
                "DROP TABLE C",
            ])
        {
            engine.ExecuteNonQuery("BEGIN TRANSACTION");
            engine.ExecuteNonQuery(statement);
            Assert.False(ExclusiveIsFree(other, objectsKey), statement);
            Assert.All(catalogDefinitions, page => Assert.True(ExclusiveIsFree(other, page), $"{statement}: page {page}"));
            Assert.True(ExclusiveIsFree(other, parentDefinition), statement);
            engine.ExecuteNonQuery("COMMIT");
            AssertNothingLocked(other, copy.Path);
        }
        Assert.Null(database.Catalog.FindTable("C"));
    }

    // A design change reads its table's first row once it has the design lock. ACE 16 (measured, the file calls
    // traced): right after the region-4 window, ALTER TABLE in every form, CREATE INDEX and DROP INDEX take the user's
    // shared byte on the first page of each chained long value of the table's first row — a table whose first row's
    // memo is short takes none, though a later row's is chained — and let it go with the statement's pages.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_design_change_holds_the_shared_byte_of_the_first_rows_chained_long_values(bool firstRowChained)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE M (Id LONG CONSTRAINT pkM PRIMARY KEY, A LONG, Notes MEMO)");
        engine.ExecuteNonQuery($"INSERT INTO M VALUES (1, 10, {(firstRowChained ? "String(10000, 'a')" : "'short'")})");
        engine.ExecuteNonQuery("INSERT INTO M VALUES (2, 20, String(10000, 'b'))");
        int definition = database.Catalog.FindTable("M")!.DefinitionPage;
        using JetLockFile other = OtherUserOf(copy.Path);
        int pages = (int)(new FileInfo(copy.Path).Length / PageSize(copy.Path));

        // Waiting for the definition page, its last lock, the statement holds what it took before it: the pages LibRed
        // holds its shared byte on are those another user can take its own byte on and not the whole window.
        TestDatabases.AwaitDeferredWrite(copy.Path);   // the last INSERT's pages go about 500 ms after it
        HoldExclusive(other, definition);
        Thread waiting = OnOwnThread(() => Assert.ThrowsAny<InvalidOperationException>(() => engine.ExecuteNonQuery("ALTER TABLE M ADD COLUMN X LONG")));
        Thread.Sleep(600);
        Assert.True(waiting.IsAlive);
        int[] shared = [.. Enumerable.Range(0, pages).Where(page => page != definition && SharedIsFree(other, page) && !ExclusiveIsFree(other, page))];
        waiting.Join();
        ReleaseExclusive(other, definition);

        Assert.Equal(firstRowChained ? 1 : 0, shared.Length);
        TestDatabases.AwaitDeferredWrite(copy.Path);   // the byte goes with what waits, about 500 ms after the statement
        AssertNothingLocked(other, copy.Path);
    }

    // A thread of its own rather than the pool's: a statement waiting for a lock blocks its thread, and under the
    // suite's parallel load a pool work item can wait longer than ACE's retries to be started.
    private static Thread OnOwnThread(Action work)
    {
        var thread = new Thread(() => work()) { IsBackground = true };
        thread.Start();
        return thread;
    }

    private static string? ValueOf(QueryEngine engine, int id) =>
        (string?)engine.ExecuteQuery($"SELECT A FROM T WHERE Id = {id}").Rows.Single()[0];

    private static JetLockFile OtherUserOf(string databasePath) =>
        JetLockFile.Open(JetLockFile.PathFor(databasePath)!, createIfMissing: false);

    // The other user's exclusive lock on a page nobody holds. The connection's last statement on its own holds the
    // pages it wrote until its deferred write has gone out, about 500 ms after it (measured, locking.md §8.2): a test
    // that takes one of them waits that out first, and says so (TestDatabases.AwaitDeferredWrite, AwaitPageFree).
    private static void HoldExclusive(JetLockFile other, int page)
    {
        (long offset, long length) = JetLockLayout.ExclusiveRange(JetLockRegion.WriteRead, page, OtherUser);
        Assert.True(other.TryLock(offset, length), $"Page {page} is locked.");
    }

    private static void ReleaseExclusive(JetLockFile other, int page)
    {
        (long offset, long length) = JetLockLayout.ExclusiveRange(JetLockRegion.WriteRead, page, OtherUser);
        other.Unlock(offset, length);
    }

    private static bool ExclusiveIsFree(JetLockFile other, int page)
    {
        (long offset, long length) = JetLockLayout.ExclusiveRange(JetLockRegion.WriteRead, page, OtherUser);
        if (!other.TryLock(offset, length)) return false;
        other.Unlock(offset, length);
        return true;
    }

    private static bool SharedIsFree(JetLockFile other, int page)
    {
        long shared = JetLockLayout.SharedByte(JetLockRegion.WriteRead, page, OtherUser);
        if (!other.TryLock(shared, 1)) return false;
        other.Unlock(shared, 1);
        return true;
    }

    // No page of the file is locked by LibRed, now: user 2 can take its exclusive lock on every one. After a statement
    // on its own that is so once its deferred write has gone out, about 500 ms after it (measured, locking.md §8.2): a
    // test waits that out first, and says so (TestDatabases.AwaitDeferredWrite).
    private static void AssertNothingLocked(JetLockFile other, string path)
    {
        int pageSize = PageSize(path);
        long pages = new FileInfo(path).Length / pageSize;
        for (int page = 0; page < pages; page++)
            Assert.True(ExclusiveIsFree(other, page), $"Page {page} is still locked.");
    }

    private static bool AllFree(JetLockFile other, string path)
    {
        long pages = new FileInfo(path).Length / PageSize(path);
        for (int page = 0; page < pages; page++)
            if (!ExclusiveIsFree(other, page)) return false;
        return true;
    }

    private static int PageSize(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Formats.JetFormatBase.Detect(stream).PageSize;
    }

    private static int SlotOffset(string path, int user)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Formats.JetFormatBase format = Formats.JetFormatBase.Detect(stream);
        return format.CommitByteTableOffset + user * format.CommitByteSlotSize;
    }

    private static int Slot(string path, int user)
    {
        byte[] slot = new byte[sizeof(ushort)];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        stream.Seek(SlotOffset(path, user), SeekOrigin.Begin);
        stream.ReadExactly(slot);
        return BinaryPrimitives.ReadUInt16LittleEndian(slot);
    }

    private static void WriteSlot(string path, int user, ushort value)
    {
        byte[] bytes = new byte[sizeof(ushort)];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, value);
        int offset = SlotOffset(path, user);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        stream.Seek(offset, SeekOrigin.Begin);
        stream.Write(bytes);
    }

    // Replaces the text where it is stored in the file, in whichever of its two encodings it was written — what
    // another user's write of that row in place leaves.
    private static void RewriteInFile(string path, string from, string to)
    {
        byte[] file;
        using (var read = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            file = new byte[read.Length];
            read.ReadExactly(file);
        }
        foreach (Encoding encoding in new Encoding[] { Encoding.Latin1, Encoding.Unicode })
        {
            int at = file.AsSpan().IndexOf(encoding.GetBytes(from));
            if (at < 0) continue;
            Assert.Equal(-1, file.AsSpan(at + 1).IndexOf(encoding.GetBytes(from)));
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            stream.Seek(at, SeekOrigin.Begin);
            stream.Write(encoding.GetBytes(to));
            return;
        }
        Assert.Fail($"'{from}' is not in the file.");
    }

    // A failed statement on its own writes what ACE's writes (measured, ACE 16, this schema and these statements, the
    // file calls traced; locking.md §8.5): an UPDATE refused at its first row nothing; an INSERT the table's definition
    // page, once with the AutoNumber it drew and, refused at a unique index, once more. (An UPDATE refused at a later
    // row is another matter: ACE keeps the rows before it, and LibRed takes the whole statement back.)
    [Theory]
    [InlineData("UPDATE F1 SET U = 2 WHERE Id = 1", 0, "")]
    [InlineData("INSERT INTO F1 (U) VALUES (3)", 2, "tdef")]
    [InlineData("INSERT INTO F1 (U) VALUES (5000)", 1, "tdef")]
    public void A_failed_statement_on_its_own_writes_the_batches_and_the_pages_ACE_writes(string statement, int batches, string written)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        CreateF1(copy.Path);
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        Dictionary<string, int> pages = PagesOfF1(database);
        int before = Slot(copy.Path, 1);

        string[] rewritten = Rewritten(database, pages,
            () => Assert.ThrowsAny<Exception>(() => engine.ExecuteNonQuery(statement)));

        Assert.Equal(before + batches, Slot(copy.Path, 1));
        Assert.Equal(written, string.Join(',', rewritten));
        Assert.Equal(5, Convert.ToInt32(engine.ExecuteQuery("SELECT COUNT(*) FROM F1 WHERE U = Id AND T = 't' & Id").Rows.Single()[0]));
    }

    // Inside a transaction the pages a statement changed are written by its COMMIT though a later statement put them
    // back as they were (measured, ACE 16, this schema: BEGIN, the two UPDATEs, COMMIT wrote the data page and the
    // slot; with ROLLBACK in place of COMMIT nothing at all).
    [Theory]
    [InlineData("UPDATE F1 SET T = 'zz' WHERE Id = 1|UPDATE F1 SET T = 't1' WHERE Id = 1", "COMMIT", 1, "data")]
    [InlineData("UPDATE F1 SET T = 'zz' WHERE Id = 1|UPDATE F1 SET T = 't1' WHERE Id = 1", "ROLLBACK", 0, "")]
    [InlineData("UPDATE F1 SET T = 'zz' WHERE Id = 1", "ROLLBACK", 0, "")]
    public void A_transactions_COMMIT_writes_the_pages_it_changed_though_they_are_as_they_were(
        string statements, string end, int batches, string written)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        CreateF1(copy.Path);
        using JetDatabase database = OpenLogged(copy.Path);
        var engine = new QueryEngine(database);
        Dictionary<string, int> pages = PagesOfF1(database);
        int before = Slot(copy.Path, 1);

        string[] rewritten = Rewritten(database, pages, () =>
        {
            engine.ExecuteNonQuery("BEGIN TRANSACTION");
            foreach (string statement in statements.Split('|')) engine.ExecuteNonQuery(statement);
            engine.ExecuteNonQuery(end);
        });

        Assert.Equal(before + batches, Slot(copy.Path, 1));
        Assert.Equal(written, string.Join(',', rewritten));
        Assert.Equal(5, Convert.ToInt32(engine.ExecuteQuery("SELECT COUNT(*) FROM F1 WHERE U = Id AND T = 't' & Id").Rows.Single()[0]));
    }

    // In a session of its own, closed: the statements under test then run in a session that has written no system table.
    private static void CreateF1(string path)
    {
        using JetDatabase database = OpenLogged(path);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE F1 (Id COUNTER PRIMARY KEY, U LONG CONSTRAINT ux UNIQUE, T TEXT(10), M MEMO)");
        engine.ExecuteNonQuery("ALTER TABLE F1 ADD CONSTRAINT ck CHECK (U < 1000)");
        for (int i = 1; i <= 5; i++) engine.ExecuteNonQuery($"INSERT INTO F1 (U, T) VALUES ({i}, 't{i}')");
        engine.ExecuteNonQuery("CREATE TABLE FC (Id COUNTER PRIMARY KEY, P LONG CONSTRAINT fk REFERENCES F1 (Id))");
        engine.ExecuteNonQuery("INSERT INTO FC (P) VALUES (2)");
    }

    private static Dictionary<string, int> PagesOfF1(JetDatabase database)
    {
        Catalog.TableDefinition table = database.Catalog.FindTable("F1")!;
        return new()
        {
            ["tdef"] = table.DefinitionPage,
            ["data"] = database.ReadConsistent(() => database.OpenTable("F1").Rows().WithIds().Select(r => r.Id.Page).Distinct().Single()),
            ["pk"] = table.Indexes.Single(i => i.IsPrimaryKey).RootPage,
            ["ux"] = table.Indexes.Single(i => i.Name == "ux").RootPage,
        };
    }

    // Which of <pages> LibRed wrote during <action>, changed or not (WriteLog).
    private static string[] Rewritten(JetDatabase database, Dictionary<string, int> pages, Action action)
    {
        WriteLog log = WriteLogs[Path.GetFullPath(database.Channel.Path)];
        int before = log.Pages.Count;
        action();
        // What a statement on its own wrote is in the file about 500 ms after it (locking.md §8.2).
        TestDatabases.AwaitDeferredWrite(database);
        int[] written = [.. log.Pages.Skip(before)];
        return [.. pages.Where(page => written.Contains(page.Value)).Select(page => page.Key)];
    }
}
