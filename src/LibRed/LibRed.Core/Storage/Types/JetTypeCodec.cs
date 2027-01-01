using EntityFrameworkCore.Jet.Data;
using LibRed.Catalog;
using LibRed.Formats;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace LibRed.Storage.Types;

internal enum DateTimeProjection { Scalar, RowValue, StoredBytes }

/// <summary>
/// Decodes and encodes individual column values in their on-disk byte representation. Centralises
/// the per-type quirks: the 1899-12-30 OLE date epoch, Jet CURRENCY (scaled int64),
/// GUID byte order, and UTF-16LE text. A memo/OLE value that lives on LVAL pages is handled as its
/// descriptor here — resolving the pages needs page access this codec deliberately does not have, and is
/// <c>RowCodec</c>'s job through its <c>LongValueStore</c>.
/// </summary>
public static class JetTypeCodec
{
    /// <summary>Decodes a single non-null column value from its raw bytes.</summary>
    public static object? Decode(ColumnDef column, ReadOnlySpan<byte> value) => Decode(column, column.Type, value);

    /// <summary>Decodes <paramref name="value"/> as <paramref name="type"/> rather than the column's declared
    /// type. Only a calculated column needs this: ACE promotes its descriptor type to a wider storage type
    /// (Boolean→Int16, Byte/Int16→Int32, Single→Double) while storing the payload at its natural width, so the
    /// stored width is what says how to read it. <paramref name="column"/> still supplies the name for errors
    /// and the scale for <c>FixedPoint</c>.</summary>
    // Keep type dispatch and width validation in the row decoder's hot loop. The ordinary inlining
    // budget otherwise leaves a call per value and prevents the JIT optimising the surrounding branches.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static object? Decode(ColumnDef column, JetDataType type, ReadOnlySpan<byte> value,
        DateTimeProjection dateTimes = DateTimeProjection.Scalar)
    {
        int expectedLength = type switch
        {
            JetDataType.Byte => 1,
            JetDataType.Int16 => 2,
            JetDataType.Int32 or JetDataType.Single or JetDataType.Complex => 4,
            JetDataType.Int64 or JetDataType.Double or JetDataType.DateTime or JetDataType.Currency => 8,
            JetDataType.Guid => 16,
            JetDataType.FixedPoint => NumericLength,
            JetDataType.DateTimeExtended => ExtendedDateTimeLength,
            _ => -1,
        };
        if (expectedLength >= 0 && value.Length != expectedLength)
            throw new InvalidDataException(
                $"Column '{column.Name}' ({type}) has {value.Length} bytes; expected {expectedLength}.");

        switch (type)
        {
            case JetDataType.Boolean:
                return value.Length > 0 && value[0] != 0;
            case JetDataType.Byte:
                return value[0];
            case JetDataType.Int16:
                return BinaryPrimitives.ReadInt16LittleEndian(value);
            case JetDataType.Int32:
                return BinaryPrimitives.ReadInt32LittleEndian(value);
            // A Complex column's four bytes are an Int32 **complex id**, not a long-value descriptor: the
            // column carries the auto-number flag and its ids come from the table's 0x1C counter, one per
            // row. The values themselves live in a per-column flat table — see <see cref="ComplexColumn"/>.
            case JetDataType.Complex:
                return BinaryPrimitives.ReadInt32LittleEndian(value);
            case JetDataType.Int64: // ACE 16 BIGINT
                return BinaryPrimitives.ReadInt64LittleEndian(value);
            case JetDataType.Single:
                return BinaryPrimitives.ReadSingleLittleEndian(value);
            case JetDataType.Double:
                return BinaryPrimitives.ReadDoubleLittleEndian(value);
            case JetDataType.DateTime:
                double serial = BinaryPrimitives.ReadDoubleLittleEndian(value);
                if (!TryFromOaDate(serial, out DateTime date))
                    throw new InvalidDataException($"Column '{column.Name}' holds {serial}, which is not a date.");
                object boxed = date;
                // FromOADate keeps whole milliseconds, so a serial finer than that keeps its field (see ToOaDate).
                if (BitConverter.DoubleToInt64Bits(date.ToOADate()) != BitConverter.DoubleToInt64Bits(serial))
                    StoredDateTimeFields.Add(boxed, value.ToArray());
                return boxed;
            case JetDataType.DateTimeExtended: // ACE 17 DATETIME2
                return ProjectExtendedDateTime(value, dateTimes);
            case JetDataType.Currency:
                return CurrencyFromScaled(BinaryPrimitives.ReadInt64LittleEndian(value));
            case JetDataType.Guid:
                return new Guid(value[..16]);
            case JetDataType.Text:
                return DecodeText(value);
            case JetDataType.Binary:
            case JetDataType.BigBinary:
                return value.ToArray();
            case JetDataType.FixedPoint:
                return DecodeNumeric(value, column.Scale);

            // Long values live on LVAL pages, so the inline bytes are only a descriptor. Resolving them needs
            // page access this codec deliberately does not have: RowCodec holds the LongValueStore and
            // substitutes the real value, and hands the raw bytes here only when it has none.
            case JetDataType.Memo:
            case JetDataType.Ole:
            default:
                return value.ToArray();
        }
    }

    private enum ExtendedDateTimeForm { PrecisionSeven, OtherText, Timestamp }

    /// <summary>
    /// Decodes an ACE 17 DATETIME2 value: a fixed 42-byte ASCII string
    /// "&lt;day&gt;:&lt;time&gt;:&lt;precision&gt;" where <c>day</c> is the .NET day number and
    /// <c>time</c> counts units of 10^-<c>precision</c> seconds within the day — 100-ns ticks at precision 7, whole
    /// seconds at 0. Both are zero-padded to 19 digits (verified vs ACE: <c>…0737790:0000000000000011045:0</c> is
    /// 03:04:05 to its <c>Hour</c>, <c>Minute</c> and <c>Second</c>).
    /// </summary>
    /// <remarks>Every field can come off
    /// the row, so a damaged value must report as corruption like every other type, not escape as whatever
    /// primitive happens to fail first — a missing colon gave <c>s[..-1]</c>, a non-digit gave FormatException,
    /// and a plausible day number overflowed the tick multiply or the DateTime constructor. Neither number is range
    /// checked: ACE reads a time of 24 hours or more as that time on the day, and a day past 9999-12-31 as the OLE
    /// epoch day (see <see cref="ProjectExtendedDateTime"/>).</remarks>
    private static (long Day, long Time, int Precision, ExtendedDateTimeForm Form) DecodeExtendedDateTime(ReadOnlySpan<byte> value)
    {
        if (value.Length != ExtendedDateTimeLength)
            throw new InvalidDataException($"A Date/Time Extended field requires {ExtendedDateTimeLength} bytes.");
        if (value[TimestampSize..].IndexOfAnyExcept((byte)0) < 0)
        {
            var (date, ticks) = Math.DivRem(DecodeOleDbTimestamp(value).Ticks, TimeSpan.TicksPerDay);
            return (date, ticks, ExtendedDateTimePrecision, ExtendedDateTimeForm.Timestamp);
        }

        // DAO can terminate the text before byte 41 and leave bytes after the NUL in the field.
        int terminator = value.IndexOf((byte)0);
        ReadOnlySpan<byte> text = terminator < 0 ? value : value[..terminator];
        int first = text.IndexOf((byte)':');
        int last = text.LastIndexOf((byte)':');
        var culture = CultureInfo.InvariantCulture;
        if (first < 0 || first == last ||
            !long.TryParse(text[..first], NumberStyles.None, culture, out long day) ||
            !long.TryParse(text[(first + 1)..last], NumberStyles.None, culture, out long time) ||
            !int.TryParse(text[(last + 1)..].TrimEnd((byte)' '), NumberStyles.None, culture, out int precision))
            throw new InvalidDataException($"Invalid Date/Time Extended field: \"{Encoding.ASCII.GetString(text)}\".");

        ExtendedDateTimeUnit(precision); // refuses a precision outside 0 through 7

        var form = first == 19 && last == 39 && terminator == 41 && precision == ExtendedDateTimePrecision
            ? ExtendedDateTimeForm.PrecisionSeven : ExtendedDateTimeForm.OtherText;
        return (day, time, precision, form);
    }

    // A projected column travels through object-valued rows as a boxed DateTime. Keep its original field
    // with that box when the date alone cannot reproduce it. A fresh literal or a computed DateTime has
    // its own box. Equal dates from different records can therefore be copied or sought independently.
    // A Date/Time field is 8 bytes and a Date/Time Extended one 42, so each type takes back only its own.
    private static readonly ConditionalWeakTable<object, byte[]> StoredDateTimeFields = new();

    /// <summary>The field <paramref name="value"/> was decoded from, when it is <paramref name="length"/> bytes long.</summary>
    private static byte[]? StoredDateTimeField(object value, int length) =>
        value is DateTime && StoredDateTimeFields.TryGetValue(value, out byte[]? field) && field.Length == length ? field : null;

    internal static object ProjectExtendedDateTime(ReadOnlySpan<byte> field, DateTimeProjection projection = DateTimeProjection.RowValue)
    {
        if (projection == DateTimeProjection.StoredBytes) return field.ToArray();
        var (day, time, precision, form) = DecodeExtendedDateTime(field);
        Int128 ticks = ExtendedDateTimeDay(day).Ticks + (Int128)time * ExtendedDateTimeUnit(precision);
        if (ticks > DateTime.MaxValue.Ticks)
            return projection == DateTimeProjection.RowValue ? field.ToArray()
                : throw new OverflowException("The stored Access value exceeds the range of DateTime.");
        object date = new DateTime((long)ticks);
        if (form != ExtendedDateTimeForm.PrecisionSeven || day > MaxExtendedDay || time >= TimeSpan.TicksPerDay)
            StoredDateTimeFields.Add(date, field.ToArray());
        return date;
    }

    /// <summary>The last day number a DATETIME2 reads as a date: 9999-12-31.</summary>
    private const long MaxExtendedDay = 3652058;

    /// <summary>The day a stored day number reads as: ACE reads one past 9999-12-31 as the OLE epoch day.</summary>
    private static DateTime ExtendedDateTimeDay(long day) =>
        day > MaxExtendedDay ? OleEpoch : new DateTime(day * TimeSpan.TicksPerDay);

    /// <summary>The most fractional digits a DATETIME2's time field carries: 100-ns ticks.</summary>
    internal const byte ExtendedDateTimePrecision = 7;

    /// <summary>Projects the stored day and time when an ALTER converts a Date/Time Extended field.</summary>
    internal static object ConvertExtendedDateTime(byte[] field, JetDataType target)
    {
        if (target == JetDataType.Boolean) return true;
        var (day, time, precision, form) = DecodeExtendedDateTime(field);
        if (form == ExtendedDateTimeForm.Timestamp)
            return target is JetDataType.Text or JetDataType.Memo ? DecodeUtf16(field)
                : throw new InvalidCastException();
        if (target == JetDataType.DateTime)
        {
            var date = (DateTime)ProjectExtendedDateTime(field, DateTimeProjection.Scalar);
            return date.AddTicks(-(date.Ticks % TimeSpan.TicksPerSecond));
        }
        if (target is JetDataType.Text or JetDataType.Memo)
        {
            long second = TimeSpan.TicksPerSecond / ExtendedDateTimeUnit(precision); // units in a second
            return string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{ExtendedDateTimeDay(day):MM/dd/yyyy} {time / (second * 3600):D2}:{time / (second * 60) % 60:D2}:{time / second % 60:D2}.{time % second:D7}");
        }
        throw new InvalidCastException();
    }

    private static long ExtendedDateTimeUnit(int precision)
    {
        if (precision is < 0 or > ExtendedDateTimePrecision)
            throw new InvalidDataException($"A Date/Time Extended value has invalid precision {precision}.");
        long ticks = 1;
        for (int place = precision; place < ExtendedDateTimePrecision; place++) ticks *= 10;
        return ticks;
    }

    /// <summary>
    /// The other form a DATETIME2 holds: OLE DB's 16-byte <c>DBTIMESTAMP</c> — year, month, day, hour, minute and second
    /// as little-endian uint16, then the fraction in nanoseconds as a uint32 — zero-padded to the 42 bytes. ACE's OLE DB
    /// provider stores it on an ADO Recordset's AddNew or Update instead of the text form (verified: 2021-03-04 05:06:07
    /// stores <c>E5070300 04000500 06000700 00000000</c> and 26 zeros). ACE itself evaluates nothing over such a value;
    /// LibRed reads the date it holds.
    /// Both text forms extend beyond the 16 bytes occupied by the timestamp.
    /// </summary>
    private static DateTime DecodeOleDbTimestamp(ReadOnlySpan<byte> value)
    {
        Span<int> part = stackalloc int[6]; // year, month, day, hour, minute, second
        for (int i = 0; i < part.Length; i++) part[i] = BinaryPrimitives.ReadUInt16LittleEndian(value[(i * 2)..]);
        uint fraction = BinaryPrimitives.ReadUInt32LittleEndian(value[12..]);
        try
        {
            if (fraction >= 1_000_000_000) throw new ArgumentOutOfRangeException(nameof(value));
            return new DateTime(part[0], part[1], part[2], part[3], part[4], part[5]).AddTicks(fraction / 100);
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new InvalidDataException(
                $"A Date/Time Extended value in the OLE DB timestamp form is not a date: {Convert.ToHexString(value[..TimestampSize])}.");
        }
    }

    /// <summary>The width of an OLE DB <c>DBTIMESTAMP</c>.</summary>
    private const int TimestampSize = 16;

    /// <summary>
    /// Encodes an ACE 17 DATETIME2 value — the inverse of <see cref="DecodeExtendedDateTime"/>. The 42 bytes are
    /// ASCII <c>"&lt;day&gt;:&lt;time&gt;:&lt;precision&gt;"</c>: the .NET day number and the 100-ns ticks within
    /// that day, each zero-padded to 19 digits so byte order equals chronological order, then the fractional
    /// precision — 41 characters, NUL-padded to the field's 42 (19 + 1 + 19 + 1 + 1 = 41).
    /// </summary>
    /// <remarks>
    /// <para>The padding byte is <c>0x00</c>, not a space: verified by reading the row bytes ACE itself wrote
    /// (<c>… 3A 37 00</c>). It matters beyond byte-faithfulness — the whole 42 bytes go into the index key
    /// verbatim (see <c>IndexKeyCodec</c>), so a space there would put every key we wrote out of step with
    /// ACE's and make its seeks miss our rows.</para>
    /// <para>A fresh scalar insert uses seven places. An assigned update truncates to the destination's
    /// descriptor scale, except that a stored field already at that precision stays as it is. Index maintenance and
    /// physical copies retain the entire stored field.</para>
    /// </remarks>
    internal static byte[] EncodeExtendedDateTime(object value, byte? precision = null)
    {
        long day, ticks;
        byte[]? field = value as byte[];
        bool projected = field is null && (field = StoredDateTimeField(value, ExtendedDateTimeLength)) is not null;
        if (field is not null)
        {
            (day, ticks, int stored, ExtendedDateTimeForm form) = DecodeExtendedDateTime(field);
            if (precision is null || form == ExtendedDateTimeForm.Timestamp || stored == precision) return projected ? (byte[])field.Clone() : field;
            ticks = checked(ticks * ExtendedDateTimeUnit(stored));
        }
        else
        {
            // Round the fraction separately: at the end of a day ACE writes 24:00 on the original day,
            // including on 9999-12-31, where a carry into a CLR DateTime would overflow.
            long carry = 0;
            if (value is string text)
            {
                // An hour of 24: ACE stores yyyy-MM-ddT24:00:00 as the end of that day and refuses every other
                // spelling. The runtime reads them all as the next day from .NET 11 and refuses them before.
                int colon = text.IndexOf(':');
                if (colon >= 2 && text.AsSpan(colon - 2, 2) is "24" && (colon == 2 || !char.IsAsciiDigit(text[colon - 3])))
                {
                    ReadOnlySpan<char> rest = text.AsSpan(colon);
                    if (colon < 3 || text[colon - 3] != 'T' || !rest.StartsWith(":00:00")
                        || rest.Length > 6 && (rest[6] != '.' || rest[7..].ContainsAnyExcept('0')))
                        throw new FormatException($"'{text}' has an hour of 24, which is not a time.");
                    value = text = string.Concat(text.AsSpan(0, colon - 2), "00", rest);
                    carry = TimeSpan.TicksPerDay;
                }
                int dot = text.LastIndexOf('.');
                if (dot > 0 && text.AsSpan(0, dot).Contains(':'))
                {
                    int end = dot + 1;
                    while (end < text.Length && char.IsAsciiDigit(text[end])) end++;
                    int discarded = dot + 1 + ExtendedDateTimePrecision;
                    if (end > discarded)
                    {
                        carry = text[discarded] >= '5' ? 1 : 0;
                        value = string.Concat(text.AsSpan(0, discarded), text.AsSpan(end));
                    }
                }
            }
            // Text with a time and no date is that time on the epoch. Read without a default date it comes back on
            // 0001-01-01, as text naming that day does; only the latter keeps it when read the ordinary way.
            DateTime date = value is string input
                && DateTime.TryParse(input, CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out DateTime read)
                    ? read.Date == default && DateTime.Parse(input, CultureInfo.InvariantCulture).Date != default
                        ? OleEpoch + read.TimeOfDay : read
                    : Convert.ToDateTime(value, CultureInfo.InvariantCulture);
            (day, ticks) = Math.DivRem(date.Ticks, TimeSpan.TicksPerDay);
            ticks += carry;
        }
        byte scale = precision ?? ExtendedDateTimePrecision;
        long time = ticks / ExtendedDateTimeUnit(scale);

        string encoded = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{day:D19}:{time:D19}:{scale}");

        byte[] bytes = new byte[ExtendedDateTimeLength];
        Encoding.ASCII.GetBytes(encoded, bytes);   // the 42nd byte stays 0x00
        return bytes;
    }

    /// <summary>The fixed on-disk width of a DATETIME2 (Date/Time Extended) value.</summary>
    internal const int ExtendedDateTimeLength = 42;

    // A Decimal/Numeric value's fixed layout: a sign byte, then a 128-bit magnitude as four 32-bit little-endian
    // words in big-endian word order — top, high, middle, low.
    private const int NumericLength = 17;
    private const byte NumericNegative = 0x80; // in the sign byte, at 0
    private const int NumericTopWord = 1, NumericHighWord = 5, NumericMidWord = 9, NumericLowWord = 13;

    /// <summary>
    /// Decodes a Jet Decimal/Numeric value (<see cref="NumericLength"/> bytes): a sign byte
    /// (<see cref="NumericNegative"/> = negative) followed by a 128-bit magnitude stored as four 32-bit
    /// little-endian words in big-endian word order (the low word last). The value is the magnitude divided by
    /// 10^scale.
    /// </summary>
    private static decimal DecodeNumeric(ReadOnlySpan<byte> value, byte scale)
    {
        bool negative = (value[0] & NumericNegative) != 0;
        uint lo = BinaryPrimitives.ReadUInt32LittleEndian(value.Slice(NumericLowWord, sizeof(uint)));
        uint mid = BinaryPrimitives.ReadUInt32LittleEndian(value.Slice(NumericMidWord, sizeof(uint)));
        uint hi = BinaryPrimitives.ReadUInt32LittleEndian(value.Slice(NumericHighWord, sizeof(uint)));
        uint top = BinaryPrimitives.ReadUInt32LittleEndian(value.Slice(NumericTopWord, sizeof(uint)));

        if (top != 0)
            throw new OverflowException("Numeric value exceeds the range of System.Decimal.");

        return new decimal((int)lo, (int)mid, (int)hi, negative, scale);
    }

    /// <summary>
    /// Decodes a Jet text value, honoring compressed Unicode. A value beginning with the <c>FF FE</c> marker
    /// is compressed: it starts in 1-byte-per-character mode, and every <c>0x00</c> byte at a character
    /// boundary toggles between that and 2-byte UTF-16LE. Without the marker the value is plain UTF-16LE.
    /// </summary>
    /// <remarks>
    /// The toggling (mixed) form is not hypothetical and ACE writes it readily: <c>café中</c> is stored as
    /// <c>FF FE 63 61 66 E9 00 2D 4E</c> — "café" compressed, a switch, then 中. Decoding such a value as a
    /// single Latin1 run, as this used to, silently returns <c>café\0-N</c>: wrong data from a file Access
    /// wrote, with no error. Access's UI defaults Unicode Compression to Yes, so mixed-script text in a real
    /// database reaches this path routinely.
    /// <para>
    /// A character whose UTF-16LE <b>low</b> byte is <c>0x00</c> — U+4E00 is <c>00 4E</c> — would be
    /// indistinguishable from a switch. ACE resolves that by not using the mixed form at all when one is
    /// present: <c>aaaaa中</c> is mixed, <c>aaaaa一</c> is plain UTF-16. It also uses the form only when it
    /// strictly saves space, so <c>abc中</c> (8 bytes either way) stays UTF-16. Both measured in
    /// <c>MixedCompressionAccessTests</c>, and together they are what make toggling on <c>0x00</c> safe.
    /// </para>
    /// </remarks>
    public static string DecodeText(ReadOnlySpan<byte> value)
    {
        if (value.Length < 2 || value[0] != 0xFF || value[1] != 0xFE)
            return DecodeUtf16(value);

        // With no switch byte the whole value stays in 1-byte mode, where each byte is the character of the
        // same number — which is Latin-1 exactly. It is the common case by far, and one vectorised call.
        ReadOnlySpan<byte> body = value[2..];
        if (!body.Contains((byte)0x00))
            return Encoding.Latin1.GetString(body);

        return DecodeMixedText(body);
    }

    // The mixed-mode buffer belongs only to text containing compression switches. Keeping its stack
    // allocation out of DecodeText lets ordinary UTF-16 and Latin-1 reads use the small common path.
    private static string DecodeMixedText(ReadOnlySpan<byte> body)
    {
        // Every character takes at least one byte, so the body's length bounds the decoded length.
        char[]? rented = null;
        Span<char> chars = body.Length <= 256
            ? stackalloc char[256]
            : (rented = System.Buffers.ArrayPool<char>.Shared.Rent(body.Length));
        int count = 0;
        bool oneByte = true;
        for (int i = 0; i < body.Length;)
        {
            if (body[i] == 0x00) { oneByte = !oneByte; i++; continue; }
            if (oneByte) { chars[count++] = (char)body[i]; i++; }
            else
            {
                if (i + 1 >= body.Length) break;   // a truncated trailing pair: take what is whole
                chars[count++] = (char)(body[i] | (body[i + 1] << 8));
                i += 2;
            }
        }

        string text = new(chars[..count]);
        if (rented is not null)
            System.Buffers.ArrayPool<char>.Shared.Return(rented);
        return text;
    }

    /// <summary>A CURRENCY's stored int64 (the value × 10,000) as the decimal <c>raw / 10000m</c> gives — the same
    /// value <b>and</b> the same scale, which shows in its text.</summary>
    /// <remarks>Decimal division returns the smallest scale that holds the quotient exactly, so it amounts to
    /// dropping the four places' trailing zeros. Doing that on the integer skips a full decimal divide per value,
    /// which was a scan's single largest cost after text. <c>CurrencyDecodeTests</c> holds the two equal, bits
    /// and all.</remarks>
    internal static decimal CurrencyFromScaled(long raw)
    {
        byte scale = CurrencyScale;
        // Strip pairs first: stored money commonly ends in two zeros. This keeps the same minimal
        // decimal scale while avoiding a separate division and loop branch for each zero.
        if (raw % 100 == 0)
        {
            raw /= 100;
            scale -= 2;
            if (raw % 100 == 0)
            {
                raw /= 100;
                scale -= 2;
            }
        }
        if (scale > 0 && raw % 10 == 0)
        {
            raw /= 10;
            scale--;
        }

        // |long.MinValue| does not fit a long, so the magnitude is taken in unsigned arithmetic.
        ulong magnitude = raw < 0 ? (ulong)(-(raw + 1)) + 1 : (ulong)raw;
        return new decimal((int)(uint)magnitude, (int)(uint)(magnitude >> 32), 0, raw < 0, scale);
    }

    /// <summary>A value as a CURRENCY stores it — the inverse of <see cref="CurrencyFromScaled"/>: a Double or Single as
    /// <see cref="CurrencyToScaled(double)"/> makes it, anything else the decimal (through <see cref="JetDecimalConverter"/>,
    /// never the runtime's conversion) to four places, half to even. Past a Currency is an overflow.</summary>
    internal static long CurrencyToScaled(object value, IFormatProvider c)
    {
        if (value is double or float) return CurrencyToScaled(System.Convert.ToDouble(value, c));
        decimal number = decimal.Round(JetDecimalConverter.ToDecimal(value, c), CurrencyScale, MidpointRounding.ToEven);
        return Math.Abs(number) <= 922337203685477.5807m || number == -922337203685477.5808m
            ? (long)(number * CurrencyFactor)
            : throw new OverflowException($"Overflow: {number} is outside the range of a Currency.");
    }

    /// <summary>A Double (or a Single, widened, which is exact) as a Currency stores it: its exact binary value × 10,000,
    /// rounded half to even — not first cut to its 15 (or 7) significant digits as a Decimal conversion is (measured,
    /// CCur and a stored Currency alike: 0.00005 is 0.0001, 2.00005 is 2.0000, the Single 2.00005 is 2.0001, the tie
    /// 0.03125 is 0.0312 and 0.09375 is 0.0938). Past a Currency is an overflow.</summary>
    private static long CurrencyToScaled(double value)
    {
        if (!double.IsFinite(value)) throw new OverflowException($"Overflow: {value} is outside the range of a Currency.");
        ulong bits = BitConverter.DoubleToUInt64Bits(value);
        int field = (int)((bits >> 52) & 0x7FF);
        ulong mantissa = bits & 0xF_FFFF_FFFF_FFFFUL;
        if (field == 0 && mantissa == 0) return 0;
        if (field != 0) mantissa |= 1UL << 52;
        int exponent = (field == 0 ? 1 : field) - 1075; // value = mantissa × 2^exponent, exactly

        // A whole binary exponent means at least 2^52, past a Currency's 2^63 units / 10,000.
        if (exponent >= 0) throw new OverflowException($"Overflow: {value} is outside the range of a Currency.");

        // The value × 10,000, which fits 67 bits before the binary exponent applies.
        UInt128 scaled = (UInt128)mantissa * 10000;
        if (-exponent >= 128)
            scaled = 0; // under 2^67 × 2^-128, about 2^-61 of a unit: nowhere near half of one
        else
        {
            int shift = -exponent;
            UInt128 whole = scaled >> shift, rest = scaled - (whole << shift), half = (UInt128)1 << (shift - 1);
            scaled = rest > half || (rest == half && (whole & 1) == 1) ? whole + 1 : whole;
        }
        // A CY is an int64: up to 2^63 - 1 units, and 2^63 below zero.
        if (scaled > (value < 0 ? (UInt128)long.MaxValue + 1 : long.MaxValue))
            throw new OverflowException($"Overflow: {value} is outside the range of a Currency.");
        return value < 0 ? (long)(0 - (Int128)scaled) : (long)scaled;
    }

    /// <summary>A CURRENCY's fixed decimal places — OLE Automation's <c>CY</c>, an int64 scaled by 10,000.</summary>
    private const byte CurrencyScale = 4;
    private const decimal CurrencyFactor = 10000m;

    /// <summary>Plain UTF-16LE text: each two bytes are a character, half a surrogate pair included (verified vs ACE,
    /// which stores and reads one as it is).</summary>
    /// <remarks>Copied rather than decoded: the decoder's validation pass, counting and then converting, was most of a
    /// text column's cost, and it replaces such a half. An odd trailing byte still goes through it.</remarks>
    internal static string DecodeUtf16(ReadOnlySpan<byte> value)
    {
        if ((value.Length & 1) != 0) return Encoding.Unicode.GetString(value);
        if (BitConverter.IsLittleEndian)
            return new string(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>(value));
        var chars = new char[value.Length / 2];
        for (int i = 0; i < chars.Length; i++)
            chars[i] = (char)System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(value[(2 * i)..]);
        return new string(chars);
    }

    /// <summary>The inverse of <see cref="DecodeUtf16"/>: every character's two bytes as they are.</summary>
    internal static byte[] EncodeUtf16(string value)
    {
        if (BitConverter.IsLittleEndian)
            return System.Runtime.InteropServices.MemoryMarshal.AsBytes(value.AsSpan()).ToArray();
        var bytes = new byte[value.Length * 2];
        for (int i = 0; i < value.Length; i++)
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2 * i), value[i]);
        return bytes;
    }

    /// <summary>
    /// Encodes a non-null CLR value to its on-disk bytes — the inverse of
    /// <see cref="Decode(ColumnDef, ReadOnlySpan{byte})"/>.
    /// Boolean is not handled here (its value lives in the null bitmap). Text is written as UTF-16LE, or
    /// compressed (§7) when <see cref="TryCompressText"/> says ACE would. A memo/OLE value small enough to
    /// inline is written as an <b>inline</b> long value (see <see cref="EncodeInlineLongValue"/>); a larger
    /// one reaches here as the pre-built descriptor of a value
    /// <see cref="LibRed.Storage.RowInserter"/> has already put on LVAL pages.
    /// </summary>
    public static byte[] Encode(ColumnDef column, object value, JetFormatBase format) => Encode(column, column.Type, value, format);

    /// <summary>Encodes <paramref name="value"/> as <paramref name="type"/> rather than the column's declared
    /// type — the write-side counterpart of the <see cref="Decode(ColumnDef, JetDataType, ReadOnlySpan{byte})"/>
    /// overload, and needed for the same reason: a calculated column's payload is encoded in its
    /// <c>ResultType</c>, not in the promoted type its descriptor carries.</summary>
    internal static byte[] Encode(ColumnDef column, JetDataType type, object value, JetFormatBase format)
    {
        // A long value already written to an LVAL page arrives as its pre-built 12-byte reference
        // descriptor, which is written verbatim (memo/OLE columns only).
        if (value is LibRed.Storage.LongValueStore.DescriptorValue descriptor)
            return descriptor.Bytes;

        object stored = ToStoredValue(column, type, value);
        switch (type)
        {
            case JetDataType.Byte:
                return [(byte)stored];
            case JetDataType.Int16:
                return Bytes((short)stored, sizeof(short));
            case JetDataType.Int32:
            // The complex id, written as the Int32 it is — the values it names live in the column's flat
            // table and are not part of the row (see ComplexColumn).
            case JetDataType.Complex:
                return Bytes((int)stored, sizeof(int));
            case JetDataType.Int64:
                return Bytes((long)stored, sizeof(long));
            case JetDataType.Single:
                return Bytes(BitConverter.SingleToInt32Bits((float)stored), sizeof(float));
            case JetDataType.Double:
            case JetDataType.DateTime:
                return Bytes(BitConverter.DoubleToInt64Bits((double)stored), sizeof(double));
            case JetDataType.DateTimeExtended: // ACE 17 DATETIME2
                return (byte[])stored;
            case JetDataType.Currency:
                return Bytes((long)stored, sizeof(long));
            case JetDataType.Guid:
                return ((Guid)stored).ToByteArray();
            case JetDataType.Text:
                return EncodeText(column, (string)stored);
            case JetDataType.Binary:
            case JetDataType.BigBinary:
                return EncodeBinary(column, (byte[])stored);
            case JetDataType.FixedPoint when stored is decimal number:
                return EncodeNumeric(column, number);

            // Long values (memo/OLE): store the payload inline after the 12-byte descriptor (memo
            // text as UTF-16LE, OLE as raw bytes). LongValueStore reads this back via the inline flag. Only a
            // value the caller has already decided to inline reaches here; anything larger is written to LVAL
            // pages, single or chained, by LongValueStore before the row is encoded.
            case JetDataType.Memo:
                {
                    // An inline memo compresses whether or not the column was declared WITH COMPRESSION — the
                    // capable flag gates single-page values, not inline ones (see TryCompressText). Only values
                    // the caller has already decided to inline reach here, so no storage-form test is needed.
                    string memo = (string)stored;
                    return EncodeInlineLongValue(
                        TryCompressText(column, memo, requireCapableFlag: false) ?? EncodeUtf16(memo), format);
                }
            case JetDataType.Ole:
                return EncodeInlineLongValue((byte[])stored, format);

            default:
                throw new NotSupportedException($"Encoding {column.Type} is not supported yet.");
        }
    }

    /// <summary>
    /// <paramref name="value"/> converted to what a <paramref name="type"/> column stores: the row is written from
    /// it and every index key is built from it (<c>IndexKeyCodec</c>), so the two cannot disagree. A DateTime is its
    /// OLE-automation double and a Currency its scaled int64.
    /// </summary>
    /// <remarks>A value too wide for a fixed column passes through for the row encoder to refuse: an index seek
    /// builds its key here too, and should find nothing rather than throw.</remarks>
    internal static object ToStoredValue(ColumnDef column, JetDataType type, object value)
    {
        var c = System.Globalization.CultureInfo.InvariantCulture;
        value = NumberFromText(type, value);

        return type switch
        {
            JetDataType.Byte => Convert.ToByte(value, c),
            JetDataType.Int16 => Convert.ToInt16(value, c),
            JetDataType.Int32 or JetDataType.Complex => Convert.ToInt32(value, c),
            JetDataType.Int64 => Convert.ToInt64(value, c),
            JetDataType.Single => JetDecimalConverter.ToSingle(value, c),
            JetDataType.Double => JetDecimalConverter.ToDouble(value, c),
            JetDataType.DateTime => ToOaDate(column, value, c),
            JetDataType.DateTimeExtended => EncodeExtendedDateTime(value),
            JetDataType.Currency => CurrencyToScaled(value, c),
            // Coerced, not cast: a hard cast turned a string reaching a GUID column into an InvalidCastException
            // with no column named.
            JetDataType.Guid => AsGuid(value) switch
            {
                Guid g => g,
                // Bytes that are not a GUID's sixteen are refused as too small for the column, not as a mismatch.
                byte[] bytes => throw new InvalidOperationException(
                    $"The field '{column.Name}' is too small to accept the amount of data you attempted to add: "
                    + $"{bytes.Length} bytes into a GUID, which holds 16."),
                _ => throw CannotStore(column, type, value),
            },
            JetDataType.Text or JetDataType.Memo => VbaText.Of(value),
            // A fixed-length (BINARY) column is zero-padded to its width, as ACE stores it and keys it (verified:
            // ACE refuses 0x01020000 into a UNIQUE BINARY(4) holding 0x0102).
            JetDataType.Binary or JetDataType.BigBinary => (AsBinary(value, currency: false) ?? throw CannotStore(column, type, value)) is var bytes
                && column.IsFixedLength && bytes.Length < column.Length
                    ? [.. bytes, .. new byte[column.Length - bytes.Length]]
                    : bytes,
            JetDataType.Ole => AsBinary(value, currency: false) ?? throw CannotStore(column, type, value),
            JetDataType.FixedPoint => JetDecimalConverter.ToDecimal(value, c),
            _ => value,
        };
    }

    /// <summary>A value a GUID or binary column has no form for (<see cref="AsGuid"/> or <see cref="AsBinary"/> gave
    /// null), refused where a value is stored: it names the column rather than hard-casting, as a cast raised an
    /// <see cref="InvalidCastException"/> that names nothing.</summary>
    internal static NotSupportedException CannotStore(ColumnDef column, JetDataType type, object value) => new(type == JetDataType.Guid
        ? $"Cannot store {value.GetType().Name} in GUID column '{column.Name}'."
        : $"Cannot store {value.GetType().Name} in {column.Type} column '{column.Name}': a binary column "
            + "takes a byte array, a string (stored as its UTF-16LE bytes), or a number (stored as its own bytes).");

    /// <summary>The same refusal where a statement's value or an ALTER COLUMN's conversion meets it: ACE's type
    /// mismatch, an <see cref="InvalidCastException"/> — the type the conversions' callers catch
    /// (<c>SchemaEditor.ConvertValue</c>).</summary>
    internal static InvalidCastException TypeMismatch(JetDataType type, string held) =>
        new($"Type mismatch: a {(type == JetDataType.Guid ? "GUID" : "binary")} column cannot hold a {held}.");

    /// <summary>A Currency a statement binds to a <paramref name="type"/> column, before <see cref="NumberFromText"/>:
    /// a Currency and a Decimal are both <see cref="decimal"/>, and only the statement knows which. A Currency is its
    /// eight-byte scaled integer for a binary column and a type mismatch for a GUID column (verified vs ACE, on INSERT,
    /// INSERT … SELECT, UPDATE, a DEFAULT and ALTER COLUMN: <c>CCur(1)</c> stores <c>10 27 00 00 00 00 00 00</c>, a
    /// DEFAULT being refused when it is declared); any other column takes it as the number it is. A value that is not a
    /// <see cref="decimal"/> the statement types as a Currency (<paramref name="currency"/>) is returned as it is.</summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(value))]
    internal static object? CurrencyAsStored(JetDataType type, object? value, bool currency) =>
        !currency || value is not decimal number ? value : type switch
        {
            JetDataType.Guid => throw TypeMismatch(type, "Currency"),
            JetDataType.Binary or JetDataType.BigBinary or JetDataType.Ole => AsBinary(number, currency: true)!,
            _ => number,
        };

    /// <summary>The low byte of a whole number, as a Byte column takes one written past its range (verified vs ACE:
    /// 256 stores 0, -1 and True 255, 300 44).</summary>
    internal static byte LowByte(object number) =>
        unchecked((byte)Convert.ToInt64(number, System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// The value a statement binds to a <paramref name="type"/> column, before the column's own conversion
    /// (<see cref="ToStoredValue"/>). A Currency the statement knows to be one is taken first by
    /// <see cref="CurrencyAsStored"/>.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>A Boolean is the Int16 -1 or 0 (VARIANT_BOOL) for any column, and from there exactly that number (verified
    /// vs ACE: True stores what <c>CInt(True)</c> stores — 255 in a BYTE, -1 in a number, "-1" in text, 1899-12-29 in a
    /// date). A Yes/No column's own value lives in the null bitmap and is read by
    /// <see cref="LibRed.Storage.RowCodec.IsTruthy"/> before it gets here.</item>
    /// <item>A <see cref="VbaByte"/> is the Integer it is to ACE (verified vs ACE: <c>CByte(1)</c> stores <c>01 00</c> in a
    /// binary column and a GUID column refuses it).</item>
    /// <item>For a number column, text is the number VBA reads (<see cref="VbaText.TextAsNumber"/>; verified vs ACE, on
    /// INSERT and ALTER COLUMN alike: '$5', '(5)', '5-', '1,000', '&amp;H10' and '1d2' store as numbers, in the regional
    /// separators and currency symbol) — exactly, for a Currency, Decimal or Large Number column, where a Decimal holds it
    /// (verified vs ACE: '9223372036854775807' stores whole into a BIGINT, '9007199254740993' unrounded) — and a
    /// date its OLE Automation serial (verified vs ACE: <c>Time()</c> at 20:58 into a LONG stores 1, into a DOUBLE its
    /// day fraction).</item>
    /// </list>
    /// Anything else is returned as it is.
    /// </remarks>
    internal static object NumberFromText(JetDataType type, object value)
    {
        value = VbaBoolean.Plain(value)!;
        if (value is bool boolean)
            value = (short)(boolean ? -1 : 0);
        if (type is not (JetDataType.Byte or JetDataType.Int16 or JetDataType.Int32 or JetDataType.Int64
                or JetDataType.Single or JetDataType.Double or JetDataType.Currency or JetDataType.FixedPoint))
            return value;
        if (value is DateTime or TimeSpan or DateOnly or TimeOnly)
            return ToDate(value, System.Globalization.CultureInfo.InvariantCulture).ToOADate();
        if (value is not (string or char))
            return value;
        string text = value.ToString()!;
        return type is JetDataType.Currency or JetDataType.FixedPoint or JetDataType.Int64 && VbaText.TextAsDecimal(text) is decimal exact
            ? exact
            : VbaText.TextAsNumber(text);
    }

    /// <summary>
    /// The compressed form of <paramref name="value"/> — or null when ACE would not compress it. Characters
    /// that fit one byte are stored as one, wider ones as UTF-16LE, and a <c>0x00</c> switches between the
    /// two runs (see <see cref="EncodeCompressed"/>), so a mixed-script value is not forfeited the way an
    /// all-or-nothing writer forfeits it. Values under three characters stay UTF-16 whatever the arithmetic.
    /// <para>
    /// <paramref name="requireCapableFlag"/> is what the column's <c>WITH COMPRESSION</c> declaration gates,
    /// and it does not gate everything. Measured against ACE: an <b>inline</b> long value is compressed
    /// whether the flag is set or not, while a value on a single LVAL page is compressed <b>only</b> when it
    /// is set (a 40-character ASCII memo stores 80 bytes on a plain column and 42 on a compressed one), and
    /// a chained value never is. Ordinary Text columns do honour the flag. The storage form itself is chosen
    /// on the UNCOMPRESSED length either way — 33 ASCII characters are 66 bytes and go to a page, even
    /// though they would compress to 35 and fit inline. <c>MemoCompressionAccessTests</c>.
    /// </para>
    /// </summary>
    internal static byte[]? TryCompressText(ColumnDef column, string value, bool requireCapableFlag = true)
    {
        if (requireCapableFlag && !column.SupportsCompressedUnicode) return null;
        if (value.Length < MinCompressedCharacters) return null;

        // A 0x00 byte inside a run cannot be told from the mode switch, so ACE declines the form entirely
        // when one would appear — a NUL character, or a 2-byte character whose LOW byte is zero (U+4E00 is
        // 00 4E). One such character forfeits compression for the whole value.
        foreach (char c in value)
            if (c == '\0' || (c > 0xFF && (c & 0xFF) == 0)) return null;

        byte[] encoded = EncodeCompressed(value);
        int utf16 = value.Length * 2;

        // The two paths break an exact tie differently, measured both ways: a long value takes the form only
        // when it is strictly smaller, an ordinary Text column takes it when it is no larger. "ab中cd" is 10
        // bytes either way and comes back UTF-16 from a Memo, mixed from a Text column.
        bool longValue = column.Type is JetDataType.Memo or JetDataType.Ole;
        return (longValue ? encoded.Length >= utf16 : encoded.Length > utf16) ? null : encoded;
    }

    /// <summary>ACE leaves 1- and 2-character values as UTF-16 whatever the byte arithmetic says.</summary>
    private const int MinCompressedCharacters = 3;

    /// <summary>The compressed encoding: the <c>FF FE</c> marker, then runs of 1-byte (Latin1) and 2-byte
    /// (UTF-16LE) characters with a <c>0x00</c> switch at each change of run. An all-Latin1 value needs no
    /// switches and degenerates to the familiar marker-plus-bytes form; a value starting with a wide
    /// character opens with a switch, as ACE's does.</summary>
    private static byte[] EncodeCompressed(string value)
    {
        var bytes = new List<byte>(value.Length + 4) { 0xFF, 0xFE };
        bool oneByte = true;
        foreach (char c in value)
        {
            bool fits = c <= 0xFF;
            if (fits != oneByte)
            {
                bytes.Add(0x00);
                oneByte = fits;
            }
            bytes.Add((byte)c);
            if (!fits) bytes.Add((byte)(c >> 8));
        }
        return [.. bytes];
    }

    /// <summary>Encodes text. A fixed-length (CHAR/NCHAR) column is **space-padded** to its byte length — matching
    /// ACE, which stores and returns fixed text space-padded to the full width — and refuses a value past it; a variable
    /// column (TEXT/VARCHAR) is its exact UTF-16 bytes, or the compressed form when the column allows it and
    /// ACE would use it (see <see cref="TryCompressText"/>).</summary>
    private static byte[] EncodeText(ColumnDef column, string value)
    {
        if (!column.IsFixedLength && TryCompressText(column, value) is { } compressed) return compressed;

        byte[] text = EncodeUtf16(value);
        if (!column.IsFixedLength) return text;
        EnsureFitsFixedWidth(column, text.Length, value.Length);
        var padded = new byte[column.Length];
        for (int i = 0; i < column.Length; i += 2) padded[i] = 0x20; // UTF-16LE space (0x20 0x00)
        text.CopyTo(padded, 0);
        return padded;
    }

    /// <summary>Rejects a value too wide for a FIXED text/binary column, before the padding below would hide it.
    /// The padding exists for the short case — ACE stores fixed text space-padded to the full width — but it
    /// truncates the long case just as silently, so <c>CHAR(3)</c> accepted 'abcdef' and stored 'abc' while the
    /// variable column of the same width raised. Same message and units as the variable-width check in
    /// <c>RowCodec</c>, because to a caller it is the same mistake.</summary>
    internal static void EnsureFitsFixedWidth(ColumnDef column, int encodedLength, int declaredUnits)
    {
        if (encodedLength <= column.Length) return;
        bool text = column.Type == JetDataType.Text;
        throw new InvalidOperationException(
            $"The field '{column.Name}' is too small to accept the amount of data you attempted to add: "
            + $"{declaredUnits} {(text ? "characters" : "bytes")} into a column declared to hold "
            + $"{(text ? column.Length / 2 : column.Length)}.");
    }

    /// <summary>Encodes binary, already zero-padded to a fixed column's width by <see cref="ToStoredValue"/>.</summary>
    private static byte[] EncodeBinary(ColumnDef column, byte[] value)
    {
        if (column.IsFixedLength) EnsureFitsFixedWidth(column, value.Length, value.Length);
        return value;
    }

    /// <summary>10^<paramref name="exponent"/>, for exponents up to <see cref="MaxNumericPrecision"/>
    /// (10^28 is inside decimal's range; 10^29 is not).</summary>
    private static decimal Pow10(byte exponent)
    {
        decimal result = 1m;
        for (int i = 0; i < exponent; i++) result *= 10m;
        return result;
    }

    /// <summary>The low <paramref name="length"/> bytes of <paramref name="value"/>, little-endian.</summary>
    private static byte[] Bytes(long value, int length)
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        return bytes[..length].ToArray();
    }

    /// <summary>
    /// A value's own bytes as a binary (BINARY/VARBINARY) or OLE column holds them, a decimal marked
    /// <paramref name="currency"/> as its 8-byte scaled Currency integer; null for a value with no binary form.
    /// </summary>
    /// <remarks>
    /// A <b>string</b> written to a binary column stores its UTF-16LE bytes, exactly as text does — verified
    /// against ACE for VARBINARY and LONGBINARY alike: <c>'A'</c> stores <c>4100</c>, <c>'AB'</c> stores
    /// <c>41004200</c>, <c>'é'</c> stores <c>E900</c>. The characters are NOT parsed as hex: <c>'41'</c>
    /// stores <c>34003100</c> — the digits '4' and '1' — not the byte <c>0x41</c>.
    ///
    /// The empty string therefore stores zero bytes, and that is the only way to write an empty binary as a
    /// literal: Access has no digitless <c>0x</c> (it rejects it), which is why
    /// <c>JetByteArrayTypeMapping</c> emits <c>''</c> for an empty array.
    /// </remarks>
    /// <remarks>A <b>number</b> stores its own little-endian bytes (verified vs ACE, on INSERT, UPDATE, a DEFAULT
    /// and ALTER COLUMN alike): an Int16 two — a Boolean is the Int16 -1 or 0, so True stores <c>FFFF</c> — an
    /// Int32 and a Byte four, a Single four, a Double and a date (its serial) eight. A Decimal and a Large Number
    /// (Int64) store the bytes of their text, as a string does, and a GUID its sixteen bytes (verified vs ACE, on
    /// INSERT, INSERT … SELECT, UPDATE and ALTER COLUMN, and in a UNION beside a binary column: a BIGINT 1 is
    /// <c>31 00</c>, the GUID {00000001-0002-0003-0004-000000000005} <c>01 00 00 00 02 00 03 00 00 04 00 00 00 00 00 05</c>).</remarks>
    internal static byte[]? AsBinary(object value, bool currency) => value switch
    {
        byte[] bytes => bytes,
        string text => EncodeUtf16(text),
        bool or VbaByte => AsBinary(NumberFromText(JetDataType.Binary, value), currency: false),
        short number => BitConverter.GetBytes(number),
        int number => BitConverter.GetBytes(number),
        byte number => BitConverter.GetBytes((int)number),
        float number => BitConverter.GetBytes(number),
        double number => BitConverter.GetBytes(number),
        DateTime date => BitConverter.GetBytes(date.ToOADate()),
        Guid guid => guid.ToByteArray(),
        decimal number when currency =>
            BitConverter.GetBytes(CurrencyToScaled(number, System.Globalization.CultureInfo.InvariantCulture)),
        decimal or long => EncodeUtf16(VbaText.Of(value)),
        _ => null,
    };

    /// <summary>
    /// A value as a GUID column holds it: a GUID itself, a Long or a Byte the GUID's first four bytes, text that reads
    /// as a GUID that GUID and other text the zero GUID, and a Decimal, a Large Number (Int64) or binary its bytes as
    /// <see cref="AsBinary"/> gives them, which are the GUID when there are sixteen. Bytes that are not sixteen long
    /// are returned as they are, for the write to refuse as too small for the column; null for a value the column
    /// refuses as a type mismatch: text as long as a GUID's (36 characters, or 38 in braces) that is not one, an Int16 (so
    /// a Boolean), a Single, a Double, a date.
    /// </summary>
    /// <remarks>Verified vs ACE, on INSERT, INSERT … SELECT, UPDATE and ALTER COLUMN: 1 stores
    /// {00000001-0000-…}, -1 {FFFFFFFF-0000-…}; the Decimal 1.234567, whose text is sixteen bytes, stores
    /// {002E0031-0032-0033-3400-350036003700}; 1.5 and a BIGINT 1 are refused as too small; a <c>BINARY(16)</c>
    /// retyped to GUID keeps its bytes. Declaring a DEFAULT refuses a mismatch and not a size: <c>DEFAULT 1.5</c> on a
    /// GUID is declared, and every insert that applies it fails.</remarks>
    internal static object? AsGuid(object value) => value switch
    {
        Guid guid => guid,
        int n => new Guid(n, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
        byte n => new Guid(n, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
        // Stored, the {guid {…}} a GUID literal is written as is that GUID too; compared, ACE does not take it (measured).
        string s => TryParseGuid(s.StartsWith("{guid", StringComparison.OrdinalIgnoreCase) && s.EndsWith('}') ? s[5..^1].Trim() : s, out Guid parsed)
            ? parsed : s.Length is 36 or 38 ? null : Guid.Empty,
        byte[] or decimal or long when AsBinary(value, currency: false) is { } bytes =>
            bytes.Length == 16 ? new Guid(bytes) : bytes,
        _ => null,
    };

    /// <summary>The OLE-automation epoch (1899-12-30), which is also Jet's zero date and the base for
    /// storing a <see cref="TimeSpan"/> / <see cref="TimeOnly"/> as a date offset — on the way in here, on the way
    /// out of a reader, and for a parameter bound to one.</summary>
    public static readonly DateTime OleEpoch = new(1899, 12, 30);

    /// <summary>
    /// Converts a date/time-ish CLR value to the OLE-automation double stored in a Jet DateTime
    /// column. Jet has no dedicated TimeSpan/DateOnly/TimeOnly type, so — like EFCore.Jet — a
    /// <see cref="TimeSpan"/> and <see cref="TimeOnly"/> are stored as an offset from the epoch, and a
    /// <see cref="DateOnly"/> as that date at midnight.
    /// <para>ACE stores nothing before 100-01-01 (serial -657434) and refuses a date or serial below it
    /// (verified). .NET's <c>ToOADate</c> would instead throw for such a date without naming the column — or,
    /// for <see cref="DateTime.MinValue"/>, return 0.0 and store the epoch — so the floor is checked here. The
    /// index key encodes through this too, so a key can never name a date its row could not hold.</para>
    /// <para>A date read from a Date/Time field whose serial is finer than a millisecond is that serial again, so a
    /// row an UPDATE rewrites keeps the bytes of a date it does not write, as ACE does (verified), and its key with
    /// them. <c>ToOADate</c> would round it to the millisecond.</para>
    /// </summary>
    internal static double ToOaDate(ColumnDef column, object value, IFormatProvider c)
    {
        if (StoredDateTimeField(value, sizeof(double)) is { } field)
            return BinaryPrimitives.ReadDoubleLittleEndian(field);
        DateTime date = ToDate(value, c);
        if (date < MinOaDate)
            throw new InvalidOperationException(
                $"Date {date:yyyy-MM-dd} is out of range for column '{column.Name}': "
                + "the earliest date is 0100-01-01.");
        return date.ToOADate();
    }

    /// <summary>Whether a value is a CLR number — any integer, floating-point or decimal type.</summary>
    public static bool IsNumber(object? value) =>
        value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal;

    /// <summary>A value as the date it is stored as, on INSERT and ALTER COLUMN alike. Text is read as CDate reads
    /// it, in the current culture, falling back to the invariant forms CDate does not read; a number is the date at
    /// that OLE Automation serial (verified vs ACE: 0 stores 1899-12-30, True's -1 1899-12-29, 1000 1902-09-26).</summary>
    internal static DateTime ToDate(object value, IFormatProvider c) => value switch
    {
        DateTime dt => dt,
        TimeSpan ts => OleEpoch + ts,
        DateOnly d => d.ToDateTime(TimeOnly.MinValue),
        TimeOnly t => OleEpoch + t.ToTimeSpan(),
        string s when VbaDateText.TryParse(s, System.Globalization.CultureInfo.CurrentCulture, out DateTime parsed) => parsed,
        _ when IsNumber(value) =>
            TryFromOaDate(JetDecimalConverter.ToDouble(value, c), out DateTime serial)
                ? serial
                : throw new OverflowException($"Overflow: {value} is outside the range of a date."),
        _ => Convert.ToDateTime(value, c),
    };

    /// <summary>A date rounded to the nearest second, as ACE writes it.</summary>
    internal static DateTime RoundToSecond(DateTime date)
    {
        long rest = date.Ticks % TimeSpan.TicksPerSecond;
        long ticks = date.Ticks - rest + (rest >= TimeSpan.TicksPerSecond / 2 ? TimeSpan.TicksPerSecond : 0);
        return ticks <= DateTime.MaxValue.Ticks ? new DateTime(ticks, date.Kind) : date;
    }

    /// <summary>The earliest date ACE stores: 0100-01-01, serial -657434.</summary>
    private static readonly DateTime MinOaDate = new(100, 1, 1);

    /// <summary>The date at an OLE Automation serial read from a file, or false where <see cref="DateTime.FromOADate"/>
    /// would refuse it — not finite, or outside its range — so a caller reports a bad value as it chooses rather than
    /// as an argument error from inside the conversion.</summary>
    internal static bool TryFromOaDate(double serial, out DateTime date)
    {
        // FromOADate's own bounds, both exclusive: 0100-01-01 through 9999-12-31.
        const double MinSerial = -657435.0, MaxSerial = 2958466.0;
        bool valid = double.IsFinite(serial) && serial > MinSerial && serial < MaxSerial;
        date = valid ? DateTime.FromOADate(serial) : default;
        return valid;
    }

    /// <summary>
    /// Builds an <b>inline</b> long-value (memo/OLE) in-row value: the descriptor
    /// (<see cref="LongValueStore.StorageKind.Inline"/>, no pointer, no stamp) followed by the payload. This is the exact
    /// shape <see cref="LibRed.Storage.LongValueStore"/> reads back for an inline value.
    /// </summary>
    internal static byte[] EncodeInlineLongValue(ReadOnlySpan<byte> payload, JetFormatBase format) =>
        [.. LongValueStore.Descriptor(format, payload.Length, LongValueStore.StorageKind.Inline), .. payload];

    /// <summary>The largest precision Jet/ACE accepts on a NUMERIC/DECIMAL column.</summary>
    internal const byte MaxNumericPrecision = 28;

    /// <summary>Whether <paramref name="value"/> has no more whole digits than <paramref name="column"/>'s declared
    /// precision and scale leave it (DECIMAL(4,1) takes 999.95 and refuses 1000). Excess places do not count: they
    /// are cut when the value is stored.</summary>
    internal static bool FitsNumeric(ColumnDef column, decimal value) =>
        !(column.Precision is >= 1 and <= MaxNumericPrecision && column.Scale <= column.Precision
            && Math.Abs(value) >= Pow10((byte)(column.Precision - column.Scale)));

    /// <summary>Inverse of <see cref="DecodeNumeric"/>.</summary>
    private static byte[] EncodeNumeric(ColumnDef column, decimal value)
    {
        byte scale = column.Scale;

        // ACE refuses a value wider than the declared precision, on every write path including an ALTER that
        // narrows the column. The 17-byte payload cannot enforce it — a 20-digit value fits DECIMAL(18,4) as
        // comfortably as a 2-digit one. Tested before scaling, which also stops an out-of-range input
        // overflowing the multiply below and reporting OverflowException instead of this.
        if (!FitsNumeric(column, value))
            throw new InvalidOperationException(
                $"Value {value} does not fit column '{column.Name}', declared "
                + $"DECIMAL({column.Precision},{column.Scale}): it holds at most {column.Precision - scale} "
                + "digits before the decimal point.");

        decimal factor = 1m;
        for (int i = 0; i < scale; i++) factor *= 10m;

        // Truncate toward zero: ACE coerces excess scale rather than refusing it, and truncation matches it in
        // every measured case (1.23456 → 1.2345, 1.99999 → 1.9999, -1.23455 → -1.2345). Was decimal.Round(…, 0)
        // — ToEven — which differed silently, each engine reading its own answer back happily.
        // IndexKeyCodec.EncodeFixedPoint must quantise identically or keys stop matching their rows.
        decimal magnitude = decimal.Truncate(Math.Abs(value) * factor);

        int[] bits = decimal.GetBits(magnitude); // [lo, mid, hi, flags]; magnitude has scale 0
        var result = new byte[NumericLength];
        // IsNegative, not < 0: a negative zero read back from ACE's row (-0.0000m) has to be written back as one.
        result[0] = decimal.IsNegative(value) ? NumericNegative : (byte)0x00;
        // The top word stays 0: a System.Decimal is 96 bits.
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(NumericHighWord, sizeof(uint)), (uint)bits[2]);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(NumericMidWord, sizeof(uint)), (uint)bits[1]);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(NumericLowWord, sizeof(uint)), (uint)bits[0]);
        return result;
    }

    /// <summary>Text read as a GUID: <c>8-4-4-4-12</c> hex digits, bare or in braces (verified vs ACE).</summary>
    /// <remarks>Written back and compared, since .NET also reads other layouts, spaces around one, and a group spelled
    /// <c>0x86</c>, none of which ACE does.</remarks>
    internal static bool TryParseGuid(string text, out Guid guid) =>
        Guid.TryParse(text, out guid) && guid.ToString(text[0] == '{' ? "B" : "D").Equals(text, StringComparison.OrdinalIgnoreCase);
}
