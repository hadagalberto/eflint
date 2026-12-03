using System.Threading.Tasks;
using EfLint.Analyzers;
using EfLint.Tests.TestInfrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace EfLint.Tests.Correctness;

/// <summary>P2-11, EFL2010: blocking on the task returned by an EF Core async method.</summary>
public class BlockingOnEfTaskAnalyzerTests
{
    [Theory]
    [InlineData("var blogs = {|EFL2010:db.Blogs.ToListAsync().Result|};")]
    [InlineData("var count = {|EFL2010:db.Blogs.CountAsync(ct).Result|};")]
    [InlineData("{|EFL2010:db.SaveChangesAsync().Wait()|};")]
    [InlineData("{|EFL2010:db.SaveChangesAsync(ct).Wait(1000)|};")]
    [InlineData("var blogs = {|EFL2010:db.Blogs.ToListAsync().GetAwaiter().GetResult()|};")]
    [InlineData("var blogs = {|EFL2010:db.Blogs.ToListAsync().ConfigureAwait(false).GetAwaiter().GetResult()|};")]
    [InlineData("var blog = {|EFL2010:db.Blogs.FindAsync(1).Result|};")]
    [InlineData("var blog = {|EFL2010:db.Blogs.FindAsync(1).AsTask().Result|};")]
    [InlineData("var any = {|EFL2010:db.Blogs.Where(b => b.Id > 1).AnyAsync().GetAwaiter().GetResult()|};")]
    [InlineData("var n = {|EFL2010:db.Database.ExecuteSqlRawAsync(\"DELETE FROM Blogs\").Result|};")]
    [InlineData("var ok = {|EFL2010:db.Database.CanConnectAsync().Result|};")]
    [InlineData("var task = db.Blogs.ToListAsync(); var blogs = {|EFL2010:task.Result|};")]
    public Task BlockingOnEfTask_Reports(string statement) => Verify(statement);

    // Blocking is reported in async and sync code alike.
    [Fact]
    public Task InAsyncMethod_Reports() =>
        EfLintTestResources.VerifyAnalyzerAsync<BlockingOnEfTaskAnalyzer>("""
            public class Sample
            {
                public async Task<int> M(BlogContext db)
                {
                    await Task.Yield();
                    return {|EFL2010:db.Blogs.CountAsync().Result|};
                }
            }
            """);

    [Fact]
    public Task Message_NamesFormAndMethod()
    {
        var test = new CSharpAnalyzerTest<BlockingOnEfTaskAnalyzer, DefaultVerifier>
        {
            ReferenceAssemblies = EfLintTestResources.EfCore,
            TestCode = EfLintTestResources.WithModel("""
                public class Sample
                {
                    public void M(BlogContext db) => {|#0:db.SaveChangesAsync().GetAwaiter().GetResult()|};
                }
                """),
        };
        test.ExpectedDiagnostics.Add(new DiagnosticResult("EFL2010", DiagnosticSeverity.Warning)
            .WithLocation(0)
            .WithArguments("GetAwaiter().GetResult()", "SaveChangesAsync"));
        return test.RunAsync();
    }

    [Theory]
    [InlineData("var blogs = db.Blogs.ToList();")]
    [InlineData("var t = Task.FromResult(1); var x = t.Result; Task.Delay(1).Wait();")]
    [InlineData("var x = Task.Run(() => 1).GetAwaiter().GetResult();")]
    [InlineData("var t1 = db.Blogs.ToListAsync(); Task.WaitAll(t1); var blogs = t1.Result;")]
    [InlineData("var t = db.Blogs.ToListAsync(); t = Task.FromResult(new List<Blog>()); var blogs = t.Result;")]
    [InlineData("var t = db.Blogs.CountAsync(); _ = t.ContinueWith(done => done.Result);")]
    [InlineData("var helper = new Helper(); var x = helper.LoadAsync().Result;")]
    public Task NotBlockingOnEfTask_NoDiagnostic(string statement) => Verify(statement);

    // A task that was awaited first is already complete; reading Result does not block.
    [Fact]
    public Task AwaitedTask_NoDiagnostic() =>
        EfLintTestResources.VerifyAnalyzerAsync<BlockingOnEfTaskAnalyzer>("""
            public class Sample
            {
                public async Task<int> M(BlogContext db)
                {
                    var task = db.Blogs.CountAsync();
                    await task;
                    return task.Result;
                }
            }
            """);

    [Fact]
    public Task WhenAllThenResult_NoDiagnostic() =>
        EfLintTestResources.VerifyAnalyzerAsync<BlockingOnEfTaskAnalyzer>("""
            public class Sample
            {
                public async Task<int> M(BlogContext first, BlogContext second)
                {
                    var a = first.Blogs.CountAsync();
                    var b = second.Blogs.CountAsync();
                    await Task.WhenAll(a, b);
                    return a.Result + b.Result;
                }
            }
            """);

    [Fact]
    public Task RuleDisabled_NoDiagnostic() =>
        EfLintTestResources.VerifyAnalyzerWithEditorConfigAsync<BlockingOnEfTaskAnalyzer>("""
            public class Sample
            {
                public int M(BlogContext db) => db.Blogs.CountAsync().Result;
            }
            """, "eflint.EFL2010.enabled = false");

    private static Task Verify(string statement) =>
        EfLintTestResources.VerifyAnalyzerAsync<BlockingOnEfTaskAnalyzer>($$"""
            public class Helper
            {
                public Task<int> LoadAsync() => Task.FromResult(1);
            }

            public class Sample
            {
                public void M(BlogContext db, CancellationToken ct)
                {
                    {{statement}}
                }
            }
            """);
}
