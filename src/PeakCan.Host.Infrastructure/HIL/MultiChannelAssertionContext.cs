using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL.Contracts;
using PeakCan.Host.Core.HIL.Contracts;

namespace PeakCan.Host.Infrastructure.HIL;

/// <summary>
/// Multi-channel assertion context. Holds a dictionary of SingleChannelContext
/// keyed by logical channel name. Routes IAssertionContext/IHasFrameSink calls
/// by channelName: null/empty → default channel; specific name → matching channel.
///
/// Sink fan-out：SetFrameSink(null, sink) 将所有通道的帧写入同一 sink（合并 .asc）；
/// SetFrameSink("bus-a", sink) 只挂载到 bus-a。
/// </summary>
internal sealed class MultiChannelAssertionContext : IAssertionContext, IFaultInjectionContext, IHasFrameSink, IHasRecentFrames, IStepVariableStore,
    PeakCan.Host.Core.HIL.Contracts.ISecOcStatsSource, PeakCan.Host.Core.HIL.Contracts.IPerCaseReset, IDisposable
{
    private readonly IReadOnlyDictionary<string, SingleChannelContext> _channels;
    private readonly string _defaultChannelName;
    // 全局故障 ID → 句柄表：跨通道路由的句柄在此统一登记，一次 ClearFaults(id) 全部释放
    private readonly ConcurrentDictionary<string, List<IDisposable>> _faultHandles = new(StringComparer.Ordinal);

    /// <summary>默认通道名（第一个注册的，或由 ctor 指定）。</summary>
    public string DefaultChannelName => _defaultChannelName;

    /// <summary>所有通道名列表。</summary>
    public IEnumerable<string> ChannelNames => _channels.Keys;

    /// <summary>通道数。</summary>
    public int ChannelCount => _channels.Count;

    /// <summary>按名取底层 SingleChannelContext（internal，供测试验证默认通道与 DI singleton 共享实例）。</summary>
    internal SingleChannelContext GetChannel(string name)
        => _channels.TryGetValue(name, out var c) ? c : throw new KeyNotFoundException(name);

    /// <param name="channels">通道字典（key = 逻辑通道名，value = SingleChannelContext）。</param>
    /// <param name="defaultChannelName">默认通道名。null 或用第一个注册的通道。</param>
    /// <exception cref="ArgumentException">channels 为空或 defaultChannelName 不在字典中。</exception>
    public MultiChannelAssertionContext(
        IReadOnlyDictionary<string, SingleChannelContext> channels,
        string? defaultChannelName = null)
    {
        if (channels is null || channels.Count == 0)
            throw new ArgumentException("Must provide at least one channel.", nameof(channels));

        _channels = channels;

        // 默认通道：如果未指定或用第一个
        _defaultChannelName = defaultChannelName ?? channels.Keys.First();
        if (!_channels.ContainsKey(_defaultChannelName))
            throw new ArgumentException(
                $"Default channel name '{defaultChannelName}' not found in channels dictionary.",
                nameof(defaultChannelName));
    }

    // ── IAssertionContext ──

    /// <summary>按通道名订阅解码帧流。null = 默认通道。</summary>
    public IDisposable SubscribeDecodedFrames(Action<DecodedFrame> onFrame)
        => ResolveChannel(null).SubscribeDecodedFrames(onFrame);

    /// <summary>按通道名订阅（显式实现 override DIM 默认）。channelName null/空 = 默认通道。</summary>
    public IDisposable SubscribeDecodedFrames(string? channelName, Action<DecodedFrame> onFrame)
        => ResolveChannel(channelName).SubscribeDecodedFrames(onFrame);

    public double? GetSignalValue(string signalName, int maxAgeMs = 5000)
        => ResolveChannel(null).GetSignalValue(signalName, maxAgeMs);

    /// <summary>按通道名取信号快照（显式实现 override DIM 默认）。channelName null/空 = 默认通道；未知名 -> KeyNotFoundException。</summary>
    public double? GetSignalValue(string? channelName, string signalName, int maxAgeMs = 5000)
        => ResolveChannel(channelName).GetSignalValue(signalName, maxAgeMs);

    public double CurrentTimestamp => ResolveChannel(null).CurrentTimestamp;

    /// <summary>按通道名发送帧。channelName null/空 = 默认通道。</summary>
    public ValueTask<Result<Unit>> SendFrameAsync(CanFrame frame, CancellationToken ct)
        => ResolveChannel(null).SendFrameAsync(frame, ct);

    /// <summary>按通道名发送（显式实现 override DIM 默认）。channelName null/空 = 默认通道。</summary>
    /// <para>内填 ChannelId：转发前用 ResolveChannelId 把 frame.Channel 设为该通道的物理 ChannelId，
    /// 这样 executor 无需 cast ctx，case log/报告拿到的帧带正确通道。</para>
    public ValueTask<Result<Unit>> SendFrameAsync(string? channelName, CanFrame frame, CancellationToken ct)
    {
        try
        {
            var ctx = ResolveChannel(channelName);
            // Fill ChannelId from the resolved channel before forwarding.
            var filled = frame with { Channel = ctx.ChannelId };
            return ctx.SendFrameAsync(channelName, filled, ct);
        }
        catch (KeyNotFoundException)
        {
            return ValueTask.FromResult(Result<Unit>.Fail(ErrorCode.NotFound,
                $"Channel '{channelName}' not found. Available: {string.Join(", ", _channels.Keys)}"));
        }
    }

    public IReadOnlyList<DecodedFrame> GetRecentDecodedFrames()
        => ResolveChannel(null).GetRecentDecodedFrames();

    /// <summary>按通道名查最近解码帧。</summary>
    public IReadOnlyList<DecodedFrame> GetRecentDecodedFrames(string? channelName)
        => ResolveChannel(channelName).GetRecentDecodedFrames(channelName);

    // ── IHasFrameSink ──

    /// <summary>挂载 sink 到默认通道。</summary>
    public void SetFrameSink(IHilFrameSink? sink)
        => SetFrameSink(null, sink);

    /// <summary>
    /// 按通道名挂载/摘除 sink。
    /// channelName null/空 → 挂载到所有通道（fan-out，合并 .asc）。
    /// channelName 非空 → 只挂载到指定通道。
    /// </summary>
    public void SetFrameSink(string? channelName, IHilFrameSink? sink)
    {
        if (string.IsNullOrEmpty(channelName))
        {
            // Fan-out: mount sink on all channels (merged .asc)
            foreach (var ctx in _channels.Values)
                ctx.SetFrameSink(sink);
        }
        else
        {
            // Mount on specific channel
            if (_channels.TryGetValue(channelName, out var ctx))
                ctx.SetFrameSink(sink);
        }
    }

    public async Task WaitForFrameDrainAsync(CancellationToken ct = default)
    {
        // 排空所有通道
        foreach (var ctx in _channels.Values)
            await ctx.WaitForFrameDrainAsync(ct).ConfigureAwait(false);
    }

    // ── IHasRecentFrames ──

    public IReadOnlyList<CanFrame> GetRecentFrames()
        => ResolveChannel(null).GetRecentFrames();

    public IReadOnlyList<CanFrame> GetRecentFrames(string? channelName)
        => ResolveChannel(channelName, allowMissing: true)?.GetRecentFrames() ?? [];

    // ── IStepVariableStore ──

    /// <summary>共享步骤变量（跨所有通道）。</summary>
    public IDictionary<string, object> Variables { get; } = new Dictionary<string, object>();

    // 缺口 1b（2026-09-17）：透出默认通道的 SecOC 统计 + per-case 复位——解除
    // channels[] 路径 secoc 表达式不可用限制（TestSuiteEngine L139 要求透出统计者
    // 必须实现 IPerCaseReset，否则 fail-loud）。每通道 SingleChannelContext 已实现二者。

    // ── ISecOcStatsSource / IPerCaseReset ──

    /// <summary>默认通道的 SecOC 统计（secocAccepted/secocRejected 表达式经此解析）。</summary>
    public PeakCan.Host.Core.HIL.Contracts.ISecOcStats? SecOcStats
        => SecOcStatsFor(null);

    /// <summary>
    /// 项 2（2026-09-17）：逐通道路由——按通道名取对应 SingleChannelContext 的 SecOC
    /// 统计；null/空 = 默认通道；未知名 = null（无该通道统计，表达式读零计数）。
    /// </summary>
    public PeakCan.Host.Core.HIL.Contracts.ISecOcStats? SecOcStatsFor(string? channelName)
    {
        var name = string.IsNullOrEmpty(channelName) ? _defaultChannelName : channelName;
        return _channels.TryGetValue(name, out var ctx) ? ctx.SecOcStats : null;
    }

    /// <summary>per-case 复位所有通道的 SecOC 统计（spec Rev7，防跨 case 泄漏）。</summary>
    public void ResetPerCase()
    {
        foreach (var ctx in _channels.Values)
            ctx.ResetPerCase();
    }

    // ── IFaultInjectionContext ──

    /// <summary>按通道名路由发送方向故障；null/空 = 默认通道；未知通道抛 KeyNotFoundException。</summary>
    public IDisposable AddFault(FaultRule fault, string? channelName = null)
        => ResolveChannel(channelName).AddFault(fault);

    /// <summary>按通道名路由接收方向故障；null/空 = 默认通道；未知通道抛 KeyNotFoundException。</summary>
    public IDisposable AddReceiveFault(FaultRule fault, string? channelName = null)
        => ResolveChannel(channelName).AddReceiveFault(fault);

    public void TagFault(string faultId, IDisposable handle)
    {
        var list = _faultHandles.GetOrAdd(faultId, _ => new List<IDisposable>());
        lock (list) list.Add(handle);
    }

    public void ClearFaults(string? faultId = null)
    {
        var failures = new List<Exception>();
        if (faultId is null)
        {
            // 遍历所有子上下文清空注入器规则（各子上下文自身登记的句柄一并释放），
            // 再释放本上下文持有的全部全局 ID 句柄。任一子上下文失败不得中断其余通道/句柄清理。
            foreach (var ctx in _channels.Values)
            {
                try { ctx.ClearFaults(null); }
                catch (Exception ex) { failures.Add(ex); }
            }
            foreach (var key in _faultHandles.Keys.ToList())
            {
                if (_faultHandles.TryRemove(key, out var handles))
                    DisposeFaultHandles(handles, failures);
            }
        }
        else if (_faultHandles.TryRemove(faultId, out var handles))
        {
            DisposeFaultHandles(handles, failures);
        }
        // 全部尝试完毕后上抛：清理失败必须让引擎 fail/abort，不得静默吞掉
        ThrowIfFailures(failures);
    }

    private static void DisposeFaultHandles(List<IDisposable> handles, List<Exception> failures)
    {
        lock (handles)
        {
            foreach (var handle in handles)
            {
                try { handle.Dispose(); }
                catch (Exception ex) { failures.Add(ex); /* 单个句柄失败不阻断其余句柄释放 */ }
            }
            handles.Clear();
        }
    }

    private static void ThrowIfFailures(List<Exception> failures)
    {
        if (failures.Count == 0) return;
        if (failures.Count == 1)
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        throw new AggregateException(failures);
    }

    public ushort? GetStepHandle(string? channelName) => ResolveChannelId(channelName).Handle;

    // ── ResolveChannelId ──

    /// <summary>
    /// 将逻辑通道名映射到底层 ICanChannel 的物理 ChannelId。
    /// 供测试 + SendFrameAsync 内填 frame.Channel 用（executors 不直接调——ChannelId 由 context 内填）。
    /// </summary>
    /// <param name="channelName">逻辑通道名。null/空 = 默认通道。</param>
    /// <returns>对应的 ChannelId；未知通道名返回 ChannelId.None。</returns>
    public ChannelId ResolveChannelId(string? channelName)
    {
        var ctx = ResolveChannel(channelName, allowMissing: true);
        return ctx?.ChannelId ?? ChannelId.None;
    }

    /// <summary>
    /// 连接所有通道（多通道模式，HilRunnerService 调用）。
    /// resolver 按逻辑通道名返回 (BaudRate, Fd)——从 request.HardwareChannels 查。
    /// null BaudRate = 回落到默认（调用方保证）。
    /// </summary>
    public async Task ConnectAllAsync(Func<string, (BaudRate? Baud, bool Fd)> resolver, CancellationToken ct)
    {
        // Review HIGH-1: 逐通道连接结果不再丢弃——失败明细由调用方（HilRunnerService）
        // 检查并显式日志/中断，防多通道首通故障静默降级。
        foreach (var (name, ctx) in _channels)
        {
            var (baud, fd) = resolver(name);
            var result = await ctx.ConnectAsync(baud, fd, ct).ConfigureAwait(false);
            if (!result.IsSuccess)
                Failures.Add(new ChannelConnectFailure(name, result.Error?.Code, result.Error?.Message));
        }
    }

    /// <summary>最近一次 ConnectAllAsync 的连接失败明细（review HIGH-1 供诊断）。</summary>
    public List<ChannelConnectFailure> Failures { get; } = new();

    /// <summary>单通道连接失败记录。</summary>
    public sealed record ChannelConnectFailure(string ChannelName, ErrorCode? ErrorCode, string? ErrorMessage);

    /// <summary>
    /// 断开所有通道（多通道模式，HilRunnerService finally 调用）。
    /// Bug-1：PeakCanChannel 只实现 IAsyncDisposable，MS DI 同步 Dispose 不触发 DisposeAsync，
    /// 且 SingleChannelContext.Dispose 只 cancel ConsumerLoop 不调 _channel.DisconnectAsync。
    /// 故 HilRunnerService 必须显式调本方法，遍历所有通道 DisconnectAsync（Uninitialize PCAN handle + 停读循环）。
    /// DisconnectAsync 幂等（PeakCanChannel _gate 二次返 null），首通道不会与单通道路径双重。
    /// </summary>
    public async Task DisconnectAllAsync(CancellationToken ct)
    {
        foreach (var ctx in _channels.Values)
            await ctx.DisconnectAsync(ct).ConfigureAwait(false);
    }

    // ── IDisposable ──

    public void Dispose()
    {
        foreach (var ctx in _channels.Values)
            ctx.Dispose();
    }

    // ── Internal ──

    /// <summary>
    /// 解析 channelName 到对应的 SingleChannelContext。
    /// null/空 → 默认通道。
    /// 未知通道名 → 抛出（或 allowMissing 时返回 null）。
    /// </summary>
    private SingleChannelContext ResolveChannel(string? channelName, bool allowMissing = false)
    {
        if (string.IsNullOrEmpty(channelName))
            channelName = _defaultChannelName;

        if (_channels.TryGetValue(channelName, out var ctx))
            return ctx;

        if (allowMissing)
            return null!;

        throw new KeyNotFoundException(
            $"Channel name '{channelName}' not found. Available: {string.Join(", ", _channels.Keys)}");
    }
}
