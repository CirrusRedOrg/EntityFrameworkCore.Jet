using BenchmarkDotNet.Attributes;
using LibRed.Benchmarks.Harness;
using LibRed.Engine;

namespace LibRed.Benchmarks.Suites;

/// <summary>
/// Storing and replacing memo values in a column that already owns <see cref="OwnedPages"/> long-value pages. A
/// value's own cost should not grow with how much else the column holds, so the two sizes are read against each
/// other: what the larger allocates beyond the smaller is work done over the whole column for one value.
/// </summary>
/// <remarks>
/// Isolated and batched as <see cref="WriteBenchmarks"/> is, for the reasons given there. It has a database of its
/// own because the shared corpus has no memo column, and giving it one would move every other suite's baseline.
/// </remarks>
[InvocationCount(invocationCount: 1, unrollFactor: 1)]
public class MemoWriteBenchmarks
{
    private const int Batch = 500;

    /// <summary>Long enough to leave the row and short enough to share a page.</summary>
    private const int PackedLength = 800;

    /// <summary>Long enough to chain over three pages of its own.</summary>
    private const int ChainedLength = 5_000;

    private readonly Dictionary<string, object?> _parameters = [];
    private string _template = null!;
    private ScratchDatabase _scratch = null!;

    /// <summary>Roughly how many pages the column owns before the timed work, held by one value of that size.</summary>
    [Params(100, 8_000)]
    public int OwnedPages { get; set; }

    [ParamsSource(nameof(ModeValues))]
    public OpenMode Mode { get; set; }

    public static IEnumerable<OpenMode> ModeValues => BenchmarkOptions.OpenModes;

    [GlobalSetup]
    public void Setup()
    {
        string directory = Path.Combine(Path.GetTempPath(), "libred-bench");
        Directory.CreateDirectory(directory);
        _template = Path.Combine(directory, $"memo-{Guid.NewGuid():N}.accdb");
        JetDatabase.Create(_template);

        using var db = JetDatabase.Open(_template, JetOpenMode.Default);
        new QueryEngine(db).ExecuteNonQuery("CREATE TABLE Doc (Id LONG NOT NULL PRIMARY KEY, M MEMO)");
        db.BeginTransaction();
        Storage.Table table = db.OpenTable("Doc");
        for (int id = 0; id < Batch; id++) table.Insert([id, new string('a', ChainedLength)]);
        table.Insert([-1, new string('b', OwnedPages * db.Format.LongValueMaxSinglePage / sizeof(char))]);
        db.Commit(flush: false);
    }

    [GlobalCleanup]
    public void Cleanup() => File.Delete(_template);

    [IterationSetup]
    public void IterationSetup() => _scratch = new ScratchDatabase(_template, Mode);

    [IterationCleanup]
    public void IterationCleanup() => _scratch.Dispose();

    /// <summary>A value stored on a page it shares with others.</summary>
    [Benchmark(OperationsPerInvoke = Batch)]
    public void InsertMemo() =>
        Run("INSERT INTO Doc (Id, M) VALUES (@id, @m)", firstId: Batch, new string('c', PackedLength));

    /// <summary>A chained value replaced by another: the old one's pages are freed and the new one's taken.</summary>
    [Benchmark(OperationsPerInvoke = Batch)]
    public void ReplaceChainedMemo() =>
        Run("UPDATE Doc SET M = @m WHERE Id = @id", firstId: 0, new string('d', ChainedLength));

    private void Run(string sql, int firstId, string memo)
    {
        _scratch.Database.BeginTransaction();
        _parameters["m"] = memo;
        for (int i = 0; i < Batch; i++)
        {
            _parameters["id"] = firstId + i;
            _scratch.Engine.ExecuteNonQuery(sql, _parameters);
        }
        _scratch.Database.Commit(flush: false);
    }
}
