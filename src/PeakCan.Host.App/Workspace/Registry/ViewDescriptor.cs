namespace PeakCan.Host.App.Workspace.Registry;

/// <summary>视图能力声明（§4.1）。用于菜单过滤与写操作守卫分派。</summary>
[Flags]
public enum ViewCapability
{
    None = 0,
    /// <summary>需要实时连接。</summary>
    Online = 1,
    /// <summary>可处理离线资源。</summary>
    Offline = 2,
    /// <summary>不写总线/ECU。</summary>
    ReadOnly = 4,
    /// <summary>可能写总线/ECU，需按上下文守卫。</summary>
    Write = 8,
}

/// <summary>单实例还是允许多实例（§5.1）。</summary>
public enum ViewInstancePolicy
{
    Single,
    Multiple,
}

/// <summary>默认承载方式（§9.3）。</summary>
public enum DefaultPlacement
{
    Docked,
    Floating,
    /// <summary>
    /// 默认收起：不放进初始骨架，但仍在目录里（菜单、快捷键、入口基线都能看到它）。
    /// 用户经菜单打开时由控制器正常物化。
    /// <para>
    /// 与「用户持久化隐藏」(<c>OmitHiddenMainTabs</c>) 是两回事：用户没关过它，
    /// 只是产品决定它默认不占地方。用 Docked 承载会让语义混淆。
    /// </para>
    /// </summary>
    Hidden,
}

/// <summary>工厂产出的视图与 ViewModel 对。</summary>
public sealed record ViewInstance(object View, object ViewModel);

/// <summary>
/// 视图描述（§4.1）。目录是唯一入口来源——菜单、快捷键、布局预设都从这里派生。
/// <para>
/// 刻意**不**包含关闭策略：关闭语义是「去向 + 修饰动作」两层（见 <c>ViewClosePolicy</c>），
/// 塞进这个 record 会退化成单值枚举，无法表达 "Remove + DomainStop + Confirm"。
/// </para>
/// </summary>
public sealed record ViewDescriptor(
    string ViewTypeId,
    string Title,
    string Category,
    ViewCapability Capabilities,
    ViewInstancePolicy InstancePolicy,
    DefaultPlacement DefaultPlacement,
    // 2c：工厂接收实例 ID——多实例视图必须按 ID 建各自的 ViewModel（§3.3）。
    // 单实例视图忽略该参数（实例 ID 等于类型 ID，§5.1）。
    Func<string, ViewInstance> Factory,
    int MenuOrder = 0,
    // 用户可见的分组名（「视图」菜单用）。null 归入「其他」。
    string? MenuGroup = null,
    // 仅用于菜单显示（如 "Ctrl+1"）。真实键位仍由 AppShell 的 InputBindings 承担。
    string? ShortcutText = null);
