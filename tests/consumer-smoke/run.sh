#!/usr/bin/env bash
# Consumer smoke test (P3-12). Installs the packed EfLint package into a fresh
# `dotnet new console` project the way a user would, builds the sample against it,
# applies the code fixes with `dotnet format analyzers` (the same code path as the IDE's
# Fix All) and checks that the fixed project still compiles.
#
# Usage: tests/consumer-smoke/run.sh <package-dir> <work-dir> [target-framework] [efcore-version]
# Optional environment: SMOKE_SDK_VERSION and SMOKE_SDK_ROLL_FORWARD pin the SDK used for the
# consumer through a global.json in the work directory. Restore the exact EF version
# into NUGET_PACKAGES before running this script. .NET 10 runs dotnet format.
set -euo pipefail

run_dotnet() {
  # Drain excess output so a full or closed pipe cannot mask the SDK's status.
  timeout --kill-after=5s 120s dotnet "$@" 2>&1 | { head -c 65536; cat >/dev/null; }
}

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false MSBUILDDISABLENODEREUSE=1
export NuGetAudit=false NUGET_CERT_REVOCATION_MODE=offline

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
package_dir="$(cd "$1" && pwd)"
# Git Bash on Windows: hand dotnet a Windows path.
if command -v cygpath >/dev/null 2>&1; then
  package_dir="$(cygpath -w "$package_dir")"
fi
work="$2"
framework="${3:-net8.0}"
efcore="${4:-8.0.11}"

package="$(ls "$package_dir"/EfLint.*.nupkg | grep -v '\.snupkg$' | head -n 1)"
version="$(basename "$package" .nupkg)"
version="${version#EfLint.}"
echo "EfLint package: $version, consumer: $framework, EF Core $efcore"

mkdir -p "$work"
cd "$work"
if [ -n "$(find . -mindepth 1 -maxdepth 1 -print -quit)" ]; then
  echo "Smoke test needs an empty directory." >&2
  exit 1
fi

if [ -n "${SMOKE_SDK_VERSION:-}" ]; then
  printf '{ "sdk": { "version": "%s", "rollForward": "%s" } }\n' \
    "$SMOKE_SDK_VERSION" "${SMOKE_SDK_ROLL_FORWARD:-latestFeature}" > global.json
fi
run_dotnet --version

run_dotnet new console --name Consumer --output . --framework "$framework" --no-restore
cp "$repo/tests/EfLint.Tests/TestInfrastructure/Offline.NuGet.Config" nuget.config
run_dotnet nuget add source "$package_dir" --name eflint-local --configfile nuget.config
run_dotnet add package EfLint --version "$version" --source "$package_dir"
run_dotnet add package Microsoft.EntityFrameworkCore.Sqlite --version "$efcore" --no-restore
run_dotnet restore --configfile nuget.config

# The sample violates every rule. Its .editorconfig raises every EFL rule to warning so
# info-level rules show up in the build log; apply it to every file here. With
# reportBuiltInOverlap, EFL3001 also reports the shapes EF Core's own analyzer covers, so
# its code fix runs on them below.
cp "$repo/samples/EfLint.Sample/Program.cs" Program.cs
cp "$repo/tests/consumer-smoke/Repository.cs" Repository.cs
sed 's/^\[Program\.cs\]$/[*.cs]/' "$repo/samples/EfLint.Sample/.editorconfig" > .editorconfig
printf 'eflint.EFL3001.reportBuiltInOverlap = true\n' >> .editorconfig
cp Program.cs Program.cs.orig
cp Repository.cs Repository.cs.orig

echo "::group::Build before fixes"
set +e
run_dotnet build --no-restore --nologo -p:UseSharedCompilation=false -p:ImportDirectoryBuildProps=false -consoleLoggerParameters:NoSummary | tee build-before.log
status=${PIPESTATUS[0]}
set -e
echo "::endgroup::"
if [ "$status" -ne 0 ]; then
  echo "Consumer build failed before applying fixes." >&2
  exit 1
fi

expected="$(grep -oE '^EFL[0-9]{4}' "$repo/AnalyzerReleases.Unshipped.md" "$repo/AnalyzerReleases.Shipped.md" -h | sort -u)"
actual="$(grep -oE 'warning EFL[0-9]{4}' build-before.log | sed 's/warning //' | sort -u)"
if [ "$expected" != "$actual" ]; then
  echo "Expected every EFL rule in the build output." >&2
  diff <(echo "$expected") <(echo "$actual") >&2 || true
  exit 1
fi
echo "All $(echo "$expected" | wc -l | tr -d ' ') EFL rules reported."

# dotnet format in SDK 8.0.100 stops with "Unable to locate dotnet CLI" on Linux, so the
# fixes are applied with the newest installed SDK. The builds before and after stay on the
# pinned SDK, which is what loads the analyzers in a user's build.
echo "::group::dotnet format analyzers"
if [ -f global.json ]; then mv global.json global.json.pinned; fi
printf '{"sdk":{"version":"10.0.100","rollForward":"latestFeature"}}\n' > global.json
run_dotnet --version
run_dotnet format analyzers Consumer.csproj --no-restore --severity info \
  --diagnostics EFL1002 EFL1007 EFL1010 EFL2001 EFL2002 EFL2006 EFL3001 --verbosity normal
if [ -f global.json.pinned ]; then mv global.json.pinned global.json; else rm global.json; fi
echo "::endgroup::"

if cmp -s Program.cs Program.cs.orig || cmp -s Repository.cs Repository.cs.orig; then
  echo "dotnet format did not change Program.cs and Repository.cs: the code fixes did not run." >&2
  exit 1
fi
diff -u Repository.cs.orig Repository.cs || true

echo "::group::Build after fixes"
set +e
run_dotnet build --no-restore --nologo -p:UseSharedCompilation=false -p:ImportDirectoryBuildProps=false -consoleLoggerParameters:NoSummary | tee build-after.log
status=${PIPESTATUS[0]}
set -e
echo "::endgroup::"
if [ "$status" -ne 0 ] || grep -q 'error CS' build-after.log; then
  echo "The fixed consumer does not compile:" >&2
  grep 'error CS' build-after.log | sort -u >&2 || true
  exit 1
fi

if grep -E 'Repository\.cs\([0-9,]+\): warning EFL2001' build-after.log >/dev/null; then
  echo "EFL2001 is still reported in Repository.cs after dotnet format." >&2
  exit 1
fi
echo "Consumer smoke test passed."
