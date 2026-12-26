using System.ComponentModel;

namespace PeakCan.Host.App.Services.Measurement;

/// <summary>
/// 通用参与者：把「读状态 + 执行停止」包成 <see cref="IMeasurementParticipant"/>。
/// <para>
/// 十三个领域里有九个的形状是一样的（读一个 bool 属性、调一个已有的 Stop 方法），
/// 为它们各写一个类只是复制粘贴。<b>CAN 采集、记录、XCP、刷写</b> 有特殊语义，
/// 另用专门的构造参数表达，不另立类。
/// </para>
/// </summary>
internal sealed class MeasurementParticipant : IMeasurementParticipant
{
    private readonly Func<bool> _isActive;
    private readonly Func<CancellationToken, Task> _stop;
    private readonly Func<CancellationToken, Task<StartOutcome?>>? _start;
    private readonly INotifyPropertyChanged? _stateSource;
    private readonly string[] _activePropertyNames;
    private readonly bool _recheckActiveAfterStop;

    public MeasurementParticipant(
        string participantId,
        string displayName,
        int stopOrder,
        Func<bool> isActive,
        Func<CancellationToken, Task> stop,
        bool hasResidualAfterStop = false,
        string? stopConfirmation = null,
        Func<CancellationToken, Task<StartOutcome?>>? start = null,
        INotifyPropertyChanged? stateSource = null,
        bool recheckActiveAfterStop = false,
        params string[] activePropertyNames)
    {
        ParticipantId = participantId ?? throw new ArgumentNullException(nameof(participantId));
        DisplayName = displayName ?? throw new ArgumentNullException(nameof(displayName));
        StopOrder = stopOrder;
        _isActive = isActive ?? throw new ArgumentNullException(nameof(isActive));
        _stop = stop ?? throw new ArgumentNullException(nameof(stop));
        HasResidualAfterStop = hasResidualAfterStop;
        StopConfirmation = stopConfirmation;
        _recheckActiveAfterStop = recheckActiveAfterStop;
        _start = start;
        _stateSource = stateSource;
        _activePropertyNames = activePropertyNames;

        if (_stateSource is not null)
        {
            _stateSource.PropertyChanged += OnStateSourcePropertyChanged;
        }
    }

    public string ParticipantId { get; }
    public string DisplayName { get; }
    public int StopOrder { get; }
    public bool HasResidualAfterStop { get; }
    public string? StopConfirmation { get; }
    public bool IsActive => _isActive();

    public event EventHandler? ActiveChanged;

    public async Task<StopOutcome> StopAsync(CancellationToken ct)
    {
        try
        {
            await _stop(ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // 取消不是「停止成功」也不是「停止失败」——它是用户中断。
            // 报 Failed 并带原因，让汇总能如实显示，不混进「已停止」。
            return new StopOutcome(ParticipantId, DisplayName, StopStatus.Failed, "停止被取消");
        }
        catch (Exception ex)
        {
            // 不得吞异常后报成功（总 spec §6.3）。原因带给用户。
            return new StopOutcome(ParticipantId, DisplayName, StopStatus.Failed, ex.Message);
        }

        // 第 7 批：异步任务（脚本/HIL）取消后可能仍在收尾。以活动真值复核，
        // 不得把「已发取消请求」汇成「已停止」（总 spec §6.3 三态内表达）。
        if (_recheckActiveAfterStop && _isActive())
        {
            return new StopOutcome(
                ParticipantId, DisplayName, StopStatus.PartiallyStopped,
                "任务仍在收尾，已发取消请求", StillRunning: true);
        }

        return new StopOutcome(
            ParticipantId,
            DisplayName,
            HasResidualAfterStop ? StopStatus.PartiallyStopped : StopStatus.Stopped,
            HasResidualAfterStop ? "硬件仍连接，仍在接收" : null,
            KeptConnection: HasResidualAfterStop);
    }

    public Task<StartOutcome?> StartAsync(CancellationToken ct)
        => _start is null ? Task.FromResult<StartOutcome?>(null) : _start(ct);

    private void OnStateSourcePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 只关心会改变 IsActive 的属性。不过滤会让 Trace 那种高频 PropertyChanged
        // 的 VM 把 CanExecute 刷新打成热点。
        if (_activePropertyNames.Length == 0) return;
        for (var i = 0; i < _activePropertyNames.Length; i++)
        {
            if (string.Equals(_activePropertyNames[i], e.PropertyName, StringComparison.Ordinal))
            {
                ActiveChanged?.Invoke(this, EventArgs.Empty);
                return;
            }
        }
    }
}
