using System.Threading.Tasks;
using EfLint.Analyzers;
using EfLint.Tests.TestInfrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace EfLint.Tests.Correctness;

/// <summary>
/// P2-11, EFL2009: a second operation on one DbContext before the first is awaited. The
/// two shapes from the plan are the WhenAll of two pending queries and Task.Run using the
/// context. EF Core's own concurrency detector is the oracle for these shapes in
/// <see cref="Runtime.ConcurrentContextRuntimeTests"/>.
/// </summary>
public class ConcurrentContextUseAnalyzerTests
{
    [Fact]
    public Task TwoPendingQueriesThenWhenAll_Reports() =>
        Verify("""
            var t1 = db.Blogs.ToListAsync(ct);
            var t2 = db.Blogs.Where(b => b.Id > 1).{|EFL2009:ToListAsync|}(ct);
            await Task.WhenAll(t1, t2);
            """);

    [Fact]
    public Task WhenAllWithInlineQueries_Reports() =>
        Verify("""
            await Task.WhenAll(db.Blogs.CountAsync(ct), db.Blogs.{|EFL2009:AnyAsync|}(ct));
            """);

    [Fact]
    public Task SyncQueryWhileAsyncPending_Reports() =>
        Verify("""
            var pending = db.Blogs.ToListAsync(ct);
            var count = db.Blogs.{|EFL2009:Count|}();
            var blogs = await pending;
            """);

    [Fact]
    public Task SaveChangesWhilePending_Reports() =>
        Verify("""
            var pending = db.Blogs.FirstOrDefaultAsync(ct);
            await db.{|EFL2009:SaveChangesAsync|}(ct);
            await pending;
            """);

    [Fact]
    public Task DatabaseFacadeWhilePending_Reports() =>
        Verify("""
            var pending = db.Database.ExecuteSqlRawAsync("DELETE FROM Blogs WHERE Id = 1", ct);
            var blogs = await db.Blogs.{|EFL2009:ToListAsync|}(ct);
            await pending;
            """);

    [Fact]
    public Task TaskRunThenQuery_Reports() =>
        Verify("""
            var background = Task.Run(() => db.Blogs.ToList());
            var count = await db.Blogs.{|EFL2009:CountAsync|}(ct);
            await background;
            """);

    [Fact]
    public Task TwoTaskRuns_Reports() =>
        Verify("""
            var a = Task.Run(() => db.Blogs.Count());
            var b = Task.{|EFL2009:Run|}(() => db.Blogs.Any());
            await Task.WhenAll(a, b);
            """);

    [Fact]
    public Task FireAndForgetTaskRun_Reports() =>
        Verify("""
            _ = Task.{|EFL2009:Run|}(async () => await db.Blogs.ToListAsync());
            await Task.Yield();
            """);

    [Fact]
    public Task PendingQueryAddedInLoop_Reports() =>
        Verify("""
            var tasks = new List<Task<Blog?>>();
            foreach (var id in new[] { 1, 2, 3 })
            {
                tasks.Add(db.Blogs.{|EFL2009:FirstOrDefaultAsync|}(b => b.Id == id, ct));
            }

            await Task.WhenAll(tasks);
            """);

    [Fact]
    public Task FieldContext_Reports() =>
        EfLintTestResources.VerifyAnalyzerAsync<ConcurrentContextUseAnalyzer>("""
            public class Repository
            {
                private readonly BlogContext _db = new();

                public async Task M(CancellationToken ct)
                {
                    var t1 = _db.Blogs.CountAsync(ct);
                    var t2 = _db.Blogs.{|EFL2009:CountAsync|}(ct);
                    await Task.WhenAll(t1, t2);
                }
            }
            """);

    [Fact]
    public Task Message_NamesBothOperations()
    {
        var test = new CSharpAnalyzerTest<ConcurrentContextUseAnalyzer, DefaultVerifier>
        {
            ReferenceAssemblies = EfLintTestResources.EfCore,
            TestCode = EfLintTestResources.WithModel("""
                public class Sample
                {
                    public async Task M(BlogContext db)
                    {
                        var t1 = db.Blogs.CountAsync();
                        var t2 = db.Blogs.{|#0:ToListAsync|}();
                        await Task.WhenAll(t1, t2);
                    }
                }
                """),
        };
        test.ExpectedDiagnostics.Add(new DiagnosticResult("EFL2009", DiagnosticSeverity.Warning)
            .WithLocation(0)
            .WithArguments("'ToListAsync' starts on 'db' before the earlier 'CountAsync' on the same context is awaited"));
        return test.RunAsync();
    }

    [Fact]
    public Task SequentialAwaits_NoDiagnostic() =>
        Verify("""
            var blogs = await db.Blogs.ToListAsync(ct);
            var count = await db.Blogs.CountAsync(ct);
            await db.SaveChangesAsync(ct);
            """);

    [Fact]
    public Task PendingAwaitedBeforeNextQuery_NoDiagnostic() =>
        Verify("""
            var pending = db.Blogs.ToListAsync(ct);
            var blogs = await pending;
            var count = await db.Blogs.CountAsync(ct);
            """);

    [Fact]
    public Task TwoContexts_NoDiagnostic() =>
        EfLintTestResources.VerifyAnalyzerAsync<ConcurrentContextUseAnalyzer>("""
            public class Sample
            {
                public async Task M(BlogContext first, BlogContext second, CancellationToken ct)
                {
                    var t1 = first.Blogs.ToListAsync(ct);
                    var t2 = second.Blogs.ToListAsync(ct);
                    await Task.WhenAll(t1, t2);
                }
            }
            """);

    [Fact]
    public Task TaskRunWithOwnContext_NoDiagnostic() =>
        Verify("""
            var background = Task.Run(async () =>
            {
                using var own = new BlogContext();
                return await own.Blogs.CountAsync();
            });
            var count = await db.Blogs.CountAsync(ct);
            await background;
            """);

    [Fact]
    public Task AwaitedTaskRun_NoDiagnostic() =>
        Verify("""
            var blogs = await Task.Run(() => db.Blogs.ToList());
            var count = await db.Blogs.CountAsync(ct);
            """);

    [Fact]
    public Task ReturnedTask_NoDiagnostic() =>
        EfLintTestResources.VerifyAnalyzerAsync<ConcurrentContextUseAnalyzer>("""
            public class Sample
            {
                public Task<List<Blog>> M(BlogContext db) => db.Blogs.ToListAsync();
            }
            """);

    [Fact]
    public Task QueryInsideLambdaNotRunYet_NoDiagnostic() =>
        Verify("""
            var pending = db.Blogs.ToListAsync(ct);
            Func<int> later = () => db.Blogs.Count();
            var blogs = await pending;
            var count = later();
            """);

    [Fact]
    public Task NonEfWorkWhilePending_NoDiagnostic() =>
        Verify("""
            var pending = db.Blogs.ToListAsync(ct);
            var numbers = new List<int> { 3, 1, 2 }.OrderBy(n => n).ToList();
            await Task.Delay(1, ct);
            var blogs = await pending;
            """);

    [Fact]
    public Task RuleDisabled_NoDiagnostic() =>
        EfLintTestResources.VerifyAnalyzerWithEditorConfigAsync<ConcurrentContextUseAnalyzer>("""
            public class Sample
            {
                public async Task M(BlogContext db)
                {
                    await Task.WhenAll(db.Blogs.CountAsync(), db.Blogs.AnyAsync());
                }
            }
            """, "eflint.EFL2009.enabled = false");

    private static Task Verify(string body) =>
        EfLintTestResources.VerifyAnalyzerAsync<ConcurrentContextUseAnalyzer>($$"""
            public class Sample
            {
                public async Task M(BlogContext db, CancellationToken ct)
                {
            {{Indent(body)}}
                }
            }
            """);

    private static string Indent(string body) =>
        string.Join("\n", body.Replace("\r\n", "\n").TrimEnd().Split('\n'))
            .Replace("\n", "\n        ")
            .Insert(0, "        ");
}
