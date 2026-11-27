using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models.Bench;

namespace PeakCan.Host.App.ViewModels.Bench;

/// <summary>组头：一个 DBC 报文一张卡组。分支选择器是报文级唯一 muxor 入口。</summary>
public sealed partial class BenchGroupViewModel : ObservableObject
{
    public BenchGroupViewModel(Message message, ushort? branch)
    {
        Message = message;
        // 分支缺省取 DBC 里最小的 mux 值；持久化值由面板传入（重载后仍按布局恢复）。
        Branch = branch ?? FirstBranchOf(message);
        BranchOptions = message.Signals
            .Where(s => s.IsMultiplexed && s.MultiplexValue is not null)
            .Select(s => s.MultiplexValue!.Value)
            .Distinct().OrderBy(v => v).ToArray();

        // ArmedCount 是派生值：卡片增删与逐卡武装都要通知绑定方（否则组头计数停在旧值）。
        Cards.CollectionChanged += OnCardsChanged;
    }

    public Message Message { get; }
    public string MessageName => Message.Name;
    public uint MessageId => Message.Id;
    public byte Dlc => Message.Dlc;
    public bool HasMux => Message.IsMultiplexed;
    public IReadOnlyList<ushort> BranchOptions { get; }

    public ObservableCollection<BenchCardViewModel> Cards { get; } = new();

    [ObservableProperty] private ushort? _branch;
    [ObservableProperty] private bool _isStopped;
    [ObservableProperty] private bool _isCollapsed;
    [ObservableProperty] private string _statusText = "未启动";
    [ObservableProperty] private string? _error;

    public int ArmedCount => Cards.Count(c => c.Role == BenchCardRole.Ctrl && c.IsArmed);

    private void OnCardsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (BenchCardViewModel card in e.OldItems) card.PropertyChanged -= OnCardPropertyChanged;
        }
        if (e.NewItems is not null)
        {
            foreach (BenchCardViewModel card in e.NewItems) card.PropertyChanged += OnCardPropertyChanged;
        }
        OnPropertyChanged(nameof(ArmedCount));
    }

    private void OnCardPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BenchCardViewModel.IsArmed))
        {
            OnPropertyChanged(nameof(ArmedCount));
        }
    }

    private static ushort? FirstBranchOf(Message message)
        => message.Signals.Where(s => s.IsMultiplexed && s.MultiplexValue is not null)
            .Select(s => s.MultiplexValue!.Value).Distinct().OrderBy(v => v).Cast<ushort?>().FirstOrDefault();
}
