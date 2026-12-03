using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using PeakCan.Host.App.Services.HilPanel;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Views;

/// <summary>
/// Code-behind for the HIL tab. Hosts a WebView2 control that renders the
/// HIL HTML report and copies structured failure details on request.
/// </summary>
public partial class HilView : UserControl
{
    private HilViewModel? _vm;
    private bool _isLoaded;
    private bool _panelStateApplied;
    private string? _webView2Error;

    /// <summary>
    /// HIL 面板状态的独立持久化（第 7 批从 HilWindow 迁入）。目录工厂注入；
    /// null 时不持久化（单元测试/设计器）。
    /// </summary>
    public HilPanelStateStore? PanelStateStore { get; set; }

    /// <summary>测试接缝：只应在首次挂载时 +1；移动/停回不得重复 Apply。</summary>
    internal int PanelStateApplyCountForTest { get; private set; }

    public HilView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _vm = DataContext as HilViewModel;
        if (_vm is null) return;
        _isLoaded = true;
        _vm.PropertyChanged += OnVmPropertyChanged;
        UpdateReportPanel();
        _vm.RefreshAvailableChannels();

        // 面板状态只在首次挂载时应用一次：移动/浮动会触发 Unloaded→Loaded，
        // 重复 Apply 会把用户刚改的路径覆盖成磁盘旧值（第 7 批）。
        if (PanelStateStore is not null && !_panelStateApplied)
        {
            await PanelStateStore.LoadAsync(default);
            if (!_isLoaded || _vm is null) return;
            _vm.ApplyPanelState(PanelStateStore.Get());
            _vm.LoadHistory();
            _panelStateApplied = true;
            PanelStateApplyCountForTest++;
        }

        try
        {
            await ReportWebView.EnsureCoreWebView2Async();
            if (!_isLoaded || _vm is null) return;
            if (!string.IsNullOrEmpty(_vm.LatestReportPath))
                NavigateToReport(_vm.LatestReportPath);
        }
        catch (Exception ex)
        {
            if (!_isLoaded) return;
            _webView2Error = $"WebView2 runtime 未安装或损坏: {ex.Message}. 请安装 WebView2 Evergreen Runtime.";
            _vm.OnReportWebView2InitFailed(ex, _webView2Error);
            UpdateReportPanel();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        if (_vm is not null)
            _vm.PropertyChanged -= OnVmPropertyChanged;
        // 只在成功应用过状态后才写回：首次异步加载未完成就被卸载时，
        // 当前 VM 还是默认值，写回会覆盖磁盘上的用户配置。
        if (_panelStateApplied && PanelStateStore is not null && DataContext is HilViewModel panelVm)
            PanelStateStore.Set(panelVm.CapturePanelState());
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HilViewModel.LatestReportPath) &&
            !string.IsNullOrEmpty(_vm?.LatestReportPath))
            NavigateToReport(_vm.LatestReportPath);

        if (e.PropertyName is nameof(HilViewModel.ShowReportError) or nameof(HilViewModel.ReportError))
            UpdateReportPanel();
    }

    private void UpdateReportPanel()
    {
        var error = _webView2Error ?? _vm?.ReportError;
        var hasError = !string.IsNullOrEmpty(error);

        ReportFallbackText.Text = error ?? "";
        ReportFallbackText.Visibility = hasError ? Visibility.Visible : Visibility.Collapsed;
        ReportWebView.Visibility = hasError ? Visibility.Collapsed : Visibility.Visible;
    }

    private void NavigateToReport(string filePath)
    {
        if (ReportWebView.CoreWebView2 is null) return;
        ReportWebView.CoreWebView2.Navigate(new Uri(filePath).AbsoluteUri);
    }

    private TestCaseNode? FindCaseNode(StepNode stepNode) =>
        (DataContext as HilViewModel)?.ResultsTree.OfType<TestCaseNode>()
            .FirstOrDefault(tc => tc.Steps.Contains(stepNode));

    private void StepContextMenu_Opening(object sender, ContextMenuEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: StepNode stepNode } element &&
            element.ContextMenu is { } menu)
        {
            menu.Visibility = stepNode.Status == "Failed"
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    private void CopyFailureDetail_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: StepNode stepNode } ||
            FindCaseNode(stepNode) is not { } caseNode ||
            DataContext is not HilViewModel vm) return;
        Clipboard.SetText(HilViewFailureCopy.BuildFailureDetail(vm.LastSuiteName, caseNode, stepNode));
    }
}

internal static class HilViewFailureCopy
{
    internal static string BuildFailureDetail(string suiteName, TestCaseNode caseNode, StepNode stepNode) =>
        string.Join(System.Environment.NewLine,
            $"Suite: {suiteName}",
            $"Case: {caseNode.Name}",
            $"Step: {stepNode.Name}",
            $"Status: {stepNode.Status}",
            $"Message: {stepNode.Message}",
            $"Actual: {stepNode.ActualValue}",
            $"Expected: {stepNode.ExpectedValue}",
            $"Channel: {stepNode.Channel}",
            $"Frames: {string.Join("; ", stepNode.Frames.Select(f => $"{f.CanId} {f.DataHex}"))}");
}
