using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceStoreTests
{
    [Fact]
    public void Save_Partial_Write_Failure_Preserves_Original()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var original = new byte[] { 0x7B, 0x22, 0x61, 0x22, 0x3A, 0x31, 0x7D };
        File.WriteAllBytes(path, original);

        using var lockStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        var result = new WorkspaceStore(new WorkspaceFileStore()).Save(MinimalDocument(), path);

        result.Ok.Should().BeFalse();
        result.Error.Should().Be(WorkspaceSaveError.IoError);
        lockStream.Dispose();
        File.ReadAllBytes(path).Should().Equal(original);
    }

    [Fact]
    public void Load_Bounded_Read_After_Growth_Is_TooLarge()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".pcworkspace.json");
        File.WriteAllText(path, "{}");
        var fs = new GrowingFileSystem(path, WorkspaceFileStore.MaxWorkspaceFileBytes + 1024);
        var store = new WorkspaceStore(new WorkspaceFileStore(fs));

        var result = store.Load(path);

        result.Error.Should().Be(WorkspaceLoadError.TooLarge);
        result.Document.Should().BeNull("超限读取不得返回部分数据");
    }

    [Fact]
    public void Load_InvalidPath_Is_InvalidPath_Not_Corrupt()
    {
        var store = new WorkspaceStore(new WorkspaceFileStore());
        store.Load("").Error.Should().Be(WorkspaceLoadError.InvalidPath);
        store.Load(Path.GetTempPath()).Error.Should().Be(WorkspaceLoadError.InvalidPath);
        store.Load("C:\\bad<>|path.json").Error.Should().Be(WorkspaceLoadError.InvalidPath);
    }

    [Fact]
    public void Load_Bom_Accepted_And_Save_Writes_No_Bom()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".pcworkspace.json");
        File.WriteAllBytes(path, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(MinimalJson)]);

        var store = new WorkspaceStore(new WorkspaceFileStore());
        var loaded = store.Load(path);
        loaded.Document.Should().NotBeNull();

        var saved = store.Save(loaded.Document!, path);
        saved.Ok.Should().BeTrue();
        File.ReadAllBytes(path)[0].Should().NotBe(0xEF, "保存必须写无 BOM UTF-8");
    }

    [Fact]
    public void Save_Stale_Tmp_Cleanup_Warning()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var stale = path + ".deadbeef.tmp";
        File.WriteAllText(stale, "old");
        var fs = new LockedStaleTmpFileSystem(stale); // EnumerateFiles 命中，Delete 抛 IOException
        var store = new WorkspaceStore(new WorkspaceFileStore(fs));

        var result = store.Save(MinimalDocument(), path);

        result.Ok.Should().BeTrue();
        result.Warnings.Should().Contain(w => w.Contains("stale tmp", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Stale_Tmp_Cleanup_Does_Not_Delete_Active_Tmp()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var active = path + ".active.tmp";
        var bytes = new byte[] { 1, 2, 3 };
        File.WriteAllBytes(active, bytes);
        using var hold = new FileStream(active, FileMode.Open, FileAccess.Read, FileShare.None);

        var result = new WorkspaceStore(new WorkspaceFileStore()).Save(MinimalDocument(), path);

        result.Ok.Should().BeTrue("被其它进程锁定的 tmp 只能跳过，不能阻塞保存");
        hold.Dispose();
        File.ReadAllBytes(active).Should().Equal(bytes);
    }

    [Fact]
    public void Load_NewerVersion_Rejected()
    {
        var path = WriteTemp("""{"format":"peakcan-workspace","schemaVersion":2,"views":[],"dockTree":{"root":null,"floatingWindows":[]}}""");
        var result = new WorkspaceStore(new WorkspaceFileStore()).Load(path);
        result.Error.Should().Be(WorkspaceLoadError.NewerVersion);
    }

    [Fact]
    public void RoundTrip_Two_Saves_Preserves_Unknown_And_Reserved_Content()
    {
        var path = WriteTemp("""
        {
          "format":"peakcan-workspace","schemaVersion":1,"name":"n",
          "views":[{"type":"trace","instance":"trace","lifecycle":"visible","state":{},"futureView":1}],
          "dockTree":{"root":{"kind":"leaf","viewInstanceId":"trace","futureNode":1},
            "activeViewInstanceId":"trace","floatingWindows":[],"futureTree":2},
          "layoutPreferences":{"compactTables":false,"futurePref":3},
          "resources":[{"id":"r1","kind":"dbc","path":"a.dbc"},{"id":"r2","kind":"dbc","path":"b.dbc"}],"sessionBindings":[],
          "sharedEvidence":null,"timeCursor":null,"linkGroups":[],
          "followOptions":{"futureFollow":4},"futureTop":5
        }
        """);
        var store = new WorkspaceStore(new WorkspaceFileStore());

        var first = store.Load(path).Document!;
        store.Save(first, path).Ok.Should().BeTrue();
        var second = store.Load(path).Document!;
        store.Save(second, path).Ok.Should().BeTrue();
        var third = store.Load(path).Document!;

        var json = WorkspaceDocumentJson.Write(third);
        json["futureTop"]!.GetValue<int>().Should().Be(5);
        json["dockTree"]!["futureTree"]!.GetValue<int>().Should().Be(2);
        json["dockTree"]!["root"]!["futureNode"]!.GetValue<int>().Should().Be(1);
        json["views"]![0]!["futureView"]!.GetValue<int>().Should().Be(1);
        json["layoutPreferences"]!["futurePref"]!.GetValue<int>().Should().Be(3);
        json["followOptions"]!["futureFollow"]!.GetValue<int>().Should().Be(4);
        var resourcePaths = json["resources"]!.AsArray()
            .Select(x => x!["path"]!.GetValue<string>())
            .ToArray();
        var expectedResourcePaths = new[] { "a.dbc", "b.dbc" };
        resourcePaths.Should().Equal(expectedResourcePaths, "保留区数组顺序不得变化");
    }

    [Fact]
    public void First_Save_To_New_Path_Round_Trips()
    {
        // 协调器首次保存（_currentDocument 为空）必须先落一个能被校验器接受的文件。
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "first.pcworkspace.json");
        var store = new WorkspaceStore(new WorkspaceFileStore());
        var empty = new WorkspaceDocument(
            1, "", null, [], new WorkspaceDockTree(null, null, [], null), null,
            new JsonArray(), new JsonArray(), null, null, new JsonArray(), new JsonObject(), null, null);

        var saved = store.Save(empty, path);

        saved.Ok.Should().BeTrue(saved.Message);
        var loaded = store.Load(path);
        loaded.Error.Should().BeNull(loaded.Message);
        loaded.Document!.Name.Should().Be("");
        loaded.Document.Views.Should().BeEmpty();
        loaded.Document.DockTree.Root.Should().BeNull();
    }

    [Fact]
    public void Load_Unknown_Dock_Node_Is_Unsupported()
    {
        var path = WriteTemp("""
        {"format":"peakcan-workspace","schemaVersion":1,"views":[],
         "dockTree":{"root":{"kind":"futureNode","payload":1},"floatingWindows":[]}}
        """);
        var bytes = File.ReadAllBytes(path);

        var result = new WorkspaceStore(new WorkspaceFileStore()).Load(path);

        result.Error.Should().Be(WorkspaceLoadError.UnsupportedNode);
        File.ReadAllBytes(path).Should().Equal(bytes, "UnsupportedNode 只表示拒绝加载，不得修改原文件");
    }

    [Fact]
    public void Load_Malformed_Dock_Node_Is_Corrupt()
    {
        var path = WriteTemp("""
        {"format":"peakcan-workspace","schemaVersion":1,"views":[],
         "dockTree":{"root":{"kind":"tabs","viewInstanceIds":["a"],"activeIndex":3},"floatingWindows":[]}}
        """);

        new WorkspaceStore(new WorkspaceFileStore()).Load(path).Error
            .Should().Be(WorkspaceLoadError.Corrupt);
    }

    [Fact]
    public void Save_Serialization_Failure_Zero_Writes()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var original = Encoding.UTF8.GetBytes("""{"keep":true}""");
        File.WriteAllBytes(path, original);
        var broken = MinimalDocument() with { Name = null! }; // 序列化显式拒绝 null name

        var result = new WorkspaceStore(new WorkspaceFileStore()).Save(broken, path);

        result.Ok.Should().BeFalse();
        result.Error.Should().Be(WorkspaceSaveError.Serialization);
        File.ReadAllBytes(path).Should().Equal(original);
    }

    [Fact]
    public void Save_Invalid_Dock_Node_Is_Serialization_Not_Throw()
    {
        // Ruling 3：Write 会重解析 dock 节点，坏节点抛 InvalidDataException，
        // 必须归类为结构化 Serialization 失败，而不是裸抛。
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var original = Encoding.UTF8.GetBytes("""{"keep":true}""");
        File.WriteAllBytes(path, original);
        var badRoot = JsonNode.Parse(
            """{"kind":"tabs","viewInstanceIds":["a"],"activeIndex":3}""")!.AsObject();
        var broken = MinimalDocument() with
        {
            DockTree = new WorkspaceDockTree(badRoot, null, [], null),
        };

        var result = new WorkspaceStore(new WorkspaceFileStore()).Save(broken, path);

        result.Ok.Should().BeFalse();
        result.Error.Should().Be(WorkspaceSaveError.Serialization);
        File.ReadAllBytes(path).Should().Equal(original);
    }

    [Fact]
    public void SaveAs_Failure_Preserves_Original_File()
    {
        var dir = Directory.CreateTempSubdirectory();
        var oldPath = Path.Combine(dir.FullName, "old.pcworkspace.json");
        var newPath = Path.Combine(dir.FullName, "new.pcworkspace.json");
        var oldBytes = Encoding.UTF8.GetBytes("""{"old":1}""");
        File.WriteAllBytes(oldPath, oldBytes);
        Directory.CreateDirectory(newPath); // 新路径被目录占用，替换必失败

        var document = MinimalDocument() with { OriginPath = oldPath };
        var result = new WorkspaceStore(new WorkspaceFileStore())
            .SaveAs(document, oldPath, newPath);

        result.Ok.Should().BeFalse();
        result.Document.Should().BeNull();
        File.ReadAllBytes(oldPath).Should().Equal(oldBytes);
    }

    [Fact]
    public void SaveAs_NonEmpty_ReservedResources_Rewrites_Paths_Without_Warning()
    {
        var dir = Directory.CreateTempSubdirectory();
        var oldPath = Path.Combine(dir.FullName, "old.pcworkspace.json");
        var newPath = Path.Combine(dir.FullName, "new.pcworkspace.json");
        File.WriteAllText(oldPath, "{}");
        var document = MinimalDocument() with
        {
            Resources = [JsonNode.Parse("""{"id":"r1","kind":"dbc","path":"a.dbc"}""")!],
            OriginPath = oldPath,
        };

        var result = new WorkspaceStore(new WorkspaceFileStore())
            .SaveAs(document, oldPath, newPath);

        result.Ok.Should().BeTrue();
        result.Warnings.Should().NotContain("ReservedResourcesNotRebased",
            "9b 已实现路径重写，不再有保留区未重定位 warning");
        result.Warnings.Should().NotContain("UnknownResourcePathNotRebased");
        var saved = result.Document!;
        saved.OriginPath.Should().Be(newPath);
        saved.Resources[0]!["path"]!.GetValue<string>().Should().Be("a.dbc",
            "同目录另存为时相对路径仍指向同一文件");
        saved.Resources[0]!["pathKind"]!.GetValue<string>().Should().Be("relative");
    }

    [Fact]
    public void SaveAs_Rewrites_Relative_Resource_Paths()
    {
        var dir = Directory.CreateTempSubdirectory();
        var oldPath = Path.Combine(dir.FullName, "old.pcworkspace.json");
        var newDir = Directory.CreateDirectory(Path.Combine(dir.FullName, "nested")).FullName;
        var newPath = Path.Combine(newDir, "new.pcworkspace.json");
        var target = Path.Combine(dir.FullName, "data", "a.asc");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "payload");

        var document = DocumentBuilder.WithResources(
            new JsonObject { ["id"] = "r1", ["kind"] = "asc", ["path"] = "data/a.asc", ["pathKind"] = "relative" });
        var store = new WorkspaceStore(new WorkspaceFileStore());

        var result = store.SaveAs(document, oldPath, newPath);

        result.Ok.Should().BeTrue(result.Message);
        var saved = store.Load(newPath).Document!;
        var path = saved.Resources.Single()!["path"]!.GetValue<string>();
        path.Should().Be("../data/a.asc".Replace('/', Path.DirectorySeparatorChar));
        Path.GetFullPath(Path.Combine(newDir, path)).Should().Be(Path.GetFullPath(target));
        result.Warnings.Should().NotContain("ReservedResourcesNotRebased");
    }

    [Fact]
    public void RebaseResourcePath_CrossDrive_Becomes_Absolute()
    {
        var (path, kind) = WorkspaceStore.RebaseResourcePath(
            @"C:\data\a.asc", "relative", @"C:\ws", @"D:\ws");

        kind.Should().Be("absolute");
        path.Should().Be(@"C:\data\a.asc");
    }

    [Fact]
    public void RebaseResourcePath_SameDrive_Stays_Relative()
    {
        var (path, kind) = WorkspaceStore.RebaseResourcePath(
            @"C:\data\a.asc", "relative", @"C:\ws", @"C:\ws\nested");

        kind.Should().Be("relative");
        // newDir 比 oldDir 深一层，目标 C:\data 在共同根之下：需上溯两级。
        path.Should().Be(Path.Combine("..", "..", "data", "a.asc"));
    }

    [Fact]
    public void SaveAs_UnknownKind_With_Valid_Path_Rewrites_To_Same_Target()
    {
        var dir = Directory.CreateTempSubdirectory();
        var oldPath = Path.Combine(dir.FullName, "old.pcworkspace.json");
        var newDir = Directory.CreateDirectory(Path.Combine(dir.FullName, "nested")).FullName;
        var newPath = Path.Combine(newDir, "new.pcworkspace.json");
        var target = Path.Combine(dir.FullName, "data", "a.asc");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "payload");

        var document = DocumentBuilder.WithResources(
            new JsonObject { ["id"] = "r1", ["kind"] = "futureKind", ["path"] = "data/a.asc", ["pathKind"] = "relative" });

        var result = new WorkspaceStore(new WorkspaceFileStore()).SaveAs(document, oldPath, newPath);

        result.Ok.Should().BeTrue(result.Message);
        result.Warnings.Should().NotContain("UnknownResourcePathNotRebased");
        var saved = new WorkspaceStore(new WorkspaceFileStore()).Load(newPath).Document!;
        var resource = saved.Resources.Single()!;
        resource["kind"]!.GetValue<string>().Should().Be("futureKind");
        var path = resource["path"]!.GetValue<string>();
        Path.GetFullPath(Path.Combine(newDir, path)).Should().Be(Path.GetFullPath(target));
    }

    [Fact]
    public void SaveAs_UnknownKind_Without_Valid_Path_Keeps_Raw_And_Warns()
    {
        var dir = Directory.CreateTempSubdirectory();
        var oldPath = Path.Combine(dir.FullName, "old.pcworkspace.json");
        var newPath = Path.Combine(dir.FullName, "new.pcworkspace.json");
        var raw = new JsonObject { ["id"] = "r1", ["kind"] = "futureKind", ["payload"] = 7 };
        var document = DocumentBuilder.WithResources(raw);

        var result = new WorkspaceStore(new WorkspaceFileStore()).SaveAs(document, oldPath, newPath);

        result.Ok.Should().BeTrue(result.Message);
        result.Warnings.Should().Contain("UnknownResourcePathNotRebased");
        var saved = new WorkspaceStore(new WorkspaceFileStore()).Load(newPath).Document!;
        JsonNode.DeepEquals(saved.Resources.Single()!, raw).Should().BeTrue();
    }

    [Fact]
    public void RebaseResourcePath_UncTarget_Becomes_Absolute()
    {
        // UNC 目标与本地目标目录不同根：必须保留绝对 UNC 形式。
        var unc = @"\\server\share\logs\trace.asc";
        var (path, kind) = WorkspaceStore.RebaseResourcePath(
            unc, "relative", @"\\server\share\proj", @"C:\ws");

        kind.Should().Be("absolute");
        path.Should().Be(unc);
    }

    [Fact]
    public void SaveAs_CrossRoot_Resource_Writes_Absolute_Path()
    {
        // 旧工作区位于 UNC、目标在本地临时目录：SaveAs 层面也必须落成 absolute。
        var dir = Directory.CreateTempSubdirectory();
        var newDir = Directory.CreateDirectory(Path.Combine(dir.FullName, "nested")).FullName;
        var newPath = Path.Combine(newDir, "new.pcworkspace.json");
        var oldPath = @"\\server\share\proj\ws.pcworkspace.json";
        var document = DocumentBuilder.WithResources(
            new JsonObject { ["id"] = "r1", ["kind"] = "asc", ["path"] = "data/a.asc", ["pathKind"] = "relative" });

        var result = new WorkspaceStore(new WorkspaceFileStore()).SaveAs(document, oldPath, newPath);

        result.Ok.Should().BeTrue(result.Message);
        var saved = new WorkspaceStore(new WorkspaceFileStore()).Load(newPath).Document!;
        var resource = saved.Resources.Single()!;
        resource["pathKind"]!.GetValue<string>().Should().Be("absolute");
        resource["path"]!.GetValue<string>().Should().Be(@"\\server\share\proj\data\a.asc");
    }

    [Fact]
    public void SaveAs_Absolute_Resource_Path_Stays_Byte_Identical()
    {
        var dir = Directory.CreateTempSubdirectory();
        var oldPath = Path.Combine(dir.FullName, "old.pcworkspace.json");
        var newPath = Path.Combine(dir.FullName, "new.pcworkspace.json");
        var target = Path.Combine(dir.FullName, "data", "a.asc");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "payload");
        var raw = new JsonObject
        {
            ["id"] = "r1",
            ["kind"] = "asc",
            ["path"] = target,
            ["pathKind"] = "absolute",
            ["role"] = "primary",
        };
        var document = DocumentBuilder.WithResources(raw);

        var result = new WorkspaceStore(new WorkspaceFileStore()).SaveAs(document, oldPath, newPath);

        result.Ok.Should().BeTrue(result.Message);
        result.Warnings.Should().BeEmpty();
        var saved = new WorkspaceStore(new WorkspaceFileStore()).Load(newPath).Document!;
        JsonNode.DeepEquals(saved.Resources.Single()!, raw).Should().BeTrue(
            "pathKind=absolute 的条目必须原样保留");
    }

    [Fact]
    public void SaveAs_Does_Not_Modify_Resource_Files()
    {
        var dir = Directory.CreateTempSubdirectory();
        var oldPath = Path.Combine(dir.FullName, "old.pcworkspace.json");
        var newPath = Path.Combine(dir.FullName, "new.pcworkspace.json");
        var target = Path.Combine(dir.FullName, "data", "a.asc");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "payload");
        var before = SHA256.HashData(File.ReadAllBytes(target));

        var document = DocumentBuilder.WithResources(
            new JsonObject { ["id"] = "r1", ["kind"] = "asc", ["path"] = "data/a.asc", ["pathKind"] = "relative" });
        var result = new WorkspaceStore(new WorkspaceFileStore()).SaveAs(document, oldPath, newPath);

        result.Ok.Should().BeTrue(result.Message);
        SHA256.HashData(File.ReadAllBytes(target)).Should().Equal(
            before, "SaveAs 只写工作区文件，不得修改被引用的资源文件");
    }

    [Fact]
    public void SaveAs_Invalid_NewPath_With_Resources_Returns_InvalidPath()
    {
        var dir = Directory.CreateTempSubdirectory();
        var oldPath = Path.Combine(dir.FullName, "old.pcworkspace.json");
        var document = DocumentBuilder.WithResources(
            new JsonObject { ["id"] = "r1", ["kind"] = "asc", ["path"] = "data/a.asc", ["pathKind"] = "relative" });

        var result = new WorkspaceStore(new WorkspaceFileStore())
            .SaveAs(document, oldPath, string.Empty);

        result.Ok.Should().BeFalse();
        result.Error.Should().Be(WorkspaceSaveError.InvalidPath);
        result.Document.Should().BeNull();
        result.Warnings.Should().BeEmpty("非法目标路径必须在触碰资源/写盘前结构化拒绝");
    }

    [Fact]
    public void SaveAs_Malformed_OldPath_Falls_Back_To_NewPath_Base()
    {
        var dir = Directory.CreateTempSubdirectory();
        var newDir = Directory.CreateDirectory(Path.Combine(dir.FullName, "nested")).FullName;
        var newPath = Path.Combine(newDir, "new.pcworkspace.json");
        var document = DocumentBuilder.WithResources(
            new JsonObject { ["id"] = "r1", ["kind"] = "asc", ["path"] = "data/a.asc", ["pathKind"] = "relative" });

        // 旧路径为空（非法）：以目标自身为基准，等价于不重定位，且不得裸抛。
        var result = new WorkspaceStore(new WorkspaceFileStore())
            .SaveAs(document, string.Empty, newPath);

        result.Ok.Should().BeTrue(result.Message);
        var saved = new WorkspaceStore(new WorkspaceFileStore()).Load(newPath).Document!;
        var path = saved.Resources.Single()!["path"]!.GetValue<string>();
        path.Should().Be(Path.Combine("data", "a.asc"));
        Path.GetFullPath(Path.Combine(newDir, path)).Should().Be(
            Path.GetFullPath(Path.Combine(newDir, "data", "a.asc")),
            "旧基准失效时相对路径保持相对目标目录不变");
    }

    [Fact]
    public void Load_Invalid_Utf8_Inside_String_Is_Corrupt_Not_Replaced()
    {
        // 合法 JSON 字符串值内嵌非法 UTF-8：replacement fallback 会静默变成 U+FFFD
        // 并成功解析，导致同版本“无损”失真。必须归类 Corrupt。
        var json = """
        {"format":"peakcan-workspace","schemaVersion":1,"name":"ab&eacute;",
         "views":[],"dockTree":{"root":null,"floatingWindows":[]}}
        """.Replace("&eacute;", "é", StringComparison.Ordinal);
        var bytes = Encoding.UTF8.GetBytes(json);
        var index = Array.IndexOf(bytes, (byte)0xA9); // é 的第二个字节 (0xC3 0xA9)
        index.Should().BeGreaterThanOrEqualTo(0);
        bytes[index] = 0xFF;
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".pcworkspace.json");
        File.WriteAllBytes(path, bytes);

        var result = new WorkspaceStore(new WorkspaceFileStore()).Load(path);

        result.Document.Should().BeNull();
        result.Error.Should().Be(WorkspaceLoadError.Corrupt);
        result.Message.Should().Contain("UTF-8");
        File.ReadAllBytes(path).Should().Equal(bytes, "加载失败不得改写原文件");
    }

    [Fact]
    public void Save_TooLarge_Is_Structured_And_Keeps_Original_File()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var original = new byte[] { 0x7B, 0x7D };
        File.WriteAllBytes(path, original);
        var huge = MinimalDocument() with
        {
            Views =
            [
                new WorkspaceViewEntry(
                    "trace", "trace", WorkspaceLifecycle.Visible,
                    new JsonObject
                    {
                        ["blob"] = new string('x', (int)WorkspaceFileStore.MaxWorkspaceFileBytes + 1024),
                    },
                    null),
            ],
        };

        var result = new WorkspaceStore(new WorkspaceFileStore()).Save(huge, path);

        result.Ok.Should().BeFalse();
        result.Error.Should().Be(WorkspaceSaveError.TooLarge);
        File.ReadAllBytes(path).Should().Equal(original);
        Directory.GetFiles(dir.FullName, "*.tmp").Should().BeEmpty();
    }

    [Fact]
    public void Save_Size_Limit_Uses_Utf8_Bytes_Not_Char_Count()
    {
        // 中文字符每字符 3 字节：字符数低于上限、UTF-8 字节数超限，必须拒绝。
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        var json = new string('中', (int)(WorkspaceFileStore.MaxWorkspaceFileBytes / 3) + 1);

        var result = new WorkspaceFileStore().Save(path, json);

        result.Ok.Should().BeFalse();
        result.Kind.Should().Be(WorkspaceFileError.TooLarge);
        File.Exists(path).Should().BeFalse();
    }

    private static WorkspaceDocument MinimalDocument() => new(
        1, "test", null,
        [new WorkspaceViewEntry("trace", "trace", WorkspaceLifecycle.Visible, new JsonObject(), null)],
        new WorkspaceDockTree(DockNodeJson.Write(new DockLeaf("trace")), "trace", [], null),
        new WorkspaceLayoutPreferences(false, null),
        new JsonArray(), new JsonArray(), null, null, new JsonArray(), new JsonObject(), null, null);

    /// <summary>
    /// 最小合法文档：空视图、空停靠树、给定 resources。资源节点先深拷贝，
    /// 避免调用方传入的节点已挂父节点或与文档共享可变实例。
    /// </summary>
    private static class DocumentBuilder
    {
        public static WorkspaceDocument WithResources(params JsonNode?[] resources) => new(
            1, "test", null,
            [],
            new WorkspaceDockTree(null, null, [], null),
            null,
            new JsonArray(resources.Select(r => r?.DeepClone()).ToArray()),
            new JsonArray(), null, null, new JsonArray(), new JsonObject(), null, null);
    }

    private const string MinimalJson = """
    {"format":"peakcan-workspace","schemaVersion":1,"views":[],
     "dockTree":{"root":null,"floatingWindows":[]}}
    """;

    private static string WriteTemp(string json)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".pcworkspace.json");
        File.WriteAllText(path, json);
        return path;
    }

    /// <summary>GetLength 返回小值、ReadAllBytes 返回超限数组，模拟“检查后文件增长”。</summary>
    private sealed class GrowingFileSystem(string path, long grownLength) : IWorkspaceFileSystem
    {
        private readonly string _path = Path.GetFullPath(path);
        private readonly PhysicalWorkspaceFileSystem _physical = new();

        public bool FileExists(string candidate) => _physical.FileExists(candidate);

        public bool DirectoryExists(string candidate) => _physical.DirectoryExists(candidate);

        public long GetLength(string candidate)
            => IsGrownFile(candidate) ? 2L : _physical.GetLength(candidate);

        public byte[] ReadAllBytes(string candidate, int maxBytes)
            => IsGrownFile(candidate)
                ? new byte[grownLength]
                : _physical.ReadAllBytes(candidate, maxBytes);

        public void WriteAllBytes(string candidate, byte[] bytes)
            => _physical.WriteAllBytes(candidate, bytes);

        public void Move(string sourcePath, string destinationPath, bool overwrite)
            => _physical.Move(sourcePath, destinationPath, overwrite);

        public void Delete(string candidate) => _physical.Delete(candidate);

        public IEnumerable<string> EnumerateFiles(string directory, string searchPattern)
            => _physical.EnumerateFiles(directory, searchPattern);

        public void CreateDirectory(string directory) => _physical.CreateDirectory(directory);

        private bool IsGrownFile(string candidate)
            => string.Equals(Path.GetFullPath(candidate), _path, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>EnumerateFiles 命中陈旧 tmp，Delete 抛 IOException 模拟清理失败。</summary>
    private sealed class LockedStaleTmpFileSystem(string staleTmp) : IWorkspaceFileSystem
    {
        private readonly PhysicalWorkspaceFileSystem _physical = new();

        public bool FileExists(string path) => _physical.FileExists(path);

        public bool DirectoryExists(string path) => _physical.DirectoryExists(path);

        public long GetLength(string path) => _physical.GetLength(path);

        public byte[] ReadAllBytes(string path, int maxBytes) => _physical.ReadAllBytes(path, maxBytes);

        public void WriteAllBytes(string path, byte[] bytes) => _physical.WriteAllBytes(path, bytes);

        public void Move(string sourcePath, string destinationPath, bool overwrite)
            => _physical.Move(sourcePath, destinationPath, overwrite);

        public void Delete(string path)
        {
            if (string.Equals(path, staleTmp, StringComparison.OrdinalIgnoreCase))
                throw new IOException("stale tmp is locked");

            _physical.Delete(path);
        }

        public IEnumerable<string> EnumerateFiles(string directory, string searchPattern) => [staleTmp];

        public void CreateDirectory(string directory) => _physical.CreateDirectory(directory);
    }
}
