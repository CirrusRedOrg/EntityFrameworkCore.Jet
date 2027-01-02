using LibRed;
using LibRed.Catalog;
using LibRed.Engine;
using Xunit;

namespace LibRed.Engine.Tests;

public class ForeignKeyDdlTests
{
    // CREATE TABLE with an inline FOREIGN KEY (the shape EF Core emits) persists the relationship to
    // MSysRelationships and a child-side index, enforces referential integrity on insert, and both
    // survive a reopen.
    [Fact]
    public void Foreign_key_persists_enforces_and_round_trips()
    {
        string path = TemporaryDatabase.CopyPath(Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "fk-");
        try
        {
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                var engine = new QueryEngine(db);
                engine.ExecuteNonQuery("CREATE TABLE `Parent` (`Id` INTEGER PRIMARY KEY, `Name` VARCHAR(50))");
                engine.ExecuteNonQuery(
                    "CREATE TABLE `Child` (`Id` INTEGER PRIMARY KEY, `ParentId` INTEGER, " +
                    "CONSTRAINT `FK_Child_Parent` FOREIGN KEY (`ParentId`) REFERENCES `Parent` (`Id`) ON DELETE CASCADE)");

                engine.ExecuteNonQuery("INSERT INTO `Parent` (`Id`, `Name`) VALUES (1, 'p1')");
                engine.ExecuteNonQuery("INSERT INTO `Child` (`Id`, `ParentId`) VALUES (1, 1)");    // valid
                engine.ExecuteNonQuery("INSERT INTO `Child` (`Id`, `ParentId`) VALUES (2, NULL)");  // null FK: allowed

                // Orphan reference is rejected.
                AssertForeignKeyViolation(engine,
                    "INSERT INTO `Child` (`Id`, `ParentId`) VALUES (3, 99)", "FK_Child_Parent", "Parent");

                // So is moving a child to one, and the message names the statement that did it.
                var moved = Assert.Throws<InvalidOperationException>(
                    () => engine.ExecuteNonQuery("UPDATE `Child` SET `ParentId` = 99 WHERE `Id` = 1"));
                Assert.Contains("UPDATE of 'Child' violates foreign key 'FK_Child_Parent'", moved.Message, StringComparison.Ordinal);
            }

            using (var db = JetDatabase.Open(path))
            {
                ForeignKey fk = db.Catalog.Relationships.Single(r => r.Name == "FK_Child_Parent");
                Assert.Equal("Child", fk.Table);
                Assert.Equal("Parent", fk.ReferencedTable);
                Assert.Equal(("ParentId", "Id"), fk.Columns.Single());
                Assert.True(fk.IsEnforced);
                Assert.True(fk.CascadeDelete);
                Assert.False(fk.CascadeUpdate);

                // The child has a non-unique index on the FK column.
                var child = db.Catalog.FindTable("Child")!;
                Assert.Contains(child.Indexes, ix => !ix.IsPrimaryKey && ix.Columns.Any(c => c.Column.Name == "ParentId"));

                // Only the two valid rows were committed.
                Assert.Equal(2, new QueryEngine(db).ExecuteQuery("SELECT `Id` FROM `Child`").Rows.Count());
            }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // The column-level (single-field) REFERENCES form — `Pid INTEGER CONSTRAINT fk REFERENCES P (Id)` —
    // builds the same relationship as a table-level FOREIGN KEY, and enforces it.
    [Fact]
    public void Column_level_references_builds_and_enforces_the_relationship()
    {
        string path = TemporaryDatabase.CopyPath(Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "colref-");
        try
        {
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                var engine = new QueryEngine(db);
                engine.ExecuteNonQuery("CREATE TABLE `P` (`Id` INTEGER PRIMARY KEY)");
                engine.ExecuteNonQuery(
                    "CREATE TABLE `C` (`Id` INTEGER PRIMARY KEY, " +
                    "`Pid` INTEGER CONSTRAINT `FK_C_P` REFERENCES `P` (`Id`) ON DELETE CASCADE)");
                engine.ExecuteNonQuery("INSERT INTO `P` (`Id`) VALUES (1)");
                engine.ExecuteNonQuery("INSERT INTO `C` (`Id`, `Pid`) VALUES (1, 1)");
                AssertForeignKeyViolation(engine,
                    "INSERT INTO `C` (`Id`, `Pid`) VALUES (2, 42)", "FK_C_P", "P");
            }
            using (var db = JetDatabase.Open(path))
            {
                ForeignKey fk = db.Catalog.Relationships.Single(r => r.Name == "FK_C_P");
                Assert.Equal("C", fk.Table);
                Assert.Equal(("Pid", "Id"), fk.Columns.Single());
                Assert.True(fk.CascadeDelete);
            }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // Column-level and table-level UNIQUE constraints each create a unique (non-primary) index.
    [Fact]
    public void Unique_constraints_create_unique_indexes()
    {
        string path = TemporaryDatabase.CopyPath(Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "uq-");
        try
        {
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
                new QueryEngine(db).ExecuteNonQuery(
                    "CREATE TABLE `U` (`Id` INTEGER PRIMARY KEY, `Code` VARCHAR(20) UNIQUE, " +
                    "`A` INTEGER, `B` INTEGER, CONSTRAINT `UQ_AB` UNIQUE (`A`, `B`))");

            using (var db = JetDatabase.Open(path))
            {
                var u = db.Catalog.FindTable("U")!;
                Assert.Contains(u.Indexes, ix => ix.IsUnique && !ix.IsPrimaryKey
                    && ix.Columns.Select(c => c.Column.Name).SequenceEqual(["Code"]));
                Assert.Contains(u.Indexes, ix => ix.IsUnique && !ix.IsPrimaryKey
                    && ix.Columns.Select(c => c.Column.Name).SequenceEqual(["A", "B"]));
            }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A multiple-field (composite) foreign key referencing a composite primary key: persists a pair of
    // MSysRelationships rows (icolumn 0/1, ccolumn 2), a single child index over both columns, and
    // enforces both-column referential integrity.
    [Fact]
    public void Composite_foreign_key_persists_and_enforces()
    {
        string path = TemporaryDatabase.CopyPath(Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "fkcomp-");
        try
        {
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                var engine = new QueryEngine(db);
                engine.ExecuteNonQuery("CREATE TABLE `P` (`A` INTEGER, `B` INTEGER, CONSTRAINT `PK_P` PRIMARY KEY (`A`, `B`))");
                engine.ExecuteNonQuery(
                    "CREATE TABLE `C` (`Id` INTEGER PRIMARY KEY, `A` INTEGER, `B` INTEGER, " +
                    "CONSTRAINT `FK_C_P` FOREIGN KEY (`A`, `B`) REFERENCES `P` (`A`, `B`))");
                engine.ExecuteNonQuery("INSERT INTO `P` (`A`, `B`) VALUES (1, 2)");
                engine.ExecuteNonQuery("INSERT INTO `C` (`Id`, `A`, `B`) VALUES (1, 1, 2)");     // matches (1,2)
                AssertForeignKeyViolation(engine,                                                // (1,3) has no parent
                    "INSERT INTO `C` (`Id`, `A`, `B`) VALUES (2, 1, 3)", "FK_C_P", "P");
            }
            using (var db = JetDatabase.Open(path))
            {
                ForeignKey fk = db.Catalog.Relationships.Single(r => r.Name == "FK_C_P");
                Assert.Equal(2, fk.Columns.Count);
                Assert.Equal(("A", "A"), fk.Columns[0]);
                Assert.Equal(("B", "B"), fk.Columns[1]);
                var child = db.Catalog.FindTable("C")!;
                Assert.Contains(child.Indexes, ix => !ix.IsPrimaryKey
                    && ix.Columns.Select(c => c.Column.Name).SequenceEqual(["A", "B"]));
            }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A self-referencing foreign key (as in the GearsOfWar model, a table whose FK targets itself). The
    // table is not yet in the catalog when its own FK is resolved, so this is handled inline.
    [Fact]
    public void Self_referencing_foreign_key_creates_and_enforces()
    {
        string path = TemporaryDatabase.CopyPath(Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "fkself-");
        try
        {
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                var engine = new QueryEngine(db);
                engine.ExecuteNonQuery(
                    "CREATE TABLE `Emp` (`Id` INTEGER PRIMARY KEY, `Mgr` INTEGER, " +
                    "CONSTRAINT `FK_Emp_Emp` FOREIGN KEY (`Mgr`) REFERENCES `Emp` (`Id`))");
                engine.ExecuteNonQuery("INSERT INTO `Emp` (`Id`, `Mgr`) VALUES (1, NULL)"); // top of chain
                engine.ExecuteNonQuery("INSERT INTO `Emp` (`Id`, `Mgr`) VALUES (2, 1)");    // reports to 1
                AssertForeignKeyViolation(engine,                                           // 99 doesn't exist
                    "INSERT INTO `Emp` (`Id`, `Mgr`) VALUES (3, 99)", "FK_Emp_Emp", "Emp");
            }
            using (var db = JetDatabase.Open(path))
            {
                ForeignKey fk = db.Catalog.Relationships.Single(r => r.Name == "FK_Emp_Emp");
                Assert.Equal("Emp", fk.Table);
                Assert.Equal("Emp", fk.ReferencedTable);
                Assert.Equal(("Mgr", "Id"), fk.Columns.Single());
            }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A self-reference needs a unique parent key, as a cross-table one does: here the referenced column's only
    // index is another relationship's, which is not unique, and ACE refuses the CREATE (verified).
    [Fact]
    public void Self_referencing_foreign_key_needs_a_unique_parent_index()
    {
        string path = TemporaryDatabase.CopyPath(Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "fkselfunique-");
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var engine = new QueryEngine(db);
            engine.ExecuteNonQuery("CREATE TABLE `O` (`Id` INTEGER PRIMARY KEY)");
            var error = Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery(
                "CREATE TABLE `S` (`Id` INTEGER PRIMARY KEY, `X` INTEGER, `P` INTEGER, " +
                "CONSTRAINT `G1` FOREIGN KEY (`X`) REFERENCES `O` (`Id`), " +
                "CONSTRAINT `G2` FOREIGN KEY (`P`) REFERENCES `S` (`X`))"));
            Assert.Contains("No unique index found", error.Message, StringComparison.Ordinal);
            Assert.Null(db.Catalog.FindTable("S"));
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // Access documents ON UPDATE before ON DELETE; EF Core emits only ON DELETE. The grammar accepts
    // the clauses in either order, so both cascades must round-trip regardless of ordering.
    [Fact]
    public void On_update_and_on_delete_parse_in_access_order()
    {
        string path = TemporaryDatabase.CopyPath(Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "fkord-");
        try
        {
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                var engine = new QueryEngine(db);
                engine.ExecuteNonQuery("CREATE TABLE `P` (`Id` INTEGER PRIMARY KEY)");
                engine.ExecuteNonQuery(
                    "CREATE TABLE `C` (`Id` INTEGER PRIMARY KEY, `Pid` INTEGER, " +
                    "CONSTRAINT `FK_C_P` FOREIGN KEY (`Pid`) REFERENCES `P` (`Id`) ON UPDATE CASCADE ON DELETE CASCADE)");
            }
            using (var db = JetDatabase.Open(path))
            {
                ForeignKey fk = db.Catalog.Relationships.Single(r => r.Name == "FK_C_P");
                Assert.True(fk.CascadeUpdate);
                Assert.True(fk.CascadeDelete);
            }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // Every way LibRed builds an enforced relationship leaves the child's definition with the relationship's outgoing
    // block over a real index: the block is what a child row's reference is checked by, here and in ACE.
    [Theory]
    [InlineData("CREATE TABLE C (Id LONG CONSTRAINT pkC PRIMARY KEY, Pid LONG, CONSTRAINT fk FOREIGN KEY (Pid) REFERENCES P (Id))", null)]
    [InlineData("CREATE TABLE C (Id LONG CONSTRAINT pkC PRIMARY KEY, Pid LONG CONSTRAINT fk REFERENCES P (Id))", null)]
    [InlineData("CREATE TABLE C (Id LONG CONSTRAINT pkC PRIMARY KEY, Pid LONG, CONSTRAINT fk FOREIGN KEY NO INDEX (Pid) REFERENCES P (Id))", null)]
    [InlineData("CREATE TABLE C (Id LONG CONSTRAINT pkC PRIMARY KEY, Pid LONG)", "ALTER TABLE C ADD CONSTRAINT fk FOREIGN KEY (Pid) REFERENCES P (Id)")]
    [InlineData("CREATE TABLE C (Id LONG CONSTRAINT pkC PRIMARY KEY, Pid LONG CONSTRAINT ixPid UNIQUE)", "ALTER TABLE C ADD CONSTRAINT fk FOREIGN KEY (Pid) REFERENCES P (Id)")]
    [InlineData("CREATE TABLE C (Pid LONG CONSTRAINT pkC PRIMARY KEY, Id LONG, CONSTRAINT fk FOREIGN KEY (Pid) REFERENCES P (Id))", null)]
    public void An_enforced_relationship_has_the_outgoing_block_its_childs_rows_are_checked_by(string create, string? alter)
    {
        string path = TemporaryDatabase.CopyPath(Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "fkblock-");
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            var engine = new QueryEngine(db);
            engine.ExecuteNonQuery("CREATE TABLE P (Id LONG CONSTRAINT pkP PRIMARY KEY)");
            engine.ExecuteNonQuery(create);
            engine.ExecuteNonQuery("INSERT INTO P (Id) VALUES (1)");
            engine.ExecuteNonQuery("INSERT INTO C (Id, Pid) VALUES (1, 1)");
            if (alter is not null) engine.ExecuteNonQuery(alter);

            TableDefinition child = db.Catalog.FindTable("C")!;
            Assert.True(db.Catalog.ForeignKeysOf("C").Single().IsEnforced);
            LogicalIndexDef block = child.LogicalIndexes.Single(l =>
                l.Name == "fk" && l.ForeignKeyType is Formats.ForeignKeyType.Outgoing or Formats.ForeignKeyType.OutgoingNoIndex);
            Assert.Contains(child.RealIndexes, i => i.RealIndexOrdinal == block.RealIndexOrdinal);

            AssertForeignKeyViolation(engine, "INSERT INTO C (Id, Pid) VALUES (2, 99)", "fk", "P");
            AssertForeignKeyViolation(engine, "UPDATE C SET Pid = 99 WHERE Id = 1", "fk", "P");
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    // A child row's reference is checked by the relationship's outgoing block in the child's definition, not by
    // MSysRelationships. ACE 16 (measured): with that block's relationship byte (0x0C) made 0 — a plain index's — in a
    // file whose MSysRelationships still lists the relationship as enforced, INSERT INTO C VALUES (50, 99) and
    // UPDATE C SET Pid = 98 WHERE Id = 1 each affect 1 row with no parent 99 or 98, and DELETE FROM P of a referenced
    // row is still refused (3200), the parent's incoming block standing.
    [Fact]
    public void A_childs_reference_is_checked_by_its_relationship_block_as_ACE_checks_it()
    {
        string path = TemporaryDatabase.CopyPath(Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "fknoblock-");
        try
        {
            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                var engine = new QueryEngine(db);
                engine.ExecuteNonQuery("CREATE TABLE P (Id LONG CONSTRAINT pkP PRIMARY KEY, N LONG)");
                engine.ExecuteNonQuery("CREATE TABLE C (Id LONG CONSTRAINT pkC PRIMARY KEY, Pid LONG, CONSTRAINT fkCP FOREIGN KEY (Pid) REFERENCES P (Id))");
                engine.ExecuteNonQuery("INSERT INTO P VALUES (1, 1)");
                engine.ExecuteNonQuery("INSERT INTO P VALUES (2, 2)");
                engine.ExecuteNonQuery("INSERT INTO C VALUES (1, 1)");
                AssertForeignKeyViolation(engine, "INSERT INTO C VALUES (50, 99)", "fkCP", "P");
            }
            LibRed.Core.Tests.TestDatabases.MakeRelationshipBlockPlain(path, "C", "fkCP");

            using (var db = JetDatabase.Open(path, JetOpenMode.Default))
            {
                var engine = new QueryEngine(db);
                Assert.True(db.Catalog.ForeignKeysOf("C").Single().IsEnforced);   // as MSysRelationships has it
                Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO C VALUES (50, 99)"));
                Assert.Equal(1, engine.ExecuteNonQuery("UPDATE C SET Pid = 98 WHERE Id = 1"));
                Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO C VALUES (51, 2)"));
                var refused = Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery("DELETE FROM P WHERE Id = 2"));
                Assert.Contains("includes related records", refused.Message, StringComparison.Ordinal);
            }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    private static void AssertForeignKeyViolation(
        QueryEngine engine, string sql, string constraintName, string referencedTable)
    {
        var error = Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery(sql));
        Assert.Contains(constraintName, error.Message);
        Assert.Contains($"'{referencedTable}'", error.Message);
        Assert.Contains("no matching row", error.Message, StringComparison.OrdinalIgnoreCase);
    }
}
