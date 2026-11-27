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
    private readonly Dictionary<string, string> _groupErrors = new(StringComparer.Ordinal);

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
                    new Dictionary<string, string>(_groupErrors, StringComparer.Ordinal));
            }
        }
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
        }
    }

    public void Stop(BenchStopReason reason)
    {
        lock (_gate) { StopInner(reason); }
    }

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
                    RecordGroupError(target.Message.Name, error);
                return;
            }

            ExecuteTick(plan, gen);
        }
        catch (Exception ex)
        {
            LogTickThrew(_logger, ex);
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

    /// <summary>本任务先只做「全武装」路径；基线回填在 Task 8 填入。</summary>
    private void ExecuteTick(BenchSendPlan plan, long gen)
    {
        foreach (var target in plan.Targets)
        {
            lock (_gate)
            {
                // 逐个目标发送前再核代号：Stop/重启后不得继续把帧推上总线。
                if (!_isRunning || gen != _generation) return;
            }
            if (target.ArmedValues.Count == 0) continue;
            SendTarget(plan.ChannelId, target, gen);
        }
    }

    private void SendTarget(ChannelId channelId, BenchSendTarget target, long gen)
    {
        try
        {
            var values = BuildValues(target);
            var payload = _encoder.Encode(target.Message, values);
            var frame = DbcFrameFactory.Create(target.Message, payload, channelId);
            var result = _sendService.SendAsync(frame).AsTask().GetAwaiter().GetResult();
            lock (_gate)
            {
                // 陈旧 tick 的发送结果不得计入新一轮的计数/时间戳。
                if (!_isRunning || gen != _generation) return;
                if (result.IsSuccess) _successCount++;
                else _failureCount++;
                _lastSendTick = _now();
            }
        }
        catch (DbcSignalEncodeException ex)
        {
            RecordGroupError(target.Message.Name, ex.Message);
        }
        catch (Exception ex)
        {
            RecordGroupError(target.Message.Name, ex.Message);
            LogTargetThrew(_logger, ex, target.Message.Name);
        }
    }

    /// <summary>Task 8 会替换成基线回填；本任务先返回武装值。</summary>
    private Dictionary<string, double> BuildValues(BenchSendTarget target)
        => new(target.ArmedValues, StringComparer.Ordinal);

    private void RecordGroupError(string messageName, string error)
    {
        lock (_gate) { _groupErrors[messageName] = error; }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Bench scheduler plan provider threw")]
    private static partial void LogPlanProviderThrew(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "Bench scheduler tick threw")]
    private static partial void LogTickThrew(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bench scheduler target {Message} threw")]
    private static partial void LogTargetThrew(ILogger logger, Exception ex, string message);
}
