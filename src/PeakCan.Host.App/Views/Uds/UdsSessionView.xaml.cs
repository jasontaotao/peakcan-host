using System.Collections.Specialized;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using PeakCan.Host.App.ViewModels.Uds;

namespace PeakCan.Host.App.Views.Uds;

/// <summary>
/// 诊断会话视图（原 UdsWindow 的顶部工具条 + 通信参数 + 日志）。
/// <para>
/// <b>最重的一个视图</b>：会话条 + ODX + 通信参数 + 事务列表 + 输出日志 + 清空。
/// 它们共享同一个 <see cref="UdsViewModel"/> 单例。
/// </para>
/// <para>
/// <b>日志着色与裁剪必须在 code-behind</b>：直接绑 <c>ObservableCollection</c> 到
/// <c>RichTextBox</c> 会丢失按级别着色与 500 行上限——那是 WPF 的已知限制，不是选择。
/// </para>
/// </summary>
public partial class UdsSessionView : UserControl
{
    /// <summary>日志显示的硬上限（回填与增量追加共用，避免两条路径行为不一致）。</summary>
    private const int MaxLogLines = 500;

    private static readonly SolidColorBrush WarnBrush = Freeze(Color.FromRgb(0x8A, 0x5B, 0x00));
    private static readonly SolidColorBrush ErrorBrush = Freeze(Color.FromRgb(0xD6, 0x27, 0x28));

    private static SolidColorBrush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public UdsSessionView()
    {
        InitializeComponent();
        Loaded += (_, _) => OnLoadedInternal();
        Unloaded += (_, _) => OnUnloadedInternal();
        DataContextChanged += (_, e) =>
        {
            OnUnloadedInternal();
            if (e.NewValue is UdsViewModel) OnLoadedInternal();
        };
    }

    internal void OnLoadedInternal()
    {
        if (DataContext is not UdsViewModel vm) return;

        // 幂等：先退订再订阅，重挂不会累加订阅者。
        vm.OutputLog.CollectionChanged -= OnLogCollectionChanged;
        vm.OutputLog.CollectionChanged += OnLogCollectionChanged;

        // 通信参数 2Hz 轮询随视图挂载启动（窗口时代挂在 DataContextChanged）。
        vm.Params.StartPolling();

        // 补上挂载前已经存在的日志（重开视图时单例集合里还有历史）。
        // **只回填最后 500 行**：OutputLog 本身无上限，长会话可能有上万条；
        // 全量回填会一次创建上万个 Run 卡住 UI，而且与 Add 路径的 500 行上限不一致
        // （Add 路径会裁，回填路径不裁——重开后反而显示得比之前更多）。
        LogParagraph.Inlines.Clear();
        foreach (var line in vm.OutputLog.Skip(Math.Max(0, vm.OutputLog.Count - MaxLogLines)))
            AppendLine(line);
    }

    internal void OnUnloadedInternal()
    {
        if (DataContext is not UdsViewModel vm) return;

        vm.OutputLog.CollectionChanged -= OnLogCollectionChanged;
        vm.Params.StopPolling();
    }

    /// <summary>测试接缝：模拟 WPF 的 Unloaded/Loaded，不依赖真实可视树。</summary>
    internal void RaiseUnloadedForTest() => OnUnloadedInternal();

    internal void RaiseLoadedForTest() => OnLoadedInternal();

    private void OnLogCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Reset:
                LogParagraph.Inlines.Clear();
                return;
            case NotifyCollectionChangedAction.Add:
                if (e.NewItems is null) return;
                foreach (UdsLogLine line in e.NewItems) AppendLine(line);
                LogBox.ScrollToEnd();
                while (LogParagraph.Inlines.Count > MaxLogLines)
                    LogParagraph.Inlines.Remove(LogParagraph.Inlines.FirstInline);
                return;
        }
    }

    private void AppendLine(UdsLogLine line)
        => LogParagraph.Inlines.Add(new Run($"[{line.Timestamp}] {line.Message}")
        {
            Foreground = line.Level switch
            {
                "Warn" => WarnBrush,
                "Error" => ErrorBrush,
                _ => null,
            },
        });
}
