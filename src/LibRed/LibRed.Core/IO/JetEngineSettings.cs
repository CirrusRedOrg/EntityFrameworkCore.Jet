namespace LibRed.IO;

/// <summary>ACE's engine settings that govern when a connection writes and how long it waits for a lock, under ACE's
/// own names and with ACE's defaults (measured by setting each as a <c>Jet OLEDB:</c> session property,
/// docs/format/locking.md §4.1, §8.2, §9.1). The one copy: nothing else in Core restates a value here.</summary>
internal static class JetEngineSettings
{
    /// <summary><c>ImplicitCommitSync</c>: whether a statement on its own writes its pages before it returns. ACE's
    /// default is no: the pages wait, their locks held, for <see cref="FlushTransactionTimeout"/>.</summary>
    public static readonly bool ImplicitCommitSync;

    /// <summary><c>UserCommitSync</c>: whether a <c>COMMIT</c> writes its pages before it returns. ACE's default is
    /// yes.</summary>
    public static readonly bool UserCommitSync = true;

    /// <summary><c>FlushTransactionTimeout</c>: how long after it was last added to a waiting batch is written, when
    /// nothing writes it sooner. ACE's default is 500 ms; at 0 ACE waits <see cref="SharedAsyncDelay"/>
    /// instead.</summary>
    public static readonly TimeSpan FlushTransactionTimeout = TimeSpan.FromMilliseconds(500);

    /// <summary><c>SharedAsyncDelay</c>: what ACE waits in place of <see cref="FlushTransactionTimeout"/> when that is
    /// 0. ACE's default is 50 ms.</summary>
    public static readonly TimeSpan SharedAsyncDelay = TimeSpan.FromMilliseconds(50);

    /// <summary><c>PageTimeout</c>: the period of a connection's tick, counted from its open — its read of the commit
    /// slots, and its flush of the file to disk. ACE's default is 5000 ms.</summary>
    public static readonly TimeSpan PageTimeout = TimeSpan.FromMilliseconds(5000);

    /// <summary><c>LockRetry</c>: how many times a refused lock is tried again. ACE's default is 20, so 21 attempts in
    /// all.</summary>
    public const int LockRetry = 20;

    /// <summary><c>LockDelay</c>: the wait between two attempts of a refused lock. ACE's default is 100 ms.</summary>
    public static readonly TimeSpan LockDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>The wait a waiting batch is given: <see cref="FlushTransactionTimeout"/>, or
    /// <see cref="SharedAsyncDelay"/> when that is 0, as ACE's is (measured).</summary>
    public static TimeSpan WaitingBatchDelay =>
        FlushTransactionTimeout > TimeSpan.Zero ? FlushTransactionTimeout : SharedAsyncDelay;
}
