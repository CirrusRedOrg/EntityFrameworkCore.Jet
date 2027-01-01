using LibRed.Catalog;
using LibRed.Formats;

namespace LibRed.Storage;

/// <summary>The results of one written row's calculated columns, each worked out once, when it is first asked for. An
/// expression may read another calculated column, wherever the two stand in the table (verified vs ACE), so asking for one
/// works out those it reads first. The row write and a CHECK's or ValidationRule's reading of the row share it.</summary>
/// <param name="table">The table the row belongs to.</param>
/// <param name="values">The row as its columns hold it: a memo's text, not the descriptor that points at it.</param>
/// <param name="databaseCollation">See <see cref="CalculatedValue.Evaluate"/>.</param>
/// <param name="format">The file's format.</param>
/// <param name="stored">The result an UPDATE leaves a column with as the row already stores it, or null for a column it
/// computes. Null for an INSERT, which computes every one.</param>
internal sealed class CalculatedResults(TableDefinition table, object?[] values, Collation? databaseCollation,
    JetFormatBase format, Func<ColumnDef, Func<object?>?>? stored = null)
{
    // By column index: the computed envelope, or null while it is being worked out.
    private readonly Dictionary<int, byte[]?> _computed = [];

    /// <summary>The result as the row stores it, computed or carried over.</summary>
    public object? Result(ColumnDef column) => stored?.Invoke(column) is { } read
        ? read()
        : CalculatedValue.Decode(column, Envelope(column), Types.DateTimeProjection.RowValue);

    /// <summary>The envelope of the column's computed result.</summary>
    public byte[] Envelope(ColumnDef column)
    {
        if (_computed.TryGetValue(column.Index, out byte[]? envelope))
            return envelope ?? throw new Calculated.CalculatedExpressionException(
                $"Calculated column '{column.Name}' reads its own result through another calculated column.");

        _computed[column.Index] = null;
        envelope = CalculatedValue.Encode(column, CalculatedValue.Evaluate(column, table, values, databaseCollation, Result), format);
        _computed[column.Index] = envelope;
        return envelope;
    }
}
