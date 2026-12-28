using Peak.Can.Basic.BackwardCompatibility;
using PeakCan.HIL.Core;
using PeakCan.Host.Infrastructure.Channel;
using PeakCan.Host.Core;

namespace PeakCan.Host.Infrastructure.Peak;

public sealed partial class PeakCanChannel
{
    // 总线状态轮询节奏：读循环空闲时约 1ms 一轮 → 每 10 轮约 10ms 查一次。
    // 只在状态变化时上报，避免刷屏。
    private const int BusStatusPollIntervalIterations = 10;

    private int _busPollCounter;
    private int _lastBusStatus; // (int)TPCANStatus；最近一次成功查询
    private int _lastReportedBusStatus; // 读循环上次上报时看到的状态

    private static readonly TPCANStatus BusErrorMask = TPCANStatus.PCAN_ERROR_ANYBUSERR;

    private void ResetBusStatus()
    {
        _busPollCounter = 0;
        Volatile.Write(ref _lastBusStatus, 0);
        Volatile.Write(ref _lastReportedBusStatus, 0);
    }

    /// <summary>
    /// 轮询 CAN 控制器状态。没有接收方（无人 ACK）时控制器会把错误计数一路推高：
    /// BUSLIGHT → BUSHEAVY → BUSPASSIVE → BUSOFF。PEAK 的 Write/WriteFD 只保证
    /// 「进了发送队列」（返回 OK），不会等 ACK；不查状态的话用户要等队列写满
    /// （返回 XMTFULL）才看得到失败，所以必须主动查。
    /// </summary>
    protected override void PollBusHealth()
    {
        if (++_busPollCounter < BusStatusPollIntervalIterations) return;
        _busPollCounter = 0;

        var status = QueryBusStatus();
        Volatile.Write(ref _lastBusStatus, (int)status);
        var previous = (TPCANStatus)Volatile.Read(ref _lastReportedBusStatus);
        if (status == previous) return;
        Volatile.Write(ref _lastReportedBusStatus, (int)status);

        if ((status & BusErrorMask) != 0)
        {
            var description = DescribeBusStatus(status);
            FailPendingTransmits(description);
            RaiseReadLoopError(ReadLoopErrorKind.BusError,
                new InvalidOperationException(description));
        }
    }

    /// <summary>
    /// 轮询时读取实时控制器状态；异常由读循环骨架记录。
    /// </summary>
    private TPCANStatus QueryBusStatus() => _reader.GetStatus(_handle);

    private static string DescribeBusStatus(TPCANStatus status)
    {
        if ((status & TPCANStatus.PCAN_ERROR_BUSOFF) != 0)
            return "BUS-OFF（总线关闭：通常是没有其他节点应答 ACK，或波特率不一致）";
        if ((status & TPCANStatus.PCAN_ERROR_BUSPASSIVE) != 0)
            return "ERROR PASSIVE（错误被动：总线上可能没有其他节点应答 ACK）";
        if ((status & (TPCANStatus.PCAN_ERROR_BUSHEAVY
            | TPCANStatus.PCAN_ERROR_BUSWARNING)) != 0)
            return "ERROR WARNING（错误计数偏高：总线上可能没有其他节点应答 ACK）";
        return "BUS-LIGHT（错误计数偏高：请检查总线应答 / 终端电阻）";
    }

    // Flow A: ReadLoopFlow — P2-1 2026-09-06 骨架化重写。
    // 轮询调度 / 失败计数 / backoff / give-up 判定 / ReadLoopError 每订阅者隔离
    // 收敛到 ChannelReadLoop 骨架；本文件只剩 3 个厂商 hook。
    // （原 ReadLoopAsync 75 LoC + SafeEmitReadLoopError ~16 LoC 删除。）
    //
    // 注意：原先 main 文件里的 LogReadLoopException / LogReadLoopSubscriberThrew
    // 是丢失 [LoggerMessage] 属性的无实现 partial——调用点被编译器静默移除
    // （PEAK 读循环异常日志自 W18 拆分以来从未真正输出）。骨架持有带属性的
    // 声明，此类日志恢复；本文件不再有 loop 日志声明。

    /// <inheritdoc cref="ChannelReadLoop.DrainClassicFrames"/>
    protected override void DrainClassicFrames()
    {
        while (_reader.ReadClassic(_handle, out var msg, out var ts) == TPCANStatus.PCAN_ERROR_OK)
        {
            if ((msg.MSGTYPE & TPCANMessageType.PCAN_MESSAGE_ECHO) != 0)
            {
                CompleteTransmitEcho(DecodeClassic(msg, ts));
                continue;
            }
            EmitClassic(msg, ts);
            MarkFrameEmitted();
        }
    }

    /// <inheritdoc cref="ChannelReadLoop.DrainFdFrames"/>
    protected override void DrainFdFrames()
    {
        while (_reader.ReadFd(_handle, out var fdMsg, out var tsMicroseconds) == TPCANStatus.PCAN_ERROR_OK)
        {
            if ((fdMsg.MSGTYPE & TPCANMessageType.PCAN_MESSAGE_ECHO) != 0)
            {
                CompleteTransmitEcho(DecodeFd(fdMsg, tsMicroseconds));
                continue;
            }
            EmitFd(fdMsg, tsMicroseconds);
            MarkFrameEmitted();
        }
    }

    /// <summary>
    /// give-up 收口：best-effort Uninitialize（未来 ConnectAsync 可干净地重新
    /// Initialize）+ 连接门 MarkFailed（IsConnected → false，UI 不再显示假连接）。
    /// </summary>
    protected override void OnReadLoopGiveUp()
    {
        try { PCANBasic.Uninitialize(_handle); } catch (Exception) { /* best-effort */ }
        _gate.MarkFailed();
    }
}
