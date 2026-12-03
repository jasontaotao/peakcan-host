using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PeakCan.Host.App.Models;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.MultiFrame;
using PeakCan.Host.App.Services.Sequence;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// v2.1.0 MINOR: backing VM for the multi-frame send window
/// (<c>MultiFrameSendWindow.xaml</c>). Lets the user build a list
/// of CAN frame definitions, choose concurrent vs sequential mode
/// (with optional inter-frame delay + iteration count), and execute
/// the sequence through the shared <see cref="SendService"/> via
/// <see cref="SequenceSendService"/>.
///
/// <para>
/// Threading: same pattern as <c>SendViewModel</c> — UI thread
/// owns the bound <see cref="ObservableCollection{T}"/>;
/// <see cref="SendCommand"/> awaits on the captured WPF
/// SynchronizationContext (no ConfigureAwait(false)) so the
/// catch + finally run on the UI dispatcher.
/// </para>
/// </summary>
public sealed partial class MultiFrameSendViewModel : ObservableObject, IDisposable
{
    private readonly SequenceSendService _service;
    private readonly DbcService? _dbcService;
    private readonly SequenceLibrary? _library;
    // v3.1.0 MINOR: real ILogger<> replaces the v3.0.9 hardcoded
    // NullLogger<MultiFrameSendViewModel>.Instance in the rate-limit
    // refresh catch block — was a silent-logging regression (W1).
    private readonly ILogger<MultiFrameSendViewModel> _logger;
    private CancellationTokenSource? _runCts;
    // 运行完成信号：必须在第一个 await 之前建立，StopAndWaitAsync 才能等到
    // 序列真正收尾，而不是只 Cancel 就宣称已停止。
    private TaskCompletionSource<bool>? _runDone;
    private readonly DispatcherTimer _progressPollTimer;
    // v3.0.9 PATCH: mirror of v3.0.8 SendViewModel pattern. Multi-frame
    // is the highest-throughput caller (iterations × frames per second),
    // so a tight MaxFramesPerSecond cap is most likely to be noticed here.
    private readonly Func<long>? _getRejectedCount;

    /// <summary>One row per CAN frame definition.</summary>
    public ObservableCollection<MultiFrameSequenceRow> Rows { get; } = new();

    /// <summary>v2.1.1 PATCH: messages from the loaded DBC document,
    /// for the DBC-row message picker. Empty when no DBC loaded.</summary>
    public ObservableCollection<Message> AvailableDbcMessages { get; } = new();

    /// <summary>v2.1.2 PATCH: saved sequences from the library,
    /// for the Load Sequence picker.</summary>
    public ObservableCollection<SequenceLibrary.SavedSequence> SavedSequences { get; } = new();

    [ObservableProperty] private string _saveNameText = "";
    [ObservableProperty] private SequenceLibrary.SavedSequence? _selectedSavedSequence;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddRowCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveRowCommand))]
    [NotifyCanExecuteChangedFor(nameof(DuplicateRowCommand))]
    [NotifyCanExecuteChangedFor(nameof(MoveUpCommand))]
    [NotifyCanExecuteChangedFor(nameof(MoveDownCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearRowsCommand))]
    private bool _isRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSequential))]
    private bool _isConcurrent = true;

    /// <summary>
    /// "Sequential" 单选按钮的镜像属性，与 <see cref="IsConcurrent"/> 互斥。
    /// 用户勾选 Sequential（value=true）时置 <see cref="IsConcurrent"/> = false；
    /// 被 RadioButton 组互斥机制回写的 false 则直接忽略——否则两个单选按钮
    /// 经反向转换器双向绑定同一源属性时，Group 的 SetCurrentValue 会把对方
    /// ConvertBack 结果写回源，形成无限振荡导致 StackOverflow（修复前 XAML 的
    /// Sequential 用 InverseBool 绑 IsConcurrent，正是重开窗口时崩溃的根因）。
    /// <para><b>setter 只接受 true</b>：false 是设计上忽略的（组互斥回写），
    /// 调用方要"切到 Concurrent"请直接设 <see cref="IsConcurrent"/>，不要
    /// 用 <c>IsSequential = false</c>。</para>
    /// </summary>
    public bool IsSequential
    {
        get => !IsConcurrent;
        set
        {
            if (value)
                IsConcurrent = false;
        }
    }

    [ObservableProperty] private int  _delayMs;
    [ObservableProperty] private int  _iterations = 1;

    [ObservableProperty] private string _statusText = "Idle";
    [ObservableProperty] private int    _progressValue;
    [ObservableProperty] private int    _progressMax;
    [ObservableProperty] private MultiFrameSequenceRow? _selectedRow;

    /// <summary>
    /// v3.0.9 PATCH: mirror of
    /// <see cref="RateLimitedSendService.RejectedFrameCount"/>. Polled
    /// every 100 ms via the existing <see cref="_progressPollTimer"/>
    /// (see <see cref="Poll"/>). Defaults to 0 (no rate-limit policy
    /// or decorator absent). UI binds this to a chip in the status bar.
    /// </summary>
    [ObservableProperty]
    private long _rateLimitRejectedCount;

    /// <summary>
    /// v3.0.9 PATCH: chip visibility bound to
    /// <see cref="RateLimitRejectedCount"/>. Hidden when count = 0;
    /// visible when at least one multi-frame sequence row has been
    /// rejected by the rate limiter.
    /// </summary>
    public System.Windows.Visibility RateLimitRejectedVisibility
        => RateLimitRejectedCount > 0
            ? System.Windows.Visibility.Visible
            : System.Windows.Visibility.Collapsed;


    public MultiFrameSendViewModel(SequenceSendService service)
        : this(service, null, null, Microsoft.Extensions.Logging.Abstractions.NullLogger<MultiFrameSendViewModel>.Instance, null) { }

    /// <summary>
    /// v2.1.1 PATCH: full-fidelity ctor that wires the
    /// <see cref="DbcService"/> for the DBC-row message picker and
    /// subscribes to <see cref="DbcService.DbcLoaded"/> so a DBC
    /// loaded AFTER the window opens still shows up in the picker.
    /// Tests that don't need DBC rows pass null.
    /// <para>v3.1.0 MINOR: chains to the 5-arg ctor with
    /// <see cref="NullLogger{MultiFrameSendViewModel}"/> for the new
    /// <c>logger</c> parameter (W1 silent-log fix). The v3.0.9 ctor
    /// chain (4-arg form ending at <c>rateLimitRejectedCountProvider</c>)
    /// had no logger param at any level — the logger position is new
    /// in v3.1.0, not a pre-existing null default.</para>
    /// </summary>
    public MultiFrameSendViewModel(SequenceSendService service, DbcService? dbcService)
        : this(service, dbcService, null, Microsoft.Extensions.Logging.Abstractions.NullLogger<MultiFrameSendViewModel>.Instance, null) { }

    /// <summary>
    /// v2.1.2 PATCH: full-fidelity ctor with <see cref="SequenceLibrary"/>
    /// for Save / Load / Delete of named sequences.
    /// <para>v3.1.0 MINOR: added <see cref="ILogger{MultiFrameSendViewModel}"/>
    /// parameter (W1 silent-log fix — was previously hardcoded
    /// <see cref="NullLogger{MultiFrameSendViewModel}"/> in the rate-limit
    /// catch block, silently dropping provider exceptions).</para>
    /// </summary>
    public MultiFrameSendViewModel(
        SequenceSendService service,
        DbcService? dbcService,
        SequenceLibrary? library,
        ILogger<MultiFrameSendViewModel> logger,
        Func<long>? rateLimitRejectedCountProvider = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _dbcService = dbcService;
        _library = library;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        // v3.0.9 PATCH: optional rate-limit rejected-count provider.
        // Production DI wires this to RateLimitedSendService.RejectedFrameCount
        // when the decorator is active; null when the rate-limit policy is
        // disabled (MaxFramesPerSecond=0). Mirrors the v3.0.8 SendViewModel
        // pattern exactly.
        _getRejectedCount = rateLimitRejectedCountProvider;
        Rows.CollectionChanged += OnRowsChanged;
        // Seed with one empty row so the DataGrid isn't empty on first open.
        Rows.Add(new MultiFrameSequenceRow { Id = 0x100, DataHex = "DEADBEEF" });

        // v2.1.1 PATCH: populate AvailableDbcMessages from the
        // currently-loaded DBC document (if any) and subscribe to
        // DbcLoaded so a later load updates the picker.
        if (_dbcService is not null)
        {
            foreach (var msg in _dbcService.Current?.Messages ?? Enumerable.Empty<Message>())
                AvailableDbcMessages.Add(msg);
            _dbcService.DbcLoaded += OnDbcLoaded;
        }

        // v2.1.2 PATCH: populate SavedSequences from the library.
        if (_library is not null)
        {
            foreach (var s in _library.Load())
                SavedSequences.Add(s);
        }

        // Poll the run progress from the service's cancellation state.
        // The service itself reports progress via IProgress<int> which
        // marshals back to the UI thread (caller uses TaskScheduler.FromCurrentSynchronizationContext).
        _progressPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _progressPollTimer.Tick += (_, _) => Poll();
        _progressPollTimer.Start();
    }

    /// <summary>
    /// v3.0.9 PATCH: refresh the observable properties from their
    /// authoritative sources. Called every 100 ms by the existing
    /// <see cref="_progressPollTimer"/> in production, and directly by
    /// tests (the DispatcherTimer doesn't fire in xunit's STA-WPF test
    /// fixtures). Marked <c>internal</c> so the App.Tests assembly can
    /// invoke it via <c>[InternalsVisibleTo("PeakCan.Host.App.Tests")]</c>.
    /// </summary>
    internal void Poll()
    {
        // v3.1.0 MINOR: try/catch + [LoggerMessage] factored into the
        // shared RateLimitStatus helper (3-way DRY refactor). W1 also
        // fixed: logger was previously hardcoded to NullLogger<...>,
        // silently dropping provider exceptions.
        RateLimitRejectedCount = RateLimitStatus.Refresh(_getRejectedCount, RateLimitRejectedCount, _logger);
    }



    private bool CanEditRows() => !IsRunning;



    /// <summary>
    /// Parses <paramref name="text"/> as a hex (0x-prefixed) or
    /// decimal ID. Used by the Id-input converter hook when the
    /// DataGrid commits the edit. Exposed internal for unit tests.
    /// </summary>
    internal static ushort ParseId(string text)
    {
        var s = (text ?? "").Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            s = s[2..];
        if (!ushort.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id))
            throw new FormatException($"Invalid ID: {text}");
        return id;
    }

    // === Flow E methods moved to MultiFrameSendViewModel/LifecycleFlow.cs (W7 Task 1) ===
    // === Flow D methods moved to MultiFrameSendViewModel/DbcIntegrationFlow.cs (W7 Task 2) ===
    // === Flow C methods moved to MultiFrameSendViewModel/LibraryFlow.cs (W7 Task 3) ===
    // === Flow B methods moved to MultiFrameSendViewModel/SendFlow.cs (W7 Task 4) ===
    // === Flow A methods moved to MultiFrameSendViewModel/RowManagementFlow.cs (W7 Task 5) ===
}