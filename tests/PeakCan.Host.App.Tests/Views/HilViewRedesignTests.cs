using System.IO;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

public sealed class HilViewRedesignTests
{
    private static string Xaml()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent;
        return File.ReadAllText(Path.Combine(dir!.FullName, "src", "PeakCan.Host.App", "Views", "HilView.xaml"));
    }

    [Fact]
    public void Setup_Has_No_Run_Level_Fault_Switch_And_Shows_Optional_Dbc()
    {
        var xaml = Xaml();

        Assert.DoesNotContain("EnableFaultInjection", xaml);
        Assert.DoesNotContain("Content=\"注入故障\"", xaml);
        Assert.Contains("默认 DBC（可选）", xaml);
        Assert.Contains("Header=\"输出与分析\"", xaml);
        Assert.Contains("Text=\"{Binding LogDirectoryDisplay}\"", xaml);
        Assert.Contains("IsEnabled=\"{Binding CaptureCaseLogs}\"", xaml);
        Assert.Contains("失败后自动分析", xaml);
        Assert.Contains("分析失败原因", xaml);
    }

    [Fact]
    public void Cases_Panel_Exposes_Selection_Count_Target_And_Preflight()
    {
        var xaml = Xaml();

        Assert.Contains("SelectedCaseCountText", xaml);
        Assert.Contains("CapabilityTagsText", xaml);
        Assert.Contains("PreflightIssues", xaml);
        Assert.Contains("RunDisabledReason", xaml);
        Assert.Contains("CanEditCaseSelection", xaml);
        Assert.DoesNotContain("Header=\"用例\" IsEnabled=\"{Binding CanConfigureRun}\"", xaml);
    }

    [Fact]
    public void Results_Panel_Provides_Case_Linkage_Artifacts_And_Log_Actions()
    {
        var xaml = Xaml();

        Assert.Contains("SelectedResult", xaml);
        Assert.Contains("VisibleResultTree", xaml);
        Assert.Contains("ArtifactIssues", xaml);
        Assert.Contains("OpenRunCaseLogsCommand", xaml);
        Assert.Contains("OpenSelectedCaseLogCommand", xaml);
        Assert.Contains("ResultContextLabel", xaml);
        Assert.Contains("不等同于篡改 ECU 的物理故障", xaml);
        Assert.Contains("ToolTipService.ShowOnDisabled=\"True\"", xaml);
    }

    [Fact]
    public void Mode_And_Environment_Labels_Are_Chinese_And_Editor_Is_Mode_Gated()
    {
        var xaml = Xaml();

        Assert.Contains("ModeOptions", xaml);
        Assert.Contains("IsVirtualOrMatrixMode", xaml);
        Assert.Contains("模拟节点", xaml);
        Assert.Contains("已触发响应", xaml);
        Assert.Contains("TrialRunStatus", xaml);
        Assert.Contains("Value=\"\"", xaml);
    }
}
