using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.Workspace.Registry;

namespace PeakCan.Host.App.Workspace.Controllers;

/// <summary>旧关闭策略的纯函数内核（尚未注册模块关闭策略时的兼容回退）。</summary>
public static class ClosePolicyResolver
{
    public static ViewClosePolicy ResolveCore(string? viewTypeId, bool isLastLiveUds)
        => viewTypeId switch
        {
            // §5.4 典型组合：Trace 隐藏；Replay/Script 移除且停领域任务并确认。
            // Trace 的「移除」走显式命令（TryClose 的 policyOverride），不走这里。
            "trace" => ViewClosePolicy.Hide(),
            "replay" => ViewClosePolicy.RemoveWithStopAndConfirm(),
            "script" => ViewClosePolicy.RemoveWithStopAndConfirm(),
            // 7：HIL 关闭只收起界面，运行/试运行继续；停止走视图内 Stop/全局 Stop。
            "hil" => ViewClosePolicy.Hide(),
            // 7：编辑器关闭先确认；Reset 只在成功移除后由 ViewInstanceRemoved 执行，
            // 不放在 DomainStop，避免宿主 Close 失败时丢内容。
            "ecu.editor" => new ViewClosePolicy(CloseDestination.Remove, CloseModifier.Confirm),
            // 6b：关闭录制视图只是收起界面，绝不停录；全局 Stop 是唯一统一停止入口。
            "record" => ViewClosePolicy.Hide(),
            // 8：离线分析视图没有跨关闭任务；关闭即释放 VM 与图表内存。
            "traceviewer" => ViewClosePolicy.Remove(),
            // 第 6 批：Bench 关闭复用旧窗口语义（停表 + 清武装 + 锁回），
            // 旧窗口关闭没有确认，这里也不加 Confirm。
            "bench" => ViewClosePolicy.RemoveWithStop(),
            // §5.2.3：UDS 一族看「是不是最后一个」——最后一个才停 5 项。
            // **必须带 Confirm**：§5.3/§9.1 要求「最后一个恰好是 uds.flash 时（或刷写中）先确认」，
            // 而 TryClose 只在 policy 有 Confirm 位时才调确认委托。用 RemoveWithStop()
            // 会让刷写被静默中止——用户没有任何选择机会。
            // 空闲时 ConfirmClose 返回 true，不会产生多余打扰。
            // 注意「是不是最后一个」先于「是不是 flash」：关 uds.flash 本身时，
            // 若还有别的 uds.* 同伴，policy 是 Remove()，不停也不确认。
            { } t when t.StartsWith("uds.", StringComparison.Ordinal) =>
                isLastLiveUds
                    ? ViewClosePolicy.RemoveWithStopAndConfirm()
                    : ViewClosePolicy.Remove(),
            _ => ViewClosePolicy.Hide(),
        };
}

/// <summary>关闭视图时的领域停止动作：按视图类型停止 Bench/Script/UDS 领域服务。</summary>
public sealed class CloseDomainController
{
    private readonly ShellDomainViewModels _domains;
    private readonly Action _onUdsOfflineSourceClosed;

    public CloseDomainController(
        ShellDomainViewModels domains,
        Action? onUdsOfflineSourceClosed = null)
    {
        _domains = domains ?? throw new ArgumentNullException(nameof(domains));
        _onUdsOfflineSourceClosed = onUdsOfflineSourceClosed ?? (static () => { });
    }

    public void StopForClose(
        string viewInstanceId,
        UdsViewModel? uds,
        Func<string, string?> resolveTypeId)
    {
        ArgumentNullException.ThrowIfNull(resolveTypeId);
        var typeId = resolveTypeId(viewInstanceId);
        if (typeId is null) return;

        // 第 6 批：Bench 关闭走旧窗口的领域停止入口（停表 + 清武装 + 锁回）。
        if (string.Equals(typeId, "bench", StringComparison.Ordinal))
        {
            _domains.Bench?.OnWindowClosed();
            return;
        }

        // 7：脚本关闭发出停止请求。Stop 是请求语义，不在这里等待收尾；
        // 引擎真正结束前顶部状态仍按 IsRunning 显示。
        if (string.Equals(typeId, "script", StringComparison.Ordinal))
        {
            _domains.Script.RequestStop();
            return;
        }

        if (!typeId.StartsWith("uds.", StringComparison.Ordinal) || uds is null) return;

        StopUdsDomain(uds);
        // 4e-4：真正的关闭/丢弃。StopForWindowClose 产生的 Report=null 被 tracker
        // 忽略，这里显式把已提交的离线源标成 unresolved（重开新报告会 MarkResolved）。
        _onUdsOfflineSourceClosed();
    }

    public static void StopUdsDomain(UdsViewModel uds)
    {
        ArgumentNullException.ThrowIfNull(uds);
        uds.Session.StopForWindowClose();
        uds.Flash.StopForWindowClose();
        uds.Dtc.StopForWindowClose();
        uds.LogAnalysis?.StopForWindowClose();
        uds.Params.StopPolling();
    }
}
