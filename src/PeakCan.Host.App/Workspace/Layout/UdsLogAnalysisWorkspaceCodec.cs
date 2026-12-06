using System.IO;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.Core.Analysis.Uds;

namespace PeakCan.Host.App.Workspace.Layout;

/// <summary>
/// 9e：uds.logAnalysis 的视图状态。只保存文件与分析配置；
/// 选中事务与共享证据属于 9f，不在这里。
/// </summary>
public sealed class UdsLogAnalysisWorkspaceCodec(
    Func<UdsLogAnalysisViewModel?> vmProvider,
    ILogger<UdsLogAnalysisWorkspaceCodec> logger) : IWorkspaceViewStateCodec
{
    private const string ConfigKey = "udsOffline";

    private readonly Func<UdsLogAnalysisViewModel?> _vmProvider =
        vmProvider ?? throw new ArgumentNullException(nameof(vmProvider));
    private readonly ILogger<UdsLogAnalysisWorkspaceCodec> _logger =
        logger ?? throw new ArgumentNullException(nameof(logger));

    public JsonNode Capture(
        string instanceId, JsonNode originalState, WorkspaceViewStateContext context)
    {
        var state = (JsonObject)originalState.DeepClone();
        var vm = _vmProvider();
        if (vm?.Report is not { } report || string.IsNullOrWhiteSpace(report.SourcePath))
        {
            // 恢复分析在途或资源未恢复时 Report 为 null；那不是用户删除配置，
            // 保存必须保留原引用。
            if ((vm?.IsRestorePending == true || vm?.IsRestoreUnresolved == true)
                && state.ContainsKey(ConfigKey))
                return state;
            // 启动在 S5 之前结束（部分恢复）时 VM 从未应用状态；视图状态里的
            // unresolved 标记同样是「资源未恢复」的结构化出口，保存不得清除。
            if (state[ConfigKey] is JsonObject existing
                && existing["unresolved"] is JsonValue mark
                && mark.TryGetValue<bool>(out var unresolvedMark)
                && unresolvedMark)
            {
                return state;
            }
            // 没有报告就没有可恢复的配置：清掉旧配置，未知字段保留。
            state.Remove(ConfigKey);
            return state;
        }

        // **只信报告冻结的地址**：用户可能改了输入框但没重新分析。
        // 数值统一存 long：JSON 解析回来时 GetValue<long> 对整数节点稳定。
        var config = new JsonObject
        {
            ["filePath"] = report.SourcePath,
            ["sourceFingerprint"] = report.SourceId,
            ["channel"] = (long)report.Address.Channel,
            ["requestId"] = (long)report.Address.RequestId,
            ["responseId"] = (long)report.Address.ResponseId,
            ["isExtended"] = report.Address.IsExtended,
        };
        if (report.Address.FunctionalId is { } functional)
            config["functionalId"] = (long)functional;
        state[ConfigKey] = config;
        return state;
    }

    public void Apply(string instanceId, JsonNode state, WorkspaceViewStateContext context)
    {
        if (state is not JsonObject obj
            || !obj.TryGetPropertyValue(ConfigKey, out var node)
            || node is not JsonObject config)
        {
            return;
        }

        // 9e §3.4：启动 S2 在 Commit 前应用 state，只等 S5/物化再启动分析。
        if (!context.IsRestoreCommitted) return;

        var vm = _vmProvider() ?? throw new InvalidOperationException(
            $"uds.logAnalysis codec apply: VM 未物化 ({instanceId})");

        var filePath = config["filePath"]?.GetValue<string>() ?? "";
        var fingerprint = config["sourceFingerprint"]?.GetValue<string>() ?? "";
        if (string.IsNullOrWhiteSpace(filePath))
            throw new InvalidDataException("uds.logAnalysis 状态缺少 filePath");
        if (!WorkspaceFingerprint.IsValid(fingerprint))
            throw new InvalidDataException(
                "uds.logAnalysis 状态的 sourceFingerprint 不是合法指纹");

        // 数值越界必须显式失败：unchecked 截断会把错误配置改写成另一个”合法”地址。
        var channel = ReadLong(config, "channel");
        if (channel is < 0 or > ushort.MaxValue)
            throw new InvalidDataException(
                $"uds.logAnalysis 状态的 channel 越界：{channel}");
        var requestId = ReadId(config, "requestId");
        var responseId = ReadId(config, "responseId");
        var functionalId = config["functionalId"] is JsonValue
            ? ReadId(config, "functionalId")
            : (uint?)null;
        if (config["isExtended"] is not JsonValue extendedValue
            || !extendedValue.TryGetValue<bool>(out var isExtended))
            throw new InvalidDataException("uds.logAnalysis 状态缺少 isExtended");

        var address = new UdsOfflineAddress(
            (ushort)channel, requestId, responseId, isExtended, functionalId);

        // 9e §3.4：unresolved 状态只恢复配置，不发起分析（文件缺失/内容变化未决策）。
        var unresolved = config["unresolved"] is JsonValue unresolvedValue
            && unresolvedValue.TryGetValue<bool>(out var flag) && flag;

        _logger.LogInformation(
            "uds.logAnalysis restore ({InstanceId}): {Path}", instanceId, filePath);

        // 同步发起、不等待：调用点在布局状态应用里，200MB 日志不能阻塞启动。
        _ = vm.RestoreFromWorkspace(filePath, address, fingerprint, allowAnalysis: !unresolved);
    }

    public JsonNode RemapPersistedSourceIds(
        JsonNode state, IReadOnlyDictionary<string, string> persistedSourceIdRemap)
        => state.DeepClone();

    private static long ReadLong(JsonObject config, string key)
    {
        if (config[key] is not JsonValue value || !value.TryGetValue<long>(out var number))
            throw new InvalidDataException($"uds.logAnalysis 状态缺少合法数值：{key}");
        return number;
    }

    private static uint ReadId(JsonObject config, string key)
    {
        var value = ReadLong(config, key);
        if (value is < 0 or > uint.MaxValue)
            throw new InvalidDataException($"uds.logAnalysis 状态的 {key} 越界：{value}");
        return (uint)value;
    }
}
