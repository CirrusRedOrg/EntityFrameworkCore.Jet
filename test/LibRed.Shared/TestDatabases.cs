using Xunit;

namespace LibRed.Core.Tests;

/// <summary>Paths to the real database files copied alongside the test assembly, and what reads and writes them
/// directly.</summary>
internal static class TestDatabases
{
    /// <summary>The path to a checked-in fixture by file name — every <c>Data\*.accdb</c> is copied
    /// alongside the test assembly. Use this for the sort-order fixtures, one per Access "New database sort
    /// order" entry, rather than adding a property each.</summary>
    public static string Data(string fileName) =>
        Path.Combine(AppContext.BaseDirectory, "Data", fileName);

    /// <summary>The format of the database at <paramref name="path"/>, read from its own page 0 as an open
    /// reads it — never assumed from what the fixture is believed to be.</summary>
    public static Formats.JetFormatBase FormatOf(string path)
    {
        // Shared for writing too: a test may ask while its own connection still holds the file open.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Formats.JetFormatBase.Detect(stream);
    }

    // Raw page I/O on a closed file, for a test that stands in for another writer — planting released pages, moving or
    // breaking page 0's map pointers. A writable channel cannot do it: its close merges the released map and checks
    // those very pointers, undoing or refusing the state being planted.

    /// <summary>Page <paramref name="page"/> of the file at <paramref name="path"/>, straight off disk.</summary>
    public static byte[] ReadPage(string path, int page)
    {
        int pageSize = FormatOf(path).PageSize;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var bytes = new byte[pageSize];
        stream.Position = (long)page * pageSize;
        stream.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>Overwrites page <paramref name="page"/> of the file at <paramref name="path"/>.</summary>
    public static void WritePage(string path, int page, byte[] bytes)
    {
        int pageSize = FormatOf(path).PageSize;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        stream.Position = (long)page * pageSize;
        stream.Write(bytes);
    }

    /// <summary>Adds <paramref name="bytes"/> as a new page at the end of the file at <paramref name="path"/>.</summary>
    public static void AppendPage(string path, byte[] bytes)
    {
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write);
        stream.Write(bytes);
    }

    /// <summary>How long after a statement on its own its deferred write may still be on its way: ACE's goes out 503 to
    /// 530 ms after the statement (measured, locking.md §8.2), and twice the longest is the bound.</summary>
    public static readonly TimeSpan DeferredWriteBound = TimeSpan.FromMilliseconds(2 * 530);

    // A deferred write goes out on a timer, whose callback runs on the thread pool — as do the suite's tests, a
    // collection each, and one waiting out ACE's lock retries keeps its thread. The pool adds a thread a second or so
    // once all are busy, which would make the timer late by the suite's load and not by the engine: it starts with
    // threads to spare, so that a wait a test times is the engine's.
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void KeepTimersPrompt()
    {
        ThreadPool.GetMinThreads(out int workers, out int completionPorts);
        ThreadPool.SetMinThreads(Math.Max(workers, 16 * Environment.ProcessorCount), completionPorts);
    }

    /// <summary>Whether, as another user of the database at <paramref name="path"/> finds it, nobody holds a lock on
    /// any of its pages but those in <paramref name="heldByTheTest"/> — pages the test itself holds as another user,
    /// which it would only find held by itself. A connection's statement on its own holds the pages it wrote, and the
    /// locks it leaves to go with them, until its deferred write has gone out (locking.md §8.2): free, the write is in
    /// the file. A database with no lock file has no user holding anything.</summary>
    public static bool NoPageIsLocked(string path, params int[] heldByTheTest)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(IO.JetLockFile.PathFor(path, FormatOf(path).IsAccdb))) return true;
        using IO.JetLockFile observer = IO.JetLockFile.Open(IO.JetLockFile.PathFor(path, FormatOf(path).IsAccdb), createIfMissing: false);
        // The whole of the page-lock region in one range, or in the ranges between the windows of the test's own pages.
        long from = IO.JetLockLayout.PageWindow(IO.JetLockRegion.WriteRead, 0);
        long end = IO.JetLockLayout.PageWindow(IO.JetLockRegion.WriteRead, IO.JetLockLayout.MaxPage) + IO.JetLockLayout.PageWindowSize;
        foreach (int page in heldByTheTest.Distinct().Order())
        {
            long window = IO.JetLockLayout.PageWindow(IO.JetLockRegion.WriteRead, page);
            if (window > from && !IsFree(observer, from, window - from)) return false;
            from = window + IO.JetLockLayout.PageWindowSize;
        }
        return from >= end || IsFree(observer, from, end - from);
    }

    /// <summary>Asserts that, as this is called, nothing <paramref name="writer"/>'s connection has committed waits to
    /// be written, as anyone else finds it: the file holds every page as that connection reads it — a page that waits
    /// is one it reads from what waits, and the file has not — and, where page locks are taken, none is held
    /// (<see cref="NoPageIsLocked"/>). Not for an exclusive holder, whose file nobody else can read.</summary>
    /// <remarks>It is the state now, and says nothing of what wrote it: a deferred write goes out by itself about
    /// 500 ms after its statement, so after a statement meant to write what waited — the connection's next statement,
    /// a recordset's open — this holds whether that statement wrote it or the wait ran out first, and which of the two
    /// did cannot be seen from outside afterwards. A caller asserts by it the effect: the file has what the connection
    /// committed, for another connection or user to read. Off Windows a shared connection is no Jet user: its commits
    /// never wait and no page lock exists, and the comparison with the file is the whole of the assertion.</remarks>
    public static void AssertNothingWaits(JetDatabase writer)
    {
        string path = writer.Channel.Path;
        Assert.True(NoPageIsLocked(path), "A page is still locked.");
        Formats.JetFormatBase format = FormatOf(path);
        byte[] file;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            file = new byte[stream.Length];
            stream.ReadExactly(file);
        }
        Assert.Equal(file.Length / format.PageSize, writer.Channel.PageCount);
        for (int page = 0; page < file.Length / format.PageSize; page++)
        {
            // Page 0 up to the commit slots, which each user writes for itself.
            int length = page == 0 ? format.CommitByteTableOffset : format.PageSize;
            Assert.True(writer.Channel.ReadPage(page).Span[..length].SequenceEqual(file.AsSpan(page * format.PageSize, length)),
                $"Page {page} is not in the file as the connection reads it.");
        }
    }

    private static bool IsFree(IO.JetLockFile observer, long offset, long length)
    {
        if (!observer.TryLock(offset, length)) return false;
        observer.Unlock(offset, length);
        return true;
    }

    /// <summary>Waits, looking as another user of the database at <paramref name="path"/> does
    /// (<see cref="NoPageIsLocked"/>), until the deferred write of a connection's last statement on its own has gone
    /// out — its pages' locks let go — and returns how long that took from now: nothing when nothing was held.
    /// Fails when a page is still held <see cref="DeferredWriteBound"/> from now.</summary>
    public static TimeSpan AwaitDeferredWrite(string path, params int[] heldByTheTest) =>
        AwaitFree(() => NoPageIsLocked(path, heldByTheTest), "A page");

    /// <summary>As <see cref="AwaitDeferredWrite(string, int[])"/>, of one page: for a connection that holds other
    /// pages meanwhile — inside a transaction, whose early write lets go of the pages it carries and of no other
    /// (locking.md §8.2).</summary>
    public static TimeSpan AwaitPageFree(string path, int page)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(IO.JetLockFile.PathFor(path, FormatOf(path).IsAccdb))) return TimeSpan.Zero;
        using IO.JetLockFile observer = IO.JetLockFile.Open(IO.JetLockFile.PathFor(path, FormatOf(path).IsAccdb), createIfMissing: false);
        long window = IO.JetLockLayout.PageWindow(IO.JetLockRegion.WriteRead, page);
        return AwaitFree(() => IsFree(observer, window, IO.JetLockLayout.PageWindowSize), $"Page {page}");
    }

    private static TimeSpan AwaitFree(Func<bool> free, string what)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        if (free()) return TimeSpan.Zero;
        while (true)
        {
            Thread.Sleep(5);
            TimeSpan waited = clock.Elapsed;
            if (free()) return waited;
            Assert.True(waited < DeferredWriteBound,
                $"{what} is still locked {waited.TotalMilliseconds:F0} ms on: the deferred write goes out about 500 ms after its statement.");
        }
    }

    /// <summary>Has <paramref name="database"/>'s connection read the commit slots now, as its poll does every
    /// <c>PageTimeout</c> and as DAO's <c>DBEngine.Idle dbRefreshCache</c> has an ACE connection do at once (measured,
    /// locking.md §9.1): a Jet user reads another connection's commits from then. Nothing for a connection that is no
    /// Jet user, which shares its page cache with the others.</summary>
    public static void Poll(JetDatabase database) => database.Channel.Poll();

    /// <summary>Waits until <paramref name="seen"/> says a connection has read another user's commit, which it does
    /// once its poll has found that user's slot moved — every <c>PageTimeout</c> from its open, as ACE's is
    /// (measured, locking.md §9.1) — and asserts that it comes within one period.</summary>
    public static void AwaitPoll(Func<bool> seen) =>
        Assert.True(WaitUntil(IO.JetEngineSettings.PageTimeout + TimeSpan.FromSeconds(1), seen),
            "The connection did not read another user's commit within one poll.");

    /// <summary>How long a test gives ACE, or LibRed, to read another user's commit: its refresh of another user's
    /// pages comes every <c>PageTimeout</c> (5 s by default), and this leaves two seconds over.</summary>
    public static readonly TimeSpan AceSees = IO.JetEngineSettings.PageTimeout + TimeSpan.FromSeconds(2);

    /// <summary>Asks <paramref name="done"/> until it says true or <paramref name="limit"/> has passed: whether it said
    /// true in time.</summary>
    public static bool WaitUntil(TimeSpan limit, Func<bool> done)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            if (clock.Elapsed > limit) return false;
            Thread.Sleep(50);
        }
        return true;
    }

    /// <inheritdoc cref="AwaitDeferredWrite(string, int[])"/>
    /// <remarks>An exclusive holder's deferred write nobody else can see: the file is open to no one, and it has no
    /// lock file. A test of it watches the holder's own page writes (<c>ILockManager</c>).</remarks>
    public static TimeSpan AwaitDeferredWrite(JetDatabase database, params int[] heldByTheTest)
    {
        Assert.False(database.Channel.IsExclusive, "An exclusive holder's deferred write cannot be seen from outside.");
        return AwaitDeferredWrite(database.Channel.Path, heldByTheTest);
    }

    /// <summary>The commit slot of <paramref name="user"/> (0: an exclusive holder's) as the file at
    /// <paramref name="path"/> has it now: one higher for each batch that user has written.</summary>
    public static int CommitSlot(string path, int user)
    {
        Formats.JetFormatBase format = FormatOf(path);
        return BitConverter.ToUInt16(ReadPage(path, 0), format.CommitByteTableOffset + user * format.CommitByteSlotSize);
    }

    /// <summary>Asserts that <paramref name="after"/> is <paramref name="before"/> byte for byte but for one user's
    /// commit slot (page 0's commit-byte table), whose counter is <paramref name="rise"/> higher — a session's batches
    /// that left every page as it was.</summary>
    public static void AssertUnchangedButOneCommitSlotRisenBy(byte[] before, byte[] after, int rise)
    {
        using var stream = new MemoryStream(before, writable: false);
        Formats.JetFormatBase format = Formats.JetFormatBase.Detect(stream);
        Assert.Equal(before.Length, after.Length);
        int[] differing = [.. Enumerable.Range(0, before.Length).Where(i => before[i] != after[i])];
        Assert.NotEmpty(differing);
        int slot = format.CommitByteTableOffset
            + (differing[0] - format.CommitByteTableOffset) / format.CommitByteSlotSize * format.CommitByteSlotSize;
        Assert.InRange(differing[0], format.CommitByteTableOffset, format.PageSize - 1);
        Assert.All(differing, i => Assert.InRange(i, slot, slot + format.CommitByteSlotSize - 1));
        Assert.Equal(BitConverter.ToUInt16(before, slot) + rise, BitConverter.ToUInt16(after, slot));
    }

    /// <summary>Points page 0's global map pointer at <paramref name="pointerOffset"/> at
    /// <paramref name="page"/>:<paramref name="row"/>, under the header mask.</summary>
    public static void WriteMapPointer(string path, int pointerOffset, int row, int page)
    {
        Formats.JetFormatBase format = FormatOf(path);
        byte[] page0 = ReadPage(path, 0);
        var pointer = new byte[IO.PageBuffer.RecordPointerSize];
        IO.PageBuffer.WriteRecordPointer(pointer, 0, row, page);
        Pages.DatabaseDefinitionPage.WriteMasked(page0, pointerOffset, pointer, format);
        WritePage(path, 0, page0);
    }

    /// <summary>Whether <paramref name="page"/>'s bit is set in the inline usage map at <paramref name="row"/> of a
    /// holder page's bytes.</summary>
    public static bool MapBit(byte[] holder, Formats.JetFormatBase format, int row, int page) =>
        Storage.BitmapBits.Get(InlineMapBits(holder, format, row, page, out int bit), bit);

    /// <summary>Sets or clears <paramref name="page"/>'s bit in the inline usage map at <paramref name="row"/> of a
    /// holder page's bytes.</summary>
    public static void SetMapBit(byte[] holder, Formats.JetFormatBase format, int row, int page, bool set) =>
        Storage.BitmapBits.Set(InlineMapBits(holder, format, row, page, out int bit), bit, set);

    private static Span<byte> InlineMapBits(byte[] holder, Formats.JetFormatBase format, int row, int page, out int bit)
    {
        var parsed = new Pages.DataPage();
        parsed.Read(new IO.PageBuffer(holder, 0), format);
        Pages.DataPage.RowSlot slot = parsed.Rows[row];
        Span<byte> record = holder.AsSpan(slot.Offset, slot.Length);
        Assert.Equal(Formats.UsageMapType.Inline, Storage.UsageMap.RecordType(record));
        bit = page - Storage.UsageMap.StartPage(record, format);
        Span<byte> bits = Storage.UsageMap.InlineBits(record, format);
        Assert.InRange(bit, 0, bits.Length * 8 - 1);
        return bits;
    }

    /// <summary>The global usage map page 0's pointer at <paramref name="pointerOffset"/> names, found as the allocator
    /// finds it, wherever it is: the pointer, the holder page's bytes, and the record's slot on it.</summary>
    public static (int Row, int Page, byte[] Holder, Pages.DataPage.RowSlot Slot) GlobalMap(IO.PageChannel channel, int pointerOffset)
    {
        (int row, int page) = Pages.DatabaseDefinitionPage.ReadMapPointer(channel.ReadPage(0).Span, pointerOffset, channel.Format);
        (IO.PageBuffer holder, _, Pages.DataPage.RowSlot slot) = Storage.UsageMap.ReadRecord(channel, row, page, "Global map pointer");
        return (row, page, holder.Span.ToArray(), slot);
    }

    /// <summary>The page holding the pointer of the row of <paramref name="table"/> whose first column is
    /// <paramref name="id"/>, a row moved out of its page, and the page it was moved to, as the database reads them
    /// (<see cref="Pages.DataPage.ResolveRelocation"/>).</summary>
    public static (int Pointer, int Moved) Relocation(JetDatabase database, string table, int id) => database.ReadConsistent(() =>
    {
        Storage.Table rows = database.OpenTable(table);
        var at = rows.Rows().WithIds()
            .Single(r => Convert.ToInt32(r.Values[0], System.Globalization.CultureInfo.InvariantCulture) == id).Id;
        Assert.True(Pages.DataPage.TryReadRow(database.Channel.ReadPageShared(at.Page), database.Channel.Format, at.Row,
            out Pages.DataPage.RowSlot slot, out ReadOnlySpan<byte> bytes) && slot.HasOverflow, $"Row {id} was not moved out of its page.");
        return (at.Page, Pages.DataPage.ResolveRelocation(database.Channel, rows.Definition.DefinitionPage, slot, bytes).Buffer.PageNumber);
    });

    /// <summary>On the closed file at <paramref name="path"/>, makes the logical index-info block called
    /// <paramref name="relationship"/> in <paramref name="table"/>'s definition a plain index's: its relationship byte
    /// (<see cref="Formats.JetFormatBase.IndexInfoFkTypeOffset"/>) written 0, everything else — the block's name, its
    /// real index, the <c>MSysRelationships</c> rows — left as it is.</summary>
    public static void MakeRelationshipBlockPlain(string path, string table, string relationship)
    {
        int page;
        using (JetDatabase database = JetDatabase.Open(path, JetOpenMode.Read))
            page = database.Catalog.FindTable(table)!.DefinitionPage;
        Formats.JetFormatBase format = FormatOf(path);
        byte[] tdef = ReadPage(path, page);
        Catalog.TableDefinition.Regions regions = Catalog.TableDefinition.Regions.Of(tdef, format);
        int name = regions.IndexNames;
        for (int i = 0; i < regions.LogicalCount; i++)
        {
            (string found, name) = Catalog.TableDefinition.ReadName(new IO.PageBuffer(tdef, page), name, "logical index", format);
            if (found != relationship) continue;
            int type = regions.InfoBlocks + i * format.IndexInfoBlockSize + format.IndexInfoFkTypeOffset;
            Assert.Contains((Formats.ForeignKeyType)tdef[type], new[] { Formats.ForeignKeyType.Outgoing, Formats.ForeignKeyType.OutgoingNoIndex });
            tdef[type] = (byte)Formats.ForeignKeyType.None;
            WritePage(path, page, tdef);
            return;
        }
        Assert.Fail($"'{table}' has no logical index called '{relationship}'.");
    }

    /// <summary>Asserts that no page belongs to two owners and that no owned page is free in the global free map —
    /// the invariant a page allocator breaks when it hands one page out twice. The owners are read through Core's
    /// own map readers, as DROP TABLE reads them: every table's definition pages, its data map, each real index's
    /// map (its root where it has none) and each long-value column's owned map.</summary>
    public static void AssertPageOwnership(JetDatabase database)
    {
        var owners = new Dictionary<int, string>();
        void Claim(int page, string owner)
        {
            if (!owners.TryAdd(page, owner))
                Assert.Fail($"Page {page} belongs to both {owners[page]} and {owner}.");
        }

        IO.PageChannel? channel = null;
        foreach (Catalog.TableDefinition table in database.Catalog.Tables)
        {
            channel = database.OpenTable(table.Name).Channel;
            var maps = new Storage.UsageMap(channel, table);
            Claim(table.DefinitionPage, $"[{table.Name}] definition");
            foreach (int page in Catalog.TableDefinition.ReadChain(channel, table.DefinitionPage).ContinuationPages)
                Claim(page, $"[{table.Name}] definition");
            foreach (int page in maps.DataPages()) Claim(page, $"[{table.Name}] data");
            foreach (Catalog.IndexDef index in table.RealIndexes)
            {
                if (index.UsageMap.Page == 0) Claim(index.RootPage, $"[{table.Name}] index {index.Name}");
                else
                    foreach (int page in maps.PagesInMap(index.UsageMap.Row, index.UsageMap.Page))
                        Claim(page, $"[{table.Name}] index {index.Name}");
            }
            foreach ((int columnId, (int Row, int Page) map) in table.LongValueOwnedMaps)
                foreach (int page in maps.PagesInMap(map.Row, map.Page))
                    Claim(page, $"[{table.Name}] long values of column {columnId}");
        }

        if (channel is null) return;
        (_, _, byte[] holder, Pages.DataPage.RowSlot slot) = GlobalMap(channel, channel.Format.FreePagesMapPointerOffset);
        foreach (int page in Storage.UsageMap.PagesInRecord(channel, holder.AsSpan(slot.Offset, slot.Length), null, "The global free map"))
            if (owners.TryGetValue(page, out string? owner))
                Assert.Fail($"Page {page} belongs to {owner} but is free in the global free map.");
    }

    /// <summary>An Access 2007 (ACE 12 / ACCDB) Northwind sample.</summary>
    public static string NorthwindAccdb { get; } =
        Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb");

    /// <summary>A 200-column ACCDB whose table definition spans multiple TDEF pages.</summary>
    public static string WideTableAccdb { get; } =
        Path.Combine(AppContext.BaseDirectory, "Data", "WideTable.accdb");

    /// <summary>An ACCDB with Decimal/Numeric columns and known values.</summary>
    public static string DecimalsAccdb { get; } =
        Path.Combine(AppContext.BaseDirectory, "Data", "Decimals.accdb");

    /// <summary>An <b>ACE 17</b> (version byte <c>0x06</c>, Access 2019+) ACCDB using BIGINT and DATETIME2.
    /// The name predates the distinction and is misleading: <c>Version16_2016</c> is <c>0x05</c>, and only
    /// DATETIME2 needs <c>0x06</c>. An ACE 2016 install — which is what CI has — cannot open this file at
    /// all, so use it only for tests that are genuinely about the 0x06 format, and guard those with
    /// <see cref="Tests.Shared.AceTestDatabase.SupportsColumnType"/>. For anything else, create a database at
    /// the lowest version the case needs.</summary>
    public static string Ace16TypesAccdb { get; } =
        Path.Combine(AppContext.BaseDirectory, "Data", "Ace16Types.accdb");

    /// <summary>EF Core's BuiltInDataTypes database — broad coverage of every mapped column type.</summary>
    public static string BuiltInDataTypesAccdb { get; } =
        Path.Combine(AppContext.BaseDirectory, "Data", "BuiltInDataTypes.accdb");

    /// <summary>EF Core's EverythingIsBytes database — every entity has a byte[] primary key (3/4/5/8/16-byte
    /// values), for byte-faithful binary index-key checks.</summary>
    public static string EverythingIsBytesAccdb { get; } =
        Path.Combine(AppContext.BaseDirectory, "Data", "EverythingIsBytes.accdb");

    /// <summary>An Access-authored ACCDB using the Spanish Traditional sort order, where "ch" and "ll" are
    /// single letters sorting after "c" and "l".</summary>
    public static string SpanishTraditionalAccdb { get; } =
        Path.Combine(AppContext.BaseDirectory, "Data", "SpanishTraditional.accdb");

    /// <summary>An Access-authored ACCDB using the Spanish Modern sort order, which sorts "ch" and "ll" as
    /// the plain letter pairs. Differs from <see cref="SpanishTraditionalAccdb"/> in that alone.</summary>
    public static string SpanishModernAccdb { get; } =
        Path.Combine(AppContext.BaseDirectory, "Data", "SpanishModern.accdb");

    /// <summary>A password-encrypted ACCDB (Office Agile encryption; the password is "Test").</summary>
    public static string EncryptedAccdb { get; } =
        Path.Combine(AppContext.BaseDirectory, "Data", "EncryptedTest.accdb");

    /// <summary>The password for <see cref="EncryptedAccdb"/>.</summary>
    public const string EncryptedPassword = "Test";
}