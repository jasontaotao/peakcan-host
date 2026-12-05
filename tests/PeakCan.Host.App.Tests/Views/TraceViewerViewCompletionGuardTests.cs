using FluentAssertions;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using ScottPlot;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// Task 6 复审 M3 / M2：TraceViewerView 的完成回调守卫与首帧拟合是纯逻辑，
/// 不需要真实 WebView2 或 WPF 窗口即可钉住。
/// </summary>
public class TraceViewerViewCompletionGuardTests
{
    [Theory]
    [InlineData(true, false, true)]   // 首次新增 Scatter：必须挂接
    [InlineData(true, true, true)]    // 新增且已登记：仍然挂接（以新增为准）
    [InlineData(false, false, true)]  // 已有曲线但 handler 缺失：补挂
    [InlineData(false, true, false)]  // 重挂载且已登记：跳过，避免重复订阅
    public void ShouldAttachCompletion_TruthTable(bool addedScatter, bool alreadyTracked, bool expected)
    {
        TraceViewerView.ShouldAttachCompletion(addedScatter, alreadyTracked)
            .Should().Be(expected);
    }

    [Fact]
    public void SecondLoad_WithExistingHandler_DoesNotAttachAgain()
    {
        // 连续两次 Loaded：第二次 addedScatter=false、handler 已登记 → 不重复挂接。
        TraceViewerView.ShouldAttachCompletion(addedScatter: false, alreadyTracked: true)
            .Should().BeFalse();
    }

    [Fact]
    public void ApplyCompletionFit_RefitsXToFullData_AndKeepsExactY()
    {
        var source = new ProgressiveScatterSource();
        for (var i = 0; i < 10; i++)
        {
            source.AddPoint(i * 0.01, Math.Sin(i * 0.05) * 10.0);
        }

        var plot = new Plot();
        plot.Add.Scatter(source);
        // 模拟首次 PopulatePlot 时的 AutoScale：此时只有前缀点。
        plot.Axes.AutoScale();
        var partial = plot.Axes.GetLimits();
        partial.Right.Should().BeLessThan(1.0,
            "前缀点的 X 范围不到完整数据的 1.99");

        // 模拟渐进填充完成：补齐剩余点后再做完成拟合。
        for (var i = 10; i < 200; i++)
        {
            source.AddPoint(i * 0.01, Math.Sin(i * 0.05) * 10.0);
        }

        source.MaxRenderIndex = 200;
        source.MarkCompleted();

        TraceViewerView.ApplyCompletionFit(plot, yMin: -8.0, yMax: 8.0, fitX: true);

        var fitted = plot.Axes.GetLimits();
        fitted.Left.Should().BeLessThanOrEqualTo(0.0,
            "完整数据的 X 最小值是 0，视口必须覆盖它");
        fitted.Right.Should().BeGreaterThanOrEqualTo(1.99,
            "完整数据的 X 最大值是 1.99，视口必须覆盖它");
        fitted.Bottom.Should().Be(-8.0);
        fitted.Top.Should().Be(8.0);
    }
}
