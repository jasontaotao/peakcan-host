using FluentAssertions;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// Task 6 复审 L2：完成回调登记表必须按登记时的 source 退订。
/// 用真实 <see cref="ProgressiveScatterSource"/> 的 OnCompleted 事件验证，
/// 不需要 WPF 窗口。
/// </summary>
public class ChartCompletionRegistryTests
{
    [Fact]
    public void Attach_ReplacesPreviousSource_AndDetachesOldHandler()
    {
        var registry = new ChartCompletionRegistry();
        var sourceA = new ProgressiveScatterSource();
        var sourceB = new ProgressiveScatterSource();
        var firedA = 0;
        var firedB = 0;

        registry.Attach("sig", sourceA, _ => firedA++);
        sourceA.MarkCompleted();
        firedA.Should().Be(1);

        // 同 key 换到新 source：旧 source 的 handler 必须被退订。
        registry.Attach("sig", sourceB, _ => firedB++);
        sourceA.MarkCompleted();
        firedA.Should().Be(1, "旧 source 的 handler 不能在换绑后继续触发");

        sourceB.MarkCompleted();
        firedB.Should().Be(1);
        registry.Count.Should().Be(1);
    }

    [Fact]
    public void Detach_UnsubscribesTheRegisteredSource()
    {
        var registry = new ChartCompletionRegistry();
        var source = new ProgressiveScatterSource();
        var fired = 0;

        registry.Attach("sig", source, _ => fired++);
        registry.Contains("sig").Should().BeTrue();

        registry.Detach("sig");
        registry.Contains("sig").Should().BeFalse();
        source.MarkCompleted();
        fired.Should().Be(0, "Detach 必须退订登记时绑定的 source");
    }

    [Fact]
    public void Clear_UnsubscribesEveryEntry()
    {
        var registry = new ChartCompletionRegistry();
        var sourceA = new ProgressiveScatterSource();
        var sourceB = new ProgressiveScatterSource();
        var fired = 0;

        registry.Attach("a", sourceA, _ => fired++);
        registry.Attach("b", sourceB, _ => fired++);

        registry.Clear();
        registry.Count.Should().Be(0);
        sourceA.MarkCompleted();
        sourceB.MarkCompleted();
        fired.Should().Be(0);
    }
}
