using System.IO;
using System.Security.Cryptography;
using PeakCan.Host.App.Services.ChatTools;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.Core.Analysis.Nm;
using PeakCan.Host.Core.Replay;
using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.App.Services.Nm;

/// <summary>
/// NM 分析的唯一归属（singleton）。
/// <para>
/// <b>为什么必须从 TraceViewerViewModel 抽出来</b>：AI 对话是单例，而
/// TraceViewerViewModel 是 transient（每次开窗新建）。若 NM 分析还挂在窗口 VM 上，
/// 单例工具上下文会钉住一个已关闭窗口的实例——泄漏，且「关窗后 AI 仍要能查 NM」
/// 直接失效。
/// </para>
/// <para>
/// <b>哪些状态是会话级</b>：报告缓存、DBC 哈希 memo、用户选择的企标 profile
/// （<see cref="NmExplicitProfilePath"/> / <see cref="NmProfileOptOut"/>）。
/// 这些不该随窗口开关重置——用户选了哪份企标是会话决定。
/// </para>
/// </summary>
public sealed class NmAnalysisService
{
    private readonly ITraceSessionRegistry _registry;
    private readonly ITraceSessionService _session;
    private readonly DbcService _dbcService;
    private readonly NmReportCache _cache = new();
    // DBC 哈希 memo：重活已移入 Task.Run，可能被并发调用读写，必须加锁。
    private readonly Lock _dbcHashGate = new();
    private string? _dbcHash;
    private string? _dbcHashPath;
    private long _dbcHashLength;
    private DateTime _dbcHashWriteUtc;

    public NmAnalysisService(
        ITraceSessionRegistry registry,
        ITraceSessionService session,
        DbcService dbcService)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _dbcService = dbcService ?? throw new ArgumentNullException(nameof(dbcService));
    }

    /// <summary>
    /// 测试接缝：在后台线程真正开始读盘/哈希前触发一次，供测试确认重活不在调用线程。
    /// 生产路径保持 null。
    /// </summary>
    internal Action? HeavyWorkProbe { get; set; }

    /// <summary>
    /// 会话显式选择的企标 profile 路径（spec §10.1 搜索顺序的第 1 级）。
    /// null = 用户没选，走自动搜索。
    /// </summary>
    public string? NmExplicitProfilePath { get; set; }

    /// <summary>
    /// 用户主动选择「未选择企标（仅观测）」。
    /// <para>
    /// 独立于 <see cref="NmExplicitProfilePath"/>：后者为 null 的含义是「用户没表态」，
    /// 若把「明确不要」也编码成 null，自动搜索会立刻把发现的那份 profile 重新选中。
    /// </para>
    /// </summary>
    public bool NmProfileOptOut { get; set; }

    /// <summary>两个全局 profile 根目录（spec §10.1）。可覆写是为了测试指向临时目录。</summary>
    public string AppDataProfilesRoot { get; set; } =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "PeakCan", "profiles");

    public string InstallProfilesRoot { get; set; } =
        Path.Combine(AppContext.BaseDirectory, "profiles");

    /// <summary>清空报告缓存。profile 文件变化 / DBC 更换 / 用户改选择后必须调。</summary>
    public void InvalidateCache() => _cache.Invalidate();

    /// <summary>测试接缝：验证 partial 结果确实没有进入缓存。</summary>
    internal bool TryGetCachedReport(NmCacheKey key, out NmReport report)
        => _cache.TryGet(key, out report);

    /// <summary>
    /// 写入报告缓存。spec §9.4：取消/超时产生的 partial 结果只属于本次请求，
    /// 不得写入缓存供后续请求当成完整结果复用。
    /// </summary>
    internal void StoreReport(NmCacheKey key, NmReport report)
    {
        if (report.IsPartial) return;
        _cache.Put(key, report);
    }

    /// <summary>
    /// 取 NM 分析快照。实现方负责：解析 source/channel、在调用线程取帧/DBC 快照、
    /// 合并 sidecar、查缓存，缓存未命中时在后台线程跑 <see cref="NmAnalyzer"/>。
    /// </summary>
    public async Task<NmToolSnapshot> GetSnapshotAsync(NmToolQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);

        // UI 线程只做快照捕获：帧列表加载后不可变，路径/窗口都是只读值。
        var sourceId = string.IsNullOrEmpty(query.SourceId) ? _session.MasterSourceId : query.SourceId;
        if (string.IsNullOrEmpty(sourceId))
            throw new InvalidOperationException("没有已加载的 trace source");

        var service = _registry.GetService(sourceId)
            ?? throw new InvalidOperationException($"unknown source_id: {sourceId}");

        var frames = service.LoadedFrames;
        // trace 内容版本（spec §10.1）：来自 registry 的加载代数。
        var traceLoadVersion = _registry.Sources
            .FirstOrDefault(s => string.Equals(s.SourceId, sourceId, StringComparison.Ordinal))
            ?.LoadVersion ?? 0;
        // 多通道且未指定 channel 时分析器只会返回空选择；这里直接报错，
        // 避免把「不知道看哪个通道」呈现成「没有 NM」。
        EnsureSingleChannel(frames, query.Channel);
        var dbc = _dbcService.Current;
        var dbcPath = string.IsNullOrEmpty(dbc?.SourcePath) ? null : dbc.SourcePath;
        var start = query.TStart ?? 0.0;
        var end = query.TEnd ?? (frames.Count > 0 ? frames[^1].Timestamp + 1e-9 : 0.0);
        var windowRef = query.WindowRef ?? "full";
        var profileOptions = ProfileSearchOptions();

        // 整份 DBC 读盘 + SHA256、sidecar 读盘、profile 构建/合并都是重活：
        // 全部放进 Task.Run，UI 线程只等待结果（spec §10：UI 线程单次阻塞 < 100ms）。
        return await Task.Run(() =>
        {
            var dbcHash = ComputeDbcHash(dbc, dbcPath);

            var supplement = dbcPath is null ? null : NmSidecarStore.Load(dbcPath);
            // 原因字典按 sidecar 的显式 reasons_path 加载；相对路径相对 DBC 目录。
            var reasonLoad = LoadReasonDictionary(dbcPath, supplement?.ReasonsPath);
            // spec §6.6.6：sidecar 记录的是另一份 DBC 时，布局字节与报文选择器都按旧 DBC
            // 绑定，必须一并丢弃；timings/features/nodes 等仍按用户输入合并。
            var staleSidecar = supplement?.DbcHash is { Length: > 0 } sidecarHash
                && !string.Equals(sidecarHash, dbcHash, StringComparison.OrdinalIgnoreCase);
            var profile = NmSupplementMerger.Merge(
                NmProfileBuilder.Build(dbc, dbcPath), supplement,
                applyLayout: !staleSidecar, applySelectors: !staleSidecar);
            if (staleSidecar)
            {
                profile = AppendDbcHashConflict(profile, supplement!.DbcHash!, dbcHash);
            }

            // 企标 profile（spec §10.1 三级搜索）：显式选择 > DBC 同目录 > AppData > 安装目录。
            // 用户主动 opt-out 时仍要枚举候选，只是不选中（EnumerateOnly）。
            var search = profileOptions.OptOut
                ? NmStandardProfileLocator.EnumerateOnly(dbcPath, profileOptions.Options)
                : NmStandardProfileLocator.Search(dbcPath, profileOptions.Options);
            NmStandardProfile? selected = search.Selected;
            IReadOnlyDictionary<string, NmStandardProfile>? registry = null;
            if (selected is not null)
            {
                registry = search.Registry;
                var flat = NmStandardFlattener.Flatten(selected, registry);
                NmStandardValidator.ValidateFlattened(flat);
                profile = NmStandardProfileBinding.Bind(profile, flat);
            }

            // 企标身份与报告 StandardId 同源（id@version）：换只差身份的 profile 也必须失效。
            var standardId = selected is null
                ? null
                : $"{selected.StandardId}@{selected.Version}";
            // spec §10.1 的 key 身份：profile 语义由 canonical hash 承载，
            // trace 内容版本由加载代数承载。
            //
            // **DBC 信号布局仍必须参与**：分析器直接消费 DBC 的信号定义
            // （signal_change 事件、NmStsResolver 的编码交叉校验、SignalDecode 能力），
            // 而 NmProfile.Messages 不含信号信息。
            var key = new NmCacheKey(
                sourceId, query.Channel, start, end, windowRef,
                frames.Count, traceLoadVersion,
                string.Concat(
                    NmCanonicalProfileHash.Compute(profile, standardId),
                    ":",
                    NmDbcSignalHash.Compute(dbc)),
                NmAnalyzer.EngineVersion)
            {
                ReasonDictionaryHash = NmReasonCacheToken.For(
                    reasonLoad.Dictionary, reasonLoad.Note),
            };

            // 缓存读写仍在同一后台临界区内，保证命中/写入不会与 UI 线程交错。
            if (_cache.TryGet(key, out var cached))
                return new NmToolSnapshot(
                    sourceId, query.Channel, dbcPath, dbcHash, profile,
                    WithStaleSidecarAssumption(cached, staleSidecar), frames)
                {
                    ProfileCandidates = search.Candidates,
                    ProfileLevel = search.Level,
                    FailedProfilePaths = search.FailedPaths,
                };

            var request = new NmAnalysisRequest(
                sourceId, query.Channel, frames, dbc, profile, start, end, windowRef,
                Standard: selected, Reasons: reasonLoad.Dictionary,
                ReasonDictionaryNote: reasonLoad.Note);

            var report = NmAnalyzer.Analyze(request, ct);
            StoreReport(key, report);
            return new NmToolSnapshot(
                sourceId, query.Channel, dbcPath, dbcHash, profile,
                WithStaleSidecarAssumption(report, staleSidecar), frames)
            {
                ProfileCandidates = search.Candidates,
                ProfileLevel = search.Level,
                FailedProfilePaths = search.FailedPaths,
            };
        }, ct).ConfigureAwait(false);
    }

    private readonly record struct ProfileSearch(NmProfileSearchOptions Options, bool OptOut);

    /// <summary>
    /// 构造本次搜索的选项（spec §10.1）。
    /// <para>
    /// opt-out 时也必须给出完整根目录：选择器要能列出「选回来」的选项，
    /// 否则用户点一次「未选择」就永久失去选择能力。唯一要挡的是显式路径。
    /// </para>
    /// </summary>
    private ProfileSearch ProfileSearchOptions()
        => new(
            new NmProfileSearchOptions(
                ExplicitPath: NmProfileOptOut ? null : NmExplicitProfilePath,
                AppDataProfilesRoot: AppDataProfilesRoot,
                InstallProfilesRoot: InstallProfilesRoot),
            NmProfileOptOut);

    private static readonly string[] DbcHashConflictSources = ["sidecar", "dbc"];

    /// <summary>
    /// 显式加载原因字典。路径为空返回 (null, null)；加载失败返回错误说明，不抛到调用方。
    /// </summary>
    private static (LoadedNmReasonDictionary? Dictionary, string? Note) LoadReasonDictionary(
        string? dbcPath, string? reasonsPath)
    {
        if (string.IsNullOrWhiteSpace(reasonsPath)) return (null, null);
        if (dbcPath is null) return (null, "原因字典已配置，但没有 DBC 路径无法解析相对路径");
        var full = NmReasonDictionaryStore.ResolvePath(dbcPath, reasonsPath);
        try
        {
            return (NmReasonDictionaryStore.LoadFrom(full), null);
        }
        catch (NmReasonDictionaryException ex)
        {
            return (null, "原因字典不可用：" + ex.Message);
        }
    }

    /// <summary>DBC hash 不匹配时把冲突写进 profile，使 NM_CONFIG_CONFLICT finding 与面板黄色条出现。</summary>
    private static NmProfile AppendDbcHashConflict(NmProfile profile, string oldHash, string newHash)
        => profile with
        {
            Conflicts = profile.Conflicts
                .Append(new NmConfigConflict(
                    "dbc_hash", new[] { oldHash, newHash }, DbcHashConflictSources))
                .ToArray(),
        };

    private const string StaleSidecarAssumption =
        "sidecar 属于另一份 DBC，布局未套用（stale_sidecar）";

    private static NmReport WithStaleSidecarAssumption(NmReport report, bool staleSidecar)
    {
        if (!staleSidecar) return report;
        return report.Assumptions.Contains(StaleSidecarAssumption, StringComparer.Ordinal)
            ? report
            : report with
            {
                Assumptions = report.Assumptions.Append(StaleSidecarAssumption).ToArray(),
            };
    }

    /// <summary>
    /// 列出某个 source 的通道（升序）。sourceId 为空时按 master 解析（与
    /// <see cref="GetSnapshotAsync"/> 同源）；无可用 source 时返回空列表。
    /// <para>
    /// 仅供 UI 列出可选项——是否分析、选哪个通道必须由用户显式决定，
    /// 这里不做任何选择或推导（多通道不混算，见 <see cref="EnsureSingleChannel"/>）。
    /// </para>
    /// </summary>
    public IReadOnlyList<ushort> GetChannels(string? sourceId = null)
    {
        var resolved = string.IsNullOrEmpty(sourceId) ? _session.MasterSourceId : sourceId;
        if (string.IsNullOrEmpty(resolved)) return Array.Empty<ushort>();

        var service = _registry.GetService(resolved);
        if (service is null) return Array.Empty<ushort>();

        return service.LoadedFrames
            .Select(f => f.Channel)
            .Distinct()
            .OrderBy(c => c)
            .ToArray();
    }

    /// <summary>
    /// 多通道 trace 未指定 channel 时无法给出唯一 NM 结论：明确报错并列出可用通道。
    /// 指定了 channel 或只有一个通道时放行。
    /// </summary>
    public static void EnsureSingleChannel(IReadOnlyList<ReplayFrame> frames, ushort? channel)
    {
        if (channel is not null) return;
        var channels = frames.Select(f => f.Channel).Distinct().OrderBy(c => c).ToArray();
        if (channels.Length > 1)
            throw new InvalidOperationException(
                $"多通道 trace（可用 channel: {string.Join(", ", channels)}），请指定 channel");
    }

    private string ComputeDbcHash(DbcDocument? dbc, string? path)
    {
        if (dbc is null) return "none";
        if (path is null) return "inline";

        HeavyWorkProbe?.Invoke();
        lock (_dbcHashGate)
        {
            try
            {
                // memo 必须随文件内容变化失效：同路径重载 DBC 后长度/mtime 会变，
                // 只比较 path 会把旧 DBC 的 report 复用给新 profile。
                var info = new FileInfo(path);
                var length = info.Length;
                var writeUtc = info.LastWriteTimeUtc;
                if (_dbcHashPath == path && _dbcHash is not null
                    && _dbcHashLength == length && _dbcHashWriteUtc == writeUtc)
                {
                    return _dbcHash;
                }

                _dbcHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
                _dbcHashPath = path;
                _dbcHashLength = length;
                _dbcHashWriteUtc = writeUtc;
                return _dbcHash;
            }
            catch (IOException)
            {
                return "unreadable";
            }
            catch (UnauthorizedAccessException)
            {
                return "unreadable";
            }
        }
    }
}
