using PeakCan.Host.App.ViewModels.Bench;
using PeakCan.Host.App.ViewModels.Xcp;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// 壳编排与视图目录装配所需的领域 ViewModel 集合。
/// <para>
/// 生产路径由组合根经 DI 注入同一批单例；壳、控制器与测试目录都通过本对象
/// 访问领域状态，不再从 <see cref="AppShellViewModel"/> 透传投影属性。
/// </para>
/// </summary>
public sealed class ShellDomainViewModels
{
    public ShellDomainViewModels(
        TraceViewModel trace,
        DbcViewModel dbc,
        ReplayViewModel replay,
        ScriptViewModel script,
        TransmitViewModel transmit,
        SignalViewModel signal,
        StatsViewModel stats,
        HilViewModel hil,
        EcuScriptEditorViewModel ecuEditor,
        BenchPanelViewModel? bench = null,
        XcpViewModel? xcp = null)
    {
        Trace = trace ?? throw new ArgumentNullException(nameof(trace));
        Dbc = dbc ?? throw new ArgumentNullException(nameof(dbc));
        Replay = replay ?? throw new ArgumentNullException(nameof(replay));
        Script = script ?? throw new ArgumentNullException(nameof(script));
        Transmit = transmit ?? throw new ArgumentNullException(nameof(transmit));
        Signal = signal ?? throw new ArgumentNullException(nameof(signal));
        Stats = stats ?? throw new ArgumentNullException(nameof(stats));
        Hil = hil ?? throw new ArgumentNullException(nameof(hil));
        EcuEditor = ecuEditor ?? throw new ArgumentNullException(nameof(ecuEditor));
        Bench = bench;
        Xcp = xcp;
    }

    public TraceViewModel Trace { get; }
    public DbcViewModel Dbc { get; }
    public ReplayViewModel Replay { get; }
    public ScriptViewModel Script { get; }
    public TransmitViewModel Transmit { get; }
    public SignalViewModel Signal { get; }
    public StatsViewModel Stats { get; }
    public HilViewModel Hil { get; }
    public EcuScriptEditorViewModel EcuEditor { get; }
    public BenchPanelViewModel? Bench { get; }
    public XcpViewModel? Xcp { get; }
}
