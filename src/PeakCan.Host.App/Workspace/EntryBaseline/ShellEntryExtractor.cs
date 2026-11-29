using System.IO;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace PeakCan.Host.App.Workspace.EntryBaseline;

/// <summary>
/// 从 AppShell 的真实源码提取入口清单。只做结构化提取，不做映射判断——
/// NewLocation/Verification 留空，由基线文件补齐后由测试对账。
/// 覆盖：快捷键、菜单 Command / IsChecked / Click、工具栏、独立窗口、主/右标签。
/// </summary>
public static class ShellEntryExtractor
{
    private static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    // 绑定表达式取最后一段标识符；path 组存在即表示嵌套绑定（如 DataContext.XxxCommand）。
    private static readonly Regex BindingCommand = new(
        @"\{Binding\s+(?:(?<path>[A-Za-z_][A-Za-z0-9_.]*\.))?(?<name>[A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.Compiled);

    private static readonly Regex WindowKeyCall = new(
        @"WindowKey\.(?<name>[A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.Compiled);

    private static readonly Regex TabConstant = new(
        @"const\s+int\s+(?<name>[A-Za-z_][A-Za-z0-9_]*?)TabIndex\s*=",
        RegexOptions.Compiled);

    private static readonly Regex RightTabSpec = new(
        @"new\s+TabSpec\(\s*""(?<header>[^""]+)""",
        RegexOptions.Compiled);

    public static IReadOnlyList<WorkspaceEntry> Extract(string appShellXamlPath, string viewSwitchFlowPath, string appShellVmPath)
        => ExtractFromText(
            File.ReadAllText(appShellXamlPath),
            File.ReadAllText(viewSwitchFlowPath),
            File.ReadAllText(appShellVmPath));

    public static IReadOnlyList<WorkspaceEntry> ExtractFromText(string xaml, string viewSwitch, string shellVm)
    {
        var entries = new List<WorkspaceEntry>();
        var doc = XDocument.Parse(xaml, LoadOptions.SetLineInfo);

        // 1) KeyBindings —— 快捷键入口
        foreach (var kb in doc.Descendants(P + "KeyBinding"))
        {
            var name = CommandName((string?)kb.Attribute("Command"));
            if (name is null) continue;
            var key = (string?)kb.Attribute("Key") ?? "";
            var mods = (string?)kb.Attribute("Modifiers");
            var id = $"key:{(string.IsNullOrEmpty(mods) ? "" : mods + "+")}{key}";
            entries.Add(Entry(id, kb, "shortcut"));
        }

        // 2) 菜单项 —— Command / IsChecked / Click 三种都算入口
        foreach (var mi in doc.Descendants(P + "MenuItem"))
        {
            if (CommandName((string?)mi.Attribute("Command")) is { } cmd)
            {
                entries.Add(Entry($"cmd:{cmd}", mi, "menu"));
                continue;
            }
            if (CommandName((string?)mi.Attribute("IsChecked")) is { } pref)
            {
                entries.Add(Entry($"pref:{pref}", mi, "menu"));
                continue;
            }
            if ((string?)mi.Attribute("Click") is { Length: > 0 } click)
            {
                entries.Add(Entry($"click:{click}", mi, "menu"));
            }
        }

        // 2b) DataTemplate 内的嵌套命令（最近打开列表等）
        foreach (var mi in doc.Descendants(P + "MenuItem"))
        {
            if (CommandName((string?)mi.Attribute("Command")) is { } cmd &&
                !entries.Any(e => e.OldEntryId == $"cmd:{cmd}"))
            {
                entries.Add(Entry($"cmd:{cmd}", mi, "menu"));
            }
        }

        // 3) 工具栏 —— ToolBar 内的 Button / ToggleButton
        foreach (var bar in doc.Descendants(P + "ToolBar"))
        {
            foreach (var el in bar.Elements())
            {
                var name = CommandName((string?)el.Attribute("Command"))
                           ?? CommandName((string?)el.Attribute("IsChecked"));
                if (name is null) continue;
                entries.Add(Entry($"cmd:{name}", el, "toolbar"));
            }
        }

        // 4) 独立窗口 —— ViewSwitchFlow 里的 WindowKey.*
        foreach (Match m in WindowKeyCall.Matches(viewSwitch))
        {
            var key = m.Groups["name"].Value;
            entries.Add(new WorkspaceEntry(
                $"window:{key}", $"ViewSwitchFlow.cs:{LineAt(viewSwitch, m.Index)}", "window", "", "total", ""));
        }

        // 5) 主标签 —— AppShellViewModel 的 *TabIndex 常量
        foreach (Match m in TabConstant.Matches(shellVm))
        {
            var name = m.Groups["name"].Value;
            entries.Add(new WorkspaceEntry(
                $"tab:{name}", $"AppShellViewModel.cs:{LineAt(shellVm, m.Index)}", "tab", "", "total", ""));
        }

        // 6) 右栏标签 —— RightTabs 的 TabSpec 字面标题
        var rightSection = shellVm.IndexOf("RightTabs", StringComparison.Ordinal);
        if (rightSection >= 0)
        {
            foreach (Match m in RightTabSpec.Matches(shellVm[rightSection..]))
            {
                var header = m.Groups["header"].Value;
                entries.Add(new WorkspaceEntry(
                    $"righttab:{header}", $"AppShellViewModel.cs:{LineAt(shellVm, rightSection + m.Index)}",
                    "tab", "", "total", ""));
            }
        }

        return entries
            .DistinctBy(e => e.OldEntryId)
            .OrderBy(e => e.OldEntryId, StringComparer.Ordinal)
            .ToList();
    }

    private static WorkspaceEntry Entry(string id, XObject node, string kind)
        => new(id, $"AppShell.xaml:{((IXmlLineInfo)node).LineNumber}", kind, "", "total", "");

    private static string? CommandName(string? binding)
    {
        if (binding is null) return null;
        var m = BindingCommand.Match(binding);
        if (!m.Success) return null;

        var name = m.Groups["name"].Value;
        // 直接绑定 `{Binding XxxCommand}` 归一为命令概念名（去掉 Command 后缀）；
        // DataTemplate 内的嵌套绑定保留绑定属性原名（测试契约：DataContext.OpenRecentSessionCommand）。
        return m.Groups["path"].Success ? name : TrimCommandSuffix(name);
    }

    private static string TrimCommandSuffix(string name)
        => name.Length > "Command".Length && name.EndsWith("Command", StringComparison.Ordinal)
            ? name[..^"Command".Length]
            : name;

    private static int LineAt(string text, int index)
        => text[..index].Count(c => c == '\n') + 1;
}
