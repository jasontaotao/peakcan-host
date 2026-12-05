using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Tests.ViewModels.TraceViewerViewModelFlow;
using PeakCan.Host.App.Tests.Views;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.App.Workspace.Registry;
using ScottPlot.WPF;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// Task 13/16：traceviewer 生产 codec——Capture 基于原文三路合并、Apply 走恢复流、
/// Remap 只改持久身份；保存成功后由协调器通知 codec 把 Pending 转 Deferred。
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class TraceViewerWorkspaceCodecTests
{
    [Fact]
    public void Capture_Starts_From_Original_State_And_Keeps_Unknown_Fields()
    {
        var (vm, _, _) = ViewportFixture.New(("src:a", "runtime-a", "EngineData", "0x100", "RPM"));
        var codec = new TraceViewerWorkspaceCodec(
            () => vm, NullLogger<TraceViewerWorkspaceCodec>.Instance);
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
        var codec = new TraceViewerWorkspaceCodec(
            () => vm, NullLogger<TraceViewerWorkspaceCodec>.Instance);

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
        var codec = new TraceViewerWorkspaceCodec(
            () => vm, NullLogger<TraceViewerWorkspaceCodec>.Instance);

        var remapped = codec.RemapPersistedSourceIds(
            ViewportFixture.OriginalStateWithUnknown(),
            new Dictionary<string, string> { ["src:a"] = "src:b" });

        remapped["futureField"]!.GetValue<string>().Should().Be("keep");
        remapped["plottedSeries"]!.AsArray().Single()!["persistedSourceId"]!
            .GetValue<string>().Should().Be("src:b");
    }

    [Fact]
    public void Apply_Logs_Restore_Warnings_And_Pending_Without_Throwing()
    {
        // Finding 1：Apply 不得吞 RestoreViewports 的 report——未识别条目与未解析源
        // 都必须进日志，Pending > 0 还要有聚合行。
        var (vm, _, _) = ViewportFixture.New();
        var logger = new RecordingLogger<TraceViewerWorkspaceCodec>();
        var codec = new TraceViewerWorkspaceCodec(() => vm, logger);
        var state = JsonNode.Parse("""
            {
              "plottedSeries": [
                { "persistedSourceId": "src:a", "messageName": "EngineData",
                  "canIdHex": "0x100", "signalName": "RPM" },
                { "persistedSourceId": "not-a-valid-id" }
              ],
              "viewports": []
            }
            """)!;

        var act = () => codec.Apply(
            "traceviewer", state, WorkspaceViewStateContext.Empty);

        act.Should().NotThrow("恢复告警必须落日志，不得以异常打断文档应用");
        logger.Entries.Should().Contain(
            e => e.Level == LogLevel.Warning
                 && e.Message.Contains("ViewportEntryUnrecognized"),
            "未识别条目必须产生 warning");
        logger.Entries.Should().Contain(
            e => e.Level == LogLevel.Warning
                 && e.Message.Contains("ViewportSourceUnresolved"),
            "空 resolver 下未解析源必须产生 warning");
        logger.Entries.Should().Contain(
            e => e.Level == LogLevel.Warning
                 && e.Message.Contains("pending", StringComparison.OrdinalIgnoreCase),
            "Pending > 0 必须有一条聚合 warning");
    }

    [Fact]
    public void Apply_Resets_Previous_Restore_Session_Before_Restore()
    {
        // Ruling P21：同一 codec 跨文档 Apply 必须重建恢复会话，
        // 旧文档的 UserRemoved 不得泄漏到新文档导致误删。
        var (vm, _, _) = ViewportFixture.New(("src:a", "runtime-a", "EngineData", "0x100", "RPM"));
        var codec = new TraceViewerWorkspaceCodec(
            () => vm, NullLogger<TraceViewerWorkspaceCodec>.Instance);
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
        var codec = new TraceViewerWorkspaceCodec(
            () => null, NullLogger<TraceViewerWorkspaceCodec>.Instance);

        var capture = () => codec.Capture(
            "traceviewer", new JsonObject(), WorkspaceViewStateContext.Empty);
        var apply = () => codec.Apply(
            "traceviewer", new JsonObject(), WorkspaceViewStateContext.Empty);

        capture.Should().Throw<InvalidOperationException>().WithMessage("*traceviewer*");
        apply.Should().Throw<InvalidOperationException>().WithMessage("*traceviewer*");
    }

    // ---------- Task 16：保存转 Deferred、用户移除与逐项合并 ----------

    [Fact]
    public void Save_PendingBecomesDeferred_AllowsNewLiveCapture()
    {
        // Ruling P8：fixture 只含 live 源 src:new；保存 state 引用未映射的 src:gone，
        // 使 Pending 真实存在且没有 series（不能用已解析的 src:a，P22 下它是 Built）。
        var (vm, _, _) = ViewportFixture.New(
            ("src:new", "runtime-new", "EngineTemp", "0x101", "Temp"));
        vm.RestoreViewports(
            ViewportFixture.State(
                ("src:gone", "EngineData", "0x100", "RPM", 1, 2, false, false)),
            ViewportFixture.Context(("src:new", "runtime-new")));
        vm.IsViewportRestoreActive.Should().BeTrue(
            "前置：src:gone 未映射，真实 Pending 且无 series");
        vm.ChartViewModel.Series.Should().BeEmpty();

        var (coordinator, _, store, path) = CoordinatorWithCodec(vm);
        coordinator.SetCurrentDocumentForTest(
            DocumentWithViewportStateEntries(("src:gone", "EngineData", 1, 2)), path);
        var result = coordinator.SaveCore();
        result.Ok.Should().BeTrue(result.Message);
        vm.IsViewportRestoreActive.Should().BeFalse(
            "保存成功后 Pending 必须转 DeferredOriginal");

        // 保存后新增的 live 曲线必须能正常捕获（只有它参与 live 侧）。
        vm.SetPlotOptIn(vm.WatchedSignals.Single(r => r.SignalName == "Temp"), optIn: true);
        var live = vm.CaptureViewportSeries(
            ViewportFixture.Context(("src:new", "runtime-new")));

        live.Should().HaveCount(1, "Deferred 原项无 series，只有新 live 曲线参与捕获");
        live.Single().PersistedSourceId.Should().Be("src:new");

        // 保存文档同时保留 Deferred 原项（无用户移除信号时不得删除）。
        var saved = store.Load(path);
        saved.Document.Should().NotBeNull(saved.Message);
        var state = saved.Document!.Views.Single(v => v.InstanceId == "traceviewer").State;
        state["viewports"]!.AsArray().Should().ContainSingle(
            "Deferred 原项没有用户移除时必须保留原文");
        state["viewports"]!.AsArray().Single()!["persistedSourceId"]!
            .GetValue<string>().Should().Be("src:gone");
    }

    [Fact]
    public void DeferredOriginal_NoGlobalSyncSuppression()
    {
        // R24b：保存后 Deferred 必须解除 SyncXAxis 抑制。断言落在真实同步结果上，
        // 而不是只看状态字段。
        var (vm, registry, _) = ViewportFixture.New(
            ("src:new", "runtime-new", "EngineTemp", "0x101", "Temp"));
        vm.RestoreViewports(
            ViewportFixture.State(
                ("src:gone", "EngineData", "0x100", "RPM", 1, 2, false, false)),
            ViewportFixture.Context(("src:new", "runtime-new")));

        var (coordinator, _, _, path) = CoordinatorWithCodec(vm);
        coordinator.SetCurrentDocumentForTest(
            DocumentWithViewportStateEntries(("src:gone", "EngineData", 1, 2)), path);
        var saved = coordinator.SaveCore();
        saved.Ok.Should().BeTrue(saved.Message);
        vm.IsViewportRestoreActive.Should().BeFalse("Deferred 项不再处于恢复事务");
        vm.UserRemovedViewportKeys.Should().BeEmpty();

        // 生产路径：绘制新的 live 曲线后触发 SourcesChanged，未被抑制时必须同步 X。
        var plot = new ScottPlot.Plot();
        vm.ChartViewModel.PlotResolver = _ => plot;
        vm.SetPlotOptIn(vm.WatchedSignals.Single(r => r.SignalName == "Temp"), optIn: true);
        plot.Axes.SetLimitsX(5, 6);

        registry.SourcesChanged += Raise.Event<Action>();

        plot.Axes.Bottom.Min.Should().Be(0, "Deferred 不再抑制用户源变更的 X 同步");
        plot.Axes.Bottom.Max.Should().Be(1);
    }

    [Fact]
    public void Save_Failure_KeepsPending()
    {
        // 协调器保存失败时不得调用 OnWorkspaceSaved。
        var (vm, _, _) = ViewportFixture.New(
            ("src:new", "runtime-new", "EngineTemp", "0x101", "Temp"));
        vm.RestoreViewports(
            ViewportFixture.State(
                ("src:gone", "EngineData", "0x100", "RPM", 1, 2, false, false)),
            ViewportFixture.Context(("src:new", "runtime-new")));
        var (coordinator, _, _, path) = CoordinatorWithCodec(vm);
        coordinator.SetCurrentDocumentForTest(
            DocumentWithViewportStateEntries(("src:gone", "EngineData", 1, 2)), path);
        // 让写盘失败（目标被目录占用）。
        Directory.CreateDirectory(path);

        var result = coordinator.SaveCore();

        result.Ok.Should().BeFalse();
        vm.IsViewportRestoreActive.Should().BeTrue("保存失败必须保持 Pending 与同步抑制");
    }

    [Fact]
    public void SaveAs_PendingBecomesDeferred_OnlyAfterSuccessfulWrite()
    {
        var (vm, _, _) = ViewportFixture.New(
            ("src:new", "runtime-new", "EngineTemp", "0x101", "Temp"));
        vm.RestoreViewports(
            ViewportFixture.State(
                ("src:gone", "EngineData", "0x100", "RPM", 1, 2, false, false)),
            ViewportFixture.Context(("src:new", "runtime-new")));
        var (coordinator, _, _, path) = CoordinatorWithCodec(vm);
        coordinator.SetCurrentDocumentForTest(
            DocumentWithViewportStateEntries(("src:gone", "EngineData", 1, 2)), path);
        var newPath = Path.Combine(Path.GetDirectoryName(path)!, "saved-as.pcworkspace.json");

        var result = coordinator.SaveAsCore(newPath);

        result.Ok.Should().BeTrue(result.Message);
        vm.IsViewportRestoreActive.Should().BeFalse("另存为成功后同样必须转 Deferred");
    }

    [Fact]
    public void PartialSeriesRestore_Save_KeepsFailedItems_AndLiveAxes()
    {
        // R19：逐项三路合并。整视图 pin 会让成功项留在旧轴；整视图覆盖会删失败项。
        var (vm, _, _) = ViewportFixture.New(
            ("src:a", "runtime-a", "EngineData", "0x100", "RPM"));
        var context = ViewportFixture.Context(("src:a", "runtime-a"));
        var plot = new ScottPlot.Plot();
        vm.ChartViewModel.PlotResolver = _ => plot;
        vm.RestoreViewports(ViewportFixture.State(
            ("src:a", "EngineData", "0x100", "RPM", 1, 2, false, false),
            ("src:gone", "EngineData", "0x100", "RPM", 3, 4, false, false)), context);
        vm.ChartViewModel.Series.Should().ContainSingle();
        var effectiveKey = vm.ChartViewModel.Series.Single().EffectiveKey;
        vm.NotifyPlotReady(effectiveKey);
        plot.Axes.SetLimitsX(5, 6);

        var (coordinator, _, store, path) = CoordinatorWithCodec(vm);
        SetSourceResolverForTest(coordinator, ("src:a", "runtime-a"));
        coordinator.SetCurrentDocumentForTest(
            DocumentWithViewportStateEntries(
                ("src:a", "EngineData", 1, 2),
                ("src:gone", "EngineData", 3, 4)), path);

        var result = coordinator.SaveCore();
        result.Ok.Should().BeTrue(result.Message);

        var saved = store.Load(path);
        saved.Document.Should().NotBeNull(saved.Message);
        var state = saved.Document!.Views.Single(v => v.InstanceId == "traceviewer").State;
        var viewports = state["viewports"]!.AsArray();
        viewports.Should().HaveCount(2, "失败项原文必须保留，成功项不得被整视图 pin");
        viewports.Single(v => v!["persistedSourceId"]!.GetValue<string>() == "src:a")!
            ["xMin"]!.GetValue<double>().Should().Be(5, "成功项必须写回 live 轴");
        viewports.Single(v => v!["persistedSourceId"]!.GetValue<string>() == "src:a")!
            ["xMax"]!.GetValue<double>().Should().Be(6);
        viewports.Single(v => v!["persistedSourceId"]!.GetValue<string>() == "src:gone")!
            ["xMin"]!.GetValue<double>().Should().Be(3, "失败项轴原文不得改写");
        viewports.Single(v => v!["persistedSourceId"]!.GetValue<string>() == "src:gone")!
            ["xMax"]!.GetValue<double>().Should().Be(4);
    }

    [Fact]
    public void BuiltThenApplyFailed_KeepsOriginal()
    {
        // R27a：ApplyViewportTo 返回 false 时状态保持 PlotReady；保存不得删除原项。
        var (vm, _, _) = ViewportFixture.New(
            ("src:a", "runtime-a", "EngineData", "0x100", "RPM"));
        var context = ViewportFixture.Context(("src:a", "runtime-a"));
        vm.ChartViewModel.PlotResolver = _ => null;
        vm.RestoreViewports(ViewportFixture.State(
            ("src:a", "EngineData", "0x100", "RPM", 1, 2, false, false)), context);
        var effectiveKey = vm.ChartViewModel.Series.Single().EffectiveKey;

        vm.NotifyPlotReady(effectiveKey);

        vm.AppliedViewportCountForTest.Should().Be(0, "PlotResolver 无 Plot，Apply 必须失败");
        vm.IsViewportRestorePending(effectiveKey).Should().BeTrue(
            "Apply 失败保持非 Applied，等待下一次 Loaded");

        // 未 Applied 的项即使被 Unplot 也不算用户移除（R27a：删除判据不得放宽到 Built/PlotReady）。
        vm.SetPlotOptIn(vm.WatchedSignals.Single(r => r.SignalName == "RPM"), optIn: false);
        vm.UserRemovedViewportKeys.Should().BeEmpty(
            "Apply 失败后的 Unplot 不是已落定的用户移除信号");

        var (coordinator, _, store, path) = CoordinatorWithCodec(vm);
        SetSourceResolverForTest(coordinator, ("src:a", "runtime-a"));
        coordinator.SetCurrentDocumentForTest(
            DocumentWithViewportStateEntries(("src:a", "EngineData", 1, 2)), path);
        var result = coordinator.SaveCore();

        result.Ok.Should().BeTrue(result.Message);
        vm.UserRemovedViewportKeys.Should().BeEmpty("Apply 失败不是用户移除");
        var state = store.Load(path).Document!
            .Views.Single(v => v.InstanceId == "traceviewer").State;
        state["plottedSeries"]!.AsArray().Should().ContainSingle("Built 项不得因 Apply 失败被删");
        state["viewports"]!.AsArray().Single()!["xMin"]!.GetValue<double>()
            .Should().Be(1, "原保存轴必须保留");
        vm.IsViewportRestorePending(effectiveKey).Should().BeTrue(
            "P22：Built/PlotReady 不因保存降级为 Deferred");
    }

    [Fact]
    public void DeferredOriginal_NotDeletedWithoutUserRemove()
    {
        // R27b：Deferred 无用户信号时连续保存必须保留原项。
        var (vm, _, _) = ViewportFixture.New();
        vm.RestoreViewports(
            ViewportFixture.State(
                ("src:gone", "EngineData", "0x100", "RPM", 1, 2, false, false)),
            ViewportFixture.Context());
        var (coordinator, _, store, path) = CoordinatorWithCodec(vm);
        coordinator.SetCurrentDocumentForTest(
            DocumentWithViewportStateEntries(("src:gone", "EngineData", 1, 2)), path);

        coordinator.SaveCore().Ok.Should().BeTrue();
        vm.IsViewportRestoreActive.Should().BeFalse("首个成功保存后已转 Deferred");
        vm.UserRemovedViewportKeys.Should().BeEmpty();

        coordinator.SaveCore().Ok.Should().BeTrue();
        var state = store.Load(path).Document!
            .Views.Single(v => v.InstanceId == "traceviewer").State;

        state["plottedSeries"]!.AsArray().Should().ContainSingle(
            "Deferred 项没有用户移除信号，保存不得删除");
        state["viewports"]!.AsArray().Single()!["xMin"]!.GetValue<double>()
            .Should().Be(1);
    }

    [Fact]
    public void Codec_Apply_Failure_Keeps_Original_State_On_Save()
    {
        var codecs = new WorkspaceViewStateCodecRegistry();
        codecs.Register("traceviewer", new ThrowingApplyCodec());
        var (coordinator, shell, store, path) = EmptyCoordinator(codecs);
        coordinator.SetCurrentDocumentForTest(
            DocumentWithViewerState("""{"saved":1,"futureField":"keep"}"""), path);

        // 替身的 Capture 返回污染值：只有失败视图的 pin 记账生效时，保存才会写回
        // 原始 {"saved":1}；删除记账后保存将改走 live 捕获得到 999（R29）。
        shell.RaiseViewMaterialized("traceviewer"); // codec.Apply 抛错 → pin 原 state

        var result = coordinator.SaveCore();

        result.Ok.Should().BeTrue(result.Message);
        var state = store.Load(path).Document!
            .Views.Single(v => v.InstanceId == "traceviewer").State;
        state["saved"]!.GetValue<int>().Should().Be(1, "Apply 失败后保存必须保留原始 state");
        state["futureField"]!.GetValue<string>().Should().Be("keep");
    }

    [Fact]
    public void RemapPersistedSourceIds_UseAsNew()
    {
        var (vm, _, _) = ViewportFixture.New();
        var codec = new TraceViewerWorkspaceCodec(
            () => vm, NullLogger<TraceViewerWorkspaceCodec>.Instance);

        var remapped = codec.RemapPersistedSourceIds(
            ViewportFixture.OriginalStateWithUnknown(),
            new Dictionary<string, string> { ["src:a"] = "src:b" });

        remapped["plottedSeries"]!.AsArray().Single()!["persistedSourceId"]!
            .GetValue<string>().Should().Be("src:b");
        remapped["viewports"]!.AsArray().Single()!["persistedSourceId"]!
            .GetValue<string>().Should().Be("src:b");
        remapped["futureField"]!.GetValue<string>().Should().Be("keep");
    }

    // ---------- Task 16 / Ruling P25：真实 TraceViewer VM 集成 ----------

    [Fact]
    public async Task TraceViewer_Viewport_RoundTrips_Through_Real_Open()
    {
        var persisted = WorkspaceStartupDocuments.PersistedSourceId;
        var (vm, _, _) = ViewportFixture.New(
            (persisted, "runtime-a", "EngineData", "0x100", "RPM"));
        var codec = new TraceViewerWorkspaceCodec(
            () => vm, NullLogger<TraceViewerWorkspaceCodec>.Instance);
        var codecs = new WorkspaceViewStateCodecRegistry();
        codecs.Register("traceviewer", codec);
        var shell = new TestWorkspaceShellAdapter();
        var (coordinator, store, path, fingerprint) = CoordinatorWithShell(shell, codecs);
        var document = DocumentWithViewportState(
            persisted, fingerprint, "EngineData");
        store.Save(document, path).Ok.Should().BeTrue();

        var opened = await coordinator.OpenAsync(path, null);
        opened.Ok.Should().BeTrue(opened.Message);

        // Open 重建 series；轴必须延迟到 Plot Loaded 才应用。
        vm.ChartViewModel.Series.Should().ContainSingle("Apply 必须按持久身份重建 series");
        var series = vm.ChartViewModel.Series.Single();
        vm.IsViewportRestorePending(series.EffectiveKey).Should().BeTrue(
            "延迟 Apply：Plot Loaded 之前不得应用轴");

        TraceViewerViewLifecycleTests.RunSta(() =>
        {
            var plot = new WpfPlot { DataContext = series };
            TraceViewerViewLifecycleTests.InvokeLoaded(new TraceViewerView(vm), plot);

            plot.Plot.Axes.Bottom.Min.Should().Be(1.5);
            plot.Plot.Axes.Bottom.Max.Should().Be(7.5);
            vm.AppliedViewportCountForTest.Should().Be(1, "延迟 Apply 恰好一次");
            vm.ChartViewModel.Series.Single().IsFocused.Should().BeTrue(
                "保存的 focus 标志必须恢复");

            // 用户继续缩放：保存必须写回真实轴值，而不是原保存值。
            plot.Plot.Axes.SetLimitsX(3.25, 9.75);
        });

        shell.Views.Add(new WorkspaceLiveView(
            "traceviewer", "traceviewer", ViewInstanceState.Visible));
        var saved = coordinator.SaveCore();
        saved.Ok.Should().BeTrue(saved.Message);

        var reloaded = store.Load(path);
        reloaded.Document.Should().NotBeNull(reloaded.Message);
        var state = reloaded.Document!.Views.Single(v => v.InstanceId == "traceviewer").State;
        var viewport = state["viewports"]!.AsArray().Single(v =>
            v!["signalName"]!.GetValue<string>() == "RPM");
        viewport!["xMin"]!.GetValue<double>().Should().Be(3.25, "保存必须写回真实轴值");
        viewport!["xMax"]!.GetValue<double>().Should().Be(9.75);
        state.ToJsonString().Should().NotContain("runtime-a", "运行时 ID 永不下盘");
    }

    [Fact]
    public async Task TraceViewer_Viewport_RoundTrips_Without_MessageName_Prefix()
    {
        // 保存 key 的 messageName 为空时，必须按报文 ID 回退解析并恢复。
        var persisted = WorkspaceStartupDocuments.PersistedSourceId;
        var (vm, _, _) = ViewportFixture.New(
            (persisted, "runtime-a", "EngineData", "0x100", "RPM"));
        var codec = new TraceViewerWorkspaceCodec(
            () => vm, NullLogger<TraceViewerWorkspaceCodec>.Instance);
        var codecs = new WorkspaceViewStateCodecRegistry();
        codecs.Register("traceviewer", codec);
        var shell = new TestWorkspaceShellAdapter();
        var (coordinator, store, path, fingerprint) = CoordinatorWithShell(shell, codecs);
        var document = DocumentWithViewportState(persisted, fingerprint, messageName: "");
        store.Save(document, path).Ok.Should().BeTrue();

        var opened = await coordinator.OpenAsync(path, null);

        opened.Ok.Should().BeTrue(opened.Message);
        vm.ChartViewModel.Series.Should().ContainSingle("无报文名前缀的 key 必须回退裸 ID 解析");
        var series = vm.ChartViewModel.Series.Single();
        TraceViewerViewLifecycleTests.RunSta(() =>
        {
            var plot = new WpfPlot { DataContext = series };
            TraceViewerViewLifecycleTests.InvokeLoaded(new TraceViewerView(vm), plot);
            plot.Plot.Axes.Bottom.Min.Should().Be(1.5);
            plot.Plot.Axes.Bottom.Max.Should().Be(7.5);
        });

        vm.AppliedViewportCountForTest.Should().Be(1);
    }

    [Fact]
    public void Remove_Recreate_TraceViewer_ReappliesViewportState()
    {
        // Ruling P25：真实 VM + 生产 codec + 壳事件路径。Remove 前捕获 live 轴，
        // Recreate 后新 VM 必须重放关闭前的状态，而不是文档里的旧轴。
        var (vm, _, _) = ViewportFixture.New(
            ("src:a", "runtime-a", "EngineData", "0x100", "RPM"));
        var holder = new VmHolder(vm);
        var codec = new TraceViewerWorkspaceCodec(
            () => holder.Vm, NullLogger<TraceViewerWorkspaceCodec>.Instance);
        var codecs = new WorkspaceViewStateCodecRegistry();
        codecs.Register("traceviewer", codec);
        var (coordinator, shell, _, path) = EmptyCoordinator(codecs);
        SetSourceResolverForTest(coordinator, ("src:a", "runtime-a"));
        var documentState = ViewportFixture.StateJson(
            ("src:a", "EngineData", "0x100", "RPM", 2, 8, false, false));
        coordinator.SetCurrentDocumentForTest(
            DocumentWithViewerState(documentState.ToJsonString()), path);
        shell.Close = id =>
        {
            shell.Views.RemoveAll(v => string.Equals(v.InstanceId, id, StringComparison.Ordinal));
            return true;
        };

        // 初始 live：恢复并应用 2..8，随后用户缩放到 5..9。
        var plot = new ScottPlot.Plot();
        vm.ChartViewModel.PlotResolver = _ => plot;
        vm.RestoreViewports(
            TraceViewerViewportState.Parse(documentState),
            ViewportFixture.Context(("src:a", "runtime-a")));
        var initialKey = vm.ChartViewModel.Series.Single().EffectiveKey;
        vm.NotifyPlotReady(initialKey);
        plot.Axes.SetLimitsX(5, 9);

        shell.CloseView("traceviewer"); // 壳在 Dispose 前触发 ViewRemoving → 捕获 5..9

        holder.Vm = ViewportFixture.New(
            ("src:a", "runtime-a", "EngineData", "0x100", "RPM")).Vm;
        shell.RaiseViewMaterialized("traceviewer"); // 新 VM 按缓存 state 重放

        var recreated = holder.Vm.ChartViewModel.Series.Should().ContainSingle(
            "重开必须重建 series 且不重复").Subject;
        TraceViewerViewLifecycleTests.RunSta(() =>
        {
            var recreatedPlot = new WpfPlot { DataContext = recreated };
            TraceViewerViewLifecycleTests.InvokeLoaded(
                new TraceViewerView(holder.Vm), recreatedPlot);

            recreatedPlot.Plot.Axes.Bottom.Min.Should().Be(5,
                "重建后必须应用关闭前捕获的 live 轴，而不是文档旧轴 2..8");
            recreatedPlot.Plot.Axes.Bottom.Max.Should().Be(9);
        });
        holder.Vm.AppliedViewportCountForTest.Should().Be(1);
    }

    // ---------- 辅助夹具 ----------

    /// <summary>Finding 1：捕获 codec Apply 的日志条目（Level + 渲染后的消息）。</summary>
    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    /// <summary>真实 VM 的可替换持有者：Remove 后 provider 指向新 VM（生产 Recreate 形状）。</summary>
    private sealed class VmHolder(TraceViewerViewModel vm)
    {
        public TraceViewerViewModel Vm { get; set; } = vm;
    }

    /// <summary>Task 16 测试编号：带生产 traceviewer codec 的协调器（含壳与临时目标）。</summary>
    private static (WorkspaceCoordinator Coordinator, TestWorkspaceShellAdapter Shell,
        WorkspaceStore Store, string Path) CoordinatorWithCodec(TraceViewerViewModel vm)
    {
        var codecs = new WorkspaceViewStateCodecRegistry();
        codecs.Register("traceviewer", new TraceViewerWorkspaceCodec(
            () => vm, NullLogger<TraceViewerWorkspaceCodec>.Instance));
        return EmptyCoordinator(codecs);
    }

    private static (WorkspaceCoordinator Coordinator, TestWorkspaceShellAdapter Shell,
        WorkspaceStore Store, string Path) EmptyCoordinator(WorkspaceViewStateCodecRegistry codecs)
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "ws.pcworkspace.json");
        var store = new WorkspaceStore(new WorkspaceFileStore());
        var shell = new TestWorkspaceShellAdapter();
        shell.Views.Add(new WorkspaceLiveView(
            "traceviewer", "traceviewer", ViewInstanceState.Visible));
        shell.Capture = () => new WorkspaceDockTree(
            DockNodeJson.Write(new DockLeaf("traceviewer")), "traceviewer", [], null);
        var session = new WorkspaceSession();
        session.SetWorkspace(path);
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(), codecs,
            session, shell, new AlwaysSavePrompt(), new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance);
        return (coordinator, shell, store, path);
    }

    /// <summary>
    /// 打开往返夹具：真实 a.asc + 匹配指纹 + 单 binding 候选，使 Plan 无需用户决策。
    /// 任务书附录用 "src:a" 且无指纹，会被资源解析/计划器判为非法或需要决策；
    /// 这里按生产校验形状最小适配。
    /// </summary>
    private static (WorkspaceCoordinator Coordinator, WorkspaceStore Store,
        string Path, string Fingerprint) CoordinatorWithShell(
        TestWorkspaceShellAdapter shell, WorkspaceViewStateCodecRegistry codecs)
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "ws.pcworkspace.json");
        var sourcePath = Path.Combine(directory.FullName, "a.asc");
        File.WriteAllText(sourcePath, "workspace round-trip payload");
        var fingerprint = new Sha256WorkspaceContentHasher()
            .ComputeAsync(sourcePath).GetAwaiter().GetResult()!;
        var store = new WorkspaceStore(new WorkspaceFileStore());
        var bindingPersisted = WorkspaceStartupDocuments.PersistedSourceId;
        var bindingKey = "binding:TraceViewer:" + bindingPersisted;

        var host = Substitute.For<IWorkspaceRecoveryHost>();
        host.InspectAsync(
                Arg.Any<WorkspaceResourceParseResult>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new WorkspaceRecoveryInspection(
                new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>(
                    StringComparer.Ordinal)
                {
                    [bindingKey] = [new WorkspaceLocatorCandidate("runtime-a", null, fingerprint, 0)],
                },
                new Dictionary<string, TraceSessionBundleDto>(),
                new Dictionary<string, string>())));
        var binding = new WorkspaceSessionBinding(
            "r1", "traceviewer", WorkspaceSourceDomain.TraceViewer, "TraceViewer",
            bindingPersisted, null, fingerprint, null, null, null, null, new JsonObject());
        host.StageAsync(
                Arg.Any<WorkspaceRecoveryInspection>(), Arg.Any<WorkspaceRestorePlan>(),
                Arg.Any<WorkspaceDecisionSet>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new WorkspaceStagedSession(
                trace: null, replay: null, warnings: [], bindings: [binding],
                restoredResourceIds: ["r1"], restoredBindingKeys: [binding.Key],
                bindingRuntimeSourceIds: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [binding.Key] = "runtime-a",
                },
                unresolvedBindingKeys: [])));
        var choicePrompt = Substitute.For<IWorkspaceResourceChoicePrompt>();
        choicePrompt.Ask(Arg.Any<WorkspaceRestorePlan>(), Arg.Any<System.Windows.Window?>())
            .Returns(WorkspaceResourceChoiceResult.Cancel());
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(), codecs,
            new WorkspaceSession(), shell, new AlwaysSavePrompt(), new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance, host, choicePrompt,
            new Sha256WorkspaceContentHasher());
        return (coordinator, store, path, fingerprint);
    }

    /// <summary>把打开侧身份装进协调器（生产由 Open/Staging 安装；本夹具直接注入）。</summary>
    private static void SetSourceResolverForTest(
        WorkspaceCoordinator coordinator, params (string Persisted, string Runtime)[] pairs)
    {
        var resolver = new WorkspaceSourceIdentityResolver(pairs.Select(p => (
            WorkspaceSourceDomain.TraceViewer, "traceviewer", p.Persisted, p.Runtime)));
        typeof(WorkspaceCoordinator)
            .GetField("_sourceResolver", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(coordinator, resolver);
    }

    /// <summary>带资源/binding 的打开文档（Task 11 持久形状）。</summary>
    private static WorkspaceDocument DocumentWithViewportState(
        string persisted, string fingerprint, string messageName,
        double xMin = 1.5, double xMax = 7.5, bool isFocused = true, bool isCollapsed = false)
    {
        var series = Identity(persisted, messageName);
        var viewport = Identity(persisted, messageName);
        viewport["xMin"] = xMin;
        viewport["xMax"] = xMax;
        viewport["isFocused"] = isFocused;
        viewport["isCollapsed"] = isCollapsed;
        var state = new JsonObject
        {
            ["plottedSeries"] = new JsonArray(series),
            ["viewports"] = new JsonArray(viewport),
        };

        return new WorkspaceDocument(
            1, "ws", null,
            [new WorkspaceViewEntry(
                "traceviewer", "traceviewer", WorkspaceLifecycle.Visible, state, null)],
            new WorkspaceDockTree(
                DockNodeJson.Write(new DockLeaf("traceviewer")), "traceviewer", [], null),
            null,
            [JsonNode.Parse($$"""
                {"id":"r1","kind":"asc","path":"a.asc","pathKind":"relative","fingerprint":"{{fingerprint}}"}
                """)!.AsObject()],
            [JsonNode.Parse($$"""
                {"resourceId":"r1","viewInstance":"traceviewer","sourceDomain":"TraceViewer","persistedSourceId":"{{persisted}}","sourceFingerprint":"{{fingerprint}}"}
                """)!.AsObject()],
            null, null, new JsonArray(), new JsonObject(), null, null);
    }

    /// <summary>无资源区的当前文档：仅供协调器保存合并测试注入原文。</summary>
    private static WorkspaceDocument DocumentWithViewportStateEntries(
        params (string Persisted, string Message, double XMin, double XMax)[] entries)
    {
        var series = new JsonArray();
        var viewports = new JsonArray();
        foreach (var entry in entries)
        {
            series.Add(Identity(entry.Persisted, entry.Message));
            var viewport = Identity(entry.Persisted, entry.Message);
            viewport["xMin"] = entry.XMin;
            viewport["xMax"] = entry.XMax;
            viewport["isFocused"] = false;
            viewport["isCollapsed"] = false;
            viewports.Add(viewport);
        }

        var state = new JsonObject
        {
            ["plottedSeries"] = series,
            ["viewports"] = viewports,
        };
        return DocumentWithViewerState(state.ToJsonString());
    }

    private static WorkspaceDocument DocumentWithViewerState(string stateJson)
        => new(
            1, "ws", null,
            [new WorkspaceViewEntry(
                "traceviewer", "traceviewer", WorkspaceLifecycle.Visible,
                JsonNode.Parse(stateJson)!, null)],
            new WorkspaceDockTree(
                DockNodeJson.Write(new DockLeaf("traceviewer")), "traceviewer", [], null),
            null, new JsonArray(), new JsonArray(), null, null,
            new JsonArray(), new JsonObject(), null, null);

    private static JsonObject Identity(string persisted, string messageName) => new()
    {
        ["persistedSourceId"] = persisted,
        ["messageName"] = messageName,
        ["canIdHex"] = "0x100",
        ["signalName"] = "RPM",
    };

    private sealed class ThrowingApplyCodec : IWorkspaceViewStateCodec
    {
        /// <summary>
        /// 污染捕获值：Apply 失败后若协调器没有 pin 原始 state，保存会走这条
        /// live 捕获并写出 999，使 pin 记账成为可观察差异（R29）。
        /// </summary>
        public JsonNode Capture(
            string instanceId, JsonNode originalState, WorkspaceViewStateContext context)
            => new JsonObject { ["saved"] = 999, ["futureField"] = "polluted" };

        public void Apply(string instanceId, JsonNode state, WorkspaceViewStateContext context)
            => throw new InvalidOperationException("apply boom");

        public JsonNode RemapPersistedSourceIds(
            JsonNode state, IReadOnlyDictionary<string, string> persistedSourceIdRemap)
            => state.DeepClone();
    }
}
