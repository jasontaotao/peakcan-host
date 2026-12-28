using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL.Offline;
using PeakCan.Host.Infrastructure.CanChannels;
using PeakCan.Host.Infrastructure.HIL;

namespace PeakCan.Host.Infrastructure.Tests.HIL;

public sealed class OfflineScenarioPlayerTests
{
    [Fact]
    public async Task InjectsTimelineFramesIntoVirtualChannel()
    {
        var root = Directory.CreateTempSubdirectory("peakcan-offline-");
        var path = Path.Combine(root.FullName, "offline.json");
        var scenario = new OfflineScenario("smoke", 500,
            [new OfflineFrameInjection(10, 0x123, "0102"),
             new OfflineFrameInjection(20, 0x1ABCDE, "010203", true)], 10.0);
        OfflineScenarioCodec.Save(path, scenario);
        await using var channel = new VirtualChannel();
        var frames = new List<CanFrame>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.FrameReceived += frame =>
        {
            lock (frames)
            {
                frames.Add(frame);
                if (frames.Count == 2) gate.TrySetResult();
            }
        };

        try
        {
            await channel.ConnectAsync(BaudRate.CanFd1Mbps, fd: true);
            await using var player = OfflineScenarioPlayer.Start(channel, path);
            await gate.Task.WaitAsync(TimeSpan.FromSeconds(2));
            player.ThrowIfFailed();
            lock (frames)
            {
                Assert.Equal(0x123u, frames[0].Id.Raw);
                Assert.Equal(FrameFormat.Standard, frames[0].Id.Format);
                Assert.Equal(new byte[] { 1, 2 }, frames[0].Data.ToArray());
                Assert.Equal(0x1ABCDEu, frames[1].Id.Raw);
                Assert.True(frames[1].Id.IsExtended);
                Assert.Equal(FrameSource.Environment, frames[1].FrameSource);
            }
        }
        finally
        {
            if (Directory.Exists(root.FullName)) Directory.Delete(root.FullName, recursive: true);
        }
    }

    [Fact]
    public void WriteMetadata_RecordsScenarioHashAndShape()
    {
        var root = Directory.CreateTempSubdirectory("peakcan-offline-meta-");
        try
        {
            var scenarioPath = Path.Combine(root.FullName, "offline.json");
            var outputPath = Path.Combine(root.FullName, "output.result.json");
            OfflineScenarioCodec.Save(scenarioPath, new OfflineScenario("meta", 100, [
                new OfflineFrameInjection(0, 0x100, "00") ]));

            var metadataPath = OfflineScenarioPlayer.WriteMetadata(scenarioPath, outputPath);
            var metadata = System.Text.Json.JsonSerializer.Deserialize<OfflineScenarioMetadata>(
                File.ReadAllText(metadataPath), PeakCan.HIL.Core.HIL.Serialization.HILJsonOptions.Default);

            Assert.NotNull(metadata);
            Assert.Equal("meta", metadata!.ScenarioName);
            Assert.Equal(1, metadata.FrameCount);
            Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                File.ReadAllBytes(scenarioPath))), metadata.ScenarioHash);
        }
        finally
        {
            if (Directory.Exists(root.FullName)) Directory.Delete(root.FullName, recursive: true);
        }
    }
}
