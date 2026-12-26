using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.HIL.Core;
using PeakCan.Host.Core.DataSources;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Resources;
using PeakCan.Host.Core.Services;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// v1.4.0 MINOR Replay: binds <see cref="IReplayService"/> playback state
/// to the Replay tab UserControl. Source-generated properties and
/// commands (<c>[ObservableProperty]</c> + <c>[RelayCommand]</c> from
/// CommunityToolkit.Mvvm) keep the VM testable without WPF.
/// <para>
/// <b>Thread model:</b> <see cref="IReplayService.FrameEmitted"/> fires
/// on the timeline's timer thread (per the IReplayService XML doc). WPF
/// bindings throw when written from a non-UI thread, so the constructor
/// captures the <see cref="SynchronizationContext"/> at construction
/// time. <see cref="OnFrameEmitted"/> marshals the timestamp update back
/// onto the captured context (Post). When the VM is constructed outside
/// a WPF Application (test fixtures without STA), the captured context
/// is <c>null</c> and we fall back to a direct setter — this preserves
/// the unit-test loop where the test thread is the only one involved.
/// </para>
/// <para>
/// <b>State ownership:</b> <see cref="IsPlaying"/>, <see cref="IsPaused"/>,
/// <see cref="CurrentTimestamp"/> and <see cref="TotalDuration"/> mirror
/// the service after each command; the service stays the source of truth.
/// <see cref="IsLoaded"/> is purely UI state (drives button enable) — the
/// service does not track "has a file been loaded this session" the same
/// way.
/// </para>
/// </summary>
public sealed partial class ReplayViewModel : ObservableObject, IDisposable
{
    // Task 6 (工作区 staged 恢复): 可替换——CommitStaged 会把 live 服务换成
    // staging 服务并重绑事件；Dispose 始终退订当前服务。
    private IReplayService _service;
    private readonly IFileDialogService _fileDialog;
    // v3.7.0 MINOR Chunk 1 T1: SHA-256 hasher used by BuildSnapshot to
    // stamp the .asc's contentHash into the bundle. Mirrors
    // TraceViewerViewModel._hasher (v3.6.4 PATCH). Optional at ctor
    // time? No — required: production wires Sha256AscContentHasher, tests
    // inject a NSubstitute that returns canned hex.
    private readonly IAscContentHasher _hasher;
    // v3.7.0 MINOR Chunk 1 T1: locator consulted during OpenSessionAsync
    // when the recorded .asc path is missing. Empty contentHash skips
    // the locator (path-only resolution path, matching v3.6.4 PATCH).
    private readonly IAscLocator _ascLocator;
    // v3.7.0 MINOR Chunk 1 T1+T2: bundle persistence. Save uses
    // .Save(snapshot, path); Open uses .Load(path) which returns null
    // for missing/corrupt bundles. Same library as the Trace Viewer
    // uses (the .tmtrace schema is shared).
    private readonly TraceSessionLibrary _library;
    // v3.7.0 MINOR Chunk 1 T2: MRU list. SaveCommand adds the saved
    // path; the Recent submenu binding (chunk 2) reads it. The
    // viewType="replay" overload is added in chunk 2 — for now we use
    // the default ("trace") which the chunk-2 implementer will swap.
    private readonly RecentSessionsService _recentSessions;
    private readonly ILogger<ReplayViewModel> _logger;
    // v3.11.0 MINOR T2 (H7): shared BuildSnapshot logic. Replay +
    // Trace VMs delegate the scalar envelope + content-hash computation
    // to this helper; VM-specific Sources / Playback / Viewports stay on
    // the caller. Sync shim BuildSnapshot() preserves back-compat with
    // the existing SessionAutoSaver.BuildSnapshot(vm) override (T3
    // refactors the auto-saver to await BuildSnapshotAsync directly).
    private readonly TraceSessionSnapshotBuilder _builder;
    // v1.4.0 MINOR Task 4 (memory I-5 follow-up): FrameEmitted fires on
    // the timeline's timer thread. We must Post the binding update back
    // to the captured UI context or WPF will throw. Null is a valid
    // captured value when the VM is constructed outside a SynchronizationContext
    // (e.g. test fixtures); in that path we fall back to direct set.
    private readonly SynchronizationContext? _syncContext;
    private readonly ReplayOutputSession? _outputSession;
    private readonly IDataSourceRegistry? _dataSources;
    private readonly IProjectResources? _resources;

    // v3.18.1 PATCH (BLF playback UI freeze fix): throttle the per-frame
    // UI marshal. High-frame-rate BLF (742 frames/s) made OnFrameEmitted
    // Post once per frame → 742 CurrentTimestamp rewrites/s → 742 slider
    // redraws/s → the UI dispatcher drowned and the app froze ~0.26s in.
    // _latestFrameTimestamp always tracks the newest frame (no INPC) so a
    // flush can land the cursor at the true position; the Post to the UI
    // is coalesced to ~30fps via _lastUiPostTicks. Stopwatch.GetTimestamp
    // is monotonic and allocation-free (no DateTime.UtcNow timezone cost).
    private double _latestFrameTimestamp;
    private long _lastUiPostTicks;
    private const double UiUpdateFps = 30.0;

    [ObservableProperty]
    private double _currentTimestamp;

    [ObservableProperty]
    private double _totalDuration;

    [ObservableProperty]
    private double _scrubberMaxValue;

    // v3.18.0 PATCH (BLF playback fix follow-up): Speed is now a manual
    // property (sister of StartTimestamp/EndTimestamp in RangeFilter.partial).
    // The ReplayView ComboBox binds `SelectedItem="{Binding Speed}"` — it
    // writes the PROPERTY directly, so the setter must forward to
    // IReplayService.SetSpeed. The [ObservableProperty] source-gen setter
    // only raised INPC without forwarding, so the combobox changed the VM
    // field but the timeline stayed at 1.0x (the "倍速选择无效" symptom).
    // Manual setter = validate (reject non-positive) + forward + INPC.
    private double _speed = 1.0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotLoaded))]
    // v3.8.1 PATCH: frame-step commands gate CanExecute on !IsPlaying;
    // without this attribute, the buttons wouldn't re-evaluate their
    // IsEnabled bindings when playback starts/stops.
    [NotifyCanExecuteChangedFor(nameof(NextFrameCommand), nameof(PrevFrameCommand))]
    private bool _isPlaying;

    [ObservableProperty]
    private bool _isPaused;

    [ObservableProperty]
    private string? _loadedFilePath;

    [ObservableProperty]
    private string? _errorMessage;

    /// <summary>
    /// v3.9.2 PATCH H1: bindable transient status string for non-error
    /// UI feedback. Currently driven by <see cref="IReplayService.LoopRewound"/>
    /// to surface "Rewind: loop region (start → end)" during A/B loop
    /// playback (the v3.9.0 MINOR P1 event contract promised this but
    /// the UI subscriber was never wired up).
    /// </summary>
    [ObservableProperty]
    private string _statusMessage = "Ready";

    [ObservableProperty]
    // v3.8.1 PATCH: 5 v3.8.0 commands gate CanExecute on IsLoaded (or on
    // LoopRegions.Count which expands only after IsLoaded=true). This
    // attribute forces the source-gen partial setter to call
    // NotifyCanExecuteChanged on each listed command when IsLoaded
    // flips. Pairs with the IsEnabled bindings on the toolbar buttons
    // (ReplayView.xaml) to make the buttons visually enable/disable
    // at the right moments.
    [NotifyCanExecuteChangedFor(nameof(NextFrameCommand), nameof(PrevFrameCommand),
        nameof(AddBookmarkCommand), nameof(AddLoopRegionCommand),
        nameof(ClearLoopRegionsCommand))]
    private bool _isLoaded;

    // v1.5.0 MINOR Task 5: Loop is a proxy to the service. The CheckBox
    // binding sets Loop=true/false on the VM; the setter writes through to
    // _service.Loop and raises PropertyChanged so the binding re-reads the
    // canonical value. Source-gen generates the public Loop from this
    // backing field; we cannot replace the auto-property with a manual one
    // without breaking the generated setter, so we hook the source-gen
    // partial callback OnLoopChanged instead of using a custom setter.
    [ObservableProperty]
    private bool _loop;

    // v1.5.0 MINOR Task 5: free-form text the user types into the
    // CAN-ID filter TextBox. The OnCanIdFilterTextChanged partial
    // callback parses this string into the HashSet<uint> assigned to
    // _service.CanIdFilter.
    [ObservableProperty]
    private string _canIdFilterText = string.Empty;

    // v1.5.0 MINOR Task 5: inline error shown next to the TextBox when
    // the parser hits invalid tokens. Null when the input is valid (or
    // cleared).
    [ObservableProperty]
    private string? _canIdFilterError;

    // v1.6.1 PATCH Item 2: manual properties replace the v1.5.1
    // [ObservableProperty] source-gen pattern. SetProperty(ref, value,
    // validator) from CommunityToolkit.Mvvm 8.4+ does NOT write the
    // backing field when the validator returns false, which closes the
    // UX gap where a rejected Start > End update left the VM property
    // holding the new (invalid) value while the service retained the
    // old value. Now both stay in sync: rejected update = no field
    // change = UI TextBox reads old value via binding.

    public bool IsNotLoaded => !IsLoaded;

    /// <summary>
    /// Construct the VM. Capture <see cref="SynchronizationContext.Current"/>
    /// so the <see cref="IReplayService.FrameEmitted"/> callback can
    /// marshal binding updates to the UI thread.
    /// <para>
    /// v3.7.0 MINOR Chunk 1: the ctor grew from 2 to 7 args as the
    /// Replay tab gained bundle save/load parity with the Trace
    /// Viewer. The four new deps (hasher / locator / library /
    /// recentSessions) match the Trace Viewer's DI surface; production
    /// DI wires them in <c>AppHostBuilder</c> (chunk 2 territory), tests
    /// pass either real instances (TraceSessionLibrary +
    /// RecentSessionsService to a temp path) or NSubstitute doubles.
    /// </para>
    /// </summary>
    public ReplayViewModel(
        IReplayService service,
        IFileDialogService fileDialog,
        IAscContentHasher hasher,
        IAscLocator ascLocator,
        TraceSessionLibrary library,
        RecentSessionsService recentSessions,
        ILogger<ReplayViewModel>? logger = null,
        TraceSessionSnapshotBuilder? builder = null,
        ReplayOutputSession? outputSession = null,
        IDataSourceRegistry? dataSources = null,
        IProjectResources? resources = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _fileDialog = fileDialog ?? throw new ArgumentNullException(nameof(fileDialog));
        _hasher = hasher ?? throw new ArgumentNullException(nameof(hasher));
        _ascLocator = ascLocator ?? throw new ArgumentNullException(nameof(ascLocator));
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _recentSessions = recentSessions ?? throw new ArgumentNullException(nameof(recentSessions));
        _logger = logger ?? NullLogger<ReplayViewModel>.Instance;
        _outputSession = outputSession;
        _dataSources = dataSources;
        _resources = resources;
        // v3.11.0 MINOR T2 (H7): default to a builder wrapping the same
        // hasher so existing test ctor calls (no builder arg) keep
        // compiling. Production DI wires a singleton builder; the
        // default keeps unit-test hermeticity — no DI container required.
        _builder = builder ?? new TraceSessionSnapshotBuilder(_hasher);
        _syncContext = SynchronizationContext.Current;
        // v1.4.2 PATCH Item 3: subscribe to PlaybackEnded so sink failures
        // (e.g. ReplaySendException) surface as ErrorMessage in the UI.
        // v3.9.2 PATCH H1: subscribe to LoopRewound so loop-region rewinds
        // surface via StatusMessage. 三个事件统一由 AttachServiceEvents
        // 订阅——Task 6 staging swap 用同一个方法保证只订阅一次。
        AttachServiceEvents(_service);
        AttachOutputSession();
        // v1.5.0 MINOR Task 5: seed Loop from the service so the CheckBox
        // reflects the current state at startup (and after a future
        // LoadAsync that may reset it).
        _loop = _service.Loop;
        // v3.7.0 MINOR Chunk 2: subscribe to the MRU service so the
        // Replay tab's Open Recent submenu reflects Add / Remove / Clear
        // / LoadAsync. Initial RefreshRecentEntries runs synchronously
        // — the service leaves the list empty until LoadAsync returns,
        // so an empty refresh is the correct first state.
        // v3.14.0 MINOR A3: promoted from a lambda to
        // OnRecentSessionsPropertyChanged so Dispose can -= it.
        // RecentSessionsService is a DI singleton; without -= the
        // closure chain singleton → old-VM → old-entries prevents
        // old-VM GC. Lambdas can't be -=ed by reference.
        _recentSessions.PropertyChanged += OnRecentSessionsPropertyChanged;
        RefreshRecentEntries();
    }

    /// <summary>
    /// Task 6 (工作区 staged 恢复): 隔离 IReplayService 的工厂。生产 DI 注入
    /// <c>Func&lt;IReplayService&gt;</c>；未配置时 staging 必须失败——严禁复用
    /// live 服务加载（会把正在播放/已加载的 live 状态覆盖掉）。
    /// </summary>
    internal Func<IReplayService>? StagingServiceFactory { get; set; }

    /// <summary>
    /// 把 <paramref name="bundlePath"/> 的 bundle 加载进一个全新的
    /// <see cref="IReplayService"/> 实例；live 服务在 Commit 前不受影响。
    /// 调用方必须先 <see cref="CommitStaged"/> 或 <see cref="DiscardStaged"/>。
    /// </summary>
    internal async Task<ReplayStaging> StageReplayAsync(
        string bundlePath, CancellationToken ct = default)
    {
        var dto = await Task.Run(() => _library.Load(bundlePath), ct).ConfigureAwait(true)
                  ?? throw new InvalidOperationException($"trace bundle 无法读取：{bundlePath}");
        // 先校验源再创建服务：空源 bundle 不能留下一个未释放的 live 替身。
        var source = dto.Sources.Count > 0
            ? dto.Sources[0]
            : throw new InvalidOperationException("bundle 没有可恢复的源");
        var factory = StagingServiceFactory
                      ?? throw new InvalidOperationException(
                          "Replay staging factory 未配置；禁止复用 live IReplayService 加载");
        var service = factory();

        try
        {
            var loadPath = source.Path;
            if (!string.IsNullOrEmpty(source.Path) && !File.Exists(source.Path)
                && !string.IsNullOrEmpty(source.ContentHash))
            {
                var relocated = await _ascLocator.LocateAsync(source.ContentHash, ct).ConfigureAwait(true);
                if (!string.IsNullOrEmpty(relocated) && File.Exists(relocated))
                {
                    LogRelocated(_logger, source.Path, relocated);
                    loadPath = relocated;
                }
            }
            await service.LoadAsync(loadPath, ct).ConfigureAwait(true);
            return new ReplayStaging(service, dto, loadPath);
        }
        catch
        {
            // 失败路径不得把新建的隔离服务留给 GC（它可能持有解析出的帧缓冲）。
            (service as IDisposable)?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Task 9b 最终修复：把原始 ASC/BLF 文件加载进一个全新的
    /// <see cref="IReplayService"/> 实例（工作区 raw 源恢复）。staging 期间
    /// live 服务不受影响；调用方必须先 <see cref="CommitStaged"/> 或
    /// <see cref="DiscardStaged"/>。合成 DTO 只用于携带源路径，
    /// <see cref="CommitStaged"/> 不消费 DTO 的播放状态。
    /// </summary>
    internal async Task<ReplayStaging> StageFileAsync(
        string path, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var factory = StagingServiceFactory
                      ?? throw new InvalidOperationException(
                          "Replay staging factory 未配置；禁止复用 live IReplayService 加载");
        var service = factory();

        try
        {
            await service.LoadAsync(path, ct).ConfigureAwait(true);
            // 合成 DTO：源路径是唯一有意义的字段；播放状态由 live 服务默认值重置。
            var dto = new TraceSessionBundleDto
            {
                Sources =
                [
                    new BundleSourceDto
                    {
                        SourceId = "replay",
                        DisplayName = Path.GetFileNameWithoutExtension(path),
                        Path = path,
                    },
                ],
            };
            return new ReplayStaging(service, dto, path);
        }
        catch
        {
            // 失败路径不得把新建的隔离服务留给 GC（它可能持有解析出的帧缓冲）。
            (service as IDisposable)?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 零加载提交：停掉旧服务、退订旧事件、换入 staging 服务并只订阅一次。
    /// staging 服务已由 <see cref="StageReplayAsync"/> 加载完成。
    /// </summary>
    internal void CommitStaged(ReplayStaging staging, string? resourceId = null)
    {
        ArgumentNullException.ThrowIfNull(staging);
        RevokeOutputForPlanChange("工作区恢复，输出授权已解除");
        _service.Stop();
        DetachServiceEvents(_service);
        _service = staging.Service;
        AttachServiceEvents(_service);
        LoadedFilePath = staging.LoadPath;
        // 工作区恢复路径的资源由恢复宿主事务统一登记，这里只发布来源版本。
        PublishReplaySource(
            staging.LoadPath, registerResource: false, resourceIdOverride: resourceId);
        TotalDuration = _service.TotalDuration;
        ScrubberMaxValue = TotalDuration;
        CurrentTimestamp = 0.0;
        IsLoaded = true;
        // 窗口级镜像状态必须按新服务重置，否则旧会话的播放/过滤/错误会挂在
        // 新服务上：IsPlaying 会让协调器停一个不存在的播放；Speed/范围/过滤会
        // 在 UI 上显示旧值而新服务毫不知情。
        IsPlaying = false;
        IsPaused = false;
        Speed = _service.Speed;
        StartTimestamp = null;
        EndTimestamp = null;
        // 通过生成属性的现有 setter 清过滤：回调会把 null 推给新服务。
        CanIdFilterText = "";
        CanIdFilterError = null;
        ErrorMessage = null;
        StatusMessage = "Ready";
        // Loop 是 live 服务上的代理状态；swap 后必须重新按新服务同步并通知绑定。
        // 用生成属性（MVVMTK0034 禁止直接引用 backing field）；值相同也强制通知。
        var loop = _service.Loop;
        if (Loop != loop) Loop = loop;
        else OnPropertyChanged(nameof(Loop));
        staging.Committed = true;
    }

    /// <summary>
    /// 工作区切换停止入口：协调器的 replay 参与者只拿到 VM，必须经 VM 才能
    /// 操作当前（可能是 swap 后的新）服务。保留游标，不归零（§6.3）。
    /// </summary>
    internal void PauseForWorkspaceStop() => Pause();

    /// <summary>丢弃一次 Replay staging；未提交的隔离服务在此释放。</summary>
    internal void DiscardStaged(ReplayStaging staging)
    {
        staging?.Dispose();
    }

}

/// <summary>
/// v3.8.0 MINOR chunk 4: VM-side projection of <see cref="BookmarkDto"/>
/// for the Replay tab's bookmark panel. Lives nested outside
/// <see cref="ReplayViewModel"/> because <see cref="ReplayViewModel.Bookmarks"/>
/// exposes <c>ObservableCollection&lt;BookmarkVm&gt;</c> as a public type
/// and a less-accessible element on a public collection trips CS0053
/// (same pattern as <see cref="ReplayViewModel.RecentSessionVm"/>).
/// </summary>
public sealed record BookmarkVm(BookmarkDto Dto)
{
    public string Id => Dto.Id;
    public double Timestamp => Dto.Timestamp;
    // v3.9.0 MINOR P4: make Label a get/set property (was get-only
    // before P4) so a WPF DataGrid's CellEditingTemplate TextBox can
    // TwoWay-bind to it. The setter forwards to Dto.Label so the
    // underlying DTO is updated in-place; the bundle serializer then
    // persists the new label on next Save. The get path still reads
    // through Dto.Label so a one-shot Dto edit (e.g. via direct
    // record-with mutation) is reflected immediately.
    public string? Label
    {
        get => Dto.Label;
        set => Dto.Label = value;
    }
    public string Display => Label is { Length: > 0 }
        ? $"{Dto.Timestamp:F3}s — {Label}"
        : $"{Dto.Timestamp:F3}s";
}

/// <summary>
/// v3.8.0 MINOR chunk 6: VM-side projection of <see cref="LoopRegionDto"/>
/// for the Replay tab's loop-regions panel. Same nested-public-record
/// pattern as <see cref="BookmarkVm"/> (CS0053 fix).
/// </summary>
public sealed record LoopRegionVm(LoopRegionDto Dto)
{
    public string Id => Dto.Id;
    public double Start => Dto.Start;
    public double End => Dto.End;
    public string? Label => Dto.Label;
    public string Display => Label is { Length: > 0 }
        ? $"[{Dto.Start:F3} – {Dto.End:F3}] {Label}"
        : $"[{Dto.Start:F3} – {Dto.End:F3}]";
    // === Flow A members moved to ReplayViewModel.RangeFilter.partial.cs (W16 Task 1) ===
    // === Flow B members moved to ReplayViewModel.PlaybackEvents.partial.cs (W16 Task 2) ===
}

/// <summary>
/// 一次 staged Replay 加载。持有尚未接入 live 的 <see cref="IReplayService"/>
/// 实例、bundle DTO 与实际加载路径；<see cref="Dispose"/> 只在未提交时释放
/// 服务（提交后服务归 VM 持有）。
/// </summary>
public sealed class ReplayStaging : IDisposable
{
    internal ReplayStaging(IReplayService service, TraceSessionBundleDto dto, string loadPath)
    {
        Service = service;
        Dto = dto;
        LoadPath = loadPath;
    }

    internal IReplayService Service { get; }
    internal TraceSessionBundleDto Dto { get; }
    internal string LoadPath { get; }
    internal List<string> Warnings { get; } = [];
    internal bool Committed { get; set; }

    public void Dispose()
    {
        if (!Committed) (Service as IDisposable)?.Dispose();
        GC.SuppressFinalize(this);
    }
}