using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using PeakCan.Host.App.Views.Bench;
using PeakCan.Host.App.Views.Uds;
using PeakCan.Host.App.Views.Xcp;
using PeakCan.Host.App.Workspace.Wpf;

namespace PeakCan.Host.App.Workspace.Registry;

/// <summary>
/// 把 AppShell 现有视图装配成目录（§4.1）。这是全应用唯一的注册点——
/// 新增视图必须在这里登记，否则菜单、快捷键、布局预设都看不到它。
/// </summary>
public static class WorkspaceViewCatalog
{
    public static WorkspaceViewRegistry Build(
        AppShellViewModel shell,
        Services.Trace.TraceInstanceFactory? traceFactory = null,
        // 单例 AI 对话 VM（子 spec §3.4）。可选参数：Build 有 21 处调用点，
        // 绝大多数测试不关心 AI。null 时不注册 ai 视图——目录少一项，
        // 只有生产组合根传非 null 时它才存在。
        AiConversationViewModel? aiVm = null)
    {
        ArgumentNullException.ThrowIfNull(shell);
        var registry = new WorkspaceViewRegistry();
        // 2c：多实例 Trace 的工厂由组合根注入；不注入时退回只服务主实例的退化工厂
        // （既有调用点 WorkspaceViewCatalog.Build(shell) 因此无需改动）。
        var trace = traceFactory ?? Services.Trace.TraceInstanceFactory.PrimaryOnly(shell.TraceViewModel);

        // ---- 主区域（左列）。顺序即默认 Tab 顺序，也是 Ctrl+1..5 的目标。----
        registry.Register(new ViewDescriptor(
            "trace", "追踪", WorkspaceDockLayoutBuilder.MainCategory,
            // 子 spec A3：Trace 只做实时；离线日志查看归 TraceViewer（窗口），不是本视图。
            ViewCapability.Online | ViewCapability.ReadOnly,
            // 2c：扇出（TraceInstanceHub）已落地，多实例不再是假实现（子 spec §3.1）。
            ViewInstancePolicy.Multiple, DefaultPlacement.Docked,
            instanceId =>
            {
                var vm = trace.Create(instanceId);
                return new ViewInstance(new TraceView { DataContext = vm }, vm);
            },
            MenuOrder: 10,
            MenuGroup: "实时测量",
            ShortcutText: "Ctrl+1"));

        registry.Register(new ViewDescriptor(
            "dbc", "DBC", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Offline | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new DbcView { DataContext = shell.DbcViewModel }, shell.DbcViewModel),
            MenuOrder: 20,
            MenuGroup: "离线分析",
            ShortcutText: "Ctrl+2"));

        registry.Register(new ViewDescriptor(
            "replay", "回放", WorkspaceDockLayoutBuilder.MainCategory,
            // 子 spec §5：Replay 回放会驱动总线（写），能力位必须允许 Write。
            ViewCapability.Offline | ViewCapability.Write,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new ReplayView { DataContext = shell.ReplayViewModel }, shell.ReplayViewModel),
            MenuOrder: 30,
            MenuGroup: "发送与台架",
            ShortcutText: "Ctrl+3"));

        registry.Register(new ViewDescriptor(
            "script", "脚本", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Offline | ViewCapability.Write,
            // 第 7 批：总 spec §9.3 要求 Script 默认浮动；首次打开时由控制器 Detach。
            ViewInstancePolicy.Single, DefaultPlacement.Floating,
            _ => new ViewInstance(new ScriptView { DataContext = shell.ScriptViewModel }, shell.ScriptViewModel),
            MenuOrder: 40,
            MenuGroup: "自动化",
            ShortcutText: "Ctrl+4"));

        // ---- 第 7 批：HIL / ECU 编辑器最终接入（§9.3：默认浮动、可停靠）。----
        registry.Register(new ViewDescriptor(
            "hil", "HIL 测试", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Online | ViewCapability.Write,
            ViewInstancePolicy.Single, DefaultPlacement.Floating,
            _ => new ViewInstance(
                new HilView
                {
                    DataContext = shell.HilPanel,
                    PanelStateStore = shell.HilPanelStateStore,
                },
                shell.HilPanel),
            MenuOrder: 46,
            MenuGroup: "自动化"));

        registry.Register(new ViewDescriptor(
            "ecu.editor", "ECU 脚本编辑器", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Offline | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Floating,
            _ => new ViewInstance(
                new EcuScriptEditorView { DataContext = shell.EcuEditor },
                shell.EcuEditor),
            MenuOrder: 47,
            MenuGroup: "自动化"));

        // 第 8 批：TraceViewer 从独立 Window 迁入工作区。默认浮动：
        // 保留「独立分析窗口」的使用习惯，不改变启动骨架；用户可拖回停靠区。
        registry.Register(new ViewDescriptor(
            "traceviewer", "追踪查看器", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Offline | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Floating,
            _ =>
            {
                var vm = shell.CreateTraceViewerViewModel();
                try
                {
                    return new ViewInstance(new TraceViewerView(vm), vm);
                }
                catch
                {
                    // 视图构造失败时 VM 尚未被任何宿主持有，必须在这里释放，
                    // 否则 transient VM 泄漏且下一次打开会撞「已有当前实例」。
                    shell.DisposeCurrentTraceViewer();
                    throw;
                }
            },
            MenuOrder: 48,
            MenuGroup: "离线分析"));

        // ---- 右栏（右列）。----
        registry.Register(new ViewDescriptor(
            "send", "发送", WorkspaceDockLayoutBuilder.RightCategory,
            ViewCapability.Online | ViewCapability.Write,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new SendView { DataContext = shell.SendViewModel }, shell.SendViewModel),
            MenuOrder: 50,
            MenuGroup: "发送与台架",
            ShortcutText: "Ctrl+Shift+1"));

        // 第 6 批：MultiFrame 从独立窗口迁为工作区视图。Floating 表示
        // 「首次从菜单/SendView 打开时浮动」，不进入默认骨架（§9.2 的
        // 总线发送预设尚未实现，不能让每次启动都弹一个空窗口）。
        registry.Register(new ViewDescriptor(
            "multiframe", "批量发送", WorkspaceDockLayoutBuilder.RightCategory,
            ViewCapability.Online | ViewCapability.Write,
            ViewInstancePolicy.Single, DefaultPlacement.Floating,
            _ => new ViewInstance(
                new MultiFrameSendView { DataContext = shell.MultiFrameSend },
                shell.MultiFrameSend),
            MenuOrder: 76,
            MenuGroup: "发送与台架"));

        // 2a：Signal 已拆成 graphics/data 两个视图（子 spec §4.2.1）。
        // signal.data 保留原 ID 与位置，signal.graphics 是新增（Task 5 注册）。
        registry.Register(new ViewDescriptor(
            "signal.data", "信号数据", WorkspaceDockLayoutBuilder.RightCategory,
            ViewCapability.Offline | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new SignalDataView { DataContext = shell.SignalViewModel }, shell.SignalViewModel),
            MenuOrder: 60,
            MenuGroup: "实时测量"));

        // 2a：Signal 拆分的曲线侧（子 spec §4.2.1）。与 signal.data 共享同一 VM。
        // MenuOrder 65 紧跟 signal.data(60)，在 stats(70) 之前。
        registry.Register(new ViewDescriptor(
            "signal.graphics", "信号曲线", WorkspaceDockLayoutBuilder.RightCategory,
            ViewCapability.Offline | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new SignalGraphicsView { DataContext = shell.SignalViewModel }, shell.SignalViewModel),
            MenuOrder: 65,
            MenuGroup: "实时测量"));

        registry.Register(new ViewDescriptor(
            "stats", "统计", WorkspaceDockLayoutBuilder.RightCategory,
            ViewCapability.Offline | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new StatsView { DataContext = shell.StatsViewModel }, shell.StatsViewModel),
            MenuOrder: 70,
            MenuGroup: "实时测量",
            ShortcutText: "Ctrl+Shift+3"));

        // 6b：录制从底部常驻 Expander 迁为右栏停靠视图，排在统计之后。
        // ReadOnly 指「不写总线/ECU」——录制写的是本机文件，不得标 Write。
        registry.Register(new ViewDescriptor(
            "record", "录制", WorkspaceDockLayoutBuilder.RightCategory,
            ViewCapability.Online | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new RecordView { DataContext = shell.RecordingPanel }, shell.RecordingPanel),
            MenuOrder: 75,
            MenuGroup: "实时测量"));

        // 第 6 批：Bench 从独立窗口迁为主区域停靠视图。只有注入 VM 时才注册，
        // 与 XCP 同款可选注册——既有测试不注入时目录少一项，生产组合根必须注入。
        if (shell.BenchPanel is { } bench)
        {
            registry.Register(new ViewDescriptor(
                "bench", "台架", WorkspaceDockLayoutBuilder.MainCategory,
                ViewCapability.Online | ViewCapability.Write,
                ViewInstancePolicy.Single, DefaultPlacement.Docked,
                _ => new ViewInstance(new BenchPanelView { DataContext = bench }, bench),
                MenuOrder: 55,
                MenuGroup: "发送与台架"));
        }

        // XCP 仅在注入时存在（与 MainTabs 的追加条件一致）。
        if (shell.XcpViewModel is { } xcp)
        {
            registry.Register(new ViewDescriptor(
                "xcp.realtime", "XCP", WorkspaceDockLayoutBuilder.MainCategory,
                ViewCapability.Online | ViewCapability.Write,
                ViewInstancePolicy.Single, DefaultPlacement.Docked,
                _ => new ViewInstance(new XcpView { DataContext = xcp }, xcp),
                MenuOrder: 45,
                MenuGroup: "诊断与标定",
                ShortcutText: "Ctrl+5"));
        }

        // ---- UDS 一族（§12.2 第 4 批）。6 个视图共享同一个 UdsViewModel 单例。----
        // 全是 Single：两个视图会争同一个 CAN ID 的响应，多实例在协议层站不住。
        registry.Register(new ViewDescriptor(
            "uds.session", "诊断会话", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Online | ViewCapability.Write,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new UdsSessionView { DataContext = shell.Uds }, shell.Uds),
            MenuOrder: 80,
            MenuGroup: "诊断与标定"));

        registry.Register(new ViewDescriptor(
            "uds.did", "DID", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Online | ViewCapability.Write,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new UdsDidView { DataContext = shell.Uds }, shell.Uds),
            MenuOrder: 81,
            MenuGroup: "诊断与标定"));

        registry.Register(new ViewDescriptor(
            "uds.routine", "例程", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Online | ViewCapability.Write,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new UdsRoutineView { DataContext = shell.Uds }, shell.Uds),
            MenuOrder: 82,
            MenuGroup: "诊断与标定"));

        registry.Register(new ViewDescriptor(
            "uds.dtc", "DTC", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Online | ViewCapability.Write,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new UdsDtcView { DataContext = shell.Uds }, shell.Uds),
            MenuOrder: 83,
            MenuGroup: "诊断与标定"));

        registry.Register(new ViewDescriptor(
            "uds.flash", "刷写", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Online | ViewCapability.Write,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new UdsFlashView { DataContext = shell.Uds }, shell.Uds),
            MenuOrder: 84,
            MenuGroup: "诊断与标定"));

        registry.Register(new ViewDescriptor(
            "uds.logAnalysis", "日志分析", WorkspaceDockLayoutBuilder.MainCategory,
            // 读 ASC/BLF 文件，零总线写路径。
            ViewCapability.Offline | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => shell.Uds.LogAnalysis is { } logVm
                ? new ViewInstance(new UdsLogAnalysisView { DataContext = logVm }, logVm)
                : throw new InvalidOperationException(
                    "uds.logAnalysis 需要 UdsViewModel.LogAnalysis；生产 DI 必须注入它"),
            MenuOrder: 85,
            MenuGroup: "离线分析"));

        // ---- AI 分析（子 spec §3.4）。默认收起：用户经「视图」菜单打开。----
        // 单实例：两处宿主（TraceViewer 的 AI 页、本视图）共享同一个对话 VM，
        // 各自 new 一个控件实例（WPF 一个控件不能同时挂两棵视觉树）。
        if (aiVm is not null)
        {
            registry.Register(new ViewDescriptor(
                "ai", "AI 分析", WorkspaceDockLayoutBuilder.MainCategory,
                ViewCapability.ReadOnly,
                ViewInstancePolicy.Single, DefaultPlacement.Hidden,
                _ => new ViewInstance(new AiChatView { DataContext = aiVm }, aiVm),
                MenuOrder: 90,
                MenuGroup: "离线分析"));
        }

        return registry;
    }
}
