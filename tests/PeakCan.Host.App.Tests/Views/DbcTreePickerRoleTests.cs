using FluentAssertions;
using PeakCan.Host.App.ViewModels;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// 选择器角色单选（spec §5.4）：默认「控制」；TraceViewer 不读这个属性，
/// 旧调用路径必须保持逐字节不变。
/// </summary>
public class DbcTreePickerRoleTests
{
    [Fact]
    public void Default_Role_Is_Ctrl()
    {
        var vm = new DbcTreePickerViewModel(null);

        vm.SelectedRole.Should().Be(PeakCan.Host.App.Models.Bench.BenchCardRole.Ctrl);
    }

    [Fact]
    public void TraceViewer_Call_Path_Keeps_Old_Behaviour_By_Not_Reading_Role()
    {
        // TraceViewer 只取 SelectedSignals；角色单选是新增的可选属性，不影响旧调用。
        var vm = new DbcTreePickerViewModel(null);

        vm.SelectedRole = PeakCan.Host.App.Models.Bench.BenchCardRole.Mon;

        vm.GetSelectedTuples().Should().BeEmpty("没有勾选时返回空，行为与改动前一致");
    }
}
