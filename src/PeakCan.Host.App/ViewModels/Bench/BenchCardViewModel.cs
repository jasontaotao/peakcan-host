using CommunityToolkit.Mvvm.ComponentModel;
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
    private bool _suppressChange;

    // 33ms 视图 tick：值、分支、停更态、时延（0.1s 粒度）都没变时文本必然相同。
    // 缓存这些输入避免每拍重新插值分配字符串（热路径，见 RefreshFeedback）。
    private bool _textCacheValid;
    private double? _renderedFeedback;
    private long _renderedAgeBucket;
    private bool _renderedActive;
    private bool _renderedStale;

    public BenchCardViewModel(
        BenchCardRole role, string messageName, string signalName, Signal? signal,
        IReadOnlyDictionary<string, ValueTable>? tables, double? feedback)
    {
        Role = role;
        MessageName = messageName;
        // 身份来自持久化名：signal 缺失时仍能按名字重绑（DBC 重载恢复）。
        _signalName = signalName;
        _tables = tables;
        Signal = signal;
        // 先定形态再取初值：反向范围时 Slider 会退化为 Numeric，初值必须按最终形态算。
        ControlKind = ResolveControlKind(signal, tables);
        _value = signal is null
            ? 0
            : BenchControlKindResolver.InitialValue(signal, ControlKind, feedback, tables);
        (IsSendable, SendableReason) = ResolveSendability(signal);
        BranchTag = BranchTagOf(signal);
        _feedback = feedback;
        _feedbackAgeMs = feedback is null ? null : 0;
        EnumOptions = EnumOptionsOf(signal, tables);
        // 没有信号定义即失配（灰显），但卡片不被删除，重载匹配后由 Rebind 恢复。
        _isMismatched = signal is null;
        _mismatchNote = signal is null ? "DBC 中已不存在" : null;
        RebuildFeedbackText();
    }

    public BenchCardRole Role { get; }
    public string MessageName { get; }
    public string SignalName => _signalName;
    public BenchControlKind ControlKind { get; private set; }
    public bool IsSendable { get; private set; }
    public string? SendableReason { get; private set; }
    public string? BranchTag { get; private set; }

    /// <summary>Enum 控件的可选项（VAL_ 表按 raw 升序）；无值表时为空。</summary>
    public IReadOnlyList<BenchEnumOption> EnumOptions { get; private set; } = Array.Empty<BenchEnumOption>();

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

    [ObservableProperty] private Signal? _signal;
    [ObservableProperty] private double _value;
    [ObservableProperty] private bool _isArmed;
    [ObservableProperty] private bool _isMismatched;
    [ObservableProperty] private string? _mismatchNote;
    [ObservableProperty] private string? _error;

    // 分支未激活时不暴露任何反馈值/时延：消费者（差值、图表）读不到别的分支的数据。
    public double? FeedbackValue => IsBranchActive ? _feedback : null;
    public long? FeedbackAgeMs => IsBranchActive ? _feedbackAgeMs : null;

    [ObservableProperty] private string _feedbackText = "—";

    [ObservableProperty] private bool _isBranchActive = true;

    /// <summary>武装或值变化：面板用它重发计划快照并清组错误。</summary>
    public event EventHandler? ValueOrArmChanged;

    partial void OnValueChanged(double value)
    {
        OnPropertyChanged(nameof(ToggleStateText));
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
        _feedback = value;
        _feedbackAgeMs = value is null ? null : ageMs;
        _feedbackStale = stale;
        // 值/时延没变就不通知：33ms 一拍里绝大多数卡的值是稳定的。
        if (!Nullable.Equals(previousValue, _feedback))
            OnPropertyChanged(nameof(FeedbackValue));
        if (previousAge != _feedbackAgeMs)
            OnPropertyChanged(nameof(FeedbackAgeMs));
        RebuildFeedbackText();
    }

    public void MarkStale()
    {
        _feedbackStale = true;
        RebuildFeedbackText();
    }

    public void SetBranchActive(bool active) => IsBranchActive = active;

    public void SetMismatch(string? note, Signal? signal = null) => Rebind(signal, null, note);

    /// <summary>DBC 重载重绑：signal 为 null = 失配；不清武装、不清值。</summary>
    public void Rebind(Signal? signal, IReadOnlyDictionary<string, ValueTable>? tables, string? mismatchNote)
    {
        _suppressChange = true;
        try
        {
            // VAL_ 表可能随 DBC 重载变化；即使信号缺失也要换新表，避免继续渲染旧标签。
            _tables = tables ?? _tables;
            // 无信号即失配，不依赖每个调用方都记得传 note；调用方给的 note 优先。
            var effectiveNote = mismatchNote ?? (signal is null ? "DBC 中已不存在" : null);

            if (signal is not null)
            {
                Signal = signal;
                ControlKind = ResolveControlKind(signal, _tables);
                BranchTag = BranchTagOf(signal);
                OnPropertyChanged(nameof(ControlKind));
                OnPropertyChanged(nameof(BranchTag));
            }

            // 清除失配时按现有信号重新判定可发送性，让重载后恢复匹配的卡片能重新武装。
            var effective = signal ?? Signal;
            // 值表/信号可能随重载变化：combo 条目与 toggle 文案都跟着换。
            EnumOptions = EnumOptionsOf(effective, _tables);
            OnPropertyChanged(nameof(EnumOptions));
            OnPropertyChanged(nameof(ToggleStateText));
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
        }
        finally
        {
            _suppressChange = false;
        }

        // 信号/单位/VAL_ 表可能已换：缓存键不包含它们，必须强制重建。
        RebuildFeedbackText(force: true);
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
            .Select(e => new BenchEnumOption(e.Key, e.Value))
            .ToArray();
    }

    private void RebuildFeedbackText(bool force = false)
    {
        // 停更时文案带时延；用 0.1s 桶做缓存键（显示精度就是 0.1s）。
        // 分支未激活/无反馈时文案不含时延，桶固定为 0，避免空转重建。
        var ageBucket = _feedbackStale && IsBranchActive && _feedbackAgeMs is { } age ? age / 100 : 0L;
        if (!force && _textCacheValid
            && _renderedFeedback == _feedback
            && _renderedAgeBucket == ageBucket
            && _renderedActive == IsBranchActive
            && _renderedStale == _feedbackStale)
        {
            return;
        }
        _textCacheValid = true;
        _renderedFeedback = _feedback;
        _renderedAgeBucket = ageBucket;
        _renderedActive = IsBranchActive;
        _renderedStale = _feedbackStale;

        if (_feedback is null) { FeedbackText = "—"; return; }
        if (!IsBranchActive) { FeedbackText = "— · 当前分支未激活"; return; }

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

        FeedbackText = _feedbackStale ? $"{text} · {FormatAge(_feedbackAgeMs)} 前未收到" : text;
    }

    private static string FormatAge(long? ageMs)
        => ageMs is { } ms ? FormattableString.Invariant($"{ms / 1000.0:0.0}s") : "—";
}
