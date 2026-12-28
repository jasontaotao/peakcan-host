using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using PeakCan.Host.App.Composition;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.SecOc;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Services.HilPanel;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.Views;
using PeakCan.Host.App.Views.HIL;
using PeakCan.Host.App.ViewModels.HIL;
using PeakCan.Host.App.ViewModels.Bench;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.ViewModels.Xcp;
using PeakCan.Host.App.Windows;
using PeakCan.HIL.Core;
using PeakCan.Host.Core.Devices;
using PeakCan.Host.Infrastructure.Channel;
using PeakCan.Host.Infrastructure.Statistics;
using PeakCan.Host.Core;
using PeakCan.Host.Infrastructure.Cli;
using PeakCan.Security.Keystore;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// Top-level shell view model: status bar, channel-probe / connect toolbar,
/// the Open-DBC menu command, and the per-tab view cache that drives the
/// <c>MainArea</c> <see cref="System.Windows.Controls.ContentControl"/>.
/// <para>
/// <b>View caching (Task 15):</b> the three tab views (<see cref="TraceView"/>,
/// <see cref="DbcView"/>, <see cref="SendView"/>) are instantiated once in
/// the constructor and swapped via <see cref="CurrentView"/>. Reusing the
/// view instances preserves DataGrid virtualization state across switches
/// (scroll position, selection) and avoids paying the DataGrid layout cost
/// on every menu click. Each view's <c>DataContext</c> is bound at
/// construction time so XAML bindings resolve without any per-click
/// DataContext plumbing.
/// </para>
/// <para>
/// <b>Hardware probe (MVP):</b> per the inline amendment, this class
/// hard-codes handle <c>0x51</c> (PCAN-USB FD first channel) and probes
/// it with <c>PCANBasic.Initialize</c>. A non-error status means the
/// channel is reachable and <see cref="ConnectCommand"/> is enabled.
/// Full multi-channel enumeration is v1.1.
/// </para>
/// <para>
/// <b>Thread-safety:</b> <see cref="ConnectAsync"/> captures the WPF
/// <c>DispatcherSynchronizationContext</c> at the await site via
/// <c>ConfigureAwait(true)</c>; the property setters below it run on the
/// UI thread because the await resumed there. CommunityToolkit.Mvvm's
/// generated <c>SetProperty</c> itself does NOT marshal — it just fires
/// <c>PropertyChanged</c>. The dispatcher affinity comes from the captured
/// context, not from the source generator.
/// </para>
/// </summary>
public sealed partial class AppShellViewModel : ObservableObject, IConnectSettingsSink
{
    /// <summary>
    /// P1-4: default channel handle — the first enumerated channel, else the
    /// first device provider's default, else 0 (no hardware detected).
    /// Previously hard-coded to 0x51 (PEAK first handle); updated to be
    /// provider-agnostic so non-PEAK boxes supply their own.
    /// </summary>
    private ushort DefaultHandle
    {
        get
        {
            if (AvailableChannels.Count > 0)
            {
                return AvailableChannels[0].Handle;
            }
            // 遍历所有 provider，取第一个非零的默认 handle。
            // 0 表示"该厂商无设备"，不能因为排在前面就短路掉后面的厂商。
            foreach (var provider in _deviceProviders)
            {
                foreach (var device in provider.EnumerateDevices())
                {
                    if (device.DefaultHandle != 0)
                        return device.DefaultHandle;
                }
            }
            return 0; // 无可用硬件
        }
    }

    /// <summary>
    /// 窗口标题，含语义版本号。
    /// <para>
    /// 只显示 <see cref="AppVersion.Semantic"/>（x.y.z）：SDK 自动追加的
    /// <c>+&lt;commit sha&gt;</c> 是源码归属信息，摆在标题上没人认得，
    /// 看起来只会像版本号坏了。
    /// </para>
    /// </summary>
    public string WindowTitle { get; } = $"PeakCan Host v{AppVersion.Semantic}";

    /// <summary>Classic CAN 预设列表（125 / 250 / 500 / 1000 kbps）。</summary>
    public static readonly IReadOnlyList<BaudRate> ClassicBaudRates =
        new[] { BaudRate.Can125kbps, BaudRate.Can250kbps, BaudRate.Can500kbps, BaudRate.Can1Mbps };

    /// <summary>CAN FD 预设列表（1 / 2 / 5 Mbps data phase）。</summary>
    public static readonly IReadOnlyList<BaudRate> FdBaudRates =
        new[] { BaudRate.CanFd1Mbps, BaudRate.CanFd2Mbps, BaudRate.CanFd5Mbps };

    private readonly ILogger<AppShellViewModel> _logger;
    private readonly IChannelProbe _channelProbe;
    private readonly IChannelEnumerator? _channelEnumerator;
    // P2-1 真拆类（2026-09-06）：连接生命周期（connect/disconnect 循环、
    // 路由注册、SendService 接线、波特率接线、行集合）移交给
    // ChannelConnectionCoordinator；本类保留工具栏 UI（探测/枚举/文本/命令）。
    private readonly ChannelConnectionCoordinator _coordinator;

    // 2b：会话标识。由 AppShell 在接线时回填；为 null 表示未接线（单元测试路径）。
    private Workspace.Context.EvidenceSourceIdProvider? _evidenceSourceId;

    /// <summary>
    /// 2b：由组合根回填会话标识来源。
    /// <para>
    /// <paramref name="onSessionEnded"/> 在会话结束时带着<b>旧 sourceId</b> 调用，
    /// 组合根用它把该源的全部证据标成 unresolved（§7.1 源卸载语义）。
    /// VM 不认识 <c>WorkspaceContext</c>，所以走回调而不是直接引用。
    /// </para>
    /// </summary>
    internal void AttachEvidenceSourceIdProvider(
        Workspace.Context.EvidenceSourceIdProvider provider,
        Action<string>? onSessionEnded = null)
    {
        _evidenceSourceId = provider;
        _onSessionEnded = onSessionEnded;
    }

    private Action<string>? _onSessionEnded;

    /// <summary>
    /// 2b：连接成功起新会话，断开结束。
    /// <para>
    /// 会话结束时<b>必须把旧 sourceId 报给组合根</b>——只把 <c>Current</c> 置空，
    /// 旧证据仍然带着那个 id 挂在 <c>SelectedEvidence</c> 上，却查不出「已失效」。
    /// 重连时同样先结束旧会话：多通道连接会再次进这个分支，旧 id 不能悄悄丢掉。
    /// </para>
    /// </summary>
    /// <summary>
    /// 测试接缝：直接驱动会话起停，不必走真实连接（后者依赖 PEAK 硬件）。
    /// 生产路径由 <see cref="UpdateEvidenceSession"/> 在连接/断开时调用。
    /// </summary>
    internal void UpdateEvidenceSessionForTest(bool connected) => UpdateEvidenceSession(connected);

    private void UpdateEvidenceSession(bool connected)
    {
        if (_evidenceSourceId is null) return;

        if (connected)
        {
            // 已有会话时再连通道：先把旧会话结束掉，旧证据进 unresolved。
            if (!string.IsNullOrEmpty(_evidenceSourceId.Current))
                _onSessionEnded?.Invoke(_evidenceSourceId.Current);
            _evidenceSourceId.BeginSession();
            return;
        }

        var ending = _evidenceSourceId.Current;
        _evidenceSourceId.EndSession();
        if (!string.IsNullOrEmpty(ending)) _onSessionEnded?.Invoke(ending);
    }

    private readonly TraceViewModel _traceViewModel;
    private readonly DbcViewModel _dbcViewModel;
    private readonly TransmitViewModel _transmit;
    private readonly SignalViewModel _signalViewModel;
    private readonly StatsViewModel _statsViewModel;
    private readonly ScriptViewModel _scriptViewModel;
    private readonly UdsViewModel _udsViewModel;
    // v3.50.1 PATCH-A: RecordViewModel injected for the AppShell toolbar
    // Recording panel (replaces v3.49 Q2's "Recording inside Trace Viewer
    // Expander" design and v3.50.1 first-draft's "Recording as a tab" —
    // both conflated Recording with a different surface; user wants a
    // public/easy-to-open location shared across all surfaces).
    private readonly RecordViewModel _recordingPanel;
    // v2.1.4 PATCH: Replay tab was orphaned since v1.4.0 MINOR — ReplayViewModel
    // exists (with the full ReplayView UI behind it) but no AppShell-level
    // navigation route reached it. Wiring the VM through DI + ctor is the first
    // half of the fix; AppShell.xaml menu entry is the second half.
    private readonly ReplayViewModel _replayViewModel;
    // v3.x (会话状态剥离 Task 2): Trace 会话打开/保存命令改走
    // ITraceSessionService（会话级状态的唯一归属）。Trace Viewer 窗口的
    // VM 由 _traceViewerFactory 工厂解析——v3.x Task 5 final: VM 已 transient
    // （Task 3 完成），工厂每次打开窗口都拿到新 VM（会话状态已剥离到 singleton
    // service，窗口关闭即丢弃窗口级状态）。
    private readonly ITraceSessionService _traceSessionService;
    private readonly Func<TraceViewerViewModel> _traceViewerFactory;
    // Sprint 3: HIL testing panel VM（P1-2 2026-09-06：恢复 singleton 注册——
    // 依赖环已由 IConnectedChannelsSource 消除，不再需要 transient + setter）
    private readonly HilViewModel _hilViewModel;
    private readonly HilPanelStateStore? _hilPanelStateStore;
    private readonly EcuScriptEditorViewModel _ecuScriptEditorViewModel;
    // P1-2（2026-09-06）: 已连接通道快照源（生产者：本类 publish；消费者 HilViewModel）
    private readonly IConnectedChannelsSource? _connectedChannelsSource;

    /// <summary>当前连接快照 epoch（供实时数据来源版本发布读取）。</summary>
    internal long ConnectedChannelsEpoch => _connectedChannelsSource?.Epoch ?? 0;
    // v3.6.0 MINOR T3: MRU list backing the File ▸ Open Recent menu.
    // Singleton so multiple consumers (AppShell today, future shortcuts)
    // observe the same ordering; persisted to
    // %APPDATA%/PeakCan.Host/recent-sessions.json.
    private readonly RecentSessionsService _recentSessions;
    // v3.6.0 MINOR T3: file-dialog abstraction so the Save/Open Session
    // menu commands can be unit-tested with a fake (no WPF Application
    // needed). Production DI wires the WPF impl.
    private readonly IFileDialogService _fileDialogs;
    // v3.10.0 MINOR T1 (C1): IMessageBoxPrompt seam so the 2
    // missing-.asc modals in OpenSessionAsync / OpenRecentSessionAsync
    // can route through a testable abstraction (no WPF MessageBox.Show
    // at VM layer). Production DI wires the WPF impl.
    private readonly IMessageBoxPrompt _messageBoxPrompt;
    // v1.5.0 MINOR: persistence for SelectedChannel (Channel:SelectedHandle).
    private readonly IConfiguration _configuration;
    // v1.5.0 MINOR: persisted handle from ctor, applied on first EnumerateChannels.
    private ushort? _persistedHandleOnStartup;
    // v1.5.0 MINOR: when EnumerateChannels auto-selects a fallback because
    // the persisted handle did not match any enumerated channel, suppress
    // the subsequent OnSelectedChannelChanged write so we do not clobber
    // the user's original persisted value (e.g. "99" if the hardware no
    // longer matches). Cleared by the next real OnSelectedChannelChanged
    // invocation (which always persists user intent).
    private bool _suppressNextPersist;

    // View instances are created by the TabSpec/dock factories on first
    // activation, so the shell ctor stays STA-free. Secondary windows are
    // cached by WindowHostService (DI singleton).
    // P0-3: remaining secondary windows (Trace Viewer / UDS / ECU Script
    // Editor / HIL) are cached by WindowHostService — MultiFrame was migrated
    // to the workspace in batch 6 and no longer uses this path.
    private readonly WindowHostService _windowHost;
    private readonly IEnumerable<ICanDeviceProvider> _deviceProviders;
    // Task 18：台架面板 VM（DI singleton——卡片/武装/布局跨窗口开关保持）。
    // 可选注入：既有测试构造不传即 null，ShowBenchPanelCommand 安全空转。
    private readonly BenchPanelViewModel? _benchPanelViewModel;

    // Task 18: Nodes tab VM（DI singleton——运行状态跨 tab 切换保持）。可选注入：
    // 既有测试构造（AppShellViewModelTests 等）不传即 null，MainTabs 不追加"节点" tab。
/// <summary>
    /// Task 3 (phase 2 A-3): the multi-channel connection list. Each successful
    /// <see cref="ConnectAsync"/> group appends a <see cref="ChannelConnection"/>;
    /// <see cref="DisconnectAsync"/> clears it. <see cref="IsConnected"/> is
    /// derived from this (any item with a connected channel).
    /// P2-1 真拆类（2026-09-06）：委托至 <c>_coordinator.Connections</c>（同一
    /// 对象身份，DataGrid/测试既有引用不变）；连接循环归属 coordinator。
    /// </summary>
    public ObservableCollection<ChannelConnection> ChannelConnections => _coordinator.Connections;

    /// <summary>
    /// Task 2 (phase 2 A-1): pending multi-channel configs collected by
    /// <see cref="IConnectSettingsSink.ApplyConnections"/>; <see cref="ConnectAsync"/>
    /// (T3) reads this list to drive the best-effort multi-channel connect loop.
    /// Empty before any Apply call; the legacy single-group path (DIM default)
    /// forwards a single-element list here.
    /// </summary>
    private IReadOnlyList<ConnectionConfig> _pendingConfigs = Array.Empty<ConnectionConfig>();

    /// <summary>首次使用时指向实际探测入口，之后显示最近一次通道探测结果。</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    private string _channelList = "在设备设置中选择通道";

    /// <summary>
    /// v0.4.0: detected channels from the last EnumerateChannels call.
    /// Empty before the first probe. The toolbar ComboBox binds to this.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    private IReadOnlyList<ChannelInfo> _availableChannels = Array.Empty<ChannelInfo>();

    /// <summary>
    /// v0.4.0: the channel the user selected from the toolbar ComboBox.
    /// Null before the first probe or if no channels were detected.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    private ChannelInfo? _selectedChannel;

    [ObservableProperty]
    private string _statusMessage = "就绪";

    [ObservableProperty]
    private string _connectionState = "已断开";

    // 缺口 3（2026-09-17）：SecOC 启用状态可见性（工具栏指示）。
    [ObservableProperty]
    private SecOcConfigStatusKind _secOcStatusKind = SecOcConfigStatusKind.NotConfigured;
    [ObservableProperty]
    private string _secOcStatusText = "SecOc: 未启用";
    [ObservableProperty]
    private System.Windows.Media.Brush _secOcStatusBrush = System.Windows.Media.Brushes.Gray;

    /// <summary>
    /// Task 3 (phase 2 A-3): derived — any multi-channel slot holds a connected
    /// channel. Replaces the v1.1 single bool <c>_isConnected</c>; the
    /// <c>[ObservableProperty]</c> source-gen CanExecute chain it carried
    /// (<c>ConnectCommand</c>/<c>DisconnectCommand</c>) + <c>IsDisconnected</c>
    /// is now refreshed manually in <c>NotifyConnectionStateChanged</c> when
    /// ChannelConnections changes（P2-1 真拆类后经 coordinator 的
    /// ConnectionsChanged 事件汇入）(C6 ruling — a computed property has no
    /// setter the source-gen can hook).
    /// </summary>
    public bool IsConnected => ChannelConnections.Any(c => c.State == "已连接");

    /// <summary>
    /// 与 <see cref="IsConnected"/> 相反，供工具栏 CAN FD / 波特率控件的
    /// <c>IsEnabled</c> 绑定——连接状态下禁用，断开后恢复。
    /// </summary>
    public bool IsDisconnected => !IsConnected;

    /// <summary>CAN FD 模式开关。切换时自动将 SelectedBaudRate 重置为对应列表首项。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AvailableBaudRates))]
    private bool _isFd = true;

    /// <summary>当前选中的波特率预设。工具栏 ComboBox 绑定此属性。</summary>
    [ObservableProperty]
    private BaudRate _selectedBaudRate = BaudRate.CanFd1Mbps;

    /// <summary>
    /// The view currently shown in <c>AppShell.xaml</c>'s <c>MainArea</c>.
    /// Switched by the View menu (Trace / DBC / Send) and by the
    /// Open-DBC menu command. The instance is cached — see class doc.
    /// </summary>
    [ObservableProperty]
    private object? _currentView;

    /// <summary>
    /// v3.6.0 MINOR T3: XAML binding source for the File ▸ Open Recent
    /// submenu. Rebuilt from <see cref="RecentSessionsService.Recent"/>
    /// whenever the service raises <see cref="System.ComponentModel.INotifyPropertyChanged.PropertyChanged"/>
    /// (Add / Remove / Clear / LoadAsync). The wrapper record
    /// <see cref="RecentSessionVm"/> carries only the two fields the
    /// menu needs (Label for display, Path as CommandParameter) —
    /// <see cref="RecentSessionDto.SavedAt"/> is consumed only in
    /// tooltip / future UX.
    /// </summary>
    public ObservableCollection<RecentSessionVm> RecentSessionEntries { get; } = new();

    /// <summary>v3.6.0 MINOR T3: lightweight VM-side projection of
    /// <see cref="RecentSessionDto"/> for the Open Recent submenu.
    /// <see cref="Path"/> is the CommandParameter for
    /// <c>OpenRecentSessionCommand</c>; <see cref="Label"/> is the menu
    /// header text. Mirrors the AppShell.xaml
    /// <c>DataTemplate</c> binding contract.</summary>
    public sealed record RecentSessionVm(string Path, string Label);

    /// <summary>根据 IsFd 动态返回可用波特率预设列表。ComboBox ItemsSource 绑定此属性。</summary>
    public IReadOnlyList<BaudRate> AvailableBaudRates => IsFd ? FdBaudRates : ClassicBaudRates;


    /// <summary>Manual-send service for shell-to-send tab wiring (Task 14).
    /// P2-1 真拆类后委托至 coordinator（同一实例）。</summary>
    public SendService SendService => _coordinator.SendService;

    /// <summary>
    /// 刷写进行中的只读投影。主窗口 <c>Closing</c> 用它决定要不要弹
    /// 「退出会中止刷写」的确认（见 <c>AppShell.ShouldCancelExit</c>）；
    /// 这里不另存状态，真源始终是 <see cref="UdsViewModel.Flash"/>。
    /// </summary>
    public bool IsFlashing => _udsViewModel.Flash.IsFlashing;

    /// <summary>
    /// 脚本页是否有未保存的改动。退出确认与刷写一起提示——脚本页现在有真正的
    /// 「保存」了，退出时静默丢弃会和"换文件会问、退出不问"形成矛盾。
    /// </summary>
    public bool HasUnsavedScript => _scriptViewModel.HasUnsavedChanges;

    /// <summary>
    /// 启动时恢复脚本页的持久状态：未保存的草稿 + 「最近打开」列表
    /// （AppShell.OnSourceInitialized 调用）。
    /// </summary>
    internal void RestoreScriptState()
    {
        _scriptViewModel.RefreshRecentScripts();
        _scriptViewModel.RestoreDraft();
    }

    /// <summary>
    /// 退出前把脚本草稿落盘。返回 false = 没写成功（超限或 IO 失败），
    /// 调用方**不能**当成已保存然后放行退出。
    /// </summary>
    internal bool FlushScriptDraft() => _scriptViewModel.PersistDraft();

    /// <summary>
    /// 诊断面板的只读投影，给主窗口状态栏的会话徽章绑定用
    /// （<c>Uds.Session.CurrentSession</c> / <c>Uds.Flash.IsFlashing</c> 等）。
    /// 会话状态是 ECU 侧的真值，关掉 UDS 窗口也不会重置——所以要在主窗口常驻可见。
    /// </summary>
    public UdsViewModel Uds => _udsViewModel;

    // ---- 视图目录装配不再从这里读领域 VM：由组合根经 ShellDomainViewModels 注入。----

    /// <summary>HIL 面板状态的独立持久化（不属于工作区布局）。</summary>
    internal HilPanelStateStore? HilPanelStateStore => _hilPanelStateStore;

    public AppShellViewModel(
        ChannelRouter router,
        ILogger<AppShellViewModel> logger,
        TraceViewModel traceViewModel,
        SendService sendService,
        IChannelProbe channelProbe,
        IChannelFactory channelFactory,
        DbcViewModel dbcViewModel,
        TransmitViewModel transmit,
        SignalViewModel signalViewModel,
        StatsViewModel statsViewModel,
        ScriptViewModel scriptViewModel,
        UdsViewModel udsViewModel,
        // v3.50.1 PATCH-A: RecordViewModel ctor arg added (Recording panel
        // exposed from AppShell toolbar — not a tab, not embedded in any
        // other view; user wanted a public/easy-to-open location).
        RecordViewModel recordingPanel,
        ReplayViewModel replayViewModel,
        // v3.x (会话状态剥离 Task 2): Trace 会话打开走 ITraceSessionService
        // （不再直接持有 TraceViewerViewModel）；开窗由 Func 工厂解析 VM。
        // v3.x Task 5 final: VM 已 transient，工厂每次开窗解析新实例。
        ITraceSessionService traceSessionService,
        Func<TraceViewerViewModel> traceViewerFactory,
        RecentSessionsService recentSessions,
        IFileDialogService fileDialogs,
        // v3.10.0 MINOR T1 (C1): required ctor arg so the 2
        // missing-.asc MessageBox.Show call sites can route through
        // IMessageBoxPrompt — restoring VM unit testability. DI
        // always wires the WPF impl; test sites inject
        // Substitute.For<IMessageBoxPrompt>().
        IMessageBoxPrompt messageBoxPrompt,
        // Sprint 3: HIL testing panel VM (required ctor arg for DI wiring)
        HilViewModel hilViewModel,
        EcuScriptEditorViewModel ecuScriptEditorViewModel,
        IChannelEnumerator? channelEnumerator = null,
        IConfiguration? configuration = null,
        // P1-2: connection-settings device providers (optional — tests build
        // the shell without them; production DI injects all providers).
        IEnumerable<ICanDeviceProvider>? deviceProviders = null,
        // P0-3: window-lifecycle host. DI wires the singleton; the null
        // fallback keeps existing test ctor sites compiling (each test VM
        // then gets its own isolated host instance).
        WindowHostService? windowHost = null,
        // P1-2（2026-09-06）: 已连接通道快照源。连接状态变化时由本类 publish，
        // HilViewModel ctor 注入读取——取代旧 SetConnectedChannelsProvider setter
        // 直连（消除 AppShell⇄HilViewModel 属性注入耦合）。可选参数保持测试
        // 构造点零改动；null 时 HilViewModel 读到空快照（单通道零回归）。
        IConnectedChannelsSource? connectedChannelsSource = null,
        // 2026-09-06 设计层 MEDIUM：连接成功时把所选 BaudRate 预设的标称
        // 波特率喂给统计收集器（总线负载 % 的分母）。可选注入，null 时
        // 收集器保持默认 1 Mbps 口径（与旧行为一致）。
        BusStatisticsCollector? busStats = null,
        // M2.4b（spec §5-D6.7）：SecOC 旁路 verdict 表（DI 注入；测试构造点
        // 缺省 null = 无 SecOC，零回归）。断开时由 coordinator 清空防悬空标注。
        PeakCan.Host.Infrastructure.Channel.SecOc.SecOcVerdictTable? secOcVerdicts = null,
        HilPanelStateStore? hilPanelStateStore = null,
        // SecOC App 接线（2026-09-16 plan）：连接路径 PDU provider + 徽章 joiner。
        // null = 测试构造点/未启用零回归（与 secOcVerdicts 同模式）。
        Func<ushort, IReadOnlyDictionary<uint, PeakCan.Host.Infrastructure.Channel.SecOc.SecOcPduConfig>?>? secOcPduProvider = null,
        PeakCan.Host.App.Services.SecOc.SecOcBadgeJoiner? secOcBadgeJoiner = null,
        // S3-T8（D1）：XCP 主 tab VM。可选注入沿 Nodes tab 先例——既有测试构造
        // 不传即 null，MainTabs 不追加 "XCP" tab（AppShellViewModelTests 既有断言零回归）。
        XcpViewModel? xcpViewModel = null,
        // Task 18：台架面板 VM（独立窗口，DI singleton）。可选注入保持既有测试
        // 构造点零改动；null 时菜单命令安全空转。
        BenchPanelViewModel? benchPanelViewModel = null,
        // 3b：全局测量协调器。可选注入——既有测试构造点不传即 null，命令置灰。
        // 生产组合根必须显式转发（Task 12），否则功能到不了线上且无编译错。
        Services.Measurement.GlobalMeasurementCoordinator? measurementCoordinator = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _traceViewModel = traceViewModel ?? throw new ArgumentNullException(nameof(traceViewModel));
        _channelProbe = channelProbe ?? throw new ArgumentNullException(nameof(channelProbe));
        _dbcViewModel = dbcViewModel ?? throw new ArgumentNullException(nameof(dbcViewModel));
        _transmit = transmit ?? throw new ArgumentNullException(nameof(transmit));
        _signalViewModel = signalViewModel ?? throw new ArgumentNullException(nameof(signalViewModel));
        _statsViewModel = statsViewModel ?? throw new ArgumentNullException(nameof(statsViewModel));
        _scriptViewModel = scriptViewModel ?? throw new ArgumentNullException(nameof(scriptViewModel));
        _udsViewModel = udsViewModel ?? throw new ArgumentNullException(nameof(udsViewModel));
        // v3.50.1 PATCH-A: RecordViewModel field assignment.
        _recordingPanel = recordingPanel ?? throw new ArgumentNullException(nameof(recordingPanel));
        _replayViewModel = replayViewModel ?? throw new ArgumentNullException(nameof(replayViewModel));
        // v3.x (会话状态剥离 Task 2): service 为必填（DI 总是注入）；
        // 工厂必填，窗口打开时才调用（测试传 lazy lambda 即可）。
        _traceSessionService = traceSessionService ?? throw new ArgumentNullException(nameof(traceSessionService));
        _traceViewerFactory = traceViewerFactory ?? throw new ArgumentNullException(nameof(traceViewerFactory));
        // Sprint 3: HIL testing panel VM
        _hilViewModel = hilViewModel ?? throw new ArgumentNullException(nameof(hilViewModel));
        _hilPanelStateStore = hilPanelStateStore;
        _ecuScriptEditorViewModel = ecuScriptEditorViewModel ?? throw new ArgumentNullException(nameof(ecuScriptEditorViewModel));
        // P2-1 真拆类（2026-09-06）：连接生命周期（循环/路由/SendService/
        // 波特率接线）移交 ChannelConnectionCoordinator——必须在 ctor 内
        // PublishConnectedChannels() 之前构造（该方法读 ChannelConnections，
        // 委托至 coordinator.Connections）。行集合同一对象身份，
        // DataGrid/测试既有引用不变。行订阅内置于 coordinator，本类订阅其
        // ConnectionsChanged 统一入口（对应旧 per-slot StateChanged →
        // NotifyConnectionStateChanged 路径，订阅在下方 H1 注释处）。
        _coordinator = new ChannelConnectionCoordinator(
            channelFactory, router, sendService, busStats, OnReadLoopError, logger, secOcVerdicts,
            secOcPduProvider, secOcBadgeJoiner);
        // P1-2（2026-09-06）: 已连接通道快照源（IConnectedChannelsSource）。
        // 本类是生产者：连接状态变化（NotifyConnectionStateChanged 统一入口）时
        // publish 快照，HilViewModel 读 .Current——不再 setter 直连 HilViewModel。
        _connectedChannelsSource = connectedChannelsSource;
        PublishConnectedChannels();
        // ECU 编辑器接线：独立窗口仍可打开/编辑/保存（EcuScriptEditorViewModel 保持原样）
        _hilViewModel.OpenEcuEditorRequested += OnOpenEcuEditorRequested;
        // M5: Recording panel hands the recorded trace to the preview dialog.
        _recordingPanel.TraceToEnvironmentRequested += OnTraceToEnvironmentRequested;
        // v3.6.0 MINOR T3: MRU list + file-dialog wiring. The
        // RecentSessionsService is a singleton; subscribing to its
        // PropertyChanged keeps the AppShell menu in sync with
        // external mutations (e.g. AutoSave pre-populating the list
        // in a future change). Initial LoadAsync is fire-and-forget —
        // the service leaves the list empty until then, matching the
        // pre-load state.
        _recentSessions = recentSessions ?? throw new ArgumentNullException(nameof(recentSessions));
        _recentSessions.PropertyChanged += (_, __) => RefreshRecentEntries();
        _fileDialogs = fileDialogs ?? throw new ArgumentNullException(nameof(fileDialogs));
        // v3.10.0 MINOR T1 (C1): route the missing-.asc information
        // modals through the existing IMessageBoxPrompt seam so the
        // VM remains unit-testable (no WPF MessageBox.Show at VM
        // layer). The IFileDialogService parameter above follows the
        // same pattern — both are owner-bound modal abstractions.
        _messageBoxPrompt = messageBoxPrompt ?? throw new ArgumentNullException(nameof(messageBoxPrompt));
        // v3.6.0 MINOR T3: load the persisted MRU list at startup so
        // the File ▸ Open Recent submenu is populated. Fire-and-forget
        // — the service never throws on load (corrupt → empty list)
        // and the menu can render an empty Recent without a UX bug.
        // The PropertyChanged subscription above handles the rebuild
        // when LoadAsync raises the change notification synchronously;
        // no explicit ContinueWith needed (T3 review M1/M2 fix).
        _ = _recentSessions.LoadAsync(CancellationToken.None);
        // v0.4.0: optional multi-channel enumerator. When null, the
        // single-channel probe path (IChannelProbe) is used instead.
        _channelEnumerator = channelEnumerator;
        // P0-3: window lifecycle host (DI singleton in production; isolated
        // per-instance in tests via the null fallback).
        _windowHost = windowHost ?? new WindowHostService();
        // P1-2: device providers for the connection-settings panel.
        _deviceProviders = deviceProviders ?? Array.Empty<ICanDeviceProvider>();
        _benchPanelViewModel = benchPanelViewModel;
        // XCP 是否出现由注入与否决定，MainTabs 追加逻辑直接读构造参数。
        // Task 18: Nodes tab VM（null 安全——测试构造不传即不追加 tab）。
        // v1.5.0 MINOR: persist SelectedHandle across app restarts.
        // Configuration is optional for backwards compatibility with
        // existing test fixtures that build the VM without DI. The
        // fallback uses an in-memory provider so the indexer setter is
        // a no-op rather than throwing on an unregistered root.
        _configuration = configuration ?? new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();
        // Defer handle restoration to first EnumerateChannels call: the
        // persisted handle can only resolve against an enumerated
        // AvailableChannels list, which may be empty until the user
        // probes hardware.
        var persisted = _configuration["Channel:SelectedHandle"];
        if (!string.IsNullOrEmpty(persisted) &&
            ushort.TryParse(persisted, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var h))
        {
            _persistedHandleOnStartup = h;
        }

        // Task 3 review H1 fix: per-slot StateChanged → re-evaluate
        // IsConnected/CanExecute. P2-1 真拆类后：行订阅内置于 coordinator，
        // 本类订阅其 ConnectionsChanged 统一入口（对应旧 per-slot
        // StateChanged → NotifyConnectionStateChanged 路径）。
        _coordinator.ConnectionsChanged += NotifyConnectionStateChanged;

        // P1-5: 双 TabControl 的 tab 集合（TabSpec 懒创建，ctor 不实例化 UserControl）。
        // key 用于持久化可见子集（不能用索引，插标签时会把旧配置藏错页）。
        var mainTabs = new List<TabSpec>
        {
            new("追踪", () => new TraceView { DataContext = _traceViewModel }, key: "T", viewTypeId: "trace"),
            new("DBC", () => new DbcView { DataContext = _dbcViewModel }, key: "D", viewTypeId: "dbc"),
            new("回放", () => new ReplayView { DataContext = _replayViewModel }, key: "R", viewTypeId: "replay"),
            // F1-3: the JS-scripting surface was orphaned — the VM was constructed
            // and injected into the shell but no tab/menu ever hosted ScriptView,
            // so the whole feature (WebView2 + CodeMirror + CAN/DBC script API) was
            // unreachable from the product.
            new("脚本", () => new ScriptView { DataContext = _scriptViewModel }, key: "S", viewTypeId: "script"),
        };
        // S3-T8（D1）：XCP 主 tab 追加（懒创建 TabSpec——ctor 不实例化 UserControl）。
        // 仅在注入了 XcpViewModel 时追加，保持既有测试构造点的 MainTabs 形状不变。
        if (xcpViewModel is not null)
        {
            mainTabs.Add(new TabSpec("XCP", () => new Views.Xcp.XcpView { DataContext = xcpViewModel }, key: "X", viewTypeId: "xcp.realtime"));
        }
        MainTabs = mainTabs;
        RightTabs = new[]
        {
            new TabSpec("发送", () => new TransmitView { DataContext = _transmit }, viewTypeId: "send"),
            // 2a：Signal 已拆成 graphics/data（子 spec §4.2.1）。右栏这一项承载数据侧，
            // 曲线侧走目录里的独立视图 signal.graphics（不在右栏 Tab 序列里）。
            new TabSpec("信号", () => new SignalDataView { DataContext = _signalViewModel }, viewTypeId: "signal.data"),
            new TabSpec("统计", () => new StatsView { DataContext = _statsViewModel }, viewTypeId: "stats"),
        };

        // 脚本页的未保存圆点。接线只此一处：TabSpec 不认识 VM，ScriptViewModel
        // 也不认识 TabSpec——两边各自可测，桥由 shell 负责。
        _scriptViewModel.PropertyChanged += OnScriptViewModelPropertyChanged;
        // 文档路径/通道变化要刷新动态保存菜单标题与顶部主数据源文本。
        _replayViewModel.PropertyChanged += OnReplayViewModelPropertyChanged;
        if (_udsViewModel.LogAnalysis is { } logAnalysis)
            logAnalysis.PropertyChanged += OnUdsLogAnalysisPropertyChanged;

        // 3b：全局测量协调器接线（Task 10）。放在构造末尾——命令与状态文字
        // 依赖前面所有字段就位；null 时命令保持置灰（见 MeasurementFlow.cs）。
        AttachMeasurement(measurementCoordinator);

        // 纯 VM 场景（无壳/无 ModuleRuntime）的默认激活处理器；生产壳会换成模块绑定的处理器。
        _activationHandlers =
        [
            new PeakCan.Host.App.Workspace.Modules.RecordFeatureModule.ActivationHandler(ToggleRecordingPanel),
            new PeakCan.Host.App.Workspace.Modules.ScriptFeatureModule.ActivationHandler(
                () => _ecuScriptEditorViewModel.SeedIfEmpty(_hilViewModel.EcuScriptPath),
                () => _benchPanelViewModel is not null,
                () => StatusMessage = "台架面板不可用：未注入 BenchPanelViewModel"),
        ];
    }

    private void OnScriptViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 只关心脏状态；编辑器每敲一个字都会发 ScriptText，不必跟着写 TabSpec。
        if (e.PropertyName == nameof(ScriptViewModel.CurrentFilePath))
        {
            OnPropertyChanged(nameof(SaveMenuHeader));
            return;
        }
        if (e.PropertyName != nameof(ScriptViewModel.HasUnsavedChanges)) return;
        if (ScriptTabIndex >= MainTabs.Count) return;
        MainTabs[ScriptTabIndex].IsDirty = _scriptViewModel.HasUnsavedChanges;
    }

    private void OnReplayViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ReplayViewModel.LoadedFilePath)) return;
        OnPropertyChanged(nameof(SaveMenuHeader));
        if (string.Equals(ActiveViewInstanceId, "replay", StringComparison.Ordinal))
            OnPropertyChanged(nameof(ActiveSourceText));
    }

    private void OnUdsLogAnalysisPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(PeakCan.Host.App.ViewModels.Uds.UdsLogAnalysisViewModel.FilePath)
            or nameof(PeakCan.Host.App.ViewModels.Uds.UdsLogAnalysisViewModel.ChannelText))) return;
        if (string.Equals(ActiveViewInstanceId, "uds.logAnalysis", StringComparison.Ordinal))
            OnPropertyChanged(nameof(ActiveSourceText));
    }

    /// <summary>The window-lifecycle host backing the ShowUds /
    /// ShowTraceViewer / ShowHil / OpenMultiFrame commands. Public for the
    /// Window-menu binding; also visible to App.Tests.</summary>
    public WindowHostService WindowHost => _windowHost;

    // --- P1-2: connection-settings sink (panel writes back through this) ---

    IReadOnlyList<ConnectionConfig> IConnectSettingsSink.CurrentConnections =>
        ChannelConnections
            .Where(c => c.State == "已连接")
            .Select(c => new ConnectionConfig(
                new ChannelInfo(c.Channel.Id.Handle, c.Name), c.BaudRate, c.IsFd))
            .ToList();

    void IConnectSettingsSink.ProbeChannels()
    {
        if (AvailableChannels.Count == 0 && EnumerateChannelsCommand.CanExecute(null))
        {
            EnumerateChannelsCommand.Execute(null);
        }
    }

    void IConnectSettingsSink.ApplyConnections(IReadOnlyList<ConnectionConfig> configs)
    {
        _pendingConfigs = configs ?? Array.Empty<ConnectionConfig>();
        // 兼容旧单通道 UI 绑定：工具栏 ComboBox 仍绑 SelectedChannel/BaudRate/IsFd，
        // 取首组回写（T3 才真正存多通道列表驱动 ConnectAsync；T2 契约层先回写首组）。
        if (_pendingConfigs.Count > 0)
        {
            var first = _pendingConfigs[0];
            SelectedChannel = first.Channel;
            IsFd = first.IsFd;
            SelectedBaudRate = first.BaudRate;
        }
    }
    // 旧 ApplyConnection 显式实现移除：IConnectSettingsSink 的 DIM 默认方法接管，
    // 转发到 ApplyConnections（单元素）——既有单通道调用方/测试行为不变。

    async Task<string?> IConnectSettingsSink.ApplyAndConnectAsync(
        IReadOnlyList<ConnectionConfig> configs)
    {
        if (_isConnecting) return "正在连接中，请稍候。";

        // 先确认旧连接能被断开，再回写新配置。否则用户取消断开后，
        // 工具栏和下次打开弹窗会显示一套实际并未生效的配置。
        if (IsConnected)
        {
            await DisconnectCommand.ExecuteAsync(null).ConfigureAwait(true);
            if (IsConnected)
                return "未断开当前连接，配置未生效。";
        }

        ((IConnectSettingsSink)this).ApplyConnections(configs);
        return await ConnectAppliedConfigsAsync().ConfigureAwait(true);
    }

    async Task<string?> IConnectSettingsSink.ConnectAsync()
    {
        if (_isConnecting) return "正在连接中，请稍候。";

        // 兼容旧的「先 ApplyConnections、再 ConnectAsync」调用顺序：已连接时
        // 先断开旧连接，再连接已经写入的配置。弹窗新路径走 ApplyAndConnectAsync，
        // 它会把配置回写推迟到断开成功之后。
        if (IsConnected)
        {
            await DisconnectCommand.ExecuteAsync(null).ConfigureAwait(true);
            if (IsConnected)
                return "未断开当前连接，配置未生效。";
        }

        return await ConnectAppliedConfigsAsync().ConfigureAwait(true);
    }

    private async Task<string?> ConnectAppliedConfigsAsync()
    {
        if (!ConnectCommand.CanExecute(null))
        {
            return "当前无法连接：没有可用的通道。";
        }

        try
        {
            await ConnectCommand.ExecuteAsync(null).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Connection attempt from settings dialog failed");
            return $"连接异常：{ex.Message}";
        }

        if (IsConnected) return null;
        return _lastConnectFailure ?? "连接失败，请查看主窗口状态栏。";
    }

    [RelayCommand]
    private void OpenConnectionSettings()
    {
        var vm = new ConnectionSettingsViewModel(_deviceProviders, this);
        var win = new ConnectionSettingsWindow { DataContext = vm };
        if (Application.Current?.MainWindow is { } owner && owner != win)
        {
            win.Owner = owner;
        }
        win.ShowDialog();
    }

    [RelayCommand]
    private void OpenSecOcSettings()
    {
        var vm = new SecOcSettingsViewModel(
            () => new DpapiKeyStore(SecOcKeyCommand.DefaultStoreDir, null),
            _fileDialogs,
            hasActiveConnection: () => IsConnected);
        var win = new SecOcSettingsWindow { DataContext = vm };
        if (Application.Current?.MainWindow is { } owner && owner != win)
        {
            win.Owner = owner;
        }
        win.ShowDialog();
        // 缺口 3：设置窗口关闭后刷新工具栏状态（可能已改配置）。
        RefreshSecOcStatus();
    }

    /// <summary>刷新工具栏 SecOC 状态指示（全局配置三态）。AppShell 打开后、
    /// 连接/断开后、SecOc 设置窗口关闭后调用。</summary>
    public void RefreshSecOcStatus()
    {
        var s = SecOcAppConfigStore.GetStatus();
        SecOcStatusKind = s.Kind;
        SecOcStatusText = s.Kind switch
        {
            SecOcConfigStatusKind.Ready => $"SecOc: 就绪 {s.PduCount} 条",
            SecOcConfigStatusKind.Error => "SecOc: 配置错误",
            _ => "SecOc: 未启用",
        };
        SecOcStatusBrush = s.Kind switch
        {
            SecOcConfigStatusKind.Ready => Res("Ok"),
            SecOcConfigStatusKind.Error => Res("Error"),
            _ => Res("TextSecondary"),
        };
    }

    private static System.Windows.Media.Brush Res(string key)
        => System.Windows.Application.Current?.Resources[key] as System.Windows.Media.Brush
            ?? System.Windows.Media.Brushes.Gray;

    // === v3.50.1 PATCH-A: Recording panel public location ===
    // Recording was a Trace Viewer Expander in v3.49 Q2 (conflated
    // playback with capture) and a tab in v3.50.1 first-draft (still
    // surfaced only via menu, not easily discoverable). User asked for
    // a "public / easy-to-open" location accessible from anywhere —
    // AppShell toolbar hosts a permanent Record button that toggles a
    // docked panel inside the AppShell window. No more single-view
    // routing; no more Trace Viewer entanglement.
    public RecordViewModel RecordingPanel => _recordingPanel;

    // --- P1-5: 主内容区 = 双 TabControl（主区域 + 右侧常驻实时面板）---
    // TabSpec 懒创建（首次访问 View 才 new UserControl），TabControl 的
    // ContentTemplate 只在选中 tab 时实例化 → 启动只建 Trace。
    [ObservableProperty]
    private int _selectedMainTabIndex;

    [ObservableProperty]
    private int _selectedRightTabIndex;

    public IReadOnlyList<TabSpec> MainTabs { get; }
    public IReadOnlyList<TabSpec> RightTabs { get; }

    // 主区域 tab 的固定索引（与 ctor 里 MainTabs 的构造顺序一一对应）。
    // **单点定义**：ViewSwitchFlow 的 Show* 命令、SessionFlow 的 OpenDbc、
    // ShortcutFlow 的快捷键都从这里取。否则哪天在 DBC 与回放之间插一个 tab，
    // "菜单写着 Ctrl+1 是追踪、按下去却切到别的页"这种错位会同时出现在两处。
    internal const int TraceTabIndex = 0;
    internal const int DbcTabIndex = 1;
    internal const int ReplayTabIndex = 2;
    internal const int ScriptTabIndex = 3;
    internal const int XcpTabIndex = 4;

    /// <summary>
    /// 6b：工具栏高亮镜像。可见性真值是工作区控制器的 <c>record</c> 实例状态；
    /// 本属性只由壳在操作后回写（<see cref="SyncRecordingPanelOpen"/>），
    /// setter 不得触发任何显示/隐藏逻辑。
    /// </summary>
    [ObservableProperty]
    private bool _isRecordingPanelOpen;

    private void OnTraceToEnvironmentRequested(object? sender, string tracePath)
    {
        var vm = new TraceToEnvironmentViewModel(_fileDialogs, new SuiteEnvironmentWriter())
        {
            TracePath = System.IO.File.Exists(tracePath) ? tracePath : "",
            SuitePath = _hilViewModel.SuitePath,
        };
        var win = new TraceToEnvironmentWindow { DataContext = vm };
        if (Application.Current?.MainWindow is { } owner && owner != win)
            win.Owner = owner;
        win.ShowDialog();
    }

    /// <summary>
    /// 6b：VM 只发意图，由壳读取 <c>WorkspaceViewController.StateOf("record")</c> 执行。
    /// <see cref="IsRecordingPanelOpen"/> 是镜像，不是可见性真值。
    /// </summary>
    internal event Action? ToggleRecordingPanelRequested;

    [RelayCommand]
    private void ToggleRecordingPanel() => ToggleRecordingPanelRequested?.Invoke();

    /// <summary>
    /// 壳执行显示/隐藏后回写工具栏镜像。只写属性，不触发命令。
    /// <para>
    /// <paramref name="forceNotify"/>：ToggleButton/MenuItem 点击时先在本地翻转
    /// IsChecked，若操作失败、镜像值没变，OneWay 绑定不会把控件拉回真值。
    /// 只有用户手势路径需要强制通知；普通状态同步不制造重复通知。
    /// </para>
    /// </summary>
    internal void SyncRecordingPanelOpen(bool isOpen, bool forceNotify = false)
    {
        if (IsRecordingPanelOpen == isOpen)
        {
            if (forceNotify) OnPropertyChanged(nameof(IsRecordingPanelOpen));
            return;
        }

        IsRecordingPanelOpen = isOpen;
    }


    // LoggerMessage source-generated helpers silence CA1848 (use LoggerMessage
    // source generators) and CA1873 (avoid expensive arg computation in
    // disabled loggers). The methods are deliberately not called from hot
    // paths; their only call site is the VM commands.

    // === Flow D methods moved to AppShellViewModel/LogFlow.cs (W4 Task 1) ===
    // === Flow C methods moved to AppShellViewModel/SessionFlow.cs (W4 Task 2) ===
    // === Flow B methods moved to AppShellViewModel/ViewSwitchFlow.cs (W4 Task 3) ===
    // === Flow A methods moved to AppShellViewModel/ChannelFlow.cs (W4 Task 4) ===
}
