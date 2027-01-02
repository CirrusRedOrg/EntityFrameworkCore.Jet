using LibRed.Pages;

namespace LibRed.IO;

/// <summary>MSysObjects' definition page written unchanged. Once a channel's Jet user has added or removed a row of a
/// system table — created or dropped a table, a stored query, a make-table's table, a relationship or a CHECK — in a
/// statement or transaction that committed or was rolled back alike, ACE's session does the same: from then until it
/// closes, a statement adding or removing rows, writing two tables or changing a table's design locks MSysObjects'
/// definition page and writes it with its batch though no byte of it changes, and its close locks and writes MSysACEs'
/// and MSysObjects' (measured, locking.md §7.5). This type decides when the page is locked and written; the channel locks
/// it and puts it in its overlay (<see cref="PageChannel.LockToWriteAsItIs"/>). One per <see cref="PageChannel"/>
/// (<see cref="PageChannel.CatalogRewrite"/>), owned by the channel's own thread, as the overlay is.</summary>
/// <remarks>Each page is locked once, without the retries of a page write: held by another user, it is left out of the
/// batch and the statement goes on, as ACE's does (measured). A page the transaction already holds is left as it is,
/// so the earliest request that takes it decides where it is locked; one refused is tried again by a later request
/// of the same transaction. Nothing before the system table's row, nor outside a transaction, nor for a
/// channel that is no Jet user or a read-only one.</remarks>
internal sealed class CatalogRewrite(PageChannel channel)
{
    // Whether this Jet user has added or removed a row of a system table (RowAddedOrRemoved). Never set for a channel
    // that is no Jet user.
    private bool _systemRowWritten;

    // The definition pages of MSysObjects and MSysACEs, from page 0's pointers, once read (CatalogPages).
    private (int Objects, int Aces)? _catalogPages;

    // The catalog definition pages the open transaction writes whether or not it changes them (Writes).
    private readonly HashSet<int> _pages = [];

    // Whether the open transaction's batch is to lock and write MSysObjects' definition page as it is published
    // (Publishing): asked for by a statement inside an explicit transaction, or by one asking for it last.
    private bool _dueAtPublish;

    // Whether the open statement is an UPDATE through a join (UpdateThroughJoin), and whether, having written a row, it
    // is to rewrite MSysObjects' definition page as it ends (RowUpdated).
    private bool _updatingThroughJoin;
    private bool _dueAtStatementEnd;

    /// <summary>Notes that the open transaction has added or removed a row of a table — of a system table when
    /// <paramref name="systemTable"/> — one row at a time, as an <c>INSERT</c>, a <c>DELETE</c> going row by row and the
    /// catalog writes of a design change do. A system table's row makes this Jet user rewrite MSysObjects' definition
    /// page from then on, as ACE's session does once it has added or removed one; from then on any row's does
    /// (<see cref="Due"/>). A channel that is no Jet user, or a read-only one, does nothing.
    /// <paramref name="rewrite"/> false notes the system table's row and rewrites nothing: the rows of a table a
    /// cascade reached, counted ahead of the statement's own table, whose counting locks MSysObjects' definition page
    /// just before its own (measured: the child's definition page, the grandchild's, MSysObjects', the parent's).</summary>
    internal void RowAddedOrRemoved(bool systemTable, bool rewrite = true)
    {
        if (channel.UserNumber is null || channel.IsReadOnly) return;
        _systemRowWritten |= systemTable;
        if (rewrite) Due(last: false);
    }

    /// <summary>A design change of a table: MSysObjects' definition page is rewritten (<see cref="Due"/>) as the statement
    /// ends, after every other page it locks — as ACE's design change locks it after the table's definition page
    /// (measured: <c>CREATE INDEX</c>, <c>ADD COLUMN … NOT NULL</c>) — or, with <paramref name="beforeDefinition"/>, now,
    /// before the table's definition page, where ACE's <c>ADD COLUMN</c> and <c>ALTER COLUMN</c> of a table with a Memo
    /// column lock it.</summary>
    internal void DesignChange(bool beforeDefinition = false) => Due(last: !beforeDefinition);

    /// <summary>The open statement is an <c>UPDATE</c> through a join: once it has written a row
    /// (<see cref="RowUpdated"/>) it rewrites the catalog's definition page (<see cref="Due"/>) as it ends, after its
    /// rows are written and before its commit's own work (<see cref="StatementEnded"/>), as ACE's does — whether it
    /// writes one of the tables or both — locking it after the rows' pages; one matching no row, and one reading
    /// another table in a subquery, do not (measured, locking.md §7.5). A rollback of the statement forgets it
    /// (<see cref="StatementRolledBack"/>).</summary>
    internal void UpdateThroughJoin()
    {
        if (channel.InTransaction) _updatingThroughJoin = true;
    }

    /// <summary>The open statement has rewritten a row (<see cref="UpdateThroughJoin"/>).</summary>
    internal void RowUpdated()
    {
        if (_updatingThroughJoin) _dueAtStatementEnd = true;
    }

    /// <summary>The open statement has taken a table's locks, for writing it when <paramref name="write"/>: a statement
    /// writing two tables — an <c>UPDATE</c> cascading to another table, or one through a join setting columns of both —
    /// rewrites the catalog's definition page as one adding a row does: the tables its frame has taken write locks on.
    /// Locked as the statement ends, after both tables' data and index pages, where ACE's cascade and its join setting
    /// both tables lock it (measured). A table it only reads — a subquery's, a foreign key's parent — does not count, as
    /// ACE's <c>UPDATE</c> reading one rewrites nothing (measured); an <c>UPDATE</c> through a join writing one table is
    /// told so as it begins (<see cref="UpdateThroughJoin"/>).</summary>
    /// <remarks>Inside a transaction the statement's caller opened, any statement that opens a table — to read it too, and
    /// one that then fails or touches no row — has the transaction's <c>COMMIT</c> rewrite the page: ACE's
    /// <c>COMMIT</c> locks and writes it after an <c>UPDATE</c> in place, an <c>INSERT</c> refused at a unique index, a
    /// <c>DELETE</c> matching no row or refused by a relationship, and a <c>SELECT</c> alone, and not when no statement
    /// ran in the transaction (measured).</remarks>
    internal void TableLocked(bool write)
    {
        if (!_systemRowWritten || !channel.InTransaction) return;
        if (channel.Statement is { InCallersTransaction: true }) _dueAtPublish = true;
        else if (write && channel.Locks.TablesWrittenSince(channel.StatementFrameTableLocks) >= 2) Due(last: true);
    }

    /// <summary>The statement ends — it commits, or its savepoint is released inside a transaction: the rewrite it asked
    /// for at its end (<see cref="UpdateThroughJoin"/>).</summary>
    internal void StatementEnded()
    {
        _updatingThroughJoin = false;
        if (!_dueAtStatementEnd) return;
        _dueAtStatementEnd = false;
        Due(last: false);
    }

    /// <summary>The open transaction's batch is about to be gathered: an explicit transaction's statements that would
    /// have rewritten the catalog's definition page, and a statement that asked for it last, have it locked and written
    /// now, as ACE's are.</summary>
    internal void Publishing()
    {
        if (_dueAtPublish) Rewrite(CatalogPages().Objects);
    }

    /// <summary>The open statement is rolled back to its savepoint: it rewrites nothing at its end.</summary>
    internal void StatementRolledBack() => _updatingThroughJoin = _dueAtStatementEnd = false;

    /// <summary>Forgets everything the open transaction asked for: it has ended.</summary>
    internal void TransactionEnded()
    {
        _pages.Clear();
        _dueAtPublish = false;
        _updatingThroughJoin = _dueAtStatementEnd = false;
    }

    /// <summary>Whether the open transaction's batch writes <paramref name="page"/> as it is, changed or not
    /// (<see cref="BatchPublisher"/>).</summary>
    internal bool Writes(int page) => _pages.Contains(page);

    /// <summary>Once this Jet user has added or removed a row of a system table (<see cref="RowAddedOrRemoved"/>): locks
    /// MSysObjects' definition page for the open statement and writes it with the statement's batch whether or not the
    /// statement changes it, as ACE's session does from then on for every statement that adds or removes a row, writes
    /// two tables or changes a table's design (measured, locking.md §7.5). Inside an explicit transaction it is locked
    /// and written at <c>COMMIT</c> instead, with the transaction's other pages, as ACE's is; a rollback writes it not
    /// at all.</summary>
    /// <param name="last">Locked as the statement's batch is published, after every other page it locks, rather than
    /// now (<see cref="Publishing"/>).</param>
    private void Due(bool last)
    {
        if (!_systemRowWritten || !channel.InTransaction) return;
        if (channel.InUserTransaction || last) _dueAtPublish = true;
        else Rewrite(CatalogPages().Objects);
    }

    /// <summary>Locks <paramref name="page"/>, a catalog definition page, for the open transaction and has its batch write
    /// it as the file has it, changed or not — unless another user holds it.</summary>
    private void Rewrite(int page)
    {
        if (channel.LockToWriteAsItIs(page)) _pages.Add(page);
    }

    /// <summary>Runs <paramref name="close"/> — the close's own writes — in a transaction that first locks MSysACEs' and
    /// then MSysObjects' definition pages and writes both as the file has them, when this Jet user has added or removed a
    /// row of a system table: ACE's close of such a session locks pages 3, 2 and 1 in that order and writes them in one
    /// batch, its slot moved though nothing else changed (measured, locking.md §7.5). Otherwise it only runs
    /// <paramref name="close"/>. A page another user holds is left out, as at a statement. MSysObjects' page is locked
    /// by what <paramref name="close"/> is handed to run after its look at the global maps: ACE's close whose look is
    /// due locks page 3, looks — the probe, page 1 — and then locks page 2 (measured).</summary>
    internal void Close(Action<Action?> close)
    {
        if (!_systemRowWritten)
        {
            close(null);
            return;
        }
        channel.WriteExclusive(() =>
        {
            channel.BeginTransaction();
            try
            {
                (int objects, int aces) = CatalogPages();
                Rewrite(aces);
                close(() => Rewrite(objects));   // joins this transaction (PageAllocator.ReturnReleasedPages)
                channel.CommitTransaction(flush: false);
            }
            catch
            {
                channel.RollbackTransaction();
                throw;
            }
            return true;
        });
    }

    /// <summary>MSysObjects' and MSysACEs' definition pages, from page 0's pointers to them (page-00 §2).</summary>
    private (int Objects, int Aces) CatalogPages()
    {
        if (_catalogPages is { } known) return known;
        var page0 = new DatabaseDefinitionPage();
        page0.Read(channel.ReadPage(0), channel.Format);
        return (_catalogPages = (page0.CatalogRootPage, page0.AcesRootPage)).Value;
    }
}
