using System.Text.Json.Nodes;

namespace PeakCan.Host.App.Workspace.Docking;

/// <summary>停靠方位。Center 只用于空工作区的首个视图。</summary>
public enum DockSide
{
    Left,
    Right,
    Top,
    Bottom,
    Center,
}

/// <summary>分隔方向。Horizontal = 左右并排（first 在左），Vertical = 上下叠放（first 在上）。</summary>
public enum DockOrientation
{
    Horizontal,
    Vertical,
}

/// <summary>
/// 停靠树节点。刻意不用 System.Text.Json 的多态反序列化——未知 kind 必须
/// 保留原始 JSON 以便无损写回，多态映射遇到未知 discriminator 会直接抛。
/// 已知节点也保留原始 <see cref="RawJson"/>：旧版本打开新工作区时，新版本添加的
/// 字段不会因读写而丢失（ADR §8.3）。
/// </summary>
public abstract record DockNode
{
    /// <summary>原始 JSON 子树（未知字段的原样存档）。内存中新建的节点为 null。</summary>
    public JsonObject? RawJson { get; init; }
}

/// <summary>单个视图独占一个叶子节点。</summary>
public sealed record DockLeaf(string ViewInstanceId) : DockNode;

/// <summary>两个子节点按比例分隔；First/Second 的顺序由 Orientation 决定。</summary>
public sealed record DockSplit(DockOrientation Orientation, double Ratio, DockNode First, DockNode Second) : DockNode;

/// <summary>多个视图叠成一组标签页；ActiveIndex 指向当前可见项。</summary>
public sealed record DockTabs(IReadOnlyList<string> ViewInstanceIds, int ActiveIndex) : DockNode;

/// <summary>未知节点：保留原始 JSON，保证旧版本打开新工作区后仍能无损写回。</summary>
public sealed record UnknownDockNode(JsonObject Raw) : DockNode;

/// <summary>浮动窗口的屏幕位置与尺寸（设备无关单位，由停靠适配器解释）。</summary>
public sealed record FloatingState(string ViewInstanceId, double Left, double Top, double Width, double Height)
{
    /// <summary>原始 JSON 子树（浮动项上的未知字段，ADR §8.3）。</summary>
    public JsonObject? Raw { get; init; }
}

/// <summary>
/// 浮动窗口组：一个真实浮动窗口的 DIP 几何 + 内部停靠布局（leaf/tabs/split）。
/// 组内实例 id 与停靠树、legacy 逐视图浮动列表共享同一唯一性域（§5.1）。
/// </summary>
public sealed record FloatingWindowGroup(double Left, double Top, double Width, double Height, DockNode Layout)
{
    /// <summary>原始 JSON 子树（浮动窗口对象上的未知字段，ADR §8.3）。</summary>
    public JsonObject? Raw { get; init; }
}
