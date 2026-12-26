using CommunityToolkit.Mvvm.Input;
using FluentAssertions;
using PeakCan.Host.App.Services.Ui;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Ui;

public sealed class CommandPaletteViewModelTests
{
    [Fact]
    public void Search_FiltersTitleGroupAndShortcut_CaseInsensitively()
    {
        var items = new[]
        {
            new CommandPaletteItem("trace", "追踪", "工作区", "Ctrl+1", new RelayCommand(() => { })),
            new CommandPaletteItem("settings", "设备设置", "工具", "", new RelayCommand(() => { })),
            new CommandPaletteItem("record", "录制", "采集", "Ctrl+R", new RelayCommand(() => { })),
        };
        var vm = new CommandPaletteViewModel(items);

        vm.SearchText = "ctrl+r";

        vm.FilteredItems.Should().ContainSingle().Which.Id.Should().Be("record");
    }

    [Fact]
    public void EmptySearch_PreservesInsertionOrder()
    {
        var items = new[]
        {
            new CommandPaletteItem("b", "B", "", "", new RelayCommand(() => { })),
            new CommandPaletteItem("a", "A", "", "", new RelayCommand(() => { })),
        };
        var vm = new CommandPaletteViewModel(items);

        vm.FilteredItems.Select(item => item.Id).Should().Equal("b", "a");
    }

    [Fact]
    public void ExecuteSelected_InvokesTheSelectedCommand()
    {
        var executed = 0;
        var item = new CommandPaletteItem(
            "trace", "追踪", "工作区", "", new RelayCommand(() => executed++));
        var vm = new CommandPaletteViewModel(new[] { item });
        vm.SelectedItem = item;

        vm.ExecuteSelectedCommand.Execute(null);

        executed.Should().Be(1);
    }

    [Fact]
    public void ExecuteSelected_DefaultsToTheFirstVisibleItem()
    {
        var executed = 0;
        var item = new CommandPaletteItem(
            "trace", "追踪", "工作区", "", new RelayCommand(() => executed++));
        var vm = new CommandPaletteViewModel(new[] { item });

        vm.SelectedItem.Should().BeSameAs(item);
        vm.ExecuteSelectedCommand.Execute(null);

        executed.Should().Be(1);
    }

    [Fact]
    public void ExecuteSelected_WithoutSelection_IsNoOp()
    {
        var vm = new CommandPaletteViewModel(Array.Empty<CommandPaletteItem>());

        vm.ExecuteSelectedCommand.Execute(null);

        vm.SelectedItem.Should().BeNull();
    }
}
