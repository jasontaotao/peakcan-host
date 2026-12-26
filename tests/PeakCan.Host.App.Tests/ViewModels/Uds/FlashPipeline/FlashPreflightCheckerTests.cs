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
    public void PreflightIssue_DisplayStepName_Uses_Global_And_Chinese_Step_Text()
    {
        new PreflightIssue(PreflightSeverity.Blocker, -1, string.Empty, "配置错误")
            .DisplayStepName.Should().Be("全局");
        new PreflightIssue(PreflightSeverity.Warning, 0, FlashStepKind.SecurityAccess.ToString(), "提示")
            .DisplayStepName.Should().Be("安全访问（SecurityAccess）");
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
    public void DownloadWithoutSegmentOrFirmwarePath_IsBlocker()
    {
        // spec 2.1：每个 DownloadTransfer 都必须能解析到固件；既不选段也不填旧式路径
        // 属于配置错误，必须在建栈前拦下，而不是让执行器在运行期才报。
        var dl = Step(FlashStepKind.DownloadTransfer);  // SegmentIndex = -1，FirmwarePath 为空

        var result = FlashPreflightChecker.Check(ProfileWith(),
            new[] { ValidManualSecurityAccess(), dl }, 0x7E8, _ => true);

        result.Issues.Should().Contain(i => i.Severity == PreflightSeverity.Blocker
            && i.StepIndex == 1
            && i.Message.Contains("未选择固件"));
        result.FirmwareByStep.Should().BeEmpty();
    }

    [Fact]
    public void LegacyFirmwarePath_IsReturned_As_FirmwareFile_For_The_Report()
    {
        // 旧式 FirmwarePath 解析出的文件也必须进入上下文/报告的固件清单，
        // 否则该路径刷写的报告里"固件文件"会是空的。
        var path = Path.Combine(Path.GetTempPath(), $"legacy_{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(path, new byte[] { 0x01, 0x02, 0x03 });
        try
        {
            var dl = Step(FlashStepKind.DownloadTransfer);
            dl.FirmwarePath = path;

            var result = FlashPreflightChecker.Check(ProfileWith(),
                new[] { ValidManualSecurityAccess(), dl }, 0x7E8, _ => true);

            result.Issues.Should().NotContain(i => i.Severity == PreflightSeverity.Blocker);
            result.FirmwareFiles.Should().ContainSingle(f => f.Path == path);
            result.FirmwareFiles.Single().Segments.Sum(s => s.Data.Length).Should().Be(3);
            result.FirmwareByStep[1].Data.Should().Equal(0x01, 0x02, 0x03);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Profile_Files_Stay_First_And_Legacy_Files_Are_Appended_And_Deduplicated()
    {
        // 不变量：profile 文件按原序在前（SegmentIndex 靠这个前缀寻址），旧式 FirmwarePath
        // 解析出的文件追加在后；同一路径（大小写不敏感）只出现一次。
        var profile = ProfileWith();
        profile.FirmwareFiles.Add(new FirmwareFile("profile.hex", FirmwareFormat.IntelHex, new[]
        {
            new Segment(0x1000, new byte[] { 1, 2 }),
            new Segment(0x2000, new byte[] { 3 }),
        }));

        var duplicatePath = Path.Combine(Path.GetTempPath(), $"dup_{Guid.NewGuid():N}.bin");
        var appendedPath = Path.Combine(Path.GetTempPath(), $"appended_{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(duplicatePath, new byte[] { 7 });
        File.WriteAllBytes(appendedPath, new byte[] { 9 });
        profile.FirmwareFiles.Add(new FirmwareFile(duplicatePath, FirmwareFormat.RawBinary,
            new[] { new Segment(0, new byte[] { 7 }) }));
        try
        {
            var segmentStep = Step(FlashStepKind.DownloadTransfer);
            segmentStep.Download!.SegmentIndex = 1;       // profile.hex 的第二个段
            var duplicateLegacy = Step(FlashStepKind.DownloadTransfer);
            duplicateLegacy.FirmwarePath = duplicatePath; // 已是 profile 文件 → 不重复追加
            var appendedLegacy = Step(FlashStepKind.DownloadTransfer);
            appendedLegacy.FirmwarePath = appendedPath;

            var result = FlashPreflightChecker.Check(profile,
                new[] { ValidManualSecurityAccess(), segmentStep, duplicateLegacy, appendedLegacy },
                0x7E8, _ => true);

            result.Issues.Should().NotContain(i => i.Severity == PreflightSeverity.Blocker);
            result.FirmwareFiles.Select(f => f.Path).Should()
                .Equal("profile.hex", duplicatePath, appendedPath);
            result.FirmwareFiles[0].Segments.Select(s => s.StartAddress).Should()
                .Equal(0x1000u, 0x2000u);
            // SegmentIndex 仍按 profile 文件的扁平前缀解析，旧式文件追加在后不影响索引。
            result.FirmwareByStep[1].Data.Should().Equal(new byte[] { 3 });
        }
        finally
        {
            File.Delete(duplicatePath);
            File.Delete(appendedPath);
        }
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
