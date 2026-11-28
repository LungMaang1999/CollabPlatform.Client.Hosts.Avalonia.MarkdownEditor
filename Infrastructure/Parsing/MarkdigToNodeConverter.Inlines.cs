using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Application.Abstractions.Diagnostics;
using System.Globalization;
using System.Net;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax.Factories;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.SyntaxTakeover;
using System.Text;
using System.Text.RegularExpressions;
using Markdig.Extensions.Footnotes;
using Markdig.Extensions.Mathematics;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Extensions.Yaml;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Parsing;

public sealed partial class MarkdigToNodeConverter
{
    private void ProcessInlines(
        ContainerInline? container,
        MarkdownNode parentNode,
        ICollection<DiagnosticMessage> diagnostics)
    {
        if (container is null)
        {
            return;
        }

        // 行内 HTML 的标签栈：放行的标签开一个 HtmlInline 容器节点，后续行内内容挂到容器里；
        // 栈在块（更准确地说是本次容器遍历）结束时自动闭合，不允许跨块闭合。
        var activeParent = parentNode;
        var openTags = new List<OpenInlineHtmlTag>();
        var stripTags = new List<string>();
        var depthReported = false;

        foreach (var inline in container)
        {
            var range = BlockRangeProjector.Get(inline);

            // strip 期间整段内容（含嵌套标签与文字）都不产生节点，只数同名标签的层数。
            if (stripTags.Count > 0)
            {
                if (inline is HtmlInline stripped
                    && InlineHtmlTagParser.TryParse(
                        stripped.Tag,
                        _inlineHtml?.MaxTagNameLength ?? InlineHtmlDefinition.DefaultMaxTagNameLength,
                        out var strippedToken))
                {
                    ConsumeStripToken(strippedToken, stripTags);
                }

                continue;
            }

            switch (inline)
            {
                case LiteralInline literal:
                    activeParent.AddChild(
                        _nodeFactory.Create(
                            NodeType.Text,
                            NodeCategory.Inline,
                            text: literal.Content.ToString(),
                            range: range));
                    break;

                case TaskList:
                    break;

                case EmphasisInline emphasis:
                    {
                        // EmphasisExtras 行内扩展（与 MarkdownParser.UseEmphasisExtras 对应）：
                        //   ~text~  下标 <sub>，~~text~~ 删除线 <del>
                        //   ^text^  上标 <sup>，==text== 标记 <mark>，++text++ 插入 <ins>
                        var inlineType = emphasis.DelimiterChar switch
                        {
                            '~' when emphasis.DelimiterCount >= 2 => NodeType.Delete,
                            '~' => NodeType.Subscript,
                            '^' => NodeType.Superscript,
                            '=' => NodeType.Marked,
                            '+' => NodeType.Inserted,
                            '*' or '_' when emphasis.DelimiterCount >= 2 => NodeType.Strong,
                            '*' or '_' => NodeType.Emphasis,
                            _ => NodeType.Emphasis
                        };

                        var inlineNode = _nodeFactory.Create(
                            inlineType,
                            NodeCategory.Inline,
                            range: range);

                        ProcessInlines(emphasis, inlineNode, diagnostics);
                        activeParent.AddChild(inlineNode);
                        break;
                    }

                case SpoilerInline spoiler:
                    {
                        var spoilerNode = _nodeFactory.Create(
                            NodeType.Spoiler,
                            NodeCategory.Inline,
                            range: range);
                        ProcessInlines(spoiler, spoilerNode, diagnostics);
                        activeParent.AddChild(spoilerNode);
                        break;
                    }

                case CodeInline code:
                    if (ColorValueParser.TryParseDeclaration(code.Content, out var colorValue, out var colorName))
                    {
                        var chipNode = _nodeFactory.Create(
                            NodeType.ColorChip,
                            NodeCategory.Inline,
                            text: colorName,
                            range: range);
                        chipNode.SetDerivedAttribute("color-value", colorValue);
                        if (!string.IsNullOrEmpty(colorName))
                        {
                            chipNode.SetDerivedAttribute("color-name", colorName);
                        }

                        activeParent.AddChild(chipNode);
                        break;
                    }

                    activeParent.AddChild(
                        _nodeFactory.Create(
                            NodeType.InlineCode,
                            NodeCategory.Inline,
                            text: code.Content,
                            range: range));
                    break;

                case MathInline mathInline:
                    activeParent.AddChild(
                        _nodeFactory.Create(
                            NodeType.MathInline,
                            NodeCategory.Inline,
                            text: mathInline.Content.ToString(),
                            range: range));
                    break;

                case AutolinkInline autoLink:
                    AddAutoLinkNode(
                        autoLink.Url ?? string.Empty,
                        range,
                        activeParent);
                    break;

                case LinkInline link:
                    {
                        var url = (link.Url ?? string.Empty).Trim();

                        if (link.IsAutoLink)
                        {
                            AddAutoLinkNode(
                                url,
                                range,
                                activeParent);
                            break;
                        }

                        var linkType = link.IsImage
                            ? NodeType.Image
                            : NodeType.Link;

                        var linkNode = _nodeFactory.Create(
                            linkType,
                            NodeCategory.Inline,
                            range: range);

                        if (link.IsImage)
                        {
                            linkNode.SetDerivedAttribute("src", url);
                            linkNode.SetDerivedAttribute("url", url);

                            ProcessInlines(
                                link,
                                linkNode,
                                diagnostics);
                        }
                        else
                        {
                            linkNode.SetDerivedAttribute("href", url);
                            linkNode.SetDerivedAttribute("url", url);

                            ProcessInlines(
                                link,
                                linkNode,
                                diagnostics);

                            linkNode.Text = GetInlineText(linkNode);

                            if (string.IsNullOrEmpty(linkNode.Text))
                            {
                                linkNode.Text = url;
                            }
                        }

                        activeParent.AddChild(linkNode);
                        break;
                    }

                case LineBreakInline:
                    activeParent.AddChild(
                        _nodeFactory.Create(
                            NodeType.LineBreak,
                            NodeCategory.Inline,
                            range: range));
                    break;

                case FootnoteLink footnoteLink:
                    // Markdig 会在脚注内容尾部自带返回链接（IsBackLink），
                    // 锚点规则与本系统不一致；统一跳过，由脚注渲染按
                    // backrefs 逐处追加，保证每处引用都有正确返回入口。
                    if (footnoteLink.IsBackLink)
                    {
                        break;
                    }

                    {
                        var linkNode = _nodeFactory.Create(
                            NodeType.FootnoteLink,
                            NodeCategory.Inline,
                            range: range);

                        // 显示文本用脚注的原始标签；同一脚注的多次引用各自
                        // 带唯一锚点（第 2 处起加序号后缀），href 指向同一脚注。
                        var footnote = footnoteLink.Footnote;
                        var label = ExtractFootnoteLabel(footnote.Label);
                        var slug = BuildFootnoteSlug(label, footnote.Order);

                        linkNode.SetDerivedAttribute("href", "#fn-" + slug);
                        linkNode.SetDerivedAttribute("slug", slug);
                        linkNode.Text = label;

                        activeParent.AddChild(linkNode);
                        break;
                    }

                case HtmlInline htmlInline:
                    HandleInlineHtml(
                        htmlInline.Tag,
                        parentNode,
                        ref activeParent,
                        openTags,
                        stripTags,
                        diagnostics,
                        range,
                        ref depthReported,
                        _inlineHtml,
                        InlineScope,
                        InlineSectionName);
                    break;

                default:
                    if (inline is ContainerInline childContainer)
                    {
                        ProcessInlines(childContainer, activeParent, diagnostics);
                    }
                    else
                    {
                        diagnostics.Add(new DiagnosticMessage
                        {
                            Severity = DiagnosticSeverity.Warning,
                            Code = "UNSUPPORTED_INLINE_TYPE",
                            Message = $"Unsupported inline element: {inline.GetType().Name}",
                            Range = range
                        });
                    }
                    break;
            }
        }

        CloseUnclosedInlineHtml(openTags, diagnostics, InlineScope);

        // Markdig 会把 [^1,2] 里的 '^' 当成上标分隔符切成多个文字片段，
        // 必须在行内序列回落成节点后再合并识别，否则单看一个片段永远匹配不到。
        NormalizeFootnoteReferences(parentNode);
    }

    private static bool TryGetTaskState(
        ListItemBlock listItem,
        out bool isChecked)
    {
        isChecked = false;

        foreach (var block in listItem)
        {
            if (block is not ParagraphBlock paragraph || paragraph.Inline is null)
            {
                continue;
            }

            foreach (var inline in paragraph.Inline)
            {
                if (inline is TaskList taskList)
                {
                    isChecked = taskList.Checked;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool LooksLikeEmail(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var at = value.LastIndexOf('@');
        return at > 0
            && at < value.Length - 1
            && value.IndexOf(' ') < 0
            && value.IndexOf('/') < 0
            && value[(at + 1)..].Contains('.');
    }

    private void AddAutoLinkNode(
        string rawUrl,
        SourceRange range,
        MarkdownNode parentNode)
    {
        var normalizedUrl = (rawUrl ?? string.Empty).Trim();
        var hrefValue = normalizedUrl;
        var displayValue = normalizedUrl;

        if (normalizedUrl.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            displayValue = normalizedUrl["mailto:".Length..];
        }
        else if (LooksLikeEmail(normalizedUrl))
        {
            hrefValue = $"mailto:{normalizedUrl}";
            displayValue = normalizedUrl;
        }

        var autoLinkNode = _nodeFactory.Create(
            NodeType.Link,
            NodeCategory.Inline,
            range: range);

        autoLinkNode.SetDerivedAttribute("href", hrefValue);
        autoLinkNode.SetDerivedAttribute("url", hrefValue);
        autoLinkNode.Text = displayValue;

        parentNode.AddChild(autoLinkNode);
    }

    private static string GetInlineText(MarkdownNode node) =>
        node.Type == NodeType.Text || !string.IsNullOrEmpty(node.Text)
            ? node.Text
            : BuildInlineText(node.Children);

    private static string BuildInlineText(IList<MarkdownNode> roots)
    {
        if (roots.Count == 0)
            return string.Empty;

        var stack = new List<MarkdownNode>(roots.Count);
        for (int i = roots.Count - 1; i >= 0; i--)
            stack.Add(roots[i]);

        var builder = new StringBuilder();
        while (stack.Count > 0)
        {
            int lastIndex = stack.Count - 1;
            var current = stack[lastIndex];
            stack.RemoveAt(lastIndex);

            if (current.Type == NodeType.Text || !string.IsNullOrEmpty(current.Text))
            {
                builder.Append(current.Text);
                continue;
            }

            for (int i = current.Children.Count - 1; i >= 0; i--)
                stack.Add(current.Children[i]);
        }

        return builder.ToString();
    }

}
