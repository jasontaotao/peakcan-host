using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.Database;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.HIL.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

/// <summary>
/// 事务列表是 <see cref="UdsViewModel"/> 的只读镜像——数据由追踪器产生，
/// VM 不自己造事务，只负责把追踪器的快照同步到可绑定的集合。
/// </summary>
public sealed class UdsViewModelTransactionsTests
{
    /// <summary>
    /// 最小可用的 UdsViewModel。既有测试直接 new（没有共享的 NewVm 辅助），
    /// 这里沿用同一形状，只多传一个追踪器。
    /// </summary>
    private static UdsViewModel NewVm(UdsTransactionTracker? transactionTracker = null)
    {
        var isoTp = new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 },
            new Action<PeakCan.HIL.Core.CanFrame>(_ => { }));
        var uds = new UdsClient(isoTp, new UdsTimer());
        // 走 4 参 back-compat ctor：它内部用 NoOp 刷写面板，不需要整套刷写 DI 图。
        // tracker 作为可选尾参只加在这个 4 参重载上——加到 5 参重载会让
        // `Production_6Arg_Ctor_Null_Flash_Throws` 的 6 位置实参落到 back-compat 上，
        // 把 null! 当成 tracker。
        return new UdsViewModel(
            new SessionPanelViewModel(uds, NullLogger<SessionPanelViewModel>.Instance),
            new DidPanelViewModel(uds, new DidDatabase(userJsonPath: null, logger: NullLogger<DidDatabase>.Instance)),
            new RoutinePanelViewModel(uds, new RoutineDatabase(userJsonPath: null, logger: NullLogger<RoutineDatabase>.Instance)),
            new DtcPanelViewModel(uds),
            transactionTracker: transactionTracker);
    }

    [Fact]
    public void The_Transactions_Collection_Mirrors_The_Diagnostic_Container()
    {
        var tracker = new UdsTransactionTracker();
        var vm = NewVm(tracker);

        tracker.CreateObserver(UdsStackOrigin.Diagnostic).OnRequestSent(
            0x22, new byte[] { 0x22, 0xF1, 0x90 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));

        vm.Transactions.Should().ContainSingle(
            "追踪器新增一条诊断事务，VM 的镜像集合必须跟上");
        vm.Transactions[0].RequestSid.Should().Be(0x22);
    }

    [Fact]
    public void Flash_Transactions_Do_Not_Appear_In_The_List()
    {
        var tracker = new UdsTransactionTracker();
        var vm = NewVm(tracker);

        tracker.CreateObserver(UdsStackOrigin.Flash).OnRequestSent(
            0x34, new byte[] { 0x34, 0x00, 0x44 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));

        vm.Transactions.Should().BeEmpty(
            "事务表格只显示诊断事务——一轮刷写数千条，混进去会淹没诊断历史");
    }

    [Fact]
    public void Selecting_A_Transaction_Raises_PropertyChanged()
    {
        var tracker = new UdsTransactionTracker();
        var vm = NewVm(tracker);
        tracker.CreateObserver(UdsStackOrigin.Diagnostic).OnRequestSent(
            0x22, new byte[] { 0x22, 0xF1, 0x90 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));

        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.SelectedTransaction = vm.Transactions[0];

        raised.Should().Contain(nameof(UdsViewModel.SelectedTransaction),
            "4d 的发布者订阅这个属性；不发通知，选中 UDS 事务就不会触发 Trace 定位");
    }

    [Fact]
    public void A_Closed_Transaction_Replaces_Its_Pending_Mirror_In_Place()
    {
        var tracker = new UdsTransactionTracker();
        var vm = NewVm(tracker);
        var observer = tracker.CreateObserver(UdsStackOrigin.Diagnostic);

        observer.OnRequestSent(0x22, new byte[] { 0x22, 0xF1, 0x90 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));
        vm.Transactions.Should().ContainSingle();
        vm.Transactions[0].State.Should().Be(UdsTransactionState.Pending);

        observer.OnResponseReceived(new byte[] { 0x62, 0xF1, 0x90, 0x41 },
            new PeakCan.HIL.Core.CanFrame(
                new PeakCan.HIL.Core.CanId(0x7E8, PeakCan.HIL.Core.FrameFormat.Standard),
                new byte[] { 0x62, 0xF1, 0x90, 0x41 },
                PeakCan.HIL.Core.FrameFlags.None,
                new PeakCan.HIL.Core.ChannelId(0x51),
                PeakCan.HIL.Core.Timestamp.FromMicroseconds(7_000_000UL)));

        vm.Transactions.Should().ContainSingle("闭合是就地替换，不是追加新行");
        vm.Transactions[0].State.Should().Be(UdsTransactionState.Completed,
            "4b 的表格必须看到状态从 Pending 变成 Completed——镜像不更新就永远显示 Pending");
        vm.Transactions[0].ResponseFrameIdRaw.Should().Be(0x7E8);
    }

    [Fact]
    public void Without_A_Tracker_The_List_Is_Empty_And_Selection_Is_Null()
    {
        // 既有构造点（测试、无追踪器的场景）不能崩。
        var vm = NewVm();

        vm.Transactions.Should().BeEmpty();
        vm.SelectedTransaction.Should().BeNull();
    }
}
