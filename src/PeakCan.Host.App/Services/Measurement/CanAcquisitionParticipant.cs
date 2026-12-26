using PeakCan.Host.Infrastructure.Channel;

namespace PeakCan.Host.App.Services.Measurement;

/// <summary>
/// CAN 采集参与者：停止 = 关闭 <see cref="ChannelRouter"/> 的应用层采集门。
/// <para>
/// <b>这不是显示暂停。</b>门关后测量类 sink（Trace / 统计 / 解码 / J1939 / 台架）
/// 不再收到帧，有 <c>DroppedWhileClosed</c> 服务层读数可证明。诊断类继续收帧，
/// 所以 Stop 不会打断正在进行的刷写。
/// </para>
/// <para>
/// <b>残余是诚实的</b>：已连接时硬件读循环仍在跑，帧仍在到达（只是不分发），
/// 所以 <see cref="HasResidualAfterStop"/> 为 true，汇总报「部分停止」。
/// 未连接时没有硬件在接收，不得这么报——那会让用户以为总线上还有东西。
/// 若将来要求「Stop 后硬件真的不接收」，需重做采集层，作为独立批次立项。
/// </para>
/// <para>
/// <b>连接维度</b>：门默认是开的，但「门开」不等于「在采集」——一根线都没连时
/// 帧根本不会到。<see cref="IsActive"/> 必须同时看连接状态，否则应用一启动
/// 顶部就宣称「采集中」。
/// </para>
/// <para>
/// <b>订阅者约束</b>：<see cref="ChannelRouter.AcquisitionGateChanged"/> 不隔离订阅者异常，
/// 本参与者的处理器只做事件转发，不得抛异常——否则会把门的开/关调用方带崩。
/// </para>
/// </summary>
internal sealed class CanAcquisitionParticipant : IMeasurementParticipant
{
    private readonly ChannelRouter _router;
    private readonly Func<bool> _hasConnectedChannel;

    /// <param name="router">采集门。</param>
    /// <param name="hasConnectedChannel">
    /// 当前是否有已连接的通道。null = 不判断连接（既有测试与未接线场景零回归）。
    /// </param>
    public CanAcquisitionParticipant(ChannelRouter router, Func<bool>? hasConnectedChannel = null)
    {
        _router = router ?? throw new ArgumentNullException(nameof(router));
        _hasConnectedChannel = hasConnectedChannel ?? (static () => true);
        _router.AcquisitionGateChanged += OnGateChanged;
    }

    public string ParticipantId => "acquisition.can";
    public string DisplayName => "CAN 采集";
    public int StopOrder => 4;
    public bool IsActive => _router.IsAcquisitionOpen && _hasConnectedChannel();
    // 未连接时没有硬件在接收，不得报残余——否则汇总会说「硬件仍连接并接收」。
    public bool HasResidualAfterStop => _hasConnectedChannel();
    public string? StopConfirmation => null;

    public event EventHandler? ActiveChanged;

    public Task<StopOutcome> StopAsync(CancellationToken ct)
    {
        var residual = HasResidualAfterStop;
        _router.CloseAcquisition();
        return Task.FromResult(residual
            ? new StopOutcome(ParticipantId, DisplayName, StopStatus.PartiallyStopped,
                "应用采集已停止，硬件仍连接并接收", KeptConnection: true)
            : new StopOutcome(ParticipantId, DisplayName, StopStatus.Stopped, null));
    }

    public Task<StartOutcome?> StartAsync(CancellationToken ct)
    {
        _router.OpenAcquisition();
        return Task.FromResult<StartOutcome?>(
            new StartOutcome(ParticipantId, DisplayName, true, null));
    }

    private void OnGateChanged() => ActiveChanged?.Invoke(this, EventArgs.Empty);
}
