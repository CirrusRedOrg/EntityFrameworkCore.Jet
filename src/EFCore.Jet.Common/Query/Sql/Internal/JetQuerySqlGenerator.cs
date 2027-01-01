using EntityFrameworkCore.Jet.Infrastructure;
using EntityFrameworkCore.Jet.Utilities;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage.Internal;

namespace EntityFrameworkCore.Jet.Query.Sql.Internal
{
    /// <summary>
    ///     This API supports the Entity Framework Core infrastructure and is not intended to be used
    ///     directly from your code. This API may change or be removed in future releases.
    /// </summary>
    public class JetQuerySqlGenerator : QuerySqlGenerator, IJetExpressionVisitor
    {
        private static readonly Dictionary<string, string> _convertMappings = new()
        {
            { nameof(Boolean), "CBOOL" },
            { nameof(Byte), "CBYTE" },
            { nameof(SByte), "CINT" },
            { nameof(Int16), "CINT" },
            { nameof(Int32), "CLNG" },
            { nameof(Int64), "CLNG" },
            { nameof(Single), "CSNG" },
            { nameof(Double), "CDBL" },
            { nameof(Decimal), "CDEC" },
            { nameof(DateTime), "CDATE" },
            { nameof(TimeOnly), "TIMEVALUE" },
        };

        // VBA functions that raise on a NULL in a numeric argument - a length, start, count or code - instead of
        // propagating it, with the positions that need guarding. Verified against ACE in
        // LibRed.Core.Tests.AceNullArgumentProbeTest; add an entry as others turn up.
        private static readonly Dictionary<string, int[]> _nullHostileArguments = new(StringComparer.OrdinalIgnoreCase)
        {
            { "MID", [1, 2] },
        };

        private readonly ITypeMappingSource _typeMappingSource;
        private readonly ISqlGenerationHelper _sqlGenerationHelper;
        private List<string> _nullNumerics = [];
        private Stack<Expression> parent = new();
        // Nested string concats an enclosing concat's NULL guard already covers, so they emit no guard of their own.
        private readonly HashSet<SqlExpression> _guardedConcats = new(ReferenceEqualityComparer.Instance);
        private CoreTypeMapping? _boolTypeMapping;
        private TableExpression? _queryTable;
        /// <summary>
        ///     This API supports the Entity Framework Core infrastructure and is not intended to be used
        ///     directly from your code. This API may change or be removed in future releases.
        /// </summary>
        public JetQuerySqlGenerator(
            QuerySqlGeneratorDependencies dependencies,
            ITypeMappingSource typeMappingSource)
            : base(dependencies)
        {
            _typeMappingSource = typeMappingSource;
            _sqlGenerationHelper = dependencies.SqlGenerationHelper;
            _boolTypeMapping = _typeMappingSource.FindMapping(typeof(bool));
        }

        protected override bool TryGenerateWithoutWrappingSelect(SelectExpression selectExpression)
        {
            parent.TryPeek(out var exp);
            if (exp is InExpression)
            {
                return false;
            }
            return base.TryGenerateWithoutWrappingSelect(selectExpression);
        }

        protected override Expression VisitSelect(SelectExpression selectExpression)
        {
            // Copy & pasted from `QuerySqlGenerator` to implement Jet's non-standard JOIN syntax and DUAL table
            // workaround.
            // Should be kept in sync with the base class.

            IDisposable? subQueryIndent = null;

            if (selectExpression.Alias != null)
            {
                Sql.AppendLine("(");
                subQueryIndent = Sql.Indent();
            }

            if (!TryGenerateWithoutWrappingSelect(selectExpression))
            {

                Sql.Append("SELECT ");

                if (selectExpression.IsDistinct)
                {
                    Sql.Append("DISTINCT ");
                }

                GenerateTop(selectExpression);

                if (selectExpression.Projection.Count > 0)
                {
                    GenerateList(selectExpression.Projection, e => Visit(e));
                }
                else
                {
                    if (selectExpression.Predicate == null)
                    {
                        Sql.Append("1");
                    }
                    else
                    {
                        //The WHERE clause can only refer to columns in the projection
                        List<ColumnExpression> cols = [];
                        if (selectExpression.Predicate is SqlBinaryExpression binaryExpression)
                        {
                            cols = ExtractColumnExpressions(binaryExpression);
                        }
                        else if (selectExpression.Predicate is SqlUnaryExpression unaryExpression)
                        {
                            cols = ExtractColumnExpressions(unaryExpression);
                        }

                        var collist = cols.Where(c =>
                            selectExpression.Tables.Select(d => d.Alias).Contains(c.TableAlias)).ToList();
                        parent.TryPeek(out var parentExpression);
                        if (selectExpression.Tables.Count > 1 && selectExpression.Tables.Any(c => c is InnerJoinExpression) && collist.Count > 0 && parentExpression is SqlUnaryExpression or SqlBinaryExpression)
                        {
                            Visit(collist[0]);
                        }
                        else
                        {
                            Sql.Append("1");
                        }
                    }
                }

                VisitJetTables(selectExpression.Tables, true, out var colexp);

                if (selectExpression.Predicate != null || colexp.Count > 0)
                {
                    Sql.AppendLine()
                        .Append("WHERE ");

                    if (selectExpression.Predicate != null)
                    {
                        if (colexp.Count > 0) Sql.Append("(");
                        parent.Push(selectExpression.Predicate);
                        Visit(selectExpression.Predicate);
                        parent.Pop();
                        if (colexp.Count > 0) Sql.Append(")");
                    }

                    if (selectExpression.Predicate != null && colexp.Count > 0)
                    {
                        Sql.Append(" AND (");
                    }

                    if (colexp.Count > 0)
                    {
                        int ct = 0;
                        foreach (var exp in colexp)
                        {
                            if (!string.IsNullOrEmpty(exp.TableAlias))
                            {
                                Sql.Append($"`{exp.TableAlias}`.");
                            }

                            Sql.Append($"`{exp.Name}` IS NOT NULL");
                            // Fix: check then append, don't mix increment into the block
                            if (ct < colexp.Count - 1)
                                Sql.Append(" AND ");
                            ct++;
                        }
                    }

                    if (selectExpression.Predicate != null && colexp.Count > 0)
                    {
                        Sql.Append(")");
                    }
                }

                if (selectExpression.GroupBy.Count > 0)
                {
                    Sql.AppendLine()
                        .Append("GROUP BY ");

                    GenerateList(selectExpression.GroupBy, e => Visit(e));
                }

                if (selectExpression.Having != null)
                {
                    Sql.AppendLine()
                        .Append("HAVING ");

                    Visit(selectExpression.Having);
                }

                GenerateOrderings(selectExpression);
                GenerateLimitOffset(selectExpression);

            }

            if (selectExpression.Alias != null)
            {
                subQueryIndent!.Dispose();

                Sql.AppendLine()
                    .Append(")")
                    .Append(AliasSeparator)
                    .Append(_sqlGenerationHelper.DelimitIdentifier(selectExpression.Alias));
            }

            return selectExpression;
        }

        private void VisitJetTables(IReadOnlyList<TableExpressionBase> tables, bool addFromSql, out List<ColumnExpression> colexp)
        {
            colexp = [];
            _queryTable ??= tables.OfType<TableExpression>().FirstOrDefault();
            if (tables.Count == 0)
            {
                GeneratePseudoFromClause();
                return;
            }

            if (addFromSql)
                Sql.AppendLine().Append("FROM ");

            if (tables.Any(t => t is CrossJoinExpression or CrossApplyExpression))
                VisitJetTablesGrouped(tables, colexp);
            else
                VisitJetTablesLinear(tables, colexp);
        }

        // No cross joins: existing linear parenthesization algorithm.
        private void VisitJetTablesLinear(IReadOnlyList<TableExpressionBase> tables, List<ColumnExpression> colexp)
        {
            const int maxTablesWithoutBrackets = 2;
            var nonCrossTableCount = tables.Count(t => t is not CrossJoinExpression and not CrossApplyExpression);
            Sql.Append(new string('(', Math.Max(0, nonCrossTableCount - maxTablesWithoutBrackets)));

            var nonCrossTablesSeen = 0;
            for (var index = 0; index < tables.Count; index++)
            {
                var tableExpression = tables[index];
                var isCrossExpression = tableExpression is CrossJoinExpression or CrossApplyExpression;

                if (tableExpression is CrossApplyExpression or OuterApplyExpression)
                    throw new UnreachableException();

                if (!isCrossExpression)
                    nonCrossTablesSeen++;

                if (index > 0)
                {
                    if (isCrossExpression)
                        Sql.Append(",");
                    else if (nonCrossTablesSeen > maxTablesWithoutBrackets)
                        Sql.Append(")");

                    Sql.AppendLine();
                }

                if (tableExpression is InnerJoinExpression innerJoin)
                {
                    var tempcolexp = innerJoin.JoinPredicate switch
                    {
                        SqlBinaryExpression bin => ExtractColumnExpressions(bin),
                        SqlUnaryExpression unary => ExtractColumnExpressions(unary),
                        // A bare boolean column used directly as the ON condition (e.g. `ON g.HasSoulPatch`,
                        // once `= True` has been simplified away). Without this case it falls through to an
                        // empty list, the tables[0] check fails, and the INNER JOIN is wrongly emitted as a
                        // LEFT JOIN with nothing hoisted to WHERE — turning an inner join into an outer one
                        // (extra unmatched rows). See GearsOfWar Join_predicate_value.
                        ColumnExpression col => [col],
                        _ => (List<ColumnExpression>)[]
                    };

                    if (tempcolexp.Any(col => col.TableAlias == tables[0].Alias))
                    {
                        Visit(tableExpression);
                    }
                    else
                    {
                        colexp.AddRange(tempcolexp);
                        Sql.Append("LEFT JOIN ");
                        Visit(innerJoin.Table);
                        Sql.Append(" ON ");
                        Visit(innerJoin.JoinPredicate);
                    }
                }
                else
                {
                    Visit(tableExpression);
                }
            }
        }

        // Cross joins present: group each primary table with its associated joins so that
        // each group is parenthesized independently before being comma-cross-joined.
        // Jet rejects mixing comma (cross-join) and explicit JOIN at the same paren level.
        private void VisitJetTablesGrouped(IReadOnlyList<TableExpressionBase> tables, List<ColumnExpression> colexp)
        {
            var groups = new List<(TableExpressionBase Primary, List<PredicateJoinExpressionBase> Joins, HashSet<string> OwnedAliases)>();

            foreach (var table in tables)
            {
                switch (table)
                {
                    case CrossApplyExpression or OuterApplyExpression:
                        throw new UnreachableException();
                    case CrossJoinExpression cj:
                        groups.Add((cj.Table, [], [cj.Table.Alias!]));
                        break;
                    case PredicateJoinExpressionBase join:
                        var predicateAliases = ExtractTableAliases(join.JoinPredicate);
                        var owner = groups.FirstOrDefault(g => g.OwnedAliases.Overlaps(predicateAliases));
                        if (owner.Primary != null)
                        {
                            owner.Joins.Add(join);
                            owner.OwnedAliases.Add(join.Table.Alias!);
                        }
                        else
                        {
                            var last = groups[^1];
                            last.Joins.Add(join);
                            last.OwnedAliases.Add(join.Table.Alias!);
                        }
                        break;
                    default:
                        groups.Add((table, [], [table.Alias!]));
                        break;
                }
            }

            for (var i = 0; i < groups.Count; i++)
            {
                if (i > 0)
                    Sql.Append(",").AppendLine();

                var (primary, joins, _) = groups[i];
                var groupTableCount = 1 + joins.Count;

                if (joins.Count > 0)
                    Sql.Append("(");

                Sql.Append(new string('(', Math.Max(0, groupTableCount - 2)));

                Visit(primary);

                var nonSeen = 1;
                foreach (var join in joins)
                {
                    nonSeen++;
                    if (nonSeen > 2)
                        Sql.Append(")");

                    Sql.AppendLine();
                    EmitJoinInGroup(join, primary, colexp);
                }

                if (joins.Count > 0)
                    Sql.Append(")");
            }
        }

        private void EmitJoinInGroup(PredicateJoinExpressionBase join, TableExpressionBase groupPrimary, List<ColumnExpression> colexp)
        {
            if (join is InnerJoinExpression innerJoin)
            {
                var tempcolexp = innerJoin.JoinPredicate switch
                {
                    SqlBinaryExpression bin => ExtractColumnExpressions(bin),
                    SqlUnaryExpression unary => ExtractColumnExpressions(unary),
                    // A bare boolean column used directly as the ON condition (e.g. `ON g.HasSoulPatch`,
                    // once `= True` is simplified away). Without this case it falls through to an empty
                    // list, the tables[0] check fails, and the INNER JOIN is wrongly emitted as a LEFT
                    // JOIN with nothing hoisted to WHERE — turning an inner join into an outer one.
                    ColumnExpression col => [col],
                    _ => (List<ColumnExpression>)[]
                };

                if (tempcolexp.Any(col => col.TableAlias == groupPrimary.Alias))
                    Visit(join);
                else
                {
                    colexp.AddRange(tempcolexp);
                    Sql.Append("LEFT JOIN ");
                    Visit(innerJoin.Table);
                    Sql.Append(" ON ");
                    Visit(innerJoin.JoinPredicate);
                }
            }
            else
            {
                Visit(join);
            }
        }

        private static HashSet<string> ExtractTableAliases(SqlExpression expression)
        {
            var result = new HashSet<string>();
            CollectTableAliases(expression, result);
            return result;
        }

        private static void CollectTableAliases(SqlExpression expression, HashSet<string> result)
        {
            switch (expression)
            {
                case ColumnExpression col:
                    result.Add(col.TableAlias);
                    break;
                case SqlBinaryExpression bin:
                    CollectTableAliases(bin.Left, result);
                    CollectTableAliases(bin.Right, result);
                    break;
                case SqlUnaryExpression unary:
                    CollectTableAliases(unary.Operand, result);
                    break;
            }
        }

        private static List<ColumnExpression> ExtractColumnExpressions(SqlBinaryExpression binaryexp)
        {
            List<ColumnExpression> result = [];
            switch (binaryexp.Left)
            {
                case SqlBinaryExpression left:
                    result.AddRange(ExtractColumnExpressions(left));
                    break;
                case ColumnExpression colLeft:
                    result.Add(colLeft);
                    break;
            }

            switch (binaryexp.Right)
            {
                case SqlBinaryExpression right:
                    result.AddRange(ExtractColumnExpressions(right));
                    break;
                case ColumnExpression colRight:
                    result.Add(colRight);
                    break;
            }

            return result;
        }
        private static List<ColumnExpression> ExtractColumnExpressions(SqlUnaryExpression unaryexp)
        {
            List<ColumnExpression> result = [];
            switch (unaryexp.Operand)
            {
                case SqlBinaryExpression left:
                    result.AddRange(ExtractColumnExpressions(left));
                    break;
                case ColumnExpression colLeft:
                    result.Add(colLeft);
                    break;
            }

            return result;
        }

        protected override Expression VisitProjection(ProjectionExpression projectionExpression)
        {
            if (projectionExpression.Expression is SqlConstantExpression { Value: null } constantExpression && (constantExpression.Type == typeof(int) || constantExpression.Type == typeof(double) || constantExpression.Type == typeof(float) || constantExpression.Type == typeof(decimal) || constantExpression.Type == typeof(short)))
            {
                _nullNumerics.Add(projectionExpression.Alias);
            }
            parent.Push(projectionExpression);
            var result = base.VisitProjection(projectionExpression);
            parent.Pop();
            return result;
        }

        protected override Expression VisitColumn(ColumnExpression columnExpression)
        {
            if (columnExpression.IsNullable && _nullNumerics.Contains(columnExpression.Name) && _convertMappings.TryGetValue(columnExpression.Type.Name, out var function))
            {

                bool useValCStrCol = false;//columnExpression.Type.Name is nameof(Decimal) or nameof(Int64);
                if (parent.TryPeek(out var exp) && exp is SqlBinaryExpression)
                {
                    Sql.Append("IIF(");
                    base.VisitColumn(columnExpression);
                    Sql.Append(" IS NULL, NULL, ");
                    if (useValCStrCol)
                    {
                        Sql.Append("Val(CStr(");
                        base.VisitColumn(columnExpression);
                        Sql.Append("))");
                    }
                    else
                    {
                        Sql.Append(function);
                        Sql.Append("(");
                        base.VisitColumn(columnExpression);
                        Sql.Append(")");
                    }
                    Sql.Append(")");
                    return columnExpression;
                }
            }
            return base.VisitColumn(columnExpression);
        }

        protected override Expression VisitJsonScalar(JsonScalarExpression jsonScalarExpression)
        {
            var path = jsonScalarExpression.Path;
            if (path.Count == 0)
            {
                Visit(jsonScalarExpression.Json);
                return jsonScalarExpression;
            }

            throw new UnreachableException();
        }

        private static bool IsNonComposedSetOperation(SelectExpression selectExpression)
            => selectExpression.Offset == null
                && selectExpression.Limit == null
                && selectExpression is { IsDistinct: false, Predicate: null, Having: null, Orderings.Count: 0, GroupBy.Count: 0, Tables: [SetOperationBase setOperation] }
                && selectExpression.Projection.Count == setOperation.Source1.Projection.Count
                && selectExpression.Projection.Select(
                        (pe, index) => pe.Expression is ColumnExpression column
                            && string.Equals(column.TableAlias, setOperation.Alias,
                                StringComparison.OrdinalIgnoreCase)
                            && string.Equals(
                                column.Name, setOperation.Source1.Projection[index]
                                    .Alias, StringComparison.OrdinalIgnoreCase))
                    .All(e => e);

        protected override void GeneratePseudoFromClause()
        {
            var dualTableName = string.IsNullOrEmpty(JetDualTable.Name) ? _queryTable?.Name : JetDualTable.Name;

            Sql.AppendLine()
                .Append("FROM " + "(SELECT COUNT(*) FROM `" + dualTableName + "`)");
        }

        private void GenerateList<T>(
            IReadOnlyList<T> items,
            Action<T> generationAction,
            Action<IRelationalCommandBuilder>? joinAction = null)
        {
            joinAction ??= (isb => isb.Append(", "));

            for (var i = 0; i < items.Count; i++)
            {
                if (i > 0)
                {
                    joinAction(Sql);
                }

                generationAction(items[i]);
            }
        }

        protected override Expression VisitOrdering(OrderingExpression orderingExpression)
        {
            // Jet uses the value -1 as True, so ordering by a boolean expression will first list the True values
            // before the False values, which is the opposite of what .NET and other DBMS do, which are using 1 as True.

            if (orderingExpression.Expression.TypeMapping is BoolTypeMapping
                && orderingExpression.Expression.TypeMapping.GetType() == _boolTypeMapping?.GetType())
            {
                orderingExpression = new OrderingExpression(
                    new SqlUnaryExpression(
                        ExpressionType.Not,
                        orderingExpression.Expression,
                        orderingExpression.Expression.Type,
                        orderingExpression.Expression.TypeMapping),
                    orderingExpression.IsAscending);
            }

            if (orderingExpression.Expression is SqlConstantExpression or SqlParameterExpression)
            {
                Sql.Append("1");
            }
            else
            {
                Visit(orderingExpression.Expression);
            }

            if (!orderingExpression.IsAscending)
            {
                Sql.Append(" DESC");
            }

            return orderingExpression;
        }

        protected override Expression VisitSqlParameter(SqlParameterExpression sqlParameterExpression)
        {
            // Matched on the EF Core base mapping, not on JetDateTimeTypeMapping/JetTimeOnlyTypeMapping: a derived
            // provider (LibRed) substitutes its own mapping off the same base, and it needs the same coercion. The
            // CLR-type test in front is what actually narrows this - the mapping test only rules out a DateTime
            // that some other mapping claimed.
            if (sqlParameterExpression.Type == typeof(DateTime) && sqlParameterExpression.TypeMapping is DateTimeTypeMapping or NullTypeMapping)
            {
                Sql.Append("CDATE(");
                base.VisitSqlParameter(sqlParameterExpression);
                Sql.Append(")");
                return sqlParameterExpression;
            }
            if (sqlParameterExpression.Type == typeof(TimeOnly) && sqlParameterExpression.TypeMapping is TimeOnlyTypeMapping)
            {
                Sql.Append("TIMEVALUE(");
                base.VisitSqlParameter(sqlParameterExpression);
                Sql.Append(")");
                return sqlParameterExpression;
            }


            //GroupBy_param_Select_Sum_Min_Key_Max_Avg
            //Subquery has parameter as a projection with alias
            //Parent query references that alias in the GroupBy and in the outer projection
            //Query returns a variant object of value NULL instead of the expected type (in this case integer)
            //Nullable object must have a value
            //Specifically converting the parameter to its type fixes the problem
            //This does do it for all cases which changes the SQL
            //Don't have the required info in this function to detect the specific prerequisites for this problem
            //TODO: Optimize elsewhere if possible - Expression Visitor?
            if (parent.TryPeek(out var parentexp))
            {
                if (parentexp is ProjectionExpression { Alias: not null })
                {
                    if (_convertMappings.TryGetValue(sqlParameterExpression.Type.Name, out var conv))
                    {
                        /*if (sqlParameterExpression.Type.Name is nameof(Decimal) or nameof(Int64))
                        {
                            Sql.Append("Val(CStr(");
                            base.VisitSqlParameter(sqlParameterExpression);
                            Sql.Append("))");
                        }
                        else*/
                        {
                            Sql.Append($"{conv}(");
                            base.VisitSqlParameter(sqlParameterExpression);
                            Sql.Append(")");
                        }
                        return sqlParameterExpression;
                    }
                }
            }
            return base.VisitSqlParameter(sqlParameterExpression);
        }

        protected override Expression VisitSqlBinary(SqlBinaryExpression sqlBinaryExpression)
        {
            Check.NotNull(sqlBinaryExpression, nameof(sqlBinaryExpression));

            if (sqlBinaryExpression.OperatorType == ExpressionType.Coalesce)
            {
                SqlConstantExpression nullcons = new(null, typeof(string), RelationalTypeMapping.NullMapping);
                SqlUnaryExpression isnullexp = new(ExpressionType.Equal, sqlBinaryExpression.Left, typeof(bool), null);
                List<CaseWhenClause> whenclause = [new CaseWhenClause(isnullexp, sqlBinaryExpression.Right)];
                CaseExpression caseexp = new(whenclause, sqlBinaryExpression.Left);
                Visit(caseexp);
                return sqlBinaryExpression;
            }
            // String concatenation propagates NULL for EF, but Access's '&' coerces a NULL operand to a
            // zero-length string instead (see GetOperator for why '+', which does propagate, is not usable).
            // Restore the propagation around the concat rather than in it, and only for operands that can
            // actually be NULL - a concat of non-nullable operands generates exactly as it did before.
            // A chain (a + b) + c is guarded once, at its top, on the columns of the whole chain: the nested
            // concat is NULL whenever one of its own columns is, so the outer '&' has to propagate that too.
            if (!_guardedConcats.Contains(sqlBinaryExpression)
                && ConcatNullChecks(sqlBinaryExpression, checks: [], concats: []) is ({ Count: > 0 } checks, var concats))
            {
                // Guard shape follows EF's own: IS NOT NULL checks ANDed together, concat in the THEN.
                Sql.Append("IIF(");

                for (var i = 0; i < checks.Count; i++)
                {
                    if (i > 0)
                    {
                        Sql.Append(" AND ");
                    }

                    Visit(checks[i]);
                    Sql.Append(" IS NOT NULL");
                }

                Sql.Append(", ");

                _guardedConcats.UnionWith(concats);
                parent.Push(sqlBinaryExpression);
                base.VisitSqlBinary(sqlBinaryExpression);
                parent.Pop();
                _guardedConcats.ExceptWith(concats);

                Sql.Append(", NULL)");
                return sqlBinaryExpression;
            }

            parent.Push(sqlBinaryExpression);
            var res = base.VisitSqlBinary(sqlBinaryExpression);
            parent.Pop();
            return res;
        }

        /// <summary>
        ///     Collects the NULL checks a string concatenation chain needs (none if it cannot be NULL, or is not a
        ///     concat), and the chain's concats, which the one guard covers. A bare nullable column needs a check; a
        ///     concat contributes its operands' checks. Anything else composed - a COALESCE, a CASE, a function, a
        ///     parameter - is left alone, because EF has already expressed whatever null handling it wants there.
        ///     Guarding those as well produced IIF(IIF(x IS NULL, '', x) IS NOT NULL, ...), a null check on an
        ///     expression that cannot be null, with the operand duplicated three times. Operands are frequently the
        ///     same expression (x + x), so each distinct one is checked once.
        /// </summary>
        private static (List<SqlExpression> Checks, List<SqlExpression> Concats) ConcatNullChecks(
            SqlExpression expression, List<SqlExpression> checks, List<SqlExpression> concats)
        {
            if (expression is ColumnExpression { IsNullable: true } && !checks.Contains(expression))
            {
                checks.Add(expression);
            }
            else if (expression is SqlBinaryExpression { OperatorType: ExpressionType.Add } concat && concat.Type == typeof(string))
            {
                concats.Add(concat);
                ConcatNullChecks(concat.Left, checks, concats);
                ConcatNullChecks(concat.Right, checks, concats);
            }

            return (checks, concats);
        }

        /// <summary>The nullable columns an expression reads, so constants and parameters contribute nothing.</summary>
        private static IEnumerable<ColumnExpression> NullableColumns(SqlExpression expression)
        {
            switch (expression)
            {
                case ColumnExpression { IsNullable: true } column:
                    yield return column;
                    break;

                case SqlUnaryExpression unary:
                    foreach (var column in NullableColumns(unary.Operand))
                    {
                        yield return column;
                    }

                    break;

                case SqlBinaryExpression binary:
                    foreach (var column in NullableColumns(binary.Left).Concat(NullableColumns(binary.Right)))
                    {
                        yield return column;
                    }

                    break;

                case SqlFunctionExpression { Arguments: { } functionArguments }:
                    foreach (var column in functionArguments.SelectMany(NullableColumns))
                    {
                        yield return column;
                    }

                    break;
            }
        }

        protected override void GenerateIn(InExpression inExpression, bool negated)
        {
            ///TODO: recheck how this works in net 8
            /*var valuesConstant = (SqlConstantExpression?)inExpression.Values;
            if (valuesConstant != null)
            {
                var isdt = (IEnumerable<object>)valuesConstant?.Value!;
                var enumerable = isdt.ToList();
                if (enumerable.Any())
                {
                    var dtf = enumerable.FirstOrDefault();
                    //Need to use a specific Jet DateTime format - when used in an IN section the mapping isn't automatic so set it up explicitly
                    if (dtf is DateTime)
                    {
                        var newexp = new InExpression(inExpression.Item,
                            valuesConstant!.ApplyTypeMapping(new JetDateTimeTypeMapping("datetime", _options)),
                            new JetDateTimeTypeMapping("datetime", _options));
                        base.GenerateIn(newexp, negated);
                    }
                }
            }*/
            parent.Push(inExpression);
            base.GenerateIn(inExpression, negated);
            parent.Pop();
        }

        protected override Expression VisitSqlConstant(SqlConstantExpression sqlConstantExpression)
        {
            if (sqlConstantExpression.TypeMapping == RelationalTypeMapping.NullMapping && sqlConstantExpression.Value is DateTime)
            {
                sqlConstantExpression = (SqlConstantExpression)sqlConstantExpression.ApplyTypeMapping(
                    (RelationalTypeMapping?)_typeMappingSource.FindMapping(typeof(DateTime)));
            }

            parent.TryPeek(out var exp);
            if (sqlConstantExpression.Value is null && exp is ProjectionExpression && (sqlConstantExpression.Type.IsNumeric() || sqlConstantExpression.Type.IsEnum || sqlConstantExpression.Type == typeof(bool)))
            {
                Sql.Append("CVar(");
                Sql.Append(sqlConstantExpression.TypeMapping!.GenerateSqlLiteral(sqlConstantExpression.Value));
                Sql.Append(")");
                return sqlConstantExpression;
            }

            if (sqlConstantExpression.TypeMapping is BoolTypeMapping
                && sqlConstantExpression.TypeMapping.GetType() != _boolTypeMapping?.GetType())
            {
                Sql.Append((bool)sqlConstantExpression.Value! ? "TRUE" : "FALSE");
                return sqlConstantExpression;
            }
            return base.VisitSqlConstant(sqlConstantExpression);
        }

        protected override Expression VisitSqlUnary(SqlUnaryExpression sqlUnaryExpression)
        {
            switch (sqlUnaryExpression.OperatorType)
            {
                case ExpressionType.Convert:
                    return VisitJetConvertExpression(sqlUnaryExpression);
                case ExpressionType.Not when sqlUnaryExpression.Type != typeof(bool):
                    {
                        Sql.Append(" (BNOT");

                        var requiresBrackets = RequiresParentheses(sqlUnaryExpression, sqlUnaryExpression.Operand);
                        if (requiresBrackets)
                        {
                            Sql.Append("(");
                        }

                        Visit(sqlUnaryExpression.Operand);
                        if (requiresBrackets)
                        {
                            Sql.Append(")");
                        }

                        Sql.Append(")");

                        return sqlUnaryExpression;
                    }
                default:
                    return base.VisitSqlUnary(sqlUnaryExpression);
            }
        }


        private SqlUnaryExpression VisitJetConvertExpression(SqlUnaryExpression convertExpression)
        {
            var typeMapping = convertExpression.TypeMapping ?? throw new InvalidOperationException(
                RelationalStrings.UnsupportedType(convertExpression.Type.ShortDisplayName()));

            // We are explicitly converting to the target type (convertExpression.Type) and not the CLR type of the
            // associated type mapping. This allows for conversions on the database side (e.g. CDBL()) but handling
            // of the returned value using a different (unaligned) type mapping (e.g. date/time related ones).
            if (_convertMappings.TryGetValue(convertExpression.Type.Name, out var function))
            {
                SqlExpression checksqlexp = convertExpression.Operand;
                SqlExpression? notnullsqlexp = null;

                bool useValCStr = false;//convertExpression.Type.Name is nameof(Decimal) or nameof(Int64);

                /*SqlFunctionExpression WrapConvert(SqlExpression inner) =>
                    useValCStr
                        ? new SqlFunctionExpression("Val",
                            [new SqlFunctionExpression("CStr", [inner], false, [false], typeof(string), null)],
                            false, [false], typeMapping.ClrType, null)
                        : new SqlFunctionExpression(function, [inner], false, [false], typeMapping.ClrType, null);*/

                SqlFunctionExpression WrapConvert(SqlExpression inner) =>
                    useValCStr
                        ? new SqlFunctionExpression("CVar", [inner],
                            false, [false], typeMapping.ClrType, null)
                        : new SqlFunctionExpression(function, [inner], false, [false], typeMapping.ClrType, null);

                if (convertExpression.TypeMapping is ByteArrayTypeMapping)
                {
                    notnullsqlexp = checksqlexp;
                }
                else
                {
                    // A bool operand arrives already flipped to 0/1 by JetSqlExpressionFactory.Convert, so
                    // CBYTE/CINT/CLNG receive .NET's values rather than VARIANT_BOOL's 0/-1.
                    notnullsqlexp = WrapConvert(convertExpression.Operand);
                }

                SqlConstantExpression nullcons = new(null, typeof(string), RelationalTypeMapping.NullMapping);
                SqlUnaryExpression isnullexp = new(ExpressionType.Equal, checksqlexp, typeof(bool), null);
                List<CaseWhenClause> whenclause =
                [
                    new CaseWhenClause(isnullexp, nullcons)
                ];
                CaseExpression caseexp = new(whenclause, notnullsqlexp);

                switch (checksqlexp)
                {
                    case ColumnExpression { IsNullable: true }:
                        Visit(caseexp);
                        break;
                    case ColumnExpression:
                        Visit(notnullsqlexp);
                        break;
                    case SqlFunctionExpression { IsNullable: true, ArgumentsPropagateNullability: not null } functionExpression
                        when functionExpression.ArgumentsPropagateNullability.Any(d => d):
                        Visit(caseexp);
                        break;
                    case SqlFunctionExpression:
                        Visit(notnullsqlexp);
                        break;
                    case SqlBinaryExpression binaryExpression:
                        {
                            static bool IsNullable(SqlExpression? e) =>
                                e is ColumnExpression { IsNullable: true }
                                or SqlFunctionExpression { IsNullable: true };

                            if (IsNullable(binaryExpression.Left) || IsNullable(binaryExpression.Right))
                                Visit(caseexp);
                            else
                                Visit(notnullsqlexp);

                            break;
                        }
                    case SqlUnaryExpression:
                    case SqlConstantExpression { Value: not null }:
                        Visit(notnullsqlexp);
                        break;
                    default:
                        Visit(caseexp);
                        break;
                }

                return convertExpression;
            }

            if (typeMapping.ClrType.Name == nameof(String))
            {
                Sql.Append("(");
                Visit(convertExpression.Operand);
                Sql.Append(@" & '')");
                return convertExpression;
            }

            // .NET converts a char to a number by its code point, so (uint)'1' is 49. Passing the operand
            // through leaves a one-character string, which Jet then coerces by parsing it: 1, not 49.
            if (typeMapping.ClrType.IsInteger() && typeMapping.ClrType != typeof(char) && convertExpression.Operand.Type == typeof(char))
            {
                // Widen ASCW's signed Int16 before masking: ACE otherwise sign-extends a 16-bit left operand.
                Sql.Append("(CLNG(ASCW(");
                Visit(convertExpression.Operand);
                Sql.Append(")) BAND 65535)");
                return convertExpression;
            }

            //Just pass the operand in the default case
            //If we have a type mapping on the operand, then it seems to work fine
            //Jet appears to be fairly flexible when types aren't specifically mentioned
            //Keep an eye on this for any further problems - doesn't show anything in the tests right now
            Visit(convertExpression.Operand);
            return convertExpression;
        }

        protected override string GetOperator(SqlBinaryExpression binaryExpression)
            => binaryExpression.OperatorType switch
            {
                ExpressionType.Add when binaryExpression.Type == typeof(string) => " & ",
                ExpressionType.And => " BAND ",
                ExpressionType.Modulo => " MOD ",
                ExpressionType.Or => " BOR ",
                ExpressionType.Not => " BNOT ",
                ExpressionType.ExclusiveOr => " BXOR ",
                ExpressionType.Divide when binaryExpression.Type == typeof(int) => " \\ ",
                _ => base.GetOperator(binaryExpression),
            };

        protected override Expression VisitCrossJoin(CrossJoinExpression crossJoinExpression)
        {
            Visit(crossJoinExpression.Table);
            return crossJoinExpression;
        }

        protected override Expression VisitLeftJoin(LeftJoinExpression leftJoinExpression)
        {
            var equalityColumns = new HashSet<ColumnExpression>();
            CollectEqualityColumns(leftJoinExpression.JoinPredicate, equalityColumns);

            var predicate = RemoveRedundantNullChecks(leftJoinExpression.JoinPredicate, equalityColumns);
            return base.VisitLeftJoin(predicate == leftJoinExpression.JoinPredicate
                ? leftJoinExpression
                : leftJoinExpression.Update(leftJoinExpression.Table, predicate!));

            static SqlExpression? RemoveRedundantNullChecks(
                SqlExpression expression,
                HashSet<ColumnExpression> equalityColumns)
            {
                if (expression is SqlBinaryExpression { OperatorType: ExpressionType.AndAlso } andAlso)
                {
                    var left = RemoveRedundantNullChecks(andAlso.Left, equalityColumns);
                    var right = RemoveRedundantNullChecks(andAlso.Right, equalityColumns);
                    return left is null ? right : right is null ? left : andAlso.Update(left, right);
                }

                return expression is SqlUnaryExpression
                {
                    OperatorType: ExpressionType.NotEqual,
                    Operand: ColumnExpression column
                } && equalityColumns.Contains(column)
                    ? null
                    : expression;
            }

            static void CollectEqualityColumns(SqlExpression expression, HashSet<ColumnExpression> result)
            {
                if (expression is SqlBinaryExpression { OperatorType: ExpressionType.AndAlso } andAlso)
                {
                    CollectEqualityColumns(andAlso.Left, result);
                    CollectEqualityColumns(andAlso.Right, result);
                }
                else if (expression is SqlBinaryExpression
                {
                    OperatorType: ExpressionType.Equal,
                    Left: ColumnExpression left,
                    Right: ColumnExpression right
                })
                {
                    result.Add(left);
                    result.Add(right);
                }
            }
        }

        private RowValueExpression VisitRowValuePrivate(RowValueExpression rowValueExpression, IReadOnlyList<string> columnNames)
        {
            var values = rowValueExpression.Values;
            var count = values.Count;
            for (var i = 0; i < count; i++)
            {
                if (i > 0)
                {
                    Sql.Append(", ");
                }

                Visit(values[i]);
                Sql.Append(" AS ");
                Sql.Append(_sqlGenerationHelper.DelimitIdentifier(columnNames[i]));
            }

            return rowValueExpression;
        }

        /// <summary>
        ///     This is an internal API that supports the Entity Framework Core infrastructure and not subject to
        ///     the same compatibility standards as public APIs. It may be changed or removed without notice in
        ///     any release. You should only use it directly in your code with extreme caution and knowing that
        ///     doing so can result in application failures when updating to a new Entity Framework Core release.
        /// </summary>
        protected override Expression VisitValues(ValuesExpression valuesExpression)
        {
            base.VisitValues(valuesExpression);

            return valuesExpression;
        }

        /// <summary>
        ///     This is an internal API that supports the Entity Framework Core infrastructure and not subject to
        ///     the same compatibility standards as public APIs. It may be changed or removed without notice in
        ///     any release. You should only use it directly in your code with extreme caution and knowing that
        ///     doing so can result in application failures when updating to a new Entity Framework Core release.
        /// </summary>
        protected override void GenerateValues(ValuesExpression valuesExpression)
        {
            if (valuesExpression.RowValues is null || valuesExpression.RowValues.Count == 0)
            {
                throw new InvalidOperationException(RelationalStrings.EmptyCollectionNotSupportedAsInlineQueryRoot);
            }

            var rowValues = valuesExpression.RowValues;

            for (var i = 0; i < rowValues.Count; i++)
            {
                Sql.Append("SELECT ");

                VisitRowValuePrivate(valuesExpression.RowValues[i], valuesExpression.ColumnNames);
                GeneratePseudoFromClause();
                var alias = valuesExpression.Alias;
                Sql.Append(" AS ");
                Sql.Append(_sqlGenerationHelper.DelimitIdentifier(alias + "_" + i));
                if (i != rowValues.Count - 1)
                {
                    Sql.AppendLine();
                    Sql.AppendLine("UNION");
                }
            }
        }


        /// <summary>Generates the TOP part of the SELECT statement,</summary>
        /// <param name="selectExpression"> The select expression. </param>
        protected override void GenerateTop(SelectExpression selectExpression)
        {
            Check.NotNull(selectExpression, nameof(selectExpression));

            if (selectExpression.Offset != null)
            {
                throw new InvalidOperationException(
                    "Jet does not support skipping rows. Switch to client evaluation explicitly by inserting a call to either AsEnumerable(), AsAsyncEnumerable(), ToList(), or ToListAsync() if needed.");
            }

            if (selectExpression.Limit != null)
            {
                Sql.Append("TOP ");
                parent.Push(selectExpression);
                Visit(selectExpression.Limit);
                Sql.Append(" ");
                parent.Pop();
            }
        }

        /// <summary>
        ///     This API supports the Entity Framework Core infrastructure and is not intended to be used
        ///     directly from your code. This API may change or be removed in future releases.
        /// </summary>
        protected override void GenerateLimitOffset(SelectExpression selectExpression)
        {
            // This has already been applied by GenerateTop().
        }

        /// <summary>
        ///     This API supports the Entity Framework Core infrastructure and is not intended to be used
        ///     directly from your code. This API may change or be removed in future releases.
        /// </summary>
        protected override Expression VisitSqlFunction(SqlFunctionExpression sqlFunctionExpression)
        {
            if (sqlFunctionExpression.Name.StartsWith("@@", StringComparison.Ordinal))
            {
                Sql.Append(sqlFunctionExpression.Name);
                return sqlFunctionExpression;
            }

            // Jet/ACE has no NULLIF - "Undefined function 'NULLIF' in expression" (verified against ACE). EF
            // produces it in SqlExpressionFactory.Case, which collapses `a == b ? null : a` into
            // Function("NULLIF", [a, b]), so there is no translator to override upstream: by the time the tree
            // reaches a provider it is already a function call.
            //
            // The SQL standard defines NULLIF(a, b) as shorthand for CASE WHEN a = b THEN NULL ELSE a END, so
            // rebuild exactly that and let VisitCase render it - which for Jet means IIF(a = b, NULL, a).
            // Emitting the CASE rather than the text reuses the existing operator and NULL-literal rendering,
            // and mirrors how binary Coalesce is handled above.
            //
            // 'a' is written twice, which the standard's own definition also implies; Jet has no way to say it
            // once.
            if (sqlFunctionExpression.Name.Equals("NULLIF", StringComparison.OrdinalIgnoreCase)
                && sqlFunctionExpression.Arguments is [var nullIfLeft, var nullIfRight])
            {
                var equal = new SqlBinaryExpression(
                    ExpressionType.Equal, nullIfLeft, nullIfRight, typeof(bool), null);
                var nullResult = new SqlConstantExpression(
                    null, sqlFunctionExpression.Type, sqlFunctionExpression.TypeMapping);

                Visit(new CaseExpression([new CaseWhenClause(equal, nullResult)], nullIfLeft));
                return sqlFunctionExpression;
            }

            // The guard has to be applied here rather than in the query tree: EF removes a CASE that merely
            // replicates SQL's native null propagation (dotnet/efcore#34127), which is what this looks like to
            // every dialect where these functions do propagate. IIF short-circuits, so the call is not evaluated.
            if (_nullHostileArguments.TryGetValue(sqlFunctionExpression.Name, out var guardedPositions)
                && sqlFunctionExpression.Arguments is { Count: > 0 } arguments)
            {
                // Nullability coming from the value argument itself needs no guard: ACE returns NULL for the
                // whole call when the value is NULL, before it coerces the numeric arguments. Only a NULL
                // arriving from somewhere else - MID(note, 1, LEN(otherTable.Name)) - reaches the coercion.
                var valueColumns = NullableColumns(arguments[0]).ToHashSet();

                var nullable = guardedPositions
                    .Where(position => position < arguments.Count)
                    .Where(position => NullableColumns(arguments[position]).Any(column => !valueColumns.Contains(column)))
                    .Select(position => arguments[position])
                    .ToList();

                if (nullable.Count > 0)
                {
                    Sql.Append("IIF(");
                    for (var i = 0; i < nullable.Count; i++)
                    {
                        if (i > 0)
                        {
                            Sql.Append(" OR ");
                        }

                        Visit(nullable[i]);
                        Sql.Append(" IS NULL");
                    }

                    Sql.Append(", NULL, ");
                    base.VisitSqlFunction(sqlFunctionExpression);
                    Sql.Append(")");
                    return sqlFunctionExpression;
                }
            }

            if (sqlFunctionExpression.Name.Equals("POW", StringComparison.OrdinalIgnoreCase) && sqlFunctionExpression.Arguments != null)
            {
                Visit(sqlFunctionExpression.Arguments[0]);
                Sql.Append("^");
                Visit(sqlFunctionExpression.Arguments[1]);
                return sqlFunctionExpression;
            }

            if (sqlFunctionExpression.Name.Equals("COALESCE", StringComparison.OrdinalIgnoreCase) && sqlFunctionExpression.Arguments is
                {
                    Count: > 1
                })
            {
                int start = sqlFunctionExpression.Arguments.Count - 1;
                CaseExpression? lastcaseexp = null;
                for (int A = start; A >= 1; A--)
                {
                    SqlUnaryExpression isnullexp = new(ExpressionType.Equal, sqlFunctionExpression.Arguments[A - 1], typeof(bool), null);
                    List<CaseWhenClause> whenclause =
                        [new CaseWhenClause(isnullexp, lastcaseexp ?? sqlFunctionExpression.Arguments[A])];
                    lastcaseexp = new CaseExpression(whenclause, sqlFunctionExpression.Arguments[A - 1]);
                }

                Visit(lastcaseexp);
                return sqlFunctionExpression;
            }

            if (sqlFunctionExpression.Name.Equals("REPLACE", StringComparison.OrdinalIgnoreCase) &&
                sqlFunctionExpression.Arguments is { Count: 3 })
            {
                // Access VBA's Replace() throws "Type mismatch" when ANY argument is NULL rather than
                // propagating NULL as relational semantics require. Access IIF is also non-short-circuit
                // (evaluates both branches), so a simple IIF wrapper doesn't prevent the crash.
                // Solution: outer IIF returns NULL when any nullable arg IS NULL, while inner IIFs
                // substitute safe non-NULL placeholders so REPLACE never actually receives NULL.
                static SqlExpression? GetNullableTarget(SqlExpression arg) => arg switch
                {
                    ColumnExpression { IsNullable: true } col => col,
                    SqlUnaryExpression { OperatorType: ExpressionType.Convert, Operand: ColumnExpression { IsNullable: true } inner } => inner,
                    SqlUnaryExpression { OperatorType: ExpressionType.Convert, Operand: SqlFunctionExpression { IsNullable: true } inner } => inner,
                    _ => null
                };

                var arg0Check = GetNullableTarget(sqlFunctionExpression.Arguments[0]);
                var arg1Check = GetNullableTarget(sqlFunctionExpression.Arguments[1]);
                var arg2Check = GetNullableTarget(sqlFunctionExpression.Arguments[2]);

                if (arg0Check != null || arg1Check != null || arg2Check != null)
                {
                    Sql.Append("IIF(");
                    var nullChecks = new SqlExpression?[] { arg0Check, arg1Check, arg2Check }
                        .Where(c => c != null).ToList();
                    for (int i = 0; i < nullChecks.Count; i++)
                    {
                        if (i > 0) Sql.Append(" OR ");
                        Visit(nullChecks[i]!);
                        Sql.Append(" IS NULL");
                    }
                    Sql.Append(", NULL, REPLACE(");

                    // Arg 0 (expression): '' prevents Type mismatch if NULL slips past outer IIF
                    if (arg0Check != null)
                    {
                        Sql.Append("IIF("); Visit(arg0Check); Sql.Append(" IS NULL, '', ");
                        Visit(sqlFunctionExpression.Arguments[0]); Sql.Append(")");
                    }
                    else Visit(sqlFunctionExpression.Arguments[0]);

                    Sql.Append(", ");

                    // Arg 1 (find): CHR(1) is a safe non-empty placeholder unlikely to appear in data
                    if (arg1Check != null)
                    {
                        Sql.Append("IIF("); Visit(arg1Check); Sql.Append(" IS NULL, CHR(1), ");
                        Visit(sqlFunctionExpression.Arguments[1]); Sql.Append(")");
                    }
                    else Visit(sqlFunctionExpression.Arguments[1]);

                    Sql.Append(", ");

                    // Arg 2 (replacewith): CHR(1) placeholder; result is discarded by outer IIF anyway
                    if (arg2Check != null)
                    {
                        Sql.Append("IIF("); Visit(arg2Check); Sql.Append(" IS NULL, CHR(1), ");
                        Visit(sqlFunctionExpression.Arguments[2]); Sql.Append(")");
                    }
                    else Visit(sqlFunctionExpression.Arguments[2]);

                    Sql.Append("))");
                    return sqlFunctionExpression;
                }
            }

            if (sqlFunctionExpression.Name.Equals("MID", StringComparison.OrdinalIgnoreCase) &&
                sqlFunctionExpression.Arguments is { Count: > 2 })
            {
                if (sqlFunctionExpression.Arguments[2] is ColumnExpression { IsNullable: true })
                {
                    Sql.Append("IIF(");
                    Visit(sqlFunctionExpression.Arguments[2]);
                    Sql.Append(" IS NULL, NULL, ");
                    base.VisitSqlFunction(sqlFunctionExpression);
                    Sql.Append(")");
                    return sqlFunctionExpression;
                }
                if (sqlFunctionExpression.Arguments[2] is SqlUnaryExpression { OperatorType: ExpressionType.Convert, Operand: ColumnExpression { IsNullable: true } or SqlFunctionExpression { IsNullable: true } } unaryExpression)
                {
                    Sql.Append("IIF(");
                    Visit(unaryExpression.Operand);
                    Sql.Append(" IS NULL, NULL, ");
                    base.VisitSqlFunction(sqlFunctionExpression);
                    Sql.Append(")");
                    return sqlFunctionExpression;
                }
            }
            parent.Push(sqlFunctionExpression);
            var result = base.VisitSqlFunction(sqlFunctionExpression);
            parent.Pop();
            return result;
        }

        protected override Expression VisitCase(CaseExpression caseExpression)
        {
            using (Sql.Indent())
            {
                parent.Push(caseExpression);
                foreach (var whenClause in caseExpression.WhenClauses)
                {
                    Sql.Append("IIF(");

                    if (caseExpression.Operand != null)
                    {
                        Visit(caseExpression.Operand);
                        Sql.Append(" = ");
                    }

                    Visit(whenClause.Test);

                    Sql.Append(", ");

                    Visit(whenClause.Result);

                    Sql.Append(", ");
                }

                if (caseExpression.ElseResult != null)
                {
                    Visit(caseExpression.ElseResult);
                }
                else
                {
                    Sql.Append("NULL");
                }

                Sql.Append(new string(')', caseExpression.WhenClauses.Count));
                parent.Pop();
            }

            return caseExpression;
        }

        protected override Expression VisitRowNumber(RowNumberExpression rowNumberExpression)
            => throw new UnreachableException();

        /// <summary>
        ///     This is an internal API that supports the Entity Framework Core infrastructure and not subject to
        ///     the same compatibility standards as public APIs. It may be changed or removed without notice in
        ///     any release. You should only use it directly in your code with extreme caution and knowing that
        ///     doing so can result in application failures when updating to a new Entity Framework Core release.
        /// </summary>
        protected override Expression VisitDelete(DeleteExpression deleteExpression)
        {
            var selectExpression = deleteExpression.SelectExpression;

            if (selectExpression.Offset == null
                && selectExpression.Having == null
                && selectExpression.Orderings.Count == 0
                && selectExpression.GroupBy.Count == 0
                && selectExpression.Projection.Count == 0)
            {
                Sql.Append("DELETE ");

                if (selectExpression.Tables.Count > 1)
                {
                    Sql.Append($"{Dependencies.SqlGenerationHelper.DelimitIdentifier(deleteExpression.Table.Alias)}.*");
                    Sql.AppendLine();
                }

                Sql.Append("FROM ");
                VisitJetTables(selectExpression.Tables, false, out _);

                if (selectExpression.Predicate != null)
                {
                    Sql.AppendLine().Append("WHERE ");

                    Visit(selectExpression.Predicate);
                }

                GenerateLimitOffset(selectExpression);

                return deleteExpression;
            }

            throw new InvalidOperationException(
                RelationalStrings.ExecuteOperationWithUnsupportedOperatorInSqlGeneration(nameof(EntityFrameworkQueryableExtensions.ExecuteDelete)));
        }

        /// <summary>
        ///     This is an internal API that supports the Entity Framework Core infrastructure and not subject to
        ///     the same compatibility standards as public APIs. It may be changed or removed without notice in
        ///     any release. You should only use it directly in your code with extreme caution and knowing that
        ///     doing so can result in application failures when updating to a new Entity Framework Core release.
        /// </summary>
        protected override Expression VisitUpdate(UpdateExpression updateExpression)
        {
            var selectExpression = updateExpression.SelectExpression;

            if (selectExpression.Offset == null
                && selectExpression.Having == null
                && selectExpression.Orderings.Count == 0
                && selectExpression.GroupBy.Count == 0
                && selectExpression.Projection.Count == 0
                && selectExpression.Limit == null)
            {
                Sql.Append("UPDATE ");

                VisitJetTables(selectExpression.Tables, false, out _);

                Sql.AppendLine().Append("SET ");
                Visit(updateExpression.ColumnValueSetters[0].Column);
                Sql.Append(" = ");
                Visit(updateExpression.ColumnValueSetters[0].Value);

                using (Sql.Indent())
                {
                    foreach (var columnValueSetter in updateExpression.ColumnValueSetters.Skip(1))
                    {
                        Sql.AppendLine(",");
                        Visit(columnValueSetter.Column);
                        Sql.Append(" = ");
                        Visit(columnValueSetter.Value);
                    }
                }

                if (selectExpression.Predicate != null)
                {
                    Sql.AppendLine().Append("WHERE ");
                    Visit(selectExpression.Predicate);
                }

                return updateExpression;
            }

            throw new InvalidOperationException(
                RelationalStrings.ExecuteOperationWithUnsupportedOperatorInSqlGeneration(nameof(EntityFrameworkQueryableExtensions.ExecuteUpdate)));
        }

        /// <inheritdoc />
        protected override void CheckComposableSqlTrimmed(ReadOnlySpan<char> sql)
        {
            base.CheckComposableSqlTrimmed(sql);

            if (sql.StartsWith("WITH", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(RelationalStrings.FromSqlNonComposable);
            }
        }
    }
}
