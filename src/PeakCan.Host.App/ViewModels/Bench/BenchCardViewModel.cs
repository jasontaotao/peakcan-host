using CommunityToolkit.Mvvm.ComponentModel;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models.Bench;

namespace PeakCan.Host.App.ViewModels.Bench;

/// <summary>
/// 单卡。武装、值与反馈是会话态；控件形态由 DBC 定义决定且不可改。
/// </summary>
public sealed partial class BenchCardViewModel : ObservableObject
{
    private IReadOnlyDictionary<string, ValueTable>? _tables;
    private double? _feedback;
    private long? _feedbackAgeMs;
    private bool _feedbackStale;
    private bool _suppressChange;

    public BenchCardViewModel(
        BenchCardRole role, string messageName, Signal? signal,
        IReadOnlyDictionary<string, ValueTable>? tables, double? feedback)
    {
        Role = role;
        MessageName = messageName;
        _tables = tables;
        Signal = signal;
        // 先定形态再取初值：反向范围会被强制为 Numeric，初值必须按最终形态算。
        ControlKind = ResolveControlKind(signal, tables);
        _value = signal is null
            ? 0
            : BenchControlKindResolver.InitialValue(signal, ControlKind, feedback, tables);
        (IsSendable, SendableReason) = ResolveSendability(signal);
        BranchTag = BranchTagOf(signal);
        _feedback = feedback;
        _feedbackAgeMs = feedback is null ? null : 0;
        RebuildFeedbackText();
    }

    public BenchCardRole Role { get; }
    public string MessageName { get; }
    public string SignalName => Signal?.Name ?? "(missing)";
    public BenchControlKind ControlKind { get; private set; }
    public bool IsSendable { get; private set; }
    public string? SendableReason { get; private set; }
    public string? BranchTag { get; private set; }

    [ObservableProperty] private Signal? _signal;
    [ObservableProperty] private double _value;
    [ObservableProperty] private bool _isArmed;
    [ObservableProperty] private bool _isMismatched;
    [ObservableProperty] private string? _mismatchNote;
    [ObservableProperty] private string? _error;

    public double? FeedbackValue => _feedback;
    public long? FeedbackAgeMs => _feedbackAgeMs;

    [ObservableProperty] private string _feedbackText = "—";

    [ObservableProperty] private bool _isBranchActive = true;

    /// <summary>武装或值变化：面板用它重发计划快照并清组错误。</summary>
    public event EventHandler? ValueOrArmChanged;

    partial void OnValueChanged(double value) => RaiseChange();
    partial void OnIsArmedChanged(bool value) => RaiseChange();

    // SignalName 由 Signal 派生，需要手动通知（源生成器只通知 Signal 本身）。
    partial void OnSignalChanged(Signal? value) => OnPropertyChanged(nameof(SignalName));

    /// <summary>分支激活状态变化时反馈文案要跟着切换（未激活 → 「—」）。</summary>
    partial void OnIsBranchActiveChanged(bool value) => RebuildFeedbackText();

    private void RaiseChange()
    {
        if (_suppressChange) return;
        ValueOrArmChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>反馈刷新：值 + 时延；分支未激活时显示「—」。</summary>
    public void ApplyFeedback(double? value, long ageMs)
    {
        _feedback = value;
        _feedbackAgeMs = value is null ? null : ageMs;
        _feedbackStale = false;
        OnPropertyChanged(nameof(FeedbackValue));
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
            if (signal is not null)
            {
                _tables = tables ?? _tables;
                Signal = signal;
                ControlKind = ResolveControlKind(signal, _tables);
                BranchTag = BranchTagOf(signal);
                OnPropertyChanged(nameof(ControlKind));
                OnPropertyChanged(nameof(BranchTag));
            }

            // 失配时卡片没有任何可用定义；清除失配则按现有信号重新判定可发送性，
            // 让重载后恢复匹配的卡片能重新武装。
            var effective = signal ?? Signal;
            if (effective is not null && mismatchNote is null)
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

            IsMismatched = mismatchNote is not null;
            MismatchNote = mismatchNote;
        }
        finally
        {
            _suppressChange = false;
        }

        RebuildFeedbackText();
    }

    private static BenchControlKind ResolveControlKind(
        Signal? signal, IReadOnlyDictionary<string, ValueTable>? tables)
    {
        if (signal is null) return BenchControlKind.Numeric;
        // 反向范围（Min > Max）一律 Numeric：WPF Slider 不允许 Minimum > Maximum，
        // 且这类信号本来就不允许发送（见 ResolveSendability）。
        if (signal.Min > signal.Max) return BenchControlKind.Numeric;
        return BenchControlKindResolver.Resolve(signal, tables);
    }

    private static (bool Sendable, string? Reason) ResolveSendability(Signal? signal)
    {
        if (signal is null) return (false, "信号不在 DBC 中");
        // 编码器对 Min > Max 的信号会拒绝所有取值，武装它只会每拍红条。
        if (signal.Min > signal.Max) return (false, "DBC 范围上下限写反（Min > Max）");
        return BenchControlKindResolver.IsSendable(signal, out var reason)
            ? (true, null)
            : (false, reason);
    }

    private static string? BranchTagOf(Signal? signal)
        => signal is { IsMultiplexed: true, MultiplexValue: { } mux } ? $"m{mux}" : null;

    private void RebuildFeedbackText()
    {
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
