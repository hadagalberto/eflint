using System.Threading.Tasks;
using EfLint.Analyzers;
using EfLint.CodeFixes.Correctness;
using EfLint.CodeFixes.Performance;
using EfLint.Tests.TestInfrastructure;
using Xunit;

namespace EfLint.Tests.CompiledFixes;

/// <summary>
/// P1-3: code fixes that introduce an EF Core extension method must import
/// <c>Microsoft.EntityFrameworkCore</c> when the fixed file does not, otherwise the fixed
/// code fails with CS1061. The model lives in its own document (with the EF using) and the
/// code under test in a document that only imports System namespaces, like a repository
/// class compiled with implicit usings. Every fixed document is compiled against the EF
/// Core 8 reference assemblies (the compiler is the oracle) and must contain exactly one
/// EF Core using directive.
/// </summary>
public class EntityFrameworkCoreUsingTests
{
    private const string Model = """
        using System.Collections.Generic;
        using Microsoft.EntityFrameworkCore;

        namespace Probe;

        public class Post
        {
            public int Id { get; set; }
            public int Views { get; set; }
            public int BlogId { get; set; }
        }

        public class Tag
        {
            public int Id { get; set; }
        }

        public class Blog
        {
            public int Id { get; set; }
            public List<Post> Posts { get; set; } = new();
            public List<Tag> Tags { get; set; } = new();
        }

        public class BlogContext : DbContext
        {
            public DbSet<Post> Posts => Set<Post>();
            public DbSet<Blog> Blogs => Set<Blog>();
        }
        """;

    /// <summary>The global usings that the SDK generates for ImplicitUsings=enable, plus the model.</summary>
    private const string ImplicitUsingsModel = """
        global using System;
        global using System.Collections.Generic;
        global using System.Linq;
        global using System.Threading;
        global using System.Threading.Tasks;

        """ + Model;

    [Fact]
    public Task EFL2001_AddsEntityFrameworkCoreUsing() =>
        EfLintTestResources.RunCodeFixWithoutModelUsingAsync<SyncOverAsyncAnalyzer, SyncOverAsyncCodeFixProvider>(
            Model,
            """
            using System.Linq;
            using System.Threading.Tasks;

            namespace Probe;

            public class Repo
            {
                private readonly BlogContext _db;
                public Repo(BlogContext db) { _db = db; }

                public async Task<int> SyncCountInAsync()
                {
                    await Task.Yield();
                    return _db.Posts.{|EFL2001:Count|}(p => p.Views > 1);
                }
            }
            """,
            """
            using System.Linq;
            using System.Threading.Tasks;
            using Microsoft.EntityFrameworkCore;

            namespace Probe;

            public class Repo
            {
                private readonly BlogContext _db;
                public Repo(BlogContext db) { _db = db; }

                public async Task<int> SyncCountInAsync()
                {
                    await Task.Yield();
                    return await _db.Posts.CountAsync(p => p.Views > 1);
                }
            }
            """);

    // SaveChangesAsync is an instance method of DbContext: it binds without the import,
    // so the fix must not add an unused using.
    [Fact]
    public Task EFL2001_InstanceMethod_NoUsingAdded() =>
        EfLintTestResources.RunCodeFixWithoutModelUsingAsync<SyncOverAsyncAnalyzer, SyncOverAsyncCodeFixProvider>(
            Model,
            """
            using System.Threading.Tasks;

            namespace Probe;

            public class Repo
            {
                public async Task Save(BlogContext db)
                {
                    await Task.Yield();
                    db.{|EFL2001:SaveChanges|}();
                }
            }
            """,
            """
            using System.Threading.Tasks;

            namespace Probe;

            public class Repo
            {
                public async Task Save(BlogContext db)
                {
                    await Task.Yield();
                    await db.SaveChangesAsync();
                }
            }
            """);

    // Fix All goes through the batch fixer, which merges the edits of every fix computed
    // on the original document. Each fix inserts the same using; the result must contain
    // it once.
    [Fact]
    public Task EFL2001_FixAll_AddsEntityFrameworkCoreUsingOnce() =>
        EfLintTestResources.RunCodeFixWithoutModelUsingAsync<SyncOverAsyncAnalyzer, SyncOverAsyncCodeFixProvider>(
            Model,
            """
            using System.Linq;
            using System.Threading.Tasks;

            namespace Probe;

            public class Repo
            {
                public async Task<int> M(BlogContext db)
                {
                    await Task.Yield();
                    var count = db.Posts.{|EFL2001:Count|}();
                    var any = db.Posts.{|EFL2001:Any|}();
                    var first = db.Posts.{|EFL2001:First|}(p => p.Id == 1);
                    return count + (any ? 1 : 0) + first.Views;
                }
            }
            """,
            """
            using System.Linq;
            using System.Threading.Tasks;
            using Microsoft.EntityFrameworkCore;

            namespace Probe;

            public class Repo
            {
                public async Task<int> M(BlogContext db)
                {
                    await Task.Yield();
                    var count = await db.Posts.CountAsync();
                    var any = await db.Posts.AnyAsync();
                    var first = await db.Posts.FirstAsync(p => p.Id == 1);
                    return count + (any ? 1 : 0) + first.Views;
                }
            }
            """,
            fixAll: true);

    [Fact]
    public Task EFL1003_AddsEntityFrameworkCoreUsing() =>
        EfLintTestResources.RunCodeFixWithoutModelUsingAsync<MissingAsNoTrackingAnalyzer, MissingAsNoTrackingCodeFixProvider>(
            Model,
            """
            using System.Linq;

            namespace Probe;

            public class Repo
            {
                public int TotalViews(BlogContext db)
                {
                    var posts = db.Posts.Where(p => p.Views > 1).{|EFL1003:ToList|}();
                    return posts.Sum(p => p.Views);
                }
            }
            """,
            """
            using System.Linq;
            using Microsoft.EntityFrameworkCore;

            namespace Probe;

            public class Repo
            {
                public int TotalViews(BlogContext db)
                {
                    var posts = db.Posts.Where(p => p.Views > 1).AsNoTracking().ToList();
                    return posts.Sum(p => p.Views);
                }
            }
            """);

    // The implicit-usings shape: System.Linq comes from a generated global using and the
    // file has no using directive at all. The import goes above the first member, after
    // the file header, separated by a blank line.
    [Fact]
    public Task EFL1003_FileWithoutUsings_AddsEntityFrameworkCoreUsing() =>
        EfLintTestResources.RunCodeFixWithoutModelUsingAsync<MissingAsNoTrackingAnalyzer, MissingAsNoTrackingCodeFixProvider>(
            ImplicitUsingsModel,
            """
            // Repository header comment.
            namespace Probe;

            public class Repo
            {
                public int FirstViews(BlogContext db)
                {
                    var post = db.Posts.{|EFL1003:First|}();
                    return post.Views;
                }
            }
            """,
            """
            // Repository header comment.
            using Microsoft.EntityFrameworkCore;

            namespace Probe;

            public class Repo
            {
                public int FirstViews(BlogContext db)
                {
                    var post = db.Posts.AsNoTracking().First();
                    return post.Views;
                }
            }
            """);

    [Fact]
    public Task EFL1003_FixAll_AddsEntityFrameworkCoreUsingOnce() =>
        EfLintTestResources.RunCodeFixWithoutModelUsingAsync<MissingAsNoTrackingAnalyzer, MissingAsNoTrackingCodeFixProvider>(
            Model,
            """
            using System.Linq;

            namespace Probe;

            public class Repo
            {
                public int M(BlogContext db)
                {
                    var posts = db.Posts.Where(p => p.Views > 1).{|EFL1003:ToList|}();
                    var blog = db.Blogs.{|EFL1003:First|}(b => b.Id == 1);
                    return posts.Count + blog.Id;
                }
            }
            """,
            """
            using System.Linq;
            using Microsoft.EntityFrameworkCore;

            namespace Probe;

            public class Repo
            {
                public int M(BlogContext db)
                {
                    var posts = db.Posts.Where(p => p.Views > 1).AsNoTracking().ToList();
                    var blog = db.Blogs.AsNoTracking().First(b => b.Id == 1);
                    return posts.Count + blog.Id;
                }
            }
            """,
            fixAll: true);

    // Include binds through a static import of EntityFrameworkQueryableExtensions, but
    // AsSplitQuery is declared in RelationalQueryableExtensions, which that import does
    // not bring into scope.
    [Fact]
    public Task EFL1010_AddsEntityFrameworkCoreUsing() =>
        EfLintTestResources.RunCodeFixWithoutModelUsingAsync<MultipleIncludesSplitQueryAnalyzer, MultipleIncludesSplitQueryCodeFixProvider>(
            Model,
            """
            using System.Collections.Generic;
            using System.Linq;
            using static Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions;

            namespace Probe;

            public class Repo
            {
                public List<Blog> M(BlogContext db) =>
                    db.Blogs.Include(b => b.Posts).{|EFL1010:Include|}(b => b.Tags).ToList();
            }
            """,
            """
            using System.Collections.Generic;
            using System.Linq;
            using static Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions;
            using Microsoft.EntityFrameworkCore;

            namespace Probe;

            public class Repo
            {
                public List<Blog> M(BlogContext db) =>
                    db.Blogs.Include(b => b.Posts).Include(b => b.Tags).AsSplitQuery().ToList();
            }
            """);

    // EFL1002 async: CountAsync and AnyAsync are both declared in
    // EntityFrameworkQueryableExtensions, so any file where CountAsync binds (a namespace
    // import, a global using or this static import) also binds AnyAsync. The fix must keep
    // the file compiling without adding an import it does not need.
    [Fact]
    public Task EFL1002_Async_StaticImport_NoUsingNeeded() =>
        EfLintTestResources.RunCodeFixWithoutModelUsingAsync<CountComparisonAnalyzer, CountComparisonCodeFixProvider>(
            Model,
            """
            using System.Threading.Tasks;
            using static Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions;

            namespace Probe;

            public class Repo
            {
                public async Task<bool> HasPosts(BlogContext db) =>
                    await db.Posts.{|EFL1002:CountAsync|}() > 0;
            }
            """,
            """
            using System.Threading.Tasks;
            using static Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions;

            namespace Probe;

            public class Repo
            {
                public async Task<bool> HasPosts(BlogContext db) =>
                    await db.Posts.AnyAsync();
            }
            """);
}
