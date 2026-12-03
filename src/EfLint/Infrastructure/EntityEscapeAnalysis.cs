using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace EfLint.Infrastructure;

/// <summary>
/// Conservative, intra-method escape analysis for values that may hold tracked entities.
/// <para>
/// A value "escapes" when an entity it holds (or an element of a collection it holds) can
/// be observed after the method returns, or can be modified in a way the analysis cannot
/// see: it is returned or yielded, stored in a field, property, array element or
/// <c>out</c>/<c>ref</c> parameter, passed to a method that is not a LINQ operator, used
/// as the receiver of a non-BCL method, or used in any shape this class does not
/// recognize. Only shapes that are proven to be read-only are treated as non-escaping;
/// everything else is assumed to escape.
/// </para>
/// </summary>
internal static class EntityEscapeAnalysis
{
    private const int MaxParentDepth = 64;

    /// <summary>
    /// True when <paramref name="value"/> (the materializing call) or any local, loop
    /// variable or lambda parameter that receives it may let an entity leave the method or
    /// be modified.
    /// </summary>
    public static bool Escapes(IOperation value, IOperation function, EfSymbols symbols)
    {
        var pending = new Queue<ISymbol>();
        var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);

        if (ClassifyUsage(value, symbols, pending))
        {
            return true;
        }

        while (pending.Count > 0)
        {
            var symbol = pending.Dequeue();
            if (!seen.Add(symbol))
            {
                continue;
            }

            foreach (var node in function.DescendantsAndSelf())
            {
                var isReference = node switch
                {
                    ILocalReferenceOperation local => SymbolEqualityComparer.Default.Equals(local.Local, symbol),
                    IParameterReferenceOperation parameter => SymbolEqualityComparer.Default.Equals(parameter.Parameter, symbol),
                    _ => false,
                };

                if (isReference && ClassifyUsage(node, symbols, pending))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Follows a single use of an entity-carrying value up the operation tree. Returns true
    /// when the use lets the entity escape; enqueues symbols that receive the value and
    /// whose own uses must be inspected.
    /// </summary>
    private static bool ClassifyUsage(IOperation value, EfSymbols symbols, Queue<ISymbol> pending)
    {
        var current = value;
        for (var depth = 0; depth < MaxParentDepth; depth++)
        {
            // A value whose type cannot hold an entity (int, bool, string, enum, ...) ends
            // the walk: nothing that flows from it can reach a tracked entity.
            if (!CanCarryEntity(current.Type))
            {
                return false;
            }

            var parent = current.Parent;
            if (parent is null)
            {
                return true;
            }

            switch (parent)
            {
                case IConversionOperation:
                case IParenthesizedOperation:
                case IAwaitOperation:
                    current = parent;
                    continue;

                case IConditionalOperation conditional:
                    if (ReferenceEquals(conditional.Condition, current))
                    {
                        return false;
                    }

                    current = parent;
                    continue;

                case ICoalesceOperation:
                    current = parent;
                    continue;

                case IExpressionStatementOperation:
                    // The value is discarded.
                    return false;

                case IBinaryOperation:
                case IIsTypeOperation:
                case IInterpolationOperation:
                    // Comparisons and type tests yield a bool; interpolation calls ToString.
                    return false;

                case IIsPatternOperation pattern:
                    return TrackPatternDeclarations(pattern.Pattern, pending);

                case IReturnOperation returnOperation:
                    return ReturnEscapes(returnOperation, symbols);

                case IVariableInitializerOperation initializer
                    when initializer.Parent is IVariableDeclaratorOperation declarator:
                    pending.Enqueue(declarator.Symbol);
                    return false;

                case ISimpleAssignmentOperation assignment:
                    if (ReferenceEquals(assignment.Target, current))
                    {
                        // The variable is overwritten, not read.
                        return false;
                    }

                    return AssignmentTargetEscapes(assignment.Target, pending);

                case IArgumentOperation argument:
                    if (argument.Parameter?.RefKind is RefKind.Out or RefKind.Ref)
                    {
                        return true;
                    }

                    if (argument.Parent is IInvocationOperation owner && IsLinqOperator(owner.TargetMethod, symbols))
                    {
                        // The elements flow into the LINQ operator's lambdas and its result.
                        TrackLambdaParameters(owner, pending);
                        current = owner;
                        continue;
                    }

                    return true;

                case IInvocationOperation invocation when ReferenceEquals(invocation.Instance, current):
                    if (IsReadOnlyBclMethod(invocation.TargetMethod))
                    {
                        TrackLambdaParameters(invocation, pending);
                        current = invocation;
                        continue;
                    }

                    // An entity method (or any unknown method) may modify the entity or
                    // store it somewhere.
                    return true;

                case IMemberReferenceOperation member when ReferenceEquals(member.Instance, current):
                    if (IsWrittenTo(member))
                    {
                        // blog.Name = ..., list[0] = ..., blog.Count++ or ref blog.Field.
                        return true;
                    }

                    // Reading a member: the member value continues the walk only when it
                    // can itself hold an entity (a navigation, an indexer element).
                    current = member;
                    continue;

                case IForEachLoopOperation loop when ReferenceEquals(loop.Collection, current):
                    return TrackLoopVariables(loop, pending);

                case IArrayElementReferenceOperation element:
                    if (!ReferenceEquals(element.ArrayReference, current))
                    {
                        // Used as an index.
                        return false;
                    }

                    if (IsWrittenTo(element))
                    {
                        return true;
                    }

                    current = element;
                    continue;

                case IConditionalAccessOperation conditionalAccess
                    when ReferenceEquals(conditionalAccess.Operation, current):
                    if (ConditionalAccessInstancesEscape(conditionalAccess, symbols, pending))
                    {
                        return true;
                    }

                    current = conditionalAccess;
                    continue;

                default:
                    // Tuples, anonymous objects, initializers, array or collection creation,
                    // switch expressions, deconstruction, lock/using, throw and anything
                    // else not proven read-only: assume the entity escapes.
                    return true;
            }
        }

        return true;
    }

    /// <summary>
    /// A return inside a lambda passed to a LINQ operator feeds that operator's result,
    /// which is already followed; every other return hands the value to a caller.
    /// </summary>
    private static bool ReturnEscapes(IReturnOperation returnOperation, EfSymbols symbols)
    {
        for (var ancestor = returnOperation.Parent; ancestor is not null; ancestor = ancestor.Parent)
        {
            switch (ancestor)
            {
                case IAnonymousFunctionOperation lambda:
                    return !IsLinqLambda(lambda, symbols);

                case ILocalFunctionOperation:
                case IMethodBodyOperation:
                case IConstructorBodyOperation:
                    return true;
            }
        }

        return true;
    }

    private static bool IsLinqLambda(IAnonymousFunctionOperation lambda, EfSymbols symbols)
    {
        IOperation? current = lambda.Parent;
        while (current is IDelegateCreationOperation or IConversionOperation)
        {
            current = current.Parent;
        }

        return current is IArgumentOperation { Parent: IInvocationOperation owner }
            && IsLinqOperator(owner.TargetMethod, symbols);
    }

    private static bool AssignmentTargetEscapes(IOperation target, Queue<ISymbol> pending)
    {
        switch (target)
        {
            case ILocalReferenceOperation local:
                pending.Enqueue(local.Local);
                return false;

            case IParameterReferenceOperation parameter when parameter.Parameter.RefKind == RefKind.None:
                pending.Enqueue(parameter.Parameter);
                return false;

            case IDiscardOperation:
                return false;

            default:
                // Field, property, array element, out/ref parameter, deconstruction, ...
                return true;
        }
    }

    private static bool TrackLoopVariables(IForEachLoopOperation loop, Queue<ISymbol> pending)
    {
        if (loop.Locals.IsDefaultOrEmpty)
        {
            // foreach over an existing variable (or an unexpected shape): be conservative.
            return true;
        }

        foreach (var local in loop.Locals)
        {
            pending.Enqueue(local);
        }

        return false;
    }

    private static bool TrackPatternDeclarations(IPatternOperation pattern, Queue<ISymbol> pending)
    {
        foreach (var node in pattern.DescendantsAndSelf())
        {
            switch (node)
            {
                case IDeclarationPatternOperation { DeclaredSymbol: { } declared }:
                    pending.Enqueue(declared);
                    break;
                case IRecursivePatternOperation { DeclaredSymbol: { } recursiveDeclared }:
                    pending.Enqueue(recursiveDeclared);
                    break;
            }
        }

        return false;
    }

    private static void TrackLambdaParameters(IInvocationOperation invocation, Queue<ISymbol> pending)
    {
        foreach (var argument in invocation.Arguments)
        {
            var value = argument.Value;
            while (value is IDelegateCreationOperation or IConversionOperation)
            {
                value = value switch
                {
                    IDelegateCreationOperation creation => creation.Target,
                    IConversionOperation conversion => conversion.Operand,
                    _ => value,
                };
            }

            if (value is IAnonymousFunctionOperation lambda)
            {
                foreach (var parameter in lambda.Symbol.Parameters)
                {
                    pending.Enqueue(parameter);
                }
            }
        }
    }

    private static bool ConditionalAccessInstancesEscape(
        IConditionalAccessOperation conditionalAccess,
        EfSymbols symbols,
        Queue<ISymbol> pending)
    {
        foreach (var node in conditionalAccess.WhenNotNull.DescendantsAndSelf())
        {
            if (node is IConditionalAccessInstanceOperation instance
                && ReferenceEquals(FindOwningConditionalAccess(instance), conditionalAccess)
                && ClassifyUsage(instance, symbols, pending))
            {
                return true;
            }
        }

        return false;
    }

    private static IConditionalAccessOperation? FindOwningConditionalAccess(IConditionalAccessInstanceOperation instance)
    {
        for (var parent = instance.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is IConditionalAccessOperation access)
            {
                return access;
            }
        }

        return null;
    }

    /// <summary>True when the member or element is assigned, incremented or passed by reference.</summary>
    private static bool IsWrittenTo(IOperation reference)
    {
        var parent = reference.Parent;
        return parent switch
        {
            IAssignmentOperation assignment => ReferenceEquals(assignment.Target, reference),
            IIncrementOrDecrementOperation => true,
            IArgumentOperation argument => argument.Parameter?.RefKind is RefKind.Ref or RefKind.Out,
            _ => false,
        };
    }

    /// <summary>
    /// LINQ operators (System.Linq.Enumerable/Queryable and the EF Core query extensions)
    /// never store or modify their source elements; they only flow them into their result.
    /// </summary>
    private static bool IsLinqOperator(IMethodSymbol method, EfSymbols symbols)
    {
        var containing = (method.ReducedFrom ?? method).ContainingType;
        if (containing is null)
        {
            return false;
        }

        if (SymbolEqualityComparer.Default.Equals(containing, symbols.EntityFrameworkQueryableExtensions)
            || SymbolEqualityComparer.Default.Equals(containing, symbols.RelationalQueryableExtensions))
        {
            return true;
        }

        return (containing.Name == "Queryable" || containing.Name == "Enumerable")
            && IsNamespace(containing.ContainingNamespace, "System", "Linq");
    }

    /// <summary>
    /// Instance methods of the BCL collections (List&lt;T&gt;.Contains, IndexOf, Find,
    /// ToArray, ...) and of <see cref="object"/> do not modify the elements; their result is
    /// followed when it can carry an entity. Methods declared on user types, including
    /// methods of the entity itself, may change state and are treated as escapes.
    /// </summary>
    private static bool IsReadOnlyBclMethod(IMethodSymbol method)
    {
        var containing = method.ContainingType;
        if (containing is null)
        {
            return false;
        }

        if (containing.SpecialType == SpecialType.System_Object)
        {
            return true;
        }

        foreach (var parameter in method.Parameters)
        {
            // CopyTo(array), TryGetValue(key, out value) and similar copy elements into
            // storage the analysis does not follow.
            if (parameter.RefKind != RefKind.None || parameter.Type is IArrayTypeSymbol)
            {
                return false;
            }
        }

        // ForEach would run arbitrary code per element; it is handled like any lambda
        // argument through TrackLambdaParameters, which follows the element parameter.
        return IsNamespace(containing.ContainingNamespace, "System", "Collections", "Generic");
    }

    private static bool IsNamespace(INamespaceSymbol? ns, params string[] parts)
    {
        for (var i = parts.Length - 1; i >= 0; i--)
        {
            if (ns is null || ns.Name != parts[i])
            {
                return false;
            }

            ns = ns.ContainingNamespace;
        }

        return ns is not null && ns.IsGlobalNamespace;
    }

    /// <summary>
    /// False for types that can never reference an entity: primitives, string, enums and
    /// BCL generic collections whose type arguments are themselves non-carrying.
    /// </summary>
    private static bool CanCarryEntity(ITypeSymbol? type)
    {
        if (type is null)
        {
            return true;
        }

        switch (type.SpecialType)
        {
            case SpecialType.System_Boolean:
            case SpecialType.System_Char:
            case SpecialType.System_SByte:
            case SpecialType.System_Byte:
            case SpecialType.System_Int16:
            case SpecialType.System_UInt16:
            case SpecialType.System_Int32:
            case SpecialType.System_UInt32:
            case SpecialType.System_Int64:
            case SpecialType.System_UInt64:
            case SpecialType.System_Decimal:
            case SpecialType.System_Single:
            case SpecialType.System_Double:
            case SpecialType.System_String:
            case SpecialType.System_DateTime:
            case SpecialType.System_Void:
                return false;
        }

        if (type.TypeKind == TypeKind.Enum)
        {
            return false;
        }

        if (type is INamedTypeSymbol named)
        {
            if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            {
                return CanCarryEntity(named.TypeArguments[0]);
            }

            if (named.IsGenericType
                && (IsNamespace(named.ContainingNamespace, "System", "Collections", "Generic")
                    || IsNamespace(named.ContainingNamespace, "System", "Linq")
                    || IsNamespace(named.ContainingNamespace, "System", "Threading", "Tasks")))
            {
                foreach (var argument in named.TypeArguments)
                {
                    if (CanCarryEntity(argument))
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        if (type is IArrayTypeSymbol array)
        {
            return CanCarryEntity(array.ElementType);
        }

        return true;
    }
}
