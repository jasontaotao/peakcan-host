namespace PeakCan.Host.App.ViewModels;

public sealed partial class SignalChartViewModel
{
    private readonly record struct Sample(
        double Value, ulong Timestamp, uint? FrameId, SignalSampleFrame? Frame = null);

    // 每个勾选的信号一份定长缓冲。UI 在锁内取最多四个真实样本，
    // 在锁外读取独立数组，避免绘图阻塞采集。
    private sealed class SampleBuffer
    {
        private Sample? _pending;
        private Sample _first, _min, _max, _firstChange, _secondChange;
        private bool _hasFirst;
        private double _previousValue;
        private int _changes;
        private readonly Sample[] _ready = new Sample[4];
        private int _count;

        public ReadOnlySpan<Sample> Ready => _ready.AsSpan(0, _count);

        public void Add(Sample sample)
        {
            // 同一时刻只认末值。等下一时刻到来再统计，以免已被覆盖的
            // 样本成为虚假的极值或跳变。单信号时间戳应单调，忽略迟到帧。
            if (_pending is { } previous)
            {
                if (sample.Timestamp < previous.Timestamp) return;
                if (sample.Timestamp > previous.Timestamp) Commit(previous);
            }
            else if (_count > 0 && sample.Timestamp < _ready[_count - 1].Timestamp)
            {
                // 上一批之前的迟到帧不能占用本批的峰谷位置。
                return;
            }
            _pending = sample;
        }

        private void Commit(Sample sample)
        {
            if (!_hasFirst)
            {
                _first = _min = _max = sample;
                _hasFirst = true;
                _changes = 0;
            }
            else
            {
                if (sample.Value < _min.Value) _min = sample;
                if (sample.Value > _max.Value) _max = sample;
                if (_changes < 3 && sample.Value != _previousValue)
                {
                    _changes++;
                    if (_changes == 1) _firstChange = sample;
                    if (_changes == 2) _secondChange = sample;
                }
            }
            _previousValue = sample.Value;
        }

        public bool TakeSnapshot()
        {
            if (_pending is not { } last) return false;
            Commit(last);
            _pending = null;
            _hasFirst = false;
            _ready[0] = _first;
            _count = 1;
            if (_first.Timestamp == last.Timestamp) return true;

            // 一次状态切换或一个脉冲保留真实跳变时刻；更密集的变化按
            // 时间顺序保留峰谷。首尾单独写入，避免重复计入统计和 CSV。
            if (_changes <= 2)
            {
                if (_changes >= 1 && _firstChange.Timestamp < last.Timestamp) _ready[_count++] = _firstChange;
                if (_changes == 2 && _secondChange.Timestamp < last.Timestamp) _ready[_count++] = _secondChange;
            }
            else
            {
                if (_min.Timestamp > _max.Timestamp) (_min, _max) = (_max, _min);
                if (_min.Timestamp > _first.Timestamp && _min.Timestamp < last.Timestamp) _ready[_count++] = _min;
                if (_max.Timestamp > _first.Timestamp && _max.Timestamp < last.Timestamp) _ready[_count++] = _max;
            }
            _ready[_count++] = last;
            return true;
        }
    }
}
