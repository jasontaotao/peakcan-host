using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.App.Services.Bench;

/// <summary>一拍要发的东西：通道 + 每个报文的武装值。</summary>
public sealed record BenchSendPlan(
    ChannelId ChannelId,
    IReadOnlyList<BenchSendTarget> Targets);

/// <summary>
/// 单个报文的发送目标。<see cref="Message"/>.Name 是 GroupErrors 的键。
/// </summary>
/// <param name="Branch">组级 mux 分支；非 muxed 报文为 null。</param>
/// <param name="ArmedValues">武装卡的当前值；key 集合即武装名单（不另传一份名单）。</param>
public sealed record BenchSendTarget(
    Message Message,
    ushort? Branch,
    IReadOnlyDictionary<string, double> ArmedValues);

public enum BenchStopReason { Manual, NoChannel, ChannelChanged, SendFailures, DbReload, AppShutdown }

public sealed record BenchCyclicStatus(
    bool IsRunning,
    BenchStopReason? StopReason,
    long SuccessCount,
    long FailureCount,
    long LastSendTickCount64,
    IReadOnlyDictionary<string, string> GroupErrors);

public sealed record BenchSendOnceResult(
    bool IsSuccess,
    string? Error,
    IReadOnlyDictionary<string, string> GroupErrors);
