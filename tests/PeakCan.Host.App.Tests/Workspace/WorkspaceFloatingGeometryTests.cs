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

    [Theory]
    [InlineData(134.67, 37.33, false)]
    [InlineData(10, 10, false)]
    [InlineData(320, 240, true)]
    [InlineData(900, 600, true)]
    [InlineData(double.NaN, 600, false)]
    public void IsUsableWindowSize_Rejects_Degenerate_Size(double width, double height, bool expected)
        => WorkspaceFloatingGeometry.IsUsableWindowSize(width, height).Should().Be(expected);

    [Fact]
    public void Default_Floating_Rect_Centers_On_Owner_And_Caps_To_Owner_Size()
    {
        var owner = new WorkspaceScreenRect(100, 50, 1280, 720);

        var rect = WorkspaceFloatingGeometry.DefaultFloatingRect(owner, new Screens());

        rect.Width.Should().Be(WorkspaceFloatingGeometry.DefaultFloatingWidth);
        rect.Height.Should().Be(WorkspaceFloatingGeometry.DefaultFloatingHeight);
        rect.Left.Should().Be(100 + (1280 - 900) / 2.0);
        rect.Top.Should().Be(50 + (720 - 600) / 2.0);
    }

    [Fact]
    public void Default_Floating_Rect_Caps_To_Small_Owner()
    {
        var owner = new WorkspaceScreenRect(0, 0, 640, 400);

        var rect = WorkspaceFloatingGeometry.DefaultFloatingRect(owner, null);

        rect.Width.Should().Be(640);
        rect.Height.Should().Be(400);
        rect.Left.Should().Be(0);
        rect.Top.Should().Be(0);
    }

    [Fact]
    public void Default_Floating_Rect_Falls_Back_To_Primary_Without_Owner()
    {
        var screens = new Screens { PrimaryWorkAreaDip = new(0, 0, 1280, 720) };

        var rect = WorkspaceFloatingGeometry.DefaultFloatingRect(null, screens);

        rect.Width.Should().Be(900);
        rect.Height.Should().Be(600);
        rect.Left.Should().Be((1280 - 900) / 2.0);
        rect.Top.Should().Be((720 - 600) / 2.0);
    }

    [Fact]
    public void Default_Floating_Rect_Clamps_When_Owner_Is_Offscreen()
    {
        var owner = new WorkspaceScreenRect(5000, 5000, 1280, 720);

        var rect = WorkspaceFloatingGeometry.DefaultFloatingRect(owner, new Screens());

        rect.Left.Should().Be(0);
        rect.Top.Should().Be(0);
    }

    [Fact]
    public void ResolveOwnerRect_Uses_Actual_Bounds_When_Normal()
    {
        var rect = WorkspaceFloatingGeometry.ResolveOwnerRect(
            isNormalState: true, 100, 50, 1280, 720, restoreBounds: null);

        rect.Should().Be(new WorkspaceScreenRect(100, 50, 1280, 720));
    }

    [Fact]
    public void ResolveOwnerRect_Uses_RestoreBounds_When_Maximized()
    {
        // 最大化时 Left/Top 是还原态坐标、ActualWidth/Height 是最大化尺寸，
        // 混用会构造出偏移的 owner 矩形；必须整体改用 RestoreBounds。
        var rect = WorkspaceFloatingGeometry.ResolveOwnerRect(
            isNormalState: false,
            left: -8, top: -8, actualWidth: 1920, actualHeight: 1040,
            restoreBounds: new WorkspaceScreenRect(320, 180, 1280, 720));

        rect.Should().Be(new WorkspaceScreenRect(320, 180, 1280, 720));
    }

    [Fact]
    public void ResolveOwnerRect_Returns_Null_When_Unusable()
    {
        WorkspaceFloatingGeometry.ResolveOwnerRect(true, 0, 0, 0, 0, null).Should().BeNull();
        WorkspaceFloatingGeometry.ResolveOwnerRect(false, 0, 0, 0, 0, null).Should().BeNull();
        WorkspaceFloatingGeometry.ResolveOwnerRect(
                false, 0, 0, 0, 0, new WorkspaceScreenRect(double.NaN, 0, 100, 100))
            .Should().BeNull();
    }
}
