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
using PeakCan.Host.Infrastructure.HIL.Reporting;
using PeakCan.Host.Core;
using PeakCan.Host.Core.HIL.Contracts;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.HilPreflight;
using PeakCan.Host.App.Services.HilPanel;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.Core.HIL;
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

    /// <summary>G3: suite 声明多通道（declaredCount>1）→ Hardware 下拉置灰（通道由套件声明按序绑定）。</summary>
    [ObservableProperty] private bool _isMultiChannelSuite;
    [ObservableProperty] private string _ecuScriptPath = "";
    [ObservableProperty] private string _matrixPath = "";
    [ObservableProperty] private bool _enableFaultInjection = false;
    [ObservableProperty] private bool _captureCaseLogs = true; // 2026-08-15: 每 case 记录全量报文 (.asc)
    [ObservableProperty] private bool _isRunning = false;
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
    public ObservableCollection<TrialDiagnostic> TrialDiagnostics { get; } = new();
    public ObservableCollection<PreflightIssue> PreflightIssues { get; } = new();
    public ObservableCollection<HilRunHistoryDto> RunHistory { get; } = new();
    public string LastSuiteName => _lastResult?.SuiteName ?? "";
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
        QueuePreflight();
    }



    partial void OnIsRunningChanged(bool value)
    {
        StopCommand.NotifyCanExecuteChanged();
        RunCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsTrialingChanged(bool value) => TrialRunEnvironmentCommand.NotifyCanExecuteChanged();


    partial void OnDbcPathChanged(string value) => QueuePreflight();
    partial void OnSuitePathChanged(string value)
    {
        QueuePreflight();
        StartSuiteWatcher(value);
    }
    partial void OnTracePathChanged(string value) => QueuePreflight();
    partial void OnEcuScriptPathChanged(string value) => QueuePreflight();
    partial void OnMatrixPathChanged(string value) => QueuePreflight();
    partial void OnCaptureCaseLogsChanged(bool value) => QueuePreflight();
    partial void OnCaseLogDirectoryChanged(string value) => QueuePreflight();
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
        _preflightHasCritical = false;
        PreflightWarning = "";
        RunCommand.NotifyCanExecuteChanged();
        TrialRunEnvironmentCommand.NotifyCanExecuteChanged();
        _ = DebouncedPreflightAsync();
    }

    private async Task DebouncedPreflightAsync()
    {
        _preflightCts?.Cancel();
        _preflightCts?.Dispose();
        _preflightCts = new CancellationTokenSource();
        var token = _preflightCts.Token;
        try
        {
            await Task.Delay(500, token);
            await RunPreflightAsync(token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "HIL preflight failed");
            PreflightWarning = "预检执行失败";
        }
    }

    private async Task RunPreflightAsync(CancellationToken ct)
    {
        if (_preflightService is null) return;
        var result = await _preflightService.RunAsync(new HilPreflightRequest(
            SuitePath,
            string.IsNullOrEmpty(DbcPath) ? null : DbcPath,
            string.IsNullOrEmpty(TracePath) ? null : TracePath,
            string.IsNullOrEmpty(EcuScriptPath) ? null : EcuScriptPath,
            string.IsNullOrEmpty(MatrixPath) ? null : MatrixPath,
            CaptureCaseLogs
                ? (string.IsNullOrWhiteSpace(CaseLogDirectory)
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PeakCanHost", "hil-reports", "case-logs")
                    : CaseLogDirectory)
                : null,
            SelectedMode), ct);
        _preflightHasCritical = result.HasCritical;
        PreflightIssues.Clear();
        foreach (var issue in result.Issues) PreflightIssues.Add(issue);
        PreflightWarning = result.HasCritical
            ? string.Join("；", result.Issues.Where(i => i.Severity == PreflightSeverity.Critical).Select(i => i.Message))
            : "";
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
        _analysisService = analysisService;
        _reportService = reportService;
        _operationGate = operationGate ?? new DiagnosticOperationGate();
        _resources = resources;
        _connectedChannels = connectedChannels ??
            (connectedChannelsSource is null ? null : () => connectedChannelsSource.Current);
        _trialRunService = trialRunService;
        _preflightService = preflightService;
        _runHistoryStore = runHistoryStore;
        if (connectedChannelsSource is not null)
        {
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
        _suiteChangeTimer?.Dispose();
        _suiteChangeTimer = null;
        _runTimer?.Dispose();
        _runTimer = null;
        _caseFilterTimer?.Dispose();
        _caseFilterTimer = null;
        _preflightCts?.Dispose();
        _preflightCts = null;
        _runCts?.Dispose();
        _runCts = null;
    }

    private void OnConnectedChannelsChanged()
    {
        RefreshAvailableChannels();
        RunCommand.NotifyCanExecuteChanged();
        TrialRunEnvironmentCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// 已连接通道的快照（host 打开时配好的多路：handle/波特率/FD + 设备名）。
    /// Name 来自 ChannelInfo.Name（如 "USB1" / "USBCAN 0-1"），UI 用它区分厂商显示；
    /// Handle 是含厂商编码的 ushort（0x51-0x60 PEAK / 0x8000+ ZLG）。
    /// </summary>
    public sealed record ConnectedChannel(
        ushort Handle, BaudRate BaudRate, bool Fd, string Name = "", ICanChannel? Channel = null);

    /// <summary>硬件通道下拉项（G3）：Handle = 绑定值（"USB{n}"，下游 ParseChannelHandle 语义不变），Display = 显示连接信息。</summary>
    public sealed record HardwareChannelOption(string Handle, string Display);

    /// <summary>
    /// 多通道映射清单行（产品 review 补）：suite 声明的通道 → 绑定到的物理硬件口（按索引顺序）。
    /// 只读展示（维持 spec §4.2 "只展示不覆盖"裁决），消除"bus-a 到底对应哪块硬件"的黑盒。
    /// </summary>
    public sealed record ChannelBindingRow(string SuiteName, string Handle, string Detail);

    /// <summary>多通道映射清单（IsMultiChannelSuite 时展示；单通道空）。</summary>
    public ObservableCollection<ChannelBindingRow> ChannelBindings { get; } = new();

    private Func<IReadOnlyList<ConnectedChannel>>? _connectedChannels;

    /// <summary>多通道绑定截断提示（Run 完成后拼接到 StatusMessage，防被结果覆盖）。</summary>
    private string? _truncationWarning;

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
    private void BrowseSuite()
    {
        var path = _fileDialog.ShowOpenDialog("Test Suite JSON|*.suite.json|All Files|*.*");
        if (path is not null)
        {
            SuitePath = path;
            LoadCaseList(path);
            // G3（spec §4.2）: 换套件后重算多通道置灰态 + 刷新下拉——否则从多通道切单通道
            // 下拉仍置灰（IsMultiChannelSuite 陈旧）直到下次 Run。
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
            foreach (var caseEl in casesEl.EnumerateArray())
            {
                var id = caseEl.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                var name = caseEl.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "" : "";
                var selection = new TestCaseSelection { Id = id, Name = name, IsSelected = checkedCaseIds.Count == 0 || checkedCaseIds.Contains(id) };
                selection.IsSelectedChanged += (_, _) => RunCommand.NotifyCanExecuteChanged();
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

    /// <summary>
    /// Spec v3 §3.4: suite 声明的通道名按索引顺序绑定到 host 已连接通道。
    /// 返回 HardwareChannels（每项 ChannelConfig：Name=声明名、handle 空由 host
    /// 顺序映射、BaudRate/Fd 取已连通道实际值）；数量不一致按少的截断并提示。
    /// 无 suite.Channels、无提供者、或提供者空 → null（单通道零回归）。
    /// </summary>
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

    private IReadOnlyList<ChannelConfig>? BuildHardwareChannels()
    {
        if (string.IsNullOrEmpty(SuitePath) || _connectedChannels is null) return null;
        // Review MEDIUM-4: provider 只取一次快照（防动态提供者两次调用间变化导致索引越界）。
        var connected = _connectedChannels().ToList();
        if (connected.Count == 0) return null;

        // 读 suite.Channels 的声明（弱解析：失败时返回 null 走单通道）。
        // G2: 读 name/dbcPath/udsRequestId/udsResponseId 四字段（dbcPath/ID 缺省 null 合法）。
        // Review MEDIUM-1: 解析失败不静默——完整反序列化在 runner 兜底，记 warning 由调用方拼接。
        // Review MEDIUM-2: 空名元素计入声明数（参与截断判断），重名预检防 runner ToDictionary 抛。
        var declared = TryParseDeclaredChannels();
        if (declared is null)
        {
            _truncationWarning = "（无法读取 suite 通道声明——按单通道执行）";
            return null;
        }
        var declaredCount = declared.Count;
        if (declaredCount == 0) return null;
        if (declaredCount > connected.Count)
        {
            _truncationWarning = $"（suite 声明 {declaredCount} 路，已连接 {connected.Count} 路，不能执行）";
            return null;
        }

        // 重名声明预检：studio 编辑器允许重复名，runner 按名 ToDictionary 会抛。
        var dup = declared.GroupBy(d => d.Name, StringComparer.Ordinal)
            .Where(g => g.Count() > 1).Select(g => g.Key).FirstOrDefault();
        if (dup is not null)
        {
            _truncationWarning = $"（suite 通道名 '{dup}' 重复——请先在 studio 修正，本次按单通道执行）";
            return null;
        }

        var count = Math.Min(declaredCount, connected.Count);
        // G2: 状态栏提示各通道 DBC/UDS 绑定概况——明示 suite per-channel 配置覆盖界面全局 DBC（改配置回 studio）。
        var bindingSummary = string.Join("; ", Enumerable.Range(0, count)
            .Select(i => $"{declared[i].Name}:{FormatBindingDetail(declared[i])}"));
        _truncationWarning = $" 绑定[{bindingSummary}]（界面 DBC 已被 suite per-channel 覆盖，改配置回 studio）";

        var list = new List<ChannelConfig>(count);
        for (int i = 0; i < count; i++)
        {
            var c = connected[i];
            var d = declared[i];
            list.Add(new ChannelConfig(
                d.Name,
                // 产品 review: 透传真实 handle（含厂商编码 raw hex）——不再设空串让 host 0x51+index 硬算，
                // 否则连的 ZLG 口/非连续 USB 口会错开成 PEAK USB1..N。host ResolveChannelHandle 由 handle 反推厂商分派。
                $"0x{c.Handle:X}",
                c.BaudRate,           // 连接参数取 host 已连通道实际值
                c.Fd,
                d.DbcPath,            // G2: per-channel DBC 透传（不再丢弃）
                d.UdsRequestId,       // G2: per-channel UDS ID 透传（suite 配了 → host 建独立 UDS 栈）
                d.UdsResponseId));
        }
        return list;
    }

    /// <summary>弱解析 suite.Channels 声明（name/dbcPath/udsRequestId/udsResponseId）。无 channels 或解析失败 → null。</summary>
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
        }
        catch
        {
            // 弱解析失败：BuildHardwareChannels 记 warning；RefreshAvailableChannels 当无声明
        }
        return null;
    }

    /// <summary>
    /// G3: 刷新硬件通道下拉（已连接通道）+ 多通道置灰标记 + 保留上次选择。
    /// 调用时机：HilView Loaded + 每次 Run 前（provider 是拉模式无通知，不做连接状态实时推送）。
    /// </summary>
    public void RefreshAvailableChannels()
    {
        // 解析 suite 通道声明数 → 多通道（declaredCount>1）置灰 Hardware 下拉（通道由套件声明按序绑定）
        var declared = string.IsNullOrEmpty(SuitePath) ? null : TryParseDeclaredChannels();
        IsMultiChannelSuite = (declared?.Count ?? 0) > 1;

        var previous = HardwareChannel;
        AvailableChannels.Clear();
        IReadOnlyList<ConnectedChannel> connected;
        try
        {
            // provider 是外部注入回调，异常不阻塞 UI 初始化/运行（否则 OnLoaded 的
            // async-void 裸调会变成未处理异常崩进程——review LOW 加固）。
            connected = _connectedChannels?.Invoke() ?? Array.Empty<ConnectedChannel>();
        }
        catch (Exception ex)
        {
            StatusMessage = $"获取已连接通道失败: {ex.Message}";
            connected = Array.Empty<ConnectedChannel>();
        }
        foreach (var c in connected)
        {
            // 绑定值：PEAK 用 USB{n}（下游 ParseChannelHandle 语义不变）；非 PEAK（ZLG，高位 0x8000+）
            // 用 raw hex（"0xA900"），host 单通道已走 CompositeChannelFactory 能解析。显示用设备名区分厂商。
            var handle = (c.Handle & PcanHandleConstants.ZlgVendorFlag) != 0
                ? $"0x{c.Handle:X}"
                : $"USB{c.Handle - PcanHandleConstants.PeakUsbBase}";
            var displayName = string.IsNullOrEmpty(c.Name) ? handle : c.Name;
            AvailableChannels.Add(new HardwareChannelOption(handle, $"{displayName}（已连接·{c.BaudRate.Name}）"));
        }
        // 产品 review: 多通道映射清单（suite 声明通道 → 物理口，按索引顺序）只读展示。
        RefreshChannelBindings(declared, connected);
        if (AvailableChannels.Count > 0)
        {
            // 保留上次选择（防连接顺序变化导致默认选中漂移）；记忆值不在当前列表才回退第一个
            if (!AvailableChannels.Any(o => o.Handle == previous))
                HardwareChannel = AvailableChannels[0].Handle;
        }
        else
        {
            // 无已连接通道：清空选择 → Hardware 模式 CanRun false + 状态提示
            HardwareChannel = "";
        }
    }

    /// <summary>
    /// 刷新多通道映射清单（产品 review 补，只读展示）：suite 声明的第 i 路通道按索引顺序
    /// 绑定到已连接的第 i 路物理口（与 BuildHardwareChannels 同一接线语义，见 spec v3 §3.4）。
    /// 数量不一致按少的截断（同 Run 截断语义，下方提示补齐）。
    /// </summary>
    private void RefreshChannelBindings(List<ChannelDeclaration>? declared, IReadOnlyList<ConnectedChannel> connected)
    {
        ChannelBindings.Clear();
        if (declared is null || declared.Count == 0) return;
        // 重名声明与 Run 路径（BuildHardwareChannels 返 null 走单通道）对齐：重名时映射无法按名区分，
        // 清空清单避免 UI 显示与 Run 实际行为不一致（studio 保存前已拦，此处为 host 兜底）。
        var dup = declared.GroupBy(d => d.Name, StringComparer.Ordinal)
            .Where(g => g.Count() > 1).Select(g => g.Key).FirstOrDefault();
        if (dup is not null) return;
        var count = Math.Min(declared.Count, connected.Count);
        for (int i = 0; i < count; i++)
        {
            var d = declared[i];
            var c = connected[i];
            // 设备名区分厂商（"USB1" / "USBCAN 0-1"）；Name 为空（测试直构造）回退 USB{handle-0x50}。
            var deviceName = string.IsNullOrEmpty(c.Name) ? $"USB{c.Handle - PcanHandleConstants.PeakUsbBase}" : c.Name;
            var detail = $"{FormatBindingDetail(d).Trim()} · {c.BaudRate.Name}";
            ChannelBindings.Add(new ChannelBindingRow(d.Name, deviceName, detail));
        }
        if (declared.Count > connected.Count)
        {
            // 声明多于已连：未被绑定的声明通道也展示（标注未绑定，揭示"为什么少一路"）。
            for (int i = count; i < declared.Count; i++)
                ChannelBindings.Add(new ChannelBindingRow(declared[i].Name, "未绑定", "(已连接通道不足)"));
        }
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
        RunCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void SelectNoCases()
    {
        foreach (var c in AvailableCases.Where(IsCaseVisible)) c.IsSelected = false;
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
        && AvailableChannels.Count > 0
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

    private async Task<IReadOnlyList<TrialChannelContext>> BuildTrialChannelsAsync()
    {
        var connected = (_connectedChannels?.Invoke() ?? [])
            .Where(c => c.Channel is not null)
            .ToList();
        if (connected.Count == 0) return [];

        try
        {
            var suiteJson = await File.ReadAllTextAsync(SuitePath);
            using var doc = JsonDocument.Parse(suiteJson);
            if (!doc.RootElement.TryGetProperty("channels", out var channelsEl) ||
                channelsEl.ValueKind != JsonValueKind.Array || channelsEl.GetArrayLength() == 0)
            {
                var fallbackDbc = await Task.Run(() => TryLoadDbc(DbcPath));
                return [new TrialChannelContext(connected[0].Name, connected[0].Name, connected[0].Channel!, fallbackDbc)];
            }

            var globalDbc = await Task.Run(() => TryLoadDbc(DbcPath));
            var logicalChannels = channelsEl.EnumerateArray()
                .Select(e => new
                {
                    Name = e.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                    DbcPath = e.TryGetProperty("dbcPath", out var d) ? d.GetString() : null,
                })
                .Where(e => !string.IsNullOrEmpty(e.Name))
                .Zip(connected, (logical, channel) => (logical.Name, logical.DbcPath, channel))
                .ToList();

            var channelTasks = logicalChannels.Select(async item =>
            {
                var dbc = await Task.Run(() => TryLoadDbc(item.DbcPath) ?? globalDbc);
                return new TrialChannelContext(item.Name, item.channel.Name, item.channel.Channel!, dbc);
            });
            return await Task.WhenAll(channelTasks);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read HIL trial channel bindings from {SuitePath}", SuitePath);
            return [];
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

            var channels = await BuildTrialChannelsAsync();
            if (channels.Count == 0)
            {
                TrialRunStatus = "请先连接通道";
                return;
            }

            IsTrialing = true;
            TrialRunStatus = "试运行中...";
            TrialDiagnostics.Clear();
            try
            {
                var result = await _trialRunService.RunAsync(SuitePath, channels, ct);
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
        !IsRunning && !IsTrialing && !IsAnalyzing && _lastResult is { FailedCases: > 0 };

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
    private void Stop() => _runCts?.Cancel();

    private bool CanStop() => IsRunning;

    [RelayCommand(CanExecute = nameof(CanRun))]
    internal async Task RunAsync()
    {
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
        IsRunning = true;
        StartRunTimer();
        StatusMessage = "Running...";
        Results.Clear();
        ResultsTree.Clear();
        ProgressPercent = 0;
        CurrentCaseName = "";
        CompletedCases = 0;
        RunElapsedText = "00:00.0";
        // LOW-2: 每次 Run 从空报告开始 —— 报告失败时不残留旧报告（WebView 不显示过期结果）。
        LatestReportPath = "";
        HilRunRequest? request = null;

        try
        {
            _runCts = new CancellationTokenSource();
            var progress = new Progress<TestProgress>(p =>
            {
                ProgressPercent = p.PercentComplete;
                CompletedCases = p.CompletedCases;
                CurrentCaseName = p.CurrentCaseName ?? CurrentCaseName;
            });
            _truncationWarning = null; // 每次 Run 重置（防上一次残留）

            // G3: Run 前刷新通道下拉（provider 是拉模式，Run 时取最新已连状态）
            RefreshAvailableChannels();

            // Spec v3 §3.4: 多通道执行接线——suite 声明的通道名按索引顺序绑定
            // 到 host 已连接通道（连接参数在 AppShell 打开时配好）。
            // 数量不一致按少的截断 + 状态栏提示。suite 无 Channels 或未连 → null（单通道零回归）。
            var hardwareChannels = BuildHardwareChannels();

            request = BuildRunRequest(hardwareChannels);

            var result = await _runner.RunAsync(request, progress, _runCts.Token);

            _lastResult = result;
            RerunFailedCommand.NotifyCanExecuteChanged();
            AnalyzeCommand.NotifyCanExecuteChanged();

            foreach (var cr in result.CaseResults)
                Results.Add(new TestCaseResultViewModel(cr));

            BuildResultsTree(result);

            var suiteTimeout = result.CaseResults.Any(c => c.FailureReason == "套件超时");
            StatusMessage = _runCts.IsCancellationRequested
                ? $"已取消（完成 {result.CaseResults.Count}/{result.TotalCases}）"
                : suiteTimeout
                    ? $"套件超时（完成 {result.CaseResults.Count}/{result.TotalCases}）"
                    : result.AllPassed
                        ? $"全部 {result.TotalCases} 个用例通过"
                        : $"{result.FailedCases}/{result.TotalCases} 个用例失败";
            StatusMessage += $" · {result.ElapsedMs / 1000.0:0.0}s";

            // 2026-08-15: 每 case 报文 log 成功时在状态栏提示实际写入目录（case-log P11）。
            if (CaptureCaseLogs && _runner.LastCaseLogDirectory is { } caseLogDir)
                StatusMessage += $" — case logs: {caseLogDir}";
            // Spec v3 §3.4: 多通道截断警告拼到结果后（防被覆盖）。
            if (_truncationWarning is not null)
                StatusMessage += $" {_truncationWarning}";

            // Phase 7 Unit C: 生成 HTML 报告。插入点在 StatusMessage 之后、Phase 7 A 的
            // AnalyzeAsync 之前 —— 报告是秒级本地 IO，不被 LLM 调用（最长 ~150s 超时）阻塞。
            // 失败不阻断测试结果展示（ShowReportError=true → UI 显示错误而非崩溃）。
            // DBC 数据源：取本次运行实际解析的文档（_runner.LastDbcDocument），避免 DbcService.Current
            // 指向 trace 面板的其它文件导致解码错 DBC；可能为 null（无 DBC），报告回落 hex 显示。
            try
            {
                // 多通道报告：取 per-channel DBC 字典（HeadlessHostBuilder 在 IAssertionContext
                // 工厂中按 ChannelId 注册）。单通道/无 DBC 时回落单 DBC 重载。
                var report = _runner.LastPerChannelDbcs is { Count: > 0 } dbcs
                    ? _reportService.Generate(result, dbcs, fallbackDbc: _runner.LastDbcDocument)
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
            }

            RecordRunHistory(request, result, cancelled: _runCts.IsCancellationRequested,
                error: result.CaseResults.Any(c => c.FailureReason == "套件超时") ? "套件超时" : null);

            // Phase 7 Unit A: EnableAnalyze=true 且有失败 -> 自动分析（复用 AnalyzeAsync）。
            // 插入点在结果填充和 StatusMessage 之后，确保 UI 先渲染测试结果。
            // AnalyzeAsync 方法体不检查 IsRunning（此时仍为 true），仅依赖 _lastResult。
            if (EnableAnalyze && result.FailedCases > 0)
                await AnalyzeAsync();
        }
        catch (OperationCanceledException)
        {
            var cancelled = _runCts?.IsCancellationRequested == true;
            StatusMessage = cancelled ? "已取消（未执行）" : "套件超时";
            RecordRunHistory(request, null, cancelled, cancelled ? "已取消" : "套件超时", AvailableCases.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "HIL test execution failed");
            StatusMessage = $"Error: {ex.Message}";
            RecordRunHistory(request, null, false, ex.Message, AvailableCases.Count);
            // Review MEDIUM-3: 异常路径也带截断/预检警告（防信息丢失）。
            if (_truncationWarning is not null)
                StatusMessage += $" {_truncationWarning}";
        }
        finally
        {
            IsRunning = false;
            StopRunTimer();
            _rerunSelectedCaseNames = null;
            RerunFailedCommand.NotifyCanExecuteChanged();
            _runCts?.Dispose();
            _runCts = null;
            AnalyzeCommand.NotifyCanExecuteChanged();
        }
    }




    internal void LoadHistory()
    {
        if (_runHistoryStore is null) return;
        RunHistory.Clear();
        foreach (var item in _runHistoryStore.Get().AsEnumerable().Reverse()) RunHistory.Add(item);
    }

    private void RecordRunHistory(HilRunRequest? request, TestSuiteResult? result, bool cancelled, string? error, int? totalCases = null)
    {
        var parsedTotal = totalCases ?? 0;
        _runHistoryStore?.Append(new HilRunHistoryDto(
            DateTime.UtcNow,
            request?.SuitePath ?? "",
            request?.Mode.ToString() ?? "",
            result?.AllPassed ?? false,
            result?.TotalCases ?? parsedTotal,
            result?.PassedCases ?? 0,
            result?.FailedCases ?? (result is null ? parsedTotal : 0),
            result?.SkippedCases ?? 0,
            result?.ElapsedMs ?? 0,
            cancelled,
            error,
            string.IsNullOrEmpty(LatestReportPath) ? null : LatestReportPath,
            request?.CaseLogDirectory));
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
        // 套件必须先恢复：后面的 LoadCaseList 与 SelectedCaseIds 都以它为前提。
        SuitePath = state.SuitePath;
        DbcPath = state.DbcPath;
        if (Enum.TryParse<HilMode>(state.SelectedMode, out var mode)) SelectedMode = mode;
        TracePath = state.TracePath;
        EcuScriptPath = state.EcuScriptPath;
        MatrixPath = state.MatrixPath;
        CaseLogDirectory = state.CaseLogDirectory;
        EnableFaultInjection = state.EnableFaultInjection;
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
        EnableFaultInjection,
        CaptureCaseLogs,
        EnableAnalyze,
        AvailableCases.Where(c => c.IsSelected).Select(c => c.Id).ToList(),
        SecOcConfigPath);

    internal HilRunRequest BuildRunRequest(IReadOnlyList<ChannelConfig>? hardwareChannels)
    {
        return new HilRunRequest(
            DbcPath, SuitePath,
            SelectedMode == HilMode.TraceReplay ? TracePath : null,
            SelectedMode == HilMode.Hardware ? HardwareChannel : null,
            EcuScriptPath: SelectedMode == HilMode.VirtualEcu ? (string.IsNullOrEmpty(EcuScriptPath) ? null : EcuScriptPath) : null,
            MatrixPath: SelectedMode == HilMode.Matrix ? (string.IsNullOrEmpty(MatrixPath) ? null : MatrixPath) : null,
            EnableFaultInjection: EnableFaultInjection,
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
    [RelayCommand]
    private void OpenCaseLogDirectory()
    {
        try
        {
            Directory.CreateDirectory(CaseLogDirectory);
            Process.Start(new ProcessStartInfo(CaseLogDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open HIL case log directory {Path}", CaseLogDirectory);
            StatusMessage = $"无法打开 case log 目录: {ex.Message}";
        }
    }

    internal bool CanRunForTest() => CanRun();

    private bool CanRun()
    {
        if (IsRunning || _preflightHasCritical || !_declaredChannelsValid) return false;
        if (string.IsNullOrEmpty(SuitePath) || string.IsNullOrEmpty(DbcPath)) return false;
        if (AvailableCases.Count > 0 && !AvailableCases.Any(c => c.IsSelected)) return false;
        if (DeclaredChannelCount > (_connectedChannels?.Invoke().Count ?? 0)) return false;

        return SelectedMode switch
        {
            HilMode.TraceReplay => !string.IsNullOrEmpty(TracePath),
            HilMode.Hardware => !string.IsNullOrEmpty(HardwareChannel),
            HilMode.VirtualEcu => !string.IsNullOrEmpty(EcuScriptPath),
            HilMode.Matrix => !string.IsNullOrEmpty(MatrixPath),
            _ => false,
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
                    Name = step.Label ?? $"Step {step.StepIndex}",
                    Status = step.Status.ToString(),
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
}


