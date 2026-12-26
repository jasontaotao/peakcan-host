using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.Workspace.Context;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// 4e-3：工作台 Trace 视图的「在 AI 中分析」入口（子 spec §4.1）。
/// <para>
/// 快照携带真实帧坐标（ID + 扩展位 + 通道 + 微秒）与 DBC 引用；
/// 证据链接的反向落点是本工作台的 Trace 行（<c>EvidenceLocator.TryLocateFrame</c>），
/// **不是** TraceViewer 窗口——两者的 SourceId 域不互通（子 spec §2.1）。
/// </para>
/// </summary>
public sealed partial class TraceViewModel
{
    private AiConversationViewModel? _ai;
    private Func<string>? _currentSourceId;
    private Func<long>? _currentSourceRevision;
    private string _viewInstanceId = "trace";
    private IViewPresenter? _presenter;

    /// <summary>
    /// 唯一的依赖安装入口（子 spec §4.1）。**不改既有 ctor**：
    /// <c>TraceInstanceFactory</c> 直接 new VM，ctor 注入会让多实例在创建时
    /// 拿不到壳级依赖。
    /// <para>
    /// 命令在视图物化时已生成；安装完成后必须刷新可用性，否则按钮保持
    /// 「无 AI 依赖」时的禁用态。
    /// </para>
    /// </summary>
    internal void ConfigureHandoff(
        AiConversationViewModel ai,
        Func<string> currentSourceId,
        string viewInstanceId,
        IViewPresenter presenter,
        Func<long>? currentSourceRevision = null)
    {
        _ai = ai ?? throw new ArgumentNullException(nameof(ai));
        _currentSourceId = currentSourceId ?? throw new ArgumentNullException(nameof(currentSourceId));
        _viewInstanceId = viewInstanceId ?? throw new ArgumentNullException(nameof(viewInstanceId));
        _presenter = presenter ?? throw new ArgumentNullException(nameof(presenter));
        _currentSourceRevision = currentSourceRevision;
        AnalyzeSelectedFrameInAiCommand.NotifyCanExecuteChanged();
    }

    /// <summary>测试接缝：读取当前安装的视图实例 ID。</summary>
    internal string HandoffViewInstanceIdForTest => _viewInstanceId;

    private bool CanAnalyzeSelectedFrameInAi()
        => _ai is not null && _presenter is not null && SelectedEntry is not null;

    /// <summary>
    /// 把当前选中帧构造为不可变证据快照并预填 AI 输入框（不自动发送）。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanAnalyzeSelectedFrameInAi))]
    private void AnalyzeSelectedFrameInAi()
    {
        if (SelectedEntry is not { } entry || _ai is null) return;

        // 未连接/会话已结束：空 sourceId 会让不同会话的同坐标帧共用证据域，
        // 且空 ID 永远进不了 Unresolved（MarkUnresolved 对空串直接 return）。
        // 明确提示，不构造假快照。
        var sourceId = _currentSourceId?.Invoke() ?? "";
        if (string.IsNullOrEmpty(sourceId))
        {
            _ai.ChatPrefillHint = "当前没有活动的实时会话，无法创建证据快照；连接通道后再试";
            _presenter?.TryPresent("ai");
            return;
        }

        // 没有 DBC 或 ID 不在 DBC 中时 MessageName 为 null——不阻止 Handoff，
        // 快照里如实留空，AI 仍能看到帧坐标与原始字节。
        string? messageName = null;
        if (TryResolveMessage(entry.Id.Raw,
                entry.Id.Format == FrameFormat.Extended, out var message, out _, entry.Channel.Handle))
            messageName = message.Name;

        var selected = new TraceSelected(
            entry.Id.Raw,
            entry.Id.Format == FrameFormat.Extended,
            entry.Timestamp.TotalMicroseconds,
            messageName,
            SignalName: null);

        var sourceRevision = _currentSourceRevision?.Invoke() ?? 0;
        var evidence = HandoffCoordinator.CreateEvidence(
            HandoffOrigin.Trace,
            sourceId,
            resourceFingerprint: null,
            channelHandle: entry.Channel.Handle,
            range: new TimeRange(entry.Timestamp.TotalMicroseconds, entry.Timestamp.TotalMicroseconds),
            selected,
            resources: _dbcService?.ResolveLive(entry.Channel.Handle) is { } dbc
                ? new[] { new ResourceRef("dbc", dbc.SourcePath, null) }
                : Array.Empty<ResourceRef>(),
            anchor: new EvidenceRef(
                sourceId, entry.Channel.Handle, entry.Timestamp.TotalMicroseconds,
                ViewInstanceId: _viewInstanceId,
                FrameIdRaw: entry.Id.Raw,
                FrameIsExtended: entry.Id.Format == FrameFormat.Extended)
            {
                SourceRevision = sourceRevision,
            },
            sourceRevision: sourceRevision);

        // 可见落点：ai 视图默认 Hidden，只预填用户看不到（子 spec §4.1.1）。
        // 激活失败由壳写状态栏；证据已构造，用户手动打开 ai 后仍能看到预填。
        _presenter?.TryPresent("ai");
        _ai.AcceptChatHandoff(evidence,
            string.Create(CultureInfo.InvariantCulture,
                $"请分析这一帧：0x{entry.Id.Raw:X} @ {entry.Timestamp.TotalMicroseconds / 1_000_000.0:F6}s")
            + (messageName is null ? "" : $"，消息 {messageName}"),
            "已填入帧分析问题，按发送开始分析");
    }
}
