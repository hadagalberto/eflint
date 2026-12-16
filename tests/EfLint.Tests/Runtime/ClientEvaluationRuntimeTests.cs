using System;
using System.Collections.Generic;
using System.Linq;
using EfLint.Tests.TestInfrastructure;
using Xunit;

namespace EfLint.Tests.Runtime;

/// <summary>
/// P2-8 oracle: runs the shapes EFL2003 now leaves alone against EF Core 8 + SQLite and
/// checks that they execute and return the rows the seed predicts, and that a call fed by
/// the row (the shape EFL2003 still reports) throws. Seed: see <see cref="SqliteProbe"/>.
/// </summary>
public class ClientEvaluationRuntimeTests
{
    private const string Helpers = """
        public static class Helpers
        {
            public static string Normalize(string value) => value.Trim().ToLowerInvariant();
            public static int Threshold() => 2;
            public static bool IsHot(Post post) => post.Views > 5;
        }

        public class Normalizer
        {
            public string Normalize(string value) => value.Trim();
        }

        """;

    [Theory]
    // Title = 'hello world' -> post 1 only.
    [InlineData("db.Posts.Where(p => p.Title == Helpers.Normalize(input))", new[] { 1 })]
    // Id > 2 -> post 3 only.
    [InlineData("db.Posts.Where(p => p.Id > Helpers.Threshold())", new[] { 3 })]
    // Constant argument: Title = 'other' -> post 2 only.
    [InlineData("db.Posts.Where(p => p.Title == Helpers.Normalize(\"  OTHER \"))", new[] { 2 })]
    // Instance method on a captured object: Title = 'hello world' -> post 1.
    [InlineData("db.Posts.Where(p => p.Title == normalizer.Normalize(\" hello world \"))", new[] { 1 })]
    // SQLite translates abs and trim. The seed has positive views and only post 2 is "other".
    [InlineData("db.Posts.Where(p => Math.Abs(p.Views) > 0 && p.Title.Trim() == \"other\")", new[] { 2 })]
    public void NoRowDependency_QueryRunsAndFilters(string query, int[] expected)
    {
        var probe = Helpers + """
            public static class Probe
            {
                public static object? Run(SqliteConnection connection)
                {
                    var input = "  Hello World ";
                    var normalizer = new Normalizer();
                    using var db = PostContext.Open(connection);
                    return QUERY.Select(p => p.Id).OrderBy(id => id).ToList();
                }
            }
            """.Replace("QUERY", query);

        var ids = Assert.IsType<List<int>>(SqliteProbe.Run(probe));
        Assert.Equal(expected, ids);
    }

    [Fact]
    public void NoRowDependency_TranslatedAsParameter()
    {
        var probe = Helpers + """
            public static class Probe
            {
                public static object? Run(SqliteConnection connection)
                {
                    var input = "  Hello World ";
                    using var db = PostContext.Open(connection);
                    return db.Posts.Where(p => p.Title == Helpers.Normalize(input)).ToQueryString();
                }
            }
            """;

        var sql = Assert.IsType<string>(SqliteProbe.Run(probe));
        // The call ran on the client: its result is a parameter value in the SQL text,
        // and the WHERE clause compares the column with that parameter.
        Assert.Contains("'hello world'", sql);
        Assert.Contains("WHERE \"p\".\"Title\" = @__", sql);
    }

    [Theory]
    [InlineData("db.Posts.Where(p => Helpers.IsHot(p))")]
    [InlineData("db.Posts.Where(p => Helpers.Normalize(p.Title) == \"other\")")]
    [InlineData("db.Posts.Where(p => p.Title.Normalize() == \"other\")")]
    public void RowDependency_Throws(string query)
    {
        var probe = Helpers + """
            public static class Probe
            {
                public static object? Run(SqliteConnection connection)
                {
                    using var db = PostContext.Open(connection);
                    return QUERY.ToList();
                }
            }
            """.Replace("QUERY", query);

        var exception = Assert.Throws<InvalidOperationException>(() => SqliteProbe.Run(probe));
        Assert.Contains("could not be translated", exception.Message);
    }
}
