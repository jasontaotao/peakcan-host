using PeakCan.Host.App.Services.ChatTools;
using PeakCan.Host.App.Services.Nm;
using PeakCan.Host.Core.Analysis.Nm;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// NM 分析的**窗口侧转发**。分析主体已抽到单例 <see cref="NmAnalysisService"/>
/// （AI 对话是单例，不能挂在 transient 的窗口 VM 上）。
/// <para>
/// 这里保留同名成员是为了让 NM 面板（<c>NmPanelFlow</c>）与既有测试零改动：
/// 面板是窗口 UI，它读写 profile 选择本来就应该落到会话级服务上。
/// </para>
/// </summary>
public sealed partial class TraceViewerViewModel
{
    /// <summary>
    /// 会话级 NM 分析服务。生产由 DI 注入同一单例；测试构造未注入时用本地实例兜底
    /// （与 <c>_j1939Reassembly</c> 同款模式），保证既有测试构造签名不变。
    /// </summary>
    private readonly NmAnalysisService _nmAnalysis;

    /// <summary>测试接缝转发：确认重活不在调用线程。</summary>
    internal Action? NmHeavyWorkProbe
    {
        get => _nmAnalysis.HeavyWorkProbe;
        set => _nmAnalysis.HeavyWorkProbe = value;
    }

    /// <summary>会话显式选择的企标 profile 路径（转发到服务）。</summary>
    internal string? NmExplicitProfilePath
    {
        get => _nmAnalysis.NmExplicitProfilePath;
        set => _nmAnalysis.NmExplicitProfilePath = value;
    }

    /// <summary>用户主动选择「未选择企标（仅观测）」（转发到服务）。</summary>
    internal bool NmProfileOptOut
    {
        get => _nmAnalysis.NmProfileOptOut;
        set => _nmAnalysis.NmProfileOptOut = value;
    }

    /// <summary>profile 根目录（转发；测试指向临时目录）。</summary>
    internal string NmAppDataProfilesRoot
    {
        get => _nmAnalysis.AppDataProfilesRoot;
        set => _nmAnalysis.AppDataProfilesRoot = value;
    }

    internal string NmInstallProfilesRoot
    {
        get => _nmAnalysis.InstallProfilesRoot;
        set => _nmAnalysis.InstallProfilesRoot = value;
    }

    /// <summary>测试接缝：验证 partial 结果确实没有进入缓存。</summary>
    internal bool TryGetCachedNmReport(NmCacheKey key, out NmReport report)
        => _nmAnalysis.TryGetCachedReport(key, out report);

    /// <summary>写入报告缓存（partial 不缓存，spec §9.4）。</summary>
    internal void StoreNmReport(NmCacheKey key, NmReport report)
        => _nmAnalysis.StoreReport(key, report);

    /// <summary>清空报告缓存。profile 文件变化 / DBC 更换 / 改选择后必须调。</summary>
    private void InvalidateNmCache() => _nmAnalysis.InvalidateCache();

    /// <summary>多通道 trace 未指定 channel 时明确报错（转发到服务，测试直接调这里）。</summary>
    internal static void EnsureSingleChannel(IReadOnlyList<ReplayFrame> frames, ushort? channel)
        => NmAnalysisService.EnsureSingleChannel(frames, channel);
}
