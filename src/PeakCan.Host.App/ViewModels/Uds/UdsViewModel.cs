using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using CoreFlashPipeline = PeakCan.Host.Core.Uds.FlashPipeline;

namespace PeakCan.Host.App.ViewModels.Uds;

/// <summary>
/// Orchestrator for the UDS diagnostic tab. Holds the panel ViewModels
/// (Session / DID / Routine / DTC / Flashing), a shared output log, and a
/// clear-output command. Owns no UdsClient interaction of its own — each
/// panel owns its own RelayCommands and talks to UdsClient directly.
/// </summary>
public sealed partial class UdsViewModel : ObservableObject
{
    public SessionPanelViewModel Session { get; }
    public DiagnosticChannelSelector? ChannelSelector { get; }
    public bool CanUseChannel => ChannelSelector?.IsReady ?? true;
    public DidPanelViewModel     Did     { get; }
    public RoutinePanelViewModel Routine { get; }
    public DtcPanelViewModel     Dtc     { get; }
    public OdxImportViewModel    OdxImport { get; }
    /// <summary>
    /// Flashing-tab panel VM (C4). Owns the secondary flash-stack lifecycle + drives
    /// <c>PipelineExecutor</c>. NULL-safe in back-compat ctors — backed by a NoOp
    /// factory that refuses Start so the orchestrator can be constructed without DI
    /// for tests/non-flash callers (parallel to <see cref="StubOdxImportService"/>).
    /// </summary>
    public FlashPanelViewModel Flash { get; }

    /// <summary>
    /// Read-only communication-parameters panel (P2/P2*, STmin/BS, N_Bs/N_Cr, CAN IDs)
    /// for both UDS stacks. Optional in the production ctor — back-compat ctors that
    /// don't supply it get a disabled instance that shows placeholders and never polls.
    /// </summary>
    public TransportParamsViewModel Params { get; }

    /// <summary>Shared UDS log; all panels append here.</summary>
    public ObservableCollection<UdsLogLine> OutputLog { get; } = new();

    // 4b：窗口级 Tab 状态已删除（spec §2.5）。原来这里是 LogAnalysisTabIndex /
    // TransportParamsTabIndex / SelectedTabIndex / IsOnlineTab / IsLogAnalysisTab——
    // 六个页签拆成六个视图后，硬编码索引与「是否在线页」失去所指。
    // 在线/离线的区分现在由视图本身承担：uds.logAnalysis 是独立视图，
    // 不需要任何视图去查「当前停在第几个页签」。

    /// <summary>离线日志分析子 ViewModel；back-compat ctor 下为 null。</summary>
    public UdsLogAnalysisViewModel? LogAnalysis { get; }

    /// <summary>
    /// 诊断事务的可绑定镜像（数据源是 <see cref="Services.Uds.UdsTransactionTracker"/>）。
    /// <para>
    /// <b>只镜像诊断容器</b>：刷写事务不进这个列表——一轮刷写数千条，会淹没诊断历史。
    /// 刷写事务在 <c>uds.flash</c> 视图的步骤列表里以「该步骤发了什么请求」呈现。
    /// </para>
    /// </summary>
    public ObservableCollection<Services.Uds.UdsTransaction> Transactions { get; } = new();

    /// <summary>当前选中的事务。DataGrid 双向绑定；4d 的发布者订阅它的变化。</summary>
    [ObservableProperty]
    private Services.Uds.UdsTransaction? _selectedTransaction;

    /// <summary>
    /// Production ctor (DI). Six panels: Session / DID / Routine / DTC / OdxImport / Flash,
    /// plus the optional transport-parameters panel.
    /// </summary>
    public UdsViewModel(
        SessionPanelViewModel session,
        DidPanelViewModel     did,
        RoutinePanelViewModel routine,
        DtcPanelViewModel     dtc,
        OdxImportViewModel    odxImport,
        FlashPanelViewModel   flash,
        TransportParamsViewModel? transportParams = null,
        UdsLogAnalysisViewModel? logAnalysis = null,
        Services.Uds.UdsTransactionTracker? transactionTracker = null,
        DiagnosticChannelSelector? channelSelector = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(did);
        ArgumentNullException.ThrowIfNull(routine);
        ArgumentNullException.ThrowIfNull(dtc);
        ArgumentNullException.ThrowIfNull(odxImport);
        ArgumentNullException.ThrowIfNull(flash);

        Session = session;
        Did     = did;
        Routine = routine;
        Dtc     = dtc;
        OdxImport = odxImport;
        Flash = flash;
        Params = transportParams ?? TransportParamsViewModel.CreateDisabled();
        LogAnalysis = logAnalysis;
        ChannelSelector = channelSelector;
        if (channelSelector is not null)
        {
            channelSelector.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(DiagnosticChannelSelector.IsReady))
                    OnPropertyChanged(nameof(CanUseChannel));
            };
            channelSelector.TargetChanged += OnChannelChanged;
        }

        // 4b：ODX 有两个入口（本类 / uds.logAnalysis），二者写同一个单例。
        // 面板的集合是构造时快照，不会自动更新——由唯一的写方广播、这里统一刷新，
        // 离线入口就不必自己记得刷新（它拿不到本类实例，也不该拿）。
        OdxImport.ImportCompleted += OnOdxImportCompleted;

        Session.AttachLog(OutputLog);
        Did.AttachLog(OutputLog);
        Routine.AttachLog(OutputLog);
        Dtc.AttachLog(OutputLog);
        // Flash panel has its own status/progress surface; it does NOT append to the
        // shared UDS log — flash output is voluminous (per-block TransferData) and would
        // drown the diagnostic log. Keep the logs separate by design.

        // P1 防事故：刷写状态变化要驱动面板锁定 + 停保活循环。所有 ctor
        // （含 back-compat）都汇到这里，订阅只有一处。
        Flash.PropertyChanged += OnFlashPropertyChanged;

        // spec 3.5/3.7 生命周期入口：
        //   会话切换成功 → 递增 DTC 代际、取消在途 DTC 操作（保留已显示的数据）；
        //   寻址配置变化 → 等同换 ECU，清 DTC 快照/availability 与安全徽章。
        Session.SessionChanged += OnSessionChanged;
        Params.AddressingChanged += OnAddressingChanged;

        // 事务追踪器的镜像同步。没有追踪器时集合恒空——既有构造点不受影响。
        if (transactionTracker is not null)
        {
            transactionTracker.TransactionAdded += OnTransactionAdded;
            transactionTracker.TransactionUpdated += OnTransactionUpdated;
            foreach (var tx in transactionTracker.Snapshot(Services.Uds.UdsStackOrigin.Diagnostic))
                Transactions.Add(tx);
        }
    }

    /// <summary>
    /// 新事务进列表。追踪器可能在线程池线程上通知（响应来自 SDK 读线程），
    /// 而 ObservableCollection 的修改必须回到 UI 线程。
    /// </summary>
    private void OnTransactionAdded(Services.Uds.UdsTransaction transaction)
        => ((Action)(() =>
        {
            if (transaction.Origin != Services.Uds.UdsStackOrigin.Diagnostic) return;
            // 按 Index 去重：构造时「先订阅、后快照」之间存在窗口，一条事务可能
            // 同时经事件与快照进入镜像；重复行会让 OnTransactionUpdated 只更新第一份。
            for (var i = 0; i < Transactions.Count; i++)
            {
                if (Transactions[i].Index == transaction.Index) return;
            }
            Transactions.Add(transaction);
        })).RunOnUiPost();

    /// <summary>既有事务状态变化：按 Index 找到镜像里的那条并替换。</summary>
    private void OnTransactionUpdated(Services.Uds.UdsTransaction transaction)
        => ((Action)(() =>
        {
            if (transaction.Origin != Services.Uds.UdsStackOrigin.Diagnostic) return;
            for (var i = 0; i < Transactions.Count; i++)
            {
                if (Transactions[i].Index != transaction.Index) continue;
                Transactions[i] = transaction;
                return;
            }
        })).RunOnUiPost();

    /// <summary>会话切换成功：只让在途 DTC 结果作废，已显示的列表保留（spec 3.5）。</summary>
    private void OnSessionChanged() => Dtc.InvalidateForSessionChange();

    private void OnChannelChanged()
    {
        OnAddressingChanged();
        // 同 ID 不代表同一台 ECU，清除旧通道的读取值、待写入内容和例程结果。
        Did.RefreshFromDatabase();
        Did.WriteValue = "";
        Routine.RefreshFromDatabase();
    }

    /// <summary>
    /// 诊断 CAN ID 变更：Core 已复位会话/安全状态（<c>TryApplyTransportConfig</c>），
    /// App 层必须同步——旧地址的 DTC 列表与「已解锁」徽章都不再可信（spec 3.5/3.7）。
    /// </summary>
    private void OnAddressingChanged()
    {
        Dtc.InvalidateForConnectionChange();
        Session.ResetForConnectionChange();
    }

    /// <summary>
    /// 刷写期间诊断面板是否可用。XAML 把它绑到会话条与 DIDs/Routines/DTCs 的
    /// <c>IsEnabled</c> 上——刷写走编程会话，诊断面板此时发任何 UDS 请求都会抢 ECU。
    /// </summary>
    public bool IsDiagnosticsEnabled => !Flash.IsFlashing;

    private void OnFlashPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(FlashPanelViewModel.IsFlashing)) return;

        OnPropertyChanged(nameof(IsDiagnosticsEnabled));
        if (Flash.IsFlashing)
        {
            // 副栈刷写会改 ECU 会话/安全状态：四项必须一起做（spec 3.6/3.5）。
            Dtc.InvalidateForFlash();
            Session.InvalidateSecurityAccess();
            Session.SuspendForFlash();
            // SuspendForFlash 内部已调用 UdsClient.Security.Reset()，此处不重复。
        }
    }

    /// <summary>
    /// Backward-compat ctor (6→5 arg, no Flash): constructs a Flash panel backed by a
    /// <see cref="NoOpSecondaryFlashStackFactory"/> that refuses Start, so existing
    /// callers that never flash get a non-null <see cref="Flash"/> without pulling the
    /// full flash-stack DI graph. ODX import is stubbed as before.
    /// </summary>
    public UdsViewModel(
        SessionPanelViewModel session,
        DidPanelViewModel     did,
        RoutinePanelViewModel routine,
        DtcPanelViewModel     dtc,
        OdxImportViewModel    odxImport)
        : this(session, did, routine, dtc, odxImport,
              new FlashPanelViewModel(
                  new NoOpSecondaryFlashStackFactory(),
                  NullLogger<FlashPanelViewModel>.Instance)) { }

    /// <summary>
    /// Backward-compat ctor for tests + non-DI callers. Constructs a minimal
    /// <see cref="OdxImportViewModel"/> backed by a stub
    /// <see cref="Services.IOdxImportService"/> AND a NoOp flash panel;
    /// ODX imports won't affect the actual databases and flashing is refused.
    /// </summary>
    public UdsViewModel(
        SessionPanelViewModel session,
        DidPanelViewModel     did,
        RoutinePanelViewModel routine,
        DtcPanelViewModel     dtc,
        Services.Uds.UdsTransactionTracker? transactionTracker = null)
        : this(session, did, routine, dtc,
              new OdxImportViewModel(new StubOdxImportService()),
              new FlashPanelViewModel(
                  new NoOpSecondaryFlashStackFactory(),
                  NullLogger<FlashPanelViewModel>.Instance),
              transportParams: null, logAnalysis: null, transactionTracker: transactionTracker) { }

    private sealed class StubOdxImportService : Services.IOdxImportService
    {
        public Task<PeakCan.HIL.Core.Uds.Odx.OdxImportResult> ImportAsync(
            string odxPath, CancellationToken ct = default)
            => Task.FromResult(PeakCan.HIL.Core.Uds.Odx.OdxImportResult.Ok(0, 0, 0, System.Array.Empty<string>()));
    }

    /// <summary>
    /// Back-compat flash-stack factory that refuses <see cref="Build"/> — lets a
    /// <see cref="UdsViewModel"/> be constructed without the full flash DI graph (tests,
    /// non-flash callers) while keeping <see cref="Flash"/> non-null. Build is only
    /// reached if an operator presses Start on the back-compat orchestrator, which is a
    /// programming error (the production ctor is the only one wired to flash in DI).
    /// </summary>
    private sealed class NoOpSecondaryFlashStackFactory : ISecondaryFlashStackFactory
    {
        public ISecondaryFlashStack Build(CoreFlashPipeline.FlashStepSnapshot securityStep,
            PeakCan.HIL.Core.Uds.IsoTp.CanIdConfig programmingCanId)
            => throw new NotImplementedException(
                "Flash is not available — this UdsViewModel was constructed via the " +
                "back-compat ctor without a real flash-stack factory. Use the DI ctor " +
                "(with FlashPanelViewModel) to enable flashing.");
    }

    /// <summary>
    /// Open file dialog for .odx / .pdx, run ODX import, refresh all
    /// three database-backed panels (DID / Routine / DTC).
    /// </summary>
    [RelayCommand]
    private async Task LoadOdxAsync()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Load ODX diagnostic description",
            Filter = "ODX files (*.odx;*.pdx;*.odx-d)|*.odx;*.pdx;*.odx-d|All files (*.*)|*.*",
        };
        if (dialog.ShowDialog() != true) return;

        // 不在这里手动刷新：ImportAsync 完成时会触发 ImportCompleted，
        // 构造函数已订阅并统一走 AfterOdxImport（两个入口共用同一条收尾）。
        await OdxImport.ImportAsync(dialog.FileName);
    }

    /// <summary>
    /// ODX 导入后的统一收尾：把结果写进输出日志，并刷新三个快照式面板。
    /// <para>
    /// <b>必须共享</b>：4b 之后 ODX 有两个入口——本类（<c>uds.session</c>）与
    /// <see cref="UdsLogAnalysisViewModel.LoadOdxCommand"/>（<c>uds.logAnalysis</c>）。
    /// 面板的 ObservableCollection 是构造时快照，不会因数据库变化自动更新；
    /// 若离线入口只 import 不刷新，用户导入后会看到 DID/例程/DTC 仍是空表，
    /// 看起来像导入没生效。
    /// </para>
    /// </summary>
    private void OnOdxImportCompleted(object? sender, EventArgs e) => AfterOdxImport();

    public void AfterOdxImport()
    {
        // F1-5: surface the import outcome. OdxImportViewModel.LastStatus is the
        // only result channel and no view binds it, so a bad/corrupt ODX used to
        // fail silently (no error, no warning count, no busy indicator). Echo it
        // into the visible OutputLog.
        if (!string.IsNullOrWhiteSpace(OdxImport.LastStatus))
        {
            OutputLog.Add(new UdsLogLine(
                $"{DateTime.Now:HH:mm:ss.fff}", "ODX", OdxImport.LastStatus));
        }

        // v2.0.6 PATCH Bug-1: refresh all three database-backed panels
        // after ODX import. Previously only Dtc.RefreshFromDatabase()
        // was called — Did and Routine panels populated their
        // ObservableCollection only in the constructor, so an ODX
        // import (which calls DidDatabase.AddRange / RoutineDatabase.AddRange
        // in-place) silently mutated the database while leaving the UI
        // frozen on the ctor-time snapshot. The 4-line comment that
        // claimed "Did/Routine panels refresh themselves via their
        // existing Load commands" was incorrect — no such refresh
        // exists. All three panels now have explicit RefreshFromDatabase
        // methods (mirroring DtcPanelViewModel's pre-existing pattern).
        Did.RefreshFromDatabase();
        Routine.RefreshFromDatabase();
        Dtc.RefreshFromDatabase();
    }

    [RelayCommand]
    private void ClearOutput() => OutputLog.Clear();
}
