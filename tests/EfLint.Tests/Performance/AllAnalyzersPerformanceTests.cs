using System;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EfLint.Analyzers;
using EfLint.Tests.TestInfrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace EfLint.Tests.Performance;

/// <summary>
/// P1-4: every EfLint analyzer runs together over a large generated project in which each
/// method triggers the expensive paths (a sync materializer and a Count() comparison in an
/// async method with a CancellationToken in scope, SaveChanges in a loop, Include). The
/// per-analyzer execution time comes from Roslyn's own analyzer telemetry
/// (<c>logAnalyzerExecutionTime: true</c>), the same numbers
/// <c>dotnet build -p:ReportAnalyzer=true</c> prints.
/// </summary>
[Collection(TimingCollection.Name)]
public class AllAnalyzersPerformanceTests
{
    private const int ClassCount = 40;
    private const int MethodsPerClass = 100;

    // Budgets for a 2-vCPU GitHub-hosted runner, from the plan's acceptance criteria.
    private static readonly TimeSpan PerAnalyzerBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(8);

    private const string Model = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.EntityFrameworkCore;

        public class Post
        {
            public int Id { get; set; }
            public int BlogId { get; set; }
        }

        public class Blog
        {
            public int Id { get; set; }
            public string Name { get; set; } = string.Empty;
            public List<Post> Posts { get; set; } = new();
        }

        public class BlogContext : DbContext
        {
            public DbSet<Blog> Blogs => Set<Blog>();
            public DbSet<Post> Posts => Set<Post>();
        }

        """;

    private readonly ITestOutputHelper _output;

    public AllAnalyzersPerformanceTests(ITestOutputHelper output)
    {
        _output = output;
    }

    /// <summary>
    /// The deterministic half of the scenario, in the default run: the generated project is
    /// analyzed in full and every rule being timed in
    /// <see cref="AllAnalyzers_FourThousandAsyncMethods_StayWithinBudget"/> reports exactly
    /// once per expected site.
    /// </summary>
    [Fact]
    public async Task AllAnalyzers_FourThousandAsyncMethods_ReportEveryExpectedDiagnostic()
    {
        var (diagnostics, _) = await RunAsync(AllAnalyzers(), ClassCount, MethodsPerClass);
        AssertExpectedDiagnostics(diagnostics);
    }

    /// <summary>
    /// The wall-clock half: skipped unless <c>EFLINT_PERF=1</c> (see
    /// <see cref="PerfFactAttribute"/>), because a shared or loaded machine can miss a
    /// 2,000 ms budget without any change in the analyzers.
    /// </summary>
    [PerfFact]
    [Trait("Category", "Perf")]
    public async Task AllAnalyzers_FourThousandAsyncMethods_StayWithinBudget()
    {
        var analyzers = AllAnalyzers();

        // Warm up the JIT and EF symbol resolution on a small compilation first, so the
        // measured run reflects steady-state analyzer cost.
        await RunAsync(analyzers, classCount: 1, methodsPerClass: 5);

        var (diagnostics, telemetry) = await RunAsync(analyzers, ClassCount, MethodsPerClass);

        var total = TimeSpan.Zero;
        foreach (var (analyzer, time) in telemetry.OrderByDescending(entry => entry.Time))
        {
            _output.WriteLine($"{analyzer.GetType().Name,-40} {time.TotalMilliseconds,10:F0} ms");
            total += time;
        }

        _output.WriteLine($"{"total",-40} {total.TotalMilliseconds,10:F0} ms");

        AssertExpectedDiagnostics(diagnostics);

        foreach (var (analyzer, time) in telemetry)
        {
            Assert.True(
                time < PerAnalyzerBudget,
                $"{analyzer.GetType().Name} took {time.TotalMilliseconds:F0} ms (budget {PerAnalyzerBudget.TotalMilliseconds:F0} ms).");
        }

        Assert.True(total < TotalBudget, $"All analyzers took {total.TotalMilliseconds:F0} ms (budget {TotalBudget.TotalMilliseconds:F0} ms).");
    }

    private static ImmutableArray<DiagnosticAnalyzer> AllAnalyzers()
    {
        var analyzers = typeof(RawSqlInjectionAnalyzer).Assembly.GetTypes()
            .Where(type => typeof(DiagnosticAnalyzer).IsAssignableFrom(type) && !type.IsAbstract)
            .Select(type => (DiagnosticAnalyzer)Activator.CreateInstance(type)!)
            .ToImmutableArray();
        Assert.True(analyzers.Length >= 20, $"Expected every EfLint analyzer, found {analyzers.Length}.");
        return analyzers;
    }

    private static void AssertExpectedDiagnostics(ImmutableArray<Diagnostic> diagnostics)
    {
        // The generated code really exercises the rules being timed: one sync ToList and
        // one Count() (EFL2001), one Count() > 0 (EFL1002), one SaveChanges in a loop
        // (EFL1007) and one async call without the in-scope token (EFL2002) per method.
        var methods = ClassCount * MethodsPerClass;
        Assert.Equal(methods * 3, diagnostics.Count(d => d.Id == "EFL2001"));
        Assert.Equal(methods, diagnostics.Count(d => d.Id == "EFL1002"));
        Assert.Equal(methods, diagnostics.Count(d => d.Id == "EFL1007"));
        Assert.Equal(methods, diagnostics.Count(d => d.Id == "EFL2002"));
    }

    // The faster token lookup must keep the scope semantics fixed in the 2026-11 review:
    // a token declared in a sibling block is not in scope (passing it would be CS0103), so
    // the method parameter is used.
    [Fact]
    public Task EFL2001_SiblingBlockToken_UsesParameter() =>
        EfLintTestResources.VerifyCodeFixAsync<SyncOverAsyncAnalyzer, EfLint.CodeFixes.Correctness.SyncOverAsyncCodeFixProvider>(
            """
            public class Sample
            {
                public async Task M(BlogContext db, CancellationToken outer)
                {
                    {
                        var inner = CancellationToken.None;
                        _ = inner;
                    }

                    var blogs = db.Blogs.{|EFL2001:ToList|}();
                }
            }
            """,
            """
            public class Sample
            {
                public async Task M(BlogContext db, CancellationToken outer)
                {
                    {
                        var inner = CancellationToken.None;
                        _ = inner;
                    }

                    var blogs = await db.Blogs.ToListAsync(outer);
                }
            }
            """);

    // The innermost (latest declared) token in scope wins: a lambda parameter, an out
    // variable, a foreach variable and a using declaration are all candidates.
    [Theory]
    [InlineData("Func<CancellationToken, Task> f = async lambdaToken => { var blogs = db.Blogs.{|EFL2001:ToList|}(); };", "lambdaToken")]
    [InlineData("if (TryGet(out var outToken)) { var blogs = db.Blogs.{|EFL2001:ToList|}(); }", "outToken")]
    [InlineData("foreach (var loopToken in new[] { ct }) { var blogs = db.Blogs.{|EFL2001:ToList|}(); }", "loopToken")]
    [InlineData("if (Box() is CancellationToken patternToken) { var blogs = db.Blogs.{|EFL2001:ToList|}(); }", "patternToken")]
    [InlineData("using var source = new CancellationTokenSource(); var linked = source.Token; var blogs = db.Blogs.{|EFL2001:ToList|}();", "linked")]
    public Task EFL2001_InnermostTokenInScope_IsUsed(string body, string expectedToken)
    {
        const string template = """
            public class Sample
            {
                public async Task M(BlogContext db, CancellationToken ct)
                {
                    BODY
                    await Task.CompletedTask;
                }

                private static bool TryGet(out CancellationToken token) { token = default; return true; }
                private static object Box() => CancellationToken.None;
            }
            """;
        var before = template.Replace("BODY", body);
        var after = template.Replace(
            "BODY",
            body.Replace("db.Blogs.{|EFL2001:ToList|}()", $"await db.Blogs.ToListAsync({expectedToken})"));
        return EfLintTestResources.VerifyCodeFixAsync<SyncOverAsyncAnalyzer, EfLint.CodeFixes.Correctness.SyncOverAsyncCodeFixProvider>(before, after);
    }

    // Inside a lambda or local function a same-named parameter or local (of another type)
    // shadows the method's token, so the lookup must still run there: passing 'ct' would
    // pass the int.
    [Theory]
    [InlineData("Func<int, Task> f = async ct => { var blogs = db.Blogs.{|EFL2001:ToList|}(); await Task.Yield(); };")]
    [InlineData("Func<Task> f = async () => { int ct = 0; var blogs = db.Blogs.{|EFL2001:ToList|}(); await Task.Yield(); };")]
    [InlineData("async Task Local(int ct) { var blogs = db.Blogs.{|EFL2001:ToList|}(); await Task.Yield(); }")]
    public Task EFL2001_ParameterShadowedInNestedFunction_NotUsed(string body)
    {
        const string template = """
            public class Sample
            {
                public async Task M(BlogContext db, CancellationToken ct)
                {
                    BODY
                    await Task.CompletedTask;
                }
            }
            """;
        var before = template.Replace("BODY", body);
        var after = template.Replace(
            "BODY",
            body.Replace("db.Blogs.{|EFL2001:ToList|}()", "await db.Blogs.ToListAsync()"));
        return EfLintTestResources.VerifyCodeFixAsync<SyncOverAsyncAnalyzer, EfLint.CodeFixes.Correctness.SyncOverAsyncCodeFixProvider>(before, after);
    }

    private static async Task<(ImmutableArray<Diagnostic> Diagnostics, (DiagnosticAnalyzer Analyzer, TimeSpan Time)[] Telemetry)> RunAsync(
        ImmutableArray<DiagnosticAnalyzer> analyzers,
        int classCount,
        int methodsPerClass)
    {
        var references = await EfLintTestResources.EfCore.ResolveAsync(LanguageNames.CSharp, CancellationToken.None);
        var trees = Enumerable.Range(0, classCount)
            .Select(index => CSharpSyntaxTree.ParseText(GenerateClass(index, methodsPerClass), path: $"Generated{index}.cs"))
            .Prepend(CSharpSyntaxTree.ParseText(Model, path: "Model.cs"));
        var compilation = CSharpCompilation.Create(
            "EfLintPerformance",
            trees,
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));

        var options = new CompilationWithAnalyzersOptions(
            new AnalyzerOptions(ImmutableArray<AdditionalText>.Empty),
            onAnalyzerException: null,
            concurrentAnalysis: false,
            logAnalyzerExecutionTime: true);
        var withAnalyzers = compilation.WithAnalyzers(analyzers, options);
        var diagnostics = await withAnalyzers.GetAnalyzerDiagnosticsAsync();
        Assert.DoesNotContain(diagnostics, d => d.Id == "AD0001");

        var telemetry = new (DiagnosticAnalyzer, TimeSpan)[analyzers.Length];
        for (var i = 0; i < analyzers.Length; i++)
        {
            var info = await withAnalyzers.GetAnalyzerTelemetryInfoAsync(analyzers[i], CancellationToken.None);
            telemetry[i] = (analyzers[i], info.ExecutionTime);
        }

        return (diagnostics, telemetry);
    }

    private static string GenerateClass(int index, int methodsPerClass)
    {
        var source = new StringBuilder();
        source.AppendLine("using System.Linq;");
        source.AppendLine("using System.Threading;");
        source.AppendLine("using System.Threading.Tasks;");
        source.AppendLine("using Microsoft.EntityFrameworkCore;");
        source.AppendLine();
        source.AppendLine($"public class Service{index}");
        source.AppendLine("{");
        for (var i = 0; i < methodsPerClass; i++)
        {
            source.AppendLine($$"""
                    public async Task<int> M{{i}}(BlogContext db, CancellationToken ct)
                    {
                        var blogs = db.Blogs.Include(b => b.Posts).ToList();
                        if (db.Posts.Count() > 0)
                        {
                            await Task.Yield();
                        }

                        foreach (var blog in blogs)
                        {
                            blog.Name = "x";
                            db.SaveChanges();
                        }

                        var first = await db.Blogs.OrderBy(b => b.Id).FirstOrDefaultAsync();
                        return blogs.Count + (first?.Id ?? 0);
                    }

                """);
        }

        source.AppendLine("}");
        return source.ToString();
    }
}
