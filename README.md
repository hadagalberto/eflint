# EfLint

[![NuGet](https://img.shields.io/nuget/v/EfLint.svg)](https://www.nuget.org/packages/EfLint)
[![CI](https://github.com/hadagalberto/eflint/actions/workflows/ci.yml/badge.svg)](https://github.com/hadagalberto/eflint/actions/workflows/ci.yml)

Roslyn analyzers and code fixes that catch Entity Framework Core performance, correctness
and security pitfalls at compile time. Works in Visual Studio, Rider, VS Code and
`dotnet build`; ships as a single analyzer NuGet package.

## Install

EfLint is on NuGet.org as [`EfLint`](https://www.nuget.org/packages/EfLint). Add it to the
project you want to analyze:

```shell
dotnet add package EfLint
```

The package only adds analyzers and code fixes: it is a development dependency, so it adds no
runtime reference and does not flow to projects that consume yours.

### Building from source

To try changes that are not released yet, build the package from source and install it from a
local folder feed:

```shell
git clone https://github.com/hadagalberto/eflint.git
dotnet pack eflint/src/EfLint.Package/EfLint.Package.csproj -c Release -o ./eflint-packages
cd path/to/YourProject
dotnet add package EfLint --source path/to/eflint-packages
```

NuGet caches a package by id and version. When you rebuild after pulling new commits,
give the package a new version. Run `dotnet pack` from the same directory as before,
then run `dotnet add package` from your project's directory.

```shell
dotnet pack eflint/src/EfLint.Package/EfLint.Package.csproj -c Release -o ./eflint-packages -p:VersionSuffix=local.2
dotnet add package EfLint --source path/to/eflint-packages --version 0.1.0-local.2
```

### Turning EfLint off

The package imports a build property, `EfLintEnabled` (default `true`). Set it to `false`
to remove the EfLint analyzers from a build without uninstalling the package, for example
in a `Directory.Build.props` or on the command line:

```shell
dotnet build -p:EfLintEnabled=false
```

## Rules

| ID | Category | Description | Fix | Docs |
| --- | --- | --- | --- | --- |
| EFL1001 | Performance | Query materialized before filtering or projection | ✅ | [EFL1001](docs/rules/EFL1001.md) |
| EFL1002 | Performance | `Count()` compared with zero/one instead of `Any()` | ✅ | [EFL1002](docs/rules/EFL1002.md) |
| EFL1003 | Performance | Read-only query without `AsNoTracking()` | ✅ | [EFL1003](docs/rules/EFL1003.md) |
| EFL1004 | Performance | Possible N+1 query pattern in a loop | — | [EFL1004](docs/rules/EFL1004.md) |
| EFL1005 | Performance | `First`/`FirstOrDefault` or `Last`/`LastOrDefault` without `OrderBy` (sync or async) | — | [EFL1005](docs/rules/EFL1005.md) |
| EFL1006 | Performance | `Skip`/`Take` without `OrderBy` | — | [EFL1006](docs/rules/EFL1006.md) |
| EFL1007 | Performance | `SaveChanges` inside a loop | ✅ | [EFL1007](docs/rules/EFL1007.md) |
| EFL1008 | Performance | Entity loaded only to be deleted or updated | — | [EFL1008](docs/rules/EFL1008.md) |
| EFL1009 | Performance | Large in-memory collection used with `Contains` in a query | — | [EFL1009](docs/rules/EFL1009.md) |
| EFL1010 | Performance | Multiple collection `Include`s without `AsSplitQuery()` | ✅ | [EFL1010](docs/rules/EFL1010.md) |
| EFL2001 | Correctness | Synchronous EF operation inside an `async` method | ✅ | [EFL2001](docs/rules/EFL2001.md) |
| EFL2002 | Correctness | Async EF operation ignores an available `CancellationToken` | ✅ | [EFL2002](docs/rules/EFL2002.md) |
| EFL2003 | Correctness | Non-translatable user method inside an EF query lambda | — | [EFL2003](docs/rules/EFL2003.md) |
| EFL2004 | Correctness | `DbContext` captured by a `Parallel`/`Task.WhenAll` lambda | — | [EFL2004](docs/rules/EFL2004.md) |
| EFL2005 | Correctness | `DbContext` registered as a singleton | — | [EFL2005](docs/rules/EFL2005.md) |
| EFL2006 | Correctness | `Include` ignored after a `Select` projection | ✅ | [EFL2006](docs/rules/EFL2006.md) |
| EFL2007 | Correctness | Non-sargable string comparison inside an EF query | — | [EFL2007](docs/rules/EFL2007.md) |
| EFL2008 | Correctness | Redundant `Update`/`Attach` on an already tracked entity | — | [EFL2008](docs/rules/EFL2008.md) |
| EFL2009 | Correctness | Second operation on a `DbContext` before the first is awaited (`Task.WhenAll`, `Task.Run`) | — | [EFL2009](docs/rules/EFL2009.md) |
| EFL2010 | Correctness | `.Result`, `.Wait()` or `.GetAwaiter().GetResult()` on an EF async call | — | [EFL2010](docs/rules/EFL2010.md) |
| EFL3001 | Security | Raw SQL built from interpolated or concatenated non-constant values (SQL injection) | ✅ | [EFL3001](docs/rules/EFL3001.md) |
| EFL3002 | Security | Interpolated SQL flattened to a `string` before reaching a raw SQL API | — | [EFL3002](docs/rules/EFL3002.md) |
| EFL3003 | Security | `ExecuteDelete`/`ExecuteUpdate` on a whole `DbSet` with no `Where` | — | [EFL3003](docs/rules/EFL3003.md) |

EfLint resolves EF Core types by symbol. If EF Core is not referenced, the analyzers do
nothing.

## Configuration

Severities use the standard Roslyn `.editorconfig` keys:

```ini
[*.cs]
dotnet_diagnostic.EFL3001.severity = error
```

EfLint-specific options:

```ini
[*.cs]
eflint.EFL3001.enabled = false
eflint.EFL3002.enabled = true
# Supported provider hints are postgres, sqlserver and sqlite.
eflint.provider = postgres
# Set false to exclude filtered First and FirstOrDefault calls.
eflint.EFL1005.includeFiltered = false
# Also report shapes covered by EF1002 or EF1003.
eflint.EFL3001.reportBuiltInOverlap = true
```

## Relationship with EF Core analyzers and CA rules

EF Core and the .NET SDK already cover a few of the same problems. EfLint avoids reporting a
line twice where it can, and documents the overlap where it cannot.

| EfLint | Built-in counterpart | What EfLint does |
| --- | --- | --- |
| EFL3001 | [EF1002](https://learn.microsoft.com/ef/core/querying/sql-queries#passing-parameters) (EF Core 8+, interpolated string passed to a raw SQL method), EF1003 (EF Core 10+, concatenation) | The package detects `Microsoft.EntityFrameworkCore.Analyzers` and its version in the build. EFL3001 then skips the interpolated string (EF Core 8+) and the concatenation (EF Core 10+) passed directly to the method, and keeps reporting `string.Format`, `string.Concat`, conditionals and values used as identifiers. Set `eflint.EFL3001.reportBuiltInOverlap = true` to report both. |
| EFL3002 | — | Interpolated SQL flattened through a `string` local is not reported by EF1002/EF1003. |
| EFL2002 | [CA2016](https://learn.microsoft.com/dotnet/fundamentals/code-analysis/quality-rules/ca2016) (forward the `CancellationToken` parameter) | Both can fire on the same call when CA2016 is enabled. EFL2002 is the EF-specific variant: it also uses tokens from locals and lambda parameters and only looks at EF Core calls. Enable one of the two, for example `dotnet_diagnostic.CA2016.severity = none`. |
| EFL1005 | `CoreEventId.FirstWithoutOrderByAndFilterWarning` (runtime log) | EfLint reports missing ordering even on filtered queries by default. Set `eflint.EFL1005.includeFiltered = false` to match the runtime warning for `First`/`FirstOrDefault`. EF Core throws for unordered `Last`. |
| EFL1006 | `CoreEventId.RowLimitingOperationWithoutOrderByWarning` (runtime log) | The compile-time counterpart for `Skip`/`Take` without ordering. |
| EFL1010 | `RelationalEventId.MultipleCollectionIncludeWarning` (runtime log) | The compile-time counterpart; the code fix adds `AsSplitQuery()`. |

## Development

The solution builds with the .NET 8 SDK pinned by `global.json`. Install the .NET 10 SDK
as well to run the packed-package tests for EF Core 10.

```shell
dotnet build -warnaserror
dotnet test
dotnet pack src/EfLint.Package/EfLint.Package.csproj -c Release
```

`samples/EfLint.Sample` intentionally violates every rule above. It is excluded from the
solution build configuration and its `WarningsNotAsErrors` list demotes every EFL id to a
warning, so `dotnet build -warnaserror` stays clean even when the sample is built directly.
The list is checked against the diagnostic descriptors by
`SampleWarningConfigurationTests`; the integration test also builds the sample with and
without `-warnaserror` and asserts the exact diagnostic set in both modes.

## License

[MIT](LICENSE) — Hadagalberto Junior.
