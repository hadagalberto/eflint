using System.Collections.Immutable;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Testing;

namespace EfLint.Tests.TestInfrastructure;

internal static class EfLintTestResources
{
    /// <summary>Every line ending a code fix must be able to preserve.</summary>
    private static readonly string[] LineEndings = { "\n", "\r\n" };

    public static readonly ReferenceAssemblies Net80 = ReferenceAssemblies.Net.Net80
        .WithNuGetConfigFilePath(DotNetRunner.OfflineNuGetConfig);

    public static readonly ReferenceAssemblies EfCore = Net80.AddPackages(
        ImmutableArray.Create(new Microsoft.CodeAnalysis.Testing.PackageIdentity("Microsoft.EntityFrameworkCore.Relational", "8.0.11")));

    /// <summary>EF Core plus the lazy-loading proxies package (UseLazyLoadingProxies).</summary>
    public static readonly ReferenceAssemblies EfCoreWithProxies = Net80.AddPackages(
        ImmutableArray.Create(
            new Microsoft.CodeAnalysis.Testing.PackageIdentity("Microsoft.EntityFrameworkCore.Relational", "8.0.11"),
            new Microsoft.CodeAnalysis.Testing.PackageIdentity("Microsoft.EntityFrameworkCore.Proxies", "8.0.11")));

    /// <summary>Minimal EF Core model shared by every analyzer test.</summary>
    public const string Model = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.EntityFrameworkCore;
        using Microsoft.Extensions.DependencyInjection;

        public class Blog
        {
            public int Id { get; set; }
            public string Name { get; set; } = string.Empty;
        }

        public class BlogContext : DbContext
        {
            public DbSet<Blog> Blogs => Set<Blog>();
        }

        """;

    public static string WithModel(string code) => Model + code;

    public static Task VerifyAnalyzerAsync<TAnalyzer>(string code)
        where TAnalyzer : DiagnosticAnalyzer, new() =>
        VerifyAnalyzerAsync<TAnalyzer>(code, EfCore);

    public static Task VerifyAnalyzerAsync<TAnalyzer>(string code, ReferenceAssemblies referenceAssemblies)
        where TAnalyzer : DiagnosticAnalyzer, new()
    {
        var test = new CSharpAnalyzerTest<TAnalyzer, DefaultVerifier>
        {
            ReferenceAssemblies = referenceAssemblies,
            TestCode = WithModel(code),
        };

        return test.RunAsync();
    }

    /// <summary>Runs an analyzer test with an .editorconfig that applies to every source file.</summary>
    public static Task VerifyAnalyzerWithEditorConfigAsync<TAnalyzer>(string code, string editorConfigEntries)
        where TAnalyzer : DiagnosticAnalyzer, new()
    {
        var test = new CSharpAnalyzerTest<TAnalyzer, DefaultVerifier>
        {
            ReferenceAssemblies = EfCore,
            TestCode = WithModel(code),
        };
        test.TestState.AnalyzerConfigFiles.Add(("/.editorconfig", "root = true\n\n[*.cs]\n" + editorConfigEntries + "\n"));

        return test.RunAsync();
    }

    /// <summary>
    /// Runs a code-fix test twice, once with LF and once with CRLF sources. Code fixes must
    /// preserve the document's own line endings, so a fix that hard-codes either style fails
    /// one of the two runs.
    /// </summary>
    public static Task VerifyCodeFixAsync<TAnalyzer, TCodeFix>(string before, string after)
        where TAnalyzer : DiagnosticAnalyzer, new()
        where TCodeFix : CodeFixProvider, new()
        => RunCodeFixAsync<TAnalyzer, TCodeFix>(WithModel(before), WithModel(after), fixAll: false);

    /// <summary>Fix All variant of <see cref="VerifyCodeFixAsync{TAnalyzer,TCodeFix}"/>.</summary>
    public static Task VerifyFixAllAsync<TAnalyzer, TCodeFix>(string before, string after)
        where TAnalyzer : DiagnosticAnalyzer, new()
        where TCodeFix : CodeFixProvider, new()
        => RunCodeFixAsync<TAnalyzer, TCodeFix>(WithModel(before), WithModel(after), fixAll: true);

    /// <summary>
    /// Line-ending-agnostic code-fix verification for sources that already contain their own
    /// usings and model declarations (i.e. do not use <see cref="WithModel"/>).
    /// </summary>
    public static Task VerifyCodeFixRawAsync<TAnalyzer, TCodeFix>(string before, string after)
        where TAnalyzer : DiagnosticAnalyzer, new()
        where TCodeFix : CodeFixProvider, new()
        => RunCodeFixAsync<TAnalyzer, TCodeFix>(before, after, fixAll: false);

    /// <summary>Fix All variant of <see cref="VerifyCodeFixRawAsync{TAnalyzer,TCodeFix}"/>.</summary>
    public static Task VerifyFixAllRawAsync<TAnalyzer, TCodeFix>(string before, string after)
        where TAnalyzer : DiagnosticAnalyzer, new()
        where TCodeFix : CodeFixProvider, new()
        => RunCodeFixAsync<TAnalyzer, TCodeFix>(before, after, fixAll: true);

    /// <summary>
    /// Runs a code fix where <paramref name="model"/> lives in its own document (with the
    /// EF Core using) and the code under test lives in a document without
    /// <c>using Microsoft.EntityFrameworkCore;</c>, the usual shape of a repository class
    /// that only has <c>System.Linq</c> in scope. Verifies LF and CRLF, then compiles the
    /// fixed documents against the EF Core reference assemblies and requires zero errors.
    /// </summary>
    public static async Task RunCodeFixWithoutModelUsingAsync<TAnalyzer, TCodeFix>(
        string model,
        string before,
        string after,
        bool fixAll = false)
        where TAnalyzer : DiagnosticAnalyzer, new()
        where TCodeFix : CodeFixProvider, new()
    {
        foreach (var eol in LineEndings)
        {
            var test = new CSharpCodeFixTest<TAnalyzer, TCodeFix, DefaultVerifier>
            {
                ReferenceAssemblies = EfCore,
            };

            test.TestState.Sources.Add(("/0/Test0.cs", WithLineEndings(before, eol)));
            test.TestState.Sources.Add(("/0/Model.cs", WithLineEndings(model, eol)));
            test.FixedState.Sources.Add(("/0/Test0.cs", WithLineEndings(after, eol)));
            test.FixedState.Sources.Add(("/0/Model.cs", WithLineEndings(model, eol)));

            if (fixAll)
            {
                test.BatchFixedState.Sources.Add(("/0/Test0.cs", WithLineEndings(after, eol)));
                test.BatchFixedState.Sources.Add(("/0/Model.cs", WithLineEndings(model, eol)));
                test.CodeActionValidationMode = CodeActionValidationMode.None;
                test.NumberOfFixAllIterations = 1;
                test.NumberOfFixAllInDocumentIterations = 1;
                test.NumberOfFixAllInProjectIterations = 1;
                test.NumberOfIncrementalIterations = CountMarkups(before);
            }

            await test.RunAsync().ConfigureAwait(false);
        }

        var errors = await FixedCodeCompiler.GetErrorsAsync(after, model).ConfigureAwait(false);
        if (!errors.IsEmpty)
        {
            throw new System.InvalidOperationException(
                "Fixed code does not compile: " + string.Join(System.Environment.NewLine, errors));
        }
    }

    private static int CountMarkups(string source)
    {
        var count = 0;
        for (var index = source.IndexOf("{|EFL", System.StringComparison.Ordinal);
             index >= 0;
             index = source.IndexOf("{|EFL", index + 1, System.StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    /// <summary>Converts every line ending in <paramref name="text"/> to <paramref name="eol"/>.</summary>
    public static string WithLineEndings(string text, string eol) =>
        text.Replace("\r\n", "\n").Replace("\n", eol);

    private static async Task RunCodeFixAsync<TAnalyzer, TCodeFix>(string before, string after, bool fixAll)
        where TAnalyzer : DiagnosticAnalyzer, new()
        where TCodeFix : CodeFixProvider, new()
    {
        foreach (var eol in LineEndings)
        {
            var test = new CSharpCodeFixTest<TAnalyzer, TCodeFix, DefaultVerifier>
            {
                ReferenceAssemblies = EfCore,
                TestCode = WithLineEndings(before, eol),
                FixedCode = WithLineEndings(after, eol),
            };

            if (fixAll)
            {
                test.BatchFixedCode = WithLineEndings(after, eol);
                test.CodeActionValidationMode = CodeActionValidationMode.None;
                test.NumberOfFixAllIterations = 1;
                test.NumberOfFixAllInDocumentIterations = 1;
                test.NumberOfFixAllInProjectIterations = 1;
                test.NumberOfIncrementalIterations = 2;
            }

            await test.RunAsync().ConfigureAwait(false);
        }
    }
}
