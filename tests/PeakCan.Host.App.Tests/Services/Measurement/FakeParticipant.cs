using PeakCan.Host.App.Services.Measurement;

namespace PeakCan.Host.App.Tests.Services.Measurement;

/// <summary>可控参与者：测试自己决定何时活动、何时翻转、何时失败。</summary>
public sealed class FakeParticipant : IMeasurementParticipant
{
    private bool _active;

    public FakeParticipant(string id, int stopOrder = 1, bool residual = false, string? confirmation = null)
    {
        ParticipantId = id;
        DisplayName = id;
        StopOrder = stopOrder;
        HasResidualAfterStop = residual;
        StopConfirmation = confirmation;
    }

    public string ParticipantId { get; }
    public string DisplayName { get; }
    public int StopOrder { get; }
    public bool HasResidualAfterStop { get; }
    public string? StopConfirmation { get; }
    public bool IsActive => _active;

    public int StopCalls { get; set; }
    public int StartCalls { get; set; }
    public bool ThrowOnStop { get; set; }
    public Func<Task<StartOutcome?>>? StartBehavior { get; set; }

    /// <summary>StopAsync 执行时回调（用于在停止过程中观测外部状态，例如写闸门）。</summary>
    public Action? StopObserver { get; set; }

    public Task<StopOutcome> StopAsync(CancellationToken ct)
    {
        StopCalls++;
        StopObserver?.Invoke();
        if (ThrowOnStop) throw new InvalidOperationException($"{ParticipantId} stop failed");
        _active = false;
        return Task.FromResult(new StopOutcome(
            ParticipantId, DisplayName,
            HasResidualAfterStop ? StopStatus.PartiallyStopped : StopStatus.Stopped,
            null));
    }

    public async Task<StartOutcome?> StartAsync(CancellationToken ct)
    {
        StartCalls++;
        if (StartBehavior is not null) return await StartBehavior();
        _active = true;
        return new StartOutcome(ParticipantId, DisplayName, true, null);
    }

    public event EventHandler? ActiveChanged;

    public void SetActive(bool value)
    {
        if (_active == value) return;
        _active = value;
        ActiveChanged?.Invoke(this, EventArgs.Empty);
    }
}
