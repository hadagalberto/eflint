using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using EfLint.Infrastructure;

namespace EfLint.Analyzers;

/// <summary>
/// EFL2010: <c>.Result</c>, <c>.Wait()</c> or <c>.GetAwaiter().GetResult()</c> on the task
/// returned by an EF Core async method, for example <c>db.Posts.ToListAsync().Result</c>.
/// The task is either the call itself (optionally through <c>ConfigureAwait</c> or
/// <c>AsTask</c>) or a local initialized with it that is not used in between; a local that
/// was awaited, passed to <c>Task.WhenAll</c> or reassigned may already be complete and is
/// not reported.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class BlockingOnEfTaskAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(EfLintDiagnostics.BlockingOnEfTask);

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
                operationContext => AnalyzeResult(operationContext, symbols),
                OperationKind.PropertyReference);
            startContext.RegisterOperationAction(
                operationContext => AnalyzeInvocation(operationContext, symbols),
                OperationKind.Invocation);
        });
    }

    private static void AnalyzeResult(OperationAnalysisContext context, EfSymbols symbols)
    {
        var property = (IPropertyReferenceOperation)context.Operation;
        if (property.Property.Name != "Result"
            || !IsTaskLike(property.Property.ContainingType)
            || property.Instance is null)
        {
            return;
        }

        Report(context, property.Instance, property, "Result", symbols);
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context, EfSymbols symbols)
    {
        var invocation = (IInvocationOperation)context.Operation;
        var method = invocation.TargetMethod;
        if (method.Name == "Wait" && IsTaskLike(method.ContainingType) && invocation.Instance is not null)
        {
            Report(context, invocation.Instance, invocation, "Wait()", symbols);
            return;
        }

        // task.GetAwaiter().GetResult() and task.ConfigureAwait(false).GetAwaiter().GetResult().
        if (method.Name == "GetResult"
            && method.Parameters.Length == 0
            && IsAwaiter(method.ContainingType)
            && invocation.Instance is not null
            && RawSqlHelpers.Unwrap(invocation.Instance) is IInvocationOperation { TargetMethod.Name: "GetAwaiter" } getAwaiter
            && getAwaiter.Instance is not null)
        {
            Report(context, getAwaiter.Instance, invocation, "GetAwaiter().GetResult()", symbols);
        }
    }

    private static void Report(
        OperationAnalysisContext context,
        IOperation taskOperation,
        IOperation blockingOperation,
        string blockingForm,
        EfSymbols symbols)
    {
        var efCall = FindEfAsyncCall(taskOperation, blockingOperation, symbols);
        if (efCall is null)
        {
            return;
        }

        var options = EfLintOptions.Create(context.Options, blockingOperation.Syntax.SyntaxTree);
        if (!options.IsRuleEnabled(EfLintDiagnostics.BlockingOnEfTaskId))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            EfLintDiagnostics.BlockingOnEfTask,
            blockingOperation.Syntax.GetLocation(),
            blockingForm,
            efCall.TargetMethod.Name));
    }

    /// <summary>The EF Core async invocation that produced the task, if it can be proven.</summary>
    private static IInvocationOperation? FindEfAsyncCall(IOperation taskOperation, IOperation use, EfSymbols symbols)
    {
        var current = RawSqlHelpers.Unwrap(taskOperation);

        // Pass through ConfigureAwait(...) and ValueTask.AsTask().
        while (current is IInvocationOperation passThrough
            && passThrough.TargetMethod.Name is "ConfigureAwait" or "AsTask"
            && IsTaskLike(passThrough.TargetMethod.ContainingType)
            && passThrough.Instance is not null)
        {
            current = RawSqlHelpers.Unwrap(passThrough.Instance);
        }

        if (current is ILocalReferenceOperation local)
        {
            current = FindUntouchedInitializer(local, use);
            if (current is null)
            {
                return null;
            }

            current = RawSqlHelpers.Unwrap(current);
        }

        return current is IInvocationOperation call && IsEfAsyncMethod(call.TargetMethod, symbols)
            ? call
            : null;
    }

    /// <summary>
    /// The initializer of <paramref name="local"/> when the local is assigned only there and
    /// is not referenced between its declaration and <paramref name="use"/>.
    /// </summary>
    private static IOperation? FindUntouchedInitializer(ILocalReferenceOperation local, IOperation use)
    {
        var root = local;
        IOperation current = local;
        while (current.Parent is not null)
        {
            current = current.Parent;
        }

        IOperation? initializer = null;
        foreach (var node in current.Descendants())
        {
            switch (node)
            {
                case IVariableDeclaratorOperation declarator
                    when SymbolEqualityComparer.Default.Equals(declarator.Symbol, root.Local):
                    initializer = declarator.Initializer?.Value;
                    break;

                case ILocalReferenceOperation reference
                    when SymbolEqualityComparer.Default.Equals(reference.Local, root.Local)
                        && reference.Syntax != root.Syntax
                        && (reference.Syntax.SpanStart < use.Syntax.SpanStart || reference.IsDeclaration
                            || reference.Parent is ISimpleAssignmentOperation or ICompoundAssignmentOperation):
                    // Used before the blocking call (awaited, passed on) or reassigned.
                    return null;
            }
        }

        return initializer;
    }

    internal static bool IsEfAsyncMethod(IMethodSymbol method, EfSymbols symbols)
    {
        if (!method.Name.EndsWith("Async", System.StringComparison.Ordinal) || !IsTaskLike(method.ReturnType))
        {
            return false;
        }

        var definition = (method.ReducedFrom ?? method).OriginalDefinition;
        var assembly = definition.ContainingAssembly?.Name;
        if (assembly is not null && assembly.StartsWith("Microsoft.EntityFrameworkCore", System.StringComparison.Ordinal))
        {
            return true;
        }

        // A user override of SaveChangesAsync binds to the DbContext declaration, but a
        // method declared on a derived context is checked through what it overrides.
        for (var overridden = definition.OverriddenMethod; overridden is not null; overridden = overridden.OverriddenMethod)
        {
            if (symbols.IsDbContextType(overridden.ContainingType) && overridden.ContainingType.Name == "DbContext")
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsTaskLike(ITypeSymbol? type)
    {
        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        var name = named.OriginalDefinition.Name;
        var ns = named.ContainingNamespace?.ToDisplayString();
        return (name is "Task" or "ValueTask" && ns == "System.Threading.Tasks")
            || (name is "ConfiguredTaskAwaitable" or "ConfiguredValueTaskAwaitable" && ns == "System.Runtime.CompilerServices");
    }

    private static bool IsAwaiter(ITypeSymbol? type)
    {
        return type is INamedTypeSymbol named
            && named.ContainingNamespace?.ToDisplayString() == "System.Runtime.CompilerServices"
            && named.OriginalDefinition.Name is "TaskAwaiter" or "ValueTaskAwaiter" or "ConfiguredTaskAwaiter" or "ConfiguredValueTaskAwaiter";
    }
}
