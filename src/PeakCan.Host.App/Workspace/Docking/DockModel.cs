using System.IO;
using System.Text.Json.Nodes;

namespace PeakCan.Host.App.Workspace.Docking;

/// <summary>
/// 纯内存停靠树。不依赖 WPF 和任何停靠库——库只是它的渲染适配器。
/// 树操作遇到非法输入抛 <see cref="InvalidOperationException"/>；
/// 反序列化遇到非法 JSON 结构抛 <see cref="InvalidDataException"/>。
/// 序列化手写（非 JsonSerializer 多态），以便未知节点与未知字段原样保留（ADR §8.3）。
/// <para>
/// <b>边界</b>：「未知节点与字段原样保留」只在一个**保存周期内**成立（§8.3a）。
/// <c>Deserialize</c> 记住原始 envelope，内存中改树后 <c>Serialize</c> 写回未知字段；
/// 但 <c>AppShell.SaveLayout</c> 每次都用真实树的 <c>Capture</c> 结果替换模型，
/// 新模型没有 <c>_rawEnvelope</c>——所以未知内容**跨保存周期不保留**。
/// 这条注释不得被读成 §8.3 合规。
/// </para>
/// </summary>
public sealed class DockModel
{
    private readonly List<FloatingState> _floating = [];
    private readonly List<FloatingWindowGroup> _floatingGroups = [];

    public DockNode? Root { get; private set; }

    public IReadOnlyList<FloatingState> FloatingWindows => _floating;

    /// <summary>
    /// 浮动窗口组（真实窗口 + DIP 几何 + 组内布局）。legacy <see cref="FloatingWindows"/>
    /// 只作为旧格式导入输入，不在此列（同一文档不得同时使用两种表达）。
    /// </summary>
    public IReadOnlyList<FloatingWindowGroup> FloatingWindowGroups => _floatingGroups;

    // 顶层 envelope 的原始 JSON（含未知字段）。内存中新建的 model 为 null。
    private JsonObject? _rawEnvelope;

    /// <summary>
    /// 新增视图。空工作区直接成为根叶子；否则必须给出已停靠的目标视图，
    /// 按 <paramref name="side"/> 在目标所在的容器旁切分。
    /// </summary>
    public void AddView(string viewInstanceId, string? target, DockSide side)
    {
        // §5.1 实例身份：viewInstanceId 在整个 model（停靠树 + 浮动列表）内必须唯一。
        // 在任何变更前先校验，避免产生重复 id 后 Find/Replace/Close 行为随树形漂移。
        EnsureNotDuplicate(viewInstanceId);

        if (Root is null)
        {
            Root = new DockLeaf(viewInstanceId);
            return;
        }

        var targetId = target ?? throw new InvalidOperationException(
            $"target is required when the dock is not empty (adding '{viewInstanceId}')");
        var targetNode = RequireNode(targetId);

        // 目标位于 tab 组内时，切分的是整组标签页而非单个 tab——否则同组的其它视图会被丢掉。
        // 先完成切分（可能因 Center 等非法输入抛错），成功后才改浮动列表：
        // 失败时模型必须保持原状，不能把视图从浮动状态里抹掉。
        var replacement = Split(targetNode, viewInstanceId, side);

        Root = Replace(Root, targetId, replacement);
    }

    /// <summary>把 <paramref name="viewInstanceId"/> 并入目标视图所在的标签组。</summary>
    public void MoveToTab(string viewInstanceId, string targetInstanceId)
    {
        if (FindNode(targetInstanceId) is null)
            throw new InvalidOperationException($"view instance '{targetInstanceId}' is not in the dock");

        // 移动到自身所在位置：已经是目标状态，保持不动（也避免把自己从树上摘掉）。
        if (viewInstanceId == targetInstanceId) return;

        // 先把移动项摘下来，再基于目标的“当前”形状重建标签组。若两者原本同组，
        // 用移除前的快照会生成重复 id 或把已消失的 tab 写回去。
        if (IsInDock(viewInstanceId))
            Root = Remove(Root!, viewInstanceId);

        var targetNode = RequireNode(targetInstanceId);

        DockNode tabs = targetNode switch
        {
            DockTabs t => new DockTabs([.. t.ViewInstanceIds, viewInstanceId], t.ViewInstanceIds.Count)
                { RawJson = t.RawJson },
            DockLeaf l => new DockTabs([l.ViewInstanceId, viewInstanceId], 1),
            _ => throw new InvalidOperationException(
                $"cannot tab onto node kind '{targetNode.GetType().Name}'"),
        };

        // 全部校验与构造完成后才改浮动列表：失败时模型保持原状。
        _floating.RemoveAll(f => f.ViewInstanceId == viewInstanceId);
        RemoveFromFloatingGroups(viewInstanceId);
        Root = Replace(Root!, targetInstanceId, tabs);
    }

    /// <summary>把视图从停靠树移到浮动窗口。</summary>
    public void Float(string viewInstanceId, FloatingState state)
    {
        RequireInDock(viewInstanceId);
        // 两种浮动表达互斥（见 Deserialize）：窗口组存在时不得再写 legacy 逐视图浮动。
        if (_floatingGroups.Count > 0)
            throw new InvalidOperationException(
                "legacy per-view floating cannot be added when floating window groups exist");
        // 同一视图不能既在停靠树又在浮动列表（§5.1）。
        if (_floating.Any(f => f.ViewInstanceId == viewInstanceId))
            throw new InvalidOperationException(
                $"view instance '{viewInstanceId}' is already floating");
        Root = Remove(Root!, viewInstanceId);
        _floating.Add(state with { ViewInstanceId = viewInstanceId });
    }

    /// <summary>把浮动视图重新停靠到目标视图旁。</summary>
    public void DockBack(string viewInstanceId, string targetInstanceId, DockSide side)
    {
        var floating = _floating.SingleOrDefault(f => f.ViewInstanceId == viewInstanceId)
            ?? throw new InvalidOperationException($"'{viewInstanceId}' is not floating");

        if (Root is null)
        {
            _floating.Remove(floating);
            Root = new DockLeaf(viewInstanceId);
            return;
        }

        // 先校验目标并构造切分，成功后才摘掉浮动记录：失败时视图仍应留在浮动窗口里。
        var targetNode = RequireNode(targetInstanceId);
        var replacement = Split(targetNode, viewInstanceId, side);

        _floating.Remove(floating);
        Root = Replace(Root, targetInstanceId, replacement);
    }

    /// <summary>关闭视图：从停靠树、浮动列表与浮动窗口组中都移除；不存在时无副作用。</summary>
    public void Close(string viewInstanceId)
    {
        if (IsInDock(viewInstanceId))
            Root = Remove(Root!, viewInstanceId);
        _floating.RemoveAll(f => f.ViewInstanceId == viewInstanceId);
        RemoveFromFloatingGroups(viewInstanceId);
    }

    /// <summary>按视图 id 查找其独占的叶子节点；视图位于标签组内时返回 null。</summary>
    public DockLeaf? FindLeaf(string viewInstanceId) => Find(Root, viewInstanceId) as DockLeaf;

    /// <summary>
    /// 整体替换根节点。仅供布局快照回写使用（§5.3）：捕获结果代表真实停靠树，
    /// 直接覆盖旧快照，而不是逐节点合并。
    /// </summary>
    public void ReplaceRoot(DockNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        Root = node;
    }

    /// <summary>
    /// 追加一个浮动窗口组。组内实例 id 不得与停靠树、legacy 浮动列表或其它组重复
    /// （§5.1 实例身份在整份布局内唯一）。几何只要求四个值有限——非正尺寸是恢复期
    /// 可报告的失败窗口（ApplyLayout），不是模型层非法操作。
    /// </summary>
    public void AddFloatingWindowGroup(FloatingWindowGroup group)
    {
        ArgumentNullException.ThrowIfNull(group);
        EnsureFiniteGeometry(group);
        EnsureNoLegacyFloatingMix();

        var seen = new HashSet<string>(StringComparer.Ordinal);
        CollectModelIds(Root, seen);
        foreach (var floating in _floating)
            AddModelId(floating.ViewInstanceId, seen);
        foreach (var existing in _floatingGroups)
            CollectModelIds(existing.Layout, seen);
        CollectModelIds(group.Layout, seen);

        _floatingGroups.Add(group);
    }

    /// <summary>
    /// 整体替换浮动窗口组（快照回写 / 文档投影使用）。先完成全部校验再变更：
    /// 任一组的 id 冲突或几何非有限时模型保持原状。
    /// </summary>
    public void ReplaceFloatingWindowGroups(IReadOnlyList<FloatingWindowGroup> groups)
    {
        ArgumentNullException.ThrowIfNull(groups);

        var replacement = groups.ToList();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        CollectModelIds(Root, seen);
        foreach (var floating in _floating)
            AddModelId(floating.ViewInstanceId, seen);
        foreach (var group in replacement)
        {
            ArgumentNullException.ThrowIfNull(group);
            EnsureFiniteGeometry(group);
            CollectModelIds(group.Layout, seen);
        }

        if (replacement.Count > 0) EnsureNoLegacyFloatingMix();

        _floatingGroups.Clear();
        _floatingGroups.AddRange(replacement);
    }

    /// <summary>
    /// legacy 逐视图浮动（<see cref="FloatingWindows"/>）与窗口组互斥：
    /// 序列化会同时写出两套数组，反序列化会拒绝它们并存。模型层提前拦住，
    /// 避免产生自己都读不回来的快照。
    /// </summary>
    private void EnsureNoLegacyFloatingMix()
    {
        if (_floating.Count > 0)
            throw new InvalidOperationException(
                "floating window groups cannot be mixed with legacy per-view floating entries");
    }

    // ---------- 序列化 ----------

    public string Serialize()
    {
        // 顶层 envelope 保留原始未知字段，覆盖 root / floating 两个被管理字段（ADR §8.3）。
        var envelope = _rawEnvelope is null
            ? new JsonObject()
            : (JsonObject)_rawEnvelope.DeepClone();

        envelope["root"] = Root is null ? null : DockNodeJson.Write(Root);
        envelope["floating"] = new JsonArray(_floating.Select(f =>
        {
            var o = f.Raw is null ? new JsonObject() : (JsonObject)f.Raw.DeepClone();
            o["viewInstanceId"] = f.ViewInstanceId;
            o["left"] = f.Left;
            o["top"] = f.Top;
            o["width"] = f.Width;
            o["height"] = f.Height;
            return (JsonNode)o;
        }).ToArray());

        // 仅当存在窗口组时写浮动窗口数组；legacy 文档保持原有 root/floating 形状，
        // 不凭空多出空数组。原始 envelope 里残留的旧数组必须清掉，否则会写出
        // 与当前模型不一致的浮动组（例如 ReplaceFloatingWindowGroups([]) 之后）。
        if (_floatingGroups.Count > 0)
        {
            envelope["floatingWindows"] = new JsonArray(_floatingGroups.Select(g =>
            {
                var o = g.Raw is null ? new JsonObject() : (JsonObject)g.Raw.DeepClone();
                o["left"] = g.Left;
                o["top"] = g.Top;
                o["width"] = g.Width;
                o["height"] = g.Height;
                o["layout"] = DockNodeJson.Write(g.Layout);
                return (JsonNode)o;
            }).ToArray());
        }
        else
        {
            envelope.Remove("floatingWindows");
        }

        return envelope.ToJsonString();
    }

    public static DockModel Deserialize(string json)
    {
        var document = JsonNode.Parse(json) as JsonObject
                       ?? throw new InvalidDataException("dock json must be a JSON object");

        DockNode? root = document["root"] switch
        {
            null => null,
            JsonObject node => DockNodeJson.Parse(node),
            _ => throw new InvalidDataException("dock 'root' must be an object when present"),
        };

        var model = new DockModel { Root = root, _rawEnvelope = document };

        if (document["floating"] is { } floatingNode)
        {
            if (floatingNode is not JsonArray floating)
                throw new InvalidDataException("dock 'floating' must be an array");

            foreach (var item in floating)
            {
                if (item is not JsonObject window)
                    throw new InvalidDataException("dock 'floating' entries must be objects");

                model._floating.Add(new FloatingState(
                    ReadRequired<string>(window, "viewInstanceId"),
                    ReadRequired<double>(window, "left"),
                    ReadRequired<double>(window, "top"),
                    ReadRequired<double>(window, "width"),
                    ReadRequired<double>(window, "height"))
                {
                    Raw = window,
                });
            }
        }

        if (document["floatingWindows"] is { } groupsNode)
        {
            if (groupsNode is not JsonArray groups)
                throw new InvalidDataException("dock 'floatingWindows' must be an array");

            foreach (var item in groups)
            {
                if (item is not JsonObject window)
                    throw new InvalidDataException("dock 'floatingWindows' entries must be objects");

                var layout = window["layout"] switch
                {
                    JsonObject layoutNode => DockNodeJson.Parse(layoutNode),
                    null => throw new InvalidDataException(
                        "dock 'floatingWindows' entry property 'layout' is required"),
                    _ => throw new InvalidDataException(
                        "dock 'floatingWindows' entry property 'layout' must be an object"),
                };

                model._floatingGroups.Add(new FloatingWindowGroup(
                    ReadRequired<double>(window, "left"),
                    ReadRequired<double>(window, "top"),
                    ReadRequired<double>(window, "width"),
                    ReadRequired<double>(window, "height"),
                    layout)
                {
                    Raw = window,
                });
            }
        }

        // 两种浮动表达互斥：legacy 逐视图浮动只作为导入输入；同时出现时无法判断
        // 哪个是权威，静默选边会丢窗口组或几何，直接拒绝。
        if (model._floating.Count > 0 && model._floatingGroups.Count > 0)
            throw new InvalidDataException(
                "both 'floating' and 'floatingWindows' are present; " +
                "legacy per-view floating is import input only and cannot be combined with window groups");

        // §5.1 实例身份在“停靠树 + 浮动列表”范围内必须唯一。反序列化是唯一入口：
        // 在这里拒绝重复 id，坏快照会在启动恢复路径被捕获并回退默认布局；
        // 否则重复 id 会一路存活到关闭时的 Capture（那里抛错 → 退出崩溃且坏文件清不掉）。
        var seen = new HashSet<string>(StringComparer.Ordinal);
        ValidateUniqueIds(root, seen);
        foreach (var floating in model._floating)
            AddUniqueId(floating.ViewInstanceId, seen);
        foreach (var group in model._floatingGroups)
            ValidateUniqueIds(group.Layout, seen);

        return model;
    }

    private static void ValidateUniqueIds(DockNode? node, HashSet<string> seen)
    {
        switch (node)
        {
            case DockLeaf leaf:
                AddUniqueId(leaf.ViewInstanceId, seen);
                break;
            case DockTabs tabs:
                foreach (var id in tabs.ViewInstanceIds) AddUniqueId(id, seen);
                break;
            case DockSplit split:
                ValidateUniqueIds(split.First, seen);
                ValidateUniqueIds(split.Second, seen);
                break;
        }
    }

    private static void AddUniqueId(string viewInstanceId, HashSet<string> seen)
    {
        if (!seen.Add(viewInstanceId))
            throw new InvalidDataException(
                $"dock view instance id '{viewInstanceId}' appears more than once; " +
                "view instance ids must be unique across the dock tree and floating windows");
    }

    /// <summary>模型 API 用的唯一性校验：重复 id 是调用方非法操作（InvalidOperationException）。</summary>
    private static void CollectModelIds(DockNode? node, HashSet<string> seen)
    {
        switch (node)
        {
            case DockLeaf leaf:
                AddModelId(leaf.ViewInstanceId, seen);
                break;
            case DockTabs tabs:
                foreach (var id in tabs.ViewInstanceIds) AddModelId(id, seen);
                break;
            case DockSplit split:
                CollectModelIds(split.First, seen);
                CollectModelIds(split.Second, seen);
                break;
        }
    }

    private static void AddModelId(string viewInstanceId, HashSet<string> seen)
    {
        if (!seen.Add(viewInstanceId))
            throw new InvalidOperationException(
                $"view instance '{viewInstanceId}' appears more than once; " +
                "view instance ids must be unique across the dock tree and floating windows");
    }

    /// <summary>组几何只要求有限值；正数校验在宿主 ApplyLayout（非正尺寸是可恢复失败的窗口）。</summary>
    private static void EnsureFiniteGeometry(FloatingWindowGroup group)
    {
        if (!double.IsFinite(group.Left) || !double.IsFinite(group.Top)
            || !double.IsFinite(group.Width) || !double.IsFinite(group.Height))
            throw new InvalidOperationException(
                "floating window geometry must contain finite left/top/width/height values");
    }

    private static T ReadRequired<T>(JsonObject obj, string name) where T : notnull
        => ReadValue<T>(obj[name], $"dock object property '{name}'");

    /// <summary>读取必填标量；缺失或类型不符统一抛 <see cref="InvalidDataException"/>，不泄漏 NRE。</summary>
    private static T ReadValue<T>(JsonNode? node, string context) where T : notnull
    {
        if (node is null)
            throw new InvalidDataException($"{context} is required");

        try
        {
            return node.GetValue<T>();
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException($"{context} is not a valid {typeof(T).Name}", ex);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException($"{context} is not a valid {typeof(T).Name}", ex);
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException($"{context} is out of range for {typeof(T).Name}", ex);
        }
    }

    // ---------- 树操作 ----------

    private bool IsInDock(string id) => FindNode(id) is not null;

    private void RequireInDock(string id)
    {
        if (!IsInDock(id))
            throw new InvalidOperationException($"view instance '{id}' is not in the dock");
    }

    private DockNode RequireNode(string id)
        => FindNode(id) ?? throw new InvalidOperationException($"view instance '{id}' is not in the dock");

    private DockNode? FindNode(string id) => Find(Root, id);

    private static DockNode? Find(DockNode? node, string id) => node switch
    {
        DockLeaf l when l.ViewInstanceId == id => l,
        DockSplit s => Find(s.First, id) ?? Find(s.Second, id),
        DockTabs t when t.ViewInstanceIds.Contains(id) => t,
        _ => null,
    };

    /// <summary>
    /// §5.1 实例身份守卫：viewInstanceId 已存在于停靠树或浮动列表时立即抛错。
    /// 在任何树/列表变更之前调用，保证失败时模型原状不动。
    /// </summary>
    private void EnsureNotDuplicate(string viewInstanceId)
    {
        if (IsInDock(viewInstanceId))
            throw new InvalidOperationException(
                $"view instance '{viewInstanceId}' is already docked");
        if (_floating.Any(f => f.ViewInstanceId == viewInstanceId))
            throw new InvalidOperationException(
                $"view instance '{viewInstanceId}' is already floating");
        if (FindInFloatingGroups(viewInstanceId) is not null)
            throw new InvalidOperationException(
                $"view instance '{viewInstanceId}' is already in a floating window group");
    }

    /// <summary>视图是否位于某个浮动窗口组内；返回其所在组的布局（否则 null）。</summary>
    private DockNode? FindInFloatingGroups(string viewInstanceId)
    {
        foreach (var group in _floatingGroups)
        {
            if (Find(group.Layout, viewInstanceId) is not null)
                return group.Layout;
        }

        return null;
    }

    /// <summary>
    /// 从所有浮动窗口组里摘除视图；组因此变空时整组移除。
    /// 组内布局复用停靠树的折叠规则，保证单 tab 提升为 leaf。
    /// </summary>
    private void RemoveFromFloatingGroups(string viewInstanceId)
    {
        for (var i = _floatingGroups.Count - 1; i >= 0; i--)
        {
            var group = _floatingGroups[i];
            if (Find(group.Layout, viewInstanceId) is null) continue;

            var layout = Remove(group.Layout, viewInstanceId);
            if (layout is null)
                _floatingGroups.RemoveAt(i);
            else
                _floatingGroups[i] = group with { Layout = layout };
        }
    }

    /// <summary>
    /// 用 <paramref name="replacement"/> 替换“拥有” <paramref name="targetId"/> 的子树。
    /// 拥有者是最小容器：叶子是其自身，标签组是整组（组内成员共享同一容器）。
    /// </summary>
    private static DockNode Replace(DockNode node, string targetId, DockNode replacement) => node switch
    {
        DockLeaf l when l.ViewInstanceId == targetId => replacement,
        DockSplit s => new DockSplit(
            s.Orientation,
            s.Ratio,
            Replace(s.First, targetId, replacement),
            Replace(s.Second, targetId, replacement))
        { RawJson = s.RawJson },
        DockTabs t when t.ViewInstanceIds.Contains(targetId) => replacement,
        _ => node,
    };

    private static DockNode? Remove(DockNode node, string viewInstanceId) => node switch
    {
        DockLeaf l when l.ViewInstanceId == viewInstanceId => null,
        DockSplit s => Collapse(s, Remove(s.First, viewInstanceId), Remove(s.Second, viewInstanceId)),
        DockTabs t when t.ViewInstanceIds.Contains(viewInstanceId) => CollapseTabs(t, viewInstanceId),
        _ => node,
    };

    private static DockNode? Collapse(DockSplit s, DockNode? first, DockNode? second) => (first, second) switch
    {
        (null, null) => null,
        (null, _) => second,
        (_, null) => first,
        _ => new DockSplit(s.Orientation, s.Ratio, first, second) { RawJson = s.RawJson },
    };

    private static DockNode? CollapseTabs(DockTabs t, string removed)
    {
        var removedIndex = -1;
        for (var i = 0; i < t.ViewInstanceIds.Count; i++)
        {
            if (t.ViewInstanceIds[i] == removed)
            {
                removedIndex = i;
                break;
            }
        }

        var left = t.ViewInstanceIds.Where(i => i != removed).ToList();
        var active = t.ActiveIndex;

        // 删除项在活动项之前时，活动索引要左移一位，否则焦点会跳到后一个 tab。
        if (removedIndex >= 0 && removedIndex < active)
            active--;

        return left.Count switch
        {
            0 => null,
            1 => new DockLeaf(left[0]),
            _ => new DockTabs(left, Math.Min(active, left.Count - 1)) { RawJson = t.RawJson },
        };
    }

    /// <summary>
    /// 以目标视图当前所在的容器（单个叶子或整组标签页）为既有侧，按方位切分。
    /// 保留容器整体，避免目标位于 tab 组时丢失同组其它视图。
    /// </summary>
    private static DockNode Split(DockNode existing, string addedId, DockSide side) => side switch
    {
        DockSide.Right => new DockSplit(
            DockOrientation.Horizontal, 0.5, existing, new DockLeaf(addedId)),
        DockSide.Left => new DockSplit(
            DockOrientation.Horizontal, 0.5, new DockLeaf(addedId), existing),
        DockSide.Bottom => new DockSplit(
            DockOrientation.Vertical, 0.5, existing, new DockLeaf(addedId)),
        DockSide.Top => new DockSplit(
            DockOrientation.Vertical, 0.5, new DockLeaf(addedId), existing),
        DockSide.Center => throw new InvalidOperationException(
            "DockSide.Center is only valid for the first view; use a tab to co-locate"),
        _ => throw new ArgumentOutOfRangeException(nameof(side)),
    };
}
