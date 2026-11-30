using System.Diagnostics;
using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;
using Xunit.Abstractions;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// Task 7（总 spec §12.1）：进程内验证“移动视图不触碰数据层”。
/// <para>
/// <b>边界</b>：本测试驱动的是 <see cref="InMemoryWorkspaceDockHost"/>，它只做字典标记，
/// 不涉及 AvalonDock / WPF 的真实布局迁移。这里的耗时只覆盖宿主契约层的簿记开销，
/// <b>不代表</b>真实停靠库的移动耗时——真实值由 Task 6 的探针覆盖（浮动约 0.2s，
/// 停回约 0.05s）。停靠库真实实现必须复用同一 View / ViewModel，这一契约由
/// <see cref="IWorkspaceDockHost"/> 约定。
/// </para>
/// <para>
/// <b>为什么不是百万帧</b>：<see cref="TraceViewModel.Entries"/> 受
/// <see cref="TraceViewModel.MaxRows"/> 截断（默认 5000，上限 50000），单测里没有
/// 可用的百万行接缝。百万帧实测属于 Task 9 的人工 checklist（真实应用加载大文件后
/// 测移动耗时）；本测试只证明“移动不重建数据层、不重建 ViewModel、耗时远小于 200ms”。
/// </para>
/// </summary>
public sealed class TraceMoveBenchmarkTests
{
    private const int BatchSize = 1_000;
    private const int BatchCount = 20; // 20000 帧入列，超过默认 MaxRows，触发 FIFO 截断

    private readonly ITestOutputHelper _output;

    public TraceMoveBenchmarkTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void Moving_A_Full_Trace_Does_Not_Rebuild_Or_Block_Long()
    {
        var vm = new TraceViewModel();

        // 现有接缝：internal AppendBatchCore（ReceptionFlow.cs）同步执行，xunit 的 MTA
        // 线程可直驱，不需要 WPF Application / Dispatcher。
        // 每批 1000 帧 × 20 批 = 20000 帧，Entries 被 MaxRows（默认 5000）截断。
        for (var b = 0; b < BatchCount; b++)
        {
            var batch = Enumerable.Range(0, BatchSize)
                .Select(i => MakeFrame(0x100 + (uint)(i % 16), (ulong)(b * BatchSize + i)))
                .ToArray();
            vm.AppendBatchCore(batch);
        }

        vm.TotalFrameCount.Should().Be((long)BatchSize * BatchCount, "20 批都应真实进入数据层");
        vm.MaxRows.Should().Be(5_000, "默认上限为 5000");
        vm.Entries.Count.Should().Be(vm.MaxRows, "超过上限后 Entries 被截断到 MaxRows");

        // 首尾行引用用于证明移动没有重建行对象（只换承载位置，不重算数据）。
        var firstBefore = vm.Entries[0];
        var lastBefore = vm.Entries[^1];

        var host = new InMemoryWorkspaceDockHost();
        var view = new object();
        host.Attach("trace-a", view, vm);

        // 数据层在移动期间不得发出任何变更通知——这是“不重建行”的最直接证据。
        var collectionChanged = 0;
        vm.Entries.CollectionChanged += (_, _) => collectionChanged++;

        var sw = Stopwatch.StartNew();
        host.Detach("trace-a");
        host.Reattach("trace-a");
        sw.Stop();

        _output.WriteLine($"Detach+Reattach elapsed: {sw.Elapsed.TotalMilliseconds:F3} ms");

        host.GetViewModel("trace-a").Should().BeSameAs(vm, "移动只换承载位置，不重建 ViewModel");
        host.GetView("trace-a").Should().BeSameAs(view, "移动只换承载位置，不重建 View");

        vm.Entries.Should().HaveCount(vm.MaxRows, "移动不改变数据层的行数");
        vm.Entries[0].Should().BeSameAs(firstBefore, "第一行没有被重建");
        vm.Entries[^1].Should().BeSameAs(lastBefore, "最后一行没有被重建");
        collectionChanged.Should().Be(0, "移动期间数据层不得发出任何变更通知");

        sw.ElapsedMilliseconds.Should().BeLessThan(200,
            "单次移动的 UI 线程阻塞目标 < 200 ms（总 spec §12.1）；实测 {0:F3} ms",
            sw.Elapsed.TotalMilliseconds);
    }

    // 构造形状照抄 TraceViewModelTests.MakeFrameOnChannel（:50-62）。
    private static CanFrame MakeFrame(uint id, ulong micros)
        => new(
            new CanId(id, FrameFormat.Standard),
            new byte[8],
            FrameFlags.None,
            new ChannelId(0x51),
            Timestamp.FromMicroseconds(micros));
}
