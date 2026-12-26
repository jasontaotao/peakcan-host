using System.ComponentModel;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.DataSources;
using PeakCan.Host.Core.Resources;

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
    private readonly IDataSourceRegistry? _dataSources;
    private readonly IProjectResources? _resources;
    private readonly HashSet<string> _activeSourceIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DataSourceKey> _keysBySourceId = new(StringComparer.Ordinal);
    private string? _committedSourceId;

    public UdsOfflineSourceTracker(
        WorkspaceContext context, UdsLogAnalysisViewModel vm,
        IDataSourceRegistry? dataSources = null,
        IProjectResources? resources = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        _dataSources = dataSources;
        _resources = resources;
        // 初始已有报告只记录，不标失效：它不是「刚被替换」；但已提交来源要登记，
        // 否则 EvidenceSourceVersion 查不到版本。
        _committedSourceId = vm.Report?.SourceId;
        if (!string.IsNullOrEmpty(_committedSourceId))
        {
            _activeSourceIds.Add(_committedSourceId);
            PublishSource(_committedSourceId);
        }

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

        if (invalidatePrevious)
        {
            // 完整报告替换掉全部之前仍活跃的来源（含更早以前 partial 保留的旧完整报告），
            // 否则旧 key 会永久留在注册表 Active 里。
            var previousIds = _activeSourceIds
                .Where(id => !string.Equals(id, newSourceId, StringComparison.Ordinal))
                .ToList();
            foreach (var oldId in previousIds)
            {
                _context.MarkUnresolved(oldId);
                if (_keysBySourceId.Remove(oldId, out var oldKey))
                    _dataSources?.Invalidate(oldKey);
                _activeSourceIds.Remove(oldId);
            }
        }

        if (_keysBySourceId.Remove(newSourceId, out var existingKey))
            _dataSources?.Invalidate(existingKey);

        _context.MarkResolved(newSourceId);
        _committedSourceId = newSourceId;
        _activeSourceIds.Add(newSourceId);
        PublishSource(newSourceId);
    }

    private void PublishSource(string sourceId)
    {
        if (_dataSources is null) return;
        // 离线报告 SourceId 是文件内容指纹；登记为离线只读来源供证据/查询校验版本。
        // 若台账已有同一文件的工作区资源（恢复场景），来源必须关联其资源 id，
        // 这样资源卸载联动失效才能命中该来源。
        _keysBySourceId[sourceId] = _dataSources.Publish(
            sourceId,
            DataSourceKind.OfflineReadOnly,
            resourceId: ResolveResourceId(sourceId),
            channelHandle: null,
            parseConfigFingerprint: sourceId,
            epoch: 0,
            displayLabel: _vm.FilePath is { Length: > 0 } path
                ? System.IO.Path.GetFileName(path)
                : null).Key;
    }

    private string ResolveResourceId(string sourceId)
    {
        if (_resources is null) return sourceId;
        var reportPath = _vm.Report?.SourcePath;
        var vmPath = _vm.FilePath;
        var all = _resources.All;
        foreach (var resource in all)
        {
            if (resource.Path is { Length: > 0 } path
                && (PathEquals(path, reportPath) || PathEquals(path, vmPath)))
            {
                return resource.Id;
            }
        }

        foreach (var resource in all)
        {
            if (string.Equals(resource.Fingerprint, sourceId, StringComparison.Ordinal))
                return resource.Id;
        }

        return sourceId;
    }

    private static bool PathEquals(string left, string? right)
    {
        if (string.IsNullOrWhiteSpace(right)) return false;
        return string.Equals(
            SafeFullPath(left), SafeFullPath(right), StringComparison.OrdinalIgnoreCase);
    }

    private static string SafeFullPath(string path)
    {
        try
        {
            return System.IO.Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
            or System.IO.PathTooLongException)
        {
            return path;
        }
    }

    /// <summary>真正的关闭/丢弃（最后一个 UDS 视图移除）。分析起点不算。</summary>
    public void OnSourceClosed()
    {
        foreach (var id in _activeSourceIds)
            _context.MarkUnresolved(id);
        foreach (var key in _keysBySourceId.Values)
            _dataSources?.Invalidate(key);
        _activeSourceIds.Clear();
        _keysBySourceId.Clear();
        _committedSourceId = null;
    }

    public void Dispose() => _vm.PropertyChanged -= OnReportChanged;
}
