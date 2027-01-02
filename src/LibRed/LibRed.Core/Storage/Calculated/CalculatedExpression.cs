using System.Globalization;
using System.Numerics;

namespace LibRed.Storage.Calculated;

/// <summary>A parsed calculated-column expression (spec: page-02b §3.4a).</summary>
internal abstract record CalcNode;

/// <summary>A literal: number, string, <c>#date#</c>, <c>True</c>/<c>False</c>, or <c>Null</c>.</summary>
internal sealed record CalcLiteral(object? Value) : CalcNode;

/// <summary>A reference to another column of the same row — <c>[Name]</c> or a bare identifier. <paramref name="Table"/> is
/// the bracketed name before it and a <c>.</c> or <c>!</c>, which has to be the table's exactly; a bare one there may be
/// any name, and is not kept (verified vs ACE, for a table T: <c>Other.Id</c> reads T's Id, <c>[t].[Id]</c> refers to
/// another table).</summary>
internal sealed record CalcColumn(string Name, string? Table = null) : CalcNode;

internal sealed record CalcUnary(string Operator, CalcNode Operand) : CalcNode;

internal sealed record CalcBinary(string Operator, CalcNode Left, CalcNode Right) : CalcNode;

internal sealed record CalcCall(string Name, IReadOnlyList<CalcNode> Arguments) : CalcNode
{
    /// <summary>The name without a <c>$</c>, upper-cased by ACE's own table, as a query's is: Abſ is no Abs (verified vs
    /// ACE).</summary>
    public string Function { get; } = Types.TextFold.Fold(Name.TrimEnd('$'), Types.TextFold.Letters.None, out _);
}

/// <summary><c>x Is Null</c> / <c>x Is Not Null</c>.</summary>
internal sealed record CalcIsNull(CalcNode Operand, bool Negated) : CalcNode;

/// <summary><c>x In (a, b, ...)</c>.</summary>
internal sealed record CalcIn(CalcNode Operand, IReadOnlyList<CalcNode> Values) : CalcNode;

/// <summary>
/// Parses the Access expression subset ACE permits in a calculated column. This is deliberately its own
/// small parser rather than a reuse of <c>LibRed.Sql</c>: the dependency runs Engine → Core, the value has
/// to be produced at row-encode time down here, and the language is a different (much smaller) one than
/// Access SQL — a fixed whitelist ACE will not extend, since a calculated field cannot call a user-defined
/// function.
/// </summary>
/// <remarks>
/// Precedence follows VBA, loosest first: <c>Or</c>, <c>And</c>, <c>Not</c>, comparison (including
/// <c>Like</c>, <c>Is Null</c> and <c>In</c>), <c>&amp;</c>, <c>+ -</c>, <c>* /</c>, unary minus, <c>^</c>.
/// Concatenation binding tighter than comparison but looser than arithmetic is what makes
/// <c>[A] &amp; "x" = "yx"</c> parse as <c>([A] &amp; "x") = "yx"</c>.
/// </remarks>
internal static class CalculatedExpression
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CalcNode> Cache = new(StringComparer.Ordinal);

    /// <summary>Parses <paramref name="text"/>, reusing an earlier parse of the same text. Every row written
    /// to a table re-evaluates its calculated columns, so the parse must not be repeated per row.</summary>
    public static CalcNode ParseCached(string text) => Cache.GetOrAdd(text, Parse);

    /// <summary>Parses <paramref name="text"/>, or throws <see cref="CalculatedExpressionException"/>.</summary>
    public static CalcNode Parse(string text)
    {
        var tokens = Tokenise(text);
        int position = 0;
        CalcNode node = ParseOr(tokens, ref position);
        if (position < tokens.Count)
            throw new CalculatedExpressionException($"Unexpected '{tokens[position].Text}' in expression.");
        return node;
    }

    /// <summary>Every function ACE accepts in a calculated column. Measured over all 147 candidates rather
    /// than derived: "deterministic, row-local, no I/O" explains the big exclusions but not the edges, where
    /// <c>Trim</c> is in and <c>LTrim</c>/<c>RTrim</c> are out, <c>Asc</c> is in and <c>Chr</c> is out, and
    /// <c>CDbl</c> is the only conversion of the ten. Independently confirmed against the list Access's own
    /// Expression Builder offers.</summary>
    private static readonly HashSet<string> Accepted =
    [
        "ABS", "SGN", "INT", "FIX", "ROUND", "SQR", "EXP", "LOG", "SIN", "COS", "TAN", "ATN",
        "LEN", "LCASE", "UCASE", "TRIM", "LEFT", "RIGHT", "MID", "INSTR", "SPACE", "STRING", "STR", "ASC",
        "DATESERIAL", "TIMESERIAL", "YEAR", "MONTH", "DAY", "HOUR", "MINUTE", "SECOND", "WEEKDAY",
        "MONTHNAME", "WEEKDAYNAME",
        "IIF", "CHOOSE", "ISNULL", "ISEMPTY", "CDBL",
        "PMT", "FV", "PV", "NPER", "RATE", "IPMT", "PPMT", "SLN", "SYD", "DDB",
    ];

    /// <summary>The accepted functions whose '$' form ACE accepts too, the VBA ones that have one; every other '$' form
    /// is refused (verified vs ACE: Abs$, IIf$, CDbl$, Year$, InStr$, Len$, Asc$, Round$, Pmt$, IsNull$, Sgn$).</summary>
    private static readonly HashSet<string> AcceptedDollar = ["LCASE", "LEFT", "MID", "RIGHT", "SPACE", "STR", "STRING", "TRIM", "UCASE"];

    /// <summary>Parses <paramref name="expression"/> and checks it is one ACE would accept for a column named
    /// <paramref name="self"/>, of type <paramref name="result"/>, of the table named <paramref name="table"/>, over
    /// <paramref name="columns"/>, each with the type of its values (a calculated one's result type).
    /// <paramref name="names"/> is how the database's names compare.
    /// <para>Validation is <b>mandatory</b> before writing, not a courtesy: an expression ACE rejects does not
    /// produce a merely odd file, it produces a column ACE refuses to read at all — every SELECT of it raises
    /// "This calculated column contains an invalid expression", and every INSERT leaves the value empty.
    /// Proved by patching the stored property text behind DAO's back (§3.4a).</para></summary>
    public static CalcNode ParseValidated(string expression,
        IReadOnlyCollection<(string Name, Catalog.JetDataType Type)> columns, string self, Catalog.JetDataType result,
        string table, IEqualityComparer<string> names)
    {
        var columnNames = new JetTextComparer.SpacedNames(names);
        CalcNode root = Parse(expression);
        Check(root);
        if (result == Catalog.JetDataType.DateTimeExtended
            && (IsWrittenNull(root) || GivesExtendedDateTime(root, TypeOf, isResult: true) is null))
            throw new CalculatedExpressionException(
                "The expression could not be saved because its result type, such as binary or NULL, is not supported by "
                + "the server.");
        return root;

        Catalog.JetDataType? TypeOf(string name) => columns.Where(c => columnNames.Equals(c.Name, name))
            .Select(c => (Catalog.JetDataType?)c.Type).FirstOrDefault();

        void Check(CalcNode node)
        {
            switch (node)
            {
                case CalcColumn { Table: { } other } when other != table:
                    throw new CalculatedExpressionException(
                        $"The expression cannot be saved because it refers to another table: [{other}].");
                case CalcColumn c when columnNames.Equals(c.Name, self):
                    throw new CalculatedExpressionException(
                        "The expression cannot be saved because it refers to itself.");
                case CalcColumn c when TypeOf(c.Name) is null:
                    throw new CalculatedExpressionException(
                        $"The expression cannot be saved because it refers to another table: '{c.Name}' is not "
                        + "a column of this one.");
                // Wherever the expression reads it (verified vs ACE, for IsNull([X])).
                case CalcColumn c when TypeOf(c.Name) is Catalog.JetDataType.Binary or Catalog.JetDataType.BigBinary
                    or Catalog.JetDataType.Ole or Catalog.JetDataType.Complex:
                    throw new CalculatedExpressionException(
                        $"The type of field '{c.Name}' cannot be used as part of a calculated column. Examples of "
                        + "unsupported types include multi-value and binary fields.");
                case CalcCall f when !Accepted.Contains(f.Function) || f.Name.EndsWith('$') && !AcceptedDollar.Contains(f.Function):
                    throw new CalculatedExpressionException(
                        $"The expression {f.Name} cannot be used in a calculated column.");
            }

            foreach (CalcNode child in Children(node)) Check(child);
        }
    }

    /// <summary>Refuses calculated columns that read each other: ACE takes the writes of such a table and refuses every
    /// read of them (verified).</summary>
    public static void RefuseCycle(IEnumerable<(string Column, CalcNode Expression)> calculated, IEqualityComparer<string> names)
    {
        var reads = new Dictionary<string, IReadOnlySet<string>>(new JetTextComparer.SpacedNames(names));
        foreach ((string column, CalcNode expression) in calculated) reads[column] = ReferencedColumns(expression);
        // Those that read no other left are worked out first, and are then no column's reason to wait.
        while (reads.Where(r => !r.Value.Any(reads.ContainsKey)).Select(r => r.Key).ToList() is { Count: > 0 } ready)
            ready.ForEach(column => reads.Remove(column));
        if (reads.Count > 0)
            throw new CalculatedExpressionException(
                $"The expression of '{reads.Keys.First()}' cannot be saved because it refers to itself through another calculated column.");
    }

    public static IEnumerable<CalcNode> Children(CalcNode node) => node switch
    {
        CalcUnary u => [u.Operand],
        CalcBinary b => [b.Left, b.Right],
        CalcIsNull i => [i.Operand],
        CalcIn i => [i.Operand, .. i.Values],
        CalcCall f => f.Arguments,
        _ => [],
    };

    /// <summary>Whether <paramref name="node"/>, in a calculated DATETIME2's expression, gives a DATETIME2 itself; null where
    /// ACE refuses the column, or takes it and then caches an error in every row holding such a value (verified): one
    /// compared with a written Null but by <c>&lt;&gt;</c>, a result's <c>IIf</c> between one and anything but another or a
    /// written Null, and one anywhere but as the result, an <c>IIf</c>'s arm, a comparison's side, an <c>Is Null</c>'s or a
    /// date part's argument. An <c>In</c>, for which ACE has an answer of its own (a Null is <c>In</c> a date), is refused
    /// with them.</summary>
    public static bool? GivesExtendedDateTime(CalcNode node, Func<string, Catalog.JetDataType?> typeOf, bool isResult = false)
    {
        if (node is CalcColumn column) return typeOf(column.Name) == Catalog.JetDataType.DateTimeExtended;
        if (node is CalcUnary { Operator: "+" } plus) return GivesExtendedDateTime(plus.Operand, typeOf, isResult);
        string? function = (node as CalcCall)?.Function;
        CalcNode[] children = [.. Children(node)];
        bool writtenNull = children.Any(IsWrittenNull);
        bool?[] given = [.. children.Select((child, i) => GivesExtendedDateTime(child, typeOf, isResult && function == "IIF" && i > 0))];
        if (given.Contains(null)) return null;
        if (!given.Contains(true)) return false;
        if (function == "IIF" && given[0] == false) return isResult && given.Skip(1).Contains(false) && !writtenNull ? null : true;
        return node is CalcIsNull or CalcBinary { Operator: "<>", Right: CalcLiteral { Value: null } }
            || node is CalcBinary { Operator: "=" or "<>" or "<" or ">" or "<=" or ">=" } && !writtenNull
            || function is "YEAR" or "MONTH" or "DAY" or "HOUR" or "MINUTE" or "SECOND" or "WEEKDAY" ? false : null;
    }

    /// <summary>A written Null, one under a plus, or an <c>IIf</c> between two.</summary>
    private static bool IsWrittenNull(CalcNode node) => node is CalcLiteral { Value: null }
        || node is CalcUnary { Operator: "+" } plus && IsWrittenNull(plus.Operand)
        || node is CalcCall { Function: "IIF" } f && f.Arguments.Skip(1).All(IsWrittenNull);

    /// <summary>Rewrites <c>`backtick`</c>-quoted identifiers into the <c>[bracket]</c> form Access's
    /// expression service understands, leaving the rest of the text alone.
    /// <para>SQL quotes identifiers with backticks — it is what EF Core's Jet provider emits — but the
    /// expression service is <b>not</b> the SQL parser and does not know them. Measured: ACE reads
    /// <c>`Qty`*2</c> as a reference to a field literally named <c>`Qty`</c> and fails with "Could not find
    /// field". A backtick expression therefore has to be translated on the way in; storing it verbatim would
    /// author a column ACE cannot evaluate.</para></summary>
    public static string NormaliseIdentifierQuoting(string expression)
    {
        if (!expression.Contains('`', StringComparison.Ordinal)) return expression;

        var result = new System.Text.StringBuilder(expression.Length);
        int i = 0;
        while (i < expression.Length)
        {
            char c = expression[i];
            if (c is '"' or '\'' or '#')                     // a literal: copy through to its closing mark
            {
                result.Append(c);
                for (i++; i < expression.Length; i++)
                {
                    result.Append(expression[i]);
                    if (expression[i] == c) { i++; break; }
                }
                continue;
            }
            if (c == '[' && expression.IndexOf(']', i + 1) is var bracket && bracket > i)
            {
                result.Append(expression[i..(bracket + 1)]);  // already bracketed: leave exactly as written
                i = bracket + 1;
                continue;
            }
            if (c == '`' && expression.IndexOf('`', i + 1) is var tick && tick > i)
            {
                result.Append('[').Append(expression[(i + 1)..tick]).Append(']');
                i = tick + 1;
                continue;
            }
            result.Append(c);
            i++;
        }
        return result.ToString();
    }

    /// <summary>Repoints every reference to the column <paramref name="oldName"/>, or with <paramref name="table"/> to the
    /// table of that name (<see cref="CalcColumn"/>), at <paramref name="newName"/>, leaving the rest of the text
    /// byte-identical. <paramref name="names"/> is how the database's names compare. Renaming a column a calculated
    /// expression reads without this leaves a dangling reference, and ACE then fails every read of that column — the
    /// table is effectively broken by an operation that looked unrelated.
    /// <para>Textual rather than a re-emit from the parse tree, because the parse tree cannot reproduce the
    /// author's spacing or bracketing. It walks the same lexical structure the tokeniser does, so a name
    /// inside a string or <c>#date#</c> literal is left alone, and a bare word followed by <c>(</c> is a
    /// function call rather than a column.</para></summary>
    public static string RenameColumnReference(string expression, string oldName, string newName,
        IEqualityComparer<string> names, bool table)
    {
        var columnNames = new JetTextComparer.SpacedNames(names);
        var result = new System.Text.StringBuilder(expression.Length);
        int i = 0;
        while (i < expression.Length)
        {
            char c = expression[i];
            if (c is '"' or '\'' or '#')                     // a literal: copy through to its closing mark
            {
                result.Append(c);
                for (i++; i < expression.Length; i++)
                {
                    result.Append(expression[i]);
                    if (expression[i] == c) { i++; break; }
                }
                continue;
            }
            if (c == '[' && expression.IndexOf(']', i + 1) is var close && close > i)
            {
                string inner = expression[(i + 1)..close];
                result.Append('[')
                      .Append((table ? inner == oldName && IsQualifierEnd(expression, close + 1) : IsColumn(inner, close + 1)) ? newName : inner)
                      .Append(']');
                i = close + 1;
                continue;
            }
            if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                while (i < expression.Length && (char.IsLetterOrDigit(expression[i]) || expression[i] is '_' or '$')) i++;
                string word = expression[start..i];
                int after = i;
                while (after < expression.Length && char.IsWhiteSpace(expression[after])) after++;
                bool isCall = after < expression.Length && expression[after] == '(';
                result.Append(!table && !isCall && IsColumn(word, i) ? Bracketed(newName) : word);
                continue;
            }
            result.Append(c);
            i++;
        }
        return result.ToString();

        bool IsColumn(string candidate, int end) => columnNames.Equals(candidate, oldName) && !IsQualifierEnd(expression, end);
    }

    /// <summary><paramref name="name"/> as a reference writes it: bare while it is a plain identifier, bracketed
    /// otherwise.</summary>
    internal static string Bracketed(string name) =>
        name.Length > 0 && (char.IsLetter(name[0]) || name[0] == '_')
        && name.All(ch => char.IsLetterOrDigit(ch) || ch == '_')
            ? name : $"[{name}]";

    public static IReadOnlySet<string> ReferencedColumns(CalcNode node) =>
        References(node).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static IEnumerable<CalcColumn> References(CalcNode node) =>
        node is CalcColumn column ? [column] : Children(node).SelectMany(References);

    // ---------------------------------------------------------------- parsing

    private static CalcNode ParseOr(List<Token> t, ref int p)
    {
        CalcNode left = ParseAnd(t, ref p);
        while (IsKeyword(t, p, "Or")) { p++; left = new CalcBinary("Or", left, ParseAnd(t, ref p)); }
        return left;
    }

    private static CalcNode ParseAnd(List<Token> t, ref int p)
    {
        CalcNode left = ParseNot(t, ref p);
        while (IsKeyword(t, p, "And")) { p++; left = new CalcBinary("And", left, ParseNot(t, ref p)); }
        return left;
    }

    private static CalcNode ParseNot(List<Token> t, ref int p)
    {
        if (!IsKeyword(t, p, "Not")) return ParseComparison(t, ref p);
        p++;
        return new CalcUnary("Not", ParseNot(t, ref p));
    }

    private static CalcNode ParseComparison(List<Token> t, ref int p)
    {
        CalcNode left = ParseConcat(t, ref p);
        while (true)
        {
            if (IsKeyword(t, p, "Is"))
            {
                p++;
                bool negated = IsKeyword(t, p, "Not");
                if (negated) p++;
                Expect(t, ref p, "Null", TokenKind.Keyword);
                left = new CalcIsNull(left, negated);
            }
            else if (IsKeyword(t, p, "Like"))
            {
                p++;
                left = new CalcBinary("Like", left, ParseConcat(t, ref p));
            }
            else if (IsKeyword(t, p, "In"))
            {
                p++;
                Expect(t, ref p, "(", TokenKind.Punctuation);
                var values = new List<CalcNode> { ParseOr(t, ref p) };
                while (IsPunctuation(t, p, ",")) { p++; values.Add(ParseOr(t, ref p)); }
                Expect(t, ref p, ")", TokenKind.Punctuation);
                left = new CalcIn(left, values);
            }
            else if (p < t.Count && t[p].Kind == TokenKind.Operator
                     && t[p].Text is "=" or "<>" or "<" or ">" or "<=" or ">=")
            {
                string op = t[p].Text;
                p++;
                left = new CalcBinary(op, left, ParseConcat(t, ref p));
            }
            else return left;
        }
    }

    private static CalcNode ParseConcat(List<Token> t, ref int p)
    {
        CalcNode left = ParseAdditive(t, ref p);
        while (IsOperator(t, p, "&")) { p++; left = new CalcBinary("&", left, ParseAdditive(t, ref p)); }
        return left;
    }

    private static CalcNode ParseAdditive(List<Token> t, ref int p)
    {
        CalcNode left = ParseMultiplicative(t, ref p);
        while (p < t.Count && t[p].Kind == TokenKind.Operator && t[p].Text is "+" or "-")
        {
            string op = t[p].Text;
            p++;
            left = new CalcBinary(op, left, ParseMultiplicative(t, ref p));
        }
        return left;
    }

    private static CalcNode ParseMultiplicative(List<Token> t, ref int p)
    {
        CalcNode left = ParseUnary(t, ref p);
        while (p < t.Count && t[p].Kind == TokenKind.Operator && t[p].Text is "*" or "/")
        {
            string op = t[p].Text;
            p++;
            left = new CalcBinary(op, left, ParseUnary(t, ref p));
        }
        return left;
    }

    private static CalcNode ParseUnary(List<Token> t, ref int p)
    {
        if (IsOperator(t, p, "-") && !IsSignedNumber(t, p)) { p++; return new CalcUnary("-", ParseUnary(t, ref p)); }
        if (IsOperator(t, p, "+")) { p++; return new CalcUnary("+", ParseUnary(t, ref p)); }
        return ParsePower(t, ref p);
    }

    // DELIBERATE DUPLICATE (the owner's decision, 2026-11-23; CLAUDE.md "One copy of every function"): ParsePower,
    // IsSignedNumber and ParseOperand copy LibRed.Sql's AstBuilder.SignedNumber, PowerChain and BuildPower, which
    // LibRed.Core cannot reference, and project references stay as they are. A change to either is made to both.
    // Left-associative, and binds tighter than unary minus, as a query's (verified vs ACE: 2^3^2 is 64, - 2^2 is -4 and
    // 2^-2^2 is 0.0625). A minus written directly against a number that begins with a digit is part of the number
    // (-2^2 is 4); any other minus is a negation of what follows, the powers included.
    private static CalcNode ParsePower(List<Token> t, ref int p)
    {
        CalcNode left = ParseOperand(t, ref p);
        while (IsOperator(t, p, "^"))
        {
            p++;
            // A sign against the exponent takes the rest, powers included (2^-2^2 is 0.0625, 2^+3^2 is 512).
            if (IsOperator(t, p, "+") || IsOperator(t, p, "-") && !IsSignedNumber(t, p))
                return new CalcBinary("^", left, ParseUnary(t, ref p));
            left = new CalcBinary("^", left, ParseOperand(t, ref p));
        }
        return left;
    }

    /// <summary>Whether the minus at <paramref name="p"/> is written directly against a number beginning with a digit.</summary>
    private static bool IsSignedNumber(List<Token> t, int p) =>
        p + 1 < t.Count && t[p + 1] is { Kind: TokenKind.Number, AfterSpace: false } number && char.IsAsciiDigit(number.Text[0]);

    private static CalcNode ParseOperand(List<Token> t, ref int p)
    {
        if (!IsOperator(t, p, "-") || !IsSignedNumber(t, p))
            return ParsePrimary(t, ref p);
        p += 2;
        return Number("-" + t[p - 1].Text);
    }

    private static CalcLiteral Number(string text) =>
        new(text.TrimStart('-').All(char.IsAsciiDigit) ? ParseInteger(text) : ParseNumber(text));

    private static CalcNode ParsePrimary(List<Token> t, ref int p)
    {
        if (p >= t.Count) throw new CalculatedExpressionException("Expression ended unexpectedly.");
        Token token = t[p];

        switch (token.Kind)
        {
            case TokenKind.Number:
                p++;
                return Number(token.Text);

            case TokenKind.String:
                p++;
                return new CalcLiteral(token.Text);

            case TokenKind.Date:
                p++;
                return new CalcLiteral(ParseDateLiteral(token.Text));

            case TokenKind.Bracketed:
                p++;
                return new CalcColumn(token.Text, token.Table);

            case TokenKind.Punctuation when token.Text == "(":
                {
                    p++;
                    CalcNode inner = ParseOr(t, ref p);
                    Expect(t, ref p, ")", TokenKind.Punctuation);
                    return inner;
                }

            case TokenKind.Keyword or TokenKind.Identifier:
                {
                    if (token.Text.Equals("True", StringComparison.OrdinalIgnoreCase)) { p++; return new CalcLiteral(true); }
                    if (token.Text.Equals("False", StringComparison.OrdinalIgnoreCase)) { p++; return new CalcLiteral(false); }
                    if (token.Text.Equals("Null", StringComparison.OrdinalIgnoreCase)) { p++; return new CalcLiteral(null); }

                    p++;
                    if (!IsPunctuation(t, p, "(")) return new CalcColumn(token.Text);

                    p++;                                             // the '('
                    var args = new List<CalcNode>();
                    if (!IsPunctuation(t, p, ")"))
                    {
                        args.Add(ParseOr(t, ref p));
                        while (IsPunctuation(t, p, ",")) { p++; args.Add(ParseOr(t, ref p)); }
                    }
                    Expect(t, ref p, ")", TokenKind.Punctuation);
                    return new CalcCall(token.Text, args);
                }

            default:
                throw new CalculatedExpressionException($"Unexpected '{token.Text}' in expression.");
        }
    }

    // DELIBERATE DUPLICATE (the owner's decision, 2026-11-23; CLAUDE.md "One copy of every function"): ParseInteger and
    // ParseNumber are copies of LibRed.Sql's AstBuilder.ParseInteger and AstBuilder.ParseNumber, which LibRed.Core
    // cannot reference, and project references stay as they are. A number in a calculated column is typed as a
    // query's is, so a change to either is made to both.
    private static object ParseInteger(string text) =>
        // Box each branch independently: a bare `? i : long.Parse(...)` would infer the
        // conditional's type as `long` and silently widen the int branch, so every literal
        // (even `1`) would arrive as a boxed long. Past a Long, ACE reads the literal as a Decimal, and past a
        // Decimal as a Double (verified: 9223372036854775808 and 10^20 are Decimal, 2^96 a Double).
        int.TryParse(text, out int i) ? i
        : long.TryParse(text, CultureInfo.InvariantCulture, out long l) ? l
        : decimal.TryParse(text, CultureInfo.InvariantCulture, out decimal m) ? m
        : (object)double.Parse(text, CultureInfo.InvariantCulture);

    /// <summary>A number written with a decimal point or an exponent, as ACE reads it (verified vs ACE, over OLE DB):
    /// a whole number a Long holds is a Long (<c>3.0</c>, <c>11.0</c>, <c>1E5</c>, <c>2.0E1</c>); a number a Decimal holds
    /// exactly is a Decimal of the digits written (<c>1.50</c>, <c>15E-1</c>, <c>1E-28</c>, <c>3E9</c>, <c>7.9E28</c>,
    /// and <c>2147483648.0</c>, past a Long); and anything else is a Double — a Decimal's 29th place (<c>1.5E-28</c>),
    /// past its range (<c>1E29</c>), and a number written with a point and no exponent whose whole part ends in a zero
    /// (<c>10.0</c>, <c>20.</c>, <c>1000.0</c>, <c>-10.0</c>, <c>2147483650.0</c>, while <c>105.0</c> is a Long).</summary>
    private static object ParseNumber(string text)
    {
        // The value as mantissa × 10^exponent, the mantissa's trailing zeros moved into the exponent.
        int e = text.IndexOfAny(['E', 'e']);
        string digits = e < 0 ? text : text[..e];
        int exponent = e < 0 ? 0 : int.Parse(text[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        int point = digits.IndexOf('.', StringComparison.Ordinal);
        if (point >= 0)
        {
            exponent -= digits.Length - point - 1;
            digits = digits.Remove(point, 1);
        }
        var mantissa = BigInteger.Parse(digits, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        while (!mantissa.IsZero && mantissa % 10 == 0)
        {
            mantissa /= 10;
            exponent++;
        }

        if (mantissa.IsZero) return 0;
        var largest = new BigInteger(decimal.MaxValue);
        if (exponent >= 0)
        {
            // Written with a point and no exponent, trailing zeros before the point make it a Double.
            if (point >= 0 && e < 0 && exponent > 0) return double.Parse(text, CultureInfo.InvariantCulture);
            BigInteger whole = exponent <= 28 ? mantissa * BigInteger.Pow(10, exponent) : largest + 1;
            if (whole >= int.MinValue && whole <= int.MaxValue) return (int)whole;
            if (BigInteger.Abs(whole) > largest) return double.Parse(text, CultureInfo.InvariantCulture);
        }
        else if (-exponent > 28 || BigInteger.Abs(mantissa) > largest)
            return double.Parse(text, CultureInfo.InvariantCulture);
        return decimal.Parse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
            CultureInfo.InvariantCulture);
    }

    /// <summary>A <c>#…#</c> literal's text, read as a query's is (<see cref="VbaDateText"/>).</summary>
    private static DateTime ParseDateLiteral(string text) =>
        VbaDateText.TryParseLiteral(text, out DateTime value)
            ? value
            : throw new CalculatedExpressionException($"'#{text}#' is not a valid date literal.");

    private static bool IsKeyword(List<Token> t, int p, string word) =>
        p < t.Count && (t[p].Kind is TokenKind.Keyword or TokenKind.Identifier)
        && string.Equals(t[p].Text, word, StringComparison.OrdinalIgnoreCase);

    private static bool IsOperator(List<Token> t, int p, string op) =>
        p < t.Count && t[p].Kind == TokenKind.Operator && t[p].Text == op;

    private static bool IsPunctuation(List<Token> t, int p, string text) =>
        p < t.Count && t[p].Kind == TokenKind.Punctuation && t[p].Text == text;

    private static void Expect(List<Token> t, ref int p, string text, TokenKind kind)
    {
        bool ok = p < t.Count
                  && (kind == TokenKind.Keyword
                      ? t[p].Kind is TokenKind.Keyword or TokenKind.Identifier
                      : t[p].Kind == kind)
                  && string.Equals(t[p].Text, text, StringComparison.OrdinalIgnoreCase);
        if (!ok)
            throw new CalculatedExpressionException(
                $"Expected '{text}' but found {(p < t.Count ? $"'{t[p].Text}'" : "the end of the expression")}.");
        p++;
    }

    // ---------------------------------------------------------------- tokenising

    private enum TokenKind { Number, String, Date, Bracketed, Identifier, Keyword, Operator, Punctuation }

    private readonly record struct Token(TokenKind Kind, string Text, bool AfterSpace = false, string? Table = null);

    private static readonly string[] Keywords = ["And", "Or", "Not", "Is", "Null", "Like", "In", "True", "False"];

    /// <summary>The words that are no table's name unless bracketed (verified vs ACE, over every reserved word of its
    /// SQL and VBA).</summary>
    private static readonly HashSet<string> NoTable = new(Keywords, StringComparer.OrdinalIgnoreCase)
    {
        "Alike", "All", "Any", "Between", "Eqv", "Exists", "IIf", "Imp", "Mod", "No", "Off", "On", "Select", "Some", "Xor", "Yes",
    };

    /// <summary>Whether the name ending at <paramref name="end"/> is a table's before a column's: a <c>.</c> or <c>!</c> is
    /// against both (verified vs ACE: with a space on either side it is a syntax error).</summary>
    private static bool IsQualifierEnd(string text, int end) => end + 1 < text.Length && text[end] is '.' or '!'
        && (text[end + 1] == '[' || char.IsLetter(text[end + 1]));

    private static List<Token> Tokenise(string text)
    {
        var tokens = new List<Token>();
        int i = 0;
        bool spaced = false, qualified = false;
        string? table = null;
        while (i < text.Length)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c)) { i++; spaced = true; continue; }

            if (c == '[')
            {
                int end = text.IndexOf(']', i + 1);
                if (end < 0) throw new CalculatedExpressionException("Unclosed '[' in expression.");
                string name = text[(i + 1)..end];
                i = end + 1;
                if (!qualified && IsQualifierEnd(text, i)) { qualified = true; table = name; i++; continue; }
                tokens.Add(new Token(TokenKind.Bracketed, name, Table: table));
            }
            else if (c is '"' or '\'')
            {
                // Text in either quote, a doubled quote standing for itself (verified vs ACE through DAO:
                // [A] & 'it''s' & [B] is accepted, stored as written, and gives the same values as "it's").
                var value = new System.Text.StringBuilder();
                i++;
                while (true)
                {
                    if (i >= text.Length) throw new CalculatedExpressionException("Unterminated string in expression.");
                    if (text[i] == c)
                    {
                        if (i + 1 < text.Length && text[i + 1] == c) { value.Append(c); i += 2; continue; }
                        i++;
                        break;
                    }
                    value.Append(text[i++]);
                }
                tokens.Add(new Token(TokenKind.String, value.ToString()));
            }
            else if (c == '#')
            {
                int end = text.IndexOf('#', i + 1);
                if (end < 0) throw new CalculatedExpressionException("Unclosed '#' in expression.");
                tokens.Add(new Token(TokenKind.Date, text[(i + 1)..end]));
                i = end + 1;
            }
            // ASCII digits only: another digit is no number, and the expression is refused (verified vs ACE: DAO
            // refuses [Qty]* and an Arabic-Indic three as a syntax error).
            else if (char.IsAsciiDigit(c) || (c == '.' && i + 1 < text.Length && char.IsAsciiDigit(text[i + 1])))
            {
                int start = i;
                while (i < text.Length && (char.IsAsciiDigit(text[i]) || text[i] == '.')) i++;
                if (i < text.Length && (text[i] is 'e' or 'E'))
                {
                    i++;
                    if (i < text.Length && (text[i] is '+' or '-')) i++;
                    while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
                }
                tokens.Add(new Token(TokenKind.Number, text[start..i]));
            }
            else if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_')) i++;
                // A trailing '$' is part of the name (Left$, Trim$ …). Access's Expression Builder offers
                // these and its designer accepts them, so they DO occur in real files — but the engine
                // cannot evaluate one, and the evaluator says so rather than the tokeniser reporting a
                // stray character.
                if (i < text.Length && text[i] == '$') i++;
                string word = text[start..i];
                bool keyword = Keywords.Contains(word, StringComparer.OrdinalIgnoreCase);
                if (!qualified && c != '_' && !NoTable.Contains(word) && IsQualifierEnd(text, i)) { qualified = true; i++; continue; }
                // After a table's name it is a column's, whatever the word (verified vs ACE: T.Left reads a column Left).
                tokens.Add(new Token(qualified ? TokenKind.Bracketed : keyword ? TokenKind.Keyword : TokenKind.Identifier,
                    word, Table: table));
            }
            else if (c is '<' or '>' && i + 1 < text.Length && (text[i + 1] is '=' or '>'))
            {
                tokens.Add(new Token(TokenKind.Operator, text[i..(i + 2)]));
                i += 2;
            }
            else if (c is '+' or '-' or '*' or '/' or '^' or '&' or '=' or '<' or '>')
            {
                tokens.Add(new Token(TokenKind.Operator, c.ToString()));
                i++;
            }
            else if (c is '(' or ')' or ',')
            {
                tokens.Add(new Token(TokenKind.Punctuation, c.ToString()));
                i++;
            }
            else throw new CalculatedExpressionException($"Unexpected character '{c}' in expression.");
            tokens[^1] = tokens[^1] with { AfterSpace = spaced };
            spaced = qualified = false;
            table = null;
        }
        return tokens;
    }
}

/// <summary>A calculated-column expression LibRed cannot parse, or cannot evaluate the way ACE would.
/// Never thrown for a value: a row that fails to evaluate must not be written at all.</summary>
public sealed class CalculatedExpressionException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);