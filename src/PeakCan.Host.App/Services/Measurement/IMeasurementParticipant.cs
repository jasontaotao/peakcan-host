namespace PeakCan.Host.App.Services.Measurement;

/// <summary>停止结果的三态（总 spec §6.3）。</summary>
public enum StopStatus
{
    /// <summary>完全停止。</summary>
    Stopped,
    /// <summary>主功能已停，但仍有残余（如 CAN 硬件仍连接）。</summary>
    PartiallyStopped,
    /// <summary>停止失败。</summary>
    Failed,
}

/// <summary>单个参与者的停止结果。</summary>
/// <param name="ParticipantId">稳定标识，不是显示名——两个「周期发送」不能混淆。</param>
/// <param name="DisplayName">给用户看的名字。</param>
/// <param name="Status">三态。</param>
/// <param name="Detail">残余说明或失败原因；无则 null。</param>
public sealed record StopOutcome(
    string ParticipantId,
    string DisplayName,
    StopStatus Status,
    string? Detail,
    bool StillRunning = false,
    bool KeptConnection = false);

/// <summary>单个参与者的启动结果。</summary>
public sealed record StartOutcome(string ParticipantId, string DisplayName, bool Succeeded, string? Detail);

/// <summary>
/// 一个可被全局 Start/Stop 管辖的领域（总 spec §4.4）。
/// <para>
/// 协调器**不接管任何领域内部**——它只调用这里声明的公开控制面。领域自己保证
/// 停止顺序的内部正确性（例如 XCP 的 <c>BeforeStopAsync</c> 先停记录再停采集）。
/// </para>
/// </summary>
public interface IMeasurementParticipant
{
    /// <summary>稳定标识（如 <c>acquisition.can</c>）。不得用显示名代替。</summary>
    string ParticipantId { get; }

    /// <summary>显示名。</summary>
    string DisplayName { get; }

    /// <summary>
    /// 停止层号，小的先停（总 spec §6.3 的 DAG）：
    /// 1 = 写类（周期发送 / 台架 / HIL / 脚本 / 刷写 / TesterPresent），
    /// 2 = 回放，3 = XCP 采集，4 = CAN 采集门，5 = 记录。
    /// </summary>
    int StopOrder { get; }

    /// <summary>该领域当前是否还有可停止的活动。必须读服务真值，不得读轮询缓存。</summary>
    bool IsActive { get; }

    /// <summary>
    /// 停止后是否有残余。为 true 时汇总必须报 <see cref="StopStatus.PartiallyStopped"/>。
    /// <para>
    /// 与 <see cref="IsActive"/> 是两个维度：CAN 采集门关闭后 <see cref="IsActive"/> 为 false
    /// （不再向测量 sink 分发），但本属性为 true（硬件仍连接、ISO-TP 仍接收）。
    /// 分开之后，Stop 按钮不会因为硬件常连而永久可用，汇总也不会把残余报成「已停止」。
    /// </para>
    /// </summary>
    bool HasResidualAfterStop { get; }

    /// <summary>停止前的确认文案；null = 无需额外确认。</summary>
    string? StopConfirmation { get; }

    /// <summary>执行停止。返回真实结果，不得吞异常后报成功。</summary>
    Task<StopOutcome> StopAsync(CancellationToken ct);

    /// <summary>全局 Start 时的动作。不参与 Start 的领域返回 null（不产生 StartOutcome）。</summary>
    Task<StartOutcome?> StartAsync(CancellationToken ct);

    /// <summary>活动状态变化。协调器据此刷新按钮可用性与任务计数。</summary>
    event EventHandler? ActiveChanged;
}
