using System.Linq;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace PeakCan.Host.Core.Uds.FlashPipeline;

/// <summary>
/// Walks the enabled flashing-pipeline steps and dispatches each onto a <see cref="UdsClient"/>
/// method in order. Pure execution logic — no UI, no DI; the App-layer FlashPanelViewModel
/// supplies the <see cref="UdsClient"/>, the step snapshots, the firmware image, the progress
/// bridge and the cancellation token. Keeps Core free of any UI dependency.
/// <para>
/// The dispatch surfaces the ECU-reported block length from <see cref="UdsClient.RequestDownloadAsync"/>
/// as the TransferData chunk size (TransferFlow.cs: the response carries maxNumberOfBlockLength).
/// The block sequence counter rolls over modulo 255 → 1 per ISO 14229-1 §10.6.3.4 (255 wraps
/// to 1, NOT 0).
/// </para>
/// <para>
/// On an unhandled step exception with <see cref="FlashStepSnapshot.AutoResetOnFailure"/> set,
/// the executor tries <see cref="UdsClient.EcuResetAsync"/>(0x01) as a safety net so the ECU
/// is not left half-flashed, then RE-THROWS the original exception — auto-reset is a net,
/// not an error handler, so the UI can still surface the root cause.
/// </para>
/// </summary>
public static partial class PipelineExecutor
{
    /// <summary>
    /// Static logger for the executor. Defaults to <see cref="NullLogger.Instance"/> (silent);
    /// tests/integration can swap in a real logger via <see cref="SetLogger"/> if executor-side
    /// diagnostics are needed. Follows the <c>AscParser</c> static-logger pattern.
    /// </summary>
    private static ILogger _logger = NullLogger.Instance;

    /// <summary>Replace the executor logger (e.g. wire a diagnostic logger in composition).</summary>
    public static void SetLogger(ILogger logger) => _logger = logger ?? NullLogger.Instance;

    [LoggerMessage(Level = LogLevel.Debug,
                   Message = "FlashDriverDownload step skipped — no flash driver loaded in profile.")]
    private static partial void LogFlashDriverDownloadSkipped(ILogger logger);

    /// <summary>ISO 14229 Programming sessionType byte.</summary>
    public const byte ProgrammingSessionType = 0x03;

    /// <summary>RoutineControl sub-function: StartRoutine.</summary>
    public const byte StartRoutine = 0x01;

    /// <summary>
    /// Per-step firmware resolver: given a step and its index in the enabled-steps list,
    /// returns the firmware image for that step, or null if none. The index is the stable
    /// identity (NOT the step snapshot — snapshots are record values, so two DownloadTransfer
    /// steps with identical parameters would collide as dictionary keys and silently share
    /// firmware). The executor calls this once per DownloadTransfer step.
    /// </summary>
    /// <param name="step">The current step snapshot.</param>
    /// <param name="index">The step's 0-based index in the enabled-steps list.</param>
    /// <returns>The firmware image for this step, or null if none.</returns>
    public delegate FirmwareImage? FirmwareResolver(FlashStepSnapshot step, int index);

    /// <summary>
    /// Phase 2: Resolves the start address for a Download step's referenced segment.
    /// Given the segment index (from DownloadParams.SegmentIndex), returns the segment's
    /// start address. The executor uses this instead of the flat MemoryAddress field.
    /// </summary>
    /// <param name="segmentIndex">Index into the flattened segment list.</param>
    /// <returns>The segment's start address, or null if not resolvable.</returns>
    public delegate uint? SegmentAddressResolver(int segmentIndex);

    /// <summary>
    /// Execute the enabled step sequence against <paramref name="client"/>, resolving firmware
    /// per-step via <paramref name="firmwareResolver"/>. This is the Phase 1.1 entry point
    /// that supports multiple DownloadTransfer steps each flashing a different firmware image
    /// (flash_driver→RAM then main app, dual-file, N-file).
    /// </summary>
    /// <param name="client">The UdsClient (typically a per-flash secondary client). Must not be null.</param>
    /// <param name="enabledSteps">Ordered, enabled step snapshots (the caller filters disabled steps out first). Must not be null.</param>
    /// <param name="firmwareResolver">
    /// Per-step firmware resolver. Called once per DownloadTransfer step; must return the
    /// firmware image for that step's index, or null if none.
    /// </param>
    /// <param name="profileFlashDriver">
    /// The profile-level flash driver (if any). The executor uses this for
    /// FlashDriverDownload steps — the static executor has no access to the profile, so
    /// the caller must pass the driver in. Null when no driver is loaded.
    /// </param>
    /// <param name="profileAutoResetOnFailure">
    /// Profile-level master switch for the auto-reset safety net (Phase 2 §3.3). The
    /// executor ANDs this with the per-step <see cref="FlashStepSnapshot.AutoResetOnFailure"/>
    /// flag — both must be true for the net to fire. Lets the operator disable the net
    /// globally without editing each step. Default true preserves Phase 1 behavior.
    /// </param>
    /// <param name="progress">Optional progress reporter bridged to the UI by the caller.</param>
    /// <param name="ct">Cancellation token — propagated to every UDS call.</param>
    public static async Task ExecuteAsync(
        UdsClient client,
        IReadOnlyList<FlashStepSnapshot> enabledSteps,
        FirmwareResolver firmwareResolver,
        SegmentAddressResolver? segmentAddressResolver,
        FlashDriver? profileFlashDriver = null,
        bool profileAutoResetOnFailure = true,
        IProgress<FlashProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(enabledSteps);
        ArgumentNullException.ThrowIfNull(firmwareResolver);

        // Task 6: delegate the walk to the structured entry point, then rebuild the legacy
        // exception contract from the summary. Callers that catch the original exception
        // types (NotImplementedException, ArgumentException, InvalidOperationException,
        // UdsException, …) keep seeing exactly what the pre-Task-6 executor threw.
        var summary = await ExecuteDetailedAsync(
            client, enabledSteps, firmwareResolver, segmentAddressResolver,
            profileFlashDriver, profileAutoResetOnFailure, progress, ct).ConfigureAwait(false);

        switch (summary.Outcome)
        {
            case FlashRunOutcome.Success:
                return;

            case FlashRunOutcome.Cancelled:
                throw new OperationCanceledException(ct);

            default:
                var failure = summary.Exception;
                // The structured failure wraps the original exception. Legacy behavior threw
                // the original itself, so unwrap it — EXCEPT for the two 0x36 TransferData
                // wrappers, whose legacy contract was a UdsException carrying the address/
                // block context with the sequence exception as its InnerException.
                Exception toThrow = failure is FlashStepException stepFailure
                    ? (stepFailure.InnerException is UdsTransferDataSequenceException
                        ? stepFailure
                        : stepFailure.InnerException ?? stepFailure)
                    : failure ?? new UdsException("Flash execution failed without an exception.");
                ExceptionDispatchInfo.Capture(toThrow).Throw();
                throw new InvalidOperationException("unreachable");  // ExceptionDispatchInfo.Throw never returns
        }
    }

    /// <summary>
    /// Task 6: structured counterpart of <see cref="ExecuteAsync(UdsClient, IReadOnlyList{FlashStepSnapshot}, FirmwareResolver, SegmentAddressResolver?, FlashDriver?, bool, IProgress{FlashProgress}?, CancellationToken)"/>.
    /// Same parameters, same dispatch — but it NEVER throws a step exception: success,
    /// cancellation and failure all come back as a <see cref="FlashExecutionSummary"/> so the
    /// UI and the flash report read typed fields instead of parsing message strings.
    /// <para>
    /// On failure <see cref="FlashExecutionSummary.Steps"/> contains the failed step and
    /// <see cref="FlashExecutionSummary.Exception"/> is a <see cref="FlashStepException"/>
    /// wrapping the original exception. Cancellation records a <c>Cancelled</c> step (when the
    /// step had started) without firing the auto-reset net. The auto-reset result is recorded
    /// whether the safety-net reset succeeded or failed — a failed reset never masks the cause.
    /// </para>
    /// </summary>
    public static async Task<FlashExecutionSummary> ExecuteDetailedAsync(
        UdsClient client,
        IReadOnlyList<FlashStepSnapshot> enabledSteps,
        FirmwareResolver firmwareResolver,
        SegmentAddressResolver? segmentAddressResolver,
        FlashDriver? profileFlashDriver = null,
        bool profileAutoResetOnFailure = true,
        IProgress<FlashProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(enabledSteps);
        ArgumentNullException.ThrowIfNull(firmwareResolver);

        var total = enabledSteps.Count;
        var results = new List<FlashStepResult>(total);
        var autoReset = new FlashAutoResetResult(false, false, null);
        var outcome = FlashRunOutcome.Success;
        Exception? failure = null;

        // Phase 2 §6.2: Start a background keep-alive loop so long downloads don't
        // hit the ECU's S3 timeout (typically 5s). Sends 0x3E 80 every 1.5s.
        using var keepAliveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var keepAliveTask = KeepAliveLoopAsync(client, keepAliveCts.Token);

        try
        {
            try
            {
                for (int i = 0; i < total; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var step = enabledSteps[i];
                    var started = DateTimeOffset.UtcNow;

                    try
                    {
                        Report(progress, i, total, step.Kind, FlashStatus.Running, message: null);
                        await ExecuteStepAsync(client, step, firmwareResolver, segmentAddressResolver, profileFlashDriver, progress, i, total, ct).ConfigureAwait(false);

                        results.Add(new FlashStepResult(
                            i + 1, step.Kind, started, DateTimeOffset.UtcNow, FlashRunOutcome.Success,
                            ServiceFor(step.Kind), AddressFor(step), BlockIndex: null, Failure: null));
                    }
                    catch (OperationCanceledException)
                    {
                        // Cancellation is operator-intent, NOT a failure — never triggers the auto-reset net.
                        progress?.Report(MakeProgress(i, total, step.Kind, FlashStatus.Cancelled, message: "Cancelled"));
                        results.Add(new FlashStepResult(
                            i + 1, step.Kind, started, DateTimeOffset.UtcNow, FlashRunOutcome.Cancelled,
                            ServiceFor(step.Kind), AddressFor(step), BlockIndex: null, Failure: null));
                        outcome = FlashRunOutcome.Cancelled;
                        break;  // 不重抛 —— 本方法不抛步骤异常
                    }
                    catch (Exception ex)
                    {
                        // Sample the failure time HERE: a slow auto-reset below must not be
                        // counted as part of the failed step's duration.
                        var failedAt = DateTimeOffset.UtcNow;
                        // spec 2.3: take the service from the structured negative response when
                        // present; the kind→service map is only the fallback for transport errors.
                        var negative = ex as UdsNegativeResponseException;
                        var service = negative?.ServiceId ?? ServiceFor(step.Kind);
                        var stepFailure = ex as FlashStepException
                            ?? new FlashStepException(
                                i + 1, step.Kind, ex.Message, ex,
                                service: service,
                                address: AddressFor(step),
                                nrc: negative?.ResponseCode is { } code ? (byte)code : null);

                        // Outcome 分类只看异常类型，不解消息字符串。
                        var stepOutcome = IsTimeout(ex) ? FlashRunOutcome.Timeout : FlashRunOutcome.Failed;

                        // Safety net: auto-reset to leave the ECU in a sane state on failure.
                        // Phase 2 §3.3: gated by BOTH the per-step flag AND the profile master switch.
                        // Record success AND failure — a reset that itself fails must not be swallowed,
                        // but it still must not mask the original cause.
                        if (step.AutoResetOnFailure && profileAutoResetOnFailure)
                        {
                            try
                            {
                                await client.EcuResetAsync(0x01, ct).ConfigureAwait(false);
                                autoReset = new FlashAutoResetResult(true, true, null);
                            }
                            catch (Exception resetEx)
                            {
                                autoReset = new FlashAutoResetResult(true, false, resetEx.Message);
                            }
                        }

                        progress?.Report(MakeProgress(i, total, step.Kind, FlashStatus.Failed, message: ex.Message));
                        results.Add(new FlashStepResult(
                            i + 1, step.Kind, started, failedAt, stepOutcome,
                            stepFailure.Service, stepFailure.Address, stepFailure.BlockIndex,
                            new FlashFailureInfo(
                                stepFailure.StepIndex, stepFailure.Kind, stepFailure.Service,
                                stepFailure.Address, stepFailure.BlockIndex, stepFailure.Nrc,
                                stepFailure.RawResponse, stepFailure.Message)));
                        outcome = stepOutcome;
                        failure = stepFailure;
                        break;  // 不重抛 —— 本方法不抛步骤异常
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelled before a step body ran (top-of-loop check). No step result to record.
                outcome = FlashRunOutcome.Cancelled;
            }

            if (outcome == FlashRunOutcome.Success && total > 0)
            {
                progress?.Report(MakeProgress(total - 1, total, enabledSteps[total - 1].Kind, FlashStatus.Success, message: "Done"));
            }
        }
        finally
        {
            keepAliveCts.Cancel();
            try { await keepAliveTask.ConfigureAwait(false); }  // ensure the loop exits cleanly
            catch (OperationCanceledException) { /* expected — we just cancelled it */ }
        }

        return new FlashExecutionSummary(results, autoReset, outcome, failure);
    }

    /// <summary>ISO 14229 service byte a step drives, for the structured report. Null = unknown kind.</summary>
    private static byte? ServiceFor(FlashStepKind kind) => kind switch
    {
        FlashStepKind.SessionControl => 0x10,
        FlashStepKind.EcuReset => 0x11,
        FlashStepKind.DtcControl => 0x14,
        FlashStepKind.SecurityAccess => 0x27,
        FlashStepKind.CommunicationControl => 0x28,
        FlashStepKind.PreCheck => 0x31,
        FlashStepKind.Erase => 0x31,
        FlashStepKind.DependencyCheck => 0x31,
        FlashStepKind.Verify => 0x31,
        FlashStepKind.DownloadTransfer => 0x36,
        FlashStepKind.FlashDriverDownload => 0x36,
        _ => null,
    };

    /// <summary>Best-effort target address for a step, for the structured report. Null = not applicable.</summary>
    private static uint? AddressFor(FlashStepSnapshot step)
    {
        var address = step.Kind switch
        {
            FlashStepKind.Erase => step.RoutineControl?.StartAddress ?? step.MemoryAddress,
            FlashStepKind.Verify => step.Verify?.StartAddress ?? step.MemoryAddress,
            FlashStepKind.DownloadTransfer or FlashStepKind.FlashDriverDownload => step.MemoryAddress,
            _ => 0u,
        };
        return address == 0 ? null : address;
    }

    /// <summary>Timeout classification is type-only; message text is never inspected.</summary>
    private static bool IsTimeout(Exception ex) => ex is UdsTimeoutException || ex.InnerException is UdsTimeoutException;

    /// <summary>
    /// Phase 2 §6.2: Background keep-alive loop. Sends TesterPresent with suppress-pos-response
    /// (0x3E 80) every 1.5s to prevent the ECU's S3 timer from timing out during long downloads.
    /// Falls back to 0x3E 00 if the ECU doesn't support suppression.
    /// </summary>
    private static async Task KeepAliveLoopAsync(UdsClient client, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // L-4: 1.5s interval. ISO 14229 S3 timeout is typically 5s; 1.5s gives
                // ample margin. Could be made configurable via FlashProfile if OEMs need different values.
                await Task.Delay(TimeSpan.FromMilliseconds(1500), ct).ConfigureAwait(false);
                // 0x3E 80 preferred (suppress response); fall back to 0x3E 00 on NRC.
                // 事务持有期间返回 false：本 tick 跳过，不排队（也不触发回退）。
                try
                {
                    if (!await client.TrySendTesterPresentAsync(ct, suppressPosResponse: true).ConfigureAwait(false))
                        continue;
                }
                catch (UdsException)
                {
                    // Suppress not supported (NRC) — retry with non-suppress variant. The
                    // fallback can itself fail (e.g. bus-off); that failure must NOT abort
                    // the flash, so we catch UdsException here rather than letting it fall
                    // through to the outer blanket catch (M6: narrow the fallback handler).
                    try
                    {
                        await client.TrySendTesterPresentAsync(ct, suppressPosResponse: false).ConfigureAwait(false);
                    }
                    catch (UdsException)
                    {
                        // Neither variant worked this tick — silently continue to the next.
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;  // propagate cancellation
            }
            catch
            {
                // Keep-alive failure must NOT abort the flash — silently continue.
            }
        }
    }

    /// <summary>
    /// Phase 1 backward-compat overload: single firmware image for the whole run. All
    /// DownloadTransfer steps flash the same image. Delegates to the per-step resolver
    /// overload with a resolver that returns the same image regardless of step/index.
    /// </summary>
    /// <param name="client">The UdsClient (typically a per-flash secondary client). Must not be null.</param>
    /// <param name="enabledSteps">Ordered, enabled step snapshots (the caller filters disabled steps out first). Must not be null.</param>
    /// <param name="firmware">
    /// The single firmware image. Required when an enabled DownloadTransfer step is present; null otherwise.
    /// </param>
    /// <param name="progress">Optional progress reporter bridged to the UI by the caller.</param>
    /// <param name="ct">Cancellation token — propagated to every UDS call.</param>
    /// <param name="profileFlashDriver">
    /// The profile-level flash driver (if any). See the per-step resolver overload for details.
    /// </param>
    /// <param name="profileAutoResetOnFailure">
    /// Profile-level master switch for the auto-reset safety net. See the per-step resolver
    /// overload for details.
    /// </param>
    public static async Task ExecuteAsync(
        UdsClient client,
        IReadOnlyList<FlashStepSnapshot> enabledSteps,
        FirmwareImage? firmware,
        IProgress<FlashProgress>? progress,
        CancellationToken ct,
        FlashDriver? profileFlashDriver = null,
        bool profileAutoResetOnFailure = true)
    {
        // Delegate to the per-step resolver overload — constant resolver returns the same image.
        await ExecuteAsync(client, enabledSteps, (_, __) => firmware, null, profileFlashDriver, profileAutoResetOnFailure, progress, ct).ConfigureAwait(false);
    }

    private static async Task ExecuteStepAsync(
        UdsClient client,
        FlashStepSnapshot step,
        FirmwareResolver firmwareResolver,
        SegmentAddressResolver? segmentAddressResolver,
        FlashDriver? profileFlashDriver,
        IProgress<FlashProgress>? progress,
        int stepIndex,
        int total,
        CancellationToken ct)
    {
        switch (step.Kind)
        {
            case FlashStepKind.PreCheck:
                var preCheck = step.PreCheck ?? throw new InvalidOperationException("PreCheck params missing");
                // 调 RoutineControl(StartRoutine, routineId, null) — 返回非空即成功
                // M-3: routine result bytes are not inspected here. The ECU's positive
                // response (no NRC) is treated as "preconditions met". Some OEMs encode a
                // status byte in the result (0=pass, non-0=fail) - if so, this path would
                // miss a logical failure. OEM-specific result parsing is deferred.
                await client.RoutineControlAsync(StartRoutine, preCheck.RoutineId, data: null, ct).ConfigureAwait(false);
                break;

            case FlashStepKind.SessionControl:
                await client.DiagnosticSessionControlAsync(ProgrammingSessionType, ct).ConfigureAwait(false);
                break;

            case FlashStepKind.SecurityAccess:
                await ExecuteSecurityAccessAsync(client, step, ct).ConfigureAwait(false);
                break;

            case FlashStepKind.Erase:
                // Phase 2: Read flat RoutineId (source of truth; grouped params mirror via ToSnapshot).
                // Issue 1: 如果 operator 指定了 StartAddress/Size, 将它们作为 routine data 传入
                // (格式: [startAddress(4B big-endian), size(4B big-endian)]), 让 ECU 擦除指定地址范围.
                // 未指定时 (都为 0) 传 null, 回退到 ECU 预配置的擦除范围.
                var eraseData = BuildEraseRoutineData(step.RoutineControl?.StartAddress, step.RoutineControl?.Size);
                await client.RoutineControlAsync(StartRoutine, step.RoutineId, eraseData, ct).ConfigureAwait(false);
                break;

            case FlashStepKind.DownloadTransfer:
                await ExecuteDownloadTransferAsync(client, step, firmwareResolver, segmentAddressResolver, progress, stepIndex, total, ct).ConfigureAwait(false);
                break;

            case FlashStepKind.Verify:
                await ExecuteVerifyAsync(client, step, firmwareResolver, segmentAddressResolver, ct).ConfigureAwait(false);
                break;

            case FlashStepKind.EcuReset:
                await client.EcuResetAsync((byte)step.ResetType, ct).ConfigureAwait(false);
                break;

            case FlashStepKind.CommunicationControl:
                // Phase 2: 0x28 uses functional addressing (broadcast). The sub-function
                // comes from the grouped CommunicationControl params.
                var ccSubFunc = step.CommunicationControl?.SubFunction ?? CommunicationSubFunction.DisableRxAndTx;
                await client.CommunicationControlAsync(ccSubFunc, ct).ConfigureAwait(false);
                break;

            case FlashStepKind.DtcControl:
                // Phase 2: 刷写后清除 DTC 只走 service 0x14（ClearDiagnosticInformation）。
                // 分组参数缺失时回退到 0x00FFFFFF（清除全部 DTC）。
                var dtcGroup = step.DtcControl?.DtcGroup ?? 0x00FFFFFF;
                await client.ClearDiagnosticInformationAsync(dtcGroup, ct).ConfigureAwait(false);
                break;

            case FlashStepKind.FlashDriverDownload:
                // ISO 14229: 下载 flash driver 到 RAM, ECU 自动识别执行
                // 没有 driver 时跳过 (no-op), 避免默认模板在无 driver 时失败
                if (profileFlashDriver is null)
                {
                    // M5: emit a debug log so a silent skip is diagnosable in the log stream.
                    LogFlashDriverDownloadSkipped(_logger);
                    break;
                }
                await ExecuteFlashDriverDownloadAsync(client, profileFlashDriver, progress, stepIndex, total, ct).ConfigureAwait(false);
                break;

            case FlashStepKind.DependencyCheck:
                // ISO 14229 编程依赖性检查：刷写完成后执行 0x31 RoutineControl，
                // 检查编程完整性 (CRC32) 和软硬件兼容性。
                var depCheck = step.DependencyCheck ?? throw new InvalidOperationException("DependencyCheck params missing");
                // M-3: routine result bytes are not inspected. Same caveat as PreCheck -
                // OEMs may encode pass/fail status in the result. Deferred.
                await client.RoutineControlAsync(StartRoutine, depCheck.RoutineId, data: null, ct).ConfigureAwait(false);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(step), step.Kind, "Unknown FlashStepKind in pipeline");
        }
    }

    private static async Task ExecuteSecurityAccessAsync(UdsClient client, FlashStepSnapshot step, CancellationToken ct)
    {
        // Phase 2: Read from grouped snapshot (source of truth — UI binds grouped params,
        // ToSnapshot maps grouped → snapshot). Fall back to flat fields for backward compat.
        var level = step.SecurityAccess?.Level ?? step.SecurityLevel;
        var mode = step.SecurityAccess?.Mode ?? step.SecurityMode;
        var manualKey = step.SecurityAccess?.ManualKeyHex ?? step.ManualKeyHex;
        var dllPath = step.SecurityAccess?.DllPath ?? step.DllPath;

        switch (mode)
        {
            case SecurityAccessMode.Manual:
                // Task 9: Manual key 也必须走真正的 ISO 14229 握手（RequestSeed → SendKey，
                // 同一事务）。只发 SendKey 会被真实 ECU 以 NRC 0x24 拒绝。
                var key = DecodeManualKeyHex(manualKey);
                await client.UnlockWithManualKeyAsync(level, key, ct).ConfigureAwait(false);
                break;

            case SecurityAccessMode.Dll:
                // The secondary UdsClient (constructed at flash time) is injected with the
                // OEM DllKeyDerivationAlgorithm, so the 2-arg overload runs the
                // RequestSeed→ComputeKey(DLL)→SendKey handshake via the injected algorithm.
                await client.SecurityAccessAsync(level, ct).ConfigureAwait(false);
                break;

            case SecurityAccessMode.Auto:
                // Phase 1 placeholder. Auto would reuse a DI-registered OEM key algorithm —
                // implies a deploy-time DI registration doc story deferred to Phase 3.
                throw new NotImplementedException(
                    "SecurityAccess Auto mode is not implemented in Phase 1. Select Manual or Dll, " +
                    "or wait for Phase 3's deploy-time DLL registration.");

            default:
                throw new ArgumentOutOfRangeException(nameof(step), mode, "Unknown SecurityAccessMode");
        }
    }

    /// <summary>
    /// Hex-decode the operator-typed Manual key string. Rejects non-hex characters and odd
    /// digit counts BEFORE any wire call — a garbage SendKey would hit the ECU and NRC 0x35
    /// (invalidKey) with no hint the input was bad locally.
    /// </summary>
    private static byte[] DecodeManualKeyHex(string hex)
    {
        // Shared with the App-side preflight (ManualKeyHex.TryDecode) so the two can never
        // disagree about which keys are legal. Preserve the ArgumentException contract the
        // executor callers/tests already rely on.
        if (!ManualKeyHex.TryDecode(hex, out var bytes, out var error))
        {
            throw new ArgumentException(error, nameof(hex));
        }
        return bytes;
    }

    private static async Task ExecuteDownloadTransferAsync(
        UdsClient client,
        FlashStepSnapshot step,
        FirmwareResolver firmwareResolver,
        SegmentAddressResolver? segmentAddressResolver,
        IProgress<FlashProgress>? progress,
        int stepIndex,
        int total,
        CancellationToken ct)
    {
        var firmware = firmwareResolver(step, stepIndex);
        if (firmware is null)
        {
            throw new InvalidOperationException(
                "DownloadTransfer step is enabled but no firmware image was provided.");
        }

        // Phase 2: Resolve start address from the referenced segment (falls back to flat MemoryAddress).
        var download = step.Download;
        var startAddress = download is { } && segmentAddressResolver is { }
            ? segmentAddressResolver(download.SegmentIndex)
            : null;
        var memoryAddress = startAddress ?? step.MemoryAddress;

        var blockLength = await client.RequestDownloadAsync(memoryAddress, firmware.Length, ct).ConfigureAwait(false);
        // H-1 fix: maxNumberOfBlockLength includes the blockSequenceCounter byte (ISO 14229-1
        // §10.6.2.4). The TransferData data payload is blockLength - 1 bytes. A blockLength <= 1
        // means the ECU cannot accept any data in a single TransferData - refuse early.
        if (blockLength <= 1)
        {
            throw new UdsException($"ECU returned an invalid block length: {blockLength} (must be > 1 to fit blockSequenceCounter + data).");
        }

        int offset = 0;
        ulong done = 0;
        var data = firmware.Data;
        // maxNumberOfBlockLength includes the 1-byte blockSequenceCounter; data payload per block is blockLength - 1.
        int dataPerBlock = blockLength - 1;
        while (offset < data.Length)
        {
            ct.ThrowIfCancellationRequested();
            int chunkSize = Math.Min(dataPerBlock, data.Length - offset);
            var chunk = new byte[chunkSize];
            Array.Copy(data, offset, chunk, 0, chunkSize);

            // ISO 14229-1 §10.6.3.4: blockSequenceCounter starts at 1 and wraps to 1
            // (not 0) after 255. blockIndex + 1 maps the 0-based loop counter to the
            // 1-based wire counter.
            int blockIndex = offset / dataPerBlock;
            byte blockCounter = (byte)((blockIndex % 255) + 1);

            try
            {
                await client.TransferDataAsync(blockCounter, chunk, ct).ConfigureAwait(false);
            }
            catch (UdsTransferDataSequenceException ex)
            {
                // Structured wrap: the report needs the exact address/block/raw bytes, and the
                // FlashStepException keeps the legacy UdsException type + human message.
                throw new FlashStepException(
                    stepIndex + 1, step.Kind,
                    $"DownloadTransfer failed at address 0x{memoryAddress + (uint)offset:X8}, " +
                    $"block {blockIndex + 1}: {ex.Message}",
                    ex,
                    service: 0x36,
                    address: memoryAddress + (uint)offset,
                    blockIndex: blockCounter,
                    raw: ex.Raw);
            }

            offset += chunkSize;
            done += (ulong)chunkSize;
            Report(progress, stepIndex, total, step.Kind, FlashStatus.Running,
                doneBytes: done, totalBytes: (ulong)data.Length, message: null);
        }

        await client.RequestTransferExitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Phase 2: FlashDriverDownload — 下载 driver 到 ECU RAM。
    /// C-2 fix: 使用 driver.Segments（解析后的 payload）而非 driver.Data（文件原始字节）。
    /// 对 HEX/S19 文件, Segments 包含地址信息, 每段分别下载到对应地址。
    /// 对 raw binary, Segments 只有一个地址 0 的段, 调用方需确保地址正确。
    /// M-7 fix: 起始地址从 Segment.StartAddress 获取, 不再硬编码 0x1000_0000。
    /// H-1 fix: chunk size = blockLength - 1（maxNumberOfBlockLength 包括 blockSequenceCounter）。
    /// </summary>
    private static async Task ExecuteFlashDriverDownloadAsync(
        UdsClient client,
        FlashDriver driver,
        IProgress<FlashProgress>? progress,
        int stepIndex,
        int total,
        CancellationToken ct)
    {
        var segments = driver.Segments;
        // C-2 fix: 如果 Segments 为空, 回退到 driver.Data（兼容旧路径, 理论上不应发生）。
        if (segments.Count == 0)
        {
            segments = new[] { new Segment(0, driver.Data) };
        }

        ulong totalDone = 0;
        ulong totalBytes = (ulong)segments.Sum(s => (long)s.Data.Length);

        // 每段分别下载到对应地址（ISO 14229 多段下载: 每段独立 RequestDownload->TransferData->Exit 握手）。
        for (int segIndex = 0; segIndex < segments.Count; segIndex++)
        {
            var seg = segments[segIndex];
            var data = seg.Data;
            uint ramAddress = seg.StartAddress;

            var blockLength = await client.RequestDownloadAsync(ramAddress, (uint)data.Length, ct).ConfigureAwait(false);
            if (blockLength <= 1)
                throw new UdsException($"ECU returned invalid block length for driver download: {blockLength} (must be > 1)");

            int offset = 0;
            ulong done = 0;
            int dataPerBlock = blockLength - 1;
            while (offset < data.Length)
            {
                ct.ThrowIfCancellationRequested();
                int chunkSize = Math.Min(dataPerBlock, data.Length - offset);
                var chunk = new byte[chunkSize];
                Array.Copy(data, offset, chunk, 0, chunkSize);
                int blockIndex = offset / dataPerBlock;
                byte blockCounter = (byte)((blockIndex % 255) + 1);
                try
                {
                    await client.TransferDataAsync(blockCounter, chunk, ct).ConfigureAwait(false);
                }
                catch (UdsTransferDataSequenceException ex)
                {
                    // Same structured wrap as the DownloadTransfer path, with segment context.
                    throw new FlashStepException(
                        stepIndex + 1, FlashStepKind.FlashDriverDownload,
                        $"FlashDriver segment {segIndex} failed at address 0x{ramAddress + (uint)offset:X8}, " +
                        $"block {blockIndex + 1} (total {totalDone + (ulong)offset} bytes): {ex.Message}",
                        ex,
                        service: 0x36,
                        address: ramAddress + (uint)offset,
                        blockIndex: blockCounter,
                        raw: ex.Raw);
                }
                offset += chunkSize;
                done += (ulong)chunkSize;
                totalDone += (ulong)chunkSize;
                Report(progress, stepIndex, total, FlashStepKind.FlashDriverDownload, FlashStatus.Running,
                    doneBytes: totalDone, totalBytes: totalBytes, message: null);
            }
            await client.RequestTransferExitAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Phase 2: Verify step — compute expected CRC32 from the firmware data, then
    /// invoke the ECU's checksum routine via RoutineControl (0x33) and compare the
    /// ECU's result against the expected value. Throws on mismatch.
    /// </summary>
    private static async Task ExecuteVerifyAsync(
        UdsClient client,
        FlashStepSnapshot step,
        FirmwareResolver firmwareResolver,
        SegmentAddressResolver? segmentAddressResolver,
        CancellationToken ct)
    {
        // Phase 2: Read expected checksum from the Verify snapshot group.
        // Falls back to flat RoutineId for backward compatibility.
        var verify = step.Verify;
        var routineId = step.RoutineControl?.RoutineId ?? step.RoutineId;

        // M1: distinguish "not configured" from "configured with checksum 0".
        // A Verify step is "configured" when its SegmentIndex resolves to a valid segment
        // (the resolver returns non-null). This runs verification even if the segment's CRC
        // happens to be 0 — a legitimate value, not a sentinel. When no segment resolver is
        // available (legacy backward-compat path), fall back to the CRC != 0 heuristic.
        bool isConfigured = segmentAddressResolver is not null
            ? (verify is not null && segmentAddressResolver(verify.SegmentIndex) is not null)
            : (verify is not null && verify.ExpectedChecksum != 0);

        if (!isConfigured)
        {
            // No expected checksum configured — skip verification (OEM-gated).
            return;
        }

        var expectedCrc = verify!.ExpectedChecksum;

        // Build routine data: [startAddr(4B), endAddr(4B), expectedCrc(4B)]
        var data = new byte[12];
        var startAddr = verify?.StartAddress ?? 0;
        var endAddr = verify?.EndAddress ?? 0;
        data[0] = (byte)(startAddr >> 24);
        data[1] = (byte)(startAddr >> 16);
        data[2] = (byte)(startAddr >> 8);
        data[3] = (byte)(startAddr);
        data[4] = (byte)(endAddr >> 24);
        data[5] = (byte)(endAddr >> 16);
        data[6] = (byte)(endAddr >> 8);
        data[7] = (byte)(endAddr);
        data[8] = (byte)(expectedCrc >> 24);
        data[9] = (byte)(expectedCrc >> 16);
        data[10] = (byte)(expectedCrc >> 8);
        data[11] = (byte)(expectedCrc);

        var response = await client.RoutineControlAsync(StartRoutine, routineId, data, ct).ConfigureAwait(false);

        // M-2: Parse ECU-returned CRC from response. ISO 14229 does not mandate the
        // routine result layout. CrcOffsetFromEnd (default 4 = last 4 bytes) makes the
        // CRC position configurable for OEMs whose verify-routine response places the
        // CRC at a non-default offset. A mismatched CRC still throws so the operator
        // can correct the offset in the pipeline configuration.
        var crcOffset = verify!.CrcOffsetFromEnd;
        if (response.Length < crcOffset)
        {
            throw new UdsException("Verify routine returned invalid response (too short).");
        }

        var crcStart = response.Length - crcOffset;
        var actualCrc = (uint)((response[crcStart] << 24) | (response[crcStart + 1] << 16) | (response[crcStart + 2] << 8) | response[crcStart + 3]);
        if (actualCrc != expectedCrc)
        {
            throw new UdsException(
                $"Checksum mismatch @ 0x{startAddr:X8}-0x{endAddr:X8}: " +
                $"expected 0x{expectedCrc:X8}, ECU returned 0x{actualCrc:X8}");
        }
    }

    /// <summary>
    /// Issue 1: 构建 Erase routine data. 格式 [startAddress(4B big-endian), size(4B big-endian)].
    /// 两者都为 0 时返回 null (ECU 使用预配置范围); 否则返回 8-byte 数组.
    /// </summary>
    private static byte[]? BuildEraseRoutineData(uint? startAddress, uint? size)
    {
        if (startAddress is null or 0u && size is null or 0u)
            return null;  // 未指定地址 → ECU 预配置范围

        var start = startAddress ?? 0u;
        var sz = size ?? 0u;
        return new byte[]
        {
            (byte)(start >> 24), (byte)(start >> 16), (byte)(start >> 8), (byte)start,
            (byte)(sz >> 24), (byte)(sz >> 16), (byte)(sz >> 8), (byte)sz,
        };
    }

    private static FlashProgress MakeProgress(int stepIndex, int total, FlashStepKind kind,
        FlashStatus status, ulong? doneBytes = null, ulong? totalBytes = null, string? message = null) =>
        new()
        {
            CurrentStepIndex = stepIndex + 1, // 1-based for the "Step 3/7" label.
            TotalSteps = total,
            CurrentStepKind = kind,
            Status = status,
            CurrentStepDoneBytes = doneBytes,
            CurrentStepTotalBytes = totalBytes,
            Message = message,
        };

    private static void Report(IProgress<FlashProgress>? progress, int stepIndex, int total,
        FlashStepKind kind, FlashStatus status, ulong? doneBytes = null, ulong? totalBytes = null,
        string? message = null)
    {
        progress?.Report(MakeProgress(stepIndex, total, kind, status, doneBytes, totalBytes, message));
    }
}
