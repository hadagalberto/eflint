using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using EfLint.Infrastructure;

namespace EfLint.Analyzers;

/// <summary>
/// EFL3002: an interpolated SQL string assigned to a <c>string</c> local is
/// evaluated before EF Core can bind its values. Data flow is followed within
/// the containing method or lambda.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class FlattenedSqlInterpolationAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(EfLintDiagnostics.FlattenedSqlInterpolation);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);

        context.RegisterCompilationStartAction(startContext =>
        {
            var symbols = EfSymbols.Create(startContext.Compilation);
            if (!symbols.HasEntityFrameworkCore || !symbols.HasRelational)
            {
                return;
            }

            var flowResults = new ConditionalWeakTable<ControlFlowGraph, HashSet<TextSpan>>();
            startContext.RegisterOperationAction(
                operationContext => AnalyzeInvocation(operationContext, symbols, flowResults),
                OperationKind.Invocation);
        });
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context, EfSymbols symbols,
        ConditionalWeakTable<ControlFlowGraph, HashSet<TextSpan>> flowResults)
    {
        var invocation = (IInvocationOperation)context.Operation;
        if (!symbols.TryGetRawSqlMethod(invocation.TargetMethod, out var method))
        {
            return;
        }

        var sqlArgument = RawSqlHelpers.GetSqlArgument(invocation);
        if (sqlArgument is null)
        {
            return;
        }

        if (RawSqlHelpers.Unwrap(sqlArgument.Value) is not ILocalReferenceOperation localReference
            || localReference.Local.Type?.SpecialType != SpecialType.System_String)
        {
            return;
        }

        var options = EfLintOptions.Create(context.Options, context.Operation.Syntax.SyntaxTree);
        if (!options.IsRuleEnabled(EfLintDiagnostics.FlattenedSqlInterpolationId))
        {
            return;
        }

        var graph = GetFunctionGraph(context);
        if (graph is null)
        {
            return;
        }

        var unsafeArguments = flowResults.GetValue(graph, flow => FindUnsafeArguments(flow, symbols, context.CancellationToken));
        if (!unsafeArguments.Contains(sqlArgument.Syntax.Span))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            EfLintDiagnostics.FlattenedSqlInterpolation,
            sqlArgument.Syntax.GetLocation(),
            method.Name,
            method.SafeName));
    }

    private static ControlFlowGraph? GetFunctionGraph(OperationAnalysisContext context)
    {
        var graph = context.GetControlFlowGraph();
        var nested = new Stack<IOperation>();
        for (var parent = context.Operation.Parent; parent is not null && parent != graph.OriginalOperation; parent = parent.Parent)
        {
            if (parent is ILocalFunctionOperation or IAnonymousFunctionOperation)
            {
                nested.Push(parent);
            }
        }

        foreach (var function in nested)
        {
            if (function is ILocalFunctionOperation localFunction)
            {
                graph = graph.GetLocalFunctionControlFlowGraph(localFunction.Symbol, context.CancellationToken);
                continue;
            }

            var body = graph.Blocks.SelectMany(block => block.BranchValue is { } branch
                ? block.Operations.Add(branch) : block.Operations);
            var lambda = body.SelectMany(operation => operation.DescendantsAndSelf())
                .OfType<IFlowAnonymousFunctionOperation>()
                .FirstOrDefault(candidate => candidate.Syntax.Span == function.Syntax.Span);
            if (lambda is null)
            {
                return null;
            }

            graph = graph.GetAnonymousFunctionControlFlowGraph(lambda, context.CancellationToken);
        }

        return graph;
    }

    // A join retains a dynamic string if any reachable predecessor carries it.
    // A definite overwrite kills the previous value. Compute the result once per
    // body so a file with many raw SQL calls does not repeatedly scan its graph.
    private static HashSet<TextSpan> FindUnsafeArguments(ControlFlowGraph graph, EfSymbols symbols, CancellationToken cancellationToken)
    {
        var unsafeArguments = new HashSet<TextSpan>();
        var states = new HashSet<object>?[graph.Blocks.Length];
        var work = new Queue<BasicBlock>();
        var queued = new bool[graph.Blocks.Length];
        foreach (var block in graph.Blocks)
        {
            if (block.IsReachable)
            {
                work.Enqueue(block);
                queued[block.Ordinal] = true;
            }
        }

        var operations = new Stack<(IOperation Operation, bool VisitChildren)>();
        var remainingOperations = 100_000;
        while (work.Count > 0 && remainingOperations > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var block = work.Dequeue();
            queued[block.Ordinal] = false;
            var state = new HashSet<object>();
            foreach (var predecessor in block.Predecessors)
            {
                if (states[predecessor.Source.Ordinal] is { } predecessorState)
                {
                    state.UnionWith(predecessorState);
                }
            }

            foreach (var operation in block.Operations)
            {
                if (remainingOperations <= 0)
                {
                    return unsafeArguments;
                }

                Visit(operation, state);
            }

            if (block.BranchValue is { } branch)
            {
                Visit(branch, state);
            }

            if (states[block.Ordinal]?.SetEquals(state) == true)
            {
                continue;
            }

            states[block.Ordinal] = state;
            Enqueue(block.ConditionalSuccessor?.Destination);
            Enqueue(block.FallThroughSuccessor?.Destination);
        }

        return unsafeArguments;

        void Enqueue(BasicBlock? block)
        {
            if (block is { IsReachable: true } && !queued[block.Ordinal])
            {
                queued[block.Ordinal] = true;
                work.Enqueue(block);
            }
        }

        void Visit(IOperation root, HashSet<object> state)
        {
            operations.Push((root, true));
            while (operations.Count > 0 && remainingOperations-- > 0)
            {
                var (operation, visitChildren) = operations.Pop();
                if (visitChildren)
                {
                    operations.Push((operation, false));
                    foreach (var child in operation.ChildOperations.Reverse())
                    {
                        operations.Push((child, true));
                    }

                    continue;
                }

                switch (operation)
                {
                    case ISimpleAssignmentOperation { Target: ILocalReferenceOperation target } assignment:
                        Update(state, target.Local, assignment.Value);
                        break;
                    case ICompoundAssignmentOperation { Target: ILocalReferenceOperation target, OperatorKind: BinaryOperatorKind.Add } assignment
                        when target.Local.Type.SpecialType == SpecialType.System_String:
                        if (!assignment.Value.ConstantValue.HasValue)
                        {
                            state.Add(target.Local);
                        }

                        break;
                    case IFlowCaptureOperation capture:
                        Update(state, capture.Id, capture.Value);
                        break;
                    case IArgumentOperation argument when argument.Parent is IInvocationOperation call
                        && symbols.TryGetRawSqlMethod(call.TargetMethod, out _)
                        && ReferenceEquals(RawSqlHelpers.GetSqlArgument(call), argument)
                        && IsUnsafe(state, argument.Value):
                        unsafeArguments.Add(argument.Syntax.Span);
                        break;
                }
            }

            operations.Clear();
        }
    }

    private static void Update(HashSet<object> state, object key, IOperation value)
    {
        if (IsUnsafe(state, value))
        {
            state.Add(key);
        }
        else
        {
            state.Remove(key);
        }
    }

    private static bool IsUnsafe(HashSet<object> state, IOperation value) => RawSqlHelpers.Unwrap(value) switch
    {
        ILocalReferenceOperation local => state.Contains(local.Local),
        IFlowCaptureReferenceOperation capture => state.Contains(capture.Id),
        var expression => RawSqlHelpers.ContainsNonConstantValue(expression),
    };
}
