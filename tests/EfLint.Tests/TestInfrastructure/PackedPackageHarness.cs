using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace EfLint.Tests.TestInfrastructure;

/// <summary>
/// Compiles a consumer with the analyzer DLLs extracted from the nupkg that was
/// just packed. The compiler is invoked directly (<c>dotnet exec csc.dll</c>) with
/// the real EF Core 8 reference assemblies, exactly like a <c>dotnet build</c>
/// would pass <c>/analyzer:</c> to csc — but without nested MSBuild/NuGet restores
/// that can stall on shared build agents.
/// </summary>
internal static class PackedPackageHarness
{
    private const string AnalyzerEntry = "analyzers/dotnet/cs/EfLint.dll";
    private const string CodeFixesEntry = "analyzers/dotnet/cs/EfLint.CodeFixes.dll";

    private static readonly Lazy<Task<string>> SharedPackage = new(PackSharedAsync);
    // The references resolve offline from the test project's restored packages. That restore
    // pins SQLitePCLRaw.bundle_e_sqlite3 to the patched 2.1.12 (tests/EfLint.Tests/Directory.Build.targets),
    // so the 2.1.6 that EF Core Sqlite 8.0.11 asks for is not in a clean package cache: name the
    // pinned version here too, or the resolver fails with "Unable to resolve dependency".
    private static readonly Lazy<Task<ImmutableArray<MetadataReference>>> ConsumerReferences = new(() =>
        EfLintTestResources.EfCore.AddPackages(ImmutableArray.Create(
                new PackageIdentity("Microsoft.EntityFrameworkCore.Sqlite", "8.0.11"),
                new PackageIdentity("SQLitePCLRaw.bundle_e_sqlite3", "2.1.12")))
            .ResolveAsync(LanguageNames.CSharp, CancellationToken.None));

    /// <summary>
    /// Packs the repository once per test run and returns the path of the nupkg. Tests
    /// that only inspect or consume the package share it instead of packing again.
    /// </summary>
    public static Task<string> GetSharedPackageAsync() => SharedPackage.Value;

    private static async Task<string> PackSharedAsync()
    {
        // A unique prerelease version: a consumer restore can never pick up a stale EfLint
        // package that an earlier run (or a developer) left in a NuGet cache.
        var workspace = CreateWorkspace("eflint-shared-package");
        var directory = await PackAsync(
            workspace,
            DotNetRunner.FindRepositoryRoot(),
            "test" + Guid.NewGuid().ToString("N").Substring(0, 12)).ConfigureAwait(false);
        return Directory.GetFiles(directory, "*.nupkg").Single();
    }

    /// <summary>The package version encoded in a nupkg file name such as EfLint.0.1.0-test1.nupkg.</summary>
    public static string GetPackageVersion(string packagePath) =>
        Path.GetFileNameWithoutExtension(packagePath).Substring("EfLint.".Length);

    /// <summary>
    /// Creates a real SDK-style consumer project that references the packed EfLint package
    /// from a local folder feed and runs <c>dotnet build</c> on it. Packages restore into an
    /// isolated folder, with dependencies staged by the solution restore as a fallback.
    /// </summary>
    public static Task<(int ExitCode, string Output)> BuildConsumerProjectAsync(
        string workspace,
        string name,
        string packagePath,
        string programSource,
        params string[] buildArguments) =>
        BuildConsumerProjectAsync(workspace, name, packagePath, programSource, "net8.0", "8.0.11", "EF1002", buildArguments);

    public static async Task<(int ExitCode, string Output)> BuildConsumerProjectAsync(
        string workspace,
        string name,
        string packagePath,
        string programSource,
        string targetFramework,
        string efCoreVersion,
        string noWarn,
        params string[] buildArguments)
    {
        var directory = Path.Combine(workspace, name);
        Directory.CreateDirectory(directory);

        var feed = Path.GetDirectoryName(packagePath)!;
        var config = Path.Combine(directory, "nuget.config");
        var settings = System.Xml.Linq.XDocument.Load(DotNetRunner.OfflineNuGetConfig);
        settings.Root!.Element("packageSources")!.Add(new System.Xml.Linq.XElement("add",
            new System.Xml.Linq.XAttribute("key", "eflint-local"),
            new System.Xml.Linq.XAttribute("value", feed)));
        settings.Save(config);

        var sdkVersion = targetFramework == "net10.0" ? "10.0.100" : "8.0.100";
        await File.WriteAllTextAsync(Path.Combine(directory, "global.json"),
            $$"""{"sdk":{"version":"{{sdkVersion}}","rollForward":"latestFeature"} }""").ConfigureAwait(false);

        await File.WriteAllTextAsync(Path.Combine(directory, "Consumer.csproj"), $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Library</OutputType>
                <TargetFramework>{{targetFramework}}</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <NoWarn>$(NoWarn);{{noWarn}}</NoWarn>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="EfLint" Version="{{GetPackageVersion(packagePath)}}" PrivateAssets="all" />
                <PackageReference Include="Microsoft.EntityFrameworkCore.Relational" Version="{{efCoreVersion}}" />
              </ItemGroup>
            </Project>
            """).ConfigureAwait(false);

        await File.WriteAllTextAsync(Path.Combine(directory, "Program.cs"), programSource).ConfigureAwait(false);

        var arguments = new List<string>
        {
            "build",
            Path.Combine(directory, "Consumer.csproj"),
            "--nologo",
            "-v:m",
            "-p:ImportDirectoryBuildProps=false",
            "-p:RestoreConfigFile=" + config,
            "-p:RestorePackagesPath=" + Path.Combine(workspace, "restored-packages"),
            "-p:RestoreAdditionalProjectFallbackFolders=" + DotNetRunner.PackageRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
        };

        arguments.AddRange(buildArguments);
        return await DotNetRunner.RunAsync(directory, arguments.ToArray()).ConfigureAwait(false);
    }

    public static async Task<string> PackAsync(string workspace, string repositoryRoot, string? versionSuffix = null)
    {
        var packageDirectory = Path.Combine(workspace, "packages");
        Directory.CreateDirectory(packageDirectory);

        var (exitCode, output) = await DotNetRunner.RunAsync(
            repositoryRoot,
            "pack",
            "src/EfLint.Package/EfLint.Package.csproj",
            "-c",
            "Release",
            "-o",
            packageDirectory,
            "--nologo",
            "-v:m",
            "-p:RestoreConfigFile=" + DotNetRunner.OfflineNuGetConfig,
            "-p:VersionSuffix=" + (versionSuffix ?? string.Empty)).ConfigureAwait(false);

        Assert.True(exitCode == 0, $"dotnet pack failed:\n{output}");
        Assert.Single(Directory.GetFiles(packageDirectory, "*.nupkg"));
        return packageDirectory;
    }

    public static async Task<string> CompileWithPackedAnalyzerAsync(
        string workspace,
        string name,
        string packagePath,
        IReadOnlyDictionary<string, string> sources)
    {
        var directory = Path.Combine(workspace, name);
        Directory.CreateDirectory(directory);

        var analyzerDirectory = Path.Combine(directory, "analyzers");
        Directory.CreateDirectory(analyzerDirectory);
        using (var archive = ZipFile.OpenRead(packagePath))
        {
            foreach (var entryName in new[] { AnalyzerEntry, CodeFixesEntry })
            {
                var entry = archive.GetEntry(entryName);
                Assert.NotNull(entry);
                entry!.ExtractToFile(Path.Combine(analyzerDirectory, Path.GetFileName(entryName)), overwrite: true);
            }
        }

        var editorConfig = Path.Combine(directory, ".editorconfig");
        await File.WriteAllTextAsync(editorConfig, EditorConfig).ConfigureAwait(false);

        var globalUsings = Path.Combine(directory, "GlobalUsings.g.cs");
        await File.WriteAllTextAsync(globalUsings, GlobalUsings).ConfigureAwait(false);

        var sourcePaths = new List<string> { globalUsings };
        foreach (var source in sources)
        {
            var path = Path.Combine(directory, source.Key);
            await File.WriteAllTextAsync(path, source.Value).ConfigureAwait(false);
            sourcePaths.Add(path);
        }

        var arguments = new List<string>
        {
            "exec",
            FindCsc(),
            "/noconfig",
            "/nostdlib+",
            "/target:exe",
            "/langversion:12",
            "/nullable:enable",
            "/out:" + Path.Combine(directory, "Consumer.dll"),
        };

        arguments.AddRange((await ConsumerReferences.Value.ConfigureAwait(false)).Select(reference => "/reference:" + reference.Display));
        arguments.Add("/analyzer:" + Path.Combine(analyzerDirectory, "EfLint.dll"));
        arguments.Add("/analyzer:" + Path.Combine(analyzerDirectory, "EfLint.CodeFixes.dll"));
        arguments.Add("/analyzerconfig:" + editorConfig);
        arguments.AddRange(sourcePaths);

        var (exitCode, output) = await DotNetRunner.RunAsync(directory, arguments.ToArray()).ConfigureAwait(false);
        Assert.True(exitCode == 0, $"csc failed for '{name}':\n{output}");
        Assert.DoesNotContain(": error CS", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AD0001", output, StringComparison.OrdinalIgnoreCase);
        return output;
    }

    public static string CreateWorkspace(string prefix) =>
        Path.Combine(DotNetRunner.FindRepositoryRoot(), "artifacts", "test-workspaces", $"{prefix}-{Guid.NewGuid():N}");

    /// <summary>Best-effort cleanup: build servers may still hold files open on Windows.</summary>
    public static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private const string GlobalUsings = """
        global using System;
        global using System.Collections.Generic;
        global using System.Linq;
        global using System.Threading;
        global using System.Threading.Tasks;
        """;

    private const string EditorConfig = """
        root = true

        [*.cs]
        dotnet_diagnostic.EFL1001.severity = warning
        dotnet_diagnostic.EFL1002.severity = warning
        dotnet_diagnostic.EFL1003.severity = warning
        dotnet_diagnostic.EFL1004.severity = warning
        dotnet_diagnostic.EFL1005.severity = warning
        dotnet_diagnostic.EFL1006.severity = warning
        dotnet_diagnostic.EFL1007.severity = warning
        dotnet_diagnostic.EFL1008.severity = warning
        dotnet_diagnostic.EFL1009.severity = warning
        dotnet_diagnostic.EFL1010.severity = warning
        dotnet_diagnostic.EFL2001.severity = warning
        dotnet_diagnostic.EFL2002.severity = warning
        dotnet_diagnostic.EFL2003.severity = warning
        dotnet_diagnostic.EFL2004.severity = warning
        dotnet_diagnostic.EFL2005.severity = warning
        dotnet_diagnostic.EFL2006.severity = warning
        dotnet_diagnostic.EFL2007.severity = warning
        dotnet_diagnostic.EFL2008.severity = warning
        dotnet_diagnostic.EFL2009.severity = warning
        dotnet_diagnostic.EFL2010.severity = warning
        dotnet_diagnostic.EFL3001.severity = warning
        dotnet_diagnostic.EFL3002.severity = warning
        dotnet_diagnostic.EFL3003.severity = warning
        """;

    private static string FindDotNetRoot()
    {
        var runtime = RuntimeEnvironment.GetRuntimeDirectory();
        return Path.GetFullPath(Path.Combine(runtime, "..", "..", ".."));
    }

    private static string FindCsc()
    {
        var sdkRoot = Path.Combine(FindDotNetRoot(), "sdk");
        var sdk = Directory.GetDirectories(sdkRoot)
            .Where(path => File.Exists(Path.Combine(path, "Roslyn", "bincore", "csc.dll")))
            .OrderByDescending(path => Path.GetFileName(path), StringComparer.Ordinal)
            .FirstOrDefault(path => Path.GetFileName(path).StartsWith("8.", StringComparison.Ordinal))
            ?? Directory.GetDirectories(sdkRoot)
                .Where(path => File.Exists(Path.Combine(path, "Roslyn", "bincore", "csc.dll")))
                .OrderByDescending(path => path, StringComparer.Ordinal)
                .First();
        return Path.Combine(sdk, "Roslyn", "bincore", "csc.dll");
    }

}
