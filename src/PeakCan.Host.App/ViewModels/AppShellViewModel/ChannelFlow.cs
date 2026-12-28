using System.Collections.Specialized;
using System.Globalization;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core;
using PeakCan.Host.Infrastructure.Channel;
using PeakCan.Host.Infrastructure.Statistics;
using PeakCan.Host.Core;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class AppShellViewModel
{
    // Flow A: Channel lifecycle (v3.16.9.4 PATCH + earlier).
    // Methods moved verbatim from AppShellViewModel.cs.
    //
    // P2-1 真拆类（2026-09-06）: connect/disconnect 循环 + 六个连接日志
    // （LogConnectOk/LogConnectFailed/LogConnectThrew/LogUnregisterFailed/
    // LogDisconnectOk/LogDisconnectThrew）移交 ChannelConnectionCoordinator
    //（Services/ChannelConnectionCoordinator.cs，同文本重声明）；本 partial
    // 保留探测/枚举、_isConnecting 守卫、UI 文本映射与 OnReadLoopError 处理器。
    //
    // Cross-flow callers (stay as plain calls via partial-class visibility):
    //   - ConnectAsync -> OnReadLoopError (intra-flow, passed to coordinator as sink)
    //   - ConnectAsync -> LogProbeOk/LogProbeThrew (Flow D)
    //   - OnReadLoopError -> LogReadLoopError (the 11th helper, lives here with its caller)
    //
    // Required usings: Microsoft.Extensions.Logging, PeakCan.HIL.Core (BaudRate, ChannelInfo),
    // PeakCan.Host.Infrastructure.Statistics (BaudRateMap), PeakCan.Host.Core (DefaultHandle 等)

    /// <summary>
    /// IsFd 属性变更回调：当前速率仍属于新模式时保留；不兼容时才切换到
    /// 该模式的默认值。这样程序化回填「500K + Classic」不会被模式回调覆盖成 1M。
    /// CommunityToolkit.Mvvm 源生成器会将此方法注册到 IsFd 的 setter 中。
    /// </summary>
    partial void OnIsFdChanged(bool value)
    {
        var available = value ? FdBaudRates : ClassicBaudRates;
        if (available.Contains(SelectedBaudRate)) return;
        SelectedBaudRate = value ? BaudRate.CanFd1Mbps : BaudRate.Can1Mbps;
    }

    /// <summary>
    /// v1.5.0 MINOR: persist <c>SelectedChannel.Handle</c> to
    /// <c>Channel:SelectedHandle</c> in <see cref="IConfiguration"/> so the
    /// next process restart can restore the previously-selected channel
    /// after EnumerateChannels populates <see cref="AvailableChannels"/>.
    /// Handle format is uppercase hex without 0x prefix (matches PEAK
    /// convention: 0x51 → "51"). A null SelectedChannel clears the key.
    /// <para>
    /// v1.5.0 review fix: when <see cref="EnumerateChannels"/> auto-selects
    /// a fallback (the persisted handle did not match any enumerated channel),
    /// <see cref="_suppressNextPersist"/> is set so this write is skipped,
    /// preserving the user's original persisted value across the hardware
    /// mismatch. Any subsequent user-driven selection always persists.
    /// </para>
    /// </summary>
    partial void OnSelectedChannelChanged(ChannelInfo? value)
    {
        if (_suppressNextPersist)
        {
            // Consume the flag for this single auto-select event; the very
            // next user-driven change will persist normally.
            _suppressNextPersist = false;
            return;
        }
        _configuration["Channel:SelectedHandle"] = value?.Handle.ToString("X2");
    }

    [RelayCommand(CanExecute = nameof(CanEnumerateChannels))]
    private void EnumerateChannels()
    {
        // v0.4.0: if IChannelEnumerator is available, probe all channels;
        // otherwise fall back to the single-channel IChannelProbe path.
        if (_channelEnumerator is not null)
        {
            var channels = _channelEnumerator.Enumerate();
            AvailableChannels = channels;
            if (channels.Count > 0)
            {
                // v1.5.0 MINOR: if the user previously selected a different
                // channel and that channel is still present in the
                // enumerated list, restore it. Otherwise fall back to the
                // v0.4.0 default (channels[0]).
                var persisted = _persistedHandleOnStartup;
                _persistedHandleOnStartup = null; // consume once
                var match = persisted.HasValue
                    ? channels.FirstOrDefault(c => c.Handle == persisted.Value)
                    : null;
                // v1.5.0 review fix: when the persisted handle did not
                // match any enumerated channel (e.g. "99" but only 0x51/0x52
                // present), the auto-select below would otherwise trigger
                // OnSelectedChannelChanged and overwrite the user's persisted
                // "99" with "51". Suppress that one write so the user's
                // original intent survives across hardware changes.
                if (persisted.HasValue && match is null)
                {
                    _suppressNextPersist = true;
                }
                SelectedChannel = match ?? channels[0];
                ChannelList = $"{SelectedChannel.Name} ({SelectedBaudRate.Name})";
                StatusMessage = $"检测到 {channels.Count} 个通道";
                LogProbeOk(_logger, SelectedChannel.Handle);
            }
            else
            {
                SelectedChannel = null;
                var diagnostic = _channelEnumerator.LastDiagnostic;
                ChannelList = "未检测到 CAN 硬件";
                StatusMessage = diagnostic is null
                    ? "未找到通道：请检查设备连接、驱动安装与 32 位运行环境"
                    : $"未找到通道：{diagnostic}";
                LogProbeThrew(_logger, DefaultHandle,
                    new InvalidOperationException(diagnostic ?? "No channels found"));
            }
        }
        else
        {
            // Legacy single-channel path (tests without IChannelEnumerator).
            var result = _channelProbe.Probe(DefaultHandle);
            if (result.Ok)
            {
                ChannelList = $"USB1 ({SelectedBaudRate.Name})";
                // review 2026-08-29 P2: 探测成功即认领 ChannelInfo，连接资格的真源统一为
                // SelectedChannel（多通道路径相同），取代 CanConnect 对 ChannelList 文案的
                // "USB1" 字符串哨兵。v1.5.0 持久化语义不变（真实选中句柄落盘）。
                SelectedChannel = new ChannelInfo(DefaultHandle, "USB1");
                StatusMessage = result.Message;
                LogProbeOk(_logger, DefaultHandle);
            }
            else
            {
                ChannelList = $"未检测到 PEAK 硬件: {result.Message}";
                StatusMessage = result.Message;
                LogProbeThrew(_logger, DefaultHandle,
                    new InvalidOperationException(result.Message));
            }
        }
    }

    private bool CanEnumerateChannels() => !IsConnected;

    // v0.4.0: CanConnect requires a probed channel. review 2026-08-29 P2:
    // the legacy "USB1 ..." string sentinel on ChannelList is gone — the
    // legacy probe-success path now claims SelectedChannel, the same source
    // of truth the multi-channel path uses, so failure/default status texts
    // can never re-enable Connect.
    private bool CanConnect() => !IsConnected && !_isConnecting && SelectedChannel is not null;

    /// <summary>
    /// review 2026-08-29 P2: Connect 多路循环进行中 IsConnected 会随首个成功槽位翻
    /// true，从而放行 Disconnect 并发清空 ChannelConnections——Connect 收尾又把
    /// SendService/"已连接 N 路" 写回，用户点了断开却以连接态收场。进行中双向互斥。
    /// </summary>
    private bool _isConnecting;

    /// <summary>最近一次连接失败的用户可读原因；连接成功时清空。</summary>
    private string? _lastConnectFailure;

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        _isConnecting = true;
        NotifyConnectionStateChanged();
        try
        {
            await ConnectCoreAsync().ConfigureAwait(true);
        }
        finally
        {
            _isConnecting = false;
            NotifyConnectionStateChanged();
        }
    }

    private async Task ConnectCoreAsync()
    {
        // Task 3 (phase 2 A-3): best-effort multi-channel connect. Walk the
        // pending configs (from IConnectSettingsSink.ApplyConnections); each
        // group connects independently — a failure marks that slot red and
        // continues, never blocking the rest. The legacy single-group path
        // (DIM default → 1-element list) is behaviorally equivalent to the
        // pre-T3 single-channel connect.
        // P2-1 真拆类（2026-09-06）：连接循环本体移交
        // ChannelConnectionCoordinator.ConnectAllAsync；本方法保留 UI 文本映射
        //（开始文本 + 结束聚合文本，最终文本行为与拆分前逐字一致）。
        var configs = _pendingConfigs;
        // 零回归兜底：旧单通道路径（工具栏直接 Connect，未走 ApplyConnections）→
        // _pendingConfigs 空。回落到用 SelectedChannel（或 DefaultHandle 当未 probe）
        // 构造单元素列表，行为等价旧 ConnectAsync（连 SelectedChannel + BaudRate + IsFd；
        // SelectedChannel null 时旧码用 DefaultHandle，这里同样）。
        if (configs.Count == 0)
        {
            var legacyCh = SelectedChannel ?? new ChannelInfo(DefaultHandle, "USB1");
            configs = new[] { new ConnectionConfig(legacyCh, SelectedBaudRate, IsFd) };
        }
        ConnectionState = "连接中...";
        StatusMessage = configs.Count > 1
            ? $"正在连接 {configs.Count} 路 CAN..."
            : $"正在连接 {SelectedChannel?.Name ?? "USB1"} ({SelectedBaudRate.Name})";

        var result = await _coordinator.ConnectAllAsync(configs).ConfigureAwait(true);

        // 结束聚合文本（与拆分前等价）：
        //   count>0 → StatusMessage="已连接 N 路"（覆盖 per-slot 失败文本）；
        //   count==0 且有失败槽 → 保留最后一个失败槽的诊断文本；
        //   count==0 且无失败槽（全 null 组）→ 不覆盖"正在连接..."。
        var count = result.ConnectedCount;
        _lastConnectFailure = count > 0
            ? null
            : result.LastFailureText ?? "没有可连接的通道。";
        ConnectionState = count > 0 ? $"已连接 {count} 路" : "已断开";
        if (count > 0)
            StatusMessage = $"已连接 {count} 路";
        else if (result.LastFailureText is not null)
            StatusMessage = result.LastFailureText;
        NotifyConnectionStateChanged();
        // 2b：连接成功起新会话，sourceId 因此与连接同生命周期。
        // 必须在 PublishConnectedChannels 之后：实时来源版本记录的是新快照 epoch，
        // 否则注册表会在下一次连接快照变化时把刚发布的来源判成旧 epoch 失效。
        UpdateEvidenceSession(count > 0);
    }

    /// <summary>
    /// Task 3 (C6 ruling): IsConnected is now a computed property (no
    /// [ObservableProperty] setter), so the Connect/Disconnect CanExecute
    /// chain the old source-gen property carried must be refreshed manually
    /// whenever ChannelConnections changes. Called at the end of Connect/
    /// Disconnect (and now also from per-slot StateChanged via H1 fix).
    /// Cheap (4 notifications).
    /// P1-2（2026-09-06）: 本方法是连接状态变化的统一入口，在此一并向
    /// <see cref="IConnectedChannelsSource"/> publish 快照（HilViewModel 消费）。
    /// P2-1 真拆类（2026-09-06）: per-slot StateChanged 经 coordinator 的
    /// ConnectionsChanged 事件汇入本方法（行订阅内置，不再手动挂退）。
    /// </summary>
    private void NotifyConnectionStateChanged()
    {
        if (!IsConnected) _lastStopReport = null;
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(IsDisconnected));
        ConnectCommand.NotifyCanExecuteChanged();
        DisconnectCommand.NotifyCanExecuteChanged();
        // 全局 Start 的可用性依赖 IsConnected（未连接时没有采集源，置灰）。
        RefreshMeasurementCommandState();
        PublishConnectedChannels();
        if (!IsConnected)
        {
            // 逐槽断开（不经过整次 DisconnectAsync）导致全部通道归零时，
            // 也要结束证据会话，避免旧 sourceId 带着已失效版本继续发布新证据。
            UpdateEvidenceSession(false);
        }

        // 缺口 3：连接/断开后刷新 SecOC 状态（断开即状态可能失效）。
        RefreshSecOcStatus();
    }

    /// <summary>
    /// P1-2（2026-09-06）: 计算当前已连接通道快照并发布到
    /// <see cref="IConnectedChannelsSource"/>（HilViewModel 读 .Current）。
    /// source 为 null（测试构造点未传）时 no-op。
    /// 线程约束：本方法枚举 ChannelConnections（UI 线程所有）——当前所有
    /// NotifyConnectionStateChanged 调用点都在 UI 线程；若未来出现后台
    /// StateChanged 发布者，必须先封送到 UI 线程再触发本路径。
    /// </summary>
    private void PublishConnectedChannels()
    {
        if (_connectedChannelsSource is null) return;
        _connectedChannelsSource.Publish(ChannelConnections
            .Where(c => c.State == "已连接")
            .Select(c => new HilViewModel.ConnectedChannel(c.Channel.Id.Handle, c.BaudRate, c.IsFd, c.Name, c.Channel))
            .ToList());
    }

    [RelayCommand(CanExecute = nameof(CanDisconnect))]
    private async Task DisconnectAsync()
    {
        // Task 3 (phase 2 A-3): disconnect every connected channel, unregister
        // each from the router, unsubscribe read-loop errors, then clear the
        // collection. Per-channel failures are swallowed (best-effort) so one
        // dead channel does not leave the rest connected. Method name kept as
        // DisconnectAsync so the generated DisconnectCommand binding is stable.
        // P2-1 真拆类（2026-09-06）：循环本体移交 coordinator.DisconnectAllAsync；
        // 本方法保留守卫 + UI 文本。
        if (!IsConnected) return;
        if (_isConnecting) return; // review 2026-08-29 P2: 连接进行中不接受断开（CanExecute 兜底）
        // P1 防事故：刷写/录制进行中，断开会把在跑的任务打断——必须先让用户明确点头。
        if (!await ConfirmDisconnectWhileBusyAsync().ConfigureAwait(true)) return;
        // spec 3.7：先失效代际并取消在途操作，再拆连——否则拆连窗口内的响应仍属有效代际。
        // 必须放在下面「弹窗期间已断开」的复核**之前**：那条早退路径同样是一次上下文失效，
        // 不能因为通道已被别人断开就跳过失效（否则晚到的 DTC/0x27 结果照常写回）。
        _udsViewModel.Dtc.InvalidateForConnectionChange();
        _udsViewModel.Session.InvalidateSecurityAccess();
        // 弹窗期间状态可能已被改掉（MessageBox 只禁用 owner 窗口，UDS 窗口仍可操作），
        // 恢复后必须复核一次再往下走。用户刚刚明确点了「是」，不能一声不响地什么都不做。
        if (!IsConnected)
        {
            // 没有拆连要做，但旧 ECU 的授权已不成立：徽章仍按「未解锁」复位，
            // 否则界面会继续宣称上一台 ECU 已解锁。
            _udsViewModel.Session.ResetForConnectionChange();
            StatusMessage = "连接已断开";
            // 工具栏的常驻标签（AppShell.xaml 绑 ConnectionState）也要跟上，
            // 否则状态栏说断开、旁边还写着「已连接 N 路」。
            ConnectionState = "已断开";
            return;
        }
        StatusMessage = "正在断开所有通道";
        ConnectionState = "断开中...";
        await _coordinator.DisconnectAllAsync().ConfigureAwait(true);
        // 通道断开后 ECU 侧状态不可知：安全等级按"未解锁"处理
        //（状态栏徽章常驻可见，错报"已解锁"会误导后续写操作）。
        _udsViewModel.Session.ResetForConnectionChange();
        // 2b：断开结束会话，旧 sourceId 的全部证据因此进 unresolved。
        UpdateEvidenceSession(false);
        ConnectionState = "已断开";
        StatusMessage = "已断开";
        NotifyConnectionStateChanged();
    }

    private bool CanDisconnect() => IsConnected && !_isConnecting;

    /// <summary>
    /// P1 防事故：断开前的危险任务确认。刷写中断开会把 ECU 留在编程会话
    /// （擦写过程中断甚至可能让 ECU 起不来）；录制中断开会让正在写的文件停在半截。
    /// <para>
    /// 没有危险任务时**直接放行**，不弹窗——每次断开都弹一次确认，用户很快就会
    /// 条件反射地点「是」，反而比不弹更危险。
    /// </para>
    /// </summary>
    /// <returns><c>true</c> = 可以继续断开。</returns>
    private async Task<bool> ConfirmDisconnectWhileBusyAsync()
    {
        var flashing = _udsViewModel.Flash.IsFlashing;
        // 读 service 真值：IsRecording 属性来自 200ms 轮询，刚点「开始」就断开会有盲区。
        var recording = _recordingPanel.IsRecordingNow;
        if (!flashing && !recording) return true;

        var risks = new List<string>(2);
        if (flashing)
            risks.Add("• 正在刷写：断开会让刷写中途失败，ECU 可能停留在编程会话，严重时无法启动。");
        if (recording)
            risks.Add("• 正在录制：断开后录制文件仍保持打开，但不再写入新帧。");

        var result = await _messageBoxPrompt.ShowAsync(
            "确认断开",
            "当前有进行中的任务：\n\n" + string.Join("\n", risks) + "\n\n仍要断开吗？",
            ActiveOwnerWindow()).ConfigureAwait(true);

        if (result != MessageBoxResult.Yes)
        {
            StatusMessage = "已取消断开";
            return false;
        }

        // 复核：模态框只锁住 owner 窗口，UDS 窗口这时仍可操作——用户完全可能在
        // 弹窗期间点了「开始刷写」。确认过的风险继续放行（他知道），**新出现**的
        // 风险必须重新确认，否则这一屏确认就白点了。
        var flashingNow = _udsViewModel.Flash.IsFlashing;
        var recordingNow = _recordingPanel.IsRecordingNow;
        if ((flashingNow && !flashing) || (recordingNow && !recording))
        {
            StatusMessage = "状态已变化，已取消断开，请再确认一次";
            return false;
        }
        return true;
    }

    /// <summary>
    /// 确认框的 owner：优先当前活动窗口（例如从连接设置弹窗触发重连时，
    /// owner 应是被模态化的那个弹窗），否则回落到主窗口。
    /// </summary>
    private static Window? ActiveOwnerWindow()
    {
        var windows = Application.Current?.Windows;
        if (windows is null) return null;
        foreach (Window w in windows)
        {
            if (w.IsActive) return w;
        }
        return Application.Current?.MainWindow;
    }

    /// <summary>
    /// v3.16.9.4 PATCH: handler for <see cref="ICanChannel.ReadLoopError"/>.
    /// Fires on the SDK read thread; we marshal to the UI thread by setting
    /// <see cref="StatusMessage"/> via the [ObservableProperty] source-gen
    /// setter (which raises PropertyChanged on the captured sync context —
    /// or directly if no sync context).
    /// <para>
    /// The handler does NOT auto-disconnect — bus-off is often transient
    /// (PCANBasic automatically re-enters ERROR_ACTIVE after the bus
    /// recovers). Surfacing the error gives the operator the information
    /// to decide; the read loop's existing MaxConsecutiveReadFailures=100
    /// give-up mechanism handles the genuinely-dead-bus case.
    /// </para>
    /// </summary>
    private void OnReadLoopError(ReadLoopError err)
    {
        var msg = err.Kind switch
        {
            ReadLoopErrorKind.ClassicReadException =>
                $"Read loop error (classic): {err.Exception?.Message ?? "(no exception)"} — bus may be off",
            ReadLoopErrorKind.FdReadException =>
                $"Read loop error (FD): {err.Exception?.Message ?? "(no exception)"} — driver may be unloaded",
            ReadLoopErrorKind.LoopGivingUp =>
                $"Read loop abandoned after 100 failures — call Disconnect + Connect to recover",
            ReadLoopErrorKind.BusError =>
                $"总线错误：{err.Exception?.Message ?? "总线异常"} — 发送失败（无节点应答时请检查接线/波特率；恢复需断开后重连）",
            _ => $"Read loop error: kind={err.Kind}",
        };
        // Mark StatusMessage as the error message; the toolbar binding picks
        // it up. (YAGNI for a separate red-color binding — the StatusMessage
        // already conveys the error and the operator can correlate with the
        // "connected but no frames" symptom.)
        StatusMessage = msg;
        // 总线错误不代表读循环坏了：连接仍有效，等用户断开重连恢复；
        // 不要用它把工具栏的连接状态文案改乱。
        if (err.Kind != ReadLoopErrorKind.BusError)
            ConnectionState = $"Connected (read loop degraded: {err.Kind})";
        LogReadLoopError(_logger, err.Handle, err.Kind.ToString(), err.Exception);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Read loop error surfaced to UI: handle=0x{Handle:X2} kind={Kind}")]
    private static partial void LogReadLoopError(ILogger logger, ushort handle, string kind, Exception? ex);
}
