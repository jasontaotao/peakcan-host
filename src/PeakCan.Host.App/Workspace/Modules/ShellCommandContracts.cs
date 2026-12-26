namespace PeakCan.Host.App.Workspace.Modules;

/// <summary>命令解析/执行时的焦点与参数上下文。</summary>
public sealed record ShellCommandContext(
    string? FocusedViewInstanceId,
    string? FocusedViewTypeId,
    string? ActivePageViewInstanceId,
    string? CommandArgument);

/// <summary>命令解析结果：菜单标题、CanExecute 与禁用原因共享同一口径。</summary>
public sealed record ShellCommandResolution(
    string? TargetId,
    string Title,
    bool CanExecute,
    string? DisabledReason = null);

/// <summary>模块声明的命令：解析与执行成对注册。</summary>
public sealed record ShellCommandDescriptor(
    string CommandId,
    string? Gesture,
    Func<ShellCommandContext, ShellCommandResolution> Resolve,
    Func<ShellCommandContext, Task> ExecuteAsync);

public interface IShellCommandRouter
{
    IReadOnlyList<ShellCommandDescriptor> Commands { get; }

    ShellCommandResolution Resolve(string commandId, ShellCommandContext context);

    Task ExecuteAsync(string commandId, ShellCommandContext context);
}
