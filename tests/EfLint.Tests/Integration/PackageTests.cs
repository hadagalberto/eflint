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
