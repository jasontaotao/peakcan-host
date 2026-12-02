using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Views.Controls;

/// <summary>
/// 把 AI 回答里的 <c>[[evidence:ev_xxxxxxxxxxxx]]</c> 标记渲染成可点击的
/// <see cref="Hyperlink"/>（4e-3 子 spec §6.1）。
/// <para>
/// 普通段落保留为 <see cref="Run"/>；点击链接执行
/// <see cref="AiConversationViewModel.OpenEvidenceCommand"/>，由 resolver 决定
/// 落到哪个源视图。
/// </para>
/// <para>
/// <b>流式期间不解析</b>：每个 token 都重建 Inlines 是 O(n²) 且会造成布局抖动。
/// 流式时只维护一个 <see cref="Run"/>；<see cref="IsStreaming"/> 由 true 变 false
/// 时一次性解析成最终内容。
/// </para>
/// <para>
/// 为什么用独立 DP <see cref="Content"/>：<c>TextBlock.Text</c> 已被基类占用，
/// 复用会与 Inlines 的渲染路径互相覆盖。独立 DP 与消息 VM 的属性同名，XAML 可读性最好。
/// </para>
/// </summary>
public sealed class EvidenceTextBlock : TextBlock
{
    /// <summary>证据标记：ID 形如 <c>ev_</c> + 12 位小写十六进制。</summary>
    private static readonly Regex EvidencePattern =
        new(@"\[\[evidence:(ev_[0-9a-f]{12})\]\]", RegexOptions.Compiled);

    /// <summary>原始消息文本（绑定 ChatMessageViewModel.Content）。</summary>
    public static readonly DependencyProperty ContentProperty = DependencyProperty.Register(
        nameof(Content), typeof(string), typeof(EvidenceTextBlock),
        new PropertyMetadata("", OnRebuildRequested));

    /// <summary>快照查找与摘要（绑定 AiConversationViewModel）。</summary>
    public static readonly DependencyProperty EvidenceProviderProperty = DependencyProperty.Register(
        nameof(EvidenceProvider), typeof(AiConversationViewModel), typeof(EvidenceTextBlock),
        new PropertyMetadata(null, OnRebuildRequested));

    /// <summary>点击链接的命令（绑定 AiConversationViewModel.OpenEvidenceCommand）。</summary>
    public static readonly DependencyProperty OpenCommandProperty = DependencyProperty.Register(
        nameof(OpenCommand), typeof(ICommand), typeof(EvidenceTextBlock),
        new PropertyMetadata(null, OnRebuildRequested));

    /// <summary>是否正在流式生成。流式期间不解析，结束后一次性重建。</summary>
    public static readonly DependencyProperty IsStreamingProperty = DependencyProperty.Register(
        nameof(IsStreaming), typeof(bool), typeof(EvidenceTextBlock),
        new PropertyMetadata(false, OnRebuildRequested));

    /// <summary>原始消息文本。</summary>
    public string Content
    {
        get => (string)GetValue(ContentProperty);
        set => SetValue(ContentProperty, value);
    }

    /// <summary>快照查找与摘要的提供者。</summary>
    public AiConversationViewModel? EvidenceProvider
    {
        get => (AiConversationViewModel?)GetValue(EvidenceProviderProperty);
        set => SetValue(EvidenceProviderProperty, value);
    }

    /// <summary>点击链接时执行的命令；参数是证据 ID。</summary>
    public ICommand? OpenCommand
    {
        get => (ICommand?)GetValue(OpenCommandProperty);
        set => SetValue(OpenCommandProperty, value);
    }

    /// <summary>是否正在流式生成。</summary>
    public bool IsStreaming
    {
        get => (bool)GetValue(IsStreamingProperty);
        set => SetValue(IsStreamingProperty, value);
    }

    private static void OnRebuildRequested(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((EvidenceTextBlock)d).Rebuild();

    private void Rebuild()
    {
        var text = Content ?? "";

        // 流式期间只维护一个 Run：更新文本即可，不解析、不重建整棵 Inlines。
        if (IsStreaming)
        {
            if (Inlines.Count == 1 && Inlines.FirstInline is Run existing)
            {
                if (!string.Equals(existing.Text, text, StringComparison.Ordinal))
                    existing.Text = text;
            }
            else
            {
                Inlines.Clear();
                Inlines.Add(new Run(text));
            }
            return;
        }

        Inlines.Clear();
        if (EvidenceProvider is not { } provider)
        {
            // 没有快照提供者（设计器/未接线）：标记按原文显示，至少不是空白。
            if (text.Length > 0) Inlines.Add(new Run(text));
            return;
        }

        int position = 0;
        foreach (Match match in EvidencePattern.Matches(text))
        {
            if (match.Index > position)
                Inlines.Add(new Run(text[position..match.Index]));

            var id = match.Groups[1].Value;
            var link = new Hyperlink(new Run(provider.DescribeEvidence(id)))
            {
                ToolTip = "点击定位到该证据的来源视图",
            };
            link.Click += (_, _) => OpenCommand?.Execute(id);
            Inlines.Add(link);

            position = match.Index + match.Length;
        }

        if (position < text.Length)
            Inlines.Add(new Run(text[position..]));
    }
}
