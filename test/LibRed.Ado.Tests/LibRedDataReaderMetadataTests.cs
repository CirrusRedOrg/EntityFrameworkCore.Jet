using System.Data;
using System.Data.Common;
using LibRed.Data;
using Xunit;

namespace LibRed.Ado.Tests;

public class LibRedDataReaderMetadataTests
{
    private static readonly string Northwind = Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb");

    [Fact]
    public void Empty_result_preserves_declared_column_types()
    {
        using var connection = new LibRedConnection($"Data Source={Northwind}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ProductID, ProductName FROM Products WHERE ProductID < 0";

        using var reader = command.ExecuteReader();

        Assert.False(reader.HasRows);
        Assert.Equal(typeof(int), reader.GetFieldType(0));
        Assert.Equal(typeof(string), reader.GetFieldType(1));
        // The provider's name for the type, not the CLR type's: one type, one name across GetDataTypeName,
        // the column schema and the DataTypes collection. ProductName is Text(40), a variable-length column.
        Assert.Equal("Long", reader.GetDataTypeName(0));
        Assert.Equal("VarChar", reader.GetDataTypeName(1));
    }

    [Fact]
    public void GetDataTypeName_is_the_name_the_column_schema_gives()
    {
        using var connection = new LibRedConnection($"Data Source={Northwind}");
        connection.Open();
        using var command = connection.CreateCommand();
        // A fixed-width text column, a variable one, a number, a date, a currency and a computed column —
        // the fixed and variable text are the pair that used to read alike.
        command.CommandText =
            "SELECT Orders.CustomerID, Customers.CompanyName, Orders.OrderID, Orders.OrderDate, " +
            "Orders.Freight, Orders.Freight * 2 AS Doubled FROM Orders INNER JOIN Customers " +
            "ON Orders.CustomerID = Customers.CustomerID";

        using DbDataReader reader = command.ExecuteReader();
        Assert.Equal(
            ["Char", "VarChar", "Long", "DateTime", "Currency", "Currency"],
            Enumerable.Range(0, reader.FieldCount).Select(reader.GetDataTypeName));
        Assert.Equal(
            reader.GetColumnSchema().Select(c => c.DataTypeName),
            Enumerable.Range(0, reader.FieldCount).Select(reader.GetDataTypeName));
    }

    [Fact]
    public void A_result_with_nothing_described_behind_it_falls_back_to_the_clr_name()
    {
        // @@IDENTITY is session state rather than a column, so there is no stored type to name.
        using var connection = new LibRedConnection($"Data Source={Northwind}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT @@ROWCOUNT AS `Rows`";

        using var reader = command.ExecuteReader();
        Assert.Equal(nameof(Int32), reader.GetDataTypeName(0));
    }

    [Fact]
    public void First_null_result_preserves_the_declared_column_type()
    {
        string path = Path.Combine(Path.GetTempPath(), $"libred-metadata-{Guid.NewGuid():N}.accdb");
        File.Copy(Northwind, path);
        try
        {
            using var connection = new LibRedConnection($"Data Source={path}");
            connection.Open();

            using (var command = connection.CreateCommand())
            {
                command.CommandText = "CREATE TABLE T (Id LONG PRIMARY KEY, V TEXT(20))";
                command.ExecuteNonQuery();
                command.CommandText = "INSERT INTO T (Id, V) VALUES (1, NULL)";
                command.ExecuteNonQuery();
                command.CommandText = "INSERT INTO T (Id, V) VALUES (2, 'later')";
                command.ExecuteNonQuery();
                command.CommandText = "SELECT V FROM T ORDER BY Id";

                using var reader = command.ExecuteReader();
                Assert.True(reader.HasRows);
                Assert.Equal(typeof(string), reader.GetFieldType(0));
                Assert.Equal("VarChar", reader.GetDataTypeName(0));
                Assert.True(reader.Read());
                Assert.True(reader.IsDBNull(0));
                Assert.True(reader.Read());
                Assert.Equal("later", reader.GetString(0));
            }
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    // A calculated column reports the type it was declared with — a Yes/No one a Boolean, as every value it returns is,
    // and as ACE reports it (verified: its Columns rowset gives DATA_TYPE 11) — not the storage its descriptor holds.
    [Fact]
    public void A_calculated_column_reports_its_declared_type()
    {
        string path = Path.Combine(Path.GetTempPath(), $"libred-metadata-{Guid.NewGuid():N}.accdb");
        File.Copy(Northwind, path);
        try
        {
            using var connection = new LibRedConnection($"Data Source={path}");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE T (Id LONG PRIMARY KEY, A TEXT(10), B YESNO AS ([A] Like \"h*\"), L LONG AS (Len([A])))";
            command.ExecuteNonQuery();
            command.CommandText = "INSERT INTO T (Id, A) VALUES (1, 'hello')";
            command.ExecuteNonQuery();
            command.CommandText = "SELECT B, L FROM T";

            using var reader = command.ExecuteReader();
            Assert.Equal(typeof(bool), reader.GetFieldType(0));
            Assert.Equal(typeof(int), reader.GetFieldType(1));
            Assert.True(reader.Read());
            Assert.IsType<bool>(reader.GetValue(0));
            Assert.True(reader.GetBoolean(0));
            Assert.Equal(5, reader.GetInt32(1));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void Empty_computed_projection_reports_known_expression_types()
    {
        using var connection = new LibRedConnection($"Data Source={Northwind}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ProductID + 1 AS NextId, ProductName & '!' AS Label, " +
            "ProductID > 0 AS Positive FROM Products WHERE ProductID < 0";

        using var reader = command.ExecuteReader();

        Assert.False(reader.HasRows);
        Assert.Equal(typeof(int), reader.GetFieldType(0));
        Assert.Equal(typeof(string), reader.GetFieldType(1));
        Assert.Equal(typeof(bool), reader.GetFieldType(2));
    }

    /// <summary>A query whose four columns are each a different kind: a stored key column, an aliased stored
    /// column, one reached through a join, and one the query computes.</summary>
    private const string MixedProvenance =
        "SELECT o.OrderID, o.CustomerID AS Cust, c.CompanyName, o.Freight * 2 AS Doubled " +
        "FROM Orders AS o INNER JOIN Customers AS c ON o.CustomerID = c.CustomerID";

    [Fact]
    public void GetColumnSchema_traces_each_column_back_to_its_stored_column()
    {
        using var connection = new LibRedConnection($"Data Source={Northwind}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = MixedProvenance;

        using DbDataReader reader = command.ExecuteReader();
        Assert.True(reader.CanGetColumnSchema()); // the reader implements IDbColumnSchemaGenerator
        var columns = reader.GetColumnSchema();

        DbColumn key = columns[0];
        Assert.Equal("Orders", key.BaseTableName);
        Assert.Equal("OrderID", key.BaseColumnName);
        Assert.Equal(typeof(int), key.DataType);
        Assert.Equal("Long", key.DataTypeName);
        Assert.True(key.IsKey);
        Assert.True(key.IsAutoIncrement);
        Assert.True(key.IsIdentity);
        Assert.False(key.AllowDBNull);
        Assert.False(key.IsAliased);

        DbColumn aliased = columns[1];
        Assert.Equal("Cust", aliased.ColumnName);
        Assert.Equal("CustomerID", aliased.BaseColumnName); // the alias does not change the stored name
        Assert.True(aliased.IsAliased);
        Assert.Equal(5, aliased.ColumnSize);
        Assert.False(aliased.IsExpression);

        DbColumn joined = columns[2];
        Assert.Equal("Customers", joined.BaseTableName); // the other side of the join
        Assert.Equal(40, joined.ColumnSize);

        DbColumn computed = columns[3];
        Assert.Equal("Doubled", computed.ColumnName);
        Assert.True(computed.IsExpression);
        Assert.True(computed.IsReadOnly);
        Assert.Null(computed.BaseTableName); // nothing stored stands behind it
        Assert.Null(computed.BaseColumnName);

        // Not applicable to a file rather than unknown.
        Assert.All(columns, c => Assert.Null(c.BaseServerName));
        Assert.All(columns, c => Assert.Null(c.BaseSchemaName));
        Assert.All(columns, c => Assert.False(c.IsHidden));
    }

    [Fact]
    public void GetSchemaTable_reports_the_same_facts_in_the_DataTable_form()
    {
        using var connection = new LibRedConnection($"Data Source={Northwind}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = MixedProvenance;

        using DbDataReader reader = command.ExecuteReader();
        DataTable schema = reader.GetSchemaTable()!;

        Assert.Equal(4, schema.Rows.Count);
        Assert.Contains(SchemaTableColumn.ProviderType, schema.Columns.Cast<DataColumn>().Select(c => c.ColumnName));

        DataRow key = schema.Rows[0];
        Assert.Equal("OrderID", key[SchemaTableColumn.ColumnName]);
        Assert.Equal(0, key[SchemaTableColumn.ColumnOrdinal]);
        Assert.Equal(3, key[SchemaTableColumn.ProviderType]);   // OLE DB DBTYPE_I4, as the Columns collection reports it
        Assert.Equal(typeof(int), key[SchemaTableColumn.DataType]);
        Assert.Equal("Long", key["DataTypeName"]);
        Assert.True((bool)key[SchemaTableColumn.IsKey]);
        Assert.True((bool)key[SchemaTableOptionalColumn.IsAutoIncrement]);
        Assert.False((bool)key[SchemaTableColumn.AllowDBNull]);

        // A Jet file has no server, catalog or schema, no row versions, and hides no column.
        Assert.Equal(DBNull.Value, key[SchemaTableOptionalColumn.BaseServerName]);
        Assert.Equal(DBNull.Value, key[SchemaTableOptionalColumn.BaseCatalogName]);
        Assert.Equal(DBNull.Value, key[SchemaTableColumn.BaseSchemaName]);
        Assert.False((bool)key[SchemaTableOptionalColumn.IsRowVersion]);
        Assert.False((bool)key[SchemaTableOptionalColumn.IsHidden]);

        DataRow computed = schema.Rows[3];
        Assert.True((bool)computed[SchemaTableColumn.IsExpression]);
        Assert.Equal(DBNull.Value, computed[SchemaTableColumn.BaseTableName]);
    }

    // DELIBERATE DIVERGENCE FROM ACE (owner's decision, 2026-12-02; src/LibRed/README.md): a reader's AllowDBNull is the
    // column's declared nullability whatever the CommandBehavior - a stored column's own (Required, an AutoNumber, a
    // Yes/No), a computed one's type's - and nullable wherever an outer join pads the column. ACE's reader calls every
    // column nullable without KeyInfo, and with it only a single table's primary key not nullable.
    [Theory]
    [InlineData("SELECT F, FR, FD FROM YS", "F:R FR:R FD:R")]
    [InlineData("SELECT F, FR, FD FROM VY", "F:R FR:R FD:R")]
    [InlineData("SELECT * FROM YS", "ID:N F:R FR:R FD:R T:N TR:R C:R")]
    [InlineData("SELECT * FROM VY", "ID:N F:R FR:R FD:R T:N TR:R")]
    [InlineData("SELECT F, FR, NOT F AS NF, (ID = 1) AS E, IIF(F, 1, 0) AS I, T, TR FROM YS", "F:R FR:R NF:R E:R I:N T:N TR:R")]
    [InlineData("SELECT ID, 1 AS K, 'x' AS S, (1 = 1) AS B, NULL AS Z, ID + 1 AS P, -ID AS NI, ID & '' AS Q, (ID = C) AS EC, C + 1 AS PC, IIF(ID = 1, 1, 0) AS I1 FROM YS",
        "ID:N K:N S:N B:R Z:N P:N NI:N Q:N EC:R PC:N I1:N")]
    [InlineData("SELECT ID, COUNT(*) AS N, MAX(ID) AS M FROM YS GROUP BY ID", "ID:N N:N M:N")]
    [InlineData("SELECT DISTINCT ID FROM YS", "ID:N")]
    [InlineData("SELECT A, B, U, V, A + B AS AB FROM K2", "A:N B:N U:R V:N AB:N")]
    [InlineData("SELECT U, V FROM K3", "U:R V:N")]
    [InlineData("SELECT YS.ID, L.ID FROM L INNER JOIN YS ON L.ID = YS.ID", "YS.ID:N L.ID:N")]
    [InlineData("SELECT YS.ID, L.ID FROM L LEFT JOIN YS ON L.ID = YS.ID", "YS.ID:N L.ID:N")]
    [InlineData("SELECT YS.C, L.ID FROM L LEFT JOIN YS ON L.ID = YS.ID", "C:N ID:N")]
    [InlineData("SELECT YS.F, YS.TR, NOT YS.F AS NF FROM L LEFT JOIN YS ON L.ID = YS.ID", "F:N TR:N NF:N")]
    [InlineData("SELECT D.ID FROM (SELECT ID FROM YS) AS D", "ID:N")]
    [InlineData("SELECT o.OrderID, o.CustomerID AS Cust, c.CompanyName, o.Freight * 2 AS Doubled FROM Orders AS o INNER JOIN Customers AS c ON o.CustomerID = c.CustomerID",
        "OrderID:R Cust:N CompanyName:R Doubled:N")]
    [InlineData("SELECT (ID = 1) AS E FROM YS", "E:R")]
    [InlineData("SELECT (ID = 1) AS E, ID FROM YS", "E:R ID:N")]
    [InlineData("SELECT ID, (ID = 1) AS E FROM YS", "ID:N E:R")]
    [InlineData("SELECT ID + 1 AS P FROM YS", "P:N")]
    [InlineData("SELECT (ID = C) AS EC FROM YS", "EC:R")]
    [InlineData("SELECT (C = ID) AS CE FROM YS", "CE:R")]
    [InlineData("SELECT A + 1 AS A1 FROM K2", "A1:N")]
    [InlineData("SELECT ID AS A1, ID AS A2 FROM YS", "A1:N A2:N")]
    [InlineData("SELECT YS.ID FROM L INNER JOIN YS ON L.ID = YS.ID", "ID:N")]
    [InlineData("SELECT ID FROM YS UNION SELECT ID FROM YS", "ID:N")]
    [InlineData("SELECT ID FROM YS WHERE EXISTS (SELECT 1 FROM L WHERE L.ID = YS.ID)", "ID:N")]
    [InlineData("SELECT Id, B, L, X FROM T", "Id:N B:R L:N X:N")]
    public void A_readers_AllowDBNull_is_the_columns_declared_nullability(string sql, string expected)
    {
        string path = TemporaryDatabase.CopyPath(Northwind, "rdr-nullable-");
        try
        {
            using var connection = new LibRedConnection($"Data Source={path}");
            connection.Open();
            foreach (string statement in (string[])
                [
                    "CREATE TABLE YS (ID LONG PRIMARY KEY, F YESNO, FR YESNO NOT NULL, FD YESNO DEFAULT True, T TEXT(10), TR TEXT(10) NOT NULL, C COUNTER)",
                    "CREATE VIEW VY AS SELECT ID, F, FR, FD, T, TR FROM YS",
                    "CREATE TABLE L (ID LONG PRIMARY KEY)",
                    "CREATE TABLE K2 (A LONG, B LONG, U LONG NOT NULL, V LONG, CONSTRAINT PK_K2 PRIMARY KEY (A, B))",
                    "CREATE TABLE K3 (U LONG NOT NULL, V LONG)",
                    "CREATE TABLE T (Id LONG PRIMARY KEY, A LONG, B YESNO AS ([A] > 0), L LONG AS ([A]*2), X TEXT(20) AS (\"n\" & [A]))",
                ])
            {
                using var create = connection.CreateCommand();
                create.CommandText = statement;
                create.ExecuteNonQuery();
            }

            foreach (CommandBehavior behavior in (CommandBehavior[])[CommandBehavior.Default, CommandBehavior.SchemaOnly,
                CommandBehavior.KeyInfo, CommandBehavior.SchemaOnly | CommandBehavior.KeyInfo])
            {
                using var command = connection.CreateCommand();
                command.CommandText = sql;
                using DbDataReader reader = command.ExecuteReader(behavior);
                Assert.Equal(expected, string.Join(" ", reader.GetSchemaTable()!.Rows.Cast<DataRow>()
                    .Select(row => $"{row[SchemaTableColumn.ColumnName]}:{((bool)row[SchemaTableColumn.AllowDBNull] ? "N" : "R")}")));
            }
        }
        finally { TemporaryDatabase.Delete(path); }
    }

    [Fact]
    public void Null_aggregate_result_preserves_its_argument_type()
    {
        using var connection = new LibRedConnection($"Data Source={Northwind}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) AS C, SUM(ProductID) AS S FROM Products WHERE ProductID < 0";

        using var reader = command.ExecuteReader();

        Assert.Equal(typeof(int), reader.GetFieldType(0));
        Assert.Equal(typeof(int), reader.GetFieldType(1));
        Assert.True(reader.Read());
        Assert.Equal(0, reader.GetInt32(0));
        Assert.True(reader.IsDBNull(1));
    }
}
