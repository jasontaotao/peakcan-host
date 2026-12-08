// 监视列表拖拽排序：VM 层契约。
//
// 设计约束（见 plan）：
//   - 重排绝不 Clear + 重加，否则销毁 Plot / 注销锚线 / 丢用户缩放；
//   - TraceChartSeries 是 positional record，且 RecomputeHeights 用 `with`
//     造新实例——身份断言只能钉 EffectiveKey 顺序 + ProgressiveSource 引用，
//     钉 record 实例会假红。
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using ScottPlot;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.HIL.Core.Dbc;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.TraceViewerViewModelFlow;

public class WatchReorderFlowTests
{
    private static TraceViewerViewModel NewVm(out ObservableCollection<WatchedSignalRow> rows)
    {
        var collection = new ObservableCollection<WatchedSignalRow>();
        rows = collection;
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(collection);
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(new List<TraceSource>());
        var dbcService = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
        var libPath = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            $"tmtrace-reorder-{Guid.NewGuid():N}.tmtrace");
        return new TraceViewerViewModel(
            session,
            registry,
            dbcService,
            NullLogger<TraceViewerViewModel>.Instance,
            new TraceSessionLibrary(libPath, NullLogger<TraceSessionLibrary>.Instance));
    }

    private static WatchedSignalRow AddRow(
        TraceViewerViewModel vm,
        string canIdHex,
        string messageName,
        string signalName,
        string? sourceId = null,
        bool isPlotted = true)
    {
        var row = new WatchedSignalRow(
            canIdHex: canIdHex,
            messageName: messageName,
            signalName: signalName,
            unit: "",
            sourceId: sourceId,
            isPlotted: isPlotted);
        vm.WatchedSignals.Add(row);
        return row;
    }

    private static ProgressiveScatterSource AddSeries(
        TraceViewerViewModel vm,
        string canIdHex,
        string messageName,
        string signalName,
        string? sourceId = null)
    {
        var progressive = new ProgressiveScatterSource();
        vm.ChartViewModel.AddSeries(new TraceChartSeries(
            SignalKey: canIdHex + "." + signalName,
            DisplayName: messageName + "." + signalName,
            Unit: "",
            Color: Colors.Blue,
            Plot: null,
            XValues: new List<double> { 0.0 },
            YValues: new List<double> { 0.0 },
            MinValue: 0,
            MaxValue: 0,
            IsFocused: false,
            IsCollapsed: false,
            SourceId: sourceId ?? "",
            MessageName: messageName,
            ProgressiveSource: progressive));
        return progressive;
    }

    /// <summary>Series 的稳定身份序列：EffectiveKey（不含 AdaptiveHeight 等易变字段）。</summary>
    private static List<string> SeriesOrder(TraceViewerViewModel vm)
        => vm.ChartViewModel.Series.Select(s => s.EffectiveKey).ToList();

    private static List<string> RowOrder(TraceViewerViewModel vm)
        => vm.WatchedSignals.Where(r => !r.IsPlaceholder).Select(r => r.SignalKey).ToList();

    // === 顺序同步 ===

    [Fact]
    public void MoveDown_ReordersRowsAndSeries()
    {
        var vm = NewVm(out _);
        AddRow(vm, "0x100", "MsgA", "SigA");
        AddRow(vm, "0x200", "MsgB", "SigB");
        AddRow(vm, "0x300", "MsgC", "SigC");
        AddSeries(vm, "0x100", "MsgA", "SigA");
        AddSeries(vm, "0x200", "MsgB", "SigB");
        AddSeries(vm, "0x300", "MsgC", "SigC");

        vm.MoveWatchRowTo(0, 1);

        RowOrder(vm).Should().Equal("0x200.SigB", "0x100.SigA", "0x300.SigC");
        SeriesOrder(vm).Should().Equal("MsgB|0x200.SigB", "MsgA|0x100.SigA", "MsgC|0x300.SigC");
    }

    [Fact]
    public void MoveUp_ReordersRowsAndSeries()
    {
        var vm = NewVm(out _);
        AddRow(vm, "0x100", "MsgA", "SigA");
        AddRow(vm, "0x200", "MsgB", "SigB");
        AddRow(vm, "0x300", "MsgC", "SigC");
        AddSeries(vm, "0x100", "MsgA", "SigA");
        AddSeries(vm, "0x200", "MsgB", "SigB");
        AddSeries(vm, "0x300", "MsgC", "SigC");

        vm.MoveWatchRowTo(2, 0);

        RowOrder(vm).Should().Equal("0x300.SigC", "0x100.SigA", "0x200.SigB");
        SeriesOrder(vm).Should().Equal("MsgC|0x300.SigC", "MsgA|0x100.SigA", "MsgB|0x200.SigB");
    }

    [Fact]
    public void MoveUpCommand_MovesOneSlotUp()
    {
        var vm = NewVm(out _);
        AddRow(vm, "0x100", "MsgA", "SigA");
        var second = AddRow(vm, "0x200", "MsgB", "SigB");
        AddSeries(vm, "0x100", "MsgA", "SigA");
        AddSeries(vm, "0x200", "MsgB", "SigB");

        vm.MoveWatchRowUpCommand.Execute(second);

        RowOrder(vm).Should().Equal("0x200.SigB", "0x100.SigA");
    }

    [Fact]
    public void MoveDownCommand_MovesOneSlotDown()
    {
        var vm = NewVm(out _);
        var first = AddRow(vm, "0x100", "MsgA", "SigA");
        AddRow(vm, "0x200", "MsgB", "SigB");
        AddSeries(vm, "0x100", "MsgA", "SigA");
        AddSeries(vm, "0x200", "MsgB", "SigB");

        vm.MoveWatchRowDownCommand.Execute(first);

        RowOrder(vm).Should().Equal("0x200.SigB", "0x100.SigA");
    }

    [Fact]
    public void MoveUpCommand_OnFirstRow_IsNoOp()
    {
        var vm = NewVm(out _);
        var first = AddRow(vm, "0x100", "MsgA", "SigA");
        AddRow(vm, "0x200", "MsgB", "SigB");

        vm.MoveWatchRowUpCommand.Execute(first);

        RowOrder(vm).Should().Equal("0x100.SigA", "0x200.SigB");
    }

    // === 边界与幂等 ===

    [Fact]
    public void OutOfRangeSourceIndex_IsNoOp()
    {
        var vm = NewVm(out _);
        AddRow(vm, "0x100", "MsgA", "SigA");
        AddRow(vm, "0x200", "MsgB", "SigB");

        vm.MoveWatchRowTo(-1, 1);
        vm.MoveWatchRowTo(5, 0);
        vm.MoveWatchRowTo(1, 1);

        RowOrder(vm).Should().Equal("0x100.SigA", "0x200.SigB");
    }

    [Fact]
    public void OutOfRangeTargetIndex_ClampsToLastRealRow()
    {
        var vm = NewVm(out _);
        AddRow(vm, "0x100", "MsgA", "SigA");
        AddRow(vm, "0x200", "MsgB", "SigB");

        // 拖到远下方（虚拟化列表拖到视口外）应落到末尾，而不是静默无动作。
        vm.MoveWatchRowTo(0, 99);

        RowOrder(vm).Should().Equal("0x200.SigB", "0x100.SigA");
    }

    [Fact]
    public void MoveFromPlaceholder_IsNoOp()
    {
        var vm = NewVm(out _);
        AddRow(vm, "0x100", "MsgA", "SigA");
        vm.WatchedSignals.Add(new WatchedSignalRow(
            canIdHex: "—", messageName: "(empty)", signalName: "", unit: "",
            isPlaceholder: true));

        vm.MoveWatchRowTo(1, 0);

        vm.WatchedSignals[0].IsPlaceholder.Should().BeFalse();
        vm.WatchedSignals[0].SignalKey.Should().Be("0x100.SigA");
    }

    [Fact]
    public void MoveToPlaceholderSlot_LandsAtLastRealRow()
    {
        var vm = NewVm(out _);
        AddRow(vm, "0x100", "MsgA", "SigA");
        AddRow(vm, "0x200", "MsgB", "SigB");
        vm.WatchedSignals.Add(new WatchedSignalRow(
            canIdHex: "—", messageName: "(empty)", signalName: "", unit: "",
            isPlaceholder: true));
        AddSeries(vm, "0x100", "MsgA", "SigA");
        AddSeries(vm, "0x200", "MsgB", "SigB");

        // 目标索引 2 = placeholder 所在槽位；必须钳到最后一个真实行（索引 1）
        vm.MoveWatchRowTo(0, 2);

        RowOrder(vm).Should().Equal("0x200.SigB", "0x100.SigA");
        vm.WatchedSignals[^1].IsPlaceholder.Should().BeTrue("placeholder 必须留在末尾");
    }

    // === 身份保持（不得重建 series） ===

    [Fact]
    public void Reorder_KeepsProgressiveSourceIdentity()
    {
        var vm = NewVm(out _);
        AddRow(vm, "0x100", "MsgA", "SigA");
        AddRow(vm, "0x200", "MsgB", "SigB");
        var pa = AddSeries(vm, "0x100", "MsgA", "SigA");
        var pb = AddSeries(vm, "0x200", "MsgB", "SigB");

        vm.MoveWatchRowTo(0, 1);

        vm.ChartViewModel.Series.Select(s => s.ProgressiveSource)
            .Should().Equal(new[] { pb, pa }.AsEnumerable(),
                "重排必须是同一个数据源对象，否则等于重建曲线（丢缩放、丢填充进度）");
    }

    /// <summary>
    /// 「只 Move，绝不 Remove/Reset 重加」必须被观测到，不能只比数据源引用：
    /// 若将来改成 <c>RemoveAt + Insert</c> 甚至 Clear 后按新顺序重加同一批
    /// record 实例，数据源引用照样相同，测试会假绿——但 View 会重建容器
    /// （丢缩放），且 <c>ApplySeriesCollectionChange</c> 会在 Remove/Reset 时
    /// 注销完成回调。
    /// </summary>
    [Fact]
    public void Reorder_Emits_Only_Move_Notifications()
    {
        var vm = NewVm(out _);
        AddRow(vm, "0x100", "MsgA", "SigA");
        AddRow(vm, "0x200", "MsgB", "SigB");
        AddRow(vm, "0x300", "MsgC", "SigC");
        AddSeries(vm, "0x100", "MsgA", "SigA");
        AddSeries(vm, "0x200", "MsgB", "SigB");
        AddSeries(vm, "0x300", "MsgC", "SigC");

        var actions = new List<NotifyCollectionChangedAction>();
        vm.ChartViewModel.Series.CollectionChanged += (_, e) => actions.Add(e.Action);

        vm.MoveWatchRowTo(2, 0);

        actions.Should().NotBeEmpty("重排必须真的动曲线");
        actions.Should().OnlyContain(a => a == NotifyCollectionChangedAction.Move,
            "只允许 Move：Remove/Reset 会让 View 重建容器、注销完成回调（丢缩放）");
    }

    /// <summary>
    /// 两条固定到不同源的同信号行：各自只认领自己源下的曲线。
    /// <para>
    /// <see cref="TraceChartSeries.SignalKey"/> 不含 SourceId，
    /// <c>KeysMatch</c> 的 <c>rowKey.StartsWith(seriesKey + ".")</c> 又让
    /// <c>0x100.Sig</c> 同时匹配 <c>0x100.Sig.src-1</c> 与 <c>0x100.Sig.src-2</c>。
    /// 不加源过滤时第一行会把两条全认领、第二行一条拿不到，重排后图表纹丝不动。
    /// </para>
    /// </summary>
    [Fact]
    public void TwoSourcePinnedRows_EachClaims_OnlyItsOwnSource()
    {
        var vm = NewVm(out _);
        AddRow(vm, "0x100", "MsgA", "SigA", sourceId: "src-1");
        AddRow(vm, "0x100", "MsgA", "SigA", sourceId: "src-2");
        var p1 = AddSeries(vm, "0x100", "MsgA", "SigA", "src-1");
        var p2 = AddSeries(vm, "0x100", "MsgA", "SigA", "src-2");

        vm.MoveWatchRowTo(1, 0);   // src-2 行上移到 src-1 行之前

        vm.ChartViewModel.Series.Select(s => s.ProgressiveSource)
            .Should().Equal(new[] { p2, p1 }.AsEnumerable(),
                "固定源行只能认领自己源下的曲线，否则图表顺序与列表分叉");
    }

    [Fact]
    public void Reorder_PreservesSeriesCount()
    {
        var vm = NewVm(out _);
        AddRow(vm, "0x100", "MsgA", "SigA");
        AddRow(vm, "0x200", "MsgB", "SigB");
        AddSeries(vm, "0x100", "MsgA", "SigA");
        AddSeries(vm, "0x200", "MsgB", "SigB");

        vm.MoveWatchRowTo(0, 1);

        vm.ChartViewModel.Series.Should().HaveCount(2);
    }

    // === 特殊行/特殊 series ===

    [Fact]
    public void UnplottedRow_TakesSlotWithoutMovingSeries()
    {
        var vm = NewVm(out _);
        AddRow(vm, "0x100", "MsgA", "SigA");
        AddRow(vm, "0x200", "MsgB", "SigB", isPlotted: false);  // 未勾选，无 series
        AddSeries(vm, "0x100", "MsgA", "SigA");

        vm.MoveWatchRowTo(1, 0);

        RowOrder(vm).Should().Equal("0x200.SigB", "0x100.SigA");
        SeriesOrder(vm).Should().ContainSingle(
            "未勾选行不产生曲线，也不影响唯一一条曲线的位置")
            .Which.Should().Be("MsgA|0x100.SigA");
    }

    [Fact]
    public void CrossSourceRow_MovesItsWholeGroupTogether()
    {
        var vm = NewVm(out _);
        AddRow(vm, "0x100", "MsgA", "SigA");                     // 跨源（SourceId null）
        AddRow(vm, "0x200", "MsgB", "SigB", sourceId: "src-2");  // 固定源
        var pA1 = AddSeries(vm, "0x100", "MsgA", "SigA", "src-1");
        var pA2 = AddSeries(vm, "0x100", "MsgA", "SigA", "src-2");
        var pB = AddSeries(vm, "0x200", "MsgB", "SigB", "src-2");

        vm.MoveWatchRowTo(1, 0);   // 固定源行上移

        // 固定源行的 SignalKey 带 ".{sourceId}" 后缀（WatchId 之外的图表侧身份）。
        RowOrder(vm).Should().Equal("0x200.SigB.src-2", "0x100.SigA");
        vm.ChartViewModel.Series.Select(s => s.ProgressiveSource)
            .Should().Equal(new[] { pB, pA1, pA2 }.AsEnumerable(),
                "跨源行名下的两条曲线必须整组搬动，且保持组内相对顺序");
    }

    // === 重排不得抹掉用户缩放 ===

    /// <summary>
    /// 重排会让 ItemsControl 回收行容器，新 Plot 会走
    /// <c>OnChartPlotLoaded → PopulatePlot → AutoScale</c>，把用户缩放抹掉。
    /// 重排前登记轴范围，重建时优先回写——这个测试钉住「登记能被消费」这一段。
    /// </summary>
    [Fact]
    public void Reorder_Registers_XAxes_For_Rebuilt_Plots()
    {
        var vm = NewVm(out _);
        AddRow(vm, "0x100", "MsgA", "SigA");
        AddRow(vm, "0x200", "MsgB", "SigB");
        AddSeries(vm, "0x100", "MsgA", "SigA");
        AddSeries(vm, "0x200", "MsgB", "SigB");

        // 用户已经缩放到 2..8（不是 AutoScale 出来的全量范围）。
        var plots = new Dictionary<string, Plot>();
        foreach (var s in vm.ChartViewModel.Series)
        {
            var plot = new Plot();
            plot.Axes.SetLimitsX(2, 8);
            plots[s.EffectiveKey] = plot;
        }
        vm.ChartViewModel.PlotResolver = key => plots.GetValueOrDefault(key);

        vm.MoveWatchRowTo(0, 1);

        foreach (var key in plots.Keys)
        {
            vm.TryTakeReorderXAxis(key, out var range).Should().BeTrue(
                "重排后必须为每条曲线登记重排前的 X 范围，否则容器重建时缩放被 AutoScale 抹掉");
            range.Min.Should().Be(2);
            range.Max.Should().Be(8);
        }
    }

    /// <summary>
    /// 轴恢复必须能挡住随后紧接的「填充完成拟合」。
    /// <para>
    /// 实际时序：<c>PopulatePlot</c> 恢复 X → <c>OnChartPlotLoaded</c> 挂 handler →
    /// 因为 <c>ProgressiveSource.IsCompleted</c> 早已为真，handler **同步立即**调用 →
    /// <c>ApplyCompletionFit(fitX: true)</c> 把刚恢复的 X 抹掉。只钉「登记/消费」
    /// 接不住这个时序，必须钉住「消费后留下标记，标记能让拟合跳过 X」。
    /// </para>
    /// </summary>
    [Fact]
    public void ReorderXRestore_Marks_Key_So_Completion_Fit_Skips_X()
    {
        var vm = NewVm(out _);
        AddRow(vm, "0x100", "MsgA", "SigA");
        AddRow(vm, "0x200", "MsgB", "SigB");
        AddSeries(vm, "0x100", "MsgA", "SigA");
        AddSeries(vm, "0x200", "MsgB", "SigB");

        var plots = new Dictionary<string, Plot>();
        foreach (var s in vm.ChartViewModel.Series)
        {
            var plot = new Plot();
            plot.Axes.SetLimitsX(2, 8);
            plots[s.EffectiveKey] = plot;
        }
        vm.ChartViewModel.PlotResolver = key => plots.GetValueOrDefault(key);

        vm.MoveWatchRowTo(0, 1);
        var key = plots.Keys.First();

        vm.TryTakeReorderXAxis(key, out _).Should().BeTrue();

        // 消费后必须留下标记，否则紧随其后的完成拟合会把 X AutoScale 回去。
        vm.ConsumeReorderXRestore(key).Should().BeTrue(
            "PopulatePlot 恢复 X 后必须留痕，让填充完成回调传 fitX: false");
        vm.ConsumeReorderXRestore(key).Should().BeFalse(
            "标记消费即删：后续真正的填充完成仍应正常拟合 Y");
    }

    [Fact]
    public void ReorderXAxis_IsConsumedOnlyOnce()
    {
        var vm = NewVm(out _);
        AddRow(vm, "0x100", "MsgA", "SigA");
        AddRow(vm, "0x200", "MsgB", "SigB");
        AddSeries(vm, "0x100", "MsgA", "SigA");
        AddSeries(vm, "0x200", "MsgB", "SigB");

        var plots = new Dictionary<string, Plot>();
        foreach (var s in vm.ChartViewModel.Series)
        {
            var plot = new Plot();
            plot.Axes.SetLimitsX(2, 8);
            plots[s.EffectiveKey] = plot;
        }
        vm.ChartViewModel.PlotResolver = key => plots.GetValueOrDefault(key);

        vm.MoveWatchRowTo(0, 1);
        var key = plots.Keys.First();

        vm.TryTakeReorderXAxis(key, out _).Should().BeTrue();
        vm.TryTakeReorderXAxis(key, out _).Should().BeFalse(
            "消费即删：第二次重建必须回退到 AutoScale，不能把旧范围反复盖回去");
    }

    [Fact]
    public void OrphanSeries_StaysAtEnd()
    {
        var vm = NewVm(out _);
        AddRow(vm, "0x100", "MsgA", "SigA");
        AddRow(vm, "0x200", "MsgB", "SigB");
        var orphan = AddSeries(vm, "0x900", "MsgZ", "SigZ");  // 没有任何行认领
        var pA = AddSeries(vm, "0x100", "MsgA", "SigA");
        var pB = AddSeries(vm, "0x200", "MsgB", "SigB");

        vm.MoveWatchRowTo(0, 1);

        vm.ChartViewModel.Series.Select(s => s.ProgressiveSource)
            .Should().Equal(new[] { pB, pA, orphan }.AsEnumerable(),
                "无行认领的曲线保持稳定，永远排在末尾");
    }
}
