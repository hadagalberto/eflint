using Xunit;

namespace EfLint.Tests.TestInfrastructure;

/// <summary>
/// Timing tests run on their own, after the parallel tests. Analyzer telemetry measures
/// wall-clock time per callback, so CPU contention and garbage collections caused by
/// other tests running at the same time would be charged to whichever analyzer happened
/// to be executing.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TimingCollection
{
    public const string Name = "Timing";
}
