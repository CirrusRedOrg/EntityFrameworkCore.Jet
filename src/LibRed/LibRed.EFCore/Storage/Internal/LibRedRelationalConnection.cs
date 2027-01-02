using System.Data;
using EntityFrameworkCore.Jet.Infrastructure;
using EntityFrameworkCore.LibRed.Infrastructure;
using EntityFrameworkCore.LibRed.Infrastructure.Internal;
using LibRed.Data;

namespace EntityFrameworkCore.LibRed.Storage.Internal;

/// <summary>
/// Relational connection that creates a native <see cref="LibRedConnection"/> instead of the
/// ODBC/OLE DB <c>JetConnection</c>. This is the single service LibRed must override to sit
/// the EFCore.Jet provider on its own managed engine.
/// </summary>
public class LibRedRelationalConnection(RelationalConnectionDependencies dependencies)
    : RelationalConnection(dependencies), ILibRedRelationalConnection
{
    protected override DbConnection CreateDbConnection()
        => new LibRedConnection { ConnectionString = ConnectionString };

    // The DUAL table is detected on every open, not when the connection is created: a context given its
    // connection (UseLibRed(DbConnection)) never calls CreateDbConnection, and one handed an already-open
    // connection never opens it either, so neither left the generator a name to emit.
    /// <inheritdoc />
    public override bool Open(bool errorsExpected = false)
    {
        var opened = base.Open(errorsExpected);
        DetectDualTable();
        return opened;
    }

    /// <inheritdoc />
    public override async Task<bool> OpenAsync(CancellationToken cancellationToken, bool errorsExpected = false)
    {
        var opened = await base.OpenAsync(cancellationToken, errorsExpected).ConfigureAwait(false);
        DetectDualTable();
        return opened;
    }

    private void DetectDualTable()
    {
        if (Dependencies.ContextOptions.FindExtension<LibRedOptionsExtension>()?.SqlMode == LibRedSqlMode.Compatible
            && DbConnection is LibRedConnection { State: ConnectionState.Open } connection)
            JetDualTable.DetectedName = connection.HasDualTable ? LibRedConnection.DualTableName : "";
    }
}