using Microsoft.Extensions.DependencyInjection;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Services.Scripting;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Bench;
using PeakCan.Host.App.Views;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using PeakCan.Host.Core.DataSources;
using PeakCan.Host.Core.Resources;

namespace PeakCan.Host.App.Workspace.Modules;

/// <summary>
/// 脚本模块：声明脚本视图、保存命令分支与关闭策略，并承接 ECU 种子 / Bench 缺失提示
/// 这两个 OpenView 特例的激活处理。
/// </summary>
public sealed class ScriptFeatureModule : IFeatureModule
{
    /// <summary>激活处理器：ecu.editor 只先做种子后继续激活；bench 缺失时给出状态提示并终止。</summary>
    public sealed class ActivationHandler : IViewActivationHandler
    {
        private readonly Action _seedEcu;
        private readonly Func<bool> _hasBench;
        private readonly Action _reportBenchUnavailable;

        public ActivationHandler(
            Action seedEcu,
            Func<bool> hasBench,
            Action reportBenchUnavailable)
        {
            _seedEcu = seedEcu ?? throw new ArgumentNullException(nameof(seedEcu));
            _hasBench = hasBench ?? throw new ArgumentNullException(nameof(hasBench));
            _reportBenchUnavailable = reportBenchUnavailable
                ?? throw new ArgumentNullException(nameof(reportBenchUnavailable));
        }

        public bool TryHandle(string viewTypeId, IViewPresenter presenter)
        {
            if (string.Equals(viewTypeId, "ecu.editor", StringComparison.Ordinal))
            {
                _seedEcu();
                return false;
            }

            if (string.Equals(viewTypeId, "bench", StringComparison.Ordinal) && !_hasBench())
            {
                _reportBenchUnavailable();
                return true;
            }

            return false;
        }
    }

    public FeatureModuleMetadata DescribeMetadata(IServiceProvider services)
        => new(
            "script",
            "脚本",
            [
                new ViewMetadata(
                    "script",
                    "脚本",
                    WorkspaceDockLayoutBuilder.MainCategory,
                    ViewCapability.Offline | ViewCapability.Write,
                    ViewInstancePolicy.Single,
                    DefaultPlacement.Floating,
                    MenuOrder: 40,
                    MenuGroup: "自动化",
                    ShortcutText: "Ctrl+4"),
            ],
            [
                new MeasurementTaskDescriptor(
                    "script",
                    "script",
                    services => MeasurementParticipantFactory.CreateScriptParticipant(
                        services.GetRequiredService<ScriptEngine>(),
                        services.GetRequiredService<ScriptViewModel>())),
            ],
            Array.Empty<ResourceKind>(),
            DataSourceKind.OfflineReadOnly);

    public FeatureModuleBinding Bind(FeatureModuleBindingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var scriptVm = context.Services.GetRequiredService<ScriptViewModel>();
        var shell = context.LegacyShell;

        ShellCommandDescriptor[] commands =
        [
            new(
                "file.save",
                "Ctrl+S",
                ctx => new ShellCommandResolution(
                    IsScriptFocused(ctx) ? "script" : SaveTargetFor(ctx),
                    shell?.ResolveSaveMenuTitle(ctx)
                        ?? (IsScriptFocused(ctx) ? "保存脚本(_S)" : "保存当前文档(_S)"),
                    true),
                async ctx =>
                {
                    if (IsScriptFocused(ctx))
                    {
                        await scriptVm.SaveCommand.ExecuteAsync(null).ConfigureAwait(true);
                        return;
                    }

                    if (shell is not null)
                        await shell.SaveCurrentCoreAsync().ConfigureAwait(true);
                }),
            new(
                "script.save",
                null,
                ctx =>
                {
                    var can = IsScriptFocused(ctx) && scriptVm.SaveCommand.CanExecute(null);
                    return new ShellCommandResolution(
                        can ? "script" : null,
                        can ? "保存脚本(_S)" : "保存脚本（脚本页未激活）",
                        can,
                        can ? null : "焦点不在脚本页");
                },
                async ctx =>
                {
                    if (IsScriptFocused(ctx))
                        await scriptVm.SaveCommand.ExecuteAsync(null).ConfigureAwait(true);
                }),
            new(
                "script.new",
                "Ctrl+N",
                ctx => new ShellCommandResolution(
                    IsScriptFocused(ctx) ? "script" : null,
                    "新建脚本",
                    true),
                async ctx =>
                {
                    if (!IsScriptFocused(ctx))
                    {
                        if (shell is not null)
                            shell.StatusMessage = "切换到脚本页后再新建";
                        return;
                    }

                    await scriptVm.NewCommand.ExecuteAsync(null).ConfigureAwait(true);
                }),
            new(
                "script.saveAs",
                "Ctrl+Shift+S",
                ctx => new ShellCommandResolution(
                    IsScriptFocused(ctx) ? "script" : null,
                    "另存为脚本",
                    true),
                async ctx =>
                {
                    if (!IsScriptFocused(ctx))
                    {
                        if (shell is not null)
                            shell.StatusMessage = "切换到脚本页后再另存为";
                        return;
                    }

                    await scriptVm.SaveAsCommand.ExecuteAsync(null).ConfigureAwait(true);
                }),
        ];

        var ecuEditor = context.Services.GetService(typeof(EcuScriptEditorViewModel))
            as EcuScriptEditorViewModel;
        var hil = context.Services.GetService(typeof(HilViewModel)) as HilViewModel;
        var hasBench = context.Services.GetService(typeof(BenchPanelViewModel)) is not null;
        Action seedEcu = () =>
        {
            if (ecuEditor is not null && hil is not null)
                ecuEditor.SeedIfEmpty(hil.EcuScriptPath);
        };
        Action reportBenchUnavailable = () =>
        {
            if (shell is not null)
                shell.StatusMessage = "台架面板不可用：未注入 BenchPanelViewModel";
        };

        return new FeatureModuleBinding(
            new Dictionary<string, Func<string, ViewInstance>>
            {
                ["script"] = _ => new ViewInstance(new ScriptView { DataContext = scriptVm }, scriptVm),
            },
            commands,
            Array.Empty<ViewStateCodecBinding>(),
            [new ViewClosePolicyBinding("script", _ => ViewClosePolicy.RemoveWithStopAndConfirm())],
            new ActivationHandler(seedEcu, () => hasBench, reportBenchUnavailable));
    }

    private static bool IsScriptFocused(ShellCommandContext context)
        => string.Equals(context.FocusedViewTypeId, "script", StringComparison.Ordinal);

    private static string SaveTargetFor(ShellCommandContext context)
        => context.FocusedViewTypeId switch
        {
            "replay" => "replay",
            "traceviewer" => "traceviewer",
            _ => "workspace",
        };
}
