using System.Diagnostics;
using LibRed.IO;
using Xunit;

namespace LibRed.Core.Tests;

// A connection's lock table (docs/format/locking.md §3, §6.1): one user per connection, whose holders of one lock share
// the operating-system lock, and its own shared byte never stands in the way of its own exclusive lock — which, with no
// byte of its own held, is ACE's single range, and only when the connection holds its byte is an upgrade: the other
// users' bytes on top of its own. "The other user" is a second JetLockFile handle as
// user 2, which conflicts with LibRed's own exactly as another process's would.
public class TableLockTests
{
    private const string WindowsOnly = "Lock-file locking is Windows-only for now.";
    private const int OtherUser = 2;
    private const int Page = 100;

    [Fact]
    public void A_process_holding_a_tables_shared_byte_takes_it_exclusively_as_an_upgrade_and_keeps_the_byte_after()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-tablelock-");
        using JetUserRegistration registration = JetUserRegistration.Connect(copy.Path, ace: true, readOnly: false, () => File.ReadAllBytes(copy.Path)[0xE00..0x1000], out _)!;
        using JetLockFile other = OtherUserOf(copy.Path);
        Assert.Equal(1, registration.User);
        long window = JetLockLayout.PageWindow(JetLockRegion.TableRead, Page);

        Assert.True(registration.Lock(JetLockRegion.TableRead, Page, exclusive: false, JetLockPurpose.Table, "T"));
        Assert.False(registration.Lock(JetLockRegion.TableRead, Page, exclusive: false, JetLockPurpose.Table, "T"));   // joined
        Assert.False(IsFree(other, window + 1, 1));
        Assert.True(SharedIsFree(other));
        Assert.False(ExclusiveIsFree(other));

        // The upgrade: every other user's byte, window + 2 for 255 bytes for user 1 — not ACE's single range, whose
        // last byte (window + 257) it leaves free.
        Assert.True(registration.Lock(JetLockRegion.TableRead, Page, exclusive: true, JetLockPurpose.Table, "T"));
        Assert.False(SharedIsFree(other));
        Assert.False(IsFree(other, window + 2, 1));
        Assert.False(IsFree(other, window + 256, 1));
        Assert.True(IsFree(other, window + 257, 1));

        // Let go of, the process's readers keep their byte; the last of them lets go of it.
        registration.Unlock(JetLockRegion.TableRead, Page, exclusive: true);
        Assert.True(SharedIsFree(other));
        Assert.False(ExclusiveIsFree(other));
        registration.Unlock(JetLockRegion.TableRead, Page, exclusive: false);
        Assert.False(ExclusiveIsFree(other));
        registration.Unlock(JetLockRegion.TableRead, Page, exclusive: false);
        Assert.True(ExclusiveIsFree(other));
    }

    [Fact]
    public void An_exclusive_table_lock_taken_without_the_processs_byte_is_ACEs_single_range_and_is_kept_whole_until_a_reader_that_joined_it_lets_go()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-tablelock-");
        using JetUserRegistration registration = JetUserRegistration.Connect(copy.Path, ace: true, readOnly: false, () => File.ReadAllBytes(copy.Path)[0xE00..0x1000], out _)!;
        using JetLockFile other = OtherUserOf(copy.Path);
        long window = JetLockLayout.PageWindow(JetLockRegion.TableRead, Page);

        // One range from window + 1, 256 + n long (257 for user 1), as ACE takes a design change's.
        Assert.True(registration.Lock(JetLockRegion.TableRead, Page, exclusive: true, JetLockPurpose.Table, "T"));
        Assert.False(IsFree(other, window + 1, 1));
        Assert.False(IsFree(other, window + 257, 1));
        Assert.True(IsFree(other, window + 258, 1));
        Assert.False(registration.Lock(JetLockRegion.TableRead, Page, exclusive: false, JetLockPurpose.Table, "T"));   // joined, no OS call
        Assert.False(SharedIsFree(other));

        // When the exclusive lock is released, the whole range stays held for the reader that joined it, as ACE
        // keeps it, and goes with the reader.
        registration.Unlock(JetLockRegion.TableRead, Page, exclusive: true);
        Assert.False(IsFree(other, window + 1, 1));
        Assert.False(IsFree(other, window + 257, 1));
        Assert.False(SharedIsFree(other));
        registration.Unlock(JetLockRegion.TableRead, Page, exclusive: false);
        Assert.True(ExclusiveIsFree(other));
        Assert.True(IsFree(other, window + 1, 257));
    }

    [Fact]
    public void An_exclusive_table_lock_asked_for_while_the_range_is_kept_for_a_reader_joins_it()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-tablelock-");
        using JetUserRegistration registration = JetUserRegistration.Connect(copy.Path, ace: true, readOnly: false, () => File.ReadAllBytes(copy.Path)[0xE00..0x1000], out _)!;
        using JetLockFile other = OtherUserOf(copy.Path);
        long window = JetLockLayout.PageWindow(JetLockRegion.TableRead, Page);

        Assert.True(registration.Lock(JetLockRegion.TableRead, Page, exclusive: true, JetLockPurpose.Table, "T"));
        Assert.False(registration.Lock(JetLockRegion.TableRead, Page, exclusive: false, JetLockPurpose.Table, "T"));
        registration.Unlock(JetLockRegion.TableRead, Page, exclusive: true);

        // Taken again with the range kept for the reader: joined, no operating-system call, nothing refused.
        Assert.False(registration.Lock(JetLockRegion.TableRead, Page, exclusive: true, JetLockPurpose.Table, "T"));
        Assert.False(IsFree(other, window + 1, 1));
        registration.Unlock(JetLockRegion.TableRead, Page, exclusive: false);
        Assert.False(IsFree(other, window + 1, 1));   // the exclusive holder still has it
        registration.Unlock(JetLockRegion.TableRead, Page, exclusive: true);
        Assert.True(IsFree(other, window + 1, 257));
    }

    [Fact]
    public void A_page_write_lock_is_still_ACEs_single_range()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-tablelock-");
        using JetUserRegistration registration = JetUserRegistration.Connect(copy.Path, ace: true, readOnly: false, () => File.ReadAllBytes(copy.Path)[0xE00..0x1000], out _)!;
        using JetLockFile other = OtherUserOf(copy.Path);
        (long offset, long length) = JetLockLayout.ExclusiveRange(JetLockRegion.WriteRead, Page, registration.User);

        Assert.True(registration.Lock(JetLockRegion.WriteRead, Page, exclusive: true, JetLockPurpose.PageWrite));
        Assert.False(IsFree(other, offset, 1));
        Assert.False(IsFree(other, offset + length - 1, 1));
        Assert.True(IsFree(other, offset + length, 1));
        registration.Unlock(JetLockRegion.WriteRead, Page, exclusive: true);
        Assert.True(IsFree(other, offset, length));
    }

    // ACE's upgrade by user n holding its own byte (measured for users 1, 2, 3 and 5, on a chained memo's first page a
    // DELETE removes and on a parent's index page the transaction's child row pinned): the range above its byte first,
    // from byte n + 1 and always 255 bytes long, then the range below it, bytes 1 to n - 1; let go in that order, the
    // byte last. For user 3: bytes 4..258, then 1..2.
    [Fact]
    public void An_upgrade_by_user_3_takes_255_bytes_above_its_own_and_then_the_two_below()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-tablelock-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;
        try
        {
            using JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: true);
            Assert.True(other.TryLock(JetLockLayout.UserByte(1), 2));
            Assert.True(other.TryLock(JetLockLayout.SessionByte(1), 2));
            using (JetUserRegistration registration = JetUserRegistration.Connect(copy.Path, ace: true, readOnly: false, () => File.ReadAllBytes(copy.Path)[0xE00..0x1000], out _)!)
            {
                Assert.Equal(3, registration.User);
                long window = JetLockLayout.PageWindow(JetLockRegion.WriteRead, Page);
                Assert.Equal(((window + 4, 255L), ((long, long)?)(window + 1, 2L)), JetLockLayout.UpgradeRanges(JetLockRegion.WriteRead, Page, 3));

                Assert.True(registration.Lock(JetLockRegion.WriteRead, Page, exclusive: false, JetLockPurpose.LongValueRead));
                Assert.False(IsFree(other, window + 3, 1));
                Assert.True(IsFree(other, window + 1, 2));
                Assert.True(IsFree(other, window + 4, 255));

                Assert.True(registration.Lock(JetLockRegion.WriteRead, Page, exclusive: true, JetLockPurpose.LongValueReplace));
                Assert.False(IsFree(other, window + 1, 1));
                Assert.False(IsFree(other, window + 2, 1));
                Assert.False(IsFree(other, window + 4, 1));
                Assert.False(IsFree(other, window + 258, 1));
                Assert.True(IsFree(other, window + 259, 1));   // where its single range, 259 long, would end

                // Another user's byte under the range below refuses it, and what was taken above is let go.
                registration.Unlock(JetLockRegion.WriteRead, Page, exclusive: true);
                Assert.True(IsFree(other, window + 4, 255));
                Assert.True(other.TryLock(window + 2, 1));
                Assert.Null(registration.Lock(JetLockRegion.WriteRead, Page, exclusive: true, JetLockPurpose.CatalogRewrite));
                Assert.True(IsFree(other, window + 4, 255));
                Assert.False(IsFree(other, window + 3, 1));   // its own byte stays
                other.Unlock(window + 2, 1);

                registration.Unlock(JetLockRegion.WriteRead, Page, exclusive: false);
                Assert.True(IsFree(other, window + 1, 258));
            }
        }
        finally { TemporaryDatabase.Delete(lockPath); }   // the simulated users never close as users would
    }

    // A shared holder that joins the connection's own exclusive range makes no lock call, as ACE's makes none (measured:
    // a child row's check of a parent the transaction had just inserted locked nothing on the parent's index page), and
    // when the range is let go nothing is taken for it: ACE's COMMIT unlocked the range in one call and took no byte.
    // The next shared holder to come takes the byte.
    [Fact]
    public void A_shared_holder_under_the_connections_own_page_range_holds_nothing_once_the_range_is_let_go()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-tablelock-");
        using JetUserRegistration registration = JetUserRegistration.Connect(copy.Path, ace: true, readOnly: false, () => File.ReadAllBytes(copy.Path)[0xE00..0x1000], out _)!;
        using JetLockFile other = OtherUserOf(copy.Path);
        long window = JetLockLayout.PageWindow(JetLockRegion.WriteRead, Page);

        Assert.True(registration.Lock(JetLockRegion.WriteRead, Page, exclusive: true, JetLockPurpose.PageWrite));
        Assert.False(registration.Lock(JetLockRegion.WriteRead, Page, exclusive: false, JetLockPurpose.ReferencedKey));   // joined
        registration.Unlock(JetLockRegion.WriteRead, Page, exclusive: true);
        Assert.True(IsFree(other, window + 1, 257));   // the whole window: no byte was taken for the holder left

        // A reader coming while that holder remains takes the byte, and it goes with the last of them.
        Assert.True(registration.Lock(JetLockRegion.WriteRead, Page, exclusive: false, JetLockPurpose.LongValueRead));
        Assert.False(IsFree(other, window + 1, 1));
        registration.Unlock(JetLockRegion.WriteRead, Page, exclusive: false);
        Assert.False(IsFree(other, window + 1, 1));
        registration.Unlock(JetLockRegion.WriteRead, Page, exclusive: false);
        Assert.True(IsFree(other, window + 1, 257));
    }

    [Fact]
    public void A_table_lock_another_user_holds_is_retried_as_ACE_retries_and_then_refused_with_3211()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-tablelock-");
        using JetUserRegistration registration = JetUserRegistration.Connect(copy.Path, ace: true, readOnly: false, () => File.ReadAllBytes(copy.Path)[0xE00..0x1000], out _)!;
        using JetLockFile other = OtherUserOf(copy.Path);
        long shared = JetLockLayout.SharedByte(JetLockRegion.TableRead, Page, OtherUser);
        Assert.True(other.TryLock(shared, 1));

        var wait = Stopwatch.StartNew();
        var refused = Assert.Throws<InvalidOperationException>(
            () => registration.Lock(JetLockRegion.TableRead, Page, exclusive: true, JetLockPurpose.Table, "Orders"));
        wait.Stop();
        Assert.Equal(
            "The database engine could not lock table 'Orders' because it is already in use by another person or process.",
            refused.Message);
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);

        // Nothing is left behind: its own byte, taken for the attempt, went with it.
        Assert.True(IsFree(other, JetLockLayout.SharedByte(JetLockRegion.TableRead, Page, registration.User), 1));
        other.Unlock(shared, 1);
    }

    [Fact]
    public void An_exclusive_open_takes_no_table_locks_and_a_file_of_any_extension_is_a_users()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-tablelock-");
        string lockFile = JetLockFile.PathFor(copy.Path)!;

        using (JetDatabase exclusive = JetDatabase.Open(copy.Path, JetOpenMode.ShareExclusive))
        {
            Assert.Null(exclusive.Channel.UserNumber);
            exclusive.ReadConsistent(() => exclusive.OpenTable("Customers").Rows().Take(1).ToList());
            exclusive.BeginTransaction();
            exclusive.OpenTable("Customers");
            Assert.False(File.Exists(lockFile));
            exclusive.Rollback();
        }

        // A file of any other extension is locked like any database, in the lock file its format names: ACE opening
        // an ACE-format file named c.dat registers in c.laccdb (measured), and a Jet 4 file of any name in an .ldb.
        string copied = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "libred-tablelock-");
        string renamed = Path.ChangeExtension(copied, ".dat");
        File.Move(copied, renamed);
        try
        {
            using JetDatabase shared = JetDatabase.Open(renamed, JetOpenMode.Default);
            using JetDatabase second = JetDatabase.Open(renamed, JetOpenMode.Default);
            Assert.Equal(1, shared.Channel.UserNumber);
            Assert.Equal(2, second.Channel.UserNumber);
            Assert.True(File.Exists(Path.ChangeExtension(renamed, ".laccdb")));
            Assert.Equal(Path.ChangeExtension(renamed, ".laccdb"), JetLockFile.PathFor(renamed, ace: true));
            Assert.Equal(Path.ChangeExtension(renamed, ".ldb"), JetLockFile.PathFor(renamed, ace: false));
            shared.BeginTransaction();
            shared.OpenTable("Customers");
            second.CreateIndex("Customers", "IxCity", [("City", false)]);
            shared.Rollback();
        }
        finally
        {
            TemporaryDatabase.Delete(renamed);
            File.Delete(Path.ChangeExtension(renamed, ".laccdb"));
        }
    }

    // Outside every statement, an enumeration of a table's rows holds its table-read byte from its first row until it
    // ends or is disposed, in a transaction or not — as ACE's open reader holds it until closed, not to COMMIT (measured,
    // locking.md §6.1) — and another user's design lock refuses it with 3008.
    [Fact]
    public void A_Core_API_enumeration_outside_a_statement_holds_the_tables_read_byte_until_it_is_disposed()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-tablelock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        using JetLockFile other = OtherUserOf(copy.Path);
        Storage.Table customers = database.OpenTable("Customers");
        int tdef = customers.Definition.DefinitionPage;
        (long offset, long length) = JetLockLayout.ExclusiveRange(JetLockRegion.TableRead, tdef, OtherUser);
        Assert.True(IsFree(other, offset, length));

        foreach (bool inTransaction in (bool[])[false, true])
        {
            if (inTransaction) database.BeginTransaction();
            using (IEnumerator<object?[]> rows = customers.Rows().GetEnumerator())
            {
                Assert.True(rows.MoveNext());
                Assert.False(IsFree(other, offset, length));
                Assert.True(IsFree(other, JetLockLayout.SharedByte(JetLockRegion.TableRead, tdef, OtherUser), 1));
            }
            Assert.True(IsFree(other, offset, length));
            // Read to its end, it lets go as it ends.
            using (IEnumerator<object?[]> rows = customers.Rows().GetEnumerator())
            {
                while (rows.MoveNext()) { }
                Assert.True(IsFree(other, offset, length));
            }
            if (inTransaction) database.Rollback();
        }

        // Another user changing the table's design refuses the enumeration, once ACE's retries are spent. An
        // enumeration outside a statement is a read-only recordset opened for it, which opens the table once: ACE's
        // DAO OpenRecordset of Customers in this file — read-only table-type, and a snapshot — beside another handle's
        // exclusive lock on the table's region-4 window fails with 3008 after one round of its retries, 21 attempts
        // (measured: 2195.6 ms and 2167.9 ms). A SQL SELECT, which opens the table twice, makes two rounds.
        Assert.True(other.TryLock(offset, length));
        var wait = Stopwatch.StartNew();
        var refused = Assert.Throws<InvalidOperationException>(() => customers.Rows().First());
        wait.Stop();
        Assert.Equal(
            "The table 'Customers' is already opened exclusively by another user, or it is already open through the user interface and cannot be manipulated programmatically.",
            refused.Message);
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 3800);
        other.Unlock(offset, length);
        Assert.NotEmpty(customers.Rows().Take(1).ToList());
        Assert.True(IsFree(other, offset, length));
    }

    // A write through the Core API is an updatable recordset opened for it and closed after it. ACE's DAO
    // OpenRecordset of a table, updatable, beside another handle's exclusive lock on one of the table's windows
    // (measured, each one round of 21 attempts, about 2.19 s): region 4 — 3008; region 6 — 3009, "You tried to lock
    // table '…' while opening it…"; region 5 — 3008; each naming the table.
    [Theory]
    [InlineData((int)JetLockRegion.TableRead, "The table 'Customers' is already opened exclusively by another user, or it is already open through the user interface and cannot be manipulated programmatically.")]
    [InlineData((int)JetLockRegion.TableDenyWrite, "You tried to lock table 'Customers' while opening it, but the table cannot be locked because it is currently in use. Wait a moment, and then try the operation again.")]
    [InlineData((int)JetLockRegion.TableWrite, "The table 'Customers' is already opened exclusively by another user, or it is already open through the user interface and cannot be manipulated programmatically.")]
    public void A_Core_API_write_to_a_table_another_user_holds_is_refused_as_a_recordsets_open_is(int region, string error)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-tablelock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        using JetLockFile other = OtherUserOf(copy.Path);
        Storage.Table customers = database.OpenTable("Customers");
        (Storage.RowId id, object?[] values) = customers.Rows().WithIds().First();
        (long offset, long length) = JetLockLayout.ExclusiveRange((JetLockRegion)region, customers.Definition.DefinitionPage, OtherUser);
        Assert.True(other.TryLock(offset, length));

        var wait = Stopwatch.StartNew();
        var refused = Assert.Throws<InvalidOperationException>(() => customers.Update(id, values, new HashSet<int> { 1 }));
        wait.Stop();
        Assert.Equal(error, refused.Message);
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 3800);

        other.Unlock(offset, length);
        customers.Update(id, values, new HashSet<int> { 1 });
        foreach (JetLockRegion each in (JetLockRegion[])[JetLockRegion.TableRead, JetLockRegion.TableWrite, JetLockRegion.TableDenyWrite])
        {
            (long window, long whole) = JetLockLayout.ExclusiveRange(each, customers.Definition.DefinitionPage, OtherUser);
            Assert.True(IsFree(other, window, whole));
        }
    }

    // A connection's own design change of a table it has in use through the Core API is refused at once with 3211.
    // ACE's DAO (measured on a shared open, a TableDef change through the Database the recordset is open on):
    // refused with 3211, in under 20 ms and with no lock call, while a read-only table-type recordset, a snapshot or an
    // updatable recordset is open on the table; and inside a workspace transaction that has written the table
    // (AddNew, Update), with the recordset closed too. It goes ahead once the recordset is closed, and after
    // CommitTrans. The same on an exclusive open, which takes no lock at all (measured, DAO alone on the file,
    // OpenDatabase exclusive: 3211 beside a read-only and beside an updatable table-type recordset, the change going
    // ahead once each is closed; 3211 after an Edit and Update inside BeginTrans with the recordset closed, and ahead
    // after CommitTrans).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_connections_own_design_change_is_refused_beside_its_own_Core_API_enumeration_and_after_its_transactions_write(bool exclusive)
    {
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-tablelock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, exclusive ? JetOpenMode.ShareExclusive : JetOpenMode.Default);
        Storage.Table customers = database.OpenTable("Customers");
        const string InUse = "The database engine could not lock table 'Customers' because it is already in use by another person or process.";
        int column = 0;
        bool Alter() => database.AddColumn("Customers", new Catalog.ColumnSpec("N" + ++column, Catalog.JetDataType.Int32, 4, IsFixedLength: true));

        using (IEnumerator<object?[]> rows = customers.Rows().GetEnumerator())
        {
            Assert.True(rows.MoveNext());
            var wait = Stopwatch.StartNew();
            Assert.Equal(InUse, Assert.Throws<InvalidOperationException>(() => Alter()).Message);
            Assert.InRange(wait.ElapsedMilliseconds, 0, 1000);
        }
        Alter();   // the enumeration disposed

        customers = database.OpenTable("Customers");
        (Storage.RowId id, object?[] values) = customers.Rows().WithIds().First();
        database.BeginTransaction();
        customers.Update(id, values, new HashSet<int> { 1 });
        Assert.Equal(InUse, Assert.Throws<InvalidOperationException>(() => Alter()).Message);
        database.Commit();
        Alter();
    }

    // On an exclusive open a rollback closes the enumeration begun inside its transaction as on a shared one (measured,
    // DAO alone on the file, OpenDatabase exclusive: a read-only and an updatable table-type recordset opened and moved
    // after BeginTrans fail their next move after Rollback with 3420).
    [Fact]
    public void On_an_exclusive_open_a_rollback_closes_a_Core_API_enumeration_begun_inside_its_transaction()
    {
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-tablelock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.ShareExclusive);
        Storage.Table customers = database.OpenTable("Customers");

        database.BeginTransaction();
        using IEnumerator<object?[]> inside = customers.Rows().GetEnumerator();
        Assert.True(inside.MoveNext());
        database.Rollback();
        Assert.Equal("Object invalid or no longer set.", Assert.Throws<InvalidOperationException>(() => inside.MoveNext()).Message);
    }

    // A rollback closes the enumerations of a table begun, outside a statement, inside the transaction it rolls back.
    // ACE's DAO (measured): after BeginTrans, a read-only and an updatable table-type recordset opened and moved, then
    // Rollback — the rollback lets go of their table locks and their next move fails with 3420, "Object invalid or no
    // longer set."; a recordset opened before BeginTrans moves on after the Rollback and keeps its lock to its Close.
    [Fact]
    public void A_rollback_closes_a_Core_API_enumeration_begun_inside_its_transaction()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-tablelock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        using JetLockFile other = OtherUserOf(copy.Path);
        Storage.Table customers = database.OpenTable("Customers");
        (long offset, long length) = JetLockLayout.ExclusiveRange(JetLockRegion.TableRead, customers.Definition.DefinitionPage, OtherUser);

        using (IEnumerator<object?[]> before = customers.Rows().GetEnumerator())
        {
            Assert.True(before.MoveNext());
            database.BeginTransaction();
            Assert.True(before.MoveNext());
            database.Rollback();
            Assert.True(before.MoveNext());
            Assert.False(IsFree(other, offset, length));
        }
        Assert.True(IsFree(other, offset, length));

        database.BeginTransaction();
        using IEnumerator<object?[]> inside = customers.Rows().GetEnumerator();
        Assert.True(inside.MoveNext());
        Assert.False(IsFree(other, offset, length));
        database.Rollback();
        Assert.True(IsFree(other, offset, length));
        Assert.Equal("Object invalid or no longer set.", Assert.Throws<InvalidOperationException>(() => inside.MoveNext()).Message);
        // A new enumeration is a new recordset.
        Assert.NotEmpty(customers.Rows().Take(1).ToList());
    }

    private static JetLockFile OtherUserOf(string databasePath) =>
        JetLockFile.Open(JetLockFile.PathFor(databasePath)!, createIfMissing: false);

    private static bool IsFree(JetLockFile other, long offset, long length)
    {
        if (!other.TryLock(offset, length)) return false;
        other.Unlock(offset, length);
        return true;
    }

    private static bool SharedIsFree(JetLockFile other) =>
        IsFree(other, JetLockLayout.SharedByte(JetLockRegion.TableRead, Page, OtherUser), 1);

    private static bool ExclusiveIsFree(JetLockFile other)
    {
        (long offset, long length) = JetLockLayout.ExclusiveRange(JetLockRegion.TableRead, Page, OtherUser);
        return IsFree(other, offset, length);
    }
}
