using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.Core.HIL.Regression;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class HilIssuesViewModel
{
    private HilIssueBook? _undo;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPreview))]
    private HilIssuePreviewViewModel? _preview;
    public bool HasPreview => Preview is not null;
    public bool HasUndo => _undo is not null;
    public bool CanUndoBatch => HasUndo && CanBrowse;
    public bool IsIdle => !Busy;

    private void RefreshBatchCommands()
    {
        OnPropertyChanged(nameof(IsIdle));
        OnPropertyChanged(nameof(HasUndo));
        OnPropertyChanged(nameof(CanUndoBatch));
        PreviewBatchCommand.NotifyCanExecuteChanged();
        ApplyBatchCommand.NotifyCanExecuteChanged();
        CancelBatchCommand.NotifyCanExecuteChanged();
        UndoBatchCommand.NotifyCanExecuteChanged();
    }

    private bool CanPreviewBatch(string? source) => _book is not null && source switch
    {
        "report" => HasCurrent && CanBrowse,
        "file" => CanBrowse,
        "snapshot" => !Busy && Preview is { CanSupplement: true },
        _ => false
    };

    [RelayCommand(CanExecute = nameof(CanPreviewBatch))]
    private async Task PreviewBatchAsync(string? source, CancellationToken ct)
    {
        if (!CanPreviewBatch(source)) return;
        var previous = Preview;
        var tracked = _book!.Items;
        Busy = true;
        try
        {
            string? path = null;
            if (source != "report")
            {
                path = _dialogs.ShowOpenDialog(source == "snapshot" ? "本批目标快照|*.json" : FileFilter);
                if (string.IsNullOrWhiteSpace(path)) return;
            }
            Notice = "正在核对全部跟踪记录…";
            var (input, changes) = await Task.Run(() =>
            {
                var input = source switch
                {
                    "report" => _current!.Read(ct),
                    "snapshot" => ReadTarget(path!, previous!.Report!, ct),
                    _ => HilIssueStore.ReadSource(path!, ct)
                };
                return (input, input.Preview(tracked, ct));
            }, ct);
            ct.ThrowIfCancellationRequested();
            Preview = new(input, changes, () => ApplyBatchCommand.NotifyCanExecuteChanged(), previous,
                source == "report" && _current?.Report is null ? _current?.Title : null);
            Notice = previous is null ? "仅预览 · 未跟踪、已归档和继续通过项默认不勾选。" :
                "已核对目标快照 · 请检查新可验证项及结论变化项，确认后再勾选。";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { Notice = Error("无法预览", ex); }
        finally { Busy = false; }
    }

    private static HilIssueSource ReadTarget(string path, HilCiDiagnosis report, CancellationToken ct)
    {
        using var file = File.OpenRead(path);
        return new(HilRegressionBatch.Read(file), report, ct);
    }

    private bool CanCancelBatch() => !Busy && HasPreview;
    private bool CanApplyBatch() => !Busy && Preview is { SelectedCount: > 0 };

    [RelayCommand(CanExecute = nameof(CanCancelBatch))]
    private void CancelBatch()
    {
        if (!CanCancelBatch()) return;
        Preview = null;
        Notice = "已取消预览，没有写入记录。";
        Refresh();
    }

    [RelayCommand(CanExecute = nameof(CanApplyBatch))]
    private Task ApplyBatchAsync(CancellationToken ct)
    {
        if (!CanApplyBatch()) return Task.CompletedTask;
        var changes = Preview!.Selected.Select(r => r.Change.After!).ToArray();
        return CommitBatchAsync(changes, ct);
    }

    [RelayCommand(CanExecute = nameof(CanUndoBatch))]
    private Task UndoBatchAsync(CancellationToken ct) =>
        CanUndoBatch ? CommitBatchAsync(null, ct) : Task.CompletedTask;

    // 只在本页保留最近一次批量写入前的内容。保存和撤销都要检查磁盘修订号。
    private async Task CommitBatchAsync(HilIssue[]? changes, CancellationToken ct)
    {
        var before = _book!;
        var undo = _undo;
        Busy = true;
        Notice = changes is null ? "正在撤销…" : "正在写入所选记录…";
        try
        {
            var book = await Task.Run(() => changes is null
                ? _store.Restore(before.Revision, undo!, ct)
                : _store.SaveBatch(before.Revision, changes, ct), ct);
            ct.ThrowIfCancellationRequested();
            _undo = changes is null ? null : before;
            Preview = null;
            SetBook(book);
            ApplyFilter(book.Items.FirstOrDefault()?.Key);
            Notice = changes is null ? "已撤销上次批量写入。" : $"已写入 {changes.Length} 项 · 可在本页下次保存前撤销。";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { Notice = Error(changes is null ? "未撤销" : "未写入", ex); }
        finally { Busy = false; }
    }
}
