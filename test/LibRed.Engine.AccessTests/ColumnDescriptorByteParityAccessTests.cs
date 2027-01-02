using System.Data.OleDb;
using Xunit;

namespace LibRed.Engine.Tests;

// The whole 25-byte column descriptor LibRed writes must equal the one ACE writes for the same DDL.
//
// ColumnStorageParityAccessTests compares three fields; this compares all 25, which is where the rest of
// the divergences were hiding. Nothing checked them before: the byte-diff probe the spec cites for this
// (AceModifyByteDiffProbe) is gone from the tree, and it covered ALTER rather than CREATE.
//
// It found two, both of them beliefs rather than oversights:
//
//   0x09, the repeated column id, on EVERY column of every type. TableDefinition wrote zero, with a comment
//   saying real files store zero there - read off the system tables, where they do. Every genuine user
//   table in every fixture carries the id, and so does everything that creates one: ACE's SQL DDL, DAO's
//   object model, and DAO-executed SQL. Compaction preserves whatever is there, so it is set at creation.
//
//   0x0B for DATETIME2 only, where ACE writes the LANGID's low byte rather than the database's own collation.
//
// One byte is compared against Access rather than ACE's SQL DDL: a DATETIME2's 0x0C is its fractional precision,
// which Access's table designer writes as 7 and ACE's DDL as 0 (verified on an Access-made file). ACE's UPDATE stores
// in that precision, so a 0 there makes ACE drop every fraction it updates; LibRed writes Access's 7.
//
// A descriptor is small and rigid, so compare it whole rather than field by field: anything that shifts
// shows up here rather than in a file Access silently dislikes.
[Collection(AceCollection.Name)]
public class ColumnDescriptorByteParityAccessTests(ITestOutputHelper output) : TempDatabaseTest
{
    public static TheoryData<string> Types =>
    [
        "BIT", "BYTE", "SMALLINT", "INTEGER", "COUNTER", "REAL", "FLOAT", "CURRENCY", "DATETIME",
        "GUID", "DECIMAL(18,4)", "CHAR(50)", "VARCHAR(50)", "TEXT(50)",
        "BINARY(50)", "VARBINARY(50)", "BIGBINARY(50)", "BIGBINARY", "LONGTEXT", "LONGBINARY",
        "BIGINT",       // ACE 16+
        "DATETIME2",    // ACE 17+
    ];

    [Theory]
    [MemberData(nameof(Types))]
    public void Descriptor_bytes_match_ace(string declaration)
    {
        string sql = $"CREATE TABLE W (Id LONG, V {declaration})";

        byte[]? ace = Descriptor(Copy("desc-ace-"), path =>
        {
            using OleDbConnection connection = AceTestDatabase.Open(path);
            using OleDbCommand command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        });

        // BIGINT needs ACE 16 and DATETIME2 needs ACE 17; older matrix legs say nothing about the mapping.
        Assert.SkipWhen(ace is null, $"This ACE build does not accept {declaration}");

        byte[]? libred = Descriptor(Copy("desc-libred-"), path =>
        {
            using var database = JetDatabase.Open(path, JetOpenMode.Default);
            new QueryEngine(database).ExecuteNonQuery(sql);
        });
        Assert.NotNull(libred);

        if (declaration == "DATETIME2") ace![AccessDateTime2Precision] = 7;
        output.WriteLine($"{declaration}: {Convert.ToHexString(ace!)}");
        Assert.Equal(Convert.ToHexString(ace!), Convert.ToHexString(libred!));
    }

    /// <summary>A DATETIME2 descriptor's fractional precision, where Access writes 7 and ACE's SQL DDL 0.</summary>
    internal const int AccessDateTime2Precision = 0x0C;

    private static string Copy(string prefix) => TemporaryDatabase.CopyPath(
        Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), prefix);

    /// <summary>The descriptor bytes for column "V" of table W, as read from its definition.</summary>
    private static byte[]? Descriptor(string path, Action<string> create)
    {
        try { create(path); }
        catch { return null; }

        using var database = JetDatabase.Open(path, JetOpenMode.Read);
        return database.Catalog.FindTable("W")?.Columns.Single(c => c.Name == "V").RawDescriptor;
    }
}