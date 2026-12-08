using PeakCan.Host.Analysis.Session;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.Services.Trace;

/// <summary>
/// 桌面端适配器：把 App 的 <see cref="ITraceSessionRegistry"/> +
/// <see cref="ITraceSessionService"/> 收敛成 Analysis 层的
/// <see cref="ISessionSources"/>。NM 分析只依赖后者，便于后续整体迁到
/// Analysis（headless 端换用 HeadlessTraceStore 实现）。
/// </summary>
public sealed class SessionSourcesAdapter : ISessionSources
{
    private readonly ITraceSessionRegistry _registry;
    private readonly ITraceSessionService _session;

    public SessionSourcesAdapter(ITraceSessionRegistry registry, ITraceSessionService session)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _session = session ?? throw new ArgumentNullException(nameof(session));
    }

    public string? MasterSourceId => _session.MasterSourceId;

    public IReadOnlyList<string> SourceIds =>
        _registry.Sources.Select(s => s.SourceId).ToArray();

    public int GetLoadVersion(string sourceId) =>
        _registry.Sources
            .FirstOrDefault(s => string.Equals(s.SourceId, sourceId, StringComparison.Ordinal))
            ?.LoadVersion ?? 0;

    public ITraceViewerService? GetService(string sourceId) => _registry.GetService(sourceId);

    public IReadOnlyList<ReplayFrame> GetFrames(string sourceId) => _registry.GetFrames(sourceId);
}
