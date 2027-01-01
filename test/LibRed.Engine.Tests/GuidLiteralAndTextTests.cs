using System.Linq;
using LibRed;
using LibRed.Engine;
using Xunit;

namespace LibRed.Engine.Tests;

/// <summary>
/// An indexed GUID column against GUID literals and text. Expected values are ACE's, measured with the same
/// statements, except where a test says otherwise: <c>{guid {…}}</c> and <c>{…}</c> are GUID literals, and text that
/// reads as a GUID is stored as one.
/// </summary>
public class GuidLiteralAndTextTests : TempDatabaseTest
{
    private const string G = "6F9619FF-8B86-D011-B42D-00C04FC964FF";

    private static QueryEngine Seeded()
    {
        string path = TemporaryDatabase.CopyPath(Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "guid-lit-");
        var e = new QueryEngine(TemporaryDatabase.OpenTracked(path, readOnly: false));
        e.ExecuteNonQuery("CREATE TABLE Q (Id LONG, G GUID)");
        e.ExecuteNonQuery("CREATE INDEX IxG ON Q (G)");
        e.ExecuteNonQuery($"INSERT INTO Q (Id, G) VALUES (1, {{{G}}})");
        return e;
    }

    private static int Count(QueryEngine e, string where) =>
        Convert.ToInt32(e.ExecuteQuery($"SELECT COUNT(*) FROM Q WHERE {where}").Rows.First()[0]);

    [Theory]
    [InlineData("[G] = {guid {" + G + "}}", 1)]
    [InlineData("[G] = {" + G + "}", 1)]
    [InlineData("[G] = '{" + G + "}'", 1)]
    [InlineData("[G] = '{guid {" + G + "}}'", 0)]
    public void An_indexed_guid_column_compares_with_literals_and_text(string where, int expected) =>
        Assert.Equal(expected, Count(Seeded(), where));

    // A GUID column beside text that reads as a GUID compares as the GUID, braced or bare, and no index changes the answer:
    // the owner's decision, where ACE takes bare text only through an index on the GUID column (measured). A GUID parameter
    // beside a text column is its braced text, as in ACE (measured, with an index and without). Text 1 is the GUID braced, 2
    // bare, 3 bare in lower case, 4 another GUID, 5 no GUID, 6 bare and 7 braced with a space after, 8 Null; GUID 2 is Null.
    [Theory]
    [InlineData("SELECT X.Id FROM A INNER JOIN X ON A.G = X.S ORDER BY X.Id", "1,2,3,6,7")]
    [InlineData("SELECT X.Id FROM X INNER JOIN A ON X.S = A.G ORDER BY X.Id", "1,2,3,6,7")]
    [InlineData("SELECT A.Id FROM A LEFT JOIN X ON A.G = X.S WHERE X.Id IS NULL ORDER BY A.Id", "2")]
    [InlineData("SELECT X.Id FROM A RIGHT JOIN X ON A.G = X.S WHERE A.Id IS NULL ORDER BY X.Id", "4,5,8")]
    [InlineData("SELECT X.Id FROM A, X WHERE A.G <> X.S ORDER BY X.Id", "4,5")]
    [InlineData("SELECT X.Id FROM X WHERE X.S = @g ORDER BY X.Id", "1,7")]
    [InlineData("SELECT A.Id FROM A WHERE A.G = @s", "1")]
    [InlineData("SELECT X.Id FROM X WHERE X.S IN (SELECT G FROM A) ORDER BY X.Id", "1,2,3,6,7")]
    [InlineData("SELECT X.Id FROM X WHERE X.S NOT IN (SELECT G FROM A WHERE Id = 1) ORDER BY X.Id", "4,5")]
    [InlineData("SELECT X.Id FROM X WHERE EXISTS (SELECT 1 FROM A WHERE A.G = X.S) ORDER BY X.Id", "1,2,3,6,7")]
    [InlineData("SELECT A.Id FROM A WHERE A.G = ANY (SELECT S FROM X WHERE Id = 2)", "1")]
    [InlineData("SELECT A.Id FROM A WHERE A.G <> ALL (SELECT S FROM X WHERE Id IN (4, 5))", "1")]
    [InlineData("SELECT A.Id FROM A WHERE A.G > '" + Lower + "'", "1")]
    [InlineData("SELECT A.Id FROM A WHERE A.G < '" + Lower + "'", "")]
    [InlineData("SELECT A.Id FROM A WHERE A.G BETWEEN '" + Lower + "' AND '{" + G + "}'", "1")]
    [InlineData("SELECT A.Id FROM A WHERE A.G = '" + G + "  '", "1")]
    [InlineData("SELECT A.Id FROM A WHERE A.G NOT IN ('x', '" + Lower + "')", "1")]
    [InlineData("SELECT A.Id FROM A WHERE A.G IN (SELECT S FROM X WHERE Id = 6)", "1")]
    [InlineData("SELECT A.Id FROM A WHERE A.G IN (SELECT S FROM X WHERE Id = 7)", "1")]
    [InlineData("SELECT A.Id FROM A WHERE A.G = '" + G + "'", "1")]
    [InlineData("SELECT A.Id FROM A WHERE A.G = '{" + G + "}'", "1")]
    [InlineData("SELECT A.Id FROM A WHERE A.G IN ('x', '" + G + "')", "1")]
    [InlineData("SELECT A.Id FROM A WHERE A.G IN (SELECT S FROM X WHERE Id = 1)", "1")]
    [InlineData("SELECT A.Id FROM A WHERE A.G IN (SELECT S FROM X WHERE Id = 2)", "1")]
    [InlineData("SELECT A.Id FROM A WHERE A.G = 'x'", "")]
    public void A_guid_equals_its_text_braced_or_bare_with_an_index_or_without(string sql, string expected)
    {
        foreach ((string indexes, QueryEngine e) in GuidsAndTexts())
        {
            var rows = e.ExecuteQuery(sql, new Dictionary<string, object?> { ["g"] = Guid.Parse(G), ["s"] = G }).Rows;
            Assert.Equal($"{indexes}: {expected}", $"{indexes}: {string.Join(",", rows.Select(r => r[0]))}");
        }
    }

    [Theory]
    [InlineData("UPDATE A SET Id = 9 WHERE G = '" + G + "'", 1)]
    [InlineData("DELETE FROM A WHERE G = '" + G + "'", 1)]
    [InlineData("DELETE FROM X WHERE S IN (SELECT G FROM A)", 5)]
    public void A_write_finds_a_guid_by_its_text_with_an_index_or_without(string sql, int expected)
    {
        foreach ((string indexes, QueryEngine e) in GuidsAndTexts())
            Assert.Equal($"{indexes}: {expected}", $"{indexes}: {e.ExecuteNonQuery(sql)}");
    }

    private const string Lower = "11111111-2222-3333-4444-555555555555";

    // The GUIDs in A and the texts in X, with no index, one on either column, and both.
    private static IEnumerable<(string Indexes, QueryEngine Engine)> GuidsAndTexts()
    {
        const string onGuid = "CREATE INDEX IxA ON A (G)", onText = "CREATE INDEX IxX ON X (S)";
        foreach (string[] indexes in (string[][])[[], [onGuid], [onText], [onGuid, onText]])
        {
            string path = TemporaryDatabase.CopyPath(Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "guid-text-");
            var e = new QueryEngine(TemporaryDatabase.OpenTracked(path, readOnly: false));
            e.ExecuteNonQuery("CREATE TABLE A (Id LONG, G GUID)");
            e.ExecuteNonQuery("CREATE TABLE X (Id LONG, S TEXT(50))");
            foreach (string index in indexes) e.ExecuteNonQuery(index);
            e.ExecuteNonQuery($"INSERT INTO A VALUES (1, {{{G}}})");
            e.ExecuteNonQuery("INSERT INTO A VALUES (2, NULL)");
            string[] texts = [$"'{{{G}}}'", $"'{G}'", $"'{G.ToLowerInvariant()}'", $"'{Lower}'", "'x'", $"'{G} '", $"'{{{G}}} '", "NULL"];
            for (int i = 0; i < texts.Length; i++) e.ExecuteNonQuery($"INSERT INTO X VALUES ({i + 1}, {texts[i]})");
            yield return (string.Join(" and ", indexes), e);
        }
    }

    [Theory]
    [InlineData("{guid {" + G + "}}")]
    [InlineData("{" + G + "}")]
    [InlineData("'{" + G + "}'")]
    [InlineData("'" + G + "'")]
    [InlineData("'{guid {" + G + "}}'")]
    public void A_guid_literal_or_guid_text_inserts_into_an_indexed_guid_column(string value)
    {
        var e = Seeded();
        e.ExecuteNonQuery($"INSERT INTO Q (Id, G) VALUES (2, {value})");
        Assert.Equal(Guid.Parse(G), e.ExecuteQuery("SELECT G FROM Q WHERE Id = 2").Rows.First()[0]);
    }
}
