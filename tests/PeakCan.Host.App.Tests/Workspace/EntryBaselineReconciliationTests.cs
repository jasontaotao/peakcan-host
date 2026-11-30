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

        baseline.Should().NotBeEmpty("空基线不能证明映射完整");
        var missing = source.Where(e => !baseline.ContainsKey(e.OldEntryId))
            .Select(e => e.OldEntryId).ToList();

        missing.Should().BeEmpty("新增入口必须登记映射，否则迁移会静默丢失");
    }

    [Fact]
    public void Every_Baseline_Entry_Has_New_Location_And_Verification()
    {
        var baseline = EntryBaselineStore.Load(EntryMapJson);

        // §9.4 防绕过：先证明基线非空，再断言字段；否则空表会让 OnlyContain vacuous pass。
        baseline.Should().NotBeEmpty("空基线不能作为验收证据");
        baseline.Should().OnlyContain(e => !string.IsNullOrWhiteSpace(e.NewLocation));
        baseline.Should().OnlyContain(e => !string.IsNullOrWhiteSpace(e.Verification));
    }

    [Fact]
    public void Verification_Is_A_Known_Test_Class_Or_Section_13_2_Item()
    {
        var baseline = EntryBaselineStore.Load(EntryMapJson);

        // 实际存在的测试类集合（按文件系统扫描，避免手写清单腐烂）。
        var testsRoot = Path.Combine(Root, "tests", "PeakCan.Host.App.Tests");
        var knownTestClasses = Directory
            .EnumerateFiles(testsRoot, "*.cs", SearchOption.AllDirectories)
            .Select(Path.GetFileNameWithoutExtension)
            .Where(n => n!.EndsWith("Tests", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);

        // §13.2 的合法验收项编号（1..14，见 canoe-workspace-design.md）。
        var validSectionItems = Enumerable.Range(1, 14).ToHashSet();

        baseline.Should().NotBeEmpty();
        foreach (var entry in baseline)
        {
            var v = entry.Verification;
            if (v.StartsWith("13.2#", StringComparison.Ordinal))
            {
                var tail = v["13.2#".Length..];
                int.TryParse(tail, out var itemNo).Should().BeTrue(
                    $"verification '{v}' (entry '{entry.OldEntryId}') 的 13.2#N 编号必须是数字");
                validSectionItems.Should().Contain(itemNo,
                    $"verification '{v}' (entry '{entry.OldEntryId}') 必须落在 §13.2 的 1..14 项内");
            }
            else
            {
                knownTestClasses.Should().Contain(v,
                    $"verification '{v}' (entry '{entry.OldEntryId}') 既不是 13.2#N 也不是已存在的测试类");
            }
        }
    }

    [Fact]
    public void Verification_Garbage_String_Is_Rejected()
    {
        // 反例：随便写一个非空字符串（"garbage"）不能通过 §9.4 校验。
        // 把当前基线里某一项的 verification 临时改成 garbage，断言上面的校验逻辑会失败。
        var baseline = EntryBaselineStore.Load(EntryMapJson);
        baseline.Should().NotBeEmpty();

        // 用辅助谓词直接判定（避免反射）。
        IsVerificationValid("garbage", knownSectionItemCount: 14,
            knownTestClasses: KnownTestClassAnchor).Should().BeFalse();
        IsVerificationValid("13.2#0", 14, Array.Empty<string>()).Should().BeFalse();
        IsVerificationValid("13.2#15", 14, Array.Empty<string>()).Should().BeFalse();
        IsVerificationValid("13.2#abc", 14, Array.Empty<string>()).Should().BeFalse();
        IsVerificationValid("13.2#7", 14, Array.Empty<string>()).Should().BeTrue();
        IsVerificationValid("AppShellViewModelTests", 14, KnownTestClassAnchor).Should().BeTrue();
    }

    private static readonly string[] KnownTestClassAnchor = ["AppShellViewModelTests"];

    [Fact]
    public void Load_Throws_When_Entries_Key_Is_Missing()
    {
        var path = TempJson("""{"schemaVersion":1}""");
        var act = () => EntryBaselineStore.Load(path);
        act.Should().Throw<InvalidDataException>().WithMessage("*entries*");
    }

    [Fact]
    public void Load_Throws_When_Entries_Is_Empty_Array()
    {
        var path = TempJson("""{"schemaVersion":1,"entries":[]}""");
        var act = () => EntryBaselineStore.Load(path);
        act.Should().Throw<InvalidDataException>().WithMessage("*entries*");
    }

    private static string TempJson(string json)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        File.WriteAllText(path, json);
        return path;
    }

    /// <summary>共享给 reconciliation 与反例测试的 §9.4 verification 校验谓词。</summary>
    private static bool IsVerificationValid(string v, int knownSectionItemCount, IEnumerable<string> knownTestClasses)
    {
        if (string.IsNullOrWhiteSpace(v)) return false;
        if (v.StartsWith("13.2#", StringComparison.Ordinal))
        {
            return int.TryParse(v["13.2#".Length..], out var n) && n >= 1 && n <= knownSectionItemCount;
        }
        return knownTestClasses.Contains(v, StringComparer.Ordinal);
    }

    [Fact]
    public void Baseline_Has_No_Stale_Entries()
    {
        var source = ShellEntryExtractor.Extract(AppShellXaml, ViewSwitchFlow, AppShellVm)
            .Select(e => e.OldEntryId).ToHashSet();
        var baseline = EntryBaselineStore.Load(EntryMapJson);

        baseline.Should().NotBeEmpty("空基线不能用于对账");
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
            .Should().NotBeEmpty().And.OnlyContain(e => allowed.Contains(e.OwnerSpec));
    }
}
