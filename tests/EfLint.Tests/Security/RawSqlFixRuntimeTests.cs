using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using EfLint.Analyzers;
using EfLint.CodeFixes.Security;
using EfLint.Tests.TestInfrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EfLint.Tests.Security;

/// <summary>
/// P1-1: applies the EFL3001 fix, compiles the fixed code against the real EF Core 8 and
/// Microsoft.Data.Sqlite runtime, and executes both versions against SQLite in memory.
/// <para>
/// Seed (hand-written, see <see cref="Seed"/>): Id 1 "hello world" (Views 7),
/// Id 2 "other" (Views 3), Id 3 "it's" (Views 1). Expected rows are read off that seed:
/// <c>Title = 'hello world'</c> matches only Id 1; <c>Id = 2</c> matches only Id 2.
/// </para>
/// </summary>
public class RawSqlFixRuntimeTests
{
    private const string Model = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using Microsoft.Data.Sqlite;
        using Microsoft.EntityFrameworkCore;

        public class Post
        {
            public int Id { get; set; }
            public string Title { get; set; } = string.Empty;
            public int Views { get; set; }
        }

        public class PostContext : DbContext
        {
            public PostContext(DbContextOptions<PostContext> options) : base(options) { }
            public DbSet<Post> Posts => Set<Post>();
        }

        """;

    [Theory]
    [InlineData("hello world", new[] { 1 })]
    [InlineData("it's", new[] { 3 })]
    [InlineData("missing", new int[0])]
    public async Task QuotedInterpolation_FixedQueryReturnsSameRowsAsSafeOriginal(string title, int[] expected)
    {
        const string body = """
            public static class Probe
            {
                public static List<int> Run(SqliteConnection connection, string title)
                {
                    using var db = new PostContext(new DbContextOptionsBuilder<PostContext>().UseSqlite(connection).Options);
                    return db.Posts.FromSqlRaw($"SELECT * FROM Posts WHERE Title = '{title}'").Select(p => p.Id).OrderBy(id => id).ToList();
                }
            }
            """;

        var fixedSource = await RuntimeCompiler.ApplySingleFixAsync<RawSqlInjectionAnalyzer, RawSqlToFormattableStringCodeFixProvider>(Model + body);
        Assert.Contains("db.Posts.FromSql($\"SELECT * FROM Posts WHERE Title = {title}\")", fixedSource);

        using var connection = OpenSeededConnection();
        var after = Run<List<int>>(fixedSource, connection, title);
        Assert.Equal(expected, after);

        // The original raw query agrees for values that contain no quote (a value with a
        // quote breaks the original, which is the injection the rule reports).
        if (!title.Contains('\''))
        {
            var before = Run<List<int>>(Model + body, connection, title);
            Assert.Equal(expected, before);
        }
    }

    [Fact]
    public async Task QuotedInterpolation_InjectionPayload_IsDataAfterTheFix()
    {
        const string body = """
            public static class Probe
            {
                public static List<int> Run(SqliteConnection connection, string title)
                {
                    using var db = new PostContext(new DbContextOptionsBuilder<PostContext>().UseSqlite(connection).Options);
                    return db.Posts.FromSqlRaw($"SELECT * FROM Posts WHERE Title = '{title}'").Select(p => p.Id).OrderBy(id => id).ToList();
                }
            }
            """;
        const string payload = "x' OR '1'='1";

        using var connection = OpenSeededConnection();

        // Before: the payload rewrites the WHERE clause and every row (1, 2, 3) is returned.
        Assert.Equal(new[] { 1, 2, 3 }, Run<List<int>>(Model + body, connection, payload));

        // After: the payload is compared as a plain value and matches nothing.
        var fixedSource = await RuntimeCompiler.ApplySingleFixAsync<RawSqlInjectionAnalyzer, RawSqlToFormattableStringCodeFixProvider>(Model + body);
        Assert.Empty(Run<List<int>>(fixedSource, connection, payload));
    }

    [Theory]
    [InlineData(2, new[] { 2 })]
    [InlineData(9, new int[0])]
    public async Task UnquotedInterpolation_FixedQueryReturnsSameRows(int id, int[] expected)
    {
        const string body = """
            public static class Probe
            {
                public static List<int> Run(SqliteConnection connection, int id)
                {
                    using var db = new PostContext(new DbContextOptionsBuilder<PostContext>().UseSqlite(connection).Options);
                    return db.Posts.FromSqlRaw($"SELECT * FROM Posts WHERE Id = {id}").Select(p => p.Id).ToList();
                }
            }
            """;

        var fixedSource = await RuntimeCompiler.ApplySingleFixAsync<RawSqlInjectionAnalyzer, RawSqlToFormattableStringCodeFixProvider>(Model + body);
        Assert.Contains("db.Posts.FromSql($\"SELECT * FROM Posts WHERE Id = {id}\")", fixedSource);

        using var connection = OpenSeededConnection();
        Assert.Equal(expected, Run<List<int>>(Model + body, connection, id));
        Assert.Equal(expected, Run<List<int>>(fixedSource, connection, id));
    }

    [Fact]
    public async Task QuotedConcatenation_FixedCommandAffectsSameRows()
    {
        // ExecuteSqlRaw returns the number of affected rows: exactly one post is titled
        // "other" in the seed, so both versions update one row and set its Views to 0.
        const string body = """
            public static class Probe
            {
                public static int Run(SqliteConnection connection, string title)
                {
                    using var db = new PostContext(new DbContextOptionsBuilder<PostContext>().UseSqlite(connection).Options);
                    return db.Database.ExecuteSqlRaw("UPDATE Posts SET Views = 0 WHERE Title = '" + title + "'");
                }
            }
            """;

        var fixedSource = await RuntimeCompiler.ApplySingleFixAsync<RawSqlInjectionAnalyzer, RawSqlToFormattableStringCodeFixProvider>(Model + body);
        Assert.Contains("db.Database.ExecuteSql($\"UPDATE Posts SET Views = 0 WHERE Title = {title}\")", fixedSource);

        using (var connection = OpenSeededConnection())
        {
            Assert.Equal(1, Run<int>(Model + body, connection, "other"));
            Assert.Equal(0, ReadViews(connection, 2));
        }

        using (var connection = OpenSeededConnection())
        {
            Assert.Equal(1, Run<int>(fixedSource, connection, "other"));
            Assert.Equal(0, ReadViews(connection, 2));
            Assert.Equal(7, ReadViews(connection, 1));
        }
    }

    private static T Run<T>(string source, SqliteConnection connection, object argument)
    {
        var assembly = RuntimeCompiler.CompileAndLoad(source);
        var method = assembly.GetType("Probe")!.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;
        try
        {
            return (T)method.Invoke(null, new[] { connection, argument })!;
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            throw exception.InnerException;
        }
    }

    /// <summary>
    /// One open connection per test: an in-memory SQLite database lives exactly as long as
    /// the connection that created it.
    /// </summary>
    private static SqliteConnection OpenSeededConnection()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        Seed(connection);
        return connection;
    }

    private static void Seed(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE Posts (Id INTEGER NOT NULL PRIMARY KEY, Title TEXT NOT NULL, Views INTEGER NOT NULL);
            INSERT INTO Posts (Id, Title, Views) VALUES (1, 'hello world', 7), (2, 'other', 3), (3, 'it''s', 1);
            """;
        command.ExecuteNonQuery();
    }

    private static long ReadViews(SqliteConnection connection, int id)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Views FROM Posts WHERE Id = $id";
        command.Parameters.AddWithValue("$id", id);
        return (long)command.ExecuteScalar()!;
    }
}
