using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Infrastructure.HIL;
using PeakCan.Host.Infrastructure.HIL.Reporting;
using Xunit;

namespace PeakCan.Host.Infrastructure.Tests.HIL;

/// <summary>
/// HIL 重设计（2026-12-23）跨层集成测试：真实 runner + 虚拟通道。
/// </summary>
public sealed class HilRedesignIntegrationTests
{
    [Fact]
    public async Task Raw_Frame_NoDbc_Run_Keeps_Asc_And_Hex_Report_Readable()
    {
        var root = Path.Combine(Path.GetTempPath(), $"hil-redesign-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var suite = Path.Combine(root, "run.suite.json");
        var ecu = Path.Combine(root, "ecu.json");
        var logDir = Path.Combine(root, "logs");
        var reportDir = Path.Combine(root, "reports");
        await File.WriteAllTextAsync(ecu, """
            {
              "name": "NoDbcHexEcu",
              "canIds": { "requestId": "0x7E0", "responseId": "0x7E8" },
              "rules": [
                { "serviceId": "0x3E", "subFunction": 0, "responseData": [126] }
              ]
            }
            """);
        await File.WriteAllTextAsync(suite, """
            {
              "name": "NoDbcHexReportSuite",
              "globalCaseFixtureKeys": [],
              "suiteFixtureKeys": [],
              "config": { "failurePolicy": "ContinueAll", "continueAfterSetupFailure": true },
              "cases": [
                { "id": "c1", "name": "raw-frame-mismatch", "steps": [
                  { "parameters": { "$kind": "sendFrame", "id": { "raw": 2016, "format": "Standard", "type": "Data" }, "data": [2, 62, 0] } },
                  { "parameters": { "$kind": "expectFrame", "id": { "raw": 2024, "format": "Standard", "type": "Data" }, "dataMask": [255, 255], "timeoutMs": "300" } }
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
                EcuScriptPath: ecu,
                Mode: HilMode.VirtualEcu,
                CaptureCaseLogs: true,
                CaseLogDirectory: logDir));

            // 原始帧用例在无 DBC 下可运行，失败来自断言且保留原始帧证据。
            Assert.False(result.AllPassed);
            Assert.Null(runner.LastDbcDocument);
            Assert.Null(runner.LastPerChannelDbcs);
            var failed = Assert.Single(result.CaseResults[0].StepResults, s => s.Status == StepStatus.Failed);
            Assert.Equal(TestCaseStepKind.WaitForFrame, failed.Kind);
            Assert.NotNull(failed.FramesAroundFailure);
            var responseFrame = Assert.Single(failed.FramesAroundFailure!, f => f.Id.Raw == 0x7E8);
            var dataBytes = responseFrame.Data.ToArray();
            Assert.NotEmpty(dataBytes);

            // 无 DBC 运行时仍保留 ASC 用例日志，且文件可读（含响应帧原始字节）。
            Assert.Equal(Path.GetFullPath(logDir), runner.LastCaseLogDirectory);
            var ascFile = Assert.Single(Directory.GetFiles(logDir, "*.asc"));
            var ascText = await File.ReadAllTextAsync(ascFile);
            Assert.Contains("base hex", ascText);
            var ascLine = Assert.Single(ascText.Split('\n'), l => l.Contains("7E8"));
            Assert.Contains(Convert.ToHexString(dataBytes), ascLine);

            // 无 DBC 时报告可生成且包含失败帧的原始 hex 数据。
            var report = new HilReportService(reportDir).Generate(result, dbc: null);
            Assert.True(File.Exists(report.FilePath));
            Assert.Contains("Frames around failure", report.Html);
            Assert.Contains("0x7E8", report.Html);
            Assert.Contains(BitConverter.ToString(dataBytes).Replace("-", " "), report.Html);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
