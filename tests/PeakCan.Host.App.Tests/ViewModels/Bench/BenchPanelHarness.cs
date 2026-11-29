using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Bench;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.Tests.Services.Bench;
using PeakCan.Host.App.ViewModels.Bench;
using System.Windows;
using DbcValueType = PeakCan.HIL.Core.Dbc.ValueType;

namespace PeakCan.Host.App.Tests.ViewModels.Bench;

/// <summary>
/// 台架面板 VM 的集成夹具：真实 <see cref="BenchCyclicScheduler"/> + fake timer/send +
/// 真实 <see cref="BenchFrameHub"/> + 临时布局文件。时钟可推进，便于钉住停更判定。
/// </summary>
internal sealed class BenchPanelHarness : IDisposable
{
    private readonly string _layoutFile;
    private long _offsetMs;

    /// <param name="layoutPath">预置布局文件路径；null 表示用临时文件（Dispose 删除）。</param>
    /// <param name="attachDbc">false = 模拟「面板先起来、DBC 后加载」。</param>
    /// <param name="encoder">可替换编码器（默认真实实现），用于制造编码异常。</param>
    public BenchPanelHarness(
        DbcDocument? doc = null, string? layoutPath = null, bool attachDbc = true,
        DbcEncodeService? encoder = null)
    {
        _layoutFile = layoutPath
            ?? Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");

        Dbc = new DbcService(NullLogger<DbcService>.Instance);
        if (attachDbc) Dbc.SetCurrentForTests(doc ?? Doc(StatusMessage(), MuxMessage()));

        SendService.ActiveChannel = new StubChannel(Channel);
        Scheduler = new BenchCyclicScheduler(
            Timers, encoder ?? new DbcEncodeService(), SendService, Hub,
            NullLogger<BenchCyclicScheduler>.Instance, () => Now);

        // VM 与用例必须读写同一个 store 实例，否则断言落盘内容会读到另一份缓存/文件状态。
        Store = new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, _layoutFile);
        Vm = new BenchPanelViewModel(
            Dbc,
            Store,
            Scheduler,
            Hub,
            SendService,
            NullLogger<BenchPanelViewModel>.Instance,
            Prompt,
            () => Now);
    }

    public FakeTimerFactory Timers { get; } = new();
    public FakeSendService SendService { get; } = new();
    public BenchFrameHub Hub { get; } = new();
    public FakePrompt Prompt { get; } = new();
    public DbcService Dbc { get; }
    public BenchCyclicScheduler Scheduler { get; }
    public BenchPanelViewModel Vm { get; }

    public ChannelId Channel { get; } = new(0x51);

    public string LayoutPath => _layoutFile;

    /// <summary>VM 用的同一个 store 实例（断言落盘内容时复用，避免读到不同文件）。</summary>
    public BenchPanelStore Store { get; }

    /// <summary>换当前 DBC 文档。刻意不触发 <see cref="DbcService.DbcLoaded"/>：重载由用例显式调 VM。</summary>
    public void SetDbc(DbcDocument doc) => Dbc.SetCurrentForTests(doc);

    /// <summary>hub 当前订阅集（重载后必须按新帧键重订阅）。</summary>
    public IReadOnlyList<BenchFrameKey> HubSubscription => Hub.Subscriptions;

    /// <summary>当前注入时钟（本机 TickCount64 + 测试推进量）。</summary>
    public long Now => Environment.TickCount64 + _offsetMs;

    /// <summary>推进注入时钟，用来跨过停更阈值。</summary>
    public void Advance(long ms) => _offsetMs += ms;

    /// <summary>默认报文 BMS_Status：SOC(0|16, factor 0.1) + Fault(16|8)。</summary>
    public static Message StatusMessage(uint? cycleMs = null) => new(
        0x3A1u, "BMS_Status", 8, "ECU",
        new[]
        {
            Sig("SOC", 0, 16, factor: 0.1, max: 6553.5),
            Sig("Fault", 16, 8),
        },
        false, null, GenMsgCycleTimeMs: cycleMs);

    /// <summary>mux 报文：Mode 选择器；MuxA 属于分支 1，MuxB 属于分支 3。</summary>
    public static Message MuxMessage() => new(
        0x3A3u, "BMS_Mux", 8, "ECU",
        new[]
        {
            Sig("Mode", 0, 8, isMuxor: true, max: 3),
            Sig("MuxA", 8, 8, isMuxed: true, muxValue: 1),
            Sig("MuxB", 16, 8, isMuxed: true, muxValue: 3),
        },
        true, 0);

    public static DbcDocument Doc(params Message[] messages) => new(
        Version: "",
        Nodes: Array.Empty<Node>(),
        Messages: messages,
        MessagesById: messages.ToDictionary(m => m.Id),
        ValueTables: new Dictionary<string, ValueTable>());

    /// <summary>扁平报文构造：同一报文的多个信号按 16 位步长排布。</summary>
    public static DbcDocument Doc(
        IEnumerable<(uint Id, string MessageName, string SignalName)> signals, double factor = 0.1)
    {
        var messages = signals
            .GroupBy(s => (s.Id, s.MessageName))
            .Select(g => new Message(
                g.Key.Id, g.Key.MessageName, 8, "ECU",
                g.Select((s, i) => Sig(s.SignalName, (ushort)(i * 16), 16, factor: factor))
                    .ToArray(),
                false, null))
            .ToArray();
        return Doc(messages);
    }

    internal static Signal Sig(
        string name, ushort startBit, byte length,
        double factor = 1, double min = 0, double max = 255,
        bool isMuxor = false, bool isMuxed = false, ushort? muxValue = null)
        => new(
            name, startBit, length, ByteOrder.LittleEndian, DbcValueType.Unsigned,
            factor, 0, min, max, "", Array.Empty<string>(),
            IsMultiplexor: isMuxor, IsMultiplexed: isMuxed, MultiplexValue: muxValue);

    /// <summary>把一帧 ECU 数据灌进 hub 作为 BMS_Status 的基线。</summary>
    public void PushBaseline(byte[] data) => PushBaseline("BMS_Status", data);

    public void PushBaseline(string messageName, byte[] data)
    {
        var message = (Dbc.Current ?? throw new InvalidOperationException("DBC not loaded"))
            .Messages.First(m => m.Name == messageName);
        var key = BenchCyclicScheduler.FrameKeyOf(message, Channel);
        Hub.SetSubscriptions(new[] { key });
        Hub.OnFrame(new CanFrame(
            new CanId(key.RawId, key.IsExtended ? FrameFormat.Extended : FrameFormat.Standard),
            data, FrameFlags.None, Channel, default));
    }

    /// <summary>
    /// 添加一张指定形态的监视卡并物化。走 VM 的公开添加路径，保证订阅与落盘接线一致。
    /// 默认报文 BMS_Status 的 SOC 信号（0|16，factor 0.1，range 0..6553.5）。
    /// </summary>
    public BenchCardViewModel AddMonitorCard(BenchControlKind? kind = null)
    {
        Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Mon);
        var card = Vm.Groups.SelectMany(g => g.Cards).Last(c => c.SignalName == "SOC");
        if (kind is { } k) card.UserControlKind = k;
        return card;
    }

    /// <summary>
    /// 添加一张指定形态的控制卡并物化。默认 BMS_Status 的 Fault（长度 8、factor 1），
    /// 控制卡默认推导为 Numeric——这样「用户选了图形形态」与「生效形态落回可写控件」
    /// 可以区分开。SOC 的 factor 是 0.1，默认推导为 Slider，不适合做这条断言。
    /// </summary>
    public BenchCardViewModel AddControlCard(BenchControlKind? kind = null)
    {
        Vm.AddSignals(new[] { (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
        var card = Vm.Groups.SelectMany(g => g.Cards).Last(c => c.SignalName == "Fault");
        if (kind is { } k) card.UserControlKind = k;
        return card;
    }

    /// <summary>
    /// 用同一条报文、同一信号名，但换量程重新灌 DBC 并触发重绑。
    /// <see cref="BenchPanelViewModel.HandleDbcLoaded(DbcDocument)"/> 是既有 public 入口，
    /// 生产路径由 <c>DbcService.DbcLoaded</c> 经 UI 投递调用它。
    /// </summary>
    public void ReloadDbcWithRange(double min, double max)
    {
        var message = StatusMessage() with
        {
            Signals = new[]
            {
                Sig("SOC", 0, 16, factor: 0.1, min: min, max: max),
                Sig("Fault", 16, 8),
            },
        };
        var doc = Doc(message);
        SetDbc(doc);
        Vm.HandleDbcLoaded(doc);
    }

    /// <summary>
    /// 添加一张趋势监视卡并挂上叠加信号。主信号按名字在整份 DBC 里定位报文
    /// （不硬编码 CanId：MuxA/MuxB 在 mux 报文里，SOC/Fault 在 BMS_Status 里），
    /// 叠加信号在同一报文内按名字解析（不在报文内则该线写缺口）。
    /// </summary>
    public BenchCardViewModel AddTrendCardWithOverlay(string mainSignal, string overlaySignal)
    {
        var doc = Dbc.Current ?? throw new InvalidOperationException("DBC not loaded");
        var owner = doc.Messages.First(m => m.Signals.Any(s => s.Name == mainSignal));

        Vm.AddSignals(new[] { (owner.Id, mainSignal) }, BenchCardRole.Mon);
        var card = Vm.Groups.SelectMany(g => g.Cards).Last(c => c.SignalName == mainSignal);
        card.UserControlKind = BenchControlKind.Trend;
        card.SetOverlaySignals(new[] { overlaySignal });
        card.ResolveTrendSignals(owner);
        return card;
    }

    /// <summary>
    /// 按 mux 报文编码一帧推给 hub：Mode = <paramref name="mode"/>，
    /// MuxA/MuxB 都填非零值，便于断言「哪条线被采到」。
    /// </summary>
    public void PushMuxBaseline(int mode)
    {
        // Mode 在 byte0；MuxA 在 byte1（分支 1）；MuxB 在 byte2（分支 3）。
        var data = new byte[] { (byte)mode, 0x11, 0x22, 0, 0, 0, 0, 0 };
        PushBaseline("BMS_Mux", data);
    }

    /// <summary>
    /// 用同名报文、同名信号但改 StartBit 的定义重新灌 DBC 并触发重绑，
    /// 用来制造「主信号位越界不可解码」而叠加信号仍然正常的场景。
    /// </summary>
    public void ReloadDbcWithSignalShift(string signalName, ushort startBit)
    {
        var message = StatusMessage() with
        {
            Signals = StatusMessage().Signals
                .Select(s => s.Name == signalName
                    ? Sig(s.Name, startBit, 16, factor: 0.1, max: 6553.5)
                    : s)
                .ToArray(),
        };
        var doc = Doc(message);
        SetDbc(doc);
        Vm.HandleDbcLoaded(doc);
    }

    /// <summary>移除 hub 中全部快照，模拟「报文还没到」。</summary>
    public void DropFrameSnapshot() => Hub.Clear();

    /// <summary>
    /// 切到另一个通道并驱动检测。通道变化只在
    /// <see cref="BenchPanelViewModel.PollSchedulerStatus"/> 里被 <c>EnsureChannelSubscriptions</c> 发现。
    /// </summary>
    public void SwitchChannel()
    {
        SendService.ActiveChannel = new StubChannel(new ChannelId(0x52));
        Vm.PollSchedulerStatus();
    }

    public void Dispose()
    {
        Scheduler.Dispose();
        try { if (File.Exists(_layoutFile)) File.Delete(_layoutFile); } catch { /* best effort */ }
    }
}

/// <summary>可门控的模态框替身：<see cref="Gate"/> 非空时 ShowAsync 挂起等测试放行。</summary>
internal sealed class FakePrompt : IMessageBoxPrompt
{
    public MessageBoxResult Result { get; set; } = MessageBoxResult.Yes;
    public TaskCompletionSource<MessageBoxResult>? Gate { get; set; }
    public string? LastMessage { get; private set; }
    public int ShowCount { get; private set; }

    public async Task<MessageBoxResult> ShowAsync(string title, string message, Window? owner)
    {
        LastMessage = message;
        ShowCount++;
        if (Gate is not null) return await Gate.Task.ConfigureAwait(false);
        return Result;
    }

    public Task<MessageBoxResult> ShowInformationAsync(string title, string message, Window? owner)
        => Task.FromResult(MessageBoxResult.OK);

    public bool Confirm(string title, string message, Window? owner)
        => Result == MessageBoxResult.Yes;
}
