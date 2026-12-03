using System;
using EfLint.Tests.TestInfrastructure;
using Xunit;

namespace EfLint.Tests.Runtime;

/// <summary>
/// P2-11 oracle for EFL2009, observed on EF Core 8 + SQLite. Microsoft.Data.Sqlite runs
/// "async" commands synchronously, so two queries never overlap on their own; a command
/// interceptor adds the latency a network database (SQL Server, PostgreSQL) has. With it,
/// EF Core's own concurrency detector rejects the shapes EFL2009 reports and accepts the
/// ones it does not report.
/// </summary>
public class ConcurrentContextRuntimeTests
{
    private const string Latency = """
        public sealed class LatencyInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
        {
            public static readonly ManualResetEventSlim Entered = new();

            public override Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> ReaderExecuting(
                System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result)
            {
                Entered.Set();
                Thread.Sleep(300);
                return result;
            }

            public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
                System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
                CancellationToken cancellationToken = default)
            {
                Entered.Set();
                await Task.Delay(100, cancellationToken);
                return result;
            }

            public static PostContext Open(SqliteConnection connection) =>
                new(new DbContextOptionsBuilder<PostContext>()
                    .UseSqlite(connection)
                    .AddInterceptors(new LatencyInterceptor())
                    .Options);
        }

        public static class Probe
        {
            public static object? Run(SqliteConnection connection)
            {
                using var db = LatencyInterceptor.Open(connection);
                return RunAsync(db, connection).GetAwaiter().GetResult();
            }

            private static async Task<object?> RunAsync(PostContext db, SqliteConnection connection)
            {
                BODY
            }
        }
        """;

    // The shapes reported by EFL2009 (see ConcurrentContextUseAnalyzerTests).
    [Theory]
    [InlineData("var t1 = db.Posts.ToListAsync(); var t2 = db.Blogs.ToListAsync(); await Task.WhenAll(t1, t2); return null;")]
    [InlineData("await Task.WhenAll(db.Posts.CountAsync(), db.Blogs.AnyAsync()); return null;")]
    [InlineData("var pending = db.Posts.ToListAsync(); var count = db.Blogs.Count(); await pending; return null;")]
    [InlineData("var background = Task.Run(() => db.Posts.ToList()); LatencyInterceptor.Entered.Wait(); var count = await db.Blogs.CountAsync(); await background; return null;")]
    public void ReportedShape_ThrowsSecondOperation(string body)
    {
        var exception = Assert.Throws<InvalidOperationException>(() => SqliteProbe.Run(Probe(body)));
        Assert.Contains("A second operation was started on this context instance", exception.Message);
    }

    // The shapes EFL2009 does not report.
    [Theory]
    [InlineData("var posts = await db.Posts.ToListAsync(); var blogs = await db.Blogs.ToListAsync(); return posts.Count + blogs.Count;", 5)]
    [InlineData("var pending = db.Posts.ToListAsync(); var posts = await pending; return posts.Count + await db.Blogs.CountAsync();", 5)]
    // A second context has its own connection (here an empty in-memory database: 3 + 0 rows).
    [InlineData("using var second = new SqliteConnection(\"Data Source=:memory:\"); second.Open(); using var other = LatencyInterceptor.Open(second); other.Database.EnsureCreated(); var t1 = db.Posts.ToListAsync(); var t2 = other.Blogs.ToListAsync(); await Task.WhenAll(t1, t2); return t1.Result.Count + t2.Result.Count;", 3)]
    [InlineData("var count = await Task.Run(() => db.Posts.Count()); return count + await db.Blogs.CountAsync();", 5)]
    public void UnreportedShape_Works(string body, int expected)
    {
        Assert.Equal(expected, SqliteProbe.Run(Probe(body)));
    }

    private static string Probe(string body) => Latency.Replace("BODY", body);
}
