using System.Windows;
using System.Windows.Controls;

namespace DockingProbe;

/// <summary>
/// 被移动的 UserControl。记录 Loaded/Unloaded 次数，便于区分"实例被复用"与
/// "实例被重建"——Unloaded 再 Loaded 是正常的外壳切换，实例身份不变才是重点。
/// </summary>
public sealed class ProbeView : UserControl
{
    private readonly TextBlock _stateText;

    public ProbeView()
    {
        var panel = new StackPanel { Margin = new Thickness(12) };

        panel.Children.Add(new TextBlock
        {
            Text = "Trace Probe View",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
        });

        _stateText = new TextBlock { Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(_stateText);

        panel.Children.Add(new TextBlock
        {
            Text = "此 UserControl 用于验证跨 Window 重挂载时实例身份不变。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
        });

        Content = panel;

        Loaded += (_, _) =>
        {
            LoadedCount++;
            UpdateStateText();
        };
        Unloaded += (_, _) => UnloadedCount++;
        DataContextChanged += (_, _) => UpdateStateText();
    }

    public int LoadedCount { get; private set; }

    public int UnloadedCount { get; private set; }

    private void UpdateStateText()
    {
        _stateText.Text = DataContext is ProbeViewModel vm
            ? $"InstanceId={vm.InstanceId} Counter={vm.Counter} Note={vm.Note} Loaded={LoadedCount} Unloaded={UnloadedCount}"
            : "DataContext=(null)";
    }
}
