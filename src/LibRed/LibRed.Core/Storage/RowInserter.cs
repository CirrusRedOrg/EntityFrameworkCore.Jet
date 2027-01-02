using LibRed.Catalog;
using LibRed.Formats;
using LibRed.IO;
using LibRed.Pages;
using LibRed.Storage.Types;
using System.Buffers;
using System.Globalization;
using System.Text;

namespace LibRed.Storage;

/// <summary>
/// Inserts a row into a table: finds free space on an already-owned data page or allocates a new one,
/// stores any long values, maintains every index B-tree, and enforces unique keys. The page's slot
/// directory grows forward while row data is packed from the page end backward (see <see cref="DataPage"/>).
/// </summary>
internal sealed class RowInserter(PageChannel channel, TableDefinition table, Collation? databaseCollation)
{
    private readonly PageChannel _channel = channel;
    private readonly UsageMap _usageMaps = new(channel, table);
    private readonly TableDefinition _table = table;

    // The database's collation, which a calculated column's text compares in, and its InStr under — its locale ID,
    // the sort ID included — when it names no comparison (verified vs ACE). A writer of rows that hold no such
    // column needs none.
    private readonly Collation? _databaseCollation = databaseCollation;

    private bool HasCalculatedColumns => _table.Columns.Any(c => c.IsCalculated);

    /// <summary>Encodes and writes <paramref name="values"/> (aligned to column Index) into the table.</summary>
    public void Insert(object?[] values) => Insert(values, updateIndexes: true);

    /// <summary>
    /// Inserts a row, optionally skipping index maintenance. Every caller now passes true — the catalog
    /// rows written during CREATE TABLE included, since Access resolves a table through the MSysObjects
    /// <c>ParentIdName</c> index rather than by scan. The heap-only path is retained for seeding a table
    /// whose indexes do not exist yet; it has no caller today.
    /// </summary>
    /// <param name="values">The row's values, aligned to column Index.</param>
    /// <param name="updateIndexes">Whether to write the row's index entries.</param>
    /// <param name="defaults">The table's all-defaults record — each column's evaluated default, null where it has
    /// none — that ACE writes a new row over; with <paramref name="order"/> it decides the record's slack (spec §5).
    /// Null for a row written with no defaults.</param>
    /// <param name="order">The columns the statement names, in the order it names them, which alone are held to their
    /// declared width (see <see cref="Table.Insert"/>); null for every column.</param>
    /// <param name="validate">The caller's checks of the row, run once its ids are drawn and its long values stored (see
    /// <see cref="Table.Insert"/>).</param>
    /// <param name="reference">The caller's check of the row's references (see <see cref="Table.Insert"/>).</param>
    /// <param name="versions">Records the versions of the row's append-only memos (see <see cref="Table"/>), once its ids
    /// are drawn; null for a table that keeps none.</param>
    public void Insert(object?[] values, bool updateIndexes, object?[]? defaults = null, IReadOnlyList<int>? order = null,
        Action<object?[]>? validate = null, Func<object?[], LogicalIndexDef, string?>? reference = null,
        Action<object?[]>? versions = null)
    {
        JetFormatBase format = _channel.Format;
        RejectExplicitCalculatedValues(values, null);
        WrapBytes(values);
        // The row is a level of its own, as ACE's is — a catalog table's row as any other: the page locks it takes are
        // handed to the statement as it ends (PageChannel.EndLevel).
        int level = _channel.LevelMark;

        // Assign AutoNumber ids for any AutoNumber column the caller left unset (the usual case —
        // Jet SQL omits the AutoNumber column from the insert). An explicitly supplied value is kept
        // as-is (Jet, unlike SQL Server, permits explicit AutoNumber values); either way the row's
        // final id drives both the row encoding and the high-water update below. A row refused from here on
        // keeps its drawn ids used, which a rollback writes back (PageChannel.KeepThroughRollback).
        // The definition page is read once: its counters are drawn from and advanced in this one copy, and
        // nothing between here and UpdateTdefCounters writes that page. In a table with an AutoNumber it is locked
        // before it is read, and before any other page of the row is touched, as ACE's INSERT into such a table takes
        // the definition page first and reads it again under the lock, retried and refused with 3218 whether the id is
        // drawn or named (locking.md §6.2): two users never draw from one counter, and the id is drawn from the page
        // as read under the lock, whatever another user has drawn since this connection last read it. A table with none has only
        // its counts to write, and ACE's INSERT then tries the page once and, refused, writes the row without them
        // (measured), as a DELETE does: locked at the counting, and read again then.
        bool counter = _table.Columns.Any(c => c.IsAutoNumber);
        if (counter) _channel.LockForUpdate(_table.DefinitionPage);
        byte[] tdef = _channel.ReadPageShared(_table.DefinitionPage).Span.ToArray();
        bool[]? generatedAutoNumbers = AssignAutoNumbers(format, values, tdef);
        if (counter) _channel.LetGo(_table.DefinitionPage);   // drawn: ACE lets the page go here (locking.md §8.9)

        // From here the row exists in two forms. `values` is the logical row, including the actual stored
        // timestamp for a constraint check. `storage` is the copy long values are materialised into, where a memo
        // becomes the 12-byte descriptor naming its pages. Everything that needs the value reads `values`
        // (index keys — a Memo is indexable, on the collation key of its first 255 characters — and
        // calculated expressions); only the encoder reads `storage`. See ToStorageValues.
        bool calculated = HasCalculatedColumns;
        object?[] storage = ToStorageValues(values, versions);
        foreach (ColumnDef column in _table.Columns)
        {
            int i = column.Index;
            if (column.Type != JetDataType.DateTimeExtended || column.IsCalculated || values[i] is not { } value) continue;
            byte[] field = JetTypeCodec.EncodeExtendedDateTime(value);
            storage[i] = field;
            if (validate is not null || reference is not null || calculated)
                values[i] = JetTypeCodec.ProjectExtendedDateTime(field);
        }

        // Checked once the long values are on their pages, as ACE checks a Required column, a ValidationRule and an
        // index that disallows Null: the pages a refused row took stay held for the rest of the session (measured).
        validate?.Invoke(values);
        if (updateIndexes) EnforceNonNullKeys(values);   // after AssignAutoNumbers, so a counter key has its value

        // Encode first, to know how much room the record needs.
        var encoder = new RowCodec(_table.Columns, format,
            _table.VariableColumnCount, SpillCalculated, _table.ColumnIdHighWater);
        CalculatedResults? results = calculated ? new CalculatedResults(_table, values, _databaseCollation, format) : null;
        // A calculated result too long to inline goes to a page as it is encoded, so the encodes that only measure
        // the record — the first, and one after each long value moved for room — stand a descriptor in for it.
        RowCodec measure = calculated
            ? new RowCodec(_table.Columns, format, _table.VariableColumnCount,
                (_, _) => new byte[format.LongValueDescriptorSize], _table.ColumnIdHighWater)
            : encoder;
        byte[] Encode(RowCodec codec) => codec.Encode(storage, null, results,
            slackOf: defaults is null || order is null ? null : InsertSlack(format, defaults, order), written: order);
        byte[] record = Encode(measure);
        while (record.Length > format.MaxRecordSize && SpillLongValue(storage)) record = Encode(measure);
        if (calculated) record = Encode(encoder);

        EnsureRecordFits(format, record);

        // Then find an owned page with room for the record plus its slot entry.
        (int pageNumber, byte[] page) = FindPageWithRoom(format, record.Length + format.DataRowDirectoryEntrySize);
        int rowCount = AppendRow(format, pageNumber, page, record, RowSlotFlags.None);
        _channel.WritePage(pageNumber, page);

        // ACE writes the row before it gives the indexes its keys, and refuses a missing parent or a duplicate key
        // only there, at the index it is refused by — the refused row has taken its page, and the pages of the indexes
        // ahead, by then (measured), which the statement's rollback gives back. MSysObjects' definition page, and the
        // definition page of a table with no AutoNumber, are locked after them, in that order, once for every row a
        // statement adds, after the last row's pages, as ACE locks them (measured: one row, and forty over several
        // pages) — the counting left to the statement's end (CountAdded).
        HashSet<int> newKeys = updateIndexes ? UpdateIndexes(values, new RowId(pageNumber, rowCount), reference) : [];
        OwnChains();
        if (counter) UpdateTdefCounters(format, tdef, values, generatedAutoNumbers, newKeys);
        // A system table's row is noted at once: the catalog's writers lock MSysObjects' definition page as they go.
        if (_table.IsSystem || !_channel.CountAtStatementEnd(_table.DefinitionPage, newKeys, CountAdded))
            CountAdded([newKeys], standing: 1, failed: false, last: true);
        _channel.EndLevel(level, letGo: false);
    }

    /// <summary>Counts rows <see cref="Insert(object?[], bool, object?[], IReadOnlyList{int}, Action{object?[]}, Func{object?[], LogicalIndexDef, string?}, Action{object?[]})"/>
    /// added — <paramref name="rows"/>, for each, the real indexes it brought a new key to — once their pages are
    /// written: MSysObjects' definition page first (<see cref="CatalogRewrite.RowAddedOrRemoved"/>), then, for a table
    /// with no AutoNumber, the table's definition page in one write; a table with one counted each row as it drew its id
    /// (<see cref="UpdateTdefCounters"/>). ACE's <c>INSERT</c> into a table with no AutoNumber tries the definition page
    /// once and, refused, leaves the counts as the file has them (measured). Of a statement that
    /// <paramref name="failed"/>, the rows it had finished with — the first <paramref name="standing"/> — are counted and
    /// MSysObjects' page is left alone, as ACE's leaves it (measured).</summary>
    private void CountAdded(IReadOnlyList<HashSet<int>> rows, int standing, bool failed, bool last)
    {
        // A system table's own counting comes first, as its writers have it: its row is noted after.
        if (!failed && !_table.IsSystem) _channel.CatalogRewrite.RowAddedOrRemoved(systemTable: false, rewrite: last);
        int counted = failed ? standing : rows.Count;
        if (counted != 0 && !_table.Columns.Any(c => c.IsAutoNumber) && LockForCounts(failed))
        {
            JetFormatBase format = _channel.Format;
            byte[] tdef = _channel.ReadPageShared(_table.DefinitionPage).Span.ToArray();
            TableDefinition.WriteRowCount(tdef, format, TableDefinition.ReadRowCount(tdef, format) + counted);
            var gained = new Dictionary<int, int>();
            for (int i = 0; i < counted; i++)
                foreach (int root in rows[i]) gained[root] = gained.GetValueOrDefault(root) + 1;
            WriteNewKeyCounts(tdef, gained);
        }
        if (!failed && _table.IsSystem) _channel.CatalogRewrite.RowAddedOrRemoved(systemTable: true, rewrite: false);
    }

    /// <summary>Locks the table's definition page for its counts (<see cref="JetLockPurpose.DefinitionCounts"/>): tried
    /// once, false when another user holds it. A system table's is left to the commit — the statement's end, or the
    /// transaction's <c>COMMIT</c> — where ACE's design changes lock the catalog tables' definition pages
    /// (<see cref="PageChannel.LockAtCommit"/>): MSysObjects' is written there with the row counted on it, and takes
    /// no rewrite beside (<see cref="CatalogRewrite.RowAddedOrRemoved"/>). So is the page a statement that
    /// <paramref name="failed"/> inside a caller's transaction keeps its counts on: ACE locks none as the statement
    /// fails, and that page first of all at the <c>COMMIT</c> (measured, locking.md §8.5).</summary>
    private bool LockForCounts(bool failed) =>
        (_table.IsSystem || failed && _channel.InUserTransaction) && _channel.LockAtCommit(_table.DefinitionPage, counts: true)
        || _channel.LockForUpdate(_table.DefinitionPage, purpose: JetLockPurpose.DefinitionCounts);

    /// <summary>
    /// Rewrites an existing row in place at its slot (page + row index preserved, matching Access, so
    /// index rowid pointers stay valid). Any written memo/OLE value is re-materialized onto LVAL pages;
    /// the page is repacked to absorb a size change (slot order = physical order, as Access keeps it).
    /// A row that no longer fits its page is <b>relocated</b> — the slot becomes a 4-byte forward pointer and
    /// the row moves to a page with room, as Access does — and one that outgrows its new page moves again.
    /// Index-key maintenance for a changed indexed column is the caller's responsibility. <c>buffer</c> is the one
    /// the statement builds its updated rows in (see RowCodec's <c>Encode</c>), or null for a row rewritten on its own.
    /// <c>written</c> are the columns the statement writes, those it changes among them, in the statement's order; null
    /// for just those it changes.
    /// <c>freeLater</c> leaves the long values the row no longer names to <see cref="FreeReplaced"/>, which the caller
    /// makes once it has moved the row's index entries: ACE gives them back after those (measured, locking.md §7.2).
    /// Returns the row as its index entries are keyed: the values, a DATETIME2 column as the field it stores.
    /// </summary>
    public object?[] Update(RowId id, object?[] values, HashSet<int> changedColumns, byte[]? buffer = null,
        IReadOnlyCollection<int>? written = null, Action<object?[]>? validate = null, bool copyDateTimes = false,
        Action<object?[]>? versions = null, bool freeLater = false)
    {
        // An update is several writes — the new long values materialised onto pages, then the row itself, then
        // the old long values freed — and the row can fail (a record that has grown past 4060, a page that will
        // not take it). Under the SQL engine every statement already runs in a transaction, but a caller using
        // the Core API directly had no such cover: the failure left the new value's pages written with the row
        // still naming the old one. What this adds is only the undo.
        bool ownTransaction = !_channel.InTransaction;
        if (ownTransaction) _channel.BeginTransaction();
        try
        {
            object?[] keys = UpdateCore(id, values, changedColumns, buffer, written ?? changedColumns, validate, copyDateTimes,
                versions, freeLater);
            if (ownTransaction) _channel.CommitTransaction(flush: false);
            return keys;
        }
        catch when (ownTransaction)
        {
            _channel.RollbackTransaction(failed: true);
            throw;
        }
    }

    // What gives back the long values the row last rewritten no longer names, left to the caller (FreeReplaced).
    private Action? _freeReplaced;

    /// <summary>Gives back the long values the row <see cref="Update"/> rewrote no longer names, and puts the chains it
    /// wrote into their column's maps, where the rewrite left them to its caller (<c>freeLater</c>).</summary>
    internal void FreeReplaced()
    {
        Action? free = _freeReplaced;
        _freeReplaced = null;
        free?.Invoke();
    }

    private object?[] UpdateCore(RowId id, object?[] values, HashSet<int> changedColumns, byte[]? buffer,
        IReadOnlyCollection<int> written, Action<object?[]>? validate, bool copyDateTimes, Action<object?[]>? versions,
        bool freeLater)
    {
        JetFormatBase format = _channel.Format;
        // The row's page first, before a long value's or an index's, as ACE locks them (measured, locking.md §7.1).
        _channel.LockForUpdate(id.Page);
        RejectExplicitCalculatedValues(values, changedColumns);
        WrapBytes(values);

        // As on insert, keep logical values available to validators and the caller. Only the storage
        // array holds long-value descriptors. A timestamp's exact field also goes into its index key.
        object?[] storage = (object?[])values.Clone();

        // Long-value (memo/OLE) columns: keep the on-disk descriptor of a column the statement does not write verbatim
        // (so it is not needlessly re-materialised onto fresh LVAL pages), and free a written column's old chained
        // pages — after the new values and the row are written, as ACE does: the UPDATE that frees them never reuses
        // them. A
        // column written with the value it already had is re-materialised too (verified vs ACE: SET M = M writes a
        // 3000-character memo's chain again, with a fresh stamp).
        byte[] oldRow = ReadRowBytes(id, toWrite: true);
        // One layout for both: the trailer arithmetic is the same for either selection off this row.
        RowCodec.Layout oldLayout = RowCodec.ParseLayout(_table, format, oldRow);
        var oldDescriptors = RowCodec.LongValueDescriptors(_table.Columns, oldLayout, oldRow);
        var oldCalculated = RowCodec.CalculatedSlots(_table.Columns, oldLayout, oldRow);
        var replaced = new List<(ColumnDef Column, byte[] Descriptor)>();
        object?[]? keys = null;
        foreach (ColumnDef column in _table.Columns)
        {
            if (column.Type == JetDataType.DateTimeExtended && !column.IsCalculated)
            {
                int i = column.Index;
                byte[]? field;
                if (written.Contains(i))
                {
                    object? value = values[i];
                    field = value is null ? null : JetTypeCodec.EncodeExtendedDateTime(value, copyDateTimes ? null : column.Scale);
                }
                else
                    field = oldLayout.IsPresent(column.ColumnId) ? oldLayout.Field(column).ToArray() : null;

                keys ??= (object?[])values.Clone();
                keys[i] = storage[i] = field;
                if ((validate is not null || HasCalculatedColumns) && field is not null)
                    values[i] = JetTypeCodec.ProjectExtendedDateTime(field);
                continue;
            }
            if (column.Type is not (JetDataType.Memo or JetDataType.Ole)) continue;
            if (!oldDescriptors.TryGetValue(column.Index, out byte[]? oldDescriptor)) continue; // old value was null
            if (written.Contains(column.Index)) replaced.Add((column, oldDescriptor));
            else storage[column.Index] = new LongValueStore.DescriptorValue(oldDescriptor);
        }
        // What holds each replaced value is locked next, right after the row's page and before a page is taken for the
        // new values, as ACE's UPDATE locks them (measured, locking.md §7.2). Outside a statement the lock is the
        // free's alone (ConnectionLocks.LockPage), and is taken there.
        if (_channel.Statement is not null)
            foreach ((_, byte[] descriptor) in replaced) LockLongValue(descriptor);

        // A calculated column is recomputed only when the UPDATE writes a column its expression READS —
        // measured against ACE, which leaves the cached value untouched otherwise and refreshes it even when
        // a referenced column is rewritten with the value it already had (§3.4a). Carrying the old envelope
        // over verbatim is therefore not an optimisation: recomputing every time would write bytes ACE never
        // would, and a cache neither engine re-derives on read is exactly where that stays invisible.
        Dictionary<int, byte[]>? preservedCalculated = null;
        foreach (ColumnDef column in _table.Columns)
        {
            if (!column.IsCalculated) continue;
            if (CalculatedValue.ReferencedIndexes(column, _table).Overlaps(written)) continue;
            if (!oldCalculated.TryGetValue(column.Index, out byte[]? kept)) continue;
            (preservedCalculated ??= [])[column.Index] = kept;
        }

        // A calculated column that IS being recomputed abandons whatever its old result occupied, so a
        // memo-backed one has to give its LVAL pages back — nothing else will, and the row's new descriptor
        // overwrites the only reference to them. A preserved column keeps its pages precisely because the
        // descriptor carried over verbatim still points at them.
        foreach (ColumnDef column in _table.Columns)
        {
            if (!column.IsCalculated || !column.HasLongValueMap) continue;
            if (preservedCalculated?.ContainsKey(column.Index) == true) continue;
            if (oldCalculated.TryGetValue(column.Index, out byte[]? stale)
                && stale.Length >= format.LongValueDescriptorSize)
                FreeLongValue(column, stale, releaseAtClose: false, JetLockPurpose.LongValueReplace);
        }

        List<int> unwritten = MaterializeLongValues(storage, [.. replaced
            .Where(r => LongValueStore.Read(r.Descriptor, format).Storage == LongValueStore.StorageKind.Chained)
            .Select(r => r.Column.Index)], versions is null ? null : () => versions(values));

        // Checked once the new long values are on their pages, as on the insert path (see Insert). A unique index is
        // asked as its entry is about to move, under the write's locks (Table.Update).
        validate?.Invoke(values);
        EnforceNonNullKeys(values, changedColumns);
        // The old values go once the row is rewritten — and its index entries moved, where the caller moves them — as
        // ACE changes the pages (measured, locking.md §8.9).
        void Free()
        {
            OwnChains();
            // The page taken unwritten goes ahead of the chain: to the free map at the session's look (measured,
            // page-05 §9.1), which the chain's free then makes (FreeLongValue).
            foreach (int page in unwritten) _channel.Allocator.Release(page, atLook: true);
            // A chain goes back at once; a single-page value's page this empties is held, as a delete holds it (measured).
            foreach ((ColumnDef column, byte[] descriptor) in replaced)
                FreeLongValue(column, descriptor, releaseAtClose: true, JetLockPurpose.LongValueReplace);
        }
        void FreeNowOrLater()
        {
            if (freeLater) _freeReplaced = Free;
            else Free();
        }

        // Written over the old row, as ACE writes it: its fixed bytes, its dropped columns' chunks and their bits
        // stay wherever the new values do not land.
        var encoder = new RowCodec(_table.Columns, format,
            _table.VariableColumnCount, SpillCalculated, _table.ColumnIdHighWater);
        CalculatedResults? results = !HasCalculatedColumns ? null
            : new CalculatedResults(_table, values, _databaseCollation, format, column =>
                preservedCalculated?.ContainsKey(column.Index) != true ? null
                    : () => new RowCodec(_table.Columns, format, _table.VariableColumnCount, columnIdHighWater: _table.ColumnIdHighWater,
                        longValues: new LongValueStore(_channel), decode: [.. _table.Columns.Select(c => c.Index == column.Index)])
                        .Decode(oldRow)[column.Index]);
        byte[] record = encoder.Encode(storage, preservedCalculated, results, oldLayout,
            UpdateSlack(oldLayout, changedColumns), buffer, written);

        RewriteRowRaw(id, record, rewrite: true);
        if (buffer is not null) record.CopyTo(buffer, 0);
        FreeNowOrLater();
        return keys ?? values;
    }

    /// <summary>Locks what holds a long value a rewrite of its row replaces, ahead of the rewrite: a chain's first page,
    /// the byte and then the lock on top of it (<see cref="ConnectionLocks.LockPage"/>), and a packed value's page.
    /// <see cref="FreeLongValue"/> gives the value back under them.</summary>
    private void LockLongValue(byte[] descriptor)
    {
        (_, LongValueStore.StorageKind storage, _, int valuePage, _) = LongValueStore.Read(descriptor, _channel.Format);
        if (storage == LongValueStore.StorageKind.Chained)
            _channel.Locks.LockPage(valuePage, JetLockPurpose.LongValueReplace, out _);
        else if (storage == LongValueStore.StorageKind.SinglePage && valuePage > 0 && valuePage < _channel.PageCount)
            _channel.LockForUpdate(valuePage);
    }

    /// <summary>The slack a new record keeps (spec §5): ACE writes the statement's values over the all-defaults
    /// record in the order the statement names them, and a value shorter than the one it replaces leaves the
    /// difference behind, which a longer one takes up before the record grows. A Memo or OLE default is no part of
    /// that record (verified). Read off the chunks the new record is encoded with.</summary>
    private Func<IReadOnlyList<byte[]>, int> InsertSlack(JetFormatBase format, object?[] defaults, IReadOnlyList<int> order)
    {
        // Each named variable column's slot, and the bytes its default takes there.
        var named = new List<(int Slot, int From)>();
        foreach (int index in order)
        {
            ColumnDef column = _table.Columns[index];
            if (column.IsFixedLength || column.IsCalculated) continue;
            int from = column.Type is JetDataType.Memo or JetDataType.Ole || defaults[index] is not { } value
                ? 0
                : Types.JetTypeCodec.Encode(column, value, format).Length;
            named.Add((column.VariableIndex, from));
        }
        return chunks =>
        {
            int slack = 0;
            foreach ((int slot, int from) in named)
            {
                int to = chunks[slot].Length;
                slack = to < from ? slack + from - to : Math.Max(0, slack - (to - from));
            }
            return slack;
        };
    }

    /// <summary>The slack an updated record keeps (spec §5): the old record's, less what the new values grow by —
    /// unless one of them shrinks, which compacts the record and leaves none (verified). Read off the chunks the new
    /// record is encoded with.</summary>
    private Func<IReadOnlyList<byte[]>, int> UpdateSlack(in RowCodec.Layout old, IReadOnlySet<int> changedColumns)
    {
        // Each changed variable column's slot, and the bytes it took in the old record.
        var changed = new List<(int Slot, int From)>();
        foreach (int index in changedColumns)
        {
            ColumnDef column = _table.Columns[index];
            if (column.IsFixedLength || column.IsCalculated) continue;
            changed.Add((column.VariableIndex,
                column.VariableIndex < old.NumVar ? old.VarChunk(column.VariableIndex).Length : 0));
        }
        int oldSlack = old.Slack;
        return chunks =>
        {
            int slack = oldSlack;
            foreach ((int slot, int from) in changed)
            {
                int to = chunks[slot].Length;
                if (to < from) return 0;
                slack = Math.Max(0, slack - (to - from));
            }
            return slack;
        };
    }

    /// <summary>Writes <paramref name="record"/> as a hidden row on a page with room and turns the slot at
    /// <paramref name="id"/> into the forward record pointer that names it. A pointer always fits the slot the
    /// row is vacating, so this cannot fail for want of space.</summary>
    private void Relocate(JetFormatBase format, RowId id, byte[] record)
    {
        (int targetPage, int targetRow) = WriteHiddenRow(format, record);
        var pointerBytes = new byte[PageBuffer.RecordPointerSize];
        PageBuffer.WriteRecordPointer(pointerBytes, 0, targetRow, targetPage);
        TryRewriteRowInPlace(id.Page, id.Row, pointerBytes, pointer: true);
    }

    /// <summary>Writes <paramref name="record"/> for the row the pointer at <paramref name="id"/> names,
    /// <paramref name="target"/>, as ACE does (measured, page-01): back in its own slot when it fits there, though it
    /// would fit where it lies too; else on the page it was moved to, its slot still hidden; else on a page with room, the
    /// pointer re-aimed. The row keeps its id, so every index entry still names it.</summary>
    /// <param name="format">The file's format.</param>
    /// <param name="id">The slot with the pointer.</param>
    /// <param name="record">The row's new bytes.</param>
    /// <param name="target">The row as it lies.</param>
    /// <param name="rewrite">The write is an UPDATE's (<see cref="TryRewriteRowInPlace"/>), which writes the pointer's page
    /// too where the row stays on the page it was moved to (measured).</param>
    private void RewriteRelocated(JetFormatBase format, RowId id, byte[] record, DataPage.RelocatedRow target, bool rewrite)
    {
        int targetPage = target.Buffer.PageNumber;
        if (TryRewriteRowInPlace(id.Page, id.Row, record, pointer: false, rewrite))
        {
            ReclaimRelocationTarget(format, target, release: true);
            return;
        }
        // The pointer's page is written before the page the row was moved to, as ACE changes them (measured, locking.md
        // §8.9). A pointer can name a row of its own page, which the row's own write then writes.
        if (rewrite && targetPage != id.Page)
            _channel.WritePage(id.Page, _channel.ReadPageShared(id.Page).Span, parsed: null, rewrite: true);
        if (!TryRewriteRowInPlace(targetPage, target.RowNumber, record, rewrite: rewrite))
        {
            ReclaimRelocationTarget(format, target, release: false);
            Relocate(format, id, record);
        }
    }

    /// <summary>Rewrites the row at (page, slot) in place, repacking the page from the end in slot order so
    /// every row id is preserved and each slot keeps its flags — but that <paramref name="pointer"/> says whether the slot
    /// now holds a forward pointer, or the row itself again; null leaves it what it is. Returns false without writing if the
    /// row no longer fits the page. <paramref name="rewrite"/>: the
    /// page is written though the row comes out as it was (<see cref="PageChannel.WritePage(int, ReadOnlySpan{byte}, object?, bool)"/>)
    /// — an UPDATE's row, whose page ACE writes, its slot one higher, when no byte differs (measured, locking.md §7.2).</summary>
    private bool TryRewriteRowInPlace(int pageNumber, int slot, byte[] record, bool? pointer = null, bool rewrite = false)
    {
        JetFormatBase format = _channel.Format;
        // Pool the transient working page: read into a rented buffer, repack in place, write back, return it —
        // instead of allocating (and immediately discarding) two 4 KB arrays (ReadPage's + ToArray's) per rewrite.
        byte[] page = ArrayPool<byte>.Shared.Rent(format.PageSize);
        try
        {
            PageBuffer source = _channel.ReadPageShared(pageNumber);
            source.Span.CopyTo(page);
            int rowCount = DataPage.ReadRowCount(page, format);

            var rows = new ReadOnlyMemory<byte>[rowCount];
            var flags = new RowSlotFlags[rowCount];
            int directoryEnd = DataPage.DirectoryEnd(format, rowCount);
            int prevEnd = format.PageSize;
            for (int i = 0; i < rowCount; i++)
            {
                (int offset, flags[i]) = DataPage.ReadSlot(page, format, i);
                // Same invariant DataPage enforces on the read side — this repacker rewrites the page, so a
                // bad directory entry must be reported before the first CopyTo rather than mid-repack.
                DataPage.ValidateSlot(pageNumber, format.PageSize, i, offset, prevEnd, directoryEnd);
                rows[i] = source.Data.Slice(offset, prevEnd - offset); // preserve every row's bytes (deleted/overflow included)
                prevEnd = offset;
            }
            rows[slot] = record;
            if (pointer is { } points)
                flags[slot] = points ? flags[slot] | RowSlotFlags.Overflow : flags[slot] & ~RowSlotFlags.Overflow;

            if (!DataPage.LayRows(page.AsSpan(0, format.PageSize), format, rows, flags)) return false;
            _channel.WritePage(pageNumber, page.AsSpan(0, format.PageSize), parsed: null, rewrite);
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(page); }
    }

    /// <summary>Writes a relocated row's bytes onto a page with room, as a hidden slot (Access marks it
    /// "deleted" so scans skip it there — it's only reached via the forward pointer). Returns its location.</summary>
    private (int Page, int Row) WriteHiddenRow(JetFormatBase format, byte[] record)
    {
        (int pageNumber, byte[] page) = FindPageWithRoom(format, record.Length + format.DataRowDirectoryEntrySize);
        int rowCount = AppendRow(format, pageNumber, page, record, RowSlotFlags.Deleted); // hidden target
        _channel.WritePage(pageNumber, page);
        return (pageNumber, rowCount);
    }

    /// <summary>Appends <paramref name="record"/> to a page <see cref="FindPageWithRoom"/> chose, returning its row.
    /// That page declared the room, so a page whose rows leave none is corrupt.</summary>
    private static int AppendRow(JetFormatBase format, int pageNumber, byte[] page, byte[] record, RowSlotFlags flags) =>
        DataPage.TryAppendRow(page, format, record, flags, out int row)
            ? row
            : throw new InvalidDataException(
                $"Data page {pageNumber} declares room for a {record.Length}-byte row, but its rows leave none.");

    /// <summary>
    /// Deletes the row at <paramref name="id"/>: reclaims its space, removes its entry from every index, frees its long
    /// values as ACE frees a delete's (see <see cref="FreeLongValue"/>), then counts it on the definition page
    /// (<see cref="CountRemoved"/>) — in that order, as ACE's <c>DELETE</c> locks a row's pages: the data page — a
    /// relocated row's pointer page, then the page it was moved to — and the table's usage-map page when the page's
    /// free bit changes; each index's path, in index order; the first page of each chained long value, and the
    /// column's usage-map page; one row after another (measured, locking.md §7.3). A relocated row's hidden target is
    /// reclaimed too. A page whose last live row this was is released outright (<see cref="ReleaseIfEmptied"/>).
    /// </summary>
    /// <param name="id">The row.</param>
    /// <param name="values">The row's values, which its index keys are made of.</param>
    /// <param name="atStatementEnd">The row is one of those a statement deletes from a table it opened: inside the
    /// statement its counting is left to the statement's end, which counts all its rows of the table at once, as ACE's
    /// DELETE counts them (<see cref="PageChannel.CountAtStatementEnd"/>). Outside a statement, and otherwise, the row is
    /// counted now.</param>
    public void Delete(RowId id, object?[] values, bool atStatementEnd = false)
    {
        JetFormatBase format = _channel.Format;

        // The row's page first, before an index's or a long value's, as ACE locks them (measured).
        _channel.LockForUpdate(id.Page);
        byte[] rowBytes = ReadRowBytes(id, toWrite: true);
        var oldDescriptors = RowCodec.LongValueDescriptors(_table, format, rowBytes);

        // Which real indexes this row was the LAST holder of a key for. Asked before the row and its entries go, with
        // the row itself excluded, so the answer is "does another row still carry this key". The indexes the row is
        // left out of go with them for the counting, each as the complement of its ordinal (CountRemoved).
        HashSet<int> lastKeyLost = IndexesLosingTheirLastKey(format, rowBytes, id, out HashSet<int> leftOut);
        foreach (int ordinal in leftOut) lastKeyLost.Add(~ordinal);

        byte[] page = ArrayPool<byte>.Shared.Rent(format.PageSize);
        try
        {
            _channel.ReadPage(id.Page, page);
            RowSlotFlags entry = DataPage.ReadSlot(page, format, id.Row).Flags;

            // A LIVE slot carrying the overflow flag is a 4-byte forward pointer to a relocated row rather
            // than the row itself, so the row it forwards to has to go first — otherwise deleting a relocated
            // row strands it on its own page for ever, which for a widened row is far more than the
            // pointer's own four bytes. ACE reclaims both (verified: the target's page comes back to a bare
            // 4080 free, and the pointer's four bytes return to this one).
            //
            // Deleted must be excluded, not just overflow: ReclaimRow's own tombstone is deleted+overflow
            // (0xC000) and zero-length, so testing the overflow bit alone treats a tombstone as a relocation
            // source and reads four bytes of the NEIGHBOURING row as a page/row pointer.
            DataPage.RelocatedRow target = default;
            bool relocated = (entry & (RowSlotFlags.Deleted | RowSlotFlags.Overflow)) == RowSlotFlags.Overflow;
            if (relocated)
            {
                DataPage.TryReadRow(new PageBuffer(page.AsMemory(0, format.PageSize), id.Page), format, id.Row,
                    out DataPage.RowSlot sourceSlot, out ReadOnlySpan<byte> sourceBytes);
                target = DataPage.ResolveRelocation(_channel, _table.DefinitionPage, sourceSlot, sourceBytes, toWrite: true);
            }

            DataPage.ReclaimRow(page.AsSpan(0, format.PageSize), format, id.Row);
            // The row's page is changed first — before the page a relocated row was moved to, and before the map's —
            // as ACE changes them (measured, locking.md §8.9).
            _channel.WritePage(id.Page, page.AsSpan(0, format.PageSize));
            if (relocated)
            {
                ReclaimRelocationTarget(format, target, release: false);
                _channel.ReadPage(id.Page, page);   // the row it forwarded to can have been on this page
            }
            // The page has room again, so its bit goes back into the table's free-pages map — the mirror of the
            // insert path clearing it when the page filled (AllocateDataPage). Without this the space a delete
            // frees in a full page is space no later insert ever looks at, and ACE sets the bit here too
            // (measured: deleting a row from the first of many pages, ACE writes the map holder and LibRed did not).
            // A page the delete empties gets it too, before its release takes it out again: a map that cannot take
            // the bit turns reference form on the way, as ACE's does (measured: deleting every seventh row of a
            // one-row-a-page table gives its free-pages map a bitmap for each range). A relocated row's bit is that of
            // the page it was moved to, where its bytes lay, and its pointer's page gets none (measured: a row moved
            // from page 429 to 536, deleted, leaves 536 marked and 429 not).
            UpdateUsageBit(format.TdefFreePagesOffset, relocated ? target.Buffer.PageNumber : id.Page, set: true);
            ReleaseIfEmptied(format, page, id.Page);
        }
        finally { ArrayPool<byte>.Shared.Return(page); }

        // Its index entries next, in index order, then its long values — a chained value's pages given back at once, a
        // packed value held until close, as ACE frees them.
        var tree = new IndexTree(_channel, _table);
        foreach (IndexDef index in _table.RealIndexes)
            tree.DeleteEntry(index, values, id);
        foreach (ColumnDef column in _table.Columns)
            if ((column.Type is JetDataType.Memo or JetDataType.Ole || column.HasLongValueMap)
                && oldDescriptors.TryGetValue(column.Index, out byte[]? d))
                FreeLongValue(column, d, releaseAtClose: true, JetLockPurpose.LongValueRemove);

        if (!atStatementEnd || !_channel.CountAtStatementEnd(_table.DefinitionPage, lastKeyLost, CountRemoved))
            CountRemoved([lastKeyLost], standing: 1, failed: false, last: true);
    }

    /// <summary>Counts rows <see cref="Delete"/> removed on the table's definition page — <paramref name="rows"/>, for
    /// each, the real indexes it was the last holder of a key in — in one write, after their pages. Of a statement that
    /// <paramref name="failed"/>, the first <paramref name="standing"/> are rows it had finished with, counted whole,
    /// and of a row after them — one it was refused at, by a relationship — the index entries are counted and the row
    /// is not: ACE's <c>DELETE</c> of five rows refused at the fourth leaves the row count three lower and each
    /// counting index's total four lower, with all five rows there (measured); MSysObjects' definition page is then
    /// left alone.</summary>
    private void CountRemoved(IReadOnlyList<HashSet<int>> rows, int standing, bool failed, bool last)
    {
        if (rows.Count == 0) return;
        // A DELETE refused at its first row keeps nothing: ACE takes no lock of the definition page and writes none
        // (measured: a parent row refused by its child's row).
        if (failed && standing == 0) return;
        JetFormatBase format = _channel.Format;

        // The counts last, locked, then read (see Insert), and MSysObjects' definition page before them: ACE's DELETE
        // locks both once, after every row's data and index pages, one row or many (measured). It tries the definition
        // page once; another user holding it, the rows go all the same and the counts are left as the file has them —
        // the row count too high by the rows deleted, and each index's total with it, for good: a later statement
        // counts on from the file's value, and no close puts it right (measured).
        if (!failed) _channel.CatalogRewrite.RowAddedOrRemoved(_table.IsSystem, rewrite: last && !_table.IsSystem);
        byte[] tdef = ArrayPool<byte>.Shared.Rent(format.PageSize);
        try
        {
            if (!LockForCounts(failed)) return;
            _channel.ReadPage(_table.DefinitionPage, tdef);
            // Never below 0: a count a failed DELETE left too low stops there, as ACE's does (measured: a count of 2
            // over five rows reads 0 after a DELETE of all five, and after a second DELETE refused at its fourth row).
            TableDefinition.WriteRowCount(tdef, format,
                Math.Max(0, TableDefinition.ReadRowCount(tdef, format) - (failed ? standing : rows.Count)));

            // ACE's index entry counts on delete, measured against a DAO delete of the same row
            // (ComplexDeleteByteParityProbeTest): the TOTAL count (+0) drops by one on every real index, and
            // the UNIQUE count (+4) only where the row was the last holder of its key. Deliberately NOT the
            // mirror of insert, which leaves the total alone and only raises the unique count — so the total
            // drifts downward across insert/delete cycles in ACE too. Faithful, not tidy.
            //
            // A total already reading 0 is the exception: ACE leaves that index's pair ENTIRELY alone, unique
            // included. Measured on the same probe — a flat table's index with total 0 and unique 3 came back
            // from a DAO delete still 0 and 3, while its siblings with a non-zero total each dropped by one.
            // So it is not a clamp (a clamp would still have taken unique to 2); a zero total marks a counter
            // ACE is not maintaining, and it stops touching the pair. Without this the totals go negative.
            //
            // While the total is still counting, though, the unique count is held to no more than it, as an UPDATE's
            // key move holds it (CountKeyMoved). Measured by whole-file diff (WholeFileParityProbeTest, DELETE FROM
            // Customer): an index reading total 6 and unique 7 over twelve rows of distinct keys ends 0 and 0 in ACE;
            // the sixth delete takes the total to 0 and the unique count with it, and the six after it touch nothing.
            // Its sibling at total 0 and unique 13 stayed 0 and 13. Rows are counted one after another, in the order
            // they went.
            //
            // An IGNORE NULL index the row is left out of never counted it, so the delete leaves that pair alone too
            // (measured: deleting the one row with a Null key of six held keys, 6 and 6 stay 6 and 6, then 5 and 5).
            IndexDef[] realIndexes = [.. _table.Indexes.GroupBy(i => i.RealIndexOrdinal).Select(g => g.First())];
            foreach (HashSet<int> lastKeyLost in rows)
                foreach (IndexDef index in realIndexes)
                {
                    if (lastKeyLost.Contains(~index.RealIndexOrdinal)) continue;   // left out of it (Delete)
                    (int total, int unique) = TableDefinition.ReadIndexCounts(tdef, format, index.RealIndexOrdinal);
                    if (total == 0) continue;
                    TableDefinition.WriteIndexCounts(tdef, format, index.RealIndexOrdinal, total - 1,
                        Math.Min(lastKeyLost.Contains(index.RealIndexOrdinal) ? unique - 1 : unique, total - 1));
                }

            WriteDefinitionCounters(tdef.AsSpan(0, format.PageSize));
        }
        finally { ArrayPool<byte>.Shared.Return(tdef); }
    }

    /// <summary>
    /// Empties the table the way ACE runs a <c>DELETE</c> with no <c>WHERE</c>: every page goes, and no row is
    /// touched. Each data page and each long-value page is taken out of its owned and free maps and released,
    /// its bytes left exactly as they were — rows, slots and type alike, so no <c>0x0109</c> stamp and no
    /// tombstones, and the table's first data page goes with the rest. Every index keeps only its root, which
    /// becomes an empty leaf over its old entry bytes; the other pages of the tree leave its map and are released
    /// untouched. The row count and every index's pair of counts read 0.
    /// </summary>
    /// <remarks>
    /// Measured by whole-file diff against ACE (<c>WholeFileParityProbeTest</c>), over a 112-page table with two
    /// two-level indexes, a table with chained and packed long values, a definition on continuation pages, a
    /// table already emptied row by row, and tables with no index, a composite key and a foreign key of their
    /// own. The release is held until this handle closes, the route ACE takes for a delete's pages. The engine
    /// decides when ACE takes this path; see <c>StatementExecutor.Delete</c>.
    /// </remarks>
    public void Truncate()
    {
        JetFormatBase format = _channel.Format;
        var maps = new UsageMap(_channel, _table);

        foreach (int page in maps.DataPages().ToList())
            ReleaseDataPage(format, page);

        TableDefinition definition = LongValueMaps;
        foreach ((int columnId, (int Row, int Page) owned) in definition.LongValueOwnedMaps)
        {
            if (owned.Page == 0) continue;
            definition.LongValueFreeMaps.TryGetValue(columnId, out (int Row, int Page) free);
            foreach (int page in maps.PagesInMap(owned.Row, owned.Page).ToList())
                ReleaseLongValuePage(page, owned, free, atLook: false);
        }

        IndexDef[] realIndexes = [.. _table.Indexes.GroupBy(i => i.RealIndexOrdinal).Select(g => g.First())];
        var tree = new IndexTree(_channel, _table);
        foreach (IndexDef index in realIndexes)
            tree.Empty(index);

        // Its counters after the pages it gives back — inside a caller's transaction, at its COMMIT, as ACE's emptying
        // DELETE there locks the definition page at COMMIT (measured).
        if (!_channel.CountAtStatementEnd(_table.DefinitionPage, [], CountEmptied))
            CountEmptied([], standing: 0, failed: false, last: true);
    }

    /// <summary>Writes the counts of a table <see cref="Truncate"/> emptied: no row, and no entry in any index. A
    /// statement that <paramref name="failed"/> keeps nothing of it.</summary>
    private void CountEmptied(IReadOnlyList<HashSet<int>> rows, int standing, bool failed, bool last)
    {
        if (failed) return;
        JetFormatBase format = _channel.Format;
        byte[] tdef = ArrayPool<byte>.Shared.Rent(format.PageSize);
        try
        {
            // Its counters: locked, then read (see Insert) — tried once, as ACE's emptying DELETE tries it; another user
            // holding it, the rows go all the same and the counts are left as the file has them (measured), as a
            // row-by-row delete's are.
            if (!_channel.LockForUpdate(_table.DefinitionPage, purpose: JetLockPurpose.DefinitionCounts)) return;
            _channel.ReadPage(_table.DefinitionPage, tdef);
            TableDefinition.WriteRowCount(tdef, format, 0);
            foreach (IndexDef index in _table.Indexes.GroupBy(i => i.RealIndexOrdinal).Select(g => g.First()))
                TableDefinition.WriteIndexCounts(tdef, format, index.RealIndexOrdinal, 0, 0);
            WriteDefinitionCounters(tdef.AsSpan(0, format.PageSize));
        }
        finally { ArrayPool<byte>.Shared.Return(tdef); }
    }

    /// <summary>Counts an UPDATE's key move in <paramref name="index"/>'s statistics as ACE does (verified): the
    /// total drops by one, as on a delete, and the unique count is then held to no more than the total. Whether the
    /// old key had another holder does not matter, the new key advances nothing, and a key set to the value it holds
    /// is counted as one that moved (measured: <c>SET A = A</c> takes an index on <c>A</c> from 1024 and 1024 to 1023
    /// and 1023). A total already reading 0 is
    /// left alone, as a delete leaves it — and with no other to count the definition page is not locked at all, as ACE's
    /// UPDATE of such an index does not try it (measured). Otherwise it is tried once, as ACE's UPDATE tries it, and another
    /// user holding it leaves the counts as the file has them, as a delete's are (see <see cref="Delete"/>); granted,
    /// they go with the statement's batch, as ACE's do (measured). <paramref name="atStatementEnd"/> leaves the counting
    /// to the statement's end, where every key it moved in the table is counted in one write: ACE's UPDATE locks the
    /// definition page once, last, after every row's pages (measured).</summary>
    public void CountKeyMoved(IndexDef index, bool atStatementEnd)
    {
        HashSet<int> moved = [index.RealIndexOrdinal];
        if (!atStatementEnd || !_channel.CountAtStatementEnd(_table.DefinitionPage, moved, CountKeysMoved))
            CountKeysMoved([moved], standing: 1, failed: false, last: true);
    }

    /// <summary>Counts key moves on the table's definition page (<see cref="CountKeyMoved"/>) —
    /// <paramref name="moves"/>, for each, the real index it was in — in one write. An <c>UPDATE</c> that
    /// <paramref name="failed"/> keeps the first <paramref name="standing"/>: a move is counted before the new key
    /// is checked, so a write an index refuses has counted it too (measured).</summary>
    private void CountKeysMoved(IReadOnlyList<HashSet<int>> moves, int standing, bool failed, bool last)
    {
        if (failed) moves = [.. moves.Take(standing)];
        if (moves.Count == 0) return;
        JetFormatBase format = _channel.Format;
        // A zero total is never raised again but by building the index, so the page as it stands answers that: ACE
        // judges it from the page as the file has it at the statement (measured).
        PageBuffer asItStands = _channel.ReadPageShared(_table.DefinitionPage);
        if (moves.All(move => move.All(ordinal => TableDefinition.ReadIndexCounts(asItStands.Span, format, ordinal).Total == 0)))
            return;
        byte[] tdef = ArrayPool<byte>.Shared.Rent(format.PageSize);
        try
        {
            // Its counters: locked, then read (see Insert).
            if (!LockForCounts(failed)) return;
            _channel.ReadPage(_table.DefinitionPage, tdef);
            foreach (HashSet<int> move in moves)
                foreach (int ordinal in move)
                {
                    (int total, int unique) = TableDefinition.ReadIndexCounts(tdef, format, ordinal);
                    if (total == 0) continue;
                    TableDefinition.WriteIndexCounts(tdef, format, ordinal, total - 1, Math.Min(unique, total - 1));
                }
            WriteDefinitionCounters(tdef.AsSpan(0, format.PageSize));
        }
        finally { ArrayPool<byte>.Shared.Return(tdef); }
    }

    /// <summary>
    /// The real-index ordinals for which the row at <paramref name="id"/> holds the only copy of its key, so
    /// removing the row also removes a distinct key. An index the row is excluded from (IgnoreNulls with an
    /// all-null key) never counted it, so it is never counted down either — the mirror of the insert side; those
    /// real indexes come back in <paramref name="leftOut"/>.
    /// </summary>
    private HashSet<int> IndexesLosingTheirLastKey(JetFormatBase format, byte[] rowBytes, RowId id, out HashSet<int> leftOut)
    {
        var lost = new HashSet<int>();
        leftOut = [];
        if (_table.Indexes.Count == 0) return lost;

        // With a long-value reader, because these values are handed to the index key encoder: a Memo column IS
        // indexable, and decoded without the reader it comes back as its 12-byte on-disk descriptor, which the
        // encoder's text path casts to string and dies on. A decode that feeds a key needs the value the
        // column holds, not the pointer to it. Only the columns an index has: a long value no key is made of is not
        // read, as ACE's DELETE reads none it only removes (measured, locking.md §6.5).
        bool[] keys = new bool[_table.Columns.Max(c => c.Index) + 1];
        foreach (IndexDef index in _table.Indexes)
            foreach (var key in index.Columns) keys[key.Column.Index] = true;
        object?[] values = new RowCodec(_table.Columns, format, _table.VariableColumnCount,
            columnIdHighWater: _table.ColumnIdHighWater, longValues: new LongValueStore(_channel), decode: keys) { StoredDateTimes = true }
            .Decode(rowBytes);
        var writer = new IndexTree(_channel, _table);
        foreach (IndexDef index in _table.Indexes.GroupBy(i => i.RealIndexOrdinal).Select(g => g.First()))
        {
            if (index.RootPage <= 0) continue;
            if (IndexTree.LeavesOut(index, values))
            {
                leftOut.Add(index.RealIndexOrdinal);
                continue;
            }
            if (!writer.KeyExists(index, values, id.Packed))
                lost.Add(index.RealIndexOrdinal);
        }
        return lost;
    }

    /// <summary>Reclaims the row a relocation pointer forwards to, on whatever page it lives. The caller resolves
    /// <paramref name="target"/> through <see cref="DataPage"/>, whose checks matter more here than on a
    /// read, because this WRITES: an unvalidated pointer runs ReclaimRow over a live row of an unrelated page,
    /// sliding its neighbours and stamping a tombstone.
    /// <para>A failed check is <b>corruption, and says so</b>. It used to return quietly so that a delete
    /// still removed the row the caller asked about — but the caller only reaches here because the slot is a
    /// live relocation pointer, so a pointer that does not resolve means the file already disagrees with
    /// itself, and carrying on strands the moved row silently. That is also how a bug in this engine's own
    /// relocation writer would look: nothing raised, a page quietly leaked.</para></summary>
    private void ReclaimRelocationTarget(JetFormatBase format, DataPage.RelocatedRow target, bool release)
    {
        byte[] page = ArrayPool<byte>.Shared.Rent(format.PageSize);
        try
        {
            // As it is now: the row's own slot, just written, can be on the same page.
            _channel.ReadPage(target.Buffer.PageNumber, page);
            DataPage.ReclaimRow(page.AsSpan(0, format.PageSize), format, target.RowNumber);
            // Deleting a relocated row writes its page back, never released, even when that was the page's last
            // row — ACE keeps a page emptied this way as an ordinary data page (measured: deleting a relocated row
            // leaves the page it had moved to at type 0x01 with a bare 4080 free and its one slot tombstoned, still
            // in the table's maps). A row going back home empties it as a deletion does, and that page is released
            // (<paramref name="release"/>; measured).
            _channel.WritePage(target.Buffer.PageNumber, page.AsSpan(0, format.PageSize));
            if (release) ReleaseIfEmptied(format, page, target.Buffer.PageNumber, keepLowestFree: false);
        }
        finally { ArrayPool<byte>.Shared.Return(page); }
    }

    /// <summary>
    /// Gives away the page a DELETE has just reclaimed a row from and written back, when that row was the last live
    /// one on it, once its free-pages bit is set. Only the delete path: a page emptied by
    /// reclaiming a hidden relocation target is kept, as ACE keeps it (see <see cref="ReclaimRelocationTarget"/>).
    /// </summary>
    /// <remarks>
    /// <para>A page emptied by DELETE is stamped <see cref="PageType.ReleasedDataPage"/> (<c>0x0109</c>), taken
    /// out of the table's owned and free maps, and released — held until this handle closes, the route ACE
    /// takes for a delete's pages. Nothing else about the page changes: the row count stands and every slot
    /// stays the 0-length deleted+overflow tombstone <see cref="ReclaimRow"/> left, which is already what ACE
    /// writes, so the stamp is the only differing byte.</para>
    /// <para>Measured against ACE over a 1,200-row table with 699 rows deleted from the low end: 18 data pages
    /// emptied, and on each one ACE changed exactly the type's low byte, cleared the page from both of the table's
    /// maps, and set its bit in the global map. This is the same event as an emptied packed long-value page
    /// (<see cref="ReleasePackedValue"/>) and carries the same stamp — <c>0x0109</c> is not confined to
    /// long-value pages, and these carry the table's own owner at <c>0x04</c> rather than an <c>LVAL</c>
    /// signature.</para>
    /// <para>"Emptied" is every slot deleted <b>and</b> zero-length, not merely every slot deleted: a hidden
    /// relocation target is a live row carrying the deleted flag, so a page holding one is not empty.</para>
    /// <para>For a DELETE, a page no lower page of the free-pages map stands before is the exception and is kept —
    /// see <see cref="IsLowestFreePage"/>. A row going back home releases the page it leaves even then
    /// (<paramref name="keepLowestFree"/> false; measured).</para>
    /// </remarks>
    private void ReleaseIfEmptied(JetFormatBase format, byte[] page, int pageNumber, bool keepLowestFree = true)
    {
        if (!IsEmptied(format, page) || keepLowestFree && IsLowestFreePage(pageNumber)) return;
        DataPage.MarkReleased(page);
        _channel.WritePage(pageNumber, page.AsSpan(0, format.PageSize));
        ReleaseDataPage(format, pageNumber);
    }

    /// <summary>Takes a data page out of the table's owned and free maps and releases it — held until this handle
    /// closes, the route ACE takes for a delete's pages.</summary>
    private void ReleaseDataPage(JetFormatBase format, int pageNumber)
    {
        _usageMaps.CatchUpWith(_usageMaps.Pointer(format.TdefOwnedPagesOffset), pageNumber);
        UpdateUsageBit(format.TdefOwnedPagesOffset, pageNumber, set: false);
        UpdateUsageBit(format.TdefFreePagesOffset, pageNumber, set: false);
        _channel.Allocator.Release(pageNumber);
    }

    /// <summary>
    /// Whether <paramref name="pageNumber"/>, just emptied and given its free-pages bit, is the lowest page that map
    /// marks — the page a row-by-row delete keeps, however empty it gets (a <c>DELETE</c> with no <c>WHERE</c> takes
    /// it with the rest: <see cref="Truncate"/>). Measured: deleting every row of a 35-page table releases 34 of them
    /// and leaves the lowest at <c>0x01</c>, still in both of the table's maps; over one-row pages with none marked
    /// free, deleting Ids 10–19 keeps the first page it empties, a later DELETE of 20–24 keeps none, and one of 0–4
    /// keeps its first again, below it — and rows added since that fill the kept page take it out of the map, so the
    /// next DELETE keeps its first emptied page once more.
    /// </summary>
    private bool IsLowestFreePage(int pageNumber) =>
        new UsageMap(_channel, _table).MinFreeDataPage() == pageNumber;

    /// <summary>True when no live row is left on the page: every slot a zero-length deleted tombstone. Slot
    /// offsets are non-increasing, so a slot is zero-length exactly when it repeats the previous one's offset
    /// (the page size standing in for the first).</summary>
    private static bool IsEmptied(JetFormatBase format, byte[] page)
    {
        int rowCount = DataPage.ReadRowCount(page, format);
        int previous = format.PageSize;
        for (int i = 0; i < rowCount; i++)
        {
            (int offset, RowSlotFlags flags) = DataPage.ReadSlot(page, format, i);
            if (!flags.HasFlag(RowSlotFlags.Deleted) || offset != previous) return false;
            previous = offset;
        }
        return true;
    }

    /// <summary>The full inline bytes of the row at <paramref name="id"/> (following an overflow pointer).</summary>
    public byte[] ReadRow(RowId id) => ReadRowBytes(id);

    /// <summary>Rewrites the row at <paramref name="id"/> with the exact <paramref name="record"/> bytes given,
    /// handling growth the same way <see cref="Update"/> does — repack in place if it fits, else relocate as a
    /// hidden row with a forward pointer. The row id is preserved (so index entries stay valid).</summary>
    /// <param name="id">The row.</param>
    /// <param name="record">Its new bytes.</param>
    /// <param name="rewrite">The write is an UPDATE's: the row's page is written though the row comes out as it was,
    /// and the page a relocated row was moved to is locked before it is read
    /// (<see cref="TryRewriteRowInPlace"/>, <see cref="RewriteRelocated"/>).</param>
    public void RewriteRowRaw(RowId id, byte[] record, bool rewrite = false)
    {
        JetFormatBase format = _channel.Format;

        // Check even when this record still fits its page: both UPDATE and an ALTER that appends a
        // retyped slot can grow a record past the format limit without forcing relocation.
        EnsureRecordFits(format, record);

        PageBuffer srcPage = _channel.ReadPageShared(id.Page);
        if (DataPage.ReadSlot(srcPage.Span, format, id.Row).Flags.HasFlag(RowSlotFlags.Overflow))
        {
            DataPage.TryReadRow(srcPage, format, id.Row,
                out DataPage.RowSlot sourceSlot, out ReadOnlySpan<byte> sourceBytes);
            // An ALTER's re-lay reads the page the row was moved to before it is locked, at its write. Its caller locks
            // the rows' own pages ahead of the re-lay, in ACE's order (SchemaEditor.AlterColumnTypeInPlace), and that
            // page is not among them; what keeps other users out of it is the table's design lock, where one is held
            // (SchemaEditor.DesignTable; none through the Core API outside a transaction, locking.md §11.2).
            RewriteRelocated(format, id, record, DataPage.ResolveRelocation(
                _channel, _table.DefinitionPage, sourceSlot, sourceBytes, toWrite: rewrite), rewrite);
            return;
        }
        // Normal row: rewrite in place if it still fits its page (row id preserved). One that no longer fits is
        // relocated to another page as a hidden ("deleted") record, and this slot turned into a 4-byte forward
        // pointer (row id preserved, so index entries stay valid) — Access's own overflow mechanism, verified
        // against ACE.
        if (TryRewriteRowInPlace(id.Page, id.Row, record, rewrite: rewrite)) return;
        Relocate(format, id, record);
    }

    /// <summary>The full inline bytes of the row at <paramref name="id"/>, following an overflow-forward
    /// pointer to the row's real location if the slot has been relocated — with <paramref name="toWrite"/>, locking the
    /// page it was moved to before it is read (<see cref="DataPage.ResolveRelocation"/>).</summary>
    private byte[] ReadRowBytes(RowId id, bool toWrite = false)
    {
        JetFormatBase format = _channel.Format;
        PageBuffer page = _channel.ReadPageShared(id.Page);
        if (!DataPage.TryReadRow(page, format, id.Row, out DataPage.RowSlot slot, out ReadOnlySpan<byte> bytes))
            throw new InvalidDataException($"Row {id.Page}:{id.Row} does not exist.");
        if (!slot.HasOverflow) return bytes.ToArray();

        return DataPage.ResolveRelocation(_channel, _table.DefinitionPage, slot, bytes, toWrite).Bytes.ToArray();
    }

    /// <summary>
    /// Reclaims the LVAL pages of a replaced/deleted long value. A <b>chained</b> value owns dedicated pages
    /// (one chunk per page): each is freed to the global map and cleared from the column's owned/free maps.
    /// Inline (0x80) values have no pages; a single-page (0x40) value shares its page, which goes back only with
    /// the last value on it (<see cref="ReleasePackedValue"/>).
    /// </summary>
    /// <remarks>
    /// Measured against ACE: a chained value's pages are set in the global free map when the session looks at the
    /// global maps with no other user connected (<see cref="PageAllocator.Look"/>), whether an UPDATE replaced the
    /// value or a DELETE removed its row — as the statement ends, when it is one on its own; a packed value's page an
    /// UPDATE or a DELETE empties is held until close (<paramref name="releaseAtClose"/>, see
    /// <see cref="PageAllocator.Release"/>).
    /// A chained value is given back under this user's exclusive lock on its first page, for
    /// <paramref name="purpose"/> (<see cref="ConnectionLocks.LockPage"/>).
    /// </remarks>
    private void FreeLongValue(ColumnDef column, byte[] descriptor, bool releaseAtClose, JetLockPurpose purpose)
    {
        // The descriptor comes off the row's variable chunk, so its width is whatever the offset table said, and
        // it is read — and checked — exactly as LongValueStore reads it: a short chunk would otherwise index past
        // the end and escape Delete/Update as IndexOutOfRangeException.
        (_, LongValueStore.StorageKind storage, int valueRow, int valuePage, _) = LongValueStore.Read(descriptor, _channel.Format);
        // An inline value keeps its payload in the row, so there is nothing to give back.
        if (storage == LongValueStore.StorageKind.Inline) return;

        TableDefinition definition = LongValueMaps;
        definition.LongValueOwnedMaps.TryGetValue(column.ColumnId, out (int Row, int Page) owned);
        definition.LongValueFreeMaps.TryGetValue(column.ColumnId, out (int Row, int Page) free);

        // A single-page value shares its page with other values, so the page goes back only once the last of
        // them is gone — until then just its own row is retired.
        // An UPDATE on its own that has given pages back since it last looked at the global maps looks before it frees
        // the next value it replaces — a packed value's here, a chain's once its pages are read and its map's page
        // locked — as ACE's does (measured, locking.md §5.6). A DELETE looks only as it ends.
        bool look = purpose == JetLockPurpose.LongValueReplace;
        if (storage == LongValueStore.StorageKind.SinglePage)
        {
            if (look) _channel.LookForGivenBack();
            ReleasePackedValue(column, valuePage, valueRow, owned, free, releaseAtClose);
            return;
        }
        // The chain's first page is locked exclusively before the chain is read and given back, as ACE's writer locks it
        // (measured): another user reading the value refuses an UPDATE with 3202, and a DELETE goes ahead without it and
        // leaves the chain where it is — still allocated, still the column's — as ACE's does (locking.md §6.5).
        if (!_channel.Locks.LockPage(valuePage, purpose, out _)) return;
        try
        {
            var reader = new LongValueStore(_channel);
            _ = reader.ResolveWithPages(descriptor, out IReadOnlyList<int> pages);
            foreach (int page in pages) _usageMaps.CatchUpWith(owned, page);
            // The map's page is locked before the map is read: its bits are what the free changes.
            _channel.LockForUpdate(owned.Page);
            if (look) _channel.LookForGivenBack();
            var maps = new UsageMap(_channel, _table);
            maps.CheckMap(owned.Row, owned.Page);
            if (free.Page != 0) maps.CheckMap(free.Row, free.Page); // validate both mutation targets before the first free
            ReadOnlySpan<byte> ownedPages = maps.ReadRecordAt(owned.Row, owned.Page);
            foreach (int page in pages)
                if (UsageMap.Marks(_channel, ownedPages, page) != true)
                    throw new InvalidDataException(
                        $"Long-value page {page} is not present in column '{column.Name}'s owned-pages map.");

            // Validation above completes before the first free-map or page mutation, so a malformed chain cannot
            // partially free. The writes themselves are atomic under the caller's transaction (the engine opens
            // one per statement); a direct Core caller without one gets no more than any other multi-page write.
            // Given to the free map when the session looks at the global maps (PageAllocator.Look): as a statement on
            // its own ends, after the definition page it counts on, with nobody else connected and page 1 had — and
            // otherwise at its next look that is granted, or put in the released map by its close (measured,
            // page-05 §9.1).
            foreach (int page in pages) ReleaseLongValuePage(page, owned, free, atLook: true);
        }
        finally
        {
            // The chain is let go here: outside a statement the lock was this write's alone, and inside one it waits
            // with those the statement has let go (ConnectionLocks.UnlockPage).
            _channel.Locks.UnlockPage(valuePage, exclusive: true);
        }
    }

    /// <summary>Gives a long-value page back — held until close, or with <paramref name="atLook"/> until the session's
    /// next look at the global maps (<see cref="PageAllocator.Release"/>) — and clears it from the column's owned map
    /// and, where the column has one, its free map.</summary>
    private void ReleaseLongValuePage(int page, (int Row, int Page) owned, (int Row, int Page) free, bool atLook)
    {
        _channel.Allocator.Release(page, atLook: atLook);
        _usageMaps.SetBit(owned.Row, owned.Page, page, set: false);
        if (free.Page != 0) _usageMaps.SetBit(free.Row, free.Page, page, set: false);
    }

    /// <summary>
    /// Retires one value from a shared (single-page form) long-value page: its row becomes a <b>0-length
    /// deleted+overflow tombstone</b> and the page is re-laid, the surviving records packing from the page end
    /// in slot order so the freed space is reclaimed. When nothing live is left the page is given back — its
    /// type set to <see cref="PageType.ReleasedDataPage"/>, its bit cleared from the column's owned
    /// and free maps, and the page returned to the global allocator — unless the column has no free-pages map,
    /// where the released page stays owned and allocated.
    /// </summary>
    /// <remarks>
    /// Measured against ACE, deleting 4 of 12 rows whose 400-character memos shared one page, then all 12:
    /// <code>
    /// start   0x01 n=5 free=72   [3296,2496,1696,896,96]
    /// 4 gone  0x01 n=5 free=3272 [4096DO,4096DO,4096DO,4096DO,3296]   the survivor slid to the top
    /// all     0x09 n=5 free=4072 [4096DO x5]
    /// </code>
    /// This is one of the two routes to page type <c>0x09</c>; the other is an ordinary data page emptied by
    /// DELETE (see <see cref="Delete"/>). Chained values take neither: they own their pages outright and are
    /// freed below, leaving them at <c>0x01</c>, which is why no experiment that used a memo large enough to
    /// chain ever produced one.
    /// </remarks>
    private void ReleasePackedValue(ColumnDef column, int pageNumber, int row,
        (int Row, int Page) owned, (int Row, int Page) free, bool releaseAtClose)
    {
        JetFormatBase format = _channel.Format;
        if (pageNumber <= 0 || pageNumber >= _channel.PageCount)
            throw new InvalidDataException($"Long-value page pointer {pageNumber} is outside the file.");

        // Locked before it is read: the page is changed from what it holds, which another user's value packed onto
        // it, or freed from it, may have changed.
        _channel.LockForUpdate(pageNumber);
        byte[] page = _channel.ReadPage(pageNumber).Span.ToArray();
        var holder = new DataPage();
        holder.Read(new PageBuffer(page, pageNumber), format);
        if (!holder.IsLongValuePage)
            throw new InvalidDataException($"Long-value pointer {pageNumber}:{row} targets a non-LVAL data page.");
        if (row < 0 || row >= holder.RowCount)
            throw new InvalidDataException(
                $"Long-value row pointer {pageNumber}:{row} is outside the page's 0..{holder.RowCount - 1} range.");
        if (holder.Rows[row].IsDeleted) return;   // already retired; freeing twice must not double-count

        // Every dead row — this one, and any already retired — becomes a 0-length deleted + overflow tombstone, as
        // ACE writes it.
        var records = new ReadOnlyMemory<byte>[holder.RowCount];
        var flags = new RowSlotFlags[holder.RowCount];
        for (int i = 0; i < holder.RowCount; i++)
        {
            bool dead = i == row || holder.Rows[i].IsDeleted;
            records[i] = dead ? default : page.AsSpan(holder.Rows[i].Offset, holder.Rows[i].Length).ToArray();
            flags[i] = dead ? RowSlotFlags.Deleted | RowSlotFlags.Overflow : DataPage.Flags(holder.Rows[i]);
        }
        DataPage.LayRows(page, format, records, flags); // shrinking, so it always fits

        bool emptied = records.All(r => r.Length == 0);
        if (emptied) DataPage.MarkReleased(page);
        _channel.WritePage(pageNumber, page);

        // A page that survives has room again, so it goes back into the column's free-pages map — the same
        // map TryAppend consults when looking for somewhere to pack the next small value. A column with no
        // free-pages map packs nothing, so there it simply stays owned.
        if (!emptied)
        {
            if (free.Page == 0) return;
            // The map's page is locked whether or not the bit then changes: ACE's UPDATE and DELETE lock it after the
            // value's page, and leave it unwritten where the page was in the map already (measured, locking.md §7.2).
            _channel.LockForUpdate(free.Page);
            _usageMaps.SetBit(free.Row, free.Page, pageNumber, set: true);
            return;
        }

        // Without a free-pages map even an emptied page is kept: ACE marks it released but leaves it in the owned
        // map and allocated in the global one, and the column's next value takes a fresh page all the same
        // (measured). A chained value's pages are freed as usual — ACE does that for such a column too.
        if (free.Page == 0) return;
        _usageMaps.CatchUpWith(owned, pageNumber);
        ReleaseLongValuePage(pageNumber, owned, free, atLook: !releaseAtClose);
    }

    /// <summary>Rejects the insert if a primary-key or WITH DISALLOW NULL index would get a Null in any of its
    /// columns — ACE refuses it on every write, not only when the index is built (verified).</summary>
    private void EnforceNonNullKeys(object?[] values, HashSet<int>? changedColumns = null)
    {
        foreach (IndexDef index in _table.Indexes.Where(i => (i.IsPrimaryKey || i.Required) && i.RootPage > 0))
        {
            if (changedColumns is not null && !IndexTree.HoldsAny(index, changedColumns)) continue;
            if (IndexTree.NullKeyColumn(index, values) is { } nullColumn)
            {
                // An update's refusal keeps the key moves it counted (see Table.UpdateRow).
                if (changedColumns is not null) _channel.AcceptCounters();
                throw new InvalidOperationException(
                    $"Index or primary key cannot contain a Null value: column '{nullColumn.Name}' of "
                    + $"'{_table.Name}' is Null, and index '{index.Name}' does not allow it.");
            }
        }
    }

    /// <summary>Rejects the row if <paramref name="index"/>, a UNIQUE or PRIMARY index, holds its key under another
    /// row — one other than <paramref name="excludePointer"/>, an updated row's own. A row with a null in any of the
    /// index's columns is let through — Jet treats nulls as distinct, so a unique index allows multiple nulls
    /// (verified vs ACE). An inserted row's refusal counts the keys it had <paramref name="gained"/> the indexes ahead
    /// (<see cref="CountKeysGained"/>).</summary>
    /// <remarks>Asked as the row's entry is about to go into the index, of the index as the file has it under the
    /// write's locks (<see cref="IndexTree.KeyExists"/>): an inserted row's, and an updated row's before its entry
    /// moves (<see cref="Table.Update(RowId, object?[], IReadOnlySet{int}, IReadOnlyCollection{int}?, Action{object?[]}?, Func{object?[], LogicalIndexDef, string?}?)"/>).</remarks>
    internal void EnforceUnique(IndexTree writer, IndexDef index, object?[] values, int? excludePointer, HashSet<int>? gained)
    {
        if (!index.IsUnique || IndexTree.HasNullKey(index, values) || !writer.KeyExists(index, values, excludePointer, toWrite: true)) return;
        if (gained is not null) CountKeysGained(gained);
        throw new ConstraintViolationException(
            $"Cannot {(excludePointer is null ? "insert into" : "update")} '{_table.Name}': a row with the same {(index.IsPrimaryKey ? "primary key" : "unique key")} " +
            $"already exists (index '{index.Name}').",
            index.Name,
            index.IsPrimaryKey);
    }

    /// <summary>Runs <paramref name="reference"/>, the caller's check of a row's reference, for each relationship of
    /// the table whose key is stored in <paramref name="index"/> — the logical indexes over it that are a
    /// relationship's outgoing end — as the row's key is about to go into that index, where ACE looks the parent up
    /// (<see cref="PageChannel.CheckReference"/>; measured, locking.md §6.4). A refusal is thrown with the caller's
    /// text, an inserted row's once the keys it had <paramref name="gained"/> the indexes ahead are counted
    /// (<see cref="CountKeysGained"/>).</summary>
    internal void CheckReferences(IndexDef index, object?[] values, Func<object?[], LogicalIndexDef, string?> reference,
        HashSet<int>? gained)
    {
        foreach (LogicalIndexDef relationship in _table.LogicalIndexes)
        {
            if (relationship.RealIndexOrdinal != index.RealIndexOrdinal
                || relationship.ForeignKeyType is not (ForeignKeyType.Outgoing or ForeignKeyType.OutgoingNoIndex))
                continue;
            if (_channel.CheckReference(reference, values, relationship) is not { } refusal) continue;
            if (gained is not null) CountKeysGained(gained);
            throw new InvalidOperationException(refusal);
        }
    }

    /// <summary>Gives the new row's key to every index B-tree (deduped by root page, since relationship indexes share
    /// a real index's data), in the table's index order, so indexed lookups — and Access — find it. At each index, as
    /// ACE does there (measured): the row's reference through a relationship of that index is checked
    /// (<see cref="CheckReferences"/>), a unique index is asked whether it holds the key
    /// (<see cref="EnforceUnique"/>), and the entry is added. Returns the root pages of the indexes the row brought a
    /// key they did not hold — the ones whose unique-entry count advances (verified vs ACE: a key equal to one already
    /// in the index, collation included, adds nothing; a key whose last row was deleted counts again; a Null key counts
    /// like any other, except in an IGNORE NULL index, which does not hold a key whose every column is Null; a unique
    /// index may hold a key with a
    /// Null in it more than once, and a repeat adds nothing). A row refused at an index has counted the keys it gave
    /// the indexes ahead of it (measured: a missing parent counts the primary key ahead of the relationship's index; a
    /// duplicate key counts nothing ahead of the primary key it fails at).</summary>
    private HashSet<int> UpdateIndexes(object?[] values, RowId rowId, Func<object?[], LogicalIndexDef, string?>? reference)
    {
        var writer = new IndexTree(_channel, _table);
        var gained = new HashSet<int>();
        foreach (IndexDef index in _table.RealIndexes)
        {
            if (reference is not null) CheckReferences(index, values, reference, gained);
            bool nullKey = IndexTree.HasNullKey(index, values);
            // WITH IGNORE NULL: a row whose every indexed column is null is not added to this index.
            if (IndexTree.LeavesOut(index, values)) continue;
            EnforceUnique(writer, index, values, excludePointer: null, gained);
            writer.AddEntry(index, values, rowId);
            // A unique key without a Null is new once it is not refused. Any other is looked for once the entry is in,
            // on the pages the write locked and read: an index "already has" a key only through another row.
            if (index.IsUnique && !nullKey || !writer.KeyExists(index, values, rowId.Packed)) gained.Add(index.RootPage);
        }
        return gained;
    }

    /// <summary>Rejects a record ACE would refuse to store, before any page is touched. Without this
    /// <see cref="FindPageWithRoom"/> finds nothing with room, allocates a fresh page that cannot hold it
    /// either, and the offset arithmetic then throws an ArgumentOutOfRangeException that says nothing about
    /// the cause — and for the 4061..4080 band it would not even throw, writing a row ACE cannot read back.
    /// See <see cref="JetFormatBase.MaxRecordSize"/>.</summary>
    private static void EnsureRecordFits(JetFormatBase format, byte[] record)
    {
        if (record.Length > format.MaxRecordSize)
            throw new InvalidOperationException(
                $"Record is too large: {record.Length} bytes, and a record holds at most {format.MaxRecordSize} "
                + "bytes excluding long values. Move the large columns to Memo/OLE, which live on their own pages.");
    }

    /// <summary>Finds a data page with room for a row of the needed size, growing the table if none has.</summary>
    /// <remarks>
    /// Consults the <i>free</i>-pages map, not the owned-pages map. The two agree only while a table is
    /// small: once a page fills, Access clears its free bit (see <see cref="AllocateDataPage"/>), so the free
    /// map is normally just the page currently being appended to. Scanning the owned map instead would read
    /// every already-full page from disk on every insert — O(pages) per row, i.e. quadratic over a bulk load.
    /// <para>The map is asked again for each page after the first: clearing a page's bit reads the map under its lock,
    /// and ACE goes on from the map as read (measured).</para>
    /// </remarks>
    private (int PageNumber, byte[] Page) FindPageWithRoom(JetFormatBase format, int needed)
    {
        var maps = new UsageMap(_channel, _table);
        int pageNumber = 0;
        while ((pageNumber = maps.FreeDataPages().FirstOrDefault(page => page > pageNumber)) != 0)
        {
            byte[] page = _channel.ReadPageShared(pageNumber).Span.ToArray();
            int freeSpace = DataPage.ReadFreeSpace(page, format);
            // Space is not the only limit: an index addresses a row by a one-byte slot number, so a page that
            // already holds MaxRowsPerPage rows has no addressable slot left however much room it has. Narrow rows
            // hit this long before they fill the page.
            int rowCount = DataPage.ReadRowCount(page, format);
            // A page with room that another user holds is passed over at once, its bit left set, and the row goes to
            // the next one or to a page appended, as ACE's INSERT and its UPDATE moving a row do (measured).
            if (freeSpace >= needed && rowCount < format.MaxRowsPerPage)
            {
                if (!_channel.LockForUpdate(pageNumber, purpose: JetLockPurpose.RowPlacement)) continue;
                // The row goes onto the page as read under the lock: another user may have put rows on it since this
                // connection read it, and may have filled it — or emptied it and given it back, which leaves it all its
                // room and no place in the table (measured: ACE passes such a page over too).
                page = _channel.ReadPageShared(pageNumber).Span.ToArray();
                if (PageHeader.ReadType(page) == PageType.DataPage
                    && DataPage.ReadFreeSpace(page, format) >= needed && DataPage.ReadRowCount(page, format) < format.MaxRowsPerPage)
                {
                    // The connection's scans go by the owned-pages map: behind, it would leave the row out of them until the
                    // poll, as ACE's do (measured, locking.md §9.3). A connection always finds its own rows, by the
                    // owner's choice.
                    _usageMaps.CatchUpWith(_usageMaps.Pointer(format.TdefOwnedPagesOffset), pageNumber);
                    return (pageNumber, page);
                }
            }
            // Access clears a page from the free-pages map when an insert finds it too full and moves on, so only
            // the page being appended to stays marked free (page-05).
            UpdateUsageBit(format.TdefFreePagesOffset, pageNumber, set: false);
        }

        return AllocateDataPage(format, needed);
    }

    /// <summary>
    /// Grows the table by one data page — like Access does for the first insert into a fresh
    /// (data-page-less) table: takes a page from the global free-pages map, initialises it as an
    /// empty data page owned by this table, and records it in the table's owned-pages usage map, and in its
    /// free-pages map when the <paramref name="needed"/> bytes it is taken for leave room for as many again.
    /// </summary>
    private (int PageNumber, byte[] Page) AllocateDataPage(JetFormatBase format, int needed)
    {
        // Only reached when no page in the free map had room, and FindPageWithRoom has cleared each of those, so
        // the new page is the only one that can be marked free. (Verified against an ACE sequential fill: only the
        // last of six equally-full pages stays in the free map.)
        int pageNumber = _channel.Allocator.Allocate(_usageMaps.Pointer(format.TdefOwnedPagesOffset));

        byte[] page = DataPage.NewPage(format, (uint)_table.DefinitionPage);
        _channel.WritePage(pageNumber, page);

        UpdateUsageBit(format.TdefOwnedPagesOffset, pageNumber, set: true);
        // ACE marks the new tail free only if a second record as large would still fit once this one is on it
        // (verified: a first row of 2019 bytes, 2061 left, puts the page in the map; one of 2059, 2021 left, does not).
        if (DataPage.ReadFreeSpace(page, format) - needed >= needed)
            UpdateUsageBit(format.TdefFreePagesOffset, pageNumber, set: true);

        return (pageNumber, page);
    }

    /// <summary>Sets or clears the bit for <paramref name="targetPage"/> in the inline usage map
    /// referenced by the TDEF pointer at <paramref name="tdefPointerOffset"/> (row byte + 3-byte page).</summary>
    private void UpdateUsageBit(int tdefPointerOffset, int targetPage, bool set)
    {
        (int row, int page) = _usageMaps.Pointer(tdefPointerOffset);
        _usageMaps.SetBit(row, page, targetPage, set);
    }


    /// <summary>
    /// The row as it is <b>stored</b>: a copy of the logical values in which every memo/OLE value too large to
    /// inline has become the descriptor naming its pages.
    /// </summary>
    /// <remarks>
    /// Access stores a memo/OLE value <b>inline</b> only up to 64 bytes; a larger one goes on an LVAL page.
    /// Inlining it works for LibRed's own reader but Access rejects it (e.g. it opens the database yet fails to
    /// run a view whose subquery Expression is inlined). Short values, and descriptors other callers have
    /// already built, are left as they are.
    /// <para>
    /// The copy is the point. A row has two representations — the values a caller holds, and the descriptors
    /// the record carries — and they are indistinguishable at the type level, since both live in an
    /// <c>object?[]</c>. Materialising in place made the caller's array silently change meaning halfway
    /// through a write, and everything that then read it got the wrong one: a delete keyed an index off a
    /// <c>byte[]</c> descriptor, an update moved an index entry using a descriptor as a key, a caller was left
    /// holding pages that had been freed. Two arrays makes the distinction one the code can state.</para>
    /// </remarks>
    private object?[] ToStorageValues(object?[] values, Action<object?[]>? versions)
    {
        object?[] storage = (object?[])values.Clone();
        MaterializeLongValues(storage, versions: versions is null ? null : () => versions(values));
        return storage;
    }

    /// <inheritdoc cref="ToStorageValues"/>
    /// <param name="values">The row, its long values replaced by their descriptors as they are written.</param>
    /// <param name="replacingChains">For an UPDATE, the columns whose old value is chained. Before anything is
    /// written ACE takes a long-value page for each whose new value does not chain — null, inline or single-page —
    /// and writes nothing to it (measured); those pages are returned for the caller to free with the old chains.</param>
    /// <param name="versions">Records the versions of the row's append-only memos, which ACE writes after the row's
    /// chained values and before its single-page ones (measured).</param>
    private List<int> MaterializeLongValues(object?[] values, IReadOnlyCollection<int>? replacingChains = null, Action? versions = null)
    {
        var unwritten = new List<int>();
        int maxSinglePage = _channel.Format.LongValueMaxSinglePage;
        foreach (int column in replacingChains ?? [])
            if (!Chains(values[column])) unwritten.Add(_channel.Allocator.Allocate(materialize: false));

        // ACE writes a row's chained values first and its single-page values after, each in column order
        // (measured), so a single-page value in an earlier column takes the page after the chains, not before.
        LongValueStore? writer = null;
        foreach (bool chained in new[] { true, false })
        {
            if (!chained) versions?.Invoke();
            foreach (ColumnDef column in _table.Columns)
                if (column.Type is JetDataType.Memo or JetDataType.Ole && Chains(values[column.Index]) == chained)
                    values[column.Index] = MaterializeLongValue(column, values[column.Index], ref writer, ownLater: true);
        }
        return unwritten;

        // The storage form follows the uncompressed length, as MaterializeLongValue decides it.
        bool Chains(object? value) => value switch
        {
            string s => Encoding.Unicode.GetByteCount(s) > maxSinglePage,
            byte[] b => b.Length > maxSinglePage,
            _ => false,
        };
    }

    /// <summary>The storage form of one Memo/OLE value: a value over 64 bytes, or a shorter one with
    /// <paramref name="spill"/> (SpillLongValue), is written to an LVAL page and becomes its
    /// <see cref="LongValueStore.DescriptorValue"/>; anything else — a short value, null, a descriptor already built —
    /// comes back as it was, for the row codec to inline. For a caller re-laying a single column.</summary>
    internal object? MaterializeLongValue(ColumnDef column, object? value, bool spill = false)
    {
        LongValueStore? writer = null;
        return MaterializeLongValue(column, value, ref writer, spill);
    }

    // spill: put a value short enough to inline on a page all the same, one the row has no room for (SpillLongValue).
    // ownLater: a chain's pages go into the column's maps once the row is written (OwnChains).
    private object? MaterializeLongValue(ColumnDef column, object? value, ref LongValueStore? writer, bool spill = false,
        bool ownLater = false)
    {
        byte[]? payload = value switch
        {
            string s => JetTypeCodec.EncodeUtf16(s),  // memo: UTF-16LE
            byte[] b => b,                             // OLE: raw bytes
            _ => null,                                 // null, or an already-built LongValueStore.DescriptorValue
        };
        JetFormatBase format = _channel.Format;
        if (payload is null || payload.Length <= format.LongValueMaxInline && !spill) return value;

        // Compress before storing, but AFTER the inline test above and using the uncompressed length for
        // the single-page test below: ACE decides the storage form on the uncompressed size and applies
        // compression to whatever form results, never to a chained value (LongTextStorageAccessTests).
        // ACE places a compressed value by its uncompressed bytes and leaves them behind (LongValueStore.TryAppend).
        byte[]? uncompressed = null;
        if (payload.Length <= format.LongValueMaxSinglePage
            && value is string text
            && Types.JetTypeCodec.TryCompressText(column, text) is { } compressed)
            (uncompressed, payload) = (payload, compressed);

        writer ??= new LongValueStore(_channel);
        TableDefinition definition = LongValueMaps;
        definition.LongValueOwnedMaps.TryGetValue(column.ColumnId, out (int Row, int Page) owned);
        definition.LongValueFreeMaps.TryGetValue(column.ColumnId, out (int Row, int Page) free);
        return new LongValueStore.DescriptorValue(StoreLongValue(writer, payload, owned, free, uncompressed, ownLater));
    }

    /// <summary>Moves the first memo/OLE value the record still carries inline, in column order, onto a page, for a
    /// record too large to store: ACE does the same, one value at a time, until the record fits or none is left to
    /// move, and never moves an empty one (measured, long-values.md). An UPDATE moves none: ACE refuses the grown row
    /// instead. False when none is left.</summary>
    private bool SpillLongValue(object?[] storage)
    {
        foreach (ColumnDef column in _table.Columns)
            if (column.Type is JetDataType.Memo or JetDataType.Ole && storage[column.Index] is string { Length: > 0 } or byte[] { Length: > 0 })
            {
                storage[column.Index] = MaterializeLongValue(column, storage[column.Index], spill: true);
                return true;
            }
        return false;
    }

    // A page is dropped from the free-pages map once it cannot hold a 256-byte value and its row-directory entry
    // (verified vs ACE, memo and OLE alike: a page left with 257 bytes free leaves the map, one with 258 stays).
    // Not the smallest long value a page could still take — anything over the inline limit is one — but ACE's
    // own cut-off, below which it stops offering the page.
    private const int MinLvalValue = 256;

    /// <summary>Rejects a caller-supplied value for a calculated column, as ACE does — it refuses both an
    /// INSERT naming one and an UPDATE setting one, with <i>"Cannot update 'x'; field not updateable."</i>
    /// Refusing beats ignoring: a caller who passes a value expects it stored, and quietly computing
    /// something else instead is the harder bug to find.
    /// <para>On INSERT the test is a value in the slot, because nothing else would put one there. On UPDATE
    /// it has to be <paramref name="changedColumns"/> — callers hand back the whole row they just read, so
    /// the slot legitimately still holds the cached value and its presence means nothing.</para></summary>
    private void RejectExplicitCalculatedValues(object?[] values, HashSet<int>? changedColumns)
    {
        foreach (ColumnDef column in _table.Columns)
        {
            // A write-once column takes its value on INSERT and refuses it on UPDATE, as ACE does (verified).
            if (column.IsWriteOnce && changedColumns?.Contains(column.Index) == true)
                throw new InvalidOperationException(
                    $"Cannot update '{column.Name}'; field not updateable. It is a write-once column, set only when "
                    + "its row is inserted.");
            if (!column.IsCalculated) continue;
            bool written = changedColumns is null
                ? values[column.Index] is not null
                : changedColumns.Contains(column.Index);
            if (written)
                throw new InvalidOperationException(
                    $"Cannot update '{column.Name}'; field not updateable. It is a calculated column, so its "
                    + "value comes from its expression and cannot be supplied.");
        }
    }

    /// <summary>A Byte written to a row takes the whole number's low byte, rounded half to even first, rather than
    /// refusing one past its range (verified vs ACE, for numbers, text and a Boolean alike: 256 stores 0, -1 and True
    /// 255, 300 44 and 255.5 0). Done to the row's values before anything is encoded, so the row and every index key
    /// carry the same byte — and only on a write: a seek for 300 finds nothing, not the 44 a write of 300 stores.
    /// <para>A Null written to a Yes/No column is the False its row stores, here for the same reason: a required
    /// column, every index — unique, DISALLOW NULL or IGNORE NULL — and a CHECK all see False, never a Null
    /// (verified vs ACE: a second Null is a duplicate key, and <c>CHECK (F IS NULL)</c> refuses it).</para></summary>
    private void WrapBytes(object?[] values)
    {
        foreach (ColumnDef column in _table.Columns)
            if (column.Type == JetDataType.Byte && values[column.Index] is { } value and not byte)
                values[column.Index] = Types.JetTypeCodec.LowByte(Types.JetTypeCodec.NumberFromText(JetDataType.Byte, value));
        NullFlagsAsFalse(_table, values);
    }

    /// <summary>A Null written to a Yes/No column (<see cref="ColumnDef.IsBitFlag"/>) as the False its row stores — see
    /// <see cref="WrapBytes"/>. An UPDATE applies it before its own rules too, so they see the False.</summary>
    internal static void NullFlagsAsFalse(TableDefinition table, object?[] values)
    {
        foreach (ColumnDef column in table.Columns)
            if (column.IsBitFlag && values[column.Index] is null or DBNull)
                values[column.Index] = false;
    }

    /// <summary>Writes an oversized calculated result to an LVAL page and returns its in-row descriptor.
    /// Handed to <see cref="RowCodec"/>, which derives the value and so is the only place that knows how
    /// big it turned out; the pages and their usage maps stay this class's business.</summary>
    private byte[] SpillCalculated(ColumnDef column, byte[] envelope)
        => StorePackedLongValue(column.ColumnId, envelope).Bytes;

    /// <summary>Stores <paramref name="payload"/> for long-value column <paramref name="columnId"/> and returns
    /// the in-row descriptor: inline up to 64 bytes, as any long value is, else on an LVAL page — packing onto a
    /// free page as usual. The MSysObjects <c>LvProp</c> property blob takes the same rule (verified: ACE inlines
    /// a 63-byte blob and puts a 65-byte one on a page). Call before <see cref="Insert(object?[], bool)"/> and put
    /// the descriptor in the row's slot for the column.</summary>
    public LongValueStore.DescriptorValue StorePackedLongValue(int columnId, byte[] payload)
    {
        JetFormatBase format = _channel.Format;
        if (payload.Length <= format.LongValueMaxInline)
            return new LongValueStore.DescriptorValue(Types.JetTypeCodec.EncodeInlineLongValue(payload, format));

        TableDefinition definition = ReadDefinition();
        definition.LongValueOwnedMaps.TryGetValue(columnId, out (int Row, int Page) owned);
        definition.LongValueFreeMaps.TryGetValue(columnId, out (int Row, int Page) free);
        return new LongValueStore.DescriptorValue(StoreLongValue(new LongValueStore(_channel), payload, owned, free));
    }

    /// <summary>
    /// Writes one long value to LVAL page(s) and returns its in-row descriptor, maintaining the column's
    /// §3.3.2 usage maps. A value up to one page is <b>packed</b> onto an existing free page (a page in the
    /// free-pages map with room), the way Access shares a page across many small values; only when none has
    /// room is a fresh page allocated (owned + free). A value larger than one page is chained across
    /// dedicated pages.
    /// <para>A column with an owned-pages map and <b>no free-pages map</b> (a free pointer to page 0) never shares
    /// a page: each value takes a fresh one, recorded in the owned map alone. Access writes <c>MSysNameMap.NameMap</c>
    /// and <c>MSysAccessXML.LValue</c> that way, and packs nothing into them — measured across every such file,
    /// one LVAL page per stored value.</para>
    /// </summary>
    private byte[] StoreLongValue(LongValueStore writer, byte[] payload, (int Row, int Page) owned, (int Row, int Page) free,
        byte[]? uncompressed = null, bool ownLater = false)
    {
        if (owned.Page == 0)
            throw new InvalidDataException("Long-value column has no owned-pages usage-map pointer.");
        var maps = new UsageMap(_channel, _table);
        maps.CheckMap(owned.Row, owned.Page); // validate both map targets before allocating or writing LVAL pages
        IReadOnlyList<int> freePages = free.Page == 0 ? [] : [.. maps.PagesInMap(free.Row, free.Page)];

        JetFormatBase format = _channel.Format;
        if (payload.Length > format.LongValueMaxSinglePage)
        {
            (byte[] Descriptor, IReadOnlyList<int> OwnedPages, int FreePage) chained = writer.Write(payload);
            _chains.Add((owned, free, chained.OwnedPages, chained.FreePage));
            if (!ownLater) OwnChains();
            return chained.Descriptor;
        }

        // Pack onto a free page that has room for the value plus its directory entry. Every page the free map offers has
        // room for a MinLvalValue-byte value, so one no larger takes the first; a larger one is offered only the map's last
        // page, and takes a fresh page when that has no room, though an earlier page has (measured: beside 2,278 and 478
        // bytes free, a 256-byte value goes to the first, 258 to 400 bytes to the last, 600 to a new page).
        if (free.Page != 0)
            foreach (int page in (uncompressed ?? payload).Length <= MinLvalValue ? freePages : freePages.TakeLast(1))
                if (writer.TryAppend(page, payload, uncompressed) is (int row, int remaining))
                {
                    if (remaining < MinLvalValue + format.DataRowDirectoryEntrySize)
                        _usageMaps.SetBit(free.Row, free.Page, page, set: false); // now full
                    return LongValueStore.Descriptor(format, payload.Length, LongValueStore.StorageKind.SinglePage, page, row);
                }

        // No free page had room: a fresh page (owned, and free — it still has spare room).
        int newPage = writer.WriteNewPage(payload, uncompressed);
        _usageMaps.SetBit(owned.Row, owned.Page, newPage, set: true);
        if (free.Page != 0)
            _usageMaps.SetBit(free.Row, free.Page, newPage, set: true);
        return LongValueStore.Descriptor(format, payload.Length, LongValueStore.StorageKind.SinglePage, newPage);
    }

    // The chains written whose pages are still to go into their column's maps (OwnChains).
    private readonly List<((int Row, int Page) Owned, (int Row, int Page) Free, IReadOnlyList<int> Pages, int FreePage)> _chains = [];

    /// <summary>Puts the pages of the chains written into their column's owned-pages map, and a chain's last page with
    /// room left into its free-pages map: once the row naming them is written — an inserted row's index entries too —
    /// as ACE's <c>INSERT</c> and <c>UPDATE</c> lock and change the column's map page after the row's (measured,
    /// locking.md §7.1, §7.2). A value on a single page takes its map before the row.</summary>
    private void OwnChains()
    {
        foreach (((int Row, int Page) owned, (int Row, int Page) free, IReadOnlyList<int> pages, int freePage) in _chains)
        {
            foreach (int page in pages) _usageMaps.SetBit(owned.Row, owned.Page, page, set: true);
            if (freePage != 0 && free.Page != 0) _usageMaps.SetBit(free.Row, free.Page, freePage, set: true);
        }
        _chains.Clear();
    }

    /// <summary>
    /// The table's definition, read once and kept — for the <b>long-value map pointers</b> only, which are what
    /// every caller of this wants and which no row write can move.
    /// </summary>
    /// <remarks>
    /// Freeing or storing a long value writes the map holder page and the global map;
    /// <see cref="UsageMap"/> never writes the definition page, and an inline-to-reference conversion
    /// rewrites the record inside the same map row. So the §3.3.2 pointers are fixed for the life of this
    /// inserter, where the row count and AutoNumber high-water on the same page are not — read those from the
    /// page, never from here.
    /// </remarks>
    private TableDefinition LongValueMaps => _longValueMaps ??= ReadDefinition();

    private TableDefinition? _longValueMaps;

    private TableDefinition ReadDefinition()
    {
        var definition = new TableDefinition();
        definition.Read(_channel, _table.DefinitionPage);
        return definition;
    }

    /// <summary>
    /// Fills each AutoNumber column the caller left null with the next id — the TDEF high-water value
    /// (`0x14`) plus the increment — matching how Jet assigns AutoNumbers. A value the caller supplied
    /// explicitly is left untouched (Jet allows it, and <see cref="UpdateTdefCounters"/> then bumps
    /// the high-water to it). Access permits only one AutoNumber column per table, but any number are
    /// handled here for safety. Returns a per-value flag array marking the ids this call generated
    /// (null when it generated none), which <see cref="UpdateTdefCounters"/> uses to tell a generated
    /// id from a caller-supplied one.
    /// </summary>
    private bool[]? AssignAutoNumbers(JetFormatBase format, object?[] values, ReadOnlySpan<byte> tdef)
    {
        // The counter is four bytes. A fixed column of another width carrying the AutoNumber flag — a damaged
        // descriptor — cannot hold it: ACE draws the id all the same and then refuses the row, explicit value or not
        // (measured on Integer, Currency and Date/Time columns; Single and Long, four bytes, take theirs). A random
        // AutoNumber's row does not take the id drawn, so it is left as it was.
        static bool CannotHoldTheCounter(ColumnDef column) =>
            column.IsFixedLength && column.Type != JetDataType.Boolean && column.Length != sizeof(int)
            && !column.IsRandomAutoNumber;

        int highWater = TableDefinition.ReadLastAutoNumber(tdef, format);
        bool needed = false;
        foreach (ColumnDef column in _table.Columns)
        {
            if (!column.IsAutoNumber) continue;
            if (values[column.Index] is null or DBNull || CannotHoldTheCounter(column)) needed = true;
            // A row that names its AutoNumber's value keeps the counter it leaves through a rollback, as one that draws
            // its value does: ACE writes the definition page ahead of the row for both — early inside a transaction,
            // and before a refused statement returns (measured, locking.md §8.3, §8.5).
            else if (column.Type != JetDataType.Complex)
                _channel.KeepThroughRollback(_table.DefinitionPage, format.TdefLastAutoNumberOffset,
                    CounterAfter(column, values[column.Index]!, drawn: false, highWater));
        }
        if (!needed) return null;

        // A complex (multi-value / attachment) column is an AutoNumber too, but it draws on its own counter
        // at 0x1C and there is ONE id per row shared by every complex column of the table — the counter is a
        // single TDEF word, not one per column (verified: complex1.accdb's Table1 has four attachment columns
        // and each record carries the same id in all four). So it is assigned once here, outside the 0x14
        // loop below, which must skip these columns or they would consume the table's ordinary counter.
        AssignComplexId(format, values, tdef);

        bool[] generated = new bool[values.Length];
        foreach (ColumnDef column in _table.Columns)
            if (column.IsAutoNumber && column.Type != JetDataType.Complex
                && (values[column.Index] is null or DBNull || CannotHoldTheCounter(column)))
            {
                // Next id = last-assigned + increment. On a fresh table the last value (0x14) is
                // Seed-Increment, so the first assigned id is the Seed. The addition is deliberately
                // unchecked: past int.MaxValue the counter wraps to int.MinValue and keeps going, which
                // is exactly what ACE does (no overflow error exists — see AceAutoNumberOverflowProbeTest).
                highWater = unchecked(highWater + column.Increment);
                _channel.KeepThroughRollback(_table.DefinitionPage, format.TdefLastAutoNumberOffset, highWater);
                if (CannotHoldTheCounter(column))
                    throw new InvalidOperationException(
                        $"The field '{column.Name}' is too small to accept the amount of data you attempted to add.");
                // A "Random" AutoNumber (DefaultValue = GenUniqueID()) counts on the same counter as a sequential
                // one — ACE advances 0x14 by the increment for each id it draws (measured) — and the row takes a
                // random Int32 in place of the count. Access relies on the PK's uniqueness to reject the rare collision.
                values[column.Index] = column.IsRandomAutoNumber ? RandomAutoNumber() : highWater;
                generated[column.Index] = true;
            }
        return generated;
    }

    /// <summary>
    /// Gives the row its complex id — one value from the table's <c>0x1C</c> high-water, written into every
    /// complex column the caller left unset. The id identifies the <b>record</b>, so all of the table's
    /// complex columns share it; each column's values are then the flat-table rows carrying it.
    /// </summary>
    /// <remarks>An id is allocated whether or not any value follows — that is what Access does, and it is why
    /// a non-null complex id is no evidence that the record holds anything. A caller-supplied id is left
    /// alone, as for any AutoNumber.</remarks>
    private void AssignComplexId(JetFormatBase format, object?[] values, ReadOnlySpan<byte> tdef)
    {
        var complex = _table.Columns
            .Where(c => c.Type == JetDataType.Complex && values[c.Index] is null or DBNull)
            .ToList();
        if (complex.Count == 0) return;

        int next = unchecked(TableDefinition.ReadComplexAutoNumber(tdef, format) + 1);
        foreach (ColumnDef column in complex) values[column.Index] = next;
        _channel.KeepThroughRollback(_table.DefinitionPage, format.TdefComplexAutoNumberOffset, next);
    }

    /// <summary>A random non-zero signed Int32 for a "Random" AutoNumber, mirroring Access's <c>GenUniqueID()</c>.</summary>
    private static int RandomAutoNumber()
    {
        int value;
        do { value = Random.Shared.Next(int.MinValue, int.MaxValue); } while (value == 0);
        return value;
    }

    /// <summary>
    /// Updates the TDEF counters Access maintains on insert in <paramref name="tdef"/>, the copy of the
    /// definition page the insert read before drawing its ids, and writes it:
    /// <list type="bullet">
    /// <item>Row count (`0x10`) — incremented.</item>
    /// <item>AutoNumber high-water (`0x14`) — set to the id just written whenever that id advances the
    /// counter: always for an id this insert generated (including the wrap past int.MaxValue), and for a
    /// caller-supplied id only when it moves further in the increment's direction. (Access reads `0x14`
    /// to pick the *next* id = this + increment; leaving it stale makes Access reissue an existing id and
    /// reject the insert as a duplicate primary key.)</item>
    /// <item>Per-index **unique-entry count** (`0x3F + ordinal×12`, `+4`) — incremented by one for
    /// each index in <paramref name="newKeys"/> (the row brings a key it does not hold yet). Access advances it on insert only,
    /// once per real index; a delete or a key change can lower it (<see cref="Delete"/>, <see cref="CountKeyMoved"/>).
    /// The sibling **total-entry count**
    /// (`+0`) is deliberately left untouched **on insert**: Access does not raise it there — it is written
    /// when the index is built (to its entries, in <c>SchemaEditor</c>'s back-fill) or the file compacted
    /// (verified: an index created on an empty table reads total `0` through any number of inserts).
    /// <b>Delete is not the mirror of this</b> — ACE drops the total by one on every real index when a row
    /// goes, so the figure drifts downward across insert/delete cycles in ACE as much as here. Measured, and
    /// matched, in <see cref="Delete"/>.</item>
    /// </list>
    /// </summary>
    private void UpdateTdefCounters(JetFormatBase format, byte[] tdef, object?[] values, bool[]? generatedAutoNumbers, HashSet<int> newKeys)
    {
        TableDefinition.WriteRowCount(tdef, format, TableDefinition.ReadRowCount(tdef, format) + 1);

        // The record's complex id rides its own counter at 0x1C, and every complex column of the table holds
        // the one id, so the high-water moves once. Deleting a row never rolls it back (verified vs ACE —
        // ComplexDeleteCascadeProbeTest), which is the same high-water rule 0x14 follows.
        if (_table.Columns.FirstOrDefault(c => c.Type == JetDataType.Complex) is { } complexColumn
            && values[complexColumn.Index] is { } complexValue)
        {
            int assignedId = Convert.ToInt32(complexValue, CultureInfo.InvariantCulture);
            if (assignedId > TableDefinition.ReadComplexAutoNumber(tdef, format))
                TableDefinition.WriteComplexAutoNumber(tdef, format, assignedId);
        }

        foreach (ColumnDef column in _table.Columns)
        {
            if (!column.IsAutoNumber || values[column.Index] is not { } value) continue;
            // Complex columns are AutoNumbers on their own 0x1C counter, handled above; they must not touch
            // the table's ordinary one or a row would burn an id from both.
            if (column.Type == JetDataType.Complex) continue;
            int newHighWater = CounterAfter(column, value, generatedAutoNumbers?[column.Index] == true,
                TableDefinition.ReadLastAutoNumber(tdef, format));
            TableDefinition.WriteLastAutoNumber(tdef, format, newHighWater);
            // Keep the cached catalog seed in sync with the on-disk 0x14. The insert path itself reads the
            // high-water from disk (AssignAutoNumbers), so this isn't needed for assigning ids — but anything that
            // reconstructs the counter from the cached ColumnDef.Seed would, left stale, reset it to its
            // create-time value after the high rows were deleted (seen once: next id dropped to 1 instead of
            // continuing past 6). Seed = next id.
            column.Seed = unchecked(newHighWater + column.Increment);
        }

        WriteNewKeyCounts(tdef, newKeys.ToDictionary(root => root, _ => 1));
    }

    /// <summary>The AutoNumber counter (`0x14`) a row leaves that gives <paramref name="column"/> the value
    /// <paramref name="value"/> — <paramref name="drawn"/> from the counter, at <paramref name="highWater"/>, or named
    /// by the caller.</summary>
    private static int CounterAfter(ColumnDef column, object value, bool drawn, int highWater)
    {
        // The counter is a value's first four bytes. On a Text, OLE or Single column that carries the AutoNumber
        // flag — a damaged descriptor — ACE takes them from the UTF-16 text, zero-padded, from the binary value,
        // or from the float (measured: "Street" sets 0x14 to 0x00740053, "A" to 65, bytes 01 02 03 04 05 06 to
        // 0x04030201, 0.25 to 0x3E800000). A "Random" AutoNumber's drawn id is not the counter: the counter
        // moves on by the increment, as a sequential one's does, whatever random value the row took (measured:
        // two INSERTs take 0x14 from 0 to 2, and one in a transaction writes it early as a sequential one's).
        int assigned = drawn && column.IsRandomAutoNumber ? unchecked(highWater + column.Increment) : value switch
        {
            string text => (text.Length > 0 ? text[0] : 0) | (text.Length > 1 ? text[1] << 16 : 0),
            float single => BitConverter.SingleToInt32Bits(single),
            byte[] bytes => bytes.Take(4).Select((b, i) => b << (8 * i)).Aggregate(0, (counter, b) => counter | b),
            _ => Convert.ToInt32(value, CultureInfo.InvariantCulture),
        };
        // An id this insert *generated* always becomes the new high-water: it came from 0x14 + increment,
        // so it is by construction the next value in the sequence. That includes the wrap past
        // int.MaxValue (or int.MinValue for a descending counter), where the new id compares as going
        // backwards yet is the correct continuation — ACE wraps and carries on, and the monotone rule
        // below would instead pin 0x14 forever and reissue the same wrapped id on every later insert
        // (a wedged table). Verified both sides in AceAutoNumberOverflowProbeTest.
        //
        // For a value the *caller* supplied explicitly, advance 0x14 only when it moves further in the
        // counter's direction — for a positive increment that's the max seen, for a negative (descending)
        // counter the min. Using max unconditionally would let a descending counter reissue the previous
        // id (duplicate key). NB deliberate divergence from Access: ACE seeds 0x14 from the *last
        // inserted* value regardless of direction (KB 884185), so an explicit lower INSERT drops the
        // counter and the next auto id collides with an existing row ("duplicate values in the
        // index/primary key"). LibRed's monotone rule is immune — verified both sides in
        // AutoNumberSeed[Immunity]Tests.
        bool advances = drawn || (column.Increment >= 0 ? assigned > highWater : assigned < highWater);
        return advances ? assigned : highWater;
    }

    /// <summary>Counts the new keys each real index gained — <paramref name="newKeys"/>, by root page — and writes the
    /// definition page.</summary>
    private void WriteNewKeyCounts(byte[] tdef, Dictionary<int, int> newKeys)
    {
        JetFormatBase format = _channel.Format;
        // One count per real index, so a relationship's logical index sharing a real one does not advance it twice.
        Span<int> seen = stackalloc int[_table.Indexes.Count];
        int count = 0;
        foreach (IndexDef index in _table.Indexes)
        {
            if (seen[..count].Contains(index.RealIndexOrdinal)) continue;
            seen[count++] = index.RealIndexOrdinal;
            if (!newKeys.TryGetValue(index.RootPage, out int keys)) continue; // excluded from the index, or its key already there
            (int total, int unique) = TableDefinition.ReadIndexCounts(tdef, format, index.RealIndexOrdinal);
            TableDefinition.WriteIndexCounts(tdef, format, index.RealIndexOrdinal, total, unique + keys);
        }

        WriteDefinitionCounters(tdef);
    }

    /// <summary>Writes the table's definition page once a row has changed its counters, which a rollback then keeps
    /// as ACE keeps them (measured): a statement that fails leaves every table's row and index counts as the rows it
    /// accepted took them (<see cref="TdefCounters.Accept"/>), with a refused row's counting up to the index
    /// that refused it; a ROLLBACK takes an ordinary table's back with the rows, and MSysRelationships', but not
    /// MSysObjects' or MSysACEs' — a rolled-back CREATE TABLE's catalog rows go, their counting stays.</summary>
    private void WriteDefinitionCounters(ReadOnlySpan<byte> tdef)
    {
        _channel.WritePage(_table.DefinitionPage, tdef);
        JetFormatBase format = _channel.Format;
        bool failedOnly = !(_table.IsSystem && (_table.Name.Equals("MSysObjects", StringComparison.OrdinalIgnoreCase)
            || _table.Name.Equals("MSysACEs", StringComparison.OrdinalIgnoreCase)));
        _channel.KeepThroughRollback(_table.DefinitionPage, format.TdefRowCountOffset, TableDefinition.ReadRowCount(tdef, format), failedOnly);
        Span<int> seen = stackalloc int[_table.Indexes.Count];
        int count = 0;
        foreach (IndexDef index in _table.Indexes)
        {
            int ordinal = index.RealIndexOrdinal;
            if (seen[..count].Contains(ordinal)) continue;
            seen[count++] = ordinal;
            int entry = TableDefinition.RealIndexEntry(format, ordinal);
            (int total, int unique) = TableDefinition.ReadIndexCounts(tdef, format, ordinal);
            _channel.KeepThroughRollback(_table.DefinitionPage, entry + format.RealIndexRowCountOffset, total, failedOnly);
            _channel.KeepThroughRollback(_table.DefinitionPage, entry + format.RealIndexUniqueCountOffset, unique, failedOnly);
        }
    }

    /// <summary>
    /// Counts what ACE counts of a row it refuses at an index — the new keys it gave the indexes ahead of that one,
    /// <paramref name="gaining"/> (<see cref="UpdateIndexes"/>) — and keeps the count, as a failed statement keeps
    /// its counters.
    /// </summary>
    private void CountKeysGained(HashSet<int> gaining)
    {
        if (gaining.Count == 0) return;
        // Inside a statement the counting waits for the statement's failure to keep it: ACE locks the definition page
        // only once the refused statement has let its pages and its referenced keys' bytes go (measured, locking.md
        // §8.5). Outside one, now.
        if (!_channel.CountAtStatementEnd(_table.DefinitionPage, gaining, CountKeysRefused))
            CountKeysRefused([gaining], standing: 0, failed: true, last: true);
    }

    // The keys the refused rows had gained, counted as the statement's failure keeps its counting (CountKeysGained): a
    // statement that does not fail has refused no row.
    private void CountKeysRefused(IReadOnlyList<HashSet<int>> rows, int standing, bool failed, bool last)
    {
        if (!failed) return;
        // Its counters: locked, then read (see Insert) — held already in a table with an AutoNumber, and tried once in one
        // with none, as its INSERT tries it.
        if (!LockForCounts(failed)) return;
        foreach (HashSet<int> gaining in rows)
            WriteNewKeyCounts(_channel.ReadPageShared(_table.DefinitionPage).Span.ToArray(), gaining.ToDictionary(root => root, _ => 1));
        _channel.AcceptCounters();
    }
}
