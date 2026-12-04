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
    public void Load_When_Path_Is_A_Directory_Returns_Error()
    {
        // 目录不是缺失：必须返回明确错误，不能当作"没有文件"静默成功。
        var dir = Directory.CreateTempSubdirectory();

        var result = new WorkspaceFileStore().Load(dir.FullName);

        result.Json.Should().BeNull();
        result.Error.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Load_When_Path_Is_Invalid_Returns_Error_Not_Exception()
    {
        // Windows 不允许的字符（< > | " 等）会让 FileInfo/ReadAllText 抛 ArgumentException。
        // 期望结构化错误而不是抛出。
        var invalid = "C:\\bad<>|path.json";
        var act = () => new WorkspaceFileStore().Load(invalid);
        var result = act.Should().NotThrow().Subject;
        result.Json.Should().BeNull();
        result.Error.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Save_Replace_Failure_Preserves_Original_File_Bytes()
    {
        // Minor-3 反向锚点：目标存在真实文件、且替换阶段失败时，原文件字节必须一字不差。
        // 用 FileShare.None 独占锁目标文件 —— Windows 下 File.Move(overwrite:true) 会因目标
        // 被占用而抛 IOException，确定性触发"替换阶段失败"，无需引入生产端 mock 钩子。
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.json");
        var originalBytes = new byte[] { 0x7B, 0x22, 0x61, 0x22, 0x3A, 0x31, 0x7D }; // {"a":1}
        File.WriteAllBytes(path, originalBytes);

        using var lockStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        var result = new WorkspaceFileStore().Save(path, "{\"new\":true}");

        result.Ok.Should().BeFalse("目标被独占时保存必须失败");
        result.Error.Should().NotBeNullOrWhiteSpace("失败必须给出诊断");

        // 释放锁后核对原文件 SHA-256 完全未变。
        lockStream.Dispose();
        var afterBytes = File.ReadAllBytes(path);
        afterBytes.Should().Equal(originalBytes, "替换阶段失败不得修改原文件");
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

    [Fact]
    public void Save_Payload_At_Load_Limit_Is_Accepted()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        var json = new string('a', (int)WorkspaceFileStore.MaxWorkspaceFileBytes);

        var result = new WorkspaceFileStore().Save(path, json);

        result.Ok.Should().BeTrue("上限本身必须可保存（加载检查是 >，不是 >=）");
        new FileInfo(path).Length.Should().Be(WorkspaceFileStore.MaxWorkspaceFileBytes);
    }

    [Fact]
    public void Save_Payload_Above_Load_Limit_Returns_TooLarge_Without_Writing()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.json");

        var result = new WorkspaceFileStore().Save(
            path, new string('a', (int)WorkspaceFileStore.MaxWorkspaceFileBytes + 1));

        result.Ok.Should().BeFalse();
        result.Kind.Should().Be(WorkspaceFileError.TooLarge);
        File.Exists(path).Should().BeFalse("超限拒绝必须零写盘");
        Directory.GetFiles(dir.FullName).Should().BeEmpty("不得留下 tmp");
    }

    private static string TempFile()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        File.WriteAllText(path, "{}");
        return path;
    }
}
