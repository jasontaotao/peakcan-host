using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services.Ui;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Ui;

/// <summary>
/// P0-1: pins the core behaviors of <see cref="WindowStateStore"/>:
/// <list type="number">
/// <item>Set + LoadAsync across instances round-trips each window's state;</item>
/// <item>Get with no persisted entry returns null;</item>
/// <item>LoadAsync with a missing file leaves the store empty;</item>
/// <item>corrupt JSON is treated as empty (never throws);</item>
/// <item>oversized file is rejected (mirror RecentSessionsService 1 MB cap);</item>
/// <item>Set overwrites in place;</item>
/// <item>9a 之后落盘只写 AppShell；MultiFrame/BenchPanel 与其它旧键不得写回。</item>
/// </list>
/// Each test uses a per-test temp directory so parallel xunit execution is
/// safe and no fixture leaks into a sibling test.
/// </summary>
public sealed class WindowStateStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly List<string> _files = new();

    public WindowStateStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"winstate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            foreach (var f in _files)
                if (File.Exists(f)) File.Delete(f);
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch { /* best effort */ }
    }

    private string NewPath() => Track(Path.Combine(_tempDir, $"winstate-{Guid.NewGuid():N}.json"));

    private string Track(string p) { _files.Add(p); return p; }

    private static WindowStateStore NewStore(string path) =>
        new(NullLogger<WindowStateStore>.Instance, path);

    [Fact]
    public async Task Set_ThenLoadAcrossInstances_RoundTrips()
    {
        // Arrange
        var path = NewPath();
        var first = NewStore(path);
        first.Set(WindowKey.AppShell, new WindowStateDto(10, 20, 1200, 800, "Maximized"));

        // Act — fresh instance, LoadAsync, observe the same state.
        var second = NewStore(path);
        await second.LoadAsync(CancellationToken.None);

        // Assert
        var state = second.Get(WindowKey.AppShell);
        state.Should().NotBeNull();
        state!.Left.Should().Be(10);
        state.Top.Should().Be(20);
        state.Width.Should().Be(1200);
        state.Height.Should().Be(800);
        state.State.Should().Be("Maximized");
    }

    [Fact]
    public void Get_WhenNoEntry_ReturnsNull()
    {
        // Arrange / Act
        var store = NewStore(NewPath());

        // Assert
        store.Get(WindowKey.AppShell).Should().BeNull();
    }

    [Fact]
    public void IsPersisted_DeclaresTheGlobalWindowBoundary()
    {
        var store = NewStore(NewPath());

        store.IsPersisted(WindowKey.AppShell).Should().BeTrue();
        store.IsPersisted(WindowKey.MultiFrame).Should().BeFalse();
        store.IsPersisted(WindowKey.BenchPanel).Should().BeFalse();
    }

    [Fact]
    public async Task Load_WhenFileMissing_LeavesStoreEmpty()
    {
        // Arrange / Act
        var store = NewStore(NewPath());
        await store.LoadAsync(CancellationToken.None);

        // Assert
        store.Get(WindowKey.AppShell).Should().BeNull();
    }

    [Fact]
    public async Task Load_WhenFileCorrupt_TreatsAsEmpty_DoesNotThrow()
    {
        // Arrange
        var path = NewPath();
        File.WriteAllText(path, "{ this is not valid json ]");

        // Act
        var store = NewStore(path);
        await store.LoadAsync(CancellationToken.None);

        // Assert
        store.Get(WindowKey.AppShell).Should().BeNull();
    }

    [Fact]
    public async Task Load_WhenFileExceedsSizeCap_TreatsAsEmpty()
    {
        // Arrange: > 1 MB of garbage at the persisted path.
        var path = NewPath();
        File.WriteAllText(path, new string('x', 2 * 1024 * 1024));

        // Act
        var store = NewStore(path);
        await store.LoadAsync(CancellationToken.None);

        // Assert
        store.Get(WindowKey.AppShell).Should().BeNull();
    }

    [Fact]
    public async Task Load_Then_Set_Rewrites_File_With_AppShell_Only()
    {
        // 旧文件可能同时含 AppShell、已迁移键和更早的退役键；任何一次落盘后
        // window-state.json 必须只剩 AppShell。
        var path = NewPath();
        File.WriteAllText(path, """
        {
          "version":"window-state/v1",
          "windows":{
            "AppShell":{"left":0,"top":0,"width":1280,"height":720,"state":"Normal"},
            "MultiFrame":{"left":1,"top":2,"width":800,"height":600,"state":"Normal"},
            "BenchPanel":{"left":3,"top":4,"width":900,"height":700,"state":"Normal"},
            "LegacyPopup":{"left":5,"top":6,"width":300,"height":200,"state":"Normal"}
          }
        }
        """);
        var store = NewStore(path);
        await store.LoadAsync(CancellationToken.None);

        store.Set(WindowKey.AppShell, new WindowStateDto(10, 20, 1000, 800, "Normal"));

        var json = File.ReadAllText(path);
        json.Should().Contain("AppShell");
        json.Should().NotContain("MultiFrame");
        json.Should().NotContain("BenchPanel");
        json.Should().NotContain("LegacyPopup", "9a 之后只有 AppShell 归 WindowStateStore 持久化");
    }

    [Fact]
    public async Task Set_Persists_AppShell_And_Filters_Retired_Keys()
    {
        // 工作区特性启用后 MultiFrame/BenchPanel 已迁入工作区：内存里仍可读（惰性数据），
        // 但保存时必须过滤，避免把旧键重新写回文件。
        var path = NewPath();
        var store = NewStore(path);
        store.Set(WindowKey.MultiFrame, new WindowStateDto(1, 2, 1100, 700, "Normal"));
        store.Set(WindowKey.BenchPanel, new WindowStateDto(3, 4, 900, 600, "Normal"));

        // Act — 同一键覆盖写，另一个旧键保持原值（只在内存中）。
        store.Set(WindowKey.AppShell, new WindowStateDto(5, 6, 1150, 720, "Maximized"));
        store.Set(WindowKey.AppShell, new WindowStateDto(7, 8, 1280, 800, "Normal"));

        // Assert
        store.Get(WindowKey.AppShell).Should().BeEquivalentTo(
            new WindowStateDto(7, 8, 1280, 800, "Normal"));
        store.Get(WindowKey.MultiFrame).Should().BeEquivalentTo(
            new WindowStateDto(1, 2, 1100, 700, "Normal"),
            "过滤只作用于落盘；读入的旧键仍是惰性内存数据");

        var json = File.ReadAllText(path);
        json.Should().Contain("AppShell");
        json.Should().NotContain("MultiFrame", "已迁入工作区的旧键不得再写回");
        json.Should().NotContain("BenchPanel");

        var reloaded = NewStore(path);
        await reloaded.LoadAsync(CancellationToken.None);
        reloaded.Get(WindowKey.AppShell).Should().BeEquivalentTo(
            new WindowStateDto(7, 8, 1280, 800, "Normal"));
        reloaded.Get(WindowKey.MultiFrame).Should().BeNull();
    }

    [Fact]
    public async Task Remove_Drops_Migrated_Keys_And_Persists_AppShell_Only()
    {
        var path = NewPath();
        File.WriteAllText(path, """
        {
          "version":"window-state/v1",
          "windows":{
            "AppShell":{"left":0,"top":0,"width":1280,"height":720,"state":"Normal"},
            "MultiFrame":{"left":1,"top":2,"width":800,"height":600,"state":"Normal"},
            "BenchPanel":{"left":3,"top":4,"width":900,"height":700,"state":"Normal"}
          }
        }
        """);
        var store = NewStore(path);
        await store.LoadAsync(CancellationToken.None);

        store.Remove(WindowKey.MultiFrame);
        store.Remove(WindowKey.BenchPanel);
        store.Set(WindowKey.AppShell, new WindowStateDto(10, 20, 1000, 800, "Normal"));

        var json = File.ReadAllText(path);
        json.Should().Contain("AppShell");
        json.Should().NotContain("MultiFrame");
        json.Should().NotContain("BenchPanel");
    }

    [Fact]
    public async Task Set_PersistsToDisk_Immediately()
    {
        // Arrange
        var path = NewPath();
        var store = NewStore(path);

        // Act
        store.Set(WindowKey.AppShell, new WindowStateDto(0, 0, 1280, 720, "Normal"));

        // Assert — file exists with the entry (atomic tmp+rename path
        // exercised); a fresh instance that loads sees it without an
        // explicit save call.
        File.Exists(path).Should().BeTrue();
        var reloaded = NewStore(path);
        await reloaded.LoadAsync(CancellationToken.None);
        var state = reloaded.Get(WindowKey.AppShell);
        state.Should().NotBeNull();
        state!.Width.Should().Be(1280);
    }

    [Fact]
    public async Task Load_WhenJsonContainsTraceViewerKey_TreatsItAsOrphan()
    {
        // 8a：WindowKey.TraceViewer 已退役，但旧 window-state.json 里可能仍留着
        // 同名键。它必须被当作惰性数据读入，不能连累整个文件解析失败。
        var path = NewPath();
        File.WriteAllText(path, """
        {
          "version": "window-state/v1",
          "windows": {
            "TraceViewer": { "left": 1, "top": 2, "width": 1200, "height": 800, "state": "Normal" },
            "AppShell": { "left": 0, "top": 0, "width": 1280, "height": 720, "state": "Normal" }
          }
        }
        """);
        var store = NewStore(path);

        await store.LoadAsync(CancellationToken.None);

        store.Get(WindowKey.AppShell).Should().NotBeNull("旧键只是惰性数据，不得让整个文件解析失败");
        // TraceViewer 已不是合法枚举值；Get 只能通过现有 key 查询，故断言其它键可读即可。
    }
}
