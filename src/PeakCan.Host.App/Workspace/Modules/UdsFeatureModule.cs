using Microsoft.Extensions.DependencyInjection;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.App.Views;
using PeakCan.Host.App.Views.Uds;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using PeakCan.Host.Core.Resources;

namespace PeakCan.Host.App.Workspace.Modules;

/// <summary>
/// UDS 模块：六个视图共享同一个 <see cref="UdsViewModel"/>；关闭时只有最后一个存活的
/// uds.* 实例（Visible 与 Hidden 都算，含 uds.logAnalysis）才确认并停止领域任务。
/// </summary>
public sealed class UdsFeatureModule : IFeatureModule
{
    public static readonly string[] ViewTypeIds =
    [
        "uds.session",
        "uds.did",
        "uds.routine",
        "uds.dtc",
        "uds.flash",
        "uds.logAnalysis",
    ];

    public static ViewClosePolicy ResolveClosePolicy(ViewCloseContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var otherUdsLive = ViewTypeIds.Any(typeId => ctx.HasOtherLiveInstanceOfType(typeId));
        return otherUdsLive
            ? ViewClosePolicy.Remove()
            : ViewClosePolicy.RemoveWithStopAndConfirm();
    }

    public FeatureModuleMetadata DescribeMetadata(IServiceProvider services)
        => new(
            "uds",
            "UDS 诊断",
            [
                new ViewMetadata("uds.session", "诊断会话", WorkspaceDockLayoutBuilder.MainCategory,
                    ViewCapability.Online | ViewCapability.Write,
                    ViewInstancePolicy.Single, DefaultPlacement.Docked,
                    MenuOrder: 80, MenuGroup: "诊断与标定"),
                new ViewMetadata("uds.did", "DID", WorkspaceDockLayoutBuilder.MainCategory,
                    ViewCapability.Online | ViewCapability.Write,
                    ViewInstancePolicy.Single, DefaultPlacement.Docked,
                    MenuOrder: 81, MenuGroup: "诊断与标定"),
                new ViewMetadata("uds.routine", "例程", WorkspaceDockLayoutBuilder.MainCategory,
                    ViewCapability.Online | ViewCapability.Write,
                    ViewInstancePolicy.Single, DefaultPlacement.Docked,
                    MenuOrder: 82, MenuGroup: "诊断与标定"),
                new ViewMetadata("uds.dtc", "DTC", WorkspaceDockLayoutBuilder.MainCategory,
                    ViewCapability.Online | ViewCapability.Write,
                    ViewInstancePolicy.Single, DefaultPlacement.Docked,
                    MenuOrder: 83, MenuGroup: "诊断与标定"),
                new ViewMetadata("uds.flash", "刷写", WorkspaceDockLayoutBuilder.MainCategory,
                    ViewCapability.Online | ViewCapability.Write,
                    ViewInstancePolicy.Single, DefaultPlacement.Docked,
                    MenuOrder: 84, MenuGroup: "诊断与标定"),
                new ViewMetadata("uds.logAnalysis", "日志分析", WorkspaceDockLayoutBuilder.MainCategory,
                    ViewCapability.Offline | ViewCapability.ReadOnly,
                    ViewInstancePolicy.Single, DefaultPlacement.Docked,
                    MenuOrder: 85, MenuGroup: "离线分析"),
            ],
            [
                new MeasurementTaskDescriptor(
                    "uds",
                    "uds.testerpresent",
                    services => MeasurementParticipantFactory.CreateUdsTesterPresentParticipant(
                        services.GetRequiredService<SessionPanelViewModel>())),
                new MeasurementTaskDescriptor(
                    "uds",
                    "uds.flash",
                    services => MeasurementParticipantFactory.CreateUdsFlashParticipant(
                        services.GetRequiredService<FlashPanelViewModel>())),
            ],
            Array.Empty<ResourceKind>());

    public FeatureModuleBinding Bind(FeatureModuleBindingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var uds = context.Services.GetRequiredService<UdsViewModel>();
        var factories = new Dictionary<string, Func<string, ViewInstance>>(StringComparer.Ordinal)
        {
            ["uds.session"] = _ => new ViewInstance(new UdsSessionView { DataContext = uds }, uds),
            ["uds.did"] = _ => new ViewInstance(new UdsDidView { DataContext = uds }, uds),
            ["uds.routine"] = _ => new ViewInstance(new UdsRoutineView { DataContext = uds }, uds),
            ["uds.dtc"] = _ => new ViewInstance(new UdsDtcView { DataContext = uds }, uds),
            ["uds.flash"] = _ => new ViewInstance(new UdsFlashView { DataContext = uds }, uds),
            ["uds.logAnalysis"] = _ => uds.LogAnalysis is { } logVm
                ? new ViewInstance(new UdsLogAnalysisView { DataContext = logVm }, logVm)
                : throw new InvalidOperationException(
                    "uds.logAnalysis 需要 UdsViewModel.LogAnalysis；生产 DI 必须注入它"),
        };

        var policies = ViewTypeIds
            .Select(viewTypeId => new ViewClosePolicyBinding(viewTypeId, ResolveClosePolicy))
            .ToList();
        return new FeatureModuleBinding(
            factories,
            Array.Empty<ShellCommandDescriptor>(),
            Array.Empty<ViewStateCodecBinding>(),
            policies);
    }
}
