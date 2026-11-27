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
        if (period <= TimeSpan.Zero || period > TimeSpan.FromSeconds(60))
            throw new ArgumentOutOfRangeException(nameof(period), period, "周期必须在 1..60000 ms。");

        lock (_gate)
        {
            StopInner(BenchStopReason.Manual);
            _channelId = _sendService.ActiveChannel?.Id;
            _isRunning = true;
            _stopReason = null;
            _successCount = 0;
            _failureCount = 0;
            _timer = _timerFactory.CreateCyclicTimer(
                state => OnTick(planProvider), null, period);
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
        _stopReason = reason;
        _timer?.Dispose();
        _timer = null;
    }

    /// <summary>timer 线程。捕获一切异常：定时器回调里冒泡会杀进程。</summary>
    private void OnTick(Func<BenchSendPlan?> planProvider)
    {
        try
        {
            BenchSendPlan? plan;
            try { plan = planProvider(); }
            catch (Exception ex)
            {
                LogPlanProviderThrew(_logger, ex);
                return;
            }

            if (!CheckChannel()) return;
            if (plan is null) return;

            ExecuteTick(plan);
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
    private void ExecuteTick(BenchSendPlan plan)
    {
        foreach (var target in plan.Targets)
        {
            if (target.ArmedValues.Count == 0) continue;
            SendTarget(plan.ChannelId, target);
        }
    }

    private void SendTarget(ChannelId channelId, BenchSendTarget target)
    {
        try
        {
            var values = BuildValues(target);
            var payload = _encoder.Encode(target.Message, values);
            var frame = DbcFrameFactory.Create(target.Message, payload, channelId);
            var result = _sendService.SendAsync(frame).AsTask().GetAwaiter().GetResult();
            lock (_gate)
            {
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
