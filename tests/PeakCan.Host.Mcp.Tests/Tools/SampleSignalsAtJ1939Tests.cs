using System.Globalization;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.J1939;
using PeakCan.Host.Analysis.ChatTools;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.Analysis.J1939;
using PeakCan.Host.Analysis.Nm;
using PeakCan.Host.Core.J1939;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Mcp.Context;
using PeakCan.Host.Mcp.Session;
using PeakCan.Host.Mcp.Tools;
using Xunit;

namespace PeakCan.Host.Mcp.Tests.Tools;

public sealed class SampleSignalsAtJ1939Tests
{
    [Fact]
    public async Task Samples_ReassembledTpMessage()
    {
        var payload = Enumerable.Range(0, 49).Select(i => (byte)(i + 1)).ToArray();
        var cm = TpCmMessage.Bam((ushort)payload.Length, 7, 0x00FEF1).Encode();
        var lines = new List<string>
        {
            $"   1.000000 01  {J1939Id.Compose(6, 0x00EC00, 0x01, 0xFF):X8}x  8  {Convert.ToHexString(cm)}",
        };
        for (var i = 0; i < 7; i++)
        {
            var chunk = payload.Skip(i * 7).Take(7).ToArray();
            var data = new TpDtMessage((byte)(i + 1), chunk).Encode();
            var ts = (1.01 + i * 0.01).ToString("F6", CultureInfo.InvariantCulture);
            lines.Add($"   {ts} 01  {J1939Id.Compose(6, 0x00EB00, 0x01, 0xFF):X8}x  8  {Convert.ToHexString(data)}");
        }

        var ascPath = Path.Combine(Path.GetTempPath(), $"tp-{Guid.NewGuid():N}.asc");
        var dbcPath = Path.Combine(Path.GetTempPath(), $"tp-{Guid.NewGuid():N}.dbc");
        await File.WriteAllLinesAsync(ascPath, lines);
        try
        {
            await using var store = new HeadlessTraceStore();
            var load = await store.LoadAsync(ascPath, default);
            var rawCount = store.GetFrames(load.SourceId).Count;

            var composed = SessionFrameComposer.Compose(
                store.GetFrames(load.SourceId), new J1939ReassemblyService());
            composed.Count.Should().BeGreaterThan(rawCount);
            // Compose 把虚拟帧追加在原始帧之后；第一条虚拟帧就是重组消息。
            var virtualFrame = composed[rawCount];

            var dbc = new DbcService(NullLogger<DbcService>.Instance);
            var nm = new NmAnalysisService(store, dbc);
            using var ctx = new HeadlessChatToolContext(store, dbc, nm);
            var session = new SessionTools(store, dbc, ctx);

            var dbcId = 0x80000000u | virtualFrame.Id;
            await File.WriteAllTextAsync(dbcPath, $"""
VERSION ""
BO_ {dbcId} TpMsg: 8 ECU
 SG_ TpSig : 0|16@1+ (1,0) [0|65535] "" ECU
""");
            (await session.LoadDbcAsync(dbcPath, default)).Should().Contain("\"ok\":true");

            var tool = new SampleSignalsAtTool(ctx, NullLogger<SampleSignalsAtTool>.Instance);
            var key = $"0x{dbcId:X8}.TpSig";
            var rawJson = await tool.ExecuteAsync(
                $$"""{"signal_keys":["{{key}}"],"timestamps":[2.0]}""", default);
            var json = JsonNode.Parse(rawJson)!.AsObject();
            var signal = json["signals"]!.AsArray()[0]!.AsObject();

            signal.ContainsKey("error").Should().BeFalse(
                signal["error"]?.GetValue<string>());
            var sample = signal["samples"]!.AsArray()[0]!;
            sample["v"]!.GetValue<double>().Should().BeApproximately(513, 1e-9);
            sample["frame_t"]!.GetValue<double>().Should().BeGreaterThan(1.0);
        }
        finally
        {
            File.Delete(ascPath);
            File.Delete(dbcPath);
        }
    }
}
