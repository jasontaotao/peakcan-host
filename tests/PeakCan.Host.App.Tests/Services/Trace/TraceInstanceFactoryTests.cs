using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Trace;

/// <summary>
/// 2c：每个实例必须拿到自己的 VM，并且**自动注册进扇出中枢**——
/// 漏注册的失败形态是「界面打开、永远空表」，没有任何异常提示。
/// </summary>
public sealed class TraceInstanceFactoryTests
{
    private static TraceInstanceFactory NewFactory(TraceInstanceHub hub, TraceViewModel primary)
        => new(new DbcService(NullLogger<DbcService>.Instance), secOcJoiner: null, hub, primary);

    [Fact]
    public void Base_Id_Returns_The_Shells_Primary_Instance()
    {
        var primary = new TraceViewModel();
        var hub = new TraceInstanceHub();
        var factory = NewFactory(hub, primary);

        factory.Create("trace").Should().BeSameAs(primary,
            "第一个实例必须复用 AppShell 注入的主 VM（§5.3 不得重建实例）");
    }

    [Fact]
    public void Secondary_Id_Creates_A_Distinct_Vm_And_Registers_It()
    {
        var primary = new TraceViewModel();
        var hub = new TraceInstanceHub();
        var factory = NewFactory(hub, primary);
        hub.Register(primary);

        var second = factory.Create("trace#2");

        second.Should().NotBeSameAs(primary);
        hub.Instances.Should().Contain(second, "新实例必须自动进扇出中枢，否则永远收不到帧");
    }

    [Fact]
    public void Secondary_Instance_Gets_A_Fresh_Empty_Buffer()
    {
        var primary = new TraceViewModel();
        var hub = new TraceInstanceHub();
        var factory = NewFactory(hub, primary);

        var second = factory.Create("trace#2");

        second.Entries.Should().BeEmpty();
        second.MaxRows.Should().Be(5_000, "每实例独立的默认上限");
    }

    /// <summary>
    /// 退化工厂只有主实例：申请第二个必须显式抛错，不得静默共享主实例的缓冲
    /// （那会让两个视图看起来正常、实际串数据）。
    /// </summary>
    [Fact]
    public void PrimaryOnly_Factory_Rejects_A_Second_Instance_Instead_Of_Sharing()
    {
        var primary = new TraceViewModel();
        var factory = TraceInstanceFactory.PrimaryOnly(primary);

        factory.Create("trace").Should().BeSameAs(primary);

        var act = () => factory.Create("trace#2");
        act.Should().Throw<InvalidOperationException>().WithMessage("*primary-only*");
    }
}
