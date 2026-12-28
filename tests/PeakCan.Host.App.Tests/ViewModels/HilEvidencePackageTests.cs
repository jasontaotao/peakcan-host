using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Analysis;
using PeakCan.Host.Infrastructure.HIL.Reporting;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class HilEvidencePackageTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("peakcan-evidence-");
    private readonly IFileDialogService _dialogs = Substitute.For<IFileDialogService>();
    private string Package => Path.Combine(_folder.FullName, "review.zip");
    private string Report => Path.Combine(_folder.FullName, "report.html");

    public HilEvidencePackageTests()
    {
        _dialogs.ShowSaveDialog(Arg.Any<string>(), ".zip", Arg.Any<string?>()).Returns(Package);
        _dialogs.ShowSaveDialog(Arg.Any<string>(), ".html", Arg.Any<string?>()).Returns(Report);
        _dialogs.ShowOpenDialog(Arg.Any<string>()).Returns(Package);
    }

    public void Dispose() => _folder.Delete(true);

    private HilViewModel EmptyHost() => new(Substitute.For<IHilRunnerService>(), NullLogger<HilViewModel>.Instance,
        _dialogs, Substitute.For<IHilAnalysisService>(), Substitute.For<IHilReportService>());

    private async Task ExportAsync(bool payloads = false)
    {
        using var fixture = new HilWaveComparisonTests();
        using var host = fixture.OpenReview(timings: HilWaveComparisonTests.Timings, dialogs: _dialogs);
        var review = host.Review!;
        review.SelectedFrame = review.Selected!.Frames.Single();
        await review.CompareWavesCommand.ExecuteAsync(null);
        review.WaveComparison!.NextDifferenceCommand.Execute(null);
        host.IncludeFrameData = payloads;
        await host.SaveEvidenceCommand.ExecuteAsync("zip");
        File.Exists(Package).Should().BeTrue(host.EvidenceStatus);
        host.IncludeFrameData.Should().BeFalse();
    }

    [Fact]
    public async Task Import_after_deleting_original_logs_restores_selection_and_recomputes_focused_interval()
    {
        await ExportAsync();
        using var host = EmptyHost();
        await host.OpenEvidenceCommand.ExecuteAsync(null);
        host.Review.Should().NotBeNull(host.EvidenceStatus);
        var review = host.Review!;
        review.IsOffline.Should().BeTrue();
        host.RunHistory.Should().BeEmpty();
        review.PreviousActual.Should().Be("100");
        review.Selected!.Location.Should().Contain("15 至 30 ms");
        host.SaveEvidenceCommand.CanExecute("zip").Should().BeFalse();
        review.SelectedFrame!.Hex.Should().Be("已隐藏");
        review.LocateFrameCommand.CanExecute(null).Should().BeFalse();
        var wave = review.WaveComparison!;
        wave.Chart!.Result.BaselineShiftUs.Should().Be(-3000);
        wave.Chart.Result.Differences.Should().HaveCount(2);
        wave.FocusText.Should().StartWith("1/2");
        wave.LocateSampleCommand.CanExecute("passed").Should().BeFalse();
        wave.NextDifferenceCommand.Execute(null);
        wave.FocusText.Should().StartWith("2/2");
        review.CloseWavesCommand.Execute(null);
        await review.CompareWavesCommand.ExecuteAsync(null);
        review.WaveComparison!.Chart.Should().NotBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_the_opted_in_export_contains_payloads_and_neither_leaks_log_paths(bool include)
    {
        await ExportAsync(include);
        using var zip = ZipFile.OpenRead(Package);
        zip.Entries.Select(x => x.FullName).Should().BeEquivalentTo("manifest.json", "evidence.json", "report.html");
        var json = ReadText(zip, "evidence.json");
        var html = ReadText(zip, "report.html");
        (json + html).Should().NotContain("peakcan-waves-").And.NotContain("motor.dbc").And.NotContain(".asc");
        json.Contains("20 0A", StringComparison.Ordinal).Should().Be(include);
        html.Contains("20 0A", StringComparison.Ordinal).Should().Be(include);
        html.Should().Contain("步骤起点").And.Contain("bus-b").And.Contain("CAN FD")
            .And.Contain("最大绝对差").And.Contain("<svg").And.NotContain("<script");
        var session = (await HilEvidenceFile.ReadAsync(Package, default)).Session;
        session.Run.Settings!.CaptureCaseLogs.Should().BeTrue();
        session.Run.Settings.Channels.Should().ContainSingle().Which.Handle.Should().Be("0x52");
        session.Wave!.Failed.Steps.SelectMany(s => s.Step.Frames).Should().BeEmpty();
        session.Wave.Failed.Steps.Should().OnlyContain(s => s.Step.Actual == null && s.Step.Expected == null);
    }

    [Fact]
    public async Task Gaps_and_custom_comparison_settings_survive_a_round_trip()
    {
        await ExportAsync();
        var source = (await HilEvidenceFile.ReadAsync(Package, default)).Session;
        var wave = source.Wave!;
        var points = wave.Failed.Points;
        points[1] = points[1] with { Value = null };
        var adjusted = source with
        {
            Wave = wave with { Alignment = HilWaveAlignment.Message, OffsetUs = -1234, Tolerance = 2.5, Focus = -1 },
            Run = source.Run with { Cases = [] }
        };
        await HilEvidenceFile.WriteAsync(Package, adjusted, false, EmptyDetail(), default);
        using var host = EmptyHost();
        await host.OpenEvidenceCommand.ExecuteAsync(null);
        var offline = host.Review!.WaveComparison!;
        offline.OffsetMs.Should().Be("-1.234");
        offline.Tolerance.Should().Be("2.5");
        offline.Alignment.Should().Be(1);
        var result = offline.Chart!.Result;
        result.Failed.ValueAt(result.Failed.Time(1)).Should().BeNull();
        result.BaselineShiftUs.Should().Be(4766);
        offline.ApplyCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task Standalone_html_escapes_case_text_masks_secrets_and_works_without_any_baseline()
    {
        using var fixture = new HilWaveComparisonTests();
        using var host = fixture.OpenReview(dialogs: _dialogs);
        var record = host.RunHistory[0] with { SuitePath = @"D:\private\motor.suite.json", Mode = "Hardware" };
        var step = host.Review!.Selected!.Step! with
        {
            Label = "<script>alert('bad')</script>", Message = @"failed reading C:\private\embedded.json",
            Actual = "password=do-not-copy"
        };
        var test = new HilReviewCase("c1", "A & B", false, "key=secret-42", [step]);
        var detail = new HilRunDetail(Guid.NewGuid(), new("v1", null), [test]);
        host.Review = new HilFailureReviewViewModel(record, detail, null, null, null);
        await host.SaveEvidenceCommand.ExecuteAsync("html");
        File.Exists(Report).Should().BeTrue(host.EvidenceStatus);
        var report = await File.ReadAllTextAsync(Report);
        report.Should().Contain("未附波形").And.Contain("未记录通道配置").And.Contain("不可比较")
            .And.Contain("A &amp; B").And.Contain("&lt;script&gt;").And.NotContain("<script>")
            .And.NotContain("private").And.NotContain("do-not-copy").And.NotContain("secret-42")
            .And.NotContain("20 0A").And.Contain("报文 HEX 已隐藏");
        await host.SaveEvidenceCommand.ExecuteAsync("zip");
        var session = (await HilEvidenceFile.ReadAsync(Package, default)).Session;
        session.Failures.Single().Reason.Should().Be("已隐藏");
        session.Wave.Should().BeNull();
        session.Run.Settings.Should().BeNull();
    }

    [Fact]
    public async Task Multiple_failures_keep_independent_baselines_and_case_level_reasons()
    {
        using var fixture = new HilWaveComparisonTests();
        using var host = fixture.OpenReview(dialogs: _dialogs);
        var step = host.Review!.Selected!.Step!;
        var test = new HilReviewCase("c1", "首项", false, null, [step, step with { Iteration = 3 }]);
        var detail = new HilRunDetail(Guid.NewGuid(), new("same", null),
            [test, new HilReviewCase("c2", "末项", false, "前置条件失败", [])]);
        var prior = new HilRunDetail(Guid.NewGuid(), new("same", null),
            [test with { Passed = true, Steps = [step with
                { Status = PeakCan.HIL.Core.HIL.StepStatus.Passed, Actual = "99", Frames = [] }] }]);
        var review = new HilFailureReviewViewModel(host.RunHistory[0] with { TotalCases = 2, FailedCases = 2 },
            detail, host.RunHistory[1], prior, null);
        review.Selected = review.Failures[1];
        await HilEvidenceFile.WriteAsync(Package, review.CaptureEvidence(false), false, review.CurrentDetail!, default);
        using var receiver = EmptyHost();
        await receiver.OpenEvidenceCommand.ExecuteAsync(null);
        var opened = receiver.Review!;
        opened.Selected.Should().BeSameAs(opened.Failures[1]);
        opened.Comparison.Should().Contain("不能唯一匹配");
        opened.Selected = opened.Failures[0];
        opened.PreviousActual.Should().Be("99");
        opened.Selected = opened.Failures[2];
        opened.Selected.Reason.Should().Be("前置条件失败");
        opened.PreviousActual.Should().Be("—");
    }

    [Fact]
    public async Task Unapplied_wave_changes_cannot_be_exported_with_old_results()
    {
        using var fixture = new HilWaveComparisonTests();
        using var host = fixture.OpenReview(dialogs: _dialogs);
        var review = host.Review!;
        review.SelectedFrame = review.Selected!.Frames.Single();
        await review.CompareWavesCommand.ExecuteAsync(null);
        review.WaveComparison!.Tolerance = "10";
        await host.SaveEvidenceCommand.ExecuteAsync("zip");
        host.EvidenceStatus.Should().Contain("应用");
        File.Exists(Package).Should().BeFalse();
        review.CloseWavesCommand.Execute(null);
        await host.SaveEvidenceCommand.ExecuteAsync("zip");
        (await HilEvidenceFile.ReadAsync(Package, default)).Session.Wave.Should().BeNull();
    }

    [Theory]
    [InlineData("report.html")]
    [InlineData("evidence.json")]
    [InlineData("extra")]
    [InlineData("duplicate")]
    [InlineData("oversize")]
    [InlineData("version")]
    [InlineData("focus")]
    [InlineData("selection")]
    [InlineData("time")]
    [InlineData("marker")]
    public async Task Bad_packages_leave_the_local_workspace_unchanged(string change)
    {
        await ExportAsync();
        using (var zip = ZipFile.Open(Package, ZipArchiveMode.Update))
        {
            switch (change)
            {
                case "report.html" or "evidence.json": Replace(zip, change, "changed"); break;
                case "extra": zip.CreateEntry("../unexpected.txt"); break;
                case "duplicate": zip.CreateEntry("report.html"); break;
                case "oversize": Replace(zip, "manifest.json", new string('0', 2049)); break;
                default:
                    var json = JsonNode.Parse(ReadText(zip, "evidence.json"))!;
                    var a = json["wave"]!["failed"]!;
                    switch (change)
                    {
                        case "version": json["version"] = 999; break;
                        case "focus": json["wave"]!["focus"] = -2; break;
                        case "selection": json["selectedFrame"] = 25; break;
                        case "time": a["points"]![1]!["us"] = a["points"]![0]!["us"]!.GetValue<long>(); break;
                        case "marker": a["steps"]![0]!["selected"] = true; break;
                    }
                    var manifest = JsonNode.Parse(ReadText(zip, "manifest.json"))!;
                    var modified = json.ToJsonString();
                    manifest["evidenceSha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(modified)));
                    Replace(zip, "manifest.json", manifest.ToJsonString());
                    Replace(zip, "evidence.json", modified);
                    break;
            }
        }
        using var host = EmptyHost();
        host.SuitePath = "local.suite.json";
        await host.OpenEvidenceCommand.ExecuteAsync(null);
        host.Review.Should().BeNull();
        host.SuitePath.Should().Be("local.suite.json");
        host.RunHistory.Should().BeEmpty();
        host.EvidenceStatus.Should().Contain("无法导入");
        if (change is "report.html" or "evidence.json") host.EvidenceStatus.Should().Contain("完整性");
        _folder.GetFiles().Should().ContainSingle();
    }

    [Fact]
    public async Task Cancelled_write_keeps_the_existing_file()
    {
        using var fixture = new HilWaveComparisonTests();
        using var host = fixture.OpenReview();
        await File.WriteAllTextAsync(Package, "original");
        var session = host.Review!.CaptureEvidence(false);
        Func<Task> write = () => HilEvidenceFile.WriteAsync(Package, session, false,
            host.Review.CurrentDetail!, new CancellationToken(true));
        await write.Should().ThrowAsync<OperationCanceledException>();
        (await File.ReadAllTextAsync(Package)).Should().Be("original");
        _folder.GetFiles().Should().ContainSingle();
    }

    private static string ReadText(ZipArchive zip, string name)
    {
        using var reader = new StreamReader(zip.GetEntry(name)!.Open());
        return reader.ReadToEnd();
    }

    private static HilRunDetail EmptyDetail() => new(Guid.NewGuid(), new("v1", null), []);

    private static void Replace(ZipArchive zip, string name, string text)
    {
        zip.GetEntry(name)!.Delete();
        using var output = zip.CreateEntry(name).Open();
        output.Write(Encoding.UTF8.GetBytes(text));
    }
}
