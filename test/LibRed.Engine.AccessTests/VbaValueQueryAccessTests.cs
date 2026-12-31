using Xunit;

namespace LibRed.Engine.Tests;

/// <summary>
/// The values a query's expression gives and the types its columns declare, where a calculated column cannot follow:
/// the functions ACE refuses in a calculated column, a subquery and a derived table, aggregates, grouping and ordering.
/// Each query runs through ACE over OLE DB and through LibRed: every value must agree, and a query's column types too
/// where the query is asked whole; a refusal matches a refusal. A VBA Boolean (IsNull, CBool, IsNumeric ...) is
/// written out as "True"/"False" where a Variant becomes text, and as "-1"/"0" where a String parameter takes it; a
/// whole number past a Long's range is a Double, and stored into a plain Long result it overflows.
/// </summary>
[Collection(AceCollection.Name)]
public class VbaValueQueryAccessTests(ITestOutputHelper output) : AceQueryParityTest(output)
{
    private static readonly string[] Setup =
    [
        .. CalculatedExpressionQueryAccessTests.Setup,
        "CREATE TABLE O (Id LONG PRIMARY KEY, Qty LONG, I SHORT)",
        "INSERT INTO O VALUES (1, 7, 200)",
        "CREATE TABLE G (Id LONG PRIMARY KEY, A TEXT(20))",
        "INSERT INTO G VALUES (1, 'a')",
        "INSERT INTO G VALUES (2, NULL)",
        // Half a surrogate pair: at the end, inside, in a Memo past the inline limit, as binary, and left by a cut default.
        "CREATE TABLE H (Id LONG PRIMARY KEY, X TEXT(5), Y TEXT(3) DEFAULT 'ab😀', M MEMO, B BINARY(10))", "CREATE INDEX iH ON H (X)",
        "INSERT INTO H (Id, X, M, B) VALUES (1, 'A' & ChrW(-10240), 'A' & ChrW(-10240), 'A' & ChrW(-10240))",
        "INSERT INTO H (Id, X, M, B) VALUES (2, 'A' & ChrW(-9216) & 'B', String(300, ChrW(-9216)), ChrW(-9216))",
        "INSERT INTO H (Id, X) VALUES (3, ChrW(-10179) & ChrW(-8704))", "INSERT INTO H (Id, X) VALUES (4, 'A')",
        // And written in a DEFAULT, which its property keeps.
        $"CREATE TABLE HD (Id LONG, X TEXT(6) DEFAULT 'a{(char)0xD83D}b')", "INSERT INTO HD (Id) VALUES (1)",
        "CREATE TABLE DT (Id LONG PRIMARY KEY, W DATETIME)", "INSERT INTO DT VALUES (1, #1/6/1900#)", "INSERT INTO DT VALUES (2, #2020-01-02#)",
        "INSERT INTO DT VALUES (3, NULL)", "INSERT INTO DT VALUES (4, #1/2/1900#)",
    ];

    public static TheoryData<string> Expressions =>
    [
        // A sign and ^, converted and formatted.
        "CStr(-([Id]-2)^2)", "Format(-[Qty]^2)",
        // The type of whole-number arithmetic, and a Long past its range becoming a Double.
        "VarType(1+1)", "VarType(2*3+1)", "VarType(IIf(IsNull([A]), 0, 1))", "VarType([Qty]*1000000000)", "VarType([Qty]*2)",
        "VarType(2147483647+[Qty])",
        // CInt and CLng round a Decimal through a Double.
        "CInt(0.5000000000000000000000000001+[Id]*0)", "CLng(2.5000000000000000000000000001+[Id]*0)",
        // The VBA Boolean's own type, and the other functions that give one.
        "VarType(IsNull([A]))", "IsError([A])", "IsMissing([A])", "IsObject([A])", "CBool([Id]-2)", "Str(CBool([Id]-2))",
        "IsNumeric([A])", "IsDate([A])", "Str(IsNumeric([A]))",
        // A VBA Boolean converted, formatted and searched.
        "CStr(IsNull([A]))", "CInt(IsNull([A]))", "CByte(IsNull([A]))", "CSng(IsNull([A]))", "CLng(IsNull([A]))",
        "CCur(IsNull([A]))", "CDate(IsNull([A]))", "Val(IsNull([A]))", "Val(IsNull([A])) + 10", "Hex(IsNull([A]))",
        "Format(IsNull([A]))", "Format(IsNull([A]),'Yes/No')", "Format(IsNull([A]),'0.00')", "TypeName(IsNull([A]))",
        "Switch(True,IsNull([A]))", "Replace(IsNull([A]),'u','x')", "Replace('aTrueb-1c', IsNull([A]), 'x')",
        "StrReverse(IsNull([A]))", "InStrRev(IsNull([A]),'e')", "InStrRev('x-1Truex', IsNull([A]))",
        "StrComp(IsNull([A]),'True')", "StrComp(IsNull([A]),'-1')", "LTrim(IsNull([A]))", "RTrim(IsNull([A]))",
        "StrConv(IsNull([A]),1)", "AscW(IsNull([A]))", "AscB(IsNull([A]))", "LenB(IsNull([A]))", "LeftB(IsNull([A]),2)",
        "MidB(IsNull([A]),3,2)", "InStrB(1,IsNull([A]),'e')", "FormatNumber(IsNull([A]))", "FormatCurrency(IsNull([A]))",
        "FormatPercent(IsNull([A]))", "Partition(IsNull([A]),-5,5,2)", "Chr(IsNull([A])+66)",
        // A function over CByte reads the Integer it gives.
        "Hex(CByte([Id]))", "Oct(CByte([Id]))", "Sqr(CByte([Id]))", "Abs(CByte([Id]))", "Int(CByte([Id]))", "Fix(CByte([Id]))",
        "Round(CByte([Id]))", "Sgn(CByte([Id]))", "Val(CByte([Id]))", "CStr(CByte([Id]))", "Str(CByte([Id]))", "Format(CByte([Id]))",
        "Format(CByte([Id]), '0.00')", "Left(CByte([Id]), 1)", "Len(CByte([Id]))", "CDbl(CByte([Id]))", "CCur(CByte([Id]))",
        "CDate(CByte([Id]))", "CBool(CByte([Id]))", "CInt(CByte([Id]))", "CLng(CByte([Id]))", "CSng(CByte([Id]))", "Chr(CByte([Id]) + 64)",
        "Space(CByte([Id]))", "String(CByte([Id]), 'x')", "Mid('abcdef', CByte([Id]))", "DateAdd('d', CByte([Id]), #2020-01-01#)",
        "Switch(True, CByte([Id]))", "Choose(1, CByte([Id]))", "IIf(True, CByte([Id]), 0) + 0", "TypeName(CByte([Id]) + 0)",
        // Choose's index read as CSng reads it, from a date and a Double.
        "Choose(CDate(1.99999999), 'a', 'b', 'c')", "Choose(CDbl(2.99999999), 'a', 'b', 'c')", "Choose(CDbl(1E40), 'a')",
        // Digits other than ASCII's — Arabic-Indic three (U+0663), full-width five (U+FF15) — as a number and a date.
        "Val(ChrW(1635))", "Val('1' & ChrW(1635))", "Val(ChrW(65301))", "Val('2' & ChrW(65301) & '7')", "CDbl(ChrW(1635))",
        "IsNumeric(ChrW(65301))", "IsDate(ChrW(65297) & '/' & ChrW(65298) & '/2024')", "CDate(ChrW(65297) & '/2/2024')",
        "IsDate('1/2/' & ChrW(1634) & '024')",
        // Val skips the ideographic space as it skips a space, and no other: a no-break space and an em space stop it.
        "Val(ChrW(12288) & '12')", "Val('1' & ChrW(12288) & '2')", "Val(ChrW(160) & '12')", "Val(ChrW(8195) & '12')",
        // A function's name is matched by ACE's own case table, the same on every platform: a long s is no s and a
        // dotless i no i, so these are no functions.
        "Abſ(-3)", "Mıd('abc', 2)", "aBS(-3)",
        // Case by ACE's own table, which leaves Cherokee, dotless and dotted i, ß, µ, ǅ and final sigma as they are.
        $"UCase({CaseSample})", $"LCase({CaseSample})",
        .. ((string[])["StrConv({0}, 1)", "StrConv({0}, 2)", "StrConv({0}, 3)", "Format({0}, '<')", "Format({0}, '>')"])
            .SelectMany(f => (string[])[string.Format(System.Globalization.CultureInfo.InvariantCulture, f, "[A]"),
                string.Format(System.Globalization.CultureInfo.InvariantCulture, f, CaseSample)]),
        // Out of a subquery or a derived table.
        "(SELECT IsNull(X.A) FROM M AS X WHERE X.Id = M.Id)", "Str((SELECT IsNull(X.A) FROM M AS X WHERE X.Id = M.Id))",
        "(SELECT X.B FROM (SELECT Y.Id, IsNull(Y.A) AS B FROM M AS Y) AS X WHERE X.Id = M.Id)",
        "Str((SELECT X.B FROM (SELECT Y.Id, IsNull(Y.A) AS B FROM M AS Y) AS X WHERE X.Id = M.Id))",
        "IsNull([A]) In (SELECT X.A FROM M AS X)", "IsNull([A]) In (SELECT X.YN FROM M AS X)",
        // Format's % multiplies by 100 only after a digit placeholder or a point, an earlier section's included.
        .. ((string[])["0%", "%0", "0%0", "%0%", "%%0", "0%%", "%0.00", "0.%", ".%0", "%", "%x", "\\%0", "\"%\"0", "\\0%0", "\"0\"%0", "%#,##0", "%0E+0",
            "0;%0", "%0;0%", "%;%0", ".;%0", ";%0", "%0;%0;%0", "0;%0;%0", "0;0;%0", "%0;;%0", "0;0;0;%0", "%;%;%;%0"])
            .SelectMany(f => ((string[])["5", "-0.05", "0", "Null", "1234.5678"]).Select(v => $"Format({v}, '{f}')")),
        // An exponent's digits end at the first other character, and placeholders after it are further digits of the number.
        .. ((string[])["0E+0%0", "0E+0%", "0E+0%00", "0E+%0", "0E+0x0", "0E+00x0", "0E+0%#", "0E+0%0%0", "0.0E+0%0", "0E-0%0", "0E+0 0", "0E+#%0", "0E+0\"q\"0", "%0E+0%0",
            "0E+000%0", "0E+0.0", "0E+0,0", "0E+0", "0.00E+00", "#E-0", "0E+", "%0E+0;%0", "0E+0;0"])
            .SelectMany(f => ((string[])["5", "1234.5", "0.05", "-0.004", "0", "12345678901234"]).Select(v => $"Format({v}, '{f}')")),
        // A number its section rounds to zero leaves the zero section a unit of its last digit, where its first significant digit is 5 or more.
        .. ((string[])["0;0;0.0000", "0.0;0.0;0.0000", "0%;;0.000000", "0;0;0E+00", "0;0;\"z\"", "0;0", "0,;0;0.0000"])
            .SelectMany(f => ((string[])["0.05", "-0.07", "0.049", "0.0051", "CCur(0.05)", "CSng(0.0051)", "'0.05'", "0.0005", "50", "50.5"]).Select(v => $"Format({v}, '{f}')")),
        // A unary plus over what a calculated column cannot hold, and its type.
        "TypeName(+7)", "TypeName(+'7')", "TypeName(+IsNull([A]))", "TypeName(+[Qty])", "TypeName(+[Price])", "TypeName(+CByte([Id]))",
        "TypeName(+CInt([Id]))", "+CByte([Id])", "+(SELECT X.Qty FROM M AS X WHERE X.Id = M.Id) = '7'", "+[Id] In (SELECT X.Qty FROM M AS X)",
    ];

    /// <summary>Cherokee Ꭰ and ꭰ, ı, İ, ß, µ, ǅ and ς, then a space, ÿ and Ÿ, and letters ACE does case. ChrW is refused
    /// in a calculated column, so these are asked here.</summary>
    private const string CaseSample = "(ChrW(5024) & ChrW(43888) & ChrW(305) & ChrW(304) & ChrW(223) & ChrW(181) & ChrW(453) "
        + "& ChrW(962) & ' ' & ChrW(255) & ChrW(376) & 'aZ xY')";

    public static TheoryData<string> Queries =>
    [
        // Through an aggregate.
        "SELECT Sum(IsNull([A])) & '' FROM M", "SELECT Max(IsNull([A])) & '' FROM M", "SELECT Min(IsNull([A])) & '' FROM M",
        "SELECT First(IsNull([A])) & '' FROM M", "SELECT Avg(IsNull([A])) & '' FROM M",
        // Whole-number arithmetic past a Long's range: a Double as a value and as text, an overflow stored into a plain
        // Long result. (2147483647*2 alone is not read as a value: OLE DB cannot hand back the column ACE gives it,
        // "Unknown OLEDB data type: 0x0005", so its VarType and text stand for it.) Id is selected beside
        // constants, here and below, because ACE 2016 can crash on a SELECT list that uses no column of its table.
        "SELECT [Qty]*1000000000 FROM O", "SELECT 2147483647+[Qty] FROM O", "SELECT -2147483647-[Qty] FROM O", "SELECT [I]*[I] FROM O",
        "SELECT CInt(200)*CInt(200), Id FROM O", "SELECT [I]+32767 FROM O", "SELECT [Qty]*[Qty] FROM O",
        "SELECT VarType([Qty]*1000000000), ([Qty]*1000000000) & '' FROM O", "SELECT VarType(2147483647*2), (2147483647*2) & '', Id FROM O",
        "SELECT VarType(2147483647+[Qty]), (2147483647+[Qty]) & '' FROM O", "SELECT VarType(-2147483647-[Qty]), (-2147483647-[Qty]) & '' FROM O",
        "SELECT VarType([I]*[I]), ([I]*[I]) & '' FROM O", "SELECT VarType(CInt(200)*CInt(200)), (CInt(200)*CInt(200)) & '', Id FROM O",
        "SELECT VarType([I]+32767), ([I]+32767) & '' FROM O", "SELECT VarType([Qty]*[Qty]), ([Qty]*[Qty]) & '' FROM O",
        "SELECT IIf([Qty]>0, [Qty]*1000000000, 0) FROM O",
        // CByte gives an Integer, inside an aggregate and arithmetic too. (Its sum is not asked: whole-number arithmetic
        // takes C#'s types, an Integer a Long — ExpressionFunctions.Arithmetic.)
        "SELECT VarType(CByte([Qty])), TypeName(CByte([Qty])) FROM O", "SELECT VarType(Max(CByte([Qty]))), Max(CByte([Qty])) & '' FROM O",
        "SELECT VarType(CByte([Qty]) * 1.5), (CByte([Qty]) * 1.5) & '' FROM O",
        // Summed, averaged, grouped and ordered, as text.
        "SELECT Sum(CByte([Qty])) & '', Avg(CByte([Qty])) & '', Min(CByte([Qty])) & '', Count(CByte([Qty])) FROM O",
        "SELECT CByte([Id]) & '' FROM G GROUP BY CByte([Id]) ORDER BY CByte([Id]) DESC",
        "SELECT DISTINCT CByte([Id] Mod 1) & '' FROM G",
        // And through a derived table, a scalar subquery and a choice.
        "SELECT -D.B, VarType(D.B), D.B & '' FROM (SELECT Id, CByte([Qty]) AS B FROM O) AS D",
        "SELECT -(SELECT Max(CByte([Qty])) FROM O), VarType((SELECT Max(CByte([Qty])) FROM O)) FROM O",
        "SELECT -IIf([Id] = 1, CByte([Qty]), CByte([Qty])), VarType(IIf([Id] = 1, CByte([Qty]), CByte([Qty]))) FROM O",
        // The date parts, Asc and AscW are Integers, as Sgn is.
        "SELECT Year(#2003-09-29 10:20:30#), Month(#2003-09-29#), Day(#2003-09-29#), Hour(#2003-09-29 10:20:30#), "
            + "Minute(#2003-09-29 10:20:30#), Second(#2003-09-29 10:20:30#), Weekday(#2003-09-29#), Asc('A'), AscW('A'), Id FROM O",
        "SELECT Sgn([Qty]), Sgn(-2.5), Sgn([I]), VarType(Sgn([Qty])) FROM O",
        // The negation of an Integer or a Boolean is an Integer.
        "SELECT -[I], -True, -CInt(3), -CByte([Qty]), VarType(-[I]), VarType(-True) FROM O",
        "SELECT -[YN], -[Qty], -'2.5', VarType(-[YN]), VarType(-[Qty]) FROM M ORDER BY Id",
        // StrConv gives text.
        "SELECT StrConv([A], 1), StrConv([A], 3) FROM G ORDER BY Id",
        // A VBA Boolean as a grouping key and an ordering key is the plain number.
        "SELECT IsNull(A) & '' FROM G GROUP BY IsNull(A) ORDER BY IsNull(A)",
        "SELECT IsNull(A) & '', Id FROM G ORDER BY IsNull(A), Id",
        // An aggregate's name too: ſum is no Sum.
        "SELECT ſum(Qty) FROM O",
        "SELECT Max(IsNull(A)) & '' FROM G",
        // A number written with a leading point, its type and value; after a keyword with no space; after a column or a
        // parenthesis, where it is no number.
        "SELECT .5, -.5, .5E-1, .5e2, .0, .00, -.0, 0.0, Id FROM M WHERE Id = 1",
        "SELECT VarType(.5), VarType(-.5), VarType(.5E-1), VarType(.5e2), VarType(.0), VarType(.00), VarType(-.0), VarType(0.0), Id FROM M WHERE Id = 1",
        "SELECT 7 Mod.5e1, (Not.5) & '', (0 Or.5) & '', (1 And.5) & '', VarType(7 Mod.5e1), Id FROM M WHERE Id = 1",
        "SELECT [Qty].5 FROM M WHERE Id = 1", "SELECT (1).5 FROM M WHERE Id = 1",
        // Half a surrogate pair as stored: whole, through the functions over text and its bytes, compared, sorted and joined.
        // Row 4 has no second character, and AscW('') is an error to both.
        "SELECT Id, AscW(X) & '', Len(X), AscW(Mid(X, 2, 1)) & '', Len(Y), AscW(Mid(Y, 3, 1)) & '' FROM H WHERE Id < 4 ORDER BY Id",
        "SELECT Id, Len(M), AscW(Right(M, 1)) & '', B, AscW(Mid(B, 2, 1)) & '', LenB(X) & '', AscW(MidB(X, 3, 2)) & '' FROM H WHERE Id < 3 ORDER BY Id",
        "SELECT AscW(MidB('a' & ChrW(-10179), 3, 2)) & '', AscW(StrReverse('a' & ChrW(-10179))) & '', AscW(LeftB(ChrW(-10179), 2)) & '', Id FROM O",
        "SELECT AscW(StrConv(ChrW(-10179), 64)) & '', AscW(Mid(StrConv(ChrW(-10179), 64), 2, 1)) & '', Id FROM O",
        "SELECT B FROM H WHERE Id = 1 UNION ALL SELECT 'a' & ChrW(-10179) FROM O",
        "SELECT Id FROM H WHERE X = 'A' & ChrW(-10240) ORDER BY Id", "SELECT Id FROM H ORDER BY X, Id", "SELECT A.Id, B.Id FROM H AS A, H AS B WHERE A.X = B.X ORDER BY A.Id, B.Id",
        "SELECT AscW(Mid(X, 2, 1)) & '', Len(X) FROM HD",
        // A date the statement computes, under a plus or by a function, compares with text as its text.
        .. ((string[])["+W = '7'", "CVDate(W) = '7'", "DateAdd('d',0,W) = '7'", "W + 0 = '7'", "IIf(True,W,W) = '7'", "+W = '1/6/1900'", "+W = '6/01/1900'", "CVDate(W) = '6/01/1900'",
            "+W > '1'", "+W < '5'", "CVDate(W) < '5'", "+W = +'7'", "+W = Trim('7')", "+W = 7", "+W In ('7')", "+W = (W & '')", "CVDate(W) = (W & '')", "W = #1/6/1900#", "+W = #1/6/1900#"])
            .Select(w => $"SELECT Id FROM DT WHERE {w} ORDER BY Id"),
        // A unary plus as a result column, a sort and grouping key and a search value.
        "SELECT +[Qty], +[Id] FROM M ORDER BY Id", "SELECT +[Price] FROM M ORDER BY Id", "SELECT +[A] FROM M ORDER BY Id", "SELECT +7, +'7', +1.50, +#2003-09-29#, Id FROM O",
        "SELECT Id FROM M ORDER BY +[Qty] DESC", "SELECT +[YN] & '', Count(*) FROM M GROUP BY +[YN] ORDER BY +[YN]", "SELECT Qty, Id FROM M ORDER BY +1, Id", "SELECT Qty, Id FROM M ORDER BY 1, Id",   // +1 is a constant, not the first column
        "SELECT Id FROM M WHERE Id = +3", "SELECT Id FROM M WHERE +Id = 3", "SELECT Id FROM M WHERE Id > +3 ORDER BY Id", "SELECT Id FROM M WHERE Id = +'3'", "SELECT Id FROM M WHERE A = +'hello'",
        "SELECT Id FROM M WHERE +'3' = Id", "SELECT Id FROM M WHERE Qty = +'7'", "SELECT Id FROM M WHERE Id + 0 = +'3'", "SELECT Id FROM M WHERE +Id = +'3'", "SELECT Id FROM M WHERE +Id = '3'",
        "SELECT Id FROM M WHERE Id = +(+'3')", "SELECT Id FROM M WHERE NOT (Qty = +'3')", "SELECT Id FROM M WHERE A = +Qty", "SELECT Id FROM M WHERE Id = +Trim('3')", "SELECT Id FROM M WHERE Id > +'3'",
        "SELECT Id FROM M WHERE Id In (+'3')", "SELECT Id FROM M WHERE Id In (+'1.23455', +3) ORDER BY Id", "SELECT Id FROM M WHERE Id Between +'3' And 4 ORDER BY Id", "SELECT Id FROM M WHERE Id Between +'1.23455' And +9 ORDER BY Id",
        "SELECT Id FROM M WHERE Qty = +A", "SELECT Id FROM M WHERE 7 = +'7' ORDER BY Id", "SELECT Id FROM M WHERE +'7.0' = 7 ORDER BY Id", "SELECT Id FROM M WHERE YN = +1.5", "SELECT Id FROM M WHERE YN = +'-1'",
        "SELECT Id FROM M WHERE Price = +'12.5'", "SELECT Id FROM M WHERE Price In (+'12.5')", "SELECT Id FROM M WHERE A = +7", "SELECT Sum(+[Qty]) & '', Max(+[Price]) FROM M", "SELECT D.Q FROM (SELECT +[Qty] AS Q FROM M) AS D WHERE D.Q = 7",
    ];

    [Theory]
    [MemberData(nameof(Expressions))]
    public void An_expression_is_valued_as_ace_values_it(string expression) =>
        Matches("vbaquery-", Setup, CalculatedExpressionQueryAccessTests.EachRow(expression));

    [Theory]
    [MemberData(nameof(Queries))]
    public void A_query_is_typed_and_valued_as_ace_does(string query) => Matches("vbaquery-", Setup, [query]);
}
