using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.App.Models;

namespace PeakCan.Host.App.ViewModels;

/// <summary>列表结构编辑：运行中锁定结构，避免发送一半被改行。</summary>
public sealed partial class TransmitViewModel
{
    private bool CanEditRows() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanEditRows))]
    private void AddRow()
    {
        var row = NewRow();
        Rows.Add(row);
        SelectedRow = row;
    }

    [RelayCommand(CanExecute = nameof(CanEditRows))]
    private void RemoveRow()
    {
        if (SelectedRow is null) return;
        var index = Rows.IndexOf(SelectedRow);
        Rows.Remove(SelectedRow);
        SelectedRow = Rows.Count > 0 ? Rows[Math.Min(index, Rows.Count - 1)] : null;
    }

    [RelayCommand(CanExecute = nameof(CanEditRows))]
    private void DuplicateRow()
    {
        if (SelectedRow is null) return;
        var source = SelectedRow;
        var clone = new TransmitRow
        {
            Kind = source.Kind,
            RawId = source.RawId,
            DataHex = source.DataHex,
            IsExtended = source.IsExtended,
            IsFd = source.IsFd,
            IsRtr = source.IsRtr,
            IsBitRateSwitch = source.IsBitRateSwitch,
            IsErrorStateIndicator = source.IsErrorStateIndicator,
            DbcMessageName = source.DbcMessageName,
            PgnHex = source.PgnHex,
            Priority = source.Priority,
            SourceAddressHex = source.SourceAddressHex,
            DestinationAddressHex = source.DestinationAddressHex,
            TpMode = source.TpMode,
            PayloadHex = source.PayloadHex,
            Channel = source.Channel,
            PeriodMs = source.PeriodMs,
        };
        foreach (var signal in source.SignalValues)
            clone.SignalValues.Add(new DbcSignalValue { Signal = signal.Signal, Name = signal.Name, Value = signal.Value });

        var index = Rows.IndexOf(source);
        Rows.Insert(index + 1, clone);
        SelectedRow = clone;
    }

    [RelayCommand(CanExecute = nameof(CanEditRows))]
    private void MoveUp()
    {
        if (SelectedRow is null) return;
        var index = Rows.IndexOf(SelectedRow);
        if (index > 0) Rows.Move(index, index - 1);
    }

    [RelayCommand(CanExecute = nameof(CanEditRows))]
    private void MoveDown()
    {
        if (SelectedRow is null) return;
        var index = Rows.IndexOf(SelectedRow);
        if (index >= 0 && index < Rows.Count - 1) Rows.Move(index, index + 1);
    }

    [RelayCommand(CanExecute = nameof(CanEditRows))]
    private void ClearRows()
    {
        Rows.Clear();
        SelectedRow = null;
    }

    /// <summary>一键把下方编辑详情切到主区/还原为“列表 + 下方详情”。</summary>
    [RelayCommand]
    private void ToggleEditorMaximized() => IsEditorMaximized = !IsEditorMaximized;
}
