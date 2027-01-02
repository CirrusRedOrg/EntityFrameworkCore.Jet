using System.Buffers.Binary;
using System.Text;
using LibRed.Catalog;
using LibRed.Formats;
using LibRed.IO;
using Xunit;

namespace LibRed.Core.Tests;

// LibRed writes its own page-0 commit slot around every batch of page writes, as ACE does (docs/format/locking.md §8.1):
// one existing page — the page, then the counter plus one; two or more — 00 00, the pages, the counter plus one; pages
// appended to the file before any of that. And it watches the other users' slots to notice their commits. "Another
// user" here is a raw handle on the file, writing what another process would.
public class CommitSlotProtocolTests
{
    private const string WindowsOnly = "Only a registered user writes a shared slot, and registration is Windows-only for now.";

    private static readonly JetFormatBase Format = TestDatabases.FormatOf(TestDatabases.NorthwindAccdb);
    private static readonly int TableBytes = Format.CommitByteTableUsers * Format.CommitByteSlotSize;

    [Fact]
    public void A_batch_of_two_existing_pages_writes_00_00_then_the_pages_then_the_counter_plus_one()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");
        int before = Slot(copy.Path, 1);
        var locks = new SlotRecorder(copy.Path, 1);

        using (var channel = PageChannel.Open(copy.Path, JetOpenMode.Default, locks: locks))
        {
            Assert.Equal(1, channel.UserNumber);
            channel.BeginTransaction();
            WriteMarker(channel, 5, 0x51);
            WriteMarker(channel, 6, 0x61);
            channel.CommitTransaction();

            Assert.Equal([5, 6], locks.Pages);
            Assert.Equal([0, 0], locks.Slots);
            Assert.Equal(before + 1, Slot(copy.Path, 1));
            Assert.Equal(before + 1, SlotInCache(channel, 1));
        }
    }

    [Fact]
    public void A_batch_of_one_existing_page_never_shows_00_00()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");
        int before = Slot(copy.Path, 1);
        var locks = new SlotRecorder(copy.Path, 1);

        using (var channel = PageChannel.Open(copy.Path, JetOpenMode.Default, locks: locks))
        {
            WriteMarker(channel, 5, 0x51);   // outside a transaction: a batch of its own
            Assert.Equal([before], locks.Slots);
            Assert.Equal(before + 1, Slot(copy.Path, 1));

            channel.BeginTransaction();
            WriteMarker(channel, 6, 0x61);
            channel.CommitTransaction();
            Assert.Equal([before, before + 1], locks.Slots);
            Assert.Equal(before + 2, Slot(copy.Path, 1));
        }
    }

    [Fact]
    public void Appended_pages_are_written_before_the_slot_first_reads_00_00()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");
        int before = Slot(copy.Path, 1);
        var locks = new SlotRecorder(copy.Path, 1);

        using (var channel = PageChannel.Open(copy.Path, JetOpenMode.Default, locks: locks))
        {
            channel.BeginTransaction();
            WriteMarker(channel, 5, 0x51);
            WriteMarker(channel, 6, 0x61);
            int appended = channel.Allocator.Append();
            WriteMarker(channel, appended, 0x71);
            channel.CommitTransaction();

            Assert.Equal([appended, 5, 6], locks.Pages);
            Assert.Equal([before, 0, 0], locks.Slots);
            Assert.Equal(before + 1, Slot(copy.Path, 1));
        }
    }

    // New pages go first, the file grown over them by one byte written at the end of the highest before any is
    // written, and a page stepped over on the way — holding nothing — is never written (measured, ACE 16: an INSERT …
    // SELECT appending six pages wrote one byte at the last byte of the sixth, then the six, then 00 00 and the existing
    // pages; a user appending past another's reserved, unwritten pages wrote none of those).
    [Fact]
    public void New_pages_are_written_once_one_byte_has_grown_the_file_over_them_and_a_page_stepped_over_never()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");
        int before = Slot(copy.Path, 1);
        var locks = new SlotRecorder(copy.Path, 1);

        using (var channel = PageChannel.Open(copy.Path, JetOpenMode.Default, locks: locks))
        {
            channel.BeginTransaction();
            WriteMarker(channel, 5, 0x51);
            WriteMarker(channel, 6, 0x61);
            int first = channel.Allocator.Append(), steppedOver = channel.Allocator.Append(), last = channel.Allocator.Append();
            WriteMarker(channel, first, 0x71);
            WriteMarker(channel, last, 0x72);
            channel.CommitTransaction();

            Assert.Equal([first, last, 5, 6], locks.Pages);
            Assert.Equal([before, before, 0, 0], locks.Slots);
            Assert.All(locks.Lengths, length => Assert.Equal((long)(last + 1) * Format.PageSize, length));
            byte[] file = ReadShared(copy.Path);
            Assert.Equal(new byte[Format.PageSize], file[(steppedOver * Format.PageSize)..(last * Format.PageSize)]);
            Assert.Equal(0x72, file[last * Format.PageSize + 100]);
        }
    }

    // A page the allocator hands out is a new page though it lies inside the file: written with the appended ones,
    // before the slot first reads 00 00 (measured, ACE 16: CREATE TABLE on a file with free pages wrote the two it
    // reused and the one it appended, then 00 00 and the existing pages).
    [Fact]
    public void A_page_the_allocator_hands_out_inside_the_file_is_written_with_the_new_pages()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");
        int before = Slot(copy.Path, 1);
        var locks = new SlotRecorder(copy.Path, 1);

        using (var channel = PageChannel.Open(copy.Path, JetOpenMode.Default, locks: locks))
        {
            int pages = channel.PageCount;
            channel.BeginTransaction();
            WriteMarker(channel, 5, 0x51);
            int taken = channel.Allocator.Allocate();
            Assert.InRange(taken, 7, pages - 1);   // a free page of the file, not one past its end
            WriteMarker(channel, taken, 0x71);
            channel.CommitTransaction();

            Assert.Equal(taken, locks.Pages[0]);
            Assert.Equal(before, locks.Slots[0]);
            Assert.Contains(5, locks.Pages);
            Assert.All(locks.Slots.Skip(1), slot => Assert.Equal(0, slot));   // the global map's page and page 5: existing
            Assert.Equal(before + 1, Slot(copy.Path, 1));
        }
    }

    // The count is the channel's own once it has published: ACE writes its count plus one whatever the file holds in
    // its slot by then (measured, ACE 16: the slot of a connected user overwritten with 34 12, 00 00 and FF FF from
    // outside; its next batches wrote D4 02, D5 02, D6 02 on from D3 02).
    [Fact]
    public void The_count_is_the_channels_own_whatever_the_file_holds_in_its_slot()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");
        int before = Slot(copy.Path, 1);

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Default);
        WriteMarker(channel, 5, 0x51);
        Assert.Equal(before + 1, Slot(copy.Path, 1));

        foreach (ushort overwritten in (ushort[])[0x1234, 0x0000, 0xFFFF])
        {
            WriteSlot(copy.Path, 1, overwritten);
            WriteMarker(channel, 5, (byte)overwritten);
            before++;
            Assert.Equal(before + 1, Slot(copy.Path, 1));
        }
    }

    [Fact]
    public void N_batches_raise_the_counter_by_N_and_touch_no_other_slot_and_a_read_touches_nothing()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");

        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        database.CreateTable("CS", [new ColumnSpec("Id", JetDataType.Int32, 4, IsFixedLength: true)], primaryKey: ["Id"]);
        byte[] before = Table(copy.Path);

        const int batches = 7;
        // Each row in a transaction of its own, committed: a COMMIT's batch is written inside the call, where rows
        // written one after another with none open wait, and go out as one batch (locking.md §8.2).
        Storage.Table table = database.OpenTable("CS");
        for (int i = 0; i < batches; i++)
        {
            database.BeginTransaction();
            table.Insert([i]);
            database.Commit();
        }
        byte[] afterWrites = Table(copy.Path);

        Assert.Equal(Counter(before, 1) + batches, Counter(afterWrites, 1));
        AssertOtherSlotsEqual(before, afterWrites, 1);

        Assert.Equal(batches, database.ReadConsistent(() => database.OpenTable("CS").Rows().Count()));
        Assert.Equal(afterWrites, Table(copy.Path));
    }

    // Rows written one after another through the Core API with no transaction open are a recordset's Updates: each
    // joins what waits, and they go out as one batch about 500 ms after the last, the slot one higher. ACE 16 (measured
    // through DAO, the file calls traced, this table: seven AddNew/Update in a row on a table-type recordset wrote
    // nothing as they returned and one batch 510 ms after the last; each inside BeginTrans … CommitTrans, one batch a
    // CommitTrans). A read through the Core API opens the table as a recordset is opened, and writes what waits first.
    [Fact]
    public void Rows_written_one_after_another_with_no_transaction_wait_and_go_out_as_one_batch()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");

        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        database.CreateTable("CS", [new ColumnSpec("Id", JetDataType.Int32, 4, IsFixedLength: true)], primaryKey: ["Id"]);
        byte[] before = Table(copy.Path);

        Storage.Table table = database.OpenTable("CS");
        for (int i = 0; i < 7; i++) table.Insert([i]);
        Assert.Equal(before, Table(copy.Path));
        Assert.InRange(TestDatabases.AwaitDeferredWrite(database).TotalMilliseconds, 200, TestDatabases.DeferredWriteBound.TotalMilliseconds);
        Assert.Equal(Counter(before, 1) + 1, Counter(Table(copy.Path), 1));

        table.Insert([7]);
        Assert.Equal(Counter(before, 1) + 1, Counter(Table(copy.Path), 1));
        Assert.Equal(8, table.Rows().Count());
        Assert.Equal(Counter(before, 1) + 2, Counter(Table(copy.Path), 1));
    }

    [Fact]
    public void Another_users_slot_survives_LibReds_write_of_page_0()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");

        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        _ = database.Channel.ReadPage(0);   // page 0 cached, with user 2's slot as it is now
        WriteSlot(copy.Path, 2, 0xCDAB);   // ... and then user 2 commits

        Assert.True(database.Channel.RaiseFormatVersion((byte)JetVersion.Version16_2016));   // a whole page-0 write

        byte[] page0 = ReadShared(copy.Path)[..Format.PageSize];
        Assert.Equal((byte)JetVersion.Version16_2016, JetFormatBase.ReadVersionByte(page0));
        Assert.Equal(0xCDAB, Slot(copy.Path, 2));
        Assert.Equal(0xCDAB, SlotInCache(database.Channel, 2));
    }

    [Fact]
    public void A_change_to_page_0_confined_to_the_slot_table_is_not_a_write_conflict()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");

        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        PageChannel first = database.Channel;
        using PageChannel second = PageChannel.Open(copy.Path, JetOpenMode.Default);

        // The transaction derives its page 0 from the committed image ...
        first.BeginTransaction();
        Assert.True(first.RaiseFormatVersion((byte)JetVersion.Version16_2016));

        // ... which then changes in the slot table only: this process's own slot, by another connection's batch,
        // and another user's, behind it on disk.
        WriteMarker(second, 5, 0x51);
        WriteSlot(copy.Path, 2, 0xCDAB);

        first.CommitTransaction();

        byte[] page0 = ReadShared(copy.Path)[..Format.PageSize];
        Assert.Equal((byte)JetVersion.Version16_2016, JetFormatBase.ReadVersionByte(page0));
        Assert.Equal(0xCDAB, Slot(copy.Path, 2));
    }

    // ACE 16 (measured, this table and row): with the row rewritten in the file and another user's slot moved, the next
    // statement still reads the row as cached, and reads the new one once the connection's poll — every 5 s from its
    // connect — has seen the slot move.
    [Fact]
    public void Another_users_commit_is_seen_once_the_poll_finds_its_slot_moved()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");

        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        database.CreateTable("CS", [
            new ColumnSpec("Id", JetDataType.Int32, 4, IsFixedLength: true),
            new ColumnSpec("T", JetDataType.Text, 40, IsFixedLength: false),
        ], primaryKey: ["Id"]);
        database.OpenTable("CS").Insert([1, "ZQXJZQXJZQXJ"]);
        Assert.Equal("ZQXJZQXJZQXJ", ReadT(database));   // the data page is now cached

        // Another user rewrites the row in place — first without moving its slot.
        RewriteInFile(copy.Path, "ZQXJZQXJZQXJ", "YQXJZQXJZQXJ");

        // With no slot change there is nothing to notice, and the cached image is served.
        Assert.Equal("ZQXJZQXJZQXJ", ReadT(database));

        // Its batch ends, as every batch does, with its slot: the next statement still reads the cached row, and the
        // poll drops the cache.
        WriteSlot(copy.Path, 2, (ushort)(Slot(copy.Path, 2) + 1));
        Assert.Equal("ZQXJZQXJZQXJ", ReadT(database));
        TestDatabases.AwaitPoll(() => ReadT(database) == "YQXJZQXJZQXJ");
    }

    // ACE 16 (measured): the user's own slot does not count at its poll — its slot overwritten from outside drops
    // nothing, where any other slot written from outside, one nobody holds included, drops the cache.
    [Fact]
    public void The_users_own_slot_written_from_outside_drops_nothing_at_the_poll()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");

        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        database.CreateTable("CS", [
            new ColumnSpec("Id", JetDataType.Int32, 4, IsFixedLength: true),
            new ColumnSpec("T", JetDataType.Text, 40, IsFixedLength: false),
        ], primaryKey: ["Id"]);
        database.OpenTable("CS").Insert([1, "ZQXJZQXJZQXJ"]);
        Assert.Equal("ZQXJZQXJZQXJ", ReadT(database));   // the data page is now cached, and nothing waits
        int own = database.Channel.UserNumber!.Value;

        RewriteInFile(copy.Path, "ZQXJZQXJZQXJ", "YQXJZQXJZQXJ");
        WriteSlot(copy.Path, own, (ushort)(Slot(copy.Path, own) + 1));
        TestDatabases.Poll(database);
        Assert.Equal("ZQXJZQXJZQXJ", ReadT(database));

        WriteSlot(copy.Path, 200, (ushort)(Slot(copy.Path, 200) + 1));
        TestDatabases.Poll(database);
        Assert.Equal("YQXJZQXJZQXJ", ReadT(database));
    }

    // The transaction holds its page's lock, which no other user's write gets past. Bytes written into the page from
    // outside under that lock, a slot moved with them, do not stop the COMMIT, which writes the page as the
    // transaction has it, as ACE's does (measured, ACE 16: a row's page changed in the file and a slot moved while a
    // transaction that had updated another row of it was open — the COMMIT succeeded, and the page was ACE's image).
    [Fact]
    public void A_transactions_COMMIT_writes_its_page_over_bytes_written_into_it_under_its_lock()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Default);
        channel.BeginTransaction();
        WriteMarker(channel, 5, 0x51);

        using (var other = new FileStream(copy.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            other.Seek(5L * Format.PageSize + 100, SeekOrigin.Begin);
            other.WriteByte(0x77);
        }
        WriteSlot(copy.Path, 2, (ushort)(Slot(copy.Path, 2) + 1));

        channel.CommitTransaction();
        Assert.Equal(0x51, channel.ReadPage(5).Span[100]);
        Assert.Equal(0x51, TestDatabases.ReadPage(copy.Path, 5)[100]);
    }

    [Fact]
    public void The_counter_after_FF_FF_is_00_01_never_a_reserved_value()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");
        WriteSlot(copy.Path, 1, 0xFFFF);

        using (var channel = PageChannel.Open(copy.Path, JetOpenMode.Default))
            WriteMarker(channel, 5, 0x51);

        Assert.Equal(0x0100, Slot(copy.Path, 1));
    }

    [Fact]
    public void A_failed_publication_puts_the_slot_back()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");
        int before = Slot(copy.Path, 1);
        var locks = new SlotRecorder(copy.Path, 1) { FailOnPage = 6 };

        using (var channel = PageChannel.Open(copy.Path, JetOpenMode.Default, locks: locks))
        {
            channel.BeginTransaction();
            WriteMarker(channel, 5, 0x51);
            WriteMarker(channel, 6, 0x61);

            Assert.Throws<IOException>(() => channel.CommitTransaction());
            // Page 5 written under 00 00, page 6 refused, page 5 put back — still under 00 00 — and then the slot.
            Assert.Equal([5, 5], locks.Pages);
            Assert.Equal([0, 0], locks.Slots);
            Assert.True(channel.InTransaction);
            Assert.Equal(before, Slot(copy.Path, 1));

            locks.FailOnPage = null;
            channel.CommitTransaction();
            Assert.Equal(before + 1, Slot(copy.Path, 1));
        }
    }

    // The flush to disk (locking.md §8.8; ACE 16, measured: FlushFileBuffers on the connection's 5-second tick, counted
    // from its open, when pages were written since the last flush and the last of them 2 seconds or more before; a
    // tick sooner after the last batch leaves it to the next; nothing else flushes, a COMMIT included). Seen from
    // outside by the file's entry in its directory: Windows puts a file's last-write time there when a handle that
    // wrote it is flushed or closed, not as it writes — so the entry stands still from the batch to the flush.
    [Fact]
    public void The_file_is_flushed_at_the_first_tick_two_seconds_or_more_after_the_last_batch_and_not_before()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");
        var file = new FileInfo(copy.Path);
        DateTime Entry() => file.Directory!.EnumerateFiles(file.Name).Single().LastWriteTimeUtc;   // opens nothing

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Default);
        var sinceOpen = System.Diagnostics.Stopwatch.StartNew();
        DateTime before = Entry();

        // A batch 3.5 s after the open: the tick at 5 s comes 1.5 s after it and leaves it, and the tick at 10 s
        // flushes.
        Thread.Sleep(TimeSpan.FromMilliseconds(3500) - sinceOpen.Elapsed);
        channel.BeginTransaction();
        WriteMarker(channel, 5, 0x51);
        channel.CommitTransaction();
        while (sinceOpen.ElapsedMilliseconds < 9500)
        {
            Assert.Equal(before, Entry());
            Thread.Sleep(100);
        }
        while (Entry() == before)
        {
            Assert.True(sinceOpen.ElapsedMilliseconds < 11_000, "The file was not flushed at the tick 10 s after the open.");
            Thread.Sleep(20);
        }
        Assert.InRange(sinceOpen.ElapsedMilliseconds, 9_900, 11_000);
    }

    // A deferred write the file refuses — another program's lock on the page's bytes of the database itself. ACE 16
    // (measured, the file calls traced: an UPDATE on its own, then the range of its page locked on another handle): the
    // write is tried once when the wait is over, 504 ms after the statement, and not again while the connection idles,
    // 3 s, the page lock held throughout; each statement on its own that follows — a SELECT included — tries it as it
    // begins and fails with 3046, "Could not save; currently locked by another user.", taking no lock; once the range
    // is let go the next statement writes the page and its slot first and goes ahead.
    [Fact]
    public void A_deferred_write_the_file_refuses_is_tried_once_when_the_wait_is_over_and_then_by_each_statement()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        if (!OperatingSystem.IsWindows()) return;   // for the analyzer: FileStream.Lock is not everywhere
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");
        int before = Slot(copy.Path, 1);
        var writes = new WriteRecorder();   // every attempt at a page

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Default, locks: writes);
        channel.BeginTransaction();
        WriteMarker(channel, 5, 0x51);
        channel.CommitTransaction(flush: false);
        using (var refusing = new FileStream(copy.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            refusing.Lock(5L * Format.PageSize, Format.PageSize);
            Thread.Sleep(4 * 530);   // four waits long
            Assert.Equal([5], writes.Pages);
            Assert.False(TestDatabases.NoPageIsLocked(copy.Path));

            for (int attempts = 2; attempts <= 3; attempts++)
            {
                var refused = Assert.Throws<InvalidOperationException>(() => channel.ReadConsistent(() => 0, own: true));
                Assert.Equal("Could not save; currently locked by another user.", refused.Message);
                Assert.Equal(attempts, writes.Pages.Count);
            }
            Assert.Equal(before, TestDatabases.CommitSlot(copy.Path, 1));
            Assert.False(TestDatabases.NoPageIsLocked(copy.Path));
            refusing.Unlock(5L * Format.PageSize, Format.PageSize);
        }

        Assert.Equal(0, channel.ReadConsistent(() => 0, own: true));
        Assert.Equal(before + 1, Slot(copy.Path, 1));
        Assert.Equal(0x51, TestDatabases.ReadPage(copy.Path, 5)[100]);
        Assert.True(TestDatabases.NoPageIsLocked(copy.Path));
    }

    // Whatever a deferred write fails with stays off the timer's thread, where an exception ends the process, and the
    // batch still waits. Nothing of the failure is kept: what takes the batch next — the connection's next statement
    // on its own, its COMMIT, its close — makes the write again, and reports what it meets then, as itself.
    [Theory]
    [InlineData("statement")]
    [InlineData("commit")]
    [InlineData("close")]
    public void A_deferred_write_that_fails_with_nobody_to_tell_is_made_again_by_whatever_takes_the_batch_next(string next)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");
        var failure = new NotSupportedException("Injected fault in a deferred write.");
        var writes = new WriteRecorder { Fail = failure };

        var channel = PageChannel.Open(copy.Path, JetOpenMode.Default, locks: writes);
        try
        {
            channel.BeginTransaction();
            WriteMarker(channel, 5, 0x51);
            channel.CommitTransaction(flush: false);
            Thread.Sleep(TestDatabases.DeferredWriteBound);
            Assert.Equal([5], writes.Pages);   // the timer's attempt, which met the fault

            if (next == "statement")
            {
                // While the fault is there the statement meets it itself.
                Assert.Same(failure, Assert.Throws<NotSupportedException>(() => channel.ReadConsistent(() => 0, own: true)));
                Assert.Equal([5, 5], writes.Pages);
            }
            writes.Fail = null;
            if (next == "statement") Assert.Equal(0, channel.ReadConsistent(() => 0, own: true));
            if (next == "commit")
            {
                channel.BeginTransaction();
                WriteMarker(channel, 6, 0x61);
                channel.CommitTransaction();
            }
        }
        finally { channel.Dispose(); }
        Assert.Equal(0x51, TestDatabases.ReadPage(copy.Path, 5)[100]);
    }

    // Whether the write of the waiting batch the file refuses is a page or the byte that grows the file, the statement
    // that tries it fails with ACE's 3046 (measured, ACE 16, the file calls traced: the range of an UPDATE's page, and
    // of the bytes past the end of the file under three INSERTs, each locked on another handle; "Could not save;
    // currently locked by another user." from each statement until the range is let go, which then writes the batch).
    [Theory]
    [InlineData("page")]
    [InlineData("growth")]
    public void A_statement_fails_with_ACEs_3046_whichever_write_of_the_waiting_batch_the_file_refuses(string refused)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        if (!OperatingSystem.IsWindows()) return;   // for the analyzer: FileStream.Lock is not everywhere
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");
        long length = new FileInfo(copy.Path).Length;

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Default);
        channel.BeginTransaction();   // a batch before, so the channel has its commit count, as ACE has its own from its open
        WriteMarker(channel, 6, 0x61);
        channel.CommitTransaction();
        channel.BeginTransaction();
        if (refused == "growth") channel.WritePage(channel.PageCount, Enumerable.Repeat((byte)0x5A, Format.PageSize).ToArray());
        else WriteMarker(channel, 5, 0x51);
        channel.CommitTransaction(flush: false);
        (long at, long count) = refused == "page" ? (5L * Format.PageSize, Format.PageSize) : (length, Format.PageSize);
        using (var refusing = new FileStream(copy.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            refusing.Lock(at, count);
            for (int statement = 0; statement < 2; statement++)
                Assert.Equal("Could not save; currently locked by another user.",
                    Assert.Throws<InvalidOperationException>(() => channel.ReadConsistent(() => 0, own: true)).Message);
            refusing.Unlock(at, count);
        }
        Assert.Equal(0, channel.ReadConsistent(() => 0, own: true));
        Assert.True(TestDatabases.NoPageIsLocked(copy.Path));
    }

    // The waiting batch's commit slot refused — another program's lock on the slot's two bytes. What LibRed does, which
    // is not what ACE does (verification-backlog.md): the batch is taken back — a page it had written put back as it
    // was — and still waits, and each statement on its own fails with 3046 until the bytes are free, when the next
    // writes it. ACE 16 (measured, the file calls traced, an UPDATE of one page and one of four): the pages are written
    // and stay, the slot keeps the value it had, the next statement alone fails with 3046, writing nothing, and the
    // one after runs; a close in place of that statement reports nothing.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void With_its_commit_slot_refused_a_waiting_batch_is_taken_back_and_tried_by_each_statement(int pages)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        if (!OperatingSystem.IsWindows()) return;   // for the analyzer: FileStream.Lock is not everywhere
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Default);
        channel.BeginTransaction();   // a batch before, so the channel has its commit count, as ACE has its own from its open
        WriteMarker(channel, 7, 0x71);
        channel.CommitTransaction();
        int before = Slot(copy.Path, 1);
        byte[] was = TestDatabases.ReadPage(copy.Path, 5);
        channel.BeginTransaction();
        WriteMarker(channel, 5, 0x51);
        if (pages == 2) WriteMarker(channel, 6, 0x61);
        channel.CommitTransaction(flush: false);
        long slot = Format.CommitByteTableOffset + Format.CommitByteSlotSize;
        using (var refusing = new FileStream(copy.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            refusing.Lock(slot, Format.CommitByteSlotSize);
            for (int statement = 0; statement < 2; statement++)
                Assert.Equal("Could not save; currently locked by another user.",
                    Assert.Throws<InvalidOperationException>(() => channel.ReadConsistent(() => 0, own: true)).Message);
            refusing.Unlock(slot, Format.CommitByteSlotSize);
        }
        Assert.Equal(was, TestDatabases.ReadPage(copy.Path, 5));
        Assert.Equal(before, Slot(copy.Path, 1));
        Assert.False(TestDatabases.NoPageIsLocked(copy.Path));

        Assert.Equal(0, channel.ReadConsistent(() => 0, own: true));
        Assert.Equal(0x51, TestDatabases.ReadPage(copy.Path, 5)[100]);
        Assert.Equal(before + 1, Slot(copy.Path, 1));
        Assert.True(TestDatabases.NoPageIsLocked(copy.Path));
    }

    // While one connection's waiting batch stands refused by the file, the process's other connections go on, and
    // find its pages locked as any user's are. ACE 16 (measured, two OLE DB connections of one process, the first's
    // UPDATE refused its page by a range of the database locked on another handle: the second's SELECT 1 and its SELECT
    // and UPDATE of another table ran; the range let go and the first connection idle, 9 s, the second's UPDATE of the
    // row failed with 3218, "Could not update; currently locked.", after the page lock's 21 attempts, twice, the first
    // connection having made its one attempt, 503 ms after its statement, and no other until its close).
    [Fact]
    public void Another_connection_goes_on_while_a_waiting_batch_stands_refused_and_finds_its_page_locked()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        if (!OperatingSystem.IsWindows()) return;   // for the analyzer: FileStream.Lock is not everywhere
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");
        var writes = new WriteRecorder();

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Default, locks: writes);
        using var other = PageChannel.Open(copy.Path, JetOpenMode.Default);
        channel.BeginTransaction();
        WriteMarker(channel, 5, 0x51);
        channel.CommitTransaction(flush: false);
        using (var refusing = new FileStream(copy.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            refusing.Lock(5L * Format.PageSize, Format.PageSize);
            Thread.Sleep(TestDatabases.DeferredWriteBound);
            Assert.Equal([5], writes.Pages);   // the timer's attempt

            Assert.Equal(0, other.ReadConsistent(() => 0, own: true));   // a statement of the other's runs
            other.BeginTransaction();
            WriteMarker(other, 6, 0x61);   // and writes another page
            other.CommitTransaction();
            refusing.Unlock(5L * Format.PageSize, Format.PageSize);
        }
        Assert.Equal(0x61, TestDatabases.ReadPage(copy.Path, 6)[100]);

        // The range free and the first connection idle: its page is locked still, and nothing tries the batch again.
        other.BeginTransaction();
        var wait = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal("Could not update; currently locked.",
            Assert.Throws<InvalidOperationException>(() => WriteMarker(other, 5, 0x52)).Message);
        Assert.InRange(wait.ElapsedMilliseconds, 1500, 4000);   // ACE's 21 attempts, about 108 ms apart
        other.RollbackTransaction();
        Assert.Equal([5], writes.Pages);

        Assert.Equal(0, channel.ReadConsistent(() => 0, own: true));   // its own statement writes it
        Assert.Equal([5, 5], writes.Pages);
        Assert.Equal(0x51, TestDatabases.ReadPage(copy.Path, 5)[100]);
    }

    // A close lets go of everything whatever one of its steps meets, once, whoever calls it and however often: here
    // the write of what waits meets a fault of the program's, which the close reports as itself when all is let go.
    [Fact]
    public void A_close_lets_go_of_the_file_and_the_user_whatever_a_step_of_it_meets_and_only_once()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");
        var failure = new NotSupportedException("Injected fault in the close's write.");
        var writes = new WriteRecorder { Fail = failure };

        var channel = PageChannel.Open(copy.Path, JetOpenMode.Default, locks: writes);
        using (var beside = PageChannel.Open(copy.Path, JetOpenMode.Default))
        {
            channel.BeginTransaction();
            WriteMarker(channel, 5, 0x51);
            channel.CommitTransaction(flush: false);
            channel.BeginTransaction();   // and a transaction left open
            WriteMarker(channel, 6, 0x61);

            Exception?[] met = new Exception?[4];
            Parallel.For(0, met.Length, i =>
            {
                try { channel.Dispose(); }
                catch (Exception e) { met[i] = e; }
            });
            Assert.Same(failure, Assert.Single(met, e => e is not null));
            channel.Dispose();

            // The other connection's share of the cache is still its own.
            Assert.Equal(0, beside.ReadConsistent(() => 0, own: true));
            Assert.Equal(TestDatabases.ReadPage(copy.Path, 5), beside.ReadPage(5).Span.ToArray());
        }
        Assert.False(File.Exists(JetLockFile.PathFor(copy.Path)));
        using (new FileStream(copy.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    }

    // A close that cannot write what waits. ACE 16 (measured, the file calls traced: UPDATE, the range of its page
    // locked on another handle, close): the close tries the page, refused, and goes on — the database closed, the
    // user's bytes let go, the lock file closed and deleted — and reports nothing, the UPDATE lost; in a session that
    // only made the UPDATE the file is left as it was before it, slot included; the page is tried twice as the close
    // begins, 0.08 ms apart, and three times by the close of a connection with a transaction open, whose rollback tries
    // it first). LibRed's does the same. With the slot's bytes refused in place of the page's LibRed's close reports
    // nothing either and leaves the file as it was, where ACE's leaves the page written (verification-backlog.md).
    // The byte that grows the file refused in place of the page is the same (measured for a statement: 3046, as the page).
    [Theory]
    [InlineData("page")]
    [InlineData("slot")]
    [InlineData("growth")]
    public void A_close_that_cannot_write_what_waits_reports_nothing_and_lets_the_file_and_the_user_go(string refused)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        if (!OperatingSystem.IsWindows()) return;   // for the analyzer: FileStream.Lock is not everywhere
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");
        byte[] before = ReadShared(copy.Path);
        var writes = new WriteRecorder();   // every attempt at a page

        using (var refusing = new FileStream(copy.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var channel = PageChannel.Open(copy.Path, JetOpenMode.Default, locks: writes);
            channel.BeginTransaction();
            if (refused == "growth") channel.WritePage(channel.PageCount, Enumerable.Repeat((byte)0x5A, Format.PageSize).ToArray());
            else WriteMarker(channel, 5, 0x51);
            channel.CommitTransaction(flush: false);
            if (refused == "slot") refusing.Lock(Format.CommitByteTableOffset + Format.CommitByteSlotSize, Format.CommitByteSlotSize);
            else if (refused == "growth") refusing.Lock(before.Length, Format.PageSize);
            else refusing.Lock(5L * Format.PageSize, Format.PageSize);

            channel.Dispose();   // reports nothing
            if (refused == "page") Assert.Equal([5, 5], writes.Pages);   // tried twice
            channel.Dispose();   // closed: nothing left to let go of
        }

        // Nobody has the file or the lock file open, no user is left in it, and what waited is lost.
        Assert.False(File.Exists(JetLockFile.PathFor(copy.Path)));
        using (new FileStream(copy.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        Assert.Equal(before, ReadShared(copy.Path));
        using PageChannel again = PageChannel.Open(copy.Path, JetOpenMode.Default);
        Assert.Equal(1, again.UserNumber);
    }

    // The same of a database's close, which rolls back a transaction left open and makes its own batch besides. ACE 16
    // (measured, the file calls traced: UPDATE, the range of its page locked on another handle, and the close — of a
    // session that had created a table, whose close has a batch of its own, and of one with a transaction open, whose
    // statement had failed with 3046): the page tried, refused, each time — as the close begins, and again in the
    // close's batch or on its own; before both by the rollback — and nothing reported, the UPDATE lost.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_databases_close_that_cannot_write_what_waits_reports_nothing_and_leaves_the_file_as_it_was(bool transactionOpen)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        if (!OperatingSystem.IsWindows()) return;   // for the analyzer: FileStream.Lock is not everywhere
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");
        byte[] before = ReadShared(copy.Path);

        using (var refusing = new FileStream(copy.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
            database.Channel.BeginTransaction();
            WriteMarker(database.Channel, 5, 0x51);
            database.Channel.CommitTransaction(flush: false);
            refusing.Lock(5L * Format.PageSize, Format.PageSize);
            if (transactionOpen)
            {
                // One that took pages: the rollback the file refuses has not put the allocator back, and the close
                // writes nothing from it.
                database.BeginTransaction();
                database.CreateTable("Zz", [new LibRed.Catalog.ColumnSpec("Id", LibRed.Catalog.JetDataType.Int32, 4, IsFixedLength: true)]);
            }

            database.Dispose();   // reports nothing
            database.Dispose();
        }

        Assert.False(File.Exists(JetLockFile.PathFor(copy.Path)));
        using (new FileStream(copy.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        Assert.Equal(before, ReadShared(copy.Path));
        using JetDatabase again = JetDatabase.Open(copy.Path, JetOpenMode.Read);
        TestDatabases.AssertPageOwnership(again);
    }

    // A page that joins a batch the file refused starts the wait again, and the attempt with it. ACE 16 (measured, the
    // file calls traced, 5 runs of 5: an UPDATE's page refused at its timer's attempt, the range let go, the first
    // statement after it refused 3046 untried, 2 s idle with no attempt; then an INSERT inside a transaction, whose
    // definition page joins what waits: about 510 ms after it the timer wrote both pages in one batch and let both go).
    [Fact]
    public void A_page_that_joins_a_refused_waiting_batch_has_the_timer_try_again()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        if (!OperatingSystem.IsWindows()) return;   // for the analyzer: FileStream.Lock is not everywhere
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");
        var writes = new WriteRecorder();

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Default, locks: writes);
        channel.BeginTransaction();
        WriteMarker(channel, 5, 0x51);
        channel.CommitTransaction(flush: false);
        using (var refusing = new FileStream(copy.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            refusing.Lock(5L * Format.PageSize, Format.PageSize);
            Thread.Sleep(TestDatabases.DeferredWriteBound);
            Assert.Equal([5], writes.Pages);   // the timer's attempt
            refusing.Unlock(5L * Format.PageSize, Format.PageSize);
        }
        Thread.Sleep(TestDatabases.DeferredWriteBound);
        Assert.Equal([5], writes.Pages);   // and no other while nothing joins

        channel.BeginTransaction();
        WriteMarker(channel, 6, 0x61);
        channel.CommitTransaction(flush: false);   // joins what waits
        TestDatabases.AwaitDeferredWrite(copy.Path);
        Assert.Equal([5, 5, 6], writes.Pages);
        Assert.Equal(0x51, TestDatabases.ReadPage(copy.Path, 5)[100]);
        Assert.Equal(0x61, TestDatabases.ReadPage(copy.Path, 6)[100]);
    }

    // An exclusive holder's implicit commit waits as a shared user's does (measured, ACE 16, Mode=Share Exclusive: an
    // UPDATE's page and slot 0 written 512 ms after it, the next statement writing them first, the close writing what
    // still waits). Nobody else can open the file meanwhile, so what the test sees is the wait and the slot after.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_exclusive_holders_implicit_commit_waits_and_is_written_when_the_wait_is_over_or_at_close(bool closeAtOnce)
    {
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");
        byte[] before = Table(copy.Path);

        var writes = new WriteRecorder();
        using (var channel = PageChannel.Open(copy.Path, JetOpenMode.ShareExclusive, locks: writes))
        {
            channel.BeginTransaction();
            WriteMarker(channel, 5, 0x51);
            channel.CommitTransaction(flush: false);
            var sinceCommit = System.Diagnostics.Stopwatch.StartNew();
            Assert.Empty(writes.Pages);   // nothing written as the commit returns
            Assert.Equal(0x51, channel.ReadPage(5).Span[100]);   // the holder reads what waits
            if (!closeAtOnce)
            {
                while (writes.Pages.IsEmpty)
                {
                    Assert.True(sinceCommit.Elapsed < TestDatabases.DeferredWriteBound, "The deferred write did not go out.");
                    Thread.Sleep(5);
                }
                Assert.InRange(sinceCommit.ElapsedMilliseconds, 200, (long)TestDatabases.DeferredWriteBound.TotalMilliseconds);
            }
            else Assert.Empty(writes.Pages);   // still waiting: the close writes it
        }
        Assert.Equal([5], writes.Pages);

        byte[] after = Table(copy.Path);
        Assert.Equal(Counter(before, 0) + 1, Counter(after, 0));
        AssertOtherSlotsEqual(before, after, 0);
        Assert.Equal(0x51, TestDatabases.ReadPage(copy.Path, 5)[100]);
    }

    [Fact]
    public void An_exclusive_holder_writes_slot_0()
    {
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");
        byte[] before = Table(copy.Path);

        using (var channel = PageChannel.Open(copy.Path, JetOpenMode.ShareExclusive))
        {
            Assert.Null(channel.UserNumber);
            WriteMarker(channel, 5, 0x51);
            channel.BeginTransaction();
            WriteMarker(channel, 5, 0x52);
            WriteMarker(channel, 6, 0x61);
            channel.CommitTransaction();
        }

        byte[] after = Table(copy.Path);
        Assert.Equal(Counter(before, 0) + 2, Counter(after, 0));
        AssertOtherSlotsEqual(before, after, 0);
    }

    [Fact]
    public void An_unregistered_channel_writes_no_slot()
    {
        // Only off Windows is a shared, writable channel no Jet user. On Windows every such open registers or opens the
        // file as ACE does when it cannot (measured): a directory where the lock file goes — ACE is denied the lock file
        // and opens the database read-only — and a file of any other extension, which ACE locks like any database.
        Assert.SkipWhen(OperatingSystem.IsWindows(), "On Windows a shared writable open always registers as a Jet user.");
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-commitslot-");
        byte[] before = Table(copy.Path);
        using (var channel = PageChannel.Open(copy.Path, JetOpenMode.Default))
        {
            Assert.Null(channel.UserNumber);
            WriteMarker(channel, 5, 0x51);
            channel.BeginTransaction();
            WriteMarker(channel, 5, 0x52);
            WriteMarker(channel, 6, 0x61);
            channel.CommitTransaction();
        }

        Assert.Equal(before, Table(copy.Path));
    }

    private static string? ReadT(JetDatabase database) =>
        database.ReadConsistent(() => (string?)database.OpenTable("CS").Rows().Single()[1]);

    private static void WriteMarker(PageChannel channel, int page, byte marker)
    {
        byte[] bytes = channel.ReadPage(page).Span.ToArray();
        bytes[100] = marker;
        channel.WritePage(page, bytes);
    }

    // Replaces the text where it is stored in the file, in whichever of its two encodings it was written.
    private static void RewriteInFile(string path, string from, string to)
    {
        byte[] file = ReadShared(path);
        foreach (Encoding encoding in new Encoding[] { Encoding.Latin1, Encoding.Unicode })
        {
            int at = file.AsSpan().IndexOf(encoding.GetBytes(from));
            if (at < 0) continue;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            stream.Seek(at, SeekOrigin.Begin);
            stream.Write(encoding.GetBytes(to));
            return;
        }
        Assert.Fail($"'{from}' is not in the file.");
    }

    private static int SlotInCache(PageChannel channel, int user) =>
        BinaryPrimitives.ReadUInt16LittleEndian(
            channel.ReadPageShared(0).Span[(Format.CommitByteTableOffset + user * Format.CommitByteSlotSize)..]);

    private static int Counter(byte[] table, int user) =>
        BinaryPrimitives.ReadUInt16LittleEndian(table.AsSpan(user * Format.CommitByteSlotSize));

    private static void AssertOtherSlotsEqual(byte[] before, byte[] after, int user)
    {
        int own = user * Format.CommitByteSlotSize, next = own + Format.CommitByteSlotSize;
        Assert.Equal(before[..own], after[..own]);
        Assert.Equal(before[next..], after[next..]);
    }

    private static int Slot(string path, int user) => Counter(Table(path), user);

    private static byte[] Table(string path) =>
        ReadShared(path).AsSpan(Format.CommitByteTableOffset, TableBytes).ToArray();

    private static void WriteSlot(string path, int user, ushort value)
    {
        byte[] bytes = new byte[Format.CommitByteSlotSize];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, value);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        stream.Seek(Format.CommitByteTableOffset + user * Format.CommitByteSlotSize, SeekOrigin.Begin);
        stream.Write(bytes);
    }

    private static byte[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        byte[] bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    // Records, at each page write of a publication, the page and what the file holds in the user's slot at that
    // moment; FailOnPage makes that page's write fail.
    // The pages a channel writes to the file, in order, as they are written — for a channel nobody else can watch: an
    // exclusive holder's file is open to no one.
    private sealed class WriteRecorder : ILockManager
    {
        public System.Collections.Concurrent.ConcurrentQueue<int> Pages { get; } = [];

        /// <summary>What every write fails with while it is set.</summary>
        public Exception? Fail { get; set; }

        public void EnterShared(int page) { }
        public void ExitShared(int page) { }
        public void EnterExclusive(int page)
        {
            Pages.Enqueue(page);
            if (Fail is { } failure) throw failure;
        }
        public void ExitExclusive(int page) { }
    }

    private sealed class SlotRecorder(string path, int user) : ILockManager
    {
        public List<int> Pages { get; } = [];
        public List<int> Slots { get; } = [];
        public List<long> Lengths { get; } = [];
        public int? FailOnPage { get; set; }

        public void EnterShared(int page) { }
        public void ExitShared(int page) { }
        public void EnterExclusive(int page)
        {
            if (page == FailOnPage) throw new IOException("Injected commit publication failure.");
            Pages.Add(page);
            Slots.Add(Slot(path, user));
            Lengths.Add(new FileInfo(path).Length);
        }
        public void ExitExclusive(int page) { }
    }
}
