using System;
using System.Collections.Generic;
using System.IO;

namespace PeakCan.Host.Core.HIL.Planning;

/// <summary>通道 DBC 输入：本次界面覆盖路径与套件声明路径。</summary>
public sealed record DbcChannelSelection(string Name, string? OverridePath, string? SuitePath);

/// <summary>DBC 绑定最终来源。</summary>
public enum DbcBindingSource
{
    Override,
    Suite,
    Global,
    Missing,
}

/// <summary>通道最终 DBC 解析结果。</summary>
public sealed record ResolvedDbcBinding(
    string ChannelName,
    string? Path,
    DbcBindingSource Source);

/// <summary>纯函数式 DBC 绑定优先级解析器：本次覆盖 &gt; 套件 &gt; 全局 &gt; 未配置。</summary>
public static class DbcBindingResolver
{
    /// <summary>按固定优先级解析单通道最终 DBC 路径。</summary>
    public static ResolvedDbcBinding Resolve(DbcChannelSelection selection, string? globalPath)
    {
        ArgumentNullException.ThrowIfNull(selection);

        if (!string.IsNullOrWhiteSpace(selection.OverridePath))
            return new ResolvedDbcBinding(selection.Name, System.IO.Path.GetFullPath(selection.OverridePath), DbcBindingSource.Override);
        if (!string.IsNullOrWhiteSpace(selection.SuitePath))
            return new ResolvedDbcBinding(selection.Name, System.IO.Path.GetFullPath(selection.SuitePath), DbcBindingSource.Suite);
        if (!string.IsNullOrWhiteSpace(globalPath))
            return new ResolvedDbcBinding(selection.Name, System.IO.Path.GetFullPath(globalPath), DbcBindingSource.Global);
        return new ResolvedDbcBinding(selection.Name, null, DbcBindingSource.Missing);
    }

    /// <summary>
    /// 逐通道独立解析，不能用其他通道的绑定替代缺失通道；
    /// 没有通道声明时创建一个名为 "default" 的单通道绑定。
    /// </summary>
    public static IReadOnlyList<ResolvedDbcBinding> ResolveAll(
        IReadOnlyList<DbcChannelSelection>? selections, string? globalPath)
    {
        if (selections is null || selections.Count == 0)
            return [Resolve(new DbcChannelSelection("default", null, null), globalPath)];

        var bindings = new List<ResolvedDbcBinding>(selections.Count);
        for (int i = 0; i < selections.Count; i++)
            bindings.Add(Resolve(selections[i], globalPath));
        return bindings;
    }
}
