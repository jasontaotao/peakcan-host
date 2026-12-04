using FluentAssertions;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Workspace.Recovery;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class TraceBundleReferenceMigrationTests
{
    [Fact]
    public void Migrates_Master_Watch_And_Group_Keys_By_SourceId_Map()
    {
        var dto = new TraceSessionBundleDto
        {
            Playback = new BundlePlaybackDto { MasterSourceId = "bundle-master" },
            WatchedSignals =
            [
                new BundleWatchedSignalDto { CanIdHex = "0x100", SignalName = "RPM", SourceId = "bundle-master" },
                new BundleWatchedSignalDto { CanIdHex = "0x101", SignalName = "Temp", SourceId = "bundle-other" },
                new BundleWatchedSignalDto { CanIdHex = "0x102", SignalName = "All", SourceId = null },
            ],
            Groups =
            [
                new BundleGroupDto
                {
                    Id = "g1",
                    SignalKeys = ["0x100.RPM.bundle-master", "0x101.Temp.bundle-other", "0x102.All"],
                },
            ],
        };
        var map = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["bundle-master"] = "runtime-master",
            ["bundle-other"] = "runtime-other",
        };

        var result = TraceBundleReferenceMigration.Migrate(dto, map);

        result.MasterSourceId.Should().Be("runtime-master");
        result.WatchedSignals[0].SourceId.Should().Be("runtime-master");
        result.WatchedSignals[1].SourceId.Should().Be("runtime-other");
        result.WatchedSignals[2].SourceId.Should().BeNull("无 SourceId 的行表示跨源，不得臆造");
        result.Groups.Single().SignalKeys.Should().Equal(
            "0x100.RPM.runtime-master", "0x101.Temp.runtime-other", "0x102.All");
        result.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void Does_Not_Fall_Back_To_DisplayName_And_Warns_On_Missing_Map()
    {
        var dto = new TraceSessionBundleDto
        {
            Playback = new BundlePlaybackDto { MasterSourceId = "gone" },
            WatchedSignals =
            [
                new BundleWatchedSignalDto
                {
                    CanIdHex = "0x100", SignalName = "RPM", SourceId = "gone",
                    Alias = "same-name",
                },
            ],
            Groups = [new BundleGroupDto { Id = "g1", SignalKeys = ["0x100.RPM.gone"] }],
        };

        var result = TraceBundleReferenceMigration.Migrate(
            dto, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["other"] = "runtime-other",
            });

        result.MasterSourceId.Should().BeNull("映射缺失不得猜");
        result.WatchedSignals.Single().SourceId.Should().Be("gone", "原文保留以便下次重试");
        result.Groups.Single().SignalKeys.Should().Equal("0x100.RPM.gone");
        result.Warnings.Should().Contain("BundleSourceIdNotMigrated:gone");
    }

    [Fact]
    public void Builds_Series_Keys_Without_Stale_Runtime_Id()
    {
        var dto = new TraceSessionBundleDto
        {
            WatchedSignals =
            [
                new BundleWatchedSignalDto
                {
                    CanIdHex = "0x100", MessageName = "EngineData", SignalName = "RPM",
                    SourceId = "bundle-master",
                },
            ],
        };
        var result = TraceBundleReferenceMigration.Migrate(
            dto, new Dictionary<string, string>(StringComparer.Ordinal) { ["bundle-master"] = "runtime-master" });

        var row = result.WatchedSignals.Single();
        var signalKey = $"{row.CanIdHex}.{row.SignalName}.{row.SourceId}";
        var effective = PeakCan.Host.App.ViewModels.TraceChartSeries.BuildEffectiveKey(
            row.SourceId!, row.MessageName, signalKey);
        effective.Should().Be("runtime-master.EngineData|0x100.RPM.runtime-master");
        effective.Should().NotContain("bundle-master");
    }
}
