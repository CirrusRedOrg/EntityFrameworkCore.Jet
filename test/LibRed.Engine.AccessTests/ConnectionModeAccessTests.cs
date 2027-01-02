using System.Data.Common;
using System.Data.OleDb;
using System.Security.AccessControl;
using System.Security.Principal;
using LibRed.Data;
using Xunit;

namespace LibRed.Engine.Tests;

/// <summary>
/// A connection string's Mode, through ACE's OLE DB provider and through <see cref="LibRedConnection"/>: what opens,
/// what can write, the access and sharing taken on the file, each mode beside each other one, and what is done about a
/// file that cannot be opened for writing. Both answers must agree; a refusal matches a refusal.
/// </summary>
[Collection(AceCollection.Name)]
public class ConnectionModeAccessTests(ITestOutputHelper output) : TempDatabaseTest
{
    private static readonly string?[] Modes =
        [null, "Read", "ReadWrite", "Share Deny None", "Share Deny Write", "Share Exclusive"];

    public static TheoryData<string> Spellings =>
    [
        "", " ", "Read", "READ", "ReadWrite", "Readwrite", "Write", "Share Deny None", "Share Deny Read", "Share Deny Write",
        "share deny write", "Share Exclusive", "Bogus", "Share Deny", "ShareDenyWrite", "Share  Deny Write", "Share\tDeny None",
        "Read Write",
        // Joined, with spaces and empty parts.
        "Read|Write", "Read|Read", "Read|Share Exclusive", "Read|Share Deny None", "Read|Share Deny Write",
        "ReadWrite|Share Deny None", "Share Deny None|ReadWrite", "ReadWrite | Share Deny None", "ReadWrite|Share Deny Write",
        "ReadWrite|Share Exclusive", "Read|Write|Share Deny None", "Share Deny Read|Share Deny Write",
        "Share Deny Read|Share Deny Write|Read", "ReadWrite|Bogus", "ReadWrite,Share Deny None", "\tRead", "Read\t|Read", "|Read",
        "| Read", "|Bogus", "Read|", "Read| ", "|", " | ", "Read||Read", "Read||ReadWrite", "Read| |ReadWrite", "Read||Bogus",
        "Read| |Bogus", "Read|\t|ReadWrite", "Read| ||ReadWrite", "| |Read", "Read|  |  |Share Exclusive",
        // Numbers, as C writes them.
        .. Enumerable.Range(-1, 35).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        "64", "4294967297", "01", "001", "010", "023", "037", "040", "08", "00", "-0", "+1", "+010", "+0x1", "++1", "+", "0x", "0x1",
        "0X1", "0x8", "0xC", "0xc", "0x13", "0x20", "0x0", "0x001", "0xG", "1a", "8a", "1.0", "1e0", "1 | 2", "1|32", "0|1", "1|0",
        "Read|1", "3|16",
        // Given twice, the last counts.
        "Read;Mode=ReadWrite", "ReadWrite;Mode=Read",
    ];

    [Theory]
    [MemberData(nameof(Spellings))]
    public void A_mode_opens_the_file_as_ACE_does(string mode) => Agree(open =>
    {
        string path = Seeded();
        using DbConnection connection = open(path, mode);
        return $"{Handle(path)}, insert {Insert(connection)}";
    });

    [Fact]
    public void Two_connections_stand_beside_each_other_as_ACE_lets_them() => AgreeEach(
        from first in Modes from second in Modes select ($"{first ?? "none"} then {second ?? "none"}", (Func<Open, string>)(open =>
        {
            string path = Seeded();
            using DbConnection a = open(path, first);
            string beside = Answer(() =>
            {
                using DbConnection b = open(path, second);
                return $"opened, insert {Insert(b)}, first's {Insert(a)}";
            });
            return $"{beside}, after {Insert(a)}";
        })));

    [Fact]
    public void A_file_another_handle_holds_opens_as_ACE_opens_it() => AgreeEach(
        from mode in Modes
        from access in new[] { FileAccess.Read, FileAccess.ReadWrite }
        from share in new[] { FileShare.None, FileShare.Read, FileShare.Write, FileShare.ReadWrite }
        select ($"{mode ?? "none"} beside a handle {access} sharing {share}", (Func<Open, string>)(open =>
        {
            string path = Seeded();
            DbConnection connection;
            using (new FileStream(path, FileMode.Open, access, share)) connection = open(path, mode);
            using (connection) return $"{Handle(path)}, insert {Insert(connection)}";
        })));

    [Fact]
    public void A_file_that_cannot_be_written_opens_as_ACE_opens_it() => AgreeEach(
        from mode in Modes from denied in new[] { false, true }
        select ($"{mode ?? "none"} on a file {(denied ? "with no permission to write" : "marked read-only")}", (Func<Open, string>)(open =>
        {
            string path = Seeded();
            Protect(path, denied, protect: true);
            try
            {
                using DbConnection connection = open(path, mode);
                string insert = Insert(connection);
                Protect(path, denied, protect: false); // so that the handle's sharing is what answers
                return $"{Handle(path)}, insert {insert}";
            }
            finally { Protect(path, denied, protect: false); }
        })));

    private delegate DbConnection Open(string path, string? mode);

    private void Agree(Func<Open, string> run) => Assert.Equal(Answer(() => run(Ace)), Answer(() => run(LibRed)));

    private void AgreeEach(IEnumerable<(string Name, Func<Open, string> Run)> cases)
    {
        var differences = new List<string>();
        foreach ((string name, Func<Open, string> run) in cases)
        {
            string ace = Answer(() => run(Ace)), libred = Answer(() => run(LibRed));
            if (ace != libred) differences.Add($"{name}\n    ACE    {ace}\n    LibRed {libred}");
        }
        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences));
    }

    /// <summary>What <paramref name="run"/> gives, or "refused", its error going to the test's output.</summary>
    private string Answer(Func<string> run)
    {
        try { return run(); }
        catch (Exception e) when (e is DbException or IOException or UnauthorizedAccessException or ArgumentException
                                      or InvalidOperationException or NotSupportedException)
        {
            output.WriteLine($"{e.GetType().Name}: {e.Message}");
            return "refused";
        }
    }

    private string Insert(DbConnection connection) => Answer(() =>
    {
        using DbCommand command = connection.CreateCommand();
        command.CommandText = "INSERT INTO T (V) VALUES (1)";
        return $"{command.ExecuteNonQuery()}";
    });

    /// <summary>The access and sharing of the handles on a file, told by which other opens of it are refused.</summary>
    private static string Handle(string path)
    {
        bool Opens(FileAccess access, FileShare share)
        {
            try { using var file = new FileStream(path, FileMode.Open, access, share); return true; }
            catch (IOException) { return false; }
        }
        return $"writes {!Opens(FileAccess.Read, FileShare.Read)}, shares reading {Opens(FileAccess.Read, FileShare.ReadWrite)} "
            + $"and writing {Opens(FileAccess.Write, FileShare.ReadWrite)}";
    }

    private static void Protect(string path, bool denied, bool protect)
    {
        if (!denied)
        {
            File.SetAttributes(path, protect ? FileAttributes.ReadOnly : FileAttributes.Normal);
            return;
        }
        var file = new FileInfo(path);
        FileSecurity security = file.GetAccessControl();
        var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!,
            FileSystemRights.WriteData | FileSystemRights.AppendData, AccessControlType.Deny);
        if (protect) security.AddAccessRule(rule);
        else security.RemoveAccessRule(rule);
        file.SetAccessControl(security);
    }

    private static string Seeded()
    {
        string path = TemporaryDatabase.CreatePath("connection-mode-");
        JetDatabase.Create(path);
        using var database = JetDatabase.Open(path, JetOpenMode.Default);
        new QueryEngine(database).ExecuteNonQuery("CREATE TABLE T (Id COUNTER PRIMARY KEY, V LONG)");
        return path;
    }

    private static DbConnection LibRed(string path, string? mode)
    {
        var connection = new LibRedConnection($"Data Source={path}{(mode is null ? "" : $";Mode={mode}")}");
        try { connection.Open(); return connection; }
        catch { connection.Dispose(); throw; }
    }

    private static DbConnection Ace(string path, string? mode)
    {
        for (int version = 16; ; version -= 4)
        {
            var connection = new OleDbConnection($"Provider=Microsoft.ACE.OLEDB.{version}.0;Data Source={path};"
                + $"{(mode is null ? "" : $"Mode={mode};")}OLE DB Services=-4;");
            try { connection.Open(); return connection; }
            catch (InvalidOperationException) when (version > 12) { connection.Dispose(); } // not registered
            catch { connection.Dispose(); throw; }
        }
    }
}
