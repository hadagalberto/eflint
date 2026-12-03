# EfLint

[![CI](https://github.com/hadagalberto/eflint/actions/workflows/ci.yml/badge.svg)](https://github.com/hadagalberto/eflint/actions/workflows/ci.yml)

Roslyn analyzers and code fixes that catch Entity Framework Core performance, correctness
and security pitfalls at compile time. Works in Visual Studio, Rider, VS Code and
`dotnet build`; ships as a single analyzer NuGet package.

## Install

EfLint is not on NuGet.org yet. Build the package from source and install it from a local
folder feed:

```shell
git clone https://github.com/hadagalberto/eflint.git
dotnet pack eflint/src/EfLint.Package/EfLint.Package.csproj -c Release -o ./eflint-packages
cd path/to/YourProject
dotnet add package EfLint --source path/to/eflint-packages
```

NuGet caches a package by id and version. When you rebuild the package after pulling new
commits, give it a new version so your project does not keep the cached copy:

```shell
dotnet pack eflint/src/EfLint.Package/EfLint.Package.csproj -c Release -o ./eflint-packages -p:VersionSuffix=local.2
dotnet add package EfLint --source path/to/eflint-packages --version 0.1.0-local.2
```

Once the package is published, `dotnet add package EfLint` alone will be enough.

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
| EFL1005 | Performance | Unfiltered `First`/`FirstOrDefault` (sync or async), or any `Last`, without `OrderBy` | — | [EFL1005](docs/rules/EFL1005.md) |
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
| EFL3001 | Security | Raw SQL built from interpolated or concatenated non-constant values (SQL injection) | ✅ | [EFL3001](docs/rules/EFL3001.md) |
| EFL3002 | Security | Interpolated SQL flattened to a `string` before reaching a raw SQL API | — | [EFL3002](docs/rules/EFL3002.md) |

EfLint resolves EF Core types by symbol. If EF Core is not referenced, the analyzers do
nothing.

## Configuration

Severities use the standard Roslyn `.editorconfig` keys:

```ini
dotnet_diagnostic.EFL3001.severity = error
```

EfLint-specific options:

```ini
eflint.EFL3001.enabled = false
eflint.EFL3002.enabled = true
eflint.provider = postgres   # postgres | sqlserver | sqlite
```

## Development

Requires the .NET 8 SDK (pinned by `global.json`).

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
