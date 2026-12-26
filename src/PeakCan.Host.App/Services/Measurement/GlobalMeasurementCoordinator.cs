using System.Windows;

namespace PeakCan.Host.App.Services.Measurement;

/// <summary>
/// 全局测量协调器（总 spec §4.4）。聚合各领域状态、执行两阶段 Start/Stop。
/// <para>
/// <b>不接管任何领域内部</b>：它只调用 <see cref="IMeasurementParticipant"/> 暴露的
/// 公开控制面。两阶段 Stop 的流程（计划 → 确认 → 执行 → 汇总）在 Task 7 落地；
/// 本任务只建立状态推导与参与者事件订阅。
/// </para>
/// </summary>
public sealed class GlobalMeasurementCoordinator
{
    private readonly IReadOnlyList<IMeasurementParticipant> _participants;
    private readonly Func<Window?>? _ownerProvider;
    private readonly WriteGate? _writeGate;
    private MeasurementState _state = MeasurementState.Stopped;

    /// <param name="participants">参与者集合（DI 注入）。</param>
    /// <param name="prompt">确认框抽象；null = 不弹框（测试与无 UI 场景）。</param>
    /// <param name="ownerProvider">确认框的 owner 窗口提供者。</param>
    /// <param name="writeGate">
    /// 全局写闸门（总 spec §6.3）；null = 不设闸门（既有测试与无协调器场景）。
    /// Stop 执行期间关闭它，阻止新写请求。
    /// </param>
    public GlobalMeasurementCoordinator(
        IEnumerable<IMeasurementParticipant> participants,
        PeakCan.Host.App.Services.Trace.IMessageBoxPrompt? prompt,
        Func<Window?>? ownerProvider,
        WriteGate? writeGate = null)
    {
        ArgumentNullException.ThrowIfNull(participants);
        _participants = participants
            .OrderBy(p => p.StopOrder)
            .ThenBy(p => p.ParticipantId, StringComparer.Ordinal)
            .ToArray();
        Prompt = prompt;
        _ownerProvider = ownerProvider;
        _writeGate = writeGate;

        foreach (var p in _participants)
        {
            p.ActiveChanged += OnParticipantActiveChanged;
        }

        RecomputeState();
    }

    /// <summary>确认框抽象（两阶段 Stop 用）。测试注入 fake。</summary>
    internal PeakCan.Host.App.Services.Trace.IMessageBoxPrompt? Prompt { get; }

    /// <summary>确认框 owner（无 UI 场景为 null）。</summary>
    internal Window? Owner => _ownerProvider?.Invoke();

    /// <summary>宏观状态。</summary>
    public MeasurementState State => _state;

    /// <summary>状态变化（按钮 CanExecute 与顶部文案据此刷新）。</summary>
    public event EventHandler? StateChanged;

    /// <summary>当前在跑的参与者显示名，按停止顺序排列。</summary>
    public IReadOnlyList<string> ActiveParticipantNames =>
        _participants.Where(p => p.IsActive).Select(p => p.DisplayName).ToArray();

    /// <summary>全部参与者（测试与 UI 只读访问）。</summary>
    public IReadOnlyList<IMeasurementParticipant> Participants => _participants;

    /// <summary>是否有任一参与者活动（Stop 按钮可用性）。</summary>
    public bool HasActiveParticipant => _participants.Any(p => p.IsActive);

    internal void SetState(MeasurementState next)
    {
        if (_state == next) return;
        _state = next;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 两阶段停止（总 spec §6.3）。
    /// <list type="number">
    ///   <item>计划：收集所有 <see cref="IMeasurementParticipant.IsActive"/> 的参与者。</item>
    ///   <item>确认：列出将停止的任务与各参与者的 <see cref="IMeasurementParticipant.StopConfirmation"/>。
    ///         用户取消 → <b>零副作用</b>，不调任何 StopAsync。</item>
    ///   <item>执行：按 <see cref="IMeasurementParticipant.StopOrder"/> 逐层执行，单项失败不中断。</item>
    ///   <item>汇总：三态聚合。</item>
    /// </list>
    /// </summary>
    public Task<StopReport> StopAsync(Window? owner, CancellationToken ct)
        => StopCoreAsync(owner, confirm: true, ct);

    /// <summary>
    /// 工作区切换用的停止：复用与 <see cref="StopAsync"/> 完全相同的执行/汇总管线，
    /// 但不再弹第二次确认——切换风险已在阶段 2 一次性确认，这里只执行。
    /// 协调器本身不知道切换语义，调用方负责把非 Stopped 结果转成中止切换。
    /// </summary>
    internal Task<StopReport> StopForWorkspaceSwitchAsync(CancellationToken ct)
        => StopCoreAsync(owner: null, confirm: false, ct);

    private async Task<StopReport> StopCoreAsync(
        Window? owner, bool confirm, CancellationToken ct)
    {
        // 互斥：Start 正在跑时不得 Stop（见 StartAsync 的说明）。
        if (!TryEnterBusy()) return StopReport.Empty;

        // 进 Busy 之后的每条早退路径都必须 ExitBusy。
        var plan = _participants.Where(p => p.IsActive).ToArray();

        // 空计划：幂等成功，不弹框。
        if (plan.Length == 0)
        {
            ExitBusy();
            RecomputeState();
            return StopReport.Empty;
        }

        // 确认：取消即零副作用。
        if (confirm && Prompt is { } prompt)
        {
            var lines = plan.Select(p =>
                p.StopConfirmation is { Length: > 0 } warning
                    ? $"  • {p.DisplayName}（{warning}）"
                    : $"  • {p.DisplayName}");
            var message = "即将停止以下任务：" + Environment.NewLine +
                          string.Join(Environment.NewLine, lines);

            var answer = await prompt.ShowAsync("停止采集", message, owner).ConfigureAwait(true);
            if (answer != MessageBoxResult.Yes)
            {
                ExitBusy();
                // M1：不能返回 Empty——Empty 的文案是「没有需要停止的任务」，
                // 但实际有任务在跑，只是用户取消了。说成「没有」会让用户以为
                // 按钮坏了（明明在跑却说没任务）。返回一条「已取消」的汇总。
                return StopReport.Cancelled;
            }
        }

        SetState(MeasurementState.Stopping);
        // 总 spec §6.3：禁止新的写请求。闸门在确认通过之后、执行之前关闭——
        // 用户取消的路径不该改闸门状态（零副作用）。
        _writeGate?.Close();
        var outcomes = new List<StopOutcome>(plan.Length);
        try
        {
            // 按层执行。层内顺序已由构造时的 OrderBy 固定，这里再排一次是为了
            // 让「计划集合」与「执行集合」用同一个顺序（plan 是 Where 的结果）。
            foreach (var p in plan.OrderBy(x => x.StopOrder).ThenBy(x => x.ParticipantId, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    // 安全停止流程自己也要写总线（刷写中止、UDS 收尾）。
                    // 不给它豁免的话，停止流程被自己的闸门锁死——那不是「安全中止」。
                    using var suspend = _writeGate?.Suspend();
                    // 单项失败不中断：后面的领域还要停。失败进汇总，不吞。
                    outcomes.Add(await p.StopAsync(ct).ConfigureAwait(true));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // 参与者违背契约抛异常时，仍要如实记 Failed 并继续停其余领域。
                    outcomes.Add(new StopOutcome(p.ParticipantId, p.DisplayName, StopStatus.Failed, ex.Message));
                }
            }

            // §6.3：已在途写入按领域规则完成后，再更新最终状态。
            if (_writeGate is not null)
                await _writeGate.WaitForInFlightAsync(ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // 取消：把已完成的与未完成的分开报，不得把没跑的算成「已停止」。
            outcomes.Add(new StopOutcome("(cancelled)", "剩余任务", StopStatus.Failed, "停止被用户中断"));
        }
        finally
        {
            // 闸门必须恢复，哪怕有参与者失败——否则整机再也发不出帧。
            _writeGate?.Open();
            ExitBusy();
            var hasFailure = outcomes.Any(o => o.Status == StopStatus.Failed);
            SetState(hasFailure ? MeasurementState.Faulted : MeasurementState.Stopped);
            if (!hasFailure) RecomputeState();
        }

        return new StopReport(outcomes);
    }

    /// <summary>是否有 Start/Stop 正在执行。两者互斥，执行期间按钮必须置灰。</summary>
    public bool IsBusy => _isBusy;

    /// <summary>忙碌状态变化（命令可用性据此刷新）。</summary>
    public event EventHandler? BusyChanged;

    private bool _isBusy;

    /// <summary>尝试进入忙碌态；已在忙碌中返回 false（调用方应直接放弃本次操作）。</summary>
    private bool TryEnterBusy()
    {
        if (_isBusy) return false;
        _isBusy = true;
        BusyChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private void ExitBusy()
    {
        if (!_isBusy) return;
        _isBusy = false;
        BusyChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 全局 Start（总 spec §6.2）。
    /// <para>
    /// <b>顺序</b>：先 XCP 采集、后记录（§6.2 原文）。实现上分两趟：
    /// 第一趟跑 <see cref="IMeasurementParticipant.StopOrder"/> ≤ 4 的（XCP 是 3），
    /// 第二趟跑 ≥ 5 的（记录是 5）。<b>不得</b>把两个条件反过来——那样记录先于 XCP 启动，
    /// 与 §6.2 明文相反。
    /// </para>
    /// <para>
    /// <b>幂等</b>：已 active 的参与者由各自 <c>StartAsync</c> 内部短路，协调器不额外判断——
    /// 记录参与者的短路是唯一防止文件被截断的地方，不能有两处实现。
    /// </para>
    /// </summary>
    public async Task<StartReport> StartAsync(CancellationToken ct)
    {
        // 互斥：Start 与 Stop 不得并发。两个 AsyncRelayCommand 各自只阻止自身重入，
        // 挡不住「Start 还没跑完就按 Stop」——那会让 Stop 关掉门、Start 的后续再打开，
        // 用户看到「Stop 之后还在采集」。
        if (!TryEnterBusy()) return StartReport.Empty;

        SetState(MeasurementState.Starting);
        var outcomes = new List<StartOutcome>();
        var thrown = false;
        try
        {
            // 第一趟：XCP 采集（StopOrder 3）。§6.2 要求它先于记录。
            foreach (var p in _participants
                         .Where(x => x.StopOrder <= 4)
                         .OrderBy(x => x.StopOrder)
                         .ThenBy(x => x.ParticipantId, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                if (await RunOneStartAsync(p, outcomes, ct).ConfigureAwait(true)) thrown = true;
            }

            // 第二趟：记录（StopOrder 5）。
            foreach (var p in _participants
                         .Where(x => x.StopOrder >= 5)
                         .OrderBy(x => x.StopOrder)
                         .ThenBy(x => x.ParticipantId, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                if (await RunOneStartAsync(p, outcomes, ct).ConfigureAwait(true)) thrown = true;
            }
        }
        catch (OperationCanceledException)
        {
            // 取消：把没启动的如实报出来，不得把没跑的算成「已启动」。
            outcomes.Add(new StartOutcome("(cancelled)", "剩余任务", false, "启动被用户中断"));
        }
        catch (Exception ex)
        {
            thrown = true;
            outcomes.Add(new StartOutcome("(faulted)", "启动", false, ex.Message));
        }
        finally
        {
            ExitBusy();
            // 只有「抛异常」才算故障。「该领域没配置所以没启动」不是故障——
            // 用户只做 CAN、没配 A2L 时不该每次 Start 都看到「有任务失败」。
            if (thrown)
            {
                // 故障态必须留住：不能紧跟 RecomputeState——那会用参与者真值把它盖掉，
                // 用户根本看不到「有任务失败」（终审 M3 的同类问题）。
                SetState(MeasurementState.Faulted);
            }
            else
            {
                RecomputeState();
            }
        }

        return new StartReport(outcomes);
    }

    /// <summary>
    /// 启动一个参与者。返回 true 表示它<b>抛了异常</b>——那才是「故障」。
    /// <para>
    /// 区分两种「没启动成功」很重要：
    /// <list type="bullet">
    ///   <item><c>Succeeded=false</c>（未配置 / 被拒绝）→ 本次没东西可启动，<b>不是故障</b>。</item>
    ///   <item>抛异常 → 领域内部坏了，<b>是故障</b>，宏观状态要报 Faulted。</item>
    /// </list>
    /// 混为一谈会让「没配 A2L」也报「有任务失败」，也会让真故障被当成普通未启动。
    /// </para>
    /// </summary>
    private static async Task<bool> RunOneStartAsync(
        IMeasurementParticipant p, List<StartOutcome> outcomes, CancellationToken ct)
    {
        try
        {
            var outcome = await p.StartAsync(ct).ConfigureAwait(true);
            // null = 该领域不参与 Start，不产生 StartOutcome（§11.7）。
            if (outcome is not null) outcomes.Add(outcome);
            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 一个领域启动失败不得让其余领域漏启动。失败进汇总，不吞。
            outcomes.Add(new StartOutcome(p.ParticipantId, p.DisplayName, false, ex.Message));
            return true;
        }
    }

    /// <summary>
    /// 参与者集合变化（有领域启停）。与 <see cref="StateChanged"/> 不同——
    /// 状态可能仍是 Running，但在跑的任务列表变了，顶部文案必须刷新（§6.4 / §11.8）。
    /// </summary>
    public event EventHandler? ParticipantsChanged;

    private void OnParticipantActiveChanged(object? sender, EventArgs e)
    {
        // Start/Stop 执行期间不覆盖 Starting/Stopping：那是协调器自己的状态，
        // 参与者的翻转只是它的副作用。
        if (_state is MeasurementState.Starting or MeasurementState.Stopping) return;
        ParticipantsChanged?.Invoke(this, EventArgs.Empty);
        // M3：故障态是用户必须看到的信息。参与者一翻转就 RecomputeState 会把
        // Faulted 盖成 Running/Stopped，用户永远不知道出过故障。故障态只能由
        // 用户主动清除（ClearFault）或下一次成功的 Start 清掉。
        if (_state == MeasurementState.Faulted) return;
        RecomputeState();
    }

    /// <summary>
    /// 清除故障态（M3）。故障态必须有出口，否则用户一旦遇到一次失败就被永久
    /// 卡在「有任务失败」上。下一次成功的 Start 也会自动清除。
    /// </summary>
    public void ClearFault()
    {
        if (_state != MeasurementState.Faulted) return;
        RecomputeState();
        // RecomputeState 在「有参与者 active」时置 Running、否则 Stopped；
        // 两者都等于清掉了 Faulted。StateChanged 由 SetState 发出。
    }

    private void RecomputeState()
        => SetState(_participants.Any(p => p.IsActive) ? MeasurementState.Running : MeasurementState.Stopped);
}
