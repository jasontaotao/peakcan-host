using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Context;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Context;

public class SelectionPublisherTests
{
    private static TraceEntry Entry(uint id)
        => new()
        {
            Timestamp = Timestamp.FromMicroseconds(1_000_000UL),
            Channel = new ChannelId(0x51),
            Id = new CanId(id, FrameFormat.Standard),
            Dlc = 1,
            DataHex = "01",
            Data = new byte[] { 0x01 },
        };

    /// <summary>
    /// 2b Task 6：Dispose 后不再广播。订阅必须挂在实例生命周期上，
    /// 不能挂 Loaded/Unloaded——浮动/停回会触发多次，一次选中广播多次。
    /// </summary>
    [Fact]
    public void Publisher_Stops_Broadcasting_After_Dispose()
    {
        var ctx = new WorkspaceContext();
        var vm = new TraceViewModel();
        var sourceId = new EvidenceSourceIdProvider();
        sourceId.BeginSession();

        var broadcasts = 0;
        ctx.SelectedEvidenceChanged += _ => broadcasts++;

        var publisher = new TraceSelectionPublisher(ctx, vm, sourceId, "trace");
        vm.SelectedEntry = Entry(0x100);
        var afterFirst = broadcasts;
        afterFirst.Should().Be(1);

        publisher.Dispose();
        vm.SelectedEntry = Entry(0x101);
        broadcasts.Should().Be(afterFirst, "Dispose 之后不得再广播");
    }
}
