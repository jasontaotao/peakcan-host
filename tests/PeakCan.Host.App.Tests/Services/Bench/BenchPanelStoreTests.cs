using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging;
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
        // schema v3 起被支持，此用例改用 v4 表达「未知版本」。
        File.WriteAllText(PathFor("v4.json"), """{"version":4,"periodMs":50,"cards":[]}""");

        var store = NewStore("v4.json");
        store.Load().PeriodMs.Should().Be(100);
        store.WasReset.Should().BeTrue();
    }

    /// <summary>
    /// MUST-FIX：显式 null 集合必须折叠成空集合，不能让 BranchFor/CaptureLayout 拿到 null。
    /// 语义选择：JSON 合法、版本正确，只是集合缺失 → 按空集合恢复，不算「损坏重置」
    /// （WasReset = false），因此不会触发「布局文件损坏，已重置」提示。
    /// </summary>
    [Fact]
    public void Explicit_Null_Collections_Load_As_Empty_Without_Reset()
    {
        File.WriteAllText(PathFor("nulls.json"),
            """{"version":1,"cards":[],"muxBranches":null,"stoppedGroups":null,"collapsedGroups":null}""");

        var store = NewStore("nulls.json");
        var layout = store.Load();

        layout.Should().BeEquivalentTo(BenchPanelLayout.Empty);
        store.WasReset.Should().BeFalse("显式 null 是合法 JSON，不是损坏文件");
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

    /// <summary>
    /// 独立的 store + 文件路径（每个用例一份新文件名，避免与既有用例互相覆盖）。
    /// 注意 <see cref="BenchPanelStore"/> 的第二个参数是<b>文件路径</b>，不是目录。
    /// </summary>
    private (BenchPanelStore Store, string Path) NewIsolatedStore()
    {
        var path = PathFor("v2-" + Guid.NewGuid().ToString("N") + ".json");
        return (new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, path), path);
    }

    private (BenchPanelStore Store, string Path) NewIsolatedStore(ILogger<BenchPanelStore> logger)
    {
        var path = PathFor("v2-" + Guid.NewGuid().ToString("N") + ".json");
        return (new BenchPanelStore(logger, path), path);
    }

    /// <summary>最小日志捕获：只收 Warning 及以上的格式化消息。</summary>
    private sealed class CapturingLogger : ILogger<BenchPanelStore>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public void Unknown_ControlKind_Is_Logged_With_Message_And_Signal_Name()
    {
        // spec §6.3：日志记录同样列出 (messageName, signalName) 清单。
        var logger = new CapturingLogger();
        var (store, path) = NewIsolatedStore(logger);
        File.WriteAllText(path, """
            { "version": 2, "periodMs": 100,
              "cards": [
                { "role": "Mon", "messageName": "BMS_Status", "signalName": "PackVoltage", "originalMessageId": 1, "controlKind": "bogus" },
                { "role": "Mon", "messageName": "BMS_Status", "signalName": "PackCurrent", "originalMessageId": 1, "controlKind": "Gauge" }
              ],
              "muxBranches": {}, "stoppedGroups": [], "collapsedGroups": [] }
            """);

        store.Load();

        var warning = logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning).Which;
        warning.Message.Should().Contain("BMS_Status.PackVoltage",
            "诊断日志必须点名具体是哪张卡被降级");
        warning.Message.Should().NotContain("PackCurrent", "能识别的卡不应出现在告警清单里");
    }

    [Fact]
    public void No_Unknown_ControlKind_Logs_Nothing()
    {
        var logger = new CapturingLogger();
        var (store, path) = NewIsolatedStore(logger);
        File.WriteAllText(path, """
            { "version": 2, "periodMs": 100,
              "cards": [ { "role": "Mon", "messageName": "M", "signalName": "A", "originalMessageId": 1, "controlKind": "Gauge" } ],
              "muxBranches": {}, "stoppedGroups": [], "collapsedGroups": [] }
            """);

        store.Load();

        logger.Entries.Should().BeEmpty("全部识别成功时不应产生任何告警噪音");
    }

    [Fact]
    public void V1_File_Loads_With_Null_ControlKind_And_No_Reset()
    {
        var (store, path) = NewIsolatedStore();
        File.WriteAllText(path, """
            { "version": 1, "periodMs": 100,
              "cards": [ { "role": "Ctrl", "messageName": "M", "signalName": "S", "originalMessageId": 929 } ],
              "muxBranches": {}, "stoppedGroups": [], "collapsedGroups": [] }
            """);

        var layout = store.Load();

        store.WasReset.Should().BeFalse();
        layout.Cards.Should().HaveCount(1);
        layout.Cards[0].ControlKind.Should().BeNull();
        layout.Cards[0].MessageName.Should().Be("M");
    }

    [Fact]
    public void V2_Round_Trips_ControlKind()
    {
        var (store, path) = NewIsolatedStore();
        var layout = new BenchPanelLayout(
            PeriodMs: 100,
            Cards: new[]
            {
                new BenchPanelCard(BenchCardRole.Mon, "M", "S", 929, BenchControlKind.Gauge),
            },
            MuxBranches: new Dictionary<string, ushort>(),
            StoppedGroups: Array.Empty<string>(),
            CollapsedGroups: Array.Empty<string>());

        store.Save(layout);
        // 重新读同一文件（第二个构造参数是文件路径，不是目录）。
        var reloaded = new BenchPanelStore(NullLogger<BenchPanelStore>.Instance,
            path).Load();

        reloaded.Cards[0].ControlKind.Should().Be(BenchControlKind.Gauge);
    }

    [Fact]
    public void Unknown_ControlKind_Degrades_Only_That_Card()
    {
        var (store, path) = NewIsolatedStore();
        File.WriteAllText(path, """
            { "version": 2, "periodMs": 250,
              "cards": [
                { "role": "Mon", "messageName": "M", "signalName": "A", "originalMessageId": 1, "controlKind": "bogus" },
                { "role": "Mon", "messageName": "M", "signalName": "B", "originalMessageId": 1, "controlKind": "Gauge" }
              ],
              "muxBranches": {}, "stoppedGroups": ["M"], "collapsedGroups": ["M"] }
            """);

        var layout = store.Load();

        // 关键：不重置、不丢卡、组状态保留
        store.WasReset.Should().BeFalse();
        layout.Cards.Should().HaveCount(2);
        layout.PeriodMs.Should().Be(250);
        layout.StoppedGroups.Should().ContainSingle("M");
        layout.CollapsedGroups.Should().ContainSingle("M");

        layout.Cards[0].ControlKind.Should().BeNull("未知值回落默认形态");
        layout.Cards[1].ControlKind.Should().Be(BenchControlKind.Gauge);

        store.UnrecognizedControlKinds.Should().ContainSingle()
            .Which.Should().Be(("M", "A"));
    }

    [Fact]
    public void Numeric_String_Is_Not_Treated_As_Enum_Ordinal()
    {
        // Enum.TryParse 会把 "4" 解析成 Gauge（枚举序号）——必须挡掉
        var (store, path) = NewIsolatedStore();
        File.WriteAllText(path, """
            { "version": 2, "periodMs": 100,
              "cards": [ { "role": "Mon", "messageName": "M", "signalName": "A", "originalMessageId": 1, "controlKind": "4" } ],
              "muxBranches": {}, "stoppedGroups": [], "collapsedGroups": [] }
            """);

        var layout = store.Load();

        layout.Cards[0].ControlKind.Should().BeNull();
        store.UnrecognizedControlKinds.Should().ContainSingle();
    }

    [Fact]
    public void Unsupported_Version_Resets()
    {
        var (store, path) = NewIsolatedStore();
        File.WriteAllText(path, """{ "version": 4, "periodMs": 100, "cards": [] }""");

        var layout = store.Load();

        store.WasReset.Should().BeTrue();
        layout.Cards.Should().BeEmpty();
    }

    [Fact]
    public void Missing_Version_Resets()
    {
        var (store, path) = NewIsolatedStore();
        File.WriteAllText(path, """{ "periodMs": 100, "cards": [] }""");

        store.Load();

        store.WasReset.Should().BeTrue("缺失 version 等同 v0，不支持");
    }

    [Fact]
    public void UnrecognizedControlKinds_Is_Cleared_Between_Loads()
    {
        var (store, path) = NewIsolatedStore();
        File.WriteAllText(path, """
            { "version": 2, "periodMs": 100,
              "cards": [ { "role": "Mon", "messageName": "M", "signalName": "A", "originalMessageId": 1, "controlKind": "bogus" } ] }
            """);
        store.Load();
        store.UnrecognizedControlKinds.Should().ContainSingle();

        File.WriteAllText(path, """{ "version": 2, "periodMs": 100, "cards": [] }""");
        store.Load();

        store.UnrecognizedControlKinds.Should().BeEmpty("每次 Load 重新收集，不累积");
    }

    [Theory]
    [InlineData("4")]
    [InlineData("true")]
    [InlineData("{}")]
    [InlineData("[]")]
    public void Non_String_ControlKind_Degrades_Only_That_Card(string rawToken)
    {
        // 手改文件写成枚举序号/布尔/对象/数组时，STJ 默认会抛 JsonException，
        // 被 Load 的 catch 吞成整盘重置。必须只降级该卡。
        var (store, path) = NewIsolatedStore();
        File.WriteAllText(path, $$"""
            { "version": 2, "periodMs": 250,
              "cards": [
                { "role": "Mon", "messageName": "M", "signalName": "A", "originalMessageId": 1, "controlKind": {{rawToken}} },
                { "role": "Mon", "messageName": "M", "signalName": "B", "originalMessageId": 1, "controlKind": "Gauge" }
              ],
              "muxBranches": {}, "stoppedGroups": ["M"], "collapsedGroups": ["M"] }
            """);

        var layout = store.Load();

        store.WasReset.Should().BeFalse("非字符串 controlKind 不得重置整盘");
        layout.Cards.Should().HaveCount(2);
        layout.PeriodMs.Should().Be(250);
        layout.StoppedGroups.Should().ContainSingle("M");
        layout.Cards[0].ControlKind.Should().BeNull();
        layout.Cards[1].ControlKind.Should().Be(BenchControlKind.Gauge, "同文件里的合法卡必须保住");
        store.UnrecognizedControlKinds.Should().ContainSingle().Which.Should().Be(("M", "A"));
    }

    [Theory]
    [InlineData("Enum,Gauge")]
    [InlineData("Slider,Gauge")]
    [InlineData("Toggle,Enum")]
    public void Comma_Joined_ControlKind_Is_Rejected(string raw)
    {
        // Enum.TryParse 对 "A,B" 按位或：Enum|Gauge = 5 = Bar，IsDefined 挡不住。
        var (store, path) = NewIsolatedStore();
        File.WriteAllText(path, $$"""
            { "version": 2, "periodMs": 100,
              "cards": [ { "role": "Mon", "messageName": "M", "signalName": "A", "originalMessageId": 1, "controlKind": "{{raw}}" } ],
              "muxBranches": {}, "stoppedGroups": [], "collapsedGroups": [] }
            """);

        var layout = store.Load();

        layout.Cards[0].ControlKind.Should().BeNull("含逗号的形态串必须拒绝，不得按位或成别的形态");
        store.UnrecognizedControlKinds.Should().ContainSingle();
    }

    [Fact]
    public void Save_Writes_CurrentVersion_And_V1_Upgrades_On_Save()
    {
        var (store, path) = NewIsolatedStore();
        // 写一个 v1 文件，读入后保存，落盘必须是 v2。
        File.WriteAllText(path, """
            { "version": 1, "periodMs": 100,
              "cards": [ { "role": "Ctrl", "messageName": "M", "signalName": "S", "originalMessageId": 1 } ],
              "muxBranches": {}, "stoppedGroups": [], "collapsedGroups": [] }
            """);

        var layout = store.Load();
        store.WasReset.Should().BeFalse("v1 仍受支持，不得重置");
        store.Save(layout);

        var json = File.ReadAllText(path);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        doc.RootElement.GetProperty("version").GetInt32().Should().Be(3, "保存必须写回当前版本");
    }

    [Fact]
    public void V2_File_Loads_Without_Reset_And_Has_No_Overlay()
    {
        var (store, path) = NewIsolatedStore();
        File.WriteAllText(path, """
            { "version": 2, "periodMs": 100, "cards": [
                { "role": "mon", "messageName": "BMS_Status", "signalName": "SOC",
                  "originalMessageId": 929, "controlKind": "Trend" } ] }
            """);

        var layout = store.Load();

        store.WasReset.Should().BeFalse("v2 仍在支持区间内");
        layout.Cards.Should().ContainSingle();
        layout.Cards[0].OverlaySignals.Should().BeNull();
        layout.PaletteName.Should().BeNull("v2 没有配色字段，回落默认方案");
        layout.TrendWindowMs.Should().BeNull("v2 没有窗口字段，回落控件默认 30s");
    }

    [Fact]
    public void V3_Roundtrip_Preserves_Overlay_And_Palette()
    {
        var (store, path) = NewIsolatedStore();
        store.Save(new BenchPanelLayout(
            PeriodMs: 100,
            Cards: new[]
            {
                new BenchPanelCard(BenchCardRole.Mon, "BMS_Status", "SOC", 0x3A1u,
                    BenchControlKind.Trend, OverlaySample),
            },
            MuxBranches: new Dictionary<string, ushort>(),
            StoppedGroups: Array.Empty<string>(),
            CollapsedGroups: Array.Empty<string>(),
            PaletteName: "InstrumentSoft",
            TrendWindowMs: 60_000));

        var loaded = new BenchPanelStore(
            NullLogger<BenchPanelStore>.Instance, path).Load();

        loaded.Cards[0].OverlaySignals.Should().Equal("Fault");
        loaded.PaletteName.Should().Be("InstrumentSoft");
        loaded.TrendWindowMs.Should().Be(60_000);
    }

    [Fact]
    public void Save_Backs_Up_File_With_Higher_Version_Before_Overwriting()
    {
        // 用 version 99 模拟「比本程序更新的文件」，避免为测试伪造一个旧版程序。
        var (store, path) = NewIsolatedStore();
        const string newer = """
            { "version": 99, "periodMs": 100, "cards": [
                { "role": "mon", "messageName": "BMS_Status", "signalName": "SOC",
                  "originalMessageId": 929 } ] }
            """;
        File.WriteAllText(path, newer);

        store.Save(BenchPanelLayout.Empty);

        var backup = path + ".v99.bak";
        File.Exists(backup).Should().BeTrue("更高版本的文件必须先备份，否则用户升级回来配置全丢");
        File.ReadAllText(backup).Should().Be(newer, "备份必须是原始内容的逐字副本");
    }

    [Fact]
    public void Saved_File_Never_Contains_ViewEndMs()
    {
        // spec §10 第 6 条：平移位置不持久化，每次打开都回到跟随最新。
        // 这一条只能靠「文件里根本没这个字段」证明——加了字段再断言「加载时忽略它」
        // 会让旧程序读到不认识的键，且语义上仍是「记住了位置」。
        var (store, path) = NewIsolatedStore();
        store.Save(new BenchPanelLayout(
            PeriodMs: 100,
            Cards: Array.Empty<BenchPanelCard>(),
            MuxBranches: new Dictionary<string, ushort>(),
            StoppedGroups: Array.Empty<string>(),
            CollapsedGroups: Array.Empty<string>(),
            PaletteName: "InstrumentSoft",
            TrendWindowMs: 60_000));

        var json = File.ReadAllText(path);
        json.Should().NotContain("viewEndMs", "平移位置不得持久化");
        json.Should().NotContain("cursorX", "游标位置不得持久化");
        json.Should().Contain("trendWindowMs", "窗口大小要持久化");
    }

    // CA1861：常量数组只创建一次。
    private static readonly string[] OverlaySample = { "Fault" };
}
