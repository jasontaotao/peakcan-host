using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.Analysis.Session;

/// <summary>
/// NM 分析需要的会话视图。桌面端由 TraceSessionRegistry + TraceSessionService
/// 适配实现；headless 端由 HeadlessTraceStore 实现。
/// <para>
/// 之所以不直接依赖 App 层的 <c>ITraceSessionRegistry</c> / <c>ITraceSessionService</c>：
/// NM 分析要迁到 Analysis（headless MCP 复用），而这两个接口住在 App 且带
/// WPF 会话语义。这里只保留分析真正用到的五项：master 源、源列表、
/// 加载代数（NM 缓存 key 的内容版本）、逐源服务与逐源帧快照。
/// </para>
/// </summary>
public interface ISessionSources
{
    /// <summary>master source 的 SourceId；null = 未设置。</summary>
    string? MasterSourceId { get; }

    /// <summary>当前会话内的全部 source id（顺序与 registry 一致）。</summary>
    IReadOnlyList<string> SourceIds { get; }

    /// <summary>
    /// 该 source 的加载代数（spec §10.1 的 trace 内容版本）。
    /// 进入 NM 报告缓存 key；未知 source 返回 0（「未记录代数」）。
    /// </summary>
    int GetLoadVersion(string sourceId);

    /// <summary>该 source 的底层服务；未知 sourceId 返回 null。</summary>
    ITraceViewerService? GetService(string sourceId);

    /// <summary>该 source 的帧快照（防御性副本）；未知 sourceId 返回空。</summary>
    IReadOnlyList<ReplayFrame> GetFrames(string sourceId);
}
