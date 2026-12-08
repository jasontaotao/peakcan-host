// v3.50.2 PATCH (after user screenshot): Δ column showed "—" even
// when BlueLatestValue was set. Root cause: DeltaValue is a computed
// property; WPF DataGrid only re-reads it when PropertyChanged fires
// for "DeltaValue". The BlueLatestValue setter raised PropertyChanged
// for "BlueLatestValue" only — DataGrid never re-evaluated Δ.
//
// Fix: both LatestValue + BlueLatestValue setters raise
// PropertyChanged("DeltaValue") after the value mutation.
//
// This test pins that contract so a future refactor that drops the
// OnPropertyChanged(nameof(DeltaValue)) call gets caught here.
using System.ComponentModel;
using FluentAssertions;
using PeakCan.Host.App.ViewModels;
using PeakCan.HIL.Core.Dbc;
using Xunit;
using DbcValueType = PeakCan.HIL.Core.Dbc.ValueType;

namespace PeakCan.Host.App.Tests.ViewModels;

public class WatchedSignalRowTests
{
    [Fact]
    public void SettingBlueLatestValue_RaisesPropertyChanged_ForDeltaValue()
    {
        var row = new WatchedSignalRow(
            canIdHex: "0x100",
            messageName: "Msg",
            signalName: "Sig",
            unit: "bit",
            sourceId: null);

        // Prime LatestValue so the Δ formula has a real number on one side.
        row.LatestValue = 10.0;

        var raised = new List<string?>();
        ((INotifyPropertyChanged)row).PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        row.BlueLatestValue = 12.0;

        raised.Should().Contain(nameof(WatchedSignalRow.DeltaValue),
            "setting BlueLatestValue must raise PropertyChanged(\"DeltaValue\") " +
            "so the watch list Δ column re-binds. Without this, Δ shows \"—\" " +
            "forever even when both anchor and blue-anchor are set.");
        raised.Should().Contain(nameof(WatchedSignalRow.BlueLatestValue));
    }

    [Fact]
    public void SettingLatestValue_RaisesPropertyChanged_ForDeltaValue()
    {
        var row = new WatchedSignalRow(
            canIdHex: "0x100",
            messageName: "Msg",
            signalName: "Sig",
            unit: "bit",
            sourceId: null);

        row.BlueLatestValue = 12.0;

        var raised = new List<string?>();
        ((INotifyPropertyChanged)row).PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        row.LatestValue = 10.0;

        raised.Should().Contain(nameof(WatchedSignalRow.DeltaValue),
            "setting LatestValue must also raise PropertyChanged(\"DeltaValue\") " +
            "so green-anchor drag refreshes Δ too");
    }

    // v3.50.7 PATCH (after user screenshot of B2V_Ucel1_N showing Δ=-0.007
    // when Latest/Blue displayed 3.395/3.346): Δ display in the watch list
    // binds to the string property DeltaText, not the double DeltaValue.
    // v3.50.2 PATCH added INPC for DeltaValue but not DeltaText (which did
    // not exist then). v3.50.5 PATCH added DeltaText but did not extend
    // the INPC. v3.50.7 PATCH closes this gap so Δ re-evaluates when
    // either anchor moves.
    [Fact]
    public void SettingLatestValue_RaisesPropertyChanged_ForDeltaText()
    {
        var row = new WatchedSignalRow(
            canIdHex: "0x100", messageName: "Msg", signalName: "Sig",
            unit: "bit", sourceId: null);

        row.BlueLatestValue = 12.0;

        var raised = new List<string?>();
        ((INotifyPropertyChanged)row).PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        row.LatestValue = 10.0;

        raised.Should().Contain(nameof(WatchedSignalRow.DeltaText),
            "setting LatestValue must also raise PropertyChanged(\"DeltaText\") " +
            "so the XAML-bound Δ column re-reads. Without this, Δ renders " +
            "the value computed BEFORE this setter call, which can desync " +
            "from Latest/Blue by a full anchor-drag interval. (User screenshot " +
            "2026-07-16: B2V_Ucel1_N displayed Latest=3.395, Blue=3.346, Δ=-0.007 " +
            "where the true diff was 0.049 — stale DeltaText from a prior " +
            "BlueLatestValue setter call.)");
    }

    [Fact]
    public void SettingBlueLatestValue_RaisesPropertyChanged_ForDeltaText()
    {
        var row = new WatchedSignalRow(
            canIdHex: "0x100", messageName: "Msg", signalName: "Sig",
            unit: "bit", sourceId: null);

        row.LatestValue = 10.0;

        var raised = new List<string?>();
        ((INotifyPropertyChanged)row).PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        row.BlueLatestValue = 12.0;

        raised.Should().Contain(nameof(WatchedSignalRow.DeltaText),
            "setting BlueLatestValue must also raise PropertyChanged(\"DeltaText\")");
    }

    [Fact]
    public void DeltaValue_Is_NaN_When_Either_Side_Is_NaN()
    {
        var row = new WatchedSignalRow(
            canIdHex: "0x100",
            messageName: "Msg",
            signalName: "Sig",
            unit: "bit",
            sourceId: null);

        // Both NaN initially
        row.DeltaValue.Should().Be(double.NaN);

        // v3.62.0: Delta = BlueLatestValue - GreenAnchorValue (not LatestValue).
        // Setting LatestValue no longer affects DeltaValue.
        row.GreenAnchorValue = 5.0;
        row.DeltaValue.Should().Be(double.NaN, "BlueLatestValue still NaN");

        row.BlueLatestValue = 8.0;
        row.DeltaValue.Should().Be(3.0, "8 - 5 = 3");
    }

    [Fact]
    public void DeltaValue_Recomputes_On_Subsequent_Sets()
    {
        var row = new WatchedSignalRow(
            canIdHex: "0x100",
            messageName: "Msg",
            signalName: "Sig",
            unit: "bit",
            sourceId: null)
        { GreenAnchorValue = 10.0, BlueLatestValue = 20.0 };

        row.DeltaValue.Should().Be(10.0);

        row.BlueLatestValue = 30.0;
        row.DeltaValue.Should().Be(20.0, "after BlueLatestValue change, Δ re-reads = 30 - 10");

        row.GreenAnchorValue = 25.0;
        row.DeltaValue.Should().Be(5.0, "after GreenAnchorValue change, Δ re-reads = 30 - 25");
    }
}

// v3.50.5 PATCH: WatchedSignalRow.LatestText — DBC VAL_ table text preferred
// over F2 numeric when Signal+Dbc are set; falls back to F2 numeric when no
// ValueTableName. Sister of v3.50.2 Δ notification tests in the parent class.
public class WatchedSignalRowTextTests
{
    private static readonly string FixturePath = System.IO.Path.Combine(
        AppContext.BaseDirectory,
        "..", "..", "..", "..", "PeakCan.Host.Core.Tests", "Dbc", "Fixtures",
        "sample-with-val.dbc");

    private static DbcDocument LoadFixture()
    {
        var absPath = System.IO.Path.GetFullPath(FixturePath);
        var text = System.IO.File.ReadAllText(absPath);
        var r = DbcParser.Parse(text);
        if (!r.IsSuccess)
        {
            throw new Xunit.Sdk.XunitException(
                $"Parse failed: code={r.Error!.Code} message={r.Error.Message}");
        }
        return r.Value!;
    }

    [Fact]
    public void LatestText_ReturnsEnumText_WhenMapped()
    {
        var doc = LoadFixture();
        var sig = doc.MessagesById[256].Signals[0]; // SigA, ValueTableName="SigA"
        var row = new WatchedSignalRow("0x100", "MsgA", "SigA", "bit");
        row.Signal = sig;
        row.Dbc = doc;
        row.LatestValue = 2.0; // SigA[2] -> "Two"
        row.LatestText.Should().Be("Two");
    }

    [Fact]
    public void LatestText_ReturnsNumeric_WhenNotMapped()
    {
        // Build a Signal without ValueTableName.
        // v3.50.6: factor=0.01 → 2 decimal digits so the assertion matches
        // the factor-derived precision (sister of WatchedSignalRowPrecisionTests).
        // Factor=1.0 would now correctly render as "1" (0 digits), which is the
        // new contract per SignalFormatter.ResolveDecimalDigits.
        var sigBare = new Signal(
            Name: "BareSig", StartBit: 0, Length: 8,
            Order: ByteOrder.LittleEndian, ValueType: DbcValueType.Unsigned,
            Factor: 0.01, Offset: 0.0, Min: 0, Max: 255, Unit: "",
            Receivers: Array.Empty<string>(), ValueTableName: null);
        var row = new WatchedSignalRow("0x100", "MsgA", "BareSig", "bit");
        row.Signal = sigBare;
        row.LatestValue = 1.23;
        row.LatestText.Should().Be("1.23");
    }
}

// v3.50.6 PATCH: factor-derived precision replaces hard-coded F2.
// Sister pattern of WatchedSignalRowTextTests (v3.50.5).
public class WatchedSignalRowPrecisionTests
{
    [Fact]
    public void LatestText_UsesFactorDigits_WhenSignalBound()
    {
        // factor=0.001 signal (sister of B2V_Ucel1_N screenshot case).
        var sig = new Signal(
            Name: "SigB", StartBit: 0, Length: 16,
            Order: ByteOrder.LittleEndian, ValueType: DbcValueType.Unsigned,
            Factor: 0.001, Offset: 0.0, Min: 0, Max: 65.535, Unit: "V",
            Receivers: Array.Empty<string>(), ValueTableName: null);
        var row = new WatchedSignalRow("0x200", "MsgB", "SigB", "V")
        {
            Signal = sig
        };
        row.LatestValue = 3.353;
        row.LatestText.Should().Be("3.353", "factor=0.001 → 3 decimal digits, NOT F2-truncated 3.35");
    }

    [Fact]
    public void DeltaText_UsesFactorDigits_ForDelta()
    {
        var sig = new Signal(
            Name: "SigB", StartBit: 0, Length: 16,
            Order: ByteOrder.LittleEndian, ValueType: DbcValueType.Unsigned,
            Factor: 0.001, Offset: 0.0, Min: 0, Max: 65.535, Unit: "V",
            Receivers: Array.Empty<string>(), ValueTableName: null);
        // v3.62.0: Delta = BlueLatestValue - GreenAnchorValue (not LatestValue).
        var row = new WatchedSignalRow("0x200", "MsgB", "SigB", "V")
        {
            Signal = sig,
            GreenAnchorValue = 3.350,
            BlueLatestValue = 3.353
        };
        row.DeltaText.Should().Be("0.003", "Δ uses same factor-derived precision as signal: 0.003 not 0.00");
    }

    /// <summary>
    /// 空列表提示行的提示语存在 MessageName 里（EnsurePlaceholderRow），
    /// DisplayName 必须把它接出来，否则界面上是空白——两列分别绑
    /// CanIdHex（显示「—」）与 DisplayName（空串），提示语从来没显示过。
    /// </summary>
    [Fact]
    public void DisplayName_Shows_Placeholder_Hint()
    {
        var placeholder = new WatchedSignalRow(
            canIdHex: "—",
            messageName: "(no signals in watch list — click + Add to watch…)",
            signalName: "",
            unit: "",
            isPlaceholder: true);

        placeholder.DisplayName.Should().Be(
            "(no signals in watch list — click + Add to watch…)");
    }

    [Fact]
    public void DisplayName_For_Real_Row_Is_SignalName()
    {
        var row = new WatchedSignalRow("0x100", "M_RPM", "RPM", "rpm");

        row.DisplayName.Should().Be("RPM",
            "真实行显示信号名，提示语逻辑不能漏到正常行上");
    }

    [Fact]
    public void DisplayName_Prefers_Alias_On_Placeholder_Too()
    {
        var placeholder = new WatchedSignalRow(
            "—", "(hint)", "", "", isPlaceholder: true) { Alias = "别名" };

        placeholder.DisplayName.Should().Be("别名");
    }
}