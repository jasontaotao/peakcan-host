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
    /// 活动实例 ID；null = 无活动视图。本类只把数据来源呈现在状态文字里，
    /// 不需要实例 ID 本身——保留参数是为了与宿主事件签名一一对应，
    /// 也方便后续按实例定位。
    /// </param>
    /// <param name="dataSource">
    /// 该实例的数据来源。<b>由调用方解析后传入</b>——<c>WorkspaceViewController</c> 属于
    /// <c>AppShell</c>（窗口），不在本 VM 的依赖里；VM 不得反向引用工作台宿主。
    /// </param>
    public void SetActiveViewInstance(string? instanceId, ViewDataSource? dataSource)
    {
        ActiveDataSource = dataSource;
        OnPropertyChanged(nameof(ActiveDataSource));
        OnPropertyChanged(nameof(MeasurementStatusText));
    }

    /// <summary>全局开始采集（总 spec §6.2）。</summary>
    [RelayCommand(CanExecute = nameof(CanStartMeasurement))]
    private async Task StartMeasurementAsync()
    {
        if (_measurement is null) return;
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
