using System.IO;
using FluentAssertions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.Core.HIL.Regression;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class HilRegressionTests
{
    [Fact]
    public async Task Relative_and_full_suite_paths_share_a_lock_that_CLI_can_match()
    {
        using var fixture = new HilFailureTrendsTests();
        var run = fixture.Add(true, fingerprint: new string('A', 64), suite: @".\motor.suite.json");
        var full = Path.GetFullPath(run.SuitePath);
        var target = fixture.Add(false, fingerprint: new string('A', 64), suite: full);
        var store = fixture.Store();
        var locked = store.LockBaseline(run, "v1", default);
        using (var stream = File.OpenRead(Directory.GetFiles(fixture.BaselineDirectory, "*.json").Single()))
        {
            var batch = HilRegressionBatch.Read(stream);
            batch.Scope.Should().Be(HilRegressionFile.ScopeFor(full, run.Mode));
            HilRunHistoryStore.MatchesRun(run, batch.Scope, locked).Should().BeTrue();
        }
        using var host = fixture.Host();
        await host.ShowRegressionCommand.ExecuteAsync(null);
        host.Regression!.Scopes.Should().ContainSingle();
        host.Regression.IsLocked.Should().BeTrue();
        store.UnlockBaseline(target, locked.Id);
        store.ReadBaseline(run).Should().BeNull();
    }

    [Fact]
    public void An_existing_relative_path_lock_is_still_readable_and_removable()
    {
        using var fixture = new HilFailureTrendsTests();
        var store = fixture.Store();
        var run = fixture.Add(true);
        var snapshot = store.CaptureSnapshot(run, "v1");
        var key = HilRegressionFile.ScopeFor(run.SuitePath, run.Mode);
        Directory.CreateDirectory(fixture.BaselineDirectory);
        var file = Path.Combine(fixture.BaselineDirectory, key + ".json");
        using (var stream = File.Create(file)) HilRegressionFile.Write(stream, key, snapshot);
        store.ReadBaseline(run)!.Id.Should().Be(snapshot.Id);
        store.UnlockBaseline(run, snapshot.Id);
        File.Exists(file).Should().BeFalse();
    }

    [Fact]
    public async Task A_named_lock_survives_restart_and_history_rotation_without_referencing_original_logs()
    {
        using var fixture = new HilFailureTrendsTests();
        var original = fixture.Add(true);
        using (var host = fixture.Host())
        {
            await host.ShowRegressionCommand.ExecuteAsync(null);
            var panel = host.Regression!;
            panel.BaselineVersion = "v1.0";
            await panel.ToggleLockCommand.ExecuteAsync(null);
            panel.IsLocked.Should().BeTrue(panel.Notice);
        }
        for (var i = 0; i < HilRunHistoryStore.MaxRecords; i++) fixture.Add(false);
        using var reopened = fixture.Host();
        reopened.RunHistory.Should().NotContain(r => r.DetailId == original.DetailId);
        await reopened.ShowRegressionCommand.ExecuteAsync(null);
        var comparison = reopened.Regression!;
        comparison.IsLocked.Should().BeTrue(comparison.Notice);
        comparison.BaselineVersion.Should().Be("v1.0");
        comparison.TargetVersion = "v2.0";
        await comparison.CompareCommand.ExecuteAsync(null);
        comparison.Rows.Should().ContainSingle(comparison.Notice);
        comparison.Rows[0].Status.Should().Be("新增失败");
        comparison.ReportHtml.Should().Contain("v1.0").And.Contain("v2.0").And.NotContain("20 0A");
        comparison.TargetVersion = "v3.0";
        comparison.ReportHtml.Should().BeNull();
        comparison.SaveReportCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task Fixed_and_new_failures_are_both_reported_even_when_both_runs_failed()
    {
        using var fixture = new HilFailureTrendsTests();
        fixture.Add(false);
        fixture.Add(false, edit: c => c with { Steps = [c.Steps[0],
            c.Steps[1] with { Status = StepStatus.Failed }, c.Steps[2] with { Status = StepStatus.Passed }] });
        using var host = fixture.Host();
        await host.ShowRegressionCommand.ExecuteAsync(null);
        var panel = host.Regression!;
        await panel.CompareCommand.ExecuteAsync(null);
        panel.Rows.Select(r => r.Status).Should().BeEquivalentTo("已修复", "新增失败");
        panel.Rows.Single(r => r.Status == "新增失败").Title.Should().Contain("迭代 0");
        host.RunHistory.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(50, 60, true)]
    [InlineData(50, 59, false)]
    [InlineData(100, 119, false)]
    [InlineData(100, 120, true)]
    [InlineData(50, 20, false)]
    public async Task Passing_steps_require_both_delta_thresholds(int before, int after, bool slower)
    {
        using var fixture = new HilFailureTrendsTests();
        fixture.Add(true, edit: c => c with { Steps = [c.Steps[^1] with { ElapsedMs = before }] });
        fixture.Add(true, edit: c => c with { Steps = [c.Steps[^1] with { ElapsedMs = after }] });
        using var host = fixture.Host();
        await host.ShowRegressionCommand.ExecuteAsync(null);
        var panel = host.Regression!;
        await panel.CompareCommand.ExecuteAsync(null);
        panel.Rows.Count.Should().Be(slower ? 1 : 0, panel.Notice);
        panel.ShowAll = true;
        panel.Rows.Single().Status.Should().Be(slower ? "性能退化" : "正常通过");
        panel.Rows.Single().DeltaMs.Should().Be(after - before);
        panel.MinimumMs = "-1";
        await panel.CompareCommand.ExecuteAsync(null);
        panel.ReportHtml.Should().BeNull();
        panel.Notice.Should().Contain("非负整数");
    }

    [Theory]
    [InlineData("expected", "条件变化")]
    [InlineData("skipped", "不可比较")]
    [InlineData("port", "不可比较")]
    [InlineData("iteration", "不可比较")]
    [InlineData("duplicate", "不可比较")]
    [InlineData("case", "不可比较")]
    [InlineData("hidden", "不可比较")]
    public async Task Changed_or_missing_conditions_never_count_as_a_fix(string change, string status)
    {
        using var fixture = new HilFailureTrendsTests();
        fixture.Add(false, edit: c => c with { Steps = [c.Steps[^1]] });
        fixture.Add(true, "new-inputs", edit: c =>
        {
            var step = c.Steps[^1];
            return change switch
            {
                "expected" => c with { Steps = [step with { Expected = "200" }] },
                "skipped" => c with { Steps = [step with { Status = StepStatus.Skipped }] },
                "port" => c with { Steps = [step with { Port = "0x53" }] },
                "iteration" => c with { Steps = [step with { Iteration = 3 }] },
                "duplicate" => c with { Steps = [step, step] },
                "case" => c with { Id = "other", Steps = [step] },
                _ => c with { Steps = [step with { Expected = "secret=abc" }] }
            };
        });
        using var host = fixture.Host();
        await host.ShowRegressionCommand.ExecuteAsync(null);
        var panel = host.Regression!;
        await panel.CompareCommand.ExecuteAsync(null);
        panel.Rows.Should().NotBeEmpty().And.OnlyContain(row => row.Status == status);
        panel.Notice.Should().Contain("输入指纹不同");
        panel.ReportHtml.Should().Contain("输入指纹不同").And.NotContain("secret=abc");
    }

    [Fact]
    public async Task Lock_is_scoped_to_suite_path_and_mode_and_requires_explicit_release()
    {
        using var fixture = new HilFailureTrendsTests();
        fixture.Add(false, suite: "other.suite.json");
        fixture.Add(false, mode: "VirtualEcu");
        var first = fixture.Add(true);
        fixture.Add(false);
        using var host = fixture.Host();
        await host.ShowRegressionCommand.ExecuteAsync(null);
        var panel = host.Regression!;
        panel.Scopes.Should().HaveCount(3);
        panel.TargetVersion = "candidate";
        await panel.ToggleLockCommand.ExecuteAsync(null);
        panel.TargetVersion.Should().Be("candidate");
        var store = fixture.Store();
        Action overwrite = () => store.LockBaseline(first, "another version", default);
        overwrite.Should().Throw<IOException>();
        panel.SelectedScope = panel.Scopes[1];
        await panel.Loading;
        panel.IsLocked.Should().BeFalse();
        panel.Targets.Should().BeEmpty();
        panel.SelectedScope = panel.Scopes[0];
        await panel.Loading;
        panel.IsLocked.Should().BeTrue();
        await panel.ToggleLockCommand.ExecuteAsync(null);
        panel.LockLabel.Should().Be("确认解锁");
        store.ReadBaseline(first).Should().NotBeNull();
        await panel.ToggleLockCommand.ExecuteAsync(null);
        panel.IsLocked.Should().BeFalse();
        store.ReadBaseline(first).Should().BeNull();
        host.RunHistory.Should().HaveCount(4);
    }

    [Fact]
    public async Task Html_escapes_input_hides_paths_and_exports_all_results_even_when_filtered()
    {
        using var fixture = new HilFailureTrendsTests();
        fixture.Add(true);
        fixture.Add(false, edit: c => c with { Name = "<script>sample</script>",
            Steps = [.. c.Steps[..^1], c.Steps[^1] with { Actual = @"C:\private\ecudata.txt" }] });
        var dialogs = Substitute.For<IFileDialogService>();
        var dir = Directory.CreateTempSubdirectory("hil-regression-report-");
        try
        {
            var path = Path.Combine(dir.FullName, "report.html");
            dialogs.ShowSaveDialog(Arg.Any<string>(), ".html", Arg.Any<string?>()).Returns(path);
            using var host = fixture.Host(dialogs);
            await host.ShowRegressionCommand.ExecuteAsync(null);
            var panel = host.Regression!;
            panel.TargetVersion = "<b>FW-2</b>";
            await panel.CompareCommand.ExecuteAsync(null);
            panel.Rows.Should().ContainSingle();
            await panel.SaveReportCommand.ExecuteAsync(null);
            var html = await File.ReadAllTextAsync(path);
            html.Should().Be(panel.ReportHtml).And.Contain("正常通过").And.Contain("新增失败")
                .And.Contain("&lt;script&gt;").And.Contain("&lt;b&gt;FW-2").And.NotContain("<script>")
                .And.NotContain("private").And.NotContain("20 0A").And.NotContain("a.dbc");
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task Incomplete_or_unreadable_runs_cannot_replace_a_baseline()
    {
        using var fixture = new HilFailureTrendsTests();
        fixture.Add(true, cancelled: true);
        fixture.Add(false, error: "timeout");
        fixture.Add(false, fingerprint: null);
        using var host = fixture.Host();
        await host.ShowRegressionCommand.ExecuteAsync(null);
        var panel = host.Regression!;
        panel.Baselines.Should().ContainSingle();
        await panel.ToggleLockCommand.ExecuteAsync(null);
        panel.IsLocked.Should().BeFalse();
        panel.Notice.Should().Contain("输入指纹不可用");
        panel.CompareCommand.CanExecute(null).Should().BeFalse();
        host.CloseRegressionCommand.Execute(null);
        host.ShowRegressionCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public async Task Corrupt_lock_requires_explicit_quarantine_before_picking_a_new_baseline()
    {
        using var fixture = new HilFailureTrendsTests();
        var first = fixture.Add(true);
        fixture.Add(false);
        var store = fixture.Store();
        store.LockBaseline(first, "R1", default);
        var folder = fixture.BaselineDirectory;
        var file = Directory.GetFiles(folder, "*.json").Single();
        await File.WriteAllTextAsync(file, "damaged");
        using var host = fixture.Host();
        await host.ShowRegressionCommand.ExecuteAsync(null);
        var panel = host.Regression!;
        panel.Baseline.Should().BeNull();
        panel.Notice.Should().Contain("损坏");
        await panel.ToggleLockCommand.ExecuteAsync(null);
        File.Exists(file).Should().BeTrue();
        await panel.ToggleLockCommand.ExecuteAsync(null);
        panel.Baseline.Should().NotBeNull();
        File.Exists(file).Should().BeFalse();
        var invalid = Directory.GetFiles(folder, "*.invalid").Single();
        (await File.ReadAllTextAsync(invalid)).Should().Be("damaged");
        await panel.ToggleLockCommand.ExecuteAsync(null);
        panel.IsLocked.Should().BeTrue();
    }

    [Fact]
    public async Task Software_labels_separate_trends_but_allow_version_comparison_with_identical_inputs()
    {
        using var fixture = new HilFailureTrendsTests();
        fixture.Add(true, version: "1.2");
        fixture.Add(false, version: "1.3");
        using var host = fixture.Host();
        await host.ShowTrendsCommand.ExecuteAsync(null);
        host.Trends!.Scopes.Should().HaveCount(2);
        host.Trends.SelectedScope!.Title.Should().Contain("1.3");
        host.CloseTrendsCommand.Execute(null);
        await host.ShowRegressionCommand.ExecuteAsync(null);
        var panel = host.Regression!;
        panel.Scopes.Should().ContainSingle();
        panel.BaselineVersion.Should().Be("1.2");
        panel.TargetVersion.Should().Be("1.3");
        await panel.CompareCommand.ExecuteAsync(null);
        panel.Rows.Single().Status.Should().Be("新增失败");
        panel.Notice.Should().Contain("输入指纹一致");
        panel.Baseline = panel.Baselines[0];
        panel.Targets.Should().BeEmpty();
        panel.ReportHtml.Should().BeNull();
    }

    [Fact]
    public async Task Zero_duration_never_produces_an_invented_relative_slowdown()
    {
        using var fixture = new HilFailureTrendsTests();
        fixture.Add(true, edit: c => c with { Steps = [c.Steps[^1] with { ElapsedMs = 0 }] });
        fixture.Add(true, edit: c => c with { Steps = [c.Steps[^1]] });
        using var host = fixture.Host();
        await host.ShowRegressionCommand.ExecuteAsync(null);
        var panel = host.Regression!;
        await panel.CompareCommand.ExecuteAsync(null);
        panel.Rows.Single().Status.Should().Be("不可比较");
        panel.MinimumPercent = "0";
        await panel.CompareCommand.ExecuteAsync(null);
        panel.Rows.Single().Status.Should().Be("性能退化");
    }
}
