using LibRed.IO;
using Xunit;

namespace LibRed.Core.Tests;

// A connection's record of which of its owners holds each lock (LockLedger, docs/format/locking.md §11.1): a hold moves
// between owners with no lock call, and is let go with the owner it is in. "The other user" is a second JetLockFile
// handle as user 2, which conflicts with LibRed's own exactly as another process's would.
public class LockLedgerTests
{
    private const string WindowsOnly = "Lock-file locking is Windows-only for now.";
    private const int OtherUser = 2;

    [Fact]
    public void A_hold_moved_to_another_owner_keeps_its_lock_and_goes_with_that_owner()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-ledger-");
        using JetUserRegistration registration = Connect(copy.Path);
        using JetLockFile other = OtherUserOf(copy.Path);
        var ledger = new LockLedger(registration);
        var frame = new LockOwner();
        var batch = new LockOwner();

        Hold hold = ledger.Take(frame, JetLockRegion.WriteRead, 5, exclusive: true, JetLockPurpose.PageWrite, out bool newlyTaken)!;
        Assert.True(newlyTaken);
        ledger.Take(frame, JetLockRegion.WriteRead, 6, exclusive: true, JetLockPurpose.PageWrite, out _);

        ledger.Move(hold, batch);
        ledger.ReleaseAll(frame, newestFirst: true);
        Assert.False(ExclusiveIsFree(other, 5));
        Assert.True(ExclusiveIsFree(other, 6));

        ledger.MoveAll(batch, ledger.Transaction);
        Assert.Equal(0, ledger.Count(batch));
        Assert.False(ExclusiveIsFree(other, 5));
        ledger.ReleaseAll(ledger.Transaction, newestFirst: false);
        Assert.True(ExclusiveIsFree(other, 5));
        Assert.Throws<InvalidOperationException>(() => ledger.Move(hold, batch));
        Assert.Throws<InvalidOperationException>(() => ledger.Release(hold));   // a lock let go once is let go once
    }

    [Fact]
    public void Two_owners_holding_one_lock_keep_it_until_both_let_go()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-ledger-");
        using JetUserRegistration registration = Connect(copy.Path);
        using JetLockFile other = OtherUserOf(copy.Path);
        var ledger = new LockLedger(registration);
        var frame = new LockOwner();

        ledger.Take(frame, JetLockRegion.WriteRead, 5, exclusive: true, JetLockPurpose.PageWrite, out bool first);
        ledger.Take(ledger.Rows, JetLockRegion.WriteRead, 5, exclusive: true, JetLockPurpose.PageWrite, out bool second);
        Assert.True(first);
        Assert.False(second);   // joined

        var pageLock = new HeldLock(JetLockRegion.WriteRead, 5, Exclusive: true);
        Assert.True(ledger.Release(ledger.Rows, pageLock));
        Assert.False(ledger.Holds(ledger.Rows, pageLock));
        Assert.False(ExclusiveIsFree(other, 5));
        Assert.False(ledger.Release(ledger.Rows, pageLock));
        ledger.ReleaseAll(frame, newestFirst: true);
        Assert.True(ExclusiveIsFree(other, 5));
    }

    [Fact]
    public void A_detached_hold_stays_locked_until_it_is_let_go()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-ledger-");
        using JetUserRegistration registration = Connect(copy.Path);
        using JetLockFile other = OtherUserOf(copy.Path);
        var ledger = new LockLedger(registration);
        var frame = new LockOwner();
        ledger.Take(frame, JetLockRegion.WriteRead, 5, exclusive: true, JetLockPurpose.PageWrite, out _);

        Hold[] detached = ledger.Detach(frame);
        Assert.Equal(0, ledger.Count(frame));
        Assert.False(ExclusiveIsFree(other, 5));
        ledger.Release(Assert.Single(detached));
        Assert.True(ExclusiveIsFree(other, 5));
    }

    [Fact]
    public void A_recorded_hold_locks_nothing_and_its_release_unlocks_nothing()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-ledger-");
        using JetUserRegistration registration = Connect(copy.Path);
        using JetLockFile other = OtherUserOf(copy.Path);
        var ledger = new LockLedger(registration);
        var frame = new LockOwner();

        Hold recorded = ledger.Record(frame, JetLockRegion.WriteRead, 5, exclusive: true);
        Assert.False(recorded.Locked);
        Assert.True(ExclusiveIsFree(other, 5));
        ledger.Take(frame, JetLockRegion.WriteRead, 5, exclusive: true, JetLockPurpose.PageWrite, out bool newlyTaken);
        Assert.True(newlyTaken);   // the record held no lock to join

        ledger.Release(recorded);
        Assert.False(ExclusiveIsFree(other, 5));
        ledger.ReleaseAll(frame, newestFirst: true);
        Assert.True(ExclusiveIsFree(other, 5));
    }

    [Fact]
    public void Letting_go_of_several_holds_goes_on_past_one_that_fails_and_reports_it()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-ledger-");
        using JetUserRegistration registration = Connect(copy.Path);
        using JetLockFile other = OtherUserOf(copy.Path);
        var ledger = new LockLedger(registration);
        var frame = new LockOwner();
        Hold first = ledger.Take(frame, JetLockRegion.WriteRead, 5, exclusive: true, JetLockPurpose.PageWrite, out _)!;
        Hold second = ledger.Take(frame, JetLockRegion.WriteRead, 6, exclusive: true, JetLockPurpose.PageWrite, out _)!;
        ledger.Release(first);

        Assert.Throws<InvalidOperationException>(() => ledger.Release([first, second]));
        Assert.True(ExclusiveIsFree(other, 6));
        Assert.Equal(0, ledger.Count(frame));
    }

    [Fact]
    public void An_owner_lets_its_holds_go_the_oldest_first_or_the_newest_first()
    {
        var ledger = new LockLedger(user: null);
        foreach (bool newestFirst in (bool[])[false, true])
        {
            var owner = new LockOwner();
            foreach (int page in (int[])[10, 20, 30])
                ledger.Take(owner, JetLockRegion.TableRead, page, exclusive: false, JetLockPurpose.Table, out _);
            var order = new List<int>();
            ledger.ReleaseAll(owner, newestFirst, hold =>
            {
                order.Add(hold.Lock.Page);
                return true;
            });
            Assert.Equal(newestFirst ? [30, 20, 10] : [10, 20, 30], order);
            Assert.Equal(0, ledger.Count(owner));
        }
    }

    [Fact]
    public void A_hold_taken_before_another_goes_before_it_while_that_one_is_still_the_owners()
    {
        var ledger = new LockLedger(user: null);
        var result = new LockOwner();
        Hold first = ledger.Take(result, JetLockRegion.TableRead, 10, exclusive: false, JetLockPurpose.Table, out bool newlyTaken)!;
        Assert.False(newlyTaken);   // no registered user: recorded, nothing locked
        Assert.False(first.Locked);
        ledger.Take(result, JetLockRegion.TableRead, 20, exclusive: false, JetLockPurpose.Table, out _);
        ledger.Take(result, JetLockRegion.TableRead, 30, exclusive: false, JetLockPurpose.Table, out _, before: first);
        Assert.Equal([30, 10, 20], ledger.Snapshot(result).Select(l => l.Page));
        Assert.Equal([10, 20], ledger.Snapshot(result, from: 1).Select(l => l.Page));

        ledger.Move(first, ledger.Statement);
        ledger.Take(result, JetLockRegion.TableRead, 40, exclusive: false, JetLockPurpose.Table, out _, before: first);
        Assert.Equal([30, 20, 40], ledger.Snapshot(result).Select(l => l.Page));
    }

    private static JetUserRegistration Connect(string path) =>
        JetUserRegistration.Connect(path, ace: true, readOnly: false, () => File.ReadAllBytes(path)[0xE00..0x1000], out _)!;

    private static JetLockFile OtherUserOf(string databasePath) =>
        JetLockFile.Open(JetLockFile.PathFor(databasePath)!, createIfMissing: false);

    private static bool ExclusiveIsFree(JetLockFile other, int page)
    {
        (long offset, long length) = JetLockLayout.ExclusiveRange(JetLockRegion.WriteRead, page, OtherUser);
        if (!other.TryLock(offset, length)) return false;
        other.Unlock(offset, length);
        return true;
    }
}
