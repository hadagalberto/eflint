using System.Threading.Tasks;
using EfLint.Analyzers;
using EfLint.Tests.TestInfrastructure;
using Xunit;

namespace EfLint.Tests.Performance;

public class NPlusOneAnalyzerTests
{
    private const string Model = """
        public class Post
        {
            public int Id { get; set; }
            public int BlogId { get; set; }
        }

        public class BlogWithPosts
        {
            public int Id { get; set; }
            public string Name { get; set; } = string.Empty;
            public List<Post> Posts { get; set; } = new();
        }

        public class BloggingContext : DbContext
        {
            public DbSet<BlogWithPosts> Blogs => Set<BlogWithPosts>();
            public DbSet<Post> Posts => Set<Post>();
        }

        """;

    // P2-9: this test used to expect EFL1004 on the navigation. The model has no lazy
    // loading (no Microsoft.EntityFrameworkCore.Proxies reference, no ILazyLoader), so
    // the navigation access runs no query; it is just empty. The lazy-loading variants
    // below (WithProxiesReference / WithLazyLoader) keep the diagnostic.
    [Fact]
    public async Task NavigationAccessInLoop_NoLazyLoading_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BloggingContext db)
                {
                    foreach (var b in db.Blogs.ToList())
                    {
                        var posts = b.Posts;
                    }
                }
            }
            """);
    }

    [Fact]
    public async Task PerItemCountQueryInLoop_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BloggingContext db)
                {
                    foreach (var b in db.Blogs.ToList())
                    {
                        var c = db.Posts.{|EFL1004:Count|}(p => p.BlogId == b.Id);
                    }
                }
            }
            """);
    }

    // P2-9: this test used to expect EFL1004 on the navigation. The model has no lazy
    // loading (no Microsoft.EntityFrameworkCore.Proxies reference, no ILazyLoader), so
    // the navigation access runs no query; it is just empty. The lazy-loading variants
    // below (WithProxiesReference / WithLazyLoader) keep the diagnostic.
    [Fact]
    public async Task NavigationUsedAsInnerLoopCollection_NoLazyLoading_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BloggingContext db)
                {
                    foreach (var b in db.Blogs.ToList())
                    {
                        foreach (var p in b.Posts)
                        {
                        }
                    }
                }
            }
            """);
    }

    // P2-9: this test used to expect EFL1004 on the navigation. The model has no lazy
    // loading (no Microsoft.EntityFrameworkCore.Proxies reference, no ILazyLoader), so
    // the navigation access runs no query; it is just empty. The lazy-loading variants
    // below (WithProxiesReference / WithLazyLoader) keep the diagnostic.
    [Fact]
    public async Task NavigationAccessAfterFilteredQuery_NoLazyLoading_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BloggingContext db)
                {
                    foreach (var b in db.Blogs.Where(x => x.Id > 0).ToList())
                    {
                        var p = b.Posts;
                    }
                }
            }
            """);
    }

    // P2-9: this test used to expect EFL1004 on the navigation. The model has no lazy
    // loading (no Microsoft.EntityFrameworkCore.Proxies reference, no ILazyLoader), so
    // the navigation access runs no query; it is just empty. The lazy-loading variants
    // below (WithProxiesReference / WithLazyLoader) keep the diagnostic.
    [Fact]
    public async Task NavigationAccessWithLinqOperator_NoLazyLoading_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BloggingContext db)
                {
                    foreach (var b in db.Blogs.ToList())
                    {
                        var first = b.Posts.FirstOrDefault();
                    }
                }
            }
            """);
    }

    [Fact]
    public async Task PerItemWhereQueryInLoop_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BloggingContext db)
                {
                    foreach (var b in db.Blogs.ToList())
                    {
                        var c = db.Posts.{|EFL1004:Where|}(p => p.BlogId == b.Id).Count();
                    }
                }
            }
            """);
    }

    [Fact]
    public async Task IncludedNavigationLambda_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BloggingContext db)
                {
                    foreach (var b in db.Blogs.Include(x => x.Posts).ToList())
                    {
                        var posts = b.Posts;
                    }
                }
            }
            """);
    }

    [Fact]
    public async Task InMemoryCollection_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M()
                {
                    foreach (var b in new List<BlogWithPosts>())
                    {
                        var posts = b.Posts;
                    }
                }
            }
            """);
    }

    [Fact]
    public async Task ScalarPropertyAccess_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BloggingContext db)
                {
                    foreach (var b in db.Blogs.ToList())
                    {
                        var id = b.Id;
                    }
                }
            }
            """);
    }

    [Fact]
    public async Task EmptyLoop_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BloggingContext db)
                {
                    foreach (var b in db.Blogs.ToList())
                    {
                    }
                }
            }
            """);
    }

    [Fact]
    public async Task SelectProjectionOutsideLoop_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BloggingContext db)
                {
                    var all = db.Blogs.ToList().Select(b => b.Posts).ToList();
                }
            }
            """);
    }

    [Fact]
    public async Task ScalarNavigationIdAccess_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BloggingContext db)
                {
                    foreach (var p in db.Posts.ToList())
                    {
                        var id = p.BlogId;
                    }
                }
            }
            """);
    }

    [Fact]
    public async Task IncludedNavigationStringPath_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BloggingContext db)
                {
                    foreach (var b in db.Blogs.Include("Posts").ToList())
                    {
                        var posts = b.Posts;
                    }
                }
            }
            """);
    }

    [Fact]
    public async Task LoopOverMaterializedLocal_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public int M(BloggingContext db)
                {
                    var total = 0;
                    var blogs = db.Blogs.ToList();
                    foreach (var b in blogs)
                    {
                        total += db.Posts.{|EFL1004:Count|}(p => p.BlogId == b.Id);
                    }

                    return total;
                }
            }
            """);
    }

    [Fact]
    public async Task LoopOverAwaitedToListAsyncLocal_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public async Task<int> M(BloggingContext db, CancellationToken ct)
                {
                    var total = 0;
                    var blogs = await db.Blogs.Where(x => x.Id > 0).ToListAsync(ct);
                    foreach (var b in blogs)
                    {
                        total += await db.Posts.{|EFL1004:CountAsync|}(p => p.BlogId == b.Id, ct);
                    }

                    return total;
                }
            }
            """);
    }

    [Fact]
    public async Task ForLoopIndexingLocal_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public int M(BloggingContext db)
                {
                    var total = 0;
                    var blogs = db.Blogs.ToList();
                    for (var i = 0; i < blogs.Count; i++)
                    {
                        var b = blogs[i];
                        total += db.Posts.{|EFL1004:Count|}(p => p.BlogId == b.Id);
                    }

                    return total;
                }
            }
            """);
    }

    [Fact]
    public async Task ForLoopIndexingArrayDirectly_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public int M(BloggingContext db)
                {
                    var total = 0;
                    var blogs = db.Blogs.ToArray();
                    for (var i = 0; i < blogs.Length; i++)
                    {
                        total += db.Posts.{|EFL1004:Count|}(p => p.BlogId == blogs[i].Id);
                    }

                    return total;
                }
            }
            """);
    }

    [Fact]
    public async Task LoopOverLocalReassignedToInMemoryList_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public int M(BloggingContext db, List<BlogWithPosts> cached)
                {
                    var total = 0;
                    var blogs = db.Blogs.ToList();
                    blogs = cached;
                    foreach (var b in blogs)
                    {
                        total += db.Posts.Count(p => p.BlogId == b.Id);
                    }

                    return total;
                }
            }
            """);
    }

    [Fact]
    public async Task LoopOverLocalWithoutItemDependentQuery_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public int M(BloggingContext db)
                {
                    var total = 0;
                    var blogs = db.Blogs.ToList();
                    foreach (var b in blogs)
                    {
                        total += b.Name.Length;
                    }

                    for (var i = 0; i < blogs.Count; i++)
                    {
                        total += db.Posts.Count();
                    }

                    return total;
                }
            }
            """);
    }

    [Fact]
    public async Task NavigationAccess_NoLazyLoading_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public int M(BloggingContext db)
                {
                    var total = 0;
                    var blogs = db.Blogs.ToList();
                    foreach (var b in blogs)
                    {
                        total += b.Posts.Count;
                    }

                    return total;
                }
            }
            """);
    }

    [Fact]
    public async Task NavigationAccess_WithProxiesReference_Reports()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<NPlusOneAnalyzer>(ProxyModel + """
            public class Sample
            {
                public int M(LazyContext db)
                {
                    var total = 0;
                    foreach (var b in db.Blogs.ToList())
                    {
                        total += b.{|EFL1004:Posts|}.Count;
                    }

                    return total;
                }
            }
            """, EfLintTestResources.EfCoreWithProxies);
    }

    // Proxies only override virtual navigations: a non-virtual one never lazy-loads.
    [Fact]
    public async Task NonVirtualNavigation_WithProxiesReference_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<NPlusOneAnalyzer>(ProxyModel + """
            public class Sample
            {
                public int M(LazyContext db)
                {
                    var total = 0;
                    foreach (var b in db.Blogs.ToList())
                    {
                        total += b.Tags.Count;
                    }

                    return total;
                }
            }
            """, EfLintTestResources.EfCoreWithProxies);
    }

    [Fact]
    public async Task IncludedNavigation_WithProxiesReference_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<NPlusOneAnalyzer>(ProxyModel + """
            public class Sample
            {
                public int M(LazyContext db)
                {
                    var total = 0;
                    foreach (var b in db.Blogs.Include(x => x.Posts).ToList())
                    {
                        total += b.Posts.Count;
                    }

                    return total;
                }
            }
            """, EfLintTestResources.EfCoreWithProxies);
    }

    [Fact]
    public async Task NavigationAccess_WithLazyLoaderConstructor_Reports()
    {
        await VerifyAsync("""
            public class LazyBlog
            {
                private readonly Microsoft.EntityFrameworkCore.Infrastructure.ILazyLoader? _lazyLoader;
                private List<Post>? _posts;

                public LazyBlog() { }

                private LazyBlog(Microsoft.EntityFrameworkCore.Infrastructure.ILazyLoader lazyLoader)
                {
                    _lazyLoader = lazyLoader;
                }

                public int Id { get; set; }

                public List<Post> Posts
                {
                    get
                    {
                        _lazyLoader?.Load(this, nameof(Posts));
                        return _posts ??= new List<Post>();
                    }
                    set => _posts = value;
                }
            }

            public class LazyLoaderContext : DbContext
            {
                public DbSet<LazyBlog> Blogs => Set<LazyBlog>();
            }

            public class Sample
            {
                public int M(LazyLoaderContext db)
                {
                    var total = 0;
                    var blogs = db.Blogs.ToList();
                    for (var i = 0; i < blogs.Count; i++)
                    {
                        total += blogs[i].{|EFL1004:Posts|}.Count;
                    }

                    return total;
                }
            }
            """);
    }

    [Fact]
    public async Task NavigationAccess_WithLazyLoaderDelegate_Reports()
    {
        await VerifyAsync("""
            public class DelegateBlog
            {
                private readonly Action<object, string>? _lazyLoader;

                public DelegateBlog() { }

                private DelegateBlog(Action<object, string> lazyLoader)
                {
                    _lazyLoader = lazyLoader;
                }

                public int Id { get; set; }

                public List<Post> Posts { get; set; } = new();
            }

            public class DelegateContext : DbContext
            {
                public DbSet<DelegateBlog> Blogs => Set<DelegateBlog>();
            }

            public class Sample
            {
                public void M(DelegateContext db)
                {
                    foreach (var b in db.Blogs.ToList())
                    {
                        var posts = b.{|EFL1004:Posts|};
                    }
                }
            }
            """);
    }

    private const string ProxyModel = """
        public class LazyPost
        {
            public int Id { get; set; }
            public int LazyBlogId { get; set; }
        }

        public class LazyTag
        {
            public int Id { get; set; }
        }

        public class LazyBlog
        {
            public int Id { get; set; }
            public virtual List<LazyPost> Posts { get; set; } = new();
            public List<LazyTag> Tags { get; set; } = new();
        }

        public class LazyContext : DbContext
        {
            public DbSet<LazyBlog> Blogs => Set<LazyBlog>();

            protected override void OnConfiguring(DbContextOptionsBuilder options) =>
                options.UseLazyLoadingProxies();
        }

        """;

    private static Task VerifyAsync(string code) =>
        EfLintTestResources.VerifyAnalyzerAsync<NPlusOneAnalyzer>(Model + code);
}
