using EntityFrameworkCore.Jet;
using EntityFrameworkCore.Jet.Internal;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using System.Globalization;
using System.Text;
using ExpressionExtensions = Microsoft.EntityFrameworkCore.Query.ExpressionExtensions;

namespace EntityFrameworkCore.LibRed.Query.Internal;

/// <summary>
///     LibRed's own SQL translating expression visitor, used in <see cref="Infrastructure.LibRedSqlMode.Extended" />
///     mode. It is a copy of the shared <c>JetSqlTranslatingExpressionVisitor</c> — which the compatible mode keeps
///     using, because ACE has to run what that mode generates — and differs where LibRed's engine goes beyond ACE:
///     <c>Math.Max</c>/<c>Math.Min</c>, and a <c>Max()</c>/<c>Min()</c> over an inline collection, become the
///     standard <c>GREATEST</c>/<c>LEAST</c> rather than a nest of <c>CASE</c> comparisons.
/// </summary>
/// <remarks>
///     This is an internal API that supports the Entity Framework Core infrastructure and not subject to
///     the same compatibility standards as public APIs. It may be changed or removed without notice in
///     any release. You should only use it directly in your code with extreme caution and knowing that
///     doing so can result in application failures when updating to a new Entity Framework Core release.
/// </remarks>
public class LibRedSqlTranslatingExpressionVisitor(
    RelationalSqlTranslatingExpressionVisitorDependencies dependencies,
    QueryCompilationContext queryCompilationContext,
    QueryableMethodTranslatingExpressionVisitor queryableMethodTranslatingExpressionVisitor) : RelationalSqlTranslatingExpressionVisitor(dependencies, queryCompilationContext, queryableMethodTranslatingExpressionVisitor)
{
    private readonly QueryCompilationContext _queryCompilationContext = queryCompilationContext;
    private readonly ISqlExpressionFactory _sqlExpressionFactory = dependencies.SqlExpressionFactory;

    private static readonly HashSet<string> DateTimeDataTypes
        =
        [
            "time",
            "date",
            "datetime",
            "datetime2",
            "datetimeoffset"
        ];

    private static readonly HashSet<Type> DateTimeClrTypes
        =
        [
            typeof(TimeOnly),
            typeof(DateOnly),
            typeof(TimeSpan),
            typeof(DateTime),
            typeof(DateTimeOffset)
        ];

    private static readonly HashSet<ExpressionType> ArithmeticOperatorTypes
        =
        [
            ExpressionType.Add,
            ExpressionType.Subtract,
            ExpressionType.Multiply,
            ExpressionType.Divide,
            ExpressionType.Modulo
        ];

    private static readonly MethodInfo StringStartsWithMethodInfoString
        = typeof(string).GetRuntimeMethod(nameof(string.StartsWith), [typeof(string)])!;

    private static readonly MethodInfo StringStartsWithMethodInfoChar
        = typeof(string).GetRuntimeMethod(nameof(string.StartsWith), [typeof(char)])!;

    private static readonly MethodInfo StringEndsWithMethodInfoString
        = typeof(string).GetRuntimeMethod(nameof(string.EndsWith), [typeof(string)])!;

    private static readonly MethodInfo StringEndsWithMethodInfoChar
        = typeof(string).GetRuntimeMethod(nameof(string.EndsWith), [typeof(char)])!;

    private static readonly MethodInfo StringContainsMethodInfoString
        = typeof(string).GetRuntimeMethod(nameof(string.Contains), [typeof(string)])!;

    private static readonly MethodInfo StringContainsMethodInfoChar
        = typeof(string).GetRuntimeMethod(nameof(string.Contains), [typeof(char)])!;

    private static readonly MethodInfo EscapeLikePatternParameterMethod =
        typeof(LibRedSqlTranslatingExpressionVisitor).GetTypeInfo().GetDeclaredMethod(nameof(ConstructLikePatternParameter))!;

    private static readonly MethodInfo StringJoinMethodInfo
        = typeof(string).GetRuntimeMethod(nameof(string.Join), [typeof(string), typeof(string[])])!;

    /// <summary>
    ///     This is an internal API that supports the Entity Framework Core infrastructure and not subject to
    ///     the same compatibility standards as public APIs. It may be changed or removed without notice in
    ///     any release. You should only use it directly in your code with extreme caution and knowing that
    ///     doing so can result in application failures when updating to a new Entity Framework Core release.
    /// </summary>
    protected override Expression VisitBinary(BinaryExpression binaryExpression)
    {
        if (binaryExpression.NodeType == ExpressionType.ArrayIndex
            && binaryExpression.Left.Type == typeof(byte[]))
        {
            return TranslateByteArrayElementAccess(
                binaryExpression.Left,
                binaryExpression.Right,
                binaryExpression.Type);
        }

        var visitedExpression = base.VisitBinary(binaryExpression);

        if (visitedExpression is SqlBinaryExpression be)
        {
            if (be.OperatorType is ExpressionType.And
                or ExpressionType.Or
                or ExpressionType.ExclusiveOr)
            {
                var left = CoerceIfNeeded(be.Left);
                var right = CoerceIfNeeded(be.Right);

                if (!ReferenceEquals(left, be.Left) || !ReferenceEquals(right, be.Right))
                {
                    visitedExpression = new SqlBinaryExpression(
                        be.OperatorType,
                        left,
                        right,
                        be.Type,
                        be.TypeMapping);
                }
            }
        }

        // EF Core drops C#'s widening of a byte operand (TryRemoveImplicitConvert), typing byte + byte as the byte LibRed does
        // not return; it is read as C# types it, its operands keeping the byte mapping.
        if (visitedExpression is SqlBinaryExpression narrow && narrow.Type == typeof(byte)
            && binaryExpression.Type.UnwrapNullableType() is var clrType && clrType != typeof(byte)
            && (narrow.TypeMapping ?? Dependencies.TypeMappingSource.FindMapping(typeof(byte))) is { } byteMapping)
        {
            visitedExpression = new SqlBinaryExpression(narrow.OperatorType, _sqlExpressionFactory.ApplyTypeMapping(narrow.Left, byteMapping)!,
                _sqlExpressionFactory.ApplyTypeMapping(narrow.Right, byteMapping)!, clrType, Dependencies.TypeMappingSource.FindMapping(clrType));
        }

        if (visitedExpression is SqlBinaryExpression sqlBinaryExpression
            && ArithmeticOperatorTypes.Contains(sqlBinaryExpression.OperatorType))
        {
            var inferredProviderType = GetProviderType(sqlBinaryExpression.Left) ?? GetProviderType(sqlBinaryExpression.Right);
            if (inferredProviderType != null)
            {
                if (DateTimeDataTypes.Contains(inferredProviderType))
                {
                    return QueryCompilationContext.NotTranslatedExpression;
                }
            }
            else
            {
                var leftType = sqlBinaryExpression.Left.Type;
                var rightType = sqlBinaryExpression.Right.Type;
                if (DateTimeClrTypes.Contains(leftType)
                    || DateTimeClrTypes.Contains(rightType))
                {
                    return QueryCompilationContext.NotTranslatedExpression;
                }
            }
        }

        return visitedExpression;
    }

    private SqlExpression CoerceIfNeeded(SqlExpression operand)
    {
        // Skip if already a LONG (Jet) or if already a CLNG(...) call
        var storeType = operand.TypeMapping?.StoreType;
        if (storeType is "long" or "integer" or "int") return operand;
        var clr = operand.Type;
        if (clr == typeof(byte) || clr == typeof(short))
        {
            return _sqlExpressionFactory.Function(
                "CLNG",
                [operand],
                true,
                argumentsPropagateNullability: [true],
                typeof(long),
                IntTypeMapping.Default);
        }
        return operand;
    }

    /// <summary>
    ///     This is an internal API that supports the Entity Framework Core infrastructure and not subject to
    ///     the same compatibility standards as public APIs. It may be changed or removed without notice in
    ///     any release. You should only use it directly in your code with extreme caution and knowing that
    ///     doing so can result in application failures when updating to a new Entity Framework Core release.
    /// </summary>
    protected override Expression VisitUnary(UnaryExpression unaryExpression)
    {
        if (unaryExpression.NodeType == ExpressionType.ArrayLength
            && unaryExpression.Operand.Type == typeof(byte[]))
        {
            if (!(base.Visit(unaryExpression.Operand) is SqlExpression sqlExpression))
            {
                return QueryCompilationContext.NotTranslatedExpression;
            }
            throw new InvalidOperationException(JetStrings.ByteArrayLength);
        }

        return base.VisitUnary(unaryExpression);
    }

    protected override Expression VisitExtension(Expression extensionExpression)
    {
        var result = base.VisitExtension(extensionExpression);
        if (extensionExpression is ShapedQueryExpression shapedQueryExpression)
        {
            var shaperExpression = shapedQueryExpression.ShaperExpression;
            if (shapedQueryExpression.ResultCardinality == ResultCardinality.SingleOrDefault
                && !shaperExpression.Type.IsNullableType() && result is SqlFunctionExpression { Name: "COALESCE" } sqlFunctionExpression)
            {
                if (sqlFunctionExpression.Arguments?[1] is SqlConstantExpression { Value: DateTime { Ticks: 0 } })
                {
                    var newconst = new SqlConstantExpression(new DateTime(100, 1, 1), sqlFunctionExpression.Arguments[1].TypeMapping);
                    return _sqlExpressionFactory.Coalesce(sqlFunctionExpression.Arguments[0],
                        (SqlExpression)Visit(newconst));
                }
            }
        }
        return result;
    }

    protected override Expression VisitMethodCall(MethodCallExpression methodCallExpression)
    {
        var method = methodCallExpression.Method;

        if (method.IsGenericMethod
            && method.GetGenericMethodDefinition() == EnumerableMethods.ElementAt
            && methodCallExpression.Arguments[0].Type == typeof(byte[]))
        {
            return TranslateByteArrayElementAccess(
                methodCallExpression.Arguments[0],
                methodCallExpression.Arguments[1],
                methodCallExpression.Type);
        }

        if ((method == StringStartsWithMethodInfoString || method == StringStartsWithMethodInfoChar)
            && TryTranslateStartsEndsWithContains(
                methodCallExpression.Object!, methodCallExpression.Arguments[0], StartsEndsWithContains.StartsWith, out var translation1))
        {
            return translation1;
        }

        if ((method == StringEndsWithMethodInfoString || method == StringEndsWithMethodInfoChar)
            && TryTranslateStartsEndsWithContains(
                methodCallExpression.Object!, methodCallExpression.Arguments[0], StartsEndsWithContains.EndsWith, out var translation2))
        {
            return translation2;
        }

        if ((method == StringContainsMethodInfoString || method == StringContainsMethodInfoChar)
            && TryTranslateStartsEndsWithContains(
                methodCallExpression.Object!, methodCallExpression.Arguments[0], StartsEndsWithContains.Contains, out var translation3))
        {
            return translation3;
        }

        if (method == StringJoinMethodInfo
            && methodCallExpression.Arguments[1] is NewArrayExpression newArrayExpression
            && Visit(methodCallExpression.Arguments[0]) is SqlExpression separator)
        {
            var stringTypeMapping = separator.TypeMapping;

            SqlExpression? result = null;

            foreach (var expression in newArrayExpression.Expressions)
            {
                if (Visit(expression) is not SqlExpression translated)
                {
                    return QueryCompilationContext.NotTranslatedExpression;
                }

                translated = _sqlExpressionFactory.Coalesce(
                    _sqlExpressionFactory.ApplyTypeMapping(translated, stringTypeMapping),
                    _sqlExpressionFactory.Constant(string.Empty, stringTypeMapping));

                result = result is null
                    ? translated
                    : _sqlExpressionFactory.Add(
                        _sqlExpressionFactory.Add(result, separator),
                        translated);
            }

            return result ?? _sqlExpressionFactory.Constant(string.Empty, stringTypeMapping);
        }

        return base.VisitMethodCall(methodCallExpression);

        bool TryTranslateStartsEndsWithContains(
            Expression instance,
            Expression pattern,
            StartsEndsWithContains methodType,
            [NotNullWhen(true)] out SqlExpression? translation)
        {
            if (Visit(instance) is not SqlExpression translatedInstance
                || Visit(pattern) is not SqlExpression translatedPattern)
            {
                translation = null;
                return false;
            }

            var stringTypeMapping = ExpressionExtensions.InferTypeMapping(translatedInstance, translatedPattern);

            translatedInstance = _sqlExpressionFactory.ApplyTypeMapping(translatedInstance, stringTypeMapping);
            translatedPattern = _sqlExpressionFactory.ApplyTypeMapping(translatedPattern, stringTypeMapping);

            switch (translatedPattern)
            {
                case SqlConstantExpression patternConstant:
                    {
                        // The pattern is constant. Aside from null and empty string, we bracket every wildcard character (see
                        // IsLikeWildChar) and send a simple LIKE
                        translation = patternConstant.Value switch
                        {
                            null => _sqlExpressionFactory.Like(translatedInstance, _sqlExpressionFactory.Constant(null, typeof(string), stringTypeMapping)),

                            // In .NET, all strings start with/end with/contain the empty string, but SQL LIKE return false for empty patterns.
                            // Return % which always matches instead.
                            // Note that we don't just return a true constant, since null strings shouldn't match even an empty string
                            // (but SqlNullabilityProcess will convert this to a true constant if the instance is non-nullable)
                            "" => _sqlExpressionFactory.Like(translatedInstance, _sqlExpressionFactory.Constant("%")),

                            string s => s.Any(IsLikeWildChar)
                                ? _sqlExpressionFactory.Like(
                                    translatedInstance,
                                    _sqlExpressionFactory.Constant(
                                        methodType switch
                                        {
                                            StartsEndsWithContains.StartsWith => EscapeLikePattern(s) + '%',
                                            StartsEndsWithContains.EndsWith => '%' + EscapeLikePattern(s),
                                            StartsEndsWithContains.Contains => $"%{EscapeLikePattern(s)}%",

                                            _ => throw new ArgumentOutOfRangeException(nameof(methodType), methodType, null)
                                        }))
                                : _sqlExpressionFactory.Like(
                                    translatedInstance,
                                    _sqlExpressionFactory.Constant(
                                        methodType switch
                                        {
                                            StartsEndsWithContains.StartsWith => s + '%',
                                            StartsEndsWithContains.EndsWith => '%' + s,
                                            StartsEndsWithContains.Contains => $"%{s}%",

                                            _ => throw new ArgumentOutOfRangeException(nameof(methodType), methodType, null)
                                        })),

                            char s when !IsLikeWildChar(s)
                                => _sqlExpressionFactory.Like(
                                    translatedInstance,
                                    _sqlExpressionFactory.Constant(
                                        methodType switch
                                        {
                                            StartsEndsWithContains.StartsWith => s + "%",
                                            StartsEndsWithContains.EndsWith => "%" + s,
                                            StartsEndsWithContains.Contains => $"%{s}%",

                                            _ => throw new ArgumentOutOfRangeException(nameof(methodType), methodType, null)
                                        })),

                            // LibRed, like Jet, has no ESCAPE clause, so a wildcard character is bracketed as in a string pattern.
                            char s => _sqlExpressionFactory.Like(
                                translatedInstance,
                                _sqlExpressionFactory.Constant(
                                    methodType switch
                                    {
                                        StartsEndsWithContains.StartsWith => EscapeLikePattern(s.ToString()) + "%",
                                        StartsEndsWithContains.EndsWith => "%" + EscapeLikePattern(s.ToString()),
                                        StartsEndsWithContains.Contains => $"%{EscapeLikePattern(s.ToString())}%",

                                        _ => throw new ArgumentOutOfRangeException(nameof(methodType), methodType, null)
                                    })),

                            _ => throw new UnreachableException()
                        };

                        return true;
                    }

                case SqlParameterExpression patternParameter:
                    {
                        // The pattern is a parameter, register a runtime parameter that will contain the rewritten LIKE pattern, where
                        // all special characters have been escaped.
                        var lambda = Expression.Lambda(
                            Expression.Call(
                                EscapeLikePatternParameterMethod,
                                QueryCompilationContext.QueryContextParameter,
                                Expression.Constant(patternParameter.Name),
                                Expression.Constant(methodType)),
                            QueryCompilationContext.QueryContextParameter);

                        var escapedPatternParameter =
                            _queryCompilationContext.RegisterRuntimeParameter(
                                $"{patternParameter.Name}_{methodType.ToString().ToLower(CultureInfo.InvariantCulture)}", lambda);

                        translation = _sqlExpressionFactory.Like(
                            translatedInstance,
                            new SqlParameterExpression(escapedPatternParameter.Name!, escapedPatternParameter.Type, stringTypeMapping));

                        return true;
                    }

                default:
                    // The pattern is a column or a complex expression; the possible special characters in the pattern cannot be escaped,
                    // preventing us from translating to LIKE.
                    translation = methodType switch
                    {
                        // For StartsWith/EndsWith, use LEFT or RIGHT instead to extract substring and compare:
                        // WHERE instance IS NOT NULL AND pattern IS NOT NULL AND LEFT(instance, LEN(pattern)) = pattern
                        // This is less efficient than LIKE (i.e. StartsWith does an index scan instead of seek), but we have no choice.
                        // Note that we compensate for the case where both the instance and the pattern are null (null.StartsWith(null)); a
                        // simple equality would yield true in that case, but we want false. We technically
                        StartsEndsWithContains.StartsWith or StartsEndsWithContains.EndsWith
                            => _sqlExpressionFactory.AndAlso(
                                _sqlExpressionFactory.IsNotNull(translatedInstance),
                                _sqlExpressionFactory.AndAlso(
                                    _sqlExpressionFactory.IsNotNull(translatedPattern),
                                    _sqlExpressionFactory.Equal(
                                        _sqlExpressionFactory.Function(
                                            methodType is StartsEndsWithContains.StartsWith ? "LEFT" : "RIGHT",
                                            [
                                                translatedInstance,
                                                _sqlExpressionFactory.Coalesce(
                                                    _sqlExpressionFactory.Function(
                                                        "LEN",
                                                        [translatedPattern],
                                                        nullable: true,
                                                        argumentsPropagateNullability: [false],
                                                        typeof(int)),
                                                    _sqlExpressionFactory.Constant(0)
                                                    )
                                            ],
                                            nullable: true,
                                            argumentsPropagateNullability: [true, false],
                                            typeof(string),
                                            stringTypeMapping),
                                        translatedPattern))),

                        // For Contains, just use INSTR and check if the result is greater than 0.
                        // Add a check to return null when the pattern is an empty string (and the string isn't null)
                        StartsEndsWithContains.Contains
                            => _sqlExpressionFactory.AndAlso(
                                _sqlExpressionFactory.IsNotNull(translatedInstance),
                                _sqlExpressionFactory.AndAlso(
                                    _sqlExpressionFactory.IsNotNull(translatedPattern),
                                    _sqlExpressionFactory.OrElse(
                                        _sqlExpressionFactory.GreaterThan(
                                            _sqlExpressionFactory.Function(
                                                "INSTR",
                                                [_sqlExpressionFactory.Constant(1), translatedInstance, translatedPattern, _sqlExpressionFactory.Constant(1)],
                                                nullable: true,
                                                argumentsPropagateNullability: [false, true, true, false],
                                                typeof(int)),
                                            _sqlExpressionFactory.Constant(0)),
                                        _sqlExpressionFactory.Like(
                                            translatedPattern,
                                            _sqlExpressionFactory.Constant(string.Empty, stringTypeMapping))))),

                        _ => throw new UnreachableException()
                    };

                    return true;
            }
        }
    }

    public static string? ConstructLikePatternParameter(
        QueryContext queryContext,
        string baseParameterName,
        StartsEndsWithContains methodType)
        => queryContext.Parameters[baseParameterName] switch
        {
            null => null,

            // In .NET, all strings start/end with the empty string, but SQL LIKE return false for empty patterns.
            // Return % which always matches instead.
            "" => "%",

            string s => methodType switch
            {
                StartsEndsWithContains.StartsWith => EscapeLikePattern(s) + '%',
                StartsEndsWithContains.EndsWith => '%' + EscapeLikePattern(s),
                StartsEndsWithContains.Contains => $"%{EscapeLikePattern(s)}%",
                _ => throw new ArgumentOutOfRangeException(nameof(methodType), methodType, null)
            },

            char s when !IsLikeWildChar(s) => methodType switch
            {
                StartsEndsWithContains.StartsWith => s + "%",
                StartsEndsWithContains.EndsWith => "%" + s,
                StartsEndsWithContains.Contains => $"%{s}%",
                _ => throw new ArgumentOutOfRangeException(nameof(methodType), methodType, null)
            },

            char s => methodType switch
            {
                StartsEndsWithContains.StartsWith => EscapeLikePattern(s.ToString()) + "%",
                StartsEndsWithContains.EndsWith => "%" + EscapeLikePattern(s.ToString()),
                StartsEndsWithContains.Contains => $"%{EscapeLikePattern(s.ToString())}%",
                _ => throw new ArgumentOutOfRangeException(nameof(methodType), methodType, null)
            },

            _ => throw new UnreachableException()
        };

    public enum StartsEndsWithContains
    {
        StartsWith,
        EndsWith,
        Contains
    }

    //Extra resources
    // https://support.microsoft.com/en-us/office/like-operator-b2f7ef03-9085-4ffb-9829-eef18358e931
    // https://support.microsoft.com/en-us/office/access-wildcard-character-reference-af00c501-7972-40ee-8889-e18abaad12d1
    // https://support.microsoft.com/en-us/office/use-wildcards-in-queries-and-parameters-in-access-ec057a45-78b1-4d16-8c20-242cde582e0b
    //These are the characters to escape in LIKE pattern
    private static bool IsLikeWildChar(char c)
        => c == '%' || c == '_' || c == '[' || c == '^' || c == '?' || c == '#' || c == '*';

    private static string EscapeLikePattern(string pattern)
    {
        var builder = new StringBuilder();
        foreach (var c in pattern)
        {
            if (IsLikeWildChar(c))
            {
                builder.Append('[');
                builder.Append(c);
                builder.Append(']');
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    private Expression TranslateByteArrayElementAccess(Expression array, Expression index, Type resultType)
    {
        var visitedArray = Visit(array);
        var visitedIndex = Visit(index);

        return visitedArray is SqlExpression sqlArray
            && visitedIndex is SqlExpression sqlIndex
                ? Dependencies.SqlExpressionFactory.Function(
                    "ASCB",
                    [ Dependencies.SqlExpressionFactory.Function(
                        "MIDB",
                        [
                            sqlArray,
                            Dependencies.SqlExpressionFactory.Add(
                                Dependencies.SqlExpressionFactory.ApplyDefaultTypeMapping(sqlIndex),
                                Dependencies.SqlExpressionFactory.Constant(1)),
                            Dependencies.SqlExpressionFactory.Constant(1) ],
                        nullable: true,
                        argumentsPropagateNullability: [true, true, true],
                        typeof(byte[])) ],
                    nullable: true,
                    argumentsPropagateNullability: [true],
                    typeof(int))

                : QueryCompilationContext.NotTranslatedExpression;
    }

    /// <summary>
    ///     <c>GREATEST(a, b, …)</c>, which LibRed's engine evaluates as SQL Server and PostgreSQL do: NULL arguments
    ///     are ignored, and the result is NULL only when every argument is.
    /// </summary>
    public override SqlExpression? GenerateGreatest(IReadOnlyList<SqlExpression> expressions, Type resultType)
        => GenerateGreatestOrLeast("GREATEST", expressions, resultType);

    /// <summary>
    ///     <c>LEAST(a, b, …)</c>, which LibRed's engine evaluates as SQL Server and PostgreSQL do: NULL arguments are
    ///     ignored, and the result is NULL only when every argument is.
    /// </summary>
    public override SqlExpression? GenerateLeast(IReadOnlyList<SqlExpression> expressions, Type resultType)
        => GenerateGreatestOrLeast("LEAST", expressions, resultType);

    private SqlExpression? GenerateGreatestOrLeast(string name, IReadOnlyList<SqlExpression> expressions, Type resultType)
    {
        if (expressions.Count == 0)
        {
            return null;
        }

        IReadOnlyList<SqlExpression> mappedExpressions = ApplyMinMaxResultTypeMapping(expressions, resultType);

        // A NULL argument is skipped rather than propagated, so no argument's nullability carries into the result
        // on its own; the result is still nullable, for when every argument is NULL.
        return _sqlExpressionFactory.Function(
            name,
            mappedExpressions,
            nullable: true,
            argumentsPropagateNullability: Enumerable.Repeat(false, mappedExpressions.Count),
            resultType,
            ExpressionExtensions.InferTypeMapping(mappedExpressions.ToArray()));
    }

    /// <summary>
    /// Math.Min/Max operands can arrive with different store mappings even though their CLR expression has one
    /// declared result type. Prefer an operand mapping for that result type and apply it to every argument;
    /// otherwise the first argument can incorrectly force (for example) an Int16 mapping onto an Int32 constant
    /// in an outer nested Min/Max.
    /// </summary>
    private IReadOnlyList<SqlExpression> ApplyMinMaxResultTypeMapping(
        IReadOnlyList<SqlExpression> expressions, Type resultType)
    {
        RelationalTypeMapping? resultMapping = expressions
            .Select(e => e.TypeMapping)
            .FirstOrDefault(m => m?.ClrType == resultType);

        if (resultMapping is null)
        {
            return expressions;
        }

        return expressions
            .Select(e => Dependencies.SqlExpressionFactory.ApplyTypeMapping(e, resultMapping))
            .ToArray();
    }


    private static string? GetProviderType(SqlExpression expression)
        => expression.TypeMapping?.StoreType;

}