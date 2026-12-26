using System.IO;
using System.Xml.Linq;
using FluentAssertions;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

public sealed class AppShellMenuLayoutTests
{
    private static readonly XNamespace P =
        "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    private static XDocument LoadAppShellXaml()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null
               && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent;
        var root = dir?.FullName
            ?? throw new DirectoryNotFoundException("找不到 PeakCan.Host.slnx");
        return XDocument.Load(Path.Combine(root, "src", "PeakCan.Host.App", "AppShell.xaml"));
    }

    [Fact]
    public void View_Menu_Is_Generated_From_Catalog()
    {
        var viewMenu = LoadAppShellXaml()
            .Descendants(P + "MenuItem")
            .Single(m => (string?)m.Attribute("Header") == "视图(_V)");

        ((string?)viewMenu.Attribute("ItemsSource"))
            .Should().Be("{Binding ViewMenuGroups}");

        var commands = viewMenu.Descendants(P + "MenuItem")
            .Select(m => (string?)m.Attribute("Command") ?? "")
            .ToList();

        commands.Should().BeEmpty(
            "视图菜单只能有目录派生的子项；手写项会与 ItemsSource 冲突并破坏单一来源");
    }

    [Fact]
    public void Workspace_Menu_Keeps_Instance_And_Composite_Actions()
    {
        var workspace = LoadAppShellXaml()
            .Descendants(P + "MenuItem")
            .Single(m => (string?)m.Attribute("Header") == "工作区(_K)");

        var commands = workspace.Descendants(P + "MenuItem")
            .Select(m => (string?)m.Attribute("Command") ?? "")
            .ToList();

        commands.Should().Contain("{Binding AddTraceInstanceCommand}");
        commands.Should().Contain("{Binding RemoveActiveTraceInstanceCommand}");
        commands.Should().Contain("{Binding CloseActiveViewCommand}");
        commands.Should().Contain("{Binding ShowUdsCommand}");
        commands.Should().Contain("{Binding ShowSignalsCommand}");
    }

    [Fact]
    public void Tools_Menu_Exposes_Settings_And_Log_Directory()
    {
        var tools = LoadAppShellXaml()
            .Descendants(P + "MenuItem")
            .Single(m => (string?)m.Attribute("Header") == "工具(_T)");

        var commands = tools.Descendants(P + "MenuItem")
            .Select(m => (string?)m.Attribute("Command") ?? "")
            .ToList();

        commands.Should().Contain("{Binding OpenConnectionSettingsCommand}");
        commands.Should().Contain("{Binding OpenSecOcSettingsCommand}");
        commands.Should().Contain("{Binding OpenLogDirectoryCommand}");
    }

    [Fact]
    public void File_Menu_No_Longer_Owns_Dbc_Import()
    {
        var file = LoadAppShellXaml()
            .Descendants(P + "MenuItem")
            .Single(m => (string?)m.Attribute("Header") == "文件(_F)");

        file.Descendants(P + "MenuItem")
            .Select(m => (string?)m.Attribute("Header") ?? "")
            .Should().NotContain(h => h.StartsWith("打开 DBC", StringComparison.Ordinal),
                "DBC 导入已由 DBC 视图承载，文件菜单不再重复");

        file.Elements().First().Name.Should().Be(P + "MenuItem",
            "删掉首项后不能留下一条顶部横线");
    }

    [Fact]
    public void File_Menu_Separates_SaveWorkspace_And_ExportData()
    {
        var file = LoadAppShellXaml()
            .Descendants(P + "MenuItem")
            .Single(m => (string?)m.Attribute("Header") == "文件(_F)");

        var commands = file.Descendants(P + "MenuItem")
            .Select(m => (string?)m.Attribute("Command") ?? "")
            .ToList();
        commands.Should().Contain("{Binding SaveWorkspaceCommand}");
        commands.Should().Contain("{Binding ExportCurrentDataCommand}");
        file.Descendants(P + "MenuItem")
            .Any(m => (string?)m.Attribute("Header") == "{Binding SaveMenuHeader}")
            .Should().BeTrue("保存菜单项应动态显示当前目标名");
    }

    [Fact]
    public void View_Menu_Binding_Paths_Resolve_On_The_Types_They_Bind()
    {
        // WPF 绑定失败是静默的：属性改名或路径拼错时菜单会变空/点击无效而没有任何异常。
        // 这里把 XAML 里的路径与真实类型对上，防止「测试全绿、菜单全死」。
        var doc = LoadAppShellXaml();
        var text = doc.ToString();

        text.Should().Contain("DataContext.OpenViewCommand");
        text.Should().Contain("AncestorType=Menu",
            "叶子项的最近 MenuItem 祖先是分组项，RelativeSource 必须跨到 Menu");

        typeof(PeakCan.Host.App.ViewModels.AppShellViewModel)
            .GetProperty("ViewMenuGroups").Should().NotBeNull();
        var command = typeof(PeakCan.Host.App.ViewModels.AppShellViewModel)
            .GetProperty("OpenViewCommand");
        command.Should().NotBeNull();
        typeof(System.Windows.Input.ICommand)
            .IsAssignableFrom(command!.PropertyType).Should().BeTrue();

        typeof(PeakCan.Host.App.Workspace.Registry.ViewMenuGroup)
            .GetProperty("Title").Should().NotBeNull();
        typeof(PeakCan.Host.App.Workspace.Registry.ViewDescriptor)
            .GetProperty("Title").Should().NotBeNull();
        typeof(PeakCan.Host.App.Workspace.Registry.ViewDescriptor)
            .GetProperty("ViewTypeId").Should().NotBeNull();
        typeof(PeakCan.Host.App.Workspace.Registry.ViewDescriptor)
            .GetProperty("ShortcutText").Should().NotBeNull();
    }
}
