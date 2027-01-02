using LibRed;
using LibRed.Engine;
using LibRed.Engine.Schema;
using Xunit;

namespace LibRed.Engine.Tests;

// DDL committed by one connection must be visible to another connection open on the same file: a table it
// creates can be found and read, and a table it drops stops being found.
public class SchemaVisibilityTests
{
    [Fact]
    public void Binder_schemas_reuse_ddl_across_row_writes_and_follow_alter_and_rollback()
    {
        string path = Fresh("schema-binder-");
        try
        {
            using var writerDb = JetDatabase.Open(path, JetOpenMode.Default);
            using var readerDb = JetDatabase.Open(path);
            var writer = new QueryEngine(writerDb);
            writer.ExecuteNonQuery("CREATE TABLE T (Id LONG PRIMARY KEY, V LONG)");
            var provider = new CatalogSchemaProvider(readerDb.Catalog);
            // A Jet user has the catalog as it read it until its poll has seen the other's slot move (measured for
            // its statements: A_table_created_on_one_connection_is_visible_to_another). Its catalog read with no
            // statement has no counterpart in ACE, and follows the same cache.
            bool user = readerDb.Channel.UserNumber is not null;
            if (user) LibRed.Core.Tests.TestDatabases.AwaitPoll(() => provider.GetTable("T") is not null);
            var before = provider.GetTable("T");
            Assert.NotNull(before);

            writer.ExecuteNonQuery("INSERT INTO T (Id, V) VALUES (1, 7)");
            Assert.Same(before, provider.GetTable("T"));
            writer.ExecuteNonQuery("UPDATE T SET V = 9 WHERE Id = 1");
            Assert.Same(before, provider.GetTable("T"));
            writer.ExecuteNonQuery("DELETE FROM T WHERE Id = 1");
            Assert.Same(before, provider.GetTable("T"));

            writer.ExecuteNonQuery("ALTER TABLE T ADD COLUMN Added LONG");
            if (user) LibRed.Core.Tests.TestDatabases.AwaitPoll(() => provider.GetTable("T")!.FindColumn("Added") is not null);
            var changed = provider.GetTable("T");
            Assert.NotSame(before, changed);
            Assert.NotNull(changed!.FindColumn("Added"));
            Assert.Null(before.FindColumn("Added"));

            var local = new CatalogSchemaProvider(writerDb.Catalog);
            Assert.Equal(typeof(int), local.GetTable("T")!.FindColumn("V")!.ClrType);
            writerDb.BeginTransaction();
            writer.ExecuteNonQuery("ALTER TABLE T ALTER COLUMN V TEXT(20)");
            Assert.Equal(typeof(string), local.GetTable("T")!.FindColumn("V")!.ClrType);
            Assert.Equal(typeof(int), provider.GetTable("T")!.FindColumn("V")!.ClrType);
            writerDb.Rollback();
            Assert.Equal(typeof(int), local.GetTable("T")!.FindColumn("V")!.ClrType);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void A_table_created_on_one_connection_is_visible_to_another()
    {
        string path = Fresh("schema-create-");
        try
        {
            using var firstDb = JetDatabase.Open(path, JetOpenMode.Default);
            using var secondDb = JetDatabase.Open(path, JetOpenMode.Default);
            var first = new QueryEngine(firstDb);
            var second = new QueryEngine(secondDb);

            // The second connection has already read the catalog before the new table exists.
            Assert.NotEmpty(second.ExecuteQuery("SELECT CustomerID FROM Customers").Rows);
            Assert.DoesNotContain("Later", secondDb.Catalog.Tables.Select(t => t.Name));

            first.ExecuteNonQuery("CREATE TABLE Later (Id LONG PRIMARY KEY, V TEXT(10))");
            first.ExecuteNonQuery("INSERT INTO Later (Id, V) VALUES (1, 'a')");
            // The CREATE TABLE is in the file as it returns. The INSERT, a statement on its own, waits to be written,
            // and another connection reads it once it is in the file: about 500 ms after it, or sooner when its
            // connection runs its next statement, which writes what waits first, as here (ACE 16, measured, these
            // statements with a second connection of the process open: the INSERT's batch 508–511 ms after it, the
            // other connection not reading it sooner; a SELECT 1 on the writing connection wrote the batch as it
            // began). locking.md §8.2.
            Assert.Single(first.ExecuteQuery("SELECT 1").Rows);
            LibRed.Core.Tests.TestDatabases.AssertNothingWaits(firstDb);   // written: the file has it

            if (secondDb.Channel.UserNumber is not null)
            {
                // A Jet user has the catalog as it read it, and finds the table once its poll has seen the other's
                // slot move, as ACE's does (measured, these statements, a second connection of the process: 3078 at
                // once, the row six seconds on).
                Assert.Throws<LibRed.Sql.Binding.SqlBindException>(() => second.ExecuteQuery("SELECT V FROM Later"));
                Assert.DoesNotContain("Later", secondDb.Catalog.Tables.Select(t => t.Name));
                LibRed.Core.Tests.TestDatabases.AwaitPoll(() => secondDb.Catalog.FindTable("Later") is not null);
            }
            Assert.Contains("Later", secondDb.Catalog.Tables.Select(t => t.Name));
            Assert.Equal("a", second.ExecuteQuery("SELECT V FROM Later").Rows.Single()[0]);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void A_table_dropped_on_one_connection_stops_being_visible_to_another()
    {
        string path = Fresh("schema-drop-");
        try
        {
            using var firstDb = JetDatabase.Open(path, JetOpenMode.Default);
            using var secondDb = JetDatabase.Open(path, JetOpenMode.Default);
            var first = new QueryEngine(firstDb);
            var second = new QueryEngine(secondDb);

            first.ExecuteNonQuery("CREATE TABLE Doomed (Id LONG PRIMARY KEY)");
            bool user = secondDb.Channel.UserNumber is not null;
            // A Jet user finds the table once its poll has seen the other's slot move (the test above).
            if (user) LibRed.Core.Tests.TestDatabases.AwaitPoll(() => secondDb.Catalog.FindTable("Doomed") is not null);
            Assert.Contains("Doomed", secondDb.Catalog.Tables.Select(t => t.Name));

            first.ExecuteNonQuery("DROP TABLE Doomed");

            if (user)
            {
                // Its catalog still names the table, whose definition page, read under the table's lock, is no table's
                // any more: ACE's 3011, until the poll, and its 3078 from then (measured, these statements, a second
                // connection of the process).
                var gone = Assert.Throws<InvalidOperationException>(() => second.ExecuteQuery("SELECT Id FROM Doomed"));
                Assert.StartsWith("The Microsoft Access database engine could not find the object 'Doomed'.", gone.Message, StringComparison.Ordinal);
                LibRed.Core.Tests.TestDatabases.AwaitPoll(() =>
                {
                    try { second.ExecuteQuery("SELECT Id FROM Doomed"); }
                    catch (LibRed.Sql.Binding.SqlBindException) { return true; }
                    catch (InvalidOperationException) { }
                    return false;
                });
            }
            Assert.DoesNotContain("Doomed", secondDb.Catalog.Tables.Select(t => t.Name));
            Assert.ThrowsAny<Exception>(() => second.ExecuteQuery("SELECT Id FROM Doomed"));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void Repeated_sql_uses_current_parameters_and_schema()
    {
        string path = Fresh("schema-repeat-");
        try
        {
            using var writerDb = JetDatabase.Open(path, JetOpenMode.Default);
            using var readerDb = JetDatabase.Open(path, JetOpenMode.Default);
            var writer = new QueryEngine(writerDb);
            var reader = new QueryEngine(readerDb);
            const string sql = "SELECT Id FROM Later WHERE Id = @id";

            if (readerDb.Channel.UserNumber is not null)
            {
                // A Jet user connected before the table was there does not find it until its poll, whatever the other
                // connection has done to it meanwhile, and then finds it as it is, as ACE's does (measured, this
                // sequence, a second connection of the process that had run nothing: 3078 after the CREATE and the
                // first INSERT, after the second INSERT, after the DROP, and after the second CREATE and its INSERT;
                // 'changed' six seconds on).
                void NotFound(object id) => Assert.Throws<LibRed.Sql.Binding.SqlBindException>(
                    () => reader.ExecuteQuery(sql, new Dictionary<string, object?> { ["id"] = id }));
                void Written() => Assert.Single(writer.ExecuteQuery("SELECT 1").Rows);

                writer.ExecuteNonQuery("CREATE TABLE Later (Id LONG PRIMARY KEY)");
                writer.ExecuteNonQuery("INSERT INTO Later (Id) VALUES (1)");
                Written();
                NotFound(1);
                writer.ExecuteNonQuery("INSERT INTO Later (Id) VALUES (2)");
                Written();
                NotFound(2);
                writer.ExecuteNonQuery("DROP TABLE Later");
                NotFound(1);
                writer.ExecuteNonQuery("CREATE TABLE Later (Id TEXT(20) PRIMARY KEY)");
                writer.ExecuteNonQuery("INSERT INTO Later (Id) VALUES ('changed')");
                Written();
                NotFound("changed");
                LibRed.Core.Tests.TestDatabases.AwaitPoll(() => readerDb.Catalog.FindTable("Later") is not null);
                var polled = reader.ExecuteQuery(sql, new Dictionary<string, object?> { ["id"] = "changed" });
                Assert.Equal(typeof(string), polled.ColumnTypes.Single());
                Assert.Equal("changed", polled.Rows.Single()[0]);
                return;
            }

            writer.ExecuteNonQuery("CREATE TABLE Later (Id LONG PRIMARY KEY)");
            // Each INSERT, a statement on its own, waits to be written, and the other connection reads it once it is in
            // the file: about 500 ms after it, or sooner when the writing connection runs its next statement, which
            // writes what waits first, as here (ACE 16, measured, these statements: the batches 508–514 ms after; a
            // SELECT 1 on the writing connection wrote the batch as it began). locking.md §8.2.
            writer.ExecuteNonQuery("INSERT INTO Later (Id) VALUES (1)");
            Assert.Single(writer.ExecuteQuery("SELECT 1").Rows);
            LibRed.Core.Tests.TestDatabases.AssertNothingWaits(writerDb);   // written: the file has it
            Assert.Equal(1, reader.ExecuteQuery(sql, new Dictionary<string, object?> { ["id"] = 1 }).Rows.Single()[0]);

            writer.ExecuteNonQuery("INSERT INTO Later (Id) VALUES (2)");
            Assert.Single(writer.ExecuteQuery("SELECT 1").Rows);
            LibRed.Core.Tests.TestDatabases.AssertNothingWaits(writerDb);   // written: the file has it
            Assert.Equal(2, reader.ExecuteQuery(sql, new Dictionary<string, object?> { ["id"] = 2 }).Rows.Single()[0]);

            writer.ExecuteNonQuery("DROP TABLE Later");
            Assert.ThrowsAny<Exception>(() => reader.ExecuteQuery(sql, new Dictionary<string, object?> { ["id"] = 1 }));

            writer.ExecuteNonQuery("CREATE TABLE Later (Id TEXT(20) PRIMARY KEY)");
            writer.ExecuteNonQuery("INSERT INTO Later (Id) VALUES ('changed')");
            Assert.Single(writer.ExecuteQuery("SELECT 1").Rows);
            LibRed.Core.Tests.TestDatabases.AssertNothingWaits(writerDb);   // written: the file has it
            var result = reader.ExecuteQuery(sql, new Dictionary<string, object?> { ["id"] = "changed" });
            Assert.Equal(typeof(string), result.ColumnTypes.Single());
            Assert.Equal("changed", result.Rows.Single()[0]);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void Table_metadata_follows_other_handle_writes_and_local_rollback()
    {
        string path = Fresh("schema-data-");
        try
        {
            using var writerDb = JetDatabase.Open(path, JetOpenMode.Default);
            using var readerDb = JetDatabase.Open(path, JetOpenMode.Default);
            var writer = new QueryEngine(writerDb);
            writer.ExecuteNonQuery("CREATE TABLE CounterShape (Id COUNTER PRIMARY KEY, V LONG DEFAULT 7)");
            // A Jet user has the catalog, and a definition page it has read, as it read them until its poll has seen
            // the other's slot move (Binder_schemas_reuse_ddl_across_row_writes_and_follow_alter_and_rollback).
            bool user = readerDb.Channel.UserNumber is not null;
            if (user) LibRed.Core.Tests.TestDatabases.AwaitPoll(() => readerDb.Catalog.FindTable("CounterShape") is not null);
            var before = readerDb.Catalog.FindTable("CounterShape")!;
            Assert.Equal(0, before.RowCount);
            Assert.Equal(1, before.RequireColumn("Id").Seed);
            Assert.Equal("7", before.RequireColumn("V").DefaultValue);

            writer.ExecuteNonQuery("INSERT INTO CounterShape (V) VALUES (1)");
            // The INSERT waits to be written, and the other connection reads it once it is in the file: about 500 ms
            // after it, or sooner when the writing connection runs its next statement, as here (ACE 16, measured, this
            // table: the batch 509 ms after; a SELECT 1 on the writing connection wrote it as it began). locking.md §8.2.
            Assert.Single(writer.ExecuteQuery("SELECT 1").Rows);
            LibRed.Core.Tests.TestDatabases.AssertNothingWaits(writerDb);   // written: the file has it
            if (user) LibRed.Core.Tests.TestDatabases.AwaitPoll(() => readerDb.Catalog.FindTable("CounterShape")!.RowCount == 1);
            var after = readerDb.Catalog.FindTable("CounterShape")!;
            Assert.Equal(1, after.RowCount);
            Assert.Equal(2, after.RequireColumn("Id").Seed);
            Assert.Equal("7", after.RequireColumn("V").DefaultValue);
            Assert.Equal(1, after.Indexes.Single().UniqueEntryCount);
            Assert.Equal(0, before.Indexes.Single().UniqueEntryCount);
            Assert.Same(after.RequireColumn("Id"), after.Indexes.Single().Columns.Single().Column);
            Assert.NotSame(before.RequireColumn("V"), after.RequireColumn("V"));
            Assert.Equal(0, before.RowCount);
            Assert.Equal(1, before.RequireColumn("Id").Seed);

            writerDb.BeginTransaction();
            writer.ExecuteNonQuery("INSERT INTO CounterShape (V) VALUES (2)");
            Assert.Equal(2, writerDb.Catalog.FindTable("CounterShape")!.RowCount);
            Assert.Equal(1, readerDb.Catalog.FindTable("CounterShape")!.RowCount);
            writerDb.Rollback();
            Assert.Equal(1, writerDb.Catalog.FindTable("CounterShape")!.RowCount);
            Assert.Equal(1, readerDb.Catalog.FindTable("CounterShape")!.RowCount);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void A_catalog_row_write_refreshes_a_kept_definition_without_a_ddl_notification()
    {
        string path = Fresh("schema-row-");
        try
        {
            using var writer = JetDatabase.Open(path, JetOpenMode.Default);
            using var reader = JetDatabase.Open(path, JetOpenMode.Default);
            var before = reader.Catalog.FindTable("Orders")!;
            Assert.False(before.IsSystem);

            var objects = writer.OpenTable("MSysObjects");
            int name = objects.Definition.RequireColumn("Name").Index;
            int flags = objects.Definition.RequireColumn("Flags").Index;
            var row = objects.Rows().WithIds().Single(r => Equals(r.Values[name], "Orders"));
            row.Values[flags] = (int)row.Values[flags]! | (int)LibRed.Formats.ObjectAttributes.Hidden;
            objects.Update(row.Id, row.Values, new HashSet<int> { flags });
            // A row written through the Core API with no transaction open is a recordset's Update: it waits to be
            // written, and the other connection reads it once it is in the file — about 500 ms after it, or sooner when
            // its connection next opens a table to read, as here (ACE 16, measured through DAO: the Update's batch
            // 512–530 ms after; OpenRecordset wrote the waiting batch before its own first lock). locking.md §8.2.
            Assert.Single(objects.Rows(), r => Equals(r[name], "Orders"));
            LibRed.Core.Tests.TestDatabases.AssertNothingWaits(writer);   // written: the file has it

            // A Jet user has the catalog row's page as it read it until its poll has seen the other's slot move.
            if (reader.Channel.UserNumber is not null)
                LibRed.Core.Tests.TestDatabases.AwaitPoll(() => reader.Catalog.FindTable("Orders")!.IsSystem);
            Assert.True(reader.Catalog.FindTable("Orders")!.IsSystem);
            Assert.False(before.IsSystem);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    private const string JetUserOnly = "Only a Jet user keeps a cache of its own, and Jet users are on Windows.";

    private static void NotAValidBookmark(Action statement) =>
        Assert.Equal("Not a valid bookmark.", Assert.Throws<InvalidOperationException>(statement).Message);

    // ACE 16, measured, these statements, two connections of one process, the first having read T: after the other's
    // CREATE INDEX every SELECT, UPDATE and DELETE of the table fails with 3159 until the first's poll, and an INSERT
    // goes ahead and writes the new index too.
    [Fact]
    public void A_table_another_connection_gave_an_index_is_refused_until_the_poll()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), JetUserOnly);
        string path = Fresh("schema-index-");
        try
        {
            using var mainDb = JetDatabase.Open(path, JetOpenMode.Default);
            var main = new QueryEngine(mainDb);
            main.ExecuteNonQuery("CREATE TABLE T (Id LONG CONSTRAINT pkT PRIMARY KEY, A LONG, N TEXT(20))");
            for (int i = 1; i <= 5; i++) main.ExecuteNonQuery($"INSERT INTO T (Id, A, N) VALUES ({i}, {i}0, 'n{i}')");
            Assert.Single(main.ExecuteQuery("SELECT 1").Rows);   // written: the file has them
            using var firstDb = JetDatabase.Open(path, JetOpenMode.Default);
            var first = new QueryEngine(firstDb);
            Assert.Equal(5, first.ExecuteQuery("SELECT Id, A, N FROM T ORDER BY Id").Rows.Count());

            main.ExecuteNonQuery("CREATE INDEX ixA ON T (A)");

            NotAValidBookmark(() => first.ExecuteQuery("SELECT Id FROM T WHERE Id = 1").Rows.Count());
            NotAValidBookmark(() => first.ExecuteQuery("SELECT Id FROM T").Rows.Count());
            NotAValidBookmark(() => first.ExecuteQuery("SELECT COUNT(*) FROM T").Rows.Count());
            NotAValidBookmark(() => first.ExecuteQuery("SELECT A FROM T WHERE A = 10").Rows.Count());
            NotAValidBookmark(() => first.ExecuteNonQuery("UPDATE T SET N = 'u' WHERE Id = 1"));
            NotAValidBookmark(() => first.ExecuteNonQuery("UPDATE T SET N = 'v'"));
            NotAValidBookmark(() => first.ExecuteNonQuery("DELETE FROM T WHERE Id = 2"));
            NotAValidBookmark(() => first.ExecuteNonQuery("DELETE FROM T WHERE A = 30"));
            Assert.Equal(1, first.ExecuteNonQuery("INSERT INTO T (Id, A, N) VALUES (7, 70, 'n7')"));
            NotAValidBookmark(() => first.ExecuteQuery("SELECT Id FROM T WHERE Id = 1").Rows.Count());
            NotAValidBookmark(() => first.ExecuteNonQuery("UPDATE T SET N = 'w' WHERE Id = 1"));

            LibRed.Core.Tests.TestDatabases.Poll(firstDb);
            Assert.Equal(1, first.ExecuteQuery("SELECT Id FROM T WHERE Id = 1").Rows.Single()[0]);
            Assert.Equal(1, first.ExecuteNonQuery("UPDATE T SET N = 'x' WHERE Id = 1"));
            Assert.Equal(["1,10,x", "2,20,n2", "3,30,n3", "4,40,n4", "5,50,n5", "7,70,n7"],
                first.ExecuteQuery("SELECT Id, A, N FROM T ORDER BY Id").Rows.Select(r => string.Join(",", r)).ToArray());
            Assert.Equal(70, first.ExecuteQuery("SELECT A FROM T WHERE A = 70").Rows.Single()[0]);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // ACE 16, measured, these statements, two connections of one process: a table the first had not read is read as
    // the file has it; the first's own CREATE TABLE leaves T refused, and so does its INSERT into T; its own CREATE
    // INDEX on T ends the refusal.
    [Fact]
    public void A_table_refused_for_its_new_index_is_read_again_after_the_connections_own_index_on_it()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), JetUserOnly);
        string path = Fresh("schema-index-");
        try
        {
            using var mainDb = JetDatabase.Open(path, JetOpenMode.Default);
            var main = new QueryEngine(mainDb);
            main.ExecuteNonQuery("CREATE TABLE T (Id LONG CONSTRAINT pkT PRIMARY KEY, A LONG, N TEXT(20))");
            main.ExecuteNonQuery("CREATE TABLE U (Id LONG CONSTRAINT pkU PRIMARY KEY, A LONG)");
            main.ExecuteNonQuery("INSERT INTO T (Id, A, N) VALUES (1, 10, 'n1')");
            main.ExecuteNonQuery("INSERT INTO U (Id, A) VALUES (1, 10)");
            Assert.Single(main.ExecuteQuery("SELECT 1").Rows);   // written: the file has them
            using var firstDb = JetDatabase.Open(path, JetOpenMode.Default);
            var first = new QueryEngine(firstDb);
            Assert.Single(first.ExecuteQuery("SELECT Id FROM T").Rows);

            main.ExecuteNonQuery("CREATE INDEX ixA ON T (A)");
            main.ExecuteNonQuery("CREATE INDEX ixUA ON U (A)");

            Assert.Single(first.ExecuteQuery("SELECT Id FROM U").Rows);
            NotAValidBookmark(() => first.ExecuteQuery("SELECT Id FROM T").Rows.Count());
            first.ExecuteNonQuery("CREATE TABLE Z (Id LONG)");
            NotAValidBookmark(() => first.ExecuteQuery("SELECT Id FROM T").Rows.Count());
            Assert.Equal(1, first.ExecuteNonQuery("INSERT INTO T (Id, A, N) VALUES (2, 20, 'n2')"));
            NotAValidBookmark(() => first.ExecuteQuery("SELECT Id FROM T").Rows.Count());
            first.ExecuteNonQuery("CREATE INDEX ixN ON T (N)");
            Assert.Equal(2, first.ExecuteQuery("SELECT Id FROM T").Rows.Count());
            Assert.Equal(1, first.ExecuteNonQuery("UPDATE T SET N = 'u' WHERE Id = 1"));

            LibRed.Core.Tests.TestDatabases.Poll(firstDb);
            Assert.Equal(["1,10,u", "2,20,n2"],
                first.ExecuteQuery("SELECT Id, A, N FROM T ORDER BY Id").Rows.Select(r => string.Join(",", r)).ToArray());
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // ACE 16, measured, these statements, two connections of one process, the first having read all four tables: a
    // relationship the other adds refuses the child, which gained an index, and not the parent, which gained none; the
    // child's INSERT goes ahead and is held to the relationship; a table that lost an index, and one that gained a
    // column, are read and written as the file has them.
    [Fact]
    public void Only_a_table_that_gained_an_index_is_refused_after_another_connections_design_change()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), JetUserOnly);
        string path = Fresh("schema-index-");
        try
        {
            using var mainDb = JetDatabase.Open(path, JetOpenMode.Default);
            var main = new QueryEngine(mainDb);
            main.ExecuteNonQuery("CREATE TABLE P (Id LONG CONSTRAINT pkP PRIMARY KEY, A LONG)");
            main.ExecuteNonQuery("CREATE TABLE C (Id LONG CONSTRAINT pkC PRIMARY KEY, Pid LONG)");
            main.ExecuteNonQuery("CREATE TABLE D (Id LONG CONSTRAINT pkD PRIMARY KEY, A LONG)");
            main.ExecuteNonQuery("CREATE INDEX ixD ON D (A)");
            main.ExecuteNonQuery("CREATE TABLE E (Id LONG CONSTRAINT pkE PRIMARY KEY, A LONG)");
            main.ExecuteNonQuery("INSERT INTO P (Id, A) VALUES (1, 10)");
            main.ExecuteNonQuery("INSERT INTO C (Id, Pid) VALUES (1, 1)");
            main.ExecuteNonQuery("INSERT INTO D (Id, A) VALUES (1, 10)");
            main.ExecuteNonQuery("INSERT INTO E (Id, A) VALUES (1, 10)");
            Assert.Single(main.ExecuteQuery("SELECT 1").Rows);   // written: the file has them
            using var firstDb = JetDatabase.Open(path, JetOpenMode.Default);
            var first = new QueryEngine(firstDb);
            foreach (string table in (string[])["P", "C", "D", "E"])
                Assert.Single(first.ExecuteQuery($"SELECT Id FROM {table}").Rows);

            main.ExecuteNonQuery("ALTER TABLE C ADD CONSTRAINT fkC FOREIGN KEY (Pid) REFERENCES P (Id)");
            main.ExecuteNonQuery("DROP INDEX ixD ON D");
            main.ExecuteNonQuery("ALTER TABLE E ADD COLUMN X LONG");

            Assert.Single(first.ExecuteQuery("SELECT Id FROM P").Rows);
            Assert.Equal(1, first.ExecuteNonQuery("UPDATE P SET A = 11 WHERE Id = 1"));
            NotAValidBookmark(() => first.ExecuteQuery("SELECT Id FROM C").Rows.Count());
            NotAValidBookmark(() => first.ExecuteNonQuery("UPDATE C SET Pid = 1 WHERE Id = 1"));
            Assert.Equal(1, first.ExecuteNonQuery("INSERT INTO C (Id, Pid) VALUES (2, 1)"));
            Assert.Throws<InvalidOperationException>(() => first.ExecuteNonQuery("INSERT INTO C (Id, Pid) VALUES (3, 9)"));
            Assert.Single(first.ExecuteQuery("SELECT Id FROM D").Rows);
            Assert.Equal(10, first.ExecuteQuery("SELECT A FROM D WHERE A = 10").Rows.Single()[0]);
            Assert.Equal(1, first.ExecuteNonQuery("UPDATE D SET A = 11 WHERE Id = 1"));
            Assert.Equal(1, first.ExecuteNonQuery("DELETE FROM D WHERE Id = 1"));
            Assert.Equal([1, 10, null], first.ExecuteQuery("SELECT * FROM E").Rows.Single());
            Assert.Equal(1, first.ExecuteNonQuery("UPDATE E SET A = 11 WHERE Id = 1"));
            Assert.Equal(1, first.ExecuteNonQuery("DELETE FROM E WHERE Id = 1"));

            LibRed.Core.Tests.TestDatabases.Poll(firstDb);
            Assert.Single(first.ExecuteQuery("SELECT Id FROM P").Rows);
            Assert.Equal(["1,1", "2,1"],
                first.ExecuteQuery("SELECT Id, Pid FROM C").Rows.Select(r => string.Join(",", r)).ToArray());
            Assert.Empty(first.ExecuteQuery("SELECT Id FROM D").Rows);
            Assert.Empty(first.ExecuteQuery("SELECT * FROM E").Rows);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // ACE 16, measured, these statements, two connections of one process, the first having read T: a table the other
    // created is no INSERT's target (3192), and its name is taken to a CREATE TABLE (3010), which reads the catalog's
    // index under its lock; a column the other added counts for an INSERT with no column list (3346) and is in a
    // SELECT *.
    [Fact]
    public void A_name_and_a_column_another_connection_added_are_met_before_the_poll()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), JetUserOnly);
        string path = Fresh("schema-added-");
        try
        {
            using var mainDb = JetDatabase.Open(path, JetOpenMode.Default);
            var main = new QueryEngine(mainDb);
            main.ExecuteNonQuery("CREATE TABLE T (Id LONG CONSTRAINT pkT PRIMARY KEY, A LONG, N TEXT(20))");
            main.ExecuteNonQuery("INSERT INTO T (Id, A, N) VALUES (1, 10, 'n1')");
            Assert.Single(main.ExecuteQuery("SELECT 1").Rows);   // written: the file has it
            using var firstDb = JetDatabase.Open(path, JetOpenMode.Default);
            var first = new QueryEngine(firstDb);
            Assert.Single(first.ExecuteQuery("SELECT Id, A, N FROM T ORDER BY Id").Rows);

            main.ExecuteNonQuery("CREATE TABLE Made (Id LONG)");
            Assert.Equal("Could not find output table 'Made'.",
                Assert.Throws<InvalidOperationException>(() => first.ExecuteNonQuery("INSERT INTO Made (Id) VALUES (1)")).Message);
            Assert.Equal("Table 'Made' already exists.",
                Assert.Throws<SchemaObjectExistsException>(() => first.ExecuteNonQuery("CREATE TABLE Made (Id LONG)")).Message);

            main.ExecuteNonQuery("ALTER TABLE T ADD COLUMN X LONG");
            Assert.Equal("Number of query values and destination fields are not the same.",
                Assert.Throws<InvalidOperationException>(() => first.ExecuteNonQuery("INSERT INTO T VALUES (6, 60, 'n6')")).Message);
            Assert.Equal([1, 10, "n1", null], first.ExecuteQuery("SELECT * FROM T WHERE Id = 1").Rows.Single());
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    private static string Fresh(string prefix) =>
        TemporaryDatabase.CopyPath(Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), prefix);
}
