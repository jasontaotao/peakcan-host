using System.Collections.ObjectModel;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.ChatTools;
using PeakCan.Host.App.Services.Nm;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Context;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// 4e-3 子 spec §4.1：工作台 Trace 视图的「在 AI 中分析」。
/// <list type="bullet">
///   <item>快照携带真实帧坐标（ID + 扩展位 + 微秒 + 通道）与实例 ID；</item>
///   <item>没有 DBC 时 MessageName 为空但不阻止 Handoff；</item>
///   <item>没有活动会话（空 SourceId）时明确提示，不构造空域快照；</item>
///   <item>入口先让 ai 视图可见（presenter），再预填，不自动发送。</item>
/// </list>
/// </summary>
public class TraceHandoffTests
{
    private sealed class FakePresenter : IViewPresenter
    {
        public List<string> Presented { get; } = new();
        public bool Result { get; set; } = true;

        public bool TryPresent(string viewTypeId)
        {
            Presented.Add(viewTypeId);
            return Result;
        }
    }

    private static AiConversationViewModel ChatVm()
    {
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(Array.Empty<TraceSource>());
        var dbc = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
        var nm = new NmAnalysisService(new PeakCan.Host.App.Services.Trace.SessionSourcesAdapter(registry, session), dbc);
        var ctx = new TraceChatToolContext(session, registry, dbc, nm);
        return new AiConversationViewModel(ctx, ctx, NullLogger<AiConversationViewModel>.Instance);
    }

    private static TraceEntry Entry(uint raw = 0x7E8, ushort channel = 0x51, ulong micros = 5_000_000UL)
        => new()
        {
            Timestamp = Timestamp.FromMicroseconds(micros),
            Channel = new ChannelId(channel),
            Id = new CanId(raw, FrameFormat.Standard),
            Dlc = 1,
            DataHex = "01",
            Data = new byte[] { 0x01 },
        };

    private static (TraceViewModel Vm, FakePresenter Presenter) Build(
        AiConversationViewModel? ai = null, Func<string>? sourceId = null,
        string instanceId = "trace", Func<long>? currentSourceRevision = null)
    {
        var vm = new TraceViewModel();
        var presenter = new FakePresenter();
        vm.ConfigureHandoff(
            ai ?? ChatVm(),
            sourceId ?? (() => "ses-001"),
            instanceId,
            presenter,
            currentSourceRevision);
        return (vm, presenter);
    }

    [Fact]
    public void Handoff_Carries_SourceRevision_From_Provider()
    {
        var ai = ChatVm();
        var (vm, _) = Build(ai, sourceId: () => "ses-001", currentSourceRevision: () => 7);
        vm.SelectedEntry = Entry();

        vm.AnalyzeSelectedFrameInAiCommand.Execute(null);

        var evidence = ai.PendingHandoffForTest!;
        evidence.Anchor!.SourceRevision.Should().Be(7);
        evidence.EvidenceId.Should().NotBe(
            HandoffCoordinator.BuildId(
                HandoffOrigin.Trace, "ses-001", 0x51,
                new TraceSelected(0x7E8, false, 5_000_000UL, null, null), sourceRevision: 0),
            "ID 必须纳入来源版本，旧版本快照不能与新版本撞同一个 ID");
    }

    [Fact]
    public void Without_Ai_Dependency_The_Command_Is_Disabled()
    {
        var vm = new TraceViewModel();
        vm.SelectedEntry = Entry();

        vm.AnalyzeSelectedFrameInAiCommand.CanExecute(null).Should().BeFalse(
            "未接线时按钮必须禁用，不能点了什么都不发生");
    }

    [Fact]
    public void Without_A_Selection_The_Command_Is_Disabled()
    {
        var (vm, _) = Build();

        vm.AnalyzeSelectedFrameInAiCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public void With_A_Selection_And_Dependencies_The_Command_Is_Enabled()
    {
        var (vm, _) = Build();
        vm.SelectedEntry = Entry();

        vm.AnalyzeSelectedFrameInAiCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public void Handoff_Presents_The_Ai_View_Stashes_Evidence_And_Does_Not_Send()
    {
        var ai = ChatVm();
        var (vm, presenter) = Build(ai);
        vm.SelectedEntry = Entry(raw: 0x7E8, channel: 0x51, micros: 5_000_000UL);

        vm.AnalyzeSelectedFrameInAiCommand.Execute(null);

        presenter.Presented.Should().ContainSingle().Which.Should().Be("ai",
            "ai 视图默认 Hidden，只预填用户看不到");
        ai.ChatMessages.Should().BeEmpty("Handoff 不自动发送");
        ai.HasPendingHandoff.Should().BeTrue();
        var evidence = ai.PendingHandoffForTest!;
        evidence.Should().NotBeNull();
        var selected = evidence.Selected.Should().BeOfType<TraceSelected>().Subject;
        selected.FrameIdRaw.Should().Be(0x7E8u);
        selected.IsExtended.Should().BeFalse();
        selected.TimestampMicroseconds.Should().Be(5_000_000UL);
        evidence.ChannelHandle.Should().Be((ushort)0x51);
        evidence.SourceId.Should().Be("ses-001");
        evidence.Anchor.Should().NotBeNull("链接定位需要完整帧坐标");
        evidence.Anchor!.ViewInstanceId.Should().Be("trace");
        evidence.Anchor.FrameIdRaw.Should().Be(0x7E8u);
    }

    [Fact]
    public void Without_A_Dbc_The_Handoff_Still_Works_With_A_Null_Message_Name()
    {
        var ai = ChatVm();
        var (vm, _) = Build(ai);
        vm.SelectedEntry = Entry();

        vm.AnalyzeSelectedFrameInAiCommand.Execute(null);

        ai.PendingHandoffForTest.Should().NotBeNull("缺 DBC 只是少一个名字，不该阻止 Handoff");
        ai.PendingHandoffForTest!.Selected.Should().BeOfType<TraceSelected>()
            .Which.MessageName.Should().BeNull();
        ai.PendingHandoffForTest.Resources.Should().BeEmpty("未加载 DBC 时不能伪造 DBC 引用");
    }

    [Fact]
    public void An_Empty_Source_Id_Fails_Explicitly_Without_A_Snapshot()
    {
        var ai = ChatVm();
        var (vm, presenter) = Build(ai, sourceId: () => "");
        vm.SelectedEntry = Entry();

        vm.AnalyzeSelectedFrameInAiCommand.Execute(null);

        ai.PendingHandoffForTest.Should().BeNull(
            "空 SourceId 会让不同会话的同坐标帧共用证据域，且永远进不了 Unresolved");
        ai.ChatPrefillHint.Should().Contain("当前没有活动的实时会话");
        presenter.Presented.Should().Contain("ai", "失败提示也要让用户看见——它写在 AI 视图里");
    }

    [Fact]
    public void Each_Instance_Reads_Its_Own_Source_Id_And_Instance_Id()
    {
        var ai = ChatVm();
        var first = new TraceViewModel();
        var second = new TraceViewModel();

        first.ConfigureHandoff(ai, () => "ses-001", "trace", new FakePresenter());
        second.ConfigureHandoff(ai, () => "ses-002", "trace#2", new FakePresenter());

        first.SelectedEntry = Entry();
        first.AnalyzeSelectedFrameInAiCommand.Execute(null);
        var firstEvidence = ai.PendingHandoffForTest!;

        second.SelectedEntry = Entry();
        second.AnalyzeSelectedFrameInAiCommand.Execute(null);
        var secondEvidence = ai.PendingHandoffForTest!;

        firstEvidence.SourceId.Should().Be("ses-001");
        firstEvidence.Anchor!.ViewInstanceId.Should().Be("trace");
        secondEvidence.SourceId.Should().Be("ses-002",
            "多实例的 SourceId 委托必须各取各的，不能共用主实例的会话");
        secondEvidence.Anchor!.ViewInstanceId.Should().Be("trace#2");
    }
}
