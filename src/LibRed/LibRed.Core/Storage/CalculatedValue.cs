using LibRed.Catalog;
using LibRed.Formats;
using System.Buffers.Binary;

namespace LibRed.Storage;

/// <summary>
/// Unwraps the envelope ACE stores a calculated column's cached result in (spec: page-02b-columns §
/// "Calculated columns"). A calculated column is always variable-length, and its slot holds a fixed
/// header rather than a bare value:
/// <code>
/// [status:4] [reserved:12] [payloadLength:4] [payload:n] [padding:3]
/// </code>
/// <para><b>Status is not reserved.</b> Zero means the expression produced a value; anything else is the VBA
/// error number it raised, and there is no payload — which is a different thing from Null, even though both
/// have an empty payload. The conversions raise rather than propagating, so <c>CDbl(Null)</c> caches 94
/// ("invalid use of Null") where <c>[Qty]/3</c> over the same Null row caches a plain Null.</para>
/// The payload is the value in its ordinary on-disk encoding for the column's declared type, so it goes
/// straight to <see cref="Types.JetTypeCodec"/> — text keeps the usual compressed/raw UTF-16 choice.
/// When the column also owns a long-value map (a calculated Memo), the slot is a long-value descriptor
/// and the envelope is what that descriptor resolves to.
/// </summary>
internal static class CalculatedValue
{
    /// <summary>The status field, at the envelope's start. Zero is the success code; anything else is a <b>VBA
    /// runtime error number</b>, and the expression produced no value at all.</summary>
    internal const int StatusSize = 4;

    /// <summary>Header bytes before the length: the status, then 12 reserved bytes that are zero in every file
    /// measured.</summary>
    internal const int HeaderSize = 16;

    /// <summary>The little-endian payload length, at <see cref="HeaderSize"/>; the payload follows it.</summary>
    internal const int LengthSize = 4;

    /// <summary>Zero padding after the payload.</summary>
    internal const int PaddingSize = 3;

    /// <summary>The smallest envelope: header, length and padding with an empty payload.</summary>
    internal const int MinimumSize = HeaderSize + LengthSize + PaddingSize;


    /// <summary>Evaluates a calculated column's expression against one row and coerces the result to the
    /// type its payload is stored in. <paramref name="databaseCollation"/> is the database's collation, which its text
    /// compares in and an InStr that names no comparison compares under; without it such an expression is refused.
    /// <paramref name="calculated"/> gives another calculated column's result as the row stores it, whose empty text the
    /// expression reads as Null (verified vs ACE, for Text and Memo).</summary>
    public static object? Evaluate(ColumnDef column, TableDefinition table, object?[] values,
        Collation? databaseCollation, Func<ColumnDef, object?> calculated)
    {
        if (column.CalculatedExpression is not { Length: > 0 } text)
            throw new Calculated.CalculatedExpressionException(
                $"Calculated column '{column.Name}' has no stored expression, so its value cannot be recomputed. " +
                "The table's property blob is missing or damaged.");

        // Without the evaluate bit ACE still computes and stores a value result, but refuses to compute a Text or
        // Memo one — the insert, or the update of a column the expression reads, fails (verified).
        if (!column.EvaluatesExpression && StoredType(column, 0) == JetDataType.Text)
            throw new Calculated.CalculatedExpressionException(
                $"Error evaluating calculated column '{column.Name}': its descriptor lacks the flag that lets the "
                + "expression be evaluated.");

        // An expression that raises an error — a division by zero, an overflow, an invalid procedure call, a type
        // mismatch — is cached by ACE as that VBA error in a value result, after which its own reader refuses the row;
        // for a Text or Memo result ACE refuses the write. LibRed refuses the write either way, as for CDbl(Null)
        // (page-02e-calculated-columns).
        try
        {
            Calculated.CalcNode expression = Calculated.CalculatedExpression.ParseCached(text);
            // A table renamed by ACE leaves the old name here, and ACE then caches an error (verified).
            if (Calculated.CalculatedExpression.References(expression).FirstOrDefault(c => c.Table is { } t && t != table.Name) is { } other)
                throw new Calculated.CalculatedExpressionException(
                    $"Calculated column '{column.Name}' refers to another table: [{other.Table}].");
            JetDataType type = StoredType(column, 0);
            object? Value(string name)
            {
                ColumnDef read = Definition(name);
                if (read.IsCalculated) return calculated(read) is not "" and var result ? result : null;
                return read.Index < values.Length ? values[read.Index] : null;
            }
            ColumnDef Definition(string name) => Lookup(table, name)
                ?? throw new Calculated.CalculatedExpressionException(
                    $"Calculated column '{column.Name}' refers to '{name}', which this table does not have.");

            if (type == JetDataType.DateTimeExtended
                && Calculated.CalculatedEvaluator.IsExtendedDateTimeError(expression, Value, databaseCollation, Definition))
                throw new Calculated.CalculatedExpressionException(
                    $"Error evaluating calculated column '{column.Name}': a DATETIME2 is compared with a Null or with what is "
                    + "no date, or DateSerial or TimeSerial is given a Null.");

            return Calculated.CalculatedEvaluator.Coerce(
                Calculated.CalculatedEvaluator.Evaluate(expression, Value, databaseCollation, Definition), type);
        }
        catch (Exception e) when (Types.ExpressionFunctions<Calculated.CalcNode>.IsExpressionError(e)
            && e is not Calculated.CalculatedExpressionException)
        {
            throw new Calculated.CalculatedExpressionException(
                $"Error evaluating calculated column '{column.Name}': {e.Message}", e);
        }
    }

    /// <summary>The <see cref="ColumnDef.Index"/> of every column the expression reads, itself or through a calculated
    /// column it reads (verified vs ACE). An UPDATE recomputes only when one of these is in its changed set — ACE leaves
    /// the cached value alone otherwise, and recomputing anyway would write bytes it never would (§3.4a).</summary>
    public static IReadOnlySet<int> ReferencedIndexes(ColumnDef column, TableDefinition table)
    {
        var indexes = new HashSet<int>();
        Add(column);
        return indexes;

        void Add(ColumnDef reader)
        {
            if (reader.CalculatedExpression is not { Length: > 0 } text) return;
            foreach (string name in Calculated.CalculatedExpression.ReferencedColumns(
                         Calculated.CalculatedExpression.ParseCached(text)))
                if (Lookup(table, name) is { } read && indexes.Add(read.Index)) Add(read);
        }
    }

    /// <summary>The column of <paramref name="table"/> an expression names <paramref name="name"/>, or null: a space more or
    /// fewer at the end names another (<see cref="JetTextComparer.SpacedNames"/>).</summary>
    private static ColumnDef? Lookup(TableDefinition table, string name) =>
        table.FindColumn(name) is { } column && new JetTextComparer.SpacedNames(table.Names).Equals(column.Name, name)
            ? column : null;

    /// <summary>Builds the envelope for <paramref name="value"/> — the inverse of
    /// <see cref="Decode"/>. A Null result is a zero-length payload, not an absent one: the column's
    /// null-bitmap bit stays set either way (§3.4a).</summary>
    public static byte[] Encode(ColumnDef column, object? value, JetFormatBase format)
    {
        JetDataType type = StoredType(column, 0);
        byte[] payload = value is null ? [] : EncodePayload(column, type, value, format);

        var envelope = new byte[MinimumSize + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(envelope.AsSpan(HeaderSize, LengthSize), (uint)payload.Length);
        payload.CopyTo(envelope.AsSpan(HeaderSize + LengthSize));
        return envelope;
    }

    /// <summary>Two payloads the ordinary codec would get wrong.
    /// <para><b>Boolean</b>: a real Boolean column carries its value in the null bitmap and never reaches the
    /// codec, so the codec has no Boolean case. A calculated one stores a single byte inside the envelope —
    /// <c>FF</c> or <c>00</c>.</para>
    /// <para><b>Text</b>: ACE compresses a calculated <b>Text</b> column's payload even though the column's
    /// extended flags carry <c>0xC0</c> (calculated) and not <c>0x01</c> (compressed-Unicode capable), so the
    /// capable flag must not gate it — the same exemption inline long values already get. The
    /// under-three-character rule still applies and is ACE's: <c>"hello-x"</c> compresses, <c>"-x"</c> stays
    /// UTF-16.</para>
    /// <para>A calculated <b>Memo</b> — the one carrying a long-value map — is <b>never</b> compressed,
    /// whatever its length, and <see cref="StoredType"/> folding Memo onto Text is what hid that. Measured:
    /// ACE stores <c>"hello-memo"</c> as 20 bytes of UTF-16 in a Memo column and <c>"hello-x"</c> as 9
    /// compressed bytes in a Text one. It decides more than the bytes, because compressing shrinks the
    /// envelope back under the 64-byte inline limit and so decides whether the value reaches a page at all.
    /// </para>
    /// </summary>
    private static byte[] EncodePayload(ColumnDef column, JetDataType type, object value, JetFormatBase format)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        switch (type)
        {
            case JetDataType.Boolean:
                return [Convert.ToBoolean(value, culture) ? (byte)0xFF : (byte)0x00];
            case JetDataType.FixedPoint:
                return EncodeDecimal((decimal)value);
            case JetDataType.Text:
                {
                    string text = Convert.ToString(value, culture) ?? "";
                    // ACE cuts a calculated Text result (not a Memo) to the characters its declared length holds as
                    // UTF-16 past the envelope — 243 under the constant 509 — before compressing, so a result that
                    // compresses is cut too. A longer payload is a row ACE's OLE DB reader refuses.
                    int fits = (column.Length - MinimumSize) / 2;
                    if (!column.HasLongValueMap && text.Length > fits) text = text[..fits];
                    byte[] utf16 = Types.JetTypeCodec.EncodeUtf16(text);
                    if (column.HasLongValueMap) return utf16;        // a calculated Memo: never compressed
                    return Types.JetTypeCodec.TryCompressText(column, text, requireCapableFlag: false) ?? utf16;
                }
            default:
                return Types.JetTypeCodec.Encode(column, type, value, format);
        }
    }

    /// <summary>Decodes the cached result inside <paramref name="envelope"/>, or <c>null</c> when the
    /// expression evaluated to Null (ACE stores that as a zero-length payload, not a cleared null bit).
    /// Throws when the cached state is an <b>error</b> rather than a value.</summary>
    public static object? Decode(ColumnDef column, ReadOnlySpan<byte> envelope, Types.DateTimeProjection dateTimes)
    {
        // A calculated column without the evaluate bit (extended flag 0x80) is one ACE will not evaluate: it refuses
        // every read of it, whatever the stored envelope holds.
        if (!column.EvaluatesExpression)
            throw new Calculated.CalculatedExpressionException(
                $"Calculated column '{column.Name}' contains an invalid expression: its descriptor lacks the flag that "
                + "lets the expression be evaluated.");

        // The width first: a slot too short to be an envelope is damage, and its first four bytes are no status.
        ReadOnlySpan<byte> payload = Payload(envelope, column);

        // A failed expression is cached as its VBA error number with no payload, so it is NOT a Null even
        // though it has a Null's empty payload -- and reading it as one is a silent wrong answer, on a value
        // neither engine re-derives. ACE will not hand back such a row at all.
        if (Status(envelope) is not 0 and var error)
            throw new Calculated.CalculatedExpressionException(
                $"Calculated column '{column.Name}' holds a cached error, not a value: "
                + $"{VbaErrorText(error)}. Its expression is '{column.CalculatedExpression ?? "(unknown)"}'.");

        JetDataType type = StoredType(column, payload.Length);

        // A zero-length payload is a Null result -- EXCEPT for text, where it is the empty string. The two
        // are indistinguishable on disk (an empty string also encodes to nothing), and ACE resolves the
        // ambiguity towards "": `Left([A],2)` over a Null [A] stores an empty payload and ACE reads back
        // "", while the same empty payload under a DateTime result type reads back Null.
        if (payload.Length == 0)
            return type == JetDataType.Text ? "" : null;

        return type == JetDataType.FixedPoint
            ? DecodeDecimal(column, payload)
            : Types.JetTypeCodec.Decode(column, type, payload, dateTimes);
    }

    /// <summary>A Decimal result's payload: not the 17 bytes a Decimal column stores but OLE Automation's 16-byte
    /// <c>DECIMAL</c>, tagged as a VARIANT holds one — <c>0E 00</c> (<c>VT_DECIMAL</c>, in the struct's reserved word),
    /// the scale, the sign (<c>0x80</c> negative), the high 32 bits of the 96-bit magnitude, then its low 64, all
    /// little-endian. The scale is the value's own: the column declares precision and scale 0 (verified vs ACE: DAO's
    /// <c>[Qty]*1.5</c> caches 4.5 as <c>0E 00 01 00 00000000 2D00000000000000</c> and -10.5 with sign <c>80</c> and
    /// magnitude <c>69</c>; <c>[Qty]/7</c> over 3 has scale 15, <c>[Price]*1.25</c> over a Currency 2.5 scale 6).</summary>
    private static decimal DecodeDecimal(ColumnDef column, ReadOnlySpan<byte> payload)
    {
        if (payload.Length != DecimalSize || BinaryPrimitives.ReadUInt16LittleEndian(payload) != VariantDecimal
            || payload[DecimalScale] > 28 || (payload[DecimalSign] & ~DecimalNegative) != 0)
            throw new InvalidDataException(
                $"Calculated column '{column.Name}' holds a {payload.Length}-byte Decimal result that is not a "
                + $"VT_DECIMAL: {Convert.ToHexString(payload)}.");

        uint hi = BinaryPrimitives.ReadUInt32LittleEndian(payload[DecimalHigh..]);
        ulong low = BinaryPrimitives.ReadUInt64LittleEndian(payload[DecimalLow..]);
        return new decimal((int)(uint)low, (int)(uint)(low >> 32), (int)hi,
            payload[DecimalSign] == DecimalNegative, payload[DecimalScale]);
    }

    /// <summary>The inverse of <see cref="DecodeDecimal"/>.</summary>
    private static byte[] EncodeDecimal(decimal value)
    {
        int[] bits = decimal.GetBits(value); // [low, mid, high, flags]: scale in bits 16-23, sign in bit 31
        var payload = new byte[DecimalSize];
        BinaryPrimitives.WriteUInt16LittleEndian(payload, VariantDecimal);
        payload[DecimalScale] = value.Scale;
        payload[DecimalSign] = decimal.IsNegative(value) ? DecimalNegative : (byte)0;
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(DecimalHigh), (uint)bits[2]);
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(DecimalLow), (uint)bits[0] | ((ulong)(uint)bits[1] << 32));
        return payload;
    }

    private const int DecimalSize = 16, DecimalScale = 2, DecimalSign = 3, DecimalHigh = 4, DecimalLow = 8;
    private const ushort VariantDecimal = 0x000E;
    private const byte DecimalNegative = 0x80;

    /// <summary>The envelope's leading status: 0 when the expression produced a value, otherwise the VBA
    /// runtime error number it raised. Read only after <see cref="Payload"/> has checked the width.</summary>
    private static uint Status(ReadOnlySpan<byte> envelope) =>
        BinaryPrimitives.ReadUInt32LittleEndian(envelope[..StatusSize]);

    /// <summary>Names the VBA errors a calculated expression can actually raise, so the message says what
    /// went wrong rather than quoting a number. Measured: <c>CDbl(Null)</c> caches 94 and <c>CDbl('hello')</c>
    /// caches 13 — the conversions raise rather than propagating, which is why they can fail at all.</summary>
    private static string VbaErrorText(uint error) => error switch
    {
        5 => "VBA error 5, invalid procedure call or argument",
        6 => "VBA error 6, overflow",
        11 => "VBA error 11, division by zero",
        13 => "VBA error 13, type mismatch",
        94 => "VBA error 94, invalid use of Null",
        _ => $"VBA error {error}",
    };

    /// <summary>
    /// The type the payload is actually encoded in.
    /// <para><see cref="ColumnDef.CalculatedResultType"/> — the <c>ResultType</c> property of the table's
    /// <c>LvProp</c> blob — is the authority, and is used whenever it is present. The descriptor's
    /// <see cref="ColumnDef.Type"/> is the promoted storage type of the *expression*, which need not agree:
    /// a <c>CDbl</c> expression on a column declared LONG has descriptor Double, <c>ResultType</c> Int32 and
    /// a four-byte payload.</para>
    /// <para>The width rule below is only the fallback for a file whose blob is missing or damaged. It
    /// reverses ACE's promotion (Boolean→Int16, Byte/Int16→Int32, Single→Double), which is correct while the
    /// declared and expression types agree — every column DAO authors — and wrong when they do not.</para>
    /// </summary>
    private static JetDataType StoredType(ColumnDef column, int payloadLength)
    {
        JetDataType type = column.CalculatedResultType ?? column.Type switch
        {
            JetDataType.Int16 when payloadLength == 1 => JetDataType.Boolean,
            JetDataType.Int32 when payloadLength == 1 => JetDataType.Byte,
            JetDataType.Int32 when payloadLength == 2 => JetDataType.Int16,
            JetDataType.Double when payloadLength == 4 => JetDataType.Single,
            _ => column.Type,
        };

        // A Memo result is plain text INSIDE the envelope — the long-value indirection wraps the whole
        // envelope and the caller has already resolved it, so the codec's Memo branch (which hands back a
        // raw descriptor) must not run here.
        return type == JetDataType.Memo ? JetDataType.Text : type;
    }

    /// <summary>The stored value inside <paramref name="envelope"/>, ready for the ordinary type codec.</summary>
    public static ReadOnlySpan<byte> Payload(ReadOnlySpan<byte> envelope, ColumnDef column)
    {
        if (envelope.Length < MinimumSize)
            throw new InvalidDataException(
                $"Calculated column '{column.Name}' has a {envelope.Length}-byte stored value; " +
                $"its envelope needs at least {MinimumSize}.");

        uint length = BinaryPrimitives.ReadUInt32LittleEndian(envelope.Slice(HeaderSize, LengthSize));
        if (length > envelope.Length - MinimumSize)
            throw new InvalidDataException(
                $"Calculated column '{column.Name}' declares a {length}-byte value inside a " +
                $"{envelope.Length}-byte envelope.");

        return envelope.Slice(HeaderSize + LengthSize, (int)length);
    }
}