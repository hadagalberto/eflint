using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using EfLint.Infrastructure;

namespace EfLint.Analyzers;

/// <summary>
/// EFL2009: a second operation starts on a DbContext while an earlier one on the same
/// instance has not been awaited. EFL2004 covers lambdas passed to Parallel and
/// Task.WhenAll; this rule covers direct calls and Task.Run.
/// <para>
/// An EF Core async call (or a <c>Task.Run</c>/<c>Task.Factory.StartNew</c> whose lambda
/// uses a captured context) is "pending" when its task is not awaited where it is
/// created. The window in which it is still running is:
/// </para>
/// <list type="bullet">
/// <item>the task stored in a local: up to the next use of that local;</item>
/// <item>the task passed as an argument or array element (<c>Task.WhenAll(a, b)</c>): up to the end of the statement;</item>
/// <item>the task discarded or stored in a field: up to the end of the method.</item>
/// </list>
/// Any EF operation on the same context (field, property, parameter, local or
/// <c>this</c>) that starts in that window is reported. A pending call passed to
/// <c>Add</c> inside a loop is reported too: the next iteration starts it again.
/// A <c>Task.Run</c> that is discarded is reported, because the caller keeps using or
/// disposes the context while it runs.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ConcurrentContextUseAnalyzer : DiagnosticAnalyzer
{
    private enum Holder
    {
        Awaited,
        Returned,
        Local,
        Statement,
        RestOfFunction,
    }

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(EfLintDiagnostics.ConcurrentContextUse);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);

        context.RegisterCompilationStartAction(startContext =>
        {
            var symbols = EfSymbols.Create(startContext.Compilation);
            if (!symbols.HasEntityFrameworkCore || symbols.Task is null)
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
        var started = (IInvocationOperation)context.Operation;
        var isTaskRun = IsTaskRun(started.TargetMethod, symbols);
        if (!isTaskRun && !BlockingOnEfTaskAnalyzer.IsEfAsyncMethod(started.TargetMethod, symbols))
        {
            return;
        }

        // Most EF async calls are awaited where they are made; check that first.
        var (holder, local, use) = ClassifyUse(started);
        if (holder is Holder.Awaited or Holder.Returned)
        {
            return;
        }

        var contextKey = isTaskRun
            ? FindContextUsedByLambda(started, symbols)
            : GetContextKey(started, symbols);
        if (contextKey is null)
        {
            return;
        }

        var function = EfOperationHelpers.FindEnclosingFunction(started);
        if (function is null)
        {
            return;
        }

        var windowStart = started.Syntax.Span.End;
        var windowEnd = holder switch
        {
            Holder.Local => FindNextReference(function, local!, windowStart),
            Holder.Statement => GetStatementEnd(use),
            _ => function.Syntax.Span.End,
        };

        string? message = null;
        Location? location = null;
        var second = FindOperationOnContext(function, contextKey, windowStart, windowEnd, symbols);
        if (second is not null)
        {
            location = GetNameLocation(second);
            message = $"'{Describe(second)}' starts on '{contextKey.Name}' before the earlier '{Describe(started)}' on the same context is awaited";
        }
        else if (holder == Holder.Statement && IsAddInLoop(use, function))
        {
            location = GetNameLocation(started);
            message = $"'{Describe(started)}' on '{contextKey.Name}' is started again in each loop iteration before the previous one is awaited";
        }
        else if (isTaskRun && holder == Holder.RestOfFunction)
        {
            location = GetNameLocation(started);
            message = $"'{Describe(started)}' uses '{contextKey.Name}' on another thread and is not awaited, so the caller can use or dispose the context while it runs";
        }

        if (message is null || location is null)
        {
            return;
        }

        var options = EfLintOptions.Create(context.Options, started.Syntax.SyntaxTree);
        if (!options.IsRuleEnabled(EfLintDiagnostics.ConcurrentContextUseId))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(EfLintDiagnostics.ConcurrentContextUse, location, message));
    }

    /// <summary>How the task produced by <paramref name="started"/> is used where it is created.</summary>
    private static (Holder Holder, ILocalSymbol? Local, IOperation Use) ClassifyUse(IOperation started)
    {
        var current = started;
        while (true)
        {
            var parent = current.Parent;
            switch (parent)
            {
                case IConversionOperation or IParenthesizedOperation:
                    current = parent;
                    continue;
                case IInvocationOperation { TargetMethod.Name: "ConfigureAwait" } configure
                    when configure.Instance == current:
                    current = parent;
                    continue;
                case IAwaitOperation:
                    return (Holder.Awaited, null, parent);
                case IReturnOperation:
                    return (Holder.Returned, null, parent);
                case IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator }:
                    return (Holder.Local, declarator.Symbol, parent);
                case ISimpleAssignmentOperation assignment when assignment.Value == current:
                    return assignment.Target switch
                    {
                        ILocalReferenceOperation target => (Holder.Local, target.Local, parent),
                        _ => (Holder.RestOfFunction, null, parent),
                    };
                case IExpressionStatementOperation:
                    return (Holder.RestOfFunction, null, parent);
                case null:
                    return (Holder.Returned, null, current);
                default:
                    return (Holder.Statement, null, parent);
            }
        }
    }

    /// <summary>The start of the first reference to <paramref name="local"/> after <paramref name="position"/>.</summary>
    private static int FindNextReference(IOperation function, ILocalSymbol local, int position)
    {
        var next = function.Syntax.Span.End;
        foreach (var node in function.Descendants())
        {
            if (node is ILocalReferenceOperation reference
                && SymbolEqualityComparer.Default.Equals(reference.Local, local)
                && reference.Syntax.SpanStart >= position
                && reference.Syntax.SpanStart < next)
            {
                next = reference.Syntax.SpanStart;
            }
        }

        return next;
    }

    private static int GetStatementEnd(IOperation use)
    {
        for (SyntaxNode? node = use.Syntax; node is not null; node = node.Parent)
        {
            if (node is StatementSyntax or ArrowExpressionClauseSyntax)
            {
                return node.Span.End;
            }
        }

        return use.Syntax.Span.End;
    }

    /// <summary>The first EF operation on <paramref name="contextKey"/> that starts inside the window.</summary>
    private static IInvocationOperation? FindOperationOnContext(
        IOperation function,
        ISymbol contextKey,
        int windowStart,
        int windowEnd,
        EfSymbols symbols)
    {
        IInvocationOperation? first = null;
        var stack = new Stack<IOperation>();
        foreach (var child in function.ChildOperations)
        {
            stack.Push(child);
        }

        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node.Syntax.Span.End <= windowStart || node.Syntax.SpanStart >= windowEnd)
            {
                continue;
            }

            // Code in a nested lambda or local function does not run at this point.
            if (node is IAnonymousFunctionOperation or ILocalFunctionOperation)
            {
                continue;
            }

            if (node is IInvocationOperation invocation
                && invocation.Syntax.SpanStart >= windowStart
                && (first is null || invocation.Syntax.SpanStart < first.Syntax.SpanStart)
                && SymbolEqualityComparer.Default.Equals(GetOperationContext(invocation, symbols), contextKey))
            {
                first = invocation;
            }

            foreach (var child in node.ChildOperations)
            {
                stack.Push(child);
            }
        }

        return first;
    }

    /// <summary>The context an EF database operation (sync or async) or a Task.Run lambda uses.</summary>
    private static ISymbol? GetOperationContext(IInvocationOperation invocation, EfSymbols symbols)
    {
        var method = invocation.TargetMethod;
        if (IsTaskRun(method, symbols))
        {
            return FindContextUsedByLambda(invocation, symbols);
        }

        if (BlockingOnEfTaskAnalyzer.IsEfAsyncMethod(method, symbols)
            || method.Name is "SaveChanges" or "Find"
            || QueryChain.IsMaterializer(method, symbols)
            || IsDatabaseOperation(invocation, symbols))
        {
            return GetContextKey(invocation, symbols);
        }

        return null;
    }

    private static bool IsDatabaseOperation(IInvocationOperation invocation, EfSymbols symbols)
    {
        var receiver = invocation.Instance ?? (invocation.Arguments.Length > 0 ? invocation.Arguments[0].Value : null);
        return receiver is not null
            && symbols.DatabaseFacade is not null
            && SymbolEqualityComparer.Default.Equals(RawSqlHelpers.Unwrap(receiver).Type, symbols.DatabaseFacade)
            && invocation.TargetMethod.Name.StartsWith("Execute", System.StringComparison.Ordinal);
    }

    /// <summary>
    /// The symbol that identifies the DbContext instance an EF call runs on: a field,
    /// property, parameter or local, or the context type itself for <c>this</c>.
    /// </summary>
    private static ISymbol? GetContextKey(IInvocationOperation invocation, EfSymbols symbols)
    {
        var receiver = invocation.Instance ?? (invocation.Arguments.Length > 0 ? invocation.Arguments[0].Value : null);
        if (receiver is null)
        {
            return null;
        }

        var value = RawSqlHelpers.Unwrap(receiver);

        // db.Database.ExecuteSqlRawAsync(...)
        if (symbols.DatabaseFacade is not null
            && SymbolEqualityComparer.Default.Equals(value.Type, symbols.DatabaseFacade)
            && value is IPropertyReferenceOperation { Instance: not null } database)
        {
            value = RawSqlHelpers.Unwrap(database.Instance);
        }
        else if (!symbols.IsDbContextType(value.Type))
        {
            var root = QueryChain.FindContextRoot(value, symbols);
            if (root is null)
            {
                return null;
            }

            value = RawSqlHelpers.Unwrap(root);
        }

        return KeyOf(value, symbols);
    }

    private static ISymbol? KeyOf(IOperation value, EfSymbols symbols)
    {
        if (!symbols.IsDbContextType(value.Type))
        {
            return null;
        }

        return value switch
        {
            IFieldReferenceOperation { Instance: null or IInstanceReferenceOperation } field => field.Field,
            IPropertyReferenceOperation { Instance: null or IInstanceReferenceOperation } property => property.Property,
            IParameterReferenceOperation parameter => parameter.Parameter,
            ILocalReferenceOperation local => local.Local,
            IInstanceReferenceOperation instance => instance.Type,
            _ => null,
        };
    }

    /// <summary>A DbContext captured by the lambda passed to Task.Run/StartNew and used for an EF operation.</summary>
    private static ISymbol? FindContextUsedByLambda(IInvocationOperation taskRun, EfSymbols symbols)
    {
        foreach (var argument in taskRun.Arguments)
        {
            var value = RawSqlHelpers.Unwrap(argument.Value);
            if (value is IDelegateCreationOperation creation)
            {
                value = creation.Target;
            }

            if (value is not IAnonymousFunctionOperation lambda)
            {
                continue;
            }

            foreach (var node in lambda.Descendants())
            {
                if (node is not IInvocationOperation call || IsTaskRun(call.TargetMethod, symbols))
                {
                    continue;
                }

                var key = GetOperationContext(call, symbols);
                if (key is not null && IsDeclaredOutside(key, lambda))
                {
                    return key;
                }
            }
        }

        return null;
    }

    private static bool IsDeclaredOutside(ISymbol key, IAnonymousFunctionOperation lambda)
    {
        if (key is not (ILocalSymbol or IParameterSymbol))
        {
            return true;
        }

        foreach (var reference in key.DeclaringSyntaxReferences)
        {
            if (lambda.Syntax.Span.Contains(reference.Span))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsTaskRun(IMethodSymbol method, EfSymbols symbols)
    {
        if (method.Name == "Run" && SymbolEqualityComparer.Default.Equals(method.ContainingType, symbols.Task))
        {
            return true;
        }

        return method.Name == "StartNew"
            && method.ContainingType?.OriginalDefinition.Name == "TaskFactory"
            && method.ContainingType.ContainingNamespace?.ToDisplayString() == "System.Threading.Tasks";
    }

    private static bool IsAddInLoop(IOperation use, IOperation function)
    {
        if (use is not IArgumentOperation { Parent: IInvocationOperation { TargetMethod.Name: "Add" } })
        {
            return false;
        }

        for (var current = use.Parent; current is not null && current != function; current = current.Parent)
        {
            if (current is ILoopOperation)
            {
                return true;
            }
        }

        return false;
    }

    private static string Describe(IInvocationOperation invocation)
    {
        var method = invocation.TargetMethod;
        return method.Name == "StartNew" ? "Task.Factory.StartNew" : method.Name == "Run" && method.ContainingType?.Name == "Task" ? "Task.Run" : method.Name;
    }

    private static Location GetNameLocation(IInvocationOperation invocation) =>
        SyncOverAsyncAnalyzer.GetNameLocation(invocation);
}
