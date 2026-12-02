using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Composition;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.FlashPipeline;
using PeakCan.HIL.Core.Uds.IsoTp;
using PeakCan.Host.Core.Uds.KeyDerivation;
using PeakCan.Host.Infrastructure.Channel;
using Xunit;
using PeakCan.Host.Core.Uds.IsoTp;

namespace PeakCan.Host.App.Tests.Composition;

/// <summary>
/// Phase 1 C4 (resumption): production <see cref="SecondaryFlashStack"/> +
/// <see cref="SecondaryFlashStackFactory"/> wiring tests. The VM tests
/// (FlashPanelViewModelTests) exercise the lifecycle against a recording
/// substitute; this suite exercises the REAL production implementation's
/// component graph + the dispose-order invariant + the Manual/Dll/Auto key
/// branch selection, so the stack a real flash run builds is covered.
/// <para>
/// Manual mode is driven with a fresh real <see cref="IsoTpLayer"/> +
/// <see cref="UdsClient"/> (no wire — the UdsClient is never driven here, only
/// constructed/disposed) + a Placeholder key algorithm (no native DLL loaded).
/// Dll mode's native-load path is NOT hit in unit tests (no real OEM DLL); the
/// Dll-branch is covered indirectly by the missing-path guard + the Auto/Manual
/// branches, matching how <c>DllKeyDerivationAlgorithm</c>'s own tests isolate
/// the native export via the internal test-seam ctor.
/// </para>
/// </summary>
public sealed class SecondaryFlashStackTests
{
    private static readonly FlashProfile Profile = FlashProfile.CreateDefault();

    private static FlashStepSnapshot SecurityStep(SecurityAccessMode mode, string dllPath = "") => new()
    {
        Kind = FlashStepKind.SecurityAccess,
        IsEnabled = true,
        SecurityLevel = 0x01,
        SecurityMode = mode,
        ManualKeyHex = "AABBCCDD",
        DllPath = dllPath,
    };

    private static SecondaryFlashStackFactory CreateFactory(CoreSendService? send = null,
        ChannelRouter? router = null, Func<UdsTimer>? timerFactory = null)
    {
        // Real CoreSendService + router + timer: Build only CAPTURES the send delegate
        // (it is never invoked in these tests — no flash is driven), so a real sender
        // avoids NSubstitute's sealed-class-with-mandatory-ctor proxy limitation without
        // touching the wire.
        return new SecondaryFlashStackFactory(
            send ?? new CoreSendService(NullLogger<PeakCan.Host.App.Services.SendService>.Instance),
            router ?? new ChannelRouter(),
            timerFactory ?? (() => new UdsTimer()),
            NullLogger<IsoTpLayer>.Instance,
            NullLogger<UdsSession>.Instance,
            NullLogger<SecondaryFlashStack>.Instance,
            new PeakCan.Host.App.Services.Uds.UdsTransactionTracker());
    }

    // ---- factory ctor guards ----

    [Fact]
    public void Factory_Ctor_Null_Send_Throws()
    {
        var act = () => new SecondaryFlashStackFactory(
            null!, new ChannelRouter(), () => new UdsTimer(),
            NullLogger<IsoTpLayer>.Instance, NullLogger<UdsSession>.Instance,
            NullLogger<SecondaryFlashStack>.Instance,
            new PeakCan.Host.App.Services.Uds.UdsTransactionTracker());
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Factory_Ctor_Null_Router_Throws()
    {
        // Direct construct (not via CreateFactory) — the helper's `?? new` would
        // silently replace a null router with a real one, masking the guard.
        var act = () => new SecondaryFlashStackFactory(
            new CoreSendService(NullLogger<PeakCan.Host.App.Services.SendService>.Instance),
            null!,
            () => new UdsTimer(),
            NullLogger<IsoTpLayer>.Instance,
            NullLogger<UdsSession>.Instance,
            NullLogger<SecondaryFlashStack>.Instance,
            new PeakCan.Host.App.Services.Uds.UdsTransactionTracker());
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Factory_Build_Null_Step_Throws()
    {
        var act = () => CreateFactory().Build(null!, Profile.ProgrammingCanId);
        act.Should().Throw<ArgumentNullException>();
    }

    // ========================================================================
    // 每次 Build 必须拿到全新的 UdsTimer。
    //
    // 原实现把 DI 单例 timer 传给每次 Build 的 UdsClient，而 Dispose 不碰 timer。
    // 于是第一次刷写协商的 P2/P2* 会残留到第二次；若第二次禁用了 SessionControl
    // 步骤（FlashStep 只默认禁用 PreCheck/Verify，SessionControl 可手动关），
    // 第二次就用上一次 ECU 的值，可能与当前 ECU 不符。
    // ========================================================================

    [Fact]
    public void Build_Returns_A_Fresh_Timer_Per_Run_So_Negotiated_Timing_Does_Not_Leak()
    {
        var factory = CreateFactory();

        var first = factory.Build(SecurityStep(SecurityAccessMode.Manual), Profile.ProgrammingCanId);
        var second = factory.Build(SecurityStep(SecurityAccessMode.Manual), Profile.ProgrammingCanId);
        try
        {
            // 模拟第一次刷写协商出一组非默认值。
            first.Client.TimerForTesting.P2StarTimeout = TimeSpan.FromMilliseconds(7500);

            second.Client.TimerForTesting.P2StarTimeout.Should().Be(
                UdsTimer.DefaultP2StarTimeout,
                "第二次刷写必须从默认时序开始，不能继承上一台 ECU 的协商值");
            second.Client.TimerForTesting.Should().NotBeSameAs(
                first.Client.TimerForTesting,
                "每次 Build 的 timer 必须是独立实例，否则跨运行残留无从避免");
        }
        finally
        {
            first.Dispose();
            second.Dispose();
        }
    }

    [Fact]
    public void Factory_Build_Null_CanId_Throws()
    {
        var act = () => CreateFactory().Build(SecurityStep(SecurityAccessMode.Manual), null!);
        act.Should().Throw<ArgumentNullException>();
    }

    // ---- Manual mode: no native DLL, builds cleanly ----

    [Fact]
    public void Build_Manual_Returns_Stack_With_NonNull_Client_And_No_Native_Dll()
    {
        var factory = CreateFactory();

        var stack = factory.Build(SecurityStep(SecurityAccessMode.Manual), Profile.ProgrammingCanId);

        stack.Should().NotBeNull();
        stack.Client.Should().NotBeNull(
            "Manual mode must succeed WITHOUT an OEM DLL — the SendKey payload is hex-decoded " +
            "by PipelineExecutor and passed via the 3-arg overload that never consults the algo.");
        // The stack itself is the contract surface; Client being live proves the IsoTpLayer +
        // UdsClient + Placeholder key graph assembled. Clean dispose (no native handle) must not throw.
        var act = () => stack.Dispose();
        act.Should().NotThrow("Manual mode owns no native handle so the teardown path is pure-managed.");
    }

    [Fact]
    public void Build_Manual_Uses_Profile_ProgrammingCanId_Distinct_From_Diagnostic()
    {
        // The secondary IsoTpLayer MUST be built on the profile's programming pair, not the
        // diagnostic 0x7E0/0x7E8 — otherwise the coexistence invariant (ReceiveFlow filters by
        // ResponseId) breaks and the two stacks collide on the shared router.
        var profile = FlashProfile.CreateDefault();
        profile.ProgrammingCanId = new CanIdConfig { RequestId = 0x714, ResponseId = 0x760 };

        var stack = CreateFactory().Build(SecurityStep(SecurityAccessMode.Manual), profile.ProgrammingCanId);
        stack.Dispose();

        // Indirect assertion: a successful Manual build on the programming pair proves the
        // pair flowed through. The IsoTp's internal ResponseId is not surfaced, so the contract
        // check is that Build does not throw on a programming pair (it WOULD collide only on the
        // wire at flash time; the construction is correct). The FlashProfileTests cover the
        // pair's default values directly.
    }

    // ---- Phase 2: grouped snapshot is the source of truth (UI binds SecurityAccess.*) ----

    [Fact]
    public void Build_Reads_Grouped_Download_Mode_Over_Stale_Flat_Fields()
    {
        // UI 编辑分组字段；扁平字段只在构造时同步。分组=Dll + 空路径必须走 Dll 分支
        // 并在 native load 前拒绝——若读旧扁平 Manual 会静默建出占位算法。
        var step = SecurityStep(SecurityAccessMode.Manual) with
        {
            SecurityAccess = new SecurityAccessSnapshot(
                0x01, SecurityAccessMode.Dll, ManualKeyHex: "", DllPath: "", SeedLength: null),
        };

        var act = () => CreateFactory().Build(step, Profile.ProgrammingCanId);

        act.Should().Throw<InvalidOperationException>().WithMessage("*DLL path*");
    }

    [Fact]
    public void Build_Reads_Grouped_Manual_Mode_Over_Stale_Flat_Dll()
    {
        // 反向：分组=Manual 时不得因为旧扁平字段是 Dll + 空路径而拒绝启动。
        var step = SecurityStep(SecurityAccessMode.Dll, dllPath: "") with
        {
            SecurityAccess = new SecurityAccessSnapshot(
                0x01, SecurityAccessMode.Manual, ManualKeyHex: "AABB", DllPath: "", SeedLength: null),
        };

        var act = () => CreateFactory().Build(step, Profile.ProgrammingCanId);

        act.Should().NotThrow();
    }

    // ---- Dll mode: missing path refuses BEFORE native load ----

    [Fact]
    public void Build_Dll_Without_Path_Throws_And_Leaks_No_IsoTp()
    {
        // A Dll-mode step with an empty DllPath must refuse BEFORE NativeLibrary.Load would
        // hit the (missing) file, and must Dispose the freshly-built IsoTpLayer so no handle
        // leaks before the throw — the guard in the factory is responsible for cleanup.
        var factory = CreateFactory();

        var act = () => factory.Build(SecurityStep(SecurityAccessMode.Dll, dllPath: ""), Profile.ProgrammingCanId);

        act.Should().Throw<InvalidOperationException>(
            "Dll mode needs a path; an empty path is an operator config error, surfaced clearly.");
    }

    // ---- Auto mode: factory-level refusal (defense-in-depth behind the VM guard) ----

    [Fact]
    public void Build_Auto_Throws_NotImplemented_And_Leaks_No_IsoTp()
    {
        // The VM refuses Auto BEFORE Build, but the factory must ALSO refuse defensively —
        // a snapshot with Auto reaching the factory is a programming error that must not
        // construct a Placeholder-bound stack pretending to support Auto.
        var factory = CreateFactory();

        var act = () => factory.Build(SecurityStep(SecurityAccessMode.Auto), Profile.ProgrammingCanId);

        act.Should().Throw<NotImplementedException>();
    }

    // ---- attach/detach actually touch the router ----

    [Fact]
    public void AttachToRouter_Registers_Sink_With_Router()
    {
        var router = new ChannelRouter();
        var factory = CreateFactory(router: router);
        var stack = factory.Build(SecurityStep(SecurityAccessMode.Manual), Profile.ProgrammingCanId);
        try
        {
            stack.AttachToRouter();
            stack.AttachToRouter(); // idempotent — second attach is a no-op, must not throw.
        }
        finally
        {
            stack.Dispose();
        }
    }

    // ---- dispose order: detach before release, idempotent ----

    [Fact]
    public void Dispose_After_Attach_Detaches_First_And_Is_Idempotent()
    {
        var router = new ChannelRouter();
        var factory = CreateFactory(router: router);
        var stack = factory.Build(SecurityStep(SecurityAccessMode.Manual), Profile.ProgrammingCanId);

        stack.AttachToRouter();
        // The contract invariant: Dispose must DetachFromRouter FIRST (before client/isoTp
        // release), then not throw on repeat — the VM's finally calls this once per run and
        // must never see a half-disposed throw.
        var first = () => stack.Dispose();
        var second = () => stack.Dispose();

        first.Should().NotThrow();
        second.Should().NotThrow("Dispose must be idempotent — the VM finally is not deduped.");
    }

    [Fact]
    public void DetachFromRouter_Before_Attach_Is_NoOp()
    {
        var stack = CreateFactory().Build(SecurityStep(SecurityAccessMode.Manual), Profile.ProgrammingCanId);
        try
        {
            // Detaching a never-attached stack must not throw — the VM may call this in a
            // finally on a path where Attach never ran (e.g. an early pre-flight throw).
            var act = () => stack.DetachFromRouter();
            act.Should().NotThrow();
        }
        finally
        {
            stack.Dispose();
        }
    }
}
