using System.IO;
using PeakCan.Host.Core.Analysis.Uds;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.Services.Uds;

public sealed record UdsEvidenceFrame(int Index, ReplayFrame Frame, string Role)
{
    public string Direction => Frame.IsTransmit switch { true => "TX", false => "RX", _ => "—" };
    public string Identifier => Frame.IsExtended ? $"0x{Frame.Id:X8} EXT" : $"0x{Frame.Id:X3} STD";
    public string Hex => BitConverter.ToString(Frame.Data).Replace('-', ' ');
}

/// <summary>仅保留本次复核窗口；其它通道和窗口外的日志不随面板常驻。</summary>
internal sealed record UdsEvidenceWindow(
    IReadOnlyList<UdsEvidenceFrame> All, IReadOnlyList<UdsEvidenceFrame> Related,
    string Summary, string Limits)
{
    internal static async Task<UdsEvidenceWindow> LoadAsync(
        UdsEvidencePin pin, string path, IUdsOfflineTraceLoader loader, UdsOfflineAnalyzer analyzer,
        UdsOfflineDiagnostics diagnostics, string engineVersion, UdsOfflineReport? current, CancellationToken ct)
    {
        var log = await loader.LoadAsync(path, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (pin.Fingerprint != log.SourceFingerprint)
            throw new InvalidDataException("原日志指纹不符，文件内容已变化。请选择创建证据时的原件。");
        if (pin.FrameCount != log.Frames.Count)
            throw new InvalidDataException("解析帧数与固定时不同，无法按原帧序号定位。");

        var ordered = UdsOfflineAnalyzer.OrderForEvidence(log.Frames);
        // 本机预览复用原报告。跨机打开只接受按原地址重新配对后仍指向同一请求的事务。
        var report = current ?? analyzer.Analyze(new UdsOfflineAnalysisRequest(Guid.NewGuid(),
            log.SourceFingerprint, path, ordered, pin.Address, diagnostics, engineVersion), ct);
        ct.ThrowIfCancellationRequested();
        if (report.IsPartial || pin.TransactionIndex > report.Transactions.Count)
            throw new InvalidDataException("原事务缺失或分析不完整，无法复核。");
        var tx = report.Transactions[pin.TransactionIndex - 1];
        var actual = UdsEvidencePin.Capture(report, tx, pin.SourceRevision);
        if (actual.RequestIndex != pin.RequestIndex || actual.LastIndex != pin.LastIndex ||
            actual.FirstSeconds != pin.FirstSeconds || actual.LastSeconds != pin.LastSeconds ||
            actual.Outcome != pin.Outcome || actual.Nrc != pin.Nrc)
            throw new InvalidDataException("事务的帧序号、时间或结果与固定时不一致，无法复核。");

        var roles = new Dictionary<int, string>();
        foreach (var index in tx.Request.Evidence) roles[index] = "请求";
        foreach (var failure in report.ValidationFailures)
            if (roles.GetValueOrDefault(failure.TransactionRequestEvidenceIndex) == "请求")
                roles[failure.ResponseEvidenceIndex] = "校验失败";
        foreach (var response in tx.Responses)
            foreach (var index in response.Evidence) roles[index] = "响应";

        var start = pin.FirstSeconds - UdsEvidencePin.MarginSeconds;
        var end = pin.LastSeconds + UdsEvidencePin.MarginSeconds;
        var all = new List<UdsEvidenceFrame>();
        var related = new List<UdsEvidenceFrame>();
        // 按全文件序号取证。先筛选通道再编号会导致与报告中的证据号错位。
        for (var i = 0; i < ordered.Length; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            var frame = ordered[i];
            if (frame.Timestamp > end) break;
            if (frame.Timestamp < start || frame.Channel != pin.Address.Channel) continue;
            var row = new UdsEvidenceFrame(i, frame, roles.GetValueOrDefault(i, "背景"));
            all.Add(row);
            if (row.Role != "背景") related.Add(row);
        }
        if (related.Count == 0 || related.Count != roles.Count)
            throw new InvalidDataException("部分事务帧缺失或超出时间窗，无法完整复核。");

        var limits = new List<string>();
        if (start < report.LogStart || end > report.LogEnd)
            limits.Add("时间窗超出日志边界，已按可用记录截取");
        if (!tx.Request.IsComplete || tx.IncompleteResponses != 0 || tx.Responses.Any(r => !r.IsComplete))
            limits.Add("存在未重组完整的报文，请检查缺帧");
        if (tx.IsAmbiguous) limits.Add("请求与响应的配对有歧义");
        if (tx.FinalKind == UdsFinalKind.None) limits.Add("未观测到最终响应，不能据此判定超时");
        if (pin.EngineVersion != engineVersion) limits.Add($"分析版本不同，当前为 {engineVersion}");
        if (pin.OdxLoaded && !diagnostics.OdxLoaded) limits.Add("当前未加载原分析使用的 ODX");
        limits.Add("仅复核原始帧，不校验 ODX 或 DBC 译码");
        var result = tx.FinalNrc is byte nrc ? $"{tx.FinalKindDisplay} NRC 0x{nrc:X2}" : tx.FinalKindDisplay;
        var summary = $"{result}  ·  {all.Count:N0} 帧，其中事务相关 {related.Count:N0} 帧";
        return new(all, related, summary, string.Join("。", limits) + "。");
    }
}
