using System;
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
/// EFL1004: issuing a query that depends on the current item, or lazy-loading an
/// unincluded navigation, inside a loop over EF query results produces one database
/// round trip per iteration — the N+1 pattern.
/// <para>
/// The loop may iterate the query directly, a local that holds its materialized result
/// (<c>var blogs = await db.Blogs.ToListAsync(); foreach (var b in blogs)</c>), or index
/// such a local in a <c>for</c> loop. The navigation form is reported only when the
/// navigation can lazy-load: the compilation references
/// Microsoft.EntityFrameworkCore.Proxies and the navigation is virtual, or the entity
/// receives an <c>ILazyLoader</c> (or the <c>Action&lt;object, string&gt;</c> delegate).
/// Without lazy loading the navigation is simply empty: no query runs.
/// </para>
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NPlusOneAnalyzer : DiagnosticAnalyzer
{
    private const int MaxChainDepth = 64;

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(EfLintDiagnostics.NPlusOne);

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

            var lazyLoading = new LazyLoadingInfo(startContext.Compilation);

            // IForEachLoopOperation and IForLoopOperation report OperationKind.Loop.
            startContext.RegisterOperationAction(
                operationContext => AnalyzeLoop(operationContext, symbols, lazyLoading),
                OperationKind.Loop);
        });
    }

    private static void AnalyzeLoop(OperationAnalysisContext context, EfSymbols symbols, LazyLoadingInfo lazyLoading)
    {
        if (context.Operation is not ILoopOperation { Body: not null } loop)
        {
            return;
        }

        LoopItem? item;
        HashSet<string>? included;
        switch (loop)
        {
            case IForEachLoopOperation { Collection: not null } forEach:
                var loopVariable = GetLoopVariable(forEach);
                if (loopVariable is null
                    || !TryAnalyzeCollection(forEach.Collection, forEach, symbols, out included))
                {
                    return;
                }

                item = new LoopItem(loopVariable, indexedLocal: null);
                break;

            case IForLoopOperation forLoop:
                if (!TryGetIndexedCollection(forLoop, symbols, out item, out included))
                {
                    return;
                }

                break;

            default:
                return;
        }

        if (item is null || included is null)
        {
            return;
        }

        var options = EfLintOptions.Create(context.Options, loop.Syntax.SyntaxTree);
        if (!options.IsRuleEnabled(EfLintDiagnostics.NPlusOneId))
        {
            return;
        }

        // First navigation finding wins. For per-item queries keep the innermost
        // matching invocation (DescendantsAndSelf is pre-order), so a query such as
        // `db.Posts.Where(p => p.BlogId == b.Id).Count()` is reported on `Where`,
        // the operator that actually depends on the loop item.
        IInvocationOperation? perItemQuery = null;
        foreach (var node in loop.Body.DescendantsAndSelf())
        {
            switch (node)
            {
                case IMemberReferenceOperation member
                    when item.IsItem(member.Instance)
                         && IsNavigation(member)
                         && !included.Contains(member.Member.Name)
                         && lazyLoading.CanLazyLoad(member):
                    context.ReportDiagnostic(Diagnostic.Create(
                        EfLintDiagnostics.NPlusOne,
                        GetMemberNameLocation(member),
                        $"Navigation '{member.Member.Name}' is accessed per item"));
                    return;

                case IInvocationOperation invocation
                    when IsEfRootedInvocation(invocation, symbols)
                         && ReferencesLoopItem(invocation, item):
                    perItemQuery = invocation;
                    break;
            }
        }

        if (perItemQuery is not null)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                EfLintDiagnostics.NPlusOne,
                GetInvocationNameLocation(perItemQuery),
                "A query depends on the loop item"));
        }
    }

    private static ISymbol? GetLoopVariable(IForEachLoopOperation loop)
    {
        var variable = loop.LoopControlVariable;
        if (variable is null)
        {
            return null;
        }

        var value = RawSqlHelpers.Unwrap(variable);
        if (value is IVariableDeclaratorOperation declarator)
        {
            return declarator.Symbol;
        }

        if (value is ILocalReferenceOperation local)
        {
            return local.Local;
        }

        return value is IParameterReferenceOperation parameter
            ? parameter.Parameter
            : null;
    }

    /// <summary>
    /// A <c>for</c> loop that indexes a local holding materialized EF results:
    /// <c>for (var i = 0; i &lt; blogs.Count; i++) { var b = blogs[i]; ... }</c>. The item is
    /// the element access itself and every local of the body initialized from it.
    /// </summary>
    private static bool TryGetIndexedCollection(
        IForLoopOperation loop,
        EfSymbols symbols,
        out LoopItem? item,
        out HashSet<string>? included)
    {
        item = null;
        included = null;
        foreach (var node in loop.Body.DescendantsAndSelf())
        {
            var indexed = node switch
            {
                IPropertyReferenceOperation { Property.IsIndexer: true } indexer => indexer.Instance,
                IArrayElementReferenceOperation element => element.ArrayReference,
                _ => null,
            };

            if (indexed is null
                || RawSqlHelpers.Unwrap(indexed) is not ILocalReferenceOperation local
                || !TryAnalyzeCollection(indexed, loop, symbols, out included))
            {
                continue;
            }

            item = new LoopItem(loopVariable: null, local.Local);
            foreach (var declaration in loop.Body.DescendantsAndSelf().OfType<IVariableDeclaratorOperation>())
            {
                if (declaration.Initializer is not null && item.IsItem(declaration.Initializer.Value))
                {
                    item.AddAlias(declaration.Symbol);
                }
            }

            return true;
        }

        return false;
    }

    /// <summary>
    /// True when the loop collection is rooted in an EF query (either the IQueryable
    /// itself, a materializer such as ToList over one, or a local whose last value before
    /// the loop is such a materialization, awaited or not) and collects the navigation
    /// names eagerly loaded by Include calls in the chain.
    /// </summary>
    private static bool TryAnalyzeCollection(
        IOperation collection,
        IOperation loop,
        EfSymbols symbols,
        out HashSet<string> included)
    {
        included = new HashSet<string>(StringComparer.Ordinal);
        var current = RawSqlHelpers.Unwrap(collection);

        if (current is ILocalReferenceOperation local
            && EfOperationHelpers.FindEnclosingFunction(loop) is { } function
            && EfOperationHelpers.FindLastValueForSymbol(function, local.Local, loop.Syntax.SpanStart) is { } lastValue)
        {
            current = RawSqlHelpers.Unwrap(lastValue);
            if (current is IAwaitOperation awaited)
            {
                current = RawSqlHelpers.Unwrap(awaited.Operation);
            }

            // A local only counts when it holds materialized results; a local holding
            // the IQueryable itself is handled like the query (each loop runs it once).
        }

        if (QueryChain.IsEfQuery(current, symbols))
        {
            CollectIncludes(current, symbols, included);
            return true;
        }

        if (current is IInvocationOperation invocation
            && QueryChain.IsMaterializer(invocation.TargetMethod, symbols))
        {
            var receiver = GetReceiver(invocation, symbols);
            if (receiver is not null)
            {
                var source = RawSqlHelpers.Unwrap(receiver);
                if (QueryChain.IsEfQuery(source, symbols))
                {
                    CollectIncludes(source, symbols, included);
                    return true;
                }
            }
        }

        return false;
    }

    private static void CollectIncludes(
        IOperation operation,
        EfSymbols symbols,
        HashSet<string> included)
    {
        var current = RawSqlHelpers.Unwrap(operation);
        for (var depth = 0; depth < MaxChainDepth && current is not null; depth++)
        {
            if (current is IInvocationOperation invocation)
            {
                if (QueryChain.IsQueryOperatorNamed(invocation.TargetMethod, symbols, "Include"))
                {
                    AddIncludeNames(invocation, included);
                }

                var receiver = GetReceiver(invocation, symbols);
                if (receiver is null)
                {
                    return;
                }

                current = RawSqlHelpers.Unwrap(receiver);
                continue;
            }

            if (current is IMemberReferenceOperation member && member.Instance is not null)
            {
                current = RawSqlHelpers.Unwrap(member.Instance);
                continue;
            }

            return;
        }
    }

    private static void AddIncludeNames(IInvocationOperation invocation, HashSet<string> included)
    {
        foreach (var argument in invocation.Arguments)
        {
            var value = RawSqlHelpers.Unwrap(argument.Value);

            // Include("Posts") string path form.
            if (value.ConstantValue.HasValue && value.ConstantValue.Value is string path)
            {
                included.Add(path);
                continue;
            }

            // Include(b => b.Posts) lambda form.
            if (value is IAnonymousFunctionOperation lambda)
            {
                foreach (var node in lambda.Body.DescendantsAndSelf())
                {
                    if (RawSqlHelpers.Unwrap(node) is IMemberReferenceOperation member)
                    {
                        included.Add(member.Member.Name);
                        break;
                    }
                }
            }
        }
    }

    private static IOperation? GetReceiver(IInvocationOperation invocation, EfSymbols symbols)
    {
        if (invocation.Instance is not null)
        {
            return invocation.Instance;
        }

        foreach (var argument in invocation.Arguments)
        {
            if (symbols.IsQueryableType(argument.Parameter?.Type))
            {
                return argument.Value;
            }
        }

        // Reduced extension methods whose receiver parameter is only IEnumerable<T>
        // still place the receiver in the first argument.
        return invocation.Arguments.FirstOrDefault()?.Value;
    }

    /// <summary>The current loop item: the foreach variable, or an indexed local plus its aliases.</summary>
    private sealed class LoopItem
    {
        private readonly HashSet<ISymbol> _symbols = new(SymbolEqualityComparer.Default);
        private readonly ILocalSymbol? _indexedLocal;

        public LoopItem(ISymbol? loopVariable, ILocalSymbol? indexedLocal)
        {
            if (loopVariable is not null)
            {
                _symbols.Add(loopVariable);
            }

            _indexedLocal = indexedLocal;
        }

        public void AddAlias(ISymbol symbol) => _symbols.Add(symbol);

        public bool IsItem(IOperation? operation)
        {
            if (operation is null)
            {
                return false;
            }

            switch (RawSqlHelpers.Unwrap(operation))
            {
                case ILocalReferenceOperation local:
                    return _symbols.Contains(local.Local);
                case IParameterReferenceOperation parameter:
                    return _symbols.Contains(parameter.Parameter);
                case IPropertyReferenceOperation { Property.IsIndexer: true } indexer when _indexedLocal is not null:
                    return IsIndexedLocal(indexer.Instance);
                case IArrayElementReferenceOperation element when _indexedLocal is not null:
                    return IsIndexedLocal(element.ArrayReference);
                default:
                    return false;
            }
        }

        private bool IsIndexedLocal(IOperation? operation) =>
            operation is not null
            && RawSqlHelpers.Unwrap(operation) is ILocalReferenceOperation local
            && SymbolEqualityComparer.Default.Equals(local.Local, _indexedLocal);
    }

    /// <summary>Whether a navigation can trigger a lazy load, and so a query per item.</summary>
    private sealed class LazyLoadingInfo
    {
        private readonly bool _hasProxies;
        private readonly INamedTypeSymbol? _lazyLoader;

        public LazyLoadingInfo(Compilation compilation)
        {
            foreach (var assembly in compilation.ReferencedAssemblyNames)
            {
                if (assembly.Name == "Microsoft.EntityFrameworkCore.Proxies")
                {
                    _hasProxies = true;
                    break;
                }
            }

            _lazyLoader = compilation.GetTypeByMetadataName("Microsoft.EntityFrameworkCore.Infrastructure.ILazyLoader");
        }

        public bool CanLazyLoad(IMemberReferenceOperation member)
        {
            // Proxies override virtual navigations; a non-virtual one is never lazy-loaded.
            if (_hasProxies && member.Member is IPropertySymbol { IsVirtual: true } or IPropertySymbol { IsOverride: true } or IPropertySymbol { IsAbstract: true })
            {
                return true;
            }

            for (var type = member.Instance?.Type as INamedTypeSymbol ?? member.Member.ContainingType;
                 type is not null && type.SpecialType != SpecialType.System_Object;
                 type = type.BaseType)
            {
                if (HasLazyLoaderService(type))
                {
                    return true;
                }
            }

            return false;
        }

        private bool HasLazyLoaderService(INamedTypeSymbol type)
        {
            foreach (var constructor in type.InstanceConstructors)
            {
                foreach (var parameter in constructor.Parameters)
                {
                    if (IsLazyLoaderType(parameter.Type))
                    {
                        return true;
                    }
                }
            }

            foreach (var member in type.GetMembers())
            {
                var memberType = member switch
                {
                    IPropertySymbol property => property.Type,
                    IFieldSymbol field => field.Type,
                    _ => null,
                };
                if (memberType is not null && _lazyLoader is not null
                    && SymbolEqualityComparer.Default.Equals(memberType, _lazyLoader))
                {
                    return true;
                }
            }

            return false;
        }

        private bool IsLazyLoaderType(ITypeSymbol type)
        {
            if (_lazyLoader is not null && SymbolEqualityComparer.Default.Equals(type, _lazyLoader))
            {
                return true;
            }

            // Lazy loading without proxies can also inject Action<object, string>.
            return type is INamedTypeSymbol { Name: "Action", Arity: 2 } action
                && action.ContainingNamespace?.ToDisplayString() == "System"
                && action.TypeArguments[0].SpecialType == SpecialType.System_Object
                && action.TypeArguments[1].SpecialType == SpecialType.System_String;
        }
    }

    /// <summary>
    /// True when a member type is an entity declared in source, or a collection of
    /// such an entity — i.e. a navigation, not a scalar property.
    /// </summary>
    private static bool IsNavigation(IMemberReferenceOperation member)
    {
        var type = member.Type;
        if (type is null)
        {
            return false;
        }

        var candidate = GetEnumerableElementType(type) ?? type;
        return candidate is INamedTypeSymbol named
            && named.TypeKind == TypeKind.Class
            && named.DeclaringSyntaxReferences.Length > 0;
    }

    private static ITypeSymbol? GetEnumerableElementType(ITypeSymbol type)
    {
        if (type.SpecialType == SpecialType.System_String)
        {
            return null;
        }

        foreach (var iface in type.AllInterfaces)
        {
            if (iface is INamedTypeSymbol named
                && named.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T
                && named.TypeArguments.Length == 1)
            {
                return named.TypeArguments[0];
            }
        }

        return null;
    }

    private static bool IsEfRootedInvocation(IInvocationOperation invocation, EfSymbols symbols)
    {
        var receiver = GetReceiver(invocation, symbols);
        if (receiver is null)
        {
            return false;
        }

        var source = RawSqlHelpers.Unwrap(receiver);
        return symbols.IsDbContextType(source.Type)
            || symbols.IsDbSetType(source.Type)
            || QueryChain.IsEfQuery(source, symbols);
    }

    private static bool ReferencesLoopItem(IInvocationOperation invocation, LoopItem item)
    {
        foreach (var argument in invocation.Arguments)
        {
            foreach (var node in argument.Value.DescendantsAndSelf())
            {
                if (item.IsItem(node))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static Location GetMemberNameLocation(IMemberReferenceOperation member)
    {
        return member.Syntax switch
        {
            MemberAccessExpressionSyntax access => access.Name.GetLocation(),
            MemberBindingExpressionSyntax binding => binding.Name.GetLocation(),
            _ => member.Syntax.GetLocation(),
        };
    }

    private static Location GetInvocationNameLocation(IInvocationOperation invocation)
    {
        if (invocation.Syntax is InvocationExpressionSyntax syntax)
        {
            return syntax.Expression switch
            {
                MemberAccessExpressionSyntax access => access.Name.GetLocation(),
                MemberBindingExpressionSyntax binding => binding.Name.GetLocation(),
                SimpleNameSyntax simple => simple.GetLocation(),
                _ => syntax.GetLocation(),
            };
        }

        return invocation.Syntax.GetLocation();
    }
}
