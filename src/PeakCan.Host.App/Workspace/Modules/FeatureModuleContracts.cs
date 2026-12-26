using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.Core.DataSources;
using PeakCan.Host.Core.Resources;

namespace PeakCan.Host.App.Workspace.Modules;

/// <summary>
/// 功能模块注册面：静态元数据在 Shell 构造前收集，运行时绑定在 Shell 之后完成。
/// </summary>
public interface IFeatureModule
{
    FeatureModuleMetadata DescribeMetadata(IServiceProvider services);

    FeatureModuleBinding Bind(FeatureModuleBindingContext context);
}

/// <summary>视图元数据，语义与 <see cref="ViewDescriptor"/> 对齐，工厂在 Bind 阶段补齐。</summary>
public sealed record ViewMetadata(
    string ViewTypeId,
    string Title,
    string Category,
    ViewCapability Capabilities,
    ViewInstancePolicy InstancePolicy,
    DefaultPlacement DefaultPlacement,
    int MenuOrder = 0,
    string? MenuGroup = null,
    string? ShortcutText = null);

/// <summary>模块的静态声明：在 Shell 构造之前即可收集与校验。</summary>
public sealed record FeatureModuleMetadata(
    string ModuleId,
    string DisplayName,
    IReadOnlyList<ViewMetadata> Views,
    IReadOnlyList<MeasurementTaskDescriptor> MeasurementTasks,
    IReadOnlyList<ResourceKind> ResourceKinds,
    DataSourceKind? DefaultDataSourceKind = null);

/// <summary>模块运行时绑定：工厂保持惰性，Bind 不创建 View/VM。</summary>
public sealed record FeatureModuleBinding(
    IReadOnlyDictionary<string, Func<string, ViewInstance>> ViewFactories,
    IReadOnlyList<ShellCommandDescriptor> Commands,
    IReadOnlyList<ViewStateCodecBinding> StateCodecs,
    IReadOnlyList<ViewClosePolicyBinding> ClosePolicies,
    IViewActivationHandler? ActivationHandler = null);

public sealed class FeatureModuleBindingContext
{
    public required IServiceProvider Services { get; init; }

    public AppShellViewModel? LegacyShell { get; init; }

    public required IViewPresenter Presenter { get; init; }
}

public sealed record ViewStateCodecBinding(string ViewTypeId, IWorkspaceViewStateCodec Codec);

public sealed record ViewClosePolicyBinding(
    string ViewTypeId, Func<ViewCloseContext, ViewClosePolicy> Resolve);

public sealed record ViewCloseContext(
    string ViewInstanceId,
    string? ViewTypeId,
    Func<string, bool> HasOtherLiveInstanceOfType);

public interface IViewActivationHandler
{
    bool TryHandle(string viewTypeId, IViewPresenter presenter);
}
