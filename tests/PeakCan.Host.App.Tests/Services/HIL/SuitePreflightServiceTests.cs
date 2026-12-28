using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;
using PeakCan.HIL.Core.HIL.Environment;
using PeakCan.HIL.Core.HIL.Serialization;
using PeakCan.Host.App.Services.HilPreflight;
using System.IO;
using Xunit;

namespace PeakCan.Host.App.Tests.ServicesSuitePreflight;

public sealed class SuitePreflightServiceTests
{
    private readonly SuitePreflightService _service = new(NullLogger<SuitePreflightService>.Instance);

    [Fact]
    public async Task BadJson_ReturnsCriticalWithLineNumber()
    {
        var suite = WriteFile(".suite.json", "{ not json");

        var result = await _service.RunAsync(Request(suite));

        Assert.True(result.HasCritical);
        Assert.Contains(result.Issues, i => i.Severity == PreflightSeverity.Critical && i.Message.Contains('行'));
    }

    [Fact]
    public async Task MissingSuiteOrDbc_ReturnsCritical()
    {
        var result = await _service.RunAsync(new HilPreflightRequest(
            @"C:\missing.suite.json", @"C:\missing.dbc", null, null, null, null, HilMode.TraceReplay));

        Assert.True(result.HasCritical);
        Assert.Contains(result.Issues, i => i.Message.Contains("Suite"));
        Assert.Contains(result.Issues, i => i.Message.Contains("DBC"));
    }

    [Fact]
    public async Task ModeSpecificPath_Missing_ReturnsCritical()
    {
        var suite = WriteValidSuite();
        var result = await _service.RunAsync(new HilPreflightRequest(
            suite, WriteFile(".dbc", "Version \"\""), null, null, null, null, HilMode.TraceReplay));

        Assert.True(result.HasCritical);
        Assert.Contains(result.Issues, i => i.Message.Contains("Trace"));
    }

    [Fact]
    public async Task DanglingEnvironmentChannel_ReturnsCritical()
    {
        var suite = WriteValidSuite("""
        "environment":[{"name":"T","identity":{"kind":"rawCan"},"channel":"bus-a"}]
        """);
        var result = await _service.RunAsync(Request(suite));

        Assert.True(result.HasCritical);
        Assert.Contains(result.Issues, i => i.Message.Contains("bus-a"));
    }

    [Fact]
    public async Task DuplicateOrInvalidChannelDeclaration_ReturnsCritical()
    {
        var suite = WriteValidSuite("""
        "channels":[{"name":"bus-a"},{"name":"bus-a"}]
        """);
        var result = await _service.RunAsync(Request(suite));

        Assert.True(result.HasCritical);
        Assert.Contains(result.Issues, i => i.Message.Contains("重复"));
    }

    [Fact]
    public async Task ValidSuite_ReturnsNoCritical()
    {
        var suite = WriteValidSuite();
        var result = await _service.RunAsync(Request(suite));

        Assert.False(result.HasCritical);
    }

    [Fact]
    public async Task Raw_Frame_Case_Without_Dbc_Is_Runnable()
    {
        var testCase = new TestCase("raw", "raw", "", null,
            [
                TestCaseStep.Create(new AssertNoFrameStep(
                    new CanId(0x100, FrameFormat.Standard), "1"))
            ], null, []);
        var suite = WriteSuite(new TestSuite("S", [testCase], [], [], new TestSuiteConfig()));

        var result = await _service.RunAsync(new HilPreflightRequest(
            suite, null, WriteFile(".asc", ""), null, null, null, HilMode.TraceReplay,
            SelectedCaseNames: ["raw"]));

        Assert.False(result.HasCritical);
        Assert.DoesNotContain(result.Issues, i => i.Code.StartsWith("DBC_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Nested_Signal_Case_Without_Dbc_Identifies_Case_Channel_And_Path()
    {
        var signal = TestCaseStep.Create(new AssertSignalWithinStep("M.S", "1", "0", "1")
        {
            TargetChannel = "bus-b",
        });
        var loop = TestCaseStep.Create(new LoopStep("0", "0", "1", [signal]));
        var root = TestCaseStep.Create(new IfStep("true", [loop]));
        var testCase = new TestCase("signal-case", "signal-case", "", null, [root], null, []);
        var suite = WriteSuite(new TestSuite("S", [testCase], [], [], new TestSuiteConfig(),
            Channels:
            [
                new ChannelConfig("bus-a", "USB1", BaudRate.Can500kbps, false),
                new ChannelConfig("bus-b", "USB2", BaudRate.Can500kbps, false),
            ]));

        var result = await _service.RunAsync(new HilPreflightRequest(
            suite, null, WriteFile(".asc", ""), null, null, null, HilMode.TraceReplay,
            SelectedCaseNames: ["signal-case"]));

        var issue = Assert.Single(result.Issues, i => i.Code == "DBC_REQUIRED");
        Assert.Equal("signal-case", issue.CaseName);
        Assert.Equal("bus-b", issue.ChannelName);
        Assert.Equal("0.0.0", issue.StepPath);
    }

    [Fact]
    public async Task Unselected_Signal_Case_Does_Not_Block_Raw_Case()
    {
        var raw = new TestCase("raw", "raw", "", null,
            [TestCaseStep.Create(new AssertNoFrameStep(new CanId(0x100, FrameFormat.Standard), "1"))], null, []);
        var signal = new TestCase("signal", "signal", "", null,
            [TestCaseStep.Create(new AssertSignalStep("M.S", "1", "0"))], null, []);
        var suite = WriteSuite(new TestSuite("S", [raw, signal], [], [], new TestSuiteConfig()));

        var result = await _service.RunAsync(new HilPreflightRequest(
            suite, null, WriteFile(".asc", ""), null, null, null, HilMode.TraceReplay,
            SelectedCaseNames: ["raw"]));

        Assert.False(result.HasCritical);
    }

    [Fact]
    public async Task Configured_Missing_Dbc_Is_Critical_Even_When_Not_Required()
    {
        var testCase = new TestCase("raw", "raw", "", null,
            [TestCaseStep.Create(new AssertNoFrameStep(new CanId(0x100, FrameFormat.Standard), "1"))], null, []);
        var suite = WriteSuite(new TestSuite("S", [testCase], [], [], new TestSuiteConfig()));

        var result = await _service.RunAsync(new HilPreflightRequest(
            suite, @"C:\missing-optional.dbc", WriteFile(".asc", ""), null, null, null,
            HilMode.TraceReplay, SelectedCaseNames: ["raw"]));

        Assert.True(result.HasCritical);
        Assert.Contains(result.Issues, i => i.Code == "DBC_NOT_FOUND");
    }

    [Fact]
    public async Task Signal_Not_In_Dbc_Is_Critical()
    {
        var dbc = WriteFile(".dbc", """
            VERSION "1.0";
            NS_ :
            BS_:
            BU_: ECU
            BO_ 256 Msg: 8 ECU
             SG_ Present : 0|8@1+ (1,0) [0|255] "" ECU
            """);
        var testCase = new TestCase("signal", "signal", "", null,
            [TestCaseStep.Create(new AssertSignalStep("Msg.Missing", "1", "0"))], null, []);
        var suite = WriteSuite(new TestSuite("S", [testCase], [], [], new TestSuiteConfig()));

        var result = await _service.RunAsync(new HilPreflightRequest(
            suite, dbc, WriteFile(".asc", ""), null, null, null, HilMode.TraceReplay,
            SelectedCaseNames: ["signal"]));

        Assert.Contains(result.Issues, i => i.Code == "DBC_SIGNAL_NOT_FOUND");
    }

    [Fact]
    public async Task Dynamic_Signal_Name_Is_Warning_Not_Critical()
    {
        var testCase = new TestCase("dynamic", "dynamic", "", null,
            [TestCaseStep.Create(new AssertSignalStep("${signal.M.S}", "1", "0"))], null, []);
        var suite = WriteSuite(new TestSuite("S", [testCase], [], [], new TestSuiteConfig()));

        var result = await _service.RunAsync(new HilPreflightRequest(
            suite, null, WriteFile(".asc", ""), null, null, null, HilMode.TraceReplay,
            SelectedCaseNames: ["dynamic"]));

        Assert.Contains(result.Issues, i => i.Code == "DBC_DYNAMIC_REQUIREMENT" &&
                                            i.Severity == PreflightSeverity.Warning);
    }

    [Fact]
    public async Task Environment_DbcSignalsSource_Requires_Dbc_Even_When_Raw_Case_Selected()
    {
        var raw = new TestCase("raw", "raw", "", null,
            [TestCaseStep.Create(new AssertNoFrameStep(new CanId(0x100, FrameFormat.Standard), "1"))], null, []);
        var node = new RestbusNode
        {
            Name = "Env",
            Identity = new RawCanNodeIdentity(),
            Messages =
            [
                new NodeMessage(new CanMessageRef(0x100, false), 10, new DbcSignalsSource("Msg"))
            ],
        };
        var suite = WriteSuite(new TestSuite("S", [raw], [], [], new TestSuiteConfig(),
            Environment: [node]));

        var result = await _service.RunAsync(new HilPreflightRequest(
            suite, null, WriteFile(".asc", ""), null, null, null, HilMode.TraceReplay,
            SelectedCaseNames: ["raw"]));

        Assert.Contains(result.Issues, i => i.Code == "DBC_REQUIRED" && i.Message.Contains("Env"));
    }

    [Fact]
    public async Task InjectFault_Without_Verification_Is_Warning()
    {
        var inject = new InjectFaultStep(
            new CanId(0x100, FrameFormat.Standard),
            PeakCan.HIL.Core.HIL.Contracts.FaultType.Drop,
            "1", "0", null, 0, "f1");
        var testCase = new TestCase("fault", "fault", "", null,
            [TestCaseStep.Create(inject)], null, []);
        var suite = WriteSuite(new TestSuite("S", [testCase], [], [], new TestSuiteConfig()));

        var result = await _service.RunAsync(new HilPreflightRequest(
            suite, null, WriteFile(".asc", ""), null, null, null, HilMode.TraceReplay,
            SelectedCaseNames: ["fault"]));

        Assert.Contains(result.Issues, i => i.Code == "FAULT_WITHOUT_VERIFICATION" &&
                                            i.Severity == PreflightSeverity.Warning);
    }

    [Fact]
    public async Task FixedHex_Environment_With_SetSignalAction_Does_Not_Require_Dbc()
    {
        var raw = new TestCase("raw", "raw", "", null,
            [TestCaseStep.Create(new AssertNoFrameStep(new CanId(0x100, FrameFormat.Standard), "1"))], null, []);
        var node = new RestbusNode
        {
            Name = "Env",
            Identity = new RawCanNodeIdentity(),
            Messages =
            [
                new NodeMessage(new CanMessageRef(0x100, false), 10, new FixedHexSource("00"))
            ],
            Rules =
            [
                new ResponseRule(
                    new CanMessageRef(0x100, false),
                    null,
                    new SetSignalAction("Msg", "Sig", 1),
                    0)
            ],
        };
        var suite = WriteSuite(new TestSuite("S", [raw], [], [], new TestSuiteConfig(), Environment: [node]));

        var result = await _service.RunAsync(new HilPreflightRequest(
            suite, null, WriteFile(".asc", ""), null, null, null, HilMode.TraceReplay,
            SelectedCaseNames: ["raw"]));

        Assert.DoesNotContain(result.Issues, i => i.Code == "DBC_REQUIRED");
    }

    [Fact]
    public async Task Missing_Message_Is_Critical_And_Matching_Dbc_Is_Clean()
    {
        var dbc = WriteFile(".dbc", """
            VERSION "1.0";
            NS_ :
            BS_:
            BU_: ECU
            BO_ 256 Msg: 8 ECU
             SG_ Present : 0|8@1+ (1,0) [0|255] "" ECU
            """);
        var missing = new TestCase("missing", "missing", "", null,
            [TestCaseStep.Create(new AssertSignalStep("Other.Present", "1", "0"))], null, []);
        var matching = new TestCase("matching", "matching", "", null,
            [TestCaseStep.Create(new AssertSignalStep("Msg.Present", "1", "0"))], null, []);
        var suite = WriteSuite(new TestSuite("S", [missing, matching], [], [], new TestSuiteConfig()));

        var missingResult = await _service.RunAsync(new HilPreflightRequest(
            suite, dbc, WriteFile(".asc", ""), null, null, null, HilMode.TraceReplay,
            SelectedCaseNames: ["missing"]));
        var matchingResult = await _service.RunAsync(new HilPreflightRequest(
            suite, dbc, WriteFile(".asc", ""), null, null, null, HilMode.TraceReplay,
            SelectedCaseNames: ["matching"]));

        Assert.Contains(missingResult.Issues, i => i.Code == "DBC_MESSAGE_NOT_FOUND");
        Assert.False(matchingResult.HasCritical);
    }

    [Fact]
    public async Task Channel_Override_Binding_Is_Used_For_Signal_Case()
    {
        var dbc = WriteFile(".dbc", """
            VERSION "1.0";
            NS_ :
            BS_:
            BU_: ECU
            BO_ 256 Msg: 8 ECU
             SG_ Present : 0|8@1+ (1,0) [0|255] "" ECU
            """);
        var step = TestCaseStep.Create(new AssertSignalWithinStep("Msg.Present", "1", "0", "1")
        {
            TargetChannel = "bus-b",
        });
        var testCase = new TestCase("signal", "signal", "", null, [step], null, []);
        var suite = WriteSuite(new TestSuite("S", [testCase], [], [], new TestSuiteConfig(),
            Channels:
            [
                new ChannelConfig("bus-a", "USB1", BaudRate.Can500kbps, false),
                new ChannelConfig("bus-b", "USB2", BaudRate.Can500kbps, false),
            ]));

        var result = await _service.RunAsync(new HilPreflightRequest(
            suite, null, WriteFile(".asc", ""), null, null, null, HilMode.TraceReplay,
            SelectedCaseNames: ["signal"],
            ChannelOverrides:
            [
                new ChannelConfig("bus-b", "USB2", BaudRate.Can500kbps, false, DbcPath: dbc)
            ]));

        Assert.False(result.HasCritical);
    }

    [Fact]
    public async Task InjectFault_With_Undeclared_TargetChannel_Is_Critical()
    {
        var inject = new InjectFaultStep(
            new CanId(0x100, FrameFormat.Standard),
            PeakCan.HIL.Core.HIL.Contracts.FaultType.Drop,
            "1", "0", null, 0, "f1")
        {
            TargetChannel = "bus-x",
        };
        var verify = new AssertNoFrameStep(new CanId(0x100, FrameFormat.Standard), "1");
        var testCase = new TestCase("fault", "fault", "", null,
            [TestCaseStep.Create(inject), TestCaseStep.Create(verify)], null, []);
        var suite = WriteSuite(new TestSuite("S", [testCase], [], [], new TestSuiteConfig()));

        var result = await _service.RunAsync(new HilPreflightRequest(
            suite, null, WriteFile(".asc", ""), null, null, null, HilMode.TraceReplay,
            SelectedCaseNames: ["fault"]));

        Assert.Contains(result.Issues, i => i.Code == "TARGET_CHANNEL_UNDECLARED" &&
                                            i.ChannelName == "bus-x");
        Assert.DoesNotContain(result.Issues, i => i.Code == "FAULT_WITHOUT_VERIFICATION");
    }

    private HilPreflightRequest Request(string suite) => new(
        suite,
        WriteFile(".dbc", "Version \"\""),
        WriteFile(".asc", ""),
        WriteFile(".ecu.json", "{}"),
        WriteFile(".matrix.json", "{}"),
        null,
        HilMode.VirtualEcu);

    private string WriteValidSuite(string extra = "") => WriteFile(".suite.json", $$"""
    {
      "name":"S",
      "cases":[],
      "globalCaseFixtureKeys":[],
      "suiteFixtureKeys":[],
      "config":{}{{(extra.Length == 0 ? "" : ",")}}{{extra}}
    }
    """);

    private static string WriteFile(string extension, string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}{extension}");
        File.WriteAllText(path, content);
        return path;
    }

    private static string WriteSuite(TestSuite suite) =>
        WriteFile(".suite.json", JsonSerializer.Serialize(suite, HILJsonOptions.Default));
}
