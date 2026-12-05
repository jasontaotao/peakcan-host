using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using ScottPlot;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Core.Replay;
using Xunit;
using FrameFlags = PeakCan.HIL.Core.FrameFlags;
using ValueType = PeakCan.HIL.Core.Dbc.ValueType;

namespace PeakCan.Host.App.Tests.ViewModels.TraceViewerViewModelFlow;

/// <summary>
/// Task 12：viewport 恢复流——按持久身份重建 series、每 series 状态机与轴抑制。
/// </summary>
public class ViewportRestoreFlowTests
{
    [Fact]
    public void Restore_Rebuilds_Series_From_Persisted_Identity_And_Applies_Axis_On_PlotReady()
    {
        var (vm, _, _) = ViewportFixture.New(("src:a", "runtime-a", "EngineData", "0x100", "RPM"));
        var context = ViewportFixture.Context(("src:a", "runtime-a"));
        var plot = new ScottPlot.Plot();
        vm.ChartViewModel.PlotResolver = _ => plot;
        var saved = ViewportFixture.State(
            ("src:a", "EngineData", "0x100", "RPM", 1.5, 7.5, true, false));

        var report = vm.RestoreViewports(saved, context);

        report.Rebuilt.Should().Be(1);
        vm.ChartViewModel.Series.Should().ContainSingle();
        vm.ChartViewModel.Series[0].EffectiveKey.Should().Contain("runtime-a");
        vm.IsViewportRestoreActive.Should().BeTrue("PlotReady 之前仍是 Pending");
        vm.AppliedViewportCountForTest.Should().Be(0,
            "RestoreViewports 不得自动触发 NotifyPlotReady");

        vm.NotifyPlotReady(vm.ChartViewModel.Series[0].EffectiveKey);

        plot.Axes.Bottom.Min.Should().Be(1.5);
        plot.Axes.Bottom.Max.Should().Be(7.5);
        vm.ChartViewModel.Series[0].IsFocused.Should().BeTrue();
        vm.IsViewportRestoreActive.Should().BeFalse();
        vm.AppliedViewportCountForTest.Should().Be(1);
    }

    [Fact]
    public void Restore_Unknown_Source_Keeps_Original_And_Warns()
    {
        var (vm, _, _) = ViewportFixture.New();
        var saved = ViewportFixture.State(
            ("src:missing", "EngineData", "0x100", "RPM", 1, 2, false, false));

        var report = vm.RestoreViewports(saved, ViewportFixture.Context());

        report.Rebuilt.Should().Be(0);
        report.Warnings.Should().ContainMatch("*src:missing*");
        report.Pending.Should().Be(1);
        vm.ChartViewModel.Series.Should().BeEmpty();
    }

    [Fact]
    public void TwoSeries_With_Different_Axes_Both_Survive()
    {
        var (vm, _, _) = ViewportFixture.New(
            ("src:a", "runtime-a", "EngineData", "0x100", "RPM"),
            ("src:b", "runtime-b", "EngineTemp", "0x101", "Temp"));
        var plots = new Dictionary<string, ScottPlot.Plot>();
        vm.ChartViewModel.PlotResolver = key => plots.GetValueOrDefault(key);
        var saved = ViewportFixture.State(
            ("src:a", "EngineData", "0x100", "RPM", 1, 2, false, false),
            ("src:b", "EngineTemp", "0x101", "Temp", 10, 20, false, false));

        vm.RestoreViewports(
            saved, ViewportFixture.Context(("src:a", "runtime-a"), ("src:b", "runtime-b")));
        foreach (var series in vm.ChartViewModel.Series)
        {
            plots[series.EffectiveKey] = new ScottPlot.Plot();
            vm.NotifyPlotReady(series.EffectiveKey);
        }

        var a = vm.ChartViewModel.Series.Single(s => s.SourceId == "runtime-a");
        var b = vm.ChartViewModel.Series.Single(s => s.SourceId == "runtime-b");
        plots[a.EffectiveKey].Axes.Bottom.Min.Should().Be(1);
        plots[a.EffectiveKey].Axes.Bottom.Max.Should().Be(2);
        plots[b.EffectiveKey].Axes.Bottom.Min.Should().Be(10);
        plots[b.EffectiveKey].Axes.Bottom.Max.Should().Be(20);
    }

    [Fact]
    public void SourcesChanged_During_Restore_Does_Not_Sync_Axes()
    {
        var (vm, registry, _) = ViewportFixture.New(
            ("src:a", "runtime-a", "EngineData", "0x100", "RPM"));
        var plot = new ScottPlot.Plot();
        vm.ChartViewModel.PlotResolver = _ => plot;
        vm.RestoreViewports(
            ViewportFixture.State(
                ("src:a", "EngineData", "0x100", "RPM", 1, 2, false, false)),
            ViewportFixture.Context(("src:a", "runtime-a")));
        var series = vm.ChartViewModel.Series.Single();
        vm.NotifyPlotReady(series.EffectiveKey);
        plot.Axes.SetLimitsX(1, 2);

        registry.SourcesChanged += Raise.Event<Action>();

        plot.Axes.Bottom.Min.Should().Be(1);
        plot.Axes.Bottom.Max.Should().Be(2);
    }

    [Fact]
    public void Restore_Extended_Message_Derives_Format_From_Parsed_Message_Not_Key_Length()
    {
        // DBC 报文是扩展帧（merged Id 带 bit31），但保存键沿用 AddToWatch 的 3 位
        // 裸 ID 形态 "0x100"；格式必须取解析出的 msg.Id bit31，否则会按标准帧
        // 过滤帧 → 零帧，恢复失败。
        var (vm, _, _) = ViewportFixture.New(
            ("src:ext", "runtime-ext", "J1939Data", "0x00000100", "ExtSignal"));
        var context = ViewportFixture.Context(("src:ext", "runtime-ext"));
        var plot = new ScottPlot.Plot();
        vm.ChartViewModel.PlotResolver = _ => plot;
        var saved = ViewportFixture.State(
            ("src:ext", "J1939Data", "0x100", "ExtSignal", 3, 4, false, false));

        var report = vm.RestoreViewports(saved, context);

        report.Rebuilt.Should().Be(1,
            "扩展帧必须按 msg.Id 的 IDE 位匹配，而不是 canIdHex 字符串长度");
        vm.ChartViewModel.Series.Should().ContainSingle();
        var series = vm.ChartViewModel.Series[0];
        series.EffectiveKey.Should().Contain("runtime-ext");
        series.EffectiveKey.Should().Contain("J1939Data");

        vm.NotifyPlotReady(series.EffectiveKey);
        plot.Axes.Bottom.Min.Should().Be(3);
        plot.Axes.Bottom.Max.Should().Be(4);
    }

    [Fact]
    public void MarkSavedAndDeferPending_Keeps_Built_So_Late_PlotReady_Applies_Saved_Axis()
    {
        // Ruling P22：只有真正 Pending 项转 Deferred；Built/PlotReady 的 Plot 可能
        // 晚到，保存轴仍必须能应用。
        var (vm, _, _) = ViewportFixture.New(
            ("src:a", "runtime-a", "EngineData", "0x100", "RPM"));
        var context = ViewportFixture.Context(("src:a", "runtime-a"));
        var plot = new ScottPlot.Plot();
        vm.ChartViewModel.PlotResolver = _ => plot;
        vm.RestoreViewports(
            ViewportFixture.State(
                ("src:a", "EngineData", "0x100", "RPM", 4, 9, false, false)),
            context);
        var series = vm.ChartViewModel.Series.Single();

        vm.MarkSavedAndDeferPending();
        vm.IsViewportRestoreActive.Should().BeTrue("Built 未转 Deferred，仍在等待 PlotReady");

        vm.NotifyPlotReady(series.EffectiveKey);
        plot.Axes.Bottom.Min.Should().Be(4);
        plot.Axes.Bottom.Max.Should().Be(9);
        vm.IsViewportRestoreActive.Should().BeFalse();
    }

    [Fact]
    public void ResetViewportRestoreSession_Clears_States_Mappings_And_UserRemoved()
    {
        var (vm, _, _) = ViewportFixture.New(
            ("src:a", "runtime-a", "EngineData", "0x100", "RPM"));
        var context = ViewportFixture.Context(("src:a", "runtime-a"));
        var plot = new ScottPlot.Plot();
        vm.ChartViewModel.PlotResolver = _ => plot;
        vm.RestoreViewports(
            ViewportFixture.State(
                ("src:a", "EngineData", "0x100", "RPM", 1, 2, false, false)),
            context);
        var effectiveKey = vm.ChartViewModel.Series.Single().EffectiveKey;
        vm.NotifyPlotReady(effectiveKey);
        vm.SetPlotOptIn(vm.WatchedSignals.Single(r => r.SignalName == "RPM"), optIn: false);
        vm.UserRemovedViewportKeys.Should().ContainSingle();
        vm.IsViewportRestoreManaged(effectiveKey).Should().BeTrue();

        vm.ResetViewportRestoreSession();

        vm.IsViewportRestoreActive.Should().BeFalse();
        vm.IsViewportRestoreManaged(effectiveKey).Should().BeFalse();
        vm.IsViewportRestorePending(effectiveKey).Should().BeFalse();
        vm.UserRemovedViewportKeys.Should().BeEmpty("旧文档的移除记录不得泄漏到新会话");
    }
}

/// <summary>
/// Task 12/13/14/16 共用的 fixture：真实 DBC（EngineData/RPM、EngineTemp/Temp）+
/// registry 替身 + 可 Raise 的 <c>SourcesChanged</c>。任务书里的
/// <c>Substitute.For&lt;DbcService&gt;</c> 无法覆盖非虚 <c>Current</c>，
/// 因此这里用真实 <see cref="DbcService"/> + <c>SetCurrentForTests</c>。
/// </summary>
internal static class ViewportFixture
{
    public static (TraceViewerViewModel Vm, ITraceSessionRegistry Registry, DbcService Dbc)
        New(params (string Persisted, string Runtime, string Message, string CanId, string Signal)[] sources)
    {
        var registry = Substitute.For<ITraceSessionRegistry>();
        var traceSources = sources.Select(s => new TraceSource(
            s.Runtime, s.Persisted, s.Persisted + ".asc", Colors.Blue, new LineStyle())).ToList();
        registry.Sources.Returns(traceSources);

        var frames = sources.Select(s => Frame(s.CanId, 0.0)).ToList();
        foreach (var s in sources)
        {
            var service = Substitute.For<ITraceViewerService>();
            service.LoadedFrames.Returns(frames);
            service.TotalDuration.Returns(1.0);
            registry.GetService(s.Runtime).Returns(service);
            // RefreshFrameCounts 走 GetFrames；未配置时 NSubstitute 返回 null。
            registry.GetFrames(s.Runtime).Returns(frames);
        }

        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        dbc.SetCurrentForTests(Document(sources));

        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        var vm = new TraceViewerViewModel(
            session, registry, dbc, NullLogger<TraceViewerViewModel>.Instance,
            new TraceSessionLibrary(
                Path.Combine(Path.GetTempPath(), $"tmtrace-{Guid.NewGuid():N}.tmtrace"),
                NullLogger<TraceSessionLibrary>.Instance));

        foreach (var s in sources)
        {
            if (vm.WatchedSignals.Any(r =>
                    r.CanIdHex == s.CanId && r.SignalName == s.Signal)) continue;
            vm.WatchedSignals.Add(new WatchedSignalRow(
                canIdHex: s.CanId, messageName: s.Message,
                signalName: s.Signal, unit: "", sourceId: s.Runtime));
        }

        registry.SourcesChanged += Raise.Event<Action>();
        return (vm, registry, dbc);
    }

    public static TraceViewerViewportState State(
        params (string Persisted, string Message, string CanId, string Signal,
                double XMin, double XMax, bool IsFocused, bool IsCollapsed)[] items)
    {
        var keys = items.Select(i => new TraceViewerPlottedSeriesKey(
            i.Persisted, i.Message, i.CanId, i.Signal)).ToList();
        var viewports = items.Select((i, index) => new TraceViewerViewportEntry(
            keys[index], i.XMin, i.XMax, i.IsFocused, i.IsCollapsed)).ToList();
        return new TraceViewerViewportState(keys, viewports, Array.Empty<string>());
    }

    /// <summary>
    /// Task 13：同一组条目写成 view state JSON（codec.Apply 的生产输入就是文档里的
    /// JsonNode，而不是解析后的 <see cref="TraceViewerViewportState"/>）。
    /// </summary>
    public static JsonNode StateJson(
        params (string Persisted, string Message, string CanId, string Signal,
                double XMin, double XMax, bool IsFocused, bool IsCollapsed)[] items)
    {
        var series = new JsonArray();
        var viewports = new JsonArray();
        foreach (var item in items)
        {
            series.Add(Identity(item));
            var viewport = Identity(item);
            viewport["xMin"] = item.XMin;
            viewport["xMax"] = item.XMax;
            viewport["isFocused"] = item.IsFocused;
            viewport["isCollapsed"] = item.IsCollapsed;
            viewports.Add(viewport);
        }

        return new JsonObject { ["plottedSeries"] = series, ["viewports"] = viewports };
    }

    private static JsonObject Identity(
        (string Persisted, string Message, string CanId, string Signal,
            double XMin, double XMax, bool IsFocused, bool IsCollapsed) item) => new()
    {
        ["persistedSourceId"] = item.Persisted,
        ["messageName"] = item.Message,
        ["canIdHex"] = item.CanId,
        ["signalName"] = item.Signal,
    };

    public static WorkspaceViewStateContext Context(
        params (string Persisted, string Runtime)[] pairs)
    {
        var resolver = new WorkspaceSourceIdentityResolver(pairs.Select(p => (
            WorkspaceSourceDomain.TraceViewer, "traceviewer", p.Persisted, p.Runtime)));
        return new WorkspaceViewStateContext(
            resolver,
            new Dictionary<string, string>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal));
    }

    /// <summary>
    /// Task 13：带未知字段的原文（spec §4.1 原样保留）。Capture 只更新命中项的
    /// 已知字段，Remap 只改 persistedSourceId；两处都不得丢弃未知字段。
    /// </summary>
    public static JsonNode OriginalStateWithUnknown() => JsonNode.Parse("""
        {
          "futureField": "keep",
          "plottedSeries": [
            { "persistedSourceId": "src:a", "messageName": "EngineData",
              "canIdHex": "0x100", "signalName": "RPM", "unknownSeries": 7 }
          ],
          "viewports": [
            { "persistedSourceId": "src:a", "messageName": "EngineData",
              "canIdHex": "0x100", "signalName": "RPM", "xMin": 1, "xMax": 2,
              "isFocused": false, "isCollapsed": false, "unknownViewport": "keep" }
          ]
        }
        """)!;

    private static ReplayFrame Frame(string canIdHex, double timestamp)
    {
        var raw = uint.Parse(canIdHex.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var isExtended = canIdHex.Length == 10;
        return new ReplayFrame(
            timestamp, raw, 8, new byte[8], FrameFlags.None, IsExtended: isExtended);
    }

    private static DbcDocument Document(
        (string Persisted, string Runtime, string Message, string CanId, string Signal)[] sources)
    {
        var messages = new List<Message>();
        var byId = new Dictionary<uint, Message>();
        foreach (var s in sources)
        {
            var raw = uint.Parse(s.CanId.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            var mergedId = s.CanId.Length == 10 ? raw | 0x80000000u : raw;
            var signal = new Signal(
                Name: s.Signal, StartBit: 0, Length: 8,
                Order: ByteOrder.LittleEndian, ValueType: ValueType.Unsigned,
                Factor: 1.0, Offset: 0.0, Min: 0, Max: 255, Unit: "",
                Receivers: Array.Empty<string>());
            var message = new Message(
                Id: mergedId, Name: s.Message, Dlc: 8, Sender: "src",
                Signals: new[] { signal },
                IsMultiplexed: false, MultiplexorSignalIndex: null);
            messages.Add(message);
            byId[mergedId] = message;
        }

        return new DbcDocument(
            "", Array.Empty<Node>(), messages, byId,
            new Dictionary<string, ValueTable>());
    }
}
