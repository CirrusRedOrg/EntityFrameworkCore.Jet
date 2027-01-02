using System.Data;
using System.Data.Common;
using System.Data.OleDb;
using System.Globalization;
using LibRed.Data;
using LibRed.Engine.Schema;
using Xunit;

namespace LibRed.Engine.Tests;

// A column's nullability, against ACE's own answer on the same file: its Columns rowset (IS_NULLABLE and COLUMN_FLAGS),
// which INFORMATION_SCHEMA.COLUMNS and JetStoreType.IsNullable (the scaffolder's source) must also give. A Yes/No column
// is not nullable in the Columns rowset however it was declared, retyped or added. ACE reads the file it made, and
// LibRed reads that file, then the one it made itself. A reader's schema deliberately differs from ACE's - it keeps the
// declared nullability (README) - and is pinned in LibRedDataReaderMetadataTests.
[Collection(AceCollection.Name)]
public class ReaderSchemaAccessTests(ITestOutputHelper output) : TempDatabaseTest
{
    private static readonly string[] Statements =
    [
        "CREATE TABLE YS (ID LONG PRIMARY KEY, F YESNO, FR YESNO NOT NULL, FD YESNO DEFAULT True, T TEXT(10), TR TEXT(10) NOT NULL, C COUNTER)",
        "INSERT INTO YS (ID, F, FR, FD, T, TR) VALUES (1, True, True, True, 'a', 'b')",
        "INSERT INTO YS (ID, F, FR, FD, T, TR) VALUES (2, False, False, False, NULL, 'b')",
        "CREATE VIEW VY AS SELECT ID, F, FR, FD, T, TR FROM YS",
        "CREATE TABLE A1 (ID LONG PRIMARY KEY, F LONG)", "ALTER TABLE A1 ALTER COLUMN F YESNO",
        "CREATE TABLE A2 (ID LONG PRIMARY KEY, F YESNO NOT NULL)", "ALTER TABLE A2 ALTER COLUMN F YESNO",
        "CREATE TABLE A3 (ID LONG PRIMARY KEY)", "ALTER TABLE A3 ADD COLUMN F YESNO", "ALTER TABLE A3 ADD COLUMN G YESNO NOT NULL",
    ];

    // ACE reads the file it made; LibRed reads that same file, or the one it made itself.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_catalog_schema_surfaces_call_a_column_nullable_as_ACE_does(bool libredReadsItsOwnFile)
    {
        string acePath = TemporaryDatabase.CopyPath(Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "rdrschema-ace-");
        string libredPath = TemporaryDatabase.CopyPath(Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "rdrschema-lib-");
        try
        {
            AceRun(acePath, Statements);
            OleDbConnection.ReleaseObjectPool();
            if (libredReadsItsOwnFile) LibRedRun(libredPath, Statements);
            string path = libredReadsItsOwnFile ? libredPath : acePath;

            // Each column of the Columns rowset: its name, N (nullable) or R (not), and its DBCOLUMNFLAGS.
            static string ColumnsRowset(DbConnection c, string table) =>
                string.Join(" ", c.GetSchema("Columns", [null, null, table, null]).Rows.Cast<DataRow>()
                    .OrderBy(r => Convert.ToInt64(r["ORDINAL_POSITION"], CultureInfo.InvariantCulture))
                    .Select(r => $"{r["COLUMN_NAME"]}:{((bool)r["IS_NULLABLE"] ? "N" : "R")}{r["COLUMN_FLAGS"]}"));

            // Each column of a reader's schema: its name and DataType, asked of the Yes/No columns themselves, since ACE
            // types a comparison Integer (Int16) where LibRed has a Boolean.
            static string ReaderTypes(DbConnection c, string sql, CommandBehavior behavior)
            {
                using var command = c.CreateCommand();
                command.CommandText = sql;
                using var reader = command.ExecuteReader(behavior);
                return string.Join(" ", reader.GetSchemaTable()!.Rows.Cast<DataRow>()
                    .Select(row => $"{row["ColumnName"]}:{((Type)row["DataType"]).Name}"));
            }

            static List<string> Answers(DbConnection c) =>
            [
                .. ((string[])["YS", "VY", "A1", "A2", "A3"]).Select(table => $"Columns rowset of {table}: {ColumnsRowset(c, table)}"),
                .. ((CommandBehavior[])[CommandBehavior.Default, CommandBehavior.SchemaOnly, CommandBehavior.KeyInfo,
                    CommandBehavior.SchemaOnly | CommandBehavior.KeyInfo])
                    .SelectMany(behavior => ((string[])["SELECT F, FR, FD FROM YS", "SELECT F, FR, FD FROM VY"])
                        .Select(sql => $"{sql} [{behavior}]: {ReaderTypes(c, sql, behavior)}")),
            ];

            List<string> ace, libred;
            string aceRowset;
            using (var connection = AceTestDatabase.Open(acePath))
            {
                ace = Answers(connection);
                aceRowset = string.Join(" ", connection.GetSchema("Columns", [null, null, "YS", null]).Rows.Cast<DataRow>()
                    .OrderBy(r => Convert.ToInt64(r["ORDINAL_POSITION"], CultureInfo.InvariantCulture))
                    .Select(r => $"{r["COLUMN_NAME"]}:{((bool)r["IS_NULLABLE"] ? "N" : "R")}"));
            }
            OleDbConnection.ReleaseObjectPool();

            string libredInformationSchema, libredStoreType;
            using (var connection = new LibRedConnection($"Data Source={path}"))
            {
                connection.Open();
                libred = Answers(connection);
                using var command = connection.CreateCommand();
                command.CommandText =
                    "SELECT COLUMN_NAME, IS_NULLABLE FROM `INFORMATION_SCHEMA.COLUMNS` WHERE TABLE_NAME = 'YS' ORDER BY ORDINAL_POSITION";
                using var reader = command.ExecuteReader();
                var rows = new List<string>();
                while (reader.Read()) rows.Add($"{reader.GetString(0)}:{(reader.GetBoolean(1) ? "N" : "R")}");
                libredInformationSchema = string.Join(" ", rows);
            }
            using (var database = JetDatabase.Open(path, JetOpenMode.Read))
                libredStoreType = string.Join(" ", database.Catalog.FindTable("YS")!.Columns
                    .Select(c => c.Name + ":" + (JetStoreType.IsNullable(c) ? "N" : "R")));

            output.WriteLine($"  ACE Columns rowset of YS  : {aceRowset}");
            output.WriteLine($"  LibRed INFORMATION_SCHEMA : {libredInformationSchema}");
            output.WriteLine($"  LibRed JetStoreType       : {libredStoreType}");
            Assert.Equal(ace, libred);
            Assert.Equal(aceRowset, libredInformationSchema);
            Assert.Equal(aceRowset, libredStoreType);
        }
        finally
        {
            TemporaryDatabase.Delete(acePath);
            TemporaryDatabase.Delete(libredPath);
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
}
