using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.Core.DataSources;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Resources;
using PeakCan.Host.Core.Services;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class ReplaySliceTests
{
    [Fact]
    public void ReplaySlice_OpenAsc_RegistersResourceAndPublishesSource()
    {
        var registry = new DataSourceRegistry();
        var resources = new ProjectResources();
        using var tx = resources.BeginTransaction();
        var res = tx.Stage(ResourceKind.Log, "log:asc", "a.asc", "sha256:fp",
            persistedKind: "Asc");
        tx.Commit();

        var first = registry.Publish("replay", DataSourceKind.Replay,
            resourceId: res.Id, channelHandle: null, parseConfigFingerprint: "dbc:fp", epoch: 0);
        var second = registry.Publish("replay", DataSourceKind.Replay,
            resourceId: res.Id, channelHandle: null, parseConfigFingerprint: "dbc:fp", epoch: 0);

        first.ResourceId.Should().Be("log:asc");
        first.Key.Revision.Should().Be(1);
        second.Key.Revision.Should().Be(2);
    }

    [Fact]
    public void ReplaySlice_ReloadSamePath_OldEvidenceBecomesStale()
    {
        var registry = new DataSourceRegistry();
        var first = registry.Publish("replay", DataSourceKind.Replay, "log:asc", null, "dbc:fp", 0);
        var evidence = new EvidenceRef("replay", 0x51, 1_000, "replay")
        {
            SourceRevision = first.Key.Revision,
        };
        registry.Publish("replay", DataSourceKind.Replay, "log:asc", null, "dbc:fp", 0);

        var oldKey = new DataSourceKey(evidence.SourceId, evidence.SourceRevision);
        registry.IsCurrent(oldKey).Should().BeFalse("旧证据必须判定失效");
        registry.TryResolve(oldKey, out _).Should().BeFalse("旧证据不得解析到新版本");
    }

    [Fact]
    public void ReplayViewModel_TryLocateFrame_RequiresExactIdentity()
    {
        var service = Substitute.For<IReplayService>();
        var frames = new[]
        {
            new ReplayFrame(1.5, 0x100, 1, new byte[] { 0x01 }, FrameFlags.None, false, 0x51),
        };
        service.Frames.Returns(frames);
        service.CanIdFilter.Returns((IReadOnlySet<uint>?)null);
        service.StartTimestamp.Returns((double?)null);
        service.EndTimestamp.Returns((double?)null);
        service.ActiveLoopRegion.Returns(((double Start, double End)?)null);
        var library = new TraceSessionLibrary(
            Path.Combine(Path.GetTempPath(), $"tmtrace-slice-{Guid.NewGuid():N}.tmtrace"),
            NullLogger<TraceSessionLibrary>.Instance);
        var recent = new RecentSessionsService(
            NullLogger<RecentSessionsService>.Instance,
            Path.Combine(Path.GetTempPath(), $"recent-slice-{Guid.NewGuid():N}.json"));
        var vm = new ReplayViewModel(
            service,
            Substitute.For<IFileDialogService>(),
            Substitute.For<IAscContentHasher>(),
            Substitute.For<IAscLocator>(),
            library,
            recent);
        vm.IsLoaded = true;

        vm.TryLocateFrame(0x51, isExtended: false, frameIdRaw: 0x100, timestampMicroseconds: 1_500_000)
            .Should().BeTrue();
        vm.CurrentTimestamp.Should().Be(1.5);
        vm.TryLocateFrame(0x52, isExtended: false, frameIdRaw: 0x100, timestampMicroseconds: 1_500_000)
            .Should().BeFalse("通道不匹配不得选中");
        vm.TryLocateFrame(0x51, isExtended: true, frameIdRaw: 0x100, timestampMicroseconds: 1_500_000)
            .Should().BeFalse("帧格式不匹配不得选中");
    }
}
