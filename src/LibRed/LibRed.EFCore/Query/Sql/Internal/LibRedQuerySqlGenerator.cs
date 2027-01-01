using EntityFrameworkCore.Jet.Query.Sql.Internal;
using EntityFrameworkCore.Jet.Utilities;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

namespace EntityFrameworkCore.LibRed.Query.Sql.Internal
{
    /// <summary>
    ///     This API supports the Entity Framework Core infrastructure and is not intended to be used
    ///     directly from your code. This API may change or be removed in future releases.
    /// </summary>
    public class LibRedQuerySqlGenerator : QuerySqlGenerator, IJetExpressionVisitor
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

        private readonly ITypeMappingSource _typeMappingSource;
        private readonly ISqlGenerationHelper _sqlGenerationHelper;
        // Nested string concats an enclosing concat's NULL guard already covers, so they emit no guard of their own.
        private readonly HashSet<SqlExpression> _guardedConcats = new(ReferenceEqualityComparer.Instance);
        private CoreTypeMapping? _boolTypeMapping;
        /// <summary>
        ///     This API supports the Entity Framework Core infrastructure and is not intended to be used
        ///     directly from your code. This API may change or be removed in future releases.
        /// </summary>
        public LibRedQuerySqlGenerator(
            QuerySqlGeneratorDependencies dependencies,
            ITypeMappingSource typeMappingSource)
            : base(dependencies)
        {
            _typeMappingSource = typeMappingSource;
            _sqlGenerationHelper = dependencies.SqlGenerationHelper;
            _boolTypeMapping = _typeMappingSource.FindMapping(typeof(bool));
        }

        protected override bool TryGenerateWithoutWrappingSelect(SelectExpression selectExpression)
            => selectExpression.Tables is not [ValuesExpression]
               && base.TryGenerateWithoutWrappingSelect(selectExpression);

        /// <summary>
        ///     A VALUES table as the standard writes it, its columns named by a column list after the alias:
        ///     <c>(VALUES (0, CLNG(1)), (1, 2)) AS `v`(`_ord`, `Value`)</c>. EF's base names them on a leading SELECT
        ///     instead, with the other rows after <c>UNION ALL VALUES</c>, for databases that have no column list;
        ///     LibRed's engine has one.
        /// </summary>
        protected override Expression VisitValues(ValuesExpression valuesExpression)
        {
            base.VisitValues(valuesExpression);

            Sql.Append("(");
            GenerateList(valuesExpression.ColumnNames, name => Sql.Append(_sqlGenerationHelper.DelimitIdentifier(name)));
            Sql.Append(")");

            return valuesExpression;
        }

        /// <inheritdoc cref="VisitValues" />
        protected override void GenerateValues(ValuesExpression valuesExpression)
        {
            if (valuesExpression.RowValues is not { Count: > 0 } rowValues)
            {
                throw new InvalidOperationException(RelationalStrings.EmptyCollectionNotSupportedAsInlineQueryRoot);
            }

            Sql.Append("VALUES ");
            GenerateList(rowValues, row => Visit(row));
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

        protected override Expression VisitJsonScalar(JsonScalarExpression jsonScalarExpression)
        {
            var path = jsonScalarExpression.Path;
            if (path.Count == 0)
            {
                Visit(jsonScalarExpression.Json);
                return jsonScalarExpression;
            }

            throw new NotSupportedException(
                "JSON path queries are not supported; only the root JSON column can be selected.");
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

        protected override Expression VisitSqlBinary(SqlBinaryExpression sqlBinaryExpression)
        {
            Check.NotNull(sqlBinaryExpression, nameof(sqlBinaryExpression));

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
                base.VisitSqlBinary(sqlBinaryExpression);
                _guardedConcats.ExceptWith(concats);

                Sql.Append(", NULL)");
                return sqlBinaryExpression;
            }

            var res = base.VisitSqlBinary(sqlBinaryExpression);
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

        protected override Expression VisitSqlConstant(SqlConstantExpression sqlConstantExpression)
        {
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
                SqlExpression? convertedExpression = null;

                SqlFunctionExpression WrapConvert(SqlExpression inner) =>
                    new SqlFunctionExpression(function, [inner], false, [false], typeMapping.ClrType, null);

                if (convertExpression.TypeMapping is ByteArrayTypeMapping)
                {
                    convertedExpression = convertExpression.Operand;
                }
                else
                {
                    // A bool operand arrives already flipped to 0/1 by JetSqlExpressionFactory.Convert, so
                    // CBYTE/CINT/CLNG receive .NET's values rather than VARIANT_BOOL's 0/-1.
                    convertedExpression = WrapConvert(convertExpression.Operand);
                }

                Visit(convertedExpression);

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

        /// <summary>Generates the TOP part of the SELECT statement.</summary>
        /// <param name="selectExpression"> The select expression. </param>
        protected override void GenerateTop(SelectExpression selectExpression)
        {
            Check.NotNull(selectExpression, nameof(selectExpression));

            if (selectExpression is { Limit: not null, Offset: null })
            {
                Sql.Append("TOP ");
                Visit(selectExpression.Limit);
                Sql.Append(" ");
            }
        }

        /// <summary>
        ///     This API supports the Entity Framework Core infrastructure and is not intended to be used
        ///     directly from your code. This API may change or be removed in future releases.
        /// </summary>
        protected override void GenerateLimitOffset(SelectExpression selectExpression)
        {
            if (selectExpression.Offset != null)
            {
                Sql.AppendLine()
                    .Append("OFFSET ");

                Visit(selectExpression.Offset);

                Sql.Append(" ROWS");

                if (selectExpression.Limit != null)
                {
                    Sql.Append(" FETCH NEXT ");

                    Visit(selectExpression.Limit);

                    Sql.Append(" ROWS ONLY");
                }
            }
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

            if (sqlFunctionExpression.Name.Equals("POW", StringComparison.OrdinalIgnoreCase) && sqlFunctionExpression.Arguments != null)
            {
                Visit(sqlFunctionExpression.Arguments[0]);
                Sql.Append("^");
                Visit(sqlFunctionExpression.Arguments[1]);
                return sqlFunctionExpression;
            }

            var result = base.VisitSqlFunction(sqlFunctionExpression);
            return result;
        }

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
                GenerateList(selectExpression.Tables, e => Visit(e), sql => sql.AppendLine());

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

                GenerateList(selectExpression.Tables, e => Visit(e), sql => sql.AppendLine());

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
