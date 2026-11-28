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
    private static string ExtractFootnoteLabel(string? markdigLabel)
    {
        var label = (markdigLabel ?? string.Empty).Trim();
        if (label.Length > 0 && label[0] == '^')
        {
            label = label[1..];
        }

        return label.Length > 0 ? label : "note";
    }

    // [^1,2] / [^1][^2] 经预处理器遮蔽成占位符后按这里还原；
    // 转义写法 \[\^ 也被换成占位符，命中后还原成字面量 "["，不生成引用。
    private static readonly Regex FootnoteSegmentPattern = new(
        "(?<escape>\uE004\uE005)|\\[\\^(?<label>[^\\[\\]\\r\\n]+)\\]",
        RegexOptions.Compiled);

    private void CollectFootnoteDefinitions(ContainerBlock container)
    {
        _footnotesByLabel.Clear();
        Walk(container);

        void Walk(ContainerBlock current)
        {
            foreach (var block in current)
            {
                if (block is FootnoteGroup group)
                {
                    foreach (var item in group)
                    {
                        if (item is Footnote footnote)
                        {
                            _footnotesByLabel[ExtractFootnoteLabel(footnote.Label)] = footnote;
                        }
                    }

                    // 脚注区内部是脚注正文，不再当作容器继续找脚注定义。
                    continue;
                }

                if (block is ContainerBlock nested)
                {
                    Walk(nested);
                }
            }
        }
    }

    /// <summary>
    /// 合并相邻文字节点后识别脚注引用：Markdig 只认单个已定义标签，
    /// 逗号写法 <c>[^1,2]</c> 会按 '^' 切成多段文字；这里合并回原样再拆分。
    /// </summary>
    private void NormalizeFootnoteReferences(MarkdownNode parent)
    {
        var index = 0;
        while (index < parent.Children.Count)
        {
            if (parent.Children[index].Type != NodeType.Text)
            {
                index++;
                continue;
            }

            var end = index;
            var text = new StringBuilder();
            while (end < parent.Children.Count && parent.Children[end].Type == NodeType.Text)
            {
                text.Append(parent.Children[end].Text);
                end++;
            }

            var merged = text.ToString();
            if (!NeedsFootnoteNormalization(merged))
            {
                index = end;
                continue;
            }

            var firstRange = parent.Children[index].Range;
            var lastRange = parent.Children[end - 1].Range;
            var range = firstRange with
            {
                Length = Math.Max(0, lastRange.EndOffset - firstRange.StartOffset),
                EndLine = lastRange.EndLine,
                EndColumn = lastRange.EndColumn
            };

            var replacement = new List<MarkdownNode>();
            BuildFootnoteSegment(merged, range, replacement);

            for (var k = end - 1; k >= index; k--)
            {
                parent.RemoveChild(parent.Children[k]);
            }

            for (var k = 0; k < replacement.Count; k++)
            {
                parent.InsertChild(index + k, replacement[k]);
            }

            index += replacement.Count;
        }
    }

    private static bool NeedsFootnoteNormalization(string text) =>
        text.Contains("[^", StringComparison.Ordinal)
        || text.Contains(FootnoteReferencePreprocessor.OpenMarker)
        || text.Contains(FootnoteReferencePreprocessor.EscapedBackslashMarker)
        || text.Contains(FootnoteReferencePreprocessor.HiddenMarker);

    private void BuildFootnoteSegment(string text, SourceRange range, List<MarkdownNode> output)
    {
        // 占位符还原成原始定界符；转义占位符保留到匹配阶段输出字面量。
        var normalized = text
            .Replace(
                string.Concat(
                    FootnoteReferencePreprocessor.OpenMarker,
                    FootnoteReferencePreprocessor.CaretMarker),
                "[^",
                StringComparison.Ordinal)
            .Replace(
                FootnoteReferencePreprocessor.CloseMarker.ToString(),
                "]",
                StringComparison.Ordinal);

        var index = 0;
        foreach (Match match in FootnoteSegmentPattern.Matches(normalized))
        {
            AppendText(normalized[index..match.Index]);

            if (match.Groups["escape"].Success)
            {
                // \[^x] 是转义写法：只还原方括号，后面 ^x] 原样当文字。
                AppendText("[");
                index = match.Index + match.Length;
                continue;
            }

            foreach (var rawLabel in match.Groups["label"].Value.Split(','))
            {
                var label = rawLabel.Trim();
                if (label.Length == 0)
                {
                    continue;
                }

                if (_footnotesByLabel.TryGetValue(label, out var footnote))
                {
                    // 显示文本统一取定义块的原始标签，大小写与书写不一致时以定义为准。
                    var display = ExtractFootnoteLabel(footnote.Label);
                    var slug = BuildFootnoteSlug(display, footnote.Order);
                    var linkNode = _nodeFactory.Create(
                        NodeType.FootnoteLink,
                        NodeCategory.Inline,
                        range: range);

                    linkNode.SetDerivedAttribute("href", "#fn-" + slug);
                    linkNode.SetDerivedAttribute("slug", slug);
                    linkNode.Text = display;
                    output.Add(linkNode);
                }
                else
                {
                    // 定义不存在：不露出 [^x] 原样，退成普通上标文字（不可点击）。
                    var fallback = _nodeFactory.Create(
                        NodeType.Superscript,
                        NodeCategory.Inline,
                        range: range);
                    fallback.AddChild(
                        _nodeFactory.Create(
                            NodeType.Text,
                            NodeCategory.Inline,
                            text: label,
                            range: range));
                    output.Add(fallback);
                }
            }

            index = match.Index + match.Length;
        }

        AppendText(normalized[index..]);

        void AppendText(string segment)
        {
            if (segment.Length == 0)
            {
                return;
            }

            output.Add(
                _nodeFactory.Create(
                    NodeType.Text,
                    NodeCategory.Inline,
                    text: segment,
                    range: range));
        }
    }

    // 统一给所有正文脚注引用编号（含逗号展开出来的引用），并把每处锚点写回
    // 对应脚注条目的 backrefs；按文档顺序编号，返回链接与正文顺序一致。
    private static void AssignFootnoteAnchors(List<MarkdownNode> nodes)
    {
        var anchorsBySlug = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        var footnotes = new List<(MarkdownNode Node, string Slug)>();

        Walk(nodes);

        foreach (var (node, slug) in footnotes)
        {
            node.SetDerivedAttribute(
                "backrefs",
                anchorsBySlug.TryGetValue(slug, out var anchors) ? string.Join(',', anchors) : string.Empty);
        }

        void Walk(IEnumerable<MarkdownNode> children)
        {
            foreach (var node in children)
            {
                if (node.Type == NodeType.FootnoteLink
                    && node.Attributes.TryGetValue("slug", out var slug))
                {
                    occurrences.TryGetValue(slug, out var occurrence);
                    occurrences[slug] = occurrence + 1;

                    var anchor = BuildFootnoteRefAnchor(slug, occurrence);
                    node.SetDerivedAttribute("id", anchor);
                    node.SetDerivedAttribute("anchor", anchor);

                    if (!anchorsBySlug.TryGetValue(slug, out var anchors))
                    {
                        anchors = new List<string>();
                        anchorsBySlug[slug] = anchors;
                    }

                    anchors.Add(anchor);
                }
                else if (node.Type == NodeType.Footnote
                    && node.Attributes.TryGetValue("slug", out var footnoteSlug))
                {
                    footnotes.Add((node, footnoteSlug));
                }

                Walk(node.Children);
            }
        }
    }

    // 锚点 slug：Unicode 单词字符（含数字、CJK）与 '-' 保留，其余字符统一
    // 替换为 '-'；发生过替换时追加脚注 Order 后缀以防不同标签撞 slug。
    // 纯单词标签（绝大多数场景）无损直用。
    private static string BuildFootnoteSlug(string label, int order)    {
        var slug = new StringBuilder(label.Length);
        var replaced = false;
        foreach (var ch in label)
        {
            if (IsSlugChar(ch))
            {
                slug.Append(ch);
            }
            else
            {
                slug.Append('-');
                replaced = true;
            }
        }

        if (!replaced)
        {
            return slug.ToString();
        }

        slug.Append("-o").Append(order);
        return slug.ToString();
    }

    private static bool IsSlugChar(char ch)
    {
        if (ch == '-')
        {
            return true;
        }

        var category = char.GetUnicodeCategory(ch);
        return category
            is UnicodeCategory.UppercaseLetter
            or UnicodeCategory.LowercaseLetter
            or UnicodeCategory.TitlecaseLetter
            or UnicodeCategory.OtherLetter
            or UnicodeCategory.DecimalDigitNumber
            or UnicodeCategory.ConnectorPunctuation;
    }

    // 正文引用锚点：第 1 处 fnref-{slug}，第 2 处起 fnref-{slug}-{n+1}，
    // 保证同一脚注多处引用时 HTML id 唯一、脚注返回链接各自可寻址。
    private static string BuildFootnoteRefAnchor(string slug, int occurrence) =>
        occurrence == 0 ? "fnref-" + slug : "fnref-" + slug + "-" + (occurrence + 1);
}
