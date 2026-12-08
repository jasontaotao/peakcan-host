namespace PeakCan.Host.Analysis.ViewModels;

/// <summary>
/// 分析层共享的显示常量。桌面端 WPF 转换器改为引用这里，
/// 避免 ViewModel 类型反向依赖 PresentationFramework。
/// </summary>
public static class SignalDisplayConstants
{
    /// <summary>值为 NaN 时的占位文本。值与 DoubleNanToStringConverter.Placeholder 一致。</summary>
    public const string Placeholder = "—";
}
