using LibRed.Sql.Ast;
using LibRed.Sql.Parsing;
using Xunit;

namespace LibRed.Engine.Tests;

// Step 1 of ALTER TABLE: parsing only. Each Access ALTER TABLE form maps to the right AST action; execution
// of each action follows in its own step.
public class AlterTableParsingTests
{
    private static AlterTableStatement Parse(string sql)
        => Assert.IsType<AlterTableStatement>(new AntlrSqlParser().ParseStatement(sql));

    [Fact]
    public void Add_column_with_and_without_the_column_keyword()
    {
        var a = Assert.IsType<AddColumnAction>(Parse("ALTER TABLE Employees ADD COLUMN Notes TEXT(25)").Action);
        Assert.Equal("Notes", a.Column.Name);
        Assert.Equal("TEXT", a.Column.TypeName, ignoreCase: true);
        Assert.Equal(25, a.Column.Size);

        // EF omits the COLUMN keyword.
        var b = Assert.IsType<AddColumnAction>(Parse("ALTER TABLE `People` ADD `Alias` LONGCHAR NOT NULL").Action);
        Assert.Equal("Alias", b.Column.Name);
        Assert.True(b.Column.NotNull);
    }

    [Fact]
    public void Add_foreign_key_constraint()
    {
        var a = Assert.IsType<AddForeignKeyAction>(Parse(
            "ALTER TABLE `Products` ADD CONSTRAINT `FK_Products_Categories` " +
            "FOREIGN KEY (`CategoryID`) REFERENCES `Categories` (`CategoryID`)").Action);
        Assert.Equal("FK_Products_Categories", a.ForeignKey.Name);
        Assert.Equal(["CategoryID"], a.ForeignKey.Columns);
        Assert.Equal("Categories", a.ForeignKey.ReferencedTable);
        Assert.Equal(["CategoryID"], a.ForeignKey.ReferencedColumns);
    }

    [Fact]
    public void Add_primary_key_and_unique_constraints()
    {
        var pk = Assert.IsType<AddPrimaryKeyAction>(Parse(
            "ALTER TABLE `Orders` ADD CONSTRAINT `PK_Orders` PRIMARY KEY (`OrderID`)").Action);
        Assert.Equal("PK_Orders", pk.Name);
        Assert.Equal(["OrderID"], pk.Columns);

        var uq = Assert.IsType<AddUniqueAction>(Parse(
            "ALTER TABLE `Customers` ADD CONSTRAINT `UQ_Email` UNIQUE (`Email`)").Action);
        Assert.Equal("UQ_Email", uq.Unique.Name);
        Assert.Equal(["Email"], uq.Unique.Columns);
    }

    [Fact]
    public void Alter_column_changes_type()
    {
        var a = Assert.IsType<AlterColumnAction>(Parse("ALTER TABLE Employees ALTER COLUMN ZipCode TEXT(10)").Action);
        Assert.Equal("ZipCode", a.Field);
        Assert.Equal("TEXT", a.TypeName, ignoreCase: true);
        Assert.Equal(10, a.Size);
    }

    private const string FieldDefinition = "Syntax error in field definition.";
    private const string ConstraintClause = "Syntax error in CONSTRAINT clause.";
    private const string CreateTable = "Syntax error in CREATE TABLE statement.";
    private const string AlterTable = "Syntax error in ALTER TABLE statement.";

    // A column's NULL / NOT NULL / DEFAULT placements in CREATE TABLE, ADD COLUMN and ALTER COLUMN, each refused with
    // ACE's message or taken (null) as ACE takes it (verified vs ACE, each statement).
    [Theory]
    [InlineData("DEFAULT 'x' NULL", CreateTable, null, AlterTable)]
    [InlineData("NULL DEFAULT 'x' NULL", CreateTable, null, AlterTable)]
    [InlineData("DEFAULT 'x' NOT NULL NULL", CreateTable, null, AlterTable)]
    [InlineData("DEFAULT 'x' NULL NULL", CreateTable, AlterTable, AlterTable)]
    [InlineData("DEFAULT 'x' NULL NOT NULL", CreateTable, AlterTable, AlterTable)]
    [InlineData("NULL NOT NULL", FieldDefinition, FieldDefinition, FieldDefinition)]
    [InlineData("NOT NULL NULL", FieldDefinition, FieldDefinition, FieldDefinition)]
    [InlineData("NULL NULL", FieldDefinition, FieldDefinition, FieldDefinition)]
    [InlineData("NOT NULL NOT NULL", FieldDefinition, FieldDefinition, FieldDefinition)]
    [InlineData("NOT NULL DEFAULT 'x' NOT NULL", ConstraintClause, ConstraintClause, ConstraintClause)]
    [InlineData("DEFAULT 'x' NOT NULL NOT NULL", ConstraintClause, ConstraintClause, ConstraintClause)]
    [InlineData("NULL DEFAULT 'x' NOT NULL", null, null, null)]
    public void Column_constraints_are_refused_where_ace_refuses_them(string constraints, string? create, string? add, string? alter)
    {
        var parser = new AntlrSqlParser();
        foreach ((string sql, string? message) in new[]
                 {
                     ($"CREATE TABLE T (Id LONG, V TEXT(10) {constraints})", create),
                     ($"ALTER TABLE T ADD COLUMN V TEXT(10) {constraints}", add),
                     ($"ALTER TABLE T ALTER COLUMN V TEXT(10) {constraints}", alter),
                 })
        {
            if (message is null) parser.ParseStatement(sql);
            else Assert.Equal(message, Assert.Throws<SqlParseException>(() => parser.ParseStatement(sql)).Message);
        }
    }

    // Of two DEFAULTs the last value is kept, in the first one's place; NOT NULL ahead of that place comes first
    // (verified vs ACE).
    [Fact]
    public void Column_constraints_keep_the_last_default_and_the_written_order()
    {
        var add = Assert.IsType<AddColumnAction>(Parse("ALTER TABLE T ADD COLUMN V TEXT(10) NOT NULL DEFAULT 'x' DEFAULT 'y'").Action);
        Assert.Equal("'y'", add.Column.Default);
        Assert.True(add.Column.RequiredFirst);
        var between = Assert.IsType<AddColumnAction>(Parse("ALTER TABLE T ADD COLUMN V TEXT(10) DEFAULT 'a' NOT NULL DEFAULT 'b'").Action);
        Assert.Equal("'b'", between.Column.Default);
        Assert.False(between.Column.RequiredFirst);
        var alter = Assert.IsType<AlterColumnAction>(Parse("ALTER TABLE T ALTER COLUMN V TEXT(10) DEFAULT 'x' DEFAULT 'y' NOT NULL").Action);
        Assert.Equal("'y'", alter.Default);
        Assert.False(alter.RequiredFirst);
    }

    [Fact]
    public void Alter_column_takes_null_only_before_a_default()
    {
        Assert.True(Assert.IsType<AlterColumnAction>(Parse("ALTER TABLE T ALTER COLUMN V TEXT(10) NULL DEFAULT 'x' NOT NULL").Action).NotNull);
        Assert.Equal(false, Assert.IsType<AlterColumnAction>(Parse("ALTER TABLE T ALTER COLUMN V TEXT(10) NULL DEFAULT 'x'").Action).NotNull);
        Assert.True(Assert.IsType<AlterColumnAction>(Parse("ALTER TABLE T ALTER COLUMN V TEXT(10) NOT NULL DEFAULT 'x'").Action).RequiredFirst);
        Assert.False(Assert.IsType<AlterColumnAction>(Parse("ALTER TABLE T ALTER COLUMN V TEXT(10) DEFAULT 'x' NOT NULL").Action).RequiredFirst);
    }

    [Fact]
    public void Drop_column_and_drop_constraint()
    {
        var dc = Assert.IsType<DropColumnAction>(Parse("ALTER TABLE Employees DROP COLUMN Notes").Action);
        Assert.Equal("Notes", dc.Field);

        var dk = Assert.IsType<DropConstraintAction>(Parse("ALTER TABLE `Products` DROP CONSTRAINT `FK_Products_Categories`").Action);
        Assert.Equal("FK_Products_Categories", dk.Name);
    }

    // The three renames are one ALTER TABLE family, so the table is always the statement's subject. These are
    // the exact forms JetMigrationsSqlGenerator emits for Rename{Table,Column,Index}Operation.
    [Fact]
    public void Rename_table_column_and_index()
    {
        var t = Parse("ALTER TABLE `People` RENAME TO `Person`");
        Assert.Equal("People", t.Table);
        Assert.Equal("Person", Assert.IsType<RenameTableAction>(t.Action).NewName);

        var c = Parse("ALTER TABLE `Table1` RENAME COLUMN `Foo` TO `Bar`");
        Assert.Equal("Table1", c.Table);
        var rc = Assert.IsType<RenameColumnAction>(c.Action);
        Assert.Equal("Foo", rc.Field);
        Assert.Equal("Bar", rc.NewName);

        var i = Parse("ALTER TABLE `Orders` RENAME INDEX `IX_Old` TO `IX_New`");
        Assert.Equal("Orders", i.Table);
        var ri = Assert.IsType<RenameIndexAction>(i.Action);
        Assert.Equal("IX_Old", ri.Index);
        Assert.Equal("IX_New", ri.NewName);
    }

    // Undelimited and bracket-delimited identifiers parse the same way (EF always backticks, but hand-written
    // and ADOX-style SQL uses these), and the keywords are case-insensitive like the rest of the grammar.
    [Fact]
    public void Rename_accepts_bare_and_bracketed_identifiers_and_is_case_insensitive()
    {
        Assert.Equal("Person", Assert.IsType<RenameTableAction>(Parse("alter table People rename to Person").Action).NewName);

        var rc = Assert.IsType<RenameColumnAction>(Parse("ALTER TABLE [Table1] Rename Column [Foo] To [Bar]").Action);
        Assert.Equal("Foo", rc.Field);
        Assert.Equal("Bar", rc.NewName);
    }
}
