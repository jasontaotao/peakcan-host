using PeakCan.Host.Core.DataSources;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class ReplayViewModel
{
    private string _locateFailureText = "";
    private string _evidenceStaleText = "";
    private DataSourceKey? _replaySourceKey;

    public string LocateFailureText
    {
        get => _locateFailureText;
        set
        {
            if (string.Equals(_locateFailureText, value, StringComparison.Ordinal)) return;
            _locateFailureText = value;
            OnPropertyChanged();
        }
    }

    public string EvidenceStaleText
    {
        get => _evidenceStaleText;
        set
        {
            if (string.Equals(_evidenceStaleText, value, StringComparison.Ordinal)) return;
            _evidenceStaleText = value;
            OnPropertyChanged();
        }
    }

    /// <summary>当前加载文件的来源版本；未接入注册表或未加载时为 0。</summary>
    public long CurrentSourceRevision => _replaySourceKey?.Revision ?? 0;

    /// <summary>
    /// 按来源侧证据坐标精确定位回放帧（channel + format + raw id + timestamp 微秒）。
    /// 任一维度不匹配都返回 false，绝不退而选中同时间戳的近似帧。
    /// </summary>
    public bool TryLocateFrame(
        ushort channel, bool isExtended, uint frameIdRaw, ulong timestampMicroseconds)
    {
        if (!IsLoaded) return false;
        var frames = _service.Frames;
        if (frames is null) return false;

        foreach (var frame in frames)
        {
            if (frame.Channel != channel) continue;
            if (frame.IsExtended != isExtended) continue;
            if (frame.Id != frameIdRaw) continue;
            var frameMicros = (ulong)Math.Max(0, Math.Round(frame.Timestamp * 1_000_000d));
            if (frameMicros != timestampMicroseconds) continue;

            _service.Seek(frame.Timestamp);
            CurrentTimestamp = frame.Timestamp;
            return true;
        }

        return false;
    }

    private void PublishReplaySource(string? path)
    {
        if (_dataSources is null) return;
        if (string.IsNullOrWhiteSpace(path))
        {
            _replaySourceKey = null;
            return;
        }

        var reference = _dataSources.Publish(
            "replay",
            DataSourceKind.Replay,
            resourceId: path,
            channelHandle: null,
            parseConfigFingerprint: null,
            epoch: 0,
            displayLabel: System.IO.Path.GetFileName(path));
        _replaySourceKey = reference.Key;
    }
}
