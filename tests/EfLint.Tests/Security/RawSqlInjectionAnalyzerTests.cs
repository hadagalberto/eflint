using System.Threading.Tasks;
using EfLint.Analyzers;
using EfLint.Tests.TestInfrastructure;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace EfLint.Tests.Security;

public class RawSqlInjectionAnalyzerTests
{
    [Fact]
    public async Task FromSqlRaw_InterpolatedString_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Blogs.FromSqlRaw({|EFL3001:$"SELECT * FROM Blogs WHERE Name = {name}"|});
                }
            }
            """);
    }

    [Fact]
    public async Task ExecuteSqlRaw_InterpolatedString_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Database.ExecuteSqlRaw({|EFL3001:$"DELETE FROM Blogs WHERE Name = {name}"|});
                }
            }
            """);
    }

    [Fact]
    public async Task SqlQueryRaw_InterpolatedString_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Database.SqlQueryRaw<int>({|EFL3001:$"SELECT Id FROM Blogs WHERE Name = {name}"|});
                }
            }
            """);
    }

    [Fact]
    public async Task FromSqlRaw_StringConcatenation_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Blogs.FromSqlRaw({|EFL3001:"SELECT * FROM Blogs WHERE Name = '" + name + "'"|});
                }
            }
            """);
    }

    [Fact]
    public async Task ExecuteSqlRawAsync_InterpolatedString_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public async System.Threading.Tasks.Task M(BlogContext db, string name)
                {
                    await db.Database.ExecuteSqlRawAsync({|EFL3001:$"DELETE FROM Blogs WHERE Name = {name}"|});
                }
            }
            """);
    }

    [Fact]
    public async Task FromSqlRaw_MethodCallInterpolation_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    db.Blogs.FromSqlRaw({|EFL3001:$"SELECT * FROM Blogs WHERE Name = {GetName()}"|});
                }

                private static string GetName() => "alice";
            }
            """);
    }

    [Fact]
    public async Task ExecuteSqlRaw_StringFormat_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Database.ExecuteSqlRaw({|EFL3001:string.Format("DELETE FROM Blogs WHERE Name = '{0}'", name)|});
                }
            }
            """);
    }

    [Fact]
    public async Task FromSqlRaw_ConcatenationWithNumericValue_Reports()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db, string table, int id)
                {
                    db.Blogs.FromSqlRaw({|EFL3001:table + " WHERE Id = " + id|});
                }
            }
            """);
    }

    [Fact]
    public async Task FromSqlRaw_ConstantLiteral_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    db.Blogs.FromSqlRaw("SELECT * FROM Blogs");
                }
            }
            """);
    }

    [Fact]
    public async Task FromSqlRaw_InterpolationWithConstantOnly_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    db.Blogs.FromSqlRaw($"SELECT * FROM Blogs WHERE Id = {1}");
                }
            }
            """);
    }

    [Fact]
    public async Task FromSqlRaw_ConcatenationOfConstants_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    db.Blogs.FromSqlRaw("SELECT * " + "FROM Blogs");
                }
            }
            """);
    }

    [Fact]
    public async Task FromSqlInterpolated_InterpolatedString_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Blogs.FromSqlInterpolated($"SELECT * FROM Blogs WHERE Name = {name}");
                }
            }
            """);
    }

    [Fact]
    public async Task FromSql_InterpolatedString_NoDiagnostic()
    {
        await VerifyAsync("""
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
    public async Task FromSqlRaw_ParameterPlaceholder_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Blogs.FromSqlRaw("SELECT * FROM Blogs WHERE Name = {0}", name);
                }
            }
            """);
    }

    [Fact]
    public async Task StringFormat_AllConstants_NoDiagnostic()
    {
        await VerifyAsync("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    db.Database.ExecuteSqlRaw(string.Format("DELETE FROM Blogs WHERE Name = '{0}'", "alice"));
                }
            }
            """);
    }

    [Fact]
    public async Task LookAlikeApi_NoDiagnostic()
    {
        await VerifyAsync("""
            public class FakeDb
            {
                public void FromSqlRaw(string sql) { }
            }

            public class Sample
            {
                public void M(FakeDb db, string name)
                {
                    db.FromSqlRaw($"SELECT {name}");
                }
            }
            """);
    }

    [Fact]
    public async Task WithoutEntityFrameworkReference_NoDiagnostic()
    {
        var test = new CSharpAnalyzerTest<RawSqlInjectionAnalyzer, DefaultVerifier>
        {
            ReferenceAssemblies = ReferenceAssemblies.Net.Net80,
            TestCode = """
                public class FakeDb
                {
                    public void SqlQueryRaw<T>(string sql) { }
                }

                public class Sample
                {
                    public void M(FakeDb db, string name)
                    {
                        db.SqlQueryRaw<int>($"SELECT {name}");
                    }
                }
                """,
        };

        await test.RunAsync();
    }

    // P2-10: with Microsoft.EntityFrameworkCore.Analyzers 8+ in the build (the package
    // targets pass its version as build_property.EfLintEfCoreAnalyzersVersion), EF1002
    // reports this exact argument, so EFL3001 stays silent by default.
    [Fact]
    public async Task InterpolatedString_WithEfCoreAnalyzerPresent_NoDiagnosticByDefault()
    {
        await VerifyWithEfCoreAnalyzersAsync("8.0.11", """
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Blogs.FromSqlRaw($"SELECT * FROM Blogs WHERE Name = {name}");
                    db.Database.ExecuteSqlRaw($"DELETE FROM Blogs WHERE Name = {name}");
                }
            }
            """);
    }

    [Fact]
    public async Task StringFormat_WithEfCoreAnalyzerPresent_StillReports()
    {
        await VerifyWithEfCoreAnalyzersAsync("10.0.15", """
            public class Sample
            {
                public void M(BlogContext db, string name, bool flag)
                {
                    db.Blogs.FromSqlRaw({|EFL3001:string.Format("SELECT * FROM Blogs WHERE Name = '{0}'", name)|});
                    db.Blogs.FromSqlRaw({|EFL3001:string.Concat("SELECT * FROM Blogs WHERE Name = '", name, "'")|});
                    db.Blogs.FromSqlRaw({|EFL3001:flag ? $"SELECT * FROM Blogs WHERE Name = {name}" : "SELECT * FROM Blogs"|});
                }
            }
            """);
    }

    // EF1003 (concatenation) only exists from EF Core 10: with the EF Core 8 analyzer the
    // concatenation is EFL3001's alone.
    [Fact]
    public async Task Concatenation_WithEfCore8Analyzer_StillReports()
    {
        await VerifyWithEfCoreAnalyzersAsync("8.0.11", """
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Blogs.FromSqlRaw({|EFL3001:"SELECT * FROM Blogs WHERE Name = '" + name + "'"|});
                }
            }
            """);
    }

    [Fact]
    public async Task Concatenation_WithEfCore10Analyzer_NoDiagnosticByDefault()
    {
        await VerifyWithEfCoreAnalyzersAsync("10.0.15", """
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Blogs.FromSqlRaw("SELECT * FROM Blogs WHERE Name = '" + name + "'");
                    db.Blogs.FromSqlRaw($"SELECT * FROM Blogs WHERE Name = {name}");
                }
            }
            """);
    }

    // The identifier advice (allow-list, not FromSql) is EFL3001's own, so it still reports.
    [Fact]
    public async Task IdentifierHole_WithEfCoreAnalyzerPresent_StillReports()
    {
        await VerifyWithEfCoreAnalyzersAsync("8.0.11", """
            public class Sample
            {
                public void M(BlogContext db, string column)
                {
                    db.Blogs.FromSqlRaw({|EFL3001:$"SELECT * FROM Blogs ORDER BY {column}"|});
                }
            }
            """);
    }

    [Fact]
    public async Task ReportBuiltInOverlapOption_ReportsInterpolated()
    {
        var test = CreateTest("""
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Blogs.FromSqlRaw({|EFL3001:$"SELECT * FROM Blogs WHERE Name = {name}"|});
                    db.Blogs.FromSqlRaw({|EFL3001:"SELECT * FROM Blogs WHERE Name = '" + name + "'"|});
                }
            }
            """);
        test.TestState.AnalyzerConfigFiles.Add(("/.globalconfig", "is_global = true\nbuild_property.EfLintEfCoreAnalyzersVersion = 10.0.15\n"));
        test.TestState.AnalyzerConfigFiles.Add(("/.editorconfig", "root = true\n\n[*.cs]\neflint.EFL3001.reportBuiltInOverlap = true\n"));
        await test.RunAsync();
    }

    // A present analyzer without a NuGet version (a hand-added Analyzer item) counts as
    // EF Core 8: interpolation is left to EF1002, concatenation is still reported.
    [Fact]
    public async Task EfCoreAnalyzerPresentWithoutVersion_TreatedAsEfCore8()
    {
        await VerifyWithEfCoreAnalyzersAsync("true", """
            public class Sample
            {
                public void M(BlogContext db, string name)
                {
                    db.Blogs.FromSqlRaw($"SELECT * FROM Blogs WHERE Name = {name}");
                    db.Blogs.FromSqlRaw({|EFL3001:"SELECT * FROM Blogs WHERE Name = '" + name + "'"|});
                }
            }
            """);
    }

    private static Task VerifyWithEfCoreAnalyzersAsync(string version, string code)
    {
        var test = CreateTest(code);
        test.TestState.AnalyzerConfigFiles.Add(("/.globalconfig", $"is_global = true\nbuild_property.EfLintEfCoreAnalyzersVersion = {version}\n"));
        return test.RunAsync();
    }

    private static CSharpAnalyzerTest<RawSqlInjectionAnalyzer, DefaultVerifier> CreateTest(string code) =>
        new()
        {
            ReferenceAssemblies = EfLintTestResources.EfCore,
            TestCode = EfLintTestResources.WithModel(code),
        };

    private static Task VerifyAsync(string code)
    {
        var test = new CSharpAnalyzerTest<RawSqlInjectionAnalyzer, DefaultVerifier>
        {
            ReferenceAssemblies = EfLintTestResources.EfCore,
            TestCode = EfLintTestResources.WithModel(code),
        };

        return test.RunAsync();
    }
}
