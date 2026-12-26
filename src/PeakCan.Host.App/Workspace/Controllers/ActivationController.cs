using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.Workspace.Modules;

namespace PeakCan.Host.App.Workspace.Controllers;

/// <summary>
/// 视图激活意图的模块分派：先让模块激活处理器处理特殊入口（如录制切换），
/// 未被处理时才回落到停靠树激活。
/// </summary>
public sealed class ActivationController
{
    private readonly ShellModuleRuntime? _runtime;

    public ActivationController(ShellModuleRuntime? runtime) => _runtime = runtime;

    public bool TryHandle(string viewTypeId, IViewPresenter presenter)
    {
        if (_runtime is null) return false;
        foreach (var handler in _runtime.ActivationHandlers)
        {
            if (handler.TryHandle(viewTypeId, presenter))
                return true;
        }

        return false;
    }
}
