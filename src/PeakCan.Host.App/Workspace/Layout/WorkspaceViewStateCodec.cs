using System.Text.Json.Nodes;

namespace PeakCan.Host.App.Workspace.Layout;

/// <summary>
/// 单个视图实例的状态编解码器（spec §4.2）。
/// 9a 没有生产实现：未注册的类型由协调器原样透传 state。
/// 实现不得吞异常——codec 失败必须让调用方观察并转为 CaptureFailed。
/// </summary>
public interface IWorkspaceViewStateCodec
{
    JsonNode Capture(string instanceId);

    void Apply(string instanceId, JsonNode state);
}

/// <summary>
/// 按视图 typeId 解析 codec 的注册表。与视图目录同一原则：每个 typeId 只有一个来源，
/// 重复注册直接抛错，禁止后注册者静默覆盖。
/// </summary>
public sealed class WorkspaceViewStateCodecRegistry
{
    private readonly Dictionary<string, IWorkspaceViewStateCodec> _byTypeId = new(StringComparer.Ordinal);

    public void Register(string typeId, IWorkspaceViewStateCodec codec)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(typeId);
        ArgumentNullException.ThrowIfNull(codec);

        if (!_byTypeId.TryAdd(typeId, codec))
        {
            throw new InvalidOperationException(
                $"view state codec for type '{typeId}' is already registered; " +
                "同一视图类型的 codec 只能有一个来源，重复注册会让保存/恢复行为不确定");
        }
    }

    public bool TryGet(string typeId, out IWorkspaceViewStateCodec? codec)
        => _byTypeId.TryGetValue(typeId, out codec);
}
