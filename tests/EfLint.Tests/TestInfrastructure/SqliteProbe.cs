using System;
using System.Reflection;
using Microsoft.Data.Sqlite;

namespace EfLint.Tests.TestInfrastructure;

/// <summary>
/// Compiles a probe against the real EF Core 8 + SQLite runtime and runs it on a seeded
/// in-memory database. The probe source must declare <c>public static class Probe</c> with
/// <c>public static object? Run(SqliteConnection connection)</c>; it uses
/// <see cref="Model"/>'s <c>PostContext</c>.
/// <para>
/// Seed (hand-written): posts Id 1 "hello world" (Views 7, BlogId 1), Id 2 "other"
/// (Views 3, BlogId 1), Id 3 "it's" (Views 1, BlogId 2); blogs Id 1 "first", Id 2 "second".
/// </para>
/// </summary>
internal static class SqliteProbe
{
    public const string Model = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.Data.Sqlite;
        using Microsoft.EntityFrameworkCore;

        public class Blog
        {
            public int Id { get; set; }
            public string Name { get; set; } = string.Empty;
            public List<Post> Posts { get; set; } = new();
        }

        public class Post
        {
            public int Id { get; set; }
            public string Title { get; set; } = string.Empty;
            public int Views { get; set; }
            public int BlogId { get; set; }
        }

        public class PostContext : DbContext
        {
            public PostContext(DbContextOptions<PostContext> options) : base(options) { }
            public DbSet<Post> Posts => Set<Post>();
            public DbSet<Blog> Blogs => Set<Blog>();

            public static PostContext Open(SqliteConnection connection) =>
                new(new DbContextOptionsBuilder<PostContext>().UseSqlite(connection).Options);
        }

        """;

    /// <summary>Compiles <see cref="Model"/> + <paramref name="probe"/> and runs <c>Probe.Run</c>.</summary>
    public static object? Run(string probe)
    {
        var assembly = RuntimeCompiler.CompileAndLoad(Model + probe);
        var method = assembly.GetType("Probe")!.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        Seed(connection);
        try
        {
            return method.Invoke(null, new object[] { connection });
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            throw exception.InnerException;
        }
    }

    private static void Seed(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE Blogs (Id INTEGER NOT NULL PRIMARY KEY, Name TEXT NOT NULL);
            CREATE TABLE Posts (Id INTEGER NOT NULL PRIMARY KEY, Title TEXT NOT NULL, Views INTEGER NOT NULL, BlogId INTEGER NOT NULL REFERENCES Blogs (Id));
            INSERT INTO Blogs (Id, Name) VALUES (1, 'first'), (2, 'second');
            INSERT INTO Posts (Id, Title, Views, BlogId) VALUES (1, 'hello world', 7, 1), (2, 'other', 3, 1), (3, 'it''s', 1, 2);
            """;
        command.ExecuteNonQuery();
    }
}
