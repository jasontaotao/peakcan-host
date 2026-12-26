using System.Windows;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Services;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class TraceViewModel
{
    /// <summary>
    /// 2026-09-06 P1-2（Bind 模式清零）：改为 <see cref="TraceViewModel(DbcService?)"/>
    /// ctor 注入后，此方法降为 ctor 内部私有接线（不再有公开属性注入入口——
    /// 消除构造后→Bind 前的半初始化窗口：期间 DbcLoaded 事件会丢，消息名列陈旧）。
    /// 未绑/未加载 DBC 时降级（符号解析报错、DBC 名列空），其余功能不受影响。
    /// </summary>
    private void BindDbc(DbcService dbc)
    {
        _dbcService = dbc;
        dbc.DbcLoaded += OnDbcLoaded;
        dbc.LiveChannels.Changed += OnChannelDbcChanged;
        RefreshDbcMessageNames();
    }

    /// <summary>
    /// 2c §3.6：移除实例时退订 DBC 事件。原先 <see cref="BindDbc"/> 只有 <c>+=</c> 没有
    /// <c>-=</c>，真正 Remove 后旧 VM 被 <see cref="DbcService.DbcLoaded"/> 一直持有，
    /// 无法回收，且 DBC 重新加载时会去刷新一个已不在工作区的实例。
    /// </summary>
    internal void DetachDbc()
    {
        if (_dbcService is null) return;
        // 只退订，不清 _dbcService：清掉会让 RefreshDbcMessageNames 因空引用提前返回，
        // 那样「退订」与「不退订」观察结果相同，测试就成了空转。
        // 保留引用也更正确——VM 仍可用 TryResolveMessage 做一次性查询。
        _dbcService.DbcLoaded -= OnDbcLoaded;
        _dbcService.LiveChannels.Changed -= OnChannelDbcChanged;
    }

    private void OnChannelDbcChanged(ushort? channel)
    {
        if (channel is { } changed)
            foreach (var entry in Entries.Where(e => e.Channel.Handle == changed))
                entry.Decoded = "";
        RefreshDbcMessageNames();
        if (!string.IsNullOrWhiteSpace(DbcMessageName)) TryRebuildSpec();
        StatsRows.Clear();
        if (StatsExpanded) RefreshStats();
    }

    /// <summary>
    /// 按帧 ID 查 DBC 消息（2b：Trace→Signal 定位用）。
    /// <para>
    /// <see cref="DbcDocument.MessagesById"/> 的键是合并了 IDE 位的 32 位 ID
    /// （扩展帧 bit31 为 1）。裸 29 位 ID 必须先补位，否则永远查不到。
    /// </para>
    /// <para>
    /// <b>两种失败必须分开报</b>（子 spec §8）：「DBC 未加载」与「ID 不在 DBC 中」
    /// 是用户能采取不同行动的两件事——前者去加载 DBC，后者去检查选错了哪一帧。
    /// 合并成一句「找不到」等于没说。
    /// </para>
    /// </summary>
    /// <param name="failureReason">失败原因；成功时为 null。</param>
    public bool TryResolveMessage(
        uint frameIdRaw, bool isExtended, out Message message, out string? failureReason,
        ushort? channel = null)
    {
        message = null!;
        var doc = channel is { } handle ? _dbcService?.ResolveLive(handle) : _dbcService?.Current;
        if (doc is null)
        {
            failureReason = "未加载 DBC，无法把帧映射到信号";
            return false;
        }

        var key = isExtended ? frameIdRaw | 0x80000000u : frameIdRaw;
        if (!doc.MessagesById.TryGetValue(key, out var found))
        {
            failureReason = $"帧 ID 0x{frameIdRaw:X} 不在当前 DBC 中";
            return false;
        }

        message = found;
        failureReason = null;
        return true;
    }

    private IEnumerable<(ushort Handle, Message Message)> BoundMessages()
    {
        if (_dbcService is null) yield break;
        var shared = _dbcService.Current;
        foreach (var (handle, binding) in _dbcService.LiveChannels.Snapshot.OrderBy(p => p.Key))
            if (binding.Resolve(shared) is { } doc)
                foreach (var message in doc.Messages)
                    yield return (handle, message);
    }

    private void RefreshDbcMessageNames()
    {
        if (_dbcService is null) return;
        var names = _dbcService.LiveChannels.Snapshot.IsEmpty
            ? _dbcService.Current?.Messages.Select(m => m.Name) ?? []
            : BoundMessages().Select(pair => pair.Message.Name);
        var next = names.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (DbcMessageNames.SequenceEqual(next)) return;
        DbcMessageNames.Clear();
        foreach (var name in next) DbcMessageNames.Add(name);
    }

    /// <summary>
    /// DBC 加载完成：刷新名称投影 + 统计 DBC 名列（若展开）+ 若 DBC 名字段非空则
    /// 重解析 spec（加载后名字变可解析）。**线程封送**：<c>DbcLoaded</c> 在线程池
    /// 线程触发（<c>DbcService</c> 契约），处理器触碰 ObservableCollection / INPC /
    /// <c>EntriesView.Refresh()</c> 前必须经 dispatcher 封送回 UI 线程。
    /// </summary>
    private void OnDbcLoaded(DbcDocument doc)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            // 测试/MTA 上下文无 Application：直接处理（测试单线程）。
            RefreshDbcMessageNames();
            if (StatsExpanded) RefreshStats();
            if (!string.IsNullOrWhiteSpace(DbcMessageName)) TryRebuildSpec();
            return;
        }
        dispatcher.InvokeAsync(() =>
        {
            RefreshDbcMessageNames();
            if (StatsExpanded) RefreshStats();
            if (!string.IsNullOrWhiteSpace(DbcMessageName)) TryRebuildSpec();
        });
    }
}
