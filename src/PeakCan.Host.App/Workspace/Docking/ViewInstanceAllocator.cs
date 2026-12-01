using PeakCan.Host.App.Workspace.Registry;

namespace PeakCan.Host.App.Workspace.Docking;

/// <summary>一次分配的结果。<see cref="Ordinal"/> 用于标题（「追踪 2」）。</summary>
public sealed record InstanceAllocation(string InstanceId, string ViewTypeId, int Ordinal);

/// <summary>
/// 视图实例 ID 分配与类型归属（子 spec §3.3）。
/// <para>
/// <b>为什么不靠字符串前缀猜类型</b>：<c>trace#2</c> 是不透明持久化 ID。类型归属由本类
/// 的显式映射维护，且该映射经 <c>layout.json</c> 持久化（见 <c>InstanceTypeMap</c>）。
/// 靠 <c>id.StartsWith("trace")</c> 猜会让「以后新增一个叫 trace-foo 的视图」静默串类型。
/// </para>
/// <para>
/// <b>上限语义</b>：按**当前活动实例数**判断，不按历史最大序号；序号单调递增不回退，
/// 避免与恢复出来的 <c>trace#4</c> 冲突。检查与预留同一把锁，是原子操作。
/// </para>
/// </summary>
public sealed class ViewInstanceAllocator
{
    public const int DefaultMaxInstances = 4;

    private readonly Dictionary<string, InstanceAllocation> _byInstanceId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _liveCount = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _nextOrdinal = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <summary>按实例 ID 反查类型归属与序号。</summary>
    public bool TryResolve(string instanceId, out InstanceAllocation allocation)
        => _byInstanceId.TryGetValue(instanceId, out allocation!);

    /// <summary>某个类型的当前活动实例数。</summary>
    public int LiveCount(string viewTypeId)
        => _liveCount.TryGetValue(viewTypeId, out var c) ? c : 0;

    /// <summary>当前全部登记的只读快照（持久化与标题用）。</summary>
    public IReadOnlyList<InstanceAllocation> Snapshot()
    {
        lock (_gate)
        {
            return _byInstanceId.Values
                .OrderBy(a => a.ViewTypeId, StringComparer.Ordinal)
                .ThenBy(a => a.Ordinal)
                .ToArray();
        }
    }

    /// <summary>
    /// 申请一个实例 ID。失败时 <paramref name="rejection"/> 是可直接显示给用户的原因。
    /// </summary>
    public bool TryAllocate(
        string viewTypeId,
        ViewInstancePolicy policy,
        int maxInstances,
        out InstanceAllocation allocation,
        out string? rejection)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(viewTypeId);
        lock (_gate)
        {
            rejection = null;

            if (policy == ViewInstancePolicy.Single)
            {
                // 单实例：ID 就是类型 ID，重复申请是幂等的（§5.1 约定）。
                if (!_byInstanceId.TryGetValue(viewTypeId, out allocation!))
                {
                    allocation = new InstanceAllocation(viewTypeId, viewTypeId, 1);
                    _byInstanceId[viewTypeId] = allocation;
                    _liveCount[viewTypeId] = 1;
                    _nextOrdinal[viewTypeId] = 2;
                }
                return true;
            }

            var live = _liveCount.TryGetValue(viewTypeId, out var c) ? c : 0;
            if (live >= maxInstances)
            {
                allocation = null!;
                rejection = $"「{viewTypeId}」最多 {maxInstances} 个实例，已达上限；请先移除一个再新建";
                return false;
            }

            var ordinal = _nextOrdinal.TryGetValue(viewTypeId, out var n) ? n : 1;
            var instanceId = ordinal == 1 ? viewTypeId : $"{viewTypeId}#{ordinal}";
            // 恢复出来的实例可能已经占用这个 id（Adopt 走同一条登记路径）。
            while (_byInstanceId.ContainsKey(instanceId))
            {
                ordinal++;
                instanceId = $"{viewTypeId}#{ordinal}";
            }

            allocation = new InstanceAllocation(instanceId, viewTypeId, ordinal);
            _byInstanceId[instanceId] = allocation;
            _liveCount[viewTypeId] = live + 1;
            _nextOrdinal[viewTypeId] = ordinal + 1;
            return true;
        }
    }

    /// <summary>恢复路径：登记一个已存在的实例，不额外占序号。</summary>
    public void Adopt(string instanceId, string viewTypeId, int ordinal)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(viewTypeId);
        lock (_gate)
        {
            if (_byInstanceId.ContainsKey(instanceId)) return;
            _byInstanceId[instanceId] = new InstanceAllocation(instanceId, viewTypeId, ordinal);
            _liveCount[viewTypeId] = (_liveCount.TryGetValue(viewTypeId, out var c) ? c : 0) + 1;
            if (!_nextOrdinal.TryGetValue(viewTypeId, out var n) || n <= ordinal)
                _nextOrdinal[viewTypeId] = ordinal + 1;
        }
    }

    /// <summary>实例被移除：释放名额，但不回退序号。</summary>
    public void Release(string instanceId)
    {
        lock (_gate)
        {
            if (!_byInstanceId.Remove(instanceId, out var allocation)) return;
            if (_liveCount.TryGetValue(allocation.ViewTypeId, out var c) && c > 0)
                _liveCount[allocation.ViewTypeId] = c - 1;
        }
    }

    /// <summary>
    /// 清空全部登记（恢复快照前调用）。
    /// <para>
    /// <c>InitializeDockShell</c> 会先为默认骨架登记一批实例，而快照随后整棵树替换它。
    /// 不清空就会留下「分配器里有、树里没有」的幽灵实例，保存时写回盘上、下次启动被并集复活。
    /// </para>
    /// </summary>
    public void Reset()
    {
        lock (_gate)
        {
            _byInstanceId.Clear();
            _liveCount.Clear();
            _nextOrdinal.Clear();
        }
    }
}
