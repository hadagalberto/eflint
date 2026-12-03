using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using EfLint.Analyzers;
using EfLint.CodeFixes.Security;
using EfLint.Tests.TestInfrastructure;
using Xunit;

namespace EfLint.Tests.Security;

/// <summary>
/// P1-1: holes whose conversion to a FormattableString parameter would change the query
/// keep the EFL3001 diagnostic but must not offer the code fix.
/// <list type="bullet">
/// <item>A parameter is never substituted inside a SQL string literal, so
/// <c>LIKE '%{term}%'</c> would search for the literal text "@p0" (SQL-92 §5.3: a
/// character string literal is a sequence of characters between quotes).</item>
/// <item>Identifiers (table, column, procedure names) cannot be parameters in any of the
/// EF Core relational providers: SQLite reports <c>near "@p0": syntax error</c> for
/// <c>FROM @p0</c>, and <c>SELECT @p0 FROM t</c> selects the parameter value instead of
/// the column.</item>
/// <item>Text after <c>--</c> on the same line, or between <c>/*</c> and <c>*/</c>, is a
/// comment.</item>
/// </list>
/// </summary>
public class RawSqlFixSemanticsTests
{
    private const string Model = """
        using System;
        using System.Linq;
        using Microsoft.EntityFrameworkCore;

        public class Post
        {
            public int Id { get; set; }
            public string Title { get; set; } = string.Empty;
            public int Views { get; set; }
        }

        public class BlogContext : DbContext
        {
            public DbSet<Post> Posts => Set<Post>();
        }

        public class Sample
        {
        """;

    [Theory]
    [InlineData("LIKE '%{x}%'", "db.Posts.FromSqlRaw($\"SELECT * FROM Posts WHERE Title LIKE '%{x}%'\");")]
    [InlineData("LIKE '{x}%'", "db.Posts.FromSqlRaw($\"SELECT * FROM Posts WHERE Title LIKE '{x}%'\");")]
    [InlineData("literal with escaped quote", "db.Posts.FromSqlRaw($\"SELECT * FROM Posts WHERE Title = 'it''s {x}'\");")]
    [InlineData("concatenated LIKE", "db.Posts.FromSqlRaw(\"SELECT * FROM Posts WHERE Title LIKE '%\" + x + \"%'\");")]
    [InlineData("hole after -- comment", "db.Posts.FromSqlRaw($\"SELECT * FROM Posts -- filter {x}\\nWHERE Id = 1\");")]
    [InlineData("hole in block comment", "db.Posts.FromSqlRaw($\"SELECT * FROM Posts /* {x} */ WHERE Id = 1\");")]
    public async Task HoleInsideLiteralOrComment_DiagnosticKept_NoCodeFix(string shape, string statement)
    {
        _ = shape;
        await AssertNoFixAsync(statement, expectIdentifierMessage: false);
    }

    [Theory]
    [InlineData("FROM {table}", "db.Posts.FromSqlRaw($\"SELECT * FROM {x} WHERE Id = {id}\");")]
    [InlineData("JOIN {t}", "db.Posts.FromSqlRaw($\"SELECT p.* FROM Posts p JOIN {x} t ON t.Id = p.Id\");")]
    [InlineData("SELECT {col} FROM", "db.Database.SqlQueryRaw<int>($\"SELECT {x} AS Value FROM Posts\");")]
    [InlineData("SELECT Id, {col} FROM", "db.Database.SqlQueryRaw<int>($\"SELECT Id, {x} FROM Posts\");")]
    [InlineData("ORDER BY {col}", "db.Posts.FromSqlRaw($\"SELECT * FROM Posts ORDER BY {x}\");")]
    [InlineData("GROUP BY {col}", "db.Database.SqlQueryRaw<int>($\"SELECT COUNT(*) AS Value FROM Posts GROUP BY {x}\");")]
    [InlineData("DELETE FROM concatenation", "db.Database.ExecuteSqlRaw(\"DELETE FROM \" + x);")]
    [InlineData("UPDATE {table}", "db.Database.ExecuteSqlRaw($\"UPDATE {x} SET Views = 0\");")]
    [InlineData("schema-qualified", "db.Posts.FromSqlRaw($\"SELECT * FROM main.{x}\");")]
    [InlineData("bracketed identifier", "db.Posts.FromSqlRaw($\"SELECT * FROM Posts WHERE [{x}] = 1\");")]
    [InlineData("double-quoted identifier", "db.Posts.FromSqlRaw($\"SELECT \\\"{x}\\\" FROM Posts\");")]
    public async Task HoleInIdentifierPosition_DiagnosticKept_NoCodeFix_AllowListMessage(string shape, string statement)
    {
        _ = shape;
        await AssertNoFixAsync(statement, expectIdentifierMessage: true);
    }

    [Theory]
    [InlineData("WHERE Id = {id}", "db.Posts.FromSqlRaw($\"SELECT * FROM Posts WHERE Id = {id}\");")]
    [InlineData("WHERE Title = '{x}'", "db.Posts.FromSqlRaw($\"SELECT * FROM Posts WHERE Title = '{x}'\");")]
    [InlineData("SELECT {x} without FROM", "db.Database.SqlQueryRaw<string>($\"SELECT {x} AS Value\");")]
    [InlineData("IN subquery value", "db.Posts.FromSqlRaw($\"SELECT * FROM Posts WHERE Id IN (SELECT Id FROM Posts WHERE Title = {x})\");")]
    [InlineData("hole on the line after a comment", "db.Posts.FromSqlRaw($\"SELECT * FROM Posts -- by id\\nWHERE Id = {id}\");")]
    public async Task HoleInValuePosition_FixStillOffered(string shape, string statement)
    {
        _ = shape;
        var source = Model + "    public void M(BlogContext db, string x, int id)\n    {\n        " + statement + "\n    }\n}\n";
        var (document, diagnostics) = await CodeFixProbe.AnalyzeAsync(source, new RawSqlInjectionAnalyzer());

        var diagnostic = Assert.Single(diagnostics);
        Assert.DoesNotContain(RawSqlInjectionAnalyzer.IdentifierAdvice, diagnostic.GetMessage(CultureInfo.InvariantCulture));
        var actions = await CodeFixProbe.GetActionsAsync<RawSqlToFormattableStringCodeFixProvider>(document, diagnostic);
        Assert.Single(actions);
    }

    private static async Task AssertNoFixAsync(string statement, bool expectIdentifierMessage)
    {
        var source = Model + "    public void M(BlogContext db, string x, int id)\n    {\n        " + statement + "\n    }\n}\n";
        var (document, diagnostics) = await CodeFixProbe.AnalyzeAsync(source, new RawSqlInjectionAnalyzer());

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("EFL3001", diagnostic.Id);

        var message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
        if (expectIdentifierMessage)
        {
            Assert.Contains("value is used as an identifier; validate it against an allow-list", message);
        }
        else
        {
            Assert.DoesNotContain("identifier", message);
        }

        var actions = await CodeFixProbe.GetActionsAsync<RawSqlToFormattableStringCodeFixProvider>(document, diagnostic);
        Assert.Empty(actions);

        // The document compiles as written: the absence of a fix is not caused by an error.
        Assert.Empty(await CodeFixProbe.GetCompilerErrorsAsync(document));
        Assert.True(diagnostics.All(d => d.Id == "EFL3001"));
    }
}
