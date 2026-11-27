using FluentAssertions;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.Core.Uds.FlashPipeline;

namespace PeakCan.Host.App.Tests.ViewModels.Uds.FlashPipeline;

public class FlashPreflightCheckerTests
{
    private static FlashProfile ProfileWith(params FlashStep[] steps)
    {
        var p = FlashProfile.CreateDefault();
        p.Steps.Clear();
        foreach (var s in steps) p.Steps.Add(s);
        return p;
    }

    private static FlashStep Step(FlashStepKind kind) => new(kind) { IsEnabled = true };

    [Fact]
    public void NoEnabledSteps_IsBlocker()
    {
        var disabled = new FlashStep(FlashStepKind.EcuReset) { IsEnabled = false };
        var result = FlashPreflightChecker.Check(ProfileWith(disabled),
            Array.Empty<FlashStep>(), 0x7E8, _ => true);
        result.Issues.Should().Contain(i => i.Severity == PreflightSeverity.Blocker);
    }

    [Fact]
    public void MissingSecurityAccess_IsBlocker()
    {
        var result = FlashPreflightChecker.Check(ProfileWith(),
            new[] { Step(FlashStepKind.EcuReset) }, 0x7E8, _ => true);
        result.Issues.Should().ContainSingle(i => i.Message.Contains("SecurityAccess"));
    }

    [Fact]
    public void DllMissingFile_IsBlocker()
    {
        var sec = Step(FlashStepKind.SecurityAccess);
        sec.SecurityAccess!.Mode = SecurityAccessMode.Dll;
        sec.SecurityAccess.DllPath = @"C:\nope\key.dll";
        var result = FlashPreflightChecker.Check(ProfileWith(),
            new[] { sec }, 0x7E8, _ => false);
        result.Issues.Should().Contain(i => i.Severity == PreflightSeverity.Blocker
            && i.Message.Contains("DLL"));
    }

    [Fact]
    public void ManualSameResponseId_IsWarningOnly()
    {
        var profile = ProfileWith();
        profile.ProgrammingCanId = profile.ProgrammingCanId with { ResponseId = 0x7E8 };
        var sec = Step(FlashStepKind.SecurityAccess);
        sec.SecurityAccess!.Mode = SecurityAccessMode.Manual;
        sec.SecurityAccess.ManualKeyHex = "AABB";

        var result = FlashPreflightChecker.Check(profile, new[] { sec }, 0x7E8, _ => true);

        result.Issues.Should().Contain(i => i.Severity == PreflightSeverity.Warning
            && i.Message.Contains("ResponseId"));
        result.Issues.Should().NotContain(i => i.Severity == PreflightSeverity.Blocker);
    }

    [Fact]
    public void DllSameResponseId_IsBlocker()
    {
        var profile = ProfileWith();
        profile.ProgrammingCanId = profile.ProgrammingCanId with { ResponseId = 0x7E8 };
        var sec = Step(FlashStepKind.SecurityAccess);
        sec.SecurityAccess!.Mode = SecurityAccessMode.Dll;
        sec.SecurityAccess.DllPath = @"C:\ok\key.dll";

        var result = FlashPreflightChecker.Check(profile, new[] { sec }, 0x7E8, _ => true);

        result.Issues.Should().Contain(i => i.Severity == PreflightSeverity.Blocker
            && i.Message.Contains("同寻址"));
    }

    [Fact]
    public void DownloadSegmentIndexOutOfRange_IsBlocker_AndParsesNothing()
    {
        var dl = Step(FlashStepKind.DownloadTransfer);
        dl.Download!.SegmentIndex = 5;
        var result = FlashPreflightChecker.Check(ProfileWith(), new[] { dl }, 0x7E8, _ => true);
        result.Issues.Should().Contain(i => i.Severity == PreflightSeverity.Blocker);
        result.FirmwareByStep.Should().BeEmpty();
    }
}
