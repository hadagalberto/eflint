using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using EfLint.Infrastructure;

namespace EfLint.Analyzers;

/// <summary>
/// EFL3003: <c>ExecuteDelete</c>/<c>ExecuteUpdate</c> (and their async forms) on a query
/// that is a whole <c>DbSet&lt;T&gt;</c>. EF Core translates it to a DELETE or UPDATE without a
/// WHERE clause. The receiver chain is walked through operators that never remove rows
/// (AsNoTracking, TagWith, OrderBy, or Where with a constant true predicate); other
/// operators such as Take or Join are treated as filters. A receiver whose static type is <c>DbSet&lt;T&gt;</c> is a
/// whole table by type, even through a local; an <c>IQueryable&lt;T&gt;</c> local may have
/// been filtered elsewhere and is not reported.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class UnfilteredBulkWriteAnalyzer : DiagnosticAnalyzer
{
    private static readonly HashSet<string> BulkWriteNames = new()
    {
        "ExecuteDelete", "ExecuteDeleteAsync", "ExecuteUpdate", "ExecuteUpdateAsync",
    };

    // Operators that keep every row of their source.
    private static readonly HashSet<string> RowPreservingNames = new()
    {
        "AsNoTracking", "AsNoTrackingWithIdentityResolution", "AsTracking", "AsQueryable",
        "IgnoreAutoIncludes", "IgnoreQueryFilters", "TagWith", "TagWithCallSite",
        "AsSplitQuery", "AsSingleQuery", "Include", "ThenInclude",
        "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending",
    };

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(EfLintDiagnostics.UnfilteredBulkWrite);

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
        if (!BulkWriteNames.Contains(method.Name)
            || !IsEfExtension(method, symbols)
            || invocation.Arguments.Length == 0)
        {
            return;
        }

        var source = GetSource(invocation);
        if (source is null)
        {
            return;
        }

        var table = FindWholeTable(source, symbols);
        if (table is null)
        {
            return;
        }

        var options = EfLintOptions.Create(context.Options, invocation.Syntax.SyntaxTree);
        if (!options.IsRuleEnabled(EfLintDiagnostics.UnfilteredBulkWriteId))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            EfLintDiagnostics.UnfilteredBulkWrite,
            SyncOverAsyncAnalyzer.GetNameLocation(invocation),
            method.Name,
            table.TypeArguments.Length > 0 ? table.TypeArguments[0].Name : table.Name));
    }

    /// <summary>
    /// The <c>DbSet&lt;T&gt;</c> type when <paramref name="source"/> is a whole table, walking
    /// back through row-preserving operators; otherwise null.
    /// </summary>
    private static INamedTypeSymbol? FindWholeTable(IOperation source, EfSymbols symbols)
    {
        var current = RawSqlHelpers.Unwrap(source);
        while (true)
        {
            if (symbols.IsDbSetType(current.Type))
            {
                return (INamedTypeSymbol)current.Type!;
            }

            if (current is not IInvocationOperation call
                || !IsQueryableOperator(call.TargetMethod, symbols)
                || (!RowPreservingNames.Contains(call.TargetMethod.Name) && !IsAlwaysTrueWhere(call)))
            {
                return null;
            }

            var next = GetSource(call);
            if (next is null)
            {
                return null;
            }

            current = RawSqlHelpers.Unwrap(next);
        }
    }

    private static IOperation? GetSource(IInvocationOperation call) =>
        call.Instance ?? call.Arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal == 0)?.Value;

    private static bool IsAlwaysTrueWhere(IInvocationOperation call)
    {
        return call.TargetMethod.Name == "Where" && call.Arguments.Any(argument =>
            RawSqlHelpers.Unwrap(argument.Value) is IAnonymousFunctionOperation { Body.Operations: { Length: 1 } operations }
            && operations[0] is IReturnOperation { ReturnedValue.ConstantValue: { HasValue: true, Value: true } });
    }

    private static bool IsEfExtension(IMethodSymbol method, EfSymbols symbols)
    {
        var containing = (method.ReducedFrom ?? method).ContainingType;
        return SymbolEqualityComparer.Default.Equals(containing, symbols.RelationalQueryableExtensions)
            || SymbolEqualityComparer.Default.Equals(containing, symbols.EntityFrameworkQueryableExtensions);
    }

    private static bool IsQueryableOperator(IMethodSymbol method, EfSymbols symbols)
    {
        if (IsEfExtension(method, symbols))
        {
            return true;
        }

        var containing = (method.ReducedFrom ?? method).ContainingType;
        var ns = containing?.ContainingNamespace;
        return containing?.Name == "Queryable" && ns?.Name == "Linq" && ns.ContainingNamespace?.Name == "System";
    }
}
