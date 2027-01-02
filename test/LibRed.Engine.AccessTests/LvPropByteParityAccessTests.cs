using System.Data.OleDb;
using LibRed.Catalog;
using Xunit;

namespace LibRed.Engine.Tests;

// The LvProp blob — a table's extended properties, where Required (NOT NULL), DefaultValue and
// CheckConstraints live, none of them being in the column descriptor.
//
// LibRed writes all three byte-for-byte as ACE does, the incremental paths included: applying DEFAULT then NOT NULL
// through ALTER produces the same blob as declaring both at CREATE, and an ALTER giving NOT NULL first writes
// Required first, as ACE does.
[Collection(AceCollection.Name)]
public class LvPropByteParityAccessTests : TempDatabaseTest
{
    public static TheoryData<string> Shapes =>
    [
        "CREATE TABLE W (Id LONG PRIMARY KEY, A LONG)",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A LONG NOT NULL)",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A LONG NOT NULL, B TEXT(20) NOT NULL)",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A LONG DEFAULT 7)",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A TEXT(20) DEFAULT 'hi')",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A DATETIME DEFAULT NOW())",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A DOUBLE DEFAULT Rnd)",                   // Rnd called without parentheses
        "CREATE TABLE W (Id LONG PRIMARY KEY, A DOUBLE DEFAULT Rnd*10)",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A TEXT(50) DEFAULT Rnd)",
        "CREATE TABLE W (Id LONG PRIMARY KEY) ;; ALTER TABLE W ADD COLUMN A DOUBLE DEFAULT Rnd",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A DOUBLE) ;; ALTER TABLE W ALTER COLUMN A SET DEFAULT Rnd",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A LONG DEFAULT 7 NOT NULL)",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A LONG DEFAULT 7, B TEXT(20) DEFAULT 'x')",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A LONG DEFAULT =7)",          // stored with its =
        "CREATE TABLE W (Id LONG PRIMARY KEY, A TEXT(20) DEFAULT ='hi')",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A LONG DEFAULT =(1 + 1) NOT NULL)",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A TEXT(20) DEFAULT Left('abc', 2))", // and as spaced
        "CREATE TABLE W (Id LONG PRIMARY KEY, A TEXT(20) DEFAULT =UCase( 'x' ))",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A LONG, CONSTRAINT ck CHECK (A > 0))",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A LONG) ;; ALTER TABLE W ALTER COLUMN A LONG NOT NULL",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A LONG) ;; ALTER TABLE W ALTER COLUMN A LONG DEFAULT 7",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A LONG) ;; ALTER TABLE W ALTER COLUMN A LONG DEFAULT 7"
            + " ;; ALTER TABLE W ALTER COLUMN A LONG NOT NULL",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A LONG) ;; ALTER TABLE W ALTER COLUMN A LONG NOT NULL DEFAULT 7", // in that order
        "CREATE TABLE W (Id LONG PRIMARY KEY, A LONG NOT NULL DEFAULT 7)",                                     // in that order
        "CREATE TABLE W (Id LONG PRIMARY KEY) ;; ALTER TABLE W ADD COLUMN A LONG NOT NULL DEFAULT 7",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A LONG DEFAULT 7 DEFAULT 8)",                                    // the last kept
        "CREATE TABLE W (Id LONG PRIMARY KEY) ;; ALTER TABLE W ADD COLUMN A LONG DEFAULT 7 DEFAULT 8",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A LONG) ;; ALTER TABLE W ALTER COLUMN A LONG DEFAULT 7 DEFAULT 8",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A LONG DEFAULT 7 NOT NULL DEFAULT 8)",                          // in the first's place
        "CREATE TABLE W (Id LONG PRIMARY KEY) ;; ALTER TABLE W ADD COLUMN A LONG DEFAULT 7 NOT NULL DEFAULT 8",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A LONG) ;; ALTER TABLE W ALTER COLUMN A LONG DEFAULT 7 NOT NULL DEFAULT 8",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A LONG) ;; ALTER TABLE W ALTER COLUMN A LONG NULL",              // no blob written
        "CREATE TABLE W (Id LONG PRIMARY KEY, A LONG DEFAULT 7 NOT NULL) ;; ALTER TABLE W ALTER COLUMN A LONG DEFAULT 8", // in its place
        "CREATE TABLE W (Id LONG PRIMARY KEY, A LONG DEFAULT 7 NOT NULL) ;; ALTER TABLE W ALTER COLUMN A SET DEFAULT 8",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A LONG DEFAULT 7 NOT NULL) ;; ALTER TABLE W ALTER COLUMN A LONG NOT NULL DEFAULT 8",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A LONG) ;; ALTER TABLE W ALTER COLUMN A LONG DEFAULT =7",
        "CREATE TABLE W (Id LONG PRIMARY KEY, A LONG) ;; ALTER TABLE W ALTER COLUMN A SET DEFAULT =7",
        "CREATE TABLE W (Id LONG PRIMARY KEY) ;; ALTER TABLE W ADD COLUMN A LONG DEFAULT =5",
    ];

    [Theory]
    [MemberData(nameof(Shapes))]
    public void The_property_blob_matches_ace(string sql)
    {
        byte[]? ace = Blob(sql, AceRun);
        Assert.SkipWhen(ace is null, "ACE would not run this DDL.");
        Assert.Equal(Convert.ToHexString(ace!), Convert.ToHexString(Blob(sql, LibRedRun)!));
    }

    // DAO writes a Required of 0 between a column's AllowZeroLength and its DefaultValue; NOT NULL sets it where it
    // stands rather than writing it after them.
    [Fact]
    public void Not_null_sets_a_required_where_it_stands()
    {
        dynamic? engine = AceTestDatabase.CreateDaoEngine();
        Assert.SkipWhen(engine is null, "DAO is not available in this process.");
        string origin = TemporaryDatabase.CreatePath("lvprop-dao-");
        string ace = TemporaryDatabase.CreatePath("lvprop-dao-ace-"), libred = TemporaryDatabase.CreatePath("lvprop-dao-libred-");
        try
        {
            dynamic db = engine!.CreateDatabase(origin, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128);
            try
            {
                dynamic td = db.CreateTableDef("W");
                td.Fields.Append(td.CreateField("Id", 4));
                dynamic a = td.CreateField("A", 10, 10);
                a.DefaultValue = "'d'";
                td.Fields.Append(a);
                db.TableDefs.Append(td);
            }
            finally { db.Close(); }
            AceTestDatabase.ReleaseAbandonedComObjects();
            File.Copy(origin, ace);
            File.Copy(origin, libred);

            string[] alter = ["ALTER TABLE W ALTER COLUMN A TEXT(10) NOT NULL"];
            AceRun(ace, alter);
            OleDbConnection.ReleaseObjectPool();
            LibRedRun(libred, alter);
            Assert.Equal(Convert.ToHexString(Blob(ace)!), Convert.ToHexString(Blob(libred)!));
        }
        finally
        {
            foreach (string path in new[] { origin, ace, libred }) TemporaryDatabase.Delete(path);
        }
    }

    // ACE's SQL keeps a Required through ALTER COLUMN … NULL; DAO's Field.Required = False sets it to 0 where it stands,
    // and LibRed's ALTER COLUMN … NULL writes what DAO does.
    [Theory]
    [InlineData("CREATE TABLE W (Id LONG PRIMARY KEY, A LONG NOT NULL)", "ALTER TABLE W ALTER COLUMN A LONG NULL")]
    [InlineData("CREATE TABLE W (Id LONG PRIMARY KEY, A LONG DEFAULT 7 NOT NULL)", "ALTER TABLE W ALTER COLUMN A LONG NULL")]
    public void Null_sets_required_to_0_as_dao_does(string create, string alter)
    {
        dynamic? engine = AceTestDatabase.CreateDaoEngine();
        Assert.SkipWhen(engine is null, "DAO is not available in this process.");
        string origin = TemporaryDatabase.CopyPath(Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "lvprop-null-");
        string dao = TemporaryDatabase.CreatePath("lvprop-null-dao-"), libred = TemporaryDatabase.CreatePath("lvprop-null-libred-");
        try
        {
            AceRun(origin, [create]);
            OleDbConnection.ReleaseObjectPool();
            File.Copy(origin, dao);
            File.Copy(origin, libred);

            dynamic db = engine!.OpenDatabase(dao);
            try { db.TableDefs["W"].Fields["A"].Required = false; }
            finally { db.Close(); }
            AceTestDatabase.ReleaseAbandonedComObjects();
            LibRedRun(libred, [alter]);

            Assert.Equal(Convert.ToHexString(Blob(dao)!), Convert.ToHexString(Blob(libred)!));
        }
        finally
        {
            foreach (string path in new[] { origin, dao, libred }) TemporaryDatabase.Delete(path);
        }
    }

    private static void AceRun(string path, string[] statements)
    {
        using OleDbConnection connection = AceTestDatabase.Open(path);
        foreach (string s in statements)
        {
            using OleDbCommand command = connection.CreateCommand();
            command.CommandText = s;
            command.ExecuteNonQuery();
        }
    }

    private static void LibRedRun(string path, string[] statements)
    {
        using var database = JetDatabase.Open(path, JetOpenMode.Default);
        var engine = new QueryEngine(database);
        foreach (string s in statements) engine.ExecuteNonQuery(s);
    }

    /// <summary>The LvProp blob on table W's MSysObjects row, after <paramref name="sql"/> on a copy of Northwind.</summary>
    private static byte[]? Blob(string sql, Action<string, string[]> create)
    {
        string path = TemporaryDatabase.CopyPath(
            Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "lvprop-");
        try
        {
            try { create(path, sql.Split(";;", StringSplitOptions.TrimEntries)); }
            catch (OleDbException) { return null; }
            return Blob(path);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    /// <summary>The LvProp blob on table W's MSysObjects row.</summary>
    private static byte[]? Blob(string path)
    {
        using var database = JetDatabase.Open(path, JetOpenMode.Read);
        TableDefinition objects = database.Catalog.FindTable("MSysObjects")!;
        int nameCol = objects.Columns.Single(c => c.Name == "Name").Index;
        int lvCol = objects.Columns.Single(c => c.Name == "LvProp").Index;

        foreach (object?[] row in database.OpenTable("MSysObjects").Rows())
            if (row[nameCol] as string == "W")
                return row[lvCol] as byte[] ?? [];
        return null;
    }
}