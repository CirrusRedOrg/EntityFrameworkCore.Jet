using LibRed.Catalog;
using LibRed.Engine.Planning;
using LibRed.Engine.Schema;
using LibRed.IO;
using LibRed.Sql.Ast;
using LibRed.Sql.Parsing;
using LibRed.Storage;

namespace LibRed.Engine.Execution;

/// <summary>
/// Executes non-query statements (DDL/DML) against the storage layer: CREATE TABLE and INSERT.
/// Returns the number of affected rows (0 for DDL).
/// </summary>
internal sealed class StatementExecutor(JetDatabase database, IReadOnlyDictionary<string, object?>? parameters, ISqlParser parser, SessionState? session = null)
{
    private readonly JetDatabase _database = database;
    private readonly ParameterBag _parameters = new(parameters);
    private readonly ISqlParser _parser = parser;
    private readonly SessionState? _session = session;
    // For evaluating VALUES expressions (literals, parameters, and any scalar subqueries).
    private readonly QueryExecutor _scalarRunner = new(database, parameters, session);

    // What the constraint checks look up, resolved once per statement rather than once per row: CHECK expressions and
    // validation rules parsed (a field rule with its column), each table's enforced relationships from either end, and
    // each relationship's identity.
    private readonly Dictionary<(string Text, string? ImpliedColumn), (Expression Parsed, ExpressionEvaluator.Stored Kind)> _checkExpressions = [];
    private readonly Dictionary<string, ForeignKey[]> _foreignKeysOf = new([], database.Catalog.Names);
    private readonly Dictionary<string, ForeignKey[]> _referencesTo = new([], database.Catalog.Names);
    private readonly Dictionary<ForeignKey, RelationshipIdentity?> _identities = [];
    private readonly Dictionary<ForeignKey, RelationshipEnds> _ends = [];

    public int Execute(SqlStatement statement) => statement switch
    {
        CreateTableStatement create => ExecuteCreateTable(create),
        CreateIndexStatement createIndex => ExecuteCreateIndex(createIndex),
        CreateViewStatement createView => ExecuteCreateView(createView),
        CreateProcedureStatement createProc => ExecuteCreateProcedure(createProc),
        CreateActionProcedureStatement actionProc => ExecuteCreateActionProcedure(actionProc),
        AlterTableStatement alter => ExecuteAlterTable(alter),
        DropIndexStatement dropIndex => DropIndex(dropIndex.Table, dropIndex.Index),
        DropTableStatement dropTable => DropTable(dropTable.Table),
        DropViewStatement dropView => DropQueryObject(dropView.View),
        DropProcedureStatement dropProc => DropQueryObject(dropProc.Procedure),
        SelectStatement { Into: not null } makeTable => ExecuteSelectInto(makeTable),
        InsertStatement insert => ExecuteInsert(insert),
        UpdateStatement update => ExecuteUpdate(update),
        DeleteStatement delete => ExecuteDelete(delete),
        _ => throw new NotSupportedException($"{statement.GetType().Name} cannot be executed as a non-query."),
    };

    private int ExecuteCreateTable(CreateTableStatement statement)
    {
        var columns = statement.Columns.Select(AccessTypeMapper.ToColumnSpec).ToList();
        IReadOnlyList<string>? primaryKey = statement.PrimaryKey.Count > 0 ? statement.PrimaryKey : null;

        var relationships = statement.ForeignKeys.Select(ToRelationshipSpec).ToList();

        // An unnamed constraint's generated name has to fit the 64 characters a name may have, however long the
        // table's own name is.
        string Generated(string prefix, int i)
        {
            string suffix = $"_{i}";
            int room = JetName.MaxLength - prefix.Length - 1 - suffix.Length;
            return $"{prefix}_{(statement.Table.Length > room ? statement.Table[..room] : statement.Table)}{suffix}";
        }

        var uniques = statement.UniqueConstraints.Select((u, i) => new UniqueIndexSpec(
            Name: u.Name ?? Generated("UQ", i),
            Columns: u.Columns,
            DeclaredAfter: u.DeclaredAfter)).ToList();

        var defaults = statement.Columns
            .Where(c => c.Default is not null)
            .Select(c => (c.Name, DefaultSql: c.Default!))
            .ToList();
        foreach ((ColumnDefinition column, ColumnSpec spec) in statement.Columns.Zip(columns))
            if (column.Default is { } defaultSql)
                CheckDefault(spec.Type, column.Name, defaultSql);

        var checks = statement.CheckConstraints
            .Select((ck, i) => (Name: ck.Name ?? Generated("CK", i), ck.Expression,
                Reads: (IReadOnlyList<(string Table, IReadOnlyList<string> Columns)>)CheckReads(
                    statement.Table, [.. statement.Columns.Take(ck.ColumnsBefore).Select(col => col.Name)], ck.Expression),
                ck.DeclaredAfter))
            .ToList();

        _database.CreateTable(statement.Table, columns, primaryKey, relationships, uniques, defaults, checks,
            statement.PrimaryKeyName, statement.PrimaryKeyDeclaredAfter);
        return 0;
    }

    /// <summary>
    /// What a CHECK on <paramref name="table"/> reads, for the object ACE records it with
    /// (<c>SchemaEditor.CheckReadsText</c>): its own table first, then every table a subquery names, in the order
    /// the expression names them; each with the columns read of it, in <paramref name="ownColumns"/>' order or the
    /// table's own, each once. A column takes the innermost table in scope that has it, or the one its qualifier
    /// names. Measured by whole-file diff (<c>WholeFileParityProbeTest</c>): <c>Len([Note]) &lt; [Level] + 20 OR
    /// [Level] &gt; 0</c> on <c>Setting</c> reads <c>Level, Note</c>; a <c>COUNT(*)</c> subquery over
    /// <c>Customer</c> lists it with no column.
    /// <para>The same walk refuses what ACE refuses when the check is created, in CREATE TABLE and ALTER TABLE alike
    /// (verified): an expression that does not parse; a name no scope has, even in an IIf branch that never runs, as
    /// ACE resolves names rather than evaluating; inside a subquery, an unqualified name only the row being checked
    /// has — the row is reached there only through its qualifier (<see cref="CheckConstraint.RowQualifier"/>); a
    /// subquery over a table that does not exist; and an aggregate outside a subquery. <paramref name="ownColumns"/>
    /// are the columns the check may name: in CREATE TABLE, those declared before it.</para>
    /// </summary>
    private List<(string Table, IReadOnlyList<string> Columns)> CheckReads(
        string table, IReadOnlyList<string> ownColumns, string expression)
    {
        Expression parsed;
        try
        {
            parsed = ParsedStored(expression, null).Parsed;
        }
        catch (SqlParseException)
        {
            throw CheckConstraint.Refusal();
        }

        IEqualityComparer<string> names = _database.Catalog.Names;
        List<(string Name, IReadOnlyList<string> Columns, HashSet<string> Read)> tables =
            [(table, ownColumns, new HashSet<string>(names))];

        int TableOf(string name)
        {
            int at = tables.FindIndex(t => names.Equals(t.Name, name));
            if (at >= 0) return at;
            TableDefinition definition = _database.Catalog.FindTable(name) ?? throw CheckConstraint.Refusal();
            HashSet<string> read = [with(names)];
            tables.Add((definition.Name, [.. definition.Columns.Select(c => c.Name)], read));
            return tables.Count - 1;
        }

        // A table in scope as FindColumns resolves against it: under its alias, or its name where it has none.
        SourceTable Source(int at, string? alias)
        {
            string name = alias ?? tables[at].Name;
            return new SourceTable(name, null, [.. tables[at].Columns.Select(c => new OutputColumn(name, c))], null);
        }

        // Each level of scope holds its sources and which of the tables each is; the innermost level comes first.
        void Scan(object root, List<(List<SourceTable> Sources, List<int> Tables)> scopes)
        {
            _ = Planning.ColumnPruning.Walk(root, node =>
            {
                switch (node)
                {
                    case SelectStatement select when !ReferenceEquals(select, root):
                        (List<SourceTable> Sources, List<int> Tables) level = ([], []);
                        _ = Planning.ColumnPruning.Walk(select.From, from =>
                        {
                            if (from is NamedTable named)
                            {
                                int at = TableOf(named.Name);
                                level.Sources.Add(Source(at, named.Alias));
                                level.Tables.Add(at);
                            }
                            return from is not SelectStatement;
                        });
                        Scan(select, [level, .. scopes]);
                        return false;
                    case ColumnReference column:
                        for (int depth = 0; depth < scopes.Count; depth++)
                            if (FindColumns(scopes[depth].Sources, column.Table, column.Column) is [var (found, _), ..])
                            {
                                if (depth == scopes.Count - 1 && depth > 0 && column.Table is null)
                                    throw CheckConstraint.Refusal();
                                tables[scopes[depth].Tables[found]].Read.Add(column.Column);
                                return false;
                            }
                        return ExpressionEvaluator.IsNiladicFunction(column) ? false : throw CheckConstraint.Refusal();
                    case FunctionCall call when scopes.Count == 1 && QueryPlanner.IsAggregate(call.Name):
                        throw CheckConstraint.Refusal();
                    default:
                        return true;
                }
            });
        }

        Scan(parsed, [([Source(0, CheckConstraint.RowQualifier)], [0])]);
        return [.. tables.Select(t => (t.Name, (IReadOnlyList<string>)[.. t.Columns.Where(t.Read.Contains)]))];
    }

    private static readonly System.Text.RegularExpressions.Regex BareWord =
        new(@"^[A-Za-z_][A-Za-z_0-9]*$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Parses a column DEFAULT into an expression. In Access an **unquoted single word** is a LITERAL
    /// STRING (verified vs ACE: <c>DEFAULT Unknown</c> → "Unknown", <c>DEFAULT K</c> → "K" even when K is a
    /// column) — it is never a column reference. It is what the grammar reads it as only when that is a value: a
    /// constant — <c>Null</c> stores NULL, and <c>True</c>, <c>Yes</c>, <c>On</c>, <c>False</c>, <c>No</c> and
    /// <c>Off</c> store -1 and 0, as the column's type has them (verified vs ACE, into LONG, TEXT, YESNO, DATETIME and
    /// DOUBLE) — or the niladic <c>Now</c>. A bracketed <c>[X]</c> stays a column reference (rejected in a default); a
    /// quoted literal, function call, or compound expression parses normally. (A multi-word bare default is a syntax
    /// error at CREATE, matching ACE.) A subquery is refused: a default reads no table or query, and ACE refuses one.</summary>
    private Expression ParseDefaultExpression(string text)
    {
        string t = PropertyBlob.DefaultExpression(text);
        if (!BareWord.IsMatch(t))
        {
            Expression expression = _parser.ParseExpression(t);
            return ReadsTables(expression)
                ? throw new SqlParseException($"A default value cannot read a table or query: '{text}'.")
                : expression;
        }
        Expression? parsed;
        try { parsed = _parser.ParseExpression(t); }
        catch (SqlParseException) { parsed = null; }   // a word the grammar reserves is text too
        return parsed is LiteralExpression || parsed is ColumnReference c && ExpressionEvaluator.IsNiladicFunction(c)
            ? parsed
            : new LiteralExpression(t);
    }

    /// <summary>What a column's DEFAULT is worked out by, when it is declared and when a row takes it: no row, and the
    /// rules of ACE's expression service, which works out an expression stored on a column as it does a calculated
    /// column (<see cref="ExpressionEvaluator.Stored.RowOnly"/>).</summary>
    private ExpressionEvaluator DefaultEvaluator() => new(new EvalScope([], [], null), _scalarRunner,
        parameters: _parameters, stored: ExpressionEvaluator.Stored.RowOnly);

    /// <summary>Refuses a DEFAULT its column cannot take when it is declared, rather than when a row first needs it
    /// (verified vs ACE, for CREATE TABLE, ADD COLUMN and ALTER COLUMN alike: <c>DEFAULT 300</c>, <c>DEFAULT True</c>
    /// and <c>DEFAULT 'abc'</c> on a BYTE fail the statement, as <c>DEFAULT True</c> does on a GUID). It is converted
    /// as ALTER COLUMN converts a stored value — a Byte's range checked, where a write keeps the low byte — with a
    /// Boolean the Int16 it is everywhere. A Yes/No column's default is checked as an Integer (Int16), so one outside
    /// −32768..32767 fails the statement (verified vs ACE: <c>32768</c>, <c>CLng(70000)</c> and <c>#1/1/2000#</c> are
    /// refused, <c>1.5</c> and <c>'5'</c> accepted). A default that cannot be worked out here is left to the
    /// insert.</summary>
    private void CheckDefault(JetDataType type, string column, string defaultSql)
    {
        if (PropertyBlob.IsGenUniqueId(defaultSql))
            return;
        Expression expression;
        object? value;
        try
        {
            expression = ParseDefaultExpression(defaultSql);
            value = DefaultEvaluator().Evaluate(expression);
        }
        // A type mismatch fails the statement, as ACE's DDL refuses it (verified vs ACE: IIf('abc' <> False, 1, 0) and
        // IIf('5' = 5, 1, 0) in CREATE TABLE, ADD COLUMN and ALTER COLUMN alike).
#pragma warning disable CA1031 // any other default that cannot be evaluated when declared is evaluated, and refused, when a row takes it
        catch (Exception e) when (e is not InvalidCastException) { return; }
#pragma warning restore CA1031
        JetDataType checkAs = type == JetDataType.Boolean ? JetDataType.Int16 : type;
        // Whether it is a Currency is decided as the insert that applies it decides it (InsertNewRow). A default the type
        // cannot hold is refused in ACE's words (verified vs ACE, in CREATE TABLE, ADD COLUMN and ALTER COLUMN alike):
        // one past its range is "Overflow" — 300, -1, True, CCur(300), #1/1/2000# and 1E+300 on a BYTE, 70000 on a
        // SHORT, CDbl(3000000000) on a LONG — but a written whole number past a Long's range is "Type mismatch", on a
        // BYTE, a SHORT, a LONG and a Yes/No alike, as is text that is no number ('abc' on a BYTE, a LONG or a DATETIME).
        if (value is not null)
        {
            try
            {
                _ = SchemaEditor.ConvertValue(LibRed.Storage.Types.JetTypeCodec.NumberFromText(checkAs, value), checkAs, column,
                    currency: ExpressionEvaluator.IsCurrency(expression, [], _database.Catalog.Names));
            }
            catch (Exception e) when (e is InvalidCastException
                || e is InvalidOperationException { InnerException: OverflowException or FormatException or InvalidCastException })
            {
                throw new InvalidOperationException(
                    e.InnerException is OverflowException && value is not long ? "Overflow" : "Type mismatch", e);
            }
        }
    }

    /// <summary>Rejects an insert that leaves a NOT NULL (Required) column null after defaults are applied —
    /// matching Access, which raises "You must enter a value in the 'Table.Column' field." AutoNumber columns
    /// are exempt: they are assigned during the write, not supplied here. And one that gives a column whose
    /// AllowZeroLength is cleared a zero-length string, in ACE's words for it (measured). A Null in a row a cascade
    /// writes (<paramref name="cascaded"/>: ON DELETE SET NULL, or ON UPDATE CASCADE of a unique key set to Null) is
    /// refused in ACE's words for a cascade (both measured).</summary>
    private static void EnforceRequired(string table, IReadOnlyList<ColumnDef> columns, object?[] values, bool cascaded)
    {
        foreach (ColumnDef column in columns)
        {
            if (!column.IsNullable && !column.IsAutoNumber && values[column.Index] is null)
                throw new InvalidOperationException(cascaded
                    ? $"Cannot perform cascading operation. It would cause field '{table}.{column.Name}' to become Null, which is not allowed."
                    : $"You must enter a value in the '{table}.{column.Name}' field.");
            if (!column.AllowZeroLength && values[column.Index] is string { Length: 0 })
                throw new InvalidOperationException($"Field '{table}.{column.Name}' cannot be a zero-length string.");
        }
    }

    /// <summary>Rejects a row written against the table's CHECK constraints of <paramref name="kind"/>, or all of them
    /// (null). One holding a subquery is called once the row is written, so a subquery over the table sees it, one row
    /// at a time in the order the statement writes them; one without is called before the row is written, ahead of
    /// every index, as ACE refuses a row by its CHECK before a duplicate key or a missing parent (measured) — and for a
    /// deleted row all are called once it is gone, against a row whose every column is Null — as ACE does (all
    /// verified). A CHECK is violated only when its expression is explicitly FALSE; NULL/unknown passes. A row a
    /// cascade wrote is refused in ACE's words for a cascade, and an expression that cannot be evaluated — a division
    /// by zero, an overflow, a type mismatch — with ACE's error for that rather than the evaluator's own.
    /// <paramref name="written"/> is the row being written, null for a deleted one.</summary>
    private void EnforceCheckConstraints(TableDefinition definition, object?[] values, bool cascaded, WrittenRow? written,
        ExpressionEvaluator.Stored? kind = null, Action<Expression>? reading = null) =>
        Enforce(definition, values, cascaded,
            [.. definition.CheckConstraints.Where(c => kind is null || ParsedStored(c.Expression, null).Kind == kind)
                .Select(c => new StoredRule(c.Name, c.Name, definition.Name, null, c.Expression, null))], written, reading);

    /// <summary>Rejects a row written against a column's or the table's <c>ValidationRule</c>: on INSERT every column's,
    /// on UPDATE only those of the columns it writes, and the table's on both, in that order (all verified vs ACE). Called
    /// as Required is, before the row is written — so a rule refuses ahead of a foreign key, a duplicate key and a CHECK,
    /// and a refused row still uses up its AutoNumber — and never on DELETE. The rule sees the row as the columns store
    /// it (verified: <c>&gt; 1.5</c> on a Currency column refuses 1.50001, which it stores as 1.5). A rule is refused in
    /// its <c>ValidationText</c> where it has one; an error evaluating it is reported as a CHECK's, with no name.</summary>
    private void EnforceValidationRules(TableDefinition definition, object?[] values, IEnumerable<ColumnDef> columns, bool cascaded,
        WrittenRow written)
    {
        List<StoredRule> rules = [.. columns.Where(c => c.ValidationRule is not null).Select(c =>
            new StoredRule(c.ValidationRule!.TrimEnd('\0'), "", $"{definition.Name}.{c.Name}", c.ValidationText,
                c.ValidationRule.TrimEnd('\0'), c.Name))];
        if (definition.ValidationRule is { } table)
            rules.Add(new StoredRule(table.TrimEnd('\0'), "", definition.Name, definition.ValidationText, table.TrimEnd('\0'), null));
        if (rules.Count == 0) return;

        object?[] stored = (object?[])values.Clone();
        foreach (ColumnDef column in definition.Columns)
            if (stored[column.Index] is { } value && !column.IsCalculated
                && column.Type is not (JetDataType.Memo or JetDataType.Ole or JetDataType.Boolean or JetDataType.Complex))
                try
                {
                    stored[column.Index] = LibRed.Storage.Types.JetTypeCodec.Decode(column,
                        LibRed.Storage.Types.JetTypeCodec.Encode(column, value, _database.Format));
                }
                catch (Exception e) when (e is InvalidOperationException or InvalidCastException or OverflowException
                    or FormatException or NotSupportedException)
                {
                    // A value the column cannot store is the write's to refuse; the rule sees it as given.
                }
        Enforce(definition, stored, cascaded, rules, written);
    }

    /// <summary>A CHECK constraint or a <c>ValidationRule</c>: <paramref name="Name"/> is what a refusal names it by,
    /// <paramref name="Evaluating"/> what an error evaluating it does, <paramref name="SetFor"/> the table or
    /// <c>Table.Column</c> it is set for, <paramref name="Text"/> its <c>ValidationText</c>, and
    /// <paramref name="ImpliedColumn"/> the column a field rule may leave unwritten (see
    /// <see cref="ISqlParser.ParseExpression"/>).</summary>
    private readonly record struct StoredRule(string Name, string Evaluating, string SetFor, string? Text, string Expression, string? ImpliedColumn);

    /// <summary>The row a rule is checked against as it is written into <paramref name="Table"/>: an INSERT's, with
    /// <paramref name="Id"/> and <paramref name="Written"/> null, or an UPDATE's — the row at <paramref name="Id"/> and
    /// the columns it writes. It says where a calculated column's result comes from, which the row's values do not
    /// carry (see <see cref="ResultsOf"/>).</summary>
    private readonly record struct WrittenRow(Table Table, RowId? Id, IReadOnlySet<int>? Written);

    /// <summary>Rejects <paramref name="values"/> where a rule is explicitly FALSE; NULL/unknown passes. A row a cascade
    /// wrote is refused in ACE's words for a cascade, and an expression that cannot be evaluated — a division by zero, an
    /// overflow, a type mismatch, a calculated column it reads whose result is an error — with ACE's error for that
    /// rather than the evaluator's own (all verified). A calculated column a rule names holds its result for
    /// <paramref name="written"/>; a deleted row's (<paramref name="written"/> null) stays Null with the rest.
    /// <paramref name="reading"/> is handed each rule as it is about to be evaluated, to put into
    /// <paramref name="values"/> what the rule reads and the caller has not read yet: a failure of it is the rule's.</summary>
    private void Enforce(TableDefinition definition, object?[] values, bool cascaded, List<StoredRule> rules, WrittenRow? written,
        Action<Expression>? reading = null)
    {
        if (rules.Count == 0) return;
        // A runner of its own, not the statement's: that one keeps a subquery's answer once it has worked it out, as
        // a query can, and this statement has written rows since — a CHECK reading the table has to see them.
        // The row is named as ACE names it, by CheckConstraint.RowQualifier — not by the table's name, which inside a
        // subquery could be the subquery's own table.
        List<OutputColumn> row = OutputColumn.Of(CheckConstraint.RowQualifier, definition);
        var scope = new EvalScope(row, values, null);
        // The row's values with the calculated results the rules read so far, copied on the first: the caller's array
        // is the row being written, which carries no result for a calculated column and must not be handed one.
        object?[] seen = values;
        var computed = new HashSet<int>();
        CalculatedResults? results = written is { } writing ? ResultsOf(definition, values, writing) : null;
        var runner = new QueryExecutor(_database, parameters, _session);
        foreach (StoredRule rule in rules)
        {
            var (parsed, kind) = ParsedStored(rule.Expression, rule.ImpliedColumn);
            // A rule naming a column the table no longer has — renamed under it, which leaves its text as written — is
            // refused before it is evaluated, whatever the row holds (verified vs ACE, for a field's rule and a table's).
            if (kind == ExpressionEvaluator.Stored.RowOnly && MissingColumn(definition, parsed) is { } missing)
                throw new InvalidOperationException($"Could not find field '{missing}'.");
            object? holds;
            try
            {
                if (reading is not null)
                {
                    reading(parsed);
                    // What it read goes to the row the rule sees, where that is a copy holding calculated results.
                    if (!ReferenceEquals(seen, values))
                        for (int i = 0; i < values.Length; i++)
                            if (!computed.Contains(i)) seen[i] = values[i];
                }
                // Only the calculated columns this rule names, as each rule comes to be evaluated: ACE lets a row through
                // whose result is an error when no rule reads it (measured), and refuses it when one does.
                if (results is not null && definition.Columns.Any(c => c.IsCalculated && !computed.Contains(c.Index)))
                {
                    HashSet<string>? names = Planning.ColumnPruning.ReferencedNames(parsed, _database.Catalog.Names);
                    foreach (ColumnDef column in definition.Columns)
                        if (column.IsCalculated && !computed.Contains(column.Index) && (names is null || names.Contains(column.Name)))
                        {
                            if (ReferenceEquals(seen, values)) scope = new EvalScope(row, seen = (object?[])values.Clone(), null);
                            seen[column.Index] = results.Result(column);
                            computed.Add(column.Index);
                        }
                }
                holds = new ExpressionEvaluator(scope, runner, _parameters, _session, kind).Evaluate(parsed);
            }
            catch (Exception e) when (ExpressionEvaluator.IsExpressionError(e))
            {
                throw new InvalidOperationException($"Error evaluating {rule.Evaluating} CHECK constraint. {rule.Evaluating}", e);
            }
            if (holds is false)
                throw new InvalidOperationException(rule.Text is { } text
                    ? cascaded ? $"Cannot perform cascading operation:  '{text}'." : text
                    : cascaded
                        ? $"Cannot perform cascading operation. The value entered is prohibited by the validation rule '{rule.Name}' set for '{rule.SetFor}'."
                        : $"One or more values are prohibited by the validation rule '{rule.Name}' set for '{rule.SetFor}'. " +
                          "Enter a value that the expression for this field can accept.");
        }
    }

    /// <summary>The results a rule reads for the calculated columns of the row being
    /// <paramref name="written"/> — the ones the write leaves in the row. An INSERT computes every result, and an UPDATE
    /// one whose expression reads a column it writes (<see cref="CalculatedValue.ReferencedIndexes"/>); the result
    /// is worked out from <paramref name="values"/> as the write works it out, and read as the row stores it (measured: a
    /// Text result cut to 243 characters is 243 long to the rule). Any other result the UPDATE carries over
    /// verbatim, and the rule reads it as stored (measured: ACE refuses <c>SET B = 1</c> over a row whose stored result
    /// breaks the CHECK) — read from the row, since the statement need not have read it. A result that is an error, new
    /// or stored, throws, which the rule reports as an error evaluating it (measured, both).</summary>
    private CalculatedResults ResultsOf(TableDefinition definition, object?[] values, WrittenRow written) =>
        new(definition, values, _database.Collation, _database.Format, column =>
            written.Id is not { } id || written.Written is not { } columns
                || CalculatedValue.ReferencedIndexes(column, definition).Overlaps(columns)
                ? null
                : () => (written.Table.GetRow(id, written.Table.DecodeOnly([column.Index]))
                    ?? throw new InvalidOperationException($"Row {id} of '{written.Table.Name}' vanished while it was being checked."))[column.Index]);

    /// <summary>The first column a rule names that the table does not have, or null.</summary>
    private static string? MissingColumn(TableDefinition definition, Expression rule)
    {
        string? missing = null;
        _ = Planning.ColumnPruning.Walk(rule, node =>
        {
            if (missing is null && node is ColumnReference { Table: null } reference && definition.FindColumn(reference.Column) is null)
                missing = reference.Column;
            return missing is null;
        });
        return missing;
    }

    /// <summary>A CHECK's or a validation rule's text parsed, and which rules ACE compares in it by
    /// (<see cref="ExpressionEvaluator.Stored"/>): one holding a subquery is a query's, one without works out as a
    /// calculated column does. <paramref name="impliedColumn"/> is a field rule's column.</summary>
    private (Expression Parsed, ExpressionEvaluator.Stored Kind) ParsedStored(string expression, string? impliedColumn)
    {
        if (!_checkExpressions.TryGetValue((expression, impliedColumn), out var check))
        {
            Expression parsed = _parser.ParseExpression(expression, impliedColumn);
            _checkExpressions[(expression, impliedColumn)] = check =
                (parsed, ReadsTables(parsed) ? ExpressionEvaluator.Stored.ReadsTables : ExpressionEvaluator.Stored.RowOnly);
        }
        return check;
    }

    /// <summary>Whether an expression holds a subquery, and so reads a table: a default may not, and a CHECK that does
    /// is worked out as a query.</summary>
    private static bool ReadsTables(Expression expression)
    {
        bool reads = false;
        _ = Planning.ColumnPruning.Walk(expression, node => !(reads |= node is ScalarSubquery or ExistsExpression or InSubqueryExpression));
        return reads;
    }

    /// <summary>The relationship a parsed foreign key creates, for CREATE TABLE and ALTER TABLE alike. A
    /// <c>REFERENCES table</c> with no column list names only its child columns; the table creator resolves it to the
    /// parent's primary key.</summary>
    private static RelationshipSpec ToRelationshipSpec(ForeignKeyConstraint fk) => new(
        Name: fk.Name ?? DefaultRelationshipName(),
        ReferencedTable: fk.ReferencedTable,
        Columns: fk.ReferencedColumns.Count == 0
            ? RelationshipSpec.ChildColumnsOnly(fk.Columns)
            : RelationshipSpec.PairColumns(fk.ReferencedTable, fk.Columns, fk.ReferencedColumns),
        IsEnforced: true,
        CascadeUpdate: fk.OnUpdate == ReferentialAction.Cascade,
        CascadeDelete: fk.OnDelete == ReferentialAction.Cascade,
        NoIndex: fk.NoIndex,
        DeleteSetNull: fk.OnDelete == ReferentialAction.SetNull,
        UpdateSetNull: fk.OnUpdate == ReferentialAction.SetNull,
        ReferencesPrimaryKey: fk.ReferencedColumns.Count == 0,
        DeclaredAfter: fk.DeclaredAfter);

    /// <summary>The name ACE gives an unnamed foreign key (measured): "Rel_" and the first three groups of a fresh GUID,
    /// upper-case, underscores for the dashes, e.g. <c>Rel_6CF170F8_F50A_4F5C</c>.</summary>
    private static string DefaultRelationshipName() =>
        "Rel_" + Guid.NewGuid().ToString("D").ToUpperInvariant()[..18].Replace('-', '_');

    /// <summary>
    /// Rejects an insert whose foreign-key columns reference a non-existent parent row. NULL handling follows
    /// ACE's **MATCH FULL** rule (verified vs ACE, and unlike SQL Server's MATCH SIMPLE): a composite FK is
    /// skipped only when **every** column is null; a **partial** null (some null, some not) needs a parent null in
    /// the same columns. Only enforced relationships (grbit without "don't enforce") are checked.
    /// The row is checked against the relationships called <paramref name="relationship"/>, the one whose index the
    /// row's key is about to go into; the refusal is returned, null when the row stands. <paramref name="set"/> is the
    /// columns an UPDATE sets, null for an INSERT's row.
    /// </summary>
    private string? EnforceReferentialIntegrity(string childTable, object?[] values, string relationship, HashSet<int>? set = null)
    {
        foreach (ForeignKey fk in ForeignKeysOf(childTable))
        {
            if (!_database.Catalog.Names.Equals(fk.Name, relationship)) continue;
            RelationshipEnds ends = EndsOf(fk);
            // All FK columns null → the FK is not applied to this row.
            object?[] target = [.. ends.ChildColumns.Select(c => values[c])];
            if (target.All(v => v is null)) continue;

            // A **self-referencing** FK: a row that points at its own key (the root of a
            // required self-ref, e.g. Inverse1Id = Id) satisfies the FK even though it isn't on disk yet — the
            // parent scan runs before the insert. Access allows this (EF's ComplexNavigations seed relies on it).
            // An updated row whose key is not set is on disk under it, and is looked up like any other parent.
            if (_database.Catalog.Names.Equals(fk.ReferencedTable, childTable)
                && (set is null || ends.ParentColumns.Any(set.Contains))
                && KeyEquals(values, ends.ParentColumns, target))
                continue;

            if (!ParentRowExists(ends, target))
                return $"{(set is not null ? "UPDATE of" : "INSERT into")} '{childTable}' violates foreign key '{fk.Name}': "
                    + $"no matching row in '{fk.ReferencedTable}'.";

            // Inside a transaction, finding the parent now writes no page, so the commit's page-conflict check cannot
            // see that this row depends on it. The condition is re-checked when this transaction commits, once per
            // relationship and key however many rows relied on it.
            DependOnRelationship(fk, target,
                $"Transaction conflict on foreign key '{fk.Name}': the row in '{fk.ReferencedTable}' that "
                + $"'{childTable}' was checked against no longer exists.");
        }
        return null;
    }

    /// <summary>
    /// Makes the transaction's commit re-check that no row of <paramref name="fk"/>'s child table holds
    /// <paramref name="key"/> without a parent row holding it too. Both ends of a relationship need it, because
    /// each end's check reads a row the other end's transaction can change and reading writes no page: a child
    /// write found its parent, or a parent delete or key change found no children, and a concurrent transaction
    /// can commit the opposite write in between. The condition is the same from either end, so it is held once per
    /// relationship and key however many rows relied on it. A child null in every column needs no parent, so nothing
    /// depends on such a key.
    /// </summary>
    private void DependOnRelationship(ForeignKey fk, object?[] key, string conflict)
    {
        if (key.All(k => k is null)) return;
        var dependency = new ForeignKeyDependency(
            IdentityOf(fk) ?? throw new InvalidOperationException(
                $"Relationship '{fk.Name}' names a table or column that does not exist."),
            key);
        _database.DependOn(() => ForeignKeyDependencyHolds(dependency), conflict, key: dependency);
    }

    /// <summary>
    /// Whether the parent a transaction's write relied on is still there, or no longer needed. It is needed only
    /// while the relationship survives and a child row still holds the key: later statements may delete the child,
    /// move its key, cascade it, or drop the relationship. The relationship is found by name and is the same one
    /// only while it joins the same tables over the same columns, whatever they are called by now. The parent is
    /// looked for first, since it is almost always still there.
    /// </summary>
    private bool ForeignKeyDependencyHolds(ForeignKeyDependency dependency)
    {
        if (CurrentRelationship(dependency.Relationship) is not { } relationship) return true;
        RelationshipEnds ends = Ends(relationship); // as the catalog holds them now, not when the write was made
        return ParentRowExists(ends, dependency.Key)
            || !RowsHoldingKey(ends.Child, ends.ChildColumns, dependency.Key).Any();
    }

    /// <summary>The enforced relationship <paramref name="identity"/> identifies, as the catalog holds it now; null
    /// once it has been dropped.</summary>
    private ForeignKey? CurrentRelationship(RelationshipIdentity identity) =>
        _database.Catalog.RelationshipsNamed(identity.Name).FirstOrDefault(r => r.IsEnforced && identity.Equals(Identify(r)));

    /// <summary>A relationship's two tables, and the positions its columns occupy in each one's rows.</summary>
    private sealed record RelationshipEnds(Table Child, int[] ChildColumns, Table Parent, int[] ParentColumns);

    /// <summary>The relationship's two ends as the catalog holds them now.</summary>
    private RelationshipEnds Ends(ForeignKey fk)
    {
        Table child = _database.OpenReferenced(fk.Table);
        Table parent = _database.OpenReferenced(fk.ReferencedTable);
        return new RelationshipEnds(
            child, [.. fk.Columns.Select(c => child.Definition.RequireColumn(c.Column).Index)],
            parent, [.. fk.Columns.Select(c => parent.Definition.RequireColumn(c.ReferencedColumn).Index)]);
    }

    /// <summary><see cref="Ends"/>, once per relationship per statement — what every row the statement writes
    /// checks against. A commit-time check resolves them afresh, since later statements may have changed them.</summary>
    private RelationshipEnds EndsOf(ForeignKey fk)
    {
        if (!_ends.TryGetValue(fk, out RelationshipEnds? ends))
            _ends[fk] = ends = Ends(fk);
        return ends;
    }

    /// <summary>A relationship as the file identifies it rather than by its names: the definition pages of the
    /// tables it joins and the ids of its columns, which renaming a table or a column leaves alone. Null when one
    /// of them no longer exists.</summary>
    private RelationshipIdentity? Identify(ForeignKey fk)
    {
        if (_database.Catalog.FindTable(fk.Table) is not { } child
            || _database.Catalog.FindTable(fk.ReferencedTable) is not { } parent)
            return null;
        var childColumns = new int[fk.Columns.Count];
        var parentColumns = new int[fk.Columns.Count];
        for (int i = 0; i < fk.Columns.Count; i++)
        {
            if (child.FindColumn(fk.Columns[i].Column) is not { } childColumn
                || parent.FindColumn(fk.Columns[i].ReferencedColumn) is not { } parentColumn)
                return null;
            childColumns[i] = childColumn.ColumnId;
            parentColumns[i] = parentColumn.ColumnId;
        }
        return new RelationshipIdentity(fk.Name, child.DefinitionPage, parent.DefinitionPage, childColumns, parentColumns,
            _database.Catalog.Names);
    }

    /// <summary>A relationship's name, and what it joins as <see cref="Identify"/> finds it: equal only for the same
    /// relationship, so one dropped and added again under its name over other columns is another. Names compare, and
    /// hash, by <paramref name="Names"/>, the catalog's <see cref="JetCatalog.Names"/>.</summary>
    private sealed record RelationshipIdentity(
        string Name, int ChildTable, int ParentTable, int[] ChildColumns, int[] ParentColumns, IEqualityComparer<string> Names)
    {
        public bool Equals(RelationshipIdentity? other) => other is not null
            && Names.Equals(Name, other.Name)
            && ChildTable == other.ChildTable && ParentTable == other.ParentTable
            && ChildColumns.AsSpan().SequenceEqual(other.ChildColumns)
            && ParentColumns.AsSpan().SequenceEqual(other.ParentColumns);

        public override int GetHashCode() => HashCode.Combine(Names.GetHashCode(Name), ChildTable, ParentTable);
    }

    /// <summary>A parent a transaction's write relied on: the relationship, and the key it was checked for. Equal
    /// values are one dependency, which is what lets the channel hold it once.</summary>
    private sealed record ForeignKeyDependency(RelationshipIdentity Relationship, object?[] Key)
    {
        public bool Equals(ForeignKeyDependency? other) => other is not null
            && Relationship.Equals(other.Relationship)
            && System.Collections.StructuralComparisons.StructuralEqualityComparer.Equals(Key, other.Key);

        public override int GetHashCode() => HashCode.Combine(
            Relationship, System.Collections.StructuralComparisons.StructuralEqualityComparer.GetHashCode(Key));
    }

    /// <summary>Whether a parent row holds the key a child row references.</summary>
    private bool ParentRowExists(RelationshipEnds ends, object?[] key) =>
        RowsHoldingKey(ends.Parent, ends.ParentColumns, key).Any();

    /// <summary>The rows of <paramref name="table"/> whose <paramref name="columns"/> hold <paramref name="key"/>
    /// on <see cref="KeyEquals"/>'s terms, read in full: seeked through an index on those columns when the key
    /// can be sought (every value in its column's kind, as a query's <c>column = value</c> seek requires), else
    /// scanned. A relationship's parent side always has one — its referenced columns are a primary or unique
    /// key — so the check every child INSERT makes, which scanned the whole parent table, is a seek.</summary>
    private IEnumerable<(RowId Id, object?[] Values)> RowsHoldingKey(Table table, int[] columns, object?[] key)
    {
        bool Holds(object?[] values) => KeyEquals(values, columns, key);

        var seekKey = new object?[key.Length];
        for (int i = 0; i < key.Length; i++)
        {
            ColumnDef column = table.Definition.Columns.First(c => c.Index == columns[i]);
            switch (ExpressionEvaluator.TryGetSeekKey(column, new LiteralExpression(key[i]), key[i], bound: false, out seekKey[i]))
            {
                case ExpressionEvaluator.SeekKey.OtherKind:
                    return table.RowsWhere(columns, Holds);
                case ExpressionEvaluator.SeekKey.None:
                    return [];   // a value its column cannot hold is in no row
            }
        }

        return table.RowsWithKey(columns, seekKey, Holds);
    }

    /// <summary>The enforced relationships for which <paramref name="parentTable"/> is the referenced
    /// (parent) side — i.e. those whose child rows a delete/key-update of a parent row must handle.</summary>
    private ForeignKey[] ChildRelationshipsOf(string parentTable)
    {
        if (!_referencesTo.TryGetValue(parentTable, out ForeignKey[]? found))
            _referencesTo[parentTable] = found = [.. _database.Catalog.ReferencesTo(parentTable).Where(r => r.IsEnforced)];
        return found;
    }

    /// <summary>The enforced relationships <paramref name="childTable"/> holds the foreign key of.</summary>
    private ForeignKey[] ForeignKeysOf(string childTable)
    {
        if (!_foreignKeysOf.TryGetValue(childTable, out ForeignKey[]? found))
            _foreignKeysOf[childTable] = found = [.. _database.Catalog.ForeignKeysOf(childTable).Where(f => f.IsEnforced)];
        return found;
    }

    /// <summary><see cref="Identify"/>, once per relationship per statement.</summary>
    private RelationshipIdentity? IdentityOf(ForeignKey fk)
    {
        if (!_identities.TryGetValue(fk, out RelationshipIdentity? identity))
            _identities[fk] = identity = Identify(fk);
        return identity;
    }

    /// <summary>ACE's refusal to delete a parent row, or change its key, while a child row still holds it.</summary>
    private static InvalidOperationException RelatedRecords(ForeignKey fk) =>
        new($"The record cannot be deleted or changed because table '{fk.Table}' includes related records.");

    /// <summary>ACE's refusal when that parent row was reached by a cascade rather than named by the statement.</summary>
    private static InvalidOperationException CascadingRelatedRecords(ForeignKey fk) =>
        new($"Cannot perform cascading operation. Since related records exist in table '{fk.Table}', "
            + "referential integrity rules would be violated.");

    /// <summary>Child rows whose FK columns equal <paramref name="key"/>, a Null equal to a Null (verified vs ACE).</summary>
    private List<(RowId Id, object?[] Values)> FindChildRows(RelationshipEnds ends, object?[] key)
    {
        ends.Child.BeginChildSearch();
        // Seeked where the child has an index on its key (ACE gives an enforced relationship one), else found by
        // a scan of the key; a match is read whole either way, because the cascade rewrites or deletes it.
        return [.. RowsHoldingKey(ends.Child, ends.ChildColumns, key)];
    }

    /// <summary>
    /// Deletes the given root rows and everything ON DELETE CASCADE reaches from them, applying SET NULL and
    /// NO ACTION as it goes, in the sequence ACE does (measured): the roots in the order found, and for each row its
    /// relationships in order — a CASCADE reaching the children then and there, depth first, a SET NULL nulling
    /// them, a NO ACTION refusing while a child not yet deleted holds the row. So a row never holds itself, a child a
    /// rule earlier in the statement detached is not cascaded to, and a root a cascade deleted earlier makes the scan
    /// fail with "Record is deleted." when it reaches it — a DELETE with no WHERE included, unless it empties the
    /// table in one go instead (see <see cref="Delete"/>). The walk is an explicit worklist, so a deep chain cannot
    /// overflow the call stack, and each row is visited once, so a cycle ends. Each row is deleted as the walk reaches
    /// it, before its relationships are looked at — a parent row, its children, the next parent row, its children, as
    /// ACE deletes them (measured) — so a refusal takes the statement back with the rows of the roots before it
    /// counted, and the index entries of the row it was refused at removed, as ACE's does (measured); SET NULL's
    /// writes go back with the statement, as ACE's do.
    /// </summary>
    private void CascadeDelete(Table rootTable, IEnumerable<(RowId Id, object?[] Values)> roots)
    {
        var deleted = new HashSet<(string Table, RowId Id)>();
        var stack = new Stack<IEnumerator<(Table, RowId, object?[])>>();

        foreach (var (id, values) in roots)
        {
            if (deleted.Contains((rootTable.Name, id))) throw new InvalidOperationException(JetUserRegistration.RecordDeletedMessage);
            Begin(rootTable, id, values, cascaded: false);
            while (stack.Count > 0)
            {
                IEnumerator<(Table, RowId, object?[])> children = stack.Peek();
                if (children.MoveNext())
                {
                    var (table, cid, cvals) = children.Current;
                    Begin(table, cid, cvals, cascaded: true);
                }
                else
                    stack.Pop();
            }
        }

        _database.AcceptCounters();

        void Begin(Table table, RowId id, object?[] values, bool cascaded)
        {
            if (!cascaded) _database.AcceptCounters();   // the rows before it stand, as an INSERT's do (InsertNewRow)
            deleted.Add((table.Name, id));
            table.Delete(id);
            EnforceCheckConstraints(table.Definition, new object?[table.Definition.Columns.Count], cascaded, written: null);
            stack.Push(ApplyDeleteRules(table.Name, values, deleted, cascaded).GetEnumerator());
        }
    }

    /// <summary>Applies each enforced relationship's ON DELETE action to a parent row being deleted, relationship by
    /// relationship: CASCADE yields its children not yet deleted that still hold the row, one at a time, for
    /// <see cref="CascadeDelete"/> to delete (cascade and all) before this goes on; SET NULL nulls the children's FK
    /// columns; NO ACTION refuses if a child not yet deleted holds the row — in ACE's words for a cascade when a
    /// cascade reached the row (<paramref name="cascaded"/>).</summary>
    private IEnumerable<(Table, RowId, object?[])> ApplyDeleteRules(string parentTable, object?[] parentValues,
        HashSet<(string Table, RowId Id)> deleted, bool cascaded)
    {
        foreach (ForeignKey fk in ChildRelationshipsOf(parentTable))
        {
            RelationshipEnds ends = EndsOf(fk);
            object?[] key = [.. ends.ParentColumns.Select(c => parentValues[c])];
            DependOnRelationship(fk, key,
                $"Transaction conflict on foreign key '{fk.Name}': a row in '{fk.Table}' was added for the row "
                + $"of '{fk.ReferencedTable}' this transaction deleted.");
            var children = FindChildRows(ends, key);
            if (children.Count == 0) continue;

            if (fk.CascadeDelete)
            {
                // In the order found — the order ACE deletes them in (measured, whole-file diff: a parent's two
                // children left the leaf and the data page holding the second one's bytes, where the reverse leaves
                // the first's). Each is read again when its turn comes: the cascade under an earlier one may have
                // nulled its key, and then ACE leaves it (measured).
                foreach (var (cid, _) in children)
                    if (!deleted.Contains((ends.Child.Name, cid))
                        && ends.Child.GetRow(cid) is { } current && KeyEquals(current, ends.ChildColumns, key))
                        yield return (ends.Child, cid, current);
            }
            else if (fk.DeleteSetNull)
            {
                // A child the statement has already deleted is left alone; one it is still to reach is nulled, as ACE
                // nulls it (measured: a required column refuses the statement).
                foreach (var (cid, cvals) in children)
                    if (!deleted.Contains((ends.Child.Name, cid)))
                        SetChildKey(ends, cid, cvals, newKey: null);
            }
            else if (children.Any(c => !deleted.Contains((ends.Child.Name, c.Id))))
                throw cascaded ? CascadingRelatedRecords(fk) : RelatedRecords(fk);
        }
    }

    /// <summary>Applies each enforced relationship's ON UPDATE action when a parent row's referenced key
    /// changes: CASCADE rewrites the children's FK to the new key; NO ACTION rejects if any child exists.
    /// (Jet has no ON UPDATE SET NULL.)</summary>
    /// <remarks><c>stillToWrite</c> carries the rows a running UPDATE has yet to write: a cascade onto one of
    /// them changes the values that write will carry instead of writing the row here (see SetChildKey).</remarks>
    private void CascadeParentKeyUpdate(Table parent, RowId id, object?[] oldValues, object?[] newValues, IReadOnlySet<int> written,
        Dictionary<(int Tdef, RowId Id), WaitingRow>? stillToWrite = null)
    {
        foreach (ForeignKey fk in ChildRelationshipsOf(parent.Name))
        {
            RelationshipEnds ends = EndsOf(fk);
            object?[] oldKey = [.. ends.ParentColumns.Select(c => oldValues[c])];
            object?[] newKey = [.. ends.ParentColumns.Select(c => newValues[c])];
            // Written, not changed: ACE holds a parent to its children for a key given the value it already had (verified).
            if (!ends.ParentColumns.Any(written.Contains)) continue;
            DependOnRelationship(fk, oldKey,
                $"Transaction conflict on foreign key '{fk.Name}': a row in '{fk.Table}' was added for the key of "
                + $"'{fk.ReferencedTable}' this transaction changed.");
            var children = FindChildRows(ends, oldKey);
            // A row of the table itself that the statement gives an all-Null foreign key references nothing, its own old
            // key included (verified vs ACE: over a row Null in both, SET A = 21, X = NULL is taken and leaves X Null, where
            // SET A = 21 is refused, or cascades to X).
            if (oldKey.All(k => k is null) && ends.Child.Definition.DefinitionPage == parent.Definition.DefinitionPage
                && ends.ChildColumns.Any(written.Contains))
                children.RemoveAll(c => c.Id.Equals(id));
            if (children.Count == 0) continue;

            if (fk.CascadeUpdate)
                foreach (var (cid, cvals) in children) SetChildKey(ends, cid, cvals, newKey, stillToWrite);
            else
                throw RelatedRecords(fk);
        }
    }

    /// <summary>Whether <paramref name="values"/> holds <paramref name="key"/> — through
    /// <paramref name="columns"/> when the values are a whole row the key sits in columns of, position for
    /// position when they are a key already.</summary>
    /// <remarks>Compared on the evaluator's terms rather than the CLR's, so referential integrity reaches the
    /// same rows a query predicate over the same key would: a LONG 1 and a DOUBLE 1.0 are one key, and text is
    /// compared in the database's collation.</remarks>
    private bool KeyEquals(object?[] values, int[]? columns, object?[] key)
    {
        for (int i = 0; i < key.Length; i++)
            if (ExpressionEvaluator.CompareForSort(values[columns is null ? i : columns[i]], key[i], _scalarRunner.TextComparer) != 0)
                return false;
        return true;
    }

    /// <summary>A row a running UPDATE has yet to write: the values it will write, the columns of them its SETs give, and the
    /// row as cascades have left it meanwhile, which starts as it is stored. <paramref name="assign"/> works the SETs that
    /// read the given columns out again over such a row, into the values — as ACE does, whose SET reads the row when its turn
    /// comes (verified) — or is null where the row's values come from several joined rows, and a cascaded key goes straight
    /// into them.</summary>
    private sealed class WaitingRow(object?[] stored, object?[] values, List<int> assigned,
        Action<object?[], object?[], int[]>? assign)
    {
        public object?[] Current { get; private set; } = stored;

        /// <summary>Gives the row the <paramref name="columns"/> of <paramref name="cascaded"/>.</summary>
        public void Take(int[] columns, object?[] cascaded)
        {
            object?[] before = Current;
            Current = (object?[])before.Clone();
            foreach (int column in columns)
            {
                Current[column] = cascaded[column];
                if (!Equals(cascaded[column], before[column]) && (assign is null || !assigned.Contains(column)))
                    values[column] = cascaded[column];
            }
            assign?.Invoke(Current, values, columns);
        }
    }

    /// <summary>Rewrites a child row's FK columns to <paramref name="newKey"/> (or NULL for SET NULL).</summary>
    private void SetChildKey(RelationshipEnds ends, RowId childId, object?[] childValues, object?[]? newKey,
        Dictionary<(int Tdef, RowId Id), WaitingRow>? stillToWrite = null)
    {
        var newValues = (object?[])childValues.Clone();
        for (int i = 0; i < ends.ChildColumns.Length; i++)
            newValues[ends.ChildColumns[i]] = newKey?[i];

        // A child row the running statement has yet to write itself: hand it the new key and let its own write
        // carry it, so the row it writes and the index entries it moves both hold the cascaded value. Writing
        // here as well would be undone by that write — it was built before this cascade ran — while the index
        // entry moved here would keep the new key, which is a row disagreeing with its own index. It was found by the key
        // it is stored with, which an earlier cascade of this statement may have taken it off.
        if (stillToWrite?.TryGetValue((ends.Child.Definition.DefinitionPage, childId), out WaitingRow? waiting) == true)
        {
            if (KeyEquals(waiting.Current, ends.ChildColumns, [.. ends.ChildColumns.Select(c => childValues[c])]))
                waiting.Take(ends.ChildColumns, newValues);
            return;
        }

        // A cascade rewrites a row, so it owes the row everything an UPDATE of it does — and the same code does it.
        UpdateRow(ends.Child, childId, childValues, newValues, stillToWrite, cascaded: true);
    }

    /// <summary>
    /// Rewrites one row whose values <paramref name="values"/> now hold — an UPDATE's own row, or a child a cascade
    /// reaches — after checking it against every rule an updated row is held to, then applies the ON UPDATE rules
    /// of any relationship whose key it changed. The one place a row is rewritten: a cascaded row is checked
    /// exactly as a directly updated one, and a cascade that changes a key others reference carries on down.
    /// <paramref name="cascaded"/> says a cascade is writing it, which ACE words a refused CHECK or Required column
    /// differently for. <paramref name="assigned"/> are the columns an UPDATE's SET names, in its order; null for a
    /// cascade, which writes the key columns it changes. ACE holds a column the SET names, given the value it has, to
    /// everything a changed one is held to — the row is written, held to its declared width, a foreign key is
    /// checked, a referenced key's ON UPDATE rule applies (verified: <c>SET Id = Id</c> of a parent with a related row
    /// and no cascade is refused; <c>SET V = V</c> is refused where a DEFAULT stored V past its BIGBINARY width).
    /// </summary>
    private void UpdateRow(Table table, RowId id, object?[] original, object?[] values,
        Dictionary<(int Tdef, RowId Id), WaitingRow>? stillToWrite, bool cascaded, List<int>? assigned = null)
    {
        // A Null written to a Yes/No column is the False its row stores (verified vs ACE, a required column
        // included), and every rule below sees that — as an inserted row's do, from RowInserter.
        LibRed.Storage.RowInserter.NullFlagsAsFalse(table.Definition, values);

        var changed = new HashSet<int>(assigned ?? []);
        for (int i = 0; i < values.Length; i++)
            if (!Equals(original[i], values[i])) changed.Add(i);
        if (changed.Count == 0)
        {
            stillToWrite?.Remove((table.Definition.DefinitionPage, id));
            return; // unchanged after all
        }

        // The rules an updated row is held to, checked as an inserted row's are: once its written long values are on
        // their pages, before it is rewritten — the pages a refused row took stay held for the session (measured).
        void Validate(object?[] row)
        {
            // UPDATE holds the columns it writes to the Required/NOT NULL rule INSERT holds a row to, before any
            // referential action, row rewrite, or index mutation occurs. A Null a column held before it was made NOT NULL
            // stands until the column is written (verified vs ACE: SET ID = ID passes over it, SET A = A is refused).
            IReadOnlyList<ColumnDef> writtenColumns = [.. table.Definition.Columns.Where(c => changed.Contains(c.Index))];
            EnforceRequired(table.Name, writtenColumns, row, cascaded);
            EnforceValidationRules(table.Definition, row, writtenColumns, cascaded, new WrittenRow(table, id, changed));

            // A changed primary-key or WITH DISALLOW NULL column must not become Null, the insert rule.
            foreach (IndexDef index in table.Definition.Indexes
                .Where(i => (i.IsPrimaryKey || i.Required) && IndexTree.HoldsAny(i, changed)))
                if (IndexTree.NullKeyColumn(index, row) is { } nullColumn)
                {
                    _database.AcceptCounters();   // ACE has counted the key moves by now and the refusal keeps them
                    throw new InvalidOperationException(
                        $"Index or primary key cannot contain a Null value: column '{nullColumn.Name}' of "
                        + $"'{table.Name}' is Null, and index '{index.Name}' does not allow it.");
                }

            // A CHECK with no subquery, ahead of every index (EnforceCheckConstraints).
            EnforceCheckConstraints(table.Definition, row, cascaded, new WrittenRow(table, id, changed),
                ExpressionEvaluator.Stored.RowOnly, ReadForCheck);
        }

        // A long value a CHECK names that the statement neither set nor read (CompleteRows) is read as that CHECK is
        // evaluated, as ACE reads it: refused by another user's lock, the error is the CHECK's, naming it (measured,
        // locking.md §6.5).
        void ReadForCheck(Expression rule)
        {
            ColumnDef[] without = [.. table.Definition.Columns.Where(c => c.Type is JetDataType.Memo or JetDataType.Ole
                && !c.IsCalculated && values[c.Index] is null && !changed.Contains(c.Index))];
            if (without.Length == 0) return;
            HashSet<string>? names = Planning.ColumnPruning.ReferencedNames(rule, _database.Catalog.Names);
            int[] unread = [.. without.Where(c => names?.Contains(c.Name) != false).Select(c => c.Index)];
            if (unread.Length == 0 || table.GetRow(id, table.DecodeOnly(unread)) is not { } read) return;
            foreach (int column in unread) values[column] = read[column];
        }

        // A unique key set must not collide with another row's, which the table asks its index as the row's entry
        // moves (Table.Update). Child side: a foreign key with a column set must still reference an existing parent
        // (like an insert), which is looked up as the row is written.
        table.Update(id, values, changed, assigned, Validate, ForeignKeysOf(table.Name).Length == 0 ? null
            : (row, relationship) => EnforceReferentialIntegrity(table.Name, row, relationship.Name, changed));
        stillToWrite?.Remove((table.Definition.DefinitionPage, id));

        // The updated row must still satisfy every CHECK constraint that holds a subquery.
        EnforceCheckConstraints(table.Definition, values, cascaded, new WrittenRow(table, id, changed),
            ExpressionEvaluator.Stored.ReadsTables, ReadForCheck);

        // Parent side, once the row holds its new key: a changed referenced-key column triggers each relationship's
        // ON UPDATE action (CASCADE rewrites the children, NO ACTION rejects if any exist). After the write, so a
        // cascaded child's own foreign-key check finds the new key — and a row referencing itself is found as its
        // own child and rewritten like any other.
        CascadeParentKeyUpdate(table, id, original, values, changed, stillToWrite);
    }

    private int ExecuteCreateIndex(CreateIndexStatement statement)
    {
        _database.CreateIndex(
            statement.Table,
            statement.Name,
            statement.Columns,
            isUnique: statement.IsUnique,
            isPrimary: statement.WithOption == IndexWithOption.Primary,
            disallowNull: statement.WithOption == IndexWithOption.DisallowNull,
            ignoreNulls: statement.WithOption == IndexWithOption.IgnoreNull);
        return 0;
    }

    private int ExecuteCreateView(CreateViewStatement statement)
    {
        // CREATE VIEW drops a leading space from the name, where every other route refuses one (verified vs ACE).
        _database.CreateView(statement.Name.TrimStart(' '), BuildViewSpec(NamedColumns(statement)));
        return 0;
    }

    /// <summary>
    /// The view's definition with its column list applied, as ACE stores one (verified): each output column row takes
    /// its name in turn as its alias, in place of any the select list gives it, and a <c>*</c> is written out as the
    /// columns it stands for, each qualified by its source (<c>Shippers.ShipperID AS A</c>). A list naming more or
    /// fewer columns than the query returns is refused, a <c>*</c> counted as its columns.
    /// </summary>
    private ViewDefinition NamedColumns(CreateViewStatement statement)
    {
        ViewDefinition definition = statement.Definition;
        if (statement.Columns.Count == 0)
            return definition;

        IReadOnlyList<OutputColumn> outputs = new QueryExecutor(_database, null, _session, describing: true)
            .DescribeQuery(QueryPlanner.PlanStatement(statement.Query, _database));
        List<OutputColumn> named = QueryExecutor.DerivedColumns(outputs, statement.Name, statement.Columns);

        bool star = definition.AllFields || definition.Columns.Any(c => c.Expression.EndsWith(".*", StringComparison.Ordinal));
        if (!star)
            return definition with { Columns = [.. definition.Columns.Select((c, i) => c with { Alias = named[i].Name })] };
        if (definition.Columns.Any(c => !c.Expression.EndsWith(".*", StringComparison.Ordinal)))
            throw new NotSupportedException("A view's column list cannot yet name the columns of a * beside other select-list items.");
        return definition with
        {
            AllFields = false,
            Columns = [.. outputs.Select((c, i) => new ViewColumn(
                c.Qualifier is { } qualifier
                    ? $"{LibRed.Storage.Calculated.CalculatedExpression.Bracketed(qualifier)}.{LibRed.Storage.Calculated.CalculatedExpression.Bracketed(c.Name)}"
                    : LibRed.Storage.Calculated.CalculatedExpression.Bracketed(c.Name),
                named[i].Name))],
        };
    }

    private int ExecuteCreateProcedure(CreateProcedureStatement statement)
    {
        // A procedure is a parameterized stored query: a view spec plus a parameter row per declared
        // parameter (name + Jet type code, resolved from the declared Access type name).
        //
        // A parameter declares no storage, so its type neither raises the file nor is refused by it: ACE stores a
        // BIGINT or DATETIME2 parameter on an ACE 12 file with its type, and the version byte stays 0x02 (verified).
        _database.CreateView(
            statement.Name,
            BuildViewSpec(statement.Definition) with { Parameters = BuildParameterSpecs(statement.Parameters) });
        return 0;
    }

    /// <summary>The declared parameters of a stored query as the rows that hold them: each name with the Jet
    /// type code its declared Access type maps to. An action query declares them exactly as a SELECT does.</summary>
    private static List<ViewParameterSpec>? BuildParameterSpecs(IReadOnlyList<ProcedureParameter>? parameters) =>
        parameters is null or { Count: 0 }
            ? null
            : parameters
                .Select(p => new ViewParameterSpec(
                    p.Stored ?? p.Name,
                    // The declared size decides the type code as well as being stored: Text(50) is a Text
                    // parameter (code 10) where a bare Text is a memo (12), which is what ACE records.
                    (byte)AccessTypeMapper.ToColumnSpec(new ColumnDefinition(p.Name, p.TypeName, p.Size, p.Scale, false, false)).Type,
                    p.Size, p.Scale))
                .ToList();

    private int ExecuteAlterTable(AlterTableStatement statement) => statement.Action switch
    {
        // ADD CONSTRAINT … PRIMARY KEY (cols): a primary key is a unique, primary index named after the
        // constraint (verified vs ACE) — the same write path as CREATE INDEX … WITH PRIMARY.
        AddPrimaryKeyAction pk => AddPrimaryKey(statement.Table, pk),
        // ADD CONSTRAINT … UNIQUE (cols): a unique (non-primary) index named after the constraint — the same
        // write path as CREATE INDEX / ADD PRIMARY KEY, minus the primary flag.
        AddUniqueAction uq => AddUnique(statement.Table, uq),
        // ADD CONSTRAINT … CHECK (expr): persist the check to the table's LvProp; the engine then enforces it.
        AddCheckAction chk => AddCheck(statement.Table, chk),
        // ADD CONSTRAINT … FOREIGN KEY: add a relationship to the existing table (child index + parent
        // incoming block + MSysRelationships), the same write path as an inline CREATE TABLE foreign key.
        AddForeignKeyAction fk => AddForeignKey(statement.Table, fk.ForeignKey),
        // DROP CONSTRAINT name: drop a foreign key (relationship) by name. LibRed enforces FKs from
        // MSysRelationships, so removing those rows disables it.
        DropConstraintAction drop => DropConstraint(statement.Table, drop.Name),
        // ADD COLUMN: append the column's descriptor/name to the TDEF (existing rows read it as NULL).
        AddColumnAction add => AddColumn(statement.Table, add),
        // DROP COLUMN: a metadata-only TDEF edit (remove the descriptor + name, decrement ColumnCount).
        DropColumnAction dropCol => DropColumn(statement.Table, dropCol.Field),
        // ALTER COLUMN field type: change the column's declared type (a variable text/binary length change is a
        // descriptor edit; other storage-type changes need a full column rewrite and throw NotSupported).
        AlterColumnAction alterCol => AlterColumn(statement.Table, alterCol),
        // ALTER COLUMN … SET/DROP DEFAULT: an LvProp edit only — no type change, and DROP DEFAULT keeps NOT NULL.
        AlterColumnSetDefaultAction setDef => SetColumnDefault(statement.Table, setDef),
        AlterColumnDropDefaultAction dropDef => DropColumnDefault(statement.Table, dropDef),
        // RENAME { TO | COLUMN … TO | INDEX … TO }: provider DDL — Jet/ACE has no rename syntax at all (Access
        // renames through DAO/ADOX), so EFCore.Jet emits this as pseudo-SQL and intercepts it out-of-engine.
        // LibRed has no COM to delegate to, so it does the catalog/TDEF surgery itself.
        RenameTableAction rt => RenameTable(statement.Table, rt.NewName),
        RenameColumnAction rc => RenameColumn(statement.Table, rc.Field, rc.NewName),
        RenameIndexAction ri => RenameIndex(statement.Table, ri.Index, ri.NewName),
        // The remaining actions land in their own follow-up steps.
        _ => throw new NotSupportedException(
            $"ALTER TABLE {statement.Action.GetType().Name} is parsed but not executed yet."),
    };

    /// <summary>
    /// RENAME TO — renames the table itself. Behaviour measured against ACE (see <c>RenameFanOutProbeTest</c>):
    /// update the object's <c>MSysObjects.Name</c> and repoint <c>MSysRelationships</c>
    /// (<c>szObject</c>/<c>szReferencedObject</c>), which stores tables by name — ACE rewrites those, preserves
    /// the relationship's name and enforcement, and does <b>not</b> refuse the rename for a table in an enforced
    /// relationship. Indexes need no action: they ride along with the table and keep their own names.
    /// Stored queries/views are deliberately left dangling — ACE does not rewrite <c>MSysQueries</c> (Name
    /// AutoCorrect is an Access application feature, not an engine one), so a view naming the old table breaks.
    /// Match that rather than "fixing" it, or LibRed and Jet diverge on the same migration.
    /// </summary>
    private int RenameTable(string table, string newName)
    {
        if (!_database.RenameTable(table, newName))
            throw new InvalidOperationException($"ALTER TABLE '{table}' RENAME TO '{newName}': the table was not found.");
        return 0;
    }

    /// <summary>
    /// RENAME COLUMN — renames a column. Behaviour measured against ACE (see <c>RenameFanOutProbeTest</c>).
    /// The name lives in the TDEF's column descriptor and is variable-length, so a different-length name relays
    /// out the TDEF: the rewrite must be faithful (every unparsed descriptor byte preserved, only the name
    /// changed). Two fixups are required because ACE performs them: <c>MSysRelationships</c>
    /// (<c>szColumn</c>/<c>szReferencedColumn</c>), and the per-column keys in the table's <c>LvProp</c> property
    /// blob — a renamed column <b>keeps its DEFAULT</b>, so the name-keyed properties must be carried across.
    /// Indexes need no fixup: they reference columns by id and keep their own names. Stored queries/views are
    /// left dangling, as for a table rename — ACE does not rewrite <c>MSysQueries</c>.
    /// </summary>
    private int RenameColumn(string table, string field, string newName)
    {
        if (!_database.RenameColumn(table, field, newName))
            throw new InvalidOperationException(
                $"ALTER TABLE '{table}' RENAME COLUMN '{field}' TO '{newName}': the column was not found.");
        return 0;
    }

    /// <summary>
    /// RENAME INDEX — renames an index; the name lives in the TDEF's logical index block. ACE has no SQL for it,
    /// but DAO renames one through <c>Index.Name</c>, and LibRed matches that (see <c>SchemaEditor.RenameIndex</c>).
    /// </summary>
    private int RenameIndex(string table, string index, string newName)
    {
        if (!_database.RenameIndex(table, index, newName))
            throw new InvalidOperationException(
                $"ALTER TABLE '{table}' RENAME INDEX '{index}' TO '{newName}': the index was not found.");
        return 0;
    }

    private int DropConstraint(string table, string name)
    {
        // In Jet/ACE a named constraint is a relationship (FK), an index (PK/unique — a UNIQUE constraint IS a
        // unique index, so DROP CONSTRAINT and DROP INDEX are interchangeable), or a table-level CHECK. Try each
        // in turn (all verified vs ACE); the index path itself rejects an FK-backing index, matching ACE.
        if (_database.DropConstraint(table, name)) return 0;
        if (_database.DropIndex(table, name, asConstraint: true)) return 0;
        if (_database.DropCheckConstraint(table, name)) return 0;
        throw new InvalidOperationException(
            $"ALTER TABLE '{table}' DROP CONSTRAINT '{name}': no foreign key, primary key, unique, or check " +
            "constraint of that name exists.");
    }

    private int AddColumn(string table, AddColumnAction add)
    {
        ColumnDefinition column = add.Column;
        // NOT NULL and DEFAULT are written to the column's LvProp properties (Required / DefaultValue).
        ColumnSpec spec = AccessTypeMapper.ToColumnSpec(column);
        if (column.Default is not null)
            CheckDefault(spec.Type, spec.Name, column.Default);
        if (!_database.AddColumn(table, spec, column.Default))
            throw new InvalidOperationException($"ALTER TABLE '{table}' ADD COLUMN '{column.Name}': the column already exists.");
        if (spec.CalculatedExpression is not null) EnforceRulesOnExistingRows(_database.OpenTable(table));
        AddColumnKeys(table, column.Name, column.PrimaryKey, add.PrimaryKeyName, add.Unique, add.References);
        return 0;
    }

    /// <summary>Holds the rows a calculated column was just added to and computed for to the table's ValidationRule and
    /// CHECKs, as ACE does, in its words — but to no column's rule, nor to a ValidationRule naming a column the table no
    /// longer has (all verified). What it throws fails the statement, which takes the column back out.</summary>
    private void EnforceRulesOnExistingRows(Table table)
    {
        TableDefinition definition = table.Definition;
        bool ruled = definition.ValidationRule is { } rule
            && MissingColumn(definition, ParsedStored(rule.TrimEnd('\0'), null).Parsed) is null;
        if (!ruled && definition.CheckConstraints.Count == 0) return;
        foreach ((RowId id, object?[] values) in table.Rows().WithIds())
        {
            var written = new WrittenRow(table, id, new HashSet<int>());
            try
            {
                if (ruled) EnforceValidationRules(definition, values, [], cascaded: false, written);
                EnforceCheckConstraints(definition, values, cascaded: false, written);
            }
            catch (InvalidOperationException e)
            {
                throw new InvalidOperationException("Cannot change a rule while the rules for this table are in use.", e);
            }
        }
    }

    /// <summary>
    /// A column's own constraints, as ADD COLUMN and ALTER COLUMN apply them — a primary key, a unique index, a
    /// relationship — in that order, as ACE does. Each fails the whole statement when ACE's would: a second primary
    /// key, a primary key over a column the existing rows leave NULL or repeat, or a relationship the existing rows
    /// break.
    /// </summary>
    private void AddColumnKeys(string table, string column, bool primaryKey, string? primaryKeyName,
        UniqueConstraint? unique, ForeignKeyConstraint? references)
    {
        if (primaryKey)
            AddPrimaryKey(table, new AddPrimaryKeyAction(primaryKeyName, [column]));
        if (unique is not null)
            AddUnique(table, new AddUniqueAction(unique));
        if (references is not null)
            AddForeignKey(table, references);
    }

    private int DropColumn(string table, string column)
    {
        if (!_database.DropColumn(table, column))
            throw new InvalidOperationException($"ALTER TABLE '{table}' DROP COLUMN '{column}': no such column.");
        return 0;
    }

    private int DropIndex(string table, string index)
    {
        if (!_database.DropIndex(table, index))
            throw new InvalidOperationException($"DROP INDEX '{index}' ON '{table}': no such index.");
        return 0;
    }

    private int DropTable(string table)
    {
        if (!_database.DropTable(table))
            throw new InvalidOperationException($"Table '{table}' does not exist.");   // ACE's message (verified)
        return 0;
    }

    // ACE refuses a DROP VIEW or DROP PROCEDURE of nothing with its DDL message (verified).
    private int DropQueryObject(string name)
    {
        if (!_database.DropQueryObject(name))
            throw new InvalidOperationException("Cannot find table or constraint.");
        return 0;
    }

    private int AddPrimaryKey(string table, AddPrimaryKeyAction pk)
    {
        _database.CreateIndex(
            table,
            pk.Name ?? "PrimaryKey",
            pk.Columns.Select(c => (c, false)).ToList(), // PK columns are ascending
            isUnique: true, isPrimary: true);
        return 0;
    }

    private int AddUnique(string table, AddUniqueAction uq)
    {
        _database.CreateIndex(
            table,
            uq.Unique.Name ?? $"UQ_{table}",
            uq.Unique.Columns.Select(c => (c, false)).ToList(),
            isUnique: true, isPrimary: false);
        return 0;
    }

    private int AddCheck(string table, AddCheckAction chk)
    {
        // A missing table is left for the design path to report, as it always has: it reads nothing.
        TableDefinition? definition = _database.Catalog.FindTable(table);
        _database.AddCheckConstraint(table, chk.Check.Name ?? $"CK_{table}", chk.Check.Expression, definition is null ? []
            : CheckReads(definition.Name, [.. definition.Columns.Select(c => c.Name)], chk.Check.Expression));
        return 0;
    }

    private int AlterColumn(string table, AlterColumnAction alter)
    {
        var colDef = new ColumnDefinition(alter.Field, alter.TypeName, alter.Size, alter.Scale, NotNull: false, PrimaryKey: false,
            Identity: alter.Identity);
        // A DEFAULT the new type refuses fails the statement, and its transaction takes the type change back with it.
        ColumnSpec spec = AccessTypeMapper.ToColumnSpec(colDef);
        if (alter.Default is not null)
            CheckDefault(spec.Type, alter.Field, alter.Default);
        _database.AlterColumn(table, alter.Field, spec);
        // DEFAULT and NOT NULL / NULL each write the column's property map, in the order the statement gives them.
        if (alter is { RequiredFirst: true, NotNull: bool first })
            _database.SetColumnRequired(table, alter.Field, first);
        if (alter.Default is not null)   // ALTER COLUMN … DEFAULT: set the column's default after the type change
            _database.SetColumnDefault(table, alter.Field, alter.Default);
        if (alter is { RequiredFirst: false, NotNull: bool required })   // ALTER COLUMN … NOT NULL / NULL
            _database.SetColumnRequired(table, alter.Field, required);
        AddColumnKeys(table, alter.Field, alter.PrimaryKey, alter.PrimaryKeyName, alter.Unique, alter.References);
        return 0;
    }

    private int SetColumnDefault(string table, AlterColumnSetDefaultAction set)
    {
        if (_database.Catalog.FindTable(table)?.FindColumn(set.Field) is { } column)
            CheckDefault(column.Type, column.Name, set.Default);
        _database.SetColumnDefault(table, set.Field, set.Default);
        return 0;
    }

    private int DropColumnDefault(string table, AlterColumnDropDefaultAction drop)
    {
        _database.DropColumnDefault(table, drop.Field);
        return 0;
    }

    private int AddForeignKey(string table, ForeignKeyConstraint fk)
    {
        RelationshipSpec relationship = ToRelationshipSpec(fk);
        _database.AddForeignKey(table, relationship);

        ForeignKey added = _database.Catalog.Relationships.Single(
            r => _database.Catalog.Names.Equals(r.Name, relationship.Name));
        RelationshipIdentity identity = Identify(added)!;
        bool Holds() => CurrentRelationship(identity) is not { } current || _database.ExistingRowsHaveParents(current);

        // ACE then holds both tables exclusively until the transaction ends, so nothing can delete a parent the
        // check found (verified: another connection's DELETE is refused). The check writes no page, so the commit's
        // page-conflict check cannot see it: it is made again when the transaction commits, for as long as the
        // relationship survives.
        _database.DependOn(
            Holds,
            $"Transaction conflict on foreign key '{added.Name}': a row in '{added.ReferencedTable}' that the "
            + $"existing rows of '{added.Table}' were checked against no longer exists.",
            key: identity);
        return 0;
    }

    private int ExecuteCreateActionProcedure(CreateActionProcedureStatement statement)
    {
        if (statement.Kind == ProcedureActionKind.DataDefinition)
        {
            _database.CreateActionQuery(
                statement.Name, new ActionQuerySpec(ActionQueryKind.DataDefinition, DdlSql: statement.DdlSql));
            return 0;
        }

        // Every other kind stores its sources, joins and WHERE the way a view stores them, so the body maps
        // through the same builder; only the action row and the meaning of the column rows differ.
        var spec = new ActionQuerySpec(
            statement.Kind switch
            {
                ProcedureActionKind.Append => ActionQueryKind.Append,
                ProcedureActionKind.Update => ActionQueryKind.Update,
                ProcedureActionKind.Delete => ActionQueryKind.Delete,
                ProcedureActionKind.MakeTable => ActionQueryKind.MakeTable,
                _ => throw new NotSupportedException($"A {statement.Kind} procedure body is not stored yet."),
            },
            TargetTable: statement.TargetTable,
            Values: statement.AppendColumns?.Select(c => new AppendColumnSpec(c.Column, c.ValueExpression)).ToList(),
            Body: statement.Body is { } body ? BuildViewSpec(body) : null,
            Parameters: BuildParameterSpecs(statement.Parameters),
            DeleteTarget: statement.DeleteTarget,
            OwnerAccess: statement.OwnerAccess,
            TargetDatabase: ExternalSpec(statement.TargetDatabase));

        _database.CreateActionQuery(statement.Name, spec);
        return 0;
    }

    private static ViewSpec BuildViewSpec(ViewDefinition d) => new(
        d.Distinct,
        d.Columns.Select(c => new ViewColumnSpec(c.Expression, c.Alias)).ToList(),
        d.Tables.Select(t => new ViewTableSpec(t.Table, t.Alias, t.SubquerySql)).ToList(),
        d.Joins.Select(j => new ViewJoinSpec(
            j.Kind switch { ViewJoinKind.Left => ViewJoinType.Left, ViewJoinKind.Right => ViewJoinType.Right, _ => ViewJoinType.Inner },
            j.Condition, j.LeftAlias, j.RightAlias)).ToList(),
        d.Where,
        d.GroupBy,
        d.Having,
        Parameters: null,
        OrderBy: d.OrderBy.Select(o => new ViewOrderBySpec(o.Expression, o.Descending)).ToList(),
        Top: d.Top,
        TopPercent: d.TopPercent,
        OwnerAccess: d.OwnerAccess,
        Union: d.Union,
        Database: ExternalSpec(d.Database),
        Crosstab: d.Crosstab is { } c ? new ViewCrosstabSpec(c.Value, c.ValueAlias, c.Pivot, c.PivotColumn) : null,
        AllFields: d.AllFields,
        DistinctRow: d.DistinctRow);

    private static ExternalDatabaseSpec? ExternalSpec(ExternalDatabase? database) =>
        database is null ? null : new ExternalDatabaseSpec(database.Path, database.Connect);

    /// <summary>
    /// A make-table query: <c>SELECT … INTO newtable FROM source</c>.
    /// </summary>
    /// <remarks>
    /// The new table takes the result's column names and types and NOTHING else. Measured against ACE
    /// (<c>SelectIntoShapeProbeTest</c>): a source's PRIMARY KEY and indexes are not copied, so archiving a
    /// keyed table gives an unkeyed copy. An expression column is typed from the expression rather than from
    /// any source column — <c>Qty * 2</c> gives Int32, a concatenation gives Text at the 255-character
    /// maximum, and <c>SUM</c> widens to Double. An empty result still creates the table. An existing name is
    /// an error, which the docs call "a trappable error" and ACE reports as "Table 'X' already exists".
    /// </remarks>
    private int ExecuteSelectInto(SelectStatement statement)
    {
        // A taken name — a table's, a query's or a linked table's — is refused by CreateTable, before anything is
        // written; the read below has no side effect to undo.
        string target = statement.Into!;
        // An IN externaldatabase after INTO makes the table in that file (verified vs ACE).
        JetDatabase into = ExternalDatabases.Open(_database, statement.IntoDatabase, writable: true);
        // Both of these before a row is read (verified vs ACE): the same table as source and destination is reported
        // first, and a read-only database is refused straight after it. A table of that name in another file is
        // another table: ACE reports it as the name being taken.
        if (TablesIn(statement.From).Any(t => into.Catalog.Names.Equals(t.Name, target)
                && ExternalDatabases.Open(_database, t.Database) == into))
            throw new InvalidOperationException(
                $"Same table '{target}' referenced as both the source and destination in make-table query.");
        into.RefuseIfReadOnly(ReadOnlyWrite.DatabaseOrObject);

        // Run the query first — with INTO stripped, or planning would recurse back into this method — and
        // materialise it. The rows have to exist before the table does: the source may read a table this
        // statement is about to change, and the row count is not known until the read completes.
        ResultSet source = _scalarRunner.ExecuteQuery(Planning.IndexSelection.Apply(
            Planning.QueryPlanner.PlanSelect(statement with { Into = null }, _database), _database));
        var rows = source.Rows.ToList();

        // A result column that IS a source column keeps that column's DEFINITION — its type, its declared
        // width and whether it is an AutoNumber. Only a computed column is typed from its value. Measured: a
        // source Text(30) arrives as Text(60) bytes, not the Text(510) maximum, while a concatenation does get
        // the maximum because there is no declared width to copy; and a COUNTER arrives as a COUNTER — with the
        // default step whatever the source's, its counter left on the last id copied. Every column's ordinal counts
        // from 1 (all verified vs ACE, WholeFileParityProbeTest).
        var sourceColumns = SourceColumnsFor(statement);
        var specs = source.ColumnNames
            .Select((name, i) => (sourceColumns.TryGetValue(name, out ColumnDef? column)
                ? new ColumnSpec(name, column.Type, column.Length, column.IsFixedLength, column.IsAutoNumber,
                                 Precision: column.Precision, Scale: column.Scale)
                : ColumnSpecFor(source.Columns[i])) with
            { Ordinal = i + 1 })
            .ToList();

        // ACE fills in every column's descriptor from one structure, whose collation shares its bytes with a
        // Decimal's precision and scale. So after a Decimal, each later column but a text one, whose collation is
        // its own, carries the latest Decimal's precision and scale there as two words — 0C 00 02 00 after a
        // DECIMAL(12,2) — and the next statement starts afresh (verified vs ACE, copied columns included,
        // AceDecimalPrecisionProbeTest.Make_table_descriptor_union_probe; a Memo is taken to be text, unmeasured).
        ColumnSpec? carried = null;
        for (int i = 0; i < specs.Count; i++)
        {
            if (specs[i].Type == JetDataType.FixedPoint)
                carried = specs[i];
            else if (specs[i].Type is not (JetDataType.Text or JetDataType.Memo) && carried is not null)
                specs[i] = specs[i] with { Precision = carried.Precision, Scale = carried.Scale };
        }

        WriteIn(into, executor => executor.MakeTable(target, specs, rows));

        if (_session is not null) _session.RowCount = rows.Count;
        return rows.Count;
    }

    /// <summary>Runs a statement's writes on the database they go to: this one, within the statement, or another file
    /// an IN externaldatabase names, written as a statement on it would be — under its own exclusive scope and in its
    /// own transaction, so a failure part-way leaves nothing half-written there either. Its rows are checked against
    /// that file's catalog, by an executor of its own.</summary>
    private void WriteIn(JetDatabase into, Action<StatementExecutor> write)
    {
        if (into == _database)
        {
            write(this);
            return;
        }
        into.WriteExclusive(() =>
        {
            into.BeginTransaction();
            try
            {
                write(new StatementExecutor(into, null, _parser));
                into.Commit(flush: false);
            }
            catch
            {
                into.Rollback(failed: true);
                throw;
            }
            return 0;
        });
    }

    /// <summary>Creates a make-table query's new table and writes its rows into it, each the way every inserted row is,
    /// so whatever the new table carries is checked as INSERT checks it.</summary>
    private void MakeTable(string target, List<ColumnSpec> specs, List<object?[]> rows)
    {
        _database.CreateTable(target, specs);
        Table table = _database.OpenTable(target);
        RowDefaults defaults = DefaultsOf(table.Definition);
        var provided = Enumerable.Range(0, specs.Count).ToList();
        foreach (object?[] row in rows)
        {
            var values = new object?[specs.Count];
            Array.Copy(row, values, Math.Min(row.Length, values.Length));
            InsertNewRow(target, table, defaults, values, provided);
        }
    }

    /// <summary>
    /// The source columns a make-table's output names can be copied from, by output name.
    /// </summary>
    /// <remarks>
    /// Only projections that ARE a column carry a definition to copy: <c>SELECT Label</c> and
    /// <c>SELECT Label AS L</c> do, <c>SELECT Label &amp; '!'</c> does not. <c>SELECT *</c> takes every
    /// column of every table in the FROM. Anything not found here falls back to typing from the value.
    /// </remarks>
    private Dictionary<string, ColumnDef> SourceColumnsFor(SelectStatement statement)
    {
        var available = new Dictionary<string, ColumnDef>(_database.Catalog.Names);
        foreach (NamedTable table in TablesIn(statement.From))
            if (ExternalDatabases.Open(_database, table.Database).Catalog.FindTable(table.Name) is { } def)
                foreach (ColumnDef column in def.Columns)
                    available.TryAdd(column.Name, column);

        if (statement.IsSelectStar) return available;

        var byOutputName = new Dictionary<string, ColumnDef>(_database.Catalog.Names);
        foreach (SelectItem item in statement.Projection)
            if (item.Value is ColumnReference reference &&
                available.TryGetValue(reference.Column, out ColumnDef? column))
                byOutputName.TryAdd(item.Alias ?? reference.Column, column);
        return byOutputName;
    }

    /// <summary>The tables a FROM clause reaches, so their column definitions can be found.</summary>
    private static IEnumerable<NamedTable> TablesIn(TableReference? from) => from switch
    {
        NamedTable named => [named],
        JoinTable join => [.. TablesIn(join.Left), .. TablesIn(join.Right)],
        // A derived table has no stored column definitions to copy, so its columns fall back to being typed
        // from their values — as a computed column does.
        _ => [],
    };

    /// <summary>The column a COMPUTED result column becomes. Text takes the 255-character maximum, because an
    /// expression carries no declared width — ACE gives a concatenation Text(255) rather than measuring the
    /// values it produced. A Boolean, Byte or Integer result is a fixed Integer; every other number and a date
    /// keep their type but are variable-length, a Single widening to Double (verified vs ACE on CBool, a
    /// comparison, CByte, CInt, CLng, CSng, CDbl, CCur, CDate, COUNT, SUM and arithmetic,
    /// WholeFileParityProbeTest). A Decimal is a DECIMAL of the precision and scale the result has
    /// (<see cref="ExpressionEvaluator.NumberTypeOf"/>), whose length is the bytes the largest number of that
    /// precision takes and a sign byte — 6 for DECIMAL(12,2), 13 for DECIMAL(28,2) — where a declared DECIMAL's
    /// is 17; its values are 17 bytes whichever (verified vs ACE, AceDecimalPrecisionProbeTest.Make_table_column_type_probe).
    /// A Decimal with no scale of its own is a Double.</summary>
    private static ColumnSpec ColumnSpecFor(ResultColumn column) => Type.GetTypeCode(column.ClrType) switch
    {
        TypeCode.Boolean or TypeCode.Byte or TypeCode.Int16 => new ColumnSpec(column.Name, JetDataType.Int16, 2, IsFixedLength: true),
        TypeCode.Int32 => new ColumnSpec(column.Name, JetDataType.Int32, 4, IsFixedLength: false),
        // A BIGINT, as AccessTypeMapper declares one (verified vs ACE: BIGINT * 2 makes one).
        TypeCode.Int64 => new ColumnSpec(column.Name, JetDataType.Int64, 8, IsFixedLength: false),
        TypeCode.Single or TypeCode.Double => new ColumnSpec(column.Name, JetDataType.Double, 8, IsFixedLength: false),
        TypeCode.Decimal when column.TypeName == "Currency" =>
            new ColumnSpec(column.Name, JetDataType.Currency, 8, IsFixedLength: false),
        TypeCode.Decimal when column is { Precision: int precision, Scale: int scale } => new ColumnSpec(
            column.Name, JetDataType.FixedPoint,
            (System.Numerics.BigInteger.Pow(10, precision) - 1).GetByteCount(isUnsigned: true) + 1,
            IsFixedLength: false, Precision: (byte)precision, Scale: (byte)scale),
        TypeCode.Decimal => new ColumnSpec(column.Name, JetDataType.Double, 8, IsFixedLength: false),
        TypeCode.DateTime => new ColumnSpec(column.Name, JetDataType.DateTime, 8, IsFixedLength: false),
        // Variable, like every GUID column ACE declares — including through SELECT INTO, which is this
        // method's caller (verified: ACE's `SELECT G INTO Dst` gives Dst.G length 16, fixed flag clear).
        // See AccessTypeMapper for the same rule on a declared column, and BIGINT for the same shape.
        _ when column.ClrType == typeof(Guid) => new ColumnSpec(column.Name, JetDataType.Guid, 16, IsFixedLength: false),
        _ when column.ClrType == typeof(byte[]) => new ColumnSpec(column.Name, JetDataType.Binary, 255, IsFixedLength: false),
        _ => new ColumnSpec(column.Name, JetDataType.Text, 255 * 2, IsFixedLength: false),
    };

    /// <summary>Sentinel standing for an explicit <c>DEFAULT</c> row value. Reference identity is what marks
    /// it, so it can never collide with a real value — including a genuine NULL, which DEFAULT is distinct
    /// from: NULL stores NULL, DEFAULT takes whatever the column declares.</summary>
    private static readonly object DefaultRowValue = new();

    /// <summary>A table's columns with a DEFAULT value (parsed once), and its AutoNumber column if it has one — Jet
    /// allows at most one, and its value after an insert is @@IDENTITY.</summary>
    private sealed record RowDefaults(List<(int Index, Expression Expression)> Columns, ColumnDef? AutoNumber);

    /// <summary>
    /// The defaults a new row takes for the columns it omits, matching Access — EF Core relies on the store default
    /// rather than supplying the value itself. AutoNumber columns are excluded: their value is assigned by the row
    /// inserter (sequential counter, or a random Int32 for a GenUniqueID() "Random" AutoNumber), not by evaluating
    /// the DefaultValue — and GenUniqueID() is not a callable expression, so parsing it as a default would fail.
    /// </summary>
    private RowDefaults DefaultsOf(TableDefinition definition) => new(
        definition.Columns
            .Where(c => c.DefaultValue is not null && !c.IsAutoNumber)
            .Select(c => (c.Index, Expression: ParseDefaultExpression(c.DefaultValue!)))
            .ToList(),
        definition.Columns.FirstOrDefault(c => c.IsAutoNumber));

    /// <summary>Writes a new row: every column not in <paramref name="provided"/> takes its default (an explicit
    /// NULL is left as NULL), the row is checked as any insert is, and it is written. Returns its AutoNumber value,
    /// if it has one. <paramref name="provided"/> is in the order the statement names the columns.</summary>
    /// <remarks>A Text column's default is cut to the column's width, where a value supplied for it is refused
    /// (verified vs ACE: <c>DEFAULT 'abcdefghijklmnopqrstuvwxyz'</c> on a <c>TEXT(20)</c> stores its first 20
    /// characters, and <c>DEFAULT Now()</c> the first 20 of the date's text). So is a BINARY or VARBINARY column's, to
    /// its bytes, and a DECIMAL default too wide for the column's precision stores Null (both verified vs ACE:
    /// <c>DEFAULT 1.5</c> on a <c>BINARY(4)</c> stores <c>31 00 2E 00</c>, and <c>DEFAULT 1000</c> on a
    /// <c>DECIMAL(4,1)</c> Null). A BIGBINARY column's is stored whole past its width (verified vs ACE:
    /// <c>DEFAULT 'abcdefghij'</c> on a <c>BIGBINARY(10)</c> stores all 20 bytes). A supplied column's default is evaluated
    /// too where it can size the record's slack — a variable column's, not a Memo's or OLE's: ACE writes the row
    /// over the record of them all (spec §5).</remarks>
    private object? InsertNewRow(string tableName, Table table, RowDefaults defaults, object?[] values, List<int> provided)
    {
        var evaluator = DefaultEvaluator();
        var defaultRecord = new object?[values.Length];
        foreach (var (index, expression) in defaults.Columns)
        {
            ColumnDef column = table.Definition.Columns[index];
            bool supplied = provided.Contains(index);
            if (supplied && (column.IsFixedLength || column.IsCalculated || column.Type is JetDataType.Memo or JetDataType.Ole))
                continue;
            object? value;
            if (!supplied) value = evaluator.Evaluate(expression);
            else
                try { value = evaluator.Evaluate(expression); }
#pragma warning disable CA1031 // a supplied column's default only sizes the record's slack: one that cannot be evaluated adds none rather than failing a row that never takes it
                catch (Exception) { value = null; }
#pragma warning restore CA1031
            value = LibRed.Storage.Types.JetTypeCodec.CurrencyAsStored(column.Type, value, ExpressionEvaluator.IsCurrency(expression, [], _database.Catalog.Names));
            if (column.Type == JetDataType.Text && value is not null && JetStoreType.MaxLength(column) is int width
                && (string)LibRed.Storage.Types.JetTypeCodec.ToStoredValue(column, column.Type, value) is var text
                && text.Length > width)
                value = text[..width];
            if (column.Type == JetDataType.Binary && value is not null
                && JetStoreType.MaxLength(column) is int byteWidth
                && (byte[])LibRed.Storage.Types.JetTypeCodec.ToStoredValue(column, column.Type, value) is var bytes
                && bytes.Length > byteWidth)
                value = bytes[..byteWidth];
            if (column.Type == JetDataType.FixedPoint && value is not null
                && !LibRed.Storage.Types.JetTypeCodec.FitsNumeric(
                    column, (decimal)LibRed.Storage.Types.JetTypeCodec.ToStoredValue(column, column.Type, value)))
                value = null;
            defaultRecord[index] = value;
            if (!supplied) values[index] = value;
        }

        // Checked as ACE checks them: a required column once the row's ids are drawn, so a refused row uses up its
        // AutoNumber; a reference once the row is written. Insert fills values[autoNumber.Index] with the generated
        // id (array mutated in place).
        table.Insert(values, defaultRecord, provided,
            validate: row =>
            {
                EnforceRequired(tableName, table.Definition.Columns, row, cascaded: false);
                EnforceValidationRules(table.Definition, row, table.Definition.Columns, cascaded: false, new WrittenRow(table, null, null));
                EnforceCheckConstraints(table.Definition, row, cascaded: false, new WrittenRow(table, null, null),
                    ExpressionEvaluator.Stored.RowOnly);
            },
            reference: ForeignKeysOf(tableName).Length == 0 ? null
                : (row, relationship) => EnforceReferentialIntegrity(tableName, row, relationship.Name));
        EnforceCheckConstraints(table.Definition, values, cascaded: false, new WrittenRow(table, null, null),
            ExpressionEvaluator.Stored.ReadsTables);
        _database.AcceptCounters();   // the row stands: a later failure of the statement keeps its counting, as ACE's does
        return defaults.AutoNumber is { } autoNumber ? values[autoNumber.Index] : null;
    }

    private int ExecuteInsert(InsertStatement statement)
    {
        // An IN externaldatabase puts the target in that file, and only the target: the values and the source are read
        // from this one (verified vs ACE).
        JetDatabase into = ExternalDatabases.Open(_database, statement.TableDatabase, writable: true);
        // The target is the one table ACE names differently when it is missing (verified), in another file too.
        if (into.Catalog.FindTable(statement.Table) is not { } definition)
            throw new InvalidOperationException($"Could not find output table '{statement.Table}'.");
        // The target is opened when its rows are written, after the source (AppendRows): a read-only database refuses
        // the INSERT there, before a row's column or value is looked at, and after a source that cannot be found.

        // Target columns: the explicit list; DEFAULT VALUES provides none (every column takes its default);
        // otherwise a bare VALUES (…) targets all columns in order — the columns of the table as it is opened for the
        // rows (AppendRows), so none here.
        IReadOnlyList<string>? targets = statement.Columns.Count > 0
            ? statement.Columns
            : statement.DefaultValues
                ? []
                : null;
        // Each target column as the catalog has it now, for the type a VALUES expression is stored as (Currency); null
        // for a name the table lacks. The write looks them up again on the table as it opens it (AppendRows). A bare
        // VALUES names no column, so takes them by position.
        ColumnDef?[] targetColumns = targets is not null
            ? [.. targets.Select(definition.FindColumn)]
            : [.. definition.Columns];

        var evaluator = new ExpressionEvaluator(
            new EvalScope([], [], null), _scalarRunner, parameters: _parameters);
        IEnumerable<object?[]> rows;

        if (statement.Source is not null)
        {
            // The multiple-record form. The source is MATERIALISED before a single row is written: appending
            // a table to itself otherwise feeds its own output back into the scan and never terminates.
            // Access's INSERT INTO t SELECT * FROM t doubles the table and stops, so the read completes
            // before the write begins.
            var (sourceColumns, sourceRows) = _scalarRunner.ExecuteOutput(
                Planning.IndexSelection.Apply(Planning.QueryPlanner.PlanStatement(statement.Source, _database), _database));
            rows = sourceRows.ToList();

            // With no column list the source's output NAMES choose the target columns — ACE resolves by name,
            // not by position. Measured, because the two only disagree when they disagree silently:
            //   INSERT INTO PDst SELECT B AS Name, A AS Id FROM PSrc
            // stores Id=7, Name='seven' — the values routed by their aliases, not by the order they appear
            // in. Positionally that would have put 'seven' in Id. ACE rejects a name the target lacks
            // ("unknown field name: 'A'"), including through SELECT *, and FindColumn below does the same.
            //
            // An explicit column list is the other rule entirely: it names the targets and the source's
            // values map positionally onto IT, whatever the source calls them.
            if (statement.Columns.Count == 0)
            {
                targets = [.. sourceColumns.Select(c => c.Name)];
                targetColumns = [.. targets.Select(definition.FindColumn)];
            }

            // A Currency source column's values, as their target column takes a Currency (CurrencyAsStored). The rows
            // are copied only when a Currency is selected.
            ColumnDef?[] currencyInto = sourceColumns
                .Select((c, i) => c.Currency && c.ClrType == typeof(decimal) && i < targetColumns.Length ? targetColumns[i] : null)
                .ToArray();
            if (currencyInto.Any(c => c is not null))
                rows = rows.Select(r => r.Select((v, i) => i < currencyInto.Length && currencyInto[i] is { } column
                    ? LibRed.Storage.Types.JetTypeCodec.CurrencyAsStored(column.Type, v, currency: true)
                    : v).ToArray()).ToList();
        }
        else
            // Each row's values are evaluated as that row is written.
            rows = statement.Rows.Select(rowExprs => rowExprs
                // DEFAULT is a marker, not something to evaluate — it is carried through as a sentinel so
                // InsertRow can tell "take the column's default" apart from any value, NULL included.
                .Select((e, i) => e is DefaultValueExpression ? DefaultRowValue
                    : i < targetColumns.Length && targetColumns[i] is { } column
                        ? LibRed.Storage.Types.JetTypeCodec.CurrencyAsStored(
                            column.Type, evaluator.Evaluate(e), ExpressionEvaluator.IsCurrency(e, [], _database.Catalog.Names))
                        : evaluator.Evaluate(e))
                .ToArray());

        (int affected, object? lastIdentity, bool generates) = (0, null, false);
        WriteIn(into, executor => (affected, lastIdentity, generates) = executor.AppendRows(statement.Table, targets, rows));

        // Publish @@ROWCOUNT (rows this insert affected) and @@IDENTITY (the last AutoNumber generated) so a
        // following SELECT in the same batch can read the store-generated key back — the shape EF Core emits.
        // @@IDENTITY is connection-scoped and only overwritten by an insert that actually generates an id,
        // so an insert into a keyless table leaves the previous value intact (matching Access).
        if (_session is not null)
        {
            _session.RowCount = affected;
            if (generates)
                _session.LastIdentity = lastIdentity;
        }
        return affected;
    }

    /// <summary>Appends an INSERT's rows to a table of this database, each given its values in the order of
    /// <paramref name="targets"/>: how many it wrote, the last AutoNumber it generated, and whether the table has
    /// one. With no <paramref name="targets"/>, every column of the table as it is opened here, in order: a column
    /// another user added since this connection last read the table counts, as it does for ACE (measured: three
    /// values for a table another connection had just given a fourth column are refused with 3346).</summary>
    private (int Affected, object? LastIdentity, bool Generates) AppendRows(
        string tableName, IReadOnlyList<string>? targets, IEnumerable<object?[]> rows)
    {
        Table table = _database.BeginInsert(tableName);
        var columns = table.Definition.Columns;
        targets ??= [.. columns.Select(c => c.Name)];
        // Each target column, looked up once for all the rows; null for a name the table lacks, which a row refuses.
        ColumnDef?[] targetColumns = [.. targets.Select(table.Definition.FindColumn)];
        RowDefaults defaults = DefaultsOf(table.Definition);

        int affected = 0;
        object? lastIdentity = null;

        // One row, given the values already in target order — the two append forms differ only in where
        // those come from: evaluated VALUES expressions, or a row of the source query's output.
        void InsertRow(ReadOnlySpan<object?> supplied)
        {
            if (supplied.Length != targets.Count)
                throw new InvalidOperationException("Number of query values and destination fields are not the same.");

            var values = new object?[columns.Count];
            var provided = new List<int>();
            for (int i = 0; i < targets.Count; i++)
            {
                ColumnDef column = targetColumns[i]
                    ?? throw new InvalidOperationException($"Column '{targets[i]}' does not exist in '{tableName}'.");

                // An explicit DEFAULT is not a value: leaving the column out of `provided` routes it through
                // InsertNewRow's default filling, so it takes its declared default, or stays NULL when it has
                // none — which is what the standard specifies. A NOT NULL column with no default then fails
                // EnforceRequired, as it should. An AutoNumber column takes its generated id, the same as it
                // would from INSERT INTO t DEFAULT VALUES.
                if (ReferenceEquals(supplied[i], DefaultRowValue))
                    continue;
                // An explicit number is kept and the counter carries on after it; an explicit Null is refused
                // (verified vs ACE) — to the row inserter a Null means "generate the next id".
                if (supplied[i] is null && column.IsAutoNumber && column.Type == JetDataType.Int32)
                    throw new InvalidOperationException(
                        $"Cannot insert a Null value into AutoNumber field '{tableName}.{column.Name}'.");

                values[column.Index] = supplied[i];
                if (!provided.Contains(column.Index)) provided.Add(column.Index);
            }

            object? identity = InsertNewRow(tableName, table, defaults, values, provided);
            if (defaults.AutoNumber is not null)
                lastIdentity = identity;
            affected++;
        }

        foreach (object?[] row in rows) InsertRow(row);
        return (affected, lastIdentity, defaults.AutoNumber is not null);
    }

    /// <summary>A table participating in an UPDATE/DELETE source: its alias, columns (alias-qualified, for the
    /// combined evaluation scope), and its rows. A physical table exposes <see cref="Table"/> (rows have real
    /// <see cref="RowId"/>s and can be a SET/DELETE target); a derived table (a subquery in the source) has
    /// <see cref="Table"/> null and its already-materialised <see cref="DerivedRows"/> (never a target).</summary>
    /// <param name="Alias">The name the source is reached by in the statement.</param>
    /// <param name="Table">The physical table, or null for a derived one.</param>
    /// <param name="Columns">Its columns, alias-qualified.</param>
    /// <param name="DerivedRows">A derived table's already-materialised rows; null for a physical table.</param>
    /// <param name="Lateral">The plan of a LATERAL source — an APPLY's right side — which is re-executed once
    /// per outer row instead of being materialised, because it may correlate to the rows joined before it.</param>
    /// <remarks>A writable derived table is one source table per table it reads, in a run: the first carries the
    /// joined rows the derived query chose (<see cref="Combos"/>, <see cref="ComboWidth"/> tables wide) and the rest
    /// are <see cref="InCombo"/>, filled from them. <see cref="CacheKey"/> tells a table's rows apart from another
    /// table's under the same alias.</remarks>
    private sealed record SourceTable(string Alias, Table? Table, List<OutputColumn> Columns,
        IReadOnlyList<object?[]>? DerivedRows, Plan.PlanNode? Lateral = null)
    {
        public IReadOnlyList<(RowId Id, object?[] Values)[]>? Combos { get; init; }
        public int ComboWidth { get; init; } = 1;
        public bool InCombo { get; init; }
        public string? Key { get; init; }
        public string CacheKey => Key ?? Alias;
    }

    /// <summary>How a join kind is handled in a DML source.</summary>
    private enum JoinShape
    {
        /// <summary>Left-deep: walk the left subtree, then the right side tagged with this join.</summary>
        Conditional,
        /// <summary>RIGHT JOIN, modelled as the right side preserved with the left LEFT-joined onto it.</summary>
        RightPreserving,
        /// <summary>An APPLY: the right side is correlated and re-executed per outer row.</summary>
        Lateral,
        Unsupported,
    }

    /// <summary>
    ///     Deliberately a switch <b>expression</b> with no discard arm, so adding a <see cref="JoinKind"/> is a
    ///     BUILD error here rather than a runtime refusal for one query shape.
    /// </summary>
    /// <remarks>
    ///     A join kind has to be taught to two executors — the query one and this one — because DML tracks row
    ///     identity that the query pipeline discards (see <c>QueryExecutor.ExecuteCorrelated</c>). The
    ///     duplication is unavoidable; forgetting the second half is not, and this is what makes it so.
    /// </remarks>
    // CS8524 is the "value not a named member" case — a cast like (JoinKind)7, which the parser cannot produce.
    // Silencing only that keeps CS8509, which is the one that matters: with no discard arm, adding a named
    // JoinKind fails THIS build. A `_ =>` arm would satisfy both and quietly defeat the whole point.
#pragma warning disable CS8524
    private static JoinShape ShapeOf(JoinKind kind) => kind switch
    {
        JoinKind.Inner or JoinKind.Cross or JoinKind.Left => JoinShape.Conditional,
        JoinKind.Right => JoinShape.RightPreserving,
        JoinKind.CrossApply or JoinKind.OuterApply => JoinShape.Lateral,
        JoinKind.Full => JoinShape.Unsupported,
    };
#pragma warning restore CS8524

    /// <summary>Flattens the UPDATE/DELETE table source into its tables in order, each paired with the join that
    /// introduced it: its <see cref="JoinKind"/> and ON condition (the first/base table is Inner with a null ON).
    /// INNER/CROSS/LEFT joins over named tables are supported — the left-deep form EF and Access emit — and the
    /// bracketed groups WalkGroup describes. A table's group base, when it has one, is the table it is null-extended
    /// with.</summary>
    private (List<SourceTable> Tables, List<JoinKind> Kinds, List<Expression?> Ons, List<int?> GroupBases) ResolveSource(
        TableReference from)
    {
        var tables = new List<SourceTable>();
        var kinds = new List<JoinKind>();
        var ons = new List<Expression?>();
        var groupBases = new List<int?>();

        void EmitTable(NamedTable n, JoinKind kind, Expression? on)
        {
            Table t = _database.OpenTable(n.Name);
            string alias = n.Alias ?? n.Name;
            tables.Add(new SourceTable(alias, t, OutputColumn.Of(alias, t.Definition), null));
            kinds.Add(kind);
            ons.Add(on);
            groupBases.Add(null);
        }

        void EmitDerived(SubqueryTable sq, JoinKind kind, Expression? on)
        {
            if (WritableDerivedTable(sq) is { } writable)
            {
                // The ON and join kind go with the run's first table, which brings in all of the run's rows.
                foreach (SourceTable table in writable)
                {
                    tables.Add(table);
                    kinds.Add(table.InCombo ? JoinKind.Inner : kind);
                    ons.Add(table.InCombo ? null : on);
                    groupBases.Add(null);
                }
                return;
            }

            // Without an alias a derived table can only be the one being written, which this one cannot be.
            string alias = sq.Alias ?? throw new NotSupportedException(
                "Operation must use an updateable query: a derived table written to must select from one table, "
                + "with no grouping or DISTINCT.");
            var (columns, rows) = ExecuteDerivedSource(sq.Query, alias);
            tables.Add(new SourceTable(alias, null, QueryExecutor.DerivedColumns(columns, alias, sq.Columns), rows));
            kinds.Add(kind);
            ons.Add(on);
            groupBases.Add(null);
        }

        void EmitLateral(SubqueryTable sq, JoinKind kind, Expression? on)
        {
            string alias = sq.Alias ?? throw new NotSupportedException("A lateral join in an UPDATE/DELETE source requires an alias.");

            // The tables joined so far are this one's outer scope: pass their aliases to index selection so a
            // correlated predicate becomes a seek rather than a rescan, which matters here more than anywhere
            // because the body runs once per outer row.
            var outerColumns = tables.SelectMany(t => t.Columns).ToList();
            Plan.PlanNode plan = Planning.ColumnPruning.Apply(Planning.IndexSelection.Apply(
                Planning.QueryPlanner.PlanStatement(sq.Query, _database), _database,
                tables.Select(t => t.Alias).ToHashSet(_database.Catalog.Names)), _database.Catalog.Names);

            // The rows vary per outer row but the schema does not, and JoinRows needs it before reading any row.
            // Probe once against an all-null outer row and drop the rows unread, as QueryExecutor.ExecuteApply does.
            var (columns, _) = _scalarRunner.ExecuteCorrelated(
                plan, new EvalScope(outerColumns, new object?[outerColumns.Count], null));

            tables.Add(new SourceTable(alias, null, QueryExecutor.DerivedColumns(columns, alias, sq.Columns), null, plan));
            kinds.Add(kind);
            ons.Add(on);
            groupBases.Add(null);
        }

        void Walk(TableReference r, JoinKind kind, Expression? on)
        {
            switch (r)
            {
                case NamedTable n:
                    EmitTable(n, kind, on);
                    break;
                case SubqueryTable sq:
                    EmitDerived(sq, kind, on);
                    break;
                case JoinTable j:
                    WalkJoin(j);
                    break;
                default:
                    throw new NotSupportedException($"UPDATE/DELETE over a {r.GetType().Name} source is not supported yet.");
            }
        }

        void WalkJoin(JoinTable j)
        {
            switch (ShapeOf(j.Kind))
            {
                // Left-deep: the left subtree carries its own joins (its base is the source's first table, Inner
                // with no ON); the right side is the newly joined named/derived table, tagged with this join.
                case JoinShape.Conditional when j.Right is NamedTable or SubqueryTable:
                    Walk(j.Left, JoinKind.Inner, null);
                    Walk(j.Right, j.Kind, j.On);
                    break;

                case JoinShape.Conditional when j.Right is JoinTable group:
                    WalkGroup(j, group);
                    break;

                // RIGHT JOIN keeps the right side: model it as the right side preserved (the base) with the left
                // side LEFT-joined onto it. The SET/DELETE target is usually that left side — which then becomes
                // the nullable side, so a right row with no match yields a null target that the WHERE drops.
                case JoinShape.RightPreserving when j.Left is NamedTable or SubqueryTable:
                    Walk(j.Right, JoinKind.Inner, null);
                    Walk(j.Left, JoinKind.Left, j.On);
                    break;

                // A named table on the right of an APPLY cannot correlate to anything, so it is exactly a CROSS
                // (or, for OUTER APPLY, a LEFT with no condition) and takes the ordinary path.
                case JoinShape.Lateral when j.Right is NamedTable:
                    Walk(j.Left, JoinKind.Inner, null);
                    Walk(j.Right, j.Kind == JoinKind.OuterApply ? JoinKind.Left : JoinKind.Cross, null);
                    break;

                case JoinShape.Lateral when j.Right is SubqueryTable sq:
                    Walk(j.Left, JoinKind.Inner, null);
                    EmitLateral(sq, j.Kind, j.On);
                    break;

                default:
                    throw new NotSupportedException(
                        $"UPDATE/DELETE over a {j.Kind} join of this shape is not supported yet.");
            }
        }

        // A join onto a bracketed group — UPDATE a, b INNER JOIN c ON … parses as a CROSS (b INNER c) — lays the
        // group's tables out after the left side's, which gives the same rows in the shapes ACE accepts (verified):
        //  - an inner or cross join whose ON reads only the tables before the group's first outer join, checked once
        //    those have joined (a INNER JOIN (b LEFT JOIN c) ON a.x = b.x);
        //  - a LEFT join onto a table followed only by LEFT joins, whose ON reads only that first table; when the
        //    first table is null-extended so is the rest of the group (a LEFT JOIN (b LEFT JOIN c) ON a.x = b.x).
        // ACE refuses the others ("JOIN expression not supported"), a LEFT join onto an inner join among them.
        void WalkGroup(JoinTable j, JoinTable group)
        {
            Walk(j.Left, JoinKind.Inner, null);
            int first = tables.Count;
            Walk(group, JoinKind.Inner, null);
            int end = tables.Count;

            // The group's tables as units: a writable derived table's run is one, joined and null-extended whole
            // (verified vs ACE, which accepts a derived join anywhere a table can be in these shapes).
            List<int> units = Enumerable.Range(first, end - first).Where(t => !tables[t].InCombo).ToList();
            int innerUnits = 1;
            while (innerUnits < units.Count && kinds[units[innerUnits]] is JoinKind.Inner or JoinKind.Cross)
                innerUnits++;
            int innerEnd = innerUnits < units.Count ? units[innerUnits] : end;
            bool left = j.Kind == JoinKind.Left;
            HashSet<string> readable = tables.Take(left ? first + tables[first].ComboWidth : innerEnd)
                .Select(t => t.Alias).ToHashSet(_database.Catalog.Names);
            bool onFits = j.On is null || Planning.IndexSelection.ReferencesOnly(j.On, readable);

            if (!left && onFits)
            {
                int last = units[innerUnits - 1];
                if (j.On is not null)
                {
                    ons[last] = ons[last] is { } own ? new BinaryExpression(BinaryOperator.And, own, j.On) : j.On;
                    kinds[last] = JoinKind.Inner;
                }
            }
            else if (left && onFits && innerUnits == 1 && units.Skip(1).All(u => kinds[u] == JoinKind.Left))
            {
                kinds[first] = JoinKind.Left;
                ons[first] = j.On;
                for (int i = first + tables[first].ComboWidth; i < end; i++)
                    groupBases[i] ??= first;
            }
            else
            {
                throw new NotSupportedException($"UPDATE/DELETE over a {j.Kind} join onto this group is not supported.");
            }
        }

        Walk(from, JoinKind.Inner, null);
        return (tables, kinds, ons, groupBases);
    }

    /// <summary>
    /// A derived table an UPDATE or DELETE can write through, as ACE allows (verified: UPDATE (SELECT TOP 2 * FROM t
    /// ORDER BY Id DESC) SET x = 1 updates those two rows of t, and DELETE * FROM (SELECT …) deletes them): a SELECT
    /// filtered, ordered and cut by its TOP or OFFSET, with no grouping or DISTINCT, over a table or a join. Its rows
    /// are its tables' rows, so they can be written back: it becomes one source table per table it reads, whose
    /// rows come together, as the query chose them. Without an alias it takes the name of the one table it reads.
    /// <para>Only the columns it selects can be read or set, under the names it gives them (verified vs ACE: SELECT X
    /// AS Y makes SET Y write X, and a column not selected is unknown). A computed item neither stops the rest being
    /// written nor can itself be read. Null for any other query.</para>
    /// </summary>
    private List<SourceTable>? WritableDerivedTable(SubqueryTable sq)
    {
        // A column list (which ACE has no syntax for) and WITH TIES leave it a query that is only read.
        if (sq.Columns is not null
            || sq.Query is not SelectStatement
            {
                From: NamedTable or JoinTable, GroupBy.Count: 0, Having: null, Distinct: false, Into: null, WithTies: false,
            } select
            || select.Projection.Any(item => item.Value is StarExpression or QualifiedStarExpression && item.Alias is not null))
            return null;

        var (inner, kinds, ons, groupBases) = ResolveSource(select.From);
        var innerColumns = inner.SelectMany(t => t.Columns).ToList();

        // The name each column goes by, per table and by position; a column the query does not select has none.
        var names = inner.Select(t => new string?[t.Columns.Count]).ToArray();
        void Name(int table, int column, string name) => names[table][column] = name;
        if (select.IsSelectStar)
            for (int t = 0; t < inner.Count; t++)
                for (int c = 0; c < inner[t].Columns.Count; c++) Name(t, c, inner[t].Columns[c].Name);
        foreach (SelectItem item in select.Projection)
        {
            if (item.Value is ColumnReference reference)
            {
                // The one table's column it names; an ambiguous or unknown one exposes nothing.
                var found = FindColumns(inner, reference.Table, reference.Column);
                if (found.Count == 1)
                    Name(found[0].Table, found[0].Position, item.Alias ?? inner[found[0].Table].Columns[found[0].Position].Name);
                continue;
            }
            for (int t = 0; t < inner.Count; t++)
            {
                if (item.Value is StarExpression
                    || item.Value is QualifiedStarExpression star && _database.Catalog.Names.Equals(star.Table, inner[t].Alias))
                {
                    for (int c = 0; c < inner[t].Columns.Count; c++) names[t][c] ??= inner[t].Columns[c].Name;
                }
            }
        }
        ExpressionEvaluator Over(object?[] values) =>
            new(new EvalScope(innerColumns, values, null), _scalarRunner, _parameters, _session);

        var rows = JoinRows(inner, kinds, ons, groupBases, select.From, select.Where, asWritten: false, innerColumns);
        object?[] Flat((RowId Id, object?[] Values)[] combo) => combo.SelectMany(c => c.Values).ToArray();
        if (select.OrderBy.Count > 0)
        {
            // Stable, as a SELECT's ORDER BY is: rows with equal keys keep the order they were read in.
            rows = rows
                .Select(row => (Row: row, Keys: select.OrderBy.Select(o => Over(Flat(row)).Evaluate(o.Value)).ToArray()))
                .OrderBy(keyed => keyed.Keys, Comparer<object?[]>.Create((a, b) =>
                {
                    for (int i = 0; i < a.Length; i++)
                    {
                        int order = ExpressionEvaluator.CompareForSort(a[i], b[i], _scalarRunner.TextComparer);
                        if (order != 0)
                            return select.OrderBy[i].Direction == SortDirection.Descending ? -order : order;
                    }
                    return 0;
                }))
                .Select(keyed => keyed.Row)
                .ToList();
        }

        var counts = new ExpressionEvaluator(new EvalScope([], [], null), _scalarRunner, _parameters, _session);
        int Count(Expression e) => Convert.ToInt32(counts.Evaluate(e), System.Globalization.CultureInfo.InvariantCulture);
        if (select.Offset is { } offset)
            rows = rows.Skip(Math.Max(0, Count(offset))).ToList();
        if (select.Top is { } top)
        {
            // TOP n PERCENT takes ceil(rows × n / 100), as a SELECT does.
            int n = Count(top);
            rows = rows.Take(select.TopPercent ? (int)(((long)rows.Count * n + 99) / 100) : Math.Max(0, n)).ToList();
        }

        // A column without a name stays in the row, where writing it back needs it, under a name no SQL can write.
        string alias = sq.Alias ?? (inner.Count == 1 ? inner[0].Alias : "\0derived");
        return inner.Select((t, i) => t with
        {
            Alias = alias,
            Key = $"{alias}\0{t.CacheKey}",
            Columns = t.Columns.Select((c, position) => c with { Qualifier = alias, Name = names[i][position] ?? HiddenColumn }).ToList(),
            Combos = i == 0 ? rows : null,
            ComboWidth = i == 0 ? inner.Count : 1,
            InCombo = i > 0,
        }).ToList();
    }

    private const string HiddenColumn = "\0hidden";

    /// <summary>The table and position of every source column named <paramref name="column"/>: among the tables
    /// <paramref name="qualifier"/> names — by alias, or failing that by table name — or among all of them.</summary>
    private List<(int Table, int Position)> FindColumns(List<SourceTable> tables, string? qualifier, string column)
    {
        IEnumerable<int> candidates = qualifier is null ? Enumerable.Range(0, tables.Count) : NamedTables(tables, qualifier);
        var found = new List<(int, int)>();
        foreach (int t in candidates)
            for (int c = 0; c < tables[t].Columns.Count; c++)
                if (_database.Catalog.Names.Equals(tables[t].Columns[c].Name, column))
                    found.Add((t, c));
        return found;
    }

    /// <summary>Runs a derived-table subquery (uncorrelated — a FROM/JOIN source) through the full query
    /// pipeline (index selection included) and materialises its rows, with columns qualified by the derived
    /// table's alias for the combined evaluation scope.</summary>
    private (List<OutputColumn> Columns, List<object?[]> Rows) ExecuteDerivedSource(SqlStatement query, string alias)
    {
        // PlanStatement, not PlanSelect: EF puts a set operation here for Union/Except/Intersect/Concat before
        // an ExecuteUpdate, and a table value constructor for an inline collection. Same widening as the
        // subquery predicates needed, for the same reason - a derived table is a query expression.
        var plan = Planning.IndexSelection.Apply(Planning.QueryPlanner.PlanStatement(query, _database), _database);
        ResultSet result = _scalarRunner.ExecuteQuery(plan);
        var columns = result.ColumnNames.Select((name, i) => new OutputColumn(alias, name, result.ColumnTypes[i])).ToList();
        return (columns, result.Rows.ToList());
    }

    /// <summary>
    /// Materialises the join rows of the source: each is the per-table (row id + <b>shared</b> value array),
    /// in table order, that satisfies all ON conditions and the WHERE. A physical row's value array is shared
    /// across every join row it appears in (cached by alias+row id), so a SET that references the row's own
    /// value accumulates across matches — matching Access (e.g. a "one"-side counter incremented per match).
    /// <para>Each table is read as a SELECT with the same FROM and WHERE reads it: the WHERE's conjuncts are placed
    /// on <paramref name="from"/>'s tables as the SELECT places them, and a table carrying some is read through the
    /// SELECT's index selection and executor, so they answer as its comparisons do; the other conjuncts are tested
    /// on each joined row. With <paramref name="asWritten"/> the whole WHERE is also tested as written on each
    /// joined row, as ACE's single-table UPDATE does (verified).</para>
    /// </summary>
    private List<(RowId Id, object?[] Values)[]> JoinRows(
        List<SourceTable> tables, List<JoinKind> kinds, List<Expression?> ons, List<int?> groupBases, TableReference from,
        Expression? where, bool asWritten, IReadOnlyList<OutputColumn> columns)
    {
        // A physical row's value array is shared across every join row it appears in (see the method summary).
        var cache = new Dictionary<(string, RowId), object?[]>();
        object?[] Shared(string alias, RowId id, object?[] values)
        {
            var key = (alias, id);
            if (!cache.TryGetValue(key, out object?[]? s)) cache[key] = s = values;
            return s;
        }

        // The WHERE's conjuncts each table carries in the SELECT with this FROM and WHERE: a filter directly over the
        // table's scan. A derived table's body is its own query, placed when it was resolved.
        // And the kind of join each table is the right side of as the SELECT plans it: a LEFT join whose WHERE compares
        // a column of its optional table is planned as an inner join (QueryPlanner.Place).
        var placed = new Dictionary<string, Expression>(_database.Catalog.Names);
        var plannedKinds = new Dictionary<string, JoinKind>(_database.Catalog.Names);
        void Place(Plan.PlanNode node)
        {
            if (node is Plan.FilterNode { Input: Plan.ScanNode scan } filter)
                placed[scan.Alias ?? scan.Table] = filter.Predicate;
            if (node is Plan.JoinNode { Right: Plan.ScanNode or Plan.FilterNode { Input: Plan.ScanNode } } join)
            {
                var right = join.Right as Plan.ScanNode ?? (Plan.ScanNode)((Plan.FilterNode)join.Right).Input;
                plannedKinds[right.Alias ?? right.Table] = join.Kind;
            }
            if (node is not Plan.DerivedTableNode)
                foreach (Plan.PlanNode child in node.Children)
                    Place(child);
        }
        if (where is not null)
            Place(QueryPlanner.PushPredicates(QueryPlanner.PlanFrom(from, _database), where, _database));

        // How each physical table is read, keyed by the rows joined before it where its ON seeks it. Only the columns
        // the statement names are decoded; the rows it then writes are read again in full by CompleteRows before
        // anything is written. A seek keyed off the ON serves a table whose own conjuncts gave no seek.
        var reads = new Plan.PlanNode?[tables.Count];
        var answered = new HashSet<Expression>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < tables.Count; i++)
        {
            if (tables[i] is not { Table: { } table, Combos: null, InCombo: false })
                continue;
            var scan = new Plan.ScanNode(table.Name, tables[i].Alias) { Decode = _readNames };
            Plan.PlanNode read = scan;
            if (placed.TryGetValue(tables[i].Alias, out Expression? predicate))
            {
                read = IndexSelection.Apply(new Plan.FilterNode(scan, predicate), _database);
                if (!asWritten)
                    answered.UnionWith(IndexSelection.Conjuncts(predicate));
            }
            if (kinds[i] == JoinKind.Left && plannedKinds.TryGetValue(tables[i].Alias, out JoinKind planned))
                kinds[i] = planned;
            // Access's multi-table UPDATE/DELETE joins are equi-joins on keys; each table after the first is looked up
            // by its ON as a join's inner table is (IndexSelection.Lookup), keyed by any table read before it, instead
            // of scanned in full — turning an O(∏ rows) cartesian product into an index-nested-loop. A derived table
            // has no index to seek, and a writable one's rows are already chosen.
            if (i > 0 && ons[i] is { } on && read is Plan.ScanNode or Plan.FilterNode { Input: Plan.ScanNode }
                && IndexSelection.Lookup(on, scan, table.Definition,
                    tables.Take(i).Select(t => t.Alias).ToHashSet(_database.Catalog.Names), _ => null, _database.Catalog.Names) is { } seek)
                read = read is Plan.FilterNode filter ? filter with { Input = seek } : seek;
            reads[i] = read;
        }
        Expression? rest = asWritten ? where
            : IndexSelection.Conjuncts(where).Where(c => !answered.Contains(c)).ToList() is { Count: > 0 } unanswered
                ? QueryPlanner.CombineAnd(unanswered)
                : null;

        // Precompute the accumulated columns visible when seeking/evaluating an ON at each depth.
        var colsUpTo = new List<OutputColumn>[tables.Count + 1];
        colsUpTo[0] = [];
        for (int i = 0; i < tables.Count; i++)
            colsUpTo[i + 1] = [.. colsUpTo[i], .. tables[i].Columns];

        var result = new List<(RowId, object?[])[]>();
        var acc = new (RowId, object?[])[tables.Count];
        var nullExtended = new bool[tables.Count];

        // A writable derived table's run of tables is null-extended, like its rows are joined, together.
        void NullExtend(int i)
        {
            int width = tables[i].ComboWidth;
            for (int k = i; k < i + width; k++)
            {
                acc[k] = (default, new object?[tables[k].Columns.Count]);
                nullExtended[k] = true;
            }
            Recurse(i + width);
        }

        // One evaluator per depth, rebound to each row, so what it works out about an expression is worked out once.
        var evaluators = new ExpressionEvaluator?[tables.Count + 1];
        bool Holds(Expression? predicate, int depth) =>
            predicate is null || (evaluators[depth] ??= new ExpressionEvaluator(
                new EvalScope(colsUpTo[depth], [], null), _scalarRunner, _parameters, _session))
                .Rebind(Flatten(acc, depth)).Evaluate(predicate) is true;

        void Recurse(int i)
        {
            if (i == tables.Count)
            {
                if (Holds(rest, tables.Count))
                    result.Add(((RowId, object?[])[])acc.Clone());
                return;
            }

            // A table inside a LEFT-joined group has no row when the group's first table has none.
            if (groupBases[i] is { } groupBase && nullExtended[groupBase])
            {
                NullExtend(i);
                return;
            }
            nullExtended[i] = false;

            // A writable derived table's rows, already joined, filtered, ordered and cut: each fills its run of
            // tables at once, and this table's ON is checked once all of them are in.
            if (tables[i].Combos is { } combos)
            {
                int width = tables[i].ComboWidth;
                bool comboMatched = false;
                foreach ((RowId, object?[])[] combo in combos)
                {
                    for (int k = 0; k < width; k++)
                    {
                        acc[i + k] = combo[k];
                        nullExtended[i + k] = false;
                    }
                    if (Holds(ons[i], i + width))
                    {
                        comboMatched = true;
                        Recurse(i + width);
                    }
                }
                if (kinds[i] is JoinKind.Left or JoinKind.OuterApply && !comboMatched)
                    NullExtend(i);
                return;
            }

            // A derived table's rows are already materialised and have no RowId (never a target). A physical
            // table is read as planned above, with the rows joined before it in scope.
            IEnumerable<(RowId Id, object?[] Values)> rows;
            if (tables[i].Lateral is { } lateral)
            {
                // What makes it lateral: re-executed for THIS outer row, with the rows joined so far in scope,
                // rather than materialised once. Checked before the derived case, which it also looks like.
                var (_, lateralRows) = _scalarRunner.ExecuteCorrelated(
                    lateral, new EvalScope(colsUpTo[i], Flatten(acc, i), null));
                rows = lateralRows.Select(v => (default(RowId), v));
            }
            else if (tables[i].Table is null)
            {
                rows = tables[i].DerivedRows!.Select(v => (default(RowId), v));
            }
            else
            {
                // A filter is tested as the SELECT's executor tests it.
                var before = new EvalScope(colsUpTo[i], Flatten(acc, i), null);
                Table table = tables[i].Table!;
                if (reads[i] is Plan.FilterNode filter)
                {
                    ExpressionEvaluator test = _scalarRunner.FilterOver(tables[i].Columns, filter, before);
                    rows = _scalarRunner.RowsWithIds(filter.Input, table, before).Where(r => test.Rebind(r.Values).IsTrue(filter.Predicate));
                }
                else
                {
                    rows = _scalarRunner.RowsWithIds(reads[i]!, table, before);
                }
            }

            // The ON (also the seek's residual re-check — index keys can over-return) gates each candidate.
            bool matched = false;
            foreach ((RowId id, object?[] values) in rows)
            {
                // Share a physical row's array across the combos it appears in (counter-accumulation semantics);
                // a derived row has no identity to share on, so use it directly.
                acc[i] = tables[i].Table is null ? (id, values) : (id, Shared(tables[i].CacheKey, id, values));
                if (Holds(ons[i], i + 1))
                {
                    matched = true;
                    Recurse(i + 1);
                }
            }

            // LEFT join, and OUTER APPLY for the same reason: an outer row with no matching inner row is still
            // emitted, with the inner side all-null.
            if (kinds[i] is JoinKind.Left or JoinKind.OuterApply && !matched)
                NullExtend(i);
        }

        Recurse(0);
        return result;
    }

    // The column names the UPDATE or DELETE being executed reads anywhere (ON, WHERE, SET values, subqueries, a
    // derived source), which is all JoinRows decodes; null decodes every column.
    private HashSet<string>? _readNames;

    /// <summary>
    /// Reads each row the statement is about to write in full. JoinRows decoded only the columns the statement
    /// names, which is all that choosing the rows and evaluating the SETs look at — but a row is rewritten, its
    /// constraints checked and its index entries moved from all of its values. The rest are filled into the same
    /// array, which every joined row of that physical row shares, before any of it is read.
    /// <para>All but a calculated column the statement does not name: the rewrite carries its stored result over,
    /// or recomputes it, without ever reading it — so a row whose result cannot be read, a cached error or one ACE
    /// will not evaluate, can still be updated or deleted, as in ACE.</para>
    /// </summary>
    /// <param name="joinRows">The joined rows.</param>
    /// <param name="tables">The statement's tables.</param>
    /// <param name="targets">The tables written, each with the columns an UPDATE's SET names of it, or null for a
    /// DELETE.</param>
    private void CompleteRows(List<(RowId Id, object?[] Values)[]> joinRows, List<SourceTable> tables,
        IReadOnlyDictionary<int, HashSet<int>?> targets)
    {
        int[] pruned = [.. targets.Keys.Where(t =>
            tables[t].Table is { } table && Planning.ColumnPruning.Mask(table.Definition, _readNames) is not null)];
        if (pruned.Length == 0) return;
        // What the table reads of a row to write it, and what this statement's own rules look at besides
        // (Table.ReadToWrite): the columns the statement names. Neither an UPDATE nor a DELETE reads a long value for
        // a column that may not be Null or for a CHECK, as ACE's read none; an UPDATE reads one a CHECK names as that
        // CHECK is evaluated (UpdateRow), and a DELETE holds its CHECKs to no row's values (measured, locking.md §6.5).
        Dictionary<int, bool[]> written = pruned.ToDictionary(ti => ti, ti =>
        {
            Table table = tables[ti].Table!;
            HashSet<int>? set = targets[ti];
            // The columns a cascade of this statement may set of a row it is still to write count as set too
            // (SetChildKey): the table then reads what moving their index entries takes.
            if (set is not null)
                foreach (ForeignKey fk in ForeignKeysOf(table.Name).Where(f => f.CascadeUpdate))
                    set.UnionWith(EndsOf(fk).ChildColumns);
            return table.ReadToWrite(set, rules: table.Definition.Columns
                .Where(c => _readNames!.Contains(c.Name)).Select(c => c.Index));
        });

        var done = new HashSet<object?[]>(ReferenceEqualityComparer.Instance);
        foreach (var combo in joinRows)
            foreach (int ti in pruned)
            {
                if (IsNullExtended(combo[ti]) || !done.Add(combo[ti].Values)) continue;
                object?[] full = tables[ti].Table!.ReadRowToWrite(combo[ti].Id, targets[ti], written[ti])
                    ?? throw new InvalidOperationException($"Row {combo[ti].Id} of '{tables[ti].Table!.Name}' vanished while it was being read.");
                Array.Copy(full, combo[ti].Values, full.Length);
            }
    }

    /// <summary>Concatenates the value arrays of the first <paramref name="count"/> accumulated join rows.</summary>
    private static object?[] Flatten((RowId, object?[])[] acc, int count)
    {
        int length = 0;
        for (int i = 0; i < count; i++) length += acc[i].Item2.Length;
        var flat = new object?[length];
        int offset = 0;
        for (int i = 0; i < count; i++)
        {
            object?[] values = acc[i].Item2;
            Array.Copy(values, 0, flat, offset, values.Length);
            offset += values.Length;
        }
        return flat;
    }

    /// <summary>The tables a qualifier names: by alias, or failing that by table name.</summary>
    private List<int> NamedTables(List<SourceTable> tables, string qualifier)
    {
        IEqualityComparer<string> names = _database.Catalog.Names;
        var byAlias = Enumerable.Range(0, tables.Count)
            .Where(t => names.Equals(tables[t].Alias, qualifier)).ToList();
        return byAlias.Count > 0
            ? byAlias
            : Enumerable.Range(0, tables.Count)
                .Where(t => names.Equals(tables[t].Table?.Name, qualifier)).ToList();
    }

    /// <summary>The source table a DELETE removes rows from: the one its <c>target.*</c> names, or the only one (a
    /// join without a target is ambiguous). A writable derived table over a join is never one, as in ACE (verified:
    /// "Could not delete from specified tables").</summary>
    private int DeleteTarget(List<SourceTable> tables, string? qualifier)
    {
        List<int> named = qualifier is null ? [.. Enumerable.Range(0, tables.Count)] : NamedTables(tables, qualifier);
        if (named.Any(t => tables[t].ComboWidth > 1 || tables[t].InCombo))
            throw new InvalidOperationException("Could not delete from specified tables.");
        if (qualifier is null)
            return tables.Count == 1 ? 0
                // ACE's message, for DELETE and DELETE * alike (verified).
                : throw new InvalidOperationException("Specify the table containing the records you want to delete.");
        return named.Count > 0
            ? named[0]
            : throw new InvalidOperationException($"DELETE target '{qualifier}' is not one of the statement's tables.");
    }

    /// <summary>The physical <see cref="Table"/> a SET/DELETE targets — a derived table (subquery source) has no
    /// rows to write back, so targeting one is rejected.</summary>
    private static Table TargetTable(List<SourceTable> tables, int ti) =>
        tables[ti].Table ?? throw new NotSupportedException($"Cannot UPDATE/DELETE the derived table '{tables[ti].Alias}'.");

    /// <summary>
    /// Executes UPDATE tableexpression SET col = expr, … [WHERE criteria]. The table expression may be a join,
    /// and each SET target may name a specific joined table (Access's multi-table update). The WHERE is an
    /// ordinary expression (correlated EXISTS included). Rows are rewritten in place (row id preserved).
    /// @@ROWCOUNT = matched join rows.
    /// <para>Every SET expression reads the joined row as it was before any of its SETs, so SET x = y, y = x
    /// swaps the two (verified vs ACE). A target row that several joined rows match is updated once per match, each
    /// match reading what the one before left (verified vs ACE: SET a.x = a.x + 1 over two matches adds 2). A column
    /// set twice is an error, as in ACE ("Duplicate output destination").</para>
    /// <para>A SET on the side of an outer join that a joined row has no match in writes a new row into that table,
    /// one per such joined row, holding the SET values and the table's defaults (verified vs ACE: SET b.v = 3 over
    /// a LEFT JOIN b adds a row with v = 3 for each unmatched row of the left table, even when the value is
    /// Null).</para>
    /// </summary>
    private int ExecuteUpdate(UpdateStatement statement)
    {
        _readNames = Planning.ColumnPruning.ReferencedNames(statement, _database.Catalog.Names);
        try
        {
            return Update(statement);
        }
        finally
        {
            _readNames = null;
        }
    }

    private int Update(UpdateStatement statement)
    {
        _scalarRunner.OpenSubquerySources(statement);
        var (tables, kinds, ons, groupBases) = ResolveSource(statement.From);
        var columns = tables.SelectMany(t => t.Columns).ToList();

        // Resolve each assignment to its (table index, column) once.
        var targets = statement.Assignments.Select(a =>
        {
            // By the name the source gives the column, which a writable derived table may change or leave out. An
            // unqualified name is looked for in every table, as ACE does, and must be in exactly one.
            var found = FindColumns(tables, a.Table, a.Column);
            if (found.Count > 1)
                throw new InvalidOperationException(
                    $"The specified field '{a.Column}' could refer to more than one table listed in the FROM clause.");
            if (found.Count == 0)
                throw new InvalidOperationException(a.Table is not null && NamedTables(tables, a.Table).Count == 0
                    ? $"UPDATE SET column '{a.Table}' is not one of the statement's tables."
                    : $"Column '{(a.Table is null ? "" : a.Table + ".")}{a.Column}' does not exist.");
            (int ti, int position) = found[0];
            Table tt = TargetTable(tables, ti);
            ColumnDef col = tt.Definition.Columns[position];
            // An AutoNumber takes no UPDATE at all, even to its own value (verified vs ACE for the Int32
            // counter; a ReplicationID AutoNumber is not measured, so it is left alone).
            if (col.IsAutoNumber && col.Type == JetDataType.Int32)
                throw new InvalidOperationException(
                    $"Cannot update '{tt.Name}.{col.Name}': an AutoNumber field cannot be updated.");
            return (TableIndex: ti, Column: col, a.Value);
        }).ToList();
        if (targets.GroupBy(t => (t.TableIndex, t.Column.Index)).FirstOrDefault(g => g.Count() > 1) is { } duplicate)
            throw new InvalidOperationException(
                $"Duplicate output destination '{tables[duplicate.Key.TableIndex].Alias}.{duplicate.First().Column.Name}'.");

        // Once the SET targets are resolved and before the joined rows are read: ACE refuses a read-only database
        // after a missing table or column and before the values it would write (verified).
        // In the order the FROM names them, as ACE opens the tables it writes (measured).
        foreach (int ti in targets.Select(t => t.TableIndex).Distinct().Order()) TargetTable(tables, ti).BeginUpdate(joins: tables.Count > 1);
        List<(RowId Id, object?[] Values)[]> joinRows = JoinRows(
            tables, kinds, ons, groupBases, statement.From, statement.Where, asWritten: statement.From is NamedTable, columns);
        CompleteRows(joinRows, tables, targets.GroupBy(t => t.TableIndex)
            .ToDictionary(g => g.Key, HashSet<int>? (g) => [.. g.Select(t => t.Column.Index)]));

        // Apply SETs to the shared value arrays; snapshot each touched row's original bytes on first touch.
        var dirty = new Dictionary<(string, RowId), (Table Table, RowId Id, object?[] Original, object?[] Values, List<int> Assigned)>();
        // A null-extended side's value array is the joined row's own, so it keys the new row it becomes.
        var newRows = new Dictionary<object?[], (Table Table, List<int> Provided)>(ReferenceEqualityComparer.Instance);
        // The joined rows each row to write came from, and which table of them it is.
        var joinedTo = new Dictionary<(string, RowId), (int TableIndex, List<(RowId Id, object?[] Values)[]> Combos)>();
        var eval = new ExpressionEvaluator(new EvalScope(columns, [], null), _scalarRunner, _parameters, _session);

        // Works SETs out over a joined row and puts each result in its target's row. Every SET reads the row as it was
        // before any of them.
        void Assign(IReadOnlyList<(int TableIndex, ColumnDef Column, Expression Value)> sets, object?[] joined, Func<int, object?[]> target)
        {
            eval.Rebind(joined);
            object?[] results = sets.Select(t => eval.Evaluate(t.Value)).ToArray();
            for (int i = 0; i < sets.Count; i++)
                target(sets[i].TableIndex)[sets[i].Column.Index] = LibRed.Storage.Types.JetTypeCodec.CurrencyAsStored(
                    sets[i].Column.Type, results[i], eval.IsCurrency(sets[i].Value));
        }

        foreach (var combo in joinRows)
        {
            // The joined row's tables last named in the FROM first: the order its rows are then locked and written
            // in, as ACE locks and writes them (measured, two tables and three).
            foreach ((int ti, ColumnDef col, _) in targets.OrderByDescending(t => t.TableIndex))
            {
                object?[] shared = combo[ti].Values;
                if (IsNullExtended(combo[ti]))
                {
                    if (!newRows.TryGetValue(shared, out var newRow))
                        newRows[shared] = newRow = (TargetTable(tables, ti), []);
                    if (!newRow.Provided.Contains(col.Index)) newRow.Provided.Add(col.Index);
                }
                else
                {
                    var key = (tables[ti].CacheKey, combo[ti].Id);
                    if (!dirty.TryGetValue(key, out var row))
                        dirty[key] = row = (TargetTable(tables, ti), combo[ti].Id, (object?[])shared.Clone(), shared, []);
                    if (!row.Assigned.Contains(col.Index)) row.Assigned.Add(col.Index);
                    if (!joinedTo.TryGetValue(key, out var joined)) joinedTo[key] = joined = (ti, []);
                    if (joined.Combos.Count == 0 || !ReferenceEquals(joined.Combos[^1], combo)) joined.Combos.Add(combo);
                }
            }
            Assign(targets, Flatten(combo, combo.Length), ti => combo[ti].Values);
        }

        // The rows this statement is still going to write, by table and row id. A cascade that reaches one of
        // them must fold the new key into the values waiting here rather than write the row itself: the write
        // waiting here was built from the snapshot taken before the cascade, so it would put the old key back
        // while the index kept the cascaded one. A table whose parent and child ends are the same table is the
        // shape that does this. An entry is dropped once its row has been written, after which a cascade
        // reaching it writes the row as usual.
        // Over one table each row is its own joined row, so a SET that reads a key a cascade gave the row can be worked out
        // again over what it left. No other SET is: its value stands, a Rnd's draw among them.
        Action<object?[], object?[], int[]>? assign = tables.Count != 1 ? null : (row, into, cascaded) => Assign(
            [.. targets.Where(t => Planning.ColumnPruning.ReferencedNames(t.Value, _database.Catalog.Names) is not { } names
                || cascaded.Any(c => names.Contains(columns[c].Name)))],
            row, _ => into);
        var stillToWrite = new Dictionary<(int Tdef, RowId Id), WaitingRow>();
        foreach (var (table, id, original, values, assigned) in dirty.Values)
            stillToWrite[(table.Definition.DefinitionPage, id)] = new WaitingRow(original, values, assigned, assign);

        // Row by row, as ACE goes (measured, locking.md §7.2): each row's page is locked before the row is written,
        // and read from the file under the lock, and the row is written before the next row's page is locked. A row
        // whose page so read is not the one this connection read it of is taken as read, as ACE takes it (measured,
        // locking.md §6): its WHERE and its SET are evaluated again on it; one that no longer matches is passed over,
        // its page let go and nothing counted; one that is gone is refused. Each row with the columns the SET names
        // in it, whether or not the row's values come out changed.
        int passedOver = 0;
        // A joined row's rows are one row of the statement: each table's row page is locked, the tables last named in
        // the FROM first, and then each is written, in that order, as ACE locks and writes them (measured, two tables
        // and three).
        int[] written = [.. targets.Select(t => t.TableIndex).Distinct().OrderDescending()];
        var begun = new HashSet<(string, RowId)>();
        var locked = new List<((string, RowId) Key, bool ReadAnew, object?[]? AsRead)>();
        foreach (var joined in joinRows)
        {
            locked.Clear();
            foreach (int ti in written)
            {
                var key = (tables[ti].CacheKey, joined[ti].Id);
                if (!dirty.TryGetValue(key, out var waiting) || !begun.Add(key)) continue;
                bool readAnew = waiting.Table.LockRow(waiting.Id, out object?[]? asRead, joined: locked.Count > 0);
                locked.Add((key, readAnew, asRead));
            }
            foreach (var (key, readAnew, asRead) in locked) Write(key, readAnew, asRead);
        }

        void Write((string, RowId) key, bool readAnew, object?[]? asRead)
        {
            var (table, id, original, values, assigned) = dirty[key];
            int tdef = table.Definition.DefinitionPage;
            if (!readAnew)
            {
                UpdateRow(table, id, original, values, stillToWrite, cascaded: false, assigned);
                return;
            }
            if (asRead is null)
            {
                table.PassOver(id);
                throw new InvalidOperationException(ChangedByAnotherUser);
            }
            (int ti, var combos) = joinedTo[key];
            // The key a cascade of an earlier row gave the row while it waited goes with it: the row's SETs read it,
            // or — the row passed over — it is written as the cascade would have written it.
            object?[] cascadedTo = stillToWrite[(tdef, id)].Current;
            int[] folded = [.. Enumerable.Range(0, original.Length).Where(c => !Equals(cascadedTo[c], original[c]))];
            object?[] row = (object?[])asRead.Clone();
            foreach (int c in folded) row[c] = cascadedTo[c];
            var own = targets.Where(t => t.TableIndex == ti).ToList();
            object?[]? revised = null;
            foreach (var combo in combos)
            {
                var again = ((RowId Id, object?[] Values)[])combo.Clone();
                again[ti] = (id, asRead);
                eval.Rebind(Flatten(again, again.Length));
                if (statement.Where is not null && !eval.IsTrue(statement.Where))
                {
                    passedOver++;
                    continue;
                }
                again[ti] = (id, row);
                Assign(own, Flatten(again, again.Length), _ => revised ??= (object?[])row.Clone());
            }
            if (revised is not null)
            {
                stillToWrite[(tdef, id)] = new WaitingRow(asRead, revised, assigned, assign);
                UpdateRow(table, id, asRead, revised, stillToWrite, cascaded: false, assigned);
                return;
            }
            stillToWrite.Remove((tdef, id));
            if (folded.Length == 0) table.PassOver(id);
            else UpdateRow(table, id, asRead, row, stillToWrite, cascaded: true);
        }

        var newRowDefaults = new Dictionary<int, RowDefaults>();
        foreach (var (values, (table, provided)) in newRows)
        {
            if (!newRowDefaults.TryGetValue(table.Definition.DefinitionPage, out RowDefaults? defaults))
                newRowDefaults[table.Definition.DefinitionPage] = defaults = DefaultsOf(table.Definition);
            InsertNewRow(table.Name, table, defaults, values, provided);
        }

        int affected = joinRows.Count - passedOver;
        if (_session is not null) _session.RowCount = affected;
        return affected;
    }

    // ACE's 3197, for a row an UPDATE read that another user has deleted by the time it locks the row's page.
    private const string ChangedByAnotherUser =
        "The Microsoft Access database engine stopped the process because you and another user are attempting to "
        + "change the same data at the same time.";

    /// <summary>Whether a joined row's entry for a table is the null row an outer join supplies where the table has
    /// no match. Row id 0/0 is never a data row: page 0 is the database header.</summary>
    private static bool IsNullExtended((RowId Id, object?[] Values) entry) => entry.Id.Equals(default(RowId));

    /// <summary>
    /// Executes DELETE [target.*] FROM tableexpression [WHERE criteria]. The table expression may be a join;
    /// <c>target.*</c> selects which joined table's rows to delete (defaults to the single table). Each
    /// matched target row's index entries are removed and the row is soft-deleted (row id kept, TDEF row
    /// count decremented). @@ROWCOUNT = distinct rows deleted, plus the joined rows where an outer join left the
    /// target without a row, which delete nothing but which ACE counts (verified).
    /// </summary>
    private int ExecuteDelete(DeleteStatement statement)
    {
        _readNames = Planning.ColumnPruning.ReferencedNames(statement, _database.Catalog.Names);
        try
        {
            return Delete(statement);
        }
        finally
        {
            _readNames = null;
        }
    }

    private int Delete(DeleteStatement statement)
    {
        _scalarRunner.OpenSubquerySources(statement);
        var (tables, kinds, ons, groupBases) = ResolveSource(statement.From);
        var columns = tables.SelectMany(t => t.Columns).ToList();

        int ti = DeleteTarget(tables, statement.TargetTable);
        Table target = TargetTable(tables, ti);
        // With no WHERE over one table, ACE empties the table in one go rather than row by row — unless an enforced
        // relationship from another table names it as the parent, when it deletes row by row as below; its own
        // relationships alone leave it emptied in one go (both measured, whole-file diff: WholeFileParityProbeTest).
        // The test is the WHERE's absence, not every row matching: WHERE 1 = 1 deletes row by row. So does a table
        // with a CHECK constraint, pages and all, its checks evaluated as each row goes (verified: whole-file diff,
        // and a check that fails only once some rows are gone). A table holding a complex column takes this path
        // too, and its values' flat rows stay where they are, owned by no row (verified through DAO and ACE's OLE DB
        // alike). No row is read but to be counted.
        // ACE takes the table whole to empty it, and where it is not to be had — another user has it open — deletes
        // row by row after all (measured, locking.md §7.3).
        bool wholeTable = statement.Where is null && statement.From is NamedTable
            && ChildRelationshipsOf(target.Name).All(r => _database.Catalog.Names.Equals(r.Table, target.Name));
        if (wholeTable && target.Definition.CheckConstraints.Count == 0 && target.BeginEmptying())
        {
            int rows = target.Rows(target.DecodeOnly([])).Count();
            target.Truncate();
            if (_session is not null) _session.RowCount = rows;
            return rows;
        }

        // Once the target is resolved and before the joined rows are read, as ACE refuses a read-only database after
        // a missing table (verified).
        target.BeginDelete();
        List<(RowId Id, object?[] Values)[]> joinRows = JoinRows(
            tables, kinds, ons, groupBases, statement.From, statement.Where, asWritten: false, columns);
        CompleteRows(joinRows, tables, new Dictionary<int, HashSet<int>?> { [ti] = null });

        var deleted = new Dictionary<RowId, object?[]>();
        int withoutRow = 0;
        foreach (var combo in joinRows)
        {
            if (IsNullExtended(combo[ti]))
            {
                withoutRow++;
                continue;
            }
            deleted.TryAdd(combo[ti].Id, combo[ti].Values); // one delete per distinct target row
        }

        // Row by row, as ACE goes (measured, locking.md §7.3): each row's page is locked before the row is deleted, and
        // read from the file under the lock, and the row is deleted before the next row's page is locked. A row whose
        // page so read is not the one this connection read it of is taken as read, as ACE takes it (measured,
        // locking.md §6): one another user changed is deleted as it now is, whether or not it still matches the WHERE
        // — a DELETE does not ask again, where an UPDATE does — and one another user deleted is counted, nothing
        // written for it.
        IEnumerable<(RowId Id, object?[] Values)> Locked()
        {
            foreach ((RowId id, object?[] values) in deleted)
                if (!target.LockRow(id, out object?[]? asRead)) yield return (id, values);
                else if (asRead is not null) yield return (id, asRead);
                else target.PassOver(id);
        }

        // Delete the distinct target rows and everything ON DELETE CASCADE reaches, children before parents.
        CascadeDelete(target, Locked());

        int affected = deleted.Count + withoutRow;
        if (_session is not null) _session.RowCount = affected;
        return affected;
    }
}
