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

public sealed class HilTimingEvidenceTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("hil-window-export-");
    internal readonly IFileDialogService Dialogs = Substitute.For<IFileDialogService>();
    internal string Package => Path.Combine(_folder.FullName, "timing.zip");
    private string Report => Path.Combine(_folder.FullName, "timing.html");

    public HilTimingEvidenceTests()
    {
        Dialogs.ShowSaveDialog(Arg.Any<string>(), ".zip", Arg.Any<string?>()).Returns(Package);
        Dialogs.ShowSaveDialog(Arg.Any<string>(), ".html", Arg.Any<string?>()).Returns(Report);
        Dialogs.ShowOpenDialog(Arg.Any<string>()).Returns(Package);
    }

    public void Dispose() => _folder.Delete(true);

    internal HilViewModel Receiver() => new(Substitute.For<IHilRunnerService>(), NullLogger<HilViewModel>.Instance,
        Dialogs, Substitute.For<IHilAnalysisService>(), Substitute.For<IHilReportService>());

    private async Task ExportAsync(bool include = false, bool wave = true)
    {
        using var fixture = new HilTimingReviewTests();
        using var host = fixture.Open(dialogs: Dialogs);
        var rounds = host.Stability.Rounds!;
        await rounds.ReviewCommand.ExecuteAsync(null);
        var timing = rounds.Timing!;
        if (wave)
        {
            await timing.OpenSignalsCommand.ExecuteAsync(null);
            timing.Tolerance = "1.5";
            await timing.ApplySignalCommand.ExecuteAsync(null);
        }
        else timing.SelectedFrame = timing.Frames.Single(f => !f.Primary && f.Event == "响应回调");
        timing.IncludeFrameData = include;
        await timing.SaveEvidenceCommand.ExecuteAsync("zip");
        File.Exists(Package).Should().BeTrue(timing.ExportStatus);
        timing.IncludeFrameData.Should().BeFalse();
    }

    [Fact]
    public async Task Opening_without_logs_rebuilds_metrics_and_all_groups_and_recomputes_wave_with_new_tolerance()
    {
        await ExportAsync();
        using var host = Receiver();
        host.SuitePath = "local.suite.json";
        await host.OpenEvidenceCommand.ExecuteAsync(null);
        var timing = host.Timing!;
        timing.Should().NotBeNull(host.EvidenceStatus);
        timing.IsOffline.Should().BeTrue();
        timing.LocateCommand.CanExecute(null).Should().BeFalse();
        timing.SaveEvidenceCommand.CanExecute("zip").Should().BeFalse();
        timing.Metrics[2].Wait.Should().Be("+39");
        timing.Metrics[2].Maximum.Should().Be("+41");
        timing.OfflineSummary.Should().Contain("bench.suite.json").And.Contain("Hardware");
        timing.Messages.Should().HaveCount(4);
        timing.SelectedFrame!.Offset.Should().Be("66");
        timing.Frames.Should().OnlyContain(f => f.Data == "已隐藏");
        timing.SignalsOpen.Should().BeTrue();
        timing.Tolerance.Should().Be("1.5");
        timing.Chart!.Result.MaxDelta.Should().Be(7);
        timing.Chart.Result.Differences.Single().StartUs.Should().Be(15000);
        timing.Tolerance = "7";
        await timing.ApplySignalCommand.ExecuteAsync(null);
        timing.Chart!.Result.Differences.Should().BeEmpty();
        timing.Tolerance = "0";
        await timing.ApplySignalCommand.ExecuteAsync(null);
        timing.LocateDifferenceCommand.Execute(0);
        timing.SelectedFrame!.Offset.Should().Be("15");
        timing.SignalsOpen.Should().BeFalse();
        await timing.OpenSignalsCommand.ExecuteAsync(null);
        timing.SignalsOpen.Should().BeTrue();
        timing.Tolerance.Should().Be("0");
        host.CloseTimingCommand.Execute(null);
        host.Timing.Should().BeNull();
        host.Review.Should().BeNull();
        host.SuitePath.Should().Be("local.suite.json");
        host.RunHistory.Should().BeEmpty();
        host.Stability.Rounds.Should().BeNull();
        host.OpenEvidenceCommand.CanExecute(null).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Frame_bytes_require_opt_in_and_neither_report_nor_data_contains_local_files(bool include)
    {
        await ExportAsync(include, wave: false);
        using (var zip = ZipFile.OpenRead(Package))
        {
            zip.Entries.Should().HaveCount(3);
            foreach (var name in new[] { "evidence.json", "report.html" })
            {
                var content = ReadText(zip, name);
                content.Should().NotContain("drive.dbc").And.NotContain(".asc").And.NotContain("hil-timing-")
                    .And.Contain("bench.suite.json").And.NotContain("100ms");
                content.Contains("20 0A", StringComparison.Ordinal).Should().Be(include);
                content.Contains("19 0A", StringComparison.Ordinal).Should().Be(include);
            }
        }
        using var host = Receiver();
        await host.OpenEvidenceCommand.ExecuteAsync(null);
        var timing = host.Timing!;
        timing.SignalsOpen.Should().BeFalse();
        timing.OpenSignalsCommand.CanExecute(null).Should().BeFalse();
        timing.SelectedFrame!.Primary.Should().BeFalse();
        timing.SelectedFrame.Data.Should().Be(include ? "19 0A" : "已隐藏");
        timing.ResponseCommand.Execute(null);
        timing.SelectedFrame!.Data.Should().Be(include ? "20 0A" : "已隐藏");
    }

    [Fact]
    public async Task Html_has_both_rounds_and_wave_but_an_unapplied_change_cannot_export_stale_results()
    {
        using var fixture = new HilTimingReviewTests();
        using var host = fixture.Open(dialogs: Dialogs);
        var rounds = host.Stability.Rounds!;
        await rounds.ReviewCommand.ExecuteAsync(null);
        var timing = rounds.Timing!;
        await timing.OpenSignalsCommand.ExecuteAsync(null);
        timing.Tolerance = "1";
        await timing.SaveEvidenceCommand.ExecuteAsync("html");
        File.Exists(Report).Should().BeFalse();
        timing.ExportStatus.Should().Contain("应用");
        await timing.ApplySignalCommand.ExecuteAsync(null);
        await timing.SaveEvidenceCommand.ExecuteAsync("html");
        var html = await File.ReadAllTextAsync(Report);
        html.Should().Contain("本批第 2 轮").And.Contain("本批第 1 轮").And.Contain("返回后等待")
            .And.Contain("Speed").And.Contain("<svg").And.Contain("15 至 25").And.NotContain("12 0A")
            .And.NotContain("<script").And.NotContain("本次失败");
    }

    [Fact]
    public async Task No_reference_and_empty_window_still_restore_a_measured_send()
    {
        using var fixture = new HilTimingReviewTests();
        using var host = fixture.Open((_, t) => t with { EndUs = t.StartUs,
            Traffic = t.Traffic! with { Response = null } }, dialogs: Dialogs);
        var panel = host.Stability.Rounds!;
        panel.Reference = null;
        await panel.ReviewCommand.ExecuteAsync(null);
        await panel.Timing!.SaveEvidenceCommand.ExecuteAsync("zip");
        using var receiver = Receiver();
        await receiver.OpenEvidenceCommand.ExecuteAsync(null);
        receiver.Timing.Should().NotBeNull(receiver.EvidenceStatus);
        receiver.Timing!.Metrics.Should().ContainSingle().Which.Send.Should().Be("21");
        receiver.Timing.Frames.Should().BeEmpty();
        receiver.Timing.Summary.Should().Contain("仅显示本轮");
    }

    [Fact]
    public async Task A_long_report_keeps_the_selected_late_frame_and_the_full_package_keeps_the_other_samples()
    {
        var lines = Enumerable.Range(11000, 105).Select(us => $"0.{us:D6} 02 100x 2 110A fd");
        var source = "0.010000 02 100x 2 FF0A fd\n" + string.Join("\n", lines) +
            "\n0.076000 02 100x 2 A10A fd\n0.085000 02 100x 2 B20A fd";
        using var fixture = new HilTimingReviewTests();
        using var host = fixture.Open(slow: source, dialogs: Dialogs);
        var rounds = host.Stability.Rounds!;
        await rounds.ReviewCommand.ExecuteAsync(null);
        var timing = rounds.Timing!;
        timing.SelectedFrame = timing.Frames.Last(f => f.Primary);
        timing.IncludeFrameData = true;
        await timing.SaveEvidenceCommand.ExecuteAsync("html");
        var html = await File.ReadAllTextAsync(Report);
        html.Should().Contain("前 100 帧").And.Contain("A1 0A").And.Contain("B2 0A");
        await timing.SaveEvidenceCommand.ExecuteAsync("zip");
        using var receiver = Receiver();
        await receiver.OpenEvidenceCommand.ExecuteAsync(null);
        var review = receiver.Timing!;
        review.Frames.Count(f => f.Primary).Should().Be(107);
        review.SelectedFrame!.Offset.Should().Be("75");
        review.SelectedFrame.Data.Should().Be("已隐藏");
    }

    [Fact]
    public async Task Cancelling_the_save_dialog_resets_consent_and_does_not_replace_an_existing_file()
    {
        await File.WriteAllTextAsync(Package, "unchanged");
        Dialogs.ShowSaveDialog(Arg.Any<string>(), ".zip", Arg.Any<string?>()).Returns((string?)null);
        using var fixture = new HilTimingReviewTests();
        using var host = fixture.Open(dialogs: Dialogs);
        var rounds = host.Stability.Rounds!;
        await rounds.ReviewCommand.ExecuteAsync(null);
        var timing = rounds.Timing!;
        timing.IncludeFrameData = true;
        await timing.SaveEvidenceCommand.ExecuteAsync("zip");
        timing.IncludeFrameData.Should().BeFalse();
        (await File.ReadAllTextAsync(Package)).Should().Be("unchanged");
    }

    [Theory]
    [InlineData("hex")]
    [InlineData("frame")]
    [InlineData("position")]
    [InlineData("origin")]
    [InlineData("time")]
    [InlineData("signal")]
    [InlineData("window")]
    [InlineData("extra")]
    public async Task A_consistent_archive_checksum_cannot_bypass_semantic_validation(string issue)
    {
        await ExportAsync();
        using (var zip = ZipFile.Open(Package, ZipArchiveMode.Update))
        {
            var json = JsonNode.Parse(ReadText(zip, "evidence.json"))!;
            var first = json["current"]!["frames"]![0]!;
            switch (issue)
            {
                case "hex": first["hex"] = "DE AD"; break;
                case "frame": json["selection"]!["number"] = 200; break;
                case "position": json["reference"]!["step"]!["iteration"] = 3; break;
                case "origin": json["reference"]!["origin"]!["mode"] = "Other"; break;
                case "time": first["offsetUs"] = 91000; break;
                case "signal": json["wave"]!["current"]![0]!["us"] = 5001; break;
                case "window": json["current"]!["bounds"]!["handle"] = 0x51; break;
                case "extra": json["file"] = "C:\\outside.asc"; break;
            }
            var manifest = JsonNode.Parse(ReadText(zip, "manifest.json"))!;
            var modified = json.ToJsonString();
            manifest["evidenceSha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(modified)));
            Replace(zip, "manifest.json", manifest.ToJsonString());
            Replace(zip, "evidence.json", modified);
        }
        using var host = Receiver();
        host.SuitePath = "local.suite.json";
        await host.OpenEvidenceCommand.ExecuteAsync(null);
        host.EvidenceStatus.Should().Contain("无法导入");
        host.Timing.Should().BeNull();
        host.Review.Should().BeNull();
        host.SuitePath.Should().Be("local.suite.json");
        _folder.GetFiles().Should().ContainSingle();
    }

    private static string ReadText(ZipArchive zip, string name)
    {
        using var reader = new StreamReader(zip.GetEntry(name)!.Open());
        return reader.ReadToEnd();
    }

    private static void Replace(ZipArchive zip, string name, string text)
    {
        zip.GetEntry(name)!.Delete();
        using var output = zip.CreateEntry(name).Open();
        output.Write(Encoding.UTF8.GetBytes(text));
    }
}
