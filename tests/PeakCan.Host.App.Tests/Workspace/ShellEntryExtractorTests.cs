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
    <MenuItem Header="窗口" ItemsSource="{Binding OpenWindows}">
      <MenuItem.ItemContainerStyle>
        <Style TargetType="MenuItem">
          <Setter Property="Header" Value="{Binding DisplayName}" />
          <Setter Property="IsChecked" Value="{Binding IsActive}" />
          <Setter Property="Command" Value="{Binding ActivateCommand}" />
        </Style>
      </MenuItem.ItemContainerStyle>
    </MenuItem>
  </Menu>
  <ToolBarTray><ToolBar>
    <Button Command="{Binding ConnectCommand}" />
    <ToggleButton IsChecked="{Binding IsRecordingPanelOpen, Mode=TwoWay}" />
  </ToolBar></ToolBarTray>
</Window>
""";

    private const string NamedBindingXaml = """
<Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
  <Menu>
    <MenuItem Header="A" Command="{Binding Path=ShowTraceCommand}" />
    <MenuItem Header="B" Command="{Binding RelativeSource={RelativeSource Self}, Path=FooCommand}" />
    <MenuItem Header="C" Command="{Binding Source={StaticResource X}, Path=Foo}" />
    <MenuItem Header="D" IsCheckable="True" IsChecked="{Binding Mode=TwoWay, Path=ShowTraceTab}" />
  </Menu>
</Window>
""";

    private const string ViewSwitch = """
private void ShowTraceViewer()
{
    ViewActivated?.Invoke("traceviewer");
}
private void ShowBench()
{
    var win = _windowHost.Show(WindowKey.MultiFrame, () => new MultiFrameSendWindow());
}
""";

    private const string ShellVm = """
internal const int TraceTabIndex = 0;
internal const int DbcTabIndex = 1;

var mainTabs = new List<TabSpec>
{
    new("追踪", () => new TraceView()),
    new("DBC", () => new DbcView()),
    new("回放", () => new ReplayView()),
    new("脚本", () => new ScriptView()),
};
mainTabs.Add(new TabSpec("主X", () => new XView()));

MainTabs = mainTabs;
RightTabs = new[]
{
    new TabSpec("发送", () => new SendView { DataContext = _sendViewModel }),
    new TabSpec("信号", () => new SignalDataView { DataContext = _signalViewModel }),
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
        // 8a：窗口提取器仍要有真实覆盖（用仍存在的 WindowKey.MultiFrame），
        // 同时证明旧 TraceViewer 窗口入口已从源码消失。
        entries.Should().Contain(e => e.OldEntryId == "window:MultiFrame" && e.EntryKind == "window");
        entries.Should().NotContain(e => e.OldEntryId == "window:TraceViewer");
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
    public void Extracts_Style_Setter_Commands()
    {
        var entries = ShellEntryExtractor.ExtractFromText(Xaml, ViewSwitch, ShellVm);

        entries.Should().Contain(e => e.OldEntryId == "cmd:ActivateCommand" && e.EntryKind == "menu");
        // ItemContainerStyle 里的 IsChecked 绑定 IsActive 是行状态，纯展示，不进基线。
        entries.Should().NotContain(e => e.OldEntryId == "pref:IsActive");
    }

    [Fact]
    public void Named_Binding_Arguments_Resolve_To_Path_Not_First_Token()
    {
        var entries = ShellEntryExtractor.ExtractFromText(NamedBindingXaml, ViewSwitch, ShellVm);

        entries.Should().Contain(e => e.OldEntryId == "cmd:ShowTrace");
        entries.Should().Contain(e => e.OldEntryId == "cmd:Foo");
        entries.Should().Contain(e => e.OldEntryId == "pref:ShowTraceTab");
        entries.Should().NotContain(e =>
            e.OldEntryId == "cmd:Path" ||
            e.OldEntryId == "cmd:RelativeSource" ||
            e.OldEntryId == "cmd:Source" ||
            e.OldEntryId == "cmd:Mode");
    }

    [Fact]
    public void Extracts_Right_Panel_Tabs()
    {
        var entries = ShellEntryExtractor.ExtractFromText(Xaml, ViewSwitch, ShellVm);

        entries.Should().Contain(e => e.OldEntryId == "righttab:发送" && e.EntryKind == "tab");
        entries.Should().Contain(e => e.OldEntryId == "righttab:信号" && e.EntryKind == "tab");

        // Minor-4：RightTabs 之前的 TabSpec 属于主标签，不能越界收成 righttab。
        entries.Should().Contain(e => e.OldEntryId == "tab:主X");
        entries.Should().NotContain(e => e.OldEntryId == "righttab:主X");
    }

    [Fact]
    public void Records_Source_Evidence_With_Line_Number()
    {
        var entries = ShellEntryExtractor.ExtractFromText(Xaml, ViewSwitch, ShellVm);

        var connect = entries.Single(e => e.OldEntryId == "cmd:Connect");
        var trace = entries.Single(e => e.OldEntryId == "cmd:ShowTrace");
        connect.SourceEvidence.Should().MatchRegex(@"^AppShell\.xaml:\d+$");
        connect.OwnerSpec.Should().Be("total");

        // Minor-5：不同元素必须落在不同行，证明 SetLineInfo 真正生效而不是常量行号。
        connect.SourceEvidence.Should().NotBe(trace.SourceEvidence);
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
    public void Extracts_Main_Tabs_From_MainTabs_Region()
    {
        var entries = ShellEntryExtractor.ExtractFromText(Xaml, ViewSwitch, ShellVm);

        entries.Should().Contain(e => e.OldEntryId == "tab:追踪" && e.EntryKind == "tab");
        entries.Should().Contain(e => e.OldEntryId == "tab:DBC" && e.EntryKind == "tab");
        entries.Should().Contain(e => e.OldEntryId == "tab:回放" && e.EntryKind == "tab");
        entries.Should().Contain(e => e.OldEntryId == "tab:脚本" && e.EntryKind == "tab");
    }

    [Fact]
    public void Entries_Are_Sorted_By_Id_For_Stable_Diffs()
    {
        var entries = ShellEntryExtractor.ExtractFromText(Xaml, ViewSwitch, ShellVm);
        entries.Select(e => e.OldEntryId).Should().BeInAscendingOrder(StringComparer.Ordinal);
    }

    private const string RouteMenuXaml = """
        <Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
          <Menu>
            <MenuItem Header="保存" Command="{Binding RouteCommand}" CommandParameter="file.save" />
            <MenuItem Header="导出" Command="{Binding RouteCommand}" CommandParameter="file.export" />
          </Menu>
        </Window>
        """;

    private static readonly string[] RouteEntryIds = { "cmd:route:file.save", "cmd:route:file.export" };

    [Fact]
    public void RouteCommand_MenuItems_WithDifferentParameters_AreDistinctEntries()
    {
        var entries = ShellEntryExtractor.ExtractFromText(RouteMenuXaml, "", "");
        entries.Select(e => e.OldEntryId).Should().BeEquivalentTo(RouteEntryIds);
    }

    [Fact]
    public void RouteCommand_WithoutParameter_Throws()
    {
        const string xaml = """
            <Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
              <Menu><MenuItem Header="坏入口" Command="{Binding RouteCommand}" /></Menu>
            </Window>
            """;
        var act = () => ShellEntryExtractor.ExtractFromText(xaml, "", "");
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*RouteCommand*CommandParameter*");
    }

    [Fact]
    public void RouteCommand_KeyBinding_PreservesKeyIdAndCommandParameter()
    {
        const string xaml = """
            <Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
              <Window.InputBindings>
                <KeyBinding Modifiers="Control" Key="S" Command="{Binding RouteCommand}" CommandParameter="file.save" />
              </Window.InputBindings>
            </Window>
            """;
        var entries = ShellEntryExtractor.ExtractFromText(xaml, "", "");
        entries.Should().ContainSingle(e => e.OldEntryId == "key:Control+S");
    }

    [Fact]
    public void RouteCommand_KeyBinding_WithoutParameter_Throws()
    {
        const string xaml = """
            <Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
              <Window.InputBindings>
                <KeyBinding Modifiers="Control" Key="S" Command="{Binding RouteCommand}" />
              </Window.InputBindings>
            </Window>
            """;
        var act = () => ShellEntryExtractor.ExtractFromText(xaml, "", "");
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*RouteCommand*CommandParameter*");
    }
}
