using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.App.ViewModels.Uds.Rows;
using PeakCan.Host.Core.Uds;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.HIL.Core.Uds.Odx;
using PeakCan.Host.Core.Uds.Database;

namespace PeakCan.Host.App.ViewModels.Uds;

/// <summary>
/// Panel VM for the DIDs tab: DataGrid backed by DidDatabase.All,
/// Read/Write commands for the selected row.
/// </summary>
public sealed partial class DidPanelViewModel : ObservableObject, IUdsPanel
{
    private readonly UdsClient _udsClient;
    private readonly DidDatabase _didDb;
    private ObservableCollection<UdsLogLine>? _log;

    public ObservableCollection<DidRow> Dids { get; } = new();

    [ObservableProperty] private DidRow? _selectedDid;
    [ObservableProperty] private string  _writeValue = "";
    [ObservableProperty] private string? _lastResult;

    public DidPanelViewModel(UdsClient udsClient, DidDatabase didDb)
    {
        ArgumentNullException.ThrowIfNull(udsClient);
        ArgumentNullException.ThrowIfNull(didDb);
        _udsClient = udsClient;
        // v2.0.6 PATCH Bug-1: store the DidDatabase reference so
        // RefreshFromDatabase can re-populate the panel after an ODX
        // import. Previously the ctor copied DidDatabase.All into Dids
        // and discarded the database reference, so ODX import calls to
        // AddRange mutated the database in-place but the UI never
        // noticed — the panel stayed frozen on the ctor-time snapshot.
        _didDb = didDb;

        foreach (var d in didDb.All)
            Dids.Add(BuildRow(d));
        if (Dids.Count > 0) SelectedDid = Dids[0];
    }

    /// <summary>
    /// v3.49.0 MINOR T4.2: 把 <see cref="DidDefinition"/> 构造成
    /// <see cref="DidRow"/>,并把 ODX 解析得到的 Fields 注入
    /// (UI 的 TypeDisplay 列与详情字段表依赖它)。单点映射避免 ctor
    /// 与 RefreshFromDatabase 重复。
    /// </summary>
    private static DidRow BuildRow(DidDefinition d)
    {
        var row = new DidRow
        {
            Id          = d.Id,
            Name        = d.Name,
            LengthBytes = d.LengthBytes,
            Writable    = d.Writable,
        };
        if (d.Fields.Count > 0) row.SetFields(d.Fields);
        return row;
    }

    /// <summary>
    /// v2.0.6 PATCH Bug-1: re-populate the DIDs DataGrid from
    /// <see cref="DidDatabase.All"/> after an ODX import (or any other
    /// out-of-band mutation of the database). Mirrors
    /// <c>DtcPanelViewModel.RefreshFromDatabase</c> so all three
    /// database-backed panels stay consistent.
    /// </summary>
    public void RefreshFromDatabase()
    {
        Dids.Clear();
        foreach (var d in _didDb.All)
            Dids.Add(BuildRow(d));
        if (Dids.Count > 0) SelectedDid = Dids[0];
    }

    public void AttachLog(ObservableCollection<UdsLogLine> log)
    {
        ArgumentNullException.ThrowIfNull(log);
        _log = log;
    }

    [RelayCommand(CanExecute = nameof(CanReadDid))]
    private async Task ReadDidAsync()
    {
        var row = SelectedDid;
        if (row is null) return;
        row.IsReading = true;
        ReadDidCommand.NotifyCanExecuteChanged();
        try
        {
            AppendLog("Info", $"正在读取 DID 0x{row.Id:X4}…");
            // v2.0.6 PATCH Bug-3: NO ConfigureAwait(false) here — the
            // continuation, catch handlers, and finally block all mutate
            // WPF-bound state (row.ReadValue, row.IsReading, ObservableCollection
            // log entries, RelayCommand.NotifyCanExecuteChanged). With
            // ConfigureAwait(false) those run on the threadpool and cause
            // cross-thread binding access / NotSupportedException / deadlock
            // → "program hangs and crashes" when the SDK times out (e.g.
            // peakcan connected but no ECU on the bus). Removing the flag
            // lets WPF's SynchronizationContext keep the continuation on the
            // UI dispatcher thread. UdsClient methods themselves use
            // ConfigureAwait(false) internally (correct for Core-layer code
            // with no UI dependency); the re-capture happens at this await.
            var data = await _udsClient.ReadDataByIdentifierAsync(row.Id);
            row.ReadValue = BitConverter.ToString(data).Replace("-", " ");
            // v3.49.0 MINOR T4.3: 若行带 ODX 字段类型表,用 DidValueDecoder
            // 把 raw bytes 解码为物理值/枚举文本/字符串,填 DecodedFields;
            // UI 的"Value"列(DecodedSummary)与详情面板字段表据此刷新。
            // 无字段表时退化为既有 hex 透传(DecodedSummary == ReadValue)。
            if (row.Fields.Count > 0)
            {
                var decoded = DidValueDecoder.Decode(data, row.Fields);
                row.SetDecoded(decoded);
            }
            LastResult    = string.IsNullOrEmpty(row.DecodedSummary)
                ? row.ReadValue : row.DecodedSummary;
            AppendLog("Info", $"DID 0x{row.Id:X4} = {LastResult}");
        }
        catch (UdsNegativeResponseException ex)
        {
            AppendLog("Warn", $"读取 DID 0x{row.Id:X4} 失败：NRC 0x{(byte)ex.ResponseCode:X2}");
        }
        catch (FormatException ex)
        {
            AppendLog("Error", $"读取 DID 0x{row.Id:X4}：输入格式无效 — {ex.Message}");
        }
        catch (Exception ex)
        {
            AppendLog("Error", $"读取 DID 0x{row.Id:X4} 出错：{ex.Message}");
        }
        finally
        {
            row.IsReading = false;
            ReadDidCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanReadDid() => SelectedDid is { IsReading: false };

    [RelayCommand(CanExecute = nameof(CanWriteDid))]
    private async Task WriteDidAsync()
    {
        var row = SelectedDid;
        if (row is null) return;

        // 后端兜底：即使 CanExecute 被绕过（例如代码直接调 ExecuteAsync），
        // 也只读行 / 空值 / 长度不符一律不得发出 0x2E。
        if (!row.Writable)
        {
            AppendLog("Warn", $"DID 0x{row.Id:X4} 是只读项，已阻止写入。");
            return;
        }
        if (string.IsNullOrWhiteSpace(WriteValue))
        {
            AppendLog("Warn", $"DID 0x{row.Id:X4} 写入值为空，已阻止写入。");
            return;
        }

        byte[] data;
        try
        {
            data = ParseHexString(WriteValue);
        }
        catch (FormatException ex)
        {
            AppendLog("Error", $"写入 DID 0x{row.Id:X4}：hex 输入无效 — {ex.Message}");
            return;
        }

        if (data.Length == 0)
        {
            AppendLog("Warn", $"DID 0x{row.Id:X4} 写入值为零字节，已阻止写入。");
            return;
        }
        if (row.LengthBytes > 0 && data.Length != row.LengthBytes)
        {
            AppendLog("Warn",
                $"DID 0x{row.Id:X4} 写入长度 {data.Length} 字节，与定义的 {row.LengthBytes} 字节不符，已阻止写入。");
            return;
        }

        row.IsWriting = true;
        WriteDidCommand.NotifyCanExecuteChanged();
        try
        {
            AppendLog("Info", $"正在写入 DID 0x{row.Id:X4}（{data.Length} 字节）…");
            // v2.0.6 PATCH Bug-3: same reasoning as ReadDidAsync — no
            // ConfigureAwait(false) so the surrounding try/catch runs on the
            // UI dispatcher when AppendLog writes to the ObservableCollection.
            await _udsClient.WriteDataByIdentifierAsync(row.Id, data);
            AppendLog("Info", $"DID 0x{row.Id:X4} 写入成功");
        }
        catch (UdsNegativeResponseException ex)
        {
            AppendLog("Warn", $"写入 DID 0x{row.Id:X4} 失败：NRC 0x{(byte)ex.ResponseCode:X2}");
        }
        catch (FormatException ex)
        {
            AppendLog("Error", $"写入 DID 0x{row.Id:X4}：hex 输入无效 — {ex.Message}");
        }
        catch (Exception ex)
        {
            AppendLog("Error", $"写入 DID 0x{row.Id:X4} 出错：{ex.Message}");
        }
        finally
        {
            row.IsWriting = false;
            WriteDidCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanWriteDid() =>
        SelectedDid is { Writable: true, IsWriting: false } &&
        !string.IsNullOrWhiteSpace(WriteValue);

    private static byte[] ParseHexString(string hex)
    {
        hex = (hex ?? "").Replace(" ", "").Replace("-", "");
        if (hex.Length % 2 != 0) hex = "0" + hex;
        var bytes = new byte[hex.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
        return bytes;
    }

    private void AppendLog(string level, string message)
        => _log?.Add(new UdsLogLine($"{DateTime.Now:HH:mm:ss.fff}", level, message));

    partial void OnSelectedDidChanged(DidRow? value)
    {
        ReadDidCommand.NotifyCanExecuteChanged();
        WriteDidCommand.NotifyCanExecuteChanged();
    }

    partial void OnWriteValueChanged(string value)
        => WriteDidCommand.NotifyCanExecuteChanged();
}
