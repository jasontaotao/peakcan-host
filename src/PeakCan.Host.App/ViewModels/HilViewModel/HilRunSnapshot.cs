using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Planning;

namespace PeakCan.Host.App.ViewModels;

public enum HilWorkflowState
{
    Idle,
    PreflightRunning,
    Ready,
    Blocked,
    Running,
    Cancelling,
    Completed,
    Failed,
}

public sealed record ChannelBindingSnapshot(string LogicalName, string Handle, string? DbcPath);

public sealed record HilFrozenRun(
    long Generation,
    HilRunRequest Request,
    int Rounds,
    IReadOnlyList<string> SelectedCases,
    IReadOnlyList<ResolvedDbcBinding> DbcBindings,
    IReadOnlyList<ChannelBindingSnapshot> Channels,
    string? CaseLogDirectory);

public sealed record HilRunResultView(
    HilFrozenRun Frozen,
    TestSuiteResult Result,
    IReadOnlyList<HilArtifactIssue> Artifacts,
    string? ReportPath,
    IReadOnlyDictionary<int, HilCaseLog>? Logs);
