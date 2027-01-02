using LibRed.IO;
using Xunit;

namespace LibRed.Core.Tests;

public class PageChannelWriteTests
{
    private static string CopyToTemp()
    {
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "libred-write-");
        return path;
    }

    // A Jet/ACE file is a shared-file database, so more than one channel must be able to hold it open at
    // once (EF's test infrastructure keeps a long-lived store connection AND opens per-context connections
    // to the same .accdb). An exclusive open used to throw IOException the moment the second one appeared.
    [Fact]
    public void Multiple_channels_can_open_the_same_file_at_once()
    {
        string path = CopyToTemp();
        try
        {
            using var writer = PageChannel.Open(path, JetOpenMode.Default);
            using var reader = PageChannel.Open(path, JetOpenMode.Read);   // used to throw here (FileShare.None)

            // A committed write from one handle is visible to the other (no stale page cache).
            byte[] page = writer.ReadPage(5).Span.ToArray();
            page[10] ^= 0xFF;
            writer.WritePage(5, page);
            Assert.Equal(page, reader.ReadPage(5).Span.ToArray());
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // An image a transaction has of a page — the one it writes, and the committed one it derives from — is never
    // written into: each write, the allocator's of the global maps included, puts a new image in its place, and a
    // read hands the image out read-only. A statement that leaves the maps as they were relies on it: while the
    // transaction still has the very images it last compared, there is nothing to read or compare again
    // (PageChannel.PublishAheadOfCommit).
    [Fact]
    public void An_image_a_transaction_has_of_a_page_is_replaced_and_never_written_into()
    {
        string path = CopyToTemp();
        try
        {
            using var channel = PageChannel.Open(path, JetOpenMode.Default);
            static byte[] ImageOf(PageBuffer page)
            {
                Assert.True(System.Runtime.InteropServices.MemoryMarshal.TryGetArray(page.Data, out ArraySegment<byte> image));
                return image.Array!;
            }
            int holder = Pages.DatabaseDefinitionPage.ReadMapPointer(
                channel.ReadPage(0).Span, channel.Format.FreePagesMapPointerOffset, channel.Format).Page;
            byte[] committed = ImageOf(channel.ReadPageShared(holder)), committedWas = [.. committed];

            channel.BeginTransaction();
            // The allocator takes pages: the maps' holder page is written in the transaction, and written again.
            channel.Allocator.Allocate();
            byte[] first = ImageOf(channel.ReadPageShared(holder)), firstWas = [.. first];
            Assert.NotSame(committed, first);
            for (int taken = 0; ReferenceEquals(first, ImageOf(channel.ReadPageShared(holder))); taken++)
            {
                Assert.True(taken < 500, "Taking pages never wrote the maps again.");
                channel.Allocator.Allocate();
            }
            Assert.Equal(firstWas, first);
            Assert.Equal(committedWas, committed);

            // And a page written twice.
            byte[] once = channel.ReadPage(5).Span.ToArray(), twice = [.. once];
            once[10] ^= 0xFF;
            twice[11] ^= 0xFF;
            channel.WritePage(5, once);
            byte[] written = ImageOf(channel.ReadPageShared(5));
            channel.WritePage(5, twice);
            Assert.NotSame(written, ImageOf(channel.ReadPageShared(5)));
            Assert.Equal(once, written);

            channel.RollbackTransaction();
            Assert.Equal(firstWas, first);
            Assert.Equal(committedWas, committed);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void Rewriting_a_page_unchanged_is_a_no_op_byte_for_byte()
    {
        string path = CopyToTemp();
        try
        {
            byte[] original;
            using (var channel = PageChannel.Open(path, JetOpenMode.Default))
            {
                var page = channel.ReadPage(5);
                original = page.Span.ToArray();
                channel.WritePage(5, original); // identity write
            }

            using (var channel = PageChannel.Open(path, JetOpenMode.Read))
                Assert.Equal(original, channel.ReadPage(5).Span.ToArray());
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void Written_bytes_survive_a_reopen()
    {
        string path = CopyToTemp();
        try
        {
            using (var channel = PageChannel.Open(path, JetOpenMode.Default))
            {
                var buffer = channel.ReadPage(5).Span.ToArray();
                buffer[100] = 0xAB;
                buffer[101] = 0xCD;
                channel.WritePage(5, buffer);
            }

            using (var channel = PageChannel.Open(path, JetOpenMode.Read))
            {
                var reread = channel.ReadPage(5).Span;
                Assert.Equal(0xAB, reread[100]);
                Assert.Equal(0xCD, reread[101]);
            }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void AllocatePage_grows_the_file_by_one_zeroed_page()
    {
        string path = CopyToTemp();
        try
        {
            int allocated;
            int countBefore;
            using (var channel = PageChannel.Open(path, JetOpenMode.Default))
            {
                countBefore = channel.PageCount;
                allocated = channel.Allocator.Append();
                Assert.Equal(countBefore, allocated);
                Assert.Equal(countBefore + 1, channel.PageCount);
            }

            using (var channel = PageChannel.Open(path, JetOpenMode.Read))
            {
                Assert.Equal(countBefore + 1, channel.PageCount);
                Assert.All(channel.ReadPage(allocated).Span.ToArray(), b => Assert.Equal(0, b));
            }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void Read_only_channel_refuses_writes()
    {
        string path = CopyToTemp();
        try
        {
            using var channel = PageChannel.Open(path, JetOpenMode.Read);
            Assert.Throws<InvalidOperationException>(() => channel.WritePage(5, new byte[channel.PageSize]));
        }
        finally { TemporaryDatabase.Delete(path); }
    }
}