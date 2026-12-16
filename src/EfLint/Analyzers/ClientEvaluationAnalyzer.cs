using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using EfLint.Infrastructure;

namespace EfLint.Analyzers;

/// <summary>
/// EFL2003: user-defined methods called inside query lambdas with a row (a query lambda
/// parameter) as receiver or argument cannot be translated to SQL by the EF Core provider.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ClientEvaluationAnalyzer : DiagnosticAnalyzer
{
    private static readonly HashSet<string> LambdaOperatorNames = new()
    {
        "Where", "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending",
        "Select", "SelectMany", "Any", "All", "Count", "LongCount", "First",
        "FirstOrDefault", "Single", "SingleOrDefault", "Last", "LastOrDefault",
        "Sum", "Min", "Max", "Average", "Contains",
    };

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(EfLintDiagnostics.ClientEvaluation);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);

        context.RegisterCompilationStartAction(startContext =>
        {
            var symbols = EfSymbols.Create(startContext.Compilation);
            if (!symbols.HasEntityFrameworkCore)
            {
                return;
            }

            startContext.RegisterOperationAction(
                operationContext => AnalyzeInvocation(operationContext, symbols),
                OperationKind.Invocation);
        });
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context, EfSymbols symbols)
    {
        var invocation = (IInvocationOperation)context.Operation;
        var method = invocation.TargetMethod;

        if ((!EfOperationHelpers.IsUserDefinedMethod(method) && !IsUnmappedBclMethod(method, symbols))
            || symbols.HasDbFunctionAttribute(method))
        {
            return;
        }

        var rowLambdas = QueryLambdaHelpers.GetRowLambdas(invocation, symbols);
        if (rowLambdas.Count == 0)
        {
            return;
        }

        // EF Core's funcletizer evaluates every subexpression that does not depend on a
        // row (the query lambda's parameters) before translation and sends the result as
        // a parameter: Where(p => p.Title == Normalize(input)) runs Normalize once on the
        // client and works. Only a call fed by the row cannot be evaluated that way.
        if (!DependsOnRow(invocation, rowLambdas))
        {
            return;
        }

        // EF Core evaluates the outermost final projection on the client after
        // translating the query, so user methods there are supported.
        if (IsAllowedFinalProjection(invocation, symbols))
        {
            return;
        }

        var options = EfLintOptions.Create(context.Options, invocation.Syntax.SyntaxTree);
        if (!options.IsRuleEnabled(EfLintDiagnostics.ClientEvaluationId))
        {
            return;
        }

        var location = invocation.Syntax is InvocationExpressionSyntax syntax
            ? syntax.Expression switch
            {
                MemberAccessExpressionSyntax member => member.Name.GetLocation(),
                SimpleNameSyntax simple => simple.GetLocation(),
                _ => syntax.GetLocation(),
            }
            : invocation.Syntax.GetLocation();

        context.ReportDiagnostic(Diagnostic.Create(
            EfLintDiagnostics.ClientEvaluation,
            location,
            method.Name));
    }

    private static bool IsUnmappedBclMethod(IMethodSymbol method, EfSymbols symbols)
    {
        // Keep known provider translations and the string comparisons covered by EFL2007.
        // https://learn.microsoft.com/ef/core/providers/sql-server/functions
        // https://learn.microsoft.com/ef/core/providers/sqlite/functions
        // https://www.npgsql.org/efcore/mapping/translations.html
        var type = method.ContainingType;
        var name = method.Name;
        if (type.SpecialType == SpecialType.System_String)
        {
            return name is not ("Compare" or "CompareTo" or "Concat" or "Contains" or "EndsWith" or "Equals"
                or "IndexOf" or "IsNullOrEmpty" or "IsNullOrWhiteSpace" or "Join" or "LastIndexOf"
                or "PadLeft" or "PadRight" or "Replace" or "StartsWith" or "Substring" or "ToLower"
                or "ToLowerInvariant" or "ToUpper" or "ToUpperInvariant" or "ToString" or "Trim" or "TrimEnd" or "TrimStart");
        }

        if (type.SpecialType == SpecialType.System_DateTime)
        {
            return name is not ("Add" or "AddDays" or "AddHours" or "AddMilliseconds" or "AddMinutes" or "AddMonths"
                or "AddSeconds" or "AddTicks" or "AddYears" or "Compare" or "CompareTo" or "Equals" or "SpecifyKind"
                or "Subtract" or "ToLocalTime" or "ToString" or "ToUniversalTime");
        }

        if (SymbolEqualityComparer.Default.Equals(type, symbols.Math)
            || SymbolEqualityComparer.Default.Equals(type, symbols.MathF))
        {
            return name is not ("Abs" or "Acos" or "Acosh" or "Asin" or "Asinh" or "Atan" or "Atan2" or "Atanh"
                or "Ceiling" or "Clamp" or "Cos" or "Cosh" or "Exp" or "Floor" or "Log" or "Log2" or "Log10"
                or "Max" or "Min" or "Pow" or "Round" or "Sign" or "Sin" or "Sinh" or "Sqrt" or "Tan" or "Tanh" or "Truncate");
        }

        return false;
    }

    private static bool DependsOnRow(IInvocationOperation invocation, List<IAnonymousFunctionOperation> rowLambdas)
    {
        if (invocation.Instance is not null && ReferencesRowParameter(invocation.Instance, rowLambdas))
        {
            return true;
        }

        foreach (var argument in invocation.Arguments)
        {
            if (ReferencesRowParameter(argument.Value, rowLambdas))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ReferencesRowParameter(IOperation operation, List<IAnonymousFunctionOperation> rowLambdas)
    {
        foreach (var node in operation.DescendantsAndSelf())
        {
            if (node is not IParameterReferenceOperation reference)
            {
                continue;
            }

            foreach (var lambda in rowLambdas)
            {
                if (SymbolEqualityComparer.Default.Equals(reference.Parameter.ContainingSymbol, lambda.Symbol))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// True when the invocation lives only in EF Select lambdas and the outermost one
    /// is the final projection of the query (nothing composes another operator after
    /// it). Any enclosing Where/OrderBy/subquery lambda makes client evaluation
    /// non-translatable, so those are still reported.
    /// </summary>
    private static bool IsAllowedFinalProjection(IOperation invocation, EfSymbols symbols)
    {
        var sawNonSelectLambda = false;
        IInvocationOperation? outermostSelect = null;

        IOperation current = invocation;
        while (current.Parent is not null)
        {
            current = current.Parent;
            if (current is not IAnonymousFunctionOperation)
            {
                continue;
            }

            var parent = current.Parent;
            while (parent is IConversionOperation or IParenthesizedOperation)
            {
                parent = parent.Parent!;
            }

            if (parent is not IArgumentOperation argument
                || argument.Parent is not IInvocationOperation owner
                || !LambdaOperatorNames.Contains(owner.TargetMethod.Name))
            {
                continue;
            }

            var source = owner.Instance
                ?? owner.Arguments.FirstOrDefault(a => symbols.IsQueryableType(a.Parameter?.Type))?.Value;
            if (source is null || !QueryChain.IsEfQuery(source, symbols))
            {
                continue;
            }

            if (owner.TargetMethod.Name is "Select" or "SelectMany")
            {
                outermostSelect = owner;
            }
            else
            {
                sawNonSelectLambda = true;
            }
        }

        return !sawNonSelectLambda
            && outermostSelect is not null
            && IsFinalProjection(outermostSelect, symbols);
    }

    private static bool IsFinalProjection(IInvocationOperation select, EfSymbols symbols)
    {
        IOperation current = select;
        while (current.Parent is not null)
        {
            var parent = current.Parent;
            if (parent is IConversionOperation or IParenthesizedOperation)
            {
                current = parent;
                continue;
            }

            // An extension-method receiver is wrapped in an IArgumentOperation.
            var owner = parent switch
            {
                IInvocationOperation invocation => invocation,
                IArgumentOperation argument => argument.Parent as IInvocationOperation,
                _ => null,
            };
            if (owner is null
                || !(ReferenceEquals(owner.Instance, current)
                    || owner.Arguments.Any(argument => ReferenceEquals(argument.Value, current))))
            {
                // Assignment, materialization into a variable, etc. ends the query.
                return true;
            }

            // A subsequent predicate consumes the projected value in SQL even
            // when the operator is terminal, for example First(predicate).
            // Aggregate operators likewise consume the value without a predicate.
            return !QueryChain.IsEfQuery(owner, symbols)
                && !(QueryChain.IsMaterializer(owner.TargetMethod, symbols)
                    && (owner.TargetMethod.Name is "Sum" or "SumAsync" or "Min" or "MinAsync"
                        or "Max" or "MaxAsync" or "Average" or "AverageAsync" or "All" or "AllAsync"
                        or "Contains" or "ContainsAsync"
                        || owner.Arguments.Any(argument => argument.Parameter?.Name == "predicate")));
        }

        return true;
    }
}
