using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Threading.Tasks;
using EfLint.Tests.TestInfrastructure;
using Xunit;

namespace EfLint.Tests.Integration;

[Collection(PackedPackageCollection.Name)]
public class PackageTests
{
    [Fact]
    public async Task CodeFixProjectIncludesEachReleaseFileOnce()
    {
        var root = DotNetRunner.FindRepositoryRoot();
        var (exitCode, output) = await DotNetRunner.RunAsync(root, "msbuild",
            "src/EfLint.CodeFixes/EfLint.CodeFixes.csproj", "-getItem:AdditionalFiles");
        Assert.True(exitCode == 0, output);

        // The Roslyn analyzer build targets add the adjacent release files.
        // Two instances of an item cause the formatter workspace to load it twice.
        using var result = System.Text.Json.JsonDocument.Parse(output);
        var files = result.RootElement.GetProperty("Items").GetProperty("AdditionalFiles")
            .EnumerateArray().Select(item => item.GetProperty("Identity").GetString()).ToArray();
        Assert.Single(files, file => file == "AnalyzerReleases.Shipped.md");
        Assert.Single(files, file => file == "AnalyzerReleases.Unshipped.md");
    }

    [Fact]
    public async Task Pack_ProducesAnalyzerPackageWithExpectedLayout()
    {
        var repositoryRoot = DotNetRunner.FindRepositoryRoot();
        var workspace = PackedPackageHarness.CreateWorkspace("eflint-package-tests");
        try
        {
            var packageDirectory = await PackedPackageHarness.PackAsync(workspace, repositoryRoot);
            var packagePath = Directory.GetFiles(packageDirectory, "*.nupkg").Single();

            using (var archive = ZipFile.OpenRead(packagePath))
            {
                var entries = archive.Entries.Select(entry => entry.FullName).ToHashSet(StringComparer.Ordinal);

                Assert.Contains("analyzers/dotnet/cs/EfLint.dll", entries);
                Assert.Contains("analyzers/dotnet/cs/EfLint.CodeFixes.dll", entries);
                Assert.Contains("build/EfLint.props", entries);
                Assert.Contains("README.md", entries);
                Assert.Contains("EfLint.nuspec", entries);
            }

            var shippedAnalyzer = Path.Combine(repositoryRoot, "src", "EfLint", "bin", "Release", "netstandard2.0", "EfLint.dll");
            using (var archive = ZipFile.OpenRead(packagePath))
            {
                var entry = archive.GetEntry("analyzers/dotnet/cs/EfLint.dll");
                Assert.NotNull(entry);
                using var stream = entry!.Open();
                using var memory = new MemoryStream();
                await stream.CopyToAsync(memory);
                Assert.True(
                    memory.ToArray().SequenceEqual(File.ReadAllBytes(shippedAnalyzer)),
                    "The packed analyzer DLL is stale: rebuild before packing.");
            }

            await AssertPackageCanBeConsumedAsync(workspace, packagePath);
        }
        finally
        {
            if (Directory.Exists(workspace))
            {
                Directory.Delete(workspace, recursive: true);
            }
        }
    }

    /// <summary>
    /// P1-5: an analyzer compiled against a newer Roslyn than the host compiler is not
    /// loaded (warning CS8032), which silently disables every rule. The .NET 8 SDK line
    /// starts at 8.0.100, which ships Roslyn 4.8, so no Microsoft.CodeAnalysis reference
    /// of the packed DLLs may exceed 4.8.0.0.
    /// </summary>
    [Fact]
    public async Task AnalyzerReferencesRoslynAtMost_4_8()
    {
        var packagePath = await PackedPackageHarness.GetSharedPackageAsync();
        var ceiling = new Version(4, 8, 0, 0);

        using var archive = ZipFile.OpenRead(packagePath);
        foreach (var entryName in new[] { "analyzers/dotnet/cs/EfLint.dll", "analyzers/dotnet/cs/EfLint.CodeFixes.dll" })
        {
            var entry = archive.GetEntry(entryName);
            Assert.NotNull(entry);
            using var stream = entry!.Open();
            using var memory = new MemoryStream();
            await stream.CopyToAsync(memory);
            memory.Position = 0;

            using var peReader = new PEReader(memory);
            var metadata = peReader.GetMetadataReader();
            var roslynReferences = metadata.AssemblyReferences
                .Select(handle => metadata.GetAssemblyReference(handle))
                .Select(reference => (Name: metadata.GetString(reference.Name), reference.Version))
                .Where(reference => reference.Name.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal))
                .ToList();

            Assert.NotEmpty(roslynReferences);
            foreach (var (name, version) in roslynReferences)
            {
                Assert.True(
                    version <= ceiling,
                    $"{entryName} references {name} {version}; the .NET 8.0.100 SDK only loads analyzers built against Roslyn <= {ceiling}.");
            }
        }
    }

    /// <summary>
    /// P1-6: the package carries the metadata nuget.org shows (project URL, release notes,
    /// icon) and the build targets that implement <c>EfLintEnabled</c>.
    /// </summary>
    [Fact]
    public async Task Nuspec_HasProjectUrlReleaseNotesIconAndTargets()
    {
        var packagePath = await PackedPackageHarness.GetSharedPackageAsync();
        using var archive = ZipFile.OpenRead(packagePath);
        var entries = archive.Entries.Select(entry => entry.FullName).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("icon.png", entries);
        Assert.Contains("build/EfLint.props", entries);
        Assert.Contains("build/EfLint.targets", entries);

        var nuspecEntry = archive.GetEntry("EfLint.nuspec");
        Assert.NotNull(nuspecEntry);
        using var reader = new StreamReader(nuspecEntry!.Open());
        var nuspec = System.Xml.Linq.XDocument.Parse(await reader.ReadToEndAsync());
        var metadata = nuspec.Root!.Elements().Single(element => element.Name.LocalName == "metadata");
        string? Value(string name) => metadata.Elements().SingleOrDefault(element => element.Name.LocalName == name)?.Value;

        Assert.Equal("https://github.com/hadagalberto/eflint", Value("projectUrl"));
        Assert.Contains("CHANGELOG.md", Value("releaseNotes") ?? string.Empty);
        Assert.Equal("icon.png", Value("icon"));
        Assert.Equal("true", Value("developmentDependency"));
    }

    /// <summary>
    /// P1-6: a real <c>dotnet build</c> of a consumer project that installs the packed
    /// package. With the defaults the EfLint diagnostics appear in the build output; with
    /// <c>-p:EfLintEnabled=false</c> the analyzers are removed from the compilation and none
    /// of them appear. The compiler's own output is the oracle.
    /// </summary>
    [Fact]
    public async Task EfLintEnabledFalse_DisablesAnalyzers()
    {
        var packagePath = await PackedPackageHarness.GetSharedPackageAsync();
        var workspace = PackedPackageHarness.CreateWorkspace("eflint-enabled-tests");
        try
        {
            const string program = """
                using Microsoft.EntityFrameworkCore;

                public class Post { public int Id { get; set; } public string Name { get; set; } = ""; }

                public class BlogContext : DbContext
                {
                    public DbSet<Post> Posts => Set<Post>();
                }

                public static class Queries
                {
                    public static object Query(BlogContext db, string search) =>
                        db.Posts.FromSqlRaw("SELECT * FROM Posts WHERE Name = '" + search + "'");
                }
                """;

            var (enabledExit, enabledOutput) = await PackedPackageHarness.BuildConsumerProjectAsync(
                workspace, "enabled", packagePath, program);
            Assert.True(enabledExit == 0, Tail(enabledOutput));
            Assert.Contains("EFL3001", enabledOutput);

            var (disabledExit, disabledOutput) = await PackedPackageHarness.BuildConsumerProjectAsync(
                workspace, "disabled", packagePath, program, "-p:EfLintEnabled=false");
            Assert.True(disabledExit == 0, Tail(disabledOutput));
            Assert.DoesNotMatch(@"EFL\d{4}", disabledOutput);
            Assert.DoesNotContain("CS8032", disabledOutput);
        }
        finally
        {
            PackedPackageHarness.TryDeleteDirectory(workspace);
        }
    }

    /// <summary>
    /// P2-10: a real build of a consumer project with EF Core's own analyzer (EF Core 8 on
    /// net8.0 and EF Core 10 on net10.0) and the packed EfLint package. The package targets
    /// detect Microsoft.EntityFrameworkCore.Analyzers and its version; every injection shape
    /// must then get exactly one warning between EF1002/EF1003 and EFL3001.
    /// </summary>
    [Theory]
    [InlineData("net8.0", "8.0.11")]
    [InlineData("net10.0", "10.0.15")]
    public async Task BuiltInOverlap_RealBuild_OneWarningPerShape(string targetFramework, string efCoreVersion)
    {
        var packagePath = await PackedPackageHarness.GetSharedPackageAsync();
        var workspace = PackedPackageHarness.CreateWorkspace("eflint-overlap-tests");
        try
        {
            // One shape per line so each warning maps back to its shape by line number.
            const string program = """
                using Microsoft.EntityFrameworkCore;

                public class Post { public int Id { get; set; } public string Name { get; set; } = ""; }

                public class BlogContext : DbContext
                {
                    public DbSet<Post> Posts => Set<Post>();
                }

                public static class Queries
                {
                    public static void Run(BlogContext db, string name, bool flag)
                    {
                        db.Posts.FromSqlRaw($"SELECT * FROM Posts WHERE Name = {name}");
                        db.Database.ExecuteSqlRaw("DELETE FROM Posts WHERE Name = '" + name + "'");
                        db.Posts.FromSqlRaw(string.Format("SELECT * FROM Posts WHERE Name = '{0}'", name));
                        db.Posts.FromSqlRaw(flag ? $"SELECT * FROM Posts WHERE Name = {name}" : "SELECT * FROM Posts");
                    }
                }
                """;
            var firstShapeLine = 14;
            var shapeCount = 4;

            var (exitCode, output) = await PackedPackageHarness.BuildConsumerProjectAsync(
                workspace, "overlap", packagePath, program, targetFramework, efCoreVersion, noWarn: "CS1591");
            Assert.True(exitCode == 0, Tail(output));

            var warnings = System.Text.RegularExpressions.Regex.Matches(output, @"Program\.cs\((\d+),\d+\): warning (EFL3001|EF1002|EF1003)")
                .Select(match => (Line: int.Parse(match.Groups[1].Value), Id: match.Groups[2].Value))
                .Distinct()
                .ToList();

            for (var line = firstShapeLine; line < firstShapeLine + shapeCount; line++)
            {
                var ids = warnings.Where(warning => warning.Line == line).Select(warning => warning.Id).ToList();
                Assert.True(
                    ids.Count == 1,
                    $"EF Core {efCoreVersion}, line {line}: expected exactly one injection warning, got [{string.Join(", ", ids)}].\n{Tail(output)}");
            }

            // The concatenation belongs to EFL3001 on EF Core 8 and to EF1003 on EF Core 10.
            var concatenationOwner = efCoreVersion.StartsWith("10.", StringComparison.Ordinal) ? "EF1003" : "EFL3001";
            Assert.Contains((firstShapeLine + 1, concatenationOwner), warnings);
            Assert.Contains((firstShapeLine, "EF1002"), warnings);
            Assert.Contains((firstShapeLine + 2, "EFL3001"), warnings);
        }
        finally
        {
            PackedPackageHarness.TryDeleteDirectory(workspace);
        }
    }

    /// <summary>
    /// P3-12 finding: C# 14 (the default for net10.0) binds <c>array.Contains(value)</c> to
    /// <c>MemoryExtensions.Contains</c> through the new implicit span conversion instead of
    /// <c>Enumerable.Contains</c>. The real compiler decides the binding here, so EFL1009 is
    /// checked on both language versions with a real build.
    /// </summary>
    [Theory]
    [InlineData("net8.0", "8.0.11")]
    [InlineData("net10.0", "10.0.15")]
    public async Task LargeContains_RealBuild_ReportedOnEveryLanguageVersion(string targetFramework, string efCoreVersion)
    {
        var packagePath = await PackedPackageHarness.GetSharedPackageAsync();
        var workspace = PackedPackageHarness.CreateWorkspace("eflint-contains-tests");
        try
        {
            const string program = """
                using System.Collections.Generic;
                using System.Linq;
                using Microsoft.EntityFrameworkCore;

                public class Post { public int Id { get; set; } }

                public class BlogContext : DbContext
                {
                    public DbSet<Post> Posts => Set<Post>();
                }

                public static class Queries
                {
                    public static List<Post> ByArray(BlogContext db, int[] ids) =>
                        db.Posts.AsNoTracking().Where(p => ids.Contains(p.Id)).ToList();

                    public static List<Post> ByList(BlogContext db, List<int> ids) =>
                        db.Posts.AsNoTracking().Where(p => ids.Contains(p.Id)).ToList();
                }
                """;

            // EFL1009 defaults to Info, which the build log does not show; raise it to a warning.
            // A global config applies by key, not by path: on macOS the temp folder is a
            // symlink (/var -> /private/var), and an .editorconfig [*.cs] section did not match
            // the source paths the compiler saw.
            var projectDirectory = Path.Combine(workspace, "contains");
            Directory.CreateDirectory(projectDirectory);
            await File.WriteAllTextAsync(
                Path.Combine(projectDirectory, ".globalconfig"),
                "is_global = true\ndotnet_diagnostic.EFL1009.severity = warning\n");

            var (exitCode, output) = await PackedPackageHarness.BuildConsumerProjectAsync(
                workspace, "contains", packagePath, program, targetFramework, efCoreVersion, noWarn: "CS1591");
            Assert.True(exitCode == 0, Tail(output));

            var lines = System.Text.RegularExpressions.Regex.Matches(output, @"Program\.cs\((\d+),\d+\): warning EFL1009")
                .Select(match => int.Parse(match.Groups[1].Value))
                .Distinct()
                .OrderBy(line => line)
                .ToList();
            Assert.True(lines.SequenceEqual(new[] { 15, 18 }), $"{targetFramework}: EFL1009 on lines [{string.Join(", ", lines)}], expected [15, 18].\n{Tail(output)}");
        }
        finally
        {
            PackedPackageHarness.TryDeleteDirectory(workspace);
        }
    }

    private static string Tail(string output) =>
        output.Length <= 4000 ? output : output.Substring(output.Length - 4000);

    private static async Task AssertPackageCanBeConsumedAsync(string workspace, string packagePath)
    {
        var output = await PackedPackageHarness.CompileWithPackedAnalyzerAsync(
            workspace,
            "consumer",
            packagePath,
            new Dictionary<string, string>
            {
                ["Sample.cs"] = """
                    using Microsoft.EntityFrameworkCore;

                    public class Post { public int Id { get; set; } }

                    public class BlogContext : DbContext
                    {
                        public DbSet<Post> Posts => Set<Post>();
                    }

                    public static class Sample
                    {
                        public static void Main() { }

                        public static void Query(BlogContext db, string search)
                        {
                            db.Posts.FromSqlRaw($"SELECT * FROM Posts WHERE Name = {search}");
                        }
                    }
                    """,
            });

        Assert.Contains("EFL3001", output);
    }
}
