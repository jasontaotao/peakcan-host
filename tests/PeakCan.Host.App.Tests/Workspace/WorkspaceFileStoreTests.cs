using System.IO;
using FluentAssertions;
using PeakCan.Host.App.Workspace.Layout;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceFileStoreTests
{
    [Fact]
    public void Save_Then_Load_RoundTrips()
    {
        var path = TempFile();
        new WorkspaceFileStore().Save(path, "{\"a\":1}").Ok.Should().BeTrue();

        new WorkspaceFileStore().Load(path).Json.Should().Be("{\"a\":1}");
    }

    [Fact]
    public void Save_When_Target_Path_Is_A_Directory_Returns_Error_And_Keeps_Original()
    {
        // 确定性失败：把目标路径做成目录，写入必然失败（Windows 下不依赖 ACL）。
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.json");
        Directory.CreateDirectory(path);

        var result = new WorkspaceFileStore().Save(path, "{\"new\":true}");

        result.Ok.Should().BeFalse();
        result.Error.Should().NotBeNullOrWhiteSpace();
        Directory.Exists(path).Should().BeTrue("失败不得删除或替换目标");
    }

    [Fact]
    public void Load_Missing_File_Returns_Null_Json_Without_Throwing()
    {
        var result = new WorkspaceFileStore().Load(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json"));

        result.Json.Should().BeNull();
        result.Error.Should().BeNull();
    }

    [Fact]
    public void Load_Corrupt_Json_Returns_Error_Not_Exception()
    {
        var path = TempFile();
        File.WriteAllText(path, "{ not json");

        var result = new WorkspaceFileStore().Load(path);

        result.Json.Should().BeNull();
        result.Error.Should().Contain("corrupt", because: "损坏原因必须可显示给用户");
    }

    [Fact]
    public void Save_Does_Not_Leave_Temp_File_On_Failure()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.json");
        Directory.CreateDirectory(path); // 目标被目录占用 → 替换失败

        var result = new WorkspaceFileStore().Save(path, "{}");

        result.Ok.Should().BeFalse();
        Directory.GetFiles(dir.FullName, "*.tmp").Should().BeEmpty();
    }

    private static string TempFile()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        File.WriteAllText(path, "{}");
        return path;
    }
}
