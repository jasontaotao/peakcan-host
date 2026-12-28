using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FluentAssertions;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Windows;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// 「恢复详情」窗口绑定回归。Details 是只读属性，而 TextBox.Text 默认 TwoWay：
/// 绑定挂载时 WPF 会抛 InvalidOperationException，进程直接闪退。
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class WorkspaceRestoreDetailsWindowTests
{
    [Fact]
    public void Details_Text_Binds_ReadOnly_Property_Without_Throwing()
    {
        const string details =
            "工作区加载失败：Corrupt binding 的 resourceId 'resource:804f2bc4-a440-4210-a8ac-af5b2f879133' 不存在于 resources[]";

        RunSta(() =>
        {
            var window = new WorkspaceRestoreDetailsWindow(details);
            try
            {
                window.Show();
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

                var text = window.FindName("DetailsText").Should().BeOfType<TextBox>().Subject;
                text.Text.Should().Be(details, "只读详情必须原样显示在文本框里");
                text.IsReadOnly.Should().BeTrue();
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static void RunSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { LeakedApplicationReset.RunWithTokenResources(action); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());
    }
}
