using System.IO;
using FluentAssertions;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class AppShellMenuActionTests
{
    [Fact]
    public void OpenLogDirectory_Reports_Missing_Directory_Without_Throwing()
    {
        var vm = AppShellViewModelTests.NewVm();
        var missing = Path.Combine(Path.GetTempPath(), $"pcan-missing-{Guid.NewGuid():N}");
        vm.LogDirectoryProvider = () => missing;

        var act = () => vm.OpenLogDirectoryCommand.Execute(null);

        act.Should().NotThrow("失败路径只写状态栏，不能把异常抛到 UI 线程");
        vm.StatusMessage.Should().Contain(missing, "状态消息必须带绝对路径，用户才知道去哪找");
    }
}
