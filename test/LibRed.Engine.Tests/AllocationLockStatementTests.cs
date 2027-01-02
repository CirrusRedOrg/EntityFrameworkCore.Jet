using System.Buffers.Binary;
using System.Diagnostics;
using LibRed.Formats;
using LibRed.IO;
using Xunit;
using TestDatabases = LibRed.Core.Tests.TestDatabases;

namespace LibRed.Engine.Tests;

// An INSERT's counters and the global maps as ACE's locks keep them (docs/format/locking.md §6.2): the table's definition
// page is locked before anything else the INSERT touches and read under the lock, so two users never draw one
// AutoNumber; the global maps are changed only under page 1's lock, from an image read under it, so a page another user
// reserved is never handed out. "The other user" is a second JetLockFile handle as user 2, and its writes are made to
// the file directly, with its commit slot moved after them as ACE moves it.
public class AllocationLockStatementTests
{
    private const string WindowsOnly = "Lock-file locking is Windows-only for now.";
    private const string CurrentlyLocked = "Could not update; currently locked.";
    private const int OtherUser = 2;

    private static string Northwind => Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb");

    [Fact]
    public void An_INSERT_locks_the_tables_definition_page_before_any_other_page()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        (int tdef, int data) = CreateTwoRows(engine, database);

        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, tdef);
        int affected = -1;
        Thread insert = OnOwnThread(() => affected = engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('three')"));

        // While it waits for the definition page it holds no other page: not the data page the row goes on, nor any.
        Thread.Sleep(400);
        Assert.True(insert.IsAlive);
        for (int page = 0; page < PageCount(copy.Path); page++)
            if (page != tdef) Assert.True(ExclusiveIsFree(other, page), $"Page {page} is locked while the INSERT waits.");
        Assert.True(ExclusiveIsFree(other, data));

        ReleaseExclusive(other, tdef);
        insert.Join();
        Assert.Equal(1, affected);
        Assert.Equal([1, 2, 3], Ids(engine));
        AssertNothingLocked(other, copy.Path);
    }

    [Fact]
    public void An_INSERT_after_another_users_draws_the_next_AutoNumber_after_theirs()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        (int tdef, _) = CreateTwoRows(engine, database);

        // The other user's INSERTs: its definition page write (the counter at 0x14 now 7), then its slot.
        WriteLastAutoNumber(copy.Path, tdef, 7);
        WriteSlot(copy.Path, OtherUser, (ushort)(Slot(copy.Path, OtherUser) + 1));

        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('three')"));
        Assert.Equal([1, 2, 8], Ids(engine));
        Assert.Equal(8, LastAutoNumber(copy.Path, tdef));
    }

    [Fact]
    public void An_INSERT_waiting_for_the_definition_page_draws_after_the_insert_the_other_user_made_meanwhile()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        (int tdef, _) = CreateTwoRows(engine, database);

        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, tdef);
        int affected = -1;
        Thread insert = OnOwnThread(() => affected = engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('three')"));

        // LibRed waits for the page; the other user's INSERT lands — its counter, then its slot — and it lets go.
        Thread.Sleep(400);
        Assert.True(insert.IsAlive);
        WriteLastAutoNumber(copy.Path, tdef, 20);
        WriteSlot(copy.Path, OtherUser, (ushort)(Slot(copy.Path, OtherUser) + 1));
        ReleaseExclusive(other, tdef);

        insert.Join();
        Assert.Equal(1, affected);
        Assert.Equal([1, 2, 21], Ids(engine));
        Assert.Equal(21, LastAutoNumber(copy.Path, tdef));
        AssertNothingLocked(other, copy.Path);
    }

    // ACE 16 on this table (measured): with the primary key's index page held, the INSERT is refused 3218 after one round
    // (2.2 s), the counter written as 3 and the row count left at 2; once let go the next INSERT draws 4. With the data page
    // held instead it is not refused at all: the row goes on another page at once, as Id 3.
    [Fact]
    public void An_INSERT_refused_a_page_another_user_holds_keeps_the_AutoNumber_it_drew()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        (int tdef, _) = CreateTwoRows(engine, database);
        int data = database.Catalog.FindTable("T")!.Indexes.Single(i => i.IsPrimaryKey).RootPage;

        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, data);
        var wait = Stopwatch.StartNew();
        var refused = Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('three')"));
        wait.Stop();
        Assert.Equal(CurrentlyLocked, refused.Message);
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);
        ReleaseExclusive(other, data);

        // The id it drew is on the definition page in the file, and is not drawn again (ACE: the refused INSERT still
        // writes its definition page).
        Assert.Equal(3, LastAutoNumber(copy.Path, tdef));
        AssertNothingLocked(other, copy.Path);
        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('four')"));
        Assert.Equal([1, 2, 4], Ids(engine));
    }

    // The table's definition page held by another user (ACE 16, measured): an INSERT into a table with an AutoNumber —
    // the id drawn or named, above the counter or below it — is refused it, 21 attempts, 3218; a DELETE, an UPDATE and an
    // INSERT into a table with no AutoNumber try it once, go ahead at once and leave the counts as the file has them, the
    // row count one off for good: the next statement counts on from the file's value.
    [Fact]
    public void With_the_definition_page_held_only_an_INSERT_with_an_AutoNumber_waits_and_the_others_leave_the_counts()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        (int tdef, _) = CreateTwoRows(engine, database);
        engine.ExecuteNonQuery("CREATE INDEX ixA ON T (A)");
        engine.ExecuteNonQuery("CREATE TABLE P (Id LONG, A TEXT(20))");
        engine.ExecuteNonQuery("INSERT INTO P (Id, A) VALUES (1, 'one')");
        int plain = database.Catalog.FindTable("P")!.DefinitionPage;
        using JetLockFile other = OtherUserOf(copy.Path);
        JetFormatBase format = FormatOf(copy.Path);

        HoldExclusive(other, tdef);
        foreach (string insert in (string[])["INSERT INTO T (A) VALUES ('three')", "INSERT INTO T (Id, A) VALUES (50, 'fifty')"])
        {
            var wait = Stopwatch.StartNew();
            Assert.Equal(CurrentlyLocked, Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery(insert)).Message);
            Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);
        }

        byte[] before = ReadRaw(copy.Path, tdef, format);
        var quick = Stopwatch.StartNew();
        Assert.Equal(1, engine.ExecuteNonQuery("DELETE FROM T WHERE Id = 2"));
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE T SET A = 'moved' WHERE Id = 1"));
        Assert.InRange(quick.ElapsedMilliseconds, 0, 1500);
        Assert.Equal(before, ReadRaw(copy.Path, tdef, format));
        Assert.Equal([1], Ids(engine));
        ReleaseExclusive(other, tdef);

        HoldExclusive(other, plain);
        quick.Restart();
        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO P (Id, A) VALUES (2, 'two')"));
        Assert.InRange(quick.ElapsedMilliseconds, 0, 1500);
        Assert.Equal(1, RowCount(copy.Path, plain));
        ReleaseExclusive(other, plain);
        Assert.Equal(2, Convert.ToInt32(engine.ExecuteQuery("SELECT COUNT(*) FROM P").Rows.Single()[0], System.Globalization.CultureInfo.InvariantCulture));

        // Let go, the next DELETE counts on from what the file says: one row too many still.
        Assert.Equal(2, RowCount(copy.Path, tdef));
        Assert.Equal(1, engine.ExecuteNonQuery("DELETE FROM T WHERE Id = 1"));
        TestDatabases.AwaitDeferredWrite(database);   // the count is in the file about 500 ms after the DELETE
        Assert.Equal(1, RowCount(copy.Path, tdef));
        AssertNothingLocked(other, copy.Path);
    }

    // A DELETE with no WHERE that empties the table at once, with its definition page held (ACE 16, measured: DELETE FROM
    // Other, two rows): one attempt at the page, refused, and the statement goes on at once — the rows gone, the row
    // count left at 2 over no rows, after the hold too. A later statement does not make up what it could not write
    // (measured: ACE's row count stayed one off through an UPDATE, a DELETE and an INSERT after a refused DELETE).
    [Fact]
    public void With_the_definition_page_held_an_emptying_DELETE_goes_ahead_at_once_and_leaves_the_counts()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE P (Id LONG, A TEXT(20))");
        engine.ExecuteNonQuery("INSERT INTO P (Id, A) VALUES (1, 'one')");
        engine.ExecuteNonQuery("INSERT INTO P (Id, A) VALUES (2, 'two')");
        int tdef = database.Catalog.FindTable("P")!.DefinitionPage;
        using JetLockFile other = OtherUserOf(copy.Path);
        JetFormatBase format = FormatOf(copy.Path);

        TestDatabases.AwaitDeferredWrite(database);   // the file has the last INSERT about 500 ms after it
        byte[] before = ReadRaw(copy.Path, tdef, format);
        HoldExclusive(other, tdef);
        var quick = Stopwatch.StartNew();
        Assert.Equal(2, engine.ExecuteNonQuery("DELETE FROM P"));
        Assert.InRange(quick.ElapsedMilliseconds, 0, 1500);
        Assert.Equal(before, ReadRaw(copy.Path, tdef, format));
        ReleaseExclusive(other, tdef);

        Assert.Empty(engine.ExecuteQuery("SELECT Id FROM P").Rows.ToList());
        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO P (Id, A) VALUES (3, 'three')"));
        TestDatabases.AwaitDeferredWrite(database);
        Assert.Equal(3, RowCount(copy.Path, tdef));
        AssertNothingLocked(other, copy.Path);
    }

    // A random AutoNumber (ACE 16, measured on CREATE TABLE R (Id COUNTER DEFAULT GenUniqueID(), V LONG)): the row takes a
    // random id and the definition page's counter moves on by one all the same — two INSERTs take it from 0 to 2 — so its
    // INSERT locks the definition page first and, the page held by another user, is refused it, 21 attempts, 3218, the id
    // drawn or named; inside a transaction the counter is written early, the row count left to COMMIT, as a sequential
    // AutoNumber's.
    [Fact]
    public void A_random_AutoNumber_counts_on_the_definition_page_and_its_INSERT_waits_for_the_page()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE R (Id COUNTER DEFAULT GenUniqueID(), V LONG)");
        int tdef = database.Catalog.FindTable("R")!.DefinitionPage;
        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO R (V) VALUES (1)"));
        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO R (V) VALUES (2)"));
        TestDatabases.AwaitDeferredWrite(database);
        Assert.Equal(2, LastAutoNumber(copy.Path, tdef));
        Assert.Equal(2, RowCount(copy.Path, tdef));
        int[] ids = [.. engine.ExecuteQuery("SELECT Id FROM R").Rows.Select(r => Convert.ToInt32(r[0], System.Globalization.CultureInfo.InvariantCulture))];
        Assert.NotEqual([1, 2], ids);

        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, tdef);
        foreach (string insert in (string[])["INSERT INTO R (V) VALUES (3)", "INSERT INTO R (Id, V) VALUES (77, 3)"])
        {
            var wait = Stopwatch.StartNew();
            Assert.Equal(CurrentlyLocked, Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery(insert)).Message);
            Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);
        }

        ReleaseExclusive(other, tdef);
        Assert.Equal(2, LastAutoNumber(copy.Path, tdef));

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery("INSERT INTO R (V) VALUES (4)");
        TestDatabases.AwaitPageFree(copy.Path, tdef);   // the early write, about 500 ms after the INSERT
        Assert.Equal(3, LastAutoNumber(copy.Path, tdef));
        Assert.Equal(2, RowCount(copy.Path, tdef));
        Assert.True(ExclusiveIsFree(other, tdef), "The definition page is still locked.");
        engine.ExecuteNonQuery("ROLLBACK");
        Assert.Equal(3, LastAutoNumber(copy.Path, tdef));
        Assert.Equal(2, RowCount(copy.Path, tdef));
        AssertNothingLocked(other, copy.Path);
    }

    // An INSERT inside a transaction, as ACE's (measured, locking.md §8.3): the table's definition page is written with the
    // AutoNumber drawn and nothing else — not the row count, not the index counts — one more on the slot, and let go,
    // before COMMIT; the row's data page stays held. It is written about 500 ms after the statement, the page held until
    // then. A ROLLBACK then leaves the file as it was but for that AutoNumber, as ACE's (locking.md §7.1).
    [Fact]
    public void In_a_transaction_an_INSERT_writes_its_AutoNumber_and_lets_the_definition_page_go_and_ROLLBACK_keeps_it()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        (int tdef, int data) = CreateTwoRows(engine, database);
        JetFormatBase format = FormatOf(copy.Path);
        byte[] before = ReadRaw(copy.Path, tdef, format);
        int slot = Slot(copy.Path, LibRedUser);
        using JetLockFile other = OtherUserOf(copy.Path);

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('three')");
        Assert.False(ExclusiveIsFree(other, tdef), "The definition page was let go before the early write.");
        Assert.Equal(before, ReadRaw(copy.Path, tdef, format));
        Assert.InRange(TestDatabases.AwaitPageFree(copy.Path, tdef).TotalMilliseconds, 200, TestDatabases.DeferredWriteBound.TotalMilliseconds);
        AssertOnlyAutoNumberMoved(before, ReadRaw(copy.Path, tdef, format), 3, format);
        Assert.Equal(slot + 1, Slot(copy.Path, LibRedUser));
        Assert.True(ExclusiveIsFree(other, tdef), "The definition page is still locked.");
        Assert.False(ExclusiveIsFree(other, data), "The row's data page was let go before ROLLBACK.");

        engine.ExecuteNonQuery("ROLLBACK");
        AssertNothingLocked(other, copy.Path);
        AssertOnlyAutoNumberMoved(before, ReadRaw(copy.Path, tdef, format), 3, format);
        Assert.Equal([1, 2], Ids(engine));

        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('four')"));
        Assert.Equal([1, 2, 4], Ids(engine));
        LibRed.Core.Tests.TestDatabases.AssertPageOwnership(database);
    }

    // Another user draws AutoNumbers, and deletes a row, while LibRed's transaction that inserted is open — as ACE lets
    // another user do beside its own (measured, locking.md §8.3): LibRed's next INSERT in the transaction draws after
    // theirs, and its COMMIT adds its row count to the one the file then has and keeps their AutoNumber, as ACE's COMMIT
    // does. "The other user" takes the definition page's lock to write it, as ACE does.
    [Fact]
    public void After_the_early_write_another_users_AutoNumbers_and_row_count_stay_through_the_INSERT_and_COMMIT_that_follow()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        (int tdef, _) = CreateTwoRows(engine, database);
        JetFormatBase format = FormatOf(copy.Path);
        using JetLockFile other = OtherUserOf(copy.Path);

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('three')");
        OtherUserCounts(other, copy.Path, tdef, lastAutoNumber: 10, rowsChange: -1);
        engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('four')");
        TestDatabases.AwaitPageFree(copy.Path, tdef);   // the early write, about 500 ms after the INSERT
        Assert.Equal(11, LastAutoNumber(copy.Path, tdef));
        Assert.Equal(1, RowCount(copy.Path, tdef));   // the other user's count; LibRed's two rows wait for COMMIT
        OtherUserCounts(other, copy.Path, tdef, lastAutoNumber: 20, rowsChange: 0);
        engine.ExecuteNonQuery("COMMIT");

        AssertNothingLocked(other, copy.Path);
        Assert.Equal(20, LastAutoNumber(copy.Path, tdef));
        Assert.Equal(3, RowCount(copy.Path, tdef));
        Assert.Equal([1, 2, 3, 11], Ids(engine));
        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('five')"));
        Assert.Equal(21, Ids(engine)[^1]);
    }

    // The definition page held by another user as the transaction commits, its AutoNumber written early (ACE 16, measured on
    // a table with an AutoNumber and 204 rows): the COMMIT tries the page once, goes on at once without it and succeeds —
    // the row there, the AutoNumber drawn kept, the row count left as the file has it.
    [Fact]
    public void A_COMMIT_refused_the_definition_page_after_the_early_write_goes_on_without_the_counts()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        (int tdef, _) = CreateTwoRows(engine, database);
        using JetLockFile other = OtherUserOf(copy.Path);

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('three')");
        TestDatabases.AwaitPageFree(copy.Path, tdef);   // the early write, about 500 ms after the INSERT
        HoldExclusive(other, tdef);
        var quick = Stopwatch.StartNew();
        engine.ExecuteNonQuery("COMMIT");
        Assert.InRange(quick.ElapsedMilliseconds, 0, 1500);
        Assert.Equal(3, LastAutoNumber(copy.Path, tdef));
        Assert.Equal(2, RowCount(copy.Path, tdef));
        ReleaseExclusive(other, tdef);

        Assert.Equal([1, 2, 3], Ids(engine));
        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('four')"));
        Assert.Equal([1, 2, 3, 4], Ids(engine));
        TestDatabases.AwaitDeferredWrite(database);
        AssertNothingLocked(other, copy.Path);
    }

    // A design change to the table after the transaction's own INSERT is refused at once, as ACE refuses it on this
    // table (measured: 3211 with no wait, the transaction having the table in use), and changes nothing: the COMMIT
    // still counts the transaction's row onto the other user's count and keeps their AutoNumber.
    [Fact]
    public void An_ALTER_TABLE_after_the_transactions_own_INSERT_is_refused_and_the_COMMIT_keeps_another_users_counts()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        (int tdef, _) = CreateTwoRows(engine, database);
        using JetLockFile other = OtherUserOf(copy.Path);

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('three')");
        OtherUserCounts(other, copy.Path, tdef, lastAutoNumber: 10, rowsChange: -1);
        var wait = System.Diagnostics.Stopwatch.StartNew();
        var refused = Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery("ALTER TABLE T ADD COLUMN B LONG"));
        Assert.Equal(
            "The database engine could not lock table 'T' because it is already in use by another person or process.",
            refused.Message);
        Assert.True(wait.ElapsedMilliseconds < 1000, $"The refusal took {wait.ElapsedMilliseconds} ms.");
        engine.ExecuteNonQuery("COMMIT");

        AssertNothingLocked(other, copy.Path);
        Assert.Equal(10, LastAutoNumber(copy.Path, tdef));
        Assert.Equal(2, RowCount(copy.Path, tdef));
        Assert.Equal([1, 2, 3], Ids(engine));
        Assert.Equal(["Id", "A"], engine.ExecuteQuery("SELECT * FROM T").ColumnNames);
        LibRed.Core.Tests.TestDatabases.AssertPageOwnership(database);
    }

    // A ROLLBACK after another user drew an AutoNumber beside the transaction: the file keeps theirs — the transaction's
    // own was written before, and nothing of it is written again over theirs.
    [Fact]
    public void A_ROLLBACK_after_another_user_drew_meanwhile_keeps_their_AutoNumber()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        (int tdef, _) = CreateTwoRows(engine, database);
        JetFormatBase format = FormatOf(copy.Path);
        byte[] before = ReadRaw(copy.Path, tdef, format);
        using JetLockFile other = OtherUserOf(copy.Path);

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('three')");
        OtherUserCounts(other, copy.Path, tdef, lastAutoNumber: 10, rowsChange: 0);
        engine.ExecuteNonQuery("ROLLBACK");

        AssertNothingLocked(other, copy.Path);
        AssertOnlyAutoNumberMoved(before, ReadRaw(copy.Path, tdef, format), 10, format);
        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('four')"));
        Assert.Equal([1, 2, 11], Ids(engine));
    }

    // A nested transaction rolled back after its INSERT's AutoNumber went out early, and another user drew one meanwhile:
    // the rollback to its savepoint keeps both, and writes nothing over theirs.
    [Fact]
    public void A_nested_ROLLBACK_after_another_user_drew_meanwhile_keeps_their_AutoNumber()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        (int tdef, _) = CreateTwoRows(engine, database);
        JetFormatBase format = FormatOf(copy.Path);
        byte[] before = ReadRaw(copy.Path, tdef, format);
        using JetLockFile other = OtherUserOf(copy.Path);

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('three')");
        OtherUserCounts(other, copy.Path, tdef, lastAutoNumber: 10, rowsChange: 0);
        engine.ExecuteNonQuery("ROLLBACK");
        engine.ExecuteNonQuery("COMMIT");

        AssertNothingLocked(other, copy.Path);
        AssertOnlyAutoNumberMoved(before, ReadRaw(copy.Path, tdef, format), 10, format);
        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('four')"));
        Assert.Equal([1, 2, 11], Ids(engine));
        LibRed.Core.Tests.TestDatabases.AssertPageOwnership(database);
    }

    // A failed statement after the early write and another user's draw, as ACE (measured on this table: another ACE
    // user's refused INSERT drew 4, the failed INSERT then 5, and the COMMIT left 5 and counted its one row onto the
    // file's): the failed INSERT locks the definition page again, draws after their AutoNumber and writes its own early;
    // the COMMIT keeps it and counts the transaction's row onto the file's count.
    [Fact]
    public void A_failed_INSERT_after_another_user_drew_meanwhile_draws_after_them_and_COMMIT_keeps_it()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        (int tdef, _) = CreateTwoRows(engine, database);
        using JetLockFile other = OtherUserOf(copy.Path);

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('three')");
        // Their statement also took a row from the count (as their DELETE would, measured beside ACE's transaction).
        OtherUserCounts(other, copy.Path, tdef, lastAutoNumber: 10, rowsChange: -1);
        Assert.ThrowsAny<Exception>(() => engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('abcdefghijklmnopqrstuvwxyz')"));
        TestDatabases.AwaitPageFree(copy.Path, tdef);   // the early write, about 500 ms after the INSERT that failed
        Assert.Equal(11, LastAutoNumber(copy.Path, tdef));
        Assert.Equal(1, RowCount(copy.Path, tdef));
        Assert.True(ExclusiveIsFree(other, tdef), "The definition page is still locked.");
        engine.ExecuteNonQuery("COMMIT");

        AssertNothingLocked(other, copy.Path);
        Assert.Equal(11, LastAutoNumber(copy.Path, tdef));
        Assert.Equal(2, RowCount(copy.Path, tdef));
        Assert.Equal([1, 2, 3], Ids(engine));
        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('four')"));
        Assert.Equal(12, Ids(engine)[^1]);
        LibRed.Core.Tests.TestDatabases.AssertPageOwnership(database);
    }

    // A failed INSERT in a transaction, after one that succeeded, as ACE's (measured on this table and data: a value too
    // long for its column): the AutoNumber it drew is written to the definition page ahead of COMMIT, with nothing else,
    // and the page let go; the COMMIT counts the one row that stands.
    [Fact]
    public void A_failed_INSERT_in_a_transaction_writes_the_AutoNumber_it_drew_and_lets_the_definition_page_go()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        (int tdef, int data) = CreateTwoRows(engine, database);
        JetFormatBase format = FormatOf(copy.Path);
        byte[] before = ReadRaw(copy.Path, tdef, format);
        using JetLockFile other = OtherUserOf(copy.Path);

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('three')");
        Assert.ThrowsAny<Exception>(() => engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('abcdefghijklmnopqrstuvwxyz')"));
        TestDatabases.AwaitPageFree(copy.Path, tdef);   // the early write, about 500 ms after the INSERT that failed
        AssertOnlyAutoNumberMoved(before, ReadRaw(copy.Path, tdef, format), 4, format);
        Assert.True(ExclusiveIsFree(other, tdef), "The definition page is still locked.");
        Assert.False(ExclusiveIsFree(other, data), "The row's data page was let go before COMMIT.");
        engine.ExecuteNonQuery("COMMIT");
        AssertNothingLocked(other, copy.Path);
        Assert.Equal([1, 2, 3], Ids(engine));
        Assert.Equal(4, LastAutoNumber(copy.Path, tdef));
        Assert.Equal(3, RowCount(copy.Path, tdef));
        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('five')"));
        Assert.Equal(5, Ids(engine)[^1]);
    }

    [Fact]
    public void A_failed_first_INSERT_in_a_transaction_lets_the_definition_page_go_with_its_savepoint()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        CreateTwoRows(engine, database);
        using JetLockFile other = OtherUserOf(copy.Path);

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.ThrowsAny<Exception>(() => engine.ExecuteNonQuery("INSERT INTO T (Id, A) VALUES (1, 'duplicate')"));
        engine.ExecuteNonQuery("UPDATE T SET A = 'one' WHERE Id = 1");
        // The failed INSERT's definition page went with it, but for its counters: the frame's rollback wrote them back
        // into the transaction, which holds the page again for that.
        engine.ExecuteNonQuery("COMMIT");
        AssertNothingLocked(other, copy.Path);
        Assert.Equal([1, 2], Ids(engine));
        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('three')"));
        Assert.Equal(3, Ids(engine)[^1]);
    }

    [Fact]
    public void Pages_another_user_has_reserved_and_written_are_never_handed_out()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE T (Id AUTOINCREMENT PRIMARY KEY, A MEMO)");
        JetFormatBase format = FormatOf(copy.Path);

        // The other user reserves every page the global free map shows free — inside the file and past its end — and
        // writes each of them, growing the file; then its slot. Page 1 is the map's holder, as ACE creates it.
        (int row, int holderPage) = Pages.DatabaseDefinitionPage.ReadMapPointer(
            ReadRaw(copy.Path, 0, format), format.FreePagesMapPointerOffset, format);
        byte[] holder = ReadRaw(copy.Path, holderPage, format);
        var reserved = new List<int>();
        var parsed = new Pages.DataPage();
        parsed.Read(new PageBuffer(holder, holderPage), format);
        Span<byte> record = holder.AsSpan(parsed.Rows[row].Offset, parsed.Rows[row].Length);
        Assert.Equal(UsageMapType.Inline, Storage.UsageMap.RecordType(record));
        int start = Storage.UsageMap.StartPage(record, format);
        Span<byte> bits = Storage.UsageMap.InlineBits(record, format);
        for (int bit = 0; bit < bits.Length * 8; bit++)
            if (Storage.BitmapBits.Get(bits, bit))
            {
                reserved.Add(start + bit);
                Storage.BitmapBits.Set(bits, bit, false);
            }
        Assert.NotEmpty(reserved);
        Assert.Contains(reserved, page => page >= PageCount(copy.Path));
        WriteRaw(copy.Path, holderPage, holder, format);
        foreach (int page in reserved) WriteRaw(copy.Path, page, Marked(page, format), format);
        WriteSlot(copy.Path, OtherUser, (ushort)(Slot(copy.Path, OtherUser) + 1));

        // LibRed's INSERTs allocate data and long-value pages, and grow the map past what it covered.
        string memo = string.Join(" & ", Enumerable.Repeat($"'{new string('m', 250)}'", 12));   // 3000 characters
        for (int i = 0; i < 30; i++)
            Assert.Equal(1, engine.ExecuteNonQuery($"INSERT INTO T (A) VALUES ({memo})"));
        Assert.Equal(30, Ids(engine).Length);

        foreach (int page in reserved)
            Assert.True(ReadRaw(copy.Path, page, format).AsSpan().SequenceEqual(Marked(page, format)),
                $"Page {page}, which the other user reserved and wrote, was written over.");
    }

    // An INSERT inside a transaction that takes a new run of pages: as ACE (measured, locking.md §8.3), page 1 is written
    // with the run taken — bits cleared, nothing else — and one more on the slot, and let go, before COMMIT; the row's
    // data page stays held to COMMIT. It is written about 500 ms after the statement, page 1 held until then.
    [Fact]
    public void In_a_transaction_an_INSERT_that_takes_a_run_writes_page_1_and_lets_it_go_before_COMMIT()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        (int tdef, int data) = CreateTwoRowsWithMemo(engine, database);
        JetFormatBase format = FormatOf(copy.Path);
        int holder = MapHolder(copy.Path, format);
        byte[] before = ReadRaw(copy.Path, holder, format);
        int slot = Slot(copy.Path, LibRedUser);

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery("INSERT INTO T (A, M) VALUES ('three', @m)", LongMemo);

        Assert.Equal(before, ReadRaw(copy.Path, holder, format));
        Assert.InRange(TestDatabases.AwaitPageFree(copy.Path, holder).TotalMilliseconds, 200, TestDatabases.DeferredWriteBound.TotalMilliseconds);
        byte[] early = ReadRaw(copy.Path, holder, format);
        Assert.False(early.AsSpan().SequenceEqual(before), "Page 1 was not written before COMMIT.");
        for (int i = 0; i < early.Length; i++)
            Assert.True((early[i] & ~before[i]) == 0, $"Page 1 byte 0x{i:X3} gained a bit: {before[i]:X2} -> {early[i]:X2}.");
        Assert.Equal(slot + 1, Slot(copy.Path, LibRedUser));
        using JetLockFile other = OtherUserOf(copy.Path);
        Assert.True(ExclusiveIsFree(other, holder), "Page 1 is still locked.");
        Assert.False(ExclusiveIsFree(other, data), "The row's data page was let go before COMMIT.");
        // Written with the AutoNumber drawn and let go too, in the same batch, as ACE's (locking.md §8.3).
        Assert.True(ExclusiveIsFree(other, tdef), "The definition page is still locked.");

        engine.ExecuteNonQuery("COMMIT");
        AssertNothingLocked(other, copy.Path);
        Assert.Equal([1, 2, 3], Ids(engine));
        Assert.Equal(MemoLength, MemoLengthOf(engine, 3));
        LibRed.Core.Tests.TestDatabases.AssertPageOwnership(database);
    }

    // Page 1 let go after the INSERT, another user reserves a run of its own and writes its pages, while LibRed's
    // transaction is open: LibRed's next INSERT in it reads the maps again under the lock, takes none of those pages,
    // and its COMMIT writes over none of them nor gives back what the other user took.
    [Fact]
    public void Another_users_run_reserved_while_the_transaction_is_open_is_never_handed_out_or_given_back()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        CreateTwoRowsWithMemo(engine, database);
        JetFormatBase format = FormatOf(copy.Path);
        int holder = MapHolder(copy.Path, format);

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery("INSERT INTO T (A, M) VALUES ('three', @m)", LongMemo);

        // The other user: page 1 locked, its lowest 16 free pages taken and written, page 1 written, its slot moved.
        using JetLockFile other = OtherUserOf(copy.Path);
        TestDatabases.AwaitPageFree(copy.Path, holder);   // the early write lets page 1 go about 500 ms after the INSERT
        HoldExclusive(other, holder);
        byte[] map = ReadRaw(copy.Path, holder, format);
        (int start, int offset, int length) = FreeRecord(map, copy.Path, format);
        Span<byte> bits = Storage.UsageMap.InlineBits(map.AsSpan(offset, length), format);
        var theirs = new List<int>();
        for (int bit = 0; bit < bits.Length * 8 && theirs.Count < 16; bit++)
            if (Storage.BitmapBits.Get(bits, bit) && start + bit > holder)
            {
                theirs.Add(start + bit);
                Storage.BitmapBits.Set(bits, bit, false);
            }
        Assert.Equal(16, theirs.Count);
        foreach (int page in theirs) WriteRaw(copy.Path, page, Marked(page, format), format);
        WriteRaw(copy.Path, holder, map, format);
        WriteSlot(copy.Path, OtherUser, (ushort)(Slot(copy.Path, OtherUser) + 1));
        ReleaseExclusive(other, holder);

        engine.ExecuteNonQuery("INSERT INTO T (A, M) VALUES ('four', @m)", LongMemo);
        engine.ExecuteNonQuery("COMMIT");

        Assert.Equal([1, 2, 3, 4], Ids(engine));
        Assert.Equal(MemoLength, MemoLengthOf(engine, 4));
        foreach (int page in theirs)
            Assert.True(ReadRaw(copy.Path, page, format).AsSpan().SequenceEqual(Marked(page, format)),
                $"Page {page}, which the other user reserved and wrote, was written over.");
        map = ReadRaw(copy.Path, holder, format);
        (start, offset, length) = FreeRecord(map, copy.Path, format);
        foreach (int page in theirs)
            Assert.False(Storage.BitmapBits.Get(Storage.UsageMap.InlineBits(map.AsSpan(offset, length), format), page - start),
                $"Page {page}, which the other user reserved, is free again.");
        LibRed.Core.Tests.TestDatabases.AssertPageOwnership(database);
    }

    // A ROLLBACK after page 1 went out with the run taken: the pages the undone INSERT took go back to the free map, and
    // the rest of the run at close, so the file's maps end as a session that never ran the transaction leaves them.
    [Fact]
    public void A_ROLLBACK_after_the_run_was_written_early_gives_back_every_page_of_it()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var control = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-control-");
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using (JetDatabase database = JetDatabase.Open(control.Path, JetOpenMode.Default))
            CreateTwoRowsWithMemo(new QueryEngine(database), database);
        int slot;
        using (JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default))
        {
            var engine = new QueryEngine(database);
            CreateTwoRowsWithMemo(engine, database);
            engine.ExecuteNonQuery("BEGIN TRANSACTION");
            engine.ExecuteNonQuery("INSERT INTO T (A, M) VALUES ('three', @m)", LongMemo);
            slot = Slot(copy.Path, LibRedUser);
            engine.ExecuteNonQuery("ROLLBACK");
            Assert.Equal([1, 2], Ids(engine));
        }

        JetFormatBase format = FormatOf(copy.Path);
        int holder = MapHolder(copy.Path, format);
        Assert.Equal(ReadRaw(control.Path, holder, format), ReadRaw(copy.Path, holder, format));
        Assert.Equal(new FileInfo(control.Path).Length, new FileInfo(copy.Path).Length);
        Assert.True(Slot(copy.Path, LibRedUser) > slot);
        using JetDatabase reopened = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        LibRed.Core.Tests.TestDatabases.AssertPageOwnership(reopened);
        Assert.Equal(1, new QueryEngine(reopened).ExecuteNonQuery("INSERT INTO T (A, M) VALUES ('four', @m)", LongMemo));
    }

    // The same beside another user. ACE beside a second, idle user (measured, ACE 16): a transaction whose DELETE took a
    // page from the run it reserved, rolled back, then the connection's close — the close puts the page the undone write
    // took in the released map and gives the rest of the run to the free map; the other user's close, the last, moves
    // the page to the free map too. The other user is a second JetLockFile handle holding user 1's bytes.
    [Fact]
    public void Beside_another_user_a_ROLLBACK_holds_the_pages_its_undone_writes_took_for_the_released_map()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var control = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-control-");
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        foreach (string path in new[] { control.Path, copy.Path })
            using (JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default))
                CreateTwoRowsWithMemo(new QueryEngine(database), database);
        JetFormatBase format = FormatOf(copy.Path);
        HashSet<int> controlFree = MapPages(control.Path, format.FreePagesMapPointerOffset);

        using (JetLockFile other = JetLockFile.Open(JetLockFile.PathFor(copy.Path)!, createIfMissing: true))
        {
            Assert.True(other.TryLock(JetLockLayout.SessionByte(1), 1));
            Assert.True(other.TryLock(JetLockLayout.UserByte(1), 1));
            using (JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default))
            {
                var engine = new QueryEngine(database);
                engine.ExecuteNonQuery("BEGIN TRANSACTION");
                engine.ExecuteNonQuery("INSERT INTO T (A, M) VALUES ('three', @m)", LongMemo);
                engine.ExecuteNonQuery("ROLLBACK");
                Assert.Equal([1, 2], Ids(engine));
            }

            HashSet<int> free = MapPages(copy.Path, format.FreePagesMapPointerOffset);
            HashSet<int> released = MapPages(copy.Path, format.ReleasedPagesMapPointerOffset);
            Assert.NotEmpty(released);
            Assert.Empty(released.Intersect(free));
            Assert.Equal(controlFree.Order(), free.Union(released).Order());
        }

        using (JetDatabase.Open(copy.Path, JetOpenMode.Default)) { }   // the last user's close
        Assert.Equal(controlFree.Order(), MapPages(copy.Path, format.FreePagesMapPointerOffset).Order());
        Assert.Empty(MapPages(copy.Path, format.ReleasedPagesMapPointerOffset));
        using JetDatabase reopened = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        LibRed.Core.Tests.TestDatabases.AssertPageOwnership(reopened);
    }

    // A failed INSERT after one whose run went out early: the savepoint's rollback gives back only what the failed
    // statement took, so the file's maps end as a session that never ran the failed statement leaves them.
    [Fact]
    public void A_failed_INSERT_after_a_run_was_written_early_gives_back_only_its_own_pages()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var control = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-control-");
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        foreach ((string path, bool fail) in new[] { (control.Path, false), (copy.Path, true) })
        {
            using JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default);
            var engine = new QueryEngine(database);
            CreateTwoRowsWithMemo(engine, database);
            engine.ExecuteNonQuery("BEGIN TRANSACTION");
            engine.ExecuteNonQuery("INSERT INTO T (A, M) VALUES ('three', @m)", LongMemo);
            if (fail)
                Assert.ThrowsAny<Exception>(() => engine.ExecuteNonQuery("INSERT INTO T (Id, A, M) VALUES (1, 'duplicate', @m)", LongMemo));
            engine.ExecuteNonQuery("COMMIT");
            Assert.Equal([1, 2, 3], Ids(engine));
        }

        JetFormatBase format = FormatOf(copy.Path);
        int holder = MapHolder(copy.Path, format);
        Assert.Equal(ReadRaw(control.Path, holder, format), ReadRaw(copy.Path, holder, format));
        using JetDatabase reopened = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        LibRed.Core.Tests.TestDatabases.AssertPageOwnership(reopened);
    }

    // A nested transaction rolled back after its INSERT's run went out early: the rollback to its savepoint gives back
    // the pages the INSERT took, and the outer transaction's COMMIT and the close the rest, so the file's maps end as a
    // session that never ran the nested transaction leaves them.
    [Fact]
    public void A_nested_ROLLBACK_after_the_run_was_written_early_gives_back_every_page_of_it()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var control = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-control-");
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        foreach ((string path, bool nested) in new[] { (control.Path, false), (copy.Path, true) })
        {
            using JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default);
            var engine = new QueryEngine(database);
            CreateTwoRowsWithMemo(engine, database);
            engine.ExecuteNonQuery("BEGIN TRANSACTION");
            engine.ExecuteNonQuery("UPDATE T SET A = 'one!' WHERE Id = 1");
            if (nested)
            {
                engine.ExecuteNonQuery("BEGIN TRANSACTION");
                engine.ExecuteNonQuery("INSERT INTO T (A, M) VALUES ('three', @m)", LongMemo);
                engine.ExecuteNonQuery("ROLLBACK");
            }
            engine.ExecuteNonQuery("COMMIT");
            Assert.Equal([1, 2], Ids(engine));
        }

        JetFormatBase format = FormatOf(copy.Path);
        int holder = MapHolder(copy.Path, format);
        Assert.Equal(ReadRaw(control.Path, holder, format), ReadRaw(copy.Path, holder, format));
        Assert.Equal(new FileInfo(control.Path).Length, new FileInfo(copy.Path).Length);
        using JetDatabase reopened = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        LibRed.Core.Tests.TestDatabases.AssertPageOwnership(reopened);
    }

    // A ROLLBACK locks and writes nothing, as ACE's (measured, the file calls traced): the pages its undone writes took
    // stay out of the free map until the session next looks at the maps — as its next statement on its own begins, a
    // SELECT included, in a batch of that look's own; SQL's BEGIN TRANSACTION is such a statement, the API's begin is
    // not; and with the next statement inside a transaction the caller opened, the look comes with that transaction's
    // COMMIT, page 1 in its batch.
    [Theory]
    [InlineData("SELECT")]
    [InlineData("BEGIN")]
    [InlineData("COMMIT")]
    public void A_ROLLBACK_writes_nothing_and_its_pages_reach_the_free_map_at_the_sessions_next_look(string next)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        CreateTwoRowsWithMemo(engine, database);
        JetFormatBase format = FormatOf(copy.Path);
        int holder = MapHolder(copy.Path, format);
        HashSet<int> before = MapPages(copy.Path, format.FreePagesMapPointerOffset);

        database.BeginNested();
        engine.ExecuteNonQuery("INSERT INTO T (A, M) VALUES ('three', @m)", LongMemo);
        // The INSERT's early write — page 1 with the run taken, the AutoNumber — goes out about 500 ms after it; a
        // ROLLBACK coming sooner would write it (locking.md §8.3).
        TestDatabases.AwaitPageFree(copy.Path, holder);
        (int slot, byte[] page1) = (Slot(copy.Path, LibRedUser), ReadRaw(copy.Path, holder, format));
        HashSet<int> taken = [.. before.Except(MapPages(copy.Path, format.FreePagesMapPointerOffset))];
        database.RollbackNested();
        Assert.Equal(slot, Slot(copy.Path, LibRedUser));
        Assert.Equal(page1, ReadRaw(copy.Path, holder, format));

        switch (next)
        {
            case "SELECT":
                Assert.Equal([1, 2], Ids(engine));
                break;
            case "BEGIN":
                engine.ExecuteNonQuery("BEGIN TRANSACTION");
                break;
            default:
                database.BeginNested();
                Assert.Equal(1, engine.ExecuteNonQuery("UPDATE T SET A = 'one!' WHERE Id = 1"));
                Assert.Equal(slot, Slot(copy.Path, LibRedUser));
                Assert.Equal(page1, ReadRaw(copy.Path, holder, format));
                database.CommitNested();
                break;
        }
        Assert.Equal(slot + 1, Slot(copy.Path, LibRedUser));
        Assert.NotEmpty(MapPages(copy.Path, format.FreePagesMapPointerOffset).Intersect(taken));
        if (next == "BEGIN") engine.ExecuteNonQuery("ROLLBACK");
        Assert.Equal([1, 2], Ids(engine));
        Assert.Equal(slot + 1, Slot(copy.Path, LibRedUser));   // the look is made once
        LibRed.Core.Tests.TestDatabases.AssertPageOwnership(database);
    }

    // Beside another user the look is refused — ACE's probe of the other users' bytes — and nothing is written: the
    // pages wait, and go to the free map at the session's first look once it is alone (measured, the file calls traced:
    // a second user connected through the ROLLBACK and two statements, then gone). The other user is a second
    // JetLockFile handle holding user 1's bytes.
    [Fact]
    public void Beside_another_user_the_pages_a_ROLLBACK_left_wait_until_the_session_is_alone()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        const int user = 2;
        using JetLockFile other = JetLockFile.Open(JetLockFile.PathFor(copy.Path)!, createIfMissing: true);
        Assert.True(other.TryLock(JetLockLayout.SessionByte(1), 1));
        Assert.True(other.TryLock(JetLockLayout.UserByte(1), 1));
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        CreateTwoRowsWithMemo(engine, database);
        JetFormatBase format = FormatOf(copy.Path);
        int holder = MapHolder(copy.Path, format);
        HashSet<int> before = MapPages(copy.Path, format.FreePagesMapPointerOffset);

        database.BeginNested();
        engine.ExecuteNonQuery("INSERT INTO T (A, M) VALUES ('three', @m)", LongMemo);
        TestDatabases.AwaitPageFree(copy.Path, holder);   // the INSERT's early write, about 500 ms after it
        (int slot, byte[] page1) = (Slot(copy.Path, user), ReadRaw(copy.Path, holder, format));
        HashSet<int> taken = [.. before.Except(MapPages(copy.Path, format.FreePagesMapPointerOffset))];
        database.RollbackNested();
        for (int statement = 0; statement < 2; statement++)
        {
            Assert.Equal([1, 2], Ids(engine));
            Assert.Equal(slot, Slot(copy.Path, user));
            Assert.Equal(page1, ReadRaw(copy.Path, holder, format));
        }

        other.Unlock(JetLockLayout.UserByte(1), 1);
        other.Unlock(JetLockLayout.SessionByte(1), 1);
        Assert.Equal([1, 2], Ids(engine));
        Assert.Equal(slot + 1, Slot(copy.Path, user));
        Assert.NotEmpty(MapPages(copy.Path, format.FreePagesMapPointerOffset).Intersect(taken));
        LibRed.Core.Tests.TestDatabases.AssertPageOwnership(database);
    }

    // A chain a statement gives back — here a DELETE of its row. On its own the statement looks at the maps as it ends
    // and the chain is in the free map with its batch. Inside a transaction it is not there when the transaction has
    // committed: ACE's COMMIT makes no look for it and writes no page 1, and the session's next statement on its own
    // gives it back as it begins, in a batch of the look's own (measured, the file calls traced).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_chain_given_back_reaches_the_free_map_as_its_statement_ends_or_after_its_transaction(bool inTransaction)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        CreateTwoRowsWithMemo(engine, database);
        engine.ExecuteNonQuery("INSERT INTO T (A, M) VALUES ('three', @m)", LongMemo);
        TestDatabases.AwaitDeferredWrite(database);   // the file has the INSERT about 500 ms after it
        JetFormatBase format = FormatOf(copy.Path);
        int holder = MapHolder(copy.Path, format);
        HashSet<int> free = MapPages(copy.Path, format.FreePagesMapPointerOffset);
        (int slot, byte[] page1) = (Slot(copy.Path, LibRedUser), ReadRaw(copy.Path, holder, format));

        if (inTransaction) database.BeginNested();
        Assert.Equal(1, engine.ExecuteNonQuery("DELETE FROM T WHERE Id = 3"));
        if (inTransaction)
        {
            database.CommitNested();
            Assert.Equal(slot + 1, Slot(copy.Path, LibRedUser));
            Assert.Equal(page1, ReadRaw(copy.Path, holder, format));
            Assert.Equal([1, 2], Ids(engine));
            Assert.Equal(slot + 2, Slot(copy.Path, LibRedUser));
        }
        else
        {
            TestDatabases.AwaitDeferredWrite(database);   // the DELETE's batch, page 1 in it, about 500 ms after it
            Assert.Equal(slot + 1, Slot(copy.Path, LibRedUser));
        }
        HashSet<int> given = [.. MapPages(copy.Path, format.FreePagesMapPointerOffset).Except(free)];
        Assert.True(given.Count > 32, $"The chain's pages given back: {given.Count}.");
        LibRed.Core.Tests.TestDatabases.AssertPageOwnership(database);
    }

    // A page the free map gives a statement lies inside the file once a chain has been given back. ACE writes it with no
    // lock of its own, and another user's lock on it is not met (measured, the file calls traced: an INSERT's chain
    // written onto the pages a DELETE had freed, the first of them held by another handle throughout).
    [Fact]
    public void A_page_the_free_map_gives_inside_the_file_is_written_whoever_holds_its_lock()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        CreateTwoRowsWithMemo(engine, database);
        engine.ExecuteNonQuery("INSERT INTO T (A, M) VALUES ('three', @m)", LongMemo);
        TestDatabases.AwaitDeferredWrite(database);   // the file has each statement about 500 ms after it
        JetFormatBase format = FormatOf(copy.Path);
        HashSet<int> free = MapPages(copy.Path, format.FreePagesMapPointerOffset);
        Assert.Equal(1, engine.ExecuteNonQuery("DELETE FROM T WHERE Id = 3"));
        TestDatabases.AwaitDeferredWrite(database);
        int[] chain = [.. MapPages(copy.Path, format.FreePagesMapPointerOffset).Except(free).Where(page => page < PageCount(copy.Path)).Order()];
        Assert.NotEmpty(chain);

        using JetLockFile other = OtherUserOf(copy.Path);
        foreach (int page in chain) HoldExclusive(other, page);
        byte[][] images = [.. chain.Select(page => ReadRaw(copy.Path, page, format))];
        var wait = Stopwatch.StartNew();
        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO T (A, M) VALUES ('four', @m)", LongMemo));
        Assert.InRange(wait.ElapsedMilliseconds, 0, 1500);
        TestDatabases.AwaitDeferredWrite(database, chain);
        Assert.Contains(chain, page => !images[Array.IndexOf(chain, page)].AsSpan().SequenceEqual(ReadRaw(copy.Path, page, format)));
        Assert.Equal(MemoLength, MemoLengthOf(engine, 4));
        foreach (int page in chain) ReleaseExclusive(other, page);
        LibRed.Core.Tests.TestDatabases.AssertPageOwnership(database);
    }

    // A DELETE that gives a chain back looks at the maps once, after the table's definition page, as ACE's does
    // (measured, the file calls traced): with page 1 held by another handle it holds the definition page while it
    // waits, goes on after one round of retries with page 1 unwritten, and the chain reaches the free map at the
    // session's next look that is granted.
    [Fact]
    public void A_DELETE_looks_at_the_maps_after_its_definition_page_and_goes_on_without_page_1()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        (int tdef, _) = CreateTwoRowsWithMemo(engine, database);
        engine.ExecuteNonQuery("INSERT INTO T (A, M) VALUES ('three', @m)", LongMemo);
        TestDatabases.AwaitDeferredWrite(database);   // the file has the INSERT about 500 ms after it
        JetFormatBase format = FormatOf(copy.Path);
        int holder = MapHolder(copy.Path, format);
        HashSet<int> free = MapPages(copy.Path, format.FreePagesMapPointerOffset);
        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, holder);
        byte[] page1 = ReadRaw(copy.Path, holder, format);

        int affected = 0;
        var wait = Stopwatch.StartNew();
        Thread delete = OnOwnThread(() => affected = engine.ExecuteNonQuery("DELETE FROM T WHERE Id = 3"));
        Thread.Sleep(1000);
        Assert.False(ExclusiveIsFree(other, tdef));
        delete.Join();
        wait.Stop();
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 4000);
        Assert.Equal(1, affected);
        Assert.Equal(page1, ReadRaw(copy.Path, holder, format));
        Assert.Equal(free.Order(), MapPages(copy.Path, format.FreePagesMapPointerOffset).Order());

        ReleaseExclusive(other, holder);
        Assert.Equal([1, 2], Ids(engine));
        Assert.True(MapPages(copy.Path, format.FreePagesMapPointerOffset).Count > free.Count + 32);
        LibRed.Core.Tests.TestDatabases.AssertPageOwnership(database);
    }

    // Page 1 held by another user past the retries, as ACE 16 met it (measured: a session's INSERTs that fit the table's
    // data page went ahead and wrote no map; then an INSERT … SELECT of 100 rows of about 250 bytes, needing a new run of
    // pages once the data page was full): 3218 after one round of retries, about 2.2 s; the AutoNumbers drawn and the rows
    // counted before the refusal kept — the counter on by one more than the row count, the refused row having drawn its
    // number — the rows themselves gone, the slot two higher, page 1 untouched.
    [Fact]
    public void An_INSERT_SELECT_refused_page_1_fails_after_one_round_and_keeps_its_counters()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        int tdef;
        using (JetDatabase earlier = JetDatabase.Open(copy.Path, JetOpenMode.Default))
        {
            var setup = new QueryEngine(earlier);
            setup.ExecuteNonQuery("CREATE TABLE U (Id AUTOINCREMENT PRIMARY KEY, Kv LONG, Pd TEXT(255))");
            setup.ExecuteNonQuery("INSERT INTO U (Kv, Pd) VALUES (1, 'one')");
            setup.ExecuteNonQuery("CREATE TABLE S (Id LONG, Txt TEXT(50))");
            for (int i = 1; i <= 100; i++) setup.ExecuteNonQuery($"INSERT INTO S (Id, Txt) VALUES ({i}, 'row {i}')");
            tdef = earlier.Catalog.FindTable("U")!.DefinitionPage;
        }

        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        JetFormatBase format = FormatOf(copy.Path);
        int holder = MapHolder(copy.Path, format);
        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, holder);
        byte[] page1 = ReadRaw(copy.Path, holder, format);
        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO U (Kv, Pd) VALUES (2, 'two')"));
        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO U (Kv, Pd) VALUES (3, 'three')"));
        Assert.Equal(page1, ReadRaw(copy.Path, holder, format));
        TestDatabases.AwaitDeferredWrite(database, holder);   // the file has the last INSERT about 500 ms after it
        (int counter, int rows, int slot) = (LastAutoNumber(copy.Path, tdef), RowCount(copy.Path, tdef), Slot(copy.Path, LibRedUser));

        var wait = Stopwatch.StartNew();
        var refused = Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery(
            "INSERT INTO U (Kv, Pd) SELECT Id + 1000, @pad & Txt FROM S", new Dictionary<string, object?> { ["@pad"] = new string('x', 200) }));
        wait.Stop();
        Assert.Equal(CurrentlyLocked, refused.Message);
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 4000);

        // The AutoNumbers are written inside the statement; the counts its failure keeps about 500 ms after it.
        TestDatabases.AwaitDeferredWrite(database, holder);
        int drawn = LastAutoNumber(copy.Path, tdef) - counter;
        Assert.True(drawn > 1, $"The INSERT … SELECT drew {drawn} AutoNumbers before it was refused.");
        Assert.Equal(rows + drawn - 1, RowCount(copy.Path, tdef));
        Assert.Equal(slot + 2, Slot(copy.Path, LibRedUser));
        Assert.Equal(page1, ReadRaw(copy.Path, holder, format));
        Assert.Equal(3, Convert.ToInt32(engine.ExecuteQuery("SELECT COUNT(*) FROM U").Rows.Single()[0], System.Globalization.CultureInfo.InvariantCulture));
        LibRed.Core.Tests.TestDatabases.AssertPageOwnership(database);

        ReleaseExclusive(other, holder);
        AssertNothingLocked(other, copy.Path);
        database.Dispose();
        using JetDatabase reopened = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        LibRed.Core.Tests.TestDatabases.AssertPageOwnership(reopened);
    }

    // The same INSERT … SELECT in a session that already holds a run of pages it has partly used, as ACE 16 met it
    // (measured, this table: W created and given 100 rows of 250 characters in the session, then page 1 held and an
    // INSERT … SELECT of 204 more): 3218 after three rounds of retries, about 6.5 s; the AutoNumbers drawn and the rows
    // counted before the refusal kept, the counter one ahead of the row count, the rows gone, the slot two higher. The
    // pages the undone rows took are in neither global map, held by the session: its close with page 1 free gives them
    // to the free map, and with page 1 still held — three more rounds — leaves them in neither, the leak ACE's close
    // leaves too, which a compact collects.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_INSERT_SELECT_refused_page_1_beside_a_run_it_holds_fails_after_three_rounds_and_holds_its_pages_to_close(
        bool heldAtClose)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var control = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-control-");
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        foreach (string path in new[] { control.Path, copy.Path })
            using (JetDatabase earlier = JetDatabase.Open(path, JetOpenMode.Default))
            {
                var setup = new QueryEngine(earlier);
                setup.ExecuteNonQuery("CREATE TABLE S (Id LONG, Txt TEXT(50))");
                for (int i = 1; i <= 204; i++) setup.ExecuteNonQuery($"INSERT INTO S (Id, Txt) VALUES ({i}, 'row {i}')");
            }
        const string create = "CREATE TABLE W (Id AUTOINCREMENT PRIMARY KEY, Wide TEXT(250))";
        const string first = "INSERT INTO W (Wide) SELECT TOP 100 String(250, 'x') FROM S ORDER BY Id";
        JetFormatBase format = FormatOf(copy.Path);
        using (JetDatabase session = JetDatabase.Open(control.Path, JetOpenMode.Default))
        {
            var engine = new QueryEngine(session);
            engine.ExecuteNonQuery(create);
            Assert.Equal(100, engine.ExecuteNonQuery(first));
        }

        JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var statements = new QueryEngine(database);
        statements.ExecuteNonQuery(create);
        Assert.Equal(100, statements.ExecuteNonQuery(first));
        Assert.NotEqual(0u, database.Channel.Allocator.State.Bits);   // the session holds a run it has partly used
        TestDatabases.AwaitDeferredWrite(database);   // the file has the INSERT … SELECT about 500 ms after it
        int tdef = database.Catalog.FindTable("W")!.DefinitionPage;
        int holder = MapHolder(copy.Path, format);
        HashSet<int> free = MapPages(copy.Path, format.FreePagesMapPointerOffset);
        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, holder);
        byte[] page1 = ReadRaw(copy.Path, holder, format);
        (int counter, int rows, int slot) = (LastAutoNumber(copy.Path, tdef), RowCount(copy.Path, tdef), Slot(copy.Path, LibRedUser));

        var wait = Stopwatch.StartNew();
        var refused = Assert.Throws<InvalidOperationException>(
            () => statements.ExecuteNonQuery("INSERT INTO W (Wide) SELECT String(250, 'y') FROM S"));
        wait.Stop();
        Assert.Equal(CurrentlyLocked, refused.Message);
        Assert.InRange(wait.ElapsedMilliseconds, 6000, 15_000);

        // The AutoNumbers are written inside the statement; the counts its failure keeps about 500 ms after it.
        TestDatabases.AwaitDeferredWrite(database, holder);
        int drawn = LastAutoNumber(copy.Path, tdef) - counter;
        Assert.True(drawn > 1, $"The INSERT … SELECT drew {drawn} AutoNumbers before it was refused.");
        Assert.Equal(rows + drawn - 1, RowCount(copy.Path, tdef));
        Assert.Equal(slot + 2, Slot(copy.Path, LibRedUser));
        Assert.Equal(page1, ReadRaw(copy.Path, holder, format));
        Assert.Equal(free.Order(), MapPages(copy.Path, format.FreePagesMapPointerOffset).Order());
        Assert.Equal(100, Convert.ToInt32(statements.ExecuteQuery("SELECT COUNT(*) FROM W").Rows.Single()[0], System.Globalization.CultureInfo.InvariantCulture));
        LibRed.Core.Tests.TestDatabases.AssertPageOwnership(database);

        if (!heldAtClose) ReleaseExclusive(other, holder);
        database.Dispose();
        if (heldAtClose) ReleaseExclusive(other, holder);
        Assert.Equal((heldAtClose ? free : MapPages(control.Path, format.FreePagesMapPointerOffset)).Order(),
            MapPages(copy.Path, format.FreePagesMapPointerOffset).Order());
        Assert.Empty(MapPages(copy.Path, format.ReleasedPagesMapPointerOffset));
        using JetDatabase reopened = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        LibRed.Core.Tests.TestDatabases.AssertPageOwnership(reopened);
    }

    // An UPDATE replacing a chained memo with a new chain, page 1 held by another user past the retries, as ACE 16 met it
    // (measured: UPDATE LockT SET Notes = Left(Notes, 2500) & 'zz' WHERE Id = 7, the session's first statement): 3218
    // after one round of retries, about 2.2 s, nothing written — no page, no slot; once page 1 is let go the same UPDATE
    // goes ahead.
    [Fact]
    public void An_UPDATE_replacing_a_chained_memo_refused_page_1_fails_after_one_round_writing_nothing()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using (JetDatabase earlier = JetDatabase.Open(copy.Path, JetOpenMode.Default))
        {
            var setup = new QueryEngine(earlier);
            setup.ExecuteNonQuery("CREATE TABLE LockT (Id LONG PRIMARY KEY, Notes MEMO)");
            for (int i = 1; i <= 8; i++)
                setup.ExecuteNonQuery($"INSERT INTO LockT (Id, Notes) VALUES ({i}, @n)",
                    new Dictionary<string, object?> { ["@n"] = new string((char)('a' + i), 3000) });
        }

        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        JetFormatBase format = FormatOf(copy.Path);
        int holder = MapHolder(copy.Path, format);
        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, holder);
        byte[] file = ReadFile(copy.Path);

        const string update = "UPDATE LockT SET Notes = Left(Notes, 2500) & 'zz' WHERE Id = 7";
        var wait = Stopwatch.StartNew();
        var refused = Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery(update));
        wait.Stop();
        Assert.Equal(CurrentlyLocked, refused.Message);
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 4000);
        Assert.Equal(file, ReadFile(copy.Path));

        ReleaseExclusive(other, holder);
        Assert.Equal(1, engine.ExecuteNonQuery(update));
        Assert.Equal(new string('h', 2500) + "zz", engine.ExecuteQuery("SELECT Notes FROM LockT WHERE Id = 7").Rows.Single()[0]);
        TestDatabases.AwaitDeferredWrite(database);   // the SELECT's byte on the chain goes about 500 ms after it
        AssertNothingLocked(other, copy.Path);
        LibRed.Core.Tests.TestDatabases.AssertPageOwnership(database);
    }

    private static byte[] ReadFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        byte[] bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    // Once a statement of the transaction has grown or converted the free map — the file passing the pages its record
    // covers — the maps cannot be split from the rest of its change, and page 1 is written and let go only by the
    // COMMIT (locking.md §8.3): not after that statement, not after one that leaves the maps as they were, which reads
    // and compares nothing of them (PageChannel.PublishAheadOfCommit), and not after one that takes more pages.
    [Fact]
    public void In_a_transaction_a_free_map_grown_is_held_to_COMMIT_through_the_statements_that_follow()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-alloclock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        CreateTwoRowsWithMemo(engine, database);
        JetFormatBase format = FormatOf(copy.Path);
        int holder = MapHolder(copy.Path, format);
        byte[] map = ReadRaw(copy.Path, holder, format);
        (int start, int offset, int length) = FreeRecord(map, copy.Path, format);
        int covered = start + Storage.UsageMap.InlineBits(map.AsSpan(offset, length), format).Length * 8;
        using JetLockFile other = OtherUserOf(copy.Path);

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        int rows = 2;
        // While the file stays inside what the record covers, each INSERT's run is written early and page 1 let go.
        while (database.Channel.PageCount <= covered)
        {
            Assert.True(rows < 20, $"The file has not passed {covered} pages after {rows - 2} long values.");
            TestDatabases.AwaitPageFree(copy.Path, holder);
            map = ReadRaw(copy.Path, holder, format);
            engine.ExecuteNonQuery("INSERT INTO T (A, M) VALUES ('more', @m)", LongMemo);
            rows++;
        }

        void AssertHeld(string after)
        {
            Thread.Sleep(TestDatabases.DeferredWriteBound);   // what the statement writes early has gone out by now
            Assert.True(map.AsSpan().SequenceEqual(ReadRaw(copy.Path, holder, format)), $"Page {holder} was written after {after}.");
            Assert.False(ExclusiveIsFree(other, holder), $"Page {holder} was let go after {after}.");
        }
        AssertHeld("the INSERT that grew the map");
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE T SET A = 'one!' WHERE Id = 1"));
        AssertHeld("an UPDATE in place");
        engine.ExecuteNonQuery("INSERT INTO T (A, M) VALUES ('more', @m)", LongMemo);
        rows++;
        AssertHeld("an INSERT that took more pages");

        engine.ExecuteNonQuery("COMMIT");
        AssertNothingLocked(other, copy.Path);
        Assert.False(map.AsSpan().SequenceEqual(ReadRaw(copy.Path, holder, format)), $"The COMMIT did not write page {holder}.");
        Assert.Equal(rows, Ids(engine).Length);
        Assert.Equal(MemoLength, MemoLengthOf(engine, rows));
        LibRed.Core.Tests.TestDatabases.AssertPageOwnership(database);
    }

    private const int LibRedUser = 1;

    // Long enough to need more pages than one run of 32 holds, so the INSERT reserves a new run inside the transaction.
    private const int MemoLength = 160_000;

    private static Dictionary<string, object?> LongMemo => new() { ["@m"] = new string('m', MemoLength) };

    private static int MemoLengthOf(QueryEngine engine, int id) =>
        ((string)engine.ExecuteQuery($"SELECT M FROM T WHERE Id = {id}").Rows.Single()[0]!).Length;

    // As CreateTwoRows, with a long-value column.
    private static (int Tdef, int Data) CreateTwoRowsWithMemo(QueryEngine engine, JetDatabase database)
    {
        engine.ExecuteNonQuery("CREATE TABLE T (Id AUTOINCREMENT PRIMARY KEY, A TEXT(20), M MEMO)");
        engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('one')");
        engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('two')");
        return database.ReadConsistent(() =>
        {
            var table = database.OpenTable("T");
            return (table.Definition.DefinitionPage, table.Rows().WithIds().Select(r => r.Id.Page).Distinct().Single());
        });
    }

    // The pages set in the global map whose page-0 pointer is at pointerOffset, read on a channel of its own.
    private static HashSet<int> MapPages(string path, int pointerOffset)
    {
        using PageChannel channel = PageChannel.Open(path, JetOpenMode.Read);
        (_, _, byte[] holder, Pages.DataPage.RowSlot slot) = LibRed.Core.Tests.TestDatabases.GlobalMap(channel, pointerOffset);
        return [.. Storage.UsageMap.PagesInRecord(channel, holder.AsSpan(slot.Offset, slot.Length), null, "A global map")];
    }

    // The page holding the global free-pages map (page 1, as ACE creates it).
    private static int MapHolder(string path, JetFormatBase format) =>
        Pages.DatabaseDefinitionPage.ReadMapPointer(ReadRaw(path, 0, format), format.FreePagesMapPointerOffset, format).Page;

    // The global free-pages map's record on its holder page: its first page, and where it lies on the page.
    private static (int Start, int Offset, int Length) FreeRecord(byte[] holder, string path, JetFormatBase format)
    {
        (int row, int page) = Pages.DatabaseDefinitionPage.ReadMapPointer(ReadRaw(path, 0, format), format.FreePagesMapPointerOffset, format);
        var parsed = new Pages.DataPage();
        parsed.Read(new PageBuffer(holder, page), format);
        Pages.DataPage.RowSlot slot = parsed.Rows[row];
        Assert.Equal(UsageMapType.Inline, Storage.UsageMap.RecordType(holder.AsSpan(slot.Offset, slot.Length)));
        return (Storage.UsageMap.StartPage(holder.AsSpan(slot.Offset, slot.Length), format), slot.Offset, slot.Length);
    }

    // A page's bytes as the other user wrote them: its own number, repeated.
    private static byte[] Marked(int page, JetFormatBase format)
    {
        byte[] bytes = new byte[format.PageSize];
        for (int i = 0; i + 4 <= bytes.Length; i += 4) BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(i), page | 0x5A000000);
        return bytes;
    }

    // CREATE TABLE T with an AutoNumber key and two rows, which share a data page; returns its definition page and that
    // data page.
    private static (int Tdef, int Data) CreateTwoRows(QueryEngine engine, JetDatabase database)
    {
        engine.ExecuteNonQuery("CREATE TABLE T (Id AUTOINCREMENT PRIMARY KEY, A TEXT(20))");
        engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('one')");
        engine.ExecuteNonQuery("INSERT INTO T (A) VALUES ('two')");
        return database.ReadConsistent(() =>
        {
            var table = database.OpenTable("T");
            return (table.Definition.DefinitionPage, table.Rows().WithIds().Select(r => r.Id.Page).Distinct().Single());
        });
    }

    private static int[] Ids(QueryEngine engine) =>
        [.. engine.ExecuteQuery("SELECT Id FROM T ORDER BY Id").Rows.Select(r => (int)r[0]!)];

    private static Thread OnOwnThread(Action work)
    {
        var thread = new Thread(() => work()) { IsBackground = true };
        thread.Start();
        return thread;
    }

    private static JetLockFile OtherUserOf(string databasePath) =>
        JetLockFile.Open(JetLockFile.PathFor(databasePath)!, createIfMissing: false);

    // The other user's exclusive lock on a page nobody holds. The connection's last statement on its own holds the
    // pages it wrote, and a transaction's the definition page and page 1 of its early write, until its deferred write
    // has gone out, about 500 ms after it (measured, locking.md §8.2): a test that takes one of them waits that out
    // first, and says so (TestDatabases.AwaitDeferredWrite, AwaitPageFree).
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

    // Nothing is locked, now. After a statement on its own that is so once its deferred write has gone out, about
    // 500 ms after it (measured, locking.md §8.2): a test waits that out first, and says so
    // (TestDatabases.AwaitDeferredWrite).
    private static void AssertNothingLocked(JetLockFile other, string path)
    {
        for (int page = 0; page < PageCount(path); page++)
            Assert.True(ExclusiveIsFree(other, page), $"Page {page} is still locked.");
    }

    private static int PageCount(string path) => (int)(new FileInfo(path).Length / FormatOf(path).PageSize);

    private static JetFormatBase FormatOf(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return JetFormatBase.Detect(stream);
    }

    private static byte[] ReadRaw(string path, int page, JetFormatBase format)
    {
        byte[] bytes = new byte[format.PageSize];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        stream.Seek((long)page * format.PageSize, SeekOrigin.Begin);
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static void WriteRaw(string path, int page, byte[] bytes, JetFormatBase format)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        stream.Seek((long)page * format.PageSize, SeekOrigin.Begin);
        stream.Write(bytes);
    }

    private static int LastAutoNumber(string path, int tdef)
    {
        JetFormatBase format = FormatOf(path);
        return BinaryPrimitives.ReadInt32LittleEndian(ReadRaw(path, tdef, format).AsSpan(format.TdefLastAutoNumberOffset));
    }

    private static void WriteLastAutoNumber(string path, int tdef, int value)
    {
        JetFormatBase format = FormatOf(path);
        byte[] page = ReadRaw(path, tdef, format);
        BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(format.TdefLastAutoNumberOffset), value);
        WriteRaw(path, tdef, page, format);
    }

    private static int RowCount(string path, int tdef)
    {
        JetFormatBase format = FormatOf(path);
        return BinaryPrimitives.ReadInt32LittleEndian(ReadRaw(path, tdef, format).AsSpan(format.TdefRowCountOffset));
    }

    // The other user's statement on the table, as ACE writes one: the definition page locked, its AutoNumber counter set
    // and its row count moved, its slot moved, the page let go.
    private static void OtherUserCounts(JetLockFile other, string path, int tdef, int lastAutoNumber, int rowsChange)
    {
        // It waits out the early write of the connection's INSERT, which holds the definition page about 500 ms on.
        TestDatabases.AwaitPageFree(path, tdef);
        HoldExclusive(other, tdef);
        JetFormatBase format = FormatOf(path);
        byte[] page = ReadRaw(path, tdef, format);
        BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(format.TdefLastAutoNumberOffset), lastAutoNumber);
        BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(format.TdefRowCountOffset),
            BinaryPrimitives.ReadInt32LittleEndian(page.AsSpan(format.TdefRowCountOffset)) + rowsChange);
        WriteRaw(path, tdef, page, format);
        WriteSlot(path, OtherUser, (ushort)(Slot(path, OtherUser) + 1));
        ReleaseExclusive(other, tdef);
    }

    // The definition page as the file has it is the page as it was but for the AutoNumber counter, now at
    // lastAutoNumber: no row count, no index count, nothing else.
    private static void AssertOnlyAutoNumberMoved(byte[] before, byte[] after, int lastAutoNumber, JetFormatBase format)
    {
        Assert.Equal(lastAutoNumber, BinaryPrimitives.ReadInt32LittleEndian(after.AsSpan(format.TdefLastAutoNumberOffset)));
        byte[] expected = (byte[])before.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(expected.AsSpan(format.TdefLastAutoNumberOffset), lastAutoNumber);
        Assert.Equal(expected, after);
    }

    private static int Slot(string path, int user)
    {
        JetFormatBase format = FormatOf(path);
        return BinaryPrimitives.ReadUInt16LittleEndian(
            ReadRaw(path, 0, format).AsSpan(format.CommitByteTableOffset + user * format.CommitByteSlotSize));
    }

    private static void WriteSlot(string path, int user, ushort value)
    {
        JetFormatBase format = FormatOf(path);
        byte[] bytes = new byte[sizeof(ushort)];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, value);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        stream.Seek(format.CommitByteTableOffset + user * format.CommitByteSlotSize, SeekOrigin.Begin);
        stream.Write(bytes);
    }
}
