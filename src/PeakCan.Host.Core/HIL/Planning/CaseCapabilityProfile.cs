using System.Collections.Generic;
using PeakCan.HIL.Core.HIL.Contracts;

namespace PeakCan.Host.Core.HIL.Planning;

/// <summary>用例步骤对 DBC 的需求类别。</summary>
public enum CaseDbcNeedKind
{
    SignalStep,
    SignalExpression,
    EnvironmentSignal,
}

/// <summary>一条需要 DBC 支持的用例需求；动态项表示目标或表达式只能在运行时确定。</summary>
public sealed record CaseDbcNeed(
    string? Channel,
    CaseDbcNeedKind Kind,
    string? MessageName,
    string? SignalName,
    string StepPath,
    bool IsDynamic,
    string? NodeName = null);

/// <summary>一条用例内的故障注入动作。</summary>
public sealed record CaseFaultAction(
    string? Channel,
    FaultType Type,
    FaultDirection Direction,
    string? FaultId,
    string StepPath);

/// <summary>单个用例的能力画像：故障动作、DBC 需求、目标通道、环境依赖与验证能力。</summary>
public sealed record CaseCapabilityProfile(
    IReadOnlyList<CaseFaultAction> Faults,
    IReadOnlyList<CaseDbcNeed> DbcNeeds,
    IReadOnlyList<string> Channels,
    bool UsesEnvironment,
    bool HasVerification);
