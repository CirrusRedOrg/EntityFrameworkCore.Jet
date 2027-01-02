using LibRed;
using LibRed.Crypto;
using LibRed.Engine;
using Xunit;

namespace LibRed.Engine.Tests;

public class ReaderWriterIsolationTests
{
    [Fact]
    public void Reader_crossing_a_multi_page_commit_sees_one_complete_generation()
        => RunCrossingCommit(password: null);

    [Fact]
    public void Encrypted_reader_crossing_a_multi_page_commit_sees_one_complete_generation()
        => RunCrossingCommit("Reader-Commit-S3cret!");

    // The isolation above is bought with a per-file scope, so it matters that the scope is SHARED for reads:
    // if it were exclusive, statement-level isolation would come at the price of serializing every reader on
    // the file. Deterministic, not timing-based — two readers must be inside their scopes at once for the
    // barrier to release, so an exclusive scope deadlocks the barrier and the wait times out.
    [Fact]
    public void Two_readers_on_one_file_are_inside_their_scopes_at_the_same_time()
    {
        string path = CreateDatabase("reader-parallel-");
        try
        {
            using var firstDb = JetDatabase.Open(path, JetOpenMode.Read);
            using var secondDb = JetDatabase.Open(path, JetOpenMode.Read);
            using var bothInside = new Barrier(2);

            bool Read(JetDatabase db) => db.ReadConsistent(() => bothInside.SignalAndWait(TimeSpan.FromSeconds(10)));

            Task<bool> first = Task.Run(() => Read(firstDb));
            Task<bool> second = Task.Run(() => Read(secondDb));

            Assert.True(Task.WaitAll([first, second], TimeSpan.FromSeconds(20)), "a reader never entered its scope");
            Assert.True(first.Result && second.Result, "the two readers did not overlap — the read scope is exclusive");
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // The other half of the contract: a writing statement's scope excludes readers for its whole duration,
    // which is what makes a multi-page write atomic to them. Sound in one direction — a correct implementation
    // always blocks, so only a regression can make this fail.
    [Fact]
    public void A_writer_holding_its_scope_blocks_a_reader_until_it_finishes()
    {
        string path = CreateDatabase("writer-excludes-");
        try
        {
            using var writerDb = JetDatabase.Open(path, JetOpenMode.Default);
            using var readerDb = JetDatabase.Open(path, JetOpenMode.Read);
            using var writerInside = new ManualResetEventSlim();
            using var releaseWriter = new ManualResetEventSlim();

            Task writer = Task.Run(() => writerDb.WriteExclusive<object?>(() =>
            {
                writerInside.Set();
                releaseWriter.Wait(TimeSpan.FromSeconds(10));
                return null;
            }));

            Assert.True(writerInside.Wait(TimeSpan.FromSeconds(10)), "the writer never entered its scope");
            Task<int> blockedReader = Task.Run(() => readerDb.ReadConsistent(() => 1));
            Assert.False(blockedReader.Wait(TimeSpan.FromMilliseconds(250)), "the reader entered while a writer held the file");

            releaseWriter.Set();
            Assert.True(Task.WaitAll([writer, blockedReader], TimeSpan.FromSeconds(10)), "the reader was not released");
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A statement misclassified as read-only that then writes cannot upgrade the shared scope. That is a bug
    // in the classification, so it must announce itself rather than surface as a bare LockRecursionException.
    [Fact]
    public void Writing_inside_a_read_scope_is_rejected_with_a_diagnosable_error()
    {
        string path = CreateDatabase("upgrade-guard-");
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var error = Assert.Throws<InvalidOperationException>(
                () => db.ReadConsistent(() => db.WriteExclusive(() => 0)));
            Assert.Contains("exclusive scope", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void Preloaded_reader_cache_sees_committed_multi_page_update_but_not_uncommitted_pages()
    {
        string path = CreateDatabase("reader-cache-");
        try
        {
            using var writerDb = JetDatabase.Open(path, JetOpenMode.Default);
            using var readerDb = JetDatabase.Open(path, JetOpenMode.Default);
            var writer = new QueryEngine(writerDb);
            var reader = new QueryEngine(readerDb);

            AssertGeneration(reader, "old"); // preload every data/index page into the shared read path
            writer.ExecuteNonQuery("BEGIN");
            writer.ExecuteNonQuery("UPDATE IsolationRows SET ValueText = 'new'");
            AssertGeneration(reader, "old");
            writer.ExecuteNonQuery("COMMIT");
            AssertCommitRead(readerDb, reader);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // Write skew across two connections. The commit's conflict check covers the pages a transaction WROTE, and
    // a foreign-key check writes nothing — it reads the parent row. So one connection can insert a child while
    // another deletes the parent, each finding the other's precondition satisfied, and the file ends up with a
    // child referencing nothing. The insert's dependency is re-checked at commit, which is where it is caught.
    [Fact]
    public void A_child_insert_cannot_commit_after_its_parent_is_deleted_by_another_connection()
    {
        string path = CreateDatabase("write-skew-");
        try
        {
            using var childDb = JetDatabase.Open(path, JetOpenMode.Default);
            var child = new QueryEngine(childDb);

            child.ExecuteNonQuery("CREATE TABLE Parents (Id LONG PRIMARY KEY)");
            child.ExecuteNonQuery(
                "CREATE TABLE Children (Id LONG PRIMARY KEY, ParentId LONG REFERENCES Parents (Id))");
            // Connected once the tables are there: a Jet user reads the catalog as it connects, and finds a table
            // created after that only once its poll has seen the creator's slot move, as ACE's does (measured, a
            // second connection of the process: 3078 until its poll).
            using var parentDb = JetDatabase.Open(path, JetOpenMode.Default);
            var parent = new QueryEngine(parentDb);
            child.ExecuteNonQuery("INSERT INTO Parents (Id) VALUES (1)");
            child.ExecuteNonQuery("INSERT INTO Parents (Id) VALUES (2)");

            child.ExecuteNonQuery("BEGIN TRANSACTION");
            child.ExecuteNonQuery("INSERT INTO Children (Id, ParentId) VALUES (10, 1)");  // parent 1 is there

            if (childDb.Channel.UserNumber is not null)
            {
                // Two Jet users: the child's check holds the shared byte on the parents' index page until COMMIT, and the
                // other connection's DELETE — which writes that page — is refused. ACE, two OLE DB connections, this
                // sequence on these tables (measured): the DELETE fails with 3218 after about 2.2 s, and after the
                // child's COMMIT with 3200, the child row found.
                var refused = Assert.Throws<InvalidOperationException>(() => parent.ExecuteNonQuery("DELETE FROM Parents WHERE Id = 1"));
                Assert.Equal(CurrentlyLocked, refused.Message);
                child.ExecuteNonQuery("COMMIT");
                var related = Assert.Throws<InvalidOperationException>(() => parent.ExecuteNonQuery("DELETE FROM Parents WHERE Id = 1"));
                Assert.Equal(RelatedRecords("Children"), related.Message);
                Assert.Single(parent.ExecuteQuery("SELECT Id FROM Children").Rows);
                return;
            }

            parent.ExecuteNonQuery("DELETE FROM Parents WHERE Id = 1");                   // ... until now

            var conflict = Assert.Throws<InvalidOperationException>(() => child.ExecuteNonQuery("COMMIT"));
            Assert.Contains("no longer exists", conflict.Message, StringComparison.Ordinal);

            // Nothing of the transaction survived, so the file has no child row referencing the deleted parent.
            child.ExecuteNonQuery("ROLLBACK");
            Assert.Empty(parent.ExecuteQuery("SELECT Id FROM Children").Rows);

            // And the check is specific: deleting a DIFFERENT parent does not hold up the same insert.
            child.ExecuteNonQuery("BEGIN TRANSACTION");
            child.ExecuteNonQuery("INSERT INTO Children (Id, ParentId) VALUES (11, 2)");
            parent.ExecuteNonQuery("INSERT INTO Parents (Id) VALUES (3)");
            parent.ExecuteNonQuery("DELETE FROM Parents WHERE Id = 3");
            child.ExecuteNonQuery("COMMIT");
            Assert.Single(parent.ExecuteQuery("SELECT Id FROM Children").Rows);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // The same write skew from the other end: the delete found no children, and another connection's child insert
    // found the parent it had not seen deleted. The delete's dependency is re-checked at its commit.
    [Fact]
    public void A_parent_delete_cannot_commit_after_another_connection_adds_a_child_for_it()
    {
        string path = CreateDatabase("write-skew-parent-");
        try
        {
            using var parentDb = JetDatabase.Open(path, JetOpenMode.Default);
            var parent = new QueryEngine(parentDb);

            parent.ExecuteNonQuery("CREATE TABLE Parents (Id LONG PRIMARY KEY)");
            parent.ExecuteNonQuery(
                "CREATE TABLE Children (Id LONG PRIMARY KEY, ParentId LONG REFERENCES Parents (Id))");
            // Connected once the tables are there, as in the tests above.
            using var childDb = JetDatabase.Open(path, JetOpenMode.Default);
            var child = new QueryEngine(childDb);
            parent.ExecuteNonQuery("INSERT INTO Parents (Id) VALUES (1)");
            parent.ExecuteNonQuery("INSERT INTO Parents (Id) VALUES (2)");

            parent.ExecuteNonQuery("BEGIN TRANSACTION");
            parent.ExecuteNonQuery("DELETE FROM Parents WHERE Id = 1");                   // no children yet

            if (parentDb.Channel.UserNumber is not null)
            {
                // Two Jet users: the DELETE holds the parents' index page until COMMIT, and the other connection's child
                // INSERT is refused its shared byte there. ACE, two OLE DB connections, these tables (measured): the
                // INSERT fails with 3624 after about 2.2 s — for a child of the parent deleted and of another parent
                // alike — and once the DELETE has committed, an INSERT of a child of the parent left goes ahead.
                var refused = Assert.Throws<InvalidOperationException>(() => child.ExecuteNonQuery("INSERT INTO Children (Id, ParentId) VALUES (10, 1)"));
                Assert.Equal(CouldNotRead, refused.Message);
                parent.ExecuteNonQuery("COMMIT");
                child.ExecuteNonQuery("INSERT INTO Children (Id, ParentId) VALUES (11, 2)");
                Assert.Equal(2, Convert.ToInt32(parent.ExecuteQuery("SELECT Id FROM Parents").Rows.Single()[0]));
                return;
            }

            child.ExecuteNonQuery("INSERT INTO Children (Id, ParentId) VALUES (10, 1)");  // ... until now

            var conflict = Assert.Throws<InvalidOperationException>(() => parent.ExecuteNonQuery("COMMIT"));
            Assert.Contains("was added for the row", conflict.Message, StringComparison.Ordinal);

            parent.ExecuteNonQuery("ROLLBACK");
            Assert.Equal(2, child.ExecuteQuery("SELECT Id FROM Parents").Rows.Count());

            // Specific to the key: a child added for a DIFFERENT parent does not hold up the delete.
            parent.ExecuteNonQuery("BEGIN TRANSACTION");
            parent.ExecuteNonQuery("DELETE FROM Parents WHERE Id = 2");
            child.ExecuteNonQuery("INSERT INTO Children (Id, ParentId) VALUES (11, 1)");
            parent.ExecuteNonQuery("COMMIT");
            Assert.Single(child.ExecuteQuery("SELECT Id FROM Parents").Rows);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // The dependency is on the parent being needed, not on it having been checked: once the child has moved to
    // another parent, the one it was inserted against can go, and the commit has nothing to object to.
    [Fact]
    public void A_child_moved_to_another_parent_commits_after_the_first_parent_is_deleted_by_another_connection()
    {
        string path = CreateDatabase("write-skew-moved-");
        try
        {
            using var childDb = JetDatabase.Open(path, JetOpenMode.Default);
            var child = new QueryEngine(childDb);

            child.ExecuteNonQuery("CREATE TABLE Parents (Id LONG PRIMARY KEY)");
            child.ExecuteNonQuery(
                "CREATE TABLE Children (Id LONG PRIMARY KEY, ParentId LONG REFERENCES Parents (Id))");
            // Connected once the tables are there: a Jet user reads the catalog as it connects, and finds a table
            // created after that only once its poll has seen the creator's slot move, as ACE's does (measured, a
            // second connection of the process: 3078 until its poll).
            using var parentDb = JetDatabase.Open(path, JetOpenMode.Default);
            var parent = new QueryEngine(parentDb);
            child.ExecuteNonQuery("INSERT INTO Parents (Id) VALUES (1)");
            child.ExecuteNonQuery("INSERT INTO Parents (Id) VALUES (2)");

            child.ExecuteNonQuery("BEGIN TRANSACTION");
            child.ExecuteNonQuery("INSERT INTO Children (Id, ParentId) VALUES (10, 1)");
            child.ExecuteNonQuery("UPDATE Children SET ParentId = 2 WHERE Id = 10");

            if (childDb.Channel.UserNumber is not null)
            {
                // Two Jet users: both checks hold the shared byte on the parents' index page until COMMIT, and the other
                // connection's DELETE of parent 1 is refused meanwhile, and goes ahead after. ACE, two OLE DB
                // connections, this sequence on these tables (measured): 3218 after about 2.2 s, then the DELETE of one
                // row after the COMMIT.
                var refused = Assert.Throws<InvalidOperationException>(() => parent.ExecuteNonQuery("DELETE FROM Parents WHERE Id = 1"));
                Assert.Equal(CurrentlyLocked, refused.Message);
                child.ExecuteNonQuery("COMMIT");
                Assert.Equal(1, parent.ExecuteNonQuery("DELETE FROM Parents WHERE Id = 1"));
            }
            else
            {
                parent.ExecuteNonQuery("DELETE FROM Parents WHERE Id = 1");
                child.ExecuteNonQuery("COMMIT");
            }
            Assert.Equal(2, Convert.ToInt32(parent.ExecuteQuery("SELECT ParentId FROM Children").Rows.Single()[0]));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // Renaming inside the transaction changes every name the dependency was registered under — the child table,
    // its column, the parent table — but not the relationship, which still joins the same tables over the same
    // columns. The parent it relied on is still needed, so its deletion elsewhere still stops the commit.
    [Fact]
    public void A_child_insert_cannot_commit_after_its_parent_is_deleted_even_when_the_tables_were_renamed()
    {
        string path = CreateDatabase("write-skew-renamed-");
        try
        {
            using var childDb = JetDatabase.Open(path, JetOpenMode.Default);
            var child = new QueryEngine(childDb);

            child.ExecuteNonQuery("CREATE TABLE Parents (Id LONG PRIMARY KEY)");
            child.ExecuteNonQuery(
                "CREATE TABLE Children (Id LONG PRIMARY KEY, ParentId LONG REFERENCES Parents (Id))");
            // Connected once the tables are there: a Jet user reads the catalog as it connects, and finds a table
            // created after that only once its poll has seen the creator's slot move, as ACE's does (measured, a
            // second connection of the process: 3078 until its poll).
            using var parentDb = JetDatabase.Open(path, JetOpenMode.Default);
            var parent = new QueryEngine(parentDb);
            child.ExecuteNonQuery("INSERT INTO Parents (Id) VALUES (1)");

            // The child table is renamed before the row goes in, and the parent after: a transaction that has written
            // a table cannot then change its design — ACE refuses that at once with 3211, a DAO rename of Children
            // after this INSERT included, while renaming Parents after it, and Children before it, goes ahead
            // (measured; ACE's SQL has no RENAME).
            child.ExecuteNonQuery("BEGIN TRANSACTION");
            child.ExecuteNonQuery("ALTER TABLE Children RENAME TO Kids");
            child.ExecuteNonQuery("ALTER TABLE Kids RENAME COLUMN ParentId TO Pid");
            child.ExecuteNonQuery("INSERT INTO Kids (Id, Pid) VALUES (10, 1)");
            child.ExecuteNonQuery("ALTER TABLE Parents RENAME TO Folks");

            if (childDb.Channel.UserNumber is not null)
            {
                // Two Jet users: the child's design change holds Parents until it commits, and the other connection's
                // DELETE is refused its read byte — ACE's 3008, after two rounds of retries (measured for a DELETE
                // beside another connection's ALTER TABLE … ADD CONSTRAINT in an open transaction).
                var refused = Assert.Throws<InvalidOperationException>(() => parent.ExecuteNonQuery("DELETE FROM Parents WHERE Id = 1"));
                Assert.Equal(OpenedExclusively("Parents"), refused.Message);
                child.ExecuteNonQuery("COMMIT");
                // The other connection reads the table under its old name until its poll has seen the rename, and
                // under the new one from then, as ACE's does (measured, a DAO rename beside an OLE DB connection of the
                // process: the old name read the table and the new one gave 3078 until the poll, then the reverse).
                Assert.Single(parent.ExecuteQuery("SELECT Id FROM Children").Rows);
                Assert.Throws<LibRed.Sql.Binding.SqlBindException>(() => parent.ExecuteQuery("SELECT Id FROM Kids"));
                LibRed.Core.Tests.TestDatabases.AwaitPoll(() => parentDb.Catalog.FindTable("Kids") is not null);
                Assert.Single(parent.ExecuteQuery("SELECT Id FROM Kids").Rows);
                return;
            }

            parent.ExecuteNonQuery("DELETE FROM Parents WHERE Id = 1");

            var conflict = Assert.Throws<InvalidOperationException>(() => child.ExecuteNonQuery("COMMIT"));
            Assert.Contains("no longer exists", conflict.Message, StringComparison.Ordinal);
            child.ExecuteNonQuery("ROLLBACK");
            Assert.Empty(parent.ExecuteQuery("SELECT Id FROM Children").Rows);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    private const string CurrentlyLocked = "Could not update; currently locked.";
    private const string CouldNotRead = "Could not read the record; currently locked by another user.";

    private static string RelatedRecords(string table) =>
        $"The record cannot be deleted or changed because table '{table}' includes related records.";

    private static string OpenedExclusively(string table) =>
        $"The table '{table}' is already opened exclusively by another user, or it is already open through the user interface and cannot be manipulated programmatically.";

    // Adding a relationship checks the child rows already there against their parents, which is the same write
    // skew as an insert's check: nothing it read is written. ACE closes it by holding both tables exclusively
    // until the transaction ends; LibRed checks the rows again when the transaction commits. The parent goes by a
    // key UPDATE rather than a DELETE: a delete rewrites the parent TDEF's row count, and the ADD wrote that page
    // too (its incoming relationship block), so the page check alone already refuses that commit.
    [Fact]
    public void An_added_relationship_cannot_commit_after_a_parent_it_was_checked_against_is_gone()
    {
        string path = CreateDatabase("write-skew-add-");
        try
        {
            using var childDb = JetDatabase.Open(path, JetOpenMode.Default);
            var child = new QueryEngine(childDb);

            child.ExecuteNonQuery("CREATE TABLE Parents (Id LONG PRIMARY KEY)");
            child.ExecuteNonQuery("CREATE TABLE Children (Id LONG PRIMARY KEY, ParentId LONG)");
            // Connected once the tables are there, as in the tests above.
            using var parentDb = JetDatabase.Open(path, JetOpenMode.Default);
            var parent = new QueryEngine(parentDb);
            child.ExecuteNonQuery("INSERT INTO Parents (Id) VALUES (1)");
            child.ExecuteNonQuery("INSERT INTO Children (Id, ParentId) VALUES (10, 1)");

            child.ExecuteNonQuery("BEGIN TRANSACTION");
            child.ExecuteNonQuery(
                "ALTER TABLE Children ADD CONSTRAINT FK_Child FOREIGN KEY (ParentId) REFERENCES Parents (Id)");

            if (childDb.Channel.UserNumber is not null)
            {
                // Two Jet users: the ADD CONSTRAINT holds both tables until it commits, as ACE's does, and the other
                // connection's UPDATE is refused its read byte on Parents with 3008 — after about 4.4 s in ACE, this
                // sequence on these tables (measured): the two rounds of the two opens ACE makes of a table it reads.
                // LibRed opens a table once, by its owner's decision (2026-12-19), and is refused after one round.
                var wait = System.Diagnostics.Stopwatch.StartNew();
                var refused = Assert.Throws<InvalidOperationException>(() => parent.ExecuteNonQuery("UPDATE Parents SET Id = 5 WHERE Id = 1"));
                Assert.Equal(OpenedExclusively("Parents"), refused.Message);
                Assert.InRange(wait.ElapsedMilliseconds, 1900, 3800);
                child.ExecuteNonQuery("COMMIT");
                Assert.Single(childDb.Catalog.ForeignKeysOf("Children"));
                return;
            }

            parent.ExecuteNonQuery("UPDATE Parents SET Id = 5 WHERE Id = 1");

            var conflict = Assert.Throws<InvalidOperationException>(() => child.ExecuteNonQuery("COMMIT"));
            Assert.Contains("no longer exists", conflict.Message, StringComparison.Ordinal);
            child.ExecuteNonQuery("ROLLBACK");
            Assert.Empty(childDb.Catalog.ForeignKeysOf("Children"));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    private static void RunCrossingCommit(string? password)
    {
        string path = CreateDatabase("reader-crossing-");
        try
        {
            if (password is not null)
            {
                using var encrypt = JetDatabase.Open(path, JetOpenMode.ShareExclusive);
                DatabaseEncryption.SetPassword(encrypt, password, AccessEncryption.Agile);
            }

            using var writerDb = JetDatabase.Open(path, JetOpenMode.Default, password: password);
            using var readerDb = JetDatabase.Open(path, JetOpenMode.Default, password: password);
            var writer = new QueryEngine(writerDb);
            var reader = new QueryEngine(readerDb);

            AssertGeneration(reader, "old");
            writer.ExecuteNonQuery("BEGIN TRANSACTION");
            writer.ExecuteNonQuery("UPDATE IsolationRows SET ValueText = 'new'");

            using var start = new ManualResetEventSlim();
            Task commit = Task.Run(() =>
            {
                start.Set();
                writer.ExecuteNonQuery("COMMIT");
            });
            start.Wait();

            // Every SELECT is a statement-level snapshot. It may land on either side of the commit, but a
            // multi-page publish must never produce a mixture of old and new rows.
            while (!commit.IsCompleted)
                AssertSingleGeneration(reader);
            commit.GetAwaiter().GetResult();
            AssertCommitRead(readerDb, reader);
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    private static string CreateDatabase(string prefix)
    {
        string path = TemporaryDatabase.CopyPath(
            Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), prefix);
        using var db = JetDatabase.Open(path, JetOpenMode.Default);
        var engine = new QueryEngine(db);
        engine.ExecuteNonQuery("CREATE TABLE IsolationRows (Id LONG PRIMARY KEY, ValueText TEXT(200))");
        for (int i = 1; i <= 240; i++)
            engine.ExecuteNonQuery($"INSERT INTO IsolationRows (Id, ValueText) VALUES ({i}, 'old')");
        return path;
    }

    private static void AssertSingleGeneration(QueryEngine reader)
    {
        var values = reader.ExecuteQuery("SELECT ValueText FROM IsolationRows ORDER BY Id")
            .Rows.Select(row => (string)row[0]!).Distinct().ToArray();
        Assert.Single(values);
        Assert.Contains(values[0], new[] { "old", "new" });
    }

    // What a reader that has the table's pages cached reads once the writer's COMMIT has returned. A Jet user has a
    // page cache of its own and reads the commit once its poll has seen the writer's slot move, as an ACE connection
    // does, two of one process included (measured, ACE 16, this table, a second connection of the process: 'old'
    // right after the COMMIT, 'new' six seconds on). Connections that are no Jet user share one cache, and read it at
    // once.
    private static void AssertCommitRead(JetDatabase readerDb, QueryEngine reader)
    {
        if (readerDb.Channel.UserNumber is not null)
        {
            AssertGeneration(reader, "old");
            LibRed.Core.Tests.TestDatabases.AwaitPoll(() =>
                "new".Equals(reader.ExecuteQuery("SELECT ValueText FROM IsolationRows WHERE Id = 1").Rows.Single()[0]));
        }
        AssertGeneration(reader, "new");
    }

    private static void AssertGeneration(QueryEngine reader, string expected)
    {
        var values = reader.ExecuteQuery("SELECT ValueText FROM IsolationRows ORDER BY Id").Rows;
        Assert.Equal(240, values.Count());
        Assert.All(values, row => Assert.Equal(expected, row[0]));
    }
}
