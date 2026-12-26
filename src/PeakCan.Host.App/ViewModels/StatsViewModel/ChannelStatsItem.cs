using CommunityToolkit.Mvvm.ComponentModel;
using PeakCan.HIL.Core;
using PeakCan.Host.Infrastructure.Statistics;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// 单个通道的统计行：按通道独立累计的总帧/错误帧/总字节、当前 1 秒窗口的
/// FPS / 负载 / 字节率，以及最近 60 个采样点的历史（切换通道时用历史还原
/// 该通道的曲线，未选中期间也持续累积）。
/// </summary>
public sealed partial class ChannelStatsItem : ObservableObject
{
    /// <summary>该统计行对应的通道身份（在线为设备连接 handle）。</summary>
    public ChannelId Channel { get; }

    /// <summary>
    /// 当前连接代际；值变化表示同一物理通道重新连接，行内历史与累计必须
    /// 从零开始，不得残留上一轮连接的曲线。
    /// </summary>
    public long Generation { get; private set; }

    [ObservableProperty]
    private string _label = string.Empty;

    [ObservableProperty]
    private long _totalFrames;

    [ObservableProperty]
    private long _errorFrames;

    [ObservableProperty]
    private double _framesPerSecond;

    [ObservableProperty]
    private double _busLoadPercent;

    [ObservableProperty]
    private long _totalBytes;

    [ObservableProperty]
    private double _bytesPerSecond;

    internal List<double> FpsHistory { get; } = new(StatsViewModel.MaxPoints);
    internal List<double> LoadHistory { get; } = new(StatsViewModel.MaxPoints);

    internal ChannelStatsItem(ChannelId channel, string label, long generation)
    {
        Channel = channel;
        _label = label;
        Generation = generation;
        for (var i = 0; i < StatsViewModel.MaxPoints; i++)
        {
            FpsHistory.Add(0.0);
            LoadHistory.Add(0.0);
        }
    }

    internal void Update(string label, BusStatistics statistics)
    {
        Label = label;
        TotalFrames = statistics.TotalFrames;
        ErrorFrames = statistics.ErrorFrames;
        FramesPerSecond = statistics.FramesPerSecond;
        BusLoadPercent = statistics.BusLoadPercent;
        TotalBytes = statistics.TotalBytes;
        BytesPerSecond = statistics.BytesPerSecond;
        Append(FpsHistory, statistics.FramesPerSecond);
        Append(LoadHistory, statistics.BusLoadPercent);
    }

    internal void Reset(long generation, string label)
    {
        Generation = generation;
        Label = label;
        TotalFrames = 0;
        ErrorFrames = 0;
        FramesPerSecond = 0.0;
        BusLoadPercent = 0.0;
        TotalBytes = 0;
        BytesPerSecond = 0.0;
        for (var i = 0; i < FpsHistory.Count; i++)
        {
            FpsHistory[i] = 0.0;
            LoadHistory[i] = 0.0;
        }
    }

    private static void Append(List<double> history, double value)
    {
        history.Add(value);
        while (history.Count > StatsViewModel.MaxPoints)
        {
            history.RemoveAt(0);
        }
    }
}
