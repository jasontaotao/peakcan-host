using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.Core.Analysis.Uds;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Uds.Database;
using PeakCan.HIL.Core;

namespace PeakCan.Host.App.ViewModels.Uds;

/// <summary>
/// 日志分析页的 ViewModel。职责边界：文件选择、地址输入、触发分析、展示不可变报告、
/// 导出与 AI Handoff。所有分析逻辑在 Core；这里不解析报文、不碰硬件。
/// <para>
/// 重新分析开始时旧报告立即置空（D11）：分析失败时绝不能让上一份报告继续显示，
/// 否则用户会把两次分析的结果混在一起。
/// </para>
/// </summary>
public sealed partial class UdsLogAnalysisViewModel : ObservableObject, IUdsOfflineLiveSourceProvider
{
    private const string TraceFilter = "ASC/BLF (*.asc;*.blf)|*.asc;*.blf|所有文件 (*.*)|*.*";

    private readonly IUdsOfflineTraceLoader _loader;
    private readonly UdsOfflineAnalyzer _analyzer;
    // 4e-3：Handoff 直投单例对话 VM，不再经 TraceViewer 窗口/适配层。
    private readonly AiConversationViewModel _aiConversation;
    private readonly IFileDialogService _dialogs;
    private readonly IUdsExportPrompt _exportPrompt;
    private readonly DidDatabase _dids;
    private readonly RoutineDatabase _routines;
    private readonly OdxImportViewModel _odxImport;
    private CancellationTokenSource? _cts;
    // 运行代号：被新分析/关窗取代的旧任务不得再写 Report/Status/IsBusy。
    private int _analysisGeneration;

    // 从在线配置继承来的地址快照。只有当前输入框仍等于它（= 用户没改过）时，
    // 在线配置的变更才会同步过来——否则会冲掉用户为另一台 ECU 手输的地址。
    private (string RequestId, string ResponseId, string FunctionalId, bool IsExtended)? _inheritedAddress;

    /// <summary>
    /// 4e-3：把目标视图带到用户面前（属性注入）。
    /// <para>
    /// <b>不能进 ctor</b>：生产实现是 <c>AppShell</c>，而 AppShell 工厂要解析本 VM——
    /// ctor 注入会形成
    /// <c>AppShell → AppShellViewModel → UdsViewModel → UdsLogAnalysisViewModel → AppShell</c>
    /// 构造循环。组合根在构造完 shell 后回设（<c>WindowAndHostedServicesFlow</c>）。
    /// 测试路径可为 null：需要验证呈现调用的用例直接赋 fake。
    /// </para>
    /// </summary>
    internal IViewPresenter? Presenter { get; set; }

    /// <summary>
    /// 来源版本解析（SourceId → Revision）。由壳在接线时回填；
    /// 未接线时 Handoff 证据的 SourceRevision 为 0，保持旧测试路径兼容。
    /// </summary>
    internal Func<string, long>? SourceRevisionProvider { get; set; }

    // 分析进行中被推迟的地址同步；分析结束补上，避免这次更新永久丢失。
    private PeakCan.Host.App.Services.Uds.UdsTransportSettings? _pendingAddressSync;

    /// <param name="settings">
    /// 可选的通讯参数存储：用它初始化地址输入框，并订阅变更。用户的痛点是
    /// 「每次分析要手敲地址」——在线页配过的地址这里应该直接继承。
    /// </param>
    public UdsLogAnalysisViewModel(
        IUdsOfflineTraceLoader loader,
        UdsOfflineAnalyzer analyzer,
        AiConversationViewModel aiConversation,
        IFileDialogService dialogs,
        IUdsExportPrompt exportPrompt,
        DidDatabase dids,
        RoutineDatabase routines,
        OdxImportViewModel odxImport,
        PeakCan.Host.App.Services.Uds.UdsTransportSettingsStore? settings = null)
    {
        _loader = loader ?? throw new ArgumentNullException(nameof(loader));
        _analyzer = analyzer ?? throw new ArgumentNullException(nameof(analyzer));
        _aiConversation = aiConversation ?? throw new ArgumentNullException(nameof(aiConversation));
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
        _exportPrompt = exportPrompt ?? throw new ArgumentNullException(nameof(exportPrompt));
        _dids = dids ?? throw new ArgumentNullException(nameof(dids));
        _routines = routines ?? throw new ArgumentNullException(nameof(routines));
        _odxImport = odxImport ?? throw new ArgumentNullException(nameof(odxImport));
        Evidence = new UdsEvidenceReviewViewModel(_dialogs, _loader, _analyzer, SnapshotDiagnostics, EngineVersion());

        if (settings is not null)
        {
            // 用持久化配置初始化地址（覆盖字段初始化器里的 "7E0"/"7E8"）。
            ApplyAddressFromSettings(settings.Current);
            // 记住「继承来的值」：只有用户没改过时才跟着在线配置走。
            _inheritedAddress = (RequestIdText, ResponseIdText, FunctionalIdText, IsExtended);

            settings.Changed += saved =>
            {
                // 用户在离线页改过地址 → 他在分析另一台 ECU，不能被在线配置覆盖。
                var current = (RequestIdText, ResponseIdText, FunctionalIdText, IsExtended);
                if (current != _inheritedAddress)
                {
                    // 但继承基线要更新：用户之后点「重新载入」类操作时用的是新值。
                    _inheritedAddress = FormatAddress(saved);
                    return;
                }

                // 分析进行中不同步：换地址会让当前报告与输入框对不上。
                // 记下待同步，分析结束时补上（否则这次更新永久丢失）。
                if (IsBusy)
                {
                    _pendingAddressSync = saved;
                    return;
                }

                ApplyAddressFromSettings(saved);
                _inheritedAddress = FormatAddress(saved);
            };

            // 分析结束后补上被推迟的同步。
            PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(IsBusy) || IsBusy) return;
                if (_pendingAddressSync is not { } pending) return;
                _pendingAddressSync = null;

                var current = (RequestIdText, ResponseIdText, FunctionalIdText, IsExtended);
                if (current != _inheritedAddress) return; // 用户期间改过，尊重用户

                ApplyAddressFromSettings(pending);
                _inheritedAddress = FormatAddress(pending);
            };
        }

        // 离线页看不到在线输出日志，ODX 导入结果必须在这里单独可见。
        _odxImport.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(OdxImportViewModel.LastStatus) or nameof(OdxImportViewModel.HasSuccessfulImport))
            {
                OnPropertyChanged(nameof(OdxStatusSummary));
                OnPropertyChanged(nameof(OdxReloadHint));
            }
        };
    }

    [ObservableProperty] private string? _filePath;
    [ObservableProperty] private string _requestIdText = "7E0";

    /// <summary>事务详情方向：false = 右侧并排（默认），true = 表格下方上下排列。</summary>
    [ObservableProperty] private bool _isDetailsVertical;

    public string DetailsOrientationAction => IsDetailsVertical ? "详情改为并排" : "详情改为上下";

    partial void OnIsDetailsVerticalChanged(bool value)
        => OnPropertyChanged(nameof(DetailsOrientationAction));

    [RelayCommand]
    private void ToggleDetailsOrientation() => IsDetailsVertical = !IsDetailsVertical;

    public string OfflineHeaderText
    {
        get
        {
            var file = string.IsNullOrWhiteSpace(FilePath) ? "未选择文件" : Path.GetFileName(FilePath);
            var channel = string.IsNullOrWhiteSpace(ChannelText) ? "未选择通道" : $"日志通道 {ChannelText}";
            return $"UDS 日志 · 离线只读 · {file} · {channel}";
        }
    }

    partial void OnFilePathChanged(string? value) => OnPropertyChanged(nameof(OfflineHeaderText));

    partial void OnChannelTextChanged(string value) => OnPropertyChanged(nameof(OfflineHeaderText));
    [ObservableProperty] private string _responseIdText = "7E8";
    /// <summary>
    /// 功能寻址（广播）CAN ID，如 <c>7DF</c>。留空 = 这份日志不按功能寻址解析。
    /// <para>
    /// <b>不配的代价：</b>测试仪用功能寻址发出的请求会被当背景流量丢掉，
    /// 而 ECU 的响应因为 ID 匹配被收下——报告里凭空多出「孤立响应」，且说不清来源。
    /// </para>
    /// </summary>
    [ObservableProperty] private string _functionalIdText = "";
    /// <summary>
    /// 通道输入。默认留空——必须显式选择。
    /// <para>
    /// 默认填 1 会静默按通道 1 解析：真实日志的诊断流量在通道 2 时，
    /// 结果是 0 事务且全部进背景流量，用户完全看不出是通道选错了。
    /// 留空时第一次分析只读取日志、填充下拉选项并提示选择，不产生结论。
    /// </para>
    /// </summary>
    [ObservableProperty] private string _channelText = "";
    [ObservableProperty] private bool _isExtended;
    [ObservableProperty] private string _status = "未选择文件";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(PinEvidenceCommand))] private bool _isBusy;
    [ObservableProperty] private bool _isPartial;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(PinEvidenceCommand))] private UdsOfflineReport? _report;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(PinEvidenceCommand))] private UdsOfflineTransaction? _selectedTransaction;
    [ObservableProperty] private string _filterText = "";

    /// <summary>本次定位失败原因（帧级/行级）；空串表示上次成功或还没定位过。</summary>
    [ObservableProperty] private string _locateFailureText = "";

    /// <summary>源失效提示（源级）；与 <see cref="LocateFailureText"/> 是两个层级。</summary>
    [ObservableProperty] private string _evidenceStaleText = "";

    /// <summary>
    /// 零事务时「地址/通道可能填错」的可执行提示。
    /// <para>
    /// 真实案例：正向刷写日志的 63 万帧全在通道 2，界面按通道 1 解析，
    /// 结果 0 事务、全部进背景流量——用户完全看不出是通道选错了。
    /// </para>
    /// <para>
    /// <b>只陈述事实并提供一键切换，不自动改用户输入：</b>自动换通道等于替用户
    /// 猜测他要分析哪条总线，切错了比不切更难发现。
    /// </para>
    /// </summary>
    [ObservableProperty] private string? _addressHint;

    /// <summary>建议切换到的通道（字符串，直接可填入输入框）。</summary>
    [ObservableProperty] private string? _suggestedChannelText;

    public string? SuggestedChannelAction
        => SuggestedChannelText is null ? null : $"改用通道 {SuggestedChannelText} 重新分析";

    partial void OnSuggestedChannelTextChanged(string? value)
        => OnPropertyChanged(nameof(SuggestedChannelAction));

    public ObservableCollection<UdsOfflineTransaction> VisibleTransactions { get; } = new();

    /// <summary>
    /// 日志里实际出现的通道（加载后填充，供通道下拉选择）。
    /// 选项只来自文件事实；仍允许手动输入，兼容只分析其中一个通道的场景。
    /// </summary>
    public ObservableCollection<string> AvailableChannels { get; } = new();
    public ObservableCollection<UdsFrameEvidence> SelectedEvidence { get; } = new();

    public UdsNoiseSummary? Noise => Report?.Noise;
    public bool HasReport => Report is not null;
    public bool IsOdxLoaded => Report?.Diagnostics.OdxLoaded ?? false;

    /// <summary>当前定义来源（最近一次 ODX 导入状态）；离线页必须显式可见。</summary>
    public string OdxStatusSummary =>
        _odxImport.LastStatus
        ?? (_odxImport.HasSuccessfulImport ? "ODX 已加载" : "未加载 ODX");

    /// <summary>导入新 ODX 后提示重新分析；旧报告不会热更新。</summary>
    public string? OdxReloadHint =>
        _odxImport.HasSuccessfulImport ? "已加载 ODX，重新分析以应用新定义（当前报告不变）" : null;

    /// <summary>有报告、但当前筛选无可见行时与“无匹配事务”区分开。</summary>
    public string? FilterEmptyHint =>
        HasReport && Report!.Transactions.Count > 0 && VisibleTransactions.Count == 0
            ? "当前筛选没有可见事务（清空筛选可恢复）"
            : null;

    public bool IsFilterEmpty => FilterEmptyHint is not null;

    /// <summary>选中事务的结论状态：把 NRC / 未闭合 / 归属歧义说清楚，不只靠 FinalKind 枚举名。</summary>
    public string? SelectedConclusion => SelectedTransaction switch
    {
        null => null,
        { HasDuplicateFinalResponse: true } => "归属歧义：收到重复最终响应，不判确定成功",
        { IsAmbiguous: true } => "归属歧义：同 SID 请求重叠，配对仅供参考",
        { FinalKind: UdsFinalKind.None } => "未闭合：日志结束前未收到通过校验的响应",
        // 抑制了正响应的请求没有响应是规范要求，不能显示成「未闭合」——
        // 那会让用户以为 ECU 出了问题。
        { FinalKind: UdsFinalKind.Suppressed } => "响应已抑制（请求声明 suppressPosRspMsgIndicationBit，ECU 按协议不回正响应）",
        { FinalKind: UdsFinalKind.Negative } t => $"最终 NRC 0x{t.FinalNrc:X2}",
        _ => null,
    };

    /// <summary>
    /// 选中事务的序号行。定位跳转后用户用它确认「落到的是结论里说的那一条」——
    /// 光看服务名，同一 DID 的多条失败分不出是哪条。
    /// </summary>
    public string? SelectedIndexLine => SelectedTransaction is { Index: > 0 } t
        ? $"事务序号：#{t.Index}" : null;

    // ── 右栏详情行 ────────────────────────────────────────────────────
    //
    // 每条都**自带标签**，且**值为空时返回 null**。
    //
    // 为什么不能在 XAML 里写 StringFormat='标签：{0}'：WPF 对 null 仍会应用格式串。
    // `最终 NRC：0x{0:X2}` 在正响应（FinalNrc == null）时渲染成「最终 NRC：0x」——
    // 用户会以为 NRC 是 0x00；其余字段则渲染成光秃秃的「DID：」，像加载失败。
    // 这些行用 NullToVisibility 控制显隐，null 时整行消失。

    public string? SelectedNrcLine => SelectedTransaction?.FinalNrc is { } nrc
        ? $"最终 NRC：0x{nrc:X2}" : null;

    public string? SelectedNrcNameLine => SelectedTransaction?.NrcName is { } name
        ? $"NRC 含义：{name}" : null;

    public string? SelectedPendingLine => SelectedTransaction is { PendingCount: > 0 } t
        ? $"0x78 pending 次数：{t.PendingCount}" : null;

    public string? SelectedDidNameLine => SelectedTransaction?.Interpretation?.DidName is { } v
        ? $"DID：{v}" : null;

    public string? SelectedDecodedValueLine => SelectedTransaction?.Interpretation?.DecodedValue is { } v
        ? $"解码值：{v}" : null;

    public string? SelectedDegradeReasonLine => SelectedTransaction?.Interpretation?.DegradeReason is { } v
        ? $"降级原因：{v}" : null;

    public string? SelectedDegradeDetailLine => SelectedTransaction?.Interpretation?.DegradeDetail is { } v
        ? $"降级详情：{v}" : null;

    // ── 结论摘要区（默认可见）────────────────────────────────────────────
    //
    // 用户的原话是「看不大出来问题分析」。让他自己去事务表里逐行拼，或者
    // 去点 AI，都不算解决。这里把 Core 的 finding 直接渲染成三行：
    // 会话 / 流程 / 独立异常。没有异常时也必须显示「未发现异常」而不是留空
    // ——留空会被读成「分析失败」。

    /// <summary>结论区是否可见：有报告（含部分报告，后者会额外显示不完整横幅）。</summary>
    public bool HasReportForConclusions => Report is not null;

    /// <summary>
    /// Expander 标题栏的一句话摘要。收起结论区后仍要能一眼看出「有没有问题」——
    /// 只写「结论」两个字的标题等于逼用户展开才知道要不要展开。
    /// </summary>
    public string ConclusionHeader => Report switch
    {
        null => "",
        { IsPartial: true } => "（分析未完成）",
        { Findings.Count: 0 } => "（未发现异常）",
        var r => $"（{r.Findings.Count} 项需关注）",
    };

    /// <summary>会话摘要：换了几次、最后确认停在哪个。</summary>
    public string SessionSummary
    {
        get
        {
            if (Report is not { } report) return "";

            // 诊断阶段没跑完时，「没有切换」是未知，不是事实。
            if (report.IsPartial) return "会话：分析未完成，暂无会话结论";

            var timeline = report.SessionTimeline;
            if (timeline.Count == 0) return "会话：日志中未出现会话切换";

            // 只统计「已确认」的切换。ECU 复位不是切换——把它算进去会让
            // 「切换 1 次 + 一次复位」显示成「切换 2 次」。
            var switches = timeline.Count(i => i.Observation == UdsSessionObservation.Confirmed);
            var last = timeline[^1];
            var lastText = last switch
            {
                { Observation: UdsSessionObservation.Confirmed, SessionType: { } s }
                    => $"最后确认处于{UdsDisplayText.Session(s)}会话",
                { Observation: UdsSessionObservation.ResetMayHaveChanged }
                    => "最后一次 ECU 复位后会话未知",
                { Observation: UdsSessionObservation.RequestedNotConfirmed }
                    => "最后一次会话切换未收到确认响应，ECU 会话状态未知",
                // 抑制了正响应的切换（10 83）：ECU 按协议不回是正确行为。
                // 落进下面的默认分支会被说成「日志开始时 ECU 已在某会话中」——
                // 而这条恰恰发生在日志中途，句子与事实反向。
                { Observation: UdsSessionObservation.RequestedResponseSuppressed, SessionType: { } s2 }
                    => $"最后一次会话切换请求了 {UdsDisplayText.Session(s2)} 会话但抑制了正响应，" +
                       "ECU 按协议未回，会话很可能已切换但没有响应证据",
                // 默认分支必须<b>限定为「日志起点未知」</b>。原来它是万能兜底，
                // 任何新增的观测值都会落进来被说成「日志开始时 ECU 已在某会话中」——
                // 本轮修的那个 bug 就是这么产生的。宁可说「未知」也不要说错。
                { Observation: UdsSessionObservation.UnknownAtLogStart }
                    => "日志开始时 ECU 已在某会话中，具体是哪个无法从日志确定",
                _ => "最后一次会话状态无法从日志确定",
            };

            return switches == 0
                ? $"会话：{lastText}"
                : $"会话：切换 {switches} 次，{lastText}";
        }
    }

    /// <summary>刷写流程摘要；非刷写日志返回 null（UI 据此隐藏该行）。</summary>
    public string? FlashSummary
    {
        get
        {
            if (Report?.FlashFlow is not { } flow) return null;
            if (flow.Completed) return "流程：刷写已完成（0x37 成功，且之后有校验或复位）";

            var blocking = flow.BlockingStage is { } b ? b.ToString() : "未知步骤";
            var blocks = flow.TransferBlockCount > 0
                ? $"（已传 {flow.TransferBlockCount} 块）"
                : "";
            return $"流程：刷写未完成 — 卡在 {blocking}{blocks}";
        }
    }

    /// <summary>
    /// 结论列表。<b>可能有多条互不相关</b>——刻意不做单一根因链，
    /// 见 2026-11-26 设计文档 §2.3。
    /// </summary>
    public IReadOnlyList<UdsFindingRow> FindingRows =>
        Report is null ? Array.Empty<UdsFindingRow>()
            : Report.Findings.Select(f => UdsFindingRow.From(f, Report)).ToArray();

    /// <summary>
    /// 选中事务发生时的会话。用户问「会话模式」时，光有摘要行不够——
    /// 他还要知道「这条 0x2E 是在编程会话下发的，还是在退回默认之后」。
    /// 「未知」是真实答案：日志通常从会话中途开始，不能编造「默认会话」。
    /// </summary>
    public string? SelectedSessionAtTime => SessionAt(SelectedTransaction);

    private string? SessionAt(UdsOfflineTransaction? transaction)
    {
        if (Report is null || transaction is null) return null;

        var t = transaction.FirstTimestamp;
        var interval = Report.SessionTimeline
            .LastOrDefault(i => i.StartTimestamp <= t
                                && (i.EndTimestamp is null || t < i.EndTimestamp));

        if (interval?.SessionType is not { } s) return "未知";

        // 抑制正响应的切换：会话类型是<b>请求的</b>值，ECU 没确认过。
        // 不带后缀会与结论摘要里「很可能已切换但没有响应证据」互相矛盾——
        // 同一份报告对同一事实不能给两种确定性。
        return interval.Observation == UdsSessionObservation.RequestedResponseSuppressed
            ? $"{UdsDisplayText.Session(s)}（未确认）"
            : UdsDisplayText.Session(s);
    }

    /// <summary>
    /// 无 finding 时的占位文案：不能留空，留空会被读成「分析失败」。
    /// <para>
    /// <b>部分报告绝不能返回「未发现异常」</b>：那时 <c>Findings</c> 为空是因为
    /// <c>diagnose</c> 没跑完，不是因为没有异常。把它渲染成绿色的「未发现异常」
    /// 是伪造事实，恰好违反设计文档验收第 10 条的初衷。
    /// </para>
    /// </summary>
    public string? NoFindingsHint => Report switch
    {
        null => null,
        { IsPartial: true } => null,
        { Findings.Count: 0 } => "未发现异常",
        _ => null,
    };

    /// <summary>报告不完整时的醒目提示（此前只藏在 Status 文案里）。</summary>
    public string? PartialBanner => Report is { IsPartial: true } r
        ? $"报告不完整：{r.PartialReason ?? "原因未记录"} — 以下结论仅基于已完成阶段"
        : null;

    /// <summary>P2 / P2* 阈值行；此前只在导出文件里有。</summary>
    public string TimingSummary => Report?.Timing is { } t
        ? $"P2={t.P2Ms} ms，P2*={t.P2StarMs} ms（来源：{t.Source}）"
        : "未取得 ECU 时序（P2/P2* 未知）";

    /// <summary>
    /// 回显校验失败明细。改前报告只有「响应校验失败 N」这个总数，
    /// 用户知道有几帧没过校验，但不知道失败在哪一帧、哪个字段。
    /// </summary>
    public IReadOnlyList<ValidationFailureRow> ValidationFailureRows =>
        Report is null
            ? Array.Empty<ValidationFailureRow>()
            : Report.ValidationFailures
                .Select(f => new ValidationFailureRow(
                    f.FailedCheck,
                    f.ResponseEvidenceIndex,
                    TransactionNumberForRequestEvidence(f.TransactionRequestEvidenceIndex)))
                .ToArray();

    /// <summary>
    /// 按请求的证据序号反查事务号。<see cref="UdsResponseValidationFailure"/>
    /// 自带 <c>TransactionRequestEvidenceIndex</c>，是失败明细唯一还能挂回事务的线索。
    /// </summary>
    private int? TransactionNumberForRequestEvidence(int requestEvidenceIndex)
    {
        if (Report is null) return null;

        foreach (var transaction in Report.Transactions)
        {
            if (transaction.Request.Evidence.Contains(requestEvidenceIndex))
                return transaction.Index > 0 ? transaction.Index : null;
        }

        return null;
    }

    public bool HasValidationFailures => ValidationFailureRows.Count > 0;

    /// <summary>
    /// 孤立响应明细。spec §6.5 / §12 要求「单列计数和证据」——
    /// 只有计数时，用户无法判断这 3 条是集中在某一刻（像并行诊断源）
    /// 还是散布全程（更像地址配错）。
    /// </summary>
    public IReadOnlyList<PduEvidenceRow> OrphanResponseRows =>
        Report is null
            ? Array.Empty<PduEvidenceRow>()
            : Report.OrphanResponses.Select(PduEvidenceRow.From).ToArray();

    public bool HasOrphanResponses => OrphanResponseRows.Count > 0;

    /// <summary>重复最终响应明细（同一请求收到的第二个最终响应）。</summary>
    public IReadOnlyList<PduEvidenceRow> DuplicateFinalResponseRows =>
        Report is null
            ? Array.Empty<PduEvidenceRow>()
            : Report.DuplicateFinalResponsePdus.Select(PduEvidenceRow.From).ToArray();

    public bool HasDuplicateFinalResponses => DuplicateFinalResponseRows.Count > 0;

    /// <summary>
    /// 警告行按报告缓存：构建要扫一遍证据表（大日志六十多万条），
    /// 而 <see cref="HasWarnings"/> 与绑定会反复取这个属性——每次重扫等于白烧几十毫秒。
    /// </summary>
    private IReadOnlyList<WarningSummaryRow>? _warningRowsCache;

    /// <summary>
    /// 传输警告，<b>按原因聚合</b>。
    /// <para>
    /// 逐帧列出是错的：一次刷写中断会产生几十条 <c>OrphanConsecutiveFrame</c>，
    /// 它们说明的是同一件事。几十行相同文字把结论稀释成噪声，用户反而看不出
    /// 「多帧传输在哪个区间断了」。
    /// </para>
    /// </summary>
    public IReadOnlyList<WarningSummaryRow> WarningRows
    {
        get
        {
            if (_warningRowsCache is not null) return _warningRowsCache;
            if (Report is null) return Array.Empty<WarningSummaryRow>();

            // 无警告是最常见的情况：此时不必为查首帧去扫 60 万条证据。
            if (Report.Warnings.Count == 0)
                return _warningRowsCache = Array.Empty<WarningSummaryRow>();

            var groups = Report.Warnings
                .GroupBy(w => w.Reason)
                .Select(g => new
                {
                    Reason = g.Key,
                    Count = g.Count(),
                    First = g.Min(w => w.EvidenceIndex),
                    Last = g.Max(w => w.EvidenceIndex),
                })
                .ToArray();

            // 只回查这几十个序号（单遍扫描 + 集合过滤），不为整表建字典——
            // 大日志的证据表有六十多万条，建全量字典是白烧时间。
            var wanted = groups.Select(x => x.First).ToHashSet();
            var frames = new Dictionary<int, UdsFrameEvidence>();
            foreach (var evidence in Report.Evidence)
            {
                if (wanted.Contains(evidence.Index)) frames[evidence.Index] = evidence;
            }

            _warningRowsCache = groups
                .Select(x => new WarningSummaryRow(
                    x.Reason, x.Count, x.First, x.Last,
                    frames.TryGetValue(x.First, out var frame) ? DescribeFrame(frame) : null))
                .OrderByDescending(r => r.Count)
                .ThenBy(r => r.Reason, StringComparer.Ordinal)
                .ToArray();
            return _warningRowsCache;
        }
    }

    /// <summary>证据帧的一行身份：时间 / 通道 / CAN ID / 方向。用于在原始日志里找回这一帧。</summary>
    private static string DescribeFrame(UdsFrameEvidence frame)
        => $"t={frame.Timestamp:F3}s ch{frame.Channel} 0x{frame.Id:X3}{(frame.IsExtended ? "x" : "")} {frame.DirectionText}";

    public bool HasWarnings => WarningRows.Count > 0;

    // ── 背景流量 ──────────────────────────────────────────────────────
    //
    // 原来的「噪声（按 CAN ID）」列 20 个 ID × 帧数，说明不了任何事：
    // 那些是其它 ECU 的正常周期广播。现在给的是「多忙、什么规律」，
    // 并把偶发流量排到前面——它比周期报文更可能和故障相关。

    public UdsBusTrafficProfile? BusTraffic => Report?.BusTraffic;

    /// <summary>一行说清总线有多忙。</summary>
    public string BusTrafficSummary
    {
        get
        {
            if (BusTraffic is not { TotalFrames: > 0 } p) return "";

            var parts = new List<string>
            {
                $"其它 ECU 报文 {p.TotalFrames} 帧 / {p.DistinctIds} 个 ID",
                $"平均 {p.FramesPerSecond:F0} 帧/秒",
            };
            if (p.PeriodicCount > 0) parts.Add($"周期 {p.PeriodicCount}");
            if (p.SporadicCount > 0) parts.Add($"偶发 {p.SporadicCount}");
            if (p.SingleShotCount > 0) parts.Add($"零星 {p.SingleShotCount}");

            return string.Join("，", parts);
        }
    }

    /// <summary>
    /// 总线级静默窗口。<b>刷写期间其它 ECU 报文集体消失</b>正是用户要看的现象，
    /// 不能散在各 ID 的首末时间里让人自己去推。
    /// </summary>
    public string BusSilenceSummary
    {
        get
        {
            if (BusTraffic is not { } p || !p.HasSilence) return "";

            var windows = p.SilenceWindows.Select(w => string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{w.Start:F2}–{w.End:F2}s"));
            var joined = string.Join("，", windows);

            return string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"总线静默 {p.SilenceWindows.Count} 段，共 {p.TotalSilenceSeconds:F1}s：{joined}");
        }
    }

    public bool HasBusSilence => BusTraffic is { HasSilence: true };

    /// <summary>背景流量列表；偶发排前面。</summary>
    public IReadOnlyList<BusTrafficRow> BusTrafficRows =>
        BusTraffic is not { } p
            ? Array.Empty<BusTrafficRow>()
            : p.Ids.Select(BusTrafficRow.From).ToArray();

    public bool HasBusTraffic => BusTrafficRows.Count > 0;

    /// <summary>
    /// 地址匹配但无法使用的帧（坏 PCI、孤立 CF、序号错、校验失败）。
    /// <b>这才是「噪声」</b>，和背景流量分开显示。
    /// </summary>
    public IReadOnlyList<UdsNoiseReasonCount> ProblemFrameReasons =>
        Report?.Noise.Reasons ?? Array.Empty<UdsNoiseReasonCount>();

    public bool HasProblemFrames => ProblemFrameReasons.Count > 0;

    [RelayCommand]
    private async Task OpenLogAsync()
    {
        var path = _dialogs.ShowOpenDialog(TraceFilter);
        if (path is null) return;
        FilePath = path;
        await AnalyzeAsync();
    }

    /// <summary>
    /// 离线页的 ODX 导入入口（原 UdsWindow 在日志分析页保留的那个按钮）。
    /// <para>
    /// <b>为什么不复用 <c>UdsViewModel.LoadOdxCommand</c></b>：本页的 DataContext 是本类，
    /// 不是 <c>UdsViewModel</c>。两者写的是同一个 ODX 库（单例 <c>OdxImportViewModel</c> +
    /// 单例 <c>DidDatabase</c>/<c>RoutineDatabase</c>），所以状态不会分裂。
    /// </para>
    /// <para>
    /// 导入完成后不自动重跑分析：旧报告是按旧定义产出的，热更新会让「报告里的结论」
    /// 与「当前定义」对不上。界面已通过 <see cref="OdxReloadHint"/> 提示用户重新分析。
    /// </para>
    /// </summary>
    [RelayCommand]
    private async Task LoadOdxAsync()
    {
        var path = _dialogs.ShowOpenDialog("ODX files (*.odx;*.pdx;*.odx-d)|*.odx;*.pdx;*.odx-d|All files (*.*)|*.*");
        if (string.IsNullOrWhiteSpace(path)) return;

        await _odxImport.ImportAsync(path).ConfigureAwait(true);
    }

    [RelayCommand]
    private Task Analyze() => AnalyzeAsync();

    /// <summary>按提示切换通道并立即重新分析（用户点击即显式同意，不是静默改动）。</summary>
    [RelayCommand]
    private async Task ApplySuggestedChannel()
    {
        if (SuggestedChannelText is null) return;
        ChannelText = SuggestedChannelText;
        await AnalyzeAsync();
    }

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    /// <summary>
    /// 「在 AI 中解读」：直投单例对话 VM（4e-3 子 spec §4.3）。
    /// <list type="bullet">
    ///   <item>有选中事务 → 构造真实 <see cref="UdsSelected"/> 快照 + 响应帧锚点；</item>
    ///   <item>无选中事务 → **整份报告**纯文本预填（既有行为，不构造快照）。</item>
    /// </list>
    /// </summary>
    [RelayCommand]
    private void InterpretSelected()
    {
        if (Report is not { } report) return;

        // ai 视图默认 Hidden：只预填用户看不到（子 spec §4.1.1）。
        Presenter?.TryPresent("ai");

        // 既有行为：没有选中事务时解读整份报告（UdsOfflineAiPromptBuilder(report, null)）。
        // 这条路径没有选中对象，不构造快照——与 NM 总结同款处理。不能因为改成
        // Handoff 就砍掉它。
        if (SelectedTransaction is not { } tx)
        {
            _aiConversation.ReplaceDraft(
                UdsOfflineAiPromptBuilder.BuildPrompt(report, transaction: null),
                "已填入整份 UDS 报告解读问题，按发送开始分析");
            return;
        }

        // SID 是请求 payload 的首字节；空 payload 的 PDU 理论上不存在，
        // 但仍要防御（Core 的 UdsOfflinePdu 允许空 Payload）。
        var requestSid = tx.Request.Payload.Length > 0 ? tx.Request.Payload[0] : (byte)0;
        var requestName = tx.Interpretation?.ServiceDisplay ?? "未知服务";

        var selected = new UdsSelected(
            tx.Index, requestSid, requestName, tx.FinalKindDisplay, tx.FinalNrc);

        // 事务结束时刻：最后一个响应的结束；没有响应时退回请求结束。
        // （UdsOfflineTransaction 没有 LastTimestamp 属性，避免把两个来源混成"最后一条"。）
        var endTimestamp = tx.Responses.Count > 0
            ? tx.Responses[^1].LastTimestamp
            : tx.Request.LastTimestamp;

        var sourceRevision = SourceRevisionProvider?.Invoke(report.SourceId) ?? 0;
        var evidence = HandoffCoordinator.CreateEvidence(
            HandoffOrigin.Uds,
            report.SourceId,
            resourceFingerprint: report.SourceId,
            channelHandle: null,
            range: new TimeRange(
                (ulong)Math.Round(tx.FirstTimestamp * 1_000_000.0),
                (ulong)Math.Round(endTimestamp * 1_000_000.0)),
            selected,
            // 报告快照里没有 ODX 路径/指纹（UdsOfflineDiagnostics 只有 OdxLoaded 与
            // SnapshotId），伪造 ResourceRef 会让 AI 引用一个不存在的事实。
            resources: Array.Empty<ResourceRef>(),
            anchor: BuildUdsAnchor(report, tx, sourceRevision),
            sourceRevision: sourceRevision);

        _aiConversation.AcceptChatHandoff(evidence,
            UdsOfflineAiPromptBuilder.BuildPrompt(report, tx),
            "已填入 UDS 事务解读问题，按发送开始分析");
    }

    /// <summary>
    /// 选中事务的最终响应帧坐标（四字段齐全）。
    /// <para>
    /// 只有「以正/负响应结束」的事务才有结论帧可指：<see cref="UdsFinalKind.None"/> /
    /// <see cref="UdsFinalKind.Suppressed"/> 时 Responses 里可能只有 pending（0x78）——
    /// 那不是结论帧，指过去会让用户以为定位到了最终结果。
    /// </para>
    /// </summary>
    private static EvidenceRef? BuildUdsAnchor(
        UdsOfflineReport report, UdsOfflineTransaction tx, long sourceRevision = 0)
    {
        // AI Handoff 只锚结论帧：None / Suppressed 返回 null（与共享证据的
        // 「没有结论帧就用请求帧」不同用途，不能合并成一条规则）。
        if (tx.FinalKind is not (UdsFinalKind.Positive or UdsFinalKind.Negative))
            return null;
        if (UdsOfflineEvidence.CoordinateOf(report, tx) is not { } coordinate)
            return null;

        return new EvidenceRef(
            report.SourceId,
            coordinate.ChannelHandle,
            coordinate.TimestampMicroseconds,
            UdsOfflineEvidence.ViewInstanceId,
            FrameIdRaw: coordinate.FrameIdRaw,
            FrameIsExtended: coordinate.IsExtended,
            Origin: EvidenceOrigin.UdsOffline,
            TransactionIndex: tx.Index)
        {
            SourceRevision = sourceRevision,
        };
    }

    [RelayCommand]
    private Task Export() => ExportAsync();

    // ── 从结论 / 证据行定位到事务 ────────────────────────────────────────
    //
    // 结论里的 `#N` 和明细里的「证据 #N」原来都是界面上不存在的编号：
    // 事务表没有序号列，证据号更是帧级下标，用户拿着数字哪也去不了。
    // 现在两边都能点，落到同一张表、同一行。

    /// <summary>
    /// 视图侧监听：把目标事务滚进可视区。
    /// <para>
    /// 纯 VM 改 <see cref="SelectedTransaction"/> 只会换右栏内容；表格不会自己
    /// 滚动到那一行——用户还是看不见「跳过去了」。滚动属于视图职责。
    /// </para>
    /// </summary>
    public event Action<UdsOfflineTransaction>? LocateRequested;

    /// <summary>结论徽标 / 校验失败明细：按事务序号定位。</summary>
    [RelayCommand]
    private void LocateTransaction(int? number)
    {
        if (Report is null || number is not { } value) return;

        var target = Report.Transactions.FirstOrDefault(t => t.Index == value);
        if (target is null)
        {
            Status = $"找不到事务 #{value}（报告已更新？请重新分析）";
            return;
        }

        RevealTransaction(target);
    }

    /// <summary>证据序号定位：先找回所属事务，再选中并滚动。</summary>
    [RelayCommand]
    private void LocateEvidence(int? evidenceIndex)
    {
        if (Report is null || evidenceIndex is not { } index) return;

        var target = Report.Transactions.FirstOrDefault(t =>
            t.Request.Evidence.Contains(index)
            || t.Responses.Any(r => r.Evidence.Contains(index)));

        // 校验失败/重组不完整的响应不会挂到事务上（详见 UdsTransactionBuilder），
        // 按 Evidence 反查会落空。经失败明细的所属请求兜底，否则明细行的定位是死点击。
        if (target is null)
        {
            var failure = Report.ValidationFailures
                .FirstOrDefault(f => f.ResponseEvidenceIndex == index);
            if (failure is not null)
            {
                target = Report.Transactions.FirstOrDefault(t =>
                    t.Request.Evidence.Contains(failure.TransactionRequestEvidenceIndex));
            }
        }

        if (target is null)
        {
            // 孤立帧 / 噪声帧不属于任何事务。诚实说明，不要假装跳得过去。
            Status = $"证据 #{index} 不属于任何已闭合事务（孤立帧或噪声），事务表中无法定位";
            return;
        }

        RevealTransaction(target);
    }

    private void RevealTransaction(UdsOfflineTransaction transaction)
        => TryRevealTransaction(transaction);

    /// <summary>
    /// 选中并滚动。**滚动先于提交**：滚动处理器抛异常时不能留下
    /// 「后台选中 + 共享证据已更新」的假状态。
    /// <para>
    /// 顺序是「必要时清筛选 → 触发滚动 → 成功后写选中」。视图已卸载或表格正在
    /// 重建时 <c>ScrollIntoView</c> 会抛异常；此时必须恢复用户原筛选、保留旧选中，
    /// 把异常原因转成 <see cref="LocateFailureText"/> 给用户看，并返回失败。
    /// </para>
    /// </summary>
    private bool TryRevealTransaction(UdsOfflineTransaction transaction)
    {
        // 目标被筛选隐藏时先清筛选：否则选中了，用户眼前仍是一张没有它的表。
        // 但清筛选只是定位的辅助动作——失败时要恢复回用户原来的设置。
        var previousFilter = FilterText;
        var clearedFilter = false;
        if (FilterText.Length > 0 && !MatchesFilter(transaction))
        {
            FilterText = "";
            clearedFilter = true;
        }

        try
        {
            LocateRequested?.Invoke(transaction);
        }
        catch (Exception ex)
        {
            // 不能静默吞掉：定位失败必须可见，且原因要写进文案——固定话术
            // 会让用户和排查者都无从下手。
            if (clearedFilter) FilterText = previousFilter;
            LocateFailureText = $"无法滚动到目标事务（视图异常），无法定位：{ex.Message}";
            return false;
        }

        SelectedTransaction = transaction;
        LocateFailureText = "";
        return true;
    }

    /// <summary>
    /// AI 证据链接的「回到某个事务」（4e-3 子 spec §5.2）。只有报告仍是同一份、
    /// 序号仍存在时才选中；否则返回 false。
    /// <para>
    /// 「回到事务」必须**激活 uds.logAnalysis 视图**才可见：该视图是主窗口里的
    /// 停靠视图，不是独立窗口；只改单例 VM 的 <see cref="SelectedTransaction"/>，
    /// 用户停在别的标签时什么也看不到。
    /// </para>
    /// <para>
    /// 可见落点是成功的一部分（fable R3 重要 I3）：presenter 缺失（测试/未接线）
    /// 或激活失败（布局重建、视图工厂失败）时不选中、返回 false——不能把
    /// 「改了一个用户看不见的后台状态」报成 Located。
    /// </para>
    /// </summary>
    internal bool TrySelectTransaction(int index)
    {
        LocateFailureText = "";
        var target = Report?.Transactions.FirstOrDefault(t => t.Index == index);
        if (target is null)
        {
            LocateFailureText = $"找不到事务 #{index}（报告已更新？请重新分析）";
            return false;
        }

        if (Presenter is null || !Presenter.TryPresent("uds.logAnalysis"))
        {
            // 激活失败的具体文案由调用方（定位器）补；这里不覆盖。
            return false;
        }

        return TryRevealTransaction(target);
    }

    /// <summary>
    /// 9e：从工作区视图状态恢复文件与分析配置，并按需重新分析一次。
    /// <para>
    /// <b>同步返回、不等待分析完成</b>：调用点是布局状态应用（恢复提交之后），
    /// 200MB 日志的分析不能阻塞启动。返回的 Task 仅供测试等待，生产调用方丢弃。
    /// </para>
    /// <para>
    /// <b>不重复分析：</b>报告指纹已匹配（同一份文件已分析）或正在分析时返回 null。
    /// </para>
    /// <para>
    /// <b>allowAnalysis=false：</b>资源恢复未完成（文件缺失/内容变化未决策）时只写配置与
    /// 可见状态，不发起分析；由 Save 投影保留配置（9e C1/C2）。
    /// </para>
    /// </summary>
    internal Task? RestoreFromWorkspace(
        string filePath, UdsOfflineAddress address, string sourceFingerprint,
        bool allowAnalysis = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(address);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFingerprint);

        // 新的恢复应用会重新决定资源是否可用；先清掉上一轮的未恢复标记。
        IsRestoreUnresolved = false;

        // 忙时不改写输入，避免在途分析用错地址 / 覆盖其状态。
        if (IsBusy) return null;

        FilePath = filePath;
        ChannelText = address.Channel.ToString(CultureInfo.InvariantCulture);
        RequestIdText = address.RequestId.ToString("X3", CultureInfo.InvariantCulture);
        ResponseIdText = address.ResponseId.ToString("X3", CultureInfo.InvariantCulture);
        FunctionalIdText = address.FunctionalId is { } functional
            ? functional.ToString("X3", CultureInfo.InvariantCulture)
            : "";
        IsExtended = address.IsExtended;

        // 资源未恢复（文件缺失/内容变化未决策）：即使文件此刻存在也不得分析，
        // 只保留配置并给出可见状态（9e §3.3）。
        if (!allowAnalysis)
        {
            IsRestoreUnresolved = true;
            Status = "离线日志资源未恢复（文件缺失或内容已变化），未重新分析";
            return null;
        }

        if (!File.Exists(filePath))
        {
            // 协议：文件缺失只保留路径与可见状态，不发起分析。
            Status = "文件缺失：" + filePath + "，未重新分析";
            return null;
        }

        if (string.Equals(Report?.SourceId, sourceFingerprint, StringComparison.Ordinal)) return null;

        PendingRestoreAnalysis = RunRestoreAnalysisAsync();
        return PendingRestoreAnalysis;
    }

    /// <summary>测试探针：最近一次恢复分析任务；未发起时为 null。</summary>
    internal Task? PendingRestoreAnalysis { get; private set; }

    /// <summary>恢复分析尚未完成（保存时用于保留原视图配置，9e C2）。</summary>
    internal bool IsRestorePending => PendingRestoreAnalysis is { IsCompleted: false };

    /// <summary>
    /// 最近一次恢复应用判定资源未恢复（文件缺失/内容变化未决策）。保存时必须保留配置，
    /// 用户主动分析会清除该标记（9e C1/C2）。
    /// </summary>
    internal bool IsRestoreUnresolved { get; private set; }

    /// <summary>
    /// 9e：报告就是可捕获的 live 源。身份用指纹，路径用报告冻结的绝对路径；
    /// 没有报告或路径为空时返回 null。
    /// </summary>
    public WorkspaceLiveSource? CreateLiveSource()
    {
        // 被取消的分析只有 partial 报告：不得登记为工作区资源（spec §1.2）。
        if (Report is not { IsPartial: false } report
            || string.IsNullOrWhiteSpace(report.SourcePath))
        {
            return null;
        }

        return new WorkspaceLiveSource(
            WorkspaceSourceDomain.UdsOffline,
            UdsOfflineEvidence.ViewInstanceId,
            report.SourceId,
            BundleSourceId: null,
            Fingerprint: report.SourceId,
            Index: 0,
            DisplayName: Path.GetFileName(report.SourcePath),
            SignalKey: null,
            Path: report.SourcePath);
    }

    /// <summary>
    /// AnalyzeAsync 只把「加载失败/格式错误/取消」写成 Status；分析器抛出的其它异常
    /// 会向外冒。恢复路径调用方在布局应用里，必须在这里兜住并落成用户可见文案。
    /// </summary>
    private async Task RunRestoreAnalysisAsync()
    {
        try
        {
            await AnalyzeAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Status = "恢复分析失败：" + ex.Message;
        }
    }

    public async Task AnalyzeAsync(CancellationToken externalToken = default)
    {
        if (string.IsNullOrWhiteSpace(FilePath))
        {
            Status = "未选择文件";
            return;
        }

        // 用户主动分析即重新决定资源状态：旧恢复结果不再代表当前视图。
        IsRestoreUnresolved = false;

        _cts?.Cancel();
        var generation = ++_analysisGeneration;
        Report = null;
        VisibleTransactions.Clear();
        SelectedEvidence.Clear();
        // 旧报告已经作废：上一份报告的定位失败 / 源失效文案随之失去所指。
        // 不能等定位成功或 context 发 null 才清——分析失败/取消都不会发那条广播。
        LocateFailureText = "";
        EvidenceStaleText = "";
        IsBusy = true;
        IsPartial = false;
        AddressHint = null;
        SuggestedChannelText = null;
        Status = "分析中…";

        var cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        _cts = cts;
        try
        {
            var path = FilePath;

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(path);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // 非法路径必须结构化失败，不能把异常留给 WPF 未处理异常处理器。
                Status = "路径无效：" + ex.Message;
                return;
            }

            Status = "读取文件中…";
            // 解析必须显式放到线程池：File.OpenRead 打开的是同步 FileStream，
            // ReadLineAsync 可能整段同步完成，于是几十 MB 的解析会一直占用调用线程——
            // WPF 里就是 UI 线程，界面卡死数秒、CPU 单核跑满，用户看到的就是「系统卡死」。
            // 注意：不要给 Task.Run 传 token——预取消时它会直接返回取消任务，
            // 跳过加载，后面就得不到「部分报告」（分析器本身才会按取消语义出 partial）。
            // 通道列表也在这里算完：63 万帧的 Distinct/OrderBy 放在 UI 线程上，
            // VS 调试器下会多卡一秒量级。
            var (frames, channels) = await Task.Run(async () =>
            {
                var result = await _loader.LoadAsync(fullPath, cts.Token).ConfigureAwait(false);
                var distinct = result.Frames
                    .Select(f => f.Channel)
                    .Distinct()
                    .OrderBy(c => c)
                    .Select(c => c.ToString(CultureInfo.InvariantCulture))
                    .ToArray();
                return (result, distinct);
            }).ConfigureAwait(true);
            if (generation != _analysisGeneration) return;
            UpdateAvailableChannels(channels);

            // 通道未选：只读日志、列出实际通道，不出结论。
            // 不能退回默认通道 1——那正是「通道 2 有数据、界面静默 0 事务」的来源。
            if (string.IsNullOrWhiteSpace(ChannelText))
            {
                Status = frames.Frames.Count == 0
                    ? "日志为空：没有任何 CAN 帧"
                    : $"已读取日志：通道 {string.Join("、", AvailableChannels)}。请选择通道后再分析。";
                return;
            }

            var address = ParseAddress();
            Status = "分析中…";
            var request = new UdsOfflineAnalysisRequest(
                Guid.NewGuid(),
                frames.SourceFingerprint,
                fullPath,
                frames.Frames,
                address,
                SnapshotDiagnostics(),
                EngineVersion());

            // 不在 Task.Run 上挂 token：token 已取消时也要让分析器产出部分报告，
            // 而不是直接 TaskCanceledException 丢失已完成阶段。
            var report = await Task.Run(() => _analyzer.Analyze(request, cts.Token))
                .ConfigureAwait(true);

            // 已被更新的分析取代：这次结果作废，不得覆盖新报告/状态。
            if (generation != _analysisGeneration) return;

            Report = report;
            IsPartial = report.IsPartial;
            RefreshVisible();
            UpdateAddressHint(address, frames.Frames, report);
            Status = report.IsPartial
                ? $"部分报告：{report.PartialReason}"
                : report.Transactions.Count == 0
                    ? (report.Counts.Input == 0
                        ? "日志为空：没有任何 CAN 帧"
                        : "当前设置下未识别到诊断事务")
                    : $"分析完成：{report.Transactions.Count} 个事务";
        }
        catch (OperationCanceledException)
        {
            if (generation == _analysisGeneration) Status = "已取消";
        }
        catch (UdsOfflineLoadException ex)
        {
            if (generation == _analysisGeneration) Status = "读取失败：" + ex.Message;
        }
        catch (FormatException)
        {
            if (generation == _analysisGeneration)
                // 必须点名功能 ID：用户可能只填了它，提示里不提就会以为改的是别的框。
                Status = "地址格式错误：请用十六进制填写通道 / 请求 ID / 响应 ID / 功能 ID";
        }
        finally
        {
            if (ReferenceEquals(_cts, cts)) _cts = null;
            cts.Dispose();
            if (generation == _analysisGeneration) IsBusy = false;
        }
    }

    public UdsEvidenceReviewViewModel Evidence { get; }

    private bool CanPinEvidence() =>
        !IsBusy && Report is { IsPartial: false } report && SelectedTransaction is { Index: > 0 } tx &&
        tx.Index <= report.Transactions.Count && ReferenceEquals(report.Transactions[tx.Index - 1], tx);

    [RelayCommand(CanExecute = nameof(CanPinEvidence))]
    private Task PinEvidenceAsync()
    {
        if (!CanPinEvidence()) return Task.CompletedTask;
        var report = Report!;
        return Evidence.PreviewAsync(report, SelectedTransaction!, SourceRevisionProvider?.Invoke(report.SourceId));
    }

    public async Task ExportAsync()
    {
        if (Report is null)
        {
            Status = "没有可导出的报告";
            return;
        }

        var path = _exportPrompt.ChooseSavePath(out var isCsv);
        if (path is null) return;
        if (File.Exists(path) && !_exportPrompt.ConfirmOverwrite(path)) return;

        var choice = _exportPrompt.AskRedaction();
        if (choice == UdsExportChoice.Cancel) return;

        try
        {
            var redact = choice == UdsExportChoice.Redacted;
            var text = isCsv
                ? UdsOfflineReportWriter.WriteCsv(Report, redact)
                : UdsOfflineReportWriter.WriteMarkdown(Report, redact);
            await File.WriteAllTextAsync(path, text, Encoding.UTF8).ConfigureAwait(true);
            Status = (redact ? "已脱敏导出：" : "已导出：") + path;
        }
        catch (Exception ex)
        {
            Status = "导出失败：" + ex.Message;
        }
    }

    /// <summary>
    /// 关窗路径（<c>AppShell.DomainStopForClose</c> 调用）：取消在途分析并丢弃报告。
    /// 报告只在窗口存续期间有效（spec §11.3）；重开窗口必须是新的空状态。
    /// 不弹任何对话框。
    /// </summary>
    public void StopForWindowClose()
    {
        Evidence.Close();
        _analysisGeneration++;   // 让在途任务的完成回调全部作废
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        Report = null;
        VisibleTransactions.Clear();
        SelectedEvidence.Clear();
        SelectedTransaction = null;
        // 重开窗口必须是新的空状态：定位失败 / 源失效横幅也不能残留。
        // Report 本来就是 null 时 OnReportChanged 不会触发，这里必须显式清。
        LocateFailureText = "";
        EvidenceStaleText = "";
        IsPartial = false;
        IsBusy = false;
        FilterText = "";
        AddressHint = null;
        SuggestedChannelText = null;
        AvailableChannels.Clear();
        Status = "未选择文件";
    }

    partial void OnReportChanged(UdsOfflineReport? value)
    {
        // 报告换了，上一份报告的定位失败 / 源失效文案失去所指。
        // 任何切换都要清（不只是置空）：新报告上的旧原因比空白更危险。
        LocateFailureText = "";
        EvidenceStaleText = "";

        // 警告行依赖报告内容（含证据帧身份），换报告必须重建缓存。
        _warningRowsCache = null;
        OnPropertyChanged(nameof(Noise));
        OnPropertyChanged(nameof(HasReport));
        OnPropertyChanged(nameof(IsOdxLoaded));
        OnPropertyChanged(nameof(FilterEmptyHint));
        OnPropertyChanged(nameof(IsFilterEmpty));

        // 结论摘要区：报告换了，所有派生属性都要通知。
        OnPropertyChanged(nameof(HasReportForConclusions));
        OnPropertyChanged(nameof(ConclusionHeader));
        OnPropertyChanged(nameof(SessionSummary));
        OnPropertyChanged(nameof(FlashSummary));
        OnPropertyChanged(nameof(FindingRows));
        OnPropertyChanged(nameof(NoFindingsHint));
        OnPropertyChanged(nameof(PartialBanner));
        OnPropertyChanged(nameof(TimingSummary));
        OnPropertyChanged(nameof(ValidationFailureRows));
        OnPropertyChanged(nameof(HasValidationFailures));
        OnPropertyChanged(nameof(OrphanResponseRows));
        OnPropertyChanged(nameof(HasOrphanResponses));
        OnPropertyChanged(nameof(DuplicateFinalResponseRows));
        OnPropertyChanged(nameof(HasDuplicateFinalResponses));
        OnPropertyChanged(nameof(WarningRows));
        OnPropertyChanged(nameof(HasWarnings));
        OnPropertyChanged(nameof(BusTraffic));
        OnPropertyChanged(nameof(BusTrafficSummary));
        OnPropertyChanged(nameof(BusSilenceSummary));
        OnPropertyChanged(nameof(HasBusSilence));
        OnPropertyChanged(nameof(BusTrafficRows));
        OnPropertyChanged(nameof(HasBusTraffic));
        OnPropertyChanged(nameof(ProblemFrameReasons));
        OnPropertyChanged(nameof(HasProblemFrames));
        // 报告换了，选中事务的「发生时会话」也要按新报告重算。
        OnPropertyChanged(nameof(SelectedSessionAtTime));
    }

    partial void OnFilterTextChanged(string value) => RefreshVisible();

    partial void OnSelectedTransactionChanged(UdsOfflineTransaction? value)
    {
        RefreshSelectedEvidence();
        OnPropertyChanged(nameof(SelectedConclusion));
        OnPropertyChanged(nameof(SelectedSessionAtTime));
        OnPropertyChanged(nameof(SelectedIndexLine));
        // 右栏详情行。漏一条就会显示上一条事务的值——比空白更危险。
        OnPropertyChanged(nameof(SelectedNrcLine));
        OnPropertyChanged(nameof(SelectedNrcNameLine));
        OnPropertyChanged(nameof(SelectedPendingLine));
        OnPropertyChanged(nameof(SelectedDidNameLine));
        OnPropertyChanged(nameof(SelectedDecodedValueLine));
        OnPropertyChanged(nameof(SelectedDegradeReasonLine));
        OnPropertyChanged(nameof(SelectedDegradeDetailLine));
    }

    private void RefreshSelectedEvidence()
    {
        SelectedEvidence.Clear();
        if (Report is null || SelectedTransaction is null) return;

        var indices = SelectedTransaction.Request.Evidence
            .Concat(SelectedTransaction.Responses.SelectMany(r => r.Evidence))
            .ToHashSet();

        // 校验失败的响应帧不属于事务（校验没过就不会被挂上），但明细行的定位承诺
        // 「右栏原始证据里有这一帧」。按失败明细的所属请求把它补进来，
        // 用户点过去才能真的看到那条回显不符的响应。
        foreach (var failure in Report.ValidationFailures)
        {
            if (indices.Contains(failure.TransactionRequestEvidenceIndex))
                indices.Add(failure.ResponseEvidenceIndex);
        }

        foreach (var evidence in Report.Evidence.Where(e => indices.Contains(e.Index)))
            SelectedEvidence.Add(evidence);
    }

    /// <summary>
    /// 用日志里出现的通道刷新下拉选项。内容不变时不重填。
    /// <para>
    /// <b>必须保留用户已输入的通道：</b>可编辑 ComboBox 在 ItemsSource 重建时
    /// 会把 Text 清空并通过双向绑定写回 VM——打开另一份通道集合不同的日志时，
    /// 用户选好的通道会凭空消失，本次分析直接变成「请选择通道」。
    /// </para>
    /// </summary>
    private void UpdateAvailableChannels(IReadOnlyList<string> channels)
    {
        if (AvailableChannels.SequenceEqual(channels)) return;

        var current = ChannelText;
        AvailableChannels.Clear();
        foreach (var channel in channels)
            AvailableChannels.Add(channel);
        // 控件清空 Text 后可能已把 ChannelText 写回空串，这里恢复用户的输入。
        if (ChannelText != current)
            ChannelText = current;
    }

    /// <summary>
    /// 零事务时归因「是不是通道选错了」。
    /// <para>
    /// 判据不是「哪个通道帧最多」（多总线录制时最忙的往往是背景流量），而是
    /// <b>你填的这几个 ID 实际出现在哪个通道</b>——这是事实，不受流量分布影响。
    /// </para>
    /// <list type="bullet">
    /// <item>只有一个通道出现这些 ID 且不是当前通道 → 提示 + 一键切换；</item>
    /// <item>多个通道都出现 → 只列事实，不建议切换（可能是多路录制，换错总线更难发现）；</item>
    /// <item>部分报告（用户取消）→ 不提示：事务为空是因为分析没跑完，不是通道选错。</item>
    /// </list>
    /// </summary>
    private void UpdateAddressHint(
        UdsOfflineAddress address,
        IReadOnlyList<ReplayFrame> frames,
        UdsOfflineReport report)
    {
        AddressHint = null;
        SuggestedChannelText = null;
        if (report.IsPartial || report.Transactions.Count > 0) return;

        var ids = new HashSet<uint> { address.RequestId, address.ResponseId };
        if (address.FunctionalId is { } fid) ids.Add(fid);

        var hits = new Dictionary<ushort, int>();
        foreach (var frame in frames)
        {
            if (frame.IsExtended != address.IsExtended || !ids.Contains(frame.Id)) continue;
            hits[frame.Channel] = hits.GetValueOrDefault(frame.Channel) + 1;
        }

        if (hits.Count == 0) return;

        if (hits.Count == 1)
        {
            var (channel, count) = hits.Single();
            if (channel == address.Channel) return;
            AddressHint =
                $"未识别到诊断事务：你填的地址只在通道 {channel} 上出现（{count:N0} 帧），"
                + $"当前按通道 {address.Channel} 解析。";
            SuggestedChannelText = channel.ToString(CultureInfo.InvariantCulture);
            return;
        }

        var detail = string.Join("、", hits
            .OrderByDescending(kv => kv.Value)
            .Select(kv => $"通道 {kv.Key}（{kv.Value:N0} 帧）"));
        AddressHint =
            $"未识别到诊断事务：你填的地址出现在 {detail}；当前按通道 {address.Channel} 解析，"
            + "请确认要分析的是哪一路总线。";
    }

    private void RefreshVisible()
    {
        VisibleTransactions.Clear();
        if (Report is null) return;

        foreach (var transaction in Report.Transactions)
        {
            if (FilterText.Length == 0 || MatchesFilter(transaction))
                VisibleTransactions.Add(transaction);
        }

        OnPropertyChanged(nameof(FilterEmptyHint));
        OnPropertyChanged(nameof(IsFilterEmpty));
    }

    /// <summary>
    /// 筛选判据：按<b>表格里看得见的文字</b>匹配，同时保留枚举名。
    /// <para>
    /// 原来只匹配 <c>FinalKind.ToString()</c>（Positive/Negative）和裸 hex（7F）。
    /// 但结果列显示的是中文「正响应」，NRC 列显示 <c>0x22</c>——用户照着表里的值
    /// 输入会得到空表，看起来像筛选坏了。现在两种写法都能命中：
    /// 显示文本（含 NRC 含义列）优先，枚举名与裸 hex 作为兼容保留。
    /// </para>
    /// </summary>
    private bool MatchesFilter(UdsOfflineTransaction transaction)
    {
        bool Contains(string? text) =>
            !string.IsNullOrEmpty(text)
            && text.Contains(FilterText, StringComparison.OrdinalIgnoreCase);

        if (Contains(transaction.Interpretation?.ServiceDisplay)) return true;
        if (Contains(transaction.FinalKindDisplay)) return true;
        if (Contains(transaction.FinalKind.ToString())) return true;
        if (Contains(transaction.NrcName)) return true;

        if (transaction.FinalNrc is { } nrc)
        {
            var hex = nrc.ToString("X2", CultureInfo.InvariantCulture);
            if (Contains(hex) || Contains("0x" + hex)) return true;
        }

        return false;
    }

    private UdsOfflineDiagnostics SnapshotDiagnostics() => new(
        _dids.All.ToArray(),
        _routines.All.ToArray(),
        _odxImport.HasSuccessfulImport,
        _dids.UserJsonLoadStatus,
        _routines.UserJsonLoadStatus,
        SnapshotId: $"{_dids.UserJsonLoadStatus}/{_routines.UserJsonLoadStatus}");

    private static string EngineVersion()
        => typeof(UdsLogAnalysisViewModel).Assembly.GetName().Version?.ToString() ?? "unknown";

    /// <summary>
    /// 用持久化的通讯参数填充地址输入框。
    /// <para>
    /// <b>刻意只读不写：</b>离线页的地址只是「这台 ECU 的地址是什么」，用户在这里
    /// 临时改成别的 ECU 时不应污染在线诊断的地址配置。
    /// </para>
    /// </summary>
    private void ApplyAddressFromSettings(PeakCan.Host.App.Services.Uds.UdsTransportSettings settings)
    {
        var (req, resp, fid, ext) = FormatAddress(settings);
        RequestIdText = req;
        ResponseIdText = resp;
        FunctionalIdText = fid;
        IsExtended = ext;
    }

    private static (string RequestId, string ResponseId, string FunctionalId, bool IsExtended) FormatAddress(
        PeakCan.Host.App.Services.Uds.UdsTransportSettings settings)
        => (settings.RequestId.ToString("X", CultureInfo.InvariantCulture),
            settings.ResponseId.ToString("X", CultureInfo.InvariantCulture),
            settings.FunctionalId?.ToString("X", CultureInfo.InvariantCulture) ?? "",
            settings.IsExtendedFrame);

    private UdsOfflineAddress ParseAddress()
    {
        static uint ParseHex(string text)
        {
            var cleaned = text.Replace("0x", "", StringComparison.OrdinalIgnoreCase).Trim();
            if (!uint.TryParse(cleaned, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
                throw new FormatException($"不是合法的十六进制值：{text}");
            return value;
        }

        if (!ushort.TryParse(ChannelText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var channel))
            throw new FormatException($"不是合法的通道号：{ChannelText}");

        // 功能寻址留空 = 不解析。填了就必须是合法 hex，不能静默当成没填——
        // 那样用户以为配上了，报告却继续把广播请求当背景流量。
        uint? functional = null;
        if (!string.IsNullOrWhiteSpace(FunctionalIdText))
            functional = ParseHex(FunctionalIdText);

        return new UdsOfflineAddress(
            channel, ParseHex(RequestIdText), ParseHex(ResponseIdText), IsExtended, functional);
    }
}
