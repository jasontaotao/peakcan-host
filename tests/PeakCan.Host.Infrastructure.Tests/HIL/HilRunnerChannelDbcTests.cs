using Microsoft.Extensions.DependencyInjection;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Contracts;
using PeakCan.Host.Infrastructure.Cli;
using PeakCan.Host.Infrastructure.HIL;
using Xunit;

namespace PeakCan.Host.Infrastructure.Tests.HIL;

public sealed class HilRunnerChannelDbcTests
{
    private const string Dbc = """
        VERSION "1.0";
        NS_ :
        BS_:
        BU_: ECU
        BO_ 256 TestMsg: 8 ECU
         SG_ TestSignal : 0|8@1+ (1,0) [0|255] "V"  ECU
        """;

    [Fact]
    public void ApplyDbcBindings_Uses_Override_Then_Suite_Then_Global_Per_Channel()
    {
        var root = Path.Combine(Path.GetTempPath(), $"dbc_bind_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var global = Path.Combine(root, "global.dbc");
        var suiteA = Path.Combine(root, "suite-a.dbc");
        var suiteB = Path.Combine(root, "suite-b.dbc");
        var overrideA = Path.Combine(root, "override-a.dbc");
        foreach (var path in new[] { global, suiteA, suiteB, overrideA })
            File.WriteAllText(path, Dbc);
        try
        {
            var suite = new TestSuite("S", [], [], [], new TestSuiteConfig(),
                Channels:
                [
                    new ChannelConfig("bus-a", "USB1", BaudRate.Can500kbps, false, DbcPath: suiteA),
                    new ChannelConfig("bus-b", "USB2", BaudRate.Can500kbps, false, DbcPath: suiteB),
                    new ChannelConfig("bus-c", "USB3", BaudRate.Can500kbps, false),
                ]);
            var request = new HilRunRequest(
                DbcPath: global,
                SuitePath: "s.json",
                Mode: HilMode.Hardware,
                HardwareChannels:
                [
                    new ChannelConfig("bus-a", "USB1", BaudRate.Can500kbps, false, DbcPath: overrideA),
                    new ChannelConfig("bus-b", "USB2", BaudRate.Can500kbps, false),
                    new ChannelConfig("bus-c", "USB3", BaudRate.Can500kbps, false),
                ]);

            var effective = HilRunnerService.ApplyDbcBindings(request, suite);

            Assert.Equal(overrideA, effective.HardwareChannels![0].DbcPath);
            Assert.Equal(suiteB, effective.HardwareChannels![1].DbcPath);
            Assert.Equal(global, effective.HardwareChannels![2].DbcPath);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ApplyDbcBindings_Drops_Unused_Global_Path_When_All_Channels_Are_Bound_Locally()
    {
        var suite = new TestSuite("S", [], [], [], new TestSuiteConfig(),
            Channels:
            [
                new ChannelConfig("bus-a", "USB1", BaudRate.Can500kbps, false, DbcPath: "suite-a.dbc"),
                new ChannelConfig("bus-b", "USB2", BaudRate.Can500kbps, false),
            ]);
        var request = new HilRunRequest(
            DbcPath: "missing-global.dbc",
            SuitePath: "s.json",
            Mode: HilMode.Hardware,
            HardwareChannels:
            [
                new ChannelConfig("bus-a", "USB1", BaudRate.Can500kbps, false, DbcPath: "override-a.dbc"),
                new ChannelConfig("bus-b", "USB2", BaudRate.Can500kbps, false, DbcPath: "override-b.dbc"),
            ]);

        var effective = HilRunnerService.ApplyDbcBindings(request, suite);

        Assert.Null(effective.DbcPath);
        Assert.Equal(Path.GetFullPath("override-a.dbc"), effective.HardwareChannels![0].DbcPath);
        Assert.Equal(Path.GetFullPath("override-b.dbc"), effective.HardwareChannels![1].DbcPath);
    }

    [Fact]
    public void HeadlessHost_Registers_Only_Channels_That_Resolved_A_Dbc()
    {
        var root = Path.Combine(Path.GetTempPath(), $"dbc_docs_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var dbc = Path.Combine(root, "one.dbc");
        File.WriteAllText(dbc, Dbc);
        try
        {
            var channels = new[]
            {
                new ChannelConfig("bus-a", "USB1", BaudRate.Can500kbps, false, DbcPath: dbc),
                new ChannelConfig("bus-b", "USB2", BaudRate.Can500kbps, false, DbcPath: null),
            };
            using var host = HeadlessHostBuilder.Build(new CliArgs(
                DbcPath: null,
                SuitePath: "s.json",
                HardwareChannels: channels));

            _ = host.Services.GetRequiredService<IAssertionContext>();
            var docs = host.Services.GetRequiredService<DbcRuntimeDocuments>();
            Assert.Null(docs.Global);
            Assert.Single(docs.PerChannel);
            Assert.Equal(new ChannelId(0x51), docs.PerChannel.Keys.Single());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
