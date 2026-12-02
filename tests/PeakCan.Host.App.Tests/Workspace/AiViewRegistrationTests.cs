using System.IO;
using System.Xml.Linq;
using FluentAssertions;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Xcp;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// 子 spec §3.4/§3.5：<c>ai</c> 视图注册、默认收起、菜单入口。
/// <para>
/// 它默认隐藏（<see cref="DefaultPlacement.Hidden"/>）——如果注册错了形态，
/// 用户一打开工作台就多出一个占地方的 AI 面板；如果漏了菜单，
/// 这个默认收起的视图就再也打不开。
/// </para>
/// </summary>
public class AiViewRegistrationTests
{
    private static WorkspaceViewRegistry BuildWithAi()
        => WorkspaceViewCatalog.Build(
            AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel()),
            aiVm: AppShellViewModelTests.NewAiConversationVm());

    [Fact]
    public void Ai_View_Is_Registered_When_Vm_Is_Provided()
    {
        var registry = BuildWithAi();

        registry.TryGet("ai", out var descriptor).Should().BeTrue();
        descriptor!.Title.Should().Be("AI 分析");
        descriptor.InstancePolicy.Should().Be(ViewInstancePolicy.Single,
            "两个 ai 视图会争同一份对话历史");
    }

    [Fact]
    public void Ai_View_Is_Not_Registered_Without_Vm()
    {
        // Build 的 aiVm 是可选参数：21 处既有调用点不关心 AI，
        // 不传时目录少一项——这是刻意的，避免一次性打断全部测试。
        var registry = WorkspaceViewCatalog.Build(
            AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel()));

        registry.TryGet("ai", out _).Should().BeFalse();
    }

    [Fact]
    public void Ai_View_Defaults_To_Hidden()
    {
        var registry = BuildWithAi();

        registry.TryGet("ai", out var descriptor).Should().BeTrue();
        descriptor!.DefaultPlacement.Should().Be(DefaultPlacement.Hidden,
            "AI 视图默认收起；用 Docked 会让它一开工作台就占地方");
    }

    [Fact]
    public void Ai_View_Does_Not_Land_In_The_Default_Skeleton()
    {
        var model = WorkspaceDockLayoutBuilder.Build(BuildWithAi());

        WorkspaceDockLayoutBuilder.FlattenIds(model.Root).Should().NotContain("ai");
        model.FloatingWindows.Select(f => f.ViewInstanceId).Should().NotContain("ai");
    }

    [Fact]
    public void Ai_View_Is_Still_In_The_Menu_Items()
    {
        // Hidden 只影响默认骨架，不影响目录登记——菜单/快捷键从目录派生。
        var registry = BuildWithAi();

        registry.MenuItems().Select(d => d.ViewTypeId).Should().Contain("ai");
    }

    [Fact]
    public void View_Menu_Has_An_Ai_Entry_That_Opens_It()
    {
        var doc = XDocument.Load(Path.Combine(
            FindRepoRoot(), "src", "PeakCan.Host.App", "AppShell.xaml"));
        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        doc.Descendants(p + "MenuItem")
            .Select(m => (string?)m.Attribute("Command"))
            .Should().Contain("{Binding ShowAiViewCommand}",
                "ai 视图默认收起，没有菜单入口用户就永远打不开它");
    }

    [Fact]
    public void Ai_Menu_Mnemonic_Is_Unique_Within_The_View_Submenu()
    {
        // spec 初稿写 (_A)，但「统计(_A)」已占用；重复助记符会让 Alt+A 行为不确定。
        var doc = XDocument.Load(Path.Combine(
            FindRepoRoot(), "src", "PeakCan.Host.App", "AppShell.xaml"));
        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        var viewMenu = doc.Descendants(p + "MenuItem")
            .First(m => (string?)m.Attribute("Header") == "视图(_V)");
        var mnemonics = viewMenu.Elements(p + "MenuItem")
            .Select(m => (string?)m.Attribute("Header") ?? "")
            .Select(h =>
            {
                var i = h.LastIndexOf("(_", StringComparison.Ordinal);
                return i >= 0 && h.EndsWith(')') ? h.Substring(i + 2, 1) : null;
            })
            .Where(c => c is not null)
            .ToList();

        mnemonics.Should().OnlyHaveUniqueItems("同一子菜单内助记符必须唯一，否则 Alt+键 行为不确定");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("找不到 PeakCan.Host.slnx");
    }
}
