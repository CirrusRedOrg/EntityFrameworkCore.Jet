using LibRed.Sql.Ast;

namespace LibRed.Engine.Execution;

/// <summary>
/// The column bindings visible while evaluating an expression: the current row's schema and
/// values, plus a link to the enclosing query's scope so correlated subqueries can resolve
/// outer columns.
/// </summary>
internal sealed class EvalScope(
    IReadOnlyList<OutputColumn> schema, object?[] row, EvalScope? outer,
    IReadOnlyDictionary<FunctionCall, object?>? aggregates = null)
{
    // The current row's values. Mutable so a hot loop (e.g. a join's per-row key/residual evaluation) can
    // rebind the same scope + evaluator to successive rows instead of allocating a fresh pair each iteration;
    // the schema and outer link are fixed for the scope's lifetime.
    private object?[] row = row;

    /// <summary>Points this scope at a new row of the same schema (see <see cref="Rebind(object?[])"/>'s callers for why
    /// reuse is worthwhile). Returns the scope for fluent use.</summary>
    public EvalScope Rebind(object?[] newRow)
    {
        row = newRow;
        return this;
    }

    // The precomputed aggregates, rebindable with the row: a grouped query evaluates every group through one
    // scope, each group bringing its key row and its own aggregate values.
    private IReadOnlyDictionary<FunctionCall, object?>? aggregates = aggregates;

    /// <summary>Points this scope at another group: its key row and its aggregates' values.</summary>
    public EvalScope Rebind(object?[] newRow, IReadOnlyDictionary<FunctionCall, object?> newAggregates)
    {
        row = newRow;
        aggregates = newAggregates;
        return this;
    }

    /// <summary>Resolves a precomputed aggregate (by reference), walking out to enclosing scopes so an outer
    /// aggregate referenced inside a correlated subquery (e.g. <c>… WHERE x = MAX(o.Col) …</c>) is found.</summary>
    public bool TryResolveAggregate(FunctionCall call, out object? value)
    {
        if (aggregates is not null && aggregates.TryGetValue(call, out value)) return true;
        if (outer is not null) return outer.TryResolveAggregate(call, out value);
        value = null;
        return false;
    }

    // Where each reference resolved, by reference. Only the row moves between rows (see Rebind), so where a
    // reference lands does not, and neither does whether it is ambiguous.
    private Dictionary<ColumnReference, int>? _resolved;
    private ColumnReference? _firstReference;
    private int _firstSlot;

    /// <summary>A scope of these same columns inside another enclosing row, holding where each reference has been
    /// resolved here: a correlated plan is run again for every outer row, over the same columns each time.</summary>
    public EvalScope Within(EvalScope enclosing) => new(schema, [], enclosing)
    {
        _resolved = _resolved, _firstReference = _firstReference, _firstSlot = _firstSlot,
    };

    /// <summary>The value of the column <paramref name="reference"/> names, here or in an enclosing scope, matching
    /// names by <paramref name="names"/> — the database's <see cref="LibRed.Catalog.JetCatalog.Names"/>.</summary>
    public bool TryResolve(ColumnReference reference, IEqualityComparer<string> names, out object? value)
    {
        int found = Slot(reference, names);
        if (found >= 0)
        {
            value = row[found];
            return true;
        }

        if (outer is not null)
            return outer.TryResolve(reference, names, out value);

        value = null;
        return false;
    }

    /// <summary>Where <paramref name="reference"/> is among this scope's own columns, or -1 (<see cref="Locate"/>),
    /// remembered for every row; an ambiguous one throws.</summary>
    internal int Slot(ColumnReference reference, IEqualityComparer<string> names)
    {
        // Resolve each reference once rather than re-scanning every column — two case-insensitive compares
        // apiece, and no early exit, since the same pass is proving the reference unambiguous — for every row.
        // A scope with no schema of its own resolves nothing here and goes straight out, so it memoises
        // nothing. An ambiguous reference throws rather than caching, and would throw again either way.
        int found;
        if (schema.Count == 0)
        {
            found = -1;
        }
        else if (_firstReference is null)
        {
            // Most scopes read one or two references. Keep the first binding directly, avoiding a
            // dictionary lookup per row (and the dictionary altogether for a one-reference scope).
            found = Locate(schema, reference, names);
            _firstSlot = found;
            _firstReference = reference;
        }
        else if (ReferenceEquals(reference, _firstReference))
        {
            found = _firstSlot;
        }
        else
        {
#pragma warning disable IDE0028 // AST references are keyed by identity, not by rehashing their names per row.
            _resolved ??= new Dictionary<ColumnReference, int>(ReferenceEqualityComparer.Instance);
#pragma warning restore IDE0028
            if (!_resolved.TryGetValue(reference, out found))
                _resolved[reference] = found = Locate(schema, reference, names);
        }
        return found;
    }

    /// <summary>The index of the one column of <paramref name="schema"/> that <paramref name="reference"/> names,
    /// or -1 for none. Scans to the end whether or not it has matched, because finding a second match is what
    /// makes the reference ambiguous — which throws, or with <paramref name="throwIfAmbiguous"/> false is -1 too,
    /// for a caller planning ahead that must leave the error to the row that would raise it. Names and qualifiers
    /// match by <paramref name="names"/>, the database's <see cref="LibRed.Catalog.JetCatalog.Names"/>.</summary>
    internal static int Locate(IReadOnlyList<OutputColumn> schema, ColumnReference reference,
        IEqualityComparer<string> names, bool throwIfAmbiguous = true)
    {
        int found = -1;
        for (int i = 0; i < schema.Count; i++)
        {
            if (!names.Equals(schema[i].Name, reference.Column)
                || reference.Table is not null && !names.Equals(schema[i].Qualifier, reference.Table)) continue;

            if (found >= 0)
                return throwIfAmbiguous
                    ? throw new InvalidOperationException($"Column reference '{reference.QualifiedName}' is ambiguous.")
                    : -1;
            found = i;
        }
        return found;
    }

    /// <summary>The current row's value at a 1-based column position.</summary>
    public object? At(int position) =>
        position >= 1 && position <= row.Length
            ? row[position - 1]
            : throw new InvalidOperationException(
                $"'{position}' is not a valid field name or expression: ORDER BY {position} names no output column.");

    /// <summary>Every table alias visible in this scope and its enclosing scopes — so index selection on a
    /// correlated subquery knows which column references belong to the outer query (and are seekable constants).</summary>
    public IEnumerable<string> VisibleAliases()
    {
        foreach (OutputColumn c in schema)
            if (c.Qualifier is { } q)
                yield return q;
        if (outer is not null)
            foreach (string a in outer.VisibleAliases())
                yield return a;
    }

    /// <summary>Every column visible in this scope and its enclosing scopes — so decorrelating a correlated
    /// EXISTS can read the outer side's declared type, which decides whether a hash key is sound (see
    /// <see cref="ExistsSemiJoin"/>).</summary>
    public IReadOnlyList<OutputColumn> AllColumns()
    {
        if (outer is null) return schema;
        var all = new List<OutputColumn>(schema);
        all.AddRange(outer.AllColumns());
        return all;
    }
}

/// <summary>Executes a subquery, correlating it to an enclosing query's scope.</summary>
internal interface IScalarSubqueryRunner
{
    /// <summary>How text compares in this database: its page-0 collation, which every query-time text
    /// comparison uses whatever its operands (see <see cref="LibRed.Storage.JetTextComparer"/>).</summary>
    LibRed.Storage.JetTextComparer TextComparer { get; }

    /// <summary>How object names compare in this database (<see cref="LibRed.Catalog.JetCatalog.Names"/>), which
    /// a column reference is resolved by.</summary>
    IEqualityComparer<string> Names { get; }

    /// <summary>The subquery's single value, correlated to <paramref name="outerScope"/>.</summary>
    object? ExecuteScalar(SqlStatement query, EvalScope outerScope);

    /// <summary>True when the (possibly correlated) subquery returns at least one row. <paramref name="negated"/>
    /// says the question is NOT EXISTS, which ACE answers by comparing the correlation as written where EXISTS
    /// looks the outer value up in the subquery's column (verified: against a Yes/No column, EXISTS finds 1 and 2
    /// with True and NOT EXISTS still counts them as unmatched).</summary>
    bool ExecuteExists(SqlStatement query, EvalScope outerScope, bool negated = false);

    /// <summary>The values of the first column of the (possibly correlated) subquery — for <c>IN (subquery)</c>.</summary>
    List<object?> ExecuteColumn(SqlStatement query, EvalScope outerScope);

    /// <summary>
    ///     Membership of <paramref name="value" /> in a correlated subquery's column, answered from a hash rather
    ///     than by re-running the body for this row, together with whether that column held a null (which
    ///     <c>IN</c> reports as UNKNOWN, not as no-match). Null when the subquery has no such form and the caller
    ///     should fall back to <see cref="ExecuteColumn" />.
    /// </summary>
    (bool Found, bool HasNull)? ExecuteInSubquery(SqlStatement query, Expression value, object? evaluated, EvalScope outerScope);

    /// <summary>
    ///     Membership of <paramref name="value" /> in an <b>uncorrelated</b> subquery's already-hoisted column,
    ///     answered from a hash set built once instead of by walking the hoisted list for every outer row.
    ///     Null when no set applies — the body was not hoisted, its values are of mixed kinds, or the probe is of
    ///     a different kind from them — and the caller then scans <see cref="ExecuteColumn" />'s values as before.
    /// </summary>
    (bool Found, bool HasNull)? LookupHoistedIn(SqlStatement query, object value);

    /// <summary>Whether the IN subquery <paramref name="query"/> is a lookup ACE answers through its Yes/No column's index,
    /// for a written value or one of the outer row's (<paramref name="joined"/>) (<see cref="Planning.IndexSelection.LooksUpByIndex"/>).</summary>
    bool LooksUpByIndex(SqlStatement query, bool joined);
}
