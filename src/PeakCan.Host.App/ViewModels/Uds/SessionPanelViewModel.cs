using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.Core.Uds;

namespace PeakCan.Host.App.ViewModels.Uds;

/// <summary>
/// Panel VM for the top Session header strip: session set / TesterPresent
/// toggle / SecurityAccess. Holds no row collection; the orchestrator
/// constructs it with the shared OutputLog via AttachLog.
/// </summary>
public sealed partial class SessionPanelViewModel : ObservableObject, IUdsPanel, IDisposable
{
    private readonly UdsClient _udsClient;
    private readonly ILogger<SessionPanelViewModel> _logger;
    private readonly SecurityAccessKeyResolver _keyResolver;
    private readonly Func<FlashProfile?>? _currentProfile;
    private readonly SynchronizationContext? _syncContext;
    private CancellationTokenSource? _testerPresentCts;
    private ObservableCollection<UdsLogLine>? _log;

    /// <summary>
    /// 会话切换**成功**后触发（0x10 正响应、本地会话/安全/备注状态已更新）。
    /// <para>
    /// 编排层据此递增 DTC 代际并取消在途 DTC 操作（spec 3.5/3.7）；面板自己不引用
    /// DTC 面板。失败路径（catch）不触发，避免把一次失败的切换当成上下文变化。
    /// </para>
    /// </summary>
    public event Action? SessionChanged;

    // SecurityAccess 命令的忙闸 + 代际 + 取消源：同一时刻只允许一次 0x27 握手，
    // 断连/刷写可以让在途握手失效（晚到的成功不得把授权写回去）。
    private bool _securityBusy;
    private int _securityGeneration;
    private CancellationTokenSource? _securityCts;

    /// <summary>当前会话子功能（与 <see cref="CurrentSession"/> 文案同步），
    /// 用于识别「重复请求同一会话」——那种情况不该凭空提示需重新确认。</summary>
    private byte _currentSessionType = 0x01;

    [ObservableProperty] private string _currentSession     = UdsDisplayText.Session(0x01);
    [ObservableProperty] private byte?  _securityLevel;
    [ObservableProperty] private bool   _testerPresentActive;

    /// <summary>
    /// ECU **已授予**的安全等级：只在 SecurityAccess 成功后写入。
    /// <para>
    /// 必须和 <see cref="SecurityLevel"/> 分开：后者同时是「等级输入框的绑定值」，
    /// 用户在框里敲 0B 但没点 SecurityAccess 时 ECU 根本没解锁——徽章若直接投影
    /// 它就会谎报"已解锁"，操作者据此跳过解锁，后续写操作全部 NRC 0x33。
    /// </para>
    /// </summary>
    [ObservableProperty] private byte? _grantedSecurityLevel;

    /// <summary>
    /// 安全状态备注：非默认会话之间切换时无法确认 ECU 是否保留了安全访问，
    /// 用「未验证，需重新确认」提示操作者复核。空串表示没有模糊态。
    /// <para>
    /// 刻意不并入 <see cref="SecurityLevelText"/>：徽章语义是「ECU 是否已授权」，
    /// 未授权就显示「未解锁」，不能拿「未验证」冒充一个确定结论。
    /// </para>
    /// </summary>
    [ObservableProperty] private string _securityStateNote = string.Empty;

    /// <summary>安全等级展示文案（主窗口徽章与 UDS 窗口头部共用）。</summary>
    public string SecurityLevelText => GrantedSecurityLevel is { } level ? $"等级 {level}" : "未解锁";

    partial void OnGrantedSecurityLevelChanged(byte? value)
        => OnPropertyChanged(nameof(SecurityLevelText));

    /// <summary>
    /// 构造会话面板。
    /// <para>
    /// <paramref name="keyResolver"/> / <paramref name="currentProfile"/> 都是可选依赖：
    /// 既有测试与无 DI 场景传两个参数即可编译；生产 DI 会注入「当前刷写 profile」的
    /// 实时提供者，让主诊断复用操作者正在编辑的 Manual key。
    /// </para>
    /// </summary>
    public SessionPanelViewModel(
        UdsClient udsClient,
        ILogger<SessionPanelViewModel> logger,
        SecurityAccessKeyResolver? keyResolver = null,
        Func<FlashProfile?>? currentProfile = null)
    {
        ArgumentNullException.ThrowIfNull(udsClient);
        ArgumentNullException.ThrowIfNull(logger);
        _udsClient = udsClient;
        _logger    = logger;
        _keyResolver = keyResolver ?? new SecurityAccessKeyResolver();
        _currentProfile = currentProfile ?? (() => null);
        // v3.8.7 PATCH H3: capture the WPF SynchronizationContext at
        // construction so the TesterPresent background loop's catch arm
        // can marshal UI mutations (AppendLog mutation of bound
        // ObservableCollection, TesterPresentActive = false raising
        // PropertyChanged) back to the UI thread. Mirrors the pattern
        // in ReplayViewModel.OnPlaybackEnded (lines 1062-1071). Without
        // this, the WPF dispatcher rejects the cross-thread CollectionChanged
        // and DataTrigger raises NotSupportedException.
        _syncContext = SynchronizationContext.Current;
    }

    public void AttachLog(ObservableCollection<UdsLogLine> log)
    {
        ArgumentNullException.ThrowIfNull(log);
        _log = log;
    }

    [RelayCommand]
    private Task SetDefaultSessionAsync()    => SetSessionAsync(0x01, UdsDisplayText.Session(0x01));
    [RelayCommand]
    private Task SetExtendedSessionAsync()   => SetSessionAsync(0x02, UdsDisplayText.Session(0x02));
    [RelayCommand]
    private Task SetProgrammingSessionAsync() => SetSessionAsync(0x03, UdsDisplayText.Session(0x03));

    [RelayCommand]
    private void ToggleTesterPresent()
    {
        if (TesterPresentActive)
        {
            StopTesterPresentLoop();
            AppendLog("Info", "TesterPresent 已停止");
            return;
        }
        _testerPresentCts = new CancellationTokenSource();
        var ct = _testerPresentCts.Token;
        TesterPresentActive = true;
        // 文案从常量派生，不写死秒数——写死的话改了间隔就会变成一句假话。
        AppendLog("Info", $"TesterPresent 已启动（{UdsSession.KeepAliveInterval.TotalSeconds:0.#} 秒周期）");
        _ = Task.Run(async () =>
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    // 传 ct：断连复位时 StopTesterPresentLoop 只 Cancel/Dispose 不等待，
                    // 若这条请求不响应取消，它会继续持有 UdsClient._requestLock，
                    // 导致 ResetDiagnosticState 拿不到锁、跳过 ISO-TP 复位。
                    // 事务持有期间返回 false：跳过本 tick，不排队。
                    await _udsClient.TrySendTesterPresentAsync(ct, suppressPosResponse: false).ConfigureAwait(false);
                    // 与 UdsSession.StartS3KeepAlive 共用同一个间隔常量。此前这里写死
                    // 2 秒，比 S3（5 秒）保守得多，白白浪费总线带宽。
                    await Task.Delay(UdsSession.KeepAliveInterval, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { /* expected on stop */ }
            catch (Exception ex)
            {
                // v3.8.7 PATCH H3: marshal the post-failure UI mutations
                // back to the captured SyncContext so WPF does not
                // throw on cross-thread CollectionChanged +
                // PropertyChanged. In test context (SyncContext == null),
                // fall through to direct call like ReplayViewModel does.
                if (_syncContext is not null)
                {
                    _syncContext.Post(_ =>
                    {
                        AppendLog("Error", $"TesterPresent 循环出错：{ex.Message}");
                        TesterPresentActive = false;
                    }, null);
                }
                else
                {
                    AppendLog("Error", $"TesterPresent 循环出错：{ex.Message}");
                    TesterPresentActive = false;
                }
            }
        }, ct);
    }

    [RelayCommand(CanExecute = nameof(CanRunSecurityAccess))]
    private async Task SecurityAccessAsync()
    {
        if (_securityBusy) return;
        _securityBusy = true;
        NotifySecurityCommand();
        var generation = ++_securityGeneration;
        _securityCts?.Dispose();
        _securityCts = new CancellationTokenSource();
        var ct = _securityCts.Token;

        try
        {
            var level = SecurityLevel ?? 0x01;
            SecurityLevelRange.ValidateRequestSeedLevel(level);

            // spec 3.6：命令开始时一次性匹配并冻结。先取本地快照，
            // 执行期间操作者再编辑 profile 也不影响本次解锁。
            var resolution = _keyResolver.Resolve(_currentProfile?.Invoke(), level);
            if (!resolution.Ok)
            {
                _logger.LogDebug("SecurityAccess key resolution failed: {Reason}", resolution.Error);
                AppendLog("Warn", resolution.Error!);
                return;
            }

            AppendLog("Info", $"请求 SecurityAccess（等级 0x{level:X2}，来源：刷写 profile 的 Manual key）…");
            await _udsClient.UnlockWithManualKeyAsync(level, resolution.Key!, ct);

            if (generation != _securityGeneration) return;   // 已失效会话：不得回写授权
            SecurityLevel = level;
            GrantedSecurityLevel = level;
            SecurityStateNote = string.Empty;                // 已确认等级，撤下模糊态
            AppendLog("Info", $"SecurityAccess 0x{level:X2} 成功");
        }
        catch (OperationCanceledException)
        {
            AppendLog("Info", "SecurityAccess 已取消");
        }
        catch (UdsSecurityLockedException ex)
        {
            if (generation != _securityGeneration) return;
            AppendLog("Warn",
                $"等级 0x{ex.SecurityLevel:X2} 已锁止，剩余 {(int)Math.Ceiling(ex.RemainingDelay.TotalSeconds)} 秒");
            GrantedSecurityLevel = null;
        }
        catch (ArgumentException ex)
        {
            AppendLog("Warn", ex.Message);
        }
        catch (UdsProtocolException ex)
        {
            if (generation != _securityGeneration) return;
            AppendLog("Error", $"SecurityAccess 响应格式错误：{ex.Message}");
            GrantedSecurityLevel = null;
        }
        catch (UdsNegativeResponseException ex)
        {
            if (generation != _securityGeneration) return;
            AppendLog("Warn", $"SecurityAccess 失败：{UdsDisplayText.NegativeResponseCodeText((byte)ex.ResponseCode)}");
            GrantedSecurityLevel = null;
        }
        catch (Exception ex)
        {
            if (generation != _securityGeneration) return;
            AppendLog("Error", $"SecurityAccess 出错：{ex.Message}");
            GrantedSecurityLevel = null;
        }
        finally
        {
            _securityBusy = false;
            NotifySecurityCommand();
        }
    }

    private bool CanRunSecurityAccess() => !_securityBusy;

    private void NotifySecurityCommand() => SecurityAccessCommand.NotifyCanExecuteChanged();

    /// <summary>生命周期失效：递增代际、取消在途握手（晚到成功不得回写授权）。</summary>
    public void InvalidateSecurityAccess()
    {
        _securityGeneration++;
        try { _securityCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task SetSessionAsync(byte subFunction, string label)
    {
        try
        {
            var isSameSession = subFunction == _currentSessionType;
            var previousWasDefault = _currentSessionType == 0x01;
            // v2.0.6 PATCH Bug-3: no ConfigureAwait(false) — AppendLog writes to
            // the shared ObservableCollection on this continuation path.
            await _udsClient.DiagnosticSessionControlAsync(subFunction);
            CurrentSession = label;
            _currentSessionType = subFunction;
            // 会话切换后，上一会话在途的 0x27 握手不得把成功写进新会话。
            InvalidateSecurityAccess();
            if (subFunction == 0x01)
            {
                // 回到默认会话：ECU 已清除认证（锁止保留），主栈同步清掉。
                _udsClient.Security.Reset();
                GrantedSecurityLevel = null;
                SecurityStateNote = string.Empty;
            }
            else
            {
                // 非默认会话之间切换：ECU 可能保留也可能清除安全等级，
                // 本地不替它下结论——UI 清空已授予等级，但明确提示需重新确认。
                GrantedSecurityLevel = null;
                if (!isSameSession)
                {
                    if (previousWasDefault)
                    {
                        // 离开默认会话时本就没有认证，不存在模糊态。
                        SecurityStateNote = string.Empty;
                    }
                    else
                    {
                        SecurityStateNote = "未验证，需重新确认";
                        AppendLog("Info", "已切换会话：安全等级需重新确认");
                    }
                }
                // 重复请求同一会话：ECU 状态没有可观察的变化，保留现有备注。
            }
            // 成功路径的末尾通知编排层：换会话后旧上下文里的在途 DTC 操作必须作废，
            // 已显示的数据仍保留（spec 3.5）。
            SessionChanged?.Invoke();
            AppendLog("Info", $"会话 → {label}");
        }
        catch (Exception ex)
        {
            AppendLog("Error", $"切换会话 {label} 失败：{ex.Message}");
        }
    }

    private void AppendLog(string level, string message)
        => _log?.Add(new UdsLogLine($"{DateTime.Now:HH:mm:ss.fff}", level, message));

    /// <summary>
    /// 停掉保活循环（cancel + dispose + 复位标志）。幂等：没在跑时调用是安全的，
    /// 只是什么都不做——TesterPresentActive 本来就已经是 false。
    /// <para>
    /// <c>internal</c>：全局测量的 TesterPresent 参与者（batch 3）需要从
    /// <c>MeasurementParticipantFactory</c> 调用它。方法体不对外公开是刻意的——
    /// 外部只该通过全局 Stop 停保活，不该绕开协调器单点开关。
    /// </para>
    /// </summary>
    internal void StopTesterPresentLoop()
    {
        _testerPresentCts?.Cancel();
        _testerPresentCts?.Dispose();
        _testerPresentCts = null;
        TesterPresentActive = false;
    }

    /// <summary>
    /// 保活被全局 Stop 停掉后，会话/安全等级的展示不再可信。
    /// <para>
    /// ECU 在 S3 超时后会自己回到默认会话。界面继续宣称「扩展会话 / 已解锁」，
    /// 用户之后的写操作会被 ECU 拒绝而 UI 没有任何解释（总 spec §6.3）。
    /// </para>
    /// <para>
    /// <b>只复位展示，不动 UdsClient</b>——与 <see cref="ResetForConnectionChange"/> 的区别：
    /// 后者是「换了 ECU」，要连客户端状态一起重置；这里 ECU 还在，只是保活停了。
    /// </para>
    /// </summary>
    internal void InvalidateSessionDisplayAfterKeepAliveStopped()
    {
        CurrentSession = UdsDisplayText.Session(0x01);
        _currentSessionType = 0x01;
        InvalidateSecurityAccess();
    }

    /// <summary>
    /// P1 防事故：刷写开始，立刻停保活循环。
    /// <para>
    /// TesterPresent 按 <c>UdsSession.KeepAliveInterval</c> 周期往诊断 CAN-ID 发
    /// <c>3E 00</c>，刷写用的是编程会话——
    /// 两者抢同一个 ECU，轻则刷写失败重则 ECU 停在半截。禁用按钮管不住已经在跑的循环，
    /// 所以这里必须真停。
    /// </para>
    /// <para>
    /// **刻意不自动恢复**：刷写收尾常跟着 ECU 复位/擦除后处理，这时注入 3E 会打断收尾。
    /// 宁可让用户刷完再明确点一次，也不替他做这个决定。
    /// </para>
    /// </summary>
    public void SuspendForFlash()
    {
        // 刷写走副栈，会把 ECU 切到编程会话 → 诊断侧已授予的安全等级失效。
        InvalidateSecurityAccess();
        GrantedSecurityLevel = null;
        // 副栈刷写会改 ECU 的会话/安全状态：主栈不得继续宣称已授权。
        _udsClient.Security.Reset();
        if (!TesterPresentActive) return;
        StopTesterPresentLoop();
        AppendLog("Warn", "TesterPresent 已因刷写暂停（刷写结束后不会自动恢复，需要时请重新开启）");
    }

    /// <summary>
    /// Window-level halt (v3.49.x PATCH plan T2): called by
    /// <c>AppShell.DomainStopForClose</c> when the last UDS view closes. Stops the
    /// TesterPresent background loop (cancel its CTS) and flips
    /// <see cref="TesterPresentActive"/> to false so the bound checkbox reflects
    /// the true state. <b>Non-terminating</b> — unlike a one-shot
    /// <see cref="IDisposable"/>, this leaves the VM reusable: <see cref="SessionPanelViewModel"/>
    /// is a DI singleton (<c>AppHostBuilder.cs:261</c>) shared across window open/close
    /// cycles, so a close must leave it ready to re-arm the loop for the next window
    /// instance that binds it.
    /// </summary>
    /// <summary>
    /// 通道断开/重连时的整体复位。
    /// <para>
    /// 顺序有意为之：先停保活循环——否则复位后它还会继续向旧 ECU 发 <c>3E 00</c>；
    /// 再让 <see cref="UdsClient.ResetDiagnosticState"/> 原子复位会话/时序/ISO-TP/
    /// 在途请求；最后把本 VM 自己的展示状态（当前会话文案、已授予安全等级）拉回基线。
    /// </para>
    /// <para>
    /// <b>不要在这里自己拼 <c>Session.Reset()</c> + <c>Transport.Reset()</c>：</b>
    /// 真正生效的超时在 <c>UdsClient._timer</c>，而 <c>UdsSession</c> 不持有它。
    /// 分开调用会造出「面板显示默认、实际仍用上一台 ECU 的协商值」——比不复位更糟，
    /// 因为界面在说谎。
    /// </para>
    /// </summary>
    public void ResetForConnectionChange()
    {
        if (TesterPresentActive)
            StopTesterPresentLoop();

        // 在途的 0x27 握手必须失效：旧 ECU 的 seed 对不上新连接，
        // 晚到的成功更不能写成「已解锁」。
        InvalidateSecurityAccess();

        _udsClient.ResetDiagnosticState();

        CurrentSession = UdsDisplayText.Session(0x01);
        _currentSessionType = 0x01;
        // 通道断开后 ECU 侧状态不可知，安全等级按「未解锁」处理：
        // 错报已解锁会误导后续写操作，错报未解锁只是让用户多点一次解锁。
        GrantedSecurityLevel = null;
        // 旧的「需重新确认」属于上一台 ECU，不能挂到新连接上。
        SecurityStateNote = string.Empty;
    }

    public void StopForWindowClose()
    {
        // 关窗时在途的 0x27 握手必须失效：晚到成功不得在窗口已关闭后
        // 把「已解锁」写回共享单例的徽章状态。
        InvalidateSecurityAccess();

        // Reset the public flag BEFORE cancelling the CTS so observers see
        // TesterPresentActive flip to false before the background loop
        // observes cancellation. Without this, callers that read the flag
        // after stop would see a stale "running" state.
        TesterPresentActive = false;
        _testerPresentCts?.Cancel();
        _testerPresentCts?.Dispose();
        _testerPresentCts = null;
    }

    public void Dispose() => StopForWindowClose();
}

