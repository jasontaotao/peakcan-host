using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.Analysis.J1939;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.J1939;
using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.App.ViewModels;

/// <summary>Trace Viewer 的 J1939 分析流（L2 重组视图 + L3 解码帧序列，spec §9.2/9.3）。</summary>
public sealed partial class TraceViewerViewModel
{
    // Task 12：离线重组服务（DI singleton；测试构造未注入时由 ctor 兜底空实例）。
    private readonly J1939ReassemblyService _j1939Reassembly;
    private IReadOnlyList<ReplayFrame>? _decodeFrames;

    /// <summary>
    /// 最近一次重组的原始记录。展示行会按当前 DBC 从这里重建；原始帧表的
    /// 「缺失报文」判定也用它把多帧报文计入已见（见 RawFrameFlow）。
    /// </summary>
    private IReadOnlyList<ReassembledJ1939Message> _j1939Records =
        Array.Empty<ReassembledJ1939Message>();

    // 供 ITraceViewHost 单独查询主源的虚拟帧。
    private IReadOnlyList<ReplayFrame> _j1939VirtualFrames = Array.Empty<ReplayFrame>();

    // 每个文件独立重组。源集合替换时整批失效，禁止把主源样本借给其它曲线。
    private sealed record SourceFrames(IReadOnlyList<ReplayFrame> Raw, IReadOnlyList<ReplayFrame> Decoded);
    private readonly Dictionary<string, SourceFrames> _sourceFrames = new(StringComparer.Ordinal);

    private IReadOnlyList<ReplayFrame> DecodeFramesForSource(string sourceId)
    {
        var raw = _registry.GetService(sourceId)?.LoadedFrames;
        if (raw is not { Count: > 0 }) raw = _registry.GetFrames(sourceId);
        if (raw.Count == 0) return Array.Empty<ReplayFrame>();

        // 还原工作区时同一个 ID 的帧列表可能已经替换。只有原始快照相同才可复用。
        if (_sourceFrames.TryGetValue(sourceId, out var cached) && ReferenceEquals(raw, cached.Raw))
            return cached.Decoded;
        var messages = _j1939Reassembly.Reassemble(raw);
        var frames = messages.Count == 0 ? raw : J1939VirtualFrameMerger.Merge(raw, messages);
        _sourceFrames[sourceId] = new SourceFrames(raw, frames);
        return frames;
    }

    private IReadOnlyList<ReplayFrame> AnchorFrames(WatchedSignalRow row)
    {
        var id = row.SourceId ?? MasterSourceId;
        if (string.IsNullOrEmpty(id) && Sources.Count > 0) id = Sources[0].SourceId;
        return id is null ? Array.Empty<ReplayFrame>() : DecodeFramesForSource(id);
    }

    /// <summary>L2 重组消息行（完成时间升序）。</summary>
    public ObservableCollection<ReassembledMessageRow> ReassembledMessages { get; } = new();

    /// <summary>双击 Seek 的目标行（DataGrid SelectedItem TwoWay 绑定 + CommandParameter 数据源）。</summary>
    [ObservableProperty]
    private ReassembledMessageRow? _selectedReassembled;

    /// <summary>
    /// 信号解码路径的帧序列：原始帧 ∪ 完整重组的虚拟帧（按 Timestamp 稳定归并，同刻原始帧在前）。
    /// 未重组过时退回原始帧序列。帧计数类用途继续用 LoadedFrames，仅解码路径用本序列。
    /// </summary>
    public IReadOnlyList<ReplayFrame> DecodeFrames => _decodeFrames ?? _masterService?.LoadedFrames ?? Array.Empty<ReplayFrame>();

    /// <summary>
    /// 重组 + 重建解码帧序列（加载成功后调用；幂等）。无源（最后卸载后 master 恒为
    /// null）时清空 L2 行 + 虚拟帧输入后返回——Task 13 路由决策（stale-DecodeFrames）：
    /// 否则陈旧虚拟帧永久滞留、<see cref="DecodeFrames"/> 持续供给陈旧合并列表。
    /// </summary>
    [RelayCommand]
    private void RebuildJ1939Views()
    {
        if (_masterService is null)
        {
            _j1939Records = Array.Empty<ReassembledJ1939Message>();
            ReassembledMessages.Clear();
            _decodeFrames = null;   // DecodeFrames 退化为原始帧序列（此处 master null → 空序列）
            _sourceFrames.Clear();
            _j1939VirtualFrames = Array.Empty<ReplayFrame>();
            // 缺失报文清单依赖重组结果：记录清空后要让原始帧表重算。
            ScheduleRawFrameRefresh();
            return;
        }

        var raw = _masterService.LoadedFrames;
        var messages = _j1939Reassembly.Reassemble(raw);

        _j1939Records = messages;
        RebuildReassembledRows();

        _j1939VirtualFrames = J1939VirtualFrameMerger.ToVirtualFrames(messages);
        _decodeFrames = J1939VirtualFrameMerger.Merge(raw, messages);
        _sourceFrames[MasterSourceId] = new SourceFrames(raw, _decodeFrames);
        // 重组结果参与原始帧表的「缺失报文」判定：重算一次，消除多帧报文误报。
        // 走防抖调度：加载路径上的 SourcesChanged 可能已经排了一轮扫描。
        ScheduleRawFrameRefresh();
    }

    /// <summary>按当前 DBC 重建展示行（载荷 hex 不变，解码名/内容随 DBC 重算）。</summary>
    private void RebuildReassembledRows()
    {
        var source = Sources.FirstOrDefault(s => s.SourceId == MasterSourceId);
        // 先记下当前展开行：清空集合会让 DataGrid 的 TwoWay 选中项失效。
        var selectedSource = SelectedReassembled?.Source;
        ReassembledMessages.Clear();
        foreach (var record in _j1939Records)
            ReassembledMessages.Add(BuildReassembledRow(record,
                source is null ? _dbcService.Current : source.ChannelDbcs[record.Channel].Resolve(_dbcService.Current)));
        // 载入/切换 DBC 时按分析层记录引用回找，保持用户的展开详情不突然收起。
        if (selectedSource is not null)
            SelectedReassembled = ReassembledMessages.FirstOrDefault(
                row => ReferenceEquals(row.Source, selectedSource));
    }

    private static ReassembledMessageRow BuildReassembledRow(
        ReassembledJ1939Message record, DbcDocument? dbc)
    {
        var message = record.Message;
        var dataHex = message is null
            ? string.Empty
            : TraceViewModel.FormatHexWithSpaces(message.Payload);
        var definition = J1939VirtualFrameMerger.FindMessageForReassembled(dbc, record);
        // 未载入 DBC 时留空，不伪造「未定义」；载入了但找不到定义才明确标「未定义」。
        var messageName = definition?.Name
            ?? (dbc is null || message is null ? string.Empty : "未定义");
        var decoded = FormatReassembledDecoded(record, definition, message?.Payload);
        return new ReassembledMessageRow(record, messageName, dataHex, decoded);
    }

    /// <summary>
    /// 完整载荷按 DBC 解码。<para>
    /// 只有 Complete 且载荷覆盖 DBC 定义长度时才解码：截断/丢包载荷含 0xFF 占位，
    /// 长度不足时 SignalDecoder 会按 0 补齐——这两种情况必须明确「未解码」，
    /// 不能把占位值当成真实信号值。
    /// </para>
    /// </summary>
    private static string FormatReassembledDecoded(
        ReassembledJ1939Message record, Message? definition, byte[]? payload)
    {
        if (definition is null) return string.Empty;
        return record.Status switch
        {
            ReassemblyStatus.PacketLoss =>
                "缺失包（缺失字节按 0xFF 填充）· 未解码",
            ReassemblyStatus.Truncated =>
                "录制截断（缺失字节按 0xFF 填充）· 未解码",
            ReassemblyStatus.Complete => payload is null
                ? string.Empty
                : payload.Length < definition.Dlc
                    ? string.Create(CultureInfo.InvariantCulture,
                        $"DLC 不足（重组 {payload.Length} < DBC {definition.Dlc}）· 未解码")
                    : DbcDecodeBackgroundService.FormatDecoded(definition, payload.AsSpan()),
            _ => string.Empty,
        };
    }

    /// <summary>双击重组行 → 跳转 TP.CM 帧（复用 IChatToolContext.Seek 同路径的 _masterService.Seek）。</summary>
    [RelayCommand]
    private void SeekToReassembled(ReassembledMessageRow? row)
    {
        // Message 可为 null（Evicted/Superseded 诊断行无消息可跳转）。
        if (row?.Message is null || _masterService is null)
            return;
        // 本地副本：字段的可空流态不跨 lambda 边界。RunOnUi（DispatcherExtensions 同款三路径）：
        // 无 Application（单测）或已在 UI 线程 → 内联执行；生产 worker → Dispatcher.Invoke 同步 marshal。
        var master = _masterService;
        ((Action)(() => master.Seek(row.Message.FirstFrameTimestampSec))).RunOnUi();
    }
}
