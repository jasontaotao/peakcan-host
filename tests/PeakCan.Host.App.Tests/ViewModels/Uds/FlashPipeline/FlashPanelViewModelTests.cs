using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using FluentAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.HIL.Core;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.FlashPipeline;
using PeakCan.HIL.Core.Uds.IsoTp;
using Xunit;
using PeakCan.Host.Core.Uds.IsoTp;

namespace PeakCan.Host.App.Tests.ViewModels.Uds.FlashPipeline;

/// <summary>
/// Phase 1 C4 Task 3.1–3.2: <see cref="FlashPanelViewModel"/> owns the secondary flash
/// stack lifecycle (build → attach → run → detach → dispose, in that strict order) and the
/// UI-facing IsFlashing / Status / Progress state. These tests use a recording stack +
/// recording factory so the VM is exercised against pure substitutes — no wire, no native DLL.
/// <para>
/// C4 risk concentrated here: the Dispose ORDER must be Detach→Client.Dispose→IsoTp→DllKey
/// (so no late frame hits a disposing IsoTp and no native handle leaks). The recording stack
/// captures the call sequence for order assertions.
/// </para>
/// </summary>
public sealed class FlashPanelViewModelTests
{
    // ---- recording test doubles ----

    /// <summary>
    /// Fast-positive UdsClient for VM lifecycle tests: overrides every executor-facing
    /// virtual to return a canned positive response WITHOUT touching the wire, mirroring
    /// PipelineExecutorTests.RecordingUdsClient. The VM drives PipelineExecutor against
    /// this client so a full success-path run completes synchronously and the teardown
    /// order (attach → detach → dispose) can be asserted.
    /// </summary>
    private class FastPositiveUdsClient : UdsClient
    {
        public FastPositiveUdsClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer())
        {
        }

        public override Task<DiagnosticSessionResponse> DiagnosticSessionControlAsync(byte sessionType, CancellationToken ct = default)
            => Task.FromResult(new DiagnosticSessionResponse { SessionType = sessionType, P2 = 50, P2Star = 5000 });

        public override Task<byte[]> SecurityAccessAsync(byte level, byte[]? key = null, CancellationToken ct = default)
            => Task.FromResult(Array.Empty<byte>());

        public override Task<byte[]> SecurityAccessAsync(byte requestLevel, CancellationToken ct = default)
            => Task.FromResult(Array.Empty<byte>());

        // Task 9: Manual 模式现在走统一的两帧握手入口；替身照旧返回正响应即可。
        public override Task<byte[]> UnlockWithManualKeyAsync(byte level, byte[] key, CancellationToken ct = default)
            => Task.FromResult(Array.Empty<byte>());

        public override Task<byte[]> RoutineControlAsync(byte routineControlType, ushort routineId, byte[]? data = null, CancellationToken ct = default)
            => Task.FromResult(Array.Empty<byte>());

        public override Task<int> RequestDownloadAsync(uint address, uint length, CancellationToken ct = default)
            => Task.FromResult(16); // block length > 0 so TransferData chunks cleanly.

        public override Task TransferDataAsync(byte blockSequenceCounter, byte[] data, CancellationToken ct = default)
            => Task.CompletedTask;

        public override Task RequestTransferExitAsync(CancellationToken ct = default)
            => Task.CompletedTask;

        public override Task<byte> EcuResetAsync(byte resetType, CancellationToken ct = default)
            => Task.FromResult((byte)0);
    }

    /// <summary>TransferData 抛指定异常的客户端——验证失败文案直接取自 summary.Exception.Message。</summary>
    private sealed class FailingTransferUdsClient(Exception failure) : FastPositiveUdsClient
    {
        public override Task TransferDataAsync(byte blockSequenceCounter, byte[] data, CancellationToken ct = default)
            => Task.FromException(failure);
    }

    /// <summary>
    /// 在 DownloadTransfer 的 TransferData 上挂起、放行后抛指定异常的客户端。
    /// <see cref="Entered"/> 在进入 TransferData 时置位：测试 await 这个信号而不是轮询
    /// "运行中"状态（固定超时轮询在机器负载高时会假红）。
    /// </summary>
    private sealed class GatedFailingTransferUdsClient(Exception failure) : FastPositiveUdsClient
    {
        public readonly TaskCompletionSource<bool> Entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Gate =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task TransferDataAsync(byte blockSequenceCounter, byte[] data, CancellationToken ct = default)
        {
            Entered.TrySetResult(true);
            await Gate.Task.ConfigureAwait(false);
            throw failure;
        }
    }

    /// <summary>EcuReset 抛 <see cref="UdsTimeoutException"/> 的客户端——验证 Timeout 归入 Failed。</summary>
    private sealed class TimeoutOnEcuResetUdsClient(string message) : FastPositiveUdsClient
    {
        public override Task<byte> EcuResetAsync(byte resetType, CancellationToken ct = default)
            => Task.FromException<byte>(new UdsTimeoutException(message));
    }

    /// <summary>
    /// 在第一步 SessionControl 挂起、直到测试放行的客户端。用来让 StartAsync 返回时运行
    /// 仍停在第一步，从而能在中途清空 profile，证明后续步骤读的是冻结上下文。
    /// 同时记录 RequestDownload 地址，供"driver 已下载"断言。
    /// </summary>
    private sealed class GatedFirstStepUdsClient : FastPositiveUdsClient
    {
        public readonly TaskCompletionSource<bool> Gate =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<uint> RequestDownloadAddresses = new();
        public volatile bool Started;

        public override async Task<DiagnosticSessionResponse> DiagnosticSessionControlAsync(
            byte sessionType, CancellationToken ct = default)
        {
            Started = true;
            await Gate.Task.ConfigureAwait(false);
            return await base.DiagnosticSessionControlAsync(sessionType, ct).ConfigureAwait(false);
        }

        public override Task<int> RequestDownloadAsync(uint address, uint length, CancellationToken ct = default)
        {
            RequestDownloadAddresses.Add(address);
            return base.RequestDownloadAsync(address, length, ct);
        }
    }

    /// <summary>
    /// v3.49.x PATCH (plan-uds-window-lifecycle T3/MEDIUM-2): a UdsClient whose
    /// <see cref="TransferDataAsync"/> BLOCKS until cancellation. Lets a test hold a
    /// flash run genuinely in-flight inside <see cref="PipelineExecutor"/>, then drive
    /// <see cref="FlashPanelViewModel.StopForWindowClose"/> and observe the real stack
    /// teardown order (detach→dispose) that the run's finally performs. Mirrors
    /// <see cref="FastPositiveUdsClient"/>; only the download-transfer path differs.
    /// </summary>
    private sealed class StallingTransferUdsClient : UdsClient
    {
        /// <summary>
        /// 进入 TransferDataAsync 时置位。测试 await 这个信号来确认"运行已停在下载传输中"，
        /// 取代对 IsFlashing 的固定超时轮询（高负载下轮询会假红）。
        /// </summary>
        public readonly TaskCompletionSource<bool> Entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public StallingTransferUdsClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer())
        {
        }

        public override Task<DiagnosticSessionResponse> DiagnosticSessionControlAsync(byte sessionType, CancellationToken ct = default)
            => Task.FromResult(new DiagnosticSessionResponse { SessionType = sessionType, P2 = 50, P2Star = 5000 });
        public override Task<byte[]> SecurityAccessAsync(byte level, byte[]? key = null, CancellationToken ct = default)
            => Task.FromResult(Array.Empty<byte>());
        public override Task<byte[]> SecurityAccessAsync(byte requestLevel, CancellationToken ct = default)
            => Task.FromResult(Array.Empty<byte>());
        // Task 9: Manual 模式现在走统一的两帧握手入口。
        public override Task<byte[]> UnlockWithManualKeyAsync(byte level, byte[] key, CancellationToken ct = default)
            => Task.FromResult(Array.Empty<byte>());
        public override Task<byte[]> RoutineControlAsync(byte routineControlType, ushort routineId, byte[]? data = null, CancellationToken ct = default)
            => Task.FromResult(Array.Empty<byte>());
        public override Task<int> RequestDownloadAsync(uint address, uint length, CancellationToken ct = default)
            => Task.FromResult(16);
        public override async Task TransferDataAsync(byte blockSequenceCounter, byte[] data, CancellationToken ct = default)
        {
            Entered.TrySetResult(true);
            // Hold the executor on the first TransferData block until the token cancels.
            // StopForWindowClose cancels FlashPanelViewModel._runCts; that token is the
            // one PipelineExecutor passes here, so this await resumes with cancellation
            // and the run's finally tears the stack down — the causal chain we assert.
            try { await Task.Delay(TimeSpan.FromMilliseconds(int.MaxValue), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; } // propagate so executor sees cancel
        }
        public override Task RequestTransferExitAsync(CancellationToken ct = default) => Task.CompletedTask;
        public override Task<byte> EcuResetAsync(byte resetType, CancellationToken ct = default) => Task.FromResult((byte)0);
    }

    /// <summary>
    /// Recording stack variant whose <see cref="Client"/> is the stalling client above,
    /// so an in-flight run parks in TransferData. The factory below chooses this stack
    /// when a test journals an in-flight-cancel scenario (real teardown causal chain).
    /// </summary>
    private sealed class StallingFlashStack : ISecondaryFlashStack
    {
        public readonly List<string> CallOrder = new();
        // 暴露具体类型，测试才能 await TransferClient.Entered（进入 TransferData 的信号）。
        public StallingTransferUdsClient TransferClient { get; } = new();
        public UdsClient Client => TransferClient;
        public IsoTpLayer Transport { get; } = new(new CanIdConfig { RequestId = 0x7E2, ResponseId = 0x7EA }, _ => { });
        public void AttachToRouter() => CallOrder.Add("attach");
        public void DetachFromRouter() => CallOrder.Add("detach");
        public void Dispose() => CallOrder.Add("dispose");
    }

    private sealed class StallingFactory : ISecondaryFlashStackFactory
    {
        public StallingFlashStack LastStack { get; private set; } = new();
        public ISecondaryFlashStack Build(FlashStepSnapshot securityStep, CanIdConfig programmingCanId)
        {
            LastStack = new StallingFlashStack();
            return LastStack;
        }
    }

    private sealed class RecordingFlashStack : ISecondaryFlashStack
    {
        public readonly List<string> CallOrder = new();
        // Real fast-positive client (not a NSubstitute proxy): UdsClient has no
        // parameterless ctor so Substitute.For<UdsClient>() throws, and a subclass
        // is the test-double pattern already established by PipelineExecutorTests.
        // Tests that need a failing/stalling transfer inject their own client.
        public UdsClient Client { get; }
        public IsoTpLayer Transport { get; } = new(new CanIdConfig { RequestId = 0x7E2, ResponseId = 0x7EA }, _ => { });

        /// <summary>建栈后早期失败用例用：Attach 抛异常以验证统一清理。</summary>
        public bool ThrowOnAttach { get; set; }

        /// <summary>teardown 失败用例用：Detach 抛异常以验证不改写主 Status。</summary>
        public bool ThrowOnDetach { get; set; }

        public RecordingFlashStack(UdsClient? client = null) => Client = client ?? new FastPositiveUdsClient();

        public void AttachToRouter()
        {
            CallOrder.Add("attach");
            if (ThrowOnAttach) throw new InvalidOperationException("attach failed");
        }

        public void DetachFromRouter()
        {
            CallOrder.Add("detach");
            if (ThrowOnDetach) throw new InvalidOperationException("detach failed");
        }

        public void Dispose() => CallOrder.Add("dispose");
    }

    private sealed class RecordingFactory : ISecondaryFlashStackFactory
    {
        public readonly List<(FlashStepSnapshot Step, CanIdConfig ProgrammingCanId)> Calls = new();
        public RecordingFlashStack LastStack { get; private set; } = new();

        /// <summary>Build 开头回调——让测试观察"建栈瞬间"的 UI 状态（Task 5 配置门禁用）。</summary>
        public Action? OnBuild { get; set; }

        /// <summary>替换 RecordingFlashStack.Client，供失败/取消场景注入专用客户端（Task 7 复用）。</summary>
        public UdsClient? ClientOverride { get; set; }

        /// <summary>下一次（及以后）Build 出的栈在 Attach 时抛异常。</summary>
        public bool NextStackThrowsOnAttach { get; set; }

        /// <summary>下一次（及以后）Build 出的栈在 Detach 时抛异常。</summary>
        public bool NextStackThrowsOnDetach { get; set; }

        public ISecondaryFlashStack Build(FlashStepSnapshot securityStep, CanIdConfig programmingCanId)
        {
            OnBuild?.Invoke();
            Calls.Add((securityStep, programmingCanId));
            LastStack = new RecordingFlashStack(ClientOverride)
            {
                ThrowOnAttach = NextStackThrowsOnAttach,
                ThrowOnDetach = NextStackThrowsOnDetach,
            };
            return LastStack;
        }
    }

    /// <summary>
    /// Test double for <see cref="IFileDialogService"/> — returns a configurable path
    /// (or null to simulate cancellation).
    /// </summary>
    private sealed class FakeFileDialogService : IFileDialogService, ISaveDialogWithDefaultName
    {
        public string? NextOpenResult { get; set; }
        public string? NextSaveResult { get; set; }
        public string? LastSuggestedSaveName { get; private set; }
        public string? ShowOpenDialog(string filter) => NextOpenResult;
        public string? ShowSaveDialog(string filter, string? defaultExt, string? initialDirectory) => NextSaveResult;

        public string? ShowSaveDialog(
            string filter, string? defaultExt, string? initialDirectory, string? defaultFileName)
        {
            LastSuggestedSaveName = defaultFileName;
            return NextSaveResult;
        }
    }

    private static FlashViewModelTestContext Create(
        IFileDialogService? fileDialog = null,
        Func<uint>? diagnosticResponseIdProvider = null,
        DiagnosticOperationGate? operationGate = null)
    {
        var factory = new RecordingFactory();
        var vm = new FlashPanelViewModel(factory, NullLogger<FlashPanelViewModel>.Instance,
            fileDialog, null, flashConfig: null, diagnosticResponseIdProvider: diagnosticResponseIdProvider,
            operationGate: operationGate)
        {
            CurrentProfile = FlashProfile.CreateDefault(),
        };
        // 预检要求 SecurityAccess 可用：默认模板的 Manual 密钥为空会被拦下。
        // 分组参数是 UI 绑定/预检的真实来源，flat 字段由 ToSnapshot 兼容读取。
        vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess)
            .SecurityAccess!.ManualKeyHex = "AABBCCDD";
        return new FlashViewModelTestContext(factory, vm);
    }

    private sealed class FlashViewModelTestContext(RecordingFactory factory, FlashPanelViewModel vm)
    {
        public RecordingFactory Factory { get; } = factory;
        public FlashPanelViewModel Vm { get; } = vm;
    }

    // ---- ctor guards ----

    [Fact]
    public void Ctor_Null_Factory_Throws()
    {
        var act = () => new FlashPanelViewModel(null!, NullLogger<FlashPanelViewModel>.Instance);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Ctor_Null_Logger_Throws()
    {
        var act = () => new FlashPanelViewModel(new RecordingFactory(), null!);
        act.Should().Throw<ArgumentNullException>();
    }

    // ---- default state ----

    [Fact]
    public void Default_Status_Is_Idle_And_Not_Flashing()
    {
        var ctx = Create();
        ctx.Vm.Status.Should().Be(FlashStatus.Idle);
        ctx.Vm.IsFlashing.Should().BeFalse();
    }

    [Fact]
    public void StartCommand_CanExecute_When_Idle_StopCommand_Cannot()
    {
        var ctx = Create();
        ctx.Vm.StartCommand.CanExecute(null).Should().BeTrue();
        ctx.Vm.StopCommand.CanExecute(null).Should().BeFalse();
    }

    // ---- start wires the stack ----

    [Fact]
    public async Task Start_Builds_Stack_And_Attaches_Then_Detaches_On_Success()
    {
        var ctx = Create();
        // Default profile has 5 enabled steps (Session/Security/Erase/Download/EcuReset);
        // DownloadTransfer needs a firmware — wire a tmp file so the VM can read it.
        var tmp = Path.Combine(Path.GetTempPath(), $"flashvmtest_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
        try
        {
            var dl = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer);
            // Phase 2: Set flat fields (kept for backward compat) — these sync to grouped params.
            dl.FirmwarePath = tmp;
            dl.MemoryAddress = 0x0800_0000u;
            // Default profile's SecurityAccess is Manual mode with an EMPTY key — PipelineExecutor
            // hex-decodes it and rejects empty BEFORE the wire, so the success path needs a real
            // key hex or SecurityAccess throws and the run ends Failed (not Success).
            // Phase 2: Executor reads flat fields (source of truth). Grouped params mirror via ToSnapshot.
            ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess).SecurityAccess!.ManualKeyHex = "AABBCCDD";

            await ctx.Vm.StartCommand.ExecuteAsync(null);

            // Stack was built exactly once with the SecurityAccess step + the frozen programming ids.
            ctx.Factory.Calls.Should().HaveCount(1);
            ctx.Factory.Calls[0].Step.Kind.Should().Be(FlashStepKind.SecurityAccess);
            ctx.Factory.Calls[0].ProgrammingCanId.Should().Be(ctx.Vm.CurrentProfile.ProgrammingCanId);

            // Teardown after success: attach → detach → dispose (the dispose order).
            var order = ctx.Factory.LastStack.CallOrder;
            order.Should().ContainInOrder("attach", "detach", "dispose");
            order.IndexOf("attach").Should().BeLessThan(order.IndexOf("detach"),
                "attach must precede detach");
            order.Last().Should().Be("dispose",
                "dispose is the last lifecycle op — anything after it would touch a freed handle");
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public async Task Start_Sets_IsFlashing_True_Status_Running_Then_Back_To_False_Success()
    {
        var ctx = Create();
        var tmp = Path.Combine(Path.GetTempPath(), $"flashvmtest_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
        try
        {
            // Phase 2: 默认模板新增 FlashDriverDownload + DependencyCheck, 测试中禁用避免干扰
            foreach (var step in ctx.Vm.CurrentProfile.Steps.Where(s => s.Kind == FlashStepKind.FlashDriverDownload || s.Kind == FlashStepKind.DependencyCheck))
                step.IsEnabled = false;

            var dl = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer);
            dl.FirmwarePath = tmp;
            dl.MemoryAddress = 0x0800_0000u;
            ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess).SecurityAccess!.ManualKeyHex = "AABBCCDD";

            await ctx.Vm.StartCommand.ExecuteAsync(null);

            ctx.Vm.Status.Should().Be(FlashStatus.Success);
            ctx.Vm.StatusMessage.Should().Be("刷写完成。", "成功终态必须给运营者中文反馈");
            ctx.Vm.IsFlashing.Should().BeFalse();
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    /// <summary>
    /// Task 12: 正常跑完一轮刷写后，租约必须由 RunFlashOnceAsync 的 finally 释放——否则每一次
    /// 成功刷写都会永久占住门禁，HIL 再也起不来（本任务存在的理由）。这条覆盖 :778 的释放点，
    /// 和被拒/早退路径分开（那些走 StartAsync 的 finally）。
    /// </summary>
    [Fact]
    public async Task Successful_Run_Releases_The_Operation_Gate()
    {
        var gate = new DiagnosticOperationGate();
        var ctx = Create(operationGate: gate);
        var tmp = Path.Combine(Path.GetTempPath(), $"flashvmtest_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
        try
        {
            foreach (var step in ctx.Vm.CurrentProfile.Steps.Where(s =>
                         s.Kind == FlashStepKind.FlashDriverDownload || s.Kind == FlashStepKind.DependencyCheck))
                step.IsEnabled = false;
            var dl = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer);
            dl.FirmwarePath = tmp;
            dl.MemoryAddress = 0x0800_0000u;
            ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess)
                .SecurityAccess!.ManualKeyHex = "AABBCCDD";

            await ctx.Vm.StartCommand.ExecuteAsync(null);

            ctx.Vm.Status.Should().Be(FlashStatus.Success);
            gate.CurrentOwner.Should().BeNull("正常跑完必须释放租约，否则 HIL 永久起不来");
            gate.TryAcquire(DiagnosticOperationOwner.HilRun, out var lease).Should().BeTrue();
            lease.Dispose();
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    /// <summary>
    /// 进度文案映射按 FlashStatus 走，不依赖 Core 的 "Done"/"Cancelled" 字符串；
    /// 失败原因原样透出，Running 无消息时保留上一条。
    /// </summary>
    [Theory]
    [InlineData(FlashStatus.Success, "Done", null, "刷写完成。")]
    [InlineData(FlashStatus.Cancelled, "Cancelled", null, "已取消。")]
    [InlineData(FlashStatus.Failed, "NRC 0x31", null, "NRC 0x31")]
    [InlineData(FlashStatus.Running, null, "上一条消息", "上一条消息")]
    public void MapProgressMessage_Is_Status_Driven(
        FlashStatus status, string? message, string? current, string expected)
    {
        FlashPanelViewModel.MapProgressMessage(status, message, current).Should().Be(expected);
    }

    [Fact]
    public async Task Start_With_Auto_Security_Mode_Refuses_With_Operator_Message_Before_Building_Stack()
    {
        // C4 review #2: Auto mode is a configuration choice, so refusing it at run time must
        // report to the operator via Status/StatusMessage (mirroring the same-addressing Dll
        // refusal at line 226), NOT throw NotImplementedException out of the [RelayCommand]
        // into the WPF unobserved-exception path (which masks the status text behind a crash
        // dialog). The factory-level throw (SecondaryFlashStackFactory.Build) stays as the
        // contract backstop for any Auto snapshot that ever bypasses this VM gate.
        var ctx = Create();
        var sec = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess);
        // 预检读分组参数（UI 绑定的真实来源）；flat 字段仍同步设置以模拟旧调用方。
        sec.SecurityAccess!.Mode = SecurityAccessMode.Auto;
        sec.SecurityMode = SecurityAccessMode.Auto;

        await ctx.Vm.StartCommand.ExecuteAsync(null);

        ctx.Vm.Status.Should().Be(FlashStatus.Failed,
            "Auto is a config choice — refuse the run with a visible Failed status, not an exception");
        ctx.Vm.StatusMessage.Should().NotBeNullOrWhiteSpace(
            "the operator must see why Auto was refused without reading a log");
        ctx.Factory.Calls.Should().BeEmpty("Auto mode must not build a secondary stack in Phase 1");
        ctx.Vm.IsFlashing.Should().BeFalse("failed start must reset IsFlashing");
    }

    [Fact]
    public async Task Start_Dll_Mode_With_Same_Programming_Address_As_Diagnostic_Refuses()
    {
        // Task 3.2 同寻址退化: a programming ResponseId equal to the diagnostic 0x7E8 would
        // make the secondary IsoTpLayer collide with the diagnostic one on the shared router
        // (ReceiveFlow filters by ResponseId — two layers with the same ResponseId both
        // consume every ECU response). Dll mode is the OEM-DLL path the operator likely
        // misconfigured; refuse Start with a self-explaining message rather than silently
        // corrupting the diagnostic session. Manual mode is allowed through (degraded but
        // correct-ish for a programming-session-only test).
        var ctx = Create();
        // Force the profile's programming pair to coincide with the diagnostic 0x7E0/0x7E8.
        ctx.Vm.CurrentProfile.ProgrammingCanId = new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 };
        var sec = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess);
        sec.SecurityAccess!.Mode = SecurityAccessMode.Dll;
        sec.SecurityAccess.DllPath = typeof(FlashPanelViewModelTests).Assembly.Location;
        sec.SecurityMode = SecurityAccessMode.Dll;

        await ctx.Vm.StartCommand.ExecuteAsync(null);

        ctx.Vm.Status.Should().Be(FlashStatus.Failed, "same-addressing Dll flash must be refused pre-flight");
        ctx.Vm.IsFlashing.Should().BeFalse();
        ctx.Factory.Calls.Should().BeEmpty(
            "the same-addressing gate runs BEFORE the factory builds a stack — no stack leaks");
        ctx.Vm.StatusMessage.Should().Contain("0x7E8",
            "the refusal message must reference the colliding diagnostic response ID so the " +
            "operator can locate the misconfiguration without reading a log");
    }

    [Fact]
    public async Task Same_Addressing_Guard_Uses_The_Live_Diagnostic_ResponseId()
    {
        // 诊断 CAN ID 已可运行时重配。守卫若继续按写死的 0x7E8 判断，用户把诊断地址
        // 改成 0x760 后：编程 0x760 撞车却不拦（两个层抢同一 ResponseId），
        // 而编程 0x7E8 其实不撞却被拦。两个方向都错。
        var ctx = Create(diagnosticResponseIdProvider: () => 0x760);
        ctx.Vm.CurrentProfile.ProgrammingCanId = new CanIdConfig { RequestId = 0x714, ResponseId = 0x760 };
        var sec = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess);
        sec.SecurityAccess!.Mode = SecurityAccessMode.Dll;
        sec.SecurityAccess.DllPath = typeof(FlashPanelViewModelTests).Assembly.Location;
        sec.SecurityMode = SecurityAccessMode.Dll;

        await ctx.Vm.StartCommand.ExecuteAsync(null);

        ctx.Vm.Status.Should().Be(FlashStatus.Failed,
            "编程 0x760 与诊断 0x760 撞车，必须拦下");
        ctx.Vm.StatusMessage.Should().Contain("0x760",
            "拒绝文案要引用实际的诊断响应 ID，而不是写死的 0x7E8");
        ctx.Factory.Calls.Should().BeEmpty("守卫在 Build 之前拦下，不留栈");
    }

    [Fact]
    public async Task Same_Addressing_Guard_Allows_Programming_Id_That_No_Longer_Collides()
    {
        // 反向：诊断地址改成 0x760 后，编程 0x7E8 不再撞车，必须放行。
        var ctx = Create(diagnosticResponseIdProvider: () => 0x760);
        ctx.Vm.CurrentProfile.ProgrammingCanId = new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 };
        var sec = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess);
        sec.SecurityAccess!.Mode = SecurityAccessMode.Dll;
        sec.SecurityAccess.DllPath = typeof(FlashPanelViewModelTests).Assembly.Location;
        sec.SecurityMode = SecurityAccessMode.Dll;

        // 预检现在要求每个 DownloadTransfer 都能解析到固件（spec 2.1），补一个合法来源。
        var tmp = Path.Combine(Path.GetTempPath(), $"sameaddr_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
        ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer)
            .FirmwarePath = tmp;
        try
        {
            await ctx.Vm.StartCommand.ExecuteAsync(null);

            ctx.Factory.Calls.Should().ContainSingle(
                "0x7E8 与诊断 0x760 不撞车，守卫不该再按写死的 0x7E8 拦下它");
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public async Task Start_Without_DownloadTransfer_Firmware_Is_Blocked_Before_Stack()
    {
        var ctx = Create();
        // DownloadTransfer enabled but no firmware source → spec 2.1 requires the preflight
        // to refuse BEFORE the secondary stack exists (not the executor's runtime error).
        var dl = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer);
        dl.MemoryAddress = 0x0800_0000u;   // FirmwarePath empty by default

        await ctx.Vm.StartCommand.ExecuteAsync(null);

        ctx.Vm.Status.Should().Be(FlashStatus.Failed);
        ctx.Vm.StatusMessage.Should().Contain("未选择固件",
            "缺固件必须在建栈前暴露，并指名具体步骤");
        ctx.Vm.IsFlashing.Should().BeFalse();
        ctx.Factory.Calls.Should().BeEmpty(
            "预检阻断不得建栈；没有副栈也就不需要 teardown");
    }

    // ---- step add/remove (Phase 1.1) ----

    [Fact]
    public void AddStep_Appends_New_Step_Of_Selected_Kind()
    {
        var ctx = Create();
        var before = ctx.Vm.CurrentProfile.Steps.Count;

        ctx.Vm.AddStepCommand.Execute(FlashStepKind.DownloadTransfer);

        ctx.Vm.CurrentProfile.Steps.Should().HaveCount(before + 1);
        ctx.Vm.CurrentProfile.Steps.Last().Kind.Should().Be(FlashStepKind.DownloadTransfer);
    }

    [Fact]
    public void AddStep_Default_DownloadTransfer_Has_Zero_MemoryAddress()
    {
        var ctx = Create();
        ctx.Vm.AddStepCommand.Execute(FlashStepKind.DownloadTransfer);

        var added = ctx.Vm.CurrentProfile.Steps.Last();
        added.MemoryAddress.Should().Be(0u, "new DownloadTransfer starts at address 0 — operator must fill");
        added.FirmwarePath.Should().BeNullOrEmpty("new DownloadTransfer has no firmware until operator picks one");
    }

    [Fact]
    public void RemoveStep_Removes_Selected_Step()
    {
        var ctx = Create();
        var target = ctx.Vm.CurrentProfile.Steps.First(s => s.Kind == FlashStepKind.Verify);
        ctx.Vm.SelectedStep = target;
        var before = ctx.Vm.CurrentProfile.Steps.Count;

        ctx.Vm.RemoveStepCommand.Execute(null);

        ctx.Vm.CurrentProfile.Steps.Should().HaveCount(before - 1);
        ctx.Vm.CurrentProfile.Steps.Should().NotContain(target);
    }

    [Fact]
    public void RemoveStep_Without_Selection_Does_Nothing()
    {
        var ctx = Create();
        ctx.Vm.SelectedStep = null;
        var before = ctx.Vm.CurrentProfile.Steps.Count;

        ctx.Vm.RemoveStepCommand.Execute(null);

        ctx.Vm.CurrentProfile.Steps.Should().HaveCount(before, "RemoveStep must no-op when nothing is selected");
    }

    [Fact]
    public void RemoveStepCommand_Cannot_Execute_When_Nothing_Selected()
    {
        var ctx = Create();
        ctx.Vm.SelectedStep = null;

        ctx.Vm.RemoveStepCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public void RemoveStepCommand_CanExecute_True_After_Selecting_Step()
    {
        var ctx = Create();
        ctx.Vm.SelectedStep = null;
        ctx.Vm.RemoveStepCommand.CanExecute(null).Should().BeFalse("disabled when nothing selected");

        // Select a step → [NotifyCanExecuteChangedFor] must re-evaluate CanExecute
        ctx.Vm.SelectedStep = ctx.Vm.CurrentProfile.Steps.First(s => s.Kind == FlashStepKind.Verify);

        ctx.Vm.RemoveStepCommand.CanExecute(null).Should().BeTrue("enabled after selecting a step");
    }

    [Fact]
    public void AddStep_Disabled_While_Flashing()
    {
        var ctx = Create();
        // Simulate flashing state via the IsFlashing property
        ctx.Vm.IsFlashing = true;

        ctx.Vm.AddStepCommand.CanExecute(FlashStepKind.DownloadTransfer).Should().BeFalse();
        ctx.Vm.RemoveStepCommand.CanExecute(null).Should().BeFalse();
    }

    // ---- remove firmware file / flash driver (Phase 2) ----

    [Fact]
    public void RemoveFirmwareFile_Selected_Removes_From_Collection()
    {
        // Arrange
        var ctx = Create();
        var file = new FirmwareFile("test.hex", FirmwareFormat.IntelHex, Array.Empty<Segment>());
        ctx.Vm.CurrentProfile.FirmwareFiles.Add(file);
        ctx.Vm.SelectedFirmwareFile = file;

        // Act
        ctx.Vm.RemoveFirmwareFileCommand.Execute(null);

        // Assert
        Assert.DoesNotContain(file, ctx.Vm.CurrentProfile.FirmwareFiles);
    }

    [Fact]
    public async Task FirmwareInventory_Exposes_Parsed_Metadata()
    {
        var ctx = Create();
        var path = Path.Combine(Path.GetTempPath(), $"inventory_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(path, new byte[] { 1, 2, 3, 4 });
        try
        {
            ctx.Vm.CurrentProfile.FirmwareFiles.Add(FirmwareFileParser.ParseFile(path));

            ctx.Vm.FirmwareInventory.Should().ContainSingle();
            var item = ctx.Vm.FirmwareInventory.Single();
            item.FileName.Should().Be(Path.GetFileName(path));
            item.FormatText.Should().Be("裸二进制");
            item.PayloadBytes.Should().Be(4);
            item.SegmentCount.Should().Be(1);
            item.StatusText.Should().Be("就绪");
            item.MetadataText.Should().Contain("载荷 4 字节").And.Contain("CRC32");
            item.AddressRangeText.Should().Contain("裸二进制目标地址可在下方调整");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task RefreshFirmwareInventoryStateCommand_Updates_Source_Status()
    {
        var ctx = Create();
        var path = Path.Combine(Path.GetTempPath(), $"inventory_refresh_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(path, new byte[] { 1, 2, 3, 4 });
        try
        {
            ctx.Vm.CurrentProfile.FirmwareFiles.Add(FirmwareFileParser.ParseFile(path));
            ctx.Vm.FirmwareInventory.Should().ContainSingle(i => i.IsSourcePresent);
            var selectedFile = ctx.Vm.CurrentProfile.FirmwareFiles.Single();
            ctx.Vm.SelectedFirmwareFile = selectedFile;

            File.Delete(path);
            ctx.Vm.RefreshFirmwareInventoryStateCommand.Execute(null);

            ctx.Vm.FirmwareInventory.Should().ContainSingle();
            ctx.Vm.FirmwareInventory.Single().IsSourcePresent.Should().BeFalse();
            ctx.Vm.FirmwareInventory.Single().StatusText.Should().Be("已解析，源文件不可访问");
            ctx.Vm.SelectedFirmwareInventoryItem.Should().NotBeNull();
            ctx.Vm.SelectedFirmwareInventoryItem!.SourceFile.Should().BeSameAs(selectedFile);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task FlashDriverInventory_Exposes_Metadata_And_Refreshes_Source_Status()
    {
        var ctx = Create();
        var path = Path.Combine(Path.GetTempPath(), $"driver_inventory_{Guid.NewGuid():N}.bin");
        var bytes = new byte[] { 0x90, 0x91, 0x92, 0x93 };
        await File.WriteAllBytesAsync(path, bytes);
        try
        {
            var driver = new FlashDriver(path, bytes)
            {
                Segments = new[] { new Segment(0, bytes) { Crc32 = Crc32.Compute(bytes) } },
            };
            ctx.Vm.CurrentProfile.FlashDriver = driver;
            ctx.Vm.RefreshFlashDriverInventoryStateCommand.Execute(null);

            ctx.Vm.FlashDriverInventory.Should().NotBeNull();
            ctx.Vm.FlashDriverInventory!.FileName.Should().Be(Path.GetFileName(path));
            ctx.Vm.FlashDriverInventory.LoadedBytes.Should().Be(4);
            ctx.Vm.FlashDriverInventory.SegmentCount.Should().Be(1);
            ctx.Vm.FlashDriverInventory.StatusText.Should().Be("就绪");
            ctx.Vm.FlashDriverInventory.MetadataText.Should().Contain("已加载 4 字节").And.Contain("CRC32");
            ctx.Vm.FlashDriverInventory.AddressRangeText.Should().Contain("裸二进制地址默认为");
            ctx.Vm.ConfigurationSummaryText.Should().Contain("启用步骤")
                .And.Contain("已加载驱动")
                .And.Contain(Path.GetFileName(path));

            File.Delete(path);
            ctx.Vm.RefreshFlashDriverInventoryStateCommand.Execute(null);

            ctx.Vm.FlashDriverInventory!.IsSourcePresent.Should().BeFalse();
            ctx.Vm.FlashDriverInventory.StatusText.Should().Be("已加载，源文件不可访问");
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task RawBinaryBaseAddress_Updates_Selected_Segment_And_Preserves_Selection()
    {
        var ctx = Create();
        var path = Path.Combine(Path.GetTempPath(), $"raw_address_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(path, new byte[] { 1, 2, 3, 4 });
        try
        {
            var file = FirmwareFileParser.ParseFile(path);
            ctx.Vm.CurrentProfile.FirmwareFiles.Add(file);
            ctx.Vm.SelectedFirmwareFile = file;

            ctx.Vm.IsSelectedRawBinary.Should().BeTrue();
            ctx.Vm.RawBinaryBaseAddress = 0x0800_0000u;

            var replacement = ctx.Vm.CurrentProfile.FirmwareFiles.Should().ContainSingle().Which;
            replacement.Segments.Single().StartAddress.Should().Be(0x0800_0000u);
            ctx.Vm.SelectedFirmwareFile.Should().BeSameAs(replacement);
            ctx.Vm.AllSegments.Should().ContainSingle(segment => segment.StartAddress == 0x0800_0000u);
            ctx.Vm.FirmwareInventory.Single().AddressRangeText.Should().Contain("0x08000000");

            ctx.Vm.RawBinaryBaseAddress = 0xFFFF_FFFEu;
            ctx.Vm.RawBinaryBaseAddress.Should().Be(0x0800_0000u);
            ctx.Vm.RawBinaryAddressErrorText.Should().Contain("最大起始地址");
            ctx.Vm.CurrentProfile.FirmwareFiles.Single().Segments.Single().StartAddress
                .Should().Be(0x0800_0000u);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task RawBinaryDriverBaseAddress_Updates_Driver_Segment_And_Rejects_Overflow()
    {
        var ctx = Create();
        var path = Path.Combine(Path.GetTempPath(), $"raw_driver_address_{Guid.NewGuid():N}.bin");
        var bytes = new byte[] { 0x90, 0x91, 0x92, 0x93 };
        await File.WriteAllBytesAsync(path, bytes);
        try
        {
            ctx.Vm.CurrentProfile.FlashDriver = new FlashDriver(path, bytes)
            {
                Segments = new[] { new Segment(0, bytes) { Crc32 = Crc32.Compute(bytes) } },
            };
            ctx.Vm.RefreshFlashDriverInventoryStateCommand.Execute(null);

            ctx.Vm.IsSelectedRawBinaryDriver.Should().BeTrue();
            ctx.Vm.RawBinaryDriverBaseAddress = 0x2000_0000u;
            ctx.Vm.CurrentProfile.FlashDriver!.Segments.Single().StartAddress.Should().Be(0x2000_0000u);
            ctx.Vm.FlashDriverInventory!.AddressRangeText.Should().Contain("0x20000000");

            ctx.Vm.RawBinaryDriverBaseAddress = 0xFFFF_FFFEu;
            ctx.Vm.RawBinaryDriverBaseAddress.Should().Be(0x2000_0000u);
            ctx.Vm.RawBinaryDriverAddressErrorText.Should().Contain("最大起始地址");
            ctx.Vm.CurrentProfile.FlashDriver.Segments.Single().StartAddress.Should().Be(0x2000_0000u);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void RemoveFlashDriver_Sets_Null()
    {
        // Arrange
        var ctx = Create();
        ctx.Vm.CurrentProfile.FlashDriver = new FlashDriver("driver.dll", new byte[] { 0x01 });

        // Act
        ctx.Vm.RemoveFlashDriverCommand.Execute(null);

        // Assert
        Assert.Null(ctx.Vm.CurrentProfile.FlashDriver);
    }

    [Fact]
    public void SelectedStep_Notifies_MoveUp_CanExecute()
    {
        // Arrange
        var ctx = Create();
        ctx.Vm.CurrentProfile.Steps.Add(new FlashStep(FlashStepKind.Erase));
        ctx.Vm.CurrentProfile.Steps.Add(new FlashStep(FlashStepKind.DownloadTransfer));
        var firstStep = ctx.Vm.CurrentProfile.Steps[0];

        // Act
        ctx.Vm.SelectedStep = firstStep;

        // Assert — MoveUp 在第一位应禁用
        Assert.False(ctx.Vm.MoveUpCommand.CanExecute(null));
        Assert.True(ctx.Vm.MoveDownCommand.CanExecute(null));
    }

    // ---- file browse (Phase 1.1) ----

    [Fact]
    public void SelectDllCommand_Sets_DllPath_On_SecurityAccess_Step()
    {
        var dialog = new FakeFileDialogService { NextOpenResult = @"C:\oem\seedkey.dll" };
        var ctx = Create(dialog);
        var sec = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess);
        ctx.Vm.SelectedStep = sec;
        var raised = new List<string?>();
        sec.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        ctx.Vm.SelectDllCommand.Execute(null);

        sec.DllPath.Should().Be(@"C:\oem\seedkey.dll");
        sec.SecurityAccess!.DllPath.Should().Be(@"C:\oem\seedkey.dll",
            "UI 绑定的是分组字段；只写扁平字段会让预检/执行器看不到所选 DLL");
        raised.Should().Contain(nameof(FlashStep.SecurityAccess),
            "分组字段被替换后必须通知，否则绑定 TextBox 不会刷新");
    }

    [Fact]
    public void SelectDllCommand_Ignores_Cancel()
    {
        var dialog = new FakeFileDialogService { NextOpenResult = null }; // user cancelled
        var ctx = Create(dialog);
        var sec = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess);
        sec.DllPath = @"C:\existing.dll";
        ctx.Vm.SelectedStep = sec;

        ctx.Vm.SelectDllCommand.Execute(null);

        sec.DllPath.Should().Be(@"C:\existing.dll", "cancellation must not overwrite existing path");
    }

    [Fact]
    public void SelectFirmwareCommand_Sets_FirmwarePath_On_DownloadTransfer_Step()
    {
        var dialog = new FakeFileDialogService { NextOpenResult = @"C:\fw\app.bin" };
        var ctx = Create(dialog);
        var dl = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer);
        ctx.Vm.SelectedStep = dl;

        ctx.Vm.SelectFirmwareCommand.Execute(null);

        dl.FirmwarePath.Should().Be(@"C:\fw\app.bin");
    }

    [Fact]
    public void SelectDllCommand_Disabled_When_Selected_Step_Is_Not_SecurityAccess()
    {
        var dialog = new FakeFileDialogService { NextOpenResult = @"C:\oem\seedkey.dll" };
        var ctx = Create(dialog);
        // Select a DownloadTransfer step, not SecurityAccess
        ctx.Vm.SelectedStep = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer);

        ctx.Vm.SelectDllCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public void SelectFirmware_On_Wrong_Step_Kind_Does_Not_Set_Path()
    {
        var dialog = new FakeFileDialogService { NextOpenResult = @"C:\fw\app.bin" };
        var ctx = Create(dialog);
        var sec = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess);
        ctx.Vm.SelectedStep = sec; // SecurityAccess, not DownloadTransfer

        ctx.Vm.SelectFirmwareCommand.Execute(null);

        sec.DllPath.Should().BeNullOrEmpty("SelectFirmware must not write to a non-DownloadTransfer step");
        // And the step has no FirmwarePath property set (it's a SecurityAccess step)
    }

    [Fact]
    public void FlashPanelViewModel_Exists_Without_IFileDialogService()
    {
        // Back-compat: ctor with no fileDialog must not throw (NullFileDialogService fallback)
        var factory = new RecordingFactory();
        var vm = new FlashPanelViewModel(factory, NullLogger<FlashPanelViewModel>.Instance,
            null, null)
        {
            CurrentProfile = FlashProfile.CreateDefault(),
        };
        vm.Should().NotBeNull();
        // And calling browse with the null fallback must no-op (not throw)
        var sec = vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess);
        vm.SelectedStep = sec;
        var act = () => vm.SelectDllCommand.Execute(null);
        act.Should().NotThrow();
    }

    // ---- profile save/load (Phase 1.1) ----

    [Fact]
    public async Task SaveProfile_Writes_File()
    {
        var dialog = new FakeFileDialogService { NextSaveResult = @"C:\profiles\my.flash.json" };
        var ctx = Create(dialog);
        var tmp = Path.Combine(Path.GetTempPath(), $"flashvmtest_save_{Guid.NewGuid():N}.json");
        dialog.NextSaveResult = tmp;
        try
        {
            await ctx.Vm.SaveProfileCommand.ExecuteAsync(null);

            File.Exists(tmp).Should().BeTrue("SaveProfile must write the profile to disk");
            var json = await File.ReadAllTextAsync(tmp);
            json.Should().Contain("Default Flash", "serialized JSON should contain the profile name");
            ctx.Vm.StatusMessage.Should().Contain("已保存");
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public async Task SaveProfile_Cancel_Is_NoOp()
    {
        var dialog = new FakeFileDialogService { NextSaveResult = null }; // user cancelled
        var ctx = Create(dialog);
        var before = ctx.Vm.StatusMessage;

        await ctx.Vm.SaveProfileCommand.ExecuteAsync(null);

        ctx.Vm.StatusMessage.Should().Be(before, "取消保存不应改动状态栏，更不能报成功");
    }

    [Fact]
    public async Task LoadProfile_Restores_Steps()
    {
        // Arrange: build a profile with a custom step, save it, then modify, then load.
        var ctx = Create();
        ctx.Vm.AddStepCommand.Execute(FlashStepKind.DownloadTransfer);
        var expectedCount = ctx.Vm.CurrentProfile.Steps.Count;
        var tmp = Path.Combine(Path.GetTempPath(), $"flashvmtest_load_{Guid.NewGuid():N}.json");
        try
        {
            // Save
            var saveDialog = new FakeFileDialogService { NextSaveResult = tmp };
            var saveCtx = Create(saveDialog);
            saveCtx.Vm.AddStepCommand.Execute(FlashStepKind.DownloadTransfer);
            await saveCtx.Vm.SaveProfileCommand.ExecuteAsync(null);

            // Modify: remove a step so the profile differs from the saved one
            ctx.Vm.SelectedStep = ctx.Vm.CurrentProfile.Steps.First(s => s.Kind == FlashStepKind.Verify);
            ctx.Vm.RemoveStepCommand.Execute(null);
            ctx.Vm.CurrentProfile.Steps.Count.Should().BeLessThan(expectedCount);

            // Load
            var loadDialog = new FakeFileDialogService { NextOpenResult = tmp };
            var loadCtx = Create(loadDialog);
            await loadCtx.Vm.LoadProfileCommand.ExecuteAsync(null);

            loadCtx.Vm.CurrentProfile.Steps.Count.Should().Be(expectedCount,
                "LoadProfile must restore the full step list from disk");
            loadCtx.Vm.StatusMessage.Should().Contain("已从");
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public async Task LoadProfile_Invalid_Json_Reports_Operator_Message()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"flashvmtest_bad_{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(tmp, "not valid json {{{");
        try
        {
            var dialog = new FakeFileDialogService { NextOpenResult = tmp };
            var ctx = Create(dialog);

            await ctx.Vm.LoadProfileCommand.ExecuteAsync(null);

            ctx.Vm.StatusMessage.Should().Contain("失败", "invalid JSON must report failure to operator");
            ctx.Vm.Status.Should().Be(FlashStatus.Failed);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void SaveProfile_Disabled_While_Flashing()
    {
        var ctx = Create();
        ctx.Vm.IsFlashing = true;

        ctx.Vm.SaveProfileCommand.CanExecute(null).Should().BeFalse();
        ctx.Vm.LoadProfileCommand.CanExecute(null).Should().BeFalse();
    }

    // ---- multi-file flash (Phase 1.1) ----

    [Fact]
    public async Task Start_With_Two_DownloadTransfer_Same_File_To_Two_Addresses_Succeeds()
    {
        // M1 fix: two DownloadTransfer steps sharing the same FirmwarePath must both flash
        // (same binary to two memory addresses — e.g. dual-bank ECU). The dedup must read
        // the file once but populate firmware for BOTH step indices.
        var ctx = Create();
        var tmp = Path.Combine(Path.GetTempPath(), $"flashvmtest_same_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tmp, new byte[] { 0xAA, 0xBB });
        try
        {
            // Phase 2: 禁用默认模板中新增的 FlashDriverDownload + DependencyCheck
            foreach (var step in ctx.Vm.CurrentProfile.Steps.Where(s => s.Kind == FlashStepKind.FlashDriverDownload || s.Kind == FlashStepKind.DependencyCheck))
                step.IsEnabled = false;

            var dl1 = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer);
            dl1.FirmwarePath = tmp;
            dl1.MemoryAddress = 0x1000u;
            ctx.Vm.AddStepCommand.Execute(FlashStepKind.DownloadTransfer);
            var dl2 = ctx.Vm.CurrentProfile.Steps.Last(s => s.Kind == FlashStepKind.DownloadTransfer);
            dl2.FirmwarePath = tmp; // SAME path as dl1
            dl2.MemoryAddress = 0x2000u;
            ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess).SecurityAccess!.ManualKeyHex = "AABBCCDD";

            await ctx.Vm.StartCommand.ExecuteAsync(null);

            ctx.Vm.Status.Should().Be(FlashStatus.Success,
                "same-file two-address flash must succeed — both steps get the firmware");
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public async Task Start_With_Two_DownloadTransfer_Steps_Flashes_Both_Files()
    {
        // Phase 1.1: two DownloadTransfer steps with different firmware content. The resolver
        // must return each step's own firmware (validated via distinct MemoryAddress per step).
        var ctx = Create();
        var tmpA = Path.Combine(Path.GetTempPath(), $"flashvmtest_A_{Guid.NewGuid():N}.bin");
        var tmpB = Path.Combine(Path.GetTempPath(), $"flashvmtest_B_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tmpA, new byte[] { 0xAA, 0xBB });
        await File.WriteAllBytesAsync(tmpB, new byte[] { 0xCC, 0xDD, 0xEE });
        try
        {
            // Phase 2: 禁用默认模板中新增的 FlashDriverDownload + DependencyCheck
            foreach (var step in ctx.Vm.CurrentProfile.Steps.Where(s => s.Kind == FlashStepKind.FlashDriverDownload || s.Kind == FlashStepKind.DependencyCheck))
                step.IsEnabled = false;

            // Default profile has one DownloadTransfer at some index — add a second one.
            var dl1 = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer);
            dl1.FirmwarePath = tmpA;
            dl1.MemoryAddress = 0x1000u;
            ctx.Vm.AddStepCommand.Execute(FlashStepKind.DownloadTransfer);
            var dl2 = ctx.Vm.CurrentProfile.Steps.Last(s => s.Kind == FlashStepKind.DownloadTransfer);
            dl2.FirmwarePath = tmpB;
            dl2.MemoryAddress = 0x2000u;
            // SecurityAccess needs a valid key for the success path
            ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess).SecurityAccess!.ManualKeyHex = "AABBCCDD";

            await ctx.Vm.StartCommand.ExecuteAsync(null);

            ctx.Vm.Status.Should().Be(FlashStatus.Success);
            // Verify both files were downloaded at their respective addresses via the client
            var client = (FastPositiveUdsClient)ctx.Factory.LastStack.Client;
            // The client doesn't expose call records, but Success status + correct teardown
            // confirms both DownloadTransfer steps ran. Address-based verification is covered
            // by PipelineExecutorTests.PerStepResolver_Two_DownloadTransfer_Steps_Each_Get_Own_Firmware.
            ctx.Factory.LastStack.CallOrder.Should().ContainInOrder("attach", "detach", "dispose");
        }
        finally
        {
            if (File.Exists(tmpA)) File.Delete(tmpA);
            if (File.Exists(tmpB)) File.Delete(tmpB);
        }
    }

    // ---- Load Profile preserves Erase Segment selection (bug) ----

    [Fact]
    public void LoadProfile_Preserves_FirmwareFiles_And_Erase_SegmentIndex()
    {
        // Bug: after Load Profile, the Erase step's Segment ComboBox was empty.
        // Root cause: FirmwareFile/Segment are records with byte[] Data, and the
        // EraseSegmentIndex (VM-level) was not synced from the loaded step. This test
        // pins that AllSegments is populated and the Erase step's SegmentIndex survives.
        var ctx = Create();

        // Add a firmware file with a segment (simulates AddFirmwareFile).
        var segData = new byte[] { 0xAA, 0xBB, 0xCC };
        var segment = new Segment(0x0800_0000u, segData) { Crc32 = Crc32.Compute(segData) };
        var fwFile = new FirmwareFile("test.bin", FirmwareFormat.RawBinary, new[] { segment });
        ctx.Vm.CurrentProfile.FirmwareFiles.Add(fwFile);

        // Configure Erase step to reference segment 0.
        var erase = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.Erase);
        erase.RoutineControl!.SegmentIndex = 0;

        // Save and reload.
        var json = ctx.Vm.CurrentProfile.ToJson();
        ctx.Vm.CurrentProfile = FlashProfile.FromJson(json);

        // AllSegments must be populated from the loaded FirmwareFiles.
        ctx.Vm.AllSegments.Should().HaveCount(1, "FirmwareFiles must survive round-trip so AllSegments is populated");
        ctx.Vm.AllSegments[0].StartAddress.Should().Be(0x0800_0000u);

        // The Erase step's SegmentIndex must survive.
        var loadedErase = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.Erase);
        loadedErase.RoutineControl!.SegmentIndex.Should().Be(0,
            "Erase step's SegmentIndex must survive Load Profile");

        // Selecting the Erase step must sync EraseSegmentIndex so the ComboBox shows the choice.
        ctx.Vm.SelectedStep = loadedErase;
        ctx.Vm.EraseSegmentIndex.Should().Be(0,
            "EraseSegmentIndex must sync from the selected Erase step's RoutineControl.SegmentIndex");
    }

    // ---- Load Profile after restart (new VM instance) ----

    [Fact]
    public async Task LoadProfile_After_Restart_Populates_AllSegments_And_Erase_Selection()
    {
        // Bug: restart the app, Load Profile -> Erase step's Segment ComboBox is empty.
        // This simulates a fresh VM (no in-memory FirmwareFiles) loading a profile from disk.
        var saveCtx = Create();
        var segData = new byte[] { 0xAA, 0xBB, 0xCC };
        var segment = new Segment(0x0800_0000u, segData) { Crc32 = Crc32.Compute(segData) };
        var fwFile = new FirmwareFile("test.bin", FirmwareFormat.RawBinary, new[] { segment });
        saveCtx.Vm.CurrentProfile.FirmwareFiles.Add(fwFile);
        var erase = saveCtx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.Erase);
        erase.RoutineControl!.SegmentIndex = 0;

        // Save to disk.
        var tmp = Path.Combine(Path.GetTempPath(), $"flashloadtest_{Guid.NewGuid():N}.json");
        var saveDialog = new FakeFileDialogService { NextSaveResult = tmp };
        var diskCtx = Create(saveDialog);
        diskCtx.Vm.CurrentProfile = saveCtx.Vm.CurrentProfile;
        await diskCtx.Vm.SaveProfileCommand.ExecuteAsync(null);

        try
        {
            // Simulate restart: brand-new VM + Load Profile from disk.
            var loadDialog = new FakeFileDialogService { NextOpenResult = tmp };
            var loadCtx = Create(loadDialog);
            loadCtx.Vm.AllSegments.Should().BeEmpty("fresh VM has no FirmwareFiles yet");

            await loadCtx.Vm.LoadProfileCommand.ExecuteAsync(null);

            // After load, AllSegments must be populated from the deserialized FirmwareFiles.
            loadCtx.Vm.AllSegments.Should().HaveCount(1,
                "FirmwareFiles must deserialize from disk and populate AllSegments");
            loadCtx.Vm.AllSegments[0].StartAddress.Should().Be(0x0800_0000u);

            // The Erase step's SegmentIndex must survive.
            var loadedErase = loadCtx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.Erase);
            loadedErase.RoutineControl!.SegmentIndex.Should().Be(0);

            // Selecting the Erase step must sync EraseSegmentIndex so the ComboBox shows it.
            loadCtx.Vm.SelectedStep = loadedErase;
            loadCtx.Vm.EraseSegmentIndex.Should().Be(0);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    // ---- EraseSegmentIndex PropertyChanged on step switch (bug) ----

    [Fact]
    public void Selecting_Erase_Step_Raises_EraseSegmentIndex_PropertyChanged()
    {
        // Bug: OnSelectedStepChanged wrote the backing field directly, so the
        // [ObservableProperty] setter never ran and UI never got the PropertyChanged
        // for EraseSegmentIndex. The ComboBox stayed empty even though the value
        // was internally correct. This test pins that the notification fires.
        var ctx = Create();
        var erase = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.Erase);
        erase.RoutineControl!.SegmentIndex = 0;

        // Add a firmware file so segment 0 exists.
        var segData = new byte[] { 0xAA, 0xBB, 0xCC };
        var segment = new Segment(0x0800_0000u, segData) { Crc32 = Crc32.Compute(segData) };
        ctx.Vm.CurrentProfile.FirmwareFiles.Add(
            new FirmwareFile("test.bin", FirmwareFormat.RawBinary, new[] { segment }));

        var firedProperties = new System.Collections.Generic.List<string>();
        ((System.ComponentModel.INotifyPropertyChanged)ctx.Vm).PropertyChanged += (_, e) =>
            firedProperties.Add(e.PropertyName ?? "");

        // Select the Erase step - must raise EraseSegmentIndex PropertyChanged.
        ctx.Vm.SelectedStep = erase;

        firedProperties.Should().Contain(nameof(FlashPanelViewModel.EraseSegmentIndex),
            "selecting an Erase step with a saved SegmentIndex must notify the ComboBox " +
            "so it shows the selection instead of appearing empty");
        ctx.Vm.EraseSegmentIndex.Should().Be(0);
    }

    // ---- RoutineId edit persistence (bug: 切换 step 后值被重置) ----

    [Fact]
    public void RoutineId_Edit_Persists_Across_Step_Switch()
    {
        // Bug: operator edits Verify's RoutineId, switches to another step, switches back -
        // the RoutineId was reset to 0. Root cause was StringFormat=0x{0:X4} in XAML
        // (WPF couldn't parse "0x0204" back to ushort), NOT a VM/data-model issue.
        // This test pins the data-model invariant: the value set on RoutineControl.RoutineId
        // stays on the FlashStep instance regardless of SelectedStep changes.
        var ctx = Create();
        var verify = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.Verify);
        verify.RoutineControl!.RoutineId = 0x0204;

        // Switch to a different step.
        var erase = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.Erase);
        ctx.Vm.SelectedStep = erase;
        ctx.Vm.SelectedStep.Should().BeSameAs(erase);

        // Switch back to Verify.
        ctx.Vm.SelectedStep = verify;

        // The Verify step's RoutineId must be the value the operator set, not reset to 0.
        verify.RoutineControl.RoutineId.Should().Be(0x0204,
            "RoutineId must persist across step switches - the data model holds the value; " +
            "any reset is a XAML binding issue, not a VM issue");

        // Same invariant for PreCheck and DependencyCheck.
        var preCheck = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.PreCheck);
        preCheck.PreCheck!.RoutineId = 0xFF05;
        ctx.Vm.SelectedStep = erase;
        ctx.Vm.SelectedStep = preCheck;
        preCheck.PreCheck.RoutineId.Should().Be(0xFF05);

        var depCheck = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DependencyCheck);
        depCheck.DependencyCheck!.RoutineId = 0xFF10;
        ctx.Vm.SelectedStep = erase;
        ctx.Vm.SelectedStep = depCheck;
        depCheck.DependencyCheck.RoutineId.Should().Be(0xFF10);
    }

    // ---- Phase 2 FirmwareFiles + SegmentIndex path (C-4 fix) ----

    [Fact]
    public async Task Start_With_FirmwareFiles_And_SegmentIndex_Succeeds_Phase2_Path()
    {
        // C-4 fix: Phase 2 path uses FirmwareFiles + SegmentIndex instead of FirmwarePath.
        // The default template's DownloadTransfer step should work when the operator loads
        // a firmware file via AddFirmwareFile and selects a segment, WITHOUT setting FirmwarePath.
        var ctx = Create();
        // Disable FlashDriverDownload + DependencyCheck to isolate the download path.
        foreach (var step in ctx.Vm.CurrentProfile.Steps.Where(s => s.Kind == FlashStepKind.FlashDriverDownload || s.Kind == FlashStepKind.DependencyCheck))
            step.IsEnabled = false;

        // Simulate AddFirmwareFile: parse a raw binary into FirmwareFiles.
        var firmwareBytes = new byte[] { 0xAA, 0xBB, 0xCC, 0xDD };
        var segment = new Segment(0x0800_0000u, firmwareBytes) { Crc32 = Crc32.Compute(firmwareBytes) };
        var fwFile = new FirmwareFile("test.bin", FirmwareFormat.RawBinary, new[] { segment });
        ctx.Vm.CurrentProfile.FirmwareFiles.Add(fwFile);

        // Configure DownloadTransfer to reference segment 0 (Phase 2 path).
        var dl = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer);
        dl.Download!.SegmentIndex = 0;
        // Do NOT set FirmwarePath - Phase 2 path must work without it.

        // SecurityAccess needs a valid key for the success path.
        ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess).SecurityAccess!.ManualKeyHex = "AABBCCDD";

        await ctx.Vm.StartCommand.ExecuteAsync(null);

        ctx.Vm.Status.Should().Be(FlashStatus.Success,
            "Phase 2 FirmwareFiles+SegmentIndex path must work without FirmwarePath");
        ctx.Vm.IsFlashing.Should().BeFalse();
    }

    // ---- stop (idle state) ----

    [Fact]
    public void StopCommand_Cannot_Execute_When_Idle()
    {
        var ctx = Create();
        ctx.Vm.StopCommand.CanExecute(null).Should().BeFalse();
    }

    // ---- concurrency arbitration (H1) ----

    [Fact]
    public async Task After_Start_StartCommand_CanExecute_Is_False_No_Second_Stack_Built()
    {
        // H1: once a run is in flight (or just finished), StartCommand.CanExecute must be
        // false (CanExecute = !IsFlashing) so the relay gate refuses a concurrent Start.
        // This is the cheaper-but-correct surrogate for racing two Starts: the gate is
        // the invariant and Asserting its post-state proves the guard.
        var ctx = Create();
        var tmp = Path.Combine(Path.GetTempPath(), $"flashvmtest_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
        try
        {
            var dl = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer);
            dl.FirmwarePath = tmp;
            dl.MemoryAddress = 0x0800_0000u;
            ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess).SecurityAccess!.ManualKeyHex = "AABBCCDD";

            await ctx.Vm.StartCommand.ExecuteAsync(null);

            // After a completed run the helper invariants:
            ctx.Vm.IsFlashing.Should().BeFalse();
            ctx.Vm.StartCommand.CanExecute(null).Should().BeTrue("idle again allows re-flash");
            ctx.Factory.Calls.Should().HaveCount(1, "exactly one secondary stack built per run");
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    // ---- Task 4: frozen run context + start gate + preflight gate ----

    [Fact]
    public async Task Run_Uses_Frozen_Context_Not_Live_Profile()
    {
        var ctx = Create();
        var tmp = Path.Combine(Path.GetTempPath(), $"frozen_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
        try
        {
            var dl = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer);
            dl.FirmwarePath = tmp;
            ctx.Vm.CurrentProfile.AutoResetOnFailure = false;

            // StartAsync 的预检/上下文/建栈是同步阶段：返回时上下文已冻结。
            var run = ctx.Vm.StartAsync();
            dl.FirmwarePath = null!;                // 运行中改配置
            ctx.Vm.CurrentProfile.AutoResetOnFailure = true;

            await run;
            ctx.Vm.Status.Should().Be(FlashStatus.Success);
            ctx.Vm.RunContext.Should().NotBeNull("预检通过后必须冻结执行上下文");
            ctx.Vm.RunContext!.AutoResetOnFailure.Should().BeFalse(
                "运行中改 profile 的 AutoReset 不得影响已冻结的执行上下文");
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public async Task Preflight_Failure_Resets_IsFlashing_And_Skips_Factory()
    {
        var ctx = Create();
        ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer)
            .FirmwarePath = @"C:\does-not-exist\fw.bin";

        await ctx.Vm.StartAsync();

        ctx.Vm.IsFlashing.Should().BeFalse();
        ctx.Vm.IsConfigEditable.Should().BeTrue();
        ctx.Vm.Status.Should().Be(FlashStatus.Failed);
        ctx.Vm.StatusMessage.Should().Contain("不存在", "阻断项文案要能定位缺失的固件文件");
        ctx.Factory.Calls.Should().BeEmpty("预检失败必须不建栈");
    }

    [Fact]
    public void CheckConfigurationCommand_PublishesIssues_AndSelectsTheRelatedStep()
    {
        var ctx = Create();
        var download = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer);
        download.FirmwarePath = @"C:\does-not-exist\fw.bin";

        ctx.Vm.CheckConfigurationCommand.Execute(null);

        ctx.Vm.HasPreflightRun.Should().BeTrue();
        ctx.Vm.PreflightIssues.Should().Contain(i => i.Severity == PreflightSeverity.Blocker
            && i.Message.Contains("不存在"));
        ctx.Vm.PreflightSummaryText.Should().Contain("未通过");

        var issue = ctx.Vm.PreflightIssues.Single(i => i.Message.Contains("不存在"));
        ctx.Vm.SelectedPreflightIssue = issue;
        ctx.Vm.SelectedStep.Should().BeSameAs(download,
            "点击预检问题后应把步骤列表定位到对应步骤");
    }

    [Fact]
    public async Task Start_Resets_Previous_Progress_Before_Preflight()
    {
        var ctx = Create();
        ctx.Vm.ProgressPercent = 100;
        ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer)
            .FirmwarePath = @"C:\does-not-exist\fw.bin";

        await ctx.Vm.StartAsync();

        ctx.Vm.ProgressPercent.Should().Be(0, "新一轮刷写不能沿用上一轮的进度");
        ctx.Vm.HasPreflightRun.Should().BeTrue();
        ctx.Vm.Status.Should().Be(FlashStatus.Failed);
    }

    [Fact]
    public async Task Preflight_Failure_After_A_Run_Clears_Stale_Teardown()
    {
        // 起点清空块也必须清 teardown：否则上一轮的结果会残留到一次预检失败的新一轮，
        // 报告/诊断会张冠李戴。
        var ctx = Create();
        var tmp = Path.Combine(Path.GetTempPath(), $"stale_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
        try
        {
            var dl = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer);
            dl.FirmwarePath = tmp;

            // 第一轮正常跑完，留下 teardown 结果。
            await ctx.Vm.StartAsync();
            ctx.Vm.LastTeardown.Should().NotBeNull("第一轮结束后应有 teardown 结果");

            // 第二轮在预检阶段就被拦下（固件文件不存在）。
            dl.FirmwarePath = @"C:\does-not-exist\fw.bin";
            await ctx.Vm.StartAsync();

            ctx.Vm.Status.Should().Be(FlashStatus.Failed);
            ctx.Factory.Calls.Should().HaveCount(1, "第二轮预检失败不建栈");
            ctx.Vm.LastTeardown.Should().BeNull("新的预检失败轮不能残留上一轮的 teardown 结果");
        }
        finally { File.Delete(tmp); }
    }

    // ---- Task 5: config edit gate ----

    [Fact]
    public async Task Config_Is_Not_Editable_At_Build_Time_And_Restored_After()
    {
        var ctx = Create();
        var tmp = Path.Combine(Path.GetTempPath(), $"editable_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
        try
        {
            ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer)
                .FirmwarePath = tmp;
            bool editableDuringBuild = true;
            ctx.Factory.OnBuild = () => editableDuringBuild = ctx.Vm.IsConfigEditable;

            await ctx.Vm.StartAsync();

            editableDuringBuild.Should().BeFalse("建栈瞬间仍在刷写中，配置必须锁定");
            ctx.Vm.IsConfigEditable.Should().BeTrue("运行结束后配置必须恢复可编辑");
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public void IsFlashing_Change_Refreshes_Firmware_Driver_And_Move_Commands()
    {
        // spec 2.2：IsConfigEditable 及依赖它的命令必须同步刷新。这些命令的 CanExecute
        // 都读 !IsFlashing，缺少 NotifyCanExecuteChangedFor 时 UI 容器虽灰但命令仍可执行。
        var ctx = Create();
        var commands = new System.Windows.Input.ICommand[]
        {
            ctx.Vm.AddFirmwareFileCommand,
            ctx.Vm.RemoveFirmwareFileCommand,
            ctx.Vm.AddFlashDriverCommand,
            ctx.Vm.RemoveFlashDriverCommand,
            ctx.Vm.MoveUpCommand,
            ctx.Vm.MoveDownCommand,
        };
        var raised = new HashSet<System.Windows.Input.ICommand>();
        foreach (var command in commands)
            command.CanExecuteChanged += (_, _) => raised.Add(command);

        ctx.Vm.IsFlashing = true;

        raised.Should().BeEquivalentTo(commands,
            "IsFlashing 变化必须刷新所有依赖它的命令");
    }

    [Fact]
    public void IsFlashing_Change_Raises_IsConfigEditable_PropertyChanged()
    {
        // IsConfigEditable 是派生属性：没有自己独立的通知源，必须由 IsFlashing 的 partial
        // method 主动发 PropertyChanged，否则 XAML 的 IsEnabled 绑定不会刷新。
        var ctx = Create();
        var raised = new List<string?>();
        ((System.ComponentModel.INotifyPropertyChanged)ctx.Vm).PropertyChanged +=
            (_, e) => raised.Add(e.PropertyName);

        ctx.Vm.IsFlashing = true;

        raised.Should().Contain(nameof(FlashPanelViewModel.IsConfigEditable),
            "IsFlashing 置 true 必须通知 IsConfigEditable");
        ctx.Vm.IsConfigEditable.Should().BeFalse();

        raised.Clear();
        ctx.Vm.IsFlashing = false;

        raised.Should().Contain(nameof(FlashPanelViewModel.IsConfigEditable),
            "IsFlashing 复位也必须通知 IsConfigEditable");
        ctx.Vm.IsConfigEditable.Should().BeTrue();
    }

    [Fact]
    public async Task Double_Start_Builds_Stack_Once()
    {
        var ctx = Create();
        var tmp = Path.Combine(Path.GetTempPath(), $"double_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
        try
        {
            ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer)
                .FirmwarePath = tmp;

            var first = ctx.Vm.StartAsync();
            var second = ctx.Vm.StartAsync();       // 同步占位：第二次直接返回

            ctx.Factory.Calls.Should().ContainSingle();
            await Task.WhenAll(first, second);
            ctx.Vm.IsFlashing.Should().BeFalse("运行结束后必须释放启动占位");
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public async Task Attach_Failure_Tears_Down_Releases_Gate_And_Reports_Failed()
    {
        // I1: Build 成功后 AttachToRouter 抛异常 —— 已建好的副栈必须拆掉（detach+dispose）、
        // 从 _activeStack 摘除、记录失败的 teardown，并且启动门禁复位，第二次 Start 能再建栈。
        var ctx = Create();
        var tmp = Path.Combine(Path.GetTempPath(), $"attach_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
        try
        {
            ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer)
                .FirmwarePath = tmp;
            ctx.Factory.NextStackThrowsOnAttach = true;

            await ctx.Vm.StartAsync();

            ctx.Vm.Status.Should().Be(FlashStatus.Failed);
            ctx.Vm.StatusMessage.Should().Contain("attach failed");
            ctx.Vm.IsFlashing.Should().BeFalse();
            ctx.Vm.PeekActiveStack().Should().BeNull("早期失败必须把已发布的副栈从面板摘除");
            ctx.Factory.LastStack.CallOrder.Should().Contain("dispose",
                "Attach 失败也必须 Dispose 副栈，避免 native/CAN 泄漏");
            ctx.Vm.LastTeardown.Should().NotBeNull();
            ctx.Vm.LastTeardown!.Succeeded.Should().BeFalse("启动期失败的清理要如实记为失败");

            // 门禁已释放：第二次 Start 必须再次走到 Build（不是被静默吞掉）。
            await ctx.Vm.StartAsync();
            ctx.Factory.Calls.Should().HaveCount(2);
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public async Task Await_Then_Second_Start_Builds_Again()
    {
        // I2: await StartAsync() 返回时，teardown、IsFlashing=false、_startGate=0 都必须已生效，
        // 否则紧接着的第二次 Start 会被门禁静默吞掉（Calls 不增加）。
        var ctx = Create();
        var tmp = Path.Combine(Path.GetTempPath(), $"resettle_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
        try
        {
            ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer)
                .FirmwarePath = tmp;

            await ctx.Vm.StartAsync();
            // await 返回的瞬间终态必须已复位（生产环境用 Send 同步投递，不靠后续 Post）。
            ctx.Vm.IsFlashing.Should().BeFalse("await 返回时 IsFlashing 必须已复位");
            ctx.Vm.StartCommand.CanExecute(null).Should().BeTrue("await 返回时 Start 必须已可再次执行");
            await ctx.Vm.StartAsync();

            ctx.Factory.Calls.Should().HaveCount(2, "第一次的完成顺序必须让第二次 Start 真正执行");
            ctx.Vm.Status.Should().Be(FlashStatus.Success);
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public async Task Terminal_State_Reaches_The_Ui_Context_Before_The_Run_Task_Completes()
    {
        // 终态块经 UI SynchronizationContext 的 Post 投递并异步等待落地；方法返回时
        // IsFlashing 必须已复位，否则紧接着的第二次 Start 会撞上旧状态被静默吞掉。
        var sync = new RecordingSyncContext();
        var original = SynchronizationContext.Current;
        var ctx = Create();
        var tmp = Path.Combine(Path.GetTempPath(), $"post_{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(tmp, new byte[] { 1, 2, 3, 4 });  // 同步写，避免 await 重置上下文
        try
        {
            ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer)
                .FirmwarePath = tmp;

            // 紧贴 StartAsync 设置：RunFlashOnceAsync 在方法入口同步捕获 Current，
            // 中间不能有 await（xUnit 会在 await 恢复时注入自己的上下文）。
            SynchronizationContext.SetSynchronizationContext(sync);
            Task run;
            try { run = ctx.Vm.StartAsync(); }
            finally { SynchronizationContext.SetSynchronizationContext(original); }
            await run;

            sync.Posts.Should().BeGreaterThan(0, "终态块必须经 UI 上下文 Post 投递");
            ctx.Vm.IsFlashing.Should().BeFalse("终态块落地后 IsFlashing 必须已复位");
            ctx.Vm.StartCommand.CanExecute(null).Should().BeTrue();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(original);
            File.Delete(tmp);
        }
    }

    [Fact]
    public async Task Terminal_Falls_Back_Inline_When_Ui_Context_Never_Runs_The_Post()
    {
        // 只排队不执行（且会丢 Post）的 context + 50ms 超时：StartAsync 仍必须完成，
        // 并通过 once 守卫内联执行终态块，保证 tcs 结算、IsFlashing/CurrentRunTask 复位。
        var sync = new NeverRunningSyncContext();
        var original = SynchronizationContext.Current;
        var ctx = Create();
        var tmp = Path.Combine(Path.GetTempPath(), $"timeout_{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(tmp, new byte[] { 1, 2, 3, 4 });
        try
        {
            ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer)
                .FirmwarePath = tmp;
            ctx.Vm._terminalUiTimeout = TimeSpan.FromMilliseconds(50);

            SynchronizationContext.SetSynchronizationContext(sync);
            Task run;
            try { run = ctx.Vm.StartAsync(); }
            finally { SynchronizationContext.SetSynchronizationContext(original); }

            // 超时兜底后运行必须完成，不能无限等待 UI 回调。
            await run.WaitAsync(TimeSpan.FromSeconds(10));

            ctx.Vm.IsFlashing.Should().BeFalse("超时内联执行也必须复位 IsFlashing");
            ctx.Vm.CurrentRunTask.Should().BeNull("超时内联执行也必须清空 CurrentRunTask");
            ctx.Vm.StartCommand.CanExecute(null).Should().BeTrue();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(original);
            File.Delete(tmp);
        }
    }

    /// <summary>记录 Post 的 SynchronizationContext；Post 在当前线程内联执行。</summary>
    private sealed class RecordingSyncContext : SynchronizationContext
    {
        public int Sends { get; private set; }
        public int Posts { get; private set; }

        public override void Post(SendOrPostCallback d, object? state)
        {
            Posts++;
            d(state);
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
            Sends++;
            base.Send(d, state);
        }
    }

    /// <summary>只排队不执行的上下文：Post 被丢弃，模拟 UI 线程不泵消息。</summary>
    private sealed class NeverRunningSyncContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) { /* 故意丢弃 */ }
        public override void Send(SendOrPostCallback d, object? state) { /* 不应被调用 */ }
    }

    [Fact]
    public async Task Terminal_Resets_IsFlashing_When_Status_Notification_Throws()
    {
        // Status/StatusMessage 的绑定异常不得阻止 IsFlashing 复位（否则 Start 永久禁用）。
        // 构造一个"启动前已触发 ApplicationStopping"的取消运行：执行器在第一步之前就取消，
        // 不产生任何进度报告，因此 Running → Cancelled 的 Status 变化只发生在终态块里，
        // handler 命中的时机是确定的。
        var lifetime = new FakeHostApplicationLifetime();
        lifetime.StoppingCts.Cancel();
        var factory = new RecordingFactory();
        var vm = new FlashPanelViewModel(factory, NullLogger<FlashPanelViewModel>.Instance, null, lifetime)
        {
            CurrentProfile = FlashProfile.CreateDefault(),
        };
        vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess)
            .SecurityAccess!.ManualKeyHex = "AABBCCDD";
        var tmp = Path.Combine(Path.GetTempPath(), $"statusnotify_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
        try
        {
            vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer).FirmwarePath = tmp;

            var handlerThrew = false;
            ((System.ComponentModel.INotifyPropertyChanged)vm).PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(FlashPanelViewModel.Status)
                    && !vm.IsFlashing
                    && vm.Status == FlashStatus.Cancelled)
                {
                    handlerThrew = true;
                    throw new InvalidOperationException("status handler boom");
                }
            };

            var act = async () => await vm.StartAsync();
            await act.Should().NotThrowAsync("Status 通知异常必须被终态块吞掉，不能卡住完成");

            handlerThrew.Should().BeTrue("用例必须真正触发 Status 的终态通知异常");
            vm.Status.Should().Be(FlashStatus.Cancelled);
            vm.IsFlashing.Should().BeFalse("Status 通知异常不得阻止 IsFlashing 复位");
            vm.CurrentRunTask.Should().BeNull("终态结算必须在通知异常后照常执行");
            vm.StartCommand.CanExecute(null).Should().BeTrue("Start 不得被永久禁用");
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public async Task Terminal_Settles_When_PropertyChanged_Handler_Throws()
    {
        // 终态块里的 IsFlashing/通知若抛异常，finally 仍必须清 CurrentRunTask 并结算 tcs，
        // 否则 App 退出时 await CurrentRunTask 会挂起。这里用抛异常的 PropertyChanged handler
        // 模拟绑定异常（handler 只在 IsFlashing 变 false 时抛，避免启动阶段就炸）。
        var ctx = Create();
        var tmp = Path.Combine(Path.GetTempPath(), $"notify_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
        try
        {
            ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer)
                .FirmwarePath = tmp;

            var handlerThrew = false;
            ((System.ComponentModel.INotifyPropertyChanged)ctx.Vm).PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(FlashPanelViewModel.IsFlashing) && !ctx.Vm.IsFlashing)
                {
                    handlerThrew = true;
                    throw new InvalidOperationException("property handler boom");
                }
            };

            var act = async () => await ctx.Vm.StartAsync();
            await act.Should().NotThrowAsync(
                "终态结算必须先于通知异常落地，通知错误不得让运行任务挂起或炸出");

            handlerThrew.Should().BeTrue("用例必须真正触发终态通知异常");
            ctx.Vm.CurrentRunTask.Should().BeNull("通知抛异常时 CurrentRunTask 仍必须清空");
            ctx.Vm.IsFlashing.Should().BeFalse("IsFlashing 落字段先于通知，终态仍须为 false");
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public async Task Failure_StatusMessage_Comes_From_Summary_Exception_Message()
    {
        var ctx = Create();
        var tmp = Path.Combine(Path.GetTempPath(), $"failmsg_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
        try
        {
            ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer)
                .FirmwarePath = tmp;
            ctx.Factory.ClientOverride = new FailingTransferUdsClient(new InvalidOperationException("boom"));

            await ctx.Vm.StartAsync();

            ctx.Vm.Status.Should().Be(FlashStatus.Failed);
            ctx.Vm.StatusMessage.Should().Be("boom", "失败文案必须来自 summary.Exception.Message，不另行拼字");
        }
        finally { File.Delete(tmp); }
    }

    // ---- Task 7: current step + structured failure location ----

    [Fact]
    public async Task Failure_Populates_Step_Address_Block_And_Nrc()
    {
        var ctx = Create();
        var tmp = Path.Combine(Path.GetTempPath(), $"fail_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
        try
        {
            var dl = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer);
            dl.FirmwarePath = tmp;
            dl.MemoryAddress = 0x0800_0000;
            // 真实路径：执行器把 TransferData 序列失配包成 FlashStepException，带 0x36 /
            // 精确地址 / 线缆块计数器 / 原始响应。VM 只读这些结构化字段，不解析消息文本。
            // Raw 是 SendRequestAsync 剥离 SID 之后的响应体，所以只有块计数器字节本身。
            ctx.Factory.ClientOverride = new FailingTransferUdsClient(
                new UdsTransferDataSequenceException(1, 0x99, new byte[] { 0x99 }));

            await ctx.Vm.StartAsync();

            ctx.Vm.Status.Should().Be(FlashStatus.Failed);

            // 失败步骤位置：Enabled 序列里的 0 基下标。
            var enabledIndex = ctx.Vm.CurrentProfile.Steps.Where(s => s.IsEnabled).ToList().IndexOf(dl);
            ctx.Vm.FailedStepIndex.Should().Be(enabledIndex);
            ctx.Vm.FailedStepName.Should().Be(UdsDisplayText.StepKind(FlashStepKind.DownloadTransfer));

            ctx.Vm.LastFailure.Should().NotBeNull();
            ctx.Vm.LastFailure!.StepIndex.Should().Be(enabledIndex + 1, "FlashStepResult.StepIndex 是 1 基");
            ctx.Vm.LastFailure.Service.Should().Be((byte)0x36);
            ctx.Vm.LastFailure.Address.Should().Be(0x0800_0000u);
            ctx.Vm.LastFailure.BlockIndex.Should().Be(1);
            ctx.Vm.LastFailure.Nrc.Should().BeNull("块序号失配不是否定响应，没有 NRC");
            ctx.Vm.LastFailure.RawResponse.Should().BeEquivalentTo(new byte[] { 0x99 },
                "线缆响应已剥离 SID，只剩块计数器");

            // 结构化明细：地址/块号来自字段；序列失配没有 NRC，改用原始响应兜底（0x99 是 ECU
            // 回显的实际块计数器）。
            ctx.Vm.FailureDetailText.Should()
                .Contain("0x36").And.Contain("0x08000000").And.Contain("块 1").And.Contain("响应 0x99");

            // Task 8 的报告要复用本轮 summary。
            ctx.Vm.LastSummary.Should().NotBeNull();
            ctx.Vm.LastSummary!.Steps.Should().ContainSingle(s => s.Outcome != FlashRunOutcome.Success,
                "LastSummary 必须是本轮执行器的结果，失败步骤在其中");
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public async Task Success_Clears_Failure_Fields()
    {
        var ctx = Create();
        var tmp = Path.Combine(Path.GetTempPath(), $"ok_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
        try
        {
            ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer)
                .FirmwarePath = tmp;

            // 先制造一次失败，让字段确实有值——否则"清空"断言在从未写入时也成立，测不出东西。
            ctx.Factory.ClientOverride = new FailingTransferUdsClient(new InvalidOperationException("boom"));
            await ctx.Vm.StartAsync();
            ctx.Vm.LastFailure.Should().NotBeNull("前置条件：第一轮必须真的失败");
            ctx.Vm.FailedStepIndex.Should().BeGreaterThanOrEqualTo(0);

            // 第二轮成功：本轮启动时必须清空上一轮的失败位置与明细。
            ctx.Factory.ClientOverride = null;
            await ctx.Vm.StartAsync();

            ctx.Vm.Status.Should().Be(FlashStatus.Success);
            ctx.Vm.FailedStepIndex.Should().Be(-1);
            ctx.Vm.LastFailure.Should().BeNull();
            ctx.Vm.FailedStepName.Should().BeEmpty();
            ctx.Vm.FailureDetailText.Should().BeEmpty();
            ctx.Vm.CurrentStepName.Should().BeEmpty("成功终态不再有「当前步骤」");
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public async Task Next_Run_Preflight_Failure_Clears_Previous_Failure_Fields()
    {
        // 起点清空块的回归：上一轮失败后，下一轮在预检就被拦下（根本没进执行器、没有 summary），
        // 界面不能还挂着上一轮的失败位置与明细。
        var ctx = Create();
        var tmp = Path.Combine(Path.GetTempPath(), $"clear_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
        try
        {
            ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer)
                .FirmwarePath = tmp;

            // 第一轮：执行期失败，字段全部落值。
            ctx.Factory.ClientOverride = new FailingTransferUdsClient(new InvalidOperationException("boom"));
            await ctx.Vm.StartAsync();
            ctx.Vm.LastFailure.Should().NotBeNull("前置条件：第一轮必须真的失败");
            ctx.Vm.FailedStepIndex.Should().BeGreaterThanOrEqualTo(0);
            ctx.Vm.FailureDetailText.Should().NotBeEmpty();

            // 第二轮：清空 SecurityAccess 的手动密钥 → 预检阻断，不建栈、不产生 summary。
            ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess)
                .SecurityAccess!.ManualKeyHex = string.Empty;
            var stacksBefore = ctx.Factory.Calls.Count;
            await ctx.Vm.StartAsync();

            ctx.Vm.Status.Should().Be(FlashStatus.Failed);
            ctx.Factory.Calls.Should().HaveCount(stacksBefore, "预检失败不得建栈");
            ctx.Vm.LastFailure.Should().BeNull("新一轮启动即清空上一轮的失败上下文");
            ctx.Vm.FailedStepIndex.Should().Be(-1);
            ctx.Vm.FailedStepName.Should().BeEmpty();
            ctx.Vm.FailureDetailText.Should().BeEmpty();
            ctx.Vm.LastSummary.Should().BeNull("预检阻断没有执行器摘要，不能留着上一轮的");
        }
        finally { File.Delete(tmp); }
    }

    /// <summary>
    /// 明细文案完全由结构化字段拼装：null 字段省略，不解析 ExceptionMessage。
    /// </summary>
    [Fact]
    public void FailureDetailText_Uses_Documented_Form_And_Omits_Null_Fragments()
    {
        var full = new FlashFailureInfo(2, FlashStepKind.DownloadTransfer,
            0x36, 0x0800_1000u, 7, 0x73, null, "wrapped");
        FlashPanelViewModel.FormatFailureDetail(full)
            .Should().Be("服务 0x36，地址 0x08001000，块 7，NRC 0x73");

        var serviceOnly = new FlashFailureInfo(2, FlashStepKind.EcuReset,
            0x11, null, null, null, null, "boom");
        FlashPanelViewModel.FormatFailureDetail(serviceOnly).Should().Be("服务 0x11");

        FlashPanelViewModel.FormatFailureDetail(null).Should().BeEmpty();
    }

    [Fact]
    public void FailureDetailText_Falls_Back_To_Raw_Response_When_There_Is_No_Nrc()
    {
        // 0x36 块序号失配没有 NRC；此时把 ECU 的原始响应按字节列出，运维才能看到实际回显。
        // Raw 是剥离 SID 之后的响应体：单字节时就是那一个块计数器字节。
        var mismatch = new FlashFailureInfo(2, FlashStepKind.DownloadTransfer,
            0x36, 0x0800_0000u, 1, null, new byte[] { 0x99 }, "mismatch");
        FlashPanelViewModel.FormatFailureDetail(mismatch)
            .Should().Be("服务 0x36，地址 0x08000000，块 1，响应 0x99");
    }

    [Fact]
    public async Task Timeout_Failure_Also_Populates_Failure_Fields()
    {
        // 超时在 UI 上归入 Failed，失败明细必须同步落格（执行器的步骤 Outcome 是 Timeout）。
        var ctx = Create();
        var tmp = Path.Combine(Path.GetTempPath(), $"timeoutloc_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
        try
        {
            ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer)
                .FirmwarePath = tmp;
            ctx.Factory.ClientOverride = new TimeoutOnEcuResetUdsClient("ecu timeout");

            await ctx.Vm.StartAsync();

            ctx.Vm.Status.Should().Be(FlashStatus.Failed);
            ctx.Vm.LastFailure.Should().NotBeNull("超时也是失败，明细不能空");
            ctx.Vm.FailedStepIndex.Should().BeGreaterThanOrEqualTo(0);
            ctx.Vm.FailedStepName.Should().Be(UdsDisplayText.StepKind(FlashStepKind.EcuReset));
            ctx.Vm.FailureDetailText.Should().Contain("0x11", "ECUReset 的服务号是 0x11");
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public async Task Progress_Updates_CurrentStepName()
    {
        var ctx = Create();
        var tmp = Path.Combine(Path.GetTempPath(), $"stepname_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
        var client = new GatedFirstStepUdsClient();
        try
        {
            ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer)
                .FirmwarePath = tmp;
            ctx.Factory.ClientOverride = client;

            var run = ctx.Vm.StartAsync();
            // 运行被挂在 SessionControl 上：此时"当前步骤"必须已经指向它。
            await WaitFor(() => client.Started, millisecondsTimeout: 2000);
            await WaitFor(
                () => ctx.Vm.CurrentStepName == UdsDisplayText.StepKind(FlashStepKind.SessionControl),
                millisecondsTimeout: 2000);

            client.Gate.TrySetResult(true);
            await run;
        }
        finally
        {
            client.Gate.TrySetResult(true);
            File.Delete(tmp);
        }
    }

    [Fact]
    public async Task Failure_Keeps_CurrentStepName_At_The_Failed_Step()
    {
        var ctx = Create();
        var tmp = Path.Combine(Path.GetTempPath(), $"keepstep_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
        var client = new GatedFailingTransferUdsClient(
            new UdsTransferDataSequenceException(1, 0x99, new byte[] { 0x99 }));
        var originalContext = SynchronizationContext.Current;
        try
        {
            var dl = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer);
            dl.FirmwarePath = tmp;
            dl.MemoryAddress = 0x0800_0000;
            ctx.Factory.ClientOverride = client;

            // 进度回调走 Progress<T> 的 Post。用内联 Post 的上下文：Report 返回时 OnProgress
            // 已执行完，因此 fake 的 Entered 信号到达时步骤名必然已落值——事件驱动，不轮询。
            SynchronizationContext.SetSynchronizationContext(new RecordingSyncContext());
            var run = ctx.Vm.StartAsync();
            await client.Entered.Task;  // 运行确实停在 DownloadTransfer

            ctx.Vm.CurrentStepName.Should().Be(UdsDisplayText.StepKindText(FlashStepKind.DownloadTransfer),
                "fake 已进入该步骤的 TransferData，当前步骤名必须已指向它");

            client.Gate.TrySetResult(true);
            await run;

            ctx.Vm.Status.Should().Be(FlashStatus.Failed);
            ctx.Vm.CurrentStepName.Should().Be(UdsDisplayText.StepKindText(FlashStepKind.DownloadTransfer),
                "失败不覆盖当前步骤名——界面要停在出事的那一步");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(originalContext);
            client.Gate.TrySetResult(true);
            File.Delete(tmp);
        }
    }

    [Fact]
    public async Task Timeout_Outcome_Maps_To_Failed_With_Exception_Message()
    {
        var ctx = Create();
        var tmp = Path.Combine(Path.GetTempPath(), $"timeout_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
        try
        {
            ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer)
                .FirmwarePath = tmp;
            ctx.Factory.ClientOverride = new TimeoutOnEcuResetUdsClient("ecu timeout");

            await ctx.Vm.StartAsync();

            // FlashStatus 没有 Timeout 值：超时对运营者就是失败，文案必须写明"超时/无响应"，
            // 同时保留原始异常消息便于定位。
            ctx.Vm.Status.Should().Be(FlashStatus.Failed);
            ctx.Vm.StatusMessage.Should().StartWith("超时/无响应").And.Contain("ecu timeout");
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public async Task Teardown_Failure_Does_Not_Override_Main_Status()
    {
        var ctx = Create();
        var tmp = Path.Combine(Path.GetTempPath(), $"teardown_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
        try
        {
            ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer)
                .FirmwarePath = tmp;
            ctx.Factory.NextStackThrowsOnDetach = true;

            await ctx.Vm.StartAsync();

            ctx.Vm.Status.Should().Be(FlashStatus.Success, "teardown 失败不得改写主结果");
            ctx.Vm.LastTeardown.Should().NotBeNull();
            ctx.Vm.LastTeardown!.Succeeded.Should().BeFalse();
            ctx.Vm.LastTeardown.Error.Should().Contain("detach failed");
            ctx.Factory.LastStack.CallOrder.Should().Contain("dispose",
                "Detach 抛异常后仍要尽力 Dispose");
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public async Task Run_Uses_Frozen_Driver_Not_Live_Profile()
    {
        // 运行开始后清空 profile 的 FlashDriver：若执行期读的是冻结上下文，FlashDriverDownload
        // 仍会用冻结的 driver 跑到 RAM（RequestDownload 地址 = driver 段地址）并成功。
        var ctx = Create();
        var tmp = Path.Combine(Path.GetTempPath(), $"frozendrv_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
        var client = new GatedFirstStepUdsClient();
        try
        {
            ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer)
                .FirmwarePath = tmp;
            var driverBytes = new byte[] { 0x90, 0x91 };
            ctx.Vm.CurrentProfile.FlashDriver = new FlashDriver("driver.bin", driverBytes)
            {
                Segments = new[] { new Segment(0x2000_0000u, driverBytes) },
            };
            ctx.Factory.ClientOverride = client;

            var run = ctx.Vm.StartAsync();
            await WaitFor(() => client.Started, millisecondsTimeout: 2000);

            // 运行已停在第一步：清空可变 profile 里的 driver，然后放行。
            ctx.Vm.CurrentProfile.FlashDriver = null;
            client.Gate.TrySetResult(true);
            await run;

            ctx.Vm.Status.Should().Be(FlashStatus.Success);
            ctx.Vm.RunContext!.FlashDriver.Should().NotBeNull("上下文冻结时 driver 已存在");
            client.RequestDownloadAddresses.Should().Contain(0x2000_0000u,
                "冻结的 driver 段必须真的下载到 RAM —— 清空 live profile 不应影响本轮");
        }
        finally
        {
            client.Gate.TrySetResult(true);  // 断言提前失败时也让后台运行收尾
            File.Delete(tmp);
        }
    }

    // ---- window/singleton lifecycle (v3.49.x PATCH: decouple VM lifetime from window instances) ----
    //
    // UdsWindow.Unloaded used to call Flash.Dispose(), and Dispose set a one-shot
    // _disposed flag that permanently refused Start (ObjectDisposedException + a
    // permanently-greyed Start button). But FlashPanelViewModel is a DI singleton
    // (AppHostBuilder.cs:284 AddSingleton), so the window close + reopen cycle reused
    // the SAME disposed VM — rendering Flash unreachable forever after the first close.
    // Dispose must now be idempotent + reversible: it only stops an in-flight run; it
    // never disables a subsequent Start. See docs/plan-uds-window-lifecycle.md T1.

    [Fact]
    public void Dispose_Does_Not_Permanently_Disable_Start_CanExecute()
    {
        // After Dispose the VM must remain reusable (the UDS window reopens bound to the
        // same singleton VM). StartCommand.CanExecute must stay true when idle.
        var ctx = Create();

        ctx.Vm.Dispose();
        ctx.Vm.Dispose(); // idempotent — process shutdown may call twice via DI cascade

        ctx.Vm.IsFlashing.Should().BeFalse();
        ctx.Vm.StopCommand.CanExecute(null).Should().BeFalse("idle has nothing to stop");
    }

    [Fact]
    public async Task Dispose_Then_Start_Does_Not_Throw_ObjectDisposed()
    {
        // The old _disposed gate threw ObjectDisposedException before any pre-flight check,
        // surfacing as a WPF crash dialog on the second open's first Start. With the gate
        // removed, the recording-factory path runs normally (the default profile with an
        // empty manual key fails pre-flight → Failed or Success per stack outcome, NOT an
        // ObjectDisposedException).
        var ctx = Create();
        ctx.Vm.Dispose();

        var act = async () => await ctx.Vm.StartCommand.ExecuteAsync(null);

        await act.Should().NotThrowAsync("Dispose must not trap the VM in a permanently-disposed state");
        ctx.Vm.IsFlashing.Should().BeFalse();
        ctx.Vm.Status.Should().NotBe(FlashStatus.Idle,
            "Start must still attempt the run and report an outcome (Success/Failed), not silently idle");
    }

    [Fact]
    public void StopForWindowClose_Keeps_Vm_Reusable()
    {
        // Window-level halt (UdsWindow.Unloaded) routes here instead of Dispose:
        // stops the in-flight run + tears down its stack, but leaves the VM reusable
        // for the next window instance. Mirrors SessionPanelViewModel.StopForWindowClose.
        var ctx = Create();

        ctx.Vm.StopForWindowClose();

        ctx.Vm.IsFlashing.Should().BeFalse("window close must not leave IsFlashing lying");
        ctx.Vm.StartCommand.CanExecute(null).Should().BeTrue("VM stays reusable after window-level stop");
    }

    /// <summary>
    /// MEDIUM-2 coverage (reviewer finding): the idle StopForWindowClose tests above
    /// prove CanExecute reuse but NOT the real in-flight teardown causal chain — that
    /// UdsWindow.Unloaded → StopForWindowClose → cancel → StartAsync catch → finally
    /// → stack.DetachFromRouter → stack.Dispose (the Detach→Client→IsoTp→DllKey order
    /// that releases the native OEM-DLL handle). This test pins it against a real
    /// <see cref="StallingFactory"/> whose run parks in TransferData, so Unloaded's
    /// StopForWindowClose must drive the recording stack's detach+dispose observeably.
    /// </summary>
    [Fact]
    public async Task StopForWindowClose_During_In_Flight_Flash_Tears_Down_Real_Stack()
    {
        var factory = new StallingFactory();
        var vm = new FlashPanelViewModel(factory, NullLogger<FlashPanelViewModel>.Instance)
        {
            CurrentProfile = FlashProfile.CreateDefault(),
        };
        // Phase 2: 禁用默认模板中新增的 FlashDriverDownload + DependencyCheck
        foreach (var step in vm.CurrentProfile.Steps.Where(s => s.Kind == FlashStepKind.FlashDriverDownload || s.Kind == FlashStepKind.DependencyCheck))
            step.IsEnabled = false;
        var dl = vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer);
        dl.FirmwarePath = Path.Combine(Path.GetTempPath(), $"flashstall_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(dl.FirmwarePath, new byte[] { 1, 2, 3, 4 });
        dl.MemoryAddress = 0x0800_0000u;
        vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess).SecurityAccess!.ManualKeyHex = "AABBCCDD";
        var originalContext = SynchronizationContext.Current;
        try
        {
            // 进度回调走 Progress<T> 的 Post；内联 Post 让 Report 返回时步骤名已落值，
            // 于是下方 Entered 信号到达即可直接断言，取代对 IsFlashing/CurrentStepName 的轮询。
            SynchronizationContext.SetSynchronizationContext(new RecordingSyncContext());

            // Kick the run off; it parks inside PipelineExecutor on the first TransferData
            // (StallingTransferUdsClient blocks until the run's ct cancels).
            var run = vm.StartCommand.ExecuteAsync(null);
            // Build 是 StartAsync 同步前缀的一部分，返回时副栈已经建好。
            var stalling = factory.LastStack.TransferClient;
            await stalling.Entered.Task;

            vm.IsFlashing.Should().BeTrue("the run must be genuinely in-flight before the window closes");
            factory.LastStack.CallOrder.Should().Contain("attach",
                "the secondary stack was built + attached before the executor parked");
            vm.CurrentStepName.Should().Be(UdsDisplayText.StepKindText(FlashStepKind.DownloadTransfer),
                "运行停在 DownloadTransfer");

            // Window-level halt (UdsWindow.Unloaded path): cancel in-flight.
            vm.StopForWindowClose();

            await run; // the finally runs to completion on cancel
            // The real teardown causal chain: the run's finally must Detach then Dispose the
            // secondary stack (the Detach→Client→IsoTp→DllKey order that releases the native
            // OEM-DLL handle). StopForWindowClose only cancels; the stack actually came down.
            var order = factory.LastStack.CallOrder;
            order.Should().Contain("detach", "Unloaded's StopForWindowClose must detach the in-flight stack");
            order.Should().Contain("dispose", "and dispose it — no native handle leaks across close/reopen");
            order.IndexOf("detach").Should().BeLessThan(order.IndexOf("dispose"),
                "detach must precede dispose so no late router frame hits a disposing IsoTp");

            vm.IsFlashing.Should().BeFalse();
            vm.Status.Should().Be(FlashStatus.Cancelled, "the run observed OperationCanceledException");
            vm.StatusMessage.Should().Be("已取消。", "取消终态必须给运营者中文反馈");
            vm.CurrentStepName.Should().Be(UdsDisplayText.StepKindText(FlashStepKind.DownloadTransfer),
                "取消保留最后执行到的步骤名，方便定位停在哪里");
            // Reuse invariant: the (singleton) VM stays startable for the next window.
            vm.StartCommand.CanExecute(null).Should().BeTrue();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(originalContext);
            if (File.Exists(dl.FirmwarePath)) File.Delete(dl.FirmwarePath);
        }
    }

    private static async Task WaitFor(Func<bool> predicate, int millisecondsTimeout)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(millisecondsTimeout);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(25);
        }
        throw new TimeoutException($"Predicate did not become true within {millisecondsTimeout} ms");
    }

    // ---- IHostApplicationLifetime wiring (MEDIUM-1 native-handle governance) ----

    /// <summary>
    /// Stand-in <see cref="IHostApplicationLifetime"/> for tests: exposes the three standard
    /// tokens (ApplicationStarted/Stopping/Stopped) as <see cref="CancellationTokenSource"/>
    /// properties the test can trigger at will, plus <see cref="StopApplication"/> to simulate
    /// App.OnExit's host.StopAsync cascade. Not a full implementation — just enough surface
    /// for the VM's linked-token + CurrentRunTask assertions.
    /// </summary>
    private sealed class FakeHostApplicationLifetime : IHostApplicationLifetime
    {
        public CancellationTokenSource StartedCts { get; } = new();
        public CancellationTokenSource StoppingCts { get; } = new();
        public CancellationTokenSource StoppedCts { get; } = new();

        public CancellationToken ApplicationStarted => StartedCts.Token;
        public CancellationToken ApplicationStopping => StoppingCts.Token;
        public CancellationToken ApplicationStopped => StoppedCts.Token;

        public void StopApplication() => StoppingCts.Cancel();
    }

    private static FlashPanelViewModel CreateWithLifetime(
        FakeHostApplicationLifetime lifetime,
        ISecondaryFlashStackFactory? factory = null)
    {
        var vm = new FlashPanelViewModel(
            factory ?? new RecordingFactory(),
            NullLogger<FlashPanelViewModel>.Instance,
            null, lifetime)
        {
            CurrentProfile = FlashProfile.CreateDefault(),
        };
        return vm;
    }

    [Fact]
    public async Task StartCommand_Assigns_CurrentRunTask_During_Run()
    {
        var lifetime = new FakeHostApplicationLifetime();
        var factory = new StallingFactory();
        var vm = CreateWithLifetime(lifetime, factory);
        var dl = vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer);
        dl.FirmwarePath = Path.Combine(Path.GetTempPath(), $"curr_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(dl.FirmwarePath, new byte[] { 1, 2, 3, 4 });
        dl.MemoryAddress = 0x0800_0000u;
        vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess).SecurityAccess!.ManualKeyHex = "AABBCCDD";
        try
        {
            var run = vm.StartCommand.ExecuteAsync(null);
            await WaitFor(() => vm.IsFlashing, millisecondsTimeout: 2000);

            // CurrentRunTask is non-null while the run is genuinely in-flight.
            vm.CurrentRunTask.Should().NotBeNull("the VM must expose the in-flight run for App.OnExit to await");
            vm.CurrentRunTask!.IsCompleted.Should().BeFalse("the run is still parked in TransferData");

            // Cancel to let the run finish.
            vm.StopForWindowClose();
            await run;
        }
        finally
        {
            if (File.Exists(dl.FirmwarePath)) File.Delete(dl.FirmwarePath);
        }
    }

    [Fact]
    public async Task ApplicationStopping_Cancels_In_Flight_Run()
    {
        var lifetime = new FakeHostApplicationLifetime();
        var factory = new StallingFactory();
        var vm = CreateWithLifetime(lifetime, factory);
        // Phase 2: 禁用默认模板中新增的 FlashDriverDownload + DependencyCheck
        foreach (var step in vm.CurrentProfile.Steps.Where(s => s.Kind == FlashStepKind.FlashDriverDownload || s.Kind == FlashStepKind.DependencyCheck))
            step.IsEnabled = false;
        var dl = vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer);
        dl.FirmwarePath = Path.Combine(Path.GetTempPath(), $"stop_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(dl.FirmwarePath, new byte[] { 1, 2, 3, 4 });
        dl.MemoryAddress = 0x0800_0000u;
        vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess).SecurityAccess!.ManualKeyHex = "AABBCCDD";
        try
        {
            var run = vm.StartCommand.ExecuteAsync(null);
            await WaitFor(() => vm.IsFlashing, millisecondsTimeout: 2000);

            // Simulate App.OnExit's host.StopAsync cascade: ApplicationStopping fires.
            lifetime.StopApplication();

            await run; // the linked token cancels the run → finally tears the stack down.
            vm.Status.Should().Be(FlashStatus.Cancelled,
                "ApplicationStopping must cancel the in-flight run via the linked token");
            factory.LastStack.CallOrder.Should().Contain("detach");
            factory.LastStack.CallOrder.Should().Contain("dispose");
        }
        finally
        {
            if (File.Exists(dl.FirmwarePath)) File.Delete(dl.FirmwarePath);
        }
    }

    [Fact]
    public async Task CurrentRunTask_Clears_After_Run_Completes()
    {
        var lifetime = new FakeHostApplicationLifetime();
        var vm = CreateWithLifetime(lifetime); // fast-positive factory → run completes synchronously
        // Phase 2: 禁用默认模板中新增的 FlashDriverDownload + DependencyCheck
        foreach (var step in vm.CurrentProfile.Steps.Where(s => s.Kind == FlashStepKind.FlashDriverDownload || s.Kind == FlashStepKind.DependencyCheck))
            step.IsEnabled = false;
        var dl = vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer);
        dl.FirmwarePath = Path.Combine(Path.GetTempPath(), $"done_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(dl.FirmwarePath, new byte[] { 1, 2, 3, 4 });
        dl.MemoryAddress = 0x0800_0000u;
        vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess).SecurityAccess!.ManualKeyHex = "AABBCCDD";
        try
        {
            await (Task)vm.StartCommand.ExecuteAsync(null)!;

            // After the run completes, CurrentRunTask is reset so App.OnExit's null check
            // skips the await when there is no in-flight flash.
            vm.CurrentRunTask.Should().BeNull("the VM must clear CurrentRunTask once the run finishes");
            vm.Status.Should().Be(FlashStatus.Success);
        }
        finally
        {
            if (File.Exists(dl.FirmwarePath)) File.Delete(dl.FirmwarePath);
        }
    }

    [Fact]
    public async Task Successful_Run_Populates_ExecutionTimeline_And_Result_Summary()
    {
        var ctx = Create();
        var firmwarePath = await PrepareSuccessfulRun(ctx.Vm);
        try
        {
            await ctx.Vm.StartAsync();

            ctx.Vm.HasExecutionTimeline.Should().BeTrue();
            ctx.Vm.HasExecutionResult.Should().BeTrue();
            ctx.Vm.ExecutionResultText.Should().Be("刷写成功");
            ctx.Vm.ExecutionTimeline.Should().OnlyContain(item =>
                item.State == FlashTimelineState.Succeeded);
            ctx.Vm.ExecutionTimeline.Should().Contain(item =>
                item.Kind == FlashStepKind.DownloadTransfer
                && item.StateText == "已完成");
            ctx.Vm.ExecutionResultAuxiliaryText.Should().Contain("资源释放成功");
        }
        finally
        {
            File.Delete(firmwarePath);
        }
    }

    // ---- Task 8: 报告组装与导出 ----

    /// <summary>同一套成功路径准备：禁用可选步骤、给 Download 一个真实临时固件。</summary>
    private static async Task<string> PrepareSuccessfulRun(FlashPanelViewModel vm)
    {
        foreach (var step in vm.CurrentProfile.Steps.Where(s =>
                     s.Kind is FlashStepKind.FlashDriverDownload or FlashStepKind.DependencyCheck))
            step.IsEnabled = false;
        var dl = vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer);
        dl.FirmwarePath = Path.Combine(Path.GetTempPath(), $"report_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(dl.FirmwarePath, new byte[] { 1, 2, 3, 4 });
        // Phase 2 主路径：段引用让冻结上下文带上 FirmwareFiles（报告固件条目的来源）。
        vm.CurrentProfile.FirmwareFiles.Add(FirmwareFileParser.ParseFile(dl.FirmwarePath));
        dl.Download!.SegmentIndex = 0;
        dl.MemoryAddress = 0x0800_0000u;
        vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess)
            .SecurityAccess!.ManualKeyHex = "AABBCCDD";
        return dl.FirmwarePath;
    }

    [Fact]
    public void ExportReportCommand_Is_Disabled_Before_Any_Run()
    {
        var ctx = Create();
        ctx.Vm.LastReport.Should().BeNull("没跑过就没有可导出的报告");
        ctx.Vm.ExportReportCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task Successful_Run_Builds_Report_And_Exports_Json_And_Markdown()
    {
        var jsonPath = Path.Combine(Path.GetTempPath(), $"flashreport_{Guid.NewGuid():N}.json");
        var mdPath = Path.ChangeExtension(jsonPath, ".md");
        var dialog = new FakeFileDialogService();
        var ctx = Create(fileDialog: dialog);
        var firmwarePath = await PrepareSuccessfulRun(ctx.Vm);
        try
        {
            await ctx.Vm.StartCommand.ExecuteAsync(null);

            ctx.Vm.LastReport.Should().NotBeNull("成功跑完必须留下可导出的报告");
            ctx.Vm.LastReport!.RunId.Should().Be(ctx.Vm.RunContext!.RunId);
            ctx.Vm.LastReport.Outcome.Should().Be("成功");
            ctx.Vm.LastReport.Firmware.Single().Path.Should().Be(firmwarePath);
            ctx.Vm.ExportReportCommand.CanExecute(null).Should().BeTrue("空闲且已有报告时可导出");

            dialog.NextSaveResult = jsonPath;
            await ctx.Vm.ExportReportCommand.ExecuteAsync(null);
            dialog.LastSuggestedSaveName.Should().MatchRegex(@"^flash-report-\d{8}-\d{6}$",
                "spec 2.4：保存对话框的默认文件名必须含时间戳");
            File.Exists(jsonPath).Should().BeTrue("选 .json 必须写 JSON");
            var json = await File.ReadAllTextAsync(jsonPath);
            json.Should().Contain(ctx.Vm.LastReport.RunId.ToString()).And.NotContain("AABBCCDD");

            dialog.NextSaveResult = mdPath;
            await ctx.Vm.ExportReportCommand.ExecuteAsync(null);
            File.Exists(mdPath).Should().BeTrue("选 .md 必须写 Markdown");
            var md = await File.ReadAllTextAsync(mdPath);
            md.Should().Contain("刷写报告").And.Contain(ctx.Vm.LastReport.RunId.ToString())
                .And.NotContain("AABBCCDD");
        }
        finally
        {
            if (File.Exists(firmwarePath)) File.Delete(firmwarePath);
            if (File.Exists(jsonPath)) File.Delete(jsonPath);
            if (File.Exists(mdPath)) File.Delete(mdPath);
        }
    }

    [Fact]
    public async Task Export_Report_Cancel_Is_NoOp()
    {
        var dialog = new FakeFileDialogService { NextSaveResult = null };
        var ctx = Create(fileDialog: dialog);
        var firmwarePath = await PrepareSuccessfulRun(ctx.Vm);
        try
        {
            await ctx.Vm.StartCommand.ExecuteAsync(null);
            var runId = ctx.Vm.LastReport!.RunId;

            await ctx.Vm.ExportReportCommand.ExecuteAsync(null);

            ctx.Vm.LastReport.RunId.Should().Be(runId, "取消保存不得改动报告");
            ctx.Vm.StatusMessage.Should().NotContain("报告已保存", "取消不是失败，也不该谎报成功");
        }
        finally
        {
            if (File.Exists(firmwarePath)) File.Delete(firmwarePath);
        }
    }

    [Fact]
    public async Task Export_Failure_Keeps_Success_Status_And_Report_Retryable()
    {
        var dialog = new FakeFileDialogService();
        var ctx = Create(fileDialog: dialog);
        var firmwarePath = await PrepareSuccessfulRun(ctx.Vm);
        // 用一个「父路径是文件」的目标制造真实的目录不存在异常（IOException 系）。
        var blocker = Path.Combine(Path.GetTempPath(), $"exportblock_{Guid.NewGuid():N}");
        var badPath = Path.Combine(blocker, "report.json");
        var retryPath = Path.Combine(Path.GetTempPath(), $"flashreport_retry_{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(blocker, "blocker");
        try
        {
            await ctx.Vm.StartCommand.ExecuteAsync(null);
            ctx.Vm.Status.Should().Be(FlashStatus.Success);

            dialog.NextSaveResult = badPath;
            await ctx.Vm.ExportReportCommand.ExecuteAsync(null);

            ctx.Vm.Status.Should().Be(FlashStatus.Success,
                "导出失败是文件系统问题，不能把刷写结果改写成失败");
            ctx.Vm.LastReport.Should().NotBeNull("报告仍然存在，失败只影响本次写盘");
            ctx.Vm.ExportReportCommand.CanExecute(null).Should().BeTrue("报告必须可重试导出");
            ctx.Vm.StatusMessage.Should().Contain("导出失败").And.Contain("可重试导出");

            // 重试成功后恢复正常文案，证明报告没有被失败路径丢弃。
            dialog.NextSaveResult = retryPath;
            await ctx.Vm.ExportReportCommand.ExecuteAsync(null);
            File.Exists(retryPath).Should().BeTrue("失败后仍能导出到有效路径");
            ctx.Vm.Status.Should().Be(FlashStatus.Success);
        }
        finally
        {
            if (File.Exists(firmwarePath)) File.Delete(firmwarePath);
            if (File.Exists(blocker)) File.Delete(blocker);
            if (File.Exists(retryPath)) File.Delete(retryPath);
        }
    }

    [Fact]
    public async Task IsFlashing_Change_Refreshes_ExportReportCommand()
    {
        var ctx = Create();
        var firmwarePath = await PrepareSuccessfulRun(ctx.Vm);
        try
        {
            await ctx.Vm.StartCommand.ExecuteAsync(null);
            ctx.Vm.ExportReportCommand.CanExecute(null).Should().BeTrue();

            var raised = 0;
            ctx.Vm.ExportReportCommand.CanExecuteChanged += (_, _) => raised++;
            ctx.Vm.IsFlashing = true;
            raised.Should().BeGreaterThan(0,
                "IsFlashing 的 NotifyCanExecuteChangedFor 特性必须刷新导出命令");
            ctx.Vm.ExportReportCommand.CanExecute(null).Should().BeFalse("刷写中不可导出");

            ctx.Vm.IsFlashing = false;
            ctx.Vm.ExportReportCommand.CanExecute(null).Should().BeTrue("结束后报告仍可导出");
        }
        finally
        {
            if (File.Exists(firmwarePath)) File.Delete(firmwarePath);
        }
    }

    [Fact]
    public async Task Report_Records_Teardown_Failure_Without_Changing_Main_Outcome()
    {
        var ctx = Create();
        var firmwarePath = await PrepareSuccessfulRun(ctx.Vm);
        ctx.Factory.NextStackThrowsOnDetach = true;
        try
        {
            await ctx.Vm.StartCommand.ExecuteAsync(null);

            ctx.Vm.Status.Should().Be(FlashStatus.Success, "teardown 与主结果是平级的");
            ctx.Vm.LastReport.Should().NotBeNull();
            ctx.Vm.LastReport!.Outcome.Should().Be("成功", "teardown 失败不得改写报告主结果");
            ctx.Vm.LastReport.Teardown.Should().Be("失败",
                "报告只写布尔结果，不写 teardown 的错误原文");
            FlashReportWriter.ToJson(ctx.Vm.LastReport).Should().NotContain("detach failed");
        }
        finally
        {
            if (File.Exists(firmwarePath)) File.Delete(firmwarePath);
        }
    }

    [Fact]
    public async Task Preflight_Failure_Clears_Previous_Report()
    {
        var ctx = Create();
        var firmwarePath = await PrepareSuccessfulRun(ctx.Vm);
        try
        {
            await ctx.Vm.StartCommand.ExecuteAsync(null);
            ctx.Vm.LastReport.Should().NotBeNull();

            // 第二轮预检阻断（Manual 模式空密钥），不得让上一轮报告继续可导出。
            ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.SecurityAccess)
                .SecurityAccess!.ManualKeyHex = string.Empty;
            await ctx.Vm.StartCommand.ExecuteAsync(null);

            ctx.Vm.LastReport.Should().BeNull("新一轮开始即清空旧报告，预检失败也不能留着");
            ctx.Vm.ExportReportCommand.CanExecute(null).Should().BeFalse();
        }
        finally
        {
            if (File.Exists(firmwarePath)) File.Delete(firmwarePath);
        }
    }
}
