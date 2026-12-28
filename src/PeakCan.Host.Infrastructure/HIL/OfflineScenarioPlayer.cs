using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL.Offline;
using PeakCan.Host.Core;

namespace PeakCan.Host.Infrastructure.HIL;

/// <summary>把共享离线场景按时间线注入虚拟 ECU 通道。</summary>
public sealed class OfflineScenarioPlayer : IAsyncDisposable
{
    private static readonly JsonSerializerOptions MetadataJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };
    private readonly ICanChannel _channel;
    private readonly OfflineScenario _scenario;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _runTask;
    private int _disposed;

    public OfflineScenario Scenario => _scenario;
    public Task Completion => _runTask;

    private OfflineScenarioPlayer(ICanChannel channel, OfflineScenario scenario)
    {
        _channel = channel;
        _scenario = scenario;
        _runTask = RunAsync(_cts.Token);
    }

    public static OfflineScenarioPlayer Start(ICanChannel channel, string path)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("离线场景路径不能为空。", nameof(path));
        var scenario = OfflineScenarioCodec.Load(path);
        var validation = OfflineScenarioCodec.Validate(scenario);
        if (!validation.IsValid)
            throw new InvalidDataException(string.Join(" ", validation.Errors));
        return new OfflineScenarioPlayer(channel, scenario);
    }

    public static string WriteMetadata(string scenarioPath, string outputPath)
    {
        var scenario = OfflineScenarioCodec.Load(scenarioPath);
        var validation = OfflineScenarioCodec.Validate(scenario);
        if (!validation.IsValid)
            throw new InvalidDataException(string.Join(" ", validation.Errors));
        var directory = Path.GetDirectoryName(Path.GetFullPath(outputPath))
            ?? throw new InvalidDataException("报告目录无效。");
        Directory.CreateDirectory(directory);
        var metadataPath = Path.Combine(directory, "offline-scenario.metadata.json");
        var metadata = new OfflineScenarioMetadata(
            1,
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(scenarioPath))),
            scenario.Name,
            scenario.DurationMs,
            scenario.TimeScale,
            scenario.Frames.Count,
            DateTimeOffset.UtcNow,
            Path.GetFullPath(scenarioPath));
        File.WriteAllText(metadataPath, JsonSerializer.Serialize(metadata, MetadataJsonOptions));
        return metadataPath;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        foreach (var frame in OfflineScenarioCodec.Timeline(_scenario))
        {
            var targetMs = frame.AtMs / _scenario.TimeScale;
            var remainingMs = targetMs - stopwatch.Elapsed.TotalMilliseconds;
            if (remainingMs > 0)
                await Task.Delay(TimeSpan.FromMilliseconds(remainingMs), ct).ConfigureAwait(false);

            var bytes = OfflineScenarioCodec.ParseData(frame.Data);
            var format = frame.Extended ? FrameFormat.Extended : FrameFormat.Standard;
            var flags = bytes.Length > 8 ? FrameFlags.Fd : FrameFlags.None;
            var canFrame = new CanFrame(
                new CanId(frame.Id, format),
                bytes,
                flags,
                _channel.Id,
                Timestamp.FromMicroseconds((ulong)frame.AtMs * 1000UL),
                FrameSource.Environment);
            var result = await _channel.WriteAsync(canFrame, ct).ConfigureAwait(false);
            if (!result.IsSuccess)
                throw new IOException($"离线场景帧注入失败：{result.Error?.Message ?? "通道不可用"}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _cts.Cancel();
        try { await _runTask.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        _cts.Dispose();
    }

    public void ThrowIfFailed()
    {
        if (!_runTask.IsFaulted) return;
        throw _runTask.Exception?.GetBaseException() ?? new IOException("离线场景执行失败。");
    }
}
