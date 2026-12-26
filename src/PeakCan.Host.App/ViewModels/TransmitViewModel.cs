using System.Collections.ObjectModel;
using System.IO;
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
    [ObservableProperty] private bool _isEditorMaximized;

    public string EditorMaximizeLabel => IsEditorMaximized ? "还原布局" : "编辑区占满";

    partial void OnIsEditorMaximizedChanged(bool value)
        => OnPropertyChanged(nameof(EditorMaximizeLabel));

    public bool IsBusy => IsRunning || IsCyclicRunning;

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

        // 配置库读不了（占用/无权限/损坏）不能让构造失败——那会让整个 AppShell 起不来。
        // 失败按损坏上报到状态栏，列表仍可正常使用。
        try
        {
            var configs = _library.LoadOrMigrate(out var report);
            foreach (var config in configs) Configs.Add(config);
            if (report.Warnings.Count > 0)
                Status = report.Warnings[0];
            else if (report.Skipped > 0)
                Status = $"迁移完成：{report.Imported} 条，跳过 {report.Skipped} 条";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or System.Text.Json.JsonException or InvalidOperationException)
        {
            Status = $"发送配置库无法读取，已忽略：{ex.Message}";
            _logger.LogError(ex, "Transmit library load failed");
        }

        // 行集合与行属性的变化要驱动命令可用性与 DBC 信号重建。
        Rows.CollectionChanged += OnRowsCollectionChanged;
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

    private void OnRowsCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        foreach (var row in e.OldItems?.OfType<TransmitRow>() ?? [])
            row.PropertyChanged -= OnRowPropertyChanged;
        foreach (var row in e.NewItems?.OfType<TransmitRow>() ?? [])
            row.PropertyChanged += OnRowPropertyChanged;
        NotifyCommands();
    }

    private void OnRowPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender is not TransmitRow row) return;

        // 周期决定「开始周期」是否可用；结构字段变化也要让命令重新求值。
        if (e.PropertyName is nameof(TransmitRow.PeriodMs)
            or nameof(TransmitRow.Kind)
            or nameof(TransmitRow.Channel))
        {
            NotifyCommands();
        }

        if (e.PropertyName == nameof(TransmitRow.DbcMessageName))
            RebindDbcMessage(row);
    }

    /// <summary>选中 DBC 消息后按 DBC 定义重建信号行（spec §6.3）。</summary>
    private void RebindDbcMessage(TransmitRow row)
    {
        if (row.Kind != TransmitRowKind.Dbc) return;
        var message = AvailableDbcMessages
            .FirstOrDefault(m => string.Equals(m.Name, row.DbcMessageName, StringComparison.Ordinal));
        if (message is null) return;
        if (row.SignalValues.Count == message.Signals.Count
            && row.SignalValues.Select(s => s.Name)
                .SequenceEqual(message.Signals.Select(s => s.Name), StringComparer.Ordinal))
        {
            return; // 已是这份消息的信号表，避免把用户填的值清掉
        }
        row.SetDbcMessage(message);
    }

    partial void OnSelectedRowChanged(TransmitRow? value)
    {
        // 没选中行时详情面板隐藏，若仍停在“编辑区占满”用户会看不到还原入口。
        if (value is null && IsEditorMaximized) IsEditorMaximized = false;
        NotifyCommands();
    }

    // 没有选中配置时「加载/删除」不可用；名称为空时「保存」不可用——避免点了没反应。
    partial void OnSelectedConfigChanged(SavedTransmitConfig? value) => NotifyCommands();

    partial void OnSaveNameTextChanged(string value) => NotifyCommands();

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
        Rows.CollectionChanged -= OnRowsCollectionChanged;
        foreach (var row in Rows) row.PropertyChanged -= OnRowPropertyChanged;
        _executor.RowCompleted -= OnRowCompleted;
        _executor.BusyStateChanged -= OnBusyStateChanged;
        _dbc.DbcLoaded -= OnDbcLoaded;
        _executor.Dispose();
    }
}
