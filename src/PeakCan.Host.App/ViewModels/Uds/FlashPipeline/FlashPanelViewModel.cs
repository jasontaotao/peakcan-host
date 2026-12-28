using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Threading;
using IOPath = System.IO.Path;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.FlashPipeline;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;

namespace PeakCan.Host.App.ViewModels.Uds.FlashPipeline;

/// <summary>
/// Phase 2 扁平化 Segment 的绑定友好包装: 带所属固件文件名, 供 ComboBox 下拉显示.
/// </summary>
public sealed record SegmentDisplayItem(string FileName, Segment Segment)
{
    public uint StartAddress => Segment.StartAddress;
    public uint EndAddress => Segment.EndAddress;
    public uint Length => Segment.Length;
    public byte[] Data => Segment.Data;
    public uint Crc32 => Segment.Crc32;
}

/// <summary>
/// Panel VM for the Flashing tab: owns the secondary flash-stack lifecycle and the
/// UI-facing IsFlashing / Status / Progress state. Builds the stack via
/// <see cref="ISecondaryFlashStackFactory"/> (a test seam — VM never constructs a UdsClient
/// directly), drives it through <see cref="PipelineExecutor"/>, and tears it down in the
/// strict order Detach→Client.Dispose→IsoTp.Dispose→DllKey.Dispose (enforced by the stack
/// itself).
/// <para>
/// <b>Concurrency arbitration (H1):</b> <see cref="IsFlashing"/> + <see cref="StartCommand"/>
/// <c>CanExecute</c> gate make a second Start while one is running a no-op. Other panels
/// (Session/Did/Routine/Dtc) consume <see cref="IsFlashing"/> and refuse to issue commands
/// while a flash is in flight; at minimum the Session-panel TesterPresent loop is paused
/// by SessionPanelViewModel reading this flag (Phase 1).
/// </para>
/// </summary>
public sealed partial class FlashPanelViewModel : ObservableObject, IUdsPanel, IDisposable
{
    /// <summary>
    /// 诊断栈当前的 ResponseId，用于同寻址退化检查（Task 3.2）。
    /// <para>
    /// 不能写死 0x7E8：诊断 CAN ID 现在可以在界面上改，写死的常量会让守卫在用户改过
    /// 地址后失效——两个 IsoTpLayer 用同一个 ResponseId 会在共享路由器上互抢帧，
    /// 双方都收到错误的响应。
    /// </para>
    /// <para>
    /// 未注入 provider 时回落到 0x7E8（历史默认值），保证既有测试与无 DI 场景行为不变。
    /// </para>
    /// </summary>
    private readonly Func<uint> _diagnosticResponseIdProvider;

    private const uint DefaultDiagnosticResponseId = 0x7E8;

    private readonly ISecondaryFlashStackFactory _stackFactory;
    private readonly ILogger<FlashPanelViewModel> _logger;
    private readonly IFileDialogService _fileDialog;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly FlashConfigurationService? _flashConfig;
    private readonly IMessageBoxPrompt? _messageBoxPrompt;

    private CancellationTokenSource? _runCts;
    private CancellationTokenSource? _linkedLifetimeCts;

    /// <summary>
    /// The currently in-flight flash run, or null when idle. App.OnExit reads this to
    /// await an in-flight flash's <c>finally</c> (which releases the native OEM-DLL handle
    /// via <c>DllKey.Dispose</c>) BEFORE calling <c>_host.Dispose()</c> — without this, a
    /// close + immediate-exit races the finally and the OS reclaims the handle ungracefully
    /// (reviewer MEDIUM-1). null once the run completes so the await is a no-op when idle.
    /// </summary>
    public Task? CurrentRunTask { get; private set; }
    // v3.49.x PATCH (plan-uds-window-lifecycle T1): the one-shot _disposed flag is
    // GONE. FlashPanelViewModel is a DI singleton (AppHostBuilder.cs:284); coupling a
    // permanent "disposed" gate to the diagnostic window's Unloaded Dispose() call made the panel
    // permanently unreachable after the first window close (ObjectDisposedException at
    // StartAsync line below + a perpetually-greyed Start button via CanStart). Dispose
    // now only stops an in-flight run and is fully idempotent/reversible — a re-opened
    // window binds the same singleton and Start works again.

    [ObservableProperty] private FlashProfile _currentProfile = FlashProfile.CreateDefault();
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportReportCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddStepCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveStepCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddFirmwareFileCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveFirmwareFileCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddFlashDriverCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveFlashDriverCommand))]
    [NotifyCanExecuteChangedFor(nameof(MoveUpCommand))]
    [NotifyCanExecuteChangedFor(nameof(MoveDownCommand))]
    [NotifyCanExecuteChangedFor(nameof(SelectDllCommand))]
    [NotifyCanExecuteChangedFor(nameof(SelectFirmwareCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveProfileCommand))]
    [NotifyCanExecuteChangedFor(nameof(LoadProfileCommand))]
    [NotifyCanExecuteChangedFor(nameof(CheckConfigurationCommand))]
    [NotifyCanExecuteChangedFor(nameof(RefreshFirmwareInventoryStateCommand))]
    [NotifyCanExecuteChangedFor(nameof(RefreshFlashDriverInventoryStateCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReloadFirmwareFileCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReloadAllFirmwareFilesCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReloadFlashDriverCommand))]
    private bool _isFlashing;
    [ObservableProperty] private FlashStatus _status = FlashStatus.Idle;
    [ObservableProperty] private string _statusMessage = "未开始";
    [ObservableProperty] private string _sourceReloadPreviewText = string.Empty;
    [ObservableProperty] private int _progressPercent;
    [ObservableProperty] private int _currentStepIndex;
    [ObservableProperty] private int _totalSteps;

    /// <summary>当前运行中或最近一次运行的启用步骤时间线。</summary>
    public ObservableCollection<FlashStepTimelineItem> ExecutionTimeline { get; } = new();

    [ObservableProperty]
    private bool _hasExecutionTimeline;

    [ObservableProperty]
    private bool _hasExecutionResult;

    [ObservableProperty]
    private string _executionResultText = "尚未执行";

    [ObservableProperty]
    private string _executionResultAuxiliaryText = string.Empty;

    /// <summary>
    /// 最近一次配置检查的结果。问题清单在刷写前和刷写阻断后都保留，避免操作员只能从一行状态文本
    /// 反推错误原因。
    /// </summary>
    public ObservableCollection<PreflightIssue> PreflightIssues { get; } = new();

    [ObservableProperty]
    private PreflightIssue? _selectedPreflightIssue;

    [ObservableProperty]
    private bool _hasPreflightRun;

    /// <summary>最近一次通过配置检查生成的运行计划。</summary>
    [ObservableProperty]
    private FlashRunPlan? _runPlan;

    public bool HasRunPlan => RunPlan is not null;
    public string RunPlanSummaryText => RunPlan?.SummaryText ?? string.Empty;
    public string RunPlanDetailText => RunPlan?.DetailText ?? string.Empty;

    public int PreflightBlockerCount => PreflightIssues.Count(i => i.Severity == PreflightSeverity.Blocker);
    public int PreflightWarningCount => PreflightIssues.Count(i => i.Severity == PreflightSeverity.Warning);
    public bool HasPreflightIssues => PreflightIssues.Count > 0;
    public bool HasFirmwareFiles => CurrentProfile.FirmwareFiles.Count > 0;
    public bool HasFlashDriver => CurrentProfile.FlashDriver is not null;
    public bool IsSelectedRawBinary => SelectedFirmwareFile?.Format == FirmwareFormat.RawBinary
                                       && SelectedFirmwareFile.Segments.Count == 1;
    public bool HasRawBinaryAddressError => !string.IsNullOrWhiteSpace(RawBinaryAddressErrorText);
    public bool IsSelectedRawBinaryDriver => FlashDriverInventory?.IsRawBinary == true
                                             && FlashDriverInventory.SourceDriver.Segments.Count == 1;
    public bool HasRawBinaryDriverAddressError => !string.IsNullOrWhiteSpace(RawBinaryDriverAddressErrorText);

    /// <summary>配置区的摘要，集中显示启用步骤和已加载资源，减少操作员来回扫描多个区域。</summary>
    public string ConfigurationSummaryText
    {
        get
        {
            var enabledSteps = CurrentProfile.Steps.Count(step => step.IsEnabled);
            var totalSteps = CurrentProfile.Steps.Count;
            var segmentCount = CurrentProfile.FirmwareFiles.Sum(file => file.Segments.Count);
            var driverText = CurrentProfile.FlashDriver is { } driver
                ? $"已加载驱动 {IOPath.GetFileName(driver.Path)}（{driver.Length:N0} 字节）"
                : "未加载刷写驱动";
            return $"启用步骤 {enabledSteps}/{totalSteps} · 固件 {CurrentProfile.FirmwareFiles.Count} 个 / {segmentCount} 段 · {driverText}";
        }
    }

    /// <summary>配置检查区域的短状态文案，避免把技术错误塞进顶部状态行。</summary>
    public string PreflightSummaryText
    {
        get
        {
            if (!HasPreflightRun) return "尚未检查配置";
            if (PreflightBlockerCount > 0)
                return $"未通过：{PreflightBlockerCount} 个阻断项，修复后再开始";
            if (PreflightWarningCount > 0)
                return $"可以开始，但有 {PreflightWarningCount} 个警告";
            return "检查通过，可以开始刷写";
        }
    }

    // ---- Task 7: 当前步骤 + 失败位置（结构化，供界面与报告共用） ----

    /// <summary>当前执行步骤的中文名；每轮启动时清空，进度回调持续更新。</summary>
    [ObservableProperty] private string _currentStepName = string.Empty;

    /// <summary>失败步骤在 Enabled 序列里的 0 基下标；-1 = 本轮没有失败步骤。</summary>
    [ObservableProperty] private int _failedStepIndex = -1;

    /// <summary>失败步骤的中文名；无失败时为空。</summary>
    [ObservableProperty] private string _failedStepName = string.Empty;

    /// <summary>失败步骤的结构化上下文（执行器 <see cref="FlashStepResult.Failure"/>）；无失败时为 null。</summary>
    [ObservableProperty] private FlashFailureInfo? _lastFailure;

    /// <summary>
    /// 失败明细文案（如 <c>服务 0x36，地址 0x08001000，块 7，NRC 0x73</c>）。
    /// 只由 <see cref="FlashFailureInfo"/> 的结构化字段拼装，空字段省略。
    /// </summary>
    [ObservableProperty] private string _failureDetailText = string.Empty;

    /// <summary>
    /// 最近一次运行生成的可导出报告（Task 8）。每轮启动清空；运行结束在 UI 终态块写入。
    /// 预检/建栈阶段直接失败时保持 null——没有执行器结果，不伪造报告。
    /// <para>
    /// <b>发布契约:</b> 报告在后台线程构造（<see cref="FlashReportFactory.Create"/>），只在
    /// UI 终态块发布；读写走 <see cref="Volatile"/>，避免线程池构造与 UI 读取之间的可见性问题。
    /// </para>
    /// </summary>
    private FlashReport? _lastReport;

    internal FlashReport? LastReport
    {
        get => Volatile.Read(ref _lastReport);
        private set
        {
            Volatile.Write(ref _lastReport, value);
            OnPropertyChanged();
            ExportReportCommand.NotifyCanExecuteChanged();
        }
    }
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveStepCommand))]
    [NotifyCanExecuteChangedFor(nameof(SelectDllCommand))]
    [NotifyCanExecuteChangedFor(nameof(SelectFirmwareCommand))]
    [NotifyCanExecuteChangedFor(nameof(MoveUpCommand))]
    [NotifyCanExecuteChangedFor(nameof(MoveDownCommand))]
    private FlashStep? _selectedStep;

    [ObservableProperty]
    private FirmwareFile? _selectedFirmwareFile;

    /// <summary>固件清单的 UI 包装，避免在 XAML 中拼接文件格式、地址段和校验值。</summary>
    public ObservableCollection<FirmwareInventoryItem> FirmwareInventory { get; } = new();

    [ObservableProperty]
    private FirmwareInventoryItem? _selectedFirmwareInventoryItem;

    [ObservableProperty]
    private uint _rawBinaryBaseAddress;

    [ObservableProperty]
    private string _rawBinaryAddressErrorText = string.Empty;

    private bool _restoringRawBinaryAddress;

    [ObservableProperty]
    private uint _rawBinaryDriverBaseAddress;

    [ObservableProperty]
    private string _rawBinaryDriverAddressErrorText = string.Empty;

    private bool _restoringRawBinaryDriverAddress;
    private bool _syncingRawBinaryDriverAddress;

    /// <summary>刷写驱动的 UI 摘要。刷写驱动只有一个槽位，因此不需要列表选择状态。</summary>
    [ObservableProperty]
    private FlashDriverInventoryItem? _flashDriverInventory;

    /// <summary>
    /// Issue 1: 当前选中 Erase 步骤的 Segment 索引 (VM 级, 用于 ComboBox 绑定).
    /// </summary>
    [ObservableProperty]
    private int _eraseSegmentIndex = -1;

    /// <summary>
    /// Issue 2: 订阅当前 profile 的 FirmwareFiles.CollectionChanged, 以便在 firmware 文件
    /// 增删时刷新 AllSegments 绑定.
    /// </summary>
    private ObservableCollection<FirmwareFile>? _subscribedFirmwareFiles;

    private ObservableCollection<FlashStep>? _subscribedFlashSteps;

    /// <summary>
    /// The <see cref="ISecondaryFlashStack"/> built for the in-flight flash run, or null
    /// while idle. Written with Volatile semantics from <c>StartAsync</c> and cleared in
    /// <c>RunFlashOnceAsync</c>'s finally BEFORE DetachFromRouter/Dispose, so the
    /// communication-parameters panel (which polls from the UI thread) never observes a
    /// disposed stack.
    /// </summary>
    private ISecondaryFlashStack? _activeStack;

    /// <summary>
    /// 0 = 空闲, 1 = 已占用. <see cref="StartAsync"/> 入口用
    /// <see cref="Interlocked.Exchange(ref int, int)"/> 原子置位：第二个并发的 Start 立即返回,
    /// 不会重复预检/建栈。正常路径由 <c>RunFlashOnceAsync</c> 的 finally 释放; 预检或建栈前
    /// 失败则由 <c>StartAsync</c> 的 finally 释放。
    /// </summary>
    private int _startGate;

    /// <summary>
    /// 跨 host 的诊断总线租约（spec 3.7）。刷写与 HIL 各用自己的 UdsClient，
    /// Core 事务锁跨不过去，所以互斥靠这只 App 层门禁。生产 DI 注入与 HilViewModel 相同的单例。
    /// </summary>
    private readonly DiagnosticOperationGate _operationGate;

    /// <summary>
    /// 终态块投递到 UI 线程后最多等待多久。超时则在后台内联执行终态块并记 Warning。
    /// 测试可缩短该值以覆盖超时兜底路径。
    /// </summary>
    internal TimeSpan _terminalUiTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 本轮刷写冻结的执行上下文, 运行结束后保留到下一次启动前 (报告导出用). 预检通过且建栈前
    /// 创建; <c>RunFlashOnceAsync</c> 只读它, 不读可变 profile。
    /// </summary>
    internal FlashRunContext? RunContext { get; private set; }

    private FlashTeardownResult? _lastTeardown;

    /// <summary>最近一次预检观察到的源文件指纹，用于确认弹窗期间的二次一致性检查。</summary>
    private IReadOnlyDictionary<string, SourceFileFingerprint?> _lastPreflightSourceFingerprints =
        new Dictionary<string, SourceFileFingerprint?>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 上一次运行 teardown 的结果 (Task 8 组装 <see cref="FlashRunResult"/> 用). teardown 失败
    /// 只记录在这里, 不改写主 <see cref="Status"/>。
    /// <para><b>发布契约:</b> 后台构造，UI 终态块发布；读写走 <see cref="Volatile"/>。</para>
    /// </summary>
    internal FlashTeardownResult? LastTeardown => Volatile.Read(ref _lastTeardown);

    private FlashExecutionSummary? _lastSummary;

    /// <summary>
    /// 本轮 <see cref="PipelineExecutor.ExecuteDetailedAsync"/> 返回的完整摘要（Task 8 组装
    /// 报告用）。每轮启动先清空，执行器正常返回后写入；预检/建栈阶段失败时保持 null。
    /// <para><b>发布契约:</b> 后台构造，UI 终态块发布；读写走 <see cref="Volatile"/>。</para>
    /// </summary>
    internal FlashExecutionSummary? LastSummary => Volatile.Read(ref _lastSummary);

    /// <summary>Read-only view of the in-flight flash stack for the params panel; null while idle.</summary>
    internal ISecondaryFlashStack? PeekActiveStack() => Volatile.Read(ref _activeStack);

    /// <summary>Test seam: force the params-panel-visible active stack without a real flash run.</summary>
    internal void SetActiveStackForTesting(ISecondaryFlashStack? stack) => Volatile.Write(ref _activeStack, stack);

    /// <summary>
    /// internal ctor: <see cref="ISecondaryFlashStackFactory"/> / <see cref="ISecondaryFlashStack"/>
    /// are App-internal seam contracts (visible to tests via InternalsVisibleTo), and a public
    /// ctor taking internal params would violate CS0051 (accessibility-consistency).
    /// </summary>
    /// <param name="stackFactory">构建每次刷写的副栈。</param>
    /// <param name="logger">Logger。</param>
    /// <param name="fileDialog">文件对话框（可选）。</param>
    /// <param name="lifetime">宿主生命周期（可选）。</param>
    /// <param name="flashConfig">ODX 派生的刷写配置（可选）。</param>
    /// <param name="diagnosticResponseIdProvider">
    /// 读诊断栈当前 ResponseId 的回调（可选）。同寻址守卫用它判断「编程寻址是否与诊断
    /// 寻址撞车」。不传时回落到历史默认 0x7E8。
    /// </param>
    /// <param name="operationGate">
    /// 跨 host 的刷写/HIL 启动门禁（可选）。生产 DI 必须注入与 HilViewModel 相同的单例；
    /// 默认新建一只仅供单个 VM 的实例，仅为让既有测试/调用点继续编译。
    /// </param>
    /// <param name="messageBoxPrompt">
    /// 开始刷写前的最终确认提示。生产环境注入 WPF 实现；为空时保留无窗口测试和宿主场景的
    /// 兼容行为，启动流程仍会先完成预检并生成运行计划。
    /// </param>
    internal FlashPanelViewModel(
        ISecondaryFlashStackFactory stackFactory,
        ILogger<FlashPanelViewModel> logger,
        IFileDialogService? fileDialog = null,
        IHostApplicationLifetime? lifetime = null,
        FlashConfigurationService? flashConfig = null,
        Func<uint>? diagnosticResponseIdProvider = null,
        DiagnosticOperationGate? operationGate = null,
        IMessageBoxPrompt? messageBoxPrompt = null)
    {
        ArgumentNullException.ThrowIfNull(stackFactory);
        ArgumentNullException.ThrowIfNull(logger);
        _stackFactory = stackFactory;
        _logger = logger;
        _operationGate = operationGate ?? new DiagnosticOperationGate();
        _messageBoxPrompt = messageBoxPrompt;
        _diagnosticResponseIdProvider = diagnosticResponseIdProvider
            ?? (static () => DefaultDiagnosticResponseId);
        // Phase 1.1: fileDialog is defaulted for back-compat with pre-existing tests that
        // don't exercise file browsing. Production DI always supplies a real IFileDialogService;
        // NullFileDialogService returns null (user cancelled) so commands silently no-op.
        _fileDialog = fileDialog ?? NullFileDialogService.Instance;
        // MEDIUM-1: lifetime is defaulted for back-compat with pre-existing tests that
        // don't exercise the ApplicationStopping path. Production DI always supplies a
        // real IHostApplicationLifetime; the NullLifetime stand-in is inert (tokens never
        // fire, StopApplication is a no-op) so the linked-token path is never triggered.
        _lifetime = lifetime ?? NullLifetime.Instance;
        // Phase 2 (spec §8): ODX-derived flash configuration. Subscribe to
        // ConfigUpdated so ODX import auto-fills SecurityAccess defaults.
        _flashConfig = flashConfig;
        if (_flashConfig is not null)
            _flashConfig.ConfigUpdated += ApplyOdxDefaultsIfUnset;
        // Issue 2: 订阅初始 profile 的 FirmwareFiles 集合变更.
        SubscribeFirmwareFiles();
        // Issue: Verify 步骤的 Segment 索引变更时自动填充地址+CRC.
        VerifyParams.SegmentResolver = SegmentAtIndex;
    }

    /// <summary>
    /// Issue 2: 订阅当前 profile 的 FirmwareFiles.CollectionChanged, 以便在 firmware 文件
    /// 增删时刷新 AllSegments 绑定 (Download/Verify/Erase 的 Segment ComboBox).
    /// profile 切换时取消旧订阅并重新订阅新集合.
    /// </summary>
    private void SubscribeFirmwareFiles()
    {
        if (_subscribedFirmwareFiles is not null)
            _subscribedFirmwareFiles.CollectionChanged -= OnFirmwareFilesChanged;
        _subscribedFirmwareFiles = null;

        if (CurrentProfile.FirmwareFiles is ObservableCollection<FirmwareFile> fwf)
        {
            fwf.CollectionChanged += OnFirmwareFilesChanged;
            _subscribedFirmwareFiles = fwf;
        }
        SubscribeFlashSteps();
        RefreshAllSegments();
        RefreshFlashDriverInventory();
        OnPropertyChanged(nameof(HasFirmwareFiles));
        OnPropertyChanged(nameof(HasFlashDriver));
        OnPropertyChanged(nameof(ConfigurationSummaryText));
    }

    private void OnFirmwareFilesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        RefreshAllSegments();
        if (SelectedFirmwareFile is not null && !CurrentProfile.FirmwareFiles.Contains(SelectedFirmwareFile))
            SelectedFirmwareFile = null;
        if (!IsFlashing)
            ClearPreflightResult();
        OnPropertyChanged(nameof(HasFirmwareFiles));
        OnPropertyChanged(nameof(ConfigurationSummaryText));
        ReloadAllFirmwareFilesCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Phase 2 (spec §8): apply ODX-derived SecurityAccess defaults to steps that
    /// are still at their factory defaults. Called on ODX import (via ConfigUpdated
    /// event) and after profile load. Only fills unset values — never overrides
    /// operator-edited or profile-saved config (C2).
    /// </summary>
    internal void ApplyOdxDefaultsIfUnset()
    {
        var config = _flashConfig?.GetSecurityAccessConfig();
        if (config is null) return;

        foreach (var step in CurrentProfile.Steps.Where(s => s.Kind == FlashStepKind.SecurityAccess))
        {
            // Only fill Level if still at factory default (0x01).
            if (step.SecurityAccess?.Level == 0x01)
            {
                step.SetSecurityAccessLevel(config.Level);
                step.SetOdxDerivedBaseline(config.Level, config.SeedLength);
            }
            // Only fill SeedLength if still at factory default (null = auto).
            if (step.SecurityAccess?.SeedLength == null)
            {
                step.SetSeedLength(config.SeedLength);
                step.SetOdxDerivedBaseline(config.Level, config.SeedLength);
            }
        }
    }

    /// <summary>Issue 2: 刷新缓存的 AllSegments 列表并通知绑定.</summary>
    private void RefreshAllSegments()
    {
        _allSegments = CurrentProfile.FirmwareFiles
            .SelectMany(f => f.Segments.Select(s => new SegmentDisplayItem(f.Path, s)))
            .ToList();
        RefreshFirmwareInventory();
        OnPropertyChanged(nameof(AllSegments));
    }

    private void RefreshFirmwareInventory(
        IReadOnlyDictionary<string, SourceFileFingerprint?>? currentSources = null)
    {
        var selectedFile = SelectedFirmwareFile ?? SelectedFirmwareInventoryItem?.SourceFile;
        FirmwareInventory.Clear();
        foreach (var file in CurrentProfile.FirmwareFiles)
        {
            if (currentSources is not null && currentSources.TryGetValue(file.Path, out var current))
                FirmwareInventory.Add(new FirmwareInventoryItem(file, current, true));
            else
                FirmwareInventory.Add(new FirmwareInventoryItem(file));
        }
        SelectedFirmwareInventoryItem = FirmwareInventory.FirstOrDefault(item =>
            ReferenceEquals(item.SourceFile, selectedFile));
        OnPropertyChanged(nameof(HasFirmwareFiles));
        OnPropertyChanged(nameof(ConfigurationSummaryText));
    }

    private void RefreshFlashDriverInventory()
    {
        FlashDriverInventory = CurrentProfile.FlashDriver is { } driver
            ? new FlashDriverInventoryItem(driver)
            : null;
        RawBinaryDriverAddressErrorText = string.Empty;
        OnPropertyChanged(nameof(HasRawBinaryDriverAddressError));
        try
        {
            _syncingRawBinaryDriverAddress = true;
            RawBinaryDriverBaseAddress = IsSelectedRawBinaryDriver
                ? FlashDriverInventory!.SourceDriver.Segments[0].StartAddress
                : 0;
        }
        finally
        {
            _syncingRawBinaryDriverAddress = false;
        }
        OnPropertyChanged(nameof(IsSelectedRawBinaryDriver));
        OnPropertyChanged(nameof(HasFlashDriver));
        OnPropertyChanged(nameof(ConfigurationSummaryText));
    }

    private void SubscribeFlashSteps()
    {
        if (_subscribedFlashSteps is not null)
        {
            _subscribedFlashSteps.CollectionChanged -= OnFlashStepsChanged;
            foreach (var step in _subscribedFlashSteps)
                step.PropertyChanged -= OnFlashStepPropertyChanged;
        }

        _subscribedFlashSteps = CurrentProfile.Steps;
        _subscribedFlashSteps.CollectionChanged += OnFlashStepsChanged;
        foreach (var step in _subscribedFlashSteps)
            step.PropertyChanged += OnFlashStepPropertyChanged;
        OnPropertyChanged(nameof(ConfigurationSummaryText));
    }

    private void OnFlashStepsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        SubscribeFlashSteps();
        if (!IsFlashing)
            ClearPreflightResult();
    }

    private void OnFlashStepPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!IsFlashing)
            ClearPreflightResult();
        OnPropertyChanged(nameof(ConfigurationSummaryText));
    }

    partial void OnSelectedFirmwareFileChanged(FirmwareFile? value)
    {
        var item = FirmwareInventory.FirstOrDefault(i => ReferenceEquals(i.SourceFile, value));
        if (!ReferenceEquals(SelectedFirmwareInventoryItem, item))
            SelectedFirmwareInventoryItem = item;
        RawBinaryAddressErrorText = string.Empty;
        OnPropertyChanged(nameof(HasRawBinaryAddressError));
        RawBinaryBaseAddress = IsSelectedRawBinary ? value!.Segments[0].StartAddress : 0;
        OnPropertyChanged(nameof(IsSelectedRawBinary));
        ReloadFirmwareFileCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedFirmwareInventoryItemChanged(FirmwareInventoryItem? value)
    {
        if (!ReferenceEquals(SelectedFirmwareFile, value?.SourceFile))
            SelectedFirmwareFile = value?.SourceFile;
        ReloadFirmwareFileCommand.NotifyCanExecuteChanged();
    }

    partial void OnRawBinaryBaseAddressChanged(uint value)
    {
        if (_restoringRawBinaryAddress)
            return;
        if (!IsSelectedRawBinary || SelectedFirmwareFile is not { } file)
            return;

        var segment = file.Segments[0];
        var segmentLength = (ulong)segment.Data.Length;
        var maxStartAddress = segmentLength == 0
            ? 0UL
            : uint.MaxValue - segmentLength + 1UL;
        if (segmentLength == 0 || value > maxStartAddress)
        {
            RawBinaryAddressErrorText =
                $"地址无效，固件长度为 {segment.Data.Length:N0} 字节时最大起始地址为 0x{maxStartAddress:X8}。";
            OnPropertyChanged(nameof(HasRawBinaryAddressError));
            try
            {
                _restoringRawBinaryAddress = true;
                RawBinaryBaseAddress = segment.StartAddress;
            }
            finally
            {
                _restoringRawBinaryAddress = false;
            }
            return;
        }

        if (!string.IsNullOrEmpty(RawBinaryAddressErrorText))
        {
            RawBinaryAddressErrorText = string.Empty;
            OnPropertyChanged(nameof(HasRawBinaryAddressError));
        }
        if (segment.StartAddress == value)
            return;

        var index = CurrentProfile.FirmwareFiles.IndexOf(file);
        if (index < 0)
            return;

        var replacement = file with
        {
            Segments = new[] { segment with { StartAddress = value } },
        };
        CurrentProfile.FirmwareFiles[index] = replacement;
        // 集合刷新会先清除旧对象的选择，这里恢复到替换后的文件，避免编辑地址后移除按钮失去目标。
        SelectedFirmwareFile = replacement;
    }

    partial void OnRawBinaryDriverBaseAddressChanged(uint value)
    {
        if (_restoringRawBinaryDriverAddress || _syncingRawBinaryDriverAddress)
            return;
        if (!IsSelectedRawBinaryDriver || CurrentProfile.FlashDriver is not { } driver)
            return;

        var segment = driver.Segments[0];
        var segmentLength = (ulong)segment.Data.Length;
        var maxStartAddress = segmentLength == 0
            ? 0UL
            : uint.MaxValue - segmentLength + 1UL;
        if (segmentLength == 0 || value > maxStartAddress)
        {
            RawBinaryDriverAddressErrorText =
                $"地址无效，驱动长度为 {segment.Data.Length:N0} 字节时最大起始地址为 0x{maxStartAddress:X8}。";
            OnPropertyChanged(nameof(HasRawBinaryDriverAddressError));
            try
            {
                _restoringRawBinaryDriverAddress = true;
                RawBinaryDriverBaseAddress = segment.StartAddress;
            }
            finally
            {
                _restoringRawBinaryDriverAddress = false;
            }
            return;
        }

        if (!string.IsNullOrEmpty(RawBinaryDriverAddressErrorText))
        {
            RawBinaryDriverAddressErrorText = string.Empty;
            OnPropertyChanged(nameof(HasRawBinaryDriverAddressError));
        }
        if (segment.StartAddress == value)
            return;

        CurrentProfile.FlashDriver = driver with
        {
            Segments = new[] { segment with { StartAddress = value } },
        };
        OnPropertyChanged(nameof(CurrentProfile));
        OnPropertyChanged(nameof(FlashDriverSegments));
        OnPropertyChanged(nameof(FlashDriverSegmentCount));
        RefreshFlashDriverInventory();
        if (!IsFlashing)
            ClearPreflightResult();
    }

    /// <summary>
    /// Issue 2: profile 切换时重新订阅 FirmwareFiles 集合并刷新 AllSegments.
    /// </summary>
    partial void OnCurrentProfileChanged(FlashProfile value)
    {
        SubscribeFirmwareFiles();
        SourceReloadPreviewText = string.Empty;
        if (SelectedFirmwareFile is not null && !CurrentProfile.FirmwareFiles.Contains(SelectedFirmwareFile))
            SelectedFirmwareFile = null;
        ReloadFirmwareFileCommand.NotifyCanExecuteChanged();
        ReloadAllFirmwareFilesCommand.NotifyCanExecuteChanged();
        ReloadFlashDriverCommand.NotifyCanExecuteChanged();
        ClearPreflightResult();
    }

    private void ClearPreflightResult()
    {
        PreflightIssues.Clear();
        HasPreflightRun = false;
        SelectedPreflightIssue = null;
        RunPlan = null;
        OnPropertyChanged(nameof(PreflightBlockerCount));
        OnPropertyChanged(nameof(PreflightWarningCount));
        OnPropertyChanged(nameof(HasPreflightIssues));
        OnPropertyChanged(nameof(PreflightSummaryText));
    }

    private void ApplyRunPlan(IReadOnlyList<FlashStep> enabledSteps, PreflightResult result)
    {
        RunPlan = result.Issues.Any(issue => issue.Severity == PreflightSeverity.Blocker)
            ? null
            : FlashRunPlan.Create(CurrentProfile, enabledSteps, result);
    }

    private bool? ConfirmRunPlan(FlashRunPlan plan)
    {
        if (_messageBoxPrompt is null)
            return true;

        try
        {
            return _messageBoxPrompt.Confirm("确认开始刷写", plan.ConfirmationText, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to show the flash run-plan confirmation dialog.");
            Status = FlashStatus.Failed;
            StatusMessage = "无法显示刷写确认对话框，未开始刷写。";
            return null;
        }
    }

    partial void OnRunPlanChanged(FlashRunPlan? value)
    {
        OnPropertyChanged(nameof(HasRunPlan));
        OnPropertyChanged(nameof(RunPlanSummaryText));
        OnPropertyChanged(nameof(RunPlanDetailText));
    }

    /// <summary>
    /// Issue 1: 当 operator 选择/更改 Erase 步骤的 Segment 索引时, 自动解析 Segment 地址
    /// 并填充到 RoutineControl 的 StartAddress/Size.
    /// </summary>
    partial void OnEraseSegmentIndexChanged(int value)
    {
        if (SelectedStep is not { Kind: FlashStepKind.Erase } step || step.RoutineControl is null) return;
        step.RoutineControl.SegmentIndex = value;
        if (SegmentAtIndex(value) is { } seg)
            step.RoutineControl.ApplySegmentAddress(seg.StartAddress, seg.Length);
        else
            step.RoutineControl.ApplySegmentAddress(0, 0);
    }

    /// <summary>
    /// Issue 1: 当选中的步骤切换时, 同步 EraseSegmentIndex 到当前 Erase 步骤的 SegmentIndex.
    /// </summary>
    partial void OnSelectedStepChanged(FlashStep? value)
    {
        // Bug fix: 直接写 _eraseSegmentIndex 不触发 [ObservableProperty] 生成的 setter,
        // UI 收不到 EraseSegmentIndex 的 PropertyChanged 通知, ComboBox 显示空选择.
        // 用属性赋值触发 setter -> OnEraseSegmentIndexChanged -> 同步地址. 循环安全:
        // OnEraseSegmentIndexChanged 写回 step.RoutineControl.SegmentIndex, 但 RoutineControlParams
        // 的 SegmentIndex setter 有相等检查 (if (_segmentIndex == value) return), 值相同时 no-op.
        if (value is { Kind: FlashStepKind.Erase, RoutineControl: { } rc })
            EraseSegmentIndex = rc.SegmentIndex;
        else
            EraseSegmentIndex = -1;
    }

    /// <summary>
    /// SecurityAccessMode values for the property panel ComboBox.
    /// </summary>
    public IReadOnlyList<SecurityAccessMode> SecurityAccessModes { get; } =
        Enum.GetValues<SecurityAccessMode>().Where(m => m != SecurityAccessMode.Auto).ToArray(); // Auto is a Phase-1 placeholder; exclude from UI.

    /// <summary>
    /// EcuResetType values for the property panel ComboBox.
    /// </summary>
    public IReadOnlyList<EcuResetType> EcuResetTypes { get; } =
        Enum.GetValues<EcuResetType>();

    /// <summary>
    /// ChecksumAlgorithm values for the Verify step ComboBox.
    /// </summary>
    public IReadOnlyList<ChecksumAlgorithm> ChecksumAlgorithms { get; } =
        Enum.GetValues<ChecksumAlgorithm>();

    /// <summary>
    /// Issue 3: CRC 算法预设名称列表 (用于 Verify 步骤 ComboBox).
    /// 前 4 项对应 CrcParameters.Presets, 最后一项 "Custom".
    /// </summary>
    public IReadOnlyList<string> CrcPresetNames { get; } =
        [.. PeakCan.Host.Core.Uds.FlashPipeline.CrcParameters.PresetNames, "自定义"];

    /// <summary>
    /// AddressingMode values for the per-step ComboBox.
    /// </summary>
    public IReadOnlyList<PeakCan.Host.Core.Uds.FlashPipeline.AddressingMode> AddressingModes { get; } =
        Enum.GetValues<PeakCan.Host.Core.Uds.FlashPipeline.AddressingMode>();

    /// <summary>
    /// CommunicationSubFunction values for the 0x28 step ComboBox.
    /// </summary>
    public IReadOnlyList<PeakCan.Host.Core.Uds.CommunicationSubFunction> CommunicationSubFunctions { get; } =
        Enum.GetValues<PeakCan.Host.Core.Uds.CommunicationSubFunction>();

    /// <summary>
    /// Kinds the operator can add via the "Add Step" dropdown. Excludes
    /// <see cref="FlashStepKind.SessionControl"/> (no configurable parameters, always runs).
    /// </summary>
    public static IReadOnlyList<FlashStepKind> AddableKinds { get; } =
    [
        FlashStepKind.PreCheck,
        FlashStepKind.SecurityAccess,
        FlashStepKind.Erase,
        FlashStepKind.DownloadTransfer,
        FlashStepKind.Verify,
        FlashStepKind.EcuReset,
        FlashStepKind.CommunicationControl,
        FlashStepKind.DtcControl,
        FlashStepKind.DependencyCheck,
        FlashStepKind.FlashDriverDownload,
    ];

    public ObservableCollection<UdsLogLine>? Log { get; private set; }

    public void AttachLog(ObservableCollection<UdsLogLine> log)
    {
        ArgumentNullException.ThrowIfNull(log);
        Log = log;
    }

    /// <summary>
    /// 在不启动总线通信的情况下执行配置检查。操作员可以先修复问题，再按开始按钮，
    /// 而不是用一次真正的刷写来验证配置是否可用。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanCheckConfiguration))]
    private void CheckConfiguration()
    {
        var preflight = EvaluatePreflight();
        RefreshFirmwareInventory(_lastPreflightSourceFingerprints);
        ApplyPreflightResult(preflight);
        ApplyRunPlan(CurrentProfile.Steps.Where(step => step.IsEnabled).ToList(), preflight);
        Status = FlashStatus.Idle;
        StatusMessage = PreflightBlockerCount > 0
            ? "配置检查未通过，请先修复阻断项。"
            : PreflightWarningCount > 0
                ? "配置检查完成，请确认警告后再开始。"
                : "配置检查通过，可以开始刷写。";
    }

    private bool CanCheckConfiguration() => !IsFlashing;

    /// <summary>重新读取固件源文件状态。已解析到内存的段不受源文件变化影响。</summary>
    [RelayCommand(CanExecute = nameof(CanEditSteps))]
    private void RefreshFirmwareInventoryState()
    {
        RefreshFirmwareInventory();
        ReloadFirmwareFileCommand.NotifyCanExecuteChanged();
        ReloadAllFirmwareFilesCommand.NotifyCanExecuteChanged();
    }

    /// <summary>重新读取刷写驱动源文件状态。已加载到内存的数据不受源文件变化影响。</summary>
    [RelayCommand(CanExecute = nameof(CanEditSteps))]
    private void RefreshFlashDriverInventoryState()
    {
        RefreshFlashDriverInventory();
        ReloadFlashDriverCommand.NotifyCanExecuteChanged();
    }

    /// <summary>重新解析选中的固件源文件，并保留裸二进制已设置的目标地址。</summary>
    [RelayCommand(CanExecute = nameof(CanReloadFirmwareFile))]
    private void ReloadFirmwareFile()
    {
        if (SelectedFirmwareFile is not { } currentFile)
            return;

        try
        {
            var reloaded = FirmwareFileParser.ParseFile(currentFile.Path);
            reloaded = PreserveRawBinaryAddress(currentFile, reloaded);
            var index = CurrentProfile.FirmwareFiles.IndexOf(currentFile);
            if (index < 0)
                return;

            SourceReloadPreviewText = BuildSourceReloadPreview(currentFile, reloaded);
            if (_messageBoxPrompt is not null
                && !_messageBoxPrompt.Confirm("确认重新加载固件", SourceReloadPreviewText, null))
            {
                Status = FlashStatus.Idle;
                StatusMessage = "已取消重新加载固件。";
                return;
            }

            CurrentProfile.FirmwareFiles[index] = reloaded;
            SelectedFirmwareFile = reloaded;
            Status = FlashStatus.Idle;
            StatusMessage = $"已重新加载固件：{IOPath.GetFileName(reloaded.Path)}（{reloaded.Segments.Count} 个段）";
            ClearPreflightResult();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to reload firmware file {Path}", currentFile.Path);
            Status = FlashStatus.Failed;
            StatusMessage = $"固件重新加载失败：{ex.Message}";
        }
    }

    private bool CanReloadFirmwareFile()
        => CanEditSteps()
           && SelectedFirmwareFile is { } file
           && File.Exists(file.Path);

    /// <summary>重新解析当前 profile 中全部可访问的固件，保留文件顺序和裸二进制地址。</summary>
    [RelayCommand(CanExecute = nameof(CanReloadAllFirmwareFiles))]
    private void ReloadAllFirmwareFiles()
    {
        var files = CurrentProfile.FirmwareFiles;
        if (files.Count == 0)
            return;

        var selectedIndex = SelectedFirmwareFile is { } selected
            ? files.IndexOf(selected)
            : -1;
        var replacements = new List<(int Index, FirmwareFile File)>();
        var failures = new List<string>();

        for (var index = 0; index < files.Count; index++)
        {
            var current = files[index];
            try
            {
                var reloaded = FirmwareFileParser.ParseFile(current.Path);
                replacements.Add((index, PreserveRawBinaryAddress(current, reloaded)));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to reload firmware file {Path}", current.Path);
                failures.Add($"{IOPath.GetFileName(current.Path)}：{ex.Message}");
            }
        }

        foreach (var (index, replacement) in replacements)
            files[index] = replacement;

        if (selectedIndex >= 0 && selectedIndex < files.Count)
            SelectedFirmwareFile = files[selectedIndex];

        if (replacements.Count == 0)
        {
            ClearPreflightResult();
            Status = FlashStatus.Failed;
            StatusMessage = $"固件全部重新加载失败：{string.Join("；", failures)}";
            return;
        }

        ClearPreflightResult();
        SourceReloadPreviewText = failures.Count == 0
            ? $"批量重载完成，共更新 {replacements.Count} 个固件。"
            : $"批量重载完成，成功 {replacements.Count} 个，失败 {failures.Count} 个。";
        Status = FlashStatus.Idle;
        StatusMessage = failures.Count == 0
            ? $"已重新加载全部固件（{replacements.Count}/{files.Count}）"
            : $"已重新加载 {replacements.Count}/{files.Count} 个固件，{failures.Count} 个失败：{string.Join("；", failures)}";
    }

    private bool CanReloadAllFirmwareFiles()
        => CanEditSteps()
           && CurrentProfile.FirmwareFiles.Any(file => File.Exists(file.Path));

    /// <summary>重新解析当前刷写驱动，并保留裸二进制驱动已设置的 RAM 地址。</summary>
    [RelayCommand(CanExecute = nameof(CanReloadFlashDriver))]
    private void ReloadFlashDriver()
    {
        if (CurrentProfile.FlashDriver is not { } currentDriver)
            return;

        try
        {
            var driver = LoadFlashDriverSnapshot(currentDriver.Path, currentDriver);
            ApplyFlashDriver(driver);
            Status = FlashStatus.Idle;
            StatusMessage = $"已重新加载刷写驱动：{IOPath.GetFileName(driver.Path)}（{driver.Data.Length} 字节，{driver.Segments.Count} 个段）";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to reload flash driver {Path}", currentDriver.Path);
            Status = FlashStatus.Failed;
            StatusMessage = $"刷写驱动重新加载失败：{ex.Message}";
        }
    }

    private bool CanReloadFlashDriver()
        => CanEditSteps()
           && CurrentProfile.FlashDriver is { } driver
           && File.Exists(driver.Path);

    private PreflightResult EvaluatePreflight()
    {
        var enabled = CurrentProfile.Steps.Where(s => s.IsEnabled).ToList();
        var result = FlashPreflightChecker.Check(CurrentProfile, enabled,
            _diagnosticResponseIdProvider(), File.Exists);
        var currentSources = CaptureCurrentSourceFingerprints();
        _lastPreflightSourceFingerprints = currentSources;
        return AppendSourceConsistencyIssues(result, currentSources);
    }

    private Dictionary<string, SourceFileFingerprint?> CaptureCurrentSourceFingerprints()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in CurrentProfile.FirmwareFiles)
            paths.Add(file.Path);
        if (CurrentProfile.FlashDriver is { } driver)
            paths.Add(driver.Path);

        return paths.ToDictionary(
            path => path,
            SourceFileFingerprint.TryCapture,
            StringComparer.OrdinalIgnoreCase);
    }

    private PreflightResult AppendSourceConsistencyIssues(
        PreflightResult result,
        IReadOnlyDictionary<string, SourceFileFingerprint?> currentSources)
    {
        var issues = result.Issues.ToList();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in CurrentProfile.FirmwareFiles)
        {
            if (!seenPaths.Add(file.Path)) continue;
            currentSources.TryGetValue(file.Path, out var currentFingerprint);
            AddSourceConsistencyIssue(
                issues,
                "固件",
                PreflightResourceKind.Firmware,
                file.Path,
                file.SourceFingerprint,
                currentFingerprint);
        }

        if (CurrentProfile.FlashDriver is { } driver && seenPaths.Add(driver.Path))
        {
            currentSources.TryGetValue(driver.Path, out var currentFingerprint);
            AddSourceConsistencyIssue(
                issues,
                "刷写驱动",
                PreflightResourceKind.FlashDriver,
                driver.Path,
                driver.SourceFingerprint,
                currentFingerprint);
        }

        return result with { Issues = issues };
    }

    private static void AddSourceConsistencyIssue(
        List<PreflightIssue> issues,
        string sourceKind,
        PreflightResourceKind resourceKind,
        string path,
        SourceFileFingerprint? loadedFingerprint,
        SourceFileFingerprint? currentFingerprint)
    {
        if (loadedFingerprint is null)
        {
            issues.Add(new PreflightIssue(
                PreflightSeverity.Warning,
                -1,
                string.Empty,
                $"{sourceKind}未记录来源指纹，将使用已加载内存快照：{path}")
            {
                ResourceKind = resourceKind,
                ResourcePath = path,
            });
            return;
        }

        if (currentFingerprint is null)
        {
            issues.Add(new PreflightIssue(
                PreflightSeverity.Warning,
                -1,
                string.Empty,
                $"{sourceKind}源文件不可访问，当前将使用已加载内存快照：{path}")
            {
                ResourceKind = resourceKind,
                ResourcePath = path,
            });
            return;
        }

        if (!loadedFingerprint.Matches(currentFingerprint))
        {
            issues.Add(new PreflightIssue(
                PreflightSeverity.Warning,
                -1,
                string.Empty,
                $"{sourceKind}源文件已变更，当前将使用已加载内存快照：{path}。如需使用新文件，请重新加载。")
            {
                ResourceKind = resourceKind,
                ResourcePath = path,
            });
        }
    }

    private bool SourcesChangedSinceLastPreflight()
    {
        var currentSources = CaptureCurrentSourceFingerprints();
        foreach (var (path, before) in _lastPreflightSourceFingerprints)
        {
            currentSources.TryGetValue(path, out var after);
            if (before is not null && !before.Matches(after))
                return true;
        }

        return false;
    }

    private void ApplyPreflightResult(PreflightResult result)
    {
        PreflightIssues.Clear();
        foreach (var issue in result.Issues)
            PreflightIssues.Add(issue);

        HasPreflightRun = true;
        SelectedPreflightIssue = null;
        OnPropertyChanged(nameof(PreflightBlockerCount));
        OnPropertyChanged(nameof(PreflightWarningCount));
        OnPropertyChanged(nameof(HasPreflightIssues));
        OnPropertyChanged(nameof(PreflightSummaryText));
    }

    private void ResetExecutionTimeline()
    {
        ExecutionTimeline.Clear();
        HasExecutionTimeline = false;
        HasExecutionResult = false;
        ExecutionResultText = "尚未执行";
        ExecutionResultAuxiliaryText = string.Empty;
    }

    private void InitializeExecutionTimeline(IReadOnlyList<FlashStep> enabledSteps)
    {
        ExecutionTimeline.Clear();
        for (var i = 0; i < enabledSteps.Count; i++)
            ExecutionTimeline.Add(new FlashStepTimelineItem(i + 1, enabledSteps[i].Kind));

        HasExecutionTimeline = ExecutionTimeline.Count > 0;
        HasExecutionResult = false;
        ExecutionResultText = "刷写进行中…";
        ExecutionResultAuxiliaryText = string.Empty;
    }

    private void ApplyProgressToTimeline(FlashProgress progress)
    {
        if (ExecutionTimeline.Count == 0) return;

        var currentIndex = progress.CurrentStepIndex - 1;
        for (var i = 0; i < currentIndex && i < ExecutionTimeline.Count; i++)
        {
            if (ExecutionTimeline[i].State == FlashTimelineState.Pending)
                ExecutionTimeline[i].MarkSucceeded();
        }

        if (currentIndex < 0 || currentIndex >= ExecutionTimeline.Count) return;
        var current = ExecutionTimeline[currentIndex];
        current.DoneBytes = progress.CurrentStepDoneBytes;
        current.TotalBytes = progress.CurrentStepTotalBytes;

        switch (progress.Status)
        {
            case FlashStatus.Running:
                current.MarkRunning(progress.Message);
                break;
            case FlashStatus.Success:
                current.MarkSucceeded();
                break;
            case FlashStatus.Failed:
                current.MarkFailed(progress.Message);
                break;
            case FlashStatus.Cancelled:
                current.MarkCancelled();
                break;
        }
    }

    private void ApplyExecutionSummary(FlashExecutionSummary? summary, FlashTeardownResult teardown)
    {
        if (summary is null)
        {
            var active = ExecutionTimeline.FirstOrDefault(item => item.State == FlashTimelineState.Running);
            active?.MarkFailed("执行阶段异常终止");
            ExecutionResultText = "刷写失败";
            ExecutionResultAuxiliaryText = teardown.Succeeded ? "资源释放成功" : "资源释放失败";
            HasExecutionResult = true;
            return;
        }

        foreach (var step in summary.Steps)
        {
            var index = step.StepIndex - 1;
            if (index >= 0 && index < ExecutionTimeline.Count)
                ExecutionTimeline[index].ApplyResult(step);
        }

        for (var i = summary.Steps.Count; i < ExecutionTimeline.Count; i++)
        {
            if (ExecutionTimeline[i].State == FlashTimelineState.Pending)
                ExecutionTimeline[i].MarkSkipped();
        }

        ExecutionResultText = summary.Outcome switch
        {
            FlashRunOutcome.Success => "刷写成功",
            FlashRunOutcome.Cancelled => "刷写已取消",
            FlashRunOutcome.Timeout => "刷写失败：超时/无响应",
            _ => "刷写失败",
        };

        var resetText = summary.AutoReset.Attempted
            ? summary.AutoReset.Succeeded ? "自动复位成功" : "自动复位失败"
            : "未执行自动复位";
        var teardownText = teardown.Succeeded ? "资源释放成功" : "资源释放失败";
        ExecutionResultAuxiliaryText = $"{resetText} · {teardownText}";
        HasExecutionResult = true;
    }

    /// <summary>
    /// 预检问题使用启用步骤序号定位。点击问题后把步骤列表切换到对应行，
    /// 让操作员可以直接修复问题。
    /// </summary>
    partial void OnSelectedPreflightIssueChanged(PreflightIssue? value)
    {
        if (value is { ResourceKind: PreflightResourceKind.Firmware, ResourcePath: { } firmwarePath })
        {
            SelectedFirmwareFile = FirmwareInventory
                .FirstOrDefault(item => string.Equals(
                    item.SourceFile.Path, firmwarePath, StringComparison.OrdinalIgnoreCase))?.SourceFile;
            if (SelectedFirmwareFile is not null)
                return;
        }

        if (value is { ResourceKind: PreflightResourceKind.FlashDriver, ResourcePath: { } driverPath }
            && CurrentProfile.FlashDriver is { } driver
            && string.Equals(driver.Path, driverPath, StringComparison.OrdinalIgnoreCase))
        {
            RefreshFlashDriverInventory();
            return;
        }

        if (value is not { StepIndex: >= 0 }) return;
        SelectedStep = CurrentProfile.Steps
            .Where(s => s.IsEnabled)
            .ElementAtOrDefault(value.StepIndex);
    }

    /// <summary>
    /// Start a flash run: preflight → freeze the run context → build + attach the secondary
    /// stack → drive the executor.
    /// <para>
    /// <b>Reentrancy gate:</b> the entry acquires <see cref="_startGate"/> with
    /// <see cref="Interlocked.Exchange(ref int, int)"/> — a second Start is refused
    /// synchronously (returns a completed task) before any preflight, context or stack work.
    /// <see cref="IsFlashing"/> is set even earlier than the preflight so the UI locks the
    /// configuration the moment Start is accepted, not after the stack exists.
    /// </para>
    /// <para>
    /// <b>Failure before the run body:</b> a preflight blocker publishes a Failed status and
    /// returns without building a stack; the <c>finally</c> then clears the gate and
    /// <see cref="IsFlashing"/> because <see cref="CurrentRunTask"/> was never assigned.
    /// On the normal path the gate is released by <see cref="RunFlashOnceAsync"/>'s finally.
    /// </para>
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanStart))]
    internal Task StartAsync()
    {
        // 防御：已在刷写时直接返回。检查放在取门禁之前，避免"取了门禁又立刻释放"的路径。
        if (IsFlashing) return Task.CompletedTask;
        // 同步占位：第二个 StartAsync 立即返回，不建第二个栈。
        if (Interlocked.Exchange(ref _startGate, 1) == 1) return Task.CompletedTask;
        // Task 12: 取跨 host 的刷写/HIL 租约。必须在任何 await / 文件读取 / 建栈之前
        // （预检本身要读固件）。被 HIL 占用时立即复位占位并返回，不进入运行态。
        if (!_operationGate.TryAcquire(DiagnosticOperationOwner.Flash, out var lease))
        {
            Status = FlashStatus.Failed;
            StatusMessage = "HIL 正在运行或试运行，请先停止后再开始刷写。";
            Interlocked.Exchange(ref _startGate, 0);
            return Task.CompletedTask;
        }
        try
        {
            IsFlashing = true;                 // 建栈前即进入不可编辑状态

            // Task 7: 每轮开始清掉上一轮的步骤/失败位置/明细、summary 与 teardown。否则上一轮
            // 的结果会跟着新一轮展示，报告也会拿到过期摘要/teardown（预检失败路径不会写入新的）。
            Volatile.Write(ref _lastSummary, null);
            Volatile.Write(ref _lastTeardown, null);
            LastReport = null;
            ProgressPercent = 0;
            CurrentStepIndex = 0;
            TotalSteps = 0;
            LastFailure = null;
            FailedStepIndex = -1;
            FailedStepName = string.Empty;
            FailureDetailText = string.Empty;
            CurrentStepName = string.Empty;
            ClearPreflightResult();
            ResetExecutionTimeline();
            Status = FlashStatus.Idle;
            StatusMessage = "正在检查配置…";

            var runId = Guid.NewGuid();

            // 副栈建立前的完整预检：无步骤、SecurityAccess 缺失/Auto/DLL 路径、手动密钥、
            // 同寻址退化、段索引越界、固件文件/解析、编程 CAN ID 为 0 都必须在接触总线前
            // 拦下。预检还会一次性解析固件，结果直接进入冻结上下文。
            var enabled = CurrentProfile.Steps.Where(s => s.IsEnabled).ToList();
            var preflight = EvaluatePreflight();
            ApplyPreflightResult(preflight);
            ApplyRunPlan(enabled, preflight);
            var blockers = preflight.Issues
                .Where(i => i.Severity == PreflightSeverity.Blocker).ToList();
            if (blockers.Count > 0)
            {
                _logger.LogWarning("Flash run {RunId} preflight refused: {Blockers}",
                    runId, string.Join("；", blockers.Select(b => b.Message)));
                Status = FlashStatus.Failed;
                StatusMessage = string.Join("；", blockers.Select(b =>
                    b.StepIndex >= 0 ? $"第 {b.StepIndex + 1} 步 {b.StepName}：{b.Message}" : b.Message));
                return Task.CompletedTask;
            }

            // 警告不阻断，但必须有落点：写日志供事后定位（UI 仍正常启动刷写）。
            var warnings = preflight.Issues
                .Where(i => i.Severity == PreflightSeverity.Warning).ToList();
            if (warnings.Count > 0)
            {
                _logger.LogWarning("Flash preflight warnings: {Warnings}",
                    string.Join("；", warnings.Select(w => w.Message)));
            }

            if (RunPlan is not { } runPlan)
            {
                Status = FlashStatus.Failed;
                StatusMessage = "无法生成刷写运行计划，未开始刷写。";
                return Task.CompletedTask;
            }

            StatusMessage = "等待确认运行计划…";
            var confirmation = ConfirmRunPlan(runPlan);
            if (confirmation is not true)
            {
                if (confirmation is false)
                {
                    Status = FlashStatus.Idle;
                    StatusMessage = "已取消启动，运行计划已保留。";
                }
                return Task.CompletedTask;
            }

            if (SourcesChangedSinceLastPreflight())
            {
                RunPlan = null;
                PreflightIssues.Add(new PreflightIssue(
                    PreflightSeverity.Warning,
                    -1,
                    string.Empty,
                    "确认期间源文件发生变化，请重新检查配置后再开始。"));
                OnPropertyChanged(nameof(PreflightWarningCount));
                OnPropertyChanged(nameof(HasPreflightIssues));
                OnPropertyChanged(nameof(PreflightSummaryText));
                Status = FlashStatus.Idle;
                StatusMessage = "确认期间源文件发生变化，请重新检查配置后再开始。";
                return Task.CompletedTask;
            }

            // 建栈之后的每一步（AttachToRouter / _activeStack 发布 / CTS 创建）都可能抛异常。
            // 这些异常必须在这里统一收拾：拆栈、清发布、记 teardown、报 Failed，而不是让
            // 异常穿出 [RelayCommand] 或把已 attached 的副栈留在路由器上。
            ISecondaryFlashStack? stack = null;
            try
            {
                // 冻结执行上下文：此后 RunFlashOnceAsync 只读 context，不再触碰可变 profile。
                var context = FlashRunContext.Create(
                    runId,
                    enabled.Select(ToSnapshot).ToList(),
                    preflight.FirmwareFiles,
                    preflight.Driver,
                    preflight.FirmwareByStep,
                    CurrentProfile.ProgrammingCanId,
                    CurrentProfile.AutoResetOnFailure);
                RunContext = context;

                var secStep = context.Steps.FirstOrDefault(s => s.Kind == FlashStepKind.SecurityAccess);
                stack = secStep is not null
                    ? _stackFactory.Build(secStep, context.ProgrammingCanId) : null;

                stack?.AttachToRouter();
                // Expose the run's stack to the transport-params panel (Volatile write — the panel
                // polls from the UI thread while the run continues on thread-pool threads). Cleared
                // in RunFlashOnceAsync's finally BEFORE teardown so a disposed stack is never visible.
                Volatile.Write(ref _activeStack, stack);

                // 启动日志带 RunId：与报告里的 RunId 一致，便于把日志/报告/操作员反馈对起来。
                _logger.LogInformation(
                    "Flash run {RunId} starting: {StepCount} steps, programming 0x{RequestId:X3}/0x{ResponseId:X3}.",
                    context.RunId, context.Steps.Count,
                    context.ProgrammingCanId.RequestId, context.ProgrammingCanId.ResponseId);

                _runCts?.Dispose();
                _runCts = new CancellationTokenSource();
                // MEDIUM-1: link the run's CT to ApplicationStopping so App.OnExit's host.StopAsync
                // cascade cancels an in-flight flash (not just StopForWindowClose). The linked CTS
                // ties the two without the run seeing StopForWindowClose's CT as the trigger.
                _linkedLifetimeCts?.Dispose();
                _linkedLifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(
                    _runCts.Token, _lifetime.ApplicationStopping);
                var ct = _linkedLifetimeCts.Token;

                Status = FlashStatus.Running;
                StatusMessage = "刷写中…";
                TotalSteps = context.Steps.Count;
                CurrentStepIndex = 0;
                InitializeExecutionTimeline(enabled);

                // MEDIUM-1: capture the in-flight run so App.OnExit can await the finally (which
                // releases the native OEM-DLL handle) BEFORE _host.Dispose(). We can't reference
                // StartAsync's own Task from inside its own body, so we wrap the real work in a
                // TaskCompletionSource, assign its task to CurrentRunTask SYNCHRONOUSLY (before
                // StartAsync yields), and return the inner async method's Task directly so the
                // caller's await observes the TRUE terminal state (including the finally). The TCS
                // task settles in that finally AFTER teardown and the gate/UI reset.
                var tcs = new TaskCompletionSource<object?>();
                CurrentRunTask = tcs.Task;
                return RunFlashOnceAsync(tcs, context, stack, lease, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Flash startup for run {RunId} failed after preflight.", runId);
                Volatile.Write(ref _activeStack, null);
                var cleanup = TeardownStack(runId, stack);
                // 启动失败即视为一次失败的清理：报告里必须看到错误原因，而不是"干净收尾"。
                Volatile.Write(ref _lastTeardown,
                    new FlashTeardownResult(false, cleanup.Error ?? ex.Message));
                Status = FlashStatus.Failed;
                StatusMessage = ex.Message;
                return Task.CompletedTask;
            }
        }
        finally
        {
            // 预检失败/建栈前异常也必须复位；正常路径由 RunFlashOnceAsync 的 finally 复位。
            if (CurrentRunTask is null)
            {
                IsFlashing = false;
                Interlocked.Exchange(ref _startGate, 0);
                // 早退路径（预检阻断 / 建栈前异常）在同一处释放刷写租约。
                lease.Dispose();
            }
        }
    }

    /// <summary>
    /// The actual flash run body, extracted so <see cref="StartAsync"/> can capture the
    /// in-flight task for <see cref="CurrentRunTask"/> (MEDIUM-1). Drives the executor from the
    /// frozen <paramref name="context"/> only — never from <see cref="CurrentProfile"/> — then
    /// tears the stack down and settles <paramref name="tcs"/> so the captured task reflects the
    /// true terminal state (including the finally).
    /// <para>
    /// <b>Outcome mapping:</b> <see cref="PipelineExecutor.ExecuteDetailedAsync"/> never throws a
    /// step exception; success/cancel/failure/timeout all come back as a
    /// <see cref="FlashExecutionSummary"/>. The VM maps <see cref="FlashExecutionSummary.Outcome"/>
    /// to the UI status and surfaces <see cref="FlashExecutionSummary.Exception"/>'s message on
    /// failure (Timeout has no dedicated <see cref="FlashStatus"/>, so it maps to Failed).
    /// </para>
    /// <para>
    /// <b>Thread safety:</b> The PipelineExecutor uses <c>ConfigureAwait(false)</c> internally,
    /// so the outer catch/finally blocks run on a thread-pool thread as well.
    /// <c>[ObservableProperty]</c> setters fire PropertyChanged, which WPF binding handles
    /// on the same thread — that would crash with InvalidOperationException (cross-thread UI
    /// access). Progress writes are marshalled with an asynchronous <c>Post</c>; the
    /// <b>terminal</b> block (Status / IsFlashing / CurrentRunTask / tcs settle / Last*
    /// publish) is <c>Post</c>ed to the UI thread and awaited asynchronously with a timeout,
    /// so this method's task cannot complete before the UI state is reset — otherwise
    /// <c>await StartAsync()</c> could return while <see cref="IsFlashing"/> is still true,
    /// and an immediate second Start would be silently discarded. It is never dispatched from
    /// the thread pool with a blocking <c>Send</c> (an idle/blocked UI thread would deadlock).
    /// The teardown calls (DetachFromRouter/Dispose) are not UI-bound and run inline on the
    /// thread-pool thread.
    /// </para>
    /// </summary>
    private async Task RunFlashOnceAsync(
        TaskCompletionSource<object?> tcs,
        FlashRunContext context,
        ISecondaryFlashStack? stack,
        IDisposable lease,
        CancellationToken ct)
    {
        // Capture the UI SynchronizationContext BEFORE the first ConfigureAwait(false) —
        // the method's catch/finally blocks need to marshal [ObservableProperty] writes
        // back to the UI thread to avoid WPF cross-thread InvalidOperationException.
        // When null (e.g. test environment with no WPF Dispatcher), the helpers fall back
        // to direct synchronous execution — safe for tests because there's no UI binding
        // thread to protect.
        var uiContext = SynchronizationContext.Current;
        // 意外异常时才让 CurrentRunTask 失败；步骤失败/取消都已是正常终态（不 fault）。
        Exception? terminalException = null;
        // 终态 Status 不在这里异步 Post：与 IsFlashing/tcs 一并在 finally 的同步终态块里落地，
        // 保证 await StartAsync() 返回时 Status 已是终值（不会先看到 Running 再变）。
        FlashStatus? finalStatus = null;
        string? finalStatusMessage = null;
        // Task 7: 失败位置也必须在终态块里落到 UI 线程（属性 setter 会发 PropertyChanged）。
        // 声明在 try 外，finally 才能读到。
        FlashFailureInfo? finalFailure = null;
        int finalFailedStepIndex = -1;
        string finalFailedStepName = string.Empty;
        string finalFailureDetail = string.Empty;
        // Task 8: 主结果的真实 outcome。不能用 FlashStatus 反推——Timeout 在 UI 里被压成 Failed，
        // 报告必须保留超时语义。执行器摘要优先，异常/取消路径在这里兜底。
        FlashRunOutcome? finalOutcome = null;
        // Task 8: 摘要由执行器返回后暂存在本地；在 UI 终态块里才发布到 LastSummary。
        FlashExecutionSummary? summary = null;
        try
        {
            // 段地址解析走冻结的扁平段列表（与 ToSnapshot 的 SegmentIndex 同一顺序）。
            PipelineExecutor.SegmentAddressResolver? segResolver = idx =>
                (idx >= 0 && idx < context.Segments.Count) ? context.Segments[idx].StartAddress : null;

            var driveClient = stack?.Client ??
                throw new InvalidOperationException("Secondary stack was not built (no SecurityAccess step).");
            var progress = new Progress<FlashProgress>(OnProgress);

            // 执行期只读 context：固件、driver、AutoReset 都是启动时冻结的值。
            summary = await PipelineExecutor.ExecuteDetailedAsync(
                driveClient, context.Steps,
                (step, index) => context.FirmwareByStep.TryGetValue(index, out var fw) ? fw : null,
                segResolver,
                context.FlashDriver,
                context.AutoResetOnFailure,
                progress, ct).ConfigureAwait(false);

            // Task 8 的报告要复用本轮摘要；同时从中取失败步骤的结构化位置。
            finalOutcome = summary.Outcome;
            var failedStep = summary.Steps.FirstOrDefault(s => s.Failure is not null);
            if (failedStep is not null)
            {
                finalFailure = failedStep.Failure;
                finalFailedStepIndex = failedStep.StepIndex - 1;
                finalFailedStepName = UdsDisplayText.StepKindText(failedStep.Kind);
                finalFailureDetail = FormatFailureDetail(failedStep.Failure);
            }

            switch (summary.Outcome)
            {
                case FlashRunOutcome.Success:
                    finalStatus = FlashStatus.Success;
                    finalStatusMessage = MapProgressMessage(FlashStatus.Success, null, StatusMessage);
                    break;

                case FlashRunOutcome.Cancelled:
                    finalStatus = FlashStatus.Cancelled;
                    finalStatusMessage = MapProgressMessage(FlashStatus.Cancelled, null, StatusMessage);
                    break;

                // Timeout has no dedicated FlashStatus — it is a failure for the operator, but
                // the UI copy must say "超时/无响应" (spec 2.3): "no response" is a P2 timeout.
                case FlashRunOutcome.Timeout:
                    if (summary.Exception is { } timeoutFailure)
                        _logger.LogError(timeoutFailure, "Flash run {RunId} timed out.", context.RunId);
                    finalStatus = FlashStatus.Failed;
                    finalStatusMessage = summary.Exception is { } timeout
                        ? $"超时/无响应：{timeout.Message}"
                        : "超时/无响应：ECU 未在 P2 时间内响应。";
                    break;

                case FlashRunOutcome.Failed:
                default:
                    if (summary.Exception is { } failure)
                        _logger.LogError(failure, "Flash run {RunId} failed.", context.RunId);
                    finalStatus = FlashStatus.Failed;
                    finalStatusMessage = summary.Exception?.Message ?? "刷写失败。";
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            // 防御：ExecuteDetailedAsync 已把取消收进 summary；这里兜住执行器之外的取消。
            finalOutcome = FlashRunOutcome.Cancelled;
            finalStatus = FlashStatus.Cancelled;
            finalStatusMessage = MapProgressMessage(FlashStatus.Cancelled, null, StatusMessage);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Flash run {RunId} failed.", context.RunId);
            terminalException = ex;
            finalOutcome = FlashRunOutcome.Failed;
            finalStatus = FlashStatus.Failed;
            finalStatusMessage = ex.Message;
        }
        finally
        {
            // Strict teardown order: detach the receive adapter BEFORE releasing the
            // client/isoTp/DllKey, so no late router frame is delivered to a disposing
            // IsoTpLayer (which would fault the SDK read thread). These are infrastructure
            // calls — thread-safe and not UI-bound. The params panel is detached FIRST so
            // it never observes a disposed stack.
            Volatile.Write(ref _activeStack, null);
            // teardown 包 try/catch：失败只记录到 LastTeardown（Task 8 报告用），
            // 不改写主 Status —— teardown 与主结果/自动复位是平级的。
            var teardown = TeardownStack(context.RunId, stack);
            // Task 8: 组装主结果。主 outcome / auto-reset / teardown 是平级的三个结果，
            // teardown 失败只体现在 Teardown 字段，不改写主 outcome。
            var runResult = new FlashRunResult(
                context.RunId,
                summary?.Outcome ?? finalOutcome ?? FlashRunOutcome.Failed,
                summary?.Steps ?? Array.Empty<FlashStepResult>(),
                summary?.AutoReset ?? new FlashAutoResetResult(false, false, null),
                teardown);
            // 报告构造可能扫整个固件算 SHA-256，放在线程池侧；赋值再回 UI 线程（会发 PropertyChanged）。
            // 构造失败不能让终态结算失败——报告缺席时导出命令保持禁用。
            FlashReport? report = null;
            try
            {
                report = FlashReportFactory.Create(context, runResult);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to build the flash report for run {RunId}; export stays disabled.",
                    context.RunId);
            }
            _logger.LogInformation(
                "Flash run {RunId} finished: outcome={Outcome}, teardown={TeardownSucceeded}.",
                context.RunId, runResult.Outcome, teardown.Succeeded);
            // 先释放启动占位（同步执行体，不依赖 UI 回调），再异步等待终态块落到 UI。
            // CurrentRunTask 的完成必须晚于副栈清理、Status/IsFlashing、_startGate=0。
            Interlocked.Exchange(ref _startGate, 0);
            // 副栈已 teardown，总线已归还；释放跨 host 租约让 HIL 可以启动。
            lease.Dispose();
            var fault = terminalException;
            var status = finalStatus;
            var statusMessage = finalStatusMessage;
            // 终态块：Post 到 UI（不阻塞 UI 线程，避免从线程池同步 Send 造成死锁），
            // 本方法异步等待其完成；超时则内联执行同一块（once 守卫防重复）并记 Warning。
            // 状态更新若抛异常（绑定/通知），块内 finally 仍会清 CurrentRunTask 并结算 tcs。
            await ApplyTerminalStateAsync(uiContext, () =>
            {
                try
                {
                    // 逐项独立保护，且门禁先复位：Status/StatusMessage 的绑定异常绝不能把
                    // IsFlashing 卡在 true（否则 Start 永久禁用）。
                    RunTerminalGuarded(() => IsFlashing = false);
                    if (status is { } s)
                    {
                        RunTerminalGuarded(() =>
                        {
                            Status = s;
                            StatusMessage = statusMessage ?? StatusMessage;
                        });
                    }
                    // Task 7: 失败位置/明细同样在终态块里落到 UI 线程。本轮无失败（成功/取消/
                    // 预检后异常）时写空值，配合启动时的清空保证界面不会留着上一轮的位置。
                    RunTerminalGuarded(() =>
                    {
                        LastFailure = finalFailure;
                        FailedStepIndex = finalFailedStepIndex;
                        FailedStepName = finalFailedStepName;
                        FailureDetailText = finalFailureDetail;
                        // 成功终态不再有"当前步骤"；失败/取消保留最后执行到的步骤名，
                        // 让操作者能定位停在哪一步。
                        if (status == FlashStatus.Success) CurrentStepName = string.Empty;
                    });
                    // Task 8: summary/teardown/report 都是后台构造的，只在这里发布（Volatile）；
                    // LastReport 是绑定属性，也只能在 UI 线程写。
                    RunTerminalGuarded(() =>
                    {
                        Volatile.Write(ref _lastSummary, summary);
                        Volatile.Write(ref _lastTeardown, teardown);
                        LastReport = report;
                        ApplyExecutionSummary(summary, teardown);
                    });
                }
                finally
                {
                    // MEDIUM-1: clear the in-flight task now that the run (and its finally) has
                    // completed — App.OnExit's await has observed the terminal state.
                    CurrentRunTask = null;
                    // 与 UI 终态在同一块里结算：两者对观察者同时生效。
                    if (fault is null) tcs.TrySetResult(null);
                    else tcs.TrySetException(fault);
                }
            }).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 把 UI 终态块投递到 UI 线程并<b>异步</b>等待其完成。
    /// <para>
    /// 有 UI SynchronizationContext 时用 <c>Post</c>（不阻塞 UI 线程）投递；终态块由
    /// once 守卫（<see cref="Interlocked.Exchange(ref int, int)"/>）保证只执行一次，并在其
    /// finally 里置位 <paramref name="settled"/>。本方法等待该信号，保证
    /// <c>await StartAsync()</c> 返回时 <see cref="IsFlashing"/> / <see cref="CurrentRunTask"/>
    /// 已复位；等待使用异步 <c>WaitAsync</c>，<b>绝不</b>从线程池同步 Send 到 UI 线程
    /// （UI 线程一旦阻塞就会死锁）。
    /// </para>
    /// <para>
    /// 超过 <see cref="_terminalUiTimeout"/>（或 Post 本身失败）时，用同一 once 守卫在后台
    /// 内联执行终态块并记 Warning —— 终态结算绝不能被 UI 调度拖住。
    /// </para>
    /// </summary>
    private async Task ApplyTerminalStateAsync(SynchronizationContext? uiContext, Action apply)
    {
        // 每轮独立的一次性守卫：避免「UI 回调迟到 + 超时内联」重复结算，也不会影响下一轮。
        var once = new int[1];
        var settled = new TaskCompletionSource<object?>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        void ApplyOnce()
        {
            if (Interlocked.Exchange(ref once[0], 1) == 1) return;
            try
            {
                apply();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Flash terminal UI update threw after settlement.");
            }
            finally
            {
                settled.TrySetResult(null);
            }
        }

        if (uiContext is null)
        {
            ApplyOnce();
            return;
        }

        try
        {
            uiContext.Post(static state => ((Action)state!).Invoke(), (Action)ApplyOnce);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Failed to post the flash terminal state to the UI thread; applying it inline.");
            ApplyOnce();
            return;
        }

        try
        {
            await settled.Task.WaitAsync(_terminalUiTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning(
                "Flash terminal state did not reach the UI thread within {Timeout}; applying it inline.",
                _terminalUiTimeout);
            ApplyOnce();
        }
    }

    /// <summary>
    /// 内联执行终态块并吞下状态通知异常（记录 Warning）。终态块自身的 finally 已保证
    /// <see cref="CurrentRunTask"/> 清空与 tcs 结算，这里只防止绑定异常穿出运行任务。
    /// </summary>
    private void RunTerminalGuarded(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Flash terminal UI update threw after settlement.");
        }
    }

    /// <summary>
    /// 拆除副栈并记录结果。Detach→Dispose 的严格顺序不变；任一步抛异常都不向 finally 传播，
    /// 只返回失败结果（同时尽力 Dispose，避免 native 句柄泄漏）。
    /// </summary>
    private FlashTeardownResult TeardownStack(Guid runId, ISecondaryFlashStack? stack)
    {
        if (stack is null) return new FlashTeardownResult(true, null);
        try
        {
            stack.DetachFromRouter();
            stack.Dispose();
            return new FlashTeardownResult(true, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Flash stack teardown failed for run {RunId}.", runId);
            // Detach 失败时仍尝试 Dispose（SecondaryFlashStack.Dispose 自身也会防御性 detach）。
            try { stack.Dispose(); }
            catch (Exception disposeEx)
            {
                _logger.LogWarning(disposeEx, "Flash stack Dispose failed after a teardown error for run {RunId}.",
                    runId);
            }
            return new FlashTeardownResult(false, ex.Message);
        }
    }

    private bool CanStart() => !IsFlashing;

    /// <summary>Cancel the in-flight flash run. No-op if idle. Idempotent — safe to call after completion.</summary>
    [RelayCommand(CanExecute = nameof(CanStop))]
    private Task StopAsync()
    {
        try
        {
            _runCts?.Cancel();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "StopAsync swallowed an exception cancelling the run.");
        }
        return Task.CompletedTask;
    }

    private bool CanStop() => IsFlashing;

    /// <summary>
    /// 配置区是否可编辑：仅空闲时为 true。运行中（含预检后、建栈前）为 false，UI 据此锁住
    /// CAN ID / 固件 / driver / 步骤等配置控件（绑定见 Task 5）。
    /// </summary>
    public bool IsConfigEditable => !IsFlashing;

    /// <summary>
    /// <see cref="IsFlashing"/> 变化即配置可编辑性变化：先通知派生属性 <see cref="IsConfigEditable"/>，
    /// 再刷新 Start/Stop 的 CanExecute（这两条命令不在 IsFlashing 的
    /// <see cref="NotifyCanExecuteChangedForAttribute"/> 列表里）。其余命令（Add/Remove/Select/
    /// Save/Load）的 CanExecute 刷新仍由该特性负责，此处不重复。
    /// </summary>
    partial void OnIsFlashingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsConfigEditable));
        NotifyCommandCanExecute();
    }

    // ---- firmware file + flash driver loading (Phase 2) ----

    /// <summary>
    /// Phase 2: Browse for and load a firmware file (.hex / .s19 / .bin). The file is parsed
    /// into segments and added to <see cref="FlashProfile.FirmwareFiles"/>. Download steps
    /// reference segments from this list.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanEditSteps))]
    private void AddFirmwareFile()
    {
        var path = _fileDialog.ShowOpenDialog(
            "固件文件 (*.hex;*.s19;*.bin)|*.hex;*.s19;*.bin|Intel HEX (*.hex)|*.hex|Motorola S19 (*.s19)|*.s19|裸二进制 (*.bin)|*.bin|所有文件|*.*");
        if (path is null) return;  // user cancelled
        try
        {
            var file = FirmwareFileParser.ParseFile(path);
            CurrentProfile.FirmwareFiles.Add(file);
            StatusMessage = $"已加载 {UdsDisplayText.FirmwareFormatText(file.Format)} 文件：{IOPath.GetFileName(path)}（{file.Segments.Count} 个段）";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to parse firmware file {Path}", path);
            Status = FlashStatus.Failed;
            StatusMessage = $"固件加载失败：{ex.Message}";
        }
    }

    /// <summary>
    /// Phase 2: Browse for and load a flash driver (DLL or binary). The driver is downloaded
    /// to ECU RAM before the main firmware and executed to perform erase/write operations.
    /// 替换语义: 重新加载会覆盖旧 driver (profile 只保留一个 driver 槽位)。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanEditSteps))]
    private void AddFlashDriver()
    {
        var path = _fileDialog.ShowOpenDialog(
            "刷写驱动 (*.hex;*.s19;*.bin)|*.hex;*.s19;*.bin|Intel HEX (*.hex)|*.hex|Motorola S19 (*.s19)|*.s19|裸二进制 (*.bin)|*.bin|所有文件|*.*");
        if (path is null) return;
        try
        {
            var driver = LoadFlashDriverSnapshot(path);
            ApplyFlashDriver(driver);
            StatusMessage = $"已加载刷写驱动：{IOPath.GetFileName(path)}（{driver.Data.Length} 字节，{driver.Segments.Count} 个段）";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load flash driver {Path}", path);
            Status = FlashStatus.Failed;
            StatusMessage = $"刷写驱动加载失败：{ex.Message}";
        }
    }

    /// <summary>
    /// Phase 2: Remove the loaded flash driver from the profile. No-op if none is loaded.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanEditSteps))]
    private void RemoveFlashDriver()
    {
        CurrentProfile.FlashDriver = null;
        OnPropertyChanged(nameof(CurrentProfile));
        OnPropertyChanged(nameof(FlashDriverSegments));
        OnPropertyChanged(nameof(FlashDriverSegmentCount));
        OnPropertyChanged(nameof(HasFlashDriver));
        RefreshFlashDriverInventory();
        ReloadFlashDriverCommand.NotifyCanExecuteChanged();
        ClearPreflightResult();
    }

    private void ApplyFlashDriver(FlashDriver driver)
    {
        CurrentProfile.FlashDriver = driver;
        OnPropertyChanged(nameof(CurrentProfile));
        OnPropertyChanged(nameof(FlashDriverSegments));
        OnPropertyChanged(nameof(FlashDriverSegmentCount));
        OnPropertyChanged(nameof(HasFlashDriver));
        RefreshFlashDriverInventory();
        ReloadFlashDriverCommand.NotifyCanExecuteChanged();
        ClearPreflightResult();
    }

    private static string BuildSourceReloadPreview(FirmwareFile previous, FirmwareFile reloaded)
    {
        var previousPayload = previous.Segments.Aggregate<Segment, ulong>(
            0,
            (sum, segment) => sum + (ulong)segment.Data.Length);
        var reloadedPayload = reloaded.Segments.Aggregate<Segment, ulong>(
            0,
            (sum, segment) => sum + (ulong)segment.Data.Length);
        var previousHash = previous.SourceFingerprint?.ShortHash ?? "未记录";
        var reloadedHash = reloaded.SourceFingerprint?.ShortHash ?? "未记录";

        return $"旧版本：{previous.Segments.Count} 段，载荷 {previousPayload:N0} 字节，" +
               $"地址 {FormatSegmentRanges(previous.Segments)}，SHA-256 {previousHash}{Environment.NewLine}" +
               $"新版本：{reloaded.Segments.Count} 段，载荷 {reloadedPayload:N0} 字节，" +
               $"地址 {FormatSegmentRanges(reloaded.Segments)}，SHA-256 {reloadedHash}";
    }

    private static string FormatSegmentRanges(IReadOnlyList<Segment> segments)
        => segments.Count == 0
            ? "无"
            : string.Join(
                "；",
                segments.Select(segment => segment.Data.Length == 0
                    ? $"0x{segment.StartAddress:X8}"
                    : $"0x{segment.StartAddress:X8}-0x{segment.EndAddress:X8}"));

    private static FirmwareFile PreserveRawBinaryAddress(FirmwareFile previous, FirmwareFile reloaded)
    {
        if (previous.Format != FirmwareFormat.RawBinary
            || reloaded.Format != FirmwareFormat.RawBinary
            || previous.Segments.Count != 1
            || reloaded.Segments.Count != 1)
            return reloaded;

        return reloaded with
        {
            Segments = new[]
            {
                PreserveRawBinarySegmentAddress(
                    previous.Segments[0], reloaded.Segments[0], "固件"),
            },
        };
    }

    private static FlashDriver LoadFlashDriverSnapshot(string path, FlashDriver? previous = null)
    {
        var bytes = File.ReadAllBytes(path);
        // Issue 3: 解析 flash driver 文件为 Segments (HEX/S19 多地址段, raw binary 单段).
        var parsedFile = ParseFlashDriverFile(path);
        var segments = parsedFile.Segments;
        if (previous is not null
            && parsedFile.Format == FirmwareFormat.RawBinary
            && previous.Segments.Count == 1
            && segments.Count == 1)
        {
            segments = new[]
            {
                PreserveRawBinarySegmentAddress(
                    previous.Segments[0], segments[0], "刷写驱动"),
            };
        }

        return new FlashDriver(path, bytes)
        {
            Segments = segments,
            SourceFingerprint = parsedFile.SourceFingerprint,
        };
    }

    private static Segment PreserveRawBinarySegmentAddress(
        Segment previous,
        Segment reloaded,
        string sourceKind)
    {
        var length = (ulong)reloaded.Data.Length;
        var maxStartAddress = length == 0
            ? 0UL
            : uint.MaxValue - length + 1UL;
        if (length == 0 || previous.StartAddress > maxStartAddress)
        {
            throw new InvalidOperationException(
                $"{sourceKind}重新加载后长度为 {reloaded.Data.Length:N0} 字节，" +
                $"原起始地址 0x{previous.StartAddress:X8} 超出可用范围，已保留旧快照。");
        }

        return reloaded with { StartAddress = previous.StartAddress };
    }

    // ---- step add/remove (Phase 1.1) ----

    /// <summary>
    /// Append a new step of the given <paramref name="kind"/> to the pipeline. The new row
    /// carries kind-appropriate defaults (see <see cref="FlashStep"/>(FlashStepKind)).
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanAddStep))]
    private void AddStep(FlashStepKind kind) => CurrentProfile.Steps.Add(new FlashStep(kind));

    /// <summary>
    /// Remove the currently selected step. No-op if nothing is selected.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRemoveStep))]
    private void RemoveStep()
    {
        if (SelectedStep is { } step)
            CurrentProfile.Steps.Remove(step);
    }

    /// <summary>
    /// Phase 2: Remove the currently selected firmware file from the profile. No-op if nothing is selected.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanEditSteps))]
    private void RemoveFirmwareFile()
    {
        if (SelectedFirmwareFile is { } file)
            CurrentProfile.FirmwareFiles.Remove(file);
    }

    /// <summary>Move the selected step up in the pipeline order.</summary>
    [RelayCommand(CanExecute = nameof(CanMoveUp))]
    private void MoveUp()
    {
        if (SelectedStep is null) return;
        var idx = CurrentProfile.Steps.IndexOf(SelectedStep);
        if (idx <= 0) return;
        CurrentProfile.Steps.Move(idx, idx - 1);
    }

    /// <summary>Move the selected step down in the pipeline order.</summary>
    [RelayCommand(CanExecute = nameof(CanMoveDown))]
    private void MoveDown()
    {
        if (SelectedStep is null) return;
        var idx = CurrentProfile.Steps.IndexOf(SelectedStep);
        if (idx < 0 || idx >= CurrentProfile.Steps.Count - 1) return;
        CurrentProfile.Steps.Move(idx, idx + 1);
    }

    private bool CanAddStep() => !IsFlashing;
    private bool CanRemoveStep() => !IsFlashing && SelectedStep is not null;
    private bool CanMoveUp() => !IsFlashing && SelectedStep is not null && CurrentProfile.Steps.IndexOf(SelectedStep) > 0;
    private bool CanMoveDown() => !IsFlashing && SelectedStep is not null && CurrentProfile.Steps.IndexOf(SelectedStep) < CurrentProfile.Steps.Count - 1;

    // ---- file browse (Phase 1.1) ----

    /// <summary>
    /// Browse for the OEM SecurityAccess DLL. Writes the grouped (UI binding source) and flat
    /// <see cref="FlashStep.DllPath"/> fields via <see cref="FlashStep.SetDllPath"/>.
    /// No-op if the selected step is not SecurityAccess
    /// (CanExecute guards this) or the user cancels the dialog.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSelectDll))]
    private void SelectDll()
    {
        var path = _fileDialog.ShowOpenDialog("DLL files (*.dll)|*.dll|All files|*.*");
        if (path is null) return;
        if (SelectedStep is { Kind: FlashStepKind.SecurityAccess } step)
        {
            // 分组字段是 UI 与预检/执行器的真实来源；helper 同时写扁平字段并刷新嵌套绑定。
            step.SetDllPath(path);
        }
    }

    /// <summary>
    /// Browse for the firmware binary. Writes to the selected DownloadTransfer step's
    /// <see cref="FlashStep.FirmwarePath"/>. No-op if the selected step is not
    /// DownloadTransfer (CanExecute guards this) or the user cancels the dialog.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSelectFirmware))]
    private void SelectFirmware()
    {
        var path = _fileDialog.ShowOpenDialog("Binary files (*.bin)|*.bin|All files|*.*");
        if (path is null) return;
        if (SelectedStep is { Kind: FlashStepKind.DownloadTransfer } step)
            step.FirmwarePath = path;
    }

    private bool CanSelectDll() => !IsFlashing && SelectedStep is { Kind: FlashStepKind.SecurityAccess };
    private bool CanSelectFirmware() => !IsFlashing && SelectedStep is { Kind: FlashStepKind.DownloadTransfer };

    // ---- profile save/load (Phase 1.1) ----

    /// <summary>
    /// 把当前 <see cref="FlashProfile"/> 存成 JSON 文件。
    /// <para>
    /// <b>注意：profile 里**没有**时序参数。</b>它只含步骤列表、编程 CAN ID、固件文件
    /// 与驱动设置；P2/P2* 由 ECU 在会话切换时协商，N_Bs/N_Cr 由通讯参数面板配置，
    /// 都不随 profile 走。（旧注释声称存了 "timing"，是错的。）
    /// </para>
    /// <para>
    /// <see cref="FlashProfile"/> 是整份状态快照——LoadProfile 整体还原。
    /// 路径不存在/权限不足等错误经 StatusMessage 呈现。
    /// </para>
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanEditSteps))]
    private async Task SaveProfileAsync()
    {
        try
        {
            var path = _fileDialog.ShowSaveDialog(
                "刷写配置 (*.flash.json)|*.flash.json|所有文件|*.*", ".flash.json", null);
            if (path is null) return;
            var json = CurrentProfile.ToJson();
            await File.WriteAllTextAsync(path, json).ConfigureAwait(false);
            StatusMessage = $"配置已保存到 {path}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save profile");
            Status = FlashStatus.Failed;
            StatusMessage = $"保存失败：{ex.Message}";
        }
    }

    /// <summary>
    /// Load a <see cref="FlashProfile"/> from a JSON file, replacing the current profile.
    /// Invalid JSON or read errors surface via StatusMessage (no throw into the
    /// [RelayCommand] unobserved-exception path).
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanEditSteps))]
    private async Task LoadProfileAsync()
    {
        try
        {
            var path = _fileDialog.ShowOpenDialog(
                "刷写配置 (*.flash.json)|*.flash.json|所有文件|*.*");
            if (path is null) return;
            var json = await File.ReadAllTextAsync(path).ConfigureAwait(false);
            // Clear SelectedStep BEFORE swapping the profile so OnSelectedStepChanged
            // runs against the OLD step (harmless) rather than letting the ListBox
            // auto-null it AFTER the swap (which would leave EraseSegmentIndex stale
            // and the Erase Segment ComboBox showing the wrong selection).
            SelectedStep = null;
            CurrentProfile = FlashProfile.FromJson(json, out var migrationWarnings);
            // 旧 profile 的读取型 DTC 步骤已被强制改为清除（SubFunction 被丢弃），
            // 逐条输出以便操作员核对——文件本身不重写。
            foreach (var warning in migrationWarnings)
                _logger.LogWarning("{Warning}", warning);
            // RefreshAllSegments runs via OnCurrentProfileChanged; EraseSegmentIndex is
            // now -1 (cleared by OnSelectedStepChanged above) and will re-sync when the
            // operator selects the Erase step again.
            // Phase 2 (spec §8): after profile load, apply ODX defaults to steps still at factory values.
            ApplyOdxDefaultsIfUnset();
            StatusMessage = $"配置已从 {path} 加载";
            if (migrationWarnings.Count > 0)
                StatusMessage += $"（{migrationWarnings.Count} 条迁移提示，见日志）";
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to load profile — invalid JSON");
            Status = FlashStatus.Failed;
            StatusMessage = $"加载失败：配置文件无效（{ex.Message}）";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load profile");
            Status = FlashStatus.Failed;
            StatusMessage = $"加载失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 导出最近一次运行的报告（Task 8）。按保存对话框返回的扩展名选择 JSON 或 Markdown；
    /// 报告本身只有白名单字段，不写密钥/seed。写文件失败走 StatusMessage，不穿出 RelayCommand。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanExportReport))]
    private async Task ExportReportAsync()
    {
        var report = LastReport;
        if (report is null) return;

        // spec 2.4：默认文件名含时间戳。共享接口不支持建议文件名，WPF 实现通过
        // ISaveDialogWithDefaultName 提供；其他实现回退到原三参调用。
        const string filter = "刷写报告 (*.json)|*.json|Markdown (*.md)|*.md";
        var suggestedName = $"flash-report-{DateTimeOffset.Now:yyyyMMdd-HHmmss}";
        var path = _fileDialog is ISaveDialogWithDefaultName namedDialog
            ? namedDialog.ShowSaveDialog(filter, ".json", null, suggestedName)
            : _fileDialog.ShowSaveDialog(filter, ".json", null);
        if (path is null) return;  // user cancelled

        try
        {
            var content = IOPath.GetExtension(path).Equals(".md", StringComparison.OrdinalIgnoreCase)
                ? FlashReportWriter.ToMarkdown(report)
                : FlashReportWriter.ToJson(report);
            // 不 ConfigureAwait(false)：延续要回到 UI 线程写 StatusMessage（绑定属性）。
            await File.WriteAllTextAsync(path, content);
            StatusMessage = $"报告已保存到 {path}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to export the flash report to {Path}", path);
            // 导出失败是文件系统问题，不是刷写结果：Status 保持终态，报告仍可重试导出。
            StatusMessage = $"报告已生成，导出失败：{ex.Message}（可重试导出）";
        }
    }

    /// <summary>仅当有空闲且存在最近一次报告时可导出。</summary>
    private bool CanExportReport() => LastReport is not null && !IsFlashing;

    /// <summary>
    /// Guard for profile persistence operations (Save/Load). True when idle — loading a profile
    /// mid-flash would race the in-flight run's step iteration. Logically equivalent to
    /// CanAddStep but semantically named for the persistence use case.
    /// </summary>
    private bool CanEditSteps() => !IsFlashing;

    private void NotifyCommandCanExecute()
    {
        OnPropertyChanged(nameof(StartCommand));
        OnPropertyChanged(nameof(StopCommand));
        StartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
    }

    private void OnProgress(FlashProgress p)
    {
        // 运行已结束（终态块已把 IsFlashing 复位）时，UI 队列里迟到的进度 Post 不得
        // 把终态 Status 覆盖回 Running。运行中 IsFlashing 一直为 true。
        if (!IsFlashing) return;
        Status = p.Status;
        CurrentStepIndex = p.CurrentStepIndex;
        TotalSteps = p.TotalSteps;
        CurrentStepName = UdsDisplayText.StepKindText(p.CurrentStepKind);
        StatusMessage = MapProgressMessage(p.Status, p.Message, StatusMessage);
        ApplyProgressToTimeline(p);
        if (p.CurrentStepTotalBytes is { } total && total > 0 && p.CurrentStepDoneBytes is { } done)
        {
            ProgressPercent = (int)(done * 100 / total);
        }
    }

    /// <summary>
    /// 进度消息 → 状态栏文案。按状态而不是 Core 的哨兵文案映射：Core 的
    /// "Done"/"Cancelled" 是跨程序集字符串契约，改字就会静默退回英文；状态枚举
    /// 是编译期契约。失败原因（异常消息）原样透出，保留技术诊断信息。
    /// </summary>
    internal static string MapProgressMessage(FlashStatus status, string? message, string? current)
        => status switch
        {
            FlashStatus.Cancelled => "已取消。",
            FlashStatus.Success   => "刷写完成。",
            _                     => message ?? current ?? string.Empty,
        };

    /// <summary>
    /// 失败明细文案：只拼 <see cref="FlashFailureInfo"/> 的结构化字段（服务/地址/块/NRC），
    /// 空字段省略。块序号失配这类失败没有 NRC，退回把原始响应按字节列出——绝不解析
    /// <see cref="FlashFailureInfo.ExceptionMessage"/>（消息文本不是契约）。
    /// </summary>
    internal static string FormatFailureDetail(FlashFailureInfo? failure)
    {
        if (failure is null) return string.Empty;

        var parts = new List<string>(5);
        if (failure.Service is { } service) parts.Add($"服务 0x{service:X2}");
        if (failure.Address is { } address) parts.Add($"地址 0x{address:X8}");
        if (failure.BlockIndex is { } block) parts.Add($"块 {block}");
        if (failure.Nrc is { } nrc)
            parts.Add($"NRC 0x{nrc:X2}");
        else if (failure.RawResponse is { Length: > 0 } raw)
            parts.Add("响应 " + string.Join(" ", raw.Select(b => $"0x{b:X2}")));

        return string.Join("，", parts);
    }

    private FlashStepSnapshot ToSnapshot(FlashStep step) => new()
    {
        Kind = step.Kind,
        IsEnabled = step.IsEnabled,
        AddressingMode = step.AddressingMode,

        // Phase 2: Grouped params — only the matching Kind's group is populated.
        PreCheck = step.PreCheck is { } pc ? new PreCheckSnapshot(pc.RoutineId) : null,
        SecurityAccess = step.SecurityAccess is { } sa ? new SecurityAccessSnapshot(sa.Level, sa.Mode, sa.ManualKeyHex, sa.DllPath, sa.SeedLength) : null,
        // Issue 1: Erase 步骤如果引用了 Segment, 自动用 Segment 的地址+大小覆盖手工填写的 StartAddress/Size.
        RoutineControl = step.RoutineControl is { } rc
            ? new RoutineControlSnapshot(rc.RoutineId,
                step.Kind == FlashStepKind.Erase && SegmentAtIndex(rc.SegmentIndex) is { } seg ? seg.StartAddress : rc.StartAddress,
                step.Kind == FlashStepKind.Erase && SegmentAtIndex(rc.SegmentIndex) is { } seg2 ? seg2.Length : rc.Size,
                rc.SegmentIndex)
            : null,
        Download = step.Download is { } dl ? new DownloadSnapshot(dl.SegmentIndex) : null,
        // Phase 2: Verify 的 ExpectedChecksum / StartAddress / EndAddress 从 Segment 自动算, 避免 operator 手工填错.
        // H-2 fix: pass the step's OWN VerifyParams so each Verify step uses its own
        // CrcParameters, not the currently-selected step's (which could be a different step).
        Verify = step.Verify is { } v ? new VerifySnapshot(
            (byte)v.Algorithm,
            ExpectedChecksumFromSegment(v.SegmentIndex, v),
            StartAddressFromSegment(v.SegmentIndex),
            EndAddressFromSegment(v.SegmentIndex),
            v.SegmentIndex) : null,
        EcuReset = step.EcuReset is { } er ? new EcuResetSnapshot(er.ResetType) : null,
        CommunicationControl = step.CommunicationControl is { } cc ? new CommunicationControlSnapshot(cc.SubFunction) : null,
        DtcControl = step.DtcControl is { } dc ? new DtcControlSnapshot(dc.DtcGroup) : null,
        DependencyCheck = step.DependencyCheck is { } dc2 ? new DependencyCheckSnapshot(dc2.RoutineId) : null,
        FlashDriverDownload = step.FlashDriverDownload is { } ? new FlashDriverDownloadSnapshot() : null,

        // Backward-compat flat fields (kept for existing tests + executor).
        SecurityLevel = step.SecurityLevel,
        SecurityMode = step.SecurityMode,
        ManualKeyHex = step.ManualKeyHex,
        DllPath = step.DllPath,
        SeedLength = step.SeedLength,
        RoutineId = step.RoutineId,
        MemoryAddress = step.MemoryAddress,
        ResetType = step.ResetType,
        AutoResetOnFailure = step.AutoResetOnFailure,
    };

    /// <summary>
    /// Issue 3: 根据 SelectedCrcPresetIndex 解析出实际使用的 CrcParameters.
    /// index 0..3 对应 4 个预设; index -1 (Custom) 时使用 Verify.CrcParameters 中的自定义值.
    /// </summary>
    private PeakCan.Host.Core.Uds.FlashPipeline.CrcParameters ResolveCrcParameters(VerifyParams verify)
    {
        var presets = PeakCan.Host.Core.Uds.FlashPipeline.CrcParameters.Presets;
        return verify.SelectedCrcPresetIndex >= 0 && verify.SelectedCrcPresetIndex < presets.Count
            ? presets[verify.SelectedCrcPresetIndex]
            : verify.CrcParameters;  // Custom: use the manually-edited parameters.
    }

    /// <summary>
    /// Phase 2: 从 Segment 数据用选定的 CRC 算法重新算 ExpectedChecksum.
    /// Issue 3 fix: 不能直接读 seg.Crc32 (那是 parse 时用标准 CRC-32 算的), 必须用
    /// operator 在 Verify 步骤选择的 CrcParameters 重新算.
    /// </summary>
    // H-2 fix: takes the step's own VerifyParams instead of reading SelectedStep?.Verify.
    // Each Verify step must compute its ExpectedChecksum with its own CrcParameters.
    private uint ExpectedChecksumFromSegment(int index, VerifyParams verify)
    {
        var seg = SegmentAtIndex(index);
        if (seg is null) return 0;
        var parms = ResolveCrcParameters(verify);
        return Crc32.Compute(seg.Data, parms);
    }

    /// <summary>Phase 2: 从 Segment 自动算 StartAddress。无对应 segment 时回退 0。</summary>
    private uint StartAddressFromSegment(int index)
    {
        var seg = SegmentAtIndex(index);
        return seg?.StartAddress ?? 0;
    }

    /// <summary>Phase 2: 从 Segment 自动算 EndAddress。无对应 segment 时回退 0。</summary>
    private uint EndAddressFromSegment(int index)
    {
        var seg = SegmentAtIndex(index);
        return seg?.EndAddress ?? 0;
    }

    /// <summary>
    /// Issue 2: 缓存的扁平化 Segment 列表 (所有 firmware files 的 segments).
    /// ComboBox 绑定需要稳定的列表引用以正确追踪 SelectionIndex.
    /// FirmwareFiles 变更时由 SubscribeFirmwareFiles 触发刷新.
    /// </summary>
    private List<SegmentDisplayItem> _allSegments = [];

    public IReadOnlyList<SegmentDisplayItem> AllSegments => _allSegments;

    /// <summary>
    /// Issue 3: Flash Driver 解析出的 Segment 列表 (null-safe).
    /// </summary>
    public IReadOnlyList<Segment> FlashDriverSegments =>
        CurrentProfile.FlashDriver?.Segments ?? [];

    /// <summary>Issue 3: Flash Driver Segment 数量 (null-safe, 用于 Visibility 绑定).</summary>
    public int FlashDriverSegmentCount => FlashDriverSegments.Count;

    /// <summary>
    /// Phase 2: 把 profile 所有 firmware files 的 segments 摊平, 按 index 取。
    /// index 越界时返回 null, 由调用方回退 0。
    /// Issue 2: 零分配遍历 — 只在需要完整列表 (ComboBox 绑定) 时才分配。
    /// </summary>
    private Segment? SegmentAtIndex(int index)
    {
        if (index < 0) return null;
        int offset = index;
        foreach (var file in CurrentProfile.FirmwareFiles)
        {
            var segs = file.Segments;
            if (offset < segs.Count) return segs[offset];
            offset -= segs.Count;
        }
        return null;
    }

    /// <summary>
    /// Issue 3: 解析 flash driver 文件为 Segment 列表.
    /// HEX/S19 用 FirmwareFileParser 解析 (多地址段); raw binary 回退为单 Segment (地址 0).
    /// </summary>
    private static FirmwareFile ParseFlashDriverFile(string path)
    {
        // M-4 fix: do not swallow parse errors. The caller (AddFlashDriver) has its own
        // try/catch that surfaces the error via StatusMessage - swallowing here would
        // silently produce an empty segment, hiding a malformed driver file from the operator.
        return FirmwareFileParser.ParseFile(path);
    }

    /// <summary>
    /// Window-level halt (v3.49.x PATCH plan T1): called by <c>AppShell.DomainStopForClose</c>
    /// when the last UDS view closes (4b 之前挂在 <c>UdsWindow.Unloaded</c>).
    /// Stops any in-flight run by cancelling its
    /// <see cref="CancellationTokenSource"/>; the in-flight <see cref="StartAsync"/>
    /// catch arm then routes to <see cref="FlashStatus.Cancelled"/> and its <c>finally</c>
    /// tears the secondary stack down in the strict Detach→Client→IsoTp→DllKey order.
    /// <para>
    /// Idempotent and <b>non-terminating</b>: unlike a traditional <see cref="IDisposable"/>,
    /// this does NOT put the VM in a one-shot "disposed" state. <see cref="FlashPanelViewModel"/>
    /// is a DI singleton (<c>AppHostBuilder.cs:284</c>) shared across window open/close
    /// cycles, so a close must leave it reusable for the next opened window. The removed
    /// <c>_disposed</c> gate permanently froze the panel after the first close; this method
    /// restores the per-window, per-run scoping the single instance actually needs.
    /// </para><para>
    /// Process shutdown still gets a real teardown via <see cref="Dispose"/> (DI cascade
    /// from <c>App.OnExit</c>'s <c>_host.Dispose()</c> at <c>App.xaml.cs:190</c>), which
    /// routes here — native OEM DLL handles (DllKeyDerivationAlgorithm's NativeLibrary.Load
    /// output) are released by the stack's own <c>finally</c>, not by this method.
    /// </para>
    /// </summary>
    /// <summary>
    /// 测试专用钩子：<see cref="StopForWindowClose"/> 完成后触发；生产代码永不读取。
    /// 面板是 sealed，接线测试无法用 NSubstitute 替身，只能靠钩子证明入口真的调到了。
    /// </summary>
    internal Action? OnStopForWindowCloseForTest { get; set; }

    public void StopForWindowClose()
    {
        // M2: unsubscribe from ConfigUpdated to prevent event-handler leaks
        // (especially in tests that construct multiple VM instances).
        if (_flashConfig is not null)
            _flashConfig.ConfigUpdated -= ApplyOdxDefaultsIfUnset;
        try { _runCts?.Cancel(); } catch { }
        _runCts?.Dispose();
        _runCts = null;
        // The linked CTS is tied to _runCts.Token — once the run CT is gone the link is
        // inert, but we still release it for determinism. Harmless if ApplicationStopping
        // already fired (the linked CT self-disposes only via us, not via token cancellation).
        _linkedLifetimeCts?.Dispose();
        _linkedLifetimeCts = null;

        OnStopForWindowCloseForTest?.Invoke();
    }

    public void Dispose() => StopForWindowClose();

    /// <summary>
    /// Inert <see cref="IHostApplicationLifetime"/> for callers that don't supply one (back-compat
    /// tests, non-DI construction). All three tokens are pre-cancelled... no, pre-CANCELLED tokens
    /// would fire the linked path. Instead we use NEVER-cancelled tokens so the linked CTS in
    /// <see cref="StartAsync"/> never sees ApplicationStopping fire and the run behaves exactly
    /// like the pre-MEDIUM-1 design (only StopForWindowClose can cancel it). Singleton — stateless.
    /// </summary>
    private sealed class NullLifetime : IHostApplicationLifetime
    {
        public static NullLifetime Instance { get; } = new();
        private NullLifetime() { }
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    /// <summary>
    /// Inert <see cref="IFileDialogService"/> for callers that don't supply one (back-compat
    /// tests, non-DI construction). Returns null (user cancelled) so browse commands silently
    /// no-op instead of popping a real WPF dialog that would hang CI. Singleton — stateless.
    /// </summary>
    private sealed class NullFileDialogService : IFileDialogService
    {
        public static NullFileDialogService Instance { get; } = new();
        private NullFileDialogService() { }
        public string? ShowOpenDialog(string filter) => null;
        public string? ShowSaveDialog(string filter, string? defaultExt, string? initialDirectory) => null;
    }
}
