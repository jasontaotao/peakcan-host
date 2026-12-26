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
    public void Migrate_Preserves_Message_Watch_Kind()
    {
        var dto = new TraceSessionBundleDto
        {
            WatchedSignals =
            [
                new BundleWatchedSignalDto
                {
                    CanIdHex = "0x100", MessageName = "MsgA", SignalName = "*",
                    Kind = "message", SourceId = null,
                },
            ],
        };

        var result = TraceBundleReferenceMigration.Migrate(
            dto, new Dictionary<string, string>(StringComparer.Ordinal));

        result.WatchedSignals.Single().Kind.Should()
            .Be("message", "迁移重建 DTO 时不得丢掉报文行身份");
    }

    [Fact]
    public void Keeps_Unmapped_Watch_SourceId_And_Warns_On_Missing_Map()
    {
        var dto = new TraceSessionBundleDto
        {
            Playback = new BundlePlaybackDto { MasterSourceId = "gone" },
            WatchedSignals =
            [
                new BundleWatchedSignalDto { CanIdHex = "0x100", SignalName = "RPM", SourceId = "gone" },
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
    public void GroupKey_DeclaredButUnmappedSourceId_KeepsKeyAndWarns()
    {
        var dto = new TraceSessionBundleDto
        {
            Sources = [new BundleSourceDto { SourceId = "bundle-g" }],
            Playback = new BundlePlaybackDto { MasterSourceId = "" },
            Groups = [new BundleGroupDto { Id = "g1", SignalKeys = ["0x100.RPM.bundle-g"] }],
        };

        var result = TraceBundleReferenceMigration.Migrate(
            dto, new Dictionary<string, string>(StringComparer.Ordinal));

        result.MasterSourceId.Should().BeNull();
        result.Groups.Single().SignalKeys.Should().Equal("0x100.RPM.bundle-g");
        result.Warnings.Should().Equal("BundleSourceIdNotMigrated:bundle-g");
    }

    [Fact]
    public void MissingMaster_WithNoWatchRows_WarnsAndReturnsNullMaster()
    {
        var dto = new TraceSessionBundleDto
        {
            Playback = new BundlePlaybackDto { MasterSourceId = "gone-master" },
        };

        var result = TraceBundleReferenceMigration.Migrate(
            dto, new Dictionary<string, string>(StringComparer.Ordinal));

        result.MasterSourceId.Should().BeNull("映射缺失不得猜");
        result.WatchedSignals.Should().BeEmpty();
        result.Warnings.Should().Equal("BundleSourceIdNotMigrated:gone-master");
    }

    [Fact]
    public void EmptyMasterAndEmptyWatchSourceId_MapToNull_WithoutWarnings()
    {
        var dto = new TraceSessionBundleDto
        {
            Playback = new BundlePlaybackDto { MasterSourceId = "" },
            WatchedSignals =
            [
                new BundleWatchedSignalDto { CanIdHex = "0x100", SignalName = "RPM", SourceId = "" },
            ],
        };

        var result = TraceBundleReferenceMigration.Migrate(
            dto, new Dictionary<string, string>(StringComparer.Ordinal));

        result.MasterSourceId.Should().BeNull();
        result.WatchedSignals.Single().SourceId.Should().BeNull();
        result.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void DuplicateMissingReference_IsWarnedOnce_InFirstOccurrenceOrder()
    {
        var dto = new TraceSessionBundleDto
        {
            Sources = [new BundleSourceDto { SourceId = "gone" }],
            Playback = new BundlePlaybackDto { MasterSourceId = "gone" },
            WatchedSignals =
            [
                new BundleWatchedSignalDto { CanIdHex = "0x100", SignalName = "RPM", SourceId = "gone" },
                new BundleWatchedSignalDto { CanIdHex = "0x101", SignalName = "Temp", SourceId = "also-gone" },
            ],
            Groups = [new BundleGroupDto { Id = "g1", SignalKeys = ["0x100.RPM.gone"] }],
        };

        var result = TraceBundleReferenceMigration.Migrate(
            dto, new Dictionary<string, string>(StringComparer.Ordinal));

        result.Warnings.Should().Equal(
            "BundleSourceIdNotMigrated:gone",
            "BundleSourceIdNotMigrated:also-gone");
    }

    [Fact]
    public void Does_Not_Mutate_Input_Dto()
    {
        var dto = new TraceSessionBundleDto
        {
            Playback = new BundlePlaybackDto { MasterSourceId = "bundle-master" },
            WatchedSignals =
            [
                new BundleWatchedSignalDto { CanIdHex = "0x100", SignalName = "RPM", SourceId = "bundle-master" },
            ],
            Groups = [new BundleGroupDto { Id = "g1", SignalKeys = ["0x100.RPM.bundle-master"] }],
        };

        var result = TraceBundleReferenceMigration.Migrate(
            dto, new Dictionary<string, string>(StringComparer.Ordinal) { ["bundle-master"] = "runtime-master" });

        dto.Playback!.MasterSourceId.Should().Be("bundle-master");
        dto.WatchedSignals[0].SourceId.Should().Be("bundle-master");
        dto.Groups.Single().SignalKeys.Should().Equal("0x100.RPM.bundle-master");
        result.WatchedSignals[0].SourceId.Should().Be("runtime-master", "迁移结果在新对象上");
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

    [Fact]
    public void Migrate_Preserves_Watch_Channel()
    {
        var dto = new TraceSessionBundleDto
        {
            WatchedSignals =
            [
                new BundleWatchedSignalDto { CanIdHex = "0x100", SignalName = "RPM", Channel = 0x51 },
            ],
        };

        var result = TraceBundleReferenceMigration.Migrate(
            dto, new Dictionary<string, string>(StringComparer.Ordinal));

        result.WatchedSignals.Single().Channel.Should().Be(0x51,
            "迁移重建 DTO 时不得丢掉通道");
    }

    [Fact]
    public void Migrate_Preserves_Watch_FrameFormat()
    {
        var dto = new TraceSessionBundleDto
        {
            WatchedSignals =
            [
                new BundleWatchedSignalDto
                {
                    CanIdHex = "0x100", SignalName = "RPM", IsExtended = true,
                },
            ],
        };

        var result = TraceBundleReferenceMigration.Migrate(
            dto, new Dictionary<string, string>(StringComparer.Ordinal));

        result.WatchedSignals.Single().IsExtended.Should().BeTrue(
            "迁移重建 DTO 时不得丢掉帧格式身份");
    }
}
