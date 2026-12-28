using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.Host.Core.Devices;
using PeakCan.Host.App.ViewModels;
using Xunit;
using PeakCan.Host.Core;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// P1-2: pins <see cref="ConnectionSettingsViewModel"/> behaviors:
/// <list type="number">
/// <item>ctor populates devices from providers and selects the first;</item>
/// <item>device change drives channels + FD bitrate list + RateLabel;</item>
/// <item>toggling FD switches the bitrate list between data-phase and classic;</item>
/// <item>ApplyAndConnect writes the selection to the sink (channel matched by handle);</item>
/// <item>no handle match → sink receives null channel (Connect still fires).</item>
/// </list>
/// </summary>
public sealed class ConnectionSettingsViewModelTests
{
    private static readonly BaudRate[] ClassicRates =
        { BaudRate.Can125kbps, BaudRate.Can250kbps, BaudRate.Can500kbps, BaudRate.Can1Mbps };
    private static readonly BaudRate[] FdRates =
        { BaudRate.CanFd1Mbps, BaudRate.CanFd2Mbps, BaudRate.CanFd5Mbps };

    private static DeviceDescriptor FakeDevice() => new(
        Id: "test-box",
        DisplayName: "测试 CAN 盒",
        Channels: new[] { new ChannelDescriptor(0x51, "CH0"), new ChannelDescriptor(0x52, "CH1") },
        BaudRates: ClassicRates,
        SupportsFd: true,
        FdBaudRates: FdRates,
        DefaultHandle: 0x51,
        DefaultBaudRate: BaudRate.Can500kbps);

    private sealed class FakeProvider : ICanDeviceProvider
    {
        private readonly DeviceDescriptor _device;
        public FakeProvider(DeviceDescriptor device) => _device = device;
        public IReadOnlyList<DeviceDescriptor> EnumerateDevices() => new[] { _device };
    }

    private static ConnectionSettingsViewModel NewVm(IConnectSettingsSink sink) =>
        new(new ICanDeviceProvider[] { new FakeProvider(FakeDevice()) }, sink,
            NullLogger<ConnectionSettingsViewModel>.Instance);

    [Fact]
    public void Ctor_PopulatesDevices_SelectsFirst_AndDrivesFieldsFromDescriptor()
    {
        // Arrange
        var sink = Substitute.For<IConnectSettingsSink>();
        sink.AvailableChannels.Returns(Array.Empty<ChannelInfo>());

        // Act
        var vm = NewVm(sink);

        // Assert
        vm.Devices.Should().HaveCount(1);
        vm.SelectedDevice.Should().NotBeNull();
        vm.Channels.Should().HaveCount(2);
        vm.SelectedChannel.Should().BeSameAs(vm.Channels[0]);
        vm.IsFd.Should().BeTrue("device supports FD → default on");
        vm.AvailableBaudRates.Should().Equal(FdRates);
        vm.SelectedBaudRate.Should().Be(FdRates[0]);
        vm.RateLabel.Should().Be("数据段速率");
        sink.Received(1).ProbeChannels();
    }

    [Fact]
    public void Ctor_SelectsFirstDeviceWithChannels_WhenLeadingDeviceHasNone()
    {
        var sink = Substitute.For<IConnectSettingsSink>();
        sink.AvailableChannels.Returns(Array.Empty<ChannelInfo>());
        var empty = FakeDevice() with
        {
            Id = "peak-usb-fd",
            Channels = Array.Empty<ChannelDescriptor>(),
            DefaultHandle = 0,
        };
        var present = FakeDevice() with { Id = "zlg-usbcan-fd" };

        var vm = new ConnectionSettingsViewModel(
            new ICanDeviceProvider[] { new FakeProvider(empty), new FakeProvider(present) },
            sink,
            NullLogger<ConnectionSettingsViewModel>.Instance);

        vm.SelectedDevice!.Id.Should().Be("zlg-usbcan-fd",
            "the user has a ZLG box plugged in; selecting an absent PEAK entry " +
            "initializes the PEAK driver and blocks ZLG");
    }

    [Fact]
    public void ChannelHint_IsNull_WhenChannelsExist()
    {
        var sink = Substitute.For<IConnectSettingsSink>();
        sink.AvailableChannels.Returns(Array.Empty<ChannelInfo>());

        var vm = NewVm(sink);

        vm.ChannelHint.Should().BeNull();
    }

    [Fact]
    public void Ctor_PrefillsSelectionFromSink_WhenCurrentChannelMatchesDevice()
    {
        // 重新打开弹窗改配置时，必须回显「现在选/连的是哪套」，而不是设备枚举的默认第一项。
        var sink = Substitute.For<IConnectSettingsSink>();
        sink.AvailableChannels.Returns(new[]
        {
            new ChannelInfo(0x51, "CH0"),
            new ChannelInfo(0x52, "CH1"),
        });
        sink.SelectedChannel.Returns(new ChannelInfo(0x52, "CH1"));
        sink.SelectedBaudRate.Returns(FdRates[1]);
        sink.IsFd.Returns(true);

        var vm = NewVm(sink);

        vm.SelectedChannel!.Handle.Should().Be(0x52);
        vm.SelectedBaudRate.Should().Be(FdRates[1]);
        vm.IsFd.Should().BeTrue();
    }

    [Fact]
    public void Ctor_PrefillsClassicSelection_FromSink()
    {
        var sink = Substitute.For<IConnectSettingsSink>();
        sink.AvailableChannels.Returns(new[] { new ChannelInfo(0x51, "CH0") });
        sink.SelectedChannel.Returns(new ChannelInfo(0x51, "CH0"));
        sink.SelectedBaudRate.Returns(BaudRate.Can500kbps);
        sink.IsFd.Returns(false);

        var vm = NewVm(sink);

        vm.IsFd.Should().BeFalse();
        vm.SelectedChannel!.Handle.Should().Be(0x51);
        vm.SelectedBaudRate.Should().Be(BaudRate.Can500kbps);
    }

    [Fact]
    public void Ctor_PrefillsAllCurrentConnections_IncludingClassic500k()
    {
        var sink = Substitute.For<IConnectSettingsSink>();
        sink.AvailableChannels.Returns(new[]
        {
            new ChannelInfo(0x51, "CH0"),
            new ChannelInfo(0x52, "CH1"),
        });
        sink.CurrentConnections.Returns(new[]
        {
            new ConnectionConfig(new ChannelInfo(0x51, "CH0"), BaudRate.Can500kbps, false),
            new ConnectionConfig(new ChannelInfo(0x52, "CH1"), FdRates[1], true),
        });

        var vm = NewVm(sink);

        vm.SelectedChannel!.Handle.Should().Be(0x51);
        vm.IsFd.Should().BeFalse();
        vm.SelectedBaudRate.Should().Be(BaudRate.Can500kbps);
        vm.ExtraRows.Should().ContainSingle();
        vm.ExtraRows[0].SelectedChannel!.Handle.Should().Be(0x52);
        vm.ExtraRows[0].IsFd.Should().BeTrue();
        vm.ExtraRows[0].SelectedBaudRate.Should().Be(FdRates[1]);
    }

    [Fact]
    public void Ctor_ExposesConnectedState_FromSink()
    {
        var sink = Substitute.For<IConnectSettingsSink>();
        sink.AvailableChannels.Returns(new[] { new ChannelInfo(0x51, "CH0") });
        sink.IsConnected.Returns(true);

        var vm = NewVm(sink);

        vm.IsConnected.Should().BeTrue(
            "弹窗需要提示当前已有连接、点「应用并连接」会先断开再重连");
    }

    [Fact]
    public void ChannelHint_PromptsDriverAndBitness_WhenNoChannels()
    {
        var sink = Substitute.For<IConnectSettingsSink>();
        sink.AvailableChannels.Returns(Array.Empty<ChannelInfo>());
        var device = FakeDevice() with { Channels = Array.Empty<ChannelDescriptor>() };
        var vm = new ConnectionSettingsViewModel(
            new ICanDeviceProvider[] { new FakeProvider(device) },
            sink,
            NullLogger<ConnectionSettingsViewModel>.Instance);

        vm.Channels.Should().BeEmpty();
        vm.ChannelHint.Should().Contain("32 位").And.Contain("驱动");
    }

    [Fact]
    public void ToggleIsFd_SwitchesBaudRateList_AndRateLabel()
    {
        // Arrange
        var sink = Substitute.For<IConnectSettingsSink>();
        sink.AvailableChannels.Returns(Array.Empty<ChannelInfo>());
        var vm = NewVm(sink);

        // Act
        vm.IsFd = false;

        // Assert — classic list + label flip.
        vm.AvailableBaudRates.Should().Equal(ClassicRates);
        vm.RateLabel.Should().Be("波特率");

        // Act — back to FD.
        vm.IsFd = true;
        vm.AvailableBaudRates.Should().Equal(FdRates);
    }

    [Fact]
    public void SelectOtherDevice_ReloadsChannels_FromDescriptor()
    {
        // Arrange
        var sink = Substitute.For<IConnectSettingsSink>();
        sink.AvailableChannels.Returns(Array.Empty<ChannelInfo>());
        var vm = NewVm(sink);
        var other = new DeviceDescriptor(
            "box2", "第二个盒子", new[] { new ChannelDescriptor(0x61, "A") },
            ClassicRates, false, Array.Empty<BaudRate>(), 0x61, BaudRate.Can500kbps);

        // Act
        vm.SelectedDevice = other;

        // Assert
        vm.Channels.Should().HaveCount(1);
        vm.SelectedChannel!.Handle.Should().Be(0x61);
        vm.IsFd.Should().BeFalse("box2 does not support FD");
        vm.AvailableBaudRates.Should().Equal(ClassicRates);
    }

    [Fact]
    public async Task ApplyAndConnect_MatchesChannelByHandle_WritesToSink_AndConnects()
    {
        // Arrange
        var sink = Substitute.For<IConnectSettingsSink>();
        sink.AvailableChannels.Returns(new[]
        {
            new ChannelInfo(0x51, "CH0"),
            new ChannelInfo(0x52, "CH1"),
        });
        sink.ApplyAndConnectAsync(Arg.Any<IReadOnlyList<ConnectionConfig>>()).Returns((string?)null);
        var vm = NewVm(sink);
        vm.SelectedChannel = vm.Channels[1]; // CH1 → handle 0x52
        vm.SelectedBaudRate = FdRates[1];
        vm.IsFd = true;

        // Act
        await vm.ApplyAndConnectCommand.ExecuteAsync(null);

        // Assert — T4: ApplyAndConnect now calls ApplyConnections (list form).
        // The DIM default ApplyConnection forwards to it; single-group path
        // yields a 1-element list, behaviorally equivalent to the pre-T4 call.
        await sink.Received(1).ApplyAndConnectAsync(
            Arg.Is<IReadOnlyList<ConnectionConfig>>(list =>
                list.Count == 1 && list[0].Channel != null && list[0].Channel!.Handle == 0x52 && list[0].IsFd));
    }

    [Fact]
    public async Task ApplyAndConnect_NoHandleMatch_ShowsError_DoesNotConnect()
    {
        // Arrange — shell has no channels (nothing matched the picker).
        var sink = Substitute.For<IConnectSettingsSink>();
        sink.AvailableChannels.Returns(Array.Empty<ChannelInfo>());
        var vm = NewVm(sink);

        // Act
        await vm.ApplyAndConnectCommand.ExecuteAsync(null);

        // Assert — 句柄匹配不到时不再静默把 null 组交给 shell 跳过，而是在弹窗内说明原因。
        vm.ErrorMessage.Should().NotBeNullOrEmpty();
        await sink.DidNotReceive().ApplyAndConnectAsync(Arg.Any<IReadOnlyList<ConnectionConfig>>());
    }

    [Fact]
    public async Task ApplyAndConnect_Success_RaisesConnected_AndClearsError()
    {
        // Arrange
        var sink = Substitute.For<IConnectSettingsSink>();
        sink.AvailableChannels.Returns(new[] { new ChannelInfo(0x51, "CH0") });
        sink.ApplyAndConnectAsync(Arg.Any<IReadOnlyList<ConnectionConfig>>()).Returns((string?)null);
        var vm = NewVm(sink);
        vm.ErrorMessage = "上一次失败";
        var connected = 0;
        vm.Connected += (_, _) => connected++;

        // Act
        await vm.ApplyAndConnectCommand.ExecuteAsync(null);

        // Assert
        vm.ErrorMessage.Should().BeNull();
        connected.Should().Be(1);
    }

    [Fact]
    public async Task ApplyAndConnect_ConnectFails_ShowsError_AndDoesNotRaiseConnected()
    {
        // Arrange
        var sink = Substitute.For<IConnectSettingsSink>();
        sink.AvailableChannels.Returns(new[] { new ChannelInfo(0x51, "CH0") });
        sink.ApplyAndConnectAsync(Arg.Any<IReadOnlyList<ConnectionConfig>>())
            .Returns("通道 CH0 连接失败: HardwareNotAvailable 被占用");
        var vm = NewVm(sink);
        var connected = 0;
        vm.Connected += (_, _) => connected++;

        // Act
        await vm.ApplyAndConnectCommand.ExecuteAsync(null);

        // Assert
        vm.ErrorMessage.Should().Contain("连接失败");
        connected.Should().Be(0);
    }

    // ── Task 4: 多通道弹窗 UI（A-2）──────────

    [Fact]
    public void AddChannel_IncrementsRows_RemoveChannel_Decrements()
    {
        var sink = Substitute.For<IConnectSettingsSink>();
        sink.AvailableChannels.Returns(new[] { new ChannelInfo(0x51, "CH0") });
        var vm = NewVm(sink);

        vm.ExtraRows.Should().BeEmpty();
        vm.AddChannelCommand.Execute(null);
        vm.ExtraRows.Should().HaveCount(1);
        vm.AddChannelCommand.Execute(null);
        vm.ExtraRows.Should().HaveCount(2);

        var first = vm.ExtraRows[0];
        vm.RemoveChannelCommand.Execute(first);
        vm.ExtraRows.Should().HaveCount(1);
        vm.ExtraRows.Should().NotContain(first);
    }

    [Fact]
    public async Task ApplyAndConnect_MultipleRows_CollectsAllConfigs_ToSink()
    {
        // 首组（VM 单组字段）+ 1 额外行 → ApplyConnections 收到 2 个 config。
        var sink = Substitute.For<IConnectSettingsSink>();
        sink.AvailableChannels.Returns(new[]
        {
            new ChannelInfo(0x51, "CH0"),
            new ChannelInfo(0x52, "CH1"),
        });
        sink.ApplyAndConnectAsync(Arg.Any<IReadOnlyList<ConnectionConfig>>()).Returns((string?)null);
        var vm = NewVm(sink);
        // 首组：CH1 (0x52)
        vm.SelectedChannel = vm.Channels[1];

        // 额外行 1
        vm.AddChannelCommand.Execute(null);
        var row = vm.ExtraRows[0];
        row.SelectedChannel = row.Channels[0]; // CH0 → 0x51

        await vm.ApplyAndConnectCommand.ExecuteAsync(null);

        await sink.Received(1).ApplyAndConnectAsync(
            Arg.Is<IReadOnlyList<ConnectionConfig>>(list =>
                list.Count == 2
                && list.Any(c => c.Channel != null && c.Channel!.Handle == 0x52)
                && list.Any(c => c.Channel != null && c.Channel!.Handle == 0x51)));
    }
}
