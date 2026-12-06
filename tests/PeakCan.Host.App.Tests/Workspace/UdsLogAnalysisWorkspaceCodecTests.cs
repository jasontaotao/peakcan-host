using System.IO;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.Core.Analysis.Uds;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Uds.Database;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class UdsLogAnalysisWorkspaceCodecTests
{
    private static readonly ReplayFrame[] Frames =
    [
        new(0, 0x7E0, 0x02, [0x10, 0x01], FrameFlags.None, IsExtended: false, Channel: 1, IsTransmit: null),
        new(0, 0x7E8, 0x06, [0x50, 0x01, 0x00, 0x32, 0x01, 0xF4], FrameFlags.None,
            IsExtended: false, Channel: 1, IsTransmit: null),
    ];

    private sealed class StubLoader : IUdsOfflineTraceLoader
    {
        public Task<UdsOfflineTraceLoadResult> LoadAsync(string path, CancellationToken ct = default)
            => Task.FromResult(new UdsOfflineTraceLoadResult(
                Frames, "ASC", UdsOfflineFixtures.FingerprintA));
    }

    private static UdsLogAnalysisViewModel NewVm()
        => new(
            new StubLoader(),
            new UdsOfflineAnalyzer(),
            AppShellViewModelTests.NewAiConversationVm(),
            Substitute.For<IFileDialogService>(),
            Substitute.For<IUdsExportPrompt>(),
            new DidDatabase(userJsonPath: null),
            new RoutineDatabase(userJsonPath: null),
            new OdxImportViewModel(Substitute.For<IOdxImportService>()));

    private static UdsLogAnalysisWorkspaceCodec NewCodec(UdsLogAnalysisViewModel vm)
        => new(() => vm, NullLogger<UdsLogAnalysisWorkspaceCodec>.Instance);

    /// <summary>Apply 会触发恢复分析，文件必须真实存在。</summary>
    private static string ExistingFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"uds-codec-{Guid.NewGuid():N}.asc");
        File.WriteAllText(path, "header");
        return path;
    }

    [Fact]
    public async Task ViewState_Captures_Report_Address_Not_Input_Boxes()
    {
        var vm = NewVm();
        vm.FilePath = "C:\\logs\\a.asc";
        vm.ChannelText = "1";
        await vm.AnalyzeAsync();
        vm.Report.Should().NotBeNull("前提：分析成功并提交报告");
        var reportSourcePath = vm.Report!.SourcePath;
        // 分析完成后用户改了输入框和文件路径但没有重新分析：state 必须仍取报告。
        vm.FilePath = "C:\\logs\\different.asc";
        vm.ChannelText = "9";
        vm.RequestIdText = "123";
        vm.ResponseIdText = "456";

        var state = NewCodec(vm).Capture("uds.logAnalysis", new JsonObject(), WorkspaceViewStateContext.Empty);
        var config = state["udsOffline"]!.AsObject();

        config["channel"]!.GetValue<long>().Should().Be(1L);
        config["requestId"]!.GetValue<long>().Should().Be(0x7E0L);
        config["responseId"]!.GetValue<long>().Should().Be(0x7E8L);
        config["sourceFingerprint"]!.GetValue<string>().Should().Be(vm.Report!.SourceId);
        config["filePath"]!.GetValue<string>().Should().Be(reportSourcePath,
            "state 必须取报告的源路径，不能取用户后来改动的输入框");
    }

    [Fact]
    public void ViewState_Capture_Removes_Config_When_Report_Is_Null()
    {
        var vm = NewVm();
        var original = new JsonObject
        {
            ["udsOffline"] = new JsonObject { ["filePath"] = "old.asc" },
            ["futureField"] = "keep",
        };

        var state = NewCodec(vm).Capture("uds.logAnalysis", original, WorkspaceViewStateContext.Empty);

        state.AsObject().ContainsKey("udsOffline").Should().BeFalse("没有报告就不写半份配置");
        state["futureField"]!.GetValue<string>().Should().Be("keep", "未知字段必须保留");
    }

    [Fact]
    public async Task ViewState_Apply_Restores_File_And_Address_And_Analyzes()
    {
        var vm = NewVm();
        var file = ExistingFile();
        var state = new JsonObject
        {
            ["udsOffline"] = new JsonObject
            {
                ["filePath"] = file,
                ["sourceFingerprint"] = UdsOfflineFixtures.FingerprintA,
                ["channel"] = 1L,
                ["requestId"] = 0x7E0L,
                ["responseId"] = 0x7E8L,
                ["isExtended"] = false,
                ["functionalId"] = null,
            },
        };

        NewCodec(vm).Apply("uds.logAnalysis", state, WorkspaceViewStateContext.Empty);
        vm.PendingRestoreAnalysis.Should().NotBeNull();
        await vm.PendingRestoreAnalysis!;

        vm.FilePath.Should().Be(file);
        vm.ChannelText.Should().Be("1");
        vm.RequestIdText.Should().Be("7E0");
        vm.ResponseIdText.Should().Be("7E8");
        vm.FunctionalIdText.Should().BeEmpty();
        vm.IsExtended.Should().BeFalse();
        vm.Report.Should().NotBeNull();
    }

    [Fact]
    public void ViewState_Apply_Rejects_Invalid_Config()
    {
        var vm = NewVm();
        var state = new JsonObject
        {
            ["udsOffline"] = new JsonObject
            {
                ["filePath"] = "",
                ["sourceFingerprint"] = "not-a-fingerprint",
            },
        };

        var act = () => NewCodec(vm).Apply(
            "uds.logAnalysis", state, WorkspaceViewStateContext.Empty);

        act.Should().Throw<Exception>("非法配置必须让协调器记为失败视图，不能静默忽略");
    }

    [Fact]
    public void ViewState_Apply_Rejects_Invalid_Fingerprint()
    {
        var vm = NewVm();
        var state = new JsonObject
        {
            ["udsOffline"] = new JsonObject
            {
                ["filePath"] = ExistingFile(),
                ["sourceFingerprint"] = "not-a-fingerprint",
            },
        };

        var act = () => NewCodec(vm).Apply(
            "uds.logAnalysis", state, WorkspaceViewStateContext.Empty);

        act.Should().Throw<InvalidDataException>("非法指纹必须显式失败，不能静默忽略");
    }

    [Fact]
    public void ViewState_Apply_Rejects_Out_Of_Range_Address()
    {
        var vm = NewVm();
        var state = new JsonObject
        {
            ["udsOffline"] = new JsonObject
            {
                ["filePath"] = ExistingFile(),
                ["sourceFingerprint"] = UdsOfflineFixtures.FingerprintA,
                ["channel"] = 70000L,
                ["requestId"] = 0x7E0L,
                ["responseId"] = 0x7E8L,
                ["isExtended"] = false,
            },
        };

        var act = () => NewCodec(vm).Apply(
            "uds.logAnalysis", state, WorkspaceViewStateContext.Empty);

        act.Should().Throw<InvalidDataException>()
            .WithMessage("*channel*", "越界通道不能被 unchecked 截断成另一个合法地址");
    }

    [Fact]
    public async Task Apply_Twice_Does_Not_Start_Second_Analysis()
    {
        var vm = NewVm();
        var file = ExistingFile();
        var codec = NewCodec(vm);
        var state = new JsonObject
        {
            ["udsOffline"] = new JsonObject
            {
                ["filePath"] = file,
                ["sourceFingerprint"] = UdsOfflineFixtures.FingerprintA,
                ["channel"] = 1L,
                ["requestId"] = 0x7E0L,
                ["responseId"] = 0x7E8L,
                ["isExtended"] = false,
            },
        };

        codec.Apply("uds.logAnalysis", state, WorkspaceViewStateContext.Empty);
        var first = vm.PendingRestoreAnalysis;
        await first!;

        codec.Apply("uds.logAnalysis", state.DeepClone(), WorkspaceViewStateContext.Empty);

        vm.PendingRestoreAnalysis.Should().BeSameAs(first,
            "同一状态重复应用时报告指纹已匹配，不得再起一次分析");
    }
}
