using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using EfLint.Analyzers;
using EfLint.Tests.TestInfrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace EfLint.Tests.Security;

/// <summary>
/// P2-10 oracle: runs EF Core's own Microsoft.EntityFrameworkCore.Analyzers (the real
/// EF Core 8 package) next to EFL3001 configured the way the EfLint package
/// targets configure it for that version. Every raw-SQL injection shape must get exactly
/// one warning from the two analyzers together: no duplicates, no gaps. The expected
/// owner of each shape is not written down here; EF Core's analyzer decides it.
/// </summary>
public class EfCoreBuiltInAnalyzerOverlapTests
{
    private static readonly ConcurrentDictionary<string, ImmutableArray<DiagnosticAnalyzer>> EfAnalyzers = new();

    public static TheoryData<string, string> Shapes()
    {
        var data = new TheoryData<string, string>();
        var shapes = new[]
        {
            "db.Blogs.FromSqlRaw($\"SELECT * FROM Blogs WHERE Name = {name}\")",
            "db.Database.ExecuteSqlRaw($\"DELETE FROM Blogs WHERE Name = {name}\")",
            "db.Blogs.FromSqlRaw(\"SELECT * FROM Blogs WHERE Name = '\" + name + \"'\")",
            "db.Database.ExecuteSqlRaw(\"DELETE FROM Blogs WHERE Name = '\" + name + \"'\")",
            "db.Blogs.FromSqlRaw(string.Format(\"SELECT * FROM Blogs WHERE Name = '{0}'\", name))",
            "db.Blogs.FromSqlRaw(string.Concat(\"SELECT * FROM Blogs WHERE Name = '\", name, \"'\"))",
            "db.Blogs.FromSqlRaw(flag ? $\"SELECT * FROM Blogs WHERE Name = {name}\" : \"SELECT * FROM Blogs\")",

            // P1-1 review follow-up: holes not proven to hold a value (a column name, a CSV
            // list) get no EfLint fix; they must still get exactly one warning.
            "db.Blogs.FromSqlRaw($\"SELECT * FROM Blogs WHERE {name} = 7\")",
            "db.Blogs.FromSqlRaw(\"SELECT * FROM Blogs WHERE Id IN (\" + name + \")\")",
            "db.Blogs.FromSqlRaw(string.Format(\"SELECT * FROM Blogs WHERE 1=1 AND {0} > 5\", name))",
        };

        // EF Core 10's analyzer needs a newer Roslyn than this test project loads; the
        // EF Core 10 pairing is checked by a real build instead
        // (PackageTests.BuiltInOverlap_RealBuild_OneWarningPerShape).
        foreach (var version in new[] { "8.0.11" })
        {
            foreach (var shape in shapes)
            {
                data.Add(version, shape);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task EachInjectionShape_GetsExactlyOneWarning(string efCoreVersion, string call)
    {
        var source = EfLintTestResources.WithModel($$"""
            public class Sample
            {
                public void M(BlogContext db, string name, bool flag)
                {
                    {{call}};
                }
            }
            """);

        var references = await EfLintTestResources.EfCore.ResolveAsync(LanguageNames.CSharp, CancellationToken.None);
        var compilation = CSharpCompilation.Create(
            "Overlap",
            new[] { CSharpSyntaxTree.ParseText(source, path: "/0/Test0.cs") },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));

        var analyzers = (await GetEfCoreAnalyzersAsync(efCoreVersion)).Add(new RawSqlInjectionAnalyzer());
        var options = new AnalyzerOptions(
            ImmutableArray<AdditionalText>.Empty,
            new GlobalOptionsProvider(RawSqlInjectionAnalyzer.EfCoreAnalyzersVersionProperty, efCoreVersion));
        var diagnostics = await compilation.WithAnalyzers(analyzers, options).GetAnalyzerDiagnosticsAsync();

        Assert.DoesNotContain(diagnostics, d => d.Id == "AD0001");
        var injectionWarnings = diagnostics
            .Where(d => d.Id is "EFL3001" or "EF1002" or "EF1003")
            .Select(d => d.Id)
            .ToList();
        Assert.True(
            injectionWarnings.Count == 1,
            $"EF Core {efCoreVersion}, '{call}': expected exactly one of EFL3001/EF1002/EF1003, got [{string.Join(", ", injectionWarnings)}].");
    }

    private static async Task<ImmutableArray<DiagnosticAnalyzer>> GetEfCoreAnalyzersAsync(string version)
    {
        if (EfAnalyzers.TryGetValue(version, out var cached))
        {
            return cached;
        }

        // Resolving the package makes the testing library download it into the NuGet
        // global packages folder when it is not there yet.
        await ReferenceAssemblies.Net.Net80
            .AddPackages(ImmutableArray.Create(new PackageIdentity("Microsoft.EntityFrameworkCore.Analyzers", version)))
            .ResolveAsync(LanguageNames.CSharp, CancellationToken.None);

        var packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        if (string.IsNullOrEmpty(packages))
        {
            packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        }

        var path = Path.Combine(packages, "microsoft.entityframeworkcore.analyzers", version, "analyzers", "dotnet", "cs", "Microsoft.EntityFrameworkCore.Analyzers.dll");
        Assert.True(File.Exists(path), $"EF Core analyzer not found at {path}.");

        // One load context per version: both versions share the assembly name.
        var context = new AssemblyLoadContext("ef-analyzers-" + version);
        var assembly = context.LoadFromAssemblyPath(path);
        var analyzers = LoadableTypes(assembly)
            .Where(type => typeof(DiagnosticAnalyzer).IsAssignableFrom(type) && !type.IsAbstract)
            .Select(type => (DiagnosticAnalyzer)Activator.CreateInstance(type)!)
            .ToImmutableArray();
        Assert.Contains(analyzers, analyzer => analyzer.SupportedDiagnostics.Any(d => d.Id == "EF1002"));
        return EfAnalyzers.GetOrAdd(version, analyzers);
    }

    // Code-fix types reference Workspaces APIs newer than this test project's Roslyn;
    // only the analyzer types are needed.
    private static IEnumerable<Type> LoadableTypes(System.Reflection.Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (System.Reflection.ReflectionTypeLoadException exception)
        {
            return exception.Types.Where(type => type is not null)!;
        }
    }

    private sealed class GlobalOptionsProvider : AnalyzerConfigOptionsProvider
    {
        private readonly Options _options;

        public GlobalOptionsProvider(string key, string value)
        {
            _options = new Options(new Dictionary<string, string> { [key] = value });
        }

        public override AnalyzerConfigOptions GlobalOptions => _options;

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => _options;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => _options;

        private sealed class Options : AnalyzerConfigOptions
        {
            private readonly Dictionary<string, string> _values;

            public Options(Dictionary<string, string> values)
            {
                _values = values;
            }

            public override bool TryGetValue(string key, out string value) =>
                _values.TryGetValue(key, out value!);
        }
    }
}
