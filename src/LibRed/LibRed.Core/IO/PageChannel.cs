using System.Buffers.Binary;
using LibRed.Crypto;
using LibRed.Formats;
using LibRed.Pages;
using LibRed.Storage;

namespace LibRed.IO;

/// <summary>
/// The single primitive every higher layer reads through: page-aligned, optionally
/// decrypted access to the database file. Owns the <see cref="FileStream"/> and the
/// resolved <see cref="JetFormatBase"/>.
/// </summary>
public sealed class PageChannel : IDisposable
{
    private readonly FileStream _stream;
    private readonly bool _readOnly;

    // Shared, write-through buffer pool for this file (one pool per physical file, shared across every channel
    // open on it — see PageCache). Turns a page read from a Seek()+Read() syscall into a memory copy, and keeps
    // coexisting handles coherent because they all read/write through the same pool. Never null after Open.
    private readonly string _path;
    private readonly PageCache _cache;

    // The file's identity (FileIdentity.Key), worked out once: it names this file in both shared registries, on
    // the way in and on the way out, and each working-out is file-system calls on every open and close.
    private readonly string _identity;

    // Page decryptor for a password-encrypted database (null when the file is unencrypted). Applied to
    // every page as it comes off disk; page 0 (the readable header) is a no-op inside the codec.
    private readonly IPageCodec? _codec;

    // Cross-handle page coordination, shared per file path. Acquired here (refcounted, like the cache) unless a
    // manager is injected for a test; _ownsLocks records which, so Dispose releases only the one we acquired.
    private readonly ILockManager? _locks;
    private readonly bool _ownsLocks;

    // The open transaction's savepoint bookkeeping (null when none is open). This channel is the I/O executor;
    // the Transaction only tracks what a savepoint rollback must restore.
    private Transaction? _active;

    // Deferred-write overlay for the open transaction: page -> uncommitted plaintext bytes. Transactional writes
    // land here instead of on disk / in the shared cache, so a concurrent channel on the same file never sees
    // this channel's uncommitted pages (read-committed isolation). Commit replays it; rollback discards it.
    // Per-channel and only touched while a transaction is open, so a channel's own single thread owns it — no
    // lock. `_txPageCount` is the logical page count during a transaction (committed pages plus any the overlay
    // allocated), since deferred allocations do not grow the file until commit.
    private readonly Dictionary<int, byte[]> _overlay = [];
    // Higher-layer parses of overlay pages (see SetParsedPage), private to the transaction as the bytes are. The
    // shared cache's parse describes the committed image, so it cannot serve an overlay page; without this every
    // read of a page the transaction had written decoded it again — an index leaf, ~600 entries, several times
    // per index for every row inserted. A page's parse goes whenever its overlay bytes change.
    private readonly Dictionary<int, object> _overlayParsed = [];
    // Committed plaintext image from which each transactional page was first derived. At commit, every image
    // must still match; otherwise another channel committed the same page and publishing this stale overlay
    // would silently lose that writer's change.
    private readonly Dictionary<int, byte[]?> _commitBaselines = [];
    private bool _schemaDirty;
    private int _txPageCount;

    // Pages freed by this handle that are held until it closes, as ACE holds them (page-05 §9.1): `_releasing` is
    // what the open transaction has staged, `_released` what has committed. A commit moves the one into the other,
    // a rollback discards the staged pages, and a savepoint rollback truncates them to the savepoint's count.
    private readonly List<int> _releasing = [];
    private readonly List<int> _released = [];

    // The TDEF counters a rollback, of the transaction or to a savepoint, does not take back — by page and offset, the
    // last value written — which it writes back over the restored page. ACE never reissues an id it has drawn, whether
    // the insert that drew it commits, fails or is rolled back, and keeps MSysObjects' and MSysACEs' row and index
    // counts through any rollback; a statement that fails keeps every table's counts as it left them, where a
    // ROLLBACK takes an ordinary table's back (FailedOnly) (measured). Baseline is the committed value the
    // transaction started from: the transaction's rollback writes back its change on top of what is committed then,
    // which another handle may have moved on — and nothing for a table the transaction created (no baseline).
    private readonly Dictionary<(int Page, int Offset), (int? Baseline, int Value, bool FailedOnly)> _keptCounters = [];
    // The FailedOnly counters written since a statement last accepted them (AcceptCounters).
    private readonly Dictionary<(int Page, int Offset), (int? Baseline, int Value)> _pendingCounters = [];
    // Usage-map records the open transaction retired, whose bytes ACE takes back only when it commits.
    private readonly List<(int Page, int Row)> _reclaimAtCommit = [];

    // What the open transaction's writes depend on being TRUE of OTHER rows — a foreign key's parent row
    // existing, say. Reading a row writes no page, so such a dependency is invisible to the page-conflict
    // check above, and two transactions can each check the other's precondition and commit to a state neither
    // would have allowed (write skew). Each condition is re-evaluated at commit, under the publication lock,
    // so a commit that would leave a dangling reference is refused instead. A savepoint rollback truncates
    // them with the writes that needed them. A condition registered under a key is held once: `_dependencyKeys`
    // holds the keys of the conditions `_dependencies` still has.
    private readonly List<(Func<bool> StillHolds, string Violation, object? Key)> _dependencies = [];
    private readonly HashSet<object> _dependencyKeys = [];
    // Whether anything this channel wrote has been published, so a close knows the session changed the file.
    private bool _published;

    private PageChannel(FileStream stream, JetFormatBase format, bool readOnly, string path, IPageCodec? codec, ILockManager? locks)
    {
        _stream = stream;
        _readOnly = readOnly;
        _format = format;
        _path = path;
        _codec = codec;
        _identity = FileIdentity.Key(path);
        // A test may inject its own manager; otherwise share the per-path one (refcounted, released on Dispose).
        _ownsLocks = locks is null;
        _locks = locks ?? MonitorLockManager.AcquireKey(_identity);
        _cache = PageCache.AcquireKey(_identity);
        _seenSchemaGeneration = _cache.SchemaGeneration;
        _cache.InitFileLength(stream.Length);
        Allocator = new PageAllocator(this);
    }

    /// <summary>The allocator owning this channel's page allocation and release paths.</summary>
    internal PageAllocator Allocator { get; }

    /// <summary>Whether a transaction is currently open on this channel.</summary>
    public bool InTransaction => _active is not null;

    /// <summary>Whether this channel was opened read-only, so it can never write a page.</summary>
    internal bool IsReadOnly => _readOnly;

    /// <summary>Refuses <paramref name="write"/> when this channel is read-only, with ACE's message for that kind of
    /// write; <paramref name="objectName"/> names the table or query a design change is to.</summary>
    /// <remarks>ACE reports these first, before the read-only refusal: the syntax, a name's legality, and a missing
    /// table, query, column, index or constraint that the statement finds or drops. It reports these after it: an
    /// INSERT's column list and values, a duplicate name, an index's columns, a relationship's target (verified vs
    /// ACE). So each writer calls this between the two, and the refusals below — at the first page written — are
    /// only what a writer that misses it meets.</remarks>
    internal void RefuseIfReadOnly(ReadOnlyWrite write, string? objectName = null)
    {
        if (!_readOnly) return;
        throw new InvalidOperationException(write switch
        {
            ReadOnlyWrite.Row => "Operation must use an updateable query.",
            ReadOnlyWrite.RowDelete => "Could not delete from specified tables.",
            ReadOnlyWrite.Design => $"Cannot modify the design of table '{objectName}'. It is in a read-only database.",
            _ => "Cannot update. Database or object is read-only.",
        });
    }

    /// <summary>Holds a freed page until this channel closes. Inside a transaction the page is staged with it —
    /// released only if the transaction commits; outside one it is committed at once.</summary>
    internal void ReleaseAtClose(int page)
    {
        if (_readOnly)
            throw new InvalidOperationException("This channel was opened read-only.");
        (_active is not null ? _releasing : _released).Add(page);
    }

    /// <summary>
    /// Records a condition this transaction's writes depend on — something it read and found true of rows it
    /// did not write, such as the parent row a foreign key needs. <paramref name="stillHolds"/> is evaluated
    /// again at commit, and a commit whose condition has since stopped holding is refused with
    /// <paramref name="violation"/>. Outside a transaction there is nothing to record: the statement's check
    /// and its write are one publication, which no other connection can interleave with.
    /// <para>A <paramref name="key"/> names the condition, by its own equality: one already held under an equal
    /// key is not registered again, so a transaction inserting a thousand children of one parent checks that
    /// parent once at commit, not a thousand times.</para>
    /// </summary>
    public void DependOn(Func<bool> stillHolds, string violation, object? key = null)
    {
        ArgumentNullException.ThrowIfNull(stillHolds);
        if (_active is null) return;
        if (key is not null && !_dependencyKeys.Add(key)) return;
        _dependencies.Add((stillHolds, violation, key));
    }

    /// <summary>The committed pages held for release at close, in the order they were freed.</summary>
    internal IReadOnlyList<int> PagesReleasedAtClose => _released;

    /// <summary>Forgets the held pages once they have been returned to the global free map.</summary>
    internal void ClearPagesReleasedAtClose() => _released.Clear();

    /// <summary>Whether this channel has published a page write since it opened.</summary>
    internal bool HasPublishedWrites => _published;

    private JetFormatBase _format;
    private long _seenSchemaGeneration;

    /// <summary>
    /// The resolved on-disk format, refreshed when another handle publishes a schema change. A database's
    /// format version can move up in place when DDL introduces a type that needs a newer one, which is what
    /// Access itself does. Local upgrades and rollback update the same format state.
    /// </summary>
    public JetFormatBase Format
    {
        get
        {
            if (_seenSchemaGeneration != _cache.SchemaGeneration)
                ResyncFormatVersion();
            return _format;
        }
    }

    internal void MarkSchemaChanged()
    {
        if (_active is not null) _schemaDirty = true;
        else _cache.MarkSchemaChanged();
    }

    /// <summary>The shared invalidation generation for catalog/format state on this file.</summary>
    internal long SchemaGeneration => _cache.SchemaGeneration;

    /// <summary>Changes whenever a committed page image is replaced or removed.</summary>
    internal long ImageGeneration => _cache.ImageGeneration;

    public int PageSize => _format.PageSize;

    /// <summary>The most pages a file can hold: ACE's 2 GiB limit (524288 Jet4/ACE pages).</summary>
    internal int MaxPageCount => (int)((1L << 31) / PageSize);

    /// <summary>Number of pages currently in the file — or, inside a transaction, the logical count including
    /// pages the overlay has allocated but not yet written to disk. Read from the shared cache's record of the
    /// file's length rather than the stream, so it costs no syscall.</summary>
    /// <remarks>Inside a transaction it is never less than the file's own count: another handle can commit pages
    /// onto the end of the file while this transaction is open, and a row, index entry or long value on one of them
    /// is committed data this transaction must be able to read — a commit-time dependency check reads exactly
    /// that. Alone on the file the two are the same, since this transaction's own pages do not reach the file
    /// until it commits.</remarks>
    public int PageCount => _active is not null
        ? Math.Max(_txPageCount, (int)(_cache.FileLength / PageSize))
        : (int)(_cache.FileLength / PageSize);

    /// <summary>
    /// Opens a database file, sniffs its Jet/ACE version from page 0 and resolves the
    /// matching <see cref="JetFormatBase"/>.
    /// </summary>
    /// <remarks><c>exclusive</c> takes the file for this channel alone (<c>FileShare.None</c>), the equivalent
    /// of ACE's <c>Mode=Share Exclusive</c>: the open fails while anyone else holds the file, and nobody else
    /// can open it until this channel closes. With <c>readOnly</c> it keeps out writers alone, as ACE's
    /// <c>Mode=Share Deny Write</c> does. Off by default, because the ordinary state of a Jet database is shared.
    /// Operations that rewrite the whole file — changing a password or the page encoding — require it, exactly as
    /// ACE requires an exclusive connection for the same statements.</remarks>
    public static PageChannel Open(string path, bool readOnly = true, string? password = null,
        ILockManager? locks = null, bool exclusive = false)
    {
        // A Jet/ACE file is a shared-file database — Access, ODBC and OLE DB all open it with multiple
        // concurrent handles (a store's long-lived connection plus per-context connections to the same
        // file, as EF's test infrastructure does). So the default is to share read+write; an exclusive open
        // (FileShare.None) throws IOException the moment a second connection touches the same .accdb, which
        // is exactly what the caller of one asks for. Coexisting handles stay coherent by sharing a single
        // per-file write-through buffer pool (PageCache) rather than each caching independently — one pool
        // means one connection's writes are seen by the others, as the old straight-to-disk reads guaranteed.
        var stream = new FileStream(
            path,
            FileMode.Open,
            readOnly ? FileAccess.Read : FileAccess.ReadWrite,
            !exclusive ? FileShare.ReadWrite : readOnly ? FileShare.Read : FileShare.None);

        try
        {
            var format = JetFormatBase.Detect(stream);

            // Read page 0 (always unencrypted) to detect encryption: a nonzero database key at 0x3E means the
            // data pages are ACE-encrypted, and the EncryptionInfo descriptor lives in the clear on this page.
            // A file too short to hold one page is truncated, not a database — say so, rather than letting
            // ReadExactly raise EndOfStreamException, which callers handling a damaged file do not catch.
            if (stream.Length < format.PageSize)
                throw new InvalidDataException(
                    $"The file is {stream.Length} bytes, shorter than the {format.PageSize}-byte page 0 a "
                    + $"{format.Version} database begins with.");
            var page0 = new byte[format.PageSize];
            stream.Seek(0, SeekOrigin.Begin);
            stream.ReadExactly(page0);
            int databaseKey = DatabaseDefinitionPage.ReadDatabaseKey(page0, format);
            // A nonzero database key means the pages are encrypted. ACE (.accdb) may use Agile (XML descriptor) or
            // the older Office "Standard"/CryptoAPI scheme (binary descriptor), each with a password — detect by
            // descriptor, trying Agile first then Standard. The pre-ACE Jet 4 format (.mdb and the .mdw workgroup
            // file) uses the legacy RC4 scheme keyed by the database key alone (no password).
            IPageCodec? codec = format.IsAccdb
                ? (IPageCodec?)AgileEncryption.TryCreate(page0, databaseKey, password, format)
                    ?? OfficeStandardEncryption.TryCreate(page0, databaseKey, password, format)
                : JetLegacyEncryption.TryCreate(databaseKey);

            // A nonzero database key means the file is encrypted; if no codec recognised the descriptor the scheme
            // is unsupported — fail clearly rather than decoding ciphertext as plaintext (which corrupts downstream).
            if (databaseKey != 0 && codec is null)
                throw new NotSupportedException("The database is encrypted with an unsupported scheme.");

            // An .mdb's database password guards the open alone — its pages stay plaintext — so it is checked here,
            // where the .accdb codecs check theirs. As ACE: the supplied password must equal the stored one exactly
            // (case and spaces count), none or an empty one is refused like a wrong one, and a file with no password
            // opens whatever password is given.
            if (!format.IsAccdb)
            {
                string stored = System.Text.Encoding.Unicode
                    .GetString(DatabaseDefinitionPage.ReadPassword(page0, format)).TrimEnd('\0');
                if (stored.Length != 0 && !string.Equals(stored, password, StringComparison.Ordinal))
                    throw string.IsNullOrEmpty(password)
                        ? new InvalidOperationException("Not a valid password.")
                        : new UnauthorizedAccessException("Not a valid password.");
            }

            return new PageChannel(stream, format, readOnly, path, codec, locks) { IsExclusive = exclusive };
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>Whether this channel holds the file to itself — see the <c>exclusive</c> argument to
    /// <see cref="Open"/>. Rewriting the file as a whole is only allowed on such a channel.</summary>
    public bool IsExclusive { get; private init; }

    /// <summary>The database file this channel reads and writes.</summary>
    internal string Path => _path;

    /// <summary>Rejects a page number that cannot exist in this file. Page numbers come out of the file
    /// itself, so a bad one is corruption — without this the read seeks past the end and throws
    /// <c>EndOfStreamException</c>, which callers handling a damaged file do not catch. Called only on the
    /// paths that reach disk: a cache or overlay hit has already proved the page exists, and
    /// <see cref="PageCount"/> measures the stream.</summary>
    private void ValidatePageNumber(int pageNumber)
    {
        if (pageNumber < 0 || pageNumber >= PageCount)
            throw new InvalidDataException(
                $"Page {pageNumber} is outside the database, which holds {PageCount} pages.");
    }

    /// <summary>Reads a single page into a freshly allocated buffer.</summary>
    public PageBuffer ReadPage(int pageNumber)
    {
        var buffer = new byte[PageSize];
        ReadPage(pageNumber, buffer);
        return new PageBuffer(buffer, pageNumber);
    }

    /// <summary>
    /// Returns a page backed by the shared cache's own buffer, without copying it out — a zero-allocation read
    /// for callers that consume the bytes without mutating them (e.g. decoding one row
    /// during an index seek, where <see cref="ReadPage(int)"/>'s per-call 4 KB copy dominated). On a cache miss
    /// the page is read from disk and cached, then returned. Copy-on-write keeps an existing image stable,
    /// but it is no longer current after a write or eviction: a caller retaining it as a decode identity
    /// must compare it with a fresh read before reusing the decode.
    /// </summary>
    internal PageBuffer ReadPageShared(int pageNumber)
    {
        // Read-your-own-writes: a page this transaction has written lives only in the overlay until commit.
        if (_active is not null && _overlay.TryGetValue(pageNumber, out byte[]? buffered))
            return new PageBuffer(buffered, pageNumber);

        // Cache hit: the cache's own lock makes the lookup atomic and copy-on-write Store keeps the returned
        // array stable, so no page lock is needed — this is the hot path and stays coordination-free.
        if (_cache.TryGetArray(pageNumber, out byte[] cached))
            return new PageBuffer(cached, pageNumber);

        // Miss: read from disk under a shared page lock so a concurrent cross-handle write of this page can't
        // tear the read. Re-check the cache after acquiring — another handle may have filled it while we waited.
        _locks?.EnterShared(pageNumber);
        try
        {
            if (_cache.TryGetArray(pageNumber, out cached))
                return new PageBuffer(cached, pageNumber);

            ValidatePageNumber(pageNumber);
            var buffer = new byte[PageSize];
            long offset = (long)pageNumber * PageSize;
            _stream.Seek(offset, SeekOrigin.Begin);
            _stream.ReadExactly(buffer);
            _codec?.DecryptPage(pageNumber, buffer);
            _cache.Adopt(pageNumber, buffer); // handed back read-only, as a cache hit's array is
            return new PageBuffer(buffer, pageNumber);
        }
        finally { _locks?.ExitShared(pageNumber); }
    }

    /// <summary>Reads a single page into the supplied buffer (must be at least <see cref="PageSize"/>).</summary>
    public void ReadPage(int pageNumber, Span<byte> destination)
    {
        if (destination.Length < PageSize)
            throw new ArgumentException($"Buffer must be at least {PageSize} bytes.", nameof(destination));

        // Read-your-own-writes: a page this transaction has written lives only in the overlay until commit.
        if (_active is not null && _overlay.TryGetValue(pageNumber, out byte[]? buffered))
        {
            buffered.CopyTo(destination);
            return;
        }

        // Cache hit: served under the cache's own lock, no page lock needed (the hot path).
        if (_cache.TryRead(pageNumber, destination))
            return;

        // Miss: read from disk under a shared page lock (coordinates with a cross-handle write), re-checking
        // the cache after acquiring in case another handle filled it while we waited.
        _locks?.EnterShared(pageNumber);
        try
        {
            if (_cache.TryRead(pageNumber, destination))
                return;

            ValidatePageNumber(pageNumber);
            long offset = (long)pageNumber * PageSize;
            _stream.Seek(offset, SeekOrigin.Begin);
            _stream.ReadExactly(destination[..PageSize]);
            _codec?.DecryptPage(pageNumber, destination[..PageSize]);
            _cache.Store(pageNumber, destination[..PageSize]);
        }
        finally { _locks?.ExitShared(pageNumber); }
    }

    /// <summary>
    /// Writes a full page back to the file at <paramref name="pageNumber"/>. If the page lies beyond
    /// the current end of the file, the file is grown to accommodate it (any intervening pages are
    /// zero-filled). This is legitimate: a page taken from the global free-pages map can lie past the
    /// physical end (the map pre-accounts for growth, and allocation defers the physical write), and
    /// writing the page is what materialises it — the same growth Access performs on such a write.
    /// </summary>
    internal void WritePage(int pageNumber, ReadOnlySpan<byte> source) => WritePage(pageNumber, source, parsed: null);

    /// <summary>
    /// Writes a page as <see cref="WritePage(int, ReadOnlySpan{byte})"/> does, and keeps <paramref name="parsed"/>
    /// as its parse (see <see cref="SetParsedPage"/>), so the next read of the page need not decode the bytes just
    /// written. The caller vouches that it is exactly what parsing <paramref name="source"/> gives. Attached in the
    /// same publication as the write, so no other channel's write of the page can come between the two.
    /// </summary>
    internal void WritePage(int pageNumber, ReadOnlySpan<byte> source, object? parsed)
    {
        if (_readOnly)
            throw new InvalidOperationException("This channel was opened read-only.");
        if (source.Length != PageSize)
            throw new ArgumentException($"A page write must be exactly {PageSize} bytes.", nameof(source));
        ArgumentOutOfRangeException.ThrowIfNegative(pageNumber);

        // ACE-only full-database probe: the file reaches exactly 2 GiB (524288 Jet4/ACE pages)
        // and rejects the next allocation. Check before staging a page or extending the stream.
        if (pageNumber >= MaxPageCount)
            throw new InvalidOperationException("The database cannot grow beyond 2 GiB, the maximum file size.");

        // Inside a transaction, defer the write into the private overlay — invisible to other channels until
        // commit. Snapshot the page's prior overlay state (once per savepoint frame) so a savepoint rollback can
        // restore it, then buffer a private copy of the new bytes and advance the logical page count.
        if (_active is not null)
        {
            if (!_commitBaselines.ContainsKey(pageNumber))
                _commitBaselines[pageNumber] = ReadCommittedPageOrNull(pageNumber);
            if (_active.NeedsBeforeImage(pageNumber))
                _active.RecordBeforeImage(pageNumber, _overlay.TryGetValue(pageNumber, out byte[]? prior) ? prior : null);
            _overlay[pageNumber] = source[..PageSize].ToArray();
            if (parsed is null) _overlayParsed.Remove(pageNumber);
            else _overlayParsed[pageNumber] = parsed;
            if (pageNumber >= _txPageCount) _txPageCount = pageNumber + 1;
            return;
        }

        WriteThrough(pageNumber, source, parsed);
    }

    /// <summary>Writes a page to disk and the shared cache (the committed path): encrypts a copy on the way to
    /// disk for an encrypted file while caching plaintext, growing the file if the page lies past its end. Used
    /// for non-transactional writes and to publish each overlay page on commit.</summary>
    private void WriteThrough(int pageNumber, ReadOnlySpan<byte> source, object? parsed)
    {
        byte[] copy = source[..PageSize].ToArray();
        _cache.PublishLocked(() =>
        {
            WriteThroughUnderPublishLock(pageNumber, copy);
            if (parsed is not null) _cache.SetParsed(pageNumber, parsed);
        });
    }

    /// <summary>Runs a logical read against one committed page-set generation. Shared: other readers on this
    /// file run concurrently; only a publication excludes them.</summary>
    internal T ReadConsistent<T>(Func<T> action) => _cache.ReadConsistent(action);

    /// <summary>Runs a logical write with every other reader and writer on this file excluded, so its pages
    /// publish as one unit.</summary>
    internal T WriteExclusive<T>(Func<T> action) => _cache.PublishLocked(action);

    /// <remarks><paramref name="source"/> is a whole page the cache takes over as it stands — this channel's own
    /// copy of a write, an overlay page, or a committed baseline — so it must be one nothing writes into again.</remarks>
    private void WriteThroughUnderPublishLock(int pageNumber, byte[] source)
    {
        _locks?.EnterExclusive(pageNumber);
        try
        {
            // The cache holds plaintext and the disk holds ciphertext (for an encrypted file), so encrypt a copy
            // on the way to disk — the mirror of ReadPage's decrypt — while caching the plaintext. Page 0 is a
            // no-op inside the codec (never page-encrypted).
            ReadOnlySpan<byte> toDisk = source.AsSpan(0, PageSize);
            byte[]? encrypted = null;
            if (_codec is not null)
            {
                encrypted = source.AsSpan(0, PageSize).ToArray();
                _codec.EncryptPage(pageNumber, encrypted);
                toDisk = encrypted;
            }

            long offset = (long)pageNumber * PageSize;
            long length = _cache.FileLength;
            if (offset > length)
                _stream.SetLength(offset); // zero-fills the gap up to this page
            _stream.Seek(offset, SeekOrigin.Begin);
            _stream.Write(toDisk);
            if (offset + PageSize > length)
                _cache.SetFileLength(offset + PageSize);

            // Write through: the pool now holds the just-written (plaintext) image, so a subsequent read (this
            // channel or any other on the file) sees it without touching disk.
            _cache.Adopt(pageNumber, source);
            _published = true;
        }
        finally { _locks?.ExitExclusive(pageNumber); }
    }

    /// <summary>
    /// Begins a page-level transaction. Subsequent <see cref="WritePage(int, ReadOnlySpan{byte})"/> calls snapshot the
    /// original bytes of each page they touch, so <see cref="RollbackTransaction"/> can undo them.
    /// Reads continue to see writes made within the transaction (read-your-writes). Nesting is not
    /// supported.
    /// </summary>
    public Transaction BeginTransaction()
    {
        // Allowed read-only, as ACE allows it: nothing can be written into it, so it commits and rolls back nothing.
        if (_active is not null)
            throw new InvalidOperationException("A transaction is already in progress.");
        ClearTransactionState();
        _schemaDirty = false;
        _txPageCount = PageCount; // committed count at start (PageCount is still file-based while _active is null)
        return _active = new Transaction(_txPageCount, Allocator.State);
    }

    /// <summary>Commits the current transaction: publishes every buffered overlay page to disk and the shared
    /// cache — making the writes visible to other channels for the first time — in ascending page order so the
    /// file grows monotonically. No-op if no transaction is open. <paramref name="flush"/> hands the stream's
    /// buffer to the OS before returning — used by an explicit user commit, which ACE writes synchronously; an
    /// implicit per-statement autocommit passes false. Neither forces the OS cache to disk: ACE never calls
    /// FlushFileBuffers, on commit or on close, so LibRed doesn't either.</summary>
    public void CommitTransaction(bool flush = true)
    {
        if (_active is null) return;
        Allocator.ReturnGroups();
        ReclaimRetiredRecords();

        int[] pages = _overlay.Keys.ToArray();
        Array.Sort(pages);
        _cache.PublishLocked(() =>
        {
            foreach (int page in pages)
            {
                byte[]? current = ReadCommittedPageOrNull(page);
                byte[]? baseline = _commitBaselines[page];
                if (!SamePage(baseline, current))
                    throw new InvalidOperationException(
                        $"Transaction write conflict on page {page}: another connection committed a change to this page.");
            }

            // And what the transaction merely READ and relied on. Evaluated here, inside the publication lock,
            // so nothing can change between the check and the publish it guards.
            foreach ((Func<bool> stillHolds, string violation, _) in _dependencies)
                if (!stillHolds())
                    throw new InvalidOperationException(violation);

            // Keep the transaction open until every page has published. If a later page fails, restore the
            // already-published prefix from its validated committed baselines so the caller can still roll back.
            var published = new List<int>(pages.Length);
            try
            {
                foreach (int page in pages)
                {
                    WriteThroughUnderPublishLock(page, _overlay[page]);
                    // The overlay bytes are now the committed bytes, so a parse of them stays true: handed on, the
                    // next statement's read of the page does not decode it again — each SQL statement is a
                    // transaction of its own, and consecutive inserts write the same index leaves.
                    if (_overlayParsed.TryGetValue(page, out object? parsed)) _cache.SetParsed(page, parsed);
                    published.Add(page);
                }
            }
            catch (Exception publishFailure)
            {
                // The restore writes to the same file that just failed to accept a write, so they can fail
                // too — and if one does, the original cause must not be swallowed by the cleanup's exception.
                // Collect both: the caller needs the publish failure to know why the commit failed, and the
                // restore failure to know the file was left mid-publish rather than rolled back.
                List<Exception>? restoreFailures = null;
                for (int i = published.Count - 1; i >= 0; i--)
                {
                    int page = published[i];
                    try
                    {
                        if (_commitBaselines[page] is { } baseline)
                        {
                            WriteThroughUnderPublishLock(page, baseline);
                        }
                        else
                        {
                            // A null baseline is a transaction-allocated tail page. Validation proved no other
                            // writer had claimed it, and the publish gate excludes one while we truncate it again.
                            _stream.SetLength((long)page * PageSize);
                            _cache.SetFileLength((long)page * PageSize);
                            _cache.Remove(page);
                        }
                    }
                    catch (Exception restoreFailure)
                    {
                        (restoreFailures ??= []).Add(
                            new IOException($"Could not restore page {page} after a failed commit publication.", restoreFailure));
                    }
                }

                if (restoreFailures is null) throw;
                throw new AggregateException(
                    "A commit publication failed and the already-published pages could not all be restored; " +
                    "the file is left mid-publish.", [publishFailure, .. restoreFailures]);
            }

            _active = null;
            _released.AddRange(_releasing);   // the pages it freed are now the session's to hold until close
            _keptCounters.Clear();            // and the counters it kept are on its TDEF pages
            _pendingCounters.Clear();
            ClearTransactionState();
            if (_schemaDirty) _cache.MarkSchemaChanged();
            _schemaDirty = false;
        });

        if (flush) _stream.Flush(flushToDisk: false);
    }

    /// <summary>
    /// Rolls the current transaction back by discarding its overlay. Nothing the transaction wrote ever reached
    /// disk or the shared cache, so there is nothing to restore, truncate or flush. No-op if none is open.
    /// <paramref name="failed"/> says a statement failed, rather than a ROLLBACK asked for it (see
    /// <see cref="KeepThroughRollback"/>).
    /// </summary>
    public void RollbackTransaction(bool failed = false)
    {
        if (_active is null) return;
        Storage.PageAllocator.AllocationState? allocation = _active.AllocationAt(new Savepoint(0));
        ClearTransactionState();   // including the staged releases: a rolled-back free frees nothing
        _schemaDirty = false;
        _active = null;
        ResyncFormatVersion();   // a discarded format raise must not stay raised in memory
        if (allocation is not null) Allocator.RollBackTo(allocation, failed);
        RestoreKeptCounters(failed);
        _keptCounters.Clear();
    }

    /// <summary>Notes <paramref name="value"/> as the counter at <paramref name="offset"/> of TDEF page
    /// <paramref name="page"/> that the open transaction just wrote, for a rollback to keep — with
    /// <paramref name="failedOnly"/>, only the rollback of a statement that failed, and only once
    /// <see cref="AcceptCounters"/> has accepted it.</summary>
    internal void KeepThroughRollback(int page, int offset, int value, bool failedOnly = false)
    {
        if (_active is null) return;
        int? baseline = _keptCounters.TryGetValue((page, offset), out var kept) ? kept.Baseline
            : _pendingCounters.TryGetValue((page, offset), out var pending) ? pending.Baseline
            : ReadCommittedPageOrNull(page) is { } committed && PageHeader.ReadType(committed) == PageType.TableDefinition
                ? BinaryPrimitives.ReadInt32LittleEndian(committed.AsSpan(offset))
                : null;
        if (failedOnly) _pendingCounters[(page, offset)] = (baseline, value);
        else _keptCounters[(page, offset)] = (baseline, value, false);
    }

    /// <summary>Takes back usage-map record <paramref name="row"/> of page <paramref name="page"/>, flagged deleted
    /// with its bytes still in place: inside a statement of a user transaction — run under a savepoint — when the
    /// transaction commits, as ACE takes back a retired map record's bytes then (see
    /// <c>SchemaEditor.RetireMapRecords</c>); otherwise now, as ACE does for a statement on its own (measured: a
    /// DROP TABLE's records each slide as they go).</summary>
    internal void ReclaimAtCommit(int page, int row)
    {
        _reclaimAtCommit.Add((page, row));
        if (_active is null || _active.Depth == 1) ReclaimRetiredRecords();
    }

    /// <summary>Takes back each retired map record still flagged — a savepoint rollback may have put one back.</summary>
    private void ReclaimRetiredRecords()
    {
        foreach ((int page, int row) in _reclaimAtCommit)
        {
            byte[] bytes = ReadPage(page).Span.ToArray();
            if (DataPage.ReadSlot(bytes, Format, row).Flags != RowSlotFlags.Deleted) continue;
            DataPage.ReclaimRow(bytes, Format, row);
            WritePage(page, bytes);
        }
        _reclaimAtCommit.Clear();
    }

    /// <summary>Accepts the counters written since the last acceptance: a row the statement has finished with, or
    /// the counting ACE does for a row it refuses at an index, which a failure of the statement later on then leaves
    /// standing — where a row refused before that, by a CHECK say, has its counting taken back (measured).</summary>
    internal void AcceptCounters()
    {
        foreach (((int page, int offset), (int? baseline, int value)) in _pendingCounters)
            _keptCounters[(page, offset)] = (baseline, value, true);
        _pendingCounters.Clear();
    }

    /// <summary>Writes each kept counter back onto its TDEF — where that page still is one, the table not having
    /// been created by the writes just undone. Into the enclosing transaction after a savepoint rollback, as the
    /// value written; straight to the file after the transaction's, as the change written on top of what is
    /// committed now. A rollback no statement's failure caused takes back what only a failure keeps, which no later
    /// rollback then writes back either.</summary>
    private void RestoreKeptCounters(bool failed)
    {
        _pendingCounters.Clear();
        foreach (((int page, int offset), (int? baseline, int value, bool failedOnly)) in _keptCounters.ToArray())
        {
            if (failedOnly && !failed)
            {
                _keptCounters.Remove((page, offset));
                continue;
            }
            if (page >= PageCount || _active is null && baseline is null) continue;
            byte[] tdef = ReadPage(page).Span.ToArray();
            int current = BinaryPrimitives.ReadInt32LittleEndian(tdef.AsSpan(offset));
            int kept = _active is null ? unchecked(current + value - baseline!.Value) : value;
            if (PageHeader.ReadType(tdef) != PageType.TableDefinition || current == kept) continue;
            BinaryPrimitives.WriteInt32LittleEndian(tdef.AsSpan(offset), kept);
            WritePage(page, tdef);
        }
    }

    /// <summary>Drops everything the open transaction accumulated — its unpublished pages, the images they
    /// were derived from, the conditions its writes depend on, and the page releases it staged. A commit has
    /// already moved the releases into the session's committed list before calling this; a rollback has not,
    /// which is the whole difference between them.</summary>
    private void ClearTransactionState()
    {
        _reclaimAtCommit.Clear();
        _overlay.Clear();
        _overlayParsed.Clear();
        _commitBaselines.Clear();
        _dependencies.Clear();
        _dependencyKeys.Clear();
        _releasing.Clear();
    }

    /// <summary>
    /// Raises the file's format version byte (page 0, <c>0x14</c>) to <paramref name="version"/>, in place,
    /// clears the minor byte at <c>0x15</c> as ACE's own raise does — to <c>0x00</c> whatever the target, even
    /// <c>0x03</c>, whose created files carry <c>0x01</c> — and swaps <see cref="Format"/> to match. Returns false — writing nothing — when the file already meets it,
    /// so callers can call this unconditionally.
    /// </summary>
    /// <remarks>
    /// The write goes through <see cref="WritePage(int, ReadOnlySpan{byte})"/> rather than to the stream, so it joins the calling
    /// statement's transaction overlay: the upgrade commits with the DDL that needed it, or is discarded with
    /// it. Page 0 is never page-encrypted, so the write is byte-transparent even on an encrypted file.
    /// Only those two bytes move. The ACE format classes above 0x02 override nothing but
    /// <see cref="JetFormatBase.Version"/> — same page size, same offsets — so the swap changes what the
    /// database reports about itself and nothing about how it is parsed.
    /// </remarks>
    internal bool RaiseFormatVersion(byte version)
    {
        byte[] page0 = ReadPage(0).Span.ToArray();
        if (JetFormatBase.ReadVersionByte(page0) >= version) return false;

        // A Jet MDB carries the "Standard Jet DB" identifier, which JetFormatBase.Detect pairs with version
        // 0x00/0x01 only. Raising one to an ACE version writes a file nothing can reopen — not LibRed, not
        // Access. JetDatabase refuses to create that same pair; refuse to upgrade into it too.
        if (!Format.IsAccdb)
            throw new NotSupportedException(
                $"Cannot raise this database to version 0x{version:X2}: it is a Jet MDB " +
                $"(\"{JetFormatBase.JetIdentifier}\"), and only an ACCDB can take that version. " +
                "The statement needs a data type this format cannot store.");

        Format.WriteVersion(page0, version, minor: 0x00);
        WritePage(0, page0);
        _format = JetFormatBase.FromVersionByte(version);
        return true;
    }

    /// <summary>Re-derives <see cref="Format"/> from the version byte now visible on page 0 — after a rollback
    /// that may have discarded a raise, and when another handle's schema change becomes visible, since a raise
    /// is something ANOTHER connection can do to this file and this one would otherwise go on reporting the
    /// version the file had when it opened. Only on those paths, so it costs nothing in the ordinary case, and
    /// page 0 is cached by then.</summary>
    internal void ResyncFormatVersion()
    {
        long generation = _cache.SchemaGeneration;
        byte onDisk = JetFormatBase.ReadVersionByte(ReadPageShared(0).Span);
        _seenSchemaGeneration = generation;
        if ((byte)_format.Version == onDisk) return;
        try
        {
            _format = JetFormatBase.FromVersionByte(onDisk);
        }
        catch (NotSupportedException)
        {
            // A version byte this build does not know is not a reason to fail a rollback. The open already
            // decided how to read the file — JetFormatBase.Detect reads an unknown ACE byte with the latest
            // known layout — and re-deriving it strictly here disagrees with that decision, so every rollback
            // on such a file threw although the file had opened and read perfectly well. The format the open
            // chose stands.
        }
    }

    /// <summary>Opens a savepoint in the current transaction; pass the handle to
    /// <see cref="RollbackToSavepoint"/> or <see cref="ReleaseSavepoint"/>.</summary>
    public Savepoint CreateSavepoint()
    {
        if (_active is null)
            throw new InvalidOperationException("No transaction is in progress.");
        return _active.Save(_txPageCount, _releasing.Count, _dependencies.Count, Allocator.State);
    }

    /// <summary>Rolls the transaction back to <paramref name="savepoint"/>: undoes every write made since it was
    /// created and drops pages allocated after it, leaving the savepoint (and the transaction) open.
    /// <paramref name="failed"/> as for <see cref="RollbackTransaction"/>.</summary>
    public void RollbackToSavepoint(Savepoint savepoint, bool failed = false)
    {
        if (_active is null)
            throw new InvalidOperationException("No transaction is in progress.");
        int releaseCount = _active.ReleaseCountAt(savepoint);
        int dependencyCount = _active.DependencyCountAt(savepoint);
        Storage.PageAllocator.AllocationState? allocation = _active.AllocationAt(savepoint);
        var (before, pageCount) = _active.TakeForRollbackTo(savepoint);
        RestoreOverlay(before, pageCount);
        if (allocation is not null) Allocator.RollBackTo(allocation, failed);
        RestoreKeptCounters(failed);
        _releasing.RemoveRange(releaseCount, _releasing.Count - releaseCount);
        // The writes that needed them are undone, so the conditions are no longer anything to hold the commit to —
        // and a key they held is free to be registered again by a write made after the rollback.
        _dependencies.RemoveRange(dependencyCount, _dependencies.Count - dependencyCount);
        _dependencyKeys.Clear();
        foreach ((_, _, object? key) in _dependencies)
            if (key is not null) _dependencyKeys.Add(key);
    }

    /// <summary>Releases <paramref name="savepoint"/>, merging its changes into the enclosing scope. Only the
    /// innermost open savepoint may be released.</summary>
    public void ReleaseSavepoint(Savepoint savepoint)
    {
        if (_active is null)
            throw new InvalidOperationException("No transaction is in progress.");
        _active.Release(savepoint);
    }

    /// <summary>Restores the overlay to a savepoint: each before-image is re-applied newest-first so the oldest
    /// snapshot wins for a page touched in several frames — a <c>null</c> image means the page was absent at the
    /// savepoint, so drop it. The logical page count is reset, dropping overlay pages the rolled-back frames
    /// allocated. Nothing touches disk or the shared cache; the overlay never left this channel.</summary>
    private void RestoreOverlay(List<KeyValuePair<int, byte[]?>> before, int pageCount)
    {
        foreach (var (page, image) in before)
        {
            if (image is null) _overlay.Remove(page);
            else _overlay[page] = image;
            _overlayParsed.Remove(page);
        }
        _txPageCount = pageCount;
        foreach (int page in _commitBaselines.Keys.Where(p => !_overlay.ContainsKey(p)).ToArray())
            _commitBaselines.Remove(page);
        ResyncFormatVersion();   // page 0 may have been one of the restored images
    }

    private byte[]? ReadCommittedPageOrNull(int pageNumber)
    {
        int committedPageCount = (int)(_cache.FileLength / PageSize);
        if (pageNumber < 0 || pageNumber >= committedPageCount) return null;

        // The cache's own array serves: it is never written into (a store replaces it), and a baseline is only
        // compared and, on a failed publish, written back — so a copy of it bought nothing, once per page a
        // transaction touched and again for each page at commit.
        if (_cache.TryGetArray(pageNumber, out byte[] cached)) return cached;

        _locks?.EnterShared(pageNumber);
        try
        {
            if (_cache.TryGetArray(pageNumber, out cached)) return cached;
            var buffer = new byte[PageSize];
            _stream.Seek((long)pageNumber * PageSize, SeekOrigin.Begin);
            _stream.ReadExactly(buffer);
            _codec?.DecryptPage(pageNumber, buffer);
            _cache.Adopt(pageNumber, buffer); // a baseline is only ever compared or published, never written into
            return buffer;
        }
        finally { _locks?.ExitShared(pageNumber); }
    }

    // One array is one image: the cache replaces an array rather than writing into it, so a baseline that is still
    // the committed array has not changed. Only a page reloaded since (evicted, read back) needs its bytes compared.
    private static bool SamePage(byte[]? left, byte[]? right) =>
        ReferenceEquals(left, right)
        || left is not null && right is not null && left.AsSpan().SequenceEqual(right);

    /// <summary>Retrieves a higher-layer parse of a page previously stored via <see cref="SetParsedPage"/>
    /// (e.g. an index page's decoded entries), or false if none is cached. The parse is dropped automatically
    /// when the page is written (any channel) or evicted, so a hit is always consistent with the current bytes.</summary>
    internal bool TryGetParsedPage(int pageNumber, out object? parsed)
    {
        // A page buffered in this transaction's overlay has uncommitted bytes; the shared parsed cache reflects
        // the committed image, so it is served from the transaction's own parses instead.
        if (_active is not null && _overlay.ContainsKey(pageNumber))
            return _overlayParsed.TryGetValue(pageNumber, out parsed);
        return _cache.TryGetParsed(pageNumber, out parsed);
    }

    /// <summary>Caches a higher-layer parse of a (resident) page so repeated reads — e.g. a B-tree descent that
    /// re-visits the same root/internal pages — can skip re-decoding it. The caller must not mutate the object
    /// afterwards, as it is shared with other readers of the same file.</summary>
    internal void SetParsedPage(int pageNumber, object parsed)
    {
        // A transaction-local parse goes with the transaction's bytes, never onto the shared (committed) entry.
        if (_active is not null && _overlay.ContainsKey(pageNumber))
        {
            _overlayParsed[pageNumber] = parsed;
            return;
        }
        _cache.SetParsed(pageNumber, parsed);
    }

    public void Flush() => _stream.Flush(flushToDisk: true);

    public void Dispose()
    {
        if (!_readOnly) _stream.Flush(flushToDisk: false);
        _stream.Dispose();
        PageCache.ReleaseKey(_identity); // last channel on this file drops the shared pool
        if (_ownsLocks) MonitorLockManager.ReleaseKey(_identity); // and the shared lock manager
    }
}

/// <summary>The kinds of write a read-only database refuses, each with its own message from ACE.</summary>
public enum ReadOnlyWrite
{
    /// <summary>An SQL INSERT or UPDATE: <i>"Operation must use an updateable query."</i></summary>
    Row,
    /// <summary>An SQL DELETE: <i>"Could not delete from specified tables."</i></summary>
    RowDelete,
    /// <summary>A change to a table's design, or the drop of a table, index or query:
    /// <i>"Cannot modify the design of table 'X'. It is in a read-only database."</i></summary>
    Design,
    /// <summary>A new query (CREATE VIEW/PROCEDURE), a make-table query, or a row written through the table API
    /// rather than SQL — as a DAO recordset's AddNew, Edit and Delete are (all verified):
    /// <i>"Cannot update. Database or object is read-only."</i></summary>
    DatabaseOrObject,
}
