using FluentAssertions;
using PeakCan.Host.App.Services.Measurement;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Measurement;

/// <summary>
/// 全局写闸门（总 spec §6.3 / §2.3）。
/// <para>
/// §6.3 原文：「禁止新的写请求；已经在途的单次写入按领域规则完成或安全中止，并显示结果。」
/// 闸门关 → 拒绝新写；<see cref="WriteGate.Suspend"/> → 放行安全停止流程自己的写
/// （否则停止流程被自己锁死，与「安全中止」相反）。
/// </para>
/// </summary>
public class WriteGateTests
{
    [Fact]
    public void Allows_Write_By_Default()
    {
        var gate = new WriteGate();

        gate.IsClosed.Should().BeFalse("默认状态不拦任何写");
        gate.AllowsWrite.Should().BeTrue();
    }

    [Fact]
    public void Close_Rejects_New_Writes()
    {
        var gate = new WriteGate();

        gate.Close();

        gate.IsClosed.Should().BeTrue("Stop 执行期间闸门必须关闭（§6.3）");
        gate.AllowsWrite.Should().BeFalse("关闭后新写请求被拒绝");
    }

    [Fact]
    public void Open_Restores_Writes()
    {
        var gate = new WriteGate();
        gate.Close();

        gate.Open();

        gate.AllowsWrite.Should().BeTrue("Stop 完成后必须恢复写，否则用户再也发不出帧");
    }

    [Fact]
    public void Close_And_Open_Are_Idempotent()
    {
        var gate = new WriteGate();

        gate.Close();
        gate.Close();
        gate.IsClosed.Should().BeTrue();

        gate.Open();
        gate.Open();
        gate.AllowsWrite.Should().BeTrue();
    }

    [Fact]
    public void Suspend_Lets_The_Safe_Stop_Flow_Write_While_Closed()
    {
        // 关键语义：关闭闸门后，各领域的安全停止流程（刷写中止、UDS 收尾）
        // 仍要能写总线——拦掉它们就不是「安全中止」了（§6.3）。
        var gate = new WriteGate();
        gate.Close();

        using (gate.Suspend())
        {
            gate.AllowsWrite.Should().BeTrue("安全停止流程必须能写");
            gate.IsClosed.Should().BeTrue("豁免不等于闸门打开，用户的新写仍被拒绝");
        }

        gate.AllowsWrite.Should().BeFalse("豁免窗口结束后回到关闭状态");
    }

    [Fact]
    public void Suspend_Is_Reentrant()
    {
        // 参与者可能嵌套调用（例如刷写的 StopAsync 内部又触发一层停止）。
        var gate = new WriteGate();
        gate.Close();

        using (gate.Suspend())
        {
            using (gate.Suspend())
            {
                gate.AllowsWrite.Should().BeTrue();
            }
            gate.AllowsWrite.Should().BeTrue("外层豁免未释放，仍应放行");
        }

        gate.AllowsWrite.Should().BeFalse("两层都释放后才回到关闭");
    }

    [Fact]
    public void Suspend_Dispose_Is_Idempotent()
    {
        var gate = new WriteGate();
        gate.Close();

        var lease = gate.Suspend();
        lease.Dispose();
        lease.Dispose();   // 二次释放不得把计数减成负数

        gate.AllowsWrite.Should().BeFalse();
    }

    [Fact]
    public void Suspend_On_An_Open_Gate_Is_Harmless()
    {
        var gate = new WriteGate();

        using (gate.Suspend())
        {
            gate.AllowsWrite.Should().BeTrue();
        }

        gate.AllowsWrite.Should().BeTrue("闸门本来就没关，豁免释放后仍允许写");
    }
}
