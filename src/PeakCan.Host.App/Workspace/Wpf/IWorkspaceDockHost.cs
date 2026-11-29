namespace PeakCan.Host.App.Workspace.Wpf;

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
    /// 实现可能是异步的（例如 WPF 库把 Float 推迟到窗口 Loaded）。调用方必须等到
    /// 视图真正处于“已分离 / 浮动”状态后再调用 <see cref="Reattach"/>；否则实现应
    /// 抛异常，而不是静默成功。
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

    /// <summary>关闭视图：从布局和宿主登记中移除；未知 id 无副作用。</summary>
    /// <remarks>
    /// 关闭浮动内容时，底层库可能要求先把内容停回主布局；实现可能因此顺带改变
    /// 其它浮动窗的位置（与 <see cref="Reattach"/> 的全局限制同源）。
    /// </remarks>
    void Close(string viewInstanceId);
}
