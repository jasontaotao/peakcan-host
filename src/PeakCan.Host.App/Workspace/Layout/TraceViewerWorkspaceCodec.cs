using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Workspace.Layout;

/// <summary>
/// 保存成功钩子（9c Task 16）：协调器在文档真正写盘成功后通知 live codec。
/// 只有成功保存才允许改变视图恢复会话（例如 Pending→DeferredOriginal）；
/// 保存失败/取消绝不能调用。
/// </summary>
public interface IWorkspaceViewStateCodecSaveAware
{
    void OnWorkspaceSaved(string instanceId);
}

/// <summary>
/// TraceViewer 的生产 view state codec（9c Task 13）。VM 是窗口级 transient、按需物化，
/// 组合根注入延迟 provider，codec 在捕获/恢复时才解析当前实例。
/// </summary>
public sealed class TraceViewerWorkspaceCodec(
    Func<TraceViewerViewModel?> vmProvider,
    ILogger<TraceViewerWorkspaceCodec> logger)
    : IWorkspaceViewStateCodec,
    IWorkspaceViewStateCodecSaveAware
{
    private readonly Func<TraceViewerViewModel?> _vmProvider =
        vmProvider ?? throw new ArgumentNullException(nameof(vmProvider));

    // Finding 1：Apply 的恢复 warning 必须可观察。codec 是恢复链的最后一环，
    // 吞掉 report 会让“viewport 没恢复”变成静默降级。
    private readonly ILogger<TraceViewerWorkspaceCodec> _logger =
        logger ?? throw new ArgumentNullException(nameof(logger));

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
    /// 恢复报告逐条落日志（Finding 1）：未识别/未解析/缺 DBC/零帧/Pending 都不得静默。
    /// </summary>
    public void Apply(string instanceId, JsonNode state, WorkspaceViewStateContext context)
    {
        var vm = _vmProvider() ?? throw new InvalidOperationException(
            $"traceviewer codec apply: VM 未物化 ({instanceId})");
        vm.ResetViewportRestoreSession();
        var report = vm.RestoreViewports(TraceViewerViewportState.Parse(state), context);
        foreach (var warning in report.Warnings)
        {
            _logger.LogWarning(
                "traceviewer viewport restore warning ({InstanceId}): {Warning}",
                instanceId, warning);
        }

        if (report.Pending > 0)
        {
            // 聚合行让“恢复成功了多少、还差多少”在日志里一眼可见。
            _logger.LogWarning(
                "traceviewer viewport restore incomplete ({InstanceId}): " +
                "{Rebuilt} rebuilt, {Pending} pending",
                instanceId, report.Rebuilt, report.Pending);
        }
    }

    /// <summary>
    /// 保存成功：未解析/未建 series 的 Pending 转 DeferredOriginal（spec §4.8）。
    /// VM 未物化时静默返回——保存已经完成，视图不在不是错误。
    /// </summary>
    public void OnWorkspaceSaved(string instanceId)
        => _vmProvider()?.MarkSavedAndDeferPending();

    public JsonNode RemapPersistedSourceIds(
        JsonNode state, IReadOnlyDictionary<string, string> persistedSourceIdRemap)
        => TraceViewerViewportState.Remap(state, persistedSourceIdRemap);
}
