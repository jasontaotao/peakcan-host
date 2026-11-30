using System.IO;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels.Xcp;
using PeakCan.Host.App.Workspace.EntryBaseline;
using PeakCan.Host.App.Workspace.Registry;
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

        // §9.4 禁止只做“类名存在”检查：verification 必须指向**正文真的出现该入口**
        // 的测试类，否则指向错类会静默腐烂（ShowTrace 挂在从不提它的类上仍全绿）。
        // 类名 → 源文件正文，按文件系统扫描，避免手写清单。
        var testsRoot = Path.Combine(Root, "tests", "PeakCan.Host.App.Tests");
        var testClassSources = Directory
            .EnumerateFiles(testsRoot, "*.cs", SearchOption.AllDirectories)
            .Select(path => (Name: Path.GetFileNameWithoutExtension(path), Path: path))
            .Where(x => x.Name!.EndsWith("Tests", StringComparison.Ordinal))
            .GroupBy(x => x.Name!, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key, g => File.ReadAllText(g.First().Path), StringComparer.Ordinal);

        // 手势 → 命令名与 AppShellShortcutLayoutTests 同源：直接读 AppShell.xaml 的
        // KeyBinding，不手写第二份键位表。
        var keyCommands = ReadKeyBindingCommands();

        // §13.2 的合法验收项编号（1..14，见 canoe-workspace-design.md）。
        var validSectionItems = Enumerable.Range(1, 14).ToHashSet();

        baseline.Should().NotBeEmpty();

        var failures = new List<string>();
        foreach (var entry in baseline)
        {
            var v = entry.Verification;
            if (v.StartsWith("13.2#", StringComparison.Ordinal))
            {
                var tail = v["13.2#".Length..];
                if (!int.TryParse(tail, out var itemNo) || !validSectionItems.Contains(itemNo))
                {
                    failures.Add(
                        $"'{entry.OldEntryId}': verification '{v}' 必须是 §13.2 的 1..14 项");
                }

                continue;
            }

            if (!testClassSources.TryGetValue(v, out var source))
            {
                failures.Add($"'{entry.OldEntryId}': verification '{v}' 不是已存在的测试类");
                continue;
            }

            var needle = VerificationNeedle(entry.OldEntryId, keyCommands);
            if (needle is null)
            {
                failures.Add(
                    $"'{entry.OldEntryId}': 无法解析该入口应出现的标识"
                    + "（key:* 手势在 AppShell.xaml 里没有对应 KeyBinding）");
                continue;
            }

            if (!source.Contains(needle, StringComparison.Ordinal))
            {
                failures.Add(
                    $"'{entry.OldEntryId}': 指向 {v}，但该测试类正文没有出现 '{needle}'——"
                    + "verification 必须指向真正执行该入口的测试（§9.4）");
            }
        }

        // 用 Assert.True 而不是 Should().BeEmpty()：后者只打印第一条，
        // 门禁腐烂时一次看到全部错指向，修起来才知道范围。
        Assert.True(
            failures.Count == 0,
            "§9.4：verification 是可执行的覆盖证明，不是类名存在性检查。\n"
            + string.Join("\n", failures));
    }

    private static readonly XNamespace PresentationNamespace =
        "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    /// <summary>从 AppShell.xaml 的 KeyBinding 读「手势 → 命令名」映射。</summary>
    private static Dictionary<string, string> ReadKeyBindingCommands()
    {
        var doc = XDocument.Load(AppShellXaml);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var binding in doc.Descendants(PresentationNamespace + "KeyBinding"))
        {
            var match = Regex.Match(
                (string?)binding.Attribute("Command") ?? "",
                @"^\{Binding\s+([A-Za-z_][A-Za-z0-9_]*)\s*\}$");
            if (!match.Success) continue;

            map[GestureKey(
                (string?)binding.Attribute("Key"),
                (string?)binding.Attribute("Modifiers"))] = match.Groups[1].Value;
        }

        return map;
    }

    private static string GestureKey(string? key, string? modifiers)
        => $"{(key ?? "").ToUpperInvariant()}|{NormalizeModifiers(modifiers)}";

    private static string NormalizeModifiers(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";

        return string.Join(",", raw
            .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(m => m.ToLowerInvariant() switch
            {
                "ctrl" or "control" => "Control",
                "shift" => "Shift",
                "alt" => "Alt",
                "win" or "windows" => "Windows",
                var other => other,
            })
            .OrderBy(m => m, StringComparer.Ordinal));
    }

    /// <summary>入口 id → 被指测试类正文里必须出现的标识（§9.4 覆盖证明）。</summary>
    private static string? VerificationNeedle(
        string oldEntryId, IReadOnlyDictionary<string, string> keyCommands)
    {
        var separator = oldEntryId.IndexOf(':');
        if (separator <= 0) return null;

        var kind = oldEntryId[..separator];
        var rest = oldEntryId[(separator + 1)..];

        switch (kind)
        {
            case "cmd":
                // Style Setter 生成的入口（cmd:ActivateCommand）本身就以 Command 结尾。
                return rest.EndsWith("Command", StringComparison.Ordinal) ? rest : rest + "Command";
            case "pref":
            case "click":
            case "tab":
            case "righttab":
                return rest;
            case "window":
                return "WindowKey." + rest;
            case "key":
                var lastPlus = rest.LastIndexOf('+');
                var rawModifiers = lastPlus < 0 ? "" : rest[..lastPlus];
                var rawKey = rest[(lastPlus + 1)..];
                var key = rawKey.Length == 1 && char.IsDigit(rawKey[0]) ? "D" + rawKey : rawKey;
                return keyCommands.GetValueOrDefault(GestureKey(key, rawModifiers));
            default:
                return null;
        }
    }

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

    // ---------------------------------------------------------------------
    // §9.4 覆盖性对账：migrated / pending 两态 + 现状位置。
    // ---------------------------------------------------------------------

    [Fact]
    public void Every_View_Location_In_The_Entry_Map_Exists_In_The_View_Catalog()
    {
        // D6：生产 DI（AppHostBuilder）一定注入 XCP，目录因此恒有 8 个视图。
        // 不注入 XCP 只能把 xcp.realtime 写成白名单例外——那正是本测试要避免的。
        var catalog = WorkspaceViewCatalog.Build(AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel()));
        var known = catalog.All.Select(d => d.ViewTypeId).ToHashSet(StringComparer.Ordinal);

        // D1：只对 migrated 条目做目录校验。pending 的 7 个视图本批尚未注册，
        // 其约束由 Pending_Entries_... 测试保证（newLocation 未改名 + currentLocation 有值）。
        var baseline = EntryBaselineStore.Load(EntryMapJson);
        var migratedViewIds = baseline
            .Where(e => e.MigrationStatus == "migrated")
            .Select(e => e.NewLocation)
            .Where(l => l.StartsWith("view:", StringComparison.Ordinal))
            .Select(l => l["view:".Length..].Split('#')[0])
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // D4 非空守卫：不是"集合非空"了事，而是断言 8 个已注册视图都至少有一条
        // migrated 入口——status 拼错或过滤条件写错时循环会空转，测试恒绿。
        string[] expectedViewIds =
            ["dbc", "replay", "script", "send", "signal.data", "stats", "trace", "xcp.realtime"];
        known.Should().BeEquivalentTo(expectedViewIds,
            "生产形状的视图目录恰好是 8 个已注册视图（含 XCP）");
        migratedViewIds.Should().Contain(expectedViewIds,
            "8 个已注册视图都必须至少有一条标记 migrated 的入口，否则本测试的循环是空转的");

        foreach (var raw in migratedViewIds)
        {
            known.Should().Contain(raw,
                $"入口映射声明了 view:{raw}，但视图目录里没有该 viewTypeId；"
                + "目录是唯一入口来源（§4.1），映射不得指向不存在的视图");
        }
    }

    [Fact]
    public void Pending_Entries_Keep_Their_View_Target_And_Record_Current_Location()
    {
        var baseline = EntryBaselineStore.Load(EntryMapJson);
        var pending = baseline.Where(e => e.MigrationStatus == "pending").ToList();

        // D4 守卫：MigrationStatus 字段缺失或全填 migrated 时集合为空，
        // 下面的 foreach 一次都不执行，测试会恒绿。
        // 这里**不钉死条数**：pending 的条数取决于未迁视图各有几个入口，
        // 后续批次迁走一个视图或把它标成 wontfix，精确计数就会变成假红。
        // 真正的不变量在下面：每条 pending 都保留 view:* 最终目标并记录现状。
        pending.Should().NotBeEmpty("pending 集合为空时本测试恒真，无法证明任何事");

        // 评审 B7：不得把 view:* 改名 command:* 来"修对账"——那会丢最终目标。
        foreach (var entry in pending)
        {
            entry.NewLocation.Should().StartWith("view:",
                $"'{entry.OldEntryId}' 标为 pending 但 newLocation 不是视图——"
                + "最终目标必须保留，现状用 currentLocation 记录（§9.4）");
            entry.CurrentLocation.Should().NotBeNullOrWhiteSpace(
                $"'{entry.OldEntryId}' 标为 pending 必须给出当前归属");
        }

        // **不钉死 pending 覆盖哪些视图 id**：后续批次迁走一个视图或把它标成
        // wontfix，精确集合就会变成假红——与已撤掉的 HaveCount(14) 同一类错误。
        // 这里只要求 pending 至少指向一个最终目标视图；单条的 view:* 形状由上面循环保证。
        pending.Select(e => e.NewLocation["view:".Length..].Split('#')[0])
            .Distinct(StringComparer.Ordinal)
            .Should().NotBeEmpty("pending 必须至少声明一个最终目标视图");

        // D2 实测裁决：record 不是独立窗口（WindowKey 里没有 Record），
        // 它现在是工具栏开关 + 底部停靠面板；写成 window:Record 是假现状。
        baseline.Single(e => e.OldEntryId == "cmd:IsRecordingPanelOpen")
            .CurrentLocation.Should().Be("panel:recording");
        baseline.Single(e => e.OldEntryId == "key:Control+R")
            .CurrentLocation.Should().Be("panel:recording#toggle");

        // 其余 pending 窗口入口：现状就是 id 里的那个 WindowKey。
        foreach (var entry in pending.Where(e => e.OldEntryId.StartsWith("window:", StringComparison.Ordinal)))
            entry.CurrentLocation.Should().Be(entry.OldEntryId);
    }

    [Fact]
    public void Every_Entry_Has_A_Migration_Status_And_Current_Location()
    {
        // 覆盖性守卫：73 条入口必须逐条归类；任何一条留空都意味着
        // "已覆盖"的合计是算出来的、不是记录下来的。
        var baseline = EntryBaselineStore.Load(EntryMapJson);

        baseline.Should().NotBeEmpty();
        // spec §9.4 允许三态：migrated / pending / wontfix。测试不得比 spec 更窄——
        // 后续批次把某个入口合法标为 wontfix 时，这条断言不应把它当成"数据写错"。
        string[] allowedStatuses = ["migrated", "pending", "wontfix"];
        baseline.Should().OnlyContain(e => allowedStatuses.Contains(e.MigrationStatus),
            "migrationStatus 只能是 spec §9.4 的 migrated / pending / wontfix 之一，不得留空或自造第四态");
        baseline.Should().OnlyContain(e => !string.IsNullOrWhiteSpace(e.CurrentLocation),
            "每条入口都要记录它当前真实所在");

        // 覆盖性守卫：73 条入口一条都不能漏。上面两条 OnlyContain 只证明"每条的取值合法"，
        // 若整个文件被误清空或整体重标，它们仍可能通过；这里钉住条目总数与"两种主要状态
        // 都真实存在"。**不钉死各状态的精确条数**——`wontfix` 是 spec 允许的合法状态，
        // 后续批次把某个入口改成 wontfix 时，精确计数会变成假红（本测试第一版就犯了这个错）。
        baseline.Should().HaveCount(73, "入口基线是 73 条机器可读记录（§9.4），增删必须同步改这里");
        baseline.Should().Contain(e => e.MigrationStatus == "migrated",
            "必须至少有一条已迁入记录，否则 migrated 相关断言全部空转");
        baseline.Should().Contain(e => e.MigrationStatus == "pending",
            "必须至少有一条待迁入记录，否则 pending 相关断言全部空转");
    }

    [Fact]
    public void Migrated_Entries_Record_Their_Target_As_Current_Location()
    {
        // D2 规则：command/modal/pref 与已注册视图都已迁入停靠树/命令层，
        // 现状即最终目标。反向叙述写在 Pending 测试里。
        var migrated = EntryBaselineStore.Load(EntryMapJson)
            .Where(e => e.MigrationStatus == "migrated").ToList();

        migrated.Should().NotBeEmpty("migrated 集合为空时本测试恒真");
        migrated.Should().OnlyContain(e => e.CurrentLocation == e.NewLocation,
            "已迁入口的当前归属应等于最终目标（D2）");
        migrated.Should().OnlyContain(e =>
                e.NewLocation.StartsWith("command:", StringComparison.Ordinal)
                || e.NewLocation.StartsWith("modal:", StringComparison.Ordinal)
                || e.NewLocation.StartsWith("pref:", StringComparison.Ordinal)
                || e.NewLocation.StartsWith("view:", StringComparison.Ordinal),
            "migrated 的新目标只允许命令/模态/偏好或已注册视图");
    }

    [Fact]
    public void Verification_Is_Semantically_Related_To_The_Entry()
    {
        // 评审 B3：只验名字存在不够。禁止把非连接类入口挂到 §13.2 的
        // Start/Stop（#8）或资源恢复（#7）这类全局项上。
        // 注意：本测试**不按 migrationStatus 过滤**——挂错全局项与是否已迁移无关。
        var baseline = EntryBaselineStore.Load(EntryMapJson);
        var globalOnlyItems = new[] { "13.2#7", "13.2#8", "13.2#10" };

        static bool IsExempt(string id)
            => id.Contains("Connect", StringComparison.OrdinalIgnoreCase)
               || id.Contains("Disconnect", StringComparison.OrdinalIgnoreCase)
               || id.Contains("Session", StringComparison.OrdinalIgnoreCase);

        // 与 offenders 共用同一条过滤链：先取"挂在全局项上的 menu/toolbar/shortcut"，
        // 再分豁免/非豁免两类。守卫断言的是**豁免类非空**——若 kind 过滤或
        // globalOnlyItems 被改坏，两类会同时为空，下面两条断言都会红，
        // 而不是"offenders 为空 → 恒真通过"。
        var candidates = baseline
            .Where(e => e.EntryKind is "menu" or "toolbar" or "shortcut")
            .Where(e => globalOnlyItems.Contains(e.Verification))
            .ToList();

        var exempt = candidates.Where(e => IsExempt(e.OldEntryId)).ToList();
        var offenders = candidates.Where(e => !IsExempt(e.OldEntryId)).ToList();

        exempt.Should().NotBeEmpty(
            "过滤链自身必须仍然命中数据：Connect/Disconnect/Session 仍合法挂全局 13.2 项。"
            + "两类同时为空说明 kind 或 globalOnlyItems 条件写坏，'offenders 为空'会变成恒真");
        offenders.Should().BeEmpty(
            "这些入口与全局 Start/Stop 或资源恢复无关，挂到对应 13.2 项是假覆盖；"
            + "应改指具体测试类或语义相符的验收项");
    }

    [Fact]
    public void Source_Evidence_Matches_The_Extractor()
    {
        // D7：XAML 换壳会让手写行号整体偏移，既有测试只按 OldEntryId 对账，
        // 行号腐烂是静默的。sourceEvidence 的权威源只能是提取器输出。
        var extracted = ShellEntryExtractor.Extract(AppShellXaml, ViewSwitchFlow, AppShellVm)
            .ToDictionary(e => e.OldEntryId, e => e.SourceEvidence, StringComparer.Ordinal);
        var baseline = EntryBaselineStore.Load(EntryMapJson);

        baseline.Should().NotBeEmpty();
        var mismatches = new List<string>();
        foreach (var entry in baseline)
        {
            if (!extracted.TryGetValue(entry.OldEntryId, out var expected))
            {
                mismatches.Add($"{entry.OldEntryId}: 源码里已不存在（由 stale 对账测试报告）");
                continue;
            }
            if (!string.Equals(expected, entry.SourceEvidence, StringComparison.Ordinal))
                mismatches.Add($"{entry.OldEntryId}: baseline={entry.SourceEvidence}, extractor={expected}");
        }

        mismatches.Should().BeEmpty(
            "sourceEvidence 必须由 ShellEntryExtractor 回填；手写行号会随源码改动静默腐烂");
    }
}
