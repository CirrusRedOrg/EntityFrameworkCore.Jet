using System.Buffers.Binary;
using System.Diagnostics;
using LibRed.Catalog;
using LibRed.Formats;
using LibRed.IO;
using LibRed.Storage;
using Xunit;

namespace LibRed.Core.Tests;

// A registered user takes ACE's exclusive page lock on every page it writes (docs/format/locking.md §3, §6.2, §8.2): from
// byte 1 of the page's region-2 window, 256 + its user number long, taken when the page is first written and released
// after the batch that writes it. A refused lock is retried as ACE retries it. "The other user" is a second JetLockFile
// handle as user 2, which conflicts with LibRed's own exactly as another process's would.
public class PageLockTests
{
    private const string WindowsOnly = "Lock-file locking is Windows-only for now.";
    private const string CurrentlyLocked = "Could not update; currently locked.";
    private const string CouldNotRead = "Could not read the record; currently locked by another user.";
    private const int OtherUser = 2;

    private static readonly JetFormatBase Format = TestDatabases.FormatOf(TestDatabases.NorthwindAccdb);

    [Fact]
    public void A_transaction_holds_each_page_it_changed_until_commit_against_both_lock_shapes()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Default);
        using JetLockFile other = OtherUserOf(copy.Path);
        Assert.Equal(1, channel.UserNumber);

        channel.BeginTransaction();
        WriteMarker(channel, 5, 0x51);
        WriteMarker(channel, 6, 0x61);

        Assert.False(ExclusiveIsFree(other, 5));
        Assert.False(SharedIsFree(other, 5));
        Assert.False(ExclusiveIsFree(other, 6));
        Assert.False(SharedIsFree(other, 6));
        Assert.True(ExclusiveIsFree(other, 7));

        // The range is ACE's for user 1: byte 1 of the window, 257 bytes.
        (long offset, long length) = JetLockLayout.ExclusiveRange(JetLockRegion.WriteRead, 5, 1);
        Assert.False(other.TryLock(offset + length - 1, 1));
        Assert.True(other.TryLock(offset + length, 1));
        other.Unlock(offset + length, 1);
        Assert.True(other.TryLock(offset - 1, 1));
        other.Unlock(offset - 1, 1);

        channel.CommitTransaction();
        Assert.True(ExclusiveIsFree(other, 5));
        Assert.True(SharedIsFree(other, 5));
        Assert.True(ExclusiveIsFree(other, 6));
    }

    [Fact]
    public void A_rollback_lets_go_of_every_page()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Default);
        using JetLockFile other = OtherUserOf(copy.Path);

        channel.BeginTransaction();
        WriteMarker(channel, 5, 0x51);
        Assert.False(ExclusiveIsFree(other, 5));

        channel.RollbackTransaction();
        Assert.True(ExclusiveIsFree(other, 5));
        Assert.True(SharedIsFree(other, 5));
    }

    [Fact]
    public void A_savepoint_rollback_lets_go_of_the_pages_first_written_after_it_and_keeps_the_rest()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Default);
        using JetLockFile other = OtherUserOf(copy.Path);

        channel.BeginTransaction();
        WriteMarker(channel, 5, 0x51);
        Savepoint savepoint = channel.CreateSavepoint();
        WriteMarker(channel, 5, 0x52);   // first written before the savepoint
        WriteMarker(channel, 6, 0x61);   // first written after it

        channel.RollbackToSavepoint(savepoint);
        channel.ReleaseSavepoint(savepoint);
        Assert.False(ExclusiveIsFree(other, 5));
        Assert.True(ExclusiveIsFree(other, 6));

        channel.CommitTransaction();
        Assert.True(ExclusiveIsFree(other, 5));
    }

    // The frame that first locked a page holds it, not the frame that first wrote it (locking.md §6.4, §8.4).
    [Fact]
    public void A_savepoint_rollback_keeps_a_page_locked_before_it_and_first_written_after_it()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Default);
        using JetLockFile other = OtherUserOf(copy.Path);

        channel.BeginTransaction();
        channel.LockForUpdate(5);
        Savepoint savepoint = channel.CreateSavepoint();
        WriteMarker(channel, 5, 0x52);

        channel.RollbackToSavepoint(savepoint);
        channel.ReleaseSavepoint(savepoint);
        Assert.False(ExclusiveIsFree(other, 5));

        channel.CommitTransaction();
        Assert.True(ExclusiveIsFree(other, 5));
    }

    // A statement holds a row's page for each row it locked it for, and lets it go of a row passed over only once it holds
    // it for no other: LibRed locks every row's page before it writes any (locking.md §11.3).
    [Fact]
    public void A_row_passed_over_lets_its_page_go_only_once_no_other_row_holds_it()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Default);
        using JetLockFile other = OtherUserOf(copy.Path);

        channel.BeginTransaction();
        channel.WriteExclusive(() =>
        {
            channel.LockForRow(5);
            channel.LockForRow(5);
            channel.LetGoUnwritten(5);
            Assert.False(ExclusiveIsFree(other, 5));
            channel.LetGoUnwritten(5);
            Assert.True(ExclusiveIsFree(other, 5));
            return 0;
        });
        channel.CommitTransaction();
        Assert.True(ExclusiveIsFree(other, 5));
    }

    [Fact]
    public void A_write_outside_a_transaction_leaves_no_lock_behind()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Default);
        using JetLockFile other = OtherUserOf(copy.Path);

        WriteMarker(channel, 5, 0x51);
        Assert.True(ExclusiveIsFree(other, 5));
        Assert.Equal(0x51, channel.ReadPage(5).Span[100]);
    }

    // A row rewritten through the Core API is written by the columns set, not by the bytes that change, as ACE's UPDATE
    // writes it (measured, ACE 16: UPDATE … SET V = V of a column with no index locked and wrote the row's data page, its
    // slot one higher; SET Id = Id the data page and the primary key's leaf, held to COMMIT in a transaction).
    [Fact]
    public void A_row_set_to_the_values_it_holds_through_the_Core_API_writes_its_page_and_the_leaves_of_the_columns_set()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        CreateCountedTables(database);
        Table y = database.OpenTable("Y");
        (RowId id, object?[] values) = y.Rows().WithIds().Single();
        int key = y.Definition.Indexes.Single(i => i.IsPrimaryKey).RootPage;
        using JetLockFile other = OtherUserOf(copy.Path);

        int slot = Slot(copy.Path, 1);
        database.BeginTransaction();
        y.Update(id, values, new HashSet<int>());
        Assert.False(ExclusiveIsFree(other, id.Page));
        Assert.True(ExclusiveIsFree(other, key));
        database.Commit();
        Assert.Equal(slot + 1, Slot(copy.Path, 1));
        Assert.True(ExclusiveIsFree(other, id.Page));

        database.BeginTransaction();
        y.Update(id, values, new HashSet<int> { 0 });
        Assert.False(ExclusiveIsFree(other, id.Page));
        Assert.False(ExclusiveIsFree(other, key));
        database.Commit();
        Assert.Equal(slot + 2, Slot(copy.Path, 1));
        Assert.True(ExclusiveIsFree(other, key));

        // With no transaction of the caller's, each is a batch of its own, written about 500 ms after it.
        y.Update(id, values, new HashSet<int> { 0 });
        TestDatabases.AwaitDeferredWrite(database);
        Assert.Equal(slot + 3, Slot(copy.Path, 1));
        Assert.Equal("y", y.Rows().Single()[1]);
    }

    [Fact]
    public void A_page_appended_by_the_transaction_is_not_locked()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Default);
        using JetLockFile other = OtherUserOf(copy.Path);

        channel.BeginTransaction();
        int appended = channel.Allocator.Append();
        WriteMarker(channel, appended, 0x71);
        Assert.True(ExclusiveIsFree(other, appended));
        channel.CommitTransaction();
    }

    // Two channels of one process are two users, as two ACE connections in one process are (measured: each its own
    // lock-file handle and user number; two of them in transactions updating different rows of one data page, the
    // second's UPDATE is refused with 3218 after about 2.2 s, and goes ahead once the first has committed).
    [Fact]
    public void A_page_another_channel_of_the_process_holds_is_refused_after_ACEs_retries_until_it_commits()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var first = PageChannel.Open(copy.Path, JetOpenMode.Default);
        using var second = PageChannel.Open(copy.Path, JetOpenMode.Default);
        Assert.Equal(1, first.UserNumber);
        Assert.Equal(2, second.UserNumber);

        first.BeginTransaction();
        second.BeginTransaction();
        WriteMarker(first, 5, 0x51);
        var wait = Stopwatch.StartNew();
        var refused = Assert.Throws<InvalidOperationException>(() => WriteMarker(second, 5, 0x52));
        wait.Stop();
        Assert.Equal(CurrentlyLocked, refused.Message);
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);
        WriteMarker(second, 6, 0x62);   // another page is the second's to take

        first.CommitTransaction();
        WriteMarker(second, 5, 0x52);   // on top of the first's commit, which it reads
        second.CommitTransaction();

        byte[] page = TestDatabases.ReadPage(copy.Path, 5);
        Assert.Equal(0x52, page[100]);
        Assert.Equal(0x62, TestDatabases.ReadPage(copy.Path, 6)[100]);
        using JetLockFile other = OtherUserOf(copy.Path);
        Assert.True(other.TryLock(JetLockLayout.PageWindow(JetLockRegion.WriteRead, 5) + 1, JetLockLayout.PageWindowSize - 1));
    }

    [Fact]
    public void A_page_another_user_holds_is_refused_after_ACEs_retries_and_nothing_is_left_locked()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Default);
        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, 5);

        channel.BeginTransaction();
        WriteMarker(channel, 6, 0x61);
        var wait = Stopwatch.StartNew();
        var refused = Assert.Throws<InvalidOperationException>(() => WriteMarker(channel, 5, 0x51));
        wait.Stop();
        Assert.Equal(CurrentlyLocked, refused.Message);
        // 21 attempts, 100 ms apart: 20 waits.
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);

        channel.RollbackTransaction();
        ReleaseExclusive(other, 5);
        Assert.True(ExclusiveIsFree(other, 6));
        Assert.Equal(TestDatabases.ReadPage(copy.Path, 5)[100], channel.ReadPage(5).Span[100]);
    }

    [Fact]
    public void A_page_another_user_holds_only_its_shared_byte_on_is_refused_the_same_way()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Default);
        using JetLockFile other = OtherUserOf(copy.Path);
        long shared = JetLockLayout.SharedByte(JetLockRegion.WriteRead, 5, OtherUser);
        Assert.True(other.TryLock(shared, 1));

        var refused = Assert.Throws<InvalidOperationException>(() => WriteMarker(channel, 5, 0x51));
        Assert.Equal(CurrentlyLocked, refused.Message);
        other.Unlock(shared, 1);
    }

    [Fact]
    public void A_page_the_other_user_lets_go_of_during_the_retries_is_written()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Default);
        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, 5);

        Thread release = OnOwnThread(() =>
        {
            Thread.Sleep(500);
            ReleaseExclusive(other, 5);
        });

        var wait = Stopwatch.StartNew();
        WriteMarker(channel, 5, 0x51);   // outside a transaction: lock, write, slot, unlock
        Assert.InRange(wait.ElapsedMilliseconds, 400, 1900);
        release.Join();

        Assert.Equal(0x51, TestDatabases.ReadPage(copy.Path, 5)[100]);
        Assert.True(ExclusiveIsFree(other, 5));
    }

    // X, an AutoNumber table with a primary key, empty; Y, with a primary key and one row.
    private static void CreateCountedTables(JetDatabase database)
    {
        database.CreateTable("X",
            [new("Id", JetDataType.Int32, 4, IsFixedLength: true, IsAutoNumber: true), new("A", JetDataType.Text, 100, IsFixedLength: false)],
            primaryKey: ["Id"]);
        database.CreateTable("Y",
            [new("Id", JetDataType.Int32, 4, IsFixedLength: true), new("A", JetDataType.Text, 100, IsFixedLength: false)],
            primaryKey: ["Id"]);
        database.OpenTable("Y").Insert([1, "y"]);
    }

    [Fact]
    public void An_appended_zero_page_another_user_has_since_written_is_left_as_that_user_wrote_it()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Default);
        channel.BeginTransaction();
        int filler = channel.Allocator.Append();   // zeros, to keep the file contiguous below the page this user takes
        int mine = channel.Allocator.Append();
        WriteMarker(channel, mine, 0x71);

        // Meanwhile another user writes the filler's page — one of a run it reserved — and one past this user's.
        WriteAsOtherUser(copy.Path, filler, Filled(0xAB));
        WriteAsOtherUser(copy.Path, mine + 1, Filled(0xCD));
        channel.CommitTransaction();

        Assert.Equal(Filled(0xAB), TestDatabases.ReadPage(copy.Path, filler));
        Assert.Equal(0x71, TestDatabases.ReadPage(copy.Path, mine)[100]);
        Assert.Equal(Filled(0xCD), TestDatabases.ReadPage(copy.Path, mine + 1));
        Assert.Equal((long)(mine + 2) * Format.PageSize, new FileInfo(copy.Path).Length);
    }

    [Fact]
    public void Growing_the_file_to_a_page_never_cuts_off_pages_another_user_appended_past_it()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Default);
        int end = channel.PageCount;
        channel.BeginTransaction();
        byte[] mine = new byte[Format.PageSize];
        mine[100] = 0x71;
        channel.WritePage(end + 3, mine);

        WriteAsOtherUser(copy.Path, end + 6, Filled(0xCD));   // another user's append, past this user's page
        channel.CommitTransaction();

        Assert.Equal((long)(end + 7) * Format.PageSize, new FileInfo(copy.Path).Length);
        Assert.Equal(Filled(0xCD), TestDatabases.ReadPage(copy.Path, end + 6));
        Assert.Equal(0x71, TestDatabases.ReadPage(copy.Path, end + 3)[100]);
        Assert.True(channel.PageCount >= end + 7);
    }

    [Fact]
    public void An_exclusive_open_takes_no_lock()
    {
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.ShareExclusive);
        Assert.Null(channel.UserNumber);
        channel.BeginTransaction();
        WriteMarker(channel, 5, 0x51);
        Assert.False(File.Exists(JetLockFile.PathFor(copy.Path)));
        channel.CommitTransaction();
    }

    [Fact]
    public void An_unregistered_channel_takes_no_lock_and_waits_for_nobody()
    {
        // Only off Windows is a shared, writable channel no Jet user. On Windows every such open registers or opens the
        // file as ACE does when it cannot (measured): a directory where the lock file goes — ACE is denied the lock file
        // and opens the database read-only — and a file of any other extension, which ACE locks like any database.
        Assert.SkipWhen(OperatingSystem.IsWindows(), "On Windows a shared writable open always registers as a Jet user.");
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");
        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Default);
        Assert.Null(channel.UserNumber);
        var wait = Stopwatch.StartNew();
        channel.BeginTransaction();
        WriteMarker(channel, 5, 0x51);
        channel.CommitTransaction();
        WriteMarker(channel, 6, 0x61);
        Assert.True(wait.ElapsedMilliseconds < 1000, $"The writes took {wait.ElapsedMilliseconds} ms.");
    }

    // ACE reads a chained long value under its shared byte on the chain's first page, and no other page of it, held for
    // the statement (locking.md §6.5, §8.2).
    [Fact]
    public void A_chained_long_value_is_read_under_the_shared_byte_on_its_first_page_for_the_scope_alone()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Default);
        using JetLockFile other = OtherUserOf(copy.Path);
        var store = new LongValueStore(channel);
        (byte[] descriptor, IReadOnlyList<int> pages) = WriteLongValue(channel, store, Payload(10_000));
        Assert.Equal(3, pages.Count);

        channel.ReadConsistent(() =>
        {
            Assert.Equal(Payload(10_000), store.Resolve(descriptor));
            Assert.False(ExclusiveIsFree(other, pages[0]));
            Assert.True(SharedIsFree(other, pages[0]));   // another reader beside it
            Assert.True(ExclusiveIsFree(other, pages[1]));
            Assert.True(ExclusiveIsFree(other, pages[2]));
            return 0;
        });
        // The statement's byte goes with the connection's waiting batch: about 500 ms after it (locking.md §8.2).
        Assert.False(ExclusiveIsFree(other, pages[0]));
        Assert.InRange(TestDatabases.AwaitDeferredWrite(copy.Path).TotalMilliseconds, 200, TestDatabases.DeferredWriteBound.TotalMilliseconds);
        Assert.True(ExclusiveIsFree(other, pages[0]));

        // Outside every scope it is held for the read alone.
        Assert.Equal(Payload(10_000), store.Resolve(descriptor));
        Assert.True(ExclusiveIsFree(other, pages[0]));
    }

    [Fact]
    public void A_chained_long_value_whose_first_page_another_user_holds_is_refused_with_ACEs_3624()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Read);
        using JetLockFile other = OtherUserOf(copy.Path);
        (byte[] descriptor, IReadOnlyList<int> pages) = WriteLongValueAsOtherChannel(copy.Path, Payload(10_000));
        var store = new LongValueStore(channel);

        HoldExclusive(other, pages[0]);
        var wait = Stopwatch.StartNew();
        var refused = Assert.Throws<InvalidOperationException>(() => store.Resolve(descriptor));
        wait.Stop();
        Assert.Equal(CouldNotRead, refused.Message);
        // One round of ACE's 21 retries: a read of a chained value another user holds fails after about 2.2 s (measured
        // on a 10,000-character chained memo: a DAO recordset's read of the field, 2.17–2.18 s each time it is read; the
        // 6.5 s of an OLE DB ExecuteScalar is three such reads, the provider's one at the open and two at the fetch).
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 6000);

        // Another page of the chain held refuses nothing.
        ReleaseExclusive(other, pages[0]);
        HoldExclusive(other, pages[1]);
        Assert.Equal(Payload(10_000), store.Resolve(descriptor));
        ReleaseExclusive(other, pages[1]);
        Assert.True(ExclusiveIsFree(other, pages[0]));
    }

    [Fact]
    public void A_long_value_on_a_single_page_is_read_without_a_lock()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Default);
        using JetLockFile other = OtherUserOf(copy.Path);
        var store = new LongValueStore(channel);
        (byte[] descriptor, IReadOnlyList<int> pages) = WriteLongValue(channel, store, Payload(1_000));
        Assert.Single(pages);

        HoldExclusive(other, pages[0]);
        var wait = Stopwatch.StartNew();
        channel.ReadConsistent(() =>
        {
            Assert.Equal(Payload(1_000), store.Resolve(descriptor));
            return 0;
        });
        Assert.True(wait.ElapsedMilliseconds < 1000, $"The read took {wait.ElapsedMilliseconds} ms.");
        ReleaseExclusive(other, pages[0]);
    }

    // The chain's first page is read from the file under the shared byte taken on it; its later pages are read as
    // cached until the poll. ACE 16 (measured: a 10,000-character memo read once, then the last byte of its last page
    // changed in the file and another user's slot moved — the next read gave the value as it was, and the changed one
    // after the connection's poll).
    [Fact]
    public void A_chained_long_values_later_pages_are_read_as_cached_until_the_poll()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.Default);
        using JetLockFile other = OtherUserOf(copy.Path);
        var store = new LongValueStore(channel);
        byte[] payload = Payload(10_000);
        (byte[] descriptor, IReadOnlyList<int> pages) = WriteLongValue(channel, store, payload);
        Assert.Equal(payload, store.Resolve(descriptor));   // every page of the chain is now cached

        // The other user holds the chain, changes its last byte on the second page, commits and lets go — while LibRed
        // waits to read it.
        HoldExclusive(other, pages[0]);
        Thread otherWrites = OnOwnThread(() =>
        {
            Thread.Sleep(300);
            byte[] page = TestDatabases.ReadPage(copy.Path, pages[1]);
            page[^1] ^= 0xFF;
            WriteAsOtherUser(copy.Path, pages[1], page);
            WriteSlot(copy.Path, OtherUser, (ushort)(Slot(copy.Path, OtherUser) + 1));
            ReleaseExclusive(other, pages[0]);
        });

        byte[] read = store.Resolve(descriptor);
        otherWrites.Join();
        Assert.Equal(payload, read);
        Assert.True(ExclusiveIsFree(other, pages[0]));
        TestDatabases.AwaitPoll(() => payload.Zip(store.Resolve(descriptor)).Count(pair => pair.First != pair.Second) == 1);
    }

    [Fact]
    public void An_exclusive_open_reads_a_chained_long_value_with_no_lock()
    {
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, JetOpenMode.ShareExclusive);
        var store = new LongValueStore(channel);
        (byte[] descriptor, _) = WriteLongValue(channel, store, Payload(10_000));
        channel.ReadConsistent(() =>
        {
            Assert.Equal(Payload(10_000), store.Resolve(descriptor));
            return 0;
        });
        Assert.False(File.Exists(JetLockFile.PathFor(copy.Path)));
    }

    // A long value written in a transaction of its own; its descriptor and the pages it took, the first page first.
    private static (byte[] Descriptor, IReadOnlyList<int> Pages) WriteLongValue(PageChannel channel, LongValueStore store, byte[] payload)
    {
        channel.BeginTransaction();
        (byte[] descriptor, IReadOnlyList<int> pages, _) = store.Write(payload);
        channel.CommitTransaction();
        return (descriptor, pages);
    }

    // The same, written by a channel of its own — as another user's, before LibRed's read-only channel reads it.
    private static (byte[] Descriptor, IReadOnlyList<int> Pages) WriteLongValueAsOtherChannel(string path, byte[] payload)
    {
        using var writer = PageChannel.Open(path, JetOpenMode.Default);
        return WriteLongValue(writer, new LongValueStore(writer), payload);
    }

    private static byte[] Payload(int length)
    {
        byte[] payload = new byte[length];
        for (int i = 0; i < length; i++) payload[i] = (byte)(i * 7 % 251);
        return payload;
    }

    // A thread of its own rather than the pool's: a write waiting for a lock blocks its thread, and under the suite's
    // parallel load a pool work item can wait longer than ACE's retries to be started.
    private static Thread OnOwnThread(Action work)
    {
        var thread = new Thread(() => work()) { IsBackground = true };
        thread.Start();
        return thread;
    }

    private static JetLockFile OtherUserOf(string databasePath) =>
        JetLockFile.Open(JetLockFile.PathFor(databasePath)!, createIfMissing: false);

    private static void HoldExclusive(JetLockFile other, int page)
    {
        (long offset, long length) = JetLockLayout.ExclusiveRange(JetLockRegion.WriteRead, page, OtherUser);
        Assert.True(other.TryLock(offset, length));
    }

    private static void ReleaseExclusive(JetLockFile other, int page)
    {
        (long offset, long length) = JetLockLayout.ExclusiveRange(JetLockRegion.WriteRead, page, OtherUser);
        other.Unlock(offset, length);
    }

    // Whether user 2 could take its exclusive lock on the page now; taken, it is let go at once.
    private static bool ExclusiveIsFree(JetLockFile other, int page)
    {
        (long offset, long length) = JetLockLayout.ExclusiveRange(JetLockRegion.WriteRead, page, OtherUser);
        if (!other.TryLock(offset, length)) return false;
        other.Unlock(offset, length);
        return true;
    }

    // Whether user 2 could take its shared byte on the page now.
    private static bool SharedIsFree(JetLockFile other, int page)
    {
        long shared = JetLockLayout.SharedByte(JetLockRegion.WriteRead, page, OtherUser);
        if (!other.TryLock(shared, 1)) return false;
        other.Unlock(shared, 1);
        return true;
    }

    private static void WriteMarker(PageChannel channel, int page, byte marker)
    {
        byte[] bytes = channel.ReadPage(page).Span.ToArray();
        bytes[100] = marker;
        channel.WritePage(page, bytes);
    }

    // A page written into the file while LibRed has it open, as another process's write lands.
    private static void WriteAsOtherUser(string path, int page, byte[] bytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        stream.Seek((long)page * Format.PageSize, SeekOrigin.Begin);
        stream.Write(bytes);
    }

    private static byte[] Filled(byte value)
    {
        byte[] page = new byte[Format.PageSize];
        page.AsSpan().Fill(value);
        return page;
    }

    private static int Slot(string path, int user) =>
        BinaryPrimitives.ReadUInt16LittleEndian(
            TestDatabases.ReadPage(path, 0).AsSpan(Format.CommitByteTableOffset + user * Format.CommitByteSlotSize));

    private static void WriteSlot(string path, int user, ushort value)
    {
        byte[] bytes = new byte[Format.CommitByteSlotSize];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, value);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        stream.Seek(Format.CommitByteTableOffset + user * Format.CommitByteSlotSize, SeekOrigin.Begin);
        stream.Write(bytes);
    }
}
