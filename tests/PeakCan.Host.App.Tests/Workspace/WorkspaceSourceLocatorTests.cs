using FluentAssertions;
using PeakCan.Host.App.Workspace.Recovery;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceSourceLocatorTests
{
    private const string Fp1 = "sha256:" + "1111111111111111111111111111111111111111111111111111111111111111";
    private const string Fp2 = "sha256:" + "2222222222222222222222222222222222222222222222222222222222222222";

    private static WorkspaceSessionBinding Binding(
        string? bundleId = "A", string? fp = null, int? index = null)
        => new("r1", "trace.viewer", WorkspaceSourceDomain.Replay, "Replay",
            "src:11111111-1111-1111-1111-111111111111", bundleId, fp, index,
            null, null, null, new());

    private static WorkspaceLocatorCandidate Candidate(
        string id, string? bundleId, string? fp, int index = 0)
        => new(id, bundleId, fp, index);

    public static TheoryData<string, WorkspaceSessionBinding, WorkspaceLocatorCandidate[],
        WorkspaceLocatorOutcome, string?> Matrix => new()
    {
        { "id-unique", Binding("A", null), [Candidate("rA", "A", null)], WorkspaceLocatorOutcome.Matched, "rA" },
        { "id-then-fp", Binding("X", Fp1), [Candidate("rA", "A", Fp1), Candidate("rB", "X", Fp1)], WorkspaceLocatorOutcome.Matched, "rB" },
        { "id-miss-fp-fallback", Binding("Y", Fp1), [Candidate("rA", "A", Fp1), Candidate("rB", "B", Fp2)], WorkspaceLocatorOutcome.Matched, "rA" },
        { "id-conflict-no-fallback", Binding("X", Fp1), [Candidate("rP", "X", Fp2), Candidate("rB", "B", Fp1)], WorkspaceLocatorOutcome.Choice, null },
        { "id-ambiguous-both-fp", Binding("A", Fp1), [Candidate("rA", "A", Fp1), Candidate("rC", "A", Fp1)], WorkspaceLocatorOutcome.Choice, null },
        { "fp-only-unique", Binding(null, Fp1), [Candidate("rA", "A", Fp1), Candidate("rB", "B", Fp2)], WorkspaceLocatorOutcome.Matched, "rA" },
        { "fp-only-ambiguous", Binding(null, Fp1), [Candidate("rA", "A", Fp1), Candidate("rB", "B", Fp1)], WorkspaceLocatorOutcome.Choice, null },
        { "index-hint-match", Binding(null, Fp1, 1), [Candidate("rA", "A", Fp2, 0), Candidate("rB", "B", Fp1, 1)], WorkspaceLocatorOutcome.Matched, "rB" },
        { "index-hint-fp-mismatch", Binding(null, Fp1, 1), [Candidate("rA", "A", Fp1, 0), Candidate("rB", "B", Fp2, 1)], WorkspaceLocatorOutcome.Matched, "rA" },
        { "unresolved", Binding("Z", Fp2), [Candidate("rA", "A", Fp1)], WorkspaceLocatorOutcome.Unresolved, null },
    };

    [Theory]
    [MemberData(nameof(Matrix))]
    public void Locate_Matrix(
        string because, WorkspaceSessionBinding binding, WorkspaceLocatorCandidate[] candidates,
        WorkspaceLocatorOutcome expected, string? expectedId)
    {
        var result = WorkspaceSourceLocator.Locate(binding, candidates);

        result.Outcome.Should().Be(expected, because);
        result.RuntimeSourceId.Should().Be(expectedId, because);
        if (expected == WorkspaceLocatorOutcome.Choice)
            result.CandidateIds.Should().NotBeEmpty(because);

        // 无回退不变量：bundleSourceId 命中但指纹冲突时，候选列表必须只含
        // ID 命中的 rP，绝不能混入指纹匹配的 rB。
        if (because == "id-conflict-no-fallback")
        {
            result.CandidateIds.Should().Contain("rP", because);
            result.CandidateIds.Should().NotContain("rB", because);
        }
    }
}
