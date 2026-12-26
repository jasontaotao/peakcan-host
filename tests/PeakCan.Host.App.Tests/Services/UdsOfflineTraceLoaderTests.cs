using System.IO;
using System.Text;
using FluentAssertions;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.Core.Replay;
using Xunit;

namespace PeakCan.Host.App.Tests.Services;

public sealed class UdsOfflineTraceLoaderTests
{
    private static string TempPath(string extension)
        => Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}{extension}");

    [Fact]
    public async Task Missing_file_throws_specific_error()
    {
        var loader = new UdsOfflineTraceLoader();
        var act = () => loader.LoadAsync(TempPath(".asc"));
        await act.Should().ThrowAsync<UdsOfflineLoadException>()
            .WithMessage("*不存在*");
    }

    [Fact]
    public async Task File_over_limit_is_rejected_explicitly()
    {
        var path = TempPath(".asc");
        await File.WriteAllBytesAsync(path, new byte[64]);
        var loader = new UdsOfflineTraceLoader(new ReplayOptions(MaxFileSizeBytes: 16));

        var act = () => loader.LoadAsync(path);

        await act.Should().ThrowAsync<UdsOfflineLoadException>()
            .WithMessage("*超过上限*16*"); // 消息里给出的是该实例实际生效的上限
    }

    [Fact]
    public async Task Asc_extension_dispatches_to_asc_parser_and_reports_format()
    {
        var path = TempPath(".asc");
        await File.WriteAllTextAsync(path,
            "date Mon Nov 26 10:00:00 2026\n" +
            " 0.000 1  7E0             Rx   d 3 02 10 01\n");

        var loader = new UdsOfflineTraceLoader();
        var result = await loader.LoadAsync(path);

        result.Format.Should().Be("ASC");
        result.Frames.Should().ContainSingle();
        result.Frames[0].Id.Should().Be(0x7E0u);
    }

    [Fact]
    public async Task Corrupt_blf_is_reported_as_a_format_error()
    {
        var path = TempPath(".blf");
        await File.WriteAllBytesAsync(path, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });

        var act = () => new UdsOfflineTraceLoader().LoadAsync(path);

        await act.Should().ThrowAsync<UdsOfflineLoadException>()
            .WithMessage("*格式*");
    }

    [Fact]
    public async Task Unsupported_extension_is_rejected()
    {
        var path = TempPath(".txt");
        await File.WriteAllTextAsync(path, "hello");
        var loader = new UdsOfflineTraceLoader();

        var act = () => loader.LoadAsync(path);

        await act.Should().ThrowAsync<UdsOfflineLoadException>()
            .WithMessage("*不支持*");
    }

    private const string AscOneFrame =
        "date Mon Nov 26 10:00:00 2026\n" +
        " 0.000 1  7E0             Rx   d 3 02 10 01\n";

    /// <summary>
    /// 最小可解析 BLF：LOGG + 140 字节 FileStatistics + 1 字节对象间填充 +
    /// 一个 CAN_MESSAGE 对象。填充字节会命中 parser 的「读 4 字节、回退 3 字节」
    /// 扫描，因此可以区分「整文件哈希」与「解析器读到的字节流哈希」。
    /// </summary>
    internal static byte[] MinimalBlf(byte[]? data = null)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        writer.Write(Encoding.ASCII.GetBytes("LOGG"));
        writer.Write(new byte[140]);          // FileStatistics（FileHeaderSize = 144）
        writer.Write((byte)0x00);             // 对象间填充
        writer.Write(Encoding.ASCII.GetBytes("LOBJ"));
        writer.Write((ushort)32);             // header_size
        writer.Write((ushort)1);              // header_version
        writer.Write((uint)48);               // object_size = 32 header + 16 body
        writer.Write((uint)1);                // object_type = CAN_MESSAGE
        writer.Write((uint)0);                // object_flags
        writer.Write((ushort)0);              // client_index
        writer.Write((ushort)0);              // reserved
        writer.Write((ulong)0);               // timestamp
        writer.Write((ushort)1);              // channel
        writer.Write((byte)0);                // flags
        writer.Write((byte)8);                // dlc
        writer.Write((uint)0x7E0);            // frame id
        writer.Write(data ?? new byte[8]);    // data
        writer.Flush();
        return ms.ToArray();
    }

    [Fact]
    public async Task Load_Returns_Full_File_Sha256_Matching_WorkspaceHasher()
    {
        var path = TempPath(".asc");
        await File.WriteAllTextAsync(path, AscOneFrame);

        var result = await new UdsOfflineTraceLoader().LoadAsync(path);
        var expected = await new Sha256WorkspaceContentHasher().ComputeAsync(path);

        result.SourceFingerprint.Should().Be(expected,
            "指纹必须与 9b 工作区哈希器同口径：完整原始文件字节");
        WorkspaceFingerprint.IsValid(result.SourceFingerprint).Should().BeTrue();
    }

    [Fact]
    public async Task Load_Blf_Fingerprint_Matches_Workspace_Hasher()
    {
        var path = TempPath(".blf");
        await File.WriteAllBytesAsync(path, MinimalBlf());

        var result = await new UdsOfflineTraceLoader().LoadAsync(path);
        var expected = await new Sha256WorkspaceContentHasher().ComputeAsync(path);

        result.Frames.Should().ContainSingle();
        result.SourceFingerprint.Should().Be(expected,
            "BLF 的扫描循环会重复读对象间填充；按「解析器读到的字节」哈希会得到不同值");
    }

    [Fact]
    public async Task Load_Blf_Tail_Bytes_Change_Fingerprint()
    {
        var path = TempPath(".blf");
        var bytes = MinimalBlf();
        await File.WriteAllBytesAsync(path, bytes);
        var before = await new UdsOfflineTraceLoader().LoadAsync(path);

        await File.WriteAllBytesAsync(path, [.. bytes, 0x11, 0x22, 0x33]);
        var after = await new UdsOfflineTraceLoader().LoadAsync(path);

        // ReplayFrame 是 record，但 byte[] Data 按引用比较；两次解析各自 new 数组，
        // 用 Equal 会误报。结构等价 + 严格顺序才是「帧完全相同」的本意。
        after.Frames.Should().BeEquivalentTo(before.Frames, options => options.WithStrictOrdering(),
            "尾部残片不参与解析，帧必须完全相同");
        after.SourceFingerprint.Should().NotBe(before.SourceFingerprint,
            "指纹覆盖完整文件，不能只哈希解析出来的帧数据");
    }

    [Fact]
    public async Task Load_Returns_Content_Fingerprint_Stable_Across_Paths()
    {
        var first = TempPath(".asc");
        var second = TempPath(".asc");
        await File.WriteAllTextAsync(first, AscOneFrame);
        File.Copy(first, second, overwrite: true);

        var loader = new UdsOfflineTraceLoader();

        (await loader.LoadAsync(first)).SourceFingerprint
            .Should().Be((await loader.LoadAsync(second)).SourceFingerprint,
                "同一内容换路径仍是同一源");
    }

    [Fact]
    public async Task Load_Changed_Content_Changes_Fingerprint()
    {
        var path = TempPath(".asc");
        await File.WriteAllTextAsync(path, AscOneFrame);
        var loader = new UdsOfflineTraceLoader();
        var before = await loader.LoadAsync(path);

        await File.WriteAllTextAsync(path, AscOneFrame + " 0.001 1  7E8             Rx   d 2 50 01\n");
        var after = await loader.LoadAsync(path);

        after.Frames.Should().HaveCount(2);
        after.SourceFingerprint.Should().NotBe(before.SourceFingerprint);
    }
}
