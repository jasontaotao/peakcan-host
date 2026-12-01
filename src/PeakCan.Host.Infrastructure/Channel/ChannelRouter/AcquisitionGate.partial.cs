// ChannelRouter/AcquisitionGate.partial.cs —— 应用层采集门（总 spec §2.3 / §4.4 / §6.3）。
//
// 与连接状态正交：可以「已连接 + 采集门关闭」。关的是应用层分发，不是硬件读循环。
// 读循环仍在跑，帧仍在到达——DroppedWhileClosed 会持续增长，这是刻意的诚实读数。

namespace PeakCan.Host.Infrastructure.Channel;

public sealed partial class ChannelRouter
{
    // volatile：OnChannelFrame 在 SDK 读线程上读，Open/Close 从 UI 线程写。
    private volatile bool _acquisitionOpen = true;
    private long _deliveredWhileOpen;
    private long _droppedWhileClosed;

    /// <summary>采集门是否打开。默认打开——宿主启动即采集是既有行为。</summary>
    public bool IsAcquisitionOpen => _acquisitionOpen;

    /// <summary>
    /// 门开期间分发的帧数。<b>按帧计</b>，不按 sink 计。
    /// 服务层读数：用于证明「采集确实在进行」，不是靠 UI 文字。
    /// </summary>
    public long DeliveredWhileOpen => Interlocked.Read(ref _deliveredWhileOpen);

    /// <summary>
    /// 门关期间被拦下的帧数。<b>按帧计一次</b>——一帧只要跳过了至少一个测量类 sink
    /// 就记一次，不随 sink 数量膨胀。
    /// </summary>
    public long DroppedWhileClosed => Interlocked.Read(ref _droppedWhileClosed);

    /// <summary>门状态翻转。只有真实翻转才触发，重复 Close/Open 不重复通知。</summary>
    public event Action? AcquisitionGateChanged;

    /// <summary>
    /// 关闭采集门：此后帧只分发给诊断类 sink（ISO-TP / 记录 / 脚本）。
    /// 幂等。
    /// </summary>
    public void CloseAcquisition()
    {
        if (!_acquisitionOpen) return;
        _acquisitionOpen = false;
        AcquisitionGateChanged?.Invoke();
    }

    /// <summary>
    /// 打开采集门：恢复向全部 sink 分发。幂等。
    /// <para>
    /// 恢复触发点（子 spec §11.5）：全局 Start、重连成功，以及（若有）
    /// Trace 的「恢复实时」。缺了重连那一个，用户按过一次 Stop 之后 Trace 永久冻结。
    /// </para>
    /// </summary>
    public void OpenAcquisition()
    {
        if (_acquisitionOpen) return;
        _acquisitionOpen = true;
        AcquisitionGateChanged?.Invoke();
    }
}
