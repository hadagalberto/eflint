using System;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EfLint.Tests.TestInfrastructure;

internal static class DotNetRunner
{
    internal const int OutputLimit = 64 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    public static string OfflineNuGetConfig { get; } = Path.Combine(
        FindRepositoryRoot(), "tests", "EfLint.Tests", "TestInfrastructure", "Offline.NuGet.Config");

    public static string PackageRoot { get; } = typeof(DotNetRunner).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().Single(attribute => attribute.Key == "NuGetPackageRoot").Value!;

    public static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "EfLint.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate the repository root (EfLint.sln).");
    }

    public static async Task<(int ExitCode, string Output)> RunAsync(string workingDirectory, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        // Tests match tool output (diagnostic ids, "error CS"); keep it in English on
        // machines whose UI culture would otherwise localize the SDK messages.
        startInfo.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        startInfo.Environment["DOTNET_NOLOGO"] = "1";
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
        startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        startInfo.Environment["NUGET_PACKAGES"] = PackageRoot;
        startInfo.Environment["NUGET_CERT_REVOCATION_MODE"] = "offline";

        // `dotnet test` exports the MSBuild location of the SDK that runs the tests
        // (MSBuildExtensionsPath, MSBuildSDKsPath, MSBUILD_EXE_PATH, ...). Inherited by a
        // child build, they pin it to that SDK even where global.json or the target
        // framework asks for another one, and mixing SDK task assemblies fails builds.
        foreach (var key in startInfo.Environment.Keys.ToList())
        {
            if (key.StartsWith("MSBuild", StringComparison.OrdinalIgnoreCase)
                || key.Equals("DOTNET_HOST_PATH", StringComparison.OrdinalIgnoreCase))
            {
                startInfo.Environment.Remove(key);
            }
        }

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (arguments[0] is "build" or "restore" or "pack")
        {
            startInfo.ArgumentList.Add("-p:NuGetAudit=false");
            startInfo.ArgumentList.Add("-p:UseSharedCompilation=false");
            startInfo.ArgumentList.Add("-m:1");
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start dotnet.");

        using var deadline = new CancellationTokenSource(Timeout);
        var stdout = ReadBoundedOutputAsync(process.StandardOutput, deadline.Token);
        var stderr = ReadBoundedOutputAsync(process.StandardError, deadline.Token);
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(deadline.Token), stdout, stderr);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
            }

            throw new TimeoutException($"dotnet {arguments[0]} exceeded {Timeout}.");
        }

        return (process.ExitCode, await stdout + Environment.NewLine + await stderr);
    }

    internal static async Task<string> ReadBoundedOutputAsync(TextReader reader, CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        var output = new StringBuilder();
        var truncated = false;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
        {
            var retained = Math.Min(OutputLimit - output.Length, count);
            output.Append(buffer, 0, retained);
            truncated |= retained < count;
        }

        if (truncated)
        {
            output.AppendLine().Append("[output truncated]");
        }

        return output.ToString();
    }
}
