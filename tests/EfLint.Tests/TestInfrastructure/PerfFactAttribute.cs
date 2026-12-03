using System;
using Xunit;

namespace EfLint.Tests.TestInfrastructure;

/// <summary>
/// A test that asserts a wall-clock budget. Wall-clock time depends on the machine and on
/// what else runs at the same time (a 2,000 ms budget failed at 2,164 ms on a loaded
/// machine), so these tests are not part of the default run: they are skipped unless the
/// <c>EFLINT_PERF</c> environment variable is <c>1</c>. Mark them with
/// <c>[Trait("Category", "Perf")]</c> as well, then run them alone:
/// <code>EFLINT_PERF=1 dotnet test --filter Category=Perf</code>
/// The deterministic parts of the same scenarios (how many diagnostics each rule reports)
/// stay in ordinary <see cref="FactAttribute"/> tests.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class PerfFactAttribute : FactAttribute
{
    public const string EnvironmentVariable = "EFLINT_PERF";

    public PerfFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(EnvironmentVariable) != "1")
        {
            Skip = $"Wall-clock budget test; set {EnvironmentVariable}=1 and run with --filter Category=Perf.";
        }
    }
}
