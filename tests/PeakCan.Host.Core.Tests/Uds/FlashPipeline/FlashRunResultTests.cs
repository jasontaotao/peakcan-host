using System;
using System.IO;
using FluentAssertions;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.FlashPipeline;

namespace PeakCan.Host.Core.Tests.Uds.FlashPipeline;

public class FlashRunResultTests
{
    [Fact]
    public void FlashStepException_ExposesStructuredContext()
    {
        var inner = new IOException("boom");
        var ex = new FlashStepException(
            stepIndex: 3, kind: FlashStepKind.DownloadTransfer, message: "wrap",
            inner: inner, service: 0x36, address: 0x0800_1000, blockIndex: 7,
            nrc: 0x73, raw: new byte[] { 0x7F, 0x36, 0x73 });

        ex.StepIndex.Should().Be(3);
        ex.Kind.Should().Be(FlashStepKind.DownloadTransfer);
        ex.Service.Should().Be(0x36);
        ex.Address.Should().Be(0x0800_1000u);
        ex.BlockIndex.Should().Be(7);
        ex.Nrc.Should().Be(0x73);
        ex.RawResponse.Should().Equal(0x7F, 0x36, 0x73);
        ex.InnerException.Should().BeSameAs(inner);
    }

    [Fact]
    public void UdsTimeoutException_IsUdsException()
        => new UdsTimeoutException("timeout").Should().BeAssignableTo<UdsException>();

    [Fact]
    public void FlashRunResult_KeepsThreeResultsIndependent()
    {
        var step = new FlashStepResult(1, FlashStepKind.SecurityAccess,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddSeconds(1),
            FlashRunOutcome.Success, 0x27, null, null, null);
        var run = new FlashRunResult(Guid.NewGuid(), FlashRunOutcome.Failed,
            new[] { step },
            new FlashAutoResetResult(true, false, "reset failed"),
            new FlashTeardownResult(false, "detach failed"));

        run.Outcome.Should().Be(FlashRunOutcome.Failed);
        run.StepResults.Should().ContainSingle();
        run.AutoReset.Succeeded.Should().BeFalse();
        run.Teardown.Succeeded.Should().BeFalse();
    }
}
