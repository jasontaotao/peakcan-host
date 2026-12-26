using Microsoft.Extensions.DependencyInjection;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using PeakCan.Host.Core.Resources;

namespace PeakCan.Host.App.Workspace.Modules;

/// <summary>
/// 录制模块：关闭仅隐藏界面、继续录制；打开视图是切换可见性而不是重新物化。
/// </summary>
public sealed class RecordFeatureModule : IFeatureModule
{
    /// <summary>将 record 打开意图翻译为“切换录制面板可见性”。</summary>
    public sealed class ActivationHandler : IViewActivationHandler
    {
        private readonly Action _toggle;

        public ActivationHandler(Action toggle)
            => _toggle = toggle ?? throw new ArgumentNullException(nameof(toggle));

        public bool TryHandle(string viewTypeId, IViewPresenter presenter)
        {
            if (!string.Equals(viewTypeId, "record", StringComparison.Ordinal)) return false;
            _toggle();
            return true;
        }
    }

    public FeatureModuleMetadata DescribeMetadata(IServiceProvider services)
        => new(
            "record",
            "录制",
            [
                new ViewMetadata(
                    "record",
                    "录制",
                    WorkspaceDockLayoutBuilder.RightCategory,
                    ViewCapability.Online | ViewCapability.ReadOnly,
                    ViewInstancePolicy.Single,
                    DefaultPlacement.Docked,
                    MenuOrder: 75,
                    MenuGroup: "实时测量"),
            ],
            Array.Empty<MeasurementTaskDescriptor>(),
            Array.Empty<ResourceKind>());

    public FeatureModuleBinding Bind(FeatureModuleBindingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var recordVm = context.Services.GetRequiredService<RecordViewModel>();
        var shell = context.LegacyShell;
        Action toggle = () => shell?.ToggleRecordingPanelCommand.Execute(null);
        return new FeatureModuleBinding(
            new Dictionary<string, Func<string, ViewInstance>>
            {
                ["record"] = _ => new ViewInstance(new RecordView { DataContext = recordVm }, recordVm),
            },
            Array.Empty<ShellCommandDescriptor>(),
            Array.Empty<ViewStateCodecBinding>(),
            [new ViewClosePolicyBinding("record", _ => ViewClosePolicy.Hide())],
            new ActivationHandler(toggle));
    }
}
