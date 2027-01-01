using LibRed.Catalog;
using LibRed.IO;
using LibRed.Pages;
using LibRed.Storage.Types;

namespace LibRed.Storage;

/// <summary>
/// An opened table: pairs a <see cref="TableDefinition"/> with the means to read its rows.
/// The primary entry point for scanning data out of the storage layer.
/// </summary>
public sealed class Table
{
    // databaseCollation: the database's collation — a calculated column's text compares in it (see RowInserter).
    // Required, so a writer cannot leave it out by accident; null only for a system table.
    internal Table(PageChannel channel, TableDefinition definition, JetCatalog catalog, Collation? databaseCollation)
    {
        Channel = channel;
        _catalog = catalog;
        _databaseCollation = databaseCollation;
        Definition = definition;
        UsageMap = new UsageMap(channel, definition);
    }

    internal PageChannel Channel { get; }
    private readonly JetCatalog _catalog;
    private readonly Collation? _databaseCollation;
    public TableDefinition Definition { get; }
    internal UsageMap UsageMap { get; }

    // The buffer this table's updated rows are built in (Update), made on the first.
    private byte[]? _updateBuffer;

    public string Name => Definition.Name;

    /// <summary>The row count the definition page holds now. <see cref="TableDefinition.RowCount"/> is the count when
    /// the definition was read, and a cached definition is not reread for a write.</summary>
    public int RowCount => RowCountOf(Channel, Definition);

    /// <summary>The row count <paramref name="definition"/>'s page holds now, as <see cref="RowCount"/> reads it, for a
    /// caller holding the definition and no open table.</summary>
    internal static int RowCountOf(PageChannel channel, TableDefinition definition) =>
        TableDefinition.ReadRowCount(channel.ReadPageShared(definition.DefinitionPage).Span, channel.Format);

    /// <summary>Returns a forward-only cursor over all rows in the table.</summary>
    /// <param name="decode">Which columns to decode, by <see cref="ColumnDef.Index"/>, or null for all; a column
    /// left out reads as null. For a reader that never looks at it — see <see cref="RowCodec"/>.</param>
    public TableCursor Rows(bool[]? decode = null) => new(this, decode);

    /// <summary>A decode mask for <see cref="Rows"/> and the seeks that reads only <paramref name="columns"/>
    /// (by <see cref="ColumnDef.Index"/>): for a reader that looks at nothing else, such as a key comparison,
    /// which would otherwise decode every other column of every row it passes over for nothing.</summary>
    public bool[] DecodeOnly(IEnumerable<int> columns)
    {
        var mask = new bool[Definition.Columns.Count];
        foreach (int column in columns) mask[column] = true;
        return mask;
    }

    /// <summary>The rows whose <paramref name="keyColumns"/> satisfy <paramref name="match"/>, each read in full.
    /// The search decodes only the key; a match is read again whole, because a caller looking a row up by key
    /// is usually about to rewrite or delete it, which takes every value. Lazy, as <see cref="Rows"/> is.</summary>
    public IEnumerable<(RowId Id, object?[] Values)> RowsWhere(IEnumerable<int> keyColumns, Func<object?[], bool> match)
    {
        foreach ((RowId id, object?[] key) in Rows(DecodeOnly(keyColumns)).WithIds())
            if (match(key))
                yield return (id, GetRow(id)
                    ?? throw new InvalidDataException($"Row {id.Page}:{id.Row} of '{Name}' was read a moment ago and is gone."));
    }

    /// <summary>The rows whose <paramref name="columns"/> hold <paramref name="key"/> (position for position),
    /// each read in full — seeked through a usable index on exactly those columns when the table has one, and found
    /// by <see cref="RowsWhere"/>'s scan otherwise. <paramref name="match"/> decides every row either way:
    /// an index key is lossy (text folds case and trailing spaces), so the seek only narrows.</summary>
    /// <remarks>The key has to be in each column's own kind already, because an index answers only in its
    /// column's kind; a caller that cannot promise that uses <see cref="RowsWhere"/>. A null in the key scans,
    /// since how an index keys a null is not the question a key comparison asks.</remarks>
    public IEnumerable<(RowId Id, object?[] Values)> RowsWithKey(
        int[] columns, object?[] key, Func<object?[], bool> match)
    {
        IndexDef? index = key.Any(k => k is null) ? null : Definition.Indexes.FirstOrDefault(i =>
            i.RootPage > 0 && i.Columns.Count == columns.Length && i.Columns.All(c => columns.Contains(c.Column.Index)
                && (c.Column.Type is not (JetDataType.Text or JetDataType.Memo) || c.Column.Collation.IsIndexKeyEncodable)));
        if (index is null)
            return RowsWhere(columns, match);

        // A seek key is addressed by column ordinal, not by position in the index.
        var seekKey = new object?[Definition.Columns.Count];
        for (int i = 0; i < columns.Length; i++)
            seekKey[columns[i]] = key[i];
        return SeekRowsWithIds(index, seekKey).Where(r => match(r.Values));
    }

    /// <summary>A row decoder over this table's columns — reuse one across a seek/scan rather than allocating
    /// per row (each carries a shared <see cref="LongValueStore"/>).</summary>
    internal RowCodec NewDecoder(bool[]? decode, bool storedDateTimes = false) =>
        new(Definition.Columns, Channel.Format, Definition.VariableColumnCount, columnIdHighWater: Definition.ColumnIdHighWater,
            longValues: new LongValueStore(Channel), decode: decode) { StoredDateTimes = storedDateTimes };

    /// <summary>The decoder seeks and unmasked row lookups read with: the last one made, while it was made for the same column
    /// mask (the same array — a caller works one out and passes it to every seek), else a new one.</summary>
    /// <remarks>An index-nested-loop join seeks once per outer row, and building a decoder each time — its column
    /// array copied, a long-value reader made — was a sixth of what such a join allocated. A decoder holds nothing
    /// that changes as it decodes, so one serves every seek, interleaved or not. The mask and its decoder are held
    /// as one object, so no reader can pair one with the other's partner.</remarks>
    private RowCodec SeekDecoder(bool[]? decode)
    {
        if (_seekDecoder is { } held && ReferenceEquals(held.Mask, decode)) return held.Decoder;
        RowCodec decoder = NewDecoder(decode);
        _seekDecoder = new MaskedDecoder(decode, decoder);
        return decoder;
    }

    private sealed record MaskedDecoder(bool[]? Mask, RowCodec Decoder);

    private MaskedDecoder? _seekDecoder;

    /// <summary>The index reader every seek goes through, made once: seeking changes nothing about it.</summary>
    private IndexTree IndexReader => _indexReader ??= new IndexTree(Channel, Definition);

    private IndexTree? _indexReader;

    /// <summary>Decodes the row at <paramref name="id"/> (following an overflow forward-pointer to a
    /// relocated row), or <see langword="null"/> if the slot is empty/deleted. Used by an index seek, which
    /// yields row ids. <paramref name="decode"/> is as for <see cref="Rows"/>.</summary>
    public object?[]? GetRow(RowId id, bool[]? decode = null) =>
        GetRow(id, decode is null ? SeekDecoder(null) : NewDecoder(decode));

    private object?[]? GetRow(RowId id, RowCodec decoder)
    {
        if (id.Page <= 0 || id.Page >= Channel.PageCount)
            throw new InvalidDataException(
                $"Row pointer {id.Page}:{id.Row} is outside the file's 1..{Channel.PageCount - 1} page range.");

        // Read just the one wanted slot straight from the page directory (O(1)), over the shared cache buffer
        // without copying the 4 KB page out — the bytes are consumed immediately by Decode. Both were the
        // seek's per-row hot cost.
        PageBuffer page = Channel.ReadPageShared(id.Page);
        if (!Pages.DataPage.TryReadRow(page, Channel.Format, id.Row, out DataPage.RowSlot slot, out ReadOnlySpan<byte> bytes))
            return null;

        uint owner = DataPage.ReadOwner(page.Span, Channel.Format);
        if (owner != (uint)Definition.DefinitionPage)
            throw new InvalidDataException($"Row page {id.Page} belongs to TDEF {owner}, not TDEF {Definition.DefinitionPage}.");

        if (slot.IsDeleted) return null;
        if (slot.HasOverflow)
        {
            DataPage.RelocatedRow target = DataPage.ResolveRelocation(
                Channel, Definition.DefinitionPage, slot, bytes);
            return decoder.Decode(target.Bytes);
        }
        return decoder.Decode(bytes);
    }

    /// <summary>Yields the rows whose <paramref name="index"/> key equals <paramref name="values"/> — an index
    /// seek (equality) instead of a full scan. May over-return (lossy text/binary keys); the caller re-checks
    /// the predicate. <paramref name="decode"/> is as for <see cref="Rows"/>.</summary>
    public IEnumerable<object?[]> SeekRows(IndexDef index, object?[] values, bool[]? decode = null)
    {
        RowCodec decoder = SeekDecoder(decode);
        foreach (RowId id in IndexReader.Seek(index, values))
            if (GetRow(id, decoder) is { } row)
                yield return row;
    }

    /// <summary>Like <see cref="SeekRows"/> but yields each matching row together with its <see cref="RowId"/> —
    /// for an UPDATE/DELETE join that must know which physical row to rewrite/remove, not just its values.
    /// <paramref name="decode"/> is as for <see cref="Rows"/>: a row that is then written has to be read again
    /// in full.</summary>
    public IEnumerable<(RowId Id, object?[] Values)> SeekRowsWithIds(IndexDef index, object?[] values, bool[]? decode = null)
    {
        RowCodec decoder = SeekDecoder(decode);
        foreach (RowId id in IndexReader.Seek(index, values))
            if (GetRow(id, decoder) is { } row)
                yield return (id, row);
    }

    /// <summary>Yields the rows whose <paramref name="index"/> key lies in [<paramref name="low"/>,
    /// <paramref name="high"/>] (either bound null = open) — an index range scan. May over-return at the
    /// boundaries; the caller re-checks the predicate. <paramref name="decode"/> is as for <see cref="Rows"/>.</summary>
    public IEnumerable<object?[]> SeekRangeRows(IndexDef index, object?[]? low, object?[]? high, bool[]? decode = null) =>
        SeekRangeRowsWithIds(index, low, high, decode).Select(row => row.Values);

    /// <summary>Like <see cref="SeekRangeRows"/> but yields each row together with its <see cref="RowId"/>, as
    /// <see cref="SeekRowsWithIds"/> does for an equality seek.</summary>
    public IEnumerable<(RowId Id, object?[] Values)> SeekRangeRowsWithIds(
        IndexDef index, object?[]? low, object?[]? high, bool[]? decode = null)
    {
        RowCodec decoder = SeekDecoder(decode);
        foreach (RowId id in IndexReader.SeekRange(index, low, high))
            if (GetRow(id, decoder) is { } row)
                yield return (id, row);
    }

    /// <summary>Inserts a row (values aligned to column <see cref="ColumnDef.Index"/>) into the table.</summary>
    /// <param name="values">The row's values.</param>
    /// <param name="defaults">The table's all-defaults record, which a statement's row is written over, and
    /// <paramref name="order"/>, the columns the statement names in its own order — together what decides the
    /// record's slack (spec §5). Both null for a row written with no defaults.</param>
    /// <param name="order">See <paramref name="defaults"/>. Only these columns are held to their declared width: a
    /// column the statement does not name holds its default, which a BIGBINARY column stores whole past its width
    /// (verified vs ACE). Null holds every column to it.</param>
    /// <param name="validate">The caller's own checks of the row, run once its ids are drawn and its long values are on
    /// their pages, before the row is written — so a row they refuse still uses up its AutoNumber, and the pages its long
    /// values took stay held for the session, as ACE's do (measured).</param>
    /// <param name="reference">The caller's check of the row's references to other tables' rows, run once the row is
    /// written and before its keys go into the indexes, where ACE refuses a missing parent (measured: the refused row
    /// has taken its page).</param>
    public void Insert(object?[] values, object?[]? defaults = null, IReadOnlyList<int>? order = null,
        Action<object?[]>? validate = null, Action<object?[]>? reference = null)
    {
        bool dateReferences = DateTimeRelationships.Any(r => !r.Link.IsIncomingRelationship);
        // A memo the statement gives a value, a Null included, starts its history; one left to its default does not. A
        // row written with no statement says which it gives only by the values it holds.
        Action<object?[]>? versions = VersionHistory is not { } history ? null : row => RecordVersions(history, row,
            Definition.Columns.Select(c => c.Index).Where(i => order is null ? row[i] is not (null or DBNull) : order.Contains(i)));
        Write(() => new RowInserter(Channel, Definition, _databaseCollation).Insert(values, updateIndexes: true, defaults, order,
            validate, dateReferences ? CheckReferences : reference, versions));

        void CheckReferences(object?[] row)
        {
            reference?.Invoke(row);
            CheckDateTimeRelationships(row, original: null, changed: null, statementValidates: false, cascades: null);
        }
    }

    // Only a table with a complex column has values elsewhere, so only it asks MSysComplexColumns: on a file whose
    // registry is damaged, ACE deletes from any other table as usual (measured).
    private List<ComplexColumn> ComplexColumns => field ??= Definition.Columns.Any(c => c.Type == JetDataType.Complex)
        ? _catalog.LoadComplexColumns(Definition.DefinitionPage) : [];

    // The table's version history, or null where it has no append-only memo.
    private ComplexColumn? VersionHistory => ComplexColumns.FirstOrDefault(c => c.IsVersionHistory);

    /// <summary>The flat table holding <paramref name="complex"/>'s values and the id it holds those of
    /// <paramref name="row"/> under, or null where the row has none.</summary>
    private (Table Flat, int RecordId)? ValuesOf(ComplexColumn complex, object?[] row) =>
        row[complex.OwnerTable.RequireColumn(complex.ColumnName).Index] is not { } id ? null
            : (new Table(Channel, complex.FlatTable, _catalog, _databaseCollation),
                Convert.ToInt32(id, System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>Adds a version of each append-only memo among the <paramref name="written"/> columns to the table's
    /// version history, in that order, as ACE does (measured): a row of its own for each, dated now, the other memos'
    /// columns Null, and a Null or empty memo written as a NUL — whether or not the value is a new one. ACE records them
    /// before it checks the row, so a row it then refuses leaves the history's ids and counts as the versions took them.</summary>
    private void RecordVersions(ComplexColumn history, object?[] row, IEnumerable<int> written)
    {
        if (ValuesOf(history, row) is not var (flat, recordId)) return;
        foreach (int i in written)
        {
            if (history.VersionColumns.FirstOrDefault(v => _catalog.Names.Equals(v.Name, Definition.Columns[i].Name)) is not { } valueColumn) continue;
            object?[] version = history.FlatRow(recordId, []);
            version[valueColumn.Index] = row[i] is null or DBNull or "" ? "\0" : row[i];
            version[history.VersionTime.Index] = DateTime.Now;
            flat.Insert(version);
            Channel.AcceptCounters();
            Channel.Allocator.ReturnGroups([Channel.ReadPageShared(flat.Definition.DefinitionPage).ReadRecordPointer(Channel.Format.TdefOwnedPagesOffset),
                .. flat.Definition.RealIndexes.Select(x => x.UsageMap)]);
        }
    }

    /// <summary>Every column but the calculated ones — what rewriting or deleting a row reads of it. A calculated
    /// result is never a key and never the caller's to change, and the rewrite carries it over or recomputes it
    /// from the stored bytes; reading it would only refuse a row whose result cannot be read, which ACE still
    /// updates and deletes.</summary>
    // Private and invariant for this table definition, so writes can share its decoder too. A caller's
    // mutable mask passed to GetRow still creates a fresh decoder on every call.
    private bool[] StoredColumns => field ??= DecodeOnly(Definition.Columns.Where(c => !c.IsCalculated).Select(c => c.Index));
    private RowCodec StoredRowDecoder => field ??= NewDecoder(StoredColumns, storedDateTimes: true);

    private (LogicalIndexDef Link, IndexDef Index)[] DateTimeRelationships => field ??=
        [.. from link in Definition.LogicalIndexes
            where link.IsRelationship
            join index in Definition.RealIndexes on link.RealIndexOrdinal equals index.RealIndexOrdinal
            where index.Columns.Any(c => c.Column.Type == JetDataType.DateTimeExtended)
            select (link, index)];

    /// <summary>Rewrites the row at <paramref name="id"/> in place with new values (row id preserved).
    /// <paramref name="changedColumns"/> are the columns that actually changed, which move their index entries. The
    /// columns written — those, and any in <paramref name="writtenColumns"/>, which the statement sets to the value
    /// they already had — are held to their declared width, refresh a calculated column that reads them, and have a
    /// memo/OLE value re-materialised with its old LVAL pages reclaimed; a memo/OLE column not written keeps its stored
    /// descriptor. An append-only memo written gains a version, the memos in the order <paramref name="writtenColumns"/>
    /// gives them, which is the statement's. Every row this table object updates is built in one buffer, as ACE builds a statement's
    /// (RowCodec's <c>Encode</c>); a statement opens its own. <paramref name="validate"/> is the caller's checks of the
    /// row, run as <see cref="Insert"/> runs its own: once the written long values are on their pages, before the row is
    /// rewritten.</summary>
    public void Update(RowId id, object?[] values, IReadOnlySet<int> changedColumns, IReadOnlyCollection<int>? writtenColumns = null,
        Action<object?[]>? validate = null)
    {
        Write(() =>
        {
            Queue<Action>? cascades = DateTimeRelationships.Length == 0 ? null : new();
            UpdateRow(id, values, changedColumns, writtenColumns, validate, cascades, cascade: false);
            while (cascades?.TryDequeue(out Action? apply) == true) apply();
        });
    }

    private void UpdateRow(RowId id, object?[] values, IReadOnlySet<int> changedColumns, IReadOnlyCollection<int>? writtenColumns,
        Action<object?[]>? validate, Queue<Action>? cascades, bool cascade)
    {
        bool[] stored = StoredColumns;
        object?[] original = GetRow(id, StoredRowDecoder) ?? throw new InvalidOperationException($"Row '{id}' does not exist.");
        var changed = new HashSet<int>(changedColumns);
        for (int i = 0; i < values.Length; i++)
        {
            if (!stored[i] || changed.Contains(i)) continue;
            object? old = original[i];
            object? current = values[i];
            if (Definition.Columns[i].Type == JetDataType.DateTimeExtended && current is DateTime)
                current = JetTypeCodec.EncodeExtendedDateTime(current);
            if (old is byte[] oldBytes && current is byte[] newBytes
                ? !oldBytes.AsSpan().SequenceEqual(newBytes) : !Equals(old, current))
                changed.Add(i);
        }

        // Writing a column an index holds moves its key in ACE's statistics even with the value it already had.
        var moved = new List<IndexDef>();
        foreach (IndexDef index in Definition.RealIndexes)
        {
            bool moves = false;
            foreach ((ColumnDef column, _) in index.Columns)
            {
                if (writtenColumns?.Contains(column.Index) == true) changed.Add(column.Index);
                moves |= changed.Contains(column.Index);
            }
            if (moves) moved.Add(index);
        }

        // The move is counted before the new key is checked against the indexes, so a write an index refuses has
        // counted it too, in every index the write reaches — the refusing one and those after it (measured).
        foreach (IndexDef index in moved)
            CountKeyMoved(index, original);

        // A changed column is always written, whatever the caller named.
        List<int> written = [.. (writtenColumns ?? []).Union(changed.Order())];
        object?[] keys;
        try
        {
            keys = new RowInserter(Channel, Definition, _databaseCollation).Update(id, values, changed,
                _updateBuffer ??= new byte[Channel.Format.PageSize], written, validate, copyDateTimes: cascade,
                VersionHistory is not { } history ? null : row => RecordVersions(history, row, written));
        }
        catch (ConstraintViolationException)
        {
            Channel.AcceptCounters();
            throw;
        }
        foreach (IndexDef index in moved)
            MoveIndexEntry(index, original, keys, id);

        if (cascades is not null)
            CheckDateTimeRelationships(keys, original, changed, validate is not null, cascades);
    }

    // A relationship joins two physical indexes. An assigned timestamp can change its key even on SET K=K.
    private void CheckDateTimeRelationships(object?[] keys, object?[]? original, HashSet<int>? changed,
        bool statementValidates, Queue<Action>? cascades)
    {
        foreach ((LogicalIndexDef link, IndexDef index) in DateTimeRelationships)
        {
            if (original is null ? link.IsIncomingRelationship
                : !index.Columns.Any(c => changed!.Contains(c.Column.Index))
                    || IndexKeyCodec.Encode(index.Columns, original).AsSpan().SequenceEqual(IndexKeyCodec.Encode(index.Columns, keys)))
                continue;

            TableDefinition peer = _catalog.TableWithId(link.Block.FkTablePage)
                ?? throw new InvalidDataException($"Relationship '{link.Name}' names a missing table.");
            var other = new Table(Channel, peer, _catalog, _databaseCollation);
            LogicalIndexDef reciprocal = peer.LogicalIndexes.Single(l => l.Block.Number == link.Block.FkNumber
                && l.Block.FkTablePage == Definition.DefinitionPage && l.Block.FkNumber == link.Block.Number);
            IndexDef target = peer.Indexes.First(i => i.RealIndexOrdinal == reciprocal.RealIndexOrdinal);
            object?[] probe = new object?[peer.Columns.Count];
            object?[] sought = link.IsIncomingRelationship ? original! : keys;
            for (int i = 0; i < index.Columns.Count; i++) probe[target.Columns[i].Column.Index] = sought[index.Columns[i].Column.Index];
            if (index.Columns.All(c => sought[c.Column.Index] is null)) continue;

            // A concurrent transaction can change the other endpoint without touching a page we wrote.
            // Recheck this key at publication, while the relationship still joins these indexes.
            byte[] localKey = IndexKeyCodec.Encode(index.Columns, sought);
            byte[] peerKey = IndexKeyCodec.Encode(target.Columns, probe);
            Channel.DependOn(() =>
            {
                if (_catalog.TableWithId(Definition.DefinitionPage) is not { } current ||
                    current.LogicalIndexes.All(l => l.Block != link.Block) ||
                    _catalog.TableWithId(peer.DefinitionPage) is not { } remote ||
                    remote.LogicalIndexes.All(l => l.Block != reciprocal.Block)) return true;
                bool localHasKey = IndexReader.SeekEncoded(index.RootPage, localKey).Any();
                bool peerHasKey = other.IndexReader.SeekEncoded(target.RootPage, peerKey).Any();
                return link.IsIncomingRelationship ? localHasKey || !peerHasKey : peerHasKey || !localHasKey;
            }, $"Transaction conflict on the relationship between '{Name}' and '{peer.Name}'.",
                (Definition.DefinitionPage, link.Block.Number, peer.DefinitionPage, Convert.ToHexString(localKey)));

            if (!link.IsIncomingRelationship)
            {
                // On INSERT the row already exists, but its own parent index entry is still to be written.
                bool self = original is null && peer.DefinitionPage == Definition.DefinitionPage
                    && peerKey.AsSpan().SequenceEqual(IndexKeyCodec.Encode(target.Columns, keys));
                if (IndexTree.HasNullKey(index, keys) || !(self || other.IndexReader.SeekEncoded(target.RootPage, peerKey).Any()))
                {
                    if (original is null) CountKeysBeforeRefusal(index, keys);
                    else Channel.AcceptCounters();
                    throw new InvalidOperationException($"Foreign key '{link.Name}' on '{Name}' has no matching row in '{peer.Name}'.");
                }
                continue;
            }

            if (!other.IndexReader.SeekEncoded(target.RootPage, peerKey).Any()) continue;
            if (link.UpdateAction != Formats.RelationshipAction.Cascade)
            {
                Channel.AcceptCounters();
                throw new InvalidOperationException($"Cannot update '{Name}': related records exist in '{peer.Name}'.");
            }

            // The statement handles changes it can see and assign, applying its cascaded row rules.
            // A precision-only move is invisible to it. Different descriptor scales can also make
            // an ordinary assignment store a different key from the one the cascade must copy.
            if (statementValidates && index.Columns.Any(c =>
                    !System.Collections.StructuralComparisons.StructuralEqualityComparer.Equals(
                        LogicalValue(c.Column, original![c.Column.Index]), LogicalValue(c.Column, keys[c.Column.Index])))
                && index.Columns.Zip(target.Columns).All(pair =>
                    pair.First.Column.Type != JetDataType.DateTimeExtended || keys[pair.First.Column.Index] is not byte[] field
                    || field.AsSpan().SequenceEqual(JetTypeCodec.EncodeExtendedDateTime(field, pair.Second.Column.Scale))))
                continue;

            // Read the affected rows when this link's turn comes. Two cascades may update separate
            // keys of the same row, in which case the second must see the first one's write.
            cascades!.Enqueue(() =>
            {
                int[] columns = [.. target.Columns.Select(c => c.Column.Index)];
                var assigned = columns.ToHashSet();
                foreach (RowId child in other.IndexReader.SeekEncoded(target.RootPage, peerKey).ToArray())
                {
                    object?[] row = other.GetRow(child, other.StoredRowDecoder)
                        ?? throw new InvalidDataException($"Relationship index '{target.Name}' points to a missing row.");
                    for (int i = 0; i < columns.Length; i++) row[columns[i]] = keys[index.Columns[i].Column.Index];
                    other.UpdateRow(child, row, assigned, null, null, cascades, cascade: true);
                }
            });
        }

        static object? LogicalValue(ColumnDef column, object? value) =>
            column.Type == JetDataType.DateTimeExtended && value is byte[] field
                ? JetTypeCodec.ProjectExtendedDateTime(field) : value;
    }

    /// <summary>Rewrites the row treating every column as changed (materialises all long values).</summary>
    public void Update(RowId id, object?[] values) =>
        Update(id, values, new HashSet<int>(System.Linq.Enumerable.Range(0, values.Length)));

    /// <summary>Moves a row's entry in one index when its key changes (remove old key, add new; row id
    /// unchanged). Used by UPDATE of an indexed column.</summary>
    internal void MoveIndexEntry(IndexDef index, object?[] oldValues, object?[] newValues, RowId id) =>
        new IndexTree(Channel, Definition).MoveEntry(index, oldValues, newValues, id);

    /// <summary>Counts a row's key move in the index's statistics as ACE does. An IGNORE NULL index the row was
    /// absent from never counted it, so has nothing to count out.</summary>
    internal void CountKeyMoved(IndexDef index, object?[] oldValues)
    {
        if (!IndexTree.LeavesOut(index, oldValues))
            new RowInserter(Channel, Definition, _databaseCollation).CountKeyMoved(index);
    }

    /// <summary>Whether <paramref name="values"/>' key already exists in <paramref name="index"/> for a row
    /// other than <paramref name="excludeRow"/> — used to enforce a UNIQUE/PRIMARY index on UPDATE.</summary>
    public bool HasDuplicateKey(IndexDef index, object?[] values, RowId excludeRow) =>
        new IndexTree(Channel, Definition).KeyExists(index, values, excludeRow.Packed);

    /// <summary>Soft-deletes the row at <paramref name="id"/> (row bytes kept, slot flagged; TDEF row count
    /// decremented), removing every index entry before reclaiming the row.</summary>
    public void Delete(RowId id)
    {
        Write(() =>
        {
            object?[] values = GetRow(id, StoredRowDecoder) ?? throw new InvalidOperationException($"Row '{id}' does not exist.");
            foreach (ComplexColumn complex in ComplexColumns)
            {
                if (ValuesOf(complex, values) is not var (flat, recordId)) continue;
                int linkColumn = complex.OwnerLink.Index;
                foreach ((RowId flatId, _) in flat.RowsWithKey([linkColumn], [recordId], row =>
                    row[linkColumn] is { } link
                    && Convert.ToInt32(link, System.Globalization.CultureInfo.InvariantCulture) == recordId).ToList())
                    flat.Delete(flatId);
            }
            foreach (IndexDef index in Definition.RealIndexes)
                RemoveIndexEntry(index, values, id);
            new RowInserter(Channel, Definition, _databaseCollation).Delete(id);
        });
    }

    /// <summary>Deletes every row at once, as ACE runs a <c>DELETE</c> with no <c>WHERE</c> — see
    /// <see cref="RowInserter.Truncate"/>. Rows are not visited, so nothing a row reaches is followed — a complex
    /// column's flat rows included, which ACE leaves too: the caller keeps to tables that no relationship names as
    /// its parent and that hold no CHECK constraint.</summary>
    public void Truncate() => Write(() => new RowInserter(Channel, Definition, _databaseCollation).Truncate());

    /// <inheritdoc cref="RowInserter.CountKeysBeforeRefusal"/>
    public void CountKeysBeforeRefusal(IndexDef refusing, object?[] values) =>
        new RowInserter(Channel, Definition, _databaseCollation).CountKeysBeforeRefusal(refusing, values);

    private void Write(Action action)
    {
        // A read-only database refuses a row written through this API as ACE refuses a DAO recordset's (verified).
        // SQL refuses earlier, with its own messages, before it reaches here.
        Channel.RefuseIfReadOnly(ReadOnlyWrite.DatabaseOrObject);
        bool ownTransaction = !Channel.InTransaction;
        if (ownTransaction) Channel.BeginTransaction();
        // A write a caller's transaction has no savepoint round is undone to this one when it fails: the row a refused
        // insert has written (ACE refuses it at the indexes, after the row) must not stay in the transaction.
        Savepoint? before = !ownTransaction ? Channel.CreateSavepoint() : null;
        try
        {
            action();
            if (before is { } done) Channel.ReleaseSavepoint(done);
            if (ownTransaction) Channel.CommitTransaction(flush: false);
        }
        catch
        {
            if (ownTransaction) Channel.RollbackTransaction(failed: true);
            else if (before is { } failed)
            {
                Channel.RollbackToSavepoint(failed, failed: true);
                Channel.ReleaseSavepoint(failed);
            }
            throw;
        }
    }

    /// <summary>Removes a deleted row's entry from one index.</summary>
    internal void RemoveIndexEntry(IndexDef index, object?[] values, RowId id) =>
        new IndexTree(Channel, Definition).DeleteEntry(index, values, id);
}
