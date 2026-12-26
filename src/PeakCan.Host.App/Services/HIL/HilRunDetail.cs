using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core.HIL;

namespace PeakCan.Host.App.Services.HilHistory;

internal sealed record HilReviewDbc(ushort? Handle, string Path, string Sha256);

/// <summary>用运行输入指纹核对资源版本，不序列化诊断密钥或设备配置文件。</summary>
internal sealed record HilReviewInputs(string? Fingerprint, string? Issue, HilReviewDbc[]? Dbcs = null)
{
    internal static async Task<HilReviewInputs> CaptureAsync(HilRunRequest request, CancellationToken ct)
    {
        var paths = new List<string?> { request.SuitePath, request.DbcPath, request.TracePath,
            request.EcuScriptPath, request.MatrixPath, request.SecOcConfigPath };
        var channels = request.HardwareChannels ?? [];
        var firstChannelPath = paths.Count;
        paths.AddRange(channels.Select(c => c.DbcPath));

        try
        {
            var hashes = new List<string?>();
            foreach (var path in paths)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    hashes.Add(null);
                    continue;
                }
                if (!File.Exists(path)) return new(null, $"缺少输入文件 {Path.GetFileName(path)}");
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
                hashes.Add(Convert.ToHexString(hash));
            }

            // 声明顺序决定默认通道。仅勾选失败用例重跑不改变步骤身份。
            var identity = new
            {
                request.Mode, request.HardwareChannel, request.EnableFaultInjection,
                request.UdsRequestId, request.UdsResponseId, hashes,
                Channels = channels.Select(c => new { c.Name, c.Handle, c.BaudRate, c.Fd, c.UdsRequestId, c.UdsResponseId })
            };
            // 与运行器使用相同的通道配置。复用输入核对得到的哈希，不再读一次文件。
            var dbcs = new List<HilReviewDbc>();
            if (channels.Count == 0 && hashes[1] is { } single)
                dbcs.Add(new(null, Path.GetFullPath(request.DbcPath), single));
            for (var i = 0; i < channels.Count; i++)
            {
                var config = channels[i];
                var hash = hashes[config.DbcPath is null ? 1 : firstChannelPath + i];
                if (hash is not null && HilReviewStep.ParseHandle(config.Handle) is { } handle)
                    dbcs.Add(new(handle, Path.GetFullPath(config.DbcPath ?? request.DbcPath), hash));
            }
            return new(Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(identity))), null,
                dbcs.ToArray());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new(null, "运行取消，未完成输入核对");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new(null, "无法读取运行输入，不能核对版本");
        }
    }
}

public sealed record HilReviewFrame(int Number, ulong Microseconds, ushort Handle, uint Id,
    bool Extended, string Flags, string Hex)
{
    public string Port => Handle == 0 ? "未标记" : $"0x{Handle:X}";
    public string Identifier => Extended ? $"0x{Id:X8} EXT" : $"0x{Id:X3} STD";
    public string Time => new Timestamp(Microseconds).ToString();
}

internal sealed record HilReviewStep(
    int Index, string? Path, int? Iteration, TestCaseStepKind Kind, string? Label, StepStatus Status,
    string? Channel, string? Port, int ElapsedMs, string? Expected, string? Actual, string? Message,
    HilReviewFrame[] Frames, bool FramesExcluded)
{
    internal static HilReviewStep Capture(StepResult step, HilRunRequest request)
    {
        var channels = request.HardwareChannels;
        var binding = string.IsNullOrEmpty(step.Channel)
            ? (channels is { Count: > 0 } ? channels[0] : null)
            : channels?.FirstOrDefault(c => c.Name == step.Channel);
        var port = binding?.Handle ?? (channels is not { Count: > 0 } ? request.HardwareChannel : null);
        var frames = step.Status == StepStatus.Failed ? step.FramesAroundFailure : null;
        var recent = frames?.TakeLast(50).ToArray() ?? [];
        var handle = ParseHandle(port);
        var routed = channels is { Count: > 0 } && binding is null ? [] :
            recent.Where(f => handle is null || f.Channel.Handle == handle).ToArray();

        return new(step.StepIndex, step.Path, step.Iteration, step.Kind, step.Label, step.Status,
            binding?.Name ?? step.Channel, port, step.ElapsedMs, step.ExpectedValue, step.ActualValue,
            step.Status == StepStatus.Failed ? step.Message : null,
            routed.Select((f, i) => new HilReviewFrame(i + 1,
                f.Timestamp.TotalMicroseconds, f.Channel.Handle, f.Id.Raw, f.Id.IsExtended, f.Flags.ToString(),
                BitConverter.ToString(f.Data.ToArray()).Replace('-', ' '))).ToArray(), routed.Length != recent.Length);
    }

    internal static ushort? ParseHandle(string? port)
    {
        if (string.IsNullOrEmpty(port)) return null;
        if (port.StartsWith("USB", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(port.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                && number is >= 1 and <= 16 ? (ushort)(0x50 + number) : null;
        var hex = port.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? port.AsSpan(2) : port.AsSpan();
        return ushort.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var handle) ? handle : null;
    }

    internal HilStepPosition Position => new(Index, Path, Iteration, Kind, Label, Channel, Port);
    internal bool SamePosition(HilReviewStep step) => Position == step.Position;
}

internal readonly record struct HilStepPosition(int Index, string? Path, int? Iteration, TestCaseStepKind Kind,
    string? Label, string? Channel, string? Port);

internal sealed record HilReviewCase(string Id, string Name, bool Passed, string? Reason, HilReviewStep[] Steps,
    HilCaseLog? Log = null)
{
    internal bool IsContainerSummary(int i)
    {
        var step = Steps[i];
        return step.Kind is TestCaseStepKind.If or TestCaseStepKind.Repeat or TestCaseStepKind.Loop
            && i + 1 < Steps.Length && Steps[i + 1].Index == step.Index
            && Steps[i + 1].Path is { } next &&
            next.StartsWith((step.Path ?? step.Index.ToString(CultureInfo.InvariantCulture)) + ".", StringComparison.Ordinal);
    }

    // 趋势和复盘使用同一组叶步骤，避免把容器汇总重复计算成另一处故障。
    internal IEnumerable<int> FailureOrdinals()
    {
        if (Passed) yield break;
        var found = false;
        for (var i = 0; i < Steps.Length; i++)
        {
            var step = Steps[i];
            if (step.Status != StepStatus.Failed || IsContainerSummary(i)) continue;
            found = true;
            yield return i;
        }
        if (!found) yield return -1;
    }
}

internal sealed record HilReviewBus(string Name, string Handle, bool? Fd, string? BaudRate)
{
    internal string Protocol => Fd switch { true => "CAN FD", false => "CAN", null => "未记录帧格式" };
}

internal sealed record HilReviewSettings(bool CaptureCaseLogs, bool FaultInjection, HilReviewBus[] Channels)
{
    internal static HilReviewSettings Capture(HilRunRequest request)
    {
        // 只保留复核需要的通道参数，不持久化请求中的安全配置与凭据。
        HilReviewBus[] buses = request.HardwareChannels is { Count: > 0 } channels
            ? channels.Select(c => new HilReviewBus(c.Name, c.Handle, c.Fd, c.BaudRate?.Name)).ToArray()
            : request.HardwareChannel is { Length: > 0 } handle ? [new("默认通道", handle, null, null)] : [];
        return new(request.CaptureCaseLogs, request.EnableFaultInjection, buses);
    }
}

internal sealed record HilRunDetail(Guid Id, HilReviewInputs Inputs, HilReviewCase[] Cases,
    HilReviewSettings? Settings = null)
{
    public static HilRunDetail Capture(HilRunRequest request, TestSuiteResult result, HilReviewInputs inputs,
        IReadOnlyDictionary<int, HilCaseLog>? logs = null)
        => new(Guid.NewGuid(), inputs, result.CaseResults.Select((c, index) =>
            new HilReviewCase(c.TestCaseId, c.TestCaseName, c.Passed, c.FailureReason,
                c.StepResults.Select(s => HilReviewStep.Capture(s, request)).ToArray(),
                request.CaptureCaseLogs ? logs?.GetValueOrDefault(index) : null)).ToArray(),
            HilReviewSettings.Capture(request));
}
