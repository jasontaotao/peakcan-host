using CommunityToolkit.Mvvm.Input;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class ScriptViewModel
{
    // Flow: Script execution (Run + Stop commands).
    // Methods moved verbatim from ScriptViewModel.cs.
    //
    // Cross-flow callers (stay as plain calls via partial-class visibility):
    //   - RunAsync -> _engine.RunAsync (main field)
    //   - RunAsync -> LogScriptCompleted / LogScriptFailed / LogScriptException (Flow: Logging)
    //   - Stop -> _engine.Stop (main field)
    //   - Stop -> LogScriptStopped (Flow: Logging)
    //   - CanRun / CanStop -> IsRunning (main [ObservableProperty] property)
    //
    // [RelayCommand] attributes MUST travel with their methods.

    private bool _stopRequested;

    /// <summary>脚本引擎的服务真值（含取消请求后、任务真正收尾前的窗口）。</summary>
    public bool IsEngineRunning => _engine.IsRunning;

    /// <summary>Run the current script.</summary>
    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RunAsync()
    {
        if (string.IsNullOrWhiteSpace(ScriptText)) return;

        IsRunning = true;
        _stopRequested = false;
        StatusText = "Running...";
        OutputLines.Clear();

        try
        {
            var result = await _engine.RunAsync(ScriptText).ConfigureAwait(true);

            if (_stopRequested)
            {
                StatusText = "Stopped";
                LogScriptStopped(_logger);
            }
            else if (result.Success)
            {
                StatusText = "Completed";
                LogScriptCompleted(_logger);
            }
            else
            {
                StatusText = $"Error: {result.Error}";
                LogScriptFailed(_logger, result.Error ?? "Unknown error");
            }
        }
        catch (Exception ex)
        {
            StatusText = $"Error: {ex.Message}";
            LogScriptException(_logger, ex);
        }
        finally
        {
            _stopRequested = false;
            IsRunning = false;
        }
    }

    // 第 7 批：Stop 只是请求，不能提前把 IsRunning 翻 false。
    // 引擎任务可能仍在收尾；CanRun 同时看引擎真值，防止后台未退出时重入。
    private bool CanRun() => !IsRunning && !_engine.IsRunning;

    /// <summary>
    /// 发出停止请求。可在关闭视图/全局 Stop 时直接调用；不阻塞 UI，
    /// 也不提前改写 IsRunning（由 RunAsync 的 finally 负责）。
    /// </summary>
    public void RequestStop()
    {
        if (!_engine.IsRunning) return;
        _stopRequested = true;
        _engine.Stop();
        StatusText = "正在停止...";
    }

    /// <summary>
    /// 等待停止请求后的真实收尾：引擎任务结束且 VM 的运行标记复位。
    /// <para>
    /// 供工作区切换/退出等需要“停止后不再有在途脚本”的编排调用。方法本身只
    /// await，不阻塞 UI 线程；没有运行中的脚本时立即完成。超时/取消由
    /// <paramref name="ct"/> 控制并向上抛 <see cref="OperationCanceledException"/>。
    /// </para>
    /// </summary>
    public async Task WaitForStopAsync(CancellationToken ct)
    {
        await _engine.WaitForCompletionAsync(ct).ConfigureAwait(true);

        // 引擎任务结束后，RunAsync 的 finally 还要在 UI 上下文把 IsRunning 复位；
        // 逐个消息泵等待，保证返回时两个真值都已是 false。
        while (IsRunning || _engine.IsRunning)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(10, ct).ConfigureAwait(true);
        }
    }

    /// <summary>Stop the running script.</summary>
    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop() => RequestStop();

    private bool CanStop() => IsRunning || _engine.IsRunning;
}
