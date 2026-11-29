using System.IO;
using FluentAssertions;
using PeakCan.Host.App.Workspace.EntryBaseline;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class EntryBaselineReconciliationTests
{
    // 仓库里没有共享的 RepoPaths 类；各测试自带 FindRepoRoot（见 AppShellViewLayoutTests:203）。
    private static readonly string Root = FindRepoRoot();
    private static string AppShellXaml => Path.Combine(Root, "src", "PeakCan.Host.App", "AppShell.xaml");
    private static string ViewSwitchFlow => Path.Combine(Root, "src", "PeakCan.Host.App", "ViewModels", "AppShellViewModel", "ViewSwitchFlow.cs");
    private static string AppShellVm => Path.Combine(Root, "src", "PeakCan.Host.App", "ViewModels", "AppShellViewModel.cs");
    private static string EntryMapJson => Path.Combine(Root, "docs", "superpowers", "specs", "2026-11-29-canoe-workspace-entry-map.json");

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("找不到 PeakCan.Host.slnx");
    }

    [Fact]
    public void Every_Source_Entry_Has_A_Mapped_Baseline_Entry()
    {
        var source = ShellEntryExtractor.Extract(AppShellXaml, ViewSwitchFlow, AppShellVm);
        var baseline = EntryBaselineStore.Load(EntryMapJson).ToDictionary(e => e.OldEntryId);

        var missing = source.Where(e => !baseline.ContainsKey(e.OldEntryId))
            .Select(e => e.OldEntryId).ToList();

        missing.Should().BeEmpty("新增入口必须登记映射，否则迁移会静默丢失");
    }

    [Fact]
    public void Every_Baseline_Entry_Has_New_Location_And_Verification()
    {
        var baseline = EntryBaselineStore.Load(EntryMapJson);

        baseline.Should().OnlyContain(e => !string.IsNullOrWhiteSpace(e.NewLocation));
        baseline.Should().OnlyContain(e => !string.IsNullOrWhiteSpace(e.Verification));
    }

    [Fact]
    public void Baseline_Has_No_Stale_Entries()
    {
        var source = ShellEntryExtractor.Extract(AppShellXaml, ViewSwitchFlow, AppShellVm)
            .Select(e => e.OldEntryId).ToHashSet();
        var baseline = EntryBaselineStore.Load(EntryMapJson);

        baseline.Where(e => !source.Contains(e.OldEntryId))
            .Select(e => e.OldEntryId).Should().BeEmpty("已删除的入口要从基线移除");
    }

    [Fact]
    public void Owner_Spec_Is_One_Of_The_Known_Eight()
    {
        string[] allowed =
        [
            "total",
            "trace-replay-signal",
            "send-bench",
            "traceviewer-nm-ai",
            "uds",
            "xcp",
            "hil-script",
            "dbc-stats-record",
        ];
        EntryBaselineStore.Load(EntryMapJson)
            .Should().OnlyContain(e => allowed.Contains(e.OwnerSpec));
    }
}
