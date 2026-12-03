using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using EfLint.Infrastructure;

namespace EfLint.Analyzers;

/// <summary>
/// EFL3001: raw SQL APIs must not be called with SQL built from interpolated or
/// concatenated non-constant values.
/// <para>
/// EF Core ships its own analyzer: EF1002 (EF Core 8+) reports an interpolated string
/// passed straight to a raw SQL method, and EF1003 (EF Core 10+) a concatenation. The
/// EfLint package's build targets pass the version of that analyzer to the compiler as
/// <c>build_property.EfLintEfCoreAnalyzersVersion</c>. When it is present EFL3001 leaves
/// those exact shapes to EF Core, so each line gets one warning. It keeps reporting what
/// EF Core does not cover (<c>string.Format</c>, <c>string.Concat</c>, conditionals) and
/// values used as identifiers, where its advice differs. Set
/// <c>eflint.EFL3001.reportBuiltInOverlap = true</c> to report the shared shapes too.
/// </para>
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RawSqlInjectionAnalyzer : DiagnosticAnalyzer
{
    internal const string IdentifierAdvice =
        "value is used as an identifier; validate it against an allow-list";

    /// <summary>{0} is the FormattableString method name.</summary>
    internal const string UnprovenPositionAdvice =
        "use '{0}' with a FormattableString only if the value is a single SQL value; check column names, lists and SQL fragments against an allow-list";

    internal const string EfCoreAnalyzersVersionProperty = "build_property.EfLintEfCoreAnalyzersVersion";

    internal const string ReportBuiltInOverlapOption = "eflint.EFL3001.reportBuiltInOverlap";

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(EfLintDiagnostics.RawSqlInjection);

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

            var builtInMajorVersion = GetEfCoreAnalyzersMajorVersion(startContext.Options);
            startContext.RegisterOperationAction(
                operationContext => AnalyzeInvocation(operationContext, symbols, builtInMajorVersion),
                OperationKind.Invocation);
        });
    }

    /// <summary>
    /// The major version of the Microsoft.EntityFrameworkCore.Analyzers in the build, or 0
    /// when it is absent or unknown. A value without a parsable version (for example
    /// <c>true</c>) means the analyzer is present at version 8, the first with EF1002.
    /// </summary>
    internal static int GetEfCoreAnalyzersMajorVersion(AnalyzerOptions options)
    {
        if (!options.AnalyzerConfigOptionsProvider.GlobalOptions.TryGetValue(EfCoreAnalyzersVersionProperty, out var value)
            || string.IsNullOrWhiteSpace(value))
        {
            return 0;
        }

        // Several versions can be listed (semicolon-separated); the lowest one decides.
        var lowest = int.MaxValue;
        foreach (var version in value.Split(';'))
        {
            var major = version.Trim().Split('.')[0];
            if (int.TryParse(major, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            {
                lowest = System.Math.Min(lowest, parsed);
            }
        }

        return lowest == int.MaxValue ? 8 : lowest;
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context, EfSymbols symbols, int builtInMajorVersion)
    {
        var invocation = (IInvocationOperation)context.Operation;
        if (!symbols.TryGetRawSqlMethod(invocation.TargetMethod, out var method))
        {
            return;
        }

        var sqlArgument = RawSqlHelpers.GetSqlArgument(invocation);
        if (sqlArgument is null || !RawSqlHelpers.ContainsNonConstantValue(sqlArgument.Value))
        {
            return;
        }

        var options = EfLintOptions.Create(context.Options, context.Operation.Syntax.SyntaxTree);
        if (!options.IsRuleEnabled(EfLintDiagnostics.RawSqlInjectionId))
        {
            return;
        }

        // A value spliced into an identifier position (FROM {table}, ORDER BY {column})
        // cannot be parameterized; the only safe remedy is an allow-list. A hole in a
        // position that is not proven to hold a value (WHERE {column} = 7, IN ({list}))
        // gets advice that names both remedies, because the FormattableString overload
        // alone would change such a query.
        var kinds = RawSqlHelpers.TryGetSqlParts(sqlArgument.Value, out var parts)
            ? SqlHoleClassifier.Classify(parts)
            : ImmutableArray<SqlHoleKind>.Empty;
        var usesIdentifier = SqlHoleClassifier.HasIdentifierHole(kinds);

        if (!usesIdentifier
            && IsReportedByEfCore(sqlArgument.Value, builtInMajorVersion)
            && !options.GetBool(ReportBuiltInOverlapOption, defaultValue: false))
        {
            return;
        }
        var advice = usesIdentifier
            ? IdentifierAdvice
            : SqlHoleClassifier.HasUnknownHole(kinds)
                ? string.Format(System.Globalization.CultureInfo.InvariantCulture, UnprovenPositionAdvice, method.SafeName)
                : $"use '{method.SafeName}' with a FormattableString instead";

        context.ReportDiagnostic(Diagnostic.Create(
            EfLintDiagnostics.RawSqlInjection,
            sqlArgument.Syntax.GetLocation(),
            method.Name,
            advice));
    }

    /// <summary>
    /// True for the shapes EF Core's analyzer reports on the same argument: an interpolated
    /// string (EF1002, EF Core 8+) or a string concatenation (EF1003, EF Core 10+) passed
    /// directly to the raw SQL method.
    /// </summary>
    private static bool IsReportedByEfCore(IOperation sql, int builtInMajorVersion)
    {
        return RawSqlHelpers.Unwrap(sql) switch
        {
            IInterpolatedStringOperation => builtInMajorVersion >= 8,
            IBinaryOperation { OperatorKind: BinaryOperatorKind.Add } => builtInMajorVersion >= 10,
            _ => false,
        };
    }
}
