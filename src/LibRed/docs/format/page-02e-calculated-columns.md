# Calculated columns — semantics

Column **`AS <expression>`** *semantics*: the expression language ACE accepts, how the cached result is
encoded, and when it is recomputed. Like [page-02c-default-values.md](page-02c-default-values.md) this
describes **engine behaviour** rather than on-disk layout; the 25-byte descriptor, the value envelope and the
long-value route live in [page-02b-columns §3.4a](page-02b-columns.md), and the `LvProp` property blob that
carries the expression is in [system-catalog.md](system-catalog.md).

Everything here is **measured** against ACE's own behaviour.

> **There is no single "what ACE does" to match.** Four independent gatekeepers enforce different rules and
> do not share a rulebook: **DAO** is the only thing that can author a calculated column and refuses to
> modify one afterwards; the **SQL/OLE DB** layer cannot declare one but will happily `ALTER` around it, and
> is the only layer that refuses to write one directly; the **storage engine** enforces the function
> whitelist, and errors on every read of a column whose expression it dislikes; and Access's **Expression
> Builder** offers `$` name variants, of which the storage engine accepts nine. Several behaviours below are therefore a
> *choice* of which layer to follow — each is flagged where it arises.

## What LibRed does

Reads, writes, creates and alters them. It decodes the cached value by the column's `ResultType`, evaluates
the expression itself, and refreshes the cache on exactly the writes ACE would — no more, because the stored
value is a cache of ACE's own evaluation and anything else there produces a file that disagrees with itself.

- the envelope is decoded and encoded (`CalculatedValue`), including the long-value route a calculated Memo
  takes, and the long-value map admits a calculated column whatever its declared type;
- `ResultType` decides how the payload is read, rather than it being inferred from the payload's width;
- `CalculatedExpression` parses and validates, `CalculatedEvaluator` evaluates — every function on the
  whitelist below, each the one implementation the SQL engine uses too (`ExpressionFunctions`), behind the
  calculated column's own gates: the whitelist and its per-function argument rules;
- `RowCodec` recomputes on insert; `RowInserter.Update` does so only when a column the expression reads is
  in the changed set;
- a Memo result too large to inline spills to a long-value page through a callback `RowInserter` hands the
  encoder — a calculated column is the one value the encoder *derives* rather than receives, so it cannot
  have been materialised before the row arrived the way a plain memo is. Recomputing frees the pages the
  previous result held;
- `ColumnSpec.Calculated` authors one, and `DELETE` frees a calculated Memo's pages;
- the SQL front end declares one as `column type AS (expression)` — a LibRed extension, since Access SQL has
  no syntax for one and ACE creates them only through DAO.

**Not done:** changing an existing calculated column's expression or result type (see [Still
open](#still-open)).

## What the file actually carries

Three places, and all three must agree (measured, for every result type DAO will create).

**1. The column descriptor** — a *promoted storage type*, the `0xC0` extended flag, always variable-length,
declared length `39` for a value type (`509` for `DATETIME2`) and `0` when the result is a Memo.

**2. The value envelope** in the variable slot — `[status:4][reserved:12][length:4][payload:n][padding:3]`.

**3. The table's property blob (`LvProp`)**, which is where the real semantics live:

| Property | Type | Meaning |
| --- | --- | --- |
| `Expression` | Memo | the expression text, e.g. `[Qty]*2`, `[A] & "-memo"` |
| `ResultType` | Byte | the **real** result type as a Jet type code |
| `FCMinReadVer` / `FCMinWriteVer` / `FCMinDesignVer` | Text | `14.0.0000.0000`, non-DDL — the Access floor a calculated column forces |

`ResultType` is the authority on how to read the payload, and it is the Jet type code of the type the
column was **declared** with: `01` Boolean, `02` Byte, `03` Int16, `04` Int32, `05` Currency, `06` Single,
`07` Double, `08` DateTime, `0A` Text, `0C` Memo, `10` Decimal. A Decimal result's payload is the 16-byte
`VT_DECIMAL` in the value's own scale, not a Decimal column's 17 bytes ([page-02b §3.4a](page-02b-columns.md)).

The descriptor's type is something else again — the promoted static type of **the expression**, which need
not agree with the declared type at all. A `CDbl(...)` expression on a column declared `dbLong` gets
descriptor `Double`, `ResultType` `Int32`, and a 4-byte Int32 payload. So:

> **descriptor type = promotion of the expression's type · `ResultType` = the declared type · payload is
> encoded per `ResultType`.**

**The payload type cannot be inferred from the descriptor type or the payload width.** That only works
while the declared and expression types agree; where they diverge a reader that guesses misreads the value
or fails outright:

| column | descriptor | `ResultType` | payload | read by guessing |
| --- | --- | --- | --- | --- |
| `CDbl([Qty])` declared `dbLong` | Double | Int32 | 4 bytes | **`1E-44`** — the Int32 read as a Single |
| `CDbl([Qty])` declared `dbCurrency` | Double | Currency | 8 bytes | **`3.45846E-319`** — the scaled int64 read as a Double |
| `CDbl([Qty])` declared `dbInteger` | Double | Int16 | 2 bytes | **fails** — 2 bytes where 8 are expected |
| `CDbl([Qty])` declared `dbText` | Double | Text | *n* | **fails** |
| `CDbl([Qty])` declared `dbBoolean` | Double | Boolean | 1 byte | **fails** |

Reading `ResultType` removes the guess entirely.

**The type a calculated column reports is `ResultType`, not the descriptor's.** ACE's OLE DB Columns rowset
describes each calculated column by its result type: a Yes/No result reports as Boolean (type 11, maximum length
2, not nullable) although its descriptor is Int16, and Long and Double results report as Int32 and Double. A
Text result reports as **long text** — type 130, maximum length 0, the long flag set — exactly as a Memo column
does, whatever length it was declared with.

## The expression language ACE accepts

Enumerated over every Access / VBA scalar function [functions.md](../functions.md) catalogues plus every operator.

**Operators** — `+` `-` `*` `/` `^` `&`, `+` as concatenation, `=` `<>` `<` `>` `<=` `>=`, `And`, `Or`,
`Not`, `Is Null`, `Like`, `In`, unary minus, parentheses, literal-only expressions.

**Text literals** — in double or single quotes, a doubled quote standing for itself: `[A] & "it's"` and
`[A] & 'it''s'` are both accepted, stored as written in `Expression`, and give the same values.

**Math** — `Abs` `Sgn` `Int` `Fix` `Round` `Sqr` `Exp` `Log` `Sin` `Cos` `Tan` `Atn`.

**String** — `Len` `LCase` `UCase` `Trim` `Left` `Right` `Mid` `InStr` `Space` `String` `Str` `Asc`.

**Date** — `DateSerial` `TimeSerial` `Year` `Month` `Day` `Hour` `Minute` `Second` `Weekday` `MonthName`
`WeekdayName`, plus date arithmetic (`[D1]+1`, `[D1]-[D1]`).

**Conditional and inspection** — `IIf`, `Choose`, `IsNull`, `IsEmpty`.

**Conversion** — `CDbl`, and *only* `CDbl`.

**Financial** — all ten: `Pmt` `FV` `PV` `NPer` `Rate` `IPmt` `PPmt` `SLN` `SYD` `DDB`.

### How ACE evaluates it

All measured, each over the same rows as a query (which answers the same, but where noted):

- **Numbers as written** are typed as a query types them ([functions.md](../functions.md)): a whole number a Long
  holds is a Long (`3.0` and `1E5` too), one past it a Decimal (`2147483648.0`), a number with places a Decimal of the
  places written (`1.50`), and a number written with a point whose whole part ends in a zero a Double (`10.0`,
  `3000000000.0`, where `105.0` is a Long); arithmetic on Longs gives a Long (its type measured in a query, where `VarType(1+1)`
  is 3), but one past a Long's range is a Double (`[Qty]*1000000000` over 7 is 7000000000), as OLE Automation's
  arithmetic makes it.
- **`^`** is left-associative and binds tighter than a minus (`2^3^2` is 64, `- 2^2` is -4), and a minus written
  directly against a number is part of it (`-2^2` is 4); a sign against the exponent takes the rest (`2^-2^2` is
  0.0625, `2^+3^2` is 512).
- **Currency.** A Currency result is one at every step, to four places: `Round([Price],2) + [Qty]/32` over a
  Currency `Price` is 12.7188, even in a Double result; `Round`, `Abs`, `Int` and `Fix` keep a Currency.
- **Null.** `Null And False` is False and `Null Or True` True; both stop at the side that decides them, so a guard
  keeps an error away. `x <> Null` is `x Is Not Null`. `In` with a Null item is False when nothing matches. `Null &
  Null` is Null, a Null beside a value `""`. Text is read as a number before a Null propagates, so `"abc" * Null` is
  an error.
- **Comparisons.** Text beside a number the expression computes — a number column included (`[A] = [Qty]`,
  `[Qty] = [Qty] & ".0"` are False for 7) — compares as text. A written number or `False` beside a text column or
  computed text compares as the number the text reads as, so text that is not a number is a type mismatch
  (`[A] > 1` over `'hello'`); beside written text it is always a type mismatch (`IIf([Qty]>=0,0,1) = "0.0"`). An
  `IIf` takes the kind of the arm it chooses, row by row: `IIf([Qty]>=0,[Qty],0) = [Qty] & ".0"` compares as text,
  except for a Null Qty, whose written `0` compares as a number and is True. Each type mismatch is an error cached
  as below. `[Qty] = True` compares with -1 (a query tests the truth instead). Measured on ACE 2010 and Microsoft 365
  alike.
- **The VBA Boolean** — see below.
- **A unary plus** gives its operand's value and type as they are, but a value computed, not written, which the
  comparisons below tell apart: `+"7.0" = 7` is True, `"7.0" = +7` False. A query takes one as a function's result, but
  for a parameter, which is the parameter, and text a comparison operator sets directly against a column, which is still
  written text (`[Qty] = +'3'` is a type mismatch, `[Qty] In (+'3')` is not).
- **Names.** A column's name matches in the database's collation, bracketed or bare (`Ｉｄ` is Id, `[Strasse]` Straße),
  but a space more at its end makes it another's — to the Microsoft 365 runtime, and LibRed; ACE 2010 and the ACE 2016
  redistributable take `[Id ]` as Id (verified). A table's name may stand before it with a `.` or `!` between and no
  spaces. Bracketed, that name is the table's exactly, case included, or the expression *"refers to another table"*
  (`[t].[Id]` in T). Bare, it is any name, the table's or not (`Zz.Id` reads Id), that does not start with `_` and is
  none of `Alike` `All` `And` `Any` `Between` `Eqv` `Exists` `False` `IIf` `Imp` `In` `Is` `Like` `Mod` `No` `Not`
  `Null` `Off` `On` `Or` `Select` `Some` `True` `Xor` `Yes`. After it any word is a column's name (`T.Left`, `T.And`),
  but one starting with `_` or a digit needs brackets.
- **Another calculated column** gives the result its row stores: of its result type (a Byte `2.6` is 3, a Currency
  four places), a Text cut to 243 characters, and Null for an empty Text or Memo.

Everything else is refused, in one of **five** distinct ways — a validator has to reproduce all five:

| Message | Cases |
| --- | --- |
| `The expression <X> cannot be used in a calculated column.` | the policy whitelist — listed below |
| `Expression not supported for conversion` | `Eqv`, `Imp`, `Between` |
| `Syntax error in expression.` | a call with the **wrong number of arguments** (below), and `CDec` at any arity — the one exception to that reading |
| `The expression cannot be saved because it refers to another table.` / `... refers to itself.` | scope violations |
| `The type of field '<X>' cannot be used as part of a calculated column. …` | reading an attachment, multi-value, OLE or Binary column, or a calculated one with a Binary result, inside `IsNull` too; every other type can be read |

### A `DATETIME2` result

DAO field type 26. The descriptor's length is 509 and its precision and scale 0; the payload is a `DATETIME2` field's 42
bytes ([data-types.md](data-types.md)), at precision 7 unless it is a copied one. Verified:

- A `DATETIME2` column's value is stored as it is, through an `IIf` too. A date is stored to the second.
- Text is stored as the date it reads as in the regional settings, the digits after its last period a fraction of a
  second whatever the rest is (`3.4.2021` is 03:04:00.2021), a year under 100 being that year. Text that is no date, a
  number and a VBA Boolean are error 13.
- The descriptor's LANGID bytes are zero too.
- The column is refused — *"The expression could not be saved because its result type, such as binary or NULL, is not
  supported by the server."* — for a written `Null`, an `IIf` between two, arithmetic over a `DATETIME2`, and an `IIf` or
  `Choose` between one and a date. `[K] = Null` is refused as *"Expression not supported for conversion"*; `[K] <> Null`
  is `Is Not Null`.
- A `Choose` giving a `DATETIME2`, or one under a minus, `&`, `Abs`, `Left` or the function `IsNull`, is accepted and
  caches an error in the row.
- So does a row that comes to compare a `DATETIME2` with a Null (two Nulls are no error) or a number, or to give
  `DateSerial` or `TimeSerial` a Null; an `IIf`, `And` or `Or` that decides first keeps the error away. One compares with
  a date and with text, and a Null is `In` a date.

LibRed keeps a date's milliseconds ([functions.md](../functions.md)). It refuses the column for the `Choose` group and
for an `In` over a `DATETIME2`, and the row where ACE caches an error, for a `DATETIME2` compared with text, and for text
with a period before any time, or in the ISO form with a `T`.

### Access's Expression Builder list

Access's Expression Builder, opened on a calculated column, lists the functions it will offer. Its list and
the functions listed above agree **exactly** — every function the builder shows is accepted, and nothing
accepted is missing from it. Two entries on it need care.

**`IsEmpty` is accepted, and is a constant.** VBA's `IsEmpty` asks whether a Variant was never initialised,
which a stored column value never is: ACE returns `False` for a column holding a value *and* for one holding
Null. It is on the whitelist but can only ever be `False`.

**A `$` name variant is accepted exactly where its plain name is**: `LCase$` `Left$` `Mid$` `Right$` `Space$`
`Str$` `String$` `Trim$` `UCase$`, and no other function's `$` form (verified, ACE 2010 and Microsoft 365, every
VBA function that has one). It computes what the plain name does, except over a Null: a `$` form returns a
String, which cannot hold Null, so where the plain name stores Null ACE refuses the insert with *"Error
evaluating CHECK constraint"* — `Left$([A],2)` over a Null `[A]`, where `Left([A],2)` stores Null. Over a value
or the empty string the two store the same. LibRed refuses the write where ACE refuses the insert.

### Optional arguments must be supplied — but only for some functions

[MSDN ff945943](https://learn.microsoft.com/en-us/previous-versions/office/developer/office-2010/ff945943(v=office.14))
states it twice: *"Although the third parameter for the Mid method is optional in VBA, calculated fields
require you to supply all parameter values"*, and *"you must supply all parameters for methods that you
call, even if the parameters are optional."*

It is real: `InStr([A],"a")` is a **syntax error**, while `InStr(1,[A],"a")` and `InStr(1,[A],"a",0)` are
both **accepted**. `Mid` behaves the same way: `Mid([A],2)` is a syntax error, `Mid([A],2,3)` is fine,
which is the article's own example. A calculated-column parser therefore has to enforce arity, and must report a wrong count as a *syntax* error rather than a policy
refusal.

> **A syntax error means the wrong ARITY, not an unknown name — the opposite of the obvious reading.**
> `NotAFunction([Qty])`, a name nothing could know, gets the *policy* message; `Abs([Qty],2)` and `Abs()`, a
> whitelisted name with the wrong count, get *"Syntax error in expression."* So "syntax error" says nothing
> about whether ACE knows the function. `CDec` is the one case that resists the rule: at one argument it is still a syntax error rather than a policy refusal, which sets
> it apart from every other rejected conversion.
>
> **`InStr` takes three or four arguments here, never two** — its behaviour otherwise is the ordinary one in
> [functions.md](../functions.md): with no compare argument it searches under the **database's** locale ID
> (page 0's, sort ID included), and for a compare argument that is Null ACE caches an error its own reader refuses,
> whatever the strings are. The other three-argument shape, `InStr([A],"a",1)`, is accepted at design
> time and then caches a value ACE cannot read, because `start` receives a non-numeric — the same trap as an
> index on a calculated column.

But the rule is **not universal**, whatever the article says. `Weekday([D1])`, `MonthName(1)`,
`WeekdayName(1)` and `Round([Price])` are all accepted with their optionals omitted. So it is per-function,
and the only safe course is to record the required arity of each whitelisted function by measurement.

The financial ten, each in its shortest legal VBA form and again with every argument supplied: `Pmt` `FV`
`PV` `NPer` `Rate` `IPmt` `PPmt` `DDB` all accept the short form, `SLN`/`SYD` have no optionals to omit, and
every shape is accepted. So on everything measured **`Mid` and `InStr` are the only two functions that demand
every argument** — they are the exception to the article's rule, not an illustration of it.

Supplying every optional does **not** rescue anything on the policy list: `Replace`, `StrComp`, `InStrRev`,
`StrConv`, `Format`, `FormatCurrency`, `FormatNumber`, `FormatPercent`, `FormatDateTime`, `DatePart`,
`DateDiff`, `DLookup`, `DCount`, `Rnd` and `Nz` are refused in full form too. The two rules are independent.

The article also notes that a calculated field **cannot call a user-defined function**, only built-ins —
consistent with everything measured, and with the whitelist being fixed rather than extensible.

Refused by policy: `\` `Mod` `Xor`; every conversion except `CDbl` (`CBool` `CByte` `CInt` `CLng` `CSng`
`CCur` `CStr` `CDate` `CVar`); `Rnd` `Timer`; `LTrim` `RTrim` `InStrRev` `Replace` `StrReverse` `StrComp`
`StrConv` `Val` `Chr` `Hex` `Oct`; `Format` `FormatCurrency` `FormatNumber` `FormatPercent`
`FormatDateTime` `Partition`; `Now` `Date` `Time` `DateAdd` `DateDiff` `DatePart` `DateValue` `TimeValue`;
`Switch`; `IsNumeric` `IsDate` `IsError` `TypeName` `VarType`; `RGB` `QBColor`; every byte/wide variant
(`AscB` `LenB` `LeftB` `RightB` `MidB` `InStrB` `ChrB` `AscW` `ChrW`); `Nz` `Environ` `CurDir`
`CurrentUser` `DLookup` `DCount`; and every aggregate (`Sum` `Count` `Avg` `Min` `Max` `First` `StDev`
`Var`).

**Why `CDbl` and nothing else?** The rule is not about a conversion agreeing with the declared type. Each
conversion against its **matching** declared type — `CBool→dbBoolean`, `CByte→dbByte`, `CInt→dbInteger`,
`CLng→dbLong`, `CCur→dbCurrency`, `CSng→dbSingle`, `CDate→dbDate`, `CStr→dbText` — is refused, and `CDbl` is
accepted against `dbDouble`, `dbLong`, `dbCurrency` and `dbSingle` alike. It really is `CDbl` and only
`CDbl`, regardless of the declared type.

The reading most consistent with the evidence — offered as a hypothesis, not a measured fact — is that the
evaluator's native numeric type **is** Double (OA's `R8`), so `CDbl` is an identity assertion rather than a
conversion: it asks the engine for the type it already computes in. Every other `C*` asks it to *produce* a
different runtime type, and the declared type already does that job through `ResultType`, so they are both
redundant and unsupported. The descriptor evidence fits: `CDbl` against any declared type yields descriptor
`Double`, i.e. the expression's own type. It does not explain everything — `Val` also returns Double and is
refused — so the curation is still partly historical.

"Deterministic, row-local, no I/O" explains the big exclusions — `Rnd`/`Timer`/`Now`/`Date`/`Time` are
volatile, `DLookup`/`DCount`/aggregates and other-table references leave the row, `Environ`/`CurDir`/
`CurrentUser` are environment. It does **not** explain the edges, which have to be taken as measured:
`Trim` is in but `LTrim`/`RTrim` are out; `InStr` is in but `InStrRev` is out; `Asc` is in but `Chr` is out;
`Str` is in but `Val` is out; `CDbl` is in but every other conversion is out; `MonthName`/`WeekdayName`
are in but `Format` is out; `Like` and `In` are in but `Between` is out; and all ten financial functions
are in.

## How it is implemented

**Two evaluators over one set of functions.** `LibRed.Engine` has an expression evaluator already, but the
dependency runs `Engine → Core` and this evaluation happens in **Core**, at row-encode time: a Core-only
caller (`Table.Insert` is public API) has to get its answer without the engine. So the functions and the
operator and value helpers live once, in Core's `ExpressionFunctions<TExpression>`, and both evaluators derive
from it — the engine's `ExpressionEvaluator` over the SQL AST, Core's `CalculatedEvaluator` over the
calculated column's own parse tree — so one formula cannot answer differently through SQL than through a
calculated column. `CalculatedEvaluator` implements no function; it applies what is the calculated column's
alone — ACE's whitelist, the nine `$` forms it accepts, the measured argument counts, and the Null arguments whose cached
error LibRed refuses to write — and then calls the shared one. Each evaluator walks its own tree, and the
subset stays semantically its own language — the Access *expression service*, not Access SQL.

**Authoring.** `ColumnSpec.Calculated` builds one: promoted storage type in the descriptor, `0xC0`, variable
slot, the constant declared length. `CREATE TABLE` and `ADD COLUMN` write the
`Expression`/`ResultType`/`FCMin*Ver` properties. A Memo result gets its long-value maps, keyed off the
**result** type because the declared type is `Text` and says nothing — so neither the reader nor the
write-side guard in `TableDefinition` may demand that a map's owner be Memo/OLE. The ACE-14 gate goes through
`SchemaEditor.RaiseFormatFor`, raising the file rather than refusing, as for `BIGINT`/`DATETIME2`.

**Validation runs before anything is written** (`CalculatedExpression.ParseValidated`): the whitelist above,
plus self-reference, an unknown column, a column of a type that cannot be read, and the `$` form of any function but those nine. It is mandatory rather than a courtesy —
an expression ACE rejects does not produce a merely odd file, it produces a column ACE refuses to read at
all. Measured end to end: ACE accepts, evaluates and *recomputes* a column LibRed authored, for every result
type including a spilled Memo.

**`ALTER` leaves a calculated column working.** `ADD COLUMN`, `DROP COLUMN`, `ALTER COLUMN` (retype) and
`RenameColumn` all leave a calculated column working. Every one of them edits the definition in place, a
retype to or from Memo/OLE included ([page-02b §3.8](page-02b-columns.md)), so a calculated column's
descriptor and its `Expression`/`ResultType` properties are never rebuilt, and a re-laid row carries its
cached value as the chunk it was.
Dropping a column an expression reads is **refused**, which ACE does not do; see below.

**Text compression follows the declared type**, and the encoding rule is in
[page-02b-columns §3.4a](page-02b-columns.md) with the rest of the layout. It is called out here because it
is not cosmetic: compressing a 36-character Memo result shrinks it from 95 bytes to 61, under the inline
limit, so the value never reaches a long-value page at all.

## How ACE treats a calculated column

**The cache is authoritative, and recomputation is narrow.** Poking a wrong value straight into the stored
envelope and asking ACE for it returns *the wrong value* — ACE does not re-evaluate on read. Updating a
column the expression does **not** reference leaves the poked value in place. Updating one it **does**
reference recomputes, even when the written value is unchanged:

| step | ACE returns |
| --- | --- |
| after `INSERT` with `Qty=7`, `C = [Qty]*2` | `14` |
| after poking `999` into the envelope | `999` |
| after `UPDATE T SET A='changed'` (not referenced) | `999` |
| after `UPDATE T SET Qty=7` (referenced, same value) | `14` |
| after `UPDATE T SET Qty=10` | `20` |

So a writer must recompute **exactly when a referenced column is in the changed set** — `RowInserter.Update`
receives that set. Recomputing unconditionally would write bytes ACE would not have written, and
recomputing never would leave a stale cache that ACE would have refreshed. It also means a stale cache is a
legitimate on-disk state, so LibRed reading it back verbatim is right.

**A column that reads another calculated column is recomputed with it** (verified): over `C1 = [N]+1` and
`C2 = [C1]+[B]`, writing `N` recomputes both, C1 first wherever the two stand in the table, and writing `B` recomputes
C2 alone, from C1's cached result, stale or not (99 cached there gives 104 for `B = 5`). In a file where two read each
other, ACE takes the writes and refuses every read of both (*"This calculated column contains an invalid
expression."*); LibRed refuses to create them and to write a row over them.

**A CHECK or a table `ValidationRule` that names a calculated column reads the result the row stores**
(verified, ACE 16): the one an `INSERT`, or an `UPDATE` writing a column the expression reads, computes — after
the cut to 243 characters below, so `Len(C) <> 243` refuses a 400-character Text result and `Len(C) < 300` lets
it in — and on any other `UPDATE` the cached one, so `SET B = 1` over a row whose cached result breaks the rule
is refused. A Memo result is read whole. A result that is an error, new or cached, is an error evaluating the
rule (*"Error evaluating ckK CHECK constraint. ckK"*, or with no name for a `ValidationRule`), `C IS NOT NULL`
included: to a rule an error is not Null. A rule that does not name the column lets such a row through.

**A calculated column cannot be written directly, and the refusal is uniform.** ACE rejects an `INSERT` that
names one and an `UPDATE` that sets one with the same message — *"Cannot update 'C'; field not updateable."*
— so a value for it is an error rather than something to override or ignore. LibRed refuses both
(`RejectExplicitCalculatedValues`). The two paths must test different things: on `INSERT` a value in the
slot is the signal, because nothing else puts one there, while on `UPDATE` it has to be membership of the
changed set, since callers hand back the whole row they just read and the slot legitimately still holds the
cached value.

**ACE has no route to change an existing calculated column's expression.** DAO refuses to mutate any field
of a *saved* `TableDefinition` — *"Operation is not supported for this type of object."* — and that refusal is
generic: an ordinary column gets it too, so it says nothing about calculated columns specifically. Access
itself refuses too: setting the saved field's `Expression` property through its own `CurrentDb` fails with
*"Cannot define field more than once."* and leaves the expression and every cached value as they were
(verified). Only the table designer's UI offers the change. There is therefore no oracle for "alter the
expression", and anything LibRed offers there is its own extension rather than ACE-matching behaviour.

**ACE does not protect a reference; every SQL ALTER is accepted, two of them destructively** (measured):

| operation | ACE | the calculated column afterwards |
| --- | --- | --- |
| `ADD COLUMN Extra LONG` | accepted | evaluates |
| `ALTER COLUMN Qty DOUBLE` (a column it reads) | accepted | evaluates |
| `DROP COLUMN Qty` (a column it reads) | accepted | **unreadable** |
| `DROP COLUMN <the calculated column>` | accepted | gone |
| `ALTER COLUMN A TEXT(60)` (unrelated) | accepted | evaluates |

So dropping a column an expression reads is not refused — it simply leaves a calculated column ACE can no
longer evaluate. **LibRed deliberately does not match this**, and refuses the drop:

> Column 'Qty' cannot be dropped because 'C' is a calculated column that reads it. Drop it first.

ACE's permissiveness here is a one-way door. The drop is accepted, the calculated column becomes
unevaluatable, and there is no repair short of recreating it — because, per the finding above, ACE has no
route to edit an expression at all. Refusing keeps the file readable and costs a caller who genuinely wants
the column gone one extra statement. An expression that fails to parse counts as reading nothing rather than
throwing: a safeguard must not become a blanket refusal to drop anything because some unrelated column's
expression is malformed.

**Renaming a referenced column must repoint the expression.** A rename that leaves the expression naming the
old column makes ACE fail every read of the calculated column — a table broken by an operation that named a
*different* column, and invisible to a reader that only returns the stale cache. LibRed repoints it
(`CalculatedExpression.RenameColumnReference`). The rewrite is textual so the author's spacing and bracketing
survive, which means it has to know where a name is *not* a reference: inside a string or `#date#` literal,
before a `(` as a function name, before a `.` or `!` as a table's, or as a prefix of a longer name.

**Renaming the table** does the same to an expression that brackets its name: ACE leaves `[T].[Id]*2` as it is, and
every read of the column then fails, while `T.Id*2` still evaluates (verified). LibRed repoints the bracketed name.

**A TDEF rebuild must keep the column calculated.** `ADD COLUMN` and `DROP COLUMN` both rebuild the
definition, and the expression lives in the table's property blob rather than the 25-byte descriptor, so a
rebuild that carries the `0xC0` flag across while losing the expression leaves a column ACE can no longer
evaluate. Measured: both preserve `IsCalculated`, the expression and the result type, and ACE still evaluates
the column afterwards.

**Indexing one is refused, and that matches Access rather than diverging from it.** Access's *designer* does
not offer a calculated column in the Indexes dialog at all, and will not let it be the primary key — the one
field in the table for which that option is absent. The *storage engine* agrees, refusing every insert into a
table where one is indexed. Only **ACE via SQL** accepts it, which is why the trap is reachable at all: you
cannot construct this state by clicking, only by writing SQL — exactly where LibRed lives. LibRed refuses on
every route: `CREATE INDEX`, `CREATE UNIQUE INDEX`, a composite that merely includes one, a table-level
`CONSTRAINT … PRIMARY KEY`/`UNIQUE`, and the inline `col type PRIMARY KEY` form.

**Indexing a calculated column is a trap, not a feature.** On an empty table ACE accepts `CREATE INDEX` and
even `CREATE UNIQUE INDEX` on one — and then refuses every `INSERT` into the table with *"Operation is not
supported for this type of object."* Once the table has rows, the `CREATE INDEX` itself is refused with that
message. Verified for every value result type; a Memo result is refused at `CREATE INDEX` as any Memo column
is (*"Invalid field definition 'C' in definition of index or relationship."*). So there is no index-key
encoding to define: such an index can never be populated.

**Declared length is a constant, and the requested size is discarded.** `39` for every value type but `DATETIME2`, `509` for
`DATETIME2` and for Text whatever size was asked for (10, 60 and 255 all give 509), `0` plus a long-value map for Memo. `39` is
not a payload ceiling tied to any type — a calculated GUID lands on Text/39 as well. The requested size is
not kept, so a `Text(5)` calculated column stores a much longer result — but **a Text result is cut to 243
characters**, what the 509 bytes hold as UTF-16 past the 23-byte envelope. ACE cuts before it compresses, so a
result that compresses is cut too (300 `a` store as the 2-byte mark and 243 bytes; 300 `Ж` as 486 bytes), and
it cuts without an error, on OLE DB and DAO writes alike (verified, ACE 2010 and Microsoft 365). A **Memo**
result is not cut: 300 characters store and read back in full. A Text payload longer than 243 characters is a
row ACE's OLE DB reader refuses (*"Multiple-step OLE DB operation generated errors"*), and DAO reads back
only its first 243.

**A zero-length payload means Null — except for text, where it means the empty string.** The two are the
same bytes on disk, because an empty string also encodes to nothing, and ACE resolves the ambiguity by
type: `Left([A],2)` over a Null `[A]` stores an empty payload and reads back `""`, while the same empty
payload under a `DateTime` result type reads back Null. Reading it as Null in both cases is a silent
disagreement about a value nothing ever recomputes.

That `""` is what OLE DB reads. **DAO reads a calculated Text's empty payload as Null** — over `[A]` holding `''` and
over a Null `[A]` alike — while it reads a calculated Memo's as `""`, as OLE DB does (verified, ACE 2010 and Microsoft
365: `[A]`, `Left([A],2)` and an `IIf` choosing `""`, as Text and as Memo). The bytes are the same either way, so a
reader can match only one of the two; LibRed reads `""`, as OLE DB does.

**Against the 4060-byte record cap a calculated column is a variable column** (verified at both
boundaries):

- **Declared**, it costs its 2-byte offset entry and its null-bitmap bit and nothing else — on a table with no
  variable column yet, the widest record ([page-02b §3.7](page-02b-columns.md)) grows by exactly 2 bytes, the
  variable section's 4-byte allowance becoming 6. A table whose widest record already sits at the cap cannot
  take one: ACE then refuses the whole database (*"Unrecognized database format"*). DAO itself does not check —
  it appends the column and writes the file ACE then refuses — so a declaration ACE accepts is not proof that
  the table is usable.
- **Stored**, its envelope is variable data in the row, counted against the cap like any other: 27 bytes for a
  Long value (23 of envelope, 4 of payload). So a table that just admits the column must give up another 27
  bytes of fixed region before a row holding a value fits; until then every insert is *"Record is too large"*.

LibRed agrees at both edges: `ValidateRecordFits` refuses the over-cap declaration up front, and the insert
check refuses the over-cap record.

**The engine evaluates the stored text, and enforces the whitelist itself.** Authoring a column with an
allowed expression and then patching the stored `Expression` property on the page to another string of the
same length — bypassing DAO entirely — shows both halves:

| patched to | LibRed reads Expression | ACE reads cached row | ACE inserts a row | ACE recomputes |
| --- | --- | --- | --- | --- |
| `[Qty]*3` (allowed) | `[Qty]*3` | `14`, the stale cache | `21` = 7×3 | `30` = 10×3 |
| `CInt(9)` (refused) | `CInt(9)` | **error** | row inserted, value **empty** | **error** |
| `Now()+0` (refused) | `Now()+0` | **error** | row inserted, value **empty** | **error** |

The control proves the engine really reads and evaluates the property text — not a compiled form cached
elsewhere — so the expression string is the source of truth for writes and the envelope is the source of
truth for reads. The other two prove the whitelist is **not** a DAO-side courtesy: ACE raises
*"This calculated column contains an invalid expression."* on every read of that column, and inserts leave
the value empty.

Two consequences. **Validation is mandatory, not optional** — an unvalidated expression does not produce a
merely odd file, it produces a column ACE cannot read at all. And **a reader that returns the cached value
is more permissive than ACE**, which refuses such a column outright; whether LibRed should match that is
[Still open](#still-open) item 2.

## Still open

1. ~~**Where `39` and `509` come from**~~ — **as far as measurement can take it.** There are **four**
   constants: `0` for Memo, `509` for Text at any requested size and `DATETIME2`, **`510` for Binary**, and `39` for
   everything else, GUID included. Nothing moves them: not the requested size, not the length of the
   expression. *Why* those particular numbers is not something ACE can be asked; what matters for writing
   them is that they are fixed.
2. **Should LibRed refuse to read what ACE refuses?** The two cases are decided differently. A **cached
   error** throws, matching ACE, which will not hand back such a row at all — settled, and the precedent for
   the rest. An **unwhitelisted expression** is still read: the cached value is perfectly well-formed, and
   nothing measured says ACE's refusal there protects anything on disk.

   The tension between the two — strictness for correctness against leniency for recovery — is better
   resolved by a **lenient "recovery" mode** than by softening the default. Reading a damaged or
   engine-rejected file is a real use, but it is a *different* use from being a faithful engine, and letting
   it dictate the default is what produces a reader that quietly invents values. A recovery mode would be
   engine-wide rather than a calculated-column feature: surface the error rather than throwing on it, keep
   enumerating past rows that cannot be decoded, and report what was skipped. Noted as a future direction,
   not scheduled.
3. ~~**`InStr` and `CDec` fail as a *syntax* error**~~ — **answered**: a syntax error means the wrong arity,
   not an unknown name. See the note above.
4. ~~**Full value parity with ACE**~~ — **done.** Evaluated values agree with ACE over nulls, the empty
   string, zeros, negatives, a tiny Currency, a non-ASCII character and pre-epoch times, except where the
   expression raises an error: `CDbl` over a Null, an overflow (a -1 that is not a VBA Boolean in a Byte among them),
   a division by zero, and a type mismatch — text that is not a number read as one (`[A] * [Qty]`, `-[A]`,
   `"abc" * [Qty]`), and text compared with a written number or with `False` (`[A] > 1`, `[A] <> False`,
   `IIf([Qty]>=0,0,1) = "0.0"`).

   The first is `CDbl` over a Null. **The VBA conversion functions do not propagate Null, they raise
   on it**, so `CDbl(Null)` is an error rather than a Null result — unlike every other whitelisted function,
   which propagates Null. `CDbl` is the only conversion on the list. `IIf` and `And` evaluate only what decides
   them, so a guard keeps the error away: `IIf(IsNull([Qty]), 0, CDbl([Qty]))` and
   `([Id]<0) And (CDbl([Qty])>0)` over a Null `Qty` store a value, not error 94 (measured).

   The bytes settle what "an error" means on disk, and it is **not** the same as Null: the envelope's leading
   field holds the **VBA error number** (94 "Invalid use of Null", 13 "Type mismatch"), and an error envelope
   fills the 39-byte declared length with zeros after the status, against 23 bytes for a Null — see
   [page-02b §3.4a](page-02b-columns.md).

   **Reading** is settled: a non-zero status throws rather than decoding as Null, naming the VBA error and
   the expression that raised it. Zero is that field's success code, so a value and a propagated Null both
   read exactly as before. An update or delete does not read the result, so such a row can still be rewritten,
   and an update of a column the expression reads recomputes it — the repair ACE allows.

   **Writing** is settled too, and diverges deliberately: **LibRed refuses the row.** For a Text or Memo
   result that is what ACE does as well — it refuses the insert with *"Error evaluating CHECK constraint."*
   (verified). For a value result ACE accepts the insert
   and caches the failure, after which its own reader rejects that row — and the state is **sticky**: a
   compact-and-repair does *not* clear it (still error 94 afterwards, rows intact); the only thing that does
   is an `UPDATE` writing a column the expression reads, forcing a recompute — which needs a value for the
   very column that was Null. So writing it produces a row that neither engine can read and that the obvious
   repair does not fix. Refusing costs the caller a guard and keeps the file readable, the
   same trade as refusing to drop a column an expression reads.

   **Overflow is one of these errors.** A result past its result type caches VBA error 6 (measured). LibRed
   refuses the row, as above.

   **So is a division by zero** (measured): `[Qty]/0` caches error 11, "Division by zero", over any number but 0,
   and error 6, "Overflow", over 0 — 0/0 is an overflow, as VBA raises it — while over a Null it is a plain Null.
   LibRed refuses the row, as above.

   **A VBA Boolean result is stored by its own rule** (measured). `IsNull`, `IsEmpty` and `Like` give VBA's
   Boolean, which a Text or Memo result stores as `-1` or `0` and a Byte result stores True as **255**; any other
   -1 — a Long, a comparison, `Not`, a Yes/No column — is an error in a Byte, cached as above. Inside the
   expression the same Boolean is `True` or `False` to `&`, `Str`, `Len`, `UCase`, `LCase`, `Trim`, `Left`, `Right`,
   `Mid`, `InStr`, `Choose`/`IIf` passing it on and a `Like` operand, while `Asc` and a comparison with text take it
   as `-1` or `0`. A comparison's result, `Not`, `And`, `Or` and a Yes/No column are `-1` or `0` everywhere.

   **A `Like` cannot go through OLE DB** (measured): an insert over OLE DB caches Null in a Yes/No result and is
   refused for a Text one (*"Error evaluating CHECK constraint"*), and OLE DB reads no row of a column whose
   expression holds a `Like`, whoever wrote it. Through DAO the insert computes the value and the row reads, with the
   pattern in ANSI-89 (`*`, `?`, `#`).

   **`ADD COLUMN` computes the rows already there** (measured). LibRed rewrites each existing row with its result
   in the same transaction as the add, so a row the expression fails on refuses the whole add. So does a row that breaks
   the table's `ValidationRule` or a CHECK, or on which one is an error (verified: *"Cannot change a rule while the rules
   for this table are in use."*); a Null passes, and a column's own rule, or a `ValidationRule` naming a column renamed
   since, is not asked. LibRed holds the SQL `ADD COLUMN` to this, its Core API to no rule, as for an insert.
5. **Changing an existing column's expression or result type — out of scope by decision, not unfinished.**
   ACE offers no route to it at all, so LibRed would be *defining* the behaviour rather than matching any,
   including having to recompute every existing row at once (nothing re-derives a cached value on read).
   **Drop the calculated column and add it again** instead: both halves are supported, neither touches the
   data columns, and the result is indistinguishable from one ACE authored. Refusing to drop a column an
   expression reads is what keeps that the only way the two can get out of step.
6. **Whether EF's `HasComputedColumnSql` maps onto the SQL syntax** LibRed has for declaring one
   (`column type AS (expression)`, above) is not decided.
