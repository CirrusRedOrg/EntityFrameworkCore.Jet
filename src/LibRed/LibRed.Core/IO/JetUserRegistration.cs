using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace LibRed.IO;

/// <summary>
/// One connection registered as a Jet user of one database: its lock file held open, its group-0 user byte locked —
/// and its group-1 byte, in row-level locking mode — and its record written: what ACE does on a shared or read-only
/// open, so that Access sees the connection in the file (<c>docs/format/locking.md</c> §1, §3). Disposing deregisters
/// it and deletes the lock file, which another user's open handle on it refuses.
/// </summary>
/// <remarks>
/// <para>One per <see cref="PageChannel"/>, as each ACE connection is a user of its own, with its own handle on the
/// lock file, its own number, record and commit slot — two connections in one process included (measured). The
/// byte-range locks belong to the handle, and Windows refuses a range another handle of the same process holds as it
/// refuses another process's, so two channels of one process meet each other's locks exactly as two processes
/// do.</para>
/// <para>The commit slot its number names is written by <see cref="PageChannel"/> around each batch, and watched by
/// <see cref="PageCache"/>. The page write locks, the long-value locks and the table locks are taken here, on the
/// connection's handle (<see cref="Lock"/>), on behalf of whatever of the connection holds them: its statement, its
/// transaction, a result being read.</para>
/// </remarks>
internal sealed class JetUserRegistration : IDisposable
{
    /// <summary>The security name in the record. LibRed has no user-level security, and ACE opening a database
    /// without a workgroup file writes this one (measured).</summary>
    public const string SecurityName = "Admin";

    /// <summary>ACE's error 3239, for an open that finds every user number taken (measured, locking.md §5.2).</summary>
    public const string TooManyUsersMessage = "Too many active users.";

    /// <summary>ACE's error 3050, for a read-only open whose lock file cannot be opened (measured, locking.md
    /// §1).</summary>
    public const string CouldNotLockFileMessage = "Could not lock file.";

    /// <summary>ACE's error 3051, for a writable shared open made as asked (<see cref="JetOpenMode.ReadWrite"/>) whose
    /// lock file Windows denies it: it names the lock file (measured).</summary>
    public static string CannotOpenOrWriteMessage(string file) =>
        $"The Microsoft Access database engine cannot open or write to the file '{file}'. It is already opened "
        + "exclusively by another user, or you need permission to view and write its data.";

    /// <summary>ACE's error 3043, for an open whose computer name does not fit the 32 bytes ACE asks Windows for it
    /// in (measured, locking.md §2.3).</summary>
    public const string NetworkAccessInterruptedMessage =
        "Your network access was interrupted. To continue, close the database, and then open it again.";

    /// <summary>ACE's error 3045, for an open refused because the database file is held open in a way that does not
    /// share it, when the lock file holds no first record (measured, locking.md §4.3). It names the file only when its
    /// extension is one ACE takes for an ACE database's, in lower case; for any other — <c>.ACCDB</c>, <c>.mdb</c> —
    /// the name is empty (measured).</summary>
    public static string FileInUseMessage(string databasePath) =>
        $"Could not use '{(JetLockFile.HasAceExtension(databasePath, StringComparison.Ordinal) ? databasePath : "")}'; file already in use.";

    /// <summary>ACE's error 3704, for the same refusal when the lock file holds a first record: it names that record's
    /// user, whoever is connected (measured, locking.md §4.3).</summary>
    public static string AlreadyOpenedByMessage(string securityName, string computerName) =>
        $"You attempted to open a database that is already opened by user '{securityName}' on machine '{computerName}'. Try again when the database is available.";

    // How long ACE goes on walking the user numbers, pass after pass with no pause, before it gives up with 3239
    // (measured: 1.51 s, twice).
    private static readonly TimeSpan TooManyUsersAfter = TimeSpan.FromSeconds(1.5);

    /// <summary>ACE's error 3218, for a write refused a page lock once the retries are spent (measured,
    /// locking.md §4.2).</summary>
    public const string CurrentlyLockedMessage = "Could not update; currently locked.";

    /// <summary>ACE's error 3624, for a read of a chained long value refused its shared byte on the chain's first page
    /// once the retries are spent, and for a child row's foreign-key check refused its shared byte on the parent's index
    /// page (measured, locking.md §4.2).</summary>
    public const string CouldNotReadMessage = "Could not read the record; currently locked by another user.";

    /// <summary>ACE's error 3709, for a chained long value an index entry is keyed from, refused its shared byte on the
    /// chain's first page (<see cref="JetLockPurpose.LongValueKey"/>).</summary>
    public const string SearchKeyNotFoundMessage = "The search key was not found in any record.";

    /// <summary>ACE's error 3167, for a row a statement reaches that has been deleted: by another user since this
    /// connection read what leads to it (<see cref="Storage.Table.ReadAgain"/>), or by the statement's own cascade
    /// (measured).</summary>
    public const string RecordDeletedMessage = "Record is deleted.";

    /// <summary>ACE's error 3202, for an <c>UPDATE</c> replacing a chained long value refused the exclusive lock on the
    /// old chain's first page once the retries are spent, and its 3046 — the same text — for a page the database file
    /// itself refuses to have written (<see cref="LockViolation"/>; measured, locking.md §4.2, §8.6).</summary>
    public const string CouldNotSaveMessage = "Could not save; currently locked by another user.";

    /// <summary>The HRESULT of Windows' ERROR_SHARING_VIOLATION: a file is held open by another handle that does not
    /// share it as this open asks.</summary>
    public const int SharingViolation = unchecked((int)0x80070020);

    /// <summary>The HRESULT of Windows' ERROR_LOCK_VIOLATION: another handle holds a byte-range lock on the bytes of
    /// the file a read or write is of.</summary>
    public const int LockViolation = unchecked((int)0x80070021);

    /// <summary>What this connection does between two attempts of a refused lock, given the wait ACE makes there
    /// (<see cref="JetEngineSettings.LockDelay"/>; its attempts are about 108 ms apart, its own work between them
    /// included — measured, locking.md §4.1): its channel's wait (<see cref="PageChannel.WaitRefused"/>), or a plain
    /// sleep with no channel.</summary>
    internal Action<TimeSpan> BetweenAttempts { get; set; } = Thread.Sleep;

    private readonly JetLockFile _lockFile;
    private readonly string _lockFilePath;

    // The locks this connection holds, by region and page, with how many holders of each kind — its transaction with
    // a page in its set of changed pages or a table it wrote, its statement, a result being read. The OS lock is
    // taken when a count leaves zero and released when it returns to it: the connection never waits for itself, and
    // every other user — another channel of this process included — waits for it. Under a lock of its own, never
    // held across a retry's sleep: a result can let go from another thread.
    private readonly Dictionary<(JetLockRegion Region, int Page), Holders> _held = [];
    private readonly Lock _heldGate = new();

    // How many times this connection has barred new connections while holding its group-5 byte, less the times it has
    // admitted them since: the byte is held while this is above zero (SetConnectionControl).
    private int _bars;

    // Whether the user holds its group-1 byte with its group-0 byte: the database is in row-level locking mode
    // (TakeUserNumber).
    private readonly bool _rowLocking;

    // Reads the database's commit-slot table as the file has it now: the channel's, whose file it is (Connect).
    private readonly Func<byte[]> _commitTable;

    private JetUserRegistration(JetLockFile lockFile, string lockFilePath, int user, bool rowLocking, Func<byte[]> commitTable)
    {
        _lockFile = lockFile;
        _lockFilePath = lockFilePath;
        User = user;
        _rowLocking = rowLocking;
        _commitTable = commitTable;
    }

    /// <summary>The user number taken: the index of the record, and of the bytes held.</summary>
    public int User { get; }

    /// <summary>Registers as a user of <paramref name="databasePath"/>, as ACE's connection does once it has the
    /// database file open (locking.md §2, §5): opens the lock file, creating it when missing, takes a user number and
    /// writes the user's record, as every ACE connection writes it, whatever the number's last user left there
    /// (measured). Returns null, having touched nothing, off Windows; and null, with <paramref name="unavailable"/>
    /// saying which, when the lock file cannot be opened in one of the ways ACE then opens the database differently
    /// (<see cref="LockFileUnavailable"/>).</summary>
    /// <param name="databasePath">The database.</param>
    /// <param name="ace">The database is in an ACE format, which names its lock file
    /// (<see cref="JetLockFile.PathFor"/>).</param>
    /// <param name="readOnly">The connection is read-only: it does not ask for row-level locking
    /// (<see cref="TakeUserNumber"/>).</param>
    /// <param name="commitTable">Reads the database's commit-slot table (page-00 §2.2) as the file has it now, slot 0
    /// first: a number whose slot holds less than a count is not taken (<see cref="TakeUserNumber"/>), and a slot a
    /// user left mid-write refuses the open (<see cref="AskMidWrite"/>).</param>
    /// <param name="unavailable">Why there is no lock file to register in, when it is for one of ACE's two
    /// reasons.</param>
    /// <exception cref="InvalidDataException">A slot says the file was left mid-write, or holds a corrupted page:
    /// ACE's 3343, with this connection's bytes let go first and the lock file closed, not deleted (measured).</exception>
    /// <exception cref="IOException">Every user number is taken: ACE's 3239. Or another user has barred new
    /// connections (connection control, <see cref="PassConnectionControl"/>): ACE's 3734 naming that user from its
    /// record, or 3733 when no user is found holding the bar — the open is refused, with this connection's bytes let
    /// go first and the lock file closed and its delete tried. Or the computer's name does not fit the record: ACE's 3043. Or the operating system failed
    /// the lock file in any other way, which refuses the open too.</exception>
    public static JetUserRegistration? Connect(string databasePath, bool ace, bool readOnly, Func<byte[]> commitTable,
        out LockFileUnavailable unavailable)
    {
        unavailable = LockFileUnavailable.None;
        if (!OperatingSystem.IsWindows()) return null;
        string lockFilePath = JetLockFile.PathFor(databasePath, ace);

        JetLockFile lockFile;
        try { lockFile = JetLockFile.Open(lockFilePath, createIfMissing: true); }
        catch (UnauthorizedAccessException)
        {
            unavailable = LockFileUnavailable.ReadOnly;
            return null;
        }
        catch (IOException e) when (e.HResult == SharingViolation || e is FileNotFoundException)
        {
            unavailable = LockFileUnavailable.InUse;
            return null;
        }

        string? refusal;
        bool midWrite;
        try
        {
            byte[] slots = commitTable();
            (int user, bool rowLocking) = TakeUserNumber(lockFile, readOnly, slots);
            lockFile.Write(JetLockLayout.UserRecordOffset(user),
                JetLockLayout.UserRecord(ComputerName(), Encoding.ASCII.GetBytes(SecurityName)));

            // The slots are looked at once the record is written and before the connection-control check (measured).
            midWrite = AskMidWrite(lockFile, slots, commitTable, tries: 2);
            if (midWrite) refusal = UnrecognizedFormatMessage(databasePath);
            else lock (ConnectionControlGate) refusal = PassConnectionControl(lockFile, user, bar: false);
            if (refusal is null)
                return new JetUserRegistration(lockFile, lockFilePath, user, rowLocking, commitTable);

            // Refused: ACE lets its group-1 byte go, then its user byte, and leaves its record (measured).
            if (rowLocking) lockFile.Unlock(JetLockLayout.SessionByte(user), 1);
            lockFile.Unlock(JetLockLayout.UserByte(user), 1);
        }
        catch
        {
            lockFile.Dispose();   // releases whatever it took
            throw;
        }

        // Then it closes the lock file, and — refused by connection control — deletes it, as a user closing does
        // (measured): whoever holds the bar has the file open, which refuses the delete. Refused for a slot, it leaves
        // the lock file there (measured).
        lockFile.Dispose();
        if (midWrite) throw new InvalidDataException(refusal);
        JetLockFile.Delete(lockFilePath);
        throw new IOException(refusal);
    }

    /// <summary>ACE's error 3343, for an open of a database a commit slot says was left mid-write, or holds a
    /// corrupted page (measured, locking.md §8.7).</summary>
    public static string UnrecognizedFormatMessage(string databasePath) => $"Unrecognized database format '{databasePath}'.";

    /// <summary>The first commit count: a slot below it holds no count but a state — <c>00 00</c> mid-write,
    /// <c>01 00</c> a corrupted page (page-00 §2.2) — or nothing ACE writes.</summary>
    public const ushort FirstCommitCount = 0x0100;

    private const ushort MidWriteSlot = 0, CorruptedPageSlot = 1;

    /// <summary>Slot <paramref name="number"/> of a commit-slot table: little-endian 16-bit.</summary>
    public static ushort CommitSlot(ReadOnlySpan<byte> table, int number) =>
        BinaryPrimitives.ReadUInt16LittleEndian(table[(number * sizeof(ushort))..]);

    /// <summary>Whether a commit-slot table read with no lock file to ask — an exclusive open's — refuses the open, as
    /// ACE's exclusive open is refused with 3343: any slot at <c>00 00</c> or <c>01 00</c> (measured).</summary>
    public static bool LeftMidWrite(ReadOnlySpan<byte> slots)
    {
        for (int slot = 0; slot < slots.Length / sizeof(ushort); slot++)
            if (CommitSlot(slots, slot) is MidWriteSlot or CorruptedPageSlot) return true;
        return false;
    }

    /// <summary>ACE's look at the commit slots as a user connects, and as it closes (measured, locking.md §8.7). From slot 0
    /// up: a slot at <c>01 00</c> refuses the open at once. For one at <c>00 00</c> — a multi-page batch not finished —
    /// the byte of that number in group 0 is tried (slot 0: byte 0): refused, its user is connected and writing, and the
    /// look goes on; granted, the table is read again from the file and the byte let go, and a slot still at
    /// <c>00 00</c> — its user died mid-batch — is tried so <paramref name="tries"/> times, the open refused after the
    /// last. A closing user makes one try of each and nothing follows from it.</summary>
    private static bool AskMidWrite(JetLockFile lockFile, byte[] slots, Func<byte[]> commitTable, int tries)
    {
        for (int slot = 0; slot < slots.Length / sizeof(ushort); slot++)
        {
            ushort value = CommitSlot(slots, slot);
            if (value == CorruptedPageSlot) return true;
            if (value != MidWriteSlot) continue;

            long userByte = JetLockLayout.UserGroupStart(JetLockLayout.UserGroup) + slot;
            int gone = 0;
            while (gone < tries && lockFile.TryLock(userByte, 1))
            {
                try { slots = commitTable(); }
                finally { lockFile.Unlock(userByte, 1); }
                if (CommitSlot(slots, slot) != MidWriteSlot) break;
                gone++;
            }
            if (gone == tries) return true;
        }
        return false;
    }

    /// <summary>What ACE reports for an open of <paramref name="databasePath"/> that Windows refused with a sharing
    /// violation on the database file, and what it does to find out (measured, locking.md §4.3): it opens the lock file
    /// the database's name gives it, not having read the file — as a connecting user does, creating it when missing —
    /// reads the first record, takes no lock, closes the file and deletes it, which any other handle on it refuses.
    /// With a first record there the refusal is 3704 naming it, whoever is connected; with none — the file empty, or
    /// not to be opened — 3045.</summary>
    public static string RefusedOpen(string databasePath)
    {
        if (!OperatingSystem.IsWindows()) return FileInUseMessage(databasePath);

        string lockFilePath = JetLockFile.PathFor(databasePath);
        Span<byte> record = stackalloc byte[JetLockLayout.UserRecordSize];
        int read;
        try
        {
            using (JetLockFile lockFile = JetLockFile.Open(lockFilePath, createIfMissing: true))
                read = lockFile.Read(JetLockLayout.UserRecordOffset(1), record);
            JetLockFile.Delete(lockFilePath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return FileInUseMessage(databasePath);
        }

        if (read < JetLockLayout.UserRecordSize) return FileInUseMessage(databasePath);
        (string computerName, string securityName) = JetLockLayout.RecordNames(record);
        return AlreadyOpenedByMessage(securityName, computerName);
    }

    // The computer name as ACE asks Windows for it: GetComputerNameA — the NetBIOS name in the machine's ANSI code
    // page — into a 32-byte buffer; a name that does not fit fails the open with 3043 (measured).
    [SupportedOSPlatform("windows")]
    private static ReadOnlySpan<byte> ComputerName()
    {
        byte[] name = new byte[JetLockLayout.RecordNameSize];
        uint length = (uint)name.Length;
        if (!NativeMethods.GetComputerNameA(name, ref length)) throw new IOException(NetworkAccessInterruptedMessage);
        return name.AsSpan(0, (int)length);
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [SupportedOSPlatform("windows")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetComputerNameA([Out] byte[] buffer, ref uint size);
    }

    /// <summary>ACE's search for a user number (measured, locking.md §5.2), which also settles whether the user holds a
    /// group-1 byte: the database is in row-level locking mode while its users hold one, the mode its first user asked
    /// for. A connection opened for writing asks for it, as ACE's OLE DB connection does by default: it tries the whole
    /// of group 0, and granted — alone — lets it go and is in row-level mode; refused, it tries the whole of group 1,
    /// and granted — the users connected hold no byte there — lets it go and joins them, holding none. A read-only
    /// connection does not ask: it tries the whole of group 1 first, and only refused is it in row-level mode. Then each
    /// number from 1 in turn: in row-level mode its group-1 byte and then its group-0 byte, both tried whatever the
    /// first got, the number taken with both; otherwise its group-0 byte alone. The one byte it gets of a number it
    /// does not take it keeps, until the lock file is closed, as ACE does. A number whose commit slot in
    /// <paramref name="slots"/> holds less than a count (<see cref="FirstCommitCount"/>) is passed over, neither byte
    /// tried (measured: <c>00 00</c>, <c>01 00</c>, <c>02 00</c>, <c>80 00</c>, <c>FF 00</c>).</summary>
    /// <exception cref="IOException">No number could be taken: ACE walks them again and again, with no pause, for
    /// about 1.5 s, and then fails with 3239.</exception>
    private static (int User, bool RowLocking) TakeUserNumber(JetLockFile lockFile, bool readOnly, ReadOnlySpan<byte> slots)
    {
        long users = JetLockLayout.UserByte(1);
        long sessions = JetLockLayout.SessionByte(1);
        const int all = JetLockLayout.MaxUserNumber;

        bool rowLocking = true;
        if (!readOnly && lockFile.TryLock(users, all)) lockFile.Unlock(users, all);
        else if (lockFile.TryLock(sessions, all))
        {
            lockFile.Unlock(sessions, all);
            rowLocking = false;
        }

        long started = Stopwatch.GetTimestamp();
        do
        {
            for (int user = 1; user <= all; user++)
            {
                if (CommitSlot(slots, user) < FirstCommitCount) continue;
                bool session = !rowLocking || lockFile.TryLock(JetLockLayout.SessionByte(user), 1);
                bool userByte = lockFile.TryLock(JetLockLayout.UserByte(user), 1);
                if (session && userByte) return (user, rowLocking);
            }
        } while (Stopwatch.GetElapsedTime(started) < TooManyUsersAfter);

        throw new IOException(TooManyUsersMessage);
    }

    // A connecting user's rounds of the connection-control check, in all, before it gives up (measured: 10). A user
    // setting connection control makes one (measured).
    private const int ConnectionControlRounds = 10;

    // Every connection-control check of the process's connections, a connecting one's and a setter's, one at a time, as
    // ACE's are (measured: of six connections of one process setting connection control at the same moment, and of six
    // connecting at the same moment, thousands of times over, no call of one's check fell inside another's). Otherwise
    // one's momentary hold of the whole of group 5 would refuse another the group with nobody barring.
    private static readonly Lock ConnectionControlGate = new();

    /// <summary>ACE's connection-control check (measured, locking.md §5.4), made by a user once it has its number and
    /// has written its record, and by a user setting connection control (<paramref name="bar"/>). The whole of group 5
    /// granted — nobody bars new connections — is let go, and the newcomer is connected; the setter then tries its own
    /// byte of the group, which it holds when granted, and holds nothing when refused. Refused the whole group, it
    /// takes the number of records in the lock file from the file's length and tries byte 0 of group 6. Granted, that
    /// is let go and the group-5 byte of every record's number but its own is tried, from 1 up: one granted is let go,
    /// and the first refused is the user barring connections, whose record is read. Refused byte 0, the group-6 byte of
    /// every record's number is tried from the highest down to 1, the user's own included, each one granted let go at
    /// once: a refused byte of another user names that user, its record read, and a refused byte of the user's own ends
    /// the round naming no one. A newcomer that finds no holder starts again from the whole of group 5, ten rounds in
    /// all, none waiting for the next; a setter makes the one round.</summary>
    /// <returns>Null when the newcomer is connected, or the setter holds its byte. Otherwise the refusal: ACE's 3734
    /// with the names in the record of the user found, or 3733, an unknown user, with none found. A newcomer's open
    /// fails with it; a setter refused holds nothing and raises nothing.</returns>
    private static string? PassConnectionControl(JetLockFile lockFile, int user, bool bar)
    {
        long control = JetLockLayout.UserGroupStart(JetLockLayout.ConnectionControlGroup);
        long followUp = JetLockLayout.UserGroupStart(JetLockLayout.ConnectionControlFollowUpGroup);

        for (int round = 0; round < (bar ? 1 : ConnectionControlRounds); round++)
        {
            if (lockFile.TryLock(control, JetLockLayout.UserGroupSize))
            {
                lockFile.Unlock(control, JetLockLayout.UserGroupSize);
                if (!bar || lockFile.TryLock(JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlGroup, user), 1))
                    return null;
                break;   // another user's lock landed on the byte in between: the setter stops there
            }

            int records = (int)Math.Min(lockFile.Length / JetLockLayout.UserRecordSize, JetLockLayout.MaxUserNumber);
            if (lockFile.TryLock(followUp, 1))
            {
                lockFile.Unlock(followUp, 1);
                for (int other = 1; other <= records; other++)
                {
                    if (other == user) continue;
                    long barring = JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlGroup, other);
                    if (!lockFile.TryLock(barring, 1)) return BarredByMessage(lockFile, other);
                    lockFile.Unlock(barring, 1);
                }
            }
            else
            {
                for (int other = records; other >= 1; other--)
                {
                    long held = JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlFollowUpGroup, other);
                    if (lockFile.TryLock(held, 1))
                    {
                        lockFile.Unlock(held, 1);
                        continue;
                    }

                    if (other == user) break;
                    return BarredByMessage(lockFile, other);
                }
            }
        }

        return BarredByUnknownUserMessage;
    }

    // ACE's 3734, the names read from the barring user's record (measured: 'Admin' on machine 'DESKTOP-D1RBTPV' for a
    // record holding them).
    private static string BarredByMessage(JetLockFile lockFile, int holder)
    {
        Span<byte> record = stackalloc byte[JetLockLayout.UserRecordSize];
        int read = lockFile.Read(JetLockLayout.UserRecordOffset(holder), record);
        (string computerName, string securityName) = JetLockLayout.RecordNames(record[..read]);
        return BarredByUserMessage(securityName, computerName);
    }

    /// <summary>ACE's error 3734, for an open refused because the user named — the record of the number whose byte
    /// was found held — holds the database barred to new connections — connection control (measured, locking.md
    /// §7).</summary>
    public static string BarredByUserMessage(string securityName, string computerName) =>
        $"The database has been placed in a state by user '{securityName}' on machine '{computerName}' that prevents it from being opened or locked.";

    /// <summary>ACE's error 3733, for an open refused by connection control when no user is found holding it
    /// (measured, locking.md §4.3).</summary>
    public const string BarredByUnknownUserMessage =
        "The database has been placed in a state by an unknown user that prevents it from being opened or locked.";

    /// <summary>Bars new connections, or admits them again, as ACE's session property <c>Jet OLEDB:Connection
    /// Control</c> does set to 1 or 2 (measured, locking.md §5.4). Barring runs the connection-control check
    /// (<see cref="PassConnectionControl"/>): with nobody barring, this user takes its group-5 byte and holds it;
    /// otherwise it holds nothing and raises nothing. Barring again while the byte is held makes no lock call and only
    /// counts, and the byte is let go by as many admits — or by <see cref="Dispose"/>; an admit while it holds nothing
    /// does nothing.</summary>
    /// <remarks>Not thread-safe, like the rest of a channel's state: one caller at a time.</remarks>
    public void SetConnectionControl(bool bar)
    {
        if (!bar)
        {
            if (_bars > 0 && --_bars == 0)
                _lockFile.Unlock(JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlGroup, User), 1);
            return;
        }

        if (_bars > 0)
        {
            _bars++;
            return;
        }

        lock (ConnectionControlGate)
            if (PassConnectionControl(_lockFile, User, bar: true) is null) _bars = 1;
    }

    /// <summary>ACE's error 3211, for a table lock refused once the retries are spent (measured for <c>ALTER
    /// TABLE</c> and <c>CREATE INDEX</c>, and for an <c>INSERT</c> refused the table's deny-write lock, locking.md
    /// §7).</summary>
    public static string TableInUseMessage(string table) =>
        $"The database engine could not lock table '{table}' because it is already in use by another person or process.";

    /// <summary>ACE's error 3008, for a table's read byte refused once the retries are spent: another user holds the
    /// table for a design change (measured: a <c>SELECT</c> beside another connection's <c>ALTER TABLE</c> in an open
    /// transaction, locking.md §4.2); and for an <c>INSERT</c> refused its shared byte in the table-write region
    /// (measured).</summary>
    public static string TableOpenedExclusivelyMessage(string table) =>
        $"The table '{table}' is already opened exclusively by another user, or it is already open through the user interface and cannot be manipulated programmatically.";

    /// <summary>ACE's error 3009, for the deny-write lock refused a table opened for writing by something other than a
    /// statement naming it as its target once the retries are spent (measured, locking.md §4.2, §10.3): an updatable recordset's
    /// open, naming the table, and the open of a relationship's child table as a parent row's children are looked for,
    /// the name empty.</summary>
    public static string TableCannotBeLockedMessage(string table) =>
        $"You tried to lock table '{table}' while opening it, but the table cannot be locked because it is currently in use. Wait a moment, and then try the operation again.";

    /// <summary>Takes this user's lock on <paramref name="page"/>'s window in <paramref name="region"/> for one more
    /// holder in the connection, for <paramref name="purpose"/> (locking.md §3, §6): <paramref name="exclusive"/>, or
    /// the shared byte. A lock another user holds refuses it, and it is retried as ACE retries it — 100 ms apart, as
    /// many attempts as the purpose's terms for the lock say (<see cref="JetLockPurpose.Terms"/>) — and then refused as
    /// they say (<see cref="JetLockPurpose.Refuse"/>): with ACE's error, naming <paramref name="table"/> where it names
    /// one, or with no exception, the caller going ahead without the lock.</summary>
    /// <returns>True when this call took an operating-system lock; false when the connection already held the lock and
    /// the caller has only joined it — it has then been held throughout, and no other user can have taken it
    /// meanwhile; null when it was refused with no exception, and nothing is held.</returns>
    /// <exception cref="InvalidOperationException">Refused with ACE's error.</exception>
    /// <remarks>
    /// <para>Pair every call that returns true or false with one <see cref="Unlock"/> of the same lock.</para>
    /// <para>Windows refuses an exclusive range overlapping a byte the same handle holds. So the connection's own
    /// shared and exclusive holders of one window never stand in each other's way, as ACE's do not (measured): an
    /// exclusive lock taken while the connection holds its shared byte is ACE's upgrade — the other users' bytes
    /// (<see cref="JetLockLayout.UpgradeRanges"/>) on top of its own, let go again before the byte is; an exclusive lock
    /// taken while the connection holds no byte of its own is ACE's single range; and a shared holder that joins an
    /// exclusive lock the connection holds makes no lock call, as ACE's makes none, and has no byte under it. When the
    /// single range is let go while such holders remain, nothing is taken for them — ACE lets the range go in one call
    /// and takes no byte — so they hold nothing from then on, and the next shared holder to come takes the byte. In the
    /// table-read region the range instead stays held, with no byte taken, until the last shared holder lets go — as
    /// ACE keeps a design lock while a reader of the connection outlives it (measured) — and an exclusive lock asked for
    /// meanwhile joins it. To every other user's lock either form conflicts as ACE's single range does: all their bytes
    /// are covered. Which of its own holders refuse a connection's design change, as ACE refuses it, is
    /// <see cref="PageChannel.LockTable"/>'s to say.</para>
    /// </remarks>
    public bool? Lock(JetLockRegion region, int page, bool exclusive, JetLockPurpose purpose, string? table = null)
    {
        JetLockPurpose terms = purpose.Terms(region, exclusive);
        for (int attempt = 1; ; attempt++)
        {
            lock (_heldGate)
            {
                ref Holders held = ref CollectionsMarshal.GetValueRefOrAddDefault(_held, (region, page), out _);
                bool? took = exclusive ? TryHoldExclusive(ref held, region, page) : TryHoldShared(ref held, region, page);
                if (took is { } taken) return taken;
                if (held is { Shared: 0, Exclusive: 0 }) _held.Remove((region, page));
            }

            if (attempt == terms.Attempts)
            {
                terms.Refuse(table);
                return null;
            }
            BetweenAttempts(JetEngineSettings.LockDelay);
        }
    }

    /// <summary>Lets go of a lock <see cref="Lock"/> took or joined, for one holder; the last to let go releases the
    /// operating-system lock.</summary>
    public void Unlock(JetLockRegion region, int page, bool exclusive)
    {
        lock (_heldGate)
        {
            ref Holders held = ref CollectionsMarshal.GetValueRefOrNullRef(_held, (region, page));
            if (Unsafe.IsNullRef(ref held) || (exclusive ? held.Exclusive : held.Shared) == 0)
                throw new InvalidOperationException($"No {(exclusive ? "exclusive" : "shared")} region-{(int)region} lock is held on page {page}.");

            if (exclusive && --held.Exclusive == 0)
            {
                if (held.ByteHeld)
                {
                    UnlockUpgrade(region, page);
                    if (held.Shared == 0) UnlockByte(ref held, region, page);
                }
                else if (region != JetLockRegion.TableRead || held.Shared == 0)
                {
                    // Shared holders that joined the single range — a child row's check of a parent the transaction
                    // wrote, a long-value read of a page it was writing — made no lock call, and none is made for them
                    // now: ACE lets the range go in one call and takes no byte (measured).
                    UnlockRange(ref held, region, page);
                }
                // else: a table's design lock with readers of the connection that joined it. ACE keeps the whole range
                // and lets it go when the last of them closes (measured), taking no byte of its own.
            }
            else if (!exclusive && --held.Shared == 0 && held.Exclusive == 0)
            {
                if (held.ByteHeld) UnlockByte(ref held, region, page);
                else if (held.RangeHeld) UnlockRange(ref held, region, page);
            }

            if (held is { Shared: 0, Exclusive: 0 }) _held.Remove((region, page));
        }
    }

    private bool? TryHoldShared(ref Holders held, JetLockRegion region, int page)
    {
        // Covered by what the connection holds of the window: its byte, or its exclusive range. Shared holders left
        // with neither, once the range they joined was let go, cover nothing.
        if (held.ByteHeld || held.RangeHeld)
        {
            held.Shared++;
            return false;
        }
        if (!_lockFile.TryLock(JetLockLayout.SharedByte(region, page, User), 1)) return null;
        held.Shared++;
        held.ByteHeld = true;
        return true;
    }

    private bool? TryHoldExclusive(ref Holders held, JetLockRegion region, int page)
    {
        if (held.Exclusive > 0)
        {
            held.Exclusive++;
            return false;
        }

        if (held.RangeHeld)
        {
            // The range is still held for readers that outlived the last exclusive holder: this one joins it, as
            // Windows refuses the same handle an overlapping range.
            held.Exclusive = 1;
            return false;
        }

        if (!held.ByteHeld)
        {
            (long offset, long length) = JetLockLayout.ExclusiveRange(region, page, User);
            if (!_lockFile.TryLock(offset, length)) return null;
            held.Exclusive = 1;
            held.RangeHeld = true;
            return true;
        }

        // The connection holds its shared byte: ACE's upgrade, the other users' bytes on top of it — those above its
        // own first, then those below.
        var (above, below) = JetLockLayout.UpgradeRanges(region, page, User);
        if (!_lockFile.TryLock(above.Offset, above.Length)) return null;
        if (below is { } low && !_lockFile.TryLock(low.Offset, low.Length))
        {
            _lockFile.Unlock(above.Offset, above.Length);
            return null;
        }
        held.Exclusive = 1;
        return true;
    }

    private void UnlockUpgrade(JetLockRegion region, int page)
    {
        var (above, below) = JetLockLayout.UpgradeRanges(region, page, User);
        _lockFile.Unlock(above.Offset, above.Length);
        if (below is { } low) _lockFile.Unlock(low.Offset, low.Length);
    }

    private void UnlockByte(ref Holders held, JetLockRegion region, int page)
    {
        _lockFile.Unlock(JetLockLayout.SharedByte(region, page, User), 1);
        held.ByteHeld = false;
    }

    private void UnlockRange(ref Holders held, JetLockRegion region, int page)
    {
        (long offset, long length) = JetLockLayout.ExclusiveRange(region, page, User);
        _lockFile.Unlock(offset, length);
        held.RangeHeld = false;
    }

    // How many holders in the connection have a lock, by kind, and what it holds of the operating system's under them:
    // its own shared byte (with shared holders, and under an exclusive lock taken as an upgrade), or the single
    // exclusive range (under an exclusive lock taken as one, and — in the table-read region — under the shared holders
    // that outlast it).
    private struct Holders
    {
        public int Shared;
        public int Exclusive;
        public bool ByteHeld;
        public bool RangeHeld;
    }

#if DEBUG
    /// <summary>How many holders the connection has of each lock it holds, each shape apart: what its ledger checks its own
    /// record against (<see cref="LockLedger.AssertBalanced"/>).</summary>
    internal (HeldLock Lock, int Holders)[] HolderCounts()
    {
        lock (_heldGate)
            return [.. _held.SelectMany(kv => new[]
            {
                (Lock: new HeldLock(kv.Key.Region, kv.Key.Page, Exclusive: false), kv.Value.Shared),
                (Lock: new HeldLock(kv.Key.Region, kv.Key.Page, Exclusive: true), kv.Value.Exclusive),
            }).Where(h => h.Item2 > 0)];
    }
#endif

    /// <summary>Deregisters as ACE does at close (measured): releases its group-5 byte when it bars new connections,
    /// however many times it barred them, then its group-1 byte when it holds one, then its user byte; closes the lock
    /// file — which frees a byte kept of a number it did not take — and deletes it, as every ACE user does whoever
    /// else is connected: the delete goes through only when no other handle is open on the file, since no user shares
    /// it for deleting. Never throws.</summary>
    /// <summary>The closing user's look at the commit slots, made while the database is still open (measured,
    /// locking.md §8.7): the table read, and each slot at <c>00 00</c> tried once (<see cref="AskMidWrite"/>). Nothing
    /// follows from what it finds.</summary>
    public void Closing()
    {
        try { AskMidWrite(_lockFile, _commitTable(), _commitTable, tries: 1); }
        catch (IOException)
        {
            // nothing depends on it
        }
    }

    public void Dispose()
    {
        try
        {
            if (_bars > 0)
            {
                _bars = 0;
                _lockFile.Unlock(JetLockLayout.UserGroupByte(JetLockLayout.ConnectionControlGroup, User), 1);
            }
            if (_rowLocking) _lockFile.Unlock(JetLockLayout.SessionByte(User), 1);
            _lockFile.Unlock(JetLockLayout.UserByte(User), 1);
        }
        catch (IOException)
        {
            // closing the handle below releases whatever is still held
        }
        finally
        {
            _lockFile.Dispose();
        }

        JetLockFile.Delete(_lockFilePath);
    }

    /// <summary>ACE's test of whether anyone else is connected (locking.md §5.5): every other user's group-0 byte, those
    /// below this user's own as one range and those above as another, each tried once, the second only when the first
    /// is granted — user 1 tries bytes 2–255 as one range; user 2 tries user 1's byte, and with it refused tries nothing
    /// more (measured). Granted, both ranges are held, nobody else being connected, until <see cref="UnlockOthers"/>; a
    /// refusal holds nothing and returns false.</summary>
    /// <remarks>ACE holds them across its lock and read of page 1 when it gives pages back, at a statement and at close
    /// (measured), and lets them go before it writes the page.</remarks>
    public bool TryLockOthers()
    {
        long below = JetLockLayout.UserByte(1), above = below + User;
        int belowLength = User - 1, aboveLength = JetLockLayout.MaxUserNumber - User;
        if (belowLength > 0 && !_lockFile.TryLock(below, belowLength)) return false;
        if (aboveLength > 0 && !_lockFile.TryLock(above, aboveLength))
        {
            if (belowLength > 0) _lockFile.Unlock(below, belowLength);
            return false;
        }
        return true;
    }

    /// <summary>Lets go of the other users' group-0 bytes <see cref="TryLockOthers"/> took.</summary>
    public void UnlockOthers()
    {
        if (User > 1) _lockFile.Unlock(JetLockLayout.UserByte(1), User - 1);
        if (User < JetLockLayout.MaxUserNumber)
            _lockFile.Unlock(JetLockLayout.UserByte(User + 1), JetLockLayout.MaxUserNumber - User);
    }
}

/// <summary>Why a shared open on Windows has no lock file to register in, when it is for one of the reasons ACE then
/// opens the database differently (<see cref="JetUserRegistration.Connect"/>; measured, locking.md §2.5).</summary>
internal enum LockFileUnavailable
{
    /// <summary>A lock file was had, or none is used: the open goes on as it is.</summary>
    None,

    /// <summary>Windows denied access to the lock file — it is read-only, or its permissions or its directory's refuse
    /// the user: ACE opens the database read-only, and fails a read-only open with 3050.</summary>
    ReadOnly,

    /// <summary>The lock file is held open by another process that does not share it for reading and writing, or was
    /// deleted between its two opens: ACE opens the database exclusively, and fails a read-only open with
    /// 3050.</summary>
    InUse,
}
