using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.Database;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.HIL.Core.Uds.Odx;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

/// <summary>
/// 4b 复审 Important-2：ODX 有两个入口（<c>uds.session</c> 的 <c>UdsViewModel.LoadOdxCommand</c>
/// 与 <c>uds.logAnalysis</c> 的 <c>UdsLogAnalysisViewModel.LoadOdxCommand</c>），
/// 二者写同一个单例。面板集合是构造时快照，导入后不刷新就会停在旧表——
/// 从离线页导入时用户看到 DID/例程/DTC 全是空的，看起来像导入没生效。
/// </summary>
public sealed class UdsOdxRefreshSharingTests
{
    /// <summary>
    /// 最小装配：back-compat 构造器会自建一个 Stub OdxImport，这里换成我们自己
    /// 持有的实例，以便在「导入完成」那一刻观察面板是否刷新。
    /// </summary>
    private static (UdsViewModel Uds, DidDatabase Dids, OdxImportViewModel Import) NewVm()
    {
        var isoTp = new IsoTpLayer(
            new PeakCan.HIL.Core.Uds.IsoTp.CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 },
            new Action<PeakCan.HIL.Core.CanFrame>(_ => { }));
        var uds = new UdsClient(isoTp, new UdsTimer());
        var dids = new DidDatabase(userJsonPath: null, logger: NullLogger<DidDatabase>.Instance);
        var import = new OdxImportViewModel(new SilentService());

        var vm = new UdsViewModel(
            new SessionPanelViewModel(uds, NullLogger<SessionPanelViewModel>.Instance),
            new DidPanelViewModel(uds, dids),
            new RoutinePanelViewModel(uds, new RoutineDatabase(userJsonPath: null, logger: NullLogger<RoutineDatabase>.Instance)),
            new DtcPanelViewModel(uds),
            // 5 参重载：内部自建 NoOp 刷写面板，正是本测试需要的形状。
            import);
        return (vm, dids, import);
    }

    /// <summary>导入服务什么都不做——库里已有数据时，刷新会把它们搬进面板。</summary>
    private sealed class SilentService : PeakCan.Host.App.Services.IOdxImportService
    {
        public Task<OdxImportResult> ImportAsync(string odxPath, CancellationToken ct = default)
            => Task.FromResult(OdxImportResult.Ok(0, 0, 0, Array.Empty<string>()));
    }

    [Fact]
    public void The_Import_Completed_Event_Is_Wired_By_The_Constructor()
    {
        var (uds, dids, import) = NewVm();
        var before = uds.Did.Dids.Count;

        // 模拟「库在别处被写了」——真实场景是 OdxImportService 在 ImportAsync 里写库。
        // 面板是构造时快照，不会自动看到这次写入。
        dids.AddRange([MakeDid()], out _);
        uds.Did.Dids.Should().HaveCount(before,
            "前置：面板不会自动感知库变化（否则本测试证明不了事件接线）");

        // 直接广播事件，模拟 ImportAsync 的 finally 分支。
        // 若构造函数没有订阅 ImportCompleted，这条会红。
        import.RaiseImportCompletedForTest();

        uds.Did.Dids.Should().HaveCount(before + 1,
            "构造函数必须订阅 ImportCompleted 并刷新面板——否则离线入口导入后界面不更新");
        uds.Did.Dids.Should().Contain(r => r.Id == 0xFE01);
    }

    /// <summary>用一个内置默认表里没有的 DID，避免 AddRange 去重让断言失真。</summary>
    private static DidDefinition MakeDid()
        => new(Id: 0xFE01, Name: "测试 DID", Description: "4b 测试专用", LengthBytes: 2, Writable: false);
}
