using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;
using PeakCan.HIL.Core.Uds.IsoTp;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Analysis;
using PeakCan.Host.Core.HIL.Contracts;
using PeakCan.Host.Core.Uds.FlashPipeline;
using PeakCan.Host.Infrastructure.HIL.Reporting;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// Task 12：刷写/HIL 双向启动门禁。证明互斥是真实的（barrier 竞态），并逐入口证明
/// 「门禁被占用时命令直接返回、不进入运行态」，以及每条早退路径都释放 lease。
/// </summary>
public sealed class HilFlashGateTests
{
    [Fact]
    public async Task Barrier_Race_Lets_Exactly_One_Side_Win()
    {
        var gate = new DiagnosticOperationGate();
        using var barrier = new Barrier(2);
        var results = new bool[2];

        var flash = Task.Run(() =>
        {
            barrier.SignalAndWait();
            if (gate.TryAcquire(DiagnosticOperationOwner.Flash, out var lease))
            {
                results[0] = true;
                Thread.Sleep(20);
                lease.Dispose();
            }
        });
        var hil = Task.Run(() =>
        {
            barrier.SignalAndWait();
            if (gate.TryAcquire(DiagnosticOperationOwner.HilRun, out var lease))
            {
                results[1] = true;
                Thread.Sleep(20);
                lease.Dispose();
            }
        });

        await Task.WhenAll(flash, hil);

        results.Count(r => r).Should().Be(1);
    }

    // ---- Flash entry point ----

    [Fact]
    public async Task Flash_Start_Is_Refused_When_Hil_Holds_The_Gate()
    {
        var gate = new DiagnosticOperationGate();
        gate.TryAcquire(DiagnosticOperationOwner.HilTrial, out var hilLease).Should().BeTrue();
        var factory = new ThrowingFactory();
        var vm = NewFlashVm(gate, factory);

        await vm.StartAsync();

        vm.IsFlashing.Should().BeFalse("被 HIL 拦住时不得进入运行态");
        vm.Status.Should().Be(FlashStatus.Failed);
        vm.StatusMessage.Should().Contain("HIL");
        factory.BuildCount.Should().Be(0, "门禁拦住时不得进入预检/建栈");

        // 释放 HIL 租约后，被拒路径复位的 _startGate 必须允许下一次 Start 真正越过门禁。
        // 只留 SecurityAccess 让预检通过；建栈由 ThrowingFactory 拦下，用 BuildCount 证明已越过门禁。
        hilLease.Dispose();
        foreach (var step in vm.CurrentProfile.Steps.Where(s => s.Kind != FlashStepKind.SecurityAccess))
            step.IsEnabled = false;
        vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess)
            .SecurityAccess!.ManualKeyHex = "AABBCCDD";

        await vm.StartAsync();

        factory.BuildCount.Should().Be(1, "释放 HIL 租约后第二次 Start 必须进入建栈");
        gate.CurrentOwner.Should().BeNull("第二次 Start 的异常路径也必须释放租约");
    }

    [Fact]
    public async Task Flash_Preflight_Failure_Releases_The_Lease()
    {
        var gate = new DiagnosticOperationGate();
        // 默认模板的 Manual 密钥为空 → 预检阻断，lease 必须由 StartAsync 的 finally 释放。
        var factory = new ThrowingFactory();
        var vm = NewFlashVm(gate, factory);

        await vm.StartAsync();

        factory.BuildCount.Should().Be(0, "预检阻断时不得建栈");
        vm.IsFlashing.Should().BeFalse();
        vm.Status.Should().Be(FlashStatus.Failed);
        gate.CurrentOwner.Should().BeNull();
        gate.TryAcquire(DiagnosticOperationOwner.HilRun, out var lease).Should().BeTrue();
        lease.Dispose();
    }

    [Fact]
    public async Task Flash_Startup_Exception_Releases_The_Lease()
    {
        var gate = new DiagnosticOperationGate();
        var factory = new ThrowingFactory();
        var vm = NewFlashVm(gate, factory);
        // 只留 SecurityAccess：绕过 DownloadTransfer 的固件要求，让预检通过、进入建栈，
        // 由 ThrowingFactory 在建栈时抛出——验证异常路径同样释放 lease。
        foreach (var step in vm.CurrentProfile.Steps.Where(s => s.Kind != FlashStepKind.SecurityAccess))
            step.IsEnabled = false;
        vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess)
            .SecurityAccess!.ManualKeyHex = "AABBCCDD";

        await vm.StartAsync();

        factory.BuildCount.Should().Be(1, "预检已通过，异常发生在建栈阶段");
        vm.Status.Should().Be(FlashStatus.Failed);
        vm.IsFlashing.Should().BeFalse();
        gate.CurrentOwner.Should().BeNull();
        gate.TryAcquire(DiagnosticOperationOwner.HilRun, out var lease).Should().BeTrue();
        lease.Dispose();
    }

    // ---- HIL Run entry point ----

    [Fact]
    public async Task Hil_Run_Is_Refused_When_Flash_Holds_The_Gate()
    {
        var gate = new DiagnosticOperationGate();
        gate.TryAcquire(DiagnosticOperationOwner.Flash, out var flashLease).Should().BeTrue();
        var vm = NewHilVm(gate);

        await vm.RunAsync();

        vm.IsRunning.Should().BeFalse("被刷写拦住时不得进入运行态");
        vm.StatusMessage.Should().Contain("刷写进行中");
        flashLease.Dispose();
    }

    [Fact]
    public async Task Hil_Run_Releases_The_Lease_When_The_Run_Throws()
    {
        var gate = new DiagnosticOperationGate();
        var runner = Substitute.For<IHilRunnerService>();
        runner.RunAsync(Arg.Any<HilRunRequest>(), Arg.Any<IProgress<TestProgress>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<TestSuiteResult>(new InvalidOperationException("boom")));
        var vm = NewHilVm(gate, runner);

        await vm.RunAsync();

        vm.IsRunning.Should().BeFalse();
        gate.CurrentOwner.Should().BeNull();
        gate.TryAcquire(DiagnosticOperationOwner.Flash, out var lease).Should().BeTrue();
        lease.Dispose();
    }

    // ---- HIL Trial entry point ----

    [Fact]
    public async Task Hil_Trial_Is_Refused_When_Flash_Holds_The_Gate()
    {
        var gate = new DiagnosticOperationGate();
        gate.TryAcquire(DiagnosticOperationOwner.Flash, out var flashLease).Should().BeTrue();
        var vm = NewHilVm(gate, trialRunService: Substitute.For<ITrialRunService>());

        vm.TrialRunEnvironmentCommand.Execute(null);
        await vm.TrialRunEnvironmentCommand.ExecutionTask!;

        vm.IsTrialing.Should().BeFalse("被刷写拦住时不得进入试运行态");
        vm.TrialRunStatus.Should().Contain("刷写或 HIL 运行进行中");
        flashLease.Dispose();
    }

    [Fact]
    public async Task Hil_Trial_Null_Service_Releases_The_Lease()
    {
        var gate = new DiagnosticOperationGate();
        var vm = NewHilVm(gate); // 无 trialRunService → 早退

        vm.TrialRunEnvironmentCommand.Execute(null);
        await vm.TrialRunEnvironmentCommand.ExecutionTask!;

        vm.TrialRunStatus.Should().Be("试运行服务不可用");
        gate.CurrentOwner.Should().BeNull();
        gate.TryAcquire(DiagnosticOperationOwner.Flash, out var lease).Should().BeTrue();
        lease.Dispose();
    }

    [Fact]
    public async Task Hil_Trial_Zero_Channels_Releases_The_Lease()
    {
        var gate = new DiagnosticOperationGate();
        // 未注入通道源 → BuildTrialChannelsAsync 返回空 → 早退
        var vm = NewHilVm(gate, trialRunService: Substitute.For<ITrialRunService>());

        vm.TrialRunEnvironmentCommand.Execute(null);
        await vm.TrialRunEnvironmentCommand.ExecutionTask!;

        vm.TrialRunStatus.Should().Be("请先连接通道");
        gate.CurrentOwner.Should().BeNull();
        gate.TryAcquire(DiagnosticOperationOwner.Flash, out var lease).Should().BeTrue();
        lease.Dispose();
    }

    // ---- helpers ----

    private static FlashPanelViewModel NewFlashVm(
        DiagnosticOperationGate gate, ISecondaryFlashStackFactory factory)
        => new(factory, NullLogger<FlashPanelViewModel>.Instance, operationGate: gate);

    private static HilViewModel NewHilVm(
        DiagnosticOperationGate gate,
        IHilRunnerService? runner = null,
        ITrialRunService? trialRunService = null,
        IConnectedChannelsSource? connectedChannelsSource = null)
        => new(
            runner ?? Substitute.For<IHilRunnerService>(),
            NullLogger<HilViewModel>.Instance,
            Substitute.For<IFileDialogService>(),
            Substitute.For<IHilAnalysisService>(),
            Substitute.For<IHilReportService>(),
            connectedChannelsSource: connectedChannelsSource,
            trialRunService: trialRunService,
            operationGate: gate);

    private sealed class ThrowingFactory : ISecondaryFlashStackFactory
    {
        public int BuildCount { get; private set; }

        public ISecondaryFlashStack Build(FlashStepSnapshot securityStep, CanIdConfig programmingCanId)
        {
            BuildCount++;
            throw new InvalidOperationException("boom");
        }
    }
}
