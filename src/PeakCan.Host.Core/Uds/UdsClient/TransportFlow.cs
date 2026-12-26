using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Uds.IsoTp;
using PeakCan.Host.Core.Uds.IsoTp;

namespace PeakCan.Host.Core.Uds;

public partial class UdsClient
{
    // Flow A: Transport wire layer + Rx + Dispose + test seam.
    // SendRequestAsync -> SendRequestInternalAsync -> OnMessageReceived + OnP2TimeoutFired.
    // Extracted from UdsClient.cs verbatim per W12 D5 (test-seam + Dispose grouped
    // with the OnMessageReceived subscription handler they pair with).
    //
    // Cross-flow callers (partial-class visible):
    //   - SendRequestAsync <-- all 13 UDS service methods (Flow B/C/D/E)

    /// <summary>
    /// Send a UDS service request and wait for response.
    /// </summary>
    /// <param name="serviceId">Service ID (SID).</param>
    /// <param name="data">Service data (excluding SID).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Response bytes (excluding SID + 0x40).</returns>
    /// <remarks>
    /// v1.2.14 PATCH Item 4: marked <c>virtual</c> so test doubles can
    /// intercept wire-level frame emit without subclassing the entire
    /// <see cref="UdsClient"/>. Visibility stays <c>public</c> for
    /// backwards compatibility with existing direct callers
    /// (e.g. <c>UdsClientTests</c>).
    /// </remarks>
    public virtual async Task<byte[]> SendRequestAsync(byte serviceId, byte[]? data = null, CancellationToken ct = default)
    {
        // 外层事务锁：一次诊断事务（含单帧请求）不可被另一条请求交叉。
        await _transactionLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 经虚方法分发：测试替身只 override 事务内发送即可拦截整条公开路径。
            return await SendRequestInTransactionAsync(serviceId, data, ct).ConfigureAwait(false);
        }
        finally
        {
            _transactionLock.Release();
        }
    }

    /// <summary>
    /// 单帧发送，调用方**已持有** <c>_transactionLock</c>。不得在此方法内再取事务锁
    /// （SemaphoreSlim 不可重入，会自死锁）。
    /// </summary>
    internal virtual async Task<byte[]> SendRequestInTransactionAsync(
        byte serviceId, byte[]? data, CancellationToken ct)
    {
        var request = BuildRequest(serviceId, data);

        // Serialize requests to prevent overlapping
        await _requestLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await SendRequestInternalAsync(request, ct).ConfigureAwait(false);
        }
        finally
        {
            _requestLock.Release();
        }
    }

    /// <summary>
    /// 在事务锁内执行任意多帧序列（如 0x27 握手）。
    /// <para>
    /// <b>禁止重入同一把锁：</b>SemaphoreSlim 不可重入，<paramref name="body"/>
    /// 内只能调 <see cref="SendRequestInTransactionAsync"/>，<b>绝不能</b>调公开的
    /// <see cref="SendRequestAsync"/> / <c>SecurityAccessAsync</c> 等会再次取事务锁的
    /// 入口——那会自死锁。
    /// </para>
    /// </summary>
    internal virtual async Task<T> RunInTransactionAsync<T>(
        Func<CancellationToken, Task<T>> body, CancellationToken ct)
    {
        await _transactionLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await body(ct).ConfigureAwait(false);
        }
        finally
        {
            _transactionLock.Release();
        }
    }

    /// <summary>
    /// 当前是否有事务在持锁。仅供 TesterPresent 跳过本 tick 使用——这是
    /// **尽力而为的提示**，不是同步原语：读完之后锁可能立刻易主。
    /// </summary>
    internal bool IsTransactionHeld => _transactionLock.CurrentCount == 0;

    private static byte[] BuildRequest(byte serviceId, byte[]? data)
    {
        // Build request: SID + data
        if (data is null)
            return [serviceId];

        var request = new byte[1 + data.Length];
        request[0] = serviceId;
        Array.Copy(data, 0, request, 1, data.Length);
        return request;
    }

    /// <summary>
    /// 断连复位：把「上一台 ECU 留下的」诊断状态整体清掉。这是**唯一**的重连复位
    /// 入口——调用方（<c>SessionPanelViewModel.ResetForConnectionChange</c>）只调这一个
    /// 方法，不要自己拼 <c>Session.Reset()</c> + <c>Transport.Reset()</c>。
    /// <para>
    /// <b>为什么必须集中在一处：</b>真正生效的超时在 <see cref="_timer"/>
    /// （<c>SendRequestInternalAsync</c> 与 NRC 0x78 路径的 <c>CancelAfter</c> 读它），
    /// 而 <see cref="Session"/> 不持有它。只复位 Session 会造出「面板显示 50/5000、
    /// 实际仍在用上一台 ECU 的协商值」——比不复位更糟，因为界面在说谎。
    /// </para>
    /// <para>
    /// <b>顺序与仲裁：</b>先看外层事务锁，再在**持有**事务锁的前提下用
    /// <c>_requestLock.Wait(0)</c> 判定有没有在途请求。
    /// <list type="bullet">
    /// <item>事务锁拿得到 + 请求锁也拿得到 → 没有在途请求 → 在**持锁期间**复位
    /// ISO-TP 与会话/时序状态。</item>
    /// <item>事务锁拿得到 + 请求锁拿不到 → 有在途请求（不经事务锁的旧路径）→
    /// 取消它（让等待方立刻收到超时）但**跳过 ISO-TP 复位**。</item>
    /// <item>事务锁拿不到 → 有诊断事务在跑（0x27 握手的**两帧之间**请求锁是空闲的）
    /// → 同样跳过 ISO-TP 复位：此时清 <c>_txWaitingForFc</c> 会让正在等 Flow Control
    /// 的多帧发送把「不在等待」误判成「FC 到了」，继续往 ECU 灌 CF；换寻址同理。</item>
    /// </list>
    /// 判定必须发生在取消之前：取消后请求会异步解开并释放锁，先取消再判定会得到
    /// 不确定的结果。
    /// </para>
    /// <para>
    /// <b>为什么状态复位也要在持锁分支内：</b>否则在 <c>Release()</c> 与
    /// <c>_timer.ResetToDefaults()</c> 之间，另一线程的新请求可以拿到锁、用**旧的**
    /// P2 执行 <c>CancelAfter</c>，随后才被复位。
    /// </para>
    /// <para>
    /// <b>仍然存在的窗口：</b>一条 <c>0x10</c> 的续写（<c>Session.SetSession</c> +
    /// 写 <c>_timer</c>）发生在 <c>SendRequestAsync</c> 返回之后、不持锁。本方法
    /// 通过自增 <see cref="ResetEpoch"/> 让那条续写自己放弃写入——见
    /// <c>SessionFlow.DiagnosticSessionControlAsync</c> 的比对。
    /// </para>
    /// <para>
    /// 基线取 <see cref="UdsTimer"/> 的默认值。阶段 4 引入用户配置后，这里改传
    /// 配置值即可，<see cref="UdsSession.Reset"/> 本身不用动。
    /// </para>
    /// </summary>
    public virtual void ResetDiagnosticState()
    {
        // 先递增代际号：从这一刻起，任何已越过 SendRequestAsync 但尚未写状态的
        // 0x10 续写都会比对失败并放弃。必须在任何状态改动之前发生。
        Interlocked.Increment(ref _resetEpoch);

        // 保活循环必须先停：否则复位后它还会继续向旧 ECU 发 3E 00。
        Session.StopS3KeepAlive();

        // 先探外层事务锁（非阻塞，UI 线程不能等）。事务的两帧之间 _requestLock
        // 是空闲的，只探它会让复位插进事务中间。
        var transactionHeld = false;
        try
        {
            transactionHeld = _transactionLock.Wait(0);
        }
        catch (ObjectDisposedException)
        {
            // 客户端已 Dispose（窗口关闭/进程退出与断连竞态）。按「无事务」处理，
            // 后面探测 _requestLock 也会走 ObjectDisposedException 分支。
            transactionHeld = false;
        }

        try
        {
            if (!transactionHeld)
            {
                // 事务持有期间不得复位 ISO-TP / 寻址状态（见 XML 注释）。
                // 尽力取消在途请求让事务尽快失败，但传输层留给事务自己收尾。
                CancelInFlightResponseBestEffort();
                ResetNegotiatedState();
                return;
            }

            var lockHeld = false;
            try
            {
                lockHeld = _requestLock.Wait(0);
            }
            catch (ObjectDisposedException)
            {
                // 客户端已 Dispose。此时没有活着的传输要保护，也不再持有可用的锁——
                // 直接走状态复位即可。
                lockHeld = false;
            }

            if (lockHeld)
            {
                try
                {
                    _isoTp.Reset();
                    ResetNegotiatedState();
                }
                catch (ObjectDisposedException)
                {
                    // _isoTp 已 Dispose（与 Dispose 竞态）。状态复位本身不依赖
                    // ISO-TP，照常执行。
                    ResetNegotiatedState();
                }
                finally
                {
                    try { _requestLock.Release(); }
                    catch (ObjectDisposedException) { /* 与 Dispose 竞态，锁已不存在 */ }
                }
                return;
            }

            // 有在途请求：尽力取消，让等待方收到超时而不是继续等满 P2。
            CancelInFlightResponseBestEffort();
            ResetNegotiatedState();
        }
        finally
        {
            if (transactionHeld)
            {
                try { _transactionLock.Release(); }
                catch (ObjectDisposedException) { /* 与 Dispose 竞态，锁已不存在 */ }
            }
        }
    }

    /// <summary>
    /// 尽力取消在途响应，让等待方收到超时而不是继续等满 P2。
    /// 不 Dispose——由 <c>SendRequestInternalAsync</c> 的 finally 负责释放。
    /// 读两次以缩小「两次 Volatile.Write 之间读到 null」的窗口（见
    /// <c>SendRequestInternalAsync</c> 的发布顺序）。
    /// </summary>
    private void CancelInFlightResponseBestEffort()
    {
        try
        {
            (Volatile.Read(ref _responseCts) ?? Volatile.Read(ref _responseCts))?.Cancel();
        }
        catch (ObjectDisposedException) { /* 请求已在收尾，无需处理 */ }
    }

    /// <summary>
    /// 应用新的 CAN ID 配置，带仲裁：有诊断事务或在途 UDS 请求时**拒绝**而不是排队。
    /// <para>
    /// 先探外层事务锁、再探 <see cref="_requestLock"/>，两把锁都拿得到才重配。
    /// 只探后者不够：0x27 握手的两帧之间请求锁是空闲的，重配置会成功，第二帧
    /// 就发到新地址上了（spec 3.6：不得在事务持有期间改动寻址配置）。
    /// </para>
    /// <para>
    /// 两把锁都用 <c>Wait(0)</c> 非阻塞探测——本方法在 UI 线程调用，不能挂起。
    /// 拿不到就返回 <c>false</c> 让 UI 提示「稍后再试」。
    /// </para>
    /// </summary>
    /// <param name="config">新配置。</param>
    /// <param name="error">失败原因（成功时为 null）。</param>
    /// <returns>是否已应用。</returns>
    public bool TryApplyTransportConfig(CanIdConfig config, out string? error)
    {
        ArgumentNullException.ThrowIfNull(config);
        return TryChangeTransport(config, null, out error);
    }

    /// <summary>在请求及事务均空闲时同步切换通道，清除旧 ECU 的传输和会话状态。</summary>
    public bool TryChangeDiagnosticChannel(Action bind, out string? error)
    {
        ArgumentNullException.ThrowIfNull(bind);
        return TryChangeTransport(null, bind, out error);
    }

    private bool TryChangeTransport(CanIdConfig? config, Action? bind, out string? error)
    {
        error = null;

        bool transactionHeld;
        try
        {
            transactionHeld = _transactionLock.Wait(0);
        }
        catch (ObjectDisposedException)
        {
            error = "诊断客户端已释放，无法修改通讯参数。";
            return false;
        }

        if (!transactionHeld)
        {
            error = "当前有诊断事务正在进行，请等事务结束后再修改通讯参数。";
            return false;
        }

        try
        {
            bool lockHeld;
            try
            {
                lockHeld = _requestLock.Wait(0);
            }
            catch (ObjectDisposedException)
            {
                error = "诊断客户端已释放，无法修改通讯参数。";
                return false;
            }

            if (!lockHeld)
            {
                error = "当前有诊断请求正在进行，请等请求结束后再修改通讯参数。";
                return false;
            }

            try
            {
                // 同步重配：这里持有事务锁 + _requestLock，必须同步完成。IsoTpLayer
                // 提供了同步的 TryReconfigure，避免 sync-over-async 在 UI 线程上冻结。
                _isoTp.TryReconfigure(config ?? _isoTp.Config);
                bind?.Invoke();
                // 换了寻址，上一台 ECU 的会话/时序/安全状态全部作废。
                ResetNegotiatedState();
                return true;
            }
            catch (ArgumentOutOfRangeException ex)
            {
                error = $"CAN ID 超出所选帧格式范围：{ex.Message}";
                return false;
            }
            catch (InvalidOperationException ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                try { _requestLock.Release(); }
                catch (ObjectDisposedException) { /* 与 Dispose 竞态 */ }
            }
        }
        finally
        {
            try { _transactionLock.Release(); }
            catch (ObjectDisposedException) { /* 与 Dispose 竞态 */ }
        }
    }

    /// <summary>
    /// 设置用户配置的时序基线，并立即生效。
    /// <para>
    /// <b>必须同时写 <see cref="_timer"/> 与 <see cref="Session"/>。</b>真正决定请求
    /// 超时的是 <c>_timer</c>（<c>SendRequestInternalAsync</c> 的 <c>CancelAfter</c>
    /// 与 NRC 0x78 路径都读它），<see cref="Session"/> 只负责界面展示。只写后者会让
    /// 界面显示 2000 ms、实际仍按 50 ms 超时——「显示与行为不符」，比不改更糟。
    /// </para>
    /// <para>
    /// 记下来的基线还会被 <see cref="ResetNegotiatedState"/> 复用：断连复位与
    /// CAN ID 重配都回到这里，而不是硬编码的 50/5000。
    /// </para>
    /// </summary>
    /// <param name="p2Ms">P2 基线（毫秒），必须 &gt; 0。</param>
    /// <param name="p2StarMs">P2* 基线（毫秒），必须 &gt; 0。</param>
    /// <param name="hasUserOverride">true = 来自用户配置，界面标注「用户配置」。</param>
    /// <exception cref="ArgumentOutOfRangeException">任一值 ≤ 0。</exception>
    public void ApplyTimingBaseline(int p2Ms, int p2StarMs, bool hasUserOverride)
    {
        if (p2Ms <= 0)
            throw new ArgumentOutOfRangeException(nameof(p2Ms), p2Ms, "P2 must be positive (ms).");
        if (p2StarMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(p2StarMs), p2StarMs, "P2* must be positive (ms).");

        _userTimingBaseline = hasUserOverride ? (p2Ms, p2StarMs) : null;

        _timer.P2Timeout = TimeSpan.FromMilliseconds(p2Ms);
        _timer.P2StarTimeout = TimeSpan.FromMilliseconds(p2StarMs);
        // 只改时序，不动 SessionType：用户改超时值时 ECU 可能还停在编程会话里，
        // 本地模型不能因此宣称「默认会话」。
        Session.SetTimingBaseline(p2Ms, p2StarMs, hasUserOverride);
    }

    /// <summary>
    /// 复位会话/时序/安全这三处「上一台 ECU 的状态」。
    /// <para>
    /// 真正生效的超时在 <see cref="_timer"/>，展示在 <see cref="Session"/>——
    /// 两者必须一起复位，只改一边就是「界面说谎」。
    /// </para>
    /// <para>
    /// 时序回到**用户基线**（若配过）而不是内置默认：用户配了 2000 ms，断连重连
    /// 后仍然该是 2000 ms。
    /// </para>
    /// </summary>
    private void ResetNegotiatedState()
    {
        if (_userTimingBaseline is { } baseline)
        {
            _timer.P2Timeout = TimeSpan.FromMilliseconds(baseline.P2Ms);
            _timer.P2StarTimeout = TimeSpan.FromMilliseconds(baseline.P2StarMs);
            Session.Reset(baseline.P2Ms, baseline.P2StarMs, hasUserOverride: true);
        }
        else
        {
            _timer.ResetToDefaults();
            Session.Reset(
                (int)UdsTimer.DefaultP2Timeout.TotalMilliseconds,
                (int)UdsTimer.DefaultP2StarTimeout.TotalMilliseconds);
        }

        // 安全访问是 ECU 侧状态，断连后一律按「未解锁」处理。
        // UdsSecurity.Reset 刻意保留 lockout 计数（见其 XML 注释）。
        Security.Reset();
    }

    public void Dispose()
    {
        _isoTp.MessageReceived -= OnMessageReceived;
        if (_observer is not null) _isoTp.MessageReassembled -= OnMessageReassembled;
        _requestLock.Dispose();
        _transactionLock.Dispose();
        Volatile.Read(ref _responseCts)?.Dispose();
        Session.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task<byte[]> SendRequestInternalAsync(byte[] request, CancellationToken ct)
    {
        _pendingRequestSid = request[0];
        // 请求侧观测：调用边界，不是帧边界。P2/P2* 由本类读当前 _timer 后传过去，
        // 追踪器因此不需要任何跨层访问，也自动跟随通信参数面板的修改。
        _observer?.OnRequestSent(request[0], request, _timer.P2Timeout, _timer.P2StarTimeout);
        Volatile.Write(ref _responseTcs, new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously));
        Volatile.Write(ref _responseCts, CancellationTokenSource.CreateLinkedTokenSource(ct));

        // v1.2.13 PATCH Item 4: register a callback so P2 timeout unblocks
        // await _responseTcs.Task. Without this registration the linked CTS
        // cancel only fires OperationCanceledException for whoever awaits the
        // token directly - and nothing does. P2 timeout would silently hang
        // the caller. The callback TrySetCancels the TCS so the await resumes
        // with TaskCanceledException -> caught below -> rethrown as UdsException.
        var registration = _responseCts.Token.Register(
            static state => ((UdsClient)state!).OnP2TimeoutFired(), this);

        // Register timeout
        _responseCts.CancelAfter(_timer.P2Timeout);

        try
        {
            // Send via ISO-TP
            await _isoTp.SendMessageAsync(request, ct).ConfigureAwait(false);

            // Wait for response
            var response = await _responseTcs.Task.ConfigureAwait(false);
            return response;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new UdsTimeoutException("UDS response timeout");
        }
        finally
        {
            // v1.2.13 PATCH Item 4 (Phase 2.5 new finding): strict ordering
            // matters here. Disposal sequence:
            //   1. registration.Dispose()  - unhook the Token.Register callback
            //                                so it cannot fire during/after Dispose
            //   2. Volatile.Write(_responseTcs, null) - OnMessageReceived sees no TCS
            //   3. Volatile.Write(_responseCts, null) - OnMessageReceived sees no CTS
            //   4. cts?.Dispose()           - last; no in-flight reference remains
            // Without this ordering OnMessageReceived may cts?.CancelAfter on a
            // disposed CTS (ObjectDisposedException propagates onto the SDK
            // read thread - process crash on graceful shutdown).
            registration.Dispose();
            var cts = Volatile.Read(ref _responseCts);
            Volatile.Write(ref _responseTcs, null);
            Volatile.Write(ref _responseCts, null);
            cts?.Dispose();
        }
    }

    private void OnP2TimeoutFired()
    {
        OnP2TimeoutFiredForTesting?.Invoke();
        Volatile.Read(ref _responseTcs)?.TrySetCanceled();
    }

    /// <summary>
    /// 把重组完成的消息连同首帧身份转发给观察者。
    /// <para>
    /// <b>不过滤 SID</b>：<see cref="OnMessageReceived"/> 只处理「正在等的那条响应」，
    /// 而追踪器需要看到全部响应（包括无主的 Orphan）。两者职责不同，所以是两个订阅。
    /// </para>
    /// </summary>
    private void OnMessageReassembled(byte[] payload, CanFrame frame)
        => _observer?.OnResponseReceived(payload, frame);

    private void OnMessageReceived(byte[] data)
    {
        if (data.Length < 1)
            return;

        byte sid = data[0];

        // Item 14: acquire-load the pending response handles. Without
        // Volatile.Read the JIT may have cached or hoisted the read.
        var tcs = Volatile.Read(ref _responseTcs);
        var cts = Volatile.Read(ref _responseCts);

        // Check for negative response (0x7F)
        if (sid == 0x7F && data.Length >= 3)
        {
            byte requestedSid = data[1];
            byte nrc = data[2];

            // Handle NRC 0x78 (requestCorrectlyReceivedResponsePending)
            if (nrc == 0x78)
            {
                // v1.2.13 PATCH Item 4 (Phase 2.5): guard against disposed
                // CTS. After SendRequestInternalAsync's finally has nulled
                // the fields and disposed cts, a late-arriving response
                // (already in flight on the SDK read thread) would crash
                // here. The IsCancellationRequested check is the cheap
                // fast-path; the try/catch handles the disposed-after-read
                // race window.
                if (cts is not null && !cts.IsCancellationRequested)
                {
                    var armed = _timer.P2StarTimeout;
                    LastP2StarArmedForTesting = armed;
                    try { cts.CancelAfter(armed); }
                    catch (ObjectDisposedException) { /* shutdown race */ }
                }
                return;
            }

            // Other NRCs: complete with error
            tcs?.TrySetException(new UdsNegativeResponseException(requestedSid, (UdsNegativeResponseCode)nrc));
            return;
        }

        // Positive response: SID + 0x40
        if (data.Length >= 2)
        {
            // C-8 fix: validate the SID echoes our in-flight request's SID + 0x40.
            // A misaligned SID means the frame is stale or from a different
            // request; dropping it lets the P2 timer expire (semantically correct).
            byte expectedPositiveSid = (byte)(_pendingRequestSid + 0x40);
            if (sid != expectedPositiveSid)
                return;

            tcs?.TrySetResult(data[1..]);
            // Runs on the SDK read thread inside the window the reset epoch guards.
            OnResponseDeliveredForTesting?.Invoke();
        }
    }

    /// <summary>
    /// v1.2.13 PATCH Item 4: test-only public surface for OnMessageReceived.
    /// Allows tests to drive late-arriving-response paths without standing
    /// up an IsoTpLayer + ICanChannel.
    /// </summary>
    internal void PublicOnMessageReceivedForTesting(byte[] data) => OnMessageReceived(data);

    /// <summary>
    /// Test-only hook fired synchronously right after a positive response completes the
    /// in-flight TCS, i.e. before the awaiting continuation resumes.
    /// <para>
    /// The TCS is created with <c>RunContinuationsAsynchronously</c>, so the continuation
    /// is queued to the thread pool rather than run inline — this hook therefore runs in
    /// the exact window between "response delivered" and "caller's post-await code writes
    /// session/timer state". That window has no lock protecting it (the request lock is
    /// still held by the request thread, and the continuation writes after releasing it),
    /// which is why <see cref="ResetEpoch"/> exists.
    /// </para>
    /// <para>Production code never sets this.</para>
    /// </summary>
    internal Action? OnResponseDeliveredForTesting { get; set; }
}
