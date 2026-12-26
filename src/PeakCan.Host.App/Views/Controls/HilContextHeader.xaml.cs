using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace PeakCan.Host.App.Views.Controls;

/// <summary>
/// HIL 子页面共用的上下文头部，统一返回语义、来源信息和右侧操作区。
/// </summary>
public partial class HilContextHeader : UserControl
{
    public HilContextHeader() => InitializeComponent();

    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(HilContextHeader), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty SubtitleProperty = DependencyProperty.Register(
        nameof(Subtitle), typeof(string), typeof(HilContextHeader), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty ContextProperty = DependencyProperty.Register(
        nameof(Context), typeof(string), typeof(HilContextHeader), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty ContextToolTipProperty = DependencyProperty.Register(
        nameof(ContextToolTip), typeof(object), typeof(HilContextHeader));

    public static readonly DependencyProperty BackLabelProperty = DependencyProperty.Register(
        nameof(BackLabel), typeof(string), typeof(HilContextHeader), new PropertyMetadata("返回"));

    public static readonly DependencyProperty BackCommandProperty = DependencyProperty.Register(
        nameof(BackCommand), typeof(ICommand), typeof(HilContextHeader));

    public static readonly DependencyProperty ActionsProperty = DependencyProperty.Register(
        nameof(Actions), typeof(object), typeof(HilContextHeader));

    public static readonly DependencyProperty AutomationIdProperty = DependencyProperty.Register(
        nameof(AutomationId), typeof(string), typeof(HilContextHeader), new PropertyMetadata(string.Empty));

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string Subtitle
    {
        get => (string)GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    public string Context
    {
        get => (string)GetValue(ContextProperty);
        set => SetValue(ContextProperty, value);
    }

    public object? ContextToolTip
    {
        get => GetValue(ContextToolTipProperty);
        set => SetValue(ContextToolTipProperty, value);
    }

    public string BackLabel
    {
        get => (string)GetValue(BackLabelProperty);
        set => SetValue(BackLabelProperty, value);
    }

    public ICommand? BackCommand
    {
        get => (ICommand?)GetValue(BackCommandProperty);
        set => SetValue(BackCommandProperty, value);
    }

    public object? Actions
    {
        get => GetValue(ActionsProperty);
        set => SetValue(ActionsProperty, value);
    }

    public string AutomationId
    {
        get => (string)GetValue(AutomationIdProperty);
        set => SetValue(AutomationIdProperty, value);
    }
}
