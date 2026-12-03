using System.Threading.Tasks;
using EfLint.Analyzers;
using EfLint.Tests.TestInfrastructure;
using Xunit;

namespace EfLint.Tests.Performance;

public class FirstWithoutOrderByAnalyzerTests
{
    [Fact]
    public async Task First_NoOrderBy_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blog = db.Blogs.{|EFL1005:First|}();
                }
            }
            """);
    }

    [Fact]
    public async Task FirstOrDefault_NoOrderBy_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blog = db.Blogs.{|EFL1005:FirstOrDefault|}();
                }
            }
            """);
    }

    // P2-7: this test used to expect EFL1005. A filtered First matches EF Core's own
    // FirstWithoutOrderByAndFilterWarning, which stays silent when the query has a filter;
    // the filtered shape is now reported only with eflint.EFL1005.includeFiltered = true.
    [Fact]
    public async Task FirstAfterWhere_NoOrderBy_NoDiagnosticByDefault()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blog = db.Blogs.Where(b => b.Id > 0).First();
                }
            }
            """);
    }

    [Fact]
    public async Task FirstAfterTake_NoOrderBy_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blog = db.Blogs.Take(1).{|EFL1005:First|}();
                }
            }
            """);
    }

    [Fact]
    public async Task FirstOrDefaultAfterAsNoTracking_NoOrderBy_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blog = db.Blogs.AsNoTracking().{|EFL1005:FirstOrDefault|}();
                }
            }
            """);
    }

    // P2-7: the Where below the projection is a filter, so the default no longer reports
    // this shape (see FirstAfterWhere_NoOrderBy_NoDiagnosticByDefault). The projection is
    // still walked: ProjectionWithoutFilter_Reports and the includeFiltered variant below.
    [Fact]
    public async Task FirstOrDefaultAfterProjection_NoOrderBy_NoDiagnosticByDefault()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var name = db.Blogs.Where(b => b.Id > 0).Select(b => b.Name).FirstOrDefault();
                }
            }
            """);
    }

    [Fact]
    public async Task ProjectionWithoutFilter_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var name = db.Blogs.Select(b => b.Name).{|EFL1005:FirstOrDefault|}();
                }
            }
            """);
    }

    [Fact]
    public async Task IncludeFilteredOption_FilteredProjection_Reports()
    {
        await VerifyWithIncludeFilteredAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var name = db.Blogs.Where(b => b.Id > 0).Select(b => b.Name).{|EFL1005:FirstOrDefault|}();
                }
            }
            """);
    }

    [Fact]
    public async Task StaticQueryableFirst_NoOrderBy_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blog = Queryable.{|EFL1005:First|}(db.Blogs);
                }
            }
            """);
    }

    // P2-7: this test used to expect EFL1005; a predicate is a filter (see above).
    [Fact]
    public async Task FirstWithPredicate_NoOrderBy_NoDiagnosticByDefault()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blog = db.Blogs.First(b => b.Id > 0);
                }
            }
            """);
    }

    [Fact]
    public async Task FirstOrDefaultWithPredicate_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public Blog? Find(BlogContext db, int id) => db.Blogs.FirstOrDefault(b => b.Id == id);
            }
            """);
    }

    [Fact]
    public async Task WhereThenFirst_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public Blog Find(BlogContext db, int id) => db.Blogs.Where(b => b.Id == id).AsNoTracking().First();
            }
            """);
    }

    [Fact]
    public async Task FirstAsyncWithPredicate_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public Task<Blog> Find(BlogContext db, int id, CancellationToken ct) => db.Blogs.FirstAsync(b => b.Id == id, ct);
            }
            """);
    }

    [Fact]
    public async Task FirstOrDefaultAsyncWithoutOrder_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public Task<Blog?> Any(BlogContext db, CancellationToken ct) => db.Blogs.{|EFL1005:FirstOrDefaultAsync|}(ct);
            }
            """);
    }

    [Fact]
    public async Task FirstAsyncWithoutOrder_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public Task<Blog> Any(BlogContext db) => db.Blogs.AsNoTracking().{|EFL1005:FirstAsync|}();
            }
            """);
    }

    [Fact]
    public async Task OrderedFirstOrDefaultAsync_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public Task<Blog?> Oldest(BlogContext db, CancellationToken ct) => db.Blogs.OrderBy(b => b.Id).FirstOrDefaultAsync(ct);
            }
            """);
    }

    [Fact]
    public async Task LastOrDefaultWithoutOrder_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blog = db.Blogs.{|EFL1005:LastOrDefault|}();
                }
            }
            """);
    }

    // EF Core cannot translate Last without an ordering and throws, filter or not (see
    // FirstLastRuntimeTests), so a filtered Last is still reported by default.
    [Fact]
    public async Task LastWithPredicateWithoutOrder_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blog = db.Blogs.{|EFL1005:Last|}(b => b.Id > 0);
                }
            }
            """);
    }

    [Fact]
    public async Task LastAsyncAfterWhereWithoutOrder_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public Task<Blog?> M(BlogContext db, CancellationToken ct) =>
                    db.Blogs.Where(b => b.Id > 0).{|EFL1005:LastOrDefaultAsync|}(ct);
            }
            """);
    }

    [Fact]
    public async Task OrderedLastAsync_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public Task<Blog> M(BlogContext db) => db.Blogs.OrderBy(b => b.Id).LastAsync();
            }
            """);
    }

    [Fact]
    public async Task LastOnInMemoryList_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public Blog M(List<Blog> blogs) => blogs.Last();
            }
            """);
    }

    [Fact]
    public async Task IncludeFilteredOption_FilteredFirst_Reports()
    {
        await VerifyWithIncludeFilteredAsync("""
            public class Sample
            {
                public async Task M(BlogContext db, int id, CancellationToken ct)
                {
                    var a = db.Blogs.{|EFL1005:FirstOrDefault|}(b => b.Id == id);
                    var b = db.Blogs.Where(x => x.Id == id).{|EFL1005:First|}();
                    var c = await db.Blogs.{|EFL1005:FirstAsync|}(x => x.Id == id, ct);
                    var d = db.Blogs.OrderBy(x => x.Id).First(x => x.Id == id);
                }
            }
            """);
    }

    [Fact]
    public async Task IncludeFilteredOption_False_FilteredFirst_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerWithEditorConfigAsync<FirstWithoutOrderByAnalyzer>("""
            public class Sample
            {
                public Blog? M(BlogContext db, int id) => db.Blogs.FirstOrDefault(b => b.Id == id);
            }
            """, "eflint.EFL1005.includeFiltered = false");
    }

    [Fact]
    public async Task OrderedByFirst_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blog = db.Blogs.OrderBy(b => b.Id).First();
                }
            }
            """);
    }

    [Fact]
    public async Task OrderedByDescendingFirstOrDefault_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blog = db.Blogs.OrderByDescending(b => b.Id).FirstOrDefault();
                }
            }
            """);
    }

    [Fact]
    public async Task WhereThenOrderByFirst_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blog = db.Blogs.Where(b => b.Id > 0).OrderBy(b => b.Name).First();
                }
            }
            """);
    }

    [Fact]
    public async Task Single_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blog = db.Blogs.Single();
                }
            }
            """);
    }

    [Fact]
    public async Task FirstOnInMemoryList_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M()
                {
                    var blog = new List<Blog>().First();
                }
            }
            """);
    }

    [Fact]
    public async Task FirstAfterToList_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blog = db.Blogs.ToList().First();
                }
            }
            """);
    }

    [Fact]
    public async Task Any_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var exists = db.Blogs.Any();
                }
            }
            """);
    }

    [Fact]
    public async Task OrderingBeforeTake_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blog = db.Blogs.OrderBy(b => b.Id).Take(1).First();
                }
            }
            """);
    }

    [Fact]
    public async Task StaticQueryableFirstWithOrdering_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blog = Queryable.First(db.Blogs.OrderBy(b => b.Id));
                }
            }
            """);
    }

    [Fact]
    public async Task ThenByOrdering_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blog = db.Blogs.OrderBy(b => b.Id).ThenBy(b => b.Name).First();
                }
            }
            """);
    }

    private static Task VerifyAsync(string code) =>
        EfLintTestResources.VerifyAnalyzerAsync<FirstWithoutOrderByAnalyzer>(code);

    private static Task VerifyWithIncludeFilteredAsync(string code) =>
        EfLintTestResources.VerifyAnalyzerWithEditorConfigAsync<FirstWithoutOrderByAnalyzer>(code, "eflint.EFL1005.includeFiltered = true");
}
