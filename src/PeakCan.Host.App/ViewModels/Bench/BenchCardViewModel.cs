using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models.Bench;

namespace PeakCan.Host.App.ViewModels.Bench;

/// <summary>枚举 combo 的一行：raw 值 + VAL_ 文本（显示用，不参与编码）。</summary>
public sealed record BenchEnumOption(double Raw, string Text);

/// <summary>
/// 单卡。武装、值与反馈是会话态；控件形态由 DBC 定义决定且不可改。
/// </summary>
public sealed partial class BenchCardViewModel : ObservableObject
{
    private readonly string _signalName;
    private IReadOnlyDictionary<string, ValueTable>? _tables;
    private double? _feedback;
    private long? _feedbackAgeMs;
    private bool _feedbackStale;

    /// <summary>
    /// spec §8 L273：信号位超出载荷 → 无法解码。此时整卡反馈显示「—」，
    /// 不得把上一帧的旧值灰着留在屏幕上。
    /// </summary>
    private bool _feedbackUndecodable;

    private bool _suppressChange;

    /// <summary>用户选择的形态（布局持久化用）。null = 未选择，按 DBC 推导。</summary>
    private BenchControlKind? _userControlKind;

    /// <summary>生效形态：用户选择与角色相容则取用户选择，否则按 DBC/角色推导。</summary>
    private BenchControlKind? _effectiveControlKind;

    /// <summary>监视卡且量程有效、未失配时可以渲染图形控件。</summary>
    private bool _canShowGraphical;

    /// <summary>量程无效时的说明（仅监视卡），供 XAML 与测试读取。</summary>
    private string? _rangeInvalidNote;

    /// <summary>最近一次「有值」趋势样本的时刻；null = 从未有过有效样本。</summary>
    private long? _trendLastValidAtMs;

    /// <summary>与 <see cref="TrendBuffers"/> 同序的解码定义；null 元素表示该线写缺口。</summary>
    private IReadOnlyList<Signal?> _trendSignals = Array.Empty<Signal?>();

    /// <summary>编辑开始时的值（Esc 回滚到它，spec §5.3）。</summary>
    private double _editBaseline;

    /// <summary>VAL_ 表本身的有序条目；值不在表内时外面再追加一条「raw (未定义)」。</summary>
    private IReadOnlyList<BenchEnumOption> _enumBaseOptions = Array.Empty<BenchEnumOption>();

    /// <summary>反馈行的分段文案（值 / 时延 / 差值），由缓存后的 RebuildFeedbackText 统一写。</summary>
    private string _feedbackValueText = "—";
    private string _feedbackAgeText = string.Empty;
    private string? _feedbackDeltaText;

    // 33ms 视图 tick：值、分支、停更态、时延（0.1s 粒度）都没变时文本必然相同。
    // 缓存这些输入避免每拍重新插值分配字符串（热路径，见 RefreshFeedback）。
    private bool _textCacheValid;
    private double? _renderedFeedback;
    private long _renderedAgeBucket;
    private bool _renderedActive;
    private bool _renderedStale;
    private bool _renderedUndecodable;

    public BenchCardViewModel(
        BenchCardRole role, string messageName, string signalName, Signal? signal,
        IReadOnlyDictionary<string, ValueTable>? tables, double? feedback,
        BenchControlKind? userControlKind = null)
    {
        Role = role;
        MessageName = messageName;
        // 身份来自持久化名：signal 缺失时仍能按名字重绑（DBC 重载恢复）。
        _signalName = signalName;
        _tables = tables;
        _userControlKind = userControlKind;
        Signal = signal;
        // 先定形态再取初值：反向范围时 Slider 会退化为 Numeric，初值必须按最终形态算。
        ControlKind = ResolveControlKind(signal, tables);
        // 初值按「生效形态」取：用户选了 Enum 时，重开面板要按 VAL_ 表取初值，
        // 而不是按 DBC 推导出的 Numeric 取 DBC 下限。
        // 这里先算一次只是为了 InitialValue；_isMismatched 尚未定稿，不能在此时调
        // RefreshEffectiveControlKind（它读 IsMismatched），ctor 末尾会再算一次覆盖。
        _effectiveControlKind = BenchControlKindResolver.ResolveForCard(
            role, signal, tables, userControlKind);
        _value = signal is null
            ? 0
            : BenchControlKindResolver.InitialValue(
                signal, _effectiveControlKind ?? ControlKind, feedback, tables);
        (IsSendable, SendableReason) = ResolveSendability(signal);
        BranchTag = BranchTagOf(signal);
        _feedback = feedback;
        _feedbackAgeMs = feedback is null ? null : 0;
        _enumBaseOptions = EnumOptionsOf(signal, tables);
        RefreshEnumOptions();
        // 没有信号定义即失配（灰显），但卡片不被删除，重载匹配后由 Rebind 恢复。
        _isMismatched = signal is null;
        _mismatchNote = signal is null ? "DBC 中已不存在" : null;
        TrendBuffers = new[] { new BenchTrendBuffer() };
        TrendSignalNames = new[] { signalName };
        _trendSignals = new[] { signal };
        _trendSignalUnits = new[] { signal?.Unit ?? string.Empty };
        // 生效形态必须在 _isMismatched 定稿之后再算：RefreshEffectiveControlKind 读 IsMismatched 属性。
        RefreshEffectiveControlKind();
        RebuildFeedbackText();
    }

    public BenchCardRole Role { get; }
    public string MessageName { get; }
    public string SignalName => _signalName;
    public BenchControlKind ControlKind { get; private set; }
    public bool IsSendable { get; private set; }

    /// <summary>
    /// 是否进入发送计划：控制卡 + 已武装 + 未失配 + 可发送。
    /// 组头计数（<see cref="BenchGroupViewModel.ArmedCount"/>）与计划构建共用这一个谓词，
    /// 避免两处各写一份条件后在维护时分叉。
    /// 注意：这是无变更通知的计算属性，只供代码读取，不要直接绑定到 UI。
    /// </summary>
    public bool IsInPlan => Role == BenchCardRole.Ctrl && IsArmed && IsSendable && !IsMismatched;
    public string? SendableReason { get; private set; }
    public string? BranchTag { get; private set; }

    /// <summary>用户选择的形态（布局持久化用）。null = 未选择，按 DBC 推导。</summary>
    public BenchControlKind? UserControlKind
    {
        get => _userControlKind;
        set
        {
            if (_userControlKind == value) return;
            _userControlKind = value;
            RefreshEffectiveControlKind();
            OnPropertyChanged();
            ControlKindChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>生效形态。null = 不渲染图形控件，用大号读回值。</summary>
    public BenchControlKind? EffectiveControlKind => _effectiveControlKind;

    /// <summary>监视卡且量程有效、未失配时，可以渲染图形控件。</summary>
    public bool CanShowGraphical => _canShowGraphical;

    /// <summary>量程无效时的说明（仅监视卡）。不复用 <see cref="SendableReason"/>——它在监视卡上被 XAML 隐藏。</summary>
    public string? RangeInvalidNote => _rangeInvalidNote;

    /// <summary>
    /// 用户改形态时触发（视图据此重绘与落盘）。
    /// DBC 重载不触发此事件：<see cref="Rebind"/> 只通过属性通知刷新形态，避免每次重载都落盘。
    /// </summary>
    public event EventHandler? ControlKindChanged;

    /// <summary>主信号的趋势缓冲（= <see cref="TrendBuffers"/>[0]，一期单信号兼容入口）。</summary>
    public BenchTrendBuffer TrendBuffer => TrendBuffers[0];

    /// <summary>
    /// 每条线的缓冲，主信号在 [0]。引用在 <see cref="SetOverlaySignals"/> 里整体替换，
    /// 运行期只 Append/Clear，不增删——控件按索引遍历，零查表。
    /// </summary>
    public IReadOnlyList<BenchTrendBuffer> TrendBuffers { get; private set; }

    /// <summary>与 <see cref="TrendBuffers"/> 同序的信号名（主信号在前）。</summary>
    public IReadOnlyList<string> TrendSignalNames { get; private set; }

    /// <summary>
    /// 与 <see cref="TrendBuffers"/> 同序的单位，供趋势图例的悬停提示用。
    /// 图例本身放不下单位（spec §5.4），而叠加线的单位没有别处可看——
    /// 大号读回值与卡片 ToolTip 都只显示主信号。
    /// </summary>
    public IReadOnlyList<string> TrendSignalUnits => _trendSignalUnits;

    /// <summary>与 <see cref="TrendSignalNames"/> 同步更新；未解析到定义时该位为空串。</summary>
    private IReadOnlyList<string> _trendSignalUnits = Array.Empty<string>();

    /// <summary>当前趋势线数量（含主信号）。</summary>
    public int TrendLineCount => TrendBuffers.Count;

    /// <summary>
    /// 与 <see cref="TrendBuffers"/> 同序的信号解码定义。null 元素表示该名字在当前 DBC 里
    /// 解析不到——该线写缺口，但槽位保留，信号恢复后能自动复位。
    /// </summary>
    internal IReadOnlyList<Signal?> TrendSignals => _trendSignals;

    /// <summary>
    /// 按当前报文重解每条线的信号定义；名字不在报文里的线置 null（写缺口）。
    /// DBC 重载与叠加信号变更后都要调用，否则解码用的是上一份 DBC 的定义。
    /// </summary>
    internal void ResolveTrendSignals(Message message)
    {
        ArgumentNullException.ThrowIfNull(message);

        var next = TrendSignalNames
            .Select(n => (Signal?)message.Signals.FirstOrDefault(s => s.Name == n))
            .ToArray();

        // 逐线比较定义：值域/缩放变了时旧样本不可比，只清该线（不清整卡）。
        // 主信号的清理由 Rebind 负责，这里从 1 开始，避免双重清理把主信号也误清。
        for (var i = 1; i < next.Length && i < _trendSignals.Count; i++)
        {
            if (_trendSignals[i] is { } old && next[i] is { } fresh
                && IsDefinitionChanged(old, fresh))
            {
                TrendBuffers[i].Clear();
            }
        }

        _trendSignals = next;
        // 单位跟着定义走：DBC 重载改了单位，图例提示必须跟着变。
        _trendSignalUnits = next.Select(s => s?.Unit ?? string.Empty).ToArray();

        // spec §3.3：缺定义的叠加线不能静默丢弃，也不能重置整卡——槽位保留、持续写缺口，
        // 并在卡头写明「叠加信号 X 不在报文 Y 内」，否则用户只看到一条断线却不知道为什么。
        OverlayMismatchNote = BuildOverlayMismatchNote(next);

        OnPropertyChanged(nameof(TrendSignalUnits));
        OnPropertyChanged(nameof(TrendRevision));
    }

    /// <summary>
    /// 拼卡头提示。主信号（索引 0）缺失属于整卡失配，由 <see cref="MismatchNote"/> 表达，
    /// 不在这里重复；只报告附加线的缺失。
    /// </summary>
    private string? BuildOverlayMismatchNote(IReadOnlyList<Signal?> resolved)
    {
        List<string>? missing = null;
        for (var i = 1; i < resolved.Count; i++)
        {
            if (resolved[i] is null) (missing ??= new List<string>()).Add(TrendSignalNames[i]);
        }
        if (missing is null) return null;

        return missing.Count == 1
            ? $"叠加信号 {missing[0]} 不在报文 {MessageName} 内"
            : $"叠加信号 {string.Join("、", missing)} 不在报文 {MessageName} 内";
    }

    /// <summary>
    /// 一次性替换叠加信号与配套缓冲。卡片实例、身份、设值、武装、反馈全部不变。
    /// 只在 UI 线程调用；调用方负责先校验信号存在于同报文内。
    /// </summary>
    internal void SetOverlaySignals(IReadOnlyList<string> overlayNames)
    {
        var names = new List<string>(1 + overlayNames.Count) { SignalName };
        names.AddRange(overlayNames);

        TrendSignalNames = names.ToArray();
        // 缓冲整体重建：旧样本的值域与单位可能完全不同，沿用会画出误导曲线。
        TrendBuffers = names.Select(_ => new BenchTrendBuffer()).ToArray();
        // 解码定义由调用方随后用 ResolveTrendSignals 填：本方法不知道当前报文。
        // 在此之前全为 null = 全部写缺口，绝不沿用主信号的定义去解叠加线。
        _trendSignals = new Signal?[names.Count];
        // 叠加线的单位在定义解析前一律为空串：绝不用主信号的单位去顶替叠加线。
        // 但主信号（索引 0）的单位此刻是已知的——它不随叠加配置变化，不能一起清掉，
        // 否则「空叠加」路径（ApplyOverlaySignals 直接 return、不补 ResolveTrendSignals）
        // 会让最常见的单线趋势卡永远显示不出主信号单位。
        _trendSignalUnits = names
            .Select((_, i) => i == 0 ? Signal?.Unit ?? string.Empty : string.Empty)
            .ToArray();
        _trendLastValidAtMs = null;
        TrendLastValidAgeMs = null;
        // 换成空叠加时调用方不会再调 ResolveTrendSignals，提示必须在这里清掉，
        // 否则「取消叠加」后卡头还挂着一条已经不存在的缺失说明。
        OverlayMismatchNote = null;

        OnPropertyChanged(nameof(TrendBuffers));
        OnPropertyChanged(nameof(TrendSignalNames));
        OnPropertyChanged(nameof(TrendSignalUnits));
        OnPropertyChanged(nameof(TrendLineCount));
        OnPropertyChanged(nameof(TrendBuffer));
        OnPropertyChanged(nameof(TrendRevision));
        OnPropertyChanged(nameof(TrendLastValidAgeMs));
        OnPropertyChanged(nameof(GraphicalToolTip));
    }

    /// <summary>缓冲版本透传，供控件判断是否需要重绘。</summary>
    public int TrendRevision => TrendBuffer.Revision;

    /// <summary>趋势缓冲推进后通知视图重绘（<see cref="TrendRevision"/> 是计算属性）。</summary>
    internal void NotifyTrendRevision() => OnPropertyChanged(nameof(TrendRevision));

    /// <summary>
    /// 最后有效趋势样本距「采样时刻」的毫秒数；从未有过有效样本时为 null。
    /// 供趋势卡 ToolTip 用（spec §4.2 最低要求：必须能看出断在哪、断了多久）。
    /// </summary>
    public long? TrendLastValidAgeMs { get; private set; }

    /// <summary>
    /// 采样时记录趋势样本的可绘制性。必须在 <see cref="TrendBuffer"/>.Append 的同一处调用，
    /// 否则 ToolTip 的「最后有效样本」与曲线实际画出的点会不一致。
    /// <para>
    /// 缺口样本也要记 <paramref name="nowMs"/>：时延按「最近一次采样时刻」算，
    /// 而不是按最后有效样本算，否则停更后年龄会永远停在 0。
    /// </para>
    /// </summary>
    internal void NoteTrendSample(bool hasValue, long nowMs)
    {
        if (hasValue) _trendLastValidAtMs = nowMs;
        TrendLastValidAgeMs = _trendLastValidAtMs is { } last ? nowMs - last : null;
        OnPropertyChanged(nameof(TrendLastValidAgeMs));
        OnPropertyChanged(nameof(GraphicalToolTip));
    }

    /// <summary>
    /// 图形控件的 ToolTip 文案（spec §4.2 三态表）。
    /// <para>
    /// 放在 VM 而非控件：文案需要信号名、单位、时延与四态，这些只有 VM 持有；
    /// 控件只看得到 <see cref="Value"/> 与 <see cref="DisplayState"/>。
    /// </para>
    /// <para>
    /// 趋势卡额外追加最后有效样本时延——用户看到断线才知道断在哪。
    /// </para>
    /// </summary>
    public string GraphicalToolTip
    {
        get
        {
            var name = SignalName;
            var unit = Signal?.Unit ?? string.Empty;
            var unitSuffix = string.IsNullOrWhiteSpace(unit) ? string.Empty : $" {unit}";

            string text;
            if (DisplayState == BenchDisplayState.Undecodable)
            {
                text = $"{name}（暂无数据）";
            }
            else if (FeedbackValue is not { } value || double.IsNaN(value))
            {
                text = $"{name}（暂无数据）";
            }
            else if (_feedbackStale)
            {
                text = $"{name} {value:0.###}{unitSuffix}（{FormatAge(_feedbackAgeMs)} 前未收到）";
            }
            else
            {
                text = $"{name} {value:0.###}{unitSuffix}";
            }

            // 趋势卡：断线时用户必须知道最后有效样本是多久以前。
            if (EffectiveControlKind == BenchControlKind.Trend)
            {
                text += TrendLastValidAgeMs is { } age
                    ? $" · 最后有效样本 {FormatAge(age)} 前"
                    : " · 暂无有效样本";
            }

            return text;
        }
    }

    /// <summary>
    /// 当前反馈数值形式；无值 <c>NaN</c>。停更时保留最后值。
    /// <para>
    /// <b>必须从 <see cref="FeedbackValue"/> 派生</b>（spec §7.1）：它在分支未激活时返回 null，
    /// 直接读 <c>_feedback</c> 会让未激活分支的卡显示别的分支的值。
    /// </para>
    /// </summary>
    public double FeedbackNumeric => FeedbackValue ?? double.NaN;

    /// <summary>
    /// 显示状态，按 spec §4.4 优先级判定。控件只认这个枚举，不自行解释布尔组合。
    /// </summary>
    public BenchDisplayState DisplayState
    {
        get
        {
            if (_feedbackUndecodable) return BenchDisplayState.Undecodable;
            // 用 FeedbackValue 而非 _feedback：它在分支未激活时返回 null，
            // 与 FeedbackNumeric 同源。否则「停更 + 分支未激活」会报 Stale 却给出 NaN，
            // 控件拿到自相矛盾的契约（spec §4.4 的 Value 即 FeedbackNumeric）。
            if (FeedbackValue is not { } value || double.IsNaN(value)) return BenchDisplayState.NoData;
            return _feedbackStale ? BenchDisplayState.Stale : BenchDisplayState.Normal;
        }
    }

    /// <summary>
    /// Enum 控件的可选项（`raw — text`，按 raw 升序）；当前值不在 VAL_ 表内时，
    /// 末尾追加一条 `raw (未定义)`，保证 ComboBox 永远有选中项、不会把 Value 写空。
    /// </summary>
    public IReadOnlyList<BenchEnumOption> EnumOptions { get; private set; } = Array.Empty<BenchEnumOption>();

    /// <summary>
    /// 当前枚举选中项。未定义值也有合成项；回写只写 <see cref="BenchEnumOption.Raw"/>，
    /// 绝不把 <see cref="Value"/> 置回 null / 0（spec §5.3）。
    /// </summary>
    public BenchEnumOption? SelectedEnumOption
    {
        get => EnumOptions.FirstOrDefault(o => o.Raw == Value);
        set
        {
            if (value is { } option && option.Raw != Value) Value = option.Raw;
        }
    }

    /// <summary>
    /// Toggle 控件旁的状态文本：有值表时取 VAL_ 标签，否则 0/1。
    /// 值控件本身是 CheckBox；这里只负责可读文字（spec §5.3）。
    /// </summary>
    public string ToggleStateText
    {
        get
        {
            var on = Value != 0;
            if (Signal?.ValueTableName is { } name
                && _tables is not null
                && _tables.TryGetValue(name, out var table)
                && table.Entries.TryGetValue(on ? 1L : 0L, out var label))
            {
                return label;
            }
            return on ? "1" : "0";
        }
    }

    /// <summary>无符号整型才提供 hex 切换（Float/Double 不提供，spec §5.3）。</summary>
    public bool CanToggleHex => Signal is { Factor: not 0 } s
        && s.ValueType == PeakCan.HIL.Core.Dbc.ValueType.Unsigned
        && s.Min != s.Max;

    /// <summary>数值步进 = |Factor|（spec §6）；Factor=0 时退化为 1，仅让按钮不卡死。</summary>
    public double Step => Signal is { } s && s.Factor != 0 ? Math.Abs(s.Factor) : 1;

    /// <summary>
    /// Slider 步进 = |Factor|（spec §6）。只在 Factor &gt; 0 时启用：负步长无法
    /// 传给 WPF Slider，0 会让 SnapToTick 卡死在原值。
    /// </summary>
    public double SliderTickFrequency => Signal is { Factor: > 0 } s ? s.Factor : 0;

    /// <summary>Slider 是否吸附到 <see cref="SliderTickFrequency"/>（仅 Factor &gt; 0）。</summary>
    public bool IsSliderSnapToTick => Signal is { Factor: > 0 };

    /// <summary>
    /// 数值框显示文本。getter：hex 模式显示 raw，否则显示物理值；setter 直接提交
    /// （XAML 用 Explicit 触发，Enter/失焦才调用，spec §5.3）。
    /// </summary>
    public string DisplayValueText
    {
        get => FormatValue();
        set => CommitText(value);
    }

    /// <summary>反馈值（含单位/VAL_ 文本）；与 <see cref="FeedbackText"/> 同源但可分段着色。</summary>
    public string FeedbackValueText => _feedbackValueText;

    /// <summary>反馈时延文案：`0.12s 前` / `1.8s 前未收到` / `当前分支未激活`。</summary>
    public string FeedbackAgeText => _feedbackAgeText;

    /// <summary>反馈与设定值的差值（停更/分支未激活/无反馈时为 null）。</summary>
    public string? FeedbackDeltaText => _feedbackDeltaText;

    /// <summary>反馈是否停更（XAML 用它把时延文字转灰）。</summary>
    public bool FeedbackIsStale => _feedbackStale;

    [ObservableProperty] private Signal? _signal;
    [ObservableProperty] private double _value;
    [ObservableProperty] private bool _isArmed;
    [ObservableProperty] private bool _isMismatched;
    [ObservableProperty] private string? _mismatchNote;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private bool _isHex;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private string? _editError;

    /// <summary>
    /// 叠加信号在当前 DBC 里解析不到时的卡头提示（spec §3.3）。
    /// 多个叠加信号同时缺失时按「、」并列；全部解析得到时为 null。
    /// 与 <see cref="MismatchNote"/> 分开：那是主信号缺失（整卡失配），
    /// 这里只影响附加线，卡片本身仍然可用。
    /// </summary>
    [ObservableProperty] private string? _overlayMismatchNote;

    /// <summary>
    /// 图形控件是否处于解锁（可拖拽设值）态（phase2 §7.2）。
    /// 默认锁定；用户显式解锁后，五条自动锁回路径把它置回 false。
    /// 只对控制卡的 Gauge/Bar 形态有意义，监视卡永远为 false。
    /// </summary>
    [ObservableProperty] private bool _isGraphicallyUnlocked;

    partial void OnIsSelectedChanged(bool value)
    {
        // 锁回路径之六：失去选中。选中是卡片的属性，所以由这里驱动，
        // 控件自己的五条路径（松手/Esc/失活/卸载/禁用）覆盖不到。
        if (!value) IsGraphicallyUnlocked = false;
    }

    partial void OnIsHexChanged(bool value)
    {
        // 不在这里清 EditError：切换 hex/dec 不能把刚才的越界/解析错误悄悄吞掉，
        // 错误保留到用户下一次编辑或成功提交（spec §5.3）。
        OnPropertyChanged(nameof(DisplayValueText));
    }

    /// <summary>反馈是否无法解码（XAML/测试用来确认显示的是「—」而不是旧值）。</summary>
    public bool FeedbackIsUndecodable => _feedbackUndecodable;

    // 分支未激活或无法解码时都不暴露任何反馈值/时延：消费者（差值、图表）读不到不可信数据。
    public double? FeedbackValue => IsBranchActive && !_feedbackUndecodable ? _feedback : null;
    public long? FeedbackAgeMs => IsBranchActive && !_feedbackUndecodable ? _feedbackAgeMs : null;

    [ObservableProperty] private string _feedbackText = "—";

    [ObservableProperty] private bool _isBranchActive = true;

    /// <summary>武装或值变化：面板用它重发计划快照并清组错误。</summary>
    public event EventHandler? ValueOrArmChanged;

    partial void OnValueChanged(double value)
    {
        OnPropertyChanged(nameof(ToggleStateText));
        OnPropertyChanged(nameof(DisplayValueText));
        RefreshEnumOptions();
        // 差值依赖「设定值 - 反馈值」，改值后必须立即重算。
        RebuildFeedbackText(force: true);
        RaiseChange();
    }
    partial void OnIsArmedChanged(bool value) => RaiseChange();

    /// <summary>分支激活状态变化时反馈文案与派生值都要跟着切换（未激活 → 「—」）。</summary>
    partial void OnIsBranchActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(FeedbackValue));
        OnPropertyChanged(nameof(FeedbackAgeMs));
        RebuildFeedbackText();
    }

    private void RaiseChange()
    {
        if (_suppressChange) return;
        ValueOrArmChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 反馈刷新：值 + 时延 + 停更态一次写入（停更态由调用方一并传入，避免
    /// ApplyFeedback→MarkStale 每拍重建两次文案）。分支未激活时显示「—」。
    /// </summary>
    public void ApplyFeedback(double? value, long ageMs, bool stale = false)
    {
        var previousValue = _feedback;
        var previousAge = _feedbackAgeMs;
        var wasUndecodable = _feedbackUndecodable;
        _feedback = value;
        _feedbackAgeMs = value is null ? null : ageMs;
        _feedbackStale = stale;
        _feedbackUndecodable = false;
        // 值/时延没变就不通知：33ms 一拍里绝大多数卡的值是稳定的。
        // 从「无法解码」恢复时即使值恰好相同也必须通知（派生值从 null 变回数字）。
        if (!Nullable.Equals(previousValue, _feedback) || wasUndecodable)
            OnPropertyChanged(nameof(FeedbackValue));
        if (previousAge != _feedbackAgeMs || wasUndecodable)
            OnPropertyChanged(nameof(FeedbackAgeMs));
        if (wasUndecodable) OnPropertyChanged(nameof(FeedbackIsUndecodable));
        RebuildFeedbackText();
    }

    public void MarkStale()
    {
        _feedbackStale = true;
        RebuildFeedbackText();
    }

    /// <summary>
    /// spec §8 L273：信号位超出载荷，无法解码。清空反馈展示（「—」），
    /// 直到下一帧能解码为止；旧值不得继续以停更态显示。
    /// </summary>
    public void MarkUndecodable()
    {
        if (_feedbackUndecodable) return;
        _feedbackUndecodable = true;
        _feedbackStale = false;
        OnPropertyChanged(nameof(FeedbackIsUndecodable));
        OnPropertyChanged(nameof(FeedbackValue));
        OnPropertyChanged(nameof(FeedbackAgeMs));
        RebuildFeedbackText();
    }

    public void SetBranchActive(bool active) => IsBranchActive = active;

    public void SetMismatch(string? note, Signal? signal = null) => Rebind(signal, null, note);

    /// <summary>DBC 重载重绑：signal 为 null = 失配；不清武装、不清值。</summary>
    public void Rebind(Signal? signal, IReadOnlyDictionary<string, ValueTable>? tables, string? mismatchNote)
    {
        // DBC 重载必须取消编辑并锁回（spec §7.2 锁回表最后一行）。
        // phase2 起卡片不再被替换实例，模板不会卸载，Unloaded 锁回路径不会触发，
        // 必须在这里显式清——否则重载后控件仍处于可拖拽状态。
        IsGraphicallyUnlocked = false;

        _suppressChange = true;
        try
        {
            // VAL_ 表可能随 DBC 重载变化；即使信号缺失也要换新表，避免继续渲染旧标签。
            _tables = tables ?? _tables;
            // 无信号即失配，不依赖每个调用方都记得传 note；调用方给的 note 优先。
            var effectiveNote = mismatchNote ?? (signal is null ? "DBC 中已不存在" : null);

            if (signal is not null)
            {
                // spec §5.4 第 3 条：失配恢复时旧值域与新值域不可比，一律清。
                // IsMismatched 此刻还是上一次的值（本方法末尾才更新），能区分「恢复」与「普通重载」。
                var wasMismatched = IsMismatched;
                // spec §5.4 第 2 条：定义变化时值域不可比，旧样本会画出假信号。
                // 逐字段比较而非「任何重载都清」——定义没变时趋势应当保留。
                // 必须在 Signal = signal 之前算：之后旧定义就丢了。
                var definitionChanged = IsDefinitionChanged(Signal, signal);

                Signal = signal;
                if (wasMismatched || definitionChanged) ClearTrendForRebind();
                ControlKind = ResolveControlKind(signal, _tables);
                BranchTag = BranchTagOf(signal);
                OnPropertyChanged(nameof(ControlKind));
                OnPropertyChanged(nameof(BranchTag));
            }
            else
            {
                // spec §5.4 第 1 条：失配后值域不再可信。
                // 注意 Signal 保留失配前的旧值（SetMismatch 走本分支），
                // 失配恢复时 IsDefinitionChanged 仍能拿旧定义与新定义比较。
                ClearTrendForRebind();
                // 失配时叠加线的缺失说明已过期：报文/主信号都没了，
                // 「叠加信号 X 不在报文 Y 内」和「报文已不存在」同时显示会自相矛盾。
                // 正常路径由 ResolveTrendSignals 重算，但失配分支根本不会走到那里。
                OverlayMismatchNote = null;
            }

            // 清除失配时按现有信号重新判定可发送性，让重载后恢复匹配的卡片能重新武装。
            var effective = signal ?? Signal;
            // 值表/信号可能随重载变化：枚举条目、toggle 文案、hex 能力都跟着换。
            _enumBaseOptions = EnumOptionsOf(effective, _tables);
            RefreshEnumOptions();
            OnPropertyChanged(nameof(ToggleStateText));
            OnPropertyChanged(nameof(DisplayValueText));
            OnPropertyChanged(nameof(CanToggleHex));
            OnPropertyChanged(nameof(Step));
            OnPropertyChanged(nameof(SliderTickFrequency));
            OnPropertyChanged(nameof(IsSliderSnapToTick));
            if (effective is not null && effectiveNote is null)
            {
                (IsSendable, SendableReason) = ResolveSendability(effective);
            }
            else
            {
                IsSendable = false;
                SendableReason = "信号不在 DBC 中";
            }
            OnPropertyChanged(nameof(IsSendable));
            OnPropertyChanged(nameof(SendableReason));

            IsMismatched = effectiveNote is not null;
            MismatchNote = effectiveNote;
            // 失配路径也要重算：形态与可渲染性都依赖 IsMismatched，必须在它更新之后。
            RefreshEffectiveControlKind();
        }
        finally
        {
            _suppressChange = false;
        }

        // 信号/单位/VAL_ 表可能已换：缓存键不包含它们，必须强制重建。
        RebuildFeedbackText(force: true);
    }

    /// <summary>
    /// DBC 重载前后信号定义是否变过（spec §10 列出的 8 个字段）。
    /// 卡片重绑与本 VM 组的「定义已变更」提示共用同一口径，避免两处判断分叉。
    /// </summary>
    internal static bool IsDefinitionChanged(Signal? oldSignal, Signal newSignal)
        => oldSignal is { } old
           && (old.Factor != newSignal.Factor || old.Offset != newSignal.Offset
               || old.Min != newSignal.Min || old.Max != newSignal.Max
               || old.StartBit != newSignal.StartBit || old.Length != newSignal.Length
               || old.Order != newSignal.Order || old.ValueType != newSignal.ValueType);

    /// <summary>
    /// 清空趋势缓冲。<b>唯一入口</b>：缓冲本体与「最后有效样本时刻」必须同时归零，
    /// 否则 ToolTip 会报一个早已不存在的样本年龄（曲线已空、文案却说 37s 前）。
    /// 同时推进 Revision，让视图在下一拍 Append 之前（≤33 ms）就重绘成空曲线。
    /// </summary>
    public void ClearTrend()
    {
        // 清全部线：只清主信号会让叠加线留着旧值，图例显示的读数与实际数据不符。
        foreach (var buffer in TrendBuffers) buffer.Clear();
        _trendLastValidAtMs = null;
        TrendLastValidAgeMs = null;
        OnPropertyChanged(nameof(TrendRevision));
        OnPropertyChanged(nameof(TrendLastValidAgeMs));
        OnPropertyChanged(nameof(GraphicalToolTip));
    }

    /// <summary>DBC 重载导致值域不可比时清空趋势（spec §5.4 第 1/2/3 条）。</summary>
    private void ClearTrendForRebind() => ClearTrend();

    /// <summary>
    /// 重算生效形态与可渲染性。构造、<see cref="UserControlKind"/> 变化、
    /// <see cref="Rebind"/> 都要调用——漏掉 Rebind 会导致 DBC 重载后形态不更新。
    /// </summary>
    private void RefreshEffectiveControlKind()
    {
        var previous = _effectiveControlKind;
        var previousGraphical = _canShowGraphical;
        var previousNote = _rangeInvalidNote;

        var signal = Signal;
        var hasUsableRange = BenchControlKindResolver.HasUsableRange(signal);

        _canShowGraphical = Role == BenchCardRole.Mon && !IsMismatched && hasUsableRange;

        _effectiveControlKind = BenchControlKindResolver.ResolveForCard(
            Role, signal, _tables, _userControlKind);

        _rangeInvalidNote = Role == BenchCardRole.Mon
            && signal is not null
            && !IsMismatched
            && !hasUsableRange
                ? "量程无效，无法显示仪表"
                : null;

        if (previous != _effectiveControlKind)
        {
            OnPropertyChanged(nameof(EffectiveControlKind));
            // ToolTip 文案里的「最后有效样本」后缀只在趋势形态下出现，
            // 形态变了必须重发，否则切走后仍带着旧后缀。
            OnPropertyChanged(nameof(GraphicalToolTip));
        }
        if (previousGraphical != _canShowGraphical)
            OnPropertyChanged(nameof(CanShowGraphical));
        if (previousNote != _rangeInvalidNote)
            OnPropertyChanged(nameof(RangeInvalidNote));
    }

    private static BenchControlKind ResolveControlKind(
        Signal? signal, IReadOnlyDictionary<string, ValueTable>? tables)
    {
        if (signal is null) return BenchControlKind.Numeric;
        var kind = BenchControlKindResolver.Resolve(signal, tables);
        // 反向范围（Min > Max）只影响 Slider：WPF Slider 不允许 Minimum > Maximum。
        // Toggle/Enum 不依赖上下限顺序，保留原形态；可发送性由 IsSendable 统一拒绝。
        return signal.Min > signal.Max && kind == BenchControlKind.Slider
            ? BenchControlKind.Numeric
            : kind;
    }

    private static (bool Sendable, string? Reason) ResolveSendability(Signal? signal)
    {
        if (signal is null) return (false, "信号不在 DBC 中");
        return BenchControlKindResolver.IsSendable(signal, out var reason)
            ? (true, null)
            : (false, reason);
    }

    private static string? BranchTagOf(Signal? signal)
        => signal is { IsMultiplexed: true, MultiplexValue: { } mux } ? $"m{mux}" : null;

    /// <summary>VAL_ 表 → 有序选项；无表/未解析时返回空（Enum 形态不会出现）。</summary>
    private static IReadOnlyList<BenchEnumOption> EnumOptionsOf(
        Signal? signal, IReadOnlyDictionary<string, ValueTable>? tables)
    {
        if (signal?.ValueTableName is not { } name
            || tables is null
            || !tables.TryGetValue(name, out var table))
        {
            return Array.Empty<BenchEnumOption>();
        }
        return table.Entries
            .OrderBy(e => e.Key)
            .Select(e => new BenchEnumOption(e.Key, $"{FormatRawLabel(e.Key)} — {e.Value}"))
            .ToArray();
    }

    /// <summary>重建下拉条目：表内条目 + （必要时）当前值的「raw (未定义)」合成项。</summary>
    private void RefreshEnumOptions()
    {
        IReadOnlyList<BenchEnumOption> options = _enumBaseOptions;
        if (_enumBaseOptions.Count > 0 && !_enumBaseOptions.Any(o => o.Raw == Value))
        {
            options = _enumBaseOptions
                .Append(new BenchEnumOption(Value, $"{FormatRawLabel(Value)} (未定义)"))
                .ToArray();
        }

        EnumOptions = options;
        OnPropertyChanged(nameof(EnumOptions));
        // 选中项必须重新解析：合成项出现/消失时 ComboBox 需要新的 SelectedItem。
        OnPropertyChanged(nameof(SelectedEnumOption));
    }

    private static string FormatRawLabel(double raw)
        => raw.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>物理值 → DBC raw；仅当可由 raw 精确还原时才用于 hex 显示。</summary>
    private bool TryRawOf(double value, out long raw)
    {
        raw = 0;
        if (Signal is not { Factor: not 0 } signal) return false;
        var scaled = (value - signal.Offset) / signal.Factor;
        if (double.IsNaN(scaled) || scaled < long.MinValue || scaled > long.MaxValue) return false;
        raw = (long)Math.Round(scaled);
        return Math.Abs(raw * signal.Factor + signal.Offset - value) < 1e-9;
    }

    private string FormatValue()
    {
        if (IsHex && TryRawOf(Value, out var raw)) return $"0x{raw:X}";
        return Value.ToString("0.###", CultureInfo.InvariantCulture);
    }

    /// <summary>编辑开始：记录 Esc 回滚基线，并把编辑态文案同步到当前值。</summary>
    public void BeginEdit()
    {
        _editBaseline = Value;
        EditError = null;
        OnPropertyChanged(nameof(DisplayValueText));
    }

    /// <summary>Esc：恢复进入编辑前的值（spec §5.3）。</summary>
    public void CancelEdit()
    {
        EditError = null;
        if (Value != _editBaseline) Value = _editBaseline;
        else OnPropertyChanged(nameof(DisplayValueText));
    }

    /// <summary>
    /// 提交编辑文本。越界/无法解析时只记 <see cref="EditError"/>，不写 Value
    /// （UI 保留用户输入并标红，spec §5.3）。hex 模式按 DBC raw 解析后换算回物理值。
    /// </summary>
    public void CommitText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            EditError = "请输入数值";
            return;
        }

        var trimmed = text.Trim();
        double value;
        if (IsHex)
        {
            if (!TryParseHex(trimmed, out var raw))
            {
                EditError = "无法解析十六进制数值";
                return;
            }
            if (Signal is not { Factor: not 0 } signal)
            {
                EditError = "该信号无法按 hex 编辑";
                return;
            }
            value = raw * signal.Factor + signal.Offset;
        }
        else if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                 && !double.TryParse(trimmed, NumberStyles.Float, CultureInfo.CurrentCulture, out value))
        {
            EditError = "无法解析数值";
            return;
        }

        if (Signal is not { } sig || double.IsNaN(value)
            || value < Math.Min(sig.Min, sig.Max) || value > Math.Max(sig.Min, sig.Max))
        {
            var lo = Signal is { } s ? Math.Min(s.Min, s.Max) : 0;
            var hi = Signal is { } s2 ? Math.Max(s2.Min, s2.Max) : 0;
            EditError = $"取值超出 [{FormatRawLabel(lo)}, {FormatRawLabel(hi)}]";
            return;
        }

        EditError = null;
        if (value != Value) Value = value;
        else OnPropertyChanged(nameof(DisplayValueText));
    }

    private static bool TryParseHex(string text, out long raw)
    {
        raw = 0;
        var digits = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text[2..] : text;
        return digits.Length > 0
            && long.TryParse(digits, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out raw);
    }

    [RelayCommand]
    private void Increase() => StepBy(+Step);

    [RelayCommand]
    private void Decrease() => StepBy(-Step);

    [RelayCommand]
    private void ToggleHex()
    {
        if (CanToggleHex) IsHex = !IsHex;
    }

    private void StepBy(double delta)
    {
        if (Signal is not { } signal) return;
        var lo = Math.Min(signal.Min, signal.Max);
        var hi = Math.Max(signal.Min, signal.Max);
        var next = Math.Clamp(Value + delta, lo, hi);
        if (next != Value) Value = next;
    }

    private void RebuildFeedbackText(bool force = false)
    {
        // 时延文案的缓存键：新鲜/停更都显示「X.XXs」，所以桶不能只在停更时生效。
        // <1s 显示两位小数（0.12s），≥1s 显示一位（1.8s），与 spec §5.3 示例一致。
        var ageBucket = IsBranchActive && _feedbackAgeMs is { } age
            ? (age < 1000 ? age / 10 : age / 100)
            : 0L;
        if (!force && _textCacheValid
            && _renderedFeedback == _feedback
            && _renderedAgeBucket == ageBucket
            && _renderedActive == IsBranchActive
            && _renderedStale == _feedbackStale
            && _renderedUndecodable == _feedbackUndecodable)
        {
            return;
        }
        _textCacheValid = true;
        _renderedFeedback = _feedback;
        _renderedAgeBucket = ageBucket;
        _renderedActive = IsBranchActive;
        _renderedStale = _feedbackStale;
        _renderedUndecodable = _feedbackUndecodable;

        // DisplayState / FeedbackNumeric 派生自上面这批缓存键输入；在分支早退之前统一通知，
        // 否则「Normal → NoData」和分支未激活这类早退路径会漏发，UI 不重绘。
        // 注意：TrendRevision 不在这里发——它由 Task 10 的 NotifyTrendRevision 在 Append/Clear 后发，
        // 挂在文本重建上会让「缓冲没变」也触发重绘，且会掩盖漏调通知的 bug。
        OnPropertyChanged(nameof(DisplayState));
        OnPropertyChanged(nameof(FeedbackNumeric));
        // ToolTip 文案由同一批输入（四态 + 值 + 时延）决定，必须与它们同时刷新，
        // 否则停更时 ToolTip 仍显示「正常」文案。
        OnPropertyChanged(nameof(GraphicalToolTip));

        // 无法解码：显示「—」，不保留上一帧的旧值（spec §8 L273）。
        if (_feedbackUndecodable)
        {
            SetFeedbackParts("—", string.Empty, null);
            FeedbackText = "—";
            return;
        }
        if (_feedback is null)
        {
            SetFeedbackParts("—", string.Empty, null);
            FeedbackText = "—";
            return;
        }
        if (!IsBranchActive)
        {
            SetFeedbackParts("—", "当前分支未激活", null);
            FeedbackText = "— · 当前分支未激活";
            return;
        }

        var unit = Signal?.Unit ?? "";
        var text = $"{_feedback.Value:0.###} {unit}".Trim();
        if (Signal?.ValueTableName is { } tableName
            && _tables is not null
            && _tables.TryGetValue(tableName, out var table))
        {
            text = table.Entries.TryGetValue((long)_feedback.Value, out var label)
                ? $"{label} ({text})"
                : $"{_feedback.Value:0.###} (未定义)";
        }

        // 差值只在新鲜反馈时显示（停更时数值不可信，spec §5.3）。
        SetFeedbackParts(
            text,
            _feedbackStale
                ? $"{FormatAge(_feedbackAgeMs)} 前未收到"
                : $"{FormatAge(_feedbackAgeMs)} 前",
            _feedbackStale ? null : FormatDelta(_feedback.Value - Value));
        FeedbackText = _feedbackStale ? $"{text} · {FormatAge(_feedbackAgeMs)} 前未收到" : text;
    }

    private void SetFeedbackParts(string valueText, string ageText, string? deltaText)
    {
        var changed = _feedbackValueText != valueText
            || _feedbackAgeText != ageText
            || _feedbackDeltaText != deltaText;
        _feedbackValueText = valueText;
        _feedbackAgeText = ageText;
        _feedbackDeltaText = deltaText;
        if (changed)
        {
            OnPropertyChanged(nameof(FeedbackValueText));
            OnPropertyChanged(nameof(FeedbackAgeText));
            OnPropertyChanged(nameof(FeedbackDeltaText));
        }
        OnPropertyChanged(nameof(FeedbackIsStale));
    }

    private static string FormatDelta(double delta)
    {
        if (Math.Abs(delta) < 5e-10) return "差 0";
        var sign = delta > 0 ? "+" : "−";
        return $"差 {sign}{Math.Abs(delta):0.###}";
    }

    private static string FormatAge(long? ageMs)
    {
        if (ageMs is not { } ms) return "—";
        return ms < 1000
            ? FormattableString.Invariant($"{ms / 1000.0:0.00}s")
            : FormattableString.Invariant($"{ms / 1000.0:0.0}s");
    }
}
