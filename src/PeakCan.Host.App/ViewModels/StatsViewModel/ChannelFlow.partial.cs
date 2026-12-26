using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PeakCan.HIL.Core;
using PeakCan.Host.Infrastructure.Statistics;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// 一次 1 Hz 统计推送里某个通道的样本：通道身份 + 显示标签 + 连接代际 +
/// 该通道独立的统计快照。由 <see cref="Services.StatisticsService"/> 从
/// <see cref="BusStatisticsCollector.SnapshotChannels"/> 组装后推给 UI。
/// </summary>
public sealed record ChannelStatsSample(
    ChannelId Channel,
    string Label,
    long Generation,
    BusStatistics Statistics);

/// <summary>
/// 多通道统计投影（2026-12-17 修复）：按通道维护独立统计行与滚动历史；
/// 图表与旧兼容属性展示当前选中通道。
/// </summary>
public sealed partial class StatsViewModel
{
    /// <summary>按通道 Handle 升序的每通道统计行（每 1 Hz 推送刷新）。</summary>
    public ObservableCollection<ChannelStatsItem> Channels { get; } = new();

    /// <summary>
    /// 当前选中的通道。图表（<see cref="PlotModel"/> / <see cref="FpsSeries"/> /
    /// <see cref="LoadSeries"/>）与旧兼容属性 <see cref="TotalFrames"/> /
    /// <see cref="ErrorFrames"/> 展示该通道；选中通道断开时自动回落到首个
    /// 剩余通道，全部断开时回到空态。
    /// </summary>
    [ObservableProperty]
    private ChannelStatsItem? _selectedChannel;

    partial void OnSelectedChannelChanged(ChannelStatsItem? value)
    {
        SyncChartToSelectedChannel();
    }

    /// <summary>
    /// 每通道统计推送入口（生产路径）。替代旧的全局聚合 <see cref="Push"/>：
    /// 多通道混合速率必须按通道各自的分母/窗口/累计展示，否则负载算错、
    /// 一路静默或出错在全局数字里看不出来。
    /// </summary>
    public void PushChannels(IReadOnlyList<ChannelStatsSample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        // 在调用线程（定时器线程）拍快照，UI 线程只处理不可变拷贝。
        var copy = samples.ToArray();
        ((Action)(() => ApplyChannels(copy))).RunOnUiPost();
    }

    private void ApplyChannels(IReadOnlyList<ChannelStatsSample> samples)
    {
        var seen = new HashSet<ChannelId>(samples.Count);
        foreach (var sample in samples)
        {
            seen.Add(sample.Channel);
        }

        for (var i = Channels.Count - 1; i >= 0; i--)
        {
            if (!seen.Contains(Channels[i].Channel))
            {
                // 已断开/已 Reset 的通道不再出现在快照里，统计行同步移除。
                Channels.RemoveAt(i);
            }
        }

        foreach (var sample in samples)
        {
            var item = Channels.FirstOrDefault(c => c.Channel == sample.Channel);
            if (item is null)
            {
                item = new ChannelStatsItem(sample.Channel, sample.Label, sample.Generation);
                InsertOrdered(item);
            }
            else if (item.Generation != sample.Generation)
            {
                // 同一通道重新连接：新代际从零累计，清掉上一轮连接的历史曲线。
                item.Reset(sample.Generation, sample.Label);
            }

            item.Update(sample.Label, sample.Statistics);
        }

        if (SelectedChannel is null || !Channels.Contains(SelectedChannel))
        {
            SelectedChannel = Channels.FirstOrDefault();
        }

        SyncChartToSelectedChannel();
    }

    private void InsertOrdered(ChannelStatsItem item)
    {
        var index = 0;
        while (index < Channels.Count && Channels[index].Channel.Handle < item.Channel.Handle)
        {
            index++;
        }
        Channels.Insert(index, item);
    }

    private void SyncChartToSelectedChannel()
    {
        var selected = SelectedChannel;
        if (selected is null)
        {
            TotalFrames = 0;
            ErrorFrames = 0;
            FpsSeries.Clear();
            LoadSeries.Clear();
            for (var i = 0; i < MaxPoints; i++)
            {
                FpsSeries.Add(0.0);
                LoadSeries.Add(0.0);
            }
        }
        else
        {
            TotalFrames = selected.TotalFrames;
            ErrorFrames = selected.ErrorFrames;
            FpsSeries.Clear();
            LoadSeries.Clear();
            foreach (var value in selected.FpsHistory)
            {
                FpsSeries.Add(value);
            }
            foreach (var value in selected.LoadHistory)
            {
                LoadSeries.Add(value);
            }
        }

        RebuildPlotLines();
        PlotModel.InvalidatePlot(updateData: true);
        InvalidatePlotCallCount++;
    }
}
