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
/// EFL2001: synchronous EF Core queries, SaveChanges and Find called inside an
/// async method when an asynchronous overload exists.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SyncOverAsyncAnalyzer : DiagnosticAnalyzer
{
    internal const string AsyncNameProperty = "AsyncName";
    internal const string CancellationTokenProperty = "CancellationToken";
    internal const string IsFindProperty = "IsFind";
    internal const string FindKeyArgumentIndexProperty = "FindKeyArgumentIndex";
    internal const string EntityTypeProperty = "EntityType";

    private static readonly IReadOnlyDictionary<string, string> AsyncNames = new Dictionary<string, string>
    {
        ["ToList"] = "ToListAsync",
        ["ToArray"] = "ToArrayAsync",
        ["ToDictionary"] = "ToDictionaryAsync",
        ["First"] = "FirstAsync",
        ["FirstOrDefault"] = "FirstOrDefaultAsync",
        ["Single"] = "SingleAsync",
        ["SingleOrDefault"] = "SingleOrDefaultAsync",
        ["Last"] = "LastAsync",
        ["LastOrDefault"] = "LastOrDefaultAsync",
        ["Count"] = "CountAsync",
        ["LongCount"] = "LongCountAsync",
        ["Any"] = "AnyAsync",
        ["All"] = "AllAsync",
        ["Sum"] = "SumAsync",
        ["Min"] = "MinAsync",
        ["Max"] = "MaxAsync",
        ["Average"] = "AverageAsync",
        ["ElementAt"] = "ElementAtAsync",
        ["ElementAtOrDefault"] = "ElementAtOrDefaultAsync",
        ["Contains"] = "ContainsAsync",
        ["ExecuteDelete"] = "ExecuteDeleteAsync",
        ["ExecuteUpdate"] = "ExecuteUpdateAsync",
        ["SaveChanges"] = "SaveChangesAsync",
        ["Find"] = "FindAsync",
    };

    // Synchronous DatabaseFacade operations (instance methods and the relational
    // extensions) and their asynchronous twins.
    private static readonly IReadOnlyDictionary<string, string> DatabaseAsyncNames = new Dictionary<string, string>
    {
        ["ExecuteSqlRaw"] = "ExecuteSqlRawAsync",
        ["ExecuteSql"] = "ExecuteSqlAsync",
        ["ExecuteSqlInterpolated"] = "ExecuteSqlInterpolatedAsync",
        ["EnsureCreated"] = "EnsureCreatedAsync",
        ["EnsureDeleted"] = "EnsureDeletedAsync",
        ["Migrate"] = "MigrateAsync",
        ["BeginTransaction"] = "BeginTransactionAsync",
        ["CommitTransaction"] = "CommitTransactionAsync",
        ["RollbackTransaction"] = "RollbackTransactionAsync",
        ["CanConnect"] = "CanConnectAsync",
    };

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(EfLintDiagnostics.SyncOverAsync);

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
        var isDatabaseMethod = IsDatabaseFacadeMethod(invocation, symbols);
        string? asyncName;
        if (isDatabaseMethod)
        {
            if (!DatabaseAsyncNames.TryGetValue(method.Name, out asyncName))
            {
                return;
            }
        }
        else if (!AsyncNames.TryGetValue(method.Name, out asyncName))
        {
            return;
        }

        if (!EfOperationHelpers.IsInsideAsyncFunction(invocation))
        {
            return;
        }

        var isFind = method.Name == "Find";
        // Find exists on both DbContext and DbSet<T>. A DbSet<T> receiver is not a
        // DbContext, so the old guard sent DbSet.Find down the materializer path
        // (where "Find" is unknown) and silently dropped the diagnostic.
        var isContextMethod = (isFind || method.Name == "SaveChanges")
            && (symbols.IsDbContextType(method.ContainingType)
                || (isFind && symbols.IsDbSetType(method.ContainingType)));
        if (isDatabaseMethod)
        {
            // The receiver is a DatabaseFacade (checked by IsDatabaseFacadeMethod).
        }
        else if (isContextMethod)
        {
            var instanceType = invocation.Instance?.Type;
            if (!symbols.IsDbContextType(instanceType)
                && !(isFind && symbols.IsDbSetType(instanceType)))
            {
                return;
            }
        }
        else
        {
            if (!QueryChain.IsMaterializer(method, symbols))
            {
                return;
            }

            var source = invocation.Instance ?? invocation.Arguments.FirstOrDefault()?.Value;
            if (source is null || !QueryChain.IsEfQuery(source, symbols))
            {
                return;
            }
        }

        var options = EfLintOptions.Create(context.Options, invocation.Syntax.SyntaxTree);
        if (!options.IsRuleEnabled(EfLintDiagnostics.SyncOverAsyncId))
        {
            return;
        }

        var properties = ImmutableDictionary<string, string?>.Empty
            .Add(AsyncNameProperty, asyncName)
            .Add(IsFindProperty, isFind ? "true" : "false");

        if (isFind && method.TypeArguments.Length > 0)
        {
            properties = properties.Add(EntityTypeProperty, method.TypeArguments[0].ToDisplayString());
        }

        if (isFind && invocation.Arguments.FirstOrDefault(argument => argument.ArgumentKind == ArgumentKind.ParamArray)
            ?.Parameter is { } keyParameter)
        {
            properties = properties.Add(FindKeyArgumentIndexProperty,
                keyParameter.Ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        // ExecuteSqlRaw(sql, a, b) becomes ExecuteSqlRawAsync(sql, params object[]): an
        // appended token would bind as one more SQL parameter, so none is passed there.
        var token = isDatabaseMethod && HasExpandedParamsArguments(invocation)
            ? null
            : EfOperationHelpers.FindCancellationTokenInScope(invocation, symbols);
        if (token is not null)
        {
            properties = properties.Add(CancellationTokenProperty, token.Name);
        }

        context.ReportDiagnostic(Diagnostic.Create(
            EfLintDiagnostics.SyncOverAsync,
            GetNameLocation(invocation),
            properties,
            method.Name,
            asyncName));
    }

    /// <summary>
    /// True for an instance method of <c>DatabaseFacade</c> or a relational extension
    /// whose receiver is one (<c>db.Database.ExecuteSqlRaw(...)</c>).
    /// </summary>
    private static bool IsDatabaseFacadeMethod(IInvocationOperation invocation, EfSymbols symbols)
    {
        if (symbols.DatabaseFacade is null)
        {
            return false;
        }

        var method = invocation.TargetMethod;
        if (!method.IsExtensionMethod && invocation.Instance is not null)
        {
            return IsDatabaseFacade(method.ContainingType, symbols);
        }

        var reduced = method.ReducedFrom ?? method;
        return reduced.IsExtensionMethod
            && reduced.Parameters.Length > 0
            && IsDatabaseFacade(reduced.Parameters[0].Type, symbols);
    }

    /// <summary>True when the call passes values through an expanded <c>params</c> array.</summary>
    private static bool HasExpandedParamsArguments(IInvocationOperation invocation)
    {
        foreach (var argument in invocation.Arguments)
        {
            if (argument.ArgumentKind == ArgumentKind.ParamArray
                && argument.Value is IArrayCreationOperation { Initializer.ElementValues.Length: > 0 })
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsDatabaseFacade(ITypeSymbol? type, EfSymbols symbols)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, symbols.DatabaseFacade))
            {
                return true;
            }
        }

        return false;
    }

    internal static Location GetNameLocation(IInvocationOperation invocation)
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
