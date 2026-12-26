using System.IO;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Regression;
using static PeakCan.Host.App.Services.HilHistory.HilEvidenceSession;

namespace PeakCan.Host.App.Services.HilHistory;

// 导出时冻结选择与已经应用的波形，在后台复制窗口。运行目录、DBC 和日志对象均不进入证据格式。
internal sealed record HilTimingExport(string Title, string Location, HilTimingAnalysis Analysis,
    HilRegressionPolicy Policy, HilMessageKey? Message, HilTimingSelection? Selection, bool Payloads,
    HilWaveResult? Result, string? Signal, string? Unit, double Tolerance)
{
    internal HilTimingEvidence Capture(CancellationToken ct)
    {
        HilTimingSide Copy(HilTimingWindow window)
        {
            var frames = new HilTimingSample[window.Frames.Length];
            for (var i = 0; i < frames.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var frame = window.Frames[i];
                frames[i] = new(frame.OffsetUs, frame.Key.Id, frame.Key.Extended,
                    Enum.Parse<FrameFlags>(frame.Frame.Flags), Payloads ? frame.Frame.Hex : null);
            }
            // 只保留步骤定位和计时，不携带执行器的自由文本、完整路径或测量原文。
            var run = window.Origin;
            var origin = new HilTimingOrigin(Safe(run.Suite)!, Safe(run.Mode)!, run.CompletedUtc);
            return new(Safe(window.Label)!, origin, CopyStep(window.Step, false, marker: true)!, window.Bounds, frames);
        }

        var wave = Result is null ? null : new HilTimingWave(Safe(Signal)!, Safe(Unit) ?? "", Tolerance,
            HilEvidenceSeries.Capture(Result.Failed).Points, HilEvidenceSeries.Capture(Result.Passed).Points);
        return new(HilTimingEvidence.CurrentVersion, Safe(Title)!, Safe(Location)!, Policy.MinMs, Policy.MinPercent,
            Payloads, Copy(Analysis.Current), Analysis.Reference is null ? null : Copy(Analysis.Reference),
            Message, Selection, wave);
    }
}

internal sealed record HilTimingSelection(bool Primary, int Number);
internal readonly record struct HilTimingSample(long OffsetUs, uint Id, bool Extended, FrameFlags Flags, string? Hex);

internal sealed record HilTimingSide(string Label, HilTimingOrigin Origin, HilReviewStep Step, HilStepTiming Bounds,
    HilTimingSample[] Frames)
{
    internal HilTimingWindow Restore(bool payloads, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(Label) || Origin is null || string.IsNullOrWhiteSpace(Origin.Suite) ||
            string.IsNullOrWhiteSpace(Origin.Mode) || Origin.CompletedUtc.Kind != DateTimeKind.Utc ||
            Step is null || !ValidStep(Step, false) || Step.Message is not null || Step.Expected is not null ||
            Step.Actual is not (null or Hidden) ||
            Step.Status != StepStatus.Passed || Step.Frames.Length != 0 || Step.Kind is TestCaseStepKind.SecurityAccess
                or TestCaseStepKind.If or TestCaseStepKind.Repeat or TestCaseStepKind.Loop ||
            Frames is null or { Length: > HilTimingWindowReader.MaxFrames } || Bounds is null ||
            Bounds.EndUs < Bounds.StartUs || Bounds.EndUs - Bounds.StartUs > HilEvidenceSeries.MaxUs ||
            HilReviewStep.ParseHandle(Step.Port) is { } handle && handle != Bounds.Handle)
            throw new InvalidDataException("耗时证据的步骤、端口或接收边界无效。");

        var end = (long)(Bounds.EndUs - Bounds.StartUs);
        var last = new Dictionary<HilMessageKey, long>();
        var frames = new HilTimedFrame[Frames.Length];
        const FrameFlags allowed = FrameFlags.Fd | FrameFlags.BitRateSwitch | FrameFlags.ErrorStateIndicator;
        for (var i = 0; i < Frames.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var f = Frames[i];
            if (f.OffsetUs < 0 || f.OffsetUs > end || f.OffsetUs == 0 && !Bounds.FromFirstFrame ||
                i > 0 && (Frames[i - 1].OffsetUs > f.OffsetUs ||
                    Frames[i - 1].OffsetUs == f.OffsetUs && (f.OffsetUs == 0 || f.OffsetUs == end)) ||
                !ValidId(f.Id, f.Extended) || (f.Flags & ~allowed) != 0 ||
                (payloads ? f.Hex is null || !ValidHex(f.Hex) : f.Hex is not null))
                throw new InvalidDataException("窗口内报文的时序、格式或 HEX 与导出选项不符。");
            var key = new HilMessageKey(f.Id, f.Extended, (f.Flags & FrameFlags.Fd) != 0);
            long? interval = last.TryGetValue(key, out var previous) ? f.OffsetUs - previous : null;
            last[key] = f.OffsetUs;
            var raw = new HilReviewFrame(i + 1, Bounds.StartUs + (ulong)f.OffsetUs, Bounds.Handle,
                f.Id, f.Extended, f.Flags.ToString(), f.Hex ?? Hidden);
            // 离线模式没有解码通道。HEX 仅供查看，波形只使用包内已解码的样本。
            frames[i] = new(key, f.OffsetUs, interval, raw, []);
        }
        var window = new HilTimingWindow(Label, Origin, null, null, Bounds, Step, frames);
        if (Bounds.Traffic is { } traffic &&
            (!ValidId(traffic.Id, traffic.Extended) || traffic.SendUs != window.SendUs ||
             traffic.Response is { } response && (Step.Kind != TestCaseStepKind.AssertResponseTime ||
                !ValidId(response.RequestId, response.RequestExtended) || response.AfterUs < 0 ||
                response.AfterUs >= (Step.ElapsedMs + 1L) * 1000)))
            throw new InvalidDataException("耗时证据中的调用计时或报文标识无效。");
        return window;
    }

    private static bool ValidId(uint id, bool extended) => id <= (extended ? 0x1FFF_FFFFu : 0x7FFu);
}

internal sealed record HilTimingWave(string Signal, string Unit, double Tolerance,
    HilEvidencePoint[] Current, HilEvidencePoint[] Reference)
{
    internal HilWaveResult Restore(HilTimingWindow a, HilTimingWindow b, HilTimingMessage message, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(Signal) || Unit is null || !double.IsFinite(Tolerance) || Tolerance < 0)
            throw new InvalidDataException("信号名称或容差无效。");
        var pair = new HilWavePair(Signal, 0, Series(a, message.Current, Current), Series(b, message.Reference, Reference));
        return pair.Compare(HilWaveAlignment.Step, 0, Tolerance, ct);
    }

    private static HilWaveSeries Series(HilTimingWindow window, HilIntervalStats stats, HilEvidencePoint[] points)
    {
        var bounds = window.Bounds;
        var step = new HilWaveStep(window.Step, 0, (long)(bounds.EndUs - bounds.StartUs), true, bounds.FromFirstFrame);
        var series = new HilEvidenceSeries(points, [step]).Restore(window.Step);
        // 允许标称周期触发的空值断点。有效值必须能追溯到所选报文，帧的时刻不能被跳过。
        var times = stats.Frames.Select(f => f.OffsetUs).ToHashSet();
        if (stats.Frames.Length < 2 || series.First != stats.Frames[0].OffsetUs || series.Last != stats.Frames[^1].OffsetUs ||
            points.Any(p => !times.Remove(p.Us) && p.Value.HasValue) || times.Count != 0)
            throw new InvalidDataException("信号样本与步骤内的源帧不匹配。");
        return series;
    }
}

internal sealed record HilTimingEvidence(int Version, string Title, string Location, int MinMs, int MinPercent,
    bool Payloads, HilTimingSide Current, HilTimingSide? Reference, HilMessageKey? Message,
    HilTimingSelection? Selection, HilTimingWave? Wave)
{
    internal const int CurrentVersion = 1;

    internal HilTimingDocument Review(CancellationToken ct, bool selectFirst = false)
    {
        ct.ThrowIfCancellationRequested();
        if (Version != CurrentVersion || string.IsNullOrWhiteSpace(Title) || Location is null ||
            MinMs < 0 || MinPercent < 0 || Current is null)
            throw new InvalidDataException("耗时证据的版本、标题或阈值无效。");
        var a = Current.Restore(Payloads, ct);
        var b = Reference?.Restore(Payloads, ct);
        if (b is not null && (a.Bounds.Handle != b.Bounds.Handle || !a.Step.SamePosition(b.Step) ||
            a.Label == b.Label || a.Origin.CompletedUtc < b.Origin.CompletedUtc ||
            !string.Equals(a.Origin.Suite, b.Origin.Suite, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(a.Origin.Mode, b.Origin.Mode, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("本轮与对照轮的步骤或端口不匹配。");
        var policy = new HilRegressionPolicy(MinMs, MinPercent);
        var analysis = HilTimingAnalysis.Compare(a, b, policy, b is null ? "证据包未附对照轮" : null);
        if (selectFirst && analysis.Messages.Length > 0)
        {
            var first = analysis.Messages[0];
            return new(this with { Message = first.Key }, policy, analysis, first, null);
        }
        var message = analysis.Messages.SingleOrDefault(m => m.Key == Message);
        if (Message.HasValue != (analysis.Messages.Length > 0) || Message.HasValue && message is null)
            throw new InvalidDataException("证据包内没有所选报文。");
        if (Selection is { } item)
        {
            var frames = item.Primary ? a.Frames : b?.Frames;
            if (frames is null || item.Number <= 0 || item.Number > frames.Length ||
                frames[item.Number - 1].Key != Message)
                throw new InvalidDataException("选中帧与报文或轮次不符。");
        }
        if (Wave is not null && (b is null || message is null || Selection is not { Primary: true }))
            throw new InvalidDataException("波形缺少本轮源帧或对照轮。");
        return new(this, policy, analysis, message, Wave?.Restore(a, b!, message!, ct));
    }
}

internal sealed record HilTimingDocument(HilTimingEvidence Session, HilRegressionPolicy Policy,
    HilTimingAnalysis Analysis, HilTimingMessage? Message, HilWaveResult? Result) : HilImportedEvidence;
