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

        var vm = _vmProvider() ?? throw new InvalidOperationException(
            $"uds.logAnalysis codec apply: VM 未物化 ({instanceId})");

        var filePath = config["filePath"]?.GetValue<string>() ?? "";
        var fingerprint = config["sourceFingerprint"]?.GetValue<string>() ?? "";
        if (string.IsNullOrWhiteSpace(filePath))
            throw new InvalidDataException("uds.logAnalysis 状态缺少 filePath");
        if (!WorkspaceFingerprint.IsValid(fingerprint))
            throw new InvalidDataException(
                "uds.logAnalysis 状态的 sourceFingerprint 不是合法指纹");

        var address = new UdsOfflineAddress(
            (ushort)config["channel"]!.GetValue<long>(),
            (uint)config["requestId"]!.GetValue<long>(),
            (uint)config["responseId"]!.GetValue<long>(),
            config["isExtended"]!.GetValue<bool>(),
            config["functionalId"] is JsonValue f ? (uint)f.GetValue<long>() : null);

        _logger.LogInformation(
            "uds.logAnalysis restore ({InstanceId}): {Path}", instanceId, filePath);

        // 同步发起、不等待：调用点在布局状态应用里，200MB 日志不能阻塞启动。
        _ = vm.RestoreFromWorkspace(filePath, address, fingerprint);
    }

    public JsonNode RemapPersistedSourceIds(
        JsonNode state, IReadOnlyDictionary<string, string> persistedSourceIdRemap)
        => state.DeepClone();
}
