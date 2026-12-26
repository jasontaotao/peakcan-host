using System.Collections.Generic;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.HIL.Core.HIL;

namespace PeakCan.Host.Infrastructure.HIL.Reporting;

/// <summary>一次 HIL 运行生成的报告产物。</summary>
public sealed record HilReportResult(string Html, string FilePath);

/// <summary>
/// HIL HTML 报告生成服务（WPF 面板消费出口）。生成自包含 HTML 报告并落盘到报告目录。
/// </summary>
public interface IHilReportService
{
    /// <summary>
    /// Generate the self-contained HTML report for <paramref name="result"/>, persist it to
    /// the report directory, append a trend entry, and return the HTML content + file path.
    /// When <paramref name="dbc"/> is provided, frames around failures are decoded into
    /// DBC signal values; otherwise they fall back to raw hex.
    /// </summary>
    HilReportResult Generate(TestSuiteResult result, DbcDocument? dbc = null);

    /// <summary>
    /// 多通道重载：dbcs 按 frame.Channel 选对应通道 DBC；未命中通道回落 fallbackDbc。
    /// 单通道调用应传 dbcs:null + fallbackDbc:dbc（等价于旧单 DBC 重载）。
    /// </summary>
    HilReportResult Generate(TestSuiteResult result,
        IReadOnlyDictionary<ChannelId, DbcDocument>? dbcs,
        DbcDocument? fallbackDbc = null,
        IReadOnlyList<ChannelConfig>? hardwareChannels = null);
}
