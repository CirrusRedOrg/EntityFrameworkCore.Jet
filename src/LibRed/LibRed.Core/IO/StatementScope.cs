namespace LibRed.IO;

/// <summary>The running statement of a <see cref="PageChannel"/>: how deep its scopes go, whether a transaction was open
/// as it began, whether it has written a design change on its own, and the pages it read again under their locks. One per
/// channel, reused; the channel hands it out only while a scope is open (<see cref="PageChannel.Statement"/>).</summary>
/// <remarks>What the statement has as it ends is reset as the next outermost scope begins, not as it ends: a design change
/// written on its own stays known to what runs after it outside every scope.</remarks>
internal sealed class StatementScope
{
    private readonly HashSet<int> _readAnew = [];

    /// <summary>How many scopes are open; the outermost is the statement.</summary>
    public int Depth { get; private set; }

    /// <summary>How many frames the open transaction had as the statement began — 0 with none open.</summary>
    public int TransactionDepthAtBegin { get; private set; }

    /// <summary>Whether the statement, on its own, has committed a design change: written inside the statement, its
    /// long-value bytes let go right after (locking.md §8.2).</summary>
    public bool DesignWritten;

    /// <summary>Whether the statement is an <c>UPDATE</c> (<see cref="Storage.Table.BeginUpdate"/>): inside a caller's
    /// transaction its rows are a level of their own within it, handed over as the statement ends (locking.md
    /// §8.9).</summary>
    public bool Updates;

    /// <summary>Where the row an <c>UPDATE</c> is on begins among its frame's page locks, from the row's page being
    /// locked until the statement's next row or its end: what a cascade of the row writes is inside the row's level
    /// (<see cref="PageChannel.BeginRow"/>). Null with no row begun.</summary>
    public int? RowLevel;

    /// <summary>How many table locks the transaction held as that row began: those taken since are the child tables the
    /// row looked in, which a statement on its own closes as the row ends (<see cref="ConnectionLocks.CloseTables"/>).</summary>
    public int RowTables;

    /// <summary>Whether the statement began with no transaction open: its transaction is its own.</summary>
    public bool OnItsOwn => TransactionDepthAtBegin == 0;

    /// <summary>Whether the statement began inside a transaction its caller opened.</summary>
    public bool InCallersTransaction => TransactionDepthAtBegin > 0;

    /// <summary>Opens a scope; true for the outermost, whose statement begins: what the last statement had is
    /// forgotten.</summary>
    public bool Enter(int transactionDepth)
    {
        if (Depth++ != 0) return false;
        _readAnew.Clear();
        DesignWritten = false;
        Updates = false;
        RowLevel = null;
        TransactionDepthAtBegin = transactionDepth;
        return true;
    }

    /// <summary>Closes a scope; true when the outermost has ended.</summary>
    public bool Leave() => --Depth == 0;

    /// <summary>Notes that <paramref name="page"/>, locked by the statement, was read from the file under the lock as
    /// another page than the one the connection had cached: a row the statement read of it before is read again.</summary>
    public void ReadAnew(int page) => _readAnew.Add(page);

    /// <summary>Whether <paramref name="page"/> was read again under its lock (<see cref="ReadAnew"/>).</summary>
    public bool WasReadAnew(int page) => _readAnew.Contains(page);
}
