using System.IO;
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

    private static FlashStep ValidManualSecurityAccess()
    {
        var sec = Step(FlashStepKind.SecurityAccess);
        sec.SecurityAccess!.Mode = SecurityAccessMode.Manual;
        sec.SecurityAccess.ManualKeyHex = "AABB";
        return sec;
    }

    [Fact]
    public void NoEnabledSteps_IsBlocker()
    {
        var disabled = new FlashStep(FlashStepKind.EcuReset) { IsEnabled = false };
        var result = FlashPreflightChecker.Check(ProfileWith(disabled),
            Array.Empty<FlashStep>(), 0x7E8, _ => true);
        result.Issues.Should().Contain(i => i.Severity == PreflightSeverity.Blocker
            && i.Message.Contains("没有已启用的步骤"));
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
        var result = FlashPreflightChecker.Check(ProfileWith(),
            new[] { ValidManualSecurityAccess(), dl }, 0x7E8, _ => true);
        result.Issues.Should().Contain(i => i.Severity == PreflightSeverity.Blocker
            && i.Message.Contains("SegmentIndex"));
        result.FirmwareByStep.Should().BeEmpty();
    }

    [Fact]
    public void VerifyWithoutSegments_IsBlocker()
    {
        // Verify 的默认 SegmentIndex 是 0；没有任何 FirmwareFiles 时引用必然越界。
        // 执行器会静默跳过未配置的 Verify，这里有意改为阻断（配置错误不应静默收场）。
        var verify = Step(FlashStepKind.Verify);

        var result = FlashPreflightChecker.Check(ProfileWith(),
            new[] { ValidManualSecurityAccess(), verify }, 0x7E8, _ => true);

        result.Issues.Should().Contain(i => i.Severity == PreflightSeverity.Blocker
            && i.Message.Contains("Verify")
            && i.Message.Contains("SegmentIndex"));
    }

    [Fact]
    public void EraseSegmentIndexOutOfRange_IsBlocker()
    {
        var erase = Step(FlashStepKind.Erase);
        erase.RoutineControl!.SegmentIndex = 3;

        var result = FlashPreflightChecker.Check(ProfileWith(),
            new[] { ValidManualSecurityAccess(), erase }, 0x7E8, _ => true);

        result.Issues.Should().Contain(i => i.Severity == PreflightSeverity.Blocker
            && i.Message.Contains("Erase")
            && i.Message.Contains("SegmentIndex 3"));
    }

    [Fact]
    public void FirmwareByStep_ContainsOnlyDownloadIndex_WithParsedBytes()
    {
        var segmentData = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
        var profile = ProfileWith();
        profile.FirmwareFiles.Add(new FirmwareFile("app.bin", FirmwareFormat.RawBinary,
            new[] { new Segment(0x0800_0000u, segmentData) }));

        var dl = Step(FlashStepKind.DownloadTransfer);
        dl.Download!.SegmentIndex = 0;
        var reset = Step(FlashStepKind.EcuReset);

        // SecurityAccess 追加在末尾：预检要求它存在，同时保持 DownloadTransfer 的索引为 1。
        var result = FlashPreflightChecker.Check(profile,
            new[] { reset, dl, ValidManualSecurityAccess() }, 0x7E8, _ => true);

        result.FirmwareByStep.Should().ContainSingle();
        result.FirmwareByStep.Should().ContainKey(1,
            "key 是 DownloadTransfer 在已启用列表中的 0 基索引");
        result.FirmwareByStep[1].Data.Should().Equal(segmentData);
        result.FirmwareByStep[1].Length.Should().Be((uint)segmentData.Length);
    }

    [Fact]
    public void MalformedS19FirmwarePath_IsBlocker_NotThrow()
    {
        // 单字符 "S" 行曾在 ParseMotorolaS19 里触发 IndexOutOfRangeException；预检的
        // 窄捕获不应让它逃逸成崩溃——这里必须变成“固件解析失败”阻断。
        var path = Path.Combine(Path.GetTempPath(), $"bads19_{Guid.NewGuid():N}.s19");
        File.WriteAllText(path, "S\n");
        try
        {
            var dl = Step(FlashStepKind.DownloadTransfer);
            dl.FirmwarePath = path;  // SegmentIndex 保持 -1，走 FirmwarePath 兼容路径

            var result = FlashPreflightChecker.Check(ProfileWith(),
                new[] { dl, ValidManualSecurityAccess() }, 0x7E8, _ => true);

            result.Issues.Should().Contain(i => i.Severity == PreflightSeverity.Blocker
                && i.Message.Contains("固件解析失败"));
            result.FirmwareByStep.Should().BeEmpty();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void MalformedIntelHexFirmwarePath_IsBlocker_NotThrow()
    {
        // byteCount=1 却没有数据字节的 Intel HEX 记录，同样必须变成“固件解析失败”阻断。
        var path = Path.Combine(Path.GetTempPath(), $"badhex_{Guid.NewGuid():N}.hex");
        File.WriteAllText(path, ":01000000FF\n");
        try
        {
            var dl = Step(FlashStepKind.DownloadTransfer);
            dl.FirmwarePath = path;  // SegmentIndex 保持 -1，走 FirmwarePath 兼容路径

            var result = FlashPreflightChecker.Check(ProfileWith(),
                new[] { dl, ValidManualSecurityAccess() }, 0x7E8, _ => true);

            result.Issues.Should().Contain(i => i.Severity == PreflightSeverity.Blocker
                && i.Message.Contains("固件解析失败"));
            result.FirmwareByStep.Should().BeEmpty();
        }
        finally
        {
            File.Delete(path);
        }
    }
}
