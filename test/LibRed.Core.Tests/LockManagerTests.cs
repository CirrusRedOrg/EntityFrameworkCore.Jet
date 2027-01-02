using LibRed.IO;
using Xunit;

namespace LibRed.Core.Tests;

public class LockManagerTests
{
    // How long to wait for the other thread to get in when it should. Only a failing test waits this long, so it is
    // generous: a busy CI runner can take seconds to schedule the thread.
    private const int Patience = 30_000;

    [Fact]
    public void Multiple_readers_hold_the_same_page_concurrently()
    {
        // A second reader on another thread enters while the first still holds the page (readers don't exclude
        // readers). The locks are operation-scoped, so a single thread never nests two acquisitions on one page.
        var m = new MonitorLockManager();
        m.EnterShared(5);
        try
        {
            var secondEntered = new ManualResetEventSlim();
            Thread t = StartThread(() => { m.EnterShared(5); m.ExitShared(5); secondEntered.Set(); });
            Assert.True(secondEntered.Wait(Patience)); // not blocked by the first reader
            t.Join(Patience);
        }
        finally { m.ExitShared(5); }
    }

    [Fact]
    public void A_writer_blocks_a_reader_of_the_same_page_until_released()
    {
        var m = new MonitorLockManager();
        m.EnterExclusive(5);

        var readerStarted = new ManualResetEventSlim();
        var readerEntered = new ManualResetEventSlim();
        Thread reader = StartThread(() => { readerStarted.Set(); m.EnterShared(5); m.ExitShared(5); readerEntered.Set(); });

        Assert.True(readerStarted.Wait(Patience));
        Assert.False(readerEntered.Wait(250)); // the writer holds the page, so the reader can't enter
        m.ExitExclusive(5);
        Assert.True(readerEntered.Wait(Patience)); // released — the reader proceeds
        reader.Join(Patience);
    }

    // A thread of its own rather than Task.Run: the thread pool is shared with every test running in parallel, and
    // can leave a queued item waiting longer than any sensible timeout.
    private static Thread StartThread(Action body)
    {
        var thread = new Thread(() => body()) { IsBackground = true };
        thread.Start();
        return thread;
    }

    [Fact]
    public void Locks_on_different_pages_do_not_block_each_other()
    {
        var m = new MonitorLockManager();
        m.EnterExclusive(1);
        m.EnterExclusive(2); // different page → independent, does not block
        m.ExitExclusive(2);
        m.ExitExclusive(1);
    }

    [Fact]
    public void Acquire_returns_one_shared_manager_per_path_and_frees_it_on_last_release()
    {
        MonitorLockManager a = MonitorLockManager.Acquire(@"C:\dir\db.accdb");
        MonitorLockManager b = MonitorLockManager.Acquire(@"C:\dir\db.accdb");
        Assert.Same(a, b);

        // Two acquisitions → two releases; a fresh acquire after that is a new manager (the old was disposed).
        MonitorLockManager.Release(@"C:\dir\db.accdb");
        MonitorLockManager.Release(@"C:\dir\db.accdb");
        Assert.NotSame(a, MonitorLockManager.Acquire(@"C:\dir\db.accdb"));
        MonitorLockManager.Release(@"C:\dir\db.accdb");
    }

    // Paths differing only in case name one file where file names are case-insensitive (Windows, macOS) and two on
    // Linux, and the manager follows the file (FileIdentity): sharing one there would pool two files' pages.
    [Fact]
    public void Paths_differing_in_case_share_a_manager_only_where_file_names_ignore_case()
    {
        MonitorLockManager a = MonitorLockManager.Acquire(@"C:\dir\case.accdb");
        MonitorLockManager b = MonitorLockManager.Acquire(@"C:\dir\CASE.accdb");
        try
        {
            if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
                Assert.Same(a, b);
            else
                Assert.NotSame(a, b);
        }
        finally
        {
            MonitorLockManager.Release(@"C:\dir\case.accdb");
            MonitorLockManager.Release(@"C:\dir\CASE.accdb");
        }
    }

    [Fact]
    public void PageChannel_reads_and_writes_correctly_under_a_lock_manager()
    {
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "libred-locked-");
        try
        {
            using var channel = PageChannel.Open(path, JetOpenMode.Default, locks: new MonitorLockManager());

            var page = channel.ReadPage(1).Span.ToArray();
            page[10] ^= 0xFF;

            channel.BeginTransaction();
            channel.WritePage(1, page);
            Assert.Equal(page[10], channel.ReadPage(1).Span[10]); // read-your-write under the lock seams
            channel.RollbackTransaction();

            Assert.NotEqual(page[10], channel.ReadPage(1).Span[10]); // rollback restored the original
        }
        finally { TemporaryDatabase.Delete(path); }
    }
}
