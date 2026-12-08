using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.ChatTools;
using PeakCan.Host.App.Services.Nm;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views.Controls;
using PeakCan.Host.App.Workspace.Context;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// 4e-3 子 spec §6.1：AI 回答里的 <c>[[evidence:...]]</c> 渲染。
/// <list type="bullet">
///   <item>标记 → 可点击 Hyperlink，普通文本保留；</item>
///   <item>未知 ID 显示「未知证据」；</item>
///   <item>流式期间不解析，结束后一次性重建。</item>
/// </list>
/// </summary>
public sealed class EvidenceTextBlockTests
{
    private const string EvidenceId = "ev_0123456789ab";

    // CA1861：常量数组字面量不能直接作为实参（TreatWarningsAsErrors）。
    private static readonly string[] SurroundingRuns = { "前文 ", " 后文" };

    private static void RunSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());
    }

    private sealed class RecordingCommand : ICommand
    {
        public List<object?> Executed { get; } = new();
#pragma warning disable CS0067 // 测试不订阅 CanExecuteChanged
        public event EventHandler? CanExecuteChanged;
#pragma warning restore CS0067
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => Executed.Add(parameter);
    }

    private static AiConversationViewModel NewAiVm()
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

    private static ChatMessageViewModel MessageWithEvidence(string content)
    {
        var message = new ChatMessageViewModel("assistant", content);
        message.Evidence = new[]
        {
            new HandoffEvidence(
                EvidenceId, HandoffOrigin.Trace, "ses-001", null, 0x51,
                new TimeRange(5_000_000UL, 5_000_000UL),
                new TraceSelected(0x7E8, false, 5_000_000UL, "DID_Read", null),
                Array.Empty<ResourceRef>(), null),
        };
        return message;
    }

    [Fact]
    public void A_Marker_Becomes_A_Clickable_Hyperlink()
    {
        RunSta(() =>
        {
            var vm = NewAiVm();
            vm.ChatMessages.Add(MessageWithEvidence($"前文 [[evidence:{EvidenceId}]] 后文"));
            var command = new RecordingCommand();
            var block = new EvidenceTextBlock
            {
                Content = vm.ChatMessages[0].Content,
                EvidenceProvider = vm,
                OpenCommand = command,
            };

            block.Inlines.OfType<Hyperlink>().Should().ContainSingle();
            block.Inlines.OfType<Hyperlink>().Single().Inlines
                .OfType<Run>().Single().Text.Should().Contain("0x7E8",
                    "链接文本是快照摘要，不是裸 ID");
            block.Inlines.OfType<Run>().Select(r => r.Text)
                .Should().Contain(SurroundingRuns,
                    "标记之外的原文必须保留");

            var hyperlink = block.Inlines.OfType<Hyperlink>().Single();
            hyperlink.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent, hyperlink));
            command.Executed.Should().ContainSingle().Which.Should().Be(EvidenceId);
        });
    }

    [Fact]
    public void An_Unknown_Id_Renders_As_Unknown_Evidence()
    {
        RunSta(() =>
        {
            var vm = NewAiVm();
            var block = new EvidenceTextBlock
            {
                Content = "[[evidence:ev_ffffffffffff]]",
                EvidenceProvider = vm,
            };

            block.Inlines.OfType<Hyperlink>().Single().Inlines
                .OfType<Run>().Single().Text.Should().Contain("未知证据");
        });
    }

    [Fact]
    public void While_Streaming_The_Text_Is_Not_Parsed()
    {
        RunSta(() =>
        {
            var vm = NewAiVm();
            vm.ChatMessages.Add(MessageWithEvidence($"[[evidence:{EvidenceId}]]"));
            var block = new EvidenceTextBlock
            {
                Content = vm.ChatMessages[0].Content,
                EvidenceProvider = vm,
                IsStreaming = true,
            };

            block.Inlines.OfType<Hyperlink>().Should().BeEmpty(
                "流式期间每个 token 都解析会 O(n²) 且造成布局抖动");
            block.Inlines.OfType<Run>().Single().Text.Should().Contain("[[evidence:");

            // 流式更新只替换同一个 Run 的文本，不重建整棵 Inlines。
            block.Content += " 更多";
            block.Inlines.Count.Should().Be(1);
        });
    }

    [Fact]
    public void Streaming_End_Rebuilds_Into_Links()
    {
        RunSta(() =>
        {
            var vm = NewAiVm();
            vm.ChatMessages.Add(MessageWithEvidence($"[[evidence:{EvidenceId}]]"));
            var block = new EvidenceTextBlock
            {
                Content = vm.ChatMessages[0].Content,
                EvidenceProvider = vm,
                IsStreaming = true,
            };
            block.Inlines.OfType<Hyperlink>().Should().BeEmpty();

            block.IsStreaming = false;

            block.Inlines.OfType<Hyperlink>().Should().ContainSingle(
                "true → false 时必须重建为最终内容");
        });
    }
}
