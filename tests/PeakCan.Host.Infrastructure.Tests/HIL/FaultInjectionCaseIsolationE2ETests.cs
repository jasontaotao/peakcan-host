using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;
using PeakCan.HIL.Core.HIL.Contracts;
using PeakCan.HIL.Core.HIL.Serialization;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Infrastructure.HIL;
using Xunit;

namespace PeakCan.Host.Infrastructure.Tests.HIL;

public sealed class FaultInjectionCaseIsolationE2ETests
{
    [Fact]
    public async Task Fault_From_Case_A_Does_Not_Leak_Into_Case_B()
    {
        var root = Path.Combine(Path.GetTempPath(), $"fault-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var suitePath = Path.Combine(root, "suite.json");
        var ecuPath = Path.Combine(root, "ecu.json");
        await File.WriteAllTextAsync(ecuPath, """
            {
              "name": "FaultE2EEcu",
              "canIds": { "requestId": "0x7E0", "responseId": "0x7E8" },
              "rules": [
                { "serviceId": "0x3E", "subFunction": 0, "responseData": [126] }
              ]
            }
            """);

        var suite = new TestSuite(
            "FaultIsolationE2E",
            [
                Case("case-a", "inject-and-fail",
                [
                    TestCaseStep.Create(new InjectFaultStep(
                        new CanId(0x7E8, FrameFormat.Standard),
                        FaultType.Drop, "1", "0", null, 0, "drop-response",
                        FaultDirection.Receive)),
                    TestCaseStep.Create(new SendFrameStep(
                        new CanId(0x7E0, FrameFormat.Standard),
                        new byte[] { 0x02, 0x3E, 0x00 }, false, false)),
                    TestCaseStep.Create(new ExpectFrameStep(
                        new CanId(0x7E8, FrameFormat.Standard),
                        new byte[] { 0x00, 0x7E }, "150")),
                ]),
                Case("case-b", "clean-response",
                [
                    TestCaseStep.Create(new SendFrameStep(
                        new CanId(0x7E0, FrameFormat.Standard),
                        new byte[] { 0x02, 0x3E, 0x00 }, false, false)),
                    TestCaseStep.Create(new ExpectFrameStep(
                        new CanId(0x7E8, FrameFormat.Standard),
                        new byte[] { 0x00, 0x7E }, "500")),
                ]),
            ],
            [], [], new TestSuiteConfig());
        await File.WriteAllTextAsync(suitePath, JsonSerializer.Serialize(suite, HILJsonOptions.Default));
        try
        {
            var runner = new HilRunnerService(NullLogger<HilRunnerService>.Instance);
            var result = await runner.RunAsync(new HilRunRequest(
                DbcPath: null,
                SuitePath: suitePath,
                EcuScriptPath: ecuPath,
                Mode: HilMode.VirtualEcu));

            Assert.Equal(2, result.CaseResults.Count);
            Assert.False(result.CaseResults[0].Passed);
            Assert.True(result.CaseResults[1].Passed);
            Assert.Contains(result.CaseResults[0].StepResults,
                step => step.Kind == TestCaseStepKind.InjectFault && step.Status == StepStatus.Passed);
            // A 的失败原因来自断言（注入步骤已执行且通过），不是注入动作本身。
            var failedStep = Assert.Single(result.CaseResults[0].StepResults, s => s.Status == StepStatus.Failed);
            Assert.Equal(TestCaseStepKind.WaitForFrame, failedStep.Kind);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static TestCase Case(string id, string name, TestCaseStep[] steps) =>
        new(id, name, "", null, steps, null, []);
}
