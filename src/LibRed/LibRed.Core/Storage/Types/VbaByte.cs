using System.Diagnostics.CodeAnalysis;

namespace LibRed.Storage.Types;

/// <summary>What CByte gives: a Byte, which an operator or function takes as the Integer ACE makes it
/// (<see cref="VbaBoolean.Plain"/>), and a query's result hands out as the plain <see cref="byte"/> it holds.</summary>
internal sealed class VbaByte
{
    private static readonly VbaByte[] All = [.. Enumerable.Range(0, 256).Select(value => new VbaByte((byte)value))];

    private VbaByte(byte value) => Value = value;

    public byte Value { get; }

    public static VbaByte Of(byte value) => All[value];

    /// <summary>A type as an operand counts it: a VbaByte as the Integer it is to ACE (<see cref="VbaBoolean.Plain"/>),
    /// any other type as it is.</summary>
    [return: NotNullIfNotNull(nameof(type))]
    public static Type? AsOperand(Type? type) => type == typeof(VbaByte) ? typeof(short) : type;
}
