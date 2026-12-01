namespace PeakCan.Host.Infrastructure.Channel;

/// <summary>
/// 标记：该 sink 属于「测量管线」（Trace / 统计 / DBC 解码 / J1939 / 台架读回）。
/// <para>
/// <see cref="ChannelRouter.CloseAcquisition"/> 之后，帧不再分发给实现了本接口的 sink。
/// 未实现者（诊断类：ISO-TP、记录、脚本 <c>CanApi</c>）继续收帧——停止采集不得打断
/// 正在进行的刷写或诊断。
/// </para>
/// <para>
/// 空接口是刻意的：它不引入任何行为，只是一个分类标记。用类型名硬编码判断会让
/// Infrastructure 层反向依赖 App 层的具体类型。
/// </para>
/// </summary>
public interface IMeasurementSink
{
}
