using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;

namespace PeakCan.Host.App.Views.Controls;

/// <summary>
/// 跨 UserControl 名称作用域查找可访问 UI 元素，供桌面 UI 自动化和兼容测试使用。
/// </summary>
internal static class UiElementLookup
{
    internal static T Require<T>(DependencyObject root, string automationId) where T : DependencyObject
        => Find<T>(root, automationId)
           ?? throw new InvalidOperationException($"找不到 AutomationId={automationId} 的 {typeof(T).Name}。");

    private static T? Find<T>(DependencyObject root, string automationId) where T : DependencyObject
    {
        if (root is T current && AutomationProperties.GetAutomationId(current) == automationId)
            return current;

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            if (Find<T>(VisualTreeHelper.GetChild(root, i), automationId) is { } found)
                return found;
        }

        return null;
    }
}
