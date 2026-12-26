using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using FluentAssertions;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Controllers;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Controllers;

public sealed class ShellControllerTests
{
    [Fact]
    public void AppShell_CodeBehind_HasNoViewTypeIdSwitch_AndNoDomainStopForClose()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PeakCan.Host.slnx")))
            root = root.Parent;
        var code = File.ReadAllText(
            Path.Combine(root!.FullName, "src", "PeakCan.Host.App", "AppShell.xaml.cs"));
        code.Should().NotContain("DomainStopForClose");
        code.Should().NotContain("StopUdsDomainForClose");
        Regex.IsMatch(code, @"switch\s*\(\s*viewTypeId").Should().BeFalse();
    }

    [Fact]
    public void AppShellViewModel_HasNoDomainVmPassthroughProperties()
    {
        var vmType = typeof(AppShellViewModel);
        // internal 投影必须一并检查：只查 public 会让这组断言假绿。
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        string[] names =
        [
            "TraceViewModel",
            "DbcViewModel",
            "ReplayViewModel",
            "ScriptViewModel",
            "Transmit",
            "SignalViewModel",
            "StatsViewModel",
            "HilPanel",
            "EcuEditor",
            "BenchPanel",
            "XcpViewModel",
        ];

        foreach (var name in names)
        {
            vmType.GetProperty(name, flags).Should().BeNull(
                $"AppShellViewModel 不得暴露领域 VM 投影属性 {name}；领域 VM 由组合根经 ShellDomainViewModels 注入");
        }
    }

    [Fact]
    public void ShellExitRiskService_Reads_Risk_Facts_From_Injected_Domain_Vms()
    {
        var (vm, domains) = AppShellViewModelTests.NewVmWithDomains();
        domains.Script.ScriptText = "dirty";
        domains.Hil.IsRunning = true;
        domains.Hil.IsTrialing = true;
        domains.EcuEditor.EditorText = "dirty";
        vm.Uds.Flash.IsFlashing = true;

        var risks = new ShellExitRiskService(domains, vm.Uds);

        risks.IsFlashing.Should().BeTrue();
        risks.HasUnsavedScript.Should().BeTrue();
        risks.IsHilRunning.Should().BeTrue();
        risks.IsHilTrialing.Should().BeTrue();
        risks.HasUnsavedEcuEditor.Should().BeTrue();
    }
}
