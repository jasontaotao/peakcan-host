namespace PeakCan.Host.App.Models;

/// <summary>发送列表一行的载荷类型。</summary>
public enum TransmitRowKind
{
    Raw = 0,
    Dbc = 1,
    J1939 = 2,
}
