---
title: Functions
description: The Access functions LibRed supports, and the ones it adds.
sidebar:
  order: 40
---

The functions you can call in LibRed's SQL. Names aren't case-sensitive.

Most functions return Null when given a Null. String positions start at 1. A call with the wrong number of arguments is
refused.

## Access functions

**Access SQL.** ACE has these too, and LibRed's results are checked against it. They can be used anywhere an expression
can, including in a `DEFAULT`, a `CHECK` and a view.

| Group | Functions |
| --- | --- |
| Conversion | `CBool` `CByte` `CInt` `CLng` `CSng` `CDbl` `CCur` `CStr` `CDate` `CVDate` `CVar` |
| Math | `Abs` `Sgn` `Int` `Fix` `Round` `Sqr` `Exp` `Log` `Sin` `Cos` `Tan` `Atn` `Rnd` |
| Text | `Len` `LCase` `UCase` `Trim` `LTrim` `RTrim` `Left` `Right` `Mid` `InStr` `InStrRev` `Replace` `Space` `String` `StrReverse` `StrComp` `StrConv` `Str` `Val` `Chr` `ChrW` `Asc` `AscW` `Hex` `Oct` |
| Text, in bytes | `AscB` `LenB` `LeftB` `RightB` `MidB` `InStrB` |
| Date and time | `Now` `Date` `Time` `Timer` `DateAdd` `DateDiff` `DatePart` `DateSerial` `TimeSerial` `DateValue` `TimeValue` `Year` `Month` `Day` `Hour` `Minute` `Second` `Weekday` `MonthName` `WeekdayName` |
| Formatting | `Format` `FormatCurrency` `FormatNumber` `FormatPercent` `FormatDateTime` `Partition` |
| Choosing a value | `IIf` `Choose` `Switch` |
| Inspection | `IsNull` `IsNumeric` `IsDate` `IsError` `IsEmpty` `IsMissing` `IsObject` `TypeName` `VarType` |
| Financial | `Pmt` `FV` `PV` `NPer` `IPmt` `PPmt` `Rate` `SLN` `SYD` `DDB` |
| Colour | `RGB` `QBColor` |
| Aggregates | `Count` `Sum` `Avg` `Min` `Max` `First` `Last` `StDev` `StDevP` `Var` `VarP` |

- `Round`, `CInt`, `CLng` and `CByte` round a half to the nearest even number, so `Round(2.5)` is 2.
- `Int` rounds down and `Fix` rounds towards zero: `Int(-2.5)` is -3, `Fix(-2.5)` is -2.
- `Log` is the natural logarithm.
- `Weekday` counts from Sunday, which is 1.
- `Date()` and `Time()` need their parentheses. `Now` works with or without them.
- Each text function also has a `$` form, such as `Left$`, which fails on a Null instead of returning one.

`GenGUID()` and `GenUniqueID()` make a new GUID or a random number for each row, for use as a column's `DEFAULT`.

## LibRed's functions

**LibRed extension.** ACE has none of these.

Use them in queries only. A view, a procedure, a `CHECK`, a `DEFAULT` or a calculated column is stored in the file, and
Access won't understand one of these there.

| Group | Functions |
| --- | --- |
| Null handling | `Coalesce(x, …)` `NullIf(x, y)` `Nz(x [, value])` `Greatest(x, …)` `Least(x, …)` |
| Conversion | `CLngLng` `CDec` |
| Math | `Floor` `Ceiling` `Sign` `Sqrt` `Ln` `Log10` `Log(base, x)` `Power(x, y)` `Asin` `Acos` `Atan` `Atan2(y, x)` `Sinh` `Cosh` `Tanh` `Degrees` `Radians` `Pi()` |
| Text | `Concat_Ws(separator, x, y, …)` `Translate(text, from, to)` `LTrim(x, characters)` `RTrim(x, characters)` |
| Date and time | `GetUtcDate()` `SysDateTime()` `SysUtcDateTime()` `DateDiff_Big(interval, date1, date2)` |
| Size | `DataLength(x)` |
| Statistics | `StdDev_Samp` `StdDev_Pop` `Var_Samp` `Var_Pop` `Corr` `Covar_Pop` `Covar_Samp` and the `Regr_` functions |
| Ordered aggregates | `Percentile_Cont` `Percentile_Disc` `ListAgg` `String_Agg` |
| Window functions | `Row_Number` `Rank` `Dense_Rank` `Ntile` `Percent_Rank` `Cume_Dist` `Lag` `Lead` `First_Value` `Last_Value` `Nth_Value` |

- `Nz` is in the Access application but not in ACE, so a query that uses it works in Access and not through ACE's
  drivers. LibRed gives it Access's own results.
- `Log(base, x)` takes the base first. SQL Server takes it second.
- `LTrim` and `RTrim` with a second argument strip any of its characters, not the whole of it as one piece.
- `DatePart` also takes `'ms'`, `'mcs'` and `'ns'`; `DateAdd` and `DateDiff` also take `'ms'`.

Window functions, `FILTER` and `WITHIN GROUP` are described on the [`SELECT`](../select/#window-functions) page.

## Not available

- Functions that belong to the Access application rather than its engine: `DLookup`, `DCount` and the other domain
  functions, `Split`, `Environ`, `CurDir` and `CurrentUser`. ACE doesn't have them either.
- `IRR` and `NPV`, which need an array.
- `MsgBox` and `InputBox`.

## Examples

These run against the Northwind sample database, as in the [playground](../../playground/).

Format a price and a date:

```sql
SELECT TOP 5 OrderID, Format(OrderDate, 'd mmm yyyy') AS Ordered, Format(Freight, 'Currency') AS Cost
FROM Orders ORDER BY Freight DESC
```

Count the days between two dates:

```sql
SELECT TOP 5 OrderID, DateDiff('d', OrderDate, ShippedDate) AS DaysToShip
FROM Orders WHERE ShippedDate IS NOT NULL ORDER BY OrderID
```

Give a Null a value, with Access's `IIf` and with `Coalesce` (a LibRed extension):

```sql
SELECT CompanyName, IIf(Region IS NULL, 'None', Region) AS WithIIf, Coalesce(Region, 'None') AS WithCoalesce
FROM Customers
```

Join a group's values into one (a LibRed extension):

```sql
SELECT Country, ListAgg(City, ', ') WITHIN GROUP (ORDER BY City) AS Cities
FROM Suppliers GROUP BY Country
```

## See also

- [`SELECT`](../select/)
- The [full notes on each function](https://github.com/CirrusRedOrg/EntityFrameworkCore.Jet/blob/master/src/LibRed/docs/functions.md),
  on GitHub
