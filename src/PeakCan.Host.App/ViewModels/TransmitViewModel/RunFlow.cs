using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PeakCan.Host.App.Models;
using PeakCan.Host.App.Services.Transmit;

namespace PeakCan.Host.App.ViewModels;

/// <summary>一次性发送与周期启停。一次性发送不与周期互斥（spec §0）。</summary>
public sealed partial class TransmitViewModel
{
    [ObservableProperty] private TransmitRunMode _runMode = TransmitRunMode.Concurrent;
    [ObservableProperty] private int _delayMs;
    [ObservableProperty] private int _iterations = 1;

    private bool CanSendSelected() => !IsRunning && SelectedRow is not null;
    private bool CanSendAll() => !IsRunning && Rows.Count > 0;
    private bool CanStartCyclic() => !IsCyclicRunning && Rows.Any(r => r.PeriodMs > 0);
    private bool CanStopCyclic() => IsCyclicRunning;

    [RelayCommand(CanExecute = nameof(CanSendSelected))]
    private async Task SendSelectedAsync()
    {
        if (SelectedRow is null) return;
        await RunOnceAsync([SelectedRow]);
    }

    [RelayCommand(CanExecute = nameof(CanSendAll))]
    private async Task SendAllAsync() => await RunOnceAsync(Rows.ToList());

    private async Task RunOnceAsync(IReadOnlyList<TransmitRow> rows)
    {
        var requestedIterations = Math.Max(1, Iterations);
        var targetChannel = rows.Count == 1
            ? rows[0].Channel ?? _executor.ActiveChannelId
            : null;
        Status = "发送中…";
        try
        {
            var result = await _executor.SendOnceAsync(
                rows, RunMode, DelayMs, requestedIterations);
            var confirmed = result.ConfirmedCount;
            var unconfirmed = Math.Max(0, result.SentCount - confirmed);
            var completedOperations = Interlocked.Increment(ref _completedSendOperations);
            var confirmedTotal = Interlocked.Add(ref _confirmedFrameTotal, confirmed);
            var unconfirmedTotal = Interlocked.Add(ref _unconfirmedFrameTotal, unconfirmed);
            var failed = Interlocked.Add(ref _failedFrameTotal, result.FailureCount);
            var channelText = targetChannel is { } channel
                ? $" · 通道 0x{channel.Handle:X2}"
                : string.Empty;
            Status = $"本次发送操作：链路确认 {confirmed} 帧 / 未确认 {unconfirmed} 帧 / 失败 {result.FailureCount} 帧"
                + $" · 配置循环 {result.IterationsCompleted}/{requestedIterations}"
                + channelText;
            CumulativeSendStatus = $"累计 {completedOperations} 次发送操作："
                + $"链路确认 {confirmedTotal} 帧 / 未确认 {unconfirmedTotal} 帧 / 失败 {failed} 帧";
        }
        catch (OperationCanceledException)
        {
            Status = "发送已取消";
        }
        catch (Exception ex)
        {
            Status = $"本次发送未完成：{ex.Message}";
            _logger.LogError(ex, "Transmit one-shot run failed");
        }
        finally
        {
            NotifyCommands();
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartCyclic))]
    private void StartCyclic()
    {
        _executor.StartCyclic(Rows);
        Status = $"正在周期发送：{Rows.Count(r => r.PeriodMs > 0)} 行";
        NotifyCommands();
    }

    [RelayCommand(CanExecute = nameof(CanStopCyclic))]
    private async Task StopCyclicAsync()
    {
        Status = "正在停止…";
        await _executor.StopCyclicAsync(null, CancellationToken.None);
        Status = "已停止";
        NotifyCommands();
    }

    [RelayCommand]
    private void StartSelectedCyclic()
    {
        if (SelectedRow is { PeriodMs: > 0 } row)
        {
            _executor.StartCyclic(row);
            NotifyCommands();
        }
    }

    [RelayCommand]
    private async Task StopSelectedCyclicAsync()
    {
        if (SelectedRow is { } row)
        {
            await _executor.StopCyclicAsync(row, CancellationToken.None);
            NotifyCommands();
        }
    }

    private void NotifyCommands()
    {
        AddRowCommand.NotifyCanExecuteChanged();
        RemoveRowCommand.NotifyCanExecuteChanged();
        DuplicateRowCommand.NotifyCanExecuteChanged();
        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
        ClearRowsCommand.NotifyCanExecuteChanged();
        SendSelectedCommand.NotifyCanExecuteChanged();
        SendAllCommand.NotifyCanExecuteChanged();
        StartCyclicCommand.NotifyCanExecuteChanged();
        StopCyclicCommand.NotifyCanExecuteChanged();
        StartSelectedCyclicCommand.NotifyCanExecuteChanged();
        StopSelectedCyclicCommand.NotifyCanExecuteChanged();
        SaveConfigCommand.NotifyCanExecuteChanged();
        LoadConfigCommand.NotifyCanExecuteChanged();
        DeleteConfigCommand.NotifyCanExecuteChanged();
    }
}
