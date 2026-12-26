using Microsoft.Extensions.DependencyInjection;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using PeakCan.Host.Core.DataSources;
using PeakCan.Host.Core.Resources;

namespace PeakCan.Host.App.Workspace.Modules;

/// <summary>
/// 回放模块：声明回放视图、走帧/书签/保存命令与关闭策略。
/// 命令只是包装既有 <see cref="ReplayViewModel"/> 命令，不复制业务逻辑。
/// </summary>
public sealed class ReplayFeatureModule : IFeatureModule
{
    public FeatureModuleMetadata DescribeMetadata(IServiceProvider services)
        => new(
            "replay",
            "回放",
            [
                new ViewMetadata(
                    "replay",
                    "回放",
                    WorkspaceDockLayoutBuilder.MainCategory,
                    ViewCapability.Offline | ViewCapability.Write,
                    ViewInstancePolicy.Single,
                    DefaultPlacement.Docked,
                    MenuOrder: 30,
                    MenuGroup: "发送与台架",
                    ShortcutText: "Ctrl+3"),
            ],
            [
                new MeasurementTaskDescriptor(
                    "replay",
                    "replay",
                    services => MeasurementParticipantFactory.CreateReplayParticipant(
                        services.GetRequiredService<ReplayViewModel>())),
            ],
            Array.Empty<ResourceKind>(),
            DataSourceKind.Replay);

    public FeatureModuleBinding Bind(FeatureModuleBindingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var vm = context.Services.GetRequiredService<ReplayViewModel>();
        ShellCommandDescriptor[] commands =
        [
            ReplayCommand(
                "replay.prev",
                "回放上一帧",
                "Ctrl+Left",
                () => vm.PrevFrameCommand.CanExecute(null),
                () => vm.PrevFrameCommand.Execute(null)),
            ReplayCommand(
                "replay.next",
                "回放下一帧",
                "Ctrl+Right",
                () => vm.NextFrameCommand.CanExecute(null),
                () => vm.NextFrameCommand.Execute(null)),
            ReplayCommand(
                "replay.bookmark",
                "回放添加书签",
                "Ctrl+B",
                () => vm.AddBookmarkCommand.CanExecute(null),
                () => vm.AddBookmarkCommand.Execute(null)),
        ];

        return new FeatureModuleBinding(
            new Dictionary<string, Func<string, ViewInstance>>
            {
                ["replay"] = _ => new ViewInstance(new ReplayView { DataContext = vm }, vm),
            },
            commands,
            Array.Empty<ViewStateCodecBinding>(),
            [
                new ViewClosePolicyBinding(
                    "replay", _ => ViewClosePolicy.RemoveWithStopAndConfirm()),
            ]);
    }

    private static ShellCommandDescriptor ReplayCommand(
        string id,
        string title,
        string gesture,
        Func<bool> canExecute,
        Action execute)
        => new(
            id,
            gesture,
            context =>
            {
                var focused = IsReplayFocused(context);
                var can = focused && canExecute();
                var disabledReason = !focused
                    ? "焦点不在回放页"
                    : can ? null : "回放页当前没有可执行的目标";
                var resolvedTitle = can
                    ? title
                    : focused ? $"{title}（不可用）" : $"{title}（回放页未激活）";
                return new ShellCommandResolution(
                    can ? "replay" : null,
                    resolvedTitle,
                    can,
                    disabledReason);
            },
            _ =>
            {
                if (canExecute()) execute();
                return Task.CompletedTask;
            });

    private static bool IsReplayFocused(ShellCommandContext context)
        => string.Equals(context.FocusedViewTypeId, "replay", StringComparison.Ordinal);
}
