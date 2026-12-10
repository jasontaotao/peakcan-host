using System.Windows;
using FluentAssertions;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// 选择器对话框的「控制 / 监视」单选只属于台架面板（spec §5.4）。跟踪查看器的
/// Add-to-watch 调用点根本不读角色，单选必须隐藏——否则用户面对一个选了也
/// 不生效的选项，还以为那是监视列表的配置。
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class DbcTreePickerWindowRoleTests
{
    [Fact]
    public void Watch_Picker_Hides_Role_Selection()
    {
        RunSta(() =>
        {
            var window = new DbcTreePickerWindow(new DbcTreePickerViewModel(null));

            var panel = window.FindName("RoleSelectionPanel") as FrameworkElement;
            panel.Should().NotBeNull("XAML 里的角色单选容器必须可定位");
            panel!.Visibility.Should().Be(
                Visibility.Collapsed,
                "跟踪查看器不消费角色，显示单选只会制造「选了也不生效」的困惑");
            window.Title.Should().Be(
                "Add signal to watch", "跟踪查看器入口的标题保持原语义");
        });
    }

    [Fact]
    public void Bench_Picker_Shows_Role_Selection_And_Bench_Title()
    {
        RunSta(() =>
        {
            var window = new DbcTreePickerWindow(
                new DbcTreePickerViewModel(null), showRoleSelection: true);

            var panel = window.FindName("RoleSelectionPanel") as FrameworkElement;
            panel.Should().NotBeNull("XAML 里的角色单选容器必须可定位");
            panel!.Visibility.Should().Be(
                Visibility.Visible, "台架面板依赖这个单选决定控制卡 / 监视卡");
            window.Title.Should().Be(
                "添加信号到台架", "从台架入口打开时不能再显示 Watch 标题");
        });
    }

    private static void RunSta(Action body)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try
            {
                LeakedApplicationReset.CleanupLeakedApplication();
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                LeakedApplicationReset.MergeTokenResources(app);
                AppConverterResources.Merge(app);
                body();
            }
            catch (Exception ex) { caught = ex; }
            finally
            {
                try { Application.Current?.Shutdown(); } catch { }
                LeakedApplicationReset.CleanupLeakedApplication();
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
        if (caught is not null) throw caught;
    }
}
