using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PeakCan.HIL.Core;
using PeakCan.Host.Core.Devices;
using PeakCan.Host.Core;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// Task 4 (phase 2 A-2): one row in the multi-channel connection-settings list.
/// Self-contained: each row independently drives its own device → channel →
/// FD → baud-rate selection (mirroring the legacy single-group
/// <see cref="ConnectionSettingsViewModel"/> field logic). The primary
/// single-group fields remain on the dialog VM; additional rows use this class.
/// </summary>
public sealed partial class ChannelRow : ObservableObject
{
    private static readonly IReadOnlyList<BaudRate> EmptyBaudRates = Array.Empty<BaudRate>();
    private bool _isLoadingSelection;

    // Devices list is shared across rows (same hardware enumeration); each row
    // picks one. Read-only reference from the parent VM.
    public IReadOnlyList<DeviceDescriptor> Devices { get; }

    public ChannelRow(IReadOnlyList<DeviceDescriptor> devices)
    {
        Devices = devices ?? Array.Empty<DeviceDescriptor>();
        _selectedDevice = Devices.FirstOrDefault(d => d.Channels.Count > 0)
            ?? (Devices.Count > 0 ? Devices[0] : null);
        // Mirror the legacy VM ctor: first device selected → drive channels/FD.
        if (_selectedDevice is { } dev)
        {
            _channels = dev.Channels;
            if (_channels.Count > 0)
                _selectedChannel = _channels[0];
            _isFd = dev.SupportsFd;
            RefreshBaudRates();
        }
    }

    [ObservableProperty]
    private DeviceDescriptor? _selectedDevice;

    [ObservableProperty]
    private IReadOnlyList<ChannelDescriptor> _channels = Array.Empty<ChannelDescriptor>();

    [ObservableProperty]
    private ChannelDescriptor? _selectedChannel;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RateLabel))]
    private bool _isFd;

    [ObservableProperty]
    private IReadOnlyList<BaudRate> _availableBaudRates = EmptyBaudRates;

    [ObservableProperty]
    private BaudRate _selectedBaudRate;

    /// <summary>Label for the bitrate dropdown — "数据段速率" in FD mode.</summary>
    public string RateLabel => IsFd ? "数据段速率" : "波特率";

    partial void OnSelectedDeviceChanged(DeviceDescriptor? value)
    {
        if (value is null)
        {
            Channels = Array.Empty<ChannelDescriptor>();
            return;
        }
        Channels = value.Channels;
        if (Channels.Count > 0)
            SelectedChannel = Channels[0];
        if (_isLoadingSelection) return;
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
            SelectedBaudRate = list[0];
    }

    /// <summary>
    /// Resolve this row's selected channel to a <see cref="ChannelInfo"/> by
    /// matching the handle against the sink's AvailableChannels (null if no
    /// match — the shell's best-effort loop skips null-channel groups).
    /// </summary>
    public ChannelInfo? MatchChannel(IReadOnlyList<ChannelInfo> available)
        => available.FirstOrDefault(c => c.Handle == SelectedChannel?.Handle);

    /// <summary>回填一个已连接通道；设备或句柄已不在本次枚举结果中时返回 false。</summary>
    public bool TryLoadSelection(ConnectionConfig config)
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
}
