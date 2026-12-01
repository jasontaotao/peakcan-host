using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Core.J1939;

namespace PeakCan.Host.App.Services.Trace;

/// <summary>
/// 单个 Trace 实例接收帧批次的契约（子 spec §3.2「扇出契约」）。
/// <para>
/// spec 草案写 <c>ValueTask</c>；实际用 <see cref="Task"/>——<see cref="TraceViewModel.AppendBatchAsync"/>
/// 已是 <c>Task</c>，换 <c>ValueTask</c> 要动 20+ 调用点且零收益（spec 已注明签名可按项目规范调整）。
/// </para>
/// </summary>
public interface ITraceFrameSink
{
    // 参数名与既有的 TraceViewModel.AppendBatchAsync 保持一致（CA1725 要求实现与接口同名）。
    Task AppendBatchAsync(IReadOnlyList<CanFrame> batch);
}

/// <summary>
/// Trace 多实例扇出中枢（子 spec §3.2）。采集流是应用级单例，实例是工作区级的；
/// 本类把一条采集流分发给全部已注册实例。
/// <para>
/// <b>注册/注销与实例生命周期绑定</b>：Hide 不注销，Remove 才注销（§3.6）。
/// </para>
/// <para>
/// <b>失败隔离</b>：单个实例抛异常只记录并继续广播其余实例——一个坏实例不得中断采集。
/// 这不是吞异常：每次失败都经 <see cref="ILogger"/> 留下记录。
/// </para>
/// </summary>
public sealed partial class TraceInstanceHub
{
    private readonly List<ITraceFrameSink> _sinks = new();
    private readonly List<TraceViewModel> _instances = new();
    private readonly object _gate = new();
    private readonly ILogger<TraceInstanceHub> _logger;
    private Action? _flushDecoded;

    public TraceInstanceHub(ILogger<TraceInstanceHub>? logger = null)
        => _logger = logger ?? NullLogger<TraceInstanceHub>.Instance;

    /// <summary>测试与单实例调用点用：只含一个实例的 hub。</summary>
    public static TraceInstanceHub ForSingle(TraceViewModel vm, ILogger<TraceInstanceHub>? logger = null)
    {
        var hub = new TraceInstanceHub(logger);
        hub.Register(vm);
        return hub;
    }

    /// <summary>当前注册实例的快照（按注册顺序）。</summary>
    public IReadOnlyList<TraceViewModel> Instances
    {
        get { lock (_gate) return _instances.ToArray(); }
    }

    /// <summary>
    /// 解码回填的全局 flush（§3.2「导出 flush 的归属」方案 B）。
    /// <para>
    /// <c>DbcDecodeBackgroundService._pendingDecoded</c> 按 <see cref="TraceEntry"/> 引用全局存放，
    /// 与实例无关；一次 flush 覆盖全部实例的 pending，因此不需要每实例独立委托。
    /// </para>
    /// </summary>
    public void SetDecodedFlush(Action flush)
        => _flushDecoded = flush ?? throw new ArgumentNullException(nameof(flush));

    public void Register(TraceViewModel vm)
    {
        ArgumentNullException.ThrowIfNull(vm);
        RegisterSink(vm);
        lock (_gate)
        {
            if (_instances.Contains(vm)) return;
            _instances.Add(vm);
        }
        // 导出前 flush 是全局的：每个实例都指向同一个缓冲。
        vm.FlushDecodedBeforeExport = () => _flushDecoded?.Invoke();
    }

    /// <summary>
    /// 只登记帧接收端。生产走 <see cref="Register"/>；测试替身直接用它。
    /// <c>internal</c> 而非 <c>public</c>：这是接缝，不是产品 API。
    /// </summary>
    internal void RegisterSink(ITraceFrameSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        lock (_gate)
        {
            if (!_sinks.Contains(sink)) _sinks.Add(sink);
        }
    }

    public void Unregister(TraceViewModel vm)
    {
        lock (_gate)
        {
            _instances.Remove(vm);
            _sinks.Remove(vm);
        }
    }

    /// <summary>把一批帧分发给全部实例。单个实例抛异常只记录，不中断其余。</summary>
    public async Task AppendBatchAsync(IReadOnlyList<CanFrame> frames)
    {
        ITraceFrameSink[] sinks;
        lock (_gate) sinks = _sinks.ToArray();

        foreach (var sink in sinks)
        {
            try
            {
                await sink.AppendBatchAsync(frames).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogFanOutFailed(_logger, ex);
            }
        }
    }

    /// <summary>
    /// 解码一次、分发多次（§3.2）：对每个实例的 pending 表各出列一行，交给
    /// <paramref name="onCompleted"/>。解码文本由调用方算好一次后复用，不重复解码。
    /// </summary>
    public void CompletePendingForAll(TraceEntryKey key, Action<TraceEntry> onCompleted)
    {
        ArgumentNullException.ThrowIfNull(onCompleted);
        TraceViewModel[] instances;
        lock (_gate) instances = _instances.ToArray();

        foreach (var vm in instances)
        {
            if (vm.TryCompletePending(key, out var entry) && entry is not null)
                onCompleted(entry);
        }
    }

    /// <summary>J1939 会话事件分发给全部实例。单个实例抛异常只记录。</summary>
    public void AddJ1939SessionEvents(IReadOnlyList<J1939SessionEvent> batch)
    {
        TraceViewModel[] instances;
        lock (_gate) instances = _instances.ToArray();

        foreach (var vm in instances)
        {
            try
            {
                vm.AddJ1939SessionEvents(batch);
            }
            catch (Exception ex)
            {
                LogFanOutFailed(_logger, ex);
            }
        }
    }

    [LoggerMessage(EventId = 9401, Level = LogLevel.Error,
        Message = "Trace fan-out to one instance failed; remaining instances continue")]
    private static partial void LogFanOutFailed(ILogger logger, Exception ex);
}
