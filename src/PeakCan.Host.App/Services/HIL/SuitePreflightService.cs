using System.IO;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.HIL.Core.HIL;
using PeakCan.HIL.Core.HIL.Environment;
using PeakCan.HIL.Core.HIL.Expressions;
using PeakCan.HIL.Core.HIL.Serialization;
using PeakCan.Host.Core.HIL.Analysis;
using PeakCan.Host.Core.HIL.Planning;

namespace PeakCan.Host.App.Services.HilPreflight;

public enum PreflightSeverity
{
    Warning,
    Critical,
}

public sealed record PreflightIssue(
    string Code,
    string Message,
    PreflightSeverity Severity,
    string? CaseName = null,
    string? ChannelName = null,
    string? StepPath = null,
    string? SuggestedAction = null)
{
    public string SeverityLabel => Severity == PreflightSeverity.Critical ? "阻断" : "提醒";
}

public sealed record PreflightResult(IReadOnlyList<PreflightIssue> Issues, bool HasCritical);

public sealed record HilPreflightRequest(
    string SuitePath,
    string? DbcPath,
    string? TracePath,
    string? EcuScriptPath,
    string? MatrixPath,
    string? CaseLogDirectory,
    HilMode Mode,
    IReadOnlyList<string>? SelectedCaseNames = null,
    IReadOnlyList<ChannelConfig>? ChannelOverrides = null,
    bool CaptureCaseLogs = false);

/// <summary>Run 前静态预检：文件、JSON 结构、套件校验器、通道声明、DBC 按需与环境引用。</summary>
public sealed class SuitePreflightService(ILogger<SuitePreflightService> logger)
{
    private readonly ILogger<SuitePreflightService> _logger = logger;
    private readonly CaseRequirementScanner _scanner = new();

    public async Task<PreflightResult> RunAsync(HilPreflightRequest request, CancellationToken ct = default)
    {
        var issues = new List<PreflightIssue>();
        issues.AddRange(CheckFiles(request));
        if (issues.All(i => i.Severity != PreflightSeverity.Critical))
            issues.AddRange(await ValidateSuiteAsync(request, ct));

        return new PreflightResult(issues, issues.Any(i => i.Severity == PreflightSeverity.Critical));
    }

    private static IEnumerable<PreflightIssue> CheckFiles(HilPreflightRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.SuitePath))
            yield return Critical("SUITE_MISSING", "Suite 文件未选择。");
        else if (!File.Exists(request.SuitePath))
            yield return Critical("SUITE_NOT_FOUND", $"Suite 文件不存在: {request.SuitePath}");

        if (!string.IsNullOrWhiteSpace(request.DbcPath) && !File.Exists(request.DbcPath))
            yield return Critical("DBC_NOT_FOUND", $"DBC 文件不存在: {request.DbcPath}");

        var requiredPath = request.Mode switch
        {
            HilMode.TraceReplay => request.TracePath,
            HilMode.VirtualEcu => request.EcuScriptPath,
            HilMode.Matrix => request.MatrixPath,
            _ => null,
        };
        // Hardware 模式不需要输入文件；只有需要文件的模式才检查路径。
        if (request.Mode is HilMode.TraceReplay or HilMode.VirtualEcu or HilMode.Matrix)
        {
            if (string.IsNullOrWhiteSpace(requiredPath))
                yield return Critical("MODE_PATH_MISSING", $"{request.Mode} 所需的输入文件未选择。");
            else if (!File.Exists(requiredPath))
                yield return Critical("MODE_PATH_NOT_FOUND",
                    $"{request.Mode} 文件不存在: {requiredPath}");
        }

        if (request.CaptureCaseLogs)
        {
            string? resolvedDirectory = null;
            var invalid = false;
            try
            {
                resolvedDirectory = PeakCan.Host.Core.HIL.HilCaseLogDirectory.Resolve(request.CaseLogDirectory);
                Directory.CreateDirectory(resolvedDirectory);
            }
            catch { invalid = true; }
            if (invalid)
                yield return Critical("CASE_LOG_DIR_INVALID",
                    $"Case log 目录不可创建: {resolvedDirectory ?? request.CaseLogDirectory}");
        }
    }

    private async Task<IReadOnlyList<PreflightIssue>> ValidateSuiteAsync(HilPreflightRequest request, CancellationToken ct)
    {
        var issues = new List<PreflightIssue>();
        TestSuite? suite;
        try
        {
            var json = await File.ReadAllTextAsync(request.SuitePath, ct);
            suite = JsonSerializer.Deserialize<TestSuite>(json, HILJsonOptions.Default);
            if (suite is null)
                issues.Add(Critical("SUITE_EMPTY", "Suite 文件内容为空。"));
        }
        catch (JsonException ex)
        {
            issues.Add(Critical("SUITE_JSON_INVALID",
                $"Suite JSON 无效（行 {ex.LineNumber + 1}，列 {ex.BytePositionInLine + 1}）: {ex.Message}"));
            return issues;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "HIL preflight failed to read suite");
            issues.Add(Critical("SUITE_READ_FAILED", $"Suite 文件读取失败: {ex.Message}"));
            return issues;
        }

        if (suite is null) return issues;

        issues.AddRange(ValidateChannelDeclarations(suite));
        issues.AddRange(ValidateEnvironmentReferences(suite));
        if (issues.Any(i => i.Severity == PreflightSeverity.Critical)) return issues;

        var selectedCases = SelectCases(suite, request.SelectedCaseNames, issues);
        var bindings = ResolveBindings(suite, request);
        var documents = LoadDocuments(bindings, issues);
        var defaultChannel = bindings[0].ChannelName;

        foreach (var testCase in selectedCases)
        {
            var profile = _scanner.Scan(testCase);
            ValidateTargetChannels(suite, testCase, issues);
            if (profile.Faults.Count > 0 && !profile.HasVerification)
                issues.Add(Warning("FAULT_WITHOUT_VERIFICATION",
                    $"用例 '{testCase.Name}' 注入了故障但没有可判定 ECU 响应的断言，不能证明故障处理正确。",
                    testCase.Name,
                    profile.Faults[0].Channel,
                    profile.Faults[0].StepPath,
                    "在注入后增加针对 ECU 响应的断言。"));

            foreach (var need in profile.DbcNeeds)
            {
                ValidateDbcNeed(suite, need, testCase.Name, defaultChannel, bindings, documents, issues);
            }
        }

        foreach (var requirement in EnvironmentDbcRequirements(suite))
            ValidateEnvironmentNeed(requirement, defaultChannel, bindings, documents, issues);

        var registry = new StepValidatorRegistry(
            new ExpressionEvaluator(), new CompositeDbcSignalLookup(documents.Values));
        issues.AddRange(registry.Validate(suite with { Cases = selectedCases })
            .Where(i => i.RuleId is not ("MC-1" or "MC-2"))
            .Select(i => new PreflightIssue(
                $"STEP_{i.RuleId}",
                $"{i.RuleName}: {i.Message}",
                i.Severity == ValidationSeverity.Critical ? PreflightSeverity.Critical : PreflightSeverity.Warning,
                CaseName: null,
                StepPath: i.StepPath)));

        return issues;
    }

    private static IReadOnlyList<TestCase> SelectCases(
        TestSuite suite, IReadOnlyList<string>? selectedNames, List<PreflightIssue> issues)
    {
        if (selectedNames is null) return suite.Cases;
        var wanted = selectedNames.ToHashSet(StringComparer.Ordinal);
        foreach (var missing in selectedNames.Where(name => suite.Cases.All(c => c.Name != name)))
            issues.Add(Critical("SELECTED_CASE_NOT_FOUND", $"选中的用例不存在: {missing}", caseName: missing));
        return suite.Cases.Where(c => wanted.Contains(c.Name)).ToArray();
    }

    private static IReadOnlyList<ResolvedDbcBinding> ResolveBindings(TestSuite suite, HilPreflightRequest request)
    {
        var overrides = request.ChannelOverrides ?? [];
        IReadOnlyList<DbcChannelSelection> selections;
        if (suite.Channels is { Count: > 0 } channels)
        {
            selections = channels.Select(channel => new DbcChannelSelection(
                channel.Name,
                overrides.FirstOrDefault(item => item.Name == channel.Name)?.DbcPath,
                channel.DbcPath)).ToArray();
        }
        else
        {
            var overrideChannel = overrides.Count > 0 ? overrides[0] : null;
            selections =
            [
                new DbcChannelSelection(overrideChannel?.Name ?? "default", overrideChannel?.DbcPath, null)
            ];
        }
        return DbcBindingResolver.ResolveAll(selections, request.DbcPath);
    }

    private Dictionary<string, DbcDocument> LoadDocuments(
        IReadOnlyList<ResolvedDbcBinding> bindings, List<PreflightIssue> issues)
    {
        var documents = new Dictionary<string, DbcDocument>(StringComparer.OrdinalIgnoreCase);
        foreach (var binding in bindings.Where(item => item.Path is not null))
        {
            var path = binding.Path!;
            if (documents.ContainsKey(path)) continue;
            if (!File.Exists(path))
            {
                issues.Add(Critical("DBC_NOT_FOUND", $"通道 '{binding.ChannelName}' 的 DBC 文件不存在: {path}",
                    channelName: binding.ChannelName, suggestedAction: "重新选择该通道的 DBC 文件。"));
                continue;
            }
            try
            {
                var parsed = DbcParser.Parse(File.ReadAllText(path));
                if (!parsed.IsSuccess || parsed.Value is null)
                {
                    issues.Add(Critical("DBC_PARSE_FAILED",
                        $"通道 '{binding.ChannelName}' 的 DBC 无法解析: {parsed.Error?.Message ?? path}",
                        channelName: binding.ChannelName, suggestedAction: "修正或重新选择 DBC 文件。"));
                    continue;
                }
                documents[path] = parsed.Value;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                issues.Add(Critical("DBC_READ_FAILED",
                    $"通道 '{binding.ChannelName}' 的 DBC 读取失败: {ex.Message}",
                    channelName: binding.ChannelName));
            }
        }
        return documents;
    }

    private static void ValidateTargetChannels(
        TestSuite suite, TestCase testCase, List<PreflightIssue> issues)
    {
        var declared = suite.Channels?.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var (channel, path) in EnumerateTargetChannels(testCase.Steps, null))
        {
            if (declared is null || declared.Count == 0)
            {
                issues.Add(Critical("TARGET_CHANNEL_UNDECLARED",
                    $"用例 '{testCase.Name}' 指定了通道 '{channel}'，但套件没有声明 channels。",
                    testCase.Name, channel, path, "在套件声明通道或移除 TargetChannel。"));
            }
            else if (!declared.Contains(channel))
            {
                issues.Add(Critical("TARGET_CHANNEL_UNDECLARED",
                    $"用例 '{testCase.Name}' 引用了未声明的通道 '{channel}'。",
                    testCase.Name, channel, path, "改为已声明的通道名。"));
            }
        }
    }

    private static IEnumerable<(string Channel, string Path)> EnumerateTargetChannels(
        IReadOnlyList<TestCaseStep> steps, string? prefix)
    {
        for (int index = 0; index < steps.Count; index++)
        {
            var path = prefix is null
                ? index.ToString(CultureInfo.InvariantCulture)
                : $"{prefix}.{index.ToString(CultureInfo.InvariantCulture)}";
            var step = steps[index];
            var target = TargetChannelOf(step.Parameters);
            if (!string.IsNullOrWhiteSpace(target))
                yield return (target, path);
            switch (step.Parameters)
            {
                case IfStep ifStep:
                    foreach (var item in EnumerateTargetChannels(ifStep.Body, path)) yield return item;
                    if (ifStep.ElseBody is not null)
                        foreach (var item in EnumerateTargetChannels(ifStep.ElseBody, path)) yield return item;
                    break;
                case RepeatStep repeatStep:
                    foreach (var item in EnumerateTargetChannels(repeatStep.Body, path)) yield return item;
                    break;
                case LoopStep loopStep:
                    foreach (var item in EnumerateTargetChannels(loopStep.Body, path)) yield return item;
                    break;
            }
        }
    }

    private static string? TargetChannelOf(StepParameters parameters) => parameters switch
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

    private static void ValidateDbcNeed(
        TestSuite suite,
        CaseDbcNeed need,
        string caseName,
        string defaultChannel,
        IReadOnlyList<ResolvedDbcBinding> bindings,
        IReadOnlyDictionary<string, DbcDocument> documents,
        List<PreflightIssue> issues)
    {
        string? needChannel = need.Channel;
        if (need.Kind == CaseDbcNeedKind.EnvironmentSignal && !string.IsNullOrWhiteSpace(need.NodeName))
        {
            var node = suite.Environment?.FirstOrDefault(item => item.Name == need.NodeName);
            if (node is null)
            {
                issues.Add(Critical("ENV_NODE_NOT_FOUND",
                    $"用例 '{caseName}' 步骤 {need.StepPath} 引用了不存在的环境节点 '{need.NodeName}'。",
                    caseName, null, need.StepPath, "检查 NodeName 是否与套件 environment 一致。"));
                return;
            }
            needChannel = node.Channel;
        }
        var channel = string.IsNullOrWhiteSpace(needChannel) ? defaultChannel : needChannel;
        var binding = bindings.FirstOrDefault(item => item.ChannelName == channel);
        if (binding is null)
        {
            issues.Add(Critical("DBC_CHANNEL_UNKNOWN",
                $"用例 '{caseName}' 步骤 {need.StepPath} 引用了未知通道 '{channel}'。",
                caseName, channel, need.StepPath));
            return;
        }

        if (need.IsDynamic)
        {
            issues.Add(Warning("DBC_DYNAMIC_REQUIREMENT",
                $"用例 '{caseName}' 步骤 {need.StepPath} 的通道/信号只能在运行时确定；未选 DBC 时信号表达式会失败。",
                caseName, channel, need.StepPath, "确认该通道已配置运行时需要的 DBC。"));
            return;
        }

        if (binding.Path is null)
        {
            issues.Add(Critical("DBC_REQUIRED",
                $"用例 '{caseName}' 步骤 {need.StepPath} 在通道 '{channel}' 按信号名判断/组帧，需要选择 DBC。",
                caseName, channel, need.StepPath, "为该通道选择包含所需消息和信号的 DBC。"));
            return;
        }
        if (!documents.TryGetValue(binding.Path, out var document))
            return;

        ValidateMessageAndSignal(document, need.MessageName, need.SignalName,
            caseName, channel, need.StepPath, issues);
    }

    private static void ValidateEnvironmentNeed(
        EnvironmentDbcRequirement requirement,
        string defaultChannel,
        IReadOnlyList<ResolvedDbcBinding> bindings,
        IReadOnlyDictionary<string, DbcDocument> documents,
        List<PreflightIssue> issues)
    {
        var channel = string.IsNullOrWhiteSpace(requirement.Channel) ? defaultChannel : requirement.Channel;
        var binding = bindings.FirstOrDefault(item => item.ChannelName == channel);
        if (binding?.Path is null)
        {
            issues.Add(Critical("DBC_REQUIRED",
                $"环境节点 '{requirement.NodeName}' 的 {requirement.Context} 在通道 '{channel}' 需要 DBC。",
                channelName: channel, suggestedAction: "为该通道选择包含该消息/信号的 DBC。"));
            return;
        }
        if (!documents.TryGetValue(binding.Path, out var document)) return;
        ValidateMessageAndSignal(document, requirement.MessageName, requirement.SignalName,
            null, channel, null, issues);
    }

    private static void ValidateMessageAndSignal(
        DbcDocument document,
        string? messageName,
        string? signalName,
        string? caseName,
        string channel,
        string? stepPath,
        List<PreflightIssue> issues)
    {
        Message? message;
        if (messageName is not null)
        {
            message = document.Messages.FirstOrDefault(item => item.Name == messageName);
            if (message is null)
            {
                issues.Add(Critical("DBC_MESSAGE_NOT_FOUND",
                    $"通道 '{channel}' 的 DBC 中找不到消息 '{messageName}'。",
                    caseName, channel, stepPath, "选择包含该消息的 DBC 或修正名称。"));
                return;
            }
        }
        else
        {
            message = null;
        }

        if (signalName is null) return;
        var found = message is not null
            ? message.Signals.Any(signal => signal.Name == signalName)
            : document.Messages.Any(item => item.Signals.Any(signal => signal.Name == signalName));
        if (!found)
        {
            issues.Add(Critical("DBC_SIGNAL_NOT_FOUND",
                $"通道 '{channel}' 的 DBC 中找不到信号 '{signalName}'" +
                (messageName is null ? "。" : $"（消息 '{messageName}'）。"),
                caseName, channel, stepPath, "选择包含该信号的 DBC 或修正名称。"));
        }
    }

    private static IEnumerable<EnvironmentDbcRequirement> EnvironmentDbcRequirements(TestSuite suite)
    {
        if (suite.Environment is not { Count: > 0 } nodes) yield break;
        foreach (var node in nodes)
        {
            var dbcMessageNames = node.Messages
                .Where(item => item.Payload is DbcSignalsSource)
                .Select(item => ((DbcSignalsSource)item.Payload).MessageName)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var message in node.Messages.Where(item => item.Enabled))
            {
                if (message.Payload is DbcSignalsSource source)
                    yield return new(node.Name, node.Channel, source.MessageName, null, $"周期消息 {source.MessageName}");
            }
            foreach (var rule in node.Rules)
            {
                switch (rule.Action)
                {
                    case SendMessageAction { Payload: DbcSignalsSource source }:
                        yield return new(node.Name, node.Channel, source.MessageName, null, $"响应消息 {source.MessageName}");
                        break;
                    case SetSignalAction action when dbcMessageNames.Contains(action.MessageName):
                        yield return new(node.Name, node.Channel, action.MessageName, action.SignalName,
                            $"响应信号 {action.MessageName}.{action.SignalName}");
                        break;
                }
            }
        }
    }

    private sealed record EnvironmentDbcRequirement(
        string NodeName, string? Channel, string MessageName, string? SignalName, string Context);

    private sealed class CompositeDbcSignalLookup(IReadOnlyCollection<DbcDocument> documents) : IDbcSignalLookup
    {
        public bool IsLoaded => documents.Count > 0;

        public bool ContainsSignal(string signalPath)
        {
            var dot = signalPath.IndexOf('.', StringComparison.Ordinal);
            if (dot <= 0 || dot == signalPath.Length - 1) return false;
            var messageName = signalPath[..dot];
            var signalName = signalPath[(dot + 1)..];
            return documents.Any(document =>
                document.Messages.Any(message => message.Name == messageName &&
                    message.Signals.Any(signal => signal.Name == signalName)));
        }
    }

    private static IEnumerable<PreflightIssue> ValidateChannelDeclarations(TestSuite suite)
    {
        if (suite.Channels is not { Count: > 0 } channels) yield break;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var channel in channels)
        {
            if (string.IsNullOrWhiteSpace(channel.Name))
            {
                yield return Critical("CHANNEL_NAME_INVALID", "通道声明缺少 name。");
                continue;
            }
            if (!seen.Add(channel.Name))
                yield return Critical("CHANNEL_DUPLICATE", $"通道声明重复: {channel.Name}");
        }
    }

    private static IEnumerable<PreflightIssue> ValidateEnvironmentReferences(TestSuite suite)
    {
        if (suite.Environment is not { Count: > 0 } nodes) yield break;
        var declared = suite.Channels?.Select(c => c.Name).ToHashSet(StringComparer.Ordinal)
            ?? new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            if (string.IsNullOrWhiteSpace(node.Channel))
            {
                if ((suite.Channels?.Count ?? 0) > 0)
                    yield return Critical("ENV_CHANNEL_MISSING",
                        $"环境节点 '{node.Name}' 未绑定通道。");
                continue;
            }
            if (!declared.Contains(node.Channel))
                yield return Critical("ENV_CHANNEL_DANGLING",
                    $"环境节点 '{node.Name}' 引用未声明通道 '{node.Channel}'。");
        }
    }

    private static PreflightIssue Critical(
        string code,
        string message,
        string? caseName = null,
        string? channelName = null,
        string? stepPath = null,
        string? suggestedAction = null) =>
        new(code, message, PreflightSeverity.Critical, caseName, channelName, stepPath, suggestedAction);

    private static PreflightIssue Warning(
        string code,
        string message,
        string? caseName = null,
        string? channelName = null,
        string? stepPath = null,
        string? suggestedAction = null) =>
        new(code, message, PreflightSeverity.Warning, caseName, channelName, stepPath, suggestedAction);
}
