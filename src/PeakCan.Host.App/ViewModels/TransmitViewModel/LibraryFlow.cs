using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.J1939;
using PeakCan.Host.App.Models;
using PeakCan.Host.App.Services.Transmit;

namespace PeakCan.Host.App.ViewModels;

/// <summary>命名配置的存取：库是唯一真值，内存集合只做展示。</summary>
public sealed partial class TransmitViewModel
{
    [RelayCommand(CanExecute = nameof(CanEditRows))]
    private void SaveConfig()
    {
        var name = (SaveNameText ?? "").Trim();
        if (name.Length == 0)
        {
            Status = "配置名称必填";
            return;
        }

        var config = new SavedTransmitConfig(
            name, DefaultChannelId?.Handle, RunMode, DelayMs, Iterations,
            Rows.Select(ToSaved).ToList(), DateTimeOffset.UtcNow);
        try
        {
            _library.Add(config);
            var index = Configs.ToList().FindIndex(c => c.Name == name);
            if (index >= 0) Configs[index] = config;
            else Configs.Add(config);
            Status = $"已保存 '{name}'";
        }
        catch (Exception ex)
        {
            Status = $"保存失败：{ex.Message}";
            _logger.LogError(ex, "Transmit config save failed");
        }
    }

    [RelayCommand(CanExecute = nameof(CanEditRows))]
    private void LoadConfig()
    {
        if (SelectedConfig is null) return;
        DefaultChannelId = SelectedConfig.DefaultChannelId is { } id ? new ChannelId(id) : null;
        RunMode = SelectedConfig.Mode;
        DelayMs = SelectedConfig.DelayMs;
        Iterations = SelectedConfig.Iterations;
        Rows.Clear();
        foreach (var saved in SelectedConfig.Rows)
            Rows.Add(FromSaved(saved));
        SelectedRow = Rows.Count > 0 ? Rows[0] : null;
        Status = $"已加载 '{SelectedConfig.Name}'";
        NotifyCommands();
    }

    [RelayCommand(CanExecute = nameof(CanEditRows))]
    private void DeleteConfig()
    {
        if (SelectedConfig is null) return;
        try
        {
            if (_library.Remove(SelectedConfig.Name))
            {
                Configs.Remove(SelectedConfig);
                Status = $"已删除 '{SelectedConfig.Name}'";
            }
        }
        catch (Exception ex)
        {
            Status = $"删除失败：{ex.Message}";
            _logger.LogError(ex, "Transmit config delete failed");
        }
    }

    private static SavedTransmitRow ToSaved(TransmitRow row) => new()
    {
        Kind = row.Kind,
        RawId = row.RawId,
        DataHex = row.DataHex,
        IsExtended = row.IsExtended,
        IsFd = row.IsFd,
        IsRtr = row.IsRtr,
        IsBitRateSwitch = row.IsBitRateSwitch,
        IsErrorStateIndicator = row.IsErrorStateIndicator,
        DbcMessageName = row.DbcMessageName,
        SignalValues = row.SignalValues
            .Select(s => new SavedSignalValue { Name = s.Name, Value = s.Value }).ToList(),
        PgnHex = row.PgnHex,
        Priority = row.Priority,
        SourceAddressHex = row.SourceAddressHex,
        DestinationAddressHex = row.DestinationAddressHex,
        TpMode = (int)row.TpMode,
        PayloadHex = row.PayloadHex,
        ChannelId = row.Channel?.Handle,
        PeriodMs = row.PeriodMs,
    };

    private static TransmitRow FromSaved(SavedTransmitRow saved)
    {
        var row = new TransmitRow
        {
            Kind = saved.Kind,
            RawId = saved.RawId,
            DataHex = saved.DataHex,
            IsExtended = saved.IsExtended,
            IsFd = saved.IsFd,
            IsRtr = saved.IsRtr,
            IsBitRateSwitch = saved.IsBitRateSwitch,
            IsErrorStateIndicator = saved.IsErrorStateIndicator,
            PgnHex = saved.PgnHex,
            Priority = saved.Priority,
            SourceAddressHex = saved.SourceAddressHex,
            DestinationAddressHex = saved.DestinationAddressHex,
            TpMode = (TpMode)saved.TpMode,
            PayloadHex = saved.PayloadHex,
            Channel = saved.ChannelId is { } id ? new ChannelId(id) : null,
            PeriodMs = saved.PeriodMs,
        };

        // 先设 Kind 再设 DbcMessageName：OnKindChanged(Dbc) 会清空消息名。
        // DBC 行的信号值按名字还原；Signal 元数据等 DBC 重新绑定后由 SetDbcMessage 填充。
        row.DbcMessageName = saved.DbcMessageName;
        foreach (var signal in saved.SignalValues)
            row.SignalValues.Add(new DbcSignalValue { Name = signal.Name, Value = signal.Value });
        return row;
    }
}
