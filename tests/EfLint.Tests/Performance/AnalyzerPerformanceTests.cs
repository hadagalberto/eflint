using System;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;
using EfLint.Analyzers;
using EfLint.Tests.TestInfrastructure;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace EfLint.Tests.Performance;

[Collection(TimingCollection.Name)]
public class AnalyzerPerformanceTests
{
    /// <summary>
    /// Deterministic half, in the default run: 2,000 constant raw SQL calls are analyzed and
    /// none is reported (a constant SQL text cannot carry injected values).
    /// </summary>
    [Fact]
    public Task AnalyzeTwoThousandMethods_ConstantSql_NoDiagnostics() => CreateTest().RunAsync();

    /// <summary>
    /// Wall-clock half: skipped unless <c>EFLINT_PERF=1</c> (see <see cref="PerfFactAttribute"/>).
    /// </summary>
    [PerfFact]
    [Trait("Category", "Perf")]
    public async Task AnalyzeTwoThousandMethods_CompletesWithinBudget()
    {
        var test = CreateTest();

        var stopwatch = Stopwatch.StartNew();
        await test.RunAsync();
        stopwatch.Stop();

        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(60),
            $"Analyzing 2,000 methods took {stopwatch.ElapsedMilliseconds} ms, above the 60 s budget.");
    }

    private static CSharpAnalyzerTest<RawSqlInjectionAnalyzer, DefaultVerifier> CreateTest()
    {
        var source = new StringBuilder();
        source.AppendLine("public class Sample");
        source.AppendLine("{");
        for (var i = 0; i < 2000; i++)
        {
            source.AppendLine($"    public void M{i}(BlogContext db) {{ db.Blogs.FromSqlRaw(\"SELECT 1\"); }}");
        }

        source.AppendLine("}");

        return new CSharpAnalyzerTest<RawSqlInjectionAnalyzer, DefaultVerifier>
        {
            ReferenceAssemblies = EfLintTestResources.EfCore,
            TestCode = EfLintTestResources.WithModel(source.ToString()),
        };
    }
}
