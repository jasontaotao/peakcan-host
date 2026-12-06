using FluentAssertions;
using System.IO;

namespace PeakCan.Host.App.Tests.Views;

public sealed class TransmitViewTests
{
    private static string Xaml => File.ReadAllText(
        Path.Combine(RepoRoot(), "src", "PeakCan.Host.App", "Views", "TransmitView.xaml"));

    [Fact]
    public void Binds_Rows_And_Commands()
    {
        Xaml.Should().Contain("ItemsSource=\"{Binding Rows}\"");
        Xaml.Should().Contain("SendSelectedCommand");
        Xaml.Should().Contain("StartCyclicCommand");
        Xaml.Should().Contain("StartSelectedCyclicCommand");
    }

    [Fact]
    public void Has_Three_RowDetails_Templates()
    {
        Xaml.Should().Contain("IsRaw");
        Xaml.Should().Contain("IsDbc");
        Xaml.Should().Contain("IsJ1939");
    }

    [Fact]
    public void Does_Not_Contain_Retired_Panels()
    {
        Xaml.Should().NotContain("批量发送");
        Xaml.Should().NotContain("DBC 模式");
        Xaml.Should().NotContain("J1939 多帧");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent;
        return dir!.FullName;
    }
}
