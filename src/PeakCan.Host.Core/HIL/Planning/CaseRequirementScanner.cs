using System;
using System.Collections.Generic;
using System.Globalization;
using PeakCan.HIL.Core.HIL;
using PeakCan.HIL.Core.HIL.Contracts;
using PeakCan.HIL.Core.HIL.Expressions;
using PeakCan.HIL.Core.HIL.StepParams;
using PeakCan.Host.Core.HIL.Analysis;

namespace PeakCan.Host.Core.HIL.Planning;

/// <summary>
/// 递归扫描单个用例的完整步骤树，汇总故障动作、DBC 需求、目标通道、环境依赖与验证能力。
/// 供预检、运行快照与 UI 摘要共用，避免各处各写一套扫描口径。
/// </summary>
public sealed class CaseRequirementScanner
{
    private readonly ExpressionEvaluator _evaluator = new();

    /// <summary>扫描一个用例，返回其能力画像。</summary>
    public CaseCapabilityProfile Scan(TestCase testCase)
    {
        ArgumentNullException.ThrowIfNull(testCase);

        var context = new ScanContext();
        WalkSteps(testCase.Steps, pathPrefix: null, context);
        return new CaseCapabilityProfile(
            context.Faults.ToArray(),
            context.DbcNeeds.ToArray(),
            context.Channels.ToArray(),
            context.UsesEnvironment,
            context.HasVerification);
    }

    private sealed class ScanContext
    {
        public List<CaseFaultAction> Faults { get; } = [];
        public List<CaseDbcNeed> DbcNeeds { get; } = [];
        public List<string> Channels { get; } = [];
        private HashSet<string> ChannelSet { get; } = new(StringComparer.Ordinal);
        public bool UsesEnvironment { get; set; }
        public bool HasVerification { get; set; }

        public void AddChannel(string? channel)
        {
            if (string.IsNullOrWhiteSpace(channel)) return;
            if (ChannelSet.Add(channel)) Channels.Add(channel);
        }
    }

    private void WalkSteps(IReadOnlyList<TestCaseStep> steps, string? pathPrefix, ScanContext context)
    {
        for (int i = 0; i < steps.Count; i++)
        {
            var path = pathPrefix is null
                ? i.ToString(CultureInfo.InvariantCulture)
                : $"{pathPrefix}.{i.ToString(CultureInfo.InvariantCulture)}";
            WalkStep(steps[i], path, context);
        }
    }

    private void WalkStep(TestCaseStep step, string path, ScanContext context)
    {
        var targetChannel = TryGetTargetChannel(step.Parameters);
        context.AddChannel(targetChannel);

        if (IsVerificationStep(step.Parameters))
            context.HasVerification = true;

        switch (step.Parameters)
        {
            case IfStep ifStep:
                AddExpressionNeeds(ifStep.Condition, channel: null, path, context);
                WalkSteps(ifStep.Body, path, context);
                if (ifStep.ElseBody is not null)
                    WalkSteps(ifStep.ElseBody, path, context);
                return;

            case RepeatStep repeatStep:
                if (repeatStep.Mode == RepeatMode.While)
                    AddExpressionNeeds(repeatStep.Condition, channel: null, path, context);
                else
                    AddExpressionNeeds(repeatStep.Count, channel: null, path, context);
                WalkSteps(repeatStep.Body, path, context);
                return;

            case LoopStep loopStep:
                AddExpressionNeeds(loopStep.From, channel: null, path, context);
                AddExpressionNeeds(loopStep.To, channel: null, path, context);
                AddExpressionNeeds(loopStep.Step, channel: null, path, context);
                WalkSteps(loopStep.Body, path, context);
                return;

            case AssignStep assignStep:
                AddExpressionNeeds(assignStep.Expression, channel: null, path, context);
                return;

            case AssertSignalStep s:
                AddSignal(s.SignalName, target: null, path, context);
                break;
            case AssertRangeStep s:
                AddSignal(s.SignalName, target: null, path, context);
                break;
            case WaitForSignalStep s:
                AddSignal(s.SignalName, target: null, path, context);
                break;
            case AssertSignalWithinStep s:
                AddSignal(s.SignalName, s.TargetChannel, path, context);
                break;
            case AssertStableStep s:
                AddSignal(s.SignalName, s.TargetChannel, path, context);
                break;
            case SetEnvironmentSignalStep s:
                AddEnvironmentSignal(s.NodeName, s.MessageName, s.SignalName, path, context);
                context.UsesEnvironment = true;
                break;
            case ModifyEnvironmentFrameStep:
                context.UsesEnvironment = true;
                break;
            case InjectFaultStep s:
                AddFault(s, path, context);
                break;
        }

        AddInterpolatedSignalNeeds(step.Parameters, targetChannel, path, context);
    }

    private static void AddSignal(string? signalName, string? target, string path, ScanContext context)
    {
        if (string.IsNullOrWhiteSpace(signalName) || ContainsInterpolation(signalName))
        {
            context.DbcNeeds.Add(new CaseDbcNeed(
                target, CaseDbcNeedKind.SignalStep, null, null, path, IsDynamic: true));
            return;
        }

        var (messageName, bareSignalName) = SplitSignalPath(signalName);
        context.DbcNeeds.Add(new CaseDbcNeed(
            target, CaseDbcNeedKind.SignalStep, messageName, bareSignalName, path, IsDynamic: false));
    }

    private static void AddEnvironmentSignal(
        string? nodeName, string? messageName, string? signalName, string path, ScanContext context)
    {
        bool messageDynamic = ContainsInterpolation(messageName);
        bool signalDynamic = ContainsInterpolation(signalName);
        context.DbcNeeds.Add(new CaseDbcNeed(
            Channel: null,
            CaseDbcNeedKind.EnvironmentSignal,
            messageDynamic ? null : messageName,
            signalDynamic ? null : signalName,
            path,
            IsDynamic: messageDynamic || signalDynamic,
            NodeName: nodeName));
    }

    private static void AddFault(InjectFaultStep step, string path, ScanContext context)
    {
        context.Faults.Add(new CaseFaultAction(
            step.TargetChannel,
            step.FaultType,
            step.Direction,
            step.FaultId,
            path));
    }

    private void AddExpressionNeeds(string? expression, string? channel, string path, ScanContext context)
    {
        if (string.IsNullOrWhiteSpace(expression)) return;

        bool hasInterpolation = ContainsInterpolation(expression);
        var parse = _evaluator.Parse(expression);
        if (!parse.IsError && parse.Ast is not null)
        {
            AddSignalRefsFromAst(parse.Ast, channel, path, context, isDynamic: hasInterpolation);
            return;
        }

        bool mentionsSignal = expression.Contains("signal", StringComparison.Ordinal);
        if (!hasInterpolation)
        {
            if (mentionsSignal)
                AddDynamicExpressionNeed(channel, path, context);
            return;
        }

        var (expressions, malformed) = ExtractInterpolationExpressions(expression);
        bool added = false;
        foreach (var inner in expressions)
        {
            var innerParse = _evaluator.Parse(inner);
            if (innerParse.IsError || innerParse.Ast is null) continue;
            if (AddSignalRefsFromAst(innerParse.Ast, channel, path, context, isDynamic: true))
                added = true;
        }
        if ((malformed || !added) && mentionsSignal)
            AddDynamicExpressionNeed(channel, path, context);
    }

    private void AddParsedSignalExpressionNeeds(
        string expression,
        string? channel,
        string path,
        ScanContext context,
        bool isDynamic,
        bool addDynamicOnParseError)
    {
        var parse = _evaluator.Parse(expression);
        if (parse.IsError || parse.Ast is null)
        {
            if (addDynamicOnParseError)
                AddDynamicExpressionNeed(channel, path, context);
            return;
        }

        AddSignalRefsFromAst(parse.Ast, channel, path, context, isDynamic);
    }

    private static bool AddSignalRefsFromAst(
        AstNode ast,
        string? channel,
        string path,
        ScanContext context,
        bool isDynamic)
    {
        var signalPaths = new List<string>();
        ExpressionAstCollector.CollectSourceRefs(ast, SourceRefKind.Signal, signalPaths);
        foreach (var signalPath in signalPaths)
        {
            var (messageName, signalName) = SplitSignalPath(signalPath);
            context.DbcNeeds.Add(new CaseDbcNeed(
                channel, CaseDbcNeedKind.SignalExpression, messageName, signalName, path, isDynamic));
        }
        return signalPaths.Count > 0;
    }

    private static void AddDynamicExpressionNeed(string? channel, string path, ScanContext context)
    {
        context.DbcNeeds.Add(new CaseDbcNeed(
            channel, CaseDbcNeedKind.SignalExpression, null, null, path, IsDynamic: true));
    }

    private void AddInterpolatedSignalNeeds(
        StepParameters parameters, string? channel, string path, ScanContext context)
    {
        IReadOnlyDictionary<string, object> exported;
        try
        {
            exported = StepParametersExporter.FromParameters(parameters);
        }
        catch (ArgumentException)
        {
            return;
        }

        foreach (var pair in exported)
        {
            if (ShouldSkipInterpolationKey(parameters, pair.Key)) continue;
            if (pair.Value is not string text || !ContainsInterpolation(text)) continue;

            var (expressions, malformed) = ExtractInterpolationExpressions(text);
            foreach (var inner in expressions)
            {
                AddParsedSignalExpressionNeeds(
                    inner,
                    channel,
                    path,
                    context,
                    isDynamic: true,
                    addDynamicOnParseError: inner.Contains("signal", StringComparison.Ordinal));
            }
            if (malformed && text.Contains("signal", StringComparison.Ordinal))
                AddDynamicExpressionNeed(channel, path, context);
        }
    }

    private static bool ShouldSkipInterpolationKey(StepParameters parameters, string key)
    {
        if (key == "SignalName" && parameters is
            AssertSignalStep or AssertRangeStep or WaitForSignalStep or
            AssertSignalWithinStep or AssertStableStep or SetEnvironmentSignalStep)
            return true;
        return key == "MessageName" && parameters is SetEnvironmentSignalStep;
    }

    private static (IReadOnlyList<string> Expressions, bool Malformed) ExtractInterpolationExpressions(string text)
    {
        var expressions = new List<string>();
        bool malformed = false;
        int index = 0;
        while (index < text.Length)
        {
            int start = text.IndexOf("${", index, StringComparison.Ordinal);
            if (start < 0) break;

            int end = text.IndexOf('}', start + 2);
            if (end < 0)
            {
                malformed = true;
                break;
            }

            expressions.Add(text[(start + 2)..end]);
            index = end + 1;
        }
        return (expressions, malformed);
    }

    private static bool ContainsInterpolation(string? value)
        => value is not null && value.Contains("${", StringComparison.Ordinal);

    private static (string? MessageName, string? SignalName) SplitSignalPath(string signalPath)
    {
        int dot = signalPath.IndexOf('.', StringComparison.Ordinal);
        if (dot <= 0 || dot == signalPath.Length - 1)
            return (null, signalPath);
        return (signalPath[..dot], signalPath[(dot + 1)..]);
    }

    private static string? TryGetTargetChannel(StepParameters parameters) => parameters switch
    {
        SendFrameStep s => s.TargetChannel,
        ExpectFrameStep s => s.TargetChannel,
        AssertNoFrameStep s => s.TargetChannel,
        AssertFrameCountStep s => s.TargetChannel,
        AssertCycleTimeStep s => s.TargetChannel,
        ReadDidStep s => s.TargetChannel,
        WriteDidStep s => s.TargetChannel,
        SessionControlStep s => s.TargetChannel,
        ClearDtcStep s => s.TargetChannel,
        RoutineControlStep s => s.TargetChannel,
        SecurityAccessStep s => s.TargetChannel,
        AssertDtcStep s => s.TargetChannel,
        AssertNrcStep s => s.TargetChannel,
        ECUResetStep s => s.TargetChannel,
        CommunicationControlStep s => s.TargetChannel,
        IOControlStep s => s.TargetChannel,
        AssertSignalWithinStep s => s.TargetChannel,
        AssertStableStep s => s.TargetChannel,
        InjectFaultStep s => s.TargetChannel,
        UdsFuzzStep s => s.TargetChannel,
        _ => null,
    };

    private static bool IsVerificationStep(StepParameters parameters) => parameters is
        AssertSignalStep or AssertRangeStep or WaitForSignalStep or ExpectFrameStep or
        AssertSignalWithinStep or AssertStableStep or AssertResponseTimeStep or
        AssertDtcStep or AssertNrcStep or AssertDidValueStep or AssertNoFrameStep or
        AssertFrameCountStep or AssertCycleTimeStep or AssertVariableStep or UdsFuzzStep;
}
