using System.Collections.Immutable;
using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.Core.Uds.FlashPipeline;
using PeakCan.HIL.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds.FlashPipeline;

/// <summary>
/// Task 8: 刷写报告的白名单契约。报告是交给客户/工程归档的文件，一旦把
/// <see cref="FlashStepSnapshot.ManualKeyHex"/>、SecurityAccess seed 或原始响应写进去，
/// 密钥材料就离开了进程内存。这些用例按「字段来源」「失败脱敏」「固件指纹」「命令门禁」
/// 四组钉住。
/// </summary>
public sealed class FlashReportTests
{
    private static (FlashRunContext Ctx, FlashRunResult Result) SuccessRun()
    {
        var ctx = FlashRunContext.Create(Guid.NewGuid(),
            new[]
            {
                new FlashStepSnapshot
                {
                    Kind = FlashStepKind.SecurityAccess,
                    IsEnabled = true,
                    SecurityMode = SecurityAccessMode.Manual,
                    ManualKeyHex = "A1B2C3D4",
                },
            },
            new[]
            {
                new FirmwareImageFile("fw.hex", new[]
                {
                    new FirmwareImageSegment(0x0800_0000, ImmutableArray.Create<byte>(1, 2, 3)),
                }),
            },
            null, new Dictionary<int, FirmwareImage>(),
            new CanIdConfig { RequestId = 0x714, ResponseId = 0x760 },
            autoResetOnFailure: true);

        var step = new FlashStepResult(1, FlashStepKind.SecurityAccess,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddSeconds(1),
            FlashRunOutcome.Success, 0x27, null, null, null);
        var result = new FlashRunResult(ctx.RunId, FlashRunOutcome.Success,
            new[] { step }, new FlashAutoResetResult(false, false, null),
            new FlashTeardownResult(true, null));
        return (ctx, result);
    }

    [Fact]
    public void Report_Contains_Whitelisted_Fields_And_No_Key()
    {
        var (ctx, result) = SuccessRun();
        var report = FlashReportFactory.Create(ctx, result);

        var json = FlashReportWriter.ToJson(report);
        var md = FlashReportWriter.ToMarkdown(report);

        json.Should().Contain(ctx.RunId.ToString()).And.Contain("fw.hex");
        json.Should().NotContain("A1B2C3D4");
        md.Should().NotContain("A1B2C3D4");
        report.FailureDetail.Should().BeNull("没有失败时失败详情必须是 null，不是空字符串");
        // 快照参数对象整体序列化是红线，连字段名都不应出现。
        json.Should().NotContain("ManualKeyHex");
        json.Should().NotContain("SecurityAccessSnapshot");
    }

    [Fact]
    public void Report_Includes_Failure_Address_Block_And_Nrc()
    {
        var (ctx, _) = SuccessRun();
        var failure = new FlashFailureInfo(2, FlashStepKind.DownloadTransfer,
            0x36, 0x0800_1000, 7, 0x73, new byte[] { 0x7F, 0x36, 0x73 }, "wrapped");
        var result = new FlashRunResult(ctx.RunId, FlashRunOutcome.Failed,
            new[] { new FlashStepResult(2, FlashStepKind.DownloadTransfer,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddSeconds(2),
                FlashRunOutcome.Failed, 0x36, 0x0800_1000, 7, failure) },
            new FlashAutoResetResult(true, true, null),
            new FlashTeardownResult(true, null));

        var report = FlashReportFactory.Create(ctx, result);
        report.FailureDetail.Should().Contain("0x08001000").And.Contain("0x73");
        FlashReportWriter.ToMarkdown(report).Should().Contain("0x73");
        // 自由文本异常消息不是契约，报告不写它（夹具里是 "wrapped"）。
        FlashReportWriter.ToJson(report).Should().NotContain("wrapped");
    }

    /// <summary>
    /// <see cref="ISecondaryFlashStackFactory"/> 是 internal seam，NSubstitute 的 Castle 代理
    /// 需要 DynamicProxyGenAssembly2 的 InternalsVisibleTo（本程序集没有，也不应为测试放宽）；
    /// 这里用直白的手写空实现即可——本用例只检查命令初始态，永远不建栈。
    /// </summary>
    private sealed class UnusedStackFactory : ISecondaryFlashStackFactory
    {
        public ISecondaryFlashStack Build(FlashStepSnapshot securityStep, CanIdConfig programmingCanId)
            => throw new NotSupportedException("No run is started in this test.");
    }

    [Fact]
    public void Export_Command_Requires_A_Completed_Run()
    {
        var vm = new FlashPanelViewModel(
            new UnusedStackFactory(),
            NullLogger<FlashPanelViewModel>.Instance);
        vm.ExportReportCommand.CanExecute(null).Should().BeFalse();
    }

    /// <summary>
    /// SecurityAccess 失败可能把 seed 放在原始响应里；报告必须整段省略 raw，而不是
    /// 「没有 NRC 就退回列原始字节」。异常消息也可能带 seed，同样不得进入报告。
    /// </summary>
    [Fact]
    public void SecurityAccess_Failure_Omits_Raw_Response_And_Free_Text()
    {
        var (ctx, _) = SuccessRun();
        var raw = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
        // 结构化字段全空，确保 FailureDetail 走「无内容 → null」分支，同时 raw 必须被抑制。
        var failure = new FlashFailureInfo(1, FlashStepKind.SecurityAccess,
            null, null, null, null, raw, "seed mismatch A1B2C3D4");
        var result = new FlashRunResult(ctx.RunId, FlashRunOutcome.Failed,
            new[] { new FlashStepResult(1, FlashStepKind.SecurityAccess,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddSeconds(2),
                FlashRunOutcome.Failed, 0x27, null, null, failure) },
            new FlashAutoResetResult(false, false, null),
            new FlashTeardownResult(true, null));

        var report = FlashReportFactory.Create(ctx, result);
        var json = FlashReportWriter.ToJson(report);
        var md = FlashReportWriter.ToMarkdown(report);

        report.FailureDetail.Should().BeNull("SecurityAccess 的空明细不得变成空字符串");
        report.Steps.Single().Error.Should().BeNull("步骤错误列同样无内容即 null");
        json.Should().NotContain("0xDE").And.NotContain("A1B2C3D4").And.NotContain("seed mismatch");
        md.Should().NotContain("0xDE").And.NotContain("A1B2C3D4").And.NotContain("seed mismatch");
    }

    /// <summary>非 SecurityAccess 步骤的原始响应不是密钥材料，保留它才能定位块序号失配。</summary>
    [Fact]
    public void Non_Security_Failure_Keeps_Raw_Response()
    {
        var (ctx, _) = SuccessRun();
        var failure = new FlashFailureInfo(2, FlashStepKind.DownloadTransfer,
            0x36, 0x0800_0000, 1, null, new byte[] { 0x99 }, "block counter mismatch");
        var result = new FlashRunResult(ctx.RunId, FlashRunOutcome.Failed,
            new[] { new FlashStepResult(2, FlashStepKind.DownloadTransfer,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddSeconds(2),
                FlashRunOutcome.Failed, 0x36, 0x0800_0000, 1, failure) },
            new FlashAutoResetResult(false, false, null),
            new FlashTeardownResult(true, null));

        var report = FlashReportFactory.Create(ctx, result);
        report.FailureDetail.Should().Contain("0x99");
    }

    /// <summary>固件指纹按「文件内段顺序」拼接后计算，大小是段长之和。</summary>
    [Fact]
    public void Firmware_Entry_Sums_Segment_Lengths_And_Hashes_In_Order()
    {
        var ctx = FlashRunContext.Create(Guid.NewGuid(),
            Array.Empty<FlashStepSnapshot>(),
            new[]
            {
                new FirmwareImageFile("app.hex", new[]
                {
                    new FirmwareImageSegment(0x0800_0000, ImmutableArray.Create<byte>(1, 2, 3)),
                    new FirmwareImageSegment(0x0800_1000, ImmutableArray.Create<byte>(4, 5, 6)),
                }),
            },
            null, new Dictionary<int, FirmwareImage>(),
            new CanIdConfig { RequestId = 0x714, ResponseId = 0x760 },
            autoResetOnFailure: true);
        var result = new FlashRunResult(ctx.RunId, FlashRunOutcome.Success,
            Array.Empty<FlashStepResult>(), new FlashAutoResetResult(false, false, null),
            new FlashTeardownResult(true, null));

        var file = FlashReportFactory.Create(ctx, result).Firmware.Single();

        file.Path.Should().Be("app.hex");
        file.Size.Should().Be(6);
        file.Sha256.Should().Be(Convert.ToHexString(SHA256.HashData(new byte[] { 1, 2, 3, 4, 5, 6 })));
    }
}
