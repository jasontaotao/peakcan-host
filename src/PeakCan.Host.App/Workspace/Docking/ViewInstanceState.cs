namespace PeakCan.Host.App.Workspace.Docking;

/// <summary>
/// 实例生命周期状态（§5.1）。五态，不得省略或合并。
/// <para>
/// 宿主适配器的 <c>IsAttached</c> 不承担这个状态机——它只回答"锚点在不在"，
/// 分不清"从未创建"、"已折叠"、"创建失败"。
/// </para>
/// </summary>
public enum ViewInstanceState
{
    /// <summary>目录里有、从未实例化。占布局位置（空占位）。</summary>
    NotCreated,
    /// <summary>已实例化且可见。</summary>
    Visible,
    /// <summary>已实例化、已折叠，可唤回。保留实例。</summary>
    Hidden,
    /// <summary>已从工作区移除。</summary>
    Removed,
    /// <summary>实例化失败，显示错误占位 + 重试。</summary>
    Failed,
}
