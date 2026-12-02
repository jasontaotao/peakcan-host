namespace PeakCan.Host.Core.Uds;

/// <summary>
/// 把一次 UDS 请求翻成给人看的中文名。**只拼关键参数，不解析 payload 语义**——
/// 真正的解码属于各面板的职责，这里只回答「这条事务是什么」。
/// </summary>
public static class UdsRequestNaming
{
    /// <param name="sid">服务 ID（payload 的首字节）。</param>
    /// <param name="payload">完整请求字节（含 SID）。长度不足时退化为占位，不抛异常。</param>
    public static string Describe(byte sid, ReadOnlySpan<byte> payload) => sid switch
    {
        0x10 => $"会话切换 0x{ByteAt(payload, 1):X2}",
        0x11 => "ECU 复位",
        0x14 => "清除 DTC",
        0x19 => "读取 DTC",
        0x22 => $"读取 DID 0x{Dword16At(payload, 1):X4}",
        0x27 => $"安全访问 0x{ByteAt(payload, 1):X2}",
        0x28 => $"通信控制 0x{ByteAt(payload, 1):X2}",
        0x2E => $"写入 DID 0x{Dword16At(payload, 1):X4}",
        0x31 => $"例程控制 0x{Dword16At(payload, 2):X4}",
        0x3E => "TesterPresent",
        >= 0x34 and <= 0x37 => "传输数据",
        _ => $"{sid:X2} 请求",
    };

    private static byte ByteAt(ReadOnlySpan<byte> payload, int index)
        => index < payload.Length ? payload[index] : (byte)0;

    private static ushort Dword16At(ReadOnlySpan<byte> payload, int index)
        => (ushort)((ByteAt(payload, index) << 8) | ByteAt(payload, index + 1));
}
