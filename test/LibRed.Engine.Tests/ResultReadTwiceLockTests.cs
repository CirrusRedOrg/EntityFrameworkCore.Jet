using LibRed.Engine.Execution;
using LibRed.IO;
using Xunit;

namespace LibRed.Engine.Tests;

// One result's rows enumerated twice, the two enumerations interleaved (docs/format/locking.md §6.1): the result holds
// its table's read byte, and covers the reads made for its rows, until the last enumeration of them is disposed — the
// second is not left reading with no lock held when the first ends. "The other user" is a second JetLockFile handle as
// user 2.
public class ResultReadTwiceLockTests
{
    private const string WindowsOnly = "Lock-file locking is Windows-only for now.";
    private const int OtherUser = 2;

    private static string Northwind => Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb");

    [Theory]
    [InlineData("SELECT A FROM Twice")]                 // a scan: one enumeration of the table for all the rows
    [InlineData("SELECT A FROM Twice WHERE Id = 2")]    // a seek
    public void A_result_enumerated_twice_holds_its_table_until_the_last_enumeration_is_disposed(string query)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-readtwice-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE Twice (Id LONG CONSTRAINT PK_Twice PRIMARY KEY, A TEXT(20))");
        for (int i = 1; i <= 3; i++) engine.ExecuteNonQuery($"INSERT INTO Twice (Id, A) VALUES ({i}, 'row {i}')");
        int tdef = database.Catalog.FindTable("Twice")!.DefinitionPage;
        using JetLockFile other = JetLockFile.Open(JetLockFile.PathFor(copy.Path)!, createIfMissing: false);

        ResultSet result = engine.ExecuteQuery(query);
        IEnumerator<object?[]> first = result.Rows.GetEnumerator();
        IEnumerator<object?[]> second = result.Rows.GetEnumerator();
        try
        {
            Assert.True(first.MoveNext());
            Assert.True(second.MoveNext());
            Assert.False(DesignLockIsFree(other, tdef));

            first.Dispose();
            Assert.False(DesignLockIsFree(other, tdef));   // the second is still reading
            while (second.MoveNext()) Assert.False(DesignLockIsFree(other, tdef));
            Assert.False(DesignLockIsFree(other, tdef));   // read to the end, not yet disposed
        }
        finally
        {
            first.Dispose();
            second.Dispose();
        }
        Assert.True(DesignLockIsFree(other, tdef));
    }

    // An enumerator disposed more than once ends its own enumeration once: the second call is not a second enumeration
    // ending, so the other enumeration of the result still holds the table.
    [Fact]
    public void An_enumerator_disposed_twice_ends_only_its_own_enumeration()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-readtwice-");
        using JetDatabase database = JetDatabase.Open(copy.Path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE Twice (Id LONG CONSTRAINT PK_Twice PRIMARY KEY, A TEXT(20))");
        for (int i = 1; i <= 3; i++) engine.ExecuteNonQuery($"INSERT INTO Twice (Id, A) VALUES ({i}, 'row {i}')");
        int tdef = database.Catalog.FindTable("Twice")!.DefinitionPage;
        using JetLockFile other = JetLockFile.Open(JetLockFile.PathFor(copy.Path)!, createIfMissing: false);

        ResultSet result = engine.ExecuteQuery("SELECT A FROM Twice");
        IEnumerator<object?[]> first = result.Rows.GetEnumerator();
        IEnumerator<object?[]> second = result.Rows.GetEnumerator();
        try
        {
            Assert.True(first.MoveNext());
            Assert.True(second.MoveNext());

            first.Dispose();
            first.Dispose();
            Assert.False(DesignLockIsFree(other, tdef));   // the second is still reading

            second.Dispose();
            Assert.True(DesignLockIsFree(other, tdef));
        }
        finally
        {
            first.Dispose();
            second.Dispose();
        }
    }

    private static bool DesignLockIsFree(JetLockFile other, int tdefPage)
    {
        (long offset, long length) = JetLockLayout.ExclusiveRange(JetLockRegion.TableRead, tdefPage, OtherUser);
        if (!other.TryLock(offset, length)) return false;
        other.Unlock(offset, length);
        return true;
    }
}
