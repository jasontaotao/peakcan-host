using System.IO;
using System.Xml.Linq;
using FluentAssertions;
using Xunit;

namespace PeakCan.Host.App.Tests.Architecture;

/// <summary>
/// 主程序 PerMonitorV2 manifest 的护栏。
/// <para>
/// 工作台停靠（总 spec §12.1）要求多显示器 / 混合 DPI 下窗口按所在屏缩放渲染。
/// 该行为完全依赖 csproj 里的 <c>ApplicationManifest</c> 与 app.manifest 的 DPI 声明；
/// 删掉任一处，所有业务测试仍会绿，DPI 会静默退回 SystemAware。本测试把这条
/// 依赖变成可执行的失败条件。
/// </para>
/// <para>
/// 这里只校验「声明存在且被引用」，不校验运行时 DPI 行为——后者需要双屏人工验收（H4）。
/// </para>
/// </summary>
public sealed class PerMonitorV2ManifestTests
{
    private static readonly string Root = FindRepoRoot();

    private static string AppDir => Path.Combine(Root, "src", "PeakCan.Host.App");
    private static string ManifestPath => Path.Combine(AppDir, "app.manifest");
    private static string CsprojPath => Path.Combine(AppDir, "PeakCan.Host.App.csproj");

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("找不到 PeakCan.Host.slnx");
    }

    [Fact]
    public void App_Manifest_Exists()
    {
        File.Exists(ManifestPath).Should().BeTrue(
            $"主程序缺少 app.manifest（{ManifestPath}），PerMonitorV2 会静默失效");
    }

    [Fact]
    public void App_Manifest_Declares_PerMonitorV2()
    {
        var doc = XDocument.Load(ManifestPath);

        var dpiAware = doc.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "dpiAware");
        dpiAware.Should().NotBeNull("manifest 必须声明 dpiAware");
        dpiAware!.Value.Trim().Should().Be("true/pm",
            "dpiAware 必须是 true/pm（PerMonitor 的旧式键）");

        var dpiAwareness = doc.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "dpiAwareness");
        dpiAwareness.Should().NotBeNull("manifest 必须声明 dpiAwareness");
        dpiAwareness!.Value.Trim().Should().Be("PerMonitorV2",
            "dpiAwareness 必须是 PerMonitorV2");
    }

    [Fact]
    public void Csproj_References_App_Manifest()
    {
        var csproj = File.ReadAllText(CsprojPath);

        // 允许 <ApplicationManifest>app.manifest</ApplicationManifest>（含前后空白/属性）。
        csproj.Should().Contain("app.manifest",
            "csproj 必须通过 <ApplicationManifest> 引用 app.manifest，否则 manifest 不会嵌入 exe");
        csproj.Should().Contain("<ApplicationManifest>",
            "csproj 缺少 <ApplicationManifest> 元素");
    }
}
