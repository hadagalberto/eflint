using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace EfLint.Infrastructure;

/// <summary>Helpers for lambdas passed to EF Core query operators.</summary>
internal static class QueryLambdaHelpers
{
    private static readonly HashSet<string> LambdaOperators = new()
    {
        "Where", "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending",
        "Select", "SelectMany", "Any", "All", "Count", "LongCount", "First",
        "FirstOrDefault", "Single", "SingleOrDefault", "Last", "LastOrDefault",
        "Sum", "Min", "Max", "Average", "Contains",
    };

    /// <summary>
    /// True when an operation is inside a lambda passed to a query operator whose
    /// source is an EF Core query rooted in a DbContext.
    /// </summary>
    public static bool IsInsideEfQueryLambda(IOperation operation, EfSymbols symbols)
    {
        return GetRowLambdas(operation, symbols).Count > 0;
    }

    /// <summary>
    /// The lambdas, from the innermost outwards, whose parameters stand for database rows
    /// at <paramref name="operation"/>: every enclosing lambda up to and including the
    /// outermost one passed to an EF Core query operator. Lambdas further out enclose the
    /// whole query, so EF Core sees their parameters as captured values. Empty when the
    /// operation is not inside an EF Core query lambda.
    /// </summary>
    public static List<IAnonymousFunctionOperation> GetRowLambdas(IOperation operation, EfSymbols symbols)
    {
        var enclosing = new List<IAnonymousFunctionOperation>();
        var outermostQueryLambda = -1;
        if (!symbols.HasEntityFrameworkCore)
        {
            return enclosing;
        }

        var current = operation;
        while (current.Parent is not null)
        {
            current = current.Parent;
            if (current is not IAnonymousFunctionOperation lambda)
            {
                continue;
            }

            enclosing.Add(lambda);
            if (IsEfQueryLambda(lambda, symbols))
            {
                outermostQueryLambda = enclosing.Count - 1;
            }
        }

        enclosing.RemoveRange(outermostQueryLambda + 1, enclosing.Count - outermostQueryLambda - 1);
        return enclosing;
    }

    private static bool IsEfQueryLambda(IAnonymousFunctionOperation lambda, EfSymbols symbols)
    {
        var parent = lambda.Parent;
        while (parent is IConversionOperation or IParenthesizedOperation)
        {
            parent = parent.Parent;
        }

        if (parent is IArgumentOperation argument
            && argument.Parent is IInvocationOperation invocation
            && LambdaOperators.Contains(invocation.TargetMethod.Name))
        {
            var source = invocation.Instance
                ?? invocation.Arguments.FirstOrDefault(a => symbols.IsQueryableType(a.Parameter?.Type))?.Value;
            return source is not null && QueryChain.IsEfQuery(source, symbols);
        }

        return false;
    }
}
