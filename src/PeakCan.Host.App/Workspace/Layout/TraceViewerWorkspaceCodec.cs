using System.Text.Json.Nodes;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Workspace.Layout;

/// <summary>
/// TraceViewer 的生产 view state codec（9c Task 13）。VM 是窗口级 transient、按需物化，
/// 组合根注入延迟 provider，codec 在捕获/恢复时才解析当前实例。
/// </summary>
public sealed class TraceViewerWorkspaceCodec(Func<TraceViewerViewModel?> vmProvider)
    : IWorkspaceViewStateCodec
{
    private readonly Func<TraceViewerViewModel?> _vmProvider =
        vmProvider ?? throw new ArgumentNullException(nameof(vmProvider));

    /// <summary>
    /// 捕获：以原文为底座做三路合并——命中项更新轴与标志、未知字段原样保留、
    /// 只有用户真实 Remove/Unplot 的项才删除。运行时 GUID 永不写入。
    /// VM 未物化必须抛错：静默返回原文会掩盖「视图存在但无法保存」的接线错误。
    /// </summary>
    public JsonNode Capture(
        string instanceId, JsonNode originalState, WorkspaceViewStateContext context)
    {
        var vm = _vmProvider() ?? throw new InvalidOperationException(
            $"traceviewer codec capture: VM 未物化 ({instanceId})");
        return TraceViewerViewportState.Merge(
            originalState, vm.CaptureViewportSeries(context),
            context.UnresolvedPersistedSourceIds, vm.UserRemovedViewportKeys);
    }

    /// <summary>
    /// 应用：Ruling P21——每次 Apply 先重建恢复会话，清掉上一文档的
    /// Deferred/Applied/UserRemoved，防止跨文档误删；再按持久身份重建 series。
    /// 空 resolver 是 S2 的合法暂存：RestoreViewports 登记 Pending 而不伪造 series。
    /// </summary>
    public void Apply(string instanceId, JsonNode state, WorkspaceViewStateContext context)
    {
        var vm = _vmProvider() ?? throw new InvalidOperationException(
            $"traceviewer codec apply: VM 未物化 ({instanceId})");
        vm.ResetViewportRestoreSession();
        vm.RestoreViewports(TraceViewerViewportState.Parse(state), context);
    }

    public JsonNode RemapPersistedSourceIds(
        JsonNode state, IReadOnlyDictionary<string, string> persistedSourceIdRemap)
        => TraceViewerViewportState.Remap(state, persistedSourceIdRemap);
}
