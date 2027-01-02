using System.Data.OleDb;
using LibRed;
using LibRed.Data;
using LibRed.Engine;
using LibRed.Formats;
using Xunit;

namespace LibRed.Engine.Tests;

// The end of the DATETIME2 story: a file LibRed synthesised from nothing, at the format the type needs,
// holding a value LibRed wrote — opened and agreed with by Access's own engine.
//
// Everything up to here proves LibRed self-consistent, which proves little: LibRed reading back what LibRed
// wrote would pass just as happily on an encoding ACE has never seen. This is the direction that counts.
//
// The value is read back through ACE's own Year()/Month()/Day()/Hour()/Minute()/Second() rather than by
// materialising the column, because ACE's OLE DB provider cannot return a Date/Time Extended value correctly —
// it hands back a DBTIMESTAMP with the month one short, and throws outright for January. Those scalar
// functions are computed inside the engine and are right (see docs/format/data-types.md), so they read the
// stored bytes without going through the broken conversion. Asserting on them tests our file, not their bug.
[Collection(AceCollection.Name)]
public class DateTime2CreatedDatabaseAccessTests : TempDatabaseTest
{
    // The upgrade path, end to end and against the real engine. LibRed creates an ACE 12 file, then a DDL
    // statement needing Date/Time Extended raises it to ACE 17 in place — which is what Access does, but doing
    // it ourselves means the file was rewritten by us rather than by them. So the question is not whether
    // LibRed can still read it (it wrote it) but whether ACE will still open it at all.
    /// <summary>ACE 17 / Access 2019+ only — an older engine cannot read the column back at all, so a failure
    /// there would be about the installed driver rather than about the file LibRed wrote.</summary>
    private static void RequireDateTime2() => Assert.SkipUnless(
        AceTestDatabase.SupportsColumnType(
            Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "DATETIME2"),
        AceTestDatabase.UnsupportedColumnTypeReason("DATETIME2"));

    [Fact]
    public void Ace_opens_a_database_libred_upgraded_in_place_and_reads_the_datetime2_it_forced()
    {
        RequireDateTime2();
        var value = new DateTime(2021, 3, 4, 5, 6, 7).AddTicks(1234567);

        string path = TemporaryDatabase.CreatePath("libred-upgrade-ace-");
        File.Delete(path);
        try
        {
            // Created at the DEFAULT format — ACE 12, the one that cannot hold the type.
            LibRedConnection.CreateDatabase($"Data Source={path}");

            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                Assert.Equal(JetVersion.Version12_2007, db.Format.Version);
                var engine = new QueryEngine(db);
                engine.ExecuteNonQuery("CREATE TABLE `E` (`Id` INTEGER PRIMARY KEY, `V` DATETIME2 NULL)");
                Assert.Equal(JetVersion.Version17_2019, db.Format.Version);

                engine.ExecuteNonQuery("INSERT INTO `E` (`Id`, `V`) VALUES (1, @v)",
                    new Dictionary<string, object?> { ["v"] = value });
            }

            using (var reopened = JetDatabase.Open(path))
                Assert.Equal(JetVersion.Version17_2019, reopened.Format.Version);

            using var connection = AceTestDatabase.Open(path);
            using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT Year(V), Month(V), Day(V), Hour(V), Minute(V), Second(V) FROM E WHERE Id = 1";
            using OleDbDataReader reader = command.ExecuteReader();

            Assert.True(reader.Read());
            Assert.Equal(
                [value.Year, value.Month, value.Day, value.Hour, value.Minute, value.Second],
                Enumerable.Range(0, 6).Select(i => Convert.ToInt32(reader.GetValue(i))).ToArray());
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void Ace_reads_a_datetime2_value_libred_wrote_into_a_database_libred_created()
    {
        RequireDateTime2();
        // Sub-second ticks deliberately: an ordinary 8-byte DATETIME could not carry them, so a value that
        // survives to here could only have gone through the 42-byte encoding.
        var value = new DateTime(2021, 3, 4, 5, 6, 7).AddTicks(1234567);

        string path = TemporaryDatabase.CreatePath("libred-dt2-ace-");
        File.Delete(path);   // CreateDatabase synthesises the file and refuses an existing one
        try
        {
            LibRedConnection.CreateDatabase($"Data Source={path}", version: JetVersion.Version17_2019);

            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                var engine = new QueryEngine(db);
                engine.ExecuteNonQuery("CREATE TABLE `E` (`Id` INTEGER PRIMARY KEY, `V` DATETIME2 NULL)");
                engine.ExecuteNonQuery("INSERT INTO `E` (`Id`, `V`) VALUES (1, @v)",
                    new Dictionary<string, object?> { ["v"] = value });
            }

            using var connection = AceTestDatabase.Open(path);
            using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT Year(V), Month(V), Day(V), Hour(V), Minute(V), Second(V) FROM E WHERE Id = 1";
            using OleDbDataReader reader = command.ExecuteReader();

            Assert.True(reader.Read());
            Assert.Equal(
                [value.Year, value.Month, value.Day, value.Hour, value.Minute, value.Second],
                Enumerable.Range(0, 6).Select(i => Convert.ToInt32(reader.GetValue(i))).ToArray());
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // An unindexed = or range over the column against a date runs in ACE and matches by the instant, a precision-0 and a
    // precision-7 field of one instant alike; with an index, = seeks the precision-7 key alone. (ACE fails such a
    // predicate only once the column holds an OLE DB DBTIMESTAMP, data-types.md.)
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_datetime2_column_compared_with_a_date_matches_ace_with_and_without_an_index(bool indexed)
    {
        RequireDateTime2();
        string path = TemporaryDatabase.CreatePath("dt2-compare-");
        JetDatabase.Create(path);
        try
        {
            using (var connection = AceTestDatabase.Open(path))
                foreach (string sql in new[]
                {
                    "CREATE TABLE EKey (Id LONG, K DATETIME2, L DATETIME)",
                    "INSERT INTO EKey VALUES (1, '2021-03-04 05:06:07', #2021-03-04 05:06:07#)",
                    "INSERT INTO EKey VALUES (2, '2021-03-05 05:06:07', #2021-03-05 05:06:07#)",
                    "INSERT INTO EKey (Id) VALUES (3)",
                    "INSERT INTO EKey VALUES (4, '2021-03-04 05:06:07', #2021-03-04 05:06:07#)",
                    "UPDATE EKey SET K = K WHERE Id = 4",   // precision 0, the SQL-DDL column's
                }.Concat(indexed ? ["CREATE INDEX IX_K ON EKey (K)"] : []))
                {
                    using OleDbCommand command = connection.CreateCommand();
                    command.CommandText = sql;
                    command.ExecuteNonQuery();
                }
            string[] queries =
            [
                "SELECT Id FROM EKey WHERE K = #2021-03-04 05:06:07#",
                "SELECT Id FROM EKey WHERE K > #2021-03-04 12:00:00#",
                "SELECT Id FROM EKey WHERE K < #2021-03-05#",
                "SELECT Id FROM EKey WHERE K BETWEEN #2021-03-01# AND #2021-03-31#",
                "SELECT Id FROM EKey WHERE K <> #2021-03-04 05:06:07#",
                "SELECT Id FROM EKey WHERE K = L",
                "SELECT Id FROM EKey WHERE K IS NULL",
                "SELECT Id FROM EKey WHERE Year(K) = 2021",
            ];
            var differences = new List<string>();
            using (var connection = AceTestDatabase.Open(path))
            using (var db = JetDatabase.Open(path, JetOpenMode.Read))
            {
                var engine = new QueryEngine(db);
                foreach (string sql in queries)
                {
                    using OleDbCommand command = connection.CreateCommand();
                    command.CommandText = sql;
                    var ace = new List<int>();
                    using (OleDbDataReader reader = command.ExecuteReader())
                        while (reader.Read()) ace.Add(reader.GetInt32(0));
                    int[] libred = [.. engine.ExecuteQuery(sql).Rows.Select(r => (int)r[0]!).Order()];
                    if (!ace.Order().SequenceEqual(libred))
                        differences.Add($"{sql}: ACE [{string.Join(",", ace.Order())}], LibRed [{string.Join(",", libred)}]");
                }
            }
            Assert.True(differences.Count == 0, string.Join("\n", differences));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // ACE's UPDATE stores a Date/Time Extended value in the column's own fractional precision, descriptor 0x0C
    // (verified: 0 stores whole seconds, 3 three places, 7 all seven; INSERT stores seven whatever it holds). A column
    // LibRed creates carries Access's 7, so ACE's own UPDATE keeps every place — where one made by ACE's SQL DDL,
    // which writes 0, would lose them.
    [Fact]
    public void Ace_keeps_the_fraction_when_it_updates_a_datetime2_column_libred_created()
    {
        RequireDateTime2();
        var updated = new DateTime(2021, 3, 4, 5, 6, 7).AddTicks(7654321);

        string path = TemporaryDatabase.CreatePath("libred-dt2-update-");
        File.Delete(path);
        try
        {
            LibRedConnection.CreateDatabase($"Data Source={path}", version: JetVersion.Version17_2019);
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                var engine = new QueryEngine(db);
                engine.ExecuteNonQuery("CREATE TABLE `E` (`Id` INTEGER PRIMARY KEY, `V` DATETIME2 NULL)");
                engine.ExecuteNonQuery("INSERT INTO `E` (`Id`, `V`) VALUES (1, #2020-01-01#)");
            }

            using (var connection = AceTestDatabase.Open(path))
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE E SET V = '2021-03-04 05:06:07.7654321' WHERE Id = 1";
                Assert.Equal(1, command.ExecuteNonQuery());
            }

            using var reopened = JetDatabase.Open(path);
            Assert.Equal(updated, new QueryEngine(reopened).ExecuteQuery("SELECT V FROM E WHERE Id = 1").Rows.Single()[0]);
        }
        finally { TemporaryDatabase.Delete(path); }
    }
}