using PeakCan.Host.App.Workspace.Registry;

namespace PeakCan.Host.App.Workspace.Modules;

/// <summary>
/// 关闭策略解析器：优先使用模块注册的动态解析器（可读取当前存活实例），
/// 未注册类型回退到壳的旧纯函数策略。Confirm/DomainStop 的执行顺序仍由
/// WorkspaceViewController 负责。
/// </summary>
public sealed class ClosePolicyController
{
    private readonly IReadOnlyDictionary<string, Func<ViewCloseContext, ViewClosePolicy>> _byType;
    private readonly Func<string?, bool, ViewClosePolicy> _legacyFallback;

    public ClosePolicyController(
        IReadOnlyDictionary<string, Func<ViewCloseContext, ViewClosePolicy>> byType,
        Func<string?, bool, ViewClosePolicy> legacyFallback)
    {
        _byType = byType ?? throw new ArgumentNullException(nameof(byType));
        _legacyFallback = legacyFallback ?? throw new ArgumentNullException(nameof(legacyFallback));
    }

    public ViewClosePolicy Resolve(
        string viewInstanceId,
        string? viewTypeId,
        Func<string, bool> hasOtherLiveInstanceOfType,
        bool isLastLiveUds)
    {
        ArgumentNullException.ThrowIfNull(viewInstanceId);
        ArgumentNullException.ThrowIfNull(hasOtherLiveInstanceOfType);

        if (viewTypeId is not null && _byType.TryGetValue(viewTypeId, out var resolve))
            return resolve(new ViewCloseContext(viewInstanceId, viewTypeId, hasOtherLiveInstanceOfType));

        return _legacyFallback(viewTypeId, isLastLiveUds);
    }

    /// <summary>无实例上下文的便捷重载（用于按类型解析且无需区分存活实例的场景）。</summary>
    public ViewClosePolicy Resolve(string viewTypeId, Func<string, bool> hasOtherLiveInstanceOfType)
        => Resolve(viewTypeId, viewTypeId, hasOtherLiveInstanceOfType, isLastLiveUds: false);
}
