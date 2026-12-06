using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace EfLint.Infrastructure;

/// <summary>Shared IOperation helpers for the raw-SQL analyzers.</summary>
internal static class RawSqlHelpers
{
    public static IOperation Unwrap(IOperation operation)
    {
        var current = operation;
        while (true)
        {
            switch (current)
            {
                case IConversionOperation conversion:
                    current = conversion.Operand;
                    continue;
                case IParenthesizedOperation parenthesized:
                    current = parenthesized.Operand;
                    continue;
                case IAwaitOperation awaitOperation:
                    current = awaitOperation.Operation;
                    continue;
                default:
                    return current;
            }
        }
    }

    /// <summary>
    /// Returns the string-valued SQL argument of a raw SQL invocation. Every
    /// verified EF Core raw SQL overload has the SQL text as its first argument.
    /// </summary>
    public static IArgumentOperation? GetSqlArgument(IInvocationOperation invocation)
    {
        foreach (var argument in invocation.Arguments)
        {
            if (argument.Parameter?.Type.SpecialType == SpecialType.System_String)
            {
                return argument;
            }
        }

        return invocation.Arguments.FirstOrDefault();
    }

    /// <summary>
    /// True when the SQL expression embeds at least one value that is not a
    /// compile-time constant. Interpolations, string concatenation,
    /// <c>string.Concat</c> and <c>string.Format</c> are recognized.
    /// </summary>
    public static bool ContainsNonConstantValue(IOperation operation)
    {
        var value = Unwrap(operation);

        switch (value)
        {
            case IInterpolatedStringOperation interpolated:
                foreach (var part in interpolated.Parts)
                {
                    if (part is IInterpolationOperation interpolation && !IsConstant(interpolation.Expression))
                    {
                        return true;
                    }
                }

                return false;

            case IBinaryOperation binary
                when binary.OperatorKind == BinaryOperatorKind.Add && binary.Type?.SpecialType == SpecialType.System_String:
                return !IsConstant(binary.LeftOperand) || !IsConstant(binary.RightOperand);

            case IInvocationOperation invocation when IsStringComposition(invocation.TargetMethod):
                return invocation.Arguments.Any(argument => !IsConstant(argument.Value));

            case IConditionalOperation conditional:
                return (conditional.WhenTrue is not null && ContainsNonConstantValue(conditional.WhenTrue))
                    || (conditional.WhenFalse is not null && ContainsNonConstantValue(conditional.WhenFalse));

            default:
                return false;
        }
    }

    /// <summary>
    /// Splits an interpolated string or a string concatenation into literal SQL text and
    /// holes (null entries). Constant string operands of a concatenation are text; every
    /// other operand, constant interpolations included, is a hole because the
    /// FormattableString overloads would turn it into a parameter.
    /// </summary>
    public static bool TryGetSqlParts(IOperation operation, out List<string?> parts)
    {
        parts = new List<string?>();
        var value = Unwrap(operation);
        switch (value)
        {
            case IInterpolatedStringOperation interpolated:
                foreach (var part in interpolated.Parts)
                {
                    switch (part)
                    {
                        case IInterpolatedStringTextOperation text:
                            parts.Add(text.Text.ConstantValue.Value as string ?? string.Empty);
                            break;
                        case IInterpolationOperation:
                            parts.Add(null);
                            break;
                        default:
                            return false;
                    }
                }

                return true;

            case IBinaryOperation binary
                when binary.OperatorKind == BinaryOperatorKind.Add && binary.Type?.SpecialType == SpecialType.System_String:
                FlattenConcatenation(binary, parts);
                return true;

            default:
                return false;
        }
    }

    private static void FlattenConcatenation(IOperation operation, List<string?> parts)
    {
        var pending = new Stack<IOperation>();
        pending.Push(operation);
        while (pending.Count > 0)
        {
            var value = Unwrap(pending.Pop());
            if (value is IBinaryOperation { OperatorKind: BinaryOperatorKind.Add, Type.SpecialType: SpecialType.System_String } binary)
            {
                pending.Push(binary.RightOperand);
                pending.Push(binary.LeftOperand);
            }
            else
            {
                parts.Add(value is ILiteralOperation && value.ConstantValue.Value is string text ? text : null);
            }
        }
    }

    private static bool IsConstant(IOperation operation)
    {
        return Unwrap(operation).ConstantValue.HasValue;
    }

    private static bool IsStringComposition(IMethodSymbol method)
    {
        var containing = method.ContainingType;
        return containing?.SpecialType == SpecialType.System_String
            && (method.Name == "Format" || method.Name == "Concat");
    }
}
