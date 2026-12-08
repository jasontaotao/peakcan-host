using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.Analysis.Session;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.Mcp.Session;

public sealed record TraceEntry(
    string SourceId,
    string Path,
    string DisplayName,
    int FrameCount,
    double Duration,
    IReadOnlyList<ushort> Channels,
    bool IsMaster);

public sealed record LoadResult(string SourceId, bool Duplicate);

public sealed class HeadlessTraceStore : ISessionSources, IAsyncDisposable
{
    private const int MaxSources = 10;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private int _nextId;
    private string? _master;

    private sealed record Entry(string SourceId, string Path, string DisplayName, ITraceViewerService Service);

    public int Count => _entries.Count;

    public string? MasterSourceId => _master;

    public IReadOnlyList<string> SourceIds => _entries.Keys.ToArray();

    // headless 源的帧内容加载后不可变；remove 后重新加载会分配新 sourceId，
    // 因此加载代数恒为 0，无需按源记录。
    public int GetLoadVersion(string sourceId) => 0;

    public IReadOnlyList<TraceEntry> Entries =>
        _entries.Values
            .Select(e => new TraceEntry(
                e.SourceId,
                e.Path,
                e.DisplayName,
                e.Service.LoadedFrames.Count,
                e.Service.TotalDuration,
                e.Service.LoadedFrames.Select(f => f.Channel).Distinct().OrderBy(c => c).ToArray(),
                string.Equals(e.SourceId, _master, StringComparison.Ordinal)))
            .ToArray();

    public async Task<LoadResult> LoadAsync(string path, CancellationToken ct)
    {
        var full = Path.GetFullPath(path);
        var existing = _entries.Values.FirstOrDefault(
            e => string.Equals(e.Path, full, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) return new LoadResult(existing.SourceId, Duplicate: true);

        if (_entries.Count >= MaxSources)
            throw new InvalidOperationException(
                $"source limit reached ({MaxSources}); call remove_trace or reset_session");

        var service = new TraceViewerService(NullLogger<TraceViewerService>.Instance);
        await service.LoadAsync(full, ct).ConfigureAwait(false);

        var id = $"src-{++_nextId}";
        _entries[id] = new Entry(id, full, Path.GetFileName(full), service);
        _master ??= id;
        return new LoadResult(id, Duplicate: false);
    }

    public Task<bool> UnloadAsync(string sourceId)
    {
        if (!_entries.Remove(sourceId, out var entry)) return Task.FromResult(false);
        (entry.Service as IDisposable)?.Dispose();
        if (string.Equals(_master, sourceId, StringComparison.Ordinal))
            _master = _entries.Keys.FirstOrDefault();
        return Task.FromResult(true);
    }

    public void Reset()
    {
        foreach (var entry in _entries.Values)
            (entry.Service as IDisposable)?.Dispose();
        _entries.Clear();
        _master = null;
    }

    public ITraceViewerService? GetService(string sourceId) =>
        _entries.TryGetValue(sourceId, out var e) ? e.Service : null;

    public IReadOnlyList<ReplayFrame> GetFrames(string sourceId) =>
        GetService(sourceId)?.LoadedFrames ?? [];

    public ValueTask DisposeAsync()
    {
        Reset();
        return ValueTask.CompletedTask;
    }
}
