using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.Core.HIL.Regression;

namespace PeakCan.Host.App.ViewModels;

public sealed class HilTimingMessageViewModel
{
    internal HilTimingMessageViewModel(HilTimingMessage message) => Data = message;
    internal HilTimingMessage Data { get; }
    public string Title => Data.Key + (Data.Increased ? " · 间隔增长" : Data.IsTarget ? " · 步骤 ID" : "");
}

public sealed class HilTimingFrameViewModel
{
    internal HilTimingFrameViewModel(HilTimingWindow window, HilTimedFrame item, bool primary, long peak)
    {
        Window = window;
        Item = item;
        Primary = primary;
        RelativeInterval = peak > 0 ? (item.IntervalUs ?? 0) / (double)peak : 0;
    }

    internal HilTimingWindow Window { get; }
    internal HilTimedFrame Item { get; }
    public bool Primary { get; }
    public string Run => Window.Label;
    public string Offset => HilTimingMetrics.Time(Item.OffsetUs);
    public string Interval => HilTimingMetrics.Time(Item.IntervalUs);
    public double RelativeInterval { get; }
    public string Event => ReferenceEquals(Window.ResponseFrame, Item) ? "响应回调" : Item.IntervalUs is null ? "首帧" : "";
    public string Data => Item.Frame.Hex;
    public string Details => $"{Item.Key} · {Item.Frame.Port} · {Item.Frame.Flags} · {Item.Frame.Time}\n{Data}";
}

public sealed partial class HilTimingReviewViewModel : ObservableObject
{
    private readonly HilTraceNavigator? _navigator;
    private readonly HilTimingAnalysis _analysis;
    public string Title { get; }
    public string Location { get; }
    public string Summary { get; }
    public string Explanation { get; }
    public string ClockHint { get; }
    public IReadOnlyList<HilTimingMessageViewModel> Messages { get; }
    [ObservableProperty] private HilTimingMessageViewModel? _selectedMessage;
    [ObservableProperty] private IReadOnlyList<HilTimingFrameViewModel> _frames = [];
    [ObservableProperty] private HilTimingFrameViewModel? _selectedFrame;
    [ObservableProperty] private IReadOnlyList<HilTimingMetrics> _metrics = [];
    [ObservableProperty] private string _messageHint = "";
    [ObservableProperty] private string _navigation = "";

    internal HilTimingReviewViewModel(string title, string location, HilTimingAnalysis analysis,
        HilRegressionPolicy policy, HilTraceNavigator? navigator, IFileDialogService? dialogs)
    {
        _dialogs = dialogs;
        _policy = policy;
        _location = location;
        _navigator = navigator;
        _analysis = analysis;
        Title = title;
        var current = analysis.Current;
        var prior = analysis.Reference;
        Location = $"{location} · {current.Step.Kind}";
        Summary = HilTimingMetrics.Summary(analysis);
        Explanation = $"相对所选对照轮同时增加至少 {policy.MinMs} ms 和 {policy.MinPercent}% 时标记。" +
            "间隔按相同 ID、帧格式和端口统计，两侧各需至少 3 帧。间隔增长只表示观测到的差异。";
        ClockHint = HilTimingMetrics.DescribeClocks(current, prior, analysis.SameRequest);
        Messages = analysis.Messages.Select(m => new HilTimingMessageViewModel(m)).ToArray();
        if (Messages.Count == 0) Display(null);
        else SelectedMessage = Messages[0];
    }

    partial void OnSelectedMessageChanged(HilTimingMessageViewModel? value) => Display(value?.Data);

    private void Display(HilTimingMessage? message)
    {
        var a = _analysis.Current;
        var b = _analysis.Reference;
        Metrics = HilTimingMetrics.Rows(_analysis, message);
        MessageHint = message is null ? "步骤内没有新增的有效数据帧。" :
            b is null ? "缺少对照，仅展示本轮间隔。" :
            !message.Current.Comparable || !message.Reference.Comparable ? "样本不足或时间戳重复，不判定间隔增长。" :
            message.Increased ? "最大接收间隔增长，已标记对应报文。" : "最大间隔未超过双阈值。";
        var peak = Math.Max(message?.Current.MaxUs ?? 0, message?.Reference.MaxUs ?? 0);
        var current = message?.Current.Frames.Select(f => new HilTimingFrameViewModel(a, f, true, peak)) ?? [];
        var prior = b is null ? [] : message?.Reference.Frames.Select(f => new HilTimingFrameViewModel(b, f, false, peak)) ?? [];
        Frames = current.Concat(prior).OrderBy(f => f.Item.OffsetUs).ToArray();
        PeakFrame = Frames.Where(f => f.Primary && f.Item.IntervalUs.HasValue).MaxBy(f => f.Item.IntervalUs);
        SelectedFrame = message?.Increased == true ? PeakFrame :
            Frames.FirstOrDefault(f => f.Primary && ReferenceEquals(f.Item, a.ResponseFrame)) ??
                PeakFrame ?? (Frames.Count > 0 ? Frames[0] : null);
        PeakCommand.NotifyCanExecuteChanged();
        ResponseCommand.NotifyCanExecuteChanged();
    }

    private HilTimingFrameViewModel? PeakFrame { get; set; }
    private bool HasPeak() => PeakFrame is not null;
    private bool HasResponse() => _analysis.Current.ResponseFrame is not null;

    [RelayCommand(CanExecute = nameof(HasPeak))]
    private void Peak() => SelectedFrame = PeakFrame;

    [RelayCommand(CanExecute = nameof(HasResponse))]
    private void Response()
    {
        if (_analysis.Current.ResponseFrame is not { } frame) return;
        SelectedMessage = Messages.Single(m => m.Data.Key == frame.Key);
        SelectedFrame = Frames.Single(f => f.Primary && ReferenceEquals(f.Item, frame));
    }

    partial void OnSelectedFrameChanged(HilTimingFrameViewModel? value)
    {
        CloseSignals();
        OpenSignalsCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(SignalHint));
        LocateCommand.Cancel();
        LocateCommand.NotifyCanExecuteChanged();
        Navigation = "";
    }

    private bool CanLocate() => _navigator is not null && SelectedFrame is not null;

    [RelayCommand(CanExecute = nameof(CanLocate))]
    private async Task LocateAsync(CancellationToken ct)
    {
        if (_navigator is null || SelectedFrame is not { } frame || !Frames.Contains(frame)) return;
        Navigation = "正在核对原始日志…";
        try
        {
            var status = await _navigator.OpenAsync(frame.Window.Target(frame.Item), ct);
            if (!ct.IsCancellationRequested) Navigation = status;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) Navigation = $"无法定位 · {ex.Message}";
        }
    }

    internal void Cancel()
    {
        SaveEvidenceCommand.Cancel();
        LocateCommand.Cancel();
        CloseSignals();
    }
}
