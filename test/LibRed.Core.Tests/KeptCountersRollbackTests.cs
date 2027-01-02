using System.Buffers.Binary;
using LibRed.IO;
using Xunit;

namespace LibRed.Core.Tests;

// The counters a transaction keeps through its rollback (PageChannel.KeepThroughRollback) are that transaction's: a
// rollback that fails to write them does not leave them for the channel's next transaction to write.
public class KeptCountersRollbackTests
{
    private const int MSysObjectsDefinitionPage = 2;

    [Fact]
    public void A_rollback_that_fails_to_write_its_kept_counters_does_not_leave_them_to_the_next_transaction()
    {
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-keptcounters-");
        var locks = new FailOnDemandLockManager();
        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Default, locks: locks);
        int offset = channel.Format.TdefLastAutoNumberOffset;
        int Counter() => BinaryPrimitives.ReadInt32LittleEndian(channel.ReadPage(MSysObjectsDefinitionPage).Span[offset..]);
        int original = Counter();

        channel.BeginTransaction();
        channel.KeepThroughRollback(MSysObjectsDefinitionPage, offset, original + 5);
        locks.FailNext = true;
        Assert.Throws<IOException>(() => channel.RollbackTransaction());
        Assert.False(locks.FailNext);   // the rollback's write of the counter is what failed
        Assert.False(channel.InTransaction);
        Assert.Equal(original, Counter());

        // A transaction that drew nothing rolls back writing nothing.
        channel.BeginTransaction();
        channel.RollbackTransaction();
        Assert.Equal(original, Counter());
    }

    private sealed class FailOnDemandLockManager : ILockManager
    {
        public bool FailNext { get; set; }
        public void EnterShared(int page) { }
        public void ExitShared(int page) { }
        public void EnterExclusive(int page)
        {
            if (!FailNext) return;
            FailNext = false;
            throw new IOException("Injected publication failure.");
        }
        public void ExitExclusive(int page) { }
    }
}
