using System.Text.Json;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;

namespace PeakCan.Host.Core.HIL.Regression;

internal sealed record HilCiRunInfo(Guid Id, DateTime CompletedUtc, int Total, int Passed, int ElapsedMs);

internal sealed record HilCiStepEvidence(HilRegressionKey Key, Guid Run, int? ElapsedMs, Guid? Reference,
    HilCiFailureInfo? Failure, HilStepTiming? Window, HilCiFrame[] Frames, FaultAction? FaultAction = null);

// 一份诊断共用一组运行摘要。证据仅包含命中项和它们引用的通过步骤，不复制快照或日志路径。
internal sealed record HilCiEvidence(HilCiDiagnosis Diagnosis, bool Payloads, HilCiRunInfo[] Runs, HilCiStepEvidence[] Steps)
{
    private static readonly JsonSerializerOptions Options = new(HilCiDiagnosisFile.Options) { WriteIndented = false };
    private readonly Dictionary<(HilRegressionKey, Guid), HilCiStepEvidence> _index = [];

    internal HilCiStepEvidence Find(HilCiFinding item, int round) =>
        _index[(new(item.CaseId, item.Step), Diagnosis.Periods[^1].RunIds[round - 1])];

    internal HilCiStepEvidence? Prior(HilCiStepEvidence step) =>
        step.Reference is { } id ? _index[(step.Key, id)] : null;

    internal void Write(Stream output, byte[] html)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(this, Options);
        HilEvidenceZip.Write(output, HilEvidenceZip.CiFormat, 1, json, html);
    }

    internal static HilCiEvidence Read(byte[] json, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("diagnosis", out var diagnosis))
            throw new InvalidDataException("缺少 CI 诊断。");
        var evidence = root.Deserialize<HilCiEvidence>(Options) ?? throw Invalid();
        HilCiDiagnosisFile.Validate(diagnosis, evidence.Diagnosis, ct);
        evidence.Validate(ct);
        return evidence;
    }

    private static InvalidDataException Invalid() => new("CI 证据与命中步骤、运行或对照轮不一致。");

    internal void Validate(CancellationToken ct)
    {
        var target = Diagnosis.Periods[^1];
        var offset = Diagnosis.BaselineRunIds.Length;
        var ids = Diagnosis.BaselineRunIds.Concat(target.RunIds).ToArray();
        if (Runs.Length != ids.Length) throw Invalid();
        var positions = new Dictionary<Guid, int>();
        for (var i = 0; i < ids.Length; i++)
        {
            if (Runs[i] is not { Total: > 0, Passed: >= 0, ElapsedMs: >= 0 } run || run.Id != ids[i] ||
                run.Passed > run.Total || run.CompletedUtc.Kind != DateTimeKind.Utc ||
                i > 0 && run.CompletedUtc < Runs[i - 1].CompletedUtc)
                throw Invalid();
            positions.Add(run.Id, i);
        }
        if (Runs[^1].CompletedUtc != target.CompletedUtc || Diagnosis.Periods.Length > 1 &&
            (Runs[offset].CompletedUtc < Diagnosis.Periods[^2].CompletedUtc ||
             Runs[offset - 1].CompletedUtc > Diagnosis.Periods[0].CompletedUtc)) throw Invalid();

        _index.Clear();
        foreach (var step in Steps)
        {
            ct.ThrowIfCancellationRequested();
            if (step is null || step.ElapsedMs < 0 || !_index.TryAdd((step.Key, step.Run), step)) throw Invalid();
            if (step.FaultAction is { } fault && (step.Key.Step is not { Kind: TestCaseStepKind.InjectFault } ||
                !Enum.IsDefined(fault.Type) || !Enum.IsDefined(fault.Direction))) throw Invalid();
        }
        var used = new HashSet<HilCiStepEvidence>();
        foreach (var item in Diagnosis.Findings)
        foreach (var hit in item.Hits)
        {
            ct.ThrowIfCancellationRequested();
            var id = target.RunIds[hit.Round - 1];
            var timing = item.Current!.Timing;
            if (!_index.TryGetValue((new(item.CaseId, item.Step), id), out var step) ||
                step.ElapsedMs != hit.ElapsedMs || timing && Diagnosis.InputsChanged || item.Step is { Kind: TestCaseStepKind.SecurityAccess } ||
                !timing && Runs[positions[id]].Total == Runs[positions[id]].Passed)
                throw Invalid();
            used.Add(step);
            ValidateFrames(step, timing, false, ct);

            if (step.Reference is not { } prior) continue;
            if (item.Step is null || !positions.TryGetValue(prior, out var p) || p >= positions[id] ||
                p < offset && Diagnosis.InputsChanged || Runs[p].Total != Runs[p].Passed ||
                item.Hits.Any(h => target.RunIds[h.Round - 1] == prior) ||
                !_index.TryGetValue((step.Key, prior), out var before) || before.ElapsedMs is null ||
                before.Reference is not null || timing && (before.Window is null || before.Window.Handle != step.Window?.Handle))
                throw Invalid();
            if (used.Add(before)) ValidateFrames(before, timing, true, ct);
        }
        if (used.Count != Steps.Length) throw Invalid();
    }

    private void ValidateFrames(HilCiStepEvidence step, bool timing, bool prior, CancellationToken ct)
    {
        var port = HilStepPosition.ParseHandle(step.Key.Step?.Port);
        if (step.Failure is { } failure && (timing || prior || step.Key.Step is null ||
            failure.Requested is < 0 or > 50 || step.Frames.Length > failure.Requested)) throw Invalid();
        if (step.Window is { } bounds)
        {
            if (!timing || step.Failure is not null || bounds.EndUs < bounds.StartUs ||
                bounds.EndUs - bounds.StartUs > 1_000_000_000_000_000 || port.HasValue && port != bounds.Handle ||
                step.Frames.Length > HilTraceFile.MaxWindowFrames ||
                step.Key.Step is null or { Kind: TestCaseStepKind.If or TestCaseStepKind.Repeat or TestCaseStepKind.Loop })
                throw Invalid();
            if (bounds.Traffic is { } traffic)
            {
                var end = (step.ElapsedMs!.Value + 1L) * 1000;
                if (!ValidId(traffic.Id, traffic.Extended) || traffic.SendUs is { } sent &&
                    (step.Key.Step.Value.Kind is not (TestCaseStepKind.SendFrame or TestCaseStepKind.AssertResponseTime) ||
                     sent < 0 || sent >= end) || traffic.Response is { } response &&
                    (step.Key.Step.Value.Kind != TestCaseStepKind.AssertResponseTime ||
                     !ValidId(response.RequestId, response.RequestExtended) || response.AfterUs < 0 ||
                     response.AfterUs >= end || response.Handle != bounds.Handle)) throw Invalid();
            }
        }
        else if (step.Failure is null && step.Frames.Length != 0) throw Invalid();

        for (var i = 0; i < step.Frames.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var f = step.Frames[i];
            if (!ValidId(f.Id, f.Extended) || port.HasValue && f.Handle != port ||
                (Payloads ? f.Hex is null || !HilEvidenceZip.ValidHex(f.Hex) : f.Hex is not null)) throw Invalid();
            if (step.Window is not { } window) continue;
            const FrameFlags allowed = FrameFlags.Fd | FrameFlags.BitRateSwitch | FrameFlags.ErrorStateIndicator;
            if (f.Handle != window.Handle || (f.Flags & ~allowed) != 0 || f.Us > window.EndUs ||
                f.Us < window.StartUs || f.Us == window.StartUs && !window.FromFirstFrame ||
                i > 0 && (f.Us < step.Frames[i - 1].Us || f.Us == step.Frames[i - 1].Us &&
                    (f.Us == window.StartUs || f.Us == window.EndUs))) throw Invalid();
        }
    }

    private static bool ValidId(uint id, bool extended) => id <= (extended ? 0x1FFF_FFFFu : 0x7FFu);
}
