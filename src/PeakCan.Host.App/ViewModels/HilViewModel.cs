using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.ComponentModel;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.HIL.Core.Dbc;
using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core.HIL.Analysis;
using PeakCan.HIL.Core.HIL.Contracts;
using PeakCan.HIL.Core.HIL.Serialization;
using PeakCan.Host.Infrastructure.HIL.Reporting;
using PeakCan.Host.Core;
using PeakCan.Host.Core.HIL.Contracts;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.HilPreflight;
using PeakCan.Host.App.Services.HilPanel;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Regression;
using PeakCan.Host.Core.HIL.Planning;
using PeakCan.Host.Core.Resources;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class HilViewModel : ObservableObject, IDisposable
{
    private readonly IHilRunnerService _runner;
    private readonly ILogger<HilViewModel> _logger;
    private readonly IFileDialogService _fileDialog;
    private readonly IHilAnalysisService _analysisService;
    private readonly IHilReportService _reportService;
    /// <summary>
    /// 跨 host 的诊断总线租约（spec 3.7）。HIL 每次运行自建 UdsClient，Core 事务锁跨不过去，
    /// 故与刷写共用的互斥由这只 App 层门禁提供。生产 DI 注入与 FlashPanelViewModel 相同的单例。
    /// </summary>
    private readonly DiagnosticOperationGate _operationGate;
    private readonly IProjectResources? _resources;
    private string? _lastSuiteResourceId;

    private CancellationTokenSource? _runCts;
    private readonly ITrialRunService? _trialRunService;
    private readonly SuitePreflightService? _preflightService;
    private readonly HilRunHistoryStore? _runHistoryStore;
    private CancellationTokenSource? _preflightCts;
    private bool _preflightHasCritical;
    private bool _preflightPending;
    private long _preflightGeneration;
    private HilFrozenRun? _frozenRun;
    private IReadOnlyList<string>? _rerunSelectedCaseNames;
    private (DateTime LastWriteTimeUtc, long Length)? _suiteFingerprint;
    private System.Threading.Timer? _suiteChangeTimer;
    private System.Threading.Timer? _runTimer;
    private System.Threading.Timer? _caseFilterTimer;
    private bool _declaredChannelsValid = true;
    private Stopwatch? _runStopwatch;
    private bool _disposed;

    [ObservableProperty] private string _dbcPath = "";
    [ObservableProperty] private string _suitePath = "";
    [ObservableProperty] private string _tracePath = "";
    [ObservableProperty] private string _hardwareChannel = "";

    /// <summary>多通道套件需逐路核对物理端口。</summary>
    [ObservableProperty] private bool _isMultiChannelSuite;
    [ObservableProperty] private string _ecuScriptPath = "";
    [ObservableProperty] private string _matrixPath = "";
    [ObservableProperty] private bool _captureCaseLogs = true; // 2026-08-15: 每 case 记录全量报文 (.asc)
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanConfigureRun))] private bool _isRunning;
    [ObservableProperty] private int _roundCount = 1;
    [ObservableProperty] private string _roundProgress = "";
    [ObservableProperty] private bool _isStabilitySelected;
    private int _progressGeneration;
    public bool CanConfigureRun => !IsRunning;
    public static IReadOnlyList<int> RoundChoices { get; } = Enumerable.Range(1, HilRegressionBatch.MaxRuns).ToArray();
    public IReadOnlyList<ModeOption> ModeOptions { get; } =
    [
        new(HilMode.TraceReplay, "离线回放"),
        new(HilMode.Hardware, "硬件在环"),
        new(HilMode.VirtualEcu, "虚拟 ECU"),
        new(HilMode.Matrix, "多 ECU 矩阵"),
    ];
    public HilStabilityViewModel Stability { get; }
    [ObservableProperty] private string _runElapsedText = "00:00.0";
    [ObservableProperty] private string _currentCaseName = "";
    [ObservableProperty] private int _completedCases;
    [ObservableProperty] private int _totalCases;
    [ObservableProperty] private bool _suiteChangedExternally;
    [ObservableProperty] private string _caseFilter = "";
    [ObservableProperty] private string _caseLogDirectory = "";
    // SecOC（2026-09-16 plan）：HIL run 的 PDU 配置文件（CLI --secoc-config 等价）。
    // 空 = 不用 SecOC（零回归）；suite 内嵌 security 块优先级更高（HeadlessHostBuilder 已处理）。
    [ObservableProperty] private string? _secOcConfigPath;
    [ObservableProperty] private int _declaredChannelCount;
    [ObservableProperty] private double _progressPercent = 0;
    [ObservableProperty] private string _statusMessage = "Ready";
    [ObservableProperty] private HilMode _selectedMode = HilMode.TraceReplay;

    // LLM failure analysis (Sprint 16).
    [ObservableProperty] private string _analysisResult = "";
    [ObservableProperty] private bool _isAnalyzing = false;
    [ObservableProperty] private bool _isTrialing = false;
    [ObservableProperty] private bool _enableAnalyze = false;
    [ObservableProperty] private HilWorkflowState _workflowState = HilWorkflowState.Idle;
    [ObservableProperty] private HilRunResultView? _activeResultView;
    [ObservableProperty] private TestCaseResultViewModel? _selectedResult;
    [ObservableProperty] private TestCaseNode? _selectedResultCase;
    [ObservableProperty] private int _mainTabIndex;
    private TestSuiteResult? _lastResult;

    // Web 报告 UI（Phase 7 Unit C）：最新报告文件路径 + 报告错误状态。
    [ObservableProperty] private string _latestReportPath = "";
    // M2 gap: environment node stats (spec §4.6 + §5.5)
    public ObservableCollection<HilEnvironmentStatViewModel> EnvironmentStats { get; } = new();
    [ObservableProperty] private bool _hasEnvironmentStats;
    [ObservableProperty] private bool _showReportError = false;
    [ObservableProperty] private string _reportError = "";

    // ECU editor integration: see OpenEcuEditorRequested / EcuScriptPathSetExternally events below.

    /// <summary>Flat result list for the summary DataGrid.</summary>
    public ObservableCollection<TestCaseResultViewModel> Results { get; } = new();

    /// <summary>用例选择列表: Browse Suite 后填充, Run 时只运行选中的用例.</summary>
    public ObservableCollection<TestCaseSelection> AvailableCases { get; } = new();

    /// <summary>Hierarchical result tree for the TreeView detail panel.</summary>
    public ObservableCollection<HilResultNode> ResultsTree { get; } = new();
    public ObservableCollection<HilResultNode> VisibleResultTree { get; } = new();
    public ObservableCollection<HilArtifactIssue> ArtifactIssues { get; } = new();
    public ObservableCollection<TrialDiagnostic> TrialDiagnostics { get; } = new();
    public ObservableCollection<PreflightIssue> PreflightIssues { get; } = new();
    public ObservableCollection<HilRunHistoryDto> RunHistory { get; } = new();
    public string LastSuiteName => _lastResult?.SuiteName ?? "";
    public string SelectedCaseCountText => $"已选 {AvailableCases.Count(c => c.IsSelected)} / 共 {AvailableCases.Count}";
    public bool CanEditRunConfiguration => !IsRunning && !IsTrialing && !IsAnalyzing;
    public bool CanEditCaseSelection => !IsRunning;
    public bool IsVirtualOrMatrixMode => SelectedMode is HilMode.VirtualEcu or HilMode.Matrix;
    public bool HasNoConnectedChannels => AvailableChannels.Count == 0;
    public string LogDirectoryDisplay
    {
        get
        {
            if (!CaptureCaseLogs) return "未开启记录";
            try { return HilCaseLogDirectory.Resolve(CaseLogDirectory); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return $"路径无效：{ex.Message}";
            }
        }
    }
    public string RunButtonText
    {
        get
        {
            var selected = _rerunSelectedCaseNames?.Count ?? AvailableCases.Count(c => c.IsSelected);
            return selected > 0 ? $"运行 {selected} 个用例" : "运行";
        }
    }
    public string ResultContextLabel => ActiveResultView is null
        ? ""
        : IsRunning
            ? "上一运行结果（当前正在运行）"
            : "本次运行结果";
    public string DbcSummary
    {
        get
        {
            if (_preflightPending) return "正在检查用例与 DBC 需求…";
            var required = PreflightIssues.Count(i => i.Code == "DBC_REQUIRED");
            if (required > 0) return $"缺少 {required} 项 DBC 需求";
            var dbcIssues = PreflightIssues.Count(i => i.Code.StartsWith("DBC_", StringComparison.Ordinal));
            if (dbcIssues > 0) return $"DBC 配置有 {dbcIssues} 项问题";
            // 套件通道声明的 DBC 也算已配置；单通道套件或无行的套件回退看套件声明。
            var hasConfiguredDbc = !string.IsNullOrWhiteSpace(DbcPath)
                || ChannelBindings.Any(row => row.IsOverrideActive)
                || _declarations.Any(d => !string.IsNullOrWhiteSpace(d.DbcPath));
            if (!hasConfiguredDbc)
                return "这些用例不需要 DBC";
            return "DBC 已按通道配置";
        }
    }
    public string RunDisabledReason => CanRun() ? "" : GetRunDisabledReason();
    public string? SelectedCaseLogPath
    {
        get
        {
            if (ActiveResultView is not { Frozen.CaseLogDirectory: { } dir } view ||
                SelectedResultCase is null || view.Logs is null) return null;
            var selectedNode = SelectedResultCase;
            var index = -1;
            for (var i = 0; i < ResultsTree.Count; i++)
            {
                if (!ReferenceEquals(ResultsTree[i], selectedNode)) continue;
                index = i;
                break;
            }
            if (index < 0 || !view.Logs.TryGetValue(index, out var log)) return null;
            return Path.Combine(dir, log.FileName);
        }
    }
    public ICollectionView FilteredCases { get; }

    /// <summary>PCAN 硬件通道下拉选项（G3）：动态刷新自已连接通道。Handle = "USB{n}" 值, Display = 显示文本。</summary>
    public ObservableCollection<HardwareChannelOption> AvailableChannels { get; } = new();

    // --- Mode-specific field visibility ---

    [ObservableProperty] private bool _isTraceMode = true;
    [ObservableProperty] private bool _isHardwareMode;
    [ObservableProperty] private bool _isVirtualEcuMode;
    [ObservableProperty] private bool _isMatrixMode;

    partial void OnSelectedModeChanged(HilMode value)
    {
        IsTraceMode = value == HilMode.TraceReplay;
        IsHardwareMode = value == HilMode.Hardware;
        IsVirtualEcuMode = value == HilMode.VirtualEcu;
        IsMatrixMode = value == HilMode.Matrix;
        OnPropertyChanged(nameof(IsVirtualOrMatrixMode));
        RefreshChannelBindingsForModeChange();
        OnPropertyChanged(nameof(RunDisabledReason));
        QueuePreflight();
    }



    partial void OnIsRunningChanged(bool value)
    {
        WorkflowState = value
            ? HilWorkflowState.Running
            : _preflightPending
                ? HilWorkflowState.PreflightRunning
                : _preflightHasCritical
                    ? HilWorkflowState.Blocked
                    : _lastResult is null
                        ? HilWorkflowState.Idle
                        : _lastResult.AllPassed ? HilWorkflowState.Completed : HilWorkflowState.Failed;
        RefreshReviewCommands();
        StopCommand.NotifyCanExecuteChanged();
        RunCommand.NotifyCanExecuteChanged();
        TrialRunEnvironmentCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanEditChannelBindings));
        OnPropertyChanged(nameof(CanEditRunConfiguration));
        OnPropertyChanged(nameof(CanEditCaseSelection));
        OnPropertyChanged(nameof(RunDisabledReason));
        OnPropertyChanged(nameof(RunButtonText));
        OnPropertyChanged(nameof(ResultContextLabel));
    }

    partial void OnIsTrialingChanged(bool value)
    {
        RefreshReviewCommands();
        TrialRunEnvironmentCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanEditChannelBindings));
        OnPropertyChanged(nameof(CanEditRunConfiguration));
        OnPropertyChanged(nameof(RunDisabledReason));
    }

    partial void OnIsAnalyzingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanEditRunConfiguration));
        OnPropertyChanged(nameof(RunDisabledReason));
        RunCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedResultCaseChanged(TestCaseNode? value) => RefreshVisibleResultTree();

    partial void OnSelectedResultChanged(TestCaseResultViewModel? value)
    {
        var index = value is null ? -1 : Results.IndexOf(value);
        SelectedResultCase = index >= 0 && index < ResultsTree.Count
            ? ResultsTree[index] as TestCaseNode
            : null;
    }

    partial void OnActiveResultViewChanged(HilRunResultView? value)
    {
        OnPropertyChanged(nameof(SelectedCaseLogPath));
        OnPropertyChanged(nameof(ResultContextLabel));
        OpenRunCaseLogsCommand.NotifyCanExecuteChanged();
        OpenSelectedCaseLogCommand.NotifyCanExecuteChanged();
    }

    partial void OnHardwareChannelChanged(string value)
    {
        RunCommand.NotifyCanExecuteChanged();
        TrialRunEnvironmentCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(RunDisabledReason));
    }


    partial void OnDbcPathChanged(string value)
    {
        OnPropertyChanged(nameof(DbcSummary));
        if (IsMultiChannelSuite)
        {
            _confirmed = null;
            ValidateMapping();
        }
        QueuePreflight();
    }
    partial void OnSuitePathChanged(string value)
    {
        QueuePreflight();
        StartSuiteWatcher(value);
        RefreshAvailableChannels();
    }
    partial void OnTracePathChanged(string value) => QueuePreflight();
    partial void OnEcuScriptPathChanged(string value) => QueuePreflight();
    partial void OnMatrixPathChanged(string value) => QueuePreflight();
    partial void OnCaptureCaseLogsChanged(bool value)
    {
        OnPropertyChanged(nameof(LogDirectoryDisplay));
        QueuePreflight();
    }
    partial void OnCaseLogDirectoryChanged(string value)
    {
        OnPropertyChanged(nameof(LogDirectoryDisplay));
        QueuePreflight();
    }
    partial void OnCaseFilterChanged(string value)
    {
        QueueCaseFilterRefresh();
        // 表格与空态面板各自读值：表格走防抖后的 FilteredCases.Refresh，
        // 面板判据直接看 CaseFilter，所以这里必须立刻补发通知。
        NotifyCaseEmptyState();
    }


    private void StartSuiteWatcher(string path)
    {
        _suiteChangeTimer?.Dispose();
        _suiteChangeTimer = null;
        SuiteChangedExternally = false;
        _suiteFingerprint = GetSuiteFingerprint(path);
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        _suiteChangeTimer = new System.Threading.Timer(_ => CheckSuiteChange(), null, 2000, 2000);
    }

    internal void CheckSuiteChange()
    {
        if (string.IsNullOrEmpty(SuitePath) || IsRunning) return;
        var current = GetSuiteFingerprint(SuitePath);
        if (current is null || _suiteFingerprint is null) return;
        SuiteChangedExternally = current.Value.LastWriteTimeUtc != _suiteFingerprint.Value.LastWriteTimeUtc
            || current.Value.Length != _suiteFingerprint.Value.Length;
    }

    private static (DateTime LastWriteTimeUtc, long Length)? GetSuiteFingerprint(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new(info.LastWriteTimeUtc, info.Length) : null;
        }
        catch
        {
            return null;
        }
    }

    [RelayCommand]
    private void ReloadSuite()
    {
        LoadCaseList(SuitePath);
        SuiteChangedExternally = false;
        _suiteFingerprint = GetSuiteFingerprint(SuitePath);
        RefreshAvailableChannels();
        QueuePreflight();
    }

    private void StartRunTimer()
    {
        _runStopwatch = Stopwatch.StartNew();
        _runTimer?.Dispose();
        _runTimer = new System.Threading.Timer(_ =>
        {
            if (_runStopwatch is null) return;
            RunElapsedText = $"{_runStopwatch.Elapsed.Minutes:00}:{_runStopwatch.Elapsed.Seconds:00}.{_runStopwatch.Elapsed.Milliseconds / 100:0}";
        }, null, 1000, 1000);
    }

    private void StopRunTimer()
    {
        _runTimer?.Dispose();
        _runTimer = null;
        _runStopwatch?.Stop();
    }

    private void QueuePreflight()
    {
        var generation = Interlocked.Increment(ref _preflightGeneration);
        _preflightPending = _preflightService is not null;
        _preflightHasCritical = false;
        WorkflowState = _preflightPending ? HilWorkflowState.PreflightRunning : HilWorkflowState.Idle;
        PreflightWarning = "";
        PreflightIssues.Clear();
        OnPropertyChanged(nameof(DbcSummary));
        OnPropertyChanged(nameof(RunDisabledReason));
        RunCommand.NotifyCanExecuteChanged();
        TrialRunEnvironmentCommand.NotifyCanExecuteChanged();
        _ = DebouncedPreflightAsync(generation);
    }

    private async Task DebouncedPreflightAsync(long generation)
    {
        _preflightCts?.Cancel();
        _preflightCts?.Dispose();
        _preflightCts = new CancellationTokenSource();
        var token = _preflightCts.Token;
        try
        {
            await Task.Delay(500, token);
            await RunPreflightAsync(generation, token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "HIL preflight failed");
            if (generation == Volatile.Read(ref _preflightGeneration))
            {
                PreflightWarning = "预检执行失败";
                _preflightPending = false;
                _preflightHasCritical = true;
                WorkflowState = HilWorkflowState.Failed;
                OnPropertyChanged(nameof(RunDisabledReason));
                RunCommand.NotifyCanExecuteChanged();
            }
        }
    }

    private async Task RunPreflightAsync(long generation, CancellationToken ct)
    {
        if (_preflightService is null)
        {
            _preflightPending = false;
            return;
        }
        var result = await _preflightService.RunAsync(new HilPreflightRequest(
            SuitePath,
            string.IsNullOrEmpty(DbcPath) ? null : DbcPath,
            string.IsNullOrEmpty(TracePath) ? null : TracePath,
            string.IsNullOrEmpty(EcuScriptPath) ? null : EcuScriptPath,
            string.IsNullOrEmpty(MatrixPath) ? null : MatrixPath,
            CaptureCaseLogs
                ? HilCaseLogDirectory.Resolve(CaseLogDirectory)
                : null,
            SelectedMode,
            SelectedCaseNames: AvailableCases.Count > 0
                ? AvailableCases.Where(c => c.IsSelected).Select(c => c.Name).ToArray()
                : null,
            ChannelOverrides: BuildChannelOverrides(),
            CaptureCaseLogs: CaptureCaseLogs), ct);
        if (generation != Volatile.Read(ref _preflightGeneration)) return;
        PreflightIssues.Clear();
        foreach (var issue in result.Issues) PreflightIssues.Add(issue);
        _preflightPending = false;
        _preflightHasCritical = result.HasCritical;
        WorkflowState = result.HasCritical ? HilWorkflowState.Blocked : HilWorkflowState.Ready;
        PreflightWarning = "";
        OnPropertyChanged(nameof(DbcSummary));
        OnPropertyChanged(nameof(RunDisabledReason));
        RunCommand.NotifyCanExecuteChanged();
        TrialRunEnvironmentCommand.NotifyCanExecuteChanged();
    }

    public HilViewModel(
        IHilRunnerService runner,
        ILogger<HilViewModel> logger,
        IFileDialogService fileDialog,
        IHilAnalysisService analysisService,
        IHilReportService reportService,
        // Spec v3 §3.4: 已连接通道提供者（P1-2 2026-09-06：原 setter 注入已删；
        // 生产 DI 工厂从 IConnectedChannelsSource 快照源取值——AppShell publish、
        // DI 无环，本类恢复 singleton）。默认 null = 无已连通道 → 单通道路径（零回归）。
        Func<IReadOnlyList<ConnectedChannel>>? connectedChannels = null,
        IConnectedChannelsSource? connectedChannelsSource = null,
        ITrialRunService? trialRunService = null,
        SuitePreflightService? preflightService = null,
        HilRunHistoryStore? runHistoryStore = null,
        DiagnosticOperationGate? operationGate = null,
        IProjectResources? resources = null)
    {
        _runner = runner;
        FilteredCases = CollectionViewSource.GetDefaultView(AvailableCases);
        FilteredCases.Filter = FilterCase;
        _logger = logger;
        _fileDialog = fileDialog;
        Stability = new(fileDialog, () =>
        {
            RunCommand.NotifyCanExecuteChanged();
            RerunFailedCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(RunDisabledReason));
        }, runHistoryStore, ReviewRoundAsync)
        {
            GetReplayLimits = () => TraceNavigator?.Limits ?? PeakCan.Host.Core.Replay.ReplayOptions.Default
        };
        _analysisService = analysisService;
        _reportService = reportService;
        _operationGate = operationGate ?? new DiagnosticOperationGate();
        _resources = resources;
        _connectedChannels = connectedChannels ??
            (connectedChannelsSource is null ? null : () => connectedChannelsSource.Current);
        _trialRunService = trialRunService;
        _preflightService = preflightService;
        _runHistoryStore = runHistoryStore;
        LoadHistory();
        if (connectedChannelsSource is not null)
        {
            _connectedSource = connectedChannelsSource;
            connectedChannelsSource.Changed += OnConnectedChannelsChanged;
            RefreshAvailableChannels();
        }
    }

    // CA1001: the VM owns disposable timer / CancellationTokenSource fields; as a DI
    // singleton the host disposes it at app shutdown. Idempotent (safe if no run is active).
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseCi();
        OpenEvidenceCommand.Cancel();
        CloseTrends();
        CloseRegression();
        CloseTiming();
        Review = null;
        if (_connectedSource is not null) _connectedSource.Changed -= OnConnectedChannelsChanged;
        _suiteChangeTimer?.Dispose();
        _suiteChangeTimer = null;
        _runTimer?.Dispose();
        _runTimer = null;
        _caseFilterTimer?.Dispose();
        _caseFilterTimer = null;
        _preflightCts?.Dispose();
        _preflightCts = null;
        _runCts?.Cancel();
        Stability.Dispose();
    }

    private void OnConnectedChannelsChanged() => RefreshAvailableChannels();

    /// <summary>
    /// 已连接通道的快照（host 打开时配好的多路：handle/波特率/FD + 设备名）。
    /// Name 来自 ChannelInfo.Name（如 "USB1" / "USBCAN 0-1"），UI 用它区分厂商显示；
    /// Handle 是含厂商编码的 ushort（0x51-0x60 PEAK / 0x8000+ ZLG）。
    /// </summary>
    public sealed record ConnectedChannel(
        ushort Handle, BaudRate BaudRate, bool Fd, string Name = "", ICanChannel? Channel = null);

    /// <summary>硬件通道下拉项（G3）：Handle = 绑定值（"USB{n}"，下游 ParseChannelHandle 语义不变），Display = 显示连接信息。</summary>
    public sealed record HardwareChannelOption(string Handle, string Display);

    public ObservableCollection<ChannelBindingRow> ChannelBindings { get; } = new();
    private readonly IConnectedChannelsSource? _connectedSource;
    private readonly Func<IReadOnlyList<ConnectedChannel>>? _connectedChannels;

    // --- Browse commands ---

    [RelayCommand]
    private void BrowseDbc()
    {
        var path = _fileDialog.ShowOpenDialog("DBC Files|*.dbc|All Files|*.*");
        if (path is not null)
        {
            DbcPath = path;
            QueuePreflight();
        }
    }

    [RelayCommand]
    private void BrowseChannelDbc(ChannelBindingRow row)
    {
        var path = _fileDialog.ShowOpenDialog("DBC Files|*.dbc|All Files|*.*");
        if (path is null) return;
        row.DbcPathOverride = path;
        OnMappingEdited();
    }

    [RelayCommand]
    private void ClearChannelDbc(ChannelBindingRow row)
    {
        row.DbcPathOverride = null;
        OnMappingEdited();
    }

    private IReadOnlyList<ChannelConfig>? BuildChannelOverrides()
    {
        if (SelectedMode != HilMode.Hardware || ChannelBindings.Count == 0) return null;
        return ChannelBindings
            .Where(row => row.IsOverrideActive)
            .Select(row => new ChannelConfig(row.SuiteName, row.Handle, null, false, DbcPath: row.DbcPathOverride))
            .ToArray();
    }

    private void RefreshChannelBindingsForModeChange()
    {
        if (!string.IsNullOrWhiteSpace(SuitePath))
            RefreshAvailableChannels();
        OnPropertyChanged(nameof(DbcSummary));
    }

    [RelayCommand]
    private void BrowseSuite()
    {
        var path = _fileDialog.ShowOpenDialog("Test Suite JSON|*.suite.json|All Files|*.*");
        if (path is not null)
        {
            SuitePath = path;
            LoadCaseList(path);
            RefreshAvailableChannels();
            QueuePreflight();
        }
    }

    /// <summary>轻量解析 Suite JSON, 只提取 cases[].id + cases[].name.</summary>
    private void LoadCaseList(string suitePath)
    {
        var checkedCaseIds = AvailableCases.Where(c => c.IsSelected).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        AvailableCases.Clear();
        try
        {
            var json = File.ReadAllText(suitePath);
            using var doc = JsonDocument.Parse(json);
            _declaredChannelsValid = true;
            if (doc.RootElement.TryGetProperty("channels", out var channelsEl) && channelsEl.ValueKind == JsonValueKind.Array)
            {
                DeclaredChannelCount = channelsEl.GetArrayLength();
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var channelEl in channelsEl.EnumerateArray())
                {
                    var name = channelEl.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(name) || !names.Add(name)) _declaredChannelsValid = false;
                }
            }
            else
            {
                DeclaredChannelCount = 0;
                _declaredChannelsValid = true;
            }
            // G4 内容硬校验：顶层无 cases 数组 → 明确提示（防选错文件静默——原静默 catch 吞掉）
            if (!doc.RootElement.TryGetProperty("cases", out var casesEl))
            {
                StatusMessage = "不是测试套件文件（缺少 cases 字段）";
                return;
            }
            var scanner = new CaseRequirementScanner();
            var profiles = new Dictionary<string, CaseCapabilityProfile>(StringComparer.Ordinal);
            try
            {
                var parsedSuite = JsonSerializer.Deserialize<TestSuite>(json, HILJsonOptions.Default);
                if (parsedSuite is not null)
                    foreach (var item in parsedSuite.Cases)
                        if (item.Steps is not null)
                            profiles[item.Id] = scanner.Scan(item);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException
                or ArgumentException or NullReferenceException)
            {
                // 轻量列表仍可用；能力标签在完整套件无法解析时保持为空。
            }
            foreach (var caseEl in casesEl.EnumerateArray())
            {
                var id = caseEl.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                var name = caseEl.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "" : "";
                var tags = new List<string>();
                if (profiles.TryGetValue(id, out var profile))
                {
                    if (profile.Faults.Count > 0) tags.Add("故障注入");
                    if (profile.DbcNeeds.Count > 0) tags.Add("信号判断");
                    if (profile.UsesEnvironment) tags.Add("环境模拟");
                }
                var selection = new TestCaseSelection
                {
                    Id = id,
                    Name = name,
                    IsSelected = checkedCaseIds.Count == 0 || checkedCaseIds.Contains(id),
                    CapabilityTags = tags,
                };
                selection.IsSelectedChanged += (_, _) =>
                {
                    RunCommand.NotifyCanExecuteChanged();
                    OnPropertyChanged(nameof(SelectedCaseCountText));
                    OnPropertyChanged(nameof(RunButtonText));
                    QueuePreflight();
                };
                AvailableCases.Add(selection);
            }
            RegisterSuiteResource(suitePath);
        }
        catch (Exception ex)
        {
            // G4（spec §5.3）: 解析失败不静默——设明确提示（缺 cases 字段已在上文单独拦截，
            // 这里兜底 JSON 损坏/读取失败/字段类型异常；Run 时完整反序列化仍会报具体错误）。
            AvailableCases.Clear();
            _declaredChannelsValid = false;
            StatusMessage = $"套件文件解析失败: {ex.Message}";
        }
        finally
        {
            // 早退（缺 cases 字段）也要刷新空态判据 —— finally 覆盖所有返回路径。
            NotifyCaseEmptyState();
            OnPropertyChanged(nameof(SelectedCaseCountText));
            OnPropertyChanged(nameof(RunButtonText));
            RunCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>套件解析成功后登记工程资源（路径 + 文件元数据指纹）；换套件时卸载旧资源。</summary>
    private void RegisterSuiteResource(string suitePath)
    {
        if (_resources is null || string.IsNullOrWhiteSpace(suitePath)) return;

        string id;
        try
        {
            id = "testsuite:" + Path.GetFullPath(suitePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
            or PathTooLongException)
        {
            id = "testsuite:" + suitePath;
        }

        var fingerprint = "";
        try
        {
            var info = new FileInfo(suitePath);
            if (info.Exists)
                fingerprint = $"file:{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException)
        {
            // 文件不可读时保留空指纹，不伪造。
        }

        using var transaction = _resources.BeginTransaction();
        transaction.Stage(ResourceKind.TestSuite, id, suitePath, fingerprint, persistedKind: "testsuite");
        transaction.Commit();

        if (_lastSuiteResourceId is { } previous
            && !string.Equals(previous, id, StringComparison.Ordinal))
        {
            _resources.Unregister(previous);
        }

        _lastSuiteResourceId = id;
    }

    /// <summary>suite 通道声明的弱解析结果（G2：per-channel DBC/UDS 三字段透传）。</summary>
    private sealed record ChannelDeclaration(string Name, string? DbcPath, uint? UdsRequestId, uint? UdsResponseId);

    /// <summary>读 JSON 里的 UDS ID（uint?）。hil-core 存 JSON 数字；兼容 hex 字符串 "7E0"/"0x7E0"。</summary>
    private static uint? TryGetUdsId(JsonElement e, string prop)
    {
        if (!e.TryGetProperty(prop, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind == JsonValueKind.Number) return v.GetUInt32();
        if (v.ValueKind == JsonValueKind.String)
        {
            var s = v.GetString();
            if (string.IsNullOrWhiteSpace(s)) return null;
            var hex = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s[2..] : s;
            return Convert.ToUInt32(hex, 16);
        }
        return null;
    }


    private bool FilterCase(object item) => IsCaseVisible((TestCaseSelection)item);

    /// <summary>P0 空态：套件没加载（或加载出 0 条用例）。</summary>
    public bool IsCasesEmpty => AvailableCases.Count == 0;

    /// <summary>
    /// P0 空态：用例已加载，但筛选文本一条都不放行。
    /// 直接用 <see cref="IsCaseVisible"/> 求值而不是读 <c>FilteredCases.IsEmpty</c>——
    /// 后者经防抖刷新，会与用户刚敲下的筛选文本不同步。
    /// </summary>
    public bool IsCasesFilteredEmpty => AvailableCases.Count > 0 && !AvailableCases.Any(IsCaseVisible);

    private void NotifyCaseEmptyState()
    {
        OnPropertyChanged(nameof(IsCasesEmpty));
        OnPropertyChanged(nameof(IsCasesFilteredEmpty));
    }

    private void QueueCaseFilterRefresh()
    {
        _caseFilterTimer?.Dispose();
        _caseFilterTimer = new System.Threading.Timer(_ => FilteredCases.Refresh(), null, 300, Timeout.Infinite);
    }

    private bool IsCaseVisible(TestCaseSelection item) =>
        string.IsNullOrWhiteSpace(CaseFilter)
        || item.Name.Contains(CaseFilter, StringComparison.OrdinalIgnoreCase);

    /// <summary>空列表表示单通道兼容格式，null 表示套件无法解析。</summary>
    private List<ChannelDeclaration>? TryParseDeclaredChannels()
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(SuitePath));
            if (doc.RootElement.TryGetProperty("channels", out var chEl))
            {
                return chEl.EnumerateArray()
                    .Select(e => new ChannelDeclaration(
                        e.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                        e.TryGetProperty("dbcPath", out var d) ? d.GetString() : null,
                        TryGetUdsId(e, "udsRequestId"),
                        TryGetUdsId(e, "udsResponseId")))
                    .ToList();
            }
            return [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or ArgumentException or NotSupportedException or FormatException or OverflowException)
        {
            _logger.LogDebug(ex, "Cannot read HIL channels from {Path}", SuitePath);
            return null;
        }
    }

    /// <summary>更新已连接端口并校验套件映射，保留仍有效的用户选择。</summary>
    public void RefreshAvailableChannels()
    {
        var declared = string.IsNullOrEmpty(SuitePath) ? null : TryParseDeclaredChannels();
        IsMultiChannelSuite = (declared?.Count ?? 0) > 1;

        var previous = HardwareChannel;
        AvailableChannels.Clear();
        IReadOnlyList<ConnectedChannel> connected;
        try
        {
            // provider 是外部注入回调，异常不阻塞 UI 初始化/运行（否则 OnLoaded 的
            // async-void 裸调会变成未处理异常崩进程——review LOW 加固）。
            connected = _connectedChannels?.Invoke().ToArray() ?? [];
        }
        catch (Exception ex)
        {
            StatusMessage = $"获取已连接通道失败: {ex.Message}";
            connected = Array.Empty<ConnectedChannel>();
        }
        foreach (var c in connected)
        {
            var handle = PortKey(c);
            var displayName = string.IsNullOrEmpty(c.Name) ? handle : c.Name;
            var detail = $"{displayName} · 0x{c.Handle:X} · {c.BaudRate.Name}{(c.Fd ? " FD" : "")}";
            AvailableChannels.Add(new HardwareChannelOption(handle, detail));
        }
        HardwareChannel = ResolveHardwareSelection(previous, connected);
        RefreshChannelBindings(declared, connected);
        OnPropertyChanged(nameof(HasNoConnectedChannels));
        OnPropertyChanged(nameof(RunDisabledReason));
    }

    /// <summary>per-channel DBC/UDS 绑定摘要（共享给映射清单 + Run 状态栏，防两处漂移）。</summary>
    private static string FormatBindingDetail(ChannelDeclaration d)
    {
        var dbc = d.DbcPath is { } dp ? $" {Path.GetFileName(dp)}" : " (全局DBC)";
        // review 2026-08-29 P2：只声明 udsRequestId 未声明 udsResponseId 时此前渲染成
        // "UDS 0x7E0/0x"（null 格式化为空）——守卫后只显示请求 ID。
        var uds = d.UdsRequestId is { } req
            ? d.UdsResponseId is { } resp ? $" UDS 0x{req:X3}/0x{resp:X3}" : $" UDS 0x{req:X3}"
            : "";
        return $"{dbc}{uds}";
    }

    [RelayCommand]
    private void SelectAllCases()
    {
        foreach (var c in AvailableCases.Where(IsCaseVisible)) c.IsSelected = true;
        OnPropertyChanged(nameof(RunButtonText));
        RunCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void SelectNoCases()
    {
        foreach (var c in AvailableCases.Where(IsCaseVisible)) c.IsSelected = false;
        OnPropertyChanged(nameof(RunButtonText));
        RunCommand.NotifyCanExecuteChanged();
    }

    /// <summary>P0 空态里的 [清除筛选]：一键回到全部用例。</summary>
    [RelayCommand]
    private void ClearCaseFilter() => CaseFilter = "";

    [RelayCommand]
    private void BrowseTrace()
    {
        var path = _fileDialog.ShowOpenDialog("Trace Files|*.asc;*.blf|All Files|*.*");
        if (path is not null)
        {
            TracePath = path;
            QueuePreflight();
        }
    }

    [RelayCommand]
    private void BrowseEcu()
    {
        var path = _fileDialog.ShowOpenDialog("ECU Script JSON|*.ecu.json|All Files|*.*");
        if (path is not null)
        {
            EcuScriptPath = path;
            EcuScriptPathSetExternally?.Invoke(path);
            QueuePreflight();
        }
    }

    [RelayCommand]
    private void BrowseMatrix()
    {
        var path = _fileDialog.ShowOpenDialog("Matrix Config JSON|*.matrix.json|All Files|*.*");
        if (path is not null)
        {
            MatrixPath = path;
            QueuePreflight();
        }
    }

    [RelayCommand]
    private void BrowseSecOcConfig()
    {
        var path = _fileDialog.ShowOpenDialog("SecOc 配置 (*.secoc;*.json)|*.secoc;*.json|All Files|*.*");
        if (path is not null)
            SecOcConfigPath = path;
    }

    // --- ECU editor integration ---

    /// <summary>Raised when user clicks "Open ECU Editor" button in HIL view.</summary>
    public event Action? OpenEcuEditorRequested;

    /// <summary>Raised after BrowseEcu sets EcuScriptPath (path is non-null).</summary>
    public event Action<string>? EcuScriptPathSetExternally;

    [RelayCommand]
    private void OpenEcuEditor() => OpenEcuEditorRequested?.Invoke();

    // --- Analyze command (Sprint 16: LLM failure analysis) ---

    [RelayCommand(CanExecute = nameof(CanAnalyze))]
    private async Task AnalyzeAsync()
    {
        if (_lastResult is null || _lastResult.AllPassed)
            return;

        IsAnalyzing = true;
        try
        {
            var result = await _analysisService.AnalyzeAsync(_lastResult);
            if (result is null)
            {
                AnalysisResult = "Analysis unavailable.";
            }
            else if (result.IsUnavailable)
            {
                AnalysisResult = result.UnavailableReason ?? "Analysis unavailable.";
            }
            else
            {
                AnalysisResult = result.Content;
            }
        }
        catch (OperationCanceledException)
        {
            // HttpClient.Timeout (150s in HilAnalysisService) surfaces as a
            // TaskCanceledException. Without this handler the command faults
            // silently (AsyncRelayCommand default) and the user gets no feedback
            // (code-review M2).
            AnalysisResult = "Analysis timed out.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "HIL analysis failed");
            AnalysisResult = $"Analysis failed: {ex.Message}";
        }
        finally
        {
            IsAnalyzing = false;
            AnalyzeCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanAnalyze()
        => !IsRunning && !IsAnalyzing && _lastResult is { AllPassed: false };

    // --- Open report command (Phase 7 Unit C) ---

    [ObservableProperty] private string _trialRunStatus = "";
    [ObservableProperty] private string _preflightWarning = "";

    private bool CanTrial() =>
        !_preflightHasCritical
        && !string.IsNullOrEmpty(SuitePath)
        && SelectedMode == HilMode.Hardware
        && AvailableChannels.Count > 0 && HardwareMappingReady
        && !IsRunning && !IsTrialing && !IsAnalyzing;


    private DbcDocument? TryLoadDbc(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            var result = DbcParser.Parse(File.ReadAllText(path));
            return result.IsSuccess ? result.Value : null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load HIL trial DBC {Path}", path);
            return null;
        }
    }

    [RelayCommand(CanExecute = nameof(CanTrial))]
    private async Task TrialRunEnvironmentAsync(CancellationToken ct)
    {
        // Task 12: 必须在任何 await / 文件读取 / 通道枚举之前取租约。CanExecute 只是提示，
        // 命令方法自己也要拦——否则键盘/编程调用会绕过置灰。
        if (!_operationGate.TryAcquire(DiagnosticOperationOwner.HilTrial, out var trialLease))
        {
            TrialRunStatus = "刷写或 HIL 运行进行中，无法试运行。";
            return;
        }

        try
        {
            if (_trialRunService is null)
            {
                TrialRunStatus = "试运行服务不可用";
                return;
            }

            if (!TryPrepareHardware(out var targets, out var problem))
            {
                TrialRunStatus = problem;
                return;
            }

            if (targets.Length > 0 && (SelectedMode != HilMode.Hardware || _preflightHasCritical))
            {
                TrialRunStatus = "请切换到硬件模式并解决预检问题。";
                return;
            }
            IsTrialing = true;
            TrialRunStatus = "试运行中...";
            TrialDiagnostics.Clear();
            try
            {
                var suite = SuitePath;
                var dbcPath = DbcPath;
                var channels = await BuildTrialChannelsAsync(targets, ct);
                if (channels.Length == 0)
                {
                    TrialRunStatus = "请先连接通道";
                    return;
                }
                if (!TryPrepareHardware(out var current, out _) || suite != SuitePath || dbcPath != DbcPath
                    || current.Length != targets.Length || !targets.Zip(current, SameTarget).All(same => same))
                {
                    TrialRunStatus = "设备或套件已变更，请重新确认后试运行。";
                    return;
                }
                var result = await _trialRunService.RunAsync(suite, channels, ct);
                foreach (var diagnostic in result.Diagnostics) TrialDiagnostics.Add(diagnostic);
                TrialRunStatus = !result.IsFullHandshakeCheck
                    ? "试运行完成：preview（无法完整判定）"
                    : result.Passed
                        ? $"试运行通过（{TrialDiagnostics.Count(d => d.Passed)}/{TrialDiagnostics.Count}）"
                        : $"试运行失败（{TrialDiagnostics.Count(d => !d.Passed)}/{TrialDiagnostics.Count}）";
            }
            catch (OperationCanceledException)
            {
                TrialRunStatus = "试运行已取消";
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "HIL trial run failed");
                TrialRunStatus = $"试运行失败: {ex.Message}";
            }
            finally
            {
                IsTrialing = false;
                TrialRunEnvironmentCommand.NotifyCanExecuteChanged();
            }
        }
        finally
        {
            // 每条早退（服务不可用 / 零通道 / 取消 / 异常）都必须放掉租约。
            trialLease.Dispose();
        }
    }

    private bool CanOpenReport() => !string.IsNullOrEmpty(LatestReportPath);

    [RelayCommand(CanExecute = nameof(CanOpenReport))]
    private void OpenReport()
    {
        if (string.IsNullOrEmpty(LatestReportPath)) return;
        if (!File.Exists(LatestReportPath))
        {
            ReportError = "报告文件已被移动或删除。";
            ShowReportError = true;
            return;
        }
        try
        {
            // MEDIUM-3: File.Exists 与 Process.Start 间有竞态（文件被删），且 UseShellExecute 在
            // 无文件关联时抛 Win32Exception —— 包 try/catch，避免命令异常冒泡到 WPF Dispatcher。
            Process.Start(new ProcessStartInfo(LatestReportPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open HIL report {Path}", LatestReportPath);
            ReportError = $"Failed to open report: {ex.Message}";
            ShowReportError = true;
        }
    }

    /// <summary>
    /// Phase 7 Unit C (LOW-1): WebView2 Runtime 缺失等 init 失败时由 HilView 调用 ——
    /// 记录日志并设置报告错误状态（fallback 提示 + Open in Browser 兜底）。
    /// </summary>
    public void OnReportWebView2InitFailed(Exception ex, string message)
    {
        _logger.LogError(ex, "HIL report WebView2 init failed");
        ReportError = message;
        ShowReportError = true;
    }

    // --- Run command ---

    internal void SetLastResult(TestSuiteResult result)
    {
        _lastResult = result;
        RerunFailedCommand.NotifyCanExecuteChanged();
        AnalyzeCommand.NotifyCanExecuteChanged();
    }

    private bool CanRerunFailed() =>
        !Stability.IsBusy && !IsRunning && !IsTrialing && !IsAnalyzing && _lastResult is { FailedCases: > 0 }
        && (SelectedMode != HilMode.Hardware || HardwareMappingReady);

    [RelayCommand(CanExecute = nameof(CanRerunFailed))]
    private async Task RerunFailedAsync()
    {
        _rerunSelectedCaseNames = _lastResult?.CaseResults
            .Where(r => !r.Passed)
            .Select(r => r.TestCaseName)
            .ToList();
        await RunAsync();
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop()
    {
        if (_runCts is null) return;
        WorkflowState = HilWorkflowState.Cancelling;
        _runCts.Cancel();
    }

    private bool CanStop() => IsRunning;

    [RelayCommand(CanExecute = nameof(CanRun))]
    internal async Task RunAsync()
    {
        if (_disposed || Stability.IsBusy || RoundCount is < 1 or > HilRegressionBatch.MaxRuns) return;
        // Task 12: 必须在进入运行态之前取跨 host 租约；CanExecute 只是提示，方法自身也要拦。
        if (!_operationGate.TryAcquire(DiagnosticOperationOwner.HilRun, out var runLease))
        {
            // CanRun 不含 !IsTrialing，试运行占用门禁时 Run 仍可点，所以文案必须按实际持有者
            // 说清楚，不能一律怪刷写。
            StatusMessage = _operationGate.CurrentOwner switch
            {
                DiagnosticOperationOwner.Flash => "刷写进行中，无法启动 HIL 运行。",
                DiagnosticOperationOwner.HilTrial => "试运行进行中，无法启动 HIL 运行。",
                _ => "刷写或试运行进行中，无法启动 HIL 运行。",
            };
            return;
        }

        try
        {
            await RunCoreAsync();
        }
        finally
        {
            // 成功 / 取消 / 异常都必须放掉租约。
            runLease.Dispose();
        }
    }

    /// <summary>HIL 运行主体（原 RunAsync 方法体）。由 <see cref="RunAsync"/> 负责租约生命周期。</summary>
    private async Task RunCoreAsync()
    {
        BindingTarget[] targets = [];
        if (SelectedMode == HilMode.Hardware && !TryPrepareHardware(out targets, out var problem))
        {
            _rerunSelectedCaseNames = null;
            StatusMessage = problem;
            return;
        }
        var hardwareChannels = BuildHardwareChannels(targets);
        var bindingSummary = hardwareChannels is null ? "" : " 绑定[" +
            string.Join("; ", targets.Select(t => $"{t.Declaration!.Name}:{FormatBindingDetail(t.Declaration)}")) +
            "] " + string.Join("，", hardwareChannels.Select(c => $"{c.Name} → {c.Handle}"));
        _runningSoftwareVersion = SoftwareVersion.Trim();
        var rounds = _rerunSelectedCaseNames is null ? RoundCount : 1;
        HilFrozenRun frozenRun;
        try
        {
            frozenRun = BuildFrozenRun(hardwareChannels, targets, rounds);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            StatusMessage = $"运行配置无效：{ex.Message}";
            return;
        }
        _frozenRun = frozenRun;
        using var cts = new CancellationTokenSource();
        _runCts = cts;
        IsRunning = true;
        StartRunTimer();
        RunElapsedText = "00:00.0";
        try
        {
            // 整批持有同一诊断租约。冻结用例选择和通道配置，各轮重新校验文件及硬件。
            var request = frozenRun.Request;
            var snapshots = new List<HilRegressionSnapshot>();
            if (rounds > 1) Stability.Reset();
            for (var round = 1; round <= rounds; round++)
            {
                cts.Token.ThrowIfCancellationRequested();
                RoundProgress = rounds > 1 ? $"第 {round}/{rounds} 轮" : "";
                await RunRoundAsync(request, targets, bindingSummary, round, rounds,
                    snapshots.FirstOrDefault()?.Fingerprint, cts.Token);
                if (rounds == 1) return;
                if (cts.IsCancellationRequested || _currentRecord is not { ErrorMessage: null, Cancelled: false } record ||
                    _currentDetail is not { } detail || _lastResult is not { SkippedCases: 0 } ||
                    detail.Inputs.Fingerprint is null || detail.Inputs.Issue is not null)
                {
                    var reason = cts.IsCancellationRequested ? "已取消" : _currentDetail?.Inputs.Issue ??
                        (_lastResult?.SkippedCases > 0 ? "有用例被跳过" : StatusMessage);
                    StatusMessage = $"第 {round}/{rounds} 轮中止，未生成批次 · {reason}";
                    return;
                }
                snapshots.Add(HilRunHistoryStore.CaptureSnapshot(record with { DetailId = detail.Id }, detail,
                    _runningSoftwareVersion));
                if (round < rounds) await Task.Yield();
            }

            var scope = HilRegressionFile.ScopeFor(Path.GetFullPath(request.SuitePath), request.Mode.ToString());
            var batch = new HilRegressionBatch(scope, snapshots.ToArray());
            var analysis = await Task.Run(() =>
                HilStabilityResult.Analyze(null, batch, HilRegressionPolicy.Default, cts.Token), cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            Stability.Display(analysis);
            _progressGeneration++;
            IsStabilitySelected = true;
            ProgressPercent = 100;
            StatusMessage = $"已完成 {rounds} 轮 · {HilStabilityStats.ForRuns(batch.Runs).Failed} 轮失败 · 结果和报告显示最后一轮";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            StatusMessage = "已取消，未生成批次。";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "HIL batch execution failed");
            StatusMessage = $"执行失败 · {ex.Message}";
        }
        finally
        {
            _runCts = null;
            RoundProgress = "";
            StopRunTimer();
            _rerunSelectedCaseNames = null;
            IsRunning = false;
            RerunFailedCommand.NotifyCanExecuteChanged();
            AnalyzeCommand.NotifyCanExecuteChanged();
        }
    }

    private async Task RunRoundAsync(HilRunRequest request, BindingTarget[] targets, string bindingSummary,
        int round, int rounds, string? fingerprint, CancellationToken ct)
    {
        StatusMessage = "Running...";
        _lastResult = null;
        _currentRecord = null;
        _currentDetail = null;
        Results.Clear();
        ResultsTree.Clear();
        VisibleResultTree.Clear();
        ArtifactIssues.Clear();
        SelectedResultCase = null;
        ProgressPercent = (round - 1) * 100.0 / rounds;
        CurrentCaseName = "";
        CompletedCases = 0;
        // LOW-2: 每次 Run 从空报告开始 —— 报告失败时不残留旧报告（WebView 不显示过期结果）。
        LatestReportPath = "";

        try
        {
            var generation = ++_progressGeneration;
            var progress = new Progress<TestProgress>(p =>
            {
                if (_disposed || ct.IsCancellationRequested || _progressGeneration != generation) return;
                ProgressPercent = ((round - 1) * 100.0 + p.PercentComplete) / rounds;
                CompletedCases = p.CompletedCases;
                CurrentCaseName = p.CurrentCaseName ?? CurrentCaseName;
            });
            var inputs = await HilReviewInputs.CaptureAsync(request, ct);
            ct.ThrowIfCancellationRequested();
            if (rounds > 1 && (inputs.Fingerprint is null || fingerprint is not null && fingerprint != inputs.Fingerprint))
            {
                StatusMessage = inputs.Issue ?? "轮次之间的输入文件发生变化";
                return;
            }
            if (request.Mode == HilMode.Hardware &&
                (!TryPrepareHardware(out var currentTargets, out _) || currentTargets.Length != targets.Length ||
                 !targets.Zip(currentTargets, SameTarget).All(same => same)))
            {
                StatusMessage = "准备期间设备或通道已变化，请核对后再运行。";
                return;
            }
            var result = await _runner.RunAsync(request, progress, ct);
            var cancelled = ct.IsCancellationRequested;
            if (inputs.Fingerprint is not null && !cancelled &&
                inputs.Fingerprint != (await HilReviewInputs.CaptureAsync(request, ct)).Fingerprint)
                inputs = new(null, "运行期间输入发生变化或无法核验");

            cancelled |= ct.IsCancellationRequested;
            _lastResult = result;
            RerunFailedCommand.NotifyCanExecuteChanged();
            AnalyzeCommand.NotifyCanExecuteChanged();

            foreach (var cr in result.CaseResults)
                Results.Add(new TestCaseResultViewModel(cr));

            BuildResultsTree(result);

            var suiteTimeout = result.CaseResults.Any(c => c.FailureReason == "套件超时");
            StatusMessage = cancelled
                ? $"已取消（完成 {result.CaseResults.Count}/{result.TotalCases}）"
                : suiteTimeout
                    ? $"套件超时（完成 {result.CaseResults.Count}/{result.TotalCases}）"
                    : result.AllPassed
                        ? $"全部 {result.TotalCases} 个用例通过"
                        : $"{result.FailedCases}/{result.TotalCases} 个用例失败";
            StatusMessage += $" · {result.ElapsedMs / 1000.0:0.0}s";

            // 2026-08-15: 每 case 报文 log 成功时在状态栏提示实际写入目录（case-log P11）。
            if (request.CaptureCaseLogs && _runner.LastCaseLogDirectory is { } caseLogDir)
                StatusMessage += $" — case logs: {caseLogDir}";
            StatusMessage += bindingSummary;

            // Phase 7 Unit C: 生成 HTML 报告。插入点在 StatusMessage 之后、Phase 7 A 的
            // AnalyzeAsync 之前 —— 报告是秒级本地 IO，不被 LLM 调用（最长 ~150s 超时）阻塞。
            // 失败不阻断测试结果展示（ShowReportError=true → UI 显示错误而非崩溃）。
            // DBC 数据源：取本次运行实际解析的文档（_runner.LastDbcDocument），避免 DbcService.Current
            // 指向 trace 面板的其它文件导致解码错 DBC；可能为 null（无 DBC），报告回落 hex 显示。
            var artifactIssues = new List<HilArtifactIssue>(_runner.LastArtifactIssues ?? []);
            try
            {
                // 多通道报告：取 per-channel DBC 字典（HeadlessHostBuilder 在 IAssertionContext
                // 工厂中按 ChannelId 注册）。单通道/无 DBC 时回落单 DBC 重载。
                var dbcs = _runner.LastPerChannelDbcs;
                var report = request.HardwareChannels is { Count: > 0 } || dbcs is { Count: > 0 }
                    ? _reportService.Generate(result, dbcs, _runner.LastDbcDocument, request.HardwareChannels)
                    : _reportService.Generate(result, _runner.LastDbcDocument);
                LatestReportPath = report.FilePath;
                RefreshEnvironmentStats(result);
                ShowReportError = false;
                ReportError = "";
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "HIL report generation failed");
                ReportError = ex.Message;
                ShowReportError = true;
                artifactIssues.Add(new HilArtifactIssue("report", $"报告生成失败：{ex.Message}", LatestReportPath));
            }

            if (_frozenRun is { } frozen)
            {
                foreach (var artifactIssue in artifactIssues) ArtifactIssues.Add(artifactIssue);
                ActiveResultView = new HilRunResultView(
                    frozen, result, artifactIssues.ToArray(), LatestReportPath, _runner.LastCaseLogs);
                OnPropertyChanged(nameof(SelectedCaseLogPath));
            }
            if (rounds == 1) MainTabIndex = 1;

            _currentDetail = HilRunDetail.Capture(request, result, inputs, _runner.LastCaseLogs);
            RecordRunHistory(request, result, cancelled, suiteTimeout ? "套件超时" : (result.SetupFailures.Count > 0 ? result.SetupFailures[0] : null));
            if (_currentRecord?.DetailIssue is { } issue) StatusMessage += $" · {issue}";

            // Phase 7 Unit A: EnableAnalyze=true 且有失败 -> 自动分析（复用 AnalyzeAsync）。
            // 插入点在结果填充和 StatusMessage 之后，确保 UI 先渲染测试结果。
            // AnalyzeAsync 方法体不检查 IsRunning（此时仍为 true），仅依赖 _lastResult。
            if (round == rounds && !cancelled && request.EnableAnalyze && result.FailedCases > 0)
                await AnalyzeAsync();
        }
        catch (OperationCanceledException)
        {
            var cancelled = ct.IsCancellationRequested;
            StatusMessage = cancelled ? "已取消（未执行）" : "套件超时";
            RecordRunHistory(request, null, cancelled, cancelled ? "已取消" : "套件超时", AvailableCases.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "HIL test execution failed");
            StatusMessage = $"Error: {ex.Message}";
            RecordRunHistory(request, null, false, ex.Message, AvailableCases.Count);
            StatusMessage += bindingSummary;
        }
    }




    internal void LoadHistory()
    {
        CloseCi();
        CloseTrends();
        CloseRegression();
        if (_runHistoryStore is null) return;
        RunHistory.Clear();
        foreach (var item in _runHistoryStore.Get().AsEnumerable().Reverse()) RunHistory.Add(item);
    }

    private void RecordRunHistory(HilRunRequest? request, TestSuiteResult? result, bool cancelled, string? error, int? totalCases = null)
    {
        var parsedTotal = totalCases ?? 0;
        var record = new HilRunHistoryDto(
            DateTime.UtcNow,
            request?.SuitePath ?? "",
            request?.Mode.ToString() ?? "",
            result?.AllPassed == true && !cancelled && error is null,
            result?.TotalCases ?? parsedTotal,
            result?.PassedCases ?? 0,
            result?.FailedCases ?? (result is null ? parsedTotal : 0),
            result?.SkippedCases ?? 0,
            result?.ElapsedMs ?? 0,
            cancelled,
            error,
            string.IsNullOrEmpty(LatestReportPath) ? null : LatestReportPath,
            result is not null && request?.CaptureCaseLogs == true ? _runner.LastCaseLogDirectory : null)
        {
            SoftwareVersion = string.IsNullOrWhiteSpace(_runningSoftwareVersion) ? null : _runningSoftwareVersion
        };
        _currentRecord = record;
        if (_runHistoryStore is null) return;
        if (result is not null && _currentDetail is not null)
            _currentRecord = _runHistoryStore.AppendWithDetail(record, _currentDetail);
        else
            _runHistoryStore.Append(record);
        LoadHistory();
    }

    [RelayCommand]
    private void OpenHistoryReport(HilRunHistoryDto? record)
    {
        if (record?.ReportPath is not { Length: > 0 } path) return;
        if (!File.Exists(path))
        {
            StatusMessage = $"报告文件不存在: {path}";
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open HIL history report {Path}", path);
            StatusMessage = $"无法打开历史报告: {ex.Message}";
        }
    }

    [RelayCommand]
    private void LoadHistorySuite(HilRunHistoryDto? record)
    {
        if (string.IsNullOrWhiteSpace(record?.SuitePath)) return;
        SuitePath = record.SuitePath;
        LoadCaseList(SuitePath);
        RefreshAvailableChannels();
        QueuePreflight();
        StatusMessage = "已从历史加载套件";
    }

    internal void ApplyPanelState(HilPanelStateDto? state)
    {
        if (state is null) return;
        // 工作区保存套件和用例选择，物理端口的确认只在当前连接中有效。
        _confirmed = null;
        SuitePath = state.SuitePath;
        DbcPath = state.DbcPath;
        if (Enum.TryParse<HilMode>(state.SelectedMode, out var mode)) SelectedMode = mode;
        TracePath = state.TracePath;
        EcuScriptPath = state.EcuScriptPath;
        MatrixPath = state.MatrixPath;
        CaseLogDirectory = state.CaseLogDirectory;
        CaptureCaseLogs = state.CaptureCaseLogs;
        EnableAnalyze = state.EnableAnalyze;
        SecOcConfigPath = state.SecOcConfigPath;
        if (!string.IsNullOrEmpty(SuitePath))
        {
            LoadCaseList(SuitePath);
            var ids = (state.SelectedCaseIds ?? []).ToHashSet(StringComparer.Ordinal);
            foreach (var item in AvailableCases)
                item.IsSelected = ids.Contains(item.Id);
        }
        RefreshAvailableChannels();
        QueuePreflight();
    }

    internal HilPanelStateDto CapturePanelState() => new(
        SelectedMode.ToString(),
        DbcPath,
        SuitePath,
        TracePath,
        EcuScriptPath,
        MatrixPath,
        CaseLogDirectory,
        CaptureCaseLogs,
        EnableAnalyze,
        AvailableCases.Where(c => c.IsSelected).Select(c => c.Id).ToList(),
        SecOcConfigPath);

    internal HilRunRequest BuildRunRequest(IReadOnlyList<ChannelConfig>? hardwareChannels)
    {
        return new HilRunRequest(
            string.IsNullOrWhiteSpace(DbcPath) ? null : DbcPath,
            SuitePath,
            SelectedMode == HilMode.TraceReplay ? TracePath : null,
            SelectedMode == HilMode.Hardware ? (hardwareChannels is { Count: > 0 }
                ? hardwareChannels[0].Handle : HardwareChannel) : null,
            EcuScriptPath: SelectedMode == HilMode.VirtualEcu ? (string.IsNullOrEmpty(EcuScriptPath) ? null : EcuScriptPath) : null,
            MatrixPath: SelectedMode == HilMode.Matrix ? (string.IsNullOrEmpty(MatrixPath) ? null : MatrixPath) : null,
            Mode: SelectedMode,
            EnableAnalyze: EnableAnalyze,
            SelectedCaseNames: _rerunSelectedCaseNames
                ?? (AvailableCases.Count > 0
                    ? AvailableCases.Where(c => c.IsSelected).Select(c => c.Name).ToList()
                    : null),
            HardwareChannels: hardwareChannels,
            CaptureCaseLogs: CaptureCaseLogs,
            CaseLogDirectory: string.IsNullOrWhiteSpace(CaseLogDirectory)
                ? null
                : CaseLogDirectory,
            SecOcConfigPath: string.IsNullOrWhiteSpace(SecOcConfigPath)
                ? null
                : SecOcConfigPath);
    }

    private HilFrozenRun BuildFrozenRun(
        IReadOnlyList<ChannelConfig>? hardwareChannels,
        BindingTarget[] targets,
        int rounds)
    {
        var selected = (_rerunSelectedCaseNames ??
            (AvailableCases.Count > 0
                ? AvailableCases.Where(c => c.IsSelected).Select(c => c.Name).ToArray()
                : null))?.ToArray();
        string? logDirectory = null;
        if (CaptureCaseLogs)
        {
            try { logDirectory = HilCaseLogDirectory.Resolve(CaseLogDirectory); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // 预检应拦截无效路径；程序化启动仍交由运行器记录产物问题，不在这里抛出崩溃。
                logDirectory = string.IsNullOrWhiteSpace(CaseLogDirectory) ? null : CaseLogDirectory;
            }
        }
        var request = BuildRunRequest(hardwareChannels) with
        {
            SelectedCaseNames = selected,
            HardwareChannels = hardwareChannels?.ToArray(),
            CaptureCaseLogs = CaptureCaseLogs,
            CaseLogDirectory = logDirectory,
        };

        var overrides = ChannelBindings.ToDictionary(row => row.SuiteName,
            row => row.IsOverrideActive ? row.DbcPathOverride : null, StringComparer.Ordinal);
        IReadOnlyList<DbcChannelSelection> selections = _declarations.Count > 0
            ? _declarations.Select(item => new DbcChannelSelection(
                item.Name,
                overrides.GetValueOrDefault(item.Name),
                item.DbcPath)).ToArray()
            : [new DbcChannelSelection("default", null, null)];
        var bindings = DbcBindingResolver.ResolveAll(selections,
            string.IsNullOrWhiteSpace(DbcPath) ? null : DbcPath);
        var resolvedByChannel = bindings.ToDictionary(item => item.ChannelName, item => item.Path, StringComparer.Ordinal);
        var channels = hardwareChannels?.Select(item =>
            new ChannelBindingSnapshot(item.Name, item.Handle,
                resolvedByChannel.GetValueOrDefault(item.Name) ?? item.DbcPath)).ToArray()
            ?? targets.Select(item => new ChannelBindingSnapshot(
                item.Declaration?.Name ?? "default",
                item.Port.Handle.ToString(System.Globalization.CultureInfo.InvariantCulture),
                resolvedByChannel.GetValueOrDefault(item.Declaration?.Name ?? "default") ?? item.Declaration?.DbcPath)).ToArray();
        return new HilFrozenRun(
            Interlocked.Increment(ref _preflightGeneration),
            request,
            rounds,
            selected ?? [],
            bindings,
            channels,
            logDirectory);
    }
    [RelayCommand]
    private void OpenCaseLogDirectory()
    {
        try
        {
            var directory = PeakCan.Host.Core.HIL.HilCaseLogDirectory.Resolve(CaseLogDirectory);
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open HIL case log directory {Path}", CaseLogDirectory);
            StatusMessage = $"无法打开 case log 目录: {ex.Message}";
        }
    }

    private bool CanOpenRunCaseLogs() =>
        ActiveResultView?.Frozen.CaseLogDirectory is { } directory && Directory.Exists(directory);

    [RelayCommand(CanExecute = nameof(CanOpenRunCaseLogs))]
    private void OpenRunCaseLogs()
    {
        if (ActiveResultView?.Frozen.CaseLogDirectory is not { } directory) return;
        if (!Directory.Exists(directory)) return;
        Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
    }

    private bool CanOpenSelectedCaseLog() =>
        SelectedCaseLogPath is { } path && File.Exists(path);

    [RelayCommand(CanExecute = nameof(CanOpenSelectedCaseLog))]
    private void OpenSelectedCaseLog()
    {
        if (SelectedCaseLogPath is not { } path || !File.Exists(path)) return;
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    internal bool CanRunForTest() => CanRun();

    private bool CanRun()
    {
        if (_disposed || Stability.IsBusy || IsRunning || IsTrialing || IsAnalyzing ||
            _preflightPending || _preflightHasCritical || !_declaredChannelsValid) return false;
        if (string.IsNullOrEmpty(SuitePath)) return false;
        if (AvailableCases.Count > 0 && !AvailableCases.Any(c => c.IsSelected)) return false;

        return SelectedMode switch
        {
            HilMode.TraceReplay => !string.IsNullOrEmpty(TracePath),
            HilMode.Hardware => HardwareMappingReady,
            HilMode.VirtualEcu => !string.IsNullOrEmpty(EcuScriptPath),
            HilMode.Matrix => !string.IsNullOrEmpty(MatrixPath),
            _ => false,
        };
    }

    private string GetRunDisabledReason()
    {
        if (_disposed) return "窗口已关闭";
        if (IsRunning) return "运行进行中";
        if (Stability.IsBusy) return "稳定性分析进行中";
        if (IsTrialing) return "试运行进行中";
        if (IsAnalyzing) return "失败原因分析进行中";
        if (_preflightPending) return "正在检查运行前条件…";
        if (string.IsNullOrEmpty(SuitePath)) return "请选择测试套件";
        if (!_declaredChannelsValid) return "套件通道声明无效";
        if (_preflightHasCritical) return PreflightIssues.FirstOrDefault(i => i.Severity == PreflightSeverity.Critical)?.Message
            ?? (PreflightWarning.Length > 0 ? PreflightWarning : "请先解决预检阻断问题");
        if (AvailableCases.Count > 0 && !AvailableCases.Any(c => c.IsSelected)) return "至少选择一个用例";
        return SelectedMode switch
        {
            HilMode.TraceReplay when string.IsNullOrEmpty(TracePath) => "请选择 Trace 文件",
            HilMode.Hardware when !HardwareMappingReady => ChannelBindingHint.Length > 0 ? ChannelBindingHint : "请确认通道映射",
            HilMode.VirtualEcu when string.IsNullOrEmpty(EcuScriptPath) => "请选择 ECU 脚本",
            HilMode.Matrix when string.IsNullOrEmpty(MatrixPath) => "请选择矩阵配置",
            _ => "当前配置不能运行",
        };
    }

    /// <summary>
    /// Build the hierarchical result tree from a TestSuite result.
    /// Frame nodes are only added for steps that captured frames around a failure.
    /// </summary>
    private void BuildResultsTree(TestSuiteResult result)
    {
        ResultsTree.Clear();
        foreach (var cr in result.CaseResults)
        {
            var caseNode = new TestCaseNode { Name = cr.TestCaseName };
            foreach (var step in cr.StepResults)
            {
                var stepNode = new StepNode
                {
                    CaseOrdinal = ResultsTree.Count,
                    StepOrdinal = caseNode.Steps.Count,
                    RootStepIndex = step.StepIndex,
                    Name = step.Label ?? $"Step {step.StepIndex}",
                    Status = HilStatusText.Step(step.Kind, step.Status),
                    Message = step.Message ?? "",
                    // G6: 结果树展示通道归属 + Actual/Expected（仅非空时 XAML 渲染）
                    Channel = step.Channel ?? "",
                    ActualValue = step.ActualValue ?? "",
                    ExpectedValue = step.ExpectedValue ?? "",
                };
                if (step.FramesAroundFailure is { Count: > 0 })
                {
                    foreach (var f in step.FramesAroundFailure)
                    {
                        stepNode.Frames.Add(new FrameNode
                        {
                            Name = $"0x{f.Id.Raw:X3}",
                            CanId = $"0x{f.Id.Raw:X3}",
                            DataHex = BitConverter.ToString(f.Data.ToArray()).Replace("-", " "),
                        });
                    }
                }
                caseNode.Steps.Add(stepNode);
            }
            ResultsTree.Add(caseNode);
        }
        var failed = result.CaseResults.ToList().FindIndex(item => !item.Passed);
        var ordinal = failed >= 0 ? failed : ResultsTree.Count > 0 ? 0 : -1;
        SelectedResultCase = ordinal >= 0 ? ResultsTree[ordinal] as TestCaseNode : null;
        SelectedResult = ordinal >= 0 && ordinal < Results.Count ? Results[ordinal] : null;
        RefreshVisibleResultTree();
    }

    private void RefreshVisibleResultTree()
    {
        VisibleResultTree.Clear();
        if (SelectedResultCase is { } selected)
            VisibleResultTree.Add(selected);
        else
            foreach (var node in ResultsTree) VisibleResultTree.Add(node);
        OnPropertyChanged(nameof(SelectedCaseLogPath));
        OpenSelectedCaseLogCommand.NotifyCanExecuteChanged();
    }

    private void RefreshEnvironmentStats(TestSuiteResult? result)
    {
        EnvironmentStats.Clear();
        HasEnvironmentStats = false;
        if (result?.EnvironmentStats is not { Count: > 0 } stats) return;
        foreach (var s in stats)
        {
            EnvironmentStats.Add(new HilEnvironmentStatViewModel
            {
                NodeName = s.NodeName,
                FramesSent = s.FramesSent,
                RulesMatched = s.RulesMatched,
                UdsResponses = s.UdsResponses,
            });
        }
        HasEnvironmentStats = true;
    }
}

internal static class PcanHandleConstants
{
    /// <summary>ZLG CAN devices expose high bit set handles (0x8000+).</summary>
    public const ushort ZlgVendorFlag = 0x8000;

    /// <summary>PEAK USB1..USB16 are contiguous PCAN handles beginning at 0x50.</summary>
    public const ushort PeakUsbBase = 0x50;
}

public sealed record ModeOption(HilMode Value, string Label);

public sealed partial class TestCaseResultViewModel : ObservableObject
{
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private bool _passed;
    [ObservableProperty] private string _failureReason = "";

    public TestCaseResultViewModel() { }

    public TestCaseResultViewModel(TestCaseResult result)
    {
        _name = result.TestCaseName;
        _passed = result.Passed;
        _failureReason = result.FailureReason ?? "";
    }
}

/// <summary>用例选择项: 显示在 Test Cases tab, 用户勾选要运行的用例.</summary>
public sealed partial class TestCaseSelection : ObservableObject
{
    [ObservableProperty] private bool _isSelected = true;
    public event EventHandler? IsSelectedChanged;
    partial void OnIsSelectedChanged(bool value) => IsSelectedChanged?.Invoke(this, EventArgs.Empty);
    public required string Id { get; init; }
    public required string Name { get; init; }
    public IReadOnlyList<string> CapabilityTags { get; init; } = [];
    public string CapabilityTagsText => string.Join(" · ", CapabilityTags);
}


