namespace LibRed;

/// <summary>How a database file is opened: the five opens ACE has (measured against ACE 16 through OLE DB and
/// DAO, locking.md §2.5).</summary>
public enum JetOpenMode
{
    /// <summary>Read-only, others reading and writing beside it: <c>Mode=Read</c>.</summary>
    Read,

    /// <summary>What a connection with no <c>Mode</c> opens: writable and shared — and, where that cannot be had,
    /// what can: read-only keeping writers out when the file will not share for writing or the lock file is denied,
    /// the file to itself when the lock file is held by another program.</summary>
    Default,

    /// <summary>Writable and shared, or refused: <c>Mode=ReadWrite</c>, <c>Mode=Share Deny None</c>.</summary>
    ReadWrite,

    /// <summary>Read-only, keeping writers out: <c>Mode=Share Deny Write</c>.</summary>
    ShareDenyWrite,

    /// <summary>Writable, keeping everyone out: <c>Mode=Share Exclusive</c>.</summary>
    ShareExclusive,
}
