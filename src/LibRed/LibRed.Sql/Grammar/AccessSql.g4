// ANTLR4 grammar for the Jet/ACE (Microsoft Access) SQL dialect.
//
// Scope: SELECT with projection/aliases, multi-table FROM with INNER/LEFT/RIGHT/FULL JOIN and
// derived-table subqueries, WHERE, ORDER BY, TOP. The parse tree is lowered into
// LibRed.Sql.Ast by AstBuilder, so the rest of the engine never sees these generated types.
//
// Dialect notes (vs ANSI): '&' string concat; MOD / '\' operators; TOP n (no OFFSET);
// #1/1/2020# date literals; [bracketed] and `backtick` identifiers; Table!Column bang references;
// booleans -1/0.

grammar AccessSql;

@lexer::members {
    // Whether comments are skipped. A statement's text can carry them (EF Core's query tags); a stored expression's
    // cannot, since ACE's have none, and ACE writes a double negation as `--A` (verified).
    public bool Comments { get; set; } = true;

    // Whether the input ahead is any number of dashes and then a number: a digit, or a point and a digit.
    private bool DashesThenNumber()
    {
        int i = 1;
        while (InputStream.LA(i) == '-')
            i++;
        int c = InputStream.LA(i);
        return c is >= '0' and <= '9' || c == '.' && InputStream.LA(i + 1) is >= '0' and <= '9';
    }
}

@parser::members {
    // The precedence the generated parser gives a BETWEEN's upper bound: that of the comparisons, one above BETWEEN.
    private const int BetweenBoundPrecedence = 13;

    // ANTLR parses the middle operand of an alternative at precedence 0 and has no syntax to raise it, which lets a
    // BETWEEN's lower bound swallow the AND that ends it: `x BETWEEN 1 AND 10 AND y = 2` would read as
    // `x BETWEEN (1 AND 10) AND (y = 2)`. The lower bound is the only operand parsed while its BETWEEN has no lower
    // bound yet, so it is given the upper bound's precedence here.
    public override void EnterRecursionRule(ParserRuleContext localctx, int state, int ruleIndex, int precedence) =>
        base.EnterRecursionRule(localctx, state, ruleIndex,
            localctx.Parent is BetweenExprContext { lo: null } ? Math.Max(precedence, BetweenBoundPrecedence) : precedence);
}

// A single statement, optionally terminated by ';' (EF Core emits a trailing semicolon).
statement : parametersClause? (ifThenStatement | createTableStatement | createIndexStatement | createViewStatement | createProcedureStatement | alterTableStatement | dropStatement | insertStatement | updateStatement | deleteStatement | transactionStatement | executeStatement | systemVariableSelect | transformStatement | queryExpression) SEMI? EOF ;

// EF emits Jet's conditional DDL for idempotent migrations: `IF [NOT] EXISTS (<select>) THEN <statement>`.
// A single guarded statement (all EF produces); the condition is an ordinary subquery (e.g. over INFORMATION_SCHEMA).
ifThenStatement : IF not=NOT? EXISTS LPAREN queryExpression RPAREN THEN thenBody ;
thenBody : createTableStatement | createIndexStatement | createViewStatement | createProcedureStatement | alterTableStatement | dropStatement | insertStatement | updateStatement | deleteStatement | executeStatement | queryExpression ;

// EXECUTE|EXEC procedure [arg [, arg …]] — invoke a stored procedure/query by name with positional
// argument values (Access syntax has no parentheses). The args bind to the procedure's declared parameters.
executeStatement : (EXECUTE | EXEC) name=identifier (expression (COMMA expression)*)? ;

// UPDATE table SET col = expr, … [WHERE criteria]. The WHERE criteria is an ordinary expression, the same
// as a SELECT's; each SET value expression may reference the row's current column values.
// UPDATE tableexpression SET col=expr, … [WHERE …]. The tableexpression is a table SOURCE (Access allows a
// join here) or, as in a FROM clause, a comma list of them (verified vs ACE: UPDATE a, b SET … is accepted), and a
// SET target may be table-qualified (col or alias.col) to touch a specific joined table.
updateStatement : UPDATE tableSource (COMMA tableSource)* SET assignment (COMMA assignment)* whereClause? ownerAccessOption? ;
assignment : target=columnRef EQ expression ;

// DELETE [table.* | *] FROM tableexpression [WHERE …]. For a join, the `table.*` target selects which
// table's rows to delete; a bare `*` (or no target) is only valid for a single table — a join without a
// `table.*` target is ambiguous and rejected at execution (matching Access, which asks you to specify it).
// As in a FROM clause, the tableexpression may be a comma list of sources (verified vs ACE). The target may also list
// columns, as the Access designer writes it — see deleteItem.
deleteStatement : DELETE (STAR | deleteItem (COMMA deleteItem)*)? FROM tableSource (COMMA tableSource)* whereClause? ownerAccessOption? ;

// A FROM-less SELECT of system variables only — ACE allows `SELECT @@IDENTITY` / `SELECT @@ROWCOUNT`
// (and a comma list of them) with no FROM clause. Listed before queryExpression so it is preferred; a
// regular SELECT still requires a FROM (its selectList can also contain @@vars, e.g. `SELECT @@IDENTITY
// FROM t`). Since the projection must be all SYSVAR tokens, this can't shadow an ordinary SELECT.
systemVariableSelect : SELECT sysVarItem (COMMA sysVarItem)* ;
sysVarItem : SYSVAR (AS? alias=identifier)? ;

// A leading PARAMETERS clause (Access) declares the query's parameters up front. Used when reading a
// stored parameterized query back: references to a declared name in the body bind as parameters, not
// columns.  PARAMETERS p1 datatype, p2 datatype ;
parametersClause : PARAMETERS procParam (COMMA procParam)* SEMI ;

// ---- DDL / DML ----

// A table constraint may sit anywhere among the columns, as in ACE; the AST builder checks it names only columns
// declared before it.
createTableStatement
    : CREATE temp=TEMPORARY? TABLE table=identifier
      LPAREN (columnDefinition | tableConstraint) (COMMA (columnDefinition | tableConstraint))* RPAREN
    ;

// CREATE VIEW view [(field1, …)] AS selectstatement. The body is a single SELECT: the grammar takes a UNION here,
// and the AST builder refuses it, as ACE does ("Unions not allowed in a subquery.").
createViewStatement
    : CREATE VIEW name=identifier
      (LPAREN columns+=identifier (COMMA columns+=identifier)* RPAREN)?
      AS query=queryExpression
    ;

// CREATE PROCEDURE name [param datatype, …] AS <select> — a parameterized stored query (no parens
// around the params, per the Access DDL). Stored like a view plus MSysQueries parameter rows.
createProcedureStatement
    : CREATE PROCEDURE name=identifier
      procParamList?
      AS body=procedureBody
    ;
// The parameter list is optional, and Access accepts it either bare or wrapped in parentheses.
procParamList
    : LPAREN procParam (COMMA procParam)* RPAREN
    | procParam (COMMA procParam)*
    ;
// A parameter name is an identifier or an @-prefixed parameter token (e.g. @Beginning_Date), or a chain naming a form
// control — `PARAMETERS [Forms]![frmSelector]![txtTo] DateTime`, the commonest thing an Access query declares.
procParam : pname=procParamName dataType ;
procParamName : columnRef | PARAM ;

// ALTER TABLE table { ADD [COLUMN] field type … | ADD CONSTRAINT … | ALTER COLUMN field type | DROP … }
// (Access allows exactly one action per statement.) The CONSTRAINT clause reuses CREATE TABLE's
// tableConstraint (PK / FK / UNIQUE / CHECK — the "multifieldindex"). COLUMN is optional on ADD (EF omits it).
alterTableStatement
    : ALTER TABLE table=identifier alterTableAction
    ;
alterTableAction
    : ADD COLUMN? columnDefinition               # AddColumnAction
    | ADD tableConstraint                        # AddConstraintAction
    | ALTER COLUMN? field=identifier dataType columnConstraint*  # AlterColumnAction
    | ALTER COLUMN? field=identifier SET DEFAULT defaultValue     # AlterColumnSetDefaultAction
    | ALTER COLUMN? field=identifier DROP DEFAULT                 # AlterColumnDropDefaultAction
    | DROP COLUMN field=identifier               # DropColumnAction
    | DROP CONSTRAINT cname=identifier           # DropConstraintAction
    // Renames. Jet/ACE has no rename syntax at all (Access does them through DAO/ADOX), so these are the
    // provider's own DDL — kept as one ALTER TABLE family so the table is always the statement's subject.
    | RENAME TO newName=identifier                                  # RenameTableAction
    | RENAME COLUMN field=identifier TO newName=identifier          # RenameColumnAction
    | RENAME INDEX index=identifier TO newName=identifier           # RenameIndexAction
    ;

// A procedure body is any statement Access allows. We store the ones we can decompose into the MSysQueries
// rows Access writes for them — a SELECT (a plain view, a UNION, or a make-table when it has an INTO), a
// crosstab, an INSERT from either VALUES or a SELECT, an UPDATE, a DELETE, and CREATE TABLE (stored verbatim).
// ACE's CREATE VIEW takes no crosstab ("expected token: SELECT", verified), which is why only this rule has one.
procedureBody : queryExpression | insertStatement | updateStatement | deleteStatement | createTableStatement | transformStatement ;

// CREATE [UNIQUE] INDEX name ON table (field [ASC|DESC], …) [WITH {PRIMARY|DISALLOW NULL|IGNORE NULL}]
createIndexStatement
    : CREATE unique=UNIQUE? INDEX name=identifier ON table=identifier
      LPAREN indexColumn (COMMA indexColumn)* RPAREN
      (WITH withOption)?
    ;

// DROP { TABLE table | INDEX index ON table | PROCEDURE procedure | VIEW view } — deletes an object
// (Access "DROP statement"). One target per statement; DROP INDEX names the table the index is on.
dropStatement
    : DROP TABLE table=identifier                       # DropTableStatement
    | DROP INDEX index=identifier ON table=identifier   # DropIndexStatement
    | DROP PROCEDURE proc=identifier                    # DropProcedureStatement
    | DROP VIEW view=identifier                         # DropViewStatement
    ;

indexColumn : col=identifier dir=(ASC | DESC)? ;

withOption
    : PRIMARY        # WithPrimary
    | DISALLOW NULL  # WithDisallowNull
    | IGNORE NULL    # WithIgnoreNull
    ;

columnDefinition : name=identifier dataType calculatedClause? columnConstraint* ;

// A calculated column. This is a LibRed EXTENSION: Access SQL has no syntax for one at all, and ACE can
// only create them through DAO's object model, so nothing here will run against ACE. Shaped after SQL
// Server's computed column, with one difference — the data type is REQUIRED rather than inferred, because
// the declared type is what decides how the cached result is encoded on disk (page-02e-calculated-columns).
// The parentheses are REQUIRED, unlike SQL Server's computed column. The expression is not parsed by this
// grammar — it is captured as raw text and handed to CalculatedExpression, a separate parser for the Access
// expression service — so an explicit delimiter is what makes "where the expression ends" unambiguous to
// both. Without it, `AS x + y NOT NULL` has the expression rule and columnConstraint* competing for NOT.
calculatedClause : AS LPAREN expression RPAREN ;

// A second word handles two-word ANSI aliases like CHARACTER VARYING / BIT VARYING.
// Up to three words to cover multi-word SQL type names: "char varying", "national character varying", etc.
// IDENTITY is reserved, as ACE reserves it, so it is named here as a type of its own: `Id IDENTITY(5, 2)`. After a
// type it is a column constraint instead (see IdentityConstraint).
dataType : (typeName=identifier | identityType=IDENTITY) extra=identifier? extra2=identifier? (LPAREN size=signedInteger (COMMA scale=signedInteger)? RPAREN)? ;

// A possibly-negative integer — needed for a descending COUNTER(seed, increment) whose increment is negative.
signedInteger : MINUS? INTEGER_LITERAL ;

// Single-field constraints (after the column's data type). A CONSTRAINT name may prefix any of them.
// PRIMARY KEY and UNIQUE take an optional CLUSTERED or NONCLUSTERED, in a column or table constraint alike, as
// ACE's CONSTRAINT clause does. ACE stores nothing for either word — the file is byte-identical without it and
// DAO reports Clustered = False — so it is parsed and dropped. ACE rejects it anywhere else: after FOREIGN KEY,
// between PRIMARY and KEY, on a bare column, or in CREATE INDEX.
columnConstraint
    : NOT NULL                                       # NotNullConstraint
    | NULL                                           # NullableConstraint
    | DEFAULT defaultValue                           # DefaultConstraint
    | WITH (COMPRESSION | COMP)                       # CompressionConstraint
    | (CONSTRAINT cname=identifier)? PRIMARY KEY clusteredOption?   # PrimaryKeyConstraint
    | (CONSTRAINT cname=identifier)? UNIQUE clusteredOption?        # UniqueColumnConstraint
    | (CONSTRAINT cname=identifier)? REFERENCES refTable=identifier
        (LPAREN refColumns+=identifier (COMMA refColumns+=identifier)* RPAREN)?
        foreignKeyAction*                            # ColumnReferencesConstraint
    // IDENTITY [(seed [, increment])] — ACE's AutoNumber attribute. It may follow only the type, NULL/NOT NULL or
    // another IDENTITY, which the AST builder checks; it makes a Long column an AutoNumber and is ignored on any
    // other type, both as ACE does.
    | IDENTITY (LPAREN seed=signedInteger (COMMA increment=signedInteger)? RPAREN)?  # IdentityConstraint
    ;

// A DEFAULT may start with =, as ACE's does: `DEFAULT =1`. It is stored with the = and read past when applied.
defaultValue : EQ? expression ;

// EF Core emits named table constraints: CONSTRAINT `PK_x` PRIMARY KEY (`col`, ...) and
// CONSTRAINT `FK_x` FOREIGN KEY (`col`, ...) REFERENCES `Parent` (`col`, ...) ON DELETE CASCADE.
tableConstraint
    : (CONSTRAINT name=identifier)? PRIMARY KEY clusteredOption?
        LPAREN columns+=identifier (COMMA columns+=identifier)* RPAREN                        # PrimaryKeyTableConstraint
    | (CONSTRAINT name=identifier)? UNIQUE clusteredOption?
        LPAREN columns+=identifier (COMMA columns+=identifier)* RPAREN                        # UniqueTableConstraint
    | (CONSTRAINT name=identifier)? FOREIGN KEY (noIndex=NO INDEX)?
        LPAREN columns+=identifier (COMMA columns+=identifier)* RPAREN
        REFERENCES refTable=identifier
        (LPAREN refColumns+=identifier (COMMA refColumns+=identifier)* RPAREN)?
        foreignKeyAction*                                                                      # ForeignKeyTableConstraint
    | (CONSTRAINT name=identifier)? CHECK LPAREN checkBody RPAREN                               # CheckTableConstraint
    ;

// A CHECK expression is parsed as balanced-paren token soup and kept as its original text, which is stored, and
// parsed properly when the statement runs. There is no column-level CHECK: ACE refuses one as a syntax error in
// the field definition (verified).
checkBody : ( ~(LPAREN | RPAREN) | LPAREN checkBody RPAREN )* ;

// ON UPDATE / ON DELETE may appear in either order (Access documents UPDATE-then-DELETE; EF Core
// emits only ON DELETE), so they are parsed as an unordered list.
foreignKeyAction
    : ON UPDATE referentialAction   # OnUpdateAction
    | ON DELETE referentialAction   # OnDeleteAction
    ;

// Referential actions (ON DELETE / ON UPDATE). Jet's DAO model records only enforce / cascade
// update / cascade delete; NO ACTION / RESTRICT map to "enforced, no cascade".
referentialAction
    : CASCADE       # CascadeAction
    | NO ACTION     # NoActionAction
    | RESTRICT      # RestrictAction
    | SET NULL      # SetNullAction
    | SET DEFAULT   # SetDefaultAction
    ;

// Access's two append-query forms:
//   single-record    INSERT INTO target [(field, …)] [IN externaldatabase] VALUES (value, …)
//   multiple-record  INSERT INTO target [(field, …)] [IN externaldatabase] SELECT [source.]field, … FROM tableexpression
// plus `INSERT INTO t DEFAULT VALUES` — EF Core emits that for an all-store-generated/all-default row, and
// it inserts one row taking every column's default / AutoNumber.
//
// The IN puts the target in another Access file, and only the target: the SELECT's FROM reads this one unless it has
// an IN of its own (verified vs ACE, which refuses the IN before the field list).
//
// The multiple-record source is a queryExpression rather than a bare selectStatement, so a UNION can feed an
// append — the shape EF emits from a Concat — which is a superset of what Access documents.
//
// The single-record form has no alternative of its own: `VALUES (…)` is already a query term (the table value
// constructor, ValuesTerm), so the builder reads a source that is a lone ValuesTerm as the VALUES list. Spelling
// it out here as well gave every `INSERT … VALUES` two derivations, and the parser settled the ambiguity by
// full-context prediction on every single statement — the most expensive thing it does, and most of an insert's
// cost.
insertStatement
    : INSERT INTO table=identifier
      ( (LPAREN columns+=identifier (COMMA columns+=identifier)* RPAREN)? targetDatabase=externalDatabase? source=queryExpression
      | DEFAULT VALUES )
    ;

// One parenthesised row of a table value constructor. Access documents only a single row after VALUES, but
// the standard's constructor takes a comma-separated list of them and EF Core batches inserts that way, so
// LibRed accepts the list — a superset of Access, like the UNION source above. Every row must supply the same
// number of values as there are target columns, which the executor checks per row. SQL Server caps an
// INSERT ... VALUES at 1,000 rows; nothing here needs that limit, so none is imposed.
rowValues : LPAREN rowValue (COMMA rowValue)* RPAREN ;

// A row value is DEFAULT, NULL, or any expression. NULL needs no alternative of its own — it is already a
// literal. DEFAULT takes the column's declared default (or NULL when it has none), and the standard permits
// it only inside an INSERT. The grammar admits it wherever a table value constructor appears; the builder
// refuses it in any constructor that is not an INSERT's VALUES list.
rowValue : DEFAULT | expression ;

// Set operations over SELECTs (left-associative). UNION dedupes; UNION ALL keeps
// duplicates; INTERSECT/EXCEPT dedupe. (Access has no INTERSECT/EXCEPT — LibRed owns the dialect.)
// ORDER BY and OFFSET/FETCH attach HERE, to the query expression, and nowhere else: they order the result of
// the whole expression, so `A UNION B ORDER BY x` orders the union rather than its last operand (verified
// against ACE, which does the same). An operand that needs an ordering of its own must be parenthesised, which
// is what gives `(SELECT TOP 5 … ORDER BY x) UNION …` its meaning — the ordering is what makes that TOP
// deterministic. This is the standard's own structure: <query expression> carries the ordering, <query term>
// does not.
// A ';' may end an operand before its set operator: ACE runs `A; UNION ALL B`, and a UNION stored in Access often
// keeps one there, verbatim in its first segment (verified).
queryExpression : queryTerm (SEMI? setOperator queryTerm)* orderByClause? offsetFetchClause? ownerAccessOption? ;

// WITH OWNERACCESS OPTION: run the query with its owner's permissions. LibRed has no users to act for, so it
// changes nothing when a query runs; a stored query keeps it (QueryOptions.OwnerAccess). ACE takes it
// at the end of every SELECT — the first of a UNION's and a subquery's too — after a query's ORDER BY but not
// before it, and at the end of an INSERT, UPDATE or DELETE (verified).
ownerAccessOption : WITH OWNERACCESS OPTION ;
// A set-operation operand is an order-less SELECT or a parenthesised query expression (so `A UNION ALL (B UNION
// C)` groups the right side as one term — EF emits this from Concat/Union nesting).
queryTerm
    : querySpecification              # SelectTerm
    | LPAREN queryExpression RPAREN    # ParenTerm
    // A table value constructor standing in for a query — the standard's other use for it, beside the
    // INSERT clause. EF Core emits it for an inline collection, e.g.
    //   SELECT MAX(`v`.`Value`) FROM (SELECT CLNG(30) AS `Value` UNION ALL VALUES (`p`.`Int`)) AS `v`
    // where the row values may reference outer columns, so this is evaluated per outer row. Column names come
    // from the leading query of the set operation, per SQL, which is why no column alias list is needed here.
    | VALUES rowValues (COMMA rowValues)*  # ValuesTerm
    // TABLE t: every column of t, as SELECT * FROM t. ACE takes it alone and as a UNION's operand, and stores a
    // UNION's verbatim (verified), so a stored query read back can hold it.
    | TABLE table=identifier               # TableTerm
    ;
setOperator : UNION ALL? | INTERSECT | EXCEPT ;

// The FROM clause is optional: ACE accepts a bare `SELECT 2` (verified) — a FROM-less SELECT yields one row.
//
// INTO makes it a MAKE-TABLE query: the rows go into a new table rather than back to the caller.
//   SELECT field1[, field2[, …]] INTO newtable [IN externaldatabase] FROM source
// and the IN puts that table in another Access file (see externalDatabase).
// The standard's <query specification>, and named for it: SELECT … FROM … WHERE … GROUP BY … HAVING, with no
// ORDER BY or OFFSET/FETCH — see queryExpression, the only place those may appear. Splitting the ordering out
// of the operand rule is what every serious SQL grammar does (Trino's querySpecification/queryNoWith, SQLite's
// select_core, PostgreSQL's simple_select), because an operand rule that ends in an optional ORDER BY swallows
// the enclosing expression's greedily. TOP stays, because a leading TOP genuinely belongs to its own operand:
// `SELECT TOP 5 … UNION SELECT TOP 5 …` takes five rows from each side.
querySpecification
    : SELECT predicate=selectPredicate? topClause? selectList (INTO into=identifier intoDatabase=externalDatabase?)? fromClause? whereClause? groupByClause? havingClause?
      ownerAccessOption?
    ;

// The optional row predicate. ALL is the default (return every row); DISTINCT dedupes on the output
// columns; DISTINCTROW dedupes on the underlying rows of the tables that contribute output columns
// (Access-specific — a no-op unless output is drawn from a strict subset of the joined tables).
selectPredicate : ALL | DISTINCT | DISTINCTROW ;

groupByClause : GROUP BY expression (COMMA expression)* ;
havingClause : HAVING expression ;

// Access allows only a literal after TOP, but LibRed also accepts a parameter (or a +/- expression of
// literals/parameters) — EFCore.Jet normally inlines the value, and we can evaluate it directly instead.
// Restricted to additive operands (no bare '*') so it can't swallow a following SELECT star ('TOP n *').
// A trailing PERCENT returns that percentage of rows (ceil) instead of a fixed count. WITH TIES (SQL Server's) also
// returns every further row whose ORDER BY keys equal the last one's — ACE's own TOP always does, where LibRed's plain
// TOP returns exactly n.
topClause : TOP topOperand ((PLUS | MINUS) topOperand)* percent=PERCENT? (WITH ties=TIES)? ;
topOperand : INTEGER_LITERAL | PARAM | LPAREN expression RPAREN ;

// ANSI SQL:2008 paging, which EF Core's base QuerySqlGenerator.GenerateLimitOffset emits whenever the
// provider does not rewrite Skip/Take into something dialect-specific. Three shapes:
//   Skip(n)          OFFSET n ROWS
//   Skip(n).Take(m)  OFFSET n ROWS FETCH NEXT m ROWS ONLY
//   Take(m)          FETCH FIRST m ROWS ONLY
// FIRST and NEXT are interchangeable in the standard, as are ROW and ROWS, so both spellings are accepted
// either side.
//
// The counts are full expressions, unlike topClause's — and deliberately NOT the same rule. TOP's operand has
// to stay restricted because TOP sits immediately before the select list, where an unrestricted expression
// would swallow the star of `SELECT TOP 5 * FROM t`. Here the operand is closed by the ROW/ROWS keyword that
// must follow it, so there is nothing to swallow. That matters because EF emits a correlated COLUMN for
// `ElementAt(<column>)` — `OFFSET `s`.`Id` ROWS` — which no literal-or-parameter rule can express.
//
// Deliberately wider than what is written down, so don't narrow it back to the documentation. The standard's
// <offset row count> is a <simple value specification> (literal, parameter, variable), and SQL Server documents
// offset_row_count_expression as a variable, parameter or constant scalar subquery — a correlated column is
// none of those. But SQL Server *accepts* one: EF Core's own SQL Server baseline for
// `Where_subquery_with_ElementAt_using_column_as_index` carries `OFFSET [s].[Id] ROWS`, and that baseline only
// exists because the test passed against a real server. So this matches the engine's behaviour; it is the
// documentation that is incomplete.
//
// The standard's WITH TIES may stand in for ONLY, with TOP … WITH TIES's meaning.
offsetFetchClause
    : OFFSET offset=expression rowKeyword (FETCH (NEXT | FIRST) limit=expression rowKeyword (ONLY | WITH ties=TIES))?
    | FETCH (FIRST | NEXT) limit=expression rowKeyword (ONLY | WITH ties=TIES)
    ;
rowKeyword : ROW | ROWS ;

// A bare * may sit among other items, as ACE takes it (verified): `SELECT *, X`, `SELECT X, *`, `SELECT *, *`. It means
// every column the other items do not already return, after them, whatever its place in the list.
selectList : selectItem (COMMA selectItem)* ;

selectItem
    : STAR                                 # StarSelectItem
    | qualifier=identifier DOT STAR        # QualifiedStarSelectItem
    | expression (AS? alias=identifier)?   # ExpressionSelectItem
    ;

// An IN externaldatabase ends the whole table expression, after any alias and before WHERE, once per FROM, and
// every table of the FROM is read from that file (verified vs ACE: `FROM a IN 'x', b` is a syntax error, and
// `FROM a, b IN 'x'` reads both from x).
fromClause : FROM tableSource (COMMA tableSource)* externalDatabase? ;

// A table source and its explicit JOINs; comma between sources is an implicit cross join.
tableSource : tablePrimary joinClause* ;

tablePrimary
    : table=identifier (AS? alias=identifier)?                  # NamedTablePrimary
    | LPAREN queryExpression RPAREN (AS? alias=identifier derivedColumns?)?   # SubqueryPrimary
    | LPAREN tableSource RPAREN                                 # ParenJoinPrimary
    ;

// An ON condition is required for the conditional join types and forbidden for CROSS JOIN, which pairs every
// row with every row and so has nothing to condition on. Access has no CROSS JOIN keyword — a cartesian
// product is written there as comma-separated sources in the FROM clause, which `fromClause` still accepts
// and which builds the identical tree. EF Core's base generator emits the explicit form, so LibRed takes
// both spellings for the same thing.
//
// CROSS/OUTER APPLY are lateral joins and a LibRed extension - ACE has neither. The right side is evaluated
// once per left row with that row's columns in scope, so it may correlate to the left, which an ordinary
// join's right side may not. CROSS APPLY drops a left row whose right side came back empty; OUTER APPLY
// keeps it, null-padded, the way a LEFT JOIN does. Neither takes an ON: the correlation inside the right
// side is the condition. The position here follows T-SQL, which lists
// `left_table_source { CROSS | OUTER } APPLY right_table_source` as a <joined_table> alternative next to the
// conditional joins and CROSS JOIN.
joinClause
    : joinType JOIN tablePrimary ON expression   # ConditionalJoin
    | CROSS JOIN tablePrimary                    # CrossJoin
    | CROSS APPLY tablePrimary                   # CrossApply
    | OUTER APPLY tablePrimary                   # OuterApply
    ;

// FULL [OUTER] JOIN is a LibRed extension: ACE has no full outer join at all, and no way to express one
// (its query designer offers only the three above). FULL is therefore a keyword here that is not reserved in
// Access, so a column actually named "Full" has to be bracketed or backticked - the same tax LEFT, RIGHT,
// ORDER and every other keyword already charge.
joinType
    : INNER?            # InnerJoin
    | LEFT OUTER?       # LeftJoin
    | RIGHT OUTER?      # RightJoin
    | FULL OUTER?       # FullJoin
    ;

whereClause : WHERE expression ;

orderByClause : ORDER BY orderByItem (COMMA orderByItem)* ;
orderByItem : expression (dir=(ASC | DESC))? ;

expression
    : left=expression CARET right=expression                                 # PowExpr
    // Negation binds looser than '^' and tighter than '*' (VBA operator precedence), except that a minus written
    // against a number is part of that number (see AstBuilder.SignedNumber). A unary plus sits with it and leaves its
    // operand as it is, text included (verified vs ACE: +'abc' is 'abc').
    | op=(MINUS | PLUS) expression                                          # NegateExpr
    // '*' '/', then '\', then MOD, each its own level (VBA operator precedence; verified vs ACE: 7 \ 2 * 3 is 1,
    // 5 MOD 3 * 2 is 5, 10 MOD 4 \ 2 is 0).
    | left=expression op=(STAR | SLASH) right=expression                     # MulDivExpr
    | left=expression op=BACKSLASH right=expression                           # IntDivExpr
    | left=expression op=MOD right=expression                                 # ModExpr
    | left=expression op=(PLUS | MINUS) right=expression                     # AddSubExpr
    // '&' binds looser than '+'/'-' and tighter than the comparisons (VBA operator precedence; verified vs
    // ACE: 1 & 2 + 3 is '15').
    | left=expression op=AMP right=expression                                 # ConcatExpr
    | left=expression op=(EQ | NEQ | LT | LTE | GT | GTE) right=expression   # ComparisonExpr
    // A comparison with each row of a one-column subquery: true for ANY (or SOME) when one comparison is, for ALL
    // when every one is (verified vs ACE). ACE takes no value list here and no second pair of parentheses.
    | left=expression op=(EQ | NEQ | LT | LTE | GT | GTE) quantifier=(ANY | SOME | ALL) LPAREN sub=queryExpression RPAREN # QuantifiedComparisonExpr
    // The lower bound is parsed at the upper bound's precedence (see EnterRecursionRule above), so the AND between
    // them is never taken into it.
    | val=expression not=NOT? BETWEEN lo=expression AND hi=expression        # BetweenExpr
    | left=expression not=NOT? LIKE right=expression                        # LikeExpr
    | val=expression not=NOT? IN LPAREN sub=queryExpression RPAREN                            # InSubqueryExpr
    | val=expression not=NOT? IN LPAREN items+=expression (COMMA items+=expression)* RPAREN  # InExpr
    | operand=expression IS not=NOT? NULL                                   # IsNullExpr
    // Standard SQL beyond ACE, which rejects both ('Invalid use of IS operator', 'Syntax error').
    | operand=expression IS not=NOT? truth=(TRUE | FALSE)                   # IsTruthExpr
    | left=expression IS not=NOT? DISTINCT FROM right=expression            # IsDistinctFromExpr
    // NOT binds looser than the comparisons and tighter than AND (VBA operator precedence; verified vs ACE:
    // NOT 1 = 2 is True). BNOT sits with it, and each bitwise operator with its logical one, left to right
    // (verified vs ACE: BNOT 1 + 1 is -3, NOT 0 BAND 1 is 1, 2 AND 1 BAND 3 is 3, 0 OR 0 BOR 4 is 4).
    | op=(NOT | BNOT) expression                                            # NotExpr
    | left=expression op=(AND | BAND) right=expression                      # AndExpr
    | left=expression op=(OR | BOR) right=expression                        # OrExpr
    // XOR, then EQV, then IMP, each looser than the one before (VBA operator precedence; verified vs ACE:
    // TRUE XOR TRUE OR TRUE is False, FALSE IMP FALSE EQV FALSE is True).
    | left=expression op=(XOR | BXOR) right=expression                      # XorExpr
    | left=expression op=EQV right=expression                               # EqvExpr
    | left=expression op=IMP right=expression                               # ImpExpr
    | primary                                                               # PrimaryExpr
    ;

primary
    : literal                          # LiteralPrimary
    | caseExpression                   # CasePrimary
    | functionCall                     # FunctionCallPrimary
    | columnRef                        # ColumnPrimary
    | PARAM                            # ParamPrimary
    | SYSVAR                           # SystemVariablePrimary
    // A subquery holds a full queryExpression, not just a SELECT: the standard reaches these three positions
    // through the same <query expression> nonterminal a derived table uses, so a set operation is legal in all
    // of them — `x IN (SELECT … UNION ALL SELECT …)`. EF Core emits exactly that once the generator elides the
    // wrapping select it would otherwise put around the union.
    | EXISTS LPAREN queryExpression RPAREN # ExistsPrimary
    | LPAREN queryExpression RPAREN    # ScalarSubqueryPrimary
    | LPAREN expression RPAREN         # ParenPrimary
    ;

// Standard SQL CASE, in both ANSI forms. Access/ACE has neither — it only has the IIF() function, which is
// why the Jet SQL generator rewrites a CASE into nested IIFs and LibRed's extended mode does not.
//   searched: CASE WHEN cond THEN result [WHEN …] [ELSE result] END
//   simple:   CASE operand WHEN value THEN result [WHEN …] [ELSE result] END
// EF Core emits both; its CaseExpression carries an optional Operand that selects between the two. The
// simple form compares operand = value, so it is sugar for the searched one and is folded into it here
// rather than kept as a separate node.
caseExpression
    : CASE operand=expression? caseWhen+ (ELSE elseResult=expression)? END
    ;
caseWhen : WHEN condition=expression THEN result=expression ;

// An optional DISTINCT before the argument applies to aggregates (COUNT/SUM/AVG/…): the aggregate operates
// on the distinct set of the argument's VALUES (COUNT(DISTINCT col)), not on distinct rows — see DISTINCTROW.
// The OVER clause hangs off the call itself rather than off a list of window-function names. That is what makes
// a new window function cost NO grammar at all: ROW_NUMBER, RANK, NTILE and friends already lex as IDENTIFIER
// and reach here through `functionName`, and `SUM(x) OVER (…)` — an aggregate over a window — parses for free
// as the same shape. Access has no window functions; this is a LibRed extension for extended mode.
// WITHIN GROUP gives an ordered-set aggregate (PERCENTILE_CONT, PERCENTILE_DISC, LISTAGG) its ordering, and FILTER
// an aggregate the rows it takes in. FROM FIRST/LAST and RESPECT/IGNORE NULLS sit between the call and OVER, where
// the standard puts them, and only with an OVER: a lone `FROM Last` after a call is the FROM clause naming a table
// called Last, which the lookahead to OVER tells apart.
functionCall
    : name=functionName LPAREN (star=STAR | (distinct=DISTINCT? expression (COMMA expression)*))? RPAREN
      withinGroup? filterClause?
      (nthRowFrom? nullTreatment? OVER windowSpecification)?
    ;
// A function name is an identifier, or the LEFT/RIGHT/ASC keywords used as the Left()/Right()/Asc() functions —
// unambiguous with LEFT/RIGHT JOIN and ORDER BY ... ASC because a function call is always followed by '(' and
// never appears in the FROM/ORDER BY clause.
// Keywords that are also function names have to be readmitted here or the lexer's keyword token wins and the
// call stops parsing: Left/Right/Asc, and FIRST — which `offsetFetchClause` needs as a keyword for
// `FETCH FIRST`, but which is also the Access aggregate First(). (LAST is not listed because it is a non-reserved
// keyword, which `identifier` already admits.)
// PARTITION is readmitted for the same reason: `PARTITION BY` makes it a keyword, but Access has a real VBA
// Partition(number, start, stop, interval) function that LibRed implements and tests. A function call is always
// followed by '(' and `PARTITION BY` never is, so the two never collide.
functionName : identifier | LEFT | RIGHT | ASC | FIRST | PARTITION ;

// A name, or a chain of them joined by '.' or Access's bang '!'. Two parts are table and column whichever joins them
// (verified vs ACE: Customers!CustomerID reads as Customers.CustomerID in every clause). A longer chain names nothing
// a query can reach — a form control such as Forms!frmMenu!cmbGroup, or [Forms]![f]![sub].[Form]![ctl] — and is
// only ever a parameter the query declares. ACE refuses whitespace either side of a bang, which the builder checks.
// After a separator any word names a column, reserved or not (verified vs ACE: t.Key, t.Select, t.From, t.And and
// t.Mod all read the column; only Union and When are refused there, and after a bang the operator words as well,
// which LibRed accepts all the same).
columnRef : first=identifier (separators+=(DOT | BANG) rest+=memberName)* ;
memberName : identifier | reservedKeyword ;

identifier : IDENTIFIER | BRACKET_ID | BACKTICK_ID | nonReservedKeyword ;

literal
    : INTEGER_LITERAL   # IntLiteral
    | NUMBER_LITERAL    # NumberLiteral
    | HEX_LITERAL       # HexLiteral
    | STRING_LITERAL    # StringLiteral
    | DATE_LITERAL      # DateLiteral
    | GUID_LITERAL      # GuidLiteral
    // Yes and On are True, No and Off False, all four even where a column has that name — only a qualified
    // reference reaches the column (verified vs ACE).
    | (TRUE | YES | ON) # TrueLiteral
    | (FALSE | NO | OFF) # FalseLiteral
    | NULL              # NullLiteral
    ;

// Transaction control (engine-native BEGIN/COMMIT/ROLLBACK, with the optional TRANSACTION/WORK keyword).
// These manage the transaction rather than run inside one, so the engine routes them straight to the
// transaction controller (exempt from the implicit per-statement wrap).
transactionStatement
    : BEGIN (TRANSACTION | WORK)?     # BeginTransactionStatement
    | COMMIT (TRANSACTION | WORK)?    # CommitTransactionStatement
    | ROLLBACK (TRANSACTION | WORK)?  # RollbackTransactionStatement
    ;

// A standalone expression read from catalog metadata (DEFAULT/CHECK/validation text). Requiring
// EOF prevents a valid prefix from silently weakening the stored expression's intended meaning.
// Kept after the existing parser rules so adding it does not renumber their generated rule ids.
standaloneExpression : expression EOF ;

// A window function's OVER (…). Both parts are optional here even though EF Core always emits both and the
// standard's defaults differ (no PARTITION BY = one partition over the whole input; no ORDER BY = every row a
// peer), because rejecting them in the grammar would report a parse error where a semantic one is clearer.
// Kept after the existing parser rules so adding it does not renumber their ids.
windowSpecification
    : LPAREN (PARTITION BY partition+=expression (COMMA partition+=expression)*)? orderByClause? windowFrame? RPAREN
    ;

// CLUSTERED / NONCLUSTERED after PRIMARY KEY or UNIQUE — accepted and ignored (see columnConstraint). Kept after
// the existing parser rules so adding it does not renumber their ids.
clusteredOption : CLUSTERED | NONCLUSTERED ;

// A window frame, as the standard has it: the rows of the partition a frame-reading function (an aggregate,
// FIRST_VALUE, …) sees from the current row. A lone bound is the frame's start, ending at the current row.
//   ROWS | RANGE | GROUPS   [BETWEEN start AND end | start]   [EXCLUDE CURRENT ROW | GROUP | TIES | NO OTHERS]
// UNBOUNDED is listed before the offset form so `UNBOUNDED PRECEDING` is the bound, not a column named Unbounded
// (ANTLR settles an ambiguity on the lower alternative); bracket such a column to use it as an offset.
windowFrame
    : unit=(ROWS | RANGE | GROUPS) (BETWEEN start=frameBound AND end=frameBound | start=frameBound)
      (EXCLUDE exclusion=frameExclusion)?
    ;
frameBound
    : UNBOUNDED direction=(PRECEDING | FOLLOWING)
    | CURRENT ROW
    | offset=expression direction=(PRECEDING | FOLLOWING)
    ;
frameExclusion : CURRENT ROW | GROUP | TIES | NO OTHERS ;

// The window clauses' words are keywords only there: each is also admitted as an identifier, so a column named
// Range or Current keeps working unbracketed, as it does in ACE, which reserves none of them.
nonReservedKeyword
    : RANGE | GROUPS | UNBOUNDED | PRECEDING | FOLLOWING | CURRENT | EXCLUDE | TIES | OTHERS
    | WITHIN | LAST | RESPECT | NULLS | FILTER
    | YES | OFF
    | OWNERACCESS | OPTION
    ;

// Every other keyword, which a name may be only after a separator — see columnRef.
reservedKeyword
    : SELECT | FROM | WHERE | TOP | AS | AND | OR | NOT | XOR | EQV | IMP | BAND | BOR | BXOR | BNOT | LIKE | MOD
    | INNER | LEFT | RIGHT | FULL | OUTER | JOIN | IN | ON | ORDER | GROUP | IS | BY | HAVING | EXISTS | IF | THEN
    | DISTINCTROW | DISTINCT | PERCENT | CROSS | APPLY | OVER | PARTITION | CASE | WHEN | ELSE | END | OFFSET
    | FETCH | NEXT | FIRST | ROWS | ROW | ONLY | BETWEEN | UNION | ALL | INTERSECT | EXCEPT | CREATE | TABLE
    | BEGIN | COMMIT | ROLLBACK | TRANSACTION | WORK | ALTER | RENAME | TO | ADD | DROP | COLUMN | INSERT | INTO
    | VALUES | PRIMARY | KEY | CONSTRAINT | FOREIGN | REFERENCES | DELETE | UPDATE | CASCADE | RESTRICT | ACTION
    | SET | DEFAULT | NO | UNIQUE | CLUSTERED | IDENTITY | NONCLUSTERED | INDEX | TEMPORARY | WITH | COMPRESSION
    | COMP | DISALLOW | IGNORE | CHECK | VIEW | PROCEDURE | PARAMETERS | EXECUTE | EXEC | ASC | DESC | TRUE
    | FALSE | NULL | TRANSFORM | PIVOT | ANY | SOME
    ;

// An aggregate's FILTER: only the rows for which the condition is true go into it.
filterClause : FILTER LPAREN WHERE condition=expression RPAREN ;

// An ordered-set aggregate's ordering: PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY x).
withinGroup : WITHIN GROUP LPAREN orderByClause RPAREN ;

// NTH_VALUE's direction: counted from the frame's first row (the default) or its last.
nthRowFrom : FROM edge=(FIRST | LAST) ;

// Whether LAG, LEAD, FIRST_VALUE, LAST_VALUE and NTH_VALUE count the rows whose value is Null (the default) or skip them.
nullTreatment : treatment=(RESPECT | IGNORE) NULLS ;

// A derived table's column list, the standard's <derived column list>: (VALUES (1, 'a')) AS v(n, s) names the
// columns n and s, as SQL Server and PostgreSQL take it and EF Core emits it for an inline collection. ACE has no
// such syntax. Kept after the existing parser rules so adding it does not renumber their ids.
derivedColumns : LPAREN names+=identifier (COMMA names+=identifier)* RPAREN ;

// IN externaldatabase — the Access file a FROM's tables, or a make-table's new table, are in. ACE takes the path
// quoted, alone or followed by the database type, quoted or bracketed, or an empty path and a bracketed connect
// string naming it (verified vs ACE, each form):
//   IN 'C:\db.accdb'     IN 'C:\db.accdb' 'MS Access;'     IN 'C:\db.accdb' [MS Access;]
//   IN '' [;DATABASE=C:\db.accdb]     IN '' [MS Access;DATABASE=C:\db.accdb]
// An empty type string, a bare path and a connect string with no path before it are syntax errors there. The
// builder refuses the empty type; which database types LibRed opens is decided when the statement runs. Kept after
// the existing parser rules so adding it does not renumber their ids.
externalDatabase : IN path=STRING_LITERAL (type=STRING_LITERAL | connect=BRACKET_ID)? ;

// TRANSFORM aggfunction selectstatement PIVOT pivotfield [IN (value1[, value2[, …]])] — a crosstab query. The
// SELECT's columns are the row headings, one row per GROUP BY group, and the pivot field's values the further
// columns, each holding the TRANSFORM value for its row and heading. ACE takes an ORDER BY before the PIVOT and
// WITH OWNERACCESS OPTION after it (verified). The IN list is the pivot's own `x IN (…)`: it parses as an IN
// expression, which is how ACE stores it too, and the builder splits it into the field and its fixed headings.
// Kept after the existing parser rules so adding it does not renumber their ids.
transformStatement
    : TRANSFORM value=expression (AS? valueAlias=identifier)? select=querySpecification orderByClause?
      PIVOT pivot=expression ownerAccessOption?
    ;

// A DELETE target item: `table.*`, which names the table whose rows go, or a column, which names nothing — ACE deletes
// whole rows of the one table either way, refuses a column target over a join as it refuses no target ("Specify the
// table containing the records you want to delete."), and stores every item as a column row (verified).
deleteItem : table=identifier DOT STAR | columnRef ;

// ---- Lexer ----

SELECT : [Ss][Ee][Ll][Ee][Cc][Tt] ;
FROM   : [Ff][Rr][Oo][Mm] ;
WHERE  : [Ww][Hh][Ee][Rr][Ee] ;
TOP    : [Tt][Oo][Pp] ;
AS     : [Aa][Ss] ;
AND    : [Aa][Nn][Dd] ;
OR     : [Oo][Rr] ;
NOT    : [Nn][Oo][Tt] ;
XOR    : [Xx][Oo][Rr] ;
EQV    : [Ee][Qq][Vv] ;
IMP    : [Ii][Mm][Pp] ;
BAND   : [Bb][Aa][Nn][Dd] ;
BOR    : [Bb][Oo][Rr] ;
BXOR   : [Bb][Xx][Oo][Rr] ;
BNOT   : [Bb][Nn][Oo][Tt] ;
// ALike is LIKE with the ANSI-92 wildcards whatever the connection — the set LibRed's LIKE always uses. ACE writes it
// for any LIKE in a CHECK constraint it re-forms (verified), so a stored constraint can hold either.
LIKE   : [Ll][Ii][Kk][Ee] | [Aa][Ll][Ii][Kk][Ee] ;
MOD    : [Mm][Oo][Dd] ;
INNER  : [Ii][Nn][Nn][Ee][Rr] ;
LEFT   : [Ll][Ee][Ff][Tt] ;
RIGHT  : [Rr][Ii][Gg][Hh][Tt] ;
FULL   : [Ff][Uu][Ll][Ll] ;
OUTER  : [Oo][Uu][Tt][Ee][Rr] ;
JOIN   : [Jj][Oo][Ii][Nn] ;
IN     : [Ii][Nn] ;
ON     : [Oo][Nn] ;
ORDER  : [Oo][Rr][Dd][Ee][Rr] ;
GROUP  : [Gg][Rr][Oo][Uu][Pp] ;
IS     : [Ii][Ss] ;
BY     : [Bb][Yy] ;
HAVING : [Hh][Aa][Vv][Ii][Nn][Gg] ;
EXISTS : [Ee][Xx][Ii][Ss][Tt][Ss] ;
IF     : [Ii][Ff] ;
THEN   : [Tt][Hh][Ee][Nn] ;
DISTINCTROW : [Dd][Ii][Ss][Tt][Ii][Nn][Cc][Tt][Rr][Oo][Ww] ;
DISTINCT : [Dd][Ii][Ss][Tt][Ii][Nn][Cc][Tt] ;
PERCENT  : [Pp][Ee][Rr][Cc][Ee][Nn][Tt] ;
CROSS    : [Cc][Rr][Oo][Ss][Ss] ;
APPLY    : [Aa][Pp][Pp][Ll][Yy] ;
OVER     : [Oo][Vv][Ee][Rr] ;
PARTITION : [Pp][Aa][Rr][Tt][Ii][Tt][Ii][Oo][Nn] ;
CASE     : [Cc][Aa][Ss][Ee] ;
WHEN     : [Ww][Hh][Ee][Nn] ;
ELSE     : [Ee][Ll][Ss][Ee] ;
END      : [Ee][Nn][Dd] ;
OFFSET   : [Oo][Ff][Ff][Ss][Ee][Tt] ;
FETCH    : [Ff][Ee][Tt][Cc][Hh] ;
NEXT     : [Nn][Ee][Xx][Tt] ;
FIRST    : [Ff][Ii][Rr][Ss][Tt] ;
ROWS     : [Rr][Oo][Ww][Ss] ;
ROW      : [Rr][Oo][Ww] ;
ONLY     : [Oo][Nn][Ll][Yy] ;
BETWEEN  : [Bb][Ee][Tt][Ww][Ee][Ee][Nn] ;
UNION     : [Uu][Nn][Ii][Oo][Nn] ;
ALL       : [Aa][Ll][Ll] ;
// ANY and SOME are reserved, as ACE has them: neither is a bare column name or alias there (verified).
ANY       : [Aa][Nn][Yy] ;
SOME      : [Ss][Oo][Mm][Ee] ;
INTERSECT : [Ii][Nn][Tt][Ee][Rr][Ss][Ee][Cc][Tt] ;
EXCEPT    : [Ee][Xx][Cc][Ee][Pp][Tt] ;
CREATE    : [Cc][Rr][Ee][Aa][Tt][Ee] ;
TABLE     : [Tt][Aa][Bb][Ll][Ee] ;
BEGIN       : [Bb][Ee][Gg][Ii][Nn] ;
COMMIT      : [Cc][Oo][Mm][Mm][Ii][Tt] ;
ROLLBACK    : [Rr][Oo][Ll][Ll][Bb][Aa][Cc][Kk] ;
TRANSACTION : [Tt][Rr][Aa][Nn][Ss][Aa][Cc][Tt][Ii][Oo][Nn] ;
WORK        : [Ww][Oo][Rr][Kk] ;
ALTER     : [Aa][Ll][Tt][Ee][Rr] ;
RENAME    : [Rr][Ee][Nn][Aa][Mm][Ee] ;
TO        : [Tt][Oo] ;
ADD       : [Aa][Dd][Dd] ;
DROP      : [Dd][Rr][Oo][Pp] ;
COLUMN    : [Cc][Oo][Ll][Uu][Mm][Nn] ;
INSERT    : [Ii][Nn][Ss][Ee][Rr][Tt] ;
INTO      : [Ii][Nn][Tt][Oo] ;
VALUES    : [Vv][Aa][Ll][Uu][Ee][Ss] ;
PRIMARY   : [Pp][Rr][Ii][Mm][Aa][Rr][Yy] ;
KEY       : [Kk][Ee][Yy] ;
CONSTRAINT : [Cc][Oo][Nn][Ss][Tt][Rr][Aa][Ii][Nn][Tt] ;
FOREIGN    : [Ff][Oo][Rr][Ee][Ii][Gg][Nn] ;
REFERENCES : [Rr][Ee][Ff][Ee][Rr][Ee][Nn][Cc][Ee][Ss] ;
DELETE     : [Dd][Ee][Ll][Ee][Tt][Ee] ;
UPDATE     : [Uu][Pp][Dd][Aa][Tt][Ee] ;
CASCADE    : [Cc][Aa][Ss][Cc][Aa][Dd][Ee] ;
RESTRICT   : [Rr][Ee][Ss][Tt][Rr][Ii][Cc][Tt] ;
ACTION     : [Aa][Cc][Tt][Ii][Oo][Nn] ;
SET        : [Ss][Ee][Tt] ;
DEFAULT    : [Dd][Ee][Ff][Aa][Uu][Ll][Tt] ;
NO         : [Nn][Oo] ;
UNIQUE     : [Uu][Nn][Ii][Qq][Uu][Ee] ;
// Reserved as ACE reserves them: neither may name a table, column or alias unbracketed.
CLUSTERED    : [Cc][Ll][Uu][Ss][Tt][Ee][Rr][Ee][Dd] ;
// Reserved as ACE reserves it. @@IDENTITY still lexes as one SYSVAR token, the longer match.
IDENTITY     : [Ii][Dd][Ee][Nn][Tt][Ii][Tt][Yy] ;
NONCLUSTERED : [Nn][Oo][Nn][Cc][Ll][Uu][Ss][Tt][Ee][Rr][Ee][Dd] ;
INDEX      : [Ii][Nn][Dd][Ee][Xx] ;
TEMPORARY  : [Tt][Ee][Mm][Pp][Oo][Rr][Aa][Rr][Yy] ;
WITH       : [Ww][Ii][Tt][Hh] ;
COMPRESSION: [Cc][Oo][Mm][Pp][Rr][Ee][Ss][Ss][Ii][Oo][Nn] ;
COMP       : [Cc][Oo][Mm][Pp] ;
DISALLOW   : [Dd][Ii][Ss][Aa][Ll][Ll][Oo][Ww] ;
IGNORE     : [Ii][Gg][Nn][Oo][Rr][Ee] ;
CHECK      : [Cc][Hh][Ee][Cc][Kk] ;
VIEW       : [Vv][Ii][Ee][Ww] ;
PROCEDURE  : [Pp][Rr][Oo][Cc][Ee][Dd][Uu][Rr][Ee] ;
PARAMETERS : [Pp][Aa][Rr][Aa][Mm][Ee][Tt][Ee][Rr][Ss] ;
EXECUTE    : [Ee][Xx][Ee][Cc][Uu][Tt][Ee] ;
EXEC       : [Ee][Xx][Ee][Cc] ;
ASC    : [Aa][Ss][Cc] ;
DESC   : [Dd][Ee][Ss][Cc] ;
TRUE   : [Tt][Rr][Uu][Ee] ;
FALSE  : [Ff][Aa][Ll][Ss][Ee] ;
// Access's other spellings of True and False — not reserved; see nonReservedKeyword. ON is already a keyword.
YES    : [Yy][Ee][Ss] ;
OFF    : [Oo][Ff][Ff] ;
NULL   : [Nn][Uu][Ll][Ll] ;
// The window clauses' words — not reserved; see nonReservedKeyword.
RANGE     : [Rr][Aa][Nn][Gg][Ee] ;
GROUPS    : [Gg][Rr][Oo][Uu][Pp][Ss] ;
UNBOUNDED : [Uu][Nn][Bb][Oo][Uu][Nn][Dd][Ee][Dd] ;
PRECEDING : [Pp][Rr][Ee][Cc][Ee][Dd][Ii][Nn][Gg] ;
FOLLOWING : [Ff][Oo][Ll][Ll][Oo][Ww][Ii][Nn][Gg] ;
CURRENT   : [Cc][Uu][Rr][Rr][Ee][Nn][Tt] ;
EXCLUDE   : [Ee][Xx][Cc][Ll][Uu][Dd][Ee] ;
TIES      : [Tt][Ii][Ee][Ss] ;
OTHERS    : [Oo][Tt][Hh][Ee][Rr][Ss] ;
WITHIN    : [Ww][Ii][Tt][Hh][Ii][Nn] ;
LAST      : [Ll][Aa][Ss][Tt] ;
RESPECT   : [Rr][Ee][Ss][Pp][Ee][Cc][Tt] ;
NULLS     : [Nn][Uu][Ll][Ll][Ss] ;
FILTER    : [Ff][Ii][Ll][Tt][Ee][Rr] ;
// WITH OWNERACCESS OPTION's words — not reserved; see nonReservedKeyword.
OWNERACCESS : [Oo][Ww][Nn][Ee][Rr][Aa][Cc][Cc][Ee][Ss][Ss] ;
OPTION      : [Oo][Pp][Tt][Ii][Oo][Nn] ;
// A crosstab's words, reserved as Access reserves them.
TRANSFORM   : [Tt][Rr][Aa][Nn][Ss][Ff][Oo][Rr][Mm] ;
PIVOT       : [Pp][Ii][Vv][Oo][Tt] ;

STAR     : '*' ;
SLASH    : '/' ;
BACKSLASH: '\\' ;
CARET    : '^' ;
PLUS     : '+' ;
MINUS    : '-' ;
AMP      : '&' ;
EQ    : '=' ;
NEQ   : '<>' | '!=' ;
LTE   : '<=' ;
GTE   : '>=' ;
LT    : '<' ;
GT    : '>' ;
LPAREN : '(' ;
RPAREN : ')' ;
COMMA  : ',' ;
DOT    : '.' ;
// Access's bang, between the parts of a name. '!=' still lexes as NEQ, the longer match.
BANG   : '!' ;
SEMI   : ';' ;
// A connection-scoped system variable: @@ROWCOUNT (rows affected by the last statement) and
// @@IDENTITY (the last AutoNumber generated on this connection). Must precede PARAM so the '@@'
// prefix is matched as one token rather than PARAM failing on the second '@'.
SYSVAR : '@@' [A-Za-z_][A-Za-z_0-9]* ;
PARAM  : '?' | '@' [A-Za-z_][A-Za-z_0-9]* ;

// A raw binary literal, e.g. 0x151C2F… (an OLE / Long Binary value). Must precede INTEGER_LITERAL so the
// leading 0 isn't lexed as an integer; ANTLR's longest-match picks this, and ordering settles ties.
HEX_LITERAL     : '0' [Xx] [0-9A-Fa-f]+ ;
INTEGER_LITERAL : [0-9]+ ;
// A floating-point literal, with optional scientific-notation exponent (e.g. 6.023E23, 1.5e-3, 2E10).
// The bare-integer-with-exponent form (2E10) is a NUMBER_LITERAL, not an INTEGER_LITERAL — longest match.
NUMBER_LITERAL  : [0-9]+ '.' [0-9]* EXPONENT? | '.' [0-9]+ EXPONENT? | [0-9]+ EXPONENT ;
fragment EXPONENT : [Ee] [+-]? [0-9]+ ;
// A doubled quote inside a string is an escaped quote ('Bon app''' → Bon app'); the AST un-doubles it.
STRING_LITERAL  : '"' ( ~["] | '""' )* '"' | '\'' ( ~['] | '\'\'' )* '\'' ;
DATE_LITERAL    : '#' ~[#]* '#' ;
// Access GUID literal: {8-4-4-4-12 hex}, or ACE's {guid {…}} form, which takes exactly the one space (verified vs ACE:
// any other spacing is "Malformed GUID"). Braces appear nowhere else in the grammar.
GUID_LITERAL    : GUID_BODY | '{' [gG][uU][iI][dD] ' ' GUID_BODY '}' ;
fragment GUID_BODY : '{' HEX4 HEX4 '-' HEX4 '-' HEX4 '-' HEX4 '-' HEX4 HEX4 HEX4 '}' ;
fragment HEX4   : HEXDIGIT HEXDIGIT HEXDIGIT HEXDIGIT ;
fragment HEXDIGIT : [0-9A-Fa-f] ;
BRACKET_ID      : '[' ~[\]]+ ']' ;
BACKTICK_ID     : '`' ~[`]+ '`' ;
// A trailing '$' is allowed so VBA "$" string-function variants (Left$, UCase$, Chr$, …) lex as a single
// identifier. Longest-match makes "Left$" an IDENTIFIER (5 chars) rather than the LEFT keyword (4); the
// evaluator strips the '$' and dispatches to the base function.
// Any script's letters, not just ASCII (verified vs ACE: Név, Номер, 名前, ΑΒΓ, straße and Ñandú all read unbracketed),
// with a combining mark allowed after the first, as Devanagari and Thai spell a letter. U+FFFE alone is a name too:
// a stored CHECK qualifies the row it is checking with it (see CheckConstraint.RowQualifier).
IDENTIFIER      : [\p{L}_][\p{L}\p{M}\p{Nd}_]* '$'? | '\uFFFE' ;

WS      : [ \t\r\n]+ -> skip ;
// SQL comments — EF Core query tags prepend a `-- tag` line comment to the statement; also block comments.
// '--' starts a comment unless nothing but more dashes stands between it and a number, so '--2' and '---2' are
// repeated negation as in ACE (which has no comments at all), while '--Before' is a comment.
LINE_COMMENT  : '--' {Comments && !DashesThenNumber()}? ~[\r\n]* -> skip ;
BLOCK_COMMENT : '/*' {Comments}? .*? '*/' -> skip ;
