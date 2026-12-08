using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.App.Converters;
using PeakCan.Host.App.Services.ChatTools;
using PeakCan.Host.App.Services.Nm;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.Core.Analysis;
using PeakCan.Host.Core.Analysis.Nm;

namespace PeakCan.Host.App.ViewModels;

public sealed record NmCapabilityChipVm(string Name, bool Available, string Tooltip);

/// <summary>
/// 企标选择器的一项（spec §10.1）。
/// <para>
/// <see cref="Path"/> 为 null 表示「未选择企标」——它必须是列表里可选项，
/// 否则用户选中一个 profile 后没法退回「只做观测」的状态。
/// </para>
/// </summary>
public sealed record NmProfileChoiceVm(
    string Display,
    string? Path,
    string? StandardId,
    string? Version,
    string? LevelText)
{
    /// <summary>「未选择企标」的哨兵项。</summary>
    public static NmProfileChoiceVm None { get; } =
        new("未选择企标（仅观测）", null, null, null, null);

    /// <summary>是否为「未选择」项。</summary>
    public bool IsNone => Path is null;
}

/// <summary>
/// 通道选择器的一项。多通道 trace 必须由用户显式选中一个通道，
/// NM 分析一次只针对一个 source/channel（规范 §8.1：跨通道不混算）。
/// </summary>
public sealed record NmChannelChoiceVm(ushort Channel, string Display);

/// <summary>
/// 时间条上一个活动段的视图模型（spec §7.5.2.1）。
/// <para>
/// <see cref="Evidence"/> / <see cref="IsWindowTruncated"/> / <see cref="StateBoundaryKnown"/>
/// 三个字段必须从 <see cref="Core.Analysis.Nm.NmSegment"/> 逐字段复制过来：
/// 只改 hover 签名而不带数据，hover 拿到的永远是默认值，「实测/推断」落不了地。
/// </para>
/// </summary>
public sealed record NmTimelineSegmentVm(
    double Left,
    double Width,
    string Kind,
    double Start,
    double End,
    string Tooltip = "",
    string Evidence = "inferred",
    bool IsWindowTruncated = false,
    bool StateBoundaryKnown = false,
    // 原因段的观测时长文案（≥ / 观测区间 / 仅 1 帧）；其它段留空走默认。
    string DurationText = "");

/// <summary>
/// 时间条事件标记：设计坐标 X + 形状/颜色 kind；像素换算在 XAML 层完成。
/// <c>TypeLabel</c>/<c>Detail</c> 供 hover 信息卡使用（与活动段共用同一张卡），
/// <c>Tooltip</c> 保留为完整文本（原生 ToolTip 已移除）。
/// </summary>
public sealed record NmTimelineMarkerVm(double X, string Kind, double T, string Tooltip,
    string TypeLabel = "", string Detail = "");

public sealed record NmTimelineRowVm(
    string Label,
    IReadOnlyList<NmTimelineSegmentVm> Segments,
    IReadOnlyList<NmTimelineMarkerVm> Markers)
{
    public NmTimelineRowVm(string label, IReadOnlyList<NmTimelineSegmentVm> segments)
        : this(label, segments, Array.Empty<NmTimelineMarkerVm>())
    {
    }

    /// <summary>无标记时折叠轨道，避免每行白白多出 12px。</summary>
    public bool HasMarkers => Markers.Count > 0;
}

public sealed record NmEventRowVm(double T, string TimeText, string Type, string Subject,
    string Detail, string EvidenceKind, int EpisodeIndex, string? CanIdHex = null)
{
    /// <summary>
    /// 「对象」列的实际显示文本。
    /// <para>
    /// <b>修的是列语义混乱</b>：原实现用 <c>Node ?? CanIdHex</c>，于是
    /// <c>burst_observed</c> 行显示发送节点（<c>ECU_A</c>），<c>byte_change</c> 行
    /// 显示报文 ID（<c>0x18FFFA27</c>）——同一列里两种东西，用户无法横向比较。
    /// </para>
    /// <para>
    /// 现在：有报文定义就用「名字 (ID)」；没有报文 ID 的事件（全网静默等）
    /// 退回节点名或空串。原始 <see cref="Subject"/> 保留不动，导出仍按它匹配；
    /// 筛选同时匹配两者（<see cref="NmEventFilters.Filter"/>）。
    /// </para>
    /// </summary>
    public string SubjectLabel { get; init; } = "";

    /// <summary>事件表展示用的中文类型名；筛选仍按原始 snake_case 契约。</summary>
    public string TypeLabel => NmTimelineText.EventType(Type);

    /// <summary>事件表展示用的中文证据级别；数据契约仍保留 measured/inferred。</summary>
    public string EvidenceLabel => NmTimelineText.EvidenceKind(EvidenceKind);

    /// <summary>
    /// 证据级别单字图标（详情列前缀，替代独立「证据」列）；
    /// 完整中文级别仍通过 ToolTip 提供，筛选契约仍按 EvidenceKind。
    /// </summary>
    public string EvidenceGlyph => EvidenceKind switch
    {
        "measured" => "测",
        "inferred" => "推",
        "boundary" => "边",
        _ => "?",
    };
}

/// <summary>
/// 规则表的一组（UI 用）：包装 <see cref="NmCalibrationGroup"/> 并携带展开状态。
/// <para>
/// 展开状态必须可观察且属于 VM 层——放 Core 会让「用户点没点开」这种纯 UI
/// 状态污染分析模型。
/// </para>
/// </summary>
public sealed partial class NmCalibrationGroupVm : ObservableObject
{
    public NmCalibrationGroupVm(NmCalibrationGroup group)
    {
        Rows = group.Rows;
        Title = group.Title;
        Summary = group.Summary;
        HasViolation = group.HasViolation;
        HasUnmodeled = group.HasUnmodeled;
        IsCollapsed = group.IsCollapsed;
        // 可折叠的组默认收起（只显示一行摘要），不可折叠的组直接显示全部行。
        // 收起是为了省空间，不是藏信息：标题行已带结论摘要与状态配色。
        _isExpanded = !group.IsCollapsed;
    }

    public IReadOnlyList<NmCalibrationRow> Rows { get; }
    public string Title { get; }
    public string Summary { get; }
    /// <summary>组内含违规：折叠行标题据此变色，用户不必展开就知道有问题。</summary>
    public bool HasViolation { get; }
    /// <summary>组内含「未建模」：折叠头要用琥珀色，与单行状态一致。</summary>
    public bool HasUnmodeled { get; }
    /// <summary>是否折叠成一行（结构相同、结论一致、且是低信息量结论）。</summary>
    public bool IsCollapsed { get; }

    /// <summary>折叠组的逐条行是否展开。</summary>
    [ObservableProperty] private bool _isExpanded;

    /// <summary>展开按钮文案随状态切换。</summary>
    public string ToggleText => IsExpanded ? "收起" : "展开";

    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(ToggleText));

    /// <summary>折叠行标题文案：「13 条 预留位（§5.4.3）」这种一眼可读的形式。</summary>
    public string CollapsedHeader => string.Create(
        CultureInfo.InvariantCulture, $"{Rows.Count} 条 {Title}");

    /// <summary>折叠行右侧的结论摘要（如「全部未触发」）。</summary>
    public string CollapsedSummary => Summary;
}

/// <summary>
/// 时间条/事件表的中文文案。引擎契约仍是 snake_case，只在展示层翻译，
/// 不把 UI 文案写进分析引擎。
/// </summary>
public static class NmTimelineText
{
    public static string SegmentKind(string kind) => kind switch
    {
        NmTimelineKinds.Wakeup => "唤醒",
        NmTimelineKinds.Active => "发送中",
        // spec §7.5.4：有 NMSts 时按状态切段，不再是 wakeup/active。
        NmTimelineKinds.Repeat => "重复报文",
        // 「常规操作发送段」而非「常规操作状态」：NMSts=1 只代表观测到的发送段，
        // RSS 期间无帧、状态位无从读取（spec §7.5.1.3）。
        NmTimelineKinds.Normal => "常规操作发送段",
        NmTimelineKinds.Immediate => "快速发送",
        NmTimelineKinds.Unknown => "状态未知",
        NmTimelineKinds.Released => "已释放",
        NmTimelineKinds.Silent or NmTimelineKinds.Silence => "静默",
        // 整网静默相位（全部 inferred）：标签不写“推断”，证据行负责标注。
        NmTimelineKinds.SilenceReleaseWait => "释放等待",
        NmTimelineKinds.SilencePrepareSleep => "准备休眠",
        NmTimelineKinds.SilenceBusSleep => "总线睡眠",
        NmTimelineKinds.SilencePhaseUnknown => "无法判定",
        NmTimelineKinds.Episode => "活跃区间",
        NmTimelineKinds.Burst => "突发",
        NmTimelineKinds.Gap => "超时空档",
        NmTimelineKinds.BusGap => "总线无帧",
        NmTimelineKinds.Byte => "字节变化",
        NmTimelineKinds.Bit => "位变化",
        NmTimelineKinds.Signal => "信号变化",
        NmTimelineKinds.Reason => "原因",
        NmTimelineKinds.Boundary => "记录边界",
        _ when kind.StartsWith(NmTimelineKinds.ReasonUncertainPrefix, StringComparison.Ordinal)
            => "未观测区间",
        _ when kind.StartsWith(NmTimelineKinds.ReasonValuePrefix, StringComparison.Ordinal)
            => "原因",
        _ => kind,
    };

    public static string EventType(string type) => type switch
    {
        "burst_observed" => "突发",
        "missed_frame" => "漏帧",
        "sender_silent" => "发送静默",
        "byte_change" => "字节变化",
        "bit_change" => "位变化",
        "signal_change" => "信号变化",
        "reason_change" => "原因变化",
        "all_nm_silent" => "全网 NM 静默",
        "bus_wide_silence" => "总线无帧",
        _ => type,
    };

    public static string EvidenceKind(string kind) => kind switch
    {
        "measured" => "实测",
        "inferred" => "推断",
        "boundary" => "边界",
        _ => kind,
    };

    /// <summary>
    /// 活动段的证据等级文案（spec §7.5.2.1）。与事件表的 <see cref="EvidenceKind"/>
    /// 不同：这里要说明**凭什么**，事件表只说等级。
    /// <para>
    /// <b>推断的依据随 kind 不同</b>：只有 <c>repeat</c> 是 T_REPEAT_MESSAGE 兜底窗，
    /// <c>silent</c>/<c>released</c> 是超时推断，<c>wakeup</c>/<c>active</c> 是时间推断，
    /// <c>unknown</c> 是逐帧 DLC 不可读。统一写「推断（T_REPEAT_MESSAGE）」会让
    /// 悬停在 silent 段时声称一个与它无关的依据。
    /// </para>
    /// <para>
    /// 空输入返回空串——事件标记复用同一张卡时不传证据，不得凭空显示「推断」。
    /// </para>
    /// </summary>
    public static string SegmentEvidence(string evidence, string kind = "") => evidence switch
    {
        "" => "",
        // 原因段来自逐帧原始值解码，与 NMSts 无关：不能显示「实测（NMSts）」。
        // 原因段按取值着色后 kind 是 reason:N / reason_uncertain:N，必须按前缀识别。
        "measured" => NmTimelineKinds.IsReasonKind(kind) ? "实测（原始值）" : "实测（NMSts）",
        "inferred" => kind switch
        {
            NmTimelineKinds.Repeat => "推断（T_REPEAT_MESSAGE）",
            // wakeup 的依据分两种情形（企标选窗 / M1 快发锚定），单个字符串表达不了，
            // 用不误导的合并措辞：两者都来自「观察窗与帧间隔」。
            NmTimelineKinds.Wakeup => "推断（观察窗 / 帧间隔）",
            NmTimelineKinds.Active => "推断（按帧间隔）",
            // released 的依据是「其它 NM 报文仍在发」，不是超时；silent 才是超时。
            NmTimelineKinds.Released => "推断（其它 NM 报文仍在发送）",
            NmTimelineKinds.Silent or NmTimelineKinds.Silence => "推断（超时未达静默阈值）",
            // 静默三分：判据分别是「发送者仍醒着」/「发送者停发且总线静止」/「等待后仍静止」。
            NmTimelineKinds.SilenceReleaseWait => "推断（发送者仍在发应用报文）",
            NmTimelineKinds.SilencePrepareSleep => "推断（超时后总线静止 / 仅清缓存尾巴）",
            NmTimelineKinds.SilenceBusSleep => "推断（超时+等待后总线仍静止）",
            NmTimelineKinds.SilencePhaseUnknown => "推断（窗口不足 / 总线未静止 / 发送者未归属）",
            NmTimelineKinds.Unknown => "推断（该区间 DLC 不足，读不出状态位）",
            _ => "推断",
        },
        "boundary" => "边界截断",
        // 未观测区间不是“实测值”，证据词必须自证其不可确认。
        "unobserved" => "未观测（区间内无法确认）",
        _ => evidence,
    };

    /// <summary>profile 来源标识（引擎契约）；未知值原样显示，不猜测。</summary>
    public static string Provenance(string resolvedFrom) => resolvedFrom switch
    {
        "dbc" => "DBC",
        "none" => "无",
        _ => resolvedFrom,
    };
}

/// <summary>
/// 事件表筛选（spec §9.1「筛选」）：类型分类 + 对象/详情关键字。
/// 纯函数，便于单测；面板只负责把结果放进集合。
/// </summary>
public static class NmEventFilters
{
    public const string All = "全部";

    /// <summary>下拉顺序与 spec §9.1 的类型口径一致。</summary>
    public static readonly IReadOnlyList<string> Categories =
        new[] { All, "周期", "空档", "突发", "字节", "信号", "漏帧" };

    /// <summary>按类型分类过滤单条事件类型字符串。</summary>
    public static bool MatchesCategory(string type, string? category)
    {
        if (string.IsNullOrEmpty(category) || string.Equals(category, All, StringComparison.Ordinal))
            return true;

        return category switch
        {
            // event type 契约是 snake_case（NmAnalyzer/NmContentAnalyzer）。
            // M1 引擎把周期偏差输出为 finding 而不是 event；「周期」当前能命中的
            // 实际事件是漏帧（间隔异常），未来的 cycle_* 事件也归入此分类。
            "周期" => type.Contains("cycle", StringComparison.OrdinalIgnoreCase)
                      || type.Contains("timing", StringComparison.OrdinalIgnoreCase)
                      || type == "missed_frame",
            "空档" => type is "all_nm_silent" or "sender_silent" or "bus_wide_silence",
            "突发" => type == "burst_observed",
            "字节" => type is "byte_change" or "bit_change",
            // 被字典覆盖的信号不再产 signal_change（由原因分析替代），
            // 「信号」分类必须同时认 reason_change，否则该变化从列表里消失。
            "信号" => type is "signal_change" or "reason_change",
            "漏帧" => type == "missed_frame",
            _ => true,
        };
    }

    /// <summary>
    /// 过滤事件行：类型分类 + 对象/详情关键字（大小写不敏感）。
    /// <para>
    /// 必须同时匹配 <see cref="NmEventRowVm.SubjectLabel"/>：那是「对象」列**实际显示**的
    /// 文本（「名字 (ID)」）。只匹配 <see cref="NmEventRowVm.Subject"/> 会让用户
    /// 「看得见却搜不到」——输入界面上出现的报文名反而筛不出该行。
    /// </para>
    /// </summary>
    public static IReadOnlyList<NmEventRowVm> Filter(
        IEnumerable<NmEventRowVm> rows, string? category, string? keyword)
    {
        var term = keyword?.Trim();
        return rows
            .Where(r => MatchesCategory(r.Type, category))
            .Where(r => string.IsNullOrEmpty(term)
                || r.SubjectLabel.Contains(term, StringComparison.OrdinalIgnoreCase)
                || r.Subject.Contains(term, StringComparison.OrdinalIgnoreCase)
                || r.Detail.Contains(term, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }
}

public sealed partial class TraceViewerViewModel : INmPanelNavigator
{
    /// <summary>时间条设计宽度：活动条 Canvas 与准星反算共用这一常量。</summary>
    public const double NmTimelineWidth = 1000.0;
    /// <summary>spec §9.4：分析超过该时长按超时结束，保留 partial 结果。</summary>
    internal static readonly TimeSpan NmAnalysisTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 「网络管理」Tab 头文案：有 warn 级 finding 时带数量（如 “网络管理 (2)”），
    /// 否则保持纯名字。用户不必点进 Tab 才知道那里有问题。
    /// </summary>
    [ObservableProperty] private string _nmTabHeader = "网络管理";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SummarizeNmInAiCommand))]
    private bool _nmHasReport;
    [ObservableProperty] private bool _nmIsAnalyzing;
    [ObservableProperty] private bool _nmCanCancel;
    [ObservableProperty] private bool _nmIsPartial;
    /// <summary>partial 徽标文案：区分用户取消与分析超时（spec §9.4）。</summary>
    [ObservableProperty] private string _nmPartialText = "";
    [ObservableProperty] private bool _nmHasConflicts;
    /// <summary>语义能力横幅：只有存在不可用项时才显示（补全后不再谎称“不做判定”）。</summary>
    [ObservableProperty] private string _nmSemanticsBanner = "";
    [ObservableProperty] private bool _nmHasSemanticsBanner;
    [ObservableProperty] private string _nmStatus = "";
    [ObservableProperty] private string _nmProfileSummary = "";
    /// <summary>
    /// 识别依据单独成行：360px 面板下和来源/报文数/周期/超时挤在一行会糊成一片。
    /// </summary>
    [ObservableProperty] private string _nmProfileReasonText = "";
    /// <summary>窗口内观测/未出现的 NM 报文明细：解释为什么时间条只有部分报文行。</summary>
    [ObservableProperty] private string _nmObservedSummary = "";
    // 时间轴三档刻度：设计坐标把窗口起止映射到 0/1000，中点正好 50%，
    // 因此左/中/右对齐的三个标签与轨道位置一致，无需像素换算。
    [ObservableProperty] private string _nmTimeAxisStart = "";
    [ObservableProperty] private string _nmTimeAxisMid = "";
    [ObservableProperty] private string _nmTimeAxisEnd = "";
    /// <summary>补全按钮文案；分析前也有可读标签，避免空按钮被压成一条缝。</summary>
    [ObservableProperty] private string _nmMissingText = "补全";
    [ObservableProperty] private string _nmSelectedEventTypeFilter = NmEventFilters.All;
    [ObservableProperty] private string _nmEventKeyword = "";
    /// <summary>筛选后的可见行数/总行数：避免状态栏的“共 N 条”被误读为表格行数。</summary>
    [ObservableProperty] private string _nmEventFilterSummary = "";

    // 时间条 hover（spec §9.1 交互强化）：准星时间读数 + 活动段信息卡。
    // 这两个状态由 View 的鼠标事件驱动，VM 只负责把像素/区间换算成展示文案。
    [ObservableProperty] private bool _nmHoverActive;
    [ObservableProperty] private string _nmHoverTimeText = "";
    [ObservableProperty] private string _nmHoverKind = "";
    [ObservableProperty] private string _nmHoverTitle = "";
    [ObservableProperty] private string _nmHoverRange = "";
    [ObservableProperty] private string _nmHoverHint = "";
    /// <summary>证据等级文案（spec §7.5.2.1）；空串 = 该段没有证据信息可显示。</summary>
    [ObservableProperty] private string _nmHoverEvidence = "";
    // 最近一次报告的窗口边界：准星像素 → 秒需要它；报告清空时同步清零。
    private double _nmWindowStart;
    private double _nmWindowEnd;

    /// <summary>事件表当前选中行；「在 AI 中解读」按钮的 CanExecute 依赖它。</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InterpretNmEventInAiCommand))]
    private NmEventRowVm? _nmSelectedEvent;

    // —— 企标选择器（spec §10.1）——
    /// <summary>可用 profile 候选；「未选择企标」也在列表里（第一项）。</summary>
    public ObservableCollection<NmProfileChoiceVm> NmProfileChoices { get; } = new();
    /// <summary>当前选中的 profile；null = 未选择企标（只做观测，不做企标判定）。</summary>
    [ObservableProperty] private NmProfileChoiceVm? _nmSelectedProfile;
    /// <summary>未选择时的提示文案（spec §10.1）。</summary>
    [ObservableProperty] private string _nmProfileSelectorHint = "未选择企标：仅做观测，不做企标判定";
    /// <summary>候选列表来源说明（哪一层命中、共几份）。</summary>
    [ObservableProperty] private string _nmProfileCandidatesSummary = "";

    // —— 通道选择器（规范 §8.1：多通道不混算）——
    /// <summary>trace 中实际存在的通道（升序）；只有多通道时才需要用户选择。</summary>
    public ObservableCollection<NmChannelChoiceVm> NmChannelChoices { get; } = new();
    /// <summary>用户选中的通道；null = 未选。单通道时保持 null，沿用既有「不指定」路径。</summary>
    [ObservableProperty] private NmChannelChoiceVm? _nmSelectedChannelChoice;
    /// <summary>通道选择器是否显示：只有多通道 trace 才需要用户决策。</summary>
    [ObservableProperty] private bool _nmHasMultipleChannels;
    /// <summary>多通道未选时的引导文案；选中后清空。</summary>
    [ObservableProperty] private string _nmChannelHint = "";
    /// <summary>重建选项列表时抑制选中回调，避免每次刷新都触发一次重分析。</summary>
    private bool _nmApplyingChannelChoices;
    /// <summary>通道选项当前对应的 master source：换源后旧通道号不得沿用。</summary>
    private string? _nmChannelsSourceId;
    /// <summary>通道状态是否已初始化（面板打开/分析/导出任一路径触碰过）。</summary>
    private bool _nmChannelChoicesInitialized;
    /// <summary>
    /// 因「多通道未选通道」被拦下的窗口意图。用户选定通道后按同一窗口重算，
    /// 不能静默换成全 trace（否则「分析当前窗口」变成「分析全部」）。
    /// </summary>
    private (double Start, double End)? _nmPendingWindow;

    // —— 标定面板（spec §10.2）——
    public ObservableCollection<NmCalibrationRow> NmCalibrationRows { get; } = new();
    /// <summary>
    /// 规则表的展示单位：同质规则（13 条预留位检查等）折叠成一组。
    /// <see cref="NmCalibrationRows"/> 保留平铺全部行，供导出与统计使用。
    /// </summary>
    public ObservableCollection<NmCalibrationGroupVm> NmCalibrationGroups { get; } = new();
    public ObservableCollection<NmCalibrationComparison> NmCalibrationComparisons { get; } = new();
    public ObservableCollection<NmDataQualityCheck> NmDataQualityChecks { get; } = new();
    public ObservableCollection<NmUnmodeledClauseRow> NmUnmodeledClauses { get; } = new();
    /// <summary>标定面板是否有内容；无企标且无体检结果时整块隐藏。</summary>
    [ObservableProperty] private bool _nmHasCalibration;
    /// <summary>
    /// 规则表的一句话汇总（如「21 条 · 1 触发 · 2 未建模 · 18 未触发」）。
    /// 21 行平铺时用户得自己数哪几条挂了，汇总让「有没有问题」一眼可见。
    /// </summary>
    [ObservableProperty] private string _nmCalibrationSummary = "";

    /// <summary>
    /// 能力 chip 的一行汇总（如「能力 8/10 可用」）。
    /// 10 个 chip 平铺在 280px 面板下换行成 3-4 行、吃掉 60-80px，
    /// 而其中大多数是「可用」——同一件事占最贵的纵向空间。
    /// 默认只显示这一行，逐个能力收进折叠区。
    /// </summary>
    [ObservableProperty] private string _nmCapabilitySummary = "";

    public ObservableCollection<NmCapabilityChipVm> NmCapabilityChips { get; } = new();
    public ObservableCollection<NmTimelineRowVm> NmTimelineRows { get; } = new();
    public ObservableCollection<NmEventRowVm> NmEventRows { get; } = new();
    public ObservableCollection<string> NmEventTypeFilters { get; } = new(NmEventFilters.Categories);
    public ObservableCollection<string> NmConflictLines { get; } = new();

    // 全部事件（上限内），筛选后只把匹配项放进 NmEventRows 供 DataGrid 绑定。
    private readonly List<NmEventRowVm> _allNmEventRows = new();
    // 自动打开补全对话框的去重键（dbc_hash）：同一份 DBC 不重复弹。
    private readonly HashSet<string> _nmAutoWizardShown = new(StringComparer.OrdinalIgnoreCase);

    private Views.TraceViewerViewNmPanel? _nmPanelContent;
    private CancellationTokenSource? _nmCts;
    /// <summary>本次分析的取消是用户发起还是超时：null 状态文案要据此区分。</summary>
    /// <summary>默认按“用户取消”处理：直接 Apply 外部 partial 报告时无法得知真实原因。</summary>
    private bool _nmCancelledByUser = true;

    /// <summary>原因字典状态提示：未加载 / 已配置但产不出时间线；有结果时为空。</summary>
    [ObservableProperty] private string _nmReasonHint = "";
    /// <summary>最近一次点击定位的可见反馈：回放已废除，点击移动的是绿色锚点。</summary>
    [ObservableProperty] private string _nmSeekStatus = "";
    // 面板最近一次成功分析得到的快照：导出优先导出用户正在看的那一份报告。
    private NmToolSnapshot? _lastNmSnapshot;
    public Views.TraceViewerViewNmPanel? NmPanelContent
    {
        get
        {
            if (_nmPanelContent is null)
            {
                _nmPanelContent = new Views.TraceViewerViewNmPanel { DataContext = this };
                _ = RunNmAnalysisAsync(null);
            }
            return _nmPanelContent;
        }
    }

    public static IReadOnlyList<NmTimelineRowVm> BuildTimelineRows(NmReport report)
    {
        var rows = new List<NmTimelineRowVm>(report.Messages.Count + 1);

        foreach (var m in report.Messages)
        {
            var segments = m.Activity.Select(s =>
            {
                var left = ToX(s.Start, report.Window);
                var right = ToX(s.End, report.Window);
                var tooltip = string.Create(CultureInfo.InvariantCulture,
                    $"{NmTimelineText.SegmentKind(s.Kind)}  {s.Start:F3}s – {s.End:F3}s");
                return new NmTimelineSegmentVm(
                    left, Math.Max(right - left, 1), s.Kind, s.Start, s.End, tooltip,
                    s.Evidence, s.IsWindowTruncated, s.StateBoundaryKnown);
            }).ToList();

            // spec §9.1：时间条要标记观察突发、超时空档与原始字节/位变化。
            // 事件本身仍留在事件表里；标记独立成轨道（形状+颜色），不再塞进活动条。
            var markers = new List<NmTimelineMarkerVm>();
            foreach (var e in report.Events)
            {
                if (MarkerKind(e.Type) is not { } kind) continue;
                if (!string.Equals(e.CanIdHex, m.CanIdHex, StringComparison.Ordinal)) continue;
                if (e.IsExtended != m.IsExtended) continue;

                markers.Add(new NmTimelineMarkerVm(
                    ToX(e.T, report.Window), kind, e.T,
                    string.Create(CultureInfo.InvariantCulture,
                        $"{NmTimelineText.EventType(e.Type)}  {e.T:F3}s  {e.Detail}"),
                    NmTimelineText.EventType(e.Type), e.Detail));
            }

            // 原因变化不在 report.Events 中；消息行必须自己把 transition 画成标记，
            // 否则 MarkerKind/ReasonShape 注册了却永远不可达（spec §8 的用意落空）。
            foreach (var timeline in report.ReasonTimelines)
            {
                foreach (var tr in timeline.Transitions)
                {
                    if (!string.Equals(tr.CanIdHex, m.CanIdHex, StringComparison.OrdinalIgnoreCase)
                        || tr.IsExtended != m.IsExtended)
                    {
                        continue;
                    }
                    var detail = string.Create(CultureInfo.InvariantCulture,
                        $"{tr.Signal}: 0x{tr.OldRaw:X} → 0x{tr.NewRaw:X}");
                    markers.Add(new NmTimelineMarkerVm(
                        ToX(tr.T, report.Window), NmTimelineKinds.Reason, tr.T,
                        string.Create(CultureInfo.InvariantCulture,
                            $"原因变化  {tr.T:F3}s  {detail}"),
                        "原因变化", detail));
                }
            }

            // spec §9.1：时间条默认每个 NM 报文一行，行标签按 DBC 发送节点标注。
            // DBC 未给出 Name/Sender 时不渲染空括号内容，用 "—" 占位。
            var who = string.IsNullOrEmpty(m.Sender) ? "—" : m.Sender;
            var name = string.IsNullOrEmpty(m.Name) ? "" : " " + m.Name;
            rows.Add(new NmTimelineRowVm($"{m.CanIdHex}{name} ({who})", segments, markers));
        }

        // 原因行在报文行之后、网络行之前：先看是什么在唤醒，再看整网状态。
        rows.AddRange(BuildReasonTimelineRows(report));

        if (BuildNetworkTimelineRow(report) is { } network)
            rows.Add(network);

        return rows;
    }

    /// <summary>
    /// 原因字段的原始值区间行。每个取值一种颜色；确认区间只画到最后一个确认帧，
    /// 未观测区间（End → 下一次可观测帧）单独画成同色相的浅色带，既保留“最后确认
    /// 的是哪个值”，又不让空隙看起来像该值一直持续到下一次观测。
    /// <para>
    /// 用户 2026-11-25 反馈：所有段共用同一个 kind，整行是一条纯色长条，
    /// 看不出值变化与清除区间。按值着色 + 未观测浅色带是这次的可读性修复。
    /// </para>
    /// </summary>
    public static IReadOnlyList<NmTimelineRowVm> BuildReasonTimelineRows(NmReport report)
    {
        var rows = new List<NmTimelineRowVm>(report.ReasonTimelines.Count);
        foreach (var timeline in report.ReasonTimelines)
        {
            // 段数超上限时最后一段的“下一段”被丢弃：无法比较取值，不得做确定断言。
            var truncated = report.Truncations.Any(t =>
                t.Section.StartsWith("reason:segments:", StringComparison.Ordinal)
                && t.Section.EndsWith(":" + timeline.Signal, StringComparison.Ordinal));
            // 取值序号按首次出现排序：同一原始值在全行稳定复用同一颜色。
            var valueOrder = new Dictionary<ulong, int>();
            var segments = new List<NmTimelineSegmentVm>(timeline.Segments.Count);
            for (var i = 0; i < timeline.Segments.Count; i++)
            {
                var s = timeline.Segments[i];
                if (!valueOrder.TryGetValue(s.RawValue, out var valueIndex))
                {
                    valueIndex = valueOrder.Count;
                    valueOrder[s.RawValue] = valueIndex;
                }

                // 跨 episode 同值：下一段仍是同一原始值时，不能说“清除/变化”。
                // 最后一段 + 已截断：下一段不可见，不能默认“值变了”。
                var nextSameValue = i + 1 < timeline.Segments.Count
                    && timeline.Segments[i + 1].RawValue == s.RawValue;
                var nextUnknown = truncated && i == timeline.Segments.Count - 1;

                var label = s.Labels.Count == 0
                    ? $"含义未配置（{FormatReasonRaw(s.RawValue)}）"
                    : string.Join(" / ", s.Labels.Select(l => l.Text));
                var sources = s.Labels.Count == 0
                    ? "none"
                    : string.Join("/", s.Labels.Select(l => l.Source));
                // 单帧段 Start==End：显示 0.000s 像 bug，直接说「仅 1 帧」。
                var duration = s.Start == s.End
                    ? "仅 1 帧"
                    : s.StartUnknown || s.EndReason != NmReasonSegmentEnd.Changed
                        ? string.Create(CultureInfo.InvariantCulture, $"≥ {s.End - s.Start:F3}s")
                        : string.Create(CultureInfo.InvariantCulture, $"观测区间 {s.End - s.Start:F3}s");
                // spec §7.5：清除/中断必须表述为相邻两次观测之间的区间，不是精确时刻；
                // 不可读只能叫“不可观测”，不能叫清除。
                var gap = s.EndReason switch
                {
                    NmReasonSegmentEnd.Changed or NmReasonSegmentEnd.EpisodeEnd
                        when s.NextObservedAt is { } next && nextUnknown =>
                        string.Create(CultureInfo.InvariantCulture,
                            $"下次观测 {next:F3}s；后续段超出展示上限（200 段），无法判断是否变化"),
                    NmReasonSegmentEnd.Changed or NmReasonSegmentEnd.EpisodeEnd
                        when s.NextObservedAt is { } next =>
                        nextSameValue
                            ? string.Create(CultureInfo.InvariantCulture,
                                $"下次观测 {next:F3}s 仍为同一值；期间无可观测帧，无法确认是否曾变化")
                            : string.Create(CultureInfo.InvariantCulture,
                                $"清除发生区间 {s.End:F3}s – {next:F3}s（相邻观测，非精确时刻）"),
                    NmReasonSegmentEnd.Unreadable when s.NextObservedAt is { } next =>
                        nextUnknown
                            ? string.Create(CultureInfo.InvariantCulture,
                                $"不可观测区间 {s.End:F3}s – {next:F3}s；后续段超出展示上限（200 段），无法判断")
                            : nextSameValue
                                ? string.Create(CultureInfo.InvariantCulture,
                                    $"不可观测区间 {s.End:F3}s – {next:F3}s（恢复后仍为同一值，无法确认期间是否曾变化）")
                                : string.Create(CultureInfo.InvariantCulture,
                                    $"不可观测区间 {s.End:F3}s – {next:F3}s（恢复后值已不同，变化时刻无法确定）"),
                    _ => "之后无可观测帧，无法判断",
                };
                // spec §8：tooltip 给出该段首帧的原始载荷，便于在追踪里逐字节对照。
                // 逐字节空格分隔并标注 byte 序号：一整串 F400300001000000 用户读不懂。
                var firstFrame = s.FirstFrameBytes.Count == 0
                    ? "—"
                    : string.Create(CultureInfo.InvariantCulture,
                        $"{string.Join(' ', s.FirstFrameBytes.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)))}" +
                        $"（byte0→byte{s.FirstFrameBytes.Count - 1}）");
                var detail = $"{label}；原始值 {FormatReasonRaw(s.RawValue)}；来源 {sources}；首帧原始载荷 {firstFrame}；{gap}";

                // 确认区间：只画到最后一个确认旧值的帧。
                var left = ToX(s.Start, report.Window);
                var right = ToX(s.End, report.Window);
                segments.Add(new NmTimelineSegmentVm(
                    left, Math.Max(right - left, 1), NmTimelineKinds.ReasonValue(valueIndex),
                    // VM 的 Start/End 用数据模型的确认帧：悬停卡片时长必须是观测下界，
                    // 不能把到下一次观测的空隙算成“原因持续”。
                    s.Start, s.End, detail, "measured", s.EndUnknown, false, duration));

                // 未观测区间：End → 下一次可观测帧，浅色带单独成段，不许画成确认值。
                if (s.EndReason != NmReasonSegmentEnd.WindowEnd
                    && s.NextObservedAt is { } nextObserved && nextObserved > s.End)
                {
                    var gapLeft = ToX(s.End, report.Window);
                    var gapRight = ToX(nextObserved, report.Window);
                    // 只有确实变了才能说“变化发生在区间内”；同值恢复/同值跨 episode
                    // 只能说“无法确认是否变化”；截断时不得替被丢弃的段下结论。
                    var uncertainText = nextUnknown
                        ? "后续段超出展示上限（200 段），无法确认是否变化"
                        : nextSameValue
                            ? "期间无可观测帧，无法确认是否曾变化"
                            : s.EndReason == NmReasonSegmentEnd.Unreadable
                                ? "载荷不足；恢复后值已不同，变化发生在这段区间内"
                                : "值变化发生在这段区间内，无法确定精确时刻";
                    var uncertainDuration = nextUnknown
                        ? "无法判断（已截断）"
                        : nextSameValue
                            ? "无法确认是否变化"
                            : "变化时刻无法确定";
                    var gapDetail = string.Create(CultureInfo.InvariantCulture,
                        $"未观测区间 {s.End:F3}s – {nextObserved:F3}s：{uncertainText}");
                    segments.Add(new NmTimelineSegmentVm(
                        gapLeft, Math.Max(gapRight - gapLeft, 1),
                        NmTimelineKinds.ReasonUncertain(valueIndex),
                        s.End, nextObserved, gapDetail, "unobserved", false, false,
                        uncertainDuration));
                }
            }
            // 没有段时三种原因必须区分：配置错误显示 Unknowns，DLC 不足显示不可读，
            // 完全没帧显示没有可观测帧；行标签与顶部提示共用同一段文案。
            // 截断必须在行标签上说出来：否则色块在第 200 段后突然结束，用户会当成“原因消失”。
            var rowLabel = segments.Count == 0
                ? $"原因 {timeline.Signal}（{ReasonEmptyText(timeline)}）"
                : truncated
                    ? $"原因 {timeline.Signal}（已截断，仅展示前 200 段）"
                    : $"原因 {timeline.Signal}";
            rows.Add(new NmTimelineRowVm(rowLabel, segments));
        }
        return rows;
    }

    private static string FormatReasonRaw(ulong raw)
        => "0x" + raw.ToString("X", CultureInfo.InvariantCulture);

    /// <summary>没有可用段的原因字段文案；行标签与顶部提示必须同源，不得各说一套。</summary>
    private static string ReasonEmptyText(NmReasonTimeline timeline)
        => timeline.Unknowns.Count > 0
            ? "字段不可用：" + string.Join("；", timeline.Unknowns)
            : timeline.UnreadableFrameTimes.Count > 0
                ? $"字段不可读（{timeline.UnreadableFrameTimes.Count} 帧载荷不足）"
                : "窗口内没有可观测帧";

    /// <summary>事件→时间条标记的 Kind；不参与时间条的事件返回 null。</summary>
    private static string? MarkerKind(string type) => type switch
    {
        "burst_observed" => NmTimelineKinds.Burst,
        "missed_frame" or "sender_silent" => NmTimelineKinds.Gap,
        "byte_change" => NmTimelineKinds.Byte,
        "bit_change" => NmTimelineKinds.Bit,
        "signal_change" => NmTimelineKinds.Signal,
        "reason_change" => NmTimelineKinds.Reason,
        _ => null,
    };

    /// <summary>
    /// 网络级时间条：episode 活动段、静默带、边界/空档标记。
    /// spec §9.1 要求「活动段/静默段/边界」可见；这些不属于单条报文行。
    /// <para>
    /// 2026-11-20 PATCH：<c>bus_wide_silence</c> 可以落在 episode 内部（全网
    /// 断帧短于 NM 超时时 episode 不切分）。这种事件只留「总线无帧」标记：
    /// 事件没有结构化的结束时间，若按「到下个 episode/窗口末尾」补区间，会
    /// 画出一条与本次空档无关的尾段静默（引擎并未判定该尾段静默）。
    /// </para>
    /// <para>
    /// 同一段静默可能有多个来源（头部边界带 + 事件带）；统一合并，避免半透明
    /// 灰叠加成更深的色块，也避免出现两个可点击的重复区间。
    /// </para>
    /// </summary>
    private static NmTimelineRowVm? BuildNetworkTimelineRow(NmReport report)
    {
        var segments = new List<NmTimelineSegmentVm>();
        var markers = new List<NmTimelineMarkerVm>();
        var silenceBands = new List<(double Start, double End, string Tooltip)>();

        foreach (var episode in report.Episodes)
        {
            var left = ToX(episode.Start, report.Window);
            var right = ToX(episode.End, report.Window);
            segments.Add(new NmTimelineSegmentVm(
                left, Math.Max(right - left, 1), NmTimelineKinds.Episode,
                episode.Start, episode.End,
                string.Create(CultureInfo.InvariantCulture,
                    $"活跃区间 {episode.Index}  {episode.Start:F3}s – {episode.End:F3}s")));

            if (episode.BoundaryStart)
                markers.Add(BoundaryMarker(episode.Start, report.Window, "边界：窗口开始时 NM 已在活动"));
            if (episode.BoundaryEnd)
                markers.Add(BoundaryMarker(episode.End, report.Window, "边界：窗口结束时 NM 仍未静默"));
        }

        // 头部静默：NmGapAnalyzer 在「窗口开头到首个 NM 帧 ≥ 超时」时产
        // NM_TRACE_BOUNDARY，证据正是 [窗口起点, 首个 episode 起点]。
        // 同名 finding 还有一条整窗边界（证据 [窗口起点, 窗口终点]），用
        // 「证据终点 == 首个 episode 起点」把它排除，不依赖文案。
        // 首帧恰在窗口终点时两条 finding 证据相同；此时画 [起点, 终点] 仍是
        // 事实（该区间内没有任何 NM 帧），不会产生错误信息。
        foreach (var finding in report.Findings)
        {
            if (!string.Equals(finding.Code, "NM_TRACE_BOUNDARY", StringComparison.Ordinal)) continue;
            if (finding.EvidenceTimes.Count < 2 || report.Episodes.Count == 0) continue;

            var from = finding.EvidenceTimes[0];
            var to = finding.EvidenceTimes[1];
            if (to <= from) continue;
            if (Math.Abs(to - report.Episodes[0].Start) > 1e-6) continue;

            silenceBands.Add((from, to, string.Create(CultureInfo.InvariantCulture,
                $"记录边界：窗口开头无 NM 报文  {from:F3}s – {to:F3}s")));
        }

        foreach (var e in report.Events)
        {
            if (e.Type is not ("all_nm_silent" or "bus_wide_silence")) continue;

            // 用闭开区间 [Start, End)：断帧起点恰好等于 episode 首帧时刻时也
            // 属于 episode 内部，只留标记，不得派生与该空档无关的尾段静默带。
            if (report.Episodes.Any(ep => ep.Start <= e.T && e.T < ep.End))
            {
                var kind = e.Type == "bus_wide_silence"
                    ? NmTimelineKinds.BusGap
                    : NmTimelineKinds.Gap;
                markers.Add(new NmTimelineMarkerVm(
                    ToX(e.T, report.Window), kind, e.T,
                    string.Create(CultureInfo.InvariantCulture,
                        $"{NmTimelineText.EventType(e.Type)}  起点 {e.T:F3}s  {e.Detail}"),
                    NmTimelineText.EventType(e.Type), e.Detail));
                continue;
            }

            var end = report.Episodes
                .Where(ep => ep.Start > e.T)
                .Select(ep => ep.Start)
                .DefaultIfEmpty(report.Window.End)
                .Min();
            if (end <= e.T) end = report.Window.End;

            // all_nm_silent 契约上只出现在 episode 间隙/尾部；减法作为防御，
            // 保证任何未来事件类型都不会把静默带画到活动段上。
            foreach (var (pieceStart, pieceEnd) in SubtractEpisodes(e.T, end, report.Episodes))
            {
                silenceBands.Add((pieceStart, pieceEnd, string.Create(CultureInfo.InvariantCulture,
                    $"无 NM 报文  {pieceStart:F3}s – {pieceEnd:F3}s")));
            }
        }

        // 静默相位（全部 inferred）：先从通用静默带里扣除相位覆盖的区间，
        // 再按相位发射独立色带。相位带不参与通用带合并，保留各自的完整证据。
        var phaseRanges = new List<(double Start, double End)>(report.SilencePhases.Count);
        foreach (var phase in report.SilencePhases)
            phaseRanges.Add((phase.Start, phase.End));

        foreach (var (start, end, tooltip) in MergeSilenceBands(silenceBands))
        {
            foreach (var (pieceStart, pieceEnd) in SubtractRanges(start, end, phaseRanges))
            {
                var left = ToX(pieceStart, report.Window);
                var right = ToX(pieceEnd, report.Window);
                segments.Add(new NmTimelineSegmentVm(
                    left, Math.Max(right - left, 1), NmTimelineKinds.Silence,
                    pieceStart, pieceEnd, tooltip));
            }
        }

        foreach (var phase in report.SilencePhases)
        {
            var kind = phase.Kind switch
            {
                NmSilencePhaseKind.ReleaseWait => NmTimelineKinds.SilenceReleaseWait,
                NmSilencePhaseKind.PrepareSleep => NmTimelineKinds.SilencePrepareSleep,
                NmSilencePhaseKind.Sleep => NmTimelineKinds.SilenceBusSleep,
                _ => NmTimelineKinds.SilencePhaseUnknown,
            };
            var left = ToX(phase.Start, report.Window);
            var right = ToX(phase.End, report.Window);
            segments.Add(new NmTimelineSegmentVm(
                left, Math.Max(right - left, 1), kind, phase.Start, phase.End,
                phase.Detail, Evidence: "inferred",
                IsWindowTruncated: phase.IsWindowTruncated));
        }

        if (segments.Count == 0 && markers.Count == 0) return null;
        return new NmTimelineRowVm("整网状态", segments, markers);
    }

    /// <summary>通用区间减法：从 [start,end) 中扣除 <paramref name="ranges"/> 覆盖的片段。</summary>
    internal static IReadOnlyList<(double Start, double End)> SubtractRanges(
        double start, double end, IReadOnlyList<(double Start, double End)> ranges)
    {
        var pieces = new List<(double Start, double End)> { (start, end) };
        foreach (var range in ranges)
        {
            if (range.End <= start || range.Start >= end) continue;
            var next = new List<(double Start, double End)>(pieces.Count + 1);
            foreach (var (pieceStart, pieceEnd) in pieces)
            {
                if (range.End <= pieceStart || range.Start >= pieceEnd)
                {
                    next.Add((pieceStart, pieceEnd));
                    continue;
                }
                if (range.Start > pieceStart) next.Add((pieceStart, range.Start));
                if (range.End < pieceEnd) next.Add((range.End, pieceEnd));
            }
            pieces = next;
        }
        return pieces;
    }

    /// <summary>区间减去 episode 覆盖后的剩余片段（静默带不能压在活动段上）。</summary>
    internal static IReadOnlyList<(double Start, double End)> SubtractEpisodes(
        double start, double end, IReadOnlyList<NmEpisode> episodes)
    {
        var pieces = new List<(double Start, double End)> { (start, end) };
        foreach (var episode in episodes)
        {
            if (episode.End <= start || episode.Start >= end) continue;

            var next = new List<(double Start, double End)>(pieces.Count + 1);
            foreach (var (pieceStart, pieceEnd) in pieces)
            {
                if (episode.End <= pieceStart || episode.Start >= pieceEnd)
                {
                    next.Add((pieceStart, pieceEnd));
                    continue;
                }
                if (pieceStart < episode.Start) next.Add((pieceStart, episode.Start));
                if (episode.End < pieceEnd) next.Add((episode.End, pieceEnd));
            }
            pieces = next;
        }

        return pieces.Where(p => p.End - p.Start > 1e-9).ToArray();
    }

    /// <summary>
    /// 按起点排序并合并重叠/首尾相接的静默带，保留起点更早那条的说明。
    /// 头部边界带（「记录边界」）与事件带可能覆盖同一段；不合并会被半透明灰
    /// 叠加成更深的色块，并产生两个可点击的重复区间。
    /// </summary>
    internal static IReadOnlyList<(double Start, double End, string Tooltip)> MergeSilenceBands(
        IEnumerable<(double Start, double End, string Tooltip)> bands)
    {
        var merged = new List<(double Start, double End, string Tooltip)>();
        foreach (var band in bands.OrderBy(b => b.Start).ThenBy(b => b.End))
        {
            if (merged.Count == 0 || band.Start > merged[^1].End + 1e-9)
            {
                merged.Add(band);
                continue;
            }

            var last = merged[^1];
            merged[^1] = (last.Start, Math.Max(last.End, band.End), last.Tooltip);
        }
        return merged;
    }

    private static NmTimelineMarkerVm BoundaryMarker(double t, NmWindow window, string tooltip)
        => new(ToX(t, window), NmTimelineKinds.Boundary, t, tooltip);

    /// <summary>能力 chip 的中文短名（spec §9.1）；枚举名只用于数据契约。</summary>
    public static string CapabilityShortName(NmCapability capability) => capability switch
    {
        NmCapability.IdentifyMessages => "识别",
        NmCapability.Timing => "周期",
        NmCapability.Activity => "活动",
        NmCapability.RawContent => "原始内容",
        NmCapability.SignalDecode => "信号解码",
        NmCapability.NidCheck => "NID",
        NmCapability.CbvDecode => "CBV",
        NmCapability.PnCheck => "PN",
        NmCapability.UserData => "用户数据",
        NmCapability.OemRules => "企标",
        _ => capability.ToString(),
    };

    public static IReadOnlyList<NmCapabilityChipVm> BuildCapabilityChips(NmReport report)
        => report.Capabilities.Select(c => new NmCapabilityChipVm(
            CapabilityShortName(c.Capability), c.Available,
            c.Available ? "可用" : string.Join("; ", c.Missing.Select(m => m.Why)))).ToArray();

    /// <summary>
    /// 能力 chip 的一行汇总。有不可用能力时把它们的名字点出来——
    /// 「8/10 可用」本身不告诉用户缺的是哪两项，用户得展开才知道。
    /// </summary>
    public static string BuildCapabilitySummary(IReadOnlyList<NmCapabilityChipVm> chips)
    {
        if (chips.Count == 0) return "";
        var available = chips.Count(c => c.Available);
        if (available == chips.Count)
            return string.Create(CultureInfo.InvariantCulture, $"能力 {available}/{chips.Count} 可用");

        var missing = string.Join("、", chips.Where(c => !c.Available).Select(c => c.Name));
        return string.Create(CultureInfo.InvariantCulture,
            $"能力 {available}/{chips.Count} 可用 · 缺 {missing}");
    }

    /// <summary>
    /// Profile 条「识别依据」：把每条 NM 报文的 Reasons 汇总成
    /// “MsgType=CANNM ×2 / 用户勾选 ×1”（spec §9.1）。
    /// </summary>
    public static string BuildReasonsSummary(IReadOnlyList<NmMessageDef> messages)
    {
        var counts = messages
            .Where(m => m.IsNm)
            .SelectMany(m => m.Reasons)
            .GroupBy(ReasonLabel, StringComparer.Ordinal)
            .Select(g => $"{g.Key} ×{g.Count()}")
            .ToArray();
        return counts.Length == 0 ? "—" : string.Join(" / ", counts);
    }

    private static string ReasonLabel(string reason)
        => string.Equals(reason, "UserSelected", StringComparison.Ordinal) ? "用户勾选" : reason;

    /// <summary>
    /// 窗口内观测到多少条已识别 NM 报文、哪些没出现。
    /// <para>
    /// 时间条只对 <see cref="NmReport.Messages"/> 建行（引擎对从未出现的报文
    /// 只产 NM_MESSAGE_ABSENT finding），摘要行把差额补上，避免「2 个节点却
    /// 只有 1 行」看起来像绘图丢失。
    /// </para>
    /// </summary>
    internal static string BuildObservedSummary(NmProfile profile, NmReport report)
    {
        var defs = profile.Messages.Where(m => m.IsNm).ToArray();
        if (defs.Length == 0) return "";

        var observed = report.Messages
            .Select(m => (m.CanIdHex, m.IsExtended))
            .ToHashSet();
        var present = defs.Count(d => observed.Contains((d.CanIdHex, d.IsExtended)));
        var missing = defs
            .Where(d => !observed.Contains((d.CanIdHex, d.IsExtended)))
            .Select(DescribeNmMessage)
            .ToArray();

        var tail = missing.Length == 0 ? " · 全部出现" : " · 未出现：" + string.Join("、", missing);
        return $"窗口内观测 {present}/{defs.Length} 条 NM 报文{tail}";
    }

    private static string DescribeNmMessage(NmMessageDef def)
    {
        var name = string.IsNullOrEmpty(def.Name) ? "" : " " + def.Name;
        return def.CanIdHex + name + (def.IsExtended ? "(ext)" : "");
    }


    private static double ToX(double t, NmWindow w)
    {
        var span = Math.Max(w.End - w.Start, 1e-9);
        return Math.Clamp((t - w.Start) / span * NmTimelineWidth, 0, NmTimelineWidth);
    }

    internal async Task RunNmAnalysisAsync((double Start, double End)? window)
    {
        // 关窗后不再启动分析：已排队的 dispatcher/直跑分支都从这里兜底。
        if (_disposed) return;
        NmAnalysisRunCountForTest++;
        // 规范 §8.1：多通道 trace 必须由用户显式选一个通道，不跨通道混算。
        // 未选时给可操作引导，不调用服务——正常路径不该走到「分析失败」。
        RefreshNmChannelChoices();
        if (NmHasMultipleChannels && NmSelectedChannelChoice is null)
        {
            // 只有显式带窗口的请求才更新意图；profile/DBC 等后台重算传 null，
            // 不得把用户先前「分析当前窗口」的意图清掉。
            if (window is not null)
                _nmPendingWindow = window;
            // 旧报告若属于别的 source / 通道，不能与「请选择通道」引导同屏：
            // 否则「让 AI 总结」会把旧证据当成当前结果，导出却已拒绝旧快照。
            if (!IsNmSnapshotApplicable(_lastNmSnapshot, MasterSourceId, selectedChannel: null))
                ClearNmReport(keepProfileSelection: true);
            // 作废旧请求：面板进入「等待用户选择」，在途旧结果不得回写。
            _nmCts?.Cancel();
            _nmCts = null;
            NmIsAnalyzing = false;
            NmCanCancel = false;
            NmStatus = "";
            return;
        }
        // 本次请求已放行：之前被拦下的窗口意图作废。
        _nmPendingWindow = null;
        // 旧请求只取消不 Dispose：取消令牌仍可能被在途的 Task.Run 使用。
        _nmCts?.Cancel();
        // spec §9.4：取消与超时都走同一条 partial 路径；用标志区分状态文案。
        _nmCancelledByUser = false;
        var cts = new CancellationTokenSource(NmAnalysisTimeout);
        _nmCts = cts;
        var ct = cts.Token;

        NmIsAnalyzing = true;
        NmCanCancel = true;
        // 进度文案由 XAML 按 NmIsAnalyzing 绑定（不确定进度条 + “分析中…（可取消）”）；
        // 这里清掉上一次状态文案，避免与进度提示叠加。NmIsPartial 等新结果应用时
        // 再改：中途失败/被替换时，屏幕上仍是最初那份（部分）报告，徽标要跟着它。
        NmStatus = "";
        // 启动时记下 profile 代数：回写时与当前值比对（spec §10.1.2 双条件之一）。
        var startedGeneration = _nmProfileGeneration;
        try
        {
            var snapshot = await _chatToolContext!.GetNmSnapshotAsync(new NmToolQuery(
                TStart: window?.Start, TEnd: window?.End,
                Channel: NmSelectedChannelChoice?.Channel,
                WindowRef: window is null ? "full" : "viewport"), ct);
            // 被更新一次分析替换（或窗口已关闭 / profile 已被改动）时丢弃结果，
            // 避免旧报告覆盖新报告。
            if (IsCurrentNmRun(cts, startedGeneration))
            {
                ApplyNmReport(snapshot);
                // 自动补全是模态对话框：先结束“分析中”状态，否则进度条/取消按钮
                // 会在弹窗背后一直挂着（modal loop 期间 finally 还不会执行）。
                NmIsAnalyzing = false;
                NmCanCancel = false;
                // spec §9.4：有全局 NM 属性但无 NM 标记时自动进补全（同一 DBC 只弹一次）。
                await TryAutoOpenNmWizardAsync(snapshot);
            }
        }
        catch (OperationCanceledException)
        {
            // 引擎内取消会返回 partial 报告（走 ApplyNmReport）；这里只剩 Task.Run
            // 在启动前被取消等外围取消。超时与分析超时都表现为 OCE，靠用户标志区分。
            if (IsCurrentNmRun(cts))
                NmStatus = _nmCancelledByUser ? "分析已取消" : "分析超时（已保留部分结果）";
        }
        catch (Exception ex)
        {
            if (IsCurrentNmRun(cts))
            {
                NmStatus = "分析失败：" + ex.Message;
                ClearNmReport(keepProfileSelection: true);
            }
        }
        finally
        {
            // 只有当前分析才回写状态：被新一次分析替换的旧任务不得把按钮/状态改回去。
            if (IsCurrentNmRun(cts))
            {
                NmIsAnalyzing = false;
                NmCanCancel = false;
            }
        }
    }

    /// <summary>
    /// 当前分析是否仍是最近一次（窗口 Dispose 后 _nmCts 置 null，一律不算）。
    /// <para>
    /// <b>双条件（spec §10.1.2）</b>：
    /// </para>
    /// <list type="number">
    /// <item><b>selection generation</b> —— 本次运行启动后 profile 文件没有被改动过
    /// （<see cref="_nmProfileGeneration"/> 未变）。watcher 失效时递增，
    /// 在途运行的回写因此被拒。</item>
    /// <item><b>profile hash</b> —— 由报告缓存 key 承担：不同 profile 语义产生不同
    /// canonical hash，运行本身就会拿到另一份报告，不存在「旧 profile 的结果
    /// 冒充新 profile」的路径。</item>
    /// </list>
    /// <para>
    /// 只用 CTS 引用相等会漏掉一种情况：watcher 在分析进行中失效了 profile，
    /// 新的 profile 内容已写盘，但这次运行的 CTS 仍是「当前」。
    /// </para>
    /// <para>
    /// <paramref name="startedGeneration"/> 是本次分析开始时的代数；
    /// null 表示调用方不校验（测试与不关心 profile 的路径）。
    /// </para>
    /// </summary>
    private bool IsCurrentNmRun(CancellationTokenSource cts, int? startedGeneration = null)
    {
        if (!ReferenceEquals(_nmCts, cts)) return false;
        if (startedGeneration is null) return true;
        return startedGeneration == _nmProfileGeneration;
    }

    /// <summary>
    /// profile 失效代数：watcher 检测到 profile 文件变化时递增。
    /// 在途运行的回写靠它判断「我用的 profile 还是不是当前的」。
    /// </summary>
    private int _nmProfileGeneration;

    /// <summary>profile 目录监听器（spec §10.1.2）；null = 没有可监听的目录。</summary>
    private Services.Nm.INmProfileWatcher? _nmProfileWatcher;

    /// <summary>
    /// 测试接缝：注入 watcher 工厂。生产路径用默认实现（真 <c>FileSystemWatcher</c>），
    /// 测试注入假实现以验证「失效后清缓存 + 重算」而不碰文件系统。
    /// </summary>
    internal Func<string, Services.Nm.INmProfileWatcher>? NmProfileWatcherFactory { get; set; }

    /// <summary>
    /// 确保监听器指向 <paramref name="directory"/> 且关注 <paramref name="dependencies"/>。
    /// 目录变化时重建监听器（<c>FileSystemWatcher</c> 的目录不可改）。
    /// </summary>
    private void EnsureNmProfileWatcher(string? directory, IReadOnlyList<NmProfileDependency> dependencies)
    {
        if (string.IsNullOrEmpty(directory))
        {
            DisposeNmProfileWatcher();
            // 不监听时必须把状态清空：残留的「仅监听所选 profile 所在目录」
            // 会让用户以为改文件会自动生效。
            NmProfileWatcherStatus = "";
            return;
        }

        if (_nmProfileWatcher is not null
            && string.Equals(_nmProfileWatchedDirectory, directory, StringComparison.OrdinalIgnoreCase))
        {
            _nmProfileWatcher.Track(dependencies);
            return;
        }

        DisposeNmProfileWatcher();
        try
        {
            var factory = NmProfileWatcherFactory
                ?? (dir => new Services.Nm.NmProfileWatcher(dir));
            _nmProfileWatcher = factory(directory);
            _nmProfileWatchedDirectory = directory;
            _nmProfileWatcher.Changed += OnNmProfileFilesChanged;
            _nmProfileWatcher.Track(dependencies);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        {
            // 目录不存在 / 无权限 / 路径非法：**明确上报**而不是静默不监听。
            // 用户会以为「改了 profile 会自动生效」，实际没有。
            _nmProfileWatcher = null;
            _nmProfileWatchedDirectory = null;
            NmProfileWatcherStatus = "profile 目录无法监听：" + ex.Message;
        }
    }

    private string? _nmProfileWatchedDirectory;

    /// <summary>监听状态文案；空串 = 正常或不适用。UI 可据此提示。</summary>
    [ObservableProperty] private string _nmProfileWatcherStatus = "";

    private void DisposeNmProfileWatcher()
    {
        if (_nmProfileWatcher is null) return;
        _nmProfileWatcher.Changed -= OnNmProfileFilesChanged;
        _nmProfileWatcher.Dispose();
        _nmProfileWatcher = null;
        _nmProfileWatchedDirectory = null;
    }

    /// <summary>
    /// profile 文件变化（spec §10.1.2）：清缓存 + 作废在途运行 + 重算。
    /// <para>
    /// 事件在线程池线程上抛；缓存失效是线程安全的，重算必须回 UI 线程
    /// （它会改 WPF 绑定集合）。
    /// </para>
    /// </summary>
    private void OnNmProfileFilesChanged(IReadOnlyList<string> affectedIds)
    {
        if (_disposed) return;

        InvalidateNmCache();
        // 作废在途运行：递增代数会让 IsCurrentNmRun 的比对失败，结果被丢弃。
        Interlocked.Increment(ref _nmProfileGeneration);
        var generation = _nmProfileGeneration;

        // 排队回调也必须带 disposed/generation 双守卫：watcher 在关窗瞬间抛事件时，
        // 回调可能已经在 dispatcher 队列里排队，晚于 Dispose 执行。
        Func<Action, Task>? dispatcher = NmDispatchForTest;
        if (dispatcher is null && System.Windows.Application.Current?.Dispatcher is { } d)
            dispatcher = action => d.BeginInvoke(action).Task;

        if (dispatcher is null)
        {
            // 无 UI（测试/无窗口）：直接重算。测试注入的假 watcher 不会走到这里
            // 除非它主动调——那时重算仍应发生，除非已 Dispose 或代数已变。
            if (_disposed || generation != _nmProfileGeneration) return;
            _ = RunNmAnalysisAsync(null);
            return;
        }

        _ = dispatcher(() =>
        {
            if (_disposed || generation != _nmProfileGeneration) return;
            NmProfileWatcherStatus = affectedIds.Count == 0
                ? ""
                : $"profile 已更新：{string.Join("、", affectedIds)}（已重算）";
            _ = RunNmAnalysisAsync(null);
        });
    }

    /// <summary>
    /// 清空旧报告，避免换 trace 后残留上一次的段/事件/能力/摘要。
    /// </summary>
    /// <param name="keepProfileSelection">
    /// true = 保留用户的 profile 选择意图（分析失败时用）：opt-out 是坏 profile 下
    /// 唯一的逃生路径，清掉会让用户永久困在「分析失败」。
    /// false = 一并复位（换 trace 时用）。
    /// </param>
    private void ClearNmReport(bool keepProfileSelection = false)
    {
        _lastNmSnapshot = null;
        NmHasReport = false;
        // 报告清空后 Tab 头必须回到纯名字：旧徽标会指向已经不存在的结果。
        NmTabHeader = "网络管理";
        NmIsPartial = false;
        NmPartialText = "";
        NmHasConflicts = false;
        NmProfileSummary = "";
        NmProfileReasonText = "";
        NmObservedSummary = "";
        NmTimeAxisStart = "";
        NmTimeAxisMid = "";
        NmTimeAxisEnd = "";
        NmHoverActive = false;
        NmHoverTimeText = "";
        NmHoverKind = "";
        NmHoverTitle = "";
        NmHoverRange = "";
        NmHoverHint = "";
        NmHoverEvidence = "";
        _nmWindowStart = 0;
        _nmWindowEnd = 0;
        NmMissingText = "补全";
        NmSemanticsBanner = "";
        NmHasSemanticsBanner = false;
        NmReasonHint = "";
        NmSeekStatus = "";
        NmCapabilityChips.Clear();
        NmCapabilitySummary = "";
        NmTimelineRows.Clear();
        NmEventRows.Clear();
        NmConflictLines.Clear();
        _allNmEventRows.Clear();
        NmEventFilterSummary = "";
        NmSelectedEvent = null;
        // 标定面板与选择器同样属于「上一份报告」：不清会留着上一份 trace 的规则结论。
        NmCalibrationRows.Clear();
        NmCalibrationGroups.Clear();
        NmCalibrationComparisons.Clear();
        NmDataQualityChecks.Clear();
        NmUnmodeledClauses.Clear();
        NmHasCalibration = false;
        NmCalibrationSummary = "";
        NmProfileChoices.Clear();
        NmProfileSelectorHint = "未选择企标：仅做观测，不做企标判定";
        NmProfileCandidatesSummary = "";
        // 重建期间抑制选中回调，避免清空触发一次多余的重分析。
        _nmApplyingProfileChoices = true;
        try { NmSelectedProfile = null; }
        finally { _nmApplyingProfileChoices = false; }
        // 报告清空时监听器也失去意义：继续监听会在没有报告的状态下触发重算。
        DisposeNmProfileWatcher();
        NmProfileWatcherStatus = "";
        Interlocked.Increment(ref _nmProfileGeneration);
        // opt-out 是「用户对当前 trace 的意图」，换 trace 后不再适用。
        //
        // **但这条只在「换 trace」时成立，不是「分析失败」**：opt-out 是用户在
        // profile 有问题时的唯一逃生路径。失败时若把 opt-out 清掉，下一次分析
        // 又会尝试加载那份坏 profile、又失败——用户被永久困在「分析失败」，
        // 连「不用企标」都选不了。调用方用 keepProfileSelection 区分两者。
        if (!keepProfileSelection)
        {
            NmProfileOptOut = false;
            NmExplicitProfilePath = null;
        }
    }

    /// <summary>测试接缝：验证报告清空时新面板状态一并复位。</summary>
    internal void ClearNmReportPublic() => ClearNmReport();

    /// <summary>测试接缝：读取当前 profile 代数（验证 watcher 失效后它递增）。</summary>
    internal int NmProfileGenerationForTest => _nmProfileGeneration;

    /// <summary>测试接缝：分析实际启动次数（Dispose 后排队分支必须为零增长）。</summary>
    internal int NmAnalysisRunCountForTest { get; private set; }

    /// <summary>测试接缝：当前分析的 CTS；Dispose 后必须为 null。</summary>
    internal CancellationTokenSource? NmCtsForTest => _nmCts;

    /// <summary>测试接缝：替换 UI Dispatcher 排队，让回调时序可控。</summary>
    internal Func<Action, Task>? NmDispatchForTest { get; set; }

    /// <summary>测试接缝：直接调用 profile 变更处理器（不经 watcher/文件系统）。</summary>
    internal Action<IReadOnlyList<string>> NmProfileFilesChangedForTest
        => OnNmProfileFilesChanged;

    internal void ApplyNmReport(NmToolSnapshot snapshot)
    {
        _lastNmSnapshot = snapshot;
        // 新报告对应新的时间窗口：上一次点击定位的反馈必须消失。
        NmSeekStatus = "";
        var report = snapshot.Report;
        var profile = snapshot.Profile;
        NmHasReport = true;
        var warnCount = CountWarnFindings(report);
        NmTabHeader = warnCount > 0
            ? string.Create(CultureInfo.InvariantCulture, $"网络管理 ({warnCount})")
            : "网络管理";
        NmIsPartial = report.IsPartial;
        NmPartialText = report.IsPartial
            ? (_nmCancelledByUser ? "部分结果（分析已取消）" : "部分结果（分析超时）")
            : "";
        NmProfileSummary = $"来源 {NmTimelineText.Provenance(profile.Provenance.ResolvedFrom)} · NM 报文 {profile.Messages.Count(m => m.IsNm)} · " +
            $"周期 {profile.Timings.CycleMs?.ToString(CultureInfo.InvariantCulture) ?? "—"}ms · 超时 {profile.Timings.TimeoutMs?.ToString(CultureInfo.InvariantCulture) ?? "—"}ms";
        NmProfileReasonText = $"识别依据 {BuildReasonsSummary(profile.Messages)}";
        NmMissingText = report.MissingInputs.Count == 0
            ? "输入齐备"
            : $"缺项 {report.MissingInputs.Count} → 补全";
        // 时间条只给「窗口内观测到」的报文建行；缺报文必须在同一区域说清楚，
        // 否则用户会以为面板漏画了节点。
        NmObservedSummary = BuildObservedSummary(profile, report);
        _nmWindowStart = report.Window.Start;
        _nmWindowEnd = report.Window.End;
        var mid = (report.Window.Start + report.Window.End) / 2;
        NmTimeAxisStart = string.Create(CultureInfo.InvariantCulture, $"{report.Window.Start:F2}s");
        NmTimeAxisMid = string.Create(CultureInfo.InvariantCulture, $"{mid:F2}s");
        NmTimeAxisEnd = string.Create(CultureInfo.InvariantCulture, $"{report.Window.End:F2}s");

        // spec §9.1：顶部黄色条展示 DBC/补全输入之间的配置冲突；无冲突隐藏。
        NmHasConflicts = profile.Conflicts.Count > 0;
        NmConflictLines.Clear();
        foreach (var c in profile.Conflicts)
        {
            NmConflictLines.Add(string.Create(CultureInfo.InvariantCulture,
                $"{c.Field}: {string.Join(" / ", c.Values)}（来源 {string.Join(" / ", c.Sources)}）"));
        }

        NmCapabilityChips.Clear();
        foreach (var chip in BuildCapabilityChips(report)) NmCapabilityChips.Add(chip);
        NmCapabilitySummary = BuildCapabilitySummary(NmCapabilityChips);

        // spec §9.1 的“语义未配置”横幅只在对应能力不可用时出现；
        // 用户补全 NID/CBV/PN/用户数据后，引擎已能产结论，不能再宣称不做判定。
        NmSemanticsBanner = BuildSemanticsBanner(report);
        NmHasSemanticsBanner = NmSemanticsBanner.Length > 0;
        NmTimelineRows.Clear();
        foreach (var row in BuildTimelineRows(report)) NmTimelineRows.Add(row);

        // 报文 ID → 显示名。事件本身只带 CanIdHex（NmEvent 不含报文名），
        // 在这里按报告里的报文表反查一次，避免每行重复查找。
        var displayByCanId = (report.Messages ?? Array.Empty<NmMessageReport>())
            .GroupBy(m => (m.CanIdHex, m.IsExtended))
            .ToDictionary(g => g.Key, g => NmDisplayName.Of(g.Key.CanIdHex, g.First().Name));

        _allNmEventRows.Clear();
        foreach (var e in report.Events)
        {
            var subject = e.Node ?? e.CanIdHex ?? "";
            // 「对象」列：有报文定义就显示「名字 (ID)」。
            // 查不到时以 CAN ID 为锚（而不是退回发送节点）——列语义要稳定，
            // 否则同一个 burst 事件有时显示节点名、有时显示 ID，正是本次要修的旧问题。
            var label = e.CanIdHex is not null
                        && displayByCanId.TryGetValue((e.CanIdHex, e.IsExtended), out var display)
                ? display
                : e.CanIdHex ?? e.Node ?? "";
            _allNmEventRows.Add(new NmEventRowVm(e.T, TraceTimeFormatter.Format(e.T, null), e.Type,
                subject, e.Detail, e.EvidenceKind, e.EpisodeIndex, e.CanIdHex)
            {
                SubjectLabel = label,
            });
        }

        // 原因变化事件：不在 report.Events 里（报告保持结构化时间线），
        // 但事件表需要一行可点击跳转的 reason_change。
        foreach (var timeline in report.ReasonTimelines)
        {
            foreach (var tr in timeline.Transitions)
            {
                var reasonLabel = tr.NewLabels.Count == 0
                    ? "含义未配置"
                    : string.Join(" / ", tr.NewLabels.Select(l => l.Text));
                var subjectLabel = displayByCanId.TryGetValue(
                    (tr.CanIdHex, tr.IsExtended), out var display)
                    ? display
                    : tr.CanIdHex;
                _allNmEventRows.Add(new NmEventRowVm(
                    tr.T, TraceTimeFormatter.Format(tr.T, null), "reason_change",
                    tr.CanIdHex,
                    string.Create(CultureInfo.InvariantCulture,
                        $"{tr.Signal}: 0x{tr.OldRaw:X} → 0x{tr.NewRaw:X}（{reasonLabel}）"),
                    "measured",
                    NmEpisodeBuilder.IndexAt(tr.T, report.Episodes),
                    tr.CanIdHex)
                {
                    SubjectLabel = subjectLabel,
                });
            }
        }

        // 原因事件追加在 report.Events 之后；事件表必须按时间排序（稳定排序保留同刻顺序）。
        var orderedRows = _allNmEventRows.OrderBy(r => r.T).ToArray();
        _allNmEventRows.Clear();
        _allNmEventRows.AddRange(orderedRows);
        RefreshNmEventRows();

        ApplyNmProfileSelector(snapshot);
        ApplyNmCalibration(report, profile);
        var anyReasonSegments = report.ReasonTimelines.Any(t => t.Segments.Count > 0);
        // 配置了字典但加载失败时 Path 为 null；不能误报成“未配置”。
        // 失败说明由 Core 放在 report.Unknowns（NmFlow → ReasonDictionaryNote）。
        var reasonFailureNote = report.Unknowns.FirstOrDefault(u =>
            u.StartsWith("原因字典不可用：", StringComparison.Ordinal)
            || u.StartsWith("原因字典已配置，但没有 DBC 路径", StringComparison.Ordinal)
            || u.StartsWith("原因字典已加载，但未加载 DBC", StringComparison.Ordinal));
        // 字段级降级（bitmask 未展开、值表同名被忽略、条目越界）即使有段也不能吞：
        // 面板只显示原始值色块时，用户无从知道“这不是展开后的位含义”。
        var perFieldUnknowns = report.ReasonTimelines
            .SelectMany(t => t.Unknowns)
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .ToArray();
        NmReasonHint = report.ReasonTimelines.Count == 0
            ? reasonFailureNote
              ?? (report.ReasonDictionaryPath is null
                  ? "原因字典未加载（可在 nmprofile.json 配置 reasons_path）"
                  : "原因字典已配置，但未产生可用时间线")
            : anyReasonSegments
                ? perFieldUnknowns.Length == 0
                    ? ""
                    : "部分原因字段已降级：" + string.Join("；", perFieldUnknowns)
                : "原因字段无可用时间线：" + string.Join("；",
                    report.ReasonTimelines.Select(t => $"{t.Signal}：{ReasonEmptyText(t)}"));
        // spec §10.1.2：监听当前 profile 所在目录，文件变化即失效重算。
        // 依赖链目前只含选中的那一份（extends 祖先由 Flatten 在分析时解析；
        // 监听父文件所在目录需要多个 watcher，本轮只监听选中文件所在目录，
        // 并在 Status 里说明——不谎称「父文件变化也会自动生效」）。
        EnsureNmProfileWatcher(
            ProfileDirectoryOf(snapshot),
            BuildProfileDependencies(snapshot));

        NmStatus = ResolveStatus(snapshot, _nmCancelledByUser);
    }

    /// <summary>
    /// 刷新通道选择项（规范 §8.1：多通道不混算）。
    /// <para>
    /// 只列事实，不做隐式选择：单通道保持「不指定 channel」的既有路径；
    /// 多通道必须由用户显式选一个，未选时给可操作引导而不是把异常抛到面板。
    /// </para>
    /// </summary>
    private void RefreshNmChannelChoices()
    {
        _nmApplyingChannelChoices = true;
        try
        {
            var channels = _nmAnalysis.GetChannels();
            // 通道选择是对「某一条 trace」的显式输入：换 master 后即使通道号相同
            // （0/1 很常见）也不能沿用，否则会把 A 的意图静默套到 B 上。
            var sourceId = MasterSourceId;
            var sameSource = string.Equals(_nmChannelsSourceId, sourceId, StringComparison.Ordinal);
            var previous = sameSource ? NmSelectedChannelChoice?.Channel : null;

            NmChannelChoices.Clear();
            foreach (var channel in channels)
            {
                NmChannelChoices.Add(new NmChannelChoiceVm(channel, $"通道 {channel}"));
            }

            _nmChannelsSourceId = sourceId;
            _nmChannelChoicesInitialized = true;
            NmHasMultipleChannels = channels.Count > 1;
            NmSelectedChannelChoice = NmHasMultipleChannels
                ? NmChannelChoices.FirstOrDefault(c => c.Channel == previous)
                : null;
            NmChannelHint = NmHasMultipleChannels && NmSelectedChannelChoice is null
                ? $"本 trace 有通道 {string.Join("、", channels)}，请选择要分析的通道"
                : "";
        }
        finally
        {
            _nmApplyingChannelChoices = false;
        }
    }

    /// <summary>
    /// master source 变化：刷新通道选项并重算。换源后旧通道号不沿用
    /// （见 <see cref="RefreshNmChannelChoices"/>）；多通道未选时由
    /// <see cref="RunNmAnalysisAsync"/> 给出可操作引导。
    /// </summary>
    internal void OnNmMasterSourceChanged()
    {
        // 面板从未打开/分析过时没有通道状态可维护（测试也据此无需创建 WPF 控件）。
        if (!_nmChannelChoicesInitialized) return;
        if (string.Equals(_nmChannelsSourceId, MasterSourceId, StringComparison.Ordinal)) return;
        RefreshNmChannelChoices();
        // 会话恢复会先卸载全部源（master=""）再逐个加载：此刻没有可分析的 trace，
        // 直接起分析只会闪一次「没有已加载的 trace source」并清空报告。
        // 等新源/新 DBC 到位后的下一次 master 变化或 DbcLoaded 再算。
        if (string.IsNullOrEmpty(MasterSourceId))
        {
            if (_lastNmSnapshot is not null)
                ClearNmReport(keepProfileSelection: true);
            return;
        }
        _ = RunNmAnalysisAsync(null);
    }

    /// <summary>用户选定通道后重算；选项重建期间的选中变化不触发。</summary>
    partial void OnNmSelectedChannelChoiceChanged(NmChannelChoiceVm? value)
    {
        if (_nmApplyingChannelChoices) return;
        if (value is null) return;
        NmChannelHint = "";
        // 兑现被「未选通道」拦下的窗口意图（若没有则为全 trace）。
        var pending = _nmPendingWindow;
        _nmPendingWindow = null;
        _ = RunNmAnalysisAsync(pending);
    }

    /// <summary>
    /// 填充企标选择器（spec §10.1）：列出可用 profile + 标明命中层级。
    /// <para>
    /// 「未选择企标」永远是第一项且永远可选——用户选中某份 profile 后
    /// 必须能退回「只做观测」的状态。
    /// </para>
    /// </summary>
    private void ApplyNmProfileSelector(NmToolSnapshot snapshot)
    {
        // 重建列表会触发 SelectedItem 的变更回调，期间不能让它误触发重分析。
        _nmApplyingProfileChoices = true;
        try
        {
            NmProfileChoices.Clear();
            NmProfileChoices.Add(NmProfileChoiceVm.None);

            foreach (var candidate in snapshot.ProfileCandidates)
            {
                NmProfileChoices.Add(new NmProfileChoiceVm(
                    $"{candidate.Id}（{NmProfileLevelText(candidate.Level)}）",
                    candidate.Path,
                    candidate.StandardId,
                    candidate.Version,
                    NmProfileLevelText(candidate.Level)));
            }

            // 选中项：用户 opt-out 时固定显示「未选择」，不去反查 StandardId——
            // 反查会把用户刚取消的那份 profile 重新选上，界面与操作意图相反。
            NmSelectedProfile = NmProfileOptOut
                ? NmProfileChoiceVm.None
                : NmProfileChoices.FirstOrDefault(c =>
                        c.Path is not null
                        && string.Equals(c.Path, NmExplicitProfilePath, StringComparison.OrdinalIgnoreCase))
                    ?? NmProfileChoices.FirstOrDefault(c =>
                        c.StandardId is not null
                        && string.Equals($"{c.StandardId}@{c.Version}", snapshot.Report.StandardId,
                            StringComparison.Ordinal))
                    ?? NmProfileChoiceVm.None;
        }
        finally
        {
            _nmApplyingProfileChoices = false;
        }

        NmProfileSelectorHint = snapshot.Report.StandardId is null
            ? "未选择企标：仅做观测，不做企标判定"
            : "";

        // 坏文件必须让用户看到：它们不在候选列表里，不说明原因的话
        // 用户会以为软件漏了自己那份 profile，而不是文件本身坏了。
        if (snapshot.FailedProfilePaths.Count > 0)
        {
            NmProfileSelectorHint =
                $"有 {snapshot.FailedProfilePaths.Count} 份企标 profile 无法加载：" +
                string.Join("、", snapshot.FailedProfilePaths.Select(Path.GetFileName)) +
                "（其余候选照常可用）";
        }

        // 候选来源：让用户知道「这份企标是从哪来的」，否则 AppData 与安装目录
        // 各有一份时无法判断当前跑的是哪一份。
        //
        // opt-out 时 Level 是 null（EnumerateOnly 不选中），不能落到「未命中」分支——
        // 用户刚主动选了「未选择」，被告知搜索「未命中」会以为软件出错了。
        var level = snapshot.ProfileLevel;
        NmProfileCandidatesSummary = NmProfileOptOut
            ? snapshot.ProfileCandidates.Count switch
            {
                0 => "",
                1 => "共 1 份可选（当前仅观测，选它即启用企标判定）",
                _ => $"共 {snapshot.ProfileCandidates.Count} 份可选（当前仅观测，选一份即启用企标判定）",
            }
            : snapshot.ProfileCandidates.Count switch
            {
                0 => "",
                1 => $"共 1 份候选（{NmProfileLevelText(level)}）",
                _ => $"共 {snapshot.ProfileCandidates.Count} 份候选，请选择（{NmProfileLevelText(level)}）",
            };

        // 监听能力限制：只有真正选中了 profile 才披露。
        // opt-out 时没有生效的 profile，写这句会谎称正在监听。
        if (!NmProfileOptOut && snapshot.Report.StandardId is not null)
        {
            NmProfileWatcherStatus = NmProfileWatcherLimitText;
        }
    }

    private static string NmProfileLevelText(NmProfileSearchLevel? level) => level switch
    {
        NmProfileSearchLevel.Explicit => "会话显式选择",
        NmProfileSearchLevel.DbcDirectory => "DBC 同目录",
        NmProfileSearchLevel.AppData => "%APPDATA%",
        NmProfileSearchLevel.InstallDirectory => "安装目录",
        _ => "未命中",
    };

    /// <summary>
    /// 当前**实际生效**的 profile 文件所在目录；无 profile 时 null（不监听）。
    /// <para>
    /// <b>必须按「报告实际用了哪份」定位，不能取 <c>Candidates[0]</c></b>：
    /// 安装目录同时有 base 与 OEM 时，候选按路径排序 base 在前，而生效的是 OEM。
    /// 取 [0] 会让 watcher 挂在 <c>profiles/base</c> 上，用户改
    /// <c>profiles/oem/geely-cv@2.0.nmstd.yaml</c> 不触发任何重算——
    /// 而状态文案却写着「仅监听所选 profile 所在目录」，与事实不符。
    /// </para>
    /// <para>
    /// 定位顺序：用户显式选择 → 报告 StandardId 对应的候选 → 唯一候选。
    /// 三者都没有时返回 null（不监听），不做猜测。
    /// </para>
    /// </summary>
    private string? ProfileDirectoryOf(NmToolSnapshot snapshot)
    {
        // opt-out 时没有生效的 profile：不监听任何目录。
        // 不挡这一条的话，「唯一候选」分支会真的启动 watcher——用户没选中任何
        // profile，编辑那份 yaml 却触发重算，与「仅观测」的意图相反。
        if (NmProfileOptOut) return null;

        var path = NmExplicitProfilePath;
        if (string.IsNullOrEmpty(path) && snapshot.Report.StandardId is { } standardId)
        {
            path = snapshot.ProfileCandidates
                .FirstOrDefault(c => string.Equals(c.Id, standardId, StringComparison.Ordinal))
                ?.Path;
        }
        if (string.IsNullOrEmpty(path) && snapshot.ProfileCandidates.Count == 1)
        {
            path = snapshot.ProfileCandidates[0].Path;
        }

        return string.IsNullOrEmpty(path) ? null : Path.GetDirectoryName(path);
    }

    /// <summary>
    /// 构造 watcher 用的依赖链。
    /// <para>
    /// <b>只登记候选文件本身，不登记 <c>extends</c> 边</b>：父文件通常在不同目录
    /// （<c>profiles/base</c>），单个 <see cref="FileSystemWatcher"/> 覆盖不到，
    /// 多目录监听属未完成工作。
    /// </para>
    /// <para>
    /// <b>不能因此谎称「父文件变化会自动重算」</b>：用户在
    /// <see cref="NmProfileWatcherStatus"/> 里看不到任何提示就会以为改了 base
    /// 会自动生效。该限制由 <see cref="NmProfileWatcherLimitText"/> 在
    /// 选中了 profile 时始终显示。
    /// </para>
    /// </summary>
    private static IReadOnlyList<NmProfileDependency> BuildProfileDependencies(NmToolSnapshot snapshot)
        => snapshot.ProfileCandidates
            .Select(c => new NmProfileDependency(c.Id, Array.Empty<string>()))
            .ToArray();

    /// <summary>
    /// 监听能力的已知限制说明（spec §10.1.2 的 <c>extends</c> 链失效尚未接线）。
    /// 选中 profile 时始终显示——静默不提示等于让用户误以为父文件变更会自动生效。
    /// </summary>
    internal const string NmProfileWatcherLimitText =
        "仅监听所选 profile 所在目录；extends 父文件变更不会自动重算";

    /// <summary>
    /// 重建候选列表时抑制选中回调：清空再填充会让 SelectedItem 短暂变成 null，
    /// 若不当心，每次刷新都会触发一次「切换到未选择」的重分析。
    /// </summary>
    private bool _nmApplyingProfileChoices;

    /// <summary>
    /// 切换企标后的重算触发器（spec §10.1「选中后触发重分析」）。
    /// <para>
    /// 默认走 <see cref="RunNmAnalysisAsync"/>；测试替换它来验证「切换确实触发了重算」，
    /// 而不必真的跑一次分析（后者会因测试替身没有 trace 源而抛错并清空面板）。
    /// </para>
    /// </summary>
    internal Action? NmProfileChangeRequested { get; set; }

    partial void OnNmSelectedProfileChanged(NmProfileChoiceVm? value)
    {
        if (_nmApplyingProfileChoices) return;

        // 用户手动切换企标：写入显式选择并重算。缓存 key 含 canonical profile hash，
        // 换 profile 天然失效——不需要手动清缓存。
        var newPath = value?.Path;
        var optingOut = value is null || value.IsNone;

        // 变化判定必须同时看两个状态：从「自动选中的 a@1」切到「未选择」时
        // path 两侧都是 null，只看 path 会判定为「没变化」而不重算，
        // 界面显示「未选择」但报告仍是那份 profile 的结果。
        if (optingOut == NmProfileOptOut
            && string.Equals(newPath, NmExplicitProfilePath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        NmProfileOptOut = optingOut;
        NmExplicitProfilePath = optingOut ? null : newPath;
        if (NmProfileChangeRequested is { } requested) requested();
        else _ = RunNmAnalysisAsync(null);
    }

    /// <summary>
    /// 填充标定面板（spec §10.2）：规则三态表 + 观测 vs 期望 + 数据体检 + 未建模条款。
    /// <para>
    /// 四块都从报告读，不再跑一次分析——面板必须与时间条/事件表基于同一份报告，
    /// 否则用户会看到「表说违规、时间条说没问题」的自相矛盾。
    /// </para>
    /// </summary>
    private void ApplyNmCalibration(NmReport report, NmProfile profile)
    {
        NmCalibrationRows.Clear();
        NmCalibrationGroups.Clear();
        NmCalibrationComparisons.Clear();
        NmDataQualityChecks.Clear();
        NmUnmodeledClauses.Clear();

        // 规则表只在选了企标时有意义：没规则就没有「哪条规则触发」。
        var rules = profile.StandardRules;
        if (rules is { Count: > 0 })
        {
            foreach (var row in NmCalibrationTable.Build(rules, report))
                NmCalibrationRows.Add(row);
        }
        // 展示用分组：13 条预留位检查折叠成一行，触发行不会被淹掉。
        foreach (var group in NmCalibrationTable.Group(NmCalibrationRows))
            NmCalibrationGroups.Add(new NmCalibrationGroupVm(group));
        NmCalibrationSummary = NmCalibrationTable.Summarize(NmCalibrationRows);

        foreach (var comparison in NmCalibrationTable.BuildComparisons(report))
            NmCalibrationComparisons.Add(comparison);

        foreach (var check in NmCalibrationTable.BuildDataQuality(report))
            NmDataQualityChecks.Add(check);

        foreach (var clause in NmCalibrationTable.BuildUnmodeledClauses(report))
            NmUnmodeledClauses.Add(clause);

        NmHasCalibration = NmCalibrationRows.Count > 0
            || NmCalibrationComparisons.Count > 0
            || NmDataQualityChecks.Count > 0
            || NmUnmodeledClauses.Count > 0;
    }

    /// <summary>
    /// spec §9.1：不可用的语义能力才进横幅；全部可用时返回空串（横幅隐藏）。
    /// 只列 NID/CBV/PN/用户数据四类——识别/周期/内容属于基础能力。
    /// </summary>
    internal static string BuildSemanticsBanner(NmReport report)
    {
        var required = new[]
        {
            NmCapability.NidCheck, NmCapability.CbvDecode,
            NmCapability.PnCheck, NmCapability.UserData,
        };
        var unavailable = required
            .Where(cap => !report.Capabilities.Any(c => c.Capability == cap && c.Available))
            .Select(CapabilityShortName)
            .ToArray();

        return unavailable.Length == 0
            ? ""
            : $"语义未配置：{string.Join("/", unavailable)} 不做判定（可在「补全」中提供输入）";
    }

    /// <summary>
    /// 面板状态文案优先级：partial &gt; 无 DBC &gt; DBC 无 NM 配置 &gt; 窗口内无 NM &gt; 计数。
    /// 空态必须陈述事实，不推断睡眠/掉线（spec §9.4）。
    /// </summary>
    internal static string ResolveStatus(NmToolSnapshot snapshot, bool cancelledByUser = true)
    {
        var report = snapshot.Report;
        var profile = snapshot.Profile;
        if (report.IsPartial)
            return cancelledByUser ? "部分结果（分析已取消）" : "部分结果（分析超时）";
        if (report.MissingInputs.Any(m => string.Equals(m.InputKey, "dbc", StringComparison.Ordinal)))
            return "请先加载 DBC（NM 分析需要 DBC 约束）";
        if (report.Messages.Count == 0 && IsDbcWithoutNmConfig(profile))
            return "该 DBC 未包含 NM 配置";
        if (report.Messages.Count == 0)
        {
            if (profile.Source.HasFlag(NmProfileSource.Dbc) && HasGlobalNmAttributes(profile))
                return "DBC 有 NM 全局属性但未标记 NM 报文，请在「补全」中选择报文";
            return "本窗口未发现 NM 帧";
        }
        return report.Events.Count > 500
            ? $"事件 {report.Events.Count} 条（表格最多显示 500 条）"
            : $"事件 {report.Events.Count} 条";
    }

    /// <summary>筛选条件变化时重建显示集合；内存里保留全部事件，切回「全部」无需重算。</summary>
    private void RefreshNmEventRows()
    {
        var filtered = NmEventFilters.Filter(
            _allNmEventRows, NmSelectedEventTypeFilter, NmEventKeyword);
        NmEventRows.Clear();
        foreach (var row in filtered.Take(500))
        {
            NmEventRows.Add(row);
        }
        NmEventFilterSummary = string.Create(CultureInfo.InvariantCulture,
            $"显示 {Math.Min(filtered.Count, 500)} / 共 {_allNmEventRows.Count}");
    }

    partial void OnNmSelectedEventTypeFilterChanged(string value) => RefreshNmEventRows();

    partial void OnNmEventKeywordChanged(string value) => RefreshNmEventRows();

    // ==================================================================
    // 4e-3 子 spec §5.3：证据链接的「回到某条 NM 事件」
    // ==================================================================

    /// <summary>
    /// 按 (T, Type, Subject, EpisodeIndex) 在**当前报告**的事件表中查找并选中。
    /// <para>
    /// 命中全量行还不够：表格绑定的是**筛选后且封顶 500 条**的
    /// <see cref="NmEventRows"/>。目标被筛选隐藏或排在 500 条之外时，
    /// 只设 <see cref="NmSelectedEvent"/> 用户也看不见——「选中了但什么都没发生」。
    /// 复用 UDS 侧 <c>RevealTransaction</c> 的策略：先清事件筛选，再选中。
    /// </para>
    /// <para>
    /// 清筛选是显式副作用：成功时 <paramref name="message"/> 带提示，
    /// 不能静默丢掉用户的筛选上下文。失败时它是原因。
    /// </para>
    /// </summary>
    bool INmPanelNavigator.TrySelectEvent(NmSelected selected, out string? message)
    {
        ArgumentNullException.ThrowIfNull(selected);
        message = null;

        if (!NmHasReport || _allNmEventRows.Count == 0)
        {
            message = "当前窗口没有 NM 分析结果，请先分析 NM";
            return false;
        }

        // 时间用微秒级容差比较：T 是 double 秒，序列化/重算后可能有舍入。
        const double tolerance = 1e-6;
        var row = _allNmEventRows.FirstOrDefault(r =>
            Math.Abs(r.T - selected.T) <= tolerance
            && string.Equals(r.Type, selected.Type, StringComparison.Ordinal)
            && string.Equals(r.Subject, selected.Subject, StringComparison.Ordinal)
            && r.EpisodeIndex == selected.EpisodeIndex);

        if (row is null)
        {
            message = "该事件已不在当前 NM 分析结果中（源或配置已变化）";
            return false;
        }

        var clearedFilter = false;
        if (!NmEventRows.Contains(row))
        {
            // 先确认「清掉筛选后目标确实能显示」再动用户状态（审查 MEDIUM）：
            // 目标排在 500 条上限之外时，清筛选只是白丢用户的筛选上下文，
            // 随后仍会失败——这与「清筛选是显式副作用」的约定相反。
            var visibleAfterClearing = NmEventFilters
                .Filter(_allNmEventRows, NmEventFilters.All, keyword: "")
                .Take(500)
                .Contains(row);
            if (!visibleAfterClearing)
            {
                message = "该事件排在事件表 500 条上限之外，当前筛选未被清除；请缩小分析范围后重试";
                return false;
            }

            NmSelectedEventTypeFilter = NmEventTypeFilters[0];   // 「全部」
            NmEventKeyword = "";
            RefreshNmEventRows();
            clearedFilter = true;
        }

        RightPanelSelectedIndex = NmPanelTabIndex;
        NmSelectedEvent = row;
        message = clearedFilter ? "为定位该事件，已清除事件筛选" : null;
        return true;
    }

    /// <summary>profile 是否带任何全局 NM 时序属性（自动补全的前置条件）。</summary>
    internal static bool HasGlobalNmAttributes(NmProfile profile)
        => profile.Timings.CycleMs is not null
           || profile.Timings.TimeoutMs is not null
           || profile.Timings.RepeatMessageMs is not null
           || profile.Timings.WaitBusSleepMs is not null
           || profile.Timings.ImmediateCycleMs is not null
           || profile.Timings.ImmediateCount is not null;

    /// <summary>
    /// DBC 完全没有 NM 属性：无全局时序、无报文标记、无节点 NM 属性。
    /// 此时不猜 ID 区间（spec §9.4）。
    /// </summary>
    internal static bool IsDbcWithoutNmConfig(NmProfile profile)
        => profile.Source.HasFlag(NmProfileSource.Dbc)
           && !HasGlobalNmAttributes(profile)
           && !profile.Messages.Any(m => m.IsNm
               || m.Reasons.Any(r => !string.Equals(r, "UserSelected", StringComparison.Ordinal)))
           && !profile.Nodes.Any(n => n.IsNmNode
               || n.StationAddress is not null
               || n.NodeIdentifier is not null);

    /// <summary>
    /// spec §9.4：IdentifyMessages 缺项且有全局 NM 属性 → 自动打开补全。
    /// partial 报告与非 DBC 场景不触发。
    /// </summary>
    internal static bool ShouldAutoOpenNmWizard(NmToolSnapshot snapshot)
        => !snapshot.Report.IsPartial
           && !snapshot.Report.MissingInputs.Any(m =>
               string.Equals(m.InputKey, "dbc", StringComparison.Ordinal))
           && snapshot.Report.MissingInputs.Any(m =>
               string.Equals(m.InputKey, "nm_message_selection", StringComparison.Ordinal))
           && HasGlobalNmAttributes(snapshot.Profile);

    /// <summary>按 dbc_hash 去重：同一份 DBC 本次会话只自动弹一次。</summary>
    internal bool ClaimNmWizardAutoOpen(string? dbcHash)
    {
        if (string.IsNullOrWhiteSpace(dbcHash)
            || string.Equals(dbcHash, "none", StringComparison.OrdinalIgnoreCase)
            || string.Equals(dbcHash, "unreadable", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        // "inline"（内存 DBC）也应参与去重：本次会话只自动弹一次。
        return _nmAutoWizardShown.Add(dbcHash);
    }

    private async Task TryAutoOpenNmWizardAsync(NmToolSnapshot snapshot)
    {
        if (!ShouldAutoOpenNmWizard(snapshot)) return;
        if (!ClaimNmWizardAutoOpen(snapshot.DbcHash)) return;
        try
        {
            await ShowNmWizardAsync(snapshot);
        }
        catch (Exception ex)
        {
            // 弹窗失败时回滚去重键：用户可能手动重试，或修好环境后再次分析。
            if (!string.IsNullOrEmpty(snapshot.DbcHash)) _nmAutoWizardShown.Remove(snapshot.DbcHash);
            // 自动弹窗失败不能静默：面板必须给出原因，用户仍可手动点「补全」。
            NmStatus = "自动打开补全失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private Task AnalyzeNmFullAsync()
    {
        // 显式「分析全部」覆盖之前被拦下的窗口意图。
        _nmPendingWindow = null;
        return RunNmAnalysisAsync(null);
    }

    /// <summary>展开/收起一个规则组（同质规则折叠后逐条查看）。</summary>
    [RelayCommand]
    private static void ToggleNmCalibrationGroup(NmCalibrationGroupVm? group)
    {
        if (group is null) return;
        group.IsExpanded = !group.IsExpanded;
    }

    [RelayCommand]
    private Task AnalyzeNmWindowAsync()
    {
        var viewports = ChartViewModel.CaptureViewports();
        var vp = viewports.Count > 0 ? viewports[0] : null;
        (double Start, double End)? window = vp is null ? null : (vp.XMin, vp.XMax);
        // 只有显式分析命令记录窗口意图：profile 切换等后台重算不得覆盖它。
        _nmPendingWindow = window;
        return RunNmAnalysisAsync(window);
    }

    /// <summary>
    /// DBC 载入后是否需要重算 NM：有报告（旧 DBC 的结论失效）或分析在途
    /// （在途分析捕获的是旧 DBC；会话恢复时 trace 先到、DBC 后到就是这条路径）。
    /// </summary>
    internal bool ShouldRerunNmOnDbcLoaded => NmHasReport || NmIsAnalyzing;

    /// <summary>
    /// 面板缓存的报告是否仍适用于当前选择：换了 trace source 或通道后必须重新取快照，
    /// 不能把旧 source / 旧通道的报告当成当前结果导出或交给 AI。
    /// </summary>
    internal static bool IsNmSnapshotApplicable(
        NmToolSnapshot? snapshot, string masterSourceId, ushort? selectedChannel)
        => snapshot is not null
           && (string.IsNullOrEmpty(masterSourceId)
               || (string.Equals(snapshot.SourceId, masterSourceId, StringComparison.Ordinal)
                   && snapshot.Channel == selectedChannel));

    /// <summary>导出 NM 报告：按用户选择的 Filter/扩展名写 Markdown 或 CSV。</summary>
    [RelayCommand]
    private async Task ExportNmReportAsync()
    {
        const string markdownExt = ".md";
        const string csvExt = ".csv";
        // 导出不经过 RunNmAnalysisAsync：先按当前 master 刷新通道状态，
        // 否则换源后会用旧源的通道号/可见性判断（可能静默导出空报告）。
        RefreshNmChannelChoices();
        // 多通道未选通道时没有可导出的报告：给可操作引导，不弹保存对话框。
        if (NmHasMultipleChannels && NmSelectedChannelChoice is null)
        {
            NmStatus = NmChannelHint;
            return;
        }
        var owner = System.Windows.Application.Current?.MainWindow;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "Markdown (*.md)|*.md|CSV (*.csv)|*.csv",
            FileName = "nm-report.md",
            DefaultExt = markdownExt,
            // 扩展名由下面的 FilterIndex 逻辑补齐；不要让系统一律补 .md。
            AddExtension = false,
        };
        var chosen = owner is null ? dlg.ShowDialog() : dlg.ShowDialog(owner);
        if (chosen != true) return;

        // FilterIndex=2（CSV）或用户手输了 .csv 都按 CSV 导出，否则 Markdown。
        var isCsv = dlg.FilterIndex == 2 ||
            dlg.FileName.EndsWith(csvExt, StringComparison.OrdinalIgnoreCase);
        var path = dlg.FileName;
        if (isCsv && path.EndsWith(markdownExt, StringComparison.OrdinalIgnoreCase))
        {
            // 用户选了 CSV 但文件名仍带 .md：改写扩展名，避免 CSV 正文写进 .md 文件。
            path = Path.ChangeExtension(path, csvExt);
        }
        else if (!Path.HasExtension(path))
        {
            path += isCsv ? csvExt : markdownExt;
        }

        // 扩展名改写后的最终路径没有经过 SaveFileDialog 的覆盖确认，必须再确认一次，
        // 否则会静默覆盖已有的 .csv/.md。
        if (!ConfirmNmExportOverwrite(path, dlg.FileName, owner)) return;

        // spec §9.3：导出前一次对话框询问 是/否/取消（是=脱敏，否=原样，取消=中止）；
        // 不再做会话级“只问一次”，每次导出都让用户明确选择。
        const string exportPrompt =
            "导出内容包含 DBC 路径、节点名与事件详情。\n\n" +
            "是：脱敏导出（节点名 → NODE_1..，DBC 报文名 → MSG_<CAN ID>，保留 CAN ID 与数字）\n" +
            "否：原样导出（包含真实节点/报文名）\n" +
            "取消：不导出";
        var answer = owner is null
            ? System.Windows.MessageBox.Show(exportPrompt, "导出选项",
                System.Windows.MessageBoxButton.YesNoCancel, System.Windows.MessageBoxImage.Question)
            : System.Windows.MessageBox.Show(owner, exportPrompt, "导出选项",
                System.Windows.MessageBoxButton.YesNoCancel, System.Windows.MessageBoxImage.Question);
        // 只接受明确的“是/否”；关闭窗口（None）与取消都视为中止，避免误按原样导出。
        if (answer is not (System.Windows.MessageBoxResult.Yes or System.Windows.MessageBoxResult.No))
            return;
        var redact = answer == System.Windows.MessageBoxResult.Yes;

        try
        {
            // 导出面板正在显示的那份报告；面板从未成功分析时才现取快照。
            // 不等待 _nmCts：即使面板分析被取消，导出本身仍应完成。
            // partial 报告也会原样进入导出（spec §9.4 保留部分结果）。
            var selectedChannel = NmSelectedChannelChoice?.Channel;
            var snapshot = _lastNmSnapshot;
            // 换 trace / 换通道后 _lastNmSnapshot 不再适用：
            // 不能把旧 source 或旧通道的报告导出成当前选择的结果。
            if (!IsNmSnapshotApplicable(snapshot, MasterSourceId, selectedChannel))
                snapshot = null;
            snapshot ??= await _chatToolContext!.GetNmSnapshotAsync(
                new NmToolQuery(Channel: selectedChannel), CancellationToken.None);
            var text = isCsv
                ? NmReportWriter.WriteCsv(snapshot.Report, redact)
                : NmReportWriter.WriteMarkdown(snapshot, redact);
            await File.WriteAllTextAsync(path, text, Encoding.UTF8);
            NmStatus = (redact ? "已脱敏导出：" : "已导出：") + path;
        }
        catch (Exception ex)
        {
            // 导出失败（无 trace、无写权限等）必须在面板上可见，禁止静默吞掉。
            NmStatus = "导出失败：" + ex.Message;
        }
    }

    /// <summary>扩展名改写后目标文件可能已存在；SaveFileDialog 没有为这个新路径确认过。</summary>
    private static bool ConfirmNmExportOverwrite(
        string path, string dialogPath, System.Windows.Window? owner)
    {
        if (string.Equals(path, dialogPath, StringComparison.OrdinalIgnoreCase)) return true;
        if (!File.Exists(path)) return true;
        const string prompt = "目标文件已存在，是否覆盖？\n\n";
        var answer = owner is null
            ? System.Windows.MessageBox.Show(prompt + path, "覆盖确认",
                System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning)
            : System.Windows.MessageBox.Show(owner, prompt + path, "覆盖确认",
                System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning);
        return answer == System.Windows.MessageBoxResult.Yes;
    }

    /// <summary>打开 M1 补全对话框；关闭后清缓存并重算面板，让 sidecar 生效。</summary>
    [RelayCommand]
    private async Task OpenNmWizardAsync()
    {
        // 补全不经过 RunNmAnalysisAsync：先按当前 master 刷新通道状态，
        // 避免换源后沿用旧源的可见性/通道号判断。
        RefreshNmChannelChoices();
        // 多通道未选通道时无法确定补全针对哪一份报文集合：给可操作引导。
        if (NmHasMultipleChannels && NmSelectedChannelChoice is null)
        {
            NmStatus = NmChannelHint;
            return;
        }
        try
        {
            var snapshot = await _chatToolContext!.GetNmSnapshotAsync(
                new NmToolQuery(Channel: NmSelectedChannelChoice?.Channel), CancellationToken.None);
            await ShowNmWizardAsync(snapshot);
        }
        catch (Exception ex)
        {
            // 取快照失败（无 trace）或建窗失败都必须在面板上可见。
            NmStatus = "打开补全失败：" + ex.Message;
        }
    }

    /// <summary>
    /// 创建并显示补全对话框；关闭后清缓存并重算面板。
    /// 手动按钮与 §9.4 自动弹窗共用这一条路径。
    /// </summary>
    private async Task ShowNmWizardAsync(NmToolSnapshot snapshot)
    {
        // 注入当前 DBC：试算需要信号解码与 DLC 口径，不能只靠 DbcPath 懒解析
        // （路径不可读或已换文件时试算会静默降级）。
        var vm = new NmInputWizardViewModel(snapshot, _dbcService.Current);
        var window = new Views.NmInputWizardWindow(vm)
        {
            Owner = System.Windows.Application.Current?.MainWindow,
        };
        window.ShowDialog();
        // 用户可能在对话框里保存了 sidecar；无论是否保存都重算，
        // 保证面板展示的是当前输入下的结果。
        InvalidateNmCache();
        await RunNmAnalysisAsync(null);
    }

    /// <summary>取消面板分析；只取消 NM 通道，不影响聊天请求。</summary>
    [RelayCommand]
    private void CancelNmAnalysis()
    {
        _nmCancelledByUser = true;
        _nmCts?.Cancel();
    }

    [RelayCommand]
    private void SeekToNmEvent(NmEventRowVm? row)
    {
        if (row is not null) SeekToMoment(row.T);
    }

    [RelayCommand]
    private void SeekToNmTime(double t) => SeekToMoment(t);

    /// <summary>
    /// 把「这一刻」带到用户眼前。回放已废除，<c>_masterService.Seek</c> 只改一个
    /// 没有任何 UI 消费的时间戳——用户点了完全没感知。真正可见的定位机制是
    /// 绿色锚点：移动所有图表竖线、重算监视列表「最新值」与「蓝色 Δ」。
    /// 状态行如实说明发生了什么，避免再次出现“点了没反应”。
    /// </summary>
    private void SeekToMoment(double t)
    {
        _masterService?.Seek(t);
        RefreshAtAnchor(t);
        NmSeekStatus = string.Create(CultureInfo.InvariantCulture,
            $"已把绿色锚点移到 {t:F2}s（图表竖线与监视列表「最新值」会跟随该时刻）");
    }

    /// <summary>
    /// 可空版本：标定面板的规则行绑 <c>FirstEvidenceTime</c>（<c>double?</c>）。
    /// <para>
    /// 无证据时刻时参数为 null，命令直接不跳——与「Cursor 保持箭头」一致，
    /// 不会把「没证据」呈现成「跳到 0 秒」。
    /// </para>
    /// </summary>
    [RelayCommand]
    private void SeekToNmTimeOrIgnore(double? t)
    {
        // 标定规则行的「触发」也是定位入口：必须与原因段/事件行走同一条可见路径，
        // 否则又是「看起来能点、点了没反应」。
        if (t is { } seconds) SeekToMoment(seconds);
    }

    /// <summary>
    /// 时间条准星：设计坐标（0..1000）→ 当前窗口秒数文案。
    /// 报告窗口未知时不启动准星，避免显示凭空推算的时间。
    /// </summary>
    internal void SetNmHoverDesignX(double designX)
    {
        if (_nmWindowEnd <= _nmWindowStart) return;

        var t = _nmWindowStart
                + Math.Clamp(designX, 0, NmTimelineWidth) / NmTimelineWidth
                * (_nmWindowEnd - _nmWindowStart);
        NmHoverTimeText = string.Create(CultureInfo.InvariantCulture, $"{t:F2}s");
        NmHoverActive = true;
    }

    internal void ClearNmHoverTime()
    {
        NmHoverActive = false;
        NmHoverTimeText = "";
    }

    /// <summary>
    /// 活动段 hover 信息卡文案：阶段、报文/整网行、起止与持续时长，以及**证据等级**。
    /// 只描述数据事实，不推断节点状态。
    /// <para>
    /// 证据走独立属性 <see cref="NmHoverEvidence"/>，<b>不挤占</b>
    /// <see cref="NmHoverHint"/>——后者是「点击把绿色锚点移到 X」的操作提示，两者是不同信息。
    /// </para>
    /// <para>
    /// <paramref name="evidence"/> 为空时不显示证据（事件标记复用同一张卡时不传证据）。
    /// 「窗口截断」是<b>后缀拼接</b>而非替换——它与证据等级正交（spec §7.5.2.1）。
    /// </para>
    /// </summary>
    internal void SetNmSegmentHover(
        string kind, string rowLabel, double start, double end,
        string evidence = "", bool isWindowTruncated = false,
        string durationText = "", string detail = "")
    {
        // 原因段现在按取值着色（reason:N），未观测区间是 reason_uncertain:N，
        // 三者都必须走原因卡片分支。
        var isReason = NmTimelineKinds.IsReasonKind(kind);
        var isPhase = NmTimelineKinds.IsSilencePhaseKind(kind);
        var isUncertain = kind.StartsWith(NmTimelineKinds.ReasonUncertainPrefix,
            StringComparison.Ordinal);
        var who = string.IsNullOrEmpty(rowLabel) ? "" : " · " + rowLabel;
        NmHoverKind = kind;
        // 原因行标签本身已以「原因」开头，再加 kind 前缀会得到「原因 · 原因 X」。
        // 未观测带与确认段同属一行，标题必须点明当前悬停的是哪一段。
        NmHoverTitle = isReason
            ? string.IsNullOrEmpty(rowLabel)
                ? NmTimelineText.SegmentKind(kind)
                : isUncertain ? rowLabel + "（未观测区间）" : rowLabel
            : isPhase
                ? NmTimelineText.SegmentKind(kind) + "（推断）" + who
                : NmTimelineText.SegmentKind(kind) + who;
        var duration = isReason && durationText.Length > 0
            ? durationText
            : string.Create(CultureInfo.InvariantCulture, $"{Math.Max(end - start, 0):F2}s");
        // 原因段的时长文案自带语义（≥ / 观测区间 / 仅 1 帧 / 无法确认），
        // 前面再加「持续」会变成「持续 观测区间 7.1s」这种双重措辞。
        NmHoverRange = isReason
            ? string.Create(CultureInfo.InvariantCulture, $"{start:F2}s – {end:F2}s · {duration}")
            : string.Create(CultureInfo.InvariantCulture, $"{start:F2}s – {end:F2}s · 持续 {duration}");
        // spec §7.5.1.3：normal 段的终点是观测到的末帧，不代表完整 NOS 生命周期，
        // 提示里必须写明，否则用户会以为「常规操作」覆盖了整个 NOS。
        // 回放已废除：点击的可见效果是绿色锚点（图表竖线 + 监视列表最新值），
        // 提示必须如实描述，不能写一个用户看不到的“跳转”。
        var clickHint = string.Create(CultureInfo.InvariantCulture, $"点击把绿色锚点移到 {start:F2}s");
        NmHoverHint = (isReason || isPhase) && detail.Length > 0
            ? detail + "；" + clickHint
            : string.Equals(kind, NmTimelineKinds.Normal, StringComparison.Ordinal)
                ? "观测至最后一帧；" + clickHint
                : clickHint;

        var evidenceText = NmTimelineText.SegmentEvidence(evidence, kind);
        NmHoverEvidence = isWindowTruncated
            ? string.IsNullOrEmpty(evidenceText) ? "窗口截断" : evidenceText + "，窗口截断"
            : evidenceText;
    }

    internal void ClearNmSegmentHover()
    {
        NmHoverKind = "";
        NmHoverTitle = "";
        NmHoverRange = "";
        NmHoverHint = "";
        NmHoverEvidence = "";
    }

    /// <summary>
    /// 事件标记 hover：与活动段共用同一张信息卡（此前只有 400ms 延迟的系统 ToolTip）。
    /// 卡片显示事件类型 + 所在行、时刻、事件详情；点击标记可 seek。
    /// </summary>
    internal void SetNmMarkerHover(string kind, string rowLabel, double t,
        string typeLabel, string detail)
    {
        // 标记没有「段证据」这回事：不清会把上一段的「实测（NMSts）」留在卡片上，
        // 而 View 侧切到标记时先清 _nmHoveredSegment 再调本方法，
        // 段离开时的清理被 ReferenceEquals 守卫吃掉，只能在这里复位。
        NmHoverEvidence = "";
        NmHoverKind = kind;
        NmHoverTitle = string.IsNullOrEmpty(rowLabel)
            ? typeLabel
            : $"{typeLabel} · {rowLabel}";
        NmHoverRange = string.Create(CultureInfo.InvariantCulture, $"{t:F2}s");
        NmHoverHint = string.IsNullOrEmpty(detail) ? "点击把绿色锚点移到该时刻" : detail;
    }

    private bool CanInterpretNmEvent() => NmSelectedEvent is not null;

    /// <summary>
    /// spec §9.1「在 AI 中解读选中事件」：构造真实 <see cref="NmSelected"/> 快照并
    /// 预填聊天输入框，不自动发送（4e-3 子 spec §4.2）。
    /// <para>
    /// 快照带 (T, Type, Subject, EpisodeIndex)，证据链接据此回到同一条事件。
    /// 没有可用的报告快照时退回纯文本预填——用户仍能得到问题，只是没有可回跳的锚点。
    /// </para>
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanInterpretNmEvent))]
    private void InterpretNmEventInAi()
    {
        if (NmSelectedEvent is not { } row) return;
        if (_ai is null || _lastNmSnapshot is null)
        {
            // 没有报告快照（理论上 CanExecute 已有报告）时仍预填文本，
            // 但不构造假证据——与「总结」同款处理。
            if (_ai is not null)
                SendNmPromptToChat(BuildNmEventAiPrompt(row, NmIsPartial),
                    "已填入事件解读问题，按发送开始解读");
            return;
        }

        var evidence = HandoffCoordinator.CreateEvidence(
            HandoffOrigin.Nm,
            _lastNmSnapshot.SourceId,
            resourceFingerprint: _lastNmSnapshot.DbcHash,
            channelHandle: _lastNmSnapshot.Channel,
            range: new TimeRange(
                (ulong)Math.Round(row.T * 1_000_000.0),
                (ulong)Math.Round(row.T * 1_000_000.0)),
            new NmSelected(row.T, row.Type, row.Subject, row.EpisodeIndex),
            resources: _lastNmSnapshot.DbcPath is { } p
                ? new[] { new ResourceRef("dbc", p, _lastNmSnapshot.DbcHash) }
                : Array.Empty<ResourceRef>(),
            anchor: null);   // NM 没有帧坐标（子 spec §6.4）

        _ai.AcceptChatHandoff(evidence,
            BuildNmEventAiPrompt(row, NmIsPartial),
            "已填入事件解读问题，按发送开始解读");
        RightPanelSelectedIndex = ChatPanelTabIndex;
    }

    private bool CanSummarizeNm() => NmHasReport;

    /// <summary>
    /// 「让 AI 总结本次分析」：把整份报告交给 AI 汇总并给排查建议。
    /// 与单条事件解读走同一条跳转路径，同样不自动发送。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSummarizeNm))]
    private void SummarizeNmInAi()
    {
        // CanExecute 已保证有报告；快照与报告由 ApplyNmReport 一起设置。
        if (_lastNmSnapshot is null) return;
        SendNmPromptToChat(
            BuildNmSummaryAiPrompt(_lastNmSnapshot),
            "已填入 NM 总结问题，按发送开始分析");
    }

    /// <summary>
    /// 把 NM 面板生成的问题送进聊天输入框，并完成可见的跳转反馈：
    /// 切到 AI 对话页 + 提示条 + 请求聚焦输入框。
    /// 之前只写 ChatInput——用户在「网络管理」页看不到任何变化，误以为按钮无效。
    /// </summary>
    private void SendNmPromptToChat(string prompt, string hint)
    {
        PrefillChatInput(prompt);
        ChatPrefillHint = hint;
        RightPanelSelectedIndex = ChatPanelTabIndex;
        // 聚焦票据随对话迁入单例 VM，由它统一发（两个宿主都会收到）。
        RequestChatInputFocus();
    }

    /// <summary>warn 级 finding 数：Tab 徽标只统计需要用户关注的问题，info 不计。</summary>
    internal static int CountWarnFindings(NmReport report)
        => report.Findings.Count(f => string.Equals(f.Severity, "warn", StringComparison.Ordinal));

    /// <summary>
    /// NM 分析的总结提示词。面板可能只分析了某个窗口/通道，AI 重新取数时
    /// 必须用同一组参数，否则会出现「面板看的是窗口 A，AI 总结的是全 trace」。
    /// 结构固定为事实/异常/不可知/排查建议四段（spec §8.2 M1 口径）。
    /// </summary>
    internal static string BuildNmSummaryAiPrompt(NmToolSnapshot snapshot)
    {
        var report = snapshot.Report;
        var channel = snapshot.Channel is null
            // 不能写 "未指定"：模型可能把字面量传给整型 schema，白耗一轮工具调用。
            ? "未指定（省略该参数）"
            : snapshot.Channel.Value.ToString(CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        sb.AppendLine("请总结这次 NM（网络管理）分析。先调用 get_nm_overview 获取完整数据，");
        sb.AppendLine("需要细节时再调 get_nm_events，然后按以下结构回答：");
        sb.AppendLine("1. 实测事实：episode 数量、各 NM 报文的周期与配置是否一致、有无静默/掉线/报文缺失");
        sb.AppendLine("2. 异常与证据：列出每条 finding 与关键事件的时间点及含义");
        sb.AppendLine("3. 不可知项：明确说明哪些结论因缺少配置或不可观测而无法得出");
        sb.AppendLine("4. 排查建议：按优先级给出下一步该看什么");
        sb.AppendLine("所有时间引用工具输出的 *_label；不要臆造节点内部状态或睡眠结论。");
        // 面板“所见”必须等于 AI“所总结”：把报告参数原样交给 AI，禁止它换范围重算。
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"面板当前报告的范围：source_id={snapshot.SourceId}，channel={channel}，"
            + $"窗口 {report.Window.Start:F3}s – {report.Window.End:F3}s（window_ref={report.Window.WindowRef}）。");
        sb.AppendLine("调用 get_nm_overview / get_nm_events 必须使用上述 source_id、channel 与 t_start/t_end，不要改用其它范围。");
        if (report.IsPartial)
            sb.AppendLine("注意：当前是部分结果（分析已取消或超时），结论必须标注不完整性。");
        return sb.ToString().TrimEnd();
    }

    /// <summary>把选中事件格式化为 AI 可读的结构化提示（纯函数，便于单测）。</summary>
    internal static string BuildNmEventAiPrompt(NmEventRowVm row, bool isPartial)
    {
        // spec §11：发给 LLM 的详情必须走与 get_nm_events 相同的脱敏边界，
        // 面板本地展示的原文不能直接进入提示（byte_change 等含原始字节值）。
        var detail = NmEventPrivacy.RedactDetail(row.Type, row.Detail);
        var sb = new StringBuilder();
        sb.AppendLine("请解读这条 NM 事件。只依据下列数据，明确区分实测事实/推断/不可知，不要臆造节点状态：");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- 时间: {row.TimeText}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- 报文 ID: {row.CanIdHex ?? "—"}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- 对象: {row.Subject}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- 类型: {row.Type}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- 详情: {detail}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- 证据级别: {row.EvidenceKind}");
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"- 结果状态: {(isPartial ? "部分结果（分析已取消）" : "完整")}");
        return sb.ToString().TrimEnd();
    }
}
