using PeakCan.Host.App.Workspace.Docking;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class AppShellViewModel
{
    private TraceViewerViewModel? _traceViewerViewModel;

    /// <summary>当前 traceviewer 的 ViewModel；未物化或已移除时为 null。</summary>
    public TraceViewerViewModel? TraceViewer => _traceViewerViewModel;

    /// <summary>控制器状态为 Visible/Hidden 时为 true；保存会话据此拒绝失败/已移除实例。</summary>
    public bool TraceViewerUsable { get; private set; }

    /// <summary>
    /// 由目录工厂调用：确保单实例并返回新建的 VM。
    /// 已有当前实例时直接抛错——重复创建说明控制器/事件接线有 bug。
    /// </summary>
    internal TraceViewerViewModel CreateTraceViewerViewModel()
    {
        if (_traceViewerViewModel is not null)
            throw new InvalidOperationException("追踪查看器已有当前实例；单实例策略下不得重复创建");

        var vm = _traceViewerFactory();
        _traceViewerViewModel = vm;
        OnPropertyChanged(nameof(TraceViewer));
        return vm;
    }

    /// <summary>释放当前 VM（Remove / 应用退出 / 失败且内容已脱离时调用）。幂等。</summary>
    internal void DisposeCurrentTraceViewer()
    {
        var vm = _traceViewerViewModel;
        if (vm is null) return;

        _traceViewerViewModel = null;
        TraceViewerUsable = false;
        OnPropertyChanged(nameof(TraceViewer));
        OnPropertyChanged(nameof(TraceViewerUsable));
        vm.Dispose();
    }

    /// <summary>控制器状态回写；只有 Visible/Hidden 可保存会话。</summary>
    internal void UpdateTraceViewerState(ViewInstanceState state)
    {
        var usable = state is ViewInstanceState.Visible or ViewInstanceState.Hidden;
        if (usable == TraceViewerUsable) return;

        TraceViewerUsable = usable;
        OnPropertyChanged(nameof(TraceViewerUsable));
    }
}
