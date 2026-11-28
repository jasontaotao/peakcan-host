using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.App.ViewModels.Uds.Rows;
using PeakCan.Host.Core.Uds;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.Host.Core.Uds.Database;

namespace PeakCan.Host.App.ViewModels.Uds;

/// <summary>
/// Panel VM for the DTCs tab. 两个互相独立的数据源：
/// <see cref="Dtcs"/> 是 ECU 本次读取的实际故障（<see cref="UdsClient.ReadDtcInformationAsync"/>），
/// <see cref="SupportedDtcs"/> 是 ODX 导入的支持目录。
/// 二者互不覆盖；描述字段仍优先取 ODX 文本，无条目时回退到 ISO 14294 分类。
/// </summary>
public sealed partial class DtcPanelViewModel : ObservableObject, IUdsPanel
{
    private readonly UdsClient _udsClient;
    private readonly DtcDatabase _dtcDatabase;
    private ObservableCollection<UdsLogLine>? _log;

    /// <summary>ECU 本次读取的 DTC。ODX 导入不再写入这里。</summary>
    public ObservableCollection<DtcRow> Dtcs { get; } = new();

    /// <summary>ODX 导入的支持目录。与 ECU 结果完全独立。</summary>
    public ObservableCollection<DtcRow> SupportedDtcs { get; } = new();

    [ObservableProperty]
    private DtcRow? _selectedEcuDtc;

    [ObservableProperty]
    private DtcRow? _selectedSupportedDtc;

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
        // 新一轮读取开始就先作废旧选中，避免选中项指向即将被替换的行。
        SelectedEcuDtc = null;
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
            // 清空列表后选中项不能再指向已删除的行。
            SelectedEcuDtc = null;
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
    /// Refresh the ODX-supported catalog from the imported
    /// <see cref="DtcDatabase"/>. Called by <c>UdsViewModel</c> after
    /// <see cref="OdxImportViewModel"/> completes a successful load.
    /// ECU-side DTCs (<see cref="Dtcs"/>) are independent — this only
    /// re-populates <see cref="SupportedDtcs"/>; if the database is
    /// empty, the catalog becomes empty.
    /// </summary>
    public void RefreshFromDatabase()
    {
        SelectedSupportedDtc = null;
        SupportedDtcs.Clear();
        foreach (var d in _dtcDatabase.All)
        {
            SupportedDtcs.Add(new DtcRow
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
