using System.Buffers.Binary;
using System.Data.OleDb;
using LibRed.Catalog;
using Xunit;

namespace LibRed.Core.Tests;

// LibRed and ACE in one file at once, through the page-0 commit slots (docs/format/locking.md §8.1): each ends its batches
// with its own slot, and LibRed's next statement after ACE's slot moves reads what ACE wrote. The writes strictly take
// turns — LibRed takes no page locks yet, so two writers at once are not safe. One ACE connection per test: ACE is
// unstable under connection churn.
[Collection(AceCollection.Name)]
public class CommitSlotAccessTests
{
    private static readonly Formats.JetFormatBase Format = TestDatabases.FormatOf(TestDatabases.NorthwindAccdb);

    // ACE writes an autocommit statement's pages, and the slot that ends them, about 500 ms after it returns.
    private static readonly TimeSpan AceWrites = TimeSpan.FromSeconds(3);

    [Fact]
    public void LibRed_and_Ace_take_turns_writing_and_each_reads_the_others_commits()
    {
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "libred-commitslot-ace-");
        try
        {
            int libRedBatches = 0, aceInserts = 0;
            int libRedBefore, aceBefore;

            using (JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default))
            {
                Assert.Equal(1, database.Channel.UserNumber);
                database.WriteExclusive(() =>
                {
                    database.CreateTable("LA", [
                        new ColumnSpec("Id", JetDataType.Int32, 4, IsFixedLength: true),
                        new ColumnSpec("Who", JetDataType.Text, 20, IsFixedLength: false),
                    ], primaryKey: ["Id"]);
                    return 0;
                });
                libRedBefore = Slot(path, 1);
                aceBefore = Slot(path, 2);

                using (OleDbConnection ace = AceTestDatabase.Open(path))
                {
                    for (int round = 0; round < 3; round++)
                    {
                        int libRedId = 10 * round + 1, aceId = 10 * round + 2;

                        Insert(database, libRedId, "libred");
                        libRedBatches++;
                        Assert.True(TestDatabases.WaitUntil(TestDatabases.AceSees, () => Count(ace, $"SELECT COUNT(*) FROM LA WHERE Id = {libRedId} AND Who = 'libred'") == 1),
                            $"ACE did not read LibRed's row {libRedId} within {TestDatabases.AceSees.TotalSeconds} s.");

                        int aceSlot = Slot(path, 2);
                        Exec(ace, $"INSERT INTO LA (Id, Who) VALUES ({aceId}, 'ace')");
                        aceInserts++;
                        Assert.True(TestDatabases.WaitUntil(AceWrites, () => Slot(path, 2) != aceSlot),
                            $"ACE's slot did not move within {AceWrites.TotalSeconds} s of its insert.");

                        // At LibRed's poll, as ACE reads LibRed's row at its own above: before it, the page as cached.
                        Assert.Null(database.ReadConsistent(() => WhoOf(database, aceId)));
                        TestDatabases.Poll(database);
                        Assert.Equal("ace", database.ReadConsistent(() => WhoOf(database, aceId)));
                    }
                }

                Assert.Equal(libRedBefore + libRedBatches, Slot(path, 1));
                Assert.Equal(6, database.ReadConsistent(() => database.OpenTable("LA").Rows().Count()));
            }

            byte[] table = Table(path);
            int libRedAfter = Counter(table, 1), aceAfter = Counter(table, 2);
            Assert.NotEqual(0, libRedAfter);
            // And one more as LibRed closes: it hands back the pages its inserts had reserved (page-05 §9.1), a batch
            // like any other.
            Assert.Equal(libRedBefore + libRedBatches + 1, libRedAfter);
            // ACE's own count: one per insert, each landed before LibRed read it, and none at close — it had nothing
            // left to write (measured: 256 -> 259 for three inserts).
            Assert.Equal(aceBefore + aceInserts, aceAfter);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void Ace_opens_and_writes_a_file_LibRed_wrote_its_slot_in()
    {
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "libred-commitslot-ace-");
        try
        {
            int before = Slot(path, 1);
            using (JetDatabase database = JetDatabase.Open(path, JetOpenMode.Default))
            {
                Assert.Equal(1, database.Channel.UserNumber);
                database.WriteExclusive(() =>
                {
                    database.CreateTable("LA", [
                        new ColumnSpec("Id", JetDataType.Int32, 4, IsFixedLength: true),
                        new ColumnSpec("Who", JetDataType.Text, 20, IsFixedLength: false),
                    ], primaryKey: ["Id"]);
                    return 0;
                });
                for (int id = 1; id <= 5; id++) Insert(database, id, "libred");
            }

            int after = Slot(path, 1);
            Assert.NotEqual(0, after);
            Assert.True(after > before, $"LibRed's slot did not move: {before} -> {after}.");

            using OleDbConnection ace = AceTestDatabase.Open(path);
            Assert.Equal(5, Count(ace, "SELECT COUNT(*) FROM LA WHERE Who = 'libred'"));
            Exec(ace, "INSERT INTO LA (Id, Who) VALUES (6, 'ace')");
            Assert.Equal(6, Count(ace, "SELECT COUNT(*) FROM LA"));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A slot at 00 00 whose user is not connected — a user that died inside a multi-page batch — refuses the open, ACE's
    // and LibRed's alike: "Unrecognized database format" (ACE's 3343).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_slot_left_at_00_00_refuses_Aces_open_and_LibReds(bool exclusive)
    {
        string path = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "libred-commitslot-ace-");
        try
        {
            WriteSlot(path, 7, 0x0000);

            // The helper wraps the provider's own exception.
            var ace = Assert.IsType<OleDbException>(
                Assert.Throws<InvalidOperationException>(() => AceTestDatabase.Open(path).Dispose()).InnerException);
            Assert.Equal($"Unrecognized database format '{path}'.", ace.Message);
            var libRed = Assert.Throws<InvalidDataException>(() => JetDatabase.Open(path, exclusive ? JetOpenMode.ShareExclusive : JetOpenMode.Default).Dispose());
            Assert.Equal($"Unrecognized database format '{path}'.", libRed.Message);
        }
        finally
        {
            TemporaryDatabase.Delete(IO.JetLockFile.PathFor(path)!);
            TemporaryDatabase.Delete(path);
        }
    }

    // A number whose slot holds less than a count is passed over by both, and the count after FF FF is 00 01 for both:
    // with slot 1 at FF 00 and slot 2 at FF FF each connects as user 2, and its first batch leaves slot 2 at 00 01.
    [Fact]
    public void Ace_and_LibRed_pass_over_a_number_below_a_count_and_count_on_from_FF_FF_to_00_01()
    {
        string acePath = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "libred-commitslot-ace-");
        string libRedPath = TemporaryDatabase.CopyPath(TestDatabases.NorthwindAccdb, "libred-commitslot-ace-");
        try
        {
            foreach (string path in (string[])[acePath, libRedPath])
            {
                WriteSlot(path, 1, 0x00FF);
                WriteSlot(path, 2, 0xFFFF);
            }

            using (OleDbConnection ace = AceTestDatabase.Open(acePath))
            {
                Exec(ace, "UPDATE Shippers SET Phone = '1' WHERE ShipperID = 1");
                Assert.True(TestDatabases.WaitUntil(AceWrites, () => Slot(acePath, 2) != 0xFFFF), "ACE's slot did not move.");
            }

            using (JetDatabase database = JetDatabase.Open(libRedPath, JetOpenMode.Default))
            {
                Assert.Equal(2, database.Channel.UserNumber);
                database.WriteExclusive(() =>
                {
                    Storage.Table shippers = database.OpenTable("Shippers");
                    (Storage.RowId id, object?[] row) = shippers.Rows().WithIds().First();
                    row[2] = "1";
                    shippers.Update(id, row);
                    return 0;
                });
                TestDatabases.AwaitDeferredWrite(database);   // LibRed's slot moves with its deferred write, as ACE's above
                Assert.Equal(0x0100, Slot(libRedPath, 2));
            }

            Assert.Equal(0x00FF, Slot(acePath, 1));
            Assert.Equal(0x0100, Slot(acePath, 2));
            Assert.Equal(0x00FF, Slot(libRedPath, 1));
        }
        finally
        {
            TemporaryDatabase.Delete(acePath);
            TemporaryDatabase.Delete(libRedPath);
        }
    }

    private static void WriteSlot(string path, int user, ushort value)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        stream.Seek(Format.CommitByteTableOffset + user * Format.CommitByteSlotSize, SeekOrigin.Begin);
        stream.Write([(byte)value, (byte)(value >> 8)]);
    }

    // A statement, as the engine runs one: the exclusive scope, which is where another user's commits are noticed.
    private static void Insert(JetDatabase database, int id, string who) =>
        database.WriteExclusive(() =>
        {
            database.OpenTable("LA").Insert([id, who]);
            return 0;
        });

    private static string? WhoOf(JetDatabase database, int id) =>
        (string?)database.OpenTable("LA").Rows().SingleOrDefault(r => (int)r[0]! == id)?[1];

    private static int Count(OleDbConnection connection, string sql)
    {
        using OleDbCommand command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void Exec(OleDbConnection connection, string sql)
    {
        using OleDbCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static int Counter(byte[] table, int user) =>
        BinaryPrimitives.ReadUInt16LittleEndian(table.AsSpan(user * Format.CommitByteSlotSize));

    private static int Slot(string path, int user) => Counter(Table(path), user);

    private static byte[] Table(string path)
    {
        byte[] table = new byte[Format.CommitByteTableUsers * Format.CommitByteSlotSize];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        stream.Seek(Format.CommitByteTableOffset, SeekOrigin.Begin);
        stream.ReadExactly(table);
        return table;
    }
}
