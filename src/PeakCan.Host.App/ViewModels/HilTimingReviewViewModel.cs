using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.HIL.Core.HIL;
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
    public string Offset => HilTimingReviewViewModel.Time(Item.OffsetUs);
    public string Interval => HilTimingReviewViewModel.Time(Item.IntervalUs);
    public double RelativeInterval { get; }
    public string Event => ReferenceEquals(Window.ResponseFrame, Item) ? "响应回调" : Item.IntervalUs is null ? "首帧" : "";
    public string Data => Item.Frame.Hex;
    public string Details => $"{Item.Key} · {Item.Frame.Port} · {Item.Frame.Flags} · {Item.Frame.Time}\n{Data}";
}

public sealed record HilTimingMetrics(string Label, string Duration, string Send, string Response,
    string Wait, string Maximum, string Count);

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
        HilRegressionPolicy policy, HilTraceNavigator? navigator)
    {
        _navigator = navigator;
        _analysis = analysis;
        Title = title;
        var current = analysis.Current;
        var prior = analysis.Reference;
        Location = $"{location} · {current.Step.Kind}";
        var findings = new List<string>();
        if (analysis.SendIncreased) findings.Add("发送调用变慢");
        if (analysis.WaitIncreased) findings.Add("发送返回后等待变长");
        var gaps = analysis.Messages.Count(m => m.Increased);
        if (gaps > 0) findings.Add($"{gaps} 组报文最大间隔增长");
        Summary = analysis.ReferenceIssue is { } issue ? $"仅显示本轮 · {issue}" :
            findings.Count > 0 ? string.Join("  ·  ", findings) : "当前证据未显示超过阈值的分项增幅";
        Explanation = $"相对所选对照轮同时增加至少 {policy.MinMs} ms 和 {policy.MinPercent}% 时标记。" +
            "间隔按相同 ID、帧格式和端口统计，两侧各需至少 3 帧。间隔增长只表示观测到的差异。";
        ClockHint = DescribeClocks(current, prior, analysis.SameRequest);
        Messages = analysis.Messages.Select(m => new HilTimingMessageViewModel(m)).ToArray();
        if (Messages.Count == 0) Display(null);
        else SelectedMessage = Messages[0];
    }

    private static string DescribeClocks(HilTimingWindow current, HilTimingWindow? prior, bool same)
    {
        var timing = new[] { current, prior }.OfType<HilTimingWindow>().ToArray();
        var text = current.Step.Kind switch
        {
            TestCaseStepKind.AssertResponseTime or TestCaseStepKind.SendFrame when timing.Any(w => w.SendUs is null)
                => "未记录有效的发送调用耗时，不能从接收间隔推算。",
            TestCaseStepKind.AssertResponseTime when timing.Any(w => w.ResponseUs is null)
                => "响应帧缺失或不唯一，无法核对相应回调时间。",
            TestCaseStepKind.AssertResponseTime or TestCaseStepKind.SendFrame when prior is not null && !same
                => "两轮请求或报文标识不一致，不比较调用耗时。",
            TestCaseStepKind.AssertResponseTime when timing.Any(w => w.ResponseUs < w.SendUs)
                => "响应回调早于发送返回，两者有重叠，不计算该轮返回后等待。",
            TestCaseStepKind.AssertResponseTime => "调用至响应包含发送、主机调度与解码时间，不能与发送耗时相加。",
            TestCaseStepKind.SendFrame => "发送调用计时到接口返回，无法据此确定真实上总线时刻。",
            _ => "此步骤没有独立的发送与响应计时。"
        };
        return text + (timing.Any(w => w.Bounds.FromFirstFrame) ? " 部分窗口从步骤内首帧起算。" : "");
    }

    internal static string Time(long? us) => us is { } t ? $"{t / 1000m:0.###}" : "—";
    private static string Delta(long? a, long? b) => a - b is { } d ? $"{d / 1000m:+0.###;-0.###;0}" : "—";

    partial void OnSelectedMessageChanged(HilTimingMessageViewModel? value) => Display(value?.Data);

    private void Display(HilTimingMessage? message)
    {
        var a = _analysis.Current;
        var b = _analysis.Reference;
        var same = _analysis.SameRequest;
        static HilTimingMetrics Row(HilTimingWindow w, HilIntervalStats? stats) =>
            new(w.Label, Time(w.Step.ElapsedMs * 1000L), Time(w.SendUs), Time(w.ResponseUs), Time(w.WaitUs),
                Time(stats?.MaxUs), $"{stats?.Frames.Length ?? 0}");
        var rows = new List<HilTimingMetrics> { Row(a, message?.Current) };
        if (b is not null)
        {
            rows.Add(Row(b, message?.Reference));
            rows.Add(new("本轮 − 对照", Delta(a.Step.ElapsedMs * 1000L, b.Step.ElapsedMs * 1000L),
                same ? Delta(a.SendUs, b.SendUs) : "—", same ? Delta(a.ResponseUs, b.ResponseUs) : "—",
                same ? Delta(a.WaitUs, b.WaitUs) : "—", Delta(message?.Current.MaxUs, message?.Reference.MaxUs), "—"));
        }
        Metrics = rows;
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
        LocateCommand.Cancel();
        CloseSignals();
    }
}
