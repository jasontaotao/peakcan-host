using FluentAssertions;
using PeakCan.Host.App.Workspace.Modules;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Modules;

public sealed class ShellCommandRouterTests
{
    [Fact]
    public async Task Router_Resolve_And_Execute_ShareOneResolution()
    {
        var calls = new List<string>();
        var descriptor = new ShellCommandDescriptor(
            "file.save",
            "Ctrl+S",
            ctx => new ShellCommandResolution("script", $"保存脚本：{ctx.FocusedViewTypeId}", true),
            ctx =>
            {
                calls.Add(ctx.FocusedViewTypeId ?? "");
                return Task.CompletedTask;
            });
        ShellCommandDescriptor[] commands = [descriptor];
        var router = new ShellCommandRouter(commands);
        var ctx = new ShellCommandContext("script", "script", "script", null);

        var resolution = router.Resolve("file.save", ctx);
        await router.ExecuteAsync("file.save", ctx);

        resolution.Title.Should().Be("保存脚本：script");
        calls.Should().Equal("script");
    }

    [Fact]
    public void Router_DuplicateCommandId_Throws()
    {
        var d = new ShellCommandDescriptor(
            "x", null, _ => new("t", "t", true), _ => Task.CompletedTask);
        ShellCommandDescriptor[] commands = [d, d];
        var act = () => new ShellCommandRouter(commands);
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task Router_DisabledResolution_DoesNotExecute()
    {
        var executed = false;
        var d = new ShellCommandDescriptor("x", null,
            _ => new ShellCommandResolution(null, "不可用", false, "无目标"),
            _ =>
            {
                executed = true;
                return Task.CompletedTask;
            });
        ShellCommandDescriptor[] commands = [d];
        var router = new ShellCommandRouter(commands);
        await router.ExecuteAsync("x", new ShellCommandContext(null, null, null, null));
        executed.Should().BeFalse();
    }

    [Fact]
    public void Router_NormalizedDuplicateGesture_Throws()
    {
        var a = new ShellCommandDescriptor(
            "a", "Ctrl+S", _ => new("a", "a", true), _ => Task.CompletedTask);
        var b = new ShellCommandDescriptor(
            "b", "ctrl + s", _ => new("b", "b", true), _ => Task.CompletedTask);
        ShellCommandDescriptor[] commands = [a, b];
        var act = () => new ShellCommandRouter(commands);
        act.Should().Throw<InvalidOperationException>();
    }
}
