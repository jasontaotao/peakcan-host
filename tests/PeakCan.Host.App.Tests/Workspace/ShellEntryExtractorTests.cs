using FluentAssertions;
using PeakCan.Host.App.Workspace.EntryBaseline;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class ShellEntryExtractorTests
{
    private const string Xaml = """
<Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
  <Window.InputBindings>
    <KeyBinding Key="D1" Modifiers="Control" Command="{Binding ShowTraceCommand}" />
    <KeyBinding Key="L" Modifiers="Control" Command="{Binding ClearTraceFramesCommand}" />
  </Window.InputBindings>
  <Menu>
    <MenuItem Header="文件">
      <MenuItem Header="最近打开" ItemsSource="{Binding RecentSessionEntries}">
        <MenuItem.ItemTemplate>
          <DataTemplate>
            <MenuItem Command="{Binding DataContext.OpenRecentSessionCommand,
                                      RelativeSource={RelativeSource AncestorType=Menu}}" />
          </DataTemplate>
        </MenuItem.ItemTemplate>
      </MenuItem>
      <MenuItem Header="退出(_X)" Click="OnExit" />
    </MenuItem>
    <MenuItem Header="视图">
      <MenuItem Header="追踪" Command="{Binding ShowTraceCommand}" />
      <MenuItem Header="批量发送" Command="{Binding OpenMultiFrameCommand}" />
      <MenuItem Header="追踪" IsCheckable="True" IsChecked="{Binding ShowTraceTab, Mode=TwoWay}" />
      <MenuItem Header="紧凑表格" IsCheckable="True" IsChecked="{Binding IsCompactTables, Mode=TwoWay}" />
    </MenuItem>
  </Menu>
  <ToolBarTray><ToolBar>
    <Button Command="{Binding ConnectCommand}" />
    <ToggleButton IsChecked="{Binding IsRecordingPanelOpen, Mode=TwoWay}" />
  </ToolBar></ToolBarTray>
</Window>
""";

    private const string ViewSwitch = """
private void ShowUds()
{
    var win = _windowHost.Show(WindowKey.Uds, () => new UdsWindow());
}
private void ShowBench()
{
    var win = _windowHost.Show(WindowKey.BenchPanel, () => new BenchPanelWindow());
}
""";

    private const string ShellVm = """
internal const int TraceTabIndex = 0;
internal const int DbcTabIndex = 1;

MainTabs = mainTabs;
RightTabs = new[]
{
    new TabSpec("发送", () => new SendView { DataContext = _sendViewModel }),
    new TabSpec("信号", () => new SignalView { DataContext = _signalViewModel }),
};
""";

    [Fact]
    public void Extracts_KeyBindings_Menu_Items_Toolbar_And_Windows()
    {
        var entries = ShellEntryExtractor.ExtractFromText(Xaml, ViewSwitch, ShellVm);

        entries.Should().Contain(e => e.OldEntryId == "key:Control+D1" && e.EntryKind == "shortcut");
        entries.Should().Contain(e => e.OldEntryId == "cmd:ShowTrace" && e.EntryKind == "menu");
        entries.Should().Contain(e => e.OldEntryId == "cmd:OpenMultiFrame" && e.EntryKind == "menu");
        entries.Should().Contain(e => e.OldEntryId == "cmd:Connect" && e.EntryKind == "toolbar");
        entries.Should().Contain(e => e.OldEntryId == "cmd:IsRecordingPanelOpen" && e.EntryKind == "toolbar");
        entries.Should().Contain(e => e.OldEntryId == "window:Uds" && e.EntryKind == "window");
        entries.Should().Contain(e => e.OldEntryId == "window:BenchPanel" && e.EntryKind == "window");
    }

    [Fact]
    public void Extracts_Checkable_Menu_Preferences()
    {
        var entries = ShellEntryExtractor.ExtractFromText(Xaml, ViewSwitch, ShellVm);

        entries.Should().Contain(e => e.OldEntryId == "pref:ShowTraceTab" && e.EntryKind == "menu");
        entries.Should().Contain(e => e.OldEntryId == "pref:IsCompactTables" && e.EntryKind == "menu");
    }

    [Fact]
    public void Extracts_Click_Handlers_And_Nested_Commands()
    {
        var entries = ShellEntryExtractor.ExtractFromText(Xaml, ViewSwitch, ShellVm);

        entries.Should().Contain(e => e.OldEntryId == "click:OnExit" && e.EntryKind == "menu");
        entries.Should().Contain(e => e.OldEntryId == "cmd:OpenRecentSessionCommand");
    }

    [Fact]
    public void Extracts_Right_Panel_Tabs()
    {
        var entries = ShellEntryExtractor.ExtractFromText(Xaml, ViewSwitch, ShellVm);

        entries.Should().Contain(e => e.OldEntryId == "righttab:发送" && e.EntryKind == "tab");
        entries.Should().Contain(e => e.OldEntryId == "righttab:信号" && e.EntryKind == "tab");
    }

    [Fact]
    public void Records_Source_Evidence_With_Line_Number()
    {
        var entries = ShellEntryExtractor.ExtractFromText(Xaml, ViewSwitch, ShellVm);

        var connect = entries.Single(e => e.OldEntryId == "cmd:Connect");
        connect.SourceEvidence.Should().MatchRegex(@"^AppShell\.xaml:\d+$");
        connect.OwnerSpec.Should().Be("total");
    }

    [Fact]
    public void Same_Command_In_Menu_And_Shortcut_Yields_Two_Entries()
    {
        var entries = ShellEntryExtractor.ExtractFromText(Xaml, ViewSwitch, ShellVm);

        entries.Count(e => e.OldEntryId == "cmd:ShowTrace").Should().Be(1);
        entries.Count(e => e.OldEntryId == "key:Control+D1").Should().Be(1);
    }

    [Fact]
    public void Tab_Index_Constants_Are_Extracted_As_Tab_Entries()
    {
        var entries = ShellEntryExtractor.ExtractFromText(Xaml, ViewSwitch, ShellVm);

        entries.Should().Contain(e => e.OldEntryId == "tab:Trace" && e.EntryKind == "tab");
        entries.Should().Contain(e => e.OldEntryId == "tab:Dbc" && e.EntryKind == "tab");
    }

    [Fact]
    public void Entries_Are_Sorted_By_Id_For_Stable_Diffs()
    {
        var entries = ShellEntryExtractor.ExtractFromText(Xaml, ViewSwitch, ShellVm);
        entries.Select(e => e.OldEntryId).Should().BeInAscendingOrder(StringComparer.Ordinal);
    }
}
