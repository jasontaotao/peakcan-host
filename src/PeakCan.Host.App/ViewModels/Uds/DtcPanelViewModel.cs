using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.App.ViewModels.Uds.Rows;
using PeakCan.Host.Core.Uds;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.Host.Core.Uds.Database;

namespace PeakCan.Host.App.ViewModels.Uds;

/// <summary>
/// Panel VM for the DTCs tab. 两个互相独立的数据源：
/// <see cref="Dtcs"/> 是 ECU 本次读取的实际故障（<see cref="UdsClient.ReadDtcInformationAsync"/>），
/// <see cref="SupportedDtcs"/> 是 ODX 导入的支持目录。
/// 二者互不覆盖；描述字段仍优先取 ODX 文本，无条目时回退到 ISO 14294 分类。
/// <para>
/// 并发契约：读取与清除共用单一 <see cref="IsBusy"/> 门禁，忙碌期间直接重入也直接返回；
/// 生命周期失效（断连/刷写/关窗）递增代际并取消在途操作，晚到的旧代际响应不得写 UI（spec 3.7）。
/// </para>
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "CTS 是按操作创建的短生命周期对象，由 EndOperation 在同一操作内释放；VM 不持有需要 Dispose 的长生命周期资源。")]
public sealed partial class DtcPanelViewModel : ObservableObject, IUdsPanel
{
    private readonly UdsClient _udsClient;
    private readonly DtcDatabase _dtcDatabase;
    private ObservableCollection<UdsLogLine>? _log;

    // busy 占位、代际号与在途 CTS 由 _gate 串行化。锁内绝不触发 PropertyChanged：
    // [ObservableProperty] 的 setter 会同步回调 UI 处理器，持锁发事件有死锁风险。
    private readonly object _gate = new();
    private bool _busy;
    private int _generation;
    private int _currentOperationId;
    private CancellationTokenSource? _operationCts;

    /// <summary>
    /// 当前操作期间是否发生过「上下文失效」（断连/换 ECU/刷写）。与 <see cref="_generation"/> 不同：
    /// 关窗只递增代际而**不**置本标志，因为关窗取消后清除结论仍应保留给重开查看；
    /// 上下文失效则丢弃整个面板状态，晚到的取消续体不得再写回任何结论。由 <see cref="_gate"/> 保护。
    /// </summary>
    private bool _contextInvalidated;

    /// <summary>
    /// 详情读取独立代际：切换选中项时递增，让在途详情响应作废。
    /// 不复用 <see cref="_generation"/>——<see cref="ReadDtcsAsync"/> 会在自身操作中途
    /// 置空 <see cref="SelectedEcuDtc"/>，复用会把本次读取的响应也一并作废。
    /// ODX 目录刷新（<see cref="RefreshFromDatabase"/>）不动它：当前选中项没变，
    /// 在途详情结果仍然有效。
    /// </summary>
    private int _detailGeneration;

    /// <summary>
    /// 测试专用钩子：<see cref="StopForWindowClose"/> 完成后触发；生产代码永不读取。
    /// 面板是 sealed，接线测试无法用 NSubstitute 替身，只能靠钩子证明入口真的调到了。
    /// </summary>
    internal Action? OnStopForWindowCloseForTest { get; set; }

    /// <summary>最近一次成功读取使用的状态掩码；读取中改掩码只影响下一次（spec 3.2/3.7）。</summary>
    private byte _lastRequestedMask = 0xFF;

    /// <summary>状态掩码输入（hex，默认 FF）。空/非法一律拦截，不发报文。</summary>
    [ObservableProperty]
    private string _maskText = "FF";

    /// <summary>掩码输入错误提示；null 表示当前输入可用。</summary>
    [ObservableProperty]
    private string? _maskError;

    /// <summary>请求掩码 / ECU 支持掩码的展示文本。</summary>
    public string MaskDisplay => AvailabilityMask is { } avail
        ? $"请求掩码 0x{_lastRequestedMask:X2} / ECU 支持 0x{avail:X2}"
        : $"请求掩码 0x{_lastRequestedMask:X2} / ECU 支持 未知";

    partial void OnAvailabilityMaskChanged(byte? value) => OnPropertyChanged(nameof(MaskDisplay));

    /// <summary>
    /// 严格解析：去空白、允许可选 0x 前缀、最多 2 位 hex。
    /// 非法输入返回 false 并给出固定文案（不发报文）。
    /// </summary>
    public static bool TryParseMask(string? text, out byte mask, out string? error)
    {
        mask = 0;
        var trimmed = (text ?? "").Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[2..];

        // 先查长度再解析：byte.Parse 对 "100" 只会报溢出，语义上仍应统一走长度文案。
        if (trimmed.Length is 0 or > 2 || !trimmed.All(Uri.IsHexDigit))
        {
            error = "掩码必须是最多 2 位十六进制（00-FF）";
            return false;
        }

        mask = byte.Parse(
            trimmed,
            System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture);
        error = null;
        return true;
    }

    /// <summary>快照/扩展数据读取的记录号输入（hex，默认 01，允许 01-FE）。</summary>
    [ObservableProperty]
    private string _recordNumberText = "01";

    /// <summary>记录号输入错误提示；null 表示当前输入可用。</summary>
    [ObservableProperty]
    private string? _recordNumberError;

    /// <summary>最近一次成功的 0x19/0x04 快照读取；失败或切换选中时清空。</summary>
    [ObservableProperty]
    private DtcSnapshotResult? _snapshotResult;

    /// <summary>最近一次成功的 0x19/0x06 扩展数据读取；失败或切换选中时清空。</summary>
    [ObservableProperty]
    private DtcExtendedDataResult? _extendedDataResult;

    /// <summary>
    /// 严格解析记录号：去空白、可选 0x 前缀、1-2 位 hex，且只允许 01-FE。
    /// 空/非 hex/超 2 位/00/FF 一律拦截（与 Core 入口校验同口径，UI 先拦只为即时反馈）。
    /// </summary>
    public static bool TryParseRecordNumber(string? text, out byte record, out string? error)
    {
        record = 0;
        var trimmed = (text ?? "").Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[2..];

        if (trimmed.Length is 0 or > 2
            || !trimmed.All(Uri.IsHexDigit)
            || !byte.TryParse(trimmed, System.Globalization.NumberStyles.HexNumber, null, out record)
            || record is 0x00 or 0xFF)
        {
            record = 0;
            error = "记录号必须是 01-FE 的十六进制";
            return false;
        }

        error = null;
        return true;
    }

    /// <summary>快照原始响应（已剥离 SID）的 hex 展示；无结果时为空串。</summary>
    public string SnapshotRawHex => FormatHex(SnapshotResult?.Raw);

    /// <summary>扩展数据原始响应（已剥离 SID）的 hex 展示；无结果时为空串。</summary>
    public string ExtendedRawHex => FormatHex(ExtendedDataResult?.Raw);

    /// <summary>快照头部可解析字段；无结果时为空串。</summary>
    public string SnapshotHeaderText => SnapshotResult is { } s
        ? $"DTC 0x{s.Dtc:X6} / 状态 0x{s.Status:X2} / 记录 0x{s.RecordNumber:X2} / 标识符 {s.NumberOfIdentifiers}"
        : "";

    /// <summary>扩展数据头部可解析字段；无结果时为空串。</summary>
    public string ExtendedHeaderText => ExtendedDataResult is { } e
        ? $"DTC 0x{e.Dtc:X6} / 状态 0x{e.Status:X2} / 记录 0x{e.RecordNumber:X2}"
        : "";

    partial void OnSnapshotResultChanged(DtcSnapshotResult? value)
    {
        OnPropertyChanged(nameof(SnapshotRawHex));
        OnPropertyChanged(nameof(SnapshotHeaderText));
    }

    partial void OnExtendedDataResultChanged(DtcExtendedDataResult? value)
    {
        OnPropertyChanged(nameof(ExtendedRawHex));
        OnPropertyChanged(nameof(ExtendedHeaderText));
    }

    private static string FormatHex(byte[]? bytes)
        => bytes is { Length: > 0 }
            ? string.Join(' ', bytes.Select(b => b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)))
            : "";

    partial void OnRecordNumberTextChanged(string value)
    {
        RecordNumberError = TryParseRecordNumber(value, out _, out var err) ? null : err;
        NotifyDetailCommands();
    }

    partial void OnSelectedEcuDtcChanged(DtcRow? value)
    {
        // 选中项变了：在途详情读取作废（独立代际，避免与 _generation 的读取生命周期互相干扰）。
        _detailGeneration++;
        ClearDetailResults();
        NotifyDetailCommands();
    }

    /// <summary>ECU 本次读取的 DTC。ODX 导入不再写入这里。</summary>
    public ObservableCollection<DtcRow> Dtcs { get; } = new();

    /// <summary>ODX 导入的支持目录。与 ECU 结果完全独立。</summary>
    public ObservableCollection<DtcRow> SupportedDtcs { get; } = new();

    [ObservableProperty]
    private DtcRow? _selectedEcuDtc;

    [ObservableProperty]
    private DtcRow? _selectedSupportedDtc;

    /// <summary>
    /// Availability mask reported by the last successful 0x19/0x02 read.
    /// </summary>
    [ObservableProperty]
    private byte? _availabilityMask;

    /// <summary>
    /// 最近一次清除的结局文案：清除成功后重读中 / 已清除 / 已清除但刷新失败。
    /// 空串表示还没有发生过清除。
    /// </summary>
    [ObservableProperty]
    private string _clearStatusText = "";

    private bool _isBusy;

    /// <summary>
    /// 读取、清除等 DTC 操作共用的忙碌门禁。setter 私有：只有
    /// <see cref="TryBeginOperation"/> / <see cref="EndOperation"/> 能改变它。
    /// </summary>
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
                OnIsBusyChanged(value);
        }
    }

    /// <summary>忙碌状态变化钩子（定义声明）。</summary>
    partial void OnIsBusyChanged(bool value);

    /// <summary>忙碌状态变化：四个命令的 CanExecute 全部依赖 !IsBusy（spec 3.7）。</summary>
    partial void OnIsBusyChanged(bool value)
    {
        ReadDtcsCommand.NotifyCanExecuteChanged();
        ClearDtcsCommand.NotifyCanExecuteChanged();
        NotifyDetailCommands();
    }

    public DtcPanelViewModel(UdsClient udsClient, DtcDatabase dtcDatabase)
    {
        ArgumentNullException.ThrowIfNull(udsClient);
        ArgumentNullException.ThrowIfNull(dtcDatabase);
        _udsClient = udsClient;
        _dtcDatabase = dtcDatabase;
    }

    /// <summary>
    /// Backward-compat ctor for tests + non-DI callers. Constructs an
    /// empty <see cref="DtcDatabase"/> internally.
    /// </summary>
    public DtcPanelViewModel(UdsClient udsClient)
        : this(udsClient, new DtcDatabase()) { }

    public void AttachLog(ObservableCollection<UdsLogLine> log)
    {
        ArgumentNullException.ThrowIfNull(log);
        _log = log;
    }

    /// <summary>
    /// 同步占位：成功才递增代际、建 CTS、快照参数。未占位的调用直接返回，
    /// 不清除也不取消在途操作（spec 3.7）。
    /// </summary>
    private bool TryBeginOperation(out int operationId, out int generation, out CancellationToken ct)
    {
        lock (_gate)
        {
            if (_busy)
            {
                operationId = 0;
                generation = 0;
                ct = default;
                return false;
            }

            _busy = true;
            _contextInvalidated = false;
            operationId = ++_currentOperationId;
            generation = ++_generation;
            _operationCts = new CancellationTokenSource();
            ct = _operationCts.Token;
        }

        // 锁外发通知：PropertyChanged 处理器可能同步回调回 VM。
        IsBusy = true;
        return true;
    }

    /// <summary>只有当前 operation 的 finally 能释放 busy/CTS，旧操作不得清掉新操作的。</summary>
    private void EndOperation(int operationId)
    {
        lock (_gate)
        {
            if (operationId != _currentOperationId) return;
            _operationCts?.Dispose();
            _operationCts = null;
            _busy = false;
        }

        // 锁外发通知（同上）。
        IsBusy = false;
    }

    /// <summary>代际检查：生命周期失效后，任何晚到的响应都不得写 UI。</summary>
    private bool IsCurrent(int generation)
    {
        lock (_gate) return generation == _generation;
    }

    /// <summary>
    /// 上下文失效（断连/换 ECU/刷写开始）：递增代际、取消在途、按失效矩阵清空。
    /// Core 授权由 Session 侧负责，这里不碰。
    /// </summary>
    public void InvalidateForConnectionChange()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            _generation++;
            // 断连/换 ECU/刷写：整个面板状态将被丢弃，晚到的取消续体不得写回清除结论。
            // StopForWindowClose 刻意不置此标志（它只取消、保留结论）。
            _contextInvalidated = true;
            cts = _operationCts;
        }

        // 已接受的取舍：这里只取消、不强制复位 _busy；在途操作会因取消而自行 unwind，
        // 由它的 EndOperation 释放门禁（真实传输层响应 ct 是即时的）。
        // Cancel 会同步触发登记的回调，放到锁外执行，避免持锁时运行外部代码。
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }

        SelectedEcuDtc = null;
        Dtcs.Clear();
        ClearDetailResults();
        AvailabilityMask = null;
        // 断连复位同样撤下清除结论：重连后既没有在途操作，也不该残留上一次的「已清除」。
        ClearStatusText = "";
    }

    /// <summary>刷写开始：与断连同样清空 DTC 侧状态（Core 授权由 Session 侧负责）。</summary>
    public void InvalidateForFlash() => InvalidateForConnectionChange();

    /// <summary>
    /// 切换 session 成功：递增代际、取消在途 DTC 操作，但**保留**已显示的
    /// <see cref="Dtcs"/>、<see cref="SelectedEcuDtc"/>、详情结果与 <see cref="AvailabilityMask"/>
    /// （spec 3.5：DTC 数据不随会话失效）。
    /// <para>
    /// 刻意不置 <see cref="_contextInvalidated"/>：该标志属于断连/刷写的整体丢弃，
    /// 会抑制取消续体写回「已清除」结论；会话切换只是换一个上下文继续用同一份数据。
    /// </para>
    /// </summary>
    public void InvalidateForSessionChange()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            _generation++;
            cts = _operationCts;
        }

        // 与 StopForWindowClose 同一取舍：只取消、不强制复位 _busy，由在途操作的
        // EndOperation 在取消 unwind 后释放门禁。Cancel 会同步触发登记的回调，
        // 放到锁外执行，避免持锁时运行外部代码。
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>关窗：只取消在途、保留数据供重开查看。</summary>
    public void StopForWindowClose()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            _generation++;
            cts = _operationCts;
        }

        // 同 InvalidateForConnectionChange：只取消不强制复位 _busy，由在途操作的
        // EndOperation 在取消 unwind 后释放门禁。
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }

        OnStopForWindowCloseForTest?.Invoke();
    }

    private bool CanReadOrClear() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanReadOrClear))]
    private async Task ReadDtcsAsync()
    {
        // 校验在占位之前：非法输入直接拦截，不占用 busy 门禁、不发报文。
        if (!TryParseMask(MaskText, out var requestedMask, out var maskError))
        {
            MaskError = maskError;
            return;
        }

        if (!TryBeginOperation(out var opId, out var gen, out var ct)) return;

        try
        {
            // 掩码已通过校验且本次读取确实要执行，才清掉上一次的错误提示：
            // 被 busy 拒绝的重入不得改动任何状态（spec 3.5）。
            // 放在 try 内：PropertyChanged 处理器若抛异常，finally 仍会释放 busy。
            MaskError = null;
            SelectedEcuDtc = null;
            // 失效矩阵：开始读取即清空快照/扩展结果（3.5）。
            ClearDetailResults();

            // 本次请求使用发起时的掩码快照，读取中编辑只影响下一次（spec 3.2/3.7）。
            AppendLog("Info", $"正在读取 DTC（reportByStatusMask=0x{requestedMask:X2}）…");
            await ReadCoreAsync(requestedMask, gen, ct);
        }
        catch (OperationCanceledException)
        {
            // 取消不是错误：关窗/断连/刷写导致的取消只记 Info（spec 3.7）。
            AppendLog("Info", "DTC 读取已取消");
        }
        catch (UdsTimeoutException ex)
        {
            if (!IsCurrent(gen)) return;
            AppendLog("Error", $"读取 DTC 无响应/超时：{ex.Message}");
            ClearEcuDtcState();
        }
        catch (UdsNegativeResponseException ex)
        {
            if (!IsCurrent(gen)) return;
            AppendLog("Warn", $"读取 DTC 失败：{UdsDisplayText.NegativeResponseCodeText((byte)ex.ResponseCode)}");
            ClearEcuDtcState();
        }
        catch (UdsProtocolException ex)
        {
            if (!IsCurrent(gen)) return;
            AppendLog("Error", $"读取 DTC 响应格式错误：{ex.Message}");
            ClearEcuDtcState();
        }
        catch (Exception ex)
        {
            if (!IsCurrent(gen)) return;
            AppendLog("Error", $"读取 DTC 出错：{ex.Message}");
            ClearEcuDtcState();
        }
        finally
        {
            EndOperation(opId);
        }
    }

    /// <summary>
    /// 读取 + 解析的共用主体。调用方必须已持有 busy 与代际，并负责命令级异常分类。
    /// <para>
    /// 清除成功后的内部重读直接调用本方法而不是 public 的 <see cref="ReadDtcsCommand"/>：
    /// 清除已占住 busy 门禁，再走命令会被 <see cref="TryBeginOperation"/> 拒绝（自锁）。
    /// </para>
    /// </summary>
    private async Task ReadCoreAsync(byte mask, int generation, CancellationToken ct)
    {
        // v2.0.6 PATCH Bug-3: no ConfigureAwait(false) — the success branch mutates
        // the bound ObservableCollection<DtcRow>.
        var data = await _udsClient.ReadDtcInformationAsync(0x02, mask, ct);
        // 代际守卫依赖 UI 线程亲和：本路径不 ConfigureAwait(false)，命令续体与
        // 失效入口（关窗/断连/刷写）都在 UI 线程，检查与写入之间不会被并发失效插入。
        if (!IsCurrent(generation)) return;

        // 响应去掉 SID 后为 [0x02, availabilityMask, DTC(3B), status, ...]，
        // 必须从下标 2 开始按 4 字节切分。
        var result = DtcResponseParser.ParseReportDtcByStatusMask(data);
        SelectedEcuDtc = null;
        Dtcs.Clear();
        foreach (var record in result.Records)
        {
            Dtcs.Add(new DtcRow
            {
                Code = record.Code,
                Status = record.Status,
                Description = LookupDescription(record.Code),
            });
        }

        // 只有成功读取才更新「最近一次使用的掩码」；失败/取消/失效代际不写回。
        var availabilityChanged = AvailabilityMask != result.AvailabilityMask;
        _lastRequestedMask = mask;
        AvailabilityMask = result.AvailabilityMask;
        // availability 变化时 OnAvailabilityMaskChanged 已发过 MaskDisplay 通知；
        // 未变化时（同一 ECU 连续读取）钩子不触发，这里补发一次，保证每次只发一次。
        if (!availabilityChanged)
            OnPropertyChanged(nameof(MaskDisplay));
        AppendLog("Info", $"共读取 {Dtcs.Count} 个 DTC");
    }

    [RelayCommand(CanExecute = nameof(CanReadOrClear))]
    private async Task ClearDtcsAsync()
    {
        // 掩码在清除开始时快照一次：清除在途期间用户改掩码只影响下一次手动读取，
        // 不影响清除后的自动重读（否则重读会在与清除不同的掩码下进行）。
        if (!TryParseMask(MaskText, out var mask, out var maskError))
        {
            MaskError = maskError;
            return;
        }

        if (!TryBeginOperation(out var opId, out var gen, out var ct)) return;

        // 0x14 是否已成功：区分「清除本身被取消」与「清除成功、只有重读被取消」。
        // 后者内层已写明确结论，外层不得再记一条「清除 DTC 已取消」。
        var clearSucceeded = false;

        try
        {
            // 只有真正执行清除才清掉上一次的掩码错误与清除结论；被 busy 拒绝的重入
            // 不得改动任何状态（与 MaskError 同口径）。清除开始即撤下旧的「已清除」文案，
            // 避免本次清除失败时工具栏仍宣称上一次的成功。
            MaskError = null;
            ClearStatusText = "";
            AppendLog("Info", "正在清除全部 DTC…");
            // v2.0.6 PATCH Bug-3: no ConfigureAwait(false) — the success branch
            // mutates the bound ObservableCollection.
            await _udsClient.ClearDiagnosticInformationAsync(ct: ct);
            if (!IsCurrent(gen)) return;
            clearSucceeded = true;

            // 清除成功：按失效矩阵清空，再在同一 busy 作用域内重读
            //（不走 public 命令，避免 busy 自锁；掩码用清除开始时的快照）。
            SelectedEcuDtc = null;
            Dtcs.Clear();
            // SelectedEcuDtc = null 已通过 OnSelectedEcuDtcChanged 清空详情并递增详情代际；
            // 这里显式再调一次是兜底（选中项本就为 null 时钩子不触发），确保任何入口都不残留旧结果。
            ClearDetailResults();
            AvailabilityMask = null;
            ClearStatusText = "已清除，重读中";

            try
            {
                await ReadCoreAsync(mask, gen, ct);
                if (!IsCurrent(gen)) return;
                ClearStatusText = "已清除";
            }
            catch (OperationCanceledException)
            {
                // 关窗取消：清除确实成功，只有重读被取消，保留可读结论供重开查看；
                // 断连/刷写等上下文失效取消：整个面板状态已被丢弃，不写回任何结论。
                // 不能用 IsCurrent(gen) 区分——StopForWindowClose 同样会递增代际。
                bool contextInvalidated;
                lock (_gate) contextInvalidated = _contextInvalidated;
                if (!contextInvalidated)
                    ClearStatusText = "已清除，重读已取消";
                throw;
            }
            catch (Exception ex)
            {
                // 清除成功但刷新失败：保留「已清除」的结论，只报告刷新失败；
                // 列表/选中/详情已在重读前清空，availability 保持 null。
                if (!IsCurrent(gen)) return;
                ClearStatusText = $"已清除，但刷新失败：{ex.Message}";
                AppendLog("Warn", $"DTC 已清除，但刷新失败：{ex.Message}");
            }
        }
        catch (OperationCanceledException)
        {
            // 清除本身成功、只有重读被取消时，内层已写「已清除，重读已取消」；
            // 这里再记一条「清除 DTC 已取消」会让日志看起来像 0x14 失败了。
            // 只有 0x14 自身被取消才记这条 Info。
            if (!clearSucceeded)
                AppendLog("Info", "清除 DTC 已取消");
        }
        catch (UdsTimeoutException ex)
        {
            if (!IsCurrent(gen)) return;
            AppendLog("Error", $"清除 DTC 无响应/超时：{ex.Message}");
        }
        catch (UdsNegativeResponseException ex)
        {
            if (!IsCurrent(gen)) return;
            AppendLog("Warn", $"清除 DTC 失败：{UdsDisplayText.NegativeResponseCodeText((byte)ex.ResponseCode)}");
        }
        catch (UdsProtocolException ex)
        {
            if (!IsCurrent(gen)) return;
            AppendLog("Error", $"清除 DTC 响应格式错误：{ex.Message}");
        }
        catch (Exception ex)
        {
            if (!IsCurrent(gen)) return;
            AppendLog("Error", $"清除 DTC 出错：{ex.Message}");
        }
        finally
        {
            EndOperation(opId);
        }
    }

    /// <summary>清空快照/扩展结果（选中切换、失效矩阵各入口共用）。</summary>
    private void ClearDetailResults()
    {
        SnapshotResult = null;
        ExtendedDataResult = null;
    }

    private void NotifyDetailCommands()
    {
        ReadSnapshotCommand.NotifyCanExecuteChanged();
        ReadExtendedDataCommand.NotifyCanExecuteChanged();
    }

    /// <summary>详情命令唯一判据：选中 ECU 结果、记录号有效、且不在忙碌中（spec 3.3/3.5）。</summary>
    private bool CanReadDetail()
        => SelectedEcuDtc is not null && !IsBusy && TryParseRecordNumber(RecordNumberText, out _, out _);

    [RelayCommand(CanExecute = nameof(CanReadDetail))]
    private Task ReadSnapshotAsync() => ReadDetailAsync(snapshot: true);

    [RelayCommand(CanExecute = nameof(CanReadDetail))]
    private Task ReadExtendedDataAsync() => ReadDetailAsync(snapshot: false);

    /// <summary>
    /// 快照与扩展数据共用的读取流程。失败时保留 <see cref="SelectedEcuDtc"/>，
    /// 但旧结果已在发起前清空（spec 3.3）。
    /// </summary>
    private async Task ReadDetailAsync(bool snapshot)
    {
        var row = SelectedEcuDtc;
        if (row is null) return;
        // CanExecute 已挡，但直接调用 ExecuteAsync 仍可能到达这里；非法的记录号不发报文。
        if (!TryParseRecordNumber(RecordNumberText, out var record, out var recError))
        {
            RecordNumberError = recError;
            return;
        }
        RecordNumberError = null;

        if (!TryBeginOperation(out var opId, out var gen, out var ct)) return;
        // 详情代际快照：await 期间若切换了选中项，晚到的响应不得写结果也不得写日志。
        var detailGen = _detailGeneration;
        try
        {
            // 发起即清空旧结果：失败后不得残留上一次的值。
            if (snapshot)
            {
                SnapshotResult = null;
                var r = await _udsClient.ReadDtcSnapshotAsync(row.Code, record, ct);
                if (detailGen != _detailGeneration || !IsCurrent(gen)) return;
                SnapshotResult = r;
                AppendLog("Info", $"快照 0x{row.Code:X6} 记录 {record:X2}：{r.Data.Length} 字节数据");
            }
            else
            {
                ExtendedDataResult = null;
                var r = await _udsClient.ReadDtcExtendedDataAsync(row.Code, record, ct);
                if (detailGen != _detailGeneration || !IsCurrent(gen)) return;
                ExtendedDataResult = r;
                AppendLog("Info", $"扩展数据 0x{row.Code:X6} 记录 {record:X2}：{r.Data.Length} 字节数据");
            }
        }
        catch (OperationCanceledException)
        {
            // 取消不是错误：关窗/断连/刷写导致的取消只记 Info（spec 3.7）。
            AppendLog("Info", "DTC 详细读取已取消");
        }
        catch (UdsTimeoutException ex)
        {
            if (detailGen != _detailGeneration || !IsCurrent(gen)) return;
            AppendLog("Error", $"读取{(snapshot ? "快照" : "扩展数据")}无响应/超时：{ex.Message}");
        }
        catch (UdsNegativeResponseException ex)
        {
            if (detailGen != _detailGeneration || !IsCurrent(gen)) return;
            AppendLog("Warn", $"读取{(snapshot ? "快照" : "扩展数据")}失败：{UdsDisplayText.NegativeResponseCodeText((byte)ex.ResponseCode)}");
        }
        catch (UdsProtocolException ex)
        {
            if (detailGen != _detailGeneration || !IsCurrent(gen)) return;
            AppendLog("Error", $"读取{(snapshot ? "快照" : "扩展数据")}响应格式错误：{ex.Message}");
        }
        catch (Exception ex)
        {
            if (detailGen != _detailGeneration || !IsCurrent(gen)) return;
            AppendLog("Error", $"读取{(snapshot ? "快照" : "扩展数据")}出错：{ex.Message}");
        }
        finally
        {
            EndOperation(opId);
        }
    }

    /// <summary>按 spec 3.5 失效矩阵清空 ECU 侧结果：列表、选中项、详情结果与 availability。</summary>
    private void ClearEcuDtcState()
    {
        Dtcs.Clear();
        SelectedEcuDtc = null;
        ClearDetailResults();
        AvailabilityMask = null;
    }

    /// <summary>
    /// Refresh the ODX-supported catalog from the imported
    /// <see cref="DtcDatabase"/>. Called by <c>UdsViewModel</c> after
    /// <see cref="OdxImportViewModel"/> completes a successful load.
    /// ECU-side DTCs (<see cref="Dtcs"/>) are independent — this only
    /// re-populates <see cref="SupportedDtcs"/>; if the database is
    /// empty, the catalog becomes empty.
    /// </summary>
    public void RefreshFromDatabase()
    {
        SelectedSupportedDtc = null;
        // ODX 目录刷新只动目录侧：不碰 ECU 结果/选中项/详情结果，也不作废在途详情读取
        //（当前选中项没变，在途结果仍然有效，spec 3.5）。
        SupportedDtcs.Clear();
        foreach (var d in _dtcDatabase.All)
        {
            SupportedDtcs.Add(new DtcRow
            {
                Code = d.Code,
                Status = d.StatusMask,
                Description = d.Description,
            });
        }
    }

    /// <summary>
    /// Look up ODX description first; fall back to ISO 14294 category
    /// mapping if no database entry exists.
    /// </summary>
    private string LookupDescription(uint code)
    {
        var def = _dtcDatabase.FindByCode(code);
        if (def.HasValue && !string.IsNullOrEmpty(def.Value.Description))
            return def.Value.Description;
        return code switch
        {
            <= 0x00FFFF => "动力总成",
            <= 0x01FFFF => "底盘",
            <= 0x02FFFF => "车身",
            <= 0x03FFFF => "网络",
            _           => "未知",
        };
    }

    private void AppendLog(string level, string message)
        => _log?.Add(new UdsLogLine($"{DateTime.Now:HH:mm:ss.fff}", level, message));
}
