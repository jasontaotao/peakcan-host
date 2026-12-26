using System.IO;
using PeakCan.HIL.Core.HIL;

namespace PeakCan.Host.App.Services.HilHistory;

// 证据只包含本次复盘可见的内容。禁止将运行请求、日志对象或本机文件引用加入交换格式。
internal sealed record HilEvidenceRun(string Suite, DateTime CompletedUtc, string Mode, int TotalCases,
    int PassedCases, int FailedCases, int SkippedCases, int ElapsedMs, bool Cancelled, DateTime? BaselineUtc,
    HilReviewSettings? Settings);

internal sealed record HilEvidenceFailure(string CaseId, string CaseName, string? Reason, HilReviewStep? Failed,
    HilReviewStep? Previous, string? Issue, HilEvidenceBoundary? Boundary);

internal sealed record HilEvidenceBoundary(long StartUs, long EndUs, bool FromFirstFrame)
{
    internal static HilEvidenceBoundary? From(HilWaveStep? step) => step is null
        ? null : new(step.StartUs, step.EndUs, step.FromFirstFrame);
}

internal sealed record HilEvidenceSession(int Version, HilEvidenceRun Run, HilEvidenceFailure[] Failures,
    int SelectedFailure, int? SelectedFrame, bool Payloads, HilEvidenceWave? Wave)
{
    internal const int CurrentVersion = 1;
    internal const int MaxFailures = 2000;
    internal const int MaxText = 2048;
    internal const string Hidden = "已隐藏";

    internal HilEvidenceDocument Review(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Version != CurrentVersion) throw new InvalidDataException("不支持此证据包版本。");
        if (Run is null || string.IsNullOrWhiteSpace(Run.Suite) || string.IsNullOrWhiteSpace(Run.Mode) ||
            Run.TotalCases < 0 || Run.PassedCases < 0 || Run.FailedCases < 0 || Run.SkippedCases < 0 ||
            Run.ElapsedMs < 0 || Run.Settings is { } settings && (settings.Channels is null or { Length: > 256 } ||
                settings.Channels.Any(c => c?.Name is null || c.Handle is null)) ||
            Failures is not { Length: > 0 and <= MaxFailures } || (uint)SelectedFailure >= Failures.Length)
            throw new InvalidDataException("运行摘要或失败列表无效，最多支持 2000 个失败项。");

        foreach (var item in Failures)
        {
            if (item?.CaseId is null || item.CaseName is null ||
                item.Failed is { } failed && (failed.Status != StepStatus.Failed || !ValidStep(failed, Payloads)) ||
                item.Boundary is { } span && (item.Failed is null || span.StartUs > span.EndUs) ||
                item.Previous is null && string.IsNullOrWhiteSpace(item.Issue) ||
                item.Previous is { } previous && (item.Issue is not null || previous.Status != StepStatus.Passed ||
                    !ValidStep(previous, false) || previous.Frames.Length != 0 || Run.BaselineUtc is null ||
                    item.Failed?.SamePosition(previous) != true || previous.Expected != item.Failed.Expected))
                throw new InvalidDataException("失败步骤或通过基线无效。");
        }
        var target = Failures[SelectedFailure];
        if (SelectedFrame is { } i && (target.Failed is null || (uint)i >= target.Failed.Frames.Length))
            throw new InvalidDataException("选中的报文不存在。");
        if (Wave is null) return new(this, null);
        if (SelectedFrame is null || target.Previous is null)
            throw new InvalidDataException("波形缺少关联报文或基线。");
        var pair = Wave.Restore(target.Failed!, target.Previous);
        var result = pair.Compare(Wave.Alignment, Wave.OffsetUs, Wave.Tolerance, ct);
        if (Wave.Focus < -1 || Wave.Focus >= result.Differences.Count)
            throw new InvalidDataException("所选超差区间不存在。");
        return new(this, result);
    }

    internal static bool ValidStep(HilReviewStep step, bool payloads)
    {
        if (!Enum.IsDefined(step.Status) || !Enum.IsDefined(step.Kind) || step.ElapsedMs < 0 ||
            step.Frames is not { Length: <= 50 }) return false;
        var handle = HilReviewStep.ParseHandle(step.Port);
        for (var i = 0; i < step.Frames.Length; i++)
        {
            var f = step.Frames[i];
            if (f is null || f.Number != i + 1 || f.Flags is null || f.Hex is null ||
                handle is not null && f.Handle != handle || f.Id > (f.Extended ? 0x1FFF_FFFFu : 0x7FFu) ||
                (payloads ? !ValidHex(f.Hex) : f.Hex != Hidden)) return false;
        }
        return true;
    }

    private static bool ValidHex(string hex)
    {
        if (hex.Length == 0) return true;
        if (hex.Length > 191 || hex.Length % 3 != 2) return false;
        for (var i = 0; i < hex.Length; i++)
            if (i % 3 == 2 ? hex[i] != ' ' : !char.IsAsciiHexDigit(hex[i])) return false;
        return true;
    }

    // 消息可能来自测试脚本或异常。遇到路径、凭据标记时整段隐藏，避免遗漏多行值。
    private static readonly string[] Sensitive = [@"\", ":/", "//", "password", "secret", "token", "key=",
        "key:", "key =", "key :", "api_key", "api-key", "entropy", "authorization", "密码", "密钥", "口令", "凭据"];
    internal static string? Safe(string? text) => text is null ? null :
        text.Length > MaxText || text.StartsWith('/') || text.Contains(" /", StringComparison.Ordinal) || Sensitive.Any(s => text.Contains(s, StringComparison.OrdinalIgnoreCase))
            ? Hidden : text;

    internal static HilReviewSettings? SafeSettings(HilReviewSettings? settings) => settings is null ? null :
        settings with { Channels = settings.Channels.Select(c => new HilReviewBus(
            Safe(c.Name)!, Safe(c.Handle)!, c.Fd, Safe(c.BaudRate))).ToArray() };

    internal static HilReviewStep? CopyStep(HilReviewStep? step, bool payloads, bool marker = false)
    {
        if (step is null) return null;
        var confidential = step.Kind == TestCaseStepKind.SecurityAccess;
        return step with
        {
            Path = Safe(step.Path), Label = Safe(step.Label), Channel = Safe(step.Channel), Port = Safe(step.Port),
            Expected = marker ? null : confidential ? Hidden : Safe(step.Expected),
            // 时间轴只需要区分“收到响应”和“未收到”，不携带其他步骤的测量值。
            Actual = marker ? step.Kind == TestCaseStepKind.AssertResponseTime && step.Actual is not null ? Hidden : null
                : confidential ? Hidden : Safe(step.Actual),
            Message = marker && step.Status != StepStatus.Failed ? null : confidential ? Hidden : Safe(step.Message),
            Frames = marker ? [] : step.Frames.Select(f => f with { Flags = Safe(f.Flags)!, Hex = payloads ? f.Hex : Hidden }).ToArray()
        };
    }
}

internal sealed record HilEvidenceDocument(HilEvidenceSession Session, HilWaveResult? Result);

// JSON null 明确表示信号缺口，离线重算不能把它补成零。
internal readonly record struct HilEvidencePoint(long Us, double? Value);

internal sealed record HilEvidenceSeries(HilEvidencePoint[] Points, HilWaveStep[] Steps)
{
    private const int Limit = 100_000;
    internal const long MaxUs = 1_000_000_000_000_000;

    internal static HilEvidenceSeries Capture(HilWaveSeries source)
    {
        if (source.Steps.Count > 5000) throw new InvalidDataException("时间轴超过 5000 个步骤，请返回报文后导出。");
        if (source.Points.Count > Limit) throw new InvalidDataException("单侧波形超过 10 万点，请返回报文后导出步骤。");
        return new(source.Points.Select(p => new HilEvidencePoint(p.Us, double.IsFinite(p.Value) ? p.Value : null)).ToArray(),
            source.Steps.Select(s => s with { Step = HilEvidenceSession.CopyStep(s.Step, false, marker: true)! }).ToArray());
    }

    internal HilWaveSeries Restore(HilReviewStep target)
    {
        if (Points is not { Length: > 0 and <= Limit } || Steps is not { Length: <= 5000 } ||
            Steps.Any(s => s?.Step is null || s.StartUs > s.EndUs || s.StartUs < -MaxUs || s.EndUs > MaxUs ||
                !HilEvidenceSession.ValidStep(s.Step, false) || s.Step.Frames.Length > 0 ||
                s.Selected && (!target.SamePosition(s.Step) || target.Status != s.Step.Status)) ||
            Steps.Count(s => s.Selected) > 1)
            throw new InvalidDataException("波形采样数或步骤边界无效。");
        var samples = new HilSample[Points.Length];
        for (var i = 0; i < Points.Length; i++)
        {
            var point = Points[i];
            if (point.Us is < -MaxUs or > MaxUs || i > 0 && point.Us <= Points[i - 1].Us ||
                point.Value is { } value && !double.IsFinite(value))
                throw new InvalidDataException("波形时间顺序或采样值无效。");
            samples[i] = new(point.Us, point.Value ?? double.NaN);
        }
        if (!samples.Any(p => double.IsFinite(p.Value))) throw new InvalidDataException("没有有效信号样本。");
        return new(samples) { Steps = Steps };
    }
}

internal sealed record HilEvidenceWave(string Signal, string Unit, long AnchorUs, HilWaveAlignment Alignment,
    long OffsetUs, double Tolerance, int Focus, HilEvidenceSeries Failed, HilEvidenceSeries Passed)
{
    internal HilWavePair Restore(HilReviewStep failed, HilReviewStep passed)
    {
        if (string.IsNullOrWhiteSpace(Signal) || Unit is null || Failed is null || Passed is null ||
            !Enum.IsDefined(Alignment) || OffsetUs is < -HilEvidenceSeries.MaxUs or > HilEvidenceSeries.MaxUs ||
            !double.IsFinite(Tolerance) || Tolerance < 0)
            throw new InvalidDataException("波形对比参数无效。");
        var pair = new HilWavePair(Signal, AnchorUs, Failed.Restore(failed), Passed.Restore(passed));
        if (pair.Failed.ValueAt(AnchorUs) is null || Alignment == HilWaveAlignment.Step && !pair.CanAlignStep)
            throw new InvalidDataException("波形锚点或对齐步骤缺失。");
        return pair;
    }
}
