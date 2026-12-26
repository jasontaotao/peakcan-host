using FluentAssertions;
using PeakCan.Host.App.Services.Measurement;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Measurement;

/// <summary>
/// <see cref="StopReport.Summary"/> 的文案规则（总 spec §6.3 三态聚合 / §11.6）。
/// <para>
/// 这些断言盯的是「用户读到的是什么」。汇总文字是全局 Stop 唯一的反馈，
/// 说错等于骗人——尤其是「部分停止」被说成「全部已停止」。
/// </para>
/// </summary>
public class StopReportTests
{
    private static StopOutcome Outcome(string name, StopStatus status, string? detail = null)
        => new(name, name, status, detail);

    [Fact]
    public void Empty_Report_Says_Nothing_To_Stop()
    {
        StopReport.Empty.Summary.Should().Be("没有需要停止的任务");
    }

    [Fact]
    public void All_Stopped_Says_Stopped_N()
    {
        var report = new StopReport(
            [Outcome("a", StopStatus.Stopped), Outcome("b", StopStatus.Stopped)]);

        report.Summary.Should().Be("已停止 2 项");
    }

    [Fact]
    public void Partial_With_No_Fully_Stopped_Has_An_Antecedent()
    {
        // M2：最常见的 Stop 汇总以「其中 N 项部分停止」开头，但前面没有
        // 「已停止 0 项」这种先行词——用户读到「其中」会问「其中什么」。
        var report = new StopReport(
            [Outcome("can", StopStatus.PartiallyStopped, "硬件仍连接")]);

        report.Summary.Should().NotStartWith("其中",
            "「其中」必须有所指，否则是无头文案（M2）");
        report.Summary.Should().Contain("can");
        report.Summary.Should().Contain("硬件仍连接");
    }

    [Fact]
    public void Failed_With_No_Stopped_Has_An_Antecedent()
    {
        var report = new StopReport(
            [Outcome("flash", StopStatus.Failed, "中止失败")]);

        report.Summary.Should().NotStartWith("其中");
        report.Summary.Should().Contain("flash");
        report.Summary.Should().Contain("中止失败");
    }

    [Fact]
    public void Partial_Never_Claims_Everything_Stopped()
    {
        var report = new StopReport(
            [Outcome("ok", StopStatus.Stopped), Outcome("can", StopStatus.PartiallyStopped, "硬件仍连接")]);

        report.Summary.Should().NotContain("全部已停止",
            "存在部分停止时不得说「全部已停止」（§6.3）");
        report.Summary.Should().Contain("部分停止");
    }

    [Fact]
    public void Counts_Still_Running_And_Kept_Connection_Separately()
    {
        var report = new StopReport(
        [
            new StopOutcome("ok", "ok", StopStatus.Stopped, null),
            new StopOutcome("script", "脚本", StopStatus.PartiallyStopped, "仍在收尾", StillRunning: true),
            new StopOutcome("can", "CAN 采集", StopStatus.PartiallyStopped, "硬件仍连接", KeptConnection: true),
            new StopOutcome("flash", "刷写", StopStatus.Failed, "中止失败"),
        ]);

        report.StoppedCount.Should().Be(1);
        report.StillRunningCount.Should().Be(1);
        report.KeptConnectionCount.Should().Be(1);
        report.FailedCount.Should().Be(1);
        report.HasKeptConnection.Should().BeTrue();
        report.Summary.Should().Contain("已停止 1 项");
        report.Summary.Should().Contain("仍在运行");
        report.Summary.Should().Contain("保留连接");
        report.Summary.Should().Contain("失败 1 项");
    }

    [Fact]
    public void All_Three_States_Are_Reported()
    {
        var report = new StopReport(
        [
            Outcome("ok", StopStatus.Stopped),
            Outcome("can", StopStatus.PartiallyStopped, "硬件仍连接"),
            Outcome("flash", StopStatus.Failed, "中止失败"),
        ]);

        report.Summary.Should().Contain("已停止 1 项");
        report.Summary.Should().Contain("部分停止");
        report.Summary.Should().Contain("失败");
    }
}
