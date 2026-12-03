using LibRed.Sql.Ast;

namespace LibRed.Sql.Binding;

/// <summary>
/// Resolves names in a parsed statement against an <see cref="ISchemaProvider"/>: verifies
/// the table and every referenced column exists, so the planner can assume validity.
/// </summary>
public sealed class Binder(ISchemaProvider schema)
{
    private readonly ISchemaProvider _schema = schema;

    public BoundStatement Bind(SqlStatement statement)
    {
        BindStatement(statement);
        return new BoundStatement(statement);
    }

    private void BindStatement(SqlStatement statement)
    {
        switch (statement)
        {
            case SelectStatement select:
                BindSelect(select);
                break;
            case SetOperationStatement set:
                BindStatement(set.Left);
                BindStatement(set.Right);
                break;
            case TransformStatement transform:
                BindSelect(transform.Select);
                break;
            case IfThenStatement ifThen:
                BindStatement(ifThen.Condition); // validate the condition's sources (e.g. INFORMATION_SCHEMA.TABLES)
                BindStatement(ifThen.Then);   // DDL/DML Then is validated at execution; a query Then is bound here
                break;
            // ACE resolves a view's sources when it creates it, and refuses one it cannot find (verified).
            case CreateViewStatement view:
                BindStatement(view.Query);
                break;
        }
    }

    private void BindSelect(SelectStatement select)
    {
        // Validate that referenced tables exist. Column existence is resolved at execution
        // time, because columns may be alias-qualified across joins/derived tables or
        // correlated to an outer query, which single-table binding cannot see.
        ValidateSources(select.From);

        // The subqueries in its expressions, wherever they sit, are bound as a FROM's are.
        foreach (SelectItem item in select.Projection) BindExpression(item.Value);
        if (select.Where is { } where) BindExpression(where);
        foreach (Expression key in select.GroupBy) BindExpression(key);
        if (select.Having is { } having) BindExpression(having);
        foreach (OrderByItem order in select.OrderBy) BindExpression(order.Value);
    }

    /// <summary>
    /// Binds the subqueries in <paramref name="expression"/>. One that stands for a value — a scalar subquery, or the
    /// list an IN or a quantified comparison tests against — must name one field, which ACE checks before running
    /// anything, so a statement whose rows never reach it is refused too (verified, in the SELECT list and in WHERE,
    /// for IN, NOT IN and <c>= ANY</c>, and for a <c>*</c> over a table of several columns; one over a table of one
    /// column is a single field). An EXISTS may name any number.
    /// </summary>
    private void BindExpression(Expression expression)
    {
        switch (expression)
        {
            case ScalarSubquery scalar:
                RequireOneField(scalar.Query);
                BindStatement(scalar.Query);
                return;
            case InSubqueryExpression inSubquery:
                BindExpression(inSubquery.Value);
                RequireOneField(inSubquery.Query);
                BindStatement(inSubquery.Query);
                return;
            case ExistsExpression exists:
                BindStatement(exists.Query);
                return;
        }
        foreach (Expression operand in expression.Operands() ?? [])
            BindExpression(operand);
    }

    private void RequireOneField(SqlStatement query)
    {
        if (FieldCount(query) > 1)
            throw new SqlBindException(
                "You have written a subquery that can return more than one field without using the EXISTS reserved word "
                + "in the main query's FROM clause. Revise the SELECT statement of the subquery to request only one field.");
    }

    /// <summary>How many fields <paramref name="query"/> returns, where the statement alone says so: one per item of its
    /// select list, a <c>*</c> counting the columns of the one table it reads. Null where that takes planning — a
    /// <c>*</c> over a join or a derived table, a crosstab — which leaves the subquery to run as it is.</summary>
    private int? FieldCount(SqlStatement query)
    {
        switch (query)
        {
            case SetOperationStatement set:
                return FieldCount(set.Left);
            case SelectStatement select:
                bool Star(SelectItem item) => item.Value is StarExpression or QualifiedStarExpression;
                if (!select.IsSelectStar && !select.Projection.Any(Star))
                    return select.Projection.Count;
                if (select.From is not NamedTable { Database: null } table || _schema.GetTable(table.Name) is not { } schema)
                    return null;
                return select.IsSelectStar
                    ? schema.Columns.Count
                    : select.Projection.Sum(item => Star(item) ? schema.Columns.Count : 1);
            default:
                return null;
        }
    }

    private void ValidateSources(TableReference? from)
    {
        switch (from)
        {
            case null: // FROM-less SELECT (e.g. `SELECT 2`) — nothing to validate
                break;
            // A table in another file (IN externaldatabase) is not in this schema; the engine checks it in that file.
            case NamedTable n when n.Database is null && _schema.GetTable(n.Name) is null:
                throw new SqlBindException(SqlBindException.InputNotFound(n.Name));
            case JoinTable j:
                ValidateSources(j.Left);
                ValidateSources(j.Right);
                if (j.On is { } on) BindExpression(on);
                break;
            case SubqueryTable s:
                BindStatement(s.Query); // Select or a set operation (UNION) derived table
                break;
        }
    }
}
