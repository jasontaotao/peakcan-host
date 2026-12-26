namespace PeakCan.Host.App.Workspace.Modules;

/// <summary>按 CommandId 解析并执行模块声明的命令；解析与执行共用同一份定义。</summary>
public sealed class ShellCommandRouter : IShellCommandRouter
{
    private readonly Dictionary<string, ShellCommandDescriptor> _byId;

    public ShellCommandRouter(IEnumerable<ShellCommandDescriptor> commands)
    {
        ArgumentNullException.ThrowIfNull(commands);

        var list = commands.ToList();
        _byId = new Dictionary<string, ShellCommandDescriptor>(StringComparer.Ordinal);
        var gestures = new HashSet<string>(StringComparer.Ordinal);
        foreach (var command in list)
        {
            if (string.IsNullOrWhiteSpace(command.CommandId))
                throw new ArgumentException("command id is required", nameof(commands));

            if (!_byId.TryAdd(command.CommandId, command))
                throw new InvalidOperationException($"duplicate command id: {command.CommandId}");

            if (!string.IsNullOrWhiteSpace(command.Gesture))
            {
                var normalized = NormalizeGesture(command.Gesture);
                if (normalized.Length > 0 && !gestures.Add(normalized))
                    throw new InvalidOperationException($"duplicate shell gesture: {command.Gesture}");
            }
        }

        Commands = list;
    }

    public IReadOnlyList<ShellCommandDescriptor> Commands { get; }

    public ShellCommandResolution Resolve(string commandId, ShellCommandContext context)
        => _byId.TryGetValue(commandId, out var descriptor)
            ? descriptor.Resolve(context)
            : new ShellCommandResolution(null, "未知命令", false, $"未知命令：{commandId}");

    public async Task ExecuteAsync(string commandId, ShellCommandContext context)
    {
        if (!_byId.TryGetValue(commandId, out var descriptor)) return;

        var resolution = descriptor.Resolve(context);
        if (!resolution.CanExecute) return;

        await descriptor.ExecuteAsync(context).ConfigureAwait(true);
    }

    private static string NormalizeGesture(string gesture)
        => string.Concat(gesture.Where(c => !char.IsWhiteSpace(c))).ToLowerInvariant();
}
