using System.Security.Cryptography;
using PeakCan.HIL.Core;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Infrastructure.HIL;

namespace PeakCan.Host.Infrastructure.Tests.HIL;

public class AscFrameSinkFactoryTests
{
    private static string GetTempDir() => Path.Combine(Path.GetTempPath(), $"hil_sink_{Guid.NewGuid():N}");

    [Fact]
    public async Task CompletedLog_IdentifiesOnlyTheClosedCase_AndMatchesActualAscBytesAndClock()
    {
        var folder = Directory.CreateTempSubdirectory("hil-log-");
        try
        {
            var factory = new AscFrameSinkFactory(folder.FullName, "TS");
            using (var empty = factory.Create("同名", 0)) { }
            using (var sink = factory.Create("同名", 1))
            {
                Assert.NotNull(sink);
                sink.Write(new CanFrame(new CanId(0x100, FrameFormat.Standard), new byte[] { 0x01 },
                    FrameFlags.None, new ChannelId(0x51), new Timestamp(100000)));
                sink.Write(new CanFrame(new CanId(0x100, FrameFormat.Extended), new byte[] { 0x20, 0x0A },
                    FrameFlags.Fd, new ChannelId(0x52), new Timestamp(123456)));
                Assert.Empty(factory.CompletedLogs);
            }

            var log = Assert.Single(factory.CompletedLogs).Value;
            Assert.Same(log, factory.CompletedLogs[1]);
            Assert.Equal("同名_1_TS.asc", log.FileName);
            Assert.Equal(100000UL, log.OriginUs);
            Assert.Equal(2, log.Channels[0x52]);
            var bytes = await File.ReadAllBytesAsync(Path.Combine(folder.FullName, log.FileName));
            Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), log.Sha256);
            using var stream = new MemoryStream(bytes);
            var frames = await AscParser.ParseAsync(stream, new ReplayOptions());
            Assert.Equal(2, frames.Count);
            Assert.Equal(log.Channels[0x52], frames[1].Channel);
            Assert.True(frames[1].IsExtended);
            Assert.Equal(0.023456, frames[1].Timestamp, 6);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void Create_ProducesNamedFile_AtExpectedPath()
    {
        var dir = GetTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var factory = new AscFrameSinkFactory(dir, "20260815_120000_000");
            using var sink = factory.Create("Brake_Test", 2);
            Assert.NotNull(sink);
            Assert.True(File.Exists(Path.Combine(dir, "Brake_Test_2_20260815_120000_000.asc")));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void Create_LongName_TruncatesTo100()
    {
        var dir = GetTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var factory = new AscFrameSinkFactory(dir, "TS");
            using var sink = factory.Create(new string('中', 200), 0);
            var file = Directory.GetFiles(dir, "*.asc").Single();
            var fileName = Path.GetFileNameWithoutExtension(file);
            Assert.True(fileName.Length <= 100 + "_0_TS".Length, $"file name too long: {fileName.Length}");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void Create_MissingDirectory_ReturnsNull_NoThrow()
    {
        var factory = new AscFrameSinkFactory(Path.Combine(Path.GetTempPath(), $"does_not_exist_{Guid.NewGuid():N}"), "TS");
        Assert.Null(factory.Create("Case", 0));   // A8: 降级 null，不抛
    }
}
