using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Services.Scripting;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.HIL.Core;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Analysis;
using PeakCan.Host.Infrastructure.HIL.Reporting;
using Xunit;

namespace PeakCan.Host.App.Tests.Windows;

/// <summary>
/// P1 防事故最后一道门：**退出应用**时若正在刷写，必须让用户明确点头。
/// <para>
/// 与 <see cref="UdsCloseGuardTests"/> 同构：判定抽成静态方法便于直驱，
/// 另有一条真实 <c>Close()</c> 的接线用例把 <c>Closing += OnClosing</c> 钉住
/// ——只测静态方法会让"事件没挂上"这类线接错误全绿。
/// </para>
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class AppShellExitGuardTests
{
    [Fact]
    public void Exit_While_Idle_Never_Prompts()
    {
        var prompt = Substitute.For<IMessageBoxPrompt>();

        var cancel = AppShell.ShouldCancelExit(prompt, Risks(), owner: null);

        cancel.Should().BeFalse("没在刷写就不该拦退出");
        prompt.DidNotReceiveWithAnyArgs().Confirm(default!, default!, default);
    }

    [Fact]
    public void Exit_While_Flashing_User_Declines_Cancels_Exit()
    {
        var prompt = Substitute.For<IMessageBoxPrompt>();
        prompt.Confirm(default!, default!, default).ReturnsForAnyArgs(false);

        var cancel = AppShell.ShouldCancelExit(prompt, Risks(flashing: true), owner: null);

        cancel.Should().BeTrue("用户选了「否」，程序不能退出");
        prompt.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>());
    }

    [Fact]
    public void Exit_While_Flashing_User_Confirms_Allows_Exit()
    {
        var prompt = Substitute.For<IMessageBoxPrompt>();
        prompt.Confirm(default!, default!, default).ReturnsForAnyArgs(true);

        var cancel = AppShell.ShouldCancelExit(prompt, Risks(flashing: true), owner: null);

        cancel.Should().BeFalse();
    }

    [Fact]
    public void Exit_With_Unsaved_Script_Prompts_Even_Without_Flashing()
    {
        var prompt = Substitute.For<IMessageBoxPrompt>();
        prompt.Confirm(default!, default!, default).ReturnsForAnyArgs(false);

        var cancel = AppShell.ShouldCancelExit(
            prompt, Risks(unsavedScript: true), owner: null);

        cancel.Should().BeTrue("脚本还没写进原文件，退出前必须让用户确认");
        prompt.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>());
    }

    [Fact]
    public void Script_Risk_Message_Promises_The_Draft_Instead_Of_Loss()
    {
        string? captured = null;
        var prompt = Substitute.For<IMessageBoxPrompt>();
        prompt.Confirm(default!, default!, default)
            .ReturnsForAnyArgs(ci =>
            {
                captured = ci.ArgAt<string>(1);
                return true;
            });

        AppShell.ShouldCancelExit(prompt, Risks(unsavedScript: true), owner: null);

        captured.Should().NotBeNull();
        captured.Should().Contain("草稿", "内容会落盘成草稿，文案要说清楚");
        captured.Should().NotContain("会丢失", "草稿会保留，写\"会丢失\"就是谎报，用户会不再相信这个弹窗");
    }

    [Fact]
    public void Confirm_Message_Lists_Both_Risks()
    {
        string? captured = null;
        var prompt = Substitute.For<IMessageBoxPrompt>();
        prompt.Confirm(default!, default!, default)
            .ReturnsForAnyArgs(ci =>
            {
                captured = ci.ArgAt<string>(1);
                return true;
            });

        AppShell.ShouldCancelExit(prompt, Risks(flashing: true, unsavedScript: true), owner: null);

        captured.Should().NotBeNull();
        captured.Should().Contain("刷写");
        captured.Should().Contain("未保存", "两个危险源要一次列全，不能只提一个");
    }

    [Fact]
    public void Confirm_Message_Names_The_Consequence()
    {
        string? captured = null;
        var prompt = Substitute.For<IMessageBoxPrompt>();
        prompt.Confirm(default!, default!, default)
            .ReturnsForAnyArgs(ci =>
            {
                captured = ci.ArgAt<string>(1);
                return true;
            });

        AppShell.ShouldCancelExit(prompt, Risks(flashing: true), owner: null);

        captured.Should().NotBeNull();
        captured.Should().Contain("刷写", "要写明退出会打断刷写");
        captured.Should().Contain("编程会话", "要写明 ECU 会停在什么状态");
    }

    private static AppShell.ExitRisks Risks(
        bool flashing = false, bool unsavedScript = false, bool scriptRunning = false,
        bool hilRunning = false, bool hilTrialing = false, bool unsavedEditor = false)
        => new(flashing, unsavedScript, scriptRunning, hilRunning, hilTrialing, unsavedEditor);

    [Fact]
    public void Exit_With_Script_Running_Explains_The_Abort()
    {
        string? captured = null;
        var prompt = Substitute.For<IMessageBoxPrompt>();
        prompt.Confirm(default!, default!, default)
            .ReturnsForAnyArgs(ci => { captured = ci.ArgAt<string>(1); return false; });

        var cancel = AppShell.ShouldCancelExit(prompt, Risks(scriptRunning: true), owner: null);

        cancel.Should().BeTrue();
        captured.Should().Contain("脚本正在运行").And.Contain("中止执行");
    }

    [Fact]
    public void Exit_With_Hil_Run_Or_Trial_Lists_Both()
    {
        string? captured = null;
        var prompt = Substitute.For<IMessageBoxPrompt>();
        prompt.Confirm(default!, default!, default)
            .ReturnsForAnyArgs(ci => { captured = ci.ArgAt<string>(1); return false; });

        var cancel = AppShell.ShouldCancelExit(
            prompt, Risks(hilRunning: true, hilTrialing: true), owner: null);

        cancel.Should().BeTrue();
        captured.Should().Contain("HIL 正在运行").And.Contain("HIL 正在试运行");
    }

    [Fact]
    public void Exit_With_Unsaved_Ecu_Editor_Explains_Data_Loss()
    {
        string? captured = null;
        var prompt = Substitute.For<IMessageBoxPrompt>();
        prompt.Confirm(default!, default!, default)
            .ReturnsForAnyArgs(ci => { captured = ci.ArgAt<string>(1); return false; });

        var cancel = AppShell.ShouldCancelExit(prompt, Risks(unsavedEditor: true), owner: null);

        cancel.Should().BeTrue();
        captured.Should().Contain("ECU 脚本编辑器").And.Contain("丢失");
    }

    [Fact]
    public void Real_Close_With_Unsaved_Ecu_Editor_Is_Cancelled_When_User_Declines()
    {
        RunSta(() =>
        {
            var editor = new EcuScriptEditorViewModel(
                Substitute.For<IFileDialogService>(),
                Substitute.For<IMessageBoxPrompt>(),
                NullLogger<EcuScriptEditorViewModel>.Instance);
            editor.EditorText = "dirty";
            var prompt = Substitute.For<IMessageBoxPrompt>();
            prompt.Confirm(default!, default!, default).ReturnsForAnyArgs(false);

            var shellVm = AppShellViewModelTests.NewVm(ecuEditorVm: editor, prompt: prompt);
            var shell = new AppShell
            {
                DataContext = shellVm,
                DomainServices = AppShellViewModelTests.DomainsOf(shellVm),
                TestViewRegistry = TestViewCatalog.Build(shellVm),
                Prompt = prompt,
                WindowStateStore = null,
                LayoutStateStore = null,
            };
            Application.Current!.MainWindow = shell;
            shell.Show();
            Pump();

            shell.Close();
            Pump();

            shell.IsVisible.Should().BeTrue("用户选了「否」，窗口必须还在");
            editor.EditorText.Should().Be("dirty", "取消退出不得清空编辑器");
            prompt.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>());

            editor.Reset(); // 变干净后再关，不应再问
            shell.Close();
            Pump();

            shell.IsVisible.Should().BeFalse();
            prompt.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>());
        });
    }

    [Fact]
    public void Real_Close_With_Hil_Running_Is_Cancelled_When_User_Declines()
    {
        RunSta(() =>
        {
            var hil = new HilViewModel(
                Substitute.For<IHilRunnerService>(), NullLogger<HilViewModel>.Instance,
                Substitute.For<IFileDialogService>(), Substitute.For<IHilAnalysisService>(),
                Substitute.For<IHilReportService>())
            {
                IsRunning = true,
            };
            var prompt = Substitute.For<IMessageBoxPrompt>();
            prompt.Confirm(default!, default!, default).ReturnsForAnyArgs(false);

            var shellVm = AppShellViewModelTests.NewVm(hilVm: hil, prompt: prompt);
            var shell = new AppShell
            {
                DataContext = shellVm,
                DomainServices = AppShellViewModelTests.DomainsOf(shellVm),
                TestViewRegistry = TestViewCatalog.Build(shellVm),
                Prompt = prompt,
                WindowStateStore = null,
                LayoutStateStore = null,
            };
            Application.Current!.MainWindow = shell;
            shell.Show();
            Pump();

            shell.Close();
            Pump();

            shell.IsVisible.Should().BeTrue("用户选了「否」，窗口必须还在");
            hil.IsRunning.Should().BeTrue("取消退出不得停止 HIL");
            prompt.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>());

            hil.IsRunning = false;
            shell.Close();
            Pump();

            shell.IsVisible.Should().BeFalse();
            prompt.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>());
        });
    }

    [Fact]
    public void Real_Close_With_Hil_Trialing_Is_Cancelled_When_User_Declines()
    {
        RunSta(() =>
        {
            var hil = new HilViewModel(
                Substitute.For<IHilRunnerService>(), NullLogger<HilViewModel>.Instance,
                Substitute.For<IFileDialogService>(), Substitute.For<IHilAnalysisService>(),
                Substitute.For<IHilReportService>())
            {
                IsTrialing = true,
            };
            var prompt = Substitute.For<IMessageBoxPrompt>();
            prompt.Confirm(default!, default!, default).ReturnsForAnyArgs(false);

            var shellVm = AppShellViewModelTests.NewVm(hilVm: hil, prompt: prompt);
            var shell = new AppShell
            {
                DataContext = shellVm,
                DomainServices = AppShellViewModelTests.DomainsOf(shellVm),
                TestViewRegistry = TestViewCatalog.Build(shellVm),
                Prompt = prompt,
                WindowStateStore = null,
                LayoutStateStore = null,
            };
            Application.Current!.MainWindow = shell;
            shell.Show();
            Pump();

            shell.Close();
            Pump();

            shell.IsVisible.Should().BeTrue();
            hil.IsTrialing.Should().BeTrue("取消退出不得取消试运行");
            prompt.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>());

            hil.IsTrialing = false;
            shell.Close();
            Pump();

            shell.IsVisible.Should().BeFalse();
        });
    }

    // STA 辅助照抄 AppShellLayoutPersistenceTests：AppShell 是 WPF Window，
    // ctor 要求 STA；XAML 里的 {StaticResource} 令牌要靠 RunWithTokenResources
    // 临时建 Application 并合并生产 Colors.xaml。
    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void RunSta(Action body)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            LeakedApplicationReset.RunWithTokenResources(body);
            return;
        }

        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try { LeakedApplicationReset.RunWithTokenResources(body); }
            catch (Exception ex) { caught = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        LeakedApplicationReset.CleanupLeakedApplication();
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30));
        LeakedApplicationReset.CleanupLeakedApplication();

        if (thread.IsAlive)
            throw new TimeoutException("STA thread did not complete within 30 s (likely a deadlock in the exit guard).");
        if (caught is not null) throw caught;
    }

    /// <summary>
    /// 真窗口接线：刷写中点 ✕ → 弹确认；选「否」窗口还在；刷写结束后再关就放行，
    /// 且整个过程只问一次。
    /// </summary>
    [Fact]
    public void Real_Close_While_Flashing_Is_Cancelled_When_User_Declines()
    {
        RunSta(() =>
        {
            var udsVm = AppShellViewModelTests.NewUdsVmForTests();
            udsVm.Flash.IsFlashing = true;
            var prompt = Substitute.For<IMessageBoxPrompt>();
            prompt.Confirm(default!, default!, default).ReturnsForAnyArgs(false);

            var shellVm = AppShellViewModelTests.NewVm(udsVm: udsVm, prompt: prompt);
            var shell = new AppShell
            {
                DataContext = shellVm,
                DomainServices = AppShellViewModelTests.DomainsOf(shellVm),
                TestViewRegistry = TestViewCatalog.Build(shellVm),
                Prompt = prompt,
                WindowStateStore = null,
                LayoutStateStore = null,
            };
            Application.Current!.MainWindow = shell;
            shell.Show();
            Pump();

            shell.Close();
            Pump();

            shell.IsVisible.Should().BeTrue("用户选了「否」，窗口必须还在");
            prompt.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>());

            // 刷写结束后再关：这次不该再问，而且必须真的关掉。
            udsVm.Flash.IsFlashing = false;
            shell.Close();
            Pump();

            shell.IsVisible.Should().BeFalse("刷写已结束，关窗应当放行");
            prompt.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>());
        });
    }

    /// <summary>
    /// 真实关窗的第二条危险分支：脚本页有未保存改动。
    /// 只测静态方法会让"DataContext → HasUnsavedScript 这条线没接上"全绿。
    /// </summary>
    [Fact]
    public void Real_Close_With_Unsaved_Script_Is_Cancelled_When_User_Declines()
    {
        RunSta(() =>
        {
            var engine = new ScriptEngine(NullLogger<ScriptEngine>.Instance, null, null, null);
            var scriptVm = new ScriptViewModel(NullLogger<ScriptViewModel>.Instance, engine);
            try
            {
                scriptVm.ScriptText = "unsaved draft";
                var prompt = Substitute.For<IMessageBoxPrompt>();
                prompt.Confirm(default!, default!, default).ReturnsForAnyArgs(false);

                var shellVm = AppShellViewModelTests.NewVm(scriptVm: scriptVm, prompt: prompt);
                var shell = new AppShell
                {
                    DataContext = shellVm,
                    DomainServices = AppShellViewModelTests.DomainsOf(shellVm),
                    TestViewRegistry = TestViewCatalog.Build(shellVm),
                    Prompt = prompt,
                    WindowStateStore = null,
                    LayoutStateStore = null,
                };
                Application.Current!.MainWindow = shell;
                shell.Show();
                Pump();

                shell.Close();
                Pump();

                shell.IsVisible.Should().BeTrue("脚本有未保存改动，用户选了「否」，窗口必须还在");
                prompt.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>());

                // 草稿与"磁盘内容"一致（初始都是空串）→ 不再算脏。
                scriptVm.ScriptText = "";
                shell.Close();
                Pump();

                shell.IsVisible.Should().BeFalse("没有未保存内容，关窗应当放行");
            }
            finally
            {
                scriptVm.Dispose();
                engine.Dispose();
            }
        });
    }

    /// <summary>
    /// 草稿落盘失败时不能假装成功退出：抛第二次确认，选「否」窗口必须还在。
    /// 这条钉的是 <c>OnClosing</c> 里 flush 的接线（只测 VM 会漏掉"DataContext 没接上"）。
    /// </summary>
    [Fact]
    public void Real_Close_Is_Cancelled_When_The_Draft_Cannot_Be_Written()
    {
        RunSta(() =>
        {
            var dir = Path.Combine(Path.GetTempPath(), $"exitdraft-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            var draftPath = Path.Combine(dir, "draft.json");
            var engine = new ScriptEngine(NullLogger<ScriptEngine>.Instance, null, null, null);

            // 独占锁住草稿文件：Save 的 tmp→目标 rename 会失败（真实写盘失败，不是替身）。
            using var locked = new FileStream(
                draftPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            var store = new ScriptDraftStore(NullLogger<ScriptDraftStore>.Instance, draftPath);
            var scriptVm = new ScriptViewModel(
                NullLogger<ScriptViewModel>.Instance, engine, draftStore: store);
            try
            {
                scriptVm.ScriptText = "unsaved draft";
                var prompt = Substitute.For<IMessageBoxPrompt>();
                // 第一次：退出确认 → 是（继续退出）；第二次：草稿写失败 → 否（取消退出）。
                prompt.Confirm(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>())
                      .Returns(true, false);

                var shellVm = AppShellViewModelTests.NewVm(scriptVm: scriptVm, prompt: prompt);
                var shell = new AppShell
                {
                    DataContext = shellVm,
                    DomainServices = AppShellViewModelTests.DomainsOf(shellVm),
                    TestViewRegistry = TestViewCatalog.Build(shellVm),
                    Prompt = prompt,
                    WindowStateStore = null,
                    LayoutStateStore = null,
                };
                Application.Current!.MainWindow = shell;
                shell.Show();
                Pump();

                shell.Close();
                Pump();

                shell.IsVisible.Should().BeTrue("草稿没写成功，用户选了「否」，窗口必须还在");
                prompt.Received(2).Confirm(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>());
            }
            finally
            {
                scriptVm.Dispose();
                engine.Dispose();
                locked.Dispose();
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
            }
        });
    }
}
