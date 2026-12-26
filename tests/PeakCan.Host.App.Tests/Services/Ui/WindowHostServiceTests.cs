using System.IO;
using System.Windows;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.Tests.Collections;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Ui;

/// <summary>
/// P0-2: pins <see cref="WindowHostService"/> behaviors:
/// <list type="number">
/// <item>Show registers a WindowEntry in OpenWindows with a display name;</item>
/// <item>repeated Show for the same key returns the same instance (no duplicate entry);</item>
/// <item>window close clears the cache and removes the entry;</item>
/// <item>distinct keys register independently;</item>
/// <item>Activate with no cached window is a silent no-op;</item>
/// <item>SetActive flips the entry's IsActive (menu check-state driver).</item>
/// </list>
/// WPF Window construction + events require an STA thread; the per-test
/// helper runs the body on one. The class joins <see cref="WpfAppTestCollection"/>
/// and <see cref="RunSta"/> clears any leaked <c>Application.Current</c> before
/// each body, because these cases assume the Application-less form of
/// <see cref="WindowHostService.IsAlive"/> (with an <c>Application.Current</c>
/// present it takes the strict <c>Application.Windows</c> branch, under which a
/// freshly built window — not yet in any Application — is treated as dead and
/// <c>Activate</c> silently no-ops).
/// <para>
/// The regression this guards is measured, not theorised: solo green, red once
/// WPF test classes have run first. <b>The mechanism is not fully established</b> —
/// <c>xunit.runner.json</c> sets <c>parallelizeTestCollections: false</c>, so there
/// is no parallel overlap for the collection attribute to remove; execution is
/// sequential and the failure depends on ordering plus leaked Application state.
/// Treat "join the collection + clear the leak" as the empirically green
/// configuration, not as a proof of the causal chain.
/// </para>
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class WindowHostServiceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"winhost-{Guid.NewGuid():N}");
    private readonly List<string> _files = new();

    public WindowHostServiceTests()
    {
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

    private string TempPath() => Track(Path.Combine(_tempDir, $"state-{Guid.NewGuid():N}.json"));
    private string Track(string p) { _files.Add(p); return p; }

    private static void RunSta(Action body)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            // 套件顺序泄漏：前序 WPF 测试类创建的 Application 会让 IsAlive 走
            // 严格分支，把本类新建的 Window 误判为死窗口。回到 Application-less。
            LeakedApplicationReset.CleanupLeakedApplication();
            body();
            return;
        }
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try { body(); }
            catch (Exception ex) { caught = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        LeakedApplicationReset.CleanupLeakedApplication();
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30));
        LeakedApplicationReset.CleanupLeakedApplication();
        if (thread.IsAlive)
            throw new TimeoutException("STA thread did not complete within 30 s");
        if (caught is not null) throw caught;
    }

    [Fact]
    public void Show_RegistersEntry_WithDisplayName()
    {
        RunSta(() =>
        {
            var host = new WindowHostService();

            host.Show(WindowKey.MultiFrame, () => new Window());

            host.OpenWindows.Should().HaveCount(1);
            host.OpenWindows[0].Key.Should().Be(WindowKey.MultiFrame);
            host.OpenWindows[0].DisplayName.Should().Be("批量发送");
        });
    }

    [Fact]
    public void Show_SameKeyTwice_ReturnsSameWindow_NoDuplicateEntry()
    {
        RunSta(() =>
        {
            var host = new WindowHostService();
            var first = host.Show(WindowKey.MultiFrame, () => new Window())!;

            var second = host.Show(WindowKey.MultiFrame, () => new Window())!;

            second.Should().BeSameAs(first);
            host.OpenWindows.Should().HaveCount(1);
        });
    }

    [Fact]
    public void Close_RemovesEntry_AndClearsCache()
    {
        RunSta(() =>
        {
            var host = new WindowHostService();
            var win = host.Show(WindowKey.MultiFrame, () => new Window())!;
            host.OpenWindows.Should().HaveCount(1);

            win.Close();

            host.OpenWindows.Should().BeEmpty();
            // Closed-reset: a subsequent Show builds a fresh window.
            var win2 = host.Show(WindowKey.MultiFrame, () => new Window())!;
            win2.Should().NotBeSameAs(win);
        });
    }

    [Fact]
    public void Show_TwoDistinctKeys_RegisterIndependently()
    {
        RunSta(() =>
        {
            var host = new WindowHostService();
            host.Show(WindowKey.MultiFrame, () => new Window());
            host.Show(WindowKey.BenchPanel, () => new Window());

            host.OpenWindows.Should().HaveCount(2);
            host.OpenWindows.Select(e => e.Key)
                .Should().BeEquivalentTo(new[] { WindowKey.MultiFrame, WindowKey.BenchPanel });
        });
    }

    [Fact]
    public void Activate_WithNoCachedWindow_DoesNotThrow()
    {
        RunSta(() =>
        {
            var host = new WindowHostService();
            host.Activate(WindowKey.MultiFrame); // no window ever shown
        });
    }

    [Fact]
    public void Open_ShowsAndActivates_TheWindowInOneOperation()
    {
        RunSta(() =>
        {
            var host = new WindowHostService();

            var win = host.Open(WindowKey.MultiFrame, () => new Window());

            win.IsVisible.Should().BeTrue();
            host.OpenWindows.Single().State.Should().Be(WindowEntryState.Active);
            win.Close();
        });
    }

    [Fact]
    public void Activate_AfterClose_ReopensUsingTheLastFactory()
    {
        RunSta(() =>
        {
            var host = new WindowHostService();
            var factoryCalls = 0;
            var first = host.Open(WindowKey.MultiFrame, () =>
            {
                factoryCalls++;
                return new Window();
            });

            first.Close();
            host.KnownWindows.Single().State.Should().Be(WindowEntryState.Closed);

            host.KnownWindows.Single().ActivateCommand.Execute(null);

            factoryCalls.Should().Be(2);
            host.OpenWindows.Should().ContainSingle();
            host.OpenWindows[0].State.Should().Be(WindowEntryState.Active);
            host.GetCachedForTest(WindowKey.MultiFrame).Should().NotBeSameAs(first);
            host.GetCachedForTest(WindowKey.MultiFrame)!.Close();
        });
    }

    [Fact]
    public void CloseCommand_ClosesTheCachedWindow()
    {
        RunSta(() =>
        {
            var host = new WindowHostService();
            var win = host.Open(WindowKey.MultiFrame, () => new Window());
            var entry = host.OpenWindows.Single();

            entry.CloseCommand.Execute(null);

            win.IsVisible.Should().BeFalse();
            host.OpenWindows.Should().BeEmpty();
            entry.State.Should().Be(WindowEntryState.Closed);
        });
    }

    [Fact]
    public void SetActive_UpdatesEntryIsActive()
    {
        RunSta(() =>
        {
            var host = new WindowHostService();
            host.Show(WindowKey.MultiFrame, () => new Window());
            var entry = host.OpenWindows[0];
            entry.IsActive.Should().BeFalse();

            host.SetActive(WindowKey.MultiFrame, true);

            entry.IsActive.Should().BeTrue();
            host.SetActive(WindowKey.MultiFrame, false);
            entry.IsActive.Should().BeFalse();
        });
    }

    /// <summary>
    /// §9.4 入口 <c>cmd:ActivateCommand</c>（「窗口」菜单每行的唤回命令，
    /// 定义在 <see cref="WindowEntry"/> 上）必须真的执行到宿主：窗口被缓存但
    /// 尚未显示时，Execute 该命令应让它可见。此前基线把它挂在只测几何/登记的
    /// 用例上，属于假覆盖。
    /// </summary>
    [Fact]
    public void ActivateCommand_Shows_And_Activates_The_Cached_Window()
    {
        RunSta(() =>
        {
            var host = new WindowHostService();
            var win = host.Show(WindowKey.MultiFrame, () => new Window());
            win.Should().NotBeNull();
            var entry = host.OpenWindows.Single(e => e.Key == WindowKey.MultiFrame);
            win!.IsVisible.Should().BeFalse("Show 只建窗口并登记菜单项，显示由调用方负责");

            entry.ActivateCommand.Execute(null);

            win.IsVisible.Should().BeTrue("窗口菜单的唤回命令必须把缓存窗口显示出来");
            win.Close();
        });
    }

    // ---------- P0-5: geometry persistence (ApplyStoredState / SaveState) ----------

    [Fact]
    public void ApplyStoredState_RestoresGeometry_WhenStoreHasEntry()
    {
        RunSta(() =>
        {
            var store = new WindowStateStore(NullLogger<WindowStateStore>.Instance, TempPath());
            store.Set(WindowKey.MultiFrame, new WindowStateDto(50, 60, 1100, 700, "Normal"));
            var win = new Window();

            WindowHostService.ApplyStoredState(win, WindowKey.MultiFrame, store);

            win.Width.Should().Be(1100);
            win.Height.Should().Be(700);
            win.WindowState.Should().Be(WindowState.Normal);
        });
    }

    [Fact]
    public void ApplyStoredState_NoEntry_LeavesWindowUntouched()
    {
        RunSta(() =>
        {
            var store = new WindowStateStore(NullLogger<WindowStateStore>.Instance, TempPath());
            var win = new Window { Width = 500, Height = 400 };

            WindowHostService.ApplyStoredState(win, WindowKey.MultiFrame, store);

            win.Width.Should().Be(500);
            win.Height.Should().Be(400);
        });
    }

    [Fact]
    public void Close_SavesGeometry_WhenStoreWired()
    {
        RunSta(() =>
        {
            var store = new WindowStateStore(NullLogger<WindowStateStore>.Instance, TempPath());
            var host = new WindowHostService(store);
            var win = host.Show(WindowKey.MultiFrame, () => new Window())!;
            win.Width = 900;
            win.Height = 640;
            win.Left = 20;
            win.Top = 30;

            win.Close();

            var state = store.Get(WindowKey.MultiFrame);
            state.Should().NotBeNull("closing a cached window must persist its geometry");
            state!.Width.Should().Be(900);
            state.Height.Should().Be(640);
        });
    }

    /// <summary>spec §12 第 8 条：新增的 <see cref="WindowKey.BenchPanel"/> 也要走
    /// 与 UDS/HIL 相同的几何 round-trip（几何持久化是 §4 范围第 8 项）。</summary>
    [Fact]
    public void BenchPanel_Key_RoundTrips_Geometry()
    {
        RunSta(() =>
        {
            var store = new WindowStateStore(NullLogger<WindowStateStore>.Instance, TempPath());
            var win1 = new Window { Width = 902, Height = 612, Left = 100, Top = 200 };

            WindowHostService.SaveState(win1, WindowKey.BenchPanel, store);

            // 位置断言打在持久化值上：ApplyStoredState 末尾的 ClampToVirtualScreen
            // 会把 Top 夹到屏幕高度以内（CI 常见 1024×768），断言窗口位置会随环境变红。
            var saved = store.Get(WindowKey.BenchPanel);
            saved.Should().NotBeNull();
            saved!.Width.Should().Be(902);
            saved.Height.Should().Be(612);
            saved.Left.Should().Be(100);
            saved.Top.Should().Be(200);

            var win2 = new Window();
            WindowHostService.ApplyStoredState(win2, WindowKey.BenchPanel, store);

            win2.Width.Should().Be(902);
            win2.Height.Should().Be(612);
        });
    }

    [Fact]
    public void SaveState_ThenApplyStoredState_RoundTrips()
    {
        RunSta(() =>
        {
            var store = new WindowStateStore(NullLogger<WindowStateStore>.Instance, TempPath());
            var win1 = new Window
            {
                Width = 800, Height = 600, Left = 100, Top = 200,
                WindowState = WindowState.Maximized,
            };

            WindowHostService.SaveState(win1, WindowKey.MultiFrame, store);

            var win2 = new Window();
            WindowHostService.ApplyStoredState(win2, WindowKey.MultiFrame, store);

            win2.Width.Should().Be(800);
            win2.Height.Should().Be(600);
            win2.WindowState.Should().Be(WindowState.Maximized);
        });
    }
}
