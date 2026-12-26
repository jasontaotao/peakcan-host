namespace PeakCan.Host.App.Services.Measurement;

/// <summary>
/// 模块声明的测量任务。TaskId 是全局稳定标识，必须与参与者 ParticipantId 一致。
/// </summary>
public sealed record MeasurementTaskDescriptor(
    string ModuleId,
    string TaskId,
    Func<IServiceProvider, IMeasurementParticipant> Create);
