using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.Workspace.Modules;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class AppShellViewModel
{
    private IShellCommandRouter? _commandRouter;
    private IReadOnlyList<IViewActivationHandler> _activationHandlers =
        Array.Empty<IViewActivationHandler>();
    private static readonly IViewPresenter NoOpPresenter = new NoOpViewPresenter();

    internal void SetCommandRouter(IShellCommandRouter router) => _commandRouter = router;

    internal bool HasRoutedCommand(string commandId)
        => _commandRouter?.Commands.Any(
            command => string.Equals(command.CommandId, commandId, StringComparison.Ordinal)) == true;

    internal void SetActivationHandlers(IReadOnlyList<IViewActivationHandler> handlers)
        => _activationHandlers = handlers;

    private bool TryHandleActivation(string viewTypeId)
    {
        foreach (var handler in _activationHandlers)
        {
            if (handler.TryHandle(viewTypeId, NoOpPresenter))
                return true;
        }

        return false;
    }

    private sealed class NoOpViewPresenter : IViewPresenter
    {
        public bool TryPresent(string viewTypeId) => false;
    }

    public ShellCommandContext CurrentCommandContext =>
        new(FocusedViewInstanceId, IsScriptTabActive ? "script" : FocusedViewTypeId, ActivePageViewInstanceId, null);

    /// <summary>XAML 路由命令入口：按 CommandParameter 的 CommandId 交给路由器。</summary>
    [RelayCommand]
    private Task RouteAsync(string? commandId)
        => string.IsNullOrWhiteSpace(commandId) || _commandRouter is null
            ? Task.CompletedTask
            : _commandRouter.ExecuteAsync(commandId, CurrentCommandContext);
}
