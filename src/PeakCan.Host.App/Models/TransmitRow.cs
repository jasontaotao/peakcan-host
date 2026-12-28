using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.HIL.Core.J1939;

namespace PeakCan.Host.App.Models;

/// <summary>发送列表的一行；只承载输入与运行时结果，不含发送逻辑。</summary>
public sealed partial class TransmitRow : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRaw))]
    [NotifyPropertyChangedFor(nameof(IsDbc))]
    [NotifyPropertyChangedFor(nameof(IsJ1939))]
    [NotifyPropertyChangedFor(nameof(KindLabel))]
    [NotifyPropertyChangedFor(nameof(SummaryId))]
    [NotifyPropertyChangedFor(nameof(SummaryPayload))]
    [NotifyPropertyChangedFor(nameof(IsTpRow))]
    private TransmitRowKind _kind = TransmitRowKind.Raw;

    public bool IsRaw => Kind == TransmitRowKind.Raw;
    public bool IsDbc => Kind == TransmitRowKind.Dbc;
    public bool IsJ1939 => Kind == TransmitRowKind.J1939;

    /// <summary>列表「类型」列显示的中文名（列本身只读，切换在行详情里）。</summary>
    public string KindLabel => Kind switch
    {
        TransmitRowKind.Raw => "原始帧",
        TransmitRowKind.Dbc => "DBC 消息",
        _ => "J1939",
    };

    /// <summary>列表「ID / PGN」列：按行类型显示标识，而不是固定显示 Raw 的 ID。</summary>
    public string SummaryId => Kind switch
    {
        TransmitRowKind.Raw => $"0x{RawId:X}",
        // DBC 的 Id 含 IDE 位（bit31），显示时去掉。
        TransmitRowKind.Dbc => DbcMessageId is { } id ? $"0x{id & 0x7FFFFFFFu:X}" : "—",
        _ => $"PGN {PgnHex}",
    };

    /// <summary>列表「数据 / 消息」列：按行类型显示载荷或消息摘要。</summary>
    public string SummaryPayload => Kind switch
    {
        TransmitRowKind.Raw => DataHex,
        TransmitRowKind.Dbc => string.IsNullOrWhiteSpace(DbcMessageName)
            ? "未选消息"
            : $"{DbcMessageName}（{SignalValues.Count} 个信号）",
        _ => string.IsNullOrWhiteSpace(PayloadHex)
            ? TpModeLabel
            : $"{PayloadHex} · {TpModeLabel}",
    };

    private string TpModeLabel => TpMode switch
    {
        TpMode.Bam => "BAM",
        TpMode.RtsCts => "RTS-CTS",
        _ => "单帧",
    };

    // Raw
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryId))]
    private uint _rawId = 0x100;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryPayload))]
    private string _dataHex = "DEADBEEF";
    [ObservableProperty] private bool _isExtended;
    [ObservableProperty] private bool _isFd;
    [ObservableProperty] private bool _isRtr;
    [ObservableProperty] private bool _isBitRateSwitch;
    [ObservableProperty] private bool _isErrorStateIndicator;

    // DBC
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryPayload))]
    private string? _dbcMessageName;

    /// <summary>消息的 CAN ID（含 IDE 位）；加载配置时按 DBC 补回。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryId))]
    private uint? _dbcMessageId;

    /// <summary>信号表；换消息时整体替换实例，视图（行详情表格）才会重绑。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryPayload))]
    private ObservableCollection<DbcSignalValue> _signalValues = new();

    // J1939
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryId))]
    private string _pgnHex = "0x0200";

    [ObservableProperty] private string _priority = "6";
    [ObservableProperty] private string _sourceAddressHex = "0xF4";
    [ObservableProperty] private string _destinationAddressHex = "0x56";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTpRow))]
    [NotifyPropertyChangedFor(nameof(SummaryPayload))]
    private TpMode _tpMode = TpMode.Single;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryPayload))]
    private string _payloadHex = "";

    /// <summary>TP（BAM / RTS-CTS）会话走活动通道，行通道对它无效。
    /// 必须同时看行类型：切走 J1939 后残留的 TpMode 不能把 Raw/DBC 行的通道锁死。</summary>
    public bool IsTpRow => Kind == TransmitRowKind.J1939 && TpMode != TpMode.Single;

    /// <summary>TP 模式下通道会被 UI 禁用，所以切到 TP 时主动清掉行通道，
    /// 否则用户改不回来，发送永远被「TP 只走活动通道」拒绝。</summary>
    partial void OnTpModeChanged(TpMode value)
    {
        if (value != TpMode.Single) Channel = null;
        // BAM 是广播；把默认的单播 DA 换成广播地址，首次切到 BAM 就能直接发送。
        if (value == TpMode.Bam) DestinationAddressHex = "0xFF";
    }

    // 通用
    [ObservableProperty] private ChannelId? _channel;
    [ObservableProperty] private int _periodMs;

    // 运行时（不持久化）
    [ObservableProperty] private long _successCount;
    [ObservableProperty] private long _failureCount;
    [ObservableProperty] private string? _lastError;
    [ObservableProperty] private string? _lastStatus;

    public void SetDbcMessage(Message? message)
    {
        DbcMessageName = message?.Name;
        DbcMessageId = message?.Id;
        var values = new ObservableCollection<DbcSignalValue>();
        if (message is not null)
        {
            foreach (var signal in message.Signals)
                values.Add(new DbcSignalValue { Signal = signal, Name = signal.Name });
        }
        SignalValues = values;
    }

    /// <summary>
    /// 切换载荷类型时清掉其它类型专属字段，避免把上一类的数据误发出去；
    /// 通道与周期是通用字段，保留。
    /// </summary>
    partial void OnKindChanged(TransmitRowKind value)
    {
        switch (value)
        {
            case TransmitRowKind.Raw:
                DbcMessageName = null;
                DbcMessageId = null;
                SignalValues = new();
                PayloadHex = "";
                TpMode = TpMode.Single; // 离开 J1939：清掉残留的 TP 模式，否则通道被永久禁用
                break;
            case TransmitRowKind.Dbc:
                DataHex = "";
                PayloadHex = "";
                TpMode = TpMode.Single;
                break;
            case TransmitRowKind.J1939:
                DataHex = "";
                DbcMessageName = null;
                DbcMessageId = null;
                SignalValues = new();
                break;
        }
    }
}
