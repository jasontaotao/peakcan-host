namespace PeakCan.Host.Core.Uds;

public partial class UdsClient
{
    // Flow D: SecurityAccess (0x27).
    // 3-arg overload (level + key + ct): 原样保留的 RequestSeed / SendKey 单腿入口
    // （v1.3.0 MINOR Item 1 + v1.3.1 PATCH Item 1）。
    // 2-arg overload (level + ct) 与 UnlockWithManualKeyAsync 共用同一段 Core 握手
    // 主体（RequestSeed → SendKey，一个事务内完成），见 UnlockCoreAsync。
    // Extracted from UdsClient.cs verbatim per W12 D5.

    /// <summary>
    /// SecurityAccess (0x27).
    /// </summary>
    /// <param name="level">Security level (1=RequestSeed, 3=RequestSeed, ...).</param>
    /// <param name="key">Security key (for SendKey).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Seed bytes (for RequestSeed) or success (for SendKey).</returns>
    public virtual async Task<byte[]> SecurityAccessAsync(byte level, byte[]? key = null, CancellationToken ct = default)
    {
        // 非法 level（偶数/0x00/≥0x80）必须在任何报文发出前本地拒绝：
        // SendKey 是 level+1，0x7F+1 会置 suppress 位、0xFF+1 回绕成 0x00。
        SecurityLevelRange.ValidateRequestSeedLevel(level);

        // v1.3.0 MINOR Item 1: lockout check before wire emit.
        // Lockout state is independent of session state - even if a session
        // reset was attempted, the lockout window persists (D8).
        ThrowIfLocked(level);

        byte[] requestData;
        byte subFunction;

        if (key is null)
        {
            // RequestSeed
            subFunction = level;
            requestData = [subFunction];
        }
        else
        {
            // SendKey
            subFunction = (byte)(level + 1);
            requestData = new byte[1 + key.Length];
            requestData[0] = subFunction;
            Array.Copy(key, 0, requestData, 1, key.Length);
        }

        try
        {
            var response = await SendRequestAsync(0x27, requestData, ct).ConfigureAwait(false);

            if (key is null)
            {
                // Seed response: [level, seed...]
                var seed = ValidateSeedResponse(level, response);
                Security.SetSeed(level, seed);
                return seed;
            }
            else
            {
                // Key response: success (empty or level)
                Security.SetAuthenticated(level);
                Security.ResetLockout(level);  // v1.3.0 MINOR Item 1: clear on successful auth
                return response;
            }
        }
        catch (UdsNegativeResponseException nrc)
            when (key is not null
                  && ((byte)nrc.ResponseCode == 0x35
                      || (byte)nrc.ResponseCode == 0x36
                      || (byte)nrc.ResponseCode == 0x37))
        {
            // v1.3.1 PATCH Item 1: lockout counter only counts SendKey
            // (key is not null) failures. RequestSeed failures are not
            // authentication policy violations - they are flow-control
            // signals (e.g. ECU not in Programming session, conditions
            // not correct for SecurityAccess). Recording them as host-side
            // auth failures would let a benign NRC 0x22 trip lockout.
            Security.RecordFailedAttempt(level);
            throw;
        }
    }

    /// <summary>
    /// Manual-key unlock：真正的 ISO 14229 握手——RequestSeed → SendKey，两帧在
    /// **同一个事务**内完成，期间 0x10/0x19/0x3E 等请求无法插进来。
    /// <para>
    /// 本地校验（level 合法性、锁定状态）在发出任何报文之前完成；seed / key 字节
    /// 永远不会出现在日志或异常文案里。
    /// </para>
    /// </summary>
    /// <param name="level">RequestSeed sub-function byte（只接受 0x01..0x7D 的奇数）。</param>
    /// <param name="key">Operator-supplied key bytes for SendKey. Never logged.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>SendKey success response, or empty array when the ECU reported "already unlocked".</returns>
    public virtual Task<byte[]> UnlockWithManualKeyAsync(byte level, byte[] key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        SecurityLevelRange.ValidateRequestSeedLevel(level);

        // 固定的 key：deriveKey 只是把「key 从哪来」抽象出来，两条路径共用同一主体。
        return UnlockCoreAsync(level, _ => key, ct);
    }

    /// <summary>
    /// SecurityAccess (0x27) using the injected <see cref="IKeyDerivationAlgorithm"/>.
    /// Performs the full handshake: RequestSeed → ComputeKey → SendKey.
    /// </summary>
    /// <param name="requestLevel">Security level sub-function byte (0x01, 0x03, ...).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Success response bytes from the ECU after SendKey.</returns>
    /// <exception cref="InvalidOperationException">
    ///   The client was constructed via the legacy 2-arg ctor that does not
    ///   take an <see cref="IKeyDerivationAlgorithm"/>.
    /// </exception>
    /// <exception cref="KeyAlgorithmNotConfiguredException">
    ///   The injected algorithm's placeholder has not been replaced with an
    ///   OEM-specific implementation.
    /// </exception>
    /// <exception cref="UdsSecurityLockedException">
    ///   The level is locked at entry (host-side enforcement, before any wire emit).
    /// </exception>
    /// <remarks>
    /// 与 <see cref="UnlockWithManualKeyAsync"/> 共用同一段 Core 握手主体，因此两条
    /// 路径的校验顺序完全一致（spec：“两条路径必须保持同一顺序”）。
    /// <para>
    /// <b>mid-handshake 语义变化（Task 9）：</b>整段 RequestSeed → SendKey 现在在一个
    /// 事务里执行，另一条 <c>SecurityAccessAsync</c> 调用必须等本事务释放后才能开始，
    /// 因此 v1.3.1 文档中的「两腿之间被并发调用触发锁定」的竞态窗口已被事务锁关闭。
    /// 入口检查仍然是锁定状态的权威判定点：锁定期间连 RequestSeed 帧都不会发出。
    /// </para>
    /// </remarks>
    public virtual async Task<byte[]> SecurityAccessAsync(byte requestLevel, CancellationToken ct = default)
    {
        if (_keyAlgorithm is null)
            throw new InvalidOperationException(
                "UdsClient was constructed without an IKeyDerivationAlgorithm. " +
                "Use the (IsoTpLayer, IKeyDerivationAlgorithm, UdsTimer?) constructor " +
                "or call SecurityAccessAsync(byte level, byte[] key, CancellationToken) directly.");

        SecurityLevelRange.ValidateRequestSeedLevel(requestLevel);

        var algorithm = _keyAlgorithm;
        return await UnlockCoreAsync(
            requestLevel,
            seed => algorithm.ComputeKey(seed, requestLevel),
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 两条解锁路径共用的 Core 握手主体：一个事务内完成 RequestSeed → SendKey。
    /// <para>
    /// <paramref name="deriveKey"/> 只负责「seed → key」这一步：Manual 路径返回固定
    /// key，DLL 路径调用注入算法。校验、种子状态、锁定计数全部集中在这里。
    /// </para>
    /// </summary>
    private async Task<byte[]> UnlockCoreAsync(
        byte level, Func<byte[], byte[]> deriveKey, CancellationToken ct)
    {
        // 入口 fail-fast：已锁定时不排队、不发任何帧（spec 3.6）。
        ThrowIfLocked(level);

        return await RunInTransactionAsync(async txCt =>
        {
            // 等锁期间另一段握手可能把本 level 锁死——进事务后、发 RequestSeed 前再判一次。
            ThrowIfLocked(level);

            // Leg 1: RequestSeed
            var seedResponse = await SendRequestInTransactionAsync(0x27, [level], txCt).ConfigureAwait(false);
            var seed = ValidateSeedResponse(level, seedResponse);

            // SetSeed 必须先于 SetAuthenticated：从未观察过的 level 上后者是静默 no-op。
            Security.SetSeed(level, seed);

            if (seed.All(b => b == 0x00))
            {
                // ISO 14229-1: 配置长度内的全零 seed 表示「已解锁」，不再发 SendKey。
                Security.SetAuthenticated(level);
                Security.ResetLockout(level);
                return Array.Empty<byte>();
            }

            // Leg 2: SendKey
            var key = deriveKey(seed);
            var sendKeySubFunction = (byte)(level + 1);
            var keyRequest = new byte[1 + key.Length];
            keyRequest[0] = sendKeySubFunction;
            Array.Copy(key, 0, keyRequest, 1, key.Length);

            try
            {
                var keyResponse = await SendRequestInTransactionAsync(0x27, keyRequest, txCt).ConfigureAwait(false);

                // 正响应必须恰好是 [level + 1]：空、回显不符、多余字节都算协议错误。
                if (keyResponse.Length != 1 || keyResponse[0] != sendKeySubFunction)
                    throw new UdsProtocolException(
                        $"SendKey response must be exactly [0x{sendKeySubFunction:X2}]; " +
                        $"got {keyResponse.Length} byte(s).");

                Security.SetAuthenticated(level);
                Security.ResetLockout(level);
                return keyResponse;
            }
            catch (UdsNegativeResponseException nrc)
                when ((byte)nrc.ResponseCode is 0x35 or 0x36 or 0x37)
            {
                // 只有 SendKey 失败计入锁定（与三参数重载同一策略）：
                // RequestSeed 失败是流程控制信号，不是认证策略违规。
                Security.RecordFailedAttempt(level);
                throw;
            }
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 校验 RequestSeed 正响应并剥离 securityAccessType 回显，返回 seed。
    /// 三种结构错误都抛 <see cref="UdsProtocolException"/>，异常文案只含 level 与长度。
    /// </summary>
    private static byte[] ValidateSeedResponse(byte level, byte[] response)
    {
        if (response.Length < 1)
            throw new UdsProtocolException(
                "RequestSeed response is empty (missing securityAccessType echo).");

        if (response[0] != level)
            // SECURITY: 不打印 response[0]——若 ECU 漏回显，这个字节就是 seed[0]，
            // 一旦进了异常文案就会经日志/报告泄漏 seed 字节。
            throw new UdsProtocolException(
                $"RequestSeed echo did not match the requested level 0x{level:X2}.");

        var seed = response[1..];
        if (seed.Length == 0)
            throw new UdsProtocolException(
                "RequestSeed response carries no seed bytes " +
                "(a zero-length seed is not a valid 'already unlocked' signal).");

        return seed;
    }

    /// <summary>锁定期间在发任何帧之前本地拒绝。</summary>
    private void ThrowIfLocked(byte level)
    {
        if (Security.IsLocked(level))
            throw new UdsSecurityLockedException(level, Security.RemainingLockoutDelay(level));
    }

    /// <summary>
    /// RequestSeed (0x27, odd subfunction) — 仅请求 seed，不发 key（不解锁 ECU）。
    /// 供 SecurityAccessStep.SeedOnly 与 invalid-key 负测试前置。
    /// </summary>
    /// <param name="level">Security level sub-function byte (0x01, 0x03, ...).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Seed bytes (response with the subfunction byte stripped).</returns>
    /// <remarks>
    /// ODX Phase 0 (Task 0.2): deliberately does NOT call
    /// <see cref="SecurityAccessAsync(byte, CancellationToken)"/> so no key is computed
    /// and no lockout state is touched — the ECU stays locked. Marked <c>virtual</c>
    /// per the established virtual-seam policy.
    /// </remarks>
    public virtual async Task<byte[]> RequestSeedAsync(byte level, CancellationToken ct = default)
    {
        var response = await SendRequestAsync(0x27, new[] { level }, ct).ConfigureAwait(false);
        // Response: [subfunction, seed...] — 剥离 subfunction 返回 seed
        return response.Length >= 2 ? response[1..] : Array.Empty<byte>();
    }
}

/// <summary>
/// Valid RequestSeed sub-function range. SendKey is <c>level + 1</c>, which must stay a plain
/// sub-function: 0x7F + 1 = 0x80 would set suppressPosRspMsg, and 0xFF + 1 wraps to 0x00.
/// </summary>
public static class SecurityLevelRange
{
    /// <summary>
    /// 只接受 0x01..0x7D 的奇数。拒绝 0x00、偶数、0x7F 以及 ≥ 0x80 的值——
    /// 因为 SendKey = level + 1，0x7F+1 会置 suppress 位，0xFF+1 会回绕成 0x00。
    /// </summary>
    /// <exception cref="ArgumentException">level 不是合法的 RequestSeed 子功能。</exception>
    public static void ValidateRequestSeedLevel(byte level)
    {
        if (level == 0x00 || level > 0x7D || level % 2 == 0)
            throw new ArgumentException(
                $"Security level 0x{level:X2} is not a valid RequestSeed sub-function (allowed: 0x01-0x7D odd).",
                nameof(level));
    }
}
