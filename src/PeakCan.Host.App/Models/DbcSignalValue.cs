using CommunityToolkit.Mvvm.ComponentModel;
using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.App.Models;

/// <summary>DBC 行中的一个信号值。Signal 为 null 时表示用户手工输入的名字。</summary>
public sealed partial class DbcSignalValue : ObservableObject
{
    public Signal? Signal { get; init; }

    [ObservableProperty] private string _name = "";

    [ObservableProperty] private double? _value;

    /// <summary>列表显示用：带位宽、范围与单位，用户不必回查 DBC。</summary>
    public string DisplayName => Signal is null
        ? Name
        : $"{Signal.Name} ({Signal.Length} bit, [{Signal.Min:F2}, {Signal.Max:F2}] {Signal.Unit})";

    public string ValueType => Signal?.ValueType.ToString() ?? "";
}
