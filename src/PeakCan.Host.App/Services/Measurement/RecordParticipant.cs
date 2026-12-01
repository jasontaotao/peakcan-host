using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Services.Measurement;

/// <summary>
/// 记录参与者：停止 = <see cref="RecordService.StopRecording"/>；启动 = 仅在已武装时开录。
/// <para>
/// <b>Start 必须先判 IsActive 短路。</b><c>RecordService.StartRecording</c> 首行是
/// <c>if (_isRecording) StopRecordingInner()</c>，随后以 <c>append: false</c> 重开同一文件——
/// 记录中再按全局 Start 会静默截断当前文件。这不是理论风险，是 Read 到的第一行代码。
/// </para>
/// </summary>
internal sealed class RecordParticipant : IMeasurementParticipant
{
    private readonly RecordService _record;
    private readonly RecordViewModel _vm;
    private readonly Action<Action> _marshal;

    /// <param name="record">记录服务。</param>
    /// <param name="vm">记录面板 VM（读 IsArmed / OutputPath / Format）。</param>
    /// <param name="marshal">
    /// 封送到 UI 线程的执行器；null = 用 <c>RunOnUiPost</c>。
    /// <para>
    /// <b>为什么需要封送（M6）：</b>宿主关停路径是
    /// <c>App.OnExit</c>（<c>ConfigureAwait(false)</c>）→ <c>_host.Dispose()</c>
    /// → <c>RecordService.Dispose</c> → <c>StopRecordingInner</c>，
    /// 全在<b>线程池线程</b>上。若这里直接把 <c>RecordingStateChanged</c> 转成
    /// <c>ActiveChanged</c>，协调器会据此在非 UI 线程上刷 VM 属性（顶部状态文字、
    /// 按钮 CanExecute），WPF 绑定属性跨线程更新。
    /// </para>
    /// </param>
    public RecordParticipant(
        RecordService record, RecordViewModel vm, Action<Action>? marshal = null)
    {
        _record = record ?? throw new ArgumentNullException(nameof(record));
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        _marshal = marshal ?? (static action => action.RunOnUiPost());
        _record.RecordingStateChanged += OnRecordingStateChanged;
    }

    public string ParticipantId => "record";
    public string DisplayName => "记录";
    public int StopOrder => 5;
    public bool IsActive => _record.IsRecording;
    public bool HasResidualAfterStop => false;
    public string? StopConfirmation => null;

    public event EventHandler? ActiveChanged;

    public Task<StopOutcome> StopAsync(CancellationToken ct)
    {
        _record.StopRecording();
        return Task.FromResult(new StopOutcome(ParticipantId, DisplayName, StopStatus.Stopped, null));
    }

    public Task<StartOutcome?> StartAsync(CancellationToken ct)
    {
        // 已在录：no-op。不短路就是静默截断文件。
        if (_record.IsRecording) return Task.FromResult<StartOutcome?>(null);

        if (!_vm.IsArmed) return Task.FromResult<StartOutcome?>(null);

        if (string.IsNullOrWhiteSpace(_vm.OutputPath))
        {
            // 必须区分「已武装但路径无效」与「未武装」——后者会让用户以为勾选丢了。
            return Task.FromResult<StartOutcome?>(
                new StartOutcome(ParticipantId, DisplayName, false, "记录已武装但输出路径无效，未开始录制"));
        }

        _record.StartRecording(_vm.OutputPath, _vm.Format);
        return Task.FromResult<StartOutcome?>(
            new StartOutcome(ParticipantId, DisplayName, true, null));
    }

    // M6：事件可能从线程池线程到达（宿主关停路径），必须封送到 UI 线程再转发。
    private void OnRecordingStateChanged()
        => _marshal(() => ActiveChanged?.Invoke(this, EventArgs.Empty));
}
