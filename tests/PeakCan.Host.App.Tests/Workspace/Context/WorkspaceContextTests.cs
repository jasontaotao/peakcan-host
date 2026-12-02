using FluentAssertions;
using PeakCan.Host.App.Workspace.Context;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Context;

/// <summary>
/// 4e-3：AI 证据链接回跳成功后要同步「当前证据」，但**不能**触发
/// <see cref="WorkspaceContext.SelectedEvidenceChanged"/>——那条广播会再次进入
/// <see cref="EvidenceLocator"/>，与本次定位形成回环（子 spec §5.4）。
/// </summary>
public class WorkspaceContextTests
{
    private static EvidenceRef Evidence(string sourceId = "ses-001")
        => new(sourceId, 0x51, 5_000_000UL, "trace", FrameIdRaw: 0x7E8, FrameIsExtended: false);

    [Fact]
    public void SetCurrentEvidenceWithoutBroadcast_Updates_State_Without_Raising()
    {
        var context = new WorkspaceContext();
        var broadcasts = 0;
        context.SelectedEvidenceChanged += _ => broadcasts++;

        var evidence = Evidence();
        context.SetCurrentEvidenceWithoutBroadcast(evidence);

        context.SelectedEvidence.Should().BeSameAs(evidence);
        broadcasts.Should().Be(0, "链接回跳是视图导航，不是一次新的选中发布");
    }

    [Fact]
    public void SetCurrentEvidenceWithoutBroadcast_Works_Inside_Suppression()
    {
        // 定位器在 SuppressBroadcast 内写 VM 选中；回跳成功的同步可能发生在
        // 抑制块之后，也不该被抑制语义牵连——它本来就是「不广播」的写。
        var context = new WorkspaceContext();
        var evidence = Evidence();

        context.SuppressBroadcast(() => context.SetCurrentEvidenceWithoutBroadcast(evidence));

        context.SelectedEvidence.Should().BeSameAs(evidence);
    }

    [Fact]
    public void SetCurrentEvidenceWithoutBroadcast_Rejects_Null()
    {
        var context = new WorkspaceContext();

        var act = () => context.SetCurrentEvidenceWithoutBroadcast(null!);

        act.Should().Throw<ArgumentNullException>("null 证据是调用方的 bug，不该被吞掉");
    }
}
