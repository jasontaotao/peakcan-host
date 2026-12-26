using System.IO;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace PeakCan.Host.App.Workspace.EntryBaseline;

/// <summary>
/// 从 AppShell 的真实源码提取入口清单。只做结构化提取，不做映射判断——
/// NewLocation/Verification 留空，由基线文件补齐后由测试对账。
/// 覆盖：快捷键、菜单 Command / IsChecked / Click、Style Setter、工具栏、独立窗口、主/右标签。
/// </summary>
public static class ShellEntryExtractor
{
    private static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    // 主标签：既匹配 new TabSpec("标题", ...)，也匹配目标类型推断写法 new("标题", ...)。
    private static readonly Regex MainTabSpec = new(
        @"new\s*(?:TabSpec)?\s*\(\s*""(?<header>[^""]+)""",
        RegexOptions.Compiled);

    // 右栏标签固定写成 new TabSpec("标题", ...)。
    private static readonly Regex RightTabSpec = new(
        @"new\s+TabSpec\(\s*""(?<header>[^""]+)""",
        RegexOptions.Compiled);

    private static readonly Regex WindowKeyCall = new(
        @"WindowKey\.(?<name>[A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.Compiled);

    private static readonly Regex TabConstant = new(
        @"const\s+int\s+(?<name>[A-Za-z_][A-Za-z0-9_]*?)TabIndex\s*=",
        RegexOptions.Compiled);

    public static IReadOnlyList<WorkspaceEntry> Extract(string appShellXamlPath, string viewSwitchFlowPath, string appShellVmPath)
        => ExtractCore(
            File.ReadAllText(appShellXamlPath),
            File.ReadAllText(viewSwitchFlowPath),
            File.ReadAllText(appShellVmPath),
            Path.GetFileName(appShellXamlPath),
            Path.GetFileName(viewSwitchFlowPath),
            Path.GetFileName(appShellVmPath));

    public static IReadOnlyList<WorkspaceEntry> ExtractFromText(string xaml, string viewSwitch, string shellVm)
        => ExtractCore(xaml, viewSwitch, shellVm, "AppShell.xaml", "ViewSwitchFlow.cs", "AppShellViewModel.cs");

    private static IReadOnlyList<WorkspaceEntry> ExtractCore(
        string xaml,
        string viewSwitch,
        string shellVm,
        string xamlFileName,
        string viewSwitchFileName,
        string shellVmFileName)
    {
        var entries = new List<WorkspaceEntry>();
        var doc = XDocument.Parse(xaml, LoadOptions.SetLineInfo);

        // 1) KeyBindings —— 快捷键入口
        foreach (var kb in doc.Descendants(P + "KeyBinding"))
        {
            var commandName = BindingName((string?)kb.Attribute("Command"), stripCommandSuffix: true);
            if (commandName is null) continue;
            if (IsRouteCommand(commandName)) RequireRouteParameter(kb);
            var key = (string?)kb.Attribute("Key") ?? "";
            var mods = (string?)kb.Attribute("Modifiers");
            var id = $"key:{(string.IsNullOrEmpty(mods) ? "" : mods + "+")}{key}";
            entries.Add(Entry(id, kb, "shortcut", xamlFileName));
        }

        // 2) 菜单项 —— Command / IsChecked / Click 三种都算入口
        foreach (var mi in doc.Descendants(P + "MenuItem"))
        {
            if (CommandEntryName(mi, stripCommandSuffix: true) is { } cmd)
            {
                entries.Add(Entry($"cmd:{cmd}", mi, "menu", xamlFileName));
                continue;
            }
            if (BindingName((string?)mi.Attribute("IsChecked"), stripCommandSuffix: true) is { } pref)
            {
                entries.Add(Entry($"pref:{pref}", mi, "menu", xamlFileName));
                continue;
            }
            if ((string?)mi.Attribute("Click") is { Length: > 0 } click)
            {
                entries.Add(Entry($"click:{click}", mi, "menu", xamlFileName));
            }
        }

        // 3) Style Setter —— ItemContainerStyle 动态生成的菜单项（如窗口唤回）
        foreach (var setter in doc.Descendants(P + "Setter"))
        {
            var property = (string?)setter.Attribute("Property");
            if (property is not ("Command" or "IsChecked")) continue;

            // ItemContainerStyle 里的 IsChecked 是行状态（如 IsActive），属于纯展示，不进基线。
            if (property == "IsChecked" && IsInsideItemContainerStyle(setter)) continue;

            // Setter 的绑定保留原属性名（如 ActivateCommand），不做 Command 后缀归一。
            if (property == "Command")
            {
                if (CommandEntryName(setter, stripCommandSuffix: false, attributeName: "Value") is { } command)
                {
                    entries.Add(Entry($"cmd:{command}", setter, "menu", xamlFileName));
                }
            }
            else if (BindingName((string?)setter.Attribute("Value"), stripCommandSuffix: false) is { } pref)
            {
                entries.Add(Entry($"pref:{pref}", setter, "menu", xamlFileName));
            }
        }

        // 4) 工具栏 —— ToolBar 内的 Button / ToggleButton
        foreach (var bar in doc.Descendants(P + "ToolBar"))
        {
            foreach (var el in bar.Elements())
            {
                var name = CommandEntryName(el, stripCommandSuffix: true)
                           ?? BindingName((string?)el.Attribute("IsChecked"), stripCommandSuffix: true);
                if (name is null) continue;
                entries.Add(Entry($"cmd:{name}", el, "toolbar", xamlFileName));
            }
        }

        // 5) 独立窗口 —— ViewSwitchFlow 里的 WindowKey.*
        foreach (Match m in WindowKeyCall.Matches(viewSwitch))
        {
            var key = m.Groups["name"].Value;
            entries.Add(new WorkspaceEntry(
                $"window:{key}", $"{viewSwitchFileName}:{LineAt(viewSwitch, m.Index)}", "window", "", "total", ""));
        }

        // 6) 主标签 —— *TabIndex 常量（稳定索引）
        foreach (Match m in TabConstant.Matches(shellVm))
        {
            var name = m.Groups["name"].Value;
            entries.Add(new WorkspaceEntry(
                $"tab:{name}", $"{shellVmFileName}:{LineAt(shellVm, m.Index)}", "tab", "", "total", ""));
        }

        // 6b) 主标签 —— mainTabs/MainTabs 区域内的 TabSpec 字面标题。
        //     必须切到 RightTabs 之前，避免把右栏标签误收成主标签。
        var mainSection = FirstIndexOfEither(shellVm, "mainTabs", "MainTabs");
        var rightSection = shellVm.IndexOf("RightTabs", StringComparison.Ordinal);
        if (mainSection >= 0)
        {
            var end = rightSection > mainSection ? rightSection : shellVm.Length;
            foreach (Match m in MainTabSpec.Matches(shellVm[mainSection..end]))
            {
                var header = m.Groups["header"].Value;
                entries.Add(new WorkspaceEntry(
                    $"tab:{header}", $"{shellVmFileName}:{LineAt(shellVm, mainSection + m.Index)}",
                    "tab", "", "total", ""));
            }
        }

        // 7) 右栏标签 —— RightTabs 的 TabSpec 字面标题
        if (rightSection >= 0)
        {
            foreach (Match m in RightTabSpec.Matches(shellVm[rightSection..]))
            {
                var header = m.Groups["header"].Value;
                entries.Add(new WorkspaceEntry(
                    $"righttab:{header}", $"{shellVmFileName}:{LineAt(shellVm, rightSection + m.Index)}",
                    "tab", "", "total", ""));
            }
        }

        return entries
            .DistinctBy(e => e.OldEntryId)
            .OrderBy(e => e.OldEntryId, StringComparer.Ordinal)
            .ToList();
    }

    private static string? CommandEntryName(XElement element, bool stripCommandSuffix, string attributeName = "Command")
    {
        var commandName = BindingName((string?)element.Attribute(attributeName), stripCommandSuffix);
        if (commandName is null) return null;
        if (!IsRouteCommand(commandName)) return commandName;

        return $"route:{RequireRouteParameter(element)}";
    }

    private static bool IsRouteCommand(string commandName)
        => string.Equals(commandName, "Route", StringComparison.Ordinal)
           || string.Equals(commandName, "RouteCommand", StringComparison.Ordinal);

    private static string RequireRouteParameter(XElement element)
    {
        var parameter = (string?)element.Attribute("CommandParameter");
        if (string.IsNullOrWhiteSpace(parameter))
            throw new InvalidOperationException(
                "RouteCommand 必须提供 CommandParameter，否则入口基线无法区分多个路由入口");
        return parameter.Trim();
    }

    private static WorkspaceEntry Entry(string id, XObject node, string kind, string fileName)
        => new(id, $"{fileName}:{((IXmlLineInfo)node).LineNumber}", kind, "", "total", "");

    /// <summary>
    /// 解析 XAML 绑定表达式，取绑定路径。支持位置参数与命名参数混写：
    /// <c>{Binding ShowTraceCommand}</c>、<c>{Binding Path=ShowTraceCommand}</c>、
    /// <c>{Binding RelativeSource={RelativeSource Self}, Path=FooCommand}</c>。
    /// </summary>
    private static string? BindingName(string? binding, bool stripCommandSuffix)
    {
        if (!TryParseBindingPath(binding, out var path)) return null;

        var name = path[(path.LastIndexOf('.') + 1)..];

        // 带点号的路径是嵌套绑定，保留原属性名；单段绑定按调用方决定是否去 Command 后缀。
        return path.Contains('.') || !stripCommandSuffix ? name : TrimCommandSuffix(name);
    }

    private static bool TryParseBindingPath(string? binding, out string path)
    {
        path = "";
        if (string.IsNullOrWhiteSpace(binding)) return false;

        var value = binding.Trim();
        // 只处理 {Binding ...} 标记扩展；Click="OnExit" 这类普通字符串不走这里。
        if (!value.StartsWith("{Binding", StringComparison.Ordinal)) return false;

        var inner = value["{Binding".Length..].Trim();
        if (inner.EndsWith('}'))
        {
            inner = inner[..^1];
        }

        string? positional = null;
        string? pathArgument = null;

        foreach (var token in SplitTopLevel(inner))
        {
            var trimmed = token.Trim();
            if (trimmed.Length == 0) continue;

            var equals = trimmed.IndexOf('=');
            if (equals < 0)
            {
                positional ??= trimmed;
                continue;
            }

            if (trimmed[..equals].Trim().Equals("Path", StringComparison.Ordinal))
            {
                pathArgument = trimmed[(equals + 1)..].Trim().Trim('\'', '"');
            }
        }

        var resolved = positional ?? pathArgument;
        if (string.IsNullOrEmpty(resolved)) return false;

        path = resolved;
        return true;
    }

    /// <summary>按顶层逗号切分绑定参数，跳过嵌套 <c>{...}</c> 里的逗号。</summary>
    private static IEnumerable<string> SplitTopLevel(string text)
    {
        var depth = 0;
        var start = 0;

        for (var i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '{':
                    depth++;
                    break;
                case '}':
                    if (depth > 0) depth--;
                    break;
                case ',':
                    if (depth != 0) break;
                    yield return text[start..i];
                    start = i + 1;
                    break;
            }
        }

        yield return text[start..];
    }

    private static bool IsInsideItemContainerStyle(XElement setter)
        => setter.Ancestors(P + "Style")
            .Any(style => style.Parent?.Name.LocalName == "MenuItem.ItemContainerStyle");

    private static string TrimCommandSuffix(string name)
        => name.Length > "Command".Length && name.EndsWith("Command", StringComparison.Ordinal)
            ? name[..^"Command".Length]
            : name;

    private static int FirstIndexOfEither(string text, string first, string second)
    {
        var firstIndex = text.IndexOf(first, StringComparison.Ordinal);
        var secondIndex = text.IndexOf(second, StringComparison.Ordinal);

        if (firstIndex < 0) return secondIndex;
        if (secondIndex < 0) return firstIndex;
        return Math.Min(firstIndex, secondIndex);
    }

    private static int LineAt(string text, int index)
        => text[..index].Count(c => c == '\n') + 1;
}
