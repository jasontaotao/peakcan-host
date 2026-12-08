using FluentAssertions;
using PeakCan.Host.App.Services.ChatTools;
using PeakCan.Host.App.Services.Nm;
using PeakCan.Host.Core.Analysis.Nm;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Nm;

public class NmReportWriterTests
{
    // CA1861（TreatWarningsAsErrors 下为错误）：常量数组字面量不能直接作为实参，
    // 否则每次调用都会重新分配。这里提成 static readonly 复用。
    private static readonly string[] ParticipantIds = { "0x500" };
    private static readonly string[] NmReasons = { "MsgType=CANNM" };
    private static readonly double[] FindingEvidenceTimes = { 2.0 };
    private static readonly string[] Assumptions = { "assumption" };
    private static readonly string[] Unknowns = { "unknown" };

    private static NmReport Report() => new(
        new NmWindow(0, 10, "full"), "src", null,
        new[] { new NmEpisode(0, 0, 10, "active", null, ParticipantIds, false, false) },
        new[]
        {
            new NmMessageReport("0x500", false, "NM", "A", 2, 0, 10,
                new NmCycleStats(500, 500, 500, 500, 0, 0, 1, 500, 100),
                new[] { new NmSegment(0, 10, "active") }),
        },
        Array.Empty<NmNodeReport>(),
        new[] { new NmEvent(1.5, "byte_change", null, "0x500", "byte0: 0x00 → 0x08", 0, "measured") },
        new[] { new NmFinding("NM_CYCLE_DEVIATION", "warn", "dev", FindingEvidenceTimes, true, "check") },
        Assumptions,
        Unknowns,
        Array.Empty<NmCapabilityState>(),
        Array.Empty<NmInputMissing>(),
        Array.Empty<NmTruncation>(),
        EngineVersion: NmAnalyzer.EngineVersion);

    private static NmSilencePhase Phase()
        => new(11.714, 12.677, NmSilencePhaseKind.PrepareSleep,
            NmSilenceBasis.NmSenderStoppedAfterDrain,
            NonNmFrameCount: 10, NmSenderAppFrameCount: 7, OtherSenderFrameCount: 3,
            UnattributedFrameCount: 0, BusMaxGapSec: 0.920502,
            NmSts: NmStsEvidence.ReadySleepAtLastFrame, IsWindowTruncated: false,
            AfterEpisodeIndex: 0, Detail: "超时后仅 7 帧清缓存尾巴；0.92s 总线无帧");

    private static NmToolSnapshot Snapshot(NmReport report, NmProfile? profile = null,
        string? dbcPath = "/nets/net.dbc", string? dbcHash = "abcd")
        => new("src", null, dbcPath, dbcHash,
            profile ?? new NmProfile(NmProfileSource.Dbc,
                new[] { new NmMessageDef("0x500", false, "NM", "A", 8, true, NmReasons, 500, 2000, true) },
                new NmTimings(500, 2000), Array.Empty<NmNodeDef>(), Array.Empty<NmConfigConflict>(),
                Array.Empty<string>(), new NmProvenance("/nets/net.dbc", null, "dbc")),
            report, Array.Empty<PeakCan.Host.Core.Replay.ReplayFrame>());

    [Fact]
    public void WriteMarkdown_FindingsCarryRuleIdAndSourceRef()
    {
        // I4：规则/出处标识必须出现在 Markdown 的 findings 行。
        var report = Report() with
        {
            Findings = new[]
            {
                new NmFinding("NM_NID_MISMATCH", "warn", "mismatch", FindingEvidenceTimes, false,
                    "check", RuleId: "NM_01", RequirementId: "NM_01", SourceRef: "§5.4.2"),
                new NmFinding("NM_CYCLE_DEVIATION", "warn", "dev", FindingEvidenceTimes, true, "check"),
            },
        };

        var md = NmReportWriter.WriteMarkdown(Snapshot(report));

        md.Should().Contain("[rule=NM_01, source=§5.4.2]");
        // 无追溯信息的行保持原样，不追加空后缀。
        md.Should().Contain("NM_CYCLE_DEVIATION** (warn, inference=True): dev");
        md.Should().NotContain("inference=True): dev [");
    }

    [Fact]
    public void WriteMarkdown_RecordsChannelForPerChannelAnalysis()
    {
        var md = NmReportWriter.WriteMarkdown(Snapshot(Report()) with { Channel = 1 });

        md.Should().Contain("- channel: 1",
            "同一 trace 按通道分析后，导出文件必须能归属到通道");
    }

    // ==== spec §4.0 / §9.2：Markdown 必须输出条款号与数据体检 ====

    private static readonly string[] BurstClauses = { "NM_03", "NM_04", "NM_16" };

    [Fact]
    public void WriteMarkdown_FindingsCarryClauses()
    {
        // 此前 Markdown 只输出 rule/source，多条款规则被压成一个 —— 追溯出口不成立。
        var report = Report() with
        {
            Findings = new[]
            {
                new NmFinding("NM_WAKEUP_BURST_MISMATCH", "warn", "快发形态不符",
                    FindingEvidenceTimes, true, null,
                    RuleId: "NM_BURST_SHAPE", RequirementId: "NM_03", SourceRef: "§5.5")
                {
                    Clauses = BurstClauses,
                },
            },
        };

        var md = NmReportWriter.WriteMarkdown(Snapshot(report));

        md.Should().Contain("[rule=NM_BURST_SHAPE, source=§5.5, clauses=NM_03,NM_04,NM_16]");
    }

    [Fact]
    public void WriteMarkdown_FindingWithoutClauses_HasNoClauseSuffix()
    {
        // 无条款的行保持旧输出，不追加空的 clauses=。
        var md = NmReportWriter.WriteMarkdown(Snapshot(Report()));

        md.Should().NotContain("clauses=");
    }

    [Fact]
    public void WriteMarkdown_DataQuality_DistinguishesNotCheckedFromFailed()
    {
        // spec §9.2：「未检查」不是「不通过」，更不是「通过」。
        var checks = new[]
        {
            new NmDataQualityCheck("nid_mapping", NmDataQualityStatus.NotChecked,
                "未选中企标 profile", Array.Empty<NmTimeRange>(), Array.Empty<string>()),
            new NmDataQualityCheck("unknown_id", NmDataQualityStatus.Failed,
                "1 帧的 CAN ID 不在 DBC 或 profile 声明中",
                Array.Empty<NmTimeRange>(), Array.Empty<string>()),
            new NmDataQualityCheck("dlc_mismatch", NmDataQualityStatus.Passed,
                "实测 DLC 与声明一致", Array.Empty<NmTimeRange>(), Array.Empty<string>()),
        };

        var md = NmReportWriter.WriteMarkdown(Snapshot(Report() with { DataQualityChecks = checks }));

        md.Should().Contain("## Data Quality");
        md.Should().Contain("- `nid_mapping` 未检查：未选中企标 profile");
        md.Should().Contain("- `unknown_id` 不通过：1 帧的 CAN ID 不在 DBC 或 profile 声明中");
        md.Should().Contain("- `dlc_mismatch` 通过：实测 DLC 与声明一致");
    }

    [Fact]
    public void Markdown_EmitsSilencePhasesSection()
    {
        var md = NmReportWriter.WriteMarkdown(
            Snapshot(Report() with { SilencePhases = new[] { Phase() } }));

        md.Should().Contain("## Silence Phases");
        md.Should().Contain("prepare_sleep");
        md.Should().Contain("nm_sender_stopped_after_drain");
        md.Should().Contain("全部为 inferred");
    }

    [Fact]
    public void Markdown_WithoutSilencePhases_OmitsSection()
    {
        NmReportWriter.WriteMarkdown(Snapshot(Report()))
            .Should().NotContain("## Silence Phases");
    }

    [Fact]
    public void Csv_AppendsSilencePhaseSection_FirstHeaderUnchanged()
    {
        var csv = NmReportWriter.WriteCsv(Report() with { SilencePhases = new[] { Phase() } });

        csv.Split("\r\n")[0].Should().Be("time,type,subject,detail,evidence_kind,episode_index");
        csv.Should().Contain("# Silence Phases");
        csv.Should().Contain("prepare_sleep,nm_sender_stopped_after_drain");
    }

    [Fact]
    public void WriteMarkdown_WithoutDataQualityChecks_OmitsSection()
    {
        // 未执行体检时整段省略，与既有报告逐字节一致。
        NmReportWriter.WriteMarkdown(Snapshot(Report()))
            .Should().NotContain("## Data Quality");
    }

    // Fix 5：spec §9 要求体检放在结论之前；§9.4 要求顶部显式提示「数据可疑」。
    [Fact]
    public void WriteMarkdown_DataQualitySectionPrecedesFindings()
    {
        var checks = new[]
        {
            new NmDataQualityCheck("unknown_id", NmDataQualityStatus.Failed,
                "1 帧的 CAN ID 未知", Array.Empty<NmTimeRange>(), Array.Empty<string>()),
            new NmDataQualityCheck("dlc_mismatch", NmDataQualityStatus.Passed,
                "实测 DLC 与声明一致", Array.Empty<NmTimeRange>(), Array.Empty<string>()),
        };

        var md = NmReportWriter.WriteMarkdown(Snapshot(Report() with { DataQualityChecks = checks }));

        var dq = md.IndexOf("## Data Quality", StringComparison.Ordinal);
        var findings = md.IndexOf("## Findings", StringComparison.Ordinal);
        dq.Should().BeGreaterThanOrEqualTo(0);
        findings.Should().BeGreaterThan(dq);
    }

    [Fact]
    public void WriteMarkdown_DataQualityFailed_EmitsTopNotice()
    {
        var checks = new[]
        {
            new NmDataQualityCheck("unknown_id", NmDataQualityStatus.Failed,
                "1 帧的 CAN ID 未知", Array.Empty<NmTimeRange>(), Array.Empty<string>()),
        };

        var md = NmReportWriter.WriteMarkdown(Snapshot(Report() with { DataQualityChecks = checks }));

        md.Should().Contain("数据体检未通过");
        // 提示必须在结论之前：读者先知道数据可疑，再看 findings。
        md.IndexOf("数据体检未通过", StringComparison.Ordinal)
            .Should().BeLessThan(md.IndexOf("## Findings", StringComparison.Ordinal));
    }

    [Fact]
    public void WriteMarkdown_DataQualityWithoutFailures_EmitsNoNotice()
    {
        var checks = new[]
        {
            new NmDataQualityCheck("unknown_id", NmDataQualityStatus.NotChecked,
                "未选中企标 profile", Array.Empty<NmTimeRange>(), Array.Empty<string>()),
            new NmDataQualityCheck("dlc_mismatch", NmDataQualityStatus.Passed,
                "实测 DLC 与声明一致", Array.Empty<NmTimeRange>(), Array.Empty<string>()),
        };

        var md = NmReportWriter.WriteMarkdown(Snapshot(Report() with { DataQualityChecks = checks }));

        // 「没查」不等于「不通过」，不能触发可疑提示。
        md.Should().NotContain("数据体检未通过");
    }

    // Fix 4：base 规则的 clauses 为空，只渲染 Clause 会得到空的加粗标识；
    // 多条款规则则必须把完整条款列表渲染出来，不能只显示 ordinal-first。
    [Fact]
    public void WriteMarkdown_UnmodeledRendersRuleIdAndFullClauses()
    {
        var report = Report() with
        {
            UnmodeledRules = new[]
            {
                new NmUnmodeledRule("NM_03", "快发段被分析边界截断", RequirementId: "NM_03")
                {
                    RuleId = "NM_BURST_SHAPE",
                    Clauses = BurstClauses,
                },
            },
        };

        var md = NmReportWriter.WriteMarkdown(Snapshot(report));

        md.Should().Contain("- **NM_BURST_SHAPE** [NM_03,NM_04,NM_16]：快发段被分析边界截断");
    }

    [Fact]
    public void WriteMarkdown_UnmodeledBaseRuleWithoutClauses_RendersRuleIdNotEmptyBold()
    {
        var report = Report() with
        {
            UnmodeledRules = new[]
            {
                // base 规则：clauses: []，没有条款号。
                new NmUnmodeledRule("", "没有可用的 NM 帧", RequirementId: null)
                {
                    RuleId = "NM_CYCLE",
                },
            },
        };

        var md = NmReportWriter.WriteMarkdown(Snapshot(report));

        md.Should().Contain("- **NM_CYCLE**：没有可用的 NM 帧");
        // 旧实现会渲染成 `- ****：...`，规则身份完全丢失。
        md.Should().NotContain("****");
    }

    [Fact]
    public void WriteMarkdown_ProfileShowsStandardId()
    {
        var withStandard = NmReportWriter.WriteMarkdown(
            Snapshot(Report() with { StandardId = "geely-cv@2.0" }));
        withStandard.Should().Contain("- standard_id: geely-cv@2.0");

        // 无企标时显式留空，而不是省略整行。
        NmReportWriter.WriteMarkdown(Snapshot(Report()))
            .Should().Contain("- standard_id: —");
    }

    // ==== §7.1.1 观测事实 / 未建模条款必须出现在导出中 ====

    [Fact]
    public void WriteMarkdown_EmitsObservationsAndUnmodeledSectionsWithContent()
    {
        var report = Report() with
        {
            Observations = new[]
            {
                new NmObservation("all_nm_silent", null, null, 1.0, 2.0,
                    "全部 NM 报文静默", "inferred", IsInference: true),
            },
            UnmodeledRules = new[]
            {
                new NmUnmodeledRule("NM_03", "快发段被分析边界截断", RequirementId: "NM_03"),
            },
        };

        var md = NmReportWriter.WriteMarkdown(Snapshot(report));

        md.Should().Contain("## Observations");
        md.Should().Contain("all_nm_silent");
        md.Should().Contain("全部 NM 报文静默");
        md.Should().Contain("## Unmodeled Rules");
        md.Should().Contain("**NM_03**：快发段被分析边界截断");
        md.Should().NotContain("（无观测事实）");
        md.Should().NotContain("（无未建模条款）");
    }

    [Fact]
    public void WriteMarkdown_EmitsEmptyStateForObservationsAndUnmodeled()
    {
        var md = NmReportWriter.WriteMarkdown(Snapshot(Report()));

        md.Should().Contain("## Observations");
        md.Should().Contain("（无观测事实）");
        md.Should().Contain("## Unmodeled Rules");
        md.Should().Contain("（无未建模条款）");
    }

    [Fact]
    public void WriteMarkdown_ContainsProfileEpisodesFindingsUnknowns()
    {
        var md = NmReportWriter.WriteMarkdown(Snapshot(Report()));

        md.Should().Contain("# NM 分析报告");
        md.Should().Contain("## Profile");
        md.Should().Contain("resolved_from: dbc");
        md.Should().Contain("nm_messages: 1");
        md.Should().Contain("cycle_ms: 500");
        md.Should().Contain("0x500");
        md.Should().Contain("NM_CYCLE_DEVIATION");
        md.Should().Contain("unknown");
        md.Should().Contain("abcd");
        md.Should().Contain("## Truncations");
        md.Should().Contain("- （无）");
    }

    [Fact]
    public void WriteCsv_IsRfc4180AndHeaderStable()
    {
        var csv = NmReportWriter.WriteCsv(Report());

        csv.Should().StartWith("time,type,subject,detail,evidence_kind,episode_index\r\n");
        csv.Should().Contain("1.5,byte_change,0x500");
    }

    [Fact]
    public void WriteCsv_EscapesQuotesAndCommas()
    {
        var report = Report() with
        {
            Events = new[] { new NmEvent(1, "x", null, "0x1", "a,\"b\"", 0, "measured") },
        };

        NmReportWriter.WriteCsv(report).Should().Contain("\"a,\"\"b\"\"\"");
    }

    [Fact]
    public void WriteMarkdown_EscapesPipeInDetail()
    {
        var report = Report() with
        {
            Events = new[] { new NmEvent(1, "x", null, "0x1", "a|b", 0, "measured") },
        };
        NmReportWriter.WriteMarkdown(Snapshot(report,
                new NmProfile(NmProfileSource.None, Array.Empty<NmMessageDef>(), new NmTimings(),
                    Array.Empty<NmNodeDef>(), Array.Empty<NmConfigConflict>(), Array.Empty<string>(),
                    new NmProvenance()), dbcPath: null, dbcHash: "h"))
            .Should().Contain("a\\|b");
    }

    // ---------------- §9.3 导出：nodes 段 / partial / 脱敏 ----------------

    [Fact]
    public void WriteMarkdown_M1WithoutNodes_EmitsPlaceholderSection()
    {
        var md = NmReportWriter.WriteMarkdown(Snapshot(Report()));

        md.Should().Contain("## Nodes");
        md.Should().Contain("（M1 不产出节点行）");
    }

    [Fact]
    public void WriteMarkdown_WithNodes_EmitsNodeRows()
    {
        var report = Report() with
        {
            Nodes = new[]
            {
                new NmNodeReport("0x01", "0x500", 1, 0, 10, 5,
                    new NmCycleStats(500, 500, 500, 500, 0, 0, 1, 500, 100),
                    new[] { new NmSegment(0, 10, "active") }, false, false),
            },
        };

        var md = NmReportWriter.WriteMarkdown(Snapshot(report));

        md.Should().Contain("## Nodes");
        md.Should().Contain("| nid | can id | station address |");
        md.Should().Contain("| 0x01 | 0x500 | 1 |");
        md.Should().NotContain("（M1 不产出节点行）");
    }

    [Fact]
    public void WriteMarkdown_PartialResult_IsLabelled()
    {
        var md = NmReportWriter.WriteMarkdown(Snapshot(Report() with { IsPartial = true }));

        md.Should().Contain("result: partial（分析已取消）");
    }

    [Fact]
    public void WriteCsv_PartialResult_IsLabelledInPrefix()
    {
        var csv = NmReportWriter.WriteCsv(Report() with { IsPartial = true });

        csv.Should().StartWith("# result: partial（分析已取消）\r\n");
        // 完整报告保持“首行即表头”，不引入额外行。
        NmReportWriter.WriteCsv(Report()).Should()
            .StartWith("time,type,subject,detail,evidence_kind,episode_index\r\n");
    }

    [Fact]
    public void WriteCsv_PrefixesFormulaInjection()
    {
        var report = Report() with
        {
            Events = new[]
            {
                new NmEvent(1, "x", null, "0x1", "=1+1", 0, "measured"),
                new NmEvent(2, "x", null, "0x1", "-2+3", 0, "measured"),
            },
        };

        var csv = NmReportWriter.WriteCsv(report);

        csv.Should().Contain("'=1+1");
        csv.Should().Contain("'-2+3");
    }

    [Fact]
    public void WriteMarkdown_Redact_ReplacesNodeAndMessageNamesButKeepsCanId()
    {
        var report = Report() with
        {
            Messages = new[]
            {
                new NmMessageReport("0x500", false, "Secret_Message", "ECU_A", 2, 0, 10,
                    new NmCycleStats(500, 500, 500, 500, 0, 0, 1, 500, 100),
                    new[] { new NmSegment(0, 10, "active") }),
            },
            Events = new[]
            {
                new NmEvent(1.5, "byte_change", null, "0x500", "ECU_A 在 0x500 上变化 3 次", 0, "measured"),
            },
            Findings = new[]
            {
                new NmFinding("NM_NODE_DROPOUT", "warn", "ECU_A 停止发送（0x500）",
                    FindingEvidenceTimes, true, "检查 ECU_A 供电"),
            },
        };
        var profile = new NmProfile(NmProfileSource.Dbc,
            new[] { new NmMessageDef("0x500", false, "Secret_Message", "ECU_A", 8, true, NmReasons, 500, 2000, true) },
            new NmTimings(500, 2000), Array.Empty<NmNodeDef>(), Array.Empty<NmConfigConflict>(),
            Array.Empty<string>(), new NmProvenance());

        var md = NmReportWriter.WriteMarkdown(Snapshot(report, profile), redact: true);

        md.Should().Contain("NODE_1");
        md.Should().Contain("MSG_0x500");
        md.Should().Contain("0x500");
        md.Should().NotContain("ECU_A");
        md.Should().NotContain("Secret_Message");
        // 脱敏只作用于数据字段：报告标题与固定 profile 字段不得被改写。
        md.Should().Contain("# NM 分析报告");
        md.Should().Contain("nm_messages: 1");
        // DBC 路径同样属于敏感信息，脱敏模式下不输出原路径。
        md.Should().NotContain("/nets/net.dbc");
        md.Should().Contain("（已脱敏）");
    }

    [Fact]
    public void WriteCsv_Redact_ReplacesNodeButKeepsNumbers()
    {
        var report = Report() with
        {
            Messages = new[]
            {
                new NmMessageReport("0x500", false, "Secret_Message", "ECU_A", 2, 0, 10,
                    new NmCycleStats(500, 500, 500, 500, 0, 0, 1, 500, 100),
                    new[] { new NmSegment(0, 10, "active") }),
            },
            Events = new[]
            {
                new NmEvent(1.5, "sender_silent", "ECU_A", null, "ECU_A 静默 2.2s", 0, "inferred"),
            },
        };

        var csv = NmReportWriter.WriteCsv(report, redact: true);

        csv.Should().Contain("1.5,sender_silent,NODE_1");
        csv.Should().Contain("2.2s");
        csv.Should().NotContain("ECU_A");
    }

    [Fact]
    public void WriteMarkdown_WithoutRedact_KeepsRealNames()
    {
        var report = Report() with
        {
            Messages = new[]
            {
                new NmMessageReport("0x500", false, "Secret_Message", "ECU_A", 2, 0, 10,
                    new NmCycleStats(500, 500, 500, 500, 0, 0, 1, 500, 100),
                    new[] { new NmSegment(0, 10, "active") }),
            },
        };

        NmReportWriter.WriteMarkdown(Snapshot(report))
            .Should().Contain("Secret_Message").And.Contain("ECU_A");
    }

    /// <summary>
    /// spec §7.1.1：导出必须带逐规则求值状态，让读者分清「查过没问题」与「没查」。
    /// 合规规则零 finding，没有这一节它在导出里完全不存在。
    /// </summary>
    [Fact]
    public void Markdown_IncludesRuleEvaluations()
    {
        var report = Report() with
        {
            RuleEvaluations =
            [
                new NmRuleEvaluation("NM_RESERVED_B1_6", NmRuleVerdict.EvaluatedNoFinding,
                    null, Array.Empty<string>()),
                new NmRuleEvaluation("NM_RESUME_TO_RMS", NmRuleVerdict.Unmodeled,
                    NmUnmodeledCodes.Unobservable, Array.Empty<string>()),
                new NmRuleEvaluation("NM_RMS_DURATION_BURST", NmRuleVerdict.Partial,
                    NmUnmodeledCodes.PartialEvidence, Array.Empty<string>()),
            ],
        };

        var text = NmReportWriter.WriteMarkdown(Snapshot(report));

        text.Should().Contain("NM_RESERVED_B1_6");
        text.Should().Contain("NM_RESUME_TO_RMS");
        text.Should().Contain("unobservable");
        // 三种状态必须可区分，不能都写成一句「未触发」。
        // 断言中文状态文案而不是原因码：原因码 "partial_evidence" 里也含 "partial"，
        // 状态映射写错时那条断言仍会绿。
        text.Should().Contain("部分求值");
        text.Should().Contain("未建模");
    }

    /// <summary>
    /// spec §5.5：导出必须带条款覆盖表。没有它，读者无法回答
    /// 「吉利规范的 NM_03 这次到底验没验」。
    /// </summary>
    [Fact]
    public void Markdown_IncludesClauseCoverage()
    {
        var report = Report() with
        {
            ClauseCoverage =
            [
                new NmClauseCoverageRow("NM_03", NmClauseStatus.Covered,
                    ["NM_BURST_SHAPE"], null),
                new NmClauseCoverageRow("NM_09", NmClauseStatus.Partial,
                    ["NM_STOP_SENDING"], NmUnmodeledCodes.NotApplicable),
            ],
        };

        var text = NmReportWriter.WriteMarkdown(Snapshot(report));

        text.Should().Contain("NM_03");
        text.Should().Contain("NM_09");
        text.Should().Contain("NM_BURST_SHAPE");
        // 三态必须可区分。
        text.Should().Contain("已覆盖");
        text.Should().Contain("部分覆盖");
    }

    // ==== 原因时间线导出（spec §9） ====

    private static NmReport ReasonReport() => Report() with
    {
        ReasonTimelines =
        [
            new NmReasonTimeline(
                "BMS_Wakeup_reasons", "0x18FFFAF4", true,
                NmReasonKind.Raw, NmReasonKind.Raw,
                [new NmReasonSegment(0.609, 9.714, 0x30,
                    [new NmReasonLabel("Waked up by NW PDU", "dbc")],
                    false, false, NmReasonSegmentEnd.EpisodeEnd, 12.677, [1, 0, 0x30])],
                [
                    new NmReasonTransition(0.609, "BMS_Wakeup_reasons", "0x18FFFAF4", true,
                        0x00, 0x30,
                        [new NmReasonLabel("Default", "dbc")],
                        [new NmReasonLabel("Waked up by NW PDU", "dbc")]),
                ],
                [], []),
        ],
        ReasonDictionaryPath = "reasons.nmreasons.json",
        ReasonDictionaryHash = "dict-hash",
    };

    [Fact]
    public void Markdown_ContainsReasonTimelinesAndSources()
    {
        var md = NmReportWriter.WriteMarkdown(Snapshot(ReasonReport()));

        md.Should().Contain("## Reason Timelines");
        md.Should().Contain("reasons_path");
        md.Should().Contain("reason_dict_hash");
        md.Should().Contain("Waked up by NW PDU");
        // 解释来源必须逐行可追溯，不能只给文本。
        md.Should().Contain("| dbc |");
        // spec §7.5：只有起点有界且 EndReason=Changed 才能省略 ≥；
        // EpisodeEnd 段必须写 ≥，并给出下次观测时刻。
        md.Should().Contain("≥");
        md.Should().Contain("下次观测 12.677s");
    }

    [Fact]
    public void Csv_KeepsExistingHeaderAndAppendsReasonSection()
    {
        var csv = NmReportWriter.WriteCsv(ReasonReport());

        // 既有 Events 表头是下游契约，不能因为新增原因段而改变。
        csv.Split("\r\n")[0].Should().Be("time,type,subject,detail,evidence_kind,episode_index");
        csv.Should().Contain("# Reason");
        csv.Should().Contain("BMS_Wakeup_reasons,0x18FFFAF4");
        csv.Should().Contain("Waked up by NW PDU");
        csv.Should().Contain("dbc");
        csv.Should().Contain("signal,can_id,start,end,observed,raw,labels,sources,completeness,next_observed,end_reason");
        // EpisodeEnd 的清除区间右端与结束原因必须可重构，而不是只剩 >=。
        csv.Should().Contain("episode_end");
        csv.Should().Contain("12.677");
        csv.Should().Contain(">=");
    }

    [Fact]
    public void MarkdownAndCsv_IncludeReasonChangeEventRows()
    {
        var md = NmReportWriter.WriteMarkdown(Snapshot(ReasonReport()));
        md.Should().Contain("| reason_change |");
        md.Should().Contain("BMS_Wakeup_reasons: 0x0 → 0x30（Waked up by NW PDU）");

        var csv = NmReportWriter.WriteCsv(ReasonReport());
        csv.Should().Contain(",reason_change,");
        csv.Should().Contain("BMS_Wakeup_reasons: 0x0 → 0x30（Waked up by NW PDU）");
    }

    [Fact]
    public void RedactedExport_HidesLocalPathsInReasonPathAndUnknowns()
    {
        var report = ReasonReport() with
        {
            ReasonDictionaryPath = @"C:\nets\reasons.nmreasons.json",
            Unknowns = ["原因字典不可用：原因字典不存在：C:\\nets\\missing.json"],
        };

        var md = NmReportWriter.WriteMarkdown(Snapshot(report), redact: true);

        md.Should().NotContain(@"C:\nets",
            "脱敏导出不能把本地绝对路径留在报告里（含 Unknowns）");
    }

    [Fact]
    public void RedactedExport_HidesForwardSlashAndUncPaths()
    {
        // 用户完全可能用正斜杠或 UNC 写 reasons_path；ResolvePath 会原样保留。
        var report = ReasonReport() with
        {
            Unknowns =
            [
                "原因字典不可用：原因字典不存在：C:/clients/acme/nm/reasons.json",
                "原因字典不可用：原因字典不存在：//fileserver/customer/reasons.json",
                "原因字典不可用：原因字典不存在：/home/user/customer/reasons.json",
            ],
        };

        var md = NmReportWriter.WriteMarkdown(Snapshot(report), redact: true);

        md.Should().NotContain("C:/clients");
        md.Should().NotContain("//fileserver");
        // Linux/macOS 风格的单斜杠根路径也会从配置复制进来。
        md.Should().NotContain("/home/user");
        md.Should().Contain("（已脱敏路径）");
    }

    [Fact]
    public void Markdown_NoSegments_DoesNotLeaveBareUnknownsLabel()
    {
        var report = ReasonReport() with
        {
            ReasonTimelines =
            [
                new NmReasonTimeline(
                    "NoSuchSignal", "0x18FFFAF4", true,
                    NmReasonKind.Raw, NmReasonKind.Raw, [], [], [], []),
            ],
        };

        var md = NmReportWriter.WriteMarkdown(Snapshot(report));

        // 没有段也没有 Unknowns 时，不能只留一个空的 "Unknowns:" 标签。
        md.Should().NotContain("Unknowns:");
    }

    [Fact]
    public void Markdown_NoReasonDictionary_ShowsPlaceholder()
    {
        // 没有配置字典时不能留下一张空表 + 裸 "Unknowns:" 标签。
        var md = NmReportWriter.WriteMarkdown(Snapshot(Report()));

        md.Should().Contain("（未配置原因字典）");
        md.Should().NotContain("| signal | can_id | start | end |");
    }

    [Fact]
    public void Markdown_EmptyAndConflictingLabels_AreBothExplicit()
    {
        var report = ReasonReport() with
        {
            ReasonTimelines =
            [
                new NmReasonTimeline(
                    "BMS_Wakeup_reasons", "0x18FFFAF4", true,
                    NmReasonKind.Raw, NmReasonKind.Raw,
                    [
                        new NmReasonSegment(0.1, 0.1, 0x00, [], false, false,
                            NmReasonSegmentEnd.Changed, 0.2, [1, 0, 0x00]),
                        new NmReasonSegment(0.2, 0.2, 0x30,
                            [
                                new NmReasonLabel("DBC 文本", "dbc"),
                                new NmReasonLabel("字典文本", "dictionary"),
                            ],
                            false, false, NmReasonSegmentEnd.Changed, 0.3, [1, 0, 0x30]),
                    ],
                    [], [], []),
            ],
        };

        var md = NmReportWriter.WriteMarkdown(Snapshot(report));

        md.Should().Contain("含义未配置");
        md.Should().Contain("| none |");
        md.Should().Contain("DBC 文本 / 字典文本");
        md.Should().Contain("dbc/dictionary");
    }

    [Fact]
    public void Markdown_LabelWithNewline_DoesNotSplitTableRow()
    {
        var report = ReasonReport() with
        {
            ReasonTimelines =
            [
                new NmReasonTimeline(
                    "BMS_Wakeup_reasons", "0x18FFFAF4", true,
                    NmReasonKind.Raw, NmReasonKind.Raw,
                    [new NmReasonSegment(0.2, 0.2, 0x30,
                        [new NmReasonLabel("line1\nline2", "dictionary")],
                        false, false, NmReasonSegmentEnd.Changed, 0.3, [1, 0, 0x30])],
                    [], [], []),
            ],
        };

        var md = NmReportWriter.WriteMarkdown(Snapshot(report));

        md.Should().NotContain("line1\nline2",
            "字典文本里的换行会把 Markdown 表格行拆成两行");
        md.Should().Contain("line1 line2");
    }

    [Fact]
    public void Csv_LabelWithCommaAndQuote_IsEscaped()
    {
        var report = ReasonReport() with
        {
            ReasonTimelines =
            [
                new NmReasonTimeline(
                    "BMS_Wakeup_reasons", "0x18FFFAF4", true,
                    NmReasonKind.Raw, NmReasonKind.Raw,
                    [new NmReasonSegment(0.2, 0.2, 0x30,
                        [new NmReasonLabel("a,b\"c", "dictionary")],
                        false, false, NmReasonSegmentEnd.Changed, 0.3, [1, 0, 0x30])],
                    [], [], []),
            ],
        };

        var csv = NmReportWriter.WriteCsv(report);

        csv.Should().Contain("\"a,b\"\"c\"");
    }
}
