using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Infrastructure.Cli;
using Xunit;

namespace PeakCan.Host.Cli.Tests;

public class CliArgsParserTests
{
    [Theory]
    [InlineData("--dbc")]
    [InlineData("--trace")]
    [InlineData("--suite")]
    [InlineData("--output")]
    [InlineData("--format")]
    [InlineData("--hw")]
    [InlineData("--ecu")]
    [InlineData("--matrix")]
    [InlineData("--uds-req")]
    [InlineData("--uds-resp")]
    [InlineData("--import-odx")]
    [InlineData("--ecu-name")]
    [InlineData("--import-uds-req")]
    [InlineData("--import-uds-resp")]
    [InlineData("--export-frames")]
    [InlineData("--generator-dir")]
    [InlineData("--gateway")]
    [InlineData("--offline-scenario")]
    public void Parse_ValueOption_AtEnd_ThrowsArgumentException_WithOptionName(string option)
    {
        var ex = Assert.Throws<ArgumentException>(() => CliArgsParser.Parse(new[] { option }));
        Assert.Contains(option, ex.Message);
    }

    [Fact]
    public void Parse_InvalidFormat_ThrowsArgumentException()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            CliArgsParser.Parse(With("--hw", "USB1", "--format", "htl")));
        Assert.Contains("Unsupported --format", ex.Message);
    }

    [Fact]
    public void Parse_InvalidUdsId_ThrowsArgumentException()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            CliArgsParser.Parse(With("--hw", "USB1", "--uds-req", "not-a-number")));
        Assert.Contains("--uds-req", ex.Message);
    }

    private static readonly string[] _baseArgs = { "--dbc", "x.dbc", "--suite", "y.json" };
    private static readonly string[] _rawArgs = { "--suite", "raw.json", "--trace", "raw.asc" };

    private static string[] With(params string[] extra) => _baseArgs.Concat(extra).ToArray();

    [Fact]
    public void Parse_HwOnly_NoTrace_Succeeds()
    {
        var cli = CliArgsParser.Parse(With("--hw", "USB1"));
        Assert.Equal("USB1", cli.HardwareChannel);
        Assert.Null(cli.TracePath);
    }

    [Fact]
    public void Parse_RawFrameRun_AllowsOmittedDbc()
    {
        var cli = CliArgsParser.Parse(_rawArgs);

        Assert.Null(cli.DbcPath);
        Assert.Equal("raw.asc", cli.TracePath);
    }

    // 2026-09-07 backlog §9 1.7.6：seed-key 算法 DLL 参数
    [Fact]
    public void Parse_KeyDll_RoundTrips()
    {
        var cli = CliArgsParser.Parse(With("--hw", "USB1", "--key-dll", @"C:\oem\GenerateKey.dll"));
        Assert.Equal(@"C:\oem\GenerateKey.dll", cli.KeyDllPath);
    }

    [Fact]
    public void Parse_NoKeyDll_DefaultsNull()
    {
        var cli = CliArgsParser.Parse(With("--hw", "USB1"));
        Assert.Null(cli.KeyDllPath);
    }

    [Fact]
    public void Parse_KeyDll_AtEnd_ThrowsArgumentException_WithOptionName()
    {
        var ex = Assert.Throws<ArgumentException>(() => CliArgsParser.Parse(With("--key-dll")));
        Assert.Contains("--key-dll", ex.Message);
    }

    // M3.4（spec Phase 3）：--key-algorithm 内置算法选择
    [Fact]
    public void Parse_KeyAlgorithm_Builtin_RoundTrips()
    {
        var cli = CliArgsParser.Parse(With("--hw", "USB1", "--key-algorithm", "builtin"));
        Assert.Equal("builtin", cli.KeyAlgorithm);
    }

    [Fact]
    public void Parse_NoKeyAlgorithm_DefaultsNull()
    {
        var cli = CliArgsParser.Parse(With("--hw", "USB1"));
        Assert.Null(cli.KeyAlgorithm);
    }

    [Fact]
    public void Parse_KeyAlgorithm_AtEnd_ThrowsArgumentException_WithOptionName()
    {
        var ex = Assert.Throws<ArgumentException>(() => CliArgsParser.Parse(With("--key-algorithm")));
        Assert.Contains("--key-algorithm", ex.Message);
    }

    [Fact]
    public void Parse_TraceOnly_NoHw_Succeeds()
    {
        var cli = CliArgsParser.Parse(With("--trace", "x.asc"));
        Assert.Equal("x.asc", cli.TracePath);
        Assert.Null(cli.HardwareChannel);
    }

    [Fact]
    public void Parse_BothHwAndTrace_Throws()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            CliArgsParser.Parse(With("--hw", "USB1", "--trace", "x.asc")));
        Assert.Contains("Cannot use --trace and --hw", ex.Message);
    }

    [Fact]
    public void Parse_NeitherHwNorTraceNorEcu_Throws()
    {
        var ex = Assert.Throws<ArgumentException>(() => CliArgsParser.Parse(_baseArgs));
        Assert.Contains("Must specify --trace, --hw, --ecu, or --matrix", ex.Message);
    }

    [Fact]
    public void Parse_UdsReqHex_Succeeds()
    {
        var cli = CliArgsParser.Parse(With("--hw", "USB1", "--uds-req", "0x7DF"));
        Assert.Equal(0x7DFu, cli.UdsRequestId);
    }

    [Fact]
    public void Parse_UdsReqDecimal_Succeeds()
    {
        var cli = CliArgsParser.Parse(With("--hw", "USB1", "--uds-req", "2015"));
        Assert.Equal(0x7DFu, cli.UdsRequestId); // 2015 decimal = 0x7DF hex
    }

    // --- Phase 3: --ecu flag tests ---

    [Fact]
    public void Parse_EcuFlag_Succeeds()
    {
        var cli = CliArgsParser.Parse(With("--ecu", "bms_sim.json"));
        Assert.Equal("bms_sim.json", cli.EcuScriptPath);
        Assert.Null(cli.HardwareChannel);
        Assert.Null(cli.TracePath);
    }

    [Fact]
    public void Parse_EcuAndHw_AreMutuallyExclusive()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            CliArgsParser.Parse(With("--ecu", "bms_sim.json", "--hw", "USB1")));
        Assert.Contains("Cannot use --ecu and --hw", ex.Message);
    }

    [Fact]
    public void Parse_EcuDefaultsNull()
    {
        var cli = CliArgsParser.Parse(With("--hw", "USB1"));
        Assert.Null(cli.EcuScriptPath);
    }

    [Fact]
    public void Parse_OfflineScenario_RequiresVirtualEcuAndRoundTrips()
    {
        var cli = CliArgsParser.Parse(With("--ecu", "bms_sim.json", "--offline-scenario", "offline.json"));
        Assert.Equal("offline.json", cli.OfflineScenarioPath);
    }

    [Fact]
    public void Parse_OfflineScenario_RejectsHardwareRun()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            CliArgsParser.Parse(With("--hw", "USB1", "--offline-scenario", "offline.json")));
        Assert.Contains("requires a normal --ecu", ex.Message);
    }

    // --- Phase 3 Sprint 6: --matrix flag tests ---

    [Fact]
    public void Parse_MatrixFlag_Succeeds()
    {
        var cli = CliArgsParser.Parse(With("--matrix", "powertrain.json"));
        Assert.Equal("powertrain.json", cli.MatrixPath);
        Assert.Null(cli.EcuScriptPath);
        Assert.Null(cli.HardwareChannel);
    }

    [Fact]
    public void Parse_MatrixAndEcu_AreMutuallyExclusive()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            CliArgsParser.Parse(With("--matrix", "powertrain.json", "--ecu", "bms_sim.json")));
        Assert.Contains("Cannot use --matrix and --ecu", ex.Message);
    }

    // --- Phase 7 Unit D: --gateway flag tests ---

    [Fact]
    public void Parse_GatewayPath_Succeeds()
    {
        var cli = CliArgsParser.Parse(With("--hw", "USB1", "--gateway", "gateway.json"));
        Assert.Equal("gateway.json", cli.GatewayPath);
    }

    [Fact]
    public void Parse_NoGateway_DefaultsNull()
    {
        var cli = CliArgsParser.Parse(With("--hw", "USB1"));
        Assert.Null(cli.GatewayPath);
    }
}

