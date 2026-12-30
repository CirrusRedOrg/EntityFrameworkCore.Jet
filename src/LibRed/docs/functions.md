# Supported functions

LibRed's expression evaluator (`LibRed.Engine/Execution/ExpressionEvaluator.cs`) implements the Access / Jet
scalar function surface, and on top of it a set of standard-SQL functions Access does not have. This is the
authoritative catalog of both.

- [Access / VBA functions](#access--vba-functions) — the surface ACE has, verified against it.
- [Extended functions](#extended-functions) — LibRed extensions, which ACE does not have.
- [Not supported](#not-supported-by-design) — what is absent on purpose.

---

## How functions work

**Where functions can be used.** There is **one** `ExpressionEvaluator`, shared by every place an expression
appears, so a function added for one context is available in all of them:

- `SELECT` projections, `WHERE`, `ORDER BY`, `GROUP BY` / `HAVING`
- column `DEFAULT` expressions (see [page-02c-default-values.md](format/page-02c-default-values.md))
- table/column `CHECK` constraints

The only difference between contexts is the **scope**: a query evaluates against a **row scope** (so
`IIf([N] > 10, …)` can read column `N`), while a `DEFAULT` evaluates against an **empty scope** (a column
reference throws "Column not found" — a default is row-blind by design). The exception is the
[extended functions](#extended-functions): anything stored in the file must use only the Access / VBA ones.

**Conventions.**

- Every function **propagates Null** (a Null argument gives Null) unless noted.
- String positions are **1-based**.
- String comparisons are **case-insensitive** by default (Access "Option Compare Database" = Text) and take an
  optional compare argument.
- Values follow VBA sign and rounding conventions (`CInt`/`CLng`/`CByte` use banker's rounding).
- **Dates compare by their OLE Automation serial**, not chronologically: below the 1899-12-30 epoch the day count
  goes negative while the time fraction stays positive, so 1899-12-29 06:00 is -1.25 and 18:00 is -1.75, and ACE
  orders the later time first. LibRed matches that, because `IndexKeyCodec` writes the same serial as the index
  key and the two paths must agree (see `AcePreEpochDateProbeTest`). Date *functions* are unaffected — they work
  in date space.
- **Argument counts are validated** against a per-function range, including optional arguments and Jet quirks:
  `IIf` accepts two or three arguments (an omitted false branch gives Null), `Choose` needs an index and at least
  one choice, and `Switch` needs at least one complete condition/value pair. Aggregate calls are checked by the
  same contract. A wrong count is refused rather than silently ignored.

> **Two expression services — what "ACE has it" means.** Access has (1) the **Jet/ACE OLE DB Expression
> Service (JES)**, the built-in set the ACE OLE DB provider carries **standalone**, and (2) the **Access
> Application Expression Service**, the full VBA runtime available only inside `MSACCESS.EXE`. LibRed targets
> the **JES (standalone)** surface — the correct reference for a standalone engine. Functions that live only
> in the application service (`Split`, `Environ`, `CurDir`, `CurrentUser`, the domain aggregates
> `DCount`/`DLookup`/…) are therefore **correctly absent**, matching the OLE DB provider ("Undefined
> function"), not a gap. The one exception is **`Nz`**, which queries written in Access use everywhere, so LibRed
> has it as Access has it (below).

---

## Access / VBA functions

The JES surface. Every function in the VBA library is accounted for: it is here, it is under
[not supported](#not-supported-by-design), or the JES does not have it (verified).

### Type conversion

`CBool` `CByte` `CInt` `CLng` `CSng` `CDbl` `CCur` `CStr` `CDate` `CVDate` `CVar`

- A **Boolean** converts as VARIANT_BOOL, so True is **-1**, not 1: `CInt`/`CLng`/`CSng`/`CDbl`/`CCur` all give
  -1, and `CByte` overflows because a byte cannot hold it — except over a VBA Boolean (the next point), whose
  True `CByte` makes 255.
- `CByte` keeps a Byte's range but is an **Integer** to the expression that uses it, as ACE's is: `VarType(CByte(1))`
  is 2, `TypeName` "Integer", its negation an Integer, and stored in a binary column it is two bytes, `01 00`, where a
  GUID column refuses it. It stays one through a choice, an aggregate, a derived table and a scalar subquery, and is
  written by INSERT … SELECT as ACE writes it. A column of it is declared a **Byte**, where
  ACE's is an Integer — the values agree — and a choice between it and a Byte column is a Byte, where ACE's is a
  Long. Adding or multiplying two of them gives a Long where ACE keeps an Integer (VarType 3 against 2), as for
  `CInt`: whole-number arithmetic takes C#'s result types.
- `CStr` renders a Double at **15 significant digits** and a Single at **7** (the OA/VB convention, not .NET's
  shortest round-trippable form). A comparison's Boolean, `Not`'s, and a Yes/No column's are `"-1"` or `"0"`; the
  VBA Boolean that `IsNull`, `IsEmpty`, `IsError`, `IsMissing`, `IsObject`, `IsNumeric`, `IsDate`, `CBool` and `Like`
  give is `"True"` or `"False"`, there and wherever a Variant is written as text (`&`, `Str`, `Format`, `Len`, `UCase`,
  `Left`, `Mid`, `InStr`, `StrComp` …). A function taking a String (`Asc`, `Val`, `Replace`, `StrReverse`,
  `InStrRev`) and a comparison with text read even that one as `"-1"` or `"0"` (verified vs ACE).
- `CBool` accepts a numeric string (`"-1"`) and a non-integral number.
- `CCur` rounds to 4 decimal places, half to even, and is ACE's route to a decimal. A Double or Single is taken at
  its exact binary value, not its 15 (or 7) significant digits: `CCur(0.00005)` is 0.0001, `CCur(2.00005)` is
  2.0000 and `CCur(0.03125)` is 0.0312.
- `CVDate` is `CDate`: a Date, not a Variant (`VarType` 7).
- `CVar` makes a **Variant** — see below.
- **In a query, a Null argument gives Null**, deliberately unlike ACE, which raises *"Invalid use of Null"* from
  every one of these but `CVar`. The plain conversions return a Variant, which can hold Null, so LibRed lets them
  propagate it as any SQL expression does; the `$` forms, which return a String, raise as ACE does
  ([Name variants](#name-variants---b--w)). A **calculated column** keeps the VBA rule: `CDbl` over a Null raises
  there, where ACE caches error 94 that its own reader then refuses, so LibRed refuses the write.

(Verified against ACE in `LibRed.Core.Tests.AceVbaConversionProbeTest`.)

#### Variants and choices of mixed kind

`CVar(x)` gives a **Variant**, and so do `-v`, `v` plus a Variant, a mixed value or text, and an `IIf`, `Switch`
or `Choose` whose values are all Variants. A Variant keeps its own type while an expression uses it:
`CVar(3) + CVar(3)` is 6, `CVar(3) + '1'` is 4, and `CVar('10') > 9` compares as numbers. A derived table passes
it on unchanged.

An `IIf`, `Switch` or `Choose` whose values are of different kinds is **mixed**: text beside a number, a date, a
Boolean, a GUID or a binary value, or a Variant beside anything that is not one — a nested choice of Variants
included. A derived table holds a mixed value as text, so `X + X` over `IIf(…, '8', 2) AS X` is `'88'`.

A Variant or a mixed value is **text** when it is written out, rendered as `CStr` renders it (a date in the
regional format):

- in a result column, and in the Text(255) column a make-table query creates for it;
- from a scalar subquery and from a union — so a Variant subquery added to itself concatenates.

Both **sort, group and take `Max`, `Min`, `First` and `Last` as their text**: `ORDER BY CVar(n)` puts 10 before 3,
and `Max` over 3, 10 and 25 as Variants is `'3'`. Anywhere else each counts as a **Double** — beside a number in
`+`, and in `-`, `*`, `/`, `^`, a numeric function, `Sum` or `Avg` — so `CVar(date) + 1` is a serial number; a
mixed value counts as one in another choice too. `\` and `Mod` give a Long.

Mixed is only a matter of kind: beside a number, a date makes a **date** (`IIf(…, date, 2)` is 1900-01-01 where it
takes the 2) and a Boolean a **Long**.

LibRed's `CASE`, `Coalesce`, `Greatest` and `Least`, which ACE does not have, follow `IIf`. It also leaves
`CVar(Null)` untyped, as a bare Null is, where ACE makes it a Variant and so a union with an arm of them a text
column: EFCore.Jet writes `CVar(Null)` for every projected Null, and the union keeps its other arm's types.

#### Nz

**`Nz(value [, valueIfNull])`** is `value`, or when it is Null `valueIfNull`. It is the Access application's, not the
JES's — the OLE DB provider answers "Undefined function" — so its reference is Access itself (verified vs Access, the
application, over the same rows). Its result is always a **Variant**, with all that brings: `Nz(K, 0)` is written
out as the text `'0'`, `ORDER BY Nz(K, 0)` puts 10 before 2, and `Nz(K, 0) + 1` and `Nz(K, 0) > 2` work as numbers.
With one argument a Null gives VBA's **Empty**, which is written out as `''` and read as 0 by arithmetic and as `''`
by `&`: `Nz(Null) + 2` is 2, `Nz(Null) & 'x'` is `'x'`, `Len(Nz(Null))` is 0 and `Nz(Null) = 0` is True.

### Math

`Abs` `Sgn` `Int` (floor, toward −∞) `Fix` (truncate, toward zero) `Round` (banker's) `Sqr` `Exp` `Log`
(natural) `Sin` `Cos` `Tan` `Atn` `Rnd`

`Abs`, `Int`, `Fix` and `Round` keep their operand's type; `Int` and `Fix` of a date give a date. `Sgn` is a
Long (Int32) where ACE's is an Integer (Int16); the rest are Doubles. An argument outside a function's domain (`Sqr(-1)`, `Log(0)`) is an invalid
procedure call, and a result past a Double an overflow.

Arithmetic on Longs past a Long's range is a Double, as OLE Automation's arithmetic makes it (verified vs ACE:
`VarType(2147483647*2)` is 5, and so in a calculated column); a query's result column of the Longs' type cannot hold
it, so `SELECT 2147483647*2` is an overflow. A `DateDiff` count past a Long is a Double the same way (verified, ACE 2010
and Microsoft 365: `VarType(DateDiff("s", #1970-01-01#, #0101-01-01#))` is 5, and it compares, divides and converts as
that number), and a bare `DateDiff` result past a Long is the overflow. A negative zero is written `-0` as text — `&`, `Str`, `CStr`, `Format` and a
Text column alike — as the Microsoft 365 runtime writes it (verified: `-[Qty]^2` over 0, `CStr(-CDbl(0))`,
`CStr(CDbl(0) * -1)`). ACE 2010 writes `"0"` instead, and `Str` `" 0"`; whether the engine version or the bitness
decides that is not known, and LibRed writes what Microsoft 365 writes.

### String

`Len` `LCase` `UCase` `Trim` `LTrim` `RTrim` `Left` `Right` `Mid` `InStr` `InStrRev` `Replace` `Space` `String`
`StrReverse` `StrComp` `StrConv` `Str` `Val` `Chr` `Asc` `Hex` `Oct`

- `Trim`/`LTrim`/`RTrim` strip the space and the ideographic space U+3000 — nothing else.
- **Only ASCII digits are digits** (verified vs ACE): to `Val` another digit — Arabic-Indic, full-width — ends the
  number (`Val('1٣')` is 1, `Val('2５7')` 2), text holding one is no date (`IsDate` is False), and a calculated
  column's expression holding one is refused as a syntax error.
- `Val` skips the space, tab, CR, LF and the ideographic space U+3000 wherever they stand, and no other space: a
  no-break or em space ends the number (verified vs ACE).
- **A function's name is matched by ACE's own case table**, the same on every platform: `abs` and `ABS` are `Abs`,
  but a long s or a dotless i is no s or i, so `Abſ` and `ſum` are undefined functions, in a query and a
  calculated column alike (verified vs ACE).
- **`UCase`, `LCase`, `StrConv` 1–3 and `Format`'s `<` and `>` case by ACE's own table**, the one `LIKE` folds by
  (verified vs ACE over every BMP character but the surrogates): 973 pairs, and every other character left as it
  is — Cherokee, `ı`, `İ`, `ß`, `µ`, `ǅ` and `ς` among them, which a runtime's casing changes.
- **`LTrim(x, characters)` / `RTrim(x, characters)`** (a LibRed extension, SQL Server 2022's): the second
  argument is a **set** of characters, not a substring — every leading (or trailing) character that appears
  anywhere in it is removed, stopping at the first that does not. An empty set strips nothing; either argument
  Null gives Null. ACE takes only the one argument, and `Trim` takes only the one here too.
- **`InStr`, `InStrRev` and `Replace` do not search in the database's collation** (verified vs ACE). Case folds by
  the table `LIKE` uses — ACE's own, narrower than any runtime's — and everything a collation folds or ignores
  counts: trailing spaces, hyphens, apostrophes, accents, width, kana and ignorable characters, so
  `InStr('ab ', 'ab  ')` and `InStr('co-op', 'coop')` are 0.
  - The compare argument is a **locale ID**: 0 is a binary search, 1 the user's locale and anything else the ID
    itself. `-1` is an invalid procedure call. `2`, the documented database comparison, is one too for `InStr`;
    `InStrRev` and `Replace` take it as the locale ID it also is, and take 1024 as the user's locale. `InStr`
    refuses an argument only once there is something to search: `InStr(1, '', 'a', 2)` is 0. A Null argument gives
    Null, where ACE raises a type mismatch.
  - With no compare argument the search is under the **database's** locale ID, its sort ID included, read as the
    argument would be: a database whose ID is 1 searches under the user's locale, and in one whose ID is 2
    `InStr` is an invalid procedure call.
  - The locale ID decides which letters are **spelt out**: `ß` as `ss`, `æ` as `ae`, `œ` as `oe`, `þ` as `th`,
    capitals likewise. All of them for 1031, 1033, 1034, 1035, 1036, 1040, 1043, 1046, 1053, 2055, 2057, 2058,
    2060, 2064, 2067, 2070, 3081, 3082, 3084, 4105, 4108 and 5129 — and, in `InStrRev` and `Replace` only, 4103
    and 5127; all for 3079 (Austrian German), with `ß` as `sz`; all but `þ` for 1055 (Turkish); `ß` and `œ` for
    1030, 1039 and 1044 (Danish, Icelandic, Norwegian Bokmål); `ß` alone for 1029, 1038, 1045 and 1051 (Czech,
    Hungarian, Polish, Slovak); and none for any other — the neutral IDs, and an alternate sort of a listed one
    such as German phone book (0x10407), included.
  - `InStr` and `InStrRev` match letter by letter, inside a spelt-out letter too, and answer with the character
    the match begins in: `InStr('ß', 's')` is 1 and `InStr('aßb', 'sb')` 2. `Replace` takes whole characters
    only: `'ss'` replaces `ß` and `'s'` does not.
  - A number is a locale ID when the runtime knows it as one, or when it is one of those Windows takes besides
    (measured over -2 to 65535 and sort IDs 1 to 15 of every language ID ACE accepts, for each of the three
    functions): 1024, 2048, 3072, 4096, 0x2000–0x4C00 in steps of 0x400, 0x4C09, 140, 1127, 1137, 1142, 1164 and
    2305. `StrConv`'s locale argument takes the same IDs (verified vs ACE for each of those).
  - The user's locale (compare 1, and 1024 to `InStrRev` and `Replace`) is, in ACE, the user's default locale.
    LibRed takes it on every platform as .NET's current culture.
- `Asc` and `Chr` work in the system ANSI code page (`Chr` takes 0–255).
- A value that is not text is read as `CStr` writes it.

### Date and time

- **Current** — `Now` `Date` `Time` `Timer`
- **Arithmetic** — `DateAdd` `DateDiff` `DateDiff_Big` `DatePart` `DateSerial` `TimeSerial`
- **Parsing** — `DateValue` `TimeValue`
- **Parts** — `Year` `Month` `Day` `Hour` `Minute` `Second` `Weekday` (Sunday = 1)
- **Names** — `MonthName` `WeekdayName`

`Time` and `TimeValue` sit on the Jet epoch 1899-12-30. `Now` and `Time` read the clock in whole seconds, the
fraction dropped, as ACE does; elsewhere LibRed keeps milliseconds where ACE rounds to the second.

#### Date literals

A `#…#` literal and text converted to a date (`CDate`, `CVDate`, `DateValue`, `TimeValue`, `IsDate`, text stored
into a Date/Time column) are one reading: OLE Automation's string-to-date conversion (`VbaDateText`, one source file
compiled into LibRed.Sql and LibRed.Core). A literal reads it in US English whatever the machine's settings; a
conversion reads it in the regional settings, where the regional order of day and month comes first and
the regional names and separators count. Measured over OLE DB on an en-AU machine (`d/MM/yyyy`) under several
thread locales, none of which changed a single reading of either (`DateLiteralAccessTests`). A literal's rules:

- **Three numbers** are tried as month/day/year, then year/month/day, then day/month/year (a conversion: the
  regional order, then year/month/day, then the regional order swapped — `CDate('31/2/1')` is 2031-02-01 in en-AU),
  and the first that is a real date wins: `#12/1/2020#` is 1 December, `#13/1/2020#` 13 January 2020, `#20/1/13#` 2020-01-13, `#13/1/20#`
  2013-01-20; `#13/13/2020#`, `#2/29/2021#` and `#2020/13/1#` are refused.
- **Two numbers** are tried as month/day of the current year, then day/month, then month/year, then year/month:
  `#13/1#` is 13 January this year, `#1/99#` and `#99/1#` January 1999, `#1/2020#` January 2020; `#13/2020#` is
  refused, as is a single number (`#2020#`).
- **A year below 100** takes the window 1950–2049 however many digits it is written with — `#1/1/0009#` is 2009,
  `#1/1/0050#` 1950 — while 100 and up are as written (`#1/1/0100#` is year 100). The window measured is Windows'
  current default; whether ACE follows the user's two-digit-year setting was not measured (the setting was left
  alone). LibRed's window is fixed.
- **A month name** is the English name or any prefix of it of three letters or more, in any case (`Sept`, `Janu`,
  `sEpTeMbEr`; not `Ja` or `Janux`), anywhere among the parts. Two numbers beside it are day then year, else year then
  day (`#20 Jan 13#` is 2013-01-20, `#2020 Jan 13#` 2020-01-13); one is the day of the current year, else the year
  (`#Jan 13#`, `#Jan 32#` is 2032-01-01).
- **Separators** are `/`, `-`, `,` and spacing (spaces or tabs), mixed freely; leading zeros, runs of spaces and spaces
  around a separator (`#1 / 13 / 2020#`, `#Jan 2 , 2003#`) are fine, so `#Jan 2, 2003#` and `#1,2,2003#` are
  2 January 2003. A date separator never touches a time (`#1/13/2020-13:45#`, `#1/13/2020, 13:45#` and
  `#13:45-1/13/2020#` are refused), and a leading, trailing or doubled one is refused. A full stop between date parts
  (`#1.13.2020#`), a day name, a sign, an empty part, a fourth number or a second month name is refused.
- **A comma is cut by a list before the literal is read.** ACE splits a select list, an ORDER BY, a GROUP BY, an
  UPDATE's SET list, a VALUES row and a FROM clause at every comma outside parentheses, so a literal holding a comma
  that stands directly in one of their items is refused: `SELECT #Jan 2, 2003#`, `SELECT X + #Jan 2, 2003#`,
  `SELECT (1) + #Jan 2, 2003#`, `ORDER BY #Jan 2, 2003#`, `SET D = #Jan 2, 2003#`, `VALUES (2, #Jan 2, 2003#)`, a
  JOIN's ON condition, and a subquery's own select list. Inside parentheses of its own within the item it reads
  whole — `SELECT (#Jan 2, 2003#)`, `SELECT Year(#Jan 2, 2003#)`, `GROUP BY (#Jan 2, 2003#)`, `ON (… #Jan 2, 2003#)`,
  an IN list, a function's arguments — and so it does in WHERE, HAVING, PIVOT and a CHECK. A DDL `DEFAULT` is cut
  through parentheses too and kept whole only by a function's arguments: `DEFAULT (#Jan 2, 2003#)` is refused,
  `DEFAULT Year(#Jan 2, 2003#)` taken. A stored expression is not cut: a calculated column, a field's `DefaultValue`
  and its `ValidationRule` read `#Jan 2, 2003#` (verified over OLE DB; the select list, ORDER BY, WHERE and IN cases
  over DAO too, with the same results, and the stored expressions through DAO).
- **A time** is `h:m` or `h:m:s` (hours 0–23, minutes and seconds 0–59), either separator a colon or a full stop
  (`#13.45#` is 13:45, `#13.45:30#` 13:45:30, `#13:45.5#` 13:45:05; a trailing full stop is refused), or an hour with AM/PM
  (`#1 PM#`), before or after the date. `AM`, `PM`, `A` and `P` count in any case: PM adds twelve below 12
  (`#0:30 PM#` is 12:30), AM makes 12 midnight, and either is ignored from hour 13 (`#13:00 AM#` is 13:00). A bare
  hour (`#1/13/2020 13#`), AM/PM with no time, two times and `p.m.` are refused. A time alone is on 1899-12-30.

**LibRed's extension**, in a literal and a conversion alike: seconds written after colons may carry a fraction of one
to seven digits, `h:m:s.fff`, read to the 100-ns tick — `#1/13/2020 13:45:30.25#` is 13:45:30.250. ACE refuses any fraction (`#13:45:30.5#` is a syntax error there),
but LibRed keeps sub-second parts in a Date/Time and a `DATETIME2` holds them to the tick, so without it no literal
could equal such a value. A fraction after `h:m` with no seconds, or of eight digits or more, is still refused.

A refused literal is ACE's *"Syntax error in date in query expression"*, in LibRed a `SqlParseException`.

### Formatting

`Format` `FormatCurrency` `FormatNumber` `FormatPercent` `FormatDateTime` `Partition`

`Format` maps VBA custom and named formats onto .NET; it is culture-driven, so the date and currency named formats
are locale-dependent by design. A `%` multiplies by 100 only after a digit placeholder or a point, an earlier
section's included: `Format(5, '%0')` is `%5`, `'0%'` `500%`, and `Format(-0.05, '%0;%0')` `%5` (verified vs ACE).
A number its section rounds to zero is written by the zero section as one unit of its last digit where its first
significant digit is 5 or more, and as zero otherwise: `Format(0.05, '0;0;0.00')` is `0.01` (verified vs ACE). An
exponent's digits end at the first character that is no placeholder, and placeholders after that are further digits of
the number: `Format(1234.5, '0E+0x0')` is `1E+3x2` (verified vs ACE).
`Partition` gives a `"lower:upper"` range-bucket label.

### Logical and selection

- `IIf` — only the branch taken is evaluated.
- `Choose` — 1-based; an index out of range gives Null.
- `Switch` — the first true condition's value; the arguments come in pairs.
- `x Like '%'`, the pattern written as just `%`, is `x Is Not Null` in a query: a comparison's -1 or 0, False for
  Null, not a `Like`'s VBA Boolean (verified vs ACE).

### Inspection

`IsNull` `IsNumeric` `IsDate` `IsError` `IsEmpty` `IsMissing` `IsObject` `TypeName` `VarType` `IMEStatus`

`IsError` is always False — LibRed has no error value type — but its argument is still evaluated, so an error in
it is raised. `IsEmpty`, `IsMissing` and `IsObject` are always False as well, over Null too: no query value is
Empty, a missing argument or an object. `IMEStatus()` is always 0, a Long.

### Financial

`Pmt` `FV` `PV` `NPer` `IPmt` `PPmt` `Rate` `SLN` `SYD` `DDB`

Closed-form annuity and depreciation, and `Rate` by Newton–Raphson; verified against ACE to ~1e-6. `IRR`/`NPV` need
an array argument, so have no scalar-SQL form.

### Colour

`RGB` (`r + g·256 + b·65536`) · `QBColor` (the 16-entry BGR table).

### Name variants (`$` / `B` / `W`)

- **`$` — string-returning** (`Left$`, `UCase$`, `Chr$`, `Str$`, `Format$`, …): the lexer allows a trailing `$` on
  an identifier and the evaluator strips it before dispatch, so **every** function gains its `$` form and computes
  the same value — except that a String cannot hold Null, so where the plain name gives Null the `$` form raises:
  *"Invalid use of Null"* for `Hex$` `Oct$` `Str$` `String$`, *"Data type mismatch"* for the text functions
  (`LCase$` `Left$` `Mid$` `Trim$` …); `Format$` gives `""` as `Format` does. `Date$()` and `Time$()` are text in a
  fixed form, `"mm-dd-yyyy"` and `"hh:mm:ss"`, whatever the locale (verified vs ACE 2010 and Microsoft 365). (ACE
  exposes `$` only for classic functions; the alias is harmless where ACE doesn't.)
- **`B` — byte-based** on the UTF-16 layout (2 bytes/char): `AscB` `LenB` `LeftB` `RightB` `MidB` `InStrB`
  (`LenB('abc')` = 6). `ChrB` is intentionally **absent** (ACE's JES has none either).
- **`W` — wide / Unicode**: `AscW` (the first character's UTF-16 code unit, signed) · `ChrW` (the character for a
  code unit, -32768 to 65535 — `ChrW(233)` = 'é').

### Niladic (callable without parentheses)

Only **`Now`** is niladic — ACE accepts bare `Now` (e.g. `DATETIME DEFAULT Now`). Bare `Date` / `Time` are
**reserved type keywords** in Jet SQL and must be written `Date()` / `Time()`. A real column named `Now` still
shadows the function.

### Default-only generators

These are **not** callable in an ACE `SELECT` ("Undefined function") but are valid as a column `DEFAULT`, evaluated
per inserted row:

- **`GenUniqueID()`** — a random signed `Long` (Int32); valid only on a `LONG` column. It is the mechanism behind a
  **"Random" AutoNumber** (see [system-catalog](format/system-catalog.md)).
- **`GenGUID()`** — a fresh `Guid` per row; EF Core models it as `HasDefaultValueSql("GenGUID()")` for
  store-generated GUID keys.

LibRed is slightly more permissive than ACE here — it *will* also evaluate them in a `SELECT`. Harmless: it never
produces a file ACE can't read.

### System variables

Connection-scoped, written `@@NAME`, usable anywhere an expression is allowed:

- **`@@IDENTITY`** — the last AutoNumber generated on this connection (Null if none). Only overwritten by an insert
  that actually generates one, so an intervening keyless insert leaves it intact — which is why EF Core reads it
  in the `SELECT` immediately after an `INSERT`.
- **`@@ROWCOUNT`** — rows affected by the previous statement.

A bare `SELECT @@IDENTITY` / `SELECT @@ROWCOUNT` (a comma list of system variables, optionally aliased) is allowed
without a `FROM` — the one all-`@@var` projection that may omit it, matching ACE.

### Aggregates

`Count` · `Sum` · `Avg` · `Min` · `Max` · `First` / `Last` · `StDev` / `Var` · `StDevP` / `VarP`

- Each takes `DISTINCT`.
- `First` / `Last` are the first/last row's value in scan order — **not** Null-filtered.
- `StDev` / `Var` are the sample statistics (÷ n−1, Null for n < 2); `StDevP` / `VarP` the population ones (÷ n).
  `StdDev` / `StdDevP` are accepted spellings.

**Result types** (matching Access and LINQ, so the EF provider round-trips without a cast): `Sum` **keeps the input
type** (int→int, long→long, decimal→decimal); `Avg` is a Double unless the input is Currency/Decimal; `Min`/`Max`
keep the column's own value and type. `Sum`/`Avg`/`Min`/`Max` of no rows is Null; `Count` is 0.

---

## Extended functions

LibRed extensions. ACE has none of these, so there is no parity contract to honour; where a standard exists they
follow it, and otherwise SQL Server or PostgreSQL. The engine accepts them in any query, whichever SQL mode EF is
using; SQL written to run on ACE as well must leave them out.

> **Queries only — never in anything stored in the file.** Extended functions are not allowed in views, procedures
> (saved queries), `CHECK` constraints, column `DEFAULT`s or calculated columns. Some of those may work while the
> file is only ever opened by LibRed, but the expression is stored in the file, and ACE or Access opening it will
> not understand it.

### Type conversion

- **`CLngLng`** — VBA's LongLong conversion (the JES reports it undefined). Reads its argument as `CLng` does, into
  an **Int64**, reading text exactly rather than through a Double.
- **`CDec`** — to a Decimal. The JES has no working one: its `CDec` takes exactly two arguments and gives a Long
  0 whatever they are. `CCur` is ACE's route to a decimal.

### Math

`Floor` `Ceiling`/`Ceil` `Sign` `Sqrt` `Ln` `Log10` `Log(base, x)` `Power(x, y)` `Asin` `Acos` `Atan`
`Atan2(y, x)` `Sinh` `Cosh` `Tanh` `Degrees` `Radians` `Pi()`

- Where Access has the function under another name it *is* that function, reading its arguments and failing the
  same way: `Floor` is `Int`, `Sqrt` is `Sqr`, `Ln` is `Log`, `Atan` is `Atn`, `Sign` is `Sgn`, and `Power` is the
  `^` operator.
- `Floor` and `Ceiling` keep their operand's type; `Sign` is a Long, as `Sgn` is; the rest are Doubles.
- `Log` with one argument is still Access's natural log; the two-argument form takes the base first, as the
  standard and PostgreSQL do (SQL Server's `LOG(x, base)` is the other way round).
- An argument outside a function's domain (`Asin(2)`, `Log(1, 5)`) is an invalid procedure call, and a result past
  a Double an overflow.

### Null handling and selection

- **`Coalesce(x, …)`** — the first non-Null argument. One argument or more.
- **`NullIf(x, y)`** — Null when the two are equal, otherwise `x`; typed as `x`.
- **`Greatest(x, …)` / `Least(x, …)`** — the largest / smallest argument, ignoring Null arguments as SQL Server
  and PostgreSQL do. Extended mode translates `Math.Max`/`Math.Min` to them.

`Coalesce`, `Greatest` and `Least` declare the type their arguments unify to, as `CASE` does (`CASE` itself is
syntax, not a function).

Two standard predicates, operators rather than functions, both never Null (ACE rejects both):

- **`x IS [NOT] TRUE` / `x IS [NOT] FALSE`** — a truth test in which Null is neither True nor False.
- **`x IS [NOT] DISTINCT FROM y`** — `<>` / `=` with Null taken as a value: two Nulls are not distinct, a Null
  and a value are.

### String

- **`CONCAT_WS(separator, value, value, …)`**, SQL Server's — the values joined by the separator, each written as `&`
  writes it. A Null value is left out with no separator for it, so all of them Null give `''`, and a Null separator
  is an empty one. A separator and at least two values.
- **`TRANSLATE(text, characters, translations)`**, SQL Server's — each character of the text that is one of
  `characters` becomes the one at the same place in `translations`, once: `TRANSLATE('abc', 'ab', 'bc')` is `'bcc'`.
  A character matches one of `characters` as `Replace` with no compare argument matches a whole character, one
  character at a time — so, unlike `Replace`, two characters of the text never match one spelt-out letter:
  `TRANSLATE('ss', 'ß', 'x')` is `'ss'`. A surrogate pair is one character. Any argument Null gives Null; `characters` and `translations` must have
  as many characters.

### Date and time

- **`GetUtcDate()`**, **`SysDateTime()`** and **`SysUtcDateTime()`**, SQL Server's — the current date and time, in
  UTC for the two with UTC in their name. `GetUtcDate` is SQL Server's `datetime`, so a Date/Time here: whole
  milliseconds. `SysDateTime` and `SysUtcDateTime` are its `datetime2`, and keep the 100-ns ticks a `DATETIME2` holds.
- **`DatePart`** also takes `"ms"`, `"mcs"` and `"ns"`: the millisecond, microsecond and nanosecond of the time.
- **`DateAdd`** also takes `"ms"`.
- **`DateDiff`** also takes `"ms"` — an Int32, and past a Long a Double, as every interval's count is
- **`DateDiff_Big(interval, date1, date2, …)`**, Returns an Int64

ACE's interval list stops at `"s"`.

### Storage size

**`DataLength(x)`**, SQL Server's — the bytes a value takes as Access stores it. Text is 2 per character (UTF-16,
trailing spaces counted, on-disk compression ignored), binary its length, Byte 1, Integer 2, Long/Single 4,
Double/Currency/Date/BIGINT 8, GUID 16, Decimal 17; a Boolean — a bit of the null bitmap on disk — counts 1, as SQL
Server counts a `bit`. A Long.

### Aggregates

- **Standard statistic names** — `STDDEV_SAMP`, `STDDEV_POP`, `VAR_SAMP` and `VAR_POP`: the same aggregates as
  `StDev`, `StDevP`, `Var` and `VarP`.
- **Binary set functions** over `(y, x)` pairs, using only the pairs where neither is Null — `CORR`, `COVAR_POP`,
  `COVAR_SAMP`, `REGR_COUNT`, `REGR_AVGX`, `REGR_AVGY`, `REGR_SXX`, `REGR_SYY`, `REGR_SXY`, `REGR_SLOPE`,
  `REGR_INTERCEPT` and `REGR_R2`. `REGR_COUNT` is a Long, the rest Doubles; they take no `DISTINCT`. Every x the
  same makes the slope, intercept, R² and correlation Null; every y the same makes the correlation Null and R² 1.
- **Ordered-set aggregates** — `PERCENTILE_CONT(p)` and `PERCENTILE_DISC(p) WITHIN GROUP (ORDER BY x [DESC])`: the
  value at fraction `p` (0 to 1) of the ordered non-Null values. `PERCENTILE_CONT` interpolates linearly (a
  Double, or a date for dates); `PERCENTILE_DISC` is the first value whose cumulative share reaches `p`, in the
  key's own type. Neither takes `DISTINCT`.
- **`LISTAGG([DISTINCT] x [, 'separator']) WITHIN GROUP (ORDER BY k [DESC], …)`** — the non-Null values as text
  (each written as `&` writes it) in that order, joined by the separator: a string literal, as the standard has
  it, and none when left out. Null when there are no values.
- **`STRING_AGG([DISTINCT] x, 'separator') [WITHIN GROUP (ORDER BY k [DESC], …)]`** — SQL Server's spelling of
  the same aggregate, and it computes the same thing. The two differ only in what each insists on: `LISTAGG`
  needs the `WITHIN GROUP` and lets the separator go, `STRING_AGG` needs the separator and lets the order go.
  Without a `WITHIN GROUP` the values list in the order the rows arrive — over a window, in window order.
- **`FILTER (WHERE condition)`** — every aggregate, Access's included, takes it after the call (and after `WITHIN
  GROUP`): only the rows the condition is true for go in, so `COUNT(*) FILTER (WHERE x > 1)` counts those rows,
  and a group none of whose rows pass has what an empty group has.

### Window functions

Called with `OVER ([PARTITION BY …] [ORDER BY …] [frame])`:

- **Ranking** — `ROW_NUMBER()` `RANK()` `DENSE_RANK()` `NTILE(n)` `PERCENT_RANK()` `CUME_DIST()`
- **Offset** — `LAG(x [, offset [, default]])` `LEAD(x [, offset [, default]])`
- **Value** — `FIRST_VALUE(x)` `LAST_VALUE(x)` `NTH_VALUE(x, n) [FROM FIRST | FROM LAST]`
- **Aggregates** — every aggregate above, Access's and the extended ones, over a window. The one-argument
  aggregates also take `DISTINCT` there.

`LAG`, `LEAD` and the value functions take `RESPECT NULLS` or `IGNORE NULLS` before the `OVER`. The frame and the
behaviour over a grouped query are described in the [README](../README.md).

---

## Not supported (by design)

- **Access-application-only** (JES-undefined, so correctly absent): `Split`, `CurDir`, `CurrentUser`,
  `Environ`, `Randomize`, and the domain aggregates. `Split` also returns a Variant array (no scalar-SQL
  representation).
- **No scalar-SQL form:** `IRR` / `NPV` (array argument); `Join` / `CVErr` (VBA-only). `Array` is known to the JES
  but has nothing to give a query — `Array(1)` is a data type mismatch, and `Array()` crashes the ACE provider.
- **Known to the JES but refused:** `MsgBox` and `InputBox` — *"Function is not available in expressions"*.
- **Undefined in the JES:** the rest of the VBA library — the file-system, registry-setting, interaction and
  pointer functions (`Dir`, `Kill`, `Shell`, `GetSetting`, `CreateObject`, `VarPtr`, …), `CLngPtr`, `MIRR`,
  `Filter`, `IsArray`, `Erl` / `Err`.

See [page-02c-default-values.md](format/page-02c-default-values.md) for how these functions behave specifically in a
column `DEFAULT` (the DDL-parser-vs-expression-service split, and the forbidden categories).
