using System.ComponentModel;
using PeakCan.Host.App.ViewModels.Uds;

namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// UDS 离线报告的源生命周期适配器（4e-4 §3.1）。
/// <para>
/// <b>为什么只认「非 null 提交」</b>：<see cref="UdsLogAnalysisViewModel.AnalyzeAsync"/>
/// 每次进入都先 <c>Report = null</c>，成功后才提交新报告。null 既可能是分析开始，
/// 也可能是失败/取消——把它当卸载信号会让同名重载先假失效、失败时永久失效。
/// </para>
/// <para>
/// 真正的关闭只有一个触发器：最后一个 UDS 视图被移除时，AppShell 在
/// <c>DomainStopForClose</c> 里显式调用 <see cref="OnSourceClosed"/>。
/// 应用退出没有可观察状态，本适配器不参与。
/// </para>
/// </summary>
internal sealed class UdsOfflineSourceTracker : IDisposable
{
    private readonly WorkspaceContext _context;
    private readonly UdsLogAnalysisViewModel _vm;
    private string? _committedSourceId;

    public UdsOfflineSourceTracker(WorkspaceContext context, UdsLogAnalysisViewModel vm)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        // 初始已有报告只记录，不标失效：它不是「刚被替换」。
        _committedSourceId = vm.Report?.SourceId;
        vm.PropertyChanged += OnReportChanged;
    }

    private void OnReportChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(UdsLogAnalysisViewModel.Report)) return;
        // Report=null 是分析起点/失败/取消，不是卸载；只有提交新报告才算换源。
        // 部分报告（IsPartial）同样是取消产物：它成为当前报告，但不算「旧源被替换」——
        // 旧链接应提示「已不在当前分析页中」，而不是「来源已卸载」（§3.1 语义表）。
        if (_vm.Report is { } report)
            Commit(report.SourceId, invalidatePrevious: !report.IsPartial);
    }

    /// <summary>新报告提交：完整报告替换旧源；部分报告只切换当前源、不标旧源失效。</summary>
    internal void Commit(string newSourceId, bool invalidatePrevious = true)
    {
        if (string.IsNullOrEmpty(newSourceId)) return;
        if (string.Equals(_committedSourceId, newSourceId, StringComparison.Ordinal)) return;

        if (invalidatePrevious && _committedSourceId is { } oldId)
            _context.MarkUnresolved(oldId);
        _context.MarkResolved(newSourceId);
        _committedSourceId = newSourceId;
    }

    /// <summary>真正的关闭/丢弃（最后一个 UDS 视图移除）。分析起点不算。</summary>
    public void OnSourceClosed()
    {
        if (_committedSourceId is { } id) _context.MarkUnresolved(id);
        _committedSourceId = null;
    }

    public void Dispose() => _vm.PropertyChanged -= OnReportChanged;
}
