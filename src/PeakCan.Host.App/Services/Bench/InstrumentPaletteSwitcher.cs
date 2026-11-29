using System.Windows;

namespace PeakCan.Host.App.Services.Bench;

/// <summary>
/// 仪表配色切换（phase2 §6.2）。
/// <para>
/// 做法是把 <c>Themes/InstrumentPalette.xaml</c> 这个固定槽位的内容整体替换成目标方案，
/// 而不是移除旧字典再添加新字典——后者在中间态会让 <c>DynamicResource</c> 短暂找不到
/// key，控件会退回兜底色（用户看到闪一下）甚至抛异常。
/// </para>
/// <para>
/// 槽位必须留在 <c>MergedDictionaries</c> 的原位置：位置本身不影响解析（后加的优先），
/// 但移除再插入会让 WPF 重建整棵资源树，已打开的窗口里所有 DynamicResource 都会重新求值。
/// </para>
/// </summary>
public static class InstrumentPaletteSwitcher
{
    /// <summary>布局文件里没有记录方案名时用的默认方案。</summary>
    public const string DefaultPalette = "InstrumentClassic";

    private static readonly string[] Known =
    {
        "InstrumentClassic", "InstrumentHighContrast", "InstrumentSoft",
    };

    /// <summary>槽位字典在 App.xaml 里的文件名，用于在 MergedDictionaries 中认出它。</summary>
    private const string SlotFile = "InstrumentPalette.xaml";

    /// <summary>这个名字是否是已实现的方案。未知名字由调用方回落到默认。</summary>
    public static bool IsKnown(string? paletteName)
        => paletteName is not null && Array.IndexOf(Known, paletteName) >= 0;

    /// <summary>已实现方案的全部名字，供菜单列举。</summary>
    public static IReadOnlyList<string> KnownPalettes => Known;

    /// <summary>
    /// 应用一套配色。未知名字回落到 <see cref="DefaultPalette"/>；没有
    /// <see cref="Application"/>（单元测试未建 App）时静默返回——资源切换只影响显示，
    /// 不该让调用方因为「没有应用实例」而失败。
    /// </summary>
    public static void Apply(string? paletteName)
    {
        var name = IsKnown(paletteName) ? paletteName! : DefaultPalette;

        var app = Application.Current;
        if (app is null) return;

        // 用 Application.LoadComponent 而不是 new ResourceDictionary { Source = ... }：
        // Uri 构造器把 "pack://application:,,," 里的 "application:" 当成带端口的 authority
        // 而抛 UriFormatException（连 UriKind.Absolute 也挡不住）。WPF 自己的 pack URI
        // 解析器认得这个写法，LoadComponent 走的就是它。
        var palettes = (ResourceDictionary)Application.LoadComponent(
            new Uri("/PeakCan.Host;component/Themes/InstrumentPalettes.xaml", UriKind.Relative));
        if (palettes[name] is not ResourceDictionary chosen) return;

        var slot = FindSlot(app.Resources.MergedDictionaries);
        if (slot is null) return;

        // 直接把 10 个 key 搬进槽位本身，而不是塞进它的 MergedDictionaries。
        // 后者实测不会让 DynamicResource 的表达式失效——WPF 只监听字典自身的 key 变化，
        // 不监听它 MergedDictionaries 里子字典的内容替换，控件不会重绘（颜色停在旧值）。
        slot.Clear();
        foreach (var key in chosen.Keys)
        {
            if (key is string keyName) slot[keyName] = chosen[key];
        }
    }

    /// <summary>
    /// 找出 App.xaml 里的槽位字典。优先按 <see cref="ResourceDictionary.Source"/> 的文件名认，
    /// 认不到再按内容认——测试夹具用 <c>XamlReader.Parse</c> 建字典，<c>Source</c> 为 null，
    /// 只按 Source 找会在测试里永远找不到槽位（切换静默失效，测试却以为测过了）。
    /// </summary>
    private static ResourceDictionary? FindSlot(IEnumerable<ResourceDictionary> merged)
    {
        foreach (var dict in merged)
        {
            if (dict.Source?.OriginalString.EndsWith(SlotFile, StringComparison.Ordinal) == true)
                return dict;
        }
        // 内容识别（测试夹具走这条）：三套方案的合集字典含 InstrumentClassic 这个 key，
        // 槽位不含——它装的是展开后的 10 个颜色 key（或者启动时还没填，是空的）。
        // 空槽位也要认出来，否则首次启动找不到槽位，配色永远不生效。
        foreach (var dict in merged)
        {
            if (dict.Contains("InstrumentClassic")) continue;
            if (dict.Contains("InstrumentTrend1")) return dict;
            // 空字典且不是别的东西：这就是尚未填充的槽位。
            if (dict.Count == 0 && dict.MergedDictionaries.Count == 0) return dict;
        }
        return null;
    }
}
