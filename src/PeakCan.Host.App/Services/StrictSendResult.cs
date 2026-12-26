using PeakCan.HIL.Core;

namespace PeakCan.Host.App.Services;

/// <summary>结构化 strict 发送失败分类，调用方不得解析错误文案。</summary>
public enum SendFailureKind
{
    None,
    NotConnected,
    StopRejected,
    ChannelUnavailable,
    WriteFailed,
}

/// <summary>Strict 发送结果：保留旧 <see cref="Result{T}"/> 兼容性并附带失败分类。</summary>
public readonly record struct StrictSendResult(Result<Unit> Result, SendFailureKind FailureKind)
{
    public bool IsSuccess => Result.IsSuccess;

    public static StrictSendResult Ok => new(Result<Unit>.Ok(default), SendFailureKind.None);

    public static StrictSendResult Fail(SendFailureKind kind, ErrorCode code, string message)
        => new(Result<Unit>.Fail(code, message), kind);

    public static StrictSendResult FromWriteResult(Result<Unit> result)
        => result.IsSuccess ? Ok : new(result, SendFailureKind.WriteFailed);
}
