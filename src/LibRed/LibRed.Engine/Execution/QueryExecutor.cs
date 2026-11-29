using System.Runtime.InteropServices;
using LibRed.Engine.Plan;
using LibRed.Engine.Planning;
using LibRed.Sql.Ast;
using LibRed.Storage.Types;

namespace LibRed.Engine.Execution;

/// <summary>Where a column's values come from, when no stored column stands behind them: an expression over one
/// row, an aggregate over many, or the arms of a set operation. Schema metadata describes each differently.
/// </summary>
internal enum ColumnOrigin { Expression, Aggregate, SetOperation }

/// <summary>A column produced by a plan node: an optional table-alias qualifier and a name.</summary>
/// <param name="Qualifier">The table alias the column is reached through, where it has one.</param>
/// <param name="Name">The column's output name.</param>
/// <param name="ClrType">The values' CLR type, where it is known.</param>
/// <param name="Currency">Marks a Currency value, which shares <see cref="decimal"/> with Decimal but
/// calculates differently.</param>
/// <param name="Scale">A Decimal's places.</param>
/// <param name="Precision">A Decimal's precision.</param>
/// <param name="Null">Marks a column that is a bare <c>NULL</c>, which has no type of its own, unlike one
/// whose type is merely unknown.</param>
/// <param name="Source">The stored column this output passes through unchanged, with the table it was read from, where
/// it does — carried so a caller describing a query can report the declared type, its length and the table rather than
/// only the CLR type. Null for anything computed.</param>
/// <param name="Origin">What computes the column, where <paramref name="Source"/> does not stand behind it.</param>
/// <param name="Variant">Marks a column of Variants (<c>CVar</c> and what keeps one): its values keep their own types
/// until a result, a scalar subquery or a set operation writes them out as text; <paramref name="ClrType"/> is that
/// text.</param>
/// <param name="Reads">The stored columns a computed value is computed from, as ACE's reader reports a base column
/// under KeyInfo. A column with a <paramref name="Source"/> reads that column alone, and leaves this null. Otherwise
/// null where it is not known, which keeps any column of the result from being reported as a key.</param>
/// <param name="Projected">The select-list item that computes the column, where a projection or a grouping made it and
/// nothing since has stood it apart (a DISTINCT, a set operation, the side an outer join pads). ACE takes a derived
/// table's column as that expression, merged into the query around it: a Yes/No column compares it as it compares the
/// expression written in its place (verified vs ACE, in EXISTS, IN, a count and a join, with an index on the Yes/No
/// column and without, through a filter, TOP and grouping; a DISTINCT or UNION derived table's are columns).</param>
internal readonly record struct OutputColumn(
    string? Qualifier, string Name, Type? ClrType = null, bool Currency = false, int? Scale = null,
    int? Precision = null, bool Null = false,
    (LibRed.Catalog.TableDefinition Table, LibRed.Catalog.ColumnDef Column)? Source = null,
    ColumnOrigin Origin = ColumnOrigin.Expression, bool Variant = false,
    IReadOnlyList<(LibRed.Catalog.TableDefinition Table, LibRed.Catalog.ColumnDef Column)>? Reads = null,
    Expression? Projected = null)
{
    /// <summary>The output of <paramref name="table"/>'s stored <paramref name="column"/>.</summary>
    public static OutputColumn Of(string? qualifier, LibRed.Catalog.TableDefinition table, LibRed.Catalog.ColumnDef column)
    {
        (Type clrType, bool currency, int? scale, int? precision) = LibRed.Catalog.JetClrTypeMap.ValueType(column);
        return new(qualifier, column.Name, clrType, currency, scale, precision, Source: (table, column));
    }

    /// <summary>A computed column of <paramref name="type"/>, computed by <paramref name="expression"/>.
    /// <paramref name="source"/> is the stored column it merely renames, where it is one.</summary>
    public static OutputColumn Computed(
        string name, Type? clrType, NumberType type, Expression expression,
        (LibRed.Catalog.TableDefinition Table, LibRed.Catalog.ColumnDef Column)? source = null)
    {
        bool numeric = type.Class == NumberClass.Decimal;
        return new(null, name, clrType, type.Class == NumberClass.Currency,
            numeric ? type.Places : null, numeric ? type.Precision : null,
            expression is LiteralExpression { Value: null }, source, Projected: expression);
    }

    /// <summary>The column <paramref name="reference"/> names, or null when none or more than one does (execution
    /// reports the ambiguous reference). Names match by <paramref name="names"/>, the database's
    /// <see cref="LibRed.Catalog.JetCatalog.Names"/>.</summary>
    public static OutputColumn? Find(IReadOnlyList<OutputColumn> columns, ColumnReference reference, IEqualityComparer<string> names)
    {
        int slot = EvalScope.Locate(columns, reference, names, throwIfAmbiguous: false);
        return slot >= 0 ? columns[slot] : null;
    }
}

/// <summary>
/// Interprets a logical plan tree against the storage layer, producing a
/// <see cref="ResultSet"/>. Rows flow as <c>object?[]</c>; each node carries the schema
/// (alias-qualified columns), and an optional outer <see cref="EvalScope"/> is threaded so
/// correlated subqueries can resolve outer columns.
/// </summary>
public sealed class QueryExecutor : IScalarSubqueryRunner
{
    private readonly JetDatabase _database;
    private readonly ParameterBag _parameters;
    private readonly SessionState? _session;
    private LibRed.Storage.JetTextComparer? _textComparer;

    /// <summary>How text compares in this database: in its page-0 collation, for every comparison a query makes
    /// (page-02b §3.4) — never a column's own, and never the runtime's culture.</summary>
    internal LibRed.Storage.JetTextComparer TextComparer =>
        _textComparer ??= LibRed.Storage.JetTextComparer.For(_database.Collation);

    LibRed.Storage.JetTextComparer IScalarSubqueryRunner.TextComparer => TextComparer;

    IEqualityComparer<string> IScalarSubqueryRunner.Names => _database.Catalog.Names;

    // Every cache below is keyed by reference identity, so IDE0028 is suppressed across the block: its only
    // fix is a collection expression, which would drop ReferenceEqualityComparer and key these on the AST
    // nodes' structural equality instead — two distinct-but-equal subqueries would then share one plan.
#pragma warning disable IDE0028

    // Optimised plans for subqueries, keyed by their AST node (reference identity). A correlated subquery is
    // executed once per outer row, so planning + index selection must be done ONCE, not on every evaluation.
    // A positive EXISTS's body is planned as a lookup (IndexSelection.Apply), which can answer differently, so its
    // plans are kept apart.
    private Dictionary<SqlStatement, PlanNode> SubqueryPlans => field ??= new(ReferenceEqualityComparer.Instance);
    private Dictionary<SqlStatement, PlanNode> LookupPlans => field ??= new(ReferenceEqualityComparer.Instance);

    // A correlated plan is executed once per outer row. Its opened sources belong to this executor just
    // as its plan and projection schema do: reopening a source re-read its catalog row and TDEF each time.
    // These are statement-owned table handles, never shared with another execution.
    private Dictionary<PlanNode, LibRed.Storage.Table> SourceTables => field ??= new(ReferenceEqualityComparer.Instance);

    // Flattened projection schema (output columns + per-item source), keyed by the ProjectNode. Depends only on
    // the node and its input column structure — both invariant across outer rows — so, like the subquery plans,
    // it must be built ONCE. Rebuilding it per row re-ran DeclaredType (linear column scans, string allocation)
    // for every outer row of a correlated subquery / nested-loop inner.
    private Dictionary<ProjectNode, ProjectionSchema> ProjectionSchemas => field ??= new(ReferenceEqualityComparer.Instance);
    private (ProjectNode Node, ProjectionSchema Schema)? _firstProjection;

    // A grouping's output columns are fixed for a plan, including when a correlated aggregate is executed per outer
    // row, so — like the projection schema — they are described once: names, types and the stored columns each reads.
    private Dictionary<AggregateNode, IReadOnlyList<OutputColumn>> AggregateColumns => field ??= new(ReferenceEqualityComparer.Instance);

    // Each scalar subquery's column, keyed by AST node: described once, however often DeclaredType asks.
    private Dictionary<SqlStatement, OutputColumn?> ScalarSubqueryColumns => field ??= new(ReferenceEqualityComparer.Instance);

    // Decorrelated EXISTS subqueries, keyed by AST node. A present-but-null value records "analysed, not
    // decorrelatable", so an unsound-to-rewrite subquery isn't re-analysed on every outer row.
    private Dictionary<SqlStatement, ExistsSemiJoin?> SemiJoins => field ??= new(ReferenceEqualityComparer.Instance);

    // The same for `x IN (subquery)`, kept separate because the plan there carries the IN value as an extra key
    // column — the same SelectStatement node reached as an EXISTS body would need a different one.
    private Dictionary<SqlStatement, ExistsSemiJoin?> InSemiJoins => field ??= new(ReferenceEqualityComparer.Instance);

    // And for a correlated scalar aggregate, which maps each key to one value rather than testing membership.
    private Dictionary<SqlStatement, ScalarAggregateSemiJoin?> ScalarSemiJoins => field ??= new(ReferenceEqualityComparer.Instance);

    // Results of subqueries that turned out not to depend on the outer row: same answer every time, so they are
    // evaluated once per statement. Keyed by AST node; the boxed value may legitimately be null (SQL NULL), hence
    // separate dictionaries rather than a null-means-absent convention.
    private Dictionary<SqlStatement, object?> HoistedScalar => field ??= new(ReferenceEqualityComparer.Instance);
    private Dictionary<SqlStatement, List<object?>> HoistedColumn => field ??= new(ReferenceEqualityComparer.Instance);

    // Hash membership over a hoisted IN body's values, so testing an outer row is a lookup rather than a walk of
    // that list. A present-but-null entry records "built, not usable" (mixed or non-hashable kinds), so the
    // decision is made once rather than re-attempted for every row.
    private Dictionary<SqlStatement, HoistedInSet?> HoistedInSets => field ??= new(ReferenceEqualityComparer.Instance);
    private Dictionary<SqlStatement, bool> HoistedExists => field ??= new(ReferenceEqualityComparer.Instance);

    // Each subquery as it runs inside the derived tables around it (Merged), decided once: the scope's shape is the
    // same for every outer row.
    private Dictionary<SqlStatement, SqlStatement> Merges => field ??= new(ReferenceEqualityComparer.Instance);

    // Whether an IN subquery's Yes/No column is looked up through its index for a written value and for the outer row's
    // (IScalarSubqueryRunner.LooksUpByIndex), decided once per subquery.
    private Dictionary<SqlStatement, (bool Written, bool Joined)> IndexLookups => field ??= new(ReferenceEqualityComparer.Instance);

    // Subqueries proven to depend on the outer row. Recorded so a correlated subquery pays ONE failed hoist
    // attempt per statement rather than one per row.
    private HashSet<SqlStatement> Correlated => field ??= new(ReferenceEqualityComparer.Instance);

    // Per-row time spent on each decorrelatable subquery, which is what decides when to switch over. See
    // DecorrelationGate: the rewrite is sound from the first probe but not always cheaper, and the outer row count
    // that would settle it isn't known until the outer scan has finished.
    private Dictionary<SqlStatement, DecorrelationGate> Gates => field ??= new(ReferenceEqualityComparer.Instance);

#pragma warning restore IDE0028

    private DecorrelationGate Gate(SqlStatement query)
        => Gates.TryGetValue(query, out DecorrelationGate? gate) ? gate : Gates[query] = new DecorrelationGate();

    /// <param name="database">The open database the plan reads from.</param>
    /// <param name="parameters">The statement's parameter values, by name.</param>
    /// <param name="session">State shared across statements on one connection (<c>Rnd</c>'s seed, and the
    /// like); a fresh one is used when none is passed.</param>
    /// <param name="describing">
    /// Builds the plan for its column shape alone — ADO's <c>CommandBehavior.SchemaOnly</c>. Every leaf yields
    /// no rows and no seek key, offset or count expression is evaluated, so nothing is read from the file and a
    /// parameter with no value supplied is not an error: a shape never depended on one. The columns are the same
    /// ones the query would return, because those come from the catalog and the plan, never from a row.
    /// </param>
    public QueryExecutor(
        JetDatabase database, IReadOnlyDictionary<string, object?>? parameters = null, SessionState? session = null,
        bool describing = false)
    {
        _database = database;
        _parameterValues = parameters;
        _parameters = new ParameterBag(parameters);
        _session = session;
        _describing = describing;
    }

    private readonly bool _describing;

    /// <summary>The parameter values as passed, for the describing executor a scalar subquery is typed with.</summary>
    private readonly IReadOnlyDictionary<string, object?>? _parameterValues;

    /// <param name="plan">The query's plan.</param>
    /// <param name="returned">Whether the rows go back to the caller, rather than into a table (INSERT … SELECT, a
    /// make-table query). Returned rows read a Yes/No column from an outer join's unmatched side as False — in the
    /// select list, its expressions, ORDER BY and DISTINCT — where the WHERE clause, an aggregate, a UNION and a
    /// row being inserted see the Null (all verified vs ACE: <c>SELECT NOT F</c> returns True for an unmatched row
    /// that <c>WHERE F IS NULL</c> selects, and <c>INSERT … SELECT F</c> stores Null in a LONG).</param>
    public ResultSet ExecuteQuery(PlanNode plan, bool returned = false)
    {
        var (columns, rows) = ExecuteOutput(plan, returned);
        // A Byte leaves the engine as the plain byte its VbaByte holds, from any computed column that can hold one: a
        // Byte's, a VbaByte's or an untyped one. A stored column holds what storage reads.
        int[] bytes = [.. Enumerable.Range(0, columns.Count).Where(i => columns[i].Source is null && (columns[i].ClrType is null
            || columns[i].ClrType == typeof(byte) || columns[i].ClrType == typeof(VbaByte)))];
        if (bytes.Length > 0)
            rows = rows.Select(row => Array.Exists(bytes, i => i < row.Length && row[i] is VbaByte)
                ? Array.ConvertAll(row, v => v is VbaByte b ? b.Value : v) : row);
        columns = HandedOut(columns);
        return new ResultSet(
            columns.Select(c => c.Name).ToList(),
            rows,
            columns.Select(c => c.ClrType ?? typeof(object)).ToList(),
            // Only a caller that asks for the schema pays to build it.
            () => Schema.SchemaRowsets.Describe(columns));
    }

    /// <summary>The columns as a caller outside the engine is told of them: a column of <see cref="VbaByte"/> values
    /// declares the Byte the <see cref="ResultSet"/> hands each out as.</summary>
    internal static IReadOnlyList<OutputColumn> HandedOut(IReadOnlyList<OutputColumn> columns) =>
        columns.Any(c => c.ClrType == typeof(VbaByte))
            ? [.. columns.Select(c => c.ClrType == typeof(VbaByte) ? c with { ClrType = typeof(byte) } : c)]
            : columns;

    /// <summary>The query's output columns and rows, as <see cref="ExecuteQuery"/> returns them, for a caller in this
    /// engine that reads what the columns already know (a Currency among them) without describing the result.</summary>
    internal (IReadOnlyList<OutputColumn> Columns, IEnumerable<object?[]> Rows) ExecuteOutput(PlanNode plan, bool returned = false)
    {
        // Prepared plans enter here too. Prune at the shared execution boundary so every root query
        // decodes only its referenced columns, regardless of which caller built the plan.
        plan = ColumnPruning.Apply(plan, _database.Catalog.Names);
        if (returned)
        {
            // What the query's select list, ORDER BY and DISTINCT read: the rows its FROM and WHERE produce. A sort
            // by anything but columns still sees the Null (verified vs ACE: ORDER BY NOT F puts the unmatched rows
            // first, where ORDER BY F puts them with the False ones).
            PlanNode source = plan;
            while (source is ProjectNode or DistinctNode or LimitNode
                || source is SortNode sort && sort.Keys.All(k => k.Value is ColumnReference))
                source = source switch
                {
                    ProjectNode p => p.Input,
                    SortNode s => s.Input,
                    DistinctNode d => d.Input,
                    _ => ((LimitNode)source).Input,
                };
            if (source is not (AggregateNode or WindowNode or SetOperationNode))
                _returnedSource = source;
        }
        var (columns, rows) = Execute(plan, null);
        // A result writes its Variants out as text, as ACE's expression service does (verified vs ACE).
        if (columns.Any(c => c.Variant))
        {
            List<OutputColumn> written = [.. columns.Select(c => c with { Variant = false })];
            rows = ToColumnTypes(rows, columns, written);
            columns = written;
        }
        return (columns, rows);
    }

    /// <summary>
    ///     Runs a plan against an enclosing scope, so a <b>correlated</b> one resolves the outer row's columns.
    ///     Columns come back eagerly and rows lazily, as everywhere else, so a caller that only wants the schema
    ///     can pass a null-filled outer row and read nothing.
    /// </summary>
    /// <remarks>
    ///     For <see cref="StatementExecutor"/>'s lateral joins. Its join loop cannot reuse the one here because
    ///     DML is identity-oriented — it carries a RowId per table to know which physical row to write, and
    ///     shares a row's value array across the combinations it appears in so a SET that reads the row's own
    ///     value accumulates per match — where this pipeline yields flat value arrays and keeps no identity. So
    ///     the two join loops stay separate, and this is the seam that lets the DML one borrow execution.
    /// </remarks>
    internal (IReadOnlyList<OutputColumn> Columns, IEnumerable<object?[]> Rows) ExecuteCorrelated(
        PlanNode plan, EvalScope outer)
        => Execute(plan, outer);

    /// <summary>The columns a plan produces, without reading a row: columns come back eagerly and rows lazily,
    /// so describing a query costs only the planning. Used to report a view's columns in schema metadata.</summary>
    internal IReadOnlyList<OutputColumn> DescribeQuery(PlanNode plan) => Execute(plan, null).Columns;

    /// <summary>
    /// What a join passes on of its <c>[left.., right..]</c> rows: every column, or — where
    /// <see cref="JoinNode.Keep"/> says which names the query reads — only the columns with those names, the
    /// output built that narrow from the start rather than cut down afterwards.
    /// </summary>
    /// <remarks>A join's output row is a new array for every match, so its width is paid once per joined row.
    /// Built whole, a grouped join over a ten-column table carried eight columns no expression ever looked at, in
    /// every row. The kept positions of each side are worked out once, here.</remarks>
    private sealed class JoinShape
    {
        private readonly int[]? _left, _right;
        private readonly int _leftWidth, _rightWidth;

        /// <param name="joined">The columns of the whole row, left side first.</param>
        /// <param name="leftWidth">How many of them are the left side's.</param>
        /// <param name="keep">The names the query reads, or null to pass on every column.</param>
        public JoinShape(IReadOnlyList<OutputColumn> joined, int leftWidth, IReadOnlySet<string>? keep)
        {
            _leftWidth = leftWidth;
            _rightWidth = joined.Count - leftWidth;
            Columns = joined;
            if (keep is null || joined.All(c => keep.Contains(c.Name))) return;

            var left = new List<int>();
            var right = new List<int>();
            var columns = new List<OutputColumn>();
            for (int i = 0; i < joined.Count; i++)
            {
                if (!keep.Contains(joined[i].Name)) continue;
                columns.Add(joined[i]);
                if (i < leftWidth) left.Add(i);
                else right.Add(i - leftWidth);
            }
            (_left, _right, Columns) = ([.. left], [.. right], columns);
        }

        /// <summary>The columns the join passes on, in the order its rows hold them.</summary>
        public IReadOnlyList<OutputColumn> Columns { get; }

        /// <summary>One output row from a row of each side; a null side stands for a row of nulls, an outer join's
        /// padding.</summary>
        public object?[] Combine(object?[]? left, object?[]? right)
        {
            // A count-only join has no values to own or copy. Still emit one row per pair.
            if (Columns.Count == 0) return [];
            if (_left is null)
                return [.. left ?? new object?[_leftWidth], .. right ?? new object?[_rightWidth]];

            var row = new object?[_left.Length + _right!.Length];
            if (left is not null)
                for (int i = 0; i < _left.Length; i++) row[i] = left[_left[i]];
            if (right is not null)
                for (int i = 0; i < _right.Length; i++) row[_left.Length + i] = right[_right[i]];
            return row;
        }
    }

    /// <summary>The columns a join publishes. Joining something already collapsed — an aggregate, a DISTINCT,
    /// a union — makes the whole join non-updatable, as Access counts updatability, so a stored column reached
    /// through one no longer stands for a row anybody can write back to. A side the join's <paramref name="kind"/> pads
    /// with Nulls is no select list's items (<see cref="OutputColumn.Projected"/>): there LibRed gives SQL's Null where
    /// ACE keeps a derived table's constant (src/LibRed/README.md).</summary>
    private static List<OutputColumn> JoinedColumns(IReadOnlyList<OutputColumn> left, IReadOnlyList<OutputColumn> right, JoinKind kind)
    {
        static IEnumerable<OutputColumn> Padded(IEnumerable<OutputColumn> side, bool padded) =>
            padded ? side.Select(c => c with { Projected = null }) : side;
        var columns = Padded(left, kind is JoinKind.Right or JoinKind.Full)
            .Concat(Padded(right, kind is JoinKind.Left or JoinKind.Full or JoinKind.OuterApply)).ToList();
        if (columns.TrueForAll(c => c.Origin == ColumnOrigin.Expression)) return columns;

        return columns
            .Select(c => c is { Source: not null, Origin: ColumnOrigin.Expression }
                ? c with { Origin = ColumnOrigin.Aggregate }
                : c)
            .ToList();
    }

    /// <summary>Runs a FROM-less <c>SELECT @@IDENTITY</c> / <c>SELECT @@ROWCOUNT</c>: evaluates each system
    /// variable against the session state and yields a single row. Each output column is named by its alias,
    /// or the variable name if unaliased.</summary>
    public ResultSet ExecuteSystemVariableSelect(SystemVariableSelectStatement statement)
    {
        var evaluator = new ExpressionEvaluator(new EvalScope([], [], null), this, _parameters, _session);
        var names = new List<string>(statement.Projection.Count);
        var row = new object?[statement.Projection.Count];
        for (int i = 0; i < statement.Projection.Count; i++)
        {
            SelectItem item = statement.Projection[i];
            row[i] = evaluator.Evaluate(item.Value);
            names.Add(item.Alias ?? ((SystemVariableExpression)item.Value).Name);
        }
        return new ResultSet(names, [row], statement.Projection
            .Select(item => DeclaredType(item.Value, []) ?? typeof(object)).ToList());
    }

    object? IScalarSubqueryRunner.ExecuteScalar(SqlStatement query, EvalScope outerScope)
    {
        query = Merged(query, outerScope);
        object? value = ScalarValue(query, outerScope);
        // A scalar subquery writes a Variant out as text (verified vs ACE: one added to itself concatenates).
        return value is not null && ScalarSubqueryColumn(query) is { Variant: true }
            ? ExpressionEvaluator.ConcatText(value)
            : value;
    }

    /// <summary><paramref name="query"/> as ACE runs it inside the derived tables around it, which it merges: a column of
    /// one that projects a written value — reading no column and no aggregate — is that value in the subquery's WHERE and
    /// HAVING, no value of the outer row (<see cref="OutputColumn.Projected"/>; verified vs ACE: with an index on Y,
    /// <c>EXISTS (… WHERE SI.Y = D.L AND SI.ID &gt; 0)</c> over <c>1 AS L</c> finds the True row as <c>SI.Y = 1</c>
    /// does, and so does <c>L + 0</c>; unqualified and in a HAVING alike). Every reading of the subquery — hoisted,
    /// decorrelated or row by row — starts from this.</summary>
    private SqlStatement Merged(SqlStatement query, EvalScope outerScope)
    {
        if (Merges.TryGetValue(query, out SqlStatement? merged))
            return merged;
        if (query is not SelectStatement select || select.Where is null && select.Having is null)
            return Merges[query] = query;
        PlanNode? body = null;
        bool changed = false;
        Expression? where = select.Where is { } w ? Replaced(w, Outer) : null, having = select.Having is { } h ? Replaced(h, Outer) : null;
        return Merges[query] = changed ? select with { Where = where, Having = having } : query;

        // An enclosing column, qualified as the enclosing query names it, and a written value where it projects one.
        Expression? Outer(ColumnReference reference)
        {
            Expression? merged = OutputColumn.Find(outerScope.AllColumns(), reference, _database.Catalog.Names) is { } column
                // A name the subquery's own FROM has is its own column.
                && Planning.IndexSelection.ResolveColumn(reference, body ??= QueryPlanner.PlanStatement(query, _database), _database) is null
                    ? column.Projected is { } projected && Planning.IndexSelection.IsWritten(projected) ? projected
                        : reference.Table is null && column.Qualifier is { } qualifier ? reference with { Table = qualifier } : null
                    : null;
            changed |= merged is not null;
            return merged;
        }
    }

    /// <summary><paramref name="e"/> with each column it names replaced by what <paramref name="by"/> gives for it, where
    /// that is not null.</summary>
    private static Expression Replaced(Expression e, Func<ColumnReference, Expression?> by) =>
        JoinPredicateHoisting.Substitute(e, x => x is ColumnReference reference ? by(reference) : null);

    /// <summary><paramref name="item"/> as ACE takes it, the derived tables it reads merged: each column it names that a
    /// select list computes (<see cref="OutputColumn.Projected"/>) as that item (verified vs ACE: <c>E.L + 0</c> over
    /// <c>1 AS L</c> is looked up as the written <c>1 + 0</c>).</summary>
    private Expression Composed(Expression item, IReadOnlyList<OutputColumn> columns) =>
        Replaced(item, reference => OutputColumn.Find(columns, reference, _database.Catalog.Names)?.Projected);

    private object? ScalarValue(SqlStatement query, EvalScope outerScope)
    {
        if (HoistedScalar.TryGetValue(query, out object? hoisted))
            return hoisted;

        if (TryHoist(query, outerScope, ScalarOf, out object? once))
            return HoistedScalar[query] = once;

        // A correlated aggregate is one grouped pass over the body rather than one aggregate per outer row.
        if (!ScalarSemiJoins.TryGetValue(query, out ScalarAggregateSemiJoin? semi))
        {
            // Only a plain SELECT is analysable: the rewrite reads the body's projection, FROM and WHERE, none of
            // which a set operation or a table value constructor has. Declining costs speed, never correctness —
            // the per-row path below runs the body as written.
            ScalarSemiJoins[query] = semi = query is SelectStatement scalarBody
                ? ScalarAggregateSemiJoin.TryBuild(
                    scalarBody, outerScope.AllColumns(),
                    outerScope.VisibleAliases().ToHashSet(_database.Catalog.Names), _database)
                : null;
        }

        if (semi is null)
            return ScalarOf(outerScope);

        DecorrelationGate gate = Gate(query);
        if (gate.Ready)
            return semi.Evaluate(this, new ExpressionEvaluator(outerScope, this, _parameters, _session));

        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        object? perRow = ScalarOf(outerScope);
        gate.Charge(started);
        return perRow;

        object? ScalarOf(EvalScope? scope)
        {
            var (_, rows) = Execute(SubqueryPlan(query, outerScope), scope);
            using IEnumerator<object?[]> row = rows.GetEnumerator();
            if (!row.MoveNext())
                return null; // no rows → NULL
            object? value = row.Current.Length > 0 ? row.Current[0] : null;
            // A second row is refused rather than one of them picked (verified vs ACE, in the SELECT list and in WHERE).
            return row.MoveNext()
                ? throw new InvalidOperationException("At most one record can be returned by this subquery.")
                : value;
        }
    }

    bool IScalarSubqueryRunner.ExecuteExists(SqlStatement query, EvalScope outerScope, bool negated)
    {
        query = Merged(query, outerScope);
        // An EXISTS that doesn't depend on the outer row at all has one answer for the whole statement.
        if (HoistedExists.TryGetValue(query, out bool hoisted))
            return hoisted;

        if (TryHoist(query, outerScope, ExistsOf, out bool once))
            return HoistedExists[query] = once;

        // A correlated EXISTS runs once per outer row, so if it can be turned into a hash semi-join the body is
        // executed once for the whole statement instead of once per row. See ExistsSemiJoin for the measurements.
        if (!SemiJoins.TryGetValue(query, out ExistsSemiJoin? semi))
        {
            // As in ExecuteScalar: only a plain SELECT can be decorrelated, and declining is the safe direction.
            SemiJoins[query] = semi = query is SelectStatement existsBody
                ? ExistsSemiJoin.TryBuild(
                    existsBody, outerScope.AllColumns(),
                    outerScope.VisibleAliases().ToHashSet(_database.Catalog.Names), _database)
                : null;
        }

        if (semi is null || (negated && semi.ComparesTruth))
        {
            return ExistsOf(outerScope);
        }

        DecorrelationGate gate = Gate(query);
        if (gate.Ready || semi.ComparesTruth)
        {
            return semi.Matches(this, new ExpressionEvaluator(outerScope, this, _parameters, _session));
        }

        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        bool perRow = ExistsOf(outerScope);
        gate.Charge(started);
        return perRow;

        bool ExistsOf(EvalScope? scope)
        {
            var (_, r) = Execute(SubqueryPlan(query, outerScope, lookup: !negated && SubqueryCorrelation.IsLookup(query)), scope);
            return r.Any();
        }
    }

    /// <summary>
    ///     Tries to evaluate a subquery once for the whole statement, which is valid exactly when its result does
    ///     not depend on the outer row. See <see cref="SubqueryHoisting" /> for why this takes two checks: a
    ///     static one for qualified outer references (which a conditional could hide from any single evaluation),
    ///     and this trial run with <b>no outer scope</b>, which settles unqualified references by letting the
    ///     evaluator's own resolver fail on anything that would bind outward.
    /// </summary>
    /// <remarks>
    ///     Catching broadly is safe in the harmless direction: a body that throws for an unrelated reason is
    ///     recorded as correlated and re-run per row, which raises the same error the caller would have seen
    ///     anyway. A subquery is a SELECT, so the abandoned attempt has no side effects.
    /// </remarks>
    private bool TryHoist<T>(SqlStatement query, EvalScope outerScope, Func<EvalScope?, T> run, out T result)
    {
        result = default!;
        if (Correlated.Contains(query)) return false;
        // Remembered as the failed trial run below is: the subquery and the aliases around it are the same every row.
        if (SubqueryHoisting.MayReferenceOuter(query, outerScope.VisibleAliases().ToHashSet(_database.Catalog.Names)))
        {
            Correlated.Add(query);
            return false;
        }

        try
        {
            result = run(null);
            return true;
        }
        catch (Exception)
        {
            Correlated.Add(query);
            return false;
        }
    }

    /// <summary>
    ///     Runs a decorrelated subquery body once and hashes the values it correlates on. Tuples containing a null
    ///     are dropped: a null can never satisfy an equi-predicate, exactly as the hash join's build phase does.
    /// </summary>
    /// <param name="keyQuery">The decorrelated subquery body, projecting its correlation columns.</param>
    /// <param name="keyWidth">How many of that projection's leading columns make up a key.</param>
    /// <param name="trackNullTail">
    ///     For <c>IN</c>, whose last key column is the subquery's own output rather than a correlation. A null
    ///     there is not "no match" but SQL's UNKNOWN, so instead of dropping the row its correlation prefix goes
    ///     to <c>NullTailKeys</c> — that is how the caller learns the column held a null for a given outer row.
    ///     A null in the correlation prefix still drops the row from both sets.
    /// </param>
    /// <param name="nullSafe">
    ///     Per correlation column, whether a null there is a value to be hashed rather than a row to discard. See
    ///     <see cref="CorrelationSplit.NullSafe" />.
    /// </param>
    /// <param name="keyTypes">Per key column, the type it is hashed as. See <see cref="CorrelationSplit.KeyTypes" />.</param>
    internal (HashSet<object?[]> Keys, HashSet<object?[]> NullTailKeys) BuildSemiJoinKeys(
        SelectStatement keyQuery, int keyWidth, IReadOnlyList<bool> nullSafe, IReadOnlyList<Type?> keyTypes,
        bool trackNullTail = false)
    {
        var keys = new HashSet<object?[]>(new HashKeyComparer(TextComparer));
        var nullTail = new HashSet<object?[]>(new HashKeyComparer(TextComparer));
        var (_, rows) = Execute(SubqueryPlan(keyQuery, new EvalScope([], [], null)), null);
        foreach (object?[] row in rows)
        {
            if (row.Length < keyWidth)
            {
                continue;
            }

            // The correlation prefix — every column but the IN value, which is the whole key for EXISTS.
            int prefix = trackNullTail ? keyWidth - 1 : keyWidth;
            var key = new object?[keyWidth];
            var usable = true;
            for (var i = 0; i < prefix && usable; i++)
            {
                usable = (key[i] = ExpressionEvaluator.AsColumnType(row[i], keyTypes[i], currency: false)) is not null
                    || (i < nullSafe.Count && nullSafe[i]);
            }

            if (!usable)
            {
                continue;
            }

            if (!trackNullTail)
            {
                keys.Add(key);
            }
            else if ((key[prefix] = ExpressionEvaluator.AsColumnType(row[prefix], keyTypes[prefix], currency: false)) is null)
            {
                nullTail.Add(key[..prefix]);
            }
            else
            {
                keys.Add(key);
            }
        }

        return (keys, nullTail);
    }

    /// <summary>
    ///     Runs a decorrelated aggregate body grouped by its correlation columns, mapping each key tuple to the one
    ///     value that group aggregated to. Key tuples containing a null are dropped, as in
    ///     <see cref="BuildSemiJoinKeys" />; the aggregate itself may legitimately be null (<c>SUM</c> of nulls).
    /// </summary>
    internal Dictionary<object?[], object?> BuildGroupedAggregate(
        SelectStatement keyQuery, int keyWidth, IReadOnlyList<bool> nullSafe, IReadOnlyList<Type?> keyTypes)
    {
        var values = new Dictionary<object?[], object?>(new HashKeyComparer(TextComparer));
        PlanNode plan = SubqueryPlan(keyQuery, new EvalScope([], [], null));
        // The groups are made in the type each key is compared as, so the values that compare equal are one group.
        if (keyTypes.Any(t => t is not null) && plan is AggregateNode grouped)
            plan = grouped with { KeyTypes = keyTypes };
        var (_, rows) = Execute(plan, null);
        foreach (object?[] row in rows)
        {
            if (row.Length <= keyWidth)
            {
                continue;
            }

            var key = new object?[keyWidth];
            var usable = true;
            for (var i = 0; i < keyWidth && usable; i++)
            {
                usable = (key[i] = ExpressionEvaluator.AsColumnType(row[i], keyTypes[i], currency: false)) is not null
                    || (i < nullSafe.Count && nullSafe[i]);
            }

            if (usable)
            {
                // Grouping is by exactly these columns, so a key cannot repeat; indexing rather than Add would
                // hide it if that ever stopped holding, so let a duplicate throw.
                values.Add(key, row[keyWidth]);
            }
        }

        return values;
    }

    /// <summary>
    ///     What an aggregate call evaluates to over an empty group — <c>COUNT</c> is 0 where <c>SUM</c>/<c>MIN</c>
    ///     are null. This is what a correlated aggregate returns for an outer row with no matching inner rows, and
    ///     it comes from the same computation the per-row path uses so the two cannot disagree.
    /// </summary>
    internal object? EmptyGroupAggregate(FunctionCall call)
    {
        try
        {
            return new GroupAggregate(this, new AggregateSpec(this, call, [])).Result(Eval([], [], null));
        }
        catch (InvalidOperationException)
        {
            return null; // As in ExecuteAggregate: a call that can't be computed here isn't ours to compute.
        }
    }

    (bool Found, bool HasNull)? IScalarSubqueryRunner.ExecuteInSubquery(
        SqlStatement query, Expression value, object? evaluated, EvalScope outerScope)
    {
        query = Merged(query, outerScope);
        // An uncorrelated IN needs nothing from here: ExecuteColumn hoists it, so the body already runs once and
        // the caller's loop walks a cached list. TryBuildForIn declines it too (there are no correlation keys).
        if (!InSemiJoins.TryGetValue(query, out ExistsSemiJoin? semi))
        {
            InSemiJoins[query] = semi = query is SelectStatement inBody
                ? ExistsSemiJoin.TryBuildForIn(
                    inBody, value, outerScope.AllColumns(),
                    outerScope.VisibleAliases().ToHashSet(_database.Catalog.Names), _database)
                : null;
        }

        // Not ready yet: decline, and the caller's loop runs the body through ExecuteColumn, which charges the gate.
        return semi is not null && Gate(query).Ready
            ? semi.ContainsValue(this, new ExpressionEvaluator(outerScope, this, _parameters, _session), evaluated)
            : null;
    }

    (bool Found, bool HasNull)? IScalarSubqueryRunner.LookupHoistedIn(SqlStatement query, object value) =>
        HoistedInSets.TryGetValue(Merges.GetValueOrDefault(query, query), out HoistedInSet? set) ? set?.Lookup(value) : null;

    // A SELECT of one table or derived table, DISTINCT or not, is a lookup; one with TOP or a join is not, and a grouped
    // one is for a written value only (verified vs ACE: 1 and T.V * 1 IN (SELECT DISTINCT Y …) and (SELECT Q.Y FROM
    // (SELECT Y …) AS Q) hold True, IN (SELECT TOP 2 Y …) and a joined body neither, (SELECT Y … GROUP BY Y) only 1).
    bool IScalarSubqueryRunner.LooksUpByIndex(SqlStatement query, bool joined)
    {
        if (!IndexLookups.TryGetValue(query, out (bool Written, bool Joined) reads))
            IndexLookups[query] = reads = query is SelectStatement
            {
                Projection: [{ Value: ColumnReference column }], From: NamedTable or SubqueryTable, Top: null, DistinctRow: false,
            } select && QueryPlanner.PlanStatement(query, _database) is var plan
                ? (Planning.IndexSelection.LooksUpByIndex(plan, column, select.Where, joined: false, _database),
                    select.GroupBy.Count == 0 && Planning.IndexSelection.LooksUpByIndex(plan, column, select.Where, joined: true, _database))
                : (false, false);
        return joined ? reads.Joined : reads.Written;
    }

    IEnumerable<object?> IScalarSubqueryRunner.ExecuteColumn(SqlStatement query, EvalScope outerScope)
    {
        query = Merged(query, outerScope);
        if (HoistedColumn.TryGetValue(query, out List<object?>? hoisted))
            return hoisted;

        if (TryHoist(query, outerScope, ColumnOf, out List<object?>? once))
        {
            // Built here rather than lazily on first probe: this is the one place that knows the body was
            // hoisted, and the set is only ever worth building for a body that runs once.
            HoistedInSets[query] = HoistedInSet.TryBuild(once!, TextComparer, SeeksDoubleIndex(query));
            return HoistedColumn[query] = once!;
        }

        // This is the per-row cost of an IN, so it is what the gate measures — the membership comparison the caller
        // then does over the returned values is negligible beside running the body.
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        List<object?> values = ColumnOf(outerScope);
        Gate(query).Charge(started);
        return values;

        List<object?> ColumnOf(EvalScope? scope)
        {
            var (_, rows) = Execute(SubqueryPlan(query, outerScope), scope);
            // Materialize: the outer scope is reused across the enclosing row loop, so don't defer.
            return rows.Select(r => r.Length > 0 ? r[0] : null).ToList();
        }
    }

    /// <summary>Whether an IN's body reads an indexed Double column and nothing else — <c>SELECT c FROM t</c> — which ACE
    /// answers by seeking that index, so compares a Single with it as a Double (measured).</summary>
    private bool SeeksDoubleIndex(SqlStatement query) =>
        query is SelectStatement
        {
            From: NamedTable table, Projection: [{ Value: ColumnReference column }], IsSelectStar: false, Where: null,
            GroupBy.Count: 0, Having: null, Distinct: false, DistinctRow: false, Top: null, Offset: null,
        }
        && ExternalDatabases.Open(_database, table.Database).Catalog.FindTable(table.Name) is { } def
        && def.FindColumn(column.Column) is { Type: LibRed.Catalog.JetDataType.Double } indexed
        && Planning.IndexSelection.LeadsIndex(def, indexed);

    /// <summary>
    /// A crosstab: the TRANSFORM's SELECT, one row per group, followed by a column per pivot value holding the
    /// TRANSFORM value for that row's group and that pivot value, or Null where the group has no rows with it.
    /// </summary>
    /// <remarks>
    /// <para>It runs as two grouped queries over the same FROM and WHERE: the SELECT itself, which gives the rows, their
    /// order and any further aggregates (a row total counts every row of the group, an IN list's or not), and the
    /// value grouped by the same keys and the pivot. Both carry the GROUP BY keys, which is what matches a cell to its
    /// row, folded as any GROUP BY folds them (<see cref="GroupKey"/>).</para>
    /// <para>The pivot columns are a PIVOT IN list's headings, in their order and whatever the data holds, or else
    /// every pivot value met, ascending with Null first. A column is named by its value as CStr writes it, trimmed,
    /// with <c>.</c>, <c>!</c>, <c>[</c> and <c>]</c> made <c>_</c>, and Null or the empty string named <c>&lt;&gt;</c>;
    /// a heading is named by its own text, made the same way (all verified vs ACE). Text values that fold together are
    /// one column, named by the value its group came back with — ACE's choice among them is not stable, so is not
    /// modelled.</para>
    /// </remarks>
    private (IReadOnlyList<OutputColumn> Columns, IEnumerable<object?[]> Rows) ExecuteCrosstab(
        TransformStatement transform, EvalScope? outer)
    {
        SelectStatement select = transform.Select;
        if (!QueryPlanner.HasAggregate(transform.Value))
            throw new InvalidOperationException("Your query does not include the TRANSFORM value as part of an aggregate function.");
        if (select.OrderBy.Any(o => QueryPlanner.HasAggregate(o.Value)))
            throw new InvalidOperationException("Cannot have aggregate function in ORDER BY clause.");

        IReadOnlyList<Expression> keys = select.GroupBy;
        int width = select.Projection.Count;
        List<SelectItem> keyItems = [.. keys.Select((key, i) => new SelectItem(key, $"$key{i}"))];
        var rows = Run(select with { Projection = [.. select.Projection, .. keyItems] });
        var cells = Run(new SelectStatement(
            [.. keyItems, new SelectItem(transform.Pivot, "$pivot"), new SelectItem(transform.Value, "$value")],
            IsSelectStar: false, select.From, select.Where, [.. keys, transform.Pivot], Having: null, OrderBy: [], Top: null));

        // Each group's cells by pivot value, and every pivot value with the value it was first met as.
        var byGroup = new Dictionary<GroupKey, Dictionary<GroupKey, object?>>();
        var pivots = new Dictionary<GroupKey, object?>();
        foreach (object?[] cell in cells.Rows)
        {
            var pivot = new GroupKey([cell[keys.Count]], TextComparer);
            pivots.TryAdd(pivot, cell[keys.Count]);
            var group = new GroupKey(cell[..keys.Count], TextComparer);
            if (!byGroup.TryGetValue(group, out Dictionary<GroupKey, object?>? values))
                byGroup[group] = values = [];
            values[pivot] = cell[^1];
        }

        List<string> names;
        var columnOf = new Dictionary<GroupKey, int>();
        if (transform.Headings is { } fixedHeadings)
        {
            List<PivotHeading> headings = [.. fixedHeadings];
            names = [.. headings.Select(h => HeadingName(h.Text))];
            foreach ((GroupKey pivot, object? value) in pivots)
                columnOf[pivot] = headings.FindIndex(h => Matches(value, h.Value.Value));
        }
        else
        {
            List<GroupKey> ordered = [.. pivots.Keys];
            ordered.Sort((a, b) => ExpressionEvaluator.CompareForSort(a.Values[0], b.Values[0], TextComparer));
            names = [.. ordered.Select(p => HeadingName(pivots[p] is { } value ? LibRed.Storage.Types.VbaText.Of(value) : null))];
            for (int i = 0; i < ordered.Count; i++) columnOf[ordered[i]] = i;
        }

        OutputColumn valueColumn = cells.Columns[^1];
        List<OutputColumn> columns = [.. rows.Columns.Take(width), .. names.Select(n => valueColumn with { Qualifier = null, Name = n, Source = null, Reads = null })];
        var output = new List<object?[]>();
        foreach (object?[] row in rows.Rows)
        {
            var result = new object?[width + names.Count];
            Array.Copy(row, result, width);
            if (byGroup.TryGetValue(new GroupKey(row[width..(width + keys.Count)], TextComparer), out Dictionary<GroupKey, object?>? values))
                foreach ((GroupKey pivot, object? value) in values)
                    if (columnOf[pivot] is int column and >= 0)
                        result[width + column] = value;
            output.Add(result);
        }
        return (columns, output);

        (IReadOnlyList<OutputColumn> Columns, IEnumerable<object?[]> Rows) Run(SelectStatement statement) =>
            Execute(SubqueryPlan(statement, outer), outer);

        // A heading takes the values = would call it equal to (verified vs ACE: '9' and 'A' head the 9 and the a
        // column), and a Null heading the Null ones; a value of a kind that cannot compare with it is not its.
        bool Matches(object? value, object? heading)
        {
            try { return ExpressionEvaluator.CompareForSort(value, heading, TextComparer) == 0; }
            catch (InvalidCastException) { return false; }
        }

        static string HeadingName(string? text)
        {
            string name = (text ?? "").Trim(' ').Replace('.', '_').Replace('!', '_').Replace('[', '_').Replace(']', '_');
            return name.Length == 0 ? "<>" : name;
        }
    }

    /// <summary>The optimised plan for a subquery, planned once and cached: index selection (index seeks, hash
    /// joins) is applied just like a top-level query, and the outer query's aliases are passed so a correlated
    /// predicate (<c>inner.col = outer.col</c>) becomes an index seek keyed off the outer row — a correlated
    /// subquery runs per outer row, so an unoptimised plan re-run thousands of times is what made correlated
    /// EXISTS/scalar pathological.</summary>
    private PlanNode SubqueryPlan(SqlStatement query, EvalScope? outerScope, bool lookup = false)
    {
        Dictionary<SqlStatement, PlanNode> plans = lookup ? LookupPlans : SubqueryPlans;
        if (!plans.TryGetValue(query, out PlanNode? plan))
        {
            var outerAliases = outerScope?.VisibleAliases().ToHashSet(_database.Catalog.Names);
            plans[query] = plan =
                ColumnPruning.Apply(
                    Planning.IndexSelection.Apply(QueryPlanner.PlanStatement(query, _database), _database, outerAliases,
                        lookup ? Planning.IndexSelection.Reading.ExistsLookup : Planning.IndexSelection.Reading.Alone),
                    _database.Catalog.Names);
        }
        return plan;
    }

    private LibRed.Storage.Table SourceTable(PlanNode source, string name, ExternalDatabase? database, EvalScope? outer)
    {
        // An uncorrelated source is opened once, so it needs no table-handle dictionary. The cache serves
        // the same plan re-entered for successive outer rows (correlated subqueries and APPLY).
        if (outer is null) return ExternalDatabases.Open(_database, database).OpenTable(name);
        if (!SourceTables.TryGetValue(source, out LibRed.Storage.Table? table))
            SourceTables[source] = table = ExternalDatabases.Open(_database, database).OpenTable(name);
        return table;
    }

    /// <summary>The node whose rows a returned query's select list reads (see <see cref="ExecuteQuery"/>).</summary>
    private PlanNode? _returnedSource;

    private (IReadOnlyList<OutputColumn> Columns, IEnumerable<object?[]> Rows) Execute(PlanNode node, EvalScope? outer)
    {
        var (columns, rows) = ExecuteNode(node, outer);
        if (!ReferenceEquals(node, _returnedSource))
            return (columns, rows);

        int[] yesNo = [.. Enumerable.Range(0, columns.Count)
            .Where(i => columns[i].Source is { Column.IsBitFlag: true })];
        return yesNo.Length == 0 ? (columns, rows) : (columns, rows.Select(row =>
        {
            if (!yesNo.Any(i => row[i] is null))
                return row;
            object?[] read = (object?[])row.Clone();
            foreach (int i in yesNo)
                read[i] ??= false;
            return read;
        }));
    }

    private (IReadOnlyList<OutputColumn> Columns, IEnumerable<object?[]> Rows) ExecuteNode(PlanNode node, EvalScope? outer)
    {
        switch (node)
        {
            case SingleRowNode:
                // FROM-less SELECT: one row, no columns — the projection above evaluates its constants once.
                return ([], _describing ? [] : [Array.Empty<object?>()]);

            case ValuesNode values:
                {
                    // A table value constructor as a query. The row expressions can reference outer columns — EF
                    // emits VALUES (`p`.`Int`) inside a correlated subquery — so they are evaluated against the
                    // outer scope here, on every run of the node, rather than folded once at planning time.
                    var evaluator = new ExpressionEvaluator(
                        new EvalScope([], [], outer), this, parameters: _parameters, session: _session);

                    var valueColumns = values.Rows.Count == 0
                        ? []
                        : values.Rows[0]
                            .Select((expr, i) => new OutputColumn(null, $"Expr{i + 1}", DeclaredType(expr, [])))
                            .ToList();

                    if (_describing) return (valueColumns, []);

                    var valueRows = values.Rows
                        .Select(row => row.Select(evaluator.Evaluate).ToArray())
                        .ToList();

                    return (valueColumns, valueRows);
                }

            case CrosstabNode crosstab:
                return ExecuteCrosstab(crosstab.Transform, outer);

            case ScanNode scan when scan.Database is null && Schema.InformationSchema.IsInformationSchema(scan.Table):
                {
                    // Virtual INFORMATION_SCHEMA.<view> table: materialise rows from the catalog.
                    string alias = scan.Alias ?? scan.Table;
                    var columns = Schema.InformationSchema.ColumnsOf(scan.Table)
                        .Zip(Schema.InformationSchema.ColumnTypesOf(scan.Table),
                            (name, type) => new OutputColumn(alias, name, type)).ToList();
                    return (columns, _describing ? [] : Schema.InformationSchema.Rows(scan.Table, _database.Catalog));
                }

            case ScanNode scan:
                {
                    var table = SourceTable(scan, scan.Table, scan.Database, outer);
                    string alias = scan.Alias ?? scan.Table;
                    var columns = table.Definition.Columns.Select(c => OutputColumn.Of(alias, table.Definition, c)).ToList();
                    var rows = table.Rows(ColumnPruning.Mask(table.Definition, scan.Decode));
                    return scan.RowIds
                        ? (WithRowIdColumn(columns, alias), _describing ? [] : WithRowIds(rows.WithIds()))
                        : (columns, _describing ? [] : rows);
                }

            case IndexSeekNode seek:
                {
                    var table = SourceTable(seek, seek.Table, seek.Database, outer);
                    string alias = seek.Alias ?? seek.Table;
                    var columns = table.Definition.Columns.Select(c => OutputColumn.Of(alias, table.Definition, c)).ToList();
                    if (seek.RowIds) columns = WithRowIdColumn(columns, alias);
                    if (_describing) return (columns, []);

                    // Evaluate the key(s) in the outer scope (so an index-nested-loop join can key off the outer
                    // row); a single-table seek's key is a constant/parameter.
                    var evaluator = new ExpressionEvaluator(new EvalScope([], [], outer), this, parameters: _parameters, session: _session);
                    var keyValues = new object?[table.Definition.Columns.Count];
                    var found = ExpressionEvaluator.SeekKey.Key;
                    for (int i = 0; i < seek.Keys.Count && found == ExpressionEvaluator.SeekKey.Key; i++)
                    {
                        var keyColumn = seek.Index.Columns[i].Column;
                        found = ExpressionEvaluator.TryGetSeekKey(
                            keyColumn, seek.Keys[i], evaluator.Evaluate(seek.Keys[i]), bound: false,
                            out keyValues[keyColumn.Index]);
                    }

                    // A value of another kind is not a key this index can be searched by, so the rows are found
                    // by scanning instead. The FilterNode this seek was planned under is kept whatever happens
                    // (see IndexSelection), so it re-checks every row either way and the answer is the same one
                    // the table would give with no index on it at all. A value its column cannot hold equals no row.
                    bool[]? decode = ColumnPruning.Mask(table.Definition, seek.Decode);
                    if (seek.RowIds)
                        return (columns, WithRowIds(found switch
                        {
                            ExpressionEvaluator.SeekKey.Key => table.SeekRowsWithIds(seek.Index, keyValues, decode),
                            ExpressionEvaluator.SeekKey.OtherKind => table.Rows(decode).WithIds(),
                            _ => [],
                        }));
                    return (columns, found switch
                    {
                        ExpressionEvaluator.SeekKey.Key => table.SeekRows(seek.Index, keyValues, decode),
                        ExpressionEvaluator.SeekKey.OtherKind => table.Rows(decode),
                        _ => [],
                    });
                }

            case IndexRangeSeekNode range:
                {
                    var table = SourceTable(range, range.Table, range.Database, outer);
                    string alias = range.Alias ?? range.Table;
                    var columns = table.Definition.Columns.Select(c => OutputColumn.Of(alias, table.Definition, c)).ToList();
                    if (range.RowIds) columns = WithRowIdColumn(columns, alias);
                    if (_describing) return (columns, []);

                    var evaluator = new ExpressionEvaluator(new EvalScope([], [], outer), this, parameters: _parameters, session: _session);
                    var rangeColumn = range.Index.Columns[0].Column;
                    bool seekable = true;
                    // Each bound is a key as an equality seek's value is (ExpressionEvaluator.TryGetSeekKey): one of
                    // another kind has no key range, so the rows are scanned and the FilterNode above re-checks them;
                    // one its column cannot hold is the error TryGetSeekKey raises for a bound.
                    object?[]? Bound(Expression? e)
                    {
                        if (e is null || !seekable) return null;
                        var v = new object?[table.Definition.Columns.Count];
                        if (ExpressionEvaluator.TryGetSeekKey(rangeColumn, e, evaluator.Evaluate(e), bound: true,
                                out v[rangeColumn.Index])
                            == ExpressionEvaluator.SeekKey.OtherKind)
                        {
                            seekable = false;
                            return null;
                        }
                        return v;
                    }
                    object?[]? low = Bound(range.Low), high = Bound(range.High);
                    // A BETWEEN's bounds come in either order: put the lower first, in the order the index walks.
                    if (range.Unordered && seekable
                        && low?[rangeColumn.Index] is { } lowValue && high?[rangeColumn.Index] is { } highValue
                        && ExpressionEvaluator.CompareForSort(
                            lowValue, highValue, LibRed.Storage.JetTextComparer.For(rangeColumn.Collation)) > 0)
                        (low, high) = (high, low);
                    bool[]? rangeDecode = ColumnPruning.Mask(table.Definition, range.Decode);
                    if (range.RowIds)
                        return (columns, WithRowIds(seekable
                            ? table.SeekRangeRowsWithIds(range.Index, low, high, rangeDecode)
                            : table.Rows(rangeDecode).WithIds()));
                    return (columns, seekable
                        ? table.SeekRangeRows(range.Index, low, high, rangeDecode)
                        : table.Rows(rangeDecode));
                }

            case DerivedTableNode derived:
                {
                    var (inner, rows) = Execute(derived.Input, outer);
                    return (DerivedColumns(inner, derived.Alias, derived.Columns), rows);
                }

            case FilterNode filter:
                {
                    var (columns, rows) = Execute(filter.Input, outer);
                    return (columns, FilteredRows());

                    // One scope/evaluator per enumeration, rebound per row, as in ExecuteJoin. Created inside the
                    // iterator so two enumerations of the result cannot move each other's row.
                    IEnumerable<object?[]> FilteredRows()
                    {
                        // A name two of the input's tables have is an error before any row is read, as ACE compiles
                        // it (verified: WHERE ID = 1 AND V = 2 over a join both of whose tables have ID errors with
                        // no row qualifying V = 2), not only once a row reaches it.
                        foreach (Expression reference in References(filter.Predicate))
                            if (reference is ColumnReference { Table: null } name)
                                EvalScope.Locate(columns, name, _database.Catalog.Names);
                        ExpressionEvaluator eval = Eval(columns, [], outer);
                        foreach (object?[] row in rows)
                        {
                            if (eval.Rebind(row).IsTrue(filter.Predicate))
                                yield return row;
                        }
                    }
                }

            // A lateral join re-runs its right side per left row, so it cannot go through ExecuteJoin (which
            // materialises the right side once, against the enclosing scope).
            case JoinNode { Kind: JoinKind.CrossApply or JoinKind.OuterApply } apply:
                return ExecuteApply(apply, outer);

            case JoinNode join:
                return ExecuteJoin(join, outer);

            case HashJoinNode hashJoin:
                return ExecuteHashJoin(hashJoin, outer);

            case WindowNode window:
                return ExecuteWindow(window, outer);

            case AggregateNode aggregate:
                return ExecuteAggregate(aggregate, outer);

            case SortNode sort:
                {
                    var (columns, rows) = Execute(sort.Input, outer);
                    // As in LimitNode: the count is literal/parameter/arithmetic, so an empty row scope suffices.
                    // Describing sorts nothing, so its count is not evaluated either.
                    int? bound = sort.Limit is { } lim && !_describing
                        ? Convert.ToInt32(Eval([], [], outer).Evaluate(lim), System.Globalization.CultureInfo.InvariantCulture)
                        : null;
                    return (columns, SortRows(sort.Keys, columns, outer, rows, bound, _describing ? null : sort.Ties));
                }

            case ProjectNode project:
                {
                    var (columns, rows) = Execute(project.Input, outer);

                    // The output schema is invariant across outer rows, so build (or reuse) it once. Rows are still
                    // produced fresh — only the per-item plan (which ran DeclaredType) is cached.
                    ProjectionSchema schema = ProjectionSchemaFor(project, columns);
                    var plan = schema.Plan;

                    return (schema.Columns, ProjectedRows());

                    // One scope/evaluator per enumeration, rebound per row, as in FilteredRows above.
                    IEnumerable<object?[]> ProjectedRows()
                    {
                        ExpressionEvaluator eval = Eval(columns, [], outer);
                        foreach (object?[] row in rows)
                        {
                            eval.Rebind(row);
                            var values = new object?[plan.Count];
                            for (int i = 0; i < plan.Count; i++)
                            {
                                var p = plan[i];
                                values[i] = p.InputIndex >= 0
                                    ? row[p.InputIndex]
                                    : ExpressionEvaluator.ToResultPlaces(
                                        ExpressionEvaluator.AsColumnType(
                                            p.Slot >= 0 ? row[p.Slot] : eval.Evaluate(p.Expr!), p.ConvertTo, currency: false),
                                        p.Type);
                            }

                            yield return values;
                        }
                    }
                }

            case SetOperationNode setOp:
                {
                    // Column names come from the left (leading) query, per SQL; each column's type is the one both
                    // queries' values fit, and every value is converted to it before rows are compared.
                    var (leftColumns, leftRows) = Execute(setOp.Left, outer);
                    var (rightColumns, rightRows) = Execute(setOp.Right, outer);
                    if (leftColumns.Count != rightColumns.Count)
                        return (leftColumns, ExecuteSetOp(setOp.Operator, leftRows, rightRows));
                    var columns = leftColumns.Zip(rightColumns, SetOperationColumn).ToList();
                    return (columns, ExecuteSetOp(setOp.Operator,
                        ToColumnTypes(leftRows, leftColumns, columns), ToColumnTypes(rightRows, rightColumns, columns)));
                }

            case LimitNode limit:
                {
                    var (columns, rows) = Execute(limit.Input, outer);
                    // A limit cannot change the shape, so describing leaves its counts unevaluated.
                    if (_describing) return (columns, rows);

                    // Counts are literal/parameter/arithmetic (no column refs), so an empty row scope suffices.
                    var limitEval = new ExpressionEvaluator(new EvalScope([], [], outer), this, parameters: _parameters, session: _session);

                    // OFFSET n ROWS. Applied before the take, so `OFFSET 10 FETCH NEXT 5` gives rows 11-15. A
                    // negative or zero skip is a no-op rather than an error, matching how a zero TOP is handled
                    // below; Skip is lazy, so nothing is buffered to discard.
                    if (limit.Offset is { } offsetExpr)
                    {
                        int skip = Convert.ToInt32(
                            limitEval.Evaluate(offsetExpr), System.Globalization.CultureInfo.InvariantCulture);
                        if (skip > 0)
                            rows = rows.Skip(skip);
                    }

                    // `OFFSET n ROWS` with no FETCH: skip, then return everything left.
                    if (limit.Count is null)
                        return (columns, rows);

                    object? countValue = limitEval.Evaluate(limit.Count);
                    int n = Convert.ToInt32(countValue, System.Globalization.CultureInfo.InvariantCulture);

                    // Nothing can be returned, so don't read the input at all. This matters for the PERCENT branch
                    // below, which materialises its whole input before it can compute the take — so `TOP 0 PERCENT`
                    // otherwise buffers every row only to discard all of them, once per outer row when it sits inside
                    // a correlated subquery. (Plain `TOP 0` was already cheap: Take(0) never pulls from the source.)
                    if (n <= 0)
                        return (columns, []);

                    if (!limit.Percent)
                        return (columns, rows.Take(n));

                    // TOP n PERCENT: ceil(rowCount × n / 100), verified vs ACE (10% of 9 → 1, 25% of 9 → 3,
                    // 1% of 830 → 9). Materialize to count; integer ceil-division avoids float rounding.
                    var buffered = rows.ToList();
                    int take = (int)(((long)buffered.Count * n + 99) / 100);
                    return (columns, buffered.Take(take));
                }

            case DistinctNode distinct:
                {
                    var (columns, rows) = Execute(distinct.Input, outer);
                    // A distinct row stands for however many rows shared it, so its columns are no longer single
                    // stored values that could be written back — the same standing an aggregate's have — nor the
                    // select-list items that computed them (OutputColumn.Projected).
                    return (columns.Select(c => c with { Origin = ColumnOrigin.Aggregate, Projected = null }).ToList(), Distinct(rows));
                }

            case DistinctRowNode distinctRow:
                {
                    var (columns, rows) = Execute(distinctRow.Input, outer);

                    // Which source tables (qualifiers) contribute output columns, and which exist at all.
                    var contributing = ContributingQualifiers(distinctRow.Projection, columns);
                    var all = columns.Select(c => c.Qualifier)
                        .Where(q => q is not null).Select(q => q!)
                        .ToHashSet(_database.Catalog.Names);

                    // The tables were read with their records' ids, which nothing above may see.
                    int[] kept = [.. Enumerable.Range(0, columns.Count).Where(i => columns[i].Name != RowIdColumn)];
                    var keptColumns = kept.Select(i => columns[i]).ToList();

                    // Access ignores DISTINCTROW when there is a single source table, when every table
                    // contributes output, or (our guard) when nothing does — leaving the rows untouched.
                    if (all.Count <= 1 || contributing.Count == 0 || all.All(contributing.Contains))
                        return (keptColumns, WithoutRowIds(rows));

                    // Otherwise each combination of the contributing tables' records once: a table read with its
                    // records' ids is told apart by them, so two records holding the same values are two (verified
                    // vs ACE); a derived table by all its columns.
                    var identified = columns.Where(c => c.Name == RowIdColumn).Select(c => c.Qualifier).OfType<string>()
                        .ToHashSet(_database.Catalog.Names);
                    int[] keyIndexes = Enumerable.Range(0, columns.Count)
                        .Where(i => columns[i].Qualifier is { } q && contributing.Contains(q)
                            && (columns[i].Name == RowIdColumn || !identified.Contains(q)))
                        .ToArray();
                    return (keptColumns, WithoutRowIds(DistinctByIndexes(rows, keyIndexes)));

                    IEnumerable<object?[]> WithoutRowIds(IEnumerable<object?[]> source) => kept.Length == columns.Count
                        ? source
                        : source.Select(row => kept.Select(i => row[i]).ToArray());
                }

            default:
                throw new NotSupportedException($"Plan node {node.GetType().Name} is not supported yet.");
        }
    }

    /// <summary>
    /// A set operation's column: the left query's, typed as ACE types it (verified vs ACE). A bare <c>NULL</c> takes
    /// the other query's type. Numbers widen on <see cref="CommonNumericType"/>, a Boolean counting as an Integer
    /// (-1); a GUID or binary value with anything else makes a binary column; any other mix — text, or a date with a
    /// number or a Boolean — makes a text column. An unknown type on either side leaves the column untyped. A column
    /// of Variants counts as text, and the set operation writes its values out as text (verified vs ACE).
    /// </summary>
    private static OutputColumn SetOperationColumn(OutputColumn left, OutputColumn right)
    {
        // Whatever the arms hold, the combined column is no longer any one stored column, so it carries no
        // source: a caller describing the query sees a computed column, which is what it is. Nor is it either arm's
        // select-list item (OutputColumn.Projected).
        if (right.Null)
            return left with { Source = null, Reads = null, Origin = ColumnOrigin.SetOperation, Variant = false, Projected = null };
        if (left.Null)
            return left with
            {
                ClrType = right.ClrType,
                Currency = right.Currency,
                Scale = right.Scale,
                Precision = right.Precision,
                Null = false,
                Source = null,
                Reads = null,
                Origin = ColumnOrigin.SetOperation,
                Variant = false,
                Projected = null,
            };

        // A Decimal column is Currency unless one side is a Decimal of its own, and keeps a scale both sides share.
        bool leftDecimal = left.ClrType == typeof(decimal) && !left.Currency;
        bool rightDecimal = right.ClrType == typeof(decimal) && !right.Currency;
        Type? type = left.ClrType is not { } l || right.ClrType is not { } r ? null
            : l == r ? l
            : l == typeof(Guid) || r == typeof(Guid) || l == typeof(byte[]) || r == typeof(byte[]) ? typeof(byte[])
            : AreBytes(l, r) ? typeof(byte)
            : CommonNumericType(AsInteger(l), AsInteger(r), currency: !leftDecimal && !rightDecimal) ?? typeof(string);
        bool isDecimal = type == typeof(decimal);
        OutputColumn? scaled = !isDecimal ? null
            : leftDecimal && rightDecimal
                ? (left.Scale is not null && left.Scale == right.Scale
                    ? left with { Precision = Math.Max(left.Precision ?? 0, right.Precision ?? 0) } : null)
            : leftDecimal ? left : rightDecimal ? right : null;
        return left with
        {
            ClrType = type,
            Currency = isDecimal && !leftDecimal && !rightDecimal,
            Scale = scaled?.Scale,
            Precision = scaled?.Precision,
            Source = null,
            Reads = null,
            Origin = ColumnOrigin.SetOperation,
            Variant = false,
            Projected = null,
        };
    }

    /// <summary>A Boolean as the Integer (-1 or 0) it counts as beside a number, and a <see cref="VbaByte"/> as the
    /// Integer it is to ACE as an operand (<see cref="VbaBoolean.Plain"/>); any other type as it is.</summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(type))]
    private static Type? AsInteger(Type? type) => type == typeof(bool) ? typeof(short) : VbaByte.AsOperand(type);

    /// <summary>Whether two different types are a Byte and a <see cref="VbaByte"/>, which together are the Byte both
    /// hold rather than the Integer a VbaByte is beside anything else.</summary>
    private static bool AreBytes(Type left, Type right) =>
        left == typeof(byte) && right == typeof(VbaByte) || left == typeof(VbaByte) && right == typeof(byte);

    /// <summary>The rows with each value converted to its output column's type, where the query's own column had
    /// another — or held Variants, whose values are still their own types until written out.</summary>
    private static IEnumerable<object?[]> ToColumnTypes(
        IEnumerable<object?[]> rows, IReadOnlyList<OutputColumn> from, List<OutputColumn> to)
    {
        int[] changed = Enumerable.Range(0, to.Count)
            .Where(i => to[i].ClrType is { } type && !from[i].Null && (from[i].ClrType != type || from[i].Variant))
            .ToArray();
        if (changed.Length == 0)
            return rows;
        return rows.Select(row =>
        {
            var converted = (object?[])row.Clone();
            foreach (int i in changed)
                converted[i] = ExpressionEvaluator.AsColumnType(converted[i], to[i].ClrType, from[i].Currency);
            return converted;
        });
    }

    private IEnumerable<object?[]> ExecuteSetOp(SetOperator op, IEnumerable<object?[]> left, IEnumerable<object?[]> right)
    {
        switch (op)
        {
            case SetOperator.UnionAll:
                return left.Concat(right);
            case SetOperator.Union:
                return Distinct(left.Concat(right));
            case SetOperator.Intersect:
                {
                    var keep = new HashSet<GroupKey>(right.Select(r => new GroupKey(r, TextComparer)));
                    return Distinct(left).Where(r => keep.Contains(new GroupKey(r, TextComparer)));
                }
            case SetOperator.Except:
                {
                    var remove = new HashSet<GroupKey>(right.Select(r => new GroupKey(r, TextComparer)));
                    return Distinct(left).Where(r => !remove.Contains(new GroupKey(r, TextComparer)));
                }
            default:
                throw new NotSupportedException($"Set operator {op} is not supported.");
        }
    }

    /// <summary>Yields rows with duplicates removed by structural (value-wise) equality.</summary>
    private IEnumerable<object?[]> Distinct(IEnumerable<object?[]> rows)
    {
        var seen = new HashSet<GroupKey>();
        foreach (object?[] row in rows)
            if (seen.Add(new GroupKey(row, TextComparer)))
                yield return row;
    }

    /// <summary>The name of the column a read with <see cref="ScanNode.RowIds"/> carries its records' ids in: no
    /// identifier can spell it (one takes '$' only last), so no reference resolves to it.</summary>
    private const string RowIdColumn = "$rowid";

    private static List<OutputColumn> WithRowIdColumn(List<OutputColumn> columns, string alias) =>
        [.. columns, new OutputColumn(alias, RowIdColumn, typeof(int))];

    private static IEnumerable<object?[]> WithRowIds(IEnumerable<(LibRed.Storage.RowId Id, object?[] Values)> rows) =>
        rows.Select(row => (object?[])[.. row.Values, row.Id.Packed]);

    /// <summary>Yields the first row for each distinct combination of the values at <paramref name="indexes"/>
    /// (the DISTINCTROW contributing tables' record ids, or their columns), preserving order.</summary>
    private IEnumerable<object?[]> DistinctByIndexes(IEnumerable<object?[]> rows, int[] indexes)
    {
        var seen = new HashSet<GroupKey>();
        foreach (object?[] row in rows)
        {
            var key = new object?[indexes.Length];
            for (int i = 0; i < indexes.Length; i++) key[i] = row[indexes[i]];
            if (seen.Add(new GroupKey(key, TextComparer)))
                yield return row;
        }
    }

    /// <summary>Infers a stable declared CLR type from schema and expression shape. It deliberately returns
    /// null for expressions whose result type depends on runtime coercion; the ADO layer can still fall back
    /// to a non-null runtime value in those cases without publishing misleading metadata for empty results.</summary>
    /// <summary>A ProjectNode's flattened output: the per-item plan (source input index, or an expression to
    /// evaluate, with the type its values are converted to, if any) and the resulting output columns.
    /// Structural — the same for every outer row.</summary>
    /// <remarks><c>Slot</c> is where an item that is just a column of the input finds its value, so a row reads
    /// it rather than resolving the name again; it still takes the item's conversions, which a passed-through
    /// <c>InputIndex</c> column does not. -1 sends the item through the evaluator.</remarks>
    private sealed record ProjectionSchema(
        List<(int InputIndex, Expression? Expr, NumberType Type, Type? ConvertTo, int Slot)> Plan,
        List<OutputColumn> Columns);

    /// <summary>Builds — or reuses — a ProjectNode's schema. Flattens the projection, expanding a qualified star
    /// (Table.*) into the input columns of that source (passed through by index); every other item is an
    /// evaluated expression whose declared type is derived once here. A bare <c>*</c> among them is every input column
    /// none of the others returns — none a column reference names, none a qualified star expands to — after all of
    /// them, wherever it stands, and once however often it is written (verified vs ACE). The columns are named as
    /// <see cref="OutputNames"/> has them.</summary>
    private ProjectionSchema ProjectionSchemaFor(ProjectNode project, IReadOnlyList<OutputColumn> columns)
    {
        if (_firstProjection is { } first && ReferenceEquals(first.Node, project))
            return first.Schema;
        if (_firstProjection is not null && ProjectionSchemas.TryGetValue(project, out ProjectionSchema? cached))
            return cached;

        // Metadata belongs in Columns, not in every per-row instruction: OutputColumn carries the stored
        // source and numeric facets, none of which the hot projection loop reads or needs to copy.
        var plan = new List<(int InputIndex, Expression? Expr, NumberType Type, Type? ConvertTo, int Slot)>(project.Projection.Count);
        var outputColumns = new List<OutputColumn>(project.Projection.Count);
        var outputs = new List<OutputNames.Output>(project.Projection.Count);
        var returned = new HashSet<int>();
        bool allFields = false;
        int index = 0;
        foreach (SelectItem item in project.Projection)
        {
            if (item.Value is StarExpression)
            {
                allFields = true;
                continue;
            }
            if (item.Value is QualifiedStarExpression star)
            {
                for (int ci = 0; ci < columns.Count; ci++)
                    if (_database.Catalog.Names.Equals(columns[ci].Qualifier, star.Table))
                    {
                        plan.Add((ci, null, default, null, -1));
                        outputColumns.Add(columns[ci]);
                        outputs.Add(new(index, OutputNames.Kind.Star, columns[ci].Name, columns[ci].Qualifier));
                        returned.Add(ci);
                    }
            }
            else
            {
                NumberType type = ExpressionEvaluator.NumberTypeOf(item.Value, columns, _database.Catalog.Names, e => DeclaredType(e, columns));
                // A projection item that is just a column keeps what that column was: the stored column behind
                // it, and where none stands behind it, what computed it — so a renamed union column still
                // describes itself as one.
                // The evaluator resolves this scope's columns before any outer one, so a name that is one
                // column here is that column on every row. None, or more than one, stays with the evaluator.
                int slot = item.Value is ColumnReference own ? EvalScope.Locate(columns, own, _database.Catalog.Names, throwIfAmbiguous: false) : -1;
                OutputColumn? referenced = slot >= 0 ? columns[slot] : null;
                outputs.Add(OutputNames.For(item, index, referenced?.Qualifier));
                // A resolved column already carries its type/variance. Reading those fields avoids
                // resolving the same reference again inside each expression-metadata walk.
                (Type? convertTo, bool variant) = referenced is { } boundColumn
                    ? (null, boundColumn.Variant) : ItemConversion(item.Value, columns);
                Type? declared = referenced is { ClrType: not null, Variant: false } typedColumn
                    ? typedColumn.ClrType : DeclaredType(item.Value, columns);
                outputColumns.Add(
                    OutputColumn.Computed("", declared, type, item.Value, referenced?.Source)
                        with
                    {
                        Origin = referenced?.Origin ?? ColumnOrigin.Expression, Variant = variant,
                        Reads = referenced is { } passed ? passed.Reads : ReadsOf(item.Value, columns),
                        Projected = Composed(item.Value, columns),
                    });
                // The existing pass-through instruction also covers a resolved column whose two
                // conversions are identities. Numeric result classes keep their precision/coercion path.
                int input = slot >= 0 && convertTo is null
                    && type.Class is not (NumberClass.Decimal or NumberClass.Double or NumberClass.Currency) ? slot : -1;
                plan.Add((input, item.Value, type, convertTo, slot));
                if (slot >= 0) returned.Add(slot);
            }
            index++;
        }

        if (allFields)
            for (int ci = 0; ci < columns.Count; ci++)
                if (returned.Add(ci))
                {
                    plan.Add((ci, null, default, null, -1));
                    outputColumns.Add(columns[ci]);
                    outputs.Add(new(index, OutputNames.Kind.Star, columns[ci].Name, columns[ci].Qualifier));
                }

        string[] names = OutputNames.Of(outputs, _database.Catalog.Names);
        for (int i = 0; i < outputColumns.Count; i++)
            outputColumns[i] = outputColumns[i] with { Name = names[i] };
        var schema = new ProjectionSchema(plan, outputColumns);
        // A single projection needs no dictionary or identity hash. Additional nested projections
        // retain the existing reference-keyed lookup and the same execution-scoped lifetime.
        if (_firstProjection is null) _firstProjection = (project, schema);
        else ProjectionSchemas[project] = schema;
        return schema;
    }

    private Type? DeclaredType(Expression expression, IReadOnlyList<OutputColumn> columns)
    {
        // A Variant or a Mixed value is text wherever it is written out.
        if (VarianceOf(expression, columns) != Variance.None)
            return typeof(string);

        switch (expression)
        {
            case LiteralExpression { Value: { } value }:
                return value.GetType();
            case LiteralExpression:
                return null;
            // A parameter is typed by the value bound to it, as a literal is by its own — so `d + @p` declares the
            // date it returns rather than nothing, which left the reader to guess from the first row. The value is
            // the one the engine sees: the ADO layer has already turned a TimeSpan or TimeOnly into a DateTime.
            case ParameterExpression parameter:
                return _parameters.TypeOf(parameter.Name);
            case ColumnReference column:
                return DeclaredColumnType(column, columns)
                    ?? (ExpressionEvaluator.IsNiladicFunction(column) ? DeclaredType(new FunctionCall(column.Column, []), columns) : null);
            case SystemVariableExpression variable:
                return variable.Name.Equals("ROWCOUNT", StringComparison.OrdinalIgnoreCase)
                    ? typeof(int) : _session?.LastIdentity?.GetType();
            case ExistsExpression or InSubqueryExpression or InListExpression or BetweenExpression:
                return typeof(bool);
            case ScalarSubquery subquery:
                return ScalarSubqueryColumn(subquery.Query)?.ClrType;
            case UnaryExpression unary:
                return unary.Operator is UnaryOperator.Not or UnaryOperator.IsNull or UnaryOperator.IsNotNull
                    or UnaryOperator.IsTrue or UnaryOperator.IsNotTrue or UnaryOperator.IsFalse or UnaryOperator.IsNotFalse
                    ? typeof(bool) : DeclaredUnaryType(unary.Operator, OperandType(unary.Operand, columns));
            case BinaryExpression binary:
                if (binary.Operator is BinaryOperator.Equal or BinaryOperator.NotEqual
                    or BinaryOperator.LessThan or BinaryOperator.LessThanOrEqual
                    or BinaryOperator.GreaterThan or BinaryOperator.GreaterThanOrEqual
                    or BinaryOperator.And or BinaryOperator.Or or BinaryOperator.Xor or BinaryOperator.Eqv
                    or BinaryOperator.Imp or BinaryOperator.Like or BinaryOperator.In
                    or BinaryOperator.IsDistinctFrom or BinaryOperator.IsNotDistinctFrom)
                    return typeof(bool);
                if (binary.Operator == BinaryOperator.Concat)
                    return typeof(string);
                // A Mixed value beside text may concatenate, so the two add as text (verified vs ACE: '8' and '8' are
                // '88', and 2 and '9' are '11').
                if (binary.Operator == BinaryOperator.Add
                    && (VarianceOf(binary.Left, columns) == Variance.Mixed && IsPlainText(binary.Right, columns)
                        || VarianceOf(binary.Right, columns) == Variance.Mixed && IsPlainText(binary.Left, columns)))
                    return typeof(string);
                Type? left = OperandType(binary.Left, columns);
                Type? right = OperandType(binary.Right, columns);
                // A date plus or less a span is a date — ExpressionEvaluator.IsSpan, which the evaluator moves it by.
                if (left == typeof(DateTime) && IsSpan(binary.Right)
                    && binary.Operator is BinaryOperator.Add or BinaryOperator.Subtract
                    || right == typeof(DateTime) && IsSpan(binary.Left) && binary.Operator == BinaryOperator.Add)
                    return typeof(DateTime);
                return DoubleWhereAceSays(binary, DeclaredBinaryType(binary.Operator, left, right), columns);
            case FunctionCall function:
                return DeclaredFunctionType(function, columns);
            case CaseExpression @case:
                return DeclaredCaseType(@case, columns);
            default:
                return null;
        }
    }

    /// <summary>A Decimal that ACE gives a Double column is a Double (<see cref="ExpressionEvaluator.NumberTypeOf"/>;
    /// <see cref="ExpressionEvaluator.ToResultPlaces"/> converts its value): DOUBLE * 1.11, 1.5 * 1.25, DECIMAL(18,4)
    /// * 1.11, Currency * Double.</summary>
    private Type? DoubleWhereAceSays(Expression expression, Type? declared, IReadOnlyList<OutputColumn> columns) =>
        declared == typeof(decimal)
        && ExpressionEvaluator.NumberTypeOf(expression, columns, _database.Catalog.Names, e => DeclaredType(e, columns)).Class == NumberClass.Double
            ? typeof(double) : declared;

    /// <summary>
    /// What ACE's expression service makes of a value beyond its type (verified vs ACE, over OLE DB, for IIF, SWITCH
    /// and CHOOSE; CASE, COALESCE, GREATEST and LEAST, which ACE does not have, take IIF's rule).
    /// <para>A <b>Variant</b> — <c>CVar(x)</c>, Access's <c>Nz</c> (verified vs Access), a Variant plus a Variant, a
    /// Mixed value or text, a negated one, a column or scalar subquery holding them, and a choice whose values all are — keeps its own type through an
    /// expression and through a derived table, so <c>X + X</c> over <c>CVar(B) AS X</c> still adds. A result, a
    /// scalar subquery and a set operation write it out as text, as CStr writes it.</para>
    /// <para>A <b>Mixed</b> value is a choice whose values disagree in kind — text beside anything else, or a Variant
    /// beside anything that is not one — or a negated one. It is text wherever it is written out, a derived table
    /// included, so <c>X + X</c> over <c>IIF(…, T, 2) AS X</c> concatenates.</para>
    /// <para>Both sort, group and take Min, Max, First and Last as their text, so 10 sorts before 3. As the operand of
    /// anything else — arithmetic, a function, an aggregate, another choice — each counts as a Double.</para>
    /// </summary>
    private enum Variance { None, Variant, Mixed }

    private Variance VarianceOf(Expression expression, IReadOnlyList<OutputColumn> columns)
    {
        switch (expression)
        {
            // CVar(Null) is left untyped, as a bare Null is. ACE makes it a Variant, and a union with an arm of them a
            // text column; EFCore.Jet writes it for every projected Null, and LibRed keeps such a union typed from its
            // other arm.
            case FunctionCall { Arguments: [var argument] } function
                when TextFold.Fold(function.Name.TrimEnd('$'), TextFold.Letters.None, out _) is "CVAR":
                return argument is LiteralExpression { Value: null } ? Variance.None : Variance.Variant;
            // Access's Nz always gives a Variant, whatever it is given (verified vs Access): Nz(K, 0) writes "0".
            case FunctionCall function when TextFold.Fold(function.Name.TrimEnd('$'), TextFold.Letters.None, out _) is "NZ":
                return Variance.Variant;
            case ColumnReference reference:
                return OutputColumn.Find(columns, reference, _database.Catalog.Names) is { Variant: true } ? Variance.Variant : Variance.None;
            case ScalarSubquery subquery:
                return ScalarSubqueryColumn(subquery.Query) is { Variant: true } ? Variance.Variant : Variance.None;
            case UnaryExpression { Operator: UnaryOperator.Negate } negation:
                return VarianceOf(negation.Operand, columns);
            // Only + keeps a Variant, and only beside something that may concatenate; the other operators, and +
            // beside a number, make a number.
            case BinaryExpression { Operator: BinaryOperator.Add } add:
                {
                    Variance left = VarianceOf(add.Left, columns), right = VarianceOf(add.Right, columns);
                    if (left != Variance.Variant && right != Variance.Variant)
                        return Variance.None;
                    (Variance other, Expression otherSide) = left == Variance.Variant ? (right, add.Right) : (left, add.Left);
                    return other != Variance.None || DeclaredType(otherSide, columns) == typeof(string)
                        ? Variance.Variant : Variance.None;
                }
            case CaseExpression @case:
                return ChoiceVariance(CaseResults(@case), columns);
            case FunctionCall function when ExpressionFunctions<Expression>.ChoiceArms(function.Name, function.Arguments) is { } arms:
                return ChoiceVariance(arms, columns);
            default:
                return Variance.None;
        }
    }

    /// <summary>A choice's variance: a Variant when every value is one, Mixed when only some are, or when text stands
    /// beside another known kind. A bare Null is no value, and a Mixed value counts as the Double it is as an operand
    /// — so a choice between one and a number is a number.</summary>
    private Variance ChoiceVariance(IEnumerable<Expression> arms, IReadOnlyList<OutputColumn> columns)
    {
        List<Expression> values = [.. arms.Where(a => a is not LiteralExpression { Value: null })];
        if (values.Count == 0)
            return Variance.None;
        List<Variance> variances = [.. values.Select(a => VarianceOf(a, columns))];
        if (variances.TrueForAll(v => v == Variance.Variant))
            return Variance.Variant;
        if (variances.Contains(Variance.Variant))
            return Variance.Mixed;
        List<Type?> types = [.. values.Select((a, i) => variances[i] == Variance.Mixed ? typeof(double) : DeclaredType(a, columns))];
        return types.TrueForAll(t => t is not null) && types.Contains(typeof(string)) && types.Exists(t => t != typeof(string))
            ? Variance.Mixed : Variance.None;
    }

    /// <summary>The type an expression counts as where it is an operand: a Variant or a Mixed value as a Double.</summary>
    private Type? OperandType(Expression expression, IReadOnlyList<OutputColumn> columns) =>
        VarianceOf(expression, columns) != Variance.None ? typeof(double) : DeclaredType(expression, columns);

    /// <summary>Whether <paramref name="expression"/> is text that is neither a Variant nor a Mixed value.</summary>
    private bool IsPlainText(Expression expression, IReadOnlyList<OutputColumn> columns) =>
        VarianceOf(expression, columns) == Variance.None && DeclaredType(expression, columns) == typeof(string);

    /// <summary>Whether a choice, a Variant or a Mixed value appears anywhere in <paramref name="expression"/> — each
    /// of which can hold a value of another type than the one it declares.</summary>
    private bool HoldsChoiceOrVariance(Expression expression, IReadOnlyList<OutputColumn> columns) =>
        expression is CaseExpression
        || expression is FunctionCall function && ExpressionFunctions<Expression>.ChoiceArms(function.Name, function.Arguments) is not null
        || VarianceOf(expression, columns) != Variance.None
        || (expression.Operands()?.Any(o => HoldsChoiceOrVariance(o, columns)) ?? false);

    /// <summary>
    /// What a projected value is converted to, and whether its column holds Variants. A Variant is left as it is and
    /// written out later. Anything else holding a choice, a Variant or a Mixed value becomes the type it declares,
    /// which its values need not already have — a Mixed value becomes text, a Variant date plus 1 a Double, and
    /// <c>IIF(…, D, 2) + 1</c> a date where the choice picks the 2. A choice with an arm of unknown type declares
    /// nothing, so nothing is converted. Neither is anything else, but for Long arithmetic and DateDiff, which past a Long
    /// are a Double (ExpressionFunctions.Arithmetic and DateDiff) that their Long column cannot hold: storing it there is
    /// the overflow (verified vs ACE: <c>SELECT [Qty]*1000000000</c> over 7 fails, where <c>([Qty]*1000000000) &amp; ''</c>
    /// is 7000000000, and <c>SELECT DateDiff('s', #1970-01-01#, #0101-01-01#)</c> fails the same way).
    /// </summary>
    private (Type? ConvertTo, bool Variant) ItemConversion(Expression expression, IReadOnlyList<OutputColumn> columns) =>
        VarianceOf(expression, columns) == Variance.Variant
            ? (null, true)
            : (HoldsChoiceOrVariance(expression, columns)
                || expression is BinaryExpression { Operator: BinaryOperator.Add or BinaryOperator.Subtract or BinaryOperator.Multiply }
                    && DeclaredType(expression, columns) == typeof(int)
                    && ExpressionEvaluator.NumberTypeOf(expression, columns, _database.Catalog.Names, e => DeclaredType(e, columns)).Class == NumberClass.Whole
                || expression is FunctionCall call && TextFold.Fold(call.Name.TrimEnd('$'), TextFold.Letters.None, out _) is "DATEDIFF"
                ? DeclaredType(expression, columns) : null, false);

    /// <summary>Which of <paramref name="keys"/> compare as text: a Variant or a Mixed value sorts, groups and takes
    /// Min, Max, First and Last as its text.</summary>
    private bool[] ComparedAsText(IEnumerable<Expression> keys, IReadOnlyList<OutputColumn> columns) =>
        [.. keys.Select(k => VarianceOf(k, columns) != Variance.None)];

    /// <summary>A value as it compares: its text, where <paramref name="asText"/>.</summary>
    private static object? Compared(object? value, bool asText) =>
        asText && value is not null ? ExpressionEvaluator.ConcatText(value) : value;

    /// <summary>A scalar subquery's one column, found by describing its plan: the type it declares, and whether it
    /// holds Variants. Describing reads no row and evaluates nothing, so a correlated subquery never needs the outer
    /// row it cannot have here; a column only that row could type is left untyped. Its values already come back in
    /// this type — each is the subquery's own projected value, and a Variant is written out as text.</summary>
    private OutputColumn? ScalarSubqueryColumn(SqlStatement query)
    {
        if (!ScalarSubqueryColumns.TryGetValue(query, out OutputColumn? column))
            ScalarSubqueryColumns[query] = column =
                new QueryExecutor(_database, _parameterValues, _session, describing: true)
                    .DescribeQuery(QueryPlanner.PlanStatement(query, _database)) is [var first, ..] ? first : null;
        return column;
    }

    /// <summary>
    /// The declared type of a CASE — the standard's "highest precedence type from the set of types in
    /// result_expressions and the optional else_result_expression". A bare <c>NULL</c> arm contributes nothing
    /// rather than poisoning the answer: a NULL literal has no type and the standard ignores it for precedence
    /// too. Any other arm whose type is unknown leaves the whole choice unknown, since it may hold anything —
    /// letting the known arms declare alone made <c>IIF(x IS NULL, 0, x)</c> over an untyped Decimal
    /// <c>x</c> declare Integer, and the value was then converted to it. Numeric branches
    /// widen on <see cref="CommonNumericType"/>, so <c>THEN 1 ELSE 2.5</c> declares Double. Text beside another kind
    /// is Mixed (<see cref="Variance"/>) and declares text, as IIF does in ACE.
    /// </summary>
    private Type? DeclaredCaseType(CaseExpression @case, IReadOnlyList<OutputColumn> columns)
        => UnifiedType(CaseResults(@case), columns);

    internal static IEnumerable<Expression> CaseResults(CaseExpression c)
    {
        foreach (CaseWhen arm in c.WhenClauses)
            yield return arm.Result;
        if (c.ElseResult is not null)
            yield return c.ElseResult;
    }

    /// <summary>The single type a set of alternative expressions declares — shared by CASE, IIF, COALESCE,
    /// GREATEST and LEAST, which the standard defines in terms of CASE or gives the same precedence rule.</summary>
    /// <remarks>A Decimal stays a Decimal beside a whole number, as .NET and EF expect — where ACE makes any Decimal
    /// value in IIF a Double — so EF's Sum-with-a-default shape <c>IIF(SUM(x) IS NULL, 0.0, SUM(x))</c> keeps a
    /// decimal sum a Decimal. A Double still wins where one is present.</remarks>
    private Type? UnifiedType(IEnumerable<Expression> alternatives, IReadOnlyList<OutputColumn> columns)
    {
        Type? result = null;
        bool currency = false;   // whether a Decimal result so far is a Currency

        foreach (Expression alternative in alternatives)
        {
            Type? branchType = OperandType(alternative, columns);
            if (branchType is null)
            {
                if (alternative is LiteralExpression { Value: null })
                    continue;
                return null;
            }
            // A date beside a number is a date, the number read as a serial; a Boolean beside one counts as the
            // Integer -1 or 0 (verified vs ACE: IIF(…, D, 2) is 1900-01-01 where it picks the 2).
            if (result is not null && result != branchType)
            {
                if (result == typeof(DateTime) && IsNumeric(AsInteger(branchType))
                    || branchType == typeof(DateTime) && IsNumeric(AsInteger(result)))
                {
                    result = typeof(DateTime);
                    currency = false;
                    continue;
                }
                if (AreBytes(result, branchType))
                {
                    result = typeof(byte);
                    continue;
                }
                result = AsInteger(result);
                branchType = AsInteger(branchType);
            }
            bool branchCurrency = branchType == typeof(decimal)
                && ExpressionEvaluator.IsCurrency(alternative, columns, _database.Catalog.Names, e => DeclaredType(e, columns));

            if (result is null || result == branchType)
            {
                currency = result is null ? branchCurrency : currency && branchCurrency;
                result = branchType;
                continue;
            }

            bool decimalIsCurrency = result == typeof(decimal) ? currency : branchCurrency;
            result = CommonNumericType(result, branchType, decimalIsCurrency);
            if (result is null)
                return null;
            currency = result == typeof(decimal) && decimalIsCurrency;
        }

        return result;
    }

    /// <summary>
    /// The type the values of two numeric types share (verified vs ACE, as it types a UNION): the wider whole
    /// number of the two; a Single with a Byte or an Integer, and a Double for a Single with anything wider; a
    /// Decimal (or Currency) with a whole number, and a Double with a Double. A Currency (<paramref name="currency"/>,
    /// when the Decimal side is one) cannot hold a Large Number, so the two make a Double. A Decimal with a Single,
    /// which was not measured, is a Double too. Null when either side is not a number, meaning the two cannot be
    /// reconciled.
    /// </summary>
    private static Type? CommonNumericType(Type left, Type right, bool currency = false)
    {
        if (!IsNumeric(left) || !IsNumeric(right)) return null;
        if (left == right) return left;
        if (left == typeof(double) || right == typeof(double)) return typeof(double);
        int leftRank = WholeRank(left), rightRank = WholeRank(right);
        if (left == typeof(decimal) || right == typeof(decimal))
            return Math.Max(leftRank, rightRank) is var whole && whole < 0 || currency && whole > 2
                ? typeof(double) : typeof(decimal);
        if (left == typeof(float) || right == typeof(float))
            return Math.Max(leftRank, rightRank) <= 1 ? typeof(float) : typeof(double);
        return WholeTypes[Math.Max(leftRank, rightRank)];
    }

    private static readonly Type[] WholeTypes = [typeof(byte), typeof(short), typeof(int), typeof(long)];

    /// <summary>A whole number type's place in <see cref="WholeTypes"/> (the narrowest that holds it), or -1.</summary>
    private static int WholeRank(Type type) =>
        type == typeof(byte) ? 0
        : type == typeof(sbyte) || type == typeof(short) ? 1
        : type == typeof(ushort) || type == typeof(int) ? 2
        : type == typeof(uint) || IsInt64(type) ? 3
        : -1;

    private static bool IsNumeric(Type type)
        => type == typeof(byte) || type == typeof(sbyte) || type == typeof(short) || type == typeof(ushort)
            || type == typeof(int) || type == typeof(uint) || IsInt64(type)
            || type == typeof(float) || type == typeof(double) || type == typeof(decimal);

    private Type? DeclaredColumnType(ColumnReference reference, IReadOnlyList<OutputColumn> columns) =>
        OutputColumn.Find(columns, reference, _database.Catalog.Names)?.ClrType;

    /// <summary>The declared type of an aggregate (upper-case name) over an argument of <paramref name="argument"/> —
    /// for an ordered-set aggregate, its WITHIN GROUP key — grouped or windowed. Keep in lock-step with
    /// <see cref="RunningAggregate"/> and <see cref="Percentile"/>.</summary>
    internal static Type? AggregateResultType(string name, Type? argument) => RunningAggregate.Canonical(name) switch
    {
        "LISTAGG" or "STRING_AGG" => typeof(string),
        "PERCENTILE_CONT" or "PERCENTILE_DISC" => Percentile.ResultType(name, argument),
        "COUNT" or "REGR_COUNT" => typeof(int),
        var pair when RunningAggregate.IsPair(pair) => typeof(double),
        "SUM" => argument == null ? null
            : argument == typeof(decimal) || argument == typeof(float) || argument == typeof(long) ? argument
            : argument == typeof(ulong) ? typeof(long)
            : argument == typeof(double) || argument == typeof(string) || argument == typeof(DateTime) ? typeof(double)
            : typeof(int),
        "AVG" => argument == typeof(decimal) ? typeof(decimal) : typeof(double),
        "VAR" or "VARP" or "STDEV" or "STDEVP" or "STDDEV" or "STDDEVP" => typeof(double),
        // MIN, MAX, FIRST and LAST keep the argument's type. Everything else needs a case above: a new
        // aggregate that reached a `_ => argument` default would be declared as whatever it was fed, which is
        // right for these four and wrong for any statistic. Null says "not typed" instead, and
        // AggregateSurfaceTests holds every name RunningAggregate computes to having one.
        _ when ExpressionFunctions<Expression>.KeepsArgumentType(name) => argument,
        _ => null,
    };

    private Type? DeclaredFunctionType(FunctionCall function, IReadOnlyList<OutputColumn> columns)
    {
        string name = TextFold.Fold(function.Name.TrimEnd('$'), TextFold.Letters.None, out _);
        Type? argument = function.Arguments.Count == 0 ? null
            : OperandType(function.Arguments[function.WithinGroup is null ? 0 : ^1], columns);
        // Min, Max, First and Last take a Variant's or a Mixed value's text, and give it (verified vs ACE).
        if (ExpressionFunctions<Expression>.KeepsArgumentType(name) && function.Arguments.Count == 1
            && VarianceOf(function.Arguments[0], columns) != Variance.None)
            return typeof(string);
        if (QueryPlanner.IsAggregate(name))
            return AggregateResultType(name, argument);
        return name switch
        {
            "CBOOL" or "ISDATE" => typeof(bool),
            "CBYTE" => typeof(VbaByte),
            "CINT" => typeof(short),
            "CLNG" => typeof(int),
            "CLNGLNG" => typeof(long),
            "CSNG" or "TIMER" => typeof(float),
            "CDBL" => typeof(double),
            "CDEC" or "CCUR" => typeof(decimal),
            // Round, Abs, Int and Fix keep their operand's type — ExpressionEvaluator.Round and Numeric1. Undeclared,
            // a Round beside a whole number in IIF, CASE or COALESCE left the Integer to declare the column while
            // the Round arm returned a Decimal.
            "ROUND" or "ABS" => KeptNumberType(argument, typeof(double)),
            _ when ExpressionFunctions<Expression>.KeepsNumberType(name) => KeptNumberType(argument, typeof(DateTime)),
            "SIGN" => typeof(int),
            "CSTR" or "FORMAT" or "LCASE" or "UCASE" or "TRIM" or "LTRIM" or "RTRIM"
                or "LEFT" or "RIGHT" or "MID" or "REPLACE" or "STRING" or "SPACE" or "HEX"
                or "OCT" or "WEEKDAYNAME" or "MONTHNAME" or "PARTITION" or "CONCAT_WS" or "TRANSLATE" or "TYPENAME" or "STRCONV" => typeof(string),
            // DateDiff counts into Access's Long Integer whatever the interval, and DateDiff_Big into an Int64
            "DATEDIFF_BIG" => typeof(long),
            "SGN" or "ASC" or "ASCW" or "YEAR" or "MONTH" or "DAY" or "HOUR" or "MINUTE" or "SECOND" or "WEEKDAY" => typeof(short),
            "LEN" or "DATALENGTH" or "INSTR" or "INSTRREV" or "DATEPART" or "DATEDIFF" or "IMESTATUS" or "VARTYPE" => typeof(int),
            "CDATE" or "CVDATE" or "NOW" or "DATE" or "TIME" or "DATEADD" or "DATESERIAL" or "TIMESERIAL"
                or "DATEVALUE" or "TIMEVALUE" or "GETUTCDATE" or "SYSDATETIME" or "SYSUTCDATETIME" => typeof(DateTime),
            "SQR" or "SIN" or "COS" or "TAN" or "ATN" or "LOG" or "EXP" or "RND"
                or "SQRT" or "LN" or "LOG10" or "POWER" or "ASIN" or "ACOS" or "ATAN" or "ATAN2" or "SINH" or "COSH"
                or "TANH" or "DEGREES" or "RADIANS" or "PI"
                or "PMT" or "FV" or "PV" or "NPER" or "IPMT" or "PPMT" or "DDB" or "RATE" or "SLN" or "SYD" => typeof(double),
            // A choice — IIF, SWITCH, CHOOSE, COALESCE, GREATEST, LEAST — declares the type its arms unify to, as CASE
            // does, rather than ACE's own rule (which makes every whole number a Long, any Decimal a Double, and lets
            // Currency beat Double). The standard makes COALESCE shorthand for a CASE, and GREATEST/LEAST take SQL
            // Server's "highest precedence type" rule, the same; a bare NULL arm contributes no type.
            _ when ExpressionFunctions<Expression>.ChoiceArms(name, function.Arguments) is { } arms => UnifiedType(arms, columns),
            // NULLIF returns its first expression, or a NULL of that expression's type — so unlike COALESCE
            // it takes the first argument's type outright rather than unifying across both. The second
            // argument only ever participates in the comparison.
            "NULLIF" => argument,
            _ => null,
        };
    }


    private bool IsSpan(Expression expression) => ExpressionEvaluator.IsSpan(expression, _parameters.Duration);

    /// <summary>The type Round, Abs, Int and Fix give over an operand of <paramref name="operand"/>: a Decimal, Double,
    /// Single or Int64 as it is, a narrower integer or a Boolean as a Long Integer, text as a Double, and a date as
    /// <paramref name="whenDate"/>. (Abs of the smallest Long Integer is the one value past a Long, and a Double.)</summary>
    private static Type? KeptNumberType(Type? operand, Type whenDate) =>
        AsInteger(operand) is var kept && (kept == typeof(decimal) || kept == typeof(double) || kept == typeof(float) || kept == typeof(long))
            ? kept
        : kept == typeof(int) || kept == typeof(short) || kept == typeof(byte)
            ? typeof(int)
        : kept == typeof(DateTime) ? whenDate
        : kept == typeof(string) || kept == typeof(char) ? typeof(double)
        : null;

    private static Type? DeclaredBinaryType(BinaryOperator op, Type? left, Type? right)
    {
        if (left is null || right is null)
            return null;
        (left, right) = (AsInteger(left), AsInteger(right));

        // '+' concatenates only two texts (a GUID or binary value counts as text). Otherwise an arithmetic
        // operator reads text as a Double. Keep in lock-step with ExpressionEvaluator.Add and NumericOperand.
        if (op == BinaryOperator.Add && IsConcatText(left) && IsConcatText(right))
            return typeof(string);
        if (op is BinaryOperator.Add or BinaryOperator.Subtract or BinaryOperator.Multiply or BinaryOperator.Divide
            or BinaryOperator.IntDivide or BinaryOperator.Modulo or BinaryOperator.Power)
        {
            if (left == typeof(string)) left = typeof(double);
            if (right == typeof(string)) right = typeof(double);
        }
        if (op == BinaryOperator.Power)
            return typeof(double);
        // Keep in lock-step with ExpressionEvaluator.Divide: a Single with only Singles, Integers or Booleans stays one.
        if (op == BinaryOperator.Divide)
            return left == typeof(decimal) || right == typeof(decimal) ? typeof(decimal)
                : (left == typeof(float) || right == typeof(float)) && IsSingleWidth(left) && IsSingleWidth(right) ? typeof(float)
                : typeof(double);
        // Keep in lock-step with ExpressionEvaluator.BitwiseOp: two 16-bit operands give an Integer.
        if (op is BinaryOperator.BitAnd or BinaryOperator.BitOr or BinaryOperator.BitXor
            && IsSixteenBits(left) && IsSixteenBits(right))
            return typeof(short);
        if (op is BinaryOperator.Modulo or BinaryOperator.IntDivide
            or BinaryOperator.BitAnd or BinaryOperator.BitOr or BinaryOperator.BitXor)
            return IsInt64(left) || IsInt64(right) ? typeof(long) : typeof(int);

        if (op is not (BinaryOperator.Add or BinaryOperator.Subtract or BinaryOperator.Multiply))
            return null;

        // Keep this in lock-step with ExpressionEvaluator.Arithmetic. Date +/- number produces a date,
        // date-date subtraction produces a day count, while date multiplication is numeric.
        if (left == typeof(DateTime) || right == typeof(DateTime))
        {
            if (op == BinaryOperator.Subtract && left == typeof(DateTime) && right == typeof(DateTime))
                return typeof(double);
            return op is BinaryOperator.Add or BinaryOperator.Subtract ? typeof(DateTime)
                : left == typeof(decimal) || right == typeof(decimal) ? typeof(decimal) : typeof(double);
        }
        if (left == typeof(decimal) || right == typeof(decimal)) return typeof(decimal);
        if (left == typeof(double) || right == typeof(double)) return typeof(double);
        if (left == typeof(float) || right == typeof(float)) return typeof(float);
        if (IsInt64(left) || IsInt64(right)) return typeof(long);
        return typeof(int);
    }

    /// <summary>The type of <c>-x</c> or <c>BNOT x</c>. Keep in lock-step with ExpressionFunctions.Negate and BitNot:
    /// negation reads text as a Double, keeps an Integer or a Boolean an Integer and widens a Byte to a Long; BNOT
    /// gives an Integer from an Integer or a Boolean, an Int64 from an Int64, and otherwise a Long.</summary>
    private static Type? DeclaredUnaryType(UnaryOperator op, Type? operand)
    {
        if (operand is null)
            return null;
        operand = AsInteger(operand);
        if (op == UnaryOperator.BitNot)
            return IsSixteenBits(operand) ? typeof(short) : IsInt64(operand) ? typeof(long) : typeof(int);
        if (operand == typeof(string))
            return typeof(double);
        if (IsSixteenBits(operand))
            return typeof(short);
        if (operand == typeof(byte))
            return typeof(int);
        return IsInt64(operand) ? typeof(long) : operand;
    }

    private static bool IsInt64(Type type) => type == typeof(long) || type == typeof(ulong);

    /// <summary>A bitwise operand of 16 bits: an Integer or a Boolean (ExpressionEvaluator.BitOperand).</summary>
    private static bool IsSixteenBits(Type? type) => type == typeof(short) || type == typeof(bool);

    private static bool IsSingleWidth(Type type) => type == typeof(float) || type == typeof(short) || type == typeof(bool);

    private static bool IsConcatText(Type type) => type == typeof(string) || type == typeof(Guid) || type == typeof(byte[]);

    /// <summary>The set of source-table qualifiers that supply the DISTINCTROW projection's output columns.
    /// An unqualified column is resolved to its source table via the input's columns.</summary>
    private HashSet<string> ContributingQualifiers(IReadOnlyList<SelectItem> projection, IReadOnlyList<OutputColumn> columns)
    {
        IEqualityComparer<string> names = _database.Catalog.Names;
        var result = new HashSet<string>(names);
        foreach (SelectItem item in projection)
            foreach (Expression reference in References(item.Value))
            {
                if (reference is QualifiedStarExpression star) { result.Add(star.Table); continue; }
                if (reference is not ColumnReference column) continue;
                if (column.Table is not null) { result.Add(column.Table); continue; }
                OutputColumn match = columns.FirstOrDefault(c => names.Equals(c.Name, column.Column));
                if (match.Qualifier is not null) result.Add(match.Qualifier);
            }
        return result;
    }

    /// <summary>What an expression reads from the current row scope, in order: each column reference and <c>t.*</c>,
    /// and each subquery or window function met on the way, whose own reads a caller may not be able to account for.
    /// A subquery's body is opaque — its column refs bind in the inner scope, not here.</summary>
    private static IEnumerable<Expression> References(Expression expression) => expression switch
    {
        ColumnReference or QualifiedStarExpression => [expression],
        ScalarSubquery or ExistsExpression or InSubqueryExpression or WindowFunction =>
            [expression, .. expression.Operands()?.SelectMany(References) ?? []],
        _ => expression.Operands()?.SelectMany(References) ?? [],
    };

    /// <summary>
    ///     CROSS/OUTER APPLY: a lateral join. The right side is a table expression that may correlate to the
    ///     left, so it is re-executed once per left row with that row pushed onto the scope chain - the same
    ///     mechanism a correlated subquery uses, only producing rows rather than one value. CROSS APPLY emits
    ///     nothing for a left row whose right side came back empty; OUTER APPLY emits it null-padded.
    /// </summary>
    private (IReadOnlyList<OutputColumn> Columns, IEnumerable<object?[]> Rows) ExecuteApply(JoinNode apply, EvalScope? outer)
    {
        var (leftColumns, leftRows) = Execute(apply.Left, outer);
        bool preserveLeft = apply.Kind is JoinKind.OuterApply;

        // The right side's rows vary per left row but its schema does not, and the caller needs the joined
        // schema before a single left row is read (a left side with no rows still has one). So run the right
        // side once here against an all-null left row purely to learn its columns, and drop the rows unread:
        // Execute resolves columns eagerly and rows lazily, so for almost every node this reads nothing at all.
        var probeScope = new EvalScope(leftColumns, new object?[leftColumns.Count], outer);
        var (rightColumns, _) = Execute(apply.Right, probeScope);
        var columns = JoinedColumns(leftColumns, rightColumns, apply.Kind);

        IEnumerable<object?[]> Rows()
        {
            foreach (object?[] left in leftRows)
            {
                // A fresh scope per left row rather than a rebound one (as the joins use): the right side's
                // row enumerable captures the scope it was built with, and re-planning happens inside Execute
                // anyway, so there is nothing here that a shared scope would save.
                var (_, rightRows) = Execute(apply.Right, new EvalScope(leftColumns, left, outer));

                bool any = false;
                foreach (object?[] right in rightRows)
                {
                    any = true;
                    yield return [.. left, .. right];
                }

                if (!any && preserveLeft)
                    yield return [.. left, .. new object?[rightColumns.Count]];
            }
        }

        return (columns, Rows());
    }

    private (IReadOnlyList<OutputColumn> Columns, IEnumerable<object?[]> Rows) ExecuteJoin(JoinNode join, EvalScope? outer)
    {
        var (leftColumns, leftRows) = Execute(join.Left, outer);
        Expression? on = join.On; // null for a CROSS join (cartesian product)
        // Which sides are preserved. FULL preserves both, so it is left-outer and right-outer at once. The
        // right-preserving half costs more: a right row's fate is not settled until every left row has been
        // tried, so those rows are tracked and emitted after the loop rather than inside it.
        bool leftOuter = join.Kind is JoinKind.Left or JoinKind.Full;
        bool rightOuter = join.Kind is JoinKind.Right or JoinKind.Full;

        // Index-nested-loop: the right side is a *correlated* index seek (keyed off the outer row). Re-execute
        // it per left row — seeking the inner index — instead of materialising and scanning the whole inner
        // table. IndexSelection produces this for a join whose ON is an equality on an indexed inner column.
        if (join.Right is IndexSeekNode seek)
        {
            // Open the inner table, resolve its columns, and precompute the seek key-column positions ONCE —
            // not per left row. Per left row we only rebuild the tiny key-value array and seek; this is the
            // hot path of the join, so everything hoistable stays out of the loop.
            var innerTable = SourceTable(seek, seek.Table, seek.Database, outer);
            string innerAlias = seek.Alias ?? seek.Table;
            int innerWidth = innerTable.Definition.Columns.Count;
            var seekColumns = innerTable.Definition.Columns.Select(c => OutputColumn.Of(innerAlias, innerTable.Definition, c)).ToList();
            var seekShape = new JoinShape(leftColumns.Concat(seekColumns).ToList(), leftColumns.Count, join.Keep);
            IReadOnlyList<OutputColumn> joinColumns = seekShape.Columns;
            int[] keyCols = seek.Index.Columns.Select(c => c.Column.Index).ToArray();
            bool[]? decode = ColumnPruning.Mask(innerTable.Definition, seek.Decode);

            IEnumerable<object?[]> SeekRows()
            {
                // Build the scopes + evaluators once and rebind them to each row (see EvalScope.Rebind): the
                // key eval fires per outer row and the residual-ON eval per matched row, so allocating a fresh
                // pair each time was the join's dominant per-row cost once the page cache made reads free.
                var keyScope = new EvalScope(leftColumns, [], outer);
                var keyEval = new ExpressionEvaluator(keyScope, this, parameters: _parameters, session: _session);
                var onScope = new EvalScope(joinColumns, [], outer);
                var onEval = new ExpressionEvaluator(onScope, this, parameters: _parameters, session: _session);
                var keyValues = new object?[innerWidth]; // reused; the inner seek is fully drained each outer row

                foreach (object?[] left in leftRows)
                {
                    keyScope.Rebind(left);
                    // As the single-table seek above: a key of another kind cannot be looked up in this index,
                    // and the join's ON is kept whole as the residual, so scanning the inner table for that
                    // outer row gives the same rows the seek would have had to find.
                    // A key its column cannot hold equals no inner row.
                    var found = ExpressionEvaluator.SeekKey.Key;
                    for (int i = 0; i < seek.Keys.Count && found == ExpressionEvaluator.SeekKey.Key; i++)
                        found = ExpressionEvaluator.TryGetSeekKey(
                            seek.Index.Columns[i].Column, seek.Keys[i], keyEval.Evaluate(seek.Keys[i]), bound: false,
                            out keyValues[keyCols[i]]);

                    bool matched = false;
                    foreach (object?[] right in found switch
                    {
                        ExpressionEvaluator.SeekKey.Key => innerTable.SeekRows(seek.Index, keyValues, decode),
                        ExpressionEvaluator.SeekKey.OtherKind => innerTable.Rows(decode),
                        _ => [],
                    })
                    {
                        object?[] combined = seekShape.Combine(left, right);
                        if (on is null || onEval.Rebind(combined).IsTrue(on))
                        {
                            matched = true;
                            yield return combined;
                        }
                    }
                    if (leftOuter && !matched)
                        yield return seekShape.Combine(left, null);
                }
            }

            return (joinColumns, SeekRows());
        }

        var (rightColumns, rightRowsEnum) = Execute(join.Right, outer);

        var shape = new JoinShape(JoinedColumns(leftColumns, rightColumns, join.Kind), leftColumns.Count, join.Keep);
        IReadOnlyList<OutputColumn> columns = shape.Columns;
        List<object?[]>? rightRows = null; // read at the first left row, then re-iterated per left row
        if (on is null && join.Kind != JoinKind.Cross)
            throw new NotSupportedException("Joins require an ON condition.");

        // Subqueries in the ON that cannot reference the right side hold still while the inner loop turns, so
        // they are evaluated once per left row and substituted in. See JoinPredicateHoisting for the measurement:
        // without this, one EF-generated join ran the same subquery 8,099 times for 89 distinct answers.
        IReadOnlyList<Expression> invariants = JoinPredicateHoisting.Invariants(on, QueryPlanner.SubtreeAliases(join.Right, _database.Catalog.Names));

        IEnumerable<object?[]> Rows()
        {
            var onScope = new EvalScope(columns, [], outer); // one scope/evaluator, rebound per combined row
            var onEval = new ExpressionEvaluator(onScope, this, parameters: _parameters, session: _session);
            bool[]? rightMatched = null;

            // The hoisted subqueries see the left row only: binding them against the combined row would let a
            // bare name resolve to the right side, which is the case Invariants already declines to hoist.
            EvalScope? leftScope = invariants.Count > 0 ? new EvalScope(leftColumns, [], outer) : null;
            ExpressionEvaluator? leftEval = leftScope is null
                ? null
                : new ExpressionEvaluator(leftScope, this, parameters: _parameters, session: _session);

            foreach (object?[] left in leftRows)
            {
                rightRows ??= rightRowsEnum.ToList();
                if (rightOuter) rightMatched ??= new bool[rightRows.Count];

                Expression? rowOn = on;
                if (leftEval is not null && on is not null)
                {
                    leftScope!.Rebind(left);
                    var values = new Dictionary<Expression, object?>(ReferenceEqualityComparer.Instance);
                    foreach (Expression invariant in invariants)
                    {
                        values[invariant] = leftEval.Evaluate(invariant);
                    }

                    rowOn = JoinPredicateHoisting.Substitute(on, e => values.TryGetValue(e, out object? value) ? new LiteralExpression(value) : null);
                }

                bool matched = false;
                for (int r = 0; r < rightRows.Count; r++)
                {
                    object?[] combined = shape.Combine(left, rightRows[r]);
                    if (rowOn is null || onEval.Rebind(combined).IsTrue(rowOn))
                    {
                        matched = true;
                        if (rightMatched is not null) rightMatched[r] = true;
                        yield return combined;
                    }
                }

                if (leftOuter && !matched)
                    yield return shape.Combine(left, null);
            }

            // Right-preserving tail: every right row no left row matched, null-padded on the left.
            if (!rightOuter) yield break;
            rightRows ??= rightRowsEnum.ToList();
            rightMatched ??= new bool[rightRows.Count];
            for (int r = 0; r < rightMatched.Length; r++)
                if (!rightMatched[r])
                    yield return shape.Combine(null, rightRows[r]);
        }

        return (columns, Rows());
    }

    private (IReadOnlyList<OutputColumn> Columns, IEnumerable<object?[]> Rows) ExecuteHashJoin(HashJoinNode join, EvalScope? outer)
    {
        var (leftColumns, leftRows) = Execute(join.Left, outer);
        var (rightColumns, rightRowsEnum) = Execute(join.Right, outer);
        var shape = new JoinShape(JoinedColumns(leftColumns, rightColumns, join.Kind), leftColumns.Count, join.Keep);
        IReadOnlyList<OutputColumn> joinColumns = shape.Columns;
        Expression on = join.On;

        // INNER/LEFT build the right side and probe with the left; RIGHT builds the left and probes with the
        // right (so the preserved — outer — side is always the probe side). The emitted row is [left.., right..]
        // regardless of which side was built.
        // FULL builds the right and probes with the left, like INNER/LEFT - but it preserves the build side too,
        // which the others never do, so it additionally tracks which build rows were hit.
        bool buildRight = join.Kind != JoinKind.Right;
        bool preserveProbe = join.Kind is JoinKind.Left or JoinKind.Right or JoinKind.Full; // probe side is outer
        bool preserveBuild = join.Kind is JoinKind.Full;
        var buildColumns = buildRight ? rightColumns : leftColumns;
        var buildKeys = buildRight ? join.RightKeys : join.LeftKeys;
        var buildRowsEnum = buildRight ? rightRowsEnum : leftRows;
        var probeColumns = buildRight ? leftColumns : rightColumns;
        var probeKeys = buildRight ? join.LeftKeys : join.RightKeys;
        var probeRowsEnum = buildRight ? leftRows : rightRowsEnum;

        IEnumerable<object?[]> Rows()
        {
            // Build phase: hash the build side by its keys. A row with any null key can never satisfy an
            // equi-join (SQL null = null is not true), so it is dropped from the table.
            var table = new Dictionary<object?[], List<object?[]>>(new HashKeyComparer(TextComparer));
            var probeScope = new EvalScope(probeColumns, [], outer);
            var probeEval = new ExpressionEvaluator(probeScope, this, parameters: _parameters, session: _session);
            List<object?[]>? selectiveProbe = null;
            // An indexed literal equality supplies a small, side-effect-free probe input. Keep buckets
            // only for those keys, rather than retaining the entire scanned table. Preserve both probe
            // order and each bucket's build order. Other shapes retain the original streaming probe.
            if (join.Kind == JoinKind.Inner && join.Right is ScanNode
                && join.Left is FilterNode
                {
                    Input: IndexSeekNode,
                    Predicate: BinaryExpression
                    {
                        Operator: BinaryOperator.Equal, Left: ColumnReference, Right: LiteralExpression
                    }
                }
                && buildKeys.All(k => k is ColumnReference) && probeKeys.All(k => k is ColumnReference))
            {
                const int probeLimit = 32;
                List<object?[]> candidates = probeRowsEnum.Take(probeLimit + 1).ToList();
                if (candidates.Count <= probeLimit)
                {
                    selectiveProbe = candidates;
                    foreach (object?[] p in selectiveProbe)
                    {
                        probeScope.Rebind(p);
                        var wanted = new object?[probeKeys.Count];
                        if (EvalKey(probeEval, probeKeys, join.KeyTypes, wanted)) table.TryAdd(wanted, []);
                    }
                }
            }
            var buildScope = new EvalScope(buildColumns, [], outer);
            var buildEval = new ExpressionEvaluator(buildScope, this, parameters: _parameters, session: _session);
            // A null-key build row can never match, so it is normally dropped outright. Under FULL the build
            // side is preserved, which makes "never matches" a reason to emit it, not to discard it - so those
            // rows are set aside instead and joined to the unmatched tail below.
            List<object?[]>? unhashableBuild = preserveBuild ? [] : null;
            var buildKey = new object?[buildKeys.Count];
            foreach (object?[] b in buildRowsEnum)
            {
                buildScope.Rebind(b);
                object?[] key = selectiveProbe is null ? new object?[buildKeys.Count] : buildKey;
                if (!EvalKey(buildEval, buildKeys, join.KeyTypes, key)) // null key → unmatchable
                {
                    unhashableBuild?.Add(b);
                    continue;
                }
                if (selectiveProbe is not null)
                {
                    if (table.TryGetValue(key, out List<object?[]>? wanted)) wanted.Add(b);
                }
                else
                {
                    ref List<object?[]>? bucket = ref CollectionsMarshal.GetValueRefOrAddDefault(table, key, out _);
                    (bucket ??= []).Add(b);
                }
            }

            // Probe phase: each probe row looks up its bucket; the full ON re-checks each candidate (buckets can
            // collide, and ON may carry extra non-equi conjuncts). An outer join emits a null-padded row on no match.
            var onScope = new EvalScope(joinColumns, [], outer);
            var onEval = new ExpressionEvaluator(onScope, this, parameters: _parameters, session: _session);
            var probe = new object?[probeKeys.Count]; // reused; only used to look up, never stored
            var matchedBuild = preserveBuild ? new HashSet<object?[]>(RowIdentityComparer.Instance) : null;

            foreach (object?[] p in selectiveProbe ?? probeRowsEnum)
            {
                probeScope.Rebind(p);
                bool matched = false;
                if (EvalKey(probeEval, probeKeys, join.KeyTypes, probe) && table.TryGetValue(probe, out List<object?[]>? bucket))
                {
                    foreach (object?[] b in bucket)
                    {
                        object?[] left = buildRight ? p : b;
                        object?[] right = buildRight ? b : p;
                        object?[] combined = shape.Combine(left, right);
                        if (onEval.Rebind(combined).IsTrue(on))
                        {
                            matched = true;
                            matchedBuild?.Add(b);
                            yield return combined;
                        }
                    }
                }
                if (preserveProbe && !matched)
                    yield return buildRight
                        ? shape.Combine(p, null)   // probe is the left side; right is null
                        : shape.Combine(null, p);  // probe is the right side; left is null
            }

            // FULL only: the build side is preserved as well, so every build row the probe never matched is
            // emitted null-padded on the other side. This has to trail the whole probe pass - a build row is
            // only unmatched once every probe row has failed to hit it.
            if (preserveBuild)
            {
                object?[] Unmatched(object?[] b) => buildRight
                    ? shape.Combine(null, b)   // build is the right side; left is null
                    : shape.Combine(b, null);  // build is the left side; right is null

                foreach (List<object?[]> bucket in table.Values)
                    foreach (object?[] b in bucket)
                        if (!matchedBuild!.Contains(b))
                            yield return Unmatched(b);

                foreach (object?[] b in unhashableBuild!) // null-key rows: unmatchable by construction
                    yield return Unmatched(b);
            }
        }

        return (joinColumns, Rows());
    }

    /// <summary>Evaluates the key expressions into <paramref name="dest"/>, each as the type its pair is hashed as
    /// (<see cref="HashJoinNode.KeyTypes"/>); returns false (short-circuiting) if any key is null, since a null key
    /// never participates in an equi-join match.</summary>
    private static bool EvalKey(
        ExpressionEvaluator eval, IReadOnlyList<Expression> keys, IReadOnlyList<Type?>? types, object?[] dest)
    {
        for (int i = 0; i < keys.Count; i++)
            if ((dest[i] = ExpressionEvaluator.AsColumnType(eval.Evaluate(keys[i]), types?[i], currency: false)) is null)
                return false;
        return true;
    }

    /// <summary>Identity, not value, over a row array: a FULL join's "was this build row ever matched?" set has to
    /// distinguish two rows that happen to hold equal values, so it keys on the reference itself.</summary>
    private sealed class RowIdentityComparer : IEqualityComparer<object?[]>
    {
        public static readonly RowIdentityComparer Instance = new();

        public bool Equals(object?[]? x, object?[]? y) => ReferenceEquals(x, y);

        public int GetHashCode(object?[] obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }

    /// <summary>Hash/equality over a composite join key that mirrors the evaluator's <c>=</c> within a type kind
    /// (the planner only builds a hash join over same-kind key columns). Key elements are never null.</summary>
    private sealed class HashKeyComparer(LibRed.Storage.JetTextComparer text) : IEqualityComparer<object?[]>
    {
        // A null element equals only a null element. KeyEqual/KeyHash are documented for non-null keys, and for a
        // plain `=` correlation no null ever reaches here (such rows are dropped from the build and short-circuit
        // on probe). A null-safe correlation — EF's `a = b OR (a IS NULL AND b IS NULL)` — does hash nulls, so the
        // tuple level owns that case rather than widening KeyEqual's contract.
        public bool Equals(object?[]? a, object?[]? b)
        {
            if (a is null || b is null) return ReferenceEquals(a, b);
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] is null || b[i] is null)
                {
                    if (a[i] is not null || b[i] is not null) return false;
                    continue;
                }

                if (!ExpressionEvaluator.KeyEqual(a[i]!, b[i]!, text)) return false;
            }
            return true;
        }

        public int GetHashCode(object?[] a)
        {
            var h = new HashCode();
            foreach (object? v in a) h.Add(v is null ? 0 : ExpressionEvaluator.KeyHash(v, text));
            return h.ToHashCode();
        }
    }

    /// <summary>
    ///     Sorts rows by their ORDER BY keys, evaluating each key ONCE PER ROW rather than inside the comparer.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Evaluating in the comparer costs an expression evaluation — plus an <see cref="EvalScope" /> and an
    ///         <see cref="ExpressionEvaluator" /> allocation — for both operands of every comparison, so a sort of
    ///         n rows paid O(n log n) evaluations instead of n. Measured: <c>SELECT TOP 1 c.… FROM Customers c,
    ///         Orders o, Employees e ORDER BY c.CustomerID</c> — 679,770 rows, ~13.4M comparisons, so ~27M
    ///         evaluations — took <b>31.2 s</b>, against <b>6 ms</b> for the identical query without the ORDER BY.
    ///         The cross join was never the problem; evaluating the key 40 times per row was.
    ///     </para>
    ///     <para>
    ///         <see cref="ExecuteAggregate" /> already precomputed its per-group sort keys this way, so this also
    ///         settles a disagreement between the two paths, and they now share
    ///         <see cref="CompareEvaluatedKeys" />.
    ///     </para>
    ///     <para>
    ///         Rows with equal keys must keep their input order: EF's reference and SQL Server both preserve it,
    ///         so an ORDER BY that doesn't fully disambiguate (e.g. ORDER BY CustomerID with several orders per
    ///         customer) has to as well. That used to come from Enumerable.OrderBy being a documented stable sort;
    ///         it now comes from carrying each row's input position and comparing it when the keys tie. That makes
    ///         the ordering total, so an unstable algorithm produces the stable answer anyway — which is what lets
    ///         <paramref name="bound" /> discard rows early without the notion of "first among equals" drifting.
    ///     </para>
    ///     <para>
    ///         With a <paramref name="bound" /> (an enclosing <c>TOP n</c>) only the n smallest rows can survive,
    ///         so the buffer is trimmed back to n whenever it reaches 2n and the input is never fully ordered.
    ///         Trimming in batches rather than per row amortises each sort over the n rows it throws away.
    ///     </para>
    /// </remarks>
    private List<object?[]> SortRows(
        IReadOnlyList<OrderByItem> keys,
        IReadOnlyList<OutputColumn> columns,
        EvalScope? outer,
        IEnumerable<object?[]> rows,
        int? bound = null,
        TieCut? ties = null)
    {
        // Rows paired with their evaluated keys and their input position. The position makes the ordering TOTAL,
        // which is what lets the bounded path below be stable without relying on a stable algorithm.
        var decorated = new List<(object?[] Row, object?[] Keys, int Index)>();
        var index = 0;
        bool[] byText = ComparedAsText(keys.Select(k => k.Value), columns);
        ExpressionEvaluator eval = Eval(columns, [], outer); // one evaluator, rebound per row
        foreach (object?[] row in rows)
        {
            eval.Rebind(row);
            var rowKeys = new object?[keys.Count];
            for (var i = 0; i < keys.Count; i++)
            {
                rowKeys[i] = ExpressionEvaluator.SortKey(Compared(eval.Evaluate(keys[i].Value), byText[i]), TextComparer);
            }

            decorated.Add((row, rowKeys, index++));
            if (bound is { } max && decorated.Count > max * 2 && max > 0)
            {
                // Keep only the best `max` so far. Doing this in batches (rather than per row) amortises the sort
                // over the rows it discards, so the list never grows past 2·max however large the input is.
                Trim(decorated, keys, max, TextComparer);
            }
        }

        if (bound is { } limit && limit <= 0)
        {
            return [];
        }

        decorated.Sort((a, b) => Compare(a, b));
        if (bound is { } take && decorated.Count > take)
        {
            decorated.RemoveRange(take, decorated.Count - take);
        }
        if (ties is not null)
            decorated = CutWithTies(decorated, x => x.Keys, keys, ties, outer);

        return decorated.Select(x => x.Row).ToList();

        int Compare((object?[] Row, object?[] Keys, int Index) a, (object?[] Row, object?[] Keys, int Index) b)
        {
            int c = CompareEvaluatedKeys(keys, a.Keys, b.Keys, TextComparer);
            // Ties fall back to input order, reproducing a stable sort's result exactly.
            return c != 0 ? c : a.Index.CompareTo(b.Index);
        }

        static void Trim(
            List<(object?[] Row, object?[] Keys, int Index)> list, IReadOnlyList<OrderByItem> keys, int max,
            LibRed.Storage.JetTextComparer text)
        {
            list.Sort((a, b) =>
            {
                int c = CompareEvaluatedKeys(keys, a.Keys, b.Keys, text);
                return c != 0 ? c : a.Index.CompareTo(b.Index);
            });
            list.RemoveRange(max, list.Count - max);
        }
    }

    /// <summary>What a WITH TIES cut keeps of <paramref name="sorted"/>: the offset skipped, the count taken — as TOP n
    /// PERCENT takes one, ceil(rows × n / 100), when it is a percentage — and then every further row whose ORDER BY
    /// keys equal the last kept row's (ACE's own TOP keeps them all, verified).</summary>
    private List<T> CutWithTies<T>(
        List<T> sorted, Func<T, object?[]> keysOf, IReadOnlyList<OrderByItem> keys, TieCut cut, EvalScope? outer)
    {
        // As in LimitNode: the counts are literal/parameter/arithmetic, so an empty row scope suffices.
        ExpressionEvaluator counts = Eval([], [], outer);
        int Count(Expression e) => Convert.ToInt32(counts.Evaluate(e), System.Globalization.CultureInfo.InvariantCulture);
        int n = Count(cut.Count);
        int take = cut.Percent ? (int)(((long)sorted.Count * n + 99) / 100) : n;
        int skip = cut.Offset is { } offset ? Math.Max(0, Count(offset)) : 0;
        if (take <= 0 || skip >= sorted.Count)
            return [];
        int end = (int)Math.Min(sorted.Count, (long)skip + take);
        while (end < sorted.Count && CompareEvaluatedKeys(keys, keysOf(sorted[end - 1]), keysOf(sorted[end]), TextComparer) == 0)
            end++;
        return sorted.GetRange(skip, end - skip);
    }

    /// <summary>A derived table's or a view's columns: under its alias, and named by its column list in order where it
    /// has one (<c>AS t(a, b)</c>, <c>CREATE VIEW v (a, b)</c>), which must name every column.</summary>
    internal static List<OutputColumn> DerivedColumns(IReadOnlyList<OutputColumn> inner, string? alias, IReadOnlyList<string>? names)
    {
        // ACE's message for a view's column list of the wrong length (verified); ACE has no derived-table column list.
        if (names is not null && names.Count != inner.Count)
            throw new InvalidOperationException("The number of aliases specified shall be the same as the number of output columns.");
        return [.. inner.Select((c, i) => c with { Qualifier = alias, Name = names?[i] ?? c.Name })];
    }

    /// <summary>The stored columns <paramref name="expression"/> is computed from: those its column references read in
    /// <paramref name="columns"/>, each once. Null where that is not known: a referenced column whose own reads are not,
    /// or a subquery or window function inside, which ACE's reader has not been measured on.</summary>
    private List<(LibRed.Catalog.TableDefinition Table, LibRed.Catalog.ColumnDef Column)>? ReadsOf(
        Expression expression, IReadOnlyList<OutputColumn> columns)
    {
        var reads = new List<(LibRed.Catalog.TableDefinition Table, LibRed.Catalog.ColumnDef Column)>();
        foreach (Expression e in References(expression))
        {
            switch (e)
            {
                case ColumnReference reference:
                    if (OutputColumn.Find(columns, reference, _database.Catalog.Names) is not { } found) return null;
                    if (found.Source is { } source) { Add(source); break; }
                    if (found.Reads is not { } read) return null;
                    foreach (var stored in read) Add(stored);
                    break;
                case ScalarSubquery or ExistsExpression or InSubqueryExpression or WindowFunction:
                    return null;
            }
        }
        return reads;

        void Add((LibRed.Catalog.TableDefinition Table, LibRed.Catalog.ColumnDef Column) stored)
        {
            if (!reads.Exists(r => ReferenceEquals(r.Column, stored.Column)))
                reads.Add(stored);
        }
    }

    /// <summary>Compares two rows' already-evaluated ORDER BY key values, honouring each key's direction, with
    /// text in <paramref name="text"/>'s collation.</summary>
    private static int CompareEvaluatedKeys(
        IReadOnlyList<OrderByItem> keys, object?[] a, object?[] b, LibRed.Storage.JetTextComparer text)
    {
        for (var i = 0; i < keys.Count; i++)
        {
            int c = ExpressionEvaluator.CompareForSort(a[i], b[i], text);
            if (keys[i].Direction == SortDirection.Descending)
            {
                c = -c;
            }

            if (c != 0)
            {
                return c;
            }
        }

        return 0;
    }

    private ExpressionEvaluator Eval(IReadOnlyList<OutputColumn> columns, object?[] row, EvalScope? outer) =>
        new(new EvalScope(columns, row, outer), this, parameters: _parameters, session: _session);

    /// <summary>
    ///     Window functions: one value per input row, computed from the other rows of that row's partition.
    ///     Every input row passes through, in input order, with one column appended per function.
    /// </summary>
    /// <remarks>
    ///     The schema is resolved eagerly from the input's schema alone; the rows — and the materialisation a
    ///     window needs — stay inside the iterator, so a caller that only wants the columns (an APPLY probing
    ///     its right side for them) reads nothing.
    /// </remarks>
    private (IReadOnlyList<OutputColumn> Columns, IEnumerable<object?[]> Rows) ExecuteWindow(WindowNode node, EvalScope? outer)
    {
        var (inColumns, inRowsEnum) = Execute(node.Input, outer);
        var (types, columns) = WindowColumns(node.Outputs, inColumns);

        IEnumerable<object?[]> Rows()
        {
            var rows = inRowsEnum.ToList();
            var values = new object?[rows.Count][];
            for (int i = 0; i < rows.Count; i++)
                values[i] = new object?[node.Outputs.Count];

            // One scope/evaluator rebound per row, as the joins do: partition keys, sort keys and arguments are all
            // evaluated once per row and a fresh pair each time is the dominant cost otherwise.
            var scope = new EvalScope(inColumns, [], outer);
            var eval = new ExpressionEvaluator(scope, this, parameters: _parameters, session: _session);
            for (int slot = 0; slot < node.Outputs.Count; slot++)
            {
                ComputeWindow(node.Outputs[slot].Function, rows.Count, i =>
                {
                    scope.Rebind(rows[i]);
                    return eval;
                }, inColumns, values, slot, types[slot]);
            }

            for (int i = 0; i < rows.Count; i++)
                yield return [.. rows[i], .. values[i]];
        }

        return (columns, Rows());
    }

    /// <summary>The declared type of each window's column, and <paramref name="inColumns"/> with those columns
    /// appended. A windowed aggregate's column is typed as the grouped aggregate's, Currency and places included.</summary>
    private (List<Type?> Types, List<OutputColumn> Columns) WindowColumns(
        IReadOnlyList<WindowOutput> windows, IReadOnlyList<OutputColumn> inColumns)
    {
        var types = windows
            .Select(o => WindowFunctions.Lookup(o.Function.Name).ResultType(new WindowTyping(this, o.Function.Arguments, inColumns)))
            .ToList();
        var columns = inColumns.Concat(windows.Select((o, i) => OutputColumn.Computed(
            o.Name,
            types[i],
            QueryPlanner.IsAggregate(o.Function.Name)
                ? ExpressionEvaluator.NumberTypeOf(
                    new FunctionCall(o.Function.Name, o.Function.Arguments, WithinGroup: o.Function.WithinGroup),
                    inColumns, _database.Catalog.Names, e => DeclaredType(e, inColumns))
                : default,
            o.Function))).ToList();
        return (types, columns);
    }

    /// <summary>A window function's view of its arguments' declared types.</summary>
    private sealed class WindowTyping(QueryExecutor executor, IReadOnlyList<Expression> arguments, IReadOnlyList<OutputColumn> columns)
        : IWindowTyping
    {
        public Type? ArgumentType(int argument) =>
            argument < arguments.Count ? executor.DeclaredType(arguments[argument], columns) : null;

        public Type? SharedType(params int[] indexes)
        {
            var present = indexes.Where(i => i < arguments.Count).Select(i => arguments[i]).ToList();
            return present.Any(a => a is not LiteralExpression { Value: null } && executor.DeclaredType(a, columns) is null)
                ? null
                : executor.UnifiedType(present, columns);
        }
    }

    /// <summary>Computes one window function into <paramref name="slot"/> of every row's value array, each value as
    /// the <paramref name="declared"/> type the column has. The rows are <paramref name="count"/> input rows or, over
    /// a grouped query, groups; <paramref name="evaluatorFor"/> gives the evaluator that sees the one at an index, and
    /// <paramref name="columns"/> is their schema.</summary>
    private void ComputeWindow(
        WindowFunction fn, int count, Func<int, ExpressionEvaluator> evaluatorFor, IReadOnlyList<OutputColumn> columns,
        object?[][] values, int slot, Type? declared)
    {
        WindowFunctionDef def = WindowFunctions.Lookup(fn.Name);
        if (fn.Arguments.Count < def.MinArguments || fn.Arguments.Count > def.MaxArguments)
            throw new InvalidOperationException(
                $"{fn.Name} takes {(def.MinArguments == def.MaxArguments ? $"{def.MinArguments}" : $"{def.MinArguments} to {def.MaxArguments}")} argument(s).");
        CheckOptions(fn, def);
        WindowFrame? frame = fn.Over.Frame;
        if (frame is not null)
            CheckFrame(fn, frame);

        // Partition, preserving input order within each. A null partition key groups with other nulls exactly as
        // GROUP BY does, because this is the same key type.
        var partitions = new Dictionary<GroupKey, List<int>>();
        var sortKeys = new object?[count][];
        var arguments = new object?[count][];
        // A frame's offsets, as each row evaluates them; the standard makes them constants, which is a special case.
        var startOffsets = frame?.Start.Offset is null ? null : new object?[count];
        var endOffsets = frame?.End.Offset is null ? null : new object?[count];
        var included = fn.Filter is null ? null : new bool[count];
        for (int i = 0; i < count; i++)
        {
            ExpressionEvaluator eval = evaluatorFor(i);
            var key = new object?[fn.Over.PartitionBy.Count];
            for (int k = 0; k < key.Length; k++)
                key[k] = eval.Evaluate(fn.Over.PartitionBy[k]);

            var groupKey = new GroupKey(key, TextComparer);
            if (!partitions.TryGetValue(groupKey, out List<int>? members))
                partitions[groupKey] = members = [];
            members.Add(i);

            sortKeys[i] = new object?[fn.Over.OrderBy.Count];
            for (int k = 0; k < sortKeys[i].Length; k++)
                sortKeys[i][k] = eval.Evaluate(fn.Over.OrderBy[k].Value);

            arguments[i] = fn.Arguments.Count == 0 ? [] : new object?[fn.Arguments.Count];
            for (int k = 0; k < fn.Arguments.Count; k++)
                arguments[i][k] = fn.Arguments[k] is StarExpression ? null : eval.Evaluate(fn.Arguments[k]);
            if (startOffsets is not null)
                startOffsets[i] = eval.Evaluate(frame!.Start.Offset!);
            if (endOffsets is not null)
                endOffsets[i] = eval.Evaluate(frame!.End.Offset!);
            if (included is not null)
                included[i] = eval.IsTrue(fn.Filter!);
        }

        bool star = fn.Arguments is [StarExpression];
        var call = new WindowCall(
            Star: star,
            // A Currency argument, which the statistical aggregates square exactly.
            Currency: fn.Arguments is [var first] && !star
                && ExpressionEvaluator.IsCurrency(first, columns, _database.Catalog.Names, e => DeclaredType(e, columns)),
            Distinct: fn.Distinct,
            IgnoreNulls: fn.IgnoreNulls == true,
            FromLast: fn.FromLast == true,
            WithinGroup: fn.WithinGroup);

        foreach (List<int> members in partitions.Values)
        {
            // Ties break on the original position, so the window order is stable and a window with no ORDER BY
            // (every row a peer) still numbers rows in input order rather than arbitrarily.
            if (fn.Over.OrderBy.Count > 0)
                members.Sort((a, b) =>
                {
                    int c = CompareEvaluatedKeys(fn.Over.OrderBy, sortKeys[a], sortKeys[b], TextComparer);
                    return c != 0 ? c : a.CompareTo(b);
                });

            var peerStart = new int[members.Count];
            var peerOrdinal = new int[members.Count];
            for (int i = 1; i < members.Count; i++)
            {
                // With no ORDER BY every row of the partition is a peer of every other.
                bool samePeer = fn.Over.OrderBy.Count == 0
                    || CompareEvaluatedKeys(fn.Over.OrderBy, sortKeys[members[i - 1]], sortKeys[members[i]], TextComparer) == 0;
                peerStart[i] = samePeer ? peerStart[i - 1] : i;
                peerOrdinal[i] = samePeer ? peerOrdinal[i - 1] : peerOrdinal[i - 1] + 1;
            }

            WindowFrameInput? frameInput = frame is null ? null : new WindowFrameInput(
                frame,
                startOffsets is null ? [] : members.Select(m => startOffsets[m]).ToList(),
                endOffsets is null ? [] : members.Select(m => endOffsets[m]).ToList(),
                frame.Unit == FrameUnit.Range && fn.Over.OrderBy.Count == 1 ? members.Select(m => sortKeys[m][0]).ToList() : null,
                fn.Over.OrderBy is [{ Direction: SortDirection.Descending }]);

            var output = new object?[members.Count];
            def.Evaluate(
                new WindowPartition(peerStart, peerOrdinal, members.Select(m => arguments[m]).ToList(), TextComparer, call, frameInput,
                    included is null ? null : members.Select(m => included[m]).ToList()),
                output);

            // Scatter back to the input positions: the node emits rows in input order, not window order.
            for (int i = 0; i < members.Count; i++)
                values[members[i]][slot] = ExpressionEvaluator.AsColumnType(output[i], declared, currency: false);
        }
    }

    /// <summary>What the call is written with has to be what the function takes (<see cref="WindowOptions"/>): a frame
    /// clause, RESPECT/IGNORE NULLS, FROM FIRST/LAST, DISTINCT.</summary>
    private static void CheckOptions(WindowFunction fn, WindowFunctionDef def)
    {
        void Require(bool written, WindowOptions option, string what)
        {
            if (written && !def.Options.HasFlag(option))
                throw new InvalidOperationException($"{fn.Name} takes no {what}.");
        }
        Require(fn.Over.Frame is not null, WindowOptions.Frame, "window frame");
        Require(fn.IgnoreNulls is not null, WindowOptions.NullTreatment, "RESPECT NULLS or IGNORE NULLS");
        Require(fn.FromLast is not null, WindowOptions.FromLast, "FROM FIRST or FROM LAST");
        Require(fn.Distinct, WindowOptions.Distinct, "DISTINCT");
        Require(fn.Filter is not null, WindowOptions.Filter, "FILTER");
    }

    /// <summary>
    /// The standard's rules for a frame clause that the window, not the syntax, decides: GROUPS counts peer groups,
    /// so needs an ORDER BY; and a RANGE offset measures from one ORDER BY key, so needs exactly one.
    /// </summary>
    private static void CheckFrame(WindowFunction fn, WindowFrame frame)
    {
        if (frame.Unit == FrameUnit.Groups && fn.Over.OrderBy.Count == 0)
            throw new InvalidOperationException("A GROUPS frame needs an ORDER BY in its window.");
        if (frame.Unit == FrameUnit.Range && (frame.Start.Offset ?? frame.End.Offset) is not null && fn.Over.OrderBy.Count != 1)
            throw new InvalidOperationException("A RANGE frame with an offset needs exactly one ORDER BY key in its window.");
    }

    private (IReadOnlyList<OutputColumn> Columns, IEnumerable<object?[]> Rows) ExecuteAggregate(AggregateNode node, EvalScope? outer)
    {
        var (inColumns, inRowsEnum) = Execute(node.Input, outer);
        RequireGrouped(node, inColumns);
        bool bareCount = IsBareCountStar(node);
        AggregateColumns.TryGetValue(node, out IReadOnlyList<OutputColumn>? heldColumns);
        if (bareCount && heldColumns is not null)
            return (heldColumns, _describing ? [] : [[CountRows(inRowsEnum)]]);

        // Windows over the groups publish a column each, which the projection and ORDER BY read as any other.
        IReadOnlyList<WindowOutput> windows = node.Windows ?? [];
        var (windowTypes, columns) = WindowColumns(windows, inColumns);

        var outTypes = node.Projection
            .Select(item => ExpressionEvaluator.NumberTypeOf(item.Value, columns, _database.Catalog.Names, e => DeclaredType(e, columns))).ToList();
        var conversions = node.Projection.Select(item => ItemConversion(item.Value, columns)).ToList();
        string[]? names = heldColumns is not null ? null : OutputNames.Of([.. node.Projection.Select((item, i) => OutputNames.For(item, i,
            item.Value is ColumnReference reference ? OutputColumn.Find(columns, reference, _database.Catalog.Names)?.Qualifier : null))],
            _database.Catalog.Names);
        IReadOnlyList<OutputColumn> outColumns = heldColumns ?? (AggregateColumns[node] = node.Projection
            .Select((item, i) => OutputColumn.Computed(
                    names![i],
                    DeclaredType(item.Value, columns),
                    outTypes[i],
                    item.Value,
                    // A grouping key that is just a column still passes that stored column through, keeping its
                    // declared type and length; anything holding an aggregate is computed over the group.
                    item.Value is ColumnReference reference ? OutputColumn.Find(columns, reference, _database.Catalog.Names)?.Source : null)
                with
            {
                // The grouping produces both its keys and its aggregates, so both count as drawn from many
                // rows. An expression that merely evaluates per group (a concatenation of the key, say) is
                // still computed from one value, and describes itself as one.
                Origin = Aggregates(item.Value).Any() || item.Value is ColumnReference
                        ? ColumnOrigin.Aggregate
                        : ColumnOrigin.Expression,
                Variant = conversions[i].Variant,
                // A grouping key passes its column through; an aggregate reads nothing a key could stand for, and
                // contributes no table; any other expression over the groups reads the columns it names.
                Reads = item.Value is ColumnReference key ? OutputColumn.Find(columns, key, _database.Catalog.Names)?.Reads
                    : Aggregates(item.Value).Any() ? []
                    : ReadsOf(item.Value, columns),
            })
            .ToList());

        // Describing evaluates nothing. An aggregate is the one node that has a row over no input — COUNT(*) is 0 —
        // so letting it compute one hands the nodes above a row to evaluate, and a correlated subquery being
        // described has no outer row for them to read.
        if (_describing) return (outColumns, []);

        // A bare `SELECT COUNT(*)` wants the number of rows, not the rows. Everything below materialises the
        // whole input first — which for this shape is the entire cost, and pure waste: holding every decoded row
        // alive at once made counting a table cost more than reading it (measured, `scan.count_star` against
        // `scan.star`). Counting the same sequence lazily is the identical answer with nothing retained.
        if (bareCount)
            return (outColumns, [[CountRows(inRowsEnum)]]);

        // Aggregates can appear in the projection, HAVING (e.g. HAVING COUNT(*) > 30) and ORDER BY
        // (e.g. ORDER BY COUNT(*)); precompute all of them per group so each instance resolves.
        // A window's arguments and keys may hold aggregates too — RANK() OVER (ORDER BY SUM(x)).
        var aggregateCalls = node.Projection.SelectMany(i => Aggregates(i.Value))
            .Concat(node.Having is { } h ? Aggregates(h) : [])
            .Concat(node.OrderBy.SelectMany(k => Aggregates(k.Value)))
            .Concat(windows.SelectMany(w => w.Function.Expressions().SelectMany(Aggregates)))
            .Select(call => new AggregateSpec(this, call, inColumns))
            .ToList();

        GroupState NewGroupState(object?[]? firstRow)
        {
            var calls = new GroupAggregate?[aggregateCalls.Count];
            for (int i = 0; i < calls.Length; i++)
            {
                // An aggregate collected from a nested subquery may belong to that subquery (its argument
                // references the subquery's own columns, not this group's) — it can't be computed here, so it is
                // left out; the subquery computes it itself. A genuine outer aggregate resolves fine.
                try { calls[i] = new GroupAggregate(this, aggregateCalls[i]); }
                catch (InvalidOperationException) { }
            }
            return new GroupState { KeyRow = firstRow, Calls = calls };
        }

        // One pass over the input, each row fed to its group's aggregates as it arrives; no row is held beyond
        // its group's first and, for LAST, its latest. Holding every row for the length of the grouping was most
        // of what a GROUP BY allocated, and it kept all of them alive into the collector's older generations.
        // An empty input still has its one group when there is no GROUP BY: COUNT(*) over nothing is 0.
        ExpressionEvaluator rowEval = Eval(inColumns, [], outer); // one evaluator, rebound per row
        var groupStates = new List<GroupState>();
        int keyCount = node.GroupBy.Count;
        GroupState? single = keyCount == 0 ? NewGroupState(null) : null;
        if (single is not null) groupStates.Add(single);
        var byKey = new Dictionary<GroupKey, GroupState>();
        bool[] keyByText = ComparedAsText(node.GroupBy, inColumns);
        // A key is grouped as the type it declares, as its projected value is converted to it: an IIF choosing a
        // Single or a Double groups as a Double (verified vs ACE: the two are two groups, ordered as Doubles).
        Type?[] keyTypes = [.. node.GroupBy.Select((key, i) => node.KeyTypes?[i] ?? ItemConversion(key, inColumns).ConvertTo)];
        int[] keySlots = [.. node.GroupBy.Select(key => key is ColumnReference reference
            ? EvalScope.Locate(inColumns, reference, _database.Catalog.Names, throwIfAmbiguous: false) : -1)];
        // A Yes/No column has no Null to group by: ACE refuses the query when a row gives it one, which only the
        // unmatched side of an outer join can (verified: GROUP BY that column fails with these words, and answers
        // once every row is matched).
        bool[] yesNoKey = [.. keySlots.Select(slot => slot >= 0
            && inColumns[slot].Source is { Column.IsBitFlag: true })];
        foreach (object?[] row in inRowsEnum)
        {
            rowEval.Rebind(row);
            GroupState? state = single;
            if (state is null)
            {
                // Text is keyed here, once — as GroupKey would key it, so it holds these values as they are — and
                // the group keeps them for ordering the output, where they used to be evaluated and keyed again.
                var keyValues = new object?[keyCount];
                for (int i = 0; i < keyValues.Length; i++)
                    keyValues[i] = yesNoKey[i] && row[keySlots[i]] is null
                        ? throw new InvalidOperationException("No current record.")
                        : ExpressionEvaluator.SortKey(Compared(ExpressionEvaluator.AsColumnType(
                        keySlots[i] >= 0 ? row[keySlots[i]] : rowEval.Evaluate(node.GroupBy[i]), keyTypes[i], currency: false),
                        keyByText[i]), TextComparer);
                var key = new GroupKey(keyValues, TextComparer);
                ref GroupState? slot = ref CollectionsMarshal.GetValueRefOrAddDefault(byKey, key, out bool exists);
                state = slot ??= NewGroupState(row);
                if (!exists)
                {
                    state.Keys = key.Values;
                    groupStates.Add(state); // first-appearance order, which a stable ORDER BY keeps between ties
                }
            }
            state.KeyRow ??= row;

            GroupAggregate?[] calls = state.Calls;
            for (int i = 0; i < calls.Length; i++)
            {
                if (calls[i] is not { } aggregate) continue;
                try { aggregate.Add(row, rowEval); }
                catch (InvalidOperationException) { calls[i] = null; }
            }
        }

        // The groups HAVING keeps, each with the row that resolves its keys, its aggregates' values, and its
        // grouping key as compared. Every group is evaluated through one scope, rebound to it: HAVING, the windows
        // and the projection each take the groups one at a time, and a scope per group made every group resolve its
        // column references afresh.
        var groups = new List<(object?[] KeyRow, Dictionary<FunctionCall, object?> Values, object?[] Keys)>();
        // The nodes that are GROUP BY expressions, which a group's evaluation takes as its keys (Grouping).
        var grouped = new HashSet<Expression>(ReferenceEqualityComparer.Instance);
        void Grouped(Expression e)
        {
            if (e is not ColumnReference && node.GroupBy.Any(key => SameExpression(e, key, inColumns))) grouped.Add(e);
            else foreach (Expression operand in e.Operands() ?? []) Grouped(operand);
        }
        foreach (Expression read in node.Projection.Select(item => item.Value)
                     .Concat(node.Having is { } having ? [having] : []).Concat(node.OrderBy.Select(key => key.Value)))
            Grouped(read);
        ExpressionEvaluator groupEval = Eval(inColumns, [], outer).Grouping(grouped);
        foreach (GroupState state in groupStates)
        {
            var values = new Dictionary<FunctionCall, object?>(ReferenceComparer.Instance);
            for (int i = 0; i < aggregateCalls.Count; i++)
            {
                // A call that failed on one of this group's rows is left out, as one that fails here is.
                if (state.Calls[i] is not { } aggregate) continue;
                try { values[aggregateCalls[i].Call] = aggregate.Result(rowEval); }
                catch (InvalidOperationException) { }
            }

            // Within a group every key value is constant, so the first row resolves group keys; aggregate
            // calls resolve from the precomputed map (threaded via the scope so correlated subqueries can
            // reach an outer aggregate). An empty group only happens for an aggregate with no GROUP BY over
            // zero rows (e.g. COUNT(*) -> 0); there are no key columns to resolve, so a null row suffices.
            object?[] keyRow = state.KeyRow ?? new object?[inColumns.Count];

            // HAVING filters whole groups after aggregation.
            if (node.Having is not null && !groupEval.Rebind(keyRow, values).IsTrue(node.Having))
                continue;
            groups.Add((keyRow, values, state.Keys));
        }

        // The windows see the groups as their rows, as the standard orders it: after HAVING, before the projection.
        var windowValues = new object?[windows.Count > 0 ? groups.Count : 0][];
        for (int i = 0; i < windowValues.Length; i++)
            windowValues[i] = new object?[windows.Count];
        for (int slot = 0; slot < windows.Count; slot++)
            ComputeWindow(windows[slot].Function, groups.Count, i => groupEval.Rebind(groups[i].KeyRow, groups[i].Values),
                inColumns, windowValues, slot, windowTypes[slot]);

        // Each output row carries its ORDER BY key values AND its grouping-key values, to sort the groups
        // afterward: by ORDER BY if present, otherwise — matching Access, which returns GROUP BY results ascending
        // by the grouping columns — by the group key (this also makes a TOP-1-over-a-GROUP-BY deterministic, as
        // Access/SQL Server do). The grouping key is the one the group was found by, already keyed.
        var outRows = new List<(object?[] Row, object?[] SortKeys, object?[] GroupKeys)>(groups.Count);
        bool[] sortByText = ComparedAsText(node.OrderBy.Select(k => k.Value), columns);
        ExpressionEvaluator? windowEval = windows.Count > 0 ? Eval(columns, [], outer).Grouping(grouped) : null;
        for (int g = 0; g < groups.Count; g++)
        {
            var (keyRow, values, keys) = groups[g];
            ExpressionEvaluator eval = windowEval is null
                ? groupEval.Rebind(keyRow, values)
                : windowEval.Rebind([.. keyRow, .. windowValues[g]], values);

            var row = new object?[node.Projection.Count];
            for (int i = 0; i < row.Length; i++)
                row[i] = ExpressionEvaluator.ToResultPlaces(
                    ExpressionEvaluator.AsColumnType(eval.Evaluate(node.Projection[i].Value), conversions[i].ConvertTo, currency: false),
                    outTypes[i]);
            // Only compared, never returned — so text keys carry their collation keys (see SortKey).
            var sortKeys = node.OrderBy.Count == 0 ? [] : new object?[node.OrderBy.Count];
            for (int i = 0; i < sortKeys.Length; i++)
                sortKeys[i] = ExpressionEvaluator.SortKey(Compared(eval.Evaluate(node.OrderBy[i].Value), sortByText[i]), TextComparer);
            outRows.Add((row, sortKeys, keys));
        }

        if (node.OrderBy.Count > 0)
            // Stable (see SortNode): groups with equal ORDER BY keys keep their input (first-appearance) order.
            outRows = outRows.OrderBy(x => x, Comparer<(object?[] Row, object?[] SortKeys, object?[] GroupKeys)>.Create(
                (a, b) => CompareEvaluatedKeys(node.OrderBy, a.SortKeys, b.SortKeys, TextComparer))).ToList();
        else if (keyCount > 0)
            // No explicit ORDER BY: Access orders GROUP BY output ascending by the grouping columns.
            outRows.Sort((a, b) =>
            {
                for (int i = 0; i < keyCount; i++)
                {
                    int c = ExpressionEvaluator.CompareForSort(a.GroupKeys[i], b.GroupKeys[i], TextComparer);
                    if (c != 0) return c;
                }
                return 0;
            });

        // WITH TIES is cut here, where the groups' ORDER BY keys still are (it always has an ORDER BY).
        if (node.Ties is { } ties)
            outRows = CutWithTies(outRows, x => x.SortKeys, node.OrderBy, ties, outer);

        return (outColumns, outRows.Select(x => x.Row));
    }

    /// <summary>
    /// Refuses a grouped query that reads a column of its rows outside an aggregate where the column is neither a GROUP
    /// BY expression nor inside an expression that is one — in the projection, HAVING, ORDER BY or a window, or as an
    /// outer reference in a subquery of any of them. Evaluated, it would read whichever row its group met first.
    /// Verified vs ACE: <c>CategoryID + 1</c> grouped by <c>CategoryID</c> is taken, while <c>CategoryID</c> grouped by
    /// <c>CategoryID + 1</c>, <c>Mid(x, 1, 2)</c> grouped by <c>Mid(x, 1, 1)</c> and <c>x</c> grouped by
    /// <c>UCase(x)</c> are each refused.
    /// </summary>
    private void RequireGrouped(AggregateNode node, IReadOnlyList<OutputColumn> columns)
    {
        IEnumerable<Expression> read = node.Projection.Select(item => item.Value)
            .Concat(node.Having is { } having ? [having] : [])
            .Concat(node.OrderBy.Select(key => key.Value))
            .Concat((node.Windows ?? []).SelectMany(w => w.Function.Expressions()));
        foreach (Expression expression in read)
            if (Ungrouped(expression) is { } column)
                throw new InvalidOperationException(
                    $"Your query does not include the specified expression '{column.Column}' as part of an aggregate function.");

        // A column that is not one of these rows' — an enclosing query's, or a window's output — is not grouped here.
        ColumnReference? Ungrouped(Expression e) =>
            node.GroupBy.Any(key => SameExpression(e, key, columns)) ? null : e switch
            {
                FunctionCall f when QueryPlanner.IsAggregate(f.Name) => null,
                ColumnReference c => EvalScope.Locate(columns, c, _database.Catalog.Names, throwIfAmbiguous: false) >= 0 ? c : null,
                ScalarSubquery s => UngroupedOuter(s.Query),
                ExistsExpression x => UngroupedOuter(x.Query),
                InSubqueryExpression i => Ungrouped(i.Value) ?? UngroupedOuter(i.Query),
                _ => e.Operands()?.Select(Ungrouped).FirstOrDefault(c => c is not null),
            };

        // A subquery's own tables come first, so only a reference qualified by a table it does not name can be one of
        // these rows' columns; an unqualified name is left to the subquery. An aggregate there over these rows is
        // computed per group (see Aggregates), so is not looked into.
        ColumnReference? UngroupedOuter(SqlStatement query)
        {
            var named = new HashSet<string>(_database.Catalog.Names);
            ColumnPruning.Walk(query, n =>
            {
                if (n is NamedTable table) named.Add(table.Alias ?? table.Name);
                else if (n is SubqueryTable { Alias: { } alias }) named.Add(alias);
                return true;
            });
            ColumnReference? found = null;
            ColumnPruning.Walk(query, n =>
            {
                if (found is not null || n is FunctionCall f && QueryPlanner.IsAggregate(f.Name)) return false;
                if (n is ColumnReference { Table: { } table } c && !named.Contains(table)) found = Ungrouped(c);
                return true;
            });
            return found;
        }
    }

    /// <summary>Whether two expressions are the same expression: the same node with the same operands, a column
    /// being the same column of <paramref name="columns"/> however it is qualified (verified vs ACE:
    /// <c>P.CategoryID</c> is grouped by <c>CategoryID</c>).</summary>
    private bool SameExpression(Expression a, Expression b, IReadOnlyList<OutputColumn> columns)
    {
        bool sameNode = (a, b) switch
        {
            (ColumnReference x, ColumnReference y) => EvalScope.Locate(columns, x, _database.Catalog.Names, throwIfAmbiguous: false) is var slot
                && slot >= 0 && slot == EvalScope.Locate(columns, y, _database.Catalog.Names, throwIfAmbiguous: false),
            (FunctionCall x, FunctionCall y) => TextFold.SameName(x.Name, y.Name)
                && x.Distinct == y.Distinct && (x.WithinGroup ?? []).SequenceEqual(y.WithinGroup ?? [])
                && (x.Filter is null) == (y.Filter is null),
            (BinaryExpression x, BinaryExpression y) => x.Operator == y.Operator,
            (UnaryExpression x, UnaryExpression y) => x.Operator == y.Operator,
            (InListExpression x, InListExpression y) => x.Negated == y.Negated,
            (BetweenExpression x, BetweenExpression y) => x.Negated == y.Negated,
            (CaseExpression x, CaseExpression y) =>
                x.WhenClauses.Count == y.WhenClauses.Count && (x.ElseResult is null) == (y.ElseResult is null),
            // A leaf, whose record equality compares everything it holds.
            _ => a.Operands() is null && a.Equals(b),
        };
        if (!sameNode) return false;

        List<Expression> left = [.. a.Operands() ?? []], right = [.. b.Operands() ?? []];
        return left.Count == right.Count && left.Zip(right).All(pair => SameExpression(pair.First, pair.Second, columns));
    }

    /// <summary>
    /// Whether <paramref name="node"/> is exactly <c>SELECT COUNT(*)</c> over its input — one output column,
    /// nothing to group by, no HAVING and no ORDER BY — so the answer is the input's row count and the rows
    /// themselves are never looked at.
    /// </summary>
    /// <remarks>
    /// Every condition earns its place. A GROUP BY needs the rows to partition them; a HAVING or ORDER BY may
    /// reference other aggregates over them; a second projection item may be any expression at all; and
    /// <c>COUNT(DISTINCT …)</c> or <c>COUNT(col)</c> counts values, not rows, so only the star form qualifies.
    /// </remarks>
    private static bool IsBareCountStar(AggregateNode node) =>
        node.GroupBy.Count == 0
        && node.Having is null
        && node.OrderBy.Count == 0
        && node.Projection is [{ Value: FunctionCall { Distinct: false, Filter: null, Arguments: [StarExpression] } call }]
        && TextFold.Fold(call.Name, TextFold.Letters.None, out _) is "COUNT";

    /// <summary>Counts a row sequence without retaining it. COUNT is an Access Long Integer, so the count is an
    /// <see cref="int"/> — the same type <see cref="GroupAggregate"/> gives, which EF reads with GetInt32.</summary>
    private static int CountRows(IEnumerable<object?[]> rows)
    {
        int count = 0;
        foreach (object?[] _ in rows)
            count++;
        return count;
    }

    /// <summary>One group while the input streams past: the row that resolves its keys, and each aggregate call's
    /// accumulator — null for a call that cannot be computed over this group.</summary>
    private sealed class GroupState
    {
        public object?[]? KeyRow;
        public required GroupAggregate?[] Calls;
        /// <summary>The grouping key's values as compared, which order the groups when there is no ORDER BY;
        /// empty without a GROUP BY.</summary>
        public object?[] Keys = [];
    }

    /// <summary>
    /// What an aggregate call decides from its input's columns alone — its name, whether it reads a Variant's text,
    /// whether its argument is a Currency — made once per execution and read by every group.
    /// </summary>
    /// <remarks>Each of these walks the column list. Asked per group they cost a multi-aggregate GROUP BY over a
    /// thousand groups more than a quarter of its time, for answers that never change between groups. Currency is
    /// decided on first use rather than up front, so it is only ever asked where the computation reaches it, as
    /// before.</remarks>
    private sealed class AggregateSpec(QueryExecutor executor, FunctionCall call, IReadOnlyList<OutputColumn> columns)
    {
        private bool? _currency;
        private bool? _byText;
        private bool _validated;

        public FunctionCall Call
        {
            get
            {
                // Arity is query shape, not group state. Keep validation lazy, as before, but do it
                // only once after it succeeds rather than once for every group.
                if (!_validated)
                {
                    ExpressionEvaluator.ValidateArity(Name, call.Arguments.Count);
                    _validated = true;
                }
                return call;
            }
        }
        public string Name { get; } = TextFold.Fold(call.Name, TextFold.Letters.None, out _);

        /// <summary>Min, Max, First and Last take a Variant's or a Mixed value's text (verified vs ACE: Max of 3, 10
        /// and 25 held as Variants is "3").</summary>
        public bool ByText => _byText ??= ExpressionFunctions<Expression>.KeepsArgumentType(Name)
            && executor.VarianceOf(call.Arguments[0], columns) != Variance.None;

        public bool Currency => _currency ??=
            ExpressionEvaluator.IsCurrency(call.Arguments[0], columns, executor._database.Catalog.Names, e => executor.DeclaredType(e, columns));
    }

    /// <summary>
    /// One aggregate call over one group, fed the group's rows as they stream past (<see cref="Add"/>) and read
    /// once they have all arrived (<see cref="Result"/>). It holds what the answer needs and no more: a count, a
    /// running sum, the distinct values seen, the listed values — never the rows, except the one or two that
    /// First, Last and a percentile's fraction are evaluated on.
    /// </summary>
    /// <remarks>Every rule of the old per-group computation carries over unchanged, and so does its order: FILTER
    /// narrows before anything else looks at a row, COUNT(*) included; First and Last are evaluated on their row
    /// only when read, so an argument that would fail on some other row still does not; values reach the running
    /// aggregate in scan order, which SUM's type (its first value's) depends on.</remarks>
    private sealed class GroupAggregate
    {
        private enum Kind { CountRows, First, Last, List, Percentile, Pair, Running }

        private readonly QueryExecutor _executor;
        private readonly FunctionCall _call;
        private readonly string _name;
        private readonly Kind _kind;
        private readonly bool _byText;

        private int _count;
        private object?[]? _first;
        private object?[]? _last;
        private readonly List<(object? Value, object?[] Keys)>? _listed;
        private readonly List<object?>? _values;
        private readonly RunningAggregate? _running;
        private readonly HashSet<GroupKey>? _seen;

        public GroupAggregate(QueryExecutor executor, AggregateSpec spec)
        {
            _executor = executor;
            _call = spec.Call;
            _name = spec.Name;
            Expression? arg = _call.Arguments.Count > 0 ? _call.Arguments[0] : null;

            // COUNT(*) counts rows; DISTINCT is meaningless there (and EF never emits it).
            if (_name == "COUNT" && arg is StarExpression or null)
            {
                _kind = Kind.CountRows;
                return;
            }

            _byText = spec.ByText;
            if (_name == "FIRST") _kind = Kind.First;
            else if (_name == "LAST") _kind = Kind.Last;
            else if (FunctionCall.IsListAggregate(_name))
            {
                _kind = Kind.List;
                _listed = [];
            }
            else if (_call.WithinGroup is not null)
            {
                _kind = Kind.Percentile;
                _values = [];
            }
            else if (RunningAggregate.IsPair(_name))
            {
                // A binary set function reads a pair from each row; the standard gives it no DISTINCT.
                if (_call.Distinct)
                    throw new NotSupportedException($"{_call.Name} takes no DISTINCT.");
                _kind = Kind.Pair;
                _running = new RunningAggregate(_name, countRows: false, currency: false, executor.TextComparer);
            }
            else
            {
                _kind = Kind.Running;
                _running = new RunningAggregate(_name, countRows: false, currency: spec.Currency, executor.TextComparer);
                // COUNT(DISTINCT)/SUM(DISTINCT)/… aggregate the distinct set of the argument's values, deduped on
                // the same value-equality as SELECT DISTINCT and GROUP BY, so they dedupe exactly as ACE groups.
                // MIN/MAX are unaffected by dedup, but applying it uniformly keeps the one code path.
                if (_call.Distinct) _seen = [];
            }
        }

        /// <summary>Feeds one of the group's rows, with <paramref name="eval"/> already bound to it.</summary>
        public void Add(object?[] row, ExpressionEvaluator eval)
        {
            // FILTER (WHERE …) narrows the group before anything else looks at it — COUNT(*) included.
            if (_call.Filter is { } filter && !eval.IsTrue(filter))
                return;

            switch (_kind)
            {
                case Kind.CountRows:
                    _count++;
                    break;
                // FIRST/LAST return the argument's value from the first/last row of the group in scan order — NOT
                // null-filtered (verified vs ACE: First over a leading NULL row returns NULL).
                case Kind.First:
                    _first ??= row;
                    break;
                case Kind.Last:
                    _last = row;
                    break;
                // A list aggregate, ordered or not: STRING_AGG may go without its WITHIN GROUP, in which case the
                // values list in the order the rows arrive (no keys, no directions — the sort is stable).
                case Kind.List:
                    {
                        IReadOnlyList<Expression> keys = _call.WithinGroupKeys;
                        object? value = eval.Evaluate(_call.Arguments[0]);
                        var keyValues = new object?[keys.Count];
                        for (int i = 0; i < keyValues.Length; i++) keyValues[i] = eval.Evaluate(keys[i]);
                        _listed!.Add((value, keyValues));
                        break;
                    }
                case Kind.Percentile:
                    _first ??= row;
                    _values!.Add(eval.Evaluate(_call.Arguments[1]));
                    break;
                case Kind.Pair:
                    _running!.AddPair(eval.Evaluate(_call.Arguments[0]), eval.Evaluate(_call.Arguments[1]));
                    break;
                default:
                    {
                        object? value = Compared(eval.Evaluate(_call.Arguments[0]), _byText);
                        if (_seen is not null && (value is null || !_seen.Add(new GroupKey([value], _executor.TextComparer))))
                            return;
                        _running!.Add(value);
                        break;
                    }
            }
        }

        /// <summary>The aggregate over every row fed. <paramref name="eval"/> is rebound to a held row where one
        /// is evaluated.</summary>
        public object? Result(ExpressionEvaluator eval) => _kind switch
        {
            Kind.CountRows => _count,
            Kind.First => _first is null ? null : Compared(eval.Rebind(_first).Evaluate(_call.Arguments[0]), _byText),
            Kind.Last => _last is null ? null : Compared(eval.Rebind(_last).Evaluate(_call.Arguments[0]), _byText),
            Kind.List => _listed!.Count == 0 ? null : ListAgg.Of(
                _listed,
                _call.Arguments.Count - _call.WithinGroupKeys.Count == 2 ? (string)((LiteralExpression)_call.Arguments[1]).Value! : "",
                _call.WithinGroup ?? [],
                _call.Distinct,
                _executor.TextComparer),
            // The fraction is the group's, so any row gives it; the standard makes it a constant.
            Kind.Percentile => _values!.Count == 0 ? null : Percentile.Of(_name,
                _values,
                eval.Rebind(_first!).Evaluate(_call.Arguments[0]),
                _call.WithinGroup![0],
                _executor.TextComparer),
            _ => _running!.Result,
        };
    }

    private static IEnumerable<FunctionCall> Aggregates(Expression e)
    {
        switch (e)
        {
            case FunctionCall f when QueryPlanner.IsAggregate(f.Name):
                yield return f;
                break;
            // Descend into subqueries: an aggregate over an *outer* column may appear there (a correlated
            // subquery). Its own aggregates come along too, but are skipped when they can't be computed in
            // this group's scope.
            case ScalarSubquery s:
                foreach (FunctionCall a in AggregatesInSelect(s.Query)) yield return a;
                break;
            case ExistsExpression x:
                foreach (FunctionCall a in AggregatesInSelect(x.Query)) yield return a;
                break;
            case InSubqueryExpression i:
                foreach (FunctionCall a in Aggregates(i.Value).Concat(AggregatesInSelect(i.Query))) yield return a;
                break;
            // Operands include both halves of every CASE arm, and the ELSE. An aggregate in a CASE is computed for
            // the group up front and handed to the evaluator by reference — the standard specifies the same order,
            // that aggregates in a WHEN are evaluated before the CASE rather than by it. Conditions matter as much
            // as results: `HAVING CASE WHEN COUNT(*) > 1 THEN …` carries the aggregate in the condition.
            default:
                foreach (FunctionCall a in e.Operands()?.SelectMany(Aggregates) ?? [])
                    yield return a;
                break;
        }
    }

    /// <summary>All aggregate calls anywhere in a subquery's clauses (projection, WHERE, HAVING, GROUP BY,
    /// ORDER BY) — used to surface outer aggregates that a correlated subquery references.</summary>
    /// <summary>The aggregate calls anywhere in a subquery. A set operation is walked into on both sides rather
    /// than skipped: an aggregate over an OUTER column can sit in either arm, and missing one leaves it
    /// uncomputed for the group — the evaluator would then fail to resolve it, so declining is not safe here the
    /// way it is for the decorrelation rewrites.</summary>
    private static IEnumerable<FunctionCall> AggregatesInSelect(SqlStatement statement) => statement switch
    {
        SelectStatement s => s.Projection.SelectMany(i => Aggregates(i.Value))
            .Concat(s.Where is { } w ? Aggregates(w) : [])
            .Concat(s.Having is { } h ? Aggregates(h) : [])
            .Concat(s.GroupBy.SelectMany(Aggregates))
            .Concat(s.OrderBy.SelectMany(o => Aggregates(o.Value))),
        SetOperationStatement so => AggregatesInSelect(so.Left).Concat(AggregatesInSelect(so.Right)),
        ValuesStatement v => v.Rows.SelectMany(r => r.SelectMany(Aggregates)),
        _ => [],
    };

    /// <summary>The DISTINCT / GROUP BY / INTERSECT / EXCEPT key: a value tuple compared on exactly the terms
    /// the evaluator compares values on, and hashed on its matching <see cref="ExpressionEvaluator.KeyHash"/>.
    /// </summary>
    /// <remarks>
    /// Two keys are the same key when <c>=</c> would call them equal: text is one value when the database's
    /// collation says so (case and trailing spaces fold, and so does whatever else that order folds — <c>ß</c>
    /// and <c>ss</c>), and a number folds across its CLR types, so a LONG 1 and a DOUBLE 1.0 arriving under one
    /// key are one group. Both are measured — ACE returns a single group for either — and a column alone never
    /// mixes numeric types, so the second only shows up through an expression, e.g. an <c>IIF</c> whose arms
    /// are typed differently.
    /// </remarks>
    internal sealed class GroupKey(object?[] values, LibRed.Storage.JetTextComparer text) : IEquatable<GroupKey>
    {
        // Text is held as its collation key, made once: every Equals and hash then works on bytes, and agrees
        // with the text comparison exactly because it is that comparison's own key.
        private readonly object?[] _values = Keyed(values, text);
        private readonly LibRed.Storage.JetTextComparer _text = text;

        /// <summary>The values with each text replaced by its sort key. Anything else is its own key, so values
        /// holding no text are kept as passed rather than copied — a copy per key cost a numeric DISTINCT a
        /// quarter of its time.</summary>
        private static object?[] Keyed(object?[] values, LibRed.Storage.JetTextComparer text)
        {
            if (Array.FindIndex(values, v => v is string) < 0)
                return values;
            var keyed = new object?[values.Length];
            for (int i = 0; i < values.Length; i++)
                keyed[i] = ExpressionEvaluator.SortKey(values[i], text);
            return keyed;
        }

        public bool Equals(GroupKey? other)
        {
            if (other is null || _values.Length != other._values.Length) return false;
            for (int i = 0; i < _values.Length; i++)
                if (!KeyEquals(_values[i], other._values[i], _text)) return false;
            return true;
        }

        /// <summary>The values as compared — text as its collation key — which also order the groups.</summary>
        public object?[] Values => _values;

        public override bool Equals(object? obj) => Equals(obj as GroupKey);
        public override int GetHashCode()
        {
            var hash = new HashCode();
            foreach (object? v in _values)
            {
                if (v is ExpressionEvaluator.CollatedText collated)
                    hash.AddBytes(collated.Key);
                else
                    hash.Add(v is null ? 0 : ExpressionEvaluator.KeyHash(v, _text));
            }
            return hash.ToHashCode();
        }

        // Folds within a kind, because GetHashCode partitions by kind: calling a number and its text spelling
        // one key would bucket them apart and split the group anyway.
        private static bool KeyEquals(object? a, object? b, LibRed.Storage.JetTextComparer text) => (a, b) switch
        {
            (null, null) => true,
            (null, _) or (_, null) => false,
            (ExpressionEvaluator.CollatedText x, ExpressionEvaluator.CollatedText y) => x.Key.AsSpan().SequenceEqual(y.Key),
            (ExpressionEvaluator.CollatedText, _) or (_, ExpressionEvaluator.CollatedText) => false,
            _ => ExpressionEvaluator.KeyEqual(a, b, text),
        };
    }

    private sealed class ReferenceComparer : IEqualityComparer<FunctionCall>
    {
        public static readonly ReferenceComparer Instance = new();
        public bool Equals(FunctionCall? x, FunctionCall? y) => ReferenceEquals(x, y);
        public int GetHashCode(FunctionCall obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }
}
