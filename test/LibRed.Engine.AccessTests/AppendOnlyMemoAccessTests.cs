using LibRed;
using LibRed.Catalog;
using Xunit;

namespace LibRed.Engine.Tests;

// A write of an append-only memo adds a version of it to the table's hidden version history (system-catalog, "Version
// history"). DAO builds the table, only it being able to make such a memo, and ACE and LibRed each run the same
// statements on a copy: the outcomes, the versions, and the history's ids and counts must agree. ACE runs them through
// DAO, because its OLE DB provider cannot write such a memo ("Object invalid or no longer set" from ACE 2010, and an
// access violation from the Microsoft 365 runtime).
[Collection(AceCollection.Name)]
public class AppendOnlyMemoAccessTests
{
    private const string Row1 = "INSERT INTO T (ID, M1, M2, R, P) VALUES (1, 'a', 'x', 1, 'p')";

    public static TheoryData<string, string[]> Cases => new()
    {
        { "each memo given, in the table's order", ["INSERT INTO T (ID, M2, R, M1) VALUES (1, 'x', 1, 'a')"] },
        { "a memo left out, its default taken", ["INSERT INTO T (ID, R) VALUES (1, 1)", "INSERT INTO T (ID, R, M1) VALUES (2, 1, 'a')"] },
        { "Null and empty text", ["INSERT INTO T (ID, M1, M2, R) VALUES (1, NULL, '', 1)", "UPDATE T SET M1 = 'a', M2 = 'x'", "UPDATE T SET M1 = NULL, M2 = ''"] },
        { "updated in the statement's order", [Row1, "UPDATE T SET N = 1, M2 = 'y', R = 2, M1 = 'b'"] },
        { "updated to the value it had", [Row1, "UPDATE T SET M1 = 'a'", "UPDATE T SET M1 = 'a', M2 = 'x'"] },
        { "another column updated", [Row1, "UPDATE T SET N = 5", "UPDATE T SET P = 'q'", "UPDATE T SET P = M1"] },
        { "several rows", [Row1, "INSERT INTO T (ID, M1, R) SELECT ID + 1, M1, 1 FROM T", "UPDATE T SET M1 = 'c', M2 = 'z'"] },
        { "text from the memo itself, and too long for the row", [Row1, "UPDATE T SET M1 = M1 & 'z'", "INSERT INTO T (ID, M1, R) SELECT 5, String(9000, 'k'), 1 FROM T"] },
        { "a deleted row", [Row1, "INSERT INTO T (ID, M1, R) VALUES (2, 'b', 1)", "DELETE FROM T WHERE ID = 1", "INSERT INTO T (ID, M1, R) VALUES (3, 'c', 1)"] },
        { "a memo retyped to text, then written", [Row1, "ALTER TABLE T ALTER COLUMN M1 TEXT(50)", "UPDATE T SET M1 = 'b', M2 = 'y'"] },
        { "a memo declared again, then written", [Row1, "ALTER TABLE T ALTER COLUMN M1 MEMO", "UPDATE T SET M1 = 'b', M2 = 'y'"] },
        { "an update through a join", [Row1, "INSERT INTO Parent VALUES (1)", "UPDATE T SET F = 1",
            "UPDATE T INNER JOIN Parent ON T.F = Parent.K SET T.M1 = 'j', T.M2 = 'k'"] },
        { "a cascade into the row", [Row1, "INSERT INTO Parent VALUES (1)", "UPDATE T SET F = 1", "UPDATE Parent SET K = 2", "UPDATE T SET M1 = 'b'"] },
        { "a transaction rolled back, then written", [Row1, "BEGIN TRANSACTION", "UPDATE T SET M1 = 'b'", "INSERT INTO T (ID, M1, R) VALUES (2, 'c', 1)",
            "ROLLBACK TRANSACTION", "UPDATE T SET M1 = 'd'", "INSERT INTO T (ID, M1, R) VALUES (3, 'e', 1)"] },
        { "a statement refused in a transaction, then committed", [Row1, "BEGIN TRANSACTION", "UPDATE T SET M1 = 'b'",
            "INSERT INTO T (ID, M1, R) VALUES (1, 'dup', 1)", "INSERT INTO T (ID, M1, R) VALUES (2, 'c', 1)", "COMMIT TRANSACTION", "UPDATE T SET M2 = 'y'"] },
        { "a delete rolled back", [Row1, "BEGIN TRANSACTION", "DELETE FROM T WHERE ID = 1", "ROLLBACK TRANSACTION", "UPDATE T SET M1 = 'b'"] },
        // Refused after the versions are recorded, so the ids and counts they took stay taken.
        { "an insert refused for a duplicate key", [Row1, "INSERT INTO T (ID, M1, M2, R) VALUES (1, 'b', 'y', 1)", "INSERT INTO T (ID, M1, R) VALUES (2, 'c', 1)"] },
        { "an insert refused for a required column", [Row1, "INSERT INTO T (ID, M1, M2) VALUES (2, 'b', 'y')"] },
        { "an insert refused by a validation rule", [Row1, "INSERT INTO T (ID, M1, M2, R, N) VALUES (2, 'b', 'y', 1, 50)"] },
        { "an insert refused for a missing parent", [Row1, "INSERT INTO T (ID, M1, M2, R, F) VALUES (2, 'b', 'y', 1, 9)"] },
        { "an update refused for a duplicate key", [Row1, "INSERT INTO T (ID, R) VALUES (2, 1)", "UPDATE T SET M1 = 'b', ID = 1 WHERE ID = 2"] },
        { "an update refused for a required column", [Row1, "UPDATE T SET M1 = 'b', R = NULL"] },
        { "an update that moves a key, refused for a required column", [Row1, "UPDATE T SET M1 = 'b', ID = 7, R = NULL"] },
        { "an update refused by a validation rule", [Row1, "UPDATE T SET M1 = 'b', N = 50"] },
        { "an update refused for a missing parent", [Row1, "UPDATE T SET M1 = 'b', F = 9", "UPDATE T SET M1 = 'c'"] },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void A_written_append_only_memo_gains_the_version_ACE_gives_it(string what, string[] statements) =>
        AssertSameHistory(what, (dao, db) => [.. statements.Select(s => Dao(() =>
            {
                // DAO's SQL has no transaction statements; its engine opens and ends one.
                switch (s)
                {
                    case "BEGIN TRANSACTION": dao.BeginTrans(); break;
                    case "COMMIT TRANSACTION": dao.CommitTrans(); break;
                    case "ROLLBACK TRANSACTION": dao.Rollback(); break;
                    default: db.Execute(s, 128); break;
                }
            }))],
            engine => [.. statements.Select(s => Libred(() => engine.ExecuteNonQuery(s)))]);

    // The history follows the memo's new name, in the flat table and the template alike — one that starts as the
    // history's own timestamp column does included.
    [Theory]
    [InlineData("R1")]
    [InlineData("Modified_By")]
    public void A_renamed_append_only_memo_keeps_its_history(string name) =>
        AssertSameHistory($"renamed {name}",
            (_, db) =>
            [
                Dao(() => db.Execute(Row1, 128)), Dao(() => db.TableDefs["T"].Fields["M1"].Name = name),
                Dao(() => db.Execute($"UPDATE T SET {name} = 'b', M2 = 'y'", 128)),
            ],
            engine =>
            [
                Libred(() => engine.ExecuteNonQuery(Row1)), Libred(() => engine.ExecuteNonQuery($"ALTER TABLE T RENAME COLUMN M1 TO {name}")),
                Libred(() => engine.ExecuteNonQuery($"UPDATE T SET {name} = 'b', M2 = 'y'")),
            ]);

    private static void AssertSameHistory(string what, Func<dynamic, dynamic, bool[]> ace, Func<QueryEngine, bool[]> libred)
    {
        string acePath = TemporaryDatabase.CreatePath("append-only-memo-ace-"), libredPath = TemporaryDatabase.CreatePath("append-only-memo-libred-");
        try
        {
            Build(acePath);
            File.Copy(acePath, libredPath);

            DateTime started = DateTime.Now.AddMilliseconds(-1);
            dynamic dao = AceTestDatabase.CreateDaoEngine()!;
            dynamic aceDb = dao.OpenDatabase(acePath);
            bool[] aceOutcome;
            try { aceOutcome = ace(dao, aceDb); }
            finally { aceDb.Close(); }
            AceTestDatabase.ReleaseAbandonedComObjects();
            bool[] libredOutcome;
            using (var db = JetDatabase.Open(libredPath, JetOpenMode.Default)) libredOutcome = libred(new QueryEngine(db));

            Assert.Equal(aceOutcome, libredOutcome);
            Assert.Equal($"{what}\n{History(acePath, started)}", $"{what}\n{History(libredPath, started)}");
        }
        finally
        {
            TemporaryDatabase.Delete(acePath);
            TemporaryDatabase.Delete(libredPath);
        }
    }

    // T: two append-only memos, M2 with a default, beside a plain one, and a rule of each kind a write can break.
    private static void Build(string path)
    {
        dynamic? engine = AceTestDatabase.CreateDaoEngine();
        Assert.SkipWhen(engine is null, "DAO is not available in this process.");
        dynamic db = engine!.CreateDatabase(path, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128);
        try
        {
            db.Execute("CREATE TABLE Parent (K LONG CONSTRAINT PKP PRIMARY KEY)", 128);
            db.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK PRIMARY KEY, M1 MEMO, M2 MEMO, N LONG, R LONG NOT NULL, F LONG, P MEMO)", 128);
            dynamic relation = db.CreateRelation("FKF", "Parent", "T", 256);   // dbRelationUpdateCascade
            dynamic key = relation.CreateField("K");
            key.ForeignName = "F";
            relation.Fields.Append(key);
            db.Relations.Append(relation);
            dynamic fields = db.TableDefs["T"].Fields;
            fields["N"].ValidationRule = "<10";
            fields["M2"].DefaultValue = "'dflt'";
            foreach (string memo in (string[])["M1", "M2"])
            {
                fields[memo].AllowZeroLength = true;
                fields[memo].AppendOnly = true;
            }
        }
        finally { db.Close(); }
        AceTestDatabase.ReleaseAbandonedComObjects();
    }

    private static bool Dao(Action write)
    {
        try { write(); return true; }
        catch (System.Runtime.InteropServices.COMException) { return false; }
    }

    private static bool Libred(Action write)
    {
        try { write(); return true; }
        catch (InvalidOperationException) { return false; }
    }

    // T's rows with the record id each holds; the history's rows, by column name, each dated within the test; the next
    // ids and the counts the two tables hold; and the template's columns.
    private static string History(string path, DateTime started)
    {
        using var db = JetDatabase.Open(path, JetOpenMode.Read);
        ComplexColumn history = db.Catalog.ComplexColumns.Single();
        Storage.Table owner = db.OpenTable("T"), flat = db.OpenTable(history.FlatTable.Name);
        string Describe(Storage.Table table, object?[] row) => string.Join(", ", table.Definition.Columns.OrderBy(c => c.Name, StringComparer.Ordinal)
            .Select(c => $"{c.Name}={row[c.Index] switch
            {
                null => "Null",
                DateTime at => at >= started && at <= DateTime.Now ? "now" : at.ToString("o"),
                string text => $"'{text.Replace("\0", "\\0")}'",
                var value => value,
            }}"));
        string Counts(Storage.Table table) => $"{table.RowCount} rows, next id {table.Definition.Columns.FirstOrDefault(c => c.IsAutoNumber && c.Type != JetDataType.Complex)?.Seed}, "
            + $"keys {string.Join(",", AceTestDatabase.IndexCounts(path, table.Name).Select(i => i[(i.LastIndexOf(':') + 1)..]))}";
        return string.Join("\n",
        [
            .. owner.Rows().Select(r => Describe(owner, r)), Counts(owner),
            .. flat.Rows().Select(r => Describe(flat, r)), Counts(flat),
            string.Join(",", db.Catalog.FindTable(history.ElementTypeName!)!.Columns.Select(c => c.Name).Order(StringComparer.Ordinal)),
        ]);
    }
}
