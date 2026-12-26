using System.Globalization;
using PeakCan.HIL.Core.Uds.IsoTp;
using PeakCan.Host.Core.Uds.FlashPipeline;

namespace PeakCan.Host.App.ViewModels.Uds.FlashPipeline;

/// <summary>
/// 刷写开始前展示给操作员的运行计划。只包含寻址、步骤、文件和地址范围，
/// 不携带 SecurityAccess 密钥或其他敏感参数。
/// </summary>
public sealed class FlashRunPlan
{
    private FlashRunPlan(
        IReadOnlyList<FlashRunPlanStep> steps,
        IReadOnlyList<FlashRunPlanImage> firmwareFiles,
        FlashRunPlanImage? flashDriver,
        CanIdConfig programmingCanId,
        bool autoResetOnFailure,
        int warningCount)
    {
        Steps = steps;
        FirmwareFiles = firmwareFiles;
        FlashDriver = flashDriver;
        ProgrammingCanId = programmingCanId;
        AutoResetOnFailure = autoResetOnFailure;
        WarningCount = warningCount;
        SummaryText = BuildSummaryText();
        DetailText = BuildDetailText();
        ConfirmationText = BuildConfirmationText();
    }

    public IReadOnlyList<FlashRunPlanStep> Steps { get; }
    public IReadOnlyList<FlashRunPlanImage> FirmwareFiles { get; }
    public FlashRunPlanImage? FlashDriver { get; }
    public CanIdConfig ProgrammingCanId { get; }
    public bool AutoResetOnFailure { get; }
    public int WarningCount { get; }

    /// <summary>运行计划的单行摘要，适合放在刷写页的配置检查区域。</summary>
    public string SummaryText { get; }

    /// <summary>运行计划的多行明细，适合在开始刷写前复核。</summary>
    public string DetailText { get; }

    /// <summary>确认弹窗使用的完整文案。</summary>
    public string ConfirmationText { get; }

    public static FlashRunPlan Create(
        FlashProfile profile,
        IReadOnlyList<FlashStep> enabledSteps,
        PreflightResult preflight)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(enabledSteps);
        ArgumentNullException.ThrowIfNull(preflight);

        var steps = enabledSteps
            .Select((step, index) => new FlashRunPlanStep(index + 1, step.Kind))
            .ToArray();
        var firmwareFiles = preflight.FirmwareFiles
            .Select(file => CreateImage(file.Path, file.Segments, null))
            .ToArray();
        var flashDriver = preflight.Driver is { } driver
            ? CreateImage(driver.Path, driver.Segments, (ulong)driver.Data.Length)
            : null;
        var warningCount = preflight.Issues.Count(issue => issue.Severity == PreflightSeverity.Warning);

        return new FlashRunPlan(
            steps,
            firmwareFiles,
            flashDriver,
            profile.ProgrammingCanId,
            profile.AutoResetOnFailure,
            warningCount);
    }

    private static FlashRunPlanImage CreateImage(
        string path,
        IReadOnlyList<FirmwareImageSegment> segments,
        ulong? rawBytes)
    {
        var ranges = segments.Select(segment =>
        {
            var start = (ulong)segment.StartAddress;
            var length = (ulong)segment.Data.Length;
            var end = length == 0 ? start : start + length - 1;
            return new FlashRunPlanAddressRange(start, end, length);
        }).ToArray();

        var payloadBytes = ranges.Aggregate<FlashRunPlanAddressRange, ulong>(
            0, (sum, range) => sum + range.Length);
        return new FlashRunPlanImage(path, ranges.Length, payloadBytes, rawBytes ?? payloadBytes, ranges);
    }

    private string BuildSummaryText()
    {
        var payloadBytes = FirmwareFiles.Aggregate<FlashRunPlanImage, ulong>(
            0, (sum, file) => sum + file.PayloadBytes);
        var driverText = FlashDriver is null ? "未配置驱动" : $"驱动 {FlashDriver.FileName}";
        return $"步骤 {Steps.Count} 个 · 固件 {FirmwareFiles.Count} 个 / {payloadBytes:N0} 字节 · " +
               $"{driverText} · 编程寻址 {FormatCanId(ProgrammingCanId.RequestId)} → " +
               FormatCanId(ProgrammingCanId.ResponseId);
    }

    private string BuildDetailText()
    {
        var lines = new List<string>
        {
            $"执行步骤：{string.Join(" → ", Steps.Select(step => step.DisplayText))}",
            $"编程寻址：Request {FormatCanId(ProgrammingCanId.RequestId)} / " +
            $"Response {FormatCanId(ProgrammingCanId.ResponseId)} / " +
            $"Functional {FormatOptionalCanId(ProgrammingCanId.FunctionalId)}" +
            $"（{(ProgrammingCanId.IsExtendedFrame ? "扩展帧" : "标准帧")}）",
            $"失败时自动复位：{(AutoResetOnFailure ? "是" : "否")}",
            "固件文件：",
        };

        if (FirmwareFiles.Count == 0)
            lines.Add("  （未加载）");
        else
            lines.AddRange(FirmwareFiles.Select(file => $"  · {file.DetailText}"));

        lines.Add("刷写驱动：");
        lines.Add(FlashDriver is null ? "  （未配置）" : $"  · {FlashDriver.DetailText}");
        return string.Join(Environment.NewLine, lines);
    }

    private string BuildConfirmationText()
    {
        var warningText = WarningCount > 0
            ? $"当前有 {WarningCount} 个警告，请确认这些警告不会影响本次操作。"
            : "配置检查通过。";
        return "即将开始刷写，请核对运行计划。" + Environment.NewLine + Environment.NewLine +
               DetailText + Environment.NewLine + Environment.NewLine + warningText + Environment.NewLine +
               "刷写过程中请勿断开 CAN 设备或 ECU。";
    }

    private string FormatCanId(uint id)
        => $"0x{id.ToString(ProgrammingCanId.IsExtendedFrame ? "X8" : "X3", CultureInfo.InvariantCulture)}";

    private string FormatOptionalCanId(uint? id)
        => id is { } value ? FormatCanId(value) : "未配置";
}

public sealed record FlashRunPlanStep(int Order, FlashStepKind Kind)
{
    public string DisplayText => $"{Order}. {UdsDisplayText.StepKindText(Kind)}（{Kind}）";
}

public sealed record FlashRunPlanAddressRange(ulong StartAddress, ulong EndAddress, ulong Length)
{
    public string DisplayText =>
        $"0x{StartAddress:X8} - 0x{EndAddress:X8}（{Length:N0} 字节）";
}

public sealed record FlashRunPlanImage(
    string Path,
    int SegmentCount,
    ulong PayloadBytes,
    ulong RawBytes,
    IReadOnlyList<FlashRunPlanAddressRange> Ranges)
{
    public string FileName => System.IO.Path.GetFileName(Path);

    public string AddressText => Ranges.Count == 0
        ? "无地址段"
        : string.Join("；", Ranges.Select(range => range.DisplayText));

    public string DetailText
    {
        get
        {
            var rawText = RawBytes == PayloadBytes ? string.Empty : $" · 已加载 {RawBytes:N0} 字节";
            return $"{FileName} · {SegmentCount} 段 · 载荷 {PayloadBytes:N0} 字节{rawText} · 地址 {AddressText}";
        }
    }
}
