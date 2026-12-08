using System.IO;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using PeakCan.Host.App.Tests.Collections;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// v3.11.6 PATCH regression guard: the master-radio XAML antipattern
/// (nested Binding in ConverterParameter) caused a XamlParseException
/// after the first .asc load. This test asserts that no XAML file in the
/// production tree references the deleted <c>MasterRadioConverter</c>
/// or the deleted <c>MasterRadio</c> resource key, so the antipattern
/// cannot be re-introduced silently in a future PATCH.
///
/// STA-bound (XAML inspection is fine on MTA, but the test class joins
/// <see cref="WpfAppTestCollection"/> for consistency with other
/// TraceViewer-related test classes).
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public class TraceViewerViewXamlTests
{
    private static readonly string[] TrackedFiles =
    {
        "src/PeakCan.Host.App/Views/TraceViewerView.xaml",
        "src/PeakCan.Host.App/Windows/MultiFrameSendWindow.xaml",
        "src/PeakCan.Host.App/Composition/Converters/MasterRadioConverter.cs",
        "src/PeakCan.Host.App/App.xaml",
    };

    [Fact]
    public void NoProductionFile_References_MasterRadioConverter_Or_ResourceKey()
    {
        // Locate repo root: walk up from this test file until we find
        // the .git directory. This avoids hard-coding an absolute path
        // (CI uses a different repo root than local dev machines).
        var repoRoot = FindRepoRoot();
        repoRoot.Should().NotBeNull("test must be able to locate the repo root");

        foreach (var relPath in TrackedFiles)
        {
            var full = Path.Combine(repoRoot!, relPath);
            if (!File.Exists(full))
            {
                continue;
            }
            var content = File.ReadAllText(full);
            content.Should().NotContain("MasterRadio",
                $"{relPath} must not reference MasterRadio (deleted in v3.11.6 PATCH; nested Binding in ConverterParameter antipattern)");
            content.Should().NotContain("MasterRadioConverter",
                $"{relPath} must not reference MasterRadioConverter (deleted in v3.11.6 PATCH)");
        }
    }

    [Fact]
    public void TraceViewer_UsesFluentIcons_InsteadOfTextGlyphs()
    {
        var repoRoot = FindRepoRoot();
        repoRoot.Should().NotBeNull();

        var traceViewer = File.ReadAllText(Path.Combine(repoRoot!, "src/PeakCan.Host.App/Views/TraceViewerView.xaml"));
        var chatPanel = File.ReadAllText(Path.Combine(repoRoot!, "src/PeakCan.Host.App/Views/TraceViewerViewChatPanel.xaml"));

        traceViewer.Should().NotContain("Content=\"● 当前\"");
        traceViewer.Should().NotContain("Content=\"● 比较\"");
        traceViewer.Should().NotContain("Content=\"[▼ Collapse]\"");
        traceViewer.Should().Contain("icons:FluentIconGlyphs.Record");
        traceViewer.Should().Contain("icons:FluentIconGlyphs.ChevronDown");

        chatPanel.Should().NotContain("工具 ▼");
        chatPanel.Should().Contain("icons:FluentIconGlyphs.ChevronDown");
    }
    /// <summary>
    /// J1939 重组面板必须限定在「监视列表」页内。放在 TabControl 之外（固定底行）
    /// 会让 AI 对话、网络管理等无关 tab 永久损失 180px 纵向空间。
    /// </summary>
    [Fact]
    public void J1939ReassemblyPanel_IsScopedToWatchListTab()
    {
        var repoRoot = FindRepoRoot();
        repoRoot.Should().NotBeNull();

        var doc = System.Xml.Linq.XDocument.Load(
            Path.Combine(repoRoot!, "src/PeakCan.Host.App/Views/TraceViewerView.xaml"));

        var panel = doc.Descendants()
            .Single(e => e.Name.LocalName == "GroupBox"
                && (string?)e.Attribute("Header") == "J1939 重组");

        var hostTab = panel.Ancestors().FirstOrDefault(a => a.Name.LocalName == "TabItem");
        hostTab.Should().NotBeNull("重组面板必须位于某个 TabItem 内");
        ((string?)hostTab!.Attribute("Header")).Should().Be("监视列表");
    }

    /// <summary>
    /// Task 3：TraceViewer 迁入工作区后必须是 UserControl。保留 Window 根元素
    /// 会让停靠内容变成独立顶层窗口；固定 Width/Height 会在停靠时撑破窗格。
    /// 4 处 <c>AncestorType=Window</c> 在 UserControl 宿主里会静默失绑，必须
    /// 改为本视图类型（不能赌最近祖先恰好是 UserControl）。
    /// </summary>
    [Fact]
    public void TraceViewer_Is_A_UserControl_Without_Window_Only_Bindings()
    {
        var repoRoot = FindRepoRoot()!;
        var path = Path.Combine(repoRoot, "src/PeakCan.Host.App/Views/TraceViewerView.xaml");
        var xaml = File.ReadAllText(path);

        var doc = System.Xml.Linq.XDocument.Load(path);
        doc.Root!.Name.LocalName.Should().Be("UserControl",
            "工作区宿主挂 UserControl；保留 Window 根元素会让停靠内容变成独立顶层窗口");
        doc.Root.Attribute("Title").Should().BeNull("窗口标题由目录 Title 提供");
        doc.Root.Attribute("Width").Should().BeNull("固定宽度会在停靠时撑破窗格");
        doc.Root.Attribute("Height").Should().BeNull("固定高度会在停靠时撑破窗格");

        xaml.Should().NotContain("AncestorType=Window",
            "UserControl 宿主里 AncestorType=Window 会静默失绑，4 处必须改为本视图类型");
        xaml.Should().Contain("AncestorType={x:Type local:TraceViewerView}");
        xaml.Should().Contain("xmlns:local=\"clr-namespace:PeakCan.Host.App.Views\"");

        // 结构守卫：上面两条字符串断言只证明「至少有一处」正确、且不含裸的
        // AncestorType=Window；`AncestorType={x:Type Window}` / 带引号的标记扩展写法
        // 都能绕过。这里解析 XAML，逐一规范化所有 RelativeSource 祖先绑定：
        // 必须恰好 4 处，且每一处都限定为 local:TraceViewerView。
        var ancestorTypes = doc.Descendants()
            .SelectMany(e => e.Attributes())
            .Select(a => a.Value)
            .Where(v => v.Contains("RelativeSource", StringComparison.Ordinal))
            .SelectMany(v => AncestorTypePattern.Matches(v)
                .Select(m => NormalizeAncestorType(m.Groups["value"].Value)))
            .ToList();

        ancestorTypes.Should().HaveCount(4,
            "4 处祖先绑定必须全部限定为 local:TraceViewerView；数量变化说明新增/删除绑定时漏了同步本守卫");
        ancestorTypes.Should().OnlyContain(t => t == "local:TraceViewerView",
            "UserControl 宿主里任何 RelativeSource 祖先绑定限定到 Window/其他类型都会静默失绑");
    }

    /// <summary>
    /// 从 <c>RelativeSource</c> 标记扩展里提取 <c>AncestorType=</c> 的值。
    /// 兼容裸类型名、<c>{x:Type T}</c>、以及带引号的标记扩展写法。
    /// </summary>
    private static readonly Regex AncestorTypePattern = new(
        @"AncestorType\s*=\s*(?:'(?<value>[^']*)'|""(?<value>[^""]*)""|\{(?<value>[^{}]*)\}|(?<value>[^\s,}]+))",
        RegexOptions.CultureInvariant);

    private static string NormalizeAncestorType(string value)
    {
        var normalized = value.Trim();
        if (normalized.Length >= 2
            && ((normalized[0] == '\'' && normalized[^1] == '\'')
                || (normalized[0] == '"' && normalized[^1] == '"')))
        {
            normalized = normalized[1..^1].Trim();
        }
        if (normalized.StartsWith('{') && normalized.EndsWith('}'))
            normalized = normalized[1..^1].Trim();
        const string TypePrefix = "x:Type ";
        if (normalized.StartsWith(TypePrefix, StringComparison.Ordinal))
            normalized = normalized[TypePrefix.Length..].Trim();
        return normalized;
    }

    // ===== 监视列表：报文名显示 + 拖拽重排 =====

    private static System.Xml.Linq.XElement WatchGrid(System.Xml.Linq.XDocument doc)
        => doc.Descendants()
            .Single(e => e.Name.LocalName == "DataGrid"
                && (string?)e.Attribute("ItemsSource") == "{Binding WatchedSignals}");

    /// <summary>
    /// 监视列表第一列必须同时给出报文名（给人读）与 CAN ID（唯一且稳定）。
    /// 只有 CAN ID 时用户认不出是哪条报文；只有名字时标准/扩展同数值的报文
    /// 无法区分。
    /// </summary>
    [Fact]
    public void WatchGrid_FirstColumn_Shows_MessageName_And_CanId()
    {
        var doc = System.Xml.Linq.XDocument.Load(
            Path.Combine(FindRepoRoot()!, "src/PeakCan.Host.App/Views/TraceViewerView.xaml"));

        var firstColumn = WatchGrid(doc).Descendants()
            .Single(e => e.Name.LocalName == "DataGrid.Columns")
            .Elements().First();

        firstColumn.Name.LocalName.Should().Be("DataGridTemplateColumn",
            "两行列（报文名 + 小字 CAN ID）需要模板列，文本列只能绑一个字段");

        var bindings = firstColumn.Descendants()
            .Where(e => e.Name.LocalName == "TextBlock")
            .Select(e => (string?)e.Attribute("Text"))
            .ToList();

        bindings.Should().Contain("{Binding MessageName}",
            "上行必须是报文名——用户看不懂裸 CAN ID");
        bindings.Should().Contain("{Binding CanIdHex}",
            "下行保留 CAN ID：标准/扩展同数值的报文只能靠它区分");
    }

    /// <summary>
    /// 拖拽重排的可拖放契约：AllowDrop + 4 个事件处理器。
    /// 行状态必须挂在数据项上（虚拟化 Recycling 会复用容器）。
    /// </summary>
    [Fact]
    public void WatchGrid_Enables_Drag_Reorder()
    {
        var doc = System.Xml.Linq.XDocument.Load(
            Path.Combine(FindRepoRoot()!, "src/PeakCan.Host.App/Views/TraceViewerView.xaml"));

        var grid = WatchGrid(doc);

        ((string?)grid.Attribute("AllowDrop")).Should().Be("True",
            "不允许 Drop 就没有拖拽重排");
        ((string?)grid.Attribute("CanUserSortColumns")).Should().Be("False",
            "列表顺序就是用户意图且要持久化：一旦按列排序，拖拽改的是源顺序，" +
            "排序视图会立刻重排回去，用户看到「拖了没反应」而保存顺序已变");
        // x:Name 是命名空间属性，不能按 "x:Name" 字面量取。
        var xName = grid.Attributes()
            .FirstOrDefault(a => a.Name.LocalName == "Name"
                                 && a.Name.NamespaceName.Contains("xaml", StringComparison.Ordinal));
        ((string?)xName).Should().Be("WatchGrid",
            "代码后置要用 SelectedItem 取右键目标行，必须有名字");
        ((string?)grid.Attribute("PreviewMouseLeftButtonDown")).Should().NotBeNullOrEmpty();
        ((string?)grid.Attribute("MouseMove")).Should().NotBeNullOrEmpty();
        ((string?)grid.Attribute("DragOver")).Should().NotBeNullOrEmpty();
        ((string?)grid.Attribute("Drop")).Should().NotBeNullOrEmpty();
    }

    /// <summary>
    /// 右键兜底：拖到视口外、触屏/键盘、拖拽被系统打断时仍能上移下移。
    /// </summary>
    [Fact]
    public void WatchGrid_Has_MoveUpDown_ContextMenu()
    {
        var doc = System.Xml.Linq.XDocument.Load(
            Path.Combine(FindRepoRoot()!, "src/PeakCan.Host.App/Views/TraceViewerView.xaml"));

        var menuItems = WatchGrid(doc).Descendants()
            .Where(e => e.Name.LocalName == "ContextMenu")
            .SelectMany(cm => cm.Elements())
            .Where(e => e.Name.LocalName == "MenuItem")
            .Select(e => (string?)e.Attribute("Header"))
            .ToList();

        menuItems.Should().Contain("上移");
        menuItems.Should().Contain("下移");
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            // git worktree 里 .git 是文件而不是目录，两种形式都要认。
            var git = Path.Combine(dir.FullName, ".git");
            if (Directory.Exists(git) || File.Exists(git))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }
}
