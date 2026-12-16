using System.Threading.Tasks;
using EfLint.Analyzers;
using EfLint.Tests.TestInfrastructure;
using Xunit;

namespace EfLint.Tests.Correctness;

public class ClientEvaluationAnalyzerTests
{
    // SQLite maps Abs and Trim. Its EF provider does not translate Unicode normalization.
    // https://learn.microsoft.com/ef/core/providers/sqlite/functions
    [Theory]
    [InlineData("Math.Abs(b.Id) > 0")]
    [InlineData("b.Name.Trim() == name")]
    [InlineData("b.Name.{|EFL2003:Normalize|}() == name")]
    public Task CuratedBclMappings(string predicate) =>
        EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>($$"""
            public class Sample
            {
                public object M(BlogContext db, string name) => db.Blogs.Where(b => {{predicate}}).ToList();
            }
            """);

    // https://learn.microsoft.com/ef/core/querying/client-eval#unsupported-client-evaluation
    // The predicate consumes the projection in SQL. An unfiltered First can run
    // the same projection after selecting its row.
    [Theory]
    [InlineData("db.Blogs.Select(b => {|EFL2003:Normalize|}(b.Name)).First(name => name != null)")]
    [InlineData("db.Blogs.Select(b => Normalize(b.Name)).First()")]
    public Task TerminalOperatorUsesProjectionInPredicateOrReturnsIt(string query) =>
        EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>($$"""
            public class Sample
            {
                public string M(BlogContext db) => {{query}};
                private static string Normalize(string name) => name.Trim();
            }
            """);

    [Fact]
    public async Task UserMethod_InWhereLambda_Reports()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blogs = db.Blogs.Where(b => {|EFL2003:IsValid|}(b)).ToList();
                }

                private static bool IsValid(Blog b) => b.Id > 0;
            }
            """);
    }

    [Fact]
    public async Task UserMethod_InOrderByLambda_Reports()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blogs = db.Blogs.OrderBy(b => {|EFL2003:Normalize|}(b.Name)).ToList();
                }

                private static string Normalize(string value) => value.Trim();
            }
            """);
    }

    // Corrected per review finding EFL2003: EF Core evaluates the outermost final
    // projection on the client (Select(...).ToList() translates the query first and
    // projects afterwards), so a user method there is legal. The old assertion
    // encoded the false positive and is now a false-positive guard.
    [Fact]
    public async Task UserMethod_InFinalSelectProjection_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var names = db.Blogs.Select(b => Describe(b)).ToList();
                }

                private static string Describe(Blog b) => b.Name;
            }
            """);
    }

    // Hand-derived: Select is followed by Where, so its result is still composed into
    // SQL. Describe cannot be translated there -> one diagnostic on Describe.
    [Fact]
    public async Task UserMethod_InNonFinalSelect_Reports()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var names = db.Blogs.Select(b => {|EFL2003:Describe|}(b)).Where(name => name.Length > 0).ToList();
                }

                private static string Describe(Blog b) => b.Name;
            }
            """);
    }

    // Hand-derived: the projection is nested inside a Where lambda, so it is a
    // subquery projection rather than the outermost final one -> report Describe.
    [Fact]
    public async Task UserMethod_InSubquerySelect_Reports()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blogs = db.Blogs.Where(b => db.Blogs.Select(x => {|EFL2003:Describe|}(x)).Any()).ToList();
                }

                private static string Describe(Blog b) => b.Name;
            }
            """);
    }

    [Fact]
    public async Task UserMethod_InAnyLambda_Reports()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var any = db.Blogs.Any(b => {|EFL2003:IsValid|}(b));
                }

                private static bool IsValid(Blog b) => b.Id > 0;
            }
            """);
    }

    // P2-8: this test used to expect EFL2003. GetThreshold() does not depend on the row,
    // so EF Core's funcletizer evaluates it once on the client and sends the result as a
    // parameter; the query runs (ClientEvaluationRuntimeTests). It is no longer reported.
    [Fact]
    public async Task UserMethod_NestedInLambda_NoRowDependency_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blogs = db.Blogs.Where(b => b.Id > GetThreshold()).ToList();
                }

                private static int GetThreshold() => 5;
            }
            """);
    }

    [Fact]
    public async Task UserMethodOnCapturedVariableOnly_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>("""
            public class Sample
            {
                public void M(BlogContext db, string input)
                {
                    var blogs = db.Blogs.Where(b => b.Name == Normalize(input)).ToList();
                }

                private static string Normalize(string value) => value.Trim().ToUpperInvariant();
            }
            """);
    }

    [Fact]
    public async Task UserMethodOnConstant_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blogs = db.Blogs.Where(b => b.Name == Normalize("  hello ")).OrderBy(b => Weight(3)).ToList();
                }

                private static string Normalize(string value) => value.Trim();
                private static int Weight(int value) => value * 2;
            }
            """);
    }

    [Fact]
    public async Task InstanceUserMethodOnCapturedObject_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>("""
            public class Sample
            {
                private readonly Normalizer _normalizer = new();

                public void M(BlogContext db, string input)
                {
                    var blogs = db.Blogs.Where(b => b.Name == _normalizer.Normalize(input)).ToList();
                }
            }

            public class Normalizer
            {
                public string Normalize(string value) => value.Trim();
            }
            """);
    }

    // A parameter of a lambda that encloses the whole query is a captured value too.
    [Fact]
    public async Task UserMethodOnEnclosingNonQueryLambdaParameter_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>("""
            public class Sample
            {
                public void M(BlogContext db, List<string> inputs)
                {
                    var found = inputs.Select(input => db.Blogs.Count(b => b.Name == Normalize(input))).ToList();
                }

                private static string Normalize(string value) => value.Trim();
            }
            """);
    }

    [Fact]
    public async Task UserMethodOnLambdaParameterMember_Reports()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>("""
            public class Sample
            {
                public void M(BlogContext db, string input)
                {
                    var blogs = db.Blogs.Where(b => {|EFL2003:Normalize|}(b.Name) == input).ToList();
                }

                private static string Normalize(string value) => value.Trim();
            }
            """);
    }

    [Fact]
    public async Task UserMethodOnOuterLambdaParameterInSubquery_Reports()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blogs = db.Blogs.Where(b => db.Blogs.Any(other => other.Id != b.Id && other.Name == {|EFL2003:Normalize|}(b.Name))).ToList();
                }

                private static string Normalize(string value) => value.Trim();
            }
            """);
    }

    [Fact]
    public async Task UserMethodOnRowInsideNestedEnumerableLambda_Reports()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>("""
            public class Sample
            {
                public void M(BlogContext db, List<int> ids)
                {
                    var blogs = db.Blogs.Where(b => ids.Any(id => {|EFL2003:Matches|}(b, id))).ToList();
                }

                private static bool Matches(Blog b, int id) => b.Id == id;
            }
            """);
    }

    [Fact]
    public async Task UserMethodWithRowAndCapturedArguments_Reports()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>("""
            public class Sample
            {
                public void M(BlogContext db, string input)
                {
                    var blogs = db.Blogs.OrderBy(b => {|EFL2003:Distance|}(input, b.Name)).ToList();
                }

                private static int Distance(string a, string b) => a.Length - b.Length;
            }
            """);
    }

    [Fact]
    public async Task InstanceUserMethod_InLambda_Reports()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blogs = db.Blogs.Where(b => this.{|EFL2003:IsValid|}(b)).ToList();
                }

                private bool IsValid(Blog b) => b.Id > 0;
            }
            """);
    }

    [Fact]
    public async Task UserMethod_WithMultipleArguments_Reports()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blogs = db.Blogs.Where(b => {|EFL2003:IsValid|}(b, 1)).ToList();
                }

                private static bool IsValid(Blog b, int threshold) => b.Id > threshold;
            }
            """);
    }

    [Fact]
    public async Task TranslatableStringMethod_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blogs = db.Blogs.Where(b => b.Name.StartsWith("a")).ToList();
                }
            }
            """);
    }

    [Fact]
    public async Task TranslatableMathMethod_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blogs = db.Blogs.Where(b => System.Math.Abs(b.Id) > 1).ToList();
                }
            }
            """);
    }

    [Fact]
    public async Task DbFunctionMarkedMethod_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blogs = db.Blogs.Where(b => Normalize(b.Name) == "x").ToList();
                }

                [DbFunction("Normalize", "dbo")]
                private static string Normalize(string value) => value.Trim();
            }
            """);
    }

    [Fact]
    public async Task UserMethod_OutsideQuery_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var value = Normalize("abc");
                    var blogs = db.Blogs.Where(b => b.Name == value).ToList();
                }

                private static string Normalize(string value) => value.Trim();
            }
            """);
    }

    [Fact]
    public async Task UserMethod_InMemoryQuery_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>("""
            public class Sample
            {
                public void M()
                {
                    var items = new List<Blog>();
                    var blogs = items.Where(b => IsValid(b)).ToList();
                }

                private static bool IsValid(Blog b) => b.Id > 0;
            }
            """);
    }

    [Fact]
    public async Task EfFunctionsCall_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blogs = db.Blogs.Where(b => EF.Functions.Like(b.Name, "a%")).ToList();
                }
            }
            """);
    }

    [Fact]
    public async Task ToLowerCall_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<ClientEvaluationAnalyzer>("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blogs = db.Blogs.Where(b => b.Name.ToLower() == "a").ToList();
                }
            }
            """);
    }
}
