namespace PeakCan.Host.App.Views;

/// <summary>
/// 独立 <c>ai</c> 停靠视图的宿主控件（子 spec §3.1/§3.4）。
/// <para>
/// 直接复用 <see cref="TraceViewerViewChatPanel"/> 的布局与 code-behind：
/// 两处宿主必须长得一样、绑同一份 XAML，否则「复用同一个对话」就名不副实。
/// 继承而不是复制，保证以后改一处两处同步。
/// </para>
/// <para>
/// <b>必须是不同的控件实例</b>：WPF 一个控件不能同时挂两棵视觉树，
/// TraceViewer 的 AI 页与 <c>ai</c> 视图各 new 一个，共用同一个 DataContext。
/// </para>
/// </summary>
public sealed class AiChatView : TraceViewerViewChatPanel
{
}
