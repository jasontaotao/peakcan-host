using System.IO;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.App.Services.HilHistory;
using static PeakCan.Host.App.Services.HilHistory.HilEvidenceSession;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class HilFailureReviewViewModel
{
    private readonly HilRunHistoryDto? _record;
    private readonly HilRunHistoryDto? _baselineRecord;
    private readonly HilEvidenceDocument? _offline;
    public bool IsOffline => _offline is not null;
    public bool IsLocal => !IsOffline;
    public string? OfflineSummary { get; }
    public string? OfflineConfiguration { get; }
    internal HilRunDetail? CurrentDetail => _current;

    internal HilFailureReviewViewModel(HilEvidenceDocument document)
    {
        _offline = document;
        var session = document.Session;
        var run = session.Run;
        Source = $"{run.Suite}  ·  {run.Mode}  ·  {run.CompletedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}";
        Baseline = run.BaselineUtc is { } time ? $"上次通过  ·  {time.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}" : "上次通过";
        EmptyReason = "请选择失败步骤。";
        OfflineSummary = $"已校验  ·  {session.Failures.Length} 项失败  ·  " +
            (session.Payloads ? "含报文 HEX" : "HEX 已隐藏");
        OfflineConfiguration = $"{run.PassedCases}/{run.TotalCases} 用例通过  ·  {run.ElapsedMs} ms\n" +
            (run.Settings is { } settings
                ? $"报文记录 {(settings.CaptureCaseLogs ? "开" : "关")}" +
                  string.Concat(settings.Channels.Select(c => $"\n{c.Name} → {c.Handle}  {c.Protocol}  {c.BaudRate}"))
                : "该条历史未记录通道配置。");
        Failures = session.Failures.Select((f, i) => new HilFailedStep(i, 0,
            new HilReviewCase(f.CaseId, f.CaseName, false, f.Reason, f.Failed is null ? [] : [f.Failed]),
            f.Failed, f.Boundary)).ToArray();
        Selected = Failures[session.SelectedFailure];
        if (session.SelectedFrame is { } frame) SelectedFrame = Selected.Frames[frame];
        if (session.Wave is not null) OpenOfflineWaves();
    }

    private string? OfflineWaveIssue()
    {
        var session = _offline!.Session;
        if (session.Wave is null) return "此包仅含步骤与关联报文。";
        var item = Failures[session.SelectedFailure];
        var frame = item.Frames[session.SelectedFrame!.Value];
        return ReferenceEquals(Selected, item) && ReferenceEquals(SelectedFrame, frame) ? null :
            $"波形在第 {session.SelectedFailure + 1} 个失败项的第 {frame.Number} 帧。";
    }

    private void OpenOfflineWaves() =>
        WaveComparison = new HilWaveComparisonViewModel(_offline!, Selected!.Title, SelectedFrame!, Baseline);

    internal HilEvidenceSession CaptureEvidence(bool includePayloads)
    {
        if (_record is null || Selected is null) throw new InvalidOperationException("请先选择本机的失败记录。");
        if (Failures.Count > MaxFailures) throw new InvalidDataException("最多支持 2000 个失败项。");
        var wave = WaveComparison?.CaptureEvidence();
        var cases = _current?.Cases.Select(c => new HilReviewCase(
            Safe(c.Id) ?? "", Safe(c.Name) ?? "", c.Passed, Safe(c.Reason),
            c.Steps.Select(s => CopyStep(s, includePayloads)!).ToArray()))
            .ToArray();
        var run = new HilEvidenceRun(Safe(_record.SuiteName)!, _record.CompletedAtUtc, Safe(_record.Mode)!,
            _record.TotalCases, _record.PassedCases, _record.FailedCases, _record.SkippedCases, _record.ElapsedMs,
            _record.Cancelled, _baselineRecord?.CompletedAtUtc, SafeSettings(_current?.Settings), cases);
        var failures = new HilEvidenceFailure[Failures.Count];
        var index = -1;
        for (var i = 0; i < Failures.Count; i++)
        {
            var item = Failures[i];
            if (ReferenceEquals(Selected, item)) index = i;
            var issue = Match(item, out _, out var previous);
            var reason = item.Step?.Kind == TestCaseStepKind.SecurityAccess ? Hidden : Safe(item.Test.Reason);
            failures[i] = new(Safe(item.Test.Id) ?? "", Safe(item.Test.Name) ?? "", reason,
                CopyStep(item.Step, includePayloads), CopyStep(previous, false), Safe(issue), item.Boundary);
        }
        int? frame = SelectedFrame is null ? null : Array.IndexOf(Selected.Step?.Frames ?? [], SelectedFrame);
        if (index < 0 || frame < 0) throw new InvalidDataException("所选失败项或报文已变化，请重新选择。");
        return new(CurrentVersion, run, failures, index, frame, includePayloads, wave);
    }
}
