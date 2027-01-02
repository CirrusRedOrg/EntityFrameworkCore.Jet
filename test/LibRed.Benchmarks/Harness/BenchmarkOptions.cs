namespace LibRed.Benchmarks.Harness;

/// <summary>
/// Run-wide options set from the command line before BenchmarkDotNet starts. BenchmarkDotNet reads its
/// parameter values from static members, so the scale factors have to live somewhere it can reach them —
/// here, rather than baked into a <c>[Params]</c> attribute nobody can change without a rebuild.
/// </summary>
public static class BenchmarkOptions
{
    /// <summary>
    /// Row counts for the synthetic corpus, one benchmark run per value (<c>--scale 10000,200000</c>).
    /// One scale factor answers "how fast"; two answer "how does it grow", which is the question that
    /// catches an access-path regression — a nested loop where a hash join belongs looks fine at 10k.
    /// </summary>
    public static int[] ScaleFactors { get; set; } = [10_000];

    /// <summary>The smallest configured scale — used by the suites for which volume is beside the point
    /// (DDL, catalog open, write throughput) so they do not multiply out across every scale factor.</summary>
    public static int SmallestScale => ScaleFactors.Min();

    /// <summary>
    /// How the suites open their database, one benchmark run per value (<c>--open shared,exclusive</c>).
    /// Shared is what a connection is unless it asks otherwise, and the only mode by default, so a plain run is as
    /// long as it ever was. The two are different engines on Windows: a shared open is a registered Jet user —
    /// lock file, table and page locks, commit slots — and an exclusive one takes no part in any of that, so the
    /// pair is what prices the multi-user protocol.
    /// </summary>
    public static OpenMode[] OpenModes { get; set; } = [OpenMode.Shared];
}

/// <summary>How a suite opens its database (<see cref="BenchmarkOptions.OpenModes"/>).</summary>
public enum OpenMode
{
    /// <summary>Shared with other connections — the default of <see cref="JetDatabase.Open"/>.</summary>
    Shared,

    /// <summary>The file held by this connection alone, as ACE's <c>Mode=Share Exclusive</c>.</summary>
    Exclusive,
}
