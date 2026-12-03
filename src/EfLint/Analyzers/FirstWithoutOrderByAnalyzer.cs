using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using EfLint.Infrastructure;

namespace EfLint.Analyzers;

/// <summary>
/// EFL1005: First/Last (sync and async) without an explicit ordering.
/// <para>
/// <c>First</c>/<c>FirstOrDefault</c> are reported only when the query has neither an
/// ordering nor a filter (a predicate argument or a <c>Where</c> in the chain). That is the
/// same condition as EF Core's own <c>CoreEventId.FirstWithoutOrderByAndFilterWarning</c>:
/// a filtered lookup such as <c>First(p =&gt; p.Id == id)</c> is usually deterministic. The
/// option <c>eflint.EFL1005.includeFiltered = true</c> reports filtered queries too.
/// <c>Last</c>/<c>LastOrDefault</c> are always reported without an ordering: EF Core
/// cannot translate them and throws.
/// </para>
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class FirstWithoutOrderByAnalyzer : DiagnosticAnalyzer
{
    private const int MaxChainDepth = 64;

    internal const string IncludeFilteredOption = "eflint.EFL1005.includeFiltered";

    private static readonly ImmutableHashSet<string> FirstNames = ImmutableHashSet.Create(
        "First", "FirstOrDefault", "FirstAsync", "FirstOrDefaultAsync");

    private static readonly ImmutableHashSet<string> LastNames = ImmutableHashSet.Create(
        "Last", "LastOrDefault", "LastAsync", "LastOrDefaultAsync");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(EfLintDiagnostics.FirstWithoutOrderBy);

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
        var name = invocation.TargetMethod.Name;
        var isLast = LastNames.Contains(name);
        if (!isLast && !FirstNames.Contains(name))
        {
            return;
        }

        // First/Last materialize a query: the EF query is the receiver/source, not the
        // invocation itself.
        var source = GetQuerySource(invocation, symbols);
        if (source is null || !QueryChain.IsEfQuery(source, symbols))
        {
            return;
        }

        var (hasOrdering, hasFilter) = InspectChain(source, symbols);
        if (hasOrdering)
        {
            return;
        }

        var options = EfLintOptions.Create(context.Options, invocation.Syntax.SyntaxTree);
        if (!options.IsRuleEnabled(EfLintDiagnostics.FirstWithoutOrderById))
        {
            return;
        }

        var isFiltered = hasFilter || HasPredicateArgument(invocation, source);
        if (!isLast && isFiltered && !options.GetBool(IncludeFilteredOption, defaultValue: false))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            EfLintDiagnostics.FirstWithoutOrderBy,
            GetNameLocation(invocation),
            name));
    }

    /// <summary>
    /// Walks the query chain below the materializer looking for an ordering operator and
    /// for a filter (<c>Where</c>).
    /// </summary>
    private static (bool HasOrdering, bool HasFilter) InspectChain(IOperation source, EfSymbols symbols)
    {
        var hasFilter = false;
        var current = RawSqlHelpers.Unwrap(source);
        for (var depth = 0; depth < MaxChainDepth && current is not null; depth++)
        {
            if (current is IInvocationOperation invocation)
            {
                if (IsOrderingOperator(invocation.TargetMethod, symbols))
                {
                    return (true, hasFilter);
                }

                hasFilter |= QueryChain.IsQueryOperatorNamed(invocation.TargetMethod, symbols, "Where");

                var next = GetQuerySource(invocation, symbols);
                if (next is null)
                {
                    return (false, hasFilter);
                }

                current = RawSqlHelpers.Unwrap(next);
                continue;
            }

            if (current is IMemberReferenceOperation member && member.Instance is not null)
            {
                current = RawSqlHelpers.Unwrap(member.Instance);
                continue;
            }

            return (false, hasFilter);
        }

        return (false, hasFilter);
    }

    /// <summary>True when the materializer itself takes a predicate: <c>First(p =&gt; p.Id == id)</c>.</summary>
    private static bool HasPredicateArgument(IInvocationOperation invocation, IOperation source)
    {
        foreach (var argument in invocation.Arguments)
        {
            if (ReferenceEquals(argument.Value, source) || argument.Parameter is null)
            {
                continue;
            }

            if (argument.Parameter.Type is INamedTypeSymbol { Name: "Expression" or "Func" })
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsOrderingOperator(IMethodSymbol method, EfSymbols symbols)
    {
        return QueryChain.IsQueryOperatorNamed(method, symbols, "OrderBy")
            || QueryChain.IsQueryOperatorNamed(method, symbols, "OrderByDescending")
            || QueryChain.IsQueryOperatorNamed(method, symbols, "ThenBy")
            || QueryChain.IsQueryOperatorNamed(method, symbols, "ThenByDescending");
    }

    /// <summary>Returns the queryable receiver of an invocation (instance or LINQ source argument).</summary>
    private static IOperation? GetQuerySource(IInvocationOperation invocation, EfSymbols symbols)
    {
        if (invocation.Instance is not null && symbols.IsQueryableType(invocation.Instance.Type))
        {
            return invocation.Instance;
        }

        foreach (var argument in invocation.Arguments)
        {
            if (symbols.IsQueryableType(argument.Value.Type)
                || symbols.IsQueryableType(argument.Parameter?.Type))
            {
                return argument.Value;
            }
        }

        return null;
    }

    private static Location GetNameLocation(IInvocationOperation invocation)
    {
        if (invocation.Syntax is InvocationExpressionSyntax syntax)
        {
            return syntax.Expression switch
            {
                MemberAccessExpressionSyntax member => member.Name.GetLocation(),
                SimpleNameSyntax simple => simple.GetLocation(),
                _ => syntax.GetLocation(),
            };
        }

        return invocation.Syntax.GetLocation();
    }
}
