using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace JetLockScenario;

/// <summary>
///     Records, inside this process, the file API calls the ACE modules make: the import-table slots of every
///     module that is not Windows', .NET's or this tool's own are pointed at the hooks below, which call the real
///     function, note what was asked and what came back, and return the real result and last-error unchanged.
/// </summary>
/// <remarks>
///     The rows are written as a Process Monitor CSV export is (same columns, operation names and <c>Detail</c>
///     wording), so <c>tools/JetLockTrace</c> decodes the file as it decodes a capture. Rows are kept in memory
///     and written by <see cref="Flush" />, never from inside a hook, so a hook costs ACE no file I/O.
/// </remarks>
internal static unsafe class AceCallTrace
{
    /// <summary>One recorded call, as a Process Monitor row has it.</summary>
    internal readonly record struct Row(
        long Time, long Elapsed, int Tid, string Operation, string Path, string Result, string Detail);

    private readonly record struct Patched(nint Slot, nint Original);

    private static readonly Lock Gate = new();
    private static readonly Dictionary<nint, string?> Handles = [];
    private static readonly HashSet<nint> SeenModules = [];
    private static readonly List<Patched> PatchedSlots = [];
    private static readonly string ProcessName = Path.GetFileName(Environment.ProcessPath ?? "jetlockscenario.exe");
    private static readonly string Pid = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
    private static List<Row> _rows = [];
    private static StreamWriter? _writer;
    private static StreamWriter? _hookReport;
    private static Dictionary<string, nint>? _hooks;
    private static Dictionary<string, nint>? _systemHooks;
    private static nint _ntReadFile, _ntWriteFile, _ntLockFile, _ntUnlockFile, _ntCreateFile, _ntClose;
    private static string _traceFile = "";

    /// <summary>Whether a trace file is open.</summary>
    public static bool Active => _writer is not null;

    /// <summary>Creates the trace file (and <c>&lt;file&gt;.hooks.txt</c>, the list of imports found and hooked).</summary>
    public static void Start(string traceFile)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            throw new PlatformNotSupportedException("The trace's filters are x64 code: it runs in an x64 process only.");
        }

        _writer?.Dispose();
        _hookReport?.Dispose();
        _traceFile = Path.GetFullPath(traceFile);
        if (_watched is null)
        {
            _watched = (nint*)Kernel32.VirtualAlloc(null, 8192, 0x3000 /* MEM_COMMIT | MEM_RESERVE */, 0x40 /* PAGE_EXECUTE_READWRITE */);
            new Span<nint>(_watched, WatchedSlots).Fill(1);
            _filterCode = (byte*)_watched + 1024;
        }

        _writer = new StreamWriter(
            new FileStream(traceFile, FileMode.Create, FileAccess.Write, FileShare.Read), new UTF8Encoding(false));
        _writer.WriteLine("\"Time of Day\",\"Process Name\",\"PID\",\"TID\",\"Operation\",\"Path\",\"Result\",\"Detail\",\"Duration\"");
        _writer.Flush();
        _hookReport = new StreamWriter(traceFile + ".hooks.txt", append: false);

        _hooks = new Dictionary<string, nint>(StringComparer.Ordinal)
        {
            ["CreateFileW"] = (nint)(delegate* unmanaged[Stdcall]<char*, uint, uint, void*, uint, uint, nint, nint>)&CreateFileWHook,
            ["CreateFileA"] = (nint)(delegate* unmanaged[Stdcall]<byte*, uint, uint, void*, uint, uint, nint, nint>)&CreateFileAHook,
            ["SetFilePointer"] = (nint)(delegate* unmanaged[Stdcall]<nint, int, int*, uint, uint>)&SetFilePointerHook,
            ["SetFilePointerEx"] = (nint)(delegate* unmanaged[Stdcall]<nint, long, long*, uint, int>)&SetFilePointerExHook,
            ["SetEndOfFile"] = (nint)(delegate* unmanaged[Stdcall]<nint, int>)&SetEndOfFileHook,
            ["FlushFileBuffers"] = (nint)(delegate* unmanaged[Stdcall]<nint, int>)&FlushFileBuffersHook,
            ["GetFileSize"] = (nint)(delegate* unmanaged[Stdcall]<nint, uint*, uint>)&GetFileSizeHook,
            ["GetFileSizeEx"] = (nint)(delegate* unmanaged[Stdcall]<nint, long*, int>)&GetFileSizeExHook,
            ["DeleteFileW"] = (nint)(delegate* unmanaged[Stdcall]<char*, int>)&DeleteFileWHook,
            ["DeleteFileA"] = (nint)(delegate* unmanaged[Stdcall]<byte*, int>)&DeleteFileAHook,
        };
        if (ComputerName is not null)
        {
            _hooks["GetComputerNameA"] = (nint)(delegate* unmanaged[Stdcall]<byte*, uint*, int>)&GetComputerNameAHook;
        }

        nint read = (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, nint, IoStatus*, byte*, uint, long*, uint*, int>)&NtReadFileHook;
        nint write = (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, nint, IoStatus*, byte*, uint, long*, uint*, int>)&NtWriteFileHook;
        nint lockRange = (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, nint, IoStatus*, long*, long*, uint, byte, byte, int>)&NtLockFileHook;
        nint unlockRange = (nint)(delegate* unmanaged[Stdcall]<nint, IoStatus*, long*, long*, uint, int>)&NtUnlockFileHook;
        nint create = (nint)(delegate* unmanaged[Stdcall]<nint*, uint, ObjectAttributes*, IoStatus*, long*, uint, uint, uint, uint, void*, uint, int>)&NtCreateFileHook;
        nint close = (nint)(delegate* unmanaged[Stdcall]<nint, int>)&NtCloseHook;
        _systemHooks = new Dictionary<string, nint>(StringComparer.Ordinal)
        {
            ["NtCreateFile"] = create, ["ZwCreateFile"] = create,
            ["NtClose"] = close, ["ZwClose"] = close,
            ["NtReadFile"] = read, ["ZwReadFile"] = read,
            ["NtWriteFile"] = write, ["ZwWriteFile"] = write,
            ["NtLockFile"] = lockRange, ["ZwLockFile"] = lockRange,
            ["NtUnlockFile"] = unlockRange, ["ZwUnlockFile"] = unlockRange,
        };
    }

    /// <summary>
    ///     When set, only the opens of files whose path contains this text are recorded by the system-call hooks
    ///     (<see cref="WatchOpensOfThisThread" />), and with them the calls on those files.
    /// </summary>
    public static string? Only { get; set; }

    /// <summary>
    ///     The bytes ACE is given as the computer name (<c>GetComputerNameA</c>) in place of the machine's, when set
    ///     before <see cref="Start" />: the one call whose answer the tracer changes, to measure what ACE writes into
    ///     its lock-file record for a name this machine does not have.
    /// </summary>
    public static byte[]? ComputerName { get; set; }

    /// <summary>
    ///     When set to <c>n</c> above zero, the tracer deletes the lock file right after ACE's <c>n</c>th close of a
    ///     handle on it: what another user's close does between ACE's open-or-create of the lock file and its open.
    /// </summary>
    public static int DeleteAfterCloses { get; set; }

    /// <summary>
    ///     Called, inside the hook, right after each unlock ACE makes, with the range's offset: another user's lock
    ///     landing between two of ACE's calls (the scenario's <c>on-unlock</c>).
    /// </summary>
    public static Action<long>? AfterUnlock { get; set; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int GetComputerNameAHook(byte* buffer, uint* size)
    {
        byte[] name = ComputerName!;
        uint room = *size;
        lock (Gate)
        {
            _rows.Add(new Row(Now(), 0, (int)Kernel32.GetCurrentThreadId(), "GetComputerNameA", "", "SUCCESS",
                $"Buffer: {room}, Given: {Convert.ToHexString(name)}"));
        }

        if (room <= name.Length)
        {
            // As Windows answers a buffer too small: the size needed, the terminator included.
            *size = (uint)name.Length + 1;
            Marshal.SetLastSystemError(111 /* ERROR_BUFFER_OVERFLOW */);
            return 0;
        }

        name.CopyTo(new Span<byte>(buffer, name.Length));
        buffer[name.Length] = 0;
        *size = (uint)name.Length;
        return 1;
    }

    /// <summary>
    ///     Hooks the imports of every module loaded since the last call, and returns the names of the modules in
    ///     which at least one import was hooked this time.
    /// </summary>
    public static List<string> HookLoadedModules()
    {
        List<string> hooked = [];
        if (_hooks is null)
        {
            return hooked;
        }

        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        using Process self = Process.GetCurrentProcess();
        foreach (ProcessModule module in self.Modules)
        {
            string path = module.FileName;
            if (!SeenModules.Add(module.BaseAddress))
            {
                continue;
            }

            // Reads, writes, byte-range locks and closes are recorded where every caller in the process passes: the
            // system calls the two Windows modules that implement the file API make. ACE's reach them through its
            // imports, and .NET's own (LibRed's page I/O, its LockFileEx) through no import table at all.
            string file = Path.GetFileName(path);
            bool system = file.Equals("kernel32.dll", StringComparison.OrdinalIgnoreCase)
                || file.Equals("kernelbase.dll", StringComparison.OrdinalIgnoreCase);
            if (!system
                && (path.StartsWith(windows, StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase)
                    || path.Contains(@"\dotnet\", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            _hookReport!.WriteLine(path);
            int count = HookModule((byte*)module.BaseAddress, system ? _systemHooks! : _hooks);
            if (count > 0)
            {
                hooked.Add($"{Path.GetFileName(path)} ({count})");
            }
        }

        _hookReport!.Flush();
        return hooked;
    }

    private static int HookModule(byte* image, Dictionary<string, nint> hooks)
    {
        byte* nt = image + *(int*)(image + 0x3C);
        byte* optional = nt + 24;
        bool pe32Plus = *(ushort*)optional == 0x20B;
        uint* directories = (uint*)(optional + (pe32Plus ? 112 : 96));
        int count = 0;

        // Directory 1: the import table. 20-byte descriptors: name table at +0, DLL name at +12, address table at +16.
        if (directories[2] != 0)
        {
            for (byte* d = image + directories[2]; *(uint*)(d + 12) != 0; d += 20)
            {
                uint names = *(uint*)d;
                if (names != 0)
                {
                    count += HookThunks(image, hooks, new string((sbyte*)(image + *(uint*)(d + 12))), names, *(uint*)(d + 16), "");
                }
            }
        }

        // Directory 13: the delay-load table. 32-byte descriptors, RVA-based when attribute bit 0 is set: DLL name
        // at +4, address table at +12, name table at +16. A slot hooked before its first call never reaches the
        // delay-load helper; the hook calls the real function itself.
        if (directories[26] != 0)
        {
            for (byte* d = image + directories[26]; *(uint*)(d + 4) != 0; d += 32)
            {
                if ((*(uint*)d & 1) != 0 && *(uint*)(d + 16) != 0)
                {
                    count += HookThunks(
                        image, hooks, new string((sbyte*)(image + *(uint*)(d + 4))), *(uint*)(d + 16), *(uint*)(d + 12), " (delay)");
                }
            }
        }

        return count;
    }

    private static int HookThunks(byte* image, Dictionary<string, nint> hooks, string dll, uint nameTable, uint addressTable, string note)
    {
        int count = 0;
        nint* name = (nint*)(image + nameTable);
        nint* slot = (nint*)(image + addressTable);
        for (; *name != 0; name++, slot++)
        {
            if (*name < 0)
            {
                continue; // by ordinal
            }

            string function = new((sbyte*)(image + *name + 2));
            bool hook = hooks.TryGetValue(function, out nint target);
            _hookReport!.WriteLine($"    {dll}!{function}{note}{(hook ? "  [HOOKED]" : "")}");
            if (!hook || *slot == target || Filters.ContainsValue(*slot))
            {
                continue;
            }

            if (hooks == _systemHooks)
            {
                // A system-call hook calls the function its slot named — there is no other way to it — and is
                // reached through a filter.
                switch (function[2..])
                {
                    case "ReadFile": _ntReadFile = *slot; break;
                    case "WriteFile": _ntWriteFile = *slot; break;
                    case "LockFile": _ntLockFile = *slot; break;
                    case "UnlockFile": _ntUnlockFile = *slot; break;
                    case "CreateFile": _ntCreateFile = *slot; break;
                    case "Close": _ntClose = *slot; break;
                }

                target = Filter(target, *slot, byThread: function.EndsWith("CreateFile", StringComparison.Ordinal));
            }

            if (Kernel32.VirtualProtect(slot, (nuint)sizeof(nint), 0x04 /* PAGE_READWRITE */, out uint old))
            {
                PatchedSlots.Add(new Patched((nint)slot, *slot));
                *slot = target;
                Kernel32.VirtualProtect(slot, (nuint)sizeof(nint), old, out _);
                count++;
            }
        }

        return count;
    }

    /// <summary>Puts every hooked import back, so nothing calls into managed code while the process ends.</summary>
    public static void Unhook()
    {
        foreach (Patched p in PatchedSlots)
        {
            if (Kernel32.VirtualProtect((void*)p.Slot, (nuint)sizeof(nint), 0x04, out uint old))
            {
                *(nint*)p.Slot = p.Original;
                Kernel32.VirtualProtect((void*)p.Slot, (nuint)sizeof(nint), old, out _);
            }
        }

        PatchedSlots.Clear();
        SeenModules.Clear();
    }

    /// <summary>Adds a scenario marker row: what a ProcMon capture shows for the marker's probe of a missing file.</summary>
    public static void Marker(string path)
    {
        if (Active)
        {
            Add(Now(), Stopwatch.GetTimestamp(), "CreateFile", path, "NAME NOT FOUND", "Marker");
        }
    }

    /// <summary>Writes the rows recorded so far to the trace file, and returns them.</summary>
    public static IReadOnlyList<Row> Flush()
    {
        if (_writer is null)
        {
            return [];
        }

        List<Row> rows;
        lock (Gate)
        {
            rows = _rows;
            _rows = [];
        }

        StringBuilder sb = new();
        foreach (Row r in rows)
        {
            sb.Clear();
            sb.Append('"').Append(DateTime.FromFileTime(r.Time).ToString("HH:mm:ss.fffffff", CultureInfo.InvariantCulture));
            sb.Append("\",\"").Append(ProcessName).Append("\",\"").Append(Pid).Append("\",\"").Append(r.Tid);
            sb.Append("\",\"").Append(r.Operation).Append("\",\"").Append(r.Path.Replace("\"", "\"\""));
            sb.Append("\",\"").Append(r.Result).Append("\",\"").Append(r.Detail.Replace("\"", "\"\""));
            sb.Append("\",\"").Append(Stopwatch.GetElapsedTime(0, r.Elapsed).TotalSeconds.ToString("F7", CultureInfo.InvariantCulture));
            sb.Append('"');
            _writer.WriteLine(sb);
        }

        _writer.Flush();
        return rows;
    }

    /// <summary>Merges trace files into one, in time order (the time of day; a run across midnight is not handled).</summary>
    public static void Merge(string output, IEnumerable<string> inputs)
    {
        string? header = null;
        List<string> rows = [];
        foreach (string input in inputs)
        {
            string[] lines = File.ReadAllLines(input);
            if (lines.Length > 0)
            {
                header ??= lines[0];
                rows.AddRange(lines.AsSpan(1));
            }
        }

        // The first field is the quoted time, fixed width, so the lines order as their times do. Stable, so one
        // process's rows keep their order.
        IEnumerable<string> ordered = rows.Order(Comparer<string>.Create(
            (a, b) => string.CompareOrdinal(a, 0, b, 0, 18)));
        File.WriteAllLines(output, header is null ? [] : ordered.Prepend(header), new UTF8Encoding(false));
    }

    // -----------------------------------------------------------------------------------------------------------

    private static long Now()
    {
        Kernel32.GetSystemTimePreciseAsFileTime(out long time);
        return time;
    }

    private static void Add(long time, long started, string operation, string path, string result, string detail)
    {
        Row row = new(
            time, Stopwatch.GetTimestamp() - started, (int)Kernel32.GetCurrentThreadId(), operation, path, result, detail);
        lock (Gate)
        {
            _rows.Add(row);
        }
    }

    /// <summary>The path of a handle whose open was recorded and whose close has not been, or null.</summary>
    /// <remarks>No handle is asked of Windows what it is: a question about a pipe another thread is reading waits
    /// for that read.</remarks>
    private static string? PathOf(nint handle)
    {
        lock (Gate)
        {
            return Handles.GetValueOrDefault(handle);
        }
    }

    private static string Clean(string path)
        => path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + path[8..]
            : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..]
            : path;

    private static string FullPath(string name)
    {
        try
        {
            return Path.GetFullPath(Clean(name));
        }
        catch (Exception)
        {
            return name;
        }
    }

    private static string Outcome(bool ok, int error)
        => ok
            ? "SUCCESS"
            : error switch
            {
                2 => "NAME NOT FOUND",
                3 => "PATH NOT FOUND",
                5 => "ACCESS DENIED",
                32 => "SHARING VIOLATION",
                33 => "NOT GRANTED", // ERROR_LOCK_VIOLATION: ProcMon's wording for a refused byte-range lock
                38 => "END OF FILE",
                80 => "NAME COLLISION",
                158 => "RANGE NOT LOCKED",
                997 => "PENDING",
                _ => $"ERROR {error}",
            };

    private static string N(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private static string Hex(byte* data, uint length)
    {
        if (data is null || length == 0)
        {
            return "";
        }

        int count = (int)Math.Min(length, 32);
        return ", Data: " + Convert.ToHexString(new ReadOnlySpan<byte>(data, count)) + (length > 32 ? "..." : "");
    }

    private static long Position(nint handle)
        => Kernel32.SetFilePointerEx(handle, 0, out long position, 1 /* FILE_CURRENT */) ? position : -1;

    private static long Wide(uint low, uint high) => ((long)high << 32) | low;

    // ---- the hooks: call the real function, record, hand back its result and last-error ---------------------

    private static nint Created(long time, long started, string name, uint access, uint share, uint disposition, uint flags, nint handle, int error)
    {
        try
        {
            string path = FullPath(name);
            bool ok = handle != -1;
            if (ok)
            {
                Watch(handle, path);
            }

            string dispositionName = disposition switch
            {
                1 => "Create", 2 => "OverwriteIf", 3 => "Open", 4 => "OpenIf", 5 => "Overwrite", _ => disposition.ToString(CultureInfo.InvariantCulture),
            };
            Add(time, started, "CreateFile", path, Outcome(ok, error),
                $"Desired Access: 0x{access:X8}, Disposition: {dispositionName}, Flags: 0x{flags:X8}, ShareMode: {ShareName(share)}"
                + (ok ? $", Handle: 0x{handle:X}" : ""));
        }
        catch (Exception)
        {
            // A hook never lets its own failure reach ACE.
        }

        Marshal.SetLastSystemError(error);
        return handle;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint CreateFileWHook(char* name, uint access, uint share, void* security, uint disposition, uint flags, nint template)
    {
        long time = Now(), started = Stopwatch.GetTimestamp();
        nint handle = Kernel32.CreateFileW(name, access, share, security, disposition, flags, template);
        return Created(time, started, new string(name), access, share, disposition, flags, handle, Marshal.GetLastPInvokeError());
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint CreateFileAHook(byte* name, uint access, uint share, void* security, uint disposition, uint flags, nint template)
    {
        long time = Now(), started = Stopwatch.GetTimestamp();
        nint handle = Kernel32.CreateFileA(name, access, share, security, disposition, flags, template);
        return Created(time, started, Marshal.PtrToStringAnsi((nint)name) ?? "", access, share, disposition, flags, handle, Marshal.GetLastPInvokeError());
    }

    private static string ShareName(uint share)
        => share == 0
            ? "None"
            : string.Join(", ", new[] { (share & 1) != 0 ? "Read" : null, (share & 2) != 0 ? "Write" : null, (share & 4) != 0 ? "Delete" : null }.Where(s => s is not null));

    // ---- the system-call hooks: the reads, writes, byte-range locks and close of the files whose open was
    // recorded, whoever makes them, and the opens a thread asked to have recorded makes (WatchOpensOfThisThread).
    // Each sits behind a filter of machine code (Filter), so that no other call in the process reaches managed
    // code: a thread that is being torn down still closes handles, and can run none. They leave the thread's
    // last-error as they found it: the caller in Windows sets it from the status once the call is back.

    // What the filters read: the handles whose calls are recorded — 1, which is no handle, where a slot is free —
    // and after them the thread whose opens are. One page, with the filters' code after it.
    private const int WatchedSlots = 64;
    private static nint* _watched;
    private static byte* _filterCode;
    private static readonly Dictionary<nint, nint> Filters = [];

    /// <summary>Records the calls on <paramref name="handle" /> from now on, under <paramref name="path" />.</summary>
    private static void Watch(nint handle, string path)
    {
        lock (Gate)
        {
            Handles[handle] = path;
            for (int i = 0; i < WatchedSlots; i++)
            {
                if (_watched[i] == 1)
                {
                    _watched[i] = handle;
                    return;
                }
            }
        }

        throw new InvalidOperationException($"More than {WatchedSlots} files are open at once.");
    }

    /// <summary>
    ///     Records the opens the calling thread makes, from now until it is called with false: the files of a caller
    ///     that opens them through no import table — .NET code, LibRed. Not to be on while ACE opens a file on the
    ///     thread: its opens are recorded where it makes them, and would be recorded twice.
    /// </summary>
    public static void WatchOpensOfThisThread(bool watch)
        => *(uint*)(_watched + WatchedSlots) = watch ? Kernel32.GetCurrentThreadId() : 0;

    /// <summary>
    ///     The address a system call's import slot is given: code that goes on to <paramref name="hook" /> for a
    ///     call that is recorded — one on a watched handle, or for an open, one by the watched thread — and
    ///     straight to <paramref name="original" /> for any other.
    /// </summary>
    private static nint Filter(nint hook, nint original, bool byThread)
    {
        if (Filters.TryGetValue(hook, out nint known))
        {
            return known;
        }

        byte* start = _filterCode;
        void Emit(params ReadOnlySpan<byte> bytes)
        {
            bytes.CopyTo(new Span<byte>(_filterCode, bytes.Length));
            _filterCode += bytes.Length;
        }

        void EmitAddress(nint address)
        {
            *(nint*)_filterCode = address;
            _filterCode += sizeof(nint);
        }

        if (byThread)
        {
            Emit(0x65, 0x8B, 0x04, 0x25, 0x48, 0x00, 0x00, 0x00); // mov eax, gs:[0x48]   the thread's id
            Emit(0x49, 0xBA);                                     // mov r10, the watched thread's address
            EmitAddress((nint)(_watched + WatchedSlots));
            Emit(0x41, 0x3B, 0x02);                               // cmp eax, [r10]
            Emit(0x74, 0x0C);                                     // je  recorded
        }
        else
        {
            Emit(0x48, 0xB8);                                     // mov rax, the watched handles' address
            EmitAddress((nint)_watched);
            Emit(0x41, 0xBA, WatchedSlots, 0x00, 0x00, 0x00);     // mov r10d, the number of slots
            Emit(0x48, 0x3B, 0x08);                               // next: cmp rcx, [rax]   the handle
            Emit(0x74, 0x15);                                     // je  recorded
            Emit(0x48, 0x83, 0xC0, 0x08);                         // add rax, 8
            Emit(0x41, 0xFF, 0xCA);                               // dec r10d
            Emit(0x75, 0xF2);                                     // jnz next
        }

        Emit(0x48, 0xB8);                                         // mov rax, original
        EmitAddress(original);
        Emit(0xFF, 0xE0);                                         // jmp rax
        Emit(0x48, 0xB8);                                         // recorded: mov rax, hook
        EmitAddress(hook);
        Emit(0xFF, 0xE0);                                         // jmp rax
        return Filters[hook] = (nint)start;
    }

    // IO_STATUS_BLOCK: the status, then how many bytes moved. Windows fills it in.
    [StructLayout(LayoutKind.Sequential)]
    private readonly struct IoStatus
    {
        private readonly nint _status;
        public readonly nuint Information;
    }

    // UNICODE_STRING and OBJECT_ATTRIBUTES, as far as the name of the file being opened.
    [StructLayout(LayoutKind.Sequential)]
    private readonly struct UnicodeString
    {
        public readonly ushort Length;
        private readonly ushort _maximumLength;
        public readonly char* Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct ObjectAttributes
    {
        private readonly uint _length;
        public readonly nint RootDirectory;
        public readonly UnicodeString* ObjectName;
    }

    private static string StatusText(int status)
        => (uint)status switch
        {
            0 => "SUCCESS",
            0x103 => "PENDING",
            0xC0000011 => "END OF FILE",
            0xC0000022 => "ACCESS DENIED",
            0xC0000034 => "NAME NOT FOUND",
            0xC0000035 => "NAME COLLISION",
            0xC000003A => "PATH NOT FOUND",
            0xC0000043 => "SHARING VIOLATION",
            0xC0000054 => "FILE LOCK CONFLICT",
            0xC0000055 => "NOT GRANTED", // STATUS_LOCK_NOT_GRANTED: ProcMon's wording for a refused byte-range lock
            0xC000007E => "RANGE NOT LOCKED",
            _ => $"STATUS 0x{status:X8}",
        };

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int NtCreateFileHook(nint* handle, uint access, ObjectAttributes* attributes, IoStatus* io, long* allocation, uint fileAttributes, uint share, uint disposition, uint options, void* ea, uint eaLength)
    {
        int lastError = Marshal.GetLastSystemError();
        long time = Now(), started = Stopwatch.GetTimestamp();
        int status = ((delegate* unmanaged[Stdcall]<nint*, uint, ObjectAttributes*, IoStatus*, long*, uint, uint, uint, uint, void*, uint, int>)_ntCreateFile)(
            handle, access, attributes, io, allocation, fileAttributes, share, disposition, options, ea, eaLength);
        try
        {
            // A file named in full on a drive (\??\C:\…) — not a pipe, a device, a directory or a name relative to
            // another handle — that is not the trace's own and that Only admits.
            if (attributes is not null && attributes->RootDirectory == 0 && attributes->ObjectName is not null
                && (options & 1 /* FILE_DIRECTORY_FILE */) == 0)
            {
                string name = new(attributes->ObjectName->Buffer, 0, attributes->ObjectName->Length / 2);
                if (name.Length > 6 && name.StartsWith(@"\??\", StringComparison.Ordinal) && name[5] == ':'
                    && !name[4..].StartsWith(_traceFile, StringComparison.OrdinalIgnoreCase)
                    && (Only is null || name.Contains(Only, StringComparison.OrdinalIgnoreCase)))
                {
                    string path = name[4..];
                    if (status == 0)
                    {
                        Watch(*handle, path);
                    }

                    // The system call's own values: its disposition, and its create options where the file API has
                    // flags.
                    string dispositionName = disposition switch
                    {
                        0 => "Supersede", 1 => "Open", 2 => "Create", 3 => "OpenIf", 4 => "Overwrite", 5 => "OverwriteIf", _ => disposition.ToString(CultureInfo.InvariantCulture),
                    };
                    Add(time, started, "CreateFile", path, StatusText(status),
                        $"Desired Access: 0x{access:X8}, Disposition: {dispositionName}, Options: 0x{options:X8}, ShareMode: {ShareName(share)}"
                        + (status == 0 ? $", Handle: 0x{*handle:X}" : ""));
                }
            }
        }
        catch (Exception)
        {
            // A hook never lets its own failure reach its caller.
        }

        Marshal.SetLastSystemError(lastError);
        return status;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int NtCloseHook(nint handle)
    {
        int lastError = Marshal.GetLastSystemError();
        string? path;
        lock (Gate)
        {
            Handles.Remove(handle, out path);
            new Span<nint>(_watched, WatchedSlots).Replace(handle, 1);
        }

        long time = Now(), started = Stopwatch.GetTimestamp();
        int status = ((delegate* unmanaged[Stdcall]<nint, int>)_ntClose)(handle);
        try
        {
            if (path is not null)
            {
                Add(time, started, "CloseFile", path, StatusText(status), $"Handle: 0x{handle:X}");
                if (DeleteAfterCloses > 0 && (path.EndsWith(".laccdb", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".ldb", StringComparison.OrdinalIgnoreCase))
                    && --DeleteAfterCloses == 0)
                {
                    // Another user's close deleting the lock file between ACE's two opens of it.
                    File.Delete(path);
                    Add(Now(), Stopwatch.GetTimestamp(), "(tool) deleted", path, "SUCCESS", "");
                }
            }
        }
        catch (Exception)
        {
        }

        Marshal.SetLastSystemError(lastError);
        return status;
    }

    private static void Transferred(long time, long started, string operation, nint handle, string path, long offset, byte* buffer, uint length, IoStatus* io, int status)
    {
        try
        {
            uint moved = status == 0 && io is not null ? (uint)io->Information : 0;
            Add(time, started, operation, path, StatusText(status),
                $"Offset: {N(offset)}, Length: {N(length)}, Bytes: {N(moved)}{Hex(buffer, moved)}, Handle: 0x{handle:X}");
        }
        catch (Exception)
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int NtReadFileHook(nint handle, nint signal, nint apc, nint context, IoStatus* io, byte* buffer, uint length, long* offset, uint* key)
    {
        int lastError = Marshal.GetLastSystemError();
        string? path = PathOf(handle);
        long at = path is null ? 0 : offset is not null && *offset >= 0 ? *offset : Position(handle);
        long time = Now(), started = Stopwatch.GetTimestamp();
        int status = ((delegate* unmanaged[Stdcall]<nint, nint, nint, nint, IoStatus*, byte*, uint, long*, uint*, int>)_ntReadFile)(
            handle, signal, apc, context, io, buffer, length, offset, key);
        if (path is not null)
        {
            Transferred(time, started, "ReadFile", handle, path, at, buffer, length, io, status);
        }

        Marshal.SetLastSystemError(lastError);
        return status;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int NtWriteFileHook(nint handle, nint signal, nint apc, nint context, IoStatus* io, byte* buffer, uint length, long* offset, uint* key)
    {
        int lastError = Marshal.GetLastSystemError();
        string? path = PathOf(handle);
        long at = path is null ? 0 : offset is not null && *offset >= 0 ? *offset : Position(handle);
        long time = Now(), started = Stopwatch.GetTimestamp();
        int status = ((delegate* unmanaged[Stdcall]<nint, nint, nint, nint, IoStatus*, byte*, uint, long*, uint*, int>)_ntWriteFile)(
            handle, signal, apc, context, io, buffer, length, offset, key);
        if (path is not null)
        {
            Transferred(time, started, "WriteFile", handle, path, at, buffer, length, io, status);
        }

        Marshal.SetLastSystemError(lastError);
        return status;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int NtLockFileHook(nint handle, nint signal, nint apc, nint context, IoStatus* io, long* offset, long* length, uint key, byte failImmediately, byte exclusive)
    {
        int lastError = Marshal.GetLastSystemError();
        long time = Now(), started = Stopwatch.GetTimestamp();
        int status = ((delegate* unmanaged[Stdcall]<nint, nint, nint, nint, IoStatus*, long*, long*, uint, byte, byte, int>)_ntLockFile)(
            handle, signal, apc, context, io, offset, length, key, failImmediately, exclusive);
        try
        {
            if (PathOf(handle) is { } path)
            {
                Add(time, started, "LockFile", path, StatusText(status),
                    $"Exclusive: {exclusive != 0}, Offset: {N(*offset)}, Length: {N(*length)}, Fail Immediately: {failImmediately != 0}, Handle: 0x{handle:X}");
            }
        }
        catch (Exception)
        {
        }

        Marshal.SetLastSystemError(lastError);
        return status;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int NtUnlockFileHook(nint handle, IoStatus* io, long* offset, long* length, uint key)
    {
        int lastError = Marshal.GetLastSystemError();
        long time = Now(), started = Stopwatch.GetTimestamp();
        int status = ((delegate* unmanaged[Stdcall]<nint, IoStatus*, long*, long*, uint, int>)_ntUnlockFile)(handle, io, offset, length, key);
        try
        {
            if (PathOf(handle) is { } path)
            {
                AfterUnlock?.Invoke(*offset);
                Add(time, started, "UnlockFileSingle", path, StatusText(status),
                    $"Offset: {N(*offset)}, Length: {N(*length)}, Handle: 0x{handle:X}");
            }
        }
        catch (Exception)
        {
        }

        Marshal.SetLastSystemError(lastError);
        return status;
    }

    private static int Ranged(long time, long started, string operation, nint handle, string detail, bool ok, int error)
    {
        try
        {
            if (PathOf(handle) is { } path)
            {
                Add(time, started, operation, path, Outcome(ok, error), $"{detail}, Handle: 0x{handle:X}");
            }
        }
        catch (Exception)
        {
        }

        Marshal.SetLastSystemError(error);
        return ok ? 1 : 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint SetFilePointerHook(nint handle, int distanceLow, int* distanceHigh, uint method)
    {
        long distance = distanceHigh is null ? distanceLow : ((long)*distanceHigh << 32) | (uint)distanceLow;
        long time = Now(), started = Stopwatch.GetTimestamp();
        uint low = Kernel32.SetFilePointer(handle, distanceLow, distanceHigh, method);
        int error = Marshal.GetLastPInvokeError();
        bool ok = low != uint.MaxValue || error == 0;
        long position = distanceHigh is null ? low : ((long)*distanceHigh << 32) | low;
        Ranged(time, started, "SetPositionInformationFile", handle,
            $"Method: {method}, Distance: {N(distance)}, Position: {N(ok ? position : -1)}", ok, error);
        return low;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SetFilePointerExHook(nint handle, long distance, long* newPosition, uint method)
    {
        long time = Now(), started = Stopwatch.GetTimestamp();
        bool ok = Kernel32.SetFilePointerEx(handle, distance, out long position, method);
        int error = Marshal.GetLastPInvokeError();
        if (ok && newPosition is not null)
        {
            *newPosition = position;
        }

        return Ranged(time, started, "SetPositionInformationFile", handle,
            $"Method: {method}, Distance: {N(distance)}, Position: {N(ok ? position : -1)}", ok, error);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SetEndOfFileHook(nint handle)
    {
        long position = PathOf(handle) is null ? 0 : Position(handle);
        long time = Now(), started = Stopwatch.GetTimestamp();
        bool ok = Kernel32.SetEndOfFile(handle);
        return Ranged(time, started, "SetEndOfFileInformationFile", handle, $"EndOfFile: {N(position)}", ok, Marshal.GetLastPInvokeError());
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int FlushFileBuffersHook(nint handle)
    {
        long time = Now(), started = Stopwatch.GetTimestamp();
        bool ok = Kernel32.FlushFileBuffers(handle);
        return Ranged(time, started, "FlushBuffersFile", handle, "", ok, Marshal.GetLastPInvokeError());
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint GetFileSizeHook(nint handle, uint* high)
    {
        long time = Now(), started = Stopwatch.GetTimestamp();
        uint low = Kernel32.GetFileSize(handle, high);
        int error = Marshal.GetLastPInvokeError();
        bool ok = low != uint.MaxValue || error == 0;
        Ranged(time, started, "QueryStandardInformationFile", handle,
            $"EndOfFile: {N(Wide(low, high is null ? 0 : *high))}", ok, error);
        return low;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int GetFileSizeExHook(nint handle, long* size)
    {
        long time = Now(), started = Stopwatch.GetTimestamp();
        bool ok = Kernel32.GetFileSizeEx(handle, size);
        return Ranged(time, started, "QueryStandardInformationFile", handle,
            $"EndOfFile: {N(ok && size is not null ? *size : -1)}", ok, Marshal.GetLastPInvokeError());
    }

    private static int Deleted(long time, long started, string name, bool ok, int error)
    {
        try
        {
            Add(time, started, "SetDispositionInformationFile", FullPath(name), Outcome(ok, error), "Delete: True");
        }
        catch (Exception)
        {
        }

        Marshal.SetLastSystemError(error);
        return ok ? 1 : 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DeleteFileWHook(char* name)
    {
        long time = Now(), started = Stopwatch.GetTimestamp();
        bool ok = Kernel32.DeleteFileW(name);
        return Deleted(time, started, new string(name), ok, Marshal.GetLastPInvokeError());
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DeleteFileAHook(byte* name)
    {
        long time = Now(), started = Stopwatch.GetTimestamp();
        bool ok = Kernel32.DeleteFileA(name);
        return Deleted(time, started, Marshal.PtrToStringAnsi((nint)name) ?? "", ok, Marshal.GetLastPInvokeError());
    }

    private static class Kernel32
    {
        private const string Dll = "kernel32.dll";

        [DllImport(Dll, SetLastError = true)]
        public static extern nint CreateFileW(char* name, uint access, uint share, void* security, uint disposition, uint flags, nint template);

        [DllImport(Dll, SetLastError = true)]
        public static extern nint CreateFileA(byte* name, uint access, uint share, void* security, uint disposition, uint flags, nint template);

        [DllImport(Dll, SetLastError = true)]
        public static extern uint SetFilePointer(nint handle, int distanceLow, int* distanceHigh, uint method);

        [DllImport(Dll, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetFilePointerEx(nint handle, long distance, out long position, uint method);

        [DllImport(Dll, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetEndOfFile(nint handle);

        [DllImport(Dll, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool FlushFileBuffers(nint handle);

        [DllImport(Dll, SetLastError = true)]
        public static extern uint GetFileSize(nint handle, uint* high);

        [DllImport(Dll, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetFileSizeEx(nint handle, long* size);

        [DllImport(Dll, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeleteFileW(char* name);

        [DllImport(Dll, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeleteFileA(byte* name);

        [DllImport(Dll)]
        public static extern void* VirtualAlloc(void* address, nuint size, uint type, uint protection);

        [DllImport(Dll)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool VirtualProtect(void* address, nuint size, uint protection, out uint oldProtection);

        [DllImport(Dll)]
        public static extern uint GetCurrentThreadId();

        [DllImport(Dll)]
        public static extern void GetSystemTimePreciseAsFileTime(out long time);
    }
}
