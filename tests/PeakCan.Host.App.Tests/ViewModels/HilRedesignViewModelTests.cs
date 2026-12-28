using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.HIL.Core.HIL;
using PeakCan.HIL.Core.HIL.Serialization;
using PeakCan.Host.Core;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Analysis;
using PeakCan.Host.Core.HIL.Contracts;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.HilPreflight;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Infrastructure.HIL.Reporting;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class HilRedesignViewModelTests
{
    [Fact]
    public void Raw_Frame_Case_Can_Run_Without_Dbc()
    {
        var suite = WriteSuite(new TestCase("raw", "Raw", "", null,
            [TestCaseStep.Create(new AssertNoFrameStep(new CanId(0x100, FrameFormat.Standard), "1"))],
            null, []));
        var vm = NewVm();
        LoadSuite(vm, suite);
        vm.TracePath = "trace.asc";

        vm.CanRunForTest().Should().BeTrue(vm.RunDisabledReason);
        vm.BuildRunRequest(null).DbcPath.Should().BeNull();
    }

    [Fact]
    public void Selected_Case_Count_And_Tags_Are_Computed()
    {
        var testCase = new TestCase("signal", "Signal", "", null,
            [
                TestCaseStep.Create(new InjectFaultStep(
                    new CanId(0x100, FrameFormat.Standard),
                    PeakCan.HIL.Core.HIL.Contracts.FaultType.Drop,
                    "1", "0", null, 0, "f1")),
                TestCaseStep.Create(new AssertSignalStep("Msg.Sig", "1", "0")),
            ],
            null, []);
        var vm = NewVm();
        LoadSuite(vm, WriteSuite(testCase));

        vm.AvailableCases.Should().ContainSingle(vm.StatusMessage);
        vm.AvailableCases[0].CapabilityTags.Should().Contain(["故障注入", "信号判断"]);
        vm.SelectedCaseCountText.Should().Be("已选 1 / 共 1");
    }

    [Fact]
    public async Task Changing_Channel_Dbc_Invalidates_Confirmation_And_Shows_Source()
    {
        var connected = new[]
        {
            new HilViewModel.ConnectedChannel(0x51, BaudRate.Can500kbps, false, "USB1"),
            new HilViewModel.ConnectedChannel(0x52, BaudRate.Can500kbps, false, "USB2"),
        };
        var suite = WriteSuite(
            new TestCase("c1", "C1", "", null,
                [TestCaseStep.Create(new AssertNoFrameStep(new CanId(0x100, FrameFormat.Standard), "1"))],
                null, []),
            channels:
            [
                new ChannelConfig("bus-a", "USB1", BaudRate.Can500kbps, false, DbcPath: "suite-a.dbc"),
                new ChannelConfig("bus-b", "USB2", BaudRate.Can500kbps, false),
            ]);
        var vm = NewVm(connectedChannels: () => connected);
        LoadSuite(vm, suite);
        vm.SelectedMode = HilMode.Hardware;
        vm.ConfirmChannelBindingsCommand.Execute(null);
        vm.ChannelBindings.Should().HaveCount(2);
        vm.CanRunForTest().Should().BeTrue(vm.RunDisabledReason);

        var row = vm.ChannelBindings[1];
        row.DbcPathOverride = @"C:\override-b.dbc";

        row.DbcSourceLabel.Should().Be("界面覆盖");
        row.EffectiveDbcPath.Should().Be(@"C:\override-b.dbc");
        vm.CanRunForTest().Should().BeFalse();
        vm.RunDisabledReason.Should().Contain("确认");
    }

    [Fact]
    public async Task Channel_Dbc_Override_Survives_Confirmation_And_Run_Request()
    {
        var connected = new[]
        {
            new HilViewModel.ConnectedChannel(0x51, BaudRate.Can500kbps, false, "USB1"),
            new HilViewModel.ConnectedChannel(0x52, BaudRate.Can500kbps, false, "USB2"),
        };
        var suite = WriteSuite(
            new TestCase("c1", "C1", "", null,
                [TestCaseStep.Create(new AssertNoFrameStep(new CanId(0x100, FrameFormat.Standard), "1"))],
                null, []),
            channels:
            [
                new ChannelConfig("bus-a", "USB1", BaudRate.Can500kbps, false, DbcPath: "suite-a.dbc"),
                new ChannelConfig("bus-b", "USB2", BaudRate.Can500kbps, false),
            ]);
        var runner = Substitute.For<IHilRunnerService>();
        runner.RunAsync(Arg.Any<HilRunRequest>(), Arg.Any<IProgress<TestProgress>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result(CaseResult("C1", true))));
        runner.LastArtifactIssues.Returns([]);
        runner.LastCaseLogs.Returns((IReadOnlyDictionary<int, HilCaseLog>?)null);
        var vm = NewVm(runner: runner, connectedChannels: () => connected);
        LoadSuite(vm, suite);
        vm.SelectedMode = HilMode.Hardware;
        vm.ConfirmChannelBindingsCommand.Execute(null);

        vm.ChannelBindings[1].DbcPathOverride = @"C:\override-b.dbc";
        vm.ConfirmChannelBindingsCommand.Execute(null);

        // 确认/刷新连接后覆盖仍在，且运行请求携带覆盖路径。
        vm.ChannelBindings[1].DbcPathOverride.Should().Be(@"C:\override-b.dbc");
        vm.ChannelBindings[1].DbcSourceLabel.Should().Be("界面覆盖");
        vm.CanRunForTest().Should().BeTrue(vm.RunDisabledReason);

        await vm.RunCommand.ExecuteAsync(null);

        await runner.Received(1).RunAsync(
            Arg.Is<HilRunRequest>(r => r.HardwareChannels != null
                && r.HardwareChannels.Count == 2
                && r.HardwareChannels[1].DbcPath == @"C:\override-b.dbc"),
            Arg.Any<IProgress<TestProgress>>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Channel_Dbc_Override_Does_Not_Leak_To_Another_Suite()
    {
        var connected = new[]
        {
            new HilViewModel.ConnectedChannel(0x51, BaudRate.Can500kbps, false, "USB1"),
            new HilViewModel.ConnectedChannel(0x52, BaudRate.Can500kbps, false, "USB2"),
        };
        ChannelConfig[] channels =
        [
            new ChannelConfig("bus-a", "USB1", BaudRate.Can500kbps, false),
            new ChannelConfig("bus-b", "USB2", BaudRate.Can500kbps, false),
        ];
        var suiteA = WriteSuite(new TestCase("c1", "C1", "", null,
            [TestCaseStep.Create(new AssertNoFrameStep(new CanId(0x100, FrameFormat.Standard), "1"))], null, []), channels);
        var suiteB = WriteSuite(new TestCase("c2", "C2", "", null,
            [TestCaseStep.Create(new AssertNoFrameStep(new CanId(0x101, FrameFormat.Standard), "1"))], null, []), channels);
        var vm = NewVm(connectedChannels: () => connected);
        LoadSuite(vm, suiteA);
        vm.ChannelBindings[0].DbcPathOverride = @"C:\a-override.dbc";

        LoadSuite(vm, suiteB);

        vm.ChannelBindings[0].DbcPathOverride.Should().BeNull();
        vm.ChannelBindings[0].DbcSourceLabel.Should().NotBe("界面覆盖");
    }

    [Fact]
    public async Task Trial_Uses_Channel_Dbc_Override()
    {
        var usb1 = Substitute.For<ICanChannel>();
        usb1.IsConnected.Returns(true);
        var usb2 = Substitute.For<ICanChannel>();
        usb2.IsConnected.Returns(true);
        var connected = new[]
        {
            new HilViewModel.ConnectedChannel(0x51, BaudRate.Can500kbps, false, "USB1", usb1),
            new HilViewModel.ConnectedChannel(0x52, BaudRate.Can500kbps, false, "USB2", usb2),
        };
        var suiteDbc = WriteFile(".dbc", "VERSION \"\"\nBO_ 256 SuiteBusMsg: 8 ECU\n");
        var overrideDbc = WriteFile(".dbc", "VERSION \"\"\nBO_ 256 OverrideBusMsg: 8 ECU\n");
        var suite = WriteSuite(
            new TestCase("c1", "C1", "", null,
                [TestCaseStep.Create(new AssertNoFrameStep(new CanId(0x100, FrameFormat.Standard), "1"))],
                null, []),
            channels:
            [
                new ChannelConfig("bus-a", "USB1", BaudRate.Can500kbps, false),
                new ChannelConfig("bus-b", "USB2", BaudRate.Can500kbps, false, DbcPath: suiteDbc),
            ]);
        IReadOnlyList<TrialChannelContext>? received = null;
        var trial = Substitute.For<ITrialRunService>();
        trial.RunAsync(Arg.Any<string>(), Arg.Do<IReadOnlyList<TrialChannelContext>>(c => received = c),
            Arg.Any<CancellationToken>()).Returns(new TrialRunResult(true, [], false));
        var vm = NewVm(connectedChannels: () => connected, trialRunService: trial);
        LoadSuite(vm, suite);
        vm.SelectedMode = HilMode.Hardware;
        vm.ConfirmChannelBindingsCommand.Execute(null);

        vm.ChannelBindings[1].DbcPathOverride = overrideDbc;
        vm.ConfirmChannelBindingsCommand.Execute(null);
        await vm.TrialRunEnvironmentCommand.ExecuteAsync(null);

        received.Should().NotBeNull();
        received![1].Dbc.Should().NotBeNull();
        received[1].Dbc!.Messages.Should().Contain(m => m.Name == "OverrideBusMsg");
        received[1].Dbc!.Messages.Should().NotContain(m => m.Name == "SuiteBusMsg");
    }

    [Fact]
    public async Task Preflight_Uses_Channel_Dbc_Override_After_Confirmation()
    {
        var connected = new[]
        {
            new HilViewModel.ConnectedChannel(0x51, BaudRate.Can500kbps, false, "USB1"),
            new HilViewModel.ConnectedChannel(0x52, BaudRate.Can500kbps, false, "USB2"),
        };
        var dbc = WriteFile(".dbc", "VERSION \"\"\nBO_ 256 Msg: 8 ECU\n SG_ Sig : 0|8@1+ (1,0) [0|255] \"\" ECU\n");
        var suite = WriteSuite(
            new TestCase("c1", "C1", "", null,
                [TestCaseStep.Create(new AssertSignalStep("Msg.Sig", "1", "0"))],
                null, []),
            channels:
            [
                new ChannelConfig("bus-a", "USB1", BaudRate.Can500kbps, false),
                new ChannelConfig("bus-b", "USB2", BaudRate.Can500kbps, false),
            ]);
        var vm = NewVm(connectedChannels: () => connected,
            preflightService: new SuitePreflightService(NullLogger<SuitePreflightService>.Instance));
        try
        {
            LoadSuite(vm, suite);
            vm.SelectedMode = HilMode.Hardware;
            vm.ConfirmChannelBindingsCommand.Execute(null);
            await WaitForPreflight(vm);
            vm.PreflightIssues.Should().Contain(i => i.Code == "DBC_REQUIRED");

            vm.ChannelBindings[0].DbcPathOverride = dbc;
            vm.ConfirmChannelBindingsCommand.Execute(null);
            await WaitForPreflight(vm);

            vm.WorkflowState.Should().Be(HilWorkflowState.Ready);
            vm.PreflightIssues.Should().NotContain(i => i.Severity == PreflightSeverity.Critical);
            vm.DbcSummary.Should().Be("DBC 已按通道配置");

            // 切到非 Hardware 模式后，界面覆盖不再参与预检与运行绑定。
            vm.SelectedMode = HilMode.TraceReplay;
            vm.TracePath = WriteFile(".asc", "date Wed Jun 28 10:00:00.000 2026\nbase hex timestamps absolute\n0.000000 1 200 1 00\n");
            await WaitForPreflight(vm);
            vm.ChannelBindings[0].IsOverrideActive.Should().BeFalse();
            vm.ChannelBindings[0].DbcSourceLabel.Should().Be("非硬件模式忽略");
            vm.PreflightIssues.Should().Contain(i => i.Code == "DBC_REQUIRED");
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public void Log_Directory_Display_Uses_Shared_Resolver()
    {
        var vm = NewVm();
        vm.CaseLogDirectory = "  ";
        vm.LogDirectoryDisplay.Should().Be(HilCaseLogDirectory.Resolve(null));

        vm.CaptureCaseLogs = false;
        vm.LogDirectoryDisplay.Should().Be("未开启记录");
    }

    [Fact]
    public void Result_Selection_And_Tab_State_Are_Visible()
    {
        var vm = NewVm();
        vm.MainTabIndex.Should().Be(0);
        vm.RunDisabledReason.Should().Be("请选择测试套件");
    }

    [Fact]
    public void Inject_Fault_Status_Is_Action_State_Not_Pass()
    {
        HilStatusText.Step(TestCaseStepKind.InjectFault, StepStatus.Passed).Should().Be("已执行");
        HilStatusText.Step(TestCaseStepKind.InjectFault, StepStatus.Failed).Should().Be("执行失败");
        HilStatusText.Step(TestCaseStepKind.AssertSignal, StepStatus.Passed).Should().Be("通过");
    }

    [Fact]
    public async Task Preflight_Completion_Exposes_Visible_Issues_And_Blocks_Run()
    {
        var suite = WriteFile(".suite.json", "{ not valid json");
        var trace = WriteFile(".asc", "date Wed Jun 28 10:00:00.000 2026\nbase hex timestamps absolute\n0.000000 1 200 1 00\n");
        var vm = new HilViewModel(
            Substitute.For<IHilRunnerService>(),
            NullLogger<HilViewModel>.Instance,
            Substitute.For<IFileDialogService>(),
            Substitute.For<IHilAnalysisService>(),
            Substitute.For<IHilReportService>(),
            preflightService: new SuitePreflightService(NullLogger<SuitePreflightService>.Instance));
        try
        {
            vm.SuitePath = suite;
            vm.TracePath = trace;
            vm.WorkflowState.Should().Be(HilWorkflowState.PreflightRunning);
            var timeout = DateTime.UtcNow.AddSeconds(5);
            while (vm.WorkflowState == HilWorkflowState.PreflightRunning && DateTime.UtcNow < timeout)
                await Task.Delay(50);

            vm.WorkflowState.Should().Be(HilWorkflowState.Blocked);
            vm.PreflightIssues.Should().Contain(i => i.Code == "SUITE_JSON_INVALID"
                && i.Severity == PreflightSeverity.Critical);
            vm.RunDisabledReason.Should().Contain("Suite JSON");
            vm.RunCommand.CanExecute(null).Should().BeFalse();
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public async Task Selecting_Result_Case_Shows_Only_That_Case_And_Run_Switches_Tab()
    {
        var suite = WriteSuite(
            new TestCase("fail", "Fail", "", null,
                [TestCaseStep.Create(new AssertNoFrameStep(new CanId(0x100, FrameFormat.Standard), "1"))], null, []),
            new TestCase("pass", "Pass", "", null,
                [TestCaseStep.Create(new AssertNoFrameStep(new CanId(0x101, FrameFormat.Standard), "1"))], null, []));
        var trace = WriteFile(".asc", "date Wed Jun 28 10:00:00.000 2026\nbase hex timestamps absolute\n0.000000 1 200 1 00\n");
        var runner = Substitute.For<IHilRunnerService>();
        runner.RunAsync(Arg.Any<HilRunRequest>(), Arg.Any<IProgress<TestProgress>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result(
                CaseResult("Fail", false),
                CaseResult("Pass", true))));
        runner.LastArtifactIssues.Returns([]);
        runner.LastCaseLogs.Returns((IReadOnlyDictionary<int, HilCaseLog>?)null);

        var vm = NewVm(runner: runner);
        LoadSuite(vm, suite);
        vm.TracePath = trace;
        await vm.RunCommand.ExecuteAsync(null);

        vm.MainTabIndex.Should().Be(1);
        vm.ResultsTree.Should().HaveCount(2);
        vm.VisibleResultTree.Should().ContainSingle();
        vm.VisibleResultTree[0].Name.Should().Be("Fail");
        vm.ResultsTree[0].Should().BeOfType<TestCaseNode>()
            .Which.Steps[0].Status.Should().Be("失败");

        vm.SelectedResult = vm.Results[1];
        vm.VisibleResultTree.Should().ContainSingle();
        vm.VisibleResultTree[0].Name.Should().Be("Pass");
        vm.SelectedCaseLogPath.Should().BeNull();
    }

    [Fact]
    public async Task Editing_Directory_After_Run_Start_Does_Not_Change_Frozen_Request()
    {
        var suite = WriteSuite(new TestCase("c1", "C1", "", null,
            [TestCaseStep.Create(new AssertNoFrameStep(new CanId(0x100, FrameFormat.Standard), "1"))], null, []));
        var trace = WriteFile(".asc", "date Wed Jun 28 10:00:00.000 2026\nbase hex timestamps absolute\n0.000000 1 200 1 00\n");
        var runner = new BlockingRunner();
        var vm = NewVm(runner: runner);
        LoadSuite(vm, suite);
        vm.TracePath = trace;
        vm.CaptureCaseLogs = true;
        vm.CaseLogDirectory = @"C:\logs\before";

        var run = vm.RunCommand.ExecuteAsync(null);
        await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var before = HilCaseLogDirectory.Resolve(@"C:\logs\before");
        runner.Captured!.CaseLogDirectory.Should().Be(before);

        vm.CaseLogDirectory = @"C:\logs\after";
        runner.Release.SetResult(Result(CaseResult("C1", true)));
        await run;

        runner.Captured.CaseLogDirectory.Should().Be(before);
        vm.ActiveResultView!.Frozen.CaseLogDirectory.Should().Be(before);
    }

    private static HilViewModel NewVm(
        IConnectedChannelsSource? source = null,
        IHilRunnerService? runner = null,
        Func<IReadOnlyList<HilViewModel.ConnectedChannel>>? connectedChannels = null,
        ITrialRunService? trialRunService = null,
        SuitePreflightService? preflightService = null) => new(
        runner ?? Substitute.For<IHilRunnerService>(),
        NullLogger<HilViewModel>.Instance,
        Substitute.For<IFileDialogService>(),
        Substitute.For<IHilAnalysisService>(),
        Substitute.For<IHilReportService>(),
        connectedChannels: connectedChannels,
        connectedChannelsSource: source,
        trialRunService: trialRunService,
        preflightService: preflightService);

    [Fact]
    public async Task Single_Channel_Suite_Dbc_Is_Reflected_In_DbcSummary()
    {
        var dbc = WriteFile(".dbc", "VERSION \"\"\nBO_ 256 Msg: 8 ECU\n SG_ Sig : 0|8@1+ (1,0) [0|255] \"\" ECU\n");
        var suite = WriteSuite(
            [new TestCase("c1", "C1", "", null,
                [TestCaseStep.Create(new AssertSignalStep("Msg.Sig", "1", "0"))],
                null, [])],
            [new ChannelConfig("bus-a", "USB1", BaudRate.Can500kbps, false, DbcPath: dbc)]);
        var vm = NewVm(preflightService: new SuitePreflightService(NullLogger<SuitePreflightService>.Instance));
        try
        {
            LoadSuite(vm, suite);
            await WaitForPreflight(vm);

            vm.ChannelBindings.Should().BeEmpty();
            vm.DbcSummary.Should().Be("DBC 已按通道配置");
        }
        finally
        {
            vm.Dispose();
        }
    }

    private static async Task WaitForPreflight(HilViewModel vm)
    {
        var timeout = DateTime.UtcNow.AddSeconds(5);
        while ((vm.WorkflowState == HilWorkflowState.PreflightRunning || vm.WorkflowState == HilWorkflowState.Idle)
            && DateTime.UtcNow < timeout)
            await Task.Delay(50);
        vm.WorkflowState.Should().NotBe(HilWorkflowState.PreflightRunning).And.NotBe(HilWorkflowState.Idle);
    }

    private static void LoadSuite(HilViewModel vm, string path)
    {
        vm.SuitePath = path;
        vm.ReloadSuiteCommand.Execute(null);
    }

    private static string WriteSuite(params TestCase[] cases) => WriteSuite(cases, null);

    private static string WriteSuite(TestCase testCase, IReadOnlyList<ChannelConfig>? channels) =>
        WriteSuite([testCase], channels);

    private static string WriteSuite(TestCase[] cases, IReadOnlyList<ChannelConfig>? channels)
    {
        var suite = new TestSuite("S", cases, [], [], new TestSuiteConfig(), Channels: channels);
        return WriteFile(".suite.json", JsonSerializer.Serialize(suite, HILJsonOptions.Default));
    }

    private static string WriteFile(string extension, string content)
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{Guid.NewGuid():N}{extension}");
        File.WriteAllText(path, content);
        return path;
    }

    private static TestSuiteResult Result(params TestCaseResult[] cases) =>
        new("S", cases.Length, cases.Count(c => c.Passed), cases.Count(c => !c.Passed), 0, 10, [], cases);

    private static TestCaseResult CaseResult(string name, bool passed) => new(
        name.ToLowerInvariant(), name, passed, passed ? null : "bad", 1, 1,
        passed ? 1 : 0, passed ? 0 : 1, 0, 0,
        [
            new StepResult(0, TestCaseStepKind.AssertSignal, "step",
                passed ? StepStatus.Passed : StepStatus.Failed, passed ? "ok" : "bad", null, null, 1)
        ]);

    private sealed class BlockingRunner : IHilRunnerService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<TestSuiteResult> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public HilRunRequest? Captured { get; private set; }
        public DbcDocument? LastDbcDocument => null;
        public IReadOnlyDictionary<ChannelId, DbcDocument>? LastPerChannelDbcs => null;
        public string? LastCaseLogDirectory => null;
        public IReadOnlyDictionary<int, HilCaseLog>? LastCaseLogs => null;
        public IReadOnlyList<HilArtifactIssue> LastArtifactIssues => [];

        public async Task<TestSuiteResult> RunAsync(
            HilRunRequest request, IProgress<TestProgress>? progress = null, CancellationToken ct = default)
        {
            Captured = request;
            Started.TrySetResult();
            return await Release.Task.WaitAsync(ct);
        }
    }
}
