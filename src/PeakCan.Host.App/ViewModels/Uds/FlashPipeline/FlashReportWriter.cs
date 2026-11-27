using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace PeakCan.Host.App.ViewModels.Uds.FlashPipeline;

/// <summary>
/// 把 <see cref="FlashReport"/> 写成 JSON 或 Markdown。两种输出都只使用报告对象本身的
/// 白名单字段；writer 不认识 <see cref="FlashProfile"/> / 步骤快照，因此没有泄漏密钥的入口。
/// </summary>
public static class FlashReportWriter
{
    // WriteIndented：报告是给人看的归档文件。UnsafeRelaxedJsonEscaping 只为避免把中文
    // 转成 \uXXXX（默认 encoder 会逃逸非 ASCII），输出仍是合法 JSON；不启用字符串枚举
    // 转换器——DTO 里的 Outcome/Kind 本来就是字符串。
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string ToJson(FlashReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return JsonSerializer.Serialize(report, JsonOptions);
    }

    public static string ToMarkdown(FlashReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var sb = new StringBuilder(1024);
        sb.AppendLine("# 刷写报告");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"- 运行 ID：`{report.RunId}`");
        var canId = report.ProgrammingCanId;
        var canIdLine = "- 编程 CAN ID：请求 0x"
            + canId.RequestId.ToString("X3", CultureInfo.InvariantCulture)
            + "，响应 0x" + canId.ResponseId.ToString("X3", CultureInfo.InvariantCulture)
            + (canId.FunctionalId is { } functionalId
                ? "，功能 0x" + functionalId.ToString("X3", CultureInfo.InvariantCulture)
                : string.Empty);
        sb.AppendLine(canIdLine);
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"- 出错自动复位：{(report.AutoResetOnFailure ? "是" : "否")}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- 开始时间：{FormatTime(report.StartedAt)}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- 结束时间：{FormatTime(report.EndedAt)}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- 结果：{report.Outcome}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- 自动复位：{report.AutoReset}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- 收尾：{report.Teardown}");
        sb.AppendLine();

        sb.AppendLine("## 固件文件");
        sb.AppendLine();
        sb.AppendLine("| 文件 | 大小（字节） | SHA-256 |");
        sb.AppendLine("| --- | ---: | --- |");
        foreach (var file in report.Firmware)
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"| {Escape(file.Path)} | {file.Size} | `{file.Sha256}` |");
        sb.AppendLine();

        sb.AppendLine("## 步骤配置");
        sb.AppendLine();
        sb.AppendLine("| # | 步骤 | 启用 | 参数 |");
        sb.AppendLine("| ---: | --- | --- | --- |");
        foreach (var step in report.StepParameters)
        {
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"| {step.Index} | {Escape(step.Kind)} | {(step.IsEnabled ? "是" : "否")} | " +
                $"{Escape(ParameterSummary(step))} |");
        }
        sb.AppendLine();

        sb.AppendLine("## 执行步骤");
        sb.AppendLine();
        sb.AppendLine("| # | 步骤 | 开始 | 结束 | 耗时（ms） | 结果 | 错误 |");
        sb.AppendLine("| ---: | --- | --- | --- | ---: | --- | --- |");
        foreach (var step in report.Steps)
        {
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"| {step.Index} | {Escape(step.Kind)} | {FormatTime(step.StartedAt)} | " +
                $"{FormatTime(step.EndedAt)} | {step.DurationMs} | {Escape(step.Outcome)} | " +
                $"{Escape(step.Error ?? string.Empty)} |");
        }

        if (!string.IsNullOrEmpty(report.FailureDetail))
        {
            sb.AppendLine();
            sb.AppendLine("## 失败详情");
            sb.AppendLine();
            sb.AppendLine(Escape(report.FailureDetail));
        }

        return sb.ToString();
    }

    private static string FormatTime(DateTimeOffset value)
        => value.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);

    /// <summary>把非 null 的白名单参数拼成一行；绝不回读任何快照对象。</summary>
    private static string ParameterSummary(FlashReportStepParameters p)
    {
        var parts = new List<string>(12);
        if (p.Level is { } level) parts.Add($"Level 0x{level:X2}");
        if (p.Mode is { } mode) parts.Add($"模式：{mode}");
        if (p.SeedLength is { } seedLength) parts.Add($"SeedLength：{seedLength}");
        if (p.DllPath is { } dllPath) parts.Add($"DLL：{dllPath}");
        if (p.RoutineId is { } routineId) parts.Add($"RoutineId 0x{routineId:X4}");
        if (p.StartAddress is { } startAddress) parts.Add($"地址 0x{startAddress:X8}");
        if (p.EndAddress is { } endAddress) parts.Add($"结束地址 0x{endAddress:X8}");
        if (p.Size is { } size) parts.Add($"大小 {size} 字节");
        if (p.SegmentIndex is { } segmentIndex) parts.Add($"段 #{segmentIndex}");
        if (p.ChecksumAlgorithm is { } algorithm) parts.Add($"校验：{algorithm}");
        if (p.ResetType is { } resetType) parts.Add($"复位类型：{resetType}");
        if (p.CommunicationSubFunction is { } subFunction) parts.Add($"子功能：{subFunction}");
        if (p.DtcGroup is { } dtcGroup) parts.Add($"DTC 组 0x{dtcGroup:X6}");
        return parts.Count == 0 ? "（无参数）" : string.Join("，", parts);
    }

    /// <summary>Markdown 表格/段落转义：竖线会拆列，换行会断行。</summary>
    private static string Escape(string value)
        => value.Replace("|", "\\|", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);
}
