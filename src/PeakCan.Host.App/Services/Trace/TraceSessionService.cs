using System.Collections.ObjectModel;
using System.IO;
using System.Security;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.HIL.Core;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Services;
using ScottPlot;

namespace PeakCan.Host.App.Services.Trace;

/// <summary>
/// v3.x (会话状态剥离 Task 1): <see cref="ITraceSessionService"/> 的默认实现。
/// 会话级状态的唯一归属——4 组状态 + OpenSession / BuildSnapshot 从
/// TraceViewerViewModel.SessionFlow 迁移至此。窗口级字段在快照中替换为默认值
/// （CurrentTimestamp=0 / Speed=1 / Loop=false / Viewports=空），窗口状态仍由
/// TraceViewerViewModel 负责。
/// <para>
/// 迁移来源（现状基准）：<c>TraceViewerViewModel/SessionFlow.cs</c> 的
/// <c>BuildSnapshotAsync</c>（91-174）与 <c>ApplySnapshotAsync</c>（188-351）。
/// </para>
/// </summary>
public sealed partial class TraceSessionService : ObservableObject, ITraceSessionService
{
    private readonly ITraceSessionRegistry _registry;
    private readonly TraceSessionLibrary _library;
    private readonly DbcService _dbcService;
    private readonly IAscLocator _locator;
    private readonly IAscContentHasher _hasher;
    private readonly TraceSessionSnapshotBuilder _builder;
    private readonly ILogger<TraceSessionService> _logger;

    /// <summary>watch 列表行（get-only；占位行由 BuildSnapshot 过滤）。</summary>
    public ObservableCollection<WatchedSignalRow> WatchedSignals { get; } = new();

    /// <summary>信号分组（get-only）。</summary>
    public ObservableCollection<WatchedSignalGroup> SignalGroups { get; } = new();
    /// <summary>S3-T1 (D2): XCP 关注集（对象名 + 类别；get-only）。与
    /// watch 列表同一持久化语义——随会话显式保存，不做逐变更自动落盘。</summary>
    public ObservableCollection<XcpWatchRow> XcpWatchedObjects { get; } = new();

    /// <summary>master source 的 SourceId（INPC）。</summary>
    [ObservableProperty]
    private string? _masterSourceId;

    /// <summary>全局 CAN-ID 过滤器文本（INPC；空串 = 不过滤）。</summary>
    [ObservableProperty]
    private string _globalCanIdFilter = "";

    /// <summary>
    /// v3.x (会话状态剥离 Task 5 final, Important #2): OpenSessionAsync
    /// 恢复完 watch 列表 + 分组后触发。在调用方 SynchronizationContext 上
    /// 触发（OpenSessionAsync 全程 ConfigureAwait(true) 保证），供开着的
    /// VM 补刷 FrameCount / 锚点。
    /// </summary>
    public event Action? SessionRestored;

    /// <inheritdoc />
    public bool HasContent => _registry.Sources.Count > 0;

    /// <inheritdoc />
    public IReadOnlyList<TraceSource> Sources => _registry.Sources;

    public List<TraceChannelDbc>? CaptureChannelDbcs(TraceSource source)
        => TraceChannelDbcs.Capture(source, _dbcService);

    /// <summary>
    /// Task 6 (工作区 staged 恢复): 隔离 staging registry 的工厂。null 时回退
    /// 到 live registry 的 <see cref="ITraceSessionRegistry.CreateStagingRegistry"/>。
    /// </summary>
    internal Func<ITraceSessionRegistry>? StagingRegistryFactory { get; set; }

    /// <summary>故障注入点：swap 完成后、会话状态提交前触发（测试专用）。</summary>
    internal Action? AfterCommitSourcesForTest { get; set; }

    /// <summary>
    /// 运行时 source id → bundle 内 source id。只记录 bundle staging 提交/打开的源；
    /// raw ASC/BLF 源不在其中。live 捕获据此回填 <c>bundleSourceId</c>。
    /// </summary>
    private readonly Dictionary<string, string> _runtimeToBundleSourceId = new(StringComparer.Ordinal);

    /// <summary>测试探针：最近一次 commit 是否走了成功回滚分支。</summary>
    internal bool LastCommitRolledBackForTest { get; private set; }

    /// <summary>测试探针：最近一次回滚释放的 new-entry 服务数量（防泄漏/双释放）。</summary>
    internal int LastCommitRollbackDisposedForTest { get; private set; }

    public TraceSessionService(
        ITraceSessionRegistry registry,
        TraceSessionLibrary library,
        DbcService dbcService,
        IAscLocator locator,
        IAscContentHasher hasher,
        TraceSessionSnapshotBuilder builder,
        ILogger<TraceSessionService> logger,
        Func<ITraceSessionRegistry>? stagingRegistryFactory = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _dbcService = dbcService ?? throw new ArgumentNullException(nameof(dbcService));
        _locator = locator ?? throw new ArgumentNullException(nameof(locator));
        _hasher = hasher ?? throw new ArgumentNullException(nameof(hasher));
        _builder = builder ?? throw new ArgumentNullException(nameof(builder));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        StagingRegistryFactory = stagingRegistryFactory;
    }

    /// <inheritdoc />
    public TraceSessionBundleDto BuildSnapshot()
    {
        var scaffold = new TraceSessionSnapshotBuilder.Scaffold(
            LoadedFilePath: null,
            CurrentTimestamp: 0.0,     // 窗口级 → 默认
            Speed: 1.0,                // 窗口级 → 默认
            Loop: false,               // 窗口级 → 默认
            StartTimestamp: 0.0,
            EndTimestamp: 0.0,
            CanIdFilterText: GlobalCanIdFilter,
            DbcPath: _dbcService.Current?.SourcePath ?? "");
        var dto = _builder.BuildAsync(scaffold, CancellationToken.None).GetAwaiter().GetResult();

        dto.Sources = new List<BundleSourceDto>(_registry.Sources.Count);
        foreach (var src in _registry.Sources)
        {
            // v3.6.4 PATCH: 文件仍存在时才填充 contentHash，供 reload 时按 SHA-256 重定位。
            var hash = "";
            if (!string.IsNullOrEmpty(src.Path) && File.Exists(src.Path))
            {
                try { hash = _hasher.ComputeAsync(src.Path, CancellationToken.None).GetAwaiter().GetResult(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
                {
                    // 哈希失败（文件被锁 / ACL）→ 保留 contentHash=""，路径解析仍可兜底。
                    LogHashFailed(_logger, ex, src.Path);
                    hash = "";
                }
            }
            dto.Sources.Add(new BundleSourceDto
            {
                SourceId = src.SourceId,
                DisplayName = src.DisplayName,
                Path = src.Path,
                ColorA = src.Color.A, ColorR = src.Color.R, ColorG = src.Color.G, ColorB = src.Color.B,
                StrokeStyle = src.StrokeStyle.ToString()!,
                CanIdFilter = src.CanIdFilter ?? "",
                ContentHash = hash,
                ChannelDbcs = CaptureChannelDbcs(src),
            });
        }
        dto.Playback = new BundlePlaybackDto
        {
            MasterSourceId = MasterSourceId ?? "",
            Loop = false, Speed = 1.0, ScrubberValue = 0.0,
            StartTimestamp = null, EndTimestamp = null,
        };
        dto.Viewports = new List<BundleViewportDto>();   // 窗口级 → 空列表
        dto.WatchedSignals = WatchedSignals
            .Where(r => !r.IsPlaceholder)
            .Select(r => new BundleWatchedSignalDto
            {
                CanIdHex = r.CanIdHex, MessageName = r.MessageName, SignalName = r.SignalName,
                Unit = r.Unit, SourceId = r.SourceId, Alias = r.Alias,
                Kind = r.IsMessage ? BundleWatchedSignalDto.KindMessage : null,
                Channel = r.Channel?.Handle,
                IsExtended = r.IsExtended,
            }).ToList();
        dto.Groups = SignalGroups
            .Select(g => new BundleGroupDto
            {
                Id = g.Id, Name = g.Name, Notes = g.Notes, SignalKeys = g.SignalKeys.ToList(),
            }).ToList();
        // S3-T1 (D2): XCP 关注集收进 bundle（与 watchedSignals 同口径）。
        dto.XcpWatch = XcpWatchedObjects
            .Select(r => new BundleXcpWatchDto { Name = r.Name, Category = r.Category })
            .ToList();
        return dto;
    }

    /// <summary>bundle 的 kind 字段 → 行类型。null/未知值按信号行处理（旧格式兼容）。</summary>
    private static WatchRowKind ParseWatchRowKind(string? kind)
        => string.Equals(kind, BundleWatchedSignalDto.KindMessage, StringComparison.OrdinalIgnoreCase)
            ? WatchRowKind.Message
            : WatchRowKind.Signal;

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> OpenSessionAsync(string path)
    {
        // v3.x (会话状态剥离 Task 5 final, Critical #1): 全程 ConfigureAwait(true)，
        // 镜像 TraceSessionRegistry.LoadAsync 的内部契约与旧 VM.ApplySnapshotAsync。
        // registry 的 SourcesChanged 在调用者线程同步触发 → VM.OnRegistrySourcesChanged
        // 改 WPF 绑定集合（ChartViewModel.Series），且下方 WatchedSignals / SignalGroups
        // 恢复也改绑定集合——逃出 UI SynchronizationContext 会抛 NotSupportedException。
        var dto = await Task.Run(() => _library.Load(path)).ConfigureAwait(true);
        if (dto is null) return Array.Empty<string>();

        // 先卸载当前所有 source，使会话与 bundle 描述完全一致（保持卸载顺序确定）。
        var missing = new List<string>();
        foreach (var src in _registry.Sources.ToList())
            await _registry.UnloadAsync(src.SourceId).ConfigureAwait(true);
        // 会话整体换源：旧的 bundle 映射不再有效（runtime id 不复用）。
        _runtimeToBundleSourceId.Clear();

        var runtimeByBundleId = new Dictionary<string, string>(StringComparer.Ordinal);
        var loadedSources = new List<(TraceSource Source, BundleSourceDto Saved)>();

        foreach (var bs in dto.Sources)
        {
            // v3.6.4 PATCH: 记录路径缺失且 bundle 携带 contentHash 时，先请 locator 按哈希重定位。
            var loadPath = bs.Path;
            if (!string.IsNullOrEmpty(bs.Path) && !File.Exists(bs.Path) && !string.IsNullOrEmpty(bs.ContentHash))
            {
                var relocated = await _locator.LocateAsync(bs.ContentHash).ConfigureAwait(true);
                if (!string.IsNullOrEmpty(relocated) && File.Exists(relocated))
                {
                    LogRelocated(_logger, bs.Path, relocated);
                    loadPath = relocated;
                }
            }
            try
            {
                var loaded = await _registry.LoadAsync(loadPath).ConfigureAwait(true);
                _runtimeToBundleSourceId[loaded.SourceId] = bs.SourceId;
                runtimeByBundleId[bs.SourceId] = loaded.SourceId;
                loadedSources.Add((loaded, bs));
                // v3.6.0 MINOR T1.B: 从 bundle 恢复 per-source 过滤器 / DisplayName / 颜色。
                loaded.CanIdFilter = bs.CanIdFilter;
                if (!string.IsNullOrEmpty(bs.DisplayName) &&
                    bs.DisplayName != Path.GetFileNameWithoutExtension(bs.Path))
                    loaded.DisplayName = bs.DisplayName;
                // ARGB 全 0 = 未采集颜色 → 保留 registry 的 palette 色（兼容旧 bundle）。
                if (!(bs.ColorA == 0 && bs.ColorR == 0 && bs.ColorG == 0 && bs.ColorB == 0))
                    loaded.Color = new Color(bs.ColorR, bs.ColorG, bs.ColorB, bs.ColorA);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                LogSourceMissing(_logger, bs.Path, ex);
                missing.Add(bs.Path);
            }
            catch (ReplayException ex)
            {
                LogSourceMissing(_logger, bs.Path, ex);
                missing.Add(bs.Path);
            }
        }

        // DBC 路径尽力恢复——缺失可接受（用户可手动重新加载）。
        if (!string.IsNullOrEmpty(dto.DbcPath) && File.Exists(dto.DbcPath))
        {
            try { await _dbcService.LoadAsync(dto.DbcPath).ConfigureAwait(true); }
            catch (FileNotFoundException) { /* bundle 引用已删除的 DBC —— 可接受，不记日志 */ }
            catch (Exception ex)
            {
                // 非"文件缺失"类失败记日志。service 不设 StatusMessage —— 那是 VM 的 UI 状态，不属于 service。
                LogBundleDbcLoadFailedInline(_logger, dto.DbcPath, ex);
            }
        }

        foreach (var (source, saved) in loadedSources)
            await TraceChannelDbcs.RestoreAsync(_registry, source, saved.ChannelDbcs, _dbcService,
                missing, CancellationToken.None).ConfigureAwait(true);

        // 同名日志不能按显示名反查。主时钟、关注行和分组复用工作区的来源迁移规则。
        var migrated = TraceBundleReferenceMigration.Migrate(dto, runtimeByBundleId);
        GlobalCanIdFilter = dto.GlobalCanIdFilter ?? "";
        MasterSourceId = migrated.MasterSourceId ?? (_registry.Sources.Count == 0 ? null : _registry.Sources[0].SourceId);
        WatchedSignals.Clear();
        foreach (var w in migrated.WatchedSignals)
        {
            var row = new WatchedSignalRow(
                w.CanIdHex, w.MessageName, w.SignalName, w.Unit, w.SourceId,
                kind: ParseWatchRowKind(w.Kind),
                channelId: w.Channel is { } h ? new ChannelId((ushort)h) : (ChannelId?)null,
                isExtended: w.IsExtended);
            if (!string.IsNullOrEmpty(w.Alias))
                row.Alias = w.Alias;
            WatchedSignals.Add(row);
        }
        SignalGroups.Clear();
        foreach (var g in migrated.Groups)
        {
            SignalGroups.Add(new WatchedSignalGroup(
                g.Id, g.Name, g.Notes, g.SignalKeys));
        }
        // S3-T1 (D2): 恢复 XCP 关注集。旧 bundle 无 xcpWatch 键 → 反序列化为
        // 空列表 → 集合清空（空集不报错，前向兼容）。
        XcpWatchedObjects.Clear();
        if (dto.XcpWatch is not null)
        {
            foreach (var w in dto.XcpWatch)
            {
                XcpWatchedObjects.Add(new XcpWatchRow(w.Name, w.Category));
            }
        }
        // v3.x (会话状态剥离 Task 5 final, Important #2): watch/groups 恢复完成后
        // 通知开着的窗口——最后一次 SourcesChanged 驱动的 RefreshFrameCounts 发生在
        // 恢复之前，VM 必须补刷 FrameCount 与锚点（原 ApplySnapshotAsync 结尾的
        // RefreshAtAnchor 模式）。UI 线程触发（ConfigureAwait(true) 保证）。
        SessionRestored?.Invoke();
        return missing;
    }

    /// <inheritdoc />
    public async Task<TraceSessionStaging> StageSessionAsync(
        string path, CancellationToken ct = default)
    {
        var dto = await Task.Run(() => _library.Load(path), ct).ConfigureAwait(true);
        if (dto is null)
            throw new InvalidOperationException($"trace bundle 无法读取：{path}");

        // staging 必须写进隔离 registry；回退到 live 会污染当前会话。
        var stagingRegistry = StagingRegistryFactory?.Invoke()
                              ?? _registry.CreateStagingRegistry();
        if (stagingRegistry is null)
            throw new InvalidOperationException(
                "staging registry factory 未配置；禁止把 staging 写进 live registry");

        var staging = new TraceSessionStaging
        {
            Registry = stagingRegistry,
            Dbc = _dbcService.CreateStagingClone(),
            GlobalCanIdFilter = dto.GlobalCanIdFilter ?? "",
        };

        try
        {
            foreach (var bs in dto.Sources)
            {
                ct.ThrowIfCancellationRequested();
                var loadPath = bs.Path;
                if (!string.IsNullOrEmpty(bs.Path) && !File.Exists(bs.Path)
                    && !string.IsNullOrEmpty(bs.ContentHash))
                {
                    var relocated = await _locator.LocateAsync(bs.ContentHash, ct).ConfigureAwait(true);
                    if (!string.IsNullOrEmpty(relocated) && File.Exists(relocated))
                    {
                        LogRelocated(_logger, bs.Path, relocated);
                        loadPath = relocated;
                    }
                }

                try
                {
                    var loaded = await stagingRegistry.LoadAsync(loadPath, ct).ConfigureAwait(true);
                    loaded.CanIdFilter = bs.CanIdFilter;
                    if (!string.IsNullOrEmpty(bs.DisplayName)
                        && bs.DisplayName != Path.GetFileNameWithoutExtension(bs.Path))
                        loaded.DisplayName = bs.DisplayName;
                    // ARGB 全 0 = 未采集颜色 → 保留 staging registry 的 palette 色。
                    if (!(bs.ColorA == 0 && bs.ColorR == 0 && bs.ColorG == 0 && bs.ColorB == 0))
                        loaded.Color = new Color(bs.ColorR, bs.ColorG, bs.ColorB, bs.ColorA);
                    staging.BundleToRuntimeSourceIds[bs.SourceId] = loaded.SourceId;
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException
                    or ReplayException)
                {
                    staging.MissingPaths.Add(bs.Path);
                    staging.Warnings.Add($"BundleSourceMissing:{bs.Path}");
                    LogSourceMissing(_logger, bs.Path, ex);
                }
            }

            // DBC 路径尽力恢复——缺失不阻断 staging（用户可手动重新加载）。
            if (!string.IsNullOrEmpty(dto.DbcPath) && File.Exists(dto.DbcPath))
            {
                try { await staging.Dbc.LoadAsync(dto.DbcPath, ct).ConfigureAwait(true); }
                catch (Exception ex)
                {
                    staging.Warnings.Add($"BundleDbcLoadFailed:{dto.DbcPath}");
                    LogBundleDbcLoadFailedInline(_logger, dto.DbcPath, ex);
                }
            }

            foreach (var saved in dto.Sources)
            {
                if (saved.ChannelDbcs is null ||
                    !staging.BundleToRuntimeSourceIds.TryGetValue(saved.SourceId, out var runtimeId)) continue;
                var source = staging.Registry.Sources.FirstOrDefault(s => s.SourceId == runtimeId);
                if (source is not null)
                    await TraceChannelDbcs.RestoreAsync(staging.Registry, source, saved.ChannelDbcs,
                        staging.Dbc, staging.Warnings, ct).ConfigureAwait(true);
            }

            var migrated = TraceBundleReferenceMigration.Migrate(
                dto, staging.BundleToRuntimeSourceIds);
            staging.Warnings.AddRange(migrated.Warnings);

            foreach (var w in migrated.WatchedSignals)
            {
                var row = new WatchedSignalRow(
                    w.CanIdHex, w.MessageName, w.SignalName, w.Unit, w.SourceId,
                    kind: ParseWatchRowKind(w.Kind),
                    channelId: w.Channel is { } h ? new ChannelId((ushort)h) : (ChannelId?)null,
                    isExtended: w.IsExtended)
                { Alias = w.Alias };
                staging.WatchedSignals.Add(row);
            }
            foreach (var g in migrated.Groups)
                staging.SignalGroups.Add(new WatchedSignalGroup(g.Id, g.Name, g.Notes, g.SignalKeys));
            if (dto.XcpWatch is not null)
            {
                foreach (var w in dto.XcpWatch)
                    staging.XcpWatch.Add(new XcpWatchRow(w.Name, w.Category));
            }

            staging.MigratedMasterSourceId = migrated.MasterSourceId;
            return staging;
        }
        catch
        {
            staging.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<TraceSessionStaging> StageSourcesAsync(
        IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(paths);

        // 与 StageSessionAsync 同口径：staging 必须写进隔离 registry。
        var stagingRegistry = StagingRegistryFactory?.Invoke()
                              ?? _registry.CreateStagingRegistry();
        if (stagingRegistry is null)
            throw new InvalidOperationException(
                "staging registry factory 未配置；禁止把 staging 写进 live registry");

        var staging = new TraceSessionStaging
        {
            Registry = stagingRegistry,
            Dbc = _dbcService.CreateStagingClone(),
            GlobalCanIdFilter = "",
        };

        try
        {
            var firstLoaded = true;
            for (var index = 0; index < paths.Count; index++)
            {
                var path = paths[index];
                ct.ThrowIfCancellationRequested();
                try
                {
                    var loaded = await stagingRegistry.LoadAsync(path, ct).ConfigureAwait(true);
                    // raw 结果必须与输入顺序一一对应：同路径多实例靠 occurrence 区分，
                    // 不能按文件名或首项配对。
                    staging.RawSourceResults.Add(new(index, path, loaded.SourceId, null));
                    // 首个成功加载的源成为 master；raw 源没有 bundle 内的 master 声明。
                    if (firstLoaded)
                    {
                        staging.MigratedMasterSourceId = loaded.SourceId;
                        firstLoaded = false;
                    }
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException
                    or ReplayException)
                {
                    staging.MissingPaths.Add(path);
                    staging.RawSourceResults.Add(new(index, path, null, ex.Message));
                    staging.Warnings.Add($"RawSourceMissing:{path}");
                    LogSourceMissing(_logger, path, ex);
                }
            }

            return staging;
        }
        catch
        {
            staging.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public string? GetBundleSourceId(string runtimeSourceId)
        => runtimeSourceId is not null
           && _runtimeToBundleSourceId.TryGetValue(runtimeSourceId, out var bundleSourceId)
            ? bundleSourceId
            : null;

    /// <inheritdoc />
    public void CommitStaged(TraceSessionStaging staging)
    {
        ArgumentNullException.ThrowIfNull(staging);
        if (staging.Committed)
            throw new InvalidOperationException("staging 已提交；禁止重复提交");

        // 先保存旧条目与旧会话状态：swap 后任一状态赋值失败都必须能原样回滚。
        // 旧条目用 GetService 取回实例，回滚时连同 metadata 一起换回 live registry。
        var oldEntries = _registry.Sources
            .Select(meta => (Service: _registry.GetService(meta.SourceId), Meta: meta))
            .Where(e => e.Service is not null)
            .Select(e => (e.Service!, e.Meta))
            .ToList();
        var oldMaster = MasterSourceId;
        var oldFilter = GlobalCanIdFilter;
        var oldWatched = WatchedSignals.ToList();
        var oldGroups = SignalGroups.ToList();
        var oldXcp = XcpWatchedObjects.ToList();
        var oldDbc = _dbcService.Loaded;
        var oldBundleMap = new Dictionary<string, string>(
            _runtimeToBundleSourceId, StringComparer.Ordinal);

        // 纯集合 swap：DetachAll 只移除引用，ReplaceAll 只替换引用——零 load/unload。
        var entries = staging.Registry.DetachAll();
        staging.MarkDetached();
        IReadOnlyList<ITraceViewerService> old = Array.Empty<ITraceViewerService>();
        var committed = false;
        LastCommitRolledBackForTest = false;
        LastCommitRollbackDisposedForTest = 0;
        try
        {
            old = _registry.ReplaceAll(entries, staging.ResourceIdByRuntimeSourceId);
            _dbcService.AdoptForWorkspace(staging.Dbc.Current, staging.Dbc.ContentHash);
            AfterCommitSourcesForTest?.Invoke();   // 故障注入点：swap 后、状态提交前

            MasterSourceId = staging.MigratedMasterSourceId;
            GlobalCanIdFilter = staging.GlobalCanIdFilter;
            ResetCollection(WatchedSignals, staging.WatchedSignals);
            ResetCollection(SignalGroups, staging.SignalGroups);
            ResetCollection(XcpWatchedObjects, staging.XcpWatch);
            // bundle 映射必须与新源集合同步：raw staging 为空映射，不能残留旧 bundle 身份。
            _runtimeToBundleSourceId.Clear();
            foreach (var (bundleId, runtimeId) in staging.BundleToRuntimeSourceIds)
                _runtimeToBundleSourceId[runtimeId] = bundleId;
            staging.MarkCommitted();
            SessionRestored?.Invoke();
            committed = true;
        }
        catch (Exception commitError)
        {
            try
            {
                // 回滚：把 live registry 换回旧条目并恢复旧会话状态；本次换入的
                // 新条目从 live 摘除后立即释放，绝不与旧集合混用。
                var newEntries = _registry.ReplaceAll(oldEntries);
                _dbcService.AdoptForWorkspace(oldDbc?.Document, oldDbc?.Hash);
                MasterSourceId = oldMaster;
                GlobalCanIdFilter = oldFilter;
                ResetCollection(WatchedSignals, oldWatched);
                ResetCollection(SignalGroups, oldGroups);
                ResetCollection(XcpWatchedObjects, oldXcp);
                _runtimeToBundleSourceId.Clear();
                foreach (var (runtimeId, bundleId) in oldBundleMap)
                    _runtimeToBundleSourceId[runtimeId] = bundleId;
                var disposed = 0;
                foreach (var service in newEntries)
                {
                    if (service is IDisposable disposable)
                    {
                        disposable.Dispose();
                        disposed++;
                    }
                }

                LastCommitRollbackDisposedForTest = disposed;
                LastCommitRolledBackForTest = true;
                _logger.LogWarning(
                    commitError, "trace session commit failed; rolled back to previous session");
            }
            catch (Exception rollbackError)
            {
                // 回滚失败：保持部分恢复状态并同时上报两个异常；不得吞掉原 commit 异常。
                _logger.LogError(
                    rollbackError,
                    "trace session commit rollback failed; partial state remains");
            }

            throw;
        }
        finally
        {
            // 旧服务只能在成功提交或成功回滚之后释放；失败回滚时保持原样。
            if (committed)
            {
                foreach (var service in old) (service as IDisposable)?.Dispose();
            }
        }
    }

    /// <summary>原地替换集合内容（staging 状态提交/回滚共用）。</summary>
    private static void ResetCollection<T>(
        ObservableCollection<T> target, IReadOnlyList<T> items)
    {
        target.Clear();
        foreach (var item in items) target.Add(item);
    }

    /// <inheritdoc />
    public void DiscardStaged(TraceSessionStaging staging) => staging?.Dispose();

    [LoggerMessage(Level = LogLevel.Warning, Message = "BuildSnapshot: hashing failed for {Path}; bundle saved without contentHash")]
    private static partial void LogHashFailed(ILogger logger, Exception ex, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bundle source missing or unreadable: {Path}")]
    private static partial void LogSourceMissing(ILogger logger, string path, Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "Bundle source relocated via content hash: {OldPath} -> {NewPath}")]
    private static partial void LogRelocated(ILogger logger, string oldPath, string newPath);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bundle DBC load failed for {Path}")]
    private static partial void LogBundleDbcLoadFailedInline(ILogger logger, string path, Exception ex);
}

/// <summary>
/// 单个 raw 源 staging 结果。<see cref="Index"/> 是 <c>StageSourcesAsync</c> 输入
/// 列表中的下标；同路径多实例只能按它（occurrence）与输入配对。
/// </summary>
public sealed record TraceSourceStagingResult(
    int Index, string Path, string? RuntimeSourceId, string? Error);

/// <summary>
/// 一次 staged Trace 会话。持有独立 registry/DBC 与迁移后的会话集合；
/// Commit 前不得触碰 live 会话。Dispose 只释放尚未 detach 的源。
/// </summary>
public sealed class TraceSessionStaging : IDisposable
{
    internal ITraceSessionRegistry Registry { get; init; } = null!;
    internal DbcService Dbc { get; init; } = null!;
    internal List<string> MissingPaths { get; } = [];
    internal List<string> Warnings { get; } = [];
    internal Dictionary<string, string> BundleToRuntimeSourceIds { get; } = new(StringComparer.Ordinal);
    /// <summary>raw 源的逐输入结果，顺序与 <c>StageSourcesAsync</c> 输入一一对应。</summary>
    internal List<TraceSourceStagingResult> RawSourceResults { get; } = [];
    internal string? MigratedMasterSourceId { get; set; }
    /// <summary>工作区恢复来源：运行时 source id → 原工作区资源 id。</summary>
    internal IReadOnlyDictionary<string, string>? ResourceIdByRuntimeSourceId { get; set; }
    internal List<WatchedSignalRow> WatchedSignals { get; init; } = [];
    internal List<WatchedSignalGroup> SignalGroups { get; init; } = [];
    internal List<XcpWatchRow> XcpWatch { get; init; } = [];
    internal string GlobalCanIdFilter { get; init; } = "";
    internal bool Committed { get; private set; }
    internal bool Detached { get; private set; }

    internal void MarkCommitted() => Committed = true;
    internal void MarkDetached() => Detached = true;

    public void Dispose()
    {
        if (!Committed && !Detached) Registry.DisposeAllSources();
        GC.SuppressFinalize(this);
    }
}
