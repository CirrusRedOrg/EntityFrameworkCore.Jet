using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LibRed.EFCore.Tests;

/// <summary>A cast to byte, which EF Core sends as CBYTE, read back through EF Core as the Byte it asked for: on its
/// own, beside a Byte column in a CASE, through an aggregate and in a comparison.</summary>
public class ByteConversionTests
{
    [Fact]
    public void A_cast_to_byte_reads_back_as_a_byte() =>
        WithRows(context =>
            Assert.Equal([7, 200], context.Rows.OrderBy(r => r.Id).Select(r => (byte)r.Number).ToArray()));

    [Fact]
    public void A_choice_between_a_byte_column_and_a_cast_reads_back_as_a_byte() =>
        WithRows(context =>
            Assert.Equal([3, 0], context.Rows.OrderBy(r => r.Id).Select(r => r.Id == 1 ? r.Small : (byte)0).ToArray()));

    [Fact]
    public void An_aggregate_of_a_cast_reads_back_as_a_byte() =>
        WithRows(context =>
        {
            Assert.Equal((byte)200, context.Rows.Max(r => (byte)r.Number));
            Assert.Equal((byte)7, context.Rows.Min(r => (byte)r.Number));
        });

    [Fact]
    public void A_cast_compares_with_a_byte_column() =>
        WithRows(context =>
            Assert.Equal([2], context.Rows.Where(r => (byte)r.Number > r.Small && r.Small > 50).Select(r => r.Id).ToArray()));

    [Fact]
    public void Arithmetic_over_bytes_reads_back_as_the_int_csharp_gives() =>
        WithRows(context =>
        {
            var rows = context.Rows.OrderBy(r => r.Id)
                .Select(r => new { Sum = (byte)r.Number + r.Small, Product = r.Small * r.Small, Quotient = (byte)r.Number / r.Small })
                .ToArray();
            Assert.Equal([10, 300], rows.Select(r => r.Sum));
            Assert.Equal([9, 10000], rows.Select(r => r.Product));
            Assert.Equal([2, 2], rows.Select(r => r.Quotient));
        });

    [Fact]
    public void A_cast_projected_beside_its_column_reads_back_as_bytes() =>
        WithRows(context =>
        {
            var rows = context.Rows.OrderBy(r => r.Id).Select(r => new { r.Small, Cast = (byte)r.Number }).ToArray();
            Assert.Equal([(byte)3, (byte)100], rows.Select(r => r.Small));
            Assert.Equal([(byte)7, (byte)200], rows.Select(r => r.Cast));
        });

    private static void WithRows(Action<ByteContext> test)
    {
        string path = Path.Combine(Path.GetTempPath(), $"libred-byte-{Guid.NewGuid():N}.accdb");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), path);
        try
        {
            var options = new DbContextOptionsBuilder<ByteContext>().UseLibRed(path).Options;
            using var context = new ByteContext(options);
            context.Database.ExecuteSqlRaw("CREATE TABLE ByteRows (Id LONG PRIMARY KEY, Number LONG, Small BYTE)");
            context.Database.ExecuteSqlRaw("INSERT INTO ByteRows (Id, Number, Small) VALUES (1, 7, 3)");
            context.Database.ExecuteSqlRaw("INSERT INTO ByteRows (Id, Number, Small) VALUES (2, 200, 100)");
            test(context);
        }
        finally { File.Delete(path); }
    }

    private sealed class ByteRow
    {
        public int Id { get; set; }
        public int Number { get; set; }
        public byte Small { get; set; }
    }

    private sealed class ByteContext(DbContextOptions<ByteContext> options) : DbContext(options)
    {
        public DbSet<ByteRow> Rows => Set<ByteRow>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<ByteRow>().ToTable("ByteRows");
    }
}
