using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Transmit;

namespace PeakCan.Host.App.ViewModels;

/// <summary>统一发送视图的 VM：命令接线与可观察状态；发送逻辑在 <see cref="TransmitExecutor"/>。</summary>
public sealed partial class TransmitViewModel : ObservableObject, IDisposable, Microsoft.Extensions.Hosting.IHostedService
{
    private readonly TransmitExecutor _executor;
    private readonly TransmitLibrary _library;
    private readonly DbcService _dbc;
    private readonly ILogger<TransmitViewModel> _logger;
    private readonly Func<long>? _getRejectedCount;
    private readonly DispatcherTimer _pollTimer;

    public ObservableCollection<TransmitRow> Rows { get; } = new();
    public ObservableCollection<Message> AvailableDbcMessages { get; } = new();
    public ObservableCollection<SavedTransmitConfig> Configs { get; } = new();

    [ObservableProperty] private TransmitRow? _selectedRow;
    [ObservableProperty] private ChannelId? _defaultChannelId;
    [ObservableProperty] private string _saveNameText = "";
    [ObservableProperty] private SavedTransmitConfig? _selectedConfig;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isCyclicRunning;
    [ObservableProperty] private long _rateLimitRejectedCount;

    public bool IsBusy => IsRunning || IsCyclicRunning;

    /// <summary>通道下拉框用 ushort 句柄；<see cref="ChannelId"/> 是只读 record struct，无法直接从绑定写回。</summary>
    public ushort? DefaultChannelHandle
    {
        get => DefaultChannelId?.Handle;
        set => DefaultChannelId = value is { } handle ? new ChannelId(handle) : null;
    }

    public System.Windows.Visibility RateLimitRejectedVisibility
        => RateLimitRejectedCount > 0
            ? System.Windows.Visibility.Visible
            : System.Windows.Visibility.Collapsed;

    public TransmitViewModel(
        TransmitExecutor executor, TransmitLibrary library, DbcService dbc,
        ILogger<TransmitViewModel> logger, Func<long>? rateLimitRejectedCountProvider = null)
    {
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _dbc = dbc ?? throw new ArgumentNullException(nameof(dbc));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _getRejectedCount = rateLimitRejectedCountProvider;

        _executor.RowCompleted += OnRowCompleted;
        _executor.BusyStateChanged += OnBusyStateChanged;
        _dbc.DbcLoaded += OnDbcLoaded;

        foreach (var message in _dbc.Current?.Messages ?? [])
            AvailableDbcMessages.Add(message);

        var configs = _library.LoadOrMigrate(out var report);
        foreach (var config in configs) Configs.Add(config);
        if (report.Skipped > 0 || report.Warnings.Count > 0)
            Status = $"迁移完成：{report.Imported} 条，跳过 {report.Skipped} 条";

        Rows.Add(NewRow());
        SelectedRow = Rows[0];

        // 限流拒绝计数由装饰器提供，没有推送机制——200ms 轮询一次足够。
        _pollTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(200),
        };
        _pollTimer.Tick += (_, _) => RateLimitRejectedCount =
            RateLimitStatus.Refresh(_getRejectedCount, RateLimitRejectedCount, _logger);
        _pollTimer.Start();
    }

    private TransmitRow NewRow() => new() { Channel = DefaultChannelId };

    partial void OnDefaultChannelIdChanged(ChannelId? value)
        => OnPropertyChanged(nameof(DefaultChannelHandle));

    partial void OnIsRunningChanged(bool value) => OnPropertyChanged(nameof(IsBusy));

    partial void OnIsCyclicRunningChanged(bool value) => OnPropertyChanged(nameof(IsBusy));

    partial void OnRateLimitRejectedCountChanged(long value)
        => OnPropertyChanged(nameof(RateLimitRejectedVisibility));

    private void OnBusyStateChanged(object? sender, EventArgs e)
    {
        ((Action)(() =>
        {
            IsRunning = _executor.IsRunning;
            IsCyclicRunning = _executor.IsCyclicRunning;
            NotifyCommands();
        })).RunOnUiPost();
    }

    private void OnRowCompleted(object? sender, TransmitRowResult e)
    {
        // executor 已封送到 UI；这里只刷新状态栏。
        Status = e.Ok
            ? $"已发送：{e.Row.DbcMessageName ?? e.Row.Kind.ToString()}"
            : $"失败：{e.Error}";
    }

    private void OnDbcLoaded(DbcDocument doc)
    {
        ((Action)(() =>
        {
            AvailableDbcMessages.Clear();
            foreach (var message in doc.Messages) AvailableDbcMessages.Add(message);
        })).RunOnUiPost();
    }

    public Task StopAllAndWaitAsync(CancellationToken ct) => _executor.StopAllAndWaitAsync(ct);

    /// <summary>宿主启动无动作：发送只在用户操作时开始。</summary>
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>宿主关闭：停掉周期发送并等在途帧收尾，避免进程退出时定时器仍在跑。</summary>
    public Task StopAsync(CancellationToken cancellationToken) => StopAllAndWaitAsync(cancellationToken);

    public void Dispose()
    {
        _pollTimer.Stop();
        _executor.RowCompleted -= OnRowCompleted;
        _executor.BusyStateChanged -= OnBusyStateChanged;
        _dbc.DbcLoaded -= OnDbcLoaded;
        _executor.Dispose();
    }
}
