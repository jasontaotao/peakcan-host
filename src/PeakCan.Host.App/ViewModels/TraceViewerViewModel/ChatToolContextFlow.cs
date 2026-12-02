using PeakCan.Host.App.Services.ChatTools;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// TraceViewer 窗口侧的 <see cref="IChatToolContext"/> **转发层**。
/// <para>
/// 真正的实现已抽到单例 <see cref="TraceChatToolContext"/>（子 spec §2.2：
/// 对话 VM 是单例，工具上下文不能挂在 transient 的窗口 VM 上）。
/// 这里保留接口实现，让 NM 面板的 3 处 <c>((IChatToolContext)this).GetNmSnapshotAsync</c>
/// 与既有测试零改动。
/// </para>
/// <para>
/// <b>为什么是转发而不是删除</b>：NM 面板是窗口 UI，它调 NM 分析天然要走
/// 「当前窗口」的上下文；删掉这个实现会迫使面板改依赖，而收益为零。
/// </para>
/// </summary>
public sealed partial class TraceViewerViewModel
{
    double IChatToolContext.AnchorTimestampSeconds => _anchorTimestampSeconds;
    double IChatToolContext.BlueAnchorTimestampSeconds => _blueAnchorTimestampSeconds;
    DbcDocument? IChatToolContext.CurrentDbc => _dbcService.Current;
    IReadOnlyList<WatchedSignalRow> IChatToolContext.WatchedSignals => WatchedSignals;
    IReadOnlyList<WatchedSignalGroup> IChatToolContext.SignalGroups => SignalGroups;
    IReadOnlyList<string> IChatToolContext.LoadedSourceIds => _chatToolContext!.LoadedSourceIds;

    void IChatToolContext.AddWatchedSignals(IEnumerable<WatchedSignalRow> rows)
        => _chatToolContext!.AddWatchedSignals(rows);

    WatchMutationResult IChatToolContext.RemoveWatchedSignal(string signalKey, string? messageName)
        => _chatToolContext!.RemoveWatchedSignal(signalKey, messageName);

    void IChatToolContext.RefreshAtAnchor(double timestampSeconds)
        => _chatToolContext!.RefreshAtAnchor(timestampSeconds);

    void IChatToolContext.RefreshAtAnchorBlue(double timestampSeconds)
        => _chatToolContext!.RefreshAtAnchorBlue(timestampSeconds);

    bool IChatToolContext.Seek(double timestampSeconds)
        => _chatToolContext!.Seek(timestampSeconds);

    TraceInfo IChatToolContext.GetTraceInfo() => _chatToolContext!.GetTraceInfo();

    DbcInfo IChatToolContext.GetDbcInfo() => _chatToolContext!.GetDbcInfo();

    string IChatToolContext.CreateGroup(string name, IReadOnlyList<string>? signalKeys)
        => _chatToolContext!.CreateGroup(name, signalKeys);

    int IChatToolContext.AddToGroup(string groupId, IReadOnlyList<string> signalKeys)
        => _chatToolContext!.AddToGroup(groupId, signalKeys);

    int IChatToolContext.RemoveFromGroup(string groupId, IReadOnlyList<string> signalKeys)
        => _chatToolContext!.RemoveFromGroup(groupId, signalKeys);

    void IChatToolContext.SetGroupNotes(string groupId, string notes)
        => _chatToolContext!.SetGroupNotes(groupId, notes);

    WatchMutationResult IChatToolContext.SetSignalAlias(
        string signalKey, string? alias, string? messageName)
        => _chatToolContext!.SetSignalAlias(signalKey, alias, messageName);

    IReadOnlyList<ReplayFrame> IChatToolContext.GetFrames(string sourceId)
        => _chatToolContext!.GetFrames(sourceId);

    bool IChatToolContext.HasJ1939Reassembly
        => _chatToolContext!.HasJ1939Reassembly;

    Task<NmToolSnapshot> IChatToolContext.GetNmSnapshotAsync(NmToolQuery query, CancellationToken ct)
        => _chatToolContext!.GetNmSnapshotAsync(query, ct);
}
