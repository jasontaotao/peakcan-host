using System.IO;
using Microsoft.Extensions.Logging;
using PeakCan.Host.Core.DataSources;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Resources;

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

    /// <summary>当前已加载文件的帧序列；未加载时为空（证据摘要查询用）。</summary>
    internal IReadOnlyList<ReplayFrame> Frames
        => IsLoaded ? _service.Frames : Array.Empty<ReplayFrame>();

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

    private async Task PublishReplaySourceAsync(string? path, CancellationToken ct = default)
    {
        if (_resources is not null && !string.IsNullOrWhiteSpace(path))
        {
            var fingerprint = await ComputeFingerprintAsync(path!, ct).ConfigureAwait(true);
            PublishReplaySource(path, fingerprint);
            return;
        }

        PublishReplaySource(path);
    }

    private async Task<string?> ComputeFingerprintAsync(string path, CancellationToken ct)
    {
        try
        {
            var hashing = _hasher.ComputeAsync(path, ct);
            var hash = hashing is null ? "" : await hashing.ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(hash)) return "sha256:" + hash;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 哈希失败不阻断打开文件；退回文件元数据指纹并在日志里留痕。
            _logger.LogWarning(ex, "replay resource hash failed for {Path}", path);
        }

        return FileFingerprint(path);
    }

    private static string FileFingerprint(string path)
    {
        try
        {
            var info = new System.IO.FileInfo(path);
            if (info.Exists)
                return $"file:{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException)
        {
            // 文件不可读时返回空指纹，不伪造。
        }

        return "";
    }

    private static string PersistedKindOf(string path)
        => System.IO.Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".asc" => "asc",
            ".blf" => "blf",
            ".tmtrace" => "tmtrace",
            _ => "unknown",
        };

    private static string ResourceIdOf(string path)
    {
        try
        {
            return "log:" + System.IO.Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
            or PathTooLongException)
        {
            return "log:" + path;
        }
    }

    private void PublishReplaySource(
        string? path, string? fingerprint = null, bool registerResource = true,
        string? resourceIdOverride = null)
    {
        if (_dataSources is null && _resources is null) return;
        if (string.IsNullOrWhiteSpace(path))
        {
            InvalidateReplaySource();
            return;
        }

        // 已有同路径资源（例如工作区恢复出来的原始资源）时复用其资源 id，
        // 不为同一文件再登记一条路径派生的重复资源。
        var resourceId = resourceIdOverride
            ?? FindResourceIdByPath(path!)
            ?? ResourceIdOf(path!);
        if (_resources is not null && registerResource)
        {
            using var transaction = _resources.BeginTransaction();
            transaction.Stage(
                ResourceKind.Log,
                resourceId,
                path,
                fingerprint ?? FileFingerprint(path!),
                persistedKind: PersistedKindOf(path!));
            transaction.Commit();
        }

        if (_dataSources is null) return;
        var reference = _dataSources.Publish(
            "replay",
            DataSourceKind.Replay,
            resourceId: resourceId,
            channelHandle: null,
            parseConfigFingerprint: null,
            epoch: 0,
            displayLabel: System.IO.Path.GetFileName(path));
        _replaySourceKey = reference.Key;
    }

    private void InvalidateReplaySource()
    {
        if (_dataSources is not null && _replaySourceKey is { } key)
            _dataSources.Invalidate(key);
        _replaySourceKey = null;
    }

    private string? FindResourceIdByPath(string path)
    {
        if (_resources is null) return null;
        var fullPath = SafeFullPath(path);
        foreach (var resource in _resources.All)
        {
            if (resource.Path is { Length: > 0 } existing
                && string.Equals(SafeFullPath(existing), fullPath, StringComparison.OrdinalIgnoreCase))
            {
                return resource.Id;
            }
        }

        return null;
    }

    private static string SafeFullPath(string path)
    {
        try
        {
            return System.IO.Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
            or PathTooLongException)
        {
            return path;
        }
    }
}
