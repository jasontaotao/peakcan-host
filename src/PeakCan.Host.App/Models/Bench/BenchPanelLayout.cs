namespace PeakCan.Host.App.Models.Bench;

/// <summary>卡片角色：控制卡参与编码发送；监视卡只显示实收值。</summary>
public enum BenchCardRole
{
    Ctrl,
    Mon,
}

/// <summary>
/// 布局文件里的一张卡。只存重绑所需身份与用户的形态选择，不存武装。
/// </summary>
/// <param name="OriginalMessageId">仅失配诊断用（提示「原 0x3A1」），不参与重绑。</param>
/// <param name="ControlKind">
/// 用户选择的控件形态；null = 用户未选择，按 DBC 推导（spec §6）。
/// 注意保存的是<b>用户选择</b>而非生效形态：phase2 起控制卡也能选 Gauge/Bar
/// （走可编辑控件），但形态仍按角色裁决，这里存用户原始选择以便角色改变后重新生效。
/// </param>
/// <param name="OverlaySignals">
/// 叠加到同一张趋势图的其余信号名（不含主信号）。null/空 = 单信号趋势。
/// 只存名字不存解码定义：DBC 重载后按名字重新解析，解析不到的那条线画缺口。
/// </param>
public sealed record BenchPanelCard(
    BenchCardRole Role,
    string MessageName,
    string SignalName,
    uint OriginalMessageId,
    BenchControlKind? ControlKind = null,
    IReadOnlyList<string>? OverlaySignals = null);

/// <summary>
/// 台架面板的持久化布局（schema version 3；v1/v2 文件仍可读取）。
/// 武装/周期运行态是会话级，故意不在这里（spec D5）。
/// </summary>
/// <param name="PaletteName">
/// 仪表配色方案名（phase2 §6）。null = 用默认方案；未知名字回落到默认。
/// </param>
/// <param name="TrendWindowMs">
/// 趋势时间轴窗口长度（phase2 §5）。null = 用控件默认值。
/// </param>
public sealed record BenchPanelLayout(
    int PeriodMs,
    IReadOnlyList<BenchPanelCard> Cards,
    IReadOnlyDictionary<string, ushort> MuxBranches,
    IReadOnlyList<string> StoppedGroups,
    IReadOnlyList<string> CollapsedGroups,
    string? PaletteName = null,
    long? TrendWindowMs = null)
{
    private static readonly IReadOnlyDictionary<string, ushort> NoBranches =
        new Dictionary<string, ushort>();

    public static BenchPanelLayout Empty { get; } = new(
        PeriodMs: 100,
        Cards: Array.Empty<BenchPanelCard>(),
        MuxBranches: NoBranches,
        StoppedGroups: Array.Empty<string>(),
        CollapsedGroups: Array.Empty<string>());
}
