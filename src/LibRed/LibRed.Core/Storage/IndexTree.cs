using LibRed.Catalog;
using LibRed.Formats;
using LibRed.IO;
using LibRed.Pages;
using System.Buffers.Binary;

namespace LibRed.Storage;

/// <summary>
/// Maintains an index B-tree on row insert: descends from the root to the target leaf, inserts the key,
/// and — when a page overflows — <b>splits</b> it, promoting a separator into the parent and propagating
/// splits up the tree (the tree grows a level when the root itself splits, the root keeping its page).
/// Leaf pages keep their doubly-linked prev/next chain; pages are written with prefix
/// compression. A key column whose collating order LibRed cannot encode still throws — see
/// <see cref="Collation.IsIndexKeyEncodable"/> for which orders it can.
/// </summary>
/// <remarks>
/// A page entry is <c>[key bytes][4-byte big-endian trailer]</c>: on a leaf the trailer is the row
/// pointer (<c>page&lt;&lt;8 | row</c>) and the key is the column key; on a node the trailer is the child
/// page and the key is a full leaf key (column key ++ row pointer) used as the separator = the maximum
/// key of that child. See §10.
/// </remarks>
internal sealed class IndexTree(PageChannel channel, TableDefinition table)
{
    private readonly PageChannel _channel = channel;
    private readonly TableDefinition _table = table;
    private readonly PageAllocator _allocator = channel.Allocator;
    private readonly UsageMap _usageMaps = new(channel, table);

    private readonly record struct Entry(byte[] Key, int Trailer);

    public void AddEntry(IndexDef index, object?[] values, RowId rowId)
    {
        byte[] key = IndexKeyCodec.Encode(index.Columns, values);
        int pointer = rowId.Packed;
        byte[] fullKey = WithTrailer(key, pointer); // key ++ 4-byte pointer (what node separators store)

        var path = Descend(index.RootPage, fullKey); // [root, …, leaf] page numbers
        InsertIntoLeaf(index, path, key, pointer);
    }

    /// <summary>
    /// Whether the index already contains an entry with this key (ignoring the row pointer) — used to enforce
    /// a UNIQUE/PRIMARY index on insert. Descends to the leaf the key belongs in (with the smallest pointer,
    /// so we land at/just-before any equal-key entry) and scans forward while keys could still match. The
    /// caller skips null keys (Jet allows multiple nulls in a unique index — verified vs ACE).
    /// </summary>
    /// <param name="index">The index.</param>
    /// <param name="values">The row whose key is looked for.</param>
    /// <param name="excludePointer">A row whose own entry does not count: an updated row's.</param>
    /// <param name="toWrite">The look of a write that is to put the key in: the pages on the way down are locked as
    /// the write locks them, each read from the file under its lock (<see cref="Descend(int, byte[])"/>), so the answer
    /// is the file's and not this connection's cache's — ACE's <c>INSERT</c> and <c>UPDATE</c> refuse a key another
    /// user added since they last read the index, and take one another user deleted (measured, locking.md §9.3).</param>
    public bool KeyExists(IndexDef index, object?[] values, int? excludePointer = null, bool toWrite = false)
    {
        foreach (RowId row in SeekEncoded(index.RootPage, IndexKeyCodec.Encode(index.Columns, values), toWrite: toWrite))
            if (row.Packed != excludePointer) return true;
        return false;
    }

    /// <summary>
    /// Seeks the index for the rows whose key equals <paramref name="values"/> (an equality lookup): descends
    /// the B-tree to the leaf where the key belongs, then walks the leaf chain yielding matching row ids until
    /// a larger key is reached. O(log n) descent + O(matches), versus a full table scan.
    /// </summary>
    /// <remarks>
    /// The key encoding is order-preserving but <b>lossy</b> for text/binary collation, so distinct values can
    /// share a key — the seek is an access path that may over-return; the caller re-applies the real predicate.
    /// <para>With <paramref name="referencedKey"/> — the key a foreign key references, sought for a child row's check —
    /// every page the descent goes down, from the root to the leaf it reaches, is locked as ACE locks it, its shared
    /// byte held for the transaction (<see cref="ConnectionLocks.LockPage"/>), before the page is read: whether the key
    /// is then found there, found on the leaf after it — which takes no byte — or not found at all (measured).</para>
    /// </remarks>
    public IEnumerable<RowId> Seek(IndexDef index, object?[] values, bool referencedKey = false) =>
        SeekEncoded(index.RootPage, IndexKeyCodec.Encode(index.Columns, values), referencedKey);

    // toWrite: the look of a write that is to put the key in (KeyExists).
    internal IEnumerable<RowId> SeekEncoded(int rootPage, byte[] key, bool referencedKey = false, bool toWrite = false)
    {
        int leaf = Descend(rootPage, WithTrailer(key, 0), path: toWrite ? [] : null, referencedKey);
        int steps = 0;
        while (leaf != 0)
        {
            if (!InLeafChain(ref steps))
                throw new InvalidDataException($"Index leaf chain contains a cycle at page {leaf}.");
            ParsedIndexPage page = ReadIndexPage(leaf);
            if (page.Type != PageType.LeafIndexPage)
                throw new InvalidDataException($"Index leaf chain points to non-leaf page {leaf}.");
            for (int i = LowerBound(page.Entries, key); i < page.Entries.Count; i++)
            {
                Entry e = page.Entries[i];
                int cmp = CompareBytes(e.Key, key);
                if (cmp > 0) yield break;                 // sorted past the key — no more matches
                if (cmp != 0) continue;
                yield return RowId.FromPacked(e.Trailer);
            }
            leaf = page.Next;                             // matches may continue on the next leaf
        }
    }

    /// <summary>
    /// Seeks the index for the rows whose key lies in the range [<paramref name="low"/>, <paramref name="high"/>]
    /// (either bound null = open): descends to the bound that sorts first in the index and walks the leaf chain,
    /// yielding row ids up to the other bound. The key encoding is order-preserving so this returns the range in
    /// index order — ascending by value on an ASC index, descending on a DESC one. Like <see cref="Seek"/> it may
    /// over-return at the boundaries (lossy keys / strict-vs-inclusive) — the caller re-applies the real predicate.
    /// </summary>
    public IEnumerable<RowId> SeekRange(IndexDef index, object?[]? low, object?[]? high)
    {
        byte[]? lowKey = low is null ? null : IndexKeyCodec.Encode(index.Columns, low);
        byte[]? highKey = high is null ? null : IndexKeyCodec.Encode(index.Columns, high);

        // A DESC index inverts its key bytes, so the low VALUE is the byte-greater key and the tree is walked
        // from the high bound down to it. The bounds are stated in values; here on they are byte bounds, so
        // swap them and the walk below reads the same way for either direction.
        if (!index.Columns[0].Ascending)
            (lowKey, highKey) = (highKey, lowKey);

        int leaf = Descend(index.RootPage, WithTrailer(lowKey ?? [], 0), path: null);
        int steps = 0;
        while (leaf != 0)
        {
            if (!InLeafChain(ref steps))
                throw new InvalidDataException($"Index leaf chain contains a cycle at page {leaf}.");
            ParsedIndexPage page = ReadIndexPage(leaf);
            if (page.Type != PageType.LeafIndexPage)
                throw new InvalidDataException($"Index leaf chain points to non-leaf page {leaf}.");
            for (int i = lowKey is null ? 0 : LowerBound(page.Entries, lowKey); i < page.Entries.Count; i++)
            {
                Entry e = page.Entries[i];
                if (highKey is not null && CompareBytes(e.Key, highKey) > 0) yield break; // past the high bound
                yield return RowId.FromPacked(e.Trailer);
            }
            leaf = page.Next;
        }
    }

    /// <summary>
    /// Moves a row's entry when its key changes: removes the old-key entry and inserts the new-key one (the
    /// row id is unchanged — Access rewrites rows in place). Honours WITH IGNORE NULL on each side (a row with
    /// an all-null key is simply absent from the index). Used by UPDATE of an indexed column.
    /// </summary>
    /// <remarks>An entry whose key comes out the same stays where it is, untouched.</remarks>
    public void MoveEntry(IndexDef index, object?[] oldValues, object?[] newValues, RowId rowId)
    {
        bool was = !LeavesOut(index, oldValues), stays = !LeavesOut(index, newValues);
        if (was && stays && IndexKeyCodec.Encode(index.Columns, oldValues).AsSpan().SequenceEqual(IndexKeyCodec.Encode(index.Columns, newValues)))
            return;
        if (was) RemoveEntry(index, oldValues, rowId);
        if (stays) AddEntry(index, newValues, rowId);
    }

    /// <summary>Has the leaf holding a row's entry written as it is, having locked the pages from the root down to
    /// it (<see cref="Descend(int, byte[])"/>): what an <c>UPDATE</c> does to each index on a column it names, before
    /// it moves any entry and whether or not the key then changes — ACE locks the path and writes the leaf with the
    /// statement's batch when no byte of it differs (measured, locking.md §7.2). Nothing for a WITH IGNORE NULL index the
    /// row is absent from, as ACE locks no page of it (measured).</summary>
    public void RewriteEntry(IndexDef index, object?[] values, RowId rowId)
    {
        if (LeavesOut(index, values)) return;
        int leaf = Descend(index.RootPage, WithTrailer(IndexKeyCodec.Encode(index.Columns, values), rowId.Packed))[^1];
        _channel.WritePage(leaf, _channel.ReadPageShared(leaf).Span, ReadIndexPage(leaf), rewrite: true);
    }

    /// <summary>Removes a row's entry when the row is deleted — a no-op for a WITH IGNORE NULL index whose
    /// key the row was absent from (all-null key), otherwise <see cref="RemoveEntry"/>.</summary>
    public void DeleteEntry(IndexDef index, object?[] values, RowId rowId)
    {
        if (LeavesOut(index, values)) return;
        RemoveEntry(index, values, rowId);
    }

    /// <summary>
    /// Removes a row's entry from the index. Descends to the entry's leaf, drops it, and rewrites the leaf.
    /// No rebalancing of an underfull leaf, and a stale separator (if the removed entry was a leaf's maximum)
    /// stays a valid upper bound, so later descents still route correctly — matching Access's lazy delete. A
    /// leaf the delete leaves <b>empty</b> is the exception: Access takes it out of the tree, and so does this
    /// (see <see cref="Unlink"/>).
    /// </summary>
    public void RemoveEntry(IndexDef index, object?[] values, RowId rowId)
    {
        byte[] key = IndexKeyCodec.Encode(index.Columns, values);
        int pointer = rowId.Packed;

        List<int> path = Descend(index.RootPage, WithTrailer(key, pointer));
        int leafPage = path[^1];
        ParsedIndexPage page = ReadMutablePage(leafPage, PageType.LeafIndexPage);
        List<Entry> entries = page.Entries;

        int idx = LowerBound(entries, key);
        while (idx < entries.Count && CompareBytes(entries[idx].Key, key) == 0 && entries[idx].Trailer != pointer) idx++;
        // The key is built from the row's own stored values, so a missing entry is an index that disagrees with its
        // table: damage, which ACE refuses too ("The search key was not found in any record.", measured).
        if (idx == entries.Count || entries[idx].Trailer != pointer || CompareBytes(entries[idx].Key, key) != 0)
            throw new InvalidDataException(
                $"Index '{index.Name}': entry for row {rowId.Page}:{rowId.Row} was not found on leaf {leafPage}.");
        entries.RemoveAt(idx);

        // Removing only shrinks the page, so Build never overflows. The page keeps the prefix length it was
        // already stored at: ACE re-compresses a leaf only when it must (see InsertIntoLeaf), and a delete
        // never must. Letting Build pick the largest prefix now available instead repacks entries ACE left
        // alone — measured as a 4-byte-shorter live region on every leaf a cascading delete touched.
        // Dropping an entry can only keep or widen what the rest share, so the stored length stays valid. It keeps
        // it down to one entry, and is written even when emptied, before it leaves the tree (measured: a range
        // DELETE leaves a leaf at prefix 3 with one entry, and an emptied one, freed, holding none at prefix 3). An
        // emptied leaf that stays in the tree — only the root does — is an empty index page, which carries no prefix.
        WriteOrThrow(leafPage,
            Build(PageType.LeafIndexPage, page.Previous, page.Next, tail: 0, level: 0, entries, page.Compressed,
                new Standing(_channel.ReadPageShared(leafPage), entries.Count + 1, page.Compressed, Before: idx, After: entries.Count - idx)),
            parsed: entries.Count > 0 ? page : null);
        if (entries.Count == 0 && !Unlink(index, path, path.Count - 1, page.Previous, page.Next, PageType.LeafIndexPage))
            WriteOrThrow(leafPage, Build(PageType.LeafIndexPage, page.Previous, page.Next, tail: 0, level: 0, entries, 0));
    }

    /// <summary>
    /// Takes the page at <paramref name="level"/> of <paramref name="path"/> — a leaf whose last entry has just
    /// been removed, or a node whose last child has just left — out of the tree: past it in its level's sibling
    /// chain, its pointer gone from the parent node, and the page itself back to the allocator. A leaf is written
    /// empty by the caller first, a node with its child-tail cleared by the call for the child it lost. Returns
    /// false for the root, which has to stay.
    /// </summary>
    /// <remarks>
    /// <para>This is what ACE does (§10.4d). Measured on a two-leaf tree whose low leaf was emptied by a range
    /// delete: the surviving leaf comes back with <c>prev = 0</c>, the node keeps only its child-tail pointer with
    /// no separator entries left — at the prefix it was stored at — and the emptied page is no longer reachable
    /// from the root.</para>
    /// <para>A page that is its parent's <b>only</b> remaining child takes the parent with it: the parent is written
    /// with child-tail 0 and leaves its own parent the same way, its neighbours' links closing over it. When that
    /// parent is the root, the root has nothing left under it and becomes an empty leaf.</para>
    /// </remarks>
    private bool Unlink(IndexDef index, List<int> path, int level, int previous, int next, PageType type)
    {
        if (level == 0) return false;

        int pageNumber = path[level];
        int parentPage = path[level - 1];
        CheckedPage parent = ReadMutationPage(parentPage, PageType.IntermediateIndexPage);
        (List<Entry> entries, int tail) = Parse(parent);

        bool parentLeaves = false;
        int slot = entries.FindIndex(e => e.Trailer == pageNumber);
        if (slot >= 0)
        {
            entries.RemoveAt(slot);
        }
        else if (tail == pageNumber && entries.Count > 0)
        {
            // The tail has no key bound of its own, so the last separator's child takes its place and that
            // separator's key — an upper bound on the page now leaving — goes with it.
            tail = entries[^1].Trailer;
            entries.RemoveAt(entries.Count - 1);
        }
        else if (tail == pageNumber)
        {
            // Its only child: the node is written once more with no child at all, as an emptied leaf is written
            // holding no entry, and then leaves the tree itself (measured).
            tail = 0;
            parentLeaves = true;
        }
        else
        {
            throw new InvalidDataException(
                $"Index '{index.Name}': node {parentPage} does not point at page {pageNumber}.");
        }

        if (previous != 0)
            SetSiblingLink(previous, _channel.Format.IndexNextPageOffset, next, type);
        if (next != 0)
            SetSiblingLink(next, _channel.Format.IndexPrevPageOffset, previous, type);

        // Dropping a pointer only shrinks the node, so Build never overflows, and the node keeps its prefix as a
        // leaf does on a delete (see RemoveEntry) — even with no entry left, as ACE stores it.
        WriteOrThrow(parentPage, Build(PageType.IntermediateIndexPage, parent.Previous, parent.Next, tail,
            level: path.Count - level, entries, parent.CompressedByteCount));
        ReleaseIndexPage(index, pageNumber);

        if (parentLeaves && !Unlink(index, path, level - 1, parent.Previous, parent.Next, PageType.IntermediateIndexPage))
            EmptyRoot(parentPage);
        return true;
    }

    /// <summary>A page leaves the index the way <see cref="AllocateIndexPage"/> brought it in: its bit out of the
    /// index's own pages map, then released — held until this handle closes, the route ACE takes for a freed
    /// page. Its bytes are left as they were.</summary>
    private void ReleaseIndexPage(IndexDef index, int page)
    {
        _usageMaps.CatchUpWith(index.UsageMap, page);
        _usageMaps.SetBit(index.UsageMap.Row, index.UsageMap.Page, page, set: false);
        _allocator.Release(page);
    }

    /// <summary>
    /// Empties <paramref name="index"/> the way ACE does for a <c>DELETE</c> with no <c>WHERE</c> (page-09): no
    /// entry is removed — every page but the root is released as it stands, and the root becomes an empty leaf
    /// over its old entry bytes (§10.4c), a node root included. Measured by whole-file diff
    /// (<c>WholeFileParityProbeTest</c>) over two-level and single-leaf trees.
    /// </summary>
    internal void Empty(IndexDef index)
    {
        if (index.RootPage <= 0) return;
        if (index.UsageMap.Page != 0)
            foreach (int page in new UsageMap(_channel, _table).PagesInMap(index.UsageMap.Row, index.UsageMap.Page).ToList())
                if (page != index.RootPage) ReleaseIndexPage(index, page);

        EmptyRoot(index.RootPage);
    }

    /// <summary>Makes the root an empty leaf over its old entry bytes (§10.4c) — what <see cref="Empty"/> leaves,
    /// and what a root node becomes when the last page under it leaves the tree (see <see cref="Unlink"/>).</summary>
    private void EmptyRoot(int rootPage)
    {
        JetFormatBase format = _channel.Format;
        _channel.LockForUpdate(rootPage);   // before it is read
        byte[] root = _channel.ReadPage(rootPage).Span.ToArray();
        EmptyLeaf(format, _table.DefinitionPage).AsSpan(0, format.IndexEntryDataOffset).CopyTo(root);
        _channel.WritePage(rootPage, root);
    }

    internal static bool HasNullKey(IndexDef index, object?[] values) => NullKeyColumn(index, values) is not null;

    /// <summary>The first of the index's columns the row is Null in, or null when it is Null in none. Looped, as
    /// <see cref="LeavesOut"/> is, because every index of the table asks it for every row written.</summary>
    internal static ColumnDef? NullKeyColumn(IndexDef index, object?[] values)
    {
        for (int i = 0; i < index.Columns.Count; i++)
            if (values[index.Columns[i].Column.Index] is null or DBNull) return index.Columns[i].Column;
        return null;
    }

    /// <summary>Whether <paramref name="index"/> is over any of <paramref name="columns"/>.</summary>
    internal static bool HoldsAny(IndexDef index, IReadOnlySet<int> columns)
    {
        for (int i = 0; i < index.Columns.Count; i++)
            if (columns.Contains(index.Columns[i].Column.Index)) return true;
        return false;
    }

    /// <summary>Whether <paramref name="index"/> leaves the row out: a WITH IGNORE NULL index does not hold a key
    /// whose every column is Null. A key with only some columns Null is held and counted like any other (verified
    /// vs ACE). Uniqueness exempts a key with a Null in any column instead — that is <see cref="HasNullKey"/>.</summary>
    internal static bool LeavesOut(IndexDef index, object?[] values)
    {
        if (!index.IgnoreNulls) return false;
        for (int i = 0; i < index.Columns.Count; i++)
            if (values[index.Columns[i].Column.Index] is not (null or DBNull)) return false;
        return true;
    }

    /// <summary>Descends to the leaf that should hold the key, recording the path from the root — the descent of a
    /// write, which locks each page of the path before it reads it, as ACE does: the root and the leaf exclusively
    /// (<see cref="PageChannel.LockOnTheWay"/>), a node between them with the user's shared byte
    /// (<see cref="JetLockPurpose.IndexNode"/>).</summary>
    private List<int> Descend(int rootPage, byte[] fullKey)
    {
        var path = new List<int>();
        Descend(rootPage, fullKey, path);
        return path;
    }

    /// <summary>Counts one more leaf of a chain walk, and says whether the walk can still be a chain: it cannot
    /// visit more leaves than the file has pages, so one that tries is going round a loop. Counting catches the
    /// loop as surely as a set of the leaves visited did, without the set a seek allocated every time.</summary>
    private bool InLeafChain(ref int steps) => ++steps <= _channel.PageCount;

    /// <summary>The deepest a real B-tree can be. A node holds at least two children, and a file of at most 2 GB
    /// has at most 2^20 pages even at 2 KB each, so no tree is 21 levels deep; this leaves room to spare.</summary>
    private const int MaxDepth = 64;

    /// <summary>Descends to the leaf that should hold the key, returning it, and recording the path from the
    /// root in <paramref name="path"/> when there is one — a seek needs only the leaf. With
    /// <paramref name="referencedKey"/>, the seek of a child row's check, each page is locked with this user's shared
    /// byte before it is read (<see cref="Seek"/>).</summary>
    /// <remarks>A descent that goes on past <see cref="MaxDepth"/> is circling through a corrupt node. Counting
    /// levels catches that as surely as remembering every page visited did, without a set allocated per seek —
    /// which an index-nested-loop join does once for every outer row.</remarks>
    private int Descend(int rootPage, byte[] fullKey, List<int>? path, bool referencedKey = false)
    {
        int pageNumber = rootPage;
        for (int depth = 0; ; depth++)
        {
            if (depth > MaxDepth)
                throw new InvalidDataException($"Index descent contains a cycle at page {pageNumber}.");
            if (path is not null)
            {
                path.Add(pageNumber);
                // The root and the leaf exclusively; a node between them with the shared byte, which a write of it
                // then takes the exclusive lock on top of (measured, a four-level index: locking.md §6.3).
                if (depth == 0 || ReadIndexPage(pageNumber).Type == PageType.LeafIndexPage) _channel.LockOnTheWay(pageNumber);
                else _channel.Locks.LockPage(pageNumber, JetLockPurpose.IndexNode, out _);
            }
            else if (referencedKey) _channel.Locks.LockPage(pageNumber, JetLockPurpose.ReferencedKey, out _);
            ParsedIndexPage page = ReadIndexPage(pageNumber);
            if (page.Type == PageType.LeafIndexPage) return pageNumber;
            if (page.Type != PageType.IntermediateIndexPage)
                throw new InvalidDataException($"Index descent reached non-index page {pageNumber}.");

            int slot = LowerBound(page.Entries, fullKey);
            pageNumber = slot < page.Entries.Count ? page.Entries[slot].Trailer : page.Tail;
        }
    }

    /// <summary>An index page decoded: its type, entries, node child-tail, and the leaf header fields a
    /// rewrite of the page has to carry forward (previous/next links and the stored prefix length).</summary>
    private sealed record ParsedIndexPage(
        PageType Type, int Owner, List<Entry> Entries, int Tail, int Next, int Previous, int Compressed);

    /// <summary>Reads an index page as decoded entries, served from the channel's parsed-page cache on a repeat
    /// visit — a B-tree descent re-reads its root/internal pages on every seek, so caching the decode (not just
    /// the bytes) removes both the page copy and the entry decode. A cached parse is dropped whenever the bytes
    /// change (any channel) or the page is evicted, so a hit is always consistent with the bytes.</summary>
    private ParsedIndexPage ReadIndexPage(int pageNumber)
    {
        if (_channel.TryGetParsedPage(pageNumber, out object? cached) && cached is ParsedIndexPage hit)
        {
            if (hit.Owner != _table.DefinitionPage)
                throw new InvalidDataException(
                    $"Index page {pageNumber} belongs to TDEF {hit.Owner}, not TDEF {_table.DefinitionPage}.");
            return hit;
        }

        CheckedPage page = Read(_channel, pageNumber, _table.DefinitionPage);
        (List<Entry> entries, int tail) = Parse(page);
        var parsed = new ParsedIndexPage(
            page.Type, page.Owner, entries, tail, page.Next, page.Previous, page.CompressedByteCount);
        _channel.SetParsedPage(pageNumber, parsed);
        return parsed;
    }

    /// <summary>
    /// The decoded page a read-modify-write is about to rewrite, with an <b>owned</b> entry list the caller may
    /// mutate. Serves the parse the descent just made rather than reading and decoding the page a second time.
    /// </summary>
    /// <remarks>
    /// <para>Every insert descends to its leaf and then rewrites it, and the two steps each parsed the page —
    /// decoding a fresh <c>byte[]</c> for every entry on it, twice. This reuses the first parse.</para>
    /// <para>The list is <b>copied</b> before it is handed over, because the cached parse is shared with every
    /// other reader of the file and <see cref="PageChannel.SetParsedPage"/>'s contract forbids mutating it. The
    /// copy is shallow, which is the point: <see cref="Entry"/> is an immutable struct holding a reference to
    /// its key, so copying the list shares the key arrays and allocates one array of structs instead of one
    /// array per entry. Keys are never written through, only read by <see cref="Build"/>.</para>
    /// <para>This does not weaken the revalidation the write paths perform (§10.2). A cached parse exists only
    /// while the bytes behind it are unchanged — any write, from any channel, drops it, and a page buffered in
    /// an open transaction's overlay is never served — so a hit carries the same guarantee a re-read would, and
    /// the type and owner recorded in it are checked exactly as before.</para>
    /// </remarks>
    private ParsedIndexPage ReadMutablePage(int pageNumber, PageType expectedType)
    {
        ParsedIndexPage parsed = ReadIndexPage(pageNumber);
        if (parsed.Type != expectedType)
            throw new InvalidDataException(
                $"Index mutation expected page {pageNumber} to be {expectedType}, but found {parsed.Type}.");

        // Room for the one entry InsertIntoLeaf inserts: copied at its exact size, the list doubled its array on that
        // insert — about 19 KB per index per row on a full leaf, a fifth of everything an insert allocated.
        var entries = new List<Entry>(parsed.Entries.Count + 1);
        entries.AddRange(parsed.Entries);
        return parsed with { Entries = entries };
    }

    private void InsertIntoLeaf(IndexDef index, List<int> path, byte[] key, int pointer)
    {
        int leafPage = path[^1];
        ParsedIndexPage page = ReadMutablePage(leafPage, PageType.LeafIndexPage);
        List<Entry> entries = page.Entries;

        // Insert in key order (key then pointer tiebreaker) — the full leaf key is key ++ pointer. Compared
        // without materialising each entry's concatenation. The decoded page is already checked for order,
        // so locate the first equal-or-greater full key with a binary search.
        byte[] fullKey = WithTrailer(key, pointer);
        int pos = 0, end = entries.Count;
        while (pos < end)
        {
            int middle = pos + (end - pos) / 2;
            if (CompareWithTrailer(entries[middle].Key, entries[middle].Trailer, fullKey) < 0) pos = middle + 1;
            else end = middle;
        }
        entries.Insert(pos, new Entry(key, pointer));

        // ACE compresses a leaf only when it has to, and splits only when compressing is not enough. A page
        // starts uncompressed and stores whole keys; when the next entry will not fit, the shared prefix is
        // computed and the page rewritten IN PLACE, which typically frees most of it; filling then continues
        // at the shorter size; and only when the compressed page fills does it split. Watching a sequential
        // load shows the cycle twice — a leaf reaching 400 entries at 9 bytes each with 16 bytes left, then
        // reading 410 entries at 6 bytes with 1153 free, then splitting at 602 (see §10.3).
        //
        // Rebuilding at the largest available prefix on every write instead would be smaller, but it is not
        // what ACE writes, and the tail page of a sequential load is the visible difference.
        int share = Share(entries);
        int keep = Math.Min(page.Compressed, share);            // the new key may not share the old prefix
        var standing = new Standing(_channel.ReadPageShared(leafPage), entries.Count - 1, page.Compressed,
            Before: pos, After: entries.Count - 1 - pos);

        // Except that a new maximum the page cannot keep its prefix for starts a page of its own: ACE splits rather
        // than store the page at the shorter prefix, though it would fit (measured: a leaf of one key at prefix 7,
        // given the next key, keeps its entries at 7 and the new key goes right).
        if ((pos < entries.Count - 1 || share >= page.Compressed)
            && Build(PageType.LeafIndexPage, page.Previous, page.Next, tail: 0, level: 0, entries, keep, standing) is { } asIs)
        {
            _channel.WritePage(leafPage, KeepTail(leafPage, asIs), AsBuilt(page, entries, keep));
            return;
        }

        if (share > keep
            && Build(PageType.LeafIndexPage, page.Previous, page.Next, tail: 0, level: 0, entries, share)
                is { } compressed)
        {
            _channel.WritePage(leafPage, KeepTail(leafPage, compressed), AsBuilt(page, entries, share));
            return;
        }

        // Where to cut. Splitting down the middle is right when keys arrive all over the range, because the
        // lower half's free space is room for the next key near it. When the new entry is the page's MAXIMUM
        // it is waste instead: nothing sorts below a maximum, so half the page is stranded for ever. ACE
        // splits at the right edge in that case — the page stays full and the new entry starts a fresh one —
        // which is why a sequentially loaded index of ACE's packs its leaves to capacity and LibRed's used to
        // settle near half (see docs/format/page-03-04-index-btree.md §10.5 for the measured comparison).
        //
        // AutoNumber and identity keys are ascending by construction, so this is the ordinary case. The
        // condition cannot fire on a random insert, which is why the general behaviour is unchanged.
        //
        // Compressing did not make room, but ACE still compresses first: the page's old entries are rewritten
        // in place at the prefix they share, and the split is made over that. It shows past each half's live
        // end, where the compressed entries stand. The left half then stays at that prefix — unless the new
        // entry became its first, when ACE writes it whole. (A new first entry that does not split the page
        // keeps the prefix: verified both ways.)
        var old = new List<Entry>(entries);
        old.RemoveAt(pos);
        int oldShare = Share(old);
        int stored = Math.Max(page.Compressed, oldShare);
        if (oldShare > page.Compressed)
            WriteOrThrow(leafPage, Build(PageType.LeafIndexPage, page.Previous, page.Next, 0, 0, old, oldShare));

        // Everywhere else ACE cuts that compressed page at its byte midpoint — every old entry that STARTS before
        // it stays left, so the entry straddling it does too — and the new entry joins whichever half its key
        // falls in. A key landing below the cut therefore leaves one MORE entry behind than a key landing on or
        // above it. With equal entries that is the old entries halved, the odd one left: a 17-entry leaf keeps
        // 10 for a key at any position from 1 to 8 and 9 from 9 to 16, and a 602-entry one keeps 302 for a key at
        // 1 or 50 and 301 at 301, 302 or 400. It is bytes, not entries, when keys differ in length: a 91-entry
        // leaf of 38- to 40-byte entries keeps 45, not 46. A new FIRST entry is the exception: then the entries
        // including it are halved by count, rounding up — 9 of 18, 302 of 603 — but no more stay left than fit
        // there whole, which is how that half is written: a leaf of one duplicated key, compressed to two bytes an
        // entry, keeps 401 of 1,805 (§10.5).
        int splitAt;
        if (pos == entries.Count - 1) splitAt = entries.Count - 1;
        else if (pos == 0)
        {
            splitAt = (entries.Count + 1) / 2;
            long keyBytes = entries.Take(splitAt).Sum(e => (long)e.Key.Length);
            while (!LeafFits(splitAt, keyBytes, 0)) keyBytes -= entries[--splitAt].Key.Length;
        }
        else
        {
            long total = -(long)stored * (old.Count - 1);
            int trailerSize = _channel.Format.IndexEntryTrailerSize;
            foreach (Entry e in old) total += e.Key.Length + trailerSize;
            int oldLeft = 0;
            for (long start = 0; oldLeft < old.Count && start * 2 < total; oldLeft++)
                start += old[oldLeft].Key.Length + trailerSize - (oldLeft == 0 ? 0 : stored);
            splitAt = pos < oldLeft ? oldLeft + 1 : oldLeft;
        }

        SplitAndPropagate(index, path, path.Count - 1, entries, PageType.LeafIndexPage,
            page.Previous, page.Next, splitAt, leftPrefix: pos == 0 ? 0 : stored, newFirst: pos == 0);
    }

    /// <summary>
    /// Splits the (leaf or node) page at <paramref name="level"/> into two, writes both, then promotes a
    /// separator into the parent — splitting parents in turn, or turning the root into the node over both halves.
    /// </summary>
    /// <param name="index">The index whose tree is being split.</param>
    /// <param name="path">The pages from the root down to the one being split, one per level.</param>
    /// <param name="level">Which entry of <paramref name="path"/> is the page to split.</param>
    /// <param name="entries">That page's entries, in key order, including the one just inserted.</param>
    /// <param name="type">Leaf or node — what the two halves are written as.</param>
    /// <param name="prev">The split page's left sibling, for the leaf chain.</param>
    /// <param name="next">Its right sibling.</param>
    /// <param name="splitAt">How many entries stay on the left page; negative for the default half. A leaf split
    /// always sets it (see InsertIntoLeaf); a node split sets it for its right-edge case (see InsertSeparator),
    /// where the entry at <paramref name="splitAt"/> is the one promoted.</param>
    /// <param name="leftPrefix">The prefix a leaf's left half is written at; null for the largest available,
    /// which is what the right half and a node's halves are written at.</param>
    /// <param name="newFirst">Whether the entry just inserted is a leaf's first.</param>
    private void SplitAndPropagate(IndexDef index, List<int> path, int level, List<Entry> entries,
        PageType type, int prev, int next, int splitAt = -1, int? leftPrefix = null, bool newFirst = false)
    {
        // The root never moves: when it splits, both halves go to new pages, left first, and the root page is
        // rewritten as the node over them — so the index-data block's root pointer stays as it is. The left half
        // is the root's page carried over, so what lies past its live end is what the root held there.
        bool leaf = type == PageType.LeafIndexPage;
        int leftPage = level == 0 ? AllocateIndexPage(index, leaf) : path[level];
        int rightPage = AllocateIndexPage(index, leaf);
        int nodeLevel = path.Count - 1 - level; // height above the leaves of the page being split

        byte[] promoted;
        if (type == PageType.LeafIndexPage)
        {
            // The left page always fits: at worst it is the page as it stood before the insert that
            // overflowed it, and that fitted.
            int mid = splitAt < 0 ? entries.Count / 2 : splitAt;
            var left = entries.GetRange(0, mid);
            var right = entries.GetRange(mid, entries.Count - mid);
            promoted = WithTrailer(left[^1].Key, left[^1].Trailer); // left's max full key

            // Right first, so both halves read the page as it stood: the right half takes its dead bytes from it
            // when the new entry became the left half's first, a new page's zeros otherwise (verified both ways).
            WriteOrThrow(rightPage, Build(type, leftPage, next, tail: 0, nodeLevel, right),
                tailFrom: newFirst ? path[level] : null);
            WriteOrThrow(leftPage, Build(type, prev, rightPage, tail: 0, nodeLevel, left, leftPrefix),
                tailFrom: path[level]);
        }
        else
        {
            // Node split: the middle entry's key is promoted; its child becomes the left node's tail.
            int mid = splitAt < 0 ? entries.Count / 2 : splitAt;
            Entry middle = entries[mid];
            var left = entries.GetRange(0, mid);
            var right = entries.GetRange(mid + 1, entries.Count - mid - 1);
            promoted = middle.Key;
            int oldTail = _splitTail;

            byte[] leftBytes = KeepTail(path[level], Build(type, prev, rightPage, tail: middle.Trailer, nodeLevel, left)
                ?? throw new NotSupportedException("An index node still overflows after a split."));
            LeaveMiddleBehind(leftBytes, prev, rightPage, nodeLevel, left, middle);
            _channel.WritePage(leftPage, leftBytes);
            WriteOrThrow(rightPage, Build(type, leftPage, next, tail: oldTail, nodeLevel, right));
        }
        if (next != 0) SetSiblingLink(next, _channel.Format.IndexPrevPageOffset, rightPage, type); // the old next page's back-link

        if (level == 0)
        {
            // The root split: the root becomes the node [promoted -> left] with the right page as its tail. Its
            // bytes past the new live end stay as they were, as on any rewrite of a page in place.
            WriteOrThrow(path[0], Build(PageType.IntermediateIndexPage, 0, 0, tail: rightPage, nodeLevel + 1,
                [new Entry(promoted, leftPage)]));
            return;
        }

        InsertSeparator(index, path, level - 1, leftPage, promoted, rightPage);
    }

    /// <summary>Inserts a promoted separator into the parent node; repoints the old child to the new right
    /// page and splits the parent if it overflows.</summary>
    private void InsertSeparator(IndexDef index, List<int> path, int level, int oldChild, byte[] promoted, int newRight)
    {
        int parentPage = path[level];
        CheckedPage page = ReadMutationPage(parentPage, PageType.IntermediateIndexPage);
        (List<Entry> entries, int tail) = Parse(page);

        // The old child's pointer is repointed first, so the page ACE compresses in place when the separator
        // does not fit already carries it (see below).
        int slot = entries.FindIndex(e => e.Trailer == oldChild);
        if (slot >= 0) entries[slot] = entries[slot] with { Trailer = newRight };
        else tail = newRight; // oldChild was the tail
        var old = new List<Entry>(entries);
        entries.Insert(slot >= 0 ? slot : entries.Count, new Entry(promoted, oldChild));

        // A node fills, compresses and splits exactly as a leaf does (see InsertIntoLeaf).
        int parentLevel = path.Count - 1 - level;
        int share = Share(entries);
        int keep = Math.Min(page.CompressedByteCount, share);
        if (Build(PageType.IntermediateIndexPage, page.Previous, page.Next, tail, parentLevel, entries, keep)
            is { } asIs)
        {
            _channel.WritePage(parentPage, KeepTail(parentPage, asIs));
            return;
        }

        if (share > keep
            && Build(PageType.IntermediateIndexPage, page.Previous, page.Next, tail, parentLevel, entries, share)
                is { } compressed)
        {
            _channel.WritePage(parentPage, KeepTail(parentPage, compressed));
            return;
        }

        // As a leaf does, the full node is compressed in place before it splits (see InsertIntoLeaf).
        int oldShare = Share(old);
        if (oldShare > page.CompressedByteCount)
            WriteOrThrow(parentPage,
                Build(PageType.IntermediateIndexPage, page.Previous, page.Next, tail, parentLevel, old, oldShare));

        // A node has a right-edge split too: when the new separator is its last entry — the child that split was
        // the tail, as on every split of an ascending load — the left node keeps every old entry but the last,
        // that one is promoted, and the new separator starts the right node alone (verified vs ACE: a node of 16
        // separators taking a 17th is cut 15, promote 1, 1). Anywhere else it is cut in the middle.
        _splitTail = tail;
        SplitAndPropagate(index, path, level, entries, PageType.IntermediateIndexPage, page.Previous, page.Next,
            splitAt: slot < 0 ? entries.Count - 2 : -1);
    }

    private int _splitTail; // carries a node's tail into SplitAndPropagate

    /// <summary>
    /// The parse of a leaf <see cref="Build"/> has just made from <paramref name="entries"/> at
    /// <paramref name="prefix"/>, with <paramref name="read"/>'s links: what decoding the written page gives, so the
    /// write can hand it to the channel rather than have the next insert into the leaf decode every entry again.
    /// </summary>
    /// <remarks>Consecutive inserts mostly land on one leaf, and each write dropped the parse the next one needed:
    /// re-decoding the leaf — hundreds of entries, an array each — was two-fifths of what an insert allocated.
    /// Every field is what Build writes: the leaf's own owner, no child tail, and a prefix of 0 for a lone entry.
    /// The entry list becomes the shared parse, so the caller must not touch it again.
    /// <c>CachedParseMatchesPage</c> is the check that the two agree.</remarks>
    private ParsedIndexPage AsBuilt(ParsedIndexPage read, List<Entry> entries, int prefix) =>
        read with
        {
            Type = PageType.LeafIndexPage,
            Owner = _table.DefinitionPage,
            Entries = entries,
            Tail = 0,
            Compressed = entries.Count <= 1 ? 0 : prefix,
        };

    /// <summary>Whether the parse cached for <paramref name="pageNumber"/> is exactly what decoding the page's bytes
    /// gives now — the invariant <see cref="AsBuilt"/> relies on — or null when no parse of one of this table's
    /// index pages is cached there. For tests.</summary>
    internal bool? CachedParseMatchesPage(int pageNumber)
    {
        if (!_channel.TryGetParsedPage(pageNumber, out object? cached) || cached is not ParsedIndexPage hit
            || hit.Owner != _table.DefinitionPage)
            return null;
        CheckedPage page = Read(_channel, pageNumber, _table.DefinitionPage);
        (List<Entry> entries, int tail) = Parse(page);
        return hit.Type == page.Type && hit.Owner == page.Owner && hit.Tail == tail
            && hit.Next == page.Next && hit.Previous == page.Previous && hit.Compressed == page.CompressedByteCount
            && hit.Entries.Count == entries.Count
            && hit.Entries.Zip(entries).All(p => p.First.Trailer == p.Second.Trailer
                && p.First.Key.AsSpan().SequenceEqual(p.Second.Key));
    }

    /// <summary>Parses a checked page's entries, decompressing their shared prefix.</summary>
    private static (List<Entry> Entries, int Tail) Parse(CheckedPage page)
    {
        var entries = new List<Entry>(page.EntryRanges.Count);
        foreach ((byte[] key, int trailer) in DecodeEntries(page))
            entries.Add(new Entry(key, trailer));
        return (entries, page.Tail);
    }

    /// <summary>Revalidates a page immediately before mutation, closing the gap between B-tree descent and
    /// the final read-modify-write operation.</summary>
    private CheckedPage ReadMutationPage(int pageNumber, PageType expectedType)
    {
        CheckedPage page = Read(_channel, pageNumber, _table.DefinitionPage);
        if (page.Type != expectedType)
            throw new InvalidDataException(
                $"Index mutation expected page {pageNumber} to be {expectedType}, but found {page.Type}.");
        return page;
    }

    /// <summary>Builds a page from entries; null if they overflow the page. Leaf and node pages alike are
    /// prefix-compressed at the length the caller gives, and a node carries its height above the leaves at
    /// <see cref="JetFormatBase.IndexLevelOffset"/>, matching what Access writes. (An isolation test showed a node's height is not
    /// required — Access reads a node with <c>0x1A=0</c> just fine; it is kept purely for byte-faithfulness. The
    /// one hard requirement is a <b>leaf's</b> <c>0x1A=0</c> and the leaf-chain offsets at <c>0x0C</c>/<c>0x10</c>.)</summary>
    /// <param name="type">Leaf or node.</param>
    /// <param name="prev">The page's left sibling at the same level.</param>
    /// <param name="next">Its right sibling.</param>
    /// <param name="tail">The page's trailing pointer — a node's rightmost child.</param>
    /// <param name="level">A node's height above the leaves; 0 on a leaf.</param>
    /// <param name="entries">The entries to write, in key order.</param>
    /// <param name="prefix">The shared-prefix length to store the entries at. Null computes the largest
    /// available, which is what a split writes. It must not exceed what the entries actually share.</param>
    /// <param name="standing">What of a page being rewritten still holds; default for nothing.</param>
    private byte[]? Build(PageType type, int prev, int next, int tail, int level, List<Entry> entries,
        int? prefix = null, Standing standing = default) =>
        BuildPage(_channel.Format, _table.DefinitionPage, type, prev, next, tail, level, entries, prefix, standing);

    /// <summary>The entries a rewrite leaves as they are: the first <paramref name="Before"/> and the last
    /// <paramref name="After"/> of the <paramref name="Count"/> on <paramref name="Page"/>, stored there at the prefix
    /// <paramref name="Compressed"/>. <see cref="Build"/> copies their bytes and writes only the rest — writing every
    /// entry again was nearly half of what an insert took.</summary>
    private readonly record struct Standing(PageBuffer Page, int Count, int Compressed, int Before, int After);

    /// <summary>An empty leaf — a new index's root, owned by the table at <paramref name="owner"/>.</summary>
    internal static byte[] EmptyLeaf(JetFormatBase format, int owner) =>
        BuildPage(format, owner, PageType.LeafIndexPage, prev: 0, next: 0, tail: 0, level: 0, [])!;

    /// <summary><see cref="Build"/> for a page owned by the table at <paramref name="owner"/>.</summary>
    private static byte[]? BuildPage(JetFormatBase format, int owner, PageType type, int prev, int next, int tail,
        int level, List<Entry> entries, int? prefix = null, Standing standing = default)
    {
        int pageSize = format.PageSize;
        var page = new byte[pageSize];
        PageHeader.WriteType(page, type);
        page[format.IndexLevelOffset] = (byte)level; // 0 on a leaf; the node's height above the leaves otherwise
        WriteInt32Le(page, format.IndexOwnerOffset, owner);
        WriteInt32Le(page, format.IndexPrevPageOffset, prev);
        WriteInt32Le(page, format.IndexNextPageOffset, next);
        WriteInt32Le(page, format.IndexChildTailOffset, tail);

        // The caller chooses, for a node as for a leaf: see InsertIntoLeaf for when a page is compressed at all, and
        // RemoveEntry for a page that keeps its prefix down to one entry or none (measured). Left to Share, a single
        // entry has no common-prefix compression — ACE writes 0 here (the whole key with itself would otherwise
        // "compress" to its full length, which ACE does not do for one entry).
        int compress = prefix ?? (entries.Count <= 1 ? 0 : Share(entries));
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(format.IndexCompressedByteCountOffset, 2), (ushort)compress);

        // Nothing stands at another prefix, and an entry that becomes the page's first, or stops being it, is stored
        // differently: the first whole, every other less the prefix.
        (int before, int after) = standing.Compressed == compress ? (standing.Before, standing.After) : (0, 0);
        if (compress > 0 && after > 0 && (after == entries.Count) != (after == standing.Count)) after--;

        int pos = format.IndexEntryDataOffset;
        Span<byte> trailer = stackalloc byte[format.IndexEntryTrailerSize];
        // Bit k of the entry mask ends an entry at offset k of the entry-data region.
        Span<byte> entryMask = page.AsSpan(format.IndexEntryMaskOffset, format.IndexEntryDataOffset - format.IndexEntryMaskOffset);
        if (!Stand(0, before)) return null;
        for (int i = before; i < entries.Count - after; i++)
        {
            // The prefix covers the entry WHOLE — key ++ trailer — so where many rows share a key it reaches
            // past the key into the row pointer, and what is stored is the tail of that concatenation. ACE
            // writes leaves this way and DecodeEntries reads them back the same way; taking
            // the tail of the key alone throws on exactly those pages.
            Entry e = entries[i];
            int skip = i == 0 ? 0 : compress;
            int keySkip = Math.Min(skip, e.Key.Length);
            int trailerSkip = skip - keySkip;
            int len = e.Key.Length - keySkip + trailer.Length - trailerSkip;
            if (pos + len > pageSize) return null; // overflow

            BinaryPrimitives.WriteInt32BigEndian(trailer, e.Trailer);
            e.Key.AsSpan(keySkip).CopyTo(page.AsSpan(pos));
            trailer[trailerSkip..].CopyTo(page.AsSpan(pos + e.Key.Length - keySkip));
            pos += len;

            BitmapBits.Set(entryMask, pos - format.IndexEntryDataOffset, true);
        }
        if (!Stand(standing.Count - after, after)) return null;

        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(format.IndexFreeSpaceOffset, 2), (ushort)(pageSize - pos));
        return page;

        // Copies count entries of the standing page, from its entry first on, with their marks; false when they overflow.
        bool Stand(int first, int count)
        {
            if (count == 0) return true;
            int maskOffset = format.IndexEntryMaskOffset, dataOffset = format.IndexEntryDataOffset;
            ReadOnlySpan<byte> marks = standing.Page.Slice(maskOffset, dataOffset - maskOffset);
            int from = first == 0 ? 0 : BitmapBits.SetBitAfter(marks, first - 1);
            int length = BitmapBits.SetBitAfter(marks, first + count - 1) - from;
            if (pos + length > pageSize) return false;
            standing.Page.Slice(dataOffset + from, length).CopyTo(page.AsSpan(pos));
            BitmapBits.Copy(marks, from + 1, length, page.AsSpan(maskOffset, dataOffset - maskOffset), pos - dataOffset + 1);
            pos += length;
            return true;
        }
    }

    /// <summary>Repoints the index-data block's B-tree root — when a new table's foreign-key index is given its
    /// root (a split never moves one) — through <see cref="TableDefinition.WriteIndexTree"/>.</summary>
    /// <remarks>
    /// A wide table's definition spans continuation pages, and the data blocks sit past the column names —
    /// well beyond the first page for a 255-column table. The block is therefore found in the <i>stitched</i>
    /// definition (the absolute coordinate space the descriptors use), and only its bytes are written back,
    /// mapped to whichever pages actually hold them. Nothing changes length, so no re-split is needed.
    /// </remarks>
    internal void UpdateIndexRoot(IndexDef index, int newRoot)
    {
        (byte[] tdef, IReadOnlyList<int> continuations, int block) = LocateIndexBlock(index);
        Span<byte> data = tdef.AsSpan(block, _channel.Format.IndexDataBlockSize);
        TableDefinition.WriteIndexTree(data, _channel.Format, newRoot, index.UsageMap.Row, index.UsageMap.Page);
        _table.WriteIntoDefinition(_channel, continuations, block, data);
        // The root pointer is part of the definition every other handle caches: until they reload it they
        // descend from the old root — by now only a page inside the tree — and an insert through one would
        // split that page as if it were the root and write it over this one.
        _channel.MarkSchemaChanged();
    }

    /// <summary>Walks the stitched definition (stats → column descriptors → column names → data blocks) to
    /// the index's data block, returning the buffer, its continuation pages, and the block's absolute
    /// offset. A wide table's blocks sit past the column names, well beyond the first page.</summary>
    private (byte[] Definition, IReadOnlyList<int> Continuations, int BlockOffset) LocateIndexBlock(IndexDef index)
    {
        (byte[] tdef, IReadOnlyList<int> continuations) = ReadDefinition();
        JetFormatBase format = _channel.Format;
        TableDefinition.Regions regions = TableDefinition.Regions.Of(tdef, format);

        // Bounded like every region before it, because this offset decides where UpdateIndexRoot writes: an
        // ordinal past the blocks would otherwise repoint whatever follows them.
        int block = TableDefinition.CheckedRegionEnd(
            regions.DataBlocks, index.RealIndexOrdinal + 1, format.IndexDataBlockSize, tdef.Length,
            "index-data blocks")
            - format.IndexDataBlockSize;
        return (tdef, continuations, block);
    }

    /// <summary>Allocates a fresh B-tree page for <paramref name="index"/> and records it in the index's own
    /// pages usage map, exactly as Access does — the map then covers every page of the index's B-tree, not
    /// just the root. (Reads use the B-tree's own links, so this is for byte-faithfulness and to feed Access's
    /// own maintenance, not for LibRed's own traversal.) A row's insert works the B-tree's two groups against the
    /// table's data (page-05-usage-maps.md); a build — <paramref name="build"/> — takes its pages in order from the
    /// index's own group, as ACE's CREATE INDEX does (measured).</summary>
    private int AllocateIndexPage(IndexDef index, bool leaf, bool build = false)
    {
        (int Row, int Page)? data = build ? null : _usageMaps.Pointer(_channel.Format.TdefOwnedPagesOffset);
        int page = _allocator.Allocate(index.UsageMap, data: data, leaf: leaf);
        _usageMaps.SetBit(index.UsageMap.Row, index.UsageMap.Page, page, set: true);
        return page;
    }

    /// <summary>Reads the table definition, stitching continuation pages into one contiguous buffer, and
    /// returns the continuation page numbers in chain order.</summary>
    private (byte[] Definition, IReadOnlyList<int> ContinuationPages) ReadDefinition()
    {
        (PageBuffer buffer, IReadOnlyList<int> continuations) =
            TableDefinition.ReadChain(_channel, _table.DefinitionPage);
        return (buffer.Span.ToArray(), continuations);
    }

    /// <summary>Patches one end of a neighbouring page's sibling link — <see cref="JetFormatBase.IndexPrevPageOffset"/>
    /// or <see cref="JetFormatBase.IndexNextPageOffset"/> — without disturbing its entries. A split repairs the back-link of the page
    /// it pushed right, leaf or node; unlinking an emptied leaf repairs both of its neighbours.</summary>
    private void SetSiblingLink(int pageNumber, int offset, int target, PageType type)
    {
        // A neighbour is not on the path the descent locked: it is locked before it is read.
        _channel.LockForUpdate(pageNumber);
        CheckedPage checkedPage = Read(_channel, pageNumber, _table.DefinitionPage);
        if (checkedPage.Type != type)
            throw new InvalidDataException(
                $"Sibling pointer targets page {pageNumber}, a {checkedPage.Type} where a {type} was expected.");
        byte[] page = checkedPage.Buffer.Span.ToArray();
        WriteInt32Le(page, offset, target);
        _channel.WritePage(pageNumber, page);
    }

    /// <param name="pageNumber">The page to write.</param>
    /// <param name="page">The built page; null when its entries overflowed.</param>
    /// <param name="tailFrom">The page whose dead bytes the write carries over — this page itself, unless the
    /// content is moving here from another (a split root's left half).</param>
    /// <param name="parsed">The private entry list and header matching the built page, if already available.</param>
    private void WriteOrThrow(int pageNumber, byte[]? page, int? tailFrom = null, ParsedIndexPage? parsed = null) =>
        _channel.WritePage(pageNumber, KeepTail(tailFrom ?? pageNumber, page ?? throw new NotSupportedException(
            "An index page still overflows after a split (a key wider than half a page).")), parsed);

    /// <summary>
    /// Carries the destination's bytes past the new live end into a freshly built page, because that is what
    /// Access leaves behind.
    /// </summary>
    /// <remarks>
    /// <para><see cref="Build"/> works in a zeroed buffer and fills it only as far as the last entry, so
    /// everything beyond is written back as zeros. ACE instead edits a page in place: it moves the free-space
    /// pointer and lets the bytes the entries used to occupy stand. Measured on an insert that splits three
    /// levels of <c>[Order Details]</c>: on every index page ACE rewrote (both leaves and nodes) the region
    /// past the new live end still held the original bytes, and on the one page it took fresh from the
    /// allocator that region was zero. So the rule is <b>zero-fill on allocation, never clear again</b>.</para>
    /// <para>Only a rewrite of this index's own page qualifies — a page just recycled from somewhere else
    /// still carries the previous owner's type and owner id, and ACE zero-fills that one, which is what
    /// building in a clean buffer already does.</para>
    /// <para>The bytes kept are dead: they sit past the free-space boundary, so no reader reaches them.
    /// Keeping them is for byte-faithfulness with ACE, not for meaning.</para>
    /// </remarks>
    private byte[] KeepTail(int pageNumber, byte[] built) => Merge(built, ImageOf(pageNumber));

    /// <summary>What a rewrite of <paramref name="pageNumber"/> keeps past its live end: the page's bytes when it
    /// is already one of this table's index pages, zeros otherwise (see <see cref="KeepTail"/>).</summary>
    private ReadOnlyMemory<byte> ImageOf(int pageNumber)
    {
        if (pageNumber >= _channel.PageCount) return default;

        // A leaf turning node — the root, when it splits — still counts as the same page rewritten.
        PageBuffer existing = _channel.ReadPageShared(pageNumber);
        if (PageHeader.ReadType(existing.Span) is not (PageType.LeafIndexPage or PageType.IntermediateIndexPage)
            || ReadOwner(existing.Span, _channel.Format) != _table.DefinitionPage)
            return default;
        return existing.Data;
    }

    /// <summary>Carries <paramref name="image"/>'s bytes past <paramref name="built"/>'s live end into it.</summary>
    private byte[] Merge(byte[] built, ReadOnlyMemory<byte> image)
    {
        int liveEnd = LiveEnd(built);
        if (!image.IsEmpty) image.Span[liveEnd..].CopyTo(built.AsSpan(liveEnd));
        return built;
    }

    /// <summary>Stores a split node's promoted middle entry just past its left half's live end, at the page's
    /// prefix: ACE writes it into the page and then ends the page before it.</summary>
    private void LeaveMiddleBehind(byte[] leftBytes, int prev, int right, int level, List<Entry> left, Entry middle)
    {
        int prefix = ReadCompressedByteCount(leftBytes, _channel.Format);
        byte[] withMiddle = Build(PageType.IntermediateIndexPage, prev, right, middle.Trailer, level, [.. left, middle], prefix)!;
        int leftEnd = LiveEnd(leftBytes);
        withMiddle.AsSpan(leftEnd, LiveEnd(withMiddle) - leftEnd).CopyTo(leftBytes.AsSpan(leftEnd));
    }

    /// <summary>Where a built page's entries end: everything past it is free space.</summary>
    private int LiveEnd(byte[] page) =>
        _channel.PageSize - ReadFreeSpace(page, _channel.Format);

    // The trailer is carried as an int and written big-endian (WriteInt32Be), so the helpers below that build or
    // compare key ++ trailer without a page work in sizeof(int); the page layout uses the format's
    // IndexEntryTrailerSize.
    internal static byte[] WithTrailer(byte[] key, int trailer)
    {
        var result = new byte[key.Length + sizeof(int)];
        key.CopyTo(result, 0);
        WriteInt32Be(result, key.Length, trailer);
        return result;
    }

    /// <summary>
    /// Fills an <b>empty</b> index from <paramref name="entries"/>, leaving exactly the pages that inserting them
    /// one at a time in key order would leave, but building a page only when its layout changes rather than
    /// rewriting it for every entry.
    /// </summary>
    /// <param name="index">The empty index to fill.</param>
    /// <param name="entries">(key, row pointer) pairs with a <c>NullKey</c> marker; any order. Sorted here.</param>
    /// <param name="rejectDuplicates">Enforce uniqueness — adjacent equal keys after the sort, null keys exempt
    /// (Jet's uniqueness is over the non-null keys only).</param>
    /// <remarks>
    /// <para>This is what ACE's <c>CREATE INDEX</c> writes: its tree is the incremental one for sorted input,
    /// byte for byte — the root keeps its page, leaves fill uncompressed, are compressed in place when full and
    /// split at the right edge, and the nodes above fill, compress and split the same way, all allocated in the
    /// order those splits happen (verified vs ACE). Sorted input only ever reaches the right edge of the tree,
    /// so the one page per level being filled there — the spine — is all that is held; every page to its left is
    /// finished, and written, when it is split off.</para>
    /// <para>Whether an entry fits is decided by <b>arithmetic</b>, not by calling <see cref="Build"/>: Build
    /// allocates a page-sized array, so probing with it would allocate two pages per entry and lose exactly
    /// what this exists to save. <see cref="LeafFits"/> mirrors Build's layout — entry data starts at
    /// <c>0x1E0</c>, the first entry stores its whole key, the rest drop the shared prefix, and each carries a
    /// 4-byte trailer (see page-01/page-03-04 §10.2–10.3). A page is built only when the prefix it is stored at
    /// changes, when it splits, and at the end: the incremental path's writes between those only extend the
    /// same layout, so they leave nothing past the live end that a later write keeps.</para>
    /// </remarks>
    internal void BulkBuild(IndexDef index, List<(byte[] Key, int Pointer, bool NullKey)> entries, bool rejectDuplicates)
    {
        if (entries.Count == 0)
            return; // the caller's freshly created empty root is already the correct tree

        entries.Sort((a, b) => CompareEntries(a.Key, a.Pointer, b.Key, b.Pointer));

        if (rejectDuplicates)
            for (int i = 1; i < entries.Count; i++)
                if (!entries[i].NullKey && !entries[i - 1].NullKey
                    && CompareBytes(entries[i].Key, entries[i - 1].Key) == 0)
                    throw new InvalidOperationException(
                        $"Cannot create unique index '{index.Name}' on '{_table.Name}': duplicate key values exist.");

        // The empty leaf the caller created is the root, and stays the root however tall the tree grows.
        var spine = new List<SpinePage> { new(index.RootPage, previous: 0, ImageOf(index.RootPage)) };
        foreach ((byte[] key, int pointer, _) in entries)
            Append(index, spine, level: 0, new Entry(key, pointer));

        for (int level = 0; level < spine.Count; level++)
        {
            SpinePage page = spine[level];
            _channel.WritePage(page.Number, Merge(BuildSpine(page, level, next: 0, page.Entries, page.Stored), page.Image));
        }
    }

    /// <summary>The page being filled at one level of a <see cref="BulkBuild"/>: its entries, the prefix they
    /// are stored at, and what the incremental path's writes would have left past the live end.</summary>
    private sealed class SpinePage(int number, int previous, ReadOnlyMemory<byte> image)
    {
        public int Number { get; } = number;
        public int Previous { get; } = previous;
        public ReadOnlyMemory<byte> Image { get; set; } = image;
        public List<Entry> Entries { get; } = [];
        public long KeyBytes { get; set; }
        public int Stored { get; set; }  // the prefix the page is stored at (0x18), as the last write left it
        public int Tail { get; set; }    // a node's rightmost child
    }

    /// <summary>Appends an entry to the page at <paramref name="level"/> of the spine as an insert of the page's
    /// new maximum would: at the prefix the page is stored at, compressed in place when that is what makes room,
    /// and split at the right edge when nothing does (see <see cref="InsertIntoLeaf"/>, <see cref="InsertSeparator"/>).</summary>
    private void Append(IndexDef index, List<SpinePage> spine, int level, Entry entry)
    {
        SpinePage page = spine[level];
        page.Entries.Add(entry);
        page.KeyBytes += entry.Key.Length;

        int share = Share(page.Entries);
        int keep = Math.Min(page.Stored, share);
        // A leaf the new maximum cannot keep its prefix for splits, as InsertIntoLeaf's does.
        if ((level > 0 || share >= page.Stored) && LeafFits(page.Entries.Count, page.KeyBytes, keep)) { StoreAt(page, level, keep); return; }
        if (share > keep && LeafFits(page.Entries.Count, page.KeyBytes, share)) { StoreAt(page, level, share); return; }

        // Full: the page as it stood, compressed in place when its entries share more than it is stored at, and
        // then split with the new entry starting the next page.
        page.Entries.RemoveAt(page.Entries.Count - 1);
        page.KeyBytes -= entry.Key.Length;
        Materialize(page, level, page.Entries, page.Stored);
        int oldShare = Share(page.Entries);
        if (oldShare > page.Stored)
        {
            page.Stored = oldShare;
            Materialize(page, level, page.Entries, oldShare);
        }
        SplitSpine(index, spine, level, entry);
    }

    /// <summary>Moves a spine page to <paramref name="prefix"/>. When that changes its layout, the write before
    /// the entry just appended is what stands past the new live end, so it is made concrete first.</summary>
    private void StoreAt(SpinePage page, int level, int prefix)
    {
        if (prefix == page.Stored) return;
        Materialize(page, level, page.Entries.GetRange(0, page.Entries.Count - 1), page.Stored);
        page.Stored = prefix;
    }

    /// <summary>What writing <paramref name="entries"/> at <paramref name="prefix"/> over the page leaves.</summary>
    private void Materialize(SpinePage page, int level, List<Entry> entries, int prefix) =>
        page.Image = Merge(BuildSpine(page, level, next: 0, entries, prefix), page.Image);

    private byte[] BuildSpine(SpinePage page, int level, int next, List<Entry> entries, int prefix) =>
        Build(level == 0 ? PageType.LeafIndexPage : PageType.IntermediateIndexPage, page.Previous, next, page.Tail,
            level, entries, prefix)
        ?? throw new NotSupportedException("An index page overflows (a key wider than half a page).");

    /// <summary>The right-edge split of the spine page at <paramref name="level"/>, as
    /// <see cref="SplitAndPropagate"/> makes it: the finished left half is written, the new entry starts the
    /// right half, which takes the page's place on the spine, and the separator goes up a level — or, when the
    /// page is the root, both halves move out and the root becomes the node over them.</summary>
    private void SplitSpine(IndexDef index, List<SpinePage> spine, int level, Entry entry)
    {
        SpinePage page = spine[level];
        bool root = level == spine.Count - 1;
        int left = root ? AllocateIndexPage(index, level == 0, build: true) : page.Number;
        int right = AllocateIndexPage(index, level == 0, build: true);

        byte[] leftBytes, promoted;
        int rightTail;
        if (level == 0)
        {
            // Every old entry stays, at the prefix the page is stored at; a copy of the last is promoted.
            Entry last = page.Entries[^1];
            promoted = WithTrailer(last.Key, last.Trailer);
            leftBytes = Merge(Build(PageType.LeafIndexPage, page.Previous, right, tail: 0, level: 0, page.Entries,
                page.Stored)!, page.Image);
            rightTail = 0;
        }
        else
        {
            // A node's right-edge split: its last entry is promoted, that entry's child becoming the left node's
            // tail, and the new separator starts the right node under the old tail.
            Entry middle = page.Entries[^1];
            List<Entry> kept = page.Entries.GetRange(0, page.Entries.Count - 1);
            promoted = middle.Key;
            leftBytes = Merge(Build(PageType.IntermediateIndexPage, page.Previous, right, middle.Trailer, level, kept)!,
                page.Image);
            LeaveMiddleBehind(leftBytes, page.Previous, right, level, kept, middle);
            rightTail = page.Tail;
        }
        _channel.WritePage(left, leftBytes);

        var next = new SpinePage(right, previous: left, ImageOf(right)) { Tail = rightTail };
        next.Entries.Add(entry);
        next.KeyBytes = entry.Key.Length;
        spine[level] = next;

        if (root)
        {
            // The root keeps its page and becomes the node over both halves; its image stays past the live end.
            var top = new SpinePage(page.Number, previous: 0, page.Image) { Tail = right };
            top.Entries.Add(new Entry(promoted, left));
            top.KeyBytes = promoted.Length;
            spine.Add(top);
            return;
        }

        spine[level + 1].Tail = right;
        Append(index, spine, level + 1, new Entry(promoted, left));
    }

    /// <summary>The prefix every entry shares — the first and last, since they are in key order. None for a
    /// single entry, which ACE stores whole. It is measured over the whole entry, key ++ trailer (§10.3): where
    /// every row of a leaf has one key it runs on into the row pointers' common leading bytes, as ACE's does
    /// (verified: 500 rows keyed <c>"same"</c> compress at 9, the 7-byte key and 2 pointer bytes).</summary>
    private static int Share(List<Entry> entries) =>
        entries.Count <= 1 ? 0 : CommonPrefixLength(entries[0], entries[^1]);

    /// <summary>Whether <paramref name="count"/> entries totalling <paramref name="keyBytes"/> of key data fit
    /// one leaf at prefix <paramref name="prefix"/> — Build's layout, without building anything.</summary>
    private bool LeafFits(int count, long keyBytes, int prefix) =>
        _channel.Format.IndexEntryDataOffset + keyBytes + (long)_channel.Format.IndexEntryTrailerSize * count
            - (long)prefix * (count - 1) <= _channel.PageSize;

    /// <summary>Orders two entries as their stored <c>key ++ trailer</c> bytes compare, without building either.</summary>
    internal static int CompareEntries(byte[] aKey, int aTrailer, byte[] bKey, int bTrailer)
    {
        int shared = Math.Min(aKey.Length, bKey.Length);
        for (int i = 0; i < shared; i++)
            if (aKey[i] != bKey[i]) return aKey[i] - bKey[i];

        // The keys agree as far as the shorter runs, so the shorter one's trailer meets the longer one's
        // remaining key bytes — the same crossing CompareWithTrailer handles, and why this cannot be
        // "compare keys, then compare trailers".
        return aKey.Length == bKey.Length
            ? CompareTrailers(aTrailer, bTrailer)
            : aKey.Length < bKey.Length
                ? -CompareWithTrailer(bKey, bTrailer, WithTrailer(aKey, aTrailer))
                : CompareWithTrailer(aKey, aTrailer, WithTrailer(bKey, bTrailer));
    }

    private static int CompareTrailers(int a, int b)
    {
        for (int shift = 24; shift >= 0; shift -= 8)
        {
            int x = (byte)(a >> shift), y = (byte)(b >> shift);
            if (x != y) return x - y;
        }

        return 0;
    }

    /// <summary>
    /// Compares <paramref name="key"/> ++ its 4-byte big-endian <paramref name="trailer"/> against
    /// <paramref name="other"/>, byte for byte, without building the concatenation.
    /// </summary>
    /// <remarks>
    /// Exactly <c>CompareBytes(WithTrailer(key, trailer), other)</c>, and it has to be: comparing the keys
    /// alone and then breaking the tie on the trailer is NOT the same relation. <see cref="CompareBytes"/>
    /// compares the shared prefix and only then falls back to length, so when one key is a prefix of another
    /// the real comparison runs on into the trailer bytes — precisely the case a naive rewrite gets wrong, and
    /// it would misplace an entry rather than fail.
    /// </remarks>
    internal static int CompareWithTrailer(byte[] key, int trailer, ReadOnlySpan<byte> other)
    {
        int total = key.Length + sizeof(int);
        int n = Math.Min(total, other.Length);
        for (int i = 0; i < n; i++)
        {
            // Past the key, read the trailer's bytes most-significant first, as WriteInt32Be lays them out.
            int mine = i < key.Length ? key[i] : (byte)(trailer >> (8 * (sizeof(int) - 1 - (i - key.Length))));
            if (mine != other[i]) return mine - other[i];
        }

        return total - other.Length;
    }

    /// <summary>How many leading bytes two entries' stored <c>key ++ trailer</c> share, without building either —
    /// past the key, the trailer's bytes are read most-significant first, as <see cref="CompareWithTrailer"/> does.</summary>
    private static int CommonPrefixLength(Entry a, Entry b)
    {
        int n = Math.Min(a.Key.Length, b.Key.Length) + sizeof(int), i = 0;
        while (i < n && ByteAt(a, i) == ByteAt(b, i)) i++;
        return i;

        static int ByteAt(Entry e, int i) =>
            i < e.Key.Length ? e.Key[i] : (byte)(e.Trailer >> (8 * (sizeof(int) - 1 - (i - e.Key.Length))));
    }

    // Every decoded page has already had its key order checked. Find the first entry at or above the
    // search key, including the first of a duplicate run; seeks need not walk the leaf's preceding keys.
    private static int LowerBound(List<Entry> entries, ReadOnlySpan<byte> key)
    {
        int low = 0, high = entries.Count;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (CompareBytes(entries[middle].Key, key) < 0) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    internal static int CompareBytes(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) => a.SequenceCompareTo(b);

    private static void WriteInt32Le(byte[] page, int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(offset, 4), value);
    private static void WriteInt32Be(byte[] page, int offset, int value) => BinaryPrimitives.WriteInt32BigEndian(page.AsSpan(offset, 4), value);

    /// <summary>A checked index page. Each of <see cref="EntryRanges"/> is a stored entry's offsets within the page.</summary>
    internal sealed record CheckedPage(
        PageBuffer Buffer, JetFormatBase Format, PageType Type, int Owner, int Previous, int Next, int Tail,
        int CompressedByteCount, IReadOnlyList<(int Start, int End)> EntryRanges);



    /// <summary>An index page's owner field: the TDEF page of the table whose index it belongs to. Unchecked — the
    /// caller has established that <paramref name="page"/> is an index page.</summary>
    internal static int ReadOwner(ReadOnlySpan<byte> page, JetFormatBase format) =>
        BinaryPrimitives.ReadInt32LittleEndian(page.Slice(format.IndexOwnerOffset, sizeof(int)));

    /// <summary>An index page's free-space field: the bytes past the end of its entries.</summary>
    internal static int ReadFreeSpace(ReadOnlySpan<byte> page, JetFormatBase format) =>
        BinaryPrimitives.ReadUInt16LittleEndian(page.Slice(format.IndexFreeSpaceOffset, sizeof(ushort)));

    /// <summary>An index page's compressed-byte count: the prefix every entry after the first shares with the first.</summary>
    internal static int ReadCompressedByteCount(ReadOnlySpan<byte> page, JetFormatBase format) =>
        BinaryPrimitives.ReadUInt16LittleEndian(page.Slice(format.IndexCompressedByteCountOffset, sizeof(ushort)));

    /// <summary>An index page's previous and next sibling pointers, 0 at either end of a level.</summary>
    internal static (int Previous, int Next) ReadSiblings(ReadOnlySpan<byte> page, JetFormatBase format) =>
        (BinaryPrimitives.ReadInt32LittleEndian(page.Slice(format.IndexPrevPageOffset, sizeof(int))),
         BinaryPrimitives.ReadInt32LittleEndian(page.Slice(format.IndexNextPageOffset, sizeof(int))));

    internal static CheckedPage Read(PageChannel channel, int pageNumber, int? expectedOwner)
    {
        ValidatePageNumber(channel, pageNumber, "index page");
        PageBuffer buffer = channel.ReadPageShared(pageNumber);
        var type = PageHeader.ReadType(buffer.Span);
        if (type is not (PageType.LeafIndexPage or PageType.IntermediateIndexPage))
            throw new InvalidDataException(
                $"Page {pageNumber} is type 0x{(ushort)type:X4}, not an index page (0x0103/0x0104).");

        JetFormatBase format = channel.Format;
        int owner = ReadOwner(buffer.Span, format);
        if (expectedOwner is not null && owner != expectedOwner)
            throw new InvalidDataException(
                $"Index page {pageNumber} belongs to TDEF {owner}, not TDEF {expectedOwner}.");

        (int previous, int next) = ReadSiblings(buffer.Span, format);
        int tail = buffer.ReadInt32(format.IndexChildTailOffset);
        if (type == PageType.LeafIndexPage)
        {
            ValidateOptionalPageNumber(channel, previous, "previous leaf");
            ValidateOptionalPageNumber(channel, next, "next leaf");
        }
        else
        {
            ValidatePageNumber(channel, tail, "node child-tail");
        }

        // The shared prefix is measured across the WHOLE entry, trailer included — not just the key. Where
        // many rows share a key the trailer's leading bytes are common too (consecutive rows on one data
        // page), so ACE compresses those away and the stored remainder can be as little as two bytes. Size
        // limits therefore apply to the reconstructed entry, never to what is stored.
        int compressed = ReadCompressedByteCount(buffer.Span, format);

        // Bit k of the entry mask ends an entry at offset k of the entry-data region.
        int dataOffset = format.IndexEntryDataOffset;
        ReadOnlySpan<byte> entryMask = buffer.Slice(format.IndexEntryMaskOffset, dataOffset - format.IndexEntryMaskOffset);
        var ranges = new List<(int Start, int End)>();
        int start = dataOffset;
        for (int bit = BitmapBits.NextSetBit(entryMask, 0); bit >= 0; bit = BitmapBits.NextSetBit(entryMask, bit + 1))
        {
            int end = dataOffset + bit;
            if (end > buffer.Length)
                throw new InvalidDataException(
                    $"Index page {pageNumber} entry [{start}, {end}) runs past the end of the page.");
            // The first entry is stored whole; every later one is the prefix plus what is stored.
            int length = ranges.Count == 0 ? end - start : compressed + (end - start);
            if (length < format.IndexEntryTrailerSize)
                throw new InvalidDataException(
                    $"Index page {pageNumber} entry [{start}, {end}) reconstructs to {length} bytes, " +
                    $"too few for its {format.IndexEntryTrailerSize}-byte trailer.");
            ranges.Add((start, end));
            start = end;
        }

        // A node that has lost every separator keeps the prefix it was stored at over its child-tail alone, as ACE
        // writes it (§10.4d); a leaf in the tree with no entry is stored without one.
        if (ranges.Count == 0 && compressed != 0 && type == PageType.LeafIndexPage)
            throw new InvalidDataException($"Empty index leaf {pageNumber} declares a compressed prefix.");
        if (ranges.Count > 0 && compressed > ranges[0].End - ranges[0].Start)
            throw new InvalidDataException(
                $"Index page {pageNumber} compressed prefix {compressed} exceeds its first entry.");

        var page = new CheckedPage(buffer, format, type, owner, previous, next, tail, compressed, ranges);

        // Node children have to be read from the RECONSTRUCTED entry, for the same reason.
        if (type == PageType.IntermediateIndexPage)
            foreach (int child in Trailers(page))
                ValidatePageNumber(channel, child, "node child");

        return page;
    }

    /// <summary>Decodes a checked page's entries in order, decompressing each entry's shared prefix: the first
    /// entry is stored whole and its leading <c>CompressedByteCount</c> bytes are the prefix reapplied to every
    /// following entry. Yields the full key bytes and the big-endian trailer (a leaf entry's row pointer
    /// or a node entry's child page). Shared by the cursor's leaf enumeration and the writer's parse so the
    /// prefix rule lives in exactly one place.
    /// <para>
    /// The prefix covers the entry <b>whole</b>, so it can reach into the trailer — with many equal keys the
    /// rows are consecutive on one data page and share the trailer's leading bytes too. Both the key and the
    /// trailer are therefore taken from the reconstructed entry, never from the stored bytes.
    /// </para>
    /// <para>
    /// The keys are checked to ascend as they decode, here rather than in any one reader, because a seek
    /// binary-searches the same entries a walk enumerates. <paramref name="previous"/> is the last key before this
    /// page, for a caller walking a chain of them. Equal keys are ordinary (a non-unique index), and a descending
    /// index inverts its bytes, so the stored order ascends either way.
    /// </para></summary>
    internal static IEnumerable<(byte[] Key, int Trailer)> DecodeEntries(CheckedPage page, byte[]? previous = null)
    {
        byte[] prefix = [];
        bool first = true;
        foreach ((int start, int end) in page.EntryRanges)
        {
            ReadOnlySpan<byte> stored = page.Buffer.Slice(start, end - start);
            ReadOnlySpan<byte> lead = first ? [] : prefix;
            // The key is the reconstructed entry less its trailer, copied straight from the prefix and the stored
            // bytes into the one array returned — when the prefix reaches into the trailer, all of it is prefix.
            var key = new byte[lead.Length + stored.Length - page.Format.IndexEntryTrailerSize];
            int fromLead = Math.Min(lead.Length, key.Length);
            lead[..fromLead].CopyTo(key);
            stored[..(key.Length - fromLead)].CopyTo(key.AsSpan(fromLead));
            int trailer = Trailer(lead, stored, page.Format);
            if (first) { prefix = stored[..page.CompressedByteCount].ToArray(); first = false; }
            if (previous is not null && previous.AsSpan().SequenceCompareTo(key) > 0)
                throw new InvalidDataException(
                    $"Index page {page.Buffer.PageNumber} entry {Convert.ToHexString(key)} sorts before the entry "
                    + $"before it, {Convert.ToHexString(previous)}.");
            previous = key;
            yield return (key, trailer);
        }
    }

    /// <summary>A checked page's entry trailers in order — a node's child pages, a leaf's row pointers — read from the
    /// reconstructed entries as <see cref="DecodeEntries"/> reads them, without building the keys.</summary>
    internal static List<int> Trailers(CheckedPage page)
    {
        var trailers = new List<int>(page.EntryRanges.Count);
        ReadOnlySpan<byte> lead = [];
        for (int i = 0; i < page.EntryRanges.Count; i++)
        {
            (int start, int end) = page.EntryRanges[i];
            ReadOnlySpan<byte> stored = page.Buffer.Slice(start, end - start);
            trailers.Add(Trailer(lead, stored, page.Format));
            if (i == 0) lead = stored[..page.CompressedByteCount];
        }
        return trailers;
    }

    /// <summary>The big-endian trailer of the entry stored as <paramref name="stored"/> after
    /// <paramref name="lead"/> — the shared prefix it omits, empty for the first entry — read from the entry as
    /// reconstructed, since the prefix can reach into it.</summary>
    private static int Trailer(ReadOnlySpan<byte> lead, ReadOnlySpan<byte> stored, JetFormatBase format)
    {
        int length = lead.Length + stored.Length, trailer = 0;
        for (int i = length - format.IndexEntryTrailerSize; i < length; i++)
            trailer = (trailer << 8) | (i < lead.Length ? lead[i] : stored[i - lead.Length]);
        return trailer;
    }

    private static void ValidateOptionalPageNumber(PageChannel channel, int pageNumber, string kind)
    {
        if (pageNumber != 0) ValidatePageNumber(channel, pageNumber, kind);
    }

    private static void ValidatePageNumber(PageChannel channel, int pageNumber, string kind)
    {
        if (pageNumber <= 0 || pageNumber >= channel.PageCount)
            throw new InvalidDataException(
                $"Index {kind} pointer {pageNumber} is outside the file's 1..{channel.PageCount - 1} range.");
    }

}
