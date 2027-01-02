namespace LibRed.Catalog;

/// <summary>
/// Describes a single column of a table: its name, type, physical layout and flags.
/// Decoded from the column descriptors in a <see cref="TableDefinition"/>.
/// </summary>
public sealed class ColumnDef
{
    // Descriptors and property values are read-only data; counters and catalog enrichment belong to each
    // decoded definition. No existing column-copy path exists: keep its complete snapshot here.
    internal ColumnDef Copy() => (ColumnDef)MemberwiseClone();

    public required string Name { get; init; }
    public required JetDataType Type { get; init; }

    /// <summary>Zero-based logical column index (declaration order).</summary>
    public int Index { get; init; }

    /// <summary>Physical offset/ordinal used to locate the value within a row record.</summary>
    public int ColumnId { get; init; }

    /// <summary>Declared length in bytes for fixed-width/text columns.</summary>
    public int Length { get; init; }

    /// <summary>For fixed-length columns, the offset of the value within the row's fixed-data region.</summary>
    public int FixedOffset { get; init; }

    /// <summary>Position of this column among the variable-length columns (in column-id order); -1 if fixed.</summary>
    public int VariableIndex { get; init; } = -1;

    /// <summary>The "variable-table index" stored at descriptor offset 7 (<see cref="JetFormatBase.ColumnVariableIndexOffset"/>):
    /// the count of variable-length columns whose column-id is smaller than this one's. For a variable column this
    /// equals <see cref="VariableIndex"/>; for a fixed column it is the running count of preceding variable columns
    /// (Access stores it on fixed columns too, and its strict row reader relies on it). Left unset, it is what
    /// the descriptor is written with: 0 for a fixed column, <see cref="VariableIndex"/> for a variable one.</summary>
    public int VariableTableIndex
    {
        get => _variableTableIndex >= 0 ? _variableTableIndex : IsFixedLength ? 0 : VariableIndex;
        init => _variableTableIndex = value;
    }

    private readonly int _variableTableIndex = -1;

    public bool IsFixedLength { get; init; }

    /// <summary>Whether the column has bytes in the row's fixed-data region: every fixed-length column but a Yes/No,
    /// which is fixed yet holds its value in its null-bitmap bit.</summary>
    internal bool OccupiesFixedData => OccupiesFixed(Type, IsFixedLength);

    internal static bool OccupiesFixed(JetDataType type, bool isFixedLength) =>
        isFixedLength && type != JetDataType.Boolean;

    /// <summary>Whether the column accepts NULL. False for a NOT NULL / Required column — read from the
    /// <c>Required</c> property in the extended-properties (<c>LvProp</c>) blob, set by the catalog after
    /// the descriptors are decoded (like <see cref="DefaultValue"/>, the flag lives outside the TDEF).</summary>
    public bool IsNullable { get; internal set; } = true;

    /// <summary>Whether a Text or Memo column takes a zero-length string. False where its <c>AllowZeroLength</c>
    /// property is cleared — set by the catalog from the <c>LvProp</c> blob, like <see cref="IsNullable"/>.</summary>
    public bool AllowZeroLength { get; internal set; } = true;

    public bool IsAutoNumber { get; init; }

    /// <summary>The column's <c>updatable</c> flag bit (0x0F bit 0x02) — set on essentially every column.
    /// Modelled so it round-trips explicitly rather than riding through the raw descriptor.</summary>
    public bool IsUpdatable { get; init; } = true;

    /// <summary>An AutoNumber column that generates GUIDs (Replication ID), not sequential Longs — flag bit
    /// 0x0F/0x40. Modelled for faithful round-trip; LibRed does not create these but preserves them.</summary>
    public bool IsGuidAutoNumber { get; init; }

    /// <summary>A hyperlink column (a Memo presented as a hyperlink) — flag bit 0x0F/0x80.</summary>
    public bool IsHyperlink { get; init; }

    /// <summary>The column can store compressed Unicode text (§7) — extended-flag bit 0x10/0x01.</summary>
    public bool SupportsCompressedUnicode { get; init; }

    /// <summary>A calculated (computed) column (ACE 14+) — extended-flag bit 0x10/0x40, written with 0x80 beside it. LibRed reads the
    /// flag, preserves it, and decodes the cached result ACE stores for the column; evaluating the
    /// expression itself is separate (see the format spec).</summary>
    public bool IsCalculated { get; init; }

    /// <summary>A Yes/No column whose value IS its null-bitmap bit (set = True), with no data of its own, so it never
    /// holds a Null. A calculated Yes/No is not one: its result has a real slot, and its bit means "present".</summary>
    public bool IsBitFlag => Type == JetDataType.Boolean && !IsCalculated;

    /// <summary>Whether a calculated column's expression may be evaluated — extended-flag bit 0x10/0x80, which ACE
    /// writes with <see cref="IsCalculated"/> on every TDEF write. Without it ACE evaluates nothing and refuses
    /// every read of the column as an invalid expression, and so does LibRed.</summary>
    public bool EvaluatesExpression { get; init; } = true;

    /// <summary>A write-once column — bit 0x01 of the descriptor byte at 0x11: an INSERT may set it, an UPDATE is
    /// refused (<i>"Cannot update 'x'; field not updateable."</i>, verified). Read only: LibRed creates none.</summary>
    public bool IsWriteOnce { get; init; }

    /// <summary>A table's version-history column — the hidden complex column an append-only memo gives its table —
    /// extended-flag bit 0x10/0x20. Read only: LibRed creates no such column, and edits keep the bit in place.</summary>
    public bool IsVersionHistory { get; init; }

    /// <summary>The column owns a long-value (LVAL) map in the TDEF, so its stored chunk is a long-value
    /// descriptor rather than the value itself. True for Memo/OLE — and for a calculated column whose
    /// result can outgrow the row, which ACE gives a map whatever the column's declared type.</summary>
    public bool HasLongValueMap { get; internal set; }

    /// <summary>A calculated column's expression, from the table's <c>LvProp</c> blob. ACE evaluates this
    /// text on every write that touches a column it references; the value in the row is only a cache of the
    /// last result. Null when the column is not calculated (or the blob is missing).</summary>
    public string? CalculatedExpression { get; internal set; }

    /// <summary>The type a calculated column's stored payload is really encoded in — the <c>ResultType</c>
    /// property of the <c>LvProp</c> blob, which is the type the column was DECLARED with. It is not
    /// <see cref="Type"/>: that is the promoted storage type of the *expression*, and the two part company
    /// (a <c>CDbl</c> expression on a column declared LONG reads Double here and Int32 there). Null when the
    /// column is not calculated, or when the blob did not carry the property.</summary>
    public JetDataType? CalculatedResultType { get; internal set; }

    /// <summary>The type the column reports through every schema surface. For an ordinary column that is
    /// <see cref="Type"/>; a calculated one reports its <see cref="CalculatedResultType"/> instead, because its
    /// descriptor holds a storage promotion of it (a Yes/No result is stored in two bytes and reports Yes/No). A Text
    /// result reports as long text: ACE's OLE DB Columns rowset gives it the type, zero maximum length and long flag
    /// of a Memo column, whatever length it was declared with (verified).</summary>
    public JetDataType ReportedType =>
        IsCalculated && CalculatedResultType is { } result
            ? result == JetDataType.Text ? JetDataType.Memo : result
            : Type;

    /// <summary>AutoNumber (COUNTER) seed and increment. The increment is read from the TDEF header (0x18);
    /// the seed is the header's last-assigned value (0x14) plus the increment — which equals the original
    /// seed on a freshly created table (before any inserts advance the last value). Default 1/1.</summary>
    public int Seed { get; internal set; } = 1;
    public int Increment { get; internal set; } = 1;

    /// <summary>The column's <c>DefaultValue</c> property (an expression's source text, e.g. <c>"0"</c>
    /// or <c>"'hi'"</c>), read from the table's extended-properties (<c>LvProp</c>) blob; null if none.
    /// Set by the catalog after the descriptors are decoded (the property lives outside the TDEF).</summary>
    public string? DefaultValue { get; internal set; }

    /// <summary>The column's <c>ValidationRule</c>/<c>ValidationText</c> designer properties, read from the
    /// table's extended-properties (<c>LvProp</c>) blob; null if none. Surfaced through
    /// <c>INFORMATION_SCHEMA.COLUMNS</c> (VALIDATION_RULE/VALIDATION_TEXT), matching EFCore.Jet's
    /// <c>AdoxSchema.GetColumns</c> which reads the equivalent <c>Jet OLEDB:Column Validation Rule/Text</c>.</summary>
    public string? ValidationRule { get; internal set; }

    /// <inheritdoc cref="ValidationRule"/>
    public string? ValidationText { get; internal set; }

    /// <summary>A "Random" AutoNumber — an AutoNumber column whose <see cref="DefaultValue"/> is the built-in
    /// <c>GenUniqueID()</c> expression (Access's "New Values = Random"). Such a column is assigned a random
    /// Int32 on insert in place of the sequential seed/increment counter's value, and the TDEF high-water
    /// (<c>0x14</c>) moves on by the increment all the same, as ACE's does (measured). The descriptor is
    /// byte-identical to a UI-authored Random AutoNumber's (see the format spec).</summary>
    public bool IsRandomAutoNumber => IsAutoNumber && PropertyBlob.IsGenUniqueId(DefaultValue);

    /// <summary>Precision/scale for <see cref="JetDataType.FixedPoint"/> columns.</summary>
    public byte Precision { get; init; }
    public byte Scale { get; init; }

    /// <summary>The text collation (LCID + sort id + sort-order version) for a non-numeric column — read from
    /// the descriptor's locale bytes (<c>0x0B/0x0C</c>), sort id (<c>0x0D</c>) and version byte
    /// (<c>0x0E</c>). Numeric columns reuse the locale bytes for precision/scale, and complex columns for their
    /// <c>MSysComplexColumns</c> key; neither carries a collation.
    /// Defaults to General legacy.</summary>
    /// <remarks>The version is at <c>0x0E</c>, not <c>0x0D</c>. Reading it from <c>0x0D</c> — which is 0 in
    /// both General orders — made LibRed report every database as v0, so the byte is worth naming exactly.
    /// LibRed encodes index keys for 422 collation configurations, not only General legacy.</remarks>
    public Collation Collation { get; init; } = Collation.GeneralLegacy;

    /// <summary>A complex column's <c>MSysComplexColumns.ComplexID</c>, from the descriptor; 0 for any other.</summary>
    public int ComplexId { get; init; }

    /// <summary>The column's on-disk descriptor bytes (the 25-byte Jet4 record), captured verbatim on read —
    /// the flag bits no modelled property carries included. Nothing writes from it: every DDL edits the
    /// descriptor in place, so those bytes are never re-emitted. Null for a freshly-built (never-read) column.</summary>
    internal byte[]? RawDescriptor { get; init; }

    /// <summary>Catalog flag bits (byte 0x0F) to force-set on a created column — the system-catalog column marker
    /// (0x10) and security-identifier marker (0x20) Access sets on the columns of its own catalog tables. 0 for
    /// every other column.</summary>
    public byte SystemFlags { get; init; }

    /// <summary>The ordinal position a created column writes at 0x09, where it is not the column id: zero on a
    /// table the engine makes for itself, and the 1-based position on a make-table's.</summary>
    internal int? Ordinal { get; init; }

    /// <summary>Extended flag bits (byte 0x10) LibRed does not model, to set on a created column — the attachment
    /// value column marker (0x10). 0 for every other column.</summary>
    internal byte ExtendedFlags { get; init; }
}
