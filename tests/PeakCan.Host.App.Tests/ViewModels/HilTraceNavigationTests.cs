using System.Collections.ObjectModel;
using System.IO;
using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.Replay;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class HilTraceNavigationTests : IDisposable
{
    private const string Sample = "0.023456 02 100x 2 200A fd";
    internal const string DbcText = """
        VERSION ""
        NS_ :
        BS_:
        BU_: ECU

        BO_ 2147483904 ExtendedSpeed: 2 ECU
         SG_ Speed : 0|8@1+ (1,0) [0|255] "rpm" ECU
         SG_ State : 8|8@1+ (1,0) [0|255] "" ECU
        """;

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("peakcan-locate-");
    private readonly TraceSessionRegistry _registry = new(new TableauPalette(), NullLoggerFactory.Instance);
    private readonly DbcService _dbc = new(NullLogger<DbcService>.Instance);
    private string FileIn(string name) => Path.Combine(_folder.FullName, name);

    public void Dispose()
    {
        _registry.DisposeAllSources();
        _folder.Delete(true);
    }

    internal static TraceViewerViewModel Viewer(TraceSessionRegistry registry, DbcService dbc, string library)
    {
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        return new(session, registry, dbc, NullLogger<TraceViewerViewModel>.Instance,
            new TraceSessionLibrary(library, NullLogger<TraceSessionLibrary>.Instance));
    }

    internal static HilCaseLog WriteLog(string folder, string rows)
    {
        var path = Path.Combine(folder, "用例_0_20261219.asc");
        File.WriteAllText(path, "base hex  timestamps absolute\n" + rows + "\n");
        return new(Path.GetFileName(path), Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))),
            100000, new Dictionary<ushort, ushort> { [0x51] = 1, [0x52] = 2 });
    }

    private async Task<HilFailureReviewViewModel> ReviewAsync(HilCaseLog? log, Func<TraceViewerViewModel?> present)
    {
        File.WriteAllText(FileIn("suite.json"), "{}");
        File.WriteAllText(FileIn("a.dbc"), DbcText.Replace("Speed", "Other", StringComparison.Ordinal));
        File.WriteAllText(FileIn("b.dbc"), DbcText);
        var request = new HilRunRequest(FileIn("a.dbc"), FileIn("suite.json"), Mode: HilMode.Hardware,
            CaptureCaseLogs: true, HardwareChannels: [new ChannelConfig("bus-a", "USB1", null, true),
                new ChannelConfig("bus-b", "0x52", null, true, DbcPath: FileIn("b.dbc"))]);
        var record = new HilRunHistoryDto(DateTime.UtcNow, request.SuitePath, "Hardware", false, 1,
            0, 1, 0, 100, false, null, null, _folder.FullName);
        var detail = HilRunDetail.Capture(request, HilFailureReviewTests.RunResult(false),
            await HilReviewInputs.CaptureAsync(request, default),
            log is null ? null : new Dictionary<int, HilCaseLog> { [0] = log });
        HilRunHistoryStore Store() => new(NullLogger<HilRunHistoryStore>.Instance, FileIn("history.json"));
        record = Store().AppendWithDetail(record, detail);
        var review = new HilFailureReviewViewModel(record, Store().ReadDetail(record), null, null, null,
            new HilTraceNavigator(_registry, _dbc, present, () => false));
        review.LocateFrameCommand.CanExecute(null).Should().BeFalse();
        review.SelectedFrame = review.Selected!.Frames.Single();
        return review;
    }

    [Fact]
    public async Task History_to_full_trace_selects_the_exact_frame_and_plots_only_its_channel_and_format()
    {
        var rows = string.Join("\n", Enumerable.Range(0, 1040).Select(i => FormattableString.Invariant($"0.{i:D6} 01 123 1 01")));
        var otherPath = FileIn("other.asc");
        File.WriteAllText(otherPath, "0.000000 01 123 1 01");
        var original = await _registry.LoadAsync(otherPath);
        var log = WriteLog(_folder.FullName, rows + "\n0.023456 01 100x 2 200A fd\n0.023456 02 100 2 200A fd\n" +
            "0.023456 02 100x 2 200B fd\n0.023456 02 100x 2 200A\n" + Sample + "\n0.024000 02 100x 2 110B fd");
        using var viewer = Viewer(_registry, _dbc, FileIn("lib.tmtrace"));
        viewer.RawFrameFilterText = "0x777";
        viewer.RawFrameStartText = "10";
        viewer.IsGreenLineVisible = false;
        var review = await ReviewAsync(log, () => viewer);
        review.LocateFrameCommand.CanExecute(null).Should().BeTrue();
        await review.LocateFrameCommand.ExecuteAsync(null);

        review.TraceHint.Should().Contain("已定位");
        viewer.Sources.Should().HaveCount(2).And.Contain(original);
        var target = viewer.Sources.Single(s => s != original);
        viewer.MasterSourceId.Should().Be(target.SourceId);
        viewer.IsRawFramesExpanded.Should().BeTrue();
        viewer.RawFrameFilterText.Should().BeEmpty();
        viewer.RawFrameStartText.Should().BeEmpty();
        viewer.RawFramePageNumber.Should().Be(2);
        var row = viewer.RawFrameRows[viewer.SelectedRawFrameIndex];
        row.ChannelText.Should().Be("0x02");
        row.FormatText.Should().Be("EXT");
        row.DataHex.Should().Be("20 0A");
        row.MessageName.Should().Be("ExtendedSpeed");
        viewer.PickerChannel.Should().Be(new ChannelId(2));
        viewer.AnchorTimestampSeconds.Should().BeApproximately(0.023456, 1e-9);
        viewer.IsGreenLineVisible.Should().BeTrue();
        row.TimeText.Should().Be("0.023456");
        viewer.IsRawFrameDetailsVisible.Should().BeFalse();
        viewer.RawFrameSignals.Should().Equal("Speed", "State");
        viewer.RawFrameSignal = "State";
        viewer.PlotRawFrameSignalCommand.Execute(null);
        var curve = viewer.ChartViewModel.Series.Should().ContainSingle().Which;
        curve.SourceId.Should().Be(target.SourceId);
        curve.Channel.Should().Be(new ChannelId(2));
        viewer.WatchedSignals.Single(w => !w.IsPlaceholder).SignalName.Should().Be("State");
        viewer.PlotRawFrameSignalCommand.Execute(null);
        viewer.ChartViewModel.Series.Should().ContainSingle("再次查看同一信号应复用曲线");
        _dbc.Current.Should().BeNull();

        await review.LocateFrameCommand.ExecuteAsync(null);
        viewer.Sources.Should().HaveCount(2);
        File.AppendAllText(FileIn(log.FileName), "// changed");
        await review.LocateFrameCommand.ExecuteAsync(null);
        review.TraceHint.Should().Contain("不一致");
        viewer.Sources.Should().HaveCount(2);
        viewer.ChartViewModel.Series.Should().ContainSingle();
    }

    [Theory]
    [InlineData("changed", "不一致")]
    [InlineData("missing", "找不到")]
    [InlineData("duplicate", "唯一定位")]
    [InlineData("near", "未在")]
    [InlineData("collision", "多个端口")]
    [InlineData("traversal", "路径无效")]
    public async Task Invalid_evidence_never_opens_or_publishes_a_source(string scenario, string reason)
    {
        var log = WriteLog(_folder.FullName, scenario switch
        {
            "duplicate" => Sample + "\n" + Sample,
            "near" => "0.023457 02 100x 2 200A fd",
            _ => Sample
        });
        if (scenario == "changed") File.AppendAllText(FileIn(log.FileName), "// replacement");
        if (scenario == "missing") File.Delete(FileIn(log.FileName));
        if (scenario == "collision") log = log with { Channels = new Dictionary<ushort, ushort> { [1] = 2, [0x52] = 2 } };
        if (scenario == "traversal") log = log with { FileName = "../other.asc" };
        var opened = false;
        var review = await ReviewAsync(log, () => { opened = true; return null; });
        await review.LocateFrameCommand.ExecuteAsync(null);
        review.TraceHint.Should().Contain(reason);
        opened.Should().BeFalse();
        _registry.Sources.Should().BeEmpty();
    }

    [Fact]
    public async Task Changing_the_selection_while_opening_cancels_publication()
    {
        using var viewer = Viewer(_registry, _dbc, FileIn("lib.tmtrace"));
        HilFailureReviewViewModel? review = null;
        review = await ReviewAsync(WriteLog(_folder.FullName, Sample), () =>
        {
            review!.SelectedFrame = null;
            return viewer;
        });
        await review.LocateFrameCommand.ExecuteAsync(null);
        _registry.Sources.Should().BeEmpty();
        review.TraceHint.Should().Contain("选中一帧");
    }

    [Fact]
    public async Task Reopening_after_user_rebind_preserves_their_source_and_decodes_with_the_run_dbc()
    {
        using var viewer = Viewer(_registry, _dbc, FileIn("lib.tmtrace"));
        var review = await ReviewAsync(WriteLog(_folder.FullName, Sample), () => viewer);
        await review.LocateFrameCommand.ExecuteAsync(null);
        var previous = viewer.Sources.Single();
        previous.ChannelDbcs[2].Document.Should().NotBeNull();
        previous.ChannelDbcs.ShareDefault(2);
        await review.LocateFrameCommand.ExecuteAsync(null);
        previous.ChannelDbcs[2].Shared.Should().BeTrue();
        viewer.Sources.Should().HaveCount(2);
        viewer.MasterSourceId.Should().NotBe(previous.SourceId);
        viewer.RawFrameSignals.Should().Contain("Speed");
    }

    [Fact]
    public async Task Changed_dbc_does_not_fall_back_to_the_default_library()
    {
        using var viewer = Viewer(_registry, _dbc, FileIn("lib.tmtrace"));
        var review = await ReviewAsync(WriteLog(_folder.FullName, Sample), () => viewer);
        await _dbc.LoadAsync(FileIn("a.dbc"));
        File.AppendAllText(FileIn("b.dbc"), "\n");
        await review.LocateFrameCommand.ExecuteAsync(null);
        review.TraceHint.Should().Contain("仅显示原始帧");
        viewer.RawFrameRows.Single().MessageName.Should().Be("未绑定");
        viewer.RawFrameSignals.Should().BeEmpty();
        viewer.PlotRawFrameSignalCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task History_without_capture_metadata_has_no_jump_even_if_files_exist()
    {
        WriteLog(_folder.FullName, Sample);
        var review = await ReviewAsync(null, () => null);
        review.LocateFrameCommand.CanExecute(null).Should().BeFalse();
        review.TraceHint.Should().Contain("没有可核验");
    }
}
