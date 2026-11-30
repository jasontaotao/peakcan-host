namespace PeakCan.Host.App.Workspace.Registry;

/// <summary>关闭后的去向（§5.4 第一层）。二选一。</summary>
public enum CloseDestination
{
    /// <summary>仅从承载树折叠，保留实例与后台任务，可唤回。</summary>
    Hide,
    /// <summary>从工作区移除。是否释放 View/VM 由修饰动作决定。</summary>
    Remove,
}

/// <summary>关闭前的修饰动作（§5.4 第二层）。可独立开关、可组合。</summary>
[Flags]
public enum CloseModifier
{
    None = 0,
    /// <summary>存在刷写/未保存脚本/运行任务时先确认。取消则无副作用。</summary>
    Confirm = 1,
    /// <summary>执行领域既有停止规则（如 Bench 停发并清武装）。</summary>
    DomainStop = 2,
}

/// <summary>
/// 关闭语义（§5.4）：去向 + 修饰动作，两层建模。
/// <para>
/// 不得压成单值枚举——"移除且先确认再停领域任务"这类真实组合（Replay）无法表达。
/// </para>
/// </summary>
public sealed record ViewClosePolicy(CloseDestination Destination, CloseModifier Modifiers = CloseModifier.None)
{
    public static ViewClosePolicy Hide() => new(CloseDestination.Hide);

    public static ViewClosePolicy Remove() => new(CloseDestination.Remove);

    public static ViewClosePolicy RemoveWithStop() => new(CloseDestination.Remove, CloseModifier.DomainStop);

    public static ViewClosePolicy RemoveWithStopAndConfirm()
        => new(CloseDestination.Remove, CloseModifier.DomainStop | CloseModifier.Confirm);
}
