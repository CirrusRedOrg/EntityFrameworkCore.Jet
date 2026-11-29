using Antlr4.Runtime;
using LibRed.Sql.Ast;
using LibRed.Sql.Grammar;

namespace LibRed.Sql.Parsing;

/// <summary>
/// Default <see cref="ISqlParser"/>: runs the ANTLR-generated lexer/parser for the Access
/// SQL grammar and lowers the parse tree into the AST via <see cref="AstBuilder"/>.
/// </summary>
public sealed class AntlrSqlParser : ISqlParser
{
    public SqlStatement ParseStatement(string sql)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);

        var errors = new ThrowingErrorListener();

        var lexer = new AccessSqlLexer(new AntlrInputStream(sql));
        lexer.RemoveErrorListeners();
        lexer.AddErrorListener(errors);

        var parser = new AccessSqlParser(new CommonTokenStream(lexer));
        parser.ErrorHandler = errors;
        parser.RemoveErrorListeners();
        parser.AddErrorListener(errors);

        return AstBuilder.Build(parser.statement());
    }

    public bool IsStatementless(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql)) return true;

        // An ASCII letter always starts a keyword or identifier, never skipped trivia. The statement
        // parser still lexes and validates it; no second lexer is needed just to prove a token exists.
        if (char.IsAsciiLetter(sql.AsSpan().TrimStart()[0])) return false;

        // Ask the lexer, not a text scan: WS/LINE_COMMENT/BLOCK_COMMENT are `-> skip`, so text made only of
        // those produces no tokens at all. Anything else yields at least one, and a `--` inside a string
        // literal stays part of that literal's token rather than starting a comment.
        var lexer = new AccessSqlLexer(new AntlrInputStream(sql));
        lexer.RemoveErrorListeners();   // a malformed statement is ParseStatement's error to report, not ours
        return lexer.NextToken().Type == TokenConstants.EOF;
    }

    public Expression ParseExpression(string sql, string? impliedColumn = null) => impliedColumn is null
        ? AstBuilder.BuildExpression(ExpressionTree(sql))
        : Criterion(AstBuilder.BuildExpression(ExpressionTree(WithImpliedOperand(sql, impliedColumn))),
            new ColumnReference(null, impliedColumn));

    /// <summary><paramref name="sql"/> with <paramref name="column"/> written in front of every comparison, BETWEEN,
    /// IN, LIKE or IS that starts a term — at the start, after an opening parenthesis, after AND, OR, XOR, EQV or IMP,
    /// and after a NOT that itself starts one (an infix NOT, as in <c>[V] Not Between</c>, has its operand).</summary>
    private static string WithImpliedOperand(string sql, string column)
    {
        var lexer = new AccessSqlLexer(new AntlrInputStream(sql)) { Comments = false };
        lexer.RemoveErrorListeners();   // a malformed rule is the parse's error to report
        var text = new System.Text.StringBuilder(sql);
        int inserted = 0;
        bool termStarts = true;
        foreach (IToken token in lexer.GetAllTokens())
        {
            if (termStarts && token.Type is AccessSqlLexer.EQ or AccessSqlLexer.NEQ or AccessSqlLexer.LT
                    or AccessSqlLexer.LTE or AccessSqlLexer.GT or AccessSqlLexer.GTE
                    or AccessSqlLexer.BETWEEN or AccessSqlLexer.IN or AccessSqlLexer.LIKE or AccessSqlLexer.IS)
            {
                string operand = $"[{column}] ";
                text.Insert(token.StartIndex + inserted, operand);
                inserted += operand.Length;
            }
            termStarts = token.Type is AccessSqlLexer.LPAREN or AccessSqlLexer.AND or AccessSqlLexer.OR
                    or AccessSqlLexer.XOR or AccessSqlLexer.EQV or AccessSqlLexer.IMP
                || token.Type == AccessSqlLexer.NOT && termStarts;
        }
        return text.ToString();
    }

    /// <summary>A field rule's terms — the operands of its AND, OR, XOR, EQV, IMP and NOT — each a predicate, or else
    /// compared with <paramref name="column"/> for equality.</summary>
    private static Expression Criterion(Expression rule, ColumnReference column) => rule switch
    {
        BinaryExpression { Operator: BinaryOperator.And or BinaryOperator.Or or BinaryOperator.Xor
            or BinaryOperator.Eqv or BinaryOperator.Imp } logical =>
            logical with { Left = Criterion(logical.Left, column), Right = Criterion(logical.Right, column) },
        UnaryExpression { Operator: UnaryOperator.Not } not => not with { Operand = Criterion(not.Operand, column) },
        BinaryExpression { Operator: BinaryOperator.Equal or BinaryOperator.NotEqual or BinaryOperator.LessThan
            or BinaryOperator.LessThanOrEqual or BinaryOperator.GreaterThan or BinaryOperator.GreaterThanOrEqual
            or BinaryOperator.Like or BinaryOperator.In } => rule,
        UnaryExpression { Operator: UnaryOperator.IsNull or UnaryOperator.IsNotNull } => rule,
        BetweenExpression or InListExpression or InSubqueryExpression or ExistsExpression => rule,
        _ => new BinaryExpression(BinaryOperator.Equal, column, rule),
    };

    /// <summary>The parse tree of a standalone expression, before it is lowered to the AST — for a caller that needs
    /// the text as written (its tokens) as well as its structure. Such text is stored text — a DEFAULT, a CHECK —
    /// so it is read without comments, as ACE reads it.</summary>
    internal static AccessSqlParser.ExpressionContext ExpressionTree(string sql)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);

        var errors = new ThrowingErrorListener();

        var lexer = new AccessSqlLexer(new AntlrInputStream(sql)) { Comments = false };
        lexer.RemoveErrorListeners();
        lexer.AddErrorListener(errors);

        var parser = new AccessSqlParser(new CommonTokenStream(lexer));
        parser.ErrorHandler = errors;
        parser.RemoveErrorListeners();
        parser.AddErrorListener(errors);

        return parser.standaloneExpression().expression();
    }

    private sealed class ThrowingErrorListener : DefaultErrorStrategy, IAntlrErrorListener<int>, IAntlrErrorListener<IToken>
    {
        // Parsing already stops at the first reported error. ANTLR's eager loop/optional-rule
        // recovery checks do no useful recovery here; normal matching/prediction still reports errors.
        public override void Sync(Parser recognizer) { }

        public void SyntaxError(TextWriter output, IRecognizer recognizer, int offendingSymbol,
            int line, int charPositionInLine, string msg, RecognitionException e) =>
            throw new SqlParseException(msg, line, charPositionInLine);

        public void SyntaxError(TextWriter output, IRecognizer recognizer, IToken offendingSymbol,
            int line, int charPositionInLine, string msg, RecognitionException e) =>
            throw new SqlParseException(msg, line, charPositionInLine);
    }
}
