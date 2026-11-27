using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.App.ViewModels.Uds.Rows;
using PeakCan.Host.Core.Uds;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.Host.Core.Uds.Database;

namespace PeakCan.Host.App.ViewModels.Uds;

/// <summary>
/// Panel VM for the DTCs tab. DTCs are read live from the ECU via
/// <see cref="UdsClient.ReadDtcInformationAsync"/>. When an ODX file
/// has been loaded, the imported <see cref="DtcDatabase"/> enriches
/// the description field on each row (canonical ODX text wins over
/// the hard-coded ISO 14294 category mapping).
/// </summary>
public sealed partial class DtcPanelViewModel : ObservableObject, IUdsPanel
{
    private readonly UdsClient _udsClient;
    private readonly DtcDatabase _dtcDatabase;
    private ObservableCollection<UdsLogLine>? _log;

    public ObservableCollection<DtcRow> Dtcs { get; } = new();

    /// <summary>
    /// Availability mask reported by the last successful 0x19/0x02 read.
    /// </summary>
    [ObservableProperty]
    private byte? _availabilityMask;

    public DtcPanelViewModel(UdsClient udsClient, DtcDatabase dtcDatabase)
    {
        ArgumentNullException.ThrowIfNull(udsClient);
        ArgumentNullException.ThrowIfNull(dtcDatabase);
        _udsClient = udsClient;
        _dtcDatabase = dtcDatabase;
    }

    /// <summary>
    /// Backward-compat ctor for tests + non-DI callers. Constructs an
    /// empty <see cref="DtcDatabase"/> internally.
    /// </summary>
    public DtcPanelViewModel(UdsClient udsClient)
        : this(udsClient, new DtcDatabase()) { }

    public void AttachLog(ObservableCollection<UdsLogLine> log)
    {
        ArgumentNullException.ThrowIfNull(log);
        _log = log;
    }

    [RelayCommand]
    private async Task ReadDtcsAsync()
    {
        try
        {
            AppendLog("Info", "正在读取 DTC（reportByStatusMask=0xFF）…");
            // v2.0.6 PATCH Bug-3: no ConfigureAwait(false) — the catch / no-NRC
            // branch mutates the bound ObservableCollection<DtcRow>.
            var data = await _udsClient.ReadDtcInformationAsync(0x02, 0xFF);

            // 响应去掉 SID 后为 [0x02, availabilityMask, DTC(3B), status, ...]，
            // 必须从下标 2 开始按 4 字节切分。
            var result = DtcResponseParser.ParseReportDtcByStatusMask(data);
            AvailabilityMask = result.AvailabilityMask;
            Dtcs.Clear();
            foreach (var record in result.Records)
            {
                Dtcs.Add(new DtcRow
                {
                    Code = record.Code,
                    Status = record.Status,
                    Description = LookupDescription(record.Code),
                });
            }

            AppendLog("Info", $"共读取 {Dtcs.Count} 个 DTC");
        }
        catch (UdsProtocolException ex)
        {
            AppendLog("Error", $"读取 DTC 响应格式错误：{ex.Message}");
            Dtcs.Clear();
        }
        catch (UdsNegativeResponseException ex)
        {
            AppendLog("Warn", $"读取 DTC 失败：NRC 0x{(byte)ex.ResponseCode:X2}");
        }
        catch (Exception ex)
        {
            AppendLog("Error", $"读取 DTC 出错：{ex.Message}");
        }
    }

    [RelayCommand]
    private async Task ClearDtcsAsync()
    {
        try
        {
            AppendLog("Info", "正在清除全部 DTC…");
            // v2.0.6 PATCH Bug-3: no ConfigureAwait(false) — clears the bound
            // ObservableCollection in the catch-free path.
            await _udsClient.ClearDiagnosticInformationAsync();
            Dtcs.Clear();
            AppendLog("Info", "DTC 已全部清除");
        }
        catch (UdsNegativeResponseException ex)
        {
            AppendLog("Warn", $"清除 DTC 失败：NRC 0x{(byte)ex.ResponseCode:X2}");
        }
        catch (Exception ex)
        {
            AppendLog("Error", $"清除 DTC 出错：{ex.Message}");
        }
    }

    /// <summary>
    /// Refresh DTC panel from the ODX-imported <see cref="DtcDatabase"/>.
    /// Called by <c>UdsViewModel</c> after <see cref="OdxImportViewModel"/>
    /// completes a successful load. ECU-side DTCs are independent —
    /// this only re-populates from the local database; if the database
    /// is empty, the panel becomes empty.
    /// </summary>
    public void RefreshFromDatabase()
    {
        Dtcs.Clear();
        foreach (var d in _dtcDatabase.All)
        {
            Dtcs.Add(new DtcRow
            {
                Code = d.Code,
                Status = d.StatusMask,
                Description = d.Description,
            });
        }
    }

    /// <summary>
    /// Look up ODX description first; fall back to ISO 14294 category
    /// mapping if no database entry exists.
    /// </summary>
    private string LookupDescription(uint code)
    {
        var def = _dtcDatabase.FindByCode(code);
        if (def.HasValue && !string.IsNullOrEmpty(def.Value.Description))
            return def.Value.Description;
        return code switch
        {
            <= 0x00FFFF => "动力总成",
            <= 0x01FFFF => "底盘",
            <= 0x02FFFF => "车身",
            <= 0x03FFFF => "网络",
            _           => "未知",
        };
    }

    private void AppendLog(string level, string message)
        => _log?.Add(new UdsLogLine($"{DateTime.Now:HH:mm:ss.fff}", level, message));
}
