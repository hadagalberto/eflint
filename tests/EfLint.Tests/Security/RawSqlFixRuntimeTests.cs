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

    /// <summary>
    /// P1-1 review follow-up: every unquoted shape the fix is offered on, written both as an
    /// interpolated string and as a concatenation. <c>HOLE</c> marks the value. The fixed code
    /// must be exactly the hand-written <c>FromSql</c> call and return the same rows as the
    /// original. Expected rows from the seed (Id/Views: 1/7, 2/3, 3/1):
    /// <list type="bullet">
    /// <item><c>Views &gt; 2</c>: 7 and 3, ids 1, 2. <c>Views &lt;= 3</c>: 3 and 1, ids 2, 3.
    /// <c>Views &lt;&gt; 3</c>: ids 1, 3.</item>
    /// <item><c>Views LIKE 7</c>: SQLite compares the text of both operands, so only Views 7
    /// (id 1) matches.</item>
    /// <item><c>Views BETWEEN 1 AND 5</c>: 3 and 1, ids 2, 3. <c>BETWEEN 2 AND 7</c>: 7 and 3,
    /// ids 1, 2.</item>
    /// <item><c>Id IN (1, 3)</c>: ids 1, 3. <c>Id IN (1, 2)</c>: ids 1, 2.</item>
    /// <item><c>ORDER BY Id LIMIT 2</c>: the first two ids, 1, 2.
    /// <c>LIMIT 1 OFFSET 1</c>: the second id, 2.</item>
    /// </list>
    /// </summary>
    [Theory]
    [InlineData("SELECT * FROM Posts WHERE Views > HOLE", 2, new[] { 1, 2 }, false)]
    [InlineData("SELECT * FROM Posts WHERE Views > HOLE", 2, new[] { 1, 2 }, true)]
    [InlineData("SELECT * FROM Posts WHERE Views <= HOLE", 3, new[] { 2, 3 }, false)]
    [InlineData("SELECT * FROM Posts WHERE Views <= HOLE", 3, new[] { 2, 3 }, true)]
    [InlineData("SELECT * FROM Posts WHERE Views <> HOLE", 3, new[] { 1, 3 }, false)]
    [InlineData("SELECT * FROM Posts WHERE Views <> HOLE", 3, new[] { 1, 3 }, true)]
    [InlineData("SELECT * FROM Posts WHERE Views LIKE HOLE", 7, new[] { 1 }, false)]
    [InlineData("SELECT * FROM Posts WHERE Views LIKE HOLE", 7, new[] { 1 }, true)]
    [InlineData("SELECT * FROM Posts WHERE Views BETWEEN HOLE AND 5", 1, new[] { 2, 3 }, false)]
    [InlineData("SELECT * FROM Posts WHERE Views BETWEEN HOLE AND 5", 1, new[] { 2, 3 }, true)]
    [InlineData("SELECT * FROM Posts WHERE Views BETWEEN 2 AND HOLE", 7, new[] { 1, 2 }, false)]
    [InlineData("SELECT * FROM Posts WHERE Views BETWEEN 2 AND HOLE", 7, new[] { 1, 2 }, true)]
    [InlineData("SELECT * FROM Posts WHERE Id IN (HOLE, 3)", 1, new[] { 1, 3 }, false)]
    [InlineData("SELECT * FROM Posts WHERE Id IN (HOLE, 3)", 1, new[] { 1, 3 }, true)]
    [InlineData("SELECT * FROM Posts WHERE Id IN (1, HOLE)", 2, new[] { 1, 2 }, false)]
    [InlineData("SELECT * FROM Posts WHERE Id IN (1, HOLE)", 2, new[] { 1, 2 }, true)]
    [InlineData("SELECT * FROM Posts ORDER BY Id LIMIT HOLE", 2, new[] { 1, 2 }, false)]
    [InlineData("SELECT * FROM Posts ORDER BY Id LIMIT HOLE", 2, new[] { 1, 2 }, true)]
    [InlineData("SELECT * FROM Posts ORDER BY Id LIMIT 1 OFFSET HOLE", 1, new[] { 2 }, false)]
    [InlineData("SELECT * FROM Posts ORDER BY Id LIMIT 1 OFFSET HOLE", 1, new[] { 2 }, true)]
    public async Task ProvenValuePosition_FixOffered_FixedQueryReturnsSameRows(string sql, int value, int[] expected, bool concatenation)
    {
        var original = Model + QueryProbe(concatenation ? RawConcatenation(sql) : RawInterpolation(sql), "int");
        var fixedSource = await RuntimeCompiler.ApplySingleFixAsync<RawSqlInjectionAnalyzer, RawSqlToFormattableStringCodeFixProvider>(original);
        Assert.Contains("db.Posts." + SafeInterpolation(sql) + ".Select", fixedSource);

        using var connection = OpenSeededConnection();
        Assert.Equal(expected, Run<List<int>>(original, connection, value));
        Assert.Equal(expected, Run<List<int>>(fixedSource, connection, value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValuesListItem_FixOffered_FixedCommandInsertsSameRow(bool concatenation)
    {
        // Both versions insert one row (Id 4, Views 5); the seed has no Id 4.
        const string sql = "INSERT INTO Posts (Id, Title, Views) VALUES (HOLE, 'new', 5)";
        var call = concatenation ? RawConcatenation(sql) : RawInterpolation(sql);
        var original = Model + $$"""
            public static class Probe
            {
                public static int Run(SqliteConnection connection, int value)
                {
                    using var db = new PostContext(new DbContextOptionsBuilder<PostContext>().UseSqlite(connection).Options);
                    return db.Database.{{call.Replace("FromSqlRaw", "ExecuteSqlRaw")}};
                }
            }
            """;

        var fixedSource = await RuntimeCompiler.ApplySingleFixAsync<RawSqlInjectionAnalyzer, RawSqlToFormattableStringCodeFixProvider>(original);
        Assert.Contains("db.Database." + SafeInterpolation(sql).Replace("FromSql", "ExecuteSql") + ";", fixedSource);

        foreach (var source in new[] { original, fixedSource })
        {
            using var connection = OpenSeededConnection();
            Assert.Equal(1, Run<int>(source, connection, 4));
            Assert.Equal(5, ReadViews(connection, 4));
        }
    }

    /// <summary>
    /// P1-1 review follow-up: the three shapes from the review, in which the hole holds a
    /// column name or a comma-separated list. EFL3001 still reports them but offers no fix.
    /// SQLite is the oracle for why: the hand-written <c>FromSql</c> version (what the old fix
    /// produced) returns different rows. Seed Id/Views: 1/7, 2/3, 3/1.
    /// <list type="bullet">
    /// <item><c>AND Views &gt; 5</c>: only Views 7, id 1. Parameterized, the text 'Views' is
    /// compared with 5, and in SQLite every TEXT value sorts after every INTEGER
    /// (datatype3 §4.1), so all ids 1, 2, 3 match.</item>
    /// <item><c>Id IN (1,3)</c>: ids 1, 3. Parameterized, the single text '1,3' cannot take
    /// the column's INTEGER affinity and equals no id.</item>
    /// <item><c>Views = 7</c>: id 1. Parameterized, the text 'Views' never equals 7.</item>
    /// </list>
    /// </summary>
    [Theory]
    [InlineData("SELECT * FROM Posts WHERE 1=1 AND HOLE > 5", "Views", new[] { 1 }, new[] { 1, 2, 3 }, false)]
    [InlineData("SELECT * FROM Posts WHERE 1=1 AND HOLE > 5", "Views", new[] { 1 }, new[] { 1, 2, 3 }, true)]
    [InlineData("SELECT * FROM Posts WHERE Id IN (HOLE)", "1,3", new[] { 1, 3 }, new int[0], false)]
    [InlineData("SELECT * FROM Posts WHERE Id IN (HOLE)", "1,3", new[] { 1, 3 }, new int[0], true)]
    [InlineData("SELECT * FROM Posts WHERE HOLE = 7", "Views", new[] { 1 }, new int[0], false)]
    [InlineData("SELECT * FROM Posts WHERE HOLE = 7", "Views", new[] { 1 }, new int[0], true)]
    public async Task UnprovenPosition_NoFix_ParameterizingWouldChangeRows(
        string sql,
        string value,
        int[] expected,
        int[] parameterized,
        bool concatenation)
    {
        var original = Model + QueryProbe(concatenation ? RawConcatenation(sql) : RawInterpolation(sql), "string");
        var (_, diagnostics, actions) = await RuntimeCompiler.GetCodeActionsAsync<RawSqlInjectionAnalyzer, RawSqlToFormattableStringCodeFixProvider>(original);

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("EFL3001", diagnostic.Id);
        Assert.Contains("only if the value is a single SQL value", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Empty(actions);

        using var connection = OpenSeededConnection();
        Assert.Equal(expected, Run<List<int>>(original, connection, value));
        Assert.Equal(parameterized, Run<List<int>>(Model + QueryProbe(SafeInterpolation(sql), "string"), connection, value));
    }

    private static string QueryProbe(string call, string valueType) => $$"""
        public static class Probe
        {
            public static List<int> Run(SqliteConnection connection, {{valueType}} value)
            {
                using var db = new PostContext(new DbContextOptionsBuilder<PostContext>().UseSqlite(connection).Options);
                return db.Posts.{{call}}.Select(p => p.Id).OrderBy(id => id).ToList();
            }
        }
        """;

    private static string RawInterpolation(string sql) => "FromSqlRaw($\"" + sql.Replace("HOLE", "{value}") + "\")";

    private static string SafeInterpolation(string sql) => "FromSql($\"" + sql.Replace("HOLE", "{value}") + "\")";

    private static string RawConcatenation(string sql)
    {
        var index = sql.IndexOf("HOLE", StringComparison.Ordinal);
        var prefix = sql.Substring(0, index);
        var suffix = sql.Substring(index + "HOLE".Length);
        return "FromSqlRaw(\"" + prefix + "\" + value" + (suffix.Length > 0 ? " + \"" + suffix + "\"" : string.Empty) + ")";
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
