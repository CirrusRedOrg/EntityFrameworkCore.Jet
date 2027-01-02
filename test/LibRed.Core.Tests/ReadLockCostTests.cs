using LibRed.Catalog;
using LibRed.IO;
using LibRed.Storage;
using Xunit;

namespace LibRed.Core.Tests;

// A table's read lock is worked out once for whatever holds it — a statement, or a result being read — and not again
// for each row fetched or each key sought under it (docs/format/locking.md §6.1): the reads below leave
// PageChannel.ReadLockLookups where it was, and another user sees the table's read byte held exactly as long as before.
public class ReadLockCostTests
{
    private const string WindowsOnly = "Lock-file locking is Windows-only for now.";
    private const int OtherUser = 2;
    private const int Rows = 40;

    [Fact]
    public void A_key_sought_for_a_result_being_read_allocates_no_more_than_one_sought_inside_a_statement()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);   // only a Jet user takes the lock out there
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-readcost-");
        using JetDatabase db = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        Fill(db);

        Table table = null!;
        OpenResult? result = db.ReadConsistent(() =>
        {
            table = db.OpenTable("ReadCost");
            return db.HandBackResult();
        });
        Assert.NotNull(result);
        IndexDef key = table.Definition.Indexes[0];
        result.BeginReading();

        // The same seeks, on the same table: read after the statement under its result, and inside a statement, which
        // holds the lock and allocates nothing for it. What the first allocates beyond the second is the lock's.
        object?[] values = new object?[2];
        long Seeks()
        {
            for (int warm = 0; warm < 2; warm++)
                for (int i = 0; i < Rows; i++)
                {
                    values[0] = i;
                    foreach (object?[] _ in table.SeekRows(key, values)) { }
                }
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < Rows; i++)
            {
                values[0] = i;
                foreach (object?[] _ in table.SeekRows(key, values)) { }
            }
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        (long underResult, long insideStatement) = Settled(() => (Seeks(), db.ReadConsistent(Seeks)));
        result.Dispose();
        Assert.InRange(underResult - insideStatement, -Rows * 8, Rows * 8);
    }

    [Fact]
    public void Another_user_sees_the_tables_read_byte_held_from_the_results_first_read_to_its_disposal()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-readcost-");
        using JetDatabase db = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        Fill(db);
        using JetLockFile other = JetLockFile.Open(JetLockFile.PathFor(copy.Path)!, createIfMissing: false);

        Table table = null!;
        OpenResult? result = db.ReadConsistent(() =>
        {
            table = db.OpenTable("ReadCost");
            return db.HandBackResult();
        });
        Assert.NotNull(result);
        IndexDef key = table.Definition.Indexes[0];
        int tdef = table.Definition.DefinitionPage;
        Assert.False(DesignLockIsFree(other, tdef));   // unread, the result holds it
        result.BeginReading();

        for (int i = 0; i < Rows; i++)
        {
            Assert.Single(table.SeekRows(key, [i, null]));
            Assert.False(DesignLockIsFree(other, tdef));
        }

        // The result covers the reads made under it, which hold nothing of their own: the byte goes with the result,
        // a read under it still going on or not.
        using (IEnumerator<object?[]> reading = table.SeekRows(key, [0, null]).GetEnumerator())
        {
            Assert.True(reading.MoveNext());
            Assert.False(DesignLockIsFree(other, tdef));
            result.Dispose();
            Assert.True(DesignLockIsFree(other, tdef));
        }
        Assert.True(DesignLockIsFree(other, tdef));

        // With nothing holding it, each read takes the byte for itself and lets it go.
        Assert.Single(table.SeekRows(key, [1, null]));
        Assert.True(DesignLockIsFree(other, tdef));
    }

    // Outside every statement, with no result of the connection being read: a row fetched takes the table's read lock
    // for itself, and pays for that lock alone — what the same fetch allocates inside a statement, which holds the lock,
    // and what taking and letting go of the lock allocates on its own.
    [Fact]
    public void A_row_fetched_outside_a_statement_with_nothing_covering_it_allocates_only_its_own_lock()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);   // only a Jet user takes the lock out there
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-readcost-");
        using JetDatabase db = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        Fill(db);
        Table table = db.OpenTable("ReadCost");
        RowId[] ids = [.. table.Rows().WithIds().Select(row => row.Id)];
        Assert.Equal(Rows, ids.Length);
        int tdef = table.Definition.DefinitionPage;
        string name = table.Name;

        long Each(Action<RowId> read)
        {
            for (int warm = 0; warm < 2; warm++)
                foreach (RowId id in ids) read(id);
            long before = GC.GetAllocatedBytesForCurrentThread();
            foreach (RowId id in ids) read(id);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Action<RowId> fetch = id => table.GetRow(id);
        Action<RowId> lockOnly = _ =>
        {
            table.Channel.LockTable(tdef, name, TableUse.Read, out OpenResult? held);
            held!.Dispose();
        };
        (long fetched, long lockAlone, long insideStatement) =
            Settled(() => (Each(fetch), Each(lockOnly), db.ReadConsistent(() => Each(fetch))));
        Assert.InRange(fetched - insideStatement - lockAlone, -Rows * 8, Rows * 8);
    }

    // A result's rows read by its caller pay for the reading once, not for each row: what following the reading costs a
    // row with no long-value lock to let go and no rollback to report is one field read (OpenResult.NextRow), and the
    // rows read through the result allocate what the same rows read directly allocate, plus the reading itself.
    [Fact]
    public void A_row_read_through_a_result_allocates_nothing_for_the_result()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-readcost-");
        using JetDatabase db = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        Fill(db);

        Table table = null!;
        OpenResult? result = db.ReadConsistent(() =>
        {
            table = db.OpenTable("ReadCost");
            return db.HandBackResult();
        });
        Assert.NotNull(result);
        object?[][] source = [.. table.Rows()];
        Assert.Equal(Rows, source.Length);

        long Read(IEnumerable<object?[]> rows, int take)
        {
            for (int warm = 0; warm < 2; warm++)
                foreach (object?[] _ in rows.Take(take)) { }
            long before = GC.GetAllocatedBytesForCurrentThread();
            foreach (object?[] _ in rows.Take(take)) { }
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        // The reading costs the same whether it reads one row or all of them.
        IEnumerable<object?[]> through = result.Rows(source);
        using IEnumerator<object?[]> keepOpen = through.GetEnumerator();   // the result stays held throughout
        (long one, long all) =
            Settled(() => (Read(through, 1) - Read(source, 1), Read(through, Rows) - Read(source, Rows)));
        Assert.Equal(one, all);
    }

    // A table whose read byte the open transaction holds — an INSERT's target — is read under that lock while the
    // transaction lasts. Once it has ended inside the statement, committed or rolled back, the next read of the table
    // takes the byte for the statement, which holds it to its end.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_table_read_under_its_transactions_lock_is_locked_for_the_statement_once_the_transaction_has_ended(bool commit)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-readcost-");
        using JetDatabase db = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        Fill(db);
        using JetLockFile other = JetLockFile.Open(JetLockFile.PathFor(copy.Path)!, createIfMissing: false);
        Table opened = db.OpenTable("ReadCost");
        int tdef = opened.Definition.DefinitionPage;
        RowId first = opened.Rows().WithIds().First().Id;
        Assert.True(DesignLockIsFree(other, tdef));

        db.WriteExclusive(() =>
        {
            db.BeginTransaction();
            Table table = db.BeginInsert("ReadCost");
            table.Insert([Rows, "one more"]);
            Assert.NotNull(table.GetRow(first));
            Assert.False(DesignLockIsFree(other, tdef));

            if (commit) db.Commit();
            else db.Rollback();
            Assert.True(DesignLockIsFree(other, tdef));   // the transaction's locks went with it

            Assert.NotNull(table.GetRow(first));
            Assert.False(DesignLockIsFree(other, tdef));
            return 0;
        });
        Assert.True(DesignLockIsFree(other, tdef));
    }

    // The measurements compared with each other, taken together until two takes in a row agree. The runtime compiles
    // a method again once it has run for a while, and the optimised code allocates less for the same reads (40 rows
    // fetched outside a statement: 18,800 bytes, then 14,960 from about a quarter of a second in; 14,960 from the start
    // with tiered compilation off). Measurements taken either side of that moment do not compare; two takes that agree
    // were both made on one side of it.
    private static T Settled<T>(Func<T> measure) where T : IEquatable<T>
    {
        T last = measure();
        for (int take = 0; take < 50; take++)
        {
            T next = measure();
            if (next.Equals(last)) return next;
            last = next;
        }
        return last;
    }

    private static void Fill(JetDatabase db)
    {
        db.CreateTable("ReadCost",
        [
            new ColumnSpec("Id", JetDataType.Int32, 4, IsFixedLength: true),
            new ColumnSpec("Name", JetDataType.Text, 50, IsFixedLength: false),
        ], primaryKey: ["Id"]);
        Table table = db.OpenTable("ReadCost");
        for (int i = 0; i < Rows; i++) table.Insert([i, "row " + i]);
    }

    // Whether the other user could take the table's design lock — ACE's single exclusive range in the table-read
    // region, which this connection's read byte refuses.
    private static bool DesignLockIsFree(JetLockFile other, int tdefPage)
    {
        (long offset, long length) = JetLockLayout.ExclusiveRange(JetLockRegion.TableRead, tdefPage, OtherUser);
        if (!other.TryLock(offset, length)) return false;
        other.Unlock(offset, length);
        return true;
    }
}
