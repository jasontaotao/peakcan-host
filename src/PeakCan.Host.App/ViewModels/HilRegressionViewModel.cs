using System.Globalization;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.Core.HIL.Regression;
using PeakCan.Host.Infrastructure.HIL;

namespace PeakCan.Host.App.ViewModels;

public sealed class HilRegressionScope
{
    internal HilRegressionScope(HilRunHistoryDto[] runs) => Runs = runs;
    internal HilRunHistoryDto[] Runs { get; }
    public string Title => $"{Runs[0].SuiteName}  ·  {Runs[0].Mode}  ·  {Runs.Length} 次运行";
    public string Path => Runs[0].SuitePath;
}

public sealed class HilRegressionChoice
{
    internal HilRegressionChoice(HilRunHistoryDto run)
    {
        Run = run;
        Id = run.DetailId!.Value;
        CompletedUtc = run.CompletedAtUtc;
        Version = run.SoftwareVersion ?? "";
        Title = $"{run.CompletedLocal:yyyy-MM-dd HH:mm:ss.fff}  ·  {run.ResultText}  {Version}";
    }

    internal HilRegressionChoice(HilRegressionSnapshot snapshot)
    {
        Id = snapshot.Id;
        CompletedUtc = snapshot.CompletedUtc;
        Version = snapshot.Version;
        Title = $"{CompletedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}  ·  已锁定";
    }

    internal HilRunHistoryDto? Run { get; }
    internal Guid Id { get; }
    internal DateTime CompletedUtc { get; }
    internal string Version { get; }
    public string Title { get; }
}

public sealed partial class HilRegressionViewModel : ObservableObject, IDisposable
{
    private readonly HilRunHistoryStore? _store;
    private readonly IFileDialogService _dialogs;
    private readonly CancellationTokenSource _lifetime = new();
    private HilRegressionSnapshot? _locked;
    private HilRegressionResult? _result;
    private bool _confirmUnlock;
    private bool _invalidLock;
    private int _revision;
    private bool _disposed;

    internal HilRegressionViewModel(IEnumerable<HilRunHistoryDto> history, HilRunHistoryStore? store, IFileDialogService dialogs)
    {
        _store = store;
        _dialogs = dialogs;
        Scopes = history.Where(HilRunHistoryStore.EligibleForRegression)
            .GroupBy(r => store?.BaselineKey(r) ?? HilRegressionFile.ScopeFor(r.SuitePath, r.Mode))
            .Select(g => new HilRegressionScope(g.ToArray())).ToArray();
        if (Scopes.Count == 0 || store is null)
            Notice = "暂无可对比的运行。需要已结束、没有跳过用例且保留步骤明细的历史。";
        else SelectedScope = Scopes[0];
    }

    public IReadOnlyList<HilRegressionScope> Scopes { get; }
    internal Task Loading { get; private set; } = Task.CompletedTask;
    internal string? ReportHtml { get; private set; }
    public bool IsLocked => _locked is not null;
    public bool CanEditBaseline => !IsLocked && !_invalidLock && !IsBusy;
    public string LockLabel => _invalidLock ? (_confirmUnlock ? "确认隔离" : "隔离损坏文件") :
        _confirmUnlock ? "确认解锁" : IsLocked ? "解除锁定" : "锁定基线";
    public bool IsReady => !IsBusy && !_disposed;
    public string ContextText => "版本回归 · 选择基线和目标运行后生成差异";
    public bool CanTrackIssues => IsReady && _result is not null && Target?.Run is not null;

    internal HilIssueContext? IssueContext() =>
        CanTrackIssues && _result is { } result && Target?.Run is { } run
            ? new("版本对比", ct => HilIssueSource.FromComparison(
                HilRegressionFile.ScopeFor(Path.GetFullPath(run.SuitePath), run.Mode), result, ct))
            : null;

    [ObservableProperty] private HilRegressionScope? _selectedScope;
    [ObservableProperty] private IReadOnlyList<HilRegressionChoice> _baselines = [];
    [ObservableProperty] private IReadOnlyList<HilRegressionChoice> _targets = [];
    [ObservableProperty] private HilRegressionChoice? _baseline;
    [ObservableProperty] private HilRegressionChoice? _target;
    [ObservableProperty] private string _baselineVersion = "";
    [ObservableProperty] private string _targetVersion = "";
    [ObservableProperty] private string _minimumMs = HilRegressionPolicy.Default.MinMs.ToString(CultureInfo.InvariantCulture);
    [ObservableProperty] private string _minimumPercent = HilRegressionPolicy.Default.MinPercent.ToString(CultureInfo.InvariantCulture);
    [ObservableProperty] private string _notice = "";
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private bool _showAll;
    [ObservableProperty] private IReadOnlyList<HilRegressionRow> _rows = [];
    [ObservableProperty] private HilRegressionRow? _selectedRow;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsReady)), NotifyPropertyChangedFor(nameof(CanEditBaseline))]
    private bool _isBusy;

    partial void OnSelectedScopeChanged(HilRegressionScope? value)
    {
        ResetSelection();
        if (value is null || _store is null || _disposed) return;
        Loading = ExecuteAsync("正在核对基线…", async ct =>
        {
            try
            {
                var saved = await Task.Run(() => _store.ReadBaseline(value.Runs[0]), ct);
                if (ReferenceEquals(SelectedScope, value) && !ct.IsCancellationRequested)
                    Populate(value, saved, null);
            }
            catch (InvalidDataException) when (ReferenceEquals(SelectedScope, value))
            {
                _invalidLock = true;
                NotifyLock();
                throw;
            }
        });
    }

    private void ResetSelection()
    {
        _locked = null;
        _invalidLock = false;
        Baseline = null;
        Baselines = [];
        Target = null;
        Targets = [];
        Invalidate();
        NotifyLock();
    }

    private void Populate(HilRegressionScope scope, HilRegressionSnapshot? saved, Guid? preferred)
    {
        var targetId = Target?.Id;
        var targetVersion = TargetVersion;
        _locked = saved;
        _invalidLock = false;
        Baselines = saved is null ? scope.Runs.Select(r => new HilRegressionChoice(r)).ToArray() : [new(saved)];
        Baseline = Baselines.FirstOrDefault(r => r.Id == preferred) ?? Baselines[Baselines.Count > 1 ? 1 : 0];
        if (targetId is not null && Targets.FirstOrDefault(t => t.Id == targetId) is { } original)
        {
            Target = original;
            TargetVersion = targetVersion;
        }
        NotifyLock();
    }

    partial void OnBaselineChanged(HilRegressionChoice? value)
    {
        BaselineVersion = value?.Version ?? "";
        var preferred = Target?.Id;
        var version = TargetVersion;
        Targets = value is null || SelectedScope is null ? [] : SelectedScope.Runs
            .TakeWhile(r => r.DetailId != value.Id).Where(r => r.CompletedAtUtc >= value.CompletedUtc)
            .Select(r => new HilRegressionChoice(r)).ToArray();
        Target = Targets.FirstOrDefault(r => r.Id == preferred) ?? (Targets.Count > 0 ? Targets[0] : null);
        if (preferred is not null && preferred == Target?.Id) TargetVersion = version;
        Invalidate();
    }

    partial void OnTargetChanged(HilRegressionChoice? value)
    {
        TargetVersion = value?.Version ?? "";
        Invalidate();
    }

    partial void OnTargetVersionChanged(string value) => Invalidate();
    partial void OnBaselineVersionChanged(string value) => Invalidate();
    partial void OnMinimumMsChanged(string value) => Invalidate();
    partial void OnMinimumPercentChanged(string value) => Invalidate();
    partial void OnIsBusyChanged(bool value) => NotifyCommands();
    partial void OnShowAllChanged(bool value) => UpdateRows();

    private void NotifyLock()
    {
        OnPropertyChanged(nameof(IsLocked));
        OnPropertyChanged(nameof(CanEditBaseline));
        OnPropertyChanged(nameof(LockLabel));
    }

    private void NotifyCommands()
    {
        OnPropertyChanged(nameof(CanTrackIssues));
        CompareCommand.NotifyCanExecuteChanged();
        SaveReportCommand.NotifyCanExecuteChanged();
        ToggleLockCommand.NotifyCanExecuteChanged();
    }

    private void Invalidate()
    {
        _revision++;
        _result = null;
        ReportHtml = null;
        _confirmUnlock = false;
        Summary = "选择两次运行，生成回归差异报告";
        Notice = Baseline is not null && Target is null
            ? "尚无更晚的目标运行。可先锁定基线，再执行下一版测试。"
            : "软件版本可选填。只比较定位唯一、期望值相同且两边均已执行的步骤。";
        UpdateRows();
        NotifyLock();
        NotifyCommands();
    }

    private void UpdateRows()
    {
        Rows = _result is null ? [] : ShowAll ? _result.Rows :
            _result.Rows.Where(r => r.Kind != HilRegressionKind.Unchanged).ToArray();
        SelectedRow = Rows.Count > 0 ? Rows[0] : null;
    }

    private bool CanToggleLock() => IsReady && (Baseline is not null || _invalidLock) &&
        SelectedScope is not null && _store is not null;

    [RelayCommand(CanExecute = nameof(CanToggleLock))]
    private async Task ToggleLockAsync()
    {
        if (!CanToggleLock() || SelectedScope is not { } scope || _store is null) return;
        if ((_locked is not null || _invalidLock) && !_confirmUnlock)
        {
            _confirmUnlock = true;
            Notice = _invalidLock ? "再次点击将损坏文件改名保留，以便重新选择基线。" :
                "再次点击确认删除独立基线快照。已过期的历史无法恢复。";
            NotifyLock();
            return;
        }
        await ExecuteAsync("正在更新基线…", async ct =>
        {
            if (_invalidLock)
            {
                await Task.Run(() => _store.QuarantineBaseline(scope.Runs[0]), ct);
                if (!ct.IsCancellationRequested) Populate(scope, null, null);
            }
            else if (_locked is { } locked)
            {
                await Task.Run(() => _store.UnlockBaseline(scope.Runs[0], locked.Id), ct);
                if (!ct.IsCancellationRequested) Populate(scope, null, locked.Id);
            }
            else if (Baseline?.Run is { } run)
            {
                var version = BaselineVersion;
                var saved = await Task.Run(() => _store.LockBaseline(run, version, ct), ct);
                if (!ct.IsCancellationRequested) Populate(scope, saved, null);
            }
        });
    }

    private bool CanCompare() => CanToggleLock() && Target is not null;

    [RelayCommand(CanExecute = nameof(CanCompare))]
    private async Task CompareAsync()
    {
        if (!CanCompare() || Baseline is not { } baseline || Target?.Run is not { } target || _store is null) return;
        Invalidate();
        if (!int.TryParse(MinimumMs, NumberStyles.None, CultureInfo.InvariantCulture, out var ms) ||
            !int.TryParse(MinimumPercent, NumberStyles.None, CultureInfo.InvariantCulture, out var percent))
        {
            Notice = "耗时和百分比阈值都要填写非负整数。";
            return;
        }
        var revision = _revision;
        var from = BaselineVersion;
        var to = TargetVersion;
        var locked = _locked;
        await ExecuteAsync("正在生成回归差异报告…", async ct =>
        {
            var (result, html) = await Task.Run(() =>
            {
                var a = locked ?? _store.CaptureSnapshot(baseline.Run!, from);
                var b = _store.CaptureSnapshot(target, to);
                var diff = HilRegressionResult.Compare(a, b, ms, percent, ct);
                return (diff, HilRegressionReport.Render(diff, target.SuiteName, target.Mode, ct));
            }, ct);
            if (ct.IsCancellationRequested || revision != _revision) return;
            _result = result;
            ReportHtml = html;
            Summary = result.Summary;
            Notice = result.ChangedInputs ? HilRegressionReport.InputWarning :
                result.Rows.All(r => r.Kind == HilRegressionKind.Unchanged) ? "全部步骤正常通过。勾选「显示正常通过」可查看明细。" :
                "输入指纹一致。报告已生成，另存 HTML 包含全部结果。";
            UpdateRows();
        });
    }

    private bool CanSaveReport() => IsReady && ReportHtml is not null;

    [RelayCommand(CanExecute = nameof(CanSaveReport))]
    private async Task SaveReportAsync()
    {
        if (!CanSaveReport() || ReportHtml is not { } report) return;
        await ExecuteAsync("正在保存报告…", async ct =>
        {
            var path = _dialogs.ShowSaveDialog("HIL 回归差异报告 (*.html)|*.html", ".html", null);
            if (string.IsNullOrWhiteSpace(path)) { Notice = "已取消保存。"; return; }
            await Task.Run(() => HilAtomicFile.Write(path, s => s.Write(Encoding.UTF8.GetBytes(report)), true, ct), ct);
            Notice = $"已保存 {Path.GetFileName(path)}";
        });
    }

    private async Task ExecuteAsync(string progress, Func<CancellationToken, Task> action)
    {
        var ct = _lifetime.Token;
        IsBusy = true;
        Notice = progress;
        try { await action(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { Notice = $"操作失败 · {ex.Message}"; }
        finally { IsBusy = false; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
