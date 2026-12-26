using System.Windows;
using System.Windows.Controls;

namespace PeakCan.Host.App.Composition.Controls;

/// <summary>
/// 为 WPF PasswordBox 提供可绑定的密码属性。
/// WPF 原生 PasswordBox.Password 不是依赖属性，刷写配置中的手动密钥需要掩码显示，
/// 同时仍要保持和 FlashStep.SecurityAccess.ManualKeyHex 的双向绑定。
/// </summary>
public static class PasswordBoxAssistant
{
    public static readonly DependencyProperty BoundPasswordProperty =
        DependencyProperty.RegisterAttached(
            "BoundPassword",
            typeof(string),
            typeof(PasswordBoxAssistant),
            new FrameworkPropertyMetadata(
                string.Empty,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                OnBoundPasswordChanged));

    private static readonly DependencyProperty IsUpdatingProperty =
        DependencyProperty.RegisterAttached(
            "IsUpdating",
            typeof(bool),
            typeof(PasswordBoxAssistant),
            new PropertyMetadata(false));

    public static string GetBoundPassword(DependencyObject element)
        => element.GetValue(BoundPasswordProperty) as string ?? string.Empty;

    public static void SetBoundPassword(DependencyObject element, string value)
        => element.SetValue(BoundPasswordProperty, value);

    private static bool GetIsUpdating(DependencyObject element)
        => (bool)element.GetValue(IsUpdatingProperty);

    private static void SetIsUpdating(DependencyObject element, bool value)
        => element.SetValue(IsUpdatingProperty, value);

    private static void OnBoundPasswordChanged(DependencyObject dependencyObject,
        DependencyPropertyChangedEventArgs args)
    {
        if (dependencyObject is not PasswordBox passwordBox)
            return;

        passwordBox.PasswordChanged -= OnPasswordChanged;
        if (!GetIsUpdating(passwordBox))
        {
            var password = args.NewValue as string ?? string.Empty;
            if (!string.Equals(passwordBox.Password, password, StringComparison.Ordinal))
                passwordBox.Password = password;
        }
        passwordBox.PasswordChanged += OnPasswordChanged;
    }

    private static void OnPasswordChanged(object sender, RoutedEventArgs args)
    {
        if (sender is not PasswordBox passwordBox || GetIsUpdating(passwordBox))
            return;

        try
        {
            SetIsUpdating(passwordBox, true);
            SetBoundPassword(passwordBox, passwordBox.Password);
        }
        finally
        {
            SetIsUpdating(passwordBox, false);
        }
    }
}
