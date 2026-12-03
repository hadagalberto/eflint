using System.Threading.Tasks;
using EfLint.Analyzers;
using EfLint.Tests.TestInfrastructure;
using Xunit;

namespace EfLint.Tests.Performance;

public class MissingAsNoTrackingAnalyzerTests
{
    // Extra model with a navigation; names differ from the shared harness model.
    private const string RelationalModel = """
        public class PostEntity
        {
            public int Id { get; set; }
            public int BlogId { get; set; }
        }

        public class BlogWithPosts
        {
            public int Id { get; set; }
            public string Name { get; set; } = string.Empty;
            public List<PostEntity> Posts { get; set; } = new();
        }

        public class RelationalContext : DbContext
        {
            public DbSet<BlogWithPosts> Blogs => Set<BlogWithPosts>();
            public DbSet<PostEntity> Posts => Set<PostEntity>();
        }

        """;

    [Fact]
    public async Task ToList_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var list = db.Blogs.{|EFL1003:ToList|}();
                }
            }
            """);
    }

    [Fact]
    public async Task First_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var b = db.Blogs.{|EFL1003:First|}();
                }
            }
            """);
    }

    // Corrected: Count() materializes a scalar, never an entity. AsNoTracking() cannot be
    // applied to the resulting int, so this case must stay silent (review defect 1).
    [Fact]
    public async Task Count_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var c = db.Blogs.Count();
                }
            }
            """);
    }

    // Corrected: projecting to string produces IQueryable<string>, not an entity query.
    // Adding AsNoTracking() there produces CS0452 (review defect 1).
    [Fact]
    public async Task SelectThenToList_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var names = db.Blogs.Select(x => x.Name).ToList();
                }
            }
            """);
    }

    [Fact]
    public async Task WhereThenFirstOrDefault_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var b = db.Blogs.Where(x => x.Id > 0).{|EFL1003:FirstOrDefault|}();
                }
            }
            """);
    }

    [Fact]
    public async Task ToArray_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var arr = db.Blogs.{|EFL1003:ToArray|}();
                }
            }
            """);
    }

    [Fact]
    public async Task AsNoTracking_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var list = db.Blogs.AsNoTracking().ToList();
                }
            }
            """);
    }

    [Fact]
    public async Task AsTracking_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var list = db.Blogs.AsTracking().ToList();
                }
            }
            """);
    }

    [Fact]
    public async Task SaveChangesAfterQuery_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var list = db.Blogs.ToList();
                    db.SaveChanges();
                }
            }
            """);
    }

    [Fact]
    public async Task AddAfterQuery_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var list = db.Blogs.ToList();
                    db.Blogs.Add(new Blog());
                }
            }
            """);
    }

    [Fact]
    public async Task EntityPropertyAssignedAfterQuery_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var b = db.Blogs.First();
                    b.Name = "x";
                }
            }
            """);
    }

    [Fact]
    public async Task LinqToObjectsQuery_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M()
                {
                    var list = new List<Blog>().ToList();
                }
            }
            """);
    }

    [Fact]
    public async Task QueryableReturnedWithoutMaterializing_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public IQueryable<Blog> M(BlogContext db)
                {
                    return db.Blogs.Where(x => x.Id > 0);
                }
            }
            """);
    }

    // Entity-valued identity projection: materialized element is the mapped entity Blog.
    [Fact]
    public async Task EntityIdentitySelectThenToList_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blogs = db.Blogs.Select(x => x).{|EFL1003:ToList|}();
                }
            }
            """);
    }

    // Navigation projection still produces a mapped entity (Post), so the rule applies.
    [Fact]
    public async Task NavigationSelectManyThenToList_Reports()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<MissingAsNoTrackingAnalyzer>(RelationalModel + """
            public class Sample
            {
                public void M(RelationalContext db)
                {
                    var posts = db.Blogs.SelectMany(b => b.Posts).{|EFL1003:ToList|}();
                }
            }
            """);
    }

    // Hand-derived: b.Posts.Count() projects an int, so ToList() materializes IQueryable<int>.
    [Fact]
    public async Task ScalarCountSubqueryProjection_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<MissingAsNoTrackingAnalyzer>(RelationalModel + """
            public class Sample
            {
                public void M(RelationalContext db)
                {
                    var counts = db.Blogs.Select(b => b.Posts.Count()).ToList();
                }
            }
            """);
    }

    // Hand-derived: an anonymous type is not a mapped entity.
    [Fact]
    public async Task AnonymousTypeProjection_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var rows = db.Blogs.Select(b => new { b.Id, b.Name }).ToList();
                }
            }
            """);
    }

    // Hand-derived: Any() returns bool; there is no entity to stop tracking.
    [Fact]
    public async Task Any_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var any = db.Blogs.Any();
                }
            }
            """);
    }

    // Hand-derived: a materializer inside an expression lambda is a subquery, never a
    // standalone read-only query whose result the enclosing method can inspect.
    [Fact]
    public async Task MaterializerInsideExpressionLambda_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M()
                {
                    System.Func<BlogContext, List<Blog>> load = db => db.Blogs.ToList();
                }
            }
            """);
    }

    // P1-2: a materialized entity that is returned escapes the method. A caller may
    // modify it and call SaveChanges, so AsNoTracking() would silently drop the update.
    [Fact]
    public async Task ReturnedEntity_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public Blog? M(BlogContext db, int id)
                {
                    var blog = db.Blogs.FirstOrDefault(b => b.Id == id);
                    return blog;
                }
            }
            """);
    }

    // P1-2: expression-bodied methods return the materialized entity directly.
    [Fact]
    public async Task ExpressionBodiedReturn_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public Blog? M(BlogContext db, int id) =>
                    db.Blogs.FirstOrDefault(b => b.Id == id);
            }
            """);
    }

    // P1-2: assigning the materialized entity to a field lets it escape the method.
    [Fact]
    public async Task AssignedToField_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                private Blog? _cache;

                public void M(BlogContext db)
                {
                    _cache = db.Blogs.First();
                }
            }
            """);
    }

    // P1-2: an iterator hands each materialized entity to its caller.
    [Fact]
    public async Task YieldedEntity_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public System.Collections.Generic.IEnumerable<Blog> M(BlogContext db)
                {
                    yield return db.Blogs.First();
                }
            }
            """);
    }

    // P1-2: passing the materialized entities to a user method lets that method keep
    // and modify them; the query result therefore escapes.
    [Fact]
    public async Task PassedToUserMethod_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    Consume(db.Blogs.ToList());
                }

                private static void Consume(System.Collections.Generic.List<Blog> blogs)
                {
                }
            }
            """);
    }

    // P1-2: a local collection that is only iterated and read does not escape, so the
    // rule keeps reporting. This guards the escape logic against over-suppression.
    [Fact]
    public async Task LocalReadOnlyLoop_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blogs = db.Blogs.{|EFL1003:ToList|}();
                    foreach (var blog in blogs)
                    {
                        System.Console.WriteLine(blog.Name);
                    }
                }
            }
            """);
    }

    // P1-2: an identity projection still materializes tracked entities. When the local
    // is only read it is reported (the escape tests cover the returned variants).
    [Fact]
    public async Task EntityIdentityProjectionLocal_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blogs = db.Blogs.Select(b => b).{|EFL1003:ToList|}();
                    foreach (var blog in blogs)
                    {
                        System.Console.WriteLine(blog.Name);
                    }
                }
            }
            """);
    }

    // P1-2: awaiting the materialization must not hide the escape through the local.
    [Fact]
    public async Task AwaitedLocalReturned_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public async Task<List<Blog>> M(BlogContext db)
                {
                    var blogs = await db.Blogs.ToListAsync();
                    return blogs;
                }
            }
            """);
    }

    // P1-2: an awaited query whose entities are only read still reports.
    [Fact]
    public async Task AwaitedLocalReadOnly_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public async Task<int> M(BlogContext db)
                {
                    var blogs = await db.Blogs.{|EFL1003:ToListAsync|}();
                    var total = 0;
                    foreach (var blog in blogs)
                    {
                        total += blog.Name.Length;
                    }

                    return total;
                }
            }
            """);
    }

    // P1-2: an out parameter hands the entity to the caller.
    [Fact]
    public async Task AssignedToOutParameter_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public bool M(BlogContext db, out Blog? blog)
                {
                    blog = db.Blogs.FirstOrDefault(b => b.Id == 1);
                    return blog is not null;
                }
            }
            """);
    }

    // P1-2: a tuple (or any shape the analysis does not model) is treated as an escape.
    [Fact]
    public async Task TupleReturned_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public (Blog? Blog, int Count) M(BlogContext db)
                {
                    var blog = db.Blogs.FirstOrDefault();
                    return (blog, 1);
                }
            }
            """);
    }

    // P1-2: returning an element of the materialized list returns a tracked entity.
    [Fact]
    public async Task IndexerElementReturned_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public Blog M(BlogContext db)
                {
                    var blogs = db.Blogs.ToList();
                    return blogs[0];
                }
            }
            """);
    }

    // P1-2: writing through an element is a modification the caller may save.
    [Fact]
    public async Task IndexerElementMutated_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blogs = db.Blogs.ToList();
                    blogs[0].Name = "renamed";
                }
            }
            """);
    }

    // P1-2: a loop variable stored into a field escapes.
    [Fact]
    public async Task LoopVariableStoredInField_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                private readonly List<Blog> _seen = new();

                public void M(BlogContext db)
                {
                    foreach (var blog in db.Blogs.ToList())
                    {
                        _seen.Add(blog);
                    }
                }
            }
            """);
    }

    // P1-2: a lambda that captures the entity and is returned lets it escape.
    [Fact]
    public async Task CapturedByReturnedLambda_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public Func<Blog> M(BlogContext db)
                {
                    var blog = db.Blogs.First(b => b.Id == 1);
                    return () => blog;
                }
            }
            """);
    }

    // P1-2: a method of the entity itself may change its state.
    [Fact]
    public async Task EntityInstanceMethodCalled_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Article
            {
                public int Id { get; set; }
                public int Views { get; set; }
                public void Touch() => Views++;
            }

            public class ArticleContext : DbContext
            {
                public DbSet<Article> Articles => Set<Article>();
            }

            public class Sample
            {
                public void M(ArticleContext db)
                {
                    var article = db.Articles.First(a => a.Id == 1);
                    article.Touch();
                }
            }
            """);
    }

    // P1-2: LINQ-to-Objects over the materialized list only reads the entities; the
    // derived string list cannot carry an entity, so the query is still reported.
    [Fact]
    public async Task LinqToObjectsOverReadOnlyLocal_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public int M(BlogContext db)
                {
                    var blogs = db.Blogs.{|EFL1003:ToList|}();
                    var names = blogs.Where(b => b.Id > 0).Select(b => b.Name).ToList();
                    return names.Count;
                }
            }
            """);
    }

    // P1-2: LINQ-to-Objects that returns the entities themselves escapes.
    [Fact]
    public async Task LinqToObjectsReturnsEntities_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public List<Blog> M(BlogContext db)
                {
                    var blogs = db.Blogs.ToList();
                    return blogs.Where(b => b.Id > 0).ToList();
                }
            }
            """);
    }

    // P1-2: null-conditional reads are read-only.
    [Fact]
    public async Task ConditionalAccessRead_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public int M(BlogContext db)
                {
                    var blog = db.Blogs.{|EFL1003:FirstOrDefault|}(b => b.Id == 1);
                    return blog?.Name.Length ?? 0;
                }
            }
            """);
    }

    // P1-2 decision: a projection to a non-entity type is never tracked by EF Core
    // ("If the result set doesn't contain any entity types, then no tracking is done",
    // learn.microsoft.com/ef/core/querying/tracking), so AsNoTracking would change
    // nothing. Such projections are not reported whether or not they are returned.
    [Fact]
    public async Task ProjectionReturned_NoDiagnostic()
    {
        await VerifyAsync("""
            public record BlogDto(string Name);

            public class Sample
            {
                public List<BlogDto> M(BlogContext db)
                {
                    return db.Blogs.Select(b => new BlogDto(b.Name)).ToList();
                }
            }
            """);
    }

    private static Task VerifyAsync(string code) =>
        EfLintTestResources.VerifyAnalyzerAsync<MissingAsNoTrackingAnalyzer>(code);
}
