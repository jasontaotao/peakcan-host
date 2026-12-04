using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using PeakCan.Host.App.Workspace.Recovery;

namespace PeakCan.Host.App.Views.Workspace;

/// <summary>
/// 资源恢复决策对话框（spec §5.2）：只展示恢复计划并收集用户决策，
/// 自身不加载、不卸载、不重定位任何源。取消/关闭返回 Cancel。
/// </summary>
public partial class WorkspaceResourceChoiceDialog : Window
{
    public const string SkipOption = "跳过";
    public const string UseAsNewOption = "作为新源";
    public const string RelocateOption = "重新定位…";

    public WorkspaceResourceChoiceDialog(WorkspaceRestorePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        // 只有 Missing/Changed/Unresolved 的资源需要决策；Ok 资源不得默认 Skip，
        // 否则“打开”会顺带跳过健康资源。Unsupported 只展示，不提供处理方式。
        var bindingResourceIds = plan.Bindings
            .Select(b => b.Binding.ResourceId)
            .Where(id => id is not null)
            .ToHashSet(StringComparer.Ordinal);
        ResourceRows = plan.Resources
            .Select(status => new ResourceChoiceRow(
                status, bindingResourceIds.Contains(status.ResourceId)))
            .ToList();
        BindingRows = plan.Bindings.Select(status => new BindingChoiceRow(status)).ToList();

        InitializeComponent();
        DataContext = this;
    }

    public IReadOnlyList<ResourceChoiceRow> ResourceRows { get; }

    public IReadOnlyList<BindingChoiceRow> BindingRows { get; }

    public IReadOnlyList<WorkspaceResourceDecision> ResourceDecisions { get; private set; } = [];

    public IReadOnlyList<WorkspaceBindingDecision> BindingDecisions { get; private set; } = [];

    /// <summary>
    /// 应用资源行的选择。Relocate 通过 <paramref name="pickPath"/> 选文件；
    /// 取消或选择器异常一律退回 Skip 并清空路径，绝不让 Relocate 停留在无路径状态。
    /// </summary>
    internal void SelectResourceOption(
        ResourceChoiceRow row, string option, Func<string?> pickPath)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(pickPath);

        row.NewPath = null;
        row.SelectedOption = option;
        if (!string.Equals(option, RelocateOption, StringComparison.Ordinal))
            return;

        string? path;
        try
        {
            path = pickPath();
        }
        catch (Exception)
        {
            // UI 回调不得把系统文件对话框异常漏给调度器；取消语义即“未选择”。
            path = null;
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            row.SelectedOption = SkipOption;
            return;
        }

        row.NewPath = path;
    }

    internal IReadOnlyList<WorkspaceResourceDecision> CollectResourceDecisions()
        => ResourceRows
            .Where(row => row.HasDecision)
            .Select(row =>
            {
                var kind = row.SelectedOption switch
                {
                    UseAsNewOption => WorkspaceDecisionKind.UseAsNew,
                    RelocateOption when !string.IsNullOrWhiteSpace(row.NewPath)
                        => WorkspaceDecisionKind.Relocate,
                    _ => WorkspaceDecisionKind.Skip,
                };
                return new WorkspaceResourceDecision(
                    row.Status.ResourceId, kind,
                    kind == WorkspaceDecisionKind.Relocate ? row.NewPath : null);
            })
            .ToList();

    internal IReadOnlyList<WorkspaceBindingDecision> CollectBindingDecisions()
        => BindingRows
            .Where(row => row.HasChoice && !string.IsNullOrWhiteSpace(row.SelectedCandidate))
            .Select(row => new WorkspaceBindingDecision(
                row.Status.Binding.Key, WorkspaceDecisionKind.UseNew, row.SelectedCandidate))
            .ToList();

    private void OnResourceOptionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { DataContext: ResourceChoiceRow row } combo)
            return;

        var option = combo.SelectedItem as string ?? SkipOption;
        SelectResourceOption(row, option, () => PickRelocatePath(row));
    }

    private string? PickRelocatePath(ResourceChoiceRow row)
    {
        var dialog = new OpenFileDialog
        {
            Title = $"重新定位资源 {row.Status.ResourceId}",
            Filter = "所有文件|*.*",
            CheckFileExists = true,
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        ResourceDecisions = CollectResourceDecisions();
        BindingDecisions = CollectBindingDecisions();
        DialogResult = true;
    }

    private static string DescribeResourceState(WorkspaceResourceState state) => state switch
    {
        WorkspaceResourceState.Ok => "正常",
        WorkspaceResourceState.Missing => "缺失",
        WorkspaceResourceState.Changed => "内容已变化",
        WorkspaceResourceState.Unresolved => "未解析",
        WorkspaceResourceState.Unsupported => "不支持",
        _ => state.ToString(),
    };

    private static string DescribeOutcome(WorkspaceLocatorOutcome outcome) => outcome switch
    {
        WorkspaceLocatorOutcome.Matched => "已匹配",
        WorkspaceLocatorOutcome.Choice => "需要选择运行时源",
        WorkspaceLocatorOutcome.Unresolved => "未解析",
        _ => outcome.ToString(),
    };

    /// <summary>行数据基类：ComboBox 双向绑定需要属性变更通知。</summary>
    public abstract class ObservableRow : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        protected void SetField<T>(
            ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    /// <summary>单个资源的展示与选择。Ok/Unsupported 行只展示，不产生决策。</summary>
    public sealed class ResourceChoiceRow : ObservableRow
    {
        private string _selectedOption = SkipOption;

        internal ResourceChoiceRow(WorkspaceResourceStatus status, bool hasBinding)
        {
            Status = status;
            var options = new List<string> { SkipOption };
            // UseAsNew 必须至少有一个 binding 可迁移，否则决策校验会整体失败。
            if (hasBinding) options.Add(UseAsNewOption);
            options.Add(RelocateOption);
            Options = options;
        }

        public WorkspaceResourceStatus Status { get; }

        public IReadOnlyList<string> Options { get; }

        public string SelectedOption
        {
            get => _selectedOption;
            set => SetField(ref _selectedOption, value);
        }

        public string? NewPath { get; set; }

        public bool HasDecision => Status.State is WorkspaceResourceState.Missing
            or WorkspaceResourceState.Changed or WorkspaceResourceState.Unresolved;

        public string Title => $"{Status.ResourceId}（{DescribeResourceState(Status.State)}）";

        public string DetailText
        {
            get
            {
                var pieces = new List<string>();
                if (!string.IsNullOrWhiteSpace(Status.ResolvedPath))
                    pieces.Add(Status.ResolvedPath!);
                if (!string.IsNullOrWhiteSpace(Status.Detail))
                    pieces.Add(Status.Detail!);
                return pieces.Count == 0 ? "无可用路径" : string.Join(" · ", pieces);
            }
        }
    }

    /// <summary>单个绑定的展示；仅 Choice 且候选非空时允许选择运行时源。</summary>
    public sealed class BindingChoiceRow : ObservableRow
    {
        private string? _selectedCandidate;

        internal BindingChoiceRow(WorkspaceBindingStatus status)
        {
            Status = status;
            _selectedCandidate = status.CandidateIds.Count > 0
                ? status.CandidateIds[0]
                : null;
        }

        public WorkspaceBindingStatus Status { get; }

        public IReadOnlyList<string> CandidateIds => Status.CandidateIds;

        public string? SelectedCandidate
        {
            get => _selectedCandidate;
            set => SetField(ref _selectedCandidate, value);
        }

        public bool HasChoice => Status.Outcome == WorkspaceLocatorOutcome.Choice
            && CandidateIds.Count > 0;

        public string Title =>
            $"{Status.Binding.RawDomain} · {Status.Binding.PersistedSourceId}";

        public string DetailText => $"定位结果：{DescribeOutcome(Status.Outcome)}";
    }
}
