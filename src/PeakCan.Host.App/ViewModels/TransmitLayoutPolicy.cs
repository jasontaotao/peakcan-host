namespace PeakCan.Host.App.ViewModels;

public enum TransmitLayoutMode
{
    Compact,
    Normal,
    Wide,
}

/// <summary>发送视图窄栏布局策略：按可用宽度决定列可见性。</summary>
public static class TransmitLayoutPolicy
{
    public const double CompactWidthThreshold = 480;
    public const double WideWidthThreshold = 720;

    public static TransmitLayoutMode ModeFor(double width)
        => width < CompactWidthThreshold
            ? TransmitLayoutMode.Compact
            : width < WideWidthThreshold
                ? TransmitLayoutMode.Normal
                : TransmitLayoutMode.Wide;

    /// <summary>Compact 只保留通道/ID/周期/状态；其余列（类型/数据/成功/失败）隐藏。</summary>
    public static bool ShowSecondaryColumns(double width)
        => ModeFor(width) != TransmitLayoutMode.Compact;
}
