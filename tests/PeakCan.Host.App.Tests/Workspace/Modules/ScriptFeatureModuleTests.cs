using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Services.Scripting;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Modules;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.HIL.Core;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Modules;

public sealed class ScriptFeatureModuleTests
{
    private static (ScriptViewModel Vm, FeatureModuleBindingContext Context) NewScriptContext()
    {
        var scriptVm = new ScriptViewModel(
            NullLogger<ScriptViewModel>.Instance,
            new ScriptEngine(NullLogger<ScriptEngine>.Instance, null, null, null),
            Substitute.For<IFileDialogService>());
        var services = new ServiceCollection().AddSingleton(scriptVm).BuildServiceProvider();
        return (scriptVm, new FeatureModuleBindingContext
        {
            Services = services,
            Presenter = Substitute.For<IViewPresenter>(),
        });
    }

    [Fact]
    public void ScriptModule_DeclaresViewCommandsAndClosePolicy()
    {
        var (_, context) = NewScriptContext();
        var module = new ScriptFeatureModule();
        var meta = module.DescribeMetadata(context.Services);
        meta.Views.Should().ContainSingle(v => v.ViewTypeId == "script"
            && v.Capabilities == (ViewCapability.Offline | ViewCapability.Write)
            && v.DefaultPlacement == DefaultPlacement.Floating);

        var binding = module.Bind(context);
        var commandIds = binding.Commands.Select(c => c.CommandId).ToArray();
        commandIds.Should().Contain("script.new");
        commandIds.Should().Contain("script.save");
        commandIds.Should().Contain("script.saveAs");
        commandIds.Should().Contain("file.save");
        var policy = binding.ClosePolicies.Single(c => c.ViewTypeId == "script")
            .Resolve(new ViewCloseContext("script", "script", _ => false));
        policy.Should().Be(ViewClosePolicy.RemoveWithStopAndConfirm());
    }

    [Fact]
    public void ScriptModule_RoutesSaveToScriptWhenFocused()
    {
        var (_, context) = NewScriptContext();
        var binding = new ScriptFeatureModule().Bind(context);
        var router = new ShellCommandRouter(binding.Commands);
        var focusedScript = new ShellCommandContext("script", "script", "script", null);
        var focusedOther = new ShellCommandContext("dbc", "dbc", "dbc", null);

        router.Resolve("file.save", focusedScript).TargetId.Should().Be("script");
        router.Resolve("script.save", focusedScript).CanExecute.Should().BeTrue();
        router.Resolve("script.save", focusedOther).CanExecute.Should().BeFalse();
    }
}
