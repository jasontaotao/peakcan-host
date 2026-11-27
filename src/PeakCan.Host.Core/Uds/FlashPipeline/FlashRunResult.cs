namespace PeakCan.Host.Core.Uds.FlashPipeline;

/// <summary>Terminal outcome of one flash run. "无响应" surfaces as <see cref="Timeout"/> in the UI text.</summary>
public enum FlashRunOutcome { Success, Failed, Cancelled, Timeout }

/// <summary>Structured failure context — the UI/report never parse Message strings for these.</summary>
public sealed record FlashFailureInfo(
    int StepIndex,
    FlashStepKind Kind,
    byte? Service,
    uint? Address,
    byte? BlockIndex,
    byte? Nrc,
    byte[]? RawResponse,
    string ExceptionMessage);

/// <summary>One executed step. Successful steps also carry the last service/address/block they touched.</summary>
public sealed record FlashStepResult(
    int StepIndex,
    FlashStepKind Kind,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    FlashRunOutcome Outcome,
    byte? Service,
    uint? Address,
    byte? BlockIndex,
    FlashFailureInfo? Failure);

public sealed record FlashAutoResetResult(bool Attempted, bool Succeeded, string? Error);

public sealed record FlashTeardownResult(bool Succeeded, string? Error);

/// <summary>Main outcome, auto-reset and teardown are peers — none overwrites another.</summary>
public sealed record FlashRunResult(
    Guid RunId,
    FlashRunOutcome Outcome,
    IReadOnlyList<FlashStepResult> StepResults,
    FlashAutoResetResult AutoReset,
    FlashTeardownResult Teardown);

/// <summary>What the executor returns; the view-model adds teardown + outcome.</summary>
public sealed record FlashExecutionSummary(
    IReadOnlyList<FlashStepResult> Steps,
    FlashAutoResetResult AutoReset,
    FlashRunOutcome Outcome,
    Exception? Exception);
