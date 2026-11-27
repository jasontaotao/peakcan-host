using System.Security.Cryptography;
using System.Text.Json.Serialization;
using PeakCan.Host.Core.Uds.FlashPipeline;

namespace PeakCan.Host.App.ViewModels.Uds.FlashPipeline;

/// <summary>报告中的编程会话 CAN ID（与诊断寻址独立）。功能寻址 ID 可空。</summary>
public sealed record FlashReportCanId(
    uint RequestId,
    uint ResponseId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] uint? FunctionalId);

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
    long DurationMs,
    string Outcome,
    string? Error);

/// <summary>
/// 启用步骤的参数快照，<b>逐字段白名单</b>：每个 Kind 只填它适用的字段，其余保持 null，
/// 序列化时省略。绝不携带 <c>ManualKeyHex</c>、seed、原始响应或异常自由文本。
/// </summary>
public sealed record FlashReportStepParameters
{
    public required int Index { get; init; }
    public required string Kind { get; init; }
    public required bool IsEnabled { get; init; }

    // SecurityAccess
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public byte? Level { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Mode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? SeedLength { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? DllPath { get; init; }

    // PreCheck / Erase / DependencyCheck
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ushort? RoutineId { get; init; }

    // Erase / Verify
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public uint? StartAddress { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public uint? EndAddress { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public uint? Size { get; init; }

    // Download / Verify / Erase
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? SegmentIndex { get; init; }

    // Verify
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ChecksumAlgorithm { get; init; }

    // EcuReset / CommunicationControl / DtcControl
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ResetType { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? CommunicationSubFunction { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public uint? DtcGroup { get; init; }
}

/// <summary>
/// 一次刷写的可导出报告。所有字段都由白名单来源拼装：
/// 固件取 <see cref="FlashRunContext.FirmwareFiles"/>，步骤结果取 <see cref="FlashRunResult.StepResults"/>，
/// 步骤参数取 <see cref="FlashRunContext.Steps"/> 的逐字段映射，失败详情取
/// <see cref="FlashFailureInfo"/> 的结构化字段。不含密钥/seed/自由文本。
/// </summary>
public sealed record FlashReport(
    Guid RunId,
    FlashReportCanId ProgrammingCanId,
    bool AutoResetOnFailure,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    string Outcome,
    IReadOnlyList<FlashReportFile> Firmware,
    IReadOnlyList<FlashReportStep> Steps,
    IReadOnlyList<FlashReportStepParameters> StepParameters,
    string? FailureDetail,
    string AutoReset,
    string Teardown);

/// <summary>
/// <see cref="FlashReport"/> 的唯一构造入口。<b>安全红线：</b>这里只读白名单字段，
/// 绝不整体序列化 <see cref="FlashProfile"/> / <see cref="FlashStepSnapshot"/> / 步骤参数，
/// 密钥相关值（<c>ManualKeyHex</c>、seed、原始响应、异常自由文本）一律不进入报告。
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
                DurationMs(s.StartedAt, s.EndedAt),
                OutcomeText(s.Outcome),
                FormatFailureOrDefault(s.Failure)))
            .ToList();

        var failure = result.StepResults
            .Select(s => s.Failure)
            .FirstOrDefault(f => f is not null);

        var parameters = ctx.Steps
            .Select((snapshot, index) => ToParameters(index, snapshot))
            .ToList();

        return new FlashReport(
            ctx.RunId,
            new FlashReportCanId(
                ctx.ProgrammingCanId.RequestId,
                ctx.ProgrammingCanId.ResponseId,
                ctx.ProgrammingCanId.FunctionalId),
            ctx.AutoResetOnFailure,
            startedAt,
            endedAt,
            OutcomeText(result.Outcome),
            ctx.FirmwareFiles.Select(ToFile).ToList(),
            steps,
            parameters,
            FormatFailureOrDefault(failure),
            AutoResetText(result.AutoReset),
            TeardownText(result.Teardown));
    }

    private static FlashReportFile ToFile(FirmwareImageFile file)
        => new(file.Path,
            file.Segments.Sum(s => (long)s.Data.Length),
            ComputeSha256(file.Segments));

    /// <summary>Per-step duration for the report; never negative if the clock steps back.</summary>
    private static long DurationMs(DateTimeOffset startedAt, DateTimeOffset endedAt)
        => Math.Max(0, (long)Math.Round((endedAt - startedAt).TotalMilliseconds));

    /// <summary>SHA-256 over the segment payloads concatenated in parse order.</summary>
    private static string ComputeSha256(IReadOnlyList<FirmwareImageSegment> segments)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var segment in segments)
            hash.AppendData(segment.Data.AsSpan());
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>
    /// 逐 Kind 映射执行参数。<see cref="FlashStepSnapshot.ManualKeyHex"/> 从不出现在任何分支里；
    /// 未配置/不适用字段保持 null（JSON 省略）。Index 与 <see cref="FlashReportStep.Index"/> 同为 1 基。
    /// </summary>
    private static FlashReportStepParameters ToParameters(int zeroBasedIndex, FlashStepSnapshot snapshot)
    {
        var p = new FlashReportStepParameters
        {
            Index = zeroBasedIndex + 1,
            Kind = UdsDisplayText.StepKindText(snapshot.Kind),
            IsEnabled = snapshot.IsEnabled,
        };

        switch (snapshot.Kind)
        {
            case FlashStepKind.SecurityAccess:
                var sa = snapshot.SecurityAccess;
                var dllPath = !string.IsNullOrWhiteSpace(sa?.DllPath) ? sa!.DllPath : snapshot.DllPath;
                return p with
                {
                    Level = sa?.Level ?? snapshot.SecurityLevel,
                    Mode = UdsDisplayText.SecurityMode(sa?.Mode ?? snapshot.SecurityMode),
                    SeedLength = sa?.SeedLength ?? snapshot.SeedLength,
                    DllPath = string.IsNullOrWhiteSpace(dllPath) ? null : dllPath,
                };

            case FlashStepKind.PreCheck:
                return p with { RoutineId = PreCheckRoutineId(snapshot) };

            case FlashStepKind.DependencyCheck:
                return p with { RoutineId = snapshot.DependencyCheck?.RoutineId };

            case FlashStepKind.Erase:
                var rc = snapshot.RoutineControl;
                return p with
                {
                    RoutineId = rc?.RoutineId ?? snapshot.RoutineId,
                    StartAddress = rc?.StartAddress,
                    Size = rc?.Size,
                    SegmentIndex = rc is { SegmentIndex: >= 0 } ? rc.SegmentIndex : null,
                };

            case FlashStepKind.Verify:
                var verify = snapshot.Verify;
                if (verify is null) return p;
                return p with
                {
                    StartAddress = verify.StartAddress,
                    EndAddress = verify.EndAddress,
                    SegmentIndex = verify.SegmentIndex >= 0 ? verify.SegmentIndex : null,
                    ChecksumAlgorithm = UdsDisplayText.Checksum((ChecksumAlgorithm)verify.Algorithm),
                };

            case FlashStepKind.DownloadTransfer:
                return p with
                {
                    SegmentIndex = snapshot.Download is { SegmentIndex: >= 0 } download
                        ? download.SegmentIndex
                        : null,
                };

            case FlashStepKind.EcuReset:
                return p with
                {
                    ResetType = UdsDisplayText.ResetType(snapshot.EcuReset?.ResetType ?? snapshot.ResetType),
                };

            case FlashStepKind.CommunicationControl:
                return p with
                {
                    CommunicationSubFunction = snapshot.CommunicationControl is { } cc
                        ? UdsDisplayText.CommSubFunction(cc.SubFunction)
                        : null,
                };

            case FlashStepKind.DtcControl:
                return p with { DtcGroup = snapshot.DtcControl?.DtcGroup };

            // SessionControl / FlashDriverDownload 没有可报告参数。
            default:
                return p;
        }
    }

    private static ushort? PreCheckRoutineId(FlashStepSnapshot snapshot)
        => snapshot.PreCheck is { RoutineId: not 0 } preCheck ? preCheck.RoutineId : null;

    /// <summary>
    /// 无失败、或结构化字段全空时返回 null，报告里不出现空字符串。
    /// 只拼结构化字段：SecurityAccess 即使没有 NRC 也不退回原始响应（seed 可能在其中），
    /// 自由文本异常消息一律不写（可能带 seed/key）。
    /// </summary>
    private static string? FormatFailureOrDefault(FlashFailureInfo? failure)
    {
        if (failure is null) return null;
        var text = FormatFailure(failure);
        return text.Length == 0 ? null : text;
    }

    private static string FormatFailure(FlashFailureInfo failure)
    {
        var parts = new List<string>(5);
        if (failure.Service is { } service) parts.Add($"服务 0x{service:X2}");
        if (failure.Address is { } address) parts.Add($"地址 0x{address:X8}");
        if (failure.BlockIndex is { } block) parts.Add($"块 {block}");
        if (failure.Nrc is { } nrc)
        {
            parts.Add(UdsDisplayText.NegativeResponseCodeText(nrc));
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

    // 只写布尔结果：错误原文可能夹带路径/内部上下文，报告一律剔除。
    private static string AutoResetText(FlashAutoResetResult autoReset)
        => !autoReset.Attempted ? "未尝试" : autoReset.Succeeded ? "成功" : "失败";

    private static string TeardownText(FlashTeardownResult teardown)
        => teardown.Succeeded ? "成功" : "失败";
}
