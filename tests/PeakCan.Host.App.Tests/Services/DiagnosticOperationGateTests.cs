using FluentAssertions;
using PeakCan.Host.App.Services;
using Xunit;

namespace PeakCan.Host.App.Tests.Services;

public sealed class DiagnosticOperationGateTests
{
    [Fact]
    public void Only_One_Owner_At_A_Time()
    {
        var gate = new DiagnosticOperationGate();

        gate.TryAcquire(DiagnosticOperationOwner.Flash, out var flashLease).Should().BeTrue();
        gate.TryAcquire(DiagnosticOperationOwner.HilRun, out _).Should().BeFalse();

        flashLease.Dispose();
        gate.TryAcquire(DiagnosticOperationOwner.HilRun, out var runLease).Should().BeTrue();
        runLease.Dispose();
    }

    [Fact]
    public void Run_And_Trial_Are_Mutually_Exclusive()
    {
        var gate = new DiagnosticOperationGate();
        gate.TryAcquire(DiagnosticOperationOwner.HilRun, out var runLease).Should().BeTrue();

        gate.TryAcquire(DiagnosticOperationOwner.HilTrial, out _).Should().BeFalse();

        runLease.Dispose();
    }

    [Fact]
    public void Lease_Is_Idempotent_On_Dispose()
    {
        var gate = new DiagnosticOperationGate();
        gate.TryAcquire(DiagnosticOperationOwner.Flash, out var lease);

        lease.Dispose();
        lease.Dispose();

        gate.TryAcquire(DiagnosticOperationOwner.HilTrial, out var next).Should().BeTrue();
        next.Dispose();
    }

    [Fact]
    public void Stale_Lease_Dispose_Does_Not_Free_The_New_Owner()
    {
        var gate = new DiagnosticOperationGate();
        gate.TryAcquire(DiagnosticOperationOwner.Flash, out var stale);

        // 模拟「旧操作 finally 晚到」：先释放，再被新 owner 取得，旧 lease 再 Dispose 一次
        stale.Dispose();
        gate.TryAcquire(DiagnosticOperationOwner.HilRun, out var current).Should().BeTrue();

        stale.Dispose();      // 旧 lease 的第二次 Dispose 不得放掉新 owner

        gate.TryAcquire(DiagnosticOperationOwner.Flash, out _).Should().BeFalse();
        current.Dispose();
    }
}
