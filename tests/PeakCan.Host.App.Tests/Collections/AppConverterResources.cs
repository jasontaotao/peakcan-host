using System.Windows;
using PeakCan.Host.App.Composition.Converters;

namespace PeakCan.Host.App.Tests.Collections;

/// <summary>
/// 把 <c>App.xaml</c> 里定义的转换器补进测试用的 <see cref="Application"/>。
/// <para>
/// <see cref="LeakedApplicationReset.RunWithTokenResources"/> 只合并主题令牌，
/// 不合并 App 级资源。凡是挂真实视图（视图 XAML 里 <c>{StaticResource ...}</c>
/// 引用了这些转换器）的测试，都要先调一次本方法，否则
/// <see cref="System.Windows.Markup.XamlParseException"/>。
/// </para>
/// </summary>
internal static class AppConverterResources
{
    /// <summary>幂等：重复调用只是覆盖同名键。</summary>
    public static void Merge(Application app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var r = app.Resources;

        r["NullToVisibilityConverter"] = new NullToVisibilityConverter();
        r["InverseNullToVisibilityConverter"] = new InverseNullToVisibilityConverter();
        r["BoolToVis"] = new BooleanToVisibilityConverter();
        r["ColorToBrush"] = new ColorToBrushConverter();
        r["DoubleNanToStr"] = new DoubleNanToStringConverter();
        r["HexConverter"] = new HexConverter();
        r["EmptyStringToVisibilityConverter"] = new EmptyStringToVisibilityConverter();
        r["NonEmptyStringToVis"] = new NonEmptyStringToVisibilityConverter();
    }
}
