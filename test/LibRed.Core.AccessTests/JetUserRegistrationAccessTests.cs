using System.Data.OleDb;
using System.Runtime.InteropServices;
using LibRed.IO;
using Xunit;

namespace LibRed.Core.Tests;

// LibRed registered as a Jet user, seen by the real engine: ACE refuses an exclusive open naming LibRed's record, and a
// shared ACE connection takes the next user number beside LibRed — in either order. One ACE connection per test: ACE is
// unstable under connection churn.
[Collection(AceCollection.Name)]
public class JetUserRegistrationAccessTests
{
    [Fact]
    public void Ace_refuses_an_exclusive_open_naming_LibReds_record()
    {
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "libred-register-ace-");
        try
        {
            using (JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default))
            {
                Assert.Equal(1, database.Channel.UserNumber);
                OleDbException refused = Assert.Throws<OleDbException>(() => OpenExclusive(path).Dispose());
                Assert.Equal("3704", refused.Errors[0].SQLState);   // OLE DB carries the Jet error number here
                Assert.Contains($"already opened by user 'Admin' on machine '{Environment.MachineName}'",
                    refused.Message, StringComparison.Ordinal);
            }

            Assert.False(File.Exists(JetLockFile.PathFor(path)));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void Ace_opening_after_LibRed_is_user_2()
    {
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "libred-register-ace-");
        string lockPath = JetLockFile.PathFor(path)!;
        try
        {
            using (JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default))
            {
                Assert.Equal(1, database.Channel.UserNumber);
                using (OleDbConnection ace = AceTestDatabase.Open(path))
                {
                    using (JetLockFile probe = JetLockFile.Open(lockPath, createIfMissing: false))
                    {
                        Assert.False(probe.TryLock(JetLockLayout.SessionByte(2), 1));   // 0x10000101
                        Assert.False(probe.TryLock(JetLockLayout.UserByte(2), 1));      // 0x10000002
                    }

                    byte[] records = ReadLockFile(lockPath);
                    Assert.Equal(2 * JetLockLayout.UserRecordSize, records.Length);
                    // ACE's record for itself is byte for byte the one LibRed wrote for user 1.
                    Assert.Equal(records[..JetLockLayout.UserRecordSize], records[JetLockLayout.UserRecordSize..]);
                }

                // ACE left first and found LibRed connected, so the file stays; its bytes are free.
                Assert.True(File.Exists(lockPath));
                using (JetLockFile probe = JetLockFile.Open(lockPath, createIfMissing: false))
                {
                    Assert.True(probe.TryLock(JetLockLayout.UserByte(2), 1));
                    probe.Unlock(JetLockLayout.UserByte(2), 1);
                }
            }

            Assert.False(File.Exists(lockPath));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void LibRed_opening_after_Ace_is_user_2()
    {
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "libred-register-ace-");
        string lockPath = JetLockFile.PathFor(path)!;
        try
        {
            using (OleDbConnection ace = AceTestDatabase.Open(path))
            {
                byte[] aceRecord = ReadLockFile(lockPath);
                using (JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default))
                {
                    Assert.Equal(2, database.Channel.UserNumber);
                    byte[] records = ReadLockFile(lockPath);
                    Assert.Equal(2 * JetLockLayout.UserRecordSize, records.Length);
                    Assert.Equal(aceRecord, records[..JetLockLayout.UserRecordSize]);
                    Assert.Equal(aceRecord, records[JetLockLayout.UserRecordSize..]);   // the same machine and name
                }

                // LibRed left first and found ACE connected, so the file stays.
                Assert.True(File.Exists(lockPath));
            }

            Assert.False(File.Exists(lockPath));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // ACE barring new connections — "Jet OLEDB:Connection Control" set to 1 on an open ADO connection, which holds its
    // group-5 byte (locking.md §5.4) — refuses LibRed's open with the very error it gives its own second connection, 3734
    // naming its record; set back to 2, LibRed connects. ADO rather than System.Data.OleDb: the property can only be
    // set on an open session, which OleDbConnection does not expose.
    [Fact]
    public void LibRed_is_refused_while_Ace_bars_new_connections_as_Aces_own_connection_is()
    {
        Type? adoConnection = Type.GetTypeFromProgID("ADODB.Connection");
        Assert.SkipWhen(adoConnection is null, "ADODB is not registered in this process.");
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "libred-register-ace-");
        AceTestDatabase.ReleaseAbandonedComObjects();
        dynamic ace = Activator.CreateInstance(adoConnection)!;
        try
        {
            OpenAdo(ace, path);
            ace.Properties.Item("Jet OLEDB:Connection Control").Value = 1;

            var aceRefused = Assert.Throws<InvalidOperationException>(() => AceTestDatabase.Open(path, attempts: 1).Dispose());
            OleDbException aceRefusal = Assert.IsType<OleDbException>(aceRefused.InnerException);
            Assert.Equal("3734", aceRefusal.Errors[0].SQLState);   // OLE DB carries the Jet error number here

            IOException refused = Assert.Throws<IOException>(() => JetDatabase.Open(path, JetOpenMode.Default).Dispose());
            Assert.Equal(aceRefusal.Errors[0].Message, refused.Message);
            Assert.Contains($"by user 'Admin' on machine '{Environment.MachineName}'", refused.Message, StringComparison.Ordinal);

            ace.Properties.Item("Jet OLEDB:Connection Control").Value = 2;
            using (JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default))
                Assert.Equal(2, database.Channel.UserNumber);
        }
        finally
        {
            try { ace.Close(); } catch (Exception) { /* never opened */ }
            Marshal.FinalReleaseComObject((object)ace);
            AceTestDatabase.ReleaseAbandonedComObjects();
            TemporaryDatabase.Delete(path);
        }
    }

    // LibRed barring new connections, as ACE's "Jet OLEDB:Connection Control" set to 1 does: ACE's next connection is
    // refused with 3734 naming LibRed's record, an ACE connection already open goes on working, and once LibRed admits
    // new connections again ACE connects.
    [Fact]
    public void Ace_is_refused_while_LibRed_bars_new_connections()
    {
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "libred-register-ace-");
        try
        {
            using JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default);
            using OleDbConnection connected = AceTestDatabase.Open(path);
            database.BarsNewConnections = true;

            var aceRefused = Assert.Throws<InvalidOperationException>(() => AceTestDatabase.Open(path, attempts: 1).Dispose());
            OleDbException aceRefusal = Assert.IsType<OleDbException>(aceRefused.InnerException);
            Assert.Equal("3734", aceRefusal.Errors[0].SQLState);   // OLE DB carries the Jet error number here
            Assert.Equal(
                $"The database has been placed in a state by user 'Admin' on machine '{Environment.MachineName}' that prevents it from being opened or locked.",
                aceRefusal.Errors[0].Message);

            using (OleDbCommand command = connected.CreateCommand())
            {
                command.CommandText = "SELECT COUNT(*) FROM Customers";
                Assert.Equal(91, Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture));
            }

            database.BarsNewConnections = false;
            AceTestDatabase.Open(path, attempts: 1).Dispose();
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // LibRed setting the bar while ACE already bars: it holds nothing, raises nothing and reads as set, as ACE's second
    // setter does; once ACE lets its bar go, ACE's next connection connects though LibRed's property still reads true.
    [Fact]
    public void LibRed_barring_behind_Aces_bar_holds_nothing()
    {
        Type? adoConnection = Type.GetTypeFromProgID("ADODB.Connection");
        Assert.SkipWhen(adoConnection is null, "ADODB is not registered in this process.");
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "libred-register-ace-");
        AceTestDatabase.ReleaseAbandonedComObjects();
        dynamic ace = Activator.CreateInstance(adoConnection)!;
        try
        {
            OpenAdo(ace, path);
            using JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default);
            Assert.Equal(2, database.Channel.UserNumber);
            long libRedBar = JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlGroup, 2);

            ace.Properties.Item("Jet OLEDB:Connection Control").Value = 1;
            database.BarsNewConnections = true;
            Assert.True(database.BarsNewConnections);
            using (JetLockFile probe = JetLockFile.Open(JetLockFile.PathFor(path)!, createIfMissing: false))
            {
                Assert.True(probe.TryLock(libRedBar, 1));
                probe.Unlock(libRedBar, 1);
            }

            ace.Properties.Item("Jet OLEDB:Connection Control").Value = 2;
            Assert.True(database.BarsNewConnections);
            AceTestDatabase.Open(path, attempts: 1).Dispose();
        }
        finally
        {
            try { ace.Close(); } catch (Exception) { /* never opened */ }
            Marshal.FinalReleaseComObject((object)ace);
            AceTestDatabase.ReleaseAbandonedComObjects();
            TemporaryDatabase.Delete(path);
        }
    }

    // A bar held by a user whose number is above the newcomer's: ACE's user 2 bars, its user 1 closes, and the next
    // open — ACE's or LibRed's — takes number 1 and is refused all the same, 3734 naming user 2's record: the walk of
    // group 5 covers every record but the newcomer's own. LibRed's own bar set then, behind ACE's, holds nothing.
    [Fact]
    public void LibRed_is_refused_by_an_Ace_bar_held_above_its_own_number_as_Aces_own_connection_is()
    {
        Type? adoConnection = Type.GetTypeFromProgID("ADODB.Connection");
        Assert.SkipWhen(adoConnection is null, "ADODB is not registered in this process.");
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "libred-register-ace-");
        string lockPath = JetLockFile.PathFor(path)!;
        AceTestDatabase.ReleaseAbandonedComObjects();
        dynamic first = Activator.CreateInstance(adoConnection)!;
        dynamic second = Activator.CreateInstance(adoConnection)!;
        try
        {
            OpenAdo(first, path);
            OpenAdo(second, path);
            second.Properties.Item("Jet OLEDB:Connection Control").Value = 1;
            first.Close();
            using (JetLockFile probe = JetLockFile.Open(lockPath, createIfMissing: false))
            {
                Assert.True(probe.TryLock(JetLockLayout.UserByte(1), 1));    // number 1 is free
                probe.Unlock(JetLockLayout.UserByte(1), 1);
                Assert.False(probe.TryLock(JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlGroup, 2), 1));
            }

            var aceRefused = Assert.Throws<InvalidOperationException>(() => AceTestDatabase.Open(path, attempts: 1).Dispose());
            OleDbException aceRefusal = Assert.IsType<OleDbException>(aceRefused.InnerException);
            Assert.Equal("3734", aceRefusal.Errors[0].SQLState);   // OLE DB carries the Jet error number here

            IOException refused = Assert.Throws<IOException>(() => JetDatabase.Open(path, JetOpenMode.Default).Dispose());
            Assert.Equal(aceRefusal.Errors[0].Message, refused.Message);

            second.Properties.Item("Jet OLEDB:Connection Control").Value = 2;
            using JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default);
            Assert.Equal(1, database.Channel.UserNumber);

            second.Properties.Item("Jet OLEDB:Connection Control").Value = 1;
            database.BarsNewConnections = true;
            using (JetLockFile probe = JetLockFile.Open(lockPath, createIfMissing: false))
            {
                long libRedBar = JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlGroup, 1);
                Assert.True(probe.TryLock(libRedBar, 1));
                probe.Unlock(libRedBar, 1);
            }
        }
        finally
        {
            foreach (dynamic ace in new object[] { first, second })
            {
                try { ace.Close(); } catch (Exception) { /* closed already, or never opened */ }
                Marshal.FinalReleaseComObject((object)ace);
            }
            AceTestDatabase.ReleaseAbandonedComObjects();
            TemporaryDatabase.Delete(path);
        }
    }

    // Group 1 marks row-level locking, which ACE's read-only connection does not ask for: alone it holds its group-0
    // byte and no group-1 byte, and LibRed's connection opened for writing beside it joins it holding none either.
    [Fact]
    public void LibRed_beside_Aces_read_only_user_holds_no_group_1_byte()
    {
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "libred-register-ace-");
        string lockPath = JetLockFile.PathFor(path)!;
        try
        {
            using (OleDbConnection ace = AceTestDatabase.Open(path, readOnly: true))
            {
                AssertHeld(lockPath, user: 1, groupOne: false);
                using (JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default))
                {
                    Assert.Equal(2, database.Channel.UserNumber);
                    AssertHeld(lockPath, user: 2, groupOne: false);
                }
            }

            Assert.False(File.Exists(lockPath));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // The other way round: LibRed's read-only connection alone holds no group-1 byte, as ACE's holds none, and ACE's
    // connection opened for writing beside it takes its group-0 byte alone.
    [Fact]
    public void Ace_beside_LibReds_read_only_user_holds_no_group_1_byte()
    {
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "libred-register-ace-");
        string lockPath = JetLockFile.PathFor(path)!;
        try
        {
            using (JetDatabase database = JetDatabase.Open(path, JetOpenMode.Read))
            {
                Assert.Equal(1, database.Channel.UserNumber);
                AssertHeld(lockPath, user: 1, groupOne: false);
                using (OleDbConnection ace = AceTestDatabase.Open(path))
                    AssertHeld(lockPath, user: 2, groupOne: false);
            }

            Assert.False(File.Exists(lockPath));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // LibRed's exclusive open beside an ACE user is refused as ACE's own is: 3704, naming the lock file's first record.
    [Fact]
    public void LibReds_exclusive_open_beside_an_Ace_user_is_refused_naming_the_first_record()
    {
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "libred-register-ace-");
        try
        {
            using (OleDbConnection ace = AceTestDatabase.Open(path))
            {
                IOException refused = Assert.Throws<IOException>(
                    () => JetDatabase.Open(path, JetOpenMode.ShareExclusive).Dispose());
                Assert.Equal(
                    $"You attempted to open a database that is already opened by user 'Admin' on machine '{Environment.MachineName}'. Try again when the database is available.",
                    refused.Message);
            }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // While ACE holds the database exclusively — no lock file — LibRed's shared open is refused with ACE's 3045, and
    // the lock file it looked in is gone again.
    [Fact]
    public void LibReds_open_while_Ace_holds_the_database_exclusively_is_refused_as_in_use()
    {
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "libred-register-ace-");
        try
        {
            using (OleDbConnection ace = OpenExclusive(path))
            {
                foreach (bool readOnly in (bool[])[false, true])
                {
                    IOException refused = Assert.Throws<IOException>(() => JetDatabase.Open(path, readOnly ? JetOpenMode.Read : JetOpenMode.Default).Dispose());
                    Assert.Equal($"Could not use '{path}'; file already in use.", refused.Message);
                    Assert.False(File.Exists(JetLockFile.PathFor(path)));
                }
            }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // The user's group-0 byte is held, and its group-1 byte is or is not.
    private static void AssertHeld(string lockPath, int user, bool groupOne)
    {
        using JetLockFile probe = JetLockFile.Open(lockPath, createIfMissing: false);
        Assert.False(probe.TryLock(JetLockLayout.UserByte(user), 1));
        Assert.Equal(!groupOne, probe.TryLock(JetLockLayout.SessionByte(user), 1));
    }

    private static void OpenAdo(dynamic connection, string path)
    {
        Exception? last = null;
        foreach (string provider in new[] { "Microsoft.ACE.OLEDB.16.0", "Microsoft.ACE.OLEDB.12.0" })
        {
            try { connection.Open($"Provider={provider};Data Source={path};"); return; }
            catch (Exception e) { last = e; }
        }
        throw last!;
    }

    private static OleDbConnection OpenExclusive(string path)
    {
        Exception? last = null;
        foreach (string provider in new[] { "Microsoft.ACE.OLEDB.16.0", "Microsoft.ACE.OLEDB.12.0" })
        {
            var connection = new OleDbConnection(
                $"Provider={provider};Data Source={path};Mode=Share Exclusive;OLE DB Services=-4;");
            try { connection.Open(); return connection; }
            catch (Exception e) { last = e; connection.Dispose(); }
        }
        throw last!;
    }

    // Shared for read and write: both users hold the file open for writing.
    private static byte[] ReadLockFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        byte[] bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
