using System.Collections.Immutable;
using FluentAssertions;
using NSubstitute;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.Core.Uds.FlashPipeline;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds.FlashPipeline;

public sealed class FlashRunPlanTests
{
    [Fact]
    public void Create_Produces_Reviewable_Details_Without_Security_Secrets()
    {
        var profile = FlashProfile.CreateDefault();
        var enabled = profile.Steps.Where(step => step.IsEnabled).ToArray();
        var firmware = new FirmwareImageFile(
            @"C:\build\app.bin",
            [new FirmwareImageSegment(0x0800_0000, ImmutableArray.Create<byte>(1, 2, 3, 4))]);
        var driver = new FlashDriverImage(
            @"C:\build\driver.bin",
            ImmutableArray.Create<byte>(9, 8),
            [new FirmwareImageSegment(0x2000_0000, ImmutableArray.Create<byte>(9, 8))]);
        var preflight = new PreflightResult(
            [new PreflightIssue(PreflightSeverity.Warning, 1, "SecurityAccess", "手动模式下请确认寻址")],
            new Dictionary<int, FirmwareImage>(),
            [firmware],
            driver);

        var plan = FlashRunPlan.Create(profile, enabled, preflight);

        plan.SummaryText.Should().Contain("步骤").And.Contain("固件 1 个");
        plan.DetailText.Should().Contain("SecurityAccess");
        plan.DetailText.Should().Contain("0x08000000 - 0x08000003");
        plan.DetailText.Should().Contain("0x20000000 - 0x20000001");
        plan.DetailText.Should().NotContain("AABBCCDD");
        plan.ConfirmationText.Should().Contain("1 个警告");
    }

    [Fact]
    public async Task Start_Declined_By_Operator_Does_Not_Build_Stack_And_Keeps_Plan()
    {
        var factory = new RecordingFactory();
        var prompt = Substitute.For<IMessageBoxPrompt>();
        string? confirmation = null;
        prompt.Confirm(
                Arg.Any<string>(),
                Arg.Do<string>(message => confirmation = message),
                Arg.Any<System.Windows.Window?>())
            .Returns(false);

        var vm = new FlashPanelViewModel(
            factory,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FlashPanelViewModel>.Instance,
            messageBoxPrompt: prompt)
        {
            CurrentProfile = FlashProfile.CreateDefault(),
        };
        vm.CurrentProfile.Steps.Single(step => step.Kind == FlashStepKind.SecurityAccess)
            .SecurityAccess!.ManualKeyHex = "AABBCCDD";
        foreach (var step in vm.CurrentProfile.Steps.Where(step =>
                     step.Kind is FlashStepKind.DownloadTransfer or FlashStepKind.FlashDriverDownload))
            step.IsEnabled = false;

        await vm.StartAsync();

        confirmation.Should().NotBeNullOrEmpty();
        confirmation.Should().NotContain("AABBCCDD");
        vm.HasRunPlan.Should().BeTrue();
        vm.StatusMessage.Should().Contain("取消");
        vm.IsFlashing.Should().BeFalse();
        factory.BuildCalls.Should().Be(0);
    }

    private sealed class RecordingFactory : ISecondaryFlashStackFactory
    {
        public int BuildCalls { get; private set; }

        public ISecondaryFlashStack Build(
            FlashStepSnapshot securityStep,
            PeakCan.HIL.Core.Uds.IsoTp.CanIdConfig programmingCanId)
        {
            BuildCalls++;
            throw new InvalidOperationException("The confirmation test must not build a stack.");
        }
    }
}
