using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.Core.Analysis.Uds;

namespace PeakCan.Host.App.ViewModels.Uds;

/// <summary>证据复核与当前工作区的事务选择相互独立，关闭后仍回到原来的报告。</summary>
public sealed partial class UdsEvidenceReviewViewModel(
    IFileDialogService dialogs, IUdsOfflineTraceLoader loader, UdsOfflineAnalyzer analyzer,
    Func<UdsOfflineDiagnostics> snapshotDiagnostics, string engineVersion) : ObservableObject
{
    private CancellationTokenSource? _operation;
    private UdsEvidenceWindow? _window;

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(LocateCommand))]
    private bool _isBusy;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Title), nameof(PrivacyHint), nameof(IsDraft), nameof(BackText))]
    private bool _isReadOnly;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SourceText), nameof(IntervalText), nameof(BackText))]
    private UdsEvidencePin? _pin;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(BackText))] private string _note = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Rows))]
    private bool _onlyRelated;

    public bool IsDraft => !IsReadOnly;
    public string BackText => IsDraft && Pin is not null && Note != Pin.Note ? "放弃备注并返回" : "返回日志分析";
    public string Title => IsReadOnly ? "复核证据 · 只读" : "固定证据 · 保存前预览";
    public string PrivacyHint => IsReadOnly
        ? "证据仅含定位信息和备注。若原日志已移动，请选择内容相同的 ASC 或 BLF。"
        : "将保存文件名、指纹、地址、分析版本、事务位置和备注。不会写入原始载荷或路径。请勿在备注中填写敏感信息。";
    public string SourceText => Pin is not { } pin ? "" :
        $"{pin.LogName}  ·  {pin.Address.Display}  ·  事务 #{pin.TransactionIndex}  ·  分析版本 {pin.EngineVersion}" +
        (pin.SourceRevision is > 0 ? $"  ·  固定时来源版本 {pin.SourceRevision}" : "");
    public string IntervalText => Pin is not { } pin ? "" :
        $"请求帧 #{pin.RequestIndex}  ·  {pin.FirstSeconds:F6} – {pin.LastSeconds:F6} s  ·  前后各 {UdsEvidencePin.MarginSeconds} 秒";
    public string Limits => _window?.Limits ?? "";
    public IReadOnlyList<UdsEvidenceFrame> Rows =>
        (OnlyRelated ? _window?.Related : _window?.All) ?? Array.Empty<UdsEvidenceFrame>();
    public bool HasWindow => _window is not null;

    private void SetWindow(UdsEvidenceWindow? value)
    {
        _window = value;
        OnPropertyChanged(nameof(Rows));
        OnPropertyChanged(nameof(HasWindow));
        OnPropertyChanged(nameof(Limits));
        SaveCommand.NotifyCanExecuteChanged();
    }

    internal Task PreviewAsync(UdsOfflineReport report, UdsOfflineTransaction tx, long? revision)
    {
        if (IsOpen) return Task.CompletedTask;
        IsOpen = true;
        IsReadOnly = false;
        return RunAsync(async ct =>
        {
            Pin = UdsEvidencePin.Capture(report, tx, revision);
            await VerifyAsync(report.SourcePath, ct, report);
        });
    }

    [RelayCommand]
    private async Task OpenAsync()
    {
        if (IsOpen) return;
        var path = dialogs.ShowOpenDialog(UdsEvidenceFile.Filter);
        if (string.IsNullOrWhiteSpace(path)) return;
        IsReadOnly = true;
        IsOpen = true;
        await RunAsync(async ct =>
        {
            Status = "正在读取证据…";
            var pin = await UdsEvidenceFile.ReadAsync(path, ct);
            ct.ThrowIfCancellationRequested();
            Pin = pin;
            Note = pin.Note;
            // 文档仅允许同目录文件名，绝不跟随文档里的外部路径。
            var candidate = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, pin.LogName);
            if (!File.Exists(candidate))
            {
                Status = "同目录未找到原日志。请选择原日志以核对指纹。";
                return;
            }
            await VerifyAsync(candidate, ct);
        });
    }

    private bool CanLocate() => !IsBusy && Pin is not null;

    [RelayCommand(CanExecute = nameof(CanLocate))]
    private async Task LocateAsync()
    {
        var path = dialogs.ShowOpenDialog("原日志 (*.asc;*.blf)|*.asc;*.blf");
        if (string.IsNullOrWhiteSpace(path)) return;
        await RunAsync(ct => VerifyAsync(path, ct));
    }

    private async Task VerifyAsync(string path, CancellationToken ct, UdsOfflineReport? current = null)
    {
        SetWindow(null);
        Status = "正在核对原日志指纹与事务位置…";
        var pin = Pin!;
        var diagnostics = current?.Diagnostics ?? snapshotDiagnostics();
        var window = await Task.Run(() => UdsEvidenceWindow.LoadAsync(
            pin, path, loader, analyzer, diagnostics, engineVersion, current, ct), ct);
        ct.ThrowIfCancellationRequested();
        SetWindow(window);
        var name = Path.GetFileName(path);
        var source = name == pin.LogName ? "原日志" : name;
        Status = $"已核对{source}与事务  ·  {window.Summary}";
    }

    private bool CanSave() => !IsReadOnly && HasWindow && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        if (!CanSave() || Pin is not { } pin) return;
        var path = dialogs.ShowSaveDialog(UdsEvidenceFile.Filter, UdsEvidenceFile.Extension, null);
        if (string.IsNullOrWhiteSpace(path)) return;
        await RunAsync(async ct =>
        {
            var snapshot = pin with { Note = Note };
            await UdsEvidenceFile.WriteAsync(path, snapshot, ct);
            ct.ThrowIfCancellationRequested();
            Pin = snapshot;
            Status = $"已保存 {Path.GetFileName(path)}。交接时请另附原日志 {pin.LogName}。";
        });
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        using var operation = new CancellationTokenSource();
        _operation = operation;
        IsBusy = true;
        try
        {
            await action(operation.Token);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            // 用户关闭或工作区退出，旧操作不得再向下一份证据写状态。
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or UdsOfflineLoadException)
        {
            if (!operation.IsCancellationRequested) Status = "证据操作失败，" + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_operation, operation))
            {
                _operation = null;
                IsBusy = false;
            }
        }
    }

    [RelayCommand]
    internal void Close()
    {
        _operation?.Cancel();
        _operation = null;
        IsOpen = false;
        IsBusy = false;
        Pin = null;
        Note = "";
        OnlyRelated = false;
        Status = "";
        SetWindow(null);
        LocateCommand.NotifyCanExecuteChanged();
    }
}
