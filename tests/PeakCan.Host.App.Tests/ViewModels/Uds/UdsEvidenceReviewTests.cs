using System.IO;
using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.Replay;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

public sealed partial class UdsLogAnalysisViewModelTests
{
    internal sealed class EvidenceDialogs(string folder) : IFileDialogService, IDisposable
    {
        public EvidenceDialogs() : this(Directory.CreateTempSubdirectory("uds-evidence-").FullName) { }

        public string Trace => Path.Combine(folder, "diagnostic.asc");
        public string Pin => Path.Combine(folder, "case.pcevidence");
        public string? Replacement { get; set; }
        public string? ShowOpenDialog(string filter) => filter.Contains("pcevidence") ? Pin : Replacement;
        public string? ShowSaveDialog(string filter, string? defaultExt, string? initialDirectory) => Pin;
        public void Dispose() => Directory.Delete(folder, recursive: true);
    }

    internal const string DiagnosticLog = """
        date Mon Nov 26 10:00:00 2026
         0.999 1  100 Rx d 1 00
         1.000 1  101 Rx d 1 11
         3.000 2  7E0 Rx d 3 02 10 01
         3.000 1  7E0 Rx d 3 02 10 01
         3.000 1  7E8 Rx d 7 06 50 01 00 32 01 F4
         3.000 1  7E0 Rx d 3 02 10 01
         3.010 1  7E8 Rx d 4 03 7F 10 22
         5.010 1  102 Rx d 1 22
         5.011 1  103 Rx d 1 33

        """;

    private static async Task<UdsLogAnalysisViewModel> PinSecondTransaction(EvidenceDialogs files)
    {
        await File.WriteAllTextAsync(files.Trace, DiagnosticLog);
        var vm = Vm(new UdsOfflineTraceLoader(), dialogs: files);
        vm.SourceRevisionProvider = _ => 7;
        vm.FilePath = files.Trace;
        await vm.AnalyzeAsync();
        vm.VisibleTransactions.Should().HaveCount(2);
        vm.SelectedTransaction = vm.VisibleTransactions[1];
        vm.PinEvidenceCommand.CanExecute(null).Should().BeTrue();
        await vm.PinEvidenceCommand.ExecuteAsync(null);
        vm.Evidence.IsOpen.Should().BeTrue();
        vm.Evidence.Note = "检查同一时刻的第二个请求";
        await vm.Evidence.SaveCommand.ExecuteAsync(null);
        File.Exists(files.Pin).Should().BeTrue(vm.Evidence.Status);
        return vm;
    }

    [Fact]
    public async Task Pin_reopens_the_exact_request_from_a_moved_log_without_exporting_payloads_or_paths()
    {
        using var files = new EvidenceDialogs();
        var vm = await PinSecondTransaction(files);
        var json = await File.ReadAllTextAsync(files.Pin);
        json.Should().NotContain(Path.GetFileName(Path.GetDirectoryName(files.Trace)!))
            .And.NotContain("7F1022").And.NotContain("payload").And.NotContain("data\":");
        vm.Evidence.CloseCommand.Execute(null);
        vm.SelectedTransaction.Should().BeSameAs(vm.VisibleTransactions[1]);

        using var moved = new EvidenceDialogs();
        File.Copy(files.Pin, moved.Pin);
        File.Copy(files.Trace, moved.Trace);
        var other = Vm(new UdsOfflineTraceLoader(), dialogs: moved);
        await other.Evidence.OpenCommand.ExecuteAsync(null);

        var panel = other.Evidence;
        panel.Note.Should().Be("检查同一时刻的第二个请求");
        panel.IsReadOnly.Should().BeTrue();
        panel.SaveCommand.CanExecute(null).Should().BeFalse();
        panel.Pin!.SourceRevision.Should().Be(7);
        panel.Pin.TransactionIndex.Should().Be(2);
        panel.Pin.RequestIndex.Should().Be(5);
        panel.Rows.Select(r => r.Index).Should().Equal(1, 3, 4, 5, 6, 7);
        panel.Rows.Single(r => r.Index == 3).Role.Should().Be("背景");
        panel.Rows.Single(r => r.Index == 5).Role.Should().Be("请求");
        panel.Rows.Single(r => r.Index == 6).Role.Should().Be("响应");
        panel.Rows.Single(r => r.Index == 6).Hex.Should().Be("03 7F 10 22");
        panel.OnlyRelated = true;
        panel.Rows.Select(r => r.Index).Should().Equal(5, 6);
        other.Report.Should().BeNull("打开证据是独立的只读操作");
    }

    [Fact]
    public async Task Changed_or_missing_source_fails_closed_and_relink_requires_the_original_content()
    {
        using var files = new EvidenceDialogs();
        var vm = await PinSecondTransaction(files);
        vm.Evidence.CloseCommand.Execute(null);
        var original = vm.Report;
        var renamed = Path.ChangeExtension(files.Trace, "copy.asc");
        File.Move(files.Trace, renamed);
        await vm.Evidence.OpenCommand.ExecuteAsync(null);
        vm.Evidence.Status.Should().Contain("未找到");
        vm.Evidence.Rows.Should().BeEmpty();
        await File.WriteAllTextAsync(files.Trace, DiagnosticLog.Replace("7F 10 22", "7F 10 31"));
        files.Replacement = files.Trace;
        await vm.Evidence.LocateCommand.ExecuteAsync(null);
        vm.Evidence.Status.Should().Contain("指纹");
        vm.Evidence.Rows.Should().BeEmpty();
        files.Replacement = renamed;
        await vm.Evidence.LocateCommand.ExecuteAsync(null);
        vm.Evidence.Rows.Should().HaveCount(6);
        vm.Report.Should().BeSameAs(original);
        vm.Evidence.CloseCommand.Execute(null);
        vm.Evidence.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task Blf_pin_uses_the_same_verification_and_displays_the_request_without_a_response()
    {
        using var files = new EvidenceDialogs();
        var path = Path.ChangeExtension(files.Trace, "blf");
        await File.WriteAllBytesAsync(path, UdsOfflineTraceLoaderTests.MinimalBlf([2, 0x10, 1, 0, 0, 0, 0, 0]));
        var vm = Vm(new UdsOfflineTraceLoader(), dialogs: files);
        vm.FilePath = path;
        await vm.AnalyzeAsync();
        vm.SelectedTransaction = vm.VisibleTransactions.Single();
        await vm.PinEvidenceCommand.ExecuteAsync(null);
        await vm.Evidence.SaveCommand.ExecuteAsync(null);
        vm.Evidence.CloseCommand.Execute(null);
        await vm.Evidence.OpenCommand.ExecuteAsync(null);
        vm.Evidence.Rows.Should().ContainSingle().Which.Role.Should().Be("请求");
        vm.Evidence.Limits.Should().Contain("未观测到最终响应").And.Contain("日志边界");
    }

    [Theory]
    [InlineData("requestIndex", "3", "帧序号")]
    [InlineData("frameCount", "10", "解析帧数")]
    [InlineData("version", "2", "不支持")]
    [InlineData("logName", "\"../diagnostic.asc\"", "日志名")]
    [InlineData("note", "null", "无效")]
    [InlineData("payload", "\"forbidden\"", "格式")]
    public async Task Invalid_reference_cannot_display_the_previous_transaction(string key, string jsonValue, string reason)
    {
        using var files = new EvidenceDialogs();
        var vm = await PinSecondTransaction(files);
        vm.Evidence.CloseCommand.Execute(null);
        var document = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(files.Pin))!;
        document[key] = System.Text.Json.Nodes.JsonNode.Parse(jsonValue);
        await File.WriteAllTextAsync(files.Pin, document.ToJsonString());
        await vm.Evidence.OpenCommand.ExecuteAsync(null);

        vm.Evidence.Status.Should().Contain(reason);
        vm.Evidence.Rows.Should().BeEmpty();
        vm.Evidence.SaveCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task Cancelled_save_keeps_existing_file_and_oversized_input_never_loads_frames()
    {
        using var files = new EvidenceDialogs();
        var vm = await PinSecondTransaction(files);
        var saved = await File.ReadAllTextAsync(files.Pin);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var act = () => UdsEvidenceFile.WriteAsync(files.Pin, vm.Evidence.Pin! with { Note = "changed" }, cancelled.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
        (await File.ReadAllTextAsync(files.Pin)).Should().Be(saved);
        vm.Evidence.CloseCommand.Execute(null);
        await File.WriteAllBytesAsync(files.Pin, new byte[32769]);
        await vm.Evidence.OpenCommand.ExecuteAsync(null);
        vm.Evidence.Status.Should().Contain("32 KiB");
        vm.Evidence.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task Closing_while_verifying_a_log_discards_the_late_result()
    {
        using var files = new EvidenceDialogs();
        await PinSecondTransaction(files);
        var loader = new StagedLoader();
        var other = Vm(loader, dialogs: files);
        var opening = other.Evidence.OpenCommand.ExecuteAsync(null);
        try
        {
            await loader.Started.WaitAsync(TimeSpan.FromSeconds(5));
            other.StopForWindowClose();
        }
        finally
        {
            loader.ReleaseSlow();
        }
        await opening.WaitAsync(TimeSpan.FromSeconds(5));
        other.Evidence.Pin.Should().BeNull();
        other.Evidence.IsOpen.Should().BeFalse();
        other.Evidence.Status.Should().BeEmpty();
        other.Evidence.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task Late_failed_echo_extends_the_window_and_keeps_the_sorted_evidence_number()
    {
        using var files = new EvidenceDialogs();
        var frames = new[]
        {
            Frame(0x7E8, 4, 0x62, 0xF1, 0x91, 0x12) with { Timestamp = 4.0 },
            Frame(0x100, 1) with { Timestamp = 6.0, IsExtended = true },
            Frame(0x7E0, 3, 0x22, 0xF1, 0x90) with { Timestamp = 1.0 }
        };
        var vm = Vm(new FakeLoader(frames), dialogs: files);
        vm.FilePath = files.Trace;
        await vm.AnalyzeAsync();
        vm.SelectedTransaction = vm.VisibleTransactions.Single();
        vm.Report!.ValidationFailures.Should().ContainSingle();
        await vm.PinEvidenceCommand.ExecuteAsync(null);
        vm.Evidence.Rows.Select(row => row.Role).Should().Equal("请求", "校验失败", "背景");
        vm.Evidence.Rows[2].Identifier.Should().Contain("EXT");
        vm.Evidence.Pin!.LastSeconds.Should().Be(4);
        vm.Evidence.Note = "检查回显";
        vm.Evidence.BackText.Should().Contain("放弃");
        await vm.Evidence.SaveCommand.ExecuteAsync(null);
        vm.Evidence.BackText.Should().NotContain("放弃");
        vm.Evidence.CloseCommand.Execute(null);
    }

    [Fact]
    public async Task Pin_requires_current_complete_report_and_keeps_unanswered_request()
    {
        using var files = new EvidenceDialogs();
        var loader = new FakeLoader(new[] { Frame(0x7E0, 0x02, 0x10, 0x01) });
        var vm = Vm(loader, dialogs: files);
        vm.PinEvidenceCommand.CanExecute(null).Should().BeFalse();
        vm.FilePath = files.Trace;
        await vm.AnalyzeAsync();
        var old = vm.VisibleTransactions.Single();
        vm.SelectedTransaction = old;
        vm.ChannelText = "2";
        await vm.PinEvidenceCommand.ExecuteAsync(null);
        vm.Evidence.Pin!.Address.Channel.Should().Be(1);
        vm.Evidence.Rows.Should().ContainSingle().Which.Role.Should().Be("请求");
        vm.Evidence.CloseCommand.Execute(null);
        vm.ChannelText = "1";
        await vm.AnalyzeAsync();
        vm.SelectedTransaction = old;
        vm.PinEvidenceCommand.CanExecute(null).Should().BeFalse();
        vm.SelectedTransaction = vm.VisibleTransactions.Single();
        vm.Report = vm.Report! with { IsPartial = true };
        vm.PinEvidenceCommand.CanExecute(null).Should().BeFalse();
    }
}
