using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.App.Composition;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.Views;
using PeakCan.Host.App.Workspace.Registry;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class AppShellViewModel
{
    // ====================================================================
    // P1-6 (D5 入口语义规则): 需要与主界面持续并看 → 常驻面板/tab；独立生命周期
    // /高密度工作区/大工具 → 窗口。当前映射：
    //   主区域 tab   : 追踪 / DBC / 回放 / 台架（低频任务）
    //   右侧常驻面板  : 发送（含批量）/ 信号 / 统计（高频实时，永远与追踪同屏）
    //   独立窗口      : （Trace Viewer / UDS / HIL / ECU 编辑器均已迁入工作区视图）
    //   模态对话框    : DbcTreePicker（picker，不属窗口类）；连接设置（P1-2）
    // 新增 surface 时先按此规则归类，再决定放哪。
    // ====================================================================

    // Flow B: View navigation (v3.11.1 PATCH M3 + earlier patches).
    // Methods moved verbatim from AppShellViewModel.cs.
    //
    // Cross-flow callers (stay as plain calls via partial-class visibility):
    //   - Tab Show* methods -> Selected{Main,Right}TabIndex (P1-5 dual TabControl)
    //   - Window Show* methods -> WindowHostService.Show (P0-3)
    //   - ShowTraceViewer -> ViewActivated("traceviewer")（工作区视图，第 8 批）
    //
    // [RelayCommand] attributes MUST travel with their methods.

    /// <summary>「视图」菜单的分组。dock 初始化后由壳写入目录派生结果。</summary>
    [ObservableProperty]
    private IReadOnlyList<ViewMenuGroup> _viewMenuGroups = [];

    /// <summary>Ctrl+K 快速切换入口，由壳负责创建短生命周期窗口。</summary>
    internal event Action? CommandPaletteRequested;

    [RelayCommand]
    private void OpenCommandPalette() => CommandPaletteRequested?.Invoke();

    /// <summary>
    /// 构建当前壳可发现的视图、窗口和高频动作。命令面板只持有 ICommand，
    /// 不复制业务执行逻辑，菜单与快捷键仍共享原有命令。
    /// </summary>
    internal IReadOnlyList<CommandPaletteItem> BuildCommandPaletteItems()
    {
        var items = new List<CommandPaletteItem>();

        foreach (var group in ViewMenuGroups)
        {
            foreach (var view in group.Views)
            {
                items.Add(new CommandPaletteItem(
                    $"view:{view.ViewTypeId}",
                    view.Title,
                    group.Title,
                    view.ShortcutText ?? "",
                    OpenViewCommand,
                    view.ViewTypeId));
            }
        }

        foreach (var entry in _windowHost.KnownWindows)
        {
            items.Add(new CommandPaletteItem(
                $"window:{entry.Key}",
                entry.DisplayName,
                "窗口",
                "",
                entry.ActivateCommand,
                Detail: entry.StateText));
        }

        items.Add(new CommandPaletteItem(
            "action:connection-settings", "设备设置", "工具", "",
            OpenConnectionSettingsCommand));
        items.Add(new CommandPaletteItem(
            "action:connect", "连接设备", "连接", "",
            ConnectCommand));
        items.Add(new CommandPaletteItem(
            "action:disconnect", "断开设备", "连接", "",
            DisconnectCommand));
        items.Add(new CommandPaletteItem(
            "action:recording", "显示或隐藏录制", "采集", "Ctrl+R",
            ToggleRecordingPanelCommand));
        items.Add(new CommandPaletteItem(
            "action:secoc", "SecOC 设置", "工具", "",
            OpenSecOcSettingsCommand));

        return items;
    }

    /// <summary>dock 初始化后由壳写入；非空时用于把未知 ID 从静默失败变成状态栏上报。</summary>
    internal IReadOnlySet<string> KnownViewTypeIds { get; set; } =
        new HashSet<string>(StringComparer.Ordinal);

    /// <summary>供测试注入不存在的目录；生产固定指向真实日志目录。</summary>
    internal Func<string> LogDirectoryProvider { get; set; } = () => Services.AppLogPaths.LogDirectory;

    /// <summary>
    /// 「视图」菜单的统一打开入口。分派规则必须与现有 ShowXxxCommand 等价：
    /// 主标签视图走 TrySelectMainTab（保留「已隐藏」提示），右栏视图同步下标，
    /// 其余发 ViewActivated。
    /// </summary>
    [RelayCommand]
    private void OpenView(string? viewTypeId)
    {
        if (string.IsNullOrWhiteSpace(viewTypeId))
        {
            StatusMessage = "未知视图：<空>";
            return;
        }

        if (KnownViewTypeIds.Count > 0 && !KnownViewTypeIds.Contains(viewTypeId))
        {
            StatusMessage = $"未知视图「{viewTypeId}」";
            return;
        }

        if (TryHandleActivation(viewTypeId))
            return;

        var mainIndex = FindMainTabIndexByViewTypeId(viewTypeId);
        if (mainIndex >= 0)
        {
            // 脚本是 Floating 视图：索引已是脚本时赋值同值不发通知，壳不会置前。
            // 与旧 ShowScript 同口径，必须无条件补一次激活意图。
            if (string.Equals(viewTypeId, "script", StringComparison.Ordinal))
            {
                if (MainTabs[mainIndex].IsVisible && SelectedMainTabIndex != mainIndex)
                    SelectedMainTabIndex = mainIndex;
                ViewActivated?.Invoke(viewTypeId);
                return;
            }

            TrySelectMainTab(mainIndex);
            return;
        }

        var rightIndex = FindRightTabIndexByViewTypeId(viewTypeId);
        if (rightIndex >= 0)
            SelectedRightTabIndex = rightIndex;

        ViewActivated?.Invoke(viewTypeId);
    }

    // 主区域按稳定视图 ID 导航（§4.1）；索引只作为内部实现细节存在于
    // FindMainTabIndexByViewTypeId 里。
    [RelayCommand]
    private void ShowTrace() => OpenView("trace");

    [RelayCommand]
    private void ShowDbc() => OpenView("dbc");

    [RelayCommand]
    private void ShowSend() => OpenView("send");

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
    private void ShowSignalGraphics() => OpenView("signal.graphics");

    /// <summary>2c §3.1：再开一个追踪实例。上限与拒绝原因由控制器给出。</summary>
    [RelayCommand]
    private void AddTraceInstance() => RaiseViewInstanceRequested(ViewInstanceRequestKind.AddTrace);

    /// <summary>2c §3.6：把当前活动的追踪实例从工作区移除（区别于隐藏）。</summary>
    [RelayCommand(CanExecute = nameof(CanRemoveActiveTraceInstance))]
    private void RemoveActiveTraceInstance()
        => RaiseViewInstanceRequested(ViewInstanceRequestKind.RemoveActiveTrace);

    private bool CanRemoveActiveTraceInstance() => ActiveTraceInstanceId is not null;

    [RelayCommand]
    private void ShowStats() => OpenView("stats");

    /// <summary>
    /// §3.3：UDS 复合入口。原来一个窗口切 6 个 Tab，现在 6 个视图——
    /// 用户不该每次手动摆。这里只开「常用组合」：会话（控制面）+ DID + DTC（最高频读取面）。
    /// <para>
    /// 例程与刷写是低频高危操作，不该自动出现；日志分析是离线功能，与在线诊断无关。
    /// </para>
    /// <para>
    /// <b>顺序有讲究</b>：三者同属主区域标签组，最后激活的成为可见标签。
    /// 依次激活 → 用户打开后看到 DTC，与会话控制面并列。
    /// </para>
    /// </summary>
    [RelayCommand]
    private void ShowUds()
    {
        ViewActivated?.Invoke("uds.session");
        ViewActivated?.Invoke("uds.did");
        ViewActivated?.Invoke("uds.dtc");
    }

    /// <summary>
    /// §3.3：例程视图的独立入口。
    /// <para>
    /// 复合入口「UDS 诊断」只开会话/DID/DTC——例程与刷写是低频高危操作，
    /// 不该在打开诊断时自动出现。但**独立入口必须有**：没有它，用户关掉
    /// <c>uds.routine</c> 后就再也打不开（复合入口不会开它）。
    /// </para>
    /// </summary>
    [RelayCommand]
    private void ShowUdsRoutine() => OpenView("uds.routine");

    /// <summary>§3.3：刷写视图的独立入口（理由同 <see cref="ShowUdsRoutine"/>）。</summary>
    [RelayCommand]
    private void ShowUdsFlash() => OpenView("uds.flash");

    /// <summary>
    /// §3.3：日志分析视图的独立入口。离线功能，与在线诊断无关，
    /// 所以也不在复合入口里——但必须能单独打开。
    /// </summary>
    [RelayCommand]
    private void ShowUdsLogAnalysis() => OpenView("uds.logAnalysis");

    /// <summary>
    /// 子 spec §3.5：AI 分析视图的入口。它是默认收起的（<c>DefaultPlacement.Hidden</c>），
    /// 这条菜单是它唯一的打开方式——没有它，用户永远看不到这个视图。
    /// </summary>
    [RelayCommand]
    private void ShowAiView() => OpenView("ai");

    [RelayCommand]
    private void ShowReplay() => OpenView("replay");

    [RelayCommand]
    private void ShowHil() => OpenView("hil");

    [RelayCommand]
    private void ShowBenchPanel() => OpenView("bench");

    [RelayCommand]
    private void ShowTraceViewer()
    {
        // 第 8 批：Trace Viewer 从独立窗口迁入工作区视图。
        // 视图生命周期与面板状态由目录/控制器承担，VM 只发意图。
        OpenView("traceviewer");
    }

    // --- ECU Script Editor 独立窗口 ---

    [RelayCommand]
    private void ShowEcuScriptEditor() => OpenView("ecu.editor");

    private void OnOpenEcuEditorRequested() => ShowEcuScriptEditorCommand.Execute(null);

    /// <summary>
    /// 打开目录并返回是否成功。目录不存在时返回 false 并给出带绝对路径的错误——
    /// 不弹资源管理器、不抛异常，调用方负责写状态栏。
    /// </summary>
    internal static bool TryOpenDirectory(string directory, out string? error)
    {
        if (!Directory.Exists(directory))
        {
            error = $"日志目录不存在：{directory}";
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = $"无法打开日志目录：{ex.Message}";
            return false;
        }
    }

    [RelayCommand]
    private void OpenLogDirectory()
    {
        if (!TryOpenDirectory(LogDirectoryProvider(), out var error))
            StatusMessage = error!;
    }
}
