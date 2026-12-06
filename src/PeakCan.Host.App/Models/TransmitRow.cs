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
    private TransmitRowKind _kind = TransmitRowKind.Raw;

    public bool IsRaw => Kind == TransmitRowKind.Raw;
    public bool IsDbc => Kind == TransmitRowKind.Dbc;
    public bool IsJ1939 => Kind == TransmitRowKind.J1939;

    // Raw
    [ObservableProperty] private uint _rawId = 0x100;
    [ObservableProperty] private string _dataHex = "DEADBEEF";
    [ObservableProperty] private bool _isExtended;
    [ObservableProperty] private bool _isFd;
    [ObservableProperty] private bool _isRtr;
    [ObservableProperty] private bool _isBitRateSwitch;
    [ObservableProperty] private bool _isErrorStateIndicator;

    // DBC
    [ObservableProperty] private string? _dbcMessageName;
    public ObservableCollection<DbcSignalValue> SignalValues { get; } = new();

    // J1939
    [ObservableProperty] private string _pgnHex = "0x0200";
    [ObservableProperty] private string _priority = "6";
    [ObservableProperty] private string _sourceAddressHex = "0xF4";
    [ObservableProperty] private string _destinationAddressHex = "0x56";
    [ObservableProperty] private TpMode _tpMode = TpMode.Single;
    [ObservableProperty] private string _payloadHex = "";

    // 通用
    [ObservableProperty] private ChannelId? _channel;
    [ObservableProperty] private int _periodMs;

    // 运行时（不持久化）
    [ObservableProperty] private long _successCount;
    [ObservableProperty] private long _failureCount;
    [ObservableProperty] private string? _lastError;

    public void SetDbcMessage(Message? message)
    {
        DbcMessageName = message?.Name;
        SignalValues.Clear();
        if (message is null) return;
        foreach (var signal in message.Signals)
        {
            SignalValues.Add(new DbcSignalValue { Signal = signal, Name = signal.Name });
        }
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
                SignalValues.Clear();
                PayloadHex = "";
                break;
            case TransmitRowKind.Dbc:
                DataHex = "";
                PayloadHex = "";
                break;
            case TransmitRowKind.J1939:
                DataHex = "";
                DbcMessageName = null;
                SignalValues.Clear();
                break;
        }
    }
}
