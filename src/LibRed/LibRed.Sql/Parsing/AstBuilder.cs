using System.Globalization;
using System.Numerics;
using Antlr4.Runtime;
using Antlr4.Runtime.Tree;
using LibRed.Sql.Ast;
using static LibRed.Sql.Grammar.AccessSqlParser;

namespace LibRed.Sql.Parsing;

/// <summary>
/// Lowers an ANTLR parse tree into the engine's <see cref="SqlNode"/> AST, so nothing
/// downstream depends on the generated grammar types.
/// </summary>
internal static class AstBuilder
{
    public static SqlStatement Build(StatementContext ctx)
    {
        SqlStatement statement = BuildBody(ctx);

        // A leading PARAMETERS clause (Access) declares the query's parameters. References to a declared
        // name in the body are lowered from column references to parameters, so the engine binds them from
        // the supplied values. Emitted when a stored parameterized query is read back.
        if (ctx.parametersClause() is { } pc)
        {
            var names = pc.procParam()
                .Select(ParamName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            statement = LowerParameters(statement, names);
        }
        return statement;
    }

    private static SqlStatement BuildBody(StatementContext ctx)
    {
        if (ctx.ifThenStatement() is { } ifThen) return BuildIfThen(ifThen);
        if (ctx.createTableStatement() is { } create) return BuildCreateTable(create);
        if (ctx.createIndexStatement() is { } createIndex) return BuildCreateIndex(createIndex);
        if (ctx.createViewStatement() is { } createView) return BuildCreateView(createView);
        if (ctx.createProcedureStatement() is { } createProc) return BuildCreateProcedure(createProc);
        if (ctx.alterTableStatement() is { } alter) return BuildAlterTable(alter);
        if (ctx.dropStatement() is { } drop) return BuildDrop(drop);
        if (ctx.insertStatement() is { } insert) return BuildInsert(insert);
        if (ctx.updateStatement() is { } update) return BuildUpdate(update);
        if (ctx.deleteStatement() is { } delete) return BuildDelete(delete);
        if (ctx.transactionStatement() is { } txn) return BuildTransaction(txn);
        if (ctx.executeStatement() is { } exec) return BuildExecute(exec);
        if (ctx.systemVariableSelect() is { } sysSelect) return BuildSystemVariableSelect(sysSelect);
        if (ctx.transformStatement() is { } transform) return BuildTransform(transform);
        return BuildQueryExpression(ctx.queryExpression());
    }

    /// <summary>
    /// A crosstab. What ACE refuses in one is refused here with its message (verified): a SELECT without GROUP BY or
    /// with HAVING, <c>*</c>, a TOP, an INTO, and a fixed heading listed twice. A PIVOT written <c>x IN (…)</c> is the
    /// field <c>x</c> and its fixed headings, which must be literals (ACE: "Data type mismatch in criteria
    /// expression" for <c>IN (9+1)</c>).
    /// </summary>
    private static TransformStatement BuildTransform(TransformStatementContext ctx)
    {
        QuerySpecificationContext spec = ctx.select;
        if (spec.groupByClause() is null || spec.havingClause() is not null || spec.into is not null)
            throw new SqlParseException("Syntax error in TRANSFORM statement.");
        if (spec.selectList().selectItem().Any(i => i is StarSelectItemContext or QualifiedStarSelectItemContext))
            throw new SqlParseException("Cannot use '*' in crosstab query.");
        if (spec.topClause() is not null)
            throw new SqlParseException("Values specified in a TOP clause are not allowed in delete queries or reports.");

        SelectStatement select = BuildQuerySpecification(spec) with
        {
            OrderBy = ctx.orderByClause() is { } ob ? ob.orderByItem().Select(BuildOrderByItem).ToList() : [],
        };

        Expression pivot = BuildExpression(PivotField(ctx));
        List<PivotHeading>? headings = null;
        if (PivotField(ctx) != ctx.pivot)
        {
            headings = [];
            foreach (ExpressionContext item in ((InExprContext)ctx.pivot)._items)
            {
                if (BuildExpression(item) is not LiteralExpression literal)
                    throw new SqlParseException("Data type mismatch in criteria expression.");
                // A Null heading is named as a Null value is, <> (verified vs ACE).
                string text = literal.Value is null ? ""
                    : item is PrimaryExprContext p && p.primary() is LiteralPrimaryContext lp && lp.literal() is StringLiteralContext
                        ? (string)literal.Value : OriginalText(item);
                if (headings.Any(h => string.Equals(h.Text, text, StringComparison.OrdinalIgnoreCase)))
                    throw new SqlParseException($"Cannot specify fixed column heading '{text}' in a crosstab query more than once.");
                headings.Add(new PivotHeading(literal, text));
            }
        }

        return new TransformStatement(BuildExpression(ctx.value), OptionalIdentifier(ctx.valueAlias), select, pivot, headings);
    }

    /// <summary>A PIVOT's field: the pivot itself, or the value of its <c>x IN (…)</c> heading list.</summary>
    private static ExpressionContext PivotField(TransformStatementContext ctx) =>
        ctx.pivot is InExprContext fixedHeadings && fixedHeadings.not is null ? fixedHeadings.val : ctx.pivot;

    private static TransactionControlStatement BuildTransaction(TransactionStatementContext ctx) => ctx switch
    {
        BeginTransactionStatementContext => new TransactionControlStatement(TransactionControlKind.Begin),
        CommitTransactionStatementContext => new TransactionControlStatement(TransactionControlKind.Commit),
        RollbackTransactionStatementContext => new TransactionControlStatement(TransactionControlKind.Rollback),
        _ => throw new NotSupportedException($"Unsupported transaction statement: {ctx.GetText()}"),
    };

    private static IfThenStatement BuildIfThen(IfThenStatementContext ctx) =>
        new IfThenStatement(ctx.not is not null, BuildQueryExpression(ctx.queryExpression()), BuildThenBody(ctx.thenBody()));

    private static SqlStatement BuildThenBody(ThenBodyContext ctx)
    {
        if (ctx.createTableStatement() is { } create) return BuildCreateTable(create);
        if (ctx.createIndexStatement() is { } createIndex) return BuildCreateIndex(createIndex);
        if (ctx.createViewStatement() is { } createView) return BuildCreateView(createView);
        if (ctx.createProcedureStatement() is { } createProc) return BuildCreateProcedure(createProc);
        if (ctx.alterTableStatement() is { } alter) return BuildAlterTable(alter);
        if (ctx.dropStatement() is { } drop) return BuildDrop(drop);
        if (ctx.insertStatement() is { } insert) return BuildInsert(insert);
        if (ctx.updateStatement() is { } update) return BuildUpdate(update);
        if (ctx.deleteStatement() is { } delete) return BuildDelete(delete);
        if (ctx.executeStatement() is { } exec) return BuildExecute(exec);
        return BuildQueryExpression(ctx.queryExpression());
    }

    private static ExecuteStatement BuildExecute(ExecuteStatementContext ctx) =>
        new(Identifier(ctx.name), ctx.expression().Select(BuildExpression).ToList());

    private static SqlStatement BuildDrop(DropStatementContext ctx) => ctx switch
    {
        DropTableStatementContext t => new DropTableStatement(Identifier(t.table)),
        DropIndexStatementContext i => new DropIndexStatement(Identifier(i.index), Identifier(i.table)),
        DropProcedureStatementContext p => new DropProcedureStatement(Identifier(p.proc)),
        DropViewStatementContext v => new DropViewStatement(Identifier(v.view)),
        _ => throw new NotSupportedException($"Unsupported DROP statement: {ctx.GetText()}"),
    };

    private static DeleteStatement BuildDelete(DeleteStatementContext ctx) =>
        new(OptionalIdentifier(ctx.deleteItem().FirstOrDefault(i => i.STAR() is not null)?.table),
            BuildTableSources(ctx.tableSource()),
            ctx.whereClause() is { } w ? BuildExpression(w.expression()) : null);

    private static UpdateStatement BuildUpdate(UpdateStatementContext ctx)
    {
        var assignments = ctx.assignment()
            .Select(a =>
            {
                ColumnReference target = BuildColumn(a.target);
                return new Assignment(target.Table, target.Column, BuildExpression(a.expression()));
            })
            .ToList();
        Expression? where = ctx.whereClause() is { } w ? BuildExpression(w.expression()) : null;
        return new UpdateStatement(BuildTableSources(ctx.tableSource()), assignments, where);
    }

    private static SystemVariableSelectStatement BuildSystemVariableSelect(SystemVariableSelectContext ctx)
    {
        var items = ctx.sysVarItem().Select(i => new SelectItem(
            new SystemVariableExpression(i.SYSVAR().GetText().TrimStart('@')),
            i.alias is null ? null : Identifier(i.alias))).ToList();
        return new SystemVariableSelectStatement(items);
    }

    private static CreateTableStatement BuildCreateTable(CreateTableStatementContext ctx)
    {
        if (ctx.temp is not null)
            throw new NotSupportedException("CREATE TEMPORARY TABLE is not supported.");

        string table = Identifier(ctx.table);
        var columns = ctx.columnDefinition().Select(c => BuildColumnDefinition(c, ColumnStatement.CreateTable)).ToList();

        // Primary key, foreign keys and unique constraints come from both column-level (single-field)
        // and table-level (multi-field) constraints.
        var primaryKey = columns.Where(c => c.PrimaryKey).Select(c => c.Name).ToList();
        var foreignKeys = new List<ForeignKeyConstraint>();
        var uniques = new List<UniqueConstraint>();
        var checks = new List<CheckConstraint>();
        // The PRIMARY KEY constraint's name, from whichever form declared it (column- or table-level).
        string? primaryKeyName = null;

        // Where each constraint sits in the statement's text — used for a self-reference below, and to count
        // the elements declared before each one (DeclaredAfter).
        var foreignKeyTokens = new List<int>();
        var uniqueTokens = new List<int>();
        var checkTokens = new List<int>();
        int primaryKeyToken = int.MaxValue;

        // A table has one primary key, declared once: a second PRIMARY KEY — on another column, on the same one, or a
        // table-level one beside a column-level one, in either order — is refused, not merged into a composite key
        // (verified vs ACE). A composite key is the table-level form's column list.
        int primaryKeys = 0;
        void DeclarePrimaryKey(int token)
        {
            if (++primaryKeys > 1)
                throw new SqlParseException("Primary key already exists.");
            primaryKeyToken = token;
        }

        // A table constraint may be written anywhere among the columns, but ACE resolves each one as it reaches it,
        // against the columns declared so far: one naming a column written after it — or not at all — is refused
        // with this message (verified).
        var columnStarts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void RequireDeclaredBefore(IEnumerable<string> names, int token)
        {
            foreach (string name in names)
                if (!columnStarts.TryGetValue(name, out int start) || start > token)
                    throw new SqlParseException($"Invalid field definition '{name}' in definition of index or relationship.");
        }

        // Column-level UNIQUE and REFERENCES (the single-field forms) apply to the column they follow.
        foreach (ColumnDefinitionContext cd in ctx.columnDefinition())
        {
            columnStarts.TryAdd(Identifier(cd.name), cd.Start.TokenIndex);
            ColumnKeys keys = ColumnKeysOf(Identifier(cd.name), cd.columnConstraint());
            foreach (PrimaryKeyConstraintContext p in keys.PrimaryKeys)
            {
                if (p.cname is not null) primaryKeyName = Identifier(p.cname);
                DeclarePrimaryKey(p.Start.TokenIndex);
            }
            foreach ((UniqueConstraint unique, int token) in keys.Uniques)
            {
                uniques.Add(unique);
                uniqueTokens.Add(token);
            }
            foreach ((ForeignKeyConstraint fk, int token) in keys.References)
            {
                foreignKeys.Add(fk);
                foreignKeyTokens.Add(token);
            }
        }

        foreach (TableConstraintContext tc in ctx.tableConstraint())
        {
            switch (tc)
            {
                case PrimaryKeyTableConstraintContext pk:
                    RequireDeclaredBefore(pk._columns.Select(Identifier), pk.Start.TokenIndex);
                    DeclarePrimaryKey(pk.Start.TokenIndex);
                    primaryKey.AddRange(pk._columns.Select(Identifier));
                    if (pk.name is not null) primaryKeyName = Identifier(pk.name);
                    break;
                case UniqueTableConstraintContext uq:
                    RequireDeclaredBefore(uq._columns.Select(Identifier), uq.Start.TokenIndex);
                    uniques.Add(new UniqueConstraint(uq.name is null ? null : Identifier(uq.name), uq._columns.Select(Identifier).ToList()));
                    uniqueTokens.Add(uq.Start.TokenIndex);
                    break;
                case ForeignKeyTableConstraintContext fk:
                    foreignKeys.Add(BuildForeignKey(fk));
                    foreignKeyTokens.Add(fk.Start.TokenIndex);
                    break;
                case CheckTableConstraintContext ck:
                    string? checkName = OptionalIdentifier(ck.name);
                    checks.Add(new CheckConstraint(checkName, CheckText(ck.checkBody(), table, checkName),
                        ctx.columnDefinition().Count(c => c.Start.TokenIndex < ck.Start.TokenIndex)));
                    checkTokens.Add(ck.Start.TokenIndex);
                    break;
            }
        }

        // REFERENCES with no column list names the parent's primary key. For a table referencing itself that is
        // the key this statement declares, but only if it is declared earlier in the text: ACE resolves each
        // reference as it reaches it, so against a key declared after it there is none yet (verified — ACE then
        // reports that the table has no primary key). Resolved here, where the text order is known; a reference
        // left without columns is refused when the statement runs. ACE resolves the reference before the foreign
        // key's own columns (verified), so a self-reference left without a key is not checked for them here.
        for (int i = 0; i < foreignKeys.Count; i++)
        {
            ForeignKeyConstraint fk = foreignKeys[i];
            if (string.Equals(fk.ReferencedTable, table, StringComparison.OrdinalIgnoreCase))
            {
                if (fk.ReferencedColumns.Count > 0)
                    RequireDeclaredBefore(fk.ReferencedColumns, foreignKeyTokens[i]);
                else if (primaryKeyToken < foreignKeyTokens[i])
                    foreignKeys[i] = fk with { ReferencedColumns = primaryKey.ToList() };
                else
                    continue;
            }
            RequireDeclaredBefore(fk.Columns, foreignKeyTokens[i]);
        }

        // Each key constraint's place in the element list, as the count of columns and key constraints declared
        // before it. The storage layer numbers the indexes in declaration order and lays the usage-map rows out
        // in it, interleaving indexes with long-value columns, and a statement is the only thing that knows it.
        int[] elementStarts =
        [
            .. ctx.columnDefinition().Select(c => c.Start.TokenIndex), .. uniqueTokens, .. foreignKeyTokens,
            .. primaryKeyToken == int.MaxValue ? Array.Empty<int>() : [primaryKeyToken],
        ];
        int DeclaredAfter(int token) => elementStarts.Count(start => start < token);

        for (int i = 0; i < uniques.Count; i++)
            uniques[i] = uniques[i] with { DeclaredAfter = DeclaredAfter(uniqueTokens[i]) };
        for (int i = 0; i < foreignKeys.Count; i++)
            foreignKeys[i] = foreignKeys[i] with { DeclaredAfter = DeclaredAfter(foreignKeyTokens[i]) };
        for (int i = 0; i < checks.Count; i++)
            checks[i] = checks[i] with { DeclaredAfter = DeclaredAfter(checkTokens[i]) };

        return new CreateTableStatement(table, columns, primaryKey, foreignKeys, uniques, checks, primaryKeyName,
            primaryKeyToken == int.MaxValue ? 0 : DeclaredAfter(primaryKeyToken));
    }

    /// <summary>
    /// A CHECK's text as ACE stores it, which names the row being checked by <see cref="CheckConstraint.RowQualifier"/>,
    /// not by the table's name. Where the text qualifies a column with <paramref name="table"/>'s own name, the
    /// qualifier is dropped outside any subquery, and inside one becomes the row qualifier — unless that subquery, or
    /// one it is inside, reads the table under its own name, when the column is that table's and is left alone. A
    /// constraint it drops a qualifier from ACE writes out afresh from its parse (<see cref="CheckTextWriter"/>);
    /// any other is kept as written. All verified.
    /// <para>ACE takes the table's name as the row's qualifier only bare and joined by '.' — and inside a subquery only
    /// before a bare column name — and no qualifier with space about its separator inside a subquery, or the
    /// table's own name with space about it anywhere; it refuses the rest (verified).</para>
    /// </summary>
    private static string CheckText(CheckBodyContext body, string table, string? name)
    {
        string text = OriginalText(body);
        if (body.Start is null || body.Stop is null || body.Stop.TokenIndex < body.Start.TokenIndex) return text;
        var edits = new List<(int Start, int Stop, string Replacement)>();

        // A group's own tokens, with those of the parenthesised groups in it that are not subqueries.
        static IEnumerable<IToken> Tokens(CheckBodyContext group)
        {
            foreach (IParseTree child in group.children ?? [])
                if (child is ITerminalNode t) yield return t.Symbol;
                else if (child is CheckBodyContext nested && nested.Start?.Type != SELECT)
                    foreach (IToken token in Tokens(nested)) yield return token;
        }

        // Whether a subquery's FROM clause reads the table under its own name: the name, not followed by an alias.
        bool ReadsTable(CheckBodyContext subquery)
        {
            List<IToken> tokens = [.. Tokens(subquery)];
            int from = tokens.FindIndex(t => t.Type == FROM);
            for (int i = from + 1; from >= 0 && i < tokens.Count && tokens[i].Type is not (WHERE or GROUP or HAVING or ORDER or UNION); i++)
                if (tokens[i].Type is IDENTIFIER or BRACKET_ID or BACKTICK_ID
                    && string.Equals(Undelimited(tokens[i].Text), table, StringComparison.OrdinalIgnoreCase)
                    && tokens[i - 1].Type != DOT
                    && (i + 1 == tokens.Count || tokens[i + 1].Type is not (DOT or AS or IDENTIFIER or BRACKET_ID or BACKTICK_ID)))
                    return true;
            return false;
        }

        // row: what the table's name as a qualifier becomes in this group — "" to drop it, the row qualifier, or null
        // to leave it alone.
        void Rewrite(CheckBodyContext group, string? row, bool inSubquery)
        {
            IList<IParseTree> children = group.children ?? [];
            for (int i = 0; i < children.Count; i++)
            {
                if (children[i] is CheckBodyContext nested)
                {
                    bool subquery = nested.Start?.Type == SELECT;
                    Rewrite(nested, subquery && (row is null || ReadsTable(nested)) ? null : subquery ? CheckConstraint.RowQualifier : row,
                        inSubquery || subquery);
                    continue;
                }
                // A qualifier: a name, then '.' or '!', then the member it names — and not itself a chain's member.
                if (i == 0 || i + 1 == children.Count
                    || children[i] is not ITerminalNode { Symbol: { Type: DOT or BANG } separator }
                    || children[i - 1] is not ITerminalNode { Symbol: { Type: IDENTIFIER or BRACKET_ID or BACKTICK_ID } qualifier }
                    || children[i + 1] is not ITerminalNode { Symbol: { } member }
                    || (i >= 2 && children[i - 2] is ITerminalNode { Symbol.Type: DOT or BANG }))
                    continue;
                bool spaced = separator.StartIndex != qualifier.StopIndex + 1 || member.StartIndex != separator.StopIndex + 1;
                bool self = string.Equals(Undelimited(qualifier.Text), table, StringComparison.OrdinalIgnoreCase);
                if (spaced && inSubquery)
                    throw CheckConstraint.Refusal();
                if (spaced && self)
                    throw name is null ? CheckConstraint.Refusal() : new SqlParseException($"'{name}' is not an index in this table.");
                if (!self || row is null)
                    continue;
                if (qualifier.Type != IDENTIFIER || separator.Type != DOT || (inSubquery && member.Type is BRACKET_ID or BACKTICK_ID))
                    throw CheckConstraint.Refusal();
                edits.Add(row.Length == 0
                    ? (qualifier.StartIndex, separator.StopIndex, "")
                    : (qualifier.StartIndex, qualifier.StopIndex, row));
            }
        }

        Rewrite(body, "", inSubquery: false);
        var stored = new System.Text.StringBuilder(text);
        foreach (var (start, stop, replacement) in edits.OrderByDescending(e => e.Start))
            stored.Remove(start - body.Start.StartIndex, stop - start + 1).Insert(start - body.Start.StartIndex, replacement);
        if (!edits.Any(e => e.Replacement.Length == 0))
            return stored.ToString();

        try
        {
            return CheckTextWriter.Write(AntlrSqlParser.ExpressionTree(stored.ToString()));
        }
        catch (SqlParseException)
        {
            throw CheckConstraint.Refusal();
        }
    }

    /// <summary>The verbatim source text of a parse context (preserving spacing), via the input stream —
    /// unlike <c>GetText()</c>, which concatenates token text with no whitespace. Used to store a CHECK
    /// expression exactly as written (matching Access).</summary>
    internal static string OriginalText(Antlr4.Runtime.ParserRuleContext ctx) =>
        ctx.Start is null || ctx.Stop is null
            ? ctx.GetText()
            : ctx.Start.InputStream.GetText(Antlr4.Runtime.Misc.Interval.Of(ctx.Start.StartIndex, ctx.Stop.StopIndex));

    /// <summary>A DDL DEFAULT's text as written, which the table stores unparsed; refused where ACE cuts a date literal
    /// in it at a comma (<see cref="RefuseListCommaCut"/>).</summary>
    private static string DefaultText(DefaultValueContext value)
    {
        foreach (DateLiteralContext literal in Trees.FindAllRuleNodes(value, RULE_literal).OfType<DateLiteralContext>())
            RefuseListCommaCut(literal);
        return OriginalText(value);
    }

    private static AlterColumnAction BuildAlterColumn(AlterColumnActionContext a)
    {
        ColumnConstraintContext[] constraints = a.columnConstraint();
        ColumnConstraints taken = ColumnConstraintsOf(constraints, ColumnStatement.AlterColumn);
        // PRIMARY KEY, UNIQUE and REFERENCES apply to the column as ADD COLUMN applies them (verified vs ACE: each
        // creates its index or relationship and is enforced).
        string field = Identifier(a.field);
        ColumnKeys keys = ColumnKeysOf(field, constraints);
        return new AlterColumnAction(
            field, TypeName(a.dataType()), Size(a.dataType()), Scale(a.dataType()),
            taken.Default, taken.NotNull, IdentityOf(constraints), taken.RequiredFirst,
            keys.PrimaryKey, keys.PrimaryKeyName, keys.Unique, keys.Reference);
    }

    private enum ColumnStatement { CreateTable, AddColumn, AlterColumn }

    /// <summary>A column's DEFAULT (the last one written), its NULL / NOT NULL (true for NOT NULL, false for NULL,
    /// null for neither), and whether NOT NULL is written before the DEFAULT.</summary>
    private readonly record struct ColumnConstraints(string? Default, bool? NotNull, bool RequiredFirst);

    /// <summary>A column's DEFAULT and nullability as ACE takes them in CREATE TABLE, ADD COLUMN and ALTER COLUMN
    /// (verified, each): of two DEFAULTs the last value is kept, in the first one's place; NOT NULL before that place
    /// writes Required first; and
    /// three placements are syntax errors — NULL and NOT NULL side by side ahead of the DEFAULT, in any pairing;
    /// a NULL after the DEFAULT, which ADD COLUMN takes unless another NULL or NOT NULL follows it; and NOT NULL
    /// twice.</summary>
    private static ColumnConstraints ColumnConstraintsOf(ColumnConstraintContext[] constraints, ColumnStatement statement)
    {
        static bool Nullability(ColumnConstraintContext c) => c is NotNullConstraintContext or NullableConstraintContext;
        int firstDefault = Array.FindIndex(constraints, c => c is DefaultConstraintContext);
        int lastDefault = Array.FindLastIndex(constraints, c => c is DefaultConstraintContext);
        int notNull = Array.FindIndex(constraints, c => c is NotNullConstraintContext);
        ColumnConstraintContext[] before = firstDefault < 0 ? constraints : constraints[..firstDefault];
        ColumnConstraintContext[] after = firstDefault < 0 ? [] : constraints[(firstDefault + 1)..];

        bool nullAfterDefault = statement == ColumnStatement.AddColumn
            ? after.SkipLast(1).Where((c, i) => c is NullableConstraintContext && Nullability(after[i + 1])).Any()
            : after.Any(c => c is NullableConstraintContext);
        if (nullAfterDefault)
            throw new SqlParseException(statement == ColumnStatement.CreateTable
                ? "Syntax error in CREATE TABLE statement." : "Syntax error in ALTER TABLE statement.");
        if (before.Skip(1).Where((c, i) => Nullability(c) && Nullability(before[i])).Any())
            throw new SqlParseException("Syntax error in field definition.");
        if (constraints.Count(c => c is NotNullConstraintContext) > 1)
            throw new SqlParseException("Syntax error in CONSTRAINT clause.");

        return new ColumnConstraints(
            lastDefault >= 0 ? DefaultText(((DefaultConstraintContext)constraints[lastDefault]).defaultValue()) : null,
            notNull >= 0 ? true : constraints.Any(c => c is NullableConstraintContext) ? false : null,
            notNull >= 0 && (firstDefault < 0 || notNull < firstDefault));
    }

    private static AlterTableStatement BuildAlterTable(AlterTableStatementContext ctx)
    {
        AlterTableAction action = ctx.alterTableAction() switch
        {
            AddColumnActionContext a => BuildAddColumn(a.columnDefinition()),
            AddConstraintActionContext a => BuildAddConstraint(a.tableConstraint(), Identifier(ctx.table)),
            AlterColumnActionContext a => BuildAlterColumn(a),
            AlterColumnSetDefaultActionContext a => new AlterColumnSetDefaultAction(
                Identifier(a.field), DefaultText(a.defaultValue())),
            AlterColumnDropDefaultActionContext a => new AlterColumnDropDefaultAction(Identifier(a.field)),
            DropColumnActionContext a => new DropColumnAction(Identifier(a.field)),
            DropConstraintActionContext a => new DropConstraintAction(Identifier(a.cname)),
            RenameTableActionContext a => new RenameTableAction(Identifier(a.newName)),
            RenameColumnActionContext a => new RenameColumnAction(Identifier(a.field), Identifier(a.newName)),
            RenameIndexActionContext a => new RenameIndexAction(Identifier(a.index), Identifier(a.newName)),
            _ => throw new SqlParseException("Unsupported ALTER TABLE action."),
        };
        return new AlterTableStatement(Identifier(ctx.table), action);
    }

    /// <summary>ADD COLUMN with the constraints its column carries: they apply to the new column, as in CREATE
    /// TABLE.</summary>
    private static AddColumnAction BuildAddColumn(ColumnDefinitionContext ctx)
    {
        ColumnKeys keys = ColumnKeysOf(Identifier(ctx.name), ctx.columnConstraint());
        return new AddColumnAction(
            BuildColumnDefinition(ctx, ColumnStatement.AddColumn), keys.Reference, keys.Unique, keys.PrimaryKeyName);
    }

    /// <summary>The keys a column's own constraints declare, for CREATE TABLE, ADD COLUMN and ALTER COLUMN alike: its
    /// PRIMARY KEY constraints, a unique constraint per UNIQUE, and a foreign key per REFERENCES with where each sits
    /// in the statement's text. ADD COLUMN and ALTER COLUMN apply the first of each.</summary>
    private readonly record struct ColumnKeys(
        List<PrimaryKeyConstraintContext> PrimaryKeys,
        List<(UniqueConstraint Constraint, int Token)> Uniques,
        List<(ForeignKeyConstraint Constraint, int Token)> References)
    {
        public bool PrimaryKey => PrimaryKeys.Count > 0;
        public string? PrimaryKeyName => PrimaryKeys.FirstOrDefault()?.cname is { } name ? Identifier(name) : null;
        public UniqueConstraint? Unique => Uniques.FirstOrDefault().Constraint;
        public ForeignKeyConstraint? Reference => References.FirstOrDefault().Constraint;
    }

    private static ColumnKeys ColumnKeysOf(string name, ColumnConstraintContext[] constraints) =>
        new(
            constraints.OfType<PrimaryKeyConstraintContext>().ToList(),
            constraints.OfType<UniqueColumnConstraintContext>()
                .Select(u => (new UniqueConstraint(u.cname is null ? null : Identifier(u.cname), [name]),
                              u.Start.TokenIndex)).ToList(),
            constraints.OfType<ColumnReferencesConstraintContext>()
                .Select(r => (BuildColumnReferences(r, name), r.Start.TokenIndex)).ToList());

    private static AlterTableAction BuildAddConstraint(TableConstraintContext tc, string table) => tc switch
    {
        PrimaryKeyTableConstraintContext pk =>
            new AddPrimaryKeyAction(pk.name is null ? null : Identifier(pk.name), pk._columns.Select(Identifier).ToList()),
        UniqueTableConstraintContext uq =>
            new AddUniqueAction(new UniqueConstraint(uq.name is null ? null : Identifier(uq.name), uq._columns.Select(Identifier).ToList())),
        ForeignKeyTableConstraintContext fk => new AddForeignKeyAction(BuildForeignKey(fk)),
        CheckTableConstraintContext ck =>
            new AddCheckAction(new CheckConstraint(OptionalIdentifier(ck.name),
                CheckText(ck.checkBody(), table, OptionalIdentifier(ck.name)))),
        _ => throw new SqlParseException("Unsupported ALTER TABLE ADD CONSTRAINT."),
    };

    private static int? Size(DataTypeContext type) => SignedInteger(type.size);
    private static int? Scale(DataTypeContext type) => SignedInteger(type.scale);

    private static int? SignedInteger(SignedIntegerContext? value) =>
        value is null ? null : int.Parse(value.GetText(), CultureInfo.InvariantCulture);

    private static ForeignKeyConstraint BuildForeignKey(ForeignKeyTableConstraintContext ctx)
    {
        var columns = ctx._columns.Select(Identifier).ToList();
        var refColumns = ctx._refColumns.Select(Identifier).ToList();
        var (onUpdate, onDelete) = ReadForeignKeyActions(ctx.foreignKeyAction());
        return new ForeignKeyConstraint(
            ctx.name is null ? null : Identifier(ctx.name),
            columns,
            Identifier(ctx.refTable),
            refColumns,
            onDelete,
            onUpdate,
            NoIndex: ctx.noIndex is not null);
    }

    /// <summary>Builds a foreign key from a column-level REFERENCES constraint (child column = the
    /// column it follows). A column-level FK never carries the NO INDEX modifier.</summary>
    private static ForeignKeyConstraint BuildColumnReferences(ColumnReferencesConstraintContext ctx, string childColumn)
    {
        var refColumns = ctx._refColumns.Select(Identifier).ToList();
        var (onUpdate, onDelete) = ReadForeignKeyActions(ctx.foreignKeyAction());
        return new ForeignKeyConstraint(
            ctx.cname is null ? null : Identifier(ctx.cname),
            [childColumn],
            Identifier(ctx.refTable),
            refColumns,
            onDelete,
            onUpdate);
    }

    /// <summary>Reads the ON UPDATE / ON DELETE clauses in either order (each optional).</summary>
    private static (ReferentialAction OnUpdate, ReferentialAction OnDelete) ReadForeignKeyActions(
        IEnumerable<ForeignKeyActionContext> actions)
    {
        var onUpdate = ReferentialAction.NoAction;
        var onDelete = ReferentialAction.NoAction;
        foreach (ForeignKeyActionContext action in actions)
        {
            switch (action)
            {
                case OnUpdateActionContext u: onUpdate = ReferentialActionOf(u.referentialAction()); break;
                case OnDeleteActionContext d: onDelete = ReferentialActionOf(d.referentialAction()); break;
            }
        }
        return (onUpdate, onDelete);
    }

    private static ReferentialAction ReferentialActionOf(ReferentialActionContext? ctx) => ctx switch
    {
        CascadeActionContext => ReferentialAction.Cascade,
        SetNullActionContext => ReferentialAction.SetNull,
        SetDefaultActionContext => ReferentialAction.SetDefault,
        _ => ReferentialAction.NoAction, // null, NO ACTION, RESTRICT
    };

    private static ColumnDefinition BuildColumnDefinition(ColumnDefinitionContext ctx, ColumnStatement statement)
    {
        DataTypeContext type = ctx.dataType();
        int? size = Size(type);
        int? scale = Scale(type);

        string typeName = TypeName(type);

        bool compressed = ctx.columnConstraint().OfType<CompressionConstraintContext>().Any();
        bool primaryKey = ctx.columnConstraint().OfType<PrimaryKeyConstraintContext>().Any();
        // OriginalText, not GetText: the DEFAULT (a leading = included) and the calculated expression are stored
        // verbatim and re-read by whichever engine opens the file, so their spacing and quoting have to survive
        // the round trip through the parser. A default is re-parsed and evaluated when a column is omitted on insert.
        ColumnConstraints taken = ColumnConstraintsOf(ctx.columnConstraint(), statement);
        string? calculated = ctx.calculatedClause() is { } calc ? OriginalText(calc.expression()) : null;

        return new ColumnDefinition(
            Identifier(ctx.name), typeName, size, scale, taken.NotNull == true, primaryKey, taken.Default, compressed,
            calculated, IdentityOf(ctx.columnConstraint()), taken.RequiredFirst);
    }

    /// <summary>A column's IDENTITY attribute — the last one written, when there are several — or null. ACE takes
    /// it only straight after the type, NULL/NOT NULL or another IDENTITY: after DEFAULT, PRIMARY KEY or any
    /// other constraint it is a syntax error there (verified), so it is one here too.</summary>
    private static IdentitySpec? IdentityOf(IEnumerable<ColumnConstraintContext> constraints)
    {
        IdentitySpec? identity = null;
        bool afterOtherConstraint = false;
        foreach (ColumnConstraintContext constraint in constraints)
        {
            switch (constraint)
            {
                case IdentityConstraintContext id:
                    if (afterOtherConstraint)
                        throw new SqlParseException(
                            "Syntax error in field definition: IDENTITY must come before DEFAULT, PRIMARY KEY and the " +
                            "column's other constraints.");
                    identity = new IdentitySpec(SignedInteger(id.seed), SignedInteger(id.increment));
                    break;
                case NotNullConstraintContext or NullableConstraintContext:
                    break;
                default:
                    afterOtherConstraint = true;
                    break;
            }
        }
        return identity;
    }

    private static CreateIndexStatement BuildCreateIndex(CreateIndexStatementContext ctx)
    {
        var columns = ctx.indexColumn()
            .Select(ic => (Identifier(ic.col), Descending: ic.dir is { } d && d.Type == DESC))
            .ToList();
        IndexWithOption withOption = ctx.withOption() switch
        {
            WithPrimaryContext => IndexWithOption.Primary,
            WithDisallowNullContext => IndexWithOption.DisallowNull,
            WithIgnoreNullContext => IndexWithOption.IgnoreNull,
            _ => IndexWithOption.None,
        };
        return new CreateIndexStatement(
            Identifier(ctx.name), Identifier(ctx.table), ctx.unique is not null, columns, withOption);
    }

    private static CreateViewStatement BuildCreateView(CreateViewStatementContext ctx)
    {
        // A view takes no ORDER BY or INTO, where a procedure may (verified vs ACE) — a TOP is allowed, but not with an
        // ORDER BY.
        if (ctx.query.orderByClause() is not null || MakeTable(ctx.query) is not null)
            throw new NotSupportedException("Only simple SELECT queries are allowed in VIEWS.");

        var columns = ctx._columns.Select(Identifier).ToList();
        ViewDefinition definition = BuildViewDefinition(ctx.query);
        return new CreateViewStatement(Identifier(ctx.name), columns, definition, OriginalText(ctx.query),
            BuildQueryExpression(ctx.query));
    }

    private static SqlStatement BuildCreateProcedure(CreateProcedureStatementContext ctx)
    {
        var parameters = (ctx.procParamList()?.procParam() ?? [])
            .Select(p => new ProcedureParameter(
                ParamName(p), TypeName(p.dataType()), Size(p.dataType()), Scale(p.dataType()), StoredParamName(p)))
            .ToList();

        // A procedure body is a SELECT (stored as a parameterized query, like a view) or an action query
        // (CREATE TABLE / INSERT — stored byte-faithfully in their own MSysQueries shape).
        ProcedureBodyContext body = ctx.body;
        string name = Identifier(ctx.name);

        if (body.createTableStatement() is { } ddl)
        {
            // A data-definition query is stored as its verbatim text, with nothing decomposed — there is no
            // row for a parameter to reach, so one declared here could never bind.
            if (parameters.Count > 0)
                throw new NotSupportedException(
                    "Parameters on a data-definition procedure are not supported: its SQL is stored verbatim.");
            return new CreateActionProcedureStatement(
                name, ProcedureActionKind.DataDefinition, OriginalText(ddl), null, null);
        }
        if (body.insertStatement() is { } insert) return BuildAppendProcedure(name, insert, parameters);
        if (body.updateStatement() is { } update) return BuildUpdateProcedure(name, update, parameters);
        if (body.deleteStatement() is { } delete) return BuildDeleteProcedure(name, delete, parameters);
        if (body.transformStatement() is { } transform)
            return new CreateProcedureStatement(name, parameters, BuildCrosstabDefinition(transform), OriginalText(transform));

        QueryExpressionContext query = body.queryExpression();
        // A SELECT with an INTO is a make-table query — an action query that stores its target on the action
        // row — not a view of the SELECT.
        if (MakeTable(query) is { } makeTable)
            return new CreateActionProcedureStatement(
                name, ProcedureActionKind.MakeTable, null, Identifier(makeTable.into), null,
                BuildViewDefinition(query), null, parameters, OwnerAccess(query),
                makeTable.intoDatabase is { } into ? BuildExternalDatabase(into) : null);

        ViewDefinition definition = query.setOperator().Length > 0 ? BuildUnionDefinition(query) : BuildViewDefinition(query);
        return new CreateProcedureStatement(name, parameters, definition, OriginalText(query));
    }

    /// <summary>A UNION body as ACE stores it (verified): two segments, each verbatim — the text before the query's
    /// last set operator and the term after it, so <c>A UNION B UNION ALL C</c> is <c>A UNION B </c> and <c>C</c> —
    /// and whether that last operator drops duplicates. Its ORDER BY and a WITH OWNERACCESS OPTION ending it are the
    /// whole query's, stored as a SELECT's are; one ending an earlier SELECT stays in that segment's text.</summary>
    private static ViewDefinition BuildUnionDefinition(QueryExpressionContext ctx)
    {
        // ACE has no INTERSECT or EXCEPT to store, and no paging: a stored query has nowhere to keep either.
        if (ctx.setOperator().Any(o => o.UNION() is null))
            throw new NotSupportedException("A stored query combines SELECTs with UNION only.");
        if (ctx.offsetFetchClause() is not null)
            throw new NotSupportedException("A stored UNION query cannot store OFFSET or FETCH.");

        SetOperatorContext last = ctx.setOperator()[^1];
        QueryTermContext lastTerm = ctx.queryTerm()[^1];
        Antlr4.Runtime.ICharStream text = ctx.Start.InputStream;
        string first = text.GetText(Antlr4.Runtime.Misc.Interval.Of(ctx.Start.StartIndex, last.Start.StartIndex - 1));
        string second = lastTerm is SelectTermContext s && s.querySpecification().ownerAccessOption() is { } option
            ? text.GetText(Antlr4.Runtime.Misc.Interval.Of(lastTerm.Start.StartIndex, option.Start.StartIndex - 1)).TrimEnd()
            : OriginalText(lastTerm);

        return new ViewDefinition(last.ALL() is null, Columns: [],
            [new ViewSource(null, null, first), new ViewSource(null, null, second)], Joins: [], Where: null,
            GroupBy: [], Having: null, ViewOrderBys(ctx.orderByClause()), Top: null, OwnerAccess: OwnerAccess(ctx), Union: true);
    }

    /// <summary>A crosstab body: its SELECT decomposed as a view's is, and the TRANSFORM value and PIVOT beside it.
    /// It is checked as running it is checked, so what cannot run is not stored either.</summary>
    private static ViewDefinition BuildCrosstabDefinition(TransformStatementContext ctx)
    {
        _ = BuildTransform(ctx);
        return ViewDefinitionOf(ctx.select, ctx.orderByClause(), ctx.ownerAccessOption() is not null) with
        {
            Crosstab = new ViewCrosstab(OriginalText(ctx.value), OptionalIdentifier(ctx.valueAlias),
                OriginalText(PivotField(ctx)), OriginalText(ctx.pivot)),
        };
    }

    /// <summary>A stored query's ORDER BY keys: they come off the query expression, not a SELECT, since they order
    /// the query's result.</summary>
    private static List<ViewOrderBy> ViewOrderBys(OrderByClauseContext? orderBy) =>
        orderBy is { } ob
            ? ob.orderByItem().Select(i => new ViewOrderBy(OriginalText(i.expression()), i.dir?.Type == DESC)).ToList()
            : [];

    /// <summary>The SELECT of a <c>SELECT … INTO t</c> body, which names the table it writes into, or null for an
    /// ordinary SELECT.</summary>
    private static QuerySpecificationContext? MakeTable(QueryExpressionContext ctx) =>
        ctx.setOperator().Length == 0 && ctx.queryTerm(0) is SelectTermContext term && term.querySpecification().into is not null
            ? term.querySpecification()
            : null;

    private static CreateActionProcedureStatement BuildAppendProcedure(
        string name, InsertStatementContext insert, IReadOnlyList<ProcedureParameter> parameters)
    {
        var columns = insert._columns;
        // An IN externaldatabase goes on the operation row, as a make-table's does (verified vs ACE).
        ExternalDatabase? target = insert.targetDatabase is { } external ? BuildExternalDatabase(external) : null;

        // The multiple-record form: the values come from a SELECT, which is stored as the query's own source
        // — the same table / join / where rows a view stores — with each column row naming what it reads.
        RowValuesContext[]? rows = InsertValues(insert);
        if (rows is null && insert.source is { } source)
        {
            ViewDefinition body = BuildViewDefinition(source);

            // Without a column list the SELECT is stored as a view's is, each value under its output name — its alias,
            // or the column's own name — and SELECT * as no columns at all; ACE fills the target columns by those
            // names (verified). ACE refuses a value with no name of its own to go by.
            if (columns.Count == 0)
            {
                SelectItemContext[] items = [.. ((SelectTermContext)source.queryTerm(0)).querySpecification().selectList().selectItem()
                    .Where(i => i is not StarSelectItemContext)];
                var named = body.Columns.Select((column, i) => BuildSelectItem(items[i]) is var item
                            && (item.Alias ?? (item.Value as ColumnReference)?.Column) is { } outputName
                        ? column with { Alias = outputName }
                        : throw new SqlParseException($"An INSERT without a column list needs a name for '{column.Expression}' to fill a column by."))
                        .ToList();
                return new CreateActionProcedureStatement(
                    name, ProcedureActionKind.Append, null, Identifier(insert.table), null, body with { Columns = named }, null,
                    parameters, OwnerAccess(source), target);
            }
            if (body.Columns.Count != columns.Count)
                throw new SqlParseException(
                    $"INSERT lists {columns.Count} columns but its SELECT returns {body.Columns.Count}.");

            var sourced = columns
                .Select((col, i) => new AppendColumn(Identifier(col), body.Columns[i].Expression))
                .ToList();
            return new CreateActionProcedureStatement(
                name, ProcedureActionKind.Append, null, Identifier(insert.table), sourced, body, null, parameters,
                OwnerAccess(source), target);
        }

        // A stored append query keeps its columns and values as text pairs, which has room for exactly one
        // row — so a multi-row table value constructor cannot be stored as a procedure even though it is
        // perfectly valid in a plain INSERT.
        if (rows is null || rows.Length != 1)
            throw new NotSupportedException(
                "An INSERT procedure body must supply exactly one VALUES row.");

        // Each value is stored as its original text, so an explicit DEFAULT has nothing to store — it is a
        // marker rather than an expression. Rejected here for the same reason a multi-row constructor is.
        var rowValues = rows[0].rowValue();
        if (rowValues.Any(v => v.DEFAULT() is not null))
            throw new NotSupportedException(
                "An INSERT procedure body cannot use DEFAULT as a value.");

        var values = rowValues.Select(v => v.expression()).ToArray();
        if (columns.Count > 0 && columns.Count != values.Length)
            throw new SqlParseException(
                $"INSERT lists {columns.Count} columns but {values.Length} values.");

        // Without a column list each value is stored with no target column, and fills the table's in order — so a
        // count the table does not have is refused when the query runs, not here (verified vs ACE).
        var appendColumns = values
            .Select((value, i) => new AppendColumn(columns.Count > 0 ? Identifier(columns[i]) : null, OriginalText(value)))
            .ToList();
        return new CreateActionProcedureStatement(
            name, ProcedureActionKind.Append, null, Identifier(insert.table), appendColumns,
            null, null, parameters, insert.source is { } query && OwnerAccess(query), target);
    }

    /// <summary>An UPDATE body: its sources and WHERE are stored exactly as a view's are, and each SET
    /// assignment becomes a column row naming its target (qualified, over a join) and holding the new
    /// value's verbatim text.</summary>
    private static CreateActionProcedureStatement BuildUpdateProcedure(
        string name, UpdateStatementContext update, IReadOnlyList<ProcedureParameter> parameters)
    {
        // ACE stores the target unquoted whatever was written — `My T.My Col`, `od.Discount` (verified).
        var assignments = update.assignment()
            .Select(a => new AppendColumn(BuildColumn(a.target).QualifiedName, OriginalText(a.expression())))
            .ToList();
        return new CreateActionProcedureStatement(
            name, ProcedureActionKind.Update, null, null, assignments,
            ActionBody(update.tableSource(), update.whereClause()), null, parameters,
            update.ownerAccessOption() is not null);
    }

    /// <summary>A DELETE body: its sources and WHERE, plus each <c>table.*</c> or column the statement names as its
    /// target — which Access stores as written, and omits entirely for a bare <c>DELETE FROM</c>.</summary>
    private static CreateActionProcedureStatement BuildDeleteProcedure(
        string name, DeleteStatementContext delete, IReadOnlyList<ProcedureParameter> parameters)
    {
        List<string> target = [.. delete.deleteItem().Select(i => i.table is { } t ? $"{Identifier(t)}.*" : OriginalText(i))];
        return new CreateActionProcedureStatement(
            name, ProcedureActionKind.Delete, null, null, null,
            ActionBody(delete.tableSource(), delete.whereClause()), target, parameters,
            delete.ownerAccessOption() is not null);
    }

    /// <summary>The sources, joins and WHERE of an UPDATE or DELETE body, in the shape a view stores them —
    /// they carry no output columns of their own.</summary>
    private static ViewDefinition ActionBody(TableSourceContext[] sources, WhereClauseContext? where)
    {
        var tables = new List<ViewSource>();
        var joins = new List<ViewJoin>();
        foreach (TableSourceContext ts in sources) CollectSources(ts, tables, joins);

        return new ViewDefinition(
            Distinct: false, Columns: [], tables, joins,
            where is null ? null : OriginalText(where.expression()),
            GroupBy: [], Having: null, OrderBy: [], Top: null);
    }

    /// <summary>A declared parameter's name, with any leading <c>@</c> stripped — Access stores the bare
    /// name (e.g. <c>@Beginning_Date</c> is stored as <c>Beginning_Date</c>). A chain naming a form control is
    /// one name, as <see cref="ChainName"/> spells it.</summary>
    private static string ParamName(ProcParamContext p) => p.pname.PARAM() is { } at
        ? at.GetText().TrimStart('@')
        : ChainName(p.pname.columnRef());

    /// <summary>A declared parameter's name as Access stores it: a name written in brackets keeps them
    /// (verified vs ACE: <c>[@firstName]</c> is stored as <c>[@firstName]</c>, and a form control as
    /// <c>[Forms]![f]![c]</c>), anything else as <see cref="ParamName"/> reads it.</summary>
    private static string StoredParamName(ProcParamContext p) =>
        p.pname.columnRef()?.GetText() is ['[', ..] bracketed ? bracketed : ParamName(p);

    /// <summary>The declared type name of a data type — up to three words (e.g. "national character varying")
    /// joined by single spaces.</summary>
    private static string TypeName(DataTypeContext type) => string.Join(' ',
        new[] { type.identityType is null ? null : "IDENTITY" }
            .Concat(new[] { type.typeName, type.extra, type.extra2 }.Where(t => t is not null).Select(Identifier))
            .Where(t => t is not null));

    // ---- PARAMETERS-clause lowering: references to a declared parameter become parameters ----

    private static SqlStatement LowerParameters(SqlStatement s, HashSet<string> names) => s switch
    {
        SelectStatement sel => LowerSelect(sel, names),
        SetOperationStatement set => set with
        {
            Left = LowerParameters(set.Left, names),
            Right = LowerParameters(set.Right, names),
        },
        InsertStatement ins => ins with
        {
            Rows = ins.Rows
                .Select(r => (IReadOnlyList<Expression>)r.Select(e => LowerExpr(e, names)).ToList())
                .ToList(),
            // The multiple-record form's source is a query in its own right, so a declared parameter can
            // appear in its WHERE just as it can in a VALUES list.
            Source = ins.Source is null ? null : LowerParameters(ins.Source, names),
        },
        // An action query declares parameters exactly as a SELECT does, and Access stores UPDATE and DELETE
        // ones — a stored `UPDATE t SET c = pValue WHERE k = pKey` reads back through here.
        UpdateStatement upd => upd with
        {
            From = LowerFrom(upd.From, names)!,
            Assignments = upd.Assignments.Select(a => a with { Value = LowerExpr(a.Value, names) }).ToList(),
            Where = upd.Where is null ? null : LowerExpr(upd.Where, names),
        },
        DeleteStatement del => del with
        {
            From = LowerFrom(del.From, names)!,
            Where = del.Where is null ? null : LowerExpr(del.Where, names),
        },
        // A crosstab declares them as its SELECT does (verified vs ACE: PARAMETERS y SHORT; TRANSFORM … WHERE … = y).
        TransformStatement transform => transform with
        {
            Value = LowerExpr(transform.Value, names),
            Select = LowerSelect(transform.Select, names),
            Pivot = LowerExpr(transform.Pivot, names),
        },
        _ => s,
    };

    private static SelectStatement LowerSelect(SelectStatement sel, HashSet<string> names) => sel with
    {
        // A column that lowers to a parameter keeps the name it had as a column: its last part, unless a bang
        // named it already (verified vs ACE: with PARAMETERS Forms!x, a bare Forms.x is named x; Forms!f.c is c).
        Projection = sel.Projection.Select(i => LowerExpr(i.Value, names) is var value && i.Value is ColumnReference c
                && value is ParameterExpression
            ? i with { Value = value, Alias = i.Alias ?? c.Column[(c.Column.LastIndexOf('!') + 1)..] }
            : i with { Value = value }).ToList(),
        From = LowerFrom(sel.From, names),
        Where = sel.Where is null ? null : LowerExpr(sel.Where, names),
        GroupBy = sel.GroupBy.Select(e => LowerExpr(e, names)).ToList(),
        Having = sel.Having is null ? null : LowerExpr(sel.Having, names),
        OrderBy = sel.OrderBy.Select(o => o with { Value = LowerExpr(o.Value, names) }).ToList(),
    };

    private static TableReference? LowerFrom(TableReference? t, HashSet<string> names) => t switch
    {
        null => null, // FROM-less SELECT
        JoinTable j => j with
        {
            Left = LowerFrom(j.Left, names)!,   // a join always has both sides
            Right = LowerFrom(j.Right, names)!,
            On = j.On is null ? null : LowerExpr(j.On, names),
        },
        SubqueryTable sub => sub with { Query = LowerParameters(sub.Query, names) },
        _ => t,
    };

    private static Expression LowerExpr(Expression e, HashSet<string> names) => e switch
    {
        ColumnReference { Table: null, Column: var c } when names.Contains(c) => new ParameterExpression(c),
        // A two-part form control (Forms!ctl) reads as a table and a column. Its declaration still wins over a real
        // column of that name (verified vs ACE: with PARAMETERS Customers!City Long, Customers!City is the parameter).
        ColumnReference { Table: { } t, Column: var c } when names.Contains($"{t}!{c}") => new ParameterExpression($"{t}!{c}"),
        // A window function lowers like any other call — arguments AND the OVER clause, since a PARAMETERS name
        // can appear in a PARTITION BY or ORDER BY expression just as readily as in an argument.
        WindowFunction w => w with
        {
            Arguments = w.Arguments.Select(a => LowerExpr(a, names)).ToList(),
            Filter = w.Filter is null ? null : LowerExpr(w.Filter, names),
            Over = w.Over with
            {
                PartitionBy = w.Over.PartitionBy.Select(p => LowerExpr(p, names)).ToList(),
                OrderBy = w.Over.OrderBy.Select(o => o with { Value = LowerExpr(o.Value, names) }).ToList(),
                Frame = w.Over.Frame is { } frame
                    ? frame with { Start = LowerBound(frame.Start, names), End = LowerBound(frame.End, names) }
                    : null,
            },
        },
        // LowerParameters, not LowerSelect: a subquery may be a set operation or a table value constructor.
        ScalarSubquery s => new ScalarSubquery(LowerParameters(s.Query, names)),
        ExistsExpression x => new ExistsExpression(LowerParameters(x.Query, names)),
        InSubqueryExpression i => i with { Value = LowerExpr(i.Value, names), Query = LowerParameters(i.Query, names) },
        _ => e.MapOperands(o => LowerExpr(o, names)),
    };

    private static FrameBound LowerBound(FrameBound bound, HashSet<string> names) =>
        bound.Offset is null ? bound : bound with { Offset = LowerExpr(bound.Offset, names) };

    /// <summary>Decomposes a view's "simple SELECT" into the columns/tables/joins/where/group-by/having
    /// Access stores as MSysQueries rows. Rejects what we can't decompose into them: a UNION (which Access
    /// stores as segment rows instead) and a parenthesised query.</summary>
    private static ViewDefinition BuildViewDefinition(QueryExpressionContext ctx)
    {
        if (ctx.setOperator().Length > 0)
            throw new NotSupportedException("Unions not allowed in a subquery.");   // ACE's message (verified)
        // TABLE t is SELECT * FROM t, and ACE stores it so (verified).
        if (ctx.queryTerm(0) is TableTermContext table)
            return new ViewDefinition(Distinct: false, Columns: [], [new ViewSource(Identifier(table.table), null)], Joins: [],
                Where: null, GroupBy: [], Having: null, ViewOrderBys(ctx.orderByClause()), Top: null,
                OwnerAccess: OwnerAccess(ctx), AllFields: true);
        if (ctx.queryTerm(0) is not SelectTermContext term)
            throw new NotSupportedException("A parenthesised query is not a valid (simple) view.");

        // A stored TOP has no WITH TIES of its own: it is ACE's TOP, which always keeps the ties, while LibRed reads
        // it back as a plain one. So neither reading can be stored faithfully.
        if (term.querySpecification().topClause()?.ties is not null || ctx.offsetFetchClause()?.ties is not null)
            throw new NotSupportedException("A view cannot store TOP … WITH TIES.");
        return ViewDefinitionOf(term.querySpecification(), ctx.orderByClause(), OwnerAccess(ctx));
    }

    /// <summary>One SELECT decomposed into the rows Access stores for it, with the ORDER BY and WITH OWNERACCESS
    /// OPTION its statement gives it — a query expression's own, or a crosstab's.</summary>
    private static ViewDefinition ViewDefinitionOf(QuerySpecificationContext select, OrderByClauseContext? orderBy, bool ownerAccess)
    {
        // Checked as running it is checked, so what cannot run is not stored either.
        _ = BuildQuerySpecification(select);
        var groupBy = select.groupByClause() is { } g
            ? g.expression().Select(OriginalText).ToList() : (IReadOnlyList<string>)[];
        // The group filter of a "totals" query, stored verbatim in its own row alongside the GROUP BY ones.
        string? having = select.havingClause() is { } h ? OriginalText(h.expression()) : null;
        // A stored view can only carry a literal TOP (Access stores it as text); reject a parameterized one.
        int? top = select.topClause() is { } t
            ? BuildTop(t) is LiteralExpression { Value: int n }
                ? n
                : throw new NotSupportedException("A view's TOP must be a literal integer.")
            : null;

        // Output columns; a qualified star stays "Table.*". A bare * is no column of its own but the query's
        // output-all-fields option, beside whatever columns the list names too (verified vs ACE).
        SelectItemContext[] items = select.selectList().selectItem();
        var columns = items.Where(i => i is not StarSelectItemContext).Select(BuildViewColumn).ToList();

        // Flatten the FROM into a flat list of source tables and joins, descending through any parenthesised
        // join groups (Access stores them flat — one Attribute=5 per table, one Attribute=7 per join). A
        // body with no FROM at all (`SELECT 1 AS n`) is a query Access stores and runs, and it stores it the
        // same way minus the table rows — so it decomposes to no sources rather than being rejected.
        var tables = new List<ViewSource>();
        var joins = new List<ViewJoin>();
        foreach (TableSourceContext ts in select.fromClause()?.tableSource() ?? [])
            CollectSources(ts, tables, joins);

        string? where = select.whereClause() is { } w ? OriginalText(w.expression()) : null;
        return new ViewDefinition(select.predicate?.DISTINCT() is not null, columns, tables, joins, where, groupBy, having, ViewOrderBys(orderBy), top,
            TopPercent: select.topClause()?.percent is not null, OwnerAccess: ownerAccess,
            Database: select.fromClause()?.externalDatabase() is { } external ? BuildExternalDatabase(external) : null,
            AllFields: items.Any(i => i is StarSelectItemContext), DistinctRow: select.predicate?.DISTINCTROW() is not null);
    }

    /// <summary>Whether a query declares WITH OWNERACCESS OPTION — after its ORDER BY, or at the end of its last
    /// SELECT, as ACE takes it either way. ACE reads a query's ORDER BY as part of its last SELECT, so the option
    /// ending that SELECT cannot come before the ORDER BY, nor be written again after it (verified); both are
    /// refused here. One ending an earlier SELECT of a UNION is that SELECT's: ACE keeps it in the stored segment's
    /// text, not as the query's option (verified).</summary>
    private static bool OwnerAccess(QueryExpressionContext ctx)
    {
        bool ending = ctx.queryTerm()[^1] is SelectTermContext last && last.querySpecification().ownerAccessOption() is not null;
        if (ending && (ctx.orderByClause() is not null || ctx.offsetFetchClause() is not null || ctx.ownerAccessOption() is not null))
            throw new SqlParseException("WITH OWNERACCESS OPTION ends a query: it comes after the query's ORDER BY, and once.");
        return ending || ctx.ownerAccessOption() is not null;
    }

    private static void CollectSources(TableSourceContext ts, List<ViewSource> tables, List<ViewJoin> joins)
    {
        CollectPrimary(ts.tablePrimary(), tables, joins);
        foreach (JoinClauseContext jc in ts.joinClause())
        {
            switch (jc)
            {
                case ConditionalJoinContext c:
                    CollectPrimary(c.tablePrimary(), tables, joins);
                    // Access records the join by the two tables named in its condition (Name1/Name2), not the
                    // structural left/right (which for a nested group is a whole subtree).
                    (string left, string right) = JoinSides(c.expression());
                    joins.Add(new ViewJoin(ViewJoinKindOf(c.joinType()), OriginalText(c.expression()), left, right));
                    break;

                // A CROSS JOIN contributes a source and no join: Access has no CROSS JOIN keyword and records
                // joins by their condition, so a cartesian product is stored exactly as the comma form is —
                // another table with nothing joining it. The two spellings decompose identically.
                case CrossJoinContext x:
                    CollectPrimary(x.tablePrimary(), tables, joins);
                    break;

                default:
                    throw new SqlParseException($"Unsupported join in a view: {jc.GetText()}");
            }
        }
    }

    private static void CollectPrimary(TablePrimaryContext tp, List<ViewSource> tables, List<ViewJoin> joins)
    {
        if (tp is ParenJoinPrimaryContext p)
            CollectSources(p.tableSource(), tables, joins); // a parenthesised join group flattens in place
        else
            tables.Add(BuildViewSource(tp).Source);
    }

    /// <summary>The two table qualifiers of a join condition (<c>T1.c = T2.c</c>) — the first two distinct
    /// column qualifiers, in order — which Access stores as the join's Name1/Name2.</summary>
    private static (string Left, string Right) JoinSides(ExpressionContext condition)
    {
        var qualifiers = new List<string>();
        void Walk(Expression e)
        {
            if (e is ColumnReference { Table: { } q })
            {
                if (!qualifiers.Contains(q)) qualifiers.Add(q);
                return;
            }
            foreach (Expression operand in e.Operands() ?? [])
                Walk(operand);
        }
        Walk(BuildExpression(condition));
        return (qualifiers.ElementAtOrDefault(0) ?? "", qualifiers.ElementAtOrDefault(1) ?? "");
    }

    private static ViewColumn BuildViewColumn(SelectItemContext ctx) => ctx switch
    {
        ExpressionSelectItemContext e => new ViewColumn(OriginalText(e.expression()), OptionalIdentifier(e.alias)),
        _ => new ViewColumn(OriginalText(ctx), null), // qualified star: "Table.*"
    };

    /// <summary>A view FROM source and the alias other clauses reference it by. A named table uses its
    /// name as the alias when unaliased; a derived table (subquery) stores its verbatim inner SQL and
    /// requires an explicit alias (as Access does).</summary>
    private static (ViewSource Source, string Alias) BuildViewSource(TablePrimaryContext ctx)
    {
        switch (ctx)
        {
            case NamedTablePrimaryContext n:
                string alias = n.alias is null ? Identifier(n.table) : Identifier(n.alias);
                return (new ViewSource(Identifier(n.table), n.alias is null ? null : Identifier(n.alias)), alias);
            case SubqueryPrimaryContext s when s.derivedColumns() is not null:
                // Access stores a derived source as its query text alone, and ACE has no column-list syntax.
                throw new NotSupportedException("A view cannot store a derived table's column list.");
            case SubqueryPrimaryContext s when s.alias is not null:
                string subAlias = Identifier(s.alias);
                return (new ViewSource(Table: null, subAlias, OriginalText(s.queryExpression())), subAlias);
            case SubqueryPrimaryContext:
                throw new NotSupportedException("A derived-table source in a view requires an alias.");
            default:
                throw new NotSupportedException($"Unsupported view FROM source: {ctx.GetText()}");
        }
    }

    private static ViewJoinKind ViewJoinKindOf(JoinTypeContext ctx) => ctx switch
    {
        LeftJoinContext => ViewJoinKind.Left,
        RightJoinContext => ViewJoinKind.Right,
        // A view is stored in Access's own query format, which has no full outer join to encode - so unlike a
        // FULL JOIN executed directly, this one cannot be represented on disk. Refuse rather than silently
        // storing the INNER the fall-through would otherwise pick.
        FullJoinContext => throw new NotSupportedException(
            "A FULL JOIN cannot be stored in a view: a stored query has no representation for it."),
        _ => ViewJoinKind.Inner,
    };

    private static InsertStatement BuildInsert(InsertStatementContext ctx)
    {
        string table = Identifier(ctx.table);
        if (ctx.DEFAULT() is not null)
            return new InsertStatement(table, [], [(IReadOnlyList<Expression>)[]], DefaultValues: true);

        var columns = ctx._columns.Select(Identifier).ToList();
        ExternalDatabase? database = ctx.targetDatabase is { } external ? BuildExternalDatabase(external) : null;

        // A table value constructor: one or more parenthesised rows. The AST and executor were already
        // row-list shaped, so a multi-row insert needs nothing beyond handing them every row.
        if (InsertValues(ctx) is { } values)
        {
            var rows = values
                .Select(r => (IReadOnlyList<Expression>)r.rowValue().Select(BuildRowValue).ToList())
                .ToList();
            return new InsertStatement(table, columns, rows, TableDatabase: database);
        }

        // The multiple-record form: the rows come from a query rather than a VALUES list.
        return new InsertStatement(table, columns, [], Source: BuildQueryExpression(ctx.source), TableDatabase: database);
    }

    /// <summary>The rows of an INSERT's VALUES list — a source that is one table value constructor and nothing
    /// more — or null when the source is a query. The grammar has the single-record form only as a query term (see
    /// insertStatement), so this is where the two forms part: a constructor inside a set operation, or with an
    /// ordering, is a query like any other.</summary>
    private static RowValuesContext[]? InsertValues(InsertStatementContext ctx) =>
        ctx.source is { } source && source.setOperator().Length == 0
        && source.orderByClause() is null && source.offsetFetchClause() is null
        && source.queryTerm(0) is ValuesTermContext values
            ? values.rowValues()
            : null;

    /// <summary>One row value of a table value constructor: the <c>DEFAULT</c> keyword, or any expression
    /// (which covers the NULL the standard lists separately, since NULL is already a literal).</summary>
    private static Expression BuildRowValue(RowValueContext ctx)
        => ctx.DEFAULT() is not null ? new DefaultValueExpression() : BuildExpression(ctx.expression());

    private static SqlStatement BuildQueryExpression(QueryExpressionContext ctx)
    {
        QueryTermContext[] terms = ctx.queryTerm();
        SetOperatorContext[] operators = ctx.setOperator();
        _ = OwnerAccess(ctx); // accepted and acted on by nothing, but refused where ACE refuses it

        // The ordering and paging of the WHOLE expression — the grammar admits them here and nowhere else, so
        // there is nothing to disentangle: a leading TOP sits on its operand's own querySpecification, a FETCH
        // sits here, and the two can no longer be mistaken for each other.
        List<OrderByItem> orderBy = ctx.orderByClause() is { } ob
            ? ob.orderByItem().Select(BuildOrderByItem).ToList()
            : [];
        Expression? top = null, offset = null;
        bool ties = false;
        if (ctx.offsetFetchClause() is { } paging)
        {
            offset = paging.offset is { } off ? BuildExpression(off) : null;
            top = paging.limit is { } lim ? BuildExpression(lim) : null;
            ties = paging.ties is not null;
        }
        bool ordered = orderBy.Count > 0 || top is not null || offset is not null;

        if (operators.Length == 0)
        {
            SqlStatement single = BuildQueryTerm(terms[0]);
            // A single term folds the clauses back into it, so an ordinary `SELECT … ORDER BY x` builds exactly
            // the AST it always did and nothing downstream sees this restructuring at all. A FETCH takes the place
            // of the SELECT's own TOP, WITH TIES and all.
            return ordered && single is SelectStatement s
                ? s with { OrderBy = orderBy, Top = top ?? s.Top, Offset = offset, WithTies = top is null ? s.WithTies : ties }
                : single;
        }

        // A long chain of one associative operator — e.g. EF's 5000-way `UNION ALL` for a huge primitive
        // collection — must be built as a *balanced* tree. A left-nested tree is O(n) deep, and the binder,
        // planner and executor all recurse over it (plus the runtime nested LINQ Concat), overflowing the stack
        // (an uncatchable StackOverflowException that kills the process). Balancing makes every walk O(log n).
        // Set operators are left-associative, so this is only sound when every operator is the same and
        // associative (UNION / UNION ALL / INTERSECT — EXCEPT is not); mixed/EXCEPT chains left-fold as before
        // (they are correct that way and never occur thousands deep).
        var operands = new SqlStatement[terms.Length];
        for (int i = 0; i < terms.Length; i++)
            operands[i] = BuildQueryTerm(terms[i]);

        SetOperator first = SetOperatorOf(operators[0]);
        SetOperationStatement result;
        if (IsAssociative(first) && operators.All(o => SetOperatorOf(o) == first))
        {
            result = (SetOperationStatement)BuildBalanced(operands, first, 0, operands.Length - 1);
        }
        else
        {
            result = new SetOperationStatement(operands[0], SetOperatorOf(operators[0]), operands[1]);
            for (int i = 1; i < operators.Length; i++)
                result = new SetOperationStatement(result, SetOperatorOf(operators[i]), operands[i + 1]);
        }

        // Only the outermost node carries them: the ordering is the expression's, not that of any inner pair.
        return ordered ? result with { OrderBy = orderBy, Top = top, Offset = offset, WithTies = ties } : result;
    }


    // UNION / UNION ALL / INTERSECT are associative (can be regrouped); EXCEPT is not.
    private static bool IsAssociative(SetOperator op) =>
        op is SetOperator.Union or SetOperator.UnionAll or SetOperator.Intersect;

    // Builds a balanced binary set-operation tree over operands[lo..hi] — O(log n) depth, preserving the
    // left-to-right operand order (so UNION ALL row order is unchanged).
    private static SqlStatement BuildBalanced(SqlStatement[] operands, SetOperator op, int lo, int hi)
    {
        if (lo == hi)
            return operands[lo];
        int mid = lo + (hi - lo) / 2;
        return new SetOperationStatement(
            BuildBalanced(operands, op, lo, mid), op, BuildBalanced(operands, op, mid + 1, hi));
    }

    /// <summary>A set-operation operand: a SELECT, or a parenthesised (possibly nested) query expression.</summary>
    private static SqlStatement BuildQueryTerm(QueryTermContext ctx) => ctx switch
    {
        SelectTermContext s => BuildQuerySpecification(s.querySpecification()),
        ParenTermContext p => BuildQueryExpression(p.queryExpression()),
        ValuesTermContext v => BuildValuesQuery(v),
        TableTermContext t => new SelectStatement([], IsSelectStar: true, new NamedTable(Identifier(t.table), null), null, [], null, [], null),
        _ => throw new SqlParseException($"Unsupported query term: {ctx.GetText()}"),
    };

    /// <summary>A table value constructor used as a query. Every row must be the same width, and DEFAULT is
    /// rejected: it means "the column's default", which only has a meaning when there is a target column —
    /// so the standard allows it in an INSERT alone.</summary>
    private static ValuesStatement BuildValuesQuery(ValuesTermContext ctx)
    {
        var rows = new List<IReadOnlyList<Expression>>();
        foreach (RowValuesContext row in ctx.rowValues())
        {
            var values = new List<Expression>();
            foreach (RowValueContext value in row.rowValue())
            {
                if (value.DEFAULT() is not null)
                    throw new SqlParseException("DEFAULT is only allowed in an INSERT's VALUES clause.");
                values.Add(BuildExpression(value.expression()));
            }

            if (rows.Count > 0 && values.Count != rows[0].Count)
                throw new SqlParseException(
                    $"VALUES rows must all have the same number of values ({rows[0].Count} then {values.Count}).");

            rows.Add(values);
        }

        return new ValuesStatement(rows);
    }

    private static SetOperator SetOperatorOf(SetOperatorContext ctx)
    {
        if (ctx.INTERSECT() != null) return SetOperator.Intersect;
        if (ctx.EXCEPT() != null) return SetOperator.Except;
        return ctx.ALL() != null ? SetOperator.UnionAll : SetOperator.Union;
    }

    /// <summary>The standard's &lt;query specification&gt;: an order-less SELECT. ORDER BY and OFFSET/FETCH are
    /// not part of it — the grammar puts them on the enclosing <c>queryExpression</c>, and
    /// <see cref="BuildQueryExpression"/> folds them back onto this statement when there is no set operation for
    /// them to belong to.</summary>
    private static SelectStatement BuildQuerySpecification(QuerySpecificationContext ctx)
    {
        // A lone * is every column, as it always was; a * among other items is one of them (see StarSelectItem).
        SelectItemContext[] items = ctx.selectList().selectItem();
        bool star = items is [StarSelectItemContext];
        var projection = star
            ? (IReadOnlyList<SelectItem>)[]
            : items.Select(BuildSelectItem).ToList();

        TableReference? from = ctx.fromClause() is { } fc ? BuildFrom(fc) : null;
        Expression? where = ctx.whereClause() is { } w ? BuildExpression(w.expression()) : null;
        var groupBy = ctx.groupByClause() is { } g
            ? g.expression().Select(BuildExpression).ToList()
            : (IReadOnlyList<Expression>)[];
        Expression? having = ctx.havingClause() is { } h ? BuildExpression(h.expression()) : null;
        Expression? top = ctx.topClause() is { } t ? BuildTop(t) : null;
        bool topPercent = ctx.topClause()?.percent is not null;

        var predicate = ctx.predicate;

        return new SelectStatement(projection, star, from, where, groupBy, having, OrderBy: [], top,
            Distinct: predicate?.DISTINCT() is not null,
            DistinctRow: predicate?.DISTINCTROW() is not null,
            TopPercent: topPercent,
            Into: ctx.into is null ? null : Identifier(ctx.into),
            WithTies: ctx.topClause()?.ties is not null,
            IntoDatabase: ctx.intoDatabase is { } database ? BuildExternalDatabase(database) : null);
    }

    /// <summary>An <c>IN externaldatabase</c> as written. ACE refuses an empty database type, and an empty path with
    /// nothing after it to name the file (verified: "Syntax error in FROM clause.").</summary>
    private static ExternalDatabase BuildExternalDatabase(ExternalDatabaseContext ctx)
    {
        string path = Unquote(ctx.path.Text);
        string? connect = ctx.type is { } type ? Unquote(type.Text)
            : ctx.connect is { } bracketed ? bracketed.Text[1..^1]
            : null;
        if (connect is "" || path.Length == 0 && connect is null)
            throw new SqlParseException("Syntax error in FROM clause.");
        return new ExternalDatabase(path.Length == 0 ? null : path, connect);
    }

    /// <summary>The TOP count expression: a single operand, or a left-associative +/- chain of them (each
    /// operand a literal, a parameter, or a parenthesised expression). Evaluated at execution.</summary>
    private static Expression BuildTop(TopClauseContext ctx)
    {
        Expression Operand(TopOperandContext o) =>
            o.INTEGER_LITERAL() is { } lit ? new LiteralExpression(ParseInteger(lit.GetText()))
            : o.PARAM() is { } p ? new ParameterExpression(p.GetText())
            : BuildExpression(o.expression());

        var operands = ctx.topOperand();
        Expression result = Operand(operands[0]);
        var ops = ctx.children.OfType<Antlr4.Runtime.Tree.ITerminalNode>()
            .Where(t => t.Symbol.Type is PLUS or MINUS).ToList();
        for (int i = 1; i < operands.Length; i++)
            result = new BinaryExpression(
                ops[i - 1].Symbol.Type == PLUS ? BinaryOperator.Add : BinaryOperator.Subtract,
                result, Operand(operands[i]));
        return result;
    }

    private static SelectItem BuildSelectItem(SelectItemContext ctx) => ctx switch
    {
        StarSelectItemContext => new SelectItem(new StarExpression(), null),
        QualifiedStarSelectItemContext q => new SelectItem(new QualifiedStarExpression(Identifier(q.qualifier)), null),
        ExpressionSelectItemContext e => new SelectItem(
            BuildExpression(e.expression()), OptionalIdentifier(e.alias) ?? BangColumnName(e.expression()),
            e.alias is null && e.expression() is PrimaryExprContext { } p && p.primary() is ColumnPrimaryContext
                ? OriginalText(e.expression()) : null),
        _ => throw new SqlParseException($"Unsupported select item: {ctx.GetText()}"),
    };

    /// <summary>A FROM clause. An IN externaldatabase ending it puts every table it names in that file — the tables
    /// of its joins and comma list alike, not those inside a derived table, whose FROM is a clause of its own, as a
    /// subquery's is (verified vs ACE: a WHERE subquery under such a FROM reads the statement's own database).</summary>
    private static TableReference BuildFrom(FromClauseContext ctx)
    {
        TableReference from = BuildTableSources(ctx.tableSource());
        return ctx.externalDatabase() is { } external ? InDatabase(from, BuildExternalDatabase(external)) : from;

        static TableReference InDatabase(TableReference table, ExternalDatabase database) => table switch
        {
            NamedTable named => named with { Database = database },
            JoinTable join => join with { Left = InDatabase(join.Left, database), Right = InDatabase(join.Right, database) },
            _ => table,
        };
    }

    /// <summary>A comma list of table sources, which is an implicit cross join (no ON).</summary>
    private static TableReference BuildTableSources(TableSourceContext[] sources)
    {
        TableReference table = BuildTableSource(sources[0]);
        foreach (TableSourceContext src in sources.Skip(1))
            table = new JoinTable(table, BuildTableSource(src), JoinKind.Cross, null);
        return table;
    }

    private static TableReference BuildTableSource(TableSourceContext ctx)
    {
        TableReference table = BuildTablePrimary(ctx.tablePrimary());
        foreach (JoinClauseContext join in ctx.joinClause())
        {
            // A CROSS JOIN carries no ON, so it builds the same node the comma form does: kind Cross with a
            // null condition. Everything downstream already understands that shape. The two APPLY kinds share
            // that shape too - what makes them lateral is the kind, which is all the executor needs to know to
            // re-run the right side per left row.
            table = join switch
            {
                ConditionalJoinContext c => new JoinTable(
                    table, BuildTablePrimary(c.tablePrimary()), JoinKindOf(c.joinType()), BuildExpression(c.expression())),
                CrossJoinContext x => new JoinTable(
                    table, BuildTablePrimary(x.tablePrimary()), JoinKind.Cross, null),
                CrossApplyContext a => new JoinTable(
                    table, BuildTablePrimary(a.tablePrimary()), JoinKind.CrossApply, null),
                OuterApplyContext a => new JoinTable(
                    table, BuildTablePrimary(a.tablePrimary()), JoinKind.OuterApply, null),
                _ => throw new SqlParseException($"Unsupported join: {join.GetText()}"),
            };
        }
        return table;
    }

    private static TableReference BuildTablePrimary(TablePrimaryContext ctx) => ctx switch
    {
        NamedTablePrimaryContext n => new NamedTable(Identifier(n.table), OptionalIdentifier(n.alias)),
        SubqueryPrimaryContext s => new SubqueryTable(
            BuildQueryExpression(s.queryExpression()), OptionalIdentifier(s.alias), DerivedColumns(s)),
        ParenJoinPrimaryContext p => BuildTableSource(p.tableSource()), // a parenthesized join group is just nested
        _ => throw new SqlParseException($"Unsupported table source: {ctx.GetText()}"),
    };

    /// <summary>A derived table's column list, <c>AS t(a, b)</c>, or null without one. A name may appear once.</summary>
    private static List<string>? DerivedColumns(SubqueryPrimaryContext ctx)
    {
        if (ctx.derivedColumns() is not { } list)
            return null;
        List<string> names = [.. list._names.Select(Identifier)];
        if (names.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } repeated)
            throw new SqlParseException(
                $"The column '{repeated.Key}' is named more than once in the column list of '{Identifier(ctx.alias)}'.");
        return names;
    }

    private static JoinKind JoinKindOf(JoinTypeContext ctx) => ctx switch
    {
        LeftJoinContext => JoinKind.Left,
        RightJoinContext => JoinKind.Right,
        FullJoinContext => JoinKind.Full,
        _ => JoinKind.Inner,
    };

    private static OrderByItem BuildOrderByItem(OrderByItemContext ctx) =>
        new(BuildExpression(ctx.expression()),
            ctx.dir?.Type == DESC ? SortDirection.Descending : SortDirection.Ascending);

    internal static Expression BuildExpression(ExpressionContext ctx) => ctx switch
    {
        NotExprContext n => new UnaryExpression(
            n.op.Type == BNOT ? UnaryOperator.BitNot : UnaryOperator.Not, BuildExpression(n.expression())),
        // A parameter under a plus is the parameter (UnaryOperator.Plus).
        NegateExprContext n => n.op.Type == PLUS
            ? BuildExpression(n.expression()) switch
            {
                ParameterExpression parameter => (Expression)parameter,
                Expression operand => new UnaryExpression(UnaryOperator.Plus, operand),
            }
            : SignedNumber(n) is { } signed
                ? PowerChain(signed.Number, signed.Exponents)
                : new UnaryExpression(UnaryOperator.Negate, BuildExpression(n.expression())),
        PowExprContext p => BuildPower(p),
        MulDivExprContext m => Binary(m.op, m.left, m.right),
        IntDivExprContext d => Binary(d.op, d.left, d.right),
        ModExprContext m => Binary(m.op, m.left, m.right),
        AddSubExprContext a => Binary(a.op, a.left, a.right),
        ConcatExprContext c => Binary(c.op, c.left, c.right),
        ComparisonExprContext c => Comparison(Binary(c.op, c.left, c.right)),
        BetweenExprContext b => BuildBetween(b),
        InExprContext i => BuildIn(i),
        InSubqueryExprContext i => new InSubqueryExpression(
            BuildExpression(i.val), BuildQueryExpression(i.sub), i.not is not null),
        // `= ANY` is IN and `<> ALL` NOT IN, value for value (verified vs ACE), so they go the way IN does.
        QuantifiedComparisonExprContext q => (MapOperator(q.op.Type), q.quantifier.Type == ALL) switch
        {
            (BinaryOperator.Equal, false) => new InSubqueryExpression(BuildExpression(q.left), BuildQueryExpression(q.sub), Negated: false),
            (BinaryOperator.NotEqual, true) => new InSubqueryExpression(BuildExpression(q.left), BuildQueryExpression(q.sub), Negated: true),
            var (comparison, all) => new InSubqueryExpression(BuildExpression(q.left), BuildQueryExpression(q.sub), Negated: false, comparison, all),
        },
        LikeExprContext l => l.not is null
            ? new BinaryExpression(BinaryOperator.Like, BuildExpression(l.left), BuildExpression(l.right))
            : new UnaryExpression(UnaryOperator.Not, new BinaryExpression(BinaryOperator.Like, BuildExpression(l.left), BuildExpression(l.right))),
        IsNullExprContext n => new UnaryExpression(n.not is null ? UnaryOperator.IsNull : UnaryOperator.IsNotNull, BuildExpression(n.operand)),
        IsTruthExprContext t => new UnaryExpression(
            t.truth.Type == TRUE
                ? t.not is null ? UnaryOperator.IsTrue : UnaryOperator.IsNotTrue
                : t.not is null ? UnaryOperator.IsFalse : UnaryOperator.IsNotFalse,
            BuildExpression(t.operand)),
        IsDistinctFromExprContext d => new BinaryExpression(
            d.not is null ? BinaryOperator.IsDistinctFrom : BinaryOperator.IsNotDistinctFrom,
            BuildExpression(d.left), BuildExpression(d.right)),
        AndExprContext a => Binary(a.op, a.left, a.right),
        OrExprContext o => Binary(o.op, o.left, o.right),
        XorExprContext x => Binary(x.op, x.left, x.right),
        EqvExprContext e => Binary(e.op, e.left, e.right),
        ImpExprContext i => Binary(i.op, i.left, i.right),
        PrimaryExprContext p => BuildPrimary(p.primary()),
        _ => throw new SqlParseException($"Unsupported expression: {ctx.GetText()}"),
    };

    private static Expression BuildPrimary(PrimaryContext ctx) => ctx switch
    {
        LiteralPrimaryContext l => BuildLiteral(l.literal()),
        ColumnPrimaryContext c => BuildColumn(c.columnRef()),
        ParamPrimaryContext p => new ParameterExpression(p.PARAM().GetText()),
        SystemVariablePrimaryContext s => new SystemVariableExpression(s.SYSVAR().GetText().TrimStart('@')),
        FunctionCallPrimaryContext f => BuildFunctionCall(f.functionCall()),
        ScalarSubqueryPrimaryContext s => new ScalarSubquery(BuildQueryExpression(s.queryExpression())),
        ExistsPrimaryContext e => new ExistsExpression(BuildQueryExpression(e.queryExpression())),
        CasePrimaryContext c => BuildCase(c.caseExpression()),
        ParenPrimaryContext p => BuildExpression(p.expression()),
        _ => throw new SqlParseException($"Unsupported primary: {ctx.GetText()}"),
    };

    /// <summary>A CASE expression. The simple form (<c>CASE operand WHEN value THEN …</c>) is folded into the
    /// searched form here by turning each arm into <c>operand = value</c>, so evaluation only ever sees one
    /// shape. The operand is re-emitted per arm, which is what the standard's own definition implies and
    /// matches how the Jet generator expands a CASE into IIFs.</summary>
    private static CaseExpression BuildCase(CaseExpressionContext ctx)
    {
        Expression? operand = ctx.operand is null ? null : BuildExpression(ctx.operand);

        var arms = ctx.caseWhen().Select(w =>
        {
            Expression condition = BuildExpression(w.condition);
            if (operand is not null)
                condition = new BinaryExpression(BinaryOperator.Equal, operand, condition);
            return new CaseWhen(condition, BuildExpression(w.result));
        }).ToList();

        return new CaseExpression(arms, ctx.elseResult is null ? null : BuildExpression(ctx.elseResult));
    }

    private static Expression BuildFunctionCall(FunctionCallContext ctx)
    {
        string name = FunctionName(ctx.name);
        List<Expression> args = ctx.star is not null
            ? [new StarExpression()]
            : ctx.expression().Select(BuildExpression).ToList();
        IReadOnlyList<SortDirection>? withinGroup = BuildWithinGroup(ctx, name, args);
        Expression? filter = ctx.filterClause() is { } f ? BuildExpression(f.condition) : null;

        // An OVER clause turns the same call into a window function, which is a different kind of node rather
        // than a FunctionCall carrying a spec — see WindowFunction for why the distinction has to be in the type.
        if (ctx.windowSpecification() is { } over)
        {
            return new WindowFunction(name, args, BuildWindowSpec(over),
                Distinct: ctx.distinct is not null,
                IgnoreNulls: ctx.nullTreatment() is { } nulls ? nulls.treatment.Type == IGNORE : null,
                FromLast: ctx.nthRowFrom() is { } from ? from.edge.Type == LAST : null,
                WithinGroup: withinGroup,
                Filter: filter);
        }
        return new FunctionCall(name, args, Distinct: ctx.distinct is not null, WithinGroup: withinGroup, Filter: filter);
    }

    /// <summary>
    /// An ordered-set aggregate's WITHIN GROUP: its ORDER BY keys, appended to <paramref name="args"/>, and their
    /// directions. The syntax belongs to those aggregates alone, and they cannot go without it. A percentile takes
    /// one argument, the fraction, no DISTINCT and one key; LISTAGG takes the value and optionally a separator, which
    /// the standard makes a string literal, and any number of keys.
    /// </summary>
    private static List<SortDirection>? BuildWithinGroup(FunctionCallContext ctx, string name, List<Expression> args)
    {
        bool stringAgg = name.Equals("STRING_AGG", StringComparison.OrdinalIgnoreCase);
        if (ctx.withinGroup() is not { } within)
        {
            // STRING_AGG's order is optional — without it the values list as the rows arrive — but its
            // separator is not, which is the other way round from LISTAGG.
            if (stringAgg)
            {
                ValidateStringAgg(ctx, args);
                return null;
            }
            return FunctionCall.IsOrderedSetAggregate(name)
                ? throw new SqlParseException($"{name} needs WITHIN GROUP (ORDER BY …).")
                : null;
        }
        if (!FunctionCall.AcceptsWithinGroup(name))
            throw new SqlParseException($"{name} takes no WITHIN GROUP.");
        if (ctx.star is not null)
            throw new SqlParseException($"{name} takes no *.");

        var keys = within.orderByClause().orderByItem().Select(BuildOrderByItem).ToList();
        if (stringAgg)
            ValidateStringAgg(ctx, args);
        else if (name.Equals("LISTAGG", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Count is not (1 or 2) || args is [_, not LiteralExpression { Value: string }])
                throw new SqlParseException("LISTAGG takes a value and, optionally, a separator written as a string.");
        }
        else if (ctx.distinct is not null || args.Count != 1 || keys.Count != 1)
            throw new SqlParseException($"{name} takes one argument, the fraction, no DISTINCT, and orders by one key.");

        args.AddRange(keys.Select(k => k.Value));
        return keys.Select(k => k.Direction).ToList();
    }

    /// <summary>SQL Server's <c>STRING_AGG(expression, separator)</c>: both arguments, no <c>*</c>, and the
    /// separator written as a string, which is what makes it the one value the whole group shares.</summary>
    private static void ValidateStringAgg(FunctionCallContext ctx, List<Expression> args)
    {
        if (ctx.star is not null)
            throw new SqlParseException("STRING_AGG takes no *.");
        if (args.Count != 2 || args[1] is not LiteralExpression { Value: string })
            throw new SqlParseException(
                "STRING_AGG takes a value and a separator written as a string.");
    }

    private static WindowSpec BuildWindowSpec(WindowSpecificationContext ctx) =>
        new(ctx._partition.Select(BuildExpression).ToList(),
            ctx.orderByClause() is { } o ? o.orderByItem().Select(BuildOrderByItem).ToList() : [],
            ctx.windowFrame() is { } frame ? BuildWindowFrame(frame) : null);

    /// <summary>
    /// A frame clause, held to the standard's syntax rules: the start is not UNBOUNDED FOLLOWING, the end is not
    /// UNBOUNDED PRECEDING, and the start does not come after the end in window order — so <c>CURRENT ROW AND 1
    /// PRECEDING</c> is refused, and a lone <c>n FOLLOWING</c>, which ends at the current row, is too.
    /// </summary>
    private static WindowFrame BuildWindowFrame(WindowFrameContext ctx)
    {
        FrameBound start = BuildFrameBound(ctx.start);
        FrameBound end = ctx.end is null ? new FrameBound(FrameBoundKind.CurrentRow) : BuildFrameBound(ctx.end);
        if (start.Kind == FrameBoundKind.UnboundedFollowing)
            throw new SqlParseException("A window frame cannot start at UNBOUNDED FOLLOWING.");
        if (end.Kind == FrameBoundKind.UnboundedPreceding)
            throw new SqlParseException("A window frame cannot end at UNBOUNDED PRECEDING.");
        if (start.Kind > end.Kind)
            throw new SqlParseException("A window frame cannot start after it ends.");

        FrameUnit unit = ctx.unit.Type switch
        {
            ROWS => FrameUnit.Rows,
            RANGE => FrameUnit.Range,
            _ => FrameUnit.Groups,
        };
        FrameExclusion exclusion = ctx.exclusion switch
        {
            null => FrameExclusion.NoOthers,
            { } e when e.CURRENT() is not null => FrameExclusion.CurrentRow,
            { } e when e.GROUP() is not null => FrameExclusion.Group,
            { } e when e.TIES() is not null => FrameExclusion.Ties,
            _ => FrameExclusion.NoOthers, // NO OTHERS
        };
        return new WindowFrame(unit, start, end, exclusion);
    }

    private static FrameBound BuildFrameBound(FrameBoundContext ctx)
    {
        if (ctx.CURRENT() is not null)
            return new FrameBound(FrameBoundKind.CurrentRow);
        bool preceding = ctx.direction.Type == PRECEDING;
        return ctx.UNBOUNDED() is not null
            ? new FrameBound(preceding ? FrameBoundKind.UnboundedPreceding : FrameBoundKind.UnboundedFollowing)
            : new FrameBound(preceding ? FrameBoundKind.Preceding : FrameBoundKind.Following, BuildExpression(ctx.offset));
    }

    /// <summary>A function name: an identifier, or the LEFT/RIGHT keyword tokens as Left()/Right().</summary>
    private static string FunctionName(FunctionNameContext ctx) =>
        ctx.identifier() is { } id ? Identifier(id) : ctx.GetText();

    /// <summary>
    /// A column reference. Access's own query designer writes a qualified column as ONE delimited name —
    /// <c>[Order Details.UnitPrice]</c> rather than <c>[Order Details].[UnitPrice]</c> — and resolves it as
    /// table.column, so a saved query read back out of MSysQueries arrives in that form. A period cannot
    /// appear in an Access object name, which is what makes the split unambiguous: a dot inside the
    /// delimiters is always the qualifier. An undelimited <c>a.b</c> never reaches here as one name — the
    /// grammar has already split it — so this only ever rewrites what was bracketed or backticked.
    /// A bang joins two parts exactly as a period does. A chain of three or more parts is one name — see
    /// <see cref="ChainName"/> — that no column can have, so it resolves only as a declared parameter.
    /// </summary>
    private static ColumnReference BuildColumn(ColumnRefContext ctx)
    {
        if (ctx._rest.Count == 0)
        {
            string name = Identifier(ctx.first);
            if (name.IndexOf('.', StringComparison.Ordinal) is var dot && dot > 0 && dot < name.Length - 1)
                return new ColumnReference(name[..dot], name[(dot + 1)..]);
            return new ColumnReference(null, name);
        }

        // ACE refuses a space either side of a bang (verified: 'Invalid use of '.', '!', or '()'').
        for (int i = 0; i < ctx._separators.Count; i++)
        {
            var bang = ctx._separators[i];
            int leftEnd = i == 0 ? ctx.first.Stop.StopIndex : ctx._rest[i - 1].Stop.StopIndex;
            if (bang.Type == BANG && (leftEnd + 1 != bang.StartIndex || ctx._rest[i].Start.StartIndex != bang.StopIndex + 1))
                throw new SqlParseException(
                    $"Invalid use of '!' in '{OriginalText(ctx)}': a bang takes no space either side.",
                    bang.Line, bang.Column);
        }

        return ctx._rest.Count == 1
            ? new ColumnReference(Identifier(ctx.first), MemberName(ctx._rest[0]))
            : new ColumnReference(null, ChainName(ctx));
    }

    /// <summary>A name after a separator: an identifier as <see cref="Identifier"/> reads it, or a reserved word
    /// as written.</summary>
    private static string MemberName(MemberNameContext ctx) => Undelimited(ctx.Start.Text);

    /// <summary>A chain of names as one name: its parts undelimited and joined by bangs, whether a period or a bang
    /// joined them — ACE binds either spelling to the same declared parameter (verified: with <c>PARAMETERS
    /// Forms!x</c>, both <c>Forms!x</c> and <c>Forms.x</c> take its value, and <c>[Forms]![f]![c]</c> is
    /// <c>Forms!f!c</c>). A single part is just that name.</summary>
    private static string ChainName(ColumnRefContext ctx) =>
        string.Join('!', ctx._rest.Select(MemberName).Prepend(Identifier(ctx.first)));

    /// <summary>The name ACE gives an unaliased column written with a bang: the text after the chain's last period,
    /// with its first and last characters dropped when they are a pair of delimiters (verified:
    /// <c>Customers!CustomerID</c> is named <c>Customers!CustomerID</c>, <c>[Customers]![CustomerID]</c>
    /// <c>Customers]![CustomerID</c>, <c>[c]!CustomerID</c> <c>[c]!CustomerID</c>, and <c>Forms!f.c</c> just
    /// <c>c</c>). A derived table's column goes by that name too. Null when there is no bang after the last period,
    /// which keeps the name the column's own.</summary>
    private static string? BangColumnName(ExpressionContext ctx)
    {
        if (ctx is not PrimaryExprContext p || p.primary() is not ColumnPrimaryContext primary) return null;
        ColumnRefContext column = primary.columnRef();
        int lastDot = -1;
        bool bang = false;
        for (int i = 0; i < column._separators.Count; i++)
            if (column._separators[i].Type == DOT) { lastDot = i; bang = false; }
            else if (column._separators[i].Type == BANG) bang = true;
        if (!bang) return null;

        int start = lastDot < 0 ? column.first.Start.StartIndex : column._rest[lastDot].Start.StartIndex;
        string text = column.Start.InputStream.GetText(Antlr4.Runtime.Misc.Interval.Of(start, column.Stop.StopIndex));
        return Undelimited(text);
    }

    /// <summary><c>x IN (a, b, …)</c> becomes a flat <see cref="InListExpression"/> evaluated iteratively — NOT a
    /// deep <c>(x = a) OR (x = b) OR …</c> tree, which recurses once per item and overflows the stack when EF Core
    /// inlines a "huge number of values" Contains (thousands of constants). The evaluator reproduces the same
    /// OR/=/NOT three-valued semantics in a loop.</summary>
    private static InListExpression BuildIn(InExprContext ctx)
    {
        Expression value = BuildExpression(ctx.val);
        var items = ctx._items.Select(BuildExpression).ToList();
        return new InListExpression(value, items, ctx.not is not null);
    }

    private static BetweenExpression BuildBetween(BetweenExprContext ctx) =>
        new BetweenExpression(BuildExpression(ctx.val), BuildExpression(ctx.lo), BuildExpression(ctx.hi), ctx.not is not null);

    /// <summary>Parses an Access <c>#…#</c> date literal (e.g. <c>#1/1/1997#</c>) to a <see cref="DateTime"/>, as ACE
    /// reads it — <see cref="VbaDateText"/>, the reader a calculated column's literal goes through too.</summary>
    internal static DateTime ParseDate(DateLiteralContext literal)
    {
        string text = literal.Start.Text;
        RefuseListCommaCut(literal);
        return VbaDateText.TryParseLiteral(text[1..^1], out DateTime value)
            ? value
            : throw new SqlParseException($"Syntax error in date in query expression '{text}'.");
    }

    /// <summary>
    /// Refuses a literal holding a comma where ACE cuts the literal at that comma (verified vs ACE, over OLE DB and DAO).
    /// ACE splits a select list, an ORDER BY, a GROUP BY, an UPDATE's SET list, a VALUES row and a FROM clause at every
    /// comma outside parentheses before it reads a <c>#…#</c> literal, so a literal standing directly in one of their
    /// items — <c>SELECT #Jan 2, 2003#</c>, <c>X + #Jan 2, 2003#</c>, <c>(1) + #Jan 2, 2003#</c>, a JOIN's ON
    /// condition — is cut, while one inside parentheses of its own within the item — <c>(#Jan 2, 2003#)</c>,
    /// <c>Year(#Jan 2, 2003#)</c>, an IN list — and one in WHERE, HAVING, PIVOT or a CHECK reads whole. A DDL DEFAULT is
    /// cut through parentheses too, and kept whole only by a function's argument list: <c>DEFAULT (#Jan 2, 2003#)</c>
    /// and <c>DEFAULT 1 + (#Jan 2, 2003#)</c> are refused, <c>DEFAULT Year(#Jan 2, 2003#)</c> is taken.
    /// </summary>
    private static void RefuseListCommaCut(DateLiteralContext literal)
    {
        if (!literal.Start.Text.Contains(',', StringComparison.Ordinal)) return;
        bool parenthesised = false, argument = false;
        IParseTree child = literal;
        for (var parent = literal.Parent as ParserRuleContext; parent is not null; child = parent, parent = parent.Parent as ParserRuleContext)
        {
            if (Enclosed(parent, child))
            {
                parenthesised = true;
                argument |= parent is FunctionCallContext;
            }
            if (parent is DefaultValueContext ? !argument
                : !parenthesised && parent is ExpressionSelectItemContext or OrderByItemContext or GroupByClauseContext
                    or AssignmentContext or RowValueContext or ConditionalJoinContext)
                throw new SqlParseException($"Syntax error in date in query expression '{literal.Start.Text}'.");
        }

        static bool Enclosed(ParserRuleContext parent, IParseTree child)
        {
            int at = parent.children.IndexOf(child);
            return parent.children.Take(at).Any(c => c is ITerminalNode { Symbol.Type: LPAREN })
                && parent.children.Skip(at + 1).Any(c => c is ITerminalNode { Symbol.Type: RPAREN });
        }
    }

    // DELIBERATE DUPLICATE (the owner's decision, 2026-11-23; CLAUDE.md "One copy of every function"): LibRed.Core's
    // CalculatedExpression.ParseInteger and ParseNumber copy ParseInteger and ParseNumber, since LibRed.Core cannot
    // reference this project and project references stay as they are. A change to either is made to both.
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

    // DELIBERATE DUPLICATE (the owner's decision, 2026-11-23; CLAUDE.md "One copy of every function"): LibRed.Core's
    // CalculatedExpression.ParsePower, IsSignedNumber and ParseOperand copy SignedNumber, PowerChain and BuildPower, since
    // LibRed.Core cannot reference this project and project references stay as they are. A change to either is made to
    // both.
    /// <summary>
    /// A minus written directly against a number that begins with a digit is part of that number, which is then a single
    /// operand binding tighter than <c>^</c> (verified vs ACE: <c>-2 ^ 2</c> is 4 and <c>2 ^ -2 ^ 2</c> is 0.0625, while
    /// <c>- 2 ^ 2</c>, <c>-(2) ^ 2</c> and <c>-.5 ^ 2</c> are -4, -4 and -0.25). The parser gives the minus the powers
    /// that follow, so this returns the signed number and the exponents to apply to it in turn, or null when the minus
    /// is an ordinary negation.
    /// </summary>
    private static (LiteralExpression Number, List<ExpressionContext> Exponents)? SignedNumber(NegateExprContext negation)
    {
        if (negation.op.Type != MINUS)
            return null;

        var exponents = new List<ExpressionContext>();
        ExpressionContext leftmost = negation.expression();
        while (leftmost is PowExprContext power)
        {
            exponents.Insert(0, power.right);
            leftmost = power.left;
        }
        if (leftmost is not PrimaryExprContext primary || primary.primary() is not LiteralPrimaryContext literalPrimary)
            return null;

        LiteralContext literal = literalPrimary.literal();
        string text = literal.GetText();
        if (literal is not (IntLiteralContext or NumberLiteralContext)
            || literal.Start.StartIndex != negation.op.StopIndex + 1
            || !char.IsDigit(text[0]))
            return null;

        return (BuildNumber("-" + text, literal is IntLiteralContext ? INTEGER_LITERAL : NUMBER_LITERAL), exponents);
    }

    private static Expression PowerChain(Expression @base, IEnumerable<ExpressionContext> exponents) =>
        exponents.Aggregate(@base, (result, exponent) =>
            new BinaryExpression(BinaryOperator.Power, result, BuildExpression(exponent)));

    private static Expression BuildPower(PowExprContext power) =>
        power.right is NegateExprContext negation && SignedNumber(negation) is { } signed
            ? PowerChain(new BinaryExpression(BinaryOperator.Power, BuildExpression(power.left), signed.Number), signed.Exponents)
            : new BinaryExpression(BinaryOperator.Power, BuildExpression(power.left), BuildExpression(power.right));

    /// <summary>A number literal, with the sign when a minus is written against it.</summary>
    private static LiteralExpression BuildNumber(string text, int tokenType) =>
        new(tokenType == INTEGER_LITERAL ? ParseInteger(text) : ParseNumber(text));

    private static LiteralExpression BuildLiteral(LiteralContext ctx) => ctx switch
    {
        IntLiteralContext i => BuildNumber(i.Start.Text, INTEGER_LITERAL),
        NumberLiteralContext n => BuildNumber(n.Start.Text, NUMBER_LITERAL),
        HexLiteralContext h => new LiteralExpression(ParseHexBytes(h.Start.Text)),
        StringLiteralContext s => new LiteralExpression(Unquote(s.Start.Text)),
        DateLiteralContext d => new LiteralExpression(ParseDate(d)),
        GuidLiteralContext g => new LiteralExpression(ParseGuid(g.Start.Text)),
        TrueLiteralContext => new LiteralExpression(true),
        FalseLiteralContext => new LiteralExpression(false),
        NullLiteralContext => new LiteralExpression(null),
        _ => throw new SqlParseException($"Unsupported literal: {ctx.GetText()}"),
    };

    private static BinaryExpression Binary(Antlr4.Runtime.IToken op, ExpressionContext left, ExpressionContext right) =>
        new(MapOperator(op.Type), BuildExpression(left), BuildExpression(right));

    // Text written under a plus is still written text to a column a comparison operator sets it against directly
    // (verified vs ACE: Qty = +'3' is a type mismatch, as Qty = '3' is, where Qty + 0 = +'3', Qty IN (+'3') and
    // 3 = +'3' compare).
    private static BinaryExpression Comparison(BinaryExpression comparison)
    {
        return comparison with
        {
            Left = comparison.Right is ColumnReference ? Written(comparison.Left) : comparison.Left,
            Right = comparison.Left is ColumnReference ? Written(comparison.Right) : comparison.Right,
        };

        static Expression Written(Expression side) =>
            side is UnaryExpression { Operator: UnaryOperator.Plus } plus && Written(plus.Operand) is LiteralExpression { Value: string } text
                ? text : side;
    }

    private static BinaryOperator MapOperator(int tokenType) => tokenType switch
    {
        EQ => BinaryOperator.Equal,
        NEQ => BinaryOperator.NotEqual,
        LT => BinaryOperator.LessThan,
        LTE => BinaryOperator.LessThanOrEqual,
        GT => BinaryOperator.GreaterThan,
        GTE => BinaryOperator.GreaterThanOrEqual,
        PLUS => BinaryOperator.Add,
        MINUS => BinaryOperator.Subtract,
        STAR => BinaryOperator.Multiply,
        SLASH => BinaryOperator.Divide,
        MOD => BinaryOperator.Modulo,
        BACKSLASH => BinaryOperator.IntDivide,
        AMP => BinaryOperator.Concat,
        AND => BinaryOperator.And,
        OR => BinaryOperator.Or,
        XOR => BinaryOperator.Xor,
        EQV => BinaryOperator.Eqv,
        IMP => BinaryOperator.Imp,
        BAND => BinaryOperator.BitAnd,
        BOR => BinaryOperator.BitOr,
        BXOR => BinaryOperator.BitXor,
        _ => throw new SqlParseException($"Unsupported operator token {tokenType}"),
    };

    private static object ParseInteger(string text) =>
        // Box each branch independently: a bare `? i : long.Parse(...)` would infer the
        // conditional's type as `long` and silently widen the int branch, so every literal
        // (even `1`) would arrive as a boxed long. Past a Long, ACE reads the literal as a Decimal, and past a
        // Decimal as a Double (verified: 9223372036854775808 and 10^20 are Decimal, 2^96 a Double).
        int.TryParse(text, out int i) ? i
        : long.TryParse(text, CultureInfo.InvariantCulture, out long l) ? l
        : decimal.TryParse(text, CultureInfo.InvariantCulture, out decimal m) ? m
        : (object)double.Parse(text, CultureInfo.InvariantCulture);

    /// <summary>A GUID literal, <c>{…}</c> or ACE's <c>{guid {…}}</c>: the GUID is the innermost braced part.</summary>
    private static Guid ParseGuid(string text) => Guid.Parse(text[text.LastIndexOf('{')..(text.IndexOf('}') + 1)]);

    /// <summary>A raw binary literal (<c>0x…</c>) → the decoded bytes. Access writes OLE / Long Binary values
    /// this way (e.g. a Categories.Picture bitmap). An odd digit count is a malformed literal and throws.</summary>
    private static byte[] ParseHexBytes(string text)
    {
        ReadOnlySpan<char> digits = text.AsSpan(2); // drop the "0x" prefix
        if (digits.Length % 2 != 0)
            throw new SqlParseException($"Binary literal '0x…' has an odd number of hex digits.");
        return Convert.FromHexString(digits);
    }

    // identifier/memberName/literal each contain one lexical token. Reading that token preserves the
    // exact spelling without rebuilding its rule subtree's text through temporary StringBuilders.
    private static string Identifier(IdentifierContext ctx) => Undelimited(ctx.Start.Text);

    private static string Undelimited(string text) =>
        // Strip delimiters: [bracketed] or `backtick`.
        text.Length >= 2 && ((text[0] == '[' && text[^1] == ']') || (text[0] == '`' && text[^1] == '`'))
            ? text[1..^1]
            : text;

    private static string? OptionalIdentifier(IdentifierContext? ctx) => ctx is null ? null : Identifier(ctx);

    private static string Unquote(string text)
    {
        char quote = text[0]; // ' or "
        // Strip the surrounding quotes, then collapse each doubled quote to a single one (SQL escape).
        return text[1..^1].Replace(new string(quote, 2), quote.ToString());
    }
}
