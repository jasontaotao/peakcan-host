using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Services.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Bench;

public sealed class BenchPanelStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bench-store-" + Guid.NewGuid().ToString("N"));
    private string PathFor(string name) => Path.Combine(_dir, name);

    public BenchPanelStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private BenchPanelStore NewStore(string? file = null) =>
        new(NullLogger<BenchPanelStore>.Instance, PathFor(file ?? "bench-panel.json"));

    private static BenchPanelLayout SampleLayout() => new(
        PeriodMs: 250,
        Cards: new[]
        {
            new BenchPanelCard(BenchCardRole.Ctrl, "BMS_Status", "SOC", 929u),
            new BenchPanelCard(BenchCardRole.Mon, "BMS_Status", "PackVoltage", 929u),
        },
        MuxBranches: new Dictionary<string, ushort> { ["BMS_CellVolt"] = 1 },
        StoppedGroups: StoppedGroupsSample,
        CollapsedGroups: Array.Empty<string>());

    // CA1861：常量数组只创建一次，避免每次调用 SampleLayout 都分配。
    private static readonly string[] StoppedGroupsSample = { "BMS_CellVolt" };

    [Fact]
    public void Save_Then_Load_RoundTrips()
    {
        var store = NewStore();
        store.Save(SampleLayout());

        var loaded = NewStore().Load();

        loaded.PeriodMs.Should().Be(250);
        loaded.Cards.Should().HaveCount(2);
        loaded.Cards[0].SignalName.Should().Be("SOC");
        loaded.Cards[1].Role.Should().Be(BenchCardRole.Mon);
        loaded.MuxBranches["BMS_CellVolt"].Should().Be(1);
        loaded.StoppedGroups.Should().ContainSingle().Which.Should().Be("BMS_CellVolt");
    }

    [Fact]
    public void Missing_File_Returns_Empty_Without_Reset_Flag()
    {
        var store = NewStore("nope.json");

        store.Load().Should().BeEquivalentTo(BenchPanelLayout.Empty);
        store.WasReset.Should().BeFalse();
    }

    [Fact]
    public void Corrupt_File_Returns_Empty_And_Flags_Reset()
    {
        File.WriteAllText(PathFor("corrupt.json"), "{ this is not json");

        var store = NewStore("corrupt.json");
        var layout = store.Load();

        layout.Cards.Should().BeEmpty();
        layout.PeriodMs.Should().Be(100);
        store.WasReset.Should().BeTrue();
    }

    [Fact]
    public void Oversized_File_Is_Treated_As_Empty_And_Flags_Reset()
    {
        var path = PathFor("huge.json");
        File.WriteAllBytes(path, new byte[BenchPanelStore.MaxLoadFileBytes + 1]);

        var store = NewStore("huge.json");
        store.Load().Cards.Should().BeEmpty();
        store.WasReset.Should().BeTrue();
    }

    [Fact]
    public void Unknown_Version_Is_Reset_Not_Thrown()
    {
        File.WriteAllText(PathFor("v2.json"), """{"version":2,"periodMs":50,"cards":[]}""");

        var store = NewStore("v2.json");
        store.Load().PeriodMs.Should().Be(100);
        store.WasReset.Should().BeTrue();
    }

    [Fact]
    public void Save_Uses_Atomic_Move_And_Leaves_No_Tmp()
    {
        var store = NewStore();
        store.Save(SampleLayout());

        File.Exists(PathFor("bench-panel.json")).Should().BeTrue();
        Directory.GetFiles(_dir, "*.tmp").Should().BeEmpty();
    }

    [Fact]
    public void Save_Clamps_Period_Into_Range()
    {
        var store = NewStore();
        store.Save(SampleLayout() with { PeriodMs = 0 });

        NewStore().Load().PeriodMs.Should().Be(100, "0 超出 1..60000，回落默认 100");
    }

    // Controller ruling: spec §9.4 展示的是字符串枚举（"ctrl"/"mon"），不是 0/1；
    // 同时 muxBranches 的键必须逐字保留（报文名），不能被 DictionaryKeyPolicy 改写。
    [Fact]
    public void Save_Writes_Lowercase_Role_And_Verbatim_Mux_Keys()
    {
        var store = NewStore();
        store.Save(SampleLayout());

        var json = File.ReadAllText(PathFor("bench-panel.json"));
        json.Should().Contain("\"role\": \"ctrl\"");
        json.Should().Contain("\"BMS_CellVolt\"");
    }
}
