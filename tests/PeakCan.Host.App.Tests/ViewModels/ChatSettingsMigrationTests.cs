using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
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
/// 这里直接从 XAML 读绑定路径，反射检查 VM 上是否存在——把「XAML 与 VM 的契约」
/// 变成可执行断言。新增绑定但忘了加属性时，这条会红。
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

    [Fact]
    public void Every_Binding_Path_In_The_Xaml_Resolves_On_One_Of_The_Two_View_Models()
    {
        // 双向守卫：不只查「VM 有没有多余属性」，也查「XAML 有没有绑到不存在的东西」。
        // 后者是真正的运行时故障，而前者只是冗余。
        // XAML 有四个 DataContext 层级：面板（AI VM）、消息气泡（ChatMessageViewModel）、
        // 气泡里的工具调用项（ToolCallEntry）、设置面板的已保存 Key 项（SavedKeyInfo）。
        // 四层都要能解析，缺任一层同样是静默失败。
        var knownTypes = new[]
        {
            typeof(AiConversationViewModel),
            typeof(ChatMessageViewModel),
            typeof(ToolCallEntry),
            typeof(SavedKeyInfo),
        };
        var paths = ReadBindingPaths();

        var unresolved = paths
            .Where(p => !p.Contains('.') && !p.Contains('['))
            .Where(p => knownTypes.All(t =>
                t.GetProperty(p, BindingFlags.Public | BindingFlags.Instance) is null))
            .ToList();

        unresolved.Should().BeEmpty(
            "XAML 里绑了 VM 上不存在的路径就是静默失败；未解析项：{0}",
            string.Join(", ", unresolved));
    }

    [Fact]
    public void RelativeSource_Commands_Also_Resolve()
    {
        // {Binding DataContext.XxxCommand, RelativeSource=...} 这种写法用普通正则
        // 容易漏掉——它们恰好就是设置面板的「切换 Key / 删除 Key」两个按钮。
        var type = typeof(AiConversationViewModel);
        var commandPaths = ReadBindingPaths()
            .Where(p => p.StartsWith("DataContext.", StringComparison.Ordinal))
            .Select(p => p["DataContext.".Length..])
            .ToList();

        commandPaths.Should().NotBeEmpty("设置面板有 RelativeSource 绑定，提取失败说明解析逻辑坏了");
        // FluentAssertions 的谓词是表达式树，不能用 is 模式匹配。
        commandPaths.Should().OnlyContain(p =>
            type.GetProperty(p, BindingFlags.Public | BindingFlags.Instance) != null);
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

    private static List<string> ReadBindingPaths()
    {
        var xamlPath = Path.Combine(FindRepoRoot(),
            "src", "PeakCan.Host.App", "Views", "TraceViewerViewChatPanel.xaml");
        var doc = XDocument.Load(xamlPath);

        var raw = doc.Descendants()
            .Select(e => (string?)e.Attribute("Text"))
            .Concat(doc.Descendants().Select(e => (string?)e.Attribute("Content")))
            .Concat(doc.Descendants().Select(e => (string?)e.Attribute("Command")))
            .Concat(doc.Descendants().Select(e => (string?)e.Attribute("ItemsSource")))
            .Concat(doc.Descendants().Select(e => (string?)e.Attribute("Visibility")))
            .OfType<string>()
            .Where(v => v.Contains("{Binding", StringComparison.Ordinal))
            .ToList();

        return raw.SelectMany(ExtractPaths).Distinct().ToList();
    }

    private static IEnumerable<string> ExtractPaths(string bindingExpression)
    {
        // {Binding Path=ChatInput, Mode=...} 与 {Binding ChatInput} 两种写法。
        var start = bindingExpression.IndexOf("{Binding", StringComparison.Ordinal) + "{Binding".Length;
        var end = bindingExpression.IndexOf('}', start);
        var inner = end < 0 ? bindingExpression[start..] : bindingExpression[start..end];

        var first = inner.Split(',')[0].Trim();
        if (first.StartsWith("Path=", StringComparison.Ordinal))
            first = first["Path=".Length..].Trim();

        if (first.Length > 0)
            yield return first;
    }

    private static AiConversationViewModel BuildVm()
    {
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(Array.Empty<TraceSource>());
        var dbc = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
        var nm = new NmAnalysisService(registry, session, dbc);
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
