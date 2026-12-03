using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace EfLint.Tests.TestInfrastructure;

/// <summary>
/// Compiles source against the implementation assemblies loaded in the test process (the
/// real EF Core 8 runtime and Microsoft.Data.Sqlite, not reference assemblies), applies
/// code fixes in that same workspace and loads the result so a test can execute the code
/// before and after a fix and compare real query results.
/// </summary>
internal static class RuntimeCompiler
{
    private static readonly Lazy<ImmutableArray<MetadataReference>> References = new(LoadReferences);

    public static ImmutableArray<MetadataReference> RuntimeReferences => References.Value;

    /// <summary>Analyzes <paramref name="source"/>, applies the single offered fix and returns the fixed text.</summary>
    public static async Task<string> ApplySingleFixAsync<TAnalyzer, TFix>(string source)
        where TAnalyzer : DiagnosticAnalyzer, new()
        where TFix : CodeFixProvider, new()
    {
        var (document, diagnostics, actions) = await GetCodeActionsAsync<TAnalyzer, TFix>(source).ConfigureAwait(false);
        if (diagnostics.Length != 1)
        {
            throw new InvalidOperationException($"Expected exactly one diagnostic, found {diagnostics.Length}.");
        }

        if (actions.Length != 1)
        {
            throw new InvalidOperationException($"Expected exactly one code action, found {actions.Length}.");
        }

        var operations = await actions[0].GetOperationsAsync(CancellationToken.None).ConfigureAwait(false);
        var changed = operations.OfType<ApplyChangesOperation>().Single().ChangedSolution.GetDocument(document.Id)!;
        return (await changed.GetTextAsync().ConfigureAwait(false)).ToString();
    }

    /// <summary>
    /// Analyzes <paramref name="source"/> and returns every analyzer diagnostic together with
    /// the code actions <typeparamref name="TFix"/> registers for the first one (none when
    /// there is no diagnostic).
    /// </summary>
    public static async Task<(Document Document, ImmutableArray<Diagnostic> Diagnostics, ImmutableArray<CodeAction> Actions)> GetCodeActionsAsync<TAnalyzer, TFix>(string source)
        where TAnalyzer : DiagnosticAnalyzer, new()
        where TFix : CodeFixProvider, new()
    {
        var projectId = ProjectId.CreateNewId("RuntimeFixProbe");
        var documentId = DocumentId.CreateNewId(projectId, "Probe.cs");
        var solution = new AdhocWorkspace().CurrentSolution
            .AddProject(ProjectInfo.Create(
                projectId,
                VersionStamp.Create(),
                "RuntimeFixProbe",
                "RuntimeFixProbe",
                LanguageNames.CSharp,
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable),
                metadataReferences: RuntimeReferences))
            .AddDocument(documentId, "Probe.cs", SourceText.From(source));

        var document = solution.GetDocument(documentId)!;
        var compilation = (await document.Project.GetCompilationAsync().ConfigureAwait(false))!;
        var diagnostics = await compilation
            .WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new TAnalyzer()))
            .GetAnalyzerDiagnosticsAsync()
            .ConfigureAwait(false);

        var actions = ImmutableArray.CreateBuilder<CodeAction>();
        if (diagnostics.Length > 0)
        {
            var context = new CodeFixContext(document, diagnostics[0], (action, _) => actions.Add(action), CancellationToken.None);
            await new TFix().RegisterCodeFixesAsync(context).ConfigureAwait(false);
        }

        return (document, diagnostics, actions.ToImmutable());
    }

    /// <summary>Compiles <paramref name="source"/> with zero errors and loads it into the test process.</summary>
    public static Assembly CompileAndLoad(string source)
    {
        var compilation = CSharpCompilation.Create(
            "RuntimeProbe_" + Guid.NewGuid().ToString("N"),
            new[] { CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest)) },
            RuntimeReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        if (!result.Success)
        {
            var errors = result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            throw new InvalidOperationException(
                "Source does not compile:" + Environment.NewLine + string.Join(Environment.NewLine, errors) + Environment.NewLine + source);
        }

        return Assembly.Load(stream.ToArray());
    }

    private static ImmutableArray<MetadataReference> LoadReferences()
    {
        // Force the EF Core / SQLite assemblies the probes use to be part of the
        // trusted platform assembly list resolution below.
        _ = typeof(Microsoft.EntityFrameworkCore.DbContext).Assembly;
        _ = typeof(Microsoft.EntityFrameworkCore.SqliteDbContextOptionsBuilderExtensions).Assembly;
        _ = typeof(Microsoft.Data.Sqlite.SqliteConnection).Assembly;

        var trusted = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        return trusted
            .Where(path => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToImmutableArray();
    }
}
