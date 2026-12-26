using System.ComponentModel;
using PeakCan.HIL.Core;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// One row in the Signal data view (<c>SignalDataView.xaml</c>). Pure projection
/// of a decoded <see cref="PeakCan.HIL.Core.Dbc.Signal"/> from a single CAN frame.
/// <para>
/// <b>Raw vs. Physical:</b> <see cref="Raw"/> is the unsigned integer
/// read from the wire (the bit-pattern, before scale). <see cref="Physical"/>
/// is the engineering value <c>raw * factor + offset</c>. The unit
/// string is the DBC <c>UNIT_</c> attribute verbatim.
/// </para>
/// <para>
/// <b>行对象跨 drain 稳定（2b）：</b><see cref="Channel"/>、<see cref="Message"/> 与
/// <see cref="Signal"/> 构成行的身份，其余显示字段在每次 drain 时由
/// <see cref="UpdateFrom"/> 原地改写并发 <see cref="PropertyChanged"/>。
/// 早先的做法是每帧构造新对象、把 <c>Latest[i]</c> 整个换掉——实测
/// <see cref="System.Windows.Controls.DataGrid"/> 在<b>被选中</b>的行对象
/// 被替换时会清空 <c>SelectedItem</c>，于是实时采集下每 33 ms 丢一次行选中。
/// 原地更新是行选中能稳住的前提。
/// </para>
/// </summary>
public sealed class SignalEntry : INotifyPropertyChanged
{
    /// <summary>DBC message name (e.g. "EngineState"). 行身份的一部分，不可变。</summary>
    public string Message { get; init; } = "";

    /// <summary>DBC signal name (e.g. "Speed"). 行身份的一部分，不可变。</summary>
    public string Signal { get; init; } = "";

    /// <summary>Unsigned integer bit pattern read from the wire (e.g. "0x42").</summary>
    public string Raw
    {
        get => _raw;
        set => SetField(ref _raw, value, nameof(Raw));
    }
    private string _raw = "";

    /// <summary>Engineering value formatted with up to 3 decimal places.</summary>
    public string Physical
    {
        get => _physical;
        set => SetField(ref _physical, value, nameof(Physical));
    }
    private string _physical = "";

    /// <summary>Display unit (e.g. "rpm", "°C") or empty string if unspecified.</summary>
    public string Unit
    {
        get => _unit;
        set => SetField(ref _unit, value, nameof(Unit));
    }
    private string _unit = "";

    /// <summary>v0.6.0: value-table decoded name (e.g. "On") or null if not applicable.</summary>
    public string? ValueTableName
    {
        get => _valueTableName;
        set => SetField(ref _valueTableName, value, nameof(ValueTableName));
    }
    private string? _valueTableName;

    /// <summary>
    /// v0.8.0: whether this signal is selected for charting. Bound to
    /// a <c>DataGridTemplateColumn</c> in <c>SignalDataView.xaml</c>.
    /// Two-way bound; changes propagate via
    /// <see cref="PropertyChanged"/>.
    /// </summary>
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
    }
    private bool _isSelected;

    /// <summary>来源帧的通道；行身份的一部分（init-only）。</summary>
    public ChannelId Channel { get; init; }

    /// <summary>行身份：通道 + 报文 + 信号 + 帧格式（known standard/extended）。</summary>
    public SignalRowKey Key => new(Channel, Message, Signal, FrameIsExtended);

    /// <summary>通道显示标签（连接名优先，回退 ch{Handle}）；由 DrainPending 在 UI 线程解析。</summary>
    public string ChannelLabel
    {
        get => _channelLabel;
        set => SetField(ref _channelLabel, value, nameof(ChannelLabel));
    }
    private string _channelLabel = "";

    /// <summary>来源帧的时间戳（微秒，源时间轴；2b 证据定位用）。</summary>
    public ulong TimestampMicroseconds
    {
        get => _timestampMicroseconds;
        set => SetField(ref _timestampMicroseconds, value, nameof(TimestampMicroseconds));
    }
    private ulong _timestampMicroseconds;

    /// <summary>来源帧的原始 CAN ID 位（2b 证据定位用）。</summary>
    public uint FrameIdRaw
    {
        get => _frameIdRaw;
        set => SetField(ref _frameIdRaw, value, nameof(FrameIdRaw));
    }
    private uint _frameIdRaw;

    /// <summary>来源帧是标准还是扩展格式（2b 证据定位用）。</summary>
    public bool FrameIsExtended
    {
        get => _frameIsExtended;
        set => SetField(ref _frameIsExtended, value, nameof(FrameIsExtended));
    }
    private bool _frameIsExtended;

    /// <summary>Fires when a display property changes.</summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// 把 <paramref name="source"/> 的显示字段原地搬进本行，逐字段发变更通知。
    /// <para>
    /// <b>不复制 <see cref="IsSelected"/>：</b>勾选态属于本行（用户交互产生），
    /// 来源对象每帧都是全新构造的、<c>IsSelected</c> 恒为 false。旧实现靠
    /// 「先回填 <c>IsSelected</c> 再整体替换对象」保住勾选，现在行对象不变，
    /// 勾选自然保留。
    /// </para>
    /// </summary>
    internal void UpdateFrom(SignalEntry source)
    {
        Raw = source.Raw;
        Physical = source.Physical;
        Unit = source.Unit;
        ValueTableName = source.ValueTableName;

        // 帧身份也必须跟着走：行对象复用后若漏搬这几个字段，定位会永远指向
        // 第一帧（Task 4 R-4）。这条由推两帧的测试钉住。
        ChannelLabel = source.ChannelLabel;
        TimestampMicroseconds = source.TimestampMicroseconds;
        FrameIdRaw = source.FrameIdRaw;
        FrameIsExtended = source.FrameIsExtended;
    }

    private void SetField<T>(ref T field, T value, string propertyName)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
