using LibRed.IO;
using LibRed.Pages;

namespace LibRed.Storage;

/// <summary>
/// A forward-only cursor over the rows of a table. Walks the table's data pages,
/// decodes each inline row, and yields one value array per row.
/// </summary>
/// <param name="table">The table to read.</param>
/// <param name="decode">Which columns to decode, or null for all; see <see cref="RowCodec"/>.</param>
public sealed class TableCursor(Table table, bool[]? decode = null) : IEnumerable<object?[]>
{
    private readonly Table _table = table;
    private readonly bool[]? _decode = decode;
    /// <summary>Read Date/Time Extended fields as their 42 stored bytes for an exact copy or index key.
    /// The default returns a CLR <see cref="DateTime"/> wherever the date is representable, and the stored field
    /// for Access's 9999-12-31 24:00 endpoint.</summary>
    public bool StoredDateTimes { get; init; }

    public IEnumerator<object?[]> GetEnumerator()
    {
        foreach ((RowId _, object?[] values) in WithIds())
            yield return values;
    }

    /// <summary>Yields each live row together with its <see cref="RowId"/> — used when the caller needs to
    /// reference the row (e.g. back-filling an index over existing data).</summary>
    public IEnumerable<(RowId Id, object?[] Values)> WithIds()
    {
        // Outside every statement and transaction, the enumeration holds the table's read lock until it ends, and a
        // row's chained long values' locks until it moves to the next row (ConnectionLocks.KeepForRow).
        using OpenResult? held = _table.LockForRead(lasting: true);
        RowCodec decoder = _table.NewDecoder(_decode, StoredDateTimes);

        foreach (int pageNumber in _table.UsageMap.DataPages())
        {
            // Zero-copy read: the scan only reads this page and consumes each row immediately, so serve it from
            // the shared cache instead of allocating a fresh 4 KB buffer per page. Copy-on-write Store keeps the
            // returned array stable even if decoding a row triggers a long-value read that evicts this page.
            var page = new DataPage();
            page.Read(_table.Channel.ReadPageShared(pageNumber), _table.Channel.Format);

            for (int i = 0; i < page.RowCount; i++)
            {
                DataPage.RowSlot slot = page.Rows[i];
                if (slot.IsDeleted) continue; // deleted, or a relocated row's hidden target (reached via its pointer)

                var id = new RowId(pageNumber, i);
                object?[] values;
                try
                {
                    // A relocated row: the slot holds a 4-byte pointer (page<<8 | row) to the real row, which lives
                    // on another page flagged "deleted" so scans skip it there. The row id stays this slot's, so
                    // index entries keep pointing here. Follow the pointer and decode the target's bytes.
                    values = decoder.Decode(slot.HasOverflow
                        ? DataPage.ResolveRelocation(_table.Channel, _table.Definition.DefinitionPage, slot, page.GetRow(i)).Bytes
                        : page.GetRow(i));
                }
                catch (InvalidDataException) when (_table.CanReadAgain)
                {
                    // The scan goes on from the page as read with the row: the rows after it on the page it had are as old.
                    values = _table.ReadAgain(id, decoder);
                    page.Read(_table.Channel.ReadPageShared(pageNumber), _table.Channel.Format);
                }
                yield return (id, values);
                held?.NextRow();
            }
        }
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
