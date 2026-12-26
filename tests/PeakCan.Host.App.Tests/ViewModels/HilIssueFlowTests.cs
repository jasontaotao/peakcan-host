using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.Core.HIL.Regression;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class HilIssueFlowTests : IDisposable
{
    private readonly HilCiReviewTests _ci = new();
    private string Folder => Path.GetDirectoryName(_ci.Report)!;
    private string FileName => Path.Combine(Folder, "history.issues.json");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tracking_is_explicit_local_and_preserves_the_CI_selection_and_evidence(bool zip)
    {
        using var host = _ci.Host();
        if (zip) await _ci.WritePackageAsync(raw: true);
        var history = host.RunHistory.Count;
        var report = File.ReadAllBytes(_ci.Report);
        await host.OpenCiCommand.ExecuteAsync(null);
        var ci = host.Ci!;
        ci.Search = "等待";
        ci.SelectedHit = ci.Selected!.Hits[^1];
        await host.ShowIssuesCommand.ExecuteAsync(null);
        var page = host.Issues!;
        page.Selected.Should().NotBeNull(page.Notice);
        page.Selected!.Draft.Should().BeTrue();
        page.VerifyCommand.CanExecute("file").Should().BeFalse();
        File.Exists(FileName).Should().BeFalse();
        page.BackCommand.Execute(null);
        host.Issues.Should().BeNull();
        File.Exists(FileName).Should().BeFalse();

        await host.ShowIssuesCommand.ExecuteAsync(null);
        page = host.Issues!;
        page.Known = true;
        page.Note = "确认线束后复测";
        page.StateIndex = (int)HilIssueState.Pending;
        page.BackCommand.CanExecute(null).Should().BeFalse();
        page.VerifyCommand.CanExecute("report").Should().BeFalse();
        await page.SaveCommand.ExecuteAsync(null);
        page.Notice.Should().Contain("已保存");
        page.Selected!.Draft.Should().BeFalse();
        page.Dirty.Should().BeFalse();
        page.Note = "临时修改";
        page.ResetEditorCommand.Execute(null);
        page.Note.Should().Be("确认线束后复测");
        await page.VerifyCommand.ExecuteAsync("report");
        page.Notice.Should().Contain("已记录的运行");
        page.Selected.History.Should().ContainSingle();
        page.BackCommand.Execute(null);
        host.Ci.Should().BeSameAs(ci);
        ci.Search.Should().Be("等待");
        ci.SelectedHit!.Number.Should().Be(3);
        await host.ShowIssuesCommand.ExecuteAsync(null);
        host.Issues!.Rows.Should().ContainSingle();
        host.Issues.Selected!.Draft.Should().BeFalse();
        host.Issues.BackCommand.Execute(null);
        host.CloseCiCommand.Execute(null);
        await host.ShowIssuesCommand.ExecuteAsync(null);
        page = host.Issues!;
        page.BackLabel.Should().Be("返回历史");
        page.StateIndex.Should().Be((int)HilIssueState.Pending);
        page.Known.Should().BeTrue();
        page.Filter = 5;
        page.Search = "线束";
        page.Rows.Should().ContainSingle();
        page.Archived = true;
        await page.SaveCommand.ExecuteAsync(null);
        page.Filter.Should().Be(6);
        page.Rows.Single().Archived.Should().BeTrue();
        page.Filter = 0;
        page.Rows.Should().BeEmpty();
        page.Filter = 6;
        page.Rows.Should().ContainSingle();
        host.RunHistory.Should().HaveCount(history);
        File.ReadAllBytes(_ci.Report).Should().Equal(report);
        File.ReadAllText(FileName).Should().NotContain("frames").And.NotContain("actual")
            .And.NotContain("expected").And.NotContain("diagnosis.zip").And.NotContain("history.json");
    }

    [Theory]
    [InlineData("json")]
    [InlineData("zip")]
    [InlineData("snapshot")]
    [InlineData("current")]
    public async Task Later_files_verify_and_reopen_only_the_selected_issue(string input)
    {
        using var host = _ci.Host();
        await host.OpenCiCommand.ExecuteAsync(null);
        await host.ShowIssuesCommand.ExecuteAsync(null);
        await host.Issues!.SaveCommand.ExecuteAsync(null);
        host.Issues.BackCommand.Execute(null);
        host.Ci!.Selected = host.Ci.Items[1];
        await host.ShowIssuesCommand.ExecuteAsync(null);
        var page = host.Issues!;
        page.Note = "转速间隔";
        await page.SaveCommand.ExecuteAsync(null);
        page.Rows.Should().HaveCount(2);
        var path = await _ci.WriteLaterAsync(input);
        if (input == "current")
        {
            page.BackCommand.Execute(null);
            host.CloseCiCommand.Execute(null);
            await host.OpenCiCommand.ExecuteAsync(null);
            host.Ci!.Search = "转速";
            await host.ShowIssuesCommand.ExecuteAsync(null);
            page = host.Issues!;
            page.Selected!.Draft.Should().BeFalse();
            await page.VerifyCommand.ExecuteAsync("report");
        }
        else await page.VerifyCommand.ExecuteAsync("file");
        page.Selected!.Data.State.Should().Be(HilIssueState.Verified, page.Notice);
        page.CanChangeState.Should().BeFalse();
        page.Rows.Single(r => r.Category == "失败").State.Should().Be("待处理");
        page.Selected.History.Should().HaveCount(2);
        page.Selected.History[0].Should().Contain("验证通过");
        page.Archived = true;
        await page.SaveCommand.ExecuteAsync(null);
        await page.VerifyCommand.ExecuteAsync("file");
        page.Selected!.History.Should().HaveCount(2);
        page.Notice.Should().Contain("已记录的运行");
        await _ci.WriteLaterAsync("snapshot", recur: true);
        await page.VerifyCommand.ExecuteAsync("file");
        page.Selected!.History[0].Should().Contain("再次出现").And.Contain("第 1、2 轮");
        page.Selected.Data.State.Should().Be(HilIssueState.Open);
        page.Note.Should().Be("转速间隔");
        page.Archived.Should().BeFalse();
        page.Filter.Should().Be(0);
        File.Exists(path).Should().BeTrue();
    }

    [Fact]
    public async Task Recovery_without_a_matching_issue_does_not_select_an_unrelated_record()
    {
        using var host = _ci.Host();
        await host.OpenCiCommand.ExecuteAsync(null);
        host.Ci!.Search = "等待";
        await host.ShowIssuesCommand.ExecuteAsync(null);
        await host.Issues!.SaveCommand.ExecuteAsync(null);
        host.Issues.BackCommand.Execute(null);
        host.CloseCiCommand.Execute(null);

        await _ci.WriteLaterAsync("json");
        await host.OpenCiCommand.ExecuteAsync(null);
        host.Ci!.Search = "转速";
        await host.ShowIssuesCommand.ExecuteAsync(null);
        var page = host.Issues!;
        page.Rows.Should().ContainSingle();
        page.Selected.Should().BeNull();
        page.Notice.Should().Contain("没有对应的跟踪记录");
        page.VerifyCommand.CanExecute("report").Should().BeFalse();
    }

    [Fact]
    public async Task Invalid_storage_or_untrusted_verification_never_overwrites_the_existing_record()
    {
        using var host = _ci.Host();
        await host.OpenCiCommand.ExecuteAsync(null);
        await host.ShowIssuesCommand.ExecuteAsync(null);
        var page = host.Issues!;
        await page.SaveCommand.ExecuteAsync(null);
        var saved = File.ReadAllText(FileName);
        var path = await _ci.WriteLaterAsync("json");
        var report = JsonNode.Parse(File.ReadAllText(path))!;
        report["passed"] = false;
        File.WriteAllText(path, report.ToJsonString());
        await page.VerifyCommand.ExecuteAsync("file");
        page.Notice.Should().Contain("未记录验证");
        File.ReadAllText(FileName).Should().Be(saved);
        var other = new HilIssueStore(FileName);
        var loaded = other.Load();
        other.Save(loaded.Revision, loaded.Items[0] with { Note = "另一窗口" }, default);
        page.Note = "新备注";
        await page.SaveCommand.ExecuteAsync(null);
        page.Notice.Should().Contain("其他窗口");
        page.Dirty.Should().BeTrue();
        other.Load().Items[0].Note.Should().Be("另一窗口");
        page.ResetEditorCommand.Execute(null);
        page.BackCommand.Execute(null);

        var broken = JsonNode.Parse(saved)!;
        broken["items"]![0]!["state"] = (int)HilIssueState.Verified;
        File.WriteAllText(FileName, broken.ToJsonString());
        await host.ShowIssuesCommand.ExecuteAsync(null);
        host.Issues!.Notice.Should().Contain("无法读取");
        host.Issues.SaveCommand.CanExecute(null).Should().BeFalse();
        File.ReadAllText(FileName).Should().Be(broken.ToJsonString());
    }

    public void Dispose() => _ci.Dispose();
}
