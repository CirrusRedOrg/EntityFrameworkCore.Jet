using System.Diagnostics.CodeAnalysis;

namespace LibRed.Sql.Ast;

/// <summary>
/// Base type for every node in the SQL abstract syntax tree, and for the plan nodes built over it. The AST is deliberately
/// decoupled from the ANTLR parse tree: the parser lowers the concrete syntax tree
/// into these nodes so the rest of the engine never depends on the grammar.
/// New SQL features are added by introducing new node types here.
/// </summary>
/// <remarks>The engine's <c>ColumnPruning.Walk</c> reads every node's public properties by reflection, and the attribute
/// makes trimming and Native AOT keep them: a property trimmed away would be a clause the walk silently misses, whose
/// columns would then read as null.</remarks>
[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
public abstract record SqlNode;
