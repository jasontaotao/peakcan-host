using System.Collections.Concurrent;
using PeakCan.HIL.Core;

namespace PeakCan.Host.App.Services;

/// <summary>
/// 多通道单槽缓存：只保存当前选中 (通道, 消息) 的最新一帧载荷，同时记录每条消息
/// 最近收到帧的通道（供 DBC 面板默认选择通道）。
/// <para>
/// 线程安全：worker 线程写、UI 定时器线程读。锁内只做不可变快照的引用交换；
/// 载荷数组发布后不再修改。
/// </para>
/// </summary>
public sealed class LiveFrameSlot
{
    private const long NoTarget = -1;

    private readonly object _gate = new();

    // (messageId << 16) | channel.Handle；-1 = 无目标。long 读写在 64 位对齐下原子。
    private long _targetKey = NoTarget;

    private LiveFramePayload? _latest;
    private long _sequence;
    private readonly ConcurrentDictionary<uint, ChannelId> _lastChannel = new();

    private static long Pack(ChannelId channel, uint messageId)
        => ((long)messageId << 16) | channel.Handle;

    /// <summary>
    /// 设置当前选中 (通道, 消息)；切换到不同目标时清空旧载荷，防止上一条目标
    /// 的帧点亮新选中的消息。
    /// </summary>
    public void SetTarget(ChannelId channel, uint messageId)
    {
        var next = Pack(channel, messageId);
        lock (_gate)
        {
            if (next != _targetKey) _latest = null;
            _targetKey = next;
        }
    }

    /// <summary>取消目标；保留 last-channel 记录（切换消息时默认选择仍可用）。</summary>
    public void ClearTarget()
    {
        lock (_gate)
        {
            _latest = null;
            _targetKey = NoTarget;
        }
    }

    /// <summary>
    /// 后台 worker 调用：记录该消息最近收到的通道；仅当 (channel, messageId) 匹配
    /// 目标时才拷贝载荷。不匹配则直接返回，不分配。
    /// </summary>
    public void Publish(ChannelId channel, uint messageId, ReadOnlySpan<byte> data)
    {
        if (!_lastChannel.TryGetValue(messageId, out var last) || last != channel)
            _lastChannel[messageId] = channel;

        var key = Pack(channel, messageId);
        if (key != Volatile.Read(ref _targetKey)) return;

        var copy = data.ToArray();
        lock (_gate)
        {
            // 拷贝期间目标可能被切走，锁内再确认一次。
            if (key != _targetKey) return;
            _latest = new LiveFramePayload(copy, ++_sequence, channel);
        }
    }

    /// <summary>
    /// 取目标 (channel, messageId) 的最新载荷；目标不匹配或还没有帧时返回 false。
    /// </summary>
    public bool TryRead(ChannelId channel, uint messageId, out LiveFramePayload payload)
    {
        var key = Pack(channel, messageId);
        lock (_gate)
        {
            if (_targetKey == key && _latest is { } latest)
            {
                payload = latest;
                return true;
            }
        }

        payload = default;
        return false;
    }

    /// <summary>最近收到过该消息帧的通道（含未选中时）；没有记录返回 false。</summary>
    public bool TryGetLastChannel(uint messageId, out ChannelId channel)
        => _lastChannel.TryGetValue(messageId, out channel);

    /// <summary>丢弃缓存与目标；DBC 重载时调用，避免旧文档的帧点亮新文档同 ID 消息。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _latest = null;
            _targetKey = NoTarget;
        }
        _lastChannel.Clear();
    }
}

/// <summary>一帧载荷快照；<see cref="Data"/> 发布后不再修改。</summary>
public readonly record struct LiveFramePayload(
    ReadOnlyMemory<byte> Data, long Sequence, ChannelId Channel);
