using System.Globalization;

namespace LibRed;

/// <summary>
/// Text read as a date the way ACE reads it: <c>CDate</c> and the other conversions in the regional settings, a
/// <c>#…#</c> literal in US English with no comma. Shared by LibRed.Sql and LibRed.Core. The rules are in
/// docs/functions.md, "Date literals", and pinned against ACE by <c>DateLiteralAccessTests</c>.
/// </summary>
internal static class VbaDateText
{
    private enum Kind { Number, Month, Meridiem, DateSeparator, TimeSeparator }

    /// <summary>A part of the text. A number keeps how many digits it was written with; a time separator is
    /// <see cref="Dot"/> when it was a period.</summary>
    private readonly record struct Token(Kind Kind, int Value, int Digits = 0);

    private const int Dot = 1;

    /// <summary>The value of a date separator that is only spacing, which a time may follow.</summary>
    private const int Spacing = 1;

    /// <summary>The culture a <c>#…#</c> literal is read in, whatever the machine's: US English, with its fixed
    /// two-digit window.</summary>
    private static readonly CultureInfo LiteralCulture = CultureInfo.GetCultureInfo("en-US");

    /// <summary>A <c>#…#</c> literal's text, without its delimiters; false where ACE raises "Syntax error in date".</summary>
    internal static bool TryParseLiteral(string text, out DateTime value) =>
        TryParse(text, LiteralCulture, out value, literal: true);

    /// <summary>Text read as <c>CDate</c> reads it, in <paramref name="culture"/>; <paramref name="literal"/> takes no
    /// comma, as a <c>#…#</c> literal does not.</summary>
    internal static bool TryParse(string text, CultureInfo culture, out DateTime value, bool literal = false)
    {
        value = default;
        if (Tokenize(text, culture, literal) is not { } tokens)
            return false;

        TimeSpan? time = null;
        var dateNumbers = new List<int>();
        int? month = null;
        Token? separator = null;   // the separator just read, if the last token was one
        bool afterTime = false;    // the last token ended a time

        for (int i = 0; i < tokens.Count; i++)
        {
            Token token = tokens[i];
            switch (token.Kind)
            {
                case Kind.Number when IsTimeStart(tokens, i):
                    // A time follows spacing or starts the text; an explicit date separator cannot lead into one.
                    if (time is not null || separator is { Value: not Spacing } || ReadTime(tokens, ref i) is not { } read)
                        return false;
                    time = read;
                    separator = null;
                    afterTime = true;
                    continue;
                case Kind.Number:
                    dateNumbers.Add(token.Value);
                    separator = null;
                    break;
                case Kind.Month:
                    if (month is not null)
                        return false;
                    month = token.Value;
                    separator = null;
                    break;
                case Kind.DateSeparator:
                    // Between two parts only: not first, not doubled, not last — and only spacing after a time.
                    if (separator is not null || i == 0 || i == tokens.Count - 1 || afterTime && token.Value != Spacing)
                        return false;
                    separator = token;
                    break;
                default:
                    return false;
            }
            afterTime = false;
        }

        DateTime date;
        if (month is null && dateNumbers.Count == 0)
        {
            if (time is null)
                return false;
            date = new DateTime(1899, 12, 30);
        }
        else if (DateOf(dateNumbers, month, culture) is { } parsed)
        {
            date = parsed;
        }
        else
        {
            return false;
        }

        value = date + (time ?? TimeSpan.Zero);
        return true;
    }

    /// <summary>The words, numbers and separators of the text, or null when it holds anything else.</summary>
    private static List<Token>? Tokenize(string text, CultureInfo culture, bool literal)
    {
        DateTimeFormatInfo format = culture.DateTimeFormat;
        bool dotIsDate = format.DateSeparator == ".";
        var tokens = new List<Token>();
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c))
            {
                // Spacing separates only two parts with nothing else between them.
                int end = i;
                while (end < text.Length && char.IsWhiteSpace(text[end])) end++;
                if (tokens.Count > 0 && tokens[^1].Kind is Kind.Number or Kind.Month or Kind.Meridiem
                    && end < text.Length && char.IsLetterOrDigit(text[end]))
                    tokens.Add(new Token(Kind.DateSeparator, Spacing));
                i = end;
            }
            // ASCII digits only: text with any other digit is no date (verified vs ACE: IsDate of full-width 1/2/2024,
            // and of 1/2/ with an Arabic-Indic two in the year, is False).
            else if (char.IsAsciiDigit(c))
            {
                int start = i;
                while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
                if (i - start > 9)
                    return null;
                tokens.Add(new Token(Kind.Number, int.Parse(text.AsSpan(start, i - start), CultureInfo.InvariantCulture), i - start));
            }
            else if (char.IsLetter(c))
            {
                int start = i;
                while (i < text.Length && char.IsLetter(text[i])) i++;
                string word = text[start..i];
                if (Meridiem(word, format) is { } pm)
                    tokens.Add(new Token(Kind.Meridiem, pm ? 1 : 0));
                else if (MonthOf(word, format) is { } m)
                    tokens.Add(new Token(Kind.Month, m));
                else
                    return null;
            }
            else if (c == '.' && (!dotIsDate || AfterSeconds(tokens))
                || c == ':' || format.TimeSeparator.Length == 1 && c == format.TimeSeparator[0])
            {
                DropSpacing(tokens);
                tokens.Add(new Token(Kind.TimeSeparator, c == '.' ? Dot : 0));
                i++;
                SkipSpacing(text, ref i);
            }
            else if (c is '/' or '-' || c == ',' && !literal
                || format.DateSeparator.Length == 1 && c == format.DateSeparator[0])
            {
                DropSpacing(tokens);
                tokens.Add(new Token(Kind.DateSeparator, 0));
                i++;
                SkipSpacing(text, ref i);
            }
            else
            {
                return null;
            }
        }
        return tokens;
    }

    /// <summary>Whether the tokens so far end in hours, minutes and seconds written with colons, so a period can only
    /// start their fraction.</summary>
    private static bool AfterSeconds(List<Token> tokens) =>
        tokens.Count >= 5
        && tokens[^1].Kind == Kind.Number && tokens[^2] is { Kind: Kind.TimeSeparator, Value: not Dot }
        && tokens[^3].Kind == Kind.Number && tokens[^4] is { Kind: Kind.TimeSeparator, Value: not Dot }
        && tokens[^5].Kind == Kind.Number;

    /// <summary>An explicit separator absorbs the spacing before it.</summary>
    private static void DropSpacing(List<Token> tokens)
    {
        if (tokens.Count > 0 && tokens[^1] is { Kind: Kind.DateSeparator, Value: Spacing })
            tokens.RemoveAt(tokens.Count - 1);
    }

    private static void SkipSpacing(string text, ref int i)
    {
        while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
    }

    /// <summary>Whether the number at <paramref name="i"/> starts a time: a time separator or AM/PM follows it.</summary>
    private static bool IsTimeStart(List<Token> tokens, int i)
    {
        int next = i + 1;
        if (next < tokens.Count && tokens[next].Kind == Kind.DateSeparator && next + 1 < tokens.Count
            && tokens[next + 1].Kind == Kind.Meridiem)
            next++;   // "3 PM": the spacing before the designator
        return next < tokens.Count && tokens[next].Kind is Kind.TimeSeparator or Kind.Meridiem;
    }

    /// <summary>The time starting at <paramref name="i"/>, leaving <paramref name="i"/> on its last token; null when
    /// it is not a valid time.</summary>
    private static TimeSpan? ReadTime(List<Token> tokens, ref int i)
    {
        var parts = new List<int> { tokens[i].Value };
        long fraction = 0;
        bool dotted = false;
        while (i + 2 < tokens.Count && tokens[i + 1].Kind == Kind.TimeSeparator && tokens[i + 2].Kind == Kind.Number)
        {
            // LibRed's extension: after hours, minutes and seconds written with colons, a period and up to seven digits
            // are a fraction of a second, as LibRed's own SQL writes a time with milliseconds
            // (TIMEVALUE('12:30:45.123'), #2020-01-01 21:05:19.940#). ACE refuses a fourth part.
            if (parts.Count == 3 && !dotted && tokens[i + 1].Value == Dot && tokens[i + 2].Digits <= 7)
            {
                fraction = tokens[i + 2].Value * (long)Math.Pow(10, 7 - tokens[i + 2].Digits);
                i += 2;
                break;
            }
            dotted |= tokens[i + 1].Value == Dot;
            parts.Add(tokens[i + 2].Value);
            i += 2;
        }
        if (i + 1 < tokens.Count && tokens[i + 1].Kind == Kind.TimeSeparator)
            return null;   // a separator with no number after it

        bool? pm = null;
        int next = i + 1;
        if (next < tokens.Count && tokens[next].Kind == Kind.DateSeparator && next + 1 < tokens.Count
            && tokens[next + 1].Kind == Kind.Meridiem)
            next++;
        if (next < tokens.Count && tokens[next].Kind == Kind.Meridiem)
        {
            pm = tokens[next].Value == 1;
            i = next;
        }

        if (parts.Count > 3 || parts.Count == 1 && pm is null)
            return null;
        int hour = parts[0], minute = parts.Count > 1 ? parts[1] : 0, second = parts.Count > 2 ? parts[2] : 0;
        if (hour > 23 || minute > 59 || second > 59)
            return null;
        if (pm is { } afternoon && hour <= 12)
            hour = afternoon ? (hour == 12 ? 12 : hour + 12) : (hour == 12 ? 0 : hour);
        return new TimeSpan(hour, minute, second) + TimeSpan.FromTicks(fraction);
    }

    private static DateTime? DateOf(List<int> numbers, int? month, CultureInfo culture)
    {
        int currentYear = DateTime.Today.Year;
        if (month is { } m)
        {
            return numbers.Count switch
            {
                1 => Make(currentYear, m, numbers[0]) ?? Make(Year(numbers[0], culture), m, 1),
                2 => Make(Year(numbers[1], culture), m, numbers[0]) ?? Make(Year(numbers[0], culture), m, numbers[1]),
                _ => null,
            };
        }

        bool dayFirst = DayBeforeMonth(culture.DateTimeFormat.ShortDatePattern);
        switch (numbers.Count)
        {
            case 2:
                {
                    (int day, int mon) = dayFirst ? (numbers[0], numbers[1]) : (numbers[1], numbers[0]);
                    return Make(currentYear, mon, day)
                        ?? Make(currentYear, day, mon)
                        ?? Make(Year(numbers[1], culture), numbers[0], 1)
                        ?? Make(Year(numbers[0], culture), numbers[1], 1);
                }
            case 3:
                {
                    (int day, int mon, int year) = YearFirst(culture.DateTimeFormat.ShortDatePattern)
                        ? (numbers[2], numbers[1], numbers[0])
                        : dayFirst ? (numbers[0], numbers[1], numbers[2]) : (numbers[1], numbers[0], numbers[2]);
                    int y = Year(year, culture);
                    return Make(y, mon, day)
                        ?? Make(Year(numbers[0], culture), numbers[1], numbers[2])
                        ?? Make(y, day, mon);
                }
            default:
                return null;
        }
    }

    private static int Year(int year, CultureInfo culture) =>
        year < 100 ? culture.Calendar.ToFourDigitYear(year) : year;

    private static DateTime? Make(int year, int month, int day) =>
        year is >= 1 and <= 9999 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month)
            ? new DateTime(year, month, day)
            : null;

    private static bool DayBeforeMonth(string pattern)
    {
        int d = pattern.IndexOf('d'), m = pattern.IndexOf('M');
        return d >= 0 && m >= 0 && d < m;
    }

    private static bool YearFirst(string pattern)
    {
        int y = pattern.IndexOf('y'), m = pattern.IndexOf('M');
        return y >= 0 && m >= 0 && y < m;
    }

    private static bool? Meridiem(string word, DateTimeFormatInfo format) =>
        Is(word, format.AMDesignator) || Is(word, "AM") || Is(word, "A") ? false
        : Is(word, format.PMDesignator) || Is(word, "PM") || Is(word, "P") ? true
        : null;

    private static int? MonthOf(string word, DateTimeFormatInfo format)
    {
        for (int i = 0; i < 12; i++)
        {
            if (Prefix(word, format.MonthNames[i]) || Prefix(word, format.MonthGenitiveNames[i])
                || Is(word, format.AbbreviatedMonthNames[i]) || Is(word, format.AbbreviatedMonthGenitiveNames[i]))
                return i + 1;
        }
        return null;
    }

    private static bool Is(string word, string name) =>
        name.Length > 0 && string.Equals(word, name.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the word is a month's name or a prefix of it of three letters or more (<c>Sept</c>, <c>Janu</c>).</summary>
    private static bool Prefix(string word, string name) =>
        word.Length >= 3 && name.StartsWith(word, StringComparison.OrdinalIgnoreCase);
}
