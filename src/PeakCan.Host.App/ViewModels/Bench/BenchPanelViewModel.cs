using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Bench;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Views;

namespace PeakCan.Host.App.ViewModels.Bench;

/// <summary>添加信号被跳过的原因。UI 可据此提示（重复项聚焦已有卡，muxor 由组头选择）。</summary>
public enum AddSignalSkipReason
{
    Duplicate,
    Multiplexor,
    SignalNotFound,
    MessageNotFound,
}

/// <summary>一条被跳过的选择项。</summary>
public sealed record AddSignalSkip(uint CanId, string SignalName, AddSignalSkipReason Reason);

/// <summary>
/// <see cref="BenchPanelViewModel.AddSignals"/> 的结果。目前只有跳过清单；
/// 视图层可用它提示「已在面板中」而无需猜测。
/// </summary>
public sealed record AddSignalsResult(IReadOnlyList<AddSignalSkip> Skipped)
{
    public static AddSignalsResult Empty { get; } = new(Array.Empty<AddSignalSkip>());
}

/// <summary>
/// 台架面板主体。持有卡片/组，构建不可变发送计划快照、轮询调度器状态、
/// 刷新反馈。武装是会话级（D5）：<see cref="BenchPanelStore"/> 永不写入 armed。
/// </summary>
public sealed partial class BenchPanelViewModel : ObservableObject
{
    /// <summary>
    /// 布局的一个位置。有卡片时跟随卡片；卡片建不出来（消息不在当前 DBC）时
    /// 保留原始存档项，保证下次保存不会把它抹掉（spec §10：失配卡片灰显不删除）。
    /// </summary>
    private sealed record Slot(BenchPanelCard Saved, BenchCardViewModel? Card);

    private readonly DbcService _dbc;
    private readonly BenchPanelStore _store;
    private readonly BenchCyclicScheduler _scheduler;
    private readonly BenchFrameHub _hub;
    private readonly SendService _sendService;
    private readonly IMessageBoxPrompt? _prompt;
    private readonly Func<long> _now;
    private readonly ILogger<BenchPanelViewModel> _logger;
    private readonly List<Slot> _slots = new();

    /// <summary>槽位是否已从存档播种/重建。只做一次：否则删掉最后一张卡后又被 _layout 种回来。</summary>
    private bool _slotsSeeded;
    private bool _loadingLayout;

    /// <summary>批量改组状态（重建 / 全部停发）时抑制逐组落盘与计划刷新。</summary>
    private bool _suppressGroupSync;

    /// <summary>
    /// 最新不可变发送计划。UI 线程写、timer 线程读：只用 <see cref="Volatile"/> 发布引用，
    /// 调度器不得回调进 VM 的 Observable 集合（spec §9.2）。
    /// </summary>
    private BenchSendPlan? _latestPlan;

    /// <summary>确认框是异步的：并发点击时用 0/1 闸门保证只起一块 timer。</summary>
    private int _startInFlight;

    /// <summary>「全部停发」是用户动作：轮询不得把它改写成通用的「已停止」，直到再次启动。</summary>
    private bool _stoppedAllByUser;

    /// <summary>
    /// 全量停止正在等待在途 tick。期间 200ms 轮询不得把 <see cref="IsRunning"/>
    /// 提前翻成 false，否则 Start 会重新可用并与旧停止续体交错。
    /// </summary>
    private bool _stopAllInFlight;

    /// <summary>用户可见状态文案的保留时长；超过后状态区回落「已保存」（spec §5.1）。</summary>
    private const int StatusMessageTtlMs = 5000;

    /// <summary>最近一次写 <see cref="StatusText"/> 的时刻；0 = 从未写过（初始文案不算瞬态消息）。</summary>
    private long _statusTextAt;

    /// <summary>轮询已上报过的停表原因：只在原因变化时改写文案，避免覆盖 SendOnce/添加信号的结果。</summary>
    private BenchStopReason? _lastReportedStopReason;

    /// <summary>调度器是否因错误原因（无通道/通道切换/发送失败）停表——优先于瞬态消息。</summary>
    private bool _errorStop;

    /// <summary>
    /// 错误停表时锁定的原因文案。停表后 AddSignals/SendOnce 仍可写 StatusText，
    /// 但状态行必须一直说明「为什么停」直到成功启动或显式停止（spec §5.1）。
    /// </summary>
    private string? _latchedErrorStopText;

    /// <summary>
    /// DBC 重载代号：确认框开着时发生重载，用户确认的清单已过期，
    /// 不能再把那份旧计划交给调度器（否则按旧定义发帧）。
    /// </summary>
    private int _reloadGeneration;

    /// <summary>最近一次写进 hub 的通道；视图轮询据此发现通道切换/断开（spec §9.1）。</summary>
    private ChannelId? _lastSubscribedChannel;

    private BenchPanelLayout _layout = BenchPanelLayout.Empty;

    public BenchPanelViewModel(
        DbcService dbc,
        BenchPanelStore store,
        BenchCyclicScheduler scheduler,
        BenchFrameHub hub,
        SendService sendService,
        ILogger<BenchPanelViewModel> logger,
        IMessageBoxPrompt? prompt = null,
        Func<long>? nowTickCount64 = null)
    {
        _dbc = dbc ?? throw new ArgumentNullException(nameof(dbc));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _hub = hub ?? throw new ArgumentNullException(nameof(hub));
        _sendService = sendService ?? throw new ArgumentNullException(nameof(sendService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _prompt = prompt;
        _now = nowTickCount64 ?? (() => Environment.TickCount64);
        // 公开方法 StopAllGroups 已被既有测试直接调用，命令属性必须仍叫
        // StopAllGroupsCommand（[RelayCommand] 不支持自定义命令名），故显式构造。
        StopAllGroupsCommand = new RelayCommand(StopAllGroups);
        // DbcLoaded 在 worker 线程触发：处理器只投递，重绑逻辑一律在 UI 线程跑。
        // 订阅不退订：本 VM 是 DI 单例（与 DbcViewModel 同款生命周期，Task 18）。
        _dbc.DbcLoaded += OnDbcLoaded;
        LoadLayout();
        // 必须显式应用一次：_paletteName 的字段初值就是默认方案名，LoadLayout 写入同样的值
        // 不会触发 OnPaletteNameChanged（CommunityToolkit 的 setter 相等即返回），
        // App.xaml 里的槽位字典因此保持为空，所有 DynamicResource 解析失败退回兜底色。
        InstrumentPaletteSwitcher.Apply(PaletteName);
    }

    public ObservableCollection<BenchGroupViewModel> Groups { get; } = new();

    /// <summary>
    /// 面板窗口提供者（视图层在 Loaded 时赋值）。模态选择器与启动确认框
    /// 需要 owner 才能正确居中/置顶；测试与未挂视图时不弹窗口（null 安全）。
    /// </summary>
    public Func<Window?>? OwnerProvider { get; set; }

    /// <summary>「全部停发」命令（显式构造原因见 ctor 注释）。</summary>
    public IRelayCommand StopAllGroupsCommand { get; }

    /// <summary>
    /// 当前选中的卡片（点击卡片或重复添加时由 VM 设置）。Delete 键与右键菜单
    /// 都作用在它上面（spec §5.1）。
    /// </summary>
    [ObservableProperty] private BenchCardViewModel? _selectedCard;

    /// <summary>状态区「最后发送 X.XXs 前」；33ms 高频刷新但只在文本变化时通知。</summary>
    [ObservableProperty] private string _lastSendAgeText = "尚未发送";

    /// <summary>最近一次停表原因是否属于「错误停表」（红字，spec §5.1）。</summary>
    public bool StatusIsError { get; private set; }

    /// <summary>状态区通道文案；无活动通道时显示「无通道」。</summary>
    public string ChannelText => _sendService.ActiveChannel is { } channel
        ? $"通道 {channel.Id.Handle:X}"
        : "无通道";

    /// <summary>
    /// 工具条右侧状态。显示优先级（spec §5.1）：
    /// 错误停表（红） → 运行中（`● N 组周期中 · 最后发送 … · 通道 …`）
    /// → 最近 5 秒内的 StatusText（红/灰取决于 <see cref="StatusIsError"/>）
    /// → 空闲「已保存」（灰）。
    /// </summary>
    public string StatusDisplay
    {
        get
        {
            if (_errorStop) return $"● {_latchedErrorStopText ?? StatusText}";
            if (IsRunning) return $"● {StatusText} · 最后发送 {LastSendAgeText} · {ChannelText}";
            if (IsStatusTextFresh) return $"● {StatusText}";
            return "已保存";
        }
    }

    /// <summary>状态区当前显示的内容是否应着红色（错误停表或瞬态错误消息）。</summary>
    public bool StatusDisplayIsError => _errorStop
        || (!IsRunning && IsStatusTextFresh && StatusIsError);

    /// <summary>StatusText 是否在保留窗口内（初始「未启动」不算瞬态消息）。</summary>
    private bool IsStatusTextFresh => _statusTextAt != 0
        && StatusText.Length > 0
        && _now() - _statusTextAt <= StatusMessageTtlMs;

    /// <summary>启动按钮是否可用（spec §5.1）：有活动通道 + 至少一张已武装且可发送的控制卡。</summary>
    public bool CanStart => StartDisabledReason is null;

    /// <summary>「发送一次」是否可用（spec §5.1 / §7.3）：周期运行中/停止中禁用，避免叠加帧。</summary>
    public bool CanSendOnce => !IsRunning && !_stopAllInFlight;

    /// <summary>「发送一次」Tooltip（禁用时说明原因）。</summary>
    public string SendOnceTooltip => IsRunning ? "周期发送中" : "对当前计划发送一次";

    /// <summary>不可启动的原因（Tooltip 原文）；可启动时为 null。</summary>
    public string? StartDisabledReason
    {
        get
        {
            if (_stopAllInFlight) return "正在停止…";
            if (IsRunning) return "周期发送中";
            if (_sendService.ActiveChannel is null) return "无活动通道";
            if (!HasArmedCtrlCard)
                return HasAnyArmedCtrlCard
                    ? "已武装的卡均不可发送（原因见卡片）"
                    : "没有已武装的控制卡";
            return null;
        }
    }

    /// <summary>启动按钮 Tooltip（禁用时说明原因）。</summary>
    public string StartTooltip => StartDisabledReason ?? "启动周期发送";

    /// <summary>空态判定：DBC 是否已加载（spec §5.1 两种空态）。</summary>
    public bool HasDbc => _dbc.Current is not null;

    /// <summary>与组头胶囊共用同一口径（<see cref="BenchGroupViewModel.ArmedCount"/>）：能进计划的武装卡才算。</summary>
    private bool HasArmedCtrlCard => Groups.Any(g => !g.IsStopped && g.ArmedCount > 0);

    /// <summary>
    /// 用户有没有武装过任何控制卡（不管能不能发）。只用于把 Tooltip 的
    /// 「没有已武装的控制卡」和「武装了但都不可发送」区分开（spec §5.1 写明原因）。
    /// </summary>
    private bool HasAnyArmedCtrlCard => Groups.Any(g => !g.IsStopped
        && g.Cards.Any(c => c.Role == BenchCardRole.Ctrl && c.IsArmed));

    partial void OnSelectedCardChanged(BenchCardViewModel? oldValue, BenchCardViewModel? newValue)
    {
        if (oldValue is not null) oldValue.IsSelected = false;
        if (newValue is not null) newValue.IsSelected = true;
    }

    partial void OnIsRunningChanged(bool value)
    {
        RefreshStatusDisplay();
        RefreshStartCommand();
        OnPropertyChanged(nameof(CanSendOnce));
        OnPropertyChanged(nameof(SendOnceTooltip));
        SendOnceCommand.NotifyCanExecuteChanged();
    }

    partial void OnStatusTextChanged(string value)
    {
        // 每次写入都是一条新的瞬态消息；初始字段初始化不经过这里（_statusTextAt 保持 0）。
        _statusTextAt = _now();
        RefreshStatusDisplay();
    }

    partial void OnLastSendAgeTextChanged(string value) => RefreshStatusDisplay();

    [ObservableProperty] private int _periodMs = 100;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private string _statusText = "未启动";

    /// <summary>
    /// 本次加载中控件形态无法识别、已回落默认值的卡片数。
    /// 顶部提示绑这个数（spec §6.3）；0 表示无需提示。
    /// </summary>
    [ObservableProperty] private int _unrecognizedControlKindCount;

    /// <summary>
    /// 当前仪表配色方案名（phase2 §6.2）。改动即应用并落盘。
    /// 加载布局期间由 <see cref="_suppressGroupSync"/> 挡住落盘，不会把刚读到的值写回。
    /// </summary>
    [ObservableProperty] private string _paletteName = InstrumentPaletteSwitcher.DefaultPalette;

    /// <summary>
    /// 趋势时间轴窗口长度（毫秒）。null = 用控件默认值。
    /// 滚轮缩放改的是这个值，随布局落盘（spec §10 第 6 条：窗口要记住，平移位置不记）。
    /// </summary>
    [ObservableProperty] private long? _trendWindowMs;

    partial void OnTrendWindowMsChanged(long? value)
    {
        if (!_loadingLayout && !_suppressGroupSync) SaveLayout();
    }

    /// <summary>
    /// 卡片的叠加信号改过之后由视图调用，触发一次落盘。
    /// <see cref="BenchCardViewModel.SetOverlaySignals"/> 不走 ValueOrArmChanged /
    /// ControlKindChanged，不显式通知的话「只改了叠加」这个操作永远不保存。
    /// </summary>
    internal void NotifyOverlayChanged(BenchCardViewModel card)
    {
        ArgumentNullException.ThrowIfNull(card);
        if (_loadingLayout || _suppressGroupSync) return;
        SaveLayout();
    }

    partial void OnPaletteNameChanged(string value)
    {
        InstrumentPaletteSwitcher.Apply(value);
        // 加载布局时 _layout 还没定稿，落盘会写出半成品；与卡片形态变更同一道闸门。
        if (!_loadingLayout && !_suppressGroupSync) SaveLayout();
    }

    // 周期是布局的一部分：改值即落盘，否则重启后回到默认（round-trip 测试钉住这点）。
    // 加载布局期间禁止回写：否则 ctor 里的还原会立刻再保存一次（且可能写回半成品）。
    // 运行中还要把新周期交给 scheduler（只 re-arm 现有 timer，不重启）。
    partial void OnPeriodMsChanged(int value)
    {
        if (_loadingLayout) return;
        SaveLayout();
        if (value is >= 1 and <= 60000)
            _scheduler.ChangePeriod(TimeSpan.FromMilliseconds(value));
    }

    private IReadOnlyDictionary<string, ValueTable>? Tables => _dbc.Current?.ValueTables;

    public AddSignalsResult AddSignals(
        IReadOnlyList<(uint CanId, string SignalName)> picked, BenchCardRole role)
    {
        var doc = _dbc.Current;
        if (doc is null || picked.Count == 0) return AddSignalsResult.Empty;

        // 无 DBC 启动时组没建、槽也没建；不先播种，这次新增就会成为唯一被保存的卡。
        EnsureSlotsSeeded();

        var skipped = new List<AddSignalSkip>();
        foreach (var (canId, signalName) in picked)
        {
            if (!doc.MessagesById.TryGetValue(canId, out var message))
            {
                LogMessageMissing(canId);
                skipped.Add(new AddSignalSkip(canId, signalName, AddSignalSkipReason.MessageNotFound));
                continue;
            }
            var signal = message.Signals.FirstOrDefault(s => s.Name == signalName);
            if (signal is null)
            {
                LogSignalMissing(canId, message.Name, signalName);
                skipped.Add(new AddSignalSkip(canId, signalName, AddSignalSkipReason.SignalNotFound));
                continue;
            }
            if (signal.IsMultiplexor)
            {
                // muxor 由组头分支选择器控制，不建卡（spec D7）
                skipped.Add(new AddSignalSkip(canId, signalName, AddSignalSkipReason.Multiplexor));
                continue;
            }

            var group = Groups.FirstOrDefault(g => g.MessageName == message.Name);
            // 重复判定要两路都查：已物化的卡，和只存在于存档槽位的卡（归档时 DBC 缺报文）。
            // 后者若漏判，下次保存会写出同名同信号的两张卡。
            if (group?.Cards.Any(c => c.SignalName == signalName) == true
                || HasUnmatchedSlot(message.Name, signalName))
            {
                // 重复添加 = 用户想找那张卡：选中已有卡（spec §5.4），不能只给一行提示。
                if (group?.Cards.FirstOrDefault(c => c.SignalName == signalName) is { } existing)
                    SelectedCard = existing;
                skipped.Add(new AddSignalSkip(canId, signalName, AddSignalSkipReason.Duplicate));
                continue;
            }
            if (group is null)
            {
                group = CreateGroup(message);
                Groups.Add(group);
            }

            var card = new BenchCardViewModel(
                role, message.Name, signal.Name, signal, Tables,
                feedback: LatestFeedbackValue(message, signal, group.HasMux ? group.Branch : null),
                userControlKind: null);
            card.ValueOrArmChanged += (_, _) => OnCardChanged(group);
            // 加载/重建期间不落盘：_loadingLayout 挡 LoadLayout 的还原路径，
            // _suppressGroupSync 挡 DBC 重载重绑（HandleDbcLoaded → MaterializeUnmatchedSlots
            // → RebuildFromLayout 这条链由它保护）。双闸门是防御性写法，覆盖两条路径的交叉情形。
            card.ControlKindChanged += (_, _) =>
            {
                if (!_loadingLayout && !_suppressGroupSync) SaveLayout();
            };
            group.Cards.Add(card);
            _slots.Add(new Slot(
                new BenchPanelCard(role, message.Name, signal.Name, message.Id), card));
        }
        SaveLayout();
        EnsureSubscriptions();
        RefreshStartCommand();
        return new AddSignalsResult(skipped);
    }

    public void MoveUp(BenchCardViewModel card)
    {
        EnsureSlotsSeeded();
        var group = GroupOf(card);
        if (group is null) return;
        var index = group.Cards.IndexOf(card);
        if (index <= 0) return;
        SwapSlots(group.Cards[index], group.Cards[index - 1]);
        group.Cards.Move(index, index - 1);
        SaveLayout();
    }

    public void MoveDown(BenchCardViewModel card)
    {
        EnsureSlotsSeeded();
        var group = GroupOf(card);
        if (group is null) return;
        var index = group.Cards.IndexOf(card);
        if (index < 0 || index >= group.Cards.Count - 1) return;
        SwapSlots(group.Cards[index], group.Cards[index + 1]);
        group.Cards.Move(index, index + 1);
        SaveLayout();
    }

    public void Remove(BenchCardViewModel card)
    {
        EnsureSlotsSeeded();
        var group = GroupOf(card);
        if (group is null) return;
        if (ReferenceEquals(SelectedCard, card)) SelectedCard = null;
        group.Cards.Remove(card);
        _slots.RemoveAll(s => ReferenceEquals(s.Card, card));
        if (group.Cards.Count == 0) Groups.Remove(group);
        SaveLayout();
        // 删除武装卡（或整组）会改变武装集合：不刷新快照，调度器会继续发已删掉的信号。
        RefreshPlan();
        // 整组删掉后该报文的帧不再关心：订阅集要收缩，否则白缓存外来的同 ID 帧。
        EnsureSubscriptions();
        RefreshStartCommand();
    }

    private BenchGroupViewModel? GroupOf(BenchCardViewModel card)
        => Groups.FirstOrDefault(g => g.Cards.Contains(card));

    private BenchGroupViewModel CreateGroup(Message message)
    {
        var group = new BenchGroupViewModel(message, BranchFor(message.Name));
        // 存档分支可能来自旧 DBC（分支已不存在）：与 DBC 重载同口径回退到第一个分支，
        // 并打「信号定义已变更」标，启动确认时提醒用户。否则计划会带着非法分支每拍失败。
        if (message.IsMultiplexed && group.BranchOptions.Count > 0
            && (group.Branch is null || !group.BranchOptions.Contains(group.Branch.Value)))
        {
            group.Branch = group.BranchOptions[0];
            group.DefinitionChanged = true;
        }
        // 分支/停发/折叠都是布局的一部分（spec §9.4 写时机），且分支与停发会改变计划。
        group.PropertyChanged += OnGroupPropertyChanged;
        return group;
    }

    private void OnGroupPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_suppressGroupSync || sender is not BenchGroupViewModel group) return;

        switch (e.PropertyName)
        {
            case nameof(BenchGroupViewModel.Branch):
                // spec §5.4 第 4 条：mux 分支切换后旧分支的样本与新分支值域不可比。
                // 只清该组：其它报文的分支没变，趋势不该被波及。
                ClearTrendBuffers(group);
                SaveLayout();
                RefreshPlan();
                break;
            case nameof(BenchGroupViewModel.IsStopped):
                // 停发/恢复都是用户动作：粘性错误只能由用户动作清除（spec §9.2）。
                _scheduler.ClearGroupError(group.MessageName);
                SaveLayout();
                RefreshPlan();
                RefreshStartCommand();
                break;
            case nameof(BenchGroupViewModel.IsCollapsed):
                SaveLayout();
                break;
            case nameof(BenchGroupViewModel.HasCtrlCards):
                // 组变成纯监视（删掉了最后一张控制卡）：它不会再发送，粘性组错误既无意义
                // 也无从清除——纯监视卡不可编辑，停发/恢复按钮又已隐藏，用户没有入口点。
                if (!group.HasCtrlCards) _scheduler.ClearGroupError(group.MessageName);
                break;
        }
    }

    private ushort? BranchFor(string messageName)
        => _layout.MuxBranches.TryGetValue(messageName, out var b) ? b : null;

    /// <summary>卡片在布局槽位里的相对顺序与组内顺序保持一致（跨组交错也逐位交换）。</summary>
    private void SwapSlots(BenchCardViewModel a, BenchCardViewModel b)
    {
        var ia = _slots.FindIndex(s => ReferenceEquals(s.Card, a));
        var ib = _slots.FindIndex(s => ReferenceEquals(s.Card, b));
        if (ia < 0 || ib < 0) return;
        (_slots[ia], _slots[ib]) = (_slots[ib], _slots[ia]);
    }

    private void OnCardChanged(BenchGroupViewModel group)
    {
        // 改值/武装是用户动作：清掉该组的粘性错误并立即重发计划快照。
        _scheduler.ClearGroupError(group.MessageName);
        RefreshPlan();
        RefreshStartCommand();
        ArmChanged?.Invoke(this, group);
    }

    /// <summary>武装或值变化：VM 用它重新发布计划快照并清该组错误。</summary>
    public event EventHandler<BenchGroupViewModel>? ArmChanged;

    /// <summary>
    /// UI 线程构建不可变快照；调度器只读 <see cref="ReadPlan"/> 返回的引用。
    /// 无活动通道 → null（别让调度器把帧发到外来通道）；无武装卡 → Targets 为空。
    /// </summary>
    public BenchSendPlan? BuildPlan()
    {
        var channel = _sendService.ActiveChannel?.Id;
        if (channel is null) return null;

        var targets = new List<BenchSendTarget>(Groups.Count);
        foreach (var group in Groups)
        {
            if (group.IsStopped)
            {
                group.BlockedReason = null;
                continue;
            }

            // spec §6：报文里存在不可发送信号且基线值非 0 → 整个报文不可发送。
            // 在当前计划快照里算一次并排除出计划，tick 不会每拍重试。
            group.BlockedReason = BlockedReasonFor(group, channel.Value);
            if (group.BlockedReason is not null) continue;

            Dictionary<string, double>? armed = null;
            foreach (var card in group.Cards)
            {
                // 武装后又被重载变成不可发送的卡不得进入计划：否则整组每拍编码失败。
                if (!card.IsInPlan) continue;
                armed ??= new Dictionary<string, double>(StringComparer.Ordinal);
                armed[card.SignalName] = card.Value;
            }
            if (armed is null) continue;

            targets.Add(new BenchSendTarget(group.Message, group.HasMux ? group.Branch : null, armed));
        }
        return new BenchSendPlan(channel.Value, targets);
    }

    /// <summary>
    /// spec §5.4：新卡初值取该信号最近一帧反馈（与 <see cref="RefreshFeedback"/>
    /// 同一套帧键/分支/可解码判定）。没有反馈时返回 null，由卡片按 DBC 口径取初值。
    /// </summary>
    private double? LatestFeedbackValue(Message message, Signal? signal, ushort? branch)
    {
        if (signal is null) return null;
        var channel = _sendService.ActiveChannel?.Id;
        if (channel is null) return null;
        if (!_hub.TryRead(BenchCyclicScheduler.FrameKeyOf(message, channel.Value), out var snapshot))
            return null;
        if (signal.IsMultiplexed && signal.MultiplexValue != branch) return null;

        var span = snapshot.Data.Span;
        if (!BenchCyclicScheduler.CanDecode(signal, span)) return null;
        return SignalDecoder.Decode(span, signal);
    }

    /// <summary>
    /// spec §6 L164：报文级不可发送预检。只处理点名的两类（[0|0] 与 Factor=0），
    /// 且只在基线值非 0 时判整报文不可发送；基线 0 仍走常规编码路径。
    /// 该判定按计划快照计算（<see cref="BuildPlan"/>），不在每拍重复。
    /// </summary>
    private string? BlockedReasonFor(BenchGroupViewModel group, ChannelId channel)
    {
        // 组里没有可发送的武装卡时它本就不会发：别把「本面板无法发送」的红字
        // 打在空组头上（用户还没武装，红字只会误导）。
        if (group.ArmedCount == 0) return null;

        var message = group.Message;
        var branch = group.HasMux ? group.Branch : null;

        // Factor=0 是无条件的：编码器只要在值字典里看到该信号就抛
        // DbcSignalConfigurationException（见 hil-core PhysicalToRawBits），而回填
        // 每条路径都会把它放进字典 —— 报文必然每拍失败。spec §6 原文写「基线值
        // 非 0 时」，但那条前提对 Factor=0 不成立；按 §14 的目标（不可发送、不每拍
        // 重试）在这里直接判死。muxor 不跳过：它每拍都被分支值写进字典。
        foreach (var signal in message.Signals)
        {
            if (signal.IsMultiplexed && signal.MultiplexValue != branch) continue;
            if (signal.Factor == 0)
                return $"报文含 Factor=0 信号 {signal.Name}，本面板无法发送";
        }

        // muxor 不在回填集合里，但每拍都会被写入分支值：muxor 自身 [0|0] 且分支非 0
        // 时编码必然越界（与 [0|0] 同一条规则，只是取值来自分支选择器）。
        // 与基线无关，放在读 hub 之前。
        if (message.IsMultiplexed
            && message.MultiplexorSignalIndex is { } muxorIndex
            && muxorIndex < message.Signals.Count)
        {
            var muxor = message.Signals[muxorIndex];
            if (muxor.Min == 0 && muxor.Max == 0 && branch is { } selected && selected != 0)
                return $"报文含未声明范围信号 {muxor.Name}（分支值 {selected}≠0），本面板无法发送";
        }

        if (!_hub.TryRead(BenchCyclicScheduler.FrameKeyOf(message, channel), out var snapshot))
            return null;

        var span = snapshot.Data.Span;
        foreach (var signal in message.Signals)
        {
            // muxor 由组头分支覆盖；非当前分支的信号不会被编码。
            if (signal.IsMultiplexor) continue;
            if (signal.IsMultiplexed && signal.MultiplexValue != branch) continue;

            if (signal.Min != 0 || signal.Max != 0) continue;
            if (!BenchCyclicScheduler.CanDecode(signal, span)) continue;

            var value = SignalDecoder.Decode(span, signal);
            if (value == 0) continue;
            var text = value.ToString("0.###", CultureInfo.InvariantCulture);
            return $"报文含未声明范围信号 {signal.Name}（基线值 {text}≠0），本面板无法发送";
        }
        return null;
    }

    /// <summary>
    /// 200ms 轮询时同步报文级阻塞原因。只在原因出现/消失时重建计划：
    /// 覆盖「基线帧晚于启动到达」和「ECU 后来把不可编码信号写回 0」两种情况，
    /// 又不至于每拍生成新计划快照。
    /// </summary>
    private void SyncBlockedReasons()
    {
        var channel = _sendService.ActiveChannel?.Id;
        var changed = false;
        foreach (var group in Groups)
        {
            var reason = group.IsStopped || channel is null
                ? null
                : BlockedReasonFor(group, channel.Value);
            if (string.Equals(group.BlockedReason, reason, StringComparison.Ordinal)) continue;
            group.BlockedReason = reason;
            changed = true;
        }
        if (changed) RefreshPlan();
    }

    /// <summary>所有组的报文级阻塞原因（去空去重）；没有阻塞时 null。启动与单次发送共用。</summary>
    private string? BlockedReasonsOrNull()
    {
        var reasons = Groups
            .Select(g => g.BlockedReason)
            .Where(reason => reason is not null)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return reasons.Length == 0 ? null : string.Join("；", reasons);
    }

    /// <summary>重新发布计划快照（武装/值/分支/停发恢复都必须走这里）。</summary>
    public void RefreshPlan()
        => Volatile.Write(ref _latestPlan, BuildPlan());

    // ---- 工具条命令（Task 18）。业务逻辑仍在下方公开方法里，命令只做入口包装。 ----

    /// <summary>
    /// 添加信号：复用 DBC 信号选择器，整批按单选角色加入。跳过项（重复 /
    /// muxor / 报文或信号缺失）汇总进 StatusText，不静默吞掉。
    /// </summary>
    [RelayCommand]
    private void AddSignals()
    {
        var doc = _dbc.Current;
        if (doc is null)
        {
            StatusText = "先打开一个 DBC";
            return;
        }

        // 台架面板只消费信号（控制卡 / 监视卡），不提供整条报文选项。
        var pickerVm = new DbcTreePickerViewModel(doc, allowMessageSelection: false);
        // 台架入口显示「控制 / 监视」单选；跟踪查看器入口保持折叠。
        var dialog = new DbcTreePickerWindow(pickerVm, showRoleSelection: true);
        if (OwnerProvider?.Invoke() is { } owner) dialog.Owner = owner;
        if (dialog.ShowDialog() != true) return;

        var picked = dialog.SelectedSignals;
        if (picked.Count == 0) return;

        var result = AddSignals(RemapPickerIds(picked, doc), dialog.SelectedRole);
        var added = picked.Count - result.Skipped.Count;
        StatusText = FormatAddResult(added, result.Skipped);
        // 添加结果（含跳过/重复）是信息，不是错误；清掉上一条错误着色。
        SetStatusError(false);
    }

    /// <summary>
    /// 选择器为了显示把 CAN ID 掩成 31 位（<c>DbcTreeNode</c> 的既有约定），
    /// 而 <c>MessagesById</c> 的键保留扩展帧的 bit31。这里把裸 29 位 ID 补回
    /// bit31 后再交给 <see cref="AddSignals"/>，否则扩展报文会被误判「报文不在 DBC」。
    /// </summary>
    private static IReadOnlyList<(uint CanId, string SignalName)> RemapPickerIds(
        IReadOnlyList<(uint CanId, string SignalName)> picked, DbcDocument doc)
    {
        var remapped = new List<(uint, string)>(picked.Count);
        foreach (var (canId, signalName) in picked)
        {
            var id = canId;
            if (!doc.MessagesById.ContainsKey(id)
                && doc.MessagesById.ContainsKey(id | 0x80000000u))
            {
                id |= 0x80000000u;
            }
            remapped.Add((id, signalName));
        }
        return remapped;
    }

    /// <summary>单次发送：对当前计划执行一拍；周期运行中拒绝（避免叠加帧）。</summary>
    [RelayCommand(CanExecute = nameof(CanSendOnce))]
    private async Task SendOnce()
    {
        if (IsRunning)
        {
            StatusText = "周期发送中";
            return;
        }

        RefreshPlan();
        // 空计划不是「发送失败」：调度器不会碰总线，必须给出可区分的原因。
        // 与启动路径同口径：整报文被阻塞时说明阻塞原因，别只报「没有可发送的报文」。
        if (PlanSnapshot is { Targets.Count: 0 })
        {
            StatusText = BlockedReasonsOrNull() ?? "没有可发送的报文";
            SetStatusError(true);
            return;
        }

        var result = await _scheduler.SendOnceAsync(ReadPlan).ConfigureAwait(true);
        if (result.IsSuccess)
        {
            StatusText = "已提交一次";
            SetStatusError(false);
            return;
        }

        var detail = result.GroupErrors.Count == 0
            ? string.Empty
            : $"：{string.Join("；", result.GroupErrors.Select(e => $"{e.Key} {e.Value}"))}";
        StatusText = $"{result.Error ?? "发送失败"}{detail}";
        // 单次发送失败没有组错误通道（调度器不写 _groupErrors）：必须由状态
        // 区承载，且要可见到用户看到为止（瞬态 5 秒，spec §5.1）。
        SetStatusError(true);
    }

    /// <summary>启动周期发送（确认框 owner 由视图注入的 <see cref="OwnerProvider"/> 提供）。</summary>
    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task Start()
    {
        // 工具条周期框可自由键入：越界值会让调度器抛 ArgumentOutOfRangeException
        // 直接打断 UI 线程，先在这里挡掉并给出可读原因。
        if (PeriodMs is < 1 or > 60000)
        {
            StatusText = "周期必须在 1..60000 ms";
            SetStatusError(true);
            return;
        }
        if (_stopAllInFlight)
        {
            // 命令 CanExecute 之外的第二道闸：防止 Stop 等待窗口内的竞态点击。
            StatusText = "正在停止，请稍候";
            return;
        }
        await StartAsync(OwnerProvider?.Invoke()).ConfigureAwait(true);
    }

    /// <summary>停止周期发送（用户动作）。</summary>
    [RelayCommand]
    private void Stop()
    {
        Stop(BenchStopReason.Manual);
        IsRunning = false;
        StatusText = "已停止";
        SetStatusError(false);
        SetErrorStop(false);
        _lastReportedStopReason = null;
    }

    private static string FormatAddResult(int added, IReadOnlyList<AddSignalSkip> skipped)
    {
        var text = added > 0 ? $"已添加 {added} 个信号" : "没有新增信号";
        if (skipped.Count == 0) return text;

        var byReason = skipped
            .GroupBy(s => s.Reason)
            .Select(g => $"{SkipReasonText(g.Key)} {g.Count()} 个");
        return $"{text}；跳过 {skipped.Count} 个（{string.Join("，", byReason)}）";
    }

    private static string SkipReasonText(AddSignalSkipReason reason) => reason switch
    {
        AddSignalSkipReason.Duplicate => "已在面板中",
        AddSignalSkipReason.Multiplexor => "muxor 由组头分支控制",
        AddSignalSkipReason.SignalNotFound => "信号不在 DBC",
        AddSignalSkipReason.MessageNotFound => "报文不在 DBC",
        _ => reason.ToString(),
    };

    /// <summary>武装/停发/通道变化后重算启动按钮可用性（CanExecute，spec §5.1）。</summary>
    private void RefreshStartCommand()
    {
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(StartDisabledReason));
        OnPropertyChanged(nameof(StartTooltip));
        StartCommand.NotifyCanExecuteChanged();
    }

    /// <summary>刷新「最后发送 X.XXs 前」；只在 0.01s 文案变化时发通知。</summary>
    private void UpdateLastSendAgeText()
    {
        var last = _scheduler.LastSendTickCount64;
        var text = last == 0
            ? "尚未发送"
            : FormattableString.Invariant($"{(_now() - last) / 1000.0:0.00}s 前");
        if (text != LastSendAgeText) LastSendAgeText = text;
    }

    /// <summary>错误停表（无通道/切换/发送失败）→ 红字；其它停表/空闲 → 灰字。</summary>
    private void SetStatusError(bool value)
    {
        if (StatusIsError != value)
        {
            StatusIsError = value;
            OnPropertyChanged(nameof(StatusIsError));
        }
        RefreshStatusDisplay();
    }

    /// <summary>调度器错误停表标记（优先于瞬态消息；只在状态转换时改）。</summary>
    private void SetErrorStop(bool value)
    {
        if (_errorStop == value) return;
        _errorStop = value;
        // 解除错误停表（成功启动/显式停止）才释放锁定的原因文案。
        if (!value) _latchedErrorStopText = null;
        RefreshStatusDisplay();
    }

    private void RefreshStatusDisplay()
    {
        OnPropertyChanged(nameof(StatusDisplay));
        OnPropertyChanged(nameof(StatusDisplayIsError));
    }

    /// <summary>调度器 planProvider：无锁读最新快照，不触碰 VM 的 Observable 集合。</summary>
    private BenchSendPlan? ReadPlan() => Volatile.Read(ref _latestPlan);

    /// <summary>测试观察点：调度器实际会读到的快照。</summary>
    internal BenchSendPlan? PlanSnapshot => Volatile.Read(ref _latestPlan);

    public async Task<bool> StartAsync(Window? owner)
    {
        if (_stopAllInFlight)
        {
            StatusText = "正在停止，请稍候";
            return false;
        }

        // 确认框是异步的：两次并发点击会各起一块 timer，这里必须挡掉后一次。
        if (Interlocked.CompareExchange(ref _startInFlight, 1, 0) != 0)
        {
            StatusText = "正在确认启动…";
            return false;
        }

        try
        {
            // 计划是唯一权威：失配卡不计入武装，空计划启动只会在总线上空转。
            RefreshPlan();
            var plan = Volatile.Read(ref _latestPlan);
            var reloadGeneration = Volatile.Read(ref _reloadGeneration);
            if (_sendService.ActiveChannel is null)
            {
                StatusText = "无活动通道";
                return false;
            }
            if (plan is null || plan.Targets.Count == 0)
            {
                // 有武装卡但整报文被阻塞时，说「没有已武装的控制卡」会把人指向错误的修法。
                StatusText = BlockedReasonsOrNull() ?? "没有已武装的控制卡";
                return false;
            }

            var lines = string.Join(Environment.NewLine, plan.Targets.Select(t =>
                $"  {t.Message.Name} 0x{t.Message.Id & 0x1FFFFFFF:X} · {t.ArmedValues.Count} 张武装卡"));
            // 重载后信号定义变过（或 mux 分支被迫回退）的报文必须让用户在确认清单里看见。
            var changed = Groups
                .Where(g => g.DefinitionChanged && plan.Targets.Any(t => ReferenceEquals(t.Message, g.Message)))
                .Select(g => g.MessageName)
                .ToArray();
            var changedLine = changed.Length == 0
                ? string.Empty
                : $"{Environment.NewLine}信号定义已变更：{string.Join("、", changed)}";
            var message =
                $"将以 {PeriodMs} ms 周期发送：{Environment.NewLine}{lines}{changedLine}{Environment.NewLine}" +
                "未武装的信号将由最近一帧 ECU 数据回填；没有基线帧的报文会被跳过并标红。";

            if (_prompt is not null)
            {
                var answer = await _prompt.ShowAsync("启动周期发送", message, owner).ConfigureAwait(true);
                if (answer != MessageBoxResult.Yes) return false;
            }

            // 确认期间 DBC 重载：清单里的信号定义已经过期，启动必须重来（重新确认）。
            if (Volatile.Read(ref _reloadGeneration) != reloadGeneration)
            {
                StatusText = "DBC 已重载，请重新启动";
                return false;
            }

            // 确认期间通道切换/断开：计划是旧通道的，起表只会把帧盖到外来通道上。
            if (_sendService.ActiveChannel?.Id != plan.ChannelId)
            {
                StatusText = "活动通道已变化，请重试";
                return false;
            }

            // 确认期间面板被模态框挡住；把用户确认的这份快照原样交给调度器。
            Volatile.Write(ref _latestPlan, plan);
            _scheduler.Start(ReadPlan, TimeSpan.FromMilliseconds(PeriodMs));
            // 变更提示只针对「重载后第一次启动」（spec §5.5）：起表成功才清标记，
            // 取消确认时保留，下次启动仍提醒。
            foreach (var group in Groups) group.DefinitionChanged = false;
            StatusText = $"{plan.Targets.Count} 组周期中";
            _stoppedAllByUser = false;
            IsRunning = true;
            return true;
        }
        finally
        {
            Volatile.Write(ref _startInFlight, 0);
            // 启动成功/失败/取消都会改变启动按钮可用性与状态区文案。
            SetStatusError(StatusText == "无活动通道" && _sendService.ActiveChannel is null);
            if (IsRunning)
            {
                // 新一周期开始：上一轮的错误停表标记立即失效（不必等下一拍轮询）。
                SetErrorStop(false);
                _lastReportedStopReason = null;
            }
            UpdateLastSendAgeText();
            RefreshStartCommand();
        }
    }

    public void Stop(BenchStopReason reason) => _scheduler.Stop(reason);

    /// <summary>
    /// DBC 重载（UI 线程）：停表 → 按名字重绑卡片 → 重算定义变更 → 刷新计划 → 重订阅。
    /// 布局不落盘（重载不是用户编辑）；武装保留，但周期必须重新启动并再次确认（spec §10）。
    /// </summary>
    public void HandleDbcLoaded(DbcDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);

        Interlocked.Increment(ref _reloadGeneration);
        _scheduler.Stop(BenchStopReason.DbReload);

        // 重绑期间换报文/回退分支都不是用户动作：抑制逐组落盘与计划重建。
        _suppressGroupSync = true;
        try
        {
            MaterializeUnmatchedSlots(doc);

            foreach (var group in Groups.ToList())
            {
                var message = doc.Messages.FirstOrDefault(m => m.Name == group.MessageName);
                if (message is null)
                {
                    // 报文消失：组和卡都保留，整组灰显（spec §10：不删除）。
                    foreach (var card in group.Cards)
                        card.SetMismatch($"报文在 DBC 中已不存在（原 0x{group.Message.Id & 0x1FFFFFFF:X}）");
                    group.DefinitionChanged = false;
                    continue;
                }

                var changed = false;
                foreach (var card in group.Cards)
                {
                    var signal = message.Signals.FirstOrDefault(s => s.Name == card.SignalName);
                    if (signal is null)
                    {
                        card.SetMismatch($"信号在 DBC 中已不存在（原 0x{message.Id & 0x1FFFFFFF:X}）");
                        continue;
                    }
                    if (card.Signal is { } old && IsSignalDefinitionChanged(old, signal)) changed = true;
                    card.Rebind(signal, doc.ValueTables, mismatchNote: null);
                    // 叠加线的定义也要跟着新 DBC 重解，否则仍按上一份定义解码。
                    card.ResolveTrendSignals(message);
                }

                // 先落信号差异，再重绑报文：分支回退会在 RebindMessage 里把标记再置 true。
                group.DefinitionChanged = changed;
                // spec §5.4 第 4 条：DBC 重载把存档分支删了，回退到首分支时旧分支样本不可比。
                // 这里在 _suppressGroupSync 内，OnGroupPropertyChanged 的守卫会挡掉，
                // 必须显式清一次。RebindMessage 是组自己的方法，回退不经过本 VM 的属性
                // 变化处理；用重绑前后的分支值判断是否真的发生了回退。
                var branchBeforeRebind = group.Branch;
                group.RebindMessage(message);
                if (group.Branch != branchBeforeRebind) ClearTrendBuffers(group);
            }
        }
        finally
        {
            _suppressGroupSync = false;
        }

        RefreshPlan();
        Resubscribe();
        // DBC 首次加载/换文本后空态与启动可用性都变了。
        OnPropertyChanged(nameof(HasDbc));
        RefreshStartCommand();
    }

    private void OnDbcLoaded(DbcDocument doc) => new Action(() => HandleDbcLoaded(doc)).RunOnUiPost();

    /// <summary>
    /// 面板先起来、DBC 后加载时，存档卡还没有物化成组/卡：补建现在能匹配的槽位。
    /// 已存在的组/卡片保持原对象，武装、值、反馈都不丢。
    /// </summary>
    private void MaterializeUnmatchedSlots(DbcDocument doc)
    {
        EnsureSlotsSeeded();
        if (!_slots.Any(s => s.Card is null)) return;

        // 没有任何组（启动时没有 DBC）：按存档顺序整体重建，等同于首次加载。
        if (Groups.Count == 0)
        {
            RebuildFromLayout(doc);
            return;
        }

        for (var i = 0; i < _slots.Count; i++)
        {
            var slot = _slots[i];
            if (slot.Card is not null) continue;

            var message = doc.Messages.FirstOrDefault(m => m.Name == slot.Saved.MessageName);
            if (message is null) continue;

            var group = Groups.FirstOrDefault(g => g.MessageName == message.Name);
            if (group is null)
            {
                group = CreateGroup(message);
                group.IsStopped = _layout.StoppedGroups.Contains(group.MessageName);
                group.IsCollapsed = _layout.CollapsedGroups.Contains(group.MessageName);
                Groups.Insert(GroupInsertIndexForSlot(i), group);
            }

            var signal = message.Signals.FirstOrDefault(s => s.Name == slot.Saved.SignalName);
            var card = new BenchCardViewModel(
                slot.Saved.Role, message.Name, slot.Saved.SignalName, signal, doc.ValueTables,
                feedback: LatestFeedbackValue(message, signal, group.HasMux ? group.Branch : null),
                userControlKind: slot.Saved.ControlKind);
            ApplyOverlaySignals(card, message, slot.Saved.OverlaySignals);
            card.ValueOrArmChanged += (_, _) => OnCardChanged(group);
            // 加载/重建期间不落盘：_loadingLayout 挡 LoadLayout 的还原路径，
            // _suppressGroupSync 挡 DBC 重载重绑（HandleDbcLoaded → MaterializeUnmatchedSlots
            // → RebuildFromLayout 这条链由它保护）。双闸门是防御性写法，覆盖两条路径的交叉情形。
            card.ControlKindChanged += (_, _) =>
            {
                if (!_loadingLayout && !_suppressGroupSync) SaveLayout();
            };
            group.Cards.Add(card);
            _slots[i] = slot with { Card = card };
        }

        EnsureSubscriptions();
    }

    /// <summary>新组按布局顺序插到「前一张已物化卡所属组」之后。</summary>
    private int GroupInsertIndexForSlot(int slotIndex)
    {
        for (var i = slotIndex - 1; i >= 0; i--)
        {
            if (_slots[i].Card is { } previous && GroupOf(previous) is { } group)
                return Groups.IndexOf(group) + 1;
        }
        return 0;
    }

    /// <summary>
    /// 重载后必须重算订阅集：报文 ID 可能变，hub 不做自动重订阅（spec §9.1）。
    /// 无活动通道也要显式 <c>SetSubscriptions(空)</c>：只 <c>Clear()</c> 清的是快照，
    /// 旧订阅集还在，hub 会继续为旧键缓存帧。
    /// </summary>
    private void Resubscribe()
    {
        _hub.Clear();
        var channel = _sendService.ActiveChannel?.Id;
        SyncSubscribedChannel(channel);
        EnsureSubscriptionsCore(channel);
    }

    /// <summary>
    /// 面板关心的帧变了（打开/加卡/删卡）：重算订阅集。不 Clear 快照——
    /// 仍在订阅集里的键必须留着基线帧给回填。
    /// </summary>
    private void EnsureSubscriptions()
    {
        var channel = _sendService.ActiveChannel?.Id;
        SyncSubscribedChannel(channel);
        EnsureSubscriptionsCore(channel);
    }

    /// <summary>
    /// 视图轮询顺带盯通道：切换/断开时旧订阅集必须立即失效（spec §9.1）。
    /// 通道没变就什么都不做（这是 200ms 热路径，不能每拍重算哈希）。
    /// </summary>
    private void EnsureChannelSubscriptions()
    {
        var channel = _sendService.ActiveChannel?.Id;
        if (channel == _lastSubscribedChannel) return;

        // 通道切换/断开：旧通道的快照不得再参与反馈/回填（先清快照再换订阅集）。
        _hub.Clear();
        SyncSubscribedChannel(channel);
        EnsureSubscriptionsCore(channel);
    }

    /// <summary>
    /// 通道变化的唯一写入口。三个订阅方法都会改 <see cref="_lastSubscribedChannel"/>，
    /// 任一处改之前都必须过这里；否则某条路径（如面板关着时的 DBC 重载）先改掉它，
    /// <see cref="EnsureChannelSubscriptions"/> 就再也看不到变化，旧总线样本会与新样本
    /// 混画（spec §5.4 第 5 条）。
    /// </summary>
    private void SyncSubscribedChannel(ChannelId? channel)
    {
        if (channel == _lastSubscribedChannel) return;
        _lastSubscribedChannel = channel;
        ClearTrendBuffers();
    }

    /// <summary>只设订阅集，不碰 <see cref="_lastSubscribedChannel"/>（由调用方先同步通道）。</summary>
    private void EnsureSubscriptionsCore(ChannelId? channel)
    {
        if (channel is null)
        {
            _hub.SetSubscriptions(Array.Empty<BenchFrameKey>());
            return;
        }
        _hub.SetSubscriptions(BuildSubscriptionKeys(channel.Value));
    }

    /// <summary>
    /// 清空指定组的趋势缓冲。mux 分支切换只影响该报文的值域，不应波及其它组
    /// （spec §5.4 第 4 条针对的是「被切分支的那条报文」）。
    /// </summary>
    private static void ClearTrendBuffers(BenchGroupViewModel group)
    {
        // 走 card.ClearTrend() 而非直接清缓冲：后者会留下「最后有效样本时刻」，
        // 通道/分支切换后 ToolTip 仍报旧样本年龄。
        foreach (var card in group.Cards) card.ClearTrend();
    }

    /// <summary>
    /// 通道切换时清空全部趋势缓冲。不按当前形态过滤：卡可能刚从趋势切走，
    /// 缓冲里仍留着旧总线的样本，切回趋势时必须从空开始（spec §5.4 第 5 条）。
    /// </summary>
    private void ClearTrendBuffers()
    {
        foreach (var group in Groups)
            ClearTrendBuffers(group);
    }

    /// <summary>
    /// 订阅键集合。报文已从当前 DBC 消失的组排除在外：旧 raw ID 可能被别的报文复用，
    /// 继续订阅会把外来帧当成本组反馈。
    /// </summary>
    private BenchFrameKey[] BuildSubscriptionKeys(ChannelId channel)
    {
        var doc = _dbc.Current;
        var keys = new List<BenchFrameKey>(Groups.Count);
        foreach (var group in Groups)
        {
            if (doc is not null && !doc.Messages.Any(m => m.Name == group.MessageName)) continue;
            keys.Add(BenchCyclicScheduler.FrameKeyOf(group.Message, channel));
        }
        return keys.Distinct().ToArray();
    }

    /// <summary>
    /// 台架视图关闭（旧独立窗口或工作区 view:bench 都走这里）：停表 + 锁回 +
    /// 清空所有卡的武装，不写布局（spec §9.4：每次变更已落盘，关窗不额外写）。
    /// controller 定案：武装不跨窗口会话——重开面板必须重新武装并再次确认
    /// （spec §13 step 8 的读法；§10 的「会话内保留」让位于更安全的语义）。
    /// </summary>
    public void OnWindowClosed()
    {
        _scheduler.Stop(BenchStopReason.Manual);
        // 同步会话态：重新开窗时工具条直接显示停止态，不必等第一拍轮询。
        IsRunning = false;
        StatusText = "已停止";
        SetStatusError(false);
        SetErrorStop(false);
        _lastReportedStopReason = null;

        // 关闭视图 = 结束本次编辑会话：先锁回图形编辑态，再清武装。
        // 锁回不能只依赖控件的 Unloaded——隐藏/切 Tab 时视觉树可能不卸载。
        LockAllGraphics();

        // 武装是会话级（spec §7.1），但关窗即结束本次会话：重开必须重新武装/确认。
        foreach (var group in Groups)
            foreach (var card in group.Cards)
                card.IsArmed = false;
        RefreshPlan();
        RefreshStartCommand();
    }

    /// <summary>
    /// 锁回所有卡片的图形编辑态。视图隐藏、切 Tab、关闭视图时都要调用；
    /// 只清 <see cref="BenchCardViewModel.IsGraphicallyUnlocked"/>，不碰值/武装。
    /// </summary>
    public void LockAllGraphics()
    {
        foreach (var group in Groups)
            foreach (var card in group.Cards)
                card.IsGraphicallyUnlocked = false;
    }

    public void StopAllGroups()
    {
        // 异步全局 Stop 已持有停止中护栏：按钮再点一次不得把护栏清回 false，
        // 否则 200ms 轮询会在旧 Stop 续体之前重新解锁 Start。
        if (_stopAllInFlight) return;

        _stopAllInFlight = true;
        try
        {
            _scheduler.Stop(BenchStopReason.Manual);
            ApplyStoppedAllState();
        }
        finally
        {
            _stopAllInFlight = false;
            RefreshStartCommand();
        }
    }

    /// <summary>
    /// 全局 Stop 用：停表并等待在途 tick 收尾，再落盘/刷新。
    /// UI 的同步 <see cref="StopAllGroups"/> 保持原语义（不阻塞 UI 线程）。
    /// </summary>
    public async Task StopAllGroupsAsync()
    {
        _stopAllInFlight = true;
        RefreshStartCommand();
        try
        {
            await _scheduler.StopAsync(BenchStopReason.Manual).ConfigureAwait(true);
            ApplyStoppedAllState();
        }
        finally
        {
            _stopAllInFlight = false;
            RefreshStartCommand();
        }
    }

    private void ApplyStoppedAllState()
    {
        // 逐组改状态会各自触发一次落盘；批量操作只需最终写一次。
        _suppressGroupSync = true;
        try
        {
            // 纯监视组没有可发送的东西：写成停发态既无意义，又因为组头按钮已隐藏而无从恢复。
            foreach (var group in Groups.Where(g => g.HasCtrlCards)) group.IsStopped = true;
        }
        finally
        {
            _suppressGroupSync = false;
        }
        StatusText = "已全部停发";
        IsRunning = false;
        _stoppedAllByUser = true;
        SetStatusError(false);
        SetErrorStop(false);
        _lastReportedStopReason = null;
        SaveLayout();
        RefreshPlan();
        RefreshStartCommand();
    }

    /// <summary>
    /// 视图定时器轮询（200ms）：把调度器的不可变状态映射到组头。
    /// </summary>
    public void PollSchedulerStatus()
    {
        // 没人别的任务负责通道切换后的重订阅，轮询是 UI 线程上最自然的检查点。
        EnsureChannelSubscriptions();
        // spec §6：基线帧可能在启动后才到达（或从非 0 变回 0），阻塞判定必须跟着重算。
        // 只在原因出现/消失时重建计划，避免每 200ms 发新快照、更不在每拍重试。
        SyncBlockedReasons();

        var status = _scheduler.Status;
        foreach (var group in Groups)
        {
            group.Error = !group.IsStopped
                && status.GroupErrors.TryGetValue(group.MessageName, out var err) ? err : null;
            foreach (var card in group.Cards)
            {
                // spec §5.3 / §7.5：异常带信号名时红条落到该卡；组头仍保留整条原因。
                card.Error = !group.IsStopped
                    && status.SignalErrors.TryGetValue(
                        new BenchSignalKey(group.MessageName, card.SignalName), out var cardError)
                        ? cardError
                        : null;
            }
            // 报文级阻塞的组被排除出计划：不能再说「周期中」（spec §5.2 没有这个态，
            // 但它与「编码失败」同类——组里发不出去，必须如实标出来）。
            // 纯监视组没有可发送的东西：停发态无意义、也无从恢复，直接显示「仅监视」。
            group.StatusText = !group.HasCtrlCards ? "仅监视"
                : group.IsStopped ? "已停发"
                : group.Error is not null ? "编码失败"
                : group.BlockedReason is not null ? "不可发送"
                : group.ArmedCount == 0 ? "无武装卡"
                : status.IsRunning ? "周期中" : "未启动";
        }

        var errorStop = !status.IsRunning
            && status.StopReason is BenchStopReason.NoChannel
                or BenchStopReason.ChannelChanged or BenchStopReason.SendFailures
                or BenchStopReason.DbReload;
        SetErrorStop(errorStop);

        if (_stopAllInFlight)
        {
            // StopAllGroupsAsync 还在等旧 tick：调度器已停，但本次批量停止尚未收尾。
            // 保持 IsRunning=true / Start 禁用，直到续体统一收尾；否则用户能在此窗口
            // 重新启动一个调度器，随后被旧 Stop 的续体标成「已全部停发」。
        }
        else if (status.IsRunning)
        {
            _lastReportedStopReason = null;
            IsRunning = true;
        }
        else if (status.StopReason is { } reason)
        {
            var stopText = reason switch
            {
                BenchStopReason.NoChannel => "已停止（无通道）",
                BenchStopReason.ChannelChanged => "已停止（通道已切换）",
                BenchStopReason.SendFailures => "已停止（发送失败）",
                BenchStopReason.DbReload => "已停止（DBC 已重载）",
                BenchStopReason.Manual when _stoppedAllByUser => "已全部停发",
                _ => "已停止",
            };

            // 错误停表锁定原因文案：之后 AddSignals/SendOnce 成功写 StatusText
            // 也不得把状态行从「为什么停」改成一条操作结果。
            if (errorStop) _latchedErrorStopText = stopText;

            // 只在停表原因变化时改写文案。否则 200ms 轮询会把 SendOnce 失败、
            // 周期校验、添加信号结果这些瞬态消息在下一拍抹掉。
            if (reason != _lastReportedStopReason)
            {
                StatusText = stopText;
                _lastReportedStopReason = reason;
                IsRunning = false;
                SetStatusError(errorStop);
            }
            else
            {
                IsRunning = false;
            }
        }
        else
        {
            _lastReportedStopReason = null;
            IsRunning = false;
        }

        // 状态区分段：最后发送时间（33ms 也会刷） + 通道 + 瞬态消息过期回落。
        UpdateLastSendAgeText();
        if (errorStop) SetStatusError(true);
        else if (!IsStatusTextFresh) SetStatusError(false);

        OnPropertyChanged(nameof(ChannelText));
        RefreshStatusDisplay();
        RefreshStartCommand();
    }

    /// <summary>
    /// 视图定时器（33ms）刷新反馈：解码 hub 最近一帧、按分支激活、按
    /// max(3×周期, 150ms) 标停更。保持无 LINQ、无字符串拼接的热路径。
    /// </summary>
    public void RefreshFeedback()
    {
        // 反馈与采样共用同一个 nowMs，避免同一拍内两次取值不一致。
        var nowMs = _now();

        // 状态区「最后发送 X.XXs 前」按 33ms 节拍刷新；只在文案变化时发通知。
        UpdateLastSendAgeText();

        var doc = _dbc.Current;
        if (doc is null)
        {
            // 出口 1：无 DBC。仍要记录缺口，否则趋势画不出停更时段（spec §5.1）。
            SampleTrendsGap(Groups, nowMs);
            return;
        }

        var channel = _sendService.ActiveChannel?.Id;
        if (channel is null)
        {
            // 出口 2：无活动通道。
            foreach (var group in Groups)
                foreach (var card in group.Cards) card.MarkStale();
            SampleTrendsGap(Groups, nowMs);
            return;
        }

        foreach (var group in Groups)
        {
            var key = BenchCyclicScheduler.FrameKeyOf(group.Message, channel.Value);
            if (!_hub.TryRead(key, out var snap))
            {
                // 出口 3：该报文没有快照。
                foreach (var card in group.Cards) card.MarkStale();
                SampleTrendsGap(new[] { group }, nowMs);
                continue;
            }

            var span = snap.Data.Span;
            var muxRaw = -1;
            if (group.HasMux && group.Message.MultiplexorSignalIndex is { } idx
                && idx < group.Message.Signals.Count)
            {
                var muxor = group.Message.Signals[idx];
                if (BenchCyclicScheduler.CanDecode(muxor, span))
                    muxRaw = (int)SignalDecoder.DecodeRaw(span, muxor);
            }

            var ageMs = nowMs - snap.ReceivedAtTickCount64;
            var cycle = group.Message.GenMsgCycleTimeMs ?? 1000u;
            var stale = ageMs > Math.Max(3L * cycle, 150L);
            var ctx = new FrameContext(snap.Data, muxRaw, stale, nowMs);

            foreach (var card in group.Cards)
            {
                var signal = card.Signal;
                // 分支未激活的卡不暴露别的分支的数据（卡片自己会把 FeedbackValue 置 null）。
                var active = signal is not { IsMultiplexed: true } || signal.MultiplexValue == muxRaw;
                card.SetBranchActive(active);
                if (!active || signal is null)
                {
                    // 出口 4：分支未激活——该卡此刻没有可信数据。
                    card.MarkStale();
                }
                // spec §8 L273：解码越界显示「—」，不得把上一帧的旧值灰着留在屏幕上。
                else if (!BenchCyclicScheduler.CanDecode(signal, span))
                {
                    // 出口 5：位越界，解码不可信。
                    card.MarkUndecodable();
                }
                else
                {
                    // 只解码一次：同一拍的反馈值与趋势样本必须来自同一次解码。
                    var decoded = SignalDecoder.Decode(span, signal);
                    card.ApplyFeedback(decoded, ageMs, stale);
                }

                // 采样与反馈判定解耦：卡片反馈只跟主信号走，趋势线各自独立判定。
                SampleTrendWithFrame(card, ctx);
            }
        }
    }

    /// <summary>一帧的组级上下文：一次算好，传给该组所有趋势卡，避免重读 hub 拿到下一帧。</summary>
    private readonly record struct FrameContext(
        ReadOnlyMemory<byte> Data, int MuxRaw, bool Stale, long NowMs);

    /// <summary>
    /// 组有快照时的采样。每条线走完全相同的判定链，主信号的状态不传染给叠加线。
    /// </summary>
    private static void SampleTrendWithFrame(BenchCardViewModel card, in FrameContext ctx)
    {
        if (card.EffectiveControlKind != BenchControlKind.Trend) return;

        for (var i = 0; i < card.TrendBuffers.Count; i++)
        {
            var (drawable, value) = ResolveLine(card, i, ctx);
            card.TrendBuffers[i].Append(ctx.NowMs, drawable ? value : double.NaN, drawable);
        }
        var (mainDrawable, _) = ResolveLine(card, 0, ctx);
        // ToolTip 的「最后有效样本时延」与曲线必须同源：同一次采样里一起更新。
        card.NoteTrendSample(mainDrawable, ctx.NowMs);
        card.NotifyTrendRevision();
    }

    /// <summary>单条线的可绘制性与值。失配 / 分支未激活 / 位越界 / 停更 / 非有限值一律缺口。</summary>
    private static (bool Drawable, double Value) ResolveLine(
        BenchCardViewModel card, int index, in FrameContext ctx)
    {
        // 失配卡保留旧 Signal 仅供显示；用它解码新载荷会写出看似有效、实则用错定义的点。
        if (card.IsMismatched) return (false, 0);
        if (index >= card.TrendSignals.Count) return (false, 0);
        var signal = card.TrendSignals[index];
        if (signal is null) return (false, 0);
        if (signal.IsMultiplexed && signal.MultiplexValue != ctx.MuxRaw) return (false, 0);
        if (!BenchCyclicScheduler.CanDecode(signal, ctx.Data.Span)) return (false, 0);
        if (ctx.Stale) return (false, 0);
        var decoded = SignalDecoder.Decode(ctx.Data.Span, signal);
        // 曲线的「可绘制」判据还要求值有限（BenchTrendPlot 的 IsFinite 检查）。
        // 采样侧必须用同一判据，否则非有限值会被记为有效样本：曲线断线，
        // 而 ToolTip 每拍把「最后有效样本」重置为当前时刻，两者自相矛盾。
        return double.IsFinite(decoded) ? (true, decoded) : (false, 0);
    }

    /// <summary>
    /// 没有快照时（无 DBC / 无通道 / 快照缺失）：全部线统一写缺口。
    /// 必须在 <see cref="RefreshFeedback"/> 的<b>每一条</b>提前返回路径上调用，否则停更时段
    /// 不会留下缺口样本，曲线会把停更前后的有效点连成一条假线（spec §5.1）。
    /// </summary>
    private static void SampleTrendsGap(
        IEnumerable<BenchGroupViewModel> groups, long nowMs)
    {
        foreach (var group in groups)
            foreach (var card in group.Cards)
            {
                if (card.EffectiveControlKind != BenchControlKind.Trend) continue;
                foreach (var buffer in card.TrendBuffers) buffer.Append(nowMs, double.NaN, false);
                card.NoteTrendSample(false, nowMs);
                card.NotifyTrendRevision();
            }
    }

    public void SaveLayout()
    {
        var layout = CaptureLayout();
        _store.Save(layout);
        // 刷新内存布局：后加回同组时 BranchFor 读到最新分支，而不是启动时的旧值。
        _layout = layout;
    }

    /// <summary>
    /// 无 DBC 启动时组建不出来，但存档里的卡片仍必须占位：任何变更/捕获前用
    /// 存档项播种（<c>Card = null</c>），否则后续保存会把旧卡片整段丢掉。
    /// 只播种一次；重建（有 DBC）走 <see cref="RebuildFromLayout"/>，那里会重建槽位。
    /// </summary>
    private void EnsureSlotsSeeded()
    {
        if (_slotsSeeded) return;
        foreach (var saved in _layout.Cards) _slots.Add(new Slot(saved, Card: null));
        _slotsSeeded = true;
    }

    /// <summary>
    /// 以槽位为唯一顺序来源。未物化的存档项原样写回，所以「没有 DBC」和
    /// 「DBC 里缺报文」都不会被这次保存抹掉。
    /// </summary>
    private BenchPanelLayout CaptureLayout()
    {
        EnsureSlotsSeeded();

        var cards = _slots.Select(s => s.Card is { } c
            ? new BenchPanelCard(c.Role, c.MessageName, c.SignalName,
                                 s.Saved.OriginalMessageId, c.UserControlKind,
                                 // 叠加名从卡片的活配置取，不从槽位取：槽位里的 Saved 是建卡时的
                                 // 快照，用户后来在右键菜单里改的叠加不会回写它，取槽位会写回旧配置。
                                 // TrendSignalNames 在 DBC 缺该信号时仍保留名字（只有解码定义置 null），
                                 // 因此它既是用户配置的真相，也不会因一次重载丢配置。
                                 OverlayNamesOf(c))
            : s.Saved).ToArray();

        // 组级状态只为「有槽位承载」的组保留：没有任何卡片的死组名删掉后不得复活。
        var liveGroups = Groups.Select(g => g.MessageName).ToHashSet(StringComparer.Ordinal);
        var slotGroups = _slots.Select(s => s.Saved.MessageName).ToHashSet(StringComparer.Ordinal);
        var carried = slotGroups.Where(n => !liveGroups.Contains(n)).ToHashSet(StringComparer.Ordinal);

        var branches = new Dictionary<string, ushort>();
        foreach (var (name, branch) in _layout.MuxBranches)
        {
            if (carried.Contains(name)) branches[name] = branch;
        }
        foreach (var group in Groups.Where(g => g.HasMux))
        {
            branches[group.MessageName] = group.Branch ?? 0;
        }

        return new BenchPanelLayout(
            PeriodMs: PeriodMs,
            Cards: cards,
            MuxBranches: branches,
            StoppedGroups: MergeGroupState(
                Groups.Where(g => g.IsStopped).Select(g => g.MessageName), carried, _layout.StoppedGroups),
            CollapsedGroups: MergeGroupState(
                Groups.Where(g => g.IsCollapsed).Select(g => g.MessageName), carried, _layout.CollapsedGroups),
            PaletteName: PaletteName,
            TrendWindowMs: TrendWindowMs);
    }

    private static IReadOnlyList<string> MergeGroupState(
        IEnumerable<string> live, HashSet<string> carried, IReadOnlyList<string> saved)
        => live.Concat(saved.Where(carried.Contains)).Distinct().ToArray();

    private void LoadLayout()
    {
        _layout = _store.Load();
        // spec §6.3：未知形态只降级对应卡片，这里把数量透出去给顶部提示。
        UnrecognizedControlKindCount = _store.UnrecognizedControlKinds.Count;
        // spec §9.4 L399：损坏/超限重置后状态栏说明一次（不弹窗、不抛）。
        if (_store.WasReset) StatusText = "布局文件损坏，已重置";
        _loadingLayout = true;
        try
        {
            PeriodMs = _layout.PeriodMs;
            // 未知方案名回落到默认：配色是显示偏好，认不出时不该动用户的卡片布局。
            PaletteName = InstrumentPaletteSwitcher.IsKnown(_layout.PaletteName)
                ? _layout.PaletteName!
                : InstrumentPaletteSwitcher.DefaultPalette;
            TrendWindowMs = _layout.TrendWindowMs;
            if (_dbc.Current is not null) RebuildFromLayout(_dbc.Current);
        }
        finally
        {
            _loadingLayout = false;
        }
    }

    /// <summary>
    /// 按持久化顺序重建；DBC 还没加载时留空（加载后由 DBC 重载路径物化）。
    /// 每个存档项都必须占一个槽：消息不在 DBC 也保留原项，保存时原样写回。
    /// </summary>
    private void RebuildFromLayout(DbcDocument doc)
    {
        Groups.Clear();
        _slots.Clear();
        foreach (var saved in _layout.Cards)
        {
            var message = doc.Messages.FirstOrDefault(m => m.Name == saved.MessageName);
            if (message is null)
            {
                _slots.Add(new Slot(saved, Card: null));
                continue;
            }

            var signal = message.Signals.FirstOrDefault(s => s.Name == saved.SignalName);
            var group = Groups.FirstOrDefault(g => g.MessageName == message.Name);
            if (group is null)
            {
                group = CreateGroup(message);
                Groups.Add(group);
            }
            // 信号缺失也建卡：ctor 已标失配（「DBC 中已不存在」）并保留持久化名，重载后可重绑。
            var card = new BenchCardViewModel(
                saved.Role, message.Name, saved.SignalName, signal, Tables,
                feedback: LatestFeedbackValue(message, signal, group.HasMux ? group.Branch : null),
                userControlKind: saved.ControlKind);
            ApplyOverlaySignals(card, message, saved.OverlaySignals);
            card.ValueOrArmChanged += (_, _) => OnCardChanged(group);
            // 加载/重建期间不落盘：_loadingLayout 挡 LoadLayout 的还原路径，
            // _suppressGroupSync 挡 DBC 重载重绑（HandleDbcLoaded → MaterializeUnmatchedSlots
            // → RebuildFromLayout 这条链由它保护）。双闸门是防御性写法，覆盖两条路径的交叉情形。
            card.ControlKindChanged += (_, _) =>
            {
                if (!_loadingLayout && !_suppressGroupSync) SaveLayout();
            };
            group.Cards.Add(card);
            _slots.Add(new Slot(saved, card));
        }

        // 还原布局不是用户动作：逐组赋值不得触发落盘/计划重建。
        // 保存/恢复而非直接置 false：重载路径会在外层已经抑制时调用本方法。
        var wasSuppressed = _suppressGroupSync;
        _suppressGroupSync = true;
        try
        {
            foreach (var group in Groups)
            {
                group.IsStopped = _layout.StoppedGroups.Contains(group.MessageName);
                group.IsCollapsed = _layout.CollapsedGroups.Contains(group.MessageName);
            }
        }
        finally
        {
            _suppressGroupSync = wasSuppressed;
        }
        _slotsSeeded = true;

        // 打开面板/后到 DBC 物化完成：此刻才知道关心哪些帧，必须立即订阅，
        // 否则 33ms 反馈 tick 与回填都拿不到基线帧。
        EnsureSubscriptions();
    }

    /// <summary>
    /// 卡片的叠加信号名（不含主信号）；无叠加时返回 null，让 JSON 里不写这个字段。
    /// </summary>
    private static IReadOnlyList<string>? OverlayNamesOf(BenchCardViewModel card)
        => card.TrendSignalNames.Count > 1 ? card.TrendSignalNames.Skip(1).ToArray() : null;

    /// <summary>
    /// 按存档的叠加名解析当前报文里的信号定义，并装到卡片上。
    /// 不在报文内的名字保留在槽位（写缺口），不删除——删了信号恢复后无法复位。
    /// </summary>
    private static void ApplyOverlaySignals(
        BenchCardViewModel card, Message message, IReadOnlyList<string>? overlayNames)
    {
        if (overlayNames is not { Count: > 0 })
        {
            card.SetOverlaySignals(Array.Empty<string>());
            return;
        }
        card.SetOverlaySignals(overlayNames);
        card.ResolveTrendSignals(message);
    }

    /// <summary>存档里是否有同报文同信号的未物化槽位（只按名字，不看原始 ID）。</summary>
    private bool HasUnmatchedSlot(string messageName, string signalName)
        => _slots.Any(s => s.Card is null
            && string.Equals(s.Saved.MessageName, messageName, StringComparison.Ordinal)
            && string.Equals(s.Saved.SignalName, signalName, StringComparison.Ordinal));

    /// <summary>重载前后信号定义是否变过（spec §10 列出的 8 个字段）。</summary>
    private static bool IsSignalDefinitionChanged(Signal a, Signal b)
        => BenchCardViewModel.IsDefinitionChanged(a, b);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bench panel: DBC message 0x{CanId:X} not found")]
    private partial void LogMessageMissing(uint canId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bench panel: DBC message {MessageName} has no signal {SignalName} (0x{CanId:X})")]
    private partial void LogSignalMissing(uint canId, string messageName, string signalName);
}
