using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EfLint.Sample;

public sealed class Blog
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public List<Post> Posts { get; set; } = new();

    public List<Tag> Tags { get; set; } = new();

    public Author Owner { get; set; } = new();
}

public sealed class Post
{
    public int Id { get; set; }

    public int BlogId { get; set; }
}

public sealed class Tag
{
    public int Id { get; set; }
}

public sealed class Author
{
    public int Id { get; set; }
}

public sealed class BlogContext : DbContext
{
    public DbSet<Blog> Blogs => Set<Blog>();

    public DbSet<Post> Posts => Set<Post>();
}

/// <summary>
/// Every public method below intentionally violates exactly one EfLint rule. The
/// integration test builds this project and asserts the complete diagnostic set.
/// </summary>
public static class Program
{
    public static void Main()
    {
        Console.WriteLine("EfLint sample: intentionally triggers every rule.");
    }

    // EFL3001 — raw SQL built from an interpolated value.
    public static IQueryable<Blog> UnsafeInterpolation(BlogContext context, string search) =>
        context.Blogs.FromSqlRaw($"SELECT * FROM Blogs WHERE Name = {search}");

    // EFL3001 — raw SQL built by concatenating a non-constant value.
    public static int UnsafeConcatenation(BlogContext context, string table) =>
        context.Database.ExecuteSqlRaw("DELETE FROM " + table);

    // EFL3002 — interpolated SQL flattened into a string local before a raw SQL API.
    public static IQueryable<int> FlattenedInterpolation(BlogContext context, string search)
    {
        string sql = $"SELECT Id FROM Blogs WHERE Name = {search}";
        return context.Database.SqlQueryRaw<int>(sql);
    }

    // EFL2009 — second query on the same context before the first one is awaited.
    public static async Task<int> ConcurrentQueries(BlogContext context)
    {
        var blogs = context.Blogs.AsNoTracking().ToListAsync();
        var count = context.Blogs.CountAsync();
        await Task.WhenAll(blogs, count);
        return blogs.Result.Count + count.Result;
    }

    // EFL2010 — blocking on the task returned by an EF async method.
    public static int BlockingOnEfTask(BlogContext context) =>
        context.Blogs.AsNoTracking().CountAsync().Result;

    // EFL3003 — ExecuteDelete on a whole DbSet: DELETE without WHERE.
    public static int UnfilteredBulkDelete(BlogContext context) =>
        context.Blogs.ExecuteDelete();

    // Not reported: the bulk delete is filtered.
    public static int FilteredBulkDelete(BlogContext context, int id) =>
        context.Blogs.Where(blog => blog.Id == id).ExecuteDelete();

    // EFL1001 — materialized before a later query operator.
    public static List<Blog> EarlyMaterialization(BlogContext context) =>
        context.Blogs.AsNoTracking().ToList().Where(blog => blog.Id > 0).ToList();

    // EFL1002 — Count() compared with zero instead of Any().
    public static bool CountComparison(BlogContext context) =>
        context.Blogs.AsNoTracking().Count() > 0;

    // EFL1003 — read-only query without AsNoTracking(). The entities never leave the
    // method (only their names are read), so tracking them is pure overhead.
    public static int MissingAsNoTracking(BlogContext context)
    {
        var blogs = context.Blogs.ToList();
        var length = 0;
        foreach (var blog in blogs)
        {
            length += blog.Name.Length;
        }

        return length;
    }

    // EFL1004 — one query per item of a materialized result (N+1).
    public static int QueryPerItem(BlogContext context)
    {
        var total = 0;
        var blogs = context.Blogs.AsNoTracking().ToList();
        foreach (var blog in blogs)
        {
            total += context.Posts.Count(post => post.BlogId == blog.Id);
        }

        return total;
    }

    // Not reported: without lazy loading (no Microsoft.EntityFrameworkCore.Proxies, no
    // ILazyLoader) an unincluded navigation runs no query; it is just empty.
    public static int NavigationWithoutLazyLoading(BlogContext context)
    {
        var total = 0;
        foreach (var blog in context.Blogs.AsNoTracking().ToList())
        {
            total += blog.Posts.Count;
        }

        return total;
    }

    // EFL1005 — First() without OrderBy.
    public static Blog FirstWithoutOrderBy(BlogContext context) =>
        context.Blogs.AsNoTracking().First();

    // EFL1005 — the async variants are covered too.
    public static Task<Blog?> FirstAsyncWithoutOrderBy(BlogContext context, CancellationToken cancellationToken) =>
        context.Blogs.AsNoTracking().FirstOrDefaultAsync(cancellationToken);

    // Not reported: a lookup by key is deterministic, like EF Core's own
    // FirstWithoutOrderByAndFilterWarning (opt in with eflint.EFL1005.includeFiltered).
    public static Blog? FindBlog(BlogContext context, int id) =>
        context.Blogs.AsNoTracking().FirstOrDefault(b => b.Id == id);

    // EFL1006 — Skip() without OrderBy.
    public static List<Blog> PaginationWithoutOrderBy(BlogContext context) =>
        context.Blogs.AsNoTracking().Skip(5).ToList();

    // EFL1007 — SaveChanges() inside a loop.
    public static void SaveChangesInLoop(BlogContext context)
    {
        foreach (var blog in context.Blogs.AsNoTracking().ToList())
        {
            context.Posts.Add(new Post { BlogId = 1 });
            context.SaveChanges();
        }
    }

    // EFL1008 — entity loaded only to be deleted.
    public static void LoadToDelete(BlogContext context)
    {
        var blog = context.Blogs.AsNoTracking().OrderBy(b => b.Id).First();
        context.Blogs.Remove(blog);
    }

    // EFL1009 — large in-memory collection used with Contains in a query.
    public static List<Blog> LargeContains(BlogContext context)
    {
        var ids = new[] { 1, 2, 3, 4 };
        return context.Blogs.AsNoTracking().Where(blog => ids.Contains(blog.Id)).ToList();
    }

    // EFL1010 — two collection Includes without AsSplitQuery().
    public static List<Blog> MultipleIncludes(BlogContext context) =>
        context.Blogs
            .AsNoTracking()
            .Include(blog => blog.Posts)
            .Include(blog => blog.Tags)
            .ToList();

    // EFL2001 — synchronous materializer inside an async method.
    public static async Task SyncOverAsync(BlogContext context)
    {
        await Task.CompletedTask;
        _ = context.Blogs.AsNoTracking().ToList();
    }

    // EFL2001 — synchronous DatabaseFacade call inside an async method (P2-11).
    public static async Task SyncDatabaseCall(BlogContext context)
    {
        await Task.CompletedTask;
        context.Database.EnsureCreated();
    }

    // EFL2002 — async EF call ignoring an in-scope CancellationToken.
    public static async Task MissingCancellationToken(BlogContext context, CancellationToken cancellationToken) =>
        await context.Blogs.AsNoTracking().ToListAsync();

    // EFL2003 — user method that cannot be translated inside a query lambda.
    public static List<Blog> ClientEvaluation(BlogContext context) =>
        context.Blogs.AsNoTracking().Where(blog => IsGoodName(blog.Name)).ToList();

    // Not reported: IsGoodName(search) does not use the row, so EF Core evaluates it on the
    // client before translation and sends the result as a SQL parameter.
    public static List<Blog> ClientEvaluatedParameter(BlogContext context, string search) =>
        context.Blogs.AsNoTracking().Where(blog => blog.Id > 0 && IsGoodName(search)).ToList();

    // EFL2004 — one context instance captured by a Parallel.ForEach lambda.
    public static void ContextAcrossThreads(BlogContext context)
    {
        Parallel.ForEach(new[] { 1, 2 }, _ => _ = context.Blogs.AsNoTracking().Count());
    }

    // EFL2005 — DbContext registered with a singleton lifetime.
    public static void SingletonContext(IServiceCollection services) =>
        services.AddSingleton<BlogContext>();

    // EFL2006 — Include discarded by a Select projection.
    public static List<string> IncludeWithProjection(BlogContext context) =>
        context.Blogs.AsNoTracking().Include(blog => blog.Posts).Select(blog => blog.Name).ToList();

    // EFL2007 — non-sargable string comparison inside a query.
    public static List<Blog> StringComparisonInQuery(BlogContext context, string name) =>
        context.Blogs.AsNoTracking().Where(blog => blog.Name.ToLower() == name).ToList();

    // EFL2008 — Update on an entity already tracked by the same context.
    public static void RedundantUpdateAttach(BlogContext context)
    {
        var blog = context.Blogs.AsNoTracking().OrderBy(b => b.Id).First();
        context.Update(blog);
    }

    private static bool IsGoodName(string name) => name.Length > 3;
}
