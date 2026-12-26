using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.App.ViewModels;

/// <summary>实时连接与离线来源使用相同的交互，文件解析与默认库完全隔离。</summary>
public sealed partial class ChannelDbcPickerViewModel(DbcService service, IFileDialogService? dialog) : ObservableObject
{
    public sealed record Choice(ushort Handle, string Label);
    private ChannelDbcBindings? _bindings;

    [ObservableProperty] private string _sourceLabel = "";
    [ObservableProperty] private IReadOnlyList<Choice> _choices = [];
    [ObservableProperty] private string _error = "";
    [ObservableProperty] private Choice? _selected;

    public bool HasChannels => Choices.Count > 0;
    public DbcDocument? Document => Selected is { } ch && _bindings is not null
        ? _bindings[ch.Handle].Resolve(service.Current) : null;
    public string? FilePath => Document?.SourcePath ?? (Selected is { } ch ? _bindings?[ch.Handle].Path : null);
    public event Action? SelectionChanged;

    public string UnboundHint
    {
        get
        {
            if (_bindings is null || Choices.Count < 2) return "";
            var count = _bindings.Snapshot.Values.Count(b => b.Resolve(service.Current) is null);
            return count == 0 ? "" : $"{count}/{Choices.Count} 路仅显示原始帧";
        }
    }

    public string Summary
    {
        get
        {
            if (Selected is not { } ch || _bindings is null) return "请选择通道";
            var entry = _bindings[ch.Handle];
            var name = Path.GetFileName(FilePath);
            if (Document is null)
                return entry.Shared ? "尚未加载默认库"
                    : entry.Path is null ? "未绑定，仅显示原始帧" : $"文件缺失或已变更，请重新绑定 {name}";
            return (entry.Shared ? "共用默认库 · " : "独立库 · ") + name;
        }
    }

    internal void SetSource(ChannelDbcBindings? bindings, string label, Func<ushort, string>? describe = null)
    {
        var previous = ReferenceEquals(_bindings, bindings) ? Selected?.Handle : null;
        _bindings = bindings;
        SourceLabel = label;
        Choices = bindings?.Snapshot.Keys.Order().Select(h =>
            new Choice(h, describe?.Invoke(h) ?? $"0x{h:X2}")).ToArray() ?? [];
        Selected = Choices.FirstOrDefault(c => c.Handle == previous) ?? (Choices.Count > 0 ? Choices[0] : null);
        OnPropertyChanged(nameof(HasChannels));
        Refresh();
    }

    partial void OnSelectedChanged(Choice? value) => Refresh();

    internal void Refresh()
    {
        Error = "";
        OnPropertyChanged(nameof(Document));
        OnPropertyChanged(nameof(UnboundHint));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(FilePath));
        SelectionChanged?.Invoke();
    }

    [RelayCommand]
    private async Task BindAsync()
    {
        if (_bindings is not { } bindings || Selected is not { } selected) return;
        var before = bindings.Snapshot;
        var path = dialog?.ShowOpenDialog("DBC 文件 (*.dbc)|*.dbc");
        if (string.IsNullOrWhiteSpace(path)) return;
        Error = "";
        var staged = service.CreateStagingClone();
        string? failure = null;
        staged.LoadFailed += e => failure = e.Message;
        await staged.LoadAsync(path);
        if (!ReferenceEquals(_bindings, bindings) || !ReferenceEquals(before, bindings.Snapshot)
            || Selected != selected)
        {
            Error = "来源或通道已变更，本次绑定已取消";
            return;
        }
        if (staged.Current is not { } document)
        {
            Error = $"未更改绑定。{failure ?? "无法加载文件"}";
            return;
        }
        bindings.Bind(selected.Handle, document, staged.ContentHash);
        Refresh();
    }

    [RelayCommand]
    private void Share()
    {
        if (Selected is { } ch) _bindings?.ShareDefault(ch.Handle);
        Refresh();
    }

    [RelayCommand]
    private void Unbind()
    {
        if (Selected is { } ch) _bindings?.Unbind(ch.Handle);
        Refresh();
    }
}
