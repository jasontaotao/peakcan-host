using System.IO;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.Tests.ViewModels.Bench;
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

            // verification 支持两种形态：类名（旧格式）与 类名.方法名。
            // 方法级是 §9.4 的收紧：类里出现关键词不等于这个方法断言了它。
            var dot = v.IndexOf('.');
            var className = dot < 0 ? v : v[..dot];
            var methodName = dot < 0 ? null : v[(dot + 1)..];

            if (!testClassSources.TryGetValue(className, out var source))
            {
                failures.Add($"'{entry.OldEntryId}': verification '{v}' 不是已存在的测试类");
                continue;
            }

            string? methodBody = null;
            if (methodName is not null)
            {
                methodBody = MethodBody(source, methodName);
                if (methodBody is null)
                {
                    failures.Add(
                        $"'{entry.OldEntryId}': verification '{v}' 指的方法不存在——"
                        + "方法级校验必须同时命中类名与方法体，不能只写类名");
                    continue;
                }
            }

            var evidence = methodBody ?? source;

            // sourceRetired 的记录（window:Uds、nested 页签）证明的是「旧入口迁到了
            // 哪个视图」，旧符号已从源码删除（WindowKey.Uds 没了），拿它做 needle
            // 只会永远失败。改为要求：指名的测试里真的出现了**目标视图 ID**。
            if (entry.SourceRetired == true)
            {
                var target = entry.NewLocation.StartsWith("view:", StringComparison.Ordinal)
                    ? entry.NewLocation["view:".Length..]
                    : null;
                if (target is null || !evidence.Contains(target, StringComparison.Ordinal))
                {
                    failures.Add(
                        $"'{entry.OldEntryId}': sourceRetired 记录指向 {v}，"
                        + $"但该方法正文没有出现目标视图 '{target}'——verification 必须证明迁移终点");
                }
                continue;
            }

            var needle = VerificationNeedle(entry.OldEntryId, keyCommands);
            if (needle is null)
            {
                failures.Add(
                    $"'{entry.OldEntryId}': 无法解析该入口应出现的标识"
                    + "（key:* 手势在 AppShell.xaml 里没有对应 KeyBinding，"
                    + "或 tab:* 标签名不在 TabCommandName 映射表里）");
                continue;
            }

            // cmd: 前缀的条目多数是 [RelayCommand] 生成的 XxxCommand，但少数其实是
            // 属性（cmd:IsRecordingPanelOpen 绑在 ToggleButton.IsChecked 上）。
            // 两种都接受：正文出现任一形式即算命中。
            var accepted = new[] { needle };
            if (entry.OldEntryId.StartsWith("cmd:", StringComparison.Ordinal)
                && needle.EndsWith("Command", StringComparison.Ordinal))
            {
                accepted = [needle, needle[..^"Command".Length]];
            }

            if (!accepted.Any(n => evidence.Contains(n, StringComparison.Ordinal)))
            {
                failures.Add(
                    $"'{entry.OldEntryId}': 指向 {v}，但该测试正文没有出现 "
                    + $"'{string.Join("' 或 '", accepted)}'——"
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

    /// <summary>
    /// 取测试方法的正文（含大括号）。找不到同名方法返回 null。
    /// 只做测试源码的朴素大括号匹配：方法体里没有字符串化的大括号，够用。
    /// </summary>
    internal static string? MethodBody(string source, string methodName)
    {
        var index = 0;
        while ((index = source.IndexOf(methodName, index, StringComparison.Ordinal)) >= 0)
        {
            var after = index + methodName.Length;
            while (after < source.Length && source[after] is ' ' or '\t') after++;
            if (after >= source.Length || source[after] != '(')
            {
                index = after;
                continue;
            }

            // 排除调用点：声明行必须带返回类型/修饰符。
            var lineStart = source.LastIndexOf('\n', index);
            var declarationPrefix = source[(lineStart + 1)..index];
            if (!declarationPrefix.Contains("void", StringComparison.Ordinal)
                && !declarationPrefix.Contains("Task", StringComparison.Ordinal)
                && !declarationPrefix.Contains("bool", StringComparison.Ordinal))
            {
                index = after;
                continue;
            }

            var open = source.IndexOf('{', after);
            if (open < 0) return null;

            var depth = 0;
            for (var i = open; i < source.Length; i++)
            {
                if (source[i] == '{') depth++;
                else if (source[i] == '}')
                {
                    depth--;
                    if (depth == 0) return source[open..(i + 1)];
                }
            }

            return null;
        }

        return null;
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
                // 少数 cmd: 条目其实是**属性**而非命令（cmd:IsRecordingPanelOpen 绑在
                // ToggleButton.IsChecked 上），给它加 Command 后缀会指向不存在的符号。
                // 无法凭 ID 区分时，调用方会拿到一个不存在的 needle 并报错——宁可报错，
                // 也不要放过假覆盖。
                return rest.EndsWith("Command", StringComparison.Ordinal) ? rest : rest + "Command";
            case "pref":
            case "click":
                return rest;
            // tab / righttab 的旧 ID 是中文标签名（"追踪"、"脚本"）或缩写（"Dbc"）。
            // 直接用标签名做 needle 会命中几百处无关文本（"Dbc" 在测试里出现 200+ 次），
            // 等于没校验。真正能证明"这个标签被打开过"的是它绑定的命令名。
            case "tab":
            case "righttab":
                return TabCommandName(rest);
            case "window":
                // sourceRetired 的窗口入口（window:Uds）已经没有 WindowKey 常量了，
                // 它证明的是「旧窗口迁到了哪个视图」——needle 用目标视图 ID，
                // 而 verification 指向的测试必须真的断言过那个视图。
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

    /// <summary>
    /// 标签名 → 打开它的命令名。旧基线的标签 ID 有三种写法：
    /// 英文缩写（<c>Dbc</c>）、全大写（<c>XCP</c>）、中文标签（<c>追踪</c>）。
    /// 三者最终都对应 <c>Show{Name}Command</c>。
    /// </summary>
    private static string? TabCommandName(string raw) => raw switch
    {
        "追踪" or "Trace" => "ShowTraceCommand",
        "DBC" or "Dbc" => "ShowDbcCommand",
        "回放" or "Replay" => "ShowReplayCommand",
        "脚本" or "Script" => "ShowScriptCommand",
        "XCP" or "Xcp" => "ShowXcpCommand",
        "发送" or "Send" => "ShowSendCommand",
        "信号" or "Signals" or "Signal" => "ShowSignalsCommand",
        "统计" or "Stats" => "ShowStatsCommand",
        // 未知标签名：返回 null 让调用方报「无法解析」，而不是退回裸词做假覆盖。
        _ => null,
    };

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

        // §3.4：迁移**删掉**的旧入口（window:Uds）与**从来没有独立入口**的拆分产物
        // （uds.did 之类 nested 页签）在源码里提取不到，但它们必须留在基线里——
        // 否则「旧窗口的每个页签迁到哪去了」这个审计问题就没人能回答了。
        // 这类记录用 sourceRetired 显式标记；没标记的才按「已删除的脏数据」判。
        var retired = baseline.Where(e => e.SourceRetired == true)
            .Select(e => e.OldEntryId).ToHashSet(StringComparer.Ordinal);

        retired.Should().NotBeEmpty(
            "4b 删了 UdsWindow，window:Uds 与 5 个 nested 页签必须以 sourceRetired 保留");

        // 反向：标了 sourceRetired 的，源码里**确实**不该再有——否则是标记写错了，
        // 会掩盖「其实入口还在」这种情况。
        retired.Intersect(source).Should().BeEmpty(
            "sourceRetired 记录声称旧入口已删除，但提取器仍能提取到它——标记与事实不符");

        baseline.Where(e => !source.Contains(e.OldEntryId) && e.SourceRetired != true)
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
        // D6：生产 DI（AppHostBuilder）一定注入 XCP 与 Bench，目录才是生产形状。
        // 不注入只能写成白名单例外——那正是本测试要避免的。
        using var bench = new PeakCan.Host.App.Tests.ViewModels.Bench.BenchPanelHarness();
        var catalog = WorkspaceViewCatalog.Build(
            AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel(), benchVm: bench.Vm),
            aiVm: AppShellViewModelTests.NewAiConversationVm());
        var known = catalog.All.Select(d => d.ViewTypeId).ToHashSet(StringComparer.Ordinal);

        // D1：只对 migrated 条目做目录校验。8a 完成后 pending 归零
        // （Pending_Entries_Are_Empty 守卫）；wontfix 仍是合法状态，但不对目录作要求。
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
        [
            "dbc", "replay", "script", "send", "signal.data", "signal.graphics", "stats", "trace",
            "xcp.realtime",
            // 4b：UDS 一族 6 个视图。
            "uds.session", "uds.did", "uds.routine", "uds.dtc", "uds.flash", "uds.logAnalysis",
            // 4e-1：AI 分析（默认收起）。
            "ai",
            // 第 6 批：Bench 停靠视图 + MultiFrame 浮动视图。
            "bench", "multiframe",
            // 6b：录制从底部 Expander 迁入右栏停靠视图。
            "record",
            // 7：HIL 与 ECU 编辑器从独立窗口迁入工作区浮动视图。
            "hil", "ecu.editor",
            // 8a：TraceViewer 从独立窗口迁入工作区浮动视图。
            "traceviewer",
        ];
        known.Should().BeEquivalentTo(expectedViewIds,
            "生产形状的视图目录恰好是 22 个已注册视图（含 XCP、UDS 6、AI、Bench、MultiFrame、Record、HIL、ECU Editor、TraceViewer）");

        // 4b 裁决：不要求每个视图都有一条自己的入口记录。
        // UDS 6 个视图在旧外壳里共用「UDS 诊断」一个菜单 + 一个窗口，
        // 拆开后 uds.did / uds.routine / uds.dtc / uds.flash / uds.logAnalysis
        // 从来没有独立的旧入口——为它们编记录会让基线变成"实现清单"，
        // 而 §9.4 要求它记录的是「旧入口迁到哪」。真正的守卫是下面的
        // 反向检查（基线指向的视图必须存在）+ Every_Catalog_View_Has_A_Menu_Entry。
        migratedViewIds.Should().Contain(
            ["dbc", "replay", "script", "send", "signal.data", "signal.graphics", "stats", "trace",
             "xcp.realtime", "uds.session", "bench", "multiframe", "hil", "ecu.editor", "traceviewer"],
            "这些视图在旧外壳里各有独立入口，必须有 migrated 记录，否则循环空转");

        foreach (var raw in migratedViewIds)
        {
            known.Should().Contain(raw,
                $"入口映射声明了 view:{raw}，但视图目录里没有该 viewTypeId；"
                + "目录是唯一入口来源（§4.1），映射不得指向不存在的视图");
        }
    }

    [Fact]
    public void Every_Catalog_View_Has_A_Menu_Entry_That_Opens_It()
    {
        // §4.1 的「菜单由目录生成」在本批是豁免项（菜单仍手写）。豁免的代价是
        // 没有任何机制阻止「注册了新视图但忘记加菜单项」——用户从「视图」菜单
        // 打不开它，而所有测试照绿。这条守卫补上单向检查：
        // 目录里的每个视图，XAML 菜单里必须有打开它的命令。
        //
        // 不检查反方向：菜单里还有连接、最近会话等非视图命令，
        // 目录里本来就没有，不为它们编造视图记录。
        var catalog = WorkspaceViewCatalog.Build(AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel()),
            aiVm: AppShellViewModelTests.NewAiConversationVm());

        var doc = XDocument.Load(AppShellXaml);
        var menuCommands = doc.Descendants(PresentationNamespace + "MenuItem")
            .Select(m => (string?)m.Attribute("Command") ?? "")
            .Select(c =>
            {
                var match = Regex.Match(c, @"^\{Binding\s+([A-Za-z_][A-Za-z0-9_]*)\s*\}$");
                return match.Success ? match.Groups[1].Value : "";
            })
            .Where(c => c.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

        // 视图 ID → 打开它的菜单命令。新增视图时必须同时更新这里与菜单；
        // 漏改菜单会让下面的断言红，这正是守卫的意图。
        var openCommandByView = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["trace"] = "ShowTraceCommand",
            ["dbc"] = "ShowDbcCommand",
            ["replay"] = "ShowReplayCommand",
            ["script"] = "ShowScriptCommand",
            ["xcp.realtime"] = "ShowXcpCommand",
            ["send"] = "ShowSendCommand",
            ["signal.data"] = "ShowSignalsCommand",
            ["signal.graphics"] = "ShowSignalGraphicsCommand",
            ["stats"] = "ShowStatsCommand",
            // 6b：录制视图从底部 Expander 迁入右栏，菜单项与工具栏共用切换命令。
            ["record"] = "ToggleRecordingPanelCommand",
            // 4b：UDS 拆成 6 个视图。「UDS 诊断」是复合入口，只开会话/DID/DTC。
            // 其余三个各有独立菜单项（§3.3 末句）——**必须指到各自的命令**：
            // 首版把它们全映射到 ShowUdsCommand，而复合入口并不打开它们，
            // 于是「命令名存在」通过了、「用户能到达」没有。守卫的价值在于
            // 后者，所以这里逐视图指到真正打开它的那个命令。
            ["uds.session"] = "ShowUdsCommand",
            ["uds.did"] = "ShowUdsCommand",
            ["uds.dtc"] = "ShowUdsCommand",
            ["uds.routine"] = "ShowUdsRoutineCommand",
            ["uds.flash"] = "ShowUdsFlashCommand",
            ["uds.logAnalysis"] = "ShowUdsLogAnalysisCommand",
            // 4e-1：ai 视图默认收起，菜单是它唯一入口。
            ["ai"] = "ShowAiViewCommand",
            // 第 6 批：旧窗口入口迁到视图后，菜单命令必须仍能到达。
            ["bench"] = "ShowBenchPanelCommand",
            ["multiframe"] = "OpenMultiFrameCommand",
            // 7：窗口入口迁为工作区视图后，菜单命令仍必须能到达。
            ["hil"] = "ShowHilCommand",
            ["ecu.editor"] = "ShowEcuScriptEditorCommand",
            // 8a：追踪查看器从独立窗口迁为浮动工作区视图。
            ["traceviewer"] = "ShowTraceViewerCommand",
        };

        var missing = new List<string>();
        foreach (var viewId in catalog.All.Select(d => d.ViewTypeId))
        {
            if (!openCommandByView.TryGetValue(viewId, out var command))
            {
                missing.Add(
                    $"目录新增了视图 '{viewId}'，但本守卫没有登记它的菜单命令——"
                    + "请同时加菜单项并更新 openCommandByView");
                continue;
            }

            if (!menuCommands.Contains(command))
            {
                missing.Add(
                    $"视图 '{viewId}' 的菜单命令 {command} 不在 AppShell.xaml 里——"
                    + "用户从「视图」菜单打不开它");
            }
        }

        Assert.True(
            missing.Count == 0,
            "§4.1 菜单豁免的前提是「目录里的视图都能从菜单打开」。\n"
            + string.Join("\n", missing));
    }

    [Fact]
    public void Pending_Entries_Are_Empty()
    {
        var baseline = EntryBaselineStore.Load(EntryMapJson);
        baseline.Should().NotBeEmpty();
        baseline.Where(e => e.MigrationStatus == "pending").Should().BeEmpty(
            "8a 完成后入口基线不得再有 pending；wontfix 仍合法");
    }

    [Fact]
    public void Wontfix_Entries_Keep_Their_View_Target_And_Record_Current_Location()
    {
        var baseline = EntryBaselineStore.Load(EntryMapJson);
        var wontfix = baseline.Where(e => e.MigrationStatus == "wontfix").ToList();

        // spec §9.4 三态里的 pending 在 8a 后归零（Pending_Entries_Are_Empty 守卫）；
        // wontfix 仍是合法状态。一旦某条入口被标为 wontfix，它同样必须保留最终
        // 视图目标并记录现状。当前基线没有 wontfix 条目，本循环空转是预期的——
        // 三态合法性由 Every_Entry_Has_A_Migration_Status_And_Current_Location 兜底。
        foreach (var entry in wontfix)
        {
            entry.NewLocation.Should().StartWith("view:",
                $"'{entry.OldEntryId}' 标为 wontfix 但 newLocation 不是视图——"
                + "最终目标必须保留，现状用 currentLocation 记录（§9.4）");
            entry.CurrentLocation.Should().NotBeNullOrWhiteSpace(
                $"'{entry.OldEntryId}' 标为 wontfix 必须给出当前归属");
        }

        // 6b 实测裁决：record 已从「工具栏开关 + 底部停靠面板」迁为右栏工作区视图。
        // 旧的 IsChecked 属性入口标 sourceRetired，只保留为镜像；快捷键与工具栏命令
        // 都以 view:record 为终点。
        baseline.Single(e => e.OldEntryId == "cmd:IsRecordingPanelOpen")
            .CurrentLocation.Should().Be("view:record");
        baseline.Single(e => e.OldEntryId == "key:Control+R")
            .CurrentLocation.Should().Be("view:record#toggle");
    }

    [Fact]
    public void Every_Entry_Has_A_Migration_Status_And_Current_Location()
    {
        // 覆盖性守卫：每条入口必须逐条归类；任何一条留空都意味着
        // "已覆盖"的合计是算出来的、不是记录下来的。
        var baseline = EntryBaselineStore.Load(EntryMapJson);

        baseline.Should().NotBeEmpty();
        // spec §9.4 允许三态：migrated / pending / wontfix。9a 新增的菜单命令以
        // "new" 登记（源码入口仍在、尚无后续迁移批次的去向判定），不得留空或自造
        // 第四态之外的值。
        string[] allowedStatuses = ["migrated", "pending", "wontfix", "new"];
        baseline.Should().OnlyContain(e => allowedStatuses.Contains(e.MigrationStatus),
            "migrationStatus 只能是 migrated / pending / wontfix / new 之一，不得留空或自造未登记状态");
        baseline.Should().OnlyContain(e => !string.IsNullOrWhiteSpace(e.CurrentLocation),
            "每条入口都要记录它当前真实所在");

        // 覆盖性守卫：入口一条都不能漏。上面两条 OnlyContain 只证明"每条的取值合法"，
        // 若整个文件被误清空或整体重标，它们仍可能通过；这里钉住条目总数与 migrated
        // 的真实存在。**不钉死各状态的精确条数**——`wontfix` 是 spec 允许的合法状态，
        // 后续批次把某个入口改成 wontfix 时，精确计数会变成假红（本测试第一版就犯了这个错）。
        // pending 在 8a 后必须为空，由 Pending_Entries_Are_Empty 单独守卫。
        // 2a：Signal 拆分后新增 cmd:ShowSignalGraphics 一条，73 → 74。
        // 2c：Trace 多实例新增 cmd:AddTraceInstance / cmd:RemoveActiveTraceInstance，74 → 76。
        // 3a/3b：工具栏新增全局 cmd:StartMeasurement / cmd:StopMeasurement，76 → 78。
        // 4b：三条独立 UDS 入口（cmd:ShowUdsRoutine / Flash / LogAnalysis）+ 5 条
        //     nested 页签审计记录，78 → 86；`window:Uds` 按 §3.4 保留并标 migrated
        //     （而不是删掉），所以总数是 87 而不是 86。
        // 4e-1：ai 视图新增 cmd:ShowAiView 一条，87 → 88。
        // 6b：录制视图新增 cmd:ToggleRecordingPanel 一条，88 → 89。
        // 7：pref:ShowScriptTab 随脚本主标签可见性开关退役，89 → 88。
        // 9a（Task 15）：工作区菜单新增 8 条命令入口（7 个命令 + 最近项命令），88 → 96。
        baseline.Should().HaveCount(96, "入口基线是 96 条机器可读记录（§9.4），增删必须同步改这里");
        baseline.Should().Contain(e => e.MigrationStatus == "migrated",
            "必须至少有一条已迁入记录，否则 migrated 相关断言全部空转");
    }

    [Fact]
    public void New_Entries_Have_Command_Location_And_Are_Not_Pending()
    {
        var source = ShellEntryExtractor.Extract(AppShellXaml, ViewSwitchFlow, AppShellVm)
            .Select(e => e.OldEntryId).ToHashSet(StringComparer.Ordinal);
        var baseline = EntryBaselineStore.Load(EntryMapJson);

        var newEntries = baseline.Where(e => e.MigrationStatus == "new").ToList();
        newEntries.Should().HaveCount(8);
        foreach (var entry in newEntries)
        {
            entry.EntryKind.Should().Be("menu");
            entry.CurrentLocation.Should().Be(entry.NewLocation);
            entry.NewLocation.Should().StartWith("command:");
            entry.SourceRetired.Should().NotBeTrue("不得为了绕过 stale/位置检查把 new 标成退役");
            source.Should().Contain(entry.OldEntryId, "源码入口仍存在，new 才是活跃状态");
            // range 索引不能出现在 FluentAssertions 的表达式树里：切片先算好，
            // 断言语义与 brief 相同（存在同名 view:* 条目即视为滞留）。
            var commandTail = entry.NewLocation["command:".Length..];
            baseline.Should().NotContain(
                e => e.NewLocation.StartsWith("view:")
                     && e.NewLocation.Substring("view:".Length) == commandTail,
                "命令若已出现同名 view:* 条目，new 必须升级为 migrated，不能滞留");
        }
    }

    [Fact]
    public void New_Entries_Are_Not_Stale_While_Source_Exists()
    {
        var source = ShellEntryExtractor.Extract(AppShellXaml, ViewSwitchFlow, AppShellVm)
            .Select(e => e.OldEntryId).ToHashSet(StringComparer.Ordinal);
        EntryBaselineStore.Load(EntryMapJson)
            .Where(e => e.MigrationStatus == "new")
            .Should().OnlyContain(e => source.Contains(e.OldEntryId));
    }

    [Fact]
    public void Command_Entries_Do_Not_Change_View_Catalog_Count()
    {
        using var bench = new BenchPanelHarness();
        var catalog = WorkspaceViewCatalog.Build(
            AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel(), benchVm: bench.Vm),
            aiVm: AppShellViewModelTests.NewAiConversationVm());
        catalog.All.Should().HaveCount(22, "工作区命令不得改变视图目录 id 统计");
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

    /// <summary>
    /// §13.2 每一项的语义主题，以及允许挂在该项下的入口 ID 片段。
    /// <para>
    /// 评审 B3 要求「指向 §13.2 验收项时，该项必须与该入口语义相关」。
    /// 原实现只对 #7/#8/#10 三项做黑名单，其余 7 项仅校验「编号在 1..14」——
    /// 那正是 B3 明令禁止的存在性检查。这里改成**显式白名单**：每个验收项
    /// 声明它管什么，入口必须命中该项的主题词才允许挂上去。
    /// </para>
    /// <para>
    /// 白名单是人工映射表，spec §9.4 明确允许这种实现方式
    /// （「校验实现可以是显式的人工映射表」），前提是不得退化成范围检查。
    /// </para>
    /// </summary>
    private static readonly Dictionary<string, string[]> Section132Topics = new(StringComparer.Ordinal)
    {
        // 1. 从空工作区添加 Trace/Graphics/Data，组成 Tab 后拆浮动再停回。
        //    注意：主题词必须来自验收项正文的语义，不能是入口 ID 的类型前缀
        //    （"tab:" 之类）——那等于对任何 tab 条目无条件放行，是假校验。
        ["13.2#1"] = new[] { "Trace", "Graphics", "Data" },
        // 2. 移动视图后数据/过滤/滚动不重置（含 Bench 图形锁回）
        ["13.2#2"] = new[] { "Bench", "bench" },
        // 3. Trace 选中帧联动 Graphics/Data/UDS
        ["13.2#3"] = new[] { "Uds", "uds" },
        // 4. 后台记录继续时查看历史帧
        ["13.2#4"] = new[] { "Recording", "Record", "record" },
        // 5. 离线 ASC/BLF 下写操作在服务层不可达
        ["13.2#5"] = new[] { "TraceViewer", "Asc", "Blf", "Offline" },
        // 6. AI 证据来源正确
        ["13.2#6"] = new[] { "Ai", "AI" },
        // 7. 保存并重启恢复布局（含资源恢复选择）
        ["13.2#7"] = new[] { "Session", "session", "Recent", "Layout" },
        // 8. 全局 Start/Stop
        ["13.2#8"] = new[] { "Connect", "Disconnect", "Start", "Stop" },
        // 9. 采集时关闭全部视图再重开 Trace，数据续接
        ["13.2#9"] = new[] { "Trace", "MultiFrame" },
        // 10. 全局 Stop 确认取消/幂等/部分失败
        ["13.2#10"] = new[] { "Stop" },
        // 11. 浮动窗口拖出屏幕可唤回
        ["13.2#11"] = new[] { "Float", "Window" },
        // 12. 磁盘满保留原文件；WebView2 缺失时 Script/Editor 降级
        ["13.2#12"] = new[] { "Script", "Editor", "Ecu" },
        // 13. 离线只读下各写入入口被拒
        ["13.2#13"] = new[] { "Send", "Bench", "MultiFrame", "Script", "Uds", "Xcp", "Write" },
        // 14. 源卸载后 AI 证据链接进入 unresolved
        ["13.2#14"] = new[] { "Ai", "AI" },
    };

    [Fact]
    public void Verification_Is_Semantically_Related_To_The_Entry()
    {
        // 评审 B3：只验名字存在不够，也不允许只验编号范围。
        // 每个挂 §13.2 的入口都必须命中该项的主题白名单。
        var baseline = EntryBaselineStore.Load(EntryMapJson);
        var sectionEntries = baseline
            .Where(e => e.Verification.StartsWith("13.2#", StringComparison.Ordinal))
            .ToList();

        sectionEntries.Should().NotBeEmpty(
            "过滤链自身必须命中数据；为空说明 verification 字段格式已漂移，"
            + "下面的『零错配』会退化成恒真");

        var offenders = new List<string>();
        foreach (var entry in sectionEntries)
        {
            if (!Section132Topics.TryGetValue(entry.Verification, out var topics))
            {
                offenders.Add(
                    $"'{entry.OldEntryId}': §13.2 项 '{entry.Verification}' 没有登记语义主题，"
                    + "新增验收项必须同时在 Section132Topics 里声明它管什么");
                continue;
            }

            if (!topics.Any(t => entry.OldEntryId.Contains(t, StringComparison.Ordinal)))
            {
                offenders.Add(
                    $"'{entry.OldEntryId}': 挂 {entry.Verification}"
                    + $"（{string.Join("/", topics)}），入口 ID 与该项主题无关——这是假覆盖，"
                    + "应改指具体测试类或语义相符的验收项");
            }
        }

        Assert.True(
            offenders.Count == 0,
            "§9.4：§13.2 映射必须语义相关，不得只做编号范围检查。\n"
            + string.Join("\n", offenders));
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
                // sourceRetired 的记录（window:Uds / nested 页签）本来就没有源码构造，
                // 它们不参与行号对账——由 Baseline_Has_No_Stale_Entries 管。
                if (entry.SourceRetired == true) continue;
                mismatches.Add($"{entry.OldEntryId}: 源码里已不存在（由 stale 对账测试报告）");
                continue;
            }
            if (!string.Equals(expected, entry.SourceEvidence, StringComparison.Ordinal))
                mismatches.Add($"{entry.OldEntryId}: baseline={entry.SourceEvidence}, extractor={expected}");
        }

        // 用 Assert.True + 全量列表而不是 FluentAssertions 的 BeEmpty：
        // 后者只显示第一条 mismatch，一次只能修一行，XAML 行号整体漂移时非常慢。
        Assert.True(mismatches.Count == 0,
            "sourceEvidence 必须由 ShellEntryExtractor 回填；手写行号会随源码改动静默腐烂\n"
            + string.Join("\n", mismatches));
    }
}
