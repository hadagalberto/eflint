using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace EfLint.Infrastructure;

/// <summary>IOperation helpers shared by the correctness analyzers.</summary>
internal static class EfOperationHelpers
{
    // Operations for one function body are reused within an analyzer pass. Index
    // assignments once per body instead of rescanning every descendant for each
    // local reference (the old behaviour was O(assignments x references)).
    private static readonly ConditionalWeakTable<IOperation, Dictionary<ILocalSymbol, List<(int Position, IOperation Value)>>> LastValueIndex = new();

    // CancellationToken parameters/locals per member body, computed once per body.
    private static readonly ConditionalWeakTable<IOperation, List<ISymbol>> CancellationTokenCandidates = new();

    /// <summary>Returns the innermost function (method, lambda or local function) containing an operation.</summary>
    public static IOperation? FindEnclosingFunction(IOperation operation)
    {
        var current = operation;
        while (current.Parent is not null)
        {
            current = current.Parent;
            switch (current)
            {
                case IAnonymousFunctionOperation:
                case ILocalFunctionOperation:
                case IMethodBodyOperation:
                case IConstructorBodyOperation:
                    return current;
            }
        }

        return null;
    }

    /// <summary>True when the innermost function containing an operation is async.</summary>
    public static bool IsInsideAsyncFunction(IOperation operation)
    {
        var function = FindEnclosingFunction(operation);
        return GetFunctionSymbol(function) is IMethodSymbol method && method.IsAsync;
    }

    public static ISymbol? GetFunctionSymbol(IOperation? function)
    {
        return function switch
        {
            IAnonymousFunctionOperation lambda => lambda.Symbol,
            ILocalFunctionOperation local => local.Symbol,
            IMethodBodyOperation or IConstructorBodyOperation =>
                function.SemanticModel?.GetDeclaredSymbol(function.Syntax) as IMethodSymbol,
            _ => null,
        };
    }

    /// <summary>
    /// Finds a CancellationToken that is lexically in scope at the given operation.
    /// <para>
    /// Candidates are the CancellationToken parameters and locals declared in the
    /// enclosing member (method, lambda and local-function parameters, locals, <c>out var</c>,
    /// pattern, <c>foreach</c>, <c>using</c> and <c>catch</c> variables) plus primary
    /// constructor parameters. Each candidate is then confirmed with a name-filtered
    /// <see cref="SemanticModel.LookupSymbols(int, INamespaceOrTypeSymbol, string, bool)"/>:
    /// a token declared earlier in a sibling block is not in scope, and passing it to the
    /// code fix would produce CS0103. An unfiltered lookup enumerated every type and
    /// namespace in scope once per diagnostic and dominated build time on large projects.
    /// </para>
    /// </summary>
    public static ISymbol? FindCancellationTokenInScope(IOperation operation, EfSymbols symbols)
    {
        var model = operation.SemanticModel;
        if (model is null || symbols.CancellationToken is null)
        {
            return null;
        }

        var usePosition = operation.Syntax.SpanStart;
        var root = GetRootOperation(operation);
        var rootMember = GetFunctionSymbol(root);
        var insideNestedFunction = IsInsideNestedFunction(operation.Syntax);
        ISymbol? best = null;
        var bestPosition = -1;

        foreach (var candidate in GetCancellationTokenCandidates(root, symbols))
        {
            var declarationPosition = GetDeclarationPosition(candidate);
            if (declarationPosition > usePosition || declarationPosition <= bestPosition)
            {
                continue;
            }

            // A parameter of the member itself is in scope everywhere in its body: a local
            // of the same body cannot reuse its name (CS0136). Only a lambda or local
            // function can shadow it, so outside those the lookup is skipped.
            var isMemberParameter = !insideNestedFunction
                && candidate is IParameterSymbol parameter
                && rootMember is not null
                && SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol, rootMember);

            if (isMemberParameter || IsInScope(model, usePosition, candidate))
            {
                best = candidate;
                bestPosition = declarationPosition;
            }
        }

        return best;
    }

    private static bool IsInsideNestedFunction(SyntaxNode node)
    {
        for (var current = node.Parent; current is not null; current = current.Parent)
        {
            switch (current)
            {
                case Microsoft.CodeAnalysis.CSharp.Syntax.AnonymousFunctionExpressionSyntax:
                case Microsoft.CodeAnalysis.CSharp.Syntax.LocalFunctionStatementSyntax:
                    return true;
                case Microsoft.CodeAnalysis.CSharp.Syntax.MemberDeclarationSyntax:
                    return false;
            }
        }

        return false;
    }

    private static bool IsInScope(SemanticModel model, int position, ISymbol candidate)
    {
        foreach (var symbol in model.LookupSymbols(position, name: candidate.Name))
        {
            if (SymbolEqualityComparer.Default.Equals(symbol, candidate))
            {
                return true;
            }
        }

        return false;
    }

    private static IOperation GetRootOperation(IOperation operation)
    {
        var current = operation;
        while (current.Parent is not null)
        {
            current = current.Parent;
        }

        return current;
    }

    private static List<ISymbol> GetCancellationTokenCandidates(IOperation root, EfSymbols symbols)
    {
        return CancellationTokenCandidates.GetValue(root, rootOperation =>
        {
            var candidates = new List<ISymbol>();

            void Add(ISymbol? symbol, ITypeSymbol? type)
            {
                if (symbol is not null && symbols.IsCancellationTokenType(type))
                {
                    candidates.Add(symbol);
                }
            }

            void AddParameters(ISymbol? function)
            {
                if (function is IMethodSymbol method)
                {
                    foreach (var parameter in method.Parameters)
                    {
                        Add(parameter, parameter.Type);
                    }
                }
            }

            var member = GetFunctionSymbol(rootOperation) ?? rootOperation.SemanticModel?.GetDeclaredSymbol(rootOperation.Syntax);
            AddParameters(member);
            AddPrimaryConstructorParameters(member?.ContainingType, Add);

            foreach (var node in rootOperation.DescendantsAndSelf())
            {
                switch (node)
                {
                    case IVariableDeclaratorOperation declarator:
                        Add(declarator.Symbol, declarator.Symbol.Type);
                        break;
                    case ILocalReferenceOperation { IsDeclaration: true } declaration:
                        Add(declaration.Local, declaration.Local.Type);
                        break;
                    case IDeclarationPatternOperation { DeclaredSymbol: ILocalSymbol patternLocal }:
                        Add(patternLocal, patternLocal.Type);
                        break;
                    case IRecursivePatternOperation { DeclaredSymbol: ILocalSymbol recursiveLocal }:
                        Add(recursiveLocal, recursiveLocal.Type);
                        break;
                    case IForEachLoopOperation loop:
                        foreach (var local in loop.Locals)
                        {
                            Add(local, local.Type);
                        }

                        break;
                    case ICatchClauseOperation catchClause:
                        foreach (var local in catchClause.Locals)
                        {
                            Add(local, local.Type);
                        }

                        break;
                    case IAnonymousFunctionOperation lambda:
                        AddParameters(lambda.Symbol);
                        break;
                    case ILocalFunctionOperation localFunction:
                        AddParameters(localFunction.Symbol);
                        break;
                }
            }

            return candidates;
        });
    }

    /// <summary>C# 12 primary constructor parameters are in scope in every instance member.</summary>
    private static void AddPrimaryConstructorParameters(INamedTypeSymbol? type, System.Action<ISymbol?, ITypeSymbol?> add)
    {
        if (type is null)
        {
            return;
        }

        foreach (var constructor in type.InstanceConstructors)
        {
            foreach (var reference in constructor.DeclaringSyntaxReferences)
            {
                if (reference.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax)
                {
                    foreach (var parameter in constructor.Parameters)
                    {
                        add(parameter, parameter.Type);
                    }
                }
            }
        }
    }

    private static int GetDeclarationPosition(ISymbol symbol)
    {
        return symbol.DeclaringSyntaxReferences.Length > 0
            ? symbol.DeclaringSyntaxReferences[0].GetSyntax().SpanStart
            : -1;
    }

    /// <summary>
    /// Returns the last value assigned to a specific local before <paramref name="usePosition"/>
    /// inside a function body. Used for conservative intra-method data flow.
    /// </summary>
    public static IOperation? FindLastValueForSymbol(IOperation body, ILocalSymbol local, int usePosition)
    {
        if (!GetLastValueIndex(body).TryGetValue(local, out var values))
        {
            return null;
        }

        IOperation? best = null;
        var bestPosition = -1;
        foreach (var (position, value) in values)
        {
            if (position <= usePosition && position > bestPosition)
            {
                best = value;
                bestPosition = position;
            }
        }

        return best;
    }

    private static Dictionary<ILocalSymbol, List<(int Position, IOperation Value)>> GetLastValueIndex(IOperation body)
    {
        return LastValueIndex.GetValue(body, static bodyOperation =>
        {
            var index = new Dictionary<ILocalSymbol, List<(int Position, IOperation Value)>>(SymbolEqualityComparer.Default);
            foreach (var node in bodyOperation.DescendantsAndSelf())
            {
                ILocalSymbol? local = null;
                IOperation? value = null;
                switch (node)
                {
                    case IVariableDeclaratorOperation declarator when declarator.Initializer is not null:
                        local = declarator.Symbol;
                        value = declarator.Initializer.Value;
                        break;

                    case ISimpleAssignmentOperation assignment when assignment.Target is ILocalReferenceOperation target:
                        local = target.Local;
                        value = assignment.Value;
                        break;

                    case ICompoundAssignmentOperation compound when compound.Target is ILocalReferenceOperation compoundTarget:
                        local = compoundTarget.Local;
                        value = compound.Value;
                        break;
                }

                if (local is null || value is null)
                {
                    continue;
                }

                if (!index.TryGetValue(local, out var entries))
                {
                    entries = new List<(int Position, IOperation Value)>();
                    index.Add(local, entries);
                }

                entries.Add((node.Syntax.SpanStart, value));
            }

            return index;
        });
    }

    /// <summary>
    /// True when the method is declared in source (a user method) rather than in a
    /// referenced assembly. DbFunction-marked methods are excluded by callers.
    /// </summary>
    public static bool IsUserDefinedMethod(IMethodSymbol method)
    {
        return method.DeclaringSyntaxReferences.Length > 0;
    }

    /// <summary>True when a symbol is declared outside the given lambda.</summary>
    public static bool IsCaptured(IOperation lambda, ISymbol symbol)
    {
        var lambdaSpan = lambda.Syntax.Span;
        foreach (var location in symbol.DeclaringSyntaxReferences)
        {
            if (lambdaSpan.Contains(location.GetSyntax().Span))
            {
                return false;
            }
        }

        return true;
    }
}
