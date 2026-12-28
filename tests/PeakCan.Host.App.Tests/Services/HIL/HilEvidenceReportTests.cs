using System.Text;
using FluentAssertions;
using PeakCan.HIL.Core.HIL;
using PeakCan.HIL.Core.HIL.Contracts;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Regression;
using System.IO;
using Xunit;

namespace PeakCan.Host.App.Tests.ServicesSuitePreflight;

public sealed class HilEvidenceReportTests
{
    private static HilReviewStep Inject(string channel, string message) => new(
        0, "0", null, TestCaseStepKind.InjectFault, "注入丢帧", StepStatus.Passed,
        channel, "0x51", 1, null, null, message, [], false,
        new FaultAction(FaultType.Drop, FaultDirection.Send, channel));

    private static HilReviewStep FailedAssert() => new(
        1, "1", null, TestCaseStepKind.AssertSignal, "转速检查", StepStatus.Failed,
        "bus-a", "0x51", 12, "100", "80", "断言失败", [], false);

    [Fact]
    public void Report_Lists_Injection_Cases_By_Step_Without_Global_Switch()
    {
        var settings = new HilReviewSettings(CaptureCaseLogs: true,
            Channels: [new HilReviewBus("bus-a", "0x51", false, "500 kbps")]);
        var failed = FailedAssert();
        var cases = new[]
        {
            new HilReviewCase("c1", "含注入用例", false, "断言失败",
                [Inject("bus-a", "Fault injected: Drop (Send) on channel 'bus-a'"), failed]),
            new HilReviewCase("c2", "普通用例", true, null,
                [new HilReviewStep(0, "0", null, TestCaseStepKind.Delay, "延时", StepStatus.Passed,
                    null, null, 1, null, null, null, [], false)])
        };
        var detail = new HilRunDetail(Guid.NewGuid(), new("fp", null), cases, settings);
        var run = new HilEvidenceRun("suite.json", DateTime.UtcNow, "Hardware", 2, 1, 1, 0, 120,
            false, null, settings);
        var failure = new HilEvidenceFailure("c1", "含注入用例", "断言失败", failed, null, "无基线", null);
        var document = new HilEvidenceDocument(
            new HilEvidenceSession(HilEvidenceSession.CurrentVersion, run, [failure], 0, null, false, null),
            null);

        var html = Encoding.UTF8.GetString(HilEvidenceReport.Render(document, detail, default));

        html.Should().Contain("含故障注入用例 1 个")
            .And.Contain("含注入用例")
            .And.Contain("Send")
            .And.Contain("bus-a")
            .And.Contain("Drop")
            .And.Contain("硬件模式仅改变主机发送或接收路径，不等同于篡改 ECU 的物理接收。")
            .And.NotContain("故障注入 开启")
            .And.NotContain("故障注入 关闭");
    }

    [Fact]
    public void Report_With_No_Injection_Cases_Shows_Zero_And_Boundary()
    {
        var settings = new HilReviewSettings(CaptureCaseLogs: false,
            Channels: [new HilReviewBus("bus-a", "0x51", false, "500 kbps")]);
        var failed = FailedAssert();
        var detail = new HilRunDetail(Guid.NewGuid(), new("fp", null),
            [new HilReviewCase("c1", "普通失败用例", false, "断言失败", [failed])], settings);
        var run = new HilEvidenceRun("suite.json", DateTime.UtcNow, "Hardware", 1, 0, 1, 0, 120,
            false, null, settings);
        var failure = new HilEvidenceFailure("c1", "普通失败用例", "断言失败", failed, null, "无基线", null);
        var document = new HilEvidenceDocument(
            new HilEvidenceSession(HilEvidenceSession.CurrentVersion, run, [failure], 0, null, false, null),
            null);

        var html = Encoding.UTF8.GetString(HilEvidenceReport.Render(document, detail, default));

        html.Should().Contain("含故障注入用例 0 个")
            .And.Contain("硬件模式仅改变主机发送或接收路径，不等同于篡改 ECU 的物理接收。");
    }

    [Fact]
    public void Detail_Capture_Keeps_InjectFault_Action_For_Passed_Step()
    {
        var step = new StepResult(0, TestCaseStepKind.InjectFault, "注入丢帧", StepStatus.Passed,
            "Fault injected: Drop (Send) on channel 'bus-a'", null, null, 1, Channel: "bus-a")
            { FaultAction = new FaultAction(FaultType.Drop, FaultDirection.Send, "bus-a") };
        var result = new TestSuiteResult("S", 1, 1, 0, 0, 1, [],
            [new TestCaseResult("c1", "含注入用例", true, null, 1, 1, 1, 0, 0, 0, [step])]);

        var detail = HilRunDetail.Capture(new HilRunRequest("a.dbc", "s.json"), result, new("fp", null));

        detail.Cases[0].Steps[0].Message.Should().Contain("Drop").And.Contain("Send").And.Contain("bus-a");
        detail.Cases[0].Steps[0].FaultAction.Should().Be(new FaultAction(FaultType.Drop, FaultDirection.Send, "bus-a"));
    }

    [Theory]
    [InlineData(StepStatus.Passed, "Drop", "Send", "bus-a", null)]
    [InlineData(StepStatus.Failed, "Corrupt", "Both", "bus-b", "Fault injection failed: boom")]
    [InlineData(StepStatus.Skipped, "Delay", "Receive", "bus-a", null)]
    public void Report_Uses_Structured_Fault_Action_For_Every_Status(
        StepStatus status, string type, string direction, string channel, string? message)
    {
        var step = InjectReviewStep(status, Enum.Parse<FaultType>(type),
            Enum.Parse<FaultDirection>(direction), channel, message);
        var detail = Detail(step);
        var document = Document(detail);

        var html = Encoding.UTF8.GetString(HilEvidenceReport.Render(document, detail, default));

        html.Should().Contain("含故障注入用例 1 个")
            .And.Contain(type)
            .And.Contain(direction)
            .And.Contain(channel)
            .And.NotContain("boom")
            .And.NotContain("Fault injected:");
        if (status != StepStatus.Passed)
            html.Should().Contain(status == StepStatus.Skipped ? "未执行" : "执行失败");
    }

    [Fact]
    public void Report_Uses_Structured_Fault_Action_From_Ci_Origin_Step()
    {
        var step = InjectReviewStep(StepStatus.Failed, FaultType.Drop, FaultDirection.Send, "bus-b",
            "CI snapshot without executor text");
        var detail = Detail(step);
        var document = Document(detail);

        var html = Encoding.UTF8.GetString(HilEvidenceReport.Render(document, detail, default));

        html.Should().Contain("Drop").And.Contain("Send").And.Contain("bus-b")
            .And.NotContain("CI snapshot without executor text");
    }

    [Fact]
    public void Session_Report_Requires_Detail_And_Timing_Report_Has_No_Injection_Count()
    {
        var detail = Detail(InjectReviewStep(StepStatus.Passed, FaultType.Drop, FaultDirection.Send, "bus-a", null));
        var document = Document(detail);

        typeof(HilEvidenceReport).GetMethod("Render", [typeof(HilEvidenceDocument), typeof(CancellationToken)])
            .Should().BeNull();
        typeof(HilEvidenceFile).GetMethods(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            .Single(m => m.Name == "WriteAsync" &&
                m.GetParameters().Select(p => p.ParameterType).SequenceEqual(
                    [typeof(string), typeof(HilEvidenceSession), typeof(bool), typeof(HilRunDetail), typeof(CancellationToken)]))
            .GetParameters()[3].HasDefaultValue.Should().BeFalse();
        var window = new HilTimingWindow("a", new("s", "m", DateTime.UtcNow), null, null,
            new HilStepTiming(0x51, 0, 1), new HilReviewStep(0, "0", null,
                TestCaseStepKind.Delay, "d", StepStatus.Passed, null, null, 1, null, null, null, [], false), []);
        var timing = HilEvidenceReport.Render(new HilTimingDocument(
            new HilTimingEvidence(1, "t", "l", 1, 1, false,
                new HilTimingSide("a", new("s", "m", DateTime.UtcNow), window.Step,
                    new HilStepTiming(0x51, 0, 1), []),
                null, null, null, null), HilRegressionPolicy.Default,
            HilTimingAnalysis.Compare(window, null, HilRegressionPolicy.Default, null), null, null), default);
        Encoding.UTF8.GetString(timing).Should().NotContain("含故障注入用例");
    }

    [Fact]
    public async Task Missing_Detail_Is_Rejected_Instead_Of_Claiming_Zero_Injection_Cases()
    {
        var detail = Detail(InjectReviewStep(StepStatus.Passed, FaultType.Drop, FaultDirection.Send, "bus-a", null));
        var document = Document(detail);
        var session = document.Session;

        var act = () => HilEvidenceReport.Render(document, null!, default);
        act.Should().Throw<ArgumentNullException>();
        var write = () => HilEvidenceFile.WriteAsync("unused.html", session, true, null!, default);
        await write.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public void Active_User_Manual_Does_Not_Advertise_Removed_Fault_Switch()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PeakCan.Host.slnx")))
            root = root.Parent;
        root.Should().NotBeNull();
        var manual = File.ReadAllText(Path.Combine(root!.FullName, "docs", "user-manual-hil.html"));

        manual.Should().NotContain("EnableFaultInjection")
            .And.NotContain("--enable-faults")
            .And.NotContain("Faults 和 Analyze")
            .And.NotContain("Faults</strong>")
            .And.Contain("InjectFault");
    }

    private static HilReviewStep InjectReviewStep(StepStatus status, FaultType type, FaultDirection direction,
        string channel, string? message) => new(
        0, "0", null, TestCaseStepKind.InjectFault, "注入动作", status,
        channel, "0x51", 1, null, null, message, [], false,
        new FaultAction(type, direction, channel));

    private static HilRunDetail Detail(HilReviewStep step)
    {
        var settings = new HilReviewSettings(CaptureCaseLogs: true,
            Channels: [new HilReviewBus("bus-a", "0x51", false, "500 kbps")]);
        return new HilRunDetail(Guid.NewGuid(), new("fp", null),
            [new HilReviewCase("c1", "含注入用例", false, "失败", [step])], settings);
    }

    private static HilEvidenceDocument Document(HilRunDetail detail)
    {
        var settings = detail.Settings!;
        var failed = new HilReviewStep(1, "1", null, TestCaseStepKind.AssertSignal, "断言", StepStatus.Failed,
            "bus-a", "0x51", 1, "1", "0", "断言失败", [], false);
        var run = new HilEvidenceRun("suite.json", DateTime.UtcNow, "Hardware", 1, 0, 1, 0, 120,
            false, null, settings);
        var failure = new HilEvidenceFailure("c1", "含注入用例", "失败", failed, null, "无基线", null);
        return new(new HilEvidenceSession(HilEvidenceSession.CurrentVersion, run, [failure], 0, null, false, null),
            null);
    }
}
