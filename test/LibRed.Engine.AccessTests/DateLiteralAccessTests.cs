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
        "1 / 13 / 2020", "1 /13/ 2020", "1/13/2020-13:45", "1/13/2020/13:45", "13:45-1/13/2020", "1/13/2020\t13:45",
        "1/13/2020, 13:45", "1,13,2020", "1, 13, 2020", "1/13,2020", "2020,1,13", ",1/13/2020", "1/13/2020,", "1,,13,2020",
        "13:45, 1/13/2020", "1,13",
        // Month names.
        "13-Jan-2020", "Jan-13-2020", "Jan 13 2020", "January 13, 2020", "13 January 2020", "2020 Jan 13", "13-Janu-2020",
        "Jan 2020", "Jan 13 20", "20 Jan 13", "13 Jan 20", "Jan 32 2020", "Jan 13", "13 Jan", "2020 Jan", "Ja 13 2020",
        "Janux 13 2020", "Sept 13 2020", "Sep 13 2020", "Mar 13 2020", "March 13 2020", "13 Jan, 2020", "Jan/13/2020",
        "Jan 13,2020", "Jan 13 , 2020", "Jan, 13 2020", "Jan,13,2020", "2020, Jan 13", "Jan 13, 2020 13:45", "Monday, Jan 13 2020",
        "13/Jan/2020", "2020-Jan-13", "Jan 13 2020 Feb", "jan 13 2020", "JAN 13 2020", "sEpTeMbEr 13 2020", "Jan 50", "Jan 32",
        "50 Jan", "Jan 0", "0 Jan", "Jan 13 0", "Monday 1/13/2020",
        // Times.
        "13:45", "13:45:30", "1:45 PM", "1:45PM", "1:45 AM", "12:00 AM", "12:00 PM", "1:45:30 PM", "13:45 PM", "0:00", "24:00",
        "25:00", "13:45:60", "13:60", "13:45.5", "13:45.30", "13.45", "13.45.30", "13.45:30", "13.45.30.5", "13:45.30.5","1/13/2020 13:45.5", "13:45.5 PM", "1:45.5 PM", "13:45.", "13:45:30.","13:45:30.12345678", "1:2", "1:2:3", "1:2:3:4", "1/2/3/4", "0:30 PM", "0:30 AM", "13 PM",
        "13:00 AM", "12 PM", "12 AM", "1 PM", "1:45 P", "1:45 A", "1:45 pm", "1:45 p.m.", "1:45 PM 2 PM",
        "1/13/2020 1:02:03 PM", "13/1/2020 13:45", "1/1/0009 10:00", "13:45 1/13/2020", "1/13/2020 1:45 PM", "1/13/2020 1 PM",
        "1/13/2020 13", "Jan 13 2020 13:45", "13:45:30 Jan 13 2020", "1:45PM 1/13/2020", "1/13 13:45", "13:45 Jan 13",
        "1/13/2020 1/14/2020", "1/13/2020 AM",
    ];

    // LibRed's deliberate extension (docs/functions.md, "Date literals"): a fraction of the second, which ACE refuses.
    private static readonly (string Literal, string LibRed)[] Extensions =
    [
        ("13:45:30.5", "1899-12-30 13:45:30.5000000"),
        ("1/13/2020 13:45:30.123", "2020-01-13 13:45:30.1230000"),
        ("1/13/2020 1:45:30.25 PM", "2020-01-13 13:45:30.2500000"),
        ("1/13/2020 13:45:30.1234567", "2020-01-13 13:45:30.1234567"),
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
            using var database = JetDatabase.Open(path, JetOpenMode.Read);
            var engine = new QueryEngine(database);
            // Bare, and in parentheses: a select item cuts a literal at a comma before reading it, parentheses keep it
            // whole (A_comma_cuts_a_date_literal_where_ace_splits_a_list).
            // X is selected too, here and below, because ACE 2016 can crash on a SELECT list that uses no column of its table.
            foreach (string literal in Literals)
            foreach (string sql in new[] { $"SELECT #{literal}#, X FROM One", $"SELECT (#{literal}#), X FROM One" })
            {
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
                if (ace != libred) differences.Add($"{sql}: ACE {ace}, LibRed {libred}");
            }
            foreach ((string literal, string expected) in Extensions)
                CheckExtension(connection, engine, $"SELECT #{literal}# FROM One", expected, differences);
            Assert.True(differences.Count == 0, $"thread locale 0x{GetThreadLocale():X4}:\n" + string.Join("\n", differences));
        }
        finally
        {
            if (locale != 0) SetThreadLocale(before);
            TemporaryDatabase.Delete(path);
        }
    }

    // ACE cuts a select list, ORDER BY, GROUP BY, SET list, VALUES row and FROM clause at every comma outside
    // parentheses before it reads a #…# literal; WHERE, HAVING, PIVOT, a CHECK, an IN list and a function's arguments
    // are not cut. A DDL DEFAULT is refused even in parentheses.
    private static readonly string[] CommaStatements =
    [
        "SELECT #Jan 2, 2003# FROM One",
        "SELECT X, #Jan 2, 2003# FROM One",
        "SELECT #Jan 2,2003# FROM One",
        "SELECT X, (#Jan 2, 2003#) FROM One",
        "SELECT X + #Jan 2, 2003# FROM One",
        "SELECT (X + #Jan 2, 2003#) FROM One",
        "SELECT (1) + #Jan 2, 2003# FROM One",
        "SELECT Year(#Jan 2, 2003#) + #Jan 2, 2003# FROM One",
        "SELECT DISTINCT #Jan 2, 2003# FROM One",
        "SELECT TOP 1 #Jan 2, 2003# FROM One",
        "SELECT X, CStr(#Jan 2, 2003#) FROM One",
        "SELECT X, Format(#Jan 2, 2003#, 'yyyy-mm-dd') FROM One",
        "SELECT IIf(X = 1, #Jan 2, 2003#, #Jan 3, 2003#) FROM One",
        "SELECT X, Year(#Jan 2, 2003#) FROM One",
        "SELECT X FROM One ORDER BY #Jan 2, 2003#",
        "SELECT X FROM One ORDER BY X, #Jan 2, 2003#",
        "SELECT X FROM One ORDER BY Year(#Jan 2, 2003#)",
        "SELECT Count(*) FROM One GROUP BY #Jan 2, 2003#",
        "SELECT Count(*) FROM One GROUP BY (#Jan 2, 2003#)",
        "SELECT Count(*) FROM One GROUP BY X HAVING Max(D) <= #Jan 2, 2003#",
        "SELECT X FROM One WHERE #Jan 2, 2003# = #1/2/2003#",
        "SELECT X FROM One WHERE D BETWEEN #Jan 1, 2003# AND #Jan 2, 2003#",
        "SELECT X FROM One WHERE #1/2/2003# IN (#Jan 1, 2003#, #Jan 2, 2003#)",
        "SELECT X FROM One WHERE X IN (1, Year(#Jan 2, 2003#))",
        "SELECT X FROM One WHERE X IN (SELECT 1 FROM One WHERE D <= #Jan 2, 2003#)",
        "SELECT X FROM One WHERE D IN (SELECT #Jan 2, 2003# FROM One)",
        "SELECT X FROM One WHERE D IN (SELECT (#Jan 2, 2003#) FROM One)",
        "SELECT X FROM One WHERE X = (SELECT Count(*) FROM One GROUP BY #Jan 2, 2003#)",
        "SELECT X FROM One WHERE X = (SELECT Count(*) FROM One GROUP BY (#Jan 2, 2003#))",
        "SELECT X FROM (SELECT X, #Jan 2, 2003# AS Z FROM One) AS S",
        "SELECT A.X FROM One AS A, (SELECT (#Jan 2, 2003#) AS Q FROM One) AS B",
        "SELECT A.X FROM One AS A INNER JOIN One AS B ON A.X = B.X AND A.D <= #Jan 2, 2003#",
        "SELECT A.X FROM (One AS A INNER JOIN One AS B ON A.X = B.X AND A.D <= #Jan 2, 2003#)",
        "SELECT A.X FROM One AS A INNER JOIN One AS B ON (A.X = B.X AND A.D <= #Jan 2, 2003#)",
        "SELECT X FROM One UNION SELECT #Jan 2, 2003# FROM One",
        "SELECT X FROM One UNION SELECT Year(#Jan 2, 2003#) FROM One",
        "TRANSFORM Count(*) SELECT X FROM One GROUP BY X PIVOT #Jan 2, 2003#",
        "UPDATE One SET D = #Jan 2, 2003#",
        "UPDATE One SET X = 1, D = #Jan 4, 2003#",
        "UPDATE One SET D = D + #Jan 2, 2003# - #Jan 2, 2003#",
        "UPDATE One SET D = (#Jan 5, 2003#)",
        "UPDATE One SET D = IIf(X = 1, #Jan 2, 2003#, D)",
        "UPDATE One SET X = 1 WHERE D <= #Jan 6, 2003#",
        "INSERT INTO One (X, D) VALUES (2, #Jan 2, 2003#)",
        "INSERT INTO One (X, D) VALUES (5, (#Jan 2, 2003#))",
        "INSERT INTO One (X, D) VALUES (Year(#Jan 2, 2003#), #1/2/2003#)",
        "INSERT INTO One (X, D) SELECT 3, #Jan 2, 2003# FROM One WHERE X = 1",
        "INSERT INTO One (X, D) SELECT X + 3, (#Jan 2, 2003#) FROM One WHERE X = 1",
        "DELETE FROM One WHERE D = #Jan 9, 2003#",
        "CREATE TABLE T1 (D DATETIME DEFAULT #Jan 2, 2003#)",
        "CREATE TABLE T2 (D DATETIME DEFAULT (#Jan 2, 2003#))",
        "CREATE TABLE T3 (D DATETIME DEFAULT Year(#Jan 2, 2003#))",
        "CREATE TABLE T4 (D DATETIME DEFAULT #1/2/2003#)",
        "CREATE TABLE T6 (D DATETIME DEFAULT ((#Jan 2, 2003#)))",
        "CREATE TABLE T7 (D DATETIME DEFAULT (#Jan 2, 2003# + 1))",
        "CREATE TABLE T8 (D DATETIME DEFAULT 1 + (#Jan 2, 2003#))",
        "CREATE TABLE T9 (D DATETIME DEFAULT (1 + (#Jan 2, 2003#)))",
        "CREATE TABLE T10 (D DATETIME DEFAULT IIf(True, #Jan 2, 2003#, Null))",
        "CREATE TABLE T11 (X LONG DEFAULT 1, D DATETIME DEFAULT CDate(#Jan 2, 2003#))",
        "CREATE TABLE T5 (D DATETIME, CONSTRAINT c5 CHECK (D > #Jan 2, 2003#))",
        "ALTER TABLE One ADD COLUMN E DATETIME DEFAULT #Jan 2, 2003#",
        "ALTER TABLE One ALTER COLUMN D DATETIME DEFAULT #Jan 2, 2003#",
    ];

    [Fact]
    public void A_comma_cuts_a_date_literal_where_ace_splits_a_list()
    {
        string path = TemporaryDatabase.CreatePath("datecomma-");
        JetDatabase.Create(path);
        string mirror = TemporaryDatabase.CreatePath("datecomma-lr-");
        try
        {
            using (OleDbConnection setup = AceTestDatabase.Open(path))
                foreach (string sql in new[] { "CREATE TABLE One (X LONG, D DATETIME)", "INSERT INTO One VALUES (1, #1/1/2003#)" })
                {
                    using OleDbCommand command = setup.CreateCommand();
                    command.CommandText = sql;
                    command.ExecuteNonQuery();
                }
            File.Copy(path, mirror, overwrite: true);
            var differences = new List<string>();
            using OleDbConnection connection = AceTestDatabase.Open(path);
            using var database = JetDatabase.Open(mirror, JetOpenMode.Default);
            var engine = new QueryEngine(database);
            foreach (string sql in CommaStatements)
            {
                bool query = !sql.StartsWith("UPDATE", StringComparison.Ordinal) && !sql.StartsWith("INSERT", StringComparison.Ordinal)
                    && !sql.StartsWith("DELETE", StringComparison.Ordinal) && !sql.StartsWith("CREATE", StringComparison.Ordinal)
                    && !sql.StartsWith("ALTER", StringComparison.Ordinal);
                string ace, libred;
                try
                {
                    using OleDbCommand command = connection.CreateCommand();
                    command.CommandText = sql;
                    if (query)
                    {
                        using OleDbDataReader reader = command.ExecuteReader();
                        var rows = new List<string>();
                        while (reader.Read()) rows.Add(Describe(reader.GetValue(reader.FieldCount - 1)));
                        ace = string.Join("; ", rows.Order(StringComparer.Ordinal));
                    }
                    else ace = $"{command.ExecuteNonQuery()} rows";
                }
                catch (OleDbException) { ace = "refused"; }
                try
                {
                    libred = query
                        ? string.Join("; ", engine.ExecuteQuery(sql).Rows.Select(r => Describe(r[^1])).Order(StringComparer.Ordinal))
                        : $"{engine.ExecuteNonQuery(sql)} rows";
                }
                catch (LibRed.Sql.Parsing.SqlParseException) { libred = "refused"; }
                if (ace != libred) differences.Add($"{sql}: ACE {ace}, LibRed {libred}");
            }
            Assert.True(differences.Count == 0, string.Join("\n", differences));
        }
        finally
        {
            TemporaryDatabase.Delete(path);
            TemporaryDatabase.Delete(mirror);
        }
    }

    // A stored expression is not cut: a calculated column, a field's DefaultValue and its ValidationRule read a literal
    // holding a comma whole, as a query's parenthesised literal reads.
    [Fact]
    public void A_comma_in_a_stored_expressions_date_literal_reads_as_ace_reads_it()
    {
        string path = TemporaryDatabase.CreatePath("datecomma-stored-");
        JetDatabase.Create(path);
        string mirror = TemporaryDatabase.CreatePath("datecomma-stored-lr-");
        try
        {
            using (OleDbConnection setup = AceTestDatabase.Open(path))
            using (OleDbCommand command = setup.CreateCommand())
            {
                command.CommandText = "CREATE TABLE S (X LONG, D DATETIME)";
                command.ExecuteNonQuery();
            }
            dynamic engine = AceTestDatabase.CreateDaoEngine() ?? throw new InvalidOperationException("No DAO engine is registered.");
            dynamic db = engine.OpenDatabase(path);
            try
            {
                dynamic td = db.TableDefs["S"];
                foreach (var (name, type, expression) in new[]
                {
                    ("C1", 8, "#Jan 2, 2003#"), ("C2", 4, "Year(#Jan 2, 2003#)"), ("C3", 8, "[D] + #Jan 2, 2003# - #Jan 2, 2003#"),
                    ("C4", 8, "#1,2,2003#"),
                })
                {
                    dynamic field = td.CreateField(name, type);
                    field.Expression = expression;
                    td.Fields.Append(field);
                }
                // ACE refuses the comma between a date and a time here as in a query, when the field is appended.
                dynamic refused = td.CreateField("C5", 8);
                refused.Expression = "#1/13/2020, 13:45#";
                Assert.ThrowsAny<Exception>(() => td.Fields.Append(refused));
                td.Fields["D"].Properties["DefaultValue"].Value = "#Jan 2, 2003#";
                td.Fields["D"].Properties["ValidationRule"].Value = "> #Jan 1, 2003#";
            }
            finally { db.Close(); }
            AceTestDatabase.ReleaseAbandonedComObjects();
            File.Copy(path, mirror, overwrite: true);

            string[] inserts = ["INSERT INTO S (X) VALUES (1)", "INSERT INTO S (X, D) VALUES (2, #1/1/2003#)", "INSERT INTO S (X, D) VALUES (3, #1/5/2003#)"];
            var ace = new List<string>();
            using (OleDbConnection connection = AceTestDatabase.Open(path))
            {
                foreach (string sql in inserts)
                {
                    using OleDbCommand command = connection.CreateCommand();
                    command.CommandText = sql;
                    try { command.ExecuteNonQuery(); ace.Add("inserted"); }
                    catch (OleDbException) { ace.Add("refused"); }
                }
                using OleDbCommand read = connection.CreateCommand();
                read.CommandText = "SELECT * FROM S ORDER BY X";
                using OleDbDataReader reader = read.ExecuteReader();
                while (reader.Read())
                    ace.Add(string.Join(" | ", Enumerable.Range(0, reader.FieldCount).Select(i => Describe(reader.GetValue(i)))));
            }
            var libred = new List<string>();
            using (var database = JetDatabase.Open(mirror, JetOpenMode.Default))
            {
                var lr = new QueryEngine(database);
                foreach (string sql in inserts)
                {
                    try { lr.ExecuteNonQuery(sql); libred.Add("inserted"); }
                    catch (InvalidOperationException) { libred.Add("refused"); }
                }
                foreach (object?[] row in lr.ExecuteQuery("SELECT * FROM S ORDER BY X").Rows)
                    libred.Add(string.Join(" | ", row.Select(Describe)));
            }
            Assert.Equal(ace, libred);
        }
        finally
        {
            TemporaryDatabase.Delete(path);
            TemporaryDatabase.Delete(mirror);
        }
    }

    // Text CDate reads: every literal above, and CDate's own cases (LibRed.Engine.Tests' ConversionFunctionTests).
    private static readonly string[] CdateTexts =
    [
        "1,000", "1,2020", "1,5", "1 2", "13/2", "2/13", "1/2 3:04", "1-2-2020", "1 / 2 / 2020", "2020-1-2", "2020 1 2",
        "1/2/29", "1/2/30", "1/2/99", "1/2/0", "1/2/100", "12:00 1/2/2020", "1/2/2020 1:30 PM", "Jan 2", "Jan 2020", "Feb 30",
        "Feb 29 2020", "2 January 2020", "January 2, 2020", "2020-01-02 12:00:00", "2.5.2020", "31/2/2020", "Jan", "tues",
        "1st Jan", "2020-01-02T12:00", "2020-13-01", "1.2.3.4", "24:00", "1:60", "1//2", "1/2/2020/", "1/2/10000",
        "Feb 29 2019", "noon", "12.30.45.5", "2.5", "12:00",
    ];

    [Theory]
    [InlineData(0u)]        // the process's own
    [InlineData(0x0409u)]   // en-US
    [InlineData(0x0407u)]   // de-DE
    public void Text_reads_as_ace_cdate_reads_it(uint locale)
    {
        string path = TemporaryDatabase.CreatePath("cdatetext-");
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
            using var database = JetDatabase.Open(path, JetOpenMode.Read);
            var engine = new QueryEngine(database);
            foreach (string text in Literals.Concat(CdateTexts).Distinct())
            {
                string sql = $"SELECT CDate('{text}'), X FROM One";
                string ace, libred;
                try
                {
                    using OleDbCommand command = connection.CreateCommand();
                    command.CommandText = sql;
                    ace = Describe(command.ExecuteScalar());
                }
                catch (OleDbException) { ace = "refused"; }
                try { libred = Describe(engine.ExecuteQuery(sql).Rows.First()[0]); }
                catch (Exception e) when (e is InvalidCastException or OverflowException or InvalidOperationException) { libred = "refused"; }
                if (ace != libred) differences.Add($"CDate('{text}'): ACE {ace}, LibRed {libred}");
            }
            foreach ((string text, string expected) in Extensions)
                CheckExtension(connection, engine, $"SELECT CDate('{text}'), X FROM One", expected, differences);
            Assert.True(differences.Count == 0,
                $"thread locale 0x{GetThreadLocale():X4}, culture {CultureInfo.CurrentCulture.Name}:\n" + string.Join("\n", differences));
        }
        finally
        {
            if (locale != 0) SetThreadLocale(before);
            TemporaryDatabase.Delete(path);
        }
    }

    /// <summary>A LibRed extension: ACE refuses the query, and LibRed reads exactly <paramref name="expected"/>.</summary>
    private static void CheckExtension(OleDbConnection connection, QueryEngine engine, string sql, string expected, List<string> differences)
    {
        string ace;
        try
        {
            using OleDbCommand command = connection.CreateCommand();
            command.CommandText = sql;
            ace = Describe(command.ExecuteScalar());
        }
        catch (OleDbException) { ace = "refused"; }
        string libred = engine.ExecuteQuery(sql).Rows.First()[0] is DateTime d
            ? d.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture)
            : "not a date";
        if (ace != "refused" || libred != expected)
            differences.Add($"{sql} (extension): ACE {ace} (expected refused), LibRed {libred} (expected {expected})");
    }

    private static string Describe(object? value) =>
        value is DateTime d ? d.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : $"{value} ({value?.GetType().Name})";
}
