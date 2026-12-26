using PeakCan.Host.App.Services.SecOc;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Services.Trace;

/// <summary>
/// 按实例 ID 造 <see cref="TraceViewModel"/>（子 spec §3.2「DI 单例」与 §3.3「工厂签名」）。
/// <para>
/// <b>第一个实例复用 AppShell 注入的主 VM</b>（ID 就是 <c>"trace"</c>）——停靠快照、
/// 入口基线与既有测试都依赖它，且 §5.3 要求移动/重建不得换 VM 实例。
/// 其余实例各建一份，并<b>自动注册进 <see cref="TraceInstanceHub"/></b>：漏注册的失败形态是
/// 「界面正常打开、表格永远空」，没有异常可抓，只能靠这条注册保证。
/// </para>
/// </summary>
public sealed class TraceInstanceFactory
{
    private readonly DbcService? _dbc;
    private readonly SecOcBadgeJoiner? _secOcJoiner;
    private readonly TraceInstanceHub _hub;
    private readonly TraceViewModel _primary;
    private readonly bool _primaryOnly;
    private readonly IChannelLabelResolver? _channelLabels;

    public TraceInstanceFactory(
        DbcService dbc, SecOcBadgeJoiner? secOcJoiner, TraceInstanceHub hub, TraceViewModel primary,
        IChannelLabelResolver? channelLabels = null)
    {
        _dbc = dbc ?? throw new ArgumentNullException(nameof(dbc));
        _hub = hub ?? throw new ArgumentNullException(nameof(hub));
        _primary = primary ?? throw new ArgumentNullException(nameof(primary));
        _secOcJoiner = secOcJoiner;
        _channelLabels = channelLabels;
    }

    /// <summary>退化构造：只服务主实例，申请第二个实例直接抛错。</summary>
    private TraceInstanceFactory(TraceViewModel primary)
    {
        _primary = primary ?? throw new ArgumentNullException(nameof(primary));
        _hub = new TraceInstanceHub();
        _primaryOnly = true;
    }

    /// <summary>
    /// 只支持主实例的退化工厂：给不测多实例的既有调用点用（测试目录装配 <c>TestViewCatalog.Build(shell)</c>）。
    /// 申请 <c>trace#2</c> 时**显式抛错**，不静默返回主实例——那会让两个视图共享一个行缓冲，
    /// 而界面看起来完全正常（假多实例，与总 spec §5.1 的 A2 缺陷同类）。
    /// </summary>
    public static TraceInstanceFactory PrimaryOnly(TraceViewModel primary) => new(primary);

    public TraceViewModel Create(string instanceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        if (string.Equals(instanceId, "trace", StringComparison.Ordinal))
        {
            // 主实例可能是「移除过、又打开」的那份：移除时 hub.Unregister 过它，
            // 不重新注册就会「视图正常打开、表格永远不再收帧」，且没有任何异常可抓。
            // Register 对已注册的实例是幂等的（内部 Contains 判重）。
            _hub.Register(_primary);
            return _primary;
        }

        // 退化工厂只有主实例：申请第二个必须显式失败，不得静默共享主实例的缓冲。
        if (_primaryOnly)
            throw new InvalidOperationException(
                $"instance '{instanceId}' requested from a primary-only trace factory; " +
                "多实例要求注入完整的 TraceInstanceFactory（子 spec §3.2）");

        var vm = new TraceViewModel(_dbc, _channelLabels);
        // 主实例在 DI 工厂里赋 resolver；新实例若漏这一步，整表显示「离线不验」。
        if (_secOcJoiner is not null) vm.SecOcBadgeResolver = _secOcJoiner.Join;
        _hub.Register(vm);
        return vm;
    }
}
