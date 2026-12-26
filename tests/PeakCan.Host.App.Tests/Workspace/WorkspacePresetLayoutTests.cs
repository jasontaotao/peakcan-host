using System.IO;
using System.Linq;
using System.Xml.Linq;
using FluentAssertions;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspacePresetLayoutTests
{
    private static readonly string[] RealtimeIds =
        { "trace", "dbc", "send", "signal.data", "signal.graphics", "stats", "record" };
    private static readonly string[] OfflineIds =
        { "traceviewer", "replay", "uds.logAnalysis", "dbc", "signal.data", "signal.graphics", "stats" };
    private static readonly string[] RegressionIds =
        { "hil", "trace", "uds.logAnalysis", "send", "stats", "record" };
    private static readonly string[] DefaultIds =
        { "trace", "dbc", "replay", "traceviewer", "hil", "uds.logAnalysis", "send", "record" };

    private static WorkspaceViewRegistry Registry()
    {
        var registry = new WorkspaceViewRegistry();
        void Add(string id, string category = WorkspaceDockLayoutBuilder.MainCategory)
            => registry.Register(new ViewDescriptor(
                id, id, category, ViewCapability.Online | ViewCapability.ReadOnly,
                ViewInstancePolicy.Single, DefaultPlacement.Docked,
                _ => new ViewInstance(new object(), new object())));

        Add("trace");
        Add("dbc");
        Add("replay");
        Add("traceviewer");
        Add("hil");
        Add("uds.logAnalysis");
        Add("send", WorkspaceDockLayoutBuilder.RightCategory);
        Add("signal.data", WorkspaceDockLayoutBuilder.RightCategory);
        Add("signal.graphics", WorkspaceDockLayoutBuilder.RightCategory);
        Add("stats", WorkspaceDockLayoutBuilder.RightCategory);
        Add("record", WorkspaceDockLayoutBuilder.RightCategory);
        return registry;
    }

    private static IReadOnlyList<string> Flatten(WorkspaceLayoutPreset preset)
        => WorkspaceDockLayoutBuilder.FlattenIds(
            WorkspaceDockLayoutBuilder.Build(Registry(), preset).Root);

    [Fact]
    public void RealtimeDebugPreset_OpensExpectedViews()
    {
        var ids = Flatten(WorkspaceLayoutPreset.RealtimeDebug);
        ids.Should().Contain(RealtimeIds);
        ids.Should().NotContain("hil");
    }

    [Fact]
    public void OfflineReviewPreset_OpensExpectedViews()
    {
        var ids = Flatten(WorkspaceLayoutPreset.OfflineReview);
        ids.Should().Contain(OfflineIds);
    }

    [Fact]
    public void TestRegressionPreset_OpensExpectedViews()
    {
        var ids = Flatten(WorkspaceLayoutPreset.TestRegression);
        ids.Should().Contain(RegressionIds);
    }

    [Fact]
    public void DefaultLayout_RemainsExpertLayout_NotOverwrittenByPresets()
    {
        var defaultIds = WorkspaceDockLayoutBuilder.FlattenIds(
            WorkspaceDockLayoutBuilder.Build(Registry()).Root);
        defaultIds.Should().Contain(DefaultIds);
    }

    [Fact]
    public void FirstRunShell_OffersPresetsNeutralDisconnectedAndLargerHitTargets()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent;
        var xaml = File.ReadAllText(Path.Combine(dir!.FullName, "src", "PeakCan.Host.App", "AppShell.xaml"));
        xaml.Should().Contain("NewRealtimeDebugWorkspaceCommand");
        xaml.Should().Contain("NewOfflineReviewWorkspaceCommand");
        xaml.Should().Contain("NewTestRegressionWorkspaceCommand");
        xaml.Should().Contain("Binding IsConnected");
        xaml.Should().Contain("MinHeight=\"28\"");
    }
}
