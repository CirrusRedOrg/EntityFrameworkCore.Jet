# Column DEFAULT values in Jet/ACE (and LibRed)

> Part of the [LibRed Jet / ACE file-format reference](README.md). This page covers `DEFAULT` **semantics**
> (engine behaviour); the on-disk storage of the default text is in [system-catalog.md](system-catalog.md),
> and the function catalog in [`../functions.md`](../functions.md).

Reference for how a column's `DEFAULT` behaves in the Jet/ACE engine and how LibRed matches it. Everything here
is **verified against ACE** (`Microsoft.ACE.OLEDB.16.0`) and, where noted, corroborated by the DAO
[`Field2.DefaultValue`](https://learn.microsoft.com/office/client-developer/access/desktop-database-reference/field2-defaultvalue-property-dao)
reference. The on-disk storage of the default text is covered in [`system-catalog.md`](system-catalog.md)
(LvProp / `DefaultValue`).

## The mental model: more than a constant, less than a computed value

A Jet default is **a per-row expression, not a stored value**. It is kept as source text in the column's
extended-properties (`LvProp`) blob (e.g. the literal strings `"0"`, `"Now()"`, `"GenUniqueID()"`) and
**evaluated afresh on every insert** that omits the column. A constant literal is simply the degenerate case of
that expression.

```
constant literal   →   Jet DEFAULT expression   →   calculated column
 (static value)         (dynamic, row-blind)         (dynamic, row-aware)
```

- **More than a constant:** it can call functions and build expressions — `Now()`, `GenUniqueID()`,
  `"INV-" & Year(Now())`, `IIf(...)`. The value is produced per row, not baked in at create time.
- **Less than a computed value:** it is **row-blind and context-free**. It sees only the *environment* (the
  clock, the RNG, constants, pure scalar functions). It cannot see other columns, other tables/queries, or
  aggregates. It also fires **once** — the result becomes an ordinary, user-editable stored value (a calculated
  column, by contrast, is bound and recomputes).

Access has both ends of that spectrum as distinct features: `DEFAULT <expr>` (this document) and **calculated
columns** (ACE 2010+, an expression column that *can* reference sibling columns) — the genuine "computed value".

## What a default may and may not contain

Verified against ACE and matching the DAO doc ("can't contain user-defined functions, … SQL aggregate
functions, or references to queries, forms, or other Field2 objects"):

| Allowed | Forbidden |
|---|---|
| Constants (numbers, strings, dates) | **Other columns** (`[A]`, `A + 2`) |
| Scalar functions (`Now()`, `UCase()`, `IIf()`, …) | **Tables / queries** (a subquery) |
| Operators: arithmetic, `&` concat, comparisons | **Aggregates** — SQL (`Sum`, `Count`) *and* domain (`DCount`) |
| Nested / compound expressions | **User-defined / unknown functions** |

LibRed rejects **every** forbidden category, matching ACE (see the parity table under "LibRed specifics").

## Two parsers: DDL front-end ⊊ expression service

The single most important structural fact: ACE has **two** places that touch a default, with different
capabilities.

1. **The OLE DB *DDL parser*** (`CREATE TABLE … DEFAULT <expr>`) is narrow and inconsistent. It accepts a
   literal or a simple function call, but rejects concatenation, **spaced arithmetic** (`1 + 2` → "Syntax error in
   CREATE TABLE statement"!, where `1+2` is accepted), and nested calls (`Year(Now())`, `CBool(Choose(...))`).
   Quirks abound: `Now()+30` parses but `Now() + 30` doesn't; `(UCase('hi'))` parses but `UCase('hi')` doesn't.
   **Parentheses are not an expression-escape** (unlike SQL Server's `DEFAULT (expr)`) — `(1+2)` is still
   rejected. A **leading `=`** is accepted by `CREATE TABLE`, `ADD COLUMN`, `ALTER COLUMN … DEFAULT` and
   `ALTER COLUMN … SET DEFAULT` alike, and stored as written, `=` included. What may follow it is no more consistent:
   `=1`, `='a'`, `=1+1`, `=(1 + 1)`, `='a'&'b'`, `=Left('abc', 2)`, `=UCase( 'x' )`, `=GenUniqueID()` are
   accepted; `= 1`, `=1 + 1`, `='a b'`, `=#2020-01-02 10:00:00#`, `=UCase('x')`, `=Year(Now())` are a syntax error,
   and `==1` and a bare `=` are refused as "Syntax error (missing operator) in table-level validation expression"
   (all verified).

2. **The expression *service*** (used to *evaluate* a stored default at insert, and by field validation rules)
   handles the full expression language. It compares as it does in a calculated column, not as a query does
   (verified, on a default ACE applies; the same text in an ACE `SELECT` gives the query's answer):
   - `IIf(2 = True, 1, 0)` inserts 0: `= True` compares with -1, where a query tests the truth and gives 1.
   - `IIf(IsNull(2 IN (1, NULL)), 1, 0)` inserts 0: the IN list skips the Null item.
   - Written text beside a written number or `False` is "Type mismatch": `IIf('abc' <> False, 1, 0)`,
     `IIf('0' <> False, 1, 0)` and `IIf('5' = 5, 1, 0)` fail the insert, where a query gives 1 and 0 for the first
     two. ACE's DDL evaluates the default when it is declared, and refuses these there with the same error.
   - `IIf(Trim('10') > 5, 1, 0)` inserts 1 and `IIf(5 + 0 = '5.0', 1, 0)` inserts 0, as in a query: text a
     function returns reads as a number, and a computed number beside text compares as its text.

> **They do not even share a lexer.** ACE's SQL parser accepts `` `backtick` `` identifier quoting — it is
> what EF Core's Jet provider emits for every identifier — and the expression service does **not**. It reads
> `` `Qty` `` as a field whose name literally includes the backticks and fails with *"Could not find field
> '`Qty`'"*. It shows in a calculated column's `Expression`. That is the same smuggling route as the compound
> defaults above, but it lands the other way round: the DDL parser stores something the service cannot
> evaluate, so the table ends up unusable rather than usefully extended. A calculated column's expression LibRed
> writes into `LvProp` therefore has to be in the service's own syntax — brackets, not backticks — whatever
> quoting the SQL it came from used.
>
> A **`CHECK` constraint depends on the engine build.** ACE stores `` `Qty` > 0 `` with its
> backticks, through `CREATE TABLE` and `ALTER TABLE … ADD CONSTRAINT` alike. The current Microsoft 365 Access
> Runtime (x64) then enforces it. ACE 2010 (x86) and the 2016 Access Database Engine redistributable (x64) do
> not: their CHECK evaluator reads `` `Qty` `` as a field named with the backticks, so every insert
> fails with *"Could not find field '`Qty`'"*, its own writes included (verified). LibRed stores a
> check's text as written, so a backtick-quoted check it writes is enforceable only by the newer engine.

Consequence: a compound default that the DDL parser refuses can still be **stored** (via the table designer, DAO,
or LibRed writing `LvProp` directly) and is then **read and applied** by ACE at insert. Verified:
`"INV-" & Year(Now())` → `INV-2026`, `1 + 2` → `3`, `Year(Now())` → `2026`, `CBool(Choose(1,0,1,2))` → `False`,
all written by LibRed and applied by ACE. **LibRed's own SQL front-end (ANTLR) is a superset of ACE's DDL** — it
parses these uniformly — so LibRed can create defaults ACE's DDL can't, and ACE consumes them.

The forbidden categories, by contrast, are enforced by the **expression service** at evaluation time, so they
cannot be smuggled past it: a column-ref default written to `LvProp` opens cleanly but is rejected on the insert
(`[A]+2` → "does not recognize … the field 'A' … or the default value"), and no row is written.

## Validation rules

A column's and a table's `ValidationRule` (with an optional `ValidationText`) are text properties in the table's
`LvProp` blob ([system-catalog](system-catalog.md)). ACE's SQL cannot set either; DAO's `Field.ValidationRule` and
`TableDef.ValidationRule` do, as Access's designer does. DAO refuses a rule holding a subquery (*"Object invalid or no
longer set"*) and a field rule naming another field (*"Could not find field 'W'"*) when it is set; it checks nothing
against the rows already there. Everything below is verified against ACE over OLE DB, on rules DAO set.

**A field rule may leave its column unwritten.** In the rule's And/Or/Not skeleton, a comparison, `Between`, `In`,
`Like` or `Is` that starts a term with no left operand takes the column, and any other term is compared with it for
equality: `>= 0`, `Between 1 And 10`, `In (1, 2, 3)`, `Is Not Null`, `=1 Or =2`, `>= 0 And <= 10`, `Not Between 1 And
3`, `(> 5 Or < 0) And <> 7` read as written with the column in front; `5` is `= 5`, `Not 5` is `<> 5`, `True` is
`= True` (so 1 is refused and -1 passes), `1 + 1` is `= 2`, `'a' Or 'b'` is `= 'a' Or = 'b'`, `IsNumeric([V])` is
`= IsNumeric([V])` (so `'12'` is refused), `[V]` is `[V] = [V]`, and `Null` passes everything. A term naming its
own left operand stands: `[V] >= 0`, `Len([V]) > 2`, `> 0 And [V] < 10`. Spacing is free (`  >  5 `). The text is
stored as set, a field's rule with a trailing NUL character.

**It is evaluated by the expression service**, as a CHECK that reads no table is: `= True` against -1, `'10' > 5`
holds and `'x' > 5` is an error, `Like` takes ANSI-92 wildcards (`Like 'a*'` refuses `'abc'`, `Like 'a%'` takes it).
It sees the row **as the columns store it**: `> 1.5` on a Currency column refuses 1.50001, stored as 1.5. Null, or
any unknown, passes; only False refuses.

**When it is checked.** On `INSERT` every column's rule, a column the statement omits included (its Null meets
`Is Not Null`); on `UPDATE` only the rules of the columns it writes — a `SET V = V` included, a row that broke the
rule before it was set passing while its column is not written — and the table's rule on every row it updates; on
`DELETE` never, though a CHECK is evaluated then. The order is Required, the field rules, the table's rule, then a
foreign key or a duplicate key, then a CHECK. A refused row uses up its AutoNumber, and its long values have been
stored by then ([page-05](page-05-usage-maps.md), *rollback*); one refused row of an `INSERT … SELECT` takes back the
whole statement.

**What it says.** A refusal is the `ValidationText` where the rule has one. Otherwise it is *"One or more values are
prohibited by the validation rule '`rule`' set for '`Table.Column`'. Enter a value that the expression for this field
can accept."* — `'Table'` for a table's rule — the CHECK's message with the rule's text for its name. Under a
cascade it is *"Cannot perform cascading operation:  '`text`'."* (two spaces) with a `ValidationText`, and *"Cannot
perform cascading operation. The value entered is prohibited by the validation rule '`rule`' set for '`target`'."*
without. A rule that cannot be evaluated is *"Error evaluating  CHECK constraint. "*, with no name. A rule naming a
column the table no longer has refuses every row with *"Could not find field '`name`'."*: renaming a column leaves
every rule's text as written, so a rule naming it by its old name stops every write, where one leaving its column
implied follows it.

## The `DefaultValue` text itself

- Stored **verbatim**: its spacing (`Left('abc', 2)`, `UCase( 'x' )`), its quote style (`'hello'` vs `"hello"`),
  and a leading `=` with it.
- The expression service reads past a `=` that is the text's **first character**, and any spaces after it: `=1`,
  `= 1` and `=  1` insert 1, `=' a b '` inserts ` a b `, `=1 + 1` inserts 2, and what follows is read as a default
  without the `=` is (`= Z` inserts `"Z"`, `=Yes` inserts -1). An AutoNumber with `=GenUniqueID()` is a Random
  AutoNumber exactly as one with `GenUniqueID()` is. A `=` anywhere else is an operator with nothing on its left:
  ` =1` (a space first), `==1` and `=` alone fail the insert with "Syntax error (missing operator) in table-level
  validation expression" (all verified).
- An **unquoted single word** is a literal string — `DEFAULT Unknown` inserts `"Unknown"`, `DEFAULT K` inserts `"K"`
  even when `K` is a column — **except** the niladic `Now` and `Rnd` and the constants: `Null` inserts NULL, and `True`,
  `Yes`, `On` and `False`, `No`, `Off` insert -1 and 0 (verified; `TEXT DEFAULT Yes` stores `'-1'`, not `'Yes'`).
- The value is converted to the column's type as any stored value is ([data-types.md](data-types.md)) — a date into
  a `LONG` is its serial, a number into a `DATETIME` the date at that serial — **except that text is cut to the
  column's width** rather than refused: `DEFAULT 'abcdefghijklmnopqrstuvwxyz'` on a `TEXT(20)` stores its first 20
  characters, and `DEFAULT Now()` the first 20 of the date's text, where the same value supplied by an `INSERT` is
  refused (verified, on `TEXT` and `CHAR` alike).
- A `BINARY` or `VARBINARY` default is cut to the column's width the same way (verified):
  - `DEFAULT 1.5` on a `BINARY(4)` or `VARBINARY(4)` stores `31 00 2E 00`;
  - `'abc'` on a `BINARY(4)` stores `61 00 62 00`;
  - `CCur(1)` on a `BINARY(4)` stores `10 27 00 00`.

  A `BIGBINARY` default is stored whole, past its width: `'abcdefghij'` on a `BIGBINARY(10)` stores all 20 bytes, by
  `CREATE TABLE`, `ADD COLUMN` and `ALTER COLUMN … SET DEFAULT` alike, where the same value supplied by an `INSERT`
  or `UPDATE` is refused (verified). The row keeps it, and ACE reads all 20 bytes back: an `UPDATE` of another
  column, an `ALTER COLUMN` of another column, an `ALTER COLUMN` of this one to `BIGBINARY(10)`, `BIGBINARY(20)` or
  `LONGBINARY`, and an `ADD COLUMN` leave the 20 bytes as they are, while `UPDATE … SET V = V`, an `INSERT … SELECT`
  of the value and an `ALTER COLUMN` to `BIGBINARY(15)`, `BINARY(10)` or `VARBINARY(10)` are refused
  ([page-01 §3](page-01-data-and-rows.md)). A `LONGBINARY` default is stored whole too.
- A `DECIMAL` default too wide for the column's precision stores Null, and the insert succeeds (verified):
  - on a `DECIMAL(4,1)`, `1000`, `70000`, `3000000000`, `#1/1/2000#`, `Now()` and `12345.67` store Null;
  - `999.9`, `-999.9`, `1.5` and `'12.5'` are stored, and `999.95` stores `999.9`.

  The same values supplied by an `INSERT` are refused.
- A Yes/No column's default is checked as an Integer (Int16) when it is declared, in `CREATE TABLE`,
  `ADD COLUMN` and `ALTER COLUMN … SET DEFAULT` alike (verified):
  - `32768`, `-32769`, `70000`, `CLng(70000)`, `CDbl(70000)`, `#1/1/2000#` and `Now()` fail the statement with
    "Overflow", and `3000000000` with "Type mismatch";
  - `32767`, `-32768`, `1.5`, `12345.67` and `'5'` are accepted.

  Retyping a column to Yes/No makes no such check: a `LONG` (Int32) 70000 becomes True.
- A GUID column's default is refused when it is declared only for a type the column refuses — a Currency
  (`CCur(1)`), a Double or a Boolean fail the statement with "Type mismatch" — and not for bytes too few
  for a GUID: `DEFAULT 1.5` and `DEFAULT 12345678.1` are declared, in `CREATE TABLE`, `ADD COLUMN` and
  `ALTER COLUMN … SET DEFAULT` alike, and every insert that applies them fails, while `DEFAULT 1.234567`, whose text
  is sixteen bytes, stores that GUID (verified).
- The DAO **255-character** cap on `DefaultValue` is a **DAO-API limit, not an engine/file-format one**: ACE
  accepts and applies a 300-char default expression; LibRed round-trips 300+ char defaults. (A many-operator
  expression separately hits "Expression too complex" — an operator-count limit, unrelated to length.)

## Special defaults

- **`GenUniqueID()`** — Access's random-`Long` generator and the mechanism behind a **"Random" AutoNumber**
  (`New Values = Random`). Not callable in a `SELECT` (ACE: "Undefined function"), but valid as a **`LONG`-only**
  default — every other type is rejected ("Cannot place this validation expression on this field"). A Random
  AutoNumber is therefore an ordinary `Long` (AutoNumber or plain) column carrying `DEFAULT GenUniqueID()`, not a
  distinct field kind. LibRed reads, writes, and evaluates it (random non-zero Int32 per row); see
  [`system-catalog.md`](system-catalog.md).
- **`Now` and `Rnd` (bare)** — both are functions callable without parentheses (`DATETIME DEFAULT Now`,
  `DOUBLE DEFAULT Rnd`, `DEFAULT Rnd*10`), and stored as written. A bare `Rnd` on a `TEXT` column stores the number
  as text, not the word (verified, through `CREATE TABLE`, `ADD COLUMN` and `SET DEFAULT`). ACE's `Rnd` is seeded
  afresh for each session, so the number a row takes differs from one ACE session to the next. `Date` and `Time` are
  **not** callable bare — they are reserved type keywords, so they require parentheses (`Date()`, `Time()`).
- **Date/time defaults** — `Now()` → timestamp, `Date()` → today midnight, `Time()` → current time on the Jet
  epoch (1899-12-30).
- **Conditionals** — `IIf`, `Choose`, `Switch` all work as defaults (and anywhere else an expression is allowed).

## Functions in a default

A default may call any of LibRed's supported scalar functions — the full catalog (with the JES-vs-Access
two-services distinction, the `$`/`B`/`W` variants, and the aggregate set) lives in its own page:
**[functions.md](../functions.md)**. Defaults are the *narrowest* place functions are used; the same evaluator
serves `SELECT` / `WHERE` / `ORDER BY` / `CHECK`.

Default-specific points: `GenUniqueID()` / `GenGUID()` are valid **only** as a default (ACE rejects them in a
`SELECT`); the niladic `Now` and `Rnd` work bare; and Access forbids a handful of categories in a default even though
they are otherwise valid expressions (see the table below).

## LibRed specifics

- **One evaluator.** Defaults, `SELECT` projections, `WHERE`, and `ORDER BY` share `ExpressionEvaluator`. Adding
  a function for defaults makes it available everywhere (and vice-versa). A default is evaluated as a stored
  expression (`ExpressionEvaluator.Stored.RowOnly`), so it compares as a calculated column does, as above.
- **Row scope decides row-awareness.** A query evaluates against a **row scope** (so `IIf(N>10,…)` can read the
  column `N`); a default evaluates against an **empty scope** (so a column reference throws "Column 'A' was not
  found"). Same function, different scope — that is exactly the "row-blind default vs row-aware query" line.
- **Rejection timing.** ACE rejects forbidden defaults (columns, aggregates, bad types) at **CREATE**. LibRed
  refuses at declaration — `CREATE TABLE`, `ADD COLUMN`, `ALTER COLUMN` alike — a default it can evaluate
  there and its column cannot take (`DEFAULT 300` or `DEFAULT 'abc'` on a `BYTE`, `DEFAULT True` on a GUID;
  `StatementExecutor.CheckDefault`); one it cannot evaluate when declared — a column reference, an aggregate, a
  comparison that is a type mismatch (`IIf('5' = 5, 1, 0)`) — it stores, and refuses at **INSERT**, when the
  default is applied. Net behaviour matches (both refuse); for
  those the messages and timing differ.
- **Superset grammar.** LibRed's ANTLR front-end parses compound/nested defaults ACE's DDL parser rejects; ACE
  still reads and applies them from `LvProp`. That includes the leading `=`: LibRed takes it before any default,
  spaced or not (`DEFAULT = 1`), in all four routes, and stores the text as written — every such text is one the
  expression service applies. Applying a default reads past a first-character `=` exactly as the service does
  (`PropertyBlob.DefaultExpression`, also what the scaffolder parses a default's CLR value from).

### Parity of the forbidden categories

| Category | ACE | LibRed |
|---|---|---|
| Column reference | reject | reject ("Column not found") |
| Table / query (subquery) | reject | reject (parse) |
| SQL aggregate (`Sum`/`Count`) | reject | reject |
| Domain aggregate (`DCount`) | reject | reject |
| Unknown / user-defined function | reject | reject ("not supported") |
