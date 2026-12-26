using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PeakCan.Host.Analysis.J1939;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.Core.Analysis;
using PeakCan.Host.Core.J1939;
using PeakCan.Host.Core.Replay;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// 离线原始帧表。TDD GREEN 切片 1：主时钟源、行渲染、分页、方向。
/// 过滤 / 统计 / DBC 叠加在后续切片补齐。
/// </summary>
public sealed partial class TraceViewerViewModel
{
    /// <summary>每页帧数。</summary>
    public const int RawFramePageSize = 1000;

    /// <summary>缺帧判定阈值：max 间隔超过标称周期的 3 倍即疑似缺帧。</summary>
    public const double RawFrameMissingThresholdFactor = 3.0;

    private const int RawFrameDebounceMs = 250;

    [ObservableProperty]
    private bool _isRawFramesExpanded;

    [ObservableProperty]
    private string _rawFrameFilterText = "";

    [ObservableProperty]
    private string _rawFrameStartText = "";

    [ObservableProperty]
    private string _rawFrameEndText = "";

    /// <summary>通道过滤："全部"/空 = 不过滤，其余为 "0x51" 这类显示值。</summary>
    [ObservableProperty]
    private string _rawFrameChannelFilter = "全部";

    [ObservableProperty]
    private ObservableCollection<string> _rawFrameChannels = new() { "全部" };

    /// <summary>页码输入框（配合「跳转」命令；非法输入不改变当前页）。</summary>
    [ObservableProperty]
    private string _rawFramePageJumpText = "";

    [ObservableProperty]
    private string _rawFrameHint = "";

    [ObservableProperty]
    private string _rawFrameSourceLabel = "";

    [ObservableProperty]
    private string _rawFrameCountText = "";

    [ObservableProperty]
    private int _rawFramePageNumber = 1;

    [ObservableProperty]
    private int _rawFramePageCount = 1;

    [ObservableProperty]
    private ObservableCollection<RawFrameRow> _rawFrameRows = new();

    [ObservableProperty]
    private ObservableCollection<RawFrameStatRow> _rawFrameStats = new();

    [ObservableProperty]
    private ObservableCollection<string> _rawFrameMissingMessages = new();

    /// <summary>后台扫描进行中标志（面板可显示忙碌态）。</summary>
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(PlotRawFrameSignalCommand))]
    private bool _isRawFrameScanning;

    private IReadOnlyList<ReplayFrame> _rawFrames = Array.Empty<ReplayFrame>();
    private List<int> _rawFilteredIndexes = new();
    private IReadOnlyDictionary<ushort, RawChannelDbc> _rawDbcs = new Dictionary<ushort, RawChannelDbc>();
    private CancellationTokenSource? _rawFrameDebounceCts;
    private CancellationTokenSource? _rawFrameScanCts;
    private int _rawFrameGeneration;
    private bool _rawSuppressSchedule;

    partial void OnRawFrameFilterTextChanged(string value) => ScheduleRawFrameRefresh();

    partial void OnRawFrameChannelFilterChanged(string value) => ScheduleRawFrameRefresh();

    partial void OnRawFrameStartTextChanged(string value) => ScheduleRawFrameRefresh();

    partial void OnRawFrameEndTextChanged(string value) => ScheduleRawFrameRefresh();

    partial void OnIsRawFramesExpandedChanged(bool value)
    {
        if (value)
        {
            ScheduleRawFrameRefresh(immediate: true);
            return;
        }
        // 收起面板：取消在途扫描并释放帧引用。否则卸载 trace 后收起面板，
        // 头部仍显示已卸载源，且 _rawFrames / 索引列表钉住整份解析帧表。
        CancelRawFrameWorkAndClear();
    }

    /// <summary>测试接缝：绕过防抖，直接跑一次完整扫描并应用结果。</summary>
    internal Task RefreshRawFramesForTestAsync()
        => RefreshRawFramesAsync(CancellationToken.None);

    private async Task<bool> RefreshRawFramesAsync(CancellationToken externalToken, int? focusIndex = null)
    {
        if (_disposed) return false;
        var master = _masterService;
        if (!IsRawFramesExpanded || master is null)
        {
            ClearRawFrameState();
            return false;
        }

        var frames = master.LoadedFrames;
        var source = _registry.Sources.FirstOrDefault(s => s.SourceId == MasterSourceId);
        var dbc = _dbcService.Current;
        var bindings = source?.ChannelDbcs.Snapshot;
        var filter = RawFrameFilterParser.Parse(RawFrameFilterText);
        var window = RawFrameWindowParser.Parse(RawFrameStartText, RawFrameEndText);
        var channel = ParseRawFrameChannel(RawFrameChannelFilter);
        // 快照引用：_j1939Records 常被整体替换（加载/切 master），扫描在后台线程
        // 只读这一份列表，不触摸 ObservableCollection。
        var j1939Records = _j1939Records;

        _rawFrameScanCts?.Cancel();
        _rawFrameScanCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        _rawFrameScanCts = cts;
        var token = cts.Token;
        var generation = ++_rawFrameGeneration;
        IsRawFrameScanning = true;
        RawFrameScanData data;
        try
        {
            data = await Task.Run(
                    () => ScanRawFrames(
                        frames, filter, window, channel, dbc, bindings, j1939Records, token), token)
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (generation == _rawFrameGeneration)
                IsRawFrameScanning = false;
        }

        // 陈旧结果：换 master / 换 DBC / 关窗后新一轮扫描已经接管。
        if (generation != _rawFrameGeneration || _disposed || token.IsCancellationRequested
            || !ReferenceEquals(master, _masterService))
            return false;

        // 定位只对未筛选的原始帧序列有效。扫描期间用户重新筛选时交给新一轮扫描。
        if (focusIndex is { } i && (RawFrameFilterText.Length > 0 || RawFrameStartText.Length > 0 ||
            RawFrameEndText.Length > 0 || ParseRawFrameChannel(RawFrameChannelFilter) is not null ||
            i < 0 || i >= data.FilteredIndexes.Count || data.FilteredIndexes[i] != i))
            return false;
        ApplyRawFrameScan(frames, data, source, filter, window, (focusIndex ?? 0) / RawFramePageSize + 1);
        return true;
    }

    private void ApplyRawFrameScan(
        IReadOnlyList<ReplayFrame> frames, RawFrameScanData data,
        TraceSource? source, RawFrameFilter filter, RawFrameWindow window, int page)
    {
        _rawFrames = frames;
        _rawFilteredIndexes = data.FilteredIndexes;
        _rawDbcs = data.Dbcs;
        var channelOptions = new List<string> { "全部" };
        channelOptions.AddRange(data.Channels);
        // ComboBox 在 ItemsSource 替换时会把不存在的 SelectedItem 同步写回 null。
        // 替换 + 复位放进抑制区间，避免 ComboBox 回写与复位各触发一轮扫描。
        var channelReset = false;
        _rawSuppressSchedule = true;
        try
        {
            RawFrameChannels = new ObservableCollection<string>(channelOptions);
            if (!channelOptions.Contains(RawFrameChannelFilter))
            {
                RawFrameChannelFilter = "全部";
                channelReset = true;
            }
        }
        finally
        {
            _rawSuppressSchedule = false;
        }
        RawFrameSourceLabel = source?.DisplayName ?? "";
        RawFrameHint = BuildRawFrameHint(filter, window);
        RawFrameCountText = string.Create(
            CultureInfo.InvariantCulture,
            $"{data.FilteredIndexes.Count:N0} / {frames.Count:N0} 帧 · " +
            $"{data.DistinctIdCount:N0} 个 ID");
        RawFramePageCount = Math.Max(
            1, (data.FilteredIndexes.Count + RawFramePageSize - 1) / RawFramePageSize);
        GoToRawFramePage(page);
        RawFrameStats = new ObservableCollection<RawFrameStatRow>(data.Stats);
        RawFrameMissingMessages = new ObservableCollection<string>(data.MissingMessages);

        // 本轮扫描用的是已失效的通道条件，结果可能是空集。复位后必须重扫一次，
        // 否则下拉显示「全部」而帧表停在旧过滤结果。
        if (channelReset)
        {
            RawFrameChannelResetCountForTest++;
            ScheduleRawFrameRefresh();
        }
    }

    private void ScheduleRawFrameRefresh(bool immediate = false)
    {
        if (_disposed) return;
        if (_rawSuppressSchedule) return;
        if (SuppressRawFrameAutoRefreshForTest) return;
        if (!IsRawFramesExpanded) return;

        _rawFrameDebounceCts?.Cancel();
        _rawFrameDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _rawFrameDebounceCts = cts;
        _ = DebouncedRawFrameRefreshAsync(immediate, cts.Token);
    }

    private void CancelRawFrameWorkAndClear()
    {
        _rawFrameDebounceCts?.Cancel();
        _rawFrameDebounceCts?.Dispose();
        _rawFrameDebounceCts = null;
        _rawFrameScanCts?.Cancel();
        _rawFrameScanCts?.Dispose();
        _rawFrameScanCts = null;
        _rawFrameGeneration++;
        IsRawFrameScanning = false;
        ClearRawFrameState();
    }

    private async Task DebouncedRawFrameRefreshAsync(bool immediate, CancellationToken token)
    {
        try
        {
            if (!immediate)
                await Task.Delay(RawFrameDebounceMs, token).ConfigureAwait(true);
            await RefreshRawFramesAsync(token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // 用户继续输入 / 换源 / 关窗：由新一轮扫描或 Dispose 接手。
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Raw frame scan failed");
        }
    }

    internal bool SuppressRawFrameAutoRefreshForTest { get; set; }

    /// <summary>测试接缝：通道陈旧选择复位后请求重扫的次数。</summary>
    internal int RawFrameChannelResetCountForTest { get; private set; }

    internal void SetRawFramesExpandedForTest(bool value)
    {
        SuppressRawFrameAutoRefreshForTest = true;
        IsRawFramesExpanded = value;
    }

    internal void SetRawFrameFilterForTest(string value)
    {
        SuppressRawFrameAutoRefreshForTest = true;
        RawFrameFilterText = value;
    }

    internal void SetRawFrameWindowForTest(string start, string end)
    {
        SuppressRawFrameAutoRefreshForTest = true;
        RawFrameStartText = start;
        RawFrameEndText = end;
    }

    internal void SetRawFrameChannelFilterForTest(string value)
    {
        SuppressRawFrameAutoRefreshForTest = true;
        RawFrameChannelFilter = value;
    }

    public void GoToRawFramePage(int pageNumber)
    {
        var page = Math.Clamp(pageNumber, 1, RawFramePageCount);
        RawFramePageNumber = page;
        RawFramePageJumpText = page.ToString(CultureInfo.InvariantCulture);
        RawFrameRows = BuildRawFramePage(page, _rawFrames, _rawFilteredIndexes);
    }

    [RelayCommand]
    public void NextRawFramePage() => GoToRawFramePage(RawFramePageNumber + 1);

    [RelayCommand]
    public void PreviousRawFramePage() => GoToRawFramePage(RawFramePageNumber - 1);

    [RelayCommand]
    public void JumpRawFramePage()
    {
        if (!int.TryParse(RawFramePageJumpText.Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var page))
            return;
        GoToRawFramePage(page);
    }

    [RelayCommand]
    public void FilterByRawFrameStat(RawFrameStatRow? row)
    {
        if (row is null) return;
        RawFrameChannelFilter = row.ChannelText;
        RawFrameFilterText = row.IdText;
    }

    [RelayCommand]
    public void ClearRawFrameFilter()
    {
        RawFrameFilterText = "";
        RawFrameStartText = "";
        RawFrameEndText = "";
        RawFrameChannelFilter = "全部";
    }

    internal void DisposeRawFrameFlow()
    {
        _rawFrameDebounceCts?.Cancel();
        _rawFrameDebounceCts?.Dispose();
        _rawFrameDebounceCts = null;
        _rawFrameScanCts?.Cancel();
        _rawFrameScanCts?.Dispose();
        _rawFrameScanCts = null;
        _rawFrameGeneration++;
    }

    private void ClearRawFrameState()
    {
        _rawFrames = Array.Empty<ReplayFrame>();
        _rawFilteredIndexes = new List<int>();
        _rawDbcs = new Dictionary<ushort, RawChannelDbc>();
        RawFrameRows = new ObservableCollection<RawFrameRow>();
        RawFrameStats = new ObservableCollection<RawFrameStatRow>();
        RawFrameMissingMessages = new ObservableCollection<string>();
        RawFrameSourceLabel = "";
        RawFrameCountText = "";
        RawFrameHint = "";
        RawFramePageNumber = 1;
        RawFramePageCount = 1;
    }

    private ObservableCollection<RawFrameRow> BuildRawFramePage(
        int pageNumber, IReadOnlyList<ReplayFrame> frames, List<int> filteredIndexes)
    {
        var begin = (pageNumber - 1) * RawFramePageSize;
        var end = Math.Min(filteredIndexes.Count, begin + RawFramePageSize);
        var rows = new ObservableCollection<RawFrameRow>();
        for (var i = begin; i < end; i++)
        {
            var frame = frames[filteredIndexes[i]];
            var dbc = _rawDbcs[frame.Channel];
            rows.Add(BuildRawFrameRow(frame, dbc.Find(frame.Id, frame.IsExtended), dbc.UnknownName));
        }
        return rows;
    }

    private static string BuildRawFrameHint(RawFrameFilter filter, RawFrameWindow window)
    {
        var parts = new List<string>();
        if (filter.InvalidTokens.Count > 0)
        {
            parts.Add($"无效标记：{string.Join(", ", filter.InvalidTokens)}（已忽略）");
        }

        if (filter.NoValidTokens)
            parts.Add("所有标记无效，已显示 0 帧");
        else if (filter.Ids is not null && filter.Pgns is not null)
            parts.Add("ID 与 PGN 为「或」关系");
        else if (filter.Ids is not null)
            parts.Add("ID 过滤不区分标准/扩展");
        else if (filter.Pgns is not null)
            parts.Add("PGN 仅匹配扩展帧");

        if (window.HasInvalidTokens)
            parts.Add("起/止秒无效（已忽略该条件）");
        return string.Join("；", parts);
    }

    private static RawFrameRow BuildRawFrameRow(
        ReplayFrame frame, Message? message, string unknownName)
        => new(
            TimeText: frame.Timestamp.ToString("0.0000##", CultureInfo.InvariantCulture),
            ChannelText: FormatRawFrameChannel(frame.Channel),
            IdText: FormatRawFrameId(frame.Id, frame.IsExtended),
            FormatText: frame.IsExtended ? "EXT" : "STD",
            DirectionText: frame.IsTransmit switch
            {
                true => "Tx",
                false => "Rx",
                null => "未标",
            },
            DlcText: frame.Dlc.ToString(CultureInfo.InvariantCulture),
            // 与在线 Trace 的 Data 列同口径：字节间单空格。
            DataHex: TraceViewModel.FormatHexWithSpaces(frame.Data),
            FlagsText: FormatRawFrameFlags(frame.Flags),
            MessageName: message?.Name ?? unknownName,
            DecodedText: DecodeRawFrame(frame, message),
            DlcMismatch: message is not null && IsRawFrameDlcMismatch(frame, message));

    private static string DecodeRawFrame(ReplayFrame frame, Message? message)
    {
        if (frame.Flags.HasFlag(FrameFlags.ErrFrame)) return "错误帧";
        if (frame.Flags.HasFlag(FrameFlags.Rtr)) return "RTR · 无数据";
        if (message is null) return "";
        // 短数据不能解码：SignalDecoder 越界按 0 补齐，会造出不存在的信号值。
        if (frame.Data.Length < message.Dlc)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"DLC 不足（帧 {frame.Data.Length} < DBC {message.Dlc}）· 未解码");
        }
        // FD 帧比 DBC 经典长度长是合法的：前 DBC.Dlc 字节仍可信。
        return DbcDecodeBackgroundService.FormatDecoded(message, frame.Data.AsSpan());
    }

    /// <summary>
    /// 经典帧必须与 DBC Dlc 等长；FD 帧允许更长（64 字节上限）。RTR / 错误帧
    /// 没有可信 payload，不参与 DLC 核对。
    /// </summary>
    private static bool IsRawFrameDlcMismatch(ReplayFrame frame, Message message)
    {
        if (frame.Flags.HasFlag(FrameFlags.Rtr) || frame.Flags.HasFlag(FrameFlags.ErrFrame))
            return false;
        if (frame.Data.Length < message.Dlc) return true;
        return !frame.Flags.HasFlag(FrameFlags.Fd) && frame.Data.Length != message.Dlc;
    }

    private sealed record RawChannelDbc(DbcDocument? Document, string UnknownName)
    {
        public Message? Find(uint id, bool extended)
            => Document?.MessagesById.GetValueOrDefault(extended ? id | 0x8000_0000u : id);
    }

    private static List<string> BuildRawFrameMissingMessages(
        DbcDocument? dbc, HashSet<(uint Id, bool IsExtended)> seenKeys,
        IReadOnlyList<ReassembledJ1939Message> j1939Records)
    {
        var missing = new List<string>();
        if (dbc is null) return missing;
        // 多帧报文线上只有 TP.CM/TP.DT，目标 PGN 的单帧永远不出现。只看物理帧
        // 会把已通过 TP 重组收到的周期性报文误报为「缺失」。会话存在即证明该报文
        // 在总线上发送过（Complete/Truncated/PacketLoss 都算）；完整性由 J1939
        // 重组表的状态列表达，不在这里重复判定。
        foreach (var record in j1939Records)
        {
            var match = J1939VirtualFrameMerger.FindMessageForReassembled(dbc, record);
            if (match is not null)
                seenKeys.Add((match.Id & 0x7FFF_FFFFu, (match.Id & 0x8000_0000u) != 0));
        }
        foreach (var message in dbc.Messages)
        {
            // 只列有标称周期的报文：事件型报文不进「缺失」清单，避免长期噪音。
            if (message.GenMsgCycleTimeMs is null or 0) continue;
            var rawId = message.Id & 0x7FFF_FFFFu;
            var isExtended = (message.Id & 0x8000_0000u) != 0;
            if (seenKeys.Contains((rawId, isExtended))) continue;
            missing.Add(string.Create(CultureInfo.InvariantCulture,
                $"{message.Name} ({FormatRawFrameId(rawId, isExtended)})"));
        }
        return missing;
    }

    private static string FormatRawFrameId(uint id, bool isExtended)
        => isExtended
            ? "0x" + id.ToString("X8", CultureInfo.InvariantCulture)
            : "0x" + id.ToString("X3", CultureInfo.InvariantCulture);

    private static string FormatRawFrameChannel(ushort channel)
        => "0x" + channel.ToString(
            channel > 0xFF ? "X4" : "X2", CultureInfo.InvariantCulture);

    /// <summary>"全部"/空 → 不过滤；"0x51" 这类显示值 → 通道号。</summary>
    private static ushort? ParseRawFrameChannel(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text == "全部") return null;
        var body = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? text[2..]
            : text;
        return ushort.TryParse(body, NumberStyles.AllowHexSpecifier,
            CultureInfo.InvariantCulture, out var channel)
            ? channel
            : null;
    }

    private static string FormatRawFrameFlags(FrameFlags flags)
    {
        if (flags.HasFlag(FrameFlags.ErrFrame)) return "ERR";
        if (flags.HasFlag(FrameFlags.Rtr)) return "RTR";
        if (flags.HasFlag(FrameFlags.Fd)) return "FD";
        return "";
    }

    private static RawFrameScanData ScanRawFrames(
        IReadOnlyList<ReplayFrame> frames, RawFrameFilter filter,
        RawFrameWindow window, ushort? channel, DbcDocument? dbc,
        IReadOnlyDictionary<ushort, PeakCan.Host.Analysis.Dbc.ChannelDbcBinding>? bindings,
        IReadOnlyList<ReassembledJ1939Message> j1939Records, CancellationToken token)
    {
        var filteredIndexes = new List<int>();
        var distinctIds = new HashSet<(uint Id, bool IsExtended)>();
        var seenByChannel = new Dictionary<ushort, HashSet<(uint Id, bool IsExtended)>>();
        for (var i = 0; i < frames.Count; i++)
        {
            if ((i & 0x3FFF) == 0) token.ThrowIfCancellationRequested();
            var frame = frames[i];
            // 缺失清单与通道选项按整个文件：被过滤掉的帧也要计入。
            if (!seenByChannel.TryGetValue(frame.Channel, out var seen))
                seenByChannel[frame.Channel] = seen = new();
            seen.Add((frame.Id, frame.IsExtended));
            if (!filter.Matches(frame.Id, frame.IsExtended)
                || !window.Matches(frame.Timestamp)
                || (channel.HasValue && frame.Channel != channel.Value))
                continue;
            filteredIndexes.Add(i);
            distinctIds.Add((frame.Id, frame.IsExtended));
        }

        var dbcs = new Dictionary<ushort, RawChannelDbc>();
        var missing = new List<string>();
        foreach (var (handle, seen) in seenByChannel.OrderBy(pair => pair.Key))
        {
            var binding = bindings?.GetValueOrDefault(handle);
            var doc = binding is null ? dbc : binding.Resolve(dbc);
            var unknown = doc is not null ? "未定义" : binding is { Shared: false } ? "未绑定" : "";
            dbcs[handle] = new RawChannelDbc(doc, unknown);
            var prefix = seenByChannel.Count > 1 ? FormatRawFrameChannel(handle) + " · " : "";
            var records = j1939Records.Where(record => record.Channel == handle).ToList();
            missing.AddRange(BuildRawFrameMissingMessages(doc, seen, records).Select(name => prefix + name));
        }
        var stats = BuildRawFrameStats(frames, filteredIndexes, dbcs, token);
        return new RawFrameScanData(
            FilteredIndexes: filteredIndexes,
            DistinctIdCount: distinctIds.Count,
            Channels: dbcs.Keys.Select(FormatRawFrameChannel).ToList(),
            Dbcs: dbcs,
            Stats: stats,
            MissingMessages: missing);
    }

    private static List<RawFrameStatRow> BuildRawFrameStats(
        IReadOnlyList<ReplayFrame> frames, List<int> filteredIndexes,
        IReadOnlyDictionary<ushort, RawChannelDbc> dbcs,
        CancellationToken token)
    {
        var accumulators = new Dictionary<(ushort Channel, uint Id, bool IsExtended), StatAccumulator>();
        for (var i = 0; i < filteredIndexes.Count; i++)
        {
            if ((i & 0x3FFF) == 0) token.ThrowIfCancellationRequested();
            var frame = frames[filteredIndexes[i]];
            var key = (frame.Channel, frame.Id, frame.IsExtended);
            if (!accumulators.TryGetValue(key, out var accumulator))
            {
                accumulator = new StatAccumulator(frame.Channel, frame.Id, frame.IsExtended, frame.Timestamp);
                accumulators[key] = accumulator;
            }

            accumulator.AddTimestamp(frame.Timestamp);
            var message = dbcs[frame.Channel].Find(frame.Id, frame.IsExtended);
            if (message is not null && IsRawFrameDlcMismatch(frame, message))
                accumulator.HasDlcMismatch = true;
        }

        // 周期统计按时间戳升序算相邻差（多通道 BLF 的文件顺序可能乱序）。
        var sorted = new List<int>(filteredIndexes);
        sorted.Sort((left, right) =>
            frames[left].Timestamp.CompareTo(frames[right].Timestamp));
        var lastTimestamp = new Dictionary<(ushort Channel, uint Id, bool IsExtended), double>();
        for (var i = 0; i < sorted.Count; i++)
        {
            if ((i & 0x3FFF) == 0) token.ThrowIfCancellationRequested();
            var frame = frames[sorted[i]];
            var key = (frame.Channel, frame.Id, frame.IsExtended);
            if (lastTimestamp.TryGetValue(key, out var previous))
                accumulators[key].AddInterval(frame.Timestamp - previous);
            lastTimestamp[key] = frame.Timestamp;
        }

        var rows = new List<RawFrameStatRow>(accumulators.Count);
        foreach (var accumulator in accumulators.Values
                     .OrderBy(a => a.Id).ThenBy(a => a.IsExtended).ThenBy(a => a.Channel))
        {
            var dbc = dbcs[accumulator.Channel];
            var message = dbc.Find(accumulator.Id, accumulator.IsExtended);
            var nominal = message?.GenMsgCycleTimeMs;
            if (nominal == 0) nominal = null;

            var percent = filteredIndexes.Count <= 0
                ? 0.0
                : accumulator.Count * 100.0 / filteredIndexes.Count;
            var hasIntervals = accumulator.IntervalCount > 0;
            var minMs = accumulator.MinIntervalSeconds * 1000.0;
            var avgMs = accumulator.AverageIntervalSeconds * 1000.0;
            var maxMs = accumulator.MaxIntervalSeconds * 1000.0;
            var periodText = hasIntervals
                ? string.Create(CultureInfo.InvariantCulture,
                    $"{minMs:F1} / {avgMs:F1} / {maxMs:F1}")
                : "—";

            var nominalText = nominal.HasValue && nominal.Value > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{nominal.Value} ms")
                : "—";
            string deviationText;
            if (nominal.HasValue && nominal.Value > 0 && hasIntervals)
            {
                var deviation = avgMs - nominal.Value;
                deviationText = string.Create(CultureInfo.InvariantCulture,
                    $"{(deviation >= 0 ? "+" : "")}{deviation:F1} ms");
            }
            else
            {
                deviationText = "—";
            }

            var suspectedMissing = nominal.HasValue && nominal.Value > 0 && hasIntervals
                                   && maxMs > RawFrameMissingThresholdFactor * nominal.Value;
            rows.Add(new RawFrameStatRow(
                RawId: accumulator.Id,
                IsExtended: accumulator.IsExtended,
                ChannelText: FormatRawFrameChannel(accumulator.Channel),
                IdText: FormatRawFrameId(accumulator.Id, accumulator.IsExtended),
                FormatText: accumulator.IsExtended ? "EXT" : "STD",
                FrameCount: accumulator.Count,
                PercentText: string.Create(CultureInfo.InvariantCulture, $"{percent:F1}%"),
                SpanText: string.Create(CultureInfo.InvariantCulture,
                    $"{accumulator.FirstTimestamp:F4} – {accumulator.LastTimestamp:F4}"),
                PeriodText: periodText,
                MessageName: message?.Name ?? dbc.UnknownName,
                NominalText: nominalText,
                DeviationText: deviationText,
                SuspectedMissing: suspectedMissing,
                DlcMismatch: accumulator.HasDlcMismatch));
        }

        return rows;
    }

    private sealed record RawFrameScanData(
        List<int> FilteredIndexes,
        int DistinctIdCount,
        List<string> Channels,
        IReadOnlyDictionary<ushort, RawChannelDbc> Dbcs,
        List<RawFrameStatRow> Stats,
        List<string> MissingMessages);

    private sealed class StatAccumulator
    {
        public StatAccumulator(ushort channel, uint id, bool isExtended, double firstTimestamp)
        {
            Channel = channel;
            Id = id;
            IsExtended = isExtended;
            FirstTimestamp = firstTimestamp;
            LastTimestamp = firstTimestamp;
        }

        public ushort Channel { get; }
        public uint Id { get; }
        public bool IsExtended { get; }
        public int Count { get; private set; }
        public double FirstTimestamp { get; private set; }
        public double LastTimestamp { get; private set; }
        public bool HasDlcMismatch { get; set; }

        public int IntervalCount { get; private set; }
        public double MinIntervalSeconds { get; private set; } = double.PositiveInfinity;
        public double MaxIntervalSeconds { get; private set; }
        public double SumIntervalSeconds { get; private set; }

        public double AverageIntervalSeconds
            => IntervalCount > 0 ? SumIntervalSeconds / IntervalCount : double.NaN;

        public void AddTimestamp(double timestamp)
        {
            Count++;
            if (timestamp < FirstTimestamp) FirstTimestamp = timestamp;
            if (timestamp > LastTimestamp) LastTimestamp = timestamp;
        }

        public void AddInterval(double intervalSeconds)
        {
            if (intervalSeconds < 0) return;
            IntervalCount++;
            SumIntervalSeconds += intervalSeconds;
            if (intervalSeconds < MinIntervalSeconds) MinIntervalSeconds = intervalSeconds;
            if (intervalSeconds > MaxIntervalSeconds) MaxIntervalSeconds = intervalSeconds;
        }
    }
}

/// <summary>原始帧表的一行。所有文本在 VM 侧预格式化，DataGrid 不需要 converter。</summary>
public sealed record RawFrameRow(
    string TimeText,
    string ChannelText,
    string IdText,
    string FormatText,
    string DirectionText,
    string DlcText,
    string DataHex,
    string FlagsText,
    string MessageName,
    string DecodedText,
    bool DlcMismatch);

/// <summary>同一通道内按裸 ID 和标准/扩展格式统计。占比以全部筛选结果为分母。</summary>
public sealed record RawFrameStatRow(
    uint RawId,
    bool IsExtended,
    string ChannelText,
    string IdText,
    string FormatText,
    int FrameCount,
    string PercentText,
    string SpanText,
    string PeriodText,
    string MessageName,
    string NominalText,
    string DeviationText,
    bool SuspectedMissing,
    bool DlcMismatch);

/// <summary>
/// 单框过滤：ID token 与 PGN token 是候选列表，取「或」。无效 token 只提示，
/// 不参与组合——避免 CanIdListParser 的空集语义把有效 ID 一起清空。
/// </summary>
internal sealed class RawFrameFilter
{
    public static readonly RawFrameFilter Empty = new(
        Ids: null, Pgns: null, InvalidTokens: Array.Empty<string>(), HadTokens: false);

    internal RawFrameFilter(
        IReadOnlySet<uint>? Ids, IReadOnlySet<uint>? Pgns,
        IReadOnlyList<string> InvalidTokens, bool HadTokens)
    {
        this.Ids = Ids;
        this.Pgns = Pgns;
        this.InvalidTokens = InvalidTokens;
        this.HadTokens = HadTokens;
    }

    public IReadOnlySet<uint>? Ids { get; }
    public IReadOnlySet<uint>? Pgns { get; }
    public IReadOnlyList<string> InvalidTokens { get; }
    public bool HadTokens { get; }

    /// <summary>有 token 但一个都不合法 → 没有候选，结果必须为空。</summary>
    public bool NoValidTokens => HadTokens && Ids is null && Pgns is null;

    public bool Matches(uint rawId, bool isExtended)
    {
        if (NoValidTokens) return false;
        if (Ids is null && Pgns is null) return true;
        if (Ids is not null && Ids.Contains(rawId)) return true;
        return Pgns is not null && isExtended && Pgns.Contains(new J1939Id(rawId).Pgn);
    }
}

internal static class RawFrameFilterParser
{
    private static readonly char[] Separators = { ',', ' ', '\t', '\n', '\r' };

    public static RawFrameFilter Parse(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return RawFrameFilter.Empty;

        var ids = new HashSet<uint>();
        var pgns = new HashSet<uint>();
        var invalid = new List<string>();
        var hadTokens = false;
        foreach (var raw in input.Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            var token = raw.Trim();
            if (token.Length == 0) continue;
            hadTokens = true;

            if (token.StartsWith("pgn:", StringComparison.OrdinalIgnoreCase))
            {
                var body = token[4..];
                if (body.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                    body = body[2..];
                if (body.Length > 0
                    && uint.TryParse(body, NumberStyles.AllowHexSpecifier,
                        CultureInfo.InvariantCulture, out var pgn)
                    && pgn <= 0x3FFFF)
                {
                    pgns.Add(pgn);
                }
                else
                {
                    invalid.Add(token);
                }
                continue;
            }

            var isHex = token.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            var digits = isHex ? token[2..] : token;
            var style = isHex ? NumberStyles.AllowHexSpecifier : NumberStyles.Integer;
            if (digits.Length > 0
                && uint.TryParse(digits, style, CultureInfo.InvariantCulture, out var id))
            {
                ids.Add(id);
            }
            else
            {
                invalid.Add(token);
            }
        }

        return new RawFrameFilter(
            Ids: ids.Count > 0 ? ids : null,
            Pgns: pgns.Count > 0 ? pgns : null,
            InvalidTokens: invalid,
            HadTokens: hadTokens);
    }
}

/// <summary>起止秒时间窗；超出范围的帧被滤掉（与 token 过滤是「与」关系）。</summary>
internal readonly record struct RawFrameWindow(
    double? StartSeconds, double? EndSeconds, bool HasInvalidTokens)
{
    public bool Matches(double timestamp)
        => (StartSeconds is null || timestamp >= StartSeconds)
           && (EndSeconds is null || timestamp <= EndSeconds);
}

internal static class RawFrameWindowParser
{
    public static RawFrameWindow Parse(string? startText, string? endText)
    {
        var hasInvalid = false;
        double? start = null;
        double? end = null;
        if (!string.IsNullOrWhiteSpace(startText))
        {
            if (double.TryParse(startText, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var value))
                start = value;
            else
                hasInvalid = true;
        }

        if (!string.IsNullOrWhiteSpace(endText))
        {
            if (double.TryParse(endText, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var value))
                end = value;
            else
                hasInvalid = true;
        }

        return new RawFrameWindow(start, end, hasInvalid);
    }
}
