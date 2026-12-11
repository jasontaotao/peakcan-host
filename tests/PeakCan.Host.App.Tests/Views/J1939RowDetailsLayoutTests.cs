using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.HIL.Core.J1939;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using PeakCan.Host.Core.J1939;
using PeakCan.Host.Core.Replay;
using Xunit;
using DbcValueType = PeakCan.HIL.Core.Dbc.ValueType;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// J1939 重组行详情的真实布局回归：右栏空间有限，完整载荷/解码必须在
/// DataGrid 视口宽度内换行。只断言 XAML 属性挡不住 DataGrid 内部
/// ScrollViewer 以无限宽度测量行的问题——必须真实 Measure/Arrange 后量尺寸。
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class J1939RowDetailsLayoutTests
{
    private static ReplayFrame Frame(
        uint id, double timestamp, byte[] data)
        => new(timestamp, id, (byte)data.Length, data, FrameFlags.None, true);

    /// <summary>RTS → CTS → 7 个 TP.DT 的 49 字节点对点会话。</summary>
    private static List<ReplayFrame> RtsCtsFrames(byte[] payload, byte sa, byte da)
    {
        var frames = new List<ReplayFrame>();
        int packets = (payload.Length + 6) / 7;
        frames.Add(Frame(
            J1939Id.Compose(6, 0x00EC00, sa, da), 1.0,
            TpCmMessage.Rts((ushort)payload.Length, (byte)packets, 0xFF, 0x000200).Encode()));
        frames.Add(Frame(
            J1939Id.Compose(6, 0x00EC00, da, sa), 1.01,
            TpCmMessage.Cts(0xFF, 1, 0x000200).Encode()));
        for (int i = 0; i < packets; i++)
        {
            int take = Math.Min(7, payload.Length - i * 7);
            var chunk = new byte[take];
            Array.Copy(payload, i * 7, chunk, 0, take);
            frames.Add(Frame(
                J1939Id.Compose(6, 0x00EB00, sa, da), 1.02 + i * 0.01,
                new TpDtMessage((byte)(i + 1), chunk).Encode()));
        }
        return frames;
    }

    /// <summary>40 个 8-bit 信号铺满 49 字节载荷，解码串约 300+ 字符。</summary>
    private static DbcDocument DocWithFortySignals()
    {
        var signals = Enumerable.Range(0, 40)
            .Select(i => new Signal(
                $"S_{i:D2}", (ushort)(i * 8), 8, ByteOrder.LittleEndian,
                DbcValueType.Unsigned, 1.0, 0.0, 0, 255, "",
                Array.Empty<string>()))
            .ToArray();
        var msg = new Message(
            Id: 0x980256F4u, Name: "BRM", Dlc: 49, Sender: "BMS",
            Signals: signals, IsMultiplexed: false, MultiplexorSignalIndex: null,
            GenMsgCycleTimeMs: 100);
        return new DbcDocument(
            Version: "1.0", Nodes: Array.Empty<Node>(),
            Messages: new[] { msg },
            MessagesById: new Dictionary<uint, Message> { [msg.Id] = msg },
            ValueTables: new Dictionary<string, ValueTable>());
    }

    private static TraceViewerViewModel NewVm(
        IReadOnlyList<ReplayFrame> frames, DbcDocument dbc)
    {
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        var registry = Substitute.For<ITraceSessionRegistry>();
        var source = new TraceSource("a", "traceA", "C:/traceA.asc", ScottPlot.Colors.Blue,
            new ScottPlot.LineStyle());
        registry.Sources.Returns(new List<TraceSource> { source });
        var master = Substitute.For<ITraceViewerService>();
        master.LoadedFrames.Returns(frames);
        master.TotalDuration.Returns(frames[^1].Timestamp);
        registry.GetService("a").Returns(master);
        var dbcService = new DbcService(NullLogger<DbcService>.Instance);
        dbcService.SetCurrentForTests(dbc);
        return new TraceViewerViewModel(
            session, registry, dbcService, NullLogger<TraceViewerViewModel>.Instance,
            new TraceSessionLibrary(
                Path.Combine(Path.GetTempPath(), $"tv-j1939-rowdetails-{Guid.NewGuid():N}.tmtrace"),
                NullLogger<TraceSessionLibrary>.Instance));
    }

    [Fact]
    public void Reassembled_Details_Wrap_Within_Grid_Viewport()
    {
        TraceViewerViewLifecycleTests.RunSta(() =>
        {
            var payload = Enumerable.Range(1, 49).Select(i => (byte)i).ToArray();
            var vm = NewVm(RtsCtsFrames(payload, 0xF4, 0x56), DocWithFortySignals());
            vm.RebuildJ1939ViewsCommand.Execute(null);
            vm.ReassembledMessages.Should().ContainSingle();

            var row = vm.ReassembledMessages[0];
            var view = new TraceViewerView(vm);
            var window = new Window
            {
                Content = view,
                Width = 900,
                Height = 700,
                WindowStyle = WindowStyle.None,
                ShowInTaskbar = false,
                Left = -2000,
                Top = -2000,
            };
            window.Show();
            view.UpdateLayout();
            Pump();

            var grid = FindVisual<DataGrid>(view)
                .Single(g => ReferenceEquals(g.ItemsSource, vm.ReassembledMessages));
            grid.SelectedIndex = 0;
            grid.ScrollIntoView(row);
            Pump();
            grid.UpdateLayout();
            view.UpdateLayout();

            var decoded = FindVisual<TextBlock>(grid)
                .Where(t => t.Text == row.DecodedText && t.TextWrapping == TextWrapping.Wrap)
                .ToList();
            decoded.Should().ContainSingle("选中行后详情里必须有完整解码文本");

            var text = decoded[0];
            text.ActualHeight.Should().BeGreaterThan(30,
                "长解码必须真的换成多行；只有一行说明 RowDetails 仍按无限宽度测量");
            text.ActualWidth.Should().BeGreaterThan(grid.ActualWidth - 60,
                "详情必须铺满可用视口宽度；过窄说明宽度绑定退化");
            text.ActualWidth.Should().BeLessThanOrEqualTo(grid.ActualWidth + 1,
                "详情宽度不能超过 DataGrid 视口，否则仍要靠横向滚动才能读全文");

            var detailBorder = FindVisual<Border>(grid)
                .Single(b => BindingOperations.GetBinding(
                    b, FrameworkElement.WidthProperty)?.Path?.Path == "ViewportWidth");
            var widthExpression = BindingOperations.GetBindingExpression(
                detailBorder, FrameworkElement.WidthProperty);
            var resolved = (widthExpression as BindingExpression)?.ResolvedSource;
            resolved.Should().BeOfType<ScrollViewer>(
                "详情宽度必须解析到 DataGrid 内部的滚动宿主");
            ((ScrollViewer)resolved!).ViewportWidth.Should().BeGreaterThan(0);
            detailBorder.ActualHeight.Should().BeLessThanOrEqualTo(140,
                "详情高度上限必须真实生效");

            window.Close();
        });
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static IEnumerable<T> FindVisual<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in FindVisual<T>(child)) yield return nested;
        }
    }
}
