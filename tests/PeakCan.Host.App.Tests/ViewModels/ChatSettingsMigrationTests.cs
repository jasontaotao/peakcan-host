using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.ChatTools;
using PeakCan.Host.App.Services.Nm;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Core.Replay;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// 子 spec §5.1：设置面板的成员必须随对话一起迁到 <see cref="AiConversationViewModel"/>。
/// <para>
/// <b>为什么需要这条测试</b>：WPF 绑定失败是静默的——属性不存在时既不抛异常也不
/// 写日志，用户只会看到一片空白的面板。两个宿主（TraceViewer 的 AI 页、独立
/// <c>ai</c> 视图）复用同一份 XAML，只要有一个绑定目标漏迁，就有一整块 UI 消失，
/// 而且测试全绿（没有任何断言覆盖 XAML 绑定）。
/// </para>
/// <para>
/// 4e-4：扫描器重写为「全属性 + 多绑定 + DataContext 层级 + 完整基线」。
/// 旧扫描器只读 5 个属性、每个属性只取第一个绑定、跳过所有点分路径，且用四种
/// VM 的并集判断——绑错层级也会假绿。
/// </para>
/// </summary>
public class ChatSettingsMigrationTests
{
    /// <summary>
    /// 面板级绑定（DataContext = 视图 VM）。消息项级绑定（DataTemplate 内，
    /// DataContext = ChatMessageViewModel）不在此列——它们留在消息模型上。
    /// </summary>
    private static readonly string[] PanelLevelPaths =
    [
        "AutoConfirm",
        "ChatConnectionStatus",
        "ChatCustomApiBase",
        "ChatInput",
        "ChatMessages",
        "ChatModelInput",
        "ChatNewKeyAlias",
        "ChatPrefillHint",
        "ChatProviders",
        "ChatSavedKeys",
        "ChatSelectedProvider",
        "ClearChatCommand",
        "ErrorMessage",
        "ExportChatCommand",
        "HasChatPrefillHint",
        "HasMessages",
        "HasNoMessages",
        "IsChatBusy",
        "IsCustomChatProvider",
        "IsTestingChatConnection",
        "ResetChatConfigCommand",
        "SendMessageCommand",
        "SendSuggestionCommand",
        "ShowChatSettings",
        "StatusMessage",
        "TestAndSaveChatKeyCommand",
        "ToggleChatSettingsCommand",
    ];

    [Fact]
    public void Every_Panel_Level_Binding_Path_Exists_On_The_Ai_ViewModel()
    {
        var vm = BuildVm();
        var type = vm.GetType();

        var missing = PanelLevelPaths
            .Where(p => type.GetProperty(p, BindingFlags.Public | BindingFlags.Instance) is null)
            .ToList();

        missing.Should().BeEmpty(
            "这些是 TraceViewerViewChatPanel.xaml 的面板级绑定目标；缺一个 WPF 就静默绑不上，"
            + "用户看到的是空白面板。缺失项：{0}",
            string.Join(", ", missing));
    }

    /// <summary>
    /// 完整绑定基线（不去重）：文档序号保证三个欢迎按钮、两处 IsCustomChatProvider、
    /// 空 CommandParameter 等重复项都在。任何新增/删除绑定都必须同步更新这里。
    /// <para>
    /// 格式：<c>序号:元素.属性/属性元素=路径@上下文类型</c>。
    /// 空路径用 <c>&lt;item&gt;</c> 表示「当前 DataContext 项」。
    /// </para>
    /// </summary>
    private static readonly string[] ExpectedBindings =
    [
        "1:Button.Command=ToggleChatSettingsCommand@AiConversationViewModel",
        "2:Button.Command=ExportChatCommand@AiConversationViewModel",
        "3:Button.Command=ClearChatCommand@AiConversationViewModel",
        "4:CheckBox.IsChecked=AutoConfirm@AiConversationViewModel",
        "5:Border.Visibility=ShowChatSettings@AiConversationViewModel",
        "6:ComboBox.ItemsSource=ChatProviders@AiConversationViewModel",
        "7:ComboBox.SelectedItem=ChatSelectedProvider@AiConversationViewModel",
        "8:TextBox.Text=ChatNewKeyAlias@AiConversationViewModel",
        "9:TextBox.Text=ChatModelInput@AiConversationViewModel",
        "10:TextBlock.Visibility=IsCustomChatProvider@AiConversationViewModel",
        "11:TextBox.Text=ChatCustomApiBase@AiConversationViewModel",
        "12:TextBox.Visibility=IsCustomChatProvider@AiConversationViewModel",
        "13:Button.Command=TestAndSaveChatKeyCommand@AiConversationViewModel",
        "14:Button.IsEnabled=IsTestingChatConnection@AiConversationViewModel",
        "15:Button.Command=ResetChatConfigCommand@AiConversationViewModel",
        "16:TextBlock.Text=ChatConnectionStatus@AiConversationViewModel",
        "17:ItemsControl.ItemsSource=ChatSavedKeys@AiConversationViewModel",
        "18:TextBlock.Text=DisplayName@SavedKeyInfo",
        "19:TextBlock.Visibility=IsActive@SavedKeyInfo",
        "20:Button.Command=SwitchChatKeyCommand@AiConversationViewModel",
        "21:Button.CommandParameter=<item>@SavedKeyInfo",
        "22:Button.Command=DeleteChatKeyCommand@AiConversationViewModel",
        "23:Button.CommandParameter=<item>@SavedKeyInfo",
        "24:StackPanel.Visibility=HasNoMessages@AiConversationViewModel",
        "25:Button.Command=SendSuggestionCommand@AiConversationViewModel",
        "26:Button.Command=SendSuggestionCommand@AiConversationViewModel",
        "27:Button.Command=SendSuggestionCommand@AiConversationViewModel",
        "28:ItemsControl.ItemsSource=ChatMessages@AiConversationViewModel",
        "29:ItemsControl.Visibility=HasMessages@AiConversationViewModel",
        "30:Border.Visibility=IsUser@ChatMessageViewModel",
        "31:TextBox.Text=Content@ChatMessageViewModel",
        "32:Border.Visibility=IsAssistant@ChatMessageViewModel",
        "33:EvidenceTextBlock.Content=Content@ChatMessageViewModel",
        "34:EvidenceTextBlock.IsStreaming=IsStreaming@ChatMessageViewModel",
        "35:EvidenceTextBlock.EvidenceProvider=<item>@AiConversationViewModel",
        "36:EvidenceTextBlock.OpenCommand=OpenEvidenceCommand@AiConversationViewModel",
        "37:TextBlock.Visibility=IsStreaming@ChatMessageViewModel",
        "38:Expander.Visibility=IsToolLog@ChatMessageViewModel",
        "39:Run.Text=Tools.Count@ChatMessageViewModel",
        "40:ItemsControl.ItemsSource=Tools@ChatMessageViewModel",
        "41:TextBlock.Text=Name@ToolCallEntry",
        "42:TextBox.Text=Result@ToolCallEntry",
        "43:Border.Visibility=HasChatPrefillHint@AiConversationViewModel",
        "44:TextBlock.Text=ChatPrefillHint@AiConversationViewModel",
        "45:TextBlock.Text=ErrorMessage@AiConversationViewModel",
        "46:TextBlock.Visibility=ErrorMessage@AiConversationViewModel",
        "47:TextBlock.Text=StatusMessage@AiConversationViewModel",
        "48:TextBlock.Visibility=StatusMessage@AiConversationViewModel",
        "49:Button.Command=SendMessageCommand@AiConversationViewModel",
        "50:DataTrigger.Binding=IsChatBusy@AiConversationViewModel",
        "51:TextBox.Text=ChatInput@AiConversationViewModel",
    ];

    [Fact]
    public void Every_Xaml_Binding_Resolves_On_Its_Data_Context_And_The_Baseline_Is_Complete()
    {
        var actual = ReadBindings().Select(Format).ToList();

        actual.Should().Equal(ExpectedBindings,
            "绑定基线必须与 TraceViewerViewChatPanel.xaml 完全一致；"
            + "新增/删除绑定要同步更新基线，不能让扫描器静默漏扫");
    }

    [Fact]
    public void Every_Binding_Path_Resolves_On_Its_Own_Context_Type()
    {
        var unresolved = ReadBindings()
            .Where(b => b.PropertyPath is { Length: > 0 })
            .Where(b => b.ContextType.GetProperty(
                FirstSegment(b.PropertyPath!), BindingFlags.Public | BindingFlags.Instance) is null)
            .Select(b => $"{b.Owner}.{b.Member} = {b.PropertyPath} @ {b.ContextType.Name}")
            .ToList();

        unresolved.Should().BeEmpty(
            "绑定路径必须在它所处的 DataContext 类型上存在；"
            + "旧扫描器用四种 VM 的并集判断，绑错层级也会假绿。未解析项：{0}",
            string.Join("; ", unresolved));
    }

    [Fact]
    public void RelativeSource_Bindings_Point_At_The_Panel_ViewModel()
    {
        var relative = ReadBindings()
            .Where(b => b.HasUserControlRelativeSource)
            .ToList();

        relative.Should().NotBeEmpty(
            "设置面板/证据链接使用 RelativeSource=UserControl，提取失败说明解析逻辑坏了");
        relative.Where(b => b.PropertyPath is { Length: > 0 })
            .Should().OnlyContain(b => b.ContextType == typeof(AiConversationViewModel)
                && typeof(AiConversationViewModel).GetProperty(
                    FirstSegment(b.PropertyPath!), BindingFlags.Public | BindingFlags.Instance) != null);
    }

    [Fact]
    public void Unsupported_Binding_Forms_Are_Reported_Not_Silently_Dropped()
    {
        var unsupported = ReadBindings()
            .Where(b => b.UnsupportedReason is not null)
            .Select(b => $"{b.Owner}.{b.Member} = {b.PropertyPath}: {b.UnsupportedReason}")
            .ToList();

        unsupported.Should().BeEmpty(
            "裸 DataContext（无 RelativeSource）或未知模板上下文不得静默丢弃；"
            + "未支持项：{0}",
            string.Join("; ", unsupported));
    }

    [Fact]
    public void Setter_Value_Bindings_Are_Not_Silently_Skipped()
    {
        // 当前 XAML 没有绑定型 Setter。将来若新增，扫描器会记录在这里，
        // 逼人决定它属于哪个 DataContext，而不是笼统按 Style 排除。
        ReadSetterValueBindings().Should().BeEmpty(
            "Setter.Value 绑定需要单独决定上下文；新增时必须更新扫描器与基线");
    }

    [Fact]
    public void Setter_Value_Element_Bindings_Go_To_The_Dedicated_Guard_Not_The_Main_Baseline()
    {
        var doc = XDocument.Parse("""
            <Style>
              <Setter Property="Tag">
                <Setter.Value>
                  <Binding/>
                </Setter.Value>
              </Setter>
            </Style>
            """);

        ReadBindings(doc).Should().BeEmpty(
            "Setter.Value 的目标不是 VM，不能按面板/模板上下文校验");
        ReadSetterValueBindings(doc).Should().ContainSingle(
            "元素形式的 Setter.Value 绑定必须进入独立守卫，不能静默漏扫");
    }

    [Fact]
    public void An_Element_Form_Binding_Without_Path_Is_Recorded_As_The_Current_Item()
    {
        // 当前 XAML 没有元素形式绑定；但扫描器不能因为「没 Path」就漏掉它。
        var doc = XDocument.Parse("""
            <ItemsControl ItemsSource="{Binding ChatMessages}">
              <ItemsControl.ItemTemplate>
                <DataTemplate>
                  <TextBlock>
                    <TextBlock.Text>
                      <Binding/>
                    </TextBlock.Text>
                  </TextBlock>
                </DataTemplate>
              </ItemsControl.ItemTemplate>
            </ItemsControl>
            """);

        var bindings = ReadBindings(doc);

        bindings.Should().Contain(b => b.Owner == "Binding"
            && b.PropertyPath == null
            && b.ContextType == typeof(ChatMessageViewModel),
            "空路径的 <Binding/> 表示当前项，必须进入扫描结果与基线");
    }

    [Fact]
    public void Api_Key_Password_Sync_Entry_Point_Exists()
    {
        // PasswordBox.Password 不可绑定，code-behind 直接调这个方法。
        // 漏了它，用户输的 Key 永远传不进 VM（而且完全没有报错）。
        typeof(AiConversationViewModel)
            .GetMethod("SetChatApiKeyInput", BindingFlags.Public | BindingFlags.Instance,
                [typeof(string)])
            .Should().NotBeNull("TraceViewerViewChatPanel.xaml.cs 依赖它同步 PasswordBox");
    }

    // ---- 扫描器 ----

    private sealed record BindingOccurrence(
        int Order,
        string Owner,
        string Member,
        string? PropertyPath,
        Type ContextType,
        bool HasUserControlRelativeSource,
        string? UnsupportedReason);

    private static string Format(BindingOccurrence b)
        => $"{b.Order}:{b.Owner}.{b.Member}={b.PropertyPath ?? "<item>"}@{b.ContextType.Name}";

    private static string FirstSegment(string path)
    {
        var dot = path.IndexOf('.');
        return dot < 0 ? path : path[..dot];
    }

    private static List<BindingOccurrence> ReadBindings() => ReadBindings(LoadXaml());

    private static List<BindingOccurrence> ReadBindings(XDocument doc)
    {
        var result = new List<BindingOccurrence>();
        var order = 0;

        foreach (var element in doc.Descendants())
        {
            foreach (var attribute in element.Attributes())
            {
                // Setter.Value 的目标是样式化元素，不是某个 VM；由独立守卫报告。
                if (element.Name.LocalName == "Setter" && attribute.Name.LocalName == "Value")
                    continue;
                if (!attribute.Value.Contains("{Binding", StringComparison.Ordinal)) continue;

                foreach (var inner in ExtractBindingInners(attribute.Value))
                {
                    result.Add(ParseOccurrence(
                        ++order, element, attribute.Name.LocalName, inner));
                }
            }

            // 元素形式的 <Binding/>（包括 MultiBinding 的子项）。空路径表示
            // 「当前 DataContext 项」——必须记录，不能因为没 Path 就静默漏扫。
            // Setter 内的元素形式绑定同样由独立守卫报告，不进主基线。
            if (element.Name.LocalName == "Binding"
                && !element.Ancestors().Any(a => a.Name.LocalName == "Setter"))
            {
                var elementPath = (string?)element.Attribute("Path");
                var relative = (string?)element.Attribute("RelativeSource") is { } rs
                    && rs.Contains("UserControl", StringComparison.Ordinal);
                string? unsupported = null;
                if (relative)
                {
                    if (elementPath == "DataContext") elementPath = null;
                    else if (elementPath?.StartsWith("DataContext.", StringComparison.Ordinal) == true)
                        elementPath = elementPath["DataContext.".Length..];
                    else if (elementPath is not null)
                        unsupported = "RelativeSource=UserControl 只支持 DataContext 或 DataContext.X";
                }

                var context = relative
                    ? typeof(AiConversationViewModel)
                    : ContextTypeFor(element.Parent ?? element);
                if (context is null)
                {
                    context = typeof(AiConversationViewModel);
                    unsupported ??= "无法从所在 ItemsControl/DataTemplate 推断 DataContext 类型";
                }

                result.Add(new BindingOccurrence(
                    ++order, "Binding", "Path", elementPath, context, relative, unsupported));
            }
        }

        return result;
    }

    private static BindingOccurrence ParseOccurrence(
        int order, XElement element, string member, string inner)
    {
        var path = ExtractPath(inner);
        var relative = HasUserControlRelativeSource(inner);
        var owner = element.Name.LocalName;

        // RelativeSource=UserControl：DataContext 或 DataContext.X 都指向面板 VM。
        if (relative)
        {
            if (path is null or "DataContext")
                return new BindingOccurrence(order, owner, member, null,
                    typeof(AiConversationViewModel), true, null);

            if (path.StartsWith("DataContext.", StringComparison.Ordinal))
                return new BindingOccurrence(order, owner, member,
                    path["DataContext.".Length..], typeof(AiConversationViewModel), true, null);

            return new BindingOccurrence(order, owner, member, path,
                typeof(AiConversationViewModel), true,
                "RelativeSource=UserControl 只支持 DataContext 或 DataContext.X");
        }

        // 没有 RelativeSource 的裸 DataContext 不静默豁免。
        if (path == "DataContext")
            return new BindingOccurrence(order, owner, member, path,
                ContextTypeFor(element) ?? typeof(AiConversationViewModel), false,
                "裸 DataContext 需要显式 RelativeSource 才能确定层级");

        var context = ContextTypeFor(element);
        if (context is null)
        {
            return new BindingOccurrence(order, owner, member, path,
                typeof(AiConversationViewModel), false,
                "无法从所在 ItemsControl/DataTemplate 推断 DataContext 类型");
        }

        return new BindingOccurrence(order, owner, member, path, context, false, null);
    }

    private static IEnumerable<string> ExtractBindingInners(string value)
    {
        var search = 0;
        while (true)
        {
            var start = value.IndexOf("{Binding", search, StringComparison.Ordinal);
            if (start < 0) yield break;

            var end = FindMatchingBrace(value, start);
            yield return value[(start + "{Binding".Length)..end];
            search = end + 1;
        }
    }

    /// <summary>支持嵌套 markup extension（RelativeSource={...}）的括号配对。</summary>
    private static int FindMatchingBrace(string text, int openIndex)
    {
        var depth = 0;
        for (var i = openIndex; i < text.Length; i++)
        {
            if (text[i] == '{') depth++;
            else if (text[i] == '}')
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return text.Length;
    }

    private static string? ExtractPath(string inner)
    {
        foreach (var part in SplitTopLevel(inner, ','))
        {
            var trimmed = part.Trim();
            if (trimmed.StartsWith("Path=", StringComparison.Ordinal))
                return trimmed["Path=".Length..].Trim();
        }

        // 位置参数：第一个不含 '=' 的片段。`{Binding}` 没有位置参数。
        foreach (var part in SplitTopLevel(inner, ','))
        {
            var trimmed = part.Trim();
            if (trimmed.Length > 0 && !trimmed.Contains('=')) return trimmed;
        }

        return null;
    }

    private static List<string> SplitTopLevel(string text, char separator)
    {
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '{') depth++;
            else if (text[i] == '}') depth--;
            else if (text[i] == separator && depth == 0)
            {
                parts.Add(text[start..i]);
                start = i + 1;
            }
        }
        parts.Add(text[start..]);
        return parts;
    }

    private static bool HasUserControlRelativeSource(string inner)
        => Regex.IsMatch(inner,
            @"RelativeSource\s*=\s*\{\s*RelativeSource[^}]*AncestorType\s*=\s*UserControl",
            RegexOptions.IgnoreCase);

    private static Type? ContextTypeFor(XElement element)
    {
        var template = element.AncestorsAndSelf()
            .FirstOrDefault(a => a.Name.LocalName == "DataTemplate");
        if (template is null) return typeof(AiConversationViewModel);

        var itemsControl = template.Ancestors()
            .FirstOrDefault(a => a.Name.LocalName == "ItemsControl");
        if (itemsControl is null) return null;

        var itemsSource = (string?)itemsControl.Attribute("ItemsSource");
        if (itemsSource is null) return null;

        var path = ExtractBindingInners(itemsSource)
            .Select(ExtractPath)
            .FirstOrDefault(p => p is not null);

        return path switch
        {
            "ChatSavedKeys" => typeof(SavedKeyInfo),
            "ChatMessages" => typeof(ChatMessageViewModel),
            "Tools" => typeof(ToolCallEntry),
            // 嵌套 Tools 模板必须先命中最近的 ItemsControl（ItemsSource=Tools），
            // 不能落到外层 ChatMessages。
            _ => null,
        };
    }

    private static List<string> ReadSetterValueBindings() => ReadSetterValueBindings(LoadXaml());

    private static List<string> ReadSetterValueBindings(XDocument doc)
    {
        var attributeBindings = doc.Descendants()
            .Where(e => e.Name.LocalName == "Setter")
            .SelectMany(e => e.Attributes())
            .Where(a => a.Name.LocalName == "Value"
                && a.Value.Contains("{Binding", StringComparison.Ordinal))
            .Select(a => a.Value)
            .ToList();

        // 元素形式：<Setter.Value><Binding/></Setter.Value>
        var elementBindings = doc.Descendants()
            .Where(e => e.Name.LocalName == "Setter")
            .SelectMany(e => e.Descendants())
            .Where(e => e.Name.LocalName is "Binding" or "MultiBinding")
            .Select(e => e.Name.LocalName)
            .ToList();

        return [.. attributeBindings, .. elementBindings];
    }

    private static XDocument LoadXaml()
    {
        var xamlPath = Path.Combine(FindRepoRoot(),
            "src", "PeakCan.Host.App", "Views", "TraceViewerViewChatPanel.xaml");
        return XDocument.Load(xamlPath);
    }

    private static AiConversationViewModel BuildVm()
    {
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(Array.Empty<TraceSource>());
        var dbc = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
        var nm = new NmAnalysisService(new PeakCan.Host.App.Services.Trace.SessionSourcesAdapter(registry, session), dbc);
        var ctx = new TraceChatToolContext(session, registry, dbc, nm);
        return new AiConversationViewModel(ctx, ctx, NullLogger<AiConversationViewModel>.Instance);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("找不到 PeakCan.Host.slnx");
    }
}
