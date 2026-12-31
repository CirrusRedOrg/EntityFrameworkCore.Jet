using Xunit;

namespace LibRed.Engine.Tests;

/// <summary>
/// The expressions a calculated column is held to (LibRed.Core.AccessTests' CalculatedColumnAccessTests), asked as a
/// query instead: the same function and operator, evaluated by the engine over each row of table M. Only what ACE
/// accepts in a calculated column is asked here; the functions it refuses there, and what only a query can say, are
/// VbaValueQueryAccessTests'. Each query runs through ACE over OLE DB and through LibRed, and every value must agree.
/// A VBA Boolean (IsNull, IsEmpty, Like ...) is written out as "True"/"False" where a Variant becomes text, and as
/// "-1"/"0" where a String parameter takes it.
/// </summary>
[Collection(AceCollection.Name)]
public class CalculatedExpressionQueryAccessTests(ITestOutputHelper output) : AceQueryParityTest(output)
{
    internal static readonly string[] Setup =
    [
        "CREATE TABLE M (Id LONG PRIMARY KEY, Qty LONG, Price CURRENCY, A TEXT(20), YN YESNO)",
        "INSERT INTO M VALUES (1, 7, 12.5, 'hello', True)",
        "INSERT INTO M VALUES (2, 0, 0, '', False)",
        "INSERT INTO M VALUES (3, -5, -3.25, '  pad  ', False)",
        "INSERT INTO M VALUES (4, NULL, NULL, NULL, False)",
        "INSERT INTO M VALUES (5, 3, 0.0001, 'ß', True)",
    ];

    public static TheoryData<string> Expressions =>
    [
        // Operators over a column, and their refusals.
        "[Qty] And False", "[Qty] Or True", "([Id]<0) And (CDbl([Qty])>0)", "[Qty] And 2", "Not [Qty]", "[Qty] <> Null",
        "[A] & [A]", "IsNull([A] & [A])", "IsNull([Qty])", "[Qty]/0", "[A] * [Qty]", "'abc' * [Qty]", "-[A]", "[A] > 1",
        "[A] <> False", "[A] = [Qty]+0", "[A] > - 1", "[A] > -1", "[A] In ([Qty]+0)", "String(3,65)", "Choose(1.6,'a','b')",
        "Choose([Qty],'a','b')", "String(3,[Qty])", "[Qty] = True",
        // Choose reads its index as CSng does before truncating it: what a Single rounds to a whole number is that
        // number, by the Single's own precision, and past its range is an overflow.
        "Choose(0.99999999,'a','b')", "Choose(1.99999999,'a','b','c')", "Choose(1.9999999,'a','b','c')",
        "Choose(2.9999999,'a','b','c')", "Choose(3.99999999,'a','b','c')", "Choose(1.99999,'a','b')",
        "Choose(1.99995,'a','b')", "Choose('2.9999999','a','b','c')", "Choose([Qty]-0.00000001,'a','b','c')",
        "Choose(3.402823E38,'a','b')", "Choose(3.4028236E38,'a','b')",
        // A sign and ^: a minus written against a digit is the number's, ^ is left-associative.
        "-2^2", "-[Qty]^2", "Str(-[Qty]^2)", "2^3^2", "2^-2^2", "- 2^2", "-.5^2", "2^+3", "2^+3^2", "2^-[Qty]^2",
        // Whole-number arithmetic, and a Long past its range becoming a Double.
        "([Qty] > 1)", "True", "[Qty]*1000000000", "[Qty]*2147483647", "2147483647*2", "2147483647+[Qty]",
        "-2147483647-[Qty]", "32767*[Qty]",
        // Currency arithmetic keeps a Currency.
        "[Price] + [Qty]/32", "[Price]/3", "[Price]*[Price]*10000", "[Price]*2", "[Price]+1.00005",
        "Round([Price],2) + [Qty]/32", "[Price] = Left('1.00005',7)", "[Price]*1.11", "([Qty]/32)*1.11",
        // A VBA Boolean: written out as text, taken by a String parameter, and counted as a number.
        "Str(IsNull([A]))", "Len(IsNull([A]))", "IIf([Qty]>0, IsNull([A]), IsNull([Price]))", "IsNull([A]) + 'x'",
        "IsNull([A]) = 'True'", "IsNull([A]) = '-1'", "IsNull([A]) > ''", "IsNull([A]) = 'False'", "IsNull([A]) * 2",
        "Round(IsNull([A]))", "Not IsNull([A])", "UCase(IsNull([A]))", "LCase(IsNull([A]))",
        "Trim(IsNull([A]))", "Left(IsNull([A]),2)", "Right(IsNull([A]),2)", "Mid(IsNull([A]),2,2)", "InStr(1,IsNull([A]),'e')",
        "InStr(1,'x-1Truex',IsNull([A]))", "Asc(IsNull([A]))", "String(2,IsNull([A]))", "IsNull([A]) & IsNull([A])",
        "IsNull([A])+1", "IsNull([A])-1", "IsNull([A])/2", "IsNull([A])\\1", "IsNull([A]) Mod 2", "IsNull([A])^2",
        "-IsNull([A])", "IsNull([A])+IsNull([A])", "IsNull([A]) + '1'", "Abs(IsNull([A]))", "Sgn(IsNull([A]))",
        "Int(IsNull([A]))", "Fix(IsNull([A]))", "CDbl(IsNull([A]))", "#2003-09-29#+IsNull([A])", "IsNull([A]) And True",
        "IsNull([A]) Or False", "IsNull([A]) Xor True", "IsNull([A]) And 3", "IsNull([A]) = True", "IsNull([A]) = -1",
        "IsNull([A]) < 0", "IsNull([A]) = ([Id] > 3)", "IsNull([A]) = IsNull([Price])", "IsNull([A]) In (-1)",
        "IsNull([A]) In ('-1')", "IsNull([A]) Between -1 And -1", "[A] > IsNull([Price])", "IIf(IsNull([A]) Like 'T%','y','n')",
        "IIf(IsNull([A]) Like '-1','y','n')", "IIf([A] Like 'h%','y','n')", "IIf(IsNull([A]),'y','n')", "Choose(1,IsNull([A]))",
        "IIf([Qty]>0, IsNull([A]), 5)", "Space(IsNull([A])+1) & '|'",
        // The other VBA Booleans a calculated column can give.
        "IsEmpty([A])", "Str(IsEmpty([A]))", "[A] Like 'h%'", "Str([A] Like 'h%')",
        // Like '%' is Is Not Null.
        "[A] Like '%'", "[A] Like '%%'",
        // A Yes/No column is a number, not a VBA Boolean.
        "[YN]", "Str([YN])", "Len([YN])", "UCase([YN])", "Asc([YN])", "[YN] = '-1'", "-[YN]", "IIf([YN],'y','n')",
        // Case by ACE's own table (VbaValueQueryAccessTests asks the letters ACE leaves as they are).
        "UCase([A])", "LCase([A])",
        // The longest count is 1073741823, and Mid's start may be one more; a Null character is Null whatever the count.
        "Left([A],1073741823)", "Left([A],1073741824)", "Right([A],1073741823)", "Right([A],1073741824)",
        "Mid([A],1,1073741823)", "Mid([A],1,1073741824)", "Mid([A],1073741824,1)", "Mid([A],1073741825,1)",
        "Len(Space(1073741824))", "Len(String(1073741824,'a'))", "String(1073741824,[A])", "String(-1,[A])",
        // A unary plus gives its operand's value, but computed rather than written.
        "+'7.0' = 7", "'7.0' = +7", "+7 = '7'", "+7 = '7.0'", "7 = +'7'", "+'7' = '7'", "+'a' = 'A'", "+'abc' = 7", "+(+'7') = 7",
        "+[A] = 'hello'", "+[A] > 'a'", "+[A] > 1", "+[Qty] = 7", "+[Qty] = '7'", "+[Qty] = '7.0'", "+1.5 = '1.5'", "+[Price] = '12.5'",
        "+True = '-1'", "+False = '0'", "[A] > +1", "[A] <> +False", "+'7' In (7)", "7 In (+'7')", "+'7' Between 1 And 9", "'7' Between +1 And +9",
        "+'7'", "+[A]", "+[Qty]", "+[Price]", "+Null", "(+'7') + 1", "+'7' + '8'", "+[A] & 'x'", "+IsNull([A])", "+IsNull([A]) & 'x'", "Str(+IsNull([A]))",
        "Len(+IsNull([A]))", "+[YN]", "+[YN] & 'x'", "+[Price] + [Qty]/32", "-+2^2", "+-2^2", "+2^2", "+[Qty]^2", "+#2003-09-29# + 1", "2^+3^2", "IIf(+'0','y','n')",
        "IIf([Qty]>0,+[Qty],0) = '7'", "+IIf([Qty]>0,7,0) = '7'",
    ];

    // Each row on its own, so one row's error hides no other, its value written out as text so a Variant compares by
    // what it says. The column's type is not compared here: ACE's OLE DB reader types a Boolean Integer (Int16) and a
    // Variant by its first value, where LibRed's engine has a Boolean and an Object.
    [Theory]
    [MemberData(nameof(Expressions))]
    public void An_expression_is_valued_as_ace_values_it(string expression) =>
        Matches("calcquery-", Setup, EachRow(expression));

    /// <summary><paramref name="expression"/> asked of each row of table M on its own, written out as text.
    /// The Id adds nothing to the text: ACE 2016 can crash on a SELECT list that uses no column of its table, and as a
    /// column of its own it would leave an expression's error to its one value, where alone the error fails the row.</summary>
    internal static string[] EachRow(string expression) =>
        [.. Enumerable.Range(1, 5).Select(id => $"SELECT IIf(IsNull({expression}), 'NULL' & Left(Id, 0), ({expression}) & '') FROM M WHERE Id = {id}")];
}
