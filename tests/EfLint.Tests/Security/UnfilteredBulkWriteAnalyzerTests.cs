using System.Threading.Tasks;
using EfLint.Analyzers;
using EfLint.Tests.TestInfrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace EfLint.Tests.Security;

/// <summary>
/// P2-11, EFL3003: ExecuteDelete/ExecuteUpdate on a whole DbSet. The runtime behaviour
/// (every row changes, a Where limits the rows) is checked against EF Core 8 + SQLite in
/// <see cref="Runtime.BulkWriteRuntimeTests"/>.
/// </summary>
public class UnfilteredBulkWriteAnalyzerTests
{
    [Theory]
    [InlineData("db.Blogs.{|EFL3003:ExecuteDelete|}();")]
    [InlineData("await db.Blogs.{|EFL3003:ExecuteDeleteAsync|}(ct);")]
    [InlineData("db.Blogs.{|EFL3003:ExecuteUpdate|}(s => s.SetProperty(b => b.Name, \"x\"));")]
    [InlineData("await db.Blogs.{|EFL3003:ExecuteUpdateAsync|}(s => s.SetProperty(b => b.Name, \"x\"), ct);")]
    [InlineData("db.Set<Blog>().{|EFL3003:ExecuteDelete|}();")]
    [InlineData("db.Blogs.AsNoTracking().TagWith(\"cleanup\").{|EFL3003:ExecuteDelete|}();")]
    [InlineData("db.Blogs.IgnoreQueryFilters().{|EFL3003:ExecuteDelete|}();")]
    [InlineData("db.Blogs.OrderBy(b => b.Id).{|EFL3003:ExecuteDelete|}();")]
    [InlineData("RelationalQueryableExtensions.{|EFL3003:ExecuteDelete|}(db.Blogs);")]
    [InlineData("RelationalQueryableExtensions.{|EFL3003:ExecuteUpdate|}(setPropertyCalls: s => s.SetProperty(b => b.Name, \"x\"), source: db.Blogs);")]
    [InlineData("var set = db.Blogs; set.{|EFL3003:ExecuteDelete|}();")]
    // A true predicate retains all rows. See BulkWriteRuntimeTests for the SQLite oracle.
    [InlineData("db.Blogs.Where(b => true).{|EFL3003:ExecuteDelete|}();")]
    public Task UnfilteredBulkWrite_Reports(string statement) =>
        Verify(statement);

    [Fact]
    public Task DbSetParameter_Reports() =>
        EfLintTestResources.VerifyAnalyzerAsync<UnfilteredBulkWriteAnalyzer>("""
            public class Sample
            {
                public int Purge(DbSet<Blog> blogs) => blogs.{|EFL3003:ExecuteDelete|}();
            }
            """);

    [Fact]
    public Task Message_NamesMethodAndEntity()
    {
        var test = new CSharpAnalyzerTest<UnfilteredBulkWriteAnalyzer, DefaultVerifier>
        {
            ReferenceAssemblies = EfLintTestResources.EfCore,
            TestCode = EfLintTestResources.WithModel("""
                public class Sample
                {
                    public int Purge(BlogContext db) => db.Blogs.{|#0:ExecuteDelete|}();
                }
                """),
        };
        test.ExpectedDiagnostics.Add(new DiagnosticResult("EFL3003", DiagnosticSeverity.Warning)
            .WithLocation(0)
            .WithArguments("ExecuteDelete", "Blog"));
        return test.RunAsync();
    }

    [Theory]
    [InlineData("db.Blogs.Where(b => b.Id == 1).ExecuteDelete();")]
    [InlineData("await db.Blogs.Where(b => b.Name == \"\").ExecuteDeleteAsync(ct);")]
    [InlineData("db.Blogs.Where(b => b.Id > 10).ExecuteUpdate(s => s.SetProperty(b => b.Name, \"x\"));")]
    [InlineData("db.Blogs.AsNoTracking().Where(b => b.Id == 1).TagWith(\"x\").ExecuteDelete();")]
    [InlineData("db.Blogs.OrderBy(b => b.Id).Take(10).ExecuteDelete();")]
    [InlineData("db.Blogs.Where(b => false).ExecuteDelete();")]
    [InlineData("IQueryable<Blog> query = db.Blogs; if (ct.CanBeCanceled) { query = query.Where(b => b.Id == 1); } query.ExecuteDelete();")]
    [InlineData("db.Blogs.Remove(new Blog()); db.SaveChanges();")]
    [InlineData("db.Database.ExecuteSqlRaw(\"DELETE FROM Blogs WHERE Id = 1\");")]
    public Task FilteredOrOtherWrite_NoDiagnostic(string statement) =>
        Verify(statement);

    [Fact]
    public Task QueryableParameter_NoDiagnostic() =>
        EfLintTestResources.VerifyAnalyzerAsync<UnfilteredBulkWriteAnalyzer>("""
            public class Sample
            {
                public int Purge(IQueryable<Blog> blogs) => blogs.ExecuteDelete();
            }
            """);

    // A user method with the same name is not EF Core's bulk write.
    [Fact]
    public Task UserMethodNamedExecuteDelete_NoDiagnostic() =>
        EfLintTestResources.VerifyAnalyzerAsync<UnfilteredBulkWriteAnalyzer>("""
            public static class MyExtensions
            {
                public static int ExecuteDelete<T>(this DbSet<T> set) where T : class => 0;
            }

            public class Sample
            {
                public int Purge(BlogContext db) => MyExtensions.ExecuteDelete(db.Blogs);
            }
            """);

    [Fact]
    public Task RuleDisabled_NoDiagnostic() =>
        EfLintTestResources.VerifyAnalyzerWithEditorConfigAsync<UnfilteredBulkWriteAnalyzer>("""
            public class Sample
            {
                public int Purge(BlogContext db) => db.Blogs.ExecuteDelete();
            }
            """, "eflint.EFL3003.enabled = false");

    private static Task Verify(string statement) =>
        EfLintTestResources.VerifyAnalyzerAsync<UnfilteredBulkWriteAnalyzer>($$"""
            public class Sample
            {
                public async Task M(BlogContext db, CancellationToken ct)
                {
                    {{statement}}
                    await Task.Yield();
                }
            }
            """);
}
