using FluentAssertions;
using PeakCan.Host.App.Workspace.Layout;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// Task 4：浮动窗口几何的纯逻辑（非 STA）。文件按 DIP 保存，
/// 恢复时按各显示器 WorkArea 夹取；完全不可见时回落主屏并报告 flag。
/// </summary>
public sealed class WorkspaceFloatingGeometryTests
{
    private sealed class Screens : IWorkspaceScreenGeometry
    {
        public IReadOnlyList<WorkspaceScreenRect> WorkAreasDip { get; init; } =
        [
            new(0, 0, 1920, 1080),
            new(1920, 0, 1920, 1080),
        ];
        public WorkspaceScreenRect PrimaryWorkAreaDip { get; init; } = new(0, 0, 1920, 1080);
    }

    [Fact]
    public void WorkArea_Clamp_And_MainFallback()
    {
        var clamped = WorkspaceFloatingGeometry.Clamp(
            1100, 100, 913.5, 557.25, new Screens(), out var fellBack);
        fellBack.Should().BeFalse();
        clamped.Left.Should().Be(1920 - 913.5);
        clamped.Top.Should().Be(100);
        clamped.Width.Should().Be(913.5);

        var offscreen = WorkspaceFloatingGeometry.Clamp(
            5000, 5000, 800, 600, new Screens(), out var fallback);
        fallback.Should().BeTrue();
        offscreen.Left.Should().Be(0);
        offscreen.Top.Should().Be(0);
    }

    [Fact]
    public void WorkArea_Fully_Offscreen_Falls_Back_To_Primary_With_Flag()
    {
        var result = WorkspaceFloatingGeometry.Clamp(
            5000, 5000, 800, 600, new Screens(), out var fellBack);

        fellBack.Should().BeTrue();
        result.Left.Should().Be(0);
        result.Top.Should().Be(0);
    }

    [Theory]
    [InlineData(1.0, 1920, 1080)]
    [InlineData(1.25, 1536, 864)]
    [InlineData(1.5, 1280, 720)]
    public void ToDip_Converts_Physical_WorkArea(double scale, double width, double height)
    {
        var dip = WorkspaceFloatingGeometry.ToDip(new(0, 0, 1920, 1080), scale);
        dip.Width.Should().Be(width);
        dip.Height.Should().Be(height);
    }
}
