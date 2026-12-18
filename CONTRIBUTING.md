# Contributing

## Prerequisites

- .NET 8 SDK (see `global.json`)
- .NET 10 SDK for the EF Core 10 consumer tests
- Git

## Workflow

1. Create a branch from `main`.
2. Implement the rule and its code fix (when applicable).
3. Add at least six positive and six negative tests using
   `Microsoft.CodeAnalysis.Testing` with the real EF Core reference assemblies, plus
   before/after tests for every code fix (including Fix All).
4. Update `docs/rules/EFLxxxx.md`, `AnalyzerReleases.Unshipped.md` and the README table.
5. Verify EF Core API names against the referenced assemblies before using them.
6. Run:

   ```shell
   dotnet build -warnaserror
   dotnet test
   ```

No stubs, TODOs, `NotImplementedException` or skipped tests. The one exception is a wall-clock
budget: a test that asserts elapsed time uses `[PerfFact]` with `[Trait("Category", "Perf")]`
and is skipped unless `EFLINT_PERF=1`, because the same code can miss a budget on a loaded
machine. Keep the deterministic part of such a scenario (for example how many diagnostics
each rule reports) in an ordinary `[Fact]`. Run the timing tests alone, on an idle machine:

```shell
EFLINT_PERF=1 dotnet test --filter Category=Perf
```

Never weaken a test to make a build green — fix the root cause. Do not publish packages by hand:
the package reaches NuGet.org only through the release workflow (`.github/workflows/release.yml`),
when a `v*` tag matching `VersionPrefix` is pushed.

## Line endings

Sources are normalized to LF by `.gitattributes`. Code fixes must preserve the document's own
end-of-line style: never emit a hard-coded `\n` or `\r\n`. The shared verification helpers in
`tests/EfLint.Tests/TestInfrastructure/EfLintTestResources.cs` run every code-fix test against
both LF and CRLF sources — use those helpers instead of constructing `CSharpCodeFixTest`
directly, so a fix that breaks one line-ending style is caught on any platform.

## Sample project

`samples/EfLint.Sample` must keep triggering every rule. It is intentionally left out of the
solution's `Build.0` entries and lists every EFL id in `WarningsNotAsErrors` so a direct
`-warnaserror` build keeps its diagnostics as warnings. `SampleWarningConfigurationTests`
generates the expected list from `EfLintDiagnostics` descriptors and fails when a new rule is
missing from the project file. `SampleIntegrationTests` builds the sample with and without
`-warnaserror` and asserts the exact diagnostic list. When adding a rule, add a violating method
to the sample and extend that list.

## Consumer smoke test

`tests/consumer-smoke/run.sh` checks the package the way a user installs it. It creates a
fresh `dotnet new console` project, adds the packed `EfLint` package with
`dotnet add package --source`, and copies in the sample's `Program.cs` together with
`tests/consumer-smoke/Repository.cs`. It then builds and asserts that every EFL rule is
reported, applies the code fixes with `dotnet format analyzers`, and rebuilds with zero
`error CS`. CI runs it on SDK 8.0.100 with EF Core 8, on SDK 8 with EF Core 9, and on SDK 10
(net10.0, C# 14) with EF Core 10. `dotnet format` itself runs on the newest installed SDK,
because the one in SDK 8.0.100 cannot locate the dotnet CLI on Linux. To run it locally, use a work directory outside the
repository so the repository's `global.json` and `Directory.Build.props` do not apply:

```shell
dotnet pack src/EfLint.Package/EfLint.Package.csproj -c Release -o /tmp/eflint-nupkg -p:VersionSuffix=local.1
bash tests/consumer-smoke/run.sh /tmp/eflint-nupkg /tmp/eflint-consumer net8.0 8.0.11
```

Bump the version suffix on every pack: NuGet caches a package by id and version.

Verified on 2026-12-03: making `EntityFrameworkCoreImports.AddImportIfUnboundAsync` return the
document unchanged (the P1-3 using-adding code removed) makes the smoke test fail. The fixed
`Repository.cs` then calls `CountAsync` without `using Microsoft.EntityFrameworkCore;` and
the rebuild reports `error CS1061`. The net10.0 leg also found a real bug: C# 14 binds
`array.Contains(x)` to `MemoryExtensions.Contains`, which EFL1009 did not recognize.
