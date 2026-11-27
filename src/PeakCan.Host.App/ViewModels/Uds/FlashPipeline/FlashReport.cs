using System.Security.Cryptography;
using PeakCan.Host.Core.Uds.FlashPipeline;

namespace PeakCan.Host.App.ViewModels.Uds.FlashPipeline;

/// <summary>报告中的一条固件条目：源文件路径、段长之和、按段顺序拼接后的 SHA-256。</summary>
public sealed record FlashReportFile(string Path, long Size, string Sha256);

/// <summary>
/// 报告中的一步执行记录。刻意只保留时间/结果这类白名单字段，
/// 不含 <see cref="FlashStepSnapshot"/> 或任何步骤参数对象——那里有 ManualKeyHex。
/// </summary>
public sealed record FlashReportStep(
    int Index,
    string Kind,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    string Outcome,
    string? Error);

/// <summary>
/// 一次刷写的可导出报告。所有字段都由白名单来源拼装：
/// 固件取 <see cref="FlashRunContext.FirmwareFiles"/>，步骤取 <see cref="FlashRunResult.StepResults"/>，
/// 失败详情取 <see cref="FlashFailureInfo"/> 的结构化字段。不含密钥/seed。
/// </summary>
public sealed record FlashReport(
    Guid RunId,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    string Outcome,
    IReadOnlyList<FlashReportFile> Firmware,
    IReadOnlyList<FlashReportStep> Steps,
    string? FailureDetail,
    string AutoReset,
    string Teardown);

/// <summary>
/// <see cref="FlashReport"/> 的唯一构造入口。<b>安全红线：</b>这里只读白名单字段，
/// 绝不整体序列化 <see cref="FlashProfile"/> / <see cref="FlashStepSnapshot"/> / 步骤参数，
/// 也不从 <see cref="FlashRunContext.Steps"/> 取任何内容（其中的
/// <c>SecurityAccessSnapshot.ManualKeyHex</c> 就是密钥原文）。
/// </summary>
public static class FlashReportFactory
{
    public static FlashReport Create(FlashRunContext ctx, FlashRunResult result)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(result);

        var startedAt = result.StepResults.Count > 0
            ? result.StepResults.Min(s => s.StartedAt)
            : DateTimeOffset.UtcNow;
        var endedAt = result.StepResults.Count > 0
            ? result.StepResults.Max(s => s.EndedAt)
            : startedAt;

        var steps = result.StepResults
            .Select(s => new FlashReportStep(
                s.StepIndex,
                UdsDisplayText.StepKindText(s.Kind),
                s.StartedAt,
                s.EndedAt,
                OutcomeText(s.Outcome),
                FormatFailureOrDefault(s.Failure)))
            .ToList();

        var failure = result.StepResults
            .Select(s => s.Failure)
            .FirstOrDefault(f => f is not null);

        return new FlashReport(
            ctx.RunId,
            startedAt,
            endedAt,
            OutcomeText(result.Outcome),
            ctx.FirmwareFiles.Select(ToFile).ToList(),
            steps,
            FormatFailureOrDefault(failure),
            AutoResetText(result.AutoReset),
            TeardownText(result.Teardown));
    }

    private static FlashReportFile ToFile(FirmwareImageFile file)
        => new(file.Path,
            file.Segments.Sum(s => (long)s.Data.Length),
            ComputeSha256(file.Segments));

    /// <summary>SHA-256 over the segment payloads concatenated in parse order.</summary>
    private static string ComputeSha256(IReadOnlyList<FirmwareImageSegment> segments)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var segment in segments)
            hash.AppendData(segment.Data.AsSpan());
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>无失败、或结构化字段全空时返回 null，报告里不出现空字符串。</summary>
    private static string? FormatFailureOrDefault(FlashFailureInfo? failure)
    {
        if (failure is null) return null;
        var text = FormatFailure(failure);
        return text.Length == 0 ? null : text;
    }

    /// <summary>
    /// 只拼结构化字段。SecurityAccess 步骤即使没有 NRC 也<b>不</b>退回原始响应——seed
    /// 可能就在其中；自由文本异常消息也一律不写（可能带 seed/key）。
    /// </summary>
    private static string FormatFailure(FlashFailureInfo failure)
    {
        var parts = new List<string>(5);
        if (failure.Service is { } service) parts.Add($"服务 0x{service:X2}");
        if (failure.Address is { } address) parts.Add($"地址 0x{address:X8}");
        if (failure.BlockIndex is { } block) parts.Add($"块 {block}");
        if (failure.Nrc is { } nrc)
        {
            parts.Add($"NRC 0x{nrc:X2}");
        }
        else if (failure.Kind != FlashStepKind.SecurityAccess &&
                 failure.RawResponse is { Length: > 0 } raw)
        {
            // 非 SecurityAccess 的 raw 只是 ECU 回显/块序号，不是密钥材料。
            parts.Add("响应 " + string.Join(" ", raw.Select(b => $"0x{b:X2}")));
        }

        return string.Join("，", parts);
    }

    private static string OutcomeText(FlashRunOutcome outcome) => outcome switch
    {
        FlashRunOutcome.Success => "成功",
        FlashRunOutcome.Cancelled => "已取消",
        FlashRunOutcome.Timeout => "超时",
        _ => "失败",
    };

    private static string AutoResetText(FlashAutoResetResult autoReset)
        => !autoReset.Attempted
            ? "未触发"
            : autoReset.Succeeded
                ? "已执行成功"
                : string.IsNullOrWhiteSpace(autoReset.Error)
                    ? "已执行失败"
                    : $"已执行失败：{autoReset.Error}";

    private static string TeardownText(FlashTeardownResult teardown)
        => teardown.Succeeded
            ? "成功"
            : string.IsNullOrWhiteSpace(teardown.Error) ? "失败" : $"失败：{teardown.Error}";
}
