using PeakCan.Host.App.Services.Scripting;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Bench;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.App.ViewModels.Xcp;
using PeakCan.Host.Infrastructure.Channel;

namespace PeakCan.Host.App.Services.Measurement;

/// <summary>构造参与者所需的依赖（全部是既有 DI 单例）。</summary>
internal sealed record MeasurementParticipantDependencies(
    ChannelRouter Router,
    RecordService Record,
    RecordViewModel RecordVm,
    XcpAcquisitionPanelViewModel XcpAcquisition,
    ReplayViewModel ReplayVm,
    BenchPanelViewModel Bench,
    TransmitViewModel Transmit,
    ScriptEngine ScriptEngine,
    ScriptViewModel ScriptVm,
    HilViewModel Hil,
    SessionPanelViewModel Session,
    FlashPanelViewModel Flash,
    // 当前是否有已连接的通道。CAN 采集参与者的「是否在采集」要看它——
    // 门默认开但一根线都没连时，帧根本不会到，不能宣称「采集中」。
    // 可选（默认恒 true）是为了让既有测试与未接线场景零回归。
    Func<bool>? HasConnectedChannel = null);

/// <summary>
/// 参与者清单的唯一来源。
/// <para>
/// 清单集中在一处，是为了让「漏掉一个领域」这件事有一个可以被测试钉住的地方——
/// 散在 DI 注册代码里的话，少写一行不会有任何信号。
/// </para>
/// <para>
/// <b>层号不是可有可无的排序偏好</b>：写类必须先于回放停（否则停采集后还有写请求在总线上），
/// 记录必须最后停（否则文件尾部异常）。具体层号见各条注释与总 spec §6.3。
/// </para>
/// </summary>
internal static class MeasurementParticipantFactory
{
    public static IReadOnlyList<IMeasurementParticipant> Build(MeasurementParticipantDependencies d)
        => Build(d, moduleTasks: null, services: null);

    public static IReadOnlyList<IMeasurementParticipant> Build(
        MeasurementParticipantDependencies deps,
        IEnumerable<MeasurementTaskDescriptor>? moduleTasks,
        IServiceProvider? services)
    {
        ArgumentNullException.ThrowIfNull(deps);
        var legacy = BuildLegacy(deps);
        if (moduleTasks is null || services is null) return legacy;

        var tasks = moduleTasks.ToList();
        var declaredIds = tasks
            .Select(task => task.TaskId)
            .ToHashSet(StringComparer.Ordinal);
        // 迁移期模块接管自己的任务：被模块声明的 id 不再由 legacy 重复产出，
        // 其余任务继续由 legacy 兜底；模块内部重复仍由 Merge 抛错。
        var baseParticipants = legacy
            .Where(participant => !declaredIds.Contains(participant.ParticipantId))
            .ToList();
        return Merge(baseParticipants, tasks, services);
    }

    public static IReadOnlyList<IMeasurementParticipant> Merge(
        IReadOnlyList<IMeasurementParticipant> existing,
        IEnumerable<MeasurementTaskDescriptor> moduleTasks,
        IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(moduleTasks);
        ArgumentNullException.ThrowIfNull(services);

        var list = existing.ToList();
        var ids = new HashSet<string>(list.Select(p => p.ParticipantId), StringComparer.Ordinal);
        foreach (var task in moduleTasks)
        {
            var participant = task.Create(services);
            if (!string.Equals(participant.ParticipantId, task.TaskId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"measurement task id mismatch: declared {task.TaskId}, created {participant.ParticipantId}");
            }

            if (!ids.Add(participant.ParticipantId))
                throw new InvalidOperationException($"duplicate measurement task id: {task.TaskId}");
            list.Add(participant);
        }

        return list;
    }

    internal static IMeasurementParticipant CreateScriptParticipant(
        ScriptEngine scriptEngine,
        ScriptViewModel scriptVm)
        // 第 7 批：脚本/HIL 的 Stop 是异步请求。等待真实执行任务收尾（有界），
        // 超时交给 recheckActiveAfterStop 报 PartiallyStopped，不得立即谎报已停止。
        => new MeasurementParticipant(
            "script", "脚本", stopOrder: 1,
            isActive: () => scriptEngine.IsRunning,
            stop: async _ =>
            {
                scriptVm.RequestStop();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await scriptEngine.WaitForCompletionAsync(timeout.Token); }
                catch (OperationCanceledException) { /* 超时：由活动真值复核报部分停止 */ }
            },
            stateSource: scriptVm, recheckActiveAfterStop: true,
            activePropertyNames: [nameof(ScriptViewModel.IsRunning)]);

    internal static IMeasurementParticipant CreateUdsTesterPresentParticipant(
        SessionPanelViewModel session)
        => new MeasurementParticipant(
            "uds.testerpresent", "TesterPresent 保活", stopOrder: 1,
            isActive: () => session.TesterPresentActive,
            stop: _ =>
            {
                session.StopTesterPresentLoop();
                // 保活停了，ECU 会在 S3 超时后回默认会话——继续显示「扩展会话/已解锁」
                // 会让用户以为还能写，实际会被 ECU 拒绝且 UI 不解释（§6.3）。
                session.InvalidateSessionDisplayAfterKeepAliveStopped();
                return Task.CompletedTask;
            },
            // §6.3：停 TesterPresent 必须提示 ECU 可能退出非默认会话。
            stopConfirmation: "停止保活后 ECU 可能退出非默认会话",
            stateSource: session, activePropertyNames: [nameof(SessionPanelViewModel.TesterPresentActive)]);

    internal static IMeasurementParticipant CreateUdsFlashParticipant(FlashPanelViewModel flash)
        // 刷写：总 spec §6.3「提示用户并调用现有安全停止流程」。
        // 不是 CanStop=false——那与原文相反。
        // StopCommand 由 [RelayCommand] 生成，属性为 public（方法体 private 不影响命令可达）。
        => new MeasurementParticipant(
            "uds.flash", "刷写", stopOrder: 1,
            isActive: () => flash.IsFlashing,
            stop: _ => { flash.StopCommand.Execute(null); return Task.CompletedTask; },
            stopConfirmation: "刷写进行中，将调用现有安全停止流程",
            stateSource: flash, activePropertyNames: [nameof(FlashPanelViewModel.IsFlashing)]);

    internal static IMeasurementParticipant CreateReplayParticipant(ReplayViewModel replayVm)
        // ---- 层 2：回放（也写总线）。用 Pause 保留游标，不归零（§6.3 原文）。----
        // 必须经 VM 路由：工作区恢复会 CommitStaged 换掉 live IReplayService，
        // 直接捕获 DI 单例会停止/暂停旧服务，新服务仍在播放。
        => new MeasurementParticipant(
            "replay", "回放", stopOrder: 2,
            isActive: () => replayVm.IsPlaying || replayVm.IsBusOutputActive || replayVm.IsOutputDraining,
            stop: _ => { replayVm.PauseForWorkspaceStop(); return Task.CompletedTask; },
            stateSource: replayVm, activePropertyNames: [nameof(ReplayViewModel.IsPlaying),
                nameof(ReplayViewModel.IsBusOutputActive), nameof(ReplayViewModel.IsOutputDraining)]);

    private static IReadOnlyList<IMeasurementParticipant> BuildLegacy(
        MeasurementParticipantDependencies d)
    {
        return
        [
            // ---- 层 1：写类。先停写，避免停采集后还有写请求在总线上。----
            // 统一发送：一次性与周期共用同一执行器，IsBusy 覆盖两者。
            // Stop 必须等执行器收尾（定时器已 Dispose、在途帧写完），
            // 不能只翻 IsRunning——否则全局 Stop 会谎报已停。
            new MeasurementParticipant(
                "send.transmit", "发送", stopOrder: 1,
                isActive: () => d.Transmit.IsBusy,
                stop: ct => d.Transmit.StopAllAndWaitAsync(ct),
                stateSource: d.Transmit,
                recheckActiveAfterStop: true,
                activePropertyNames:
                [
                    nameof(TransmitViewModel.IsRunning),
                    nameof(TransmitViewModel.IsCyclicRunning),
                ]),

            new MeasurementParticipant(
                "bench.cyclic", "台架周期发送", stopOrder: 1,
                isActive: () => d.Bench.IsRunning,
                stop: _ => d.Bench.StopAllGroupsAsync(),
                stateSource: d.Bench, activePropertyNames: [nameof(BenchPanelViewModel.IsRunning)]),

            CreateScriptParticipant(d.ScriptEngine, d.ScriptVm),

            new MeasurementParticipant(
                "hil.run", "HIL 运行", stopOrder: 1,
                isActive: () => d.Hil.IsRunning,
                stop: async ct =>
                {
                    d.Hil.StopCommand.Execute(null);
                    if (d.Hil.RunCommand.ExecutionTask is { } task)
                    {
                        try { await task.WaitAsync(TimeSpan.FromSeconds(5), ct); }
                        catch (TimeoutException) { /* 超时：部分停止 */ }
                    }
                },
                stateSource: d.Hil, recheckActiveAfterStop: true,
                activePropertyNames: [nameof(HilViewModel.IsRunning)]),

            // HIL 试运行：StopCommand 只 cancel _runCts（正式运行），对试运行无效——
            // 试运行用的是 AsyncRelayCommand 自己的 CancellationToken。
            // 必须走 TrialRunEnvironmentCommand.Cancel()，否则按 Stop 后试运行继续跑，
            // 而汇总报「已停止」。
            new MeasurementParticipant(
                "hil.trial", "HIL 试运行", stopOrder: 1,
                isActive: () => d.Hil.IsTrialing,
                stop: async ct =>
                {
                    d.Hil.TrialRunEnvironmentCommand.Cancel();
                    if (d.Hil.TrialRunEnvironmentCommand.ExecutionTask is { } task)
                    {
                        try { await task.WaitAsync(TimeSpan.FromSeconds(5), ct); }
                        catch (TimeoutException) { /* 超时：部分停止 */ }
                    }
                },
                stateSource: d.Hil, recheckActiveAfterStop: true,
                activePropertyNames: [nameof(HilViewModel.IsTrialing)]),

            CreateUdsTesterPresentParticipant(d.Session),
            CreateUdsFlashParticipant(d.Flash),
            CreateReplayParticipant(d.ReplayVm),

            // ---- 层 3：XCP 采集。它内部已实现「先停记录再停采集」，协调器不得代劳。----
            new MeasurementParticipant(
                "xcp.acquisition", "XCP 采集", stopOrder: 3,
                isActive: () => d.XcpAcquisition.IsAcquiring,
                stop: _ => d.XcpAcquisition.StopAsync(),
                start: async _ =>
                {
                    // 已在采集：no-op（§11.7 已 active 的参与者不重复启动）。
                    // 不短路的话 StartAsync 会返回 false（「运行中禁止重 Start」），
                    // 被当成启动失败——用户只是想启动已武装的记录，却看到「XCP 失败」。
                    if (d.XcpAcquisition.IsAcquiring) return null;

                    // §6.2 原文：「XCP 采集启动包含既有 CONNECT/DAQ 配置等协议下发，
                    // 属于本条款明确允许的测量准备」。所以参与全局 Start。
                    var ok = await d.XcpAcquisition.StartAsync().ConfigureAwait(true);
                    // 未启动 ≠ 故障：没配 A2L / 没选通道是「本次没东西可启动」，
                    // 不是「启动失败」。文案中性，也不置 Faulted（见协调器 StartAsync）。
                    return new StartOutcome("xcp.acquisition", "XCP 采集", ok,
                        ok ? null : "XCP 采集未启动：A2L 未加载或未选择通道");
                },
                stateSource: d.XcpAcquisition, activePropertyNames: [nameof(XcpAcquisitionPanelViewModel.IsAcquiring)]),

            // ---- 层 4 / 5：CAN 采集门与记录，有专门类。----
            new CanAcquisitionParticipant(d.Router, d.HasConnectedChannel),
            new RecordParticipant(d.Record, d.RecordVm),
        ];
    }
}
