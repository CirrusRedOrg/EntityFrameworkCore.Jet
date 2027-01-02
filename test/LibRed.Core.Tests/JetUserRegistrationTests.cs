using System.Text;
using LibRed.IO;
using Xunit;

namespace LibRed.Core.Tests;

// A shared open registers its channel as a Jet user of the database, as ACE does (docs/format/locking.md §2, §5): the
// lock file beside it, the user's group-0 and group-1 bytes, and its 64-byte record. "The other user" is a second
// JetLockFile handle, which conflicts with LibRed's own exactly as another process's would.
public class JetUserRegistrationTests
{
    private const string WindowsOnly = "Lock-file registration is Windows-only for now.";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_shared_open_creates_the_lock_file_holds_user_1_and_writes_its_record(bool readOnly)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;

        using (JetDatabase database = JetDatabase.Open(copy.Path, readOnly ? JetOpenMode.Read : JetOpenMode.Default))
        {
            Assert.True(File.Exists(lockPath));
            Assert.Equal(1, database.Channel.UserNumber);
            using (JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: false))
            {
                Assert.False(other.TryLock(JetLockLayout.UserByte(1), 1));
                // The group-1 byte marks row-level locking, which ACE's connection opened for writing asks for and its
                // read-only one (Mode=Read) does not: alone, that holds its group-0 byte only (measured).
                Assert.Equal(readOnly, other.TryLock(JetLockLayout.SessionByte(1), 1));
            }

            byte[] records = ReadLockFile(lockPath);
            Assert.Equal(JetLockLayout.UserRecordSize, records.Length);
            Assert.Equal(MeasuredRecord(Environment.MachineName), records);
        }

        Assert.False(File.Exists(lockPath));
    }

    // ACE, two and three OLE DB connections in one process on a copy of this file (measured): each has a handle of its
    // own on the lock file, users 1, 2 and 3 are held, the file is 64 bytes a user; a read-only connection is a user
    // too. The one closed lets its number go, the file keeps its length, and the last to close deletes it.
    [Fact]
    public void Every_channel_on_the_file_in_one_process_is_a_user_of_its_own()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;

        JetDatabase first = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        try
        {
            using (JetDatabase second = JetDatabase.Open(copy.Path))
            {
                Assert.Equal(1, first.Channel.UserNumber);
                Assert.Equal(2, second.Channel.UserNumber);
                byte[] records = ReadLockFile(lockPath);
                Assert.Equal(2 * JetLockLayout.UserRecordSize, records.Length);
                Assert.Equal(MeasuredRecord(Environment.MachineName), records[JetLockLayout.UserRecordSize..]);
                using JetLockFile both = JetLockFile.Open(lockPath, createIfMissing: false);
                Assert.False(both.TryLock(JetLockLayout.UserByte(2), 1));
                Assert.False(both.TryLock(JetLockLayout.SessionByte(2), 1));
            }

            // The second's close gave its own number back and left the first's alone.
            Assert.True(File.Exists(lockPath));
            Assert.Equal(2 * JetLockLayout.UserRecordSize, ReadLockFile(lockPath).Length);
            using (JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: false))
            {
                Assert.False(other.TryLock(JetLockLayout.UserByte(1), 1));
                Assert.False(other.TryLock(JetLockLayout.SessionByte(1), 1));
                Assert.True(other.TryLock(JetLockLayout.UserByte(2), 1));
                other.Unlock(JetLockLayout.UserByte(2), 1);
            }

            // The next to open takes the lowest free number again.
            using JetDatabase third = JetDatabase.Open(copy.Path, JetOpenMode.Default);
            Assert.Equal(2, third.Channel.UserNumber);
        }
        finally { first.Dispose(); }

        Assert.False(File.Exists(lockPath));
    }

    [Fact]
    public void With_user_1_taken_the_open_becomes_user_2_and_leaves_the_lock_file_to_the_other_user()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;

        using (JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: true))
        {
            Assert.True(other.TryLock(JetLockLayout.SessionByte(1), 1));
            Assert.True(other.TryLock(JetLockLayout.UserByte(1), 1));
            other.Write(0, JetLockLayout.UserRecord("OTHERMACHINE"u8, "Admin"u8));

            using (JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default))
            {
                Assert.Equal(2, database.Channel.UserNumber);
                byte[] records = ReadLockFile(lockPath);
                Assert.Equal(2 * JetLockLayout.UserRecordSize, records.Length);
                Assert.Equal(MeasuredRecord("OTHERMACHINE"), records[..JetLockLayout.UserRecordSize]);
                Assert.Equal(MeasuredRecord(Environment.MachineName), records[JetLockLayout.UserRecordSize..]);
                Assert.False(other.TryLock(JetLockLayout.UserByte(2), 1));
                Assert.False(other.TryLock(JetLockLayout.SessionByte(2), 1));
            }

            // Not alone at close: the file stays, and user 2's bytes are free again.
            Assert.True(File.Exists(lockPath));
            Assert.True(other.TryLock(JetLockLayout.UserByte(2), 1));
            Assert.True(other.TryLock(JetLockLayout.SessionByte(2), 1));
            other.Unlock(JetLockLayout.UserByte(2), 1);
            other.Unlock(JetLockLayout.SessionByte(2), 1);
            other.Unlock(JetLockLayout.UserByte(1), 1);
            other.Unlock(JetLockLayout.SessionByte(1), 1);
        }

        // Alone, it is user 1 again, and the last to close deletes the file.
        using (JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default))
            Assert.Equal(1, database.Channel.UserNumber);
        Assert.False(File.Exists(lockPath));
    }

    [Fact]
    public void Closing_frees_both_bytes_and_keeps_the_file_while_another_user_is_connected()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;

        try
        {
            using JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: true);
            Assert.True(other.TryLock(JetLockLayout.SessionByte(2), 1));
            Assert.True(other.TryLock(JetLockLayout.UserByte(2), 1));

            using (JetDatabase database = JetDatabase.Open(copy.Path))
                Assert.Equal(1, database.Channel.UserNumber);

            Assert.True(File.Exists(lockPath));
            Assert.True(other.TryLock(JetLockLayout.UserByte(1), 1));
            Assert.True(other.TryLock(JetLockLayout.SessionByte(1), 1));
            other.Unlock(JetLockLayout.UserByte(1), 1);
            other.Unlock(JetLockLayout.SessionByte(1), 1);
            other.Unlock(JetLockLayout.UserByte(2), 1);
            other.Unlock(JetLockLayout.SessionByte(2), 1);
        }
        finally { TemporaryDatabase.Delete(lockPath); }   // the simulated user never closes as a user would
    }

    [Fact]
    public void A_lock_file_left_by_a_crashed_user_is_reused_and_then_deleted()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;

        // Two dead users' records, nothing locked: what a killed process leaves.
        byte[] stale = new byte[2 * JetLockLayout.UserRecordSize];
        stale.AsSpan().Fill((byte)'X');
        File.WriteAllBytes(lockPath, stale);

        using (JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default))
        {
            Assert.Equal(1, database.Channel.UserNumber);
            byte[] records = ReadLockFile(lockPath);
            Assert.Equal(MeasuredRecord(Environment.MachineName), records[..JetLockLayout.UserRecordSize]);
            Assert.Equal(stale[JetLockLayout.UserRecordSize..], records[JetLockLayout.UserRecordSize..]);
        }

        Assert.False(File.Exists(lockPath));
    }

    // Connection control (locking.md §5.4): ACE's user 1 setting "Jet OLEDB:Connection Control" to 1 holds its byte of
    // group 5, 0x10000501. A newcomer refused the whole group finds that byte refused, reads user 1's record, lets its
    // own bytes go and fails with 3734 naming the record (measured). Once the bar is lifted it connects.
    [Fact]
    public void An_open_while_a_connected_user_bars_new_connections_is_refused_naming_that_user()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;
        long bar = JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlGroup, 1);

        try
        {
            using JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: true);
            Assert.True(other.TryLock(JetLockLayout.SessionByte(1), 1));
            Assert.True(other.TryLock(JetLockLayout.UserByte(1), 1));
            other.Write(0, JetLockLayout.UserRecord("OTHERMACHINE"u8, "Admin"u8));
            Assert.True(other.TryLock(bar, 1));

            IOException refused = Assert.Throws<IOException>(() => JetDatabase.Open(copy.Path, JetOpenMode.Default).Dispose());
            Assert.Equal(
                "The database has been placed in a state by user 'Admin' on machine 'OTHERMACHINE' that prevents it from being opened or locked.",
                refused.Message);
            AssertUser2Free(other);

            other.Unlock(bar, 1);
            using (JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default))
                Assert.Equal(2, database.Channel.UserNumber);

            other.Unlock(JetLockLayout.UserByte(1), 1);
            other.Unlock(JetLockLayout.SessionByte(1), 1);
        }
        finally { TemporaryDatabase.Delete(lockPath); }   // the simulated user never closes as a user would
    }

    // A group-5 byte held by no connected user — here byte 7, user 1 alone connected: the newcomer finds user 1's byte
    // free, starts again from the whole group, and after ten rounds fails with 3733 (measured). The rounds do not wait:
    // ACE's refused connect took no longer than an ordinary one.
    [Fact]
    public void An_open_barred_by_no_connected_user_is_refused_by_an_unknown_user()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;
        long bar = JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlGroup, 7);

        try
        {
            using JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: true);
            Assert.True(other.TryLock(JetLockLayout.SessionByte(1), 1));
            Assert.True(other.TryLock(JetLockLayout.UserByte(1), 1));
            other.Write(0, JetLockLayout.UserRecord("OTHERMACHINE"u8, "Admin"u8));
            Assert.True(other.TryLock(bar, 1));

            IOException refused = Assert.Throws<IOException>(() => JetDatabase.Open(copy.Path, JetOpenMode.Default).Dispose());
            Assert.Equal(
                "The database has been placed in a state by an unknown user that prevents it from being opened or locked.",
                refused.Message);
            AssertUser2Free(other);

            other.Unlock(bar, 1);
            other.Unlock(JetLockLayout.UserByte(1), 1);
            other.Unlock(JetLockLayout.SessionByte(1), 1);
        }
        finally { TemporaryDatabase.Delete(lockPath); }
    }

    // Byte 0 of group 6 held alone bars nothing: the newcomer is granted group 5 and never tries group 6 (measured).
    [Fact]
    public void Group_6_byte_0_held_alone_does_not_stop_an_open()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;
        long followUp = JetLockLayout.UserGroupStart(JetLockLayout.ConnectionControlFollowUpGroup);

        try
        {
            using JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: true);
            Assert.True(other.TryLock(JetLockLayout.SessionByte(1), 1));
            Assert.True(other.TryLock(JetLockLayout.UserByte(1), 1));
            Assert.True(other.TryLock(followUp, 1));

            using (JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default))
                Assert.Equal(2, database.Channel.UserNumber);

            other.Unlock(followUp, 1);
            other.Unlock(JetLockLayout.UserByte(1), 1);
            other.Unlock(JetLockLayout.SessionByte(1), 1);
        }
        finally { TemporaryDatabase.Delete(lockPath); }
    }

    // Group 6 byte 0 held with user 1's group-5 byte: the newcomer, refused byte 0, tries its own and user 1's group-6
    // bytes instead of group 5's, and after ten rounds fails with 3733 — not 3734, though the user barring connections
    // is connected (measured).
    [Fact]
    public void With_group_6_byte_0_held_a_bar_by_a_connected_user_is_refused_as_an_unknown_users()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;
        long followUp = JetLockLayout.UserGroupStart(JetLockLayout.ConnectionControlFollowUpGroup);
        long bar = JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlGroup, 1);

        try
        {
            using JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: true);
            Assert.True(other.TryLock(JetLockLayout.SessionByte(1), 1));
            Assert.True(other.TryLock(JetLockLayout.UserByte(1), 1));
            other.Write(0, JetLockLayout.UserRecord("OTHERMACHINE"u8, "Admin"u8));
            Assert.True(other.TryLock(followUp, 1));
            Assert.True(other.TryLock(bar, 1));

            IOException refused = Assert.Throws<IOException>(() => JetDatabase.Open(copy.Path, JetOpenMode.Default).Dispose());
            Assert.Equal(
                "The database has been placed in a state by an unknown user that prevents it from being opened or locked.",
                refused.Message);
            AssertUser2Free(other);

            other.Unlock(bar, 1);
            other.Unlock(followUp, 1);
            other.Unlock(JetLockLayout.UserByte(1), 1);
            other.Unlock(JetLockLayout.SessionByte(1), 1);
        }
        finally { TemporaryDatabase.Delete(lockPath); }
    }

    // Group 6 byte 0 refused: the newcomer tries the group-6 byte of every user number with a record, highest down,
    // its own included, letting each granted one go; another user's refused byte is the refusal, 3734 naming that user
    // from its record, even though group 5 was never walked (measured).
    [Fact]
    public void With_group_6_byte_0_and_a_connected_users_group_6_byte_held_the_open_is_refused_naming_that_user()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;
        long followUp = JetLockLayout.UserGroupStart(JetLockLayout.ConnectionControlFollowUpGroup);
        long followUpUser1 = JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlFollowUpGroup, 1);
        long bar = JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlGroup, 1);

        try
        {
            using JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: true);
            Assert.True(other.TryLock(JetLockLayout.SessionByte(1), 1));
            Assert.True(other.TryLock(JetLockLayout.UserByte(1), 1));
            other.Write(0, JetLockLayout.UserRecord("OTHERMACHINE"u8, "Admin"u8));
            Assert.True(other.TryLock(followUp, 1));
            Assert.True(other.TryLock(followUpUser1, 1));
            Assert.True(other.TryLock(bar, 1));

            IOException refused = Assert.Throws<IOException>(() => JetDatabase.Open(copy.Path, JetOpenMode.Default).Dispose());
            Assert.Equal(
                "The database has been placed in a state by user 'Admin' on machine 'OTHERMACHINE' that prevents it from being opened or locked.",
                refused.Message);

            other.Unlock(bar, 1);
            other.Unlock(followUpUser1, 1);
            other.Unlock(followUp, 1);
            AssertUser2Free(other);
            other.Unlock(JetLockLayout.UserByte(1), 1);
            other.Unlock(JetLockLayout.SessionByte(1), 1);
        }
        finally { TemporaryDatabase.Delete(lockPath); }
    }

    // Group 6 byte 0 refused and the newcomer's own group-6 byte refused too: the walk of that round ends there, naming
    // no one, and after ten rounds the refusal is 3733 (measured).
    [Fact]
    public void With_group_6_byte_0_and_the_newcomers_own_group_6_byte_held_the_open_is_refused_by_an_unknown_user()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;
        long followUp = JetLockLayout.UserGroupStart(JetLockLayout.ConnectionControlFollowUpGroup);
        long followUpUser2 = JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlFollowUpGroup, 2);
        long bar = JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlGroup, 1);

        try
        {
            using JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: true);
            Assert.True(other.TryLock(JetLockLayout.SessionByte(1), 1));
            Assert.True(other.TryLock(JetLockLayout.UserByte(1), 1));
            other.Write(0, JetLockLayout.UserRecord("OTHERMACHINE"u8, "Admin"u8));
            Assert.True(other.TryLock(followUp, 1));
            Assert.True(other.TryLock(followUpUser2, 1));
            Assert.True(other.TryLock(bar, 1));

            IOException refused = Assert.Throws<IOException>(() => JetDatabase.Open(copy.Path, JetOpenMode.Default).Dispose());
            Assert.Equal(
                "The database has been placed in a state by an unknown user that prevents it from being opened or locked.",
                refused.Message);

            other.Unlock(bar, 1);
            other.Unlock(followUpUser2, 1);
            other.Unlock(followUp, 1);
            AssertUser2Free(other);
            other.Unlock(JetLockLayout.UserByte(1), 1);
            other.Unlock(JetLockLayout.SessionByte(1), 1);
        }
        finally { TemporaryDatabase.Delete(lockPath); }
    }

    // Barring new connections (locking.md §5.4), as ACE's "Jet OLEDB:Connection Control" set to 1 does, a read-only
    // connection's included (measured): user 1 locks and lets go the whole of group 5, then holds its own byte of it,
    // 0x10000501; another open is refused with 3734 naming this machine's record. Set back, the byte is let go and the
    // next open connects.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Barring_new_connections_holds_the_users_group_5_byte_and_refuses_another_open(bool readOnly)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;
        long group5 = JetLockLayout.UserGroupStart(JetLockLayout.ConnectionControlGroup);
        long bar = JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlGroup, 1);

        using (JetDatabase database = JetDatabase.Open(copy.Path, readOnly ? JetOpenMode.Read : JetOpenMode.Default))
        {
            Assert.False(database.BarsNewConnections);
            database.BarsNewConnections = true;
            Assert.True(database.BarsNewConnections);
            using (JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: false))
            {
                Assert.False(other.TryLock(group5, JetLockLayout.UserGroupSize));
                Assert.False(other.TryLock(bar, 1));
                Assert.True(other.TryLock(JetLockLayout.UserGroupStart(JetLockLayout.ConnectionControlFollowUpGroup), 1));
                other.Unlock(JetLockLayout.UserGroupStart(JetLockLayout.ConnectionControlFollowUpGroup), 1);
            }

            IOException refused = Assert.Throws<IOException>(() => JetDatabase.Open(copy.Path, JetOpenMode.Default).Dispose());
            Assert.Equal(
                $"The database has been placed in a state by user 'Admin' on machine '{Environment.MachineName}' that prevents it from being opened or locked.",
                refused.Message);
            Assert.NotNull(database.OpenTable("Customers"));   // its own statements go on

            database.BarsNewConnections = false;
            Assert.False(database.BarsNewConnections);
            using (JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: false))
            {
                Assert.True(other.TryLock(group5, JetLockLayout.UserGroupSize));
                other.Unlock(group5, JetLockLayout.UserGroupSize);
            }
            using (JetDatabase next = JetDatabase.Open(copy.Path, JetOpenMode.Default))
                Assert.Equal(2, next.Channel.UserNumber);
        }

        Assert.False(File.Exists(lockPath));
    }

    // ACE's user barring twice holds its byte until it has set the property back twice, although the property reads 2
    // after the first; an admit holding nothing does nothing (measured).
    [Fact]
    public void Barring_twice_holds_the_bar_until_admitted_twice()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;
        long bar = JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlGroup, 1);

        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        using JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: false);
        database.BarsNewConnections = false;
        Assert.True(other.TryLock(bar, 1));
        other.Unlock(bar, 1);

        database.BarsNewConnections = true;
        database.BarsNewConnections = true;
        database.BarsNewConnections = false;
        Assert.False(database.BarsNewConnections);
        Assert.False(other.TryLock(bar, 1));
        Assert.Throws<IOException>(() => JetDatabase.Open(copy.Path, JetOpenMode.Default).Dispose());

        database.BarsNewConnections = false;
        Assert.True(other.TryLock(bar, 1));
        other.Unlock(bar, 1);
    }

    // Closing while barring lets the byte go, however many times it barred: the bar never outlives the user (measured).
    // Another user stays connected, so the lock file stays to be probed.
    [Fact]
    public void Closing_while_barring_new_connections_lets_the_bar_go()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;
        long bar = JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlGroup, 1);

        try
        {
            using JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: true);
            Assert.True(other.TryLock(JetLockLayout.SessionByte(2), 1));
            Assert.True(other.TryLock(JetLockLayout.UserByte(2), 1));

            using (JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default))
            {
                Assert.Equal(1, database.Channel.UserNumber);
                database.BarsNewConnections = true;
                database.BarsNewConnections = true;
                Assert.False(other.TryLock(bar, 1));
            }

            Assert.True(other.TryLock(JetLockLayout.UserGroupStart(JetLockLayout.ConnectionControlGroup), JetLockLayout.UserGroupSize));
            other.Unlock(JetLockLayout.UserGroupStart(JetLockLayout.ConnectionControlGroup), JetLockLayout.UserGroupSize);
            Assert.True(other.TryLock(JetLockLayout.UserByte(1), 1));
            other.Unlock(JetLockLayout.UserByte(1), 1);
            other.Unlock(JetLockLayout.UserByte(2), 1);
            other.Unlock(JetLockLayout.SessionByte(2), 1);
        }
        finally { TemporaryDatabase.Delete(lockPath); }   // the simulated user never closes as a user would
    }

    // A second user barring while the first bars: refused the whole group, it finds the first's byte refused and stops,
    // holding nothing and raising nothing, and its property reads as set. When the first lets its bar go, a newcomer
    // connects although the second's still reads as set; barring again then holds its own byte (measured).
    [Fact]
    public void A_second_user_barring_holds_nothing_yet_reads_as_barring()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;
        long bar1 = JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlGroup, 1);
        long bar2 = JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlGroup, 2);

        using JetDatabase first = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        using JetDatabase second = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        Assert.Equal(2, second.Channel.UserNumber);
        using JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: false);

        first.BarsNewConnections = true;
        second.BarsNewConnections = true;
        Assert.True(second.BarsNewConnections);
        Assert.False(other.TryLock(bar1, 1));
        Assert.True(other.TryLock(bar2, 1));
        other.Unlock(bar2, 1);

        first.BarsNewConnections = false;
        Assert.True(second.BarsNewConnections);
        using (JetDatabase newcomer = JetDatabase.Open(copy.Path))
            Assert.Equal(3, newcomer.Channel.UserNumber);

        second.BarsNewConnections = true;
        Assert.False(other.TryLock(bar2, 1));
        Assert.Throws<IOException>(() => JetDatabase.Open(copy.Path).Dispose());
        second.BarsNewConnections = false;
        Assert.True(other.TryLock(bar2, 1));
        other.Unlock(bar2, 1);
    }

    // A group-5 byte held by no connected user: the setter is refused the whole group and finds no holder, and holds
    // nothing; the property reads as set (measured).
    [Fact]
    public void Barring_while_a_byte_of_group_5_is_held_by_no_connected_user_holds_nothing()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;
        long stray = JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlGroup, 7);
        long bar = JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlGroup, 1);

        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        using JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: false);
        Assert.True(other.TryLock(stray, 1));
        database.BarsNewConnections = true;
        Assert.True(database.BarsNewConnections);
        Assert.True(other.TryLock(bar, 1));
        other.Unlock(bar, 1);
        other.Unlock(stray, 1);
    }

    // The newcomer's walk of group 5 covers every record in the lock file but its own, from 1 up — the numbers above
    // its own too, and a record nobody is connected as (measured: ACE's newcomer taking number 2, with five records in
    // the file, tried 0x10000501, 0x10000503, 0x10000504 and 0x10000505). So a bar held on byte 3 refuses a newcomer
    // that is user 2 with 3734 naming record 3, whether or not a user 3 is connected.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_open_is_refused_by_the_group_5_byte_of_any_record_but_its_own(bool holderConnected)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;
        long bar = JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlGroup, 3);

        try
        {
            using JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: true);
            Assert.True(other.TryLock(JetLockLayout.SessionByte(1), 1));
            Assert.True(other.TryLock(JetLockLayout.UserByte(1), 1));
            other.Write(0, JetLockLayout.UserRecord("OTHERMACHINE"u8, "Admin"u8));
            other.Write(JetLockLayout.UserRecordOffset(3), JetLockLayout.UserRecord("THIRDMACHINE"u8, "Admin"u8));
            if (holderConnected)
            {
                Assert.True(other.TryLock(JetLockLayout.SessionByte(3), 1));
                Assert.True(other.TryLock(JetLockLayout.UserByte(3), 1));
            }
            Assert.True(other.TryLock(bar, 1));

            IOException refused = Assert.Throws<IOException>(() => JetDatabase.Open(copy.Path, JetOpenMode.Default).Dispose());
            Assert.Equal(
                "The database has been placed in a state by user 'Admin' on machine 'THIRDMACHINE' that prevents it from being opened or locked.",
                refused.Message);
            AssertUser2Free(other);

            other.Unlock(bar, 1);
            using (JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default))
                Assert.Equal(2, database.Channel.UserNumber);
        }
        finally { TemporaryDatabase.Delete(lockPath); }   // the simulated users never close as a user would
    }

    // The newcomer does not try the group-5 byte of its own number: held by someone else, with user 1 connected and not
    // barring, the newcomer taking number 2 finds no holder in ten rounds and is refused with 3733 (measured).
    [Fact]
    public void An_open_does_not_try_the_group_5_byte_of_its_own_number()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;
        long bar = JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlGroup, 2);

        try
        {
            using JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: true);
            Assert.True(other.TryLock(JetLockLayout.SessionByte(1), 1));
            Assert.True(other.TryLock(JetLockLayout.UserByte(1), 1));
            other.Write(0, JetLockLayout.UserRecord("OTHERMACHINE"u8, "Admin"u8));
            other.Write(JetLockLayout.UserRecordOffset(2), JetLockLayout.UserRecord("GONEMACHINE"u8, "Admin"u8));
            Assert.True(other.TryLock(bar, 1));

            IOException refused = Assert.Throws<IOException>(() => JetDatabase.Open(copy.Path, JetOpenMode.Default).Dispose());
            Assert.Equal(JetUserRegistration.BarredByUnknownUserMessage, refused.Message);
        }
        finally { TemporaryDatabase.Delete(lockPath); }
    }

    // A newcomer connection control refuses closes the lock file and deletes it, as a user closing does (measured:
    // ACE's refused connect ends with the close and the delete, which the user barring connections refuses by having
    // the file open). Here the bar is held through a handle that shares the file for deleting, so the delete goes
    // through.
    [Fact]
    public void An_open_connection_control_refuses_deletes_the_lock_file_when_nothing_refuses_the_delete()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        if (!OperatingSystem.IsWindows()) return;   // for the analyzer: FileStream.Lock is not on every platform
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;

        using (var other = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            other.Lock(JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlGroup, 7), 1);
            IOException refused = Assert.Throws<IOException>(() => JetDatabase.Open(copy.Path, JetOpenMode.Default).Dispose());
            Assert.Equal(JetUserRegistration.BarredByUnknownUserMessage, refused.Message);
        }

        Assert.False(File.Exists(lockPath));
    }

    // A user barring while another holds a bar finds it wherever its record is — above its own number too — and holds
    // nothing; with the bar gone, barring again takes its own byte (measured: ACE's user 2 behind user 3's bar tried
    // 0x10000501, then 0x10000503, not its own 0x10000502, and stopped).
    [Fact]
    public void Barring_behind_a_bar_held_above_the_users_own_number_holds_nothing()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;
        long own = JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlGroup, 1);
        long bar = JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlGroup, 2);

        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        using JetDatabase second = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        using JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: false);
        second.BarsNewConnections = true;
        Assert.False(other.TryLock(bar, 1));

        database.BarsNewConnections = true;
        Assert.True(database.BarsNewConnections);
        Assert.True(other.TryLock(own, 1));
        other.Unlock(own, 1);

        // The 1 that took nothing is not counted: once the bar is gone, one 1 takes the byte and one 2 lets it go.
        second.BarsNewConnections = false;
        database.BarsNewConnections = true;
        Assert.False(other.TryLock(own, 1));
        database.BarsNewConnections = false;
        Assert.True(other.TryLock(own, 1));
        other.Unlock(own, 1);
    }

    // ACE's exclusive connection takes the property and reads it back, with no error and no lock file (measured).
    [Fact]
    public void An_exclusive_open_takes_the_bar_and_holds_nothing()
    {
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;

        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.ShareExclusive);
        database.BarsNewConnections = true;
        Assert.True(database.BarsNewConnections);
        Assert.False(File.Exists(lockPath));
        database.BarsNewConnections = false;
        Assert.False(database.BarsNewConnections);
    }

    // Nothing of a refused open stays locked: the bytes it took as user 2, and every group-5 and group-6 byte it tried.
    private static void AssertUser2Free(JetLockFile other)
    {
        foreach (long offset in (long[])[
                     JetLockLayout.UserByte(2), JetLockLayout.SessionByte(2),
                     JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlGroup, 2),
                     JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlFollowUpGroup, 2),
                     JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlFollowUpGroup, 1)])
        {
            Assert.True(other.TryLock(offset, 1));
            other.Unlock(offset, 1);
        }
    }

    [Fact]
    public void An_exclusive_open_creates_no_lock_file()
    {
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;

        using (JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.ShareExclusive))
        {
            Assert.Null(database.Channel.UserNumber);
            Assert.False(File.Exists(lockPath));
        }

        Assert.False(File.Exists(lockPath));
    }

    // ACE 16 with the lock file there and read-only (measured: an empty .laccdb with the read-only attribute): the open
    // goes ahead and the database is read-only for every user — a design change refused with 3370, data writes with
    // 3073 — a second user opens and reads it too, no user byte is held, the database file is shared for reading only
    // (another handle's read/write open refused, a read-only one not), and the lock file is left as it was.
    [Fact]
    public void With_a_read_only_lock_file_a_shared_open_is_read_only_and_registers_nothing()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;
        File.WriteAllBytes(lockPath, []);
        File.SetAttributes(lockPath, FileAttributes.ReadOnly);
        try
        {
            byte[] before = File.ReadAllBytes(copy.Path);
            using (JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default))
            using (JetDatabase second = JetDatabase.Open(copy.Path, JetOpenMode.Default))
            {
                foreach (JetDatabase user in (JetDatabase[])[database, second])
                {
                    Assert.True(user.Channel.IsReadOnly);
                    Assert.Null(user.Channel.UserNumber);
                    var refused = Assert.Throws<InvalidOperationException>(() => user.CreateTable("T10",
                        [new Catalog.ColumnSpec("Id", Catalog.JetDataType.Int32, 4, IsFixedLength: true)]));
                    Assert.Equal("Cannot modify the design of table 'T10'. It is in a read-only database.", refused.Message);
                    Assert.NotEmpty(user.OpenTable("Customers").Rows());
                }

                // Shared for reading only, as ACE holds it: a read/write handle is refused, a read-only one is not.
                var refusedWrite = Assert.Throws<IOException>(() =>
                    new FileStream(copy.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite).Dispose());
                Assert.Equal(unchecked((int)0x80070020), refusedWrite.HResult);
                new FileStream(copy.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite).Dispose();
            }

            Assert.Equal(before, File.ReadAllBytes(copy.Path));
            Assert.Equal(0, new FileInfo(lockPath).Length);
            Assert.True(File.GetAttributes(lockPath).HasFlag(FileAttributes.ReadOnly));
        }
        finally
        {
            File.SetAttributes(lockPath, FileAttributes.Normal);
            File.Delete(lockPath);
        }
    }

    // ACE 16 with the lock file held open by another process sharing nothing (measured): the first open goes ahead as an
    // exclusive one — the database file held with no sharing, its writes counted in slot 0 — and the lock file is left as
    // it was; another open is refused (ACE: 3045, "Could not use '<path>'; file already in use.").
    [Fact]
    public void With_the_lock_file_held_by_another_process_a_shared_open_is_exclusive()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;
        byte[] slots = CommitSlots(copy.Path);
        using (new FileStream(lockPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            using (JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default))
            {
                Assert.True(database.Channel.IsExclusive);
                Assert.False(database.Channel.IsReadOnly);
                Assert.Null(database.Channel.UserNumber);
                database.CreateTable("T10", [new Catalog.ColumnSpec("Id", Catalog.JetDataType.Int32, 4, IsFixedLength: true)]);
                Assert.Throws<IOException>(() => JetDatabase.Open(copy.Path));
                Assert.Throws<IOException>(() => new FileStream(copy.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite).Dispose());
            }

            // Slot 0 moved, and no user's slot.
            byte[] after = CommitSlots(copy.Path);
            Assert.NotEqual(slots[..2], after[..2]);
            Assert.Equal(slots[2..], after[2..]);

            // Another program already has the database open for reading: ACE is refused the exclusive open, and then
            // opens the database read-only, shared for reading only, as no user (measured on this arrangement: its
            // UPDATE fails with 3073, no user byte held).
            using (new FileStream(copy.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default))
            {
                Assert.True(database.Channel.IsReadOnly);
                Assert.False(database.Channel.IsExclusive);
                Assert.Null(database.Channel.UserNumber);
                var refusedWrite = Assert.Throws<IOException>(() =>
                    new FileStream(copy.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite).Dispose());
                Assert.Equal(unchecked((int)0x80070020), refusedWrite.HResult);
            }
        }

        Assert.Equal(0, new FileInfo(lockPath).Length);
        File.Delete(lockPath);
        using JetDatabase reopened = JetDatabase.Open(copy.Path);
        Assert.NotNull(reopened.Catalog.FindTable("T10"));
    }

    // ACE writes its record on every connect, whatever the number's last user left there (measured: each of five
    // connections of one process wrote its 64 bytes). The write shows in the file's last-write time.
    [Fact]
    public void The_record_is_written_on_every_connect_though_it_holds_the_same_bytes()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;

        try
        {
            using JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: true);
            Assert.True(other.TryLock(JetLockLayout.SessionByte(1), 1));
            Assert.True(other.TryLock(JetLockLayout.UserByte(1), 1));
            other.Write(JetLockLayout.UserRecordOffset(2), MeasuredRecord(Environment.MachineName));
            DateTime old = new(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(lockPath, old);

            using (JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default))
                Assert.Equal(2, database.Channel.UserNumber);

            Assert.True(File.GetLastWriteTimeUtc(lockPath) > old.AddYears(1));
            Assert.Equal(MeasuredRecord(Environment.MachineName), ReadLockFile(lockPath)[JetLockLayout.UserRecordSize..]);
        }
        finally { TemporaryDatabase.Delete(lockPath); }   // the simulated user never closes as a user would
    }

    // Group 1 marks row-level locking. ACE's connection opened for writing, refused the whole of group 0, tries the
    // whole of group 1; granted — the user connected holds no byte there, as a DAO user, a read-only user and a
    // page-mode user hold none — it lets it go and takes the group-0 byte of the first free number alone (measured:
    // beside a lock-file handle holding 0x10000001, and beside a DAO user, ACE became user 2 holding 0x10000002 and no
    // group-1 byte, and its close let go of that one byte).
    [Fact]
    public void Beside_a_user_holding_no_group_1_byte_the_open_takes_its_group_0_byte_alone()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;

        try
        {
            using JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: true);
            Assert.True(other.TryLock(JetLockLayout.UserByte(1), 1));

            using (JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default))
            {
                Assert.Equal(2, database.Channel.UserNumber);
                Assert.False(other.TryLock(JetLockLayout.UserByte(2), 1));
                Assert.True(other.TryLock(JetLockLayout.SessionByte(1), 2));   // neither number's group-1 byte is held
                other.Unlock(JetLockLayout.SessionByte(1), 2);
                Assert.Equal(MeasuredRecord(Environment.MachineName), ReadLockFile(lockPath)[JetLockLayout.UserRecordSize..]);

                // A second connection joins the same mode, as ACE's third beside the DAO user did.
                using JetDatabase third = JetDatabase.Open(copy.Path, JetOpenMode.Default);
                Assert.Equal(3, third.Channel.UserNumber);
                Assert.True(other.TryLock(JetLockLayout.SessionByte(1), 3));
                other.Unlock(JetLockLayout.SessionByte(1), 3);
            }

            Assert.True(other.TryLock(JetLockLayout.UserByte(2), 2));
            other.Unlock(JetLockLayout.UserByte(2), 2);
            other.Unlock(JetLockLayout.UserByte(1), 1);
        }
        finally { TemporaryDatabase.Delete(lockPath); }
    }

    // The one byte ACE gets of a number it does not take it keeps for its whole session, and its close does not unlock
    // it — closing the lock file frees it (measured: with 0x10000100 held from outside ACE became user 2 and held
    // 0x10000001 too; with 0x10000001, 0x10000002 and 0x10000101 held it became user 3 and held 0x10000100 too).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_byte_got_of_a_number_not_taken_is_kept_until_the_close(bool groupOneByteLeftFree)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;

        try
        {
            using JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: true);
            long kept;
            int expected;
            if (groupOneByteLeftFree)
            {
                // Number 1's group-0 byte held, its group-1 byte free; number 2 held whole, so group 1 is not free.
                Assert.True(other.TryLock(JetLockLayout.UserByte(1), 2));
                Assert.True(other.TryLock(JetLockLayout.SessionByte(2), 1));
                kept = JetLockLayout.SessionByte(1);
                expected = 3;
            }
            else
            {
                // Number 1's group-1 byte held alone: the whole of group 0 is granted, as to a user alone.
                Assert.True(other.TryLock(JetLockLayout.SessionByte(1), 1));
                kept = JetLockLayout.UserByte(1);
                expected = 2;
            }

            using (JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default))
            {
                Assert.Equal(expected, database.Channel.UserNumber);
                Assert.False(other.TryLock(kept, 1));
                Assert.False(other.TryLock(JetLockLayout.UserByte(expected), 1));
                Assert.False(other.TryLock(JetLockLayout.SessionByte(expected), 1));
            }

            Assert.True(other.TryLock(kept, 1));
            Assert.True(other.TryLock(JetLockLayout.UserByte(expected), 1));
            Assert.True(other.TryLock(JetLockLayout.SessionByte(expected), 1));
        }
        finally { TemporaryDatabase.Delete(lockPath); }
    }

    // User numbers run to 255: with 254 taken ACE connects as user 255 — its group-1 byte 0x100001FE, its group-0 byte
    // 0x100000FF, its exclusive page lock 511 bytes long (measured).
    [Fact]
    public void With_254_numbers_taken_the_open_is_user_255()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;

        try
        {
            using JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: true);
            Assert.True(other.TryLock(JetLockLayout.UserByte(1), 254));
            Assert.True(other.TryLock(JetLockLayout.SessionByte(1), 254));

            using (JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default))
            {
                Assert.Equal(255, database.Channel.UserNumber);
                Assert.False(other.TryLock(0x100000FF, 1));
                Assert.False(other.TryLock(0x100001FE, 1));
                Assert.Equal(255 * JetLockLayout.UserRecordSize, ReadLockFile(lockPath).Length);
                Assert.Equal(511, JetLockLayout.ExclusiveRange(JetLockRegion.WriteRead, 1, 255).Length);
            }

            Assert.True(other.TryLock(0x100000FF, 1));
            Assert.True(other.TryLock(0x100001FE, 1));
        }
        finally { TemporaryDatabase.Delete(lockPath); }
    }

    // Every number taken: ACE walks them again and again for about 1.5 s and fails with 3239, "Too many active users."
    // (measured, with every group-0 and group-1 byte held from outside).
    [Fact]
    public void With_every_number_taken_the_open_is_refused_after_ACEs_wait()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;

        try
        {
            using JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: true);
            Assert.True(other.TryLock(JetLockLayout.UserByte(1), 255));
            Assert.True(other.TryLock(JetLockLayout.SessionByte(1), 255));

            var wait = System.Diagnostics.Stopwatch.StartNew();
            IOException refused = Assert.Throws<IOException>(() => JetDatabase.Open(copy.Path, JetOpenMode.Default).Dispose());
            wait.Stop();
            Assert.Equal("Too many active users.", refused.Message);
            Assert.InRange(wait.ElapsedMilliseconds, 1400, 10_000);
            Assert.Equal(0, new FileInfo(lockPath).Length);   // no record written

            // The database is not left held: an exclusive open of it, were the lock file out of the way, would go on.
            new FileStream(copy.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();
        }
        finally { TemporaryDatabase.Delete(lockPath); }
    }

    // ACE denied the lock file opens the database read-only whatever denies it — the read-only attribute, permissions
    // on the file or on its directory, a directory of that name (measured each: UPDATE 3073, CREATE TABLE 3370, the
    // database held for reading and shared for reading only) — and a read-only open (Mode=Read) fails with 3050.
    [Fact]
    public void With_the_lock_file_denied_a_writable_open_is_read_only_and_a_read_only_open_is_refused()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;
        Directory.CreateDirectory(lockPath);   // CreateFile on it: access denied
        try
        {
            using (JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default))
            {
                Assert.True(database.Channel.IsReadOnly);
                Assert.Null(database.Channel.UserNumber);
                Assert.NotEmpty(database.OpenTable("Customers").Rows());
                var refusedWrite = Assert.Throws<IOException>(() =>
                    new FileStream(copy.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite).Dispose());
                Assert.Equal(unchecked((int)0x80070020), refusedWrite.HResult);
            }

            IOException refused = Assert.Throws<IOException>(() => JetDatabase.Open(copy.Path, JetOpenMode.Read).Dispose());
            Assert.Equal("Could not lock file.", refused.Message);
            new FileStream(copy.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();   // nothing left open
        }
        finally { Directory.Delete(lockPath); }
    }

    // A read-only open (Mode=Read) whose lock file another process holds open — sharing nothing, or reading only —
    // fails with 3050 too, and a writable one is exclusive whichever the holder shares (measured both ways).
    [Theory]
    [InlineData(FileShare.None)]
    [InlineData(FileShare.Read)]
    public void With_the_lock_file_held_by_another_process_a_read_only_open_is_refused(FileShare holders)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;
        using (new FileStream(lockPath, FileMode.CreateNew, FileAccess.ReadWrite, holders))
        {
            IOException refused = Assert.Throws<IOException>(() => JetDatabase.Open(copy.Path, JetOpenMode.Read).Dispose());
            Assert.Equal("Could not lock file.", refused.Message);

            using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
            Assert.True(database.Channel.IsExclusive);
            Assert.Null(database.Channel.UserNumber);
        }

        File.Delete(lockPath);
    }

    // The database file held open in a way that does not share it: ACE looks in the lock file — creating it when it
    // is missing, and deleting it again — and reports 3704 naming the FIRST record, whoever is connected, or 3045
    // when the file holds no record (measured: an exclusive, a shared and a read-only open alike; 'ghost' on
    // 'DEADMACHINE' named from record 1 while only user 2's bytes were held).
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void An_open_the_database_file_refuses_is_reported_from_the_lock_files_first_record(bool exclusive, bool readOnly)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;

        using (new FileStream(copy.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            IOException refused = Assert.Throws<IOException>(
                () => JetDatabase.Open(copy.Path, readOnly ? (exclusive ? JetOpenMode.ShareDenyWrite : JetOpenMode.Read) : (exclusive ? JetOpenMode.ShareExclusive : JetOpenMode.Default)).Dispose());
            Assert.Equal($"Could not use '{copy.Path}'; file already in use.", refused.Message);
            Assert.False(File.Exists(lockPath));   // created to look in, and deleted

            File.WriteAllBytes(lockPath,
                [.. JetLockLayout.UserRecord("DEADMACHINE"u8, "ghost"u8), .. JetLockLayout.UserRecord("LIVEMACHINE"u8, "alive"u8)]);
            using (JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: false))
            {
                Assert.True(other.TryLock(JetLockLayout.UserByte(2), 1));
                refused = Assert.Throws<IOException>(
                    () => JetDatabase.Open(copy.Path, readOnly ? (exclusive ? JetOpenMode.ShareDenyWrite : JetOpenMode.Read) : (exclusive ? JetOpenMode.ShareExclusive : JetOpenMode.Default)).Dispose());
                Assert.Equal(
                    "You attempted to open a database that is already opened by user 'ghost' on machine 'DEADMACHINE'. Try again when the database is available.",
                    refused.Message);
                Assert.True(File.Exists(lockPath));   // the other user's handle refused the delete
            }
        }

        File.Delete(lockPath);
    }

    // A database ACE cannot open it has not read, so the lock file it looks in goes by the name: .laccdb for .accdb,
    // .accde, .accdr and .accdt in any case, .ldb for any other name — an ACE-format file named c.dat included, though
    // once open its lock file is c.laccdb. And its 3045 names the file only for those extensions in lower case
    // (measured: 'Could not use '';' for .ACCDB, .Accdb, .dat, .mdb and no extension).
    [Theory]
    [InlineData(".dat", ".ldb", false)]
    [InlineData(".ACCDB", ".laccdb", false)]
    [InlineData(".accde", ".laccdb", true)]
    public void A_refused_open_looks_in_the_lock_file_the_databases_name_gives(string extension, string lockExtension, bool named)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        string copied = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "libred-register-");
        string path = Path.ChangeExtension(copied, extension);
        File.Move(copied, path);
        string lockPath = Path.ChangeExtension(path, lockExtension);
        try
        {
            Assert.Equal(lockPath, JetLockFile.PathFor(path));
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                IOException refused = Assert.Throws<IOException>(() => JetDatabase.Open(path, JetOpenMode.Default).Dispose());
                Assert.Equal($"Could not use '{(named ? path : "")}'; file already in use.", refused.Message);
                Assert.False(File.Exists(lockPath));

                // A first record there names the refusal — and the look deletes the file, nobody having it open. A
                // read-only open looks once. A writable one looks twice, around its try of the file read-only, and
                // reports the second look: the record gone with the file, 3045 (measured).
                File.WriteAllBytes(lockPath, JetLockLayout.UserRecord("DEADMACHINE"u8, "ghost"u8));
                refused = Assert.Throws<IOException>(() => JetDatabase.Open(path, JetOpenMode.Read).Dispose());
                Assert.Contains("already opened by user 'ghost' on machine 'DEADMACHINE'", refused.Message, StringComparison.Ordinal);
                Assert.False(File.Exists(lockPath));

                File.WriteAllBytes(lockPath, JetLockLayout.UserRecord("DEADMACHINE"u8, "ghost"u8));
                refused = Assert.Throws<IOException>(() => JetDatabase.Open(path, JetOpenMode.Default).Dispose());
                Assert.Equal($"Could not use '{(named ? path : "")}'; file already in use.", refused.Message);
                Assert.False(File.Exists(lockPath));
            }

            // Opened, it registers in the lock file its format names.
            using (JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default))
            {
                Assert.Equal(1, database.Channel.UserNumber);
                Assert.True(File.Exists(Path.ChangeExtension(path, ".laccdb")));
            }
        }
        finally
        {
            TemporaryDatabase.Delete(path);
            File.Delete(Path.ChangeExtension(path, ".laccdb"));
            File.Delete(lockPath);
        }
    }

    // Another program reading the database, sharing it for reading only: ACE's writable shared open, refused, opens it
    // read-only, shared for reading only, with no lock file and as no user (measured: UPDATE 3073, no lock file left).
    [Fact]
    public void A_writable_open_of_a_database_shared_for_reading_only_is_read_only_and_registers_nothing()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;

        using (new FileStream(copy.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default))
        {
            Assert.True(database.Channel.IsReadOnly);
            Assert.Null(database.Channel.UserNumber);
            Assert.False(File.Exists(lockPath));
            Assert.NotEmpty(database.OpenTable("Customers").Rows());
        }
    }

    // The record's names are bytes as ACE has them — the computer name what GetComputerNameA gives, in the ANSI code
    // page — written as they are, 00-terminated and space-padded; a 31-byte name fills its field (measured, by giving
    // ACE the name: 50 43 2D DC D1 CF written as given). Read back for a message they are read in the ANSI code page
    // (measured: 80 reads as the euro sign on this Windows-1252 machine).
    [Fact]
    public void A_records_names_are_written_as_their_bytes_and_read_in_the_ANSI_code_page()
    {
        byte[] record = JetLockLayout.UserRecord([0x50, 0x43, 0x2D, 0xDC, 0xD1, 0xCF], "Admin"u8);
        Assert.Equal(new byte[] { 0x50, 0x43, 0x2D, 0xDC, 0xD1, 0xCF, 0x00, 0x20 }, record[..8]);
        Assert.Equal(new byte[] { 0x41, 0x64, 0x6D, 0x69, 0x6E, 0x00, 0x20 }, record[32..39]);

        byte[] longest = JetLockLayout.UserRecord("ABCDEFGHIJKLMNOPQRSTUVWXYZ12345"u8, "ABCDEFGHIJKLMNOPQRST"u8);
        Assert.Equal(0x35, longest[30]);
        Assert.Equal(0x00, longest[31]);
        Assert.Throws<ArgumentException>(() => JetLockLayout.UserRecord("ABCDEFGHIJKLMNOPQRSTUVWXYZ123456"u8, "Admin"u8));

        Assert.Equal(("ABCDEFGHIJKLMNOPQRSTUVWXYZ12345", "ABCDEFGHIJKLMNOPQRST"), JetLockLayout.RecordNames(longest));
        if (!OperatingSystem.IsWindows()) return;
        nint ansi = System.Runtime.InteropServices.Marshal.StringToHGlobalAnsi("€Üë");
        try
        {
            byte[] bytes = new byte[3];
            System.Runtime.InteropServices.Marshal.Copy(ansi, bytes, 0, 3);
            if (!bytes.AsSpan().SequenceEqual<byte>([0x80, 0xDC, 0xEB])) return;   // not a Windows-1252 machine
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(ansi); }
        Assert.Equal(("PC-€Ü", "Zoë€"),
            JetLockLayout.RecordNames(JetLockLayout.UserRecord([0x50, 0x43, 0x2D, 0x80, 0xDC], [0x5A, 0x6F, 0xEB, 0x80])));
    }

    // A number whose commit slot holds less than a count is passed over, neither byte tried (measured, ACE 16, a
    // Northwind copy with the slots written before the open: slot 1 at 02 00 -> user 2; slot 1 at FF 00 and slot 2 at
    // 80 00 -> user 3, the slots left as they were, the user's own counted on from 00 01).
    [Fact]
    public void A_number_whose_commit_slot_holds_less_than_a_count_is_passed_over()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        WriteCommitSlot(copy.Path, 1, 0x00FF);
        WriteCommitSlot(copy.Path, 2, 0x0080);
        string lockPath = JetLockFile.PathFor(copy.Path)!;

        using (JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default))
        {
            Assert.Equal(3, database.Channel.UserNumber);
            using JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: false);
            Assert.True(other.TryLock(JetLockLayout.UserByte(1), 2));   // neither passed-over number is held
            Assert.True(other.TryLock(JetLockLayout.SessionByte(1), 2));
        }

        byte[] slots = CommitSlots(copy.Path);
        Assert.Equal([0xFF, 0x00, 0x80, 0x00], slots[2..6]);
    }

    // A slot at 00 00 is a multi-page batch not finished. The open tries that number's group-0 byte — slot 0's is byte
    // 0 — and, granted it, with the slot still 00 00 on a second look, is refused: "Unrecognized database format",
    // ACE's 3343, its own bytes let go and the lock file left there. A slot at 01 00 refuses it with no try (measured,
    // ACE 16: slots 0, 1, 7 and 255 at 00 00, and after a user killed with its slot at 00 00; slots 0, 1 and 7 at 01 00).
    [Theory]
    [InlineData(0, 0x0000)]
    [InlineData(7, 0x0000)]
    [InlineData(255, 0x0000)]
    [InlineData(0, 0x0001)]
    [InlineData(7, 0x0001)]
    public void A_slot_left_mid_write_or_at_a_corrupted_page_refuses_the_open(int slot, int value)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        WriteCommitSlot(copy.Path, slot, (ushort)value);
        string lockPath = JetLockFile.PathFor(copy.Path)!;

        try
        {
            foreach (bool readOnly in (bool[])[false, true])
            {
                var refused = Assert.Throws<InvalidDataException>(() => JetDatabase.Open(copy.Path, readOnly ? JetOpenMode.Read : JetOpenMode.Default));
                Assert.Equal($"Unrecognized database format '{copy.Path}'.", refused.Message);
                Assert.True(File.Exists(lockPath));
                using JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: false);
                Assert.True(other.TryLock(0x10000000, 512));   // nothing of groups 0 and 1 is held
                other.Unlock(0x10000000, 512);
            }
        }
        finally { TemporaryDatabase.Delete(lockPath); }
    }

    // While the slot's user is connected — its group-0 byte held — the open goes on after one try, and so does a
    // statement (measured, ACE 16: a second user's open beside a connected user whose slot read 00 00, and its UPDATE).
    [Fact]
    public void A_slot_at_00_00_whose_user_is_connected_does_not_refuse_the_open()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        WriteCommitSlot(copy.Path, 7, 0x0000);
        string lockPath = JetLockFile.PathFor(copy.Path)!;

        try
        {
            using JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: true);
            Assert.True(other.TryLock(JetLockLayout.UserByte(7), 1));
            using (JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default))
            {
                Assert.Equal(1, database.Channel.UserNumber);
                Assert.NotEmpty(database.ReadConsistent(() => database.OpenTable("Shippers").Rows().ToList()));
            }
        }
        finally { TemporaryDatabase.Delete(lockPath); }
    }

    // Another user's batches take its slot through 00 00 and on while a connection opens: the open looks at the slots
    // as the file has them when it asks the lock file about them (JetUserRegistration.Connect), and at nothing it read
    // of page 0 before it registered — a slot that read 00 00 then is no reason to refuse it (PageChannel.Open).
    [Fact]
    public void Another_users_slot_changing_while_a_connection_opens_does_not_refuse_the_open()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        string lockPath = JetLockFile.PathFor(copy.Path)!;

        try
        {
            using JetLockFile other = JetLockFile.Open(lockPath, createIfMissing: true);
            Assert.True(other.TryLock(JetLockLayout.UserByte(7), 1));   // user 7 is connected, and writing
            bool stop = false;
            var writing = new Thread(() =>
            {
                for (ushort count = 0x0100; !Volatile.Read(ref stop); count = (ushort)Math.Max(0x0100, count + 1))
                {
                    WriteCommitSlot(copy.Path, 7, 0x0000);
                    WriteCommitSlot(copy.Path, 7, count);
                }
            }) { IsBackground = true };
            writing.Start();
            try
            {
                for (int open = 0; open < 200; open++)
                    using (JetDatabase database = JetDatabase.Open(copy.Path, (open % 2 == 0) ? JetOpenMode.Read : JetOpenMode.Default))
                        Assert.Equal(1, database.Channel.UserNumber);
            }
            finally
            {
                Volatile.Write(ref stop, true);
                writing.Join();
            }
        }
        finally { TemporaryDatabase.Delete(lockPath); }
    }

    // An exclusive open has no lock file to ask: any slot at 00 00 or 01 00 refuses it (measured, ACE 16: slot 0 and
    // slot 1 at 00 00, Mode=Share Exclusive).
    [Theory]
    [InlineData(0, 0x0000)]
    [InlineData(1, 0x0000)]
    [InlineData(7, 0x0001)]
    public void A_slot_left_mid_write_refuses_an_exclusive_open(int slot, int value)
    {
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");
        WriteCommitSlot(copy.Path, slot, (ushort)value);

        var refused = Assert.Throws<InvalidDataException>(() => JetDatabase.Open(copy.Path, JetOpenMode.ShareExclusive));
        Assert.Equal($"Unrecognized database format '{copy.Path}'.", refused.Message);
        Assert.False(File.Exists(JetLockFile.PathFor(copy.Path)));
    }

    private static void WriteCommitSlot(string path, int slot, ushort value)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        Formats.JetFormatBase format = Formats.JetFormatBase.Detect(stream);
        stream.Seek(format.CommitByteTableOffset + slot * format.CommitByteSlotSize, SeekOrigin.Begin);
        stream.Write([(byte)value, (byte)(value >> 8)]);
    }

    // The page-0 commit-slot table as the file holds it: slot 0, the exclusive holder's, first.
    private static byte[] CommitSlots(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Formats.JetFormatBase format = Formats.JetFormatBase.Detect(stream);
        byte[] slots = new byte[512];
        stream.Seek(format.CommitByteTableOffset, SeekOrigin.Begin);
        stream.ReadExactly(slots);
        return slots;
    }

    [Fact]
    public void Off_Windows_a_shared_open_registers_nothing()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Lock-file registration is implemented on Windows.");
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-register-");

        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        Assert.Null(database.Channel.UserNumber);
        Assert.False(File.Exists(JetLockFile.PathFor(copy.Path)));
    }

    // The record ACE 16 writes (measured, locking.md §2.3): the computer name and then "Admin", each in a 32-byte field,
    // NUL-terminated and padded with spaces. Spelled out byte by byte rather than through JetLockLayout.UserRecord,
    // which is what is under test.
    private static byte[] MeasuredRecord(string computerName)
    {
        static byte[] Field(string name)
        {
            byte[] field = new byte[32];
            field.AsSpan().Fill(0x20);
            Encoding.ASCII.GetBytes(name).CopyTo(field, 0);
            field[name.Length] = 0x00;
            return field;
        }

        return [.. Field(computerName), .. Field("Admin")];
    }

    // Shared for read and write: the registration holds the file open for writing.
    private static byte[] ReadLockFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        byte[] bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
