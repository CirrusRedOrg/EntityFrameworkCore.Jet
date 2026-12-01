using System.Data;
using System.Data.OleDb;
using LibRed.Engine.Schema;
using Xunit;

namespace LibRed.Engine.Tests;

/// <summary>
/// Which stored queries ACE lists as views and which as procedures, and that LibRed's <c>Views</c> and
/// <c>Procedures</c> list each the same way. Measured on ACE's OLE DB rowsets: only a plain SELECT that declares no
/// parameters is a view; a UNION, a crosstab, every action, data-definition and pass-through query, and any query
/// declaring parameters is a procedure. Each query is saved through DAO, as Access saves it.
/// </summary>
/// <remarks>Not covered: a plain SELECT naming a parameter it does not declare (<c>WHERE x = [Enter id]</c>), which
/// ACE lists as a procedure although nothing in <c>MSysQueries</c> marks it. LibRed lists it as a view.</remarks>
[Collection(AceCollection.Name)]
public class StoredQueryKindAccessTests
{
    [Theory]
    [InlineData("SELECT CustomerID FROM Customers", null, true)]
    [InlineData("SELECT City FROM (SELECT City FROM Customers UNION SELECT City FROM Suppliers) AS c", null, true)]
    [InlineData("SELECT CustomerID FROM Customers UNION SELECT CustomerID FROM Orders", null, false)]
    [InlineData("PARAMETERS p Text(5); SELECT CustomerID FROM Customers WHERE CustomerID = p", null, false)]
    [InlineData("PARAMETERS p Text(5); SELECT CustomerID FROM Customers WHERE CustomerID = p UNION SELECT CustomerID FROM Orders", null, false)]
    [InlineData("TRANSFORM Count(OrderID) SELECT CustomerID FROM Orders GROUP BY CustomerID PIVOT EmployeeID", null, false)]
    [InlineData("PARAMETERS p Text(5); TRANSFORM Count(OrderID) SELECT CustomerID FROM Orders WHERE CustomerID = p GROUP BY CustomerID PIVOT EmployeeID", null, false)]
    [InlineData("INSERT INTO Shippers (CompanyName) VALUES ('x')", null, false)]
    [InlineData("INSERT INTO Shippers (CompanyName) SELECT CompanyName FROM Customers", null, false)]
    [InlineData("UPDATE Shippers SET Phone = '1' WHERE ShipperID = 999", null, false)]
    [InlineData("DELETE * FROM Shippers WHERE ShipperID = 999", null, false)]
    [InlineData("SELECT * INTO NewShippers FROM Shippers", null, false)]
    [InlineData("CREATE TABLE ZZ (a INT)", null, false)]
    [InlineData("SELECT 1", "ODBC;DSN=Nowhere;", false)]
    public void A_stored_query_is_a_view_or_a_procedure_as_ACE_lists_it(string sql, string? connect, bool view)
    {
        string path = TemporaryDatabase.CopyPath(
            Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "query-kind-");
        try
        {
            object? daoEngine = AceTestDatabase.CreateDaoEngine();
            Assert.SkipWhen(daoEngine is null, "DAO is not registered in this bitness.");
            dynamic database = ((dynamic)daoEngine!).OpenDatabase(path);
            try
            {
                if (connect is null)
                {
                    database.CreateQueryDef("Q", sql);
                }
                else
                {
                    dynamic query = database.CreateQueryDef("Q");
                    query.Connect = connect;
                    query.SQL = sql;
                    query.ReturnsRecords = true;
                }
            }
            finally { database.Close(); }

            using (OleDbConnection connection = AceTestDatabase.Open(path))
            {
                Assert.Equal(view, Has(connection.GetOleDbSchemaTable(OleDbSchemaGuid.Views, null)!, "TABLE_NAME"));
                Assert.Equal(view, Has(connection.GetOleDbSchemaTable(OleDbSchemaGuid.Tables, [null, null, null, "VIEW"])!, "TABLE_NAME"));
                Assert.Equal(!view, Has(connection.GetOleDbSchemaTable(OleDbSchemaGuid.Procedures, null)!, "PROCEDURE_NAME"));
            }

            using var db = JetDatabase.Open(path);
            Assert.Equal(view, SchemaRowsets.Rows("Views", db).Any(r => (string?)r[2] == "Q"));
            Assert.Equal(!view, SchemaRowsets.Rows("Procedures", db).Any(r => (string?)r[2] == "Q"));
        }
        finally
        {
            AceTestDatabase.ReleaseAbandonedComObjects();
            TemporaryDatabase.Delete(path);
        }
    }

    private static bool Has(DataTable table, string column) =>
        table.Rows.Cast<DataRow>().Any(r => (string)r[column] == "Q");
}
