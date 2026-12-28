using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.IO;
using PeakCan.Host.Core.Uds.FlashPipeline;

namespace PeakCan.Host.App.ViewModels.Uds.FlashPipeline;

/// <summary>预检问题的严重级别。Blocker 阻断启动；Warning 只提示，不阻断。</summary>
public enum PreflightSeverity
{
    /// <summary>必须修复才能启动刷写。</summary>
    Blocker,

    /// <summary>可疑配置，但仍然可以启动。</summary>
    Warning,
}

/// <summary>预检问题关联的资源类型。</summary>
public enum PreflightResourceKind
{
    None,
    Firmware,
    FlashDriver,
}

/// <summary>
/// 一条预检问题。<see cref="StepIndex"/> 是问题所属步骤在“已启用步骤”列表中的 0 基索引；
/// 全局问题（无步骤、寻址 ID 为 0 等）用 -1，此时 <see cref="StepName"/> 为空。
/// </summary>
public sealed record PreflightIssue(
    PreflightSeverity Severity,
    int StepIndex,
    string StepName,
    string Message)
{
    /// <summary>问题关联的资源类型。没有资源定位目标时为 None。</summary>
    public PreflightResourceKind ResourceKind { get; init; }

    /// <summary>问题关联的源文件路径。</summary>
    public string? ResourcePath { get; init; }

    /// <summary>供界面显示的步骤名称。全局问题没有所属步骤，统一显示为「全局」。</summary>
    public string DisplayStepName
    {
        get
        {
            if (string.IsNullOrWhiteSpace(StepName)) return "全局";
            return Enum.TryParse<FlashStepKind>(StepName, out var kind)
                ? UdsDisplayText.StepKind(kind)
                : StepName;
        }
    }
}

/// <summary>
/// 预检结果。<see cref="FirmwareByStep"/> 按已启用步骤的 0 基索引保存一次性解析好的
/// 固件镜像；只要有阻断项就为空（解析在预检通过后才进行）。
/// <see cref="FirmwareFiles"/> 与 <see cref="Driver"/> 是同一轮预检产出的冻结输入，
/// 直接交给 <see cref="FlashRunContext"/>——运行期不再回读 profile 的数组。
/// </summary>
public sealed record PreflightResult(
    IReadOnlyList<PreflightIssue> Issues,
    IReadOnlyDictionary<int, FirmwareImage> FirmwareByStep,
    IReadOnlyList<FirmwareImageFile> FirmwareFiles,
    FlashDriverImage? Driver);

/// <summary>
/// 共享的寻址退化判定：编程 ResponseId 与诊断 ResponseId 相同时，副栈的 IsoTpLayer
/// 会和诊断层争抢共享路由器上的同一批响应帧，必须按模式区分处理。
/// </summary>
public static class FlashAddressingGuard
{
    /// <summary>编程寻址是否与诊断寻址相同。</summary>
    public static bool IsSameAsDiagnostic(uint programmingResponseId, uint diagnosticResponseId)
        => programmingResponseId == diagnosticResponseId;
}

/// <summary>
/// 副栈建立前的配置预检。把原先散落在 <see cref="FlashPanelViewModel.StartAsync"/> 里的
/// 内联判断（无步骤、Auto 模式、DLL 同寻址）集中到这里，并补齐固件/驱动/段索引等配置
/// 错误——任何一项都必须在接触 CAN 总线（建栈）之前拦下。
/// <para>
/// 固件解析只做一次，结果按已启用步骤索引交给后续的冻结上下文（Task 4），运行期不再
/// 重新读盘。存在阻断项时不解析固件，避免把时间浪费在必然失败的运行上。
/// </para>
/// </summary>
public static class FlashPreflightChecker
{
    /// <summary>
    /// 检查 <paramref name="profile"/> + <paramref name="enabled"/> 是否可启动刷写。
    /// </summary>
    /// <param name="profile">当前刷写配置（步骤、固件文件、driver、编程寻址）。</param>
    /// <param name="enabled">已启用的步骤，顺序即运行顺序；索引用于 <see cref="PreflightResult.FirmwareByStep"/>。</param>
    /// <param name="diagnosticResponseId">诊断栈当前的 ResponseId，用于同寻址判定。</param>
    /// <param name="fileExists">文件存在性判定（测试注入；生产传 <see cref="System.IO.File.Exists(string)"/>）。</param>
    public static PreflightResult Check(
        FlashProfile profile,
        IReadOnlyList<FlashStep> enabled,
        uint diagnosticResponseId,
        Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(enabled);
        ArgumentNullException.ThrowIfNull(fileExists);

        var blockers = new List<PreflightIssue>();
        var warnings = new List<PreflightIssue>();
        var firmwareByStep = new Dictionary<int, FirmwareImage>();

        // 把所有固件文件的 segment 摊平，索引与 FlashPanelViewModel.SegmentAtIndex 一致。
        var segments = profile.FirmwareFiles.SelectMany(f => f.Segments).ToList();

        // 报告/上下文用的冻结固件清单：profile 文件在前（保持 SegmentIndex 的扁平顺序），
        // 旧式 FirmwarePath 解析出的文件追加在后——它们不参与 SegmentIndex 寻址。
        var firmwareFiles = profile.FirmwareFiles
            .Select(f => new FirmwareImageFile(
                f.Path,
                f.Segments.Select(s => new FirmwareImageSegment(
                    s.StartAddress, ImmutableArray.Create(s.Data))).ToList()))
            .ToList();
        // Windows paths are case-insensitive: the same file spelled differently must not
        // appear twice in the report.
        var knownPaths = new HashSet<string>(firmwareFiles.Select(f => f.Path), StringComparer.OrdinalIgnoreCase);

        var driverImage = profile.FlashDriver is { } drv
            ? new FlashDriverImage(
                drv.Path,
                ImmutableArray.Create(drv.Data),
                drv.Segments.Select(s => new FirmwareImageSegment(
                    s.StartAddress, ImmutableArray.Create(s.Data))).ToList())
            {
                SourceFingerprint = drv.SourceFingerprint,
            }
            : null;

        void Blocker(int stepIndex, string stepName, string message) =>
            blockers.Add(new PreflightIssue(PreflightSeverity.Blocker, stepIndex, stepName, message));

        // ---- 1. 全局阻断项 ----
        if (enabled.Count == 0)
            Blocker(-1, string.Empty, "没有已启用的步骤。");

        if (profile.ProgrammingCanId.RequestId == 0)
            Blocker(-1, string.Empty, "编程 RequestId 不能为 0。");
        if (profile.ProgrammingCanId.ResponseId == 0)
            Blocker(-1, string.Empty, "编程 ResponseId 不能为 0。");

        // ---- 2. SecurityAccess（必须存在且配置完整） ----
        var securitySteps = enabled
            .Select((step, index) => (step, index))
            .Where(x => x.step.Kind == FlashStepKind.SecurityAccess)
            .ToList();

        if (securitySteps.Count == 0)
        {
            Blocker(-1, string.Empty, "缺少 SecurityAccess 步骤。");
        }
        else
        {
            foreach (var (step, index) in securitySteps)
            {
                CheckSecurityAccess(step, index, profile, diagnosticResponseId, fileExists, Blocker, warnings);
            }
        }

        // ---- 3. DownloadTransfer：段索引 / 固件文件 ----
        for (int i = 0; i < enabled.Count; i++)
        {
            var step = enabled[i];
            if (step.Kind != FlashStepKind.DownloadTransfer) continue;

            if (step.Download is { SegmentIndex: >= 0 } download)
            {
                if (download.SegmentIndex >= segments.Count)
                {
                    Blocker(i, step.Kind.ToString(),
                        $"DownloadTransfer 引用的 SegmentIndex {download.SegmentIndex} 越界（共 {segments.Count} 个段）。");
                }
            }
            else if (!string.IsNullOrWhiteSpace(step.FirmwarePath) && !fileExists(step.FirmwarePath))
            {
                Blocker(i, step.Kind.ToString(), $"固件文件不存在：{step.FirmwarePath}");
            }
            // 既没有 SegmentIndex 也没有 FirmwarePath 的步骤留到第 5 节统一阻断：
            // spec 2.1 要求每个 DownloadTransfer 都必须能解析到固件，不能等到运行期。
        }

        // ---- 4. Erase / Verify：段索引越界 ----
        // Verify 未配置时执行器会静默跳过（ExecuteVerifyAsync 的 isConfigured 分支），
        // 这里有意改为阻断：配置了 Verify 却引用不存在的段属于操作员配置错误，
        // 不应以“静默跳过”收场（可信闭环要消灭的就是这种降级）。
        for (int i = 0; i < enabled.Count; i++)
        {
            var step = enabled[i];
            int segmentIndex = step.Kind switch
            {
                FlashStepKind.Erase => step.RoutineControl?.SegmentIndex ?? -1,
                FlashStepKind.Verify => step.Verify?.SegmentIndex ?? -1,
                _ => -1,
            };
            if (segmentIndex >= segments.Count)
            {
                Blocker(i, step.Kind.ToString(),
                    $"{step.Kind} 引用的 SegmentIndex {segmentIndex} 越界（共 {segments.Count} 个段）。");
            }
        }

        // ---- 5. 固件一次性解析（仅无阻断项时） ----
        if (blockers.Count == 0)
        {
            // 同一 FirmwarePath 被多个 DownloadTransfer 引用时只读盘/解析一次。
            var firmwareByPath = new Dictionary<string, (FirmwareImage Image, FirmwareImageFile File)>(StringComparer.Ordinal);
            for (int i = 0; i < enabled.Count; i++)
            {
                var step = enabled[i];
                if (step.Kind != FlashStepKind.DownloadTransfer) continue;

                try
                {
                    var (image, legacyFile) = ResolveFirmware(step, segments, firmwareByPath);
                    if (image is null)
                    {
                        // spec 2.1：每个 DownloadTransfer 都必须能解析到固件。既没选段也没填
                        // 旧式路径属于操作员配置错误，必须在建栈前拦下，而不是让执行器兜底。
                        Blocker(i, step.Kind.ToString(),
                            "DownloadTransfer 未选择固件段（SegmentIndex）或固件文件路径。");
                        continue;
                    }
                    if (legacyFile is not null && knownPaths.Add(legacyFile.Path))
                        firmwareFiles.Add(legacyFile);
                    firmwareByStep[i] = image;
                }
                catch (Exception ex) when (ex is IOException
                                               or FormatException
                                               or ArgumentException
                                               or InvalidOperationException
                                               or UnauthorizedAccessException)
                {
                    Blocker(i, step.Kind.ToString(), $"固件解析失败：{ex.Message}");
                }
            }

            if (blockers.Count > 0)
                firmwareByStep.Clear();  // 有解析阻断时不给下游半份固件
        }

        // ---- 6. 警告项（不阻断） ----
        if (profile.FlashDriver is null)
        {
            for (int i = 0; i < enabled.Count; i++)
            {
                if (enabled[i].Kind != FlashStepKind.FlashDriverDownload) continue;
                warnings.Add(new PreflightIssue(
                    PreflightSeverity.Warning, i, enabled[i].Kind.ToString(),
                    "已启用 FlashDriverDownload 步骤，但未配置 FlashDriver；运行时将跳过该步骤。"));
            }
        }

        var issues = new List<PreflightIssue>(blockers.Count + warnings.Count);
        issues.AddRange(blockers);
        issues.AddRange(warnings);
        // Contract symmetry with FirmwareByStep: a blocked result must not hand downstream
        // consumers usable-looking firmware/driver inputs.
        var blocked = blockers.Count > 0;
        return new PreflightResult(
            issues,
            new ReadOnlyDictionary<int, FirmwareImage>(firmwareByStep),
            blocked ? Array.Empty<FirmwareImageFile>() : firmwareFiles.AsReadOnly(),
            blocked ? null : driverImage);
    }

    private static void CheckSecurityAccess(
        FlashStep step,
        int index,
        FlashProfile profile,
        uint diagnosticResponseId,
        Func<string, bool> fileExists,
        Action<int, string, string> blocker,
        List<PreflightIssue> warnings)
    {
        var mode = step.SecurityAccess?.Mode ?? step.SecurityMode;
        var name = step.Kind.ToString();

        switch (mode)
        {
            case SecurityAccessMode.Auto:
                blocker(index, name, "第 1 阶段不支持自动 SecurityAccess 模式。");
                return;

            case SecurityAccessMode.Dll:
                var dllPath = step.SecurityAccess?.DllPath ?? step.DllPath;
                if (string.IsNullOrWhiteSpace(dllPath))
                {
                    blocker(index, name, "SecurityAccess DLL 模式未配置 DLL 文件路径。");
                }
                else if (!fileExists(dllPath))
                {
                    blocker(index, name, $"SecurityAccess DLL 文件不存在：{dllPath}");
                }
                break;

            case SecurityAccessMode.Manual:
                var key = step.SecurityAccess?.ManualKeyHex ?? step.ManualKeyHex;
                if (!ManualKeyHex.TryDecode(key, out _, out _))
                {
                    blocker(index, name,
                        "手动 SecurityAccess 密钥无效（需偶数个十六进制字符，可为空格的字节对）。");
                }
                break;
        }

        // 同寻址退化：DLL 模式是真实冲突，必须阻断；手动模式是可用但有风险的降级，仅提示。
        if (FlashAddressingGuard.IsSameAsDiagnostic(
                profile.ProgrammingCanId.ResponseId, diagnosticResponseId))
        {
            if (mode == SecurityAccessMode.Dll)
            {
                blocker(index, name,
                    $"编程寻址与诊断寻址相同（0x{diagnosticResponseId:X3}）— 同寻址刷写仅支持手动模式。" +
                    "请将 ProgrammingCanId 改为不同于诊断寻址的编程寻址。");
            }
            else if (mode == SecurityAccessMode.Manual)
            {
                warnings.Add(new PreflightIssue(
                    PreflightSeverity.Warning, index, name,
                    $"手动模式下编程寻址与诊断寻址相同（ResponseId 0x{diagnosticResponseId:X3}）— 不阻断，但请确认这是预期配置。"));
            }
        }
    }

    private static (FirmwareImage? Image, FirmwareImageFile? File) ResolveFirmware(
        FlashStep step,
        List<Segment> segments,
        Dictionary<string, (FirmwareImage Image, FirmwareImageFile File)> firmwareByPath)
    {
        // Phase 2 主路径：FirmwareFiles + SegmentIndex（与 LoadAllFirmwareAsync 一致）。
        if (step.Download is { SegmentIndex: >= 0 } download)
        {
            var segment = segments[download.SegmentIndex];
            return (FirmwareFileParser.Parse(segment.Data), null);
        }

        // Phase 1.1 兼容路径：按 FirmwarePath 读盘并摊平所有段。
        // 同一路径被多个步骤引用时复用首次解析结果，避免重复读盘。
        if (string.IsNullOrWhiteSpace(step.FirmwarePath))
            return (null, null);
        if (firmwareByPath.TryGetValue(step.FirmwarePath, out var cached))
            return cached;

        var file = FirmwareFileParser.ParseFile(step.FirmwarePath);
        var allBytes = file.Segments.SelectMany(s => s.Data).ToArray();
        var parsed = FirmwareFileParser.Parse(allBytes);
        var imageFile = new FirmwareImageFile(
            step.FirmwarePath,
            file.Segments.Select(s => new FirmwareImageSegment(
                s.StartAddress, ImmutableArray.Create(s.Data))).ToList());
        var result = (parsed, imageFile);
        firmwareByPath[step.FirmwarePath] = result;
        return result;
    }
}
