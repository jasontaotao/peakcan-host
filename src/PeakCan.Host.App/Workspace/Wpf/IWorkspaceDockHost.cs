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
    void Detach(string viewInstanceId);

    /// <summary>把已分离的视图放回主布局，不重建 View / ViewModel。</summary>
    void Reattach(string viewInstanceId);

    /// <summary>取回接入时的同一个视图实例。</summary>
    object GetView(string viewInstanceId);

    /// <summary>取回接入时的同一个 ViewModel 实例。</summary>
    object GetViewModel(string viewInstanceId);

    /// <summary>关闭视图：从布局和宿主登记中移除；未知 id 无副作用。</summary>
    void Close(string viewInstanceId);
}
