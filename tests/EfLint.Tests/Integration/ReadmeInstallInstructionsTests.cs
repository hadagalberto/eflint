using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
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
