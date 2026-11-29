namespace PeakCan.Host.App.Models.Bench;

/// <summary>
/// 趋势曲线的一个采样点。<see cref="HasValue"/> 为 false 表示该时刻没有可信数据
/// （停更 / 不可解码 / 分支未激活 / 快照缺失），渲染时必须在这些点断开折线。
/// 顺序布局：long(8) + double(8) + bool(1) + 填充(7) = 24 B。
/// </summary>
public readonly record struct BenchTrendSample(long TimestampMs, double Value, bool HasValue);

/// <summary>
/// 单张卡的趋势环形缓冲。纯数据类，无 WPF 依赖。
/// <para>
/// <b>线程契约：只在 UI 线程访问。</b>禁止从 <c>IFrameSink.OnFrame</c> 或任何接收线程
/// 调用 <see cref="Append"/> / <see cref="Clear"/>——内部无锁，依据是
/// <c>RefreshFeedback</c> 跑在 UI DispatcherTimer 上。
/// </para>
/// </summary>
public sealed class BenchTrendBuffer
{
    public const int DefaultCapacity = 1024;

    private readonly BenchTrendSample[] _samples;
    private int _head;
    private int _count;

    public BenchTrendBuffer(int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _samples = new BenchTrendSample[capacity];
    }

    public int Capacity => _samples.Length;
    public int Count => _count;

    /// <summary>每次 Append / Clear 自增，供控件判断是否需要重绘。</summary>
    public int Revision { get; private set; }

    public void Append(long timestampMs, double value, bool hasValue)
    {
        var slot = (_head + _count) % _samples.Length;
        if (_count < _samples.Length)
        {
            _count++;
        }
        else
        {
            // 满：覆盖最旧，头指针前移。
            _head = (_head + 1) % _samples.Length;
        }
        _samples[slot] = new BenchTrendSample(timestampMs, value, hasValue);
        Revision++;
    }

    public void Clear()
    {
        _head = 0;
        _count = 0;
        // 必须推进 Revision：否则控件不知道要重绘成空曲线。
        Revision++;
    }

    /// <summary>
    /// 按时间顺序（最旧在前）的只读索引访问，<b>不分配</b>，且环形回绕时也成立。
    /// 供「顺序扫描、不需要整表快照」的路径使用：游标读数、平移边界计算每帧都会调，
    /// 走 <see cref="CopyTo"/> 会每次分配整条缓冲。
    /// </summary>
    public BenchTrendSample this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, _count);
            return _samples[(_head + index) % _samples.Length];
        }
    }

    /// <summary>最旧样本的时间戳；空缓冲返回 0。不分配。</summary>
    public long OldestTimestampMs => _count == 0 ? 0 : _samples[_head].TimestampMs;

    /// <summary>最新样本的时间戳；空缓冲返回 0。不分配。</summary>
    public long LatestTimestampMs
        => _count == 0 ? 0 : _samples[(_head + _count - 1) % _samples.Length].TimestampMs;

    /// <summary>按时间顺序（最旧在前）复制到目标数组。</summary>
    public void CopyTo(Span<BenchTrendSample> destination)
    {
        if (destination.Length < _count)
            throw new ArgumentException(
                $"Destination shorter than Count ({destination.Length} < {_count}).",
                nameof(destination));

        var firstRun = Math.Min(_count, _samples.Length - _head);
        _samples.AsSpan(_head, firstRun).CopyTo(destination);
        if (_count > firstRun)
            _samples.AsSpan(0, _count - firstRun).CopyTo(destination[firstRun..]);
    }
}
