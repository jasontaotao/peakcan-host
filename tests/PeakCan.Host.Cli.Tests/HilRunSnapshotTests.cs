using PeakCan.Host.Infrastructure.Cli;
using Xunit;

namespace PeakCan.Host.Cli.Tests;

public sealed class HilRunSnapshotTests
{
    [Fact]
    public void Legacy_Enable_Faults_Option_Is_Unknown()
    {
        var args = new[]
        {
            "--dbc", "a.dbc", "--suite", "a.suite.json", "--trace", "a.asc", "--enable-faults"
        };

        var ex = Assert.Throws<ArgumentException>(() => CliArgsParser.Parse(args));

        Assert.Contains("Unknown argument", ex.Message);
        Assert.Null(typeof(CliArgs).GetProperty("EnableFaultInjection"));
    }
}
