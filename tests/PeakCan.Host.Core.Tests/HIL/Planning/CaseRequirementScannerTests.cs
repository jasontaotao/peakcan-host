using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;
using PeakCan.HIL.Core.HIL.Contracts;
using PeakCan.HIL.Core.HIL.StepParams;
using PeakCan.Host.Core.HIL.Planning;

namespace PeakCan.Host.Core.Tests.HIL.Planning;

/// <summary>
/// Task 4：CaseRequirementScanner 递归扫描测试（嵌套步骤、表达式、插值、环境、验证判定）。
/// </summary>
public class CaseRequirementScannerTests
{
    private static TestCase NewCase(params TestCaseStep[] steps)
        => new("c1", "case1", "", null, steps, null, Array.Empty<string>());

    private static InjectFaultStep NewDropFault(string? channel = null, string? faultId = null)
        => new(
            new CanId(0x123, FrameFormat.Standard),
            FaultType.Drop,
            "1",
            "0",
            null,
            0,
            faultId)
        {
            TargetChannel = channel,
        };

    [Fact]
    public void Finds_Signal_And_Fault_Inside_Nested_Bodies()
    {
        // If.Body -> Repeat.Body -> InjectFault(TargetChannel="bus-a") + AssertSignal
        var fault = TestCaseStep.Create(NewDropFault("bus-a", "f1"));
        var assert = TestCaseStep.Create(new AssertSignalStep("Msg.Sig", "1", "0.1"));
        var repeat = TestCaseStep.Create(new RepeatStep(
            RepeatMode.Fixed, "2", null, new[] { fault, assert }, "10"));
        var ifStep = TestCaseStep.Create(new IfStep("true", new[] { repeat }, null));

        var profile = new CaseRequirementScanner().Scan(NewCase(ifStep));

        var faultAction = Assert.Single(profile.Faults);
        Assert.Equal("bus-a", faultAction.Channel);
        Assert.Equal(FaultType.Drop, faultAction.Type);
        Assert.Equal(FaultDirection.Send, faultAction.Direction);
        Assert.Equal("f1", faultAction.FaultId);
        Assert.Equal("0.0.0", faultAction.StepPath);

        var need = Assert.Single(profile.DbcNeeds, n => n.Kind == CaseDbcNeedKind.SignalStep);
        Assert.Equal("Msg", need.MessageName);
        Assert.Equal("Sig", need.SignalName);
        Assert.Equal("0.0.1", need.StepPath);
        Assert.False(need.IsDynamic);

        Assert.Equal(["bus-a"], profile.Channels);
        Assert.True(profile.HasVerification);
    }

    [Fact]
    public void Finds_Signal_Inside_Loop_Body()
    {
        var stable = TestCaseStep.Create(new AssertStableStep("Msg.Speed", "100", "5", "3")
        {
            TargetChannel = "bus-b",
        });
        var loop = TestCaseStep.Create(new LoopStep("0", "2", "1", new[] { stable }, "i"));

        var profile = new CaseRequirementScanner().Scan(NewCase(loop));

        var need = Assert.Single(profile.DbcNeeds);
        Assert.Equal(CaseDbcNeedKind.SignalStep, need.Kind);
        Assert.Equal("bus-b", need.Channel);
        Assert.Equal("Msg", need.MessageName);
        Assert.Equal("Speed", need.SignalName);
        Assert.Equal("0.0", need.StepPath);
        Assert.Equal(["bus-b"], profile.Channels);
        Assert.True(profile.HasVerification);
    }

    [Fact]
    public void Finds_Signal_Reference_In_Expression()
    {
        var body = new[] { TestCaseStep.Create(new CommentStep("body")) };
        var ifStep = TestCaseStep.Create(new IfStep("signal.Msg.State == 1", body, null));

        var profile = new CaseRequirementScanner().Scan(NewCase(ifStep));

        var need = Assert.Single(profile.DbcNeeds);
        Assert.Equal(CaseDbcNeedKind.SignalExpression, need.Kind);
        Assert.Equal("Msg", need.MessageName);
        Assert.Equal("State", need.SignalName);
        Assert.Equal("0", need.StepPath);
        Assert.False(need.IsDynamic);
        Assert.False(profile.HasVerification);
    }

    [Fact]
    public void Interpolated_Signal_Expression_Creates_Dynamic_Need()
    {
        var step = TestCaseStep.Create(new AssertSignalStep("Msg.Sig", "${signal.Target.Val}", "0"));

        var profile = new CaseRequirementScanner().Scan(NewCase(step));

        Assert.Contains(profile.DbcNeeds, n =>
            n.Kind == CaseDbcNeedKind.SignalExpression
            && n.MessageName == "Target"
            && n.SignalName == "Val"
            && n.IsDynamic
            && n.StepPath == "0");
        Assert.Contains(profile.DbcNeeds, n =>
            n.Kind == CaseDbcNeedKind.SignalStep
            && n.MessageName == "Msg"
            && n.SignalName == "Sig"
            && !n.IsDynamic);
    }

    [Fact]
    public void Dynamic_Signal_Name_Is_Marked_Dynamic()
    {
        var step = TestCaseStep.Create(new AssertSignalStep("${sigName}", "1", "0"));

        var profile = new CaseRequirementScanner().Scan(NewCase(step));

        var need = Assert.Single(profile.DbcNeeds);
        Assert.Equal(CaseDbcNeedKind.SignalStep, need.Kind);
        Assert.True(need.IsDynamic);
    }

    [Fact]
    public void Unparseable_Expression_Is_Marked_Dynamic()
    {
        var ifStep = TestCaseStep.Create(new IfStep("signal.Msg.Sig ==", Array.Empty<TestCaseStep>(), null));

        var profile = new CaseRequirementScanner().Scan(NewCase(ifStep));

        var need = Assert.Single(profile.DbcNeeds);
        Assert.Equal(CaseDbcNeedKind.SignalExpression, need.Kind);
        Assert.True(need.IsDynamic);
    }

    [Fact]
    public void Raw_Frame_Steps_Do_Not_Require_Dbc()
    {
        var send = TestCaseStep.Create(new SendFrameStep(
            new CanId(0x123, FrameFormat.Standard), new byte[] { 0x01 }, false, false));
        var expect = TestCaseStep.Create(new ExpectFrameStep(
            new CanId(0x123, FrameFormat.Standard), null, "100"));
        var noFrame = TestCaseStep.Create(new AssertNoFrameStep(
            new CanId(0x124, FrameFormat.Standard), "100"));
        var delay = TestCaseStep.Create(new DelayStep("${param.turnMs}"));

        var profile = new CaseRequirementScanner().Scan(NewCase(send, expect, noFrame, delay));

        Assert.Empty(profile.DbcNeeds);
        Assert.True(profile.HasVerification);
    }

    [Fact]
    public void SetEnvironmentSignal_Creates_Environment_Need()
    {
        var step = TestCaseStep.Create(new SetEnvironmentSignalStep("EnvNode", "Msg", "Sig", 1.5));

        var profile = new CaseRequirementScanner().Scan(NewCase(step));

        Assert.True(profile.UsesEnvironment);
        var need = Assert.Single(profile.DbcNeeds);
        Assert.Equal(CaseDbcNeedKind.EnvironmentSignal, need.Kind);
        Assert.Equal("Msg", need.MessageName);
        Assert.Equal("Sig", need.SignalName);
        Assert.Equal("0", need.StepPath);
        Assert.False(need.IsDynamic);
    }

    [Fact]
    public void HasVerification_Ignores_Inject_Clear_And_Send()
    {
        var inject = TestCaseStep.Create(NewDropFault());
        var send = TestCaseStep.Create(new SendFrameStep(
            new CanId(0x123, FrameFormat.Standard), new byte[] { 0x01 }, false, false));
        var clear = TestCaseStep.Create(new ClearFaultStep("f1"));

        var profile = new CaseRequirementScanner().Scan(NewCase(inject, send, clear));

        Assert.False(profile.HasVerification);
        Assert.Single(profile.Faults);
    }

    [Fact]
    public void HasVerification_Recognizes_Nested_Assertion()
    {
        var dtc = TestCaseStep.Create(new AssertDtcStep(0x1234, true));
        var loop = TestCaseStep.Create(new LoopStep("0", "1", "1", new[] { dtc }));
        var ifStep = TestCaseStep.Create(new IfStep("true", new[] { loop }, null));

        var profile = new CaseRequirementScanner().Scan(NewCase(ifStep));

        Assert.True(profile.HasVerification);
    }

    [Fact]
    public void Channels_Are_Collected_Distinct_In_Encounter_Order()
    {
        var stableA = TestCaseStep.Create(new AssertStableStep("M.A", "100", "1", "2")
        {
            TargetChannel = "bus-b",
        });
        var fault = TestCaseStep.Create(NewDropFault("bus-a"));
        var stableB = TestCaseStep.Create(new AssertStableStep("M.B", "100", "1", "2")
        {
            TargetChannel = "bus-b",
        });

        var profile = new CaseRequirementScanner().Scan(NewCase(stableA, fault, stableB));

        Assert.Equal(["bus-b", "bus-a"], profile.Channels);
    }
}
