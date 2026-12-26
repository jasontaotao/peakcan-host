using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Services;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class TraceViewerViewModel
{
    // Source management (registry add/remove + master swap + DBC load).
    // Methods moved verbatim from TraceViewerViewModel.cs.
    //
    // Cross-flow callers (all stay as plain calls because partial-class
    // visibility makes private members visible across files):
    //   - SetMaster (Flow A) → RebuildSignalsAsync (Flow C) + master re-bind
    //   - OnRegistrySourcesChanged (Flow A) → RefreshFrameCounts (Flow C)
    //                            → RemoveOrphanChartSeries (Flow A, intra-flow)
    //                            → RebindMasterFromRegistry (Flow A, intra-flow)
    //   - OnDbcLoaded (Flow A) → RebuildSignalsCore (Flow C)
    //   - AddTraceAsync (Flow A) → _registry.LoadAsync (registry, Flow A own dependency)

    /// <summary>
    /// v3.2.0 MINOR: append a new trace to the session. v3.9.1 PATCH
    /// Bug #2: now absorbs failures into bindable state
    /// (<see cref="ErrorMessage"/> + <see cref="StatusMessage"/>) instead
    /// of rethrowing into the View's <c>async void</c> click handler.
    /// Mirrors <see cref="ReplayViewModel.OpenAsync"/>'s try/catch shape:
    /// <list type="bullet">
    ///   <item><see cref="OperationCanceledException"/> → swallowed,
    ///     <c>StatusMessage = "Load cancelled"</c>, no ErrorMessage.</item>
    ///   <item><see cref="ReplayException"/> → <c>ErrorMessage = ex.Message</c>,
    ///     <c>StatusMessage = "Load failed"</c>.</item>
    /// </list>
    /// <see cref="IsLoading"/> flips true → false in <c>finally</c> so the
    /// toolbar button re-enables regardless of success or failure path.
    /// <para>
    /// v3.9.1 PATCH: <c>CanExecute = nameof(CanAddTrace)</c> so the
    /// generated <c>AddTraceCommand</c> respects <see cref="IsLoading"/> —
    /// the toolbar button greys out during a load.
    /// </para>
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanAddTrace))]
    public async Task AddTraceAsync()
    {
        // v3.11.4 PATCH: the file dialog moved from the View (CommandParameter=""
        // hack) into the VM via the already-injected IFileDialogService. The
        // empty-string path that triggered the "Unexpected error: path must be
        // non-empty" user-facing regression can no longer reach the registry —
        // the dialog either returns a real path or null (cancellation).
        var dialog = _fileDialog;
        if (dialog is null)
        {
            // Defensive fallback when IFileDialogService wasn't injected (e.g.,
            // unit-test fixtures that build the VM without DI). Surface as an
            // error rather than crashing — the user can still type the path
            // manually via the .tmtrace session Save/Open flow.
            ErrorMessage = "File dialog service unavailable. Use File ▸ Open Session... instead.";
            StatusMessage = "Add trace unavailable";
            LogLoadFailed(_logger, new InvalidOperationException("IFileDialogService not injected"), "(no dialog)");
            return;
        }

        string? path;
        try
        {
            // v3.51.0 MINOR T5: Trace Viewer → "Add trace..." 按钮 filter
            // 现在同时列 .asc + .blf (3 段：组合默认 / ASC 单独 / BLF 单独
            // / All files 回退)。Sister pattern of ReplayViewModel.
            // Loader.partial.cs:96 (T4 commit 3de61db).
            path = dialog.ShowOpenDialog(
                "Trace files (*.asc;*.blf)|*.asc;*.blf|ASC files (*.asc)|*.asc|BLF files (*.blf)|*.blf|All files|*.*");
        }
        catch (Exception ex)
        {
            // The WPF OpenFileDialog throws if no Application is running or if
            // the dispatcher is shutting down. Surface as a user-visible error
            // and stay silent otherwise.
            LogLoadFailed(_logger, ex, "(dialog)");
            ErrorMessage = $"File dialog failed: {ex.Message}";
            StatusMessage = "Add trace failed";
            return;
        }

        if (string.IsNullOrEmpty(path))
        {
            // Cancellation (dialog returned null) or pathological empty-string
            // return (impossible from production OpenFileDialog but defended
            // for test fakes). Silent no-op per v3.11.4 PATCH contract.
            return;
        }

        try
        {
            ErrorMessage = null;
            IsLoading = true;
            var name = System.IO.Path.GetFileName(path);
            StatusMessage = $"Loading {name}…";
            await _registry.LoadAsync(path).ConfigureAwait(true);
            StatusMessage = $"Loaded {name}";
            // Task 12 (J1939 L2): trace 加载成功分支（brief：加载成功路径调用重组）——
            // 重组 + 重建 L2/L3 视图。幂等；仍在 UI 线程（ConfigureAwait(true)，
            // 加载流程本身已在 Dispatcher 上，与 brief 的线程注记一致）。
            RebuildJ1939ViewsCommand.Execute(null);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Load cancelled";
        }
        catch (ReplayException ex)
        {
            LogLoadFailed(_logger, ex, path);
            ErrorMessage = ex.Message;
            StatusMessage = "Load failed";
        }
        catch (Exception ex)
        {
            // v3.9.2 PATCH H10: defensive fallback catch. AddTraceAsync is
            // invoked through an async-void command, so any exception that
            // escapes the typed arms above would propagate to WPF
            // DispatcherUnhandledException, where App.xaml.cs:332 deliberately
            // does NOT mark Handled — resulting in process termination.
            // v3.11.4 PATCH: this catch can no longer be reached for the
            // empty-path case (dialog validates before the path is forwarded),
            // but the defensive arm stays for registry hook throws (SourcesChanged
            // listener, ApplyAutoSnapshotAsync, etc.).
            // v3.13.0 PATCH F1: include ex.GetType().Name + first stack
            // frame so the user sees the throw type AND the originating
            // call site inline (e.g. "NullReferenceException: ... |
            // at Foo.Bar() in C:\src\X.cs:line 42") without opening
            // the Serilog file. ex.Message alone is often too generic
            // to diagnose (e.g. NRE's "Object reference not set to an
            // instance of an object." gives no class/method hint).
            // Full stack trace is still captured in the log.
            var firstFrame = ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim() ?? "";
            LogLoadFailed(_logger, ex, path);
            ErrorMessage = $"Unexpected error ({ex.GetType().Name}): {ex.Message} | {firstFrame}";
            StatusMessage = "Load failed";
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>
    /// v3.2.0 MINOR: remove a source from the session. Invoked by the
    /// per-source "✕" button in the legend strip.
    /// </summary>
    [RelayCommand]
    public async Task RemoveTraceAsync(string sourceId)
    {
        await _registry.UnloadAsync(sourceId).ConfigureAwait(true);
    }

    /// <summary>
    /// v3.9.1 PATCH Bug #2: <c>CanExecute</c> predicate for
    /// <see cref="AddTraceCommand"/>. Disables the toolbar button while a
    /// load is in flight.
    /// </summary>
    // v3.11.4 PATCH: AddTraceCommand is parameterless now (the VM owns the
    // file-dialog flow). The CanExecute predicate must NOT take a path arg —
    // any CanExecute(string.Empty) call would silently disable the command,
    // which was the v3.9.1 PATCH B2 root cause.
    private bool CanAddTrace() => !IsLoading;

    /// <summary>
    /// v3.3.0 MINOR: switch the master source mid-session. If the new
    /// sourceId is not in <see cref="_allServices"/> the call is a no-op.
    /// After the swap, TotalDuration + chart duration are re-bound to the
    /// new master so the timeline and anchors follow the active master.
    /// </summary>
    [RelayCommand]
    public void SetMaster(string sourceId)
    {
        if (sourceId == MasterSourceId) return;
        if (!_allServices.TryGetValue(sourceId, out var newMaster)) return;
        MasterSourceId = sourceId;
        _masterService = newMaster;
        TotalDuration = _masterService.TotalDuration;
        ChartViewModel.SetTotalDuration(TotalDuration);
        ScheduleRawFrameRefresh(immediate: true);
        // 时间轴归属变了：旧锚点属于上一个 master 的时长。多源场景下源并没有清空
        // （trace1 650s + trace2 3s，锚点 350s），但新轴只有 0..3s，锚线落在视口外
        // 不可见，而 IsGreenLineAnchorActive 仍为 true 让 View 的「数据区建锚点」
        // 分支被跳过——用户点图也唤不出来，与单源清空是同一个死交互。
        ClearAnchorsForMasterChange();
        // Master swap can change which signal rows have data (different
        // frame set); rebuild off-thread to avoid blocking the UI.
        _ = RebuildSignalsAsync();
        // review F2: master 切换后 J1939 重组视图/虚拟帧缓存必须随新 master 重建，
        // 否则旧 master 的虚拟帧污染新 master 的 watch/锚线取值（同 OnSessionRestored）。
        RebuildJ1939ViewsCommand.Execute(null);
    }

    private void RebindMasterFromRegistry()
    {
        // Master 解析：优先保留当前 MasterSourceId（仍在 Sources 中时），
        // 否则回退 Sources[0]。幂等——OnRegistrySourcesChanged 调用。
        var previousMasterId = MasterSourceId;
        if (_registry.Sources.Count == 0)
        {
            _masterService = null;
            MasterSourceId = "";
            return;
        }
        // Master invariant: prefer current MasterSourceId if still in Sources;
        // else fall back to Sources[0] (deterministic default).
        var newMaster = _registry.Sources.FirstOrDefault(
            s => s.SourceId == MasterSourceId) ?? _registry.Sources[0];
        MasterSourceId = newMaster.SourceId;
        _masterService = _allServices.TryGetValue(newMaster.SourceId, out var svc) ? svc : null;
        // master 换人（旧 master 被删 / 切到别的源）时时间轴归属变了，旧锚点
        // 落到新轴之外。源没清空，所以上面 _masterService is null 的分支接不住。
        if (!string.IsNullOrEmpty(previousMasterId)
            && !string.Equals(previousMasterId, MasterSourceId, StringComparison.Ordinal))
            ClearAnchorsForMasterChange();
    }

    /// <summary>
    /// v3.x (独立 review I-1, Important #1): 会话恢复（<c>SessionRestored</c>）时
    /// 核对 <see cref="MasterSourceId"/> 解析出的 service 与当前 <c>_masterService</c>
    /// 是否一致，不一致则重绑 service 引用 + TotalDuration（与 <see cref="SetMaster"/>
    /// 核心一致）。不重建信号表——恢复会话不改变当前视图。
    /// </summary>
    private void RebindMasterServiceIfChanged()
    {
        if (string.IsNullOrEmpty(MasterSourceId)) return;
        var desired = _allServices.TryGetValue(MasterSourceId, out var svc) ? svc : null;
        if (ReferenceEquals(desired, _masterService)) return;
        _masterService = desired;
        TotalDuration = _masterService?.TotalDuration ?? 0.0;
        ChartViewModel.SetTotalDuration(TotalDuration);
        ScheduleRawFrameRefresh(immediate: true);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to load trace: {Path}")]
    private static partial void LogLoadFailed(ILogger logger, Exception ex, string path);

    // v3.x (会话状态剥离 Task 5 final, Minor #4): LogSourceMissing / LogRelocated /
    // LogBundleDbcLoadFailedInline 已随 ApplySnapshotAsync 迁到 TraceSessionService
    // （service 有自己的副本），VM 再无调用者，此处删除。

    /// <summary>
    /// v3.2.0 MINOR: react to <see cref="ITraceSessionRegistry.SourcesChanged"/>
    /// — re-pin master to first source, update TotalDuration + ChartViewModel
    /// duration, refresh LoadedTracePath (legacy binding). v3.3.0 MINOR:
    /// rebuild the per-source service registry and subscribe per-source INPC
    /// (filter) changes.
    /// <para>
    /// v3.14.1 PATCH: also call <see cref="RebuildSignalsCore"/> at the
    /// end so loading a new .asc via <c>AddTraceAsync</c> re-decodes the
    /// (already-loaded) DBC messages against the new source's frames.
    /// Pre-fix this method updated the service dictionary + master but
    /// never rebuilt signals — the user had to reload the DBC to refresh.
    /// </para>
    /// </summary>
    private void OnRegistrySourcesChanged()
    {
        DetachAllSourcePropertyHandlers();   // v3.4.3 PATCH
        // 快照卸载前的源：下面 Clear 之后就拿不到它们的 id 了，而源卸载时
        // 必须按 id 注销它名下的 Plot（否则 _activePlots 钉住已脱离的 WpfPlot）。
        var previousSourceIds = _allServices.Keys.ToList();
        _allServices.Clear();
        foreach (var src in _registry.Sources)
        {
            var svc = _registry.GetService(src.SourceId);
            if (svc is null) continue;
            _allServices[src.SourceId] = svc;
            // v3.4.3 PATCH: subscribe to per-source filter changes (manual
            // INPC on TraceSource.CanIdFilter). Detach happens first above;
            // re-attaching here is safe even if the registry contains the
            // same instance across consecutive SourcesChanged events.
            src.PropertyChanged += OnAnySourcePropertyChanged;
            // Multi-trace sync mode: ignore per-source playback range
            // (each source's playable range = full [0, TotalDuration]).
            if (_registry.Sources.Count > 1)
            {
                svc.StartTimestamp = null;
                svc.EndTimestamp = null;
            }
        }
        // 先注销已卸载源的 Plot，再清锚点：清锚点会遍历 _activePlots 逐个删线，
        // 反过来的话刚被摸一遍的 Plot 立刻又被注销，纯属白做工。
        RemovePlotsOfUnloadedSources(previousSourceIds);
        RebindMasterFromRegistry();
        // Task 13 路由决策（stale-DecodeFrames）：源清空（最后一个源卸载）→ master null，
        // 此后 RebuildJ1939Views 若无人调用将永远停在陈旧状态。经现有重建路径触发其
        // 清空分支（L2 行 + 虚拟帧输入），使 DecodeFrames 退化为原始帧序列直至下次加载。
        if (_masterService is null)
        {
            RebuildJ1939ViewsCommand.Execute(null);
            // 锚点时间戳属于被卸载 trace 的时间轴，源清空后它指向一段不存在的数据。
            // 不清掉的话 IsGreenLineAnchorActive 仍为 true，View 的「数据区首次建
            // 锚点」分支被跳过——用户换 trace 后怎么点都唤不出锚线。
            // 注意 RebindMasterFromRegistry 里还有一处「master 换人」的同类清理，
            // 覆盖多源场景；这里的重复调用是幂等的（锚点已 NaN 时是 no-op）。
            ClearAnchorsForEmptySession();
        }
        OnPropertyChanged(nameof(Sources));
        OnPropertyChanged(nameof(HasSources));
        LoadedTracePath = Sources.Count > 0 ? Sources[0].Path : "";
        TotalDuration = _masterService?.TotalDuration ?? 0.0;
        ChartViewModel.SetTotalDuration(TotalDuration);
        // v3.14.3 PATCH: do NOT clear ChartViewModel.Series — preserve
        // user opt-ins (rows they previously checked in the signal
        // table). Orphan chart series (sources unloaded) are removed
        // below by RemoveOrphanChartSeries().
        // v3.14.3 PATCH: do NOT call RebuildSignalsCore (which clears
        // Signals). Use RefreshFrameCounts instead — it updates per-row
        // FrameCount + LatestValue in place without rebuilding the row
        // catalog. The DBC has not changed here; only data sources.
        if (_dbcService.Current is not null)
        {
            RefreshFrameCounts();
            // spec §4.6：恢复会话期间不删 orphan；已 Applied 的保存轴也不得被
            // SourcesChanged 重置成默认范围（Deferred 解除抑制，R24b）。
            // SyncYAxes 只改 Y，仍照常执行。
            var suppressAxisSync = IsViewportRestoreSyncSuppressed;
            if (!IsViewportRestoreActive) RemoveOrphanChartSeries();
            ChartViewModel.SyncYAxes();
            if (!suppressAxisSync)
                ChartViewModel.SyncXAxis(0, _masterService?.TotalDuration ?? 0);
        }
        // 多通道 trace 的通道清单随源加载/卸载变化；面板已打开时只刷新选项，
        // 不强行重算（避免每次加载 trace 都多跑一次 NM 分析）。面板下次分析前会再刷新。
        if (_nmPanelContent is not null)
            RefreshNmChannelChoices();
        // 源集合/主时钟变化后原始帧表必须换数据域（面板收起时是 no-op）。
        ScheduleRawFrameRefresh(immediate: true);
    }

    /// <summary>
    /// v3.14.3 PATCH: walk <see cref="ChartViewModel.Series"/> and
    /// remove any chart row whose <see cref="TraceChartSeries.SourceId"/>
    /// is no longer present in the registry. Called from
    /// <see cref="OnRegistrySourcesChanged"/> after an unload.
    /// </summary>
    private void RemoveOrphanChartSeries()
    {
        var liveSources = new HashSet<string>(_registry.Sources.Select(s => s.SourceId));
        var snapshot = ChartViewModel.Series
            .Where(s => !liveSources.Contains(s.SourceId))
            .ToList();
        foreach (var orphan in snapshot)
            ChartViewModel.RemoveSeries(orphan);
    }

    /// <summary>
    /// 注销已卸载源名下的 Plot。_activePlots 的键是
    /// <c>TraceChartSeries.EffectiveKey</c>，形如 <c>{SourceId}.{MessageName}|{SignalKey}</c>；
    /// 源不在 registry 里就整条移除。
    /// <para>
    /// 不注销的话，卸载后的 WpfPlot 会一直被锚线刷新循环触碰（锚点移动 / 显隐切换
    /// 都遍历 _activePlots），并且这张 Plot 会被 VM 强引用钉住，直到 VM 自己 Dispose。
    /// </para>
    /// </summary>
    private void RemovePlotsOfUnloadedSources(IReadOnlyList<string> previousSourceIds)
    {
        if (previousSourceIds.Count == 0) return;
        var liveSources = new HashSet<string>(_registry.Sources.Select(s => s.SourceId), StringComparer.Ordinal);
        foreach (var sourceId in previousSourceIds)
        {
            if (liveSources.Contains(sourceId)) continue;
            var prefix = sourceId + ".";
            foreach (var key in _activePlots.Keys.Where(
                         k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                UnregisterPlot(key);
        }
    }

    /// <summary>
    /// 会话里已没有源时清空两个锚点。锚点时间戳属于被卸载 trace 的时间轴，
    /// 留着会让 <c>IsGreenLineAnchorActive</c> 恒为 true，从而把 View 的
    /// 「数据区首次建锚点」分支整段跳过——用户换 trace 后点图也唤不出锚线。
    /// <para>
    /// 走 <c>RefreshAtAnchor(double.NaN)</c> 而不是直接置字段：它同时清
    /// NmSeekStatus、发 INPC、重算行内锚点值并刷新全部图上的锚线。
    /// </para>
    /// </summary>
    private void ClearAnchorsForEmptySession()
    {
        if (IsGreenLineAnchorActive) RefreshAtAnchor(double.NaN);
        if (IsBlueLineAnchorActive) RefreshAtAnchorBlue(double.NaN);
        // 行里的锚点快照同样属于被卸载的 trace。不清掉的话 Latest 列会继续显示
        // 上一个 trace 在旧锚点时刻的值，而图上已经没有锚线——数值看起来"有据可依"
        // 却无从追溯。RecomputeAllLatestAtAnchor 在锚点未激活时直接返回，所以
        // 上面两次 Refresh 不会替我们清。
        foreach (var row in WatchedSignals)
        {
            if (row.IsPlaceholder) continue;
            row.GreenAnchorValue = double.NaN;
            row.BlueLatestValue = double.NaN;
            row.BlueFrameCount = 0;
        }
    }

    /// <summary>
    /// master 换人（旧 master 卸载、或用户切到别的源）时清空锚点。
    /// <para>
    /// 与 <see cref="ClearAnchorsForEmptySession"/> 的判据不同：源没有清空，但
    /// 时间轴归属变了。旧锚点（如 350s）落在新 master 的时长之外，锚线画在视口外
    /// 不可见；而 <c>IsGreenLineAnchorActive</c> 仍为 true 会把 View 的
    /// 「数据区首次建锚点」分支整段跳过——用户点图只平移、唤不出锚线。
    /// </para>
    /// <para>
    /// 行内锚点快照一并清掉：它由旧 master 的帧算出，换了时间轴后无法追溯。
    /// <c>FrameCount</c> 不在这里清——随后的 <c>RefreshFrameCounts</c> 会按新 master
    /// 重算，提前清零反而会闪一下 0。
    /// </para>
    /// </summary>
    private void ClearAnchorsForMasterChange()
    {
        if (IsGreenLineAnchorActive) RefreshAtAnchor(double.NaN);
        if (IsBlueLineAnchorActive) RefreshAtAnchorBlue(double.NaN);
        foreach (var row in WatchedSignals)
        {
            if (row.IsPlaceholder) continue;
            row.GreenAnchorValue = double.NaN;
            row.BlueLatestValue = double.NaN;
        }
    }

    // v3.13.2 PATCH F5: rebuild Signals + chart subplots when a DBC is
    // loaded via the DbcView tab. v3.15.0 MINOR: also update
    // LoadedDbcPath so the XAML top bar reflects the currently loaded
    // DBC file (DbcDocument.SourcePath was added in v3.15.0).
    //
    // 2026-11-20 PATCH（peak-20261120.log）：DbcLoaded 在线程池线程触发
    // （DbcService.LoadAsync 内部全程 ConfigureAwait(false)，契约见
    // TraceViewModel/DbcBindingFlow.cs 的 xmldoc）。本处理器触碰
    // ObservableCollection（WatchedSignals → 采样表 handler →
    // SamplingRows.Clear）和 INPC（LoadedDbcPath / row.Dbc），必须经
    // RunOnUi 封送回 UI 线程；否则 WPF CollectionView 抛
    // NotSupportedException，且会被 DbcService 兜底 catch 误报成
    // "DBC IO failed" + LoadFailed（解析其实已成功）。与 TraceViewModel /
    // DbcViewModel / MultiFrameSendViewModel 的 OnDbcLoaded 同一封送点。
    private void OnDbcLoaded(DbcDocument doc)
    {
        ((Action)(() =>
        {
            LoadedDbcPath = doc.SourcePath ?? "";
            // 换 DBC 后旧的 Signal 引用全部作废：_signalByKey 的缓存键是
            // 「报文名|信号键」，与 DBC 身份无关。不清空的话，DBC 重载后新
            // Add 的 watch 行会因 ContainsKey 命中而跳过 Signal/Dbc 绑定。
            _signalByKey.Clear();
            // 顺序：先把每行的 Dbc + Signal 换到新 DBC，再 RefreshFrameCounts。
            // 反过来的话，RefreshFrameCounts 的 fallback 解码分支会读到旧
            // row.Signal（旧 factor/位布局），Latest 列按旧定义算出来。
            RefreshRowSignalBindings(doc);
            RebuildSignalsCore();
            // 换 DBC 后曲线必须按新定义重建：
            //   1. 旧 DBC 缺报文/信号 → 行勾着却没曲线（用户报告的症状）；
            //   2. 旧 DBC 有定义但 factor/位布局变了 → 曲线数值与单位仍是旧的。
            // 两种情况都用「series.Signal 是否等于 row.Signal」判定，避免把
            // 定义没变的曲线无谓地拆掉重画（会丢填充进度与用户缩放）。
            ReplotWatchRowsWithChangedDefinitions();

            // spec §10.1：DBC 信号定义参与 NM 报告（signal_change 事件、NMSts 编码
            // 交叉校验、SignalDecode 能力）。换 DBC 后旧 NM 报告不再成立——
            // 清缓存并重算，否则面板会继续显示上一份 DBC 的信号事件与切段结果。
            // 缓存 key 已含 DBC 信号摘要，但不清缓存就不会触发任何一次查询。
            InvalidateNmCache();
            // 分析进行中也要重算：会话恢复时新 trace 先于新 DBC 到位，
            // 在途分析捕获的是旧 DBC；等 DBC 载入后必须以新 DBC 再跑一次，
            // 否则会把「新 trace + 旧 DBC」的报告留在面板上。
            if (ShouldRerunNmOnDbcLoaded) _ = RunNmAnalysisAsync(null);
            // J1939 重组行的报文名/解码同样依赖 DBC，按新定义重建展示行。
            RebuildReassembledRows();
            // 换 DBC 后报文名/解码/DLC/周期列全部失效，原始帧表按新定义重扫。
            ScheduleRawFrameRefresh(immediate: true);
        })).RunOnUi();
    }

    /// <summary>
    /// 解析 watch 行的 CAN ID（SignalKey 前缀 <c>0x{hex}</c>）。解析失败返回 0，
    /// 调用方按「查不到报文」处理——不抛异常，保持 UI 线程不被畸形行打挂。
    /// </summary>
    private static uint? ParseRowCanId(WatchedSignalRow row)
    {
        var dot = row.SignalKey.IndexOf('.');
        if (dot <= 0) return null;
        var idHexStr = row.SignalKey.Substring(0, dot);
        if (!idHexStr.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return null;
        return uint.TryParse(idHexStr.AsSpan(2),
                   System.Globalization.NumberStyles.HexNumber, null, out var id)
            ? id
            : null;
    }

    /// <summary>
    /// 把每行的 <see cref="WatchedSignalRow.Dbc"/> + <see cref="WatchedSignalRow.Signal"/>
    /// 重绑到新 DBC。必须在 <see cref="RebuildSignalsCore"/> 之前调用：那里面的
    /// <c>RefreshFrameCounts</c> 在行没有曲线时用 <c>row.Signal</c> 兜底解码 Latest，
    /// 先刷新才能拿到新定义。
    /// <para>
    /// placeholder 行（SignalKey = "—"）没有可解析的 ID，直接跳过。
    /// </para>
    /// </summary>
    private void RefreshRowSignalBindings(DbcDocument doc)
    {
        foreach (var row in WatchedSignals)
        {
            row.Dbc = doc;
            row.Signal = ResolveRowSignal(row);
        }
    }

    /// <summary>
    /// 按当前 DBC 解析 watch 行的 <see cref="WatchedSignalRow.Signal"/>。
    /// 行里存着报文名：标准/扩展同数值时靠它定位唯一报文。
    /// placeholder 行（SignalKey = "—"）与畸形键返回 null。
    /// </summary>
    private PeakCan.HIL.Core.Dbc.Signal? ResolveRowSignal(WatchedSignalRow row)
    {
        var dbc = _dbcService.Current;
        if (dbc is null || row.IsPlaceholder) return null;
        if (ParseRowCanId(row) is not { } canId) return null;
        var lookupId = canId & 0x7FFFFFFFu;
        var msg = dbc.Messages.FirstOrDefault(m =>
                      string.Equals(m.Name, row.MessageName, StringComparison.Ordinal)
                      && (m.Id & 0x7FFFFFFFu) == lookupId)
                  ?? dbc.Messages.FirstOrDefault(m => (m.Id & 0x7FFFFFFFu) == lookupId);
        return msg?.Signals.FirstOrDefault(s => s.Name == row.SignalName);
    }

    /// <summary>
    /// 换 DBC 后按新定义重建曲线。两种情况都必须处理：
    /// <list type="number">
    ///   <item>旧 DBC 缺报文/信号 → 该行勾着却没有 series（用户报告的症状）；</item>
    ///   <item>旧 DBC 有定义但 factor/位布局/单位变了 → series 里的 Signal 是
    ///   record，值捕获在构建时，不重建就一直是旧定义算出的 Y 值。</item>
    /// </list>
    /// <para>
    /// 判据是「该行适用的每个 source 上，是否已有一条 Signal 定义与 row.Signal
    /// 相等的 series」。按 <see cref="TraceChartSeries.BuildEffectiveKey"/> 逐
    /// source 比对——<see cref="FindChartSeriesForRow"/> 忽略 SourceId，用它当
    /// 判据会让「source-1 已画、source-2 缺失」的行永远补不出第二条曲线。
    /// </para>
    /// <para>
    /// 移除旧 series 用 <c>ChartViewModel.RemoveSeries</c> 而非
    /// <see cref="UnplotSignalFromTableRow"/>：后者会 <c>RecordUserRemoved</c>，
    /// 把这次重建记成「用户主动删除」，污染 viewport 恢复状态。
    /// </para>
    /// </summary>
    private void ReplotWatchRowsWithChangedDefinitions()
    {
        foreach (var row in WatchedSignals)
        {
            if (row.IsPlaceholder || !row.IsPlotted) continue;
            // 报文行不依赖信号定义：补建缺失的接收点序列（已存在的按 EffectiveKey 跳过）。
            if (row.IsMessage)
            {
                PlotSignalFromTableRow(row);
                continue;
            }
            if (row.Signal is null) continue;   // 新 DBC 里也没有定义，画不出来（已由 Plot 路径报错）

            foreach (var source in _registry.Sources)
            {
                if (row.SourceId is not null && source.SourceId != row.SourceId) continue;

                var key = TraceChartSeries.BuildEffectiveKey(
                    source.SourceId, row.MessageName,
                    row.CanIdHex + "." + row.SignalName, row.Channel);
                var existing = ChartViewModel.Series.FirstOrDefault(s => s.EffectiveKey == key);

                if (existing is null)
                {
                    // 该 source 上没有曲线 → 补建（PlotSignalFromTableRow 内部按
                    // EffectiveKey 去重，不会画重复）。
                    PlotSignalFromTableRow(row);
                    continue;
                }

                // 定义变了才重建：没变就保留现有 series，不丢填充进度与用户缩放。
                if (Equals(existing.Signal, row.Signal)) continue;
                ChartViewModel.RemoveSeries(existing);
                PlotSignalFromTableRow(row);
            }
        }
    }
}