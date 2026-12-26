using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;

namespace PeakCan.Host.Core.HIL.Regression;

// 部分模拟通道的多帧时间戳相同。用失败当时的帧标识、端口和内容摘要核对 ASC，不按时间猜测。
internal readonly record struct HilCiFrameStamp(ulong Us, ushort Handle, uint Id, bool Extended, FrameFlags Flags, string Digest)
{
    internal static HilCiFrameStamp From(ulong us, ushort handle, uint id, bool extended, FrameFlags flags,
        ReadOnlySpan<byte> data) => new(us, handle, id, extended, flags, Convert.ToHexString(SHA256.HashData(data)));
}

internal sealed record HilCiFailure(int Case, int Step, bool Timeout, HilCiFrameStamp[] Recent)
{
    internal static HilCiFailure From(int index, int ordinal, StepResult step) =>
        new(index, ordinal, IsTimeout(step.Kind, step.Status, step.Message),
            step.FramesAroundFailure?.TakeLast(50).Select(f => HilCiFrameStamp.From(f.Timestamp.TotalMicroseconds,
                f.Channel.Handle, f.Id.Raw, f.Id.IsExtended, f.Flags, f.Data.Span)).ToArray() ?? []);

    internal static bool IsTimeout(TestCaseStepKind kind, StepStatus status, string? message)
    {
        if (status != StepStatus.Failed || message is null) return false;
        return kind switch
        {
            TestCaseStepKind.WaitForFrame or TestCaseStepKind.WaitForSignal =>
                message.StartsWith("timeout waiting for ", StringComparison.OrdinalIgnoreCase),
            TestCaseStepKind.AssertResponseTime =>
                message.StartsWith("No response from ", StringComparison.OrdinalIgnoreCase),
            TestCaseStepKind.AssertDidValue or TestCaseStepKind.AssertVariable =>
                message.Contains("not available within ", StringComparison.Ordinal),
            _ => message.Contains("UDS response timeout", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("did not reconnect within ", StringComparison.Ordinal)
        };
    }
}

internal sealed record HilCiCapture(int Schema, string SnapshotHash, HilCaseLog?[][] Runs, HilCiFailure[][] Failures)
{
    internal const string IndexName = "index.json";
    private const int SizeLimit = 32 * 1024 * 1024;

    internal void Write(Stream stream)
    {
        JsonSerializer.Serialize(stream, this, HilRegressionFile.BaselineOptions);
        if (stream.Length > SizeLimit) throw new InvalidDataException("报文索引超过 32 MiB，请减少轮数。");
    }

    internal static HilCiCapture Read(Stream stream, HilRegressionBatch batch, string hash)
    {
        if (stream.Length is 0 or > SizeLimit) throw new InvalidDataException("报文索引大小无效。");
        var capture = JsonSerializer.Deserialize<HilCiCapture>(stream, HilRegressionFile.BaselineOptions);
        if (capture is not { Schema: 1 } || capture.SnapshotHash != hash || capture.Runs.Length != batch.Runs.Length ||
            capture.Failures.Length != batch.Runs.Length)
            throw new InvalidDataException("报文索引与目标快照不匹配。");
        for (var i = 0; i < batch.Runs.Length; i++)
        {
            var run = batch.Runs[i];
            if (capture.Runs[i] is not { } logs || logs.Length != run.Cases.Length)
                throw new InvalidDataException("报文索引用例数与目标快照不符。");
            var keys = new HashSet<(int, int)>();
            if (capture.Failures[i] is not { } failures || failures.Any(f => f is null ||
                !keys.Add((f.Case, f.Step)) || f.Case < 0 || f.Case >= logs.Length ||
                f.Step < 0 || f.Step >= run.Cases[f.Case].Steps.Length ||
                run.Cases[f.Case].Steps[f.Step].Status != StepStatus.Failed || f.Recent.Length > 50 ||
                f.Recent.Any(stamp => stamp.Digest is not { Length: 64 } || !stamp.Digest.All(char.IsAsciiHexDigit))))
                throw new InvalidDataException("报文索引的失败步骤与快照不符。");
            for (var j = 0; j < logs.Length; j++)
            {
                if (logs[j] is not { } log) continue;
                // 不接受外来路径，只能引用所选快照日志目录内本次运行的固定文件名。
                if (log.FileName != string.Create(CultureInfo.InvariantCulture, $"case_{j}_{run.Id:N}.asc") ||
                    log.Sha256.Length != 64 || !log.Sha256.All(char.IsAsciiHexDigit) ||
                    log.Steps?.Any(p => p.Key < 0 || p.Key >= run.Cases[j].Steps.Length ||
                        p.Value is null || p.Value.StartUs > p.Value.EndUs) == true)
                    throw new InvalidDataException("报文索引文件名或步骤范围无效。");
            }
        }
        return capture;
    }
}
