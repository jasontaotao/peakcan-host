using PeakCan.HIL.Core;

namespace PeakCan.Host.Core.Uds.Observation;

/// <summary>
/// 一次 UDS 事务的只读观察者。实现方**不得**影响请求/响应流程——
/// 这里的方法只在既有路径上被调用，返回值与异常都不参与协议判定。
/// <para>
/// 刻意不含「来自哪套栈」的概念：同一个追踪器服务诊断栈与刷写栈，
/// 由组合根用 <c>CreateObserver(origin)</c> 造两个带固定 origin 的适配器。
/// </para>
/// </summary>
public interface IUdsTransactionObserver
{
    /// <summary>请求即将发出（在 ISO-TP 发送之前）。</summary>
    /// <param name="sid">请求的 SID。</param>
    /// <param name="payload">完整请求字节（含 SID）。</param>
    /// <param name="p2">当前生效的 P2（首次响应等待）。</param>
    /// <param name="p2Star">当前生效的 P2*（收到 0x78 后的等待）。</param>
    void OnRequestSent(byte sid, ReadOnlyMemory<byte> payload, TimeSpan p2, TimeSpan p2Star);

    /// <summary>重组后的响应到达，携带该消息的**首帧**身份。</summary>
    /// <param name="payload">完整响应字节（含 SID）。</param>
    /// <param name="frame">首帧的原始 CAN 帧（含真实通道与时间戳）。</param>
    void OnResponseReceived(ReadOnlyMemory<byte> payload, CanFrame frame);
}
