using System;
using EfLint.Tests.TestInfrastructure;
using Xunit;

namespace EfLint.Tests.Runtime;

/// <summary>
/// P2-7 oracle: the behaviour EFL1005 relies on, observed on EF Core 8 + SQLite rather
/// than assumed. A filtered First by key returns the one matching row; Last without
/// OrderBy throws whether or not it is filtered, which is why EFL1005 keeps reporting it.
/// </summary>
public class FirstLastRuntimeTests
{
    [Fact]
    public void FirstWithKeyPredicate_ReturnsTheMatchingRow()
    {
        var title = SqliteProbe.Run("""
            public static class Probe
            {
                public static object? Run(SqliteConnection connection)
                {
                    using var db = PostContext.Open(connection);
                    return db.Posts.First(p => p.Id == 2).Title;
                }
            }
            """);

        Assert.Equal("other", title);
    }

    [Theory]
    [InlineData("db.Posts.LastOrDefault()")]
    [InlineData("db.Posts.Last(p => p.Views > 0)")]
    [InlineData("db.Posts.Where(p => p.Id == 2).LastOrDefault()")]
    public void LastWithoutOrderBy_Throws(string query)
    {
        var probe = """
            public static class Probe
            {
                public static object? Run(SqliteConnection connection)
                {
                    using var db = PostContext.Open(connection);
                    return QUERY;
                }
            }
            """.Replace("QUERY", query);

        var exception = Assert.Throws<InvalidOperationException>(() => SqliteProbe.Run(probe));
        Assert.Contains("Last", exception.Message);
    }

    [Fact]
    public void LastWithOrderBy_Works()
    {
        var title = SqliteProbe.Run("""
            public static class Probe
            {
                public static object? Run(SqliteConnection connection)
                {
                    using var db = PostContext.Open(connection);
                    return db.Posts.OrderBy(p => p.Id).Last().Title;
                }
            }
            """);

        Assert.Equal("it's", title);
    }
}
