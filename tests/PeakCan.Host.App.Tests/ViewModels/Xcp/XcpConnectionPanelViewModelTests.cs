using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using A2lEditor.Core;
using A2lEditor.Core.IfData;
using A2lEditor.Core.Layout;
using A2lEditor.Core.Model;
using A2lEditor.Core.Parsing;
using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Xcp;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.Core.Resources;
using PeakCan.Host.Core.Xcp.Capability;
using Xunit;
// 本测试文件大量构造 A2L 最小模型，显式指回 System.IO.File/Path（repo 内有同名类型冲突先例）。
using File = System.IO.File;
using Path = System.IO.Path;

namespace PeakCan.Host.App.Tests.ViewModels.Xcp;

/// <summary>
/// S3-T3 红测：XcpConnectionPanelViewModel（spec D6/Q2/D5）。
/// <para>
/// Q2 定案：通道选择仅来自 IConnectedChannelsSource 快照，XCP tab 不做独立连接控件；
/// D5 定案：未连接态是归因合并表"未连总线"格的生产者（host 两态之一，不进记录文件）；
/// D4/T2 定案：A2L 加载走注入委托（默认 XcpA2lLoader.Load），失败形状是显式 Result，
/// 另有第三类失败（文件不存在 / IO 异常）必须进状态区而不是裸抛穿 UI
///（T2 评审 LOW 发现：XcpA2lLoader.Load 不捕获 IO 异常）。
/// </para>
/// </summary>
public class XcpConnectionPanelViewModelTests : IDisposable
{
    // ------------------------------------------------------------------
    // helpers
    // ------------------------------------------------------------------

    private static A2lDocument EmptyDocument() =>
        new(A2lVersion.V1_6x, "P", "c", "", null, Array.Empty<A2lModule>(), "", 0);

    private static XcpA2lLoadResult.Loaded LoadedResultWith(
        params ValidationNote[] notes)
    {
        var doc = EmptyDocument();
        return new XcpA2lLoadResult.Loaded(
            doc,
            BuildIfData(),
            notes,
            new ContractSet(doc));
    }

    private static XcpIfData BuildIfData() => new(
        Scope: XcpIfDataScope.ModuleLevel,
        ProtocolLayer: null, Daq: null, Pag: null, Pgm: null,
        OnCan: [],
        Segments: [],
        Unmodelled: [],
        Missing: [],
        SourceText: string.Empty);

    private static readonly int[] NoteLines = { 1, 2 };

    private static ValidationNote Note(string message) =>
        new(CrossCheckKind.MissingAddress, message, NoteLines, ErrorSeverity.Warning);

    private static Func<string, XcpA2lLoadResult> DelegateReturning(
        XcpA2lLoadResult result) => _ => result;

    private static Func<string, XcpA2lLoadResult> DelegateThrowing(Exception ex) =>
        _ => throw ex;

    private static ConnectedChannelsSource NewSource(
        params HilViewModel.ConnectedChannel[] snapshot)
    {
        var source = new ConnectedChannelsSource();
        if (snapshot.Length > 0) source.Publish(snapshot);
        return source;
    }

    private static HilViewModel.ConnectedChannel Channel(string name) =>
        new(Handle: 0x51, BaudRate.Can500kbps, Fd: false, Name: name);
    private readonly List<string> _tempFiles = new();

    /// <summary>注入委托类用例的占位 A2L 文件（预检 File.Exists 必须能命中）。
    /// 登记进 _tempFiles，Dispose 统一删除——不留 %TEMP% 残留（T3 评审 LOW-2）。</summary>
    private string TempA2lFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"xcp-t3-vm-{Guid.NewGuid():N}.a2l");
        File.WriteAllText(path, "ASAP2_VERSION 1 40\n");
        _tempFiles.Add(path);
        return path;
    }

    [Fact]
    public void LoadA2L_Success_RegistersA2lProjectResource()
    {
        var path = TempA2lFile();
        var resources = new ProjectResources();
        var vm = new XcpConnectionPanelViewModel(
            DelegateReturning(LoadedResultWith()), resources: resources);
        vm.A2lPath = path;

        vm.LoadA2LCommand.Execute(null);

        var resource = resources.All.Should().ContainSingle(r => r.Kind == ResourceKind.A2l).Subject;
        resource.Id.Should().Be("a2l:" + Path.GetFullPath(path));
        resource.Path.Should().Be(path);
        resource.PersistedKind.Should().Be("a2l");
        resource.Fingerprint.Should().StartWith("file:");
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        foreach (var path in _tempFiles)
        {
            try { File.Delete(path); } catch (IOException) { /* best effort */ }
        }
    }


    /// <summary>
    /// 真机 A2L 冒烟夹具。首选 bin/TestData（csproj Content 拷贝，Cli.Tests 同款
    /// 先例——T3 评审 MEDIUM-2：不依赖"输出目录嵌在源码树内"假设）；拷贝缺失时
    /// 回溯源码树降级（本地开发布局）。
    /// </summary>
    private static string FindSharedRealA2L()
    {
        var inOutput = Path.Combine(AppContext.BaseDirectory, "TestData", "App_merge_INCA.a2l");
        if (File.Exists(inOutput)) return inOutput;

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(
                dir!.FullName, "PeakCan.Host.Core.Tests", "TestData", "App_merge_INCA.a2l");
            if (File.Exists(candidate)) return candidate;
        }

        throw new InvalidOperationException(
            "App_merge_INCA.a2l not found relative to App.Tests output — repo checkout layout changed?");
    }

    // ------------------------------------------------------------------
    // (a) A2L 加载成功：ValidationNote 进状态区 + 状态含合同对象数
    // ------------------------------------------------------------------

    [Fact]
    public void LoadA2L_success_puts_validation_notes_and_contract_count_into_status_area()
    {
        var result = LoadedResultWith(Note("cross-check one"), Note("cross-check two"));
        var vm = new XcpConnectionPanelViewModel(loadA2l: DelegateReturning(result));
        vm.A2lPath = TempA2lFile();

        vm.LoadA2LCommand.Execute(null);

        vm.ConnectionState.Should().Be(XcpConnectionState.Loaded);
        vm.ValidationNotes.Should().BeSameAs(result.ValidationNotes);
        vm.LoadedResult.Should().BeSameAs(result);
        vm.StatusLines.Should().Contain(l => l.Contains("cross-check one"));
        vm.StatusLines.Should().Contain(l => l.Contains("cross-check two"));
        // 结论进常驻行（折叠态也要能看见"加载成功/几个对象"），明细才进折叠区。
        vm.StatusSummary.Should().Contain("合同对象")
            .And.Contain(result.Contracts.All.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        vm.HasStatusDetails.Should().BeTrue();
        vm.StatusDetailHeader.Should().Contain("2", "折叠标题要自报条数");
        vm.HasStatusSummaryError.Should().BeFalse("加载成功不该是红的");
    }

    /// <summary>
    /// 实测样本（S32K148_EB_IarPrj_CANape.a2l：3000 个对象全地址 0x0）会产生
    /// 3003 条 ValidationNote。逐条上屏时连接区把整个页面挤没了（用户实报
    /// "界面被占满之后根本无法操作"），所以这里钉两条：上屏行数有硬上限，
    /// 完整清单仍原样留在 <see cref="XcpConnectionPanelViewModel.ValidationNotes"/>。
    /// </summary>
    [Fact]
    public void LoadA2L_collapses_thousands_of_notes_instead_of_flooding_the_status_area()
    {
        var notes = Enumerable.Range(0, 3000)
            .Select(i => Note($"MEASUREMENT 'm{i}' has ECU_ADDRESS 0x0"))
            .ToArray();
        var result = LoadedResultWith(notes);
        var vm = new XcpConnectionPanelViewModel(loadA2l: DelegateReturning(result));
        vm.A2lPath = TempA2lFile();

        vm.LoadA2LCommand.Execute(null);

        vm.ValidationNotes.Should().BeSameAs(result.ValidationNotes,
            "折叠只影响上屏，完整清单必须一条不少地留着");
        vm.StatusLines.Should().HaveCountLessThan(10,
            "3000 条逐条上屏会把连接区撑到几万像素");
        // 摘要行用中文类别名；机读标识（MissingAddress）保留在下面每条样例里。
        vm.StatusLines[0].Should().Contain("地址缺失").And.Contain("× 3000");
        vm.StatusLines.Should().Contain(l => l.Contains("MissingAddress"), "样例行仍要能对到检查项标识");
        vm.StatusLines.Should().Contain(l => l.Contains("2997"),
            "省略多少条必须写在脸上——不许静默降级");
        vm.StatusSummary.Should().Contain("合同对象")
            .And.Contain(result.Contracts.All.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        vm.StatusDetailHeader.Should().Contain("3000", "折叠标题必须自报总量，否则收起后不知道有多少条");
        vm.HasStatusDetails.Should().BeTrue();
    }

    [Fact]
    public void LoadA2L_summarises_repeated_notes_under_a_readable_label()
    {
        var result = LoadedResultWith(Note("a"), Note("b"), Note("c"), Note("d"));
        var vm = new XcpConnectionPanelViewModel(loadA2l: DelegateReturning(result));
        vm.A2lPath = TempA2lFile();

        vm.LoadA2LCommand.Execute(null);

        // 聚合行用中文类别名：'MissingAddress × 4' 对现场工程师没有信息量。
        vm.StatusLines[0].Should().Contain("地址缺失").And.Contain("× 4");
    }

    /// <summary>
    /// 干净的 A2L（零检查提示）不该留下一个空的折叠箭头——UX 上"无事发生"就什么都不显示，
    /// 只留结论行。这也防住"Visibility 绑错导致空箭头常年占位"。
    /// </summary>
    [Fact]
    public void A_clean_a2l_leaves_no_expander_but_keeps_the_verdict_line()
    {
        var result = LoadedResultWith();
        var vm = new XcpConnectionPanelViewModel(loadA2l: DelegateReturning(result));
        vm.A2lPath = TempA2lFile();

        vm.LoadA2LCommand.Execute(null);

        vm.StatusLines.Should().BeEmpty();
        vm.HasStatusDetails.Should().BeFalse();
        vm.StatusDetailHeader.Should().BeEmpty();
        vm.StatusSummary.Should().Contain("合同对象", "没有明细时结论行是唯一的信息出口");
    }

    [Fact]
    public void LoadA2L_with_real_loader_reports_declared_contract_count()
    {
        var vm = new XcpConnectionPanelViewModel(loadA2l: XcpA2lLoader.Load);
        vm.A2lPath = FindSharedRealA2L();

        vm.LoadA2LCommand.Execute(null);

        vm.ConnectionState.Should().Be(XcpConnectionState.Loaded);
        // A-11 口径（T2 钉过）：965 MEASUREMENT + 1377 CHARACTERISTIC + 49 AXIS_PTS。
        vm.LoadedResult!.Contracts.All.Should().HaveCount(2391);
        vm.StatusSummary.Should().Contain("2391 个合同对象");
    }

    // ------------------------------------------------------------------
    // (a') 第一类失败：Load 返回 Failed(Kind, Message) → 显示且不炸
    // ------------------------------------------------------------------

    [Fact]
    public void LoadA2L_result_failure_shows_kind_and_message_without_throwing()
    {
        var failed = new XcpA2lLoadResult.Failed(
            XcpA2lLoadFailureKind.NoXcpIfData, @"A2L has no XCP IF_DATA: C:\a2l\bad.a2l");
        var vm = new XcpConnectionPanelViewModel(loadA2l: DelegateReturning(failed));
        vm.A2lPath = TempA2lFile();

        vm.LoadA2LCommand.Execute(null);

        vm.ConnectionState.Should().Be(XcpConnectionState.Disconnected,
            "失败的加载不得把状态机推到 Loaded");
        vm.LoadedResult.Should().BeNull();
        vm.StatusSummary.Should().Contain("加载失败").And.Contain("NoXcpIfData").And.Contain("bad.a2l");
        vm.HasStatusDetails.Should().BeFalse("失败时不该留着上一次的明细谎报本次结果");
        vm.HasStatusSummaryError.Should().BeTrue("失败结论必须是红的，否则和普通提示长得一样");
    }

    [Fact]
    public void LoadA2L_result_failure_after_success_keeps_loaded_state()
    {
        var loaded = LoadedResultWith(Note("ok"));
        var failed = new XcpA2lLoadResult.Failed(
            XcpA2lLoadFailureKind.ParseFailed, "parse boom");
        XcpA2lLoadResult current = loaded;
        var vm = new XcpConnectionPanelViewModel(loadA2l: _ =>
        {
            var r = current;
            current = failed;
            return r;
        });
        vm.A2lPath = TempA2lFile();

        vm.LoadA2LCommand.Execute(null);
        vm.LoadA2LCommand.Execute(null);

        vm.ConnectionState.Should().Be(XcpConnectionState.Loaded,
            "重载失败不清掉已加载的好状态");
        vm.LoadedResult.Should().BeSameAs(loaded);
        vm.StatusSummary.Should().Contain("parse boom");
    }

    // ------------------------------------------------------------------
    // (a'') 第三类失败（T2 评审 LOW）：文件不存在预检 + IO 异常捕获 → 状态区，不炸
    // ------------------------------------------------------------------

    [Fact]
    public void LoadA2L_missing_file_reports_error_without_calling_loader()
    {
        var loaderCalled = false;
        var vm = new XcpConnectionPanelViewModel(loadA2l: _ =>
        {
            loaderCalled = true;
            return LoadedResultWith();
        });
        var missing = Path.Combine(Path.GetTempPath(), $"xcp-t3-missing-{Guid.NewGuid():N}.a2l");
        File.Exists(missing).Should().BeFalse();
        vm.A2lPath = missing;

        vm.LoadA2LCommand.Execute(null);

        loaderCalled.Should().BeFalse("文件不存在时不得调用 Load（IO 异常裸抛是 T2 评审发现）");
        vm.ConnectionState.Should().Be(XcpConnectionState.Disconnected);
        vm.StatusSummary.Should().Contain("文件不存在").And.Contain(missing);
    }

    [Fact]
    public void LoadA2L_io_exception_is_caught_into_status_area_not_thrown()
    {
        var existing = Path.Combine(
            Path.GetTempPath(), $"xcp-t3-io-{Guid.NewGuid():N}.a2l");
        File.WriteAllText(existing, "ASAP2_VERSION 1 40\n");

        var ioVm = new XcpConnectionPanelViewModel(
            loadA2l: DelegateThrowing(new IOException("file locked by INCA")));
        ioVm.A2lPath = existing;
        ioVm.LoadA2LCommand.Execute(null);
        ioVm.ConnectionState.Should().Be(XcpConnectionState.Disconnected);
        ioVm.StatusSummary.Should().Contain("读取失败").And.Contain("file locked by INCA");

        var unauthorizedVm = new XcpConnectionPanelViewModel(
            loadA2l: DelegateThrowing(new UnauthorizedAccessException("access denied")));
        unauthorizedVm.A2lPath = existing;
        unauthorizedVm.LoadA2LCommand.Execute(null);
        unauthorizedVm.ConnectionState.Should().Be(XcpConnectionState.Disconnected);
        unauthorizedVm.StatusSummary.Should().Contain("读取失败").And.Contain("access denied");

        File.Delete(existing);
    }

    // ------------------------------------------------------------------
    // (b) 通道选择仅来自 IConnectedChannelsSource 快照；空快照 → Start 禁用
    // ------------------------------------------------------------------

    [Fact]
    public void Channels_come_only_from_connected_channels_source_snapshot()
    {
        var source = NewSource(Channel("USB1"), Channel("USB2"));
        var vm = new XcpConnectionPanelViewModel(connectedChannels: source);

        vm.Channels.Should().HaveCount(2);
        vm.Channels.Should().Contain(Channel("USB1"));
        vm.Channels.Should().Contain(Channel("USB2"));

        source.Publish(new[] { Channel("USB1"), Channel("USB2"), Channel("USBCAN 0-1") });
        vm.Channels.Should().HaveCount(3, "Changed 事件触发刷新");
        vm.Channels.Should().Contain(Channel("USBCAN 0-1"));
    }

    [Fact]
    public void Channel_disappearing_from_snapshot_clears_selection()
    {
        var usb1 = Channel("USB1");
        var source = NewSource(usb1, Channel("USB2"));
        var vm = new XcpConnectionPanelViewModel(connectedChannels: source);
        vm.SelectedChannel = usb1;

        source.Publish(new[] { Channel("USB2") });

        vm.SelectedChannel.Should().BeNull("选中的通道不在新快照里 = 失效");
    }

    [Fact]
    public void Empty_snapshot_means_no_channels_and_start_disabled()
    {
        var source = NewSource();
        var vm = new XcpConnectionPanelViewModel(
            loadA2l: DelegateReturning(LoadedResultWith()), connectedChannels: source);

        vm.Channels.Should().BeEmpty();
        vm.SelectedChannel.Should().BeNull();
        vm.CanStart.Should().BeFalse("空快照无可选通道，Start 允许标志必须为 false");

        // 即使 A2L 已加载，没有通道依旧不允许 Start。
        var loaded = LoadedResultWith();
        vm.A2lPath = TempA2lFile();
        vm.LoadA2LCommand.Execute(null);
        vm.ConnectionState.Should().Be(XcpConnectionState.Loaded);
        vm.CanStart.Should().BeFalse();
    }

    [Fact]
    public void CanStart_requires_loaded_state_and_selected_channel()
    {
        var source = NewSource(Channel("USB1"));
        var loaded = LoadedResultWith();
        var vm = new XcpConnectionPanelViewModel(
            loadA2l: DelegateReturning(loaded), connectedChannels: source);

        // 通道已选但 A2L 未加载 → 不允许。
        vm.SelectedChannel = source.Current[0];
        vm.CanStart.Should().BeFalse();

        // A2L 已加载 + 通道已选 → 允许。
        vm.A2lPath = TempA2lFile();
        vm.LoadA2LCommand.Execute(null);
        vm.CanStart.Should().BeTrue();

        // 清掉选择 → 回到不允许。
        vm.SelectedChannel = null;
        vm.CanStart.Should().BeFalse();
    }

    // ------------------------------------------------------------------
    // (c) ConnectionState 状态机 + D5 "未连总线" 格生产者
    // ------------------------------------------------------------------

    [Fact]
    public void ConnectionState_machine_maps_unconnected_state_to_d5_unconnected_bus_cell()
    {
        var vm = new XcpConnectionPanelViewModel(
            loadA2l: DelegateReturning(LoadedResultWith()));

        // 初始 Disconnected → D5 表"未连总线"格。
        vm.ConnectionState.Should().Be(XcpConnectionState.Disconnected);
        vm.AttributionCell.Should().Be(XcpHostAttributionCell.UnconnectedBus);

        // 加载成功 → Loaded：仍未连总线，归因格不变。
        vm.A2lPath = TempA2lFile();
        vm.LoadA2LCommand.Execute(null);
        vm.ConnectionState.Should().Be(XcpConnectionState.Loaded);
        vm.AttributionCell.Should().Be(XcpHostAttributionCell.UnconnectedBus);

        // CONNECT 成功（T7 采集生命周期驱动）→ Connected：不再是"未连总线"。
        vm.MarkConnected();
        vm.ConnectionState.Should().Be(XcpConnectionState.Connected);
        vm.AttributionCell.Should().BeNull("Connected 态不再是 host 未连总线格");

        // 断开 → 回 Disconnected，"未连总线"格重新生效。
        vm.MarkDisconnected();
        // T3 评审 MEDIUM-1：A2L 仍有效 → 回 Loaded，不推死胡同；"未连总线"格同格生效。
        vm.ConnectionState.Should().Be(XcpConnectionState.Loaded);
        vm.AttributionCell.Should().Be(XcpHostAttributionCell.UnconnectedBus);
    }

    [Fact]
    public void Start_allowed_again_after_disconnect_when_a2l_still_loaded()
    {
        var source = NewSource(Channel("USB1"));
        var vm = new XcpConnectionPanelViewModel(
            loadA2l: DelegateReturning(LoadedResultWith()), connectedChannels: source);
        vm.A2lPath = TempA2lFile();
        vm.LoadA2LCommand.Execute(null);
        vm.SelectedChannel = source.Current[0];
        vm.CanStart.Should().BeTrue();

        vm.MarkDisconnected();

        vm.ConnectionState.Should().Be(XcpConnectionState.Loaded, "A2L 仍有效——D6 的 Stop 不要求重载 A2L（T3 评审 MEDIUM-1）");
        vm.CanStart.Should().BeTrue("通道快照未变，重连后允许直接再次 Start");
    }

    [Fact]
    public void Disconnect_without_loaded_a2l_falls_back_to_disconnected()
    {
        var vm = new XcpConnectionPanelViewModel();

        vm.MarkDisconnected();

        vm.ConnectionState.Should().Be(XcpConnectionState.Disconnected);
    }

    // ------------------------------------------------------------------
    // (d) T10 L2 下沉：LoadA2LCommand CanExecute 门（Connected 态禁用，
    //     T3 评审 LOW-3 / T8 评审移交）。视图 DataTrigger 保留作双保险。
    // ------------------------------------------------------------------

    [Fact]
    public void LoadA2LCommand_executable_before_connection()
    {
        var vm = new XcpConnectionPanelViewModel(loadA2l: DelegateReturning(LoadedResultWith()));

        vm.LoadA2LCommand.CanExecute(null)
            .Should().BeTrue("Disconnected 态必须允许加载 A2L");
    }

    [Fact]
    public void LoadA2LCommand_disabled_in_connected_state()
    {
        var vm = new XcpConnectionPanelViewModel(loadA2l: DelegateReturning(LoadedResultWith()));
        vm.A2lPath = TempA2lFile();
        vm.LoadA2LCommand.Execute(null);
        vm.ConnectionState.Should().Be(XcpConnectionState.Loaded);
        vm.LoadA2LCommand.CanExecute(null).Should().BeTrue();

        vm.MarkConnected();

        // 门下沉 VM 后对所有命令宿主生效（原视图 DataTrigger 只覆盖单按钮实例）。
        // 注：CommunityToolkit 的 ICommand.Execute 本身不查 CanExecute，门由
        // 命令宿主（WPF 按钮/快捷键）执行前查询——本测试钉的是 CanExecute 语义。
        vm.LoadA2LCommand.CanExecute(null)
            .Should().BeFalse("Connected 态重载成功会把状态降回 Loaded——归因格说谎窗口期");
    }

    [Fact]
    public void LoadA2LCommand_disabled_even_when_connected_without_loaded_a2l()
    {
        // 边角：未加载 A2L 直接 MarkConnected（通道快照驱动的连接路径）同样禁用。
        var vm = new XcpConnectionPanelViewModel();

        vm.MarkConnected();

        vm.LoadA2LCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public void LoadA2LCommand_re_enabled_after_disconnect()
    {
        var vm = new XcpConnectionPanelViewModel(loadA2l: DelegateReturning(LoadedResultWith()));
        vm.A2lPath = TempA2lFile();
        vm.LoadA2LCommand.Execute(null);
        vm.MarkConnected();
        vm.LoadA2LCommand.CanExecute(null).Should().BeFalse();

        // T3 评审 MEDIUM-1：A2L 仍有效 → 回 Loaded，重载必须重新可用（D6：Stop
        // 不要求重载 A2L，禁用门不得把用户推进死胡同）。
        vm.MarkDisconnected();

        vm.ConnectionState.Should().Be(XcpConnectionState.Loaded);
        vm.LoadA2LCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public void LoadA2LCommand_notifies_can_execute_changed_on_state_transitions()
    {
        var vm = new XcpConnectionPanelViewModel(loadA2l: DelegateReturning(LoadedResultWith()));
        var notifications = 0;
        vm.LoadA2LCommand.CanExecuteChanged += (_, _) => notifications++;

        vm.MarkConnected();
        var afterConnect = notifications;

        vm.MarkDisconnected();

        afterConnect.Should().BeGreaterThan(0, "进入 Connected 必须通知命令宿主重查 CanExecute");
        notifications.Should().BeGreaterThan(afterConnect, "退出 Connected 也必须通知");
    }
}
