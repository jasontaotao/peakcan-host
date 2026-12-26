using FluentAssertions;
using PeakCan.Host.App.Tests.Services.Transmit;
using PeakCan.Host.App.ViewModels;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class TransmitLayoutPolicyTests
{
    [Theory]
    [InlineData(300, TransmitLayoutMode.Compact)]
    [InlineData(1060, TransmitLayoutMode.Wide)]
    public void ModeFor_MatchesWidth(double width, TransmitLayoutMode expected)
    {
        TransmitLayoutPolicy.ModeFor(width).Should().Be(expected);
    }

    [Fact]
    public void Compact_HidesSecondaryColumns_KeepsChannelIdPeriodStatus()
    {
        TransmitLayoutPolicy.ShowSecondaryColumns(300).Should().BeFalse();
        TransmitLayoutPolicy.ShowSecondaryColumns(480).Should().BeTrue();
        TransmitLayoutPolicy.ShowSecondaryColumns(1060).Should().BeTrue();
    }

    [Fact]
    public void ToggleEditorMaximized_FlipsLabelAndState()
    {
        using var vm = TestTransmit.CreateVm();
        vm.IsEditorMaximized.Should().BeFalse();
        vm.EditorMaximizeLabel.Should().Contain("占满");

        vm.ToggleEditorMaximizedCommand.Execute(null);

        vm.IsEditorMaximized.Should().BeTrue();
        vm.EditorMaximizeLabel.Should().Contain("还原");

        vm.ToggleEditorMaximizedCommand.Execute(null);
        vm.IsEditorMaximized.Should().BeFalse();
    }

    [Fact]
    public void Clearing_Selected_Row_Exits_Editor_Maximized_State()
    {
        using var vm = TestTransmit.CreateVm();
        vm.ToggleEditorMaximizedCommand.Execute(null);
        vm.IsEditorMaximized.Should().BeTrue();

        vm.ClearRowsCommand.Execute(null);

        vm.SelectedRow.Should().BeNull();
        vm.IsEditorMaximized.Should().BeFalse("详情隐藏后必须退回可还原的常规布局，不能把用户困在空白主区");
    }
}
