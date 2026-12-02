namespace PeakCan.Host.App.Services.ChatTools;

/// <summary>
/// 取「此刻」的 TraceViewer 窗口宿主。
/// <para>
/// 对话 VM 是单例，它不知道 TraceViewer 窗口是否存在——只能每次现取。
/// 抽成接口而不是直接依赖 <c>TraceChatToolContext</c> 具体类，是为了让
/// 对话 VM 的测试能注入一个可控的宿主，不必构造整个工具上下文。
/// </para>
/// </summary>
public interface ITraceViewHostAccessor
{
    /// <summary>当前宿主；无窗口时为 null。**调用方不得缓存**。</summary>
    ITraceViewHost? CurrentTraceViewHost { get; }
}
