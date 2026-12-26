using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.Core.HIL.Regression;

namespace PeakCan.Host.App.ViewModels;

public sealed class HilIssueRow
{
    internal HilIssue Data { get; }
    public bool Draft { get; }
    public bool Archived => Data.Archived;
    public string CaseId => Data.Key.CaseId;
    public string Location => HilCiItem.DescribeLocation(Data.Key.Step);
    public string Category => Data.Key.Timing is null ? "失败" : "耗时";
    public string State => Data.State switch
    {
        HilIssueState.InProgress => "处理中",
        HilIssueState.Pending => "待验证",
        HilIssueState.Verified => "已验证",
        _ => "待处理"
    };
    public string Caption => Draft ? "待添加" : State + (Data.Known ? " · 已知" : "");
    public string Title => $"{CaseId} · {Category} · {Location}";
    public string Criteria => (Data.Key.Timing is { } t
        ? $"基线 P50 {t.BaselineMs} ms · 增幅 ≥ {t.MinMs} ms 且 ≥ {t.MinPercent}%"
        : "所有轮次均需执行并通过") + $" · 输入 {Data.Key.Fingerprint[..8]}";
    public string Identity => $"套件分组 {Data.Key.Scope}\n目标输入 {Data.Key.Fingerprint}";
    public string Latest => $"{Version(Data.Latest)} · {Data.Latest.Hits.Length}/{Data.Latest.RunIds.Length} 命中";
    private IReadOnlyList<string>? _history;
    public IReadOnlyList<string> History => _history ??= Data.History.Select((check, index) =>
        {
            var outcome = index == 0 ? "首次记录" : check.Hits.Length == 0 ? "验证通过" :
                Data.History[index - 1].Hits.Length == 0 ? "再次出现" : "仍有命中";
            var detail = check.Hits.Length == 0 ? $"{check.RunIds.Length} 轮均通过" :
                $"第 {string.Join("、", check.Hits)} 轮命中，共 {check.RunIds.Length} 轮";
            return $"{check.CompletedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {Version(check)} · {outcome}\n" +
                $"{(check.FromSnapshot ? "目标快照" : "CI 诊断")} · {detail}";
        }).Reverse().ToArray();

    internal HilIssueRow(HilIssue issue, bool draft = false) => (Data, Draft) = (issue, draft);

    private static string Version(HilIssueCheck check) =>
        string.IsNullOrWhiteSpace(check.Version) ? "未标注版本" : check.Version;
}

public sealed partial class HilIssuesViewModel : ObservableObject
{
    private readonly HilIssueStore _store;
    private readonly IFileDialogService _dialogs;
    private readonly HilIssueContext? _current;
    private readonly Action _close;
    private HilIssueRow[] _all = [];
    private HilIssueBook? _book;
    private const string FileFilter = "CI 诊断、证据包或目标快照|*.json;*.zip";

    internal HilIssuesViewModel(HilIssueStore store, IFileDialogService dialogs, HilIssueContext? current, Action close)
        => (_store, _dialogs, _current, _close) = (store, dialogs, current, close);

    public string BackLabel => "返回" + (_current?.Title ?? "历史");
    public string ContextText => _current is null
        ? "本机异常记录 · 不改变 CI 准入结果"
        : $"来源：{_current.Title} · 本机记录 · 不改变 CI 准入结果";
    public bool HasCurrent => _current is not null;
    public string CurrentLabel => _current?.Report is null ? "用本次结果验证" : "用本次诊断验证";
    public string BatchLabel => _current?.Report is null ? "批量验证本次结果" : "批量验证本次诊断";
    public IReadOnlyList<string> Filters { get; } = ["未归档", "待处理", "处理中", "待验证", "已验证", "已知问题", "已归档", "全部"];
    [ObservableProperty] private int _filter;
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private IReadOnlyList<HilIssueRow> _rows = [];
    [ObservableProperty] private HilIssueRow? _selected;
    [ObservableProperty] private int _stateIndex;
    [ObservableProperty] private bool _known;
    [ObservableProperty] private bool _archived;
    [ObservableProperty] private string _note = "";
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private string _notice = "";
    public string Count => $"{Rows.Count}/{_all.Length}";
    public string Empty => _all.Length == 0 ? "可从 CI 诊断、版本对比或稳定性结果中加入异常。" : "没有匹配项，请更换筛选条件。";
    public bool HasSelection => Selected is not null;
    public bool CanChangeState => Selected is { Data.State: not HilIssueState.Verified };
    public string SaveLabel => Selected?.Draft == true ? "加入跟踪" : "保存修改";
    public bool Dirty => Selected?.Data is { } item &&
        ((int)item.State != StateIndex || item.Known != Known || item.Archived != Archived || item.Note != Note);
    public bool CanBrowse => !Busy && !Dirty && Preview is null;
    public bool CanEdit => !Busy && HasSelection && Preview is null;

    internal async Task LoadAsync(HilCiFinding? finding, CancellationToken ct)
    {
        Busy = true;
        Notice = "正在读取本机异常记录…";
        try
        {
            var book = await Task.Run(_store.Load, ct);
            ct.ThrowIfCancellationRequested();
            var report = _current?.Report;
            var key = report is not null && finding is not null ? HilIssueKey.For(report, finding) : null;
            SetBook(book);
            if (key is not null && finding?.Current?.Active == true && !_all.Any(r => r.Data.Key == key))
                _all = [new(HilIssue.Track(report!, finding), draft: true), .. _all];
            ApplyFilter(key, selectFirst: finding is null);
            Notice = finding is null ? "已知问题标记和备注仅保存在本机，不影响 CI 准入。" :
                Selected is null ? "没有对应的跟踪记录。请从有命中轮次的异常加入跟踪。" :
                Selected.Draft ? "待添加 · 确认后点击「加入跟踪」，仅保存在本机。" :
                "已定位跟踪项。验证结果需手动记录。";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { Notice = Error("无法读取跟踪列表", ex); }
        finally { Busy = false; }
    }

    private void SetBook(HilIssueBook book)
    {
        _book = book;
        _all = book.Items.Select(i => new HilIssueRow(i)).ToArray();
    }

    partial void OnSearchChanged(string value) => ApplyFilter();
    partial void OnFilterChanged(int value) => ApplyFilter();

    private void ApplyFilter(HilIssueKey? focus = null, bool selectFirst = true)
    {
        var query = Search.Trim();
        bool Matches(HilIssueRow row) => (Filter switch
        {
            0 => !row.Data.Archived,
            >= 1 and <= 4 => !row.Data.Archived && (int)row.Data.State == Filter - 1,
            5 => !row.Data.Archived && row.Data.Known,
            6 => row.Data.Archived,
            _ => true
        }) && (row.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               row.Data.Note.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               row.Latest.Contains(query, StringComparison.OrdinalIgnoreCase));

        var preferred = _all.FirstOrDefault(r => r.Data.Key == focus);
        if (preferred is not null && !Matches(preferred))
        {
            Search = "";
            Filter = preferred.Data.Archived ? 6 : 0;
        }
        var rows = _all.Where(Matches).ToArray();
        Rows = rows;
        Selected = preferred ?? (selectFirst ? rows.FirstOrDefault() : null);
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(Empty));
    }

    partial void OnSelectedChanged(HilIssueRow? value)
    {
        ResetEditor();
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(CanChangeState));
        OnPropertyChanged(nameof(SaveLabel));
        if (!Busy) Notice = "";
    }

    [RelayCommand(CanExecute = nameof(CanReset))]
    private void ResetEditor()
    {
        var item = Selected?.Data;
        StateIndex = (int)(item?.State ?? HilIssueState.Open);
        Known = item?.Known == true;
        Archived = item?.Archived == true;
        Note = item?.Note ?? "";
        Refresh();
    }

    partial void OnStateIndexChanged(int value) => Edited();
    partial void OnKnownChanged(bool value) => Edited();
    partial void OnArchivedChanged(bool value) => Edited();
    partial void OnNoteChanged(string value) => Edited();
    partial void OnBusyChanged(bool value) => Refresh();

    private void Edited()
    {
        if (!Busy) Notice = "";
        Refresh();
    }

    private void Refresh()
    {
        OnPropertyChanged(nameof(CanBrowse));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(Dirty));
        BackCommand.NotifyCanExecuteChanged();
        ResetEditorCommand.NotifyCanExecuteChanged();
        SaveCommand.NotifyCanExecuteChanged();
        VerifyCommand.NotifyCanExecuteChanged();
        RefreshBatchCommands();
    }

    private bool CanReset() => !Busy && Dirty;
    private bool CanSave() => CanEdit && (Dirty || Selected!.Draft) && Note.Length <= HilIssue.MaxNote &&
        (CanChangeState ? StateIndex is >= 0 and <= 2 : StateIndex == (int)HilIssueState.Verified);
    private bool CanVerify() => CanBrowse && Selected is { Draft: false };

    [RelayCommand(CanExecute = nameof(CanBrowse))]
    private void Back()
    {
        if (CanBrowse) _close();
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private Task SaveAsync(CancellationToken ct)
    {
        if (!CanSave()) return Task.CompletedTask;
        var update = Selected!.Data with { State = (HilIssueState)StateIndex, Known = Known, Archived = Archived, Note = Note };
        return CommitAsync(() => update, false, ct);
    }

    [RelayCommand(CanExecute = nameof(CanVerify))]
    private async Task VerifyAsync(string? source, CancellationToken ct)
    {
        if (!CanVerify()) return;
        var item = Selected!.Data;
        if (source == "report" && _current is not null)
            await CommitAsync(() => item.Verify(_current.Read(ct)), true, ct);
        else if (source == "file")
        {
            try
            {
                var path = _dialogs.ShowOpenDialog(FileFilter);
                if (!string.IsNullOrWhiteSpace(path) && !ct.IsCancellationRequested)
                    await CommitAsync(() => HilIssueStore.VerifyFile(item, path, ct), true, ct);
            }
            catch (Exception ex) { Notice = Error("无法打开文件", ex); }
        }
    }

    private async Task CommitAsync(Func<HilIssue> change, bool verify, CancellationToken ct)
    {
        Busy = true;
        Notice = verify ? "正在核对后续运行…" : "正在保存…";
        try
        {
            var book = await Task.Run(() => _store.Save(_book!.Revision, change(), ct), ct);
            ct.ThrowIfCancellationRequested();
            _undo = null;
            SetBook(book);
            ApplyFilter(book.Items[0].Key);
            Notice = verify ? "已记录验证 · " + Selected!.History[0].Replace('\n', ' ') : "已保存到本机。";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { Notice = Error(verify ? "未记录验证" : "未保存", ex); }
        finally { Busy = false; }
    }

    private static string Error(string title, Exception ex) =>
        title + " · " + (ex is JsonException ? "文件格式无效。" : ex.Message);

    internal void Cancel()
    {
        SaveCommand.Cancel();
        VerifyCommand.Cancel();
        PreviewBatchCommand.Cancel();
        ApplyBatchCommand.Cancel();
        UndoBatchCommand.Cancel();
    }
}
