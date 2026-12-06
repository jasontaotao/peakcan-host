using System.IO;
using FluentAssertions;
using PeakCan.Host.App.Models;
using PeakCan.Host.App.Services.Transmit;

namespace PeakCan.Host.App.Tests.Services.Transmit;

public sealed class TransmitLibraryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pk-" + Guid.NewGuid().ToString("N"));
    public TransmitLibraryTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string LegacySend => Path.Combine(_dir, "send-library.json");
    private string LegacySeq => Path.Combine(_dir, "sequences.json");
    private string NewPath => Path.Combine(_dir, "transmit-library.json");

    [Fact]
    public void Save_And_Load_RoundTrips_Config()
    {
        var lib = new TransmitLibrary(NewPath);
        lib.Add(new SavedTransmitConfig(
            "cfg", null, TransmitRunMode.Sequential, 50, 2,
            [new SavedTransmitRow { Kind = TransmitRowKind.Raw, RawId = 0x123, DataHex = "AA" }],
            DateTimeOffset.UtcNow));

        var loaded = lib.LoadOrMigrate(out _);
        loaded.Should().ContainSingle();
        loaded[0].Rows[0].RawId.Should().Be(0x123u);
        loaded[0].DelayMs.Should().Be(50);
    }

    [Fact]
    public void Migration_Preserves_Duplicate_Frame_Names()
    {
        File.WriteAllText(LegacySend, """
        { "Version": 1, "Frames": [
          { "Name": "dup", "RawId": 257, "DataHex": "AA" },
          { "Name": "dup", "RawId": 258, "DataHex": "BB" }
        ] }
        """);
        var lib = new TransmitLibrary(NewPath, LegacySend, LegacySeq);
        var loaded = lib.LoadOrMigrate(out var report);

        loaded.Select(c => c.Name).Should().BeEquivalentTo(["dup", "dup (2)"]);
        report.Skipped.Should().Be(0);
        loaded.SelectMany(c => c.Rows).Select(r => r.RawId).Should().BeEquivalentTo([257u, 258u]);
    }

    [Fact]
    public void Migration_Maps_Sequences_With_Mode_Delay_Iterations()
    {
        File.WriteAllText(LegacySeq, """
        { "Version": 1, "Sequences": [
          { "Name": "seq", "Mode": 1, "DelayMs": 20, "Iterations": 3,
            "Rows": [ { "Kind": 0, "Id": 256, "DataHex": "DEADBEEF" } ] }
        ] }
        """);
        var lib = new TransmitLibrary(NewPath, LegacySend, LegacySeq);
        var loaded = lib.LoadOrMigrate(out _);

        loaded.Single().Mode.Should().Be(TransmitRunMode.Sequential);
        loaded.Single().DelayMs.Should().Be(20);
        loaded.Single().Iterations.Should().Be(3);
        loaded.Single().Rows.Should().ContainSingle();
    }

    [Fact]
    public void Migration_Skips_Corrupt_Entry_And_Reports_It()
    {
        File.WriteAllText(LegacySend, """
        { "Version": 1, "Frames": [ { "Name": "ok", "RawId": 1 }, { "RawId": "bad" } ] }
        """);
        var lib = new TransmitLibrary(NewPath, LegacySend, LegacySeq);
        var loaded = lib.LoadOrMigrate(out var report);

        loaded.Should().ContainSingle(c => c.Name == "ok");
        report.Skipped.Should().Be(1);
        report.Warnings.Should().NotBeEmpty();
    }

    [Fact]
    public void Migration_Does_Not_Modify_Legacy_Files()
    {
        var original = """{ "Version": 1, "Frames": [ { "Name": "x", "RawId": 1 } ] }""";
        File.WriteAllText(LegacySend, original);
        var lib = new TransmitLibrary(NewPath, LegacySend, LegacySeq);
        lib.LoadOrMigrate(out _);

        File.ReadAllText(LegacySend).Should().Be(original);
        File.Exists(NewPath).Should().BeTrue();
    }

    [Fact]
    public void Migration_Reads_Real_Lowercase_Envelope_And_Dbc_Signal_Values()
    {
        // 真实旧文件由 SendFrameLibrary / SequenceLibrary 写入：信封键是小写
        // （version/frames/sequences），行字段是 PascalCase。
        File.WriteAllText(LegacySend, """
        { "version": 1, "frames": [ { "Name": "f", "RawId": 1, "DataHex": "AA", "BitRateSwitch": true } ] }
        """);
        File.WriteAllText(LegacySeq, """
        { "version": 1, "sequences": [
          { "Name": "s", "Mode": 0, "DelayMs": 0, "Iterations": 1, "Rows": [
            { "Kind": 1, "DbcMessageName": "EngineStatus",
              "DbcSignalValues": [ { "Name": "Rpm", "Value": 1200.0 } ] } ] }
        ] }
        """);
        var lib = new TransmitLibrary(NewPath, LegacySend, LegacySeq);
        var loaded = lib.LoadOrMigrate(out var report);

        report.Skipped.Should().Be(0);
        loaded.Should().HaveCount(2);
        loaded[0].Rows[0].IsBitRateSwitch.Should().BeTrue();
        var dbc = loaded[1].Rows[0];
        dbc.Kind.Should().Be(TransmitRowKind.Dbc);
        dbc.DbcMessageName.Should().Be("EngineStatus");
        dbc.SignalValues.Should().ContainSingle().Which.Value.Should().Be(1200.0);
    }
}
