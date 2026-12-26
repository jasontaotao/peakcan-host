using System.IO;
using FluentAssertions;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Core.HIL.Regression;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class HilIssueBatchTests : IDisposable
{
    private readonly HilCiReviewTests _ci = new();
    private string FileName => Path.Combine(Path.GetDirectoryName(_ci.Report)!, "history.issues.json");
    private HilIssueStore Store => new(FileName);

    private async Task<HilViewModel> OpenAsync()
    {
        var host = _ci.Host();
        await host.OpenCiCommand.ExecuteAsync(null);
        await host.ShowIssuesCommand.ExecuteAsync(null);
        return host;
    }

    private static async Task TrackBothAsync(HilIssuesViewModel page)
    {
        await page.PreviewBatchCommand.ExecuteAsync("report");
        var preview = page.Preview!;
        preview.Rows.Should().HaveCount(2, page.Notice);
        preview.SelectedCount.Should().Be(0);
        preview.ChooseVisibleCommand.Execute(null);
        await page.ApplyBatchCommand.ExecuteAsync(null);
        page.Rows.Should().HaveCount(2, page.Notice);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("zip")]
    [InlineData("snapshot")]
    public async Task Preview_is_read_only_and_one_save_can_verify_multiple_records_and_reverse_it(string input)
    {
        using var host = await OpenAsync();
        var page = host.Issues!;
        await TrackBothAsync(page);
        page.Note = "供电已检查";
        page.StateIndex = 2;
        page.PreviewBatchCommand.CanExecute("file").Should().BeFalse();
        await page.SaveCommand.ExecuteAsync(null);
        page.CanUndoBatch.Should().BeFalse();
        var saved = File.ReadAllText(FileName);

        var path = await _ci.WriteLaterAsync(input);
        await page.PreviewBatchCommand.ExecuteAsync("file");
        var preview = page.Preview!;
        preview.Rows.Should().OnlyContain(r => r.Outcome == HilIssueOutcome.Recovered);
        preview.SelectedCount.Should().Be(2);
        page.BackCommand.CanExecute(null).Should().BeFalse();
        page.VerifyCommand.CanExecute("report").Should().BeFalse();
        page.CancelBatchCommand.Execute(null);
        File.ReadAllText(FileName).Should().Be(saved);
        page.Note.Should().Be("供电已检查");

        await page.PreviewBatchCommand.ExecuteAsync("file");
        // 预览后文件内容发生改变时，确认仍然仅保存用户看到的那批结果。
        File.WriteAllText(path, "{}");
        await page.ApplyBatchCommand.ExecuteAsync(null);
        page.Preview.Should().BeNull();
        var updated = Store.Load();
        updated.Items.Should().OnlyContain(r => r.History.Length == 2 && r.State == HilIssueState.Verified);
        updated.Items.Single(r => r.Note == "供电已检查").Latest.Version.Should().Be("1.7");
        page.CanUndoBatch.Should().BeTrue();

        await page.UndoBatchCommand.ExecuteAsync(null);
        var restored = Store.Load();
        restored.Items.Should().OnlyContain(r => r.History.Length == 1);
        restored.Items.Single(r => r.Note == "供电已检查").State.Should().Be(HilIssueState.Pending);
        restored.Revision.Should().NotBe(updated.Revision);
        page.UndoBatchCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task New_hits_require_selection_and_filter_scope_and_duplicates_are_explicit()
    {
        using var host = await OpenAsync();
        var page = host.Issues!;
        await page.PreviewBatchCommand.ExecuteAsync("report");
        File.Exists(FileName).Should().BeFalse();
        page.ApplyBatchCommand.CanExecute(null).Should().BeFalse();
        var preview = page.Preview!;
        preview.Search = "转速";
        preview.ChooseVisibleCommand.Execute(null);
        preview.SelectedCount.Should().Be(1);
        preview.Search = "等待";
        preview.HiddenSelected.Should().Be(1);
        preview.ClearCommand.Execute(null);
        preview.SelectedCount.Should().Be(0);
        preview.ChooseVisibleCommand.Execute(null);
        await page.ApplyBatchCommand.ExecuteAsync(null);
        Store.Load().Items.Should().ContainSingle().Which.Key.Timing.Should().BeNull();

        await page.PreviewBatchCommand.ExecuteAsync("report");
        preview = page.Preview!;
        preview.Rows.Should().HaveCount(2);
        var duplicate = preview.Rows.Single(r => !r.CanInclude);
        duplicate.Detail.Should().Contain("已记录的运行");
        duplicate.Included = true;
        duplicate.Included.Should().BeFalse();
        preview.ChooseVisibleCommand.Execute(null);
        preview.SelectedCount.Should().Be(1);
        await page.ApplyBatchCommand.ExecuteAsync(null);
        Store.Load().Items.Should().HaveCount(2).And.OnlyContain(r => r.History.Length == 1);
        await page.UndoBatchCommand.ExecuteAsync(null);
        Store.Load().Items.Should().ContainSingle();
    }

    [Fact]
    public async Task Supplement_requires_the_exact_snapshot_and_does_not_open_log_files()
    {
        using var host = await OpenAsync();
        var page = host.Issues!;
        await page.PreviewBatchCommand.ExecuteAsync("report");
        var original = page.Preview!;
        original.ChooseVisibleCommand.Execute(null);
        await _ci.WriteLaterAsync("snapshot");
        await page.PreviewBatchCommand.ExecuteAsync("snapshot");
        page.Preview.Should().BeSameAs(original);
        page.Notice.Should().Contain("目标快照");
        original.SelectedCount.Should().Be(2);
        var logs = Directory.CreateDirectory(_ci.Target + ".logs");
        File.WriteAllText(Path.Combine(logs.FullName, "index.json"), "invalid");
        _ci.SelectFile(_ci.Target);
        await page.PreviewBatchCommand.ExecuteAsync("snapshot");
        page.Preview.Should().NotBeSameAs(original, page.Notice);
        page.Preview!.CanSupplement.Should().BeFalse();
        page.Preview.SelectedCount.Should().Be(2);
        File.Exists(FileName).Should().BeFalse();
    }

    [Fact]
    public async Task Supplementing_an_empty_report_requires_review_before_recovered_items_can_be_saved()
    {
        using var host = await OpenAsync();
        var page = host.Issues!;
        await TrackBothAsync(page);
        var path = await _ci.WriteLaterAsync("json", includeHistory: false);
        await page.PreviewBatchCommand.ExecuteAsync("file");
        page.Preview!.Rows.Should().OnlyContain(r => !r.CanInclude);
        _ci.SelectFile(path + ".target.json");
        await page.PreviewBatchCommand.ExecuteAsync("snapshot");
        var preview = page.Preview!;
        preview.Rows.Should().HaveCount(2).And.OnlyContain(r => r.Outcome == HilIssueOutcome.Recovered);
        page.ApplyBatchCommand.CanExecute(null).Should().BeFalse();
        preview.ChooseVisibleCommand.Execute(null);
        preview.Filter = 1;
        preview.Rows[0].Included = false;
        preview.Rows.Should().ContainSingle();
        await page.ApplyBatchCommand.ExecuteAsync(null);
        var items = Store.Load().Items;
        items.Single(i => i.State == HilIssueState.Verified).Latest.FromSnapshot.Should().BeTrue();
        items.Single(i => i.State == HilIssueState.Open).History.Should().ContainSingle();
    }

    [Fact]
    public async Task Reopened_archived_items_require_opt_in_and_preserve_the_processing_note()
    {
        using var host = await OpenAsync();
        var page = host.Issues!;
        await TrackBothAsync(page);
        await _ci.WriteLaterAsync("json");
        await page.PreviewBatchCommand.ExecuteAsync("file");
        await page.ApplyBatchCommand.ExecuteAsync(null);
        page.Archived = true;
        page.Known = true;
        page.Note = "已知问题";
        await page.SaveCommand.ExecuteAsync(null);
        await _ci.WriteLaterAsync("snapshot", recur: true);
        await page.PreviewBatchCommand.ExecuteAsync("file");
        var preview = page.Preview!;
        preview.Rows.Should().OnlyContain(r => r.Outcome == HilIssueOutcome.Reopened);
        preview.SelectedCount.Should().Be(1);
        preview.Rows.Single(r => !r.Included).Detail.Should().Contain("取消归档");
        preview.ChooseVisibleCommand.Execute(null);
        await page.ApplyBatchCommand.ExecuteAsync(null);
        var stored = Store.Load();
        stored.Items.Should().OnlyContain(i => i.State == HilIssueState.Open && !i.Archived);
        stored.Items.Single(i => i.Known).Note.Should().Be("已知问题");
    }

    [Fact]
    public async Task An_outdated_preview_or_undo_cannot_overwrite_another_window()
    {
        using var host = await OpenAsync();
        var page = host.Issues!;
        await TrackBothAsync(page);
        await _ci.WriteLaterAsync("snapshot");
        await page.PreviewBatchCommand.ExecuteAsync("file");
        var book = Store.Load();
        var edited = Store.Save(book.Revision, book.Items[0] with { Note = "另一窗口" }, default);
        await page.ApplyBatchCommand.ExecuteAsync(null);
        page.Notice.Should().Contain("其他窗口");
        page.Preview.Should().NotBeNull();
        page.CancelBatchCommand.Execute(null);
        await page.UndoBatchCommand.ExecuteAsync(null);
        page.Notice.Should().Contain("其他窗口");
        Store.Load().Revision.Should().Be(edited.Revision);
        Store.Load().Items.Should().OnlyContain(r => r.History.Length == 1);
    }

    [Fact]
    public async Task Invalid_duplicate_or_cancelled_changes_never_partially_write()
    {
        using var host = await OpenAsync();
        await TrackBothAsync(host.Issues!);
        var saved = File.ReadAllText(FileName);
        var book = Store.Load();
        var first = book.Items[0] with { Note = "未写入" };
        var bad = book.Items[1] with { Note = new string('X', HilIssue.MaxNote + 1) };
        Assert.Throws<InvalidDataException>(() => Store.SaveBatch(book.Revision, [first, bad], default));
        Assert.Throws<InvalidDataException>(() => Store.SaveBatch(book.Revision, [first, first], default));
        Assert.Throws<OperationCanceledException>(() => Store.SaveBatch(book.Revision, book.Items, new(true)));
        File.ReadAllText(FileName).Should().Be(saved);
    }

    [Theory]
    [InlineData(true, false, 2)]
    [InlineData(false, false, 1)]
    [InlineData(true, true, 1)]
    public async Task Desktop_stability_can_track_real_hits_and_verify_a_later_batch_without_import(
        bool withBaseline, bool changed, int count)
    {
        using var fixture = new HilBatchDiagnosisTests();
        using var host = fixture.Host(changed: changed, withBaseline: withBaseline);
        var original = fixture.Result;
        await host.ShowIssuesCommand.ExecuteAsync("stability");
        var page = host.Issues!;
        page.BackLabel.Should().Be("返回稳定性");
        var preview = page.Preview!;
        preview.Rows.Should().HaveCount(count, page.Notice);
        preview.Rows.Should().OnlyContain(r => r.Outcome == HilIssueOutcome.New);
        preview.Rows.Single(r => r.Key.Timing == null).Detail.Should().Contain("第 2、3 轮");
        if (count == 2) preview.Rows.Single(r => r.Key.Timing != null).Detail.Should().Contain("第 1、2 轮");
        preview.ChooseVisibleCommand.Execute(null);
        await page.ApplyBatchCommand.ExecuteAsync(null);
        page.Rows.Should().OnlyContain(r => r.Data.Latest.FromSnapshot);
        page.BackCommand.Execute(null);
        host.Stability.Rows.Should().NotBeEmpty();
        host.IsStabilitySelected.Should().BeTrue();

        var retest = original.Target with
        {
            Runs = original.Target.Runs.Select(r => r with
            {
                Version = "1.7", Id = Guid.NewGuid(), CompletedUtc = r.CompletedUtc.AddDays(1),
                Cases = [r.Cases[0] with { Passed = true, Steps = r.Cases[0].Steps.Select(s => s with
                {
                    Status = PeakCan.HIL.Core.HIL.StepStatus.Passed, ElapsedMs = 50
                }).ToArray() }]
            }).ToArray()
        };
        host.Stability.Display(HilStabilityResult.Analyze(null, retest, original.Policy));
        await host.ShowIssuesCommand.ExecuteAsync("stability");
        page = host.Issues!;
        page.Preview!.SelectedCount.Should().Be(count);
        await page.ApplyBatchCommand.ExecuteAsync(null);
        page.Rows.Should().OnlyContain(r => r.Data.State == HilIssueState.Verified && r.History.Count == 2);
    }

    [Fact]
    public async Task Desktop_comparison_reuses_the_exact_custom_threshold_and_invalidates_on_edits()
    {
        using var fixture = new HilFailureTrendsTests();
        var fingerprint = new string('A', 64);
        fixture.Add(true, fingerprint, edit: c => c with { Steps = [c.Steps[^1] with { ElapsedMs = 80 }] });
        fixture.Add(true, fingerprint, edit: c => c with { Steps = [c.Steps[^1] with { ElapsedMs = 96 }] });
        using var host = fixture.Host();
        await host.ShowRegressionCommand.ExecuteAsync(null);
        var panel = host.Regression!;
        await host.ShowIssuesCommand.ExecuteAsync("regression");
        host.Issues.Should().BeNull();
        panel.MinimumMs = "15";
        panel.MinimumPercent = "18";
        await panel.CompareCommand.ExecuteAsync(null);
        var selected = panel.SelectedRow;
        await host.ShowIssuesCommand.ExecuteAsync("regression");
        host.IsRegressionOpen.Should().BeFalse();
        var page = host.Issues!;
        page.BackLabel.Should().Be("返回版本对比");
        var preview = page.Preview!;
        preview.Rows.Should().ContainSingle(page.Notice);
        preview.Rows[0].Key.Timing.Should().Be(new HilIssueTiming(80, 15, 18));
        preview.ChooseVisibleCommand.Execute(null);
        await page.ApplyBatchCommand.ExecuteAsync(null);
        page.BackCommand.Execute(null);
        host.IsRegressionOpen.Should().BeTrue();
        host.Regression.Should().BeSameAs(panel);
        panel.SelectedRow.Should().BeSameAs(selected);
        panel.MinimumMs = "17";
        await host.ShowIssuesCommand.ExecuteAsync("regression");
        host.Issues.Should().BeNull();
    }

    public void Dispose() => _ci.Dispose();
}
