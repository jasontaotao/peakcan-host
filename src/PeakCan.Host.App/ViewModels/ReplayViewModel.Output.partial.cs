using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.ViewModels;

public sealed record ReplayOutputTarget(ChannelId Channel, string DisplayName);

public sealed partial class ReplayOutputMappingRow : ObservableObject
{
    public ushort SourceChannel { get; }
    public string SourceLabel { get; }
    public int FrameCount { get; }

    [ObservableProperty]
    private ReplayOutputTarget? _target;

    public ReplayOutputMappingRow(ushort sourceChannel, string sourceLabel, int frameCount)
    {
        SourceChannel = sourceChannel;
        SourceLabel = sourceLabel;
        FrameCount = frameCount;
    }
}

public sealed partial class ReplayViewModel
{
    public ObservableCollection<ReplayOutputMappingRow> OutputMappingRows { get; } = new();
    public ObservableCollection<ReplayOutputTarget> OutputTargets { get; } = new();

    [ObservableProperty]
    private bool _isOutputPanelOpen;

    [ObservableProperty]
    private string? _outputErrorMessage;

    [ObservableProperty]
    private string _outputSummaryText = "仅预览，不发送帧";

    [ObservableProperty]
    private int _outputExpectedFrameCount;

    public string OutputModeText => _outputSession?.IsAuthorized == true ? "输出到总线" : "仅预览";

    public bool IsBusOutputActive => _outputSession?.IsAuthorized == true;

    public bool IsOutputDraining => _outputSession?.IsDraining == true;

    public string OutputDrainText => IsOutputDraining ? "正在完成已提交的写入…" : "";

    public bool CanConfirmBusOutput => ValidateOutputSetup() is null;

    public string? OutputValidationMessage => ValidateOutputSetup();

    private void AttachOutputSession()
    {
        _outputSession?.FailureOccurred += OnOutputFailure;
        _outputSession?.AuthorizationChanged += OnOutputAuthorizationChanged;
    }

    private void DetachOutputSession()
    {
        _outputSession?.FailureOccurred -= OnOutputFailure;
        _outputSession?.AuthorizationChanged -= OnOutputAuthorizationChanged;
    }

    private void OnOutputAuthorizationChanged()
    {
        if (_syncContext is not null)
            _syncContext.Post(_ => RefreshOutputState(), null);
        else
            RefreshOutputState();
    }

    private void OnOutputFailure(ReplayOutputFailure failure)
    {
        // 失败事件在输出 worker 线程触发，经 UI 上下文排队期间 live 服务可能已被
        // CommitStaged 替换；旧会话的失败不得暂停新服务，也不得把过期错误写到新会话上。
        var serviceAtFailure = _service;
        void Apply()
        {
            if (!ReferenceEquals(_service, serviceAtFailure) || IsBusOutputActive) return;
            serviceAtFailure.Pause();
            IsPlaying = false;
            IsPaused = true;
            OutputErrorMessage = $"总线输出已暂停：{failure.Message}";
            ErrorMessage = OutputErrorMessage;
            RefreshOutputState();
        }

        if (_syncContext is not null) _syncContext.Post(_ => Apply(), null);
        else Apply();
    }

    private void RefreshOutputState()
    {
        if (!IsBusOutputActive && !IsOutputPanelOpen)
        {
            if (StatusMessage == OutputSummaryText) StatusMessage = "已切回仅预览";
            OutputSummaryText = "仅预览，不发送帧";
        }
        OnPropertyChanged(nameof(IsOutputDraining));
        OnPropertyChanged(nameof(OutputDrainText));
        OnPropertyChanged(nameof(OutputModeText));
        OnPropertyChanged(nameof(IsBusOutputActive));
        OnPropertyChanged(nameof(CanConfirmBusOutput));
        OnPropertyChanged(nameof(OutputValidationMessage));
        PlayCommand.NotifyCanExecuteChanged();
        ConfirmBusOutputCommand.NotifyCanExecuteChanged();
    }

    private void RevokeOutputForPlanChange(string reason)
    {
        if (_outputSession is { IsAuthorized: true })
            _outputSession.Revoke(ReplayOutputFailureKind.AuthorizationRevoked, reason, notifyFailure: false);
        if (IsOutputPanelOpen || OutputMappingRows.Count > 0)
        {
            IsOutputPanelOpen = false;
            OutputMappingRows.Clear();
            OutputExpectedFrameCount = 0;
            OutputErrorMessage = $"{reason}，请重新打开输出设置";
            OutputSummaryText = "仅预览，不发送帧";
        }
        RefreshOutputState();
    }

    [RelayCommand]
    private void OpenOutputSetup()
    {
        OutputErrorMessage = null;
        OutputMappingRows.Clear();
        OutputTargets.Clear();
        OutputExpectedFrameCount = 0;

        if (!IsLoaded || _service.Frames.Count == 0)
        {
            OutputErrorMessage = "当前没有可输出的回放帧";
            OutputSummaryText = "没有可输出的帧";
            IsOutputPanelOpen = true;
            RefreshOutputState();
            return;
        }

        foreach (var ch in _outputSession?.ConnectedChannels ?? Array.Empty<HilViewModel.ConnectedChannel>())
        {
            var handle = ch.Handle.ToString(CultureInfo.InvariantCulture);
            var label = string.IsNullOrWhiteSpace(ch.Name)
                ? handle
                : string.Concat(ch.Name, " (ch", handle, ")");
            OutputTargets.Add(new ReplayOutputTarget(new ChannelId(ch.Handle), label));
        }

        var counts = new SortedDictionary<ushort, int>();
        foreach (var frame in _service.Frames)
        {
            if (!IsEligibleForOutput(frame)) continue;
            counts[frame.Channel] = counts.GetValueOrDefault(frame.Channel) + 1;
        }

        foreach (var pair in counts)
        {
            var row = new ReplayOutputMappingRow(pair.Key, $"源通道 ch{pair.Key}", pair.Value);
            row.PropertyChanged += OnOutputMappingRowPropertyChanged;
            OutputMappingRows.Add(row);
        }

        OutputExpectedFrameCount = OutputMappingRows.Sum(r => r.FrameCount);
        OutputSummaryText = OutputExpectedFrameCount == 0
            ? "当前过滤/时间范围下没有可输出的帧"
            : $"预计输出 {OutputExpectedFrameCount} 帧（{OutputMappingRows.Count} 个源通道，单次运行）";
        IsOutputPanelOpen = true;
        RefreshOutputState();
    }

    private void OnOutputMappingRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ReplayOutputMappingRow.Target)) return;
        OutputErrorMessage = null;
        RefreshOutputState();
    }

    private bool IsEligibleForOutput(ReplayFrame frame)
    {
        var filter = _service.CanIdFilter;
        if (filter is not null && !filter.Contains(frame.Id)) return false;
        if (_service.StartTimestamp is { } start && frame.Timestamp < start) return false;
        if (_service.EndTimestamp is { } end && frame.Timestamp > end) return false;
        // ActiveLoopRegion 只在到达 End 后回卷，不保证区间外帧不会先被发出；
        // 映射必须覆盖实际可能发出的帧，避免运行期 MappingMissing。
        return true;
    }

    private string? ValidateOutputSetup()
    {
        if (_outputSession is null) return "输出会话未配置";
        if (IsOutputDraining) return "上次输出尚未结束，请等待写入完成";
        if (OutputExpectedFrameCount <= 0) return "没有可输出的帧";
        var unmapped = OutputMappingRows.Where(r => r.Target is null).Select(r => r.SourceLabel).ToList();
        if (unmapped.Count > 0) return $"未映射源通道：{string.Join("、", unmapped)}";
        if (OutputTargets.Count == 0) return "没有已连接的目标通道";
        var missing = OutputMappingRows
            .Select(r => r.Target!.Channel)
            .Distinct()
            .Where(c => !OutputTargets.Any(t => t.Channel == c))
            .Select(c => c.ToString())
            .ToList();
        return missing.Count > 0 ? $"目标通道未连接：{string.Join("、", missing)}" : null;
    }

    [RelayCommand(CanExecute = nameof(CanConfirmBusOutput))]
    private void ConfirmBusOutput()
    {
        var error = ValidateOutputSetup();
        if (error is not null)
        {
            OutputErrorMessage = error;
            return;
        }

        var mapping = OutputMappingRows.ToDictionary(r => r.SourceChannel, r => r.Target!.Channel);
        if (_outputSession is null)
        {
            OutputErrorMessage = "输出会话未配置";
            return;
        }
        if (!_outputSession.TryAuthorize(mapping, out var authError))
        {
            OutputErrorMessage = authError ?? "输出授权失败";
            return;
        }

        OutputErrorMessage = null;
        IsOutputPanelOpen = false;
        OutputSummaryText = $"已授权输出 {OutputExpectedFrameCount} 帧到总线";
        StatusMessage = OutputSummaryText;
        RefreshOutputState();
    }

    private void StopBusOutput()
    {
        if (!IsBusOutputActive) return;
        CancelBusOutput();
        StatusMessage = "已解除总线输出，继续播放前可重新确认输出目标";
    }

    [RelayCommand]
    private void CancelBusOutput()
    {
        if (_outputSession is { IsAuthorized: true })
        {
            _outputSession.Revoke(
                ReplayOutputFailureKind.AuthorizationRevoked,
                "用户切回仅预览",
                notifyFailure: false);
        }
        OutputErrorMessage = null;
        OutputSummaryText = "仅预览，不发送帧";
        StatusMessage = "已切回仅预览";
        RefreshOutputState();
    }
}
