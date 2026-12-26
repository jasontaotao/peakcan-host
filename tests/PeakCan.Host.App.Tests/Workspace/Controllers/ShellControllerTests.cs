using System.IO;
using System.Text.RegularExpressions;
using FluentAssertions;
using PeakCan.Host.App.ViewModels;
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
        vmType.GetProperty("DbcViewModel").Should().BeNull();
        vmType.GetProperty("ReplayViewModel").Should().BeNull();
        vmType.GetProperty("TraceViewModel").Should().BeNull();
    }
}
