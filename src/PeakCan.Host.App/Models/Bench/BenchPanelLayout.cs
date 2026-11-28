namespace PeakCan.Host.App.Models.Bench;

/// <summary>卡片角色：控制卡参与编码发送；监视卡只显示实收值。</summary>
public enum BenchCardRole
{
    Ctrl,
    Mon,
}

/// <summary>布局文件里的一张卡。只存重绑所需身份，不存武装、不存控件形态。</summary>
/// <param name="OriginalMessageId">仅失配诊断用（提示「原 0x3A1」），不参与重绑。</param>
public sealed record BenchPanelCard(
    BenchCardRole Role,
    string MessageName,
    string SignalName,
    uint OriginalMessageId);

/// <summary>
/// 台架面板的持久化布局（schema version 1）。武装/周期运行态是会话级，
/// 故意不在这里（spec D5）。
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
