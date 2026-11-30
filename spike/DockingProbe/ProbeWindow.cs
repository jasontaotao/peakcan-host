using System.IO;
using System.Windows;
using System.Windows.Controls;
using AvalonDock;
using AvalonDock.Layout;
using AvalonDock.Themes;

namespace DockingProbe;

/// <summary>
/// 最小停靠宿主：一个 DockingManager + 一个 LayoutAnchorable 包住 ProbeView。
/// 自检和人工验收共用同一套布局。
/// </summary>
public sealed class ProbeWindow : Window
{
    public ProbeWindow(bool interactive)
    {
        Title = interactive
            ? "DockingProbe - 人工验收（150% 缩放 / 副屏拖出拖回）"
            : "DockingProbe - self-test";
        Width = 900;
        Height = 600;
        Left = 40;
        Top = 40;

        ViewModel = new ProbeViewModel();
        View = new ProbeView { DataContext = ViewModel };

        Anchorable = new LayoutAnchorable
        {
            Title = "Trace Probe",
            ContentId = "trace-probe",
            Content = View,
            CanFloat = true,
            CanClose = false,
        };

        var pane = new LayoutAnchorablePane();
        pane.Children.Add(Anchorable);

        var panel = new LayoutPanel();
        panel.Children.Add(pane);

        Manager = new DockingManager
        {
            Layout = new LayoutRoot { RootPanel = panel },
            Theme = new GenericTheme(),
            AllowFloatingWindows = true,
        };

        if (!interactive)
        {
            Content = Manager;
            return;
        }

        // 手工验收：按钮触发程序化 Float/Dock，人工观察缩放和拖拽表现。
        var bar = new StackPanel { Orientation = Orientation.Horizontal };
        var floatButton = new Button { Content = "Float", Margin = new Thickness(6) };
        floatButton.Click += (_, _) => Anchorable.Float();
        var dockButton = new Button { Content = "Dock", Margin = new Thickness(6) };
        // LayoutContent.Dock() 在单窗格浮动后会把内容放回浮动窗自身（5.1.0 已知限制），
        // 人工验收统一走 DockAllFloatingWindows()，与 SelfTestRunner 的结论一致。
        dockButton.Click += (_, _) => Manager.DockAllFloatingWindows();

        // 真实拖拽诊断：记录 Win32 移动消息与库内部拖拽状态，用于定位
        // "副屏浮动窗拖不回主窗、无合并图标"。日志文件落在 artifacts 下。
        var logPath = Path.Combine(AppContext.BaseDirectory, "drag-diagnostics.log");
        Diagnostics = new DragDiagnostics(Manager, line => Console.WriteLine($"[diag] {line}"), logPath);

        var logButton = new Button { Content = "保存日志", Margin = new Thickness(6) };
        logButton.Click += (_, _) =>
        {
            Diagnostics.Flush();
            Status.Text = $"诊断日志已写入 {logPath}";
        };

        bar.Children.Add(floatButton);
        bar.Children.Add(dockButton);
        bar.Children.Add(logButton);

        Status = new TextBlock
        {
            Margin = new Thickness(6, 0, 6, 4),
            TextWrapping = TextWrapping.Wrap,
            Text = $"诊断已开启。把浮动窗拖到 100% 副屏再拖回主窗，然后点「保存日志」。日志：{logPath}",
        };

        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        DockPanel.SetDock(Status, Dock.Top);
        root.Children.Add(Status);
        root.Children.Add(Manager);
        Content = root;

        Closed += (_, _) => Diagnostics.Flush();
    }

    public DockingManager Manager { get; }

    public LayoutAnchorable Anchorable { get; }

    public ProbeView View { get; }

    public ProbeViewModel ViewModel { get; }

    internal DragDiagnostics? Diagnostics { get; }

    private TextBlock Status { get; } = new();
}
