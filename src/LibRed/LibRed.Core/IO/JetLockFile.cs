using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace LibRed.IO;

/// <summary>
/// A handle on a Jet/ACE lock file (<c>.laccdb</c>/<c>.ldb</c>) and the operating-system byte-range locks taken
/// through it — the primitive Jet's locking is built on. The offsets come from <see cref="JetLockLayout"/>.
/// </summary>
/// <remarks>
/// <para>Windows only for now: anything else throws <see cref="PlatformNotSupportedException"/>. Every lock is an
/// exclusive, fail-immediately <c>LockFileEx</c> lock, which is the only kind Access takes, so these conflict with
/// Access's own. Jet's "shared" and "exclusive" are different byte ranges (see <see cref="JetLockLayout"/>), not
/// different lock modes. <c>LockFileEx</c> is called directly rather than through <c>FileStream.Lock</c> so that a
/// conflict comes back as a result and is not an <see cref="IOException"/> to be told apart from a real failure by its
/// error code.</para>
/// <para>Windows semantics this relies on: an exclusive lock conflicts with any other lock on overlapping bytes —
/// including one taken through another handle in the same process. A range past end-of-file can be locked. Locks
/// belong to the handle; closing it releases whatever it still holds, though Windows does not promise to do so
/// immediately.</para>
/// <para>Deliberately minimal: no waiting, no retry, no record of what is held. Registering as a user through it is
/// <see cref="JetUserRegistration"/>'s job.</para>
/// </remarks>
internal sealed class JetLockFile : IDisposable
{
    /// <summary>The lock file's extension beside a database in an ACE format.</summary>
    public const string AceExtension = ".laccdb";

    /// <summary>The lock file's extension beside a database or workgroup file in a Jet format.</summary>
    public const string JetExtension = ".ldb";

    private readonly SafeFileHandle _handle;

    private JetLockFile(SafeFileHandle handle) => _handle = handle;

    /// <summary>The lock file ACE uses for <paramref name="databasePath"/>: the same name with its last extension
    /// replaced — or one added, when it has none — by the format's (measured, <c>docs/format/locking.md</c> §1):
    /// <see cref="AceExtension"/> for a file in an ACE format and <see cref="JetExtension"/> for one in a Jet format,
    /// whatever the database's own extension is (<c>c.dat</c> in an ACE format: <c>c.laccdb</c>). With
    /// <paramref name="ace"/> null — the format not known, as when ACE cannot open the database and looks in the lock
    /// file to say who has it — it goes by the name: <see cref="AceExtension"/> for <c>.accdb</c>, <c>.accde</c>,
    /// <c>.accdr</c> and <c>.accdt</c>, in any case, and <see cref="JetExtension"/> for every other name.</summary>
    public static string PathFor(string databasePath, bool? ace = null) =>
        Path.ChangeExtension(databasePath, ace ?? HasAceExtension(databasePath, StringComparison.OrdinalIgnoreCase) ? AceExtension : JetExtension);

    /// <summary>Whether <paramref name="databasePath"/> has one of the extensions ACE takes for an ACE database's
    /// before it has read the file: <c>.accdb</c>, <c>.accde</c>, <c>.accdr</c>, <c>.accdt</c>.</summary>
    public static bool HasAceExtension(string databasePath, StringComparison comparison)
    {
        string extension = Path.GetExtension(databasePath);
        return extension.Equals(".accdb", comparison) || extension.Equals(".accde", comparison)
            || extension.Equals(".accdr", comparison) || extension.Equals(".accdt", comparison);
    }

    /// <summary>Opens the lock file at <paramref name="path"/> for locking and for writing a user record, as ACE
    /// opens it: read/write, shared for read and write. Not shared for delete, also as ACE: a user that closes and
    /// finds nobody else connected deletes the file, and a handle another user still has open on it is what makes
    /// that delete fail rather than pull the file out from under them. With <paramref name="createIfMissing"/> it is
    /// opened as every ACE connection opens it (measured): open-or-create, that handle closed at once, then opened as
    /// it stands — so a file another user deletes between the two is not found.</summary>
    /// <param name="path">The lock file.</param>
    /// <param name="createIfMissing">Create the file when it does not exist; otherwise a missing file throws
    /// <see cref="FileNotFoundException"/>.</param>
    public static JetLockFile Open(string path, bool createIfMissing)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Jet lock-file locking is only implemented on Windows.");

        if (!createIfMissing)
            return new JetLockFile(File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, FileOptions.RandomAccess));
        lock (OpenOrDelete)
        {
            File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite, FileOptions.RandomAccess).Dispose();
            return new JetLockFile(File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, FileOptions.RandomAccess));
        }
    }

    // A connecting user's two opens of the lock file and a closing user's delete of it, one at a time in the process,
    // as ACE's are: its connections of one process, opening and closing on three threads at once, never found the file
    // gone between the two opens, over 545 deletes among 1618 opens (measured). Between processes nothing keeps them
    // apart, in ACE either: the file gone at the second open is one of the ways it cannot be had (locking.md §2.5).
    private static readonly Lock OpenOrDelete = new();

    /// <summary>Deletes the lock file at <paramref name="path"/> as a user that has closed its handle on it does —
    /// every ACE user, whoever else is connected (measured): any other handle open on the file refuses the delete,
    /// since no user shares it for deleting, and that is not an error.</summary>
    public static void Delete(string path)
    {
        lock (OpenOrDelete)
        {
            try { File.Delete(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* another user has it open */ }
        }
    }

    /// <summary>Writes <paramref name="bytes"/> at <paramref name="offset"/> of the lock file — a user's record
    /// (<see cref="JetLockLayout.UserRecord"/>), the only content the file has.</summary>
    public void Write(long offset, ReadOnlySpan<byte> bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ObjectDisposedException.ThrowIf(_handle.IsClosed, this);
        RandomAccess.Write(_handle, bytes, offset);
    }

    /// <summary>Reads the lock file's bytes at <paramref name="offset"/> into <paramref name="bytes"/> — a user's
    /// record as it stands — and returns how many the file had there.</summary>
    public int Read(long offset, Span<byte> bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ObjectDisposedException.ThrowIf(_handle.IsClosed, this);
        return RandomAccess.Read(_handle, bytes, offset);
    }

    /// <summary>The lock file's length in bytes: <see cref="JetLockLayout.UserRecordSize"/> for each user number
    /// that has a record in it.</summary>
    public long Length
    {
        get
        {
            ObjectDisposedException.ThrowIf(_handle.IsClosed, this);
            return RandomAccess.GetLength(_handle);
        }
    }

    /// <summary>Tries to lock <paramref name="length"/> bytes at <paramref name="offset"/> exclusively, without
    /// waiting.</summary>
    /// <returns>True when the lock was taken; false when another lock on those bytes conflicts with it.</returns>
    /// <exception cref="IOException">The operating system refused the lock for any other reason.</exception>
    public bool TryLock(long offset, long length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        ObjectDisposedException.ThrowIf(_handle.IsClosed, this);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Jet lock-file locking is only implemented on Windows.");

        NativeOverlapped overlapped = At(offset);
        if (NativeMethods.LockFileEx(_handle, LockfileFailImmediately | LockfileExclusiveLock, 0, Low(length), High(length), ref overlapped))
            return true;

        int error = Marshal.GetLastPInvokeError();
        if (error == ErrorLockViolation)
            return false;
        throw Failure(error, "lock", offset, length);
    }

    /// <summary>Releases a lock this handle took with exactly <paramref name="offset"/> and
    /// <paramref name="length"/>.</summary>
    /// <exception cref="IOException">No such lock is held through this handle, or the release failed.</exception>
    public void Unlock(long offset, long length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        ObjectDisposedException.ThrowIf(_handle.IsClosed, this);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Jet lock-file locking is only implemented on Windows.");

        NativeOverlapped overlapped = At(offset);
        if (!NativeMethods.UnlockFileEx(_handle, 0, Low(length), High(length), ref overlapped))
            throw Failure(Marshal.GetLastPInvokeError(), "unlock", offset, length);
    }

    /// <summary>Closes the handle, which releases every lock still held through it.</summary>
    public void Dispose() => _handle.Dispose();

    private const uint LockfileFailImmediately = 0x1;
    private const uint LockfileExclusiveLock = 0x2;
    private const int ErrorLockViolation = 33;

    // A synchronous handle ignores the overlapped structure's event; only its offset fields are read.
    [SupportedOSPlatform("windows")]
    private static NativeOverlapped At(long offset) => new() { OffsetLow = (int)Low(offset), OffsetHigh = (int)High(offset) };

    private static uint Low(long value) => (uint)value;

    private static uint High(long value) => (uint)(value >> 32);

    private static IOException Failure(int error, string verb, long offset, long length) =>
        new($"Could not {verb} {length} byte(s) at 0x{offset:X} of the lock file: {Marshal.GetPInvokeErrorMessage(error)} (Win32 error {error})");

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [SupportedOSPlatform("windows")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool LockFileEx(
            SafeFileHandle file, uint flags, uint reserved, uint lengthLow, uint lengthHigh, ref NativeOverlapped overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [SupportedOSPlatform("windows")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UnlockFileEx(
            SafeFileHandle file, uint reserved, uint lengthLow, uint lengthHigh, ref NativeOverlapped overlapped);
    }
}
