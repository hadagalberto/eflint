using System.Threading.Tasks;
using EfLint.Analyzers;
using EfLint.CodeFixes.Security;
using EfLint.Tests.TestInfrastructure;
using Xunit;

namespace EfLint.Tests.Security;

/// <summary>
/// Regression coverage for EFL3001 quote handling. Expected values are derived
/// from the EF Core contract: a FormattableString hole becomes a SQL parameter,
/// so the SQL quotes that surrounded the old C# interpolation must be removed.
/// Keeping them would parameterize the quote characters as part of the value.
/// </summary>
public class RawSqlQuoteFixTests
{
    // The raw overload's parameters and C# interpolation formatting have independent
    // semantics that a switch to the FormattableString overload does not preserve.
    // https://learn.microsoft.com/ef/core/querying/sql-queries#passing-parameters
    [Theory]
    [InlineData("db.Blogs.FromSqlRaw($\"SELECT * FROM Blogs WHERE Id = {id} AND Name = {0}\", name)")]
    [InlineData("db.Blogs.FromSqlRaw($\"SELECT * FROM Blogs WHERE Name = '{id:D4}'\")")]
    [InlineData("db.Blogs.FromSqlRaw($\"SELECT * FROM Blogs WHERE Name = '{name,8}'\")")]
    public async Task ExplicitParametersOrFormatting_NoFix(string call)
    {
        Assert.Equal(0, await CodeFixProbe.CountOffersAsync<RawSqlInjectionAnalyzer, RawSqlToFormattableStringCodeFixProvider>(
            $$"""
            public class Sample
            {
                public void M(BlogContext db, int id, string name) => {{call}};
            }
            """, "EFL3001"));
    }

    // C# adds the integers first. EF should receive their sum as one argument.
    [Fact]
    public Task AdditionInsideConcatenation_IsOneParameter() =>
        EfLintTestResources.VerifyCodeFixAsync<RawSqlInjectionAnalyzer, RawSqlToFormattableStringCodeFixProvider>(
            """
            public class Sample
            {
                public object M(BlogContext db, int id, int offset) =>
                    db.Blogs.FromSqlRaw({|EFL3001:"SELECT * FROM Blogs WHERE Id = " + (id + offset)|});
            }
            """,
            """
            public class Sample
            {
                public object M(BlogContext db, int id, int offset) =>
                    db.Blogs.FromSql($"SELECT * FROM Blogs WHERE Id = {id + offset}");
            }
            """);

    [Fact]
    public async Task QuotedInterpolation_FromSqlRaw_SingleQuotesRemoved()
    {
        // Hand-derived: $"...Name = '{name}'" -> ...Name = {name}
        // The leading ' and trailing ' around the hole are SQL syntax, not data.
        await EfLintTestResources.VerifyCodeFixAsync<RawSqlInjectionAnalyzer, RawSqlToFormattableStringCodeFixProvider>(
            """
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Blogs.FromSqlRaw({|EFL3001:$"SELECT * FROM Blogs WHERE Name = '{name}'"|});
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
    public async Task DoubleQuotedIdentifierOnRightOfComparison_NoFix()
    {
        // PostgreSQL treats double quotes as identifier delimiters even on the
        // right of '='. Binding the spelling as a value changes the predicate.
        // https://www.postgresql.org/docs/current/sql-syntax-lexical.html#SQL-SYNTAX-IDENTIFIERS
        Assert.Equal(0, await CodeFixProbe.CountOffersAsync<RawSqlInjectionAnalyzer, RawSqlToFormattableStringCodeFixProvider>(
            """
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Database.ExecuteSqlRaw($"DELETE FROM Blogs WHERE Name = \"{name}\"");
                }
            }
            """, "EFL3001"));
    }

    [Fact]
    public async Task QuotedInterpolation_TwoHoles_BothQuotePairsRemoved()
    {
        // Hand-derived: each hole is independently wrapped in single quotes,
        // so both pairs are removed and two parameters are produced.
        await EfLintTestResources.VerifyCodeFixAsync<RawSqlInjectionAnalyzer, RawSqlToFormattableStringCodeFixProvider>(
            """
            public class Sample
            {
                public void M(BlogContext db, string name, string title)
                {
                    db.Blogs.FromSqlRaw({|EFL3001:$"SELECT * FROM Blogs WHERE Name = '{name}' AND Title = '{title}'"|});
                }
            }
            """,
            """
            public class Sample
            {
                public void M(BlogContext db, string name, string title)
                {
                    db.Blogs.FromSql($"SELECT * FROM Blogs WHERE Name = {name} AND Title = {title}");
                }
            }
            """);
    }

    [Fact]
    public async Task UnsafeQuoteShape_Asymmetric_NoCodeFixOffered()
    {
        // Only the opening quote is adjacent to the hole. There is no way to know
        // what the closing delimiter is, so offering a fix would guess at SQL.
        Assert.Equal(0, await CodeFixProbe.CountOffersAsync<RawSqlInjectionAnalyzer, RawSqlToFormattableStringCodeFixProvider>(
            """
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Blogs.FromSqlRaw($"SELECT * FROM Blogs WHERE Name = '{name}");
                }
            }
            """,
            EfLintDiagnostics.RawSqlInjectionId));
    }

    [Fact]
    public async Task UnsafeQuoteShape_EscapedQuotes_NoCodeFixOffered()
    {
        // '' is an escaped SQL quote. Removing one quote from a '' run would
        // corrupt the surrounding literal, so no fix may be offered.
        Assert.Equal(0, await CodeFixProbe.CountOffersAsync<RawSqlInjectionAnalyzer, RawSqlToFormattableStringCodeFixProvider>(
            """
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Blogs.FromSqlRaw($"SELECT * FROM Blogs WHERE Name = ''{name}''");
                }
            }
            """,
            EfLintDiagnostics.RawSqlInjectionId));
    }

    [Fact]
    public async Task UnsafeQuoteShape_QuoteNotAdjacentToHole_NoCodeFixOffered()
    {
        // The text immediately before the hole is 'x', not a quote. The trailing
        // quote belongs to a larger literal and cannot be paired with the hole.
        Assert.Equal(0, await CodeFixProbe.CountOffersAsync<RawSqlInjectionAnalyzer, RawSqlToFormattableStringCodeFixProvider>(
            """
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Blogs.FromSqlRaw($"SELECT * FROM Blogs WHERE Name = 'x{name}'");
                }
            }
            """,
            EfLintDiagnostics.RawSqlInjectionId));
    }

    [Fact]
    public async Task UnsafeQuoteShape_MixedQuotedAndUnquotedHoles_NoCodeFixOffered()
    {
        // One hole is quoted and the other is not: there is no single quote-removal
        // policy that applies to both, so the code fix must stay away.
        Assert.Equal(0, await CodeFixProbe.CountOffersAsync<RawSqlInjectionAnalyzer, RawSqlToFormattableStringCodeFixProvider>(
            """
            public class Sample
            {
                public void M(BlogContext db, string name, int id)
                {
                    db.Blogs.FromSqlRaw($"SELECT * FROM Blogs WHERE Name = '{name}' AND Id = {id}");
                }
            }
            """,
            EfLintDiagnostics.RawSqlInjectionId));
    }

    [Fact]
    public async Task UnsafeConcatenation_EscapedQuotes_NoCodeFixOffered()
    {
        // Same safety rule for concatenations: a doubled quote in either literal
        // makes the hole quotation ambiguous.
        Assert.Equal(0, await CodeFixProbe.CountOffersAsync<RawSqlInjectionAnalyzer, RawSqlToFormattableStringCodeFixProvider>(
            """
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Database.ExecuteSqlRaw("DELETE FROM Blogs WHERE Name = '''" + name + "'''");
                }
            }
            """,
            EfLintDiagnostics.RawSqlInjectionId));
    }
}
