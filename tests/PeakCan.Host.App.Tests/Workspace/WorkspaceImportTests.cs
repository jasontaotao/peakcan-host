using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceImportTests
{
    private static WorkspaceViewRegistry Registry()
    {
        var registry = new WorkspaceViewRegistry();
        void Add(string id, string category) => registry.Register(new ViewDescriptor(
            id, id, category, ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => throw new NotSupportedException()));
        Add("trace", WorkspaceDockLayoutBuilder.MainCategory);
        Add("dbc", WorkspaceDockLayoutBuilder.MainCategory);
        Add("replay", WorkspaceDockLayoutBuilder.MainCategory);
        Add("send", WorkspaceDockLayoutBuilder.RightCategory);
        Add("multiframe", WorkspaceDockLayoutBuilder.RightCategory);
        Add("bench", WorkspaceDockLayoutBuilder.MainCategory);
        return registry;
    }

    private static LegacyImportContext Context(double totalWidth = 1000) => new(
        Registry(), totalWidth,
        new Dictionary<char, string> { ['T'] = "trace", ['D'] = "dbc", ['R'] = "replay" },
        ["trace", "dbc", "replay"],
        ["send"]);

    private static string Layout(string dockLayout, string? instanceTypesJson = null) => $$"""
    {
      "version":"layout/v1",
      "layout":{
        "rightPanelWidth":300,"selectedMainTab":0,"selectedRightTab":0,
        "compactTables":false,"visibleMainTabs":null,
        "dockLayout":{{JsonSerializer.Serialize(dockLayout)}},
        "instanceTypes":{{JsonSerializer.Serialize(instanceTypesJson ?? DefaultInstanceTypes())}}
      }
    }
    """;

    private static string DefaultInstanceTypes() => JsonSerializer.Serialize(new[]
    {
        new { id = "trace", type = "trace", ordinal = 1 },
        new { id = "dbc", type = "dbc", ordinal = 1 },
        new { id = "replay", type = "replay", ordinal = 1 },
        new { id = "send", type = "send", ordinal = 1 },
        new { id = "bench", type = "bench", ordinal = 1 },
        new { id = "multiframe", type = "multiframe", ordinal = 1 },
    });

    private static string DockJson(string root) => $$"""
    {"root":{{root}},"floating":[]}
    """;

    [Fact]
    public void Import_RootRatio_Wins_Over_LegacyWidth()
    {
        // 根比例 0.6（右栏 = 0.4）、后代比例 0.9、legacy 像素宽度 300/1000 = 0.3。
        // 三者必须互不相同，断言采用根比例。
        var dock = """
        {
          "root":{
            "kind":"split","orientation":"Horizontal","ratio":0.6,
            "first":{"kind":"split","orientation":"Vertical","ratio":0.9,
              "first":{"kind":"leaf","viewInstanceId":"trace"},
              "second":{"kind":"leaf","viewInstanceId":"dbc"}},
            "second":{"kind":"leaf","viewInstanceId":"send"}
          },
          "floating":[]
        }
        """;
        var result = LegacyWorkspaceImporter.Import(
            Layout(dock), """{"version":"window-state/v1","windows":{}}""", Context());

        result.Warnings.Should().NotContain("Import_RightPanelRatioUnresolved");
        var root = DockNodeJson.Parse(result.Document.DockTree.Root!);
        var split = root.Should().BeOfType<DockSplit>().Which;
        split.Ratio.Should().BeApproximately(0.6, 0.0001,
            "根分屏比例是权威，legacy 像素宽度不得覆盖");
    }

    [Fact]
    public void Import_NonRootSplit_Not_Used()
    {
        // 根不是 main|right；后代里有一个 main|right 分屏，递归算法会误选它。
        var dock = """
        {
          "root":{
            "kind":"split","orientation":"Vertical","ratio":0.5,
            "first":{"kind":"split","orientation":"Horizontal","ratio":0.2,
              "first":{"kind":"leaf","viewInstanceId":"trace"},
              "second":{"kind":"leaf","viewInstanceId":"send"}},
            "second":{"kind":"leaf","viewInstanceId":"dbc"}
          },
          "floating":[]
        }
        """;
        var result = LegacyWorkspaceImporter.Import(
            Layout(dock), """{"version":"window-state/v1","windows":{}}""", Context());

        var root = DockNodeJson.Parse(result.Document.DockTree.Root!);
        root.As<DockSplit>().Ratio.Should().BeApproximately(0.5, 0.0001,
            "非根分屏不参与右栏宽度映射");
        result.Warnings.Should().Contain("Import_RightPanelRatioUnresolved");
    }

    [Fact]
    public void Import_Width_Fallback_Uses_Concrete_Ratio()
    {
        // 像素→比例的权威换算必须有具体数值断言，不能只断言“非零”。
        LegacyLayoutMigration.RightPanelWidthToRatio(300, 1000)
            .Should().BeApproximately(0.3, 0.0001);

        // 旧停靠树根不是 main|right 时，比例无法落地到文档；必须 warning，不得写 0。
        var dock = DockJson("""{"kind":"leaf","viewInstanceId":"trace"}""");
        var result = LegacyWorkspaceImporter.Import(
            Layout(dock), """{"version":"window-state/v1","windows":{}}""", Context(totalWidth: 1000));
        result.Warnings.Should().Contain("Import_RightPanelRatioUnresolved");
    }

    [Fact]
    public void Import_InstanceTypes_Missing_Mapping_Drops_Node_With_Warning()
    {
        var dock = """
        {
          "root":{"kind":"split","orientation":"Horizontal","ratio":0.5,
            "first":{"kind":"leaf","viewInstanceId":"trace"},
            "second":{"kind":"leaf","viewInstanceId":"ghost"}},
          "floating":[]
        }
        """;
        var result = LegacyWorkspaceImporter.Import(
            Layout(dock), """{"version":"window-state/v1","windows":{}}""", Context());

        result.Warnings.Should().Contain("Import_InstanceTypeMissing:ghost");
        var root = DockNodeJson.Parse(result.Document.DockTree.Root!);
        root.Should().BeOfType<DockLeaf>().Which.ViewInstanceId.Should().Be("trace",
            "缺映射的节点必须递归移除并折叠空容器，不得用 id 猜 type");
        result.Document.Views.Should().NotContain(v => v.InstanceId == "ghost");
    }

    [Fact]
    public void Import_Extra_InstanceTypes_Become_Hidden()
    {
        var layout = Layout(
            DockJson("""{"kind":"leaf","viewInstanceId":"trace"}"""),
            instanceTypesJson:
            """[{"id":"trace","type":"trace","ordinal":1},{"id":"replay","type":"replay","ordinal":1}]""");
        var result = LegacyWorkspaceImporter.Import(
            layout, """{"version":"window-state/v1","windows":{}}""", Context());

        var replay = result.Document.Views.Single(v => v.InstanceId == "replay");
        replay.Lifecycle.Should().Be(WorkspaceLifecycle.Hidden);
        replay.State.Should().BeEquivalentTo(new JsonObject());
    }

    [Fact]
    public void Import_VisibleMainTabs_Mixed_Valid_Unknown_Applies_Valid()
    {
        var dock = """
        {
          "root":{"kind":"tabs","viewInstanceIds":["trace","dbc","replay"],"activeIndex":0},
          "floating":[]
        }
        """;
        var layout = Layout(dock).Replace("\"visibleMainTabs\":null", "\"visibleMainTabs\":\"TZ\"");
        var result = LegacyWorkspaceImporter.Import(
            layout, """{"version":"window-state/v1","windows":{}}""", Context());

        result.Warnings.Should().Contain("Import_VisibleMainTabUnknown:Z");
        var root = DockNodeJson.Parse(result.Document.DockTree.Root!);
        root.As<DockLeaf>().ViewInstanceId.Should().Be("trace",
            "隐藏 dbc/replay 后只剩一个 tab，DockModel 会折叠成 leaf；未知 key 只警告，有效 key 仍应用");
        result.Document.Views.Single(v => v.InstanceId == "dbc").Lifecycle
            .Should().Be(WorkspaceLifecycle.Hidden);
        result.Document.Views.Single(v => v.InstanceId == "replay").Lifecycle
            .Should().Be(WorkspaceLifecycle.Hidden);
    }

    [Fact]
    public void Import_VisibleMainTabs_All_Unknown_Keeps_All_Main_Views_Visible()
    {
        var dock = """
        {
          "root":{"kind":"tabs","viewInstanceIds":["trace","dbc","replay"],"activeIndex":0},
          "floating":[]
        }
        """;
        var layout = Layout(dock).Replace("\"visibleMainTabs\":null", "\"visibleMainTabs\":\"Z\"");
        var result = LegacyWorkspaceImporter.Import(
            layout, """{"version":"window-state/v1","windows":{}}""", Context());

        // 旧 UI 语义：全未知子集按“全部可见”处理；但仍要逐条告警，便于诊断。
        result.Warnings.Should().Contain("Import_VisibleMainTabUnknown:Z");
        result.Document.Views
            .Where(v => v.InstanceId is "trace" or "dbc" or "replay")
            .Should().OnlyContain(v => v.Lifecycle == WorkspaceLifecycle.Visible);
        var root = DockNodeJson.Parse(result.Document.DockTree.Root!);
        root.As<DockTabs>().ViewInstanceIds.Should().BeEquivalentTo(["trace", "dbc", "replay"]);
    }

    [Fact]
    public void Import_SelectedMainTab_Wins_Over_RightTab_When_Both_Valid()
    {
        var dock = """
        {
          "root":{"kind":"split","orientation":"Horizontal","ratio":0.5,
            "first":{"kind":"leaf","viewInstanceId":"trace"},
            "second":{"kind":"leaf","viewInstanceId":"send"}},
          "floating":[]
        }
        """;
        var layout = Layout(dock)
            .Replace("\"selectedMainTab\":0", "\"selectedMainTab\":0")
            .Replace("\"selectedRightTab\":0", "\"selectedRightTab\":0");
        var result = LegacyWorkspaceImporter.Import(
            layout, """{"version":"window-state/v1","windows":{}}""", Context());

        result.Document.DockTree.ActiveViewInstanceId.Should().Be("trace",
            "两者都有效时以 selectedMainTab 为准");
    }

    [Fact]
    public void Import_CompactTables_Maps_To_LayoutPreferences()
    {
        var layout = Layout(
            DockJson("""{"kind":"leaf","viewInstanceId":"trace"}"""))
            .Replace("\"compactTables\":false", "\"compactTables\":true");
        var result = LegacyWorkspaceImporter.Import(
            layout, """{"version":"window-state/v1","windows":{}}""", Context());

        result.Document.LayoutPreferences!.CompactTables.Should().BeTrue();
    }

    [Fact]
    public void Import_BenchPanel_WindowState_Becomes_A_Floating_Group()
    {
        // MultiFrame 已合并进 send：旧窗口键不再生成浮动窗口，视图 id 由
        // 规范化统一收口（不出现 multiframe）。
        var windowState = """
        {
          "version":"window-state/v1",
          "windows":{
            "MultiFrame":{"left":10,"top":20,"width":800,"height":600,"state":"Normal"},
            "BenchPanel":{"left":30,"top":40,"width":900,"height":700,"state":"Normal"},
            "AppShell":{"left":0,"top":0,"width":1280,"height":720,"state":"Normal"}
          }
        }
        """;
        var result = LegacyWorkspaceImporter.Import(
            Layout(DockJson("""{"kind":"leaf","viewInstanceId":"trace"}""")),
            windowState, Context());

        result.Document.DockTree.FloatingWindows.Should().ContainSingle();
        var bench = result.Document.DockTree.FloatingWindows[0];
        DockNodeJson.Parse(bench.Layout).As<DockLeaf>().ViewInstanceId.Should().Be("bench");
        bench.Left.Should().Be(30);
        result.Document.DockTree.FloatingWindows.Should().NotContain(w =>
            DockNodeJson.Parse(w.Layout).As<DockLeaf>().ViewInstanceId == "trace");
        result.Document.Views.Should().NotContain(v => v.TypeId == "multiframe");
        result.Document.DockTree.Root!.ToJsonString().Should().NotContain("multiframe");
    }

    [Fact]
    public void Import_Rewrites_Multiframe_In_DockLayout_When_Send_Does_Not_Exist()
    {
        var instanceTypes = JsonSerializer.Serialize(new[]
        {
            new { id = "trace", type = "trace", ordinal = 1 },
            new { id = "multiframe", type = "multiframe", ordinal = 1 },
        });
        var dock = """
        {
          "root":{"kind":"tabs","viewInstanceIds":["trace","multiframe"],"activeIndex":1},
          "floating":[]
        }
        """;
        var result = LegacyWorkspaceImporter.Import(
            Layout(dock, instanceTypes), """{"version":"window-state/v1","windows":{}}""", Context());

        result.Document.Views.Should().NotContain(v => v.TypeId == "multiframe");
        result.Document.Views.Should().ContainSingle(v => v.TypeId == "send");
        var root = DockNodeJson.Parse(result.Document.DockTree.Root!);
        root.As<DockTabs>().ViewInstanceIds.Should().BeEquivalentTo(["trace", "send"]);
        AssertDocumentRoundTrips(result.Document);
    }

    [Fact]
    public void Import_Legacy_Dock_Ratio_And_ActiveIndex_Out_Of_Range_Normalize_With_Warning()
    {
        var dock = """
        {
          "root":{"kind":"split","orientation":"Horizontal","ratio":1.5,
            "first":{"kind":"leaf","viewInstanceId":"trace"},
            "second":{"kind":"tabs","viewInstanceIds":["dbc","replay"],"activeIndex":9}},
          "floating":[]
        }
        """;
        var result = LegacyWorkspaceImporter.Import(
            Layout(dock), """{"version":"window-state/v1","windows":{}}""", Context());

        result.Warnings.Should().Contain("LegacyDockLayoutNormalized");
        var root = DockNodeJson.Parse(result.Document.DockTree.Root!);
        var split = root.Should().BeOfType<DockSplit>().Which;
        split.Ratio.Should().BeGreaterThan(0).And.BeLessThan(1,
            "越界比例必须夹进开区间 (0,1)，否则反序列化会再次失败");
        var tabs = split.Second.Should().BeOfType<DockTabs>().Which;
        tabs.ActiveIndex.Should().BeInRange(0, tabs.ViewInstanceIds.Count - 1,
            "活动索引必须夹回有效范围");
        tabs.ViewInstanceIds.Should().BeEquivalentTo(["dbc", "replay"]);

        AssertDocumentRoundTrips(result.Document);
    }

    [Fact]
    public void Import_Legacy_Dock_Missing_Kind_Infers_Leaf_And_Split()
    {
        // 旧文件可能没有 kind 字段；按唯一字段族推断：first/second → split，
        // viewInstanceId → leaf。
        var dock = """
        {
          "root":{"orientation":"Horizontal","ratio":0.5,
            "first":{"viewInstanceId":"trace"},
            "second":{"viewInstanceId":"dbc"}},
          "floating":[]
        }
        """;
        var result = LegacyWorkspaceImporter.Import(
            Layout(dock), """{"version":"window-state/v1","windows":{}}""", Context());

        result.Warnings.Should().Contain("LegacyDockLayoutNormalized");
        var root = DockNodeJson.Parse(result.Document.DockTree.Root!);
        var split = root.Should().BeOfType<DockSplit>().Which;
        split.First.Should().BeOfType<DockLeaf>().Which.ViewInstanceId.Should().Be("trace");
        split.Second.Should().BeOfType<DockLeaf>().Which.ViewInstanceId.Should().Be("dbc");
        result.Document.Views.Single(v => v.InstanceId == "trace").Lifecycle
            .Should().Be(WorkspaceLifecycle.Visible);

        AssertDocumentRoundTrips(result.Document);
    }

    [Fact]
    public void Import_Unreadable_Legacy_DockLayout_Imports_With_Empty_Tree_And_Hidden_Views()
    {
        var result = LegacyWorkspaceImporter.Import(
            Layout("{ not a dock layout"),
            """{"version":"window-state/v1","windows":{}}""",
            Context());

        // 不可读的旧 dockLayout 不得让整份导入失败：降级为空停靠树并明确告警。
        result.Warnings.Should().Contain("LegacyDockLayoutUnreadable");
        result.Warnings.Should().NotContain("LegacyDockLayoutNormalized");
        result.Document.DockTree.Root.Should().BeNull();
        result.Document.DockTree.FloatingWindows.Should().BeEmpty();
        result.Document.Views.Should().NotBeEmpty();
        result.Document.Views.Should().OnlyContain(v => v.Lifecycle == WorkspaceLifecycle.Hidden,
            "空停靠树下所有视图都不可放置，必须标为 hidden 才能通过校验");

        // 生成的文档必须能通过加载校验并完成 Store 往返，否则导入服务会整份拒绝。
        AssertDocumentRoundTrips(result.Document);
    }

    /// <summary>归一化/降级产出的文档必须能过加载校验并完成真实的 Store 往返。</summary>
    private static void AssertDocumentRoundTrips(WorkspaceDocument document)
    {
        var json = WorkspaceDocumentJson.Write(document).ToJsonString();
        var validation = WorkspaceDocumentValidator.Validate(json, originPath: null, Registry());
        validation.Error.Should().BeNull();
        validation.Document.Should().NotBeNull();

        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "imported.pcworkspace.json");
        var store = new WorkspaceStore(new WorkspaceFileStore(), Registry());
        store.Save(document, path).Ok.Should().BeTrue();
        var loaded = store.Load(path);
        loaded.Error.Should().BeNull();
        loaded.Document.Should().NotBeNull();
    }

    // ---- 其余归一化分支：非法 orientation、空 tabs id（折叠到存活子树） ----

    [Fact]
    public void Import_Legacy_Dock_Invalid_Orientation_Defaults_To_Horizontal()
    {
        var dock = """
        {
          "root":{"kind":"split","orientation":"Diagonal","ratio":0.5,
            "first":{"kind":"leaf","viewInstanceId":"trace"},
            "second":{"kind":"leaf","viewInstanceId":"dbc"}},
          "floating":[]
        }
        """;
        var result = LegacyWorkspaceImporter.Import(
            Layout(dock), """{"version":"window-state/v1","windows":{}}""", Context());

        result.Warnings.Should().Contain("LegacyDockLayoutNormalized");
        var split = DockNodeJson.Parse(result.Document.DockTree.Root!).As<DockSplit>();
        split.Orientation.Should().Be(DockOrientation.Horizontal,
            "非法 orientation 必须回退到 Horizontal");

        AssertDocumentRoundTrips(result.Document);
    }

    [Fact]
    public void Import_Legacy_Dock_Empty_Tabs_Ids_Collapses_To_Surviving_Child()
    {
        var dock = """
        {
          "root":{"kind":"split","orientation":"Horizontal","ratio":0.5,
            "first":{"kind":"leaf","viewInstanceId":"trace"},
            "second":{"kind":"tabs","viewInstanceIds":[],"activeIndex":0}},
          "floating":[]
        }
        """;
        var result = LegacyWorkspaceImporter.Import(
            Layout(dock), """{"version":"window-state/v1","windows":{}}""", Context());

        result.Warnings.Should().Contain("LegacyDockLayoutNormalized");
        var root = DockNodeJson.Parse(result.Document.DockTree.Root!);
        root.Should().BeOfType<DockLeaf>().Which.ViewInstanceId.Should().Be("trace",
            "空 tabs id 数组必须丢弃，split 折叠到存活的第一个子节点");

        AssertDocumentRoundTrips(result.Document);
    }

    // ---------- Task 13: 启动仲裁、文件保护与导入服务 ----------

    private sealed class FixedPrompt(WorkspaceImportPromptChoice choice) : IWorkspaceImportPrompt
    {
        public int Calls { get; private set; }

        public WorkspaceImportPromptChoice Ask(string title, string message, Window? owner)
        {
            Calls++;
            return choice;
        }
    }

    private static (WorkspaceImportService Service, WorkspacePaths Paths, string Dir) NewImportService(
        IWorkspaceFileSystem? fileSystem = null, IWorkspaceImportPrompt? prompt = null)
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var paths = new WorkspacePaths(
            Path.Combine(dir, "default.pcworkspace.json"),
            Path.Combine(dir, "recent.json"),
            Path.Combine(dir, "workspace-import.json"),
            Path.Combine(dir, "layout.json"),
            Path.Combine(dir, "window-state.json"));
        var files = new WorkspaceFileStore(fileSystem);
        var store = new WorkspaceStore(files);
        var service = new WorkspaceImportService(
            paths, files, store,
            prompt ?? new FixedPrompt(WorkspaceImportPromptChoice.Skip),
            () => Context(),
            NullLogger<WorkspaceImportService>.Instance);
        return (service, paths, dir);
    }

    [Fact]
    public void Legacy_Missing_Both_Starts_Silent_Untitled()
    {
        var (service, _, _) = NewImportService();
        var result = service.Resolve(explicitPath: null, owner: null);
        result.Document.Should().BeNull();
        result.Error.Should().BeNull();
        result.Imported.Should().BeFalse();
    }

    [Fact]
    public void DefaultWorkspace_Invalid_Is_Not_Overwritten_And_No_Import()
    {
        var (service, paths, _) = NewImportService();
        var invalid = Encoding.UTF8.GetBytes("""{"format":"peakcan-workspace","schemaVersion":1,"views":[]}""");
        File.WriteAllBytes(paths.DefaultWorkspace, invalid);
        File.WriteAllText(paths.LegacyLayout, Layout(
            DockJson("""{"kind":"leaf","viewInstanceId":"trace"}""")));

        var result = service.Resolve(null, null);

        result.Document.Should().BeNull();
        result.Error.Should().NotBeNull();
        result.Warnings.Should().Contain("DefaultWorkspaceInvalid");
        File.ReadAllBytes(paths.DefaultWorkspace).Should().Equal(invalid, "默认工作区损坏时不得覆盖或导入");
    }

    [Fact]
    public void Import_ExistingValidWorkspace_Wins()
    {
        var (service, paths, _) = NewImportService();
        var existing = Encoding.UTF8.GetBytes("""
        {"format":"peakcan-workspace","schemaVersion":1,"name":"existing","views":[],
         "dockTree":{"root":null,"floatingWindows":[]}}
        """);
        File.WriteAllBytes(paths.DefaultWorkspace, existing);
        File.WriteAllText(paths.LegacyLayout, Layout(
            DockJson("""{"kind":"leaf","viewInstanceId":"trace"}""")));
        File.WriteAllText(paths.LegacyWindowState, """{"version":"window-state/v1","windows":{}}""");

        var result = service.Resolve(null, null);

        result.Document!.Name.Should().Be("existing");
        result.Imported.Should().BeFalse();
        File.ReadAllBytes(paths.DefaultWorkspace).Should().Equal(existing,
            "已有有效工作区时以工作区为准，即使导入标记丢失也不重导");
    }

    [Fact]
    public void Explicit_Path_Failure_Does_Not_Fall_Back_To_Default_Or_Import()
    {
        var (service, paths, _) = NewImportService();
        File.WriteAllText(paths.DefaultWorkspace, "{}");
        var missing = Path.Combine(Path.GetDirectoryName(paths.DefaultWorkspace)!, "missing.json");

        var result = service.Resolve(missing, null);

        result.Document.Should().BeNull();
        result.Error.Should().Be(WorkspaceLoadError.Missing);
        File.ReadAllText(paths.DefaultWorkspace).Should().Be("{}");
    }

    [Fact]
    public void Import_OldFiles_Bytes_Unchanged()
    {
        var (service, paths, _) = NewImportService();
        var layout = Layout(DockJson("""{"kind":"leaf","viewInstanceId":"trace"}"""));
        var window = """{"version":"window-state/v1","windows":{}}""";
        File.WriteAllText(paths.LegacyLayout, layout);
        File.WriteAllText(paths.LegacyWindowState, window);
        var layoutHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(paths.LegacyLayout)));
        var windowHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(paths.LegacyWindowState)));

        var result = service.Resolve(null, null);

        result.Imported.Should().BeTrue();
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(paths.LegacyLayout))).Should().Be(layoutHash);
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(paths.LegacyWindowState))).Should().Be(windowHash);
        File.Exists(paths.LegacyLayout).Should().BeTrue("旧文件只作为导入源，不删除");
    }

    [Fact]
    public void Import_SecondStart_Idempotent()
    {
        var (service, paths, _) = NewImportService();
        File.WriteAllText(paths.LegacyLayout, Layout(
            DockJson("""{"kind":"leaf","viewInstanceId":"trace"}""")));
        File.WriteAllText(paths.LegacyWindowState, """{"version":"window-state/v1","windows":{}}""");
        service.Resolve(null, null).Imported.Should().BeTrue();
        var firstBytes = File.ReadAllBytes(paths.DefaultWorkspace);

        var second = service.Resolve(null, null);

        second.Imported.Should().BeFalse();
        second.Document.Should().NotBeNull();
        File.ReadAllBytes(paths.DefaultWorkspace).Should().Equal(firstBytes);
    }

    [Fact]
    public void Legacy_Unreadable_Prompts_Once_And_Keeps_Files()
    {
        var prompt = new FixedPrompt(WorkspaceImportPromptChoice.Skip);
        var (service, paths, _) = NewImportService(prompt: prompt);
        var corrupt = Encoding.UTF8.GetBytes("""{"version":"layout/v1","layout":""");
        File.WriteAllBytes(paths.LegacyLayout, corrupt);
        File.WriteAllText(paths.LegacyWindowState, """{"version":"window-state/v1","windows":{}}""");

        var result = service.Resolve(null, null);

        prompt.Calls.Should().Be(1, "每次启动最多提示一次");
        result.Document.Should().BeNull();
        result.Warnings.Should().Contain("Import_Skipped");
        File.ReadAllBytes(paths.LegacyLayout).Should().Equal(corrupt);
        File.Exists(paths.ImportMarker).Should().BeTrue();
        File.ReadAllText(paths.ImportMarker).Should().Contain("\"skipped\":true");
    }

    /// <summary>
    /// marker 写失败时“已跳过”状态没有落盘；同一服务实例再次 Resolve 会重新走到
    /// 导入分支。内存哨兵必须保证仍然最多提示一次（不能用 marker 作为唯一防线）。
    /// </summary>
    [Fact]
    public void Prompt_Once_Survives_Marker_Write_Failure()
    {
        var prompt = new FixedPrompt(WorkspaceImportPromptChoice.Skip);
        var (service, paths, _) = NewImportService(
            fileSystem: new WriteFailingFileSystem(fileNamePrefix: "workspace-import.json"),
            prompt: prompt);
        File.WriteAllText(paths.LegacyLayout, "{ corrupt");
        File.WriteAllText(paths.LegacyWindowState, """{"version":"window-state/v1","windows":{}}""");

        var first = service.Resolve(null, null);
        var second = service.Resolve(null, null);

        prompt.Calls.Should().Be(1, "marker 写失败也不能让同一启动再次弹窗");
        first.Document.Should().BeNull();
        second.Document.Should().BeNull();
        first.Warnings.Should().Contain("ImportMarkerWriteFailed");
        File.Exists(paths.ImportMarker).Should().BeFalse();
    }

    [Fact]
    public void Import_Write_Failure_Removes_New_Target_And_No_Marker()
    {
        var (service, paths, _) = NewImportService(fileSystem: new WriteFailingFileSystem(
            fileNamePrefix: "default.pcworkspace.json"));
        File.WriteAllText(paths.LegacyLayout, Layout(
            DockJson("""{"kind":"leaf","viewInstanceId":"trace"}""")));
        File.WriteAllText(paths.LegacyWindowState, """{"version":"window-state/v1","windows":{}}""");

        var result = service.Resolve(null, null);

        result.Document.Should().BeNull();
        File.Exists(paths.ImportMarker).Should().BeFalse();
        File.Exists(paths.DefaultWorkspace).Should().BeFalse("写入失败不得留下半成品");
    }

    [Fact]
    public void Import_MarkerWriteFailure_KeepsWorkspaceAndWarns()
    {
        var (service, paths, _) = NewImportService(fileSystem: new WriteFailingFileSystem(
            fileNamePrefix: "workspace-import.json"));
        File.WriteAllText(paths.LegacyLayout, Layout(
            DockJson("""{"kind":"leaf","viewInstanceId":"trace"}""")));
        File.WriteAllText(paths.LegacyWindowState, """{"version":"window-state/v1","windows":{}}""");

        var result = service.Resolve(null, null);

        result.Document.Should().NotBeNull("marker 是辅助审计信息，写失败不得回滚有效工作区");
        result.Imported.Should().BeTrue();
        result.Warnings.Should().Contain("ImportMarkerWriteFailed");
        File.Exists(paths.DefaultWorkspace).Should().BeTrue();
    }

    [Fact]
    public void Import_Step4_Failure_No_Marker()
    {
        var (service, paths, _) = NewImportService(fileSystem: new CorruptAfterWriteFileSystem());
        File.WriteAllText(paths.LegacyLayout, Layout(
            DockJson("""{"kind":"leaf","viewInstanceId":"trace"}""")));
        File.WriteAllText(paths.LegacyWindowState, """{"version":"window-state/v1","windows":{}}""");

        var result = service.Resolve(null, null);

        result.Document.Should().BeNull();
        File.Exists(paths.ImportMarker).Should().BeFalse("步骤 4 失败不得写 marker");
        File.Exists(paths.DefaultWorkspace).Should().BeFalse("本次新建的目标必须删除");
    }

    /// <summary>
    /// 重读失败时目标可能已被另一个进程替换。只有当前字节与本次写入完全一致
    /// （仍归本次导入所有）才允许删除；否则必须保留他人文件。
    /// </summary>
    [Fact]
    public void Import_Reread_Target_Modified_By_Another_Process_Is_Not_Deleted()
    {
        var (service, paths, _) = NewImportService(fileSystem: new SwapAfterMoveFileSystem());
        File.WriteAllText(paths.LegacyLayout, Layout(
            DockJson("""{"kind":"leaf","viewInstanceId":"trace"}""")));
        File.WriteAllText(paths.LegacyWindowState, """{"version":"window-state/v1","windows":{}}""");

        var result = service.Resolve(null, null);

        result.Document.Should().BeNull();
        result.Error.Should().NotBeNull();
        File.Exists(paths.DefaultWorkspace).Should().BeTrue(
            "重读失败时目标字节已不属于本次导入，绝不能删除他人的文件");
        File.ReadAllText(paths.DefaultWorkspace).Should().Be("{swapped");
        File.Exists(paths.ImportMarker).Should().BeFalse();
    }

    /// <summary>
    /// Task 12 结转：旧 floating[] 转成单视图浮动窗口组的行为必须在导入服务层
    /// （含落盘与重读）固化，而不是只靠一次性探针。重读后的文档里该视图必须是
    /// visible，否则校验会把它当成“消失的可见视图”拒绝整份工作区。
    /// </summary>
    [Fact]
    public void Import_Legacy_Floating_Array_Becomes_Visible_Single_View_Floating_Groups()
    {
        var (service, paths, _) = NewImportService();
        var dock = """
        {
          "root":{"kind":"leaf","viewInstanceId":"trace"},
          "floating":[
            {"viewInstanceId":"replay","left":10,"top":20,"width":800,"height":600}
          ]
        }
        """;
        File.WriteAllText(paths.LegacyLayout, Layout(dock));
        File.WriteAllText(paths.LegacyWindowState, """{"version":"window-state/v1","windows":{}}""");

        var result = service.Resolve(null, null);

        result.Imported.Should().BeTrue();
        var document = result.Document!;
        document.DockTree.FloatingWindows.Should().ContainSingle();
        var floating = document.DockTree.FloatingWindows[0];
        DockNodeJson.Parse(floating.Layout).Should().BeOfType<DockLeaf>()
            .Which.ViewInstanceId.Should().Be("replay");
        floating.Width.Should().Be(800);
        document.Views.Single(v => v.InstanceId == "replay").Lifecycle
            .Should().Be(WorkspaceLifecycle.Visible,
                "旧 floating[] 必须转成可见的单视图浮动组，否则重读校验会失败");
    }

    /// <summary>
    /// Task 12 结转：未知停靠节点在导入重读（步骤 5）必须归类为
    /// <see cref="WorkspaceLoadError.UnsupportedNode"/>，并且本次新建的目标与 marker
    /// 都不得残留。
    /// </summary>
    [Fact]
    public void Import_Unknown_Dock_Node_Fails_Reread_As_UnsupportedNode()
    {
        var (service, paths, _) = NewImportService();
        File.WriteAllText(paths.LegacyLayout, Layout(
            DockJson("""{"kind":"mystery"}""")));
        File.WriteAllText(paths.LegacyWindowState, """{"version":"window-state/v1","windows":{}}""");

        var result = service.Resolve(null, null);

        result.Document.Should().BeNull();
        result.Error.Should().Be(WorkspaceLoadError.UnsupportedNode,
            "未知停靠节点只在重读校验阶段归类为 UnsupportedNode");
        File.Exists(paths.DefaultWorkspace).Should().BeFalse("重读失败必须删除本次新建的目标");
        File.Exists(paths.ImportMarker).Should().BeFalse("重读失败不得写 marker");
    }

    [Fact]
    public void Import_Target_Created_Concurrently_Loads_Existing_Workspace_Without_Overwrite()
    {
        var (service, paths, _) = NewImportService(fileSystem: new RaceCreatingFileSystem());
        File.WriteAllText(paths.LegacyLayout, Layout(
            DockJson("""{"kind":"leaf","viewInstanceId":"trace"}""")));
        File.WriteAllText(paths.LegacyWindowState, """{"version":"window-state/v1","windows":{}}""");

        var result = service.Resolve(null, null);

        result.Imported.Should().BeFalse("导入输给并发创建的工作区，不得覆盖");
        result.Document!.Name.Should().Be("race");
        File.ReadAllText(paths.DefaultWorkspace).Should().Contain("\"race\"");
        File.Exists(paths.ImportMarker).Should().BeFalse("并发创建分支不写导入 marker");
    }

    [Fact]
    public void SaveNew_When_Target_Exists_Returns_AlreadyExists_And_Keeps_Original_Bytes()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "default.pcworkspace.json");
        var original = Encoding.UTF8.GetBytes("""{"existing":true}""");
        File.WriteAllBytes(path, original);

        var result = new WorkspaceFileStore().SaveNew(path, """{"new":true}""");

        result.Ok.Should().BeFalse();
        result.Kind.Should().Be(WorkspaceFileError.AlreadyExists);
        result.Error.Should().Be("target exists");
        File.ReadAllBytes(path).Should().Equal(original, "SaveNew 绝不覆盖已存在的目标");
    }

    /// <summary>
    /// 在写出文件名以指定前缀开头的路径时注入 IOException。暂存名由目标文件名派生
    /// （default.pcworkspace.json.&lt;guid&gt;.tmp），前缀匹配同时覆盖 tmp 写入与
    /// marker 直接写目标路径两种场景；读/存在性/删除全部委托真实文件系统。
    /// </summary>
    private sealed class WriteFailingFileSystem(string fileNamePrefix) : IWorkspaceFileSystem
    {
        private readonly PhysicalWorkspaceFileSystem _inner = new();

        private bool ShouldFail(string path) =>
            Path.GetFileName(path).StartsWith(fileNamePrefix, StringComparison.OrdinalIgnoreCase);

        public bool FileExists(string path) => _inner.FileExists(path);

        public bool DirectoryExists(string path) => _inner.DirectoryExists(path);

        public long GetLength(string path) => _inner.GetLength(path);

        public byte[] ReadAllBytes(string path, int maxBytes) => _inner.ReadAllBytes(path, maxBytes);

        public void WriteAllBytes(string path, byte[] bytes)
        {
            if (ShouldFail(path))
                throw new IOException($"injected write failure: {path}");

            _inner.WriteAllBytes(path, bytes);
        }

        public void Move(string sourcePath, string destinationPath, bool overwrite)
            => _inner.Move(sourcePath, destinationPath, overwrite);

        public void Delete(string path) => _inner.Delete(path);

        public IEnumerable<string> EnumerateFiles(string directory, string searchPattern)
            => _inner.EnumerateFiles(directory, searchPattern);

        public void CreateDirectory(string directory) => _inner.CreateDirectory(directory);
    }

    /// <summary>
    /// 写入正常，但第一次重新读取默认工作区时返回损坏 JSON，用于模拟导入步骤 4
    /// （写后重读校验）失败。后续读取返回真实字节，让服务能完成“目标是否仍归
    /// 本次写入所有”的字节核对；其它路径全部委托真实文件系统。
    /// </summary>
    private sealed class CorruptAfterWriteFileSystem : IWorkspaceFileSystem
    {
        private readonly PhysicalWorkspaceFileSystem _inner = new();
        private int _defaultReads;

        private static bool IsDefaultWorkspace(string path) =>
            Path.GetFileName(path).StartsWith("default.pcworkspace.json", StringComparison.OrdinalIgnoreCase);

        public bool FileExists(string path) => _inner.FileExists(path);

        public bool DirectoryExists(string path) => _inner.DirectoryExists(path);

        public long GetLength(string path) => _inner.GetLength(path);

        public byte[] ReadAllBytes(string path, int maxBytes) =>
            IsDefaultWorkspace(path) && Interlocked.Increment(ref _defaultReads) == 1
                ? Encoding.UTF8.GetBytes("{broken")
                : _inner.ReadAllBytes(path, maxBytes);

        public void WriteAllBytes(string path, byte[] bytes) => _inner.WriteAllBytes(path, bytes);

        public void Move(string sourcePath, string destinationPath, bool overwrite)
            => _inner.Move(sourcePath, destinationPath, overwrite);

        public void Delete(string path) => _inner.Delete(path);

        public IEnumerable<string> EnumerateFiles(string directory, string searchPattern)
            => _inner.EnumerateFiles(directory, searchPattern);

        public void CreateDirectory(string directory) => _inner.CreateDirectory(directory);
    }

    /// <summary>
    /// 保存成功后立刻把默认工作区替换成另一份内容，模拟“写盘后、重读前被别的进程
    /// 改写”的竞态；用于验证导入服务不会删除已不归本次导入所有的目标文件。
    /// </summary>
    private sealed class SwapAfterMoveFileSystem : IWorkspaceFileSystem
    {
        private static readonly byte[] SwappedBytes = Encoding.UTF8.GetBytes("{swapped");

        private readonly PhysicalWorkspaceFileSystem _inner = new();

        private static bool IsDefaultWorkspace(string path) =>
            Path.GetFileName(path).StartsWith("default.pcworkspace.json", StringComparison.OrdinalIgnoreCase);

        public bool FileExists(string path) => _inner.FileExists(path);

        public bool DirectoryExists(string path) => _inner.DirectoryExists(path);

        public long GetLength(string path) => _inner.GetLength(path);

        public byte[] ReadAllBytes(string path, int maxBytes) => _inner.ReadAllBytes(path, maxBytes);

        public void WriteAllBytes(string path, byte[] bytes) => _inner.WriteAllBytes(path, bytes);

        public void Move(string sourcePath, string destinationPath, bool overwrite)
        {
            _inner.Move(sourcePath, destinationPath, overwrite);
            if (IsDefaultWorkspace(destinationPath))
                _inner.WriteAllBytes(destinationPath, SwappedBytes);
        }

        public void Delete(string path) => _inner.Delete(path);

        public IEnumerable<string> EnumerateFiles(string directory, string searchPattern)
            => _inner.EnumerateFiles(directory, searchPattern);

        public void CreateDirectory(string directory) => _inner.CreateDirectory(directory);
    }

    /// <summary>
    /// 第一次询问默认工作区“是否存在”时回答不存在；下一次（SaveNew 的写前检查）
    /// 创建一份有效工作区并回答存在，模拟“检查后目标被他人创建”的竞态。
    /// 其它路径全部委托真实文件系统。
    /// </summary>
    private sealed class RaceCreatingFileSystem : IWorkspaceFileSystem
    {
        private const string RaceWorkspace = """
        {"format":"peakcan-workspace","schemaVersion":1,"name":"race","views":[],
         "dockTree":{"root":null,"floatingWindows":[]}}
        """;

        private readonly PhysicalWorkspaceFileSystem _inner = new();
        private int _defaultProbes;

        private static bool IsDefaultWorkspace(string path) =>
            Path.GetFileName(path).Equals("default.pcworkspace.json", StringComparison.OrdinalIgnoreCase);

        public bool FileExists(string path)
        {
            if (!IsDefaultWorkspace(path))
                return _inner.FileExists(path);

            if (Interlocked.Increment(ref _defaultProbes) == 1)
                return false;

            if (!_inner.FileExists(path))
                _inner.WriteAllBytes(path, Encoding.UTF8.GetBytes(RaceWorkspace));
            return true;
        }

        public bool DirectoryExists(string path) => _inner.DirectoryExists(path);

        public long GetLength(string path) => _inner.GetLength(path);

        public byte[] ReadAllBytes(string path, int maxBytes) => _inner.ReadAllBytes(path, maxBytes);

        public void WriteAllBytes(string path, byte[] bytes) => _inner.WriteAllBytes(path, bytes);

        public void Move(string sourcePath, string destinationPath, bool overwrite)
            => _inner.Move(sourcePath, destinationPath, overwrite);

        public void Delete(string path) => _inner.Delete(path);

        public IEnumerable<string> EnumerateFiles(string directory, string searchPattern)
            => _inner.EnumerateFiles(directory, searchPattern);

        public void CreateDirectory(string directory) => _inner.CreateDirectory(directory);
    }
}
