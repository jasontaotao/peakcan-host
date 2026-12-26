using System.IO;
using System.Linq;
using System.Xml.Linq;
using FluentAssertions;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// P2 可访问性契约：核心动作必须有自动化名称，保证键盘/读屏可定位。
/// 只做声明层检查；真实键盘焦点在 WPF 手工验收里覆盖。
/// </summary>
public sealed class CoreActionAccessibilityTests
{
    private static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XName AutomationName = "AutomationProperties.Name";

    private static string RepoFile(params string[] relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent;
        dir.Should().NotBeNull();
        return Path.Combine(new[] { dir!.FullName }.Concat(relative).ToArray());
    }

    private static XDocument LoadView(string name)
        => XDocument.Load(RepoFile("src", "PeakCan.Host.App", "Views", name));

    [Theory]
    [InlineData("TransmitView.xaml", "AddRowCommand")]
    [InlineData("TransmitView.xaml", "RemoveRowCommand")]
    [InlineData("TransmitView.xaml", "DuplicateRowCommand")]
    [InlineData("TransmitView.xaml", "MoveUpCommand")]
    [InlineData("TransmitView.xaml", "MoveDownCommand")]
    [InlineData("TransmitView.xaml", "ClearRowsCommand")]
    [InlineData("TransmitView.xaml", "SendSelectedCommand")]
    [InlineData("TransmitView.xaml", "SendAllCommand")]
    [InlineData("TransmitView.xaml", "StartCyclicCommand")]
    [InlineData("TransmitView.xaml", "StopCyclicCommand")]
    [InlineData("TransmitView.xaml", "StartSelectedCyclicCommand")]
    [InlineData("TransmitView.xaml", "StopSelectedCyclicCommand")]
    [InlineData("TransmitView.xaml", "LoadConfigCommand")]
    [InlineData("TransmitView.xaml", "SaveConfigCommand")]
    [InlineData("TransmitView.xaml", "DeleteConfigCommand")]
    [InlineData("TraceView.xaml", "ClearCommand")]
    [InlineData("TraceView.xaml", "ExportCsvCommand")]
    [InlineData("TraceView.xaml", "ExportAllCsvCommand")]
    [InlineData("TraceView.xaml", "AnalyzeSelectedFrameInAiCommand")]
    [InlineData("RecordView.xaml", "BrowseCommand")]
    [InlineData("RecordView.xaml", "StartCommand")]
    [InlineData("RecordView.xaml", "StopCommand")]
    [InlineData("RecordView.xaml", "OpenTraceToEnvironmentCommand")]
    [InlineData("ReplayView.xaml", "PlayCommand")]
    [InlineData("ReplayView.xaml", "PauseCommand")]
    [InlineData("ReplayView.xaml", "StopCommand")]
    [InlineData("ReplayView.xaml", "PrevFrameCommand")]
    [InlineData("ReplayView.xaml", "NextFrameCommand")]
    [InlineData("ReplayView.xaml", "AddBookmarkCommand")]
    [InlineData("ReplayView.xaml", "AddLoopRegionCommand")]
    [InlineData("UdsLogAnalysisView.xaml", "OpenLogCommand")]
    [InlineData("UdsLogAnalysisView.xaml", "AnalyzeCommand")]
    [InlineData("UdsLogAnalysisView.xaml", "CancelCommand")]
    [InlineData("UdsLogAnalysisView.xaml", "ExportCommand")]
    [InlineData("UdsLogAnalysisView.xaml", "InterpretSelectedCommand")]
    [InlineData("UdsLogAnalysisView.xaml", "ToggleDetailsOrientationCommand")]
    [InlineData("TransmitView.xaml", "ToggleEditorMaximizedCommand")]
    public void Core_action_has_automation_name(string view, string commandName)
    {
        var doc = LoadView(view);
        var controls = doc.Descendants()
            .Where(e => e.Name.LocalName is "Button" or "CheckBox" or "ToggleButton"
                        && e.Attribute("Command") is { } cmd
                        && cmd.Value.Contains(commandName, System.StringComparison.Ordinal))
            .ToList();

        controls.Should().NotBeEmpty($"{view} 必须仍绑定 {commandName}");
        controls.Should().OnlyContain(
            e => !string.IsNullOrWhiteSpace((string?)e.Attribute(AutomationName)),
            $"{view} 的 {commandName} 核心动作必须提供 AutomationProperties.Name");
    }

    [Fact]
    public void AppShell_core_connection_actions_have_automation_names()
    {
        var doc = XDocument.Load(RepoFile("src", "PeakCan.Host.App", "AppShell.xaml"));
        foreach (var command in new[] { "ConnectCommand", "DisconnectCommand" })
        {
            var button = doc.Descendants(P + "Button")
                .Single(b => ((string?)b.Attribute("Command"))?.Contains(command) == true);
            ((string?)button.Attribute(AutomationName)).Should().NotBeNullOrWhiteSpace(
                $"工具栏 {command} 必须有自动化名称");
        }
    }

    [Fact]
    public void Record_and_Trace_toggles_have_automation_names()
    {
        var record = LoadView("RecordView.xaml");
        record.Descendants(P + "CheckBox")
            .Single(c => ((string?)c.Attribute("IsChecked"))?.Contains("IsArmed") == true)
            .Attribute(AutomationName).Should().NotBeNull("自动开录开关必须有自动化名称");

        var trace = LoadView("TraceView.xaml");
        trace.Descendants(P + "CheckBox")
            .Single(c => ((string?)c.Attribute("IsChecked"))?.Contains("IsPaused") == true)
            .Attribute(AutomationName).Should().NotBeNull("暂停显示开关必须有自动化名称");
    }
}
