using LibRed.Data;
using Xunit;

namespace LibRed.Ado.Tests;

// Concurrent behaviour of EF Core's migration lock on LibRed.
//
// Written while diagnosing why MigrationsInfrastructureLibRedTest hangs. The hang is real, and it is in
// JetHistoryRepository.AcquireDatabaseLock's unbounded `while (true)` retry — but these tests establish that
// the engine underneath it is NOT the cause: N connections contending for the lock all acquire and release
// cleanly, and a lock released by one connection is immediately takeable by another.
//
// They matter because that retry loop has no timeout: anything that stops the guarded INSERT reporting 1
// turns Migrate() into a permanent hang rather than a test failure. These pin the engine side of that
// contract so a future regression shows up here, bounded, instead of as a hung suite.
public class MigrationLockConcurrencyTests
{
    private const string Acquire = """
        INSERT INTO `__EFMigrationsLock` (`Id`, `Timestamp`)
        SELECT 1, '2024-01-02 03:04:05+00:00' FROM (SELECT COUNT(*) FROM `#Dual`)
        WHERE NOT EXISTS (SELECT * FROM `__EFMigrationsLock` WHERE `Id` = 1);
        SELECT @@ROWCOUNT;
        """;

    private const string Release = "DELETE FROM `__EFMigrationsLock`;";

    private static string NewStore(string tag)
    {
        string path = TemporaryDatabase.CopyPath(
            Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), tag);
        using LibRedConnection c = Open(path);
        Exec(c, "CREATE TABLE `#Dual` (`ID` LONG NOT NULL PRIMARY KEY)");
        Exec(c, "INSERT INTO `#Dual` (`ID`) VALUES (1)");
        Exec(c, """
            CREATE TABLE `__EFMigrationsLock` (
                `Id` INTEGER NOT NULL CONSTRAINT `PK___EFMigrationsLock` PRIMARY KEY,
                `Timestamp` TEXT NOT NULL
            );
            """);
        return path;
    }

    // The shape of Can_apply_second_migration_in_parallel: several connections racing for one lock. Every one
    // must eventually win — a thread that can never acquire is exactly what hangs Migrate() forever.
    [Fact]
    public void Every_contending_connection_eventually_acquires()
    {
        // A contender that has read the lock's row reads it as cached until its poll has seen the release, so it tries
        // for as long as a poll takes for each of the others, where forty tries 15 ms apart were enough when the
        // connections of a process shared one cache. And one whose NOT EXISTS read the table before the winner's row
        // was written, and which then meets that row's key under the index page's lock, is refused as a duplicate and
        // has lost the round. ACE 16 (measured, these statements, two connections of one process: the second's acquire
        // right behind the first's fails with 3022; after the release it takes nothing one second on, and acquires
        // seven seconds on).
        const int threads = 8;
        TimeSpan patience = TimeSpan.FromSeconds(90);
        string path = NewStore("conc-");

        var won = new bool[threads];
        var failure = new string?[threads];
        var start = new Barrier(threads);

        var workers = new Thread[threads];
        for (int t = 0; t < threads; t++)
        {
            int id = t;
            workers[t] = new Thread(() =>
            {
                try
                {
                    using LibRedConnection c = Open(path);
                    start.SignalAndWait();
                    var trying = System.Diagnostics.Stopwatch.StartNew();
                    while (!won[id] && trying.Elapsed < patience)
                    {
                        bool acquired;
                        try { acquired = Convert.ToInt32(Scalar(c, Acquire)) == 1; }
                        catch (LibRedException lost) when (lost.InnerException is ConstraintViolationException) { acquired = false; }
                        if (acquired)
                        {
                            won[id] = true;
                            Exec(c, Release);   // release for the next contender
                        }
                        else
                        {
                            Thread.Sleep(15);
                        }
                    }
                }
                catch (Exception ex) { failure[id] = $"{ex.GetType().Name}: {ex.Message}"; }
            });
            workers[t].Start();
        }

        foreach (Thread w in workers)
            Assert.True(w.Join(TimeSpan.FromMinutes(2)), "a contending thread never finished");

        Assert.All(failure, f => Assert.Null(f));
        Assert.All(won, w => Assert.True(w, "a connection never acquired the lock"));

        using LibRedConnection after = Open(path);
        Assert.Equal(0, Convert.ToInt32(Scalar(after, "SELECT COUNT(*) FROM `__EFMigrationsLock`")));
    }

    // A lock released by one connection must become visible as free to a connection that was ALREADY OPEN when
    // the release happened — a view that never caught up would spin the retry loop forever against an empty table.
    // It catches up at the connection's poll, as an ACE connection's does; off Windows the connections share a cache
    // and see it at once. ACE 16 (measured, these tables and statements, two connections of one process, each INSERT
    // followed by another statement on its connection as here): b's acquire behind a's takes nothing; after a's
    // release b still counts one row, at once and one second on, and its acquire then takes nothing; seven seconds
    // on b counts none and acquires.
    [Fact]
    public void A_release_is_visible_to_an_already_open_connection()
    {
        string path = NewStore("rel-");
        using LibRedConnection a = Open(path);
        using LibRedConnection b = Open(path);   // opened before any lock traffic
        int Count() => Convert.ToInt32(Scalar(b, "SELECT COUNT(*) FROM `__EFMigrationsLock`"));

        Assert.Equal(1, Convert.ToInt32(Scalar(a, Acquire)));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(0, Convert.ToInt32(Scalar(b, Acquire)));   // b sees a's lock
            Exec(a, Release);
            var written = System.Diagnostics.Stopwatch.StartNew();
            while (Count() != 0)
            {
                Assert.True(written.Elapsed < TimeSpan.FromSeconds(2), "b did not see a's release");
                Thread.Sleep(20);
            }
            Assert.Equal(1, Convert.ToInt32(Scalar(b, Acquire)));   // and can now take it
            return;
        }

        Assert.Equal(0, Convert.ToInt32(Scalar(b, Acquire)));   // b sees a's lock, written by a's next statement

        Exec(a, Release);
        Assert.Equal(1, Count());
        Assert.Equal(0, Convert.ToInt32(Scalar(b, Acquire)));

        // b's poll comes within its period, 5 seconds, of the release.
        var polled = System.Diagnostics.Stopwatch.StartNew();
        while (Count() != 0)
        {
            Assert.True(polled.Elapsed < TimeSpan.FromSeconds(6), "b did not see a's release within one poll");
            Thread.Sleep(50);
        }
        Assert.Equal(1, Convert.ToInt32(Scalar(b, Acquire)));   // and can now take it
    }

    private static LibRedConnection Open(string path)
    {
        var c = new LibRedConnection($"Data Source={path}");
        c.Open();
        return c;
    }

    private static void Exec(LibRedConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static object? Scalar(LibRedConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }
}
