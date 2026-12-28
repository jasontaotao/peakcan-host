using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Infrastructure.HIL;
using Xunit;

namespace PeakCan.Host.Infrastructure.Tests.HIL;

public sealed class NoDbcRunTests
{
    [Fact]
    public async Task Raw_Frame_Trace_Run_Succeeds_Without_Dbc()
    {
        var trace = Path.Combine(Path.GetTempPath(), $"nodbc_{Guid.NewGuid():N}.asc");
        var suite = Path.Combine(Path.GetTempPath(), $"nodbc_{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(trace, """
            date Wed Jun 28 10:00:00.000 2026
            base hex  timestamps absolute
            0.000000 1  200  1  00
            """);
        await File.WriteAllTextAsync(suite, """
            {
              "name": "NoDbcSuite",
              "globalCaseFixtureKeys": [],
              "suiteFixtureKeys": [],
              "config": { "failurePolicy": "ContinueAll", "continueAfterSetupFailure": true },
              "cases": [
                { "id": "c1", "name": "silent", "steps": [
                  { "parameters": { "$kind": "assertNoFrame", "id": { "raw": 256, "format": "Standard", "type": "Data" }, "windowMs": "1" } }
                ] }
              ]
            }
            """);
        try
        {
            var runner = new HilRunnerService(NullLogger<HilRunnerService>.Instance);
            var result = await runner.RunAsync(new HilRunRequest(
                DbcPath: null,
                SuitePath: suite,
                TracePath: trace,
                Mode: HilMode.TraceReplay));

            Assert.True(result.AllPassed);
            Assert.Null(runner.LastDbcDocument);
            Assert.Null(runner.LastPerChannelDbcs);
        }
        finally
        {
            File.Delete(trace);
            File.Delete(suite);
        }
    }
}
