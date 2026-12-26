using CommunityToolkit.Mvvm.ComponentModel;
using PeakCan.Host.Core.Uds.FlashPipeline;

namespace PeakCan.Host.App.ViewModels.Uds.FlashPipeline;

/// <summary>刷写步骤在执行时间线中的展示状态。</summary>
public enum FlashTimelineState
{
    Pending,
    Running,
    Succeeded,
    Failed,
    Cancelled,
    Skipped,
}

/// <summary>
/// 一个启用步骤的 UI 状态。它只负责展示，不参与协议执行，也不改变冻结的运行上下文。
/// </summary>
public sealed partial class FlashStepTimelineItem : ObservableObject
{
    public FlashStepTimelineItem(int stepIndex, FlashStepKind kind)
    {
        StepIndex = stepIndex;
        Kind = kind;
    }

    public int StepIndex { get; }
    public FlashStepKind Kind { get; }
    public string DisplayName => PeakCan.Host.App.ViewModels.Uds.UdsDisplayText.StepKind(Kind);

    [ObservableProperty]
    private FlashTimelineState _state = FlashTimelineState.Pending;

    [ObservableProperty]
    private string _detailText = "等待执行";

    [ObservableProperty]
    private DateTimeOffset? _startedAt;

    [ObservableProperty]
    private DateTimeOffset? _endedAt;

    [ObservableProperty]
    private ulong? _doneBytes;

    [ObservableProperty]
    private ulong? _totalBytes;

    public string Marker => State switch
    {
        FlashTimelineState.Running => "●",
        FlashTimelineState.Succeeded => "✓",
        FlashTimelineState.Failed => "✕",
        FlashTimelineState.Cancelled => "Ⅱ",
        FlashTimelineState.Skipped => "—",
        _ => "○",
    };

    public string StateText => State switch
    {
        FlashTimelineState.Running => "执行中",
        FlashTimelineState.Succeeded => "已完成",
        FlashTimelineState.Failed => "失败",
        FlashTimelineState.Cancelled => "已取消",
        FlashTimelineState.Skipped => "未执行",
        _ => "等待",
    };

    public string TransferText
    {
        get
        {
            if (DoneBytes is not { } done || TotalBytes is not { } total || total == 0)
                return string.Empty;
            return $"{done:N0} / {total:N0} 字节";
        }
    }

    public string DurationText
    {
        get
        {
            if (StartedAt is not { } started) return string.Empty;
            if (State == FlashTimelineState.Running) return "进行中";
            var end = EndedAt ?? DateTimeOffset.UtcNow;
            var duration = end - started;
            return duration.TotalSeconds < 1
                ? $"{duration.TotalMilliseconds:0} ms"
                : $"{duration.TotalSeconds:0.0} s";
        }
    }

    public void MarkRunning(string? message = null)
    {
        StartedAt ??= DateTimeOffset.UtcNow;
        State = FlashTimelineState.Running;
        DetailText = string.IsNullOrWhiteSpace(message) ? "执行中" : message;
    }

    public void MarkSucceeded()
    {
        StartedAt ??= DateTimeOffset.UtcNow;
        EndedAt = DateTimeOffset.UtcNow;
        State = FlashTimelineState.Succeeded;
        DetailText = "完成";
    }

    public void MarkFailed(string? detail = null)
    {
        StartedAt ??= DateTimeOffset.UtcNow;
        EndedAt = DateTimeOffset.UtcNow;
        State = FlashTimelineState.Failed;
        DetailText = string.IsNullOrWhiteSpace(detail) ? "刷写失败" : detail;
    }

    public void MarkCancelled()
    {
        StartedAt ??= DateTimeOffset.UtcNow;
        EndedAt = DateTimeOffset.UtcNow;
        State = FlashTimelineState.Cancelled;
        DetailText = "已取消";
    }

    public void MarkSkipped()
    {
        State = FlashTimelineState.Skipped;
        DetailText = "未执行";
    }

    public void ApplyResult(FlashStepResult result)
    {
        StartedAt = result.StartedAt;
        EndedAt = result.EndedAt;
        switch (result.Outcome)
        {
            case FlashRunOutcome.Success:
                State = FlashTimelineState.Succeeded;
                DetailText = "完成";
                break;
            case FlashRunOutcome.Cancelled:
                State = FlashTimelineState.Cancelled;
                DetailText = "已取消";
                break;
            case FlashRunOutcome.Timeout:
                State = FlashTimelineState.Failed;
                DetailText = "超时/无响应";
                break;
            default:
                State = FlashTimelineState.Failed;
                DetailText = FormatFailure(result.Failure);
                break;
        }
    }

    private static string FormatFailure(FlashFailureInfo? failure)
    {
        if (failure is null) return "刷写失败";

        var parts = new List<string>(4);
        if (failure.Service is { } service) parts.Add($"服务 0x{service:X2}");
        if (failure.Address is { } address) parts.Add($"地址 0x{address:X8}");
        if (failure.BlockIndex is { } block) parts.Add($"块 {block}");
        if (failure.Nrc is { } nrc) parts.Add($"NRC 0x{nrc:X2}");
        return parts.Count == 0 ? "刷写失败" : string.Join("，", parts);
    }

    partial void OnStateChanged(FlashTimelineState value)
    {
        OnPropertyChanged(nameof(Marker));
        OnPropertyChanged(nameof(StateText));
    }

    partial void OnStartedAtChanged(DateTimeOffset? value)
        => OnPropertyChanged(nameof(DurationText));

    partial void OnEndedAtChanged(DateTimeOffset? value)
        => OnPropertyChanged(nameof(DurationText));

    partial void OnDoneBytesChanged(ulong? value)
        => OnPropertyChanged(nameof(TransferText));

    partial void OnTotalBytesChanged(ulong? value)
        => OnPropertyChanged(nameof(TransferText));
}
