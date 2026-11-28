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
/// 注意保存的是<b>用户选择</b>而非生效形态：控制卡选了 Gauge 时生效形态落回
/// Slider，但这里仍存 Gauge，以便角色改变后重新生效。
/// </param>
public sealed record BenchPanelCard(
    BenchCardRole Role,
    string MessageName,
    string SignalName,
    uint OriginalMessageId,
    BenchControlKind? ControlKind = null);

/// <summary>
/// 台架面板的持久化布局（schema version 2；v1 文件仍可读取，无形态字段）。
/// 武装/周期运行态是会话级，故意不在这里（spec D5）。
/// </summary>
public sealed record BenchPanelLayout(
    int PeriodMs,
    IReadOnlyList<BenchPanelCard> Cards,
    IReadOnlyDictionary<string, ushort> MuxBranches,
    IReadOnlyList<string> StoppedGroups,
    IReadOnlyList<string> CollapsedGroups)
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
