using System.Data.OleDb;
using System.Globalization;
using System.Runtime.InteropServices;
using Xunit;

namespace LibRed.Engine.Tests;

/// <summary>
/// A <c>#…#</c> date literal reads as ACE reads it, or is refused where ACE refuses it: the order in which the numbers
/// are tried, the two-digit window a year below 100 takes however it is written, month names, separators, and times —
/// under several thread locales, none of which changes ACE's reading (docs/functions.md, "Date literals").
/// </summary>
[Collection(AceCollection.Name)]
public class DateLiteralAccessTests
{
#pragma warning disable SYSLIB1054 // the test project does not allow the unsafe code LibraryImport generates
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadLocale(uint locale);

    [DllImport("kernel32.dll")]
    private static extern uint GetThreadLocale();
#pragma warning restore SYSLIB1054

    private static readonly string[] Literals =
    [
        // A year below 100, however many digits: the window.
        "1/1/0", "1/1/00", "1/1/9", "1/1/09", "1/1/009", "1/1/0009", "1/1/29", "1/1/0029", "1/1/30", "1/1/0030",
        "1/1/49", "1/1/0049", "1/1/50", "1/1/0050", "1/1/99", "1/1/0099", "1/1/100", "1/1/0100", "1/1/999", "1/1/1000",
        "1/1/9999", "1/1/10000", "100/1/13",
        // Three numbers: month/day/year, year/month/day, day/month/year.
        "12/1/2020", "1/12/2020", "13/1/2020", "1/13/2020", "13/13/2020", "31/12/2020", "12/31/2020", "29/2/2021", "2/29/2021",
        "29/2/2020", "2/29/2020", "32/1/2020", "1/32/2020", "0/1/2020", "1/0/2020", "2020/1/13", "2020/13/1", "2020-01-13",
        "2020-13-01", "2020/12/1", "20/1/13", "99/1/13", "32/1/13", "13/1/20", "01/02/03", "1/2/3", "3/2/1", "31/2/1", "31/1/2",
        "2/31/1", "001/13/2020", "1/013/2020", "1/13/02020",
        // Two numbers: month/day, day/month, month/year, year/month.
        "1/13", "13/1", "12/1", "1/2020", "2020/1", "13/2020", "2020/13", "1/99", "99/1", "1/32", "32/1", "1/50", "50/1", "0/13",
        "13/0", "2020",
        // Separators.
        "1-13-2020", "13-1-2020", "1.13.2020", "13.1.2020", "1 13 2020", "12-1-2020", "1/13-2020", "1-13/2020", "1/13/2020 ",
        " 1/13/2020", "Jan  13   2020", "1//13/2020", "-1/13/2020", "1/13/2020-",
        // Month names.
        "13-Jan-2020", "Jan-13-2020", "Jan 13 2020", "January 13, 2020", "13 January 2020", "2020 Jan 13", "13-Janu-2020",
        "Jan 2020", "Jan 13 20", "20 Jan 13", "13 Jan 20", "Jan 32 2020", "Jan 13", "13 Jan", "2020 Jan", "Ja 13 2020",
        "Janux 13 2020", "Sept 13 2020", "Sep 13 2020", "Mar 13 2020", "March 13 2020", "13 Jan, 2020", "Jan/13/2020",
        "13/Jan/2020", "2020-Jan-13", "Jan 13 2020 Feb", "jan 13 2020", "JAN 13 2020", "sEpTeMbEr 13 2020", "Jan 50", "Jan 32",
        "50 Jan", "Jan 0", "0 Jan", "Jan 13 0", "Monday 1/13/2020",
        // Times.
        "13:45", "13:45:30", "1:45 PM", "1:45PM", "1:45 AM", "12:00 AM", "12:00 PM", "1:45:30 PM", "13:45 PM", "0:00", "24:00",
        "25:00", "13:45:60", "13:60", "13:45:30.5", "1:2", "1:2:3", "1:2:3:4", "1/2/3/4", "0:30 PM", "0:30 AM", "13 PM",
        "13:00 AM", "12 PM", "12 AM", "1 PM", "1:45 P", "1:45 A", "1:45 pm", "1:45 p.m.", "1:45 PM 2 PM",
        "1/13/2020 1:02:03 PM", "13/1/2020 13:45", "1/1/0009 10:00", "13:45 1/13/2020", "1/13/2020 1:45 PM", "1/13/2020 1 PM",
        "1/13/2020 13", "Jan 13 2020 13:45", "13:45:30 Jan 13 2020", "1:45PM 1/13/2020", "1/13 13:45", "13:45 Jan 13",
        "1/13/2020 1/14/2020", "1/13/2020 AM",
    ];

    [Theory]
    [InlineData(0u)]        // the process's own, en-AU on the machine measured
    [InlineData(0x0409u)]   // en-US
    [InlineData(0x0407u)]   // de-DE
    [InlineData(0x0411u)]   // ja-JP
    public void A_date_literal_reads_as_ace_reads_it(uint locale)
    {
        string path = TemporaryDatabase.CreatePath("datelit-");
        JetDatabase.Create(path);
        uint before = GetThreadLocale();
        try
        {
            using (OleDbConnection setup = AceTestDatabase.Open(path))
                foreach (string sql in new[] { "CREATE TABLE One (X LONG)", "INSERT INTO One VALUES (1)" })
                {
                    using OleDbCommand command = setup.CreateCommand();
                    command.CommandText = sql;
                    command.ExecuteNonQuery();
                }
            if (locale != 0) Assert.True(SetThreadLocale(locale));

            var differences = new List<string>();
            using OleDbConnection connection = AceTestDatabase.Open(path);
            using var database = JetDatabase.Open(path, readOnly: true);
            var engine = new QueryEngine(database);
            foreach (string literal in Literals)
            {
                string sql = $"SELECT #{literal}# FROM One";
                string ace, libred;
                try
                {
                    using OleDbCommand command = connection.CreateCommand();
                    command.CommandText = sql;
                    ace = Describe(command.ExecuteScalar());
                }
                catch (OleDbException) { ace = "refused"; }
                try { libred = Describe(engine.ExecuteQuery(sql).Rows.First()[0]); }
                catch (LibRed.Sql.Parsing.SqlParseException) { libred = "refused"; }
                if (ace != libred) differences.Add($"#{literal}#: ACE {ace}, LibRed {libred}");
            }
            Assert.True(differences.Count == 0, $"thread locale 0x{GetThreadLocale():X4}:\n" + string.Join("\n", differences));
        }
        finally
        {
            if (locale != 0) SetThreadLocale(before);
            TemporaryDatabase.Delete(path);
        }
    }

    private static string Describe(object? value) =>
        value is DateTime d ? d.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : $"{value} ({value?.GetType().Name})";
}
