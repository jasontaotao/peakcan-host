namespace PeakCan.Host.App.ViewModels;

/// <summary>曲线图例 / 统计条 / CSV 表头共用的信号显示名。</summary>
public static class SignalLabelFormatter
{
    public static string Format(string signal, string channelLabel)
        => $"{signal} ({channelLabel})";
}
