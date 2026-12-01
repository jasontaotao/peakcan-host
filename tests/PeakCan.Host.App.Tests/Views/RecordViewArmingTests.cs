using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using FluentAssertions;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// <c>RecordView.xaml</c> 的记录武装勾选（总 spec §6.2 / 子 spec §11.7）。
/// <para>
/// M5：武装是 §6.2 新增的唯一显式 opt-in。勾选框若被误删或绑错属性，
/// 用户永远无法让全局 Start 自动开录，而 VM 侧测试（<c>RecordParticipantTests</c>）
/// 全绿——它们直接构造 <c>IsArmed</c>，根本不看 XAML。
/// 这条结构测试是唯一盯住「界面确实暴露了这个入口」的地方。
/// </para>
/// </summary>
public class RecordViewArmingTests
{
    private static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    private static XDocument RecordView()
        => XDocument.Load(Path.Combine(FindRepoRoot(), "src", "PeakCan.Host.App", "Views", "RecordView.xaml"));

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("找不到 PeakCan.Host.slnx");
    }

    [Fact]
    public void RecordView_Exposes_The_Arming_Checkbox_Bound_To_IsArmed()
    {
        var doc = RecordView();

        var bound = doc.Descendants(P + "CheckBox")
            .Select(c => (string?)c.Attribute("IsChecked"))
            .ToArray();

        bound.Should().Contain("{Binding IsArmed}",
            "记录武装必须有一个绑到 IsArmed 的勾选框（§6.2 的显式 opt-in）");
    }

    [Fact]
    public void The_Arming_Checkbox_Is_Discoverable_By_Its_Label()
    {
        var doc = RecordView();

        var arming = doc.Descendants(P + "CheckBox")
            .Single(c => (string?)c.Attribute("IsChecked") == "{Binding IsArmed}");

        ((string?)arming.Attribute("Content")).Should().Contain("自动开录",
            "勾选框的文案必须说清它做什么，否则用户不知道勾了会发生什么");
    }

    [Fact]
    public void The_Arming_Checkbox_Says_It_Does_Not_Survive_Restart()
    {
        // §6.2 原文：「武装状态不跨应用重启恢复」。用户勾了之后重启发现丢了，
        // 若界面没提前说明，会以为程序有 bug。
        var doc = RecordView();

        var arming = doc.Descendants(P + "CheckBox")
            .Single(c => (string?)c.Attribute("IsChecked") == "{Binding IsArmed}");

        ((string?)arming.Attribute("ToolTip")).Should().Contain("重启",
            "必须在界面上说明武装状态不跨重启保留（§6.2）");
    }
}
