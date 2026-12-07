# 统一发送视图 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 把「发送」和「批量发送」合并为一个由 `TransmitRow` 列表驱动的视图，支持 Raw / DBC / J1939 三类行、行级通道与周期、统一发送配置库，并退役 `multiframe`。

**Architecture:** 新建 `Models/TransmitRow` + `Services/Transmit/{TransmitExecutor,TransmitLibrary,TransmitRequestBuilder}` + `ViewModels/TransmitViewModel` + `Views/TransmitView.xaml`。执行器只产出结果事件，VM 持有可观察状态；旧的两个视图、两个 VM、三个单帧周期服务退役。目录、壳、DI、测量生命周期、布局恢复与入口基线同步收口。

**Tech Stack:** .NET 10 / WPF / C# / CommunityToolkit.Mvvm / xUnit + FluentAssertions + NSubstitute

**Spec:** `docs/superpowers/specs/2026-12-06-unified-transmit-view-design.md`

## Global Constraints

- 用户/业务注释用中文；技术 API、协议字段注释用英文。
- 不许静默降级：捕获异常要么处理，要么写 `LastError` / 状态栏并记日志；禁止空 `catch`。
- 只跑定向测试（`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~<Class>"`），不跑全量；测试不得弹窗。
- 提交只在执行阶段按任务步骤进行；不要在计划讨论阶段提交。
- `#nullable` 保持项目现有设置；新代码不得引入警告。
- 视图 ID 固定为 `send`；标题「发送」；`DefaultPlacement.Docked`；`ViewInstancePolicy.Single`；`ViewCapability.Online | Write`；`Ctrl+Shift+1`。
- 生产目录最终为 21 个视图（原 22 减 `multiframe`）。
- 行通道不可用时严格失败，不回落 ActiveChannel。
- J1939 TP 帧不受 `RateLimitedSendService` 限流（已知限制，不改接线）。

## Review Focus

1. **指定通道不可用**：行必须失败并写 `LastError`，绝不能从另一条总线发出（Task 3 测试 `Send_Once_With_Unavailable_Channel_Fails_And_Does_Not_Fallback`）。
2. **周期运行中改值 / 停止代际**：tick 读取最新数据；停止后旧 generation 的结果不得污染新计数（Task 4 测试 `Cyclic_Tick_Reads_Latest_Data` 与 `Stale_Generation_Result_Is_Ignored`）。
3. **旧工作区同时含 `multiframe` 与 `send`**：规范化后只保留一个 `send`，不损坏文档（Task 8 测试 `Normalizer_Merges_Multiframe_Into_Existing_Send`）。
4. **旧库同名条目迁移**：同一 `send-library.json` 内的重名条目全部保留并加后缀，不静默合并（Task 2 测试 `Migration_Preserves_Duplicate_Frame_Names`）。
5. **J1939 TP 跨行同键**：重复 BAM `(PGN,SA)` / RTS-CTS `(SA,DA)` 启动前拒绝，帧不交错（Task 3/4 测试 `Duplicate_Tp_Keys_Are_Rejected`）。

---

### Task 1: 行模型与共享值类型

**Files:**
- Create: `src/PeakCan.Host.App/Models/TransmitRowKind.cs`
- Create: `src/PeakCan.Host.App/Models/TransmitRow.cs`
- Create: `src/PeakCan.Host.App/Models/DbcSignalValue.cs`
- Modify: `src/PeakCan.Host.App/Models/MultiFrameSequenceRow.cs`（删除文件末尾的 `DbcSignalValue` 类）
- Test: `tests/PeakCan.Host.App.Tests/Models/TransmitRowTests.cs`

**Interfaces:**
- Consumes: `PeakCan.HIL.Core.Dbc.Signal`、`CommunityToolkit.Mvvm.ComponentModel`
- Produces:
  - `enum TransmitRowKind { Raw, Dbc, J1939 }`
  - `sealed partial class TransmitRow : ObservableObject`，属性见下方
  - `sealed partial class DbcSignalValue : ObservableObject`，属性 `Signal?`、`Name`、`Value`、`DisplayName`、`ValueType`
  - `TransmitRow.SetDbcMessage(Message? message)`

- [ ] **Step 1: 写失败测试**

```csharp
using FluentAssertions;
using PeakCan.Host.App.Models;
using Xunit;

namespace PeakCan.Host.App.Tests.Models;

public sealed class TransmitRowTests
{
    [Fact]
    public void New_Row_Defaults_To_Raw_0x100_Deadbeef_No_Period()
    {
        var row = new TransmitRow();
        row.Kind.Should().Be(TransmitRowKind.Raw);
        row.RawId.Should().Be(0x100u);
        row.DataHex.Should().Be("DEADBEEF");
        row.PeriodMs.Should().Be(0);
        row.Channel.Should().BeNull();
    }

    [Fact]
    public void Switching_Kind_Clears_Other_Kinds_Fields_But_Keeps_Common()
    {
        var row = new TransmitRow { Channel = null, PeriodMs = 100, DataHex = "0102" };
        row.Kind = TransmitRowKind.J1939;
        row.DataHex.Should().BeEmpty();
        row.PgnHex.Should().Be("0x0200");
        row.PeriodMs.Should().Be(100); // 通用字段保留
    }

    [Fact]
    public void SetDbcMessage_Rebuilds_Signals_With_Metadata()
    {
        var message = TestMessages.EngineStatus();
        var row = new TransmitRow { Kind = TransmitRowKind.Dbc };
        row.SetDbcMessage(message);
        row.DbcMessageName.Should().Be(message.Name);
        row.SignalValues.Should().HaveCount(message.Signals.Count);
        row.SignalValues[0].DisplayName.Should().Contain("bit").And.Contain("Unit");
        row.SignalValues[0].Signal.Should().NotBeNull();
    }

    [Fact]
    public void SetDbcMessage_Null_Clears_Signals_And_Name()
    {
        var row = new TransmitRow { Kind = TransmitRowKind.Dbc };
        row.SetDbcMessage(TestMessages.EngineStatus());
        row.SetDbcMessage(null);
        row.SignalValues.Should().BeEmpty();
        row.DbcMessageName.Should().BeNull();
    }
}
```

`TestMessages` 用项目现有 DBC 测试夹具；若不存在，加一个私有静态工厂：`new Message { Name = "EngineStatus", Id = 0x18FF0000, Dlc = 8, Signals = [ new Signal { Name="Rpm", Length=16, Min=0, Max=8000, Unit="rpm" } ] }`（字段名以仓库 `Signal` 定义为准，编译报错时按实际属性名修正）。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TransmitRowTests"`
Expected: 编译失败，`TransmitRow` / `TransmitRowKind` 不存在。

- [ ] **Step 3: 写最小实现**

`Models/TransmitRowKind.cs`：

```csharp
namespace PeakCan.Host.App.Models;

/// <summary>发送列表一行的载荷类型。</summary>
public enum TransmitRowKind
{
    Raw = 0,
    Dbc = 1,
    J1939 = 2,
}
```

`Models/DbcSignalValue.cs`：

```csharp
using CommunityToolkit.Mvvm.ComponentModel;
using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.App.Models;

/// <summary>DBC 行中的一个信号值。Signal 为 null 时表示用户手工输入的名字。</summary>
public sealed partial class DbcSignalValue : ObservableObject
{
    public Signal? Signal { get; init; }

    [ObservableProperty] private string _name = "";

    [ObservableProperty] private double? _value;

    public string DisplayName => Signal is null
        ? Name
        : $"{Signal.Name} ({Signal.Length} bit, [{Signal.Min:F2}, {Signal.Max:F2}] {Signal.Unit})";

    public string ValueType => Signal?.ValueType.ToString() ?? "";
}
```

`Models/TransmitRow.cs`：

```csharp
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.App.Models;

/// <summary>发送列表的一行；只承载输入与运行时结果，不含发送逻辑。</summary>
public sealed partial class TransmitRow : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRaw))]
    [NotifyPropertyChangedFor(nameof(IsDbc))]
    [NotifyPropertyChangedFor(nameof(IsJ1939))]
    private TransmitRowKind _kind = TransmitRowKind.Raw;

    public bool IsRaw => Kind == TransmitRowKind.Raw;
    public bool IsDbc => Kind == TransmitRowKind.Dbc;
    public bool IsJ1939 => Kind == TransmitRowKind.J1939;

    // Raw
    [ObservableProperty] private uint _rawId = 0x100;
    [ObservableProperty] private string _dataHex = "DEADBEEF";
    [ObservableProperty] private bool _isExtended;
    [ObservableProperty] private bool _isFd;
    [ObservableProperty] private bool _isRtr;
    [ObservableProperty] private bool _isBitRateSwitch;
    [ObservableProperty] private bool _isErrorStateIndicator;

    // DBC
    [ObservableProperty] private string? _dbcMessageName;
    public ObservableCollection<DbcSignalValue> SignalValues { get; } = new();

    // J1939
    [ObservableProperty] private string _pgnHex = "0x0200";
    [ObservableProperty] private string _priority = "6";
    [ObservableProperty] private string _sourceAddressHex = "0xF4";
    [ObservableProperty] private string _destinationAddressHex = "0x56";
    [ObservableProperty] private TpMode _tpMode = TpMode.Single;
    [ObservableProperty] private string _payloadHex = "";

    // 通用
    [ObservableProperty] private ChannelId? _channel;
    [ObservableProperty] private int _periodMs;

    // 运行时（不持久化）
    [ObservableProperty] private long _successCount;
    [ObservableProperty] private long _failureCount;
    [ObservableProperty] private string? _lastError;

    public void SetDbcMessage(Message? message)
    {
        DbcMessageName = message?.Name;
        SignalValues.Clear();
        if (message is null) return;
        foreach (var signal in message.Signals)
        {
            SignalValues.Add(new DbcSignalValue { Signal = signal, Name = signal.Name });
        }
    }

    partial void OnKindChanged(TransmitRowKind value)
    {
        switch (value)
        {
            case TransmitRowKind.Raw:
                DbcMessageName = null;
                SignalValues.Clear();
                PayloadHex = "";
                break;
            case TransmitRowKind.Dbc:
                DataHex = "";
                PayloadHex = "";
                break;
            case TransmitRowKind.J1939:
                DataHex = "";
                DbcMessageName = null;
                SignalValues.Clear();
                break;
        }
    }
}
```

`MultiFrameSequenceRow.cs`：删除文件末尾 `DbcSignalValue` 类（类型已移到新文件，命名空间不变）。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TransmitRowTests"`
Expected: 4 passed。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/Models/TransmitRowKind.cs src/PeakCan.Host.App/Models/TransmitRow.cs src/PeakCan.Host.App/Models/DbcSignalValue.cs src/PeakCan.Host.App/Models/MultiFrameSequenceRow.cs tests/PeakCan.Host.App.Tests/Models/TransmitRowTests.cs
git commit -m "feat(transmit): add TransmitRow model and shared DBC signal value"
```

---

### Task 2: 发送配置库与旧库迁移

**Files:**
- Create: `src/PeakCan.Host.App/Services/Transmit/TransmitLibrary.cs`
- Create: `src/PeakCan.Host.App/Services/Transmit/TransmitLibraryMigration.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Transmit/TransmitLibraryTests.cs`

**Interfaces:**
- Consumes: `TransmitRow`、`TransmitRowKind`、`TransmitRunMode`（定义在本任务）、`System.Text.Json`
- Produces:
  - `enum TransmitRunMode { Concurrent, Sequential }`
  - `record SavedTransmitRow(...)`、`record SavedTransmitConfig(...)`
  - `record MigrationReport(int Imported, int Skipped, IReadOnlyList<string> Warnings)`
  - `sealed class TransmitLibrary`：`IReadOnlyList<SavedTransmitConfig> LoadOrMigrate(out MigrationReport report)`、`int Add(SavedTransmitConfig)`、`bool Remove(string name)`

- [ ] **Step 1: 写失败测试**

```csharp
using FluentAssertions;
using PeakCan.Host.App.Models;
using PeakCan.Host.App.Services.Transmit;
using Xunit;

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
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TransmitLibraryTests"`
Expected: 编译失败，`TransmitLibrary` 不存在。

- [ ] **Step 3: 写实现**

`TransmitLibrary.cs` 骨架（完整实现按下面代码）：

```csharp
using System.Text.Json;
using PeakCan.Host.App.Models;

namespace PeakCan.Host.App.Services.Transmit;

/// <summary>一次性发送模式。</summary>
public enum TransmitRunMode { Concurrent = 0, Sequential = 1 }

/// <summary>配置库中的一行；字段与 TransmitRow 一一对应，不含运行时计数。</summary>
public sealed class SavedTransmitRow
{
    public TransmitRowKind Kind { get; set; } = TransmitRowKind.Raw;
    public uint RawId { get; set; }
    public string DataHex { get; set; } = "";
    public bool IsExtended { get; set; }
    public bool IsFd { get; set; }
    public bool IsRtr { get; set; }
    public bool IsBitRateSwitch { get; set; }
    public bool IsErrorStateIndicator { get; set; }
    public string? DbcMessageName { get; set; }
    public List<SavedSignalValue> SignalValues { get; set; } = new();
    public string PgnHex { get; set; } = "0x0200";
    public string Priority { get; set; } = "6";
    public string SourceAddressHex { get; set; } = "0xF4";
    public string DestinationAddressHex { get; set; } = "0x56";
    public int TpMode { get; set; }
    public string PayloadHex { get; set; } = "";
    public ushort? ChannelId { get; set; }
    public int PeriodMs { get; set; }
}

public sealed class SavedSignalValue
{
    public string Name { get; set; } = "";
    public double? Value { get; set; }
}

public sealed record SavedTransmitConfig(
    string Name,
    ushort? DefaultChannelId,
    TransmitRunMode Mode,
    int DelayMs,
    int Iterations,
    IReadOnlyList<SavedTransmitRow> Rows,
    DateTimeOffset SavedAt);

public sealed record MigrationReport(int Imported, int Skipped, IReadOnlyList<string> Warnings);

public sealed partial class TransmitLibrary
{
    private sealed class LibraryFile
    {
        public int Version { get; set; } = 1;
        public List<SavedTransmitConfig> Configs { get; set; } = new();
    }

    private readonly string _path;
    private readonly string _legacySendPath;
    private readonly string _legacySequencePath;
    private readonly object _gate = new();

    public TransmitLibrary(
        string? path = null,
        string? legacySendPath = null,
        string? legacySequencePath = null)
    {
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PeakCan.Host");
        _path = path ?? Path.Combine(root, "transmit-library.json");
        _legacySendPath = legacySendPath ?? Path.Combine(root, "send-library.json");
        _legacySequencePath = legacySequencePath ?? Path.Combine(root, "sequences.json");
    }

    public IReadOnlyList<SavedTransmitConfig> LoadOrMigrate(out MigrationReport report)
    {
        lock (_gate)
        {
            if (File.Exists(_path))
            {
                report = new MigrationReport(0, 0, []);
                return ReadAll(out _);
            }

            var (configs, migration) = TransmitLibraryMigration.Migrate(
                _legacySendPath, _legacySequencePath);
            report = migration;
            if (configs.Count > 0) WriteAll(configs);
            return configs;
        }
    }

    public int Add(SavedTransmitConfig config)
    {
        lock (_gate)
        {
            var all = ReadAll(out _);
            var index = all.FindIndex(c => string.Equals(c.Name, config.Name, StringComparison.Ordinal));
            if (index >= 0) all[index] = config;
            else all.Add(config);
            WriteAll(all);
            return all.Count;
        }
    }

    public bool Remove(string name)
    {
        lock (_gate)
        {
            var all = ReadAll(out _);
            var removed = all.RemoveAll(c => string.Equals(c.Name, name, StringComparison.Ordinal)) > 0;
            if (removed) WriteAll(all);
            return removed;
        }
    }

    private List<SavedTransmitConfig> ReadAll(out string? warning)
    {
        warning = null;
        if (!File.Exists(_path)) return new List<SavedTransmitConfig>();
        try
        {
            var file = JsonSerializer.Deserialize<LibraryFile>(File.ReadAllText(_path));
            return file?.Configs ?? new List<SavedTransmitConfig>();
        }
        catch (JsonException ex)
        {
            warning = $"发送配置库损坏，已忽略：{ex.Message}";
            return new List<SavedTransmitConfig>();
        }
    }

    private void WriteAll(List<SavedTransmitConfig> configs)
    {
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(new LibraryFile { Configs = configs },
            new JsonSerializerOptions { WriteIndented = true });
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, _path, overwrite: true);
    }
}
```

`TransmitLibraryMigration.cs`：

```csharp
using System.Text.Json;

namespace PeakCan.Host.App.Services.Transmit;

/// <summary>把两个旧库文件读成统一配置；旧文件只读，不改不删。</summary>
internal static class TransmitLibraryMigration
{
    public static (List<SavedTransmitConfig> Configs, MigrationReport Report) Migrate(
        string framePath, string sequencePath)
    {
        var configs = new List<SavedTransmitConfig>();
        var skipped = 0;
        var warnings = new List<string>();

        if (File.Exists(framePath))
        {
            var usedFrameNames = new List<string>();
            foreach (var (name, row, error) in ReadRows(framePath, "Frames"))
            {
                if (error is not null) { skipped++; warnings.Add(error); continue; }
                var finalName = UniqueName(usedFrameNames, name!);
                usedFrameNames.Add(finalName);
                configs.Add(NewConfig(finalName, row!));
            }
        }

        if (File.Exists(sequencePath))
        {
            foreach (var (name, saved, error) in ReadSequences(sequencePath))
            {
                if (error is not null) { skipped++; warnings.Add(error); continue; }
                var baseName = Unique(configs, name!, "序列");
                configs.Add(saved! with { Name = baseName });
            }
        }

        return (configs, new MigrationReport(configs.Count, skipped, warnings));
    }

    private static SavedTransmitConfig NewConfig(string name, SavedTransmitRow row) =>
        new(name, row.ChannelId, TransmitRunMode.Sequential, 0, 1, [row], DateTimeOffset.UtcNow);

    private static string Unique(List<SavedTransmitConfig> existing, string name, string tag)
    {
        if (existing.All(c => c.Name != name)) return name;
        var candidate = $"{name}（{tag}）";
        var i = 2;
        while (existing.Any(c => c.Name == candidate)) candidate = $"{name}（{tag}{i++}）";
        return candidate;
    }

    private static IEnumerable<(string? Name, SavedTransmitRow? Row, string? Error)> ReadRows(
        string path, string arrayName)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(File.ReadAllText(path)); }
        catch (JsonException ex)
        {
            yield return (null, null, $"旧帧库不可读：{ex.Message}");
            yield break;
        }

        using (doc)
        {
            if (!doc.RootElement.TryGetProperty(arrayName, out var rows)
                || rows.ValueKind != JsonValueKind.Array)
            {
                yield return (null, null, $"旧帧库缺少 {arrayName} 数组");
                yield break;
            }

            foreach (var item in rows.EnumerateArray())
            {
                string? name = null;
                try
                {
                    name = item.GetProperty("Name").GetString();
                    if (string.IsNullOrWhiteSpace(name)) throw new FormatException("Name 为空");
                    var row = new SavedTransmitRow
                    {
                        Kind = TransmitRowKind.Raw,
                        RawId = item.TryGetProperty("RawId", out var id) ? id.GetUInt32() : 0u,
                        DataHex = item.TryGetProperty("DataHex", out var data) ? data.GetString() ?? "" : "",
                        IsExtended = GetBool(item, "IsExtended"),
                        IsFd = GetBool(item, "IsFd"),
                        IsRtr = GetBool(item, "IsRtr"),
                        IsBitRateSwitch = GetBool(item, "BitRateSwitch"),
                    };
                    yield return (name, row, null);
                }
                catch (Exception ex) when (ex is FormatException or InvalidOperationException or KeyNotFoundException)
                {
                    yield return (name, null, $"跳过旧帧条目：{ex.Message}");
                }
            }
        }
    }

    private static IEnumerable<(string? Name, SavedTransmitConfig? Config, string? Error)> ReadSequences(
        string path)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(File.ReadAllText(path)); }
        catch (JsonException ex)
        {
            yield return (null, null, $"旧序列库不可读：{ex.Message}");
            yield break;
        }

        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("Sequences", out var seqs)
                || seqs.ValueKind != JsonValueKind.Array)
            {
                yield return (null, null, "旧序列库缺少 Sequences 数组");
                yield break;
            }

            foreach (var item in seqs.EnumerateArray())
            {
                string? name = null;
                try
                {
                    name = item.GetProperty("Name").GetString();
                    if (string.IsNullOrWhiteSpace(name)) throw new FormatException("Name 为空");
                    var mode = item.TryGetProperty("Mode", out var m) && m.GetInt32() == 1
                        ? TransmitRunMode.Sequential : TransmitRunMode.Concurrent;
                    var rows = new List<SavedTransmitRow>();
                    if (item.TryGetProperty("Rows", out var rowsElement)
                        && rowsElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var r in rowsElement.EnumerateArray())
                        {
                            rows.Add(new SavedTransmitRow
                            {
                                Kind = r.TryGetProperty("Kind", out var k) && k.GetInt32() == 1
                                    ? TransmitRowKind.Dbc : TransmitRowKind.Raw,
                                RawId = r.TryGetProperty("Id", out var id) ? id.GetUInt32() : 0u,
                                DataHex = r.TryGetProperty("DataHex", out var d) ? d.GetString() ?? "" : "",
                                IsExtended = GetBool(r, "IsExtended"),
                                IsFd = GetBool(r, "IsFd"),
                                IsRtr = GetBool(r, "IsRtr"),
                                IsBitRateSwitch = GetBool(r, "IsBitRateSwitch"),
                                IsErrorStateIndicator = GetBool(r, "IsErrorStateIndicator"),
                                DbcMessageName = r.TryGetProperty("DbcMessageName", out var n) ? n.GetString() : null,
                            });
                        }
                    }

                    yield return (name, new SavedTransmitConfig(
                        name,
                        null,
                        mode,
                        item.TryGetProperty("DelayMs", out var delay) ? delay.GetInt32() : 0,
                        item.TryGetProperty("Iterations", out var it) ? Math.Max(1, it.GetInt32()) : 1,
                        rows,
                        DateTimeOffset.UtcNow), null);
                }
                catch (Exception ex) when (ex is FormatException or InvalidOperationException or KeyNotFoundException)
                {
                    yield return (name, null, $"跳过旧序列：{ex.Message}");
                }
            }
        }
    }

    private static bool GetBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string UniqueName(List<string> used, string name)
    {
        if (!used.Contains(name)) return name;
        var i = 2;
        while (used.Contains($"{name} ({i})")) i++;
        return $"{name} ({i})";
    }
}
```

把 `UniqueName` 用于同一旧文件内部重名：在 `ReadRows` 返回前对 `name` 调 `UniqueName`，或在 `Migrate` 里用 `usedFrameNames` 列表处理。实现时二选一，测试以 `dup` / `dup (2)` 为准；跨库后缀仍用 `Unique`。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TransmitLibraryTests"`
Expected: 5 passed。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/Services/Transmit tests/PeakCan.Host.App.Tests/Services/Transmit
git commit -m "feat(transmit): add unified config library with legacy migration"
```

---

### Task 3: 执行器 — 一次性发送、校验、通道严格失败、TP 同键仲裁

**Files:**
- Create: `src/PeakCan.Host.App/Services/Transmit/TransmitExecutor.cs`
- Create: `src/PeakCan.Host.App/Services/Transmit/TransmitRequestBuilder.cs`
- Modify: `src/PeakCan.Host.App/Services/SendService.cs`（新增 `IsChannelAvailable`）
- Test: `tests/PeakCan.Host.App.Tests/Services/Transmit/TransmitExecutorOneShotTests.cs`

**Interfaces:**
- Consumes: `SendService`、`DbcEncodeService`、`DbcService`、`DbcFrameFactory`、`J1939TpLayer`、`J1939Id`、`ITimerFactory`
- Produces:
  - `TransmitExecutor` 构造：`(SendService, DbcEncodeService, DbcService, J1939TpLayer, ITimerFactory, ILogger<TransmitExecutor>, Func<long>? rejectedCountProvider = null)`
  - `event EventHandler<TransmitRowResult>? RowCompleted`、`event EventHandler? BusyStateChanged`
  - `Task<TransmitRunResult> SendOnceAsync(...)`
  - `bool IsChannelAvailable(ChannelId)` on `SendService`

- [ ] **Step 1: 写失败测试**

```csharp
using FluentAssertions;
using PeakCan.Host.App.Models;
using PeakCan.Host.App.Services.Transmit;
using PeakCan.HIL.Core;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Transmit;

public sealed class TransmitExecutorOneShotTests
{
    [Fact]
    public async Task Send_Once_Raw_Uses_Row_Channel()
    {
        var send = new RecordingSend();
        var exec = TestExecutor.Create(send);
        var row = new TransmitRow { Channel = new ChannelId(2) };

        var result = await exec.SendOnceAsync([row], TransmitRunMode.Concurrent, 0, 1);

        result.SentCount.Should().Be(1);
        send.Sent.Single().Channel.Should().Be(new ChannelId(2));
    }

    [Fact]
    public async Task Send_Once_With_Unavailable_Channel_Fails_And_Does_Not_Fallback()
    {
        var send = new RecordingSend { ChannelAvailable = false };
        var exec = TestExecutor.Create(send);
        var row = new TransmitRow { Channel = new ChannelId(9) };

        var result = await exec.SendOnceAsync([row], TransmitRunMode.Concurrent, 0, 1);

        result.SentCount.Should().Be(0);
        result.FailureCount.Should().Be(1);
        send.Sent.Should().BeEmpty();
        row.LastError.Should().Contain("通道不可用");
    }

    [Fact]
    public async Task Invalid_Raw_Data_Fails_Only_That_Row()
    {
        var send = new RecordingSend();
        var exec = TestExecutor.Create(send);
        var bad = new TransmitRow { DataHex = "XYZ" };
        var good = new TransmitRow { DataHex = "AA" };

        var result = await exec.SendOnceAsync([bad, good], TransmitRunMode.Sequential, 0, 1);

        result.SentCount.Should().Be(1);
        result.FailureCount.Should().Be(1);
        bad.LastError.Should().NotBeNull();
    }

    [Fact]
    public async Task Raw_NonFd_Over_8_Bytes_Is_Rejected()
    {
        var exec = TestExecutor.Create(new RecordingSend());
        var row = new TransmitRow { IsFd = false, DataHex = "001122334455667788" };

        var result = await exec.SendOnceAsync([row], TransmitRunMode.Concurrent, 0, 1);

        result.FailureCount.Should().Be(1);
        row.LastError.Should().Contain("8");
    }

    [Fact]
    public async Task Duplicate_Tp_Keys_Are_Rejected()
    {
        var exec = TestExecutor.Create(new RecordingSend());
        var a = TestExecutor.J1939Row(0x0200, sa: 0xF4, da: 0xFF, TpMode.Bam);
        var b = TestExecutor.J1939Row(0x0200, sa: 0xF4, da: 0xFF, TpMode.Bam);

        var result = await exec.SendOnceAsync([a, b], TransmitRunMode.Concurrent, 0, 1);

        result.FailureCount.Should().Be(1);
        (a.LastError ?? b.LastError).Should().Contain("重复");
    }

    [Fact]
    public async Task Iterations_Repeat_Whole_Set()
    {
        var send = new RecordingSend();
        var exec = TestExecutor.Create(send);
        var row = new TransmitRow { DataHex = "AA" };

        var result = await exec.SendOnceAsync([row], TransmitRunMode.Sequential, 0, 3);

        result.SentCount.Should().Be(3);
        result.IterationsCompleted.Should().Be(3);
    }
}
```

`TestExecutor.cs`（测试辅助，另含共享的 `RecordingSend`）：

```csharp
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Models;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Transmit;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.J1939;
using PeakCan.Host.Core.J1939;

namespace PeakCan.Host.App.Tests.Services.Transmit;

internal sealed class RecordingSend : SendService
{
    public List<(CanFrame Frame, ChannelId? Channel)> Sent { get; } = new();
    public RecordingSend() : base(NullLogger<SendService>.Instance) { }
    public bool ChannelAvailable { get; set; } = true;
    public override bool IsChannelAvailable(ChannelId channelId) => ChannelAvailable;
    public override ValueTask<Result<Unit>> SendAsync(CanFrame frame, CancellationToken ct = default)
    {
        Sent.Add((frame, null));
        return ValueTask.FromResult(Result<Unit>.Ok(default));
    }
    public override ValueTask<Result<Unit>> SendAsync(CanFrame frame, ChannelId id, CancellationToken ct = default)
    {
        Sent.Add((frame, id));
        return ValueTask.FromResult(Result<Unit>.Ok(default));
    }
}

internal static class TestExecutor
{
    public static TransmitExecutor Create(SendService send, FakeTimerFactory? timers = null) => new(
        send,
        new DbcEncodeService(),
        new DbcService(NullLogger<DbcService>.Instance),
        new J1939TpLayer(
            (_, _) => ValueTask.FromResult(Result<Unit>.Ok(default)),
            new J1939TpOptions(), null, TimeProvider.System),
        timers ?? new FakeTimerFactory(),
        NullLogger<TransmitExecutor>.Instance);

    public static TransmitRow J1939Row(uint pgn, byte sa, byte da, TpMode mode) => new()
    {
        Kind = TransmitRowKind.J1939,
        PgnHex = $"0x{pgn:X}",
        SourceAddressHex = $"0x{sa:X2}",
        DestinationAddressHex = $"0x{da:X2}",
        TpMode = mode,
        PayloadHex = "00112233445566778899",
    };
}
```

Task 3 测试里的 `RecordingSend` 私有嵌套类删除，改用上面的共享类型。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TransmitExecutorOneShotTests"`
Expected: 编译失败，`TransmitExecutor` / `IsChannelAvailable` 不存在。

- [ ] **Step 3: 写实现**

`SendService.cs` 新增：

```csharp
/// <summary>True when the multi-channel snapshot currently contains this id.</summary>
public virtual bool IsChannelAvailable(ChannelId channelId)
    => Volatile.Read(ref _channels)?.ContainsKey(channelId) == true;
```

`TransmitRequestBuilder.cs`：

```csharp
using System.Globalization;
using PeakCan.Host.App.Models;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Core.J1939;

namespace PeakCan.Host.App.Services.Transmit;

internal sealed record TransmitRequest(
    CanFrame? Frame,
    J1939TransmitSpec? J1939,
    string? Error)
{
    public bool IsSuccess => Error is null;
}

internal static class TransmitRequestBuilder
{
    public static TransmitRequest Build(
        TransmitRow row, DbcService dbc, DbcEncodeService encoder)
    {
        return row.Kind switch
        {
            TransmitRowKind.Raw => BuildRaw(row),
            TransmitRowKind.Dbc => BuildDbc(row, dbc, encoder),
            TransmitRowKind.J1939 => BuildJ1939(row),
            _ => new TransmitRequest(null, null, $"未知行类型：{row.Kind}"),
        };
    }

    private static TransmitRequest BuildRaw(TransmitRow row)
    {
        if (!uint.TryParse(row.RawId.ToString(CultureInfo.InvariantCulture), out _))
            return new(null, null, "ID 无效");
        var max = row.IsExtended ? 0x1FFFFFFFu : 0x7FFu;
        if (row.RawId > max)
            return new(null, null, $"ID 0x{row.RawId:X} 超出{(row.IsExtended ? "扩展" : "标准")}帧上限");

        byte[] bytes;
        try { bytes = ParseHex(row.DataHex); }
        catch (FormatException ex) { return new(null, null, $"数据无效：{ex.Message}"); }

        if (row.IsRtr && row.IsFd)
            return new(null, null, "RTR 不适用于 CAN FD");
        if (!row.IsFd && bytes.Length > 8)
            return new(null, null, $"非 FD 数据不能超过 8 字节（当前 {bytes.Length}）");
        if (row.IsFd && bytes.Length > 64)
            return new(null, null, $"FD 数据不能超过 64 字节（当前 {bytes.Length}）");

        var canId = new CanId(row.RawId, row.IsExtended ? FrameFormat.Extended : FrameFormat.Standard);
        var flags = FrameFlags.None;
        if (row.IsFd) flags |= FrameFlags.Fd;
        if (row.IsRtr) flags |= FrameFlags.Rtr;
        if (row.IsBitRateSwitch) flags |= FrameFlags.BitRateSwitch;
        if (row.IsErrorStateIndicator) flags |= FrameFlags.ErrorStateIndicator;
        return new(new CanFrame(canId, bytes, flags, ChannelId.None, default), null, null);
    }

    private static TransmitRequest BuildDbc(
        TransmitRow row, DbcService dbc, DbcEncodeService encoder)
    {
        var message = dbc.Current?.Messages
            .FirstOrDefault(m => string.Equals(m.Name, row.DbcMessageName, StringComparison.Ordinal));
        if (message is null)
            return new(null, null, $"DBC 消息不存在：{row.DbcMessageName}");

        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var signal in row.SignalValues)
        {
            if (signal.Value.HasValue) values[signal.Name] = signal.Value.Value;
        }

        try
        {
            var payload = encoder.Encode(message, values);
            return new(DbcFrameFactory.Create(message, payload), null, null);
        }
        catch (Exception ex) when (ex is DbcSignalEncodeException or ArgumentException)
        {
            return new(null, null, ex.Message);
        }
    }

    private static TransmitRequest BuildJ1939(TransmitRow row)
    {
        if (!TryParseHexUInt32(row.PgnHex, out var pgn))
            return new(null, null, $"PGN 无效：{row.PgnHex}");
        if (!byte.TryParse(row.Priority, NumberStyles.Integer, CultureInfo.InvariantCulture, out var priority)
            || priority > 7)
            return new(null, null, $"优先级无效：{row.Priority}");
        if (!TryParseHexByte(row.SourceAddressHex, out var sa))
            return new(null, null, $"源地址无效：{row.SourceAddressHex}");

        byte? da = null;
        if (!string.IsNullOrWhiteSpace(row.DestinationAddressHex))
        {
            if (!TryParseHexByte(row.DestinationAddressHex, out var parsed))
                return new(null, null, $"目标地址无效：{row.DestinationAddressHex}");
            da = parsed;
        }

        byte[] payload;
        try { payload = ParseHex(row.PayloadHex); }
        catch (FormatException ex) { return new(null, null, $"载荷无效：{ex.Message}"); }

        if (row.TpMode == TpMode.RtsCts && da is null)
            return new(null, null, "RTS-CTS 模式必须提供目标地址（DA）");
        if (row.TpMode != TpMode.RtsCts && payload.Length is > 0 and <= 8 && row.TpMode != TpMode.Single)
            return new(null, null, "≤8 字节请选择单帧模式");
        if (row.TpMode == TpMode.Single)
        {
            if (payload.Length is < 1 or > 8)
                return new(null, null, $"单帧载荷必须 1–8 字节（当前 {payload.Length}）");
            if (J1939Id.IsPdu1Pgn(pgn) && da is null)
                return new(null, null, "PDU1 PGN 必须提供目标地址（DA）");
            if (!J1939Id.IsPdu1Pgn(pgn) && da is not null)
                return new(null, null, "PDU2 PGN 不允许目标地址（DA）");
        }
        else
        {
            if (payload.Length <= 8)
                return new(null, null, $"TP 模式载荷必须大于 8 字节（当前 {payload.Length}）");
            if (payload.Length > new J1939TpOptions().MaxPayloadBytes)
                return new(null, null, $"载荷超过 TP 上限 {new J1939TpOptions().MaxPayloadBytes} 字节");
        }

        return new(null, new J1939TransmitSpec(pgn, priority, sa, da, payload, row.TpMode), null);
    }

    private static byte[] ParseHex(string text)
    {
        var stripped = (text ?? "").Replace(" ", "").Replace("-", "");
        if (stripped.Length == 0) throw new FormatException("hex 为空");
        if ((stripped.Length & 1) == 1) stripped = "0" + stripped;
        var bytes = new byte[stripped.Length / 2];
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] = Convert.ToByte(stripped.Substring(i * 2, 2), 16);
        return bytes;
    }

    private static bool TryParseHexUInt32(string text, out uint value)
    {
        var s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryParseHexByte(string text, out byte value)
    {
        var s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return byte.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }
}
```

`J1939TransmitSpec.cs`：

```csharp
using PeakCan.HIL.Core.J1939;

namespace PeakCan.Host.App.Services.Transmit;

internal sealed record J1939TransmitSpec(
    uint Pgn, byte Priority, byte Sa, byte? Da, byte[] Payload, TpMode Mode);
```

`TransmitExecutor.cs` 的一次性部分：

```csharp
public sealed partial class TransmitExecutor : IDisposable, IAsyncDisposable
{
    private readonly SendService _send;
    private readonly DbcEncodeService _encoder;
    private readonly DbcService _dbc;
    private readonly J1939TpLayer _tp;
    private readonly ITimerFactory _timerFactory;
    private readonly ILogger<TransmitExecutor> _logger;
    private readonly Func<long>? _rejectedCount;
    private readonly object _gate = new();
    private CancellationTokenSource? _runCts;
    private long _generation;

    public event EventHandler<TransmitRowResult>? RowCompleted;
    public event EventHandler? BusyStateChanged;

    public bool IsRunning { get; private set; }
    public bool IsCyclicRunning { get; private set; }
    public bool IsBusy => IsRunning || IsCyclicRunning;

    // ctor 按 Interfaces 段实现，_timerFactory 供 Task 4 使用。

    public async Task<TransmitRunResult> SendOnceAsync(
        IReadOnlyList<TransmitRow> rows, TransmitRunMode mode,
        int delayMs, int iterations, IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (iterations < 1) throw new ArgumentOutOfRangeException(nameof(iterations));
        if (delayMs < 0) throw new ArgumentOutOfRangeException(nameof(delayMs));

        var gen = Interlocked.Increment(ref _generation);
        SetRunning(true);
        _runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _runCts.Token;
        var sent = 0;
        var failed = 0;
        var completedIterations = 0;
        var tpKeys = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            for (var iteration = 0; iteration < iterations; iteration++)
            {
                token.ThrowIfCancellationRequested();
                if (mode == TransmitRunMode.Concurrent)
                {
                    var tasks = rows.Select(row => SendRowOnceAsync(row, gen, tpKeys, token)).ToArray();
                    var results = await Task.WhenAll(tasks).ConfigureAwait(false);
                    sent += results.Count(ok => ok);
                    failed += results.Count(ok => !ok);
                }
                else
                {
                    for (var i = 0; i < rows.Count; i++)
                    {
                        if (i > 0 && delayMs > 0)
                            await Task.Delay(delayMs, token).ConfigureAwait(false);
                        var ok = await SendRowOnceAsync(rows[i], gen, tpKeys, token).ConfigureAwait(false);
                        if (ok) sent++; else failed++;
                    }
                }

                completedIterations++;
                progress?.Report(sent + failed);
            }
        }
        finally
        {
            _runCts.Dispose();
            _runCts = null;
            SetRunning(false);
        }

        return new TransmitRunResult(sent, failed, completedIterations);
    }

    private async Task<bool> SendRowOnceAsync(
        TransmitRow row, long gen, HashSet<string> tpKeys, CancellationToken ct)
    {
        var request = TransmitRequestBuilder.Build(row, _dbc, _encoder);
        if (!request.IsSuccess)
        {
            Report(row, false, request.Error, gen);
            return false;
        }

        if (request.J1939 is { } spec)
        {
            var key = spec.Mode switch
            {
                TpMode.Bam => $"BAM:{spec.Pgn}:{spec.Sa}",
                TpMode.RtsCts => $"RTS:{spec.Sa}:{spec.Da}",
                _ => null,
            };
            if (key is not null)
            {
                lock (_gate)
                {
                    if (!tpKeys.Add(key))
                    {
                        Report(row, false, "J1939 TP 目标重复，已拒绝并发", gen);
                        return false;
                    }
                }
            }

            var result = await SendTpAsync(row, spec, request.Frame, ct).ConfigureAwait(false);
            Report(row, result.Ok, result.Error, gen);
            return result.Ok;
        }

        if (row.Channel is { } channel && !_send.IsChannelAvailable(channel))
        {
            Report(row, false, $"通道不可用：{channel}", gen);
            return false;
        }

        try
        {
            var result = row.Channel is { } cid
                ? await _send.SendAsync(request.Frame!, cid, ct).ConfigureAwait(false)
                : await _send.SendAsync(request.Frame!, ct).ConfigureAwait(false);
            Report(row, result.IsSuccess, result.IsSuccess ? null : $"{result.Error!.Code} {result.Error.Message}", gen);
            return result.IsSuccess;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Transmit row failed");
            Report(row, false, ex.Message, gen);
            return false;
        }
    }

    private async Task<(bool Ok, string? Error)> SendTpAsync(
        TransmitRow row, J1939TransmitSpec spec, CanFrame? singleFrame, CancellationToken ct)
    {
        switch (spec.Mode)
        {
            case TpMode.Single:
                // 单帧走 SendService，保留行通道
                if (row.Channel is { } channel && !_send.IsChannelAvailable(channel))
                    return (false, $"通道不可用：{channel}");
                var frame = new CanFrame(
                    new CanId(J1939Id.Compose(spec.Priority, spec.Pgn, spec.Sa, spec.Da), FrameFormat.Extended),
                    spec.Payload, FrameFlags.None, ChannelId.None, default);
                var r = row.Channel is { } cid
                    ? await _send.SendAsync(frame, cid, ct).ConfigureAwait(false)
                    : await _send.SendAsync(frame, ct).ConfigureAwait(false);
                return (r.IsSuccess, r.IsSuccess ? null : r.Error!.Message);
            case TpMode.Bam:
                var bam = await _tp.SendBamAsync(spec.Pgn, spec.Priority, spec.Sa, spec.Payload, ct)
                    .ConfigureAwait(false);
                return (bam.IsSuccess, bam.IsSuccess ? null : bam.Error!.Message);
            case TpMode.RtsCts:
                var rts = await _tp.SendRtsCtsAsync(
                    spec.Pgn, spec.Priority, spec.Sa, spec.Da!.Value, spec.Payload, ct).ConfigureAwait(false);
                return (rts.IsSuccess, rts.IsSuccess ? null : rts.Error!.Message);
            default:
                return (false, "未知 J1939 模式");
        }
    }

    internal void Report(TransmitRow row, bool ok, string? error, long gen)
    {
        if (gen != Volatile.Read(ref _generation)) return; // 丢弃旧 generation
        ((Action)(() =>
        {
            if (ok) row.SuccessCount++;
            else row.FailureCount++;
            row.LastError = error;
            RowCompleted?.Invoke(this, new TransmitRowResult(row, ok, error, gen));
        })).RunOnUiPost();
    }

    private void SetRunning(bool value)
    {
        IsRunning = value;
        BusyStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() { StopAllCore(); }
    public ValueTask DisposeAsync() { StopAllCore(); return ValueTask.CompletedTask; }
    private void StopAllCore() { _runCts?.Cancel(); /* Task 4 补周期停止 */ }
}
```

> 注：`row.SuccessCount++` 只在 `Report` 内于 UI 调度器执行；测试若无 `Application`，`RunOnUiPost` 直接内联，断言稳定。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TransmitExecutorOneShotTests"`
Expected: 6 passed。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/Services/SendService.cs src/PeakCan.Host.App/Services/Transmit tests/PeakCan.Host.App.Tests/Services/Transmit
git commit -m "feat(transmit): one-shot executor with strict channel and TP arbitration"
```

---

### Task 4: 执行器 — 行级周期、启停、代际

**Files:**
- Modify: `src/PeakCan.Host.App/Services/Transmit/TransmitExecutor.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Transmit/TransmitExecutorCyclicTests.cs`

**Interfaces:**
- Consumes: Task 3 的 `TransmitExecutor`、`TransmitRequestBuilder`、`FakeTimerFactory`
- Produces:
  - `void StartCyclic(IReadOnlyList<TransmitRow> rows)`
  - `void StartCyclic(TransmitRow row)`
  - `Task StopCyclicAsync(TransmitRow? row, CancellationToken ct)`
  - `Task StopAllAndWaitAsync(CancellationToken ct)`
  - `IsCyclicRunning`

- [ ] **Step 1: 写失败测试**

```csharp
using FluentAssertions;
using PeakCan.Host.App.Models;
using PeakCan.Host.App.Services.Transmit;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Transmit;

public sealed class TransmitExecutorCyclicTests
{
    [Fact]
    public async Task Each_Row_Runs_On_Its_Own_Timer()
    {
        var send = new RecordingSend();
        var timers = new FakeTimerFactory();
        var exec = TestExecutor.Create(send, timers);
        var a = new TransmitRow { DataHex = "AA", PeriodMs = 10 };
        var b = new TransmitRow { DataHex = "BB", PeriodMs = 20 };

        exec.StartCyclic([a, b]);
        timers.CreatedCyclicTimers.Should().HaveCount(2);
        timers.CreatedCyclicTimers[0].Fire();
        timers.CreatedCyclicTimers[1].Fire();

        send.Sent.Should().HaveCount(2);
        await exec.StopAllAndWaitAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Start_Cyclic_For_Selected_Row_Only_Starts_That_Row()
    {
        var send = new RecordingSend();
        var timers = new FakeTimerFactory();
        var exec = TestExecutor.Create(send, timers);
        var a = new TransmitRow { PeriodMs = 10 };
        var b = new TransmitRow { PeriodMs = 10 };

        exec.StartCyclic(a);

        timers.CreatedCyclicTimers.Should().ContainSingle();
        await exec.StopCyclicAsync(a, CancellationToken.None);
        timers.CreatedCyclicTimers[0].Fire(); // Dispose 后 Fire 是 no-op
        send.Sent.Should().BeEmpty();
        _ = b;
    }

    [Fact]
    public async Task Cyclic_Tick_Reads_Latest_Data()
    {
        var send = new RecordingSend();
        var timers = new FakeTimerFactory();
        var exec = TestExecutor.Create(send, timers);
        var row = new TransmitRow { DataHex = "AA", PeriodMs = 10 };
        exec.StartCyclic(row);

        row.DataHex = "BB";
        timers.CreatedCyclicTimers[0].Fire();

        send.Sent.Single().Frame.Data.Should().Equal(0xBB);
        await exec.StopAllAndWaitAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Stale_Generation_Result_Is_Ignored()
    {
        var exec = TestExecutor.Create(new RecordingSend(), new FakeTimerFactory());
        var row = new TransmitRow { PeriodMs = 10 };
        exec.StartCyclic(row);
        await exec.StopAllAndWaitAsync(CancellationToken.None);

        // 停后手动按旧代际上报，不应增加计数
        var before = row.SuccessCount;
        exec.Report(row, true, null, generation: 0); // 0 永远不是有效代际
        row.SuccessCount.Should().Be(before);
    }

    [Fact]
    public async Task Stop_Waits_For_InFlight_Work()
    {
        var gate = new TaskCompletionSource<bool>();
        var send = new BlockingSend(gate.Task);
        var timers = new FakeTimerFactory();
        var exec = TestExecutor.Create(send, timers);
        var row = new TransmitRow { PeriodMs = 10 };
        exec.StartCyclic(row);
        timers.CreatedCyclicTimers[0].Fire();

        var stopping = exec.StopAllAndWaitAsync(CancellationToken.None);
        stopping.IsCompleted.Should().BeFalse();
        gate.SetResult(true);
        await stopping;
        exec.IsCyclicRunning.Should().BeFalse();
    }
}
```

`RecordingSend` 与 `TestExecutor` 从 Task 3 的测试辅助复用；`BlockingSend` 在测试文件内定义（重写 `SendAsync` 等 gate）。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TransmitExecutorCyclicTests"`
Expected: 编译失败，`StartCyclic` 不存在。

- [ ] **Step 3: 写实现**

在 `TransmitExecutor` 中补：

```csharp
private readonly Dictionary<TransmitRow, ICyclicTimer> _cyclicTimers = new();
private readonly Dictionary<TransmitRow, Task> _inFlight = new();
private readonly HashSet<string> _cyclicTpKeys = new(StringComparer.Ordinal);

public void StartCyclic(IReadOnlyList<TransmitRow> rows)
{
    foreach (var row in rows.Where(r => r.PeriodMs > 0))
        StartCyclic(row);
}

public void StartCyclic(TransmitRow row)
{
    if (row.PeriodMs <= 0) return;
    lock (_gate)
    {
        if (_cyclicTimers.ContainsKey(row)) return;
        row.SuccessCount = 0;
        row.FailureCount = 0;
        _cyclicTpKeys.Clear();
        var gen = Interlocked.Increment(ref _generation);
        var timer = _timerFactory.CreateCyclicTimer(
            _ => _ = TickAsync(row, gen), null,
            TimeSpan.FromMilliseconds(row.PeriodMs));
        _cyclicTimers[row] = timer;
        IsCyclicRunning = true;
    }
    BusyStateChanged?.Invoke(this, EventArgs.Empty);
}

private async Task TickAsync(TransmitRow row, long gen)
{
    lock (_gate)
    {
        if (_inFlight.ContainsKey(row)) return; // 行级 in-flight 闸
        var task = SendRowOnceAsync(row, gen, _cyclicTpKeys, CancellationToken.None);
        _inFlight[row] = task;
    }

    try { await ((Task)_inFlight[row]).ConfigureAwait(false); }
    finally { lock (_gate) _inFlight.Remove(row); }
}

public async Task StopCyclicAsync(TransmitRow? row, CancellationToken ct)
{
    Task[] pending;
    lock (_gate)
    {
        if (row is null)
        {
            foreach (var timer in _cyclicTimers.Values) timer.Dispose();
            _cyclicTimers.Clear();
            _cyclicTpKeys.Clear();
            pending = _inFlight.Values.ToArray();
        }
        else
        {
            if (_cyclicTimers.Remove(row, out var timer)) timer.Dispose();
            pending = _inFlight.TryGetValue(row, out var task) ? [task] : [];
        }
        // 停止即失效：在途结果按旧代际丢弃，不得污染下一次启动的计数。
        Interlocked.Increment(ref _generation);
        IsCyclicRunning = _cyclicTimers.Count > 0;
    }
    BusyStateChanged?.Invoke(this, EventArgs.Empty);

    if (pending.Length > 0)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try { await Task.WhenAll(pending).WaitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { /* 超时保留活动真值，由测量协调器复核 */ }
    }
}

public async Task StopAllAndWaitAsync(CancellationToken ct)
{
    _runCts?.Cancel();
    await StopCyclicAsync(null, ct).ConfigureAwait(false);
}
```

`SendRowOnceAsync` 里的 TP 同键集合在周期场景应为“跨行持久集合”。当前一次性调用每次建新集合；Task 4 改为字段 `_tpKeys` 并在 `StartCyclic` 时重建；`TickAsync` 传入 `_tpKeys`。一次性调用仍用局部集合。实现时二选一，以测试 `Duplicate_Tp_Keys_Are_Rejected` 同时覆盖一次性与周期。

`FakeCyclicTimer` 需要 `Fire()` 与 `Disposed`；若现有 `FakeCyclicTimer` 没有 `Disposed` 属性，测试里改为断言 `timers.DisposedCount`（按 FakeTimerFactory 现有 API 调整）。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TransmitExecutorCyclicTests"`
Expected: 5 passed。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/Services/Transmit/TransmitExecutor.cs tests/PeakCan.Host.App.Tests/Services/Transmit/TransmitExecutorCyclicTests.cs
git commit -m "feat(transmit): per-row cyclic scheduler with generation guard"
```

---

### Task 5: `TransmitViewModel`

**Files:**
- Create: `src/PeakCan.Host.App/ViewModels/TransmitViewModel.cs`
- Create: `src/PeakCan.Host.App/ViewModels/TransmitViewModel/RowsFlow.cs`
- Create: `src/PeakCan.Host.App/ViewModels/TransmitViewModel/RunFlow.cs`
- Create: `src/PeakCan.Host.App/ViewModels/TransmitViewModel/LibraryFlow.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/TransmitViewModelTests.cs`

**Interfaces:**
- Consumes: `TransmitExecutor`、`TransmitLibrary`、`DbcService`、Task 1 行模型
- Produces:
  - `TransmitViewModel` 构造 `(TransmitExecutor executor, TransmitLibrary library, DbcService dbc, ILogger<TransmitViewModel> logger, Func<long>? rateLimitRejectedCountProvider = null)`
  - 可观察：`Rows`、`SelectedRow`、`DefaultChannelId`、`IsRunning`、`IsCyclicRunning`、`IsBusy`、`Status`、`RateLimitRejectedCount`、`RateLimitRejectedVisibility`、`AvailableDbcMessages`
  - 命令：`AddRowCommand`、`RemoveRowCommand`、`DuplicateRowCommand`、`MoveUpCommand`、`MoveDownCommand`、`ClearRowsCommand`、`SendSelectedCommand`、`SendAllCommand`、`StartCyclicCommand`、`StopCyclicCommand`、`StartSelectedCyclicCommand`、`StopSelectedCyclicCommand`、`SaveConfigCommand`、`LoadConfigCommand`、`DeleteConfigCommand`
  - `Task StopAllAndWaitAsync(CancellationToken ct)`

- [ ] **Step 1: 写失败测试**

```csharp
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Models;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Transmit;
using PeakCan.Host.App.ViewModels;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class TransmitViewModelTests
{
    [Fact]
    public void Constructor_Seeds_One_Raw_Row()
    {
        using var h = new Harness();
        h.Vm.Rows.Should().ContainSingle();
        h.Vm.Rows[0].Kind.Should().Be(TransmitRowKind.Raw);
    }

    [Fact]
    public void AddRow_Inherits_Default_Channel()
    {
        using var h = new Harness();
        h.Vm.DefaultChannelId = new ChannelId(3);
        h.Vm.AddRowCommand.Execute(null);
        h.Vm.Rows[^1].Channel.Should().Be(new ChannelId(3));
    }

    [Fact]
    public void IsBusy_Notifies_Measurement_Source()
    {
        using var h = new Harness();
        var raised = new List<string>();
        h.Vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName!);
        h.Vm.Rows[0].PeriodMs = 10;
        h.Vm.StartCyclicCommand.Execute(null);
        raised.Should().Contain(nameof(TransmitViewModel.IsCyclicRunning));
        h.Vm.StopAllAndWaitAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    [Fact]
    public void Structural_Commands_Are_Disabled_While_Busy()
    {
        using var h = new Harness();
        h.Vm.Rows[0].PeriodMs = 10;
        h.Vm.StartCyclicCommand.Execute(null);
        h.Vm.AddRowCommand.CanExecute(null).Should().BeFalse();
        h.Vm.StopAllAndWaitAsync(CancellationToken.None).GetAwaiter().GetResult();
        h.Vm.AddRowCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public void SaveConfig_Requires_Name_And_RoundTrips_Rows()
    {
        using var h = new Harness();
        h.Vm.SaveNameText = "cfg";
        h.Vm.SaveConfigCommand.Execute(null);
        h.Vm.Configs.Should().ContainSingle(c => c.Name == "cfg");
    }

    private sealed class Harness : IDisposable
    {
        public Harness()
        {
            var lib = new TransmitLibrary(Path.Combine(Path.GetTempPath(), "pk-" + Guid.NewGuid().ToString("N") + ".json"));
            var send = new RecordingSend();
            var exec = TestExecutor.Create(send, new FakeTimerFactory());
            Vm = new TransmitViewModel(
                exec, lib,
                new DbcService(NullLogger<DbcService>.Instance),
                NullLogger<TransmitViewModel>.Instance);
        }

        public TransmitViewModel Vm { get; }
        public void Dispose() { Vm.Dispose(); }
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TransmitViewModelTests"`
Expected: 编译失败，`TransmitViewModel` 不存在。

- [ ] **Step 3: 写实现**

`TransmitViewModel.cs`（核心，完整）：

```csharp
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PeakCan.Host.App.Models;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Transmit;
using PeakCan.HIL.Core;

namespace PeakCan.Host.App.ViewModels;

/// <summary>统一发送视图的 VM：命令接线与可观察状态；发送逻辑在 TransmitExecutor。</summary>
public sealed partial class TransmitViewModel : ObservableObject, IDisposable
{
    private readonly TransmitExecutor _executor;
    private readonly TransmitLibrary _library;
    private readonly DbcService _dbc;
    private readonly ILogger<TransmitViewModel> _logger;
    private readonly Func<long>? _getRejectedCount;
    private readonly System.Windows.Threading.DispatcherTimer _pollTimer;

    public ObservableCollection<TransmitRow> Rows { get; } = new();
    public ObservableCollection<Message> AvailableDbcMessages { get; } = new();
    public ObservableCollection<SavedTransmitConfig> Configs { get; } = new();

    [ObservableProperty] private TransmitRow? _selectedRow;
    [ObservableProperty] private ChannelId? _defaultChannelId;
    [ObservableProperty] private string _saveNameText = "";
    [ObservableProperty] private SavedTransmitConfig? _selectedConfig;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isCyclicRunning;
    [ObservableProperty] private long _rateLimitRejectedCount;

    public bool IsBusy => IsRunning || IsCyclicRunning;
    public System.Windows.Visibility RateLimitRejectedVisibility
        => RateLimitRejectedCount > 0 ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    public TransmitViewModel(
        TransmitExecutor executor, TransmitLibrary library, DbcService dbc,
        ILogger<TransmitViewModel> logger, Func<long>? rateLimitRejectedCountProvider = null)
    {
        _executor = executor;
        _library = library;
        _dbc = dbc;
        _logger = logger;
        _getRejectedCount = rateLimitRejectedCountProvider;

        _executor.RowCompleted += OnRowCompleted;
        _executor.BusyStateChanged += OnBusyStateChanged;
        _dbc.DbcLoaded += OnDbcLoaded;

        foreach (var message in _dbc.Current?.Messages ?? [])
            AvailableDbcMessages.Add(message);

        var configs = _library.LoadOrMigrate(out var report);
        foreach (var config in configs) Configs.Add(config);
        if (report.Skipped > 0 || report.Warnings.Count > 0)
            Status = $"迁移完成：{report.Imported} 条，跳过 {report.Skipped} 条";

        Rows.Add(NewRow());
        SelectedRow = Rows[0];

        _pollTimer = new System.Windows.Threading.DispatcherTimer
        { Interval = TimeSpan.FromMilliseconds(200) };
        _pollTimer.Tick += (_, _) => RateLimitRejectedCount =
            RateLimitStatus.Refresh(_getRejectedCount, RateLimitRejectedCount, _logger);
        _pollTimer.Start();
    }

    private TransmitRow NewRow() => new() { Channel = DefaultChannelId };

    partial void OnIsRunningChanged(bool value) => OnPropertyChanged(nameof(IsBusy));
    partial void OnIsCyclicRunningChanged(bool value) => OnPropertyChanged(nameof(IsBusy));
    partial void OnRateLimitRejectedCountChanged(long value)
        => OnPropertyChanged(nameof(RateLimitRejectedVisibility));

    private void OnBusyStateChanged(object? sender, EventArgs e)
    {
        ((Action)(() =>
        {
            IsRunning = _executor.IsRunning;
            IsCyclicRunning = _executor.IsCyclicRunning;
            NotifyCommands();
        })).RunOnUiPost();
    }

    private void OnRowCompleted(object? sender, TransmitRowResult e)
    {
        // executor 已封送到 UI；这里只刷新状态栏
        Status = e.Success ? $"已发送：{e.Row.DbcMessageName ?? e.Row.Kind.ToString()}" : $"失败：{e.Error}";
    }

    private void OnDbcLoaded(PeakCan.HIL.Core.Dbc.DbcDocument doc)
    {
        ((Action)(() =>
        {
            AvailableDbcMessages.Clear();
            foreach (var message in doc.Messages) AvailableDbcMessages.Add(message);
        })).RunOnUiPost();
    }

    public Task StopAllAndWaitAsync(CancellationToken ct) => _executor.StopAllAndWaitAsync(ct);

    public void Dispose()
    {
        _pollTimer.Stop();
        _executor.RowCompleted -= OnRowCompleted;
        _executor.BusyStateChanged -= OnBusyStateChanged;
        _dbc.DbcLoaded -= OnDbcLoaded;
        _executor.Dispose();
    }
}
```

`RowsFlow.cs`：

```csharp
public sealed partial class TransmitViewModel
{
    private bool CanEditRows() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanEditRows))]
    private void AddRow()
    {
        var row = NewRow();
        Rows.Add(row);
        SelectedRow = row;
    }

    [RelayCommand(CanExecute = nameof(CanEditRows))]
    private void RemoveRow()
    {
        if (SelectedRow is null) return;
        var index = Rows.IndexOf(SelectedRow);
        Rows.Remove(SelectedRow);
        SelectedRow = Rows.Count > 0 ? Rows[Math.Min(index, Rows.Count - 1)] : null;
    }

    [RelayCommand(CanExecute = nameof(CanEditRows))]
    private void DuplicateRow()
    {
        if (SelectedRow is null) return;
        var source = SelectedRow;
        var clone = new TransmitRow
        {
            Kind = source.Kind,
            RawId = source.RawId,
            DataHex = source.DataHex,
            IsExtended = source.IsExtended,
            IsFd = source.IsFd,
            IsRtr = source.IsRtr,
            IsBitRateSwitch = source.IsBitRateSwitch,
            IsErrorStateIndicator = source.IsErrorStateIndicator,
            DbcMessageName = source.DbcMessageName,
            PgnHex = source.PgnHex,
            Priority = source.Priority,
            SourceAddressHex = source.SourceAddressHex,
            DestinationAddressHex = source.DestinationAddressHex,
            TpMode = source.TpMode,
            PayloadHex = source.PayloadHex,
            Channel = source.Channel,
            PeriodMs = source.PeriodMs,
        };
        foreach (var signal in source.SignalValues)
            clone.SignalValues.Add(new DbcSignalValue { Signal = signal.Signal, Name = signal.Name, Value = signal.Value });
        var index = Rows.IndexOf(source);
        Rows.Insert(index + 1, clone);
        SelectedRow = clone;
    }

    [RelayCommand(CanExecute = nameof(CanEditRows))]
    private void MoveUp()
    {
        if (SelectedRow is null) return;
        var index = Rows.IndexOf(SelectedRow);
        if (index > 0) Rows.Move(index, index - 1);
    }

    [RelayCommand(CanExecute = nameof(CanEditRows))]
    private void MoveDown()
    {
        if (SelectedRow is null) return;
        var index = Rows.IndexOf(SelectedRow);
        if (index >= 0 && index < Rows.Count - 1) Rows.Move(index, index + 1);
    }

    [RelayCommand(CanExecute = nameof(CanEditRows))]
    private void ClearRows()
    {
        Rows.Clear();
        SelectedRow = null;
    }
}
```

`RunFlow.cs`：

```csharp
public sealed partial class TransmitViewModel
{
    private bool CanSendSelected() => !IsRunning && SelectedRow is not null;
    private bool CanSendAll() => !IsRunning && Rows.Count > 0;
    private bool CanStartCyclic() => Rows.Any(r => r.PeriodMs > 0);
    private bool CanStopCyclic() => IsCyclicRunning;

    [RelayCommand(CanExecute = nameof(CanSendSelected))]
    private async Task SendSelectedAsync()
    {
        if (SelectedRow is null) return;
        await RunOnceAsync([SelectedRow]);
    }

    [RelayCommand(CanExecute = nameof(CanSendAll))]
    private async Task SendAllAsync() => await RunOnceAsync(Rows.ToList());

    private async Task RunOnceAsync(IReadOnlyList<TransmitRow> rows)
    {
        Status = "发送中…";
        var result = await _executor.SendOnceAsync(
            rows, RunMode, DelayMs, Math.Max(1, Iterations));
        Status = $"完成：Sent {result.SentCount} / failed {result.FailureCount} / iterations {result.IterationsCompleted}";
        NotifyCommands();
    }

    [RelayCommand(CanExecute = nameof(CanStartCyclic))]
    private void StartCyclic()
    {
        _executor.StartCyclic(Rows);
        Status = $"正在周期发送：{Rows.Count(r => r.PeriodMs > 0)} 行";
    }

    [RelayCommand(CanExecute = nameof(CanStopCyclic))]
    private async Task StopCyclicAsync()
    {
        Status = "正在停止…";
        await _executor.StopCyclicAsync(null, CancellationToken.None);
        Status = "已停止";
        NotifyCommands();
    }

    [RelayCommand]
    private void StartSelectedCyclic()
    {
        if (SelectedRow is { PeriodMs: > 0 } row) _executor.StartCyclic(row);
    }

    [RelayCommand]
    private async Task StopSelectedCyclicAsync()
    {
        if (SelectedRow is { } row) await _executor.StopCyclicAsync(row, CancellationToken.None);
    }

    [ObservableProperty] private TransmitRunMode _runMode = TransmitRunMode.Concurrent;
    [ObservableProperty] private int _delayMs;
    [ObservableProperty] private int _iterations = 1;

    private void NotifyCommands()
    {
        AddRowCommand.NotifyCanExecuteChanged();
        RemoveRowCommand.NotifyCanExecuteChanged();
        DuplicateRowCommand.NotifyCanExecuteChanged();
        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
        ClearRowsCommand.NotifyCanExecuteChanged();
        SendSelectedCommand.NotifyCanExecuteChanged();
        SendAllCommand.NotifyCanExecuteChanged();
        StartCyclicCommand.NotifyCanExecuteChanged();
        StopCyclicCommand.NotifyCanExecuteChanged();
    }
}
```

`LibraryFlow.cs`：

```csharp
public sealed partial class TransmitViewModel
{
    [RelayCommand(CanExecute = nameof(CanEditRows))]
    private void SaveConfig()
    {
        var name = (SaveNameText ?? "").Trim();
        if (name.Length == 0) { Status = "配置名称必填"; return; }
        var config = new SavedTransmitConfig(
            name, DefaultChannelId is { } d ? d.Handle : null, RunMode, DelayMs, Iterations,
            Rows.Select(ToSaved).ToList(), DateTimeOffset.UtcNow);
        try
        {
            _library.Add(config);
            var index = Configs.ToList().FindIndex(c => c.Name == name);
            if (index >= 0) Configs[index] = config; else Configs.Add(config);
            Status = $"已保存 '{name}'";
        }
        catch (Exception ex)
        {
            Status = $"保存失败：{ex.Message}";
            _logger.LogError(ex, "Transmit config save failed");
        }
    }

    [RelayCommand(CanExecute = nameof(CanEditRows))]
    private void LoadConfig()
    {
        if (SelectedConfig is null) return;
        DefaultChannelId = SelectedConfig.DefaultChannelId is { } id ? new ChannelId(id) : null;
        // ChannelId 是 readonly record struct ChannelId(ushort Handle)，库中以 ushort 存取。
        RunMode = SelectedConfig.Mode;
        DelayMs = SelectedConfig.DelayMs;
        Iterations = SelectedConfig.Iterations;
        Rows.Clear();
        foreach (var saved in SelectedConfig.Rows)
            Rows.Add(FromSaved(saved));
        SelectedRow = Rows.Count > 0 ? Rows[0] : null;
        Status = $"已加载 '{SelectedConfig.Name}'";
    }

    [RelayCommand(CanExecute = nameof(CanEditRows))]
    private void DeleteConfig()
    {
        if (SelectedConfig is null) return;
        try
        {
            if (_library.Remove(SelectedConfig.Name))
            {
                Configs.Remove(SelectedConfig);
                Status = $"已删除 '{SelectedConfig.Name}'";
            }
        }
        catch (Exception ex)
        {
            Status = $"删除失败：{ex.Message}";
            _logger.LogError(ex, "Transmit config delete failed");
        }
    }

    private static SavedTransmitRow ToSaved(TransmitRow row) => new()
    {
        Kind = row.Kind,
        RawId = row.RawId,
        DataHex = row.DataHex,
        IsExtended = row.IsExtended,
        IsFd = row.IsFd,
        IsRtr = row.IsRtr,
        IsBitRateSwitch = row.IsBitRateSwitch,
        IsErrorStateIndicator = row.IsErrorStateIndicator,
        DbcMessageName = row.DbcMessageName,
        SignalValues = row.SignalValues
            .Select(s => new SavedSignalValue { Name = s.Name, Value = s.Value }).ToList(),
        PgnHex = row.PgnHex,
        Priority = row.Priority,
        SourceAddressHex = row.SourceAddressHex,
        DestinationAddressHex = row.DestinationAddressHex,
        TpMode = (int)row.TpMode,
        PayloadHex = row.PayloadHex,
        ChannelId = row.Channel is { } c ? c.Handle : null,
        PeriodMs = row.PeriodMs,
    };

    private static TransmitRow FromSaved(SavedTransmitRow saved) => new()
    {
        Kind = saved.Kind,
        RawId = saved.RawId,
        DataHex = saved.DataHex,
        IsExtended = saved.IsExtended,
        IsFd = saved.IsFd,
        IsRtr = saved.IsRtr,
        IsBitRateSwitch = saved.IsBitRateSwitch,
        IsErrorStateIndicator = saved.IsErrorStateIndicator,
        DbcMessageName = saved.DbcMessageName,
        PgnHex = saved.PgnHex,
        Priority = saved.Priority,
        SourceAddressHex = saved.SourceAddressHex,
        DestinationAddressHex = saved.DestinationAddressHex,
        TpMode = (TpMode)saved.TpMode,
        PayloadHex = saved.PayloadHex,
        Channel = saved.ChannelId is { } id ? new ChannelId(id) : null,
        PeriodMs = saved.PeriodMs,
    };
}
```

`ChannelId` 的实际形状（struct/record）按仓库定义修正 `new ChannelId(id)` / `c.Value`。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TransmitViewModelTests"`
Expected: 5 passed。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/ViewModels/TransmitViewModel.cs src/PeakCan.Host.App/ViewModels/TransmitViewModel tests/PeakCan.Host.App.Tests/ViewModels/TransmitViewModelTests.cs
git commit -m "feat(transmit): unified view model with commands and observable state"
```

---

### Task 6: `TransmitView.xaml` 列表、行详情与工具栏

**Files:**
- Create: `src/PeakCan.Host.App/Views/TransmitView.xaml`
- Create: `src/PeakCan.Host.App/Views/TransmitView.xaml.cs`
- Test: `tests/PeakCan.Host.App.Tests/Views/TransmitViewTests.cs`

**Interfaces:**
- Consumes: `TransmitViewModel` 的全部属性与命令
- Produces: `TransmitView : UserControl`

- [ ] **Step 1: 写失败测试（XAML 结构守卫）**

```csharp
using FluentAssertions;
using System.IO;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

public sealed class TransmitViewTests
{
    private static string Xaml => File.ReadAllText(
        Path.Combine(RepoRoot(), "src", "PeakCan.Host.App", "Views", "TransmitView.xaml"));

    [Fact] public void Binds_Rows_And_Commands()
    {
        Xaml.Should().Contain("ItemsSource=\"{Binding Rows}\"");
        Xaml.Should().Contain("SendSelectedCommand");
        Xaml.Should().Contain("StartCyclicCommand");
        Xaml.Should().Contain("StartSelectedCyclicCommand");
    }

    [Fact] public void Has_Three_RowDetails_Templates()
    {
        Xaml.Should().Contain("IsRaw");
        Xaml.Should().Contain("IsDbc");
        Xaml.Should().Contain("IsJ1939");
    }

    [Fact] public void Does_Not_Contain_Retired_Panels()
    {
        Xaml.Should().NotContain("批量发送");
        Xaml.Should().NotContain("DBC 模式");
        Xaml.Should().NotContain("J1939 多帧");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.sln")))
            dir = dir.Parent;
        return dir!.FullName;
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TransmitViewTests"`
Expected: 文件不存在，测试失败。

- [ ] **Step 3: 写 XAML**

`TransmitView.xaml`（完整骨架；三类行详情用 `IsRaw/IsDbc/IsJ1939` 控制可见性）：

```xml
<UserControl x:Class="PeakCan.Host.App.Views.TransmitView"
             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
             xmlns:vm="clr-namespace:PeakCan.Host.App.ViewModels"
             xmlns:controls="clr-namespace:PeakCan.Host.App.Views.Controls"
             xmlns:conv="clr-namespace:PeakCan.Host.App.Composition.Converters"
             d:DataContext="{d:DesignInstance Type=vm:TransmitViewModel}"
             xmlns:d="http://schemas.microsoft.com/expression/blend/2008"
             xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006"
             mc:Ignorable="d">
    <Grid Margin="8">
        <Grid.RowDefinitions>
            <RowDefinition Height="Auto" />
            <RowDefinition Height="Auto" />
            <RowDefinition Height="*" />
            <RowDefinition Height="Auto" />
            <RowDefinition Height="Auto" />
        </Grid.RowDefinitions>

        <DockPanel Grid.Row="0" Margin="0,0,0,6">
            <TextBlock Text="默认通道:" VerticalAlignment="Center" />
            <ComboBox Width="140" Margin="4,0,12,0"
                      ItemsSource="{Binding DataContext.ChannelConnections, RelativeSource={RelativeSource AncestorType=Window}}"
                      DisplayMemberPath="Name" SelectedValuePath="Channel.Id"
                      SelectedValue="{Binding DefaultChannelId, Mode=TwoWay}" />
            <ComboBox Width="160" ItemsSource="{Binding Configs}"
                      SelectedItem="{Binding SelectedConfig}" DisplayMemberPath="Name" />
            <Button Content="加载" Command="{Binding LoadConfigCommand}" Margin="4,0" />
            <Button Content="删除" Command="{Binding DeleteConfigCommand}" Margin="0,0,8,0" />
            <TextBox Width="120" Text="{Binding SaveNameText, UpdateSourceTrigger=PropertyChanged}" />
            <Button Content="保存当前" Command="{Binding SaveConfigCommand}" Margin="4,0,0,0" />
            <Border DockPanel.Dock="Right" Padding="6,2" Background="{StaticResource WarnBg}"
                    Visibility="{Binding RateLimitRejectedVisibility}">
                <TextBlock Text="{Binding RateLimitRejectedCount, StringFormat=限流拒绝: {0}}" />
            </Border>
        </DockPanel>

        <StackPanel Grid.Row="1" Orientation="Horizontal" Margin="0,0,0,6">
            <Button Content="+ 行" Command="{Binding AddRowCommand}" />
            <Button Content="删除" Command="{Binding RemoveRowCommand}" />
            <Button Content="复制" Command="{Binding DuplicateRowCommand}" />
            <Button Content="▲" Command="{Binding MoveUpCommand}" />
            <Button Content="▼" Command="{Binding MoveDownCommand}" />
            <Button Content="清空" Command="{Binding ClearRowsCommand}" />
            <TextBlock Text="模式:" Margin="16,0,4,0" VerticalAlignment="Center" />
            <RadioButton Content="并发" GroupName="RunMode"
                         IsChecked="{Binding RunMode, Converter={StaticResource RunModeToBool}, ConverterParameter=Concurrent}" />
            <RadioButton Content="顺序" GroupName="RunMode"
                         IsChecked="{Binding RunMode, Converter={StaticResource RunModeToBool}, ConverterParameter=Sequential}" />
            <TextBlock Text="间隔" Margin="8,0,4,0" VerticalAlignment="Center" />
            <TextBox Width="50" Text="{Binding DelayMs}" />
            <TextBlock Text="次数" Margin="8,0,4,0" VerticalAlignment="Center" />
            <TextBox Width="50" Text="{Binding Iterations}" />
        </StackPanel>

        <DataGrid Grid.Row="2" ItemsSource="{Binding Rows}" SelectedItem="{Binding SelectedRow}"
                  AutoGenerateColumns="False" CanUserAddRows="False"
                  RowDetailsVisibilityMode="VisibleWhenSelected">
            <DataGrid.Columns>
                <DataGridComboBoxColumn Header="类型" Width="80" SelectedItemBinding="{Binding Kind}">
                    <DataGridComboBoxColumn.ItemsSource>
                        <x:Array Type="{x:Type vm:TransmitRowKind}">
                            <vm:TransmitRowKind>Raw</vm:TransmitRowKind>
                            <vm:TransmitRowKind>Dbc</vm:TransmitRowKind>
                            <vm:TransmitRowKind>J1939</vm:TransmitRowKind>
                        </x:Array>
                    </DataGridComboBoxColumn.ItemsSource>
                </DataGridComboBoxColumn>
                <DataGridTextColumn Header="ID / PGN" Width="100"
                                    Binding="{Binding RawId, StringFormat=0x{0:X}}" />
                <DataGridTextColumn Header="数据 / 消息" Width="*" Binding="{Binding DataHex}" />
                <DataGridTextColumn Header="通道" Width="80" Binding="{Binding Channel}" />
                <DataGridTextColumn Header="周期(ms)" Width="80" Binding="{Binding PeriodMs}" />
                <DataGridTextColumn Header="成功/失败" Width="90"
                                    Binding="{Binding SuccessCount, StringFormat={}{0}}" />
                <DataGridTextColumn Header="状态" Width="180" Binding="{Binding LastError}" />
            </DataGrid.Columns>
            <DataGrid.RowDetailsTemplate>
                <DataTemplate>
                    <Border Padding="8" Background="{StaticResource SurfaceSubtle}">
                        <StackPanel>
                            <!-- Raw -->
                            <StackPanel Visibility="{Binding IsRaw, Converter={StaticResource BoolToVisibility}}">
                                <StackPanel Orientation="Horizontal">
                                    <TextBlock Text="ID (hex):" Width="80" />
                                    <TextBox Width="100" Text="{Binding RawId, Converter={StaticResource UIntToHex}}" />
                                    <CheckBox Content="扩展" IsChecked="{Binding IsExtended}" Margin="8,0" />
                                    <CheckBox Content="FD" IsChecked="{Binding IsFd}" Margin="8,0" />
                                    <CheckBox Content="RTR" IsChecked="{Binding IsRtr}" Margin="8,0"
                                              IsEnabled="{Binding IsFd, Converter={StaticResource InverseBool}}" />
                                    <CheckBox Content="BRS" IsChecked="{Binding IsBitRateSwitch}" Margin="8,0" />
                                    <CheckBox Content="ESI" IsChecked="{Binding IsErrorStateIndicator}" Margin="8,0" />
                                </StackPanel>
                                <StackPanel Orientation="Horizontal" Margin="0,4,0,0">
                                    <TextBlock Text="数据 (hex):" Width="80" />
                                    <TextBox MinWidth="240" Text="{Binding DataHex, UpdateSourceTrigger=PropertyChanged}" />
                                </StackPanel>
                            </StackPanel>
                            <!-- DBC -->
                            <StackPanel Visibility="{Binding IsDbc, Converter={StaticResource BoolToVisibility}}">
                                <ComboBox Width="240" HorizontalAlignment="Left"
                                          ItemsSource="{Binding DataContext.AvailableDbcMessages, RelativeSource={RelativeSource AncestorType=UserControl}}"
                                          DisplayMemberPath="Name"
                                          SelectedValuePath="Name"
                                          SelectedValue="{Binding DbcMessageName, Mode=TwoWay}" />
                                <DataGrid ItemsSource="{Binding SignalValues}" AutoGenerateColumns="False"
                                          CanUserAddRows="True" CanUserDeleteRows="True" MaxHeight="180" Margin="0,4,0,0">
                                    <DataGrid.Columns>
                                        <DataGridTextColumn Header="信号" Binding="{Binding DisplayName}" Width="*" IsReadOnly="True" />
                                        <DataGridTextColumn Header="类型" Binding="{Binding ValueType}" Width="70" IsReadOnly="True" />
                                        <DataGridTextColumn Header="物理值" Binding="{Binding Value}" Width="100" />
                                    </DataGrid.Columns>
                                </DataGrid>
                            </StackPanel>
                            <!-- J1939 -->
                            <StackPanel Visibility="{Binding IsJ1939, Converter={StaticResource BoolToVisibility}}">
                                <StackPanel Orientation="Horizontal">
                                    <TextBlock Text="PGN" /><TextBox Width="80" Text="{Binding PgnHex}" />
                                    <TextBlock Text="优先级" Margin="8,0,4,0" /><TextBox Width="40" Text="{Binding Priority}" />
                                    <TextBlock Text="SA" Margin="8,0,4,0" /><TextBox Width="60" Text="{Binding SourceAddressHex}" />
                                    <TextBlock Text="DA" Margin="8,0,4,0" /><TextBox Width="60" Text="{Binding DestinationAddressHex}" />
                                    <TextBlock Text="模式" Margin="8,0,4,0" />
                                    <ComboBox Width="100" SelectedIndex="{Binding TpMode, Converter={StaticResource TpModeToIndex}}">
                                        <ComboBoxItem Content="单帧" /><ComboBoxItem Content="BAM" /><ComboBoxItem Content="RTS-CTS" />
                                    </ComboBox>
                                </StackPanel>
                                <StackPanel Orientation="Horizontal" Margin="0,4,0,0">
                                    <TextBlock Text="载荷 (hex)" /><TextBox MinWidth="320" Text="{Binding PayloadHex}" />
                                </StackPanel>
                            </StackPanel>
                        </StackPanel>
                    </Border>
                </DataTemplate>
            </DataGrid.RowDetailsTemplate>
        </DataGrid>

        <controls:EmptyStatePanel Grid.Row="2" Title="发送列表是空的"
                                  Description="点上面的「+ 行」添加一帧。">
            <controls:EmptyStatePanel.Style>
                <Style TargetType="controls:EmptyStatePanel">
                    <Setter Property="Visibility" Value="Collapsed" />
                    <Style.Triggers>
                        <DataTrigger Binding="{Binding Rows.Count}" Value="0">
                            <Setter Property="Visibility" Value="Visible" />
                        </DataTrigger>
                    </Style.Triggers>
                </Style>
            </controls:EmptyStatePanel.Style>
        </controls:EmptyStatePanel>

        <StackPanel Grid.Row="3" Orientation="Horizontal" Margin="0,8,0,0">
            <Button Content="发送选中" Command="{Binding SendSelectedCommand}" />
            <Button Content="发送全部" Command="{Binding SendAllCommand}" Margin="8,0,0,0" />
            <Button Content="开始周期" Command="{Binding StartCyclicCommand}" Margin="16,0,0,0" />
            <Button Content="停止周期" Command="{Binding StopCyclicCommand}" Margin="8,0,0,0" />
            <Button Content="开始选中周期" Command="{Binding StartSelectedCyclicCommand}" Margin="16,0,0,0" />
            <Button Content="停止选中周期" Command="{Binding StopSelectedCyclicCommand}" Margin="8,0,0,0" />
        </StackPanel>
        <TextBlock Grid.Row="4" Text="{Binding Status}" Margin="0,6,0,0"
                   Foreground="{StaticResource TextSecondary}" />
    </Grid>
</UserControl>
```

需要新增 3 个 converter 或改为 ViewModel 布尔属性：`RunModeToBool`、`UIntToHex`、`TpModeToIndex`、`BoolToVisibility`（后者可能已有）。实现时优先在 VM 上暴露 `IsConcurrent` / `IdHex` / `TpModeIndex` 等属性，避免新建 converter；XAML 守卫测试只断言绑定路径与关键字，不要求具体 converter 名。

`TransmitView.xaml.cs`：

```csharp
namespace PeakCan.Host.App.Views;

public partial class TransmitView : System.Windows.Controls.UserControl
{
    public TransmitView() => InitializeComponent();
}
```

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TransmitViewTests"`
Expected: 3 passed。另跑 `dotnet build src/PeakCan.Host.App/PeakCan.Host.App.csproj` 确认 XAML 编译。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/Views/TransmitView.xaml src/PeakCan.Host.App/Views/TransmitView.xaml.cs tests/PeakCan.Host.App.Tests/Views/TransmitViewTests.cs
git commit -m "feat(transmit): add unified transmit view"
```

---

### Task 7: 目录、壳、DI 与测量生命周期

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewCatalog.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewSwitchFlow.cs`
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder/AppServicesFlow.cs`
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder/ViewModelsBatch1Flow.cs`
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder/ViewModelsBatch2Flow.cs`
- Modify: `src/PeakCan.Host.App/Services/Measurement/MeasurementParticipantFactory.cs`
- Test: `tests/PeakCan.Host.App.Tests/Composition/TransmitWiringTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Measurement/MeasurementParticipantFactoryTests.cs`（改）

**Interfaces:**
- Consumes: `TransmitViewModel`、`TransmitView`、`TransmitExecutor`、`TransmitLibrary`
- Produces: `shell.Transmit`、`send.transmit` 参与者

- [ ] **Step 1: 写失败测试**

```csharp
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using PeakCan.Host.App.Composition;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.ViewModels;
using Xunit;

namespace PeakCan.Host.App.Tests.Composition;

public sealed class TransmitWiringTests
{
    [Fact]
    public void Transmit_Vm_And_Executor_Are_Singletons()
    {
        using var host = AppHostBuilder.BuildForTests();
        var sp = host.Services;
        sp.GetRequiredService<TransmitViewModel>().Should().BeSameAs(sp.GetRequiredService<TransmitViewModel>());
        sp.GetRequiredService<PeakCan.Host.App.Services.Transmit.TransmitExecutor>()
          .Should().BeSameAs(sp.GetRequiredService<PeakCan.Host.App.Services.Transmit.TransmitExecutor>());
    }

    [Fact]
    public void Measurement_Participants_Contain_Single_Transmit_Participant()
    {
        using var host = AppHostBuilder.BuildForTests();
        var coordinator = host.Services.GetRequiredService<GlobalMeasurementCoordinator>();
        coordinator.Participants.Select(p => p.Id)
            .Should().Contain("send.transmit")
            .And.NotContain("send.multiframe");
    }
}
```

`AppHostBuilder.BuildForTests` 若不存在，使用现有 `AppHostBuilderTests` 的构造方式（按仓库实际 helper 调整）。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TransmitWiringTests"`
Expected: 编译失败或断言失败。

- [ ] **Step 3: 写实现**

1. `WorkspaceViewCatalog.cs`：`send` 注册改为 `new TransmitView { DataContext = shell.Transmit }` + `shell.Transmit`；删除 `multiframe` 注册块（原 `MenuOrder: 76`）。
2. `AppShellViewModel`：
   - 构造参数 `SendViewModel sendViewModel, MultiFrameSendViewModel multiFrameSendViewModel` → `TransmitViewModel transmit`;
   - 字段 `_sendViewModel` → `_transmit`；
   - 属性 `public SendViewModel SendViewModel => _sendViewModel;` → `public TransmitViewModel Transmit => _transmit;`
   - `RightTabs` 第一项改为 `new TabSpec("发送", () => new TransmitView { DataContext = _transmit }, viewTypeId: "send")`；
   - 删除 `_sendViewModel.MultiFrameOpenRequested += OnMultiFrameOpenRequested;`。
3. `ViewSwitchFlow.cs`：删除 `OpenMultiFrame()` 与 `OnMultiFrameOpenRequested`。
4. DI：
   - `ViewModelsBatch1Flow`：删除 `SequenceSendService`、`SequenceLibrary`、`MultiFrameSendViewModel` 注册；新增 `TransmitLibrary`、`TransmitExecutor`、`TransmitViewModel` 注册（单例），`TransmitViewModel` 加 `AddHostedService(sp => sp.GetRequiredService<TransmitViewModel>())`；`TransmitViewModel` 需要在 `StopAsync` 中调用 `StopAllAndWaitAsync`（把类改为 `IHostedService`，`StartAsync` 返回完成，`StopAsync` 调 `StopAllAndWaitAsync(ct)`）。
   - `ViewModelsBatch2Flow`：删除 `J1939CyclicSendService`、`J1939SendViewModel`、`SendViewModel` 注册及 `IHostedService` 注册；删除 `ICyclicSendService` 注册；保留 `SendFrameLibrary` 注册直到 Task 10 删除（迁移器不用 DI）。
   - `AppServicesFlow`：删除 `CyclicSendService`、`ICyclicSendService`、`CyclicDbcSendService` 注册（若仍被 Task 10 前引用，先保留并在 Task 10 删）；`MeasurementParticipantDependencies` 改为 `(…, TransmitViewModel Transmit, …)`，构造实参改为 `sp.GetRequiredService<TransmitViewModel>()`。
5. `MeasurementParticipantFactory`：删除四项，新增：

```csharp
new MeasurementParticipant(
    "send.transmit", "发送", stopOrder: 1,
    isActive: () => d.Transmit.IsBusy,
    stop: ct => d.Transmit.StopAllAndWaitAsync(ct),
    stateSource: d.Transmit,
    activePropertyNames: [nameof(TransmitViewModel.IsRunning), nameof(TransmitViewModel.IsCyclicRunning)],
    recheckActiveAfterStop: true),
```

`MeasurementParticipant` 构造是否接受 `recheckActiveAfterStop` 与 `stop: Func<CancellationToken, Task>` 以现有签名为准（`script` 参与者已用这两个形状，照抄）。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TransmitWiringTests|FullyQualifiedName~MeasurementParticipantFactoryTests"`
Expected: 全部通过。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewCatalog.cs src/PeakCan.Host.App/ViewModels/AppShellViewModel.cs src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewSwitchFlow.cs src/PeakCan.Host.App/Composition src/PeakCan.Host.App/Services/Measurement tests/PeakCan.Host.App.Tests/Composition/TransmitWiringTests.cs tests/PeakCan.Host.App.Tests/Services/Measurement
git commit -m "feat(transmit): wire unified view into catalog, shell, DI and measurement"
```

---

### Task 8: 旧工作区规范化与旧布局导入

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceDocumentNormalizer.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceStore.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Layout/LegacyWorkspaceImporter.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceDocumentNormalizerTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/LegacyWorkspaceImporterTests.cs`（改/加）

**Interfaces:**
- Consumes: `WorkspaceDocument`、`WorkspaceViewEntry`、`WorkspaceDockTree`、`WorkspaceFloatingWindow`
- Produces: `static WorkspaceDocument NormalizeRetiredViewIds(WorkspaceDocument document)`

- [ ] **Step 1: 写失败测试**

```csharp
using FluentAssertions;
using PeakCan.Host.App.Workspace.Layout;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceDocumentNormalizerTests
{
    [Fact]
    public void Normalizer_Merges_Multiframe_Into_Existing_Send()
    {
        var document = TestDocuments.WithViews(
            ("send", "send"),
            ("multiframe", "multiframe"));
        var normalized = WorkspaceDocumentNormalizer.NormalizeRetiredViewIds(document);

        normalized.Views.Should().ContainSingle();
        normalized.Views[0].TypeId.Should().Be("send");
        normalized.Views[0].InstanceId.Should().Be("send");
    }

    [Fact]
    public void Normalizer_Rewrites_Dock_Tree_And_Active_Instance()
    {
        var document = TestDocuments.WithDockLeaf("multiframe", "multiframe");
        var normalized = WorkspaceDocumentNormalizer.NormalizeRetiredViewIds(document);

        normalized.DockTree.Root!.ToJsonString().Should().NotContain("multiframe");
        normalized.DockTree.ActiveViewInstanceId.Should().Be("send");
    }

    [Fact]
    public void Normalizer_Rewrites_Floating_Windows()
    {
        var document = TestDocuments.WithFloatingLeaf("multiframe");
        var normalized = WorkspaceDocumentNormalizer.NormalizeRetiredViewIds(document);

        normalized.DockTree.FloatingWindows.Single().Layout.ToJsonString()
            .Should().Contain("\"send\"").And.NotContain("multiframe");
    }
}
```

`TestDocuments` 用 `WorkspaceDocumentJson.Parse` 从最小 JSON 构造（现有测试里有类似 helper，直接复用）。JSON 片段以现有 `WorkspaceFileOffscreenTests` 的最小文档为模板。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceDocumentNormalizerTests"`
Expected: 编译失败。

- [ ] **Step 3: 写实现**

```csharp
using System.Text.Json.Nodes;

namespace PeakCan.Host.App.Workspace.Layout;

/// <summary>把已退役的视图 id 规范化到现行目录；在 validator 之前执行。</summary>
public static class WorkspaceDocumentNormalizer
{
    private const string Retired = "multiframe";
    private const string Replacement = "send";

    public static WorkspaceDocument NormalizeRetiredViewIds(WorkspaceDocument document)
    {
        var views = new List<WorkspaceViewEntry>();
        var hasSend = document.Views.Any(v => v.TypeId == Replacement);
        foreach (var view in document.Views)
        {
            if (view.TypeId != Retired && view.TypeId != Replacement)
            {
                views.Add(view);
                continue;
            }

            if (view.TypeId == Retired && hasSend) continue; // 已有 send，丢弃旧条目
            views.Add(view with
            {
                TypeId = Replacement,
                InstanceId = Replacement,
                Raw = Rewrite(view.Raw, Retired, Replacement),
            });
        }

        var root = Rewrite(document.DockTree.Root, Retired, Replacement);
        var floating = document.DockTree.FloatingWindows
            .Select(w => w with { Layout = (JsonObject)Rewrite(w.Layout, Retired, Replacement)!, Raw = Rewrite(w.Raw, Retired, Replacement) })
            .ToList();
        var active = document.DockTree.ActiveViewInstanceId == Retired
            ? Replacement
            : document.DockTree.ActiveViewInstanceId;

        return document with
        {
            Views = views,
            DockTree = document.DockTree with
            {
                Root = root,
                FloatingWindows = floating,
                ActiveViewInstanceId = active,
                Raw = Rewrite(document.DockTree.Raw, Retired, Replacement),
            },
        };
    }

    private static T? Rewrite<T>(T? node, string from, string to) where T : JsonNode
        => node is null ? null : (T)RewriteNode(node, from, to);

    private static JsonNode RewriteNode(JsonNode node, string from, string to)
    {
        switch (node)
        {
            case JsonObject obj:
                var copy = new JsonObject();
                foreach (var (key, value) in obj)
                {
                    copy[key] = value is null ? null : RewriteNode(value, from, to);
                }
                foreach (var key in new[] { "type", "instance", "id", "viewTypeId", "viewInstanceId" })
                {
                    if (copy.TryGetPropertyValue(key, out var value)
                        && value is JsonValue jsonValue
                        && jsonValue.TryGetValue<string>(out var text)
                        && text == from)
                    {
                        copy[key] = to;
                    }
                }
                return copy;
            case JsonArray array:
                var result = new JsonArray();
                foreach (var item in array)
                    result.Add(item is null ? null : RewriteNode(item, from, to));
                return result;
            default:
                return node.DeepClone();
        }
    }
}
```

`WorkspaceStore.Load`：在 `WorkspaceDocumentValidator.Validate(...)` 之前解析 JSON 为文档并规范化。实现方式：

```csharp
var validation = WorkspaceDocumentValidator.Validate(file.Json, path, Registry);
if (validation.Document is { } doc)
{
    var normalized = WorkspaceDocumentNormalizer.NormalizeRetiredViewIds(doc);
    validation = WorkspaceDocumentValidator.Validate(
        WorkspaceDocumentJson.Write(normalized).ToJsonString(), path, Registry);
}
```

若 `WorkspaceDocumentJson.Write` 不接受规范化后的 dock raw，改用 `Validate` 的文档重载（按仓库实际 API 调整；测试要覆盖“旧文档经 Load 后可加载且只含 send”）。

`LegacyWorkspaceImporter`：
- `WindowStateFloatingViews` 中删除 `("MultiFrame", "multiframe")`，改为不生成浮动窗口；
- 在导入结果构造前调用规范化（对 `dockLayout` / `instanceTypes` 中的 `multiframe` → `send`）；
- 若文档已有 `send`，合并为一处（可复用 `WorkspaceDocumentNormalizer`）。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceDocumentNormalizerTests|FullyQualifiedName~LegacyWorkspaceImporterTests|FullyQualifiedName~WorkspaceFileOffscreenTests"`
Expected: 全部通过（Offscreen 夹具中的 multiframe 用例按新行为改写）。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/Workspace/Layout/WorkspaceDocumentNormalizer.cs src/PeakCan.Host.App/Workspace/Layout/WorkspaceStore.cs src/PeakCan.Host.App/Workspace/Layout/LegacyWorkspaceImporter.cs tests/PeakCan.Host.App.Tests/Workspace
git commit -m "feat(workspace): normalize retired multiframe view id before validation"
```

---

### Task 9: 入口基线与菜单 spec 计数

**Files:**
- Modify: `docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json`
- Modify: `tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs`
- Modify: `tests/PeakCan.Host.App.Tests/Workspace/ViewRegistryTests.cs`
- Modify: `docs/superpowers/specs/2026-12-06-menu-bar-information-architecture-design.md`（已在讨论阶段改过，若仍有 22 残留则同步）

**Interfaces:**
- Consumes: 目录最终 21 项、`view:multiframe` 退役
- Produces: 基线 `cmd:OpenMultiFrame` / `window:MultiFrame` 的 `newLocation` 改为 `view:send`；`view:multiframe` 记录改为迁移到 `view:send`

- [ ] **Step 1: 写失败测试**

在 `ViewRegistryTests` 中：

```csharp
[Fact]
public void Catalog_Contains_Send_But_Not_Multiframe()
{
    var registry = WorkspaceViewRegistry.CreateProduction(shell);
    registry.All.Select(v => v.ViewTypeId).Should().Contain("send");
    registry.All.Select(v => v.ViewTypeId).Should().NotContain("multiframe");
    registry.All.Should().HaveCount(21);
}
```

在 `EntryBaselineReconciliationTests` 中把 `migratedViewIds` 与 expected view ids 更新为 21 项且不含 multiframe；新增：

```csharp
[Fact]
public void Retired_Multiframe_Entries_Point_To_Send()
{
    var entries = LoadEntryMap();
    entries.Single(e => e.OldEntryId == "cmd:OpenMultiFrame")
        .NewLocation.Should().Be("view:send");
    entries.Single(e => e.OldEntryId == "window:MultiFrame")
        .NewLocation.Should().Be("view:send");
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ViewRegistryTests|FullyQualifiedName~EntryBaselineReconciliationTests"`
Expected: 计数/断言失败。

- [ ] **Step 3: 改数据与测试**

`entry-map.json`：

```json
{
  "oldEntryId": "cmd:OpenMultiFrame",
  "sourceEvidence": "AppShell.xaml（旧菜单项已删除）",
  "entryKind": "menu",
  "newLocation": "view:send",
  "ownerSpec": "total",
  "verification": "ViewRegistryTests.Catalog_Contains_Send_But_Not_Multiframe",
  "currentLocation": "view:send",
  "migrationStatus": "migrated",
  "sourceRetired": true
}
```

```json
{
  "oldEntryId": "window:MultiFrame",
  "sourceEvidence": "ViewSwitchFlow.cs（旧窗口入口已删除）",
  "entryKind": "window",
  "newLocation": "view:send",
  "ownerSpec": "total",
  "verification": "ViewRegistryTests.Catalog_Contains_Send_But_Not_Multiframe",
  "currentLocation": "view:send",
  "migrationStatus": "migrated",
  "sourceRetired": true
}
```

新增 `view:multiframe` 迁移记录（按现有 `view:` 条目形状）：

```json
{
  "oldEntryId": "view:multiframe",
  "sourceEvidence": "WorkspaceViewCatalog.cs（注册已删除）",
  "entryKind": "view",
  "newLocation": "view:send",
  "ownerSpec": "total",
  "verification": "WorkspaceDocumentNormalizerTests",
  "currentLocation": "view:send",
  "migrationStatus": "migrated",
  "sourceRetired": true
}
```

测试计数：生产目录 22 → 21；`migratedViewIds` 去 multiframe；`Every_Catalog_View_Appears_In_Exactly_One_Generated_Menu_Group` 仍应通过（目录驱动）。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ViewRegistryTests|FullyQualifiedName~EntryBaselineReconciliationTests|FullyQualifiedName~ViewMenuGroupTests"`
Expected: 全部通过。

- [ ] **Step 5: 提交**

```bash
git add docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs tests/PeakCan.Host.App.Tests/Workspace/ViewRegistryTests.cs
git commit -m "test(entry): retire multiframe baseline entries to send"
```

---

### Task 10: 删除旧实现、改写受影响测试、定向回归

**Files:**
- Delete: `src/PeakCan.Host.App/Views/SendView.xaml(.cs)`
- Delete: `src/PeakCan.Host.App/Views/MultiFrameSendView.xaml(.cs)`
- Delete: `src/PeakCan.Host.App/Windows/MultiFrameSendWindow.xaml(.cs)`
- Delete: `src/PeakCan.Host.App/ViewModels/SendViewModel.cs` + `ViewModels/SendViewModel/`
- Delete: `src/PeakCan.Host.App/ViewModels/MultiFrameSendViewModel.cs` + `ViewModels/MultiFrameSendViewModel/`
- Delete: `src/PeakCan.Host.App/ViewModels/DbcSendViewModel.cs` + `ViewModels/DbcSendViewModel/`
- Delete: `src/PeakCan.Host.App/ViewModels/J1939SendViewModel.cs`
- Delete: `src/PeakCan.Host.App/Services/CyclicSendService.cs`、`ICyclicSendService.cs`、`CyclicDbcSendService.cs`、`ICyclicDbcSendService.cs`、`Services/J1939/J1939CyclicSendService.cs`
- Delete: `src/PeakCan.Host.App/Services/SendFrameLibrary.cs`、`Services/SendFrameLibrary/`、`Services/Sequence/`
- Delete: `src/PeakCan.Host.App/Models/MultiFrameSequenceRow.cs`
- Delete tests: `SendViewModelTests`、`MultiFrameSendViewModelTests`、`DbcSendViewModel*Tests`、`J1939SendViewModelTests`、`SendFrameLibraryTests`、`CyclicSendServiceRaceTests`、`CyclicDbcSendServiceTests`、`SendViewTests`、`MultiFrameSendWindowReopenRegressionTests`
- Modify tests: `EmptyStateCoverageTests`、`NoRawColorGuardTests`、`AppShellDockShellTests`、`WorkspaceDockLayoutBuilderTests`、`WorkspaceFileOffscreenTests`、`AppShellViewModelTests`、`AppShellLayoutPersistenceTests`、`AppHostBuilderTests`
- Test: 定向回归集合

**Interfaces:**
- Consumes: Task 1-9 的全部产物
- Produces: 编译干净、定向测试全绿

- [ ] **Step 1: 删除旧实现**

按上面的 Delete 清单删除文件。`DbcSignalValue` 已在 Task 1 移出，删 `MultiFrameSequenceRow.cs` 不再影响该类型。

- [ ] **Step 2: 改写引用断言（编译驱动）**

Run: `dotnet build tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj`
Expected: 编译错误列表。按错误逐项替换：
- `AppHostBuilderTests` 的 `SendViewModel` 同实例断言 → `TransmitViewModel`；
- `AppShellViewModelTests.NewVm` 构造参数 → `TransmitViewModel` + `TransmitLibrary` + `TransmitExecutor`；
- `AppShellDockShellTests` 的 multiframe 浮动用例 → 删除；保留 send 停靠用例；
- `WorkspaceDockLayoutBuilderTests` 注册列表 22 → 21，去掉 multiframe；
- `WorkspaceFileOffscreenTests` 的 multiframe 浮动夹具 → 改用 `bench` 或删除该用例；
- `EmptyStateCoverageTests` 的 SendView 空态 → `TransmitView` 的「发送列表是空的」；
- `NoRawColorGuardTests` 的文件清单 `SendView.xaml` / `MultiFrameSendWindow.xaml` → `TransmitView.xaml`。

- [ ] **Step 3: 跑定向回归**

Run:

```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Transmit|FullyQualifiedName~ViewRegistryTests|FullyQualifiedName~EntryBaselineReconciliationTests|FullyQualifiedName~WorkspaceDocumentNormalizerTests|FullyQualifiedName~LegacyWorkspaceImporterTests|FullyQualifiedName~AppHostBuilderTests|FullyQualifiedName~MeasurementParticipantFactoryTests|FullyQualifiedName~AppShellDockShellTests|FullyQualifiedName~EmptyStateCoverageTests|FullyQualifiedName~NoRawColorGuardTests"
```

Expected: 全部通过。若出现旧测试仍引用已删类型，回到 Step 2 继续改。

- [ ] **Step 4: 复跑一次新功能测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TransmitRowTests|FullyQualifiedName~TransmitLibraryTests|FullyQualifiedName~TransmitExecutorOneShotTests|FullyQualifiedName~TransmitExecutorCyclicTests|FullyQualifiedName~TransmitViewModelTests|FullyQualifiedName~TransmitViewTests|FullyQualifiedName~TransmitWiringTests"`
Expected: 全部通过。

- [ ] **Step 5: 提交**

```bash
git add -A
git commit -m "refactor(transmit): retire send and multi-frame views and services"
```

---

## 计划自检

- **Spec 覆盖**：§4 行模型/校验/通道 → Task 1/3；§5 执行器 → Task 3/4；§6 视图 → Task 6；§7 库 → Task 2；§8 入口/布局/测量 → Task 7/8；§10 测试与基线 → Task 9/10。§3 非目标在 Task 3/7 显式保留（TP 无限流、不改 TP 通道）。
- **占位符**：无 TBD；少数“按仓库实际 ctor 参数修正”的说明只出现在测试辅助与 XAML converter 处，已给出替代做法。
- **类型一致性**：`TransmitRow` / `TransmitRowKind` / `TransmitRunMode` / `SavedTransmitConfig` / `TransmitExecutor` / `TransmitViewModel` 在各任务间签名一致。
- **Review Focus**：五项均有对应测试（Task 2/3/4/8）。
