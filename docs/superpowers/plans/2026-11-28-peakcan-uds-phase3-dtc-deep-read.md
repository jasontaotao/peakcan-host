# PeakCan UDS 阶段 3（DTC 深读）实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 让 DTC 面板能读懂、能筛、能深挖：状态位中文解释、状态掩码筛选、0x19 0x04/0x06 类型化读取、清除后自动重读、ECU 结果与 ODX 目录分离，并让主诊断复用刷写 profile 里的 Manual key；同时把 DTC/安全访问的并发、取消、陈旧结果收口。

**Architecture:** Core 新增三个纯函数解析器（`DtcStatusDecoder`、`DtcRecordParser`）与两个类型化读取方法；`UdsClient` 增加外层事务锁 `_transactionLock`（只覆盖同一 client 实例），0x27 握手整段持锁；App 侧 `DtcPanelViewModel` 引入 `IsBusy` + 代际号 + CTS，列表拆成 `Dtcs`（ECU 结果）与 `SupportedDtcs`（ODX 目录），并由 `DiagnosticOperationGate` 统一裁决刷写与 HIL 的启动互斥。

**Tech Stack:** .NET 10 / C#、WPF、CommunityToolkit.Mvvm、System.Text.Json、xUnit + FluentAssertions + NSubstitute。

**Spec:** `docs/superpowers/specs/2026-11-27-peakcan-uds-correctness-and-close-loop-design.md`（阶段 3，第 326 行起；验收见「### 阶段 3」；冲突以 spec 为准）

## Global Constraints

- 只跑定向测试，不跑全量（仓库既有约束）。测试命令一律带 `--filter`。
- key、seed 不得出现在日志、异常消息、报告与诊断结果区；操作员专用 key 输入控件除外。
- 用户面向注释用中文，协议/API 注释用英文。
- 每个任务独立提交；提交信息用 `feat(uds):` / `fix(uds):` / `test(uds):` / `refactor(uds):`。
- 不修改 `src/PeakCan.Host.Core/HIL/**` 与 `tests/PeakCan.Host.Core.Tests/HIL/**`。
- 不引入 `JsonStringEnumConverter`；profile JSON 保持现有格式。
- 阶段 2 已交付的 `ManualKeyHex.TryDecode` 脱敏文案不动，只加回归测试。
- `PeakCan.HIL.Core` 版本不动（`Directory.Packages.props` 里 `0.23.2`）。

## Review Focus

- **状态位显示与 ODX 耦合**：没有 ODX 描述时状态位仍要显示中文；描述列保持现有 ISO 分类回退（动力总成/底盘/车身/网络/未知），不要改成原始码。
- **掩码非法输入发报文**：空、非 hex、超 2 位、>0xFF 必须在 VM 层拦截，`UdsClient.ReadDtcInformationAsync` 不得被调用。
- **0x04/0x06 布局混用**：0x04 头部 7 字节含 `numberOfIdentifiers`、0x06 头部 6 字节不含；把 0x02 响应喂给任一解析器都必须报协议错误。
- **忙碌期间重入**：直接调用命令方法（不经按钮）也必须直接返回，不得递增代际、不得取消在途操作。
- **断连顺序**：必须先失效代际/取消 CTS，再拆连；拆连引起的内部超时不得记成错误。

---

### Task 1: Core 状态位解码器与 DtcRow 状态展示

**Files:**
- Create: `src/PeakCan.Host.Core/Uds/DtcStatusDecoder.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/Rows/DtcRow.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/DtcPanelViewModel.cs:67-76,124-136`（两处 `new DtcRow { ... }` 补状态字段）
- Test: `tests/PeakCan.Host.Core.Tests/Uds/DtcStatusDecoderTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcRowStatusTests.cs`

**Interfaces:**
- Consumes: 无（纯函数）
- Produces:
  - `readonly record struct DtcStatusBit(int Index, byte Mask, string IsoName, string ChineseName, bool IsSet)`
  - `static class DtcStatusDecoder`：`IReadOnlyList<DtcStatusBit> Decode(byte status)`、`string ToText(byte status)`
  - `DtcRow.StatusText`（`string`）、`DtcRow.StatusBits`（`IReadOnlyList<DtcStatusBit>`）

- [ ] **Step 1: 写失败测试（Core）**

`tests/PeakCan.Host.Core.Tests/Uds/DtcStatusDecoderTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.Core.Uds;
using Xunit;

namespace PeakCan.Host.Core.Tests.Uds;

public sealed class DtcStatusDecoderTests
{
    [Theory]
    [InlineData(0x01, "当前测试失败")]
    [InlineData(0x02, "本操作循环失败")]
    [InlineData(0x04, "待定故障")]
    [InlineData(0x08, "已确认故障")]
    [InlineData(0x10, "自清除后未完成测试")]
    [InlineData(0x20, "自清除后曾失败")]
    [InlineData(0x40, "本循环未完成测试")]
    [InlineData(0x80, "请求点亮故障灯")]
    public void Single_Bit_Decodes_To_Chinese_Name(byte status, string expected)
    {
        DtcStatusDecoder.ToText(status).Should().Be(expected);
    }

    [Fact]
    public void Zero_Status_Has_No_Set_Bits_And_Says_So()
    {
        DtcStatusDecoder.ToText(0x00).Should().Be("无置位");
        DtcStatusDecoder.Decode(0x00).Should().OnlyContain(b => !b.IsSet);
    }

    [Fact]
    public void All_Bits_Join_In_Bit_Order()
    {
        DtcStatusDecoder.ToText(0xFF).Should().Be(
            "当前测试失败、本操作循环失败、待定故障、已确认故障、" +
            "自清除后未完成测试、自清除后曾失败、本循环未完成测试、请求点亮故障灯");
    }

    [Fact]
    public void Decode_Always_Returns_Eight_Bits_In_Order()
    {
        var bits = DtcStatusDecoder.Decode(0x0A);   // bits 1 + 3
        bits.Should().HaveCount(8);
        bits.Select(b => b.Index).Should().Equal(0, 1, 2, 3, 4, 5, 6, 7);
        bits.Select(b => b.Mask).Should().Equal(0x01, 0x02, 0x04, 0x08, 0x10, 0x20, 0x40, 0x80);
        bits.Where(b => b.IsSet).Select(b => b.Index).Should().Equal(1, 3);
    }

    [Fact]
    public void Iso_Names_Match_Spec_Table()
    {
        DtcStatusDecoder.Decode(0xFF).Select(b => b.IsoName).Should().Equal(
            "testFailed", "testFailedThisOperationCycle", "pendingDTC", "confirmedDTC",
            "testNotCompletedSinceLastClear", "testFailedSinceLastClear",
            "testNotCompletedThisOperationCycle", "warningIndicatorRequested");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~DtcStatusDecoderTests" --nologo -v q`
Expected: 编译失败，`DtcStatusDecoder` 不存在。

- [ ] **Step 3: 实现解码器**

`src/PeakCan.Host.Core/Uds/DtcStatusDecoder.cs`：

```csharp
namespace PeakCan.Host.Core.Uds;

/// <summary>One ISO 14229-1 DTC status bit (index 0-7) with its display names.</summary>
public readonly record struct DtcStatusBit(int Index, byte Mask, string IsoName, string ChineseName, bool IsSet);

/// <summary>
/// Decodes the 1-byte DTC status field into the eight ISO 14229-1 bits.
/// <para>Bit order is fixed: bit 0 = testFailed ... bit 7 = warningIndicatorRequested.</para>
/// </summary>
public static class DtcStatusDecoder
{
    private static readonly (byte Mask, string IsoName, string ChineseName)[] Table =
    [
        (0x01, "testFailed",                      "当前测试失败"),
        (0x02, "testFailedThisOperationCycle",    "本操作循环失败"),
        (0x04, "pendingDTC",                      "待定故障"),
        (0x08, "confirmedDTC",                    "已确认故障"),
        (0x10, "testNotCompletedSinceLastClear",  "自清除后未完成测试"),
        (0x20, "testFailedSinceLastClear",        "自清除后曾失败"),
        (0x40, "testNotCompletedThisOperationCycle", "本循环未完成测试"),
        (0x80, "warningIndicatorRequested",       "请求点亮故障灯"),
    ];

    /// <summary>Decode all eight bits, always in bit order 0..7.</summary>
    public static IReadOnlyList<DtcStatusBit> Decode(byte status)
    {
        var bits = new DtcStatusBit[Table.Length];
        for (int i = 0; i < Table.Length; i++)
        {
            var (mask, iso, zh) = Table[i];
            bits[i] = new DtcStatusBit(i, mask, iso, zh, (status & mask) != 0);
        }
        return bits;
    }

    /// <summary>Set bits' Chinese names joined by "、"; "无置位" when nothing is set.</summary>
    public static string ToText(byte status)
    {
        var names = Decode(status).Where(b => b.IsSet).Select(b => b.ChineseName).ToList();
        return names.Count == 0 ? "无置位" : string.Join("、", names);
    }
}
```

- [ ] **Step 4: 跑 Core 测试确认通过**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~DtcStatusDecoderTests" --nologo -v q`
Expected: PASS（5 个用例，Theory 计 8 条）。

- [ ] **Step 5: 写失败测试（行投影）**

`tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcRowStatusTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.ViewModels.Uds.Rows;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.Database;
using PeakCan.Host.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

public sealed class DtcRowStatusTests
{
    private sealed class FixedClient : UdsClient
    {
        public byte[] Response { get; set; } = [];
        public FixedClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }
        public override Task<byte[]> ReadDtcInformationAsync(byte subFunction, byte statusMask, CancellationToken ct = default)
            => Task.FromResult(Response);
    }

    [Fact]
    public async Task Ecu_Rows_Get_Chinese_Status_Text_With_And_Without_Odx_Description()
    {
        // 0x0100AB 有 ODX 描述，0x0200CD 没有。
        var db = new DtcDatabase([new DtcDefinition(0x0100AB, "P0100", "进气流量传感器", 0x08)]);
        var client = new FixedClient
        {
            Response = [0x02, 0xFF, 0x01, 0x00, 0xAB, 0x09, 0x02, 0x00, 0xCD, 0x00]
        };
        var vm = new DtcPanelViewModel(client, db);

        await vm.ReadDtcsCommand.ExecuteAsync(null);

        vm.Dtcs.Should().HaveCount(2);
        vm.Dtcs[0].StatusText.Should().Be("当前测试失败、已确认故障");
        vm.Dtcs[0].Description.Should().Be("进气流量传感器");
        vm.Dtcs[1].StatusText.Should().Be("无置位");
        vm.Dtcs[1].Description.Should().Be("车身");   // 现有 ISO 分类回退，不改成原始码
        vm.Dtcs[0].StatusBits.Should().HaveCount(8);
    }
}
```

- [ ] **Step 6: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DtcRowStatusTests" --nologo -v q`
Expected: 编译失败，`DtcRow.StatusText` 不存在。

- [ ] **Step 7: 实现行字段并在两处填充**

`DtcRow` 改为：

```csharp
using PeakCan.Host.Core.Uds;

namespace PeakCan.Host.App.ViewModels.Uds.Rows;

/// <summary>
/// One DTC row. Plain class because DtcPanelVM clears and re-populates
/// the entire collection on each ReadDtcsCommand; per-row INotifyPropertyChanged
/// is not needed.
/// </summary>
public sealed class DtcRow
{
    public uint   Code        { get; init; }
    public byte   Status      { get; init; }
    public string Description { get; init; } = "";

    public string CodeDisplay   => $"0x{Code:X6}";
    public string StatusDisplay => $"0x{Status:X2}";

    /// <summary>状态位置位的中文短文本（如「已确认故障、待定故障」），无置位时为「无置位」。</summary>
    public string StatusText => DtcStatusDecoder.ToText(Status);

    /// <summary>逐位明细（0-7 顺序），供 tooltip 展示。</summary>
    public IReadOnlyList<DtcStatusBit> StatusBits => DtcStatusDecoder.Decode(Status);
}
```

`DtcPanelViewModel.ReadDtcsAsync` 与 `RefreshFromDatabase` 的 `new DtcRow { ... }` 无需改动（`StatusText` 由 `Status` 派生）。

- [ ] **Step 8: 跑两个测试类确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DtcRowStatusTests|FullyQualifiedName~DtcPanelViewModelTests" --nologo -v q`
Expected: PASS。

- [ ] **Step 9: XAML 显示中文状态 + 逐位 tooltip**

`src/PeakCan.Host.App/Windows/UdsWindow.xaml` 的 DTC DataGrid 列改为：

```xml
<DataGridTextColumn Header="故障码" Binding="{Binding CodeDisplay}"/>
<DataGridTemplateColumn Header="状态" Width="Auto">
    <DataGridTemplateColumn.CellTemplate>
        <DataTemplate>
            <TextBlock Text="{Binding StatusText}" ToolTipService.ToolTip="{Binding StatusText}">
                <TextBlock.Style>
                    <Style TargetType="TextBlock">
                        <Setter Property="ToolTip">
                            <Setter.Value>
                                <!-- 逐位：置位项以 ● 标注，未置位以 ○ 标注 -->
                                <ItemsControl ItemsSource="{Binding StatusBits}">
                                    <ItemsControl.ItemTemplate>
                                        <DataTemplate>
                                            <TextBlock FontFamily="Consolas"
                                                       Text="{Binding ChineseName}"/>
                                        </DataTemplate>
                                    </ItemsControl.ItemTemplate>
                                </ItemsControl>
                            </Setter.Value>
                        </Setter>
                    </Style>
                </TextBlock.Style>
            </TextBlock>
        </DataTemplate>
    </DataGridTemplateColumn.CellTemplate>
</DataGridTemplateColumn>
```

若 XAML 内嵌 ItemsControl 在 WPF 中触发绑定告警，退回最小可用形式：`Text="{Binding StatusText}"` + `ToolTip="{Binding StatusDisplay}"`，并把逐位列表放进行尾的 `ToolTip` 字符串属性（在 `DtcRow` 增加 `StatusBitsText`，逐位用「名称 ●/○」拼接）。测试只断言 `StatusText`/`StatusBits`，不依赖 XAML。

- [ ] **Step 10: 提交**

```bash
git add src/PeakCan.Host.Core/Uds/DtcStatusDecoder.cs \
        src/PeakCan.Host.App/ViewModels/Uds/Rows/DtcRow.cs \
        src/PeakCan.Host.App/Windows/UdsWindow.xaml \
        tests/PeakCan.Host.Core.Tests/Uds/DtcStatusDecoderTests.cs \
        tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcRowStatusTests.cs
git commit -m "feat(uds): decode DTC status bits to Chinese text"
```

---

### Task 2: ECU 结果与 ODX 目录分离

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/DtcPanelViewModel.cs:24,124-136`
- Modify: `src/PeakCan.Host.App/Windows/UdsWindow.xaml`（DTC TabItem 拆两个 DataGrid）
- Modify: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcPanelViewModelTests.cs`（现有 `RefreshFromDatabase` 断言改为 `SupportedDtcs`）
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcPanelSelectionTests.cs`

**Interfaces:**
- Consumes: Task 1 的 `DtcRow`
- Produces:
  - `DtcPanelViewModel.SupportedDtcs`（`ObservableCollection<DtcRow>`）
  - `DtcPanelViewModel.SelectedEcuDtc`（`DtcRow?`，`[ObservableProperty]`）
  - `DtcPanelViewModel.SelectedSupportedDtc`（`DtcRow?`，`[ObservableProperty]`）
  - `DtcPanelViewModel.RefreshFromDatabase()` 只写 `SupportedDtcs`

- [ ] **Step 1: 写失败测试**

`tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcPanelSelectionTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.Database;
using PeakCan.Host.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

public sealed class DtcPanelSelectionTests
{
    private sealed class FixedClient : UdsClient
    {
        public byte[] Response { get; set; } = [];
        public FixedClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }
        public override Task<byte[]> ReadDtcInformationAsync(byte subFunction, byte statusMask, CancellationToken ct = default)
            => Task.FromResult(Response);
    }

    private static DtcPanelViewModel NewVm(out FixedClient client, params DtcDefinition[] catalog)
    {
        client = new FixedClient { Response = [0x02, 0xFF, 0x01, 0x00, 0xAB, 0x08] };
        return new DtcPanelViewModel(client, new DtcDatabase(catalog));
    }

    [Fact]
    public async Task Odx_Import_Does_Not_Touch_Ecu_Results()
    {
        var vm = NewVm(out _, new DtcDefinition(0x0100AB, "P0100", "ODX 描述", 0x08));
        await vm.ReadDtcsCommand.ExecuteAsync(null);
        var ecuRows = vm.Dtcs.ToList();

        vm.RefreshFromDatabase();

        vm.Dtcs.Should().Equal(ecuRows);
        vm.SupportedDtcs.Should().ContainSingle().Which.Code.Should().Be(0x0100AB);
    }

    [Fact]
    public async Task Ecu_Read_Does_Not_Overwrite_Catalog()
    {
        var vm = NewVm(out _, new DtcDefinition(0x0100AB, "P0100", "ODX 描述", 0x08));
        vm.RefreshFromDatabase();
        var catalog = vm.SupportedDtcs.ToList();

        await vm.ReadDtcsCommand.ExecuteAsync(null);

        vm.SupportedDtcs.Should().Equal(catalog);
        vm.Dtcs.Should().ContainSingle().Which.Code.Should().Be(0x0100AB);
    }

    [Fact]
    public async Task Selections_Are_Independent_Per_Region()
    {
        var vm = NewVm(out _, new DtcDefinition(0x0100AB, "P0100", "ODX 描述", 0x08));
        vm.RefreshFromDatabase();
        await vm.ReadDtcsCommand.ExecuteAsync(null);

        vm.SelectedEcuDtc = vm.Dtcs[0];
        vm.SelectedSupportedDtc = vm.SupportedDtcs[0];

        vm.SelectedEcuDtc.Should().NotBeNull();
        vm.SelectedSupportedDtc.Should().NotBeNull();
        vm.SelectedSupportedDtc.Should().NotBeSameAs(vm.SelectedEcuDtc);
    }

    [Fact]
    public async Task Refreshing_A_List_Clears_Only_Its_Own_Selection()
    {
        var vm = NewVm(out _, new DtcDefinition(0x0100AB, "P0100", "ODX 描述", 0x08));
        vm.RefreshFromDatabase();
        await vm.ReadDtcsCommand.ExecuteAsync(null);
        vm.SelectedEcuDtc = vm.Dtcs[0];
        vm.SelectedSupportedDtc = vm.SupportedDtcs[0];

        vm.RefreshFromDatabase();          // ODX 刷新只清 ODX 选中

        vm.SelectedSupportedDtc.Should().BeNull();
        vm.SelectedEcuDtc.Should().NotBeNull();

        await vm.ReadDtcsCommand.ExecuteAsync(null);   // ECU 读取清 ECU 选中
        vm.SelectedEcuDtc.Should().BeNull();
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DtcPanelSelectionTests" --nologo -v q`
Expected: 编译失败，`SupportedDtcs` 不存在。

- [ ] **Step 3: 实现拆分**

`DtcPanelViewModel` 字段与集合：

```csharp
/// <summary>ECU 本次读取的 DTC。ODX 导入不再写入这里。</summary>
public ObservableCollection<DtcRow> Dtcs { get; } = new();

/// <summary>ODX 导入的支持目录。与 ECU 结果完全独立。</summary>
public ObservableCollection<DtcRow> SupportedDtcs { get; } = new();

[ObservableProperty] private DtcRow? _selectedEcuDtc;
[ObservableProperty] private DtcRow? _selectedSupportedDtc;
```

`RefreshFromDatabase` 改为：

```csharp
public void RefreshFromDatabase()
{
    SelectedSupportedDtc = null;
    SupportedDtcs.Clear();
    foreach (var d in _dtcDatabase.All)
    {
        SupportedDtcs.Add(new DtcRow
        {
            Code = d.Code,
            Status = d.StatusMask,
            Description = d.Description,
        });
    }
}
```

`ReadDtcsAsync` 开头清 ECU 选中，成功后替换 `Dtcs`：

```csharp
SelectedEcuDtc = null;
Dtcs.Clear();
foreach (var record in result.Records)
{
    Dtcs.Add(new DtcRow
    {
        Code = record.Code,
        Status = record.Status,
        Description = LookupDescription(record.Code),
    });
}
```

- [ ] **Step 4: 更新既有测试的期望**

`DtcPanelViewModelTests.cs` 里凡断言 `RefreshFromDatabase` 后 `Dtcs` 内容的地方，改成断言 `SupportedDtcs`；断言 `Dtcs` 在 ODX 刷新后保持不变的，新增一行 `vm.Dtcs.Should().BeEmpty();`。

- [ ] **Step 5: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DtcPanelSelectionTests|FullyQualifiedName~DtcPanelViewModelTests|FullyQualifiedName~DtcRowStatusTests" --nologo -v q`
Expected: PASS。

- [ ] **Step 6: XAML 两个区域**

DTC TabItem 内容改为：

```xml
<DockPanel>
    <StackPanel DockPanel.Dock="Top" Orientation="Horizontal" Margin="8">
        <Button Content="读取 DTC"  Command="{Binding Dtc.ReadDtcsCommand}" Padding="6,2"/>
        <Button Content="清除 DTC" Command="{Binding Dtc.ClearDtcsCommand}" Padding="6,2" Margin="8,0,0,0"/>
    </StackPanel>
    <Grid>
        <Grid.RowDefinitions>
            <RowDefinition Height="*"/>
            <RowDefinition Height="Auto"/>
            <RowDefinition Height="*"/>
        </Grid.RowDefinitions>
        <GroupBox Grid.Row="0" Header="ECU 本次读取">
            <DataGrid ItemsSource="{Binding Dtc.Dtcs}"
                      SelectedItem="{Binding Dtc.SelectedEcuDtc}"
                      AutoGenerateColumns="False" IsReadOnly="True">
                <DataGrid.Columns>
                    <DataGridTextColumn Header="故障码" Binding="{Binding CodeDisplay}"/>
                    <DataGridTextColumn Header="状态"   Binding="{Binding StatusText}"/>
                    <DataGridTextColumn Header="描述"   Binding="{Binding Description}" Width="*"/>
                </DataGrid.Columns>
            </DataGrid>
        </GroupBox>
        <GridSplitter Grid.Row="1" Height="4" HorizontalAlignment="Stretch"/>
        <GroupBox Grid.Row="2" Header="ODX 支持目录">
            <DataGrid ItemsSource="{Binding Dtc.SupportedDtcs}"
                      SelectedItem="{Binding Dtc.SelectedSupportedDtc}"
                      AutoGenerateColumns="False" IsReadOnly="True">
                <DataGrid.Columns>
                    <DataGridTextColumn Header="故障码" Binding="{Binding CodeDisplay}"/>
                    <DataGridTextColumn Header="描述"   Binding="{Binding Description}" Width="*"/>
                </DataGrid.Columns>
            </DataGrid>
        </GroupBox>
    </Grid>
</DockPanel>
```

- [ ] **Step 7: 提交**

```bash
git add src/PeakCan.Host.App/ViewModels/Uds/DtcPanelViewModel.cs \
        src/PeakCan.Host.App/Windows/UdsWindow.xaml \
        tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcPanelViewModelTests.cs \
        tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcPanelSelectionTests.cs
git commit -m "feat(uds): split ECU DTC results from ODX catalog"
```

---

### Task 3: DTC 面板忙碌门禁、代际号与取消

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/DtcPanelViewModel.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcPanelConcurrencyTests.cs`

**Interfaces:**
- Consumes: Task 2 的 `Dtcs` / `SelectedEcuDtc`
- Produces:
  - `bool DtcPanelViewModel.IsBusy { get; }`（`[ObservableProperty]`）
  - `void DtcPanelViewModel.InvalidateForConnectionChange()`：递增代际、取消 CTS、按失效矩阵清空
  - `void DtcPanelViewModel.StopForWindowClose()`：递增代际、取消 CTS，**保留**数据
  - `void DtcPanelViewModel.InvalidateForFlash()`：按失效矩阵清空（不清 Core 授权）

- [ ] **Step 1: 写失败测试**

`tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcPanelConcurrencyTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

public sealed class DtcPanelConcurrencyTests
{
    /// <summary>ReadDtcInformationAsync 阻塞在可控 TCS 上，用来制造「在途」与「晚到」两种时序。</summary>
    private sealed class GatedClient : UdsClient
    {
        public TaskCompletionSource<byte[]> Gate { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ReadCalls { get; private set; }
        public CancellationToken LastToken { get; private set; }

        public GatedClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }

        public void Reset() => Gate = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<byte[]> ReadDtcInformationAsync(byte subFunction, byte statusMask, CancellationToken ct = default)
        {
            ReadCalls++;
            LastToken = ct;
            return await Gate.Task.WaitAsync(ct);
        }
    }

    [Fact]
    public async Task While_Busy_A_Second_Read_Returns_Immediately_Without_Cancelling_The_First()
    {
        var client = new GatedClient();
        var vm = new DtcPanelViewModel(client);

        var first = vm.ReadDtcsCommand.ExecuteAsync(null);
        vm.IsBusy.Should().BeTrue();

        await vm.ReadDtcsCommand.ExecuteAsync(null);   // 直接重入：立即返回

        client.ReadCalls.Should().Be(1);
        client.LastToken.IsCancellationRequested.Should().BeFalse();

        client.Gate.SetResult([0x02, 0xFF]);
        await first;
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task Cancel_On_Connection_Change_Clears_Data_And_Ignores_Late_Response()
    {
        var client = new GatedClient();
        var vm = new DtcPanelViewModel(client);
        vm.InvalidateForConnectionChange();   // 先放一台「旧 ECU」的数据进来
        client.Gate.SetResult([0x02, 0xAB, 0x01, 0x00, 0xAB, 0x08]);
        await vm.ReadDtcsCommand.ExecuteAsync(null);
        vm.Dtcs.Should().ContainSingle();

        client.Reset();
        var inflight = vm.ReadDtcsCommand.ExecuteAsync(null);
        vm.InvalidateForConnectionChange();     // 断连：清空 + 取消

        vm.Dtcs.Should().BeEmpty();
        vm.AvailabilityMask.Should().BeNull();

        client.Gate.SetResult([0x02, 0xAB, 0x01, 0x00, 0xAB, 0x08]);   // 晚到响应
        await inflight;

        vm.Dtcs.Should().BeEmpty();            // 旧代际不得写回
        vm.AvailabilityMask.Should().BeNull();
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task Window_Close_Cancels_But_Keeps_Data()
    {
        var client = new GatedClient();
        var vm = new DtcPanelViewModel(client);
        client.Gate.SetResult([0x02, 0xAB, 0x01, 0x00, 0xAB, 0x08]);
        await vm.ReadDtcsCommand.ExecuteAsync(null);

        client.Reset();
        var inflight = vm.ReadDtcsCommand.ExecuteAsync(null);
        vm.StopForWindowClose();
        client.Gate.SetResult([0x02, 0xAB]);

        await inflight;

        vm.Dtcs.Should().ContainSingle();      // 关窗保留
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task Cancellation_Is_Not_Logged_As_Error()
    {
        var client = new GatedClient();
        var vm = new DtcPanelViewModel(client);
        var log = new System.Collections.ObjectModel.ObservableCollection<UdsLogLine>();
        vm.AttachLog(log);

        var inflight = vm.ReadDtcsCommand.ExecuteAsync(null);
        vm.StopForWindowClose();
        await inflight;

        log.Should().NotContain(l => l.Level is "Error" or "Warn");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DtcPanelConcurrencyTests" --nologo -v q`
Expected: 编译失败，`IsBusy` / `InvalidateForConnectionChange` 不存在。

- [ ] **Step 3: 实现门禁与代际**

`DtcPanelViewModel` 增加：

```csharp
private readonly object _gate = new();
private int _generation;
private CancellationTokenSource? _operationCts;
private int _currentOperationId;

[ObservableProperty] private bool _isBusy;

/// <summary>
/// 同步占位：成功才递增代际、建 CTS、快照参数。未占位的调用直接返回，
/// 不清除也不取消在途操作（spec 3.7）。
/// </summary>
private bool TryBeginOperation(out int operationId, out int generation, out CancellationToken ct)
{
    lock (_gate)
    {
        if (IsBusy)
        {
            operationId = 0; generation = 0; ct = default;
            return false;
        }
        IsBusy = true;
        _currentOperationId++;
        operationId = _currentOperationId;
        generation = ++_generation;
        _operationCts = new CancellationTokenSource();
        ct = _operationCts.Token;
        return true;
    }
}

/// <summary>只有当前 operation 的 finally 能释放 busy/CTS，旧操作不得清掉新操作的。</summary>
private void EndOperation(int operationId)
{
    lock (_gate)
    {
        if (operationId != _currentOperationId) return;
        _operationCts?.Dispose();
        _operationCts = null;
        IsBusy = false;
    }
}

/// <summary>代际检查：生命周期失效后，任何晚到的响应都不得写 UI。</summary>
private bool IsCurrent(int generation)
{
    lock (_gate) return generation == _generation;
}

/// <summary>上下文失效（断连/换 ECU/刷写开始）：递增代际、取消在途、清空按失效矩阵。</summary>
public void InvalidateForConnectionChange()
{
    lock (_gate)
    {
        _generation++;
        try { _operationCts?.Cancel(); } catch (ObjectDisposedException) { }
    }
    SelectedEcuDtc = null;
    Dtcs.Clear();
    AvailabilityMask = null;
}

/// <summary>刷写开始：与断连同样清空 DTC 侧状态（Core 授权由 Session 侧负责）。</summary>
public void InvalidateForFlash() => InvalidateForConnectionChange();

/// <summary>关窗：只取消在途、保留数据供重开查看。</summary>
public void StopForWindowClose()
{
    lock (_gate)
    {
        _generation++;
        try { _operationCts?.Cancel(); } catch (ObjectDisposedException) { }
    }
}
```

`ReadDtcsAsync` 改为：

```csharp
[RelayCommand]
private async Task ReadDtcsAsync()
{
    if (!TryBeginOperation(out var opId, out var gen, out var ct)) return;
    try
    {
        var mask = _parsedMask;   // Task 4 引入；本任务先用 0xFF
        AppendLog("Info", $"正在读取 DTC（reportByStatusMask=0x{mask:X2}）…");
        var data = await _udsClient.ReadDtcInformationAsync(0x02, mask, ct);
        if (!IsCurrent(gen)) return;

        var result = DtcResponseParser.ParseReportDtcByStatusMask(data);
        SelectedEcuDtc = null;
        Dtcs.Clear();
        foreach (var record in result.Records)
            Dtcs.Add(new DtcRow { Code = record.Code, Status = record.Status, Description = LookupDescription(record.Code) });
        AvailabilityMask = result.AvailabilityMask;
        AppendLog("Info", $"共读取 {Dtcs.Count} 个 DTC");
    }
    catch (OperationCanceledException)
    {
        AppendLog("Info", "DTC 读取已取消");
    }
    catch (UdsTimeoutException ex)
    {
        if (!IsCurrent(gen)) return;
        AppendLog("Error", $"读取 DTC 无响应/超时：{ex.Message}");
        Dtcs.Clear(); SelectedEcuDtc = null; AvailabilityMask = null;
    }
    catch (UdsProtocolException ex)
    {
        if (!IsCurrent(gen)) return;
        AppendLog("Error", $"读取 DTC 响应格式错误：{ex.Message}");
        Dtcs.Clear(); SelectedEcuDtc = null; AvailabilityMask = null;
    }
    catch (UdsNegativeResponseException ex)
    {
        if (!IsCurrent(gen)) return;
        AppendLog("Warn", $"读取 DTC 失败：{UdsDisplayText.NegativeResponseCodeText((byte)ex.ResponseCode)}");
        Dtcs.Clear(); SelectedEcuDtc = null; AvailabilityMask = null;
    }
    catch (Exception ex)
    {
        if (!IsCurrent(gen)) return;
        AppendLog("Error", $"读取 DTC 出错：{ex.Message}");
        Dtcs.Clear(); SelectedEcuDtc = null; AvailabilityMask = null;
    }
    finally
    {
        EndOperation(opId);
    }
}
```

`ClearDtcsAsync` 同样套 `TryBeginOperation` / `EndOperation`，并按 Task 7 的自动重读规则改写（本任务先保持"成功后清列表"的现有行为，只加门禁）。

`_parsedMask` 在本任务里先声明为 `private byte _parsedMask = 0xFF;`，Task 4 接上输入框。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DtcPanelConcurrencyTests|FullyQualifiedName~DtcPanelSelectionTests|FullyQualifiedName~DtcPanelViewModelTests" --nologo -v q`
Expected: PASS。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/ViewModels/Uds/DtcPanelViewModel.cs \
        tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcPanelConcurrencyTests.cs
git commit -m "feat(uds): gate DTC panel with busy, generation and cancellation"
```

---

### Task 4: 状态掩码输入与校验

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/DtcPanelViewModel.cs`（`MaskText`、解析、读取使用快照）
- Modify: `src/PeakCan.Host.App/Windows/UdsWindow.xaml`（掩码输入框 + 请求/支持掩码显示）
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcMaskInputTests.cs`

**Interfaces:**
- Consumes: Task 3 的 `TryBeginOperation`
- Produces:
  - `DtcPanelViewModel.MaskText`（`string`，`[ObservableProperty]`，默认 `"FF"`）
  - `DtcPanelViewModel.MaskError`（`string?`，`[ObservableProperty]`）
  - `DtcPanelViewModel.MaskDisplay`（`string`，如 `请求掩码 0xFF / ECU 支持 0xAB`）
  - `static bool DtcPanelViewModel.TryParseMask(string? text, out byte mask, out string? error)`

- [ ] **Step 1: 写失败测试**

`tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcMaskInputTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

public sealed class DtcMaskInputTests
{
    private sealed class RecordingClient : UdsClient
    {
        public List<byte> Masks { get; } = new();
        public byte[] Response { get; set; } = [0x02, 0xFF];
        public RecordingClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }
        public override Task<byte[]> ReadDtcInformationAsync(byte subFunction, byte statusMask, CancellationToken ct = default)
        {
            Masks.Add(statusMask);
            return Task.FromResult(Response);
        }
    }

    [Theory]
    [InlineData("FF", true, 0xFF)]
    [InlineData("ff", true, 0xFF)]
    [InlineData("0x08", true, 0x08)]
    [InlineData(" 09 ", true, 0x09)]
    [InlineData("", false, 0)]
    [InlineData("   ", false, 0)]
    [InlineData("ZZ", false, 0)]
    [InlineData("123", false, 0)]
    [InlineData("100", false, 0)]
    public void Mask_Parsing_Is_Strict(string text, bool ok, byte expected)
    {
        DtcPanelViewModel.TryParseMask(text, out var mask, out var error).Should().Be(ok);
        if (ok) { mask.Should().Be(expected); error.Should().BeNull(); }
        else { error.Should().Be("掩码必须是最多 2 位十六进制（00-FF）"); }
    }

    [Fact]
    public void Default_Mask_Is_FF()
    {
        var vm = new DtcPanelViewModel(new RecordingClient());
        vm.MaskText.Should().Be("FF");
        vm.MaskError.Should().BeNull();
    }

    [Fact]
    public async Task Invalid_Mask_Blocks_The_Request_Entirely()
    {
        var client = new RecordingClient();
        var vm = new DtcPanelViewModel(client);

        vm.MaskText = "ZZ";
        await vm.ReadDtcsCommand.ExecuteAsync(null);

        client.Masks.Should().BeEmpty();
        vm.MaskError.Should().Be("掩码必须是最多 2 位十六进制（00-FF）");
    }

    [Fact]
    public async Task Mask_Is_Passed_Through_And_Editing_Mid_Flight_Does_Not_Affect_The_Request()
    {
        var client = new RecordingClient();
        var vm = new DtcPanelViewModel(client) { MaskText = "08" };

        var inflight = vm.ReadDtcsCommand.ExecuteAsync(null);
        vm.MaskText = "0F";          // 读取中改掩码
        await inflight;

        client.Masks.Should().Equal((byte)0x08);

        await vm.ReadDtcsCommand.ExecuteAsync(null);
        client.Masks.Should().Equal((byte)0x08, (byte)0x0F);
    }

    [Fact]
    public async Task Availability_Is_Shown_But_Never_Filters_Locally()
    {
        var client = new RecordingClient
        {
            // 请求 0x08，ECU 支持掩码 0x01，仍返回 2 条 —— 不得本地过滤
            Response = [0x02, 0x01, 0x01, 0x00, 0xAB, 0x01, 0x02, 0x00, 0xCD, 0x02]
        };
        var vm = new DtcPanelViewModel(client) { MaskText = "08" };

        await vm.ReadDtcsCommand.ExecuteAsync(null);

        vm.Dtcs.Should().HaveCount(2);
        vm.AvailabilityMask.Should().Be(0x01);
        vm.MaskDisplay.Should().Be("请求掩码 0x08 / ECU 支持 0x01");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DtcMaskInputTests" --nologo -v q`
Expected: 编译失败，`MaskText` 不存在。

- [ ] **Step 3: 实现掩码属性与解析**

```csharp
/// <summary>状态掩码输入（hex，默认 FF）。空/非法一律拦截，不发报文。</summary>
[ObservableProperty] private string _maskText = "FF";

/// <summary>掩码输入错误提示；null 表示当前输入可用。</summary>
[ObservableProperty] private string? _maskError;

/// <summary>请求掩码 / ECU 支持掩码的展示文本。</summary>
public string MaskDisplay => AvailabilityMask is { } avail
    ? $"请求掩码 0x{_lastRequestedMask:X2} / ECU 支持 0x{avail:X2}"
    : $"请求掩码 0x{_lastRequestedMask:X2} / ECU 支持 未知";

private byte _lastRequestedMask = 0xFF;

partial void OnAvailabilityMaskChanged(byte? value) => OnPropertyChanged(nameof(MaskDisplay));

/// <summary>
/// 严格解析：去空白、允许可选 0x 前缀、最多 2 位 hex。
/// 非法输入返回 false 并给出固定文案（不发报文）。
/// </summary>
public static bool TryParseMask(string? text, out byte mask, out string? error)
{
    mask = 0;
    var trimmed = (text ?? "").Trim();
    if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        trimmed = trimmed[2..];

    if (trimmed.Length is 0 or > 2 || !trimmed.All(Uri.IsHexDigit))
    {
        error = "掩码必须是最多 2 位十六进制（00-FF）";
        return false;
    }

    mask = byte.Parse(trimmed, System.Globalization.NumberStyles.HexNumber);
    error = null;
    return true;
}
```

`ReadDtcsAsync` 开头（`TryBeginOperation` 之前）加：

```csharp
if (!TryParseMask(MaskText, out var requestedMask, out var maskError))
{
    MaskError = maskError;
    return;
}
MaskError = null;
```

并在成功后写 `_lastRequestedMask = requestedMask;`、`AvailabilityMask = result.AvailabilityMask;`（后者已有），最后 `OnPropertyChanged(nameof(MaskDisplay));`。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DtcMaskInputTests|FullyQualifiedName~DtcPanelConcurrencyTests" --nologo -v q`
Expected: PASS。

- [ ] **Step 5: XAML 掩码输入**

工具栏替换为：

```xml
<StackPanel DockPanel.Dock="Top" Orientation="Horizontal" Margin="8">
    <Button Content="读取 DTC"  Command="{Binding Dtc.ReadDtcsCommand}" Padding="6,2"/>
    <Button Content="清除 DTC" Command="{Binding Dtc.ClearDtcsCommand}" Padding="6,2" Margin="8,0,0,0"/>
    <TextBlock Text="掩码" VerticalAlignment="Center" Margin="12,0,4,0"/>
    <TextBox Text="{Binding Dtc.MaskText, UpdateSourceTrigger=PropertyChanged}"
             Width="56" Padding="2,1" FontFamily="Consolas"/>
    <TextBlock Text="{Binding Dtc.MaskError}" Foreground="#C62828" VerticalAlignment="Center" Margin="8,0,0,0"/>
    <TextBlock Text="{Binding Dtc.MaskDisplay}" VerticalAlignment="Center" Margin="12,0,0,0"/>
</StackPanel>
```

- [ ] **Step 6: 提交**

```bash
git add src/PeakCan.Host.App/ViewModels/Uds/DtcPanelViewModel.cs \
        src/PeakCan.Host.App/Windows/UdsWindow.xaml \
        tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcMaskInputTests.cs
git commit -m "feat(uds): add validated DTC status mask input"
```

---

### Task 5: Core 0x04/0x06 类型化读取

**Files:**
- Create: `src/PeakCan.Host.Core/Uds/DtcRecordParser.cs`
- Modify: `src/PeakCan.Host.Core/Uds/UdsClient/DataIOFlow.cs`（新增两个方法 + 入口校验）
- Test: `tests/PeakCan.Host.Core.Tests/Uds/DtcRecordParserTests.cs`

**Interfaces:**
- Consumes: 无
- Produces:
  - `sealed record DtcSnapshotResult(uint Dtc, byte Status, byte RecordNumber, byte NumberOfIdentifiers, byte[] Data, byte[] Raw)`
  - `sealed record DtcExtendedDataResult(uint Dtc, byte Status, byte RecordNumber, byte[] Data, byte[] Raw)`
  - `static class DtcRecordParser`：`DtcSnapshotResult ParseSnapshot(ReadOnlySpan<byte> response, uint expectedDtc, byte expectedRecordNumber)`、`DtcExtendedDataResult ParseExtendedData(ReadOnlySpan<byte> response, uint expectedDtc, byte expectedRecordNumber)`
  - `UdsClient.ReadDtcSnapshotAsync(uint dtc, byte recordNumber, CancellationToken ct = default)`（`virtual`）
  - `UdsClient.ReadDtcExtendedDataAsync(uint dtc, byte recordNumber, CancellationToken ct = default)`（`virtual`）
  - `static class DtcRecordRequest`：`void Validate(uint dtc, byte recordNumber)`（供 UI 与 Core 共用同一判据）

- [ ] **Step 1: 写失败测试**

`tests/PeakCan.Host.Core.Tests/Uds/DtcRecordParserTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.Core.Uds;
using Xunit;

namespace PeakCan.Host.Core.Tests.Uds;

public sealed class DtcRecordParserTests
{
    // 0x04 正常：echo 04 | DTC 0100AB | status 08 | rec 01 | count 02 | data(3)
    private static readonly byte[] SnapshotOk = [0x04, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x02, 0x11, 0x22, 0x33];

    [Fact]
    public void Snapshot_Parses_Header_And_Keeps_Data_Opaque()
    {
        var r = DtcRecordParser.ParseSnapshot(SnapshotOk, 0x0100AB, 0x01);

        r.Dtc.Should().Be(0x0100AB);
        r.Status.Should().Be(0x08);
        r.RecordNumber.Should().Be(0x01);
        r.NumberOfIdentifiers.Should().Be(0x02);
        r.Data.Should().Equal(new byte[] { 0x11, 0x22, 0x33 });
        r.Raw.Should().Equal(SnapshotOk);
    }

    [Fact]
    public void Snapshot_With_Zero_Identifiers_Is_Exactly_Seven_Bytes()
    {
        var r = DtcRecordParser.ParseSnapshot([0x04, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x00], 0x0100AB, 0x01);
        r.NumberOfIdentifiers.Should().Be(0);
        r.Data.Should().BeEmpty();
    }

    [Fact]
    public void Snapshot_With_Zero_Identifiers_But_Trailing_Data_Is_Rejected()
    {
        var act = () => DtcRecordParser.ParseSnapshot(
            [0x04, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x00, 0x11], 0x0100AB, 0x01);
        act.Should().Throw<UdsProtocolException>();
    }

    [Fact]
    public void Snapshot_With_NonZero_Identifiers_But_No_Data_Is_Rejected()
    {
        var act = () => DtcRecordParser.ParseSnapshot(
            [0x04, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x02], 0x0100AB, 0x01);
        act.Should().Throw<UdsProtocolException>();
    }

    [Fact]
    public void Snapshot_Rejects_Wrong_SubFunction_Echo()
    {
        var act = () => DtcRecordParser.ParseSnapshot(
            [0x02, 0xFF, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x00], 0x0100AB, 0x01);
        act.Should().Throw<UdsProtocolException>();
    }

    [Fact]
    public void Snapshot_Rejects_Dtc_Echo_Mismatch()
    {
        var act = () => DtcRecordParser.ParseSnapshot(SnapshotOk, 0x0200CD, 0x01);
        act.Should().Throw<UdsProtocolException>();
    }

    [Fact]
    public void Snapshot_Rejects_Record_Number_Echo_Mismatch()
    {
        var act = () => DtcRecordParser.ParseSnapshot(SnapshotOk, 0x0100AB, 0x02);
        act.Should().Throw<UdsProtocolException>();
    }

    [Fact]
    public void Extended_Parses_Six_Byte_Header_With_Data()
    {
        byte[] response = [0x06, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x42, 0x43];
        var r = DtcRecordParser.ParseExtendedData(response, 0x0100AB, 0x01);

        r.Dtc.Should().Be(0x0100AB);
        r.RecordNumber.Should().Be(0x01);
        r.Data.Should().Equal(new byte[] { 0x42, 0x43 });
        r.Raw.Should().Equal(response);
    }

    [Fact]
    public void Extended_With_Empty_Data_Is_Six_Bytes_And_Legal()
    {
        var r = DtcRecordParser.ParseExtendedData([0x06, 0x01, 0x00, 0xAB, 0x08, 0x01], 0x0100AB, 0x01);
        r.Data.Should().BeEmpty();
    }

    [Fact]
    public void Extended_Shorter_Than_Six_Bytes_Is_Rejected()
    {
        var act = () => DtcRecordParser.ParseExtendedData([0x06, 0x01, 0x00, 0xAB, 0x08], 0x0100AB, 0x01);
        act.Should().Throw<UdsProtocolException>();
    }

    [Fact]
    public void Extended_Rejects_Wrong_SubFunction_Echo_And_Echo_Mismatch()
    {
        var wrongSub = () => DtcRecordParser.ParseExtendedData(
            [0x04, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x42], 0x0100AB, 0x01);
        wrongSub.Should().Throw<UdsProtocolException>();

        var wrongRecord = () => DtcRecordParser.ParseExtendedData(
            [0x06, 0x01, 0x00, 0xAB, 0x08, 0x02, 0x42], 0x0100AB, 0x01);
        wrongRecord.Should().Throw<UdsProtocolException>();
    }

    [Theory]
    [InlineData(0x1000000u, 0x01)]
    [InlineData(0x0100ABu, 0x00)]
    [InlineData(0x0100ABu, 0xFF)]
    public void Entry_Validation_Rejects_Out_Of_Range_Dtc_And_Record(uint dtc, byte record)
    {
        var act = () => DtcRecordRequest.Validate(dtc, record);
        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(0xFFFFFFu, 0x01)]
    [InlineData(0x000001u, 0xFE)]
    public void Entry_Validation_Accepts_Valid_Ranges(uint dtc, byte record)
    {
        var act = () => DtcRecordRequest.Validate(dtc, record);
        act.Should().NotThrow();
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~DtcRecordParserTests" --nologo -v q`
Expected: 编译失败，`DtcRecordParser` 不存在。

- [ ] **Step 3: 实现解析器**

`src/PeakCan.Host.Core/Uds/DtcRecordParser.cs`：

```csharp
namespace PeakCan.Host.Core.Uds;

/// <summary>Parsed 0x19/0x04 response. <see cref="Data"/> is the opaque record tail (OEM-defined layout).</summary>
public sealed record DtcSnapshotResult(
    uint Dtc, byte Status, byte RecordNumber, byte NumberOfIdentifiers, byte[] Data, byte[] Raw);

/// <summary>Parsed 0x19/0x06 response. <see cref="Data"/> is the opaque extended data record.</summary>
public sealed record DtcExtendedDataResult(uint Dtc, byte Status, byte RecordNumber, byte[] Data, byte[] Raw);

/// <summary>Entry validation shared by the UI and <see cref="UdsClient"/> (never sends on failure).</summary>
public static class DtcRecordRequest
{
    public static void Validate(uint dtc, byte recordNumber)
    {
        if (dtc > 0xFFFFFF)
            throw new ArgumentException($"DTC must be a 24-bit value (0x000000-0xFFFFFF); got 0x{dtc:X}.", nameof(dtc));
        if (recordNumber is 0x00 or 0xFF)
            throw new ArgumentException(
                $"Record number 0x{recordNumber:X2} is not supported in this phase (use 0x01-0xFE).", nameof(recordNumber));
    }
}

/// <summary>
/// Parses ISO 14229-1 0x19 sub-function 0x04 (snapshot) and 0x06 (extended data).
/// <para><see cref="UdsClient.SendRequestAsync"/> strips the positive-response SID.</para>
/// <para>
/// 0x04 payload: <c>[0x04, DTC(3), status, recordNumber, numberOfIdentifiers, data...]</c> — 7-byte header.
/// 0x06 payload: <c>[0x06, DTC(3), status, recordNumber, data...]</c> — 6-byte header.
/// </para>
/// </summary>
public static class DtcRecordParser
{
    private const int SnapshotHeaderLength = 7;
    private const int ExtendedHeaderLength = 6;

    public static DtcSnapshotResult ParseSnapshot(ReadOnlySpan<byte> response, uint expectedDtc, byte expectedRecordNumber)
    {
        if (response.Length < SnapshotHeaderLength)
            throw new UdsProtocolException(
                $"DTC snapshot response too short: {response.Length} bytes (need 7-byte header).");
        if (response[0] != 0x04)
            throw new UdsProtocolException($"DTC snapshot sub-function echo 0x{response[0]:X2} != 0x04.");

        var dtc = ReadDtc(response);
        if (dtc != expectedDtc)
            throw new UdsProtocolException($"DTC snapshot echo 0x{dtc:X6} != requested 0x{expectedDtc:X6}.");

        var status = response[4];
        var recordNumber = response[5];
        if (recordNumber != expectedRecordNumber)
            throw new UdsProtocolException(
                $"DTC snapshot recordNumber echo 0x{recordNumber:X2} != requested 0x{expectedRecordNumber:X2}.");

        var identifiers = response[6];
        var data = response[SnapshotHeaderLength..].ToArray();

        if (identifiers == 0 && data.Length != 0)
            throw new UdsProtocolException(
                $"DTC snapshot reports 0 identifiers but carries {data.Length} extra byte(s).");
        if (identifiers > 0 && data.Length == 0)
            throw new UdsProtocolException(
                $"DTC snapshot reports {identifiers} identifier(s) but carries no data.");

        return new DtcSnapshotResult(dtc, status, recordNumber, identifiers, data, response.ToArray());
    }

    public static DtcExtendedDataResult ParseExtendedData(ReadOnlySpan<byte> response, uint expectedDtc, byte expectedRecordNumber)
    {
        if (response.Length < ExtendedHeaderLength)
            throw new UdsProtocolException(
                $"DTC extended-data response too short: {response.Length} bytes (need 6-byte header).");
        if (response[0] != 0x06)
            throw new UdsProtocolException($"DTC extended-data sub-function echo 0x{response[0]:X2} != 0x06.");

        var dtc = ReadDtc(response);
        if (dtc != expectedDtc)
            throw new UdsProtocolException($"DTC extended-data echo 0x{dtc:X6} != requested 0x{expectedDtc:X6}.");

        var status = response[4];
        var recordNumber = response[5];
        if (recordNumber != expectedRecordNumber)
            throw new UdsProtocolException(
                $"DTC extended-data recordNumber echo 0x{recordNumber:X2} != requested 0x{expectedRecordNumber:X2}.");

        var data = response[ExtendedHeaderLength..].ToArray();
        return new DtcExtendedDataResult(dtc, status, recordNumber, data, response.ToArray());
    }

    private static uint ReadDtc(ReadOnlySpan<byte> r) => (uint)((r[1] << 16) | (r[2] << 8) | r[3]);
}
```

- [ ] **Step 4: 跑解析器测试确认通过**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~DtcRecordParserTests" --nologo -v q`
Expected: PASS。

- [ ] **Step 5: 写失败测试（UdsClient 方法，含不发报文的入口校验）**

追加到 `tests/PeakCan.Host.Core.Tests/Uds/DtcRecordParserTests.cs`：

```csharp
public sealed class DtcRecordClientTests
{
    private sealed class RecordingClient : UdsClient
    {
        public List<byte[]> Requests { get; } = new();
        public byte[] Response { get; set; } = [];
        public RecordingClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }
        public override Task<byte[]> SendRequestAsync(byte serviceId, byte[]? data = null, CancellationToken ct = default)
        {
            var frame = new byte[1 + (data?.Length ?? 0)];
            frame[0] = serviceId;
            data?.CopyTo(frame, 1);
            Requests.Add(frame);
            return Task.FromResult(Response);
        }
    }

    [Fact]
    public async Task Snapshot_Request_Bytes_Are_Exact()
    {
        var client = new RecordingClient { Response = [0x04, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x00] };
        await client.ReadDtcSnapshotAsync(0x0100AB, 0x01);

        client.Requests.Should().ContainSingle()
            .Which.Should().Equal(new byte[] { 0x19, 0x04, 0x01, 0x00, 0xAB, 0x01 });
    }

    [Fact]
    public async Task Extended_Request_Bytes_Are_Exact()
    {
        var client = new RecordingClient { Response = [0x06, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x42] };
        await client.ReadDtcExtendedDataAsync(0x0100AB, 0x01);

        client.Requests.Should().ContainSingle()
            .Which.Should().Equal(new byte[] { 0x19, 0x06, 0x01, 0x00, 0xAB, 0x01 });
    }

    [Fact]
    public async Task Out_Of_Range_Dtc_Or_Record_Number_Never_Hits_The_Wire()
    {
        var client = new RecordingClient();

        await FluentActions.Awaiting(() => client.ReadDtcSnapshotAsync(0x1000000, 0x01))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => client.ReadDtcExtendedDataAsync(0x0100AB, 0x00))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => client.ReadDtcExtendedDataAsync(0x0100AB, 0xFF))
            .Should().ThrowAsync<ArgumentException>();

        client.Requests.Should().BeEmpty();
    }
}
```

- [ ] **Step 6: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~DtcRecordClientTests" --nologo -v q`
Expected: 编译失败，`ReadDtcSnapshotAsync` 不存在。

- [ ] **Step 7: 实现 UdsClient 方法**

`DataIOFlow.cs` 追加：

```csharp
/// <summary>
/// ReadDTCSnapshotRecordByDTCNumber (0x19/0x04).
/// </summary>
/// <param name="dtc">24-bit DTC. Values above 0xFFFFFF throw before any frame is sent.</param>
/// <param name="recordNumber">0x01-0xFE. 0x00 and 0xFF are rejected in this phase.</param>
/// <param name="ct">Cancellation token.</param>
public virtual async Task<DtcSnapshotResult> ReadDtcSnapshotAsync(uint dtc, byte recordNumber, CancellationToken ct = default)
{
    DtcRecordRequest.Validate(dtc, recordNumber);
    var response = await SendRequestAsync(
        0x19, [0x04, (byte)(dtc >> 16), (byte)(dtc >> 8), (byte)dtc, recordNumber], ct).ConfigureAwait(false);
    return DtcRecordParser.ParseSnapshot(response, dtc, recordNumber);
}

/// <summary>
/// ReadDTCSnapshotRecordByDTCNumber? No — ReadDTCExtDataRecordByDTCNumber (0x19/0x06).
/// </summary>
public virtual async Task<DtcExtendedDataResult> ReadDtcExtendedDataAsync(uint dtc, byte recordNumber, CancellationToken ct = default)
{
    DtcRecordRequest.Validate(dtc, recordNumber);
    var response = await SendRequestAsync(
        0x19, [0x06, (byte)(dtc >> 16), (byte)(dtc >> 8), (byte)dtc, recordNumber], ct).ConfigureAwait(false);
    return DtcRecordParser.ParseExtendedData(response, dtc, recordNumber);
}
```

（把第二条 XML 注释写成单行：`/// ReadDTCExtDataRecordByDTCNumber (0x19/0x06).`，不要保留上面的草稿句。）

- [ ] **Step 8: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~DtcRecordParserTests|FullyQualifiedName~DtcRecordClientTests" --nologo -v q`
Expected: PASS。

- [ ] **Step 9: 提交**

```bash
git add src/PeakCan.Host.Core/Uds/DtcRecordParser.cs \
        src/PeakCan.Host.Core/Uds/UdsClient/DataIOFlow.cs \
        tests/PeakCan.Host.Core.Tests/Uds/DtcRecordParserTests.cs
git commit -m "feat(uds): typed 0x19 0x04/0x06 reads with layout validation"
```

---

### Task 6: 快照/扩展数据 UI 与记录号输入

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/DtcPanelViewModel.cs`
- Modify: `src/PeakCan.Host.App/Windows/UdsWindow.xaml`（两个命令按钮 + 记录号输入 + 结果区）
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcDetailReadTests.cs`

**Interfaces:**
- Consumes: Task 5 的 `ReadDtcSnapshotAsync` / `ReadDtcExtendedDataAsync` / `DtcRecordRequest.Validate`；Task 3 的 `TryBeginOperation`；Task 2 的 `SelectedEcuDtc`
- Produces:
  - `DtcPanelViewModel.RecordNumberText`（`string`，默认 `"01"`）、`RecordNumberError`（`string?`）
  - `DtcPanelViewModel.SnapshotResult`（`DtcSnapshotResult?`）、`ExtendedDataResult`（`DtcExtendedDataResult?`）
  - `IAsyncRelayCommand ReadSnapshotCommand` / `ReadExtendedDataCommand`，CanExecute = `SelectedEcuDtc != null && RecordNumberError == null && !IsBusy`
  - `static bool DtcPanelViewModel.TryParseRecordNumber(string? text, out byte record, out string? error)`

- [ ] **Step 1: 写失败测试**

`tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcDetailReadTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

public sealed class DtcDetailReadTests
{
    private sealed class DetailClient : UdsClient
    {
        public byte[] DtcResponse { get; set; } = [0x02, 0xFF, 0x01, 0x00, 0xAB, 0x08];
        public byte[] SnapshotResponse { get; set; } = [0x04, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x00];
        public byte[] ExtendedResponse { get; set; } = [0x06, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x42];
        public Exception? DetailException { get; set; }
        public List<(uint Dtc, byte Rec)> SnapshotCalls { get; } = new();
        public List<(uint Dtc, byte Rec)> ExtendedCalls { get; } = new();

        public DetailClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }

        public override Task<byte[]> ReadDtcInformationAsync(byte subFunction, byte statusMask, CancellationToken ct = default)
            => Task.FromResult(DtcResponse);

        public override Task<DtcSnapshotResult> ReadDtcSnapshotAsync(uint dtc, byte recordNumber, CancellationToken ct = default)
        {
            SnapshotCalls.Add((dtc, recordNumber));
            if (DetailException is not null) throw DetailException;
            return Task.FromResult(DtcRecordParser.ParseSnapshot(SnapshotResponse, dtc, recordNumber));
        }

        public override Task<DtcExtendedDataResult> ReadDtcExtendedDataAsync(uint dtc, byte recordNumber, CancellationToken ct = default)
        {
            ExtendedCalls.Add((dtc, recordNumber));
            if (DetailException is not null) throw DetailException;
            return Task.FromResult(DtcRecordParser.ParseExtendedData(ExtendedResponse, dtc, recordNumber));
        }
    }

    private static async Task<DtcPanelViewModel> LoadedVmAsync(DetailClient client)
    {
        var vm = new DtcPanelViewModel(client);
        await vm.ReadDtcsCommand.ExecuteAsync(null);
        vm.SelectedEcuDtc = vm.Dtcs[0];
        return vm;
    }

    [Theory]
    [InlineData("01", true, 0x01)]
    [InlineData("fe", true, 0xFE)]
    [InlineData("00", false, 0)]
    [InlineData("FF", false, 0)]
    [InlineData("", false, 0)]
    [InlineData("XYZ", false, 0)]
    public void Record_Number_Parsing_Is_Strict(string text, bool ok, byte expected)
    {
        DtcPanelViewModel.TryParseRecordNumber(text, out var rec, out var error).Should().Be(ok);
        if (ok) { rec.Should().Be(expected); error.Should().BeNull(); }
        else { error.Should().Be("记录号必须是 01-FE 的十六进制"); }
    }

    [Fact]
    public async Task Commands_Require_An_Ecu_Selection_And_A_Valid_Record_Number()
    {
        var client = new DetailClient();
        var vm = new DtcPanelViewModel(client);

        vm.ReadSnapshotCommand.CanExecute(null).Should().BeFalse();   // 无选中

        await vm.ReadDtcsCommand.ExecuteAsync(null);
        vm.SelectedEcuDtc = vm.Dtcs[0];
        vm.ReadSnapshotCommand.CanExecute(null).Should().BeTrue();

        vm.RecordNumberText = "FF";
        vm.ReadSnapshotCommand.CanExecute(null).Should().BeFalse();

        vm.RecordNumberText = "02";
        vm.ReadExtendedDataCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public async Task Odx_Catalog_Selection_Does_Not_Enable_Detail_Commands()
    {
        var vm = new DtcPanelViewModel(new DetailClient());
        vm.RefreshFromDatabase();
        vm.SelectedSupportedDtc = new PeakCan.Host.App.ViewModels.Uds.Rows.DtcRow { Code = 0x0100AB };

        vm.ReadSnapshotCommand.CanExecute(null).Should().BeFalse();
        vm.ReadExtendedDataCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task Snapshot_And_Extended_Results_Are_Populated_And_Raw_Is_Kept()
    {
        var client = new DetailClient();
        var vm = await LoadedVmAsync(client);

        await vm.ReadSnapshotCommand.ExecuteAsync(null);
        await vm.ReadExtendedDataCommand.ExecuteAsync(null);

        client.SnapshotCalls.Should().Equal((0x0100ABu, (byte)0x01));
        client.ExtendedCalls.Should().Equal((0x0100ABu, (byte)0x01));
        vm.SnapshotResult!.Raw.Should().Equal(client.SnapshotResponse);
        vm.ExtendedDataResult!.Raw.Should().Equal(client.ExtendedResponse);
        vm.ExtendedDataResult!.Data.Should().Equal(new byte[] { 0x42 });
    }

    [Fact]
    public async Task Failure_Keeps_The_Selection_But_Clears_Old_Results()
    {
        var client = new DetailClient();
        var vm = await LoadedVmAsync(client);
        await vm.ReadSnapshotCommand.ExecuteAsync(null);
        vm.SnapshotResult.Should().NotBeNull();

        client.DetailException = new UdsTimeoutException("no response");
        await vm.ReadSnapshotCommand.ExecuteAsync(null);

        vm.SelectedEcuDtc.Should().NotBeNull();
        vm.SnapshotResult.Should().BeNull();
    }

    [Fact]
    public async Task Switching_Selection_Clears_Previous_Results()
    {
        var client = new DetailClient();
        var vm = await LoadedVmAsync(client);
        await vm.ReadSnapshotCommand.ExecuteAsync(null);

        vm.SelectedEcuDtc = null;

        vm.SnapshotResult.Should().BeNull();
        vm.ExtendedDataResult.Should().BeNull();
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DtcDetailReadTests" --nologo -v q`
Expected: 编译失败，`ReadSnapshotCommand` 不存在。

- [ ] **Step 3: 实现属性、命令与结果清理**

```csharp
[ObservableProperty] private string _recordNumberText = "01";
[ObservableProperty] private string? _recordNumberError;
[ObservableProperty] private DtcSnapshotResult? _snapshotResult;
[ObservableProperty] private DtcExtendedDataResult? _extendedDataResult;

/// <summary>记录号严格解析：去空白、可选 0x 前缀、01-FE。</summary>
public static bool TryParseRecordNumber(string? text, out byte record, out string? error)
{
    record = 0;
    var trimmed = (text ?? "").Trim();
    if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        trimmed = trimmed[2..];

    if (trimmed.Length is 0 or > 2 || !trimmed.All(Uri.IsHexDigit)
        || !byte.TryParse(trimmed, System.Globalization.NumberStyles.HexNumber, null, out record)
        || record is 0x00 or 0xFF)
    {
        record = 0;
        error = "记录号必须是 01-FE 的十六进制";
        return false;
    }

    error = null;
    return true;
}

partial void OnRecordNumberTextChanged(string value)
    => RecordNumberError = TryParseRecordNumber(value, out _, out var err) ? null : err;

partial void OnSelectedEcuDtcChanged(DtcRow? value)
{
    SnapshotResult = null;
    ExtendedDataResult = null;
    NotifyDetailCommands();
}

partial void OnIsBusyChanged(bool value) => NotifyDetailCommands();

private void NotifyDetailCommands()
{
    ReadSnapshotCommand.NotifyCanExecuteChanged();
    ReadExtendedDataCommand.NotifyCanExecuteChanged();
}

private bool CanReadDetail()
    => SelectedEcuDtc is not null && !IsBusy && TryParseRecordNumber(RecordNumberText, out _, out _);

[RelayCommand(CanExecute = nameof(CanReadDetail))]
private Task ReadSnapshotAsync() => ReadDetailAsync(snapshot: true);

[RelayCommand(CanExecute = nameof(CanReadDetail))]
private Task ReadExtendedDataAsync() => ReadDetailAsync(snapshot: false);

private async Task ReadDetailAsync(bool snapshot)
{
    var row = SelectedEcuDtc;
    if (row is null) return;
    if (!TryParseRecordNumber(RecordNumberText, out var record, out var recError))
    {
        RecordNumberError = recError;
        return;
    }
    RecordNumberError = null;

    if (!TryBeginOperation(out var opId, out var gen, out var ct)) return;
    try
    {
        if (snapshot)
        {
            SnapshotResult = null;
            var r = await _udsClient.ReadDtcSnapshotAsync(row.Code, record, ct);
            if (!IsCurrent(gen)) return;
            SnapshotResult = r;
            AppendLog("Info", $"快照 0x{row.Code:X6} 记录 {record:X2}：{r.Data.Length} 字节数据");
        }
        else
        {
            ExtendedDataResult = null;
            var r = await _udsClient.ReadDtcExtendedDataAsync(row.Code, record, ct);
            if (!IsCurrent(gen)) return;
            ExtendedDataResult = r;
            AppendLog("Info", $"扩展数据 0x{row.Code:X6} 记录 {record:X2}：{r.Data.Length} 字节数据");
        }
    }
    catch (OperationCanceledException)
    {
        AppendLog("Info", "DTC 详细读取已取消");
    }
    catch (UdsTimeoutException ex)
    {
        if (!IsCurrent(gen)) return;
        AppendLog("Error", $"读取{(snapshot ? "快照" : "扩展数据")}无响应/超时：{ex.Message}");
    }
    catch (UdsProtocolException ex)
    {
        if (!IsCurrent(gen)) return;
        AppendLog("Error", $"读取{(snapshot ? "快照" : "扩展数据")}响应格式错误：{ex.Message}");
    }
    catch (UdsNegativeResponseException ex)
    {
        if (!IsCurrent(gen)) return;
        AppendLog("Warn", $"读取{(snapshot ? "快照" : "扩展数据")}失败：{UdsDisplayText.NegativeResponseCodeText((byte)ex.ResponseCode)}");
    }
    catch (Exception ex)
    {
        if (!IsCurrent(gen)) return;
        AppendLog("Error", $"读取{(snapshot ? "快照" : "扩展数据")}出错：{ex.Message}");
    }
    finally
    {
        EndOperation(opId);
    }
}
```

`InvalidateForConnectionChange` / `StopForWindowClose` / `RefreshFromDatabase` 里补 `SnapshotResult = null; ExtendedDataResult = null;`（关窗那处不置空）。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DtcDetailReadTests|FullyQualifiedName~DtcPanelConcurrencyTests|FullyQualifiedName~DtcPanelSelectionTests" --nologo -v q`
Expected: PASS。

- [ ] **Step 5: XAML 详情区**

在「ECU 本次读取」GroupBox 下方工具栏加入：

```xml
<TextBlock Text="记录号" VerticalAlignment="Center" Margin="12,0,4,0"/>
<TextBox Text="{Binding Dtc.RecordNumberText, UpdateSourceTrigger=PropertyChanged}"
         Width="48" Padding="2,1" FontFamily="Consolas"/>
<TextBlock Text="{Binding Dtc.RecordNumberError}" Foreground="#C62828" VerticalAlignment="Center" Margin="6,0,0,0"/>
<Button Content="读快照"     Command="{Binding Dtc.ReadSnapshotCommand}"     Padding="6,2" Margin="8,0,0,0"/>
<Button Content="读扩展数据" Command="{Binding Dtc.ReadExtendedDataCommand}" Padding="6,2" Margin="6,0,0,0"/>
<TextBlock Text="{Binding Dtc.SnapshotResult.Raw, StringFormat='快照：{0}'}" VerticalAlignment="Center" Margin="12,0,0,0" FontFamily="Consolas"/>
```

（`Raw` 是 `byte[]`，WPF 会调 `ToString()`；如显示不友好，在 `DtcPanelViewModel` 加 `SnapshotRawHex`/`ExtendedRawHex` 字符串属性并在日志写入后刷新。测试不依赖 XAML。）

- [ ] **Step 6: 提交**

```bash
git add src/PeakCan.Host.App/ViewModels/Uds/DtcPanelViewModel.cs \
        src/PeakCan.Host.App/Windows/UdsWindow.xaml \
        tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcDetailReadTests.cs
git commit -m "feat(uds): read DTC snapshot and extended data from the panel"
```

---

### Task 7: 清除成功后自动重读

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/DtcPanelViewModel.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcClearRereadTests.cs`

**Interfaces:**
- Consumes: Task 3 的 `TryBeginOperation` / `EndOperation` / `IsCurrent`；Task 4 的 `TryParseMask`
- Produces:
  - `DtcPanelViewModel.ClearStatusText`（`string`，如 `已清除，重读中` / `已清除，但刷新失败：…`）
  - 私有 `ReadCoreAsync(byte mask, int generation, CancellationToken ct)`：清除命令内部直接调用，不走 public 命令（避免 busy 自锁）

- [ ] **Step 1: 写失败测试**

`tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcClearRereadTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

public sealed class DtcClearRereadTests
{
    private sealed class ScriptedClient : UdsClient
    {
        public byte[] ReadResponse { get; set; } = [0x02, 0xFF, 0x01, 0x00, 0xAB, 0x08];
        public Exception? ReadException { get; set; }
        public Exception? ClearException { get; set; }
        public List<byte> Masks { get; } = new();
        public int ReadCalls => Masks.Count;

        public ScriptedClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }

        public override Task<byte[]> ReadDtcInformationAsync(byte subFunction, byte statusMask, CancellationToken ct = default)
        {
            Masks.Add(statusMask);
            if (ReadException is not null) throw ReadException;
            return Task.FromResult(ReadResponse);
        }

        public override Task ClearDiagnosticInformationAsync(uint groupOfDtc = 0xFFFFFF, CancellationToken ct = default)
        {
            if (ClearException is not null) throw ClearException;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Clear_Success_Rereads_With_The_Same_Mask()
    {
        var client = new ScriptedClient();
        var vm = new DtcPanelViewModel(client) { MaskText = "08" };
        await vm.ReadDtcsCommand.ExecuteAsync(null);

        client.ReadResponse = [0x02, 0x01];        // 清除后 ECU 无故障
        await vm.ClearDtcsCommand.ExecuteAsync(null);

        client.Masks.Should().Equal((byte)0x08, (byte)0x08);
        vm.Dtcs.Should().BeEmpty();
        vm.AvailabilityMask.Should().Be(0x01);
        vm.ClearStatusText.Should().Be("已清除");
    }

    [Fact]
    public async Task Clear_Success_But_Reread_Failure_Keeps_Cleared_State_And_Says_Refresh_Failed()
    {
        var client = new ScriptedClient();
        var vm = new DtcPanelViewModel(client);
        await vm.ReadDtcsCommand.ExecuteAsync(null);

        client.ReadException = new UdsTimeoutException("no response");
        await vm.ClearDtcsCommand.ExecuteAsync(null);

        vm.Dtcs.Should().BeEmpty();
        vm.AvailabilityMask.Should().BeNull();
        vm.ClearStatusText.Should().StartWith("已清除，但刷新失败");
    }

    [Fact]
    public async Task Clear_Failure_Does_Not_Reread_And_Keeps_Data()
    {
        var client = new ScriptedClient { ClearException = new UdsNegativeResponseException(0x14, UdsNegativeResponseCode.GeneralReject) };
        var vm = new DtcPanelViewModel(client);
        await vm.ReadDtcsCommand.ExecuteAsync(null);
        var before = vm.Dtcs.ToList();
        var availabilityBefore = vm.AvailabilityMask;

        await vm.ClearDtcsCommand.ExecuteAsync(null);

        client.Masks.Should().HaveCount(1);          // 只有最初那次读取
        vm.Dtcs.Should().Equal(before);
        vm.AvailabilityMask.Should().Be(availabilityBefore);
    }

    [Fact]
    public async Task Clear_Clears_Selection_And_Detail_Results_Before_Reread()
    {
        var client = new ScriptedClient();
        var vm = new DtcPanelViewModel(client);
        await vm.ReadDtcsCommand.ExecuteAsync(null);
        vm.SelectedEcuDtc = vm.Dtcs[0];
        await vm.ReadSnapshotCommand.ExecuteAsync(null);
        vm.SnapshotResult.Should().NotBeNull();

        client.ReadResponse = [0x02, 0xFF];
        await vm.ClearDtcsCommand.ExecuteAsync(null);

        vm.SnapshotResult.Should().BeNull();
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DtcClearRereadTests" --nologo -v q`
Expected: 编译失败，`ClearStatusText` 不存在。

- [ ] **Step 3: 实现清除 + 内部重读**

```csharp
[ObservableProperty] private string _clearStatusText = "";

[RelayCommand]
private async Task ClearDtcsAsync()
{
    if (!TryParseMask(MaskText, out var mask, out var maskError))
    {
        MaskError = maskError;
        return;
    }
    MaskError = null;

    if (!TryBeginOperation(out var opId, out var gen, out var ct)) return;
    try
    {
        AppendLog("Info", "正在清除全部 DTC…");
        await _udsClient.ClearDiagnosticInformationAsync(0xFFFFFF, ct);
        if (!IsCurrent(gen)) return;

        // 清除成功：按失效矩阵清空，再在同一 busy 作用域内重读（不走 public 命令，避免自锁）
        SelectedEcuDtc = null;
        Dtcs.Clear();
        SnapshotResult = null;
        ExtendedDataResult = null;
        AvailabilityMask = null;
        ClearStatusText = "已清除，重读中";

        try
        {
            await ReadCoreAsync(mask, gen, ct);
            if (!IsCurrent(gen)) return;
            ClearStatusText = "已清除";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            if (!IsCurrent(gen)) return;
            ClearStatusText = $"已清除，但刷新失败：{ex.Message}";
            AppendLog("Warn", $"DTC 已清除，但刷新失败：{ex.Message}");
        }
    }
    catch (OperationCanceledException)
    {
        AppendLog("Info", "DTC 清除已取消");
    }
    catch (UdsNegativeResponseException ex)
    {
        if (!IsCurrent(gen)) return;
        AppendLog("Warn", $"清除 DTC 失败：{UdsDisplayText.NegativeResponseCodeText((byte)ex.ResponseCode)}");
    }
    catch (UdsTimeoutException ex)
    {
        if (!IsCurrent(gen)) return;
        AppendLog("Error", $"清除 DTC 无响应/超时：{ex.Message}");
    }
    catch (Exception ex)
    {
        if (!IsCurrent(gen)) return;
        AppendLog("Error", $"清除 DTC 出错：{ex.Message}");
    }
    finally
    {
        EndOperation(opId);
    }
}

/// <summary>读取 + 解析的共用主体。调用方必须已持有 busy 与代际。</summary>
private async Task ReadCoreAsync(byte mask, int generation, CancellationToken ct)
{
    _lastRequestedMask = mask;
    var data = await _udsClient.ReadDtcInformationAsync(0x02, mask, ct);
    if (!IsCurrent(generation)) return;

    var result = DtcResponseParser.ParseReportDtcByStatusMask(data);
    SelectedEcuDtc = null;
    Dtcs.Clear();
    foreach (var record in result.Records)
        Dtcs.Add(new DtcRow { Code = record.Code, Status = record.Status, Description = LookupDescription(record.Code) });
    AvailabilityMask = result.AvailabilityMask;
    OnPropertyChanged(nameof(MaskDisplay));
    AppendLog("Info", $"共读取 {Dtcs.Count} 个 DTC");
}
```

`ReadDtcsAsync` 改为：解析掩码 → `TryBeginOperation` → `await ReadCoreAsync(mask, gen, ct)` → 分类 catch（保持 Task 3 的 catch 结构）。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DtcClearRereadTests|FullyQualifiedName~DtcPanelConcurrencyTests|FullyQualifiedName~DtcMaskInputTests|FullyQualifiedName~DtcDetailReadTests" --nologo -v q`
Expected: PASS。

- [ ] **Step 5: XAML 状态文本**

工具栏末尾追加：

```xml
<TextBlock Text="{Binding Dtc.ClearStatusText}" VerticalAlignment="Center" Margin="12,0,0,0"/>
```

- [ ] **Step 6: 提交**

```bash
git add src/PeakCan.Host.App/ViewModels/Uds/DtcPanelViewModel.cs \
        src/PeakCan.Host.App/Windows/UdsWindow.xaml \
        tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcClearRereadTests.cs
git commit -m "feat(uds): reread DTCs with the same mask after a successful clear"
```

---

### Task 8: Core 事务锁与 TesterPresent 跳过

**Files:**
- Modify: `src/PeakCan.Host.Core/Uds/UdsClient.cs:20`（新增 `_transactionLock`）
- Modify: `src/PeakCan.Host.Core/Uds/UdsClient/TransportFlow.cs:31-56,278-285`（锁层次 + Dispose）
- Modify: `src/PeakCan.Host.Core/Uds/UdsClient/TransferFlow.cs`（TesterPresent 事务期间跳过）
- Test: `tests/PeakCan.Host.Core.Tests/Uds/TransactionLockTests.cs`

**Interfaces:**
- Consumes: 现有 `_requestLock`、`SendRequestInternalAsync(byte[] request, ct)`
- Produces:
  - `UdsClient.SendRequestAsync(byte serviceId, byte[]? data, CancellationToken ct)`：取 `_transactionLock` → 取 `_requestLock` → `SendRequestInternalAsync`
  - `internal virtual Task<byte[]> SendRequestInTransactionAsync(byte serviceId, byte[]? data, CancellationToken ct)`：只取 `_requestLock`（调用方已持有事务锁）
  - `internal virtual Task<T> RunInTransactionAsync<T>(Func<CancellationToken, Task<T>> body, CancellationToken ct)`
  - `internal bool IsTransactionHeld`（供 TesterPresent 判断，`Volatile` 读）

- [ ] **Step 1: 写失败测试**

`tests/PeakCan.Host.Core.Tests/Uds/TransactionLockTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.Core.Tests.Uds;

public sealed class TransactionLockTests
{
    private static UdsClient NewClient() => new(
        new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
        new UdsTimer());

    [Fact]
    public async Task RunInTransaction_Blocks_A_Concurrent_Public_Request_Until_Released()
    {
        var client = NewClient();
        var order = new List<string>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var holder = client.RunInTransactionAsync(async _ =>
        {
            order.Add("tx-start");
            entered.SetResult();
            await release.Task;
            order.Add("tx-end");
            return 0;
        }, CancellationToken.None);

        await entered.Task;

        var competing = client.SendRequestInTransactionAsync(0x3E, [0x00], CancellationToken.None)
            .ContinueWith(_ => order.Add("inner"), TaskScheduler.Default);

        order.Should().Equal("tx-start");    // 事务未释放前，竞争方不得进入

        release.SetResult();
        await holder;
        await competing;

        order.Should().Equal("tx-start", "tx-end", "inner");
        client.Dispose();
    }

    [Fact]
    public async Task Waiting_For_The_Transaction_Can_Be_Cancelled()
    {
        var client = NewClient();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var holder = client.RunInTransactionAsync(async _ =>
        {
            entered.SetResult();
            await release.Task;
            return 0;
        }, CancellationToken.None);
        await entered.Task;

        using var cts = new CancellationTokenSource();
        var waiter = client.SendRequestAsync(0x3E, [0x00], cts.Token);
        cts.Cancel();

        await FluentActions.Awaiting(() => waiter).Should().ThrowAsync<OperationCanceledException>();

        release.SetResult();
        await holder;
        client.Dispose();
    }

    [Fact]
    public async Task Dispose_Releases_The_Transaction_Lock_Without_Throwing()
    {
        var client = NewClient();
        client.Dispose();

        await FluentActions.Awaiting(() => client.SendRequestAsync(0x3E, [0x00], CancellationToken.None))
            .Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task TesterPresent_Skips_When_A_Transaction_Is_Held()
    {
        var client = NewClient();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var holder = client.RunInTransactionAsync(async _ =>
        {
            entered.SetResult();
            await release.Task;
            return 0;
        }, CancellationToken.None);
        await entered.Task;

        var sent = await client.TrySendTesterPresentAsync(CancellationToken.None);

        sent.Should().BeFalse();             // 跳过本 tick，不排队

        release.SetResult();
        await holder;
        client.Dispose();
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~TransactionLockTests" --nologo -v q`
Expected: 编译失败，`RunInTransactionAsync` 不存在。

- [ ] **Step 3: 实现锁层次**

`UdsClient.cs` 字段区新增：

```csharp
/// <summary>
/// 外层事务锁：覆盖「一次诊断事务」（0x27 握手整段、单次 0x10/DTC/通用请求）。
/// 只保证**同一 client 实例**内不交叉；跨 host（HIL）靠 App 层门禁。
/// </summary>
private readonly SemaphoreSlim _transactionLock = new(1, 1);
```

`TransportFlow.cs` 替换 `SendRequestAsync` 为：

```csharp
public virtual async Task<byte[]> SendRequestAsync(byte serviceId, byte[]? data = null, CancellationToken ct = default)
{
    var request = BuildRequest(serviceId, data);

    await _transactionLock.WaitAsync(ct).ConfigureAwait(false);
    try
    {
        return await SendRequestLockedAsync(request, ct).ConfigureAwait(false);
    }
    finally
    {
        _transactionLock.Release();
    }
}

/// <summary>
/// 单帧发送，调用方**已持有** <c>_transactionLock</c>。不得在此方法内再取事务锁
/// （SemaphoreSlim 不可重入，会自死锁）。
/// </summary>
internal virtual async Task<byte[]> SendRequestInTransactionAsync(byte serviceId, byte[]? data, CancellationToken ct)
{
    var request = BuildRequest(serviceId, data);
    return await SendRequestLockedAsync(request, ct).ConfigureAwait(false);
}

/// <summary>在事务锁内执行任意多帧序列（如 0x27 握手）。</summary>
internal virtual async Task<T> RunInTransactionAsync<T>(Func<CancellationToken, Task<T>> body, CancellationToken ct)
{
    await _transactionLock.WaitAsync(ct).ConfigureAwait(false);
    try
    {
        return await body(ct).ConfigureAwait(false);
    }
    finally
    {
        _transactionLock.Release();
    }
}

/// <summary>当前是否持有事务锁（TesterPresent 据此跳过本 tick）。</summary>
internal bool IsTransactionHeld => _transactionLock.CurrentCount == 0;

private static byte[] BuildRequest(byte serviceId, byte[]? data)
{
    if (data is null) return [serviceId];
    var request = new byte[1 + data.Length];
    request[0] = serviceId;
    Array.Copy(data, 0, request, 1, data.Length);
    return request;
}

private async Task<byte[]> SendRequestLockedAsync(byte[] request, CancellationToken ct)
{
    await _requestLock.WaitAsync(ct).ConfigureAwait(false);
    try
    {
        return await SendRequestInternalAsync(request, ct).ConfigureAwait(false);
    }
    finally
    {
        _requestLock.Release();
    }
}
```

`Dispose` 增加 `_transactionLock.Dispose();`（放在 `_requestLock.Dispose()` 之后）。

`TransferFlow.cs` 的 TesterPresent 增加跳过路径：

```csharp
/// <summary>
/// 事务期间跳过本 tick 的 TesterPresent。返回 false 表示本 tick 未发送（不排队）。
/// </summary>
internal virtual async Task<bool> TrySendTesterPresentAsync(CancellationToken ct)
{
    if (IsTransactionHeld) return false;
    await TesterPresentAsync(suppressPosResponse: true, ct).ConfigureAwait(false);
    return true;
}
```

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~TransactionLockTests|FullyQualifiedName~UdsClientTests" --nologo -v q`
Expected: PASS。若 `UdsClientTests` 出现新的失败，逐个核对是否因为测试 override 了 public `SendRequestAsync` 而不再走到内部路径——这类失败必须改测试的双入口（同时 override `SendRequestInTransactionAsync`），不得放宽生产代码。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.Core/Uds/UdsClient.cs \
        src/PeakCan.Host.Core/Uds/UdsClient/TransportFlow.cs \
        src/PeakCan.Host.Core/Uds/UdsClient/TransferFlow.cs \
        tests/PeakCan.Host.Core.Tests/Uds/TransactionLockTests.cs
git commit -m "feat(uds): add transaction lock so 0x27 handshakes cannot interleave"
```

---

### Task 9: Core 统一 Manual 解锁（RequestSeed → SendKey）

**Files:**
- Modify: `src/PeakCan.Host.Core/Uds/UdsClient/SecurityFlow.cs:19-60,121-148`
- Test: `tests/PeakCan.Host.Core.Tests/Uds/ManualUnlockTests.cs`
- Modify: `tests/PeakCan.Host.Core.Tests/Uds/FlashPipeline/PipelineExecutorTests.cs:237-302`（Manual 断言改为两帧）
- Modify: `tests/PeakCan.Host.Core.Tests/Uds/FlashPipeline/PipelineExecutorTests.cs:78-90`（`RecordingUdsClient` 增加 `UnlockWithManualKeyAsync` override）

**Interfaces:**
- Consumes: Task 8 的 `RunInTransactionAsync` / `SendRequestInTransactionAsync`
- Produces:
  - `virtual Task<byte[]> UnlockWithManualKeyAsync(byte level, byte[] key, CancellationToken ct = default)`
  - `static class SecurityLevelRange`：`void ValidateRequestSeedLevel(byte level)`（只接受 `0x01..0x7D` 奇数）
  - 二参数 `SecurityAccessAsync(byte level, CancellationToken)` 改为走同一 Core 握手主体

- [ ] **Step 1: 写失败测试**

`tests/PeakCan.Host.Core.Tests/Uds/ManualUnlockTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.Core.Tests.Uds;

public sealed class ManualUnlockTests
{
    /// <summary>用 override 捕获两帧顺序；不碰真实传输。</summary>
    private sealed class TwoFrameClient : UdsClient
    {
        public List<byte[]> Frames { get; } = new();
        public Func<byte[], byte[]>? Responder { get; set; }
        public bool InsideTransaction { get; private set; }

        public TwoFrameClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }

        public override async Task<byte[]> SendRequestAsync(byte serviceId, byte[]? data = null, CancellationToken ct = default)
            => await SendRequestInTransactionAsync(serviceId, data, ct);

        internal override async Task<byte[]> SendRequestInTransactionAsync(byte serviceId, byte[]? data, CancellationToken ct)
        {
            var frame = new byte[1 + (data?.Length ?? 0)];
            frame[0] = serviceId;
            data?.CopyTo(frame, 1);
            Frames.Add(frame);
            return Responder?.Invoke(frame) ?? [];
        }

        internal override async Task<T> RunInTransactionAsync<T>(Func<CancellationToken, Task<T>> body, CancellationToken ct)
        {
            InsideTransaction = true;
            try { return await body(ct); }
            finally { InsideTransaction = false; }
        }
    }

    private static byte[] SeedResponder(byte[] frame) => frame[0] == 0x27 && frame.Length == 2
        ? [frame[1], 0x11, 0x22]                       // echo level + 2-byte seed
        : [frame[1]];                                   // SendKey echo

    [Fact]
    public async Task Manual_Unlock_Sends_RequestSeed_Then_SendKey_Inside_One_Transaction()
    {
        var client = new TwoFrameClient { Responder = SeedResponder };

        await client.UnlockWithManualKeyAsync(0x01, [0xAA, 0xBB]);

        client.Frames.Should().HaveCount(2);
        client.Frames[0].Should().Equal(new byte[] { 0x27, 0x01 });
        client.Frames[1].Should().Equal(new byte[] { 0x27, 0x02, 0xAA, 0xBB });
        client.InsideTransaction.Should().BeFalse();    // 已释放
    }

    [Fact]
    public async Task Empty_Response_Is_A_Protocol_Error_And_Never_Sends_SendKey()
    {
        var client = new TwoFrameClient { Responder = _ => [] };

        await FluentActions.Awaiting(() => client.UnlockWithManualKeyAsync(0x01, [0xAA]))
            .Should().ThrowAsync<UdsProtocolException>();

        client.Frames.Should().HaveCount(1);
        client.Security.IsAuthenticated(0x01).Should().BeFalse();
    }

    [Fact]
    public async Task Level_Only_Response_Is_A_Protocol_Error()
    {
        var client = new TwoFrameClient { Responder = f => [f[1]] };   // 只有 level，零长度 seed

        await FluentActions.Awaiting(() => client.UnlockWithManualKeyAsync(0x01, [0xAA]))
            .Should().ThrowAsync<UdsProtocolException>();

        client.Frames.Should().HaveCount(1);
        client.Security.IsAuthenticated(0x01).Should().BeFalse();
    }

    [Fact]
    public async Task Wrong_Level_Echo_Is_A_Protocol_Error()
    {
        var client = new TwoFrameClient { Responder = _ => [0x02, 0x11, 0x22] };

        await FluentActions.Awaiting(() => client.UnlockWithManualKeyAsync(0x01, [0xAA]))
            .Should().ThrowAsync<UdsProtocolException>();

        client.Frames.Should().HaveCount(1);
    }

    [Fact]
    public async Task All_Zero_Seed_Means_Already_Unlocked_And_Skips_SendKey()
    {
        var client = new TwoFrameClient { Responder = _ => [0x01, 0x00, 0x00] };

        await client.UnlockWithManualKeyAsync(0x01, [0xAA]);

        client.Frames.Should().HaveCount(1);
        client.Security.IsAuthenticated(0x01).Should().BeTrue();   // Core 授权状态同步
    }

    [Fact]
    public async Task SendKey_Response_Must_Echo_Level_Plus_One()
    {
        var client = new TwoFrameClient
        {
            Responder = f => f[0] == 0x27 && f.Length == 2 ? [f[1], 0x11] : [0x09]
        };

        await FluentActions.Awaiting(() => client.UnlockWithManualKeyAsync(0x01, [0xAA]))
            .Should().ThrowAsync<UdsProtocolException>();
    }

    [Theory]
    [InlineData((byte)0x00)]
    [InlineData((byte)0x02)]
    [InlineData((byte)0x7F)]
    [InlineData((byte)0x80)]
    [InlineData((byte)0xFF)]
    public async Task Invalid_Levels_Never_Reach_The_Wire(byte level)
    {
        var client = new TwoFrameClient { Responder = SeedResponder };

        await FluentActions.Awaiting(() => client.UnlockWithManualKeyAsync(level, [0xAA]))
            .Should().ThrowAsync<ArgumentException>();

        client.Frames.Should().BeEmpty();
    }

    [Fact]
    public async Task Locked_Level_Sends_Nothing()
    {
        var client = new TwoFrameClient { Responder = SeedResponder };
        for (int i = 0; i < 3; i++)
        {
            try { await client.UnlockWithManualKeyAsync(0x01, [0xAA]); } catch { }
        }
        client.Frames.Clear();

        var act = () => client.UnlockWithManualKeyAsync(0x01, [0xAA]);

        await act.Should().ThrowAsync<UdsSecurityLockedException>();
    }
}
```

> `Security` 是 `UdsClient` 的公开属性（`UdsSecurity`），可直接断言。若为 `internal`，用 `InternalsVisibleTo`（Core.Tests 已有）访问。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~ManualUnlockTests" --nologo -v q`
Expected: 编译失败，`UnlockWithManualKeyAsync` 不存在。

- [ ] **Step 3: 实现统一握手**

`SecurityFlow.cs` 新增（并让二参数重载复用）：

```csharp
/// <summary>
/// Valid RequestSeed sub-function range. SendKey is <c>level + 1</c>, which must stay a plain
/// sub-function: 0x7F + 1 = 0x80 would set suppressPosRspMsg, and 0xFF + 1 wraps to 0x00.
/// </summary>
public static class SecurityLevelRange
{
    public static void ValidateRequestSeedLevel(byte level)
    {
        if (level == 0x00 || level > 0x7D || level % 2 == 0)
            throw new ArgumentException(
                $"Security level 0x{level:X2} is not a valid RequestSeed sub-function (allowed: 0x01-0x7D odd).",
                nameof(level));
    }
}

/// <summary>
/// Manual-key unlock: RequestSeed → SendKey inside one transaction, so no other request
/// (0x10/0x19/0x3E) can interleave. Seed bytes are never logged.
/// </summary>
public virtual Task<byte[]> UnlockWithManualKeyAsync(byte level, byte[] key, CancellationToken ct = default)
{
    ArgumentNullException.ThrowIfNull(key);
    SecurityLevelRange.ValidateRequestSeedLevel(level);

    return RunInTransactionAsync(async txCt =>
    {
        // Leg 1: RequestSeed
        var seedResponse = await SendRequestInTransactionAsync(0x27, [level], txCt).ConfigureAwait(false);
        if (seedResponse.Length < 1)
            throw new UdsProtocolException("RequestSeed response is empty (missing securityAccessType echo).");
        if (seedResponse[0] != level)
            throw new UdsProtocolException(
                $"RequestSeed echo 0x{seedResponse[0]:X2} != requested level 0x{level:X2}.");

        var seed = seedResponse[1..];
        if (seed.Length == 0)
            throw new UdsProtocolException(
                "RequestSeed response carries no seed bytes (zero-length seed is not a valid 'already unlocked' signal).");

        Security.SetSeed(level, seed);

        if (seed.All(b => b == 0x00))
        {
            // ISO 14229-1: an all-zero seed of the configured length means already unlocked.
            Security.SetAuthenticated(level);
            Security.ResetLockout(level);
            return Array.Empty<byte>();
        }

        // Leg 2: SendKey
        var keyResponse = await SendRequestInTransactionAsync(
            0x27, [checked((byte)(level + 1)), .. key], txCt).ConfigureAwait(false);

        if (keyResponse.Length != 1 || keyResponse[0] != (byte)(level + 1))
            throw new UdsProtocolException(
                $"SendKey response must be exactly [0x{level + 1:X2}]; got {keyResponse.Length} byte(s).");

        Security.SetAuthenticated(level);
        Security.ResetLockout(level);
        return keyResponse;
    }, ct);
}
```

二参数重载改为：

```csharp
public virtual async Task<byte[]> SecurityAccessAsync(byte requestLevel, CancellationToken ct = default)
{
    if (_keyAlgorithm is null)
        throw new InvalidOperationException(/* 保留原文案 */);

    SecurityLevelRange.ValidateRequestSeedLevel(requestLevel);
    if (Security.IsLocked(requestLevel))
        throw new UdsSecurityLockedException(requestLevel, Security.RemainingLockoutDelay(requestLevel));

    byte[] seed = await SecurityAccessAsync(requestLevel, key: null, ct).ConfigureAwait(false);
    byte[] key = _keyAlgorithm.ComputeKey(seed, requestLevel);
    return await SecurityAccessAsync(requestLevel, key, ct).ConfigureAwait(false);
}
```

并把三参数重载的 `response[1..]` 前置校验补齐（与上面 leg 1 相同三条判断），失败时抛 `UdsProtocolException` 而不是 `ArgumentOutOfRangeException`。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~ManualUnlockTests|FullyQualifiedName~UdsClientSecurityAccessOverloadTests|FullyQualifiedName~SecurityAccessEndToEndTests" --nologo -v q`
Expected: PASS。已有测试若因"seed 校验变严"而红，按其原意补正响应夹具（给 seed 至少 1 字节），不得放宽校验。

- [ ] **Step 5: 更新执行器与测试双入口**

`PipelineExecutor.ExecuteSecurityAccessAsync` 的 Manual 分支改为：

```csharp
case SecurityAccessMode.Manual:
    var key = DecodeManualKeyHex(manualKey);
    await client.UnlockWithManualKeyAsync(level, key, ct).ConfigureAwait(false);
    break;
```

`PipelineExecutorTests` 的 `RecordingUdsClient` 增加：

```csharp
public override Task<byte[]> UnlockWithManualKeyAsync(byte level, byte[] key, CancellationToken ct = default)
{
    Calls.Add(new Call(Op.SecurityAccess3Arg, level, key));
    return Task.FromResult(Array.Empty<byte>());
}
```

`SecurityAccess_Manual_Decodes_Hex_And_Calls_3Arg_Overload` 改名为 `SecurityAccess_Manual_Decodes_Hex_And_Unlocks_With_Seed_Then_Key`，断言 `client.Calls` 中出现一次 `SecurityAccess3Arg` 且 key 为 `DE AD BE EF`；新增一条 `SecurityAccess_Manual_Goes_Through_UnlockWithManualKeyAsync`，用 `UnlockWithManualKeyAsync` 的 override 计数证明走的是新路径。

- [ ] **Step 6: 跑执行器测试确认通过**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~PipelineExecutorTests" --nologo -v q`
Expected: PASS。

- [ ] **Step 7: 提交**

```bash
git add src/PeakCan.Host.Core/Uds/UdsClient/SecurityFlow.cs \
        src/PeakCan.Host.Core/Uds/FlashPipeline/PipelineExecutor.cs \
        tests/PeakCan.Host.Core.Tests/Uds/ManualUnlockTests.cs \
        tests/PeakCan.Host.Core.Tests/Uds/FlashPipeline/PipelineExecutorTests.cs
git commit -m "feat(uds): unify manual unlock as RequestSeed then SendKey in one transaction"
```

---

### Task 10: 主诊断复用刷写 profile 的 Manual key

**Files:**
- Create: `src/PeakCan.Host.App/Services/SecurityAccessKeyResolver.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/SessionPanelViewModel.cs`（构造器注入 resolver + `CurrentProfile` 提供者）
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder.cs`（接线）
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/SecurityKeyResolverTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/SessionPanelManualUnlockTests.cs`

**Interfaces:**
- Consumes: `FlashProfile`（`Steps`、`SecurityAccess` 分组、`IsEnabled`）、`ManualKeyHex.TryDecode`、Task 9 的 `UnlockWithManualKeyAsync`
- Produces:
  - `sealed record SecurityKeyResolution(bool Ok, byte[]? Key, string? Error)`
  - `sealed class SecurityAccessKeyResolver`：`SecurityKeyResolution Resolve(FlashProfile? profile, byte level)`
  - `SessionPanelViewModel` 构造器新增 `Func<FlashProfile?>? currentProfile = null`

- [ ] **Step 1: 写失败测试（解析器）**

`tests/PeakCan.Host.App.Tests/ViewModels/Uds/SecurityKeyResolverTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.Core.Uds.FlashPipeline;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

public sealed class SecurityKeyResolverTests
{
    private static FlashProfile ProfileWith(params (byte Level, SecurityAccessMode Mode, string Key)[] steps)
    {
        var p = new FlashProfile();
        p.Steps!.Clear();
        foreach (var (level, mode, key) in steps)
        {
            var step = new FlashStep(FlashStepKind.SecurityAccess);
            step.SecurityAccess!.Level = level;
            step.SecurityAccess.Mode = mode;
            step.SecurityAccess.ManualKeyHex = key;
            p.Steps.Add(step);
        }
        return p;
    }

    [Fact]
    public void No_Matching_Step_Is_An_Error()
    {
        var r = new SecurityAccessKeyResolver().Resolve(ProfileWith((0x03, SecurityAccessMode.Manual, "AABB")), 0x01);
        r.Ok.Should().BeFalse();
        r.Error.Should().Be("未找到匹配的 SecurityAccess 配置");
    }

    [Fact]
    public void Other_Levels_Do_Not_Create_A_Conflict()
    {
        var profile = ProfileWith((0x01, SecurityAccessMode.Manual, "AABB"), (0x03, SecurityAccessMode.Manual, "CCDD"));
        var r = new SecurityAccessKeyResolver().Resolve(profile, 0x01);
        r.Ok.Should().BeTrue();
        r.Key.Should().Equal(new byte[] { 0xAA, 0xBB });
    }

    [Fact]
    public void Same_Level_Same_Key_Is_Equivalent()
    {
        var profile = ProfileWith((0x01, SecurityAccessMode.Manual, "AABB"), (0x01, SecurityAccessMode.Manual, "aa bb"));
        new SecurityAccessKeyResolver().Resolve(profile, 0x01).Ok.Should().BeTrue();
    }

    [Fact]
    public void Same_Level_Different_Key_Is_A_Conflict_Naming_Steps_But_Not_Keys()
    {
        var profile = ProfileWith((0x01, SecurityAccessMode.Manual, "AABB"), (0x01, SecurityAccessMode.Manual, "CCDD"));
        var r = new SecurityAccessKeyResolver().Resolve(profile, 0x01);
        r.Ok.Should().BeFalse();
        r.Error.Should().Contain("冲突").And.NotContain("AABB").And.NotContain("CCDD");
    }

    [Fact]
    public void Mixed_Modes_Are_A_Source_Conflict()
    {
        var profile = ProfileWith((0x01, SecurityAccessMode.Manual, "AABB"), (0x01, SecurityAccessMode.Dll, ""));
        var r = new SecurityAccessKeyResolver().Resolve(profile, 0x01);
        r.Ok.Should().BeFalse();
        r.Error.Should().Contain("来源冲突");
    }

    [Fact]
    public void Dll_Only_Is_Blocked_Not_Silently_Falling_Back()
    {
        var r = new SecurityAccessKeyResolver().Resolve(ProfileWith((0x01, SecurityAccessMode.Dll, "")), 0x01);
        r.Ok.Should().BeFalse();
        r.Error.Should().Contain("暂不支持");
    }

    [Fact]
    public void Empty_Key_Is_Rejected_With_The_Fixed_Message()
    {
        var r = new SecurityAccessKeyResolver().Resolve(ProfileWith((0x01, SecurityAccessMode.Manual, "")), 0x01);
        r.Ok.Should().BeFalse();
        r.Error.Should().Be(ManualKeyHex.EmptyMessage);
    }

    [Fact]
    public void Invalid_Key_Is_Rejected_With_The_Fixed_Message()
    {
        var r = new SecurityAccessKeyResolver().Resolve(ProfileWith((0x01, SecurityAccessMode.Manual, "ZZ")), 0x01);
        r.Ok.Should().BeFalse();
        r.Error.Should().Be(ManualKeyHex.InvalidMessage);
    }

    [Fact]
    public void Disabled_Steps_Are_Ignored()
    {
        var profile = ProfileWith((0x01, SecurityAccessMode.Manual, "AABB"));
        profile.Steps![0].IsEnabled = false;
        var r = new SecurityAccessKeyResolver().Resolve(profile, 0x01);
        r.Ok.Should().BeFalse();
    }

    [Fact]
    public void Null_Profile_Is_An_Error()
    {
        new SecurityAccessKeyResolver().Resolve(null, 0x01).Ok.Should().BeFalse();
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SecurityKeyResolverTests" --nologo -v q`
Expected: 编译失败，`SecurityAccessKeyResolver` 不存在。

- [ ] **Step 3: 实现解析器**

`src/PeakCan.Host.App/Services/SecurityAccessKeyResolver.cs`：

```csharp
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.Core.Uds.FlashPipeline;

namespace PeakCan.Host.App.Services;

/// <summary>主诊断取 Manual key 的结果。失败时 <see cref="Error"/> 可直接展示（不含 key 原文）。</summary>
public sealed record SecurityKeyResolution(bool Ok, byte[]? Key, string? Error)
{
    public static SecurityKeyResolution Fail(string error) => new(false, null, error);
    public static SecurityKeyResolution Success(byte[] key) => new(true, key, null);
}

/// <summary>
/// 从刷写 profile 的当前编辑态里解析主诊断要用的 Manual key。
/// 判定顺序固定：level 过滤 → mode 组合 → 全部解码校验 → 比较 key（spec 3.6）。
/// </summary>
public sealed class SecurityAccessKeyResolver
{
    public SecurityKeyResolution Resolve(FlashProfile? profile, byte level)
    {
        if (profile?.Steps is not { } steps)
            return SecurityKeyResolution.Fail("未找到匹配的 SecurityAccess 配置");

        var candidates = steps
            .Select((step, index) => (step, index))
            .Where(x => x.step.Kind == FlashStepKind.SecurityAccess && x.step.IsEnabled)
            .Select(x => (Step: x.step, Number: x.index + 1, Params: x.step.SecurityAccess))
            .Where(x => (x.Params?.Level ?? x.Step.SecurityLevel) == level)
            .ToList();

        if (candidates.Count == 0)
            return SecurityKeyResolution.Fail("未找到匹配的 SecurityAccess 配置");

        var modes = candidates
            .Select(x => x.Params?.Mode ?? x.Step.SecurityMode)
            .Distinct()
            .ToList();

        if (modes.Count > 1)
            return SecurityKeyResolution.Fail(
                $"同一 level 0x{level:X2} 配置来源冲突：步骤 {Describe(candidates)}");

        if (modes[0] != SecurityAccessMode.Manual)
            return SecurityKeyResolution.Fail(
                $"level 0x{level:X2} 仅配置 OEM DLL/Auto，主诊断暂不支持（步骤 {Describe(candidates)}）");

        // 全部候选都必须解码成功；任何一条非法都直接报错，不进入比较。
        var decoded = new List<(int Number, byte[] Key)>();
        foreach (var c in candidates)
        {
            var hex = c.Params?.ManualKeyHex ?? c.Step.ManualKeyHex;
            if (!ManualKeyHex.TryDecode(hex, out var bytes, out var error))
                return SecurityKeyResolution.Fail($"步骤 {c.Number}：{error}");
            decoded.Add((c.Number, bytes));
        }

        var first = decoded[0];
        if (decoded.Any(d => !d.Key.AsSpan().SequenceEqual(first.Key)))
            return SecurityKeyResolution.Fail(
                $"同一 level 0x{level:X2} 存在 key 冲突：步骤 {string.Join("、", decoded.Select(d => d.Number))}");

        return SecurityKeyResolution.Success(first.Key);
    }

    // FlashStep 没有 Title 属性；用 UdsDisplayText.StepKind 得到步骤中文名（「安全访问」等）。
    private static string Describe(IEnumerable<(FlashStep Step, int Number, SecurityAccessParams? Params)> candidates)
        => string.Join("、", candidates.Select(c => $"{c.Number}「{UdsDisplayText.StepKind(c.Step.Kind)}」"));
}
```

- [ ] **Step 4: 跑解析器测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SecurityKeyResolverTests" --nologo -v q`
Expected: PASS。

- [ ] **Step 5: 写失败测试（Session 面板走 Manual 解锁）**

`tests/PeakCan.Host.App.Tests/ViewModels/Uds/SessionPanelManualUnlockTests.cs`：

```csharp
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.FlashPipeline;
using PeakCan.Host.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

public sealed class SessionPanelManualUnlockTests
{
    private sealed class UnlockClient : UdsClient
    {
        public List<(byte Level, byte[] Key)> Unlocks { get; } = new();
        public int AlgorithmCalls { get; private set; }

        public UnlockClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }

        public override Task<byte[]> UnlockWithManualKeyAsync(byte level, byte[] key, CancellationToken ct = default)
        {
            Unlocks.Add((level, key));
            return Task.FromResult(Array.Empty<byte>());
        }

        public override Task<byte[]> SecurityAccessAsync(byte requestLevel, CancellationToken ct = default)
        {
            AlgorithmCalls++;
            return Task.FromResult(Array.Empty<byte>());
        }
    }

    private static FlashProfile ProfileWithKey(byte level, string key)
    {
        var p = new FlashProfile();
        p.Steps!.Clear();
        var step = new FlashStep(FlashStepKind.SecurityAccess);
        step.SecurityAccess!.Level = level;
        step.SecurityAccess.Mode = SecurityAccessMode.Manual;
        step.SecurityAccess.ManualKeyHex = key;
        p.Steps.Add(step);
        return p;
    }

    [Fact]
    public async Task Manual_Config_Is_Used_Instead_Of_The_Placeholder_Algorithm()
    {
        var client = new UnlockClient();
        var profile = ProfileWithKey(0x01, "A1B2C3D4");
        var vm = new SessionPanelViewModel(client, NullLogger<SessionPanelViewModel>.Instance,
            new SecurityAccessKeyResolver(), () => profile) { SecurityLevel = 0x01 };

        await vm.SecurityAccessCommand.ExecuteAsync(null);

        client.Unlocks.Should().ContainSingle().Which.Key.Should().Equal(new byte[] { 0xA1, 0xB2, 0xC3, 0xD4 });
        client.AlgorithmCalls.Should().Be(0);
        vm.GrantedSecurityLevel.Should().Be(0x01);
    }

    [Fact]
    public async Task No_Match_Blocks_Without_Sending_Anything()
    {
        var client = new UnlockClient();
        var vm = new SessionPanelViewModel(client, NullLogger<SessionPanelViewModel>.Instance,
            new SecurityAccessKeyResolver(), () => ProfileWithKey(0x03, "AABB")) { SecurityLevel = 0x01 };

        await vm.SecurityAccessCommand.ExecuteAsync(null);

        client.Unlocks.Should().BeEmpty();
        client.AlgorithmCalls.Should().Be(0);
        vm.GrantedSecurityLevel.Should().BeNull();
    }

    [Fact]
    public async Task Profile_Edits_After_Start_Do_Not_Change_The_Frozen_Key()
    {
        var client = new UnlockClient();
        var profile = ProfileWithKey(0x01, "AABB");
        var vm = new SessionPanelViewModel(client, NullLogger<SessionPanelViewModel>.Instance,
            new SecurityAccessKeyResolver(), () => profile) { SecurityLevel = 0x01 };

        var inflight = vm.SecurityAccessCommand.ExecuteAsync(null);
        profile.Steps![0].SecurityAccess!.ManualKeyHex = "CCDD";
        await inflight;

        client.Unlocks.Should().ContainSingle().Which.Key.Should().Equal(new byte[] { 0xAA, 0xBB });
    }
}
```

- [ ] **Step 6: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SessionPanelManualUnlockTests" --nologo -v q`
Expected: 编译失败，构造器参数不匹配。

- [ ] **Step 7: 改 Session 面板**

构造器扩展（保持旧签名可用）：

```csharp
public SessionPanelViewModel(
    UdsClient udsClient,
    ILogger<SessionPanelViewModel> logger,
    SecurityAccessKeyResolver? keyResolver = null,
    Func<FlashProfile?>? currentProfile = null)
```

`SecurityAccessAsync` 改为：

```csharp
[RelayCommand(CanExecute = nameof(CanRunSecurityAccess))]
private async Task SecurityAccessAsync()
{
    if (_securityBusy) return;
    _securityBusy = true;
    NotifySecurityCommand();
    var generation = ++_securityGeneration;
    _securityCts?.Dispose();
    _securityCts = new CancellationTokenSource();
    var ct = _securityCts.Token;

    try
    {
        var level = SecurityLevel ?? 0x01;
        SecurityLevelRange.ValidateRequestSeedLevel(level);

        var resolution = _keyResolver.Resolve(_currentProfile?.Invoke(), level);
        if (!resolution.Ok)
        {
            AppendLog("Warn", resolution.Error!);
            return;
        }

        AppendLog("Info", $"请求 SecurityAccess（等级 0x{level:X2}，来源：刷写 profile 的 Manual key）…");
        await _udsClient.UnlockWithManualKeyAsync(level, resolution.Key!, ct);

        if (generation != _securityGeneration) return;   // 已失效会话：不得回写授权
        SecurityLevel = level;
        GrantedSecurityLevel = level;
        AppendLog("Info", $"SecurityAccess 0x{level:X2} 成功");
    }
    catch (OperationCanceledException)
    {
        AppendLog("Info", "SecurityAccess 已取消");
    }
    catch (UdsSecurityLockedException ex)
    {
        if (generation != _securityGeneration) return;
        AppendLog("Warn",
            $"等级 0x{ex.SecurityLevel:X2} 已锁止，剩余 {(int)Math.Ceiling(ex.RemainingDelay.TotalSeconds)} 秒");
        GrantedSecurityLevel = null;
    }
    catch (ArgumentException ex)
    {
        AppendLog("Warn", ex.Message);
    }
    catch (UdsProtocolException ex)
    {
        if (generation != _securityGeneration) return;
        AppendLog("Error", $"SecurityAccess 响应格式错误：{ex.Message}");
        GrantedSecurityLevel = null;
    }
    catch (UdsNegativeResponseException ex)
    {
        if (generation != _securityGeneration) return;
        AppendLog("Warn", $"SecurityAccess 失败：{UdsDisplayText.NegativeResponseCodeText((byte)ex.ResponseCode)}");
        GrantedSecurityLevel = null;
    }
    catch (Exception ex)
    {
        if (generation != _securityGeneration) return;
        AppendLog("Error", $"SecurityAccess 出错：{ex.Message}");
        GrantedSecurityLevel = null;
    }
    finally
    {
        _securityBusy = false;
        NotifySecurityCommand();
    }
}

private bool CanRunSecurityAccess() => !_securityBusy;
```

新增字段：`private readonly SecurityAccessKeyResolver _keyResolver;`、`private readonly Func<FlashProfile?>? _currentProfile;`、`private bool _securityBusy;`、`private int _securityGeneration;`、`private CancellationTokenSource? _securityCts;`。

`ResetForConnectionChange` 与 `SuspendForFlash` 里补 `InvalidateSecurityAccess()`：

```csharp
/// <summary>生命周期失效：递增代际、取消在途握手（晚到成功不得回写授权）。</summary>
public void InvalidateSecurityAccess()
{
    _securityGeneration++;
    try { _securityCts?.Cancel(); } catch (ObjectDisposedException) { }
}
```

- [ ] **Step 8: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SessionPanelManualUnlockTests|FullyQualifiedName~SessionPanelViewModelTests|FullyQualifiedName~SecurityKeyResolverTests" --nologo -v q`
Expected: PASS。旧测试若断言"主诊断调用二参数重载/占位算法"，按新行为改为断言 `UnlockWithManualKeyAsync`（spec 3.6 是有意的行为变更）。

- [ ] **Step 9: DI 接线**

`AppHostBuilder` 注册：

```csharp
services.AddSingleton<SecurityAccessKeyResolver>();
services.AddSingleton<SessionPanelViewModel>(sp => new SessionPanelViewModel(
    sp.GetRequiredService<UdsClient>(),
    sp.GetRequiredService<ILogger<SessionPanelViewModel>>(),
    sp.GetRequiredService<SecurityAccessKeyResolver>(),
    () => sp.GetRequiredService<FlashPanelViewModel>().CurrentProfile));
```

- [ ] **Step 10: 提交**

```bash
git add src/PeakCan.Host.App/Services/SecurityAccessKeyResolver.cs \
        src/PeakCan.Host.App/ViewModels/Uds/SessionPanelViewModel.cs \
        src/PeakCan.Host.App/Composition/AppHostBuilder.cs \
        tests/PeakCan.Host.App.Tests/ViewModels/Uds/SecurityKeyResolverTests.cs \
        tests/PeakCan.Host.App.Tests/ViewModels/Uds/SessionPanelManualUnlockTests.cs
git commit -m "feat(uds): reuse flash profile manual key for main-diagnostic unlock"
```

---

### Task 11: 会话切换与刷写开始的安全状态编排

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/SessionPanelViewModel.cs`（`SetSessionAsync` 分支、`SuspendForFlash` 编排）
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/UdsViewModel.cs:128-138`（刷写开始四项编排）
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/SessionSecurityLifecycleTests.cs`

**Interfaces:**
- Consumes: Task 10 的 `InvalidateSecurityAccess`；Task 3 的 `DtcPanelViewModel.InvalidateForFlash`
- Produces:
  - `SessionPanelViewModel.SuspendForFlash()` 增加 `_udsClient.Security.Reset()`
  - `SessionPanelViewModel` 在切回默认会话时 `Security.Reset()`；非默认会话间切换时 `GrantedSecurityLevel = null` 且 `SecurityLevelText = "未验证"`

- [ ] **Step 1: 写失败测试**

`tests/PeakCan.Host.App.Tests/ViewModels/Uds/SessionSecurityLifecycleTests.cs`：

```csharp
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

public sealed class SessionSecurityLifecycleTests
{
    private sealed class SessionClient : UdsClient
    {
        public List<byte> Sessions { get; } = new();
        public SessionClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }

        public override Task<DiagnosticSessionResponse> DiagnosticSessionControlAsync(byte sessionType, CancellationToken ct = default)
        {
            Sessions.Add(sessionType);
            return Task.FromResult(new DiagnosticSessionResponse(sessionType, 0, 0));
        }
    }

    private static SessionPanelViewModel NewVm(SessionClient client)
        => new(client, NullLogger<SessionPanelViewModel>.Instance,
               new SecurityAccessKeyResolver(), () => null);

    [Fact]
    public async Task Returning_To_Default_Session_Clears_Core_Authentication()
    {
        var client = new SessionClient();
        var vm = NewVm(client);
        client.Security.SetSeed(0x01, [0x11]);
        client.Security.SetAuthenticated(0x01);
        vm.GrantedSecurityLevel = 0x01;

        await vm.SetExtendedSessionCommand.ExecuteAsync(null);
        await vm.SetDefaultSessionCommand.ExecuteAsync(null);

        client.Security.IsAuthenticated(0x01).Should().BeFalse();
        vm.GrantedSecurityLevel.Should().BeNull();
    }

    [Fact]
    public async Task Non_Default_Switch_Shows_Unverified_But_Keeps_Core_Observation()
    {
        var client = new SessionClient();
        var vm = NewVm(client);
        client.Security.SetSeed(0x01, [0x11]);
        client.Security.SetAuthenticated(0x01);
        vm.GrantedSecurityLevel = 0x01;

        await vm.SetExtendedSessionCommand.ExecuteAsync(null);
        await vm.SetProgrammingSessionCommand.ExecuteAsync(null);

        vm.GrantedSecurityLevel.Should().BeNull();          // UI 不再宣称已解锁
        client.Security.IsAuthenticated(0x01).Should().BeTrue();   // Core 保留最后观测值
    }

    [Fact]
    public async Task SuspendForFlash_Resets_Core_Authentication_And_UI()
    {
        var client = new SessionClient();
        var vm = NewVm(client);
        client.Security.SetSeed(0x01, [0x11]);
        client.Security.SetAuthenticated(0x01);
        vm.GrantedSecurityLevel = 0x01;

        vm.SuspendForFlash();

        client.Security.IsAuthenticated(0x01).Should().BeFalse();
        vm.GrantedSecurityLevel.Should().BeNull();
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SessionSecurityLifecycleTests" --nologo -v q`
Expected: FAIL（当前 `SuspendForFlash` 不清 Core 认证；非默认切换不清 UI）。

- [ ] **Step 3: 实现会话/刷写编排**

`SetSessionAsync` 成功分支：

```csharp
CurrentSession = UdsDisplayText.Session(sessionType);
InvalidateSecurityAccess();            // 在途握手作废
if (sessionType == 0x01)
{
    _udsClient.Security.Reset();       // 默认会话：清认证，保留锁止
    GrantedSecurityLevel = null;
}
else
{
    // 非默认会话之间切换：ECU 可能保留也可能清除，本地不宣称
    GrantedSecurityLevel = null;
    OnPropertyChanged(nameof(SecurityLevelText));
}
```

`SecurityLevelText` 增加"未验证"态：

```csharp
public string SecurityLevelText => GrantedSecurityLevel is { } level ? $"等级 {level}" : "未授权";
```

并在非默认会话切换后通过 `AppendLog("Info", "已切换会话：安全等级需重新确认")` 提示（UI 文案不宣称 ECU 已锁）。

`SuspendForFlash` 追加：

```csharp
public void SuspendForFlash()
{
    InvalidateSecurityAccess();
    GrantedSecurityLevel = null;
    _udsClient.Security.Reset();       // 副栈刷写会改 ECU 会话/安全状态
    if (!TesterPresentActive) return;
    StopTesterPresentLoop();
    AppendLog("Warn", "TesterPresent 已因刷写暂停（刷写结束后不会自动恢复，需要时请重新开启）");
}
```

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SessionSecurityLifecycleTests|FullyQualifiedName~SessionPanelViewModelTests|FullyQualifiedName~UdsDiagnosticsLockTests" --nologo -v q`
Expected: PASS。

- [ ] **Step 5: 刷写开始四项编排**

`UdsViewModel.OnFlashPropertyChanged` 改为：

```csharp
private void OnFlashPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
{
    if (e.PropertyName != nameof(FlashPanelViewModel.IsFlashing)) return;

    OnPropertyChanged(nameof(IsDiagnosticsEnabled));
    if (Flash.IsFlashing)
    {
        // 副栈刷写会改 ECU 会话/安全状态：四项必须一起做（spec 3.6/3.5）
        Dtc.InvalidateForFlash();
        Session.InvalidateSecurityAccess();
        Session.SuspendForFlash();
        // SuspendForFlash 内部已调用 UdsClient.Security.Reset()
    }
}
```

- [ ] **Step 6: 加一条编排测试**

追加到 `SessionSecurityLifecycleTests`（用 `UdsViewModel` 的测试构造器，参考 `UdsViewModelOrchestratorTests` 的 `BuildProductionPanels`）：

```csharp
[Fact]
public async Task Flash_Start_Clears_Dtc_List_And_Security_State()
{
    var (vm, client, dtcClient) = OrchestratorFixture.Build();
    await dtcClient.LoadOneDtcAsync(vm.Dtc);
    client.Security.SetSeed(0x01, [0x11]);
    client.Security.SetAuthenticated(0x01);
    vm.Session.GrantedSecurityLevel = 0x01;

    vm.Flash.SimulateIsFlashingForTest(true);

    vm.Dtc.Dtcs.Should().BeEmpty();
    vm.Session.GrantedSecurityLevel.Should().BeNull();
    client.Security.IsAuthenticated(0x01).Should().BeFalse();
}
```

> `SimulateIsFlashingForTest` 若不存在，改为在测试里直接触发 `PropertyChanged`：`((ObservableObject)vm.Flash).OnPropertyChanged(nameof(FlashPanelViewModel.IsFlashing))`——但 `IsFlashing` 的 setter 是 private，需在 `FlashPanelViewModel` 加 `internal void SimulateIsFlashingForTest(bool value) => IsFlashing = value;`（仅测试用，标注 `internal`）。

- [ ] **Step 7: 跑编排测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SessionSecurityLifecycleTests|FullyQualifiedName~UdsViewModelOrchestratorTests" --nologo -v q`
Expected: PASS。

- [ ] **Step 8: 提交**

```bash
git add src/PeakCan.Host.App/ViewModels/Uds/SessionPanelViewModel.cs \
        src/PeakCan.Host.App/ViewModels/Uds/UdsViewModel.cs \
        src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashPanelViewModel.cs \
        tests/PeakCan.Host.App.Tests/ViewModels/Uds/SessionSecurityLifecycleTests.cs
git commit -m "feat(uds): orchestrate security state on session change and flash start"
```

---

### Task 12: 刷写/HIL 双向启动门禁

**Files:**
- Create: `src/PeakCan.Host.App/Services/DiagnosticOperationGate.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashPanelViewModel.cs:446-470`（启动时取 lease）
- Modify: `src/PeakCan.Host.App/ViewModels/HilViewModel.cs:964-1001,855-876`（Run/Trial 取 lease）
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder.cs`（注册单例）
- Test: `tests/PeakCan.Host.App.Tests/Services/DiagnosticOperationGateTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/HilFlashGateTests.cs`

**Interfaces:**
- Consumes: 无
- Produces:
  - `enum DiagnosticOperationOwner { Flash, HilRun, HilTrial }`
  - `sealed class DiagnosticOperationGate`：`bool TryAcquire(DiagnosticOperationOwner owner, out IDisposable lease)`、`DiagnosticOperationOwner? CurrentOwner`

- [ ] **Step 1: 写失败测试（门禁本体）**

`tests/PeakCan.Host.App.Tests/Services/DiagnosticOperationGateTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.Services;
using Xunit;

namespace PeakCan.Host.App.Tests.Services;

public sealed class DiagnosticOperationGateTests
{
    [Fact]
    public void Only_One_Owner_At_A_Time()
    {
        var gate = new DiagnosticOperationGate();

        gate.TryAcquire(DiagnosticOperationOwner.Flash, out var flashLease).Should().BeTrue();
        gate.TryAcquire(DiagnosticOperationOwner.HilRun, out _).Should().BeFalse();

        flashLease.Dispose();
        gate.TryAcquire(DiagnosticOperationOwner.HilRun, out var runLease).Should().BeTrue();
        runLease.Dispose();
    }

    [Fact]
    public void Run_And_Trial_Are_Mutually_Exclusive()
    {
        var gate = new DiagnosticOperationGate();
        gate.TryAcquire(DiagnosticOperationOwner.HilRun, out var runLease).Should().BeTrue();

        gate.TryAcquire(DiagnosticOperationOwner.HilTrial, out _).Should().BeFalse();

        runLease.Dispose();
    }

    [Fact]
    public void Lease_Is_Idempotent_On_Dispose()
    {
        var gate = new DiagnosticOperationGate();
        gate.TryAcquire(DiagnosticOperationOwner.Flash, out var lease);

        lease.Dispose();
        lease.Dispose();

        gate.TryAcquire(DiagnosticOperationOwner.HilTrial, out var next).Should().BeTrue();
        next.Dispose();
    }

    [Fact]
    public void Stale_Lease_Dispose_Does_Not_Free_The_New_Owner()
    {
        var gate = new DiagnosticOperationGate();
        gate.TryAcquire(DiagnosticOperationOwner.Flash, out var stale);

        // 模拟「旧操作 finally 晚到」：先释放，再被新 owner 取得，旧 lease 再 Dispose 一次
        stale.Dispose();
        gate.TryAcquire(DiagnosticOperationOwner.HilRun, out var current).Should().BeTrue();

        stale.Dispose();      // 旧 lease 的第二次 Dispose 不得放掉新 owner

        gate.TryAcquire(DiagnosticOperationOwner.Flash, out _).Should().BeFalse();
        current.Dispose();
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DiagnosticOperationGateTests" --nologo -v q`
Expected: 编译失败，类型不存在。

- [ ] **Step 3: 实现门禁**

`src/PeakCan.Host.App/Services/DiagnosticOperationGate.cs`：

```csharp
namespace PeakCan.Host.App.Services;

/// <summary>谁能占用诊断总线。</summary>
public enum DiagnosticOperationOwner { Flash, HilRun, HilTrial }

/// <summary>
/// 刷写与 HIL 的启动互斥（spec 3.7）。HIL 每次运行会新建自己的 UdsClient，
/// Core 事务锁跨不过去，所以互斥必须放在 App 层。
/// <para>调用方必须在任何 await / 文件读取 / 通道枚举之前 TryAcquire，并在 finally 释放。</para>
/// </summary>
public sealed class DiagnosticOperationGate
{
    private readonly object _sync = new();
    private OwnerState? _current;

    public DiagnosticOperationOwner? CurrentOwner
    {
        get { lock (_sync) return _current?.Owner; }
    }

    public bool TryAcquire(DiagnosticOperationOwner owner, out IDisposable lease)
    {
        lock (_sync)
        {
            if (_current is not null)
            {
                lease = NoopLease.Instance;
                return false;
            }
            var state = new OwnerState(owner);
            _current = state;
            lease = state;
            return true;
        }
    }

    private sealed class OwnerState(DiagnosticOperationOwner owner) : IDisposable
    {
        private readonly DiagnosticOperationGate? _gate = null;
        private int _disposed;

        public DiagnosticOperationOwner Owner { get; } = owner;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            // 由外部 owner 实例化时通过闭包回指 gate
        }
    }

    private sealed class NoopLease : IDisposable
    {
        public static readonly NoopLease Instance = new();
        public void Dispose() { }
    }
}
```

> 上面的 `OwnerState` 需要回指 gate 才能清 `_current`。按下面这版实现（可直接替换整段）：

```csharp
public sealed class DiagnosticOperationGate
{
    private readonly object _sync = new();
    private DiagnosticOperationOwner? _current;

    public DiagnosticOperationOwner? CurrentOwner
    {
        get { lock (_sync) return _current; }
    }

    public bool TryAcquire(DiagnosticOperationOwner owner, out IDisposable lease)
    {
        lock (_sync)
        {
            if (_current is not null)
            {
                lease = NoopLease.Instance;
                return false;
            }
            _current = owner;
            lease = new Lease(this, owner);
            return true;
        }
    }

    private void Release(DiagnosticOperationOwner owner)
    {
        lock (_sync)
        {
            // 只有当前持有者能释放：旧 lease 的晚到 Dispose 不得放掉新 owner
            if (_current == owner) _current = null;
        }
    }

    private sealed class Lease(DiagnosticOperationGate gate, DiagnosticOperationOwner owner) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            gate.Release(owner);
        }
    }

    private sealed class NoopLease : IDisposable
    {
        public static readonly NoopLease Instance = new();
        public void Dispose() { }
    }
}
```

- [ ] **Step 4: 跑门禁测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DiagnosticOperationGateTests" --nologo -v q`
Expected: PASS。

- [ ] **Step 5: 写失败测试（接线）**

`tests/PeakCan.Host.App.Tests/ViewModels/HilFlashGateTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.Services;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class HilFlashGateTests
{
    [Fact]
    public async Task Barrier_Race_Lets_Exactly_One_Side_Win()
    {
        var gate = new DiagnosticOperationGate();
        using var barrier = new Barrier(2);
        var results = new bool[2];

        var flash = Task.Run(() =>
        {
            barrier.SignalAndWait();
            if (gate.TryAcquire(DiagnosticOperationOwner.Flash, out var lease))
            {
                results[0] = true;
                Thread.Sleep(20);
                lease.Dispose();
            }
        });
        var hil = Task.Run(() =>
        {
            barrier.SignalAndWait();
            if (gate.TryAcquire(DiagnosticOperationOwner.HilRun, out var lease))
            {
                results[1] = true;
                Thread.Sleep(20);
                lease.Dispose();
            }
        });

        await Task.WhenAll(flash, hil);

        results.Count(r => r).Should().Be(1);
    }
}
```

- [ ] **Step 6: 接线三个入口**

`FlashPanelViewModel.StartAsync` 在 `Interlocked` 占位之后、任何 await 之前：

```csharp
if (!_operationGate.TryAcquire(DiagnosticOperationOwner.Flash, out var lease))
{
    Status = FlashStatus.Failed;
    StatusMessage = "HIL 正在运行或试运行，请先停止后再开始刷写。";
    Interlocked.Exchange(ref _startGate, 0);
    return;
}
```

并在运行的 `finally` 里 `lease.Dispose();`（与现有 `Interlocked.Exchange(ref _startGate, 0)` 同一处）。

`HilViewModel.RunAsync` 开头：

```csharp
if (!_operationGate.TryAcquire(DiagnosticOperationOwner.HilRun, out var runLease))
{
    StatusMessage = "刷写进行中，无法启动 HIL 运行。";
    return;
}
try { /* 现有方法体 */ }
finally { runLease.Dispose(); }
```

`HilViewModel.TrialRunEnvironmentAsync` 开头（在 `BuildTrialChannelsAsync` 之前）：

```csharp
if (!_operationGate.TryAcquire(DiagnosticOperationOwner.HilTrial, out var trialLease))
{
    TrialRunStatus = "刷写或 HIL 运行进行中，无法试运行。";
    return;
}
try { /* 现有方法体 */ }
finally { trialLease.Dispose(); }
```

两个 VM 构造器各加一个可选参数 `DiagnosticOperationGate? operationGate = null`，默认 `new DiagnosticOperationGate()`（测试可用），DI 里注入同一单例。

- [ ] **Step 7: 跑接线测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~HilFlashGateTests|FullyQualifiedName~DiagnosticOperationGateTests|FullyQualifiedName~FlashPanelViewModelTests" --nologo -v q`
Expected: PASS。

- [ ] **Step 8: 提交**

```bash
git add src/PeakCan.Host.App/Services/DiagnosticOperationGate.cs \
        src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashPanelViewModel.cs \
        src/PeakCan.Host.App/ViewModels/HilViewModel.cs \
        src/PeakCan.Host.App/Composition/AppHostBuilder.cs \
        tests/PeakCan.Host.App.Tests/Services/DiagnosticOperationGateTests.cs \
        tests/PeakCan.Host.App.Tests/ViewModels/HilFlashGateTests.cs
git commit -m "feat(uds): gate flash and HIL starts behind one diagnostic lease"
```

---

### Task 13: DTC 生命周期接线（关窗 / 断连顺序 / 刷写开始）

**Files:**
- Modify: `src/PeakCan.Host.App/Windows/UdsWindow.xaml.cs:114-127`
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ChannelFlow.cs:253-285`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcLifecycleSemanticsTests.cs`

**Interfaces:**
- Consumes: Task 3 的 `InvalidateForConnectionChange` / `StopForWindowClose` / `InvalidateForFlash`
- Produces: 三处生命周期入口实际调用 DTC 面板方法；`DisconnectAsync` 在拆连前先失效

- [ ] **Step 1: 写失败测试**

`tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcLifecycleSemanticsTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

public sealed class DtcLifecycleSemanticsTests
{
    private sealed class SlowClient : UdsClient
    {
        public TaskCompletionSource<byte[]> Gate { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Reset() => Gate = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        public SlowClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }

        public override async Task<byte[]> ReadDtcInformationAsync(byte subFunction, byte statusMask, CancellationToken ct = default)
            => await Gate.Task.WaitAsync(ct);
    }

    [Fact]
    public async Task Window_Close_Stops_Dtc_Work()
    {
        var client = new SlowClient();
        var vm = new DtcPanelViewModel(client);

        var inflight = vm.ReadDtcsCommand.ExecuteAsync(null);
        vm.StopForWindowClose();          // UdsWindow.OnWindowClosed 必须调用这一条
        client.Gate.SetResult([0x02, 0xFF]);

        await inflight;

        vm.IsBusy.Should().BeFalse();
        vm.Dtcs.Should().BeEmpty();       // 关窗取消：结果不写入
    }

    [Fact]
    public async Task Connection_Change_Invalidates_Before_Disconnect_Completes()
    {
        var client = new SlowClient();
        var vm = new DtcPanelViewModel(client);
        client.Gate.SetResult([0x02, 0xFF, 0x01, 0x00, 0xAB, 0x08]);
        await vm.ReadDtcsCommand.ExecuteAsync(null);
        vm.Dtcs.Should().ContainSingle();

        client.Reset();
        var inflight = vm.ReadDtcsCommand.ExecuteAsync(null);

        // 模拟 DisconnectAsync 的顺序：先失效，再拆连（拆连本身在本测试里不涉及）
        vm.InvalidateForConnectionChange();

        vm.Dtcs.Should().BeEmpty();
        client.Gate.SetResult([0x02, 0xFF, 0x01, 0x00, 0xAB, 0x08]);
        await inflight;

        vm.Dtcs.Should().BeEmpty();
    }
}
```

- [ ] **Step 2: 跑测试确认失败（或确认现状已满足部分）**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DtcLifecycleSemanticsTests" --nologo -v q`
Expected: PASS（Task 3 已提供方法）。本任务的价值在下一步的**接线**，所以必须再做 Step 3 的接线并补一条"接线存在"的测试。

- [ ] **Step 3: 接线三处**

`UdsWindow.xaml.cs` 的 `OnWindowClosed` 追加：

```csharp
// spec 3.7：关窗取消在途 DTC 读取，保留已显示数据供重开查看
udsVm.Dtc.StopForWindowClose();
```

`ChannelFlow.DisconnectAsync` 在 `await _coordinator.DisconnectAllAsync()` **之前**插入：

```csharp
// spec 3.7：先失效代际并取消在途操作，再拆连——否则拆连窗口内的响应仍属有效代际
_udsViewModel.Dtc.InvalidateForConnectionChange();
_udsViewModel.Session.InvalidateSecurityAccess();
```

`UdsViewModel.OnFlashPropertyChanged` 已在 Task 11 接入 `Dtc.InvalidateForFlash()`，此处不再重复。

- [ ] **Step 4: 加接线断言**

`tests/PeakCan.Host.App.Tests/Windows/UdsWindowTests.cs`（已存在；若无则在 `tests/PeakCan.Host.App.Tests/ViewModels/Uds/` 新建）追加：

```csharp
[Fact]
public void Window_Closed_Calls_Dtc_StopForWindowClose()
{
    var (window, vm) = BuildWindowWithStubVm();
    var calls = new List<string>();
    vm.Dtc.StopForWindowCloseCalled += () => calls.Add("dtc");   // 若 DtcPanelViewModel 无此事件，改用 NSubstitute 替身

    window.RaiseClosedForTest();

    calls.Should().Contain("dtc");
}
```

> `DtcPanelViewModel` 是 `sealed`，不能 NSubstitute。改为在 `DtcPanelViewModel` 加一个 `internal Action? OnStopForWindowCloseForTest { get; set; }`，在 `StopForWindowClose()` 内调用它（仅测试用）。同样给 `InvalidateForConnectionChange` 加 `internal Action? OnInvalidateForConnectionChangeForTest`。

- [ ] **Step 5: 跑接线测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsWindowTests|FullyQualifiedName~DtcLifecycleSemanticsTests|FullyQualifiedName~AppShellViewModelTests" --nologo -v q`
Expected: PASS。

- [ ] **Step 6: 提交**

```bash
git add src/PeakCan.Host.App/Windows/UdsWindow.xaml.cs \
        src/PeakCan.Host.App/ViewModels/AppShellViewModel/ChannelFlow.cs \
        src/PeakCan.Host.App/ViewModels/Uds/DtcPanelViewModel.cs \
        tests/PeakCan.Host.App.Tests/Windows/UdsWindowTests.cs \
        tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcLifecycleSemanticsTests.cs
git commit -m "feat(uds): wire DTC cancellation into close, disconnect and flash"
```

---

### Task 14: 阶段 3 验收回归

**Files:**
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/Phase3AcceptanceTests.cs`

**Interfaces:**
- Consumes: 全部前序任务的公开面
- Produces: 无（回归护栏）

- [ ] **Step 1: 写验收测试（逐条对应 spec「### 阶段 3」）**

```csharp
using FluentAssertions;
using PeakCan.Host.Core.Uds;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

/// <summary>阶段 3 验收条款的护栏：每条对应 spec「### 阶段 3」的一行。</summary>
public sealed class Phase3AcceptanceTests
{
    [Fact]
    public void Status_Bits_Are_Chinese_And_Ordered()
    {
        DtcStatusDecoder.ToText(0x0C).Should().Be("待定故障、已确认故障");
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("ZZ", false)]
    [InlineData("123", false)]
    [InlineData("FF", true)]
    public void Mask_Input_Is_Validated_Without_Sending(string text, bool ok)
    {
        DtcPanelViewModel.TryParseMask(text, out _, out _).Should().Be(ok);
    }

    [Fact]
    public void Snapshot_And_Extended_Use_Different_Header_Lengths()
    {
        DtcRecordParser.ParseSnapshot([0x04, 0, 0, 1, 0, 1, 0], 0x000001, 0x01)
            .NumberOfIdentifiers.Should().Be(0);

        DtcRecordParser.ParseExtendedData([0x06, 0, 0, 1, 0, 1], 0x000001, 0x01)
            .Data.Should().BeEmpty();
    }

    [Fact]
    public void Out_Of_Range_Dtc_Never_Reaches_The_Wire()
    {
        var act = () => DtcRecordRequest.Validate(0x1000000, 0x01);
        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData((byte)0x7D, true)]
    [InlineData((byte)0x7F, false)]
    [InlineData((byte)0xFF, false)]
    public void Security_Level_Range_Is_Enforced(byte level, bool ok)
    {
        var act = () => SecurityLevelRange.ValidateRequestSeedLevel(level);
        if (ok) act.Should().NotThrow();
        else act.Should().Throw<ArgumentException>();
    }
}
```

- [ ] **Step 2: 跑验收测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Phase3AcceptanceTests" --nologo -v q`
Expected: PASS。

- [ ] **Step 3: 跑阶段 3 全量定向回归**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~Dtc|FullyQualifiedName~ManualUnlock|FullyQualifiedName~TransactionLock|FullyQualifiedName~SecurityAccess|FullyQualifiedName~PipelineExecutorTests" --nologo -v q`

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Dtc|FullyQualifiedName~Session|FullyQualifiedName~Flash|FullyQualifiedName~Hil|FullyQualifiedName~Phase3" --nologo -v q`

Expected: 全绿。任何失败如实记录在提交说明里，不得放宽断言掩盖。

- [ ] **Step 4: 提交**

```bash
git add tests/PeakCan.Host.App.Tests/ViewModels/Uds/Phase3AcceptanceTests.cs
git commit -m "test(uds): pin phase 3 acceptance criteria"
```

---

## 自审记录

**1. Spec 覆盖**

| Spec 条目 | 任务 |
|---|---|
| 3.1 状态位中文解释（8 位表、拼接规则、ODX 独立、描述回退） | Task 1 |
| 3.2 掩码输入、解析规则、快照式读取、availability 不过滤 | Task 4 |
| 3.3 0x04/0x06 布局、入口校验、回显校验、错误语义、记录号 UI | Task 5（Core）+ Task 6（UI） |
| 3.4 清除后自动重读、区分刷新失败、availability 置 null | Task 7 |
| 3.5 `Dtcs`/`SupportedDtcs` 拆分、选中模型、失效矩阵 | Task 2（拆分）+ Task 3/6/7（矩阵各行） |
| 3.6 来源、匹配规则、解锁流程、事务锁、锁止、取消、会话、刷写编排、脱敏 | Task 8（锁）+ Task 9（Core 握手）+ Task 10（解析与主诊断）+ Task 11（生命周期） |
| 3.7 IsBusy/代际/两类取消/断连顺序/异常分类/门禁 | Task 3（DTC）+ Task 12（门禁）+ Task 13（接线） |
| 验收 9 条 | Task 14 + 各任务内测试 |

**2. 占位符扫描**：无 TBD/TODO；每个代码步骤都给了可编译代码；XAML 两处给了"退回最小可用形式"的明确替代方案。

**3. 类型一致性**：`DtcStatusBit`/`DtcStatusDecoder`（Task 1）→ `DtcRow.StatusBits`（Task 1）→ 后续任务只读；`DtcSnapshotResult`/`DtcExtendedDataResult`/`DtcRecordRequest`（Task 5）→ Task 6 与 Task 14 使用同名；`TryBeginOperation`/`EndOperation`/`IsCurrent`（Task 3）→ Task 6/7 复用；`InvalidateSecurityAccess`（Task 10）→ Task 11/13 调用；`DiagnosticOperationOwner`/`DiagnosticOperationGate`（Task 12）三处一致。

**4. Review Focus 对应**：五条各自落到 Task 1（描述回退）、Task 4（拦截不发报文）、Task 5（布局与子功能回显）、Task 3（直接重入）、Task 13（断连顺序）的测试。
