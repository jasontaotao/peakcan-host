using System.Windows;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.App.Composition;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.Views;
using PeakCan.Host.App.Windows;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class AppShellViewModel
{
    // ====================================================================
    // P1-6 (D5 入口语义规则): 需要与主界面持续并看 → 常驻面板/tab；独立生命周期
    // /高密度工作区/大工具 → 窗口。当前映射：
    //   主区域 tab   : 追踪 / DBC / 回放（低频任务）
    //   右侧常驻面板  : 发送 / 信号 / 统计（高频实时，永远与追踪同屏）
    //   独立窗口      : Trace Viewer / UDS / Multi-frame / ECU 脚本编辑器 / HIL
    //   模态对话框    : DbcTreePicker（picker，不属窗口类）；连接设置（P1-2）
    // 新增 surface 时先按此规则归类，再决定放哪。
    // ====================================================================

    // Flow B: View navigation (v3.11.1 PATCH M3 + earlier patches).
    // Methods moved verbatim from AppShellViewModel.cs.
    //
    // Cross-flow callers (stay as plain calls via partial-class visibility):
    //   - Tab Show* methods -> Selected{Main,Right}TabIndex (P1-5 dual TabControl)
    //   - Window Show* methods -> WindowHostService.Show (P0-3)
    //   - ShowTraceViewer -> _traceViewerFactory() (v3.x session-state extraction)
    //   - ShowTraceViewer -> Application.Current?.MainWindow (WPF dispatcher)
    //
    // [RelayCommand] attributes MUST travel with their methods.

    // 主区域按稳定视图 ID 导航（§4.1）；索引只作为内部实现细节存在于
    // FindMainTabIndexByViewTypeId 里。
    [RelayCommand]
    private void ShowTrace() => TryNavigate("trace");

    [RelayCommand]
    private void ShowDbc() => TryNavigate("dbc");

    [RelayCommand]
    private void ShowSend()
    {
        // 2a：先改下标（会触发 OnShellPropertyChanged → 激活 send），再显式发一次意图。
        // 后者是必需的：若 SelectedRightTabIndex 恰好已经是 0（例如刚打开过信号曲线，
        // 下标停在发送上），赋值同值不发 PropertyChanged，光靠下标就切不过去。
        // Activate 对 Visible 状态幂等，多激活一次没有副作用。
        SelectedRightTabIndex = FindRightTabIndexByViewTypeId("send");
        ViewActivated?.Invoke("send");
    }

    [RelayCommand]
    private void ShowSignals()
    {
        // §3.7：信号菜单 / Ctrl+Shift+2 是复合入口——2a 把 Signal 拆成 data/graphics 后，
        // 必须同时打开两个视图，否则「全部绘图 / 取消绘图 / 导出 CSV / 统计」失去旧入口。
        //
        // 顺序有讲究：两个视图同属右栏标签组，**最后激活的那个成为可见标签**。
        // 必须先 graphics 后 data——data 是右栏 Tab 序列里的那一项，
        // SelectedRightTabIndex 指向它；若 graphics 最后激活，停靠树显示的标签
        // 与 VM 的选中索引就分叉了（graphics 不在 RightTabs 里，激活回写找不到它，
        // 索引会停在 data 上），菜单与界面各说各话。
        SelectedRightTabIndex = FindRightTabIndexByViewTypeId("signal.data");
        ViewActivated?.Invoke("signal.graphics");
        ViewActivated?.Invoke("signal.data");
    }

    /// <summary>只打开曲线视图（2a 新增的独立菜单项）。</summary>
    [RelayCommand]
    private void ShowSignalGraphics() => ViewActivated?.Invoke("signal.graphics");

    /// <summary>2c §3.1：再开一个追踪实例。上限与拒绝原因由控制器给出。</summary>
    [RelayCommand]
    private void AddTraceInstance() => RaiseViewInstanceRequested(ViewInstanceRequestKind.AddTrace);

    /// <summary>2c §3.6：把当前活动的追踪实例从工作区移除（区别于隐藏）。</summary>
    [RelayCommand(CanExecute = nameof(CanRemoveActiveTraceInstance))]
    private void RemoveActiveTraceInstance()
        => RaiseViewInstanceRequested(ViewInstanceRequestKind.RemoveActiveTrace);

    private bool CanRemoveActiveTraceInstance() => ActiveTraceInstanceId is not null;

    [RelayCommand]
    private void ShowStats()
    {
        // 与 ShowSend 同理：下标赋值同值时不发通知，必须显式发一次意图。
        SelectedRightTabIndex = FindRightTabIndexByViewTypeId("stats");
        ViewActivated?.Invoke("stats");
    }

    [RelayCommand]
    private void ShowUds()
    {
        // v3.11.3 PATCH: UDS migrated from an in-place UserControl tab to
        // a separate non-modal Window. Mirrors the v3.9.1 PATCH B1 + v3.11.1
        // PATCH M3 secondary-window precedent established by ShowTraceViewer:
        // factory + cache lifecycle owned by ViewSwitcher.ShowWindow
        // (auto Closed-reset); Owner + Show/Activate owned by the caller
        // (Application.Current.MainWindow only resolves inside App.OnStartup's
        // STA context).
        //
        // Behaviour parity with the pre-PATCH UserControl path:
        // - First Show creates the window from the factory.
        // - Second Show reuses the cached instance (window position + size +
        //   SelectedDid + Did/Routine/Dtc selections all preserved).
        // - Closing the window clears the cache so the next Show opens fresh.
        // - Closing AppShell cascade-closes the UDS window via the Owner
        //   assignment below (mirrors ShowTraceViewer at line 681).
        // P1 防事故：把 shell 的弹窗通道交给窗口，关窗时若正在刷写要能发确认。
        var win = _windowHost.Show(WindowKey.Uds, () => new UdsWindow
        {
            DataContext = _udsViewModel,
            Prompt = _messageBoxPrompt,
        });
        if (win is null) return; // factory produced an already-closed window

        if (!win.IsVisible)
        {
            win.Show();
        }
        else
        {
            // Already shown — bring to the foreground instead of re-activating
            // (which on Windows flashes the taskbar icon for an already-visible
            // window and looks like a bug). Same precedent as ShowTraceViewer.
            win.Activate();
        }
    }

    [RelayCommand]
    private void ShowReplay() => TryNavigate("replay");

    [RelayCommand]
    private void OpenMultiFrame()
    {
        // v2.1.7 PATCH: Multi-frame send window from the AppShell View
        // menu. Closes the v2.1.0 MINOR Pattern A2 orphan — the window
        // + VM were fully built and SendView held a button to open it,
        // but AppShell had no menu route. Each menu click opens a fresh
        // window instance pointing at the shared singleton VM (matches
        // SendViewModel's lazy-show pattern; if both menus are used,
        // two independent windows coexist — acceptable for this PATCH;
        // window-state consolidation is a separate refactor).
        // v3.11.1 PATCH M3 spec notes OpenMultiFrame as one of the 3
        // secondary-window commands using the ShowWindow path, but the
        // current behaviour opens a FRESH window on every click (no
        // cache) — preserving that semantics here means a plain
        // factory invocation is correct. If a future PATCH wants to
        // cache the window, swap to ViewSwitcher.ShowWindow with a
        // nullable cache field (matches the Trace Viewer precedent).
        // P0-3: 统一走 WindowHostService —— AppShell 与 SendView 两个入口现在
        // 共享同一单例缓存（此前 AppShell 每次新建、SendView 缓存，可并存两个窗口）。
        var win = _windowHost.Show(WindowKey.MultiFrame, () => new MultiFrameSendWindow(_multiFrameSendViewModel));
        if (win is null) return;

        if (!win.IsVisible)
            win.Show();
        else
            win.Activate();
    }

    [RelayCommand]
    private void ShowHil()
    {
        // Sprint 3: HIL testing panel (offline trace-replay + hardware-in-the-loop)
        // P0-3: HIL 迁独立窗口 —— 测试执行时需与主窗口 Trace 并排观察数据链路
        // 层通讯（user 2026-08-14 判定）。HilWindow 承载原 HilView。
        var win = _windowHost.Show(WindowKey.Hil, () => new HilWindow(_hilPanelStateStore) { DataContext = _hilViewModel });
        if (win is null) return;

        if (!win.IsVisible)
            win.Show();
        else
            win.Activate();
    }

    [RelayCommand]
    private void ShowBenchPanel()
    {
        // Task 18：台架面板（spec §5.1）。独立非模态窗口，与 UDS/HIL 同款
        // WindowHostService 生命周期；窗口关闭 = 停周期（OnWindowClosed），
        // VM singleton 保留卡片/值/武装，重新开窗显示停止态。
        if (_benchPanelViewModel is not { } benchVm) return;

        var win = _windowHost.Show(WindowKey.BenchPanel, () =>
        {
            var w = new BenchPanelWindow { DataContext = benchVm };
            w.Closed += (_, _) => benchVm.OnWindowClosed();
            return w;
        });
        if (win is null) return;

        if (!win.IsVisible)
            win.Show();
        else
            win.Activate();
    }

    [RelayCommand]
    private void ShowTraceViewer()
    {
        // v3.0 MINOR Task 7: Trace Viewer non-modal window from the
        // AppShell View menu. Closes the v3.0 Pattern A orphan —
        // TraceViewerView + TraceViewerViewModel + ITraceViewerService
        // were all built in Tasks 1-6 but AppShell had no menu route.
        // **No bus writes**: this is a read-only inspection surface
        // over the loaded ASC + optional DBC. Reuses the OpenMultiFrame
        // lazy-cached-window pattern (each menu click re-shows the
        // cached window; closing resets the reference so the next
        // click opens a fresh window). The window is non-modal and not
        // owned by AppShell so the user can keep the ASC open while
        // interacting with the main tabs.
        // v3.11.1 PATCH M3: factory + cache lifecycle extracted into
        // ViewSwitcher.ShowWindow. The helper wires the Closed-reset
        // automatically (v3.9.1 PATCH B1 pattern) so the explicit
        // Closed subscription is gone. Owner assignment + Show/Activate
        // stay here because they need Application.Current.MainWindow,
        // which only resolves inside App.OnStartup's STA context.
        // P0-3: 生命周期统一走 WindowHostService（缓存/Closed 重置/Owner/IsAlive
        // 均内置于 service.Show，含 v3.16.6 死窗口防御）。会话级状态在
        // ITraceSessionService，窗口级状态随窗口实例。
        var win = _windowHost.Show(WindowKey.TraceViewer, () => new TraceViewerView(_traceViewerFactory()));
        if (win is null) return; // factory produced an already-closed window

        if (!win.IsVisible)
        {
            win.Show();
        }
        else
        {
            // Already shown — bring to the foreground instead of
            // re-activating (which on Windows flashes the taskbar
            // icon for an already-visible window and looks like a bug).
            win.Activate();
        }
    }

    // --- ECU Script Editor 独立窗口 ---

    [RelayCommand]
    private void ShowEcuScriptEditor()
    {
        var win = _windowHost.Show(WindowKey.EcuScriptEditor, () =>
        {
            var w = new EcuScriptEditorWindow(_ecuScriptEditorViewModel);
            _ecuScriptEditorViewModel.LoadInitialPath(_hilViewModel.EcuScriptPath);
            w.Closed += (_, _) => _ecuScriptEditorViewModel.Reset();
            return w;
        });
        if (win is null) return;

        if (!win.IsVisible)
            win.Show();
        else
            win.Activate();
    }

    private void OnOpenEcuEditorRequested() => ShowEcuScriptEditorCommand.Execute(null);
}

