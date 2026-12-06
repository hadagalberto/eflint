using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using EfLint.Tests.TestInfrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace EfLint.Tests.Integration;

public class DocumentationExamplesTests
{
    private static readonly Lazy<Task<ImmutableArray<MetadataReference>>> References = new(() =>
        EfLintTestResources.EfCoreWithProxies.AddPackages(
            ImmutableArray.Create(new PackageIdentity("Npgsql.EntityFrameworkCore.PostgreSQL", "8.0.11")))
            .ResolveAsync(LanguageNames.CSharp, CancellationToken.None));

    private static readonly Lazy<DiagnosticAnalyzer[]> Analyzers = new(() => typeof(EfLintDiagnostics).Assembly
        .GetExportedTypes()
        .Where(type => typeof(DiagnosticAnalyzer).IsAssignableFrom(type))
        .Select(type => (DiagnosticAnalyzer)Activator.CreateInstance(type)!)
        .ToArray());

    public static TheoryData<string, string, bool> CSharpExamples()
    {
        var examples = new TheoryData<string, string, bool>();
        foreach (var name in RuleDocuments())
        {
            var section = string.Empty;
            foreach (Match match in Regex.Matches(File.ReadAllText(name), @"(?m)^## (?<section>[^\r\n]+)|^```csharp\r?\n(?<code>[\s\S]*?)^```"))
            {
                if (match.Groups["section"].Success)
                {
                    section = match.Groups["section"].Value;
                }
                else
                {
                    examples.Add(Path.GetFileNameWithoutExtension(name), match.Groups["code"].Value, section == "Bad");
                }
            }
        }

        return examples;
    }

    [Theory]
    [MemberData(nameof(CSharpExamples))]
    public async Task RuleExample_CompilesAndMatchesItsRule(string id, string code, bool hasDiagnostic)
    {
        var tree = CSharpSyntaxTree.ParseText(WrapExample(code));
        var compilation = CSharpCompilation.Create(id, new[] { tree }, await References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));
        Assert.Empty(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));

        var analyzer = Analyzers.Value.Single(candidate => candidate.SupportedDiagnostics.Any(rule => rule.Id == id));
        var diagnostics = await compilation.WithAnalyzers(ImmutableArray.Create(analyzer)).GetAnalyzerDiagnosticsAsync();
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == "AD0001");
        Assert.Equal(hasDiagnostic, diagnostics.Any(diagnostic => diagnostic.Id == id));
    }

    [Fact]
    public void EditorConfigExamples_ParseWithRoslyn()
    {
        var root = DotNetRunner.FindRepositoryRoot();
        var readmes = new[] { "README.md", "README.pt-BR.md", "src/EfLint.Package/README.md" }
            .Select(name => Path.Combine(root, name));
        foreach (var file in readmes.Concat(RuleDocuments()))
        {
            foreach (Match example in Regex.Matches(File.ReadAllText(file), @"(?m)^```ini\r?\n([\s\S]*?)^```"))
            {
                var block = example.Groups[1].Value;
                var configPath = Path.Combine(root, ".editorconfig");
                var config = AnalyzerConfig.Parse(block.StartsWith("[", StringComparison.Ordinal)
                    ? block : "[*.cs]\n" + block, configPath);
                var options = AnalyzerConfigSet.Create(ImmutableArray.Create(config))
                    .GetOptionsForSourcePath(Path.Combine(root, "Example.cs"));
                Assert.Empty(options.Diagnostics);

                // EditorConfig requires standalone comments and exact values for properties.
                // https://spec.editorconfig.org/#no-inline-comments
                foreach (Match setting in Regex.Matches(block, @"(?m)^(eflint\.[\w.]+)\s*=\s*(\w+)\b"))
                {
                    Assert.True(options.AnalyzerOptions.TryGetValue(setting.Groups[1].Value, out var value), file);
                    Assert.Equal(setting.Groups[2].Value, value);
                }

                foreach (Match setting in Regex.Matches(block, @"(?m)^dotnet_diagnostic\.(EFL\d+)\.severity\s*=\s*(error|warning)"))
                {
                    Assert.Equal(setting.Groups[2].Value == "error" ? ReportDiagnostic.Error : ReportDiagnostic.Warn,
                        options.TreeOptions[setting.Groups[1].Value]);
                }
            }
        }
    }

    private static string[] RuleDocuments() => Directory.GetFiles(
        Path.Combine(DotNetRunner.FindRepositoryRoot(), "docs", "rules"), "EFL*.md");

    private static string WrapExample(string code)
    {
        var members = Regex.IsMatch(code, @"(?m)^public ");
        return Model + "\npublic class Example\n{\n" + (members ? code : $$"""
            private readonly BlogContext _db = new();
            private static string Normalize(string value) => value.Trim();
            private readonly IEnumerable<Blog> blogs = Array.Empty<Blog>();
            private readonly int[] ids = { 1, 2 };

            public async Task Run(BlogContext db, BlogContext context,
                int id, int blogId, int pageIndex, int pageSize, string input, string search, string sortBy,
                IServiceCollection services, IDbContextFactory<BlogContext> factory, CancellationToken ct)
            {
                {{code}}
            }
            """) + "\n}\n";
    }

    private const string Model = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.EntityFrameworkCore;
        using Microsoft.Extensions.DependencyInjection;

        public class Blog
        {
            public int Id { get; set; }
            public string Name { get; set; } = "";
            public virtual ICollection<Post> Posts { get; } = new List<Post>();
            public virtual ICollection<Tag> Tags { get; } = new List<Tag>();
        }
        public class Post
        {
            public int Id { get; set; }
            public int BlogId { get; set; }
            public int Views { get; set; }
            public string Title { get; set; } = "";
        }
        public class Tag { public int Id { get; set; } }
        public class SelectedBlogId { public int Value { get; set; } }
        public class BlogContext : DbContext
        {
            public DbSet<Blog> Blogs => Set<Blog>();
            public DbSet<Post> Posts => Set<Post>();
            public DbSet<Post> StagingRows => Set<Post>();
            public DbSet<SelectedBlogId> SelectedBlogIds => Set<SelectedBlogId>();
        }
        """;
}
