// Explicit usings — see the note in TemporaryDatabase.cs.
using System;
using System.Collections.Generic;
using System.Data.OleDb;
using System.Linq;
using System.Threading;

namespace LibRed.Tests.Shared;

/// <summary>Opens test databases through an installed ACE OLE DB provider with consistent retry behavior.</summary>
internal static class AceTestDatabase
{
    private static readonly string[] Providers = ["Microsoft.ACE.OLEDB.16.0", "Microsoft.ACE.OLEDB.12.0"];

    public static OleDbConnection Open(string path, string? password = null, int attempts = 12, bool readOnly = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (attempts < 1) throw new ArgumentOutOfRangeException(nameof(attempts));

        // A test that drove DAO first may have left its temporaries to the finalizer; see ReleaseAbandonedComObjects.
        ReleaseAbandonedComObjects();

        Exception? last = null;
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            foreach (string provider in Providers)
            {
                // Disposed when Open throws. The connection is a live native provider object — pooling is off
                // (OLE DB Services=-4), so nothing else reclaims it — and abandoning it to the finalizer meant
                // a test that cannot open its file leaked one per attempt, 24 across the retry loop. A suite
                // with several such tests leaks them by the hundred into a provider already known to fault
                // with 0xC0000005, which is worth not doing whether or not it is what crashes the run.
                OleDbConnection? connection = null;
                try
                {
                    string passwordPart = password is null ? "" : $"Jet OLEDB:Database Password={password};";
                    string modePart = readOnly ? "Mode=Read;" : "";
                    connection = new OleDbConnection(
                        $"Provider={provider};Data Source={path};{passwordPart}{modePart}OLE DB Services=-4;");
                    connection.Open();

                    OleDbConnection opened = connection;
                    connection = null;   // ownership passes to the caller; the finally must not dispose it
                    return opened;
                }
                catch (Exception ex) when (ex is OleDbException or InvalidOperationException)
                {
                    last = ex;
                }
                finally
                {
                    connection?.Dispose();
                }
            }

            if (attempt + 1 < attempts)
                Thread.Sleep(40);
        }

        throw new InvalidOperationException("No Microsoft ACE OLE DB provider could open the test database.", last);
    }

    /// <summary>Each real index of <paramref name="table"/> as <c>name:unique entry count</c> — the statistic ACE and
    /// LibRed each keep as writes come and go — read from the closed file at <paramref name="path"/>.</summary>
    public static string[] IndexCounts(string path, string table)
    {
        using var db = LibRed.JetDatabase.Open(path);
        return [.. db.OpenTable(table).Definition.RealIndexes.Select(i => $"{i.Name}:{i.UniqueEntryCount}")];
    }

    /// <summary>
    /// Releases every COM object — DAO's or the ACE OLE DB provider's — that code so far has abandoned to the
    /// finalizer, and returns only once that is done.
    /// </summary>
    /// <remarks>
    /// <para>ACE faults when two threads are inside it at once (see AceCollection), and serialising the tests
    /// does not stop that on its own. DAO is apartment-threaded, so an engine created from a test's thread lives
    /// on a COM-created thread of its own, and the probes release none of what they create. Each Workspace,
    /// Database, TableDefinition and Field is torn down when the finalizer gets to it — inside ACE, on that COM thread,
    /// at whatever moment a GC happens to run, which is usually in the middle of a later test that is itself
    /// inside ACE. An OLE DB object left undisposed does the same the other way round, from the finalizer thread
    /// into a later DAO call.</para>
    /// <para>What that looks like: <c>RPC_E_SERVERFAULT</c> out of a DAO call, then the next ACE test hanging
    /// until the blame collector kills the host — in a different test from run to run, because it depends on
    /// when the GC runs, and seen on CI's runners only. Doing the teardown here, at points where no test is
    /// inside ACE, is what takes it off that timing.</para>
    /// </remarks>
    public static void ReleaseAbandonedComObjects()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        // Finalizing an RCW can free what kept another one alive; the second pass collects those.
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }

    /// <summary>A DAO <c>DBEngine</c>, from the newest version registered in this bitness; null when there is none.
    /// Releases whatever the test has abandoned first (see <see cref="ReleaseAbandonedComObjects"/>).</summary>
    public static object? CreateDaoEngine()
    {
        ReleaseAbandonedComObjects();
        foreach (int version in new[] { 170, 160, 150, 140, 130, 120 })
        {
            Type? type = Type.GetTypeFromProgID($"DAO.DBEngine.{version}");
            if (type is null) continue;
            try { return Activator.CreateInstance(type); }
            catch (Exception) { /* registered but not instantiable in this bitness */ }
        }
        return null;
    }

    private static readonly Dictionary<string, bool> Accepted = [];

    /// <summary>
    /// Whether the ACE installed on this machine can create a column of <paramref name="typeName"/>, asked by
    /// trying it once and caching the answer.
    /// </summary>
    /// <remarks>
    /// The new-format types are not available on every ACE: <c>DATETIME2</c> (Date/Time Extended) needs ACE 17
    /// / Access 2019+, <c>BIGINT</c> (Large Number) needs ACE 16 / Access 2016. CI installs the **2016**
    /// redistributable, so a test written against a developer machine running Microsoft 365 will fail there
    /// for a reason that says nothing about LibRed. Guard those with
    /// <c>Assert.SkipUnless(AceTestDatabase.SupportsColumnType(...), ...)</c>.
    /// <para>The probe runs against a throwaway copy and needs no particular format version: ACE raises the
    /// file itself when a column demands a newer one.</para>
    /// <para>It assumes an ACE that does not know a type name <em>rejects</em> it rather than silently
    /// coercing it to something else — reasonable, since ACE is strict enough about these names to reject
    /// even <c>DATETIME2(7)</c> and <c>DATETIMEEXTENDED</c> as syntax errors. If a guarded test ever fails on
    /// an older engine instead of skipping, this assumption is where to look.</para>
    /// </remarks>
    public static bool SupportsColumnType(string sourceDatabase, string typeName) =>
        Accepts(sourceDatabase, $"CREATE TABLE AceProbe (V {typeName})");

    /// <summary>The skip reason for a type this ACE cannot create.</summary>
    public static string UnsupportedColumnTypeReason(string typeName) =>
        $"The installed ACE cannot create a {typeName} column - it predates the type. " +
        $"DATETIME2 needs ACE 17 (Access 2019+/365); BIGINT needs ACE 16 (Access 2016).";

    /// <summary>
    /// Whether the ACE installed on this machine enforces a CHECK constraint that names its column in backticks.
    /// </summary>
    /// <remarks>
    /// Every ACE stores the check's text with its backticks. The Microsoft 365 runtime then evaluates it; ACE 2010
    /// and the 2016 redistributable CI installs read <c>`Qty`</c> as a field named with the backticks and refuse
    /// every row, a passing one included (docs/format/page-02c-default-values.md). A test comparing LibRed's
    /// enforcement of such a check with ACE's has nothing to compare against there. Guard it with
    /// <c>Assert.SkipUnless(AceTestDatabase.EnforcesBacktickCheck(...), AceTestDatabase.BacktickCheckReason)</c>.
    /// </remarks>
    public static bool EnforcesBacktickCheck(string sourceDatabase) =>
        Accepts(sourceDatabase, "CREATE TABLE AceProbe (Qty LONG, CONSTRAINT ck CHECK (`Qty` > 0))",
            "INSERT INTO AceProbe VALUES (5)");

    /// <summary>The skip reason for an ACE that cannot evaluate a backtick-quoted CHECK.</summary>
    public const string BacktickCheckReason =
        "The installed ACE refuses every row against a CHECK naming its column in backticks; " +
        "only the Microsoft 365 runtime evaluates one.";

    /// <summary>
    /// Whether the ACE installed on this machine stores the zero GUID for text that is not a GUID, as the Microsoft
    /// 365 runtime does, or sixteen bytes of uninitialised memory, as ACE 2010 and the 2016 redistributable do
    /// (docs/format/data-types.md). Asked by a unique column that already holds the zero GUID: it takes the text only
    /// where the text is stored as something else.
    /// </summary>
    public static bool StoresZeroGuidForText(string sourceDatabase) =>
        !Accepts(sourceDatabase, "CREATE TABLE AceProbe (V GUID PRIMARY KEY)",
            "INSERT INTO AceProbe VALUES ({guid {00000000-0000-0000-0000-000000000000}})",
            "INSERT INTO AceProbe VALUES ('ab')");

    /// <summary>The skip reason for an ACE that stores uninitialised memory for such text.</summary>
    public const string ZeroGuidReason = "This ACE stores uninitialised memory for text that is not a GUID.";

    /// <summary>Whether ACE runs <paramref name="statements"/> on a throwaway copy of <paramref name="sourceDatabase"/>
    /// without refusing any, asked once and cached.</summary>
    private static bool Accepts(string sourceDatabase, params string[] statements)
    {
        string key = string.Join("\n", statements);
        lock (Accepted)
        {
            if (Accepted.TryGetValue(key, out bool known)) return known;

            bool accepted;
            string path = TemporaryDatabase.CopyPath(sourceDatabase, "ace-probe-");
            try
            {
                using OleDbConnection connection = Open(path);
                foreach (string statement in statements)
                {
                    using OleDbCommand command = connection.CreateCommand();
                    command.CommandText = statement;
                    command.ExecuteNonQuery();
                }
                accepted = true;
            }
            catch (Exception)
            {
                accepted = false;
            }
            finally { TemporaryDatabase.Delete(path); }

            Accepted[key] = accepted;
            return accepted;
        }
    }
}