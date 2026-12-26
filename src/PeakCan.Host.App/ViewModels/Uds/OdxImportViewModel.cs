using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PeakCan.Host.App.Services;
using PeakCan.Host.Core.Resources;
using PeakCan.HIL.Core.Uds.Odx;

namespace PeakCan.Host.App.ViewModels.Uds;

/// <summary>
/// 加载 ODX / PDX 文件的 WPF ViewModel。持有 <see cref="IsBusy"/>
/// 状态 + 最后一次 <see cref="LastStatus"/> 用于 status bar。
/// 注意:此 VM 不弹文件对话框 — 文件 dialog 由 <c>OdxImportWindow</c>
/// 在 code-behind 里调用并把选中路径传给 <see cref="ImportAsync"/>。
/// </summary>
public sealed partial class OdxImportViewModel : ObservableObject, IDisposable
{
    private readonly IOdxImportService _service;
    private readonly ILogger<OdxImportViewModel>? _logger;
    private readonly IProjectResources? _resources;
    private string? _lastResourceId;
    // v3.9.0 MINOR P6: per-import CancellationTokenSource. Created
    // at the start of ImportAsync, disposed in the finally. CancelImport
    // calls Cancel() on it; the service's CT check (in
    // ParseAndIndexOneDocument, between the DOP / DTC-DOP / ECU-JOB
    // walks) raises OperationCanceledException, which propagates out
    // of ImportAsync and the VM's finally resets IsBusy + disposes
    // the CTS.
    private CancellationTokenSource? _importCts;

    [ObservableProperty]
    private bool _isBusy;

    /// <summary>
    /// 是否至少发生过一次成功的 ODX 导入。离线分析用它判断当前 DID/例程定义
    /// 是否来自 ODX（导入失败时 <c>OdxImportService</c> 不清库，所以这里的
    /// 值始终与库内容一致）。
    /// </summary>
    [ObservableProperty]
    private bool _hasSuccessfulImport;

    [ObservableProperty]
    private string? _lastStatus;

    public IRelayCommand<string> ImportCommand { get; }

    /// <summary>
    /// 一次 ODX 导入完成（无论成功失败）后触发。订阅方负责刷新自己的
    /// 数据库快照——面板的 ObservableCollection 是构造时快照，不会自动更新。
    /// <para>
    /// <b>为什么用事件而不是让入口各自刷新</b>：4b 之后 ODX 有两个入口
    /// （<c>uds.session</c> 与 <c>uds.logAnalysis</c>），两个入口写同一个单例。
    /// 靠每个入口各自记得刷新是重复且易漏的；由唯一的写方广播，订阅一次即可。
    /// </para>
    /// </summary>
    public event EventHandler? ImportCompleted;

    /// <summary>测试接缝：模拟一次「导入完成」广播，不依赖文件 IO。</summary>
    internal void RaiseImportCompletedForTest() => ImportCompleted?.Invoke(this, EventArgs.Empty);

    public OdxImportViewModel(
        IOdxImportService service,
        ILogger<OdxImportViewModel>? logger = null,
        IProjectResources? resources = null)
    {
        _service = service;
        _logger = logger;
        _resources = resources;
        ImportCommand = new AsyncRelayCommand<string>(
            ImportAsync, _ => !IsBusy);
    }

    public async Task ImportAsync(string? odxPath)
    {
        IsBusy = true;
        LastStatus = $"正在加载 ODX：{odxPath}…";
        // v3.9.0 MINOR P6: own the per-import CTS. Linked to none
        // (no external cancel); CancelImport() calls Cancel() on
        // _importCts directly. The CTS is disposed in the finally
        // so a re-import (second call to ImportAsync) starts with
        // a fresh CTS, not a disposed one.
        _importCts = new CancellationTokenSource();
        var completed = false;
        try
        {
            var result = await _service.ImportAsync(odxPath!, _importCts.Token).ConfigureAwait(true);
            // v3.9.0 MINOR P6: if the import succeeded BEFORE the CT
            // was cancelled (race window: CancelImport runs after
            // the service returns but before the await completes),
            // overwrite the "Cancelled" status with the real result.
            // The CT.IsCancellationRequested check guards against
            // the race in the other direction (cancel arrived first,
            // service returned a result anyway because it was past
            // its last CT check).
            if (!_importCts.IsCancellationRequested)
            {
                completed = true;
                if (!result.HasError)
                {
                    HasSuccessfulImport = true;
                    RegisterOdxResource(odxPath!);
                }

                LastStatus = result.HasError
                    ? $"ODX 加载失败：{result.ErrorCode} — {result.ErrorMessage}"
                    : $"ODX 加载完成：{result.DidCount} 个 DID / {result.RoutineCount} 个例程 / {result.DtcCount} 个 DTC（{odxPath}）";

                if (result.Warnings.Count > 0)
                    LastStatus += $"（{result.Warnings.Count} 条警告）";
            }
        }
        catch (OperationCanceledException)
        {
            // v3.9.0 MINOR P6: the service raised OCE in response to
            // CancelImport. The CancelImport method already set the
            // status; don't overwrite it here.
        }
        finally
        {
            _importCts?.Dispose();
            _importCts = null;
            IsBusy = false;
            // 成功与失败都广播：失败时库没变，刷新是幂等的 no-op。
            // 被取消时不广播——库状态未定，订阅方不该按「已导入」处理。
            if (completed) ImportCompleted?.Invoke(this, EventArgs.Empty);
        }
    }

    private void RegisterOdxResource(string path)
    {
        if (_resources is null || string.IsNullOrWhiteSpace(path)) return;

        string id;
        try
        {
            id = "odx:" + Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
            or PathTooLongException)
        {
            id = "odx:" + path;
        }

        var fingerprint = "";
        try
        {
            var info = new FileInfo(path);
            if (info.Exists)
                fingerprint = $"file:{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException)
        {
            // 文件不可读时保留空指纹，不伪造。
        }

        using var transaction = _resources.BeginTransaction();
        transaction.Stage(ResourceKind.Odx, id, path, fingerprint, persistedKind: "odx");
        transaction.Commit();

        if (_lastResourceId is { } previous
            && !string.Equals(previous, id, StringComparison.Ordinal))
        {
            _resources.Unregister(previous);
        }

        _lastResourceId = id;
    }

    /// <summary>
    /// v3.8.8 PATCH F3 + v3.9.0 MINOR P6: window-close path. A 500 MB+
    /// ODX can take seconds to parse; if the user closes the ODX
    /// import window mid-import, the in-flight <see cref="ImportAsync"/>
    /// leaves <see cref="IsBusy"/> = <c>true</c> and the
    /// <see cref="ImportCommand"/>'s <c>CanExecute = _ =&gt; !IsBusy</c>
    /// lambda keeps the button disabled when the window is re-shown.
    /// The user is stuck until app restart.
    /// <para>
    /// <b>v3.8.8 fix:</b> a public <c>CancelImport()</c> method that
    /// clears <see cref="IsBusy"/>, surfaces a "Cancelled"
    /// <see cref="LastStatus"/>, and re-enables
    /// <see cref="ImportCommand"/>.
    /// </para>
    /// <para>
    /// <b>v3.9.0 P6 fix:</b> also call <c>Cancel()</c> on
    /// <c>_importCts</c> so the in-flight <c>_service.ImportAsync</c>
    /// task actually stops. The service's CT check (in
    /// <c>ParseAndIndexOneDocument</c>, between major parse
    /// segments) raises <see cref="OperationCanceledException"/>,
    /// which the VM's <c>ImportAsync</c> catch arm absorbs. The
    /// <c>CancelImport</c> "Cancelled" status is preserved (the
    /// OCE catch arm does NOT overwrite <c>LastStatus</c>).
    /// </para>
    /// </summary>
    public void CancelImport()
    {
        // v3.9.0 MINOR P6: cancel the in-flight import first so the
        // service's CT check raises OCE. The CT.IsCancellationRequested
        // guard in ImportAsync's success branch prevents the
        // post-cancel result from overwriting the "Cancelled" status.
        _importCts?.Cancel();
        IsBusy = false;
        LastStatus = "用户已取消 ODX 导入（导入过程中窗口被关闭）。";
        ImportCommand.NotifyCanExecuteChanged();
    }

    // v3.9.0 MINOR P6: implement IDisposable to satisfy CA1001
    // (OdxImportViewModel holds a CancellationTokenSource field that
    // must be disposed). The VM is a DI singleton; the host disposes
    // it at app shutdown. Dispose is idempotent: safe to call when
    // no in-flight import is active (no CTS to dispose).
    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Cancel any in-flight import so the OCE catch arm in
        // ImportAsync can observe the cancellation and the
        // orphan's finally can dispose the CTS without a race.
        _importCts?.Cancel();
        _importCts?.Dispose();
        _importCts = null;
    }
}
