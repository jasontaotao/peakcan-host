using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.Host.Core.Devices;
using PeakCan.Host.Core;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// P1-2: what the connection-settings panel writes back to the shell.
/// Implemented by <see cref="AppShellViewModel"/> (which already owns the
/// channel/baud/FD state + Connect flow) — an interface so the panel VM is
/// unit-testable without constructing a real shell, and to avoid a DI
/// circular dependency (shell ⇄ panel VM).
/// <para>
/// Task 2 (phase 2 A-1): multi-channel list contract. <see cref="ApplyConnections"/>
/// takes a list of <see cref="ConnectionConfig"/> (one per CAN channel); the
/// legacy single-group <see cref="ApplyConnection"/> is kept as a default
/// interface method that forwards to the list form with a single element —
/// zero regression for existing single-channel callers/tests.
/// </para>
/// </summary>
public interface IConnectSettingsSink
{
    IReadOnlyList<ChannelInfo> AvailableChannels { get; }

    /// <summary>
    /// 当前 shell 的通道 / 波特率 / FD 选择（与工具栏绑定同源）。
    /// 弹窗打开时用它回显已连接（或已选中）的配置，避免默认值把当前连接掩盖掉。
    /// </summary>
    ChannelInfo? SelectedChannel { get; }
    BaudRate SelectedBaudRate { get; }
    bool IsFd { get; }

    /// <summary>当前是否有已连接的通道（弹窗据此提示重连语义）。</summary>
    bool IsConnected { get; }

    /// <summary>
    /// 当前真实处于连接状态的通道配置。弹窗重新打开时用它完整回显，
    /// 不能只依赖工具栏的首组选择，否则多通道中的追加行会丢失。
    /// </summary>
    IReadOnlyList<ConnectionConfig> CurrentConnections => Array.Empty<ConnectionConfig>();

    /// <summary>Ensure channels are enumerated (shell probes hardware on
    /// first use) so a channel chosen here can be matched to a handle.</summary>
    void ProbeChannels();

    /// <summary>
    /// 多通道列表形式（phase 2 A-1）。shell 逐组尽力式连接，失败该组跳过不阻塞其余。
    /// </summary>
    void ApplyConnections(IReadOnlyList<ConnectionConfig> configs);

    /// <summary>
    /// 旧单组形式（DIM 默认转发到 <see cref="ApplyConnections"/>，单元素）——
    /// 零回归：既有单通道调用方/测试行为不变。channel 可空（对齐旧契约）：
    /// 始终转发单元素列表（含 null Channel），让 sink 回写 SelectedChannel=null
    /// 旧行为；ConnectAsync 循环中 <c>cfg.Channel is null continue</c> 跳过。
    /// （review H2 fix：旧空列表转发使 ApplyConnections 的 Count>0 守卫不触发，
    /// SelectedChannel 不被置 null → 工具栏残留旧选择。）
    /// </summary>
    void ApplyConnection(ChannelInfo? channel, BaudRate baudRate, bool isFd)
        => ApplyConnections(new[] { new ConnectionConfig(channel, baudRate, isFd) });

    /// <summary>
    /// Trigger the shell's Connect flow and wait for it to finish.
    /// Returns null on success, otherwise a user-facing failure reason so the
    /// dialog can show it inline instead of silently doing nothing.
    /// </summary>
    Task<string?> ConnectAsync();

    /// <summary>
    /// 提交配置并连接。实现应把「需要时先断开」和状态回写作为一个事务：
    /// 用户取消断开或断开失败时，不得让界面显示尚未生效的新配置。
    /// </summary>
    async Task<string?> ApplyAndConnectAsync(IReadOnlyList<ConnectionConfig> configs)
    {
        ApplyConnections(configs);
        return await ConnectAsync().ConfigureAwait(true);
    }
}

/// <summary>
/// Task 2 (phase 2 A-1): one CAN channel's connection parameters.
/// <see cref="Channel"/> is nullable to align with the legacy
/// <see cref="IConnectSettingsSink.ApplyConnection"/> contract (null channel
/// means "skip this group" — the shell's best-effort loop ignores it).
/// </summary>
public sealed record ConnectionConfig(ChannelInfo? Channel, BaudRate BaudRate, bool IsFd);

/// <summary>
/// P1-2/D6: connection-settings panel view model. Fields are driven by the
/// selected <see cref="DeviceDescriptor"/> (from <see cref="ICanDeviceProvider"/>),
/// so a new CAN box needs no UI change. "应用并连接" writes the selection back
/// through <see cref="IConnectSettingsSink"/> and triggers Connect.
/// </summary>
public partial class ConnectionSettingsViewModel : ObservableObject
{
    private static readonly IReadOnlyList<BaudRate> EmptyBaudRates = Array.Empty<BaudRate>();

    private readonly IConnectSettingsSink _sink;
    private readonly ILogger<ConnectionSettingsViewModel> _logger;
    private bool _isLoadingSelection;

    public ConnectionSettingsViewModel(
        IEnumerable<ICanDeviceProvider> providers,
        IConnectSettingsSink sink,
        ILogger<ConnectionSettingsViewModel>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(providers);
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _logger = logger ?? NullLogger<ConnectionSettingsViewModel>.Instance;

        Devices = providers.SelectMany(p => p.EnumerateDevices()).ToList();
        // 默认选中真正有通道的设备。provider 顺序是 PEAK 在前，
        // 直接取第一项会让只插 ZLG 的用户默认落在空 PEAK 上。
        SelectedDevice = Devices.FirstOrDefault(d => d.Channels.Count > 0);
        if (SelectedDevice is null && Devices.Count > 0)
        {
            SelectedDevice = Devices[0];
        }
        // Ensure the shell can match the chosen channel handle to a real
        // channel (first open may not have probed yet).
        _sink.ProbeChannels();
        PrefillFromSink();
    }

    /// <summary>
    /// 用 shell 当前的选择回显弹窗：重新打开改配置时，用户要先看到「现在用的是哪套」。
    /// 当前通道在设备枚举里找不到（硬件已拔出/枚举结果变化）时保留默认选择。
    /// </summary>
    private void PrefillFromSink()
    {
        var connected = _sink.CurrentConnections;
        if (connected.Count > 0)
        {
            if (!TryLoadPrimary(connected[0])) return;
            foreach (var config in connected.Skip(1))
            {
                var row = new ChannelRow(Devices);
                if (row.TryLoadSelection(config)) ExtraRows.Add(row);
            }
            return;
        }

        if (_sink.SelectedChannel is not { } current) return;
        TryLoadPrimary(new ConnectionConfig(current, _sink.SelectedBaudRate, _sink.IsFd));
    }

    private bool TryLoadPrimary(ConnectionConfig config)
    {
        if (config.Channel is not { } current) return false;
        var device = Devices.FirstOrDefault(d => d.Channels.Any(c => c.Handle == current.Handle));
        var channel = device?.Channels.FirstOrDefault(c => c.Handle == current.Handle);
        if (device is null || channel is null) return false;

        _isLoadingSelection = true;
        try
        {
            SelectedDevice = device;
            IsFd = config.IsFd;
            SelectedChannel = channel;
            RefreshBaudRates();
            var baud = AvailableBaudRates.FirstOrDefault(r => r.Name == config.BaudRate.Name);
            if (baud.Name is not null) SelectedBaudRate = baud;
        }
        finally
        {
            _isLoadingSelection = false;
        }
        return true;
    }

    /// <summary>Label for the bitrate dropdown — "数据段速率" in FD mode
    /// (the list is FD data-phase rates), "波特率" otherwise.</summary>
    public string RateLabel => IsFd ? "数据段速率" : "波特率";

    [ObservableProperty]
    private IReadOnlyList<DeviceDescriptor> _devices = Array.Empty<DeviceDescriptor>();

    [ObservableProperty]
    private DeviceDescriptor? _selectedDevice;

    [ObservableProperty]
    private IReadOnlyList<ChannelDescriptor> _channels = Array.Empty<ChannelDescriptor>();

    [ObservableProperty]
    private ChannelDescriptor? _selectedChannel;

    /// <summary>上一次「应用并连接」的失败原因；成功或未尝试时为 null。</summary>
    [ObservableProperty]
    private string? _errorMessage;

    /// <summary>打开弹窗时 shell 是否已处于连接状态。</summary>
    public bool IsConnected => _sink.IsConnected;

    /// <summary>通道为空时的排查提示；有通道时为 null。</summary>
    public string? ChannelHint => Channels.Count == 0
        ? "未检测到通道。请确认设备已连接、ZLG/PEAK 驱动已安装，且程序以 32 位运行（zlgcan.dll 为 x86）。"
        : null;

    partial void OnChannelsChanged(IReadOnlyList<ChannelDescriptor> value)
        => OnPropertyChanged(nameof(ChannelHint));

    // Default true aligns with AppShellViewModel._isFd so an ApplyAndConnect
    // before any device-driven OnSelectedDeviceChanged (or for a device that
    // supports FD) does not silently flip the shell's FD mode to false.
    // OnSelectedDeviceChanged still overrides per device capability.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RateLabel))]
    private bool _isFd = true;

    [ObservableProperty]
    private IReadOnlyList<BaudRate> _availableBaudRates = EmptyBaudRates;

    [ObservableProperty]
    private BaudRate _selectedBaudRate;

    partial void OnSelectedDeviceChanged(DeviceDescriptor? value)
    {
        if (value is null)
        {
            Channels = Array.Empty<ChannelDescriptor>();
            return;
        }
        Channels = value.Channels;
        if (Channels.Count > 0)
        {
            SelectedChannel = Channels[0];
        }
        if (_isLoadingSelection) return;
        // Capability-driven: FD on by default when the device supports it.
        IsFd = value.SupportsFd;
        RefreshBaudRates();
    }

    partial void OnIsFdChanged(bool value)
    {
        if (!_isLoadingSelection) RefreshBaudRates();
    }

    private void RefreshBaudRates()
    {
        var list = IsFd
            ? (SelectedDevice?.FdBaudRates ?? EmptyBaudRates)
            : (SelectedDevice?.BaudRates ?? EmptyBaudRates);
        AvailableBaudRates = list;
        if (list.Count > 0 && !list.Contains(SelectedBaudRate))
        {
            SelectedBaudRate = list[0];
        }
    }

    /// <summary>
    /// Task 4 (phase 2 A-2): extra channel rows beyond the first (the first
    /// group is still the legacy single-group fields above, so existing
    /// single-channel callers/tests keep working). Each AddChannel appends a
    /// row; RemoveChannel drops one.
    /// </summary>
    public ObservableCollection<ChannelRow> ExtraRows { get; } = new();

    [RelayCommand]
    private void AddChannel()
    {
        // 新行复用同一设备枚举（多 CAN 盒混插时用户可改每行设备）。
        ExtraRows.Add(new ChannelRow(Devices));
    }

    [RelayCommand]
    private void RemoveChannel(ChannelRow? row)
    {
        if (row is not null)
            ExtraRows.Remove(row);
    }

    [RelayCommand]
    private async Task ApplyAndConnectAsync()
    {
        ErrorMessage = null;

        // Task 4: collect the first group (legacy single-group fields) + any
        // extra rows into a ConnectionConfig list → ApplyConnections. The
        // shell's best-effort loop connects each; legacy single-channel path
        // (no extra rows) yields a 1-element list, behaviorally equivalent to
        // the pre-T4 ApplyConnection call (DIM default forwards single→list).
        var available = _sink.AvailableChannels;
        var configs = new List<ConnectionConfig>
        {
            // 首组：既有单组字段
            new(available.FirstOrDefault(c => c.Handle == SelectedChannel?.Handle),
                SelectedBaudRate, IsFd),
        };
        // 额外行：各自匹配 handle
        foreach (var row in ExtraRows)
            configs.Add(new ConnectionConfig(row.MatchChannel(available), row.SelectedBaudRate, row.IsFd));

        if (SelectedChannel is null)
        {
            ErrorMessage = "请先选择设备与通道。";
            return;
        }

        // 匹配不到句柄的组会被 shell 静默跳过（ConnectAllAsync 里 null 组 continue），
        // 用户点完只会觉得「没反应」；这里必须说清是哪个通道不可用。
        if (configs.Any(c => c.Channel is null))
        {
            ErrorMessage = "所选通道未在当前可用通道中找到（可能已断开或被占用），请重新选择后再试。";
            return;
        }

        var error = await _sink.ApplyAndConnectAsync(configs);
        if (error is not null)
        {
            ErrorMessage = error;
            return;
        }
        Connected?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>连接成功后触发；模态窗口据此自行关闭。</summary>
    public event EventHandler? Connected;
}
