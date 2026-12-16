using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using EfLint.Tests.TestInfrastructure;
using Xunit;

namespace EfLint.Tests.Integration;

/// <summary>
/// P1-6: the package is not on NuGet.org, so a bare <c>dotnet add package EfLint</c> in an
/// install section fails with NU1101 (or, worse, installs an unrelated package of the same
/// id). Every install command in every README must point at a local feed with
/// <c>--source</c>. Set <c>EFLINT_PUBLISHED=true</c> once the package is published to allow
/// the bare command.
/// </summary>
[Collection(PackedPackageCollection.Name)]
public class ReadmeInstallInstructionsTests
{
    public static TheoryData<string> Readmes => new()
    {
        "README.md",
        "README.pt-BR.md",
        "src/EfLint.Package/README.md",
    };

    [Theory]
    [MemberData(nameof(Readmes))]
    public void InstallSection_InstallsFromLocalSourceUntilPublished(string relativePath)
    {
        var path = Path.Combine(DotNetRunner.FindRepositoryRoot(), relativePath);
        var commands = GetInstallCodeLines(File.ReadAllText(path))
            .Where(line => Regex.IsMatch(line, @"\bdotnet\s+add\s+package\s+EfLint\b"))
            .ToList();

        Assert.True(commands.Count > 0, $"{relativePath} has no 'dotnet add package EfLint' command in its install section.");

        if (string.Equals(Environment.GetEnvironmentVariable("EFLINT_PUBLISHED"), "true", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        foreach (var command in commands)
        {
            Assert.True(
                command.Contains("--source", StringComparison.Ordinal),
                $"{relativePath}: '{command}' installs from NuGet.org, where EfLint is not published. Add --source <local feed>.");
        }
    }

    [Theory]
    [MemberData(nameof(Readmes))]
    public void InstallSection_DocumentsPackFromSourceAndEfLintEnabled(string relativePath)
    {
        var path = Path.Combine(DotNetRunner.FindRepositoryRoot(), relativePath);
        var text = File.ReadAllText(path);
        var lines = GetInstallCodeLines(text).ToList();

        Assert.Contains(lines, line => line.Contains("dotnet pack", StringComparison.Ordinal)
            && line.Contains("src/EfLint.Package/EfLint.Package.csproj", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("-p:EfLintEnabled=false", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Readmes))]
    public async Task LocalInstallCommands_AddThePackedVersion(string relativePath)
    {
        var root = DotNetRunner.FindRepositoryRoot();
        var lines = GetInstallCodeLines(File.ReadAllText(Path.Combine(root, relativePath))).ToArray();
        var workspace = PackedPackageHarness.CreateWorkspace("eflint-readme");
        Directory.CreateDirectory(workspace);
        try
        {
            var project = Path.Combine(workspace, "Consumer.csproj");
            await File.WriteAllTextAsync(project, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net8.0</TargetFramework>
                    <NuGetAudit>false</NuGetAudit>
                    <RestorePackagesPath>packages</RestorePackagesPath>
                    <RestoreConfigFile>NuGet.Config</RestoreConfigFile>
                  </PropertyGroup>
                </Project>
                """);
            File.Copy(DotNetRunner.OfflineNuGetConfig, Path.Combine(workspace, "NuGet.Config"));

            var original = await PackedPackageHarness.PackAsync(Path.Combine(workspace, "original"), root);
            var versionedPack = Assert.Single(lines, line => line.Contains("-p:VersionSuffix=", StringComparison.Ordinal));
            var suffix = versionedPack.Split("-p:VersionSuffix=")[1];
            var rebuilt = await PackedPackageHarness.PackAsync(workspace, root, suffix);

            foreach (var command in lines.Where(line => line.StartsWith("dotnet add package EfLint --source ", StringComparison.Ordinal)))
            {
                // Substitute the real local feed for the path placeholder. NuGet's
                // actual project reference proves the command installed that version.
                var args = command.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).ToArray();
                var specifiesVersion = args.Length == 7 && args[5] == "--version";
                args[4] = specifiesVersion ? rebuilt : original;
                var (exitCode, output) = await DotNetRunner.RunAsync(workspace, args);
                Assert.True(exitCode == 0, output);
                // NuGet uses VersionPrefix as the version of an unsuffixed SDK package.
                // https://learn.microsoft.com/nuget/reference/msbuild-targets#pack-target
                var expected = specifiesVersion ? args[6] : System.Xml.Linq.XDocument.Load(
                    Path.Combine(root, "src", "EfLint.Package", "EfLint.Package.csproj")).Descendants("VersionPrefix").Single().Value;
                var reference = System.Xml.Linq.XDocument.Load(project).Descendants("PackageReference").Single();
                Assert.Equal("EfLint", reference.Attribute("Include")?.Value);
                Assert.Equal(expected, reference.Attribute("Version")?.Value);
            }
        }
        finally
        {
            PackedPackageHarness.TryDeleteDirectory(workspace);
        }
    }

    /// <summary>The lines of the fenced code blocks under the install heading (up to the next level-2 heading).</summary>
    private static IEnumerable<string> GetInstallCodeLines(string markdown)
    {
        var inInstall = false;
        var inFence = false;
        foreach (var rawLine in markdown.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (!inFence && line.StartsWith("## ", StringComparison.Ordinal))
            {
                var title = line.Substring(3).Trim();
                inInstall = title.Equals("Install", StringComparison.OrdinalIgnoreCase)
                    || title.Equals("Instalação", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }

            if (inInstall && inFence)
            {
                yield return line.Trim();
            }
        }
    }
}
