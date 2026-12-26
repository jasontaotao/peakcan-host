using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.ViewModels;

internal sealed class HilTraceNavigator(TraceSessionRegistry registry, DbcService dbc,
    Func<TraceViewerViewModel?> present, Func<bool> busy, ReplayOptions? options = null)
{
    private readonly ReplayOptions _limits = options ?? ReplayOptions.Default;
    internal ReplayOptions Limits => _limits;
    internal HilWaveReader WaveReader { get; } = new(dbc, options ?? ReplayOptions.Default);

    internal async Task<string> OpenAsync(HilTraceTarget target, CancellationToken ct)
    {
        var before = registry.Sources;
        if (busy()) throw new InvalidOperationException("工作区正在加载，请稍后重试。");
        await using var file = await target.OpenVerifiedAsync(_limits, ct);
        var path = file.Name;
        var hash = target.Log.Sha256;

        TraceViewerViewModel ShowViewer()
        {
            ct.ThrowIfCancellationRequested();
            if (busy() || !registry.Sources.SequenceEqual(before))
                throw new InvalidOperationException("工作区来源已变化或正在加载，请重试。");
            var viewer = present() ?? throw new InvalidOperationException("暂时无法打开 Trace Viewer，请稍后重试。");
            if (busy() || !registry.Sources.SequenceEqual(before))
                throw new InvalidOperationException("查看器正在恢复会话，请稍后重试。");
            return viewer;
        }

        TraceViewerViewModel? viewer = null;
        var index = -1;
        // 保留用户另行修改过的解码配置，只有仍匹配运行时版本的来源才能直接复用。
        var source = before.FirstOrDefault(s => s.VerifiedSha256 == hash &&
            string.Equals(s.Path, path, StringComparison.OrdinalIgnoreCase) &&
            target.Bindings(s).All(b => s.ChannelDbcs[b.Channel] is { Shared: false } current &&
                string.Equals(current.Hash, b.Hash, StringComparison.OrdinalIgnoreCase)));
        if (source is not null)
        {
            var service = registry.GetService(source.SourceId)
                ?? throw new InvalidOperationException("日志已卸载，请重试。");
            index = target.FindFrame(service.LoadedFrames);
            viewer = ShowViewer();
        }
        else
        {
            source = await registry.LoadPreparedAsync(path, async (meta, frames) =>
            {
                index = target.FindFrame(frames);
                await TraceChannelDbcs.RestoreAsync(registry, meta, target.Bindings(meta),
                    dbc.CreateStagingClone(), [], ct);
                meta.VerifiedSha256 = hash;
                viewer = ShowViewer();
            }, ct);
        }
        return await viewer!.LocateRawFrameAsync(source, index, ct);
    }
}
