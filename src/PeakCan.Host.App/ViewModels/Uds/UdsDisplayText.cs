using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.FlashPipeline;

namespace PeakCan.Host.App.ViewModels.Uds;

/// <summary>
/// UDS 界面的中文显示映射。
/// <para>
/// 枚举值本身不能改名——JSON profile、PipelineExecutor 的分派和序列化都依赖
/// 枚举名；界面显示统一经过这一层，把「协议/服务名保留英文、周围说明中文」
/// 的约定集中在一处，避免各 XAML/VM 各自维护一份译文。
/// </para>
/// </summary>
public static class UdsDisplayText
{
    public static string StepKind(FlashStepKind kind) => kind switch
    {
        FlashStepKind.PreCheck             => "预检查（PreCheck）",
        FlashStepKind.SessionControl       => "会话切换（SessionControl）",
        FlashStepKind.SecurityAccess       => "安全访问（SecurityAccess）",
        FlashStepKind.Erase                => "擦除（Erase）",
        FlashStepKind.DownloadTransfer     => "下载传输（DownloadTransfer）",
        FlashStepKind.Verify               => "校验（Verify）",
        FlashStepKind.EcuReset             => "ECU 复位（ECUReset）",
        FlashStepKind.DependencyCheck      => "编程依赖性检查（DependencyCheck）",
        FlashStepKind.FlashDriverDownload  => "刷写驱动下载（FlashDriverDownload）",
        FlashStepKind.CommunicationControl => "通信控制（CommunicationControl 0x28）",
        FlashStepKind.DtcControl           => "清除 DTC（DTCControl 0x14）",
        _                                  => kind.ToString(),
    };

    /// <summary>
    /// 步骤中文名（Task 7 的「当前步骤／失败步骤」显示）。与 <see cref="StepKind"/> 共用
    /// 同一份映射——保留两个入口只为界面语义更直白，映射本身只有一份。
    /// </summary>
    public static string StepKindText(FlashStepKind kind) => StepKind(kind);

    public static string Addressing(AddressingMode mode) => mode switch
    {
        AddressingMode.Physical   => "物理寻址",
        AddressingMode.Functional => "功能寻址",
        _                         => mode.ToString(),
    };

    public static string SecurityMode(SecurityAccessMode mode) => mode switch
    {
        SecurityAccessMode.Manual => "手动",
        SecurityAccessMode.Dll    => "DLL",
        SecurityAccessMode.Auto   => "自动（未实现）",
        _                         => mode.ToString(),
    };

    public static string ResetType(EcuResetType type) => type switch
    {
        EcuResetType.HardReset  => "硬复位（0x01）",
        EcuResetType.KeyOffOn   => "钥匙上下电复位（0x02）",
        EcuResetType.SoftReset  => "软复位（0x03）",
        _                       => type.ToString(),
    };

    public static string CommSubFunction(CommunicationSubFunction sub) => sub switch
    {
        CommunicationSubFunction.EnableRxAndTx       => "使能收发（0x00）",
        CommunicationSubFunction.EnableRxDisableTx   => "使能接收、禁用发送（0x01）",
        CommunicationSubFunction.DisableRxAndTx       => "禁用收发（0x02）",
        CommunicationSubFunction.DisableRxEnableTx    => "禁用接收、使能发送（0x03）",
        _                                            => sub.ToString(),
    };

    public static string Checksum(ChecksumAlgorithm algorithm) => algorithm switch
    {
        ChecksumAlgorithm.Crc32      => "CRC-32",
        ChecksumAlgorithm.Crc16      => "CRC-16",
        ChecksumAlgorithm.OemDefined => "OEM 自定义",
        _                            => algorithm.ToString(),
    };

    /// <summary>
    /// 否定响应码（NRC）的完整显示文案，如 <c>NRC 0x73（块序号错误）</c>。
    /// 覆盖 <see cref="UdsNegativeResponseCode"/> 现有成员；未定义值只回落到 hex（绝不编造名称）。
    /// 报告与界面共用这一份映射。
    /// </summary>
    public static string NegativeResponseCodeText(byte nrc)
    {
        var name = (UdsNegativeResponseCode)nrc switch
        {
            UdsNegativeResponseCode.GeneralReject => "一般拒绝",
            UdsNegativeResponseCode.ServiceNotSupported => "服务不支持",
            UdsNegativeResponseCode.SubFunctionNotSupported => "子功能不支持",
            UdsNegativeResponseCode.IncorrectMessageLength => "报文长度或格式无效",
            UdsNegativeResponseCode.ResponseTooLong => "响应过长",
            UdsNegativeResponseCode.ConditionsNotCorrect => "条件不满足",
            UdsNegativeResponseCode.RequestSequenceError => "请求顺序错误",
            UdsNegativeResponseCode.NoResponseFromSubnet => "子网组件无响应",
            UdsNegativeResponseCode.FailurePreventsExecution => "故障阻止执行",
            UdsNegativeResponseCode.RequestOutOfRange => "请求超出范围",
            UdsNegativeResponseCode.SecurityAccessDenied => "安全访问被拒绝",
            UdsNegativeResponseCode.InvalidKey => "密钥无效",
            UdsNegativeResponseCode.ExceededNumberOfAttempts => "尝试次数超限",
            UdsNegativeResponseCode.RequiredTimeDelayNotExpired => "所需延时未到",
            UdsNegativeResponseCode.UploadDownloadNotAccepted => "上传/下载未被接受",
            UdsNegativeResponseCode.TransferDataSuspended => "传输数据挂起",
            UdsNegativeResponseCode.GeneralProgrammingFailure => "一般编程失败",
            UdsNegativeResponseCode.WrongBlockSequenceCounter => "块序号错误",
            UdsNegativeResponseCode.SubFunctionNotSupportedInActiveSession => "当前会话不支持该子功能",
            UdsNegativeResponseCode.ServiceNotSupportedInActiveSession => "当前会话不支持该服务",
            _ => null,
        };

        return name is null ? $"NRC 0x{nrc:X2}" : $"NRC 0x{nrc:X2}（{name}）";
    }

    public static string FirmwareFormatText(FirmwareFormat format) => format switch
    {
        FirmwareFormat.RawBinary    => "裸二进制",
        FirmwareFormat.IntelHex     => "Intel HEX",
        FirmwareFormat.MotorolaS19  => "Motorola S19",
        _                           => format.ToString(),
    };

    /// <summary>会话名（ISO 14229 0x10 的子功能）。未知值保留 hex 便于排查。</summary>
    public static string Session(byte sessionType) => sessionType switch
    {
        0x01 => "默认",
        0x02 => "扩展",
        0x03 => "编程",
        _    => $"0x{sessionType:X2}",
    };

    /// <summary>
    /// 例程行的内部状态（英文，作为 <c>CanRun</c> 判据）→ 表格显示中文。
    /// </summary>
    public static string RoutineStatus(string status) => status switch
    {
        "Idle"      => "空闲",
        "Running"   => "执行中",
        "Completed" => "已完成",
        "Failed"    => "失败",
        "Stopped"   => "已停止",
        _           => status,
    };
}
