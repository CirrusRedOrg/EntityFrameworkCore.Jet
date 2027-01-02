using System.Buffers.Binary;
using LibRed.Catalog;
using LibRed.Crypto;
using LibRed.Formats;
using LibRed.Pages;
using LibRed.Storage;

namespace LibRed.IO;

/// <summary>
/// The single primitive every higher layer reads through: page-aligned, optionally decrypted access to the database file,
/// the open transaction's pages, and this connection's part in Jet's multi-user locking. Owns the <see cref="FileStream"/>
/// and the resolved <see cref="JetFormatBase"/>.
/// </summary>
/// <remarks>What the connection holds lives in four places of its own: which of its owners holds each lock
/// (<see cref="LockLedger"/>), the open transaction's pages (<see cref="TransactionState"/>), the running statement
/// (<see cref="StatementScope"/>), and its batches, its commit slot and its tick (<see cref="BatchPublisher"/>) — the one
/// part another thread runs.</remarks>
public sealed class PageChannel : IDisposable
{
    private readonly FileStream _stream;
    private readonly bool _readOnly;
    private readonly string _path;

    // The file's identity (FileIdentity.Key), worked out once: it names this file in both shared registries, on the way in
    // and on the way out.
    private readonly string _identity;

    // Shared, write-through buffer pool for this file (one per physical file, shared by every channel open on it — see
    // PageCache). Never null after Open.
    private readonly PageCache _cache;

    // Page decryptor for a password-encrypted database (null when the file is unencrypted). Applied to every page as it
    // comes off disk; page 0 (the readable header) is a no-op inside the codec.
    private readonly IPageCodec? _codec;

    // Cross-handle page coordination, shared per file path, unless a manager is injected for a test: _ownsLocks says which,
    // so Dispose releases only the one acquired here.
    private readonly ILockManager? _locks;
    private readonly bool _ownsLocks;

    // This channel's registration as a Jet user of the file — its user number, its lock-file handle and the locks it holds
    // through it — or null when it has none: an exclusive open, off Windows, or an open ACE makes read-only or exclusive
    // because its lock file cannot be had (Open). One per channel, as each ACE connection is a user of its own, so the
    // operating system arbitrates between two channels of one process exactly as between two processes.
    private readonly JetUserRegistration? _user;

    // Guards the stream's position and the codec: another thread writes a waiting batch while the connection's may be reading.
    private readonly Lock _io = new();

    // The stream's handle, for the calls that go to the file by position and need none of the stream's buffering: the look
    // at the commit slots, the file's length, the flush. Asked of the stream once, under _io.
    private volatile Microsoft.Win32.SafeHandles.SafeFileHandle? _handle;

    private JetFormatBase _format;
    private long _seenSchemaGeneration;

    // Which of the connection's owners holds each of its locks.
    private readonly LockLedger _ledger;

    // The open transaction's pages and frames.
    private readonly TransactionState _tx = new();

    // The running statement.
    private readonly StatementScope _scope = new();

    // The connection's batches, its commit slot and its tick.
    private readonly BatchPublisher _publisher;

    // The pages the allocator has handed out that this channel has not yet published: free or reserved until now, so with
    // nothing committed on them — new pages, which a batch writes first. Not undone with a savepoint: a page taken, given
    // back and taken again is as new.
    private readonly HashSet<int> _taken = [];

    // The committed pages this session holds until it closes, in the order freed (page-05 §9.1).
    private readonly List<int> _released = [];

    // Counts the statements this channel has run, the hand-backs of their locks and the transactions ended
    // (StatementSerial).
    private long _statementSerial;

    // The running reference check (CheckReference).
    private bool _checkingReferences;
    private bool _lockingReferencedKeys;
    private bool _referencedKeyLocked;

    // Set by the first Dispose, on whichever thread makes it.
    private int _disposed;

    /// <summary>Writes the counting left to a statement's end for one table (<see cref="CountAtStatementEnd"/>).</summary>
    /// <param name="rows">The table's rows, in the order they went.</param>
    /// <param name="standing">How many of them, from the first, the statement had finished with
    /// (<see cref="AcceptCounters"/>); the rest it was still at work on.</param>
    /// <param name="failed">The statement failed: this is the counting its failure keeps.</param>
    /// <param name="last">The table is the statement's own — the first it wrote a row of — counted after those a cascade
    /// reached.</param>
    internal delegate void StatementCount(IReadOnlyList<HashSet<int>> rows, int standing, bool failed, bool last);

    private PageChannel(FileStream stream, JetFormatBase format, bool readOnly, bool exclusive, string path,
        IPageCodec? codec, ILockManager? locks, JetUserRegistration? user)
    {
        _stream = stream;
        _readOnly = readOnly;
        IsExclusive = exclusive;
        _format = format;
        _path = path;
        _codec = codec;
        _identity = FileIdentity.Key(path);
        _user = user;   // registered by Open, once the file was opened
        _ownsLocks = locks is null;
        _locks = locks ?? MonitorLockManager.AcquireKey(_identity);
        _cache = PageCache.AcquireKey(_identity, registered: _user is null ? null : (Handle, format));
        _ledger = new LockLedger(_user);
        Locks = new ConnectionLocks(this, _ledger, readOnly);
        // Between two attempts of a refused lock this channel lets the process's waiting batches be written.
        if (_user is not null) _user.BetweenAttempts = WaitRefused;
        _seenSchemaGeneration = _cache.SchemaGeneration;
        _cache.InitFileLength(stream.Length);
        // The commit slot this channel's batches write: slot 0 when it holds the file exclusively, its user's slot when it
        // is registered, none otherwise — a read-only channel never publishes a batch. The table's place is the same in every
        // version a raise can move the file to.
        int? commitSlot = !readOnly && (exclusive ? 0 : _user?.User) is { } slot
            ? format.CommitByteTableOffset + slot * format.CommitByteSlotSize
            : null;
        CatalogRewrite = new CatalogRewrite(this);
        Allocator = new PageAllocator(this);
        // Last: a registered user reads the commit slots on its tick, from its open.
        _publisher = new BatchPublisher(this, _cache, _ledger, commitSlot, _user?.User,
            defers: !JetEngineSettings.ImplicitCommitSync && !readOnly && (_user is not null || exclusive));
    }

    /// <summary>
    /// Opens a database file, sniffs its Jet/ACE version from page 0 and resolves the matching
    /// <see cref="JetFormatBase"/>.
    /// </summary>
    /// <remarks><see cref="JetOpenMode.ShareExclusive"/> takes the file for this channel alone (<c>FileShare.None</c>), as
    /// ACE's <c>Mode=Share Exclusive</c> does: the open fails while anyone else holds the file — with ACE's 3704 naming the
    /// lock file's first record, or its 3045 when there is none (<see cref="JetUserRegistration.RefusedOpen"/>) — and
    /// nobody else can open it until this channel closes. <see cref="JetOpenMode.ShareDenyWrite"/> keeps out writers
    /// alone. Operations that rewrite the whole file — changing a password or the page encoding — require
    /// <see cref="JetOpenMode.ShareExclusive"/>, exactly as ACE requires an exclusive connection for the same
    /// statements.</remarks>
    public static PageChannel Open(string path, JetOpenMode mode = JetOpenMode.Read, string? password = null,
        ILockManager? locks = null)
    {
        bool readOnly = mode is JetOpenMode.Read or JetOpenMode.ShareDenyWrite;
        bool exclusive = mode is JetOpenMode.ShareDenyWrite or JetOpenMode.ShareExclusive;
        // A writable shared open made as asked is refused where the default one takes what can be had (measured: DAO's
        // and Mode=ReadWrite's against a connection with no Mode).
        bool asAsked = mode == JetOpenMode.ReadWrite;
        // A Jet/ACE file is a shared-file database, so the default is to share read+write; coexisting handles stay coherent
        // through one per-file write-through pool (PageCache). A shared open, read-only included, opens the file and then
        // registers the channel as a Jet user of it, in ACE's order, as each ACE connection is one (locking.md §3); an
        // exclusive one takes no lock file, as ACE's. A lock file that cannot be had opens the file as ACE then does
        // (locking.md §2.5): access to it denied, read-only and shared for reading only; held open by another process, or
        // gone between its two opens, exclusively — and refused that, read-only as before. A read-only open is refused by
        // either with ACE's 3050. A file Windows will not share as asked is refused with what ACE reports from the lock file,
        // but that a writable shared open first tries it read-only, shared for reading only, registering as no user
        // (measured).
        JetUserRegistration? user = null;
        JetFormatBase? known = null;   // the format, once read from the stream the channel keeps
        FileStream stream;
        if (exclusive)
            stream = OpenFile(path, readOnly, readOnly ? FileShare.Read : FileShare.None)
                ?? throw new IOException(JetUserRegistration.RefusedOpen(path));
        else if (OpenFile(path, readOnly, FileShare.ReadWrite) is { } shared)
        {
            stream = shared;
            try
            {
                // The lock file is named by the format, which ACE has read from the file by now too — with the commit slots,
                // which say which numbers are to be had and whether the file was left mid-write.
                JetFormatBase detected = JetFormatBase.Detect(stream);
                user = JetUserRegistration.Connect(path, detected.IsAccdb, readOnly, () => ReadCommitTable(shared, detected),
                    out LockFileUnavailable unavailable);
                if (unavailable == LockFileUnavailable.None) known = detected;
                else
                {
                    stream.Dispose();
                    if (readOnly) throw new IOException(JetUserRegistration.CouldNotLockFileMessage);
                    if (asAsked)
                        throw new IOException(unavailable == LockFileUnavailable.InUse
                            ? JetUserRegistration.CouldNotLockFileMessage
                            : JetUserRegistration.CannotOpenOrWriteMessage(JetLockFile.PathFor(path, detected.IsAccdb)));
                    FileStream? alone = unavailable == LockFileUnavailable.InUse ? OpenFile(path, readOnly: false, FileShare.None) : null;
                    exclusive = alone is not null;
                    readOnly = alone is null;
                    stream = alone ?? OpenFile(path, readOnly: true, FileShare.Read)
                        ?? throw new IOException(JetUserRegistration.RefusedOpen(path));
                }
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }
        else
        {
            string refusal = JetUserRegistration.RefusedOpen(path);
            if (readOnly || asAsked) throw new IOException(refusal);
            stream = OpenFile(path, readOnly: true, FileShare.Read) ?? throw new IOException(JetUserRegistration.RefusedOpen(path));
            readOnly = true;
        }

        try
        {
            JetFormatBase format = known ?? JetFormatBase.Detect(stream);

            // Page 0 (always unencrypted) says whether the data pages are encrypted: a nonzero database key, with the
            // encryption descriptor in the clear on this page. Read through the stream, which may hand back what it read
            // before the channel registered as a user: what is taken from it here changes only under an exclusive holder.
            // The commit slots, which every other user changes, are never taken from it on an open others share.
            byte[] page0 = ReadPage0(stream, format, asItIsNow: false);
            // With no lock file to ask whether a slot's user is still writing, a slot left mid-write, or at a corrupted page,
            // refuses the open, as ACE's is refused (measured, locking.md §8.7). A registered user has looked already
            // (JetUserRegistration.Connect). An exclusive holder's file is nobody else's to change, so the slots are as the
            // page was read; an open that registers as no user looks at them as the file has them now.
            if (user is null && JetUserRegistration.LeftMidWrite(
                    exclusive ? page0.AsSpan(format.CommitByteTableOffset) : ReadCommitTable(stream, format)))
                throw new InvalidDataException(JetUserRegistration.UnrecognizedFormatMessage(path));
            int databaseKey = DatabaseDefinitionPage.ReadDatabaseKey(page0, format);
            // ACE (.accdb) may use Agile (XML descriptor) or the older Office "Standard"/CryptoAPI scheme (binary
            // descriptor), each with a password, tried in that order; the pre-ACE Jet 4 format (.mdb and the .mdw workgroup
            // file) uses the legacy RC4 scheme keyed by the database key alone (no password).
            IPageCodec? codec = format.IsAccdb
                ? (IPageCodec?)AgileEncryption.TryCreate(page0, databaseKey, password, format)
                    ?? OfficeStandardEncryption.TryCreate(page0, databaseKey, password, format)
                : JetLegacyEncryption.TryCreate(databaseKey);

            // A nonzero database key with no codec recognising the descriptor is an unsupported scheme: fail clearly rather
            // than decode ciphertext as plaintext.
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

            return new PageChannel(stream, format, readOnly, exclusive, path, codec, locks, user);
        }
        catch
        {
            stream.Dispose();
            user?.Dispose();
            throw;
        }
    }

    // Page 0, read in full. With asItIsNow, as the file has it at this moment, on the handle itself — what a look at the
    // commit slots needs; without, through the stream. A file too short to hold one page is truncated, not a database.
    private static byte[] ReadPage0(FileStream stream, JetFormatBase format, bool asItIsNow)
    {
        var page0 = new byte[format.PageSize];
        int read;
        if (asItIsNow) read = RandomAccess.Read(stream.SafeFileHandle, page0, 0);
        else
        {
            stream.Seek(0, SeekOrigin.Begin);
            read = stream.ReadAtLeast(page0, page0.Length, throwOnEndOfStream: false);
        }
        if (read < page0.Length)
            throw new InvalidDataException(
                $"The file is {stream.Length} bytes, shorter than the {format.PageSize}-byte page 0 a "
                + $"{format.Version} database begins with.");
        return page0;
    }

    // The commit-slot table as the file has it now: ACE reads page 0 in full for it (measured).
    private static byte[] ReadCommitTable(FileStream stream, JetFormatBase format) =>
        ReadPage0(stream, format, asItIsNow: true)[format.CommitByteTableOffset..];

    // The database file opened for reading, or for reading and writing, shared as asked; null when Windows refuses with a
    // sharing violation.
    private static FileStream? OpenFile(string path, bool readOnly, FileShare share)
    {
        try { return new FileStream(path, FileMode.Open, readOnly ? FileAccess.Read : FileAccess.ReadWrite, share); }
        catch (IOException e) when (e.HResult == JetUserRegistration.SharingViolation) { return null; }
    }

    // ----- What the channel is.

    /// <summary>Whether this channel keeps others out of the file — everyone (<see cref="JetOpenMode.ShareExclusive"/>) or
    /// writers (<see cref="JetOpenMode.ShareDenyWrite"/>).
    /// Rewriting the file as a whole is only allowed on such a channel.</summary>
    public bool IsExclusive { get; }

    /// <summary>The database file this channel reads and writes.</summary>
    internal string Path => _path;

    /// <summary>Whether this channel was opened read-only, so it can never write a page.</summary>
    internal bool IsReadOnly => _readOnly;

    /// <summary>The Jet user number this channel holds on the file — each channel its own — or null when it is not
    /// registered: an exclusive open, off Windows, or an open made read-only or exclusive because its lock file cannot be
    /// had (see <see cref="Open"/>).</summary>
    internal int? UserNumber => _user?.User;

    /// <summary>When this Jet user locks MSysObjects' definition page and writes it unchanged, once it has added or removed a
    /// row of a system table (locking.md §7.5).</summary>
    internal CatalogRewrite CatalogRewrite { get; }

    /// <summary>The allocator owning this channel's page allocation and release paths.</summary>
    internal PageAllocator Allocator { get; }

    /// <summary>The rules of the table, long-value and referenced-key locks this channel's connection holds.</summary>
    internal ConnectionLocks Locks { get; }

    /// <summary>The TDEF counters the open transaction keeps through a rollback (<see cref="KeepThroughRollback"/>).</summary>
    internal TdefCounters Counters { get; } = new();

    /// <summary>Bars new connections, or admits them again, through this channel's registration
    /// (<see cref="JetUserRegistration.SetConnectionControl"/>); a channel that is not registered does nothing.</summary>
    internal void SetConnectionControl(bool bar) => _user?.SetConnectionControl(bar);

    /// <summary>Whether no other Jet user is connected, by ACE's probe of the other users' group-0 bytes
    /// (<see cref="JetUserRegistration.TryLockOthers"/>), and if so runs <paramref name="alone"/> holding them — as ACE holds
    /// them while it locks and reads page 1 to give pages back (locking.md §5.6) — and lets them go. With another user
    /// connected it runs nothing and returns false. A channel that is no Jet user is alone by definition.</summary>
    internal bool WhileAlone(Action? alone = null)
    {
        if (_user is null)
        {
            alone?.Invoke();
            return true;
        }
        if (!_user.TryLockOthers()) return false;
        try { alone?.Invoke(); }
        finally { _user.UnlockOthers(); }
        return true;
    }

    /// <summary>Refuses <paramref name="write"/> when this channel is read-only, with ACE's message for that kind of write;
    /// <paramref name="objectName"/> names the table or query a design change is to.</summary>
    /// <remarks>ACE reports these first, before the read-only refusal: the syntax, a name's legality, and a missing table,
    /// query, column, index or constraint that the statement finds or drops. It reports these after it: an INSERT's column
    /// list and values, a duplicate name, an index's columns, a relationship's target (verified vs ACE). So each writer calls
    /// this between the two, and the refusals at the first page written are only what a writer that misses it meets.</remarks>
    internal void RefuseIfReadOnly(ReadOnlyWrite write, string? objectName = null)
    {
        if (!_readOnly) return;
        throw new InvalidOperationException(CannotWriteMessage(write, objectName));
    }

    /// <summary>ACE's message for <paramref name="write"/> refused: on a read-only database (<see cref="RefuseIfReadOnly"/>),
    /// and for an <c>UPDATE</c>'s and a <c>DELETE</c>'s table-write lock refused (<see cref="JetUserRegistration.Lock"/>) —
    /// the same text (measured).</summary>
    internal static string CannotWriteMessage(ReadOnlyWrite write, string? objectName = null) => write switch
    {
        ReadOnlyWrite.Row => "Operation must use an updateable query.",
        ReadOnlyWrite.RowDelete => "Could not delete from specified tables.",
        ReadOnlyWrite.Design => $"Cannot modify the design of table '{objectName}'. It is in a read-only database.",
        _ => "Cannot update. Database or object is read-only.",
    };

    // ----- The format.

    /// <summary>The resolved on-disk format, refreshed when another handle publishes a schema change. A database's format
    /// version can move up in place when DDL introduces a type that needs a newer one, which is what Access itself does.
    /// Local upgrades and rollback update the same format state.</summary>
    public JetFormatBase Format
    {
        get
        {
            if (_seenSchemaGeneration != _cache.SchemaGeneration)
                ResyncFormatVersion();
            return _format;
        }
    }

    /// <summary>The shared invalidation generation for catalog/format state on this file.</summary>
    internal long SchemaGeneration => _cache.SchemaGeneration;

    public int PageSize => _format.PageSize;

    /// <summary>The most pages a file can hold: ACE's 2 GiB limit (524288 Jet4/ACE pages).</summary>
    internal int MaxPageCount => (int)((1L << 31) / PageSize);

    internal void MarkSchemaChanged()
    {
        if (_tx.Active is not null) _tx.SchemaDirty = true;
        else
        {
            // A design change made with no transaction open has written its pages in transactions of their own: they are in
            // the file as it ends, as ACE writes a design change inside the call (locking.md §8.2).
            WriteWaiting();
            _cache.MarkSchemaChanged();
        }
    }

    /// <summary>
    /// Raises the file's format version byte (page 0, <c>0x14</c>) to <paramref name="version"/>, in place, clears the minor
    /// byte at <c>0x15</c> as ACE's own raise does, and swaps <see cref="Format"/> to match. Returns false — writing nothing
    /// — when the file already meets it. The ACE format classes above 0x02 override nothing but
    /// <see cref="JetFormatBase.Version"/>, so the swap changes what the database reports about itself and nothing about how
    /// it is parsed.
    /// </summary>
    /// <remarks>A raise is kept through the rollback of the transaction that made it, and of the statement, as ACE keeps
    /// it: a statement that fails after it has raised the version, and a <c>ROLLBACK</c> of one that succeeded, leave the
    /// file raised (measured, docs/format/page-00-database.md). The rollback makes the raise again (<see cref="RollbackTransaction"/>,
    /// <see cref="RollbackToSavepoint"/>).</remarks>
    internal bool RaiseFormatVersion(byte version)
    {
        byte[] page0 = ReadPage(0).Span.ToArray();
        if (JetFormatBase.ReadVersionByte(page0) >= version) return false;

        // A Jet MDB carries the "Standard Jet DB" identifier, which JetFormatBase.Detect pairs with version 0x00/0x01 only:
        // raising one to an ACE version writes a file nothing can reopen.
        if (!Format.IsAccdb)
            throw new NotSupportedException(
                $"Cannot raise this database to version 0x{version:X2}: it is a Jet MDB " +
                $"(\"{JetFormatBase.JetIdentifier}\"), and only an ACCDB can take that version. " +
                "The statement needs a data type this format cannot store.");

        Format.WriteVersion(page0, version, minor: 0x00);
        // Page 0 is locked where the statement that raises the version locks it, after the pages its version properties
        // take (SchemaEditor.DeclareMinimumVersion) — or as it commits.
        LockAtCommit(0);
        WritePage(0, page0);
        _format = JetFormatBase.FromVersionByte(version);
        if (_tx.Active is not null) _tx.FormatRaisedTo = version;
        return true;
    }

    /// <summary>Re-derives <see cref="Format"/> from the version byte now visible on page 0 — after a rollback that may have
    /// discarded a raise, and when another handle's schema change becomes visible, since a raise is something another
    /// connection can do to this file.</summary>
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
            // A version byte this build does not know is not a reason to fail a rollback: the open already decided how to
            // read the file, and that decision stands.
        }
    }

    // ----- The file. These touch nothing the connection's thread owns: the stream and the codec under _io, the lock
    // manager, the cache and the handle — so the publisher calls them from whichever thread writes a batch.

    internal Microsoft.Win32.SafeHandles.SafeFileHandle Handle
    {
        get
        {
            if (_handle is { } handle) return handle;
            lock (_io) return _handle ??= _stream.SafeFileHandle;
        }
    }

    // The refusal of a page number that cannot exist in this file: page numbers come out of the file itself, so a bad one is
    // corruption.
    private static InvalidDataException OutsideDatabase(int pageNumber, int pageCount) =>
        new($"Page {pageNumber} is outside the database, which holds {pageCount} pages.");

    // One page read from the file at its place and decrypted (page 0 is a no-op inside the codec). A read the file refuses
    // is ACE's 3046, as a write is (measured, locking.md §8.6).
    private void ReadFromFile(int pageNumber, Span<byte> destination)
    {
        lock (_io)
        {
            try
            {
                _stream.Seek((long)pageNumber * PageSize, SeekOrigin.Begin);
                _stream.ReadExactly(destination);
            }
            catch (IOException refused) when (FileRefuses(refused)) { throw CouldNotSave(refused); }
            _codec?.DecryptPage(pageNumber, destination);
        }
        // A page read from the file may name pages another user has appended since this user last measured it: the length is
        // measured with each such read, so a page it names is not refused as past the file's end.
        if (_user is not null) _cache.SetFileLength(FileLengthOnDisk());
    }

    /// <summary>Writes a whole page to the file and hands it to the cache, under the publish gate: one page of a batch
    /// (<see cref="BatchPublisher"/>).</summary>
    /// <remarks><paramref name="source"/> is a whole page the cache takes over as it stands, so it must be one nothing writes
    /// into again.</remarks>
    internal void WritePageToFile(int pageNumber, byte[] source)
    {
        _locks?.EnterExclusive(pageNumber);
        try
        {
            // Page 0 ends in the commit-slot table, and every slot but this user's own belongs to another user, who writes it
            // with no lock (locking.md §8.1). ACE writes the page whole all the same (measured: a format-version raise),
            // the table as it has it; here the table is taken from the file as the page is written — this user's slot
            // as the batch has just written it — so that a slot another user moved since the page was locked stays.
            if (pageNumber == 0 && _cache.FileLength >= PageSize)
            {
                byte[] merged = new byte[PageSize];
                ReadFromFile(0, merged);
                source.AsSpan(0, _format.CommitByteTableOffset).CopyTo(merged);
                source = merged;
            }

            // The cache holds plaintext and the disk ciphertext: a copy is encrypted on the way to disk.
            ReadOnlySpan<byte> toDisk = source.AsSpan(0, PageSize);
            if (_codec is not null)
            {
                byte[] encrypted = source.AsSpan(0, PageSize).ToArray();
                lock (_io) _codec.EncryptPage(pageNumber, encrypted);
                toDisk = encrypted;
            }

            // A page past the end of the file lies inside it by now: the batch's one-byte write grew the file over its new
            // pages first.
            long offset = (long)pageNumber * PageSize;
            lock (_io)
            {
                try
                {
                    _stream.Seek(offset, SeekOrigin.Begin);
                    _stream.Write(toDisk);
                }
                catch (IOException refused) when (FileRefuses(refused)) { throw CouldNotSave(refused); }
            }
            if (offset + PageSize > _cache.FileLength)
                _cache.SetFileLength(Math.Max(FileLengthOnDisk(), offset + PageSize));

            // Write through: the pool now holds the just-written plaintext image.
            _cache.Adopt(pageNumber, source);
        }
        finally { _locks?.ExitExclusive(pageNumber); }
    }

    /// <summary>Writes <paramref name="bytes"/> at <paramref name="offset"/> on the handle, as one call to the operating
    /// system: a batch's one-byte growth of the file, and its commit slot. A write the file refuses is ACE's 3046.</summary>
    internal void WriteAt(ReadOnlySpan<byte> bytes, long offset)
    {
        try { RandomAccess.Write(Handle, bytes, offset); }
        catch (IOException refused) when (FileRefuses(refused)) { throw CouldNotSave(refused); }
    }

    /// <summary>Cuts the file back to <paramref name="length"/> bytes: a failed batch's growth taken back.</summary>
    internal void CutFileBack(long length)
    {
        lock (_io) _stream.SetLength(length);
        _cache.SetFileLength(length);
    }

    /// <summary>Hands what the file has been written to the disk: ACE's FlushFileBuffers (locking.md §8.8).</summary>
    internal void FlushToDisk() => RandomAccess.FlushToDisk(Handle);

    // The page as the file has it — through the cache — or null past the file's end, as this process knows its length. A
    // page read from the file goes into the cache, under a shared page lock so that a concurrent cross-handle write of it
    // cannot tear the read, the cache asked again under it.
    internal byte[]? ReadFilePageOrNull(int pageNumber)
    {
        if (pageNumber < 0 || pageNumber >= FilePageCount) return null;

        // The cache's own array serves: it is never written into (a store replaces it), and a baseline is only compared and,
        // on a failed publish, written back.
        if (_cache.TryGetArray(pageNumber, out byte[] cached)) return cached;

        _locks?.EnterShared(pageNumber);
        try
        {
            if (_cache.TryGetArray(pageNumber, out cached)) return cached;
            var buffer = new byte[PageSize];
            ReadFromFile(pageNumber, buffer);
            _cache.Adopt(pageNumber, buffer);
            return buffer;
        }
        finally { _locks?.ExitShared(pageNumber); }
    }

    /// <summary>The file's length as it is now: for a registered user measured, since another user appends without telling
    /// this process until its slot is next read (locking.md §9.1); otherwise the length this process's channels keep, which
    /// only they change.</summary>
    internal long FileLengthOnDisk() => _user is null
        ? _cache.FileLength
        : Math.Max(_cache.FileLength, RandomAccess.GetLength(Handle));

    internal bool IsZeroPage(ReadOnlySpan<byte> page) => page[..PageSize].IndexOfAnyExcept((byte)0) < 0;

    // A write the file refuses — another program's lock on those bytes of the database itself — is ACE's 3046, whichever
    // write of a batch it is: a page, the byte that grows the file, the commit slot (measured, locking.md §8.6).
    private static bool FileRefuses(IOException failure) => failure.HResult == JetUserRegistration.LockViolation;

    private static InvalidOperationException CouldNotSave(IOException refused) =>
        new(JetUserRegistration.CouldNotSaveMessage, refused);

    /// <summary>Whether <paramref name="failure"/> is a batch the file refused a write or a read of and that left the file as
    /// it was (<see cref="BatchPublisher"/>): what ACE's close meets as it writes what waits and reports nothing of
    /// (measured, locking.md §8.6). Nothing else is — not a write that failed otherwise, nor a batch that could not be taken
    /// back, which leaves the file mid-publish.</summary>
    internal static bool IsFileRefusal(Exception failure) =>
        failure is InvalidOperationException { InnerException: IOException refused } && FileRefuses(refused);

    // One array is one image: the cache replaces an array rather than writing into it, so a baseline that is still the
    // committed array has not changed. Only a page reloaded since needs its bytes compared. Page 0's commit-slot table is not
    // part of it: every batch, ours or another user's, changes a slot there, and no page write carries the table, so a
    // difference confined to it is no conflict.
    internal bool SamePage(int page, byte[]? left, byte[]? right) =>
        ReferenceEquals(left, right)
        || left is not null && right is not null
            && left.AsSpan(0, page == 0 ? _format.CommitByteTableOffset : PageSize)
                .SequenceEqual(right.AsSpan(0, page == 0 ? _format.CommitByteTableOffset : PageSize));

    public void Flush()
    {
        lock (_io) _stream.Flush(flushToDisk: true);
    }

    // ----- The page as this connection has it: its open transaction's image, else what it has committed and waits to be
    // written, else the committed page — through the cache, from the file on a miss.

    /// <summary>Number of pages currently in the file — or, inside a transaction, the logical count including pages the
    /// transaction has written past them. Read from the shared cache's record of the file's length, so it costs no
    /// syscall.</summary>
    /// <remarks>Inside a transaction it is never less than the file's own count: another handle can commit pages onto the end
    /// of the file while this transaction is open, and a row, index entry or long value on one of them is committed data this
    /// transaction must be able to read.</remarks>
    public int PageCount => _tx.Active is not null ? Math.Max(_tx.PageCount, CommittedPageCount) : CommittedPageCount;

    /// <summary>Has the open transaction count <paramref name="pages"/> pages, if it counts fewer: it is about to write past
    /// pages the file does not have, handed out to nobody here. They are no pages of the transaction's: one another user
    /// writes meanwhile is read as any page of the file is.</summary>
    internal void CountPagesTo(int pages) => _tx.PageCount = Math.Max(_tx.PageCount, pages);

    /// <summary>Whether there is a page to read at <paramref name="pageNumber"/>: the file's, one that waits to be written,
    /// or one the open transaction has written — not one a transaction only counted (<see cref="CountPagesTo"/>).</summary>
    internal bool HasPage(int pageNumber) =>
        pageNumber < FilePageCount || WaitingWith(pageNumber) is not null || Written(pageNumber) is not null;

    // The pages committed as this channel sees them: the file's, and those its waiting batch appends.
    private int CommittedPageCount => Math.Max(FilePageCount, _publisher.Waiting?.PageCount ?? 0);

    // The pages of the file, as this process knows its length.
    private int FilePageCount => (int)(_cache.FileLength / PageSize);

    /// <summary>Changes whenever a committed page image this channel reads is replaced or removed: in the cache, or in the
    /// batch of its own that waits to be written.</summary>
    internal long ImageGeneration => _cache.ImageGeneration + _publisher.WaitingGeneration;

    /// <summary>Reads a single page into a freshly allocated buffer.</summary>
    public PageBuffer ReadPage(int pageNumber)
    {
        var buffer = new byte[PageSize];
        ReadPage(pageNumber, buffer);
        return new PageBuffer(buffer, pageNumber);
    }

    /// <summary>Reads a single page into the supplied buffer (must be at least <see cref="PageSize"/>).</summary>
    public void ReadPage(int pageNumber, Span<byte> destination)
    {
        if (destination.Length < PageSize)
            throw new ArgumentException($"Buffer must be at least {PageSize} bytes.", nameof(destination));
        PageImage(pageNumber).AsSpan(0, PageSize).CopyTo(destination);
    }

    /// <summary>Returns a page backed by the image this channel has of it, without copying it out — a zero-allocation read
    /// for callers that consume the bytes without mutating them. Copy-on-write keeps an existing image stable, but it is no
    /// longer current after a write or eviction: a caller retaining it as a decode identity must compare it with a fresh read
    /// before reusing the decode.</summary>
    internal PageBuffer ReadPageShared(int pageNumber) => new(PageImage(pageNumber), pageNumber);

    // The page as this connection has it (see above): past the file and the transaction's pages, refused.
    private byte[] PageImage(int pageNumber)
    {
        if (Written(pageNumber) is { } record) return record.Image!;
        return Committed(pageNumber) ?? throw OutsideDatabase(pageNumber, PageCount);
    }

    // The open transaction's record of the page, when it has an image of it: the page as this connection has it.
    private PageRecord? Written(int pageNumber) =>
        _tx.Active is not null && _tx.Find(pageNumber) is { Image: not null } record ? record : null;

    // The batch of this channel's that waits to be written, when it holds the page: the page as this channel has it
    // committed, which the cache does not have yet.
    private PageBatch? WaitingWith(int pageNumber) =>
        _publisher.Waiting is { } waiting && waiting.Images.ContainsKey(pageNumber) ? waiting : null;

    // The page as this channel has it committed — what it committed and waits to be written, else the file's — or null
    // past the file's end.
    private byte[]? Committed(int pageNumber) =>
        WaitingWith(pageNumber) is { } waiting ? waiting.Images[pageNumber] : ReadFilePageOrNull(pageNumber);

    /// <summary>Retrieves a higher-layer parse of a page previously stored via <see cref="SetParsedPage"/>, or false if none
    /// is cached. The parse is dropped automatically when the page is written (any channel) or evicted, so a hit is always
    /// consistent with the current bytes.</summary>
    internal bool TryGetParsedPage(int pageNumber, out object? parsed)
    {
        // A page the transaction has an image of has uncommitted bytes: its parse is the transaction's own.
        if (Written(pageNumber) is { } record)
        {
            parsed = record.Parsed;
            return parsed is not null;
        }
        return TryGetCommittedParsed(pageNumber, out parsed);
    }

    // The parse of the page as this channel has it committed: its waiting batch's, else the cache's.
    private bool TryGetCommittedParsed(int pageNumber, out object? parsed) =>
        WaitingWith(pageNumber) is { } waiting
            ? waiting.Parsed.TryGetValue(pageNumber, out parsed)
            : _cache.TryGetParsed(pageNumber, out parsed);

    /// <summary>Caches a higher-layer parse of a (resident) page so repeated reads can skip re-decoding it. The caller must
    /// not mutate the object afterwards, as it is shared with other readers of the same file.</summary>
    internal void SetParsedPage(int pageNumber, object parsed)
    {
        // A transaction-local parse goes with the transaction's bytes, never onto the shared (committed) entry; nor does the
        // parse of a page that waits to be written: the cache still holds the image before it.
        if (Written(pageNumber) is { } record) record.Parsed = parsed;
        else if (WaitingWith(pageNumber) is { } waiting) waiting.Parsed[pageNumber] = parsed;
        else _cache.SetParsed(pageNumber, parsed);
    }

    // ----- Statements.

    /// <summary>The running statement, or null outside every scope.</summary>
    internal StatementScope? Statement => _scope.Depth > 0 ? _scope : null;

    /// <summary>Names the stretch of the running statement over which the table read locks that cover its reads stay held,
    /// its own and its transaction's — from its outermost scope's beginning, from its hand-back of its own
    /// (<see cref="HandBackResult"/>), or from the end of a transaction inside it — to the next of those or the scope's end —
    /// or 0 outside every scope. A table told its read lock is held under one value need not ask again while this still
    /// reads that value (<see cref="Table.LockForRead"/>).</summary>
    internal long StatementSerial => _scope.Depth == 0 ? 0 : _statementSerial;

    /// <summary>Runs a logical read against one committed page-set generation. Shared: other readers on this file run
    /// concurrently; only a publication excludes them. The outermost scope is a statement: the table locks it took for
    /// itself go when it ends, unless its result takes them over (<see cref="LockTable"/>, <see cref="HandBackResult"/>).
    /// <paramref name="own"/> says the scope is one the database's caller opens (<see cref="JetDatabase.ReadConsistent{T}"/>),
    /// a statement on its own; one Core opens for itself is not.</summary>
    internal T ReadConsistent<T>(Func<T> action, bool own = false) =>
        RunStatement(() => _cache.ReadConsistent(action), own);

    /// <summary>Runs a logical write with every other reader and writer on this file excluded, so its pages publish as one
    /// unit. A statement, as <see cref="ReadConsistent{T}"/> is: one that succeeds inside a transaction still open when it
    /// returns leaves what it took of the global maps, and the AutoNumbers it drew, to be written ahead of the COMMIT before
    /// it lets the gate go — one that fails there, once rolled back, the AutoNumbers (<see cref="PublishAheadOfCommit"/>).
    /// <paramref name="own"/> is as for <see cref="ReadConsistent{T}"/>.</summary>
    internal T WriteExclusive<T>(Func<T> action, bool own = false) => RunStatement(() => _cache.PublishLocked(() =>
    {
        T result;
        try { result = action(); }
        catch when (_scope.Depth == 1)
        {
            PublishAheadOfCommit(failed: true);
            throw;
        }
        if (_scope.Depth == 1) PublishAheadOfCommit(failed: false);
        return result;
    }), own);

    // Runs ReadConsistent's or WriteExclusive's work in a scope of this channel, the outermost of which is a statement. It is
    // run once: a page it locks is read from the file under the lock and the statement goes on from it, as ACE's does
    // (locking.md §9.3).
    private T RunStatement<T>(Func<T> scoped, bool own)
    {
        // A statement of the database's caller, on its own: one Core opens for itself — the look's, a close's — is not. What
        // waits to be written is written first, as ACE's next statement on its own writes it before it takes its first lock
        // (measured, locking.md §8.2).
        if (own && Statement is null && !InTransaction)
        {
            WriteWaiting();
            LookBeforeStatement();
        }
        BeginScope();
        try { return scoped(); }
        finally { EndScope(); }
    }

    // The outermost scope is a statement: it lets go of the results before it that were never read
    // (ConnectionLocks.StatementBegins), and notes how deep the transaction was as it began.
    private void BeginScope()
    {
        if (!_scope.Enter(TransactionDepth)) return;
        _statementSerial++;
        Locks.StatementBegins();
    }

    private void EndScope()
    {
        if (!_scope.Leave()) return;
        // The rows it considered end with it; then its own locks — a design change on its own has written its batch inside
        // the statement, and its long-value byte goes with it there, as ACE's goes right after the batch (measured).
        try { EndConsideredRows(); }
        finally { Locks.StatementEnded(later: !_scope.DesignWritten); }
        _ledger.AssertBalanced();
    }

    // The rows the running statement considered (LockForRow) end: each row's hold sits on top of its frame's, or of the
    // waiting batch's the frame's moved to, so this keeps no page. Called as the statement or its transaction ends, and as
    // a rollback to a savepoint lets the frames above it go; an abandoned transaction takes them itself (AbandonTransaction).
    private void EndConsideredRows() => _ledger.Release(TakeConsideredRows());

    // The rows the running statement considered, taken out of the ledger's rows the newest first, for the caller to let go.
    private Hold[] TakeConsideredRows()
    {
        Hold[] rows = _ledger.Detach(_ledger.Rows);
        Array.Reverse(rows);
        return rows;
    }

    /// <summary>The look at the global maps a statement on its own makes as it begins, once pages have been given back since
    /// the session last looked (<see cref="PageAllocator.Look"/>): in a transaction of its own, whose batch — page 1 and the
    /// slot — is written before the statement takes its first lock, as ACE's is. Refused — another user connected, or page 1
    /// held past the retries — it is asked a second time, as ACE asks twice as a statement begins (measured), and the
    /// statement goes on without it.</summary>
    private void LookBeforeStatement()
    {
        if (_readOnly) return;
        for (int ask = 0; ask < 2 && Allocator.IsLookDue; ask++)
            WriteExclusive(() =>
            {
                BeginTransaction();
                try
                {
                    Allocator.Look();
                    CommitTransaction();   // written now: its batch holds no new page, and the stream nothing to flush
                }
                catch
                {
                    RollbackTransaction();
                    throw;
                }
                return true;
            });
    }

    /// <summary>The statement hands back a result whose rows its caller reads after it returns: the table locks the statement
    /// has taken go to the result, which holds them until it has been read, as ACE's open reader holds the table's read byte
    /// until it is closed (measured, locking.md §6.5, §8.2). Called by the statement as it returns, inside its outermost
    /// scope; null when there is nothing to hand over.</summary>
    internal OpenResult? HandBackResult()
    {
        if (_scope.Depth != 1 || Locks.HandBackStatementTables() is not { } result) return null;
        _statementSerial++;   // the statement holds them no longer: a table read after this asks again
        return result;
    }

    /// <summary>Takes the table locks ACE takes for <paramref name="use"/> of the table whose definition is on
    /// <paramref name="tdefPage"/> (<see cref="ConnectionLocks.LockTable"/>), then does what the channel does once a
    /// statement has them: rewrites the catalog's definition page for a statement writing two tables, and locks again a
    /// definition page a design change reads that the transaction published early.</summary>
    /// <returns>What <see cref="ConnectionLocks.LockTable"/> returns.</returns>
    internal bool LockTable(int tdefPage, string name, TableUse use, out OpenResult? result)
    {
        // A read outside every statement opens the table as a recordset is opened, and ACE's OpenRecordset writes what waits
        // to be written before it takes its first lock, as a statement on its own does (measured, locking.md §8.2).
        if (_publisher.Waiting is not null && Statement is null && !InTransaction && use == TableUse.Read) WriteWaiting();
        if (!Locks.LockTable(tdefPage, name, use, out result)) return false;
        // A statement writing two tables rewrites the catalog's definition page (CatalogRewrite.TableLocked). A design change
        // says so itself, once it is one ACE's rewrites it for (CatalogRewrite.DesignChange).
        if (use != TableUse.Design) CatalogRewrite.TableLocked(write: use is not (TableUse.Read or TableUse.Reference));

        // A design change reads the definition page and lays it out afresh, which can move the counters on it: a page let go
        // after an early publication is locked again first, so what it reads already carries the file's counting.
        if (use == TableUse.Design && _tx.Find(tdefPage) is { PublishedEarly: not null }) LockForUpdate(tdefPage);
        return true;
    }

    /// <summary>Runs <paramref name="reference"/> on <paramref name="values"/>: the check of the reference a row makes
    /// through <paramref name="relationship"/>, made as the row's key goes into that relationship's index
    /// (<see cref="RowInserter.CheckReferences"/>). Returns why the row is refused, or null. A key the check seeks in a table
    /// a statement opened is the key the foreign key references: the table's read byte is taken for the seek alone, and the
    /// index pages the seek goes down are locked as ACE locks them (<see cref="CheckingReferences"/>).</summary>
    internal string? CheckReference(Func<object?[], LogicalIndexDef, string?> reference, object?[] values, LogicalIndexDef relationship)
    {
        (bool outer, bool outerKeys, bool outerLocked) = (_checkingReferences, _lockingReferencedKeys, _referencedKeyLocked);
        _checkingReferences = true;
        _lockingReferencedKeys = relationship.ForeignKeyType != ForeignKeyType.OutgoingNoIndex;
        _referencedKeyLocked = false;
        try { return reference(values, relationship); }
        finally { (_checkingReferences, _lockingReferencedKeys, _referencedKeyLocked) = (outer, outerKeys, outerLocked); }
    }

    /// <summary>Whether what runs now is a row's reference check (<see cref="CheckReference"/>): an index seek of a table a
    /// statement opened is then a child row's seek of the key it references (<see cref="Table.SeekRowsWithIds"/>).</summary>
    internal bool CheckingReferences => _checkingReferences;

    /// <summary>Whether the seek of a reference check takes ACE's shared byte on each index page it goes down, held for the
    /// transaction (<see cref="ConnectionLocks.LockPage"/>, <see cref="IndexTree.Seek"/>): not for a relationship declared
    /// <c>NO INDEX</c>, whose check ACE makes under the parent's read byte and no page lock (measured).</summary>
    internal bool LockingReferencedKeys => _checkingReferences && _lockingReferencedKeys;

    /// <summary>The running reference check has locked the index pages its seek went down — or, for a <c>NO INDEX</c>
    /// relationship, made its seek under the parent's read byte: the key is held as ACE holds it, and its transaction's
    /// commit has nothing to check again (<see cref="DependOn"/>).</summary>
    internal void ReferencedKeyLocked() => _referencedKeyLocked = true;

    // ----- Locks on pages, and the read under them.

    /// <summary>Takes the lock on <paramref name="page"/> in the page write/read region for <paramref name="purpose"/>, held
    /// by <paramref name="owner"/> (<see cref="LockLedger.Take"/>), and, when the lock is newly taken, reads the page from the
    /// file under it (<see cref="ReadUnderLock"/>). A lock joined reads nothing. A write lock refused — the answer null, or
    /// the refusal thrown — reads nothing either, and the image the cache held of the page is let go, so this connection's
    /// next read of it is the file's: ACE reads a page another user held against its <c>UPDATE</c> as the file has it from
    /// then on, before its poll (measured, locking.md §9.3) — and so it reads, without the byte it was refused, the page a
    /// long value is looked for on again (<see cref="JetLockPurpose.LongValueAgain"/>).</summary>
    /// <returns>The hold; null when refused with nothing held. A read that fails lets the lock go.</returns>
    internal Hold? LockThenRead(LockOwner owner, int page, bool exclusive, JetLockPurpose purpose)
    {
        Hold? hold = null;
        bool newlyTaken = false;
        try { hold = _ledger.Take(owner, JetLockRegion.WriteRead, page, exclusive, purpose, out newlyTaken); }
        finally
        {
            if (hold is null && (exclusive || purpose == JetLockPurpose.LongValueAgain)) _cache.Remove(page);
        }
        if (!newlyTaken) return hold;
        try
        {
            ReadUnderLock(page);
        }
        catch
        {
            _ledger.Release(hold!);
            throw;
        }
        return hold;
    }

    /// <summary>Has <paramref name="page"/> read from the file as a lock on it is newly taken — a page's own lock, or for a
    /// table's definition page the table's: the image the cache held of it is let go, so the read that follows under the lock
    /// is the file's. ACE reads a page from the file when its lock is taken, whatever it has cached, and goes on from the page
    /// as read (measured, locking.md §9.3).</summary>
    internal void ReadUnderLock(int page)
    {
        bool had = _cache.TryGetArray(page, out byte[] before);
        _cache.Remove(page);
        // Another user may have grown the file since this channel last measured it.
        _cache.SetFileLength(FileLengthOnDisk());
        // What the statement read of the page before it locked it is what it now goes on from only when the page as read
        // under the lock is that image: otherwise its caller looks at the row again (ReadAnew).
        if (_scope.Depth > 0 && page < PageCount && !(had && SamePage(page, before, Committed(page))))
            _scope.ReadAnew(page);
    }

    /// <summary>Whether <paramref name="page"/>, which the running statement has locked, was read from the file under that
    /// lock as another page than the one this channel had cached — so that a row the statement read of it before is to be
    /// read again, and its <c>WHERE</c> and <c>SET</c> evaluated on the row as read (measured, locking.md §9.3).</summary>
    internal bool ReadAnew(int page) => _scope.WasReadAnew(page);

    /// <summary>Takes the write lock on <paramref name="pageNumber"/>, held by <paramref name="owner"/>, and reads the
    /// committed image a write of it derives from (<paramref name="derived"/>: null for a page past the end of the committed
    /// file). Locked only for a registered user, and only a page already in the file and not one the allocator has just
    /// handed this session: ACE locks no page it appends, and none it takes from the free map (locking.md §6.2, §8.1). Newly
    /// taken, the page is read from the file under it (<see cref="LockThenRead"/>), and the image is that one.</summary>
    /// <returns>The hold, or null with no lock taken — <paramref name="refused"/> when another user holds the page and the
    /// purpose's refusal ends in no lock (<see cref="JetLockPurpose.Refuse"/>).</returns>
    /// <exception cref="InvalidOperationException">Another user holds the page and does not let go within ACE's
    /// retries.</exception>
    private Hold? TakeForWrite(LockOwner owner, int pageNumber, JetLockPurpose purpose, out byte[]? derived, out bool refused)
    {
        refused = false;
        // A page past the file's end is locked all the same once this channel has committed it and it only waits to be
        // written: it is in the file before the transaction ends, for every user to find.
        if (_user is null
            || pageNumber >= FilePageCount && WaitingWith(pageNumber) is null
            // A page the global map has just given this session — taken out of the free map under page 1's lock, so no other
            // user's — is written with no lock of its own (measured).
            || _taken.Contains(pageNumber))
        {
            derived = Committed(pageNumber);
            return null;
        }

        Hold? hold = LockThenRead(owner, pageNumber, exclusive: true, purpose);
        if (hold is null)
        {
            refused = true;
            derived = null;
            return null;
        }
        try
        {
            derived = Committed(pageNumber);
        }
        catch
        {
            _ledger.Release(hold);
            throw;
        }
        // A page with no committed image holds no lock: a transactional write made outside the publish gate can meet another
        // channel's failed publication truncating the file back below the page.
        if (derived is null)
        {
            _ledger.Release(hold);
            return null;
        }
        return hold;
    }

    // The page joins the open transaction in its innermost frame: locked for it (TakeForWrite), its committed image noted as
    // what its change derives from. A page the transaction let go of after publishing its AutoNumbers early is read as the
    // file has it now, and the transaction's image of it is put on top of that (TdefCounters.Rebased), as ACE's COMMIT writes
    // its counting onto the page as the file has it then (locking.md §8.3). False when refused with no lock.
    private bool Join(PageRecord record, JetLockPurpose purpose)
    {
        Hold? hold;
        byte[]? derived;
        bool refused;
        try { hold = TakeForWrite(_tx.Frame, record.Page, purpose, out derived, out refused); }
        catch
        {
            _tx.DropIfEmpty(record);
            throw;
        }
        if (refused)
        {
            _tx.DropIfEmpty(record);
            return false;
        }
        record.Derived = derived;
        record.Hold = hold ?? _ledger.Record(_tx.Frame, JetLockRegion.WriteRead, record.Page, exclusive: true);
        if (record.PublishedEarly is not { } published) return true;
        record.PublishedEarly = null;
        if (derived is null) return true;
        if (record.Image is { } image)
        {
            record.Image = Counters.Rebased(record.Page, image, published, derived);
            record.Parsed = null;
        }
        Counters.Move(record.Page, published, derived);
        return true;
    }

    /// <summary>Inside a transaction, takes the write lock on <paramref name="pageNumber"/> the first time the transaction is
    /// to change it, and notes the committed image the change derives from; a page already joined is left as it is. A page
    /// whose current contents decide the change — a table's counters, the global maps — is locked here before it is read, as
    /// ACE locks, re-reads and then changes it (locking.md §6.2). Held to the end of the transaction, or of the savepoint
    /// frame that took it. Outside a transaction it does nothing: each page write is a batch of its own and locks its
    /// page.</summary>
    /// <param name="pageNumber">The page.</param>
    /// <param name="purpose">What the page is locked for: <see cref="JetLockPurpose.PageWrite"/>, as null is;
    /// <see cref="JetLockPurpose.CatalogRewrite"/>, <see cref="JetLockPurpose.DefinitionCounts"/>,
    /// <see cref="JetLockPurpose.GiveBack"/>, <see cref="JetLockPurpose.RowPlacement"/>.</param>
    /// <returns>False when <paramref name="purpose"/> is one whose refusal ends in no lock and another user holds the page:
    /// nothing is locked, and the page is not the transaction's. True otherwise.</returns>
    internal bool LockForUpdate(int pageNumber, JetLockPurpose? purpose = null)
    {
        if (_tx.Active is null || _readOnly) return true;
        PageRecord record = _tx.Get(pageNumber);
        if (!record.Joined) return Join(record, purpose ?? JetLockPurpose.PageWrite);
        // A page the allocator handed this statement, written with no lock (TakeForWrite), and let go with the row that
        // took it (EndLevel): a later row of the statement that comes to the page locks it, where it lies among the
        // locks let go, as ACE's UPDATE on its own locks it — and not the page it takes and never comes back to, nor
        // any inside a transaction (measured, locking.md §8.9).
        if (_user is null || record.Hold is not { Locked: false } unlocked || unlocked.Owner != _ledger.LetGoEarly) return true;
        if (_ledger.Take(_ledger.LetGoEarly, JetLockRegion.WriteRead, pageNumber, exclusive: true,
                purpose ?? JetLockPurpose.PageWrite, out _, before: unlocked) is not { } locked)
            return false;
        _ledger.Release(unlocked);
        record.Hold = locked;
        return true;
    }

    /// <summary>Takes this user's write lock on <paramref name="pageNumber"/>, an index page the open transaction goes through
    /// on its way down to an entry it adds, removes or writes again: ACE locks every page from the root to the leaf, reads
    /// each under its lock, and holds them as it holds the leaf, the pages above the leaf never written (measured, locking.md
    /// §6.3). The page joins the transaction as the file has it, so it is held and let go exactly as a page it wrote. Only a
    /// registered user's.</summary>
    internal void LockOnTheWay(int pageNumber)
    {
        if (_tx.Active is not { } transaction || _user is null || _readOnly || _tx.Find(pageNumber) is { Image: not null }) return;
        LockForUpdate(pageNumber);
        if (_tx.Find(pageNumber) is not { Derived: { } committed } record) return;
        if (transaction.NeedsBeforeImage(pageNumber)) transaction.RecordBeforeImage(pageNumber, null);
        // Its parse stays the committed one's: the image is that one.
        if (TryGetCommittedParsed(pageNumber, out object? parsed) && parsed is not null) record.Parsed = parsed;
        record.Image = committed;
    }

    /// <summary>Where a level begun now starts among the innermost frame's page locks (<see cref="EndLevel"/>).</summary>
    internal int LevelMark => _tx.Active is null ? 0 : _ledger.Count(_tx.Frame);

    /// <summary>Ends the level begun at <paramref name="mark"/> (<see cref="LevelMark"/>) — a row a statement writes —
    /// as ACE ends it (measured, locking.md §8.9): the row hands its page locks over one at a time from the newest, so
    /// that they lie the other way round. An <c>UPDATE</c>'s row on its own (<paramref name="letGo"/>) hands them to
    /// the locks the statement has let go (<see cref="LetGo"/>): they wait for its batch, after those let go before
    /// them. Every other row hands them to the statement.</summary>
    internal void EndLevel(int mark, bool letGo)
    {
        if (_tx.Active is not null && Statement is { } statement)
            _ledger.HandOver(_tx.Frame, mark, letGo && statement.OnItsOwn ? _ledger.LetGoEarly : _tx.Frame);
    }

    /// <summary>An <c>UPDATE</c> comes to its next row: the level of the row before it ends (<see cref="EndRow"/>), and
    /// this row's begins with the lock of its page, to last until the statement's next row or its end — so that the
    /// rows a cascade of it writes are inside it, as ACE lets a parent row's pages and its children's go as one row's
    /// (measured, locking.md §8.9). Any other statement's rows are no such level.</summary>
    internal void BeginRow()
    {
        EndRow();
        if (_tx.Active is null || Statement is not { Updates: true } statement) return;
        statement.RowLevel = LevelMark;
        statement.RowTables = Locks.TransactionLocks;
    }

    // Ends the level of the row the running UPDATE is on, if one is open: at its next row, and as the statement ends. A
    // statement on its own closes the child tables the row looked in, where ACE's UPDATE opens and closes them for each
    // row whose key it changes (measured, locking.md §6.4).
    private void EndRow()
    {
        if (Statement is not { RowLevel: { } mark } statement) return;
        statement.RowLevel = null;
        EndLevel(mark, letGo: true);
        if (statement.OnItsOwn) Locks.CloseTables(statement.RowTables);
    }

    // What a statement on its own relied on is asked while the tables it read are still open, by a registered user: its
    // locks keep it so from here to its batch, and nothing is opened again once the tables are closed, as ACE opens none
    // (measured: its DELETE of a parent row closes the child tables before it counts, and opens none after). With no
    // Jet user the conditions wait for the publication lock (PublishTransaction).
    private void AskDependenciesNow()
    {
        if (_user is null) return;
        CheckDependencies();
        _tx.Dependencies.Clear();   // asked: its batch asks none of them again
    }

    /// <summary>Lets go of the open transaction's write lock on <paramref name="pageNumber"/> as a statement on its own
    /// is done with it, though its batch is still to be written: it waits for the batch, after the locks the statement
    /// let go before it and ahead of the pages it still holds, as ACE lets go of page 1 when an allocation ends and of a
    /// definition page when its AutoNumber is drawn (measured, locking.md §8.9). The page stays the transaction's.
    /// Inside a caller's transaction nothing is let go.</summary>
    internal void LetGo(int pageNumber)
    {
        if (Statement is { OnItsOwn: true } && !_publisher.Closing
            && _tx.Find(pageNumber) is { Hold: { } hold } && hold.Owner != _ledger.LetGoEarly)
            _ledger.Move(hold, _ledger.LetGoEarly);
    }

    /// <summary>Locks the page of a row a statement is about to update or delete, as its write locks it
    /// (<see cref="LockForUpdate"/>), and holds it for that row to the statement's end: the page is let go of a row passed
    /// over only once the statement holds it for no other row (<see cref="LetGoUnwritten"/>).</summary>
    internal void LockForRow(int pageNumber)
    {
        LockForUpdate(pageNumber);
        if (Statement is null || _tx.Find(pageNumber) is not { Hold: { } frame }) return;
        if (frame.Locked)
            _ledger.Take(_ledger.Rows, JetLockRegion.WriteRead, pageNumber, exclusive: true, JetLockPurpose.PageWrite, out _);
        else _ledger.Record(_ledger.Rows, JetLockRegion.WriteRead, pageNumber, exclusive: true);
    }

    /// <summary>Lets go of the write lock the open transaction took on <paramref name="page"/> when it has written nothing on
    /// it: a row a statement locked the page for and then passed over. The page stays held while the statement holds it for
    /// another row (<see cref="LockForRow"/>), where ACE, which works row by row, lets the row's page go at once (locking.md
    /// §9.3). A relocated row's page it was moved to (<paramref name="movedTo"/>) goes the same way, after the page of its
    /// pointer, as ACE lets go of the two (measured).</summary>
    internal void LetGoUnwritten(int page, int? movedTo = null)
    {
        foreach (int held in movedTo is { } moved ? (ReadOnlySpan<int>)[page, moved] : [page])
        {
            var pageLock = new HeldLock(JetLockRegion.WriteRead, held, Exclusive: true);
            _ledger.Release(_ledger.Rows, pageLock);
            if (_ledger.Holds(_ledger.Rows, pageLock)) continue;
            if (_tx.Find(held) is not { Joined: true, Image: null } record) continue;
            _ledger.Release(LeaveTransaction(record)!);
            _tx.DropIfEmpty(record);
        }
    }

    // The page leaves the open transaction: its lock and the committed image its change derived from are the transaction's no
    // longer. Returns the lock, for the caller to let go of or hand on.
    private static Hold? LeaveTransaction(PageRecord record)
    {
        Hold? hold = record.Hold;
        record.Hold = null;
        record.Derived = null;
        return hold;
    }

    /// <summary>Locks <paramref name="page"/>, a catalog definition page, for the open transaction — tried once
    /// (<see cref="JetLockPurpose.CatalogRewrite"/>) — and gives the transaction an image of it as the file has it, unless it
    /// has one already (<see cref="CatalogRewrite"/>). Returns false when another user holds it: nothing is locked, and the
    /// page is not the transaction's.</summary>
    internal bool LockToWriteAsItIs(int page)
    {
        if (!LockForUpdate(page, JetLockPurpose.CatalogRewrite) || _tx.Find(page) is not { Derived: { } committed } record)
            return false;
        record.Image ??= (byte[])committed.Clone();
        return true;
    }

    /// <summary>A design change of the open transaction is about to write <paramref name="definitionPage"/>, the definition
    /// page of a table it holds the design lock of: the page's write lock is taken as the transaction commits and not at the
    /// write, as ACE's design changes lock a table's definition page (measured, locking.md §7.4). Until then the page is the
    /// transaction's alone: the design lock keeps every other user from the table. Only a registered user's. A page the
    /// transaction has locked already stays as it is.</summary>
    /// <param name="definitionPage">The definition page.</param>
    /// <param name="counts">The page is a system table's, written only for the counts of the rows a design change adds to or
    /// removes from the catalog: locked at commit, after every row and index page (measured). Nothing keeps another user from
    /// such a page meanwhile, so the counting goes onto the page as the file has it when it is locked; and it is tried once
    /// then, the counts left as the file has them when another user holds it.</param>
    /// <returns>Whether the page's lock is left to the commit: false for a channel that takes no locks, outside a
    /// transaction, and for a page the transaction has locked — the caller then locks it itself.</returns>
    internal bool LockAtCommit(int definitionPage, bool counts = false)
    {
        if (_tx.Active is null || _user is null || _readOnly || _tx.Find(definitionPage) is { Joined: true }) return false;
        PageRecord record = _tx.Get(definitionPage);
        if (record.AtCommit != CommitLock.None) return true;
        record.AtCommit = counts ? CommitLock.Counts : CommitLock.Design;
        _tx.AtCommitOrder.Add(definitionPage);
        if (counts && record.PublishedEarly is null && Committed(definitionPage) is { } committed)
            record.PublishedEarly = committed;
        return true;
    }

    // Takes the locks left to the commit (LockAtCommit), in the order their pages were first left so: a design change's
    // definition pages as any written page is locked; a system table's, counted on, once (LockToCount).
    private void LockLeftToCommit()
    {
        foreach (int page in _tx.AtCommitOrder)
        {
            if (_tx.Find(page) is not { Image: not null, Joined: false } record) continue;
            if (record.AtCommit != CommitLock.Counts) LockForUpdate(page);
            else LockToCount(record);
        }
        foreach (int page in _tx.AtCommitOrder)
            if (_tx.Find(page) is { } record)
            {
                record.AtCommit = CommitLock.None;
                _tx.DropIfEmpty(record);
            }
        _tx.AtCommitOrder.Clear();
    }

    // Locks, at the commit, a definition page the transaction has only counted on: tried once, and held by another user, the
    // counting is dropped and the page left out of the batch, as ACE's COMMIT goes on without it (measured, locking.md §8.4).
    private void LockToCount(PageRecord record)
    {
        if (LockForUpdate(record.Page, JetLockPurpose.DefinitionCounts)) return;
        record.Image = null;
        record.Parsed = null;
        record.PublishedEarly = null;
    }

    // ----- Writing a page.

    /// <summary>Writes a full page back to the file at <paramref name="pageNumber"/>. If the page lies beyond the current end
    /// of the file, the file is grown to accommodate it (any intervening pages are zero-filled): a page taken from the global
    /// free-pages map can lie past the physical end, and writing the page is what materialises it, as Access does.</summary>
    internal void WritePage(int pageNumber, ReadOnlySpan<byte> source) => WritePage(pageNumber, source, parsed: null);

    /// <summary>Writes a page as <see cref="WritePage(int, ReadOnlySpan{byte})"/> does, and keeps <paramref name="parsed"/> as
    /// its parse (see <see cref="SetParsedPage"/>). The caller vouches that it is exactly what parsing
    /// <paramref name="source"/> gives. <paramref name="rewrite"/> says the page is written whatever it holds: inside a
    /// transaction it is one the COMMIT writes though the write left it as committed — the page of a row an <c>UPDATE</c>
    /// matched, the leaf of an index on a column it names — as ACE writes them, its slot one higher, when no byte differs
    /// (measured, locking.md §7.2).</summary>
    internal void WritePage(int pageNumber, ReadOnlySpan<byte> source, object? parsed, bool rewrite = false)
    {
        if (_readOnly)
            throw new InvalidOperationException("This channel was opened read-only.");
        if (source.Length != PageSize)
            throw new ArgumentException($"A page write must be exactly {PageSize} bytes.", nameof(source));
        ArgumentOutOfRangeException.ThrowIfNegative(pageNumber);

        // ACE-only full-database probe: the file reaches exactly 2 GiB and rejects the next allocation.
        if (pageNumber >= MaxPageCount)
            throw new InvalidOperationException("The database cannot grow beyond 2 GiB, the maximum file size.");

        if (_tx.Active is not { } transaction)
        {
            WriteThrough(pageNumber, source, parsed);
            return;
        }

        // Inside a transaction the write stays the transaction's until it commits. A page let go after an early
        // publication: what the caller read and changed derives from the image published, and goes on top of the page as the
        // lock now reads it. A definition page a design change writes is locked as the transaction commits (LockAtCommit):
        // until then what is written derives from the page as the file has it, with nothing to put it on top of.
        PageRecord? found = _tx.Find(pageNumber);
        bool atCommit = found is { Joined: false, AtCommit: not CommitLock.None };
        byte[]? published = atCommit ? null : found?.PublishedEarly;
        if (!atCommit) LockForUpdate(pageNumber);
        PageRecord record = _tx.Get(pageNumber);
        byte[]? baseline = atCommit ? Committed(pageNumber) : record.Derived;
        byte[]? prior = record.Image;
        // A page's lock has its place among its level's where the page is first changed, not where it was locked, as ACE
        // lets them go (measured, locking.md §8.9).
        if (prior is null && record.Hold is { Owner: { } level } first && level != _ledger.LetGoEarly) _ledger.Move(first, level);
        if (transaction.NeedsBeforeImage(pageNumber)) transaction.RecordBeforeImage(pageNumber, prior);
        if (!record.Changed
            && (rewrite || !((prior ?? baseline) is { } before && source[..PageSize].SequenceEqual(before.AsSpan(0, PageSize)))))
        {
            record.Changed = true;
            _tx.Changed.Add(pageNumber);
        }
        // What this write does to the page's rows is the last thing done to them, which places the page in the batch.
        if ((prior ?? baseline) is { } was && BatchPublisher.RowChange(was, source, Format) is var change and not 0)
            record.RowChange = change;
        bool rebased = published is not null && baseline is not null;
        record.Image = rebased
            ? Counters.Rebased(pageNumber, source[..PageSize], published!, baseline!)
            : source[..PageSize].ToArray();
        record.Parsed = parsed is null || rebased ? null : parsed;
        if (pageNumber >= _tx.PageCount) _tx.PageCount = pageNumber + 1;
    }

    // Writes a page outside a transaction: a batch of its own, the page's lock taken for it and let go after the batch's
    // closing slot write, as ACE's is (locking.md §8.1).
    private void WriteThrough(int pageNumber, ReadOnlySpan<byte> source, object? parsed)
    {
        byte[] copy = source[..PageSize].ToArray();
        _cache.PublishLocked(() =>
        {
            // A write that leaves the page as committed is no batch, and has no use for the page's lock.
            if (Committed(pageNumber) is { } committed && SamePage(pageNumber, committed, copy)) return;
            Hold? hold = TakeForWrite(_ledger.Momentary, pageNumber, JetLockPurpose.PageWrite, out byte[]? baseline, out _);
            try { PublishNow(Gather([pageNumber], _ => copy, _ => baseline, _ => parsed)); }
            finally { if (hold is not null) _ledger.Release(hold); }
        });
    }

    // Gathers the pages of one batch: each with its image, the committed image it derives from (null for a page past the end
    // of the file) and its parse. A page nothing changed is left out — not one the transaction changed and put back
    // (changed), which is written as it is, as ACE writes it (locking.md §8.4), nor a catalog definition page the transaction
    // rewrites (CatalogRewrite). The new pages, which a batch writes first, are those past the end of the file as the
    // transaction saw it and those the allocator handed out.
    private PageBatch Gather(int[] pages, Func<int, byte[]> imageOf, Func<int, byte[]?> baselineOf,
        Func<int, object?> parsedOf, Func<int, bool>? changed = null, Func<int, int>? rowChangeOf = null)
    {
        var batch = new PageBatch { PageCount = CommittedPageCount };
        foreach (int page in pages)
        {
            byte[] written = imageOf(page);
            byte[]? baseline = baselineOf(page);
            // The counts a ROLLBACK left to this page's next write go with it (TdefCounters.Carry).
            byte[] image = Counters.WithCarried(page, written);
            if (baseline is not null && SamePage(page, baseline, image) && !CatalogRewrite.Writes(page)
                && changed?.Invoke(page) != true)
                continue;
            batch.Images[page] = image;
            batch.Baselines[page] = baseline;
            // A page written once, outside a transaction, is placed by that one write.
            batch.RowChanges[page] = rowChangeOf?.Invoke(page)
                ?? (baseline is null ? 0 : BatchPublisher.RowChange(baseline, image, Format));
            if (baseline is null || _taken.Contains(page)) batch.New.Add(page);
            if (ReferenceEquals(image, written) && parsedOf(page) is { } parsed) batch.Parsed[page] = parsed;
            batch.PageCount = Math.Max(batch.PageCount, page + 1);
        }
        return batch;
    }

    // A batch written now: the pages it held are no longer new.
    private bool PublishNow(PageBatch batch, bool synchronous = false)
    {
        bool wrote = _publisher.PublishNow(batch, synchronous);
        Published(batch);
        return wrote;
    }

    // A batch left to wait: its pages are the committed file's to this channel from now on.
    private bool PublishLater(PageBatch batch, IReadOnlyList<LockOwner>? alsoLocked = null)
    {
        Published(batch);
        return _publisher.PublishLater(batch, alsoLocked);
    }

    // The batch's pages are new no longer, and carry what a ROLLBACK left to their next write (Gather).
    private void Published(PageBatch batch)
    {
        foreach (int page in batch.Images.Keys)
        {
            _taken.Remove(page);
            Counters.CarriedWritten(page);
        }
    }

    /// <summary>Notes that the allocator handed out <paramref name="page"/>.</summary>
    internal void Taken(int page) => _taken.Add(page);

    // ----- What waits to be written, and the tick.

    /// <summary>Lets go of <paramref name="hold"/> with this connection's waiting batch, as ACE keeps it until its waiting
    /// batch is written (<see cref="BatchPublisher.UnlockLater"/>).</summary>
    internal void UnlockLater(Hold hold) => _publisher.UnlockLater(hold);

    /// <summary>Writes what waits to be written now, and lets its locks go (<see cref="BatchPublisher.WriteWaiting"/>).</summary>
    internal void WriteWaiting() => _publisher.WriteWaiting();

    /// <summary>For another channel of this process, whose statement holds the exclusive publish gate while it waits for a
    /// lock: writes this channel's waiting batch when its wait is over (<see cref="BatchPublisher.WriteWaitingIfDue"/>).</summary>
    internal void WriteWaitingIfDue() => _publisher.WriteWaitingIfDue();

    /// <summary>What this channel's user does between two attempts of a lock another user holds
    /// (<see cref="JetUserRegistration.BetweenAttempts"/>): waits <paramref name="delay"/>, and lets the waiting batches of
    /// the process's other channels be written meanwhile, as ACE writes one connection's while another waits for its lock.
    /// Holding the exclusive publish gate — a writing statement — it writes those whose wait is over itself, once it has
    /// slept; holding the shared one — a reading statement — it lets the gate go for the sleep.</summary>
    internal void WaitRefused(TimeSpan delay)
    {
        if (_cache.IsPublishing)
        {
            Thread.Sleep(delay);
            _cache.WriteDue(this);
        }
        else _cache.Yield(delay);
    }

    /// <summary>A Jet user's read of the commit slots (<see cref="BatchPublisher.Poll"/>), made on its tick — and by a caller
    /// that wants it now (measured, locking.md §9.1). Nothing for a channel that is no Jet user.</summary>
    internal void Poll() => _publisher.Poll();

    /// <inheritdoc cref="PageCache.Drop"/>
    internal void DropCache() => _cache.Drop(Handle);

    /// <inheritdoc cref="PageCache.Drops"/>
    internal long CacheDrops => _cache.Drops;

    // ----- Counting.

    /// <summary>Leaves the counting of a row the open statement added or deleted — or of a key its <c>UPDATE</c> moved — to
    /// the statement's end, where <paramref name="count"/> writes every such row of the table on definition page
    /// <paramref name="definitionPage"/> in one write, in the order they went (<see cref="WriteCounts"/>): as a statement on
    /// its own commits, and inside a caller's transaction as that commits, as ACE's statements lock no definition page for
    /// their counts there (measured). Each savepoint frame owns the rows left to it. Returns false, leaving the row to be
    /// counted now, outside a statement's transaction.</summary>
    internal bool CountAtStatementEnd(int definitionPage, HashSet<int> row, StatementCount count)
    {
        if (_tx.Active is null || Statement is null) return false;
        _tx.Counts.Add((definitionPage, row, count));
        return true;
    }

    /// <summary>The statement has finished with the rows it has written so far: a failure of it later on keeps their
    /// counting, as ACE's does (<see cref="TdefCounters.Accept"/>, <see cref="KeepCountsOfFailure"/>).</summary>
    internal void AcceptCounters()
    {
        Counters.Accept();
        _tx.CountsStanding = _tx.Counts.Count;
    }

    // Writes the counting left to the statement's end from the <from>th row on, and forgets it: a table's rows of one kind in
    // one write. The tables a cascade reached come first, in the order their first rows went, and the statement's own table —
    // the first it wrote a row of — last, as ACE's cascading DELETE locks them inside a transaction (measured); the rows
    // of a transaction's statements stand so already (ReleaseSavepoint: <arranged>), the oldest statement's first.
    // <cascaded>: a statement on its own, as it ends and before its commit's own locks — only the tables a cascade
    // reached, the one reached last first (measured), their locks among the statement's; its own table is left to the
    // commit.
    private void WriteCounts(int from, bool failed, bool cascaded = false, bool arranged = false)
    {
        var counts = _tx.Counts.Skip(from).Select((c, i) => (c.Page, c.Row, c.Count, Standing: from + i < _tx.CountsStanding))
            .GroupBy(c => (c.Page, c.Count.Method))
            .Select(g => (g.Key.Page, Rows: (IReadOnlyList<HashSet<int>>)[.. g.Select(c => c.Row)],
                Standing: g.Count(c => c.Standing), g.First().Count)).ToList();
        int own = counts.Count == 0 ? -1 : counts[0].Page;
        if (cascaded)
        {
            foreach (var count in counts.Where(c => c.Page != own).Reverse())
                count.Count(count.Rows, count.Standing, failed, last: false);
            _tx.Counts.RemoveAll(c => c.Page != own);
            _tx.CountsStanding = _tx.Counts.Count;
            // And it closes what it read its rows from and the child tables it looked in before its commit counts on
            // its own table, which is closed after its batch (measured, locking.md §8.9). Not an UPDATE: the tables it
            // writes and the one its WHERE asks stay open to its end, and the child tables of a row it re-keys went
            // with the row (EndRow).
            if (Statement is { Updates: false })
            {
                AskDependenciesNow();
                Locks.CloseSources();
                if (own >= 0) Locks.CloseTables(from: 0, but: own);
            }
            return;
        }
        _tx.Counts.RemoveRange(from, _tx.Counts.Count - from);
        _tx.CountsStanding = Math.Min(_tx.CountsStanding, from);
        if (!arranged) counts = [.. counts.Where(c => c.Page != own), .. counts.Where(c => c.Page == own)];
        for (int i = 0; i < counts.Count; i++)
        {
            // A definition page let go after publishing its AutoNumbers is locked again in its table's turn.
            if (_tx.Find(counts[i].Page) is { PublishedEarly: not null } early) LockToCount(early);
            counts[i].Count(counts[i].Rows, counts[i].Standing, failed, last: arranged ? i == counts.Count - 1 : counts[i].Page == own);
        }
    }

    // Asks each condition the open transaction read and relied on whether it still holds: one that does not refuses the
    // commit.
    private void CheckDependencies()
    {
        foreach ((Func<bool> stillHolds, string violation, _) in _tx.Dependencies)
            if (!stillHolds())
                throw new InvalidOperationException(violation);
    }

    // A statement that failed keeps the counting of what it had done, as ACE's does, before its writes are undone (measured):
    // written onto the definition pages for the rollback to keep (KeepThroughRollback).
    private void KeepCountsOfFailure(int from)
    {
        Counters.Refuse();   // what the row it failed at had counted is not kept
        WriteCounts(from, failed: true);
        Counters.Accept();
    }

    /// <summary>Notes <paramref name="value"/> as the counter at <paramref name="offset"/> of TDEF page
    /// <paramref name="page"/> that the open transaction just wrote, for a rollback to keep — with
    /// <paramref name="failedOnly"/>, only the rollback of a statement that failed, and only once
    /// <see cref="TdefCounters.Accept"/> has accepted it.</summary>
    internal void KeepThroughRollback(int page, int offset, int value, bool failedOnly = false)
    {
        if (_tx.Active is null) return;
        if (!Counters.TryGetBaseline(page, offset, out int? baseline))
            baseline = Committed(page) is { } committed && PageHeader.ReadType(committed) == PageType.TableDefinition
                ? BinaryPrimitives.ReadInt32LittleEndian(committed.AsSpan(offset))
                : null;
        Counters.Note(page, offset, baseline, value, failedOnly);
    }

    // Writes each kept counter back onto its TDEF — where that page still is one. Into the enclosing transaction after a
    // savepoint rollback, as the value written where the transaction still has an image of the page; with onCommitted, after
    // the transaction's, and onto a page it no longer has, as the change written on top of what is committed now. With
    // `only`, only the counters only a failure keeps (true), or only those every rollback keeps (false).
    private void RestoreKeptCounters(bool failed, bool onCommitted, bool? only = null)
    {
        foreach ((int page, int offset, int? baseline, int value) in Counters.ToRestore(failed, only))
        {
            // A page the transaction no longer has an image of is the committed page — which another user may have moved on
            // since an early publication let it go — and takes the change, as after the transaction's rollback.
            bool ontoCommitted = onCommitted || _tx.Find(page) is not { Image: not null };
            if (page >= PageCount || ontoCommitted && baseline is null) continue;
            // A Jet user's ROLLBACK writes the AutoNumbers drawn and no count: what it keeps of MSysObjects' and MSysACEs'
            // goes with the session's next write of each page, as ACE's does (measured, locking.md §7.4).
            if (onCommitted && !failed && _user is not null && !IsAutoNumber(offset))
            {
                Counters.Carry(page, offset, unchecked(value - baseline!.Value));
                continue;
            }
            // Looked at first with no lock, as a rollback that keeps nothing takes none; a counter to write has its page locked
            // and read again under the lock, the change put on top of the page as the file has it then.
            for (bool locked = false; ; locked = true)
            {
                byte[] tdef = ReadPage(page).Span.ToArray();
                int current = BinaryPrimitives.ReadInt32LittleEndian(tdef.AsSpan(offset));
                int kept = ontoCommitted ? unchecked(current + value - baseline!.Value) : value;
                if (PageHeader.ReadType(tdef) != PageType.TableDefinition || current == kept) break;
                if (!locked)
                {
                    // A statement that failed inside a caller's transaction leaves the page's lock to the COMMIT, as
                    // its counting did (RowInserter.LockForCounts) — but for the page of an AutoNumber, which the
                    // statement locked first and which is written ahead of the COMMIT.
                    if (!(failed && !onCommitted && InUserTransaction && !Counters.Offsets(page).Any(IsAutoNumber)
                            && LockAtCommit(page, counts: true)))
                        LockForUpdate(page);
                    continue;
                }
                BinaryPrimitives.WriteInt32LittleEndian(tdef.AsSpan(offset), kept);
                WritePage(page, tdef);
                break;
            }
        }
    }

    // ----- Released pages, retired records, the look.

    /// <summary>Holds a freed page until this channel closes — or, with <paramref name="atLook"/>, until the session next
    /// looks at the global maps (<see cref="PageAllocator.Look"/>). Inside a transaction the page is staged with it — given
    /// back only if the transaction commits; outside one it is committed at once.</summary>
    internal void ReleaseAtClose(int page, bool atLook = false)
    {
        if (_readOnly)
            throw new InvalidOperationException("This channel was opened read-only.");
        if (_tx.Active is not null) _tx.Releasing.Add((page, atLook, !InUserTransaction));
        else GiveBack(page, atLook);
    }

    // A freed page whose freeing is committed: the allocator's to set in the free map at its next look, or the session's to
    // hold until close — either way that look is now due.
    private void GiveBack(int page, bool atLook)
    {
        if (atLook) Allocator.GiveBackAtLook(page);
        else
        {
            _released.Add(page);
            Allocator.LookDue();
        }
    }

    /// <summary>The committed pages held for release at close, in the order they were freed.</summary>
    internal IReadOnlyList<int> PagesReleasedAtClose => _released;

    /// <summary>Forgets the held pages once they have been returned to the global free map.</summary>
    internal void ClearPagesReleasedAtClose() => _released.Clear();

    /// <summary>Takes back usage-map record <paramref name="row"/> of page <paramref name="page"/>, flagged deleted with its
    /// bytes still in place: inside a statement of a user transaction — run under a savepoint — when the transaction commits,
    /// as ACE takes back a retired map record's bytes then; otherwise now, as ACE does for a statement on its own
    /// (measured).</summary>
    internal void ReclaimAtCommit(int page, int row)
    {
        _tx.ReclaimAtCommit.Add((page, row));
        if (!InUserTransaction) ReclaimRetiredRecords();
    }

    // Takes back each retired map record still flagged — a savepoint rollback may have put one back.
    private void ReclaimRetiredRecords()
    {
        foreach ((int page, int row) in _tx.ReclaimAtCommit)
        {
            if (DataPage.ReadSlot(ReadPage(page).Span, Format, row).Flags != RowSlotFlags.Deleted) continue;
            // The record is to go: its page is locked and read again under the lock, since other tables' map records share it.
            LockForUpdate(page);
            byte[] bytes = ReadPage(page).Span.ToArray();
            if (DataPage.ReadSlot(bytes, Format, row).Flags != RowSlotFlags.Deleted) continue;
            DataPage.ReclaimRow(bytes, Format, row);
            WritePage(page, bytes);
        }
        _tx.ReclaimAtCommit.Clear();
    }

    // The look at the global maps a commit makes, after the definition pages it counts on and before its batch is gathered, as
    // ACE's does (measured, locking.md §5.6). A statement on its own that gave pages back looks for them itself: granted, the
    // chains go to the free map in its batch. A caller's COMMIT looks only when a look is due from before. A statement that
    // changed a table's design does not look as it ends. Nor does a read-only channel. A write made through the Core API in a
    // transaction with no savepoint is a statement on its own here, whoever opened the transaction: ACE has no such caller.
    private void LookAtCommit()
    {
        if (_readOnly) return;
        if (_tx.Releasing.Exists(r => r.Own)) LookForGivenBack();
        else if (Allocator.IsLookDue && Statement is not { OnItsOwn: true }) Allocator.Look();
    }

    /// <summary>The look a statement on its own makes for the pages it has given back since it last looked: as it ends
    /// (<see cref="LookAtCommit"/>), and before that as its <c>UPDATE</c> comes to free the long value a later row
    /// replaces, as ACE's looks there (measured, locking.md §5.6). With none given back since, it does not look.</summary>
    internal void LookForGivenBack()
    {
        if (_readOnly || _tx.SchemaDirty || !_tx.Releasing.Skip(_tx.LookedFor).Any(r => r.Own)) return;
        if (!Allocator.Look([.. _tx.Releasing.Where(r => r.AtLook && r.Own).Select(r => r.Page)])) return;
        _tx.Releasing.RemoveAll(r => r.AtLook && r.Own);
        _tx.LookedFor = _tx.Releasing.Count;
    }

    // ----- The transaction.

    /// <summary>Whether a transaction is currently open on this channel.</summary>
    public bool InTransaction => _tx.Active is not null;

    /// <summary>Whether what runs now is a statement inside a user's transaction — under a savepoint of it — rather than a
    /// statement on its own, whose transaction is its own.</summary>
    internal bool InUserTransaction => _tx.Active is { Depth: > 1 };

    /// <summary>How many frames the open transaction has — 1 the transaction itself; 0 with none open.</summary>
    internal int TransactionDepth => _tx.Active?.Depth ?? 0;

    /// <summary>How many of the open transaction's table and referenced-key locks (<see cref="ConnectionLocks"/>) were taken
    /// before the running statement's own frame — a lone statement's transaction, or its savepoint in an explicit one —
    /// opened, which is what its earlier statements took; 0 with no transaction open.</summary>
    internal int StatementFrameTableLocks =>
        _tx.Active is { } transaction ? transaction.MarkAt(new Savepoint(transaction.Depth - 1)).TableLockCount : 0;

    /// <summary>Records a condition this transaction's writes depend on — something it read and found true of rows it did not
    /// write, such as the parent row a foreign key needs. <paramref name="stillHolds"/> is evaluated again at commit, and a
    /// commit whose condition has since stopped holding is refused with <paramref name="violation"/>. Outside a transaction
    /// there is nothing to record. A <paramref name="key"/> names the condition: one already held under an equal key is not
    /// registered again. A condition a row's reference check found under the locks ACE holds a referenced key with is held by
    /// those locks until the transaction ends, and is not recorded (<see cref="ReferencedKeyLocked"/>).</summary>
    public void DependOn(Func<bool> stillHolds, string violation, object? key = null)
    {
        ArgumentNullException.ThrowIfNull(stillHolds);
        if (_tx.Active is null || _checkingReferences && _referencedKeyLocked) return;
        if (key is not null && !_tx.DependencyKeys.Add(key)) return;
        _tx.Dependencies.Add((stillHolds, violation, key));
    }

    /// <summary>Begins a page-level transaction: later writes stay the transaction's until it commits, reads see them
    /// (read-your-writes), and a rollback undoes them. Nesting is by savepoints.</summary>
    public Transaction BeginTransaction()
    {
        // Allowed read-only, as ACE allows it: nothing can be written into it, so it commits and rolls back nothing.
        if (_tx.Active is not null)
            throw new InvalidOperationException("A transaction is already in progress.");
        EndTransactionState();
        int pageCount = PageCount;   // the committed count at its start
        var transaction = new Transaction(new FrameMark(pageCount, Allocation: Allocator.State));
        _tx.Begin(transaction, pageCount);
        return transaction;
    }

    /// <summary>Commits the current transaction: publishes every page it wrote to disk and the shared cache as one batch
    /// (<see cref="BatchPublisher"/>). No-op if no transaction is open. <paramref name="flush"/> hands the stream's buffer to
    /// the OS before returning — an explicit user commit, which ACE writes synchronously; an implicit per-statement autocommit
    /// passes false, and its batch then waits to be written where this channel's commits wait. Neither forces the OS cache to
    /// disk: ACE calls FlushFileBuffers on its 5-second tick alone, never on commit or close.</summary>
    public void CommitTransaction(bool flush = true)
    {
        if (_tx.Active is null) return;
        // An UPDATE on its own asks what it relied on once every row is written, while its last row's child tables are
        // still open (AskDependenciesNow).
        if (Statement is { OnItsOwn: true, Updates: true }) AskDependenciesNow();
        EndRow();
        bool onItsOwn = Statement is { OnItsOwn: true };
        if (onItsOwn) WriteCounts(0, failed: false, cascaded: true);
        // The locks the commit itself takes are a level of their own, above the statements': the newest in a COMMIT, and
        // let go after a statement on its own's (PublishTransaction).
        _tx.PushFrame();
        try
        {
            // The definition pages its design changes wrote, in the order they wrote them, ahead of the counting and of
            // MSysObjects' definition page.
            LockLeftToCommit();
            // Page 0 with the version a statement raised is the commit's to write: its place among the locks is here,
            // after the definition pages, as ACE's is (measured, locking.md §8.9).
            if (_tx.FormatRaisedTo != 0 && _tx.Find(0) is { Hold: { } raised }) _ledger.Move(raised, _tx.Frame);
            CatalogRewrite.StatementEnded();
            // A definition page it let go of after publishing its AutoNumbers is locked again, and its counting goes
            // onto the page as the file has it now, in its table's turn among the pages the commit counts on, as ACE's
            // COMMIT locks them (measured, locking.md §8.4); one with no counting left, after them.
            WriteCounts(0, failed: false, arranged: !onItsOwn);
            foreach (PageRecord record in _tx.Records.Where(r => r.PublishedEarly is not null).ToArray()) LockToCount(record);
            LookAtCommit();
            Allocator.ReturnGroups();
            ReclaimRetiredRecords();
            PublishTransaction(synchronous: flush, later: !flush && !_publisher.Closing);
        }
        catch when (_tx.Active is not null)
        {
            // The transaction stays open, to commit again or roll back: what the commit locked is its own from now on.
            _ledger.MoveAll(_tx.Frame, _tx.Frames[^2]);
            _tx.PopFrame();
            throw;
        }
        Allocator.TakenEarly(null);   // the pages it took early are the committed file's now
        Counters.Clear();   // the counters it kept are on its TDEF pages
        if (flush)
            lock (_io) _stream.Flush(flushToDisk: false);
    }

    // Publishes the open transaction's pages as one batch, once they are checked against what other channels and users have
    // committed since, and ends it: its page and table locks go. Left open if the check or the publication fails, for the
    // caller to roll back. Returns whether the batch wrote anything. synchronous: the user's own COMMIT; a transaction that
    // changed the design is written so whoever commits it. later: an implicit commit, whose batch waits to be written with its
    // page locks held — never a design change's, which ACE writes inside the statement.
    // endsTables: false for a batch a rollback writes, which leaves the rolled-back statement's tables to its end.
    private bool PublishTransaction(bool synchronous = false, bool later = false, bool endsTables = true)
    {
        bool wrote = false;
        // The catalog's definition page, where a statement asked for it at its batch (CatalogRewrite.Publishing).
        CatalogRewrite.Publishing();
        _cache.PublishLocked(() =>
        {
            int[] pages = _tx.ImagedPagesSorted();
            // Another user may have grown the file past a page this transaction appended since this user last measured it.
            if (_user is not null) _cache.SetFileLength(FileLengthOnDisk());
            foreach (int page in pages)
            {
                PageRecord record = _tx.Find(page)!;
                if (!record.Joined)
                    throw new InvalidOperationException($"Page {page} was written by the transaction without joining it.");
                byte[]? current = Committed(page);
                byte[]? baseline = record.Derived;
                // A page this transaction appended that the file now reaches conflicts only where both wrote it: a zero page on
                // either side is one that only keeps the file contiguous.
                if (!SamePage(page, baseline, current)
                    && !(baseline is null && current is not null && (IsZeroPage(current) || IsZeroPage(record.Image!))))
                    throw new InvalidOperationException(
                        $"Transaction write conflict on page {page}: another connection committed a change to this page.");
            }

            // And what the transaction merely read and relied on, evaluated inside the publication lock.
            CheckDependencies();

            PageBatch batch = Gather(pages, page => _tx.Find(page)!.Image!, page => _tx.Find(page)!.Derived,
                page => _tx.Find(page)!.Parsed, page => _tx.Find(page)!.Changed, page => _tx.Find(page)!.RowChange);
            bool dirty = _tx.SchemaDirty;
            // Not a design change's, nor what a statement commits after it has written one: ACE writes a design change,
            // whole, inside the statement.
            bool waits = later && !dirty && !_scope.DesignWritten && _publisher.Defers;
            // Its page locks wait with it (locking.md §8.2), to be let go the newest first — the statement's, then the
            // keys' bytes, then those its commit took, as ACE lets a statement on its own's go (locking.md §8.9): so
            // the commit's wait lowest, the keys' bytes above them, the statement's on top.
            if (waits)
            {
                if (endsTables) Locks.TransactionEnded(keysTo: _tx.Frame);
                else Locks.KeysLetGo(_tx.Frame);
                wrote = PublishLater(batch, [_tx.Frame, .. _tx.Frames.SkipLast(1)]);
            }
            else
            {
                // The batch ends with its slot write, and its page locks go now, as ACE's do (locking.md §8.1).
                wrote = PublishNow(batch, synchronous || dirty);
                // A design change on its own lets go of everything inside the statement (EndScope).
                if (dirty && Statement is { OnItsOwn: true }) _scope.DesignWritten = true;
            }
            EndConsideredRows();
            // The pages it freed are now the session's: to hold until close, or to give back at its next look — which is
            // due, unless the commit has just made it (LookAtCommit).
            (int Page, bool AtLook, bool Own)[] freed = [.. _tx.Releasing];
            for (int i = 0; i < freed.Length; i++)
            {
                if (freed[i].AtLook) Allocator.GiveBackAtLook(freed[i].Page);
                else if (i < _tx.LookedFor && freed[i].Own) _released.Add(freed[i].Page);
                else GiveBack(freed[i].Page, atLook: false);
            }
            // The page locks go the newest frame first, and in each the newest first; then its table and referenced-key
            // locks, as ACE's go at COMMIT (locking.md §8.2).
            // The close's own batch lets its page locks go in the order it took them (measured, locking.md §5.7).
            Hold[] left = DetachFrames(0);
            if (!_publisher.Closing) Array.Reverse(left);
            EndTransactionState();
            // A design change on its own, written inside the statement, lets go first of what it had let go to wait for
            // its batch, and of its long-value bytes (ConnectionLocks.LetGoNow).
            if (!waits && _scope.DesignWritten) Locks.LetGoNow(later: false);
            _ledger.Release(left);
            if (!waits && endsTables) Locks.TransactionEnded();
            _statementSerial++;   // a table read under them asks again (StatementSerial)
            if (dirty) _cache.MarkSchemaChanged();
        });
        return wrote;
    }

    /// <summary>Rolls the current transaction back by discarding what it wrote: nothing of it reached disk or the shared
    /// cache. No-op if none is open. <paramref name="failed"/> says a statement failed, rather than a ROLLBACK asked for it
    /// (see <see cref="KeepThroughRollback"/>).</summary>
    public void RollbackTransaction(bool failed = false)
    {
        if (_tx.Active is not { } transaction) return;
        int tables = Locks.TablesOpen;
        Locks.RolledBack(depth: 1);   // the results handed back inside it are closed, as ACE's readers are
        PageAllocator.AllocationState? allocation = transaction.MarkAt(new Savepoint(0)).Allocation;
        if (allocation is not null) Allocator.LockGlobalMapsFor(allocation);
        EndConsideredRows();
        // The page locks a statement on its own had let go to wait for its batch (LetGo, EndLevel) are the rollback's
        // to let go with the rest, as the oldest of them: no batch of the statement's is left for them to wait for.
        Hold[] taken = _ledger.Detach(_tx.Frames[0]);
        foreach (PageRecord record in _tx.Records)
            if (record.Hold is { } hold && hold.Owner == _ledger.LetGoEarly) _ledger.Move(hold, _tx.Frames[0]);
        foreach (Hold hold in taken) _ledger.Move(hold, _tx.Frames[0]);
        Hold[] locked = DetachFrames(0);
        Array.Reverse(locked);   // let go the newest first, as ACE's ROLLBACK lets them go (locking.md §8.9)
        if (failed)
        {
            // A statement that failed lets its pages go at once, the newest first — but for those the rollback writes
            // straight away, the definition pages of the AutoNumbers it drew and the maps' pages, which stay held until
            // they are written — then, an INSERT's, the bytes of the keys it referenced; and only then locks the
            // definition pages of the counting it keeps. Its tables are closed after all of them, and an UPDATE's key
            // bytes wait with what it keeps (measured, locking.md §8.5).
            HashSet<int> written = [.. Counters.Pages(), .. _tx.Counts.Select(count => count.Page),
                .. allocation is null ? [] : Allocator.GlobalMapPages(_ => true)];
            _ledger.Release([.. locked.Where(held => !written.Contains(held.Lock.Page))]);
            if (Statement is not { Updates: true }) Locks.KeysLetGo(null);
            KeepCountsOfFailure(0);
            locked = [.. locked.Where(held => written.Contains(held.Lock.Page)), .. DetachFrames(0)];
        }
        byte raisedTo = _tx.FormatRaisedTo;
        EndTransactionState();   // the staged releases with it: a rolled-back free frees nothing
        try
        {
            ResyncFormatVersion();   // the format is the file's again, until the raise is made again below
            // What the rollback writes is gathered into two transactions of its own, each published as one batch, a page it
            // leaves as committed not at all: first the AutoNumbers drawn, as ACE writes them at once, then the global maps
            // put right and the counting a failure keeps, as ACE's rollback writes them (locking.md §8.5).
            foreach (bool failedOnly in (ReadOnlySpan<bool>)[false, true])
            {
                BeginTransaction();
                try
                {
                    // A statement that failed on its own looks at the maps at once for the pages its undone writes took, as
                    // ACE's does: while the look is refused, once for each table it has open — the last after the definition
                    // pages of the counts it keeps (measured). A ROLLBACK leaves them to the session's next look.
                    if (failedOnly && allocation is not null) Allocator.RollBackTo(allocation, failed);
                    // A format version the transaction raised stays raised, written at once with the AutoNumbers, as ACE's
                    // ROLLBACK writes page 0 (RaiseFormatVersion).
                    if (!failedOnly && raisedTo != 0)
                    {
                        LockForUpdate(0);
                        RaiseFormatVersion(raisedTo);
                    }
                    for (int table = 1; failedOnly && failed && table < tables && Allocator.IsLookDue; table++) Allocator.Look();
                    HashSet<int> drawn = failed && !failedOnly ? [.. Counters.ToRestore(failed, failedOnly).Select(kept => kept.Page)] : [];
                    RestoreKeptCounters(failed, onCommitted: true, failedOnly);
                    if (failedOnly && failed && Allocator.IsLookDue) Allocator.Look();
                    // What a statement's failure keeps waits to be written, as ACE writes it about 500 ms after the statement
                    // (measured, locking.md §8.5); the AutoNumbers, and everything of a ROLLBACK, at once.
                    // A ROLLBACK's tables go as its first batch ends, ahead of its pages; a failed statement's after them.
                    PublishTransaction(later: failedOnly && failed && !_publisher.Closing, endsTables: !failed);
                    // A failed statement lets go of the definition page of the AutoNumbers it drew as they are written,
                    // and locks it again for the counting it keeps, as ACE's does (measured, locking.md §8.5).
                    _ledger.Release([.. locked.Where(held => drawn.Contains(held.Lock.Page))]);
                    locked = [.. locked.Where(held => !drawn.Contains(held.Lock.Page))];
                }
                catch
                {
                    AbandonTransaction();
                    throw;
                }
            }
        }
        finally
        {
            // The counters were this transaction's: written or not, they are no later transaction's to write.
            Counters.Clear();
            _ledger.Release(locked);
            // The table and referenced-key locks have gone already, as the first batch above ended (PublishTransaction); this
            // lets go of them only where that batch failed. So a failed UPDATE's bytes do not wait as ACE's do (locking.md
            // §11.3).
            LockOwner? keys = failed && Statement is { Updates: true } && !_publisher.Closing ? new LockOwner() : null;
            Locks.TransactionEnded(keys);
            if (keys is not null)
            {
                PublishLater(new PageBatch(), [keys]);
                _ledger.ReleaseAll(keys, newestFirst: true);   // those with no lock behind them
            }
            _statementSerial++;   // a table read under its locks asks again (StatementSerial)
        }
    }

    /// <summary>Opens a savepoint in the current transaction; pass the handle to <see cref="RollbackToSavepoint"/> or
    /// <see cref="ReleaseSavepoint"/>.</summary>
    public Savepoint CreateSavepoint()
    {
        if (_tx.Active is not { } transaction)
            throw new InvalidOperationException("No transaction is in progress.");
        Savepoint savepoint = transaction.Save(new FrameMark(_tx.PageCount, _tx.Releasing.Count, _tx.Dependencies.Count,
            Allocation: Allocator.State, TableLockCount: Locks.TransactionLockCount,
            StatementCountCount: _tx.Counts.Count, ChangedCount: _tx.Changed.Count));
        _tx.PushFrame();
        return savepoint;
    }

    /// <summary>Rolls the transaction back to <paramref name="savepoint"/>: undoes every write made since it was created and
    /// drops pages allocated after it, leaving the savepoint (and the transaction) open. The page locks the frames rolled back
    /// first took go with their writes, as ACE's rollback of a nested transaction lets go of the pages that transaction first
    /// locked (measured, locking.md §6.4, §8.4); its table locks stay to the end of the transaction. <paramref name="failed"/>
    /// as for <see cref="RollbackTransaction"/>.</summary>
    public void RollbackToSavepoint(Savepoint savepoint, bool failed = false)
    {
        if (_tx.Active is not { } transaction)
            throw new InvalidOperationException("No transaction is in progress.");
        FrameMark mark = transaction.MarkAt(savepoint);
        if (failed) KeepCountsOfFailure(mark.StatementCountCount);
        // The rows written since it are undone, and the statement rolled back rewrites nothing at its end.
        _tx.Counts.RemoveRange(mark.StatementCountCount, _tx.Counts.Count - mark.StatementCountCount);
        _tx.CountsStanding = Math.Min(_tx.CountsStanding, mark.StatementCountCount);
        CatalogRewrite.StatementRolledBack();
        // The page changes its frame noted are forgotten with the writes.
        for (int i = _tx.Changed.Count - 1; i >= mark.ChangedCount; i--)
            if (_tx.Find(_tx.Changed[i]) is { } changed) changed.Changed = false;
        _tx.Changed.RemoveRange(mark.ChangedCount, _tx.Changed.Count - mark.ChangedCount);
        EndConsideredRows();
        Hold[] gone = RestoreOverlay(transaction.TakeForRollbackTo(savepoint), mark.PageCount, savepoint.Index);
        // Before the allocator's rollback, which may itself hold pages the undone writes took.
        _tx.Releasing.RemoveRange(mark.ReleaseCount, _tx.Releasing.Count - mark.ReleaseCount);
        _tx.LookedFor = Math.Min(_tx.LookedFor, _tx.Releasing.Count);
        try
        {
            ResyncFormatVersion();   // page 0 may have been one of the restored images
            // A format version raised in the frames rolled back stays raised (RaiseFormatVersion).
            if (_tx.FormatRaisedTo != 0) RaiseFormatVersion(_tx.FormatRaisedTo);
            if (mark.Allocation is { } allocation)
            {
                Allocator.LockGlobalMapsFor(allocation);
                Allocator.RollBackTo(allocation, failed);
            }
            // Before the pages the frames first locked are let go: a kept counter goes back onto a TDEF page among them, which
            // is then written again without waiting for another user.
            RestoreKeptCounters(failed, onCommitted: false);
        }
        finally
        {
            _ledger.Release(gone);
            Locks.RolledBack(savepoint.Index + 1);   // a result handed back inside the frame is closed with it
        }
        // The writes that needed them are undone, so the conditions are no longer anything to hold the commit to.
        _tx.Dependencies.RemoveRange(mark.DependencyCount, _tx.Dependencies.Count - mark.DependencyCount);
        _tx.DependencyKeys.Clear();
        foreach ((_, _, object? key) in _tx.Dependencies)
            if (key is not null) _tx.DependencyKeys.Add(key);
    }

    /// <summary>Releases <paramref name="savepoint"/>, merging its changes — and the page locks its frame took — into the
    /// enclosing frame. Only the innermost open savepoint may be released.</summary>
    public void ReleaseSavepoint(Savepoint savepoint)
    {
        if (_tx.Active is not { } transaction)
            throw new InvalidOperationException("No transaction is in progress.");
        EndRow();
        // Its rows' counting stays with the transaction, whose COMMIT writes it (CountAtStatementEnd), in the order
        // ACE's COMMIT locks the definition pages (measured): the tables this statement was the first to open ahead of
        // those of the statements before it — the ones a cascade reached and then its own — and a table an earlier
        // statement opened after them all. Every row of it stands.
        FrameMark ended = transaction.MarkAt(savepoint);
        if (Statement is not null && _tx.Counts.Count > ended.StatementCountCount)
        {
            var rows = _tx.Counts.Skip(ended.StatementCountCount).ToList();
            int own = rows[0].Page;
            _tx.Counts.RemoveRange(ended.StatementCountCount, rows.Count);
            HeldLock[] before = [.. _ledger.Snapshot(_ledger.Transaction).Take(ended.TableLockCount)];
            bool Earlier(int page) => before.Contains(new HeldLock(JetLockRegion.TableWrite, page, false));
            _tx.Counts.InsertRange(0, [.. rows.Where(c => c.Page != own && !Earlier(c.Page)), .. rows.Where(c => c.Page == own && !Earlier(c.Page))]);
            _tx.Counts.AddRange(rows.Where(c => Earlier(c.Page)));
            _tx.CountsStanding = _tx.Counts.Count;
        }
        CatalogRewrite.StatementEnded();
        transaction.Release(savepoint);
        // The statement is a level of its own inside the transaction, and an UPDATE's rows one within it: each hands
        // its page locks over one at a time from the newest.
        if (Statement is { Updates: true }) _ledger.HandOver(_tx.Frame, 0, _tx.Frame);
        _ledger.HandOver(_tx.Frame, 0, _tx.Frames[^2]);
        _tx.PopFrame();
        Locks.FrameReleased(savepoint.Index + 1);
    }

    // Restores the transaction's pages to a savepoint: each before-image applied newest-first so the oldest wins for a page
    // touched in several frames — null meaning the page had no image at the savepoint. The logical page count is reset. The
    // page locks the frames rolled back first took are taken out of them, their pages leaving the transaction, and returned
    // for the caller to let go once the kept counters are written back; the frames above the savepoint are dropped.
    private Hold[] RestoreOverlay(List<KeyValuePair<int, byte[]?>> before, int pageCount, int frame)
    {
        foreach ((int page, byte[]? image) in before)
        {
            PageRecord record = _tx.Get(page);
            record.Image = image;
            record.Parsed = null;
        }
        _tx.PageCount = pageCount;
        foreach (PageRecord record in _tx.Records.Where(r => r.Image is null && r.AtCommit != CommitLock.None))
        {
            record.AtCommit = CommitLock.None;
            _tx.AtCommitOrder.Remove(record.Page);
        }
        // A page the transaction still has an image of after the restore — one an outer frame wrote — stays joined, its lock
        // kept with the frame outside the rollback; the rest leave the transaction, their locks let go.
        var gone = new List<Hold>();
        LockOwner kept = _tx.Frames[Math.Max(frame - 1, 0)];
        foreach (Hold hold in DetachFrames(frame))
        {
            if (_tx.Find(hold.Lock.Page) is { } record && ReferenceEquals(record.Hold, hold))
            {
                if (record.Image is not null)
                {
                    _ledger.Move(hold, kept);
                    continue;
                }
                LeaveTransaction(record);
            }
            gone.Add(hold);
        }
        _tx.DropFramesAbove(frame);
        // A definition page let go after an early publication, and first written in a frame rolled back, is the file's again:
        // the transaction has nothing on it but the AutoNumbers it published (RestoreKeptCounters).
        foreach (PageRecord record in _tx.Records.Where(r => r.Image is null)) record.PublishedEarly = null;
        foreach (PageRecord record in _tx.Records.ToArray()) _tx.DropIfEmpty(record);
        gone.Reverse();   // let go the newest first, as ACE lets a refused statement's pages go (measured, locking.md §8.9)
        return [.. gone];
    }

    // ----- The early write.

    /// <summary>Publishes, ahead of the open transaction's COMMIT, the pages it has taken out of the global free-pages map and
    /// the AutoNumbers it has drawn, and lets go of the maps' pages and of the tables' definition pages it has only counted
    /// on, as ACE writes page 1 and the TDEF page (its AutoNumber only) and lets them go about 500 ms after an INSERT inside a
    /// transaction (locking.md §8.3). Called at the end of each statement in the transaction, and what it gathers waits to be
    /// written as an implicit commit does, the pages locked until then. For a statement that <paramref name="failed"/>, once
    /// its savepoint is rolled back, only the definition pages, as ACE writes a failed INSERT's AutoNumber early
    /// (measured).</summary>
    /// <remarks>Only a registered user's transaction. The maps only after a statement that succeeded, and only when what it
    /// changed of them is pages taken (<see cref="PageAllocator.TakenOnly"/>). A definition page only when what it changed of
    /// it is counters (<see cref="CountersAheadOfCommit"/>). Not when another channel of this process has committed one of
    /// them since this transaction locked it, or a rollback to an open savepoint would put an image of one back. The maps'
    /// pages leave the transaction; a definition page stays in it with the transaction's counting on it, which goes onto the
    /// page as the file has it at the transaction's next lock of it, or at its COMMIT (<see cref="LockForUpdate"/>).</remarks>
    private void PublishAheadOfCommit(bool failed)
    {
        if (_tx.Active is not { } transaction || _user is null || _readOnly) return;
        var images = new Dictionary<int, byte[]>();

        // Not while the free map's holder page is still the image found to be more than pages taken: the maps are read and
        // compared again only once the transaction has written it again.
        int[] holders = failed || _tx.MapsHeldBack is { } held
            && ReferenceEquals(_tx.Find(held.Page)?.Image, held.Image) && ReferenceEquals(_tx.Find(held.Page)?.Derived, held.Baseline)
            ? []
            : Allocator.GlobalMapPages(page => _tx.Find(page)?.Derived is not null);
        int[] maps = [.. holders.Where(page => _tx.Find(page)?.Derived is not null)];
        var taken = new List<int>();
        foreach (int page in maps)
        {
            if (_tx.Find(page) is not { Image: { } image, Derived: { } baseline }) continue;   // locked to be read, left as it was
            int[]? pages = null;
            bool otherwise = transaction.RestoresImageOf(page) || !SamePage(page, baseline, Committed(page));
            if (otherwise || (pages = Allocator.TakenOnly(page, baseline, image)) is null)
            {
                if (!otherwise && page == holders[0]) _tx.MapsHeldBack = (page, baseline, image);
                images.Clear();
                taken.Clear();
                maps = [];
                break;
            }
            images[page] = image;
            taken.AddRange(pages);
        }

        // Page 0 with the format version a statement of the transaction raised goes as the maps' pages do: ACE writes it
        // alone about 500 ms after the statement and lets it go (measured, locking.md §8.3).
        if (!failed && _tx.FormatRaisedTo != 0 && _tx.Find(0) is { Image: { } raised, Derived: { } unraised }
            && !transaction.RestoresImageOf(0) && SamePage(0, unraised, Committed(0)))
        {
            images[0] = raised;
            maps = [.. maps, 0];
            _tx.FormatRaisedTo = 0;   // the file's now: no rollback has it to make again
        }

        var definitions = new List<int>();
        foreach (int page in Counters.Pages())
        {
            if (CountersAheadOfCommit(transaction, page) is not { } image) continue;
            images[page] = image;
            definitions.Add(page);
        }
        if (maps.Length == 0 && definitions.Count == 0) return;

        // The batch waits to be written, and the pages' locks with it, as an implicit commit's does: ACE writes it about
        // 500 ms after the statement, with what else waits, or in its COMMIT's batch when that comes first (measured,
        // locking.md §8.3).
        PageBatch batch = Gather([.. images.Keys], page => images[page], page => _tx.Find(page)!.Derived, _ => null);
        bool later = _publisher.Defers && !_publisher.Closing;
        if (later) PublishLater(batch);
        else PublishNow(batch);
        foreach (int page in maps)
        {
            PageRecord record = _tx.Find(page)!;
            record.Image = null;
            record.Parsed = null;
            LetGoOfPage(record);
            _tx.DropIfEmpty(record);
        }
        Allocator.TakenEarly(taken);
        foreach (int page in definitions)
        {
            PageRecord record = _tx.Find(page)!;
            LetGoOfPage(record);
            record.PublishedEarly = images[page];
            // The AutoNumbers drawn are the file's now: kept through a rollback, as each is, with nothing left of them for the
            // rollback to write (RestoreKeptCounters).
            Counters.Published(page);
        }

        // The page is the transaction's no longer: its lock goes with the batch that waits, or now.
        void LetGoOfPage(PageRecord record)
        {
            if (LeaveTransaction(record) is not { } hold) return;
            if (later) _publisher.UnlockLater(hold);
            else _ledger.Release(hold);
        }
    }

    // What the open transaction publishes of definition page <page> ahead of its COMMIT: the page as it locked it with the
    // AutoNumbers it has drawn there, and nothing else, as ACE's early write carries only the AutoNumber (locking.md §8.3).
    // Null when the page is not one to let go: not joined with an image, changed in more than counters, carrying another
    // counter kept through every rollback, changed in the file since it was locked, or one a rollback to an open savepoint
    // would put an image of back.
    private byte[]? CountersAheadOfCommit(Transaction transaction, int page)
    {
        if (_tx.Find(page) is not { Derived: { } baseline, Image: { } image }
            || transaction.RestoresImageOf(page) || !SamePage(page, baseline, Committed(page)))
            return null;

        byte[] counted = (byte[])baseline.Clone();
        foreach (int offset in Counters.Offsets(page))
            image.AsSpan(offset, sizeof(int)).CopyTo(counted.AsSpan(offset));
        if (!SamePage(page, counted, image)) return null;

        byte[] published = (byte[])baseline.Clone();
        foreach (int offset in Counters.KeptThroughEveryRollback(page))
        {
            if (!IsAutoNumber(offset)) return null;
            image.AsSpan(offset, sizeof(int)).CopyTo(published.AsSpan(offset));
        }
        return published;
    }

    // Whether the counter at <offset> of a definition page is an AutoNumber — the table's, or its complex columns' — and
    // not a count of rows or index entries.
    private bool IsAutoNumber(int offset) =>
        offset == _format.TdefLastAutoNumberOffset || offset == _format.TdefComplexAutoNumberOffset;

    // ----- Close.

    /// <summary>The writes of a close, made once, before the channel lets anything go (<see cref="Dispose"/>): what waits to
    /// be written first, as ACE's close writes it (measured, locking.md §8.2), then <paramref name="ownBatch"/> — what a
    /// database's close writes of its own (<see cref="JetDatabase.Dispose"/>). Nothing waits from here on.</summary>
    /// <remarks>What waits is tried twice, as ACE's close tries it (measured, locking.md §8.6): as the close begins, and with
    /// the close's own batch, which carries it — on its own again when the close has no batch. A refusal of it by the file
    /// (<see cref="IsFileRefusal"/>) is not reported, as ACE's close reports none. Anything else is thrown, and what still
    /// waits is lost with the connection. A transaction still open is rolled back first, and its rollback's batch carries what
    /// waits: refused with it, the close makes no batch of its own.</remarks>
    internal void Closing(Action? ownBatch)
    {
        bool refused = false;
        try
        {
            if (InTransaction && !_readOnly)
            {
                bool waited = _publisher.Waiting is not null;
                try { RollbackTransaction(); }
                catch (Exception failure) when (waited && IsFileRefusal(failure)) { ownBatch = null; }
            }
            _publisher.Closing = true;   // made again, by the channel's own close after its database's, it finds nothing waiting
            void WriteWhatWaits()
            {
                try { WriteWaiting(); }
                catch (Exception failure) when (IsFileRefusal(failure)) { refused = true; }   // still waits
            }
            WriteWhatWaits();
            try { ownBatch?.Invoke(); }
            catch (Exception failure) when (refused && IsFileRefusal(failure))
            {
                // the batch was to carry what waited: refused with it, that was its second attempt
            }
            if (refused) WriteWhatWaits();
        }
        finally
        {
            _publisher.LoseWaiting();
        }
    }

    /// <summary>Closes the channel: makes the close's writes (<see cref="Closing"/>) and lets go of everything it holds, each
    /// thing whatever letting go of the one before it met; what the steps met is reported once all have run. A transaction
    /// still open is discarded.</summary>
    /// <remarks>A second call, and one made while another thread is still inside the first, lets go of nothing again and
    /// returns at once.</remarks>
    public void Dispose()
    {
        // Everything is let go once: the cache and the lock manager are counted.
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        List<Exception>? met = null;
        void LetGo(Action step)
        {
            try { step(); }
            catch (Exception failure) { (met ??= []).Add(failure); }
        }

        // A transaction left open publishes nothing; the pages it held are let go for the other channels and users.
        if (_tx.Active is not null) LetGo(AbandonTransaction);
        // The close's writes, where a database's close has not made them with its own (Closing).
        LetGo(() => Closing(ownBatch: null));
        LetGo(Locks.ChannelClosing);
        if (!_readOnly)
            LetGo(() => { lock (_io) _stream.Flush(flushToDisk: false); });
        LetGo(() => _user?.Closing());   // its look at the commit slots, the database still open (locking.md §8.7)
        LetGo(_publisher.Close);   // a close flushes nothing
        LetGo(() => _cache.WaitsNoLonger(this));
        LetGo(() => _ledger.AssertBalanced());   // nothing it held is left held
        LetGo(_stream.Dispose);
        LetGo(() => _user?.Dispose());   // deregisters, once the file is closed as ACE closes it first, and deletes the lock file
        LetGo(() => PageCache.ReleaseKey(_identity));   // last channel on this file drops the shared pool
        if (_ownsLocks) LetGo(() => MonitorLockManager.ReleaseKey(_identity));   // and the shared lock manager

        if (met is [var only]) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(only);
        if (met is { Count: > 1 }) throw new AggregateException("Closing the database met more than one failure.", met);
    }

    // The holds of the open transaction's frames from frame <first> up, the oldest frame first and in each the oldest hold
    // first, taken out of them: the page locks those frames first took.
    private Hold[] DetachFrames(int first) =>
        [.. _tx.Frames.Skip(first).ToArray().SelectMany(frame => _ledger.Detach(frame))];

    // Gives the open transaction up, publishing nothing: the locks of the rows it considered, the newest first, and of its
    // frames go, each though another fails to, and its state is dropped.
    private void AbandonTransaction()
    {
        try { _ledger.Release([.. TakeConsideredRows(), .. DetachFrames(0)]); }
        finally { EndTransactionState(); }
    }

    // Drops what the open transaction has: its state, what the catalog rewrite noted of it, and the pages the allocator handed
    // it — the one place a transaction's state ends, committed, rolled back or abandoned.
    private void EndTransactionState()
    {
        _tx.Reset();
        CatalogRewrite.TransactionEnded();
        _taken.Clear();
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
    /// <summary>A new query (CREATE VIEW/PROCEDURE), a make-table query, or a row written through the table API rather than
    /// SQL — as a DAO recordset's AddNew, Edit and Delete are (all verified):
    /// <i>"Cannot update. Database or object is read-only."</i></summary>
    DatabaseOrObject,
}
