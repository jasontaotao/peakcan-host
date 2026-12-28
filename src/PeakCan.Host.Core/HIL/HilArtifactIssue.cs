namespace PeakCan.Host.Core.HIL;

/// <summary>本次运行中辅助产物（日志/报告）的失败，不改变测试步骤本身的状态。</summary>
public sealed record HilArtifactIssue(string Kind, string Message, string? Path);
