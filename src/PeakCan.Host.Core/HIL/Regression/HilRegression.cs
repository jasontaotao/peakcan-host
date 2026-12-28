using System.Globalization;
using PeakCan.HIL.Core.HIL;
using static PeakCan.Host.Core.HIL.Regression.HilReportText;

namespace PeakCan.Host.Core.HIL.Regression;

internal readonly record struct HilStepPosition(int Index, string? Path, int? Iteration, TestCaseStepKind Kind,
    string? Label, string? Channel, string? Port)
{
    internal static ushort? ParseHandle(string? port)
    {
        if (string.IsNullOrEmpty(port)) return null;
        if (port.StartsWith("USB", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(port.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                && number is >= 1 and <= 16 ? (ushort)(0x50 + number) : null;
        var hex = port.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? port.AsSpan(2) : port.AsSpan();
        return ushort.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var handle) ? handle : null;
    }

    internal bool IsContainerOf(HilStepPosition next) =>
        Kind is TestCaseStepKind.If or TestCaseStepKind.Repeat or TestCaseStepKind.Loop
        && next.Index == Index && next.Path is { } path &&
        path.StartsWith((Path ?? Index.ToString(CultureInfo.InvariantCulture)) + ".", StringComparison.Ordinal);
}

// 基线只保留可用于对照的标量，不复制日志、报文、文件路径或运行请求。
internal sealed record HilRegressionStep(HilStepPosition Position, string? Expected, string? Actual,
    StepStatus Status, int ElapsedMs)
{
    public FaultAction? FaultAction { get; init; }

    internal HilRegressionStep Sanitize()
    {
        var p = Position;
        var sensitive = p.Kind == TestCaseStepKind.SecurityAccess;
        return this with
        {
            Position = p with { Path = Safe(p.Path), Label = Safe(p.Label), Channel = Safe(p.Channel), Port = Safe(p.Port) },
            Expected = sensitive ? Hidden : Safe(Expected),
            Actual = sensitive ? Hidden : Safe(Actual)
        };
    }

    internal bool IsRedacted => Expected == Hidden || Position is { Path: Hidden } or { Label: Hidden }
        or { Channel: Hidden } or { Port: Hidden };
}

internal sealed record HilRegressionCase(string Id, string Name, bool Passed, HilRegressionStep[] Steps)
{
    internal static IEnumerable<int> LeafIndexes(HilRegressionStep[] steps) =>
        Enumerable.Range(0, steps.Length).Where(i => steps[i].Status != StepStatus.Comment &&
            (i + 1 == steps.Length || !steps[i].Position.IsContainerOf(steps[i + 1].Position)));

    internal static HilRegressionCase Capture(string id, string name, bool passed, HilRegressionStep[] steps) =>
        new(Safe(id) ?? "", Safe(name) ?? "", passed, LeafIndexes(steps).Select(i => steps[i].Sanitize()).ToArray());
}

internal sealed record HilRegressionSnapshot(Guid Id, DateTime CompletedUtc, string Version, string Fingerprint,
    int ElapsedMs, HilRegressionCase[] Cases)
{
    internal void Validate()
    {
        if (Id == Guid.Empty || CompletedUtc == default || Version is null or { Length: > 64 } ||
            Version != Safe(Version) || string.IsNullOrWhiteSpace(Fingerprint) || ElapsedMs < 0 ||
            Cases is not { Length: > 0 } || Cases.Any(c => c?.Id is null || c.Name is null ||
                c.Id != Safe(c.Id) || c.Name != Safe(c.Name) || c.Steps is null ||
                c.Steps.Any(s => s is null || !Enum.IsDefined(s.Position.Kind) ||
                    !Enum.IsDefined(s.Status) || s.Status == StepStatus.Comment || s.ElapsedMs < 0 ||
                    s.FaultAction is { } fault && (!Enum.IsDefined(fault.Type) || !Enum.IsDefined(fault.Direction) ||
                        s.Position.Kind != TestCaseStepKind.InjectFault) ||
                    c.Passed && s.Status == StepStatus.Failed || s != s.Sanitize())))
            throw new InvalidDataException("基线或运行数据无效。");
    }
}

internal enum HilRegressionKind { NewFailure, Slower, StillFailing, Fixed, Changed, Unmatched, Unchanged }

public sealed class HilRegressionRow
{
    internal HilRegressionRow(HilRegressionKind kind, string title, string location, string before,
        string after, int? delta, string reason, string caseId, HilStepPosition? position = null)
    {
        Kind = kind;
        Title = title;
        Location = location;
        Before = before;
        After = after;
        DeltaMs = delta;
        Reason = reason;
        CaseId = caseId;
        Position = position;
    }

    internal string CaseId { get; }
    internal HilStepPosition? Position { get; }
    internal HilRegressionStep? BaselineStep { get; init; }
    internal HilRegressionStep? TargetStep { get; init; }
    internal HilRegressionKind Kind { get; }
    public string Status => Kind switch
    {
        HilRegressionKind.NewFailure => "新增失败",
        HilRegressionKind.Fixed => "已修复",
        HilRegressionKind.Slower => "性能退化",
        HilRegressionKind.StillFailing => "持续失败",
        HilRegressionKind.Changed => "条件变化",
        HilRegressionKind.Unmatched => "不可比较",
        _ => "正常通过"
    };
    public string Title { get; }
    public string Location { get; }
    public string Before { get; }
    public string After { get; }
    public int? DeltaMs { get; }
    public string Delta => DeltaMs is { } d ? $"{d:+0;-0;0} ms" : "—";
    public string Reason { get; }
}

internal sealed record HilRegressionResult(HilRegressionSnapshot Baseline, HilRegressionSnapshot Target,
    int MinimumMs, int MinimumPercent, HilRegressionRow[] Rows)
{
    internal bool ChangedInputs => Baseline.Fingerprint != Target.Fingerprint;
    internal HilRegressionSummary Counts { get; } = HilRegressionSummary.From(Rows.Select(row => row.Kind));
    internal string Summary => $"新增失败 {Counts.NewFailures}　已修复 {Counts.Fixed}" +
        $"　持续失败 {Counts.StillFailing}　性能退化 {Counts.Slower}　待核对 {Counts.Review}";

    internal static HilRegressionResult Compare(HilRegressionSnapshot baseline, HilRegressionSnapshot target,
        int minimumMs, int minimumPercent, CancellationToken ct)
    {
        if (baseline.Id == target.Id || baseline.CompletedUtc > target.CompletedUtc)
            throw new InvalidDataException("请选择基线之后的另一条运行记录。");
        if (minimumMs < 0 || minimumPercent < 0) throw new InvalidDataException("退化阈值须为非负整数。");
        var rows = new List<HilRegressionRow>();
        var left = baseline.Cases.ToLookup(c => c.Id);
        var right = target.Cases.ToLookup(c => c.Id);
        foreach (var id in left.Select(g => g.Key).Union(right.Select(g => g.Key)))
        {
            ct.ThrowIfCancellationRequested();
            var a = left[id].FirstOrDefault();
            var b = right[id].FirstOrDefault();
            var name = (b ?? a!).Name;
            if (string.IsNullOrWhiteSpace(id) || id == Hidden || left[id].Skip(1).Any() || right[id].Skip(1).Any())
            {
                rows.Add(new(HilRegressionKind.Unmatched, name, id, "—", "—", null, "用例 ID 缺失、隐藏或重复", id));
                continue;
            }
            if (a is null || b is null)
            {
                rows.Add(new(HilRegressionKind.Unmatched, name, id, CaseStatus(a), CaseStatus(b), null,
                    a is null ? "仅目标运行包含此用例" : "仅基线包含此用例", id));
                continue;
            }
            var caseFailureA = !a.Passed && !a.Steps.Any(s => s.Status == StepStatus.Failed);
            var caseFailureB = !b.Passed && !b.Steps.Any(s => s.Status == StepStatus.Failed);
            if (caseFailureA || caseFailureB || a.Steps.Length + b.Steps.Length == 0)
            {
                // 用例级失败不能以“另一次有步骤记录”推断已修复。
                var kind = caseFailureA && caseFailureB ? HilRegressionKind.StillFailing :
                    caseFailureA && Executed(b) ? HilRegressionKind.Fixed :
                    caseFailureB && Executed(a) ? HilRegressionKind.NewFailure : HilRegressionKind.Unmatched;
                rows.Add(new(kind, name, id, CaseStatus(a), CaseStatus(b), null, "用例级结果，缺少可对照的失败步骤", id));
            }

            var oldSteps = a.Steps.ToLookup(s => s.Position);
            var newSteps = b.Steps.ToLookup(s => s.Position);
            foreach (var key in oldSteps.Select(g => g.Key).Union(newSteps.Select(g => g.Key)))
            {
                ct.ThrowIfCancellationRequested();
                var x = oldSteps[key].FirstOrDefault();
                var y = newSteps[key].FirstOrDefault();
                var title = $"{name} · {key.Label ?? key.Kind.ToString()}" +
                    (key.Iteration is { } n ? $" · 迭代 {n}" : "");
                var location = $"{id} · 路径 {key.Path ?? key.Index.ToString(CultureInfo.InvariantCulture)} · " +
                    (key.Channel ?? "默认通道") + (key.Port is null ? "" : $" → {key.Port}");
                if (oldSteps[key].Skip(1).Any() || newSteps[key].Skip(1).Any())
                {
                    rows.Add(new(HilRegressionKind.Unmatched, title, location, "—", "—", null, "步骤定位重复", id, key));
                    continue;
                }
                var (kind, reason, delta) = Classify(x, y, minimumMs, minimumPercent);
                rows.Add(new(kind, title, location, Describe(x), Describe(y), delta, reason, id, key)
                    { BaselineStep = x, TargetStep = y });
            }
        }
        return new(baseline, target, minimumMs, minimumPercent, rows.OrderBy(row => row.Kind).ToArray());
    }

    private static (HilRegressionKind, string, int?) Classify(HilRegressionStep? x, HilRegressionStep? y,
        int minimumMs, int minimumPercent)
    {
        if (x is null || y is null)
            return (HilRegressionKind.Unmatched, x is null ? "仅目标运行包含此步骤" : "仅基线包含此步骤", null);
        if (x.IsRedacted || y.IsRedacted)
            return (HilRegressionKind.Unmatched, "关键字段已隐藏", null);
        if (x.Expected != y.Expected)
            return (HilRegressionKind.Changed, $"期望值从 {x.Expected ?? "—"} 变为 {y.Expected ?? "—"}", null);
        if (x.Status == StepStatus.Skipped || y.Status == StepStatus.Skipped)
            return (HilRegressionKind.Unmatched, "至少一侧未执行", null);
        var delta = y.ElapsedMs - x.ElapsedMs;
        if (x.Status == StepStatus.Passed && y.Status == StepStatus.Passed && x.ElapsedMs == 0 &&
            delta > 0 && delta >= minimumMs && minimumPercent > 0)
            return (HilRegressionKind.Unmatched, "基线耗时为 0 ms，无法计算增幅", delta);
        var kind = (x.Status, y.Status) switch
        {
            (StepStatus.Passed, StepStatus.Failed) => HilRegressionKind.NewFailure,
            (StepStatus.Failed, StepStatus.Passed) => HilRegressionKind.Fixed,
            (StepStatus.Failed, StepStatus.Failed) => HilRegressionKind.StillFailing,
            _ when ExceedsThreshold(x.ElapsedMs, y.ElapsedMs, minimumMs, minimumPercent) => HilRegressionKind.Slower,
            _ => HilRegressionKind.Unchanged
        };
        return (kind, $"期望 {x.Expected ?? "—"}", delta);
    }

    internal static bool ExceedsThreshold(int before, int after, int minimumMs, int minimumPercent)
    {
        var delta = after - before;
        return delta > 0 && delta >= minimumMs && (long)delta * 100 >= (long)before * minimumPercent;
    }

    private static bool Executed(HilRegressionCase item) => item.Passed && item.Steps.Any(s => s.Status == StepStatus.Passed);
    private static string CaseStatus(HilRegressionCase? item) => item is null ? "—" : item.Passed ? "通过" : "失败";
    private static string Describe(HilRegressionStep? step) => step?.Status switch
    {
        StepStatus.Passed => $"通过 · {step.Actual ?? "—"} · {step.ElapsedMs} ms",
        StepStatus.Failed => $"失败 · {step.Actual ?? "—"} · {step.ElapsedMs} ms",
        StepStatus.Skipped => "跳过",
        _ => "—"
    };
}
