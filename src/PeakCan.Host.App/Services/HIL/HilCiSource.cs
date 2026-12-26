using System.IO;
using System.Security.Cryptography;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Regression;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.Services.HilHistory;

internal sealed record HilCiRun(HilRunHistoryDto Record, HilRunDetail Detail, string Label);
internal sealed record HilCiReview(HilCiRun Current, HilCiRun? Reference, HilTimingAnalysis? Timing);

// 只有显式选择目标快照后才允许读取本机历史或配套 ASC。报告中没有可执行命令或可跟随的文件路径。
internal sealed class HilCiSource
{
    private readonly HilRegressionBatch _target;
    private readonly HilCiCapture? _capture;
    private readonly string _folder;
    private readonly HilRunHistoryDto?[] _local;
    private readonly HilRunHistoryStore? _store;

    private HilCiSource(HilRegressionBatch target, HilCiCapture? capture, string folder,
        HilRunHistoryDto?[] local, HilRunHistoryStore? store)
        => (_target, _capture, _folder, _local, _store) = (target, capture, folder, local, store);

    internal string Coverage => $"已关联 {_target.Runs.Length} 轮 · 本机明细 {_local.Count(r => r is not null)} 轮" +
        (_capture is null ? " · 未附 CI 日志" : $" · 附 ASC 的用例 {_capture.Runs.Sum(r => r.Count(l => l is not null))} 个");

    internal static HilCiSource Link(string path, HilCiDiagnosis report, IReadOnlyList<HilRunHistoryDto> history,
        HilRunHistoryStore? store, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        using var file = File.OpenRead(path);
        var batch = HilRegressionBatch.Read(file);
        var target = report.Periods[^1];
        if (batch.Scope != report.Scope || batch.Version != target.Version || batch.Fingerprint != report.TargetFingerprint ||
            batch.Runs[^1].CompletedUtc != target.CompletedUtc || !batch.Runs.Select(r => r.Id).SequenceEqual(target.RunIds) ||
            report.Periods.Length > 1 && batch.Runs[0].CompletedUtc < report.Periods[^2].CompletedUtc)
            throw new InvalidDataException("请选择生成本报告的目标快照，套件、版本、输入或运行顺序不一致。");
        VerifyHits(batch, report, ct);

        var local = new HilRunHistoryDto?[batch.Runs.Length];
        for (var i = 0; i < batch.Runs.Length; i++)
        {
            var run = batch.Runs[i];
            var candidates = history.Where(r => r.DetailId == run.Id).Take(2).ToArray();
            if (candidates.Length == 1 && HilRunHistoryStore.MatchesRun(candidates[0], batch.Scope, run))
                local[i] = candidates[0];
        }
        var folder = path + ".logs";
        HilCiCapture? capture = null;
        if (Directory.Exists(folder))
        {
            if (Path.GetPathRoot(folder)?.Length != 3 || File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("请选择本地快照和原始日志目录。");
            var indexPath = Path.Combine(folder, HilCiCapture.IndexName);
            if (File.GetAttributes(indexPath).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("报文索引不能是链接。");
            file.Position = 0;
            using var index = File.OpenRead(indexPath);
            capture = HilCiCapture.Read(index, batch, Convert.ToHexString(SHA256.HashData(file)));
        }
        return new(batch, capture, folder, local, store);
    }

    private static void VerifyHits(HilRegressionBatch batch, HilCiDiagnosis report, CancellationToken ct)
    {
        var active = report.Findings.Where(f => f.Hits.Length > 0).ToArray();
        var expected = new Dictionary<HilCiFinding, string?>();
        for (var i = 0; i < batch.Runs.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var cases = batch.Runs[i].Cases.ToLookup(c => c.Id);
            var steps = batch.Runs[i].Cases.SelectMany(c => c.Steps.Select(s => (c.Id, Step: s)))
                .ToLookup(p => (p.Id, p.Step.Position), p => p.Step);
            foreach (var item in active)
            {
                if (cases[item.CaseId].Take(2).Count() != 1) throw Mismatch();
                var hit = item.Hits.FirstOrDefault(h => h.Round == i + 1);
                var test = cases[item.CaseId].First();
                if (item.Step is not { } position)
                {
                    if (test.Passed == (hit is not null) || test.Steps.Any(s => s.Status == StepStatus.Failed))
                        throw Mismatch();
                    continue;
                }
                var matches = steps[(item.CaseId, position)].Take(2).ToArray();
                if (matches.Length != 1 || matches[0].IsRedacted ||
                    matches[0].Status is not (StepStatus.Passed or StepStatus.Failed)) throw Mismatch();
                var step = matches[0];
                if (!expected.TryAdd(item, step.Expected) && expected[item] != step.Expected) throw Mismatch();
                bool triggered;
                if (item.Current!.Timing)
                {
                    if (step.Status != StepStatus.Passed || report.InputsChanged) throw Mismatch();
                    triggered = HilRegressionResult.ExceedsThreshold(item.Current.BaselineP50Ms!.Value,
                        step.ElapsedMs, report.Policy.MinMs, report.Policy.MinPercent);
                }
                else triggered = step.Status == StepStatus.Failed;
                if (triggered != (hit is not null) || hit is not null && hit.ElapsedMs != step.ElapsedMs) throw Mismatch();
            }
        }
        static InvalidDataException Mismatch() => new("目标快照的用例、步骤、状态或命中耗时与诊断不一致。");
    }

    internal bool Available(HilCiFinding item, int round)
    {
        var i = round - 1;
        var test = Array.FindIndex(_target.Runs[i].Cases, c => c.Id == item.CaseId);
        if (test < 0) return false;
        var steps = _target.Runs[i].Cases[test].Steps;
        var step = Array.FindIndex(steps, s => s.Position == item.Step);
        if (item.Step is not null && (step < 0 || steps[step].Actual == HilReportText.Hidden)) return false;
        if (_local[i] is { } local) return !item.Current!.Timing || !string.IsNullOrEmpty(local.CaseLogDirectory);
        if (_capture is null || item.Step is null || _capture.Runs[i][test] is not { } log) return false;
        return item.Current!.Timing ? log.Steps?.ContainsKey(step) == true :
            _capture.Failures[i].Any(f => f.Case == test && f.Step == step);
    }

    internal async Task<HilCiReview> ReviewAsync(HilCiFinding item, int round, HilRegressionPolicy policy,
        ReplayOptions limits, CancellationToken ct)
    {
        var i = round - 1;
        var current = Resolve(i, item.CaseId) ?? throw new InvalidDataException("本轮明细已过期或与快照不符。");
        HilCiRun? prior = null;
        // 只在目标内挑选之前整轮通过的样本，优先未超阈轮。历史统计不是原始对照。
        if (item.Step is not null)
        {
            foreach (var n in Enumerable.Range(0, i).Reverse().OrderBy(n => item.Hits.Any(h => h.Round == n + 1)))
            {
                ct.ThrowIfCancellationRequested();
                if (_target.Runs[n].Cases.Any(c => !c.Passed) || Resolve(n, item.CaseId) is not { } candidate) continue;
                prior = candidate;
                break;
            }
        }
        if (item.Current!.Timing)
        {
            var analysis = await HilTimingAnalysis.ReadAsync(new(item.CaseId, item.Step), policy, current.Label,
                current.Record, current.Detail, prior?.Label, prior?.Record, prior?.Detail, limits, ct).ConfigureAwait(false);
            return new(current, prior, analysis);
        }

        if (_local[i] is null)
            await LoadFailureFramesAsync(current, i, item, limits, ct).ConfigureAwait(false);
        return new(current, prior, null);
    }

    private HilCiRun? Resolve(int i, string caseId)
    {
        var run = _target.Runs[i];
        var label = $"CI 第 {i + 1} 轮";
        if (_local[i] is { } record)
            return _store?.ReadMatchingDetail(record, run) is { } detail ? new(record, detail, label) : null;
        if (_capture is null) return null;
        var caseIndex = Array.FindIndex(run.Cases, test => test.Id == caseId);
        if (_capture.Runs[i][caseIndex] is { } selectedLog)
        {
            var path = Path.Combine(_folder, selectedLog.FileName);
            if (File.GetAttributes(_folder).HasFlag(FileAttributes.ReparsePoint) ||
                new FileInfo(path).LinkTarget is not null)
                throw new InvalidDataException("请使用原始 ASC 文件和目录，不能通过链接读取。");
        }
        var cases = run.Cases.Select((c, j) => new HilReviewCase(c.Id, c.Name, c.Passed, null, c.Steps.Select(step =>
        {
            var p = step.Position;
            return new HilReviewStep(p.Index, p.Path, p.Iteration, p.Kind, p.Label, step.Status, p.Channel, p.Port,
                step.ElapsedMs, step.Expected, step.Actual, null, [], false);
        }).ToArray(), _capture.Runs[i][j])).ToArray();
        var pass = cases.Count(c => c.Passed);
        var info = new HilRunHistoryDto(run.CompletedUtc, "CI 目标快照", "CI", pass == cases.Length, cases.Length,
            pass, cases.Length - pass, 0, run.ElapsedMs, false, null, null, _folder) { DetailId = run.Id };
        return new(info, new(run.Id, new(run.Fingerprint, null), cases), label);
    }

    private async Task LoadFailureFramesAsync(HilCiRun run, int i, HilCiFinding finding,
        ReplayOptions limits, CancellationToken ct)
    {
        var testIndex = Array.FindIndex(run.Detail.Cases, c => c.Id == finding.CaseId);
        var test = run.Detail.Cases[testIndex];
        var stepIndex = Array.FindIndex(test.Steps, s => s.Position == finding.Step);
        var step = test.Steps[stepIndex];
        var failure = _capture!.Failures[i].Single(f => f.Case == testIndex && f.Step == stepIndex);
        var file = new HilTraceFile(_folder, test.Log!);
        var port = HilReviewStep.ParseHandle(step.Port);
        var recent = failure.Recent.Where(f => port is null || f.Handle == port).ToArray();
        var channels = recent.Select(f => f.Handle).Distinct().ToDictionary(file.RequireChannel);
        var stamps = recent.ToHashSet();
        var times = recent.Select(s => s.Us).ToHashSet();
        var found = new Dictionary<HilCiFrameStamp, HilReviewFrame>();
        await HilTimingWindowReader.VisitAsync(file, limits, channels.ContainsKey, (frame, us) =>
        {
            if (!times.Contains(us)) return;
            var handle = channels[frame.Channel];
            var key = HilCiFrameStamp.From(us, handle, frame.Id, frame.IsExtended, frame.Flags, frame.Data);
            if (!stamps.Contains(key)) return;
            if (!found.TryAdd(key, new(0, us, handle, frame.Id, frame.IsExtended, frame.Flags.ToString(),
                BitConverter.ToString(frame.Data).Replace('-', ' '))))
                throw new InvalidDataException("同一时刻存在多条相同的候选帧，无法唯一定位。");
        }, ct).ConfigureAwait(false);
        if (stamps.Count != recent.Length) throw new InvalidDataException("失败帧记录有重复，无法唯一定位。");
        var frames = recent.Where(found.ContainsKey).Select((key, n) => found[key] with { Number = n + 1 }).ToArray();
        test.Steps[stepIndex] = step with
        {
            Frames = frames, FramesExcluded = recent.Length < failure.Recent.Length,
            Message = (failure.Timeout ? "CI 记录确认超时" : "CI 快照未附失败消息") +
                $" · 本用例 ASC 已核对 {frames.Length}/{recent.Length} 帧"
        };
    }
}
