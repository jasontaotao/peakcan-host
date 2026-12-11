using PeakCan.Host.Analysis.J1939;
using PeakCan.Host.Core.J1939;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// J1939 重组表行：分析层记录 + 展示层字段。
/// <para>
/// 载荷 hex 与 DBC 解码串放在这里而不是污染分析层记录：分析层只负责
/// 重组事实，展示口径（当前 DBC、DBC 不可用时就空着）属于视图模型。
/// </para>
public sealed class ReassembledMessageRow
{
    public ReassembledMessageRow(
        ReassembledJ1939Message source, string messageName, string dataHex, string decodedText)
    {
        Source = source;
        MessageName = messageName;
        DataHex = dataHex;
        DecodedText = decodedText;
    }

    public ReassembledJ1939Message Source { get; }

    public double TimestampSec => Source.TimestampSec;

    public J1939Message? Message => Source.Message;

    public ReassemblyStatus Status => Source.Status;

    public string? Detail => Source.Detail;

    /// <summary>DBC 报文名；未载入 DBC 或会话无消息时为空，DBC 无对应定义时为「未定义」。</summary>
    public string MessageName { get; }

    /// <summary>完整重组载荷的十六进制串（字节间单空格），无消息时为空。</summary>
    public string DataHex { get; }

    /// <summary>
    /// 完整载荷按 DBC 解码出的信号串。<para>
    /// 只有 Complete 且载荷覆盖 DBC 定义长度时才解码；截断/丢包载荷含 0xFF
    /// 占位、长度不足时越界信号会被 0 补齐——这两种情况明确标注「未解码」，
    /// 绝不把占位值伪装成真实信号值。
    /// </para>
    /// </summary>
    public string DecodedText { get; }
}
