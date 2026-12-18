# Changelog

All notable changes to this project are documented in this file.

## [Unreleased]

## [0.1.0] — 2026-12-18

First release on NuGet.org: the `EfLint` analyzer package
(`dotnet add package EfLint`), with every change below.

### Release

- `release.yml` publishes the package on every `v*` tag that matches the package's
  `VersionPrefix` and has a dated section here. It builds with warnings as errors, runs the
  tests, packs and checks the package layout, then pushes it with NuGet Trusted Publishing
  (a GitHub OIDC token exchanged for a short-lived key, no stored API key) from the `nuget`
  environment. A 409 from nuget.org passes only if that version can really be downloaded,
  so a reserved or foreign ID is not mistaken for "already exists".
- README, package README, CONTRIBUTING and SPEC: EfLint now installs from NuGet.org; building
  from source stays documented for unreleased changes.

### Independent audit

- EFL1005 reports unordered `First` and `FirstOrDefault` calls with filters by default.
  Set `eflint.EFL1005.includeFiltered = false` to retain the filtered-query exemption.
- Fixed analyzer false positives and missed detections in query ordering, tracking,
  cancellation, DI lifetime, projections and bulk writes.
- Hardened raw SQL classification and code fixes. EFL3002 now follows local copies and
  reachable branches, and EFL3001 withholds rewrites for ambiguous SQL and explicit parameters.
- Added executable documentation checks and made the test runs use staged dependencies and
  offline NuGet feeds. See [the audit](docs/AUDIT-CODEX-2026-12.md) for findings and coverage.

### Changed (2026-12 improvement pass, see docs/IMPROVEMENTS-2026-12.md)

- EFL3001 no longer reports an interpolated string (EF Core 8+) or a concatenation (EF Core 10+)
  passed directly to a raw SQL method when EF Core's own analyzer (EF1002/EF1003) is part of the
  build; the package targets detect it. If your project suppresses EF1002/EF1003 (for example
  with `NoWarn`), those lines now get no warning at all: set
  `eflint.EFL3001.reportBuiltInOverlap = true` to keep EFL3001 on them.
- EFL1005 follows EF Core's `FirstWithoutOrderByAndFilterWarning`: filtered
  `First`/`FirstOrDefault` calls are no longer reported (opt in with
  `eflint.EFL1005.includeFiltered = true`). It now covers `FirstAsync`, `FirstOrDefaultAsync`,
  and `Last`/`LastOrDefault` with their async variants, which EF Core cannot translate without
  an ordering.
- EFL1004 reports the navigation form only when the navigation can lazy-load (Proxies referenced
  and a virtual navigation, or an `ILazyLoader`/`Action<object, string>` injected into the
  entity).
- EFL2003 reports a user method only when its receiver or arguments use the query row.
- EFL1003 uses a conservative escape analysis: anything that may leave the method, be mutated or
  be stored is treated as tracked-on-purpose and not reported.
- The analyzers target Roslyn 4.8, so they load on every .NET 8 SDK from 8.0.100.
- README install instructions build the package from source with a local `--source` feed
  (before 0.1.0 the package was not on NuGet.org).

### Fixed (2026-12 improvement pass)

- EFL3001 code fix: never converts holes inside string literals, comments or identifier
  positions (`FROM {table}`, `ORDER BY {column}`, `"{column}"`), which changed query results or
  produced invalid SQL. Identifier holes get allow-list advice instead.
- EFL3001 code fix (review follow-up to the item above): a hole is converted only in a proven
  value position (after a comparison operator or `LIKE`, a `BETWEEN` bound, `LIMIT`/`OFFSET`,
  one item of an `IN`/`VALUES` list with other items). Every other hole, such as
  `WHERE 1=1 AND {column} > 5`, `WHERE Id IN ({csv})` or `WHERE {column} = 7`, still gets the
  diagnostic but no fix: the old fix turned the column name or list into a single string
  parameter, changed the returned rows and left no warning behind. The message for these holes
  names both remedies (a parameter for a single value, an allow-list otherwise).
- Tests: the two wall-clock budget tests (`AllAnalyzers_FourThousandAsyncMethods_StayWithinBudget`
  and `AnalyzeTwoThousandMethods_CompletesWithinBudget`) moved to the `Perf` category and run
  only with `EFLINT_PERF=1`, because a loaded machine missed the 2,000 ms budget (2,164 ms).
  Their diagnostic-count and no-diagnostic checks stay in the default run as separate tests.
- Code fixes for EFL1002, EFL1003, EFL1010 and EFL2001 add `using Microsoft.EntityFrameworkCore;`
  when the new method does not bind without it, once per document, also in Fix All.
- EFL2001/EFL2002 no longer enumerate every symbol in scope per diagnostic; analyzer cost on a
  4,000-method project dropped from about 3.7 s to under 1 s for the slowest rule.
- `EfLintEnabled=false` now really removes the analyzers (the old property set an unused
  constant).
- EFL1004 follows materialized locals (including `await ...ToListAsync()`) and `for` loops that
  index them.
- EFL1009 was silent on net10.0: C# 14 binds `array.Contains(x)` to
  `MemoryExtensions.Contains`, which the rule now recognizes.

### Added (2026-12 improvement pass)

- EFL2009: a second operation on a `DbContext` before the first one is awaited
  (`Task.WhenAll` of two queries on one context, `Task.Run` using the context).
- EFL2010: `.Result`, `.Wait()` or `.GetAwaiter().GetResult()` on an EF Core async call.
- EFL3003: `ExecuteDelete`/`ExecuteUpdate` on a whole `DbSet` with no `Where`.
- EFL2001 also reports synchronous `DatabaseFacade` calls in async methods (`ExecuteSqlRaw`,
  `ExecuteSql`, `EnsureCreated`, `EnsureDeleted`, `Migrate`, `BeginTransaction`, `CanConnect`,
  ...) and its code fix rewrites them to the async twins.
- CI: a consumer smoke test installs the packed package into a fresh console project on
  SDK 8.0.100/EF Core 8, EF Core 9 and net10.0/EF Core 10, applies the fixes with
  `dotnet format analyzers` and rebuilds. The nupkg is uploaded as a workflow artifact.
- Package metadata: icon, project URL, release notes; `VersionSuffix` support; a release
  workflow (manual at first, replaced for 0.1.0 by the tag-driven one under "Release").
- Tests that compile fixed code and run it against SQLite in memory, run EF Core's own analyzer
  next to EfLint, and build real consumer projects from the packed package.

### Fixed

- Maintainer fix pass: query rules now fire in a real consumer built from the packed
  nupkg. The query-chain tracer follows `IEnumerable`/`Enumerable` extensions invoked
  on `DbSet<T>` (which binds to `Enumerable.ToList`/`Count`, not `Queryable`), DbSet
  auto-properties, expression-bodied properties and fields, top-level statements,
  `IQueryable<T>` locals and source-declared factories returning `IQueryable<T>`
  (including parameter substitution so the originating `DbContext` is still identified).
- Packed-package tests consume the freshly built nupkg instead of a stale global NuGet
  cache entry, and compile with the packed analyzer DLLs passed directly to csc.

### Added

- Integration test that compiles the exact maintainer reproduction against the packed
  nupkg and asserts its exact diagnostic set, plus top-level-statement and DbSet-shape
  variants and receiver-shape coverage for all query-derived rules.
- Solution scaffold: analyzers, code fixes, NuGet package, tests, sample, CI and docs.
- Shared infrastructure: EF Core symbol cache via `RegisterCompilationStartAction`,
  `IOperation` query-chain helpers and `.editorconfig` option reader.
- Performance rules EFL1001–EFL1010 with code fixes for EFL1001, EFL1002, EFL1003,
  EFL1007 and EFL1010, each covered by positive, negative and Fix All tests.
- Code fixes now preserve the document's end-of-line style; all code-fix tests run against
  both LF and CRLF sources and `.gitattributes` normalizes source line endings.
- EFL3001 — raw SQL built from dynamic values, with a FormattableString code fix.
- EFL3002 — interpolated SQL flattened into a `string` local.
- EFL2001 — synchronous EF operation in an async method, with an async/await code fix.
- EFL2002 — async EF operation without an in-scope CancellationToken, with a code fix.
- EFL2003 — non-translatable user method inside an EF query lambda.
- EFL2004 — DbContext captured by Parallel/Task.WhenAll lambdas.
- EFL2005 — DbContext registered with a singleton lifetime.
- EFL2006 — Include discarded by a Select projection, with a removal code fix.
- EFL2007 — non-sargable string comparisons inside EF queries.
- EFL2008 — redundant Update/Attach on an entity tracked by the same context.
- Analyzer tests with real EF Core reference assemblies, code-fix and Fix All tests,
  sample integration test, package layout test and a 2,000-method performance test.
- Sample project now triggers all 20 rules; the integration test asserts the exact
  21-diagnostic set (all rules normalized to `warning` in the sample's `.editorconfig`).
  The sample is excluded from the solution build configuration so `dotnet build -warnaserror`
  stays clean while the integration test still builds it and sees its diagnostics.
- Maintainer fix pass: sample demotes every descriptor id via `WarningsNotAsErrors` (guard
  test generates the list from `EfLintDiagnostics`), integration test covers `-warnaserror`,
  CI runs `dotnet build -warnaserror` at the root, and code-fix line-ending coverage is
  verified by an automated guard.
