using PeakCan.Host.Core.HIL.Planning;

namespace PeakCan.Host.Core.Tests.HIL.Planning;

/// <summary>
/// Task 4：DBC 绑定优先级测试（覆盖 > 套件 > 全局 > 缺失，多通道独立解析）。
/// </summary>
public class DbcBindingResolverTests
{
    [Fact]
    public void Override_Wins_Over_Suite_And_Global()
    {
        var selection = new DbcChannelSelection("bus-a", "override.dbc", "suite.dbc");

        var binding = DbcBindingResolver.Resolve(selection, "global.dbc");

        Assert.Equal("bus-a", binding.ChannelName);
        Assert.Equal(DbcBindingSource.Override, binding.Source);
        Assert.Equal(System.IO.Path.GetFullPath("override.dbc"), binding.Path);
    }

    [Fact]
    public void Suite_Wins_Over_Global()
    {
        var selection = new DbcChannelSelection("bus-a", null, "suite.dbc");

        var binding = DbcBindingResolver.Resolve(selection, "global.dbc");

        Assert.Equal(DbcBindingSource.Suite, binding.Source);
        Assert.Equal(System.IO.Path.GetFullPath("suite.dbc"), binding.Path);
    }

    [Fact]
    public void Global_Used_When_Channel_Sources_Are_Blank()
    {
        var selection = new DbcChannelSelection("bus-a", "  ", "");

        var binding = DbcBindingResolver.Resolve(selection, "global.dbc");

        Assert.Equal(DbcBindingSource.Global, binding.Source);
        Assert.Equal(System.IO.Path.GetFullPath("global.dbc"), binding.Path);
    }

    [Fact]
    public void Missing_When_All_Sources_Are_Empty()
    {
        var selection = new DbcChannelSelection("bus-a", null, " ");

        var binding = DbcBindingResolver.Resolve(selection, null);

        Assert.Null(binding.Path);
        Assert.Equal(DbcBindingSource.Missing, binding.Source);
    }

    [Fact]
    public void Blank_Override_Falls_Back_To_Suite()
    {
        var selection = new DbcChannelSelection("bus-a", "  ", "suite.dbc");

        var binding = DbcBindingResolver.Resolve(selection, "global.dbc");

        Assert.Equal(DbcBindingSource.Suite, binding.Source);
        Assert.Equal(System.IO.Path.GetFullPath("suite.dbc"), binding.Path);
    }

    [Fact]
    public void Multiple_Channels_Resolve_Independently()
    {
        var selections = new[]
        {
            new DbcChannelSelection("bus-a", "override-a.dbc", "suite-a.dbc"),
            new DbcChannelSelection("bus-b", null, "suite-b.dbc"),
        };

        var bindings = DbcBindingResolver.ResolveAll(selections, "global.dbc");

        Assert.Collection(
            bindings,
            a =>
            {
                Assert.Equal("bus-a", a.ChannelName);
                Assert.Equal(DbcBindingSource.Override, a.Source);
                Assert.Equal(System.IO.Path.GetFullPath("override-a.dbc"), a.Path);
            },
            b =>
            {
                Assert.Equal("bus-b", b.ChannelName);
                Assert.Equal(DbcBindingSource.Suite, b.Source);
                Assert.Equal(System.IO.Path.GetFullPath("suite-b.dbc"), b.Path);
            });
    }

    [Fact]
    public void One_Channel_Missing_Does_Not_Borrow_Another_Channels_Binding()
    {
        var selections = new[]
        {
            new DbcChannelSelection("bus-a", "override-a.dbc", null),
            new DbcChannelSelection("bus-b", null, null),
        };

        var bindings = DbcBindingResolver.ResolveAll(selections, null);

        Assert.Equal(DbcBindingSource.Override, bindings[0].Source);
        Assert.Equal(DbcBindingSource.Missing, bindings[1].Source);
        Assert.Null(bindings[1].Path);
    }

    [Fact]
    public void No_Channel_Declaration_Creates_Default_Binding()
    {
        var bindings = DbcBindingResolver.ResolveAll(null, "global.dbc");

        var binding = Assert.Single(bindings);
        Assert.Equal("default", binding.ChannelName);
        Assert.Equal(DbcBindingSource.Global, binding.Source);
        Assert.Equal(System.IO.Path.GetFullPath("global.dbc"), binding.Path);
    }

    [Fact]
    public void Empty_Channel_Declaration_Creates_Default_Missing_Binding()
    {
        var bindings = DbcBindingResolver.ResolveAll(Array.Empty<DbcChannelSelection>(), " ");

        var binding = Assert.Single(bindings);
        Assert.Equal("default", binding.ChannelName);
        Assert.Equal(DbcBindingSource.Missing, binding.Source);
        Assert.Null(binding.Path);
    }
}
