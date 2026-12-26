using System.IO;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Workspace.Context;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// 壳的全局测量控制面（总 spec §6.2 / §6.3 / §6.4）：
/// 顶部状态文字、全局开始/停止命令，以及活动主视图的数据来源（3a-1）。
/// </summary>
public sealed partial class AppShellViewModel
{
    /// <summary>全局测量协调器；null = 未注入（测试构造点或不支持采集的环境）。</summary>
    private GlobalMeasurementCoordinator? _measurement;
    private StopReport? _lastStopReport;
    private string? _focusedViewTitle;
    private string? _focusedViewTypeId;

    /// <summary>焦点视图类型；未上报时按旧索引兜底（仅回放）。</summary>
    public string? FocusedViewTypeId
    {
        get
        {
            if (_activePageViewReported)
                return _focusedViewTypeId ?? ActivePageViewInstanceId;
            return SelectedMainTabIndex == ReplayTabIndex ? "replay" : null;
        }
    }
    private string? _activeViewTitle;
    private string? _activeViewDetail;

    /// <summary>主区域当前视图标题；无来源时为空。</summary>
    public string? ActiveViewTitle
    {
        get => _activeViewTitle;
        private set
        {
            if (string.Equals(_activeViewTitle, value, StringComparison.Ordinal)) return;
            _activeViewTitle = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ActiveSourceText));
        }
    }

    /// <summary>主数据源展示：视图标题 · 数据来源 · 文件名/通道，无来源显示「未选择」。</summary>
    public string ActiveSourceText
    {
        get
        {
            if (ActiveViewInstanceId is null || ActiveDataSource is null)
                return "未选择";
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(ActiveViewTitle)) parts.Add(ActiveViewTitle!);
            var source = DescribeDataSource(ActiveDataSource);
            if (!string.Equals(ActiveViewTitle, source, StringComparison.Ordinal)) parts.Add(source);
            var detail = ResolveCurrentActiveDetail();
            if (!string.IsNullOrWhiteSpace(detail)) parts.Add(detail!);
            return string.Join(" · ", parts);
        }
    }

    /// <summary>
    /// 回放/UDS 日志这类文档视图的详情直接取当前 VM 状态，文件或通道变化后
    /// 顶部主数据源文本立即刷新；其余视图沿用激活时传入的静态详情。
    /// </summary>
    private string? ResolveCurrentActiveDetail()
    {
        if (string.Equals(ActiveViewInstanceId, "replay", StringComparison.Ordinal))
        {
            var path = _replayViewModel.LoadedFilePath;
            return string.IsNullOrWhiteSpace(path) ? null : Path.GetFileName(path);
        }
        if (string.Equals(ActiveViewInstanceId, "uds.logAnalysis", StringComparison.Ordinal))
        {
            var log = _udsViewModel.LogAnalysis;
            if (log is null) return _activeViewDetail;
            var file = string.IsNullOrWhiteSpace(log.FilePath) ? "未选择文件" : Path.GetFileName(log.FilePath);
            var channel = string.IsNullOrWhiteSpace(log.ChannelText) ? "未选择通道" : log.ChannelText;
            return $"{file} · {channel}";
        }
        return _activeViewDetail;
    }

    private static string DescribeDataSource(ViewDataSource? source)
        => source switch
        {
            ViewDataSource.Realtime => "实时",
            ViewDataSource.Replay => "回放",
            ViewDataSource.OfflineReadOnly => "离线只读",
            _ => "未选择",
        };

    /// <summary>最后聚焦/激活的页面实例（覆盖主/右/浮动）；未上报时回退主区域。</summary>
    public string? FocusedViewInstanceId
        => _activePageViewReported ? ActivePageViewInstanceId : ActiveViewInstanceId;

    public string CloseViewMenuHeader
        => string.IsNullOrWhiteSpace(_focusedViewTitle)
            ? "关闭当前视图(_W)"
            : $"关闭「{_focusedViewTitle}」(_W)";

    /// <summary>
    /// 当前活动主视图的数据来源（3a-1）。取不到时为 null——
    /// 顶部据此显示「—」，<b>不得</b>默认成 <see cref="ViewDataSource.Realtime"/>（§11.3）。
    /// </summary>
    public ViewDataSource? ActiveDataSource { get; private set; }

    /// <summary>
    /// 顶部状态文字（总 spec §6.4）。三段：采集态（含在跑的任务）+ 实时/回放。
    /// </summary>
    public string MeasurementStatusText
    {
        get
        {
            var parts = new List<string>();

            if (_measurement is null)
            {
                parts.Add("无采集控制");
            }
            else
            {
                parts.Add(_measurement.State switch
                {
                    MeasurementState.Running => "采集中",
                    MeasurementState.Starting => "启动中",
                    MeasurementState.Stopping => "停止中",
                    MeasurementState.Faulted => "有任务失败",
                    _ => "已停止",
                });

                var active = _measurement.ActiveParticipantNames;
                if (active.Count > 0) parts.Add(string.Join("、", active));

                if (_lastStopReport is { HasKeptConnection: true }
                    && _measurement.State is MeasurementState.Stopped or MeasurementState.Faulted)
                {
                    parts.Add("采集已停，设备仍连接");
                }

                // 总 spec §6.2 原文：全局 Start 只在没有任何可用连接或采集配置时禁用，
                // 并显示「当前无在线采集源」。只置灰不说原因，用户不知道为什么按不动。
                // 判定只用「可用连接」这一半——当前没有独立的「采集配置」概念
                // （采集门默认开），所以「无连接」即「无在线采集源」。
                if (!IsConnected) parts.Add("当前无在线采集源");
            }

            parts.Add(ActiveDataSource switch
            {
                ViewDataSource.Realtime => "实时",
                ViewDataSource.Replay => "回放",
                ViewDataSource.OfflineReadOnly => "离线只读",
                // 取不到活动视图时显示「—」，不得默认成「实时」（§11.3）。
                _ => "—",
            });

            return string.Join(" · ", parts);
        }
    }

    /// <summary>
    /// 活动主视图变化（由 <c>AppShell.xaml.cs</c> 订阅停靠壳的
    /// <c>ActiveViewChanged</c> 后调用）。
    /// <para>
    /// 右栏视图不改变这里——主区域没变，顶部就不该跳。
    /// </para>
    /// </summary>
    /// <param name="instanceId">
    /// 活动实例 ID；null = 无活动视图。会存进 <see cref="ActiveViewInstanceId"/>：
    /// 状态文字只用数据来源，但「关闭当前视图」必须知道关的是哪个实例。
    /// </param>
    /// <param name="dataSource">
    /// 该实例的数据来源。<b>由调用方解析后传入</b>——<c>WorkspaceViewController</c> 属于
    /// <c>AppShell</c>（窗口），不在本 VM 的依赖里；VM 不得反向引用工作台宿主。
    /// </param>
    public void SetActiveViewInstance(
        string? instanceId, ViewDataSource? dataSource,
        string? title = null, string? detail = null)
    {
        ActiveViewInstanceId = instanceId;
        ActiveDataSource = dataSource;
        ActiveViewTitle = title;
        _activeViewDetail = detail;
        OnPropertyChanged(nameof(ActiveDataSource));
        OnPropertyChanged(nameof(ActiveViewInstanceId));
        OnPropertyChanged(nameof(ActiveSourceText));
        OnPropertyChanged(nameof(FocusedViewInstanceId));
        OnPropertyChanged(nameof(FocusedViewTypeId));
        OnPropertyChanged(nameof(SaveMenuHeader));
        OnPropertyChanged(nameof(MeasurementStatusText));
        // 活动视图变了，「关闭当前视图」的可用性跟着变。
        CloseActiveViewCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// 活动页投影（第 7 批）：覆盖主区域、右栏与浮动视图，只服务页面快捷键分派。
    /// 与 <see cref="ActiveViewInstanceId"/> 分开：后者是顶部数据来源/关闭目标，
    /// 右栏激活时不得改变主区域来源。
    /// </summary>
    public void SetActivePageView(string? instanceId, string? title = null, string? viewTypeId = null)
    {
        ActivePageViewInstanceId = instanceId;
        _activePageViewReported = true;
        _focusedViewTitle = title;
        _focusedViewTypeId = viewTypeId ?? instanceId;
        OnPropertyChanged(nameof(ActivePageViewInstanceId));
        OnPropertyChanged(nameof(FocusedViewInstanceId));
        OnPropertyChanged(nameof(FocusedViewTypeId));
        OnPropertyChanged(nameof(CloseViewMenuHeader));
        OnPropertyChanged(nameof(SaveMenuHeader));
        CloseActiveViewCommand.NotifyCanExecuteChanged();
    }

    /// <summary>当前活动页实例 ID；null = 无活动页。</summary>
    public string? ActivePageViewInstanceId { get; private set; }

    private bool _activePageViewReported;

    /// <summary>
    /// 当前活动视图的实例 ID；null = 无活动内容。
    /// <para>
    /// 2c 时这个参数被刻意丢弃（当时只需要 dataSource），4c 的「关闭当前视图」
    /// 必须知道关的是哪个实例，所以现在把它存下来。
    /// </para>
    /// </summary>
    public string? ActiveViewInstanceId { get; private set; }

    /// <summary>全局开始采集（总 spec §6.2）。</summary>
    [RelayCommand(CanExecute = nameof(CanStartMeasurement))]
    private async Task StartMeasurementAsync()
    {
        if (_measurement is null) return;
        _lastStopReport = null;
        var report = await _measurement.StartAsync(CancellationToken.None);
        StatusMessage = report.Summary;
        RefreshMeasurementCommandState();
    }

    // Start 可用的条件：有协调器、不在忙碌中、且确实有已连接的采集源。
    // 未连接时按 Start 只会得到一堆「未启动」，不如直接置灰（§6.2 / §11.7）。
    private bool CanStartMeasurement()
        => _measurement is { IsBusy: false } && IsConnected;

    /// <summary>全局停止采集（总 spec §6.3，两阶段）。</summary>
    [RelayCommand(CanExecute = nameof(CanStopMeasurement))]
    private async Task StopMeasurementAsync()
    {
        if (_measurement is null) return;
        // owner 取主窗口：VM 层不持有 Window 引用，用既有的一处
        // Application.Current 访问点即可（本类已有同款用法：ApplyWindowLayout 等处）。
        var report = await _measurement.StopAsync(
            System.Windows.Application.Current?.MainWindow, CancellationToken.None);
        _lastStopReport = report;
        StatusMessage = report.Summary;
        RefreshMeasurementCommandState();
    }

    private bool CanStopMeasurement()
        => _measurement is { IsBusy: false, HasActiveParticipant: true };

    private void RefreshMeasurementCommandState()
    {
        StartMeasurementCommand.NotifyCanExecuteChanged();
        StopMeasurementCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(MeasurementStatusText));
    }

    private void AttachMeasurement(GlobalMeasurementCoordinator? coordinator)
    {
        _measurement = coordinator;
        if (coordinator is null) return;
        coordinator.StateChanged += (_, _) => RefreshMeasurementCommandState();
        // 忙碌翻转（Start/Stop 开始/结束）与状态变化无关，必须单独订阅。
        coordinator.BusyChanged += (_, _) => RefreshMeasurementCommandState();
        // 在跑的任务列表变了但宏观状态没变（例如 Running 中多启一个周期发送）时，
        // StateChanged 不会发——顶部文案会停在旧的任务列表上。
        coordinator.ParticipantsChanged += (_, _) => RefreshMeasurementCommandState();
        RefreshMeasurementCommandState();
    }
}
