using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Infrastructure.HIL;
using Xunit;

namespace PeakCan.Host.Infrastructure.Tests.HIL;

public sealed class HilRunnerArtifactTests
{
    [Fact]
    public async Task Unavailable_Log_Directory_Reports_Artifact_Issue_But_Test_Still_Runs()
    {
        var root = Path.Combine(Path.GetTempPath(), $"artifact_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var trace = Path.Combine(root, "run.asc");
        var suite = Path.Combine(root, "run.suite.json");
        var logPath = Path.Combine(root, "not-a-directory");
        File.WriteAllText(logPath, "occupied");
        await File.WriteAllTextAsync(trace, """
            date Wed Jun 28 10:00:00.000 2026
            base hex  timestamps absolute
            0.000000 1  200  1  00
            """);
        await File.WriteAllTextAsync(suite, """
            {
              "name": "ArtifactSuite",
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
                Mode: HilMode.TraceReplay,
                CaptureCaseLogs: true,
                CaseLogDirectory: logPath));

            Assert.True(result.AllPassed);
            Assert.Null(runner.LastCaseLogDirectory);
            Assert.Contains(runner.LastArtifactIssues, issue =>
                issue.Kind == "case-log" && issue.Path == Path.GetFullPath(logPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
