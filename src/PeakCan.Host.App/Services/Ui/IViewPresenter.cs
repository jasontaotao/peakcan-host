namespace PeakCan.Host.App.Services.Ui;

/// <summary>
/// 把工作台视图带到用户面前：激活主窗口 + 物化/激活指定视图。
/// 只负责「呈现」，不负责业务状态。
/// <para>
/// 4e-3 子 spec §4.1.1：<c>ai</c> 视图默认 <c>DefaultPlacement.Hidden</c>，
/// UDS 的「回到事务」也是把主窗口里的停靠视图切到前台。只改单例 VM 的状态
/// 用户看不到任何变化——入口必须先调用这里。
/// </para>
/// </summary>
public interface IViewPresenter
{
    /// <summary>
    /// 激活指定视图（类型 ID 或实例 ID）。视图未物化时先物化。
    /// <para>
    /// <b>必须返回成败</b>：布局重建中、视图工厂失败、目标 ID 不可解析时
    /// 激活不会发生（壳会 catch 并只写状态栏）。调用方（尤其 UDS 事务回跳）
    /// 据此决定是否把结果报成 <c>Located</c>——否则用户看着别处，
    /// 界面上什么也没发生，却被告知定位成功。
    /// </para>
    /// </summary>
    bool TryPresent(string viewTypeId);
}
