using System.Security.Cryptography;
using System.Text;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL.Contracts;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Contracts;

namespace PeakCan.Host.Infrastructure.HIL;

/// <summary>多通道共用 ASC 文件。写入、首帧时间基准和关闭使用同一把锁。</summary>
internal sealed class AscFrameSink : IHilFrameSink
{
    private readonly Lock _gate = new();
    private readonly StreamWriter _writer;
    private readonly SHA256 _hash = SHA256.Create();
    private readonly Dictionary<ushort, ushort> _channels = new();
    private readonly Action<HilCaseLog>? _completed;
    private readonly string _fileName = "";
    private bool _disposed;
    private bool _failed;
    private ulong? _originUs;

    public HilStepTimeline Timeline { get; } = new();

    public AscFrameSink(string path, Action<HilCaseLog>? completed = null)
        : this(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read))
    {
        _fileName = Path.GetFileName(path);
        _completed = completed;
    }

    internal AscFrameSink(Stream stream)
    {
        // 对实际写入的字节（含 BOM、换行）流式计算指纹，结束用例时无需重读大文件。
        var hashing = new CryptoStream(stream, _hash, CryptoStreamMode.Write);
        _writer = new StreamWriter(new BufferedStream(hashing), new UTF8Encoding(true));
        var sb = new StringBuilder();
        AscFileFormat.WriteHeader(sb);
        _writer.Write(sb.ToString());
    }

    public void Write(CanFrame frame)
    {
        lock (_gate)
        {
            if (_disposed) return;
            try
            {
                var timestamp = frame.Timestamp.TotalMicroseconds;
                _originUs ??= timestamp;
                _channels.TryAdd(frame.Channel.Handle, (ushort)AscFileFormat.ChannelIdToAscNumber(frame.Channel));
                var sb = new StringBuilder();
                AscFileFormat.WriteFrameLine(sb, frame, HilCaseLog.ElapsedMicroseconds(timestamp, _originUs.Value));
                _writer.Write(sb.ToString());
            }
            catch (Exception)
            {
                // 记录失败不打断测试，但不能再把不完整的文件作为定位依据。
                _failed = true;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                _writer.Dispose();
                if (!_failed && _originUs is { } origin && _hash.Hash is { } hash)
                    _completed?.Invoke(new(_fileName, Convert.ToHexString(hash), origin, _channels)
                    {
                        Steps = Timeline.Steps
                    });
            }
            catch (Exception) { /* 关闭失败时沿用录制降级策略，跳过发布。 */ }
            finally { _hash.Dispose(); }
        }
    }
}
