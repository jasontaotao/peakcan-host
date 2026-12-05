using System.Text.Json.Nodes;
using FluentAssertions;
using PeakCan.Host.App.Tests.ViewModels.TraceViewerViewModelFlow;
using PeakCan.Host.App.Workspace.Layout;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// Task 13：traceviewer 生产 codec——Capture 基于原文三路合并、Apply 走恢复流、
/// Remap 只改持久身份。
/// </summary>
public sealed class TraceViewerWorkspaceCodecTests
{
    [Fact]
    public void Capture_Starts_From_Original_State_And_Keeps_Unknown_Fields()
    {
        var (vm, _, _) = ViewportFixture.New(("src:a", "runtime-a", "EngineData", "0x100", "RPM"));
        var codec = new TraceViewerWorkspaceCodec(() => vm);
        var context = ViewportFixture.Context(("src:a", "runtime-a"));
        // 走生产入口：先恢复得到 Built，Plot 就绪后由 NotifyPlotReady 应用保存轴。
        vm.RestoreViewports(ViewportFixture.State(
            ("src:a", "EngineData", "0x100", "RPM", 3, 4, false, false)), context);
        var plot = new ScottPlot.Plot();
        vm.ChartViewModel.PlotResolver = _ => plot;
        vm.NotifyPlotReady(vm.ChartViewModel.Series.Single().EffectiveKey);

        var captured = codec.Capture(
            "traceviewer", ViewportFixture.OriginalStateWithUnknown(), context);

        captured["futureField"]!.GetValue<string>().Should().Be("keep");
        captured["viewports"]!.AsArray().Single()!["xMin"]!.GetValue<double>().Should().Be(3);
        captured["viewports"]!.AsArray().Single()!["unknownViewport"]!
            .GetValue<string>().Should().Be("keep", "命中项只更新已知字段，未知字段必须原样保留");
    }

    [Fact]
    public void Apply_With_Empty_Resolver_Registers_Pending_Without_Throwing()
    {
        var (vm, _, _) = ViewportFixture.New();
        var codec = new TraceViewerWorkspaceCodec(() => vm);

        var act = () => codec.Apply("traceviewer", ViewportFixture.StateJson(
            ("src:a", "EngineData", "0x100", "RPM", 1, 2, false, false)),
            WorkspaceViewStateContext.Empty);

        act.Should().NotThrow("S2 空 resolver 是合法暂存");
        vm.IsViewportRestoreActive.Should().BeTrue("Pending 已登记，等待源就绪");
        vm.ChartViewModel.Series.Should().BeEmpty("空 resolver 不得伪造 series");
    }

    [Fact]
    public void Remap_Rewrites_State_Without_Touching_Unknown_Fields()
    {
        var (vm, _, _) = ViewportFixture.New();
        var codec = new TraceViewerWorkspaceCodec(() => vm);

        var remapped = codec.RemapPersistedSourceIds(
            ViewportFixture.OriginalStateWithUnknown(),
            new Dictionary<string, string> { ["src:a"] = "src:b" });

        remapped["futureField"]!.GetValue<string>().Should().Be("keep");
        remapped["plottedSeries"]!.AsArray().Single()!["persistedSourceId"]!
            .GetValue<string>().Should().Be("src:b");
    }

    [Fact]
    public void Apply_Resets_Previous_Restore_Session_Before_Restore()
    {
        // Ruling P21：同一 codec 跨文档 Apply 必须重建恢复会话，
        // 旧文档的 UserRemoved 不得泄漏到新文档导致误删。
        var (vm, _, _) = ViewportFixture.New(("src:a", "runtime-a", "EngineData", "0x100", "RPM"));
        var codec = new TraceViewerWorkspaceCodec(() => vm);
        var context = ViewportFixture.Context(("src:a", "runtime-a"));
        vm.RestoreViewports(ViewportFixture.State(
            ("src:a", "EngineData", "0x100", "RPM", 1, 2, false, false)), context);
        vm.ChartViewModel.PlotResolver = _ => new ScottPlot.Plot();
        vm.NotifyPlotReady(vm.ChartViewModel.Series.Single().EffectiveKey);
        vm.SetPlotOptIn(vm.WatchedSignals.Single(r => r.SignalName == "RPM"), optIn: false);
        vm.UserRemovedViewportKeys.Should().ContainSingle("前置：旧文档已记录用户移除");

        codec.Apply("traceviewer", ViewportFixture.StateJson(
            ("src:a", "EngineData", "0x100", "RPM", 1, 2, false, false)),
            WorkspaceViewStateContext.Empty);

        vm.UserRemovedViewportKeys.Should().BeEmpty(
            "Apply 必须先重建会话，旧文档的移除记录不得泄漏");
    }

    [Fact]
    public void Capture_And_Apply_Throw_When_Vm_Is_Not_Materialized()
    {
        // Ruling：VM 未物化必须抛错，不得静默跳过或返回空 state。
        var codec = new TraceViewerWorkspaceCodec(() => null);

        var capture = () => codec.Capture(
            "traceviewer", new JsonObject(), WorkspaceViewStateContext.Empty);
        var apply = () => codec.Apply(
            "traceviewer", new JsonObject(), WorkspaceViewStateContext.Empty);

        capture.Should().Throw<InvalidOperationException>().WithMessage("*traceviewer*");
        apply.Should().Throw<InvalidOperationException>().WithMessage("*traceviewer*");
    }
}
