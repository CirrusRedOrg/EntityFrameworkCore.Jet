namespace LibRed;

/// <summary>
/// Reads the text of an Access <c>#…#</c> date literal as ACE reads it — the one parser for a query's literals
/// (LibRed.Sql) and a calculated column's (LibRed.Core), linked into both since neither project references the other.
/// The rule is OLE Automation's string-to-date conversion fixed to en-US, measured against ACE (docs/functions.md,
/// "Date literals"); nothing here reads the machine's culture, which ACE's reading did not follow either.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>A literal is date parts — numbers, and at most one month name: a month's English name or any prefix of it of
/// three letters or more, in any case — separated by <c>/</c>, <c>-</c> or spaces, and at most one time. Nothing else is
/// accepted: no full stop, comma, day name or sign, no empty part.</item>
/// <item>Three numbers are read as month/day/year, else year/month/day, else day/month/year; two as month/day of the
/// current year, else day/month, else month/year, else year/month — the first that names a real date. With a month
/// name, two numbers are day then year, else year then day; one is the day of the current year, else the year.</item>
/// <item>A year below 100, however many digits it is written with, is in the window 1950–2049 (<c>0009</c> is 2009),
/// a fixed window: ACE took Windows' current default on the machine measured, whose setting was left alone.</item>
/// <item>A time is <c>h:m</c> or <c>h:m:s</c> — hours 0–23, minutes and seconds 0–59 — or an hour followed by AM or
/// PM, before or after the date. AM, PM, A and P are accepted in any case; PM adds twelve to an hour below 12, AM makes
/// 12 midnight, and either is ignored from hour 13. A time alone is on 1899-12-30, day zero.</item>
/// </list>
/// </remarks>
internal static class AccessDateLiteral
{
    private static readonly string[] MonthNames =
    [
        "january", "february", "march", "april", "may", "june",
        "july", "august", "september", "october", "november", "december",
    ];

    private static readonly DateTime DayZero = new(1899, 12, 30);

    /// <summary>The literal's value, or false when ACE refuses it (<c>Syntax error in date</c>).
    /// <paramref name="text"/> is the literal without its <c>#</c> delimiters; <paramref name="today"/> supplies the
    /// current year for a date written without one.</summary>
    internal static bool TryParse(string text, DateTime today, out DateTime value)
    {
        value = default;
        var numbers = new List<int>();
        int month = 0;
        TimeSpan? time = null;
        bool separated = true;   // at the start, or just past a separator: a part may begin here

        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == ' ')
            {
                i++;
                separated = true;
                continue;
            }
            if (c is '/' or '-')
            {
                // A date separator between two parts, against both — never first, last or doubled.
                if (separated || i + 1 >= text.Length || !char.IsAsciiLetterOrDigit(text[i + 1])) return false;
                i++;
                separated = true;
                continue;
            }
            if (!separated) return false;
            separated = false;

            if (char.IsAsciiDigit(c))
            {
                if (!TryNumber(text, ref i, out int number)) return false;
                if (i < text.Length && text[i] == ':')
                {
                    // A clock time: h:m or h:m:s, then an optional AM/PM.
                    if (time is not null) return false;
                    i++;
                    if (!TryNumber(text, ref i, out int minute)) return false;
                    int second = 0;
                    if (i < text.Length && text[i] == ':')
                    {
                        i++;
                        if (!TryNumber(text, ref i, out second)) return false;
                    }
                    if (minute > 59 || second > 59) return false;
                    if (!TryClock(text, ref i, number, hourOnly: false, out int hour)) return false;
                    time = new TimeSpan(hour, minute, second);
                    continue;
                }
                int at = i;
                SkipSpaces(text, ref at);
                if (TryMarker(text, at, out _))
                {
                    // An hour and AM/PM, with no minutes.
                    if (time is not null) return false;
                    if (!TryClock(text, ref i, number, hourOnly: true, out int hour)) return false;
                    time = new TimeSpan(hour, 0, 0);
                    continue;
                }
                numbers.Add(number);
                continue;
            }

            if (char.IsAsciiLetter(c))
            {
                int start = i;
                while (i < text.Length && char.IsAsciiLetter(text[i])) i++;
                int named = MonthNamed(text.AsSpan(start, i - start));
                if (named == 0 || month != 0) return false;   // a marker with no time, a day name, a second month
                month = named;
                continue;
            }

            return false;
        }

        if (numbers.Count == 0 && month == 0)
        {
            if (time is not { } clock) return false;
            value = DayZero + clock;
            return true;
        }
        if (!TryDate(numbers, month, today.Year, out DateTime date)) return false;
        value = date + (time ?? TimeSpan.Zero);
        return true;
    }

    /// <summary>The first reading of the date parts that names a real day (see the class remarks).</summary>
    private static bool TryDate(List<int> n, int month, int currentYear, out DateTime date)
    {
        date = default;
        if (month != 0)
            return n.Count switch
            {
                0 => false,
                1 => Day(currentYear, month, n[0], out date) || Day(Year(n[0]), month, 1, out date),
                2 => Day(Year(n[1]), month, n[0], out date) || Day(Year(n[0]), month, n[1], out date),
                _ => false,
            };
        return n.Count switch
        {
            2 => Day(currentYear, n[0], n[1], out date) || Day(currentYear, n[1], n[0], out date)
                || Day(Year(n[1]), n[0], 1, out date) || Day(Year(n[0]), n[1], 1, out date),
            3 => Day(Year(n[2]), n[0], n[1], out date) || Day(Year(n[0]), n[1], n[2], out date)
                || Day(Year(n[2]), n[1], n[0], out date),
            _ => false,
        };
    }

    /// <summary>A year as written, a two-digit one placed in the fixed window 1950–2049.</summary>
    private static int Year(int written) => written >= 100 ? written : written < 50 ? 2000 + written : 1900 + written;

    private static bool Day(int year, int month, int day, out DateTime date)
    {
        date = default;
        if (year is < 1 or > 9999 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)) return false;
        date = new DateTime(year, month, day);
        return true;
    }

    /// <summary>The hour a clock time names once its AM/PM, if any, is applied.</summary>
    private static bool TryClock(string text, ref int i, int written, bool hourOnly, out int hour)
    {
        hour = written;
        int at = i;
        SkipSpaces(text, ref at);
        if (TryMarker(text, at, out int length))
        {
            bool pm = char.ToUpperInvariant(text[at]) == 'P';
            i = at + length;
            if (written < 12 && pm) hour = written + 12;
            else if (written == 12 && !pm) hour = 0;
        }
        else if (hourOnly) return false;
        return hour <= 23;
    }

    /// <summary>True when an AM/PM marker — AM, PM, A or P, in any case — stands alone at <paramref name="at"/>.</summary>
    private static bool TryMarker(string text, int at, out int length)
    {
        length = 0;
        if (at >= text.Length || char.ToUpperInvariant(text[at]) is not ('A' or 'P')) return false;
        int end = at + 1;
        if (end < text.Length && char.ToUpperInvariant(text[end]) == 'M') end++;
        if (end < text.Length && char.IsAsciiLetter(text[end])) return false;
        length = end - at;
        return true;
    }

    /// <summary>The month a word names — 1 to 12 — or 0.</summary>
    private static int MonthNamed(ReadOnlySpan<char> word)
    {
        if (word.Length < 3) return 0;
        for (int m = 0; m < MonthNames.Length; m++)
            if (MonthNames[m].AsSpan().StartsWith(word, StringComparison.OrdinalIgnoreCase)) return m + 1;
        return 0;
    }

    /// <summary>A run of digits, leading zeros allowed; false past any value a date part can hold.</summary>
    private static bool TryNumber(string text, ref int i, out int number)
    {
        number = 0;
        int start = i;
        while (i < text.Length && char.IsAsciiDigit(text[i]))
        {
            if (number > 99_999) return false;
            number = number * 10 + (text[i] - '0');
            i++;
        }
        return i > start;
    }

    private static void SkipSpaces(string text, ref int i)
    {
        while (i < text.Length && text[i] == ' ') i++;
    }
}
