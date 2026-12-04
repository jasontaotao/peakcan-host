using PeakCan.Host.App.Workspace.Layout;

namespace PeakCan.Host.App.Workspace.Wpf;

/// <summary>
/// <see cref="IWorkspaceDockHost.ApplyLayout"/> 的结果。失败的浮动窗口由协调器
/// 按目录默认 placement 回退，并进入“部分恢复”路径（设计 §5.3）。
/// <para>Warnings 是不阻断恢复的降级（例如浮动窗完全不可见时夹取回主屏），
/// 协调器必须把它们并入打开/启动结果的可见 warning，不得静默吞掉。</para>
/// </summary>
public sealed record WorkspaceLayoutApplyResult(IReadOnlyList<WorkspaceFloatingWindow> FailedWindows)
{
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

/// <summary>
/// 停靠壳的可替换接口。第三方停靠库只能实现它，不得渗进 ViewModel 层。
/// <para>
/// 契约：<see cref="Detach"/> / <see cref="Reattach"/> 只更换承载位置，
/// 不得重建 <c>view</c> 或 <c>viewModel</c> 实例——同一 <c>viewInstanceId</c>
/// 在往返后必须仍是调用 <see cref="Attach"/> 时传入的同一对象。
/// </para>
/// </summary>
public interface IWorkspaceDockHost
{
    /// <summary>
    /// 把视图接入停靠壳。<paramref name="viewInstanceId"/> 在宿主内唯一；
    /// 重复接入同一 id 抛 <see cref="InvalidOperationException"/>。
    /// </summary>
    /// <param name="viewInstanceId">工作区内的稳定视图实例 id。</param>
    /// <param name="view">视图对象（WPF 实现要求为 <c>FrameworkElement</c>）。</param>
    /// <param name="viewModel">视图的 ViewModel 实例。</param>
    void Attach(string viewInstanceId, object view, object viewModel);

    /// <summary>把已接入的视图移出主布局（实现可选择浮动窗口承接）。</summary>
    /// <remarks>
    /// 实现返回时浮动模型可能已建立，但窗口显示可能延迟到宿主 Loaded（例如 WPF 库）。
    /// 调用方必须确认视图处于“已分离 / 浮动”状态后再调用 <see cref="Reattach"/>；
    /// 否则实现应抛异常，而不是静默成功。
    /// </remarks>
    void Detach(string viewInstanceId);

    /// <summary>把已分离的视图放回主布局，不重建 View / ViewModel。</summary>
    /// <remarks>
    /// 实现可能一次停回多个浮动窗（例如底层库只提供全局 DockAll API）；调用方不得
    /// 假设只有 <paramref name="viewInstanceId"/> 指定的视图位置会变化。实现必须在
    /// 返回前确认目标视图已回到主布局；做不到时抛 <see cref="InvalidOperationException"/>。
    /// </remarks>
    void Reattach(string viewInstanceId);

    /// <summary>取回接入时的同一个视图实例。</summary>
    object GetView(string viewInstanceId);

    /// <summary>取回接入时的同一个 ViewModel 实例。</summary>
    object GetViewModel(string viewInstanceId);

    /// <summary>
    /// 激活已挂载的视图（切换 Tab 或聚焦浮动窗）。
    /// <para>
    /// <b>未挂载的 id 必须抛 <see cref="InvalidOperationException"/>。</b>
    /// 不得用“激活即隐式创建”代替显式 Materialize——那会让懒加载顺序变成
    /// 隐式约定，换库或升级时静默失效（§5.2）。
    /// </para>
    /// </summary>
    void Activate(string viewInstanceId);

    /// <summary>
    /// 承载树里是否已有该 id 的锚点。
    /// <para>
    /// <b>这不是实例状态机。</b>它不区分“从未创建”“已折叠”“创建失败”——
    /// 这三种状态由控制器自己维护（§5.1）。调用方不得用本方法反推“该不该懒创建”。
    /// </para>
    /// </summary>
    bool IsAttached(string viewInstanceId);

    /// <summary>
    /// 布局里是否已有该实例的骨架锚点（尚未挂内容也算）。
    /// 用于区分「恢复出来的已停靠视图」与「首次物化的浮动视图」：
    /// 前者不能在 Materialize 时被重新弹成浮动窗。
    /// </summary>
    bool IsViewPlaced(string viewInstanceId);

    /// <summary>折叠或展开视图，不销毁 View/ViewModel（§5.4 Hide）。</summary>
    void SetVisible(string viewInstanceId, bool visible);

    /// <summary>
    /// 关闭视图：从布局和宿主登记中移除。
    /// <para>失败时实现必须先尝试把内容恢复到可继续运行的状态并返回
    /// <see cref="WorkspaceDockCloseResult.ContentRetained"/>；无法恢复时可以抛异常，
    /// 调用方一律按 ContentRetained 处理。</para>
    /// </summary>
    /// <remarks>
    /// 关闭浮动内容时，底层库可能要求先把内容停回主布局；实现可能因此顺带改变
    /// 其它浮动窗的位置（与 <see cref="Reattach"/> 的全局限制同源）。
    /// </remarks>
    WorkspaceDockCloseResult Close(string viewInstanceId);

    /// <summary>
    /// 捕获当前真实布局（停靠树 + 浮动窗口组）为工作区投影。
    /// <para>保存前必须调用；返回的是承载库当前树，不是上一次应用的旧快照。</para>
    /// </summary>
    WorkspaceDockTree CaptureLayout();

    /// <summary>
    /// 在无附件时重建停靠树与浮动窗口骨架（只建空锚点，不设置内容）。
    /// <para>
    /// 单个浮动窗口几何非法或构建失败时不抛出整次恢复：跳过该窗口并通过
    /// <see cref="WorkspaceLayoutApplyResult.FailedWindows"/> 上报，由协调器
    /// 回退目录默认 placement 并标记部分恢复。停靠树构建失败仍抛异常。
    /// </para>
    /// </summary>
    WorkspaceLayoutApplyResult ApplyLayout(WorkspaceDockTree layout);

    /// <summary>
    /// 保留已挂载附件重建布局：只重排停靠/浮动骨架，不关闭视图、不重建
    /// View / ViewModel 实例。
    /// <para>
    /// 目标布局里找不到的实例（未知视图）必须建隐藏锚点保留条目，由控制器的
    /// 视图状态机维持 Hidden；任何一步失败都抛异常，由协调器用操作前捕获的
    /// 布局再次调用本方法回滚。
    /// </para>
    /// <para>
    /// 默认实现按“无独立承载树”的宿主复用 <see cref="ApplyLayout"/>：它保留
    /// 实例登记、只替换布局投影。有真实停靠库的宿主必须覆盖本方法，切实做到
    /// 摘内容 → 重建骨架 → 挂回内容。
    /// </para>
    /// </summary>
    void RebuildLayout(WorkspaceDockTree layout) => ApplyLayout(layout);

    /// <summary>
    /// 当前活动视图的实例 ID；无活动内容时为 null。
    /// <para>
    /// 用户点标签页改变激活时，<b>不经过</b> <c>WorkspaceViewController.Activate</c>——
    /// 底层库直接改自己的 ActiveContent。所以这里必须由宿主自己上报。
    /// </para>
    /// </summary>
    string? ActiveViewInstanceId { get; }

    /// <summary>活动视图变化。参数是新的实例 ID；无活动内容时为 null。</summary>
    event Action<string?>? ActiveViewChanged;

    /// <summary>
    /// 用户请求关闭浮动窗（标题栏 X）。宿主只负责上报，不自己关：
    /// 关闭去向与领域停止必须由控制器按 <c>ViewClosePolicy</c> 统一编排。
    /// </summary>
    event Action<string>? CloseRequested;
}
