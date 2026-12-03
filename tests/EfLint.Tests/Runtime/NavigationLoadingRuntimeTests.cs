using System.Collections.Generic;
using EfLint.Tests.TestInfrastructure;
using Xunit;

namespace EfLint.Tests.Runtime;

/// <summary>
/// P2-9 oracle: without lazy loading, an unincluded navigation does not run a query per
/// item; it is empty. That is why EFL1004 no longer reports the navigation form unless
/// lazy loading is possible. Seed: blog 1 has posts 1 and 2, blog 2 has post 3 (see
/// <see cref="SqliteProbe"/>).
/// </summary>
public class NavigationLoadingRuntimeTests
{
    [Fact]
    public void UnincludedNavigation_WithoutLazyLoading_IsEmpty()
    {
        var counts = SqliteProbe.Run("""
            public static class Probe
            {
                public static object? Run(SqliteConnection connection)
                {
                    using var db = PostContext.Open(connection);
                    var counts = new List<int>();
                    foreach (var blog in db.Blogs.AsNoTracking().OrderBy(b => b.Id).ToList())
                    {
                        counts.Add(blog.Posts.Count);
                    }

                    return counts;
                }
            }
            """);

        Assert.Equal(new List<int> { 0, 0 }, counts);
    }

    [Fact]
    public void QueryPerItem_ReturnsEachItemsRows()
    {
        var counts = SqliteProbe.Run("""
            public static class Probe
            {
                public static object? Run(SqliteConnection connection)
                {
                    using var db = PostContext.Open(connection);
                    var counts = new List<int>();
                    var blogs = db.Blogs.AsNoTracking().OrderBy(b => b.Id).ToList();
                    foreach (var blog in blogs)
                    {
                        counts.Add(db.Posts.Count(p => p.BlogId == blog.Id));
                    }

                    return counts;
                }
            }
            """);

        Assert.Equal(new List<int> { 2, 1 }, counts);
    }
}
