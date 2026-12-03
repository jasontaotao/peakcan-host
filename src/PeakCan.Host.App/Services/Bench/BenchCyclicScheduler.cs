using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Services;
using PeakCan.Host.Core;
using PeakCan.Host.Core.Services;

namespace PeakCan.Host.App.Services.Bench;

/// <summary>
/// 多报文周期调度器。每拍在 timer 线程构建值字典（基线回填 + 武装覆盖）、
/// 编码、发送；捕获一切异常，绝不让定时器回调崩溃进程。
/// 不变量：Status 只用不可变快照发布；GroupErrors 粘性（停发/改值才清）。
/// <para>
/// 多个信号定义在同一组位上（重叠信号）不受支持：编码顺序决定最终位值，
/// 本调度器不做重叠检测。
/// </para>
/// </summary>
public sealed partial class BenchCyclicScheduler : IDisposable
{
    private readonly ITimerFactory _timerFactory;
    private readonly DbcEncodeService _encoder;
    private readonly SendService _sendService;
    private readonly BenchFrameHub _hub;
    private readonly ILogger<BenchCyclicScheduler> _logger;
    private readonly Func<long> _now;

    private readonly object _gate = new();
    private ICyclicTimer? _timer;
    /// <summary>
    /// 运行代号：每次 Start/Stop 递增。timer 的 state 携带创建时的代号，
    /// 用来丢弃在飞行中的陈旧 tick（Dispose 不会等待已进入的回调）。
    /// </summary>
    private long _generation;
    private bool _isRunning;
    private BenchStopReason? _stopReason;
    private ChannelId? _channelId;
    private long _successCount;
    private long _failureCount;
    private long _lastSendTick;
    /// <summary>连续「有发送且至少一次失败」的 tick 数；无实际发送的 tick 不改它。</summary>
    private int _consecutiveFailureTicks;
    private readonly Dictionary<string, string> _groupErrors = new(StringComparer.Ordinal);
    private readonly Dictionary<BenchSignalKey, string> _signalErrors = new();

    /// <summary>
    /// 拍级在飞闸门：极小周期下 <see cref="System.Threading.Timer"/> 回调可能重叠。
    /// 0 = 空闲，1 = 有拍在跑；重叠的拍直接丢弃（controller 定案：丢弃，不排队）。
    /// </summary>
    private int _tickInFlight;

    /// <summary>在途 tick 的完成信号；<see cref="StopAsync"/> 等它收尾。</summary>
    private TaskCompletionSource<bool>? _tickDone;

    public BenchCyclicScheduler(
        ITimerFactory timerFactory,
        DbcEncodeService encoder,
        SendService sendService,
        BenchFrameHub hub,
        ILogger<BenchCyclicScheduler> logger,
        Func<long>? nowTickCount64 = null)
    {
        _timerFactory = timerFactory ?? throw new ArgumentNullException(nameof(timerFactory));
        _encoder = encoder ?? throw new ArgumentNullException(nameof(encoder));
        _sendService = sendService ?? throw new ArgumentNullException(nameof(sendService));
        _hub = hub ?? throw new ArgumentNullException(nameof(hub));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _now = nowTickCount64 ?? (() => Environment.TickCount64);
    }

    public BenchCyclicStatus Status
    {
        get
        {
            lock (_gate)
            {
                return new BenchCyclicStatus(
                    _isRunning, _stopReason, _successCount, _failureCount,
                    _lastSendTick,
                    new Dictionary<string, string>(_groupErrors, StringComparer.Ordinal),
                    new Dictionary<BenchSignalKey, string>(_signalErrors));
            }
        }
    }

    /// <summary>
    /// 轻量「最后发送时刻」读取口：视图状态区的 33ms 年龄刷新不能每拍复制
    /// <see cref="Status"/> 的组错误字典（那是 200ms 轮询的活）。
    /// </summary>
    public long LastSendTickCount64
    {
        get { lock (_gate) { return _lastSendTick; } }
    }

    public void Start(Func<BenchSendPlan?> planProvider, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(planProvider);
        if (period < TimeSpan.FromMilliseconds(1) || period > TimeSpan.FromSeconds(60))
            throw new ArgumentOutOfRangeException(nameof(period), period, "周期必须在 1..60000 ms。");

        lock (_gate)
        {
            StopInner(BenchStopReason.Manual);
            var gen = ++_generation;
            // 先建表再置运行位：工厂抛异常时不能留下「运行中却没有表」的状态。
            var timer = _timerFactory.CreateCyclicTimer(
                state => OnTick(planProvider, (long)state!), gen, period);
            _timer = timer;
            _channelId = _sendService.ActiveChannel?.Id;
            _isRunning = true;
            _stopReason = null;
            _successCount = 0;
            _failureCount = 0;
            _lastSendTick = 0;
            _consecutiveFailureTicks = 0;
        }
    }

    public void Stop(BenchStopReason reason)
    {
        lock (_gate) { StopInner(reason); }
    }

    /// <summary>
    /// 停表并等待在途 tick 收尾。全局 Stop 用它；UI 的同步
    /// <see cref="Stop"/> 保持原语义（不阻塞 UI 线程）。
    /// </summary>
    public async Task StopAsync(BenchStopReason reason)
    {
        Task? inFlight;
        lock (_gate)
        {
            StopInner(reason);
            inFlight = _tickInFlight == 0 ? null : _tickDone?.Task;
        }

        if (inFlight is not null)
            await inFlight.ConfigureAwait(false);
    }

    /// <summary>
    /// 运行中改周期：在 <see cref="_gate"/> 下直接 <c>Timer.Change</c>，不重建 timer、
    /// 不重新武装（重启会清计数并让用户以为又起了一轮）。停止态是 no-op。
    /// 越界值仍按 <see cref="Start"/> 的 1..60000 ms 口径拒绝。
    /// </summary>
    public void ChangePeriod(TimeSpan period)
    {
        if (period < TimeSpan.FromMilliseconds(1) || period > TimeSpan.FromSeconds(60))
            throw new ArgumentOutOfRangeException(nameof(period), period, "周期必须在 1..60000 ms。");

        lock (_gate)
        {
            if (!_isRunning || _timer is null) return;
            _timer.Change(period, period);
        }
    }

    /// <summary>
    /// 「发送一次」：对当前发送计划执行一拍，工作在 worker 上而不是 timer 线程。
    /// <para>
    /// 周期运行中直接拒绝（避免叠加帧）；执行前校验计划通道 = 当前活动通道。
    /// 与周期拍共用 <see cref="TryBuildFrame"/>，因此同一计划的单次帧与周期帧逐字节相同。
    /// </para>
    /// <para>
    /// 并发窗口说明：本方法只保证「点击时未运行」与「每帧发送前仍未运行」。
    /// 与 <see cref="Start"/> 交错时最多多发一帧——真正消除需要 Start 等待
    /// 单次发送完成，超出本接口范围，故接受该代价。
    /// </para>
    /// </summary>
    public Task<BenchSendOnceResult> SendOnceAsync(Func<BenchSendPlan?> planProvider)
    {
        ArgumentNullException.ThrowIfNull(planProvider);

        lock (_gate)
        {
            if (_isRunning)
                return Task.FromResult(new BenchSendOnceResult(false, "周期发送中", EmptyErrors));
        }

        return Task.Run(() => RunSendOnce(planProvider));
    }

    /// <summary>worker 线程：构建计划 → 校验通道 → 逐目标构建并发送。</summary>
    private BenchSendOnceResult RunSendOnce(Func<BenchSendPlan?> planProvider)
    {
        BenchSendPlan? plan;
        try { plan = planProvider(); }
        catch (Exception ex)
        {
            LogPlanProviderThrew(_logger, ex);
            return new BenchSendOnceResult(false, ex.Message, EmptyErrors);
        }

        if (plan is null)
            return new BenchSendOnceResult(false, "没有可发送的报文", EmptyErrors);

        var active = _sendService.ActiveChannel?.Id;
        if (active is null)
            return new BenchSendOnceResult(false, "无活动通道", EmptyErrors);
        if (active.Value != plan.ChannelId)
            return new BenchSendOnceResult(false, "活动通道已变化，请重试", EmptyErrors);

        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var sent = 0;
        foreach (var target in plan.Targets)
        {
            if (target.ArmedValues.Count == 0) continue;

            lock (_gate)
            {
                // 构建/发送期间用户启动了周期：放弃剩余帧，避免与周期拍叠加。
                if (_isRunning)
                    return new BenchSendOnceResult(false, "周期发送中", errors);
            }
            var current = _sendService.ActiveChannel?.Id;
            if (current is null || current.Value != plan.ChannelId)
                return new BenchSendOnceResult(false, "活动通道已变化，请重试", errors);

            try
            {
                if (!TryBuildFrame(plan.ChannelId, target, out var frame, out var error))
                {
                    errors[target.Message.Name] = error!;
                    continue;
                }
                var result = _sendService.SendAsync(frame).AsTask().GetAwaiter().GetResult();
                if (result.IsSuccess) sent++;
                else errors[target.Message.Name] = result.Error?.Message ?? "发送失败";
            }
            catch (DbcSignalEncodeException ex)
            {
                errors[target.Message.Name] = ex.Message;
            }
            catch (Exception ex)
            {
                errors[target.Message.Name] = ex.Message;
                LogTargetThrew(_logger, ex, target.Message.Name);
            }
        }

        // 计划里一个可发目标都没有（零武装 / 全被跳过）：不是发送失败，也不是成功。
        if (sent == 0 && errors.Count == 0)
            return new BenchSendOnceResult(false, "没有可发送的报文", EmptyErrors);

        return new BenchSendOnceResult(
            sent > 0 && errors.Count == 0,
            errors.Count == 0 ? null : "部分报文未发送",
            errors);
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyErrors =
        new Dictionary<string, string>();

    public void Dispose()
    {
        lock (_gate) { StopInner(BenchStopReason.AppShutdown); }
    }

    private void StopInner(BenchStopReason reason)
    {
        if (!_isRunning) return;
        _isRunning = false;
        // 递增代号：已进入回调但尚未取锁的 tick 会看到不匹配并退出。
        _generation++;
        _stopReason = reason;
        _timer?.Dispose();
        _timer = null;
    }

    /// <summary>timer 线程。捕获一切异常：定时器回调里冒泡会杀进程。</summary>
    private void OnTick(Func<BenchSendPlan?> planProvider, long gen)
    {
        // 极小周期下回调可能重叠：上一拍还在跑就丢弃本拍（不排队，避免把总线拖进补拍风暴）。
        // 闸门与完成信号必须在同一把锁里建立；StopAsync 才能在拍内安全取 _gate
        // 并拿到一个不会为 null 的等待任务。
        TaskCompletionSource<bool> done;
        lock (_gate)
        {
            if (_tickInFlight != 0) return;
            _tickInFlight = 1;
            done = _tickDone = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
        }

        try
        {
            lock (_gate)
            {
                // 陈旧 tick（Stop/重启后仍在飞行）不得触碰新一轮状态或发帧。
                if (!_isRunning || gen != _generation) return;
            }

            BenchSendPlan? plan;
            try { plan = planProvider(); }
            catch (Exception ex)
            {
                LogPlanProviderThrew(_logger, ex);
                return;
            }

            if (!CheckChannel()) return;
            if (plan is null) return;

            // 计划通道与当前活动通道不一致时绝不发帧：否则帧会被盖成外来通道。
            var activeId = _sendService.ActiveChannel?.Id;
            if (activeId != plan.ChannelId)
            {
                var error = $"计划通道 {plan.ChannelId} 与当前通道 {activeId?.ToString() ?? "<none>"} 不一致，跳过发送";
                foreach (var target in plan.Targets)
                    RecordGroupError(target.Message.Name, error, gen);
                return;
            }

            ExecuteTick(plan, gen);
        }
        catch (Exception ex)
        {
            LogTickThrew(_logger, ex);
        }
        finally
        {
            lock (_gate)
            {
                _tickInFlight = 0;
                _tickDone = null;
            }
            done.TrySetResult(true);
        }
    }

    /// <summary>通道为 null 或 Id 变化 → 停表。返回 false 表示本拍不再继续。</summary>
    private bool CheckChannel()
    {
        var current = _sendService.ActiveChannel?.Id;
        lock (_gate)
        {
            if (!_isRunning) return false;
            if (current is null) { StopInner(BenchStopReason.NoChannel); return false; }
            if (_channelId is { } started && started != current.Value)
            {
                StopInner(BenchStopReason.ChannelChanged);
                return false;
            }
            return true;
        }
    }

    /// <summary>
    /// 本拍执行一次：逐目标回填基线、覆盖武装值、编码并发送。
    /// 失败语义（spec §7.5）：编码失败只标红；发送失败按「拍」统计，
    /// 连续 3 个真实发起过发送且失败的拍 → 停表。完全没发出去的拍
    /// （全组跳过 / 未武装 / 编码失败）既不清零也不推进连拍计数。
    /// </summary>
    private void ExecuteTick(BenchSendPlan plan, long gen)
    {
        var attempted = 0;
        var failed = 0;

        foreach (var target in plan.Targets)
        {
            lock (_gate)
            {
                // 逐个目标发送前再核代号：Stop/重启后不得继续把帧推上总线。
                if (!_isRunning || gen != _generation) return;
            }
            if (target.ArmedValues.Count == 0) continue;
            switch (SendTarget(plan.ChannelId, target, gen))
            {
                case SendOutcome.Sent:
                    attempted++;
                    break;
                case SendOutcome.SendFailed:
                    attempted++;
                    failed++;
                    break;
            }
        }

        lock (_gate)
        {
            // 陈旧 tick 的判定不得写进新一轮的连拍计数。
            if (!_isRunning || gen != _generation) return;
            if (attempted == 0) return;          // 本拍无实际发送：计数不变
            if (failed == 0)
            {
                _consecutiveFailureTicks = 0;
                return;
            }
            _consecutiveFailureTicks++;
            if (_consecutiveFailureTicks >= 3)
            {
                StopInner(BenchStopReason.SendFailures);
            }
        }
    }

    private enum SendOutcome
    {
        /// <summary>未实际发送（拒绝 / 编码失败 / 陈旧 tick）。</summary>
        Skipped,
        Sent,
        SendFailed,
    }

    private SendOutcome SendTarget(ChannelId channelId, BenchSendTarget target, long gen)
    {
        try
        {
            if (!TryBuildFrame(channelId, target, out var frame, out var error))
            {
                // 拒绝发送：不计入成功/失败计数，只标该组（spec §7.4）。
                RecordGroupError(target.Message.Name, error!, gen);
                return SendOutcome.Skipped;
            }

            var result = _sendService.SendAsync(frame).AsTask().GetAwaiter().GetResult();
            lock (_gate)
            {
                // 陈旧 tick 的发送结果不得计入新一轮的计数/时间戳。
                if (!_isRunning || gen != _generation) return SendOutcome.Skipped;
                if (result.IsSuccess) _successCount++;
                else _failureCount++;
                _lastSendTick = _now();
            }
            return result.IsSuccess ? SendOutcome.Sent : SendOutcome.SendFailed;
        }
        catch (DbcSignalEncodeException ex)
        {
            // 编码失败：标红、跳过、不停表、不计发送失败（spec §7.5）。
            // 只有派生异常带 SignalName；同时标到该卡（spec §5.3 / §7.5），组头保留整条原因。
            RecordGroupError(target.Message.Name, ex.Message, gen);
            if (SignalNameOf(ex) is { Length: > 0 } signalName)
                RecordSignalError(new BenchSignalKey(target.Message.Name, signalName), ex.Message, gen);
            return SendOutcome.Skipped;
        }
        catch (Exception ex)
        {
            RecordGroupError(target.Message.Name, ex.Message, gen);
            LogTargetThrew(_logger, ex, target.Message.Name);
            return SendOutcome.Skipped;
        }
    }

    /// <summary>
    /// 编码异常 → 归属信号名。基类 <see cref="DbcSignalEncodeException"/> 只带报文名，
    /// 信号名在三个派生异常上（值越界 / 配置非法 / 信号缺失）。
    /// </summary>
    internal static string? SignalNameOf(DbcSignalEncodeException ex) => ex switch
    {
        DbcSignalValueOutOfRangeException e => e.SignalName,
        DbcSignalConfigurationException e => e.SignalName,
        DbcSignalNotFoundException e => e.SignalName,
        _ => null,
    };

    /// <summary>
    /// 单帧构建的唯一入口：回填基线 → 武装值覆盖 → 编码 → 用基线逐位保留
    /// 未被武装信号覆盖的位 → 造帧。周期拍与单次发送都走这里，
    /// 保证同一计划的两条路径逐字节一致。不触碰计数、不写组错误。
    /// </summary>
    private bool TryBuildFrame(
        ChannelId channelId, BenchSendTarget target, out CanFrame frame, out string? error)
    {
        frame = default;
        if (!TryBuildValues(channelId, target, out var values, out var baseline, out error))
            return false;

        var payload = _encoder.Encode(target.Message, values);
        // Encode 从全 0 起算，未覆盖的位（保留位、CRC 以外的无名字节）必须沿用基线。
        PreserveBaselineBits(target.Message, target, baseline.Span, payload);
        frame = DbcFrameFactory.Create(target.Message, payload, channelId);
        return true;
    }

    /// <summary>
    /// spec §7.2：以该报文最近一帧 ECU 数据为底，只覆盖武装信号。
    /// 返回 false 表示本报文本拍拒绝发送（error 已给出原因）。
    /// <paramref name="baseline"/> 是本拍读到的原始基线载荷（未补零）；没有基线时为空。
    /// 一次读取后交给 <see cref="PreserveBaselineBits"/> 复用，避免两次读 hub 之间基线被清掉。
    /// </summary>
    private bool TryBuildValues(
        ChannelId channelId, BenchSendTarget target,
        out Dictionary<string, double> values, out ReadOnlyMemory<byte> baseline, out string? error)
    {
        values = new Dictionary<string, double>(StringComparer.Ordinal);
        baseline = ReadOnlyMemory<byte>.Empty;
        error = null;
        var message = target.Message;

        if (target.ArmedValues.Count == 0) { error = "无武装卡"; return false; }

        var armed = new HashSet<string>(target.ArmedValues.Keys, StringComparer.Ordinal);
        var isMuxed = message.IsMultiplexed && message.MultiplexorSignalIndex is { } muxIdx
                      && muxIdx < message.Signals.Count;
        var muxor = isMuxed ? message.Signals[message.MultiplexorSignalIndex!.Value] : null;

        if (muxor is not null)
        {
            if (target.Branch is not { } branch)
            {
                error = "缺少 mux 分支选择";
                return false;
            }
            values[muxor.Name] = branch;
            armed.Remove(muxor.Name);
        }

        // 需要回填 = 不是 muxor、不在 armed、且属于当前分支
        var needsBackfill = message.Signals.Where(s =>
            !s.IsMultiplexor
            && !armed.Contains(s.Name)
            && (!s.IsMultiplexed || s.MultiplexValue == target.Branch)).ToList();

        var key = FrameKeyOf(message, channelId);
        BenchFrameSnapshot snapshot = default;
        var hasBaseline = needsBackfill.Count > 0 && _hub.TryRead(key, out snapshot);

        if (needsBackfill.Count > 0 && !hasBaseline)
        {
            error = "缺少基线帧：报文含未武装信号，且尚未收到 ECU 帧";
            return false;
        }

        if (hasBaseline)
        {
            baseline = snapshot.Data;
            // 判定与解码用同一份原始载荷（CanDecode 保证信号位落在其内），
            // 不给 Decode 传补零后的 buffer，避免两条路径口径分裂。

            if (muxor is not null)
            {
                if (!CanDecode(muxor, snapshot.Data.Span))
                {
                    error = "muxor 无法从基线帧解码";
                    return false;
                }
                var baseBranch = (ushort)SignalDecoder.DecodeRaw(snapshot.Data.Span, muxor);
                if (target.Branch != baseBranch && needsBackfill.Any(s => s.IsMultiplexed && s.MultiplexValue == target.Branch))
                {
                    error = $"分支 {target.Branch} 缺少基线值：请武装该分支全部信号";
                    return false;
                }
            }

            foreach (var signal in needsBackfill)
            {
                if (!CanDecode(signal, snapshot.Data.Span))
                {
                    error = $"基线帧过短：信号 {signal.Name} 无法从基线帧解码";
                    return false;
                }
                var decoded = SignalDecoder.Decode(snapshot.Data.Span, signal);
                if (decoded < signal.Min || decoded > signal.Max)
                {
                    error = $"基线信号 {signal.Name} 的值 {decoded} 超出 DBC 范围 [{signal.Min}, {signal.Max}]";
                    return false;
                }
                values[signal.Name] = decoded;
            }
        }

        // 武装卡优先于基线；但 muxor 例外——组级分支选择永远赢，不让卡的旧值改分支。
        foreach (var (name, value) in target.ArmedValues)
        {
            if (muxor is not null && name == muxor.Name) continue;
            values[name] = value;
        }
        return true;
    }

    /// <summary>
    /// 逐位回填：<see cref="DbcEncodeService.Encode"/> 总是从全 0 起算，只有
    /// 本次实际写入的武装信号位（以及 muxor）是「有意覆盖」；其余位（回填信号、
    /// 保留位、报文里没有 DBC 信号的字节）一律从基线逐位复制。
    /// 回填信号不按 Encode 的结果走：Decode → Encode 不保证位级恒等
    /// （64 位有符号信号的掩码、Float/Scale 往返都可能改位），基线原样复制才安全。
    /// </summary>
    private static void PreserveBaselineBits(
        Message message, BenchSendTarget target,
        ReadOnlySpan<byte> baseline, byte[] payload)
    {
        if (baseline.IsEmpty) return;

        var muxorName = message.IsMultiplexed && message.MultiplexorSignalIndex is { } muxIdx
                        && muxIdx < message.Signals.Count
            ? message.Signals[muxIdx].Name
            : null;

        // 只标「武装信号 + muxor」本轮真正写入的位。分支不同的 muxed 信号 Encode 会跳过。
        var covered = new bool[payload.Length * 8];
        foreach (var signal in message.Signals)
        {
            var written = target.ArmedValues.ContainsKey(signal.Name)
                          || (muxorName is not null && signal.Name == muxorName);
            if (!written) continue;
            if (signal.IsMultiplexed && signal.MultiplexValue is { } sigMux
                && target.Branch is { } curMux && sigMux != curMux) continue;

            for (var i = 0; i < signal.Length; i++)
            {
                var absBit = signal.StartBit + i;
                var byteIdx = absBit / 8;
                if (byteIdx >= payload.Length) break;
                // 与 SignalDecoder 的位映射一致：BE 信号在字节内是 MSB 起算。
                var bitInByte = signal.Order == ByteOrder.LittleEndian ? absBit % 8 : 7 - (absBit % 8);
                covered[byteIdx * 8 + bitInByte] = true;
            }
        }

        var limit = Math.Min(baseline.Length, payload.Length);
        for (var byteIdx = 0; byteIdx < limit; byteIdx++)
        {
            for (var bitInByte = 0; bitInByte < 8; bitInByte++)
            {
                if (covered[byteIdx * 8 + bitInByte]) continue;
                var mask = (byte)(1 << bitInByte);
                if ((baseline[byteIdx] & mask) != 0) payload[byteIdx] |= mask;
                else payload[byteIdx] &= (byte)~mask;
            }
        }
    }

    /// <summary>与 DbcViewModel.LiveFlow.CanDecode 同口径：全部位必须落在原始载荷内。</summary>
    internal static bool CanDecode(Signal signal, ReadOnlySpan<byte> payload)
    {
        if (signal.Length == 0 || signal.Length > 64) return false;
        var lastBit = signal.StartBit + signal.Length - 1;
        return lastBit >> 3 < payload.Length;
    }

    /// <summary>Message.Id 的 bit31 约定 → 帧级键。</summary>
    internal static BenchFrameKey FrameKeyOf(Message message, ChannelId channelId)
    {
        var isExtended = (message.Id & 0x80000000u) != 0u;
        var raw = isExtended ? (message.Id & 0x1FFFFFFFu) : (message.Id & 0x7FFu);
        return new BenchFrameKey(channelId, raw, isExtended);
    }

    /// <summary>VM 在用户改值 / 恢复该组时调用：组错误是粘性的，只能由用户动作清除。</summary>
    public void ClearGroupError(string messageName)
    {
        lock (_gate)
        {
            _groupErrors.Remove(messageName);
            foreach (var key in _signalErrors.Keys.Where(k => k.MessageName == messageName).ToList())
                _signalErrors.Remove(key);
        }
    }

    /// <summary>
    /// 写入组错误（粘性）。只接受当前代号的在跑 tick：Stop→Start 之后仍走到
    /// 错误分支的陈旧 tick 不得把红字盖进新一轮。
    /// </summary>
    internal void RecordGroupError(string messageName, string error, long gen)
    {
        lock (_gate)
        {
            if (!_isRunning || gen != _generation) return;
            _groupErrors[messageName] = error;
        }
    }

    /// <summary>卡片级错误：编号口径与组错误相同（粘性 + 只接受当前代号）。</summary>
    internal void RecordSignalError(BenchSignalKey key, string error, long gen)
    {
        lock (_gate)
        {
            if (!_isRunning || gen != _generation) return;
            _signalErrors[key] = error;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Bench scheduler plan provider threw")]
    private static partial void LogPlanProviderThrew(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "Bench scheduler tick threw")]
    private static partial void LogTickThrew(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bench scheduler target {Message} threw")]
    private static partial void LogTargetThrew(ILogger logger, Exception ex, string message);
}
