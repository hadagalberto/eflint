using System.Threading.Tasks;
using EfLint.Analyzers;
using EfLint.CodeFixes.Security;
using EfLint.Tests.TestInfrastructure;
using Xunit;

namespace EfLint.Tests.Security;

public class RawSqlCodeFixTests
{
    [Fact]
    public async Task InterpolatedString_FromSqlRaw_Fixed()
    {
        await VerifyAsync(
            """
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Blogs.FromSqlRaw({|EFL3001:$"SELECT * FROM Blogs WHERE Name = {name}"|});
                }
            }
            """,
            """
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Blogs.FromSql($"SELECT * FROM Blogs WHERE Name = {name}");
                }
            }
            """);
    }

    [Fact]
    public async Task Concatenation_ExecuteSqlRaw_Fixed()
    {
        await VerifyAsync(
            """
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Database.ExecuteSqlRaw({|EFL3001:"DELETE FROM Blogs WHERE Name = '" + name + "'"|});
                }
            }
            """,
            // EFL3001 fix must drop the SQL quotes around the interpolation hole.
            // Keeping '{name}' would turn the quotes into part of the parameter value,
            // so EF would compare against a literal string including the quotes.
            """
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Database.ExecuteSql($"DELETE FROM Blogs WHERE Name = {name}");
                }
            }
            """);
    }

    [Fact]
    public async Task InterpolatedString_ExecuteSqlRawAsync_Fixed()
    {
        await VerifyAsync(
            """
            public class Sample
            {
                public async System.Threading.Tasks.Task M(BlogContext db, string name)
                {
                    await db.Database.ExecuteSqlRawAsync({|EFL3001:$"DELETE FROM Blogs WHERE Name = {name}"|});
                }
            }
            """,
            """
            public class Sample
            {
                public async System.Threading.Tasks.Task M(BlogContext db, string name)
                {
                    await db.Database.ExecuteSqlAsync($"DELETE FROM Blogs WHERE Name = {name}");
                }
            }
            """);
    }

    [Fact]
    public async Task SqlQueryRaw_Fixed()
    {
        await VerifyAsync(
            """
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Database.SqlQueryRaw<int>({|EFL3001:$"SELECT Id FROM Blogs WHERE Name = {name}"|});
                }
            }
            """,
            """
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Database.SqlQuery<int>($"SELECT Id FROM Blogs WHERE Name = {name}");
                }
            }
            """);
    }

    // P1-1 review follow-up: this test is about the static call form and the added using.
    // Its SQL used to be "SELECT {name}", which is no longer a proven value position (the
    // hole may hold an expression or a column list), so no fix is offered for it any more;
    // the hole now follows "=".
    [Fact]
    public async Task StaticCallWithoutUsing_AddsEntityFrameworkCoreUsing()
    {
        const string before = """
            using System.Linq;

            public class Blog
            {
                public int Id { get; set; }
            }

            public class BlogContext : Microsoft.EntityFrameworkCore.DbContext
            {
                public Microsoft.EntityFrameworkCore.DbSet<Blog> Blogs => Set<Blog>();
            }

            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    Microsoft.EntityFrameworkCore.RelationalQueryableExtensions.FromSqlRaw(db.Blogs, {|EFL3001:$"SELECT * FROM Blogs WHERE Id = {name}"|});
                }
            }
            """;

        const string after = """
            using System.Linq;
            using Microsoft.EntityFrameworkCore;

            public class Blog
            {
                public int Id { get; set; }
            }

            public class BlogContext : Microsoft.EntityFrameworkCore.DbContext
            {
                public Microsoft.EntityFrameworkCore.DbSet<Blog> Blogs => Set<Blog>();
            }

            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    Microsoft.EntityFrameworkCore.RelationalQueryableExtensions.FromSql(db.Blogs, $"SELECT * FROM Blogs WHERE Id = {name}");
                }
            }
            """;

        await EfLintTestResources.VerifyCodeFixRawAsync<RawSqlInjectionAnalyzer, RawSqlToFormattableStringCodeFixProvider>(
            before, after);
    }

    [Fact]
    public async Task FixAll_AllDiagnosticsFixed()
    {
        const string before = """
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Blogs.FromSqlRaw({|EFL3001:$"SELECT * FROM Blogs WHERE Name = {name}"|});
                    db.Database.ExecuteSqlRaw({|EFL3001:"DELETE FROM Blogs WHERE Name = '" + name + "'"|});
                }
            }
            """;

        // EFL3001 fix must drop the SQL quotes around the interpolation hole;
        // '{name}' would parameterize the quote characters as part of the value.
        const string after = """
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Blogs.FromSql($"SELECT * FROM Blogs WHERE Name = {name}");
                    db.Database.ExecuteSql($"DELETE FROM Blogs WHERE Name = {name}");
                }
            }
            """;

        await EfLintTestResources.VerifyFixAllAsync<RawSqlInjectionAnalyzer, RawSqlToFormattableStringCodeFixProvider>(
            before, after);
    }

    private static Task VerifyAsync(string before, string after) =>
        EfLintTestResources.VerifyCodeFixAsync<RawSqlInjectionAnalyzer, RawSqlToFormattableStringCodeFixProvider>(
            before, after);
}
