# EfLint

[![NuGet](https://img.shields.io/nuget/v/EfLint.svg)](https://www.nuget.org/packages/EfLint)

Roslyn analyzers and code fixes for Entity Framework Core. EfLint catches EF Core performance, correctness and security pitfalls at compile time.

## Install

Add the package to the project you want to analyze:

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

| ID | Category | Summary |
| --- | --- | --- |
| EFL1001 | Performance | Query materialized before filtering or projection. |
| EFL1002 | Performance | `Count()` compared with zero/one instead of `Any()`. |
| EFL1003 | Performance | Read-only query without `AsNoTracking()`. |
| EFL1004 | Performance | Possible N+1 query pattern in a loop. |
| EFL1005 | Performance | `First`/`FirstOrDefault` or `Last`/`LastOrDefault` without `OrderBy` (sync or async). |
| EFL1006 | Performance | `Skip`/`Take` without `OrderBy`. |
| EFL1007 | Performance | `SaveChanges` inside a loop. |
| EFL1008 | Performance | Entity loaded only to be deleted or updated. |
| EFL1009 | Performance | Large in-memory collection used with `Contains` in a query. |
| EFL1010 | Performance | Multiple collection `Include`s without `AsSplitQuery()`. |
| EFL2001 | Correctness | Synchronous EF operation inside an `async` method. |
| EFL2002 | Correctness | Async EF operation ignores an available `CancellationToken`. |
| EFL2003 | Correctness | Non-translatable user method inside an EF query lambda. |
| EFL2004 | Correctness | `DbContext` captured by `Parallel`/`Task.WhenAll` lambdas. |
| EFL2005 | Correctness | `DbContext` registered as a singleton. |
| EFL2006 | Correctness | `Include` ignored after a `Select` projection. |
| EFL2007 | Correctness | Non-sargable string comparison inside an EF query. |
| EFL2008 | Correctness | Redundant `Update`/`Attach` on an already tracked entity. |
| EFL2009 | Correctness | Second operation on a `DbContext` before the first is awaited (`Task.WhenAll`, `Task.Run`). |
| EFL2010 | Correctness | `.Result`, `.Wait()` or `.GetAwaiter().GetResult()` on an EF async call. |
| EFL3001 | Security | Raw SQL built from interpolated or concatenated non-constant values (SQL injection). |
| EFL3002 | Security | Interpolated SQL flattened into a `string` before being passed to a raw SQL API. |
| EFL3003 | Security | `ExecuteDelete`/`ExecuteUpdate` on a whole `DbSet` with no `Where`. |

All rules are configurable through `.editorconfig`, for example:

```ini
[*.cs]
dotnet_diagnostic.EFL3001.severity = error
eflint.provider = postgres
```
