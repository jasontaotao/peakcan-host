using FluentAssertions;
using PeakCan.Host.App.Tests.TestKit;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Context;

public class EvidenceLocatorTests
{
    // 最小 DBC 文档：MessagesById 的键是合并了 IDE 位的 32 位 ID。
    private static DbcDocument Doc(params Message[] messages)
        => new("test", Array.Empty<Node>(), messages,
               messages.ToDictionary(m => m.Id),
               new Dictionary<string, ValueTable>());

    private static Signal Sig(string name)
        => new(name, StartBit: 0, Length: 8, Order: ByteOrder.LittleEndian,
               ValueType: PeakCan.HIL.Core.Dbc.ValueType.Unsigned, Factor: 1.0, Offset: 0.0,
               Min: 0, Max: 0, Unit: "", Receivers: Array.Empty<string>(),
               IsMultiplexor: false, IsMultiplexed: false, MultiplexValue: null);

    private static Message Msg(uint id, string name, params Signal[] signals)
        => new(id, name, Dlc: 8, Sender: "ECU1", Signals: signals,
               IsMultiplexed: false, MultiplexorSignalIndex: null);

    private static CanFrame Frame(uint id, byte value)
        => new(new CanId(id, FrameFormat.Standard), new[] { value }, FrameFlags.None,
               new ChannelId(0x51), Timestamp.FromMicroseconds(1_000_000UL));

    private static CanFrame FrameOn(ushort channel, uint id, byte value)
        => new(new CanId(id, FrameFormat.Standard), new[] { value }, FrameFlags.None,
               new ChannelId(channel), Timestamp.FromMicroseconds(1_000_000UL));

    private static TraceEntry Entry(uint id, ushort channel, ulong micros)
        => new()
        {
            Timestamp = Timestamp.FromMicroseconds(micros),
            Channel = new ChannelId(channel),
            Id = new CanId(id, FrameFormat.Standard),
            Dlc = 1,
            DataHex = "01",
            Data = new byte[] { 0x01 },
        };

    /// <summary>测试装置：context + 两个 VM + 会话 + 两个发布者 + 定位器。</summary>
    private sealed record Rig(
        WorkspaceContext Context,
        TraceViewModel Trace,
        SignalViewModel Signal,
        EvidenceSourceIdProvider SourceId,
        TraceSelectionPublisher TracePublisher,
        SignalSelectionPublisher SignalPublisher,
        EvidenceLocator Locator) : IDisposable
    {
        public void Dispose()
        {
            Locator.Dispose();
            TracePublisher.Dispose();
            SignalPublisher.Dispose();
        }
    }

    private static Rig NewRig(DbcDocument? dbc = null)
    {
        var context = new WorkspaceContext();
        var sourceId = new EvidenceSourceIdProvider();
        sourceId.BeginSession();

        TraceViewModel trace;
        if (dbc is null)
        {
            trace = new TraceViewModel();
        }
        else
        {
            var service = new PeakCan.Host.Analysis.Dbc.DbcService(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PeakCan.Host.Analysis.Dbc.DbcService>.Instance);
            service.SetCurrentForTests(dbc);
            trace = new TraceViewModel(service);
        }

        var signal = new SignalViewModel();
        return new Rig(
            context, trace, signal, sourceId,
            new TraceSelectionPublisher(context, trace, sourceId, "trace"),
            new SignalSelectionPublisher(context, signal, sourceId, "signal.data"),
            new EvidenceLocator(context, trace, signal));
    }

    /// <summary>
    /// 2b §9.1#7：Trace 选中帧 → context 广播 → Signal 定位到对应行。
    /// 定位按 (MessageName, SignalName) 键，不按对象引用。
    /// </summary>
    [Fact]
    public void Trace_Selection_Locates_Signal_Row()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"))));

        rig.Signal.ApplyFrame(Frame(0x100, 1), Msg(0x100, "M1", Sig("Speed"), Sig("Rpm")));
        rig.Signal.DrainPendingForTest();   // internal，测试项目有 InternalsVisibleTo

        // 走真实发布链路：Trace 选中 → TraceSelectionPublisher → context → locator
        rig.Trace.SelectedEntry = Entry(0x100, 0x51, 1_000_000UL);

        rig.Signal.SelectedSignalKey.Should().Be(TestSignalKeys.Key("M1", "Speed"),
            "定位器应查 DBC 把 CanId 补成消息名再选行");
    }

    [Fact]
    public void Trace_Selection_Locates_Signal_Row_On_Evidence_Channel()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));
        var msg = Msg(0x100, "M1", Sig("Speed"));
        rig.Signal.ApplyFrame(FrameOn(0x51, 0x100, 1), msg);
        rig.Signal.ApplyFrame(FrameOn(0x52, 0x100, 2), msg);
        rig.Signal.DrainPendingForTest();

        rig.Trace.SelectedEntry = Entry(0x100, 0x52, 1_000_000UL);

        rig.Signal.SelectedSignalKey.Should().Be(
            new SignalRowKey(new ChannelId(0x52), "M1", "Speed", false),
            "反向定位必须选中证据通道对应的那一行");
    }

    /// <summary>
    /// 2b §9.1#9：反向定位写对方 VM 时不得再次广播，否则 A→B→A 无限循环。
    /// 这条必须走真实发布链路——没有发布者的装置会让它假绿。
    /// </summary>
    [Fact]
    public void Reverse_Locate_Does_Not_Rebroadcast()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));

        // Trace 里放一帧，让 Signal→Trace 的反向定位有落点
        rig.Trace.AppendBatchCore(new[]
        {
            new CanFrame(new CanId(0x100, FrameFormat.Standard), new byte[] { 0x01 },
                         FrameFlags.None, new ChannelId(0x51),
                         Timestamp.FromMicroseconds(1_000_000UL)),
        });

        rig.Signal.ApplyFrame(Frame(0x100, 1), Msg(0x100, "M1", Sig("Speed")));
        rig.Signal.DrainPendingForTest();

        var broadcasts = 0;
        rig.Context.SelectedEvidenceChanged += _ => broadcasts++;

        // Signal 选中 → SignalSelectionPublisher → context → locator → Trace.SelectedEntry
        // → TraceSelectionPublisher 若未被抑制就会再发一次，形成回环。
        rig.Signal.SelectedSignalKey = TestSignalKeys.Key("M1", "Speed");

        broadcasts.Should().Be(1,
            "Signal 侧选中只该广播一次；定位器写入 Trace 时不得触发第二轮");
    }

    /// <summary>
    /// 2b 回归：清空选中只该广播一次「无选中」。
    /// <para>
    /// 链路：用户置 null → 发布者 <c>ClearSelectedEvidence</c>（第 1 次）→ 定位器
    /// 收到 null，在抑制块里把两个 VM 都置 null → 那次写入触发发布者的
    /// <c>ClearSelectedEvidence</c>，而它<b>不受抑制</b>，于是再广播一次。
    /// 实测重入计数 = 2；<c>ClearSelectedEvidence</c> 加了幂等守卫后收敛到 1。
    /// </para>
    /// <para>
    /// 为什么不做成「让 ClearSelectedEvidence 也受抑制」：抑制的语义是「这次写入
    /// 不算数」，而清空选中必须算数——定位器正是靠它把对方视图也清掉。正确做法是
    /// 幂等，不是抑制。
    /// </para>
    /// </summary>
    [Fact]
    public void Clearing_Selection_Broadcasts_Null_Exactly_Once()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));
        var msg = Msg(0x100, "M1", Sig("Speed"));
        rig.Signal.ApplyFrame(Frame(0x100, 1), msg);
        rig.Signal.DrainPendingForTest();
        rig.Trace.SelectedEntry = Entry(0x100, 0x51, 1_000_000UL);

        var nulls = 0;
        rig.Context.SelectedEvidenceChanged += e => { if (e is null) nulls++; };

        rig.Trace.SelectedEntry = null;

        nulls.Should().Be(1, "一次用户清空只该产生一条「无选中」广播，重入不得重复发");
    }

    // ============ §6.4 I3：失败文案必须能到 UI ============

    /// <summary>
    /// 2b I3（子 spec §6.4 line 489）：定位失败必须写进视图的页头文案。
    /// <para>
    /// 只写 <c>WorkspaceContext.LastLocateFailure</c> 不够——那个属性在 UI 层
    /// 没有消费者，用户什么都看不到。文案要落到两个 VM 的
    /// <c>LocateFailureText</c> 上，视图才绑得到。
    /// </para>
    /// </summary>
    [Fact]
    public void Locate_Failure_Reaches_The_View_Header_Text()
    {
        using var rig = NewRig();   // 无 DBC

        rig.Context.PublishTraceEvidence(new EvidenceRef(
            rig.SourceId.Current, 0x51, 1_000_000UL, "trace",
            FrameIdRaw: 0x100, FrameIsExtended: false));

        rig.Signal.LocateFailureText.Should().Contain("未加载 DBC",
            "失败文案必须落到视图能绑的属性上，否则用户看不到");
        rig.Trace.LocateFailureText.Should().Contain("未加载 DBC");
    }

    /// <summary>
    /// 2b I3：定位成功后页头文案必须清掉，不能一直挂着上一次的失败。
    /// </summary>
    [Fact]
    public void Successful_Locate_Clears_The_Header_Text()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));

        // 先制造一次失败（表格里还没有该行）
        rig.Context.PublishTraceEvidence(new EvidenceRef(
            rig.SourceId.Current, 0x51, 1_000_000UL, "trace",
            FrameIdRaw: 0x100, FrameIsExtended: false));
        rig.Signal.LocateFailureText.Should().NotBeEmpty("先决条件：失败文案已写上");

        // 补上数据后再定位一次
        rig.Signal.ApplyFrame(Frame(0x100, 1), Msg(0x100, "M1", Sig("Speed")));
        rig.Signal.DrainPendingForTest();
        rig.Context.PublishTraceEvidence(new EvidenceRef(
            rig.SourceId.Current, 0x51, 2_000_000UL, "trace",
            FrameIdRaw: 0x100, FrameIsExtended: false));

        rig.Signal.SelectedSignalKey.Should().Be(TestSignalKeys.Key("M1", "Speed"));
        rig.Signal.LocateFailureText.Should().BeEmpty("定位成功后失败文案必须清掉");
        rig.Trace.LocateFailureText.Should().BeEmpty();
    }

    // ============ §9.1#11：帧级/行级失败不得写进 unresolved ============

    /// <summary>
    /// 2b §9.1#11-a：DBC 未加载 → 帧级失败，给出原因，**不写 unresolved**。
    /// 写 unresolved 会让同源的其它合法证据一起失效。
    /// </summary>
    [Fact]
    public void Locate_Without_Dbc_Reports_Reason_But_Not_Unresolved()
    {
        using var rig = NewRig();   // 无 DBC

        rig.Context.PublishTraceEvidence(new EvidenceRef(
            rig.SourceId.Current, 0x51, 1_000_000UL, "trace",
            FrameIdRaw: 0x100, FrameIsExtended: false));

        rig.Signal.SelectedSignalKey.Should().BeNull("DBC 未加载，不知道要定位到哪个信号");
        rig.Context.LastLocateFailure.Should().Contain("未加载 DBC");
        rig.Context.Unresolved.Should().BeEmpty(
            "帧级失败不得写源级 unresolved——同源其它帧还是好的");
    }

    /// <summary>
    /// 2b §9.1#11-b：ID 不在 DBC 中 → 帧级失败，原因与「未加载 DBC」不同。
    /// </summary>
    [Fact]
    public void Locate_With_Unknown_Id_Reports_Distinct_Reason()
    {
        using var rig = NewRig(Doc(Msg(0x200, "Other", Sig("X"))));

        rig.Context.PublishTraceEvidence(new EvidenceRef(
            rig.SourceId.Current, 0x51, 1_000_000UL, "trace",
            FrameIdRaw: 0x100, FrameIsExtended: false));

        rig.Context.LastLocateFailure.Should().Contain("0x100").And.Contain("不在当前 DBC 中");
        rig.Context.LastLocateFailure.Should().NotContain("未加载");
        rig.Context.Unresolved.Should().BeEmpty();
    }

    /// <summary>
    /// 2b §9.1#11-c：DBC 里有这个报文，但报文没有任何信号 → 帧级失败。
    /// 与「ID 不在 DBC」不同：ID 是认识的，只是它解不出信号。
    /// </summary>
    [Fact]
    public void LocateSignal_Message_Without_Signals_Reports_Frame_Level_Failure()
    {
        using var rig = NewRig(Doc(Msg(0x100, "Empty", Array.Empty<Signal>())));

        rig.Context.PublishTraceEvidence(new EvidenceRef(
            rig.SourceId.Current, 0x51, 1_000_000UL, "trace",
            FrameIdRaw: 0x100, FrameIsExtended: false));

        rig.Signal.SelectedSignalKey.Should().BeNull();
        rig.Context.LastLocateFailure.Should().Contain("Empty").And.Contain("没有信号");
        rig.Context.Unresolved.Should().BeEmpty();
    }

    /// <summary>
    /// 2b §9.1#11-c：**走 Trace → Signal 定位路径**，目标行被搜索过滤掉。
    /// <para>
    /// 这条必须从 <see cref="EvidenceLocator.LocateSignal"/> 进入——它测的是
    /// <c>SelectSignalByKey</c> 返回 false 那一支。若写成「Signal 自己选了一个
    /// 被过滤的行」，走的是 SignalSelectionPublisher，覆盖的是另一条分支，
    /// 定位器里的行级失败分支就零覆盖了。
    /// </para>
    /// </summary>
    [Fact]
    public void LocateSignal_Target_Row_Filtered_Out_Reports_Row_Level_Failure()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"))));

        var msg = Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"));
        rig.Signal.ApplyFrame(Frame(0x100, 1), msg);
        rig.Signal.DrainPendingForTest();

        // 定位器会选中消息里的第一个信号（Speed），所以要让 Speed 被过滤掉
        // 才能命中失败分支——只留 Rpm。
        rig.Signal.SearchText = "Rpm";

        rig.Context.PublishTraceEvidence(new EvidenceRef(
            rig.SourceId.Current, 0x51, 1_000_000UL, "trace",
            FrameIdRaw: 0x100, FrameIsExtended: false));

        rig.Signal.SelectedSignalKey.Should().BeNull("目标行不在 FilteredSignals 里");
        rig.Context.LastLocateFailure.Should().Contain("被搜索过滤");
        rig.Context.LastLocateFailure.Should().NotContain("尚未出现在表格中",
            "被过滤和还没解码是两回事，文案不能混");
        rig.Context.Unresolved.Should().BeEmpty("行级失败不得写源级 unresolved");
    }

    /// <summary>
    /// 2b §9.1#11-d：**走 Trace → Signal 定位路径**，DBC 有该消息但表格里还没有该行
    /// （帧还没解码出来）。文案与「被过滤」不同。
    /// </summary>
    [Fact]
    public void LocateSignal_Target_Row_Not_Yet_Decoded_Reports_Distinct_Failure()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));

        // 不给 Signal 推任何帧——表格是空的，但 DBC 里有 M1.Speed
        rig.Context.PublishTraceEvidence(new EvidenceRef(
            rig.SourceId.Current, 0x51, 1_000_000UL, "trace",
            FrameIdRaw: 0x100, FrameIsExtended: false));

        rig.Signal.SelectedSignalKey.Should().BeNull();
        rig.Context.LastLocateFailure.Should().Contain("尚未出现在表格中");
        rig.Context.Unresolved.Should().BeEmpty();
    }

    /// <summary>
    /// 2b §9.1#11-f：**Trace 侧帧级失败**——Signal 选中行反查 Trace，但目标帧不在
    /// Entries 里。「尚未收到」与「已被淘汰」文案必须不同（子 spec §6.4 三档表）。
    /// </summary>
    [Fact]
    public void LocateTrace_Missing_Frame_Reports_Not_Yet_Received()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));

        // Trace 里没有任何帧
        rig.Context.PublishSignalEvidence(new EvidenceRef(
            rig.SourceId.Current, 0x51, 1_000_000UL, "signal.data",
            FrameIdRaw: 0x100, FrameIsExtended: false,
            MessageName: "M1", SignalName: "Speed",
            // 4d：信号侧证据必须显式标 Origin——默认 Trace 会走「帧 → 信号」，方向反了。
            Origin: EvidenceOrigin.Signal));

        rig.Trace.SelectedEntry.Should().BeNull();
        rig.Context.LastLocateFailure.Should().Contain("尚未出现在 Trace 窗口中");
        rig.Context.LastLocateFailure.Should().NotContain("已被 MaxRows 淘汰");
        rig.Context.Unresolved.Should().BeEmpty("帧级失败不得写源级 unresolved");
    }

    /// <summary>
    /// 2b §9.1#11-g：目标帧**已被淘汰**——Trace 里有同 ID 同通道、但时间戳更新的行，
    /// 说明目标帧曾经存在过、被 FIFO 挤掉了。文案区别于「尚未收到」。
    /// </summary>
    [Fact]
    public void LocateTrace_Evicted_Frame_Reports_Eviction()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));

        // Trace 里放一帧更新的（时间戳 2s），证据指向更早的 1s —— 说明 1s 那帧已被挤掉
        rig.Trace.AppendBatchCore(new[]
        {
            new CanFrame(new CanId(0x100, FrameFormat.Standard), new byte[] { 0x02 },
                         FrameFlags.None, new ChannelId(0x51),
                         Timestamp.FromMicroseconds(2_000_000UL)),
        });

        rig.Context.PublishSignalEvidence(new EvidenceRef(
            rig.SourceId.Current, 0x51, 1_000_000UL, "signal.data",
            FrameIdRaw: 0x100, FrameIsExtended: false,
            MessageName: "M1", SignalName: "Speed",
            // 4d：信号侧证据必须显式标 Origin——默认 Trace 会走「帧 → 信号」，方向反了。
            Origin: EvidenceOrigin.Signal));

        rig.Trace.SelectedEntry.Should().BeNull("不得滚到近似帧");
        rig.Context.LastLocateFailure.Should().Contain("已被 MaxRows 淘汰");
        rig.Context.Unresolved.Should().BeEmpty();
    }

    /// <summary>
    /// 2b §9.1#11-e：Signal 行被 Reset（换 DBC）清掉 → 行级失败，文案与「被过滤」不同。
    /// <para>
    /// 这条测的是 Signal 侧发布者自身的检测（Reset 后选中键指向的文档已没了），
    /// 与上面两条的定位器路径互补。
    /// </para>
    /// </summary>
    [Fact]
    public void Locate_Signal_Row_After_Reset_Reports_Distinct_Failure()
    {
        using var rig = NewRig();

        var msg = Msg(0x100, "M1", Sig("Speed"));
        rig.Signal.ApplyFrame(Frame(0x100, 1), msg);
        rig.Signal.DrainPendingForTest();

        rig.Signal.Reset();                  // 换 DBC 走 Reset
        rig.Signal.SelectedSignalKey = TestSignalKeys.Key("M1", "Speed");

        rig.Context.LastLocateFailure.Should().Contain("已不存在");
        rig.Context.Unresolved.Should().BeEmpty();
    }

    // ============ M1：帧格式必须参与匹配 ============

    /// <summary>
    /// 2b M1：同 Raw、同通道、同时间戳，但一标准一扩展——必须按格式区分。
    /// <see cref="CanId"/> 的定义明确「同 Raw、不同 Format 是不同标识」。
    /// </summary>
    [Fact]
    public void LocateTrace_Distinguishes_Standard_From_Extended_With_Same_Raw()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));

        // 两帧：同 Raw、同通道、同时间戳，只有格式不同
        rig.Trace.AppendBatchCore(new[]
        {
            new CanFrame(new CanId(0x100, FrameFormat.Standard), new byte[] { 0x01 },
                         FrameFlags.None, new ChannelId(0x51),
                         Timestamp.FromMicroseconds(1_000_000UL)),
            new CanFrame(new CanId(0x100, FrameFormat.Extended), new byte[] { 0x02 },
                         FrameFlags.None, new ChannelId(0x51),
                         Timestamp.FromMicroseconds(1_000_000UL)),
        });

        rig.Context.PublishSignalEvidence(new EvidenceRef(
            rig.SourceId.Current, 0x51, 1_000_000UL, "signal.data",
            FrameIdRaw: 0x100, FrameIsExtended: true,
            MessageName: "M1", SignalName: "Speed",
            // 4d：信号侧证据必须显式标 Origin——默认 Trace 会走「帧 → 信号」，方向反了。
            Origin: EvidenceOrigin.Signal));

        rig.Trace.SelectedEntry.Should().NotBeNull("扩展帧那一行应当被选中");
        rig.Trace.SelectedEntry!.Id.Format.Should().Be(FrameFormat.Extended,
            "同 Raw 时不能选到标准帧那一行");
        rig.Trace.SelectedEntry.Data[0].Should().Be(0x02);
    }

    // ============ §9.1#12：源级 unresolved 只由源卸载触发 ============

    /// <summary>
    /// 2b §9.1#12：源级 unresolved 只由源卸载/删除触发，与帧级失败严格分开。
    /// <para>
    /// 断言用「广播前后 LastLocateFailure 不变」而不是「为 null」——后者在一个
    /// 新装置里恒真，证不了「这次没产生帧级失败」。这里先制造一次真实的帧级失败，
    /// 再证明源级跳过不会覆盖它。
    /// </para>
    /// </summary>
    [Fact]
    public void Source_Unload_Marks_Unresolved_And_Blocks_Locating()
    {
        // 先用一个没有 DBC 的装置制造一次帧级失败
        using var rig = NewRig();

        rig.Context.PublishTraceEvidence(new EvidenceRef(
            rig.SourceId.Current, 0x51, 1_000_000UL, "trace",
            FrameIdRaw: 0x100, FrameIsExtended: false));
        rig.Context.LastLocateFailure.Should().Contain("未加载 DBC");
        var failureBefore = rig.Context.LastLocateFailure;

        // 源卸载后再发证据：locator 应直接跳过，不改动失败原因
        rig.Context.MarkUnresolved(rig.SourceId.Current);
        rig.Context.Unresolved.Should().Contain(rig.SourceId.Current);

        rig.Context.PublishTraceEvidence(new EvidenceRef(
            rig.SourceId.Current, 0x51, 2_000_000UL, "trace",
            FrameIdRaw: 0x101, FrameIsExtended: false));

        rig.Context.LastLocateFailure.Should().Be(failureBefore,
            "源级 unresolved 的证据直接跳过定位，不产生也不清除帧级失败");
    }

    /// <summary>
    /// 2b §6.4「源失效时证据保留」：`MarkUnresolved` 不得清空 `SelectedEvidence`。
    /// §7.1 的原文是「停止跟随」，不是「忘掉」——用户还要能追查「我上次选的是哪一帧」。
    /// </summary>
    [Fact]
    public void MarkUnresolved_Keeps_Selected_Evidence()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));

        rig.Trace.SelectedEntry = Entry(0x100, 0x51, 1_000_000UL);
        var evidence = rig.Context.SelectedEvidence;
        evidence.Should().NotBeNull();

        rig.Context.MarkUnresolved(rig.SourceId.Current);

        rig.Context.SelectedEvidence.Should().BeSameAs(evidence,
            "源失效只是停止跟随，证据本身要留着供用户追查");
        rig.Context.IsUnresolved(evidence!).Should().BeTrue("但要能查出来它已失效");
    }

    /// <summary>
    /// 2b（复审 Important，原记 M2）：目标帧被 Trace 过滤隐藏时必须报出来，
    /// 不能「报成功但表格不动」。
    /// <para>
    /// DataGrid 绑的是 <c>EntriesView</c>（过滤后视图），而定位器原先扫
    /// <c>Entries</c>（全量）。目标帧被过滤隐藏时，定位器找到并写了
    /// <c>SelectedEntry</c>，但界面上既没有选中也没有任何提示——正是 §8
    /// 反复禁止的「什么都不发生冒充成功」。
    /// </para>
    /// <para>
    /// 不能简单把扫描对象换成 <c>EntriesView</c>：那样「被过滤隐藏」（清过滤就有）
    /// 与「已被淘汰」（等不回来）会落进同一条文案，违反 §6.4 line 487。
    /// </para>
    /// </summary>
    [Fact]
    public void LocateTrace_Target_Hidden_By_Filter_Reports_Row_Level_Failure()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));

        rig.Trace.AppendBatchCore(new[]
        {
            new CanFrame(new CanId(0x100, FrameFormat.Standard), new byte[] { 0x01 },
                         FrameFlags.None, new ChannelId(0x51),
                         Timestamp.FromMicroseconds(1_000_000UL)),
            new CanFrame(new CanId(0x200, FrameFormat.Standard), new byte[] { 0x02 },
                         FrameFlags.None, new ChannelId(0x51),
                         Timestamp.FromMicroseconds(2_000_000UL)),
        });

        // 过滤只留 0x200 —— 目标帧 0x100 被隐藏
        rig.Trace.IdListText = "0x200";
        rig.Trace.EntriesView.Count.Should().Be(1, "先决条件：0x100 被过滤隐藏");
        rig.Trace.Entries.Should().HaveCount(2, "先决条件：帧还在 Entries 里");

        rig.Context.PublishSignalEvidence(new EvidenceRef(
            rig.SourceId.Current, 0x51, 1_000_000UL, "signal.data",
            FrameIdRaw: 0x100, FrameIsExtended: false,
            MessageName: "M1", SignalName: "Speed",
            // 4d：信号侧证据必须显式标 Origin——默认 Trace 会走「帧 → 信号」，方向反了。
            Origin: EvidenceOrigin.Signal));

        rig.Context.LastLocateFailure.Should().NotBeNull(
            "目标帧被过滤隐藏时必须告诉用户——否则就是「什么都不发生冒充成功」");
        rig.Context.LastLocateFailure.Should().Contain("过滤",
            "「被过滤」（清过滤就有）与「已被淘汰」（等不回来）文案必须不同");
        rig.Trace.SelectedEntry.Should().BeNull(
            "不能选中一个用户根本看不见的行，那会让共享证据指向屏幕外的帧");
    }

    /// <summary>
    /// 源恢复（MarkResolved）时失效提示必须撤掉，不能永远挂着。
    /// <c>UnresolvedChanged</c> 是双向事件——只写不清会让提示变成永久残留。
    /// </summary>
    [Fact]
    public void MarkResolved_Clears_The_Stale_Reason()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));

        rig.Trace.SelectedEntry = Entry(0x100, 0x51, 1_000_000UL);
        rig.Context.MarkUnresolved(rig.SourceId.Current);
        rig.Trace.EvidenceStaleText.Should().NotBeEmpty("先决条件：已进入失效态");

        rig.Context.MarkResolved(rig.SourceId.Current);

        rig.Trace.EvidenceStaleText.Should().BeEmpty(
            "源恢复了失效提示就该撤——UnresolvedChanged 是双向事件");
    }

    /// <summary>
    /// 2b（复审 Minor）：淘汰判据必须比帧格式。
    /// 同号的标准帧与扩展帧是两条不同报文——只有标准帧更新时，定位扩展帧
    /// 应报「尚未收到」（等等就有），不能误报成「已被淘汰」（等不回来）。
    /// </summary>
    [Fact]
    public void Eviction_Heuristic_Does_Not_Confuse_Standard_With_Extended()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));

        // 表里只有一条同号的标准帧，且时间戳比目标更新
        rig.Trace.AppendBatchCore(new[]
        {
            new CanFrame(new CanId(0x100, FrameFormat.Standard), new byte[] { 0x01 },
                         FrameFlags.None, new ChannelId(0x51),
                         Timestamp.FromMicroseconds(5_000_000UL)),
        });

        // 目标是一条同号的**扩展**帧
        rig.Context.PublishSignalEvidence(new EvidenceRef(
            rig.SourceId.Current, 0x51, 1_000_000UL, "signal.data",
            FrameIdRaw: 0x100, FrameIsExtended: true,
            MessageName: "M1", SignalName: "Speed",
            // 4d：信号侧证据必须显式标 Origin——默认 Trace 会走「帧 → 信号」，方向反了。
            Origin: EvidenceOrigin.Signal));

        rig.Context.LastLocateFailure.Should().NotBeNull();
        rig.Context.LastLocateFailure.Should().Contain("尚未",
            "同号的标准帧存在不代表扩展帧被淘汰——格式不同就是不同报文");
    }

    /// <summary>
    /// 2b（复审 Important）：源失效必须**看得见**。
    /// <para>
    /// 子 spec §6.4「源失效时证据保留」：视图层据此把该证据显示为失效样式。
    /// §7.1 要求用户能查出「我上次选的那一帧为什么现在定位不了了」。
    /// 之前 <c>UnresolvedChanged</c> 零订阅——失效只存在于内存，用户看不到任何提示。
    /// </para>
    /// <para>
    /// 失效文案必须走**独立通道**，不得借用 <c>LastLocateFailure</c>：§6.4 明确
    /// 要求源失效时「<c>LastLocateFailure</c> 保持原值」，两者是不同层级。
    /// </para>
    /// </summary>
    [Fact]
    public void Source_Unload_Reports_A_Visible_Stale_Reason_To_The_Views()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));

        rig.Trace.SelectedEntry = Entry(0x100, 0x51, 1_000_000UL);
        rig.Context.SelectedEvidence.Should().NotBeNull("先决条件：有证据");
        rig.Trace.EvidenceStaleText.Should().BeEmpty("先决条件：源还有效时不显示失效提示");

        rig.Context.MarkUnresolved(rig.SourceId.Current);

        rig.Trace.EvidenceStaleText.Should().NotBeEmpty(
            "源失效必须让用户看得见——这是 §6.4「视图层显示为失效样式」的落地");
        rig.Signal.EvidenceStaleText.Should().NotBeEmpty("两个视图都要显示");
        rig.Context.SelectedEvidence.Should().NotBeNull("证据保留（§6.4 裁决）");
    }

    /// <summary>
    /// 用户重新选中一条**有效**证据后，失效提示必须消失——否则它会永远挂着。
    /// </summary>
    [Fact]
    public void Picking_Valid_Evidence_Clears_The_Stale_Reason()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));

        rig.Trace.SelectedEntry = Entry(0x100, 0x51, 1_000_000UL);
        rig.Context.MarkUnresolved(rig.SourceId.Current);
        rig.Trace.EvidenceStaleText.Should().NotBeEmpty("先决条件：已进入失效态");

        // 新会话产生新 sourceId，用户选中的证据属于新源 → 有效
        rig.SourceId.BeginSession();
        rig.Trace.SelectedEntry = null;
        rig.Trace.SelectedEntry = Entry(0x100, 0x51, 2_000_000UL);

        rig.Trace.EvidenceStaleText.Should().BeEmpty("新源的有效证据不该顶着旧源的失效提示");
    }

    /// <summary>
    /// 2b §9.1#12：sourceId 与 viewInstanceId 不同域。
    /// 同一 sourceId 下 Trace 与 Signal 两个视图发的证据，viewInstanceId 各自正确。
    /// </summary>
    [Fact]
    public void Evidence_Carries_Source_Id_And_View_Instance_Id_Separately()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));

        var seen = new List<EvidenceRef>();
        rig.Context.SelectedEvidenceChanged += e => { if (e is not null) seen.Add(e); };

        rig.Trace.SelectedEntry = Entry(0x100, 0x51, 1_000_000UL);
        seen.Should().ContainSingle();
        seen[0].SourceId.Should().Be(rig.SourceId.Current);
        seen[0].ViewInstanceId.Should().Be("trace");

        rig.Signal.ApplyFrame(Frame(0x100, 1), Msg(0x100, "M1", Sig("Speed")));
        rig.Signal.DrainPendingForTest();
        rig.Signal.SelectedSignalKey = TestSignalKeys.Key("M1", "Speed");

        seen.Should().HaveCount(2);
        seen[1].SourceId.Should().Be(rig.SourceId.Current, "同一连接 = 同一 sourceId");
        seen[1].ViewInstanceId.Should().Be("signal.data", "发布者身份不同");
    }

    // ============ §9.1#13：Clear / 右键空白区必须广播「无选中」 ============

    /// <summary>
    /// 2b §9.1#13：Trace 选中被清空时 context 必须同步清空。
    /// 发布者若写成 `if (SelectedEntry is not { } e) return;`，这里会红——
    /// context 留着旧证据，Signal 侧仍显示已定位，两边脱节。
    /// </summary>
    [Fact]
    public void Clearing_Trace_Selection_Clears_Context_Evidence()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));

        var msg = Msg(0x100, "M1", Sig("Speed"));
        rig.Signal.ApplyFrame(Frame(0x100, 1), msg);
        rig.Signal.DrainPendingForTest();

        rig.Trace.SelectedEntry = Entry(0x100, 0x51, 1_000_000UL);
        rig.Context.SelectedEvidence.Should().NotBeNull();
        rig.Signal.SelectedSignalKey.Should().Be(TestSignalKeys.Key("M1", "Speed"), "Trace 选中已把 Signal 定位过去");

        // 等价于 Clear() 或右键空白区：视图把 SelectedItem 置 null → VM 置 null
        rig.Trace.SelectedEntry = null;

        rig.Context.SelectedEvidence.Should().BeNull(
            "Trace 侧选中没了，context 必须同步清空，否则 Signal 侧仍显示已定位");
        rig.Signal.SelectedSignalKey.Should().BeNull(
            "对方视图的选中也要一起清掉——只清 context 不清对方，界面上还亮着");
    }

    // ============ 4d §4.6：证据来源显式标记 ============

    [Fact]
    public void An_Evidence_Ref_Defaults_To_Trace_Origin()
    {
        // 默认值必须是 Trace：TraceSelectionPublisher 不传 Origin，行为必须零变化。
        var evidence = new EvidenceRef("src", 0x51, 1_000_000UL, "trace", FrameIdRaw: 0x100);

        evidence.Origin.Should().Be(EvidenceOrigin.Trace,
            "默认 Trace 让既有构造点零改动；改默认值会让 Signal→Trace 联动静默失效");
    }

    [Fact]
    public void The_Four_Origins_Are_Distinct()
    {
        // 9d 增加 UdsOffline：枚举是定位器分派的唯一依据，新增来源必须显式进守卫，
        // 不能靠 default 分支兜底而不自知。
        Enum.GetValues<EvidenceOrigin>().Should().BeEquivalentTo(
            [EvidenceOrigin.Trace, EvidenceOrigin.Signal, EvidenceOrigin.Uds, EvidenceOrigin.UdsOffline]);
    }

    // ============ 4d §4.7：按 Origin 分派 ============

    [Fact]
    public void Signal_Evidence_Still_Locates_The_Trace_Row()
    {
        // 回归：分派改成按 Origin 之后，信号侧证据仍走「信号 → 帧」。
        // 若 SignalSelectionPublisher 漏传 Origin: Signal，它会吃默认值 Trace，
        // 于是走「帧 → 信号」——方向反了，而**不会有任何异常**。
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));

        rig.Signal.ApplyFrame(Frame(0x100, 1), Msg(0x100, "M1", Sig("Speed")));
        rig.Signal.DrainPendingForTest();

        // SelectedSignalKey 是 (string Message, string Signal)? 的元组，不是独立 record。
        rig.Signal.SelectedSignalKey = TestSignalKeys.Key("M1", "Speed");

        rig.Context.SelectedEvidence.Should().NotBeNull("选中信号必须发布证据");
        rig.Context.SelectedEvidence!.Origin.Should().Be(EvidenceOrigin.Signal,
            "SignalSelectionPublisher 必须显式传 Origin: Signal，不能吃默认值 Trace");
    }

    [Fact]
    public void Trace_Evidence_Still_Locates_The_Signal_Row()
    {
        // 回归：帧侧证据仍走「帧 → 信号」，且不需要显式传 Origin（默认 Trace）。
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));

        rig.Signal.ApplyFrame(Frame(0x100, 1), Msg(0x100, "M1", Sig("Speed")));
        rig.Signal.DrainPendingForTest();

        rig.Trace.SelectedEntry = Entry(0x100, 0x51, 1_000_000UL);

        rig.Context.SelectedEvidence.Should().NotBeNull();
        rig.Context.SelectedEvidence!.Origin.Should().Be(EvidenceOrigin.Trace);
        rig.Signal.SelectedSignalKey.Should().NotBeNull(
            "帧侧证据定位后，信号表格必须选中对应行");
    }

    // ============ 4d §4.7：多实例定位 ============

    [Fact]
    public void A_Locate_Failure_Lands_On_The_Active_Instance()
    {
        // 多实例下错误提示必须出现在用户正看的那个实例的页头，
        // 而不是固定写主实例——否则用户在 trace#2 里看不到失败原因。
        var context = new WorkspaceContext();
        var sourceId = new EvidenceSourceIdProvider();
        sourceId.BeginSession();

        var primary = new TraceViewModel();
        var secondary = new TraceViewModel();
        var signal = new SignalViewModel();
        var instances = new Dictionary<string, TraceViewModel>(StringComparer.Ordinal)
        {
            ["trace"] = primary,
            ["trace#2"] = secondary,
        };

        using var locator = new EvidenceLocator(
            context,
            id => instances.TryGetValue(id, out var vm) ? vm : null,
            () => instances.Keys.ToArray(),
            () => "trace#2",            // 活动实例是第二个
            signal);

        // 发布一条在**任何实例里都不存在**的帧证据 → 必然定位失败
        context.PublishTraceEvidence(new EvidenceRef(
            sourceId.Current, 0x51, 9_999_999UL, "trace", FrameIdRaw: 0xDEAD, FrameIsExtended: false));

        secondary.LocateFailureText.Should().NotBeNullOrEmpty(
            "失败文案必须写到活动实例的页头——用户看的就是它");
        primary.LocateFailureText.Should().BeEmpty(
            "主实例没被用户看着，往它页头写文案只会让另一个窗口莫名其妙");
    }

    [Fact]
    public void Without_Any_Trace_Instance_The_Failure_Says_So()
    {
        var context = new WorkspaceContext();
        var sourceId = new EvidenceSourceIdProvider();
        sourceId.BeginSession();
        var signal = new SignalViewModel();

        using var locator = new EvidenceLocator(
            context,
            _ => null,                  // 没有任何实例可解析
            () => Array.Empty<string>(), // 实例列表为空
            () => null,
            signal);

        context.PublishTraceEvidence(new EvidenceRef(
            sourceId.Current, 0x51, 1_000_000UL, "trace", FrameIdRaw: 0x100, FrameIsExtended: false));

        context.LastLocateFailure.Should().Be("没有打开的追踪视图，无法定位",
            "所有 Trace 视图都关了时必须明说，而不是报「尚未收到」");
    }

    [Fact]
    public void A_Frame_In_Another_Instance_Says_So_Instead_Of_Evicted()
    {
        var context = new WorkspaceContext();
        var sourceId = new EvidenceSourceIdProvider();
        sourceId.BeginSession();

        var primary = new TraceViewModel();
        var secondary = new TraceViewModel();
        var signal = new SignalViewModel();
        var instances = new Dictionary<string, TraceViewModel>(StringComparer.Ordinal)
        {
            ["trace"] = primary,
            ["trace#2"] = secondary,
        };

        // 目标帧只在 trace#2 里。
        // 用 AppendBatchCore（同步）而不是 AppendBatchAsync——后者在没有
        // Application.Current 时直接返回 CompletedTask，测试里调用它什么都不会发生。
        secondary.AppendBatchCore([new CanFrame(
            new CanId(0x7E8, FrameFormat.Standard),
            new byte[] { 0x03, 0x62, 0xF1, 0x90 }, FrameFlags.None,
            new ChannelId(0x51), Timestamp.FromMicroseconds(5_000_000UL))]);

        using var locator = new EvidenceLocator(
            context,
            id => instances.TryGetValue(id, out var vm) ? vm : null,
            () => instances.Keys.ToArray(),
            () => "trace",              // 活动实例是主实例
            signal);

        // Origin: Uds —— 按 §4.7 分派表走 LocateTrace。默认 Trace 会走 LocateSignal，
        // 这两条跨实例文案都在 LocateTrace 里（见 Setup Ruling）。
        context.PublishUdsEvidence(new EvidenceRef(
            sourceId.Current, 0x51, 5_000_000UL, "trace", FrameIdRaw: 0x7E8, FrameIsExtended: false,
            Origin: EvidenceOrigin.Uds));

        primary.LocateFailureText.Should().Contain("另一个追踪实例",
            "目标帧在 trace#2 里，必须说清楚——报「已淘汰」会让用户以为数据丢了");
        primary.LocateFailureText.Should().Contain("trace#2",
            "文案必须给出真实实例 ID，用户才知道去哪个窗口看");
        primary.LocateFailureText.Should().NotContain("淘汰",
            "「在别的实例里」与「已淘汰」意义相反：前者换个窗口就能看，后者等不回来");
    }

    [Fact]
    public void Evicted_Is_Judged_Inside_The_Target_Instance_Only()
    {
        var context = new WorkspaceContext();
        var sourceId = new EvidenceSourceIdProvider();
        sourceId.BeginSession();

        var primary = new TraceViewModel();
        var signal = new SignalViewModel();
        var instances = new Dictionary<string, TraceViewModel>(StringComparer.Ordinal)
        {
            ["trace"] = primary,
        };

        // 主实例里有一帧时间戳更新的同 ID 帧 → 目标帧被判已淘汰。
        // 同样用 AppendBatchCore（同步、不过 dispatcher）。
        primary.AppendBatchCore([new CanFrame(
            new CanId(0x7E8, FrameFormat.Standard),
            new byte[] { 0x03, 0x62, 0xF1, 0x90 }, FrameFlags.None,
            new ChannelId(0x51), Timestamp.FromMicroseconds(9_000_000UL))]);

        using var locator = new EvidenceLocator(
            context,
            id => instances.TryGetValue(id, out var vm) ? vm : null,
            () => instances.Keys.ToArray(),
            () => "trace",
            signal);

        context.PublishUdsEvidence(new EvidenceRef(
            sourceId.Current, 0x51, 5_000_000UL, "trace", FrameIdRaw: 0x7E8, FrameIsExtended: false,
            Origin: EvidenceOrigin.Uds));

        primary.LocateFailureText.Should().Contain("淘汰",
            "同 ID 有更新的帧在，说明目标帧曾经存在过、被 FIFO 挤掉了");
    }

    /// <summary>
    /// 淘汰判据**只在目标实例内**成立：别的实例里有更新的同 ID 帧，不能把
    /// 「这个窗口开得晚、还没收到」误判成「已淘汰」——前者等等就有，后者等不回来。
    /// <para>
    /// 只注册一个实例时，「只看目标实例」与「扫全部实例」结论相同，测不出差别。
    /// 这里让 <c>trace</c> 里**没有**任何帧，<c>trace#2</c> 里放更新的同 ID 帧：
    /// 扫全部实例会误报「淘汰」，只看目标实例才给出「尚未出现」。
    /// </para>
    /// </summary>
    [Fact]
    public void Eviction_Does_Not_Scan_Other_Instances()
    {
        var context = new WorkspaceContext();
        var sourceId = new EvidenceSourceIdProvider();
        sourceId.BeginSession();

        var primary = new TraceViewModel();
        var secondary = new TraceViewModel();
        var signal = new SignalViewModel();
        var instances = new Dictionary<string, TraceViewModel>(StringComparer.Ordinal)
        {
            ["trace"] = primary,
            ["trace#2"] = secondary,
        };

        // 目标实例（trace）为空；另一实例里有同 ID、更新时间戳的帧。
        // ContainsFrame 要求四项精确匹配，时间戳不同 → 不会命中「在另一实例里」。
        secondary.AppendBatchCore([new CanFrame(
            new CanId(0x7E8, FrameFormat.Standard),
            new byte[] { 0x03, 0x62, 0xF1, 0x90 }, FrameFlags.None,
            new ChannelId(0x51), Timestamp.FromMicroseconds(9_000_000UL))]);

        using var locator = new EvidenceLocator(
            context,
            id => instances.TryGetValue(id, out var vm) ? vm : null,
            () => instances.Keys.ToArray(),
            () => "trace",
            signal);

        context.PublishUdsEvidence(new EvidenceRef(
            sourceId.Current, 0x51, 5_000_000UL, "trace", FrameIdRaw: 0x7E8, FrameIsExtended: false,
            Origin: EvidenceOrigin.Uds));

        primary.LocateFailureText.Should().Contain("尚未",
            "目标实例里没有这一帧，也没被淘汰——扫别的实例会把「开得晚」误判成「已淘汰」");
        primary.LocateFailureText.Should().NotContain("淘汰",
            "另一实例的更新帧与目标实例的淘汰无关——淘汰只看目标实例的 FIFO 边界");
    }
}
