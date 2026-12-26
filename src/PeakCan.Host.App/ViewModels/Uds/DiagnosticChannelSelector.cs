using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.Core.Uds;

namespace PeakCan.Host.App.ViewModels.Uds;

/// <summary>所有在线诊断页共享。单路首次连接自动绑定，多路必须手动确认。</summary>
public sealed partial class DiagnosticChannelSelector : ObservableObject, IDisposable
{
    public sealed record Option(ushort Handle, string Label);

    private readonly IConnectedChannelsSource _channels;
    private readonly DiagnosticChannelRoute _route;
    private readonly UdsClient _client;
    private readonly DiagnosticOperationGate _gate;
    private long _epoch = -1;

    internal DiagnosticChannelSelector(IConnectedChannelsSource channels, DiagnosticChannelRoute route,
        UdsClient client, DiagnosticOperationGate gate)
    {
        _channels = channels;
        _route = route;
        _client = client;
        _gate = gate;
        channels.Changed += Refresh;
        Refresh();
    }

    public IReadOnlyList<Option> Options { get; private set; } = Array.Empty<Option>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReady))]
    [NotifyCanExecuteChangedFor(nameof(ApplyCommand))]
    private Option? _candidate;

    [ObservableProperty] private string _status = "请先连接设备";

    public bool IsReady => Candidate is { } choice && _route.Current?.Channel.Handle == choice.Handle;
    public event Action? TargetChanged;

    private void Refresh()
    {
        var connected = _channels.Current;
        if (_epoch == _channels.Epoch && Options.Count == connected.Count) return;
        var wasEmpty = Options.Count == 0;
        _epoch = _channels.Epoch;
        Candidate = null;
        Options = connected.Select(c => new Option(c.Handle,
            string.IsNullOrWhiteSpace(c.Name) ? $"0x{c.Handle:X2}" : $"{c.Name} · 0x{c.Handle:X2}")).ToArray();
        OnPropertyChanged(nameof(Options));
        OnPropertyChanged(nameof(IsReady));
        Status = Options.Count == 0 ? "请先连接设备" : "请选择并确认诊断通道";
        if (!wasEmpty) TargetChanged?.Invoke();
        if (Options.Count == 1)
        {
            Candidate = Options[0];
            // 仅首次单通道连接可自动绑定。曾断开或更换设备后，即使句柄相同也须重新确认。
            if (wasEmpty && _epoch == 0) Apply();
        }
    }

    partial void OnCandidateChanged(Option? value)
    {
        if (value is not null)
            Status = IsReady ? $"已绑定 {value.Label}" : "请确认选择后再开始诊断";
    }

    private bool CanApply() => Candidate is not null && !IsReady;

    [RelayCommand(CanExecute = nameof(CanApply))]
    private void Apply()
    {
        if (Candidate is not { } choice || IsReady || !Options.Contains(choice)) return;
        if (_gate.CurrentOwner is not null)
        {
            Status = "刷写或 HIL 运行中，不能切换诊断通道";
            return;
        }
        if (!_route.TryBind(_client, choice.Handle, out var error))
        {
            Status = error ?? "诊断通道绑定失败";
            return;
        }
        Status = $"已绑定 {choice.Label}";
        OnPropertyChanged(nameof(IsReady));
        ApplyCommand.NotifyCanExecuteChanged();
        TargetChanged?.Invoke();
    }

    public void Dispose() => _channels.Changed -= Refresh;
}
