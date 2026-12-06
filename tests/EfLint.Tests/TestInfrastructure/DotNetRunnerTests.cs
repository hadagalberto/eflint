using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace EfLint.Tests.TestInfrastructure;

public class DotNetRunnerTests
{
    [Fact]
    public async Task LongSingleLineIsCappedAndDrained()
    {
        // A chunked reader must handle a line that exceeds the whole capture limit
        // and still consume the rest, otherwise a child can block on a full pipe.
        using var input = new StringReader(new string('x', 65_537) + "tail");
        var output = await DotNetRunner.ReadBoundedOutputAsync(input, CancellationToken.None);
        Assert.Equal(new string('x', 65_536) + Environment.NewLine + "[output truncated]", output);
        Assert.Equal(-1, input.Peek());
    }

    [Fact]
    public async Task ShortOutputIsRetained()
    {
        const string transcript = "line one\r\nline two\n";
        using var input = new StringReader(transcript);
        Assert.Equal(transcript, await DotNetRunner.ReadBoundedOutputAsync(input, CancellationToken.None));
    }
}
