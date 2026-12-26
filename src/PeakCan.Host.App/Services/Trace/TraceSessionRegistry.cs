using System.IO;
using Microsoft.Extensions.Logging;
using ScottPlot;
using PeakCan.Host.Core.DataSources;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Resources;
using PeakCan.Host.Core.Services;

namespace PeakCan.Host.App.Services.Trace;

/// <summary>
/// v3.2.0 MINOR: default <see cref="ITraceSessionRegistry"/> impl.
/// Owns a <c>Dictionary&lt;string, (ITraceViewerService Service, TraceSource Meta)&gt;</c>.
/// Each <see cref="LoadAsync"/> call instantiates a fresh
/// <see cref="TraceViewerService"/> (per-load disposable) — the registry
/// disposes it on <see cref="UnloadAsync"/>.
/// </summary>
public sealed class TraceSessionRegistry : ITraceSessionRegistry
{
    private readonly ITracePalette _palette;
    private readonly ILoggerFactory _loggerFactory;
    // v3.10.0 MINOR T4 (H5): thread ReplayOptions down to each per-load
    // TraceViewerService so the operator's appsettings.json:Replay:MaxFileSizeBytes
    // value reaches the parser layer in production. Pre-fix, the 1-arg
    // TraceViewerService ctor defaulted to ReplayOptions.Default (200 MB)
    // and the DI-injected ReplayOptions singleton was silently discarded —
    // the configurability goal in the ReplayOptions XML doc was unmet.
    private readonly ReplayOptions _options;
    // M2.4b（spec §5-D6.7）：保留注入点（Phase 3 App 侧 SecOC 接线时使用）。
    // 注意：离线源不产 verdict，UnloadAsync 不做全局 Clear（见 UnloadAsync 注释）。
    private readonly PeakCan.Host.Infrastructure.Channel.SecOc.SecOcVerdictTable? _secOcVerdicts;
    private readonly IDataSourceRegistry? _dataSources;
    private readonly IProjectResources? _resources;
    private readonly IAscContentHasher? _hasher;

    private readonly Dictionary<string, Entry> _sources = new(StringComparer.Ordinal);
    // 离线来源 SourceId → 当前登记的 DataSourceKey；卸载/替换时使旧版本失效。
    private readonly Dictionary<string, DataSourceKey> _sourceKeys = new(StringComparer.Ordinal);
    // 离线来源 SourceId → 关联的资源 id；卸载时按真实 id 清理，不能重新按路径推导。
    private readonly Dictionary<string, string> _sourceResourceIds = new(StringComparer.Ordinal);
    // 加载代数计数器：每次 LoadAsync 递增，写入 TraceSource.LoadVersion。
    private int _loadCounter;

    public TraceSessionRegistry(ITracePalette palette, ILoggerFactory loggerFactory)
        : this(palette, loggerFactory, ReplayOptions.Default)
    {
    }

    public TraceSessionRegistry(ITracePalette palette, ILoggerFactory loggerFactory, ReplayOptions options,
        PeakCan.Host.Infrastructure.Channel.SecOc.SecOcVerdictTable? secOcVerdicts = null,
        IDataSourceRegistry? dataSources = null,
        IProjectResources? resources = null,
        IAscContentHasher? hasher = null)
    {
        _palette = palette ?? throw new ArgumentNullException(nameof(palette));
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _secOcVerdicts = secOcVerdicts;
        _dataSources = dataSources;
        _resources = resources;
        _hasher = hasher;
    }

    public IReadOnlyList<TraceSource> Sources =>
        _sources.Values.Select(e => e.Meta).ToList();

    public event Action? SourcesChanged;

    public Task<TraceSource> LoadAsync(string path, CancellationToken ct = default)
        => LoadPreparedAsync(path, null, ct);

    // 在发布到工作区之前核对帧并恢复独立 DBC，避免短暂套用当前工作区的默认库。
    internal async Task<TraceSource> LoadPreparedAsync(string path,
        Func<TraceSource, IReadOnlyList<ReplayFrame>, Task>? prepare, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(path))
            throw new ArgumentException("path must be non-empty", nameof(path));

        // 1. Allocate a fresh service + GUID FIRST (no palette assignment yet).
        var sourceId = Guid.NewGuid().ToString("N");
        var displayName = System.IO.Path.GetFileNameWithoutExtension(path);

        // 2. Load the ASC into a fresh service instance. If the parse throws,
        //    we propagate without touching the palette (no slot is burned).
        var logger = _loggerFactory.CreateLogger<TraceViewerService>();
        // v3.10.0 MINOR T4 (H5): pass the configured ReplayOptions so the
        // parser-layer cap honors the operator's appsettings.json override.
        var service = new TraceViewerService(logger, _options);
        // v3.13.1 PATCH F4: default ConfigureAwait(true) so the post-await
        // continuation runs on the UI thread. The subsequent SourcesChanged
        // dispatch fires OnRegistrySourcesChanged which mutates WPF-bound
        // ObservableCollections (TraceViewerViewModel.ChartViewModel.Series);
        // those mutations throw NotSupportedException ("CollectionView does
        // not support changes to its SourceCollection from a thread other
        // than the dispatcher thread") when invoked off the UI thread. The
        // inner ConfigureAwait(false) inside TraceViewerService.LoadAsync
        // is safe — its catch-arm translates exceptions to ReplayException
        // and never touches the UI.
        try
        {
            await service.LoadAsync(path, ct).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();
        }
        catch
        {
            service.Dispose();
            throw;
        }

        // 3. Now that the parse succeeded, allocate the palette slot. Past
        //    10 sources, the palette falls back to a hash-based color (v3.3.1
        //    PATCH). No throw is expected; this try/catch is retained for
        //    defensive cleanup of the per-load disposable should any future
        //    palette impl choose to throw (e.g. a custom ITracePalette that
        //    hard-caps).
        Color color;
        try
        {
            color = _palette.PickColorFor(sourceId);
        }
        catch
        {
            service.Dispose();
            throw;
        }

        // v3.4.0 MINOR: assign stroke style from the palette (5-style cycle).
        // Wrap in try/catch (mirror color branch) so a palette failure here
        // disposes the freshly-loaded service without leaking.
        LineStyle stroke;
        try
        {
            stroke = _palette.PickStrokeFor(sourceId);
        }
        catch
        {
            service.Dispose();
            throw;
        }

        // 4. Register + notify.
        // 加载代数（spec §10.1 的 trace 内容版本）：单调递增，进入 NM 报告缓存 key。
        // 用 Interlocked 而非 ++：LoadAsync 可能被多个会话恢复路径并发调用
        // （registry 是单例），重复代数会让两份不同内容的 trace 撞同一个 key。
        var loadVersion = Interlocked.Increment(ref _loadCounter);
        var meta = new TraceSource(sourceId, displayName, path, color, stroke, loadVersion);
        meta.ChannelDbcs.SetChannels(service.LoadedFrames.Select(f => f.Channel));
        PublishedSource? published;
        try
        {
            if (prepare is not null)
                await prepare(meta, service.LoadedFrames).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();
            published = await PublishOfflineSourceAsync(meta, ct).ConfigureAwait(true);
        }
        catch
        {
            // 发布阶段失败（含取消/哈希异常）时不能留下无主来源或泄漏服务。
            service.Dispose();
            throw;
        }

        _sources[sourceId] = new Entry(service, meta);
        if (published is { } p)
        {
            if (p.Key is { } key) _sourceKeys[sourceId] = key;
            _sourceResourceIds[sourceId] = p.ResourceId;
        }

        SourcesChanged?.Invoke();
        return meta;
    }

    public async Task UnloadAsync(string sourceId)
    {
        if (!_sources.TryGetValue(sourceId, out var entry))
            return;

        _sources.Remove(sourceId);
        _sourceKeys.Remove(sourceId, out var sourceKey);
        _sourceResourceIds.Remove(sourceId, out var resourceId);
        if (sourceKey is { } key)
            _dataSources?.Invalidate(key);
        if (_resources is not null && resourceId is not null
            && !_sourceResourceIds.Values.Contains(resourceId, StringComparer.Ordinal)
            && !HasOtherActiveDataSourceForResource(resourceId, sourceId))
        {
            _resources.Unregister(resourceId);
        }

        if (entry.Service is IDisposable disposable)
            disposable.Dispose();
        // M2.4b（spec §5-D6.7）：离线 trace 源本身不产 verdict（离线不验），且
        // registry 不知道源与通道 handle 的映射——此处做全局 Clear 会误清其它
        // 在线源的 verdict（终审 MEDIUM 修复）。旁路表清理的权威钩子在
        // ChannelConnectionCoordinator（断开清全表 + 连接前按 handle 清桶），
        // per-source 清理随 Phase 3 App 侧 SecOC 接线的 handle 映射落地。
        SourcesChanged?.Invoke();
        await Task.CompletedTask;
    }

    public IReadOnlyList<ReplayFrame> GetFrames(string sourceId)
    {
        if (!_sources.TryGetValue(sourceId, out var entry))
            return Array.Empty<ReplayFrame>();

        // v3.2.0 MINOR: defensive deep-copy at the registry boundary. The
        // underlying ITraceViewerService.LoadedFrames returns the internal
        // list (no defensive copy) — copy once here so concurrent
        // consumers cannot observe each other's mutations through the
        // registry's view. Test pins this contract.
        return entry.Service.LoadedFrames.ToArray();
    }

    public ITraceViewerService? GetService(string sourceId)
    {
        return _sources.TryGetValue(sourceId, out var entry) ? entry.Service : null;
    }

    /// <inheritdoc />
    public ITraceSessionRegistry CreateStagingRegistry()
        => new TraceSessionRegistry(_palette, _loggerFactory, _options, _secOcVerdicts);

    /// <inheritdoc />
    public IReadOnlyList<ITraceViewerService> ReplaceAll(
        IReadOnlyList<(ITraceViewerService Service, TraceSource Meta)> entries)
        => ReplaceAll(entries, resourceIdByRuntimeSourceId: null);

    /// <inheritdoc />
    public IReadOnlyList<ITraceViewerService> ReplaceAll(
        IReadOnlyList<(ITraceViewerService Service, TraceSource Meta)> entries,
        IReadOnlyDictionary<string, string>? resourceIdByRuntimeSourceId)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var old = _sources.Values.Select(e => e.Service).ToList();
        var oldKeys = _sourceKeys.ToList();
        var oldResourceIds = _sourceResourceIds.Values.Distinct(StringComparer.Ordinal).ToList();
        _sources.Clear();
        _sourceKeys.Clear();
        _sourceResourceIds.Clear();
        foreach (var (service, meta) in entries)
            _sources[meta.SourceId] = new Entry(service, meta);
        foreach (var (_, key) in oldKeys)
            _dataSources?.Invalidate(key);
        foreach (var (_, meta) in entries)
        {
            string? resourceIdOverride = null;
            if (resourceIdByRuntimeSourceId is not null
                && resourceIdByRuntimeSourceId.TryGetValue(meta.SourceId, out var mapped))
            {
                resourceIdOverride = mapped;
            }

            var published = PublishOfflineSource(
                meta, FileFingerprint(meta.Path), registerResource: false, resourceIdOverride);
            if (published.Key is { } key) _sourceKeys[meta.SourceId] = key;
            _sourceResourceIds[meta.SourceId] = published.ResourceId;
        }

        if (_resources is not null)
        {
            foreach (var oldResourceId in oldResourceIds)
            {
                if (_sourceResourceIds.Values.Contains(oldResourceId, StringComparer.Ordinal)) continue;
                if (HasAnyActiveDataSourceForResource(oldResourceId)) continue;
                _resources.Unregister(oldResourceId);
            }
        }

        SourcesChanged?.Invoke();
        return old;
    }

    /// <inheritdoc />
    public IReadOnlyList<(ITraceViewerService Service, TraceSource Meta)> DetachAll()
    {
        var entries = _sources.Values.Select(e => (e.Service, e.Meta)).ToList();
        _sources.Clear();
        return entries;
    }

    /// <inheritdoc />
    public void DisposeAllSources()
    {
        foreach (var entry in _sources.Values)
            (entry.Service as IDisposable)?.Dispose();
        foreach (var key in _sourceKeys.Values)
            _dataSources?.Invalidate(key);
        _sources.Clear();
        _sourceKeys.Clear();
    }

    private async Task<PublishedSource?> PublishOfflineSourceAsync(
        TraceSource meta, CancellationToken ct)
    {
        if (_resources is null && _dataSources is null) return null;

        string? fingerprint = meta.VerifiedSha256 is { } hashValue ? "sha256:" + hashValue.ToLowerInvariant() : null;
        if (fingerprint is null && _hasher is not null)
        {
            try
            {
                var hashing = _hasher.ComputeAsync(meta.Path, ct);
                var hash = hashing is null ? "" : await hashing.ConfigureAwait(true);
                if (!string.IsNullOrWhiteSpace(hash)) fingerprint = "sha256:" + hash;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 哈希失败不阻断加载；退回文件元数据指纹。
            }
        }

        return PublishOfflineSource(meta, fingerprint ?? FileFingerprint(meta.Path));
    }

    private PublishedSource PublishOfflineSource(
        TraceSource meta, string? fingerprint, bool registerResource = true,
        string? resourceIdOverride = null)
    {
        var resourceId = resourceIdOverride
            ?? FindResourceIdByPath(meta.Path)
            ?? ResourceIdOf(meta.Path);
        if (_resources is not null && registerResource)
        {
            using var transaction = _resources.BeginTransaction();
            transaction.Stage(
                ResourceKind.Log,
                resourceId,
                meta.Path,
                fingerprint ?? FileFingerprint(meta.Path),
                persistedKind: PersistedKindOf(meta.Path));
            transaction.Commit();
        }

        DataSourceKey? key = null;
        if (_dataSources is not null)
        {
            key = _dataSources.Publish(
                meta.SourceId,
                DataSourceKind.OfflineReadOnly,
                resourceId: resourceId,
                channelHandle: null,
                parseConfigFingerprint: null,
                epoch: 0,
                displayLabel: meta.DisplayName).Key;
        }

        return new PublishedSource(key, resourceId);
    }

    private bool HasAnyActiveDataSourceForResource(string resourceId)
    {
        if (_dataSources is null) return false;
        foreach (var reference in _dataSources.Active)
        {
            if (string.Equals(reference.ResourceId, resourceId, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private bool HasOtherActiveDataSourceForResource(string resourceId, string sourceId)
    {
        if (_dataSources is null) return false;
        foreach (var reference in _dataSources.Active)
        {
            if (string.Equals(reference.ResourceId, resourceId, StringComparison.Ordinal)
                && !string.Equals(reference.Key.SourceId, sourceId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private readonly record struct PublishedSource(DataSourceKey? Key, string ResourceId);

    private string? FindResourceIdByPath(string path)
    {
        if (_resources is null) return null;
        var fullPath = SafeFullPath(path);
        foreach (var resource in _resources.All)
        {
            if (resource.Path is { Length: > 0 } existing
                && string.Equals(SafeFullPath(existing), fullPath, StringComparison.OrdinalIgnoreCase))
            {
                return resource.Id;
            }
        }

        return null;
    }

    private static string SafeFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
            or PathTooLongException)
        {
            return path;
        }
    }

    private static string FileFingerprint(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Exists)
                return $"file:{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException)
        {
            // 不可读时返回空指纹，不伪造。
        }

        return "";
    }

    private static string PersistedKindOf(string path)
        => Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".asc" => "asc",
            ".blf" => "blf",
            ".tmtrace" => "tmtrace",
            _ => "unknown",
        };

    private static string ResourceIdOf(string path)
    {
        try
        {
            return "log:" + Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
            or PathTooLongException)
        {
            return "log:" + path;
        }
    }

    private readonly record struct Entry(ITraceViewerService Service, TraceSource Meta);
}
