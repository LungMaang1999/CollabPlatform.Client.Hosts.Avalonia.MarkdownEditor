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
    /// <summary>行内 HTML 放行标签的栈条目：标签名与它对应的容器节点。</summary>
    private sealed record OpenInlineHtmlTag(string Name, MarkdownNode Node);

    internal const string InlineScope = "行内";
    internal const string BlockScope = "块级";
    internal const string InlineSectionName = "inline-html";
    internal const string BlockSectionName = "block-html";

    /// <summary>
    /// 行内/块级 HTML 标签的统一入口：白名单未声明时保持翻案前行为（丢弃标签、保留文字、
    /// 一条 <c>UNSUPPORTED_INLINE_TYPE</c> 警告）；声明后按声明与机制地板的交集处置。
    /// <paramref name="scope"/> 只影响诊断文案，判定完全由 <paramref name="policy"/> 决定。
    /// </summary>
    private void HandleInlineHtml(
        string? rawTag,
        MarkdownNode rootParent,
        ref MarkdownNode activeParent,
        List<OpenInlineHtmlTag> openTags,
        List<string> stripTags,
        ICollection<DiagnosticMessage> diagnostics,
        SourceRange range,
        ref bool depthReported,
        InlineHtmlPolicy? policy,
        string scope,
        string sectionName)
    {
        if (policy is null)
        {
            diagnostics.Add(new DiagnosticMessage
            {
                Severity = DiagnosticSeverity.Warning,
                Code = "UNSUPPORTED_INLINE_TYPE",
                Message = "Unsupported inline element: HtmlInline",
                Range = range
            });
            return;
        }

        // 行内注释整段丢弃（Markdig 把整个 `<!-- ... -->` 作为一个 HtmlInline）。
        // 不能走标签解析：注释体里的 `**`、`<` 等都不应参与渲染。
        var trimmedTag = rawTag?.Trim();
        if (trimmedTag is not null
            && trimmedTag.StartsWith("<!--", StringComparison.Ordinal)
            && trimmedTag.EndsWith("-->", StringComparison.Ordinal))
        {
            return;
        }

        // 注释、声明、处理指令与无法解析的 token：不是元素标签，按未声明处置且不发射内容。
        if (!InlineHtmlTagParser.TryParse(rawTag, policy.MaxTagNameLength, out var token))
        {
            return;
        }

        if (token.IsClosing)
        {
            for (var index = openTags.Count - 1; index >= 0; index--)
            {
                if (!string.Equals(openTags[index].Name, token.Name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                while (openTags.Count > index)
                {
                    CloseOpenInlineHtml(openTags);
                }

                activeParent = openTags.Count > 0 ? openTags[^1].Node : rootParent;
                return;
            }

            return; // 孤立闭合标签：丢弃
        }

        var tag = policy.FindTag(token.Name);
        switch (policy.ResolveDisposition(tag, token.Name))
        {
            case InlineHtmlDisposition.Strip:
                if (!token.IsSelfClosing)
                {
                    stripTags.Add(token.Name);
                }

                return;

            case InlineHtmlDisposition.Unwrap:
                if (tag is null)
                {
                    diagnostics.Add(new DiagnosticMessage
                    {
                        Severity = DiagnosticSeverity.Warning,
                        Code = "INLINE_HTML_TAG_UNKNOWN",
                        Message = $"{scope} HTML 标签 <{token.Name}> 未在 {sectionName} 声明中列出，已丢弃标签、保留内容。",
                        Range = range
                    });
                }

                return;
        }

        if (openTags.Count >= policy.MaxDepth)
        {
            if (!depthReported)
            {
                depthReported = true;
                diagnostics.Add(new DiagnosticMessage
                {
                    Severity = DiagnosticSeverity.Warning,
                    Code = "INLINE_HTML_DEPTH_EXCEEDED",
                    Message = $"{scope} HTML 嵌套超过上限 {policy.MaxDepth} 层，超出部分已丢弃标签、保留内容。",
                    Range = range
                });
            }

            return;
        }

        var htmlNode = _nodeFactory.Create(NodeType.HtmlInline, NodeCategory.Inline, range: range);
        htmlNode.RawMarkdown = rawTag?.Trim() ?? string.Empty;
        htmlNode.SetDerivedAttribute("html-tag", tag!.Name.ToLowerInvariant());

        ApplyInlineHtmlAttributes(htmlNode, tag, token, diagnostics, range, policy, scope);

        activeParent.AddChild(htmlNode);

        // 空元素与自闭合标签：不压栈、不接子节点。
        if (tag.IsVoid || token.IsSelfClosing)
        {
            htmlNode.SetDerivedAttribute("html-void", "1");
            return;
        }

        openTags.Add(new OpenInlineHtmlTag(token.Name, htmlNode));
        activeParent = htmlNode;
    }

    /// <summary>按声明与机制地板的交集把属性写到节点上；被拒的属性只留诊断，不发射。</summary>
    private void ApplyInlineHtmlAttributes(
        MarkdownNode node,
        InlineHtmlTagDefinition tag,
        InlineHtmlTagToken token,
        ICollection<DiagnosticMessage> diagnostics,
        SourceRange range,
        InlineHtmlPolicy? policy,
        string scope)
    {
        if (policy is null)
        {
            return;
        }

        var kept = 0;
        var hasAbsoluteHttp = false;
        foreach (var attribute in token.Attributes)
        {
            if (kept >= policy.MaxAttributes)
            {
                break; // 超出上限：可预测降级，丢弃剩余属性
            }

            var name = attribute.Name.ToLowerInvariant();
            switch (policy.ResolveAttribute(tag, attribute, out var value))
            {
                case InlineHtmlAttributeVerdict.Accepted:
                    node.SetDerivedAttribute(name, value);
                    kept++;

                    var declaration = tag.FindAttribute(name);
                    if (declaration is not null
                        && declaration.IsUrl
                        && InlineHtmlPolicy.IsAbsoluteHttpUrl(value))
                    {
                        hasAbsoluteHttp = true;
                    }

                    break;

                case InlineHtmlAttributeVerdict.ProtocolRejected:
                    diagnostics.Add(new DiagnosticMessage
                    {
                        Severity = DiagnosticSeverity.Warning,
                        Code = "INLINE_HTML_PROTOCOL_REJECTED",
                        Message = $"{scope} HTML 标签 <{tag.Name}> 的属性 {name} 链接协议被拒绝（原值：{TruncateForDiagnostic(attribute.Value)}）。",
                        Range = range
                    });
                    break;

                case InlineHtmlAttributeVerdict.StyleRejected:
                    diagnostics.Add(new DiagnosticMessage
                    {
                        Severity = DiagnosticSeverity.Warning,
                        Code = "HTML_STYLE_DECLARATION_DROPPED",
                        Message = $"{scope} HTML 标签 <{tag.Name}> 的 style 没有任何声明落在布局子集内，已丢弃该属性（原值：{TruncateForDiagnostic(attribute.Value)}）。",
                        Range = range
                    });
                    break;

                default:
                    diagnostics.Add(new DiagnosticMessage
                    {
                        Severity = DiagnosticSeverity.Warning,
                        Code = "INLINE_HTML_ATTRIBUTE_DROPPED",
                        Message = $"{scope} HTML 标签 <{tag.Name}> 的属性 {name} 未获放行，已丢弃。",
                        Range = range
                    });
                    break;
            }
        }

        // 机制层常量：值来自定义、条件是数据声明的 when。
        // 这里不做字符串拼接，也不给作者留实例入口——常量属性的 ResolveAttribute 永远返回 Dropped。
        foreach (var declaration in tag.Attributes)
        {
            if (!declaration.IsConstant)
            {
                continue;
            }

            // 条件来自数据（when），但 target/rel 这两个机制保留名由机制层强制要求
            // 绝对 http/https：数据漏写 when 也不能让它们出现在相对/mailto/tel 链接上。
            var requiresAbsoluteHttp = string.Equals(
                    declaration.ConstantWhen,
                    InlineHtmlAttributeDefinition.AbsoluteHttpCondition,
                    StringComparison.Ordinal)
                || InlineHtmlRules.IsMechanismConstantAttribute(declaration.Name);

            if (requiresAbsoluteHttp && !hasAbsoluteHttp)
            {
                continue;
            }

            if (node.Attributes.ContainsKey(declaration.Name))
            {
                continue;
            }

            node.SetDerivedAttribute(declaration.Name, declaration.Constant!);
        }
    }

    /// <summary>strip 期间只数同名标签的层数：同名开标签入栈、同名闭标签出栈。</summary>
    private static void ConsumeStripToken(InlineHtmlTagToken token, List<string> stripTags)
    {
        if (stripTags.Count == 0
            || !string.Equals(stripTags[^1], token.Name, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (token.IsClosing)
        {
            stripTags.RemoveAt(stripTags.Count - 1);
        }
        else if (!token.IsSelfClosing)
        {
            stripTags.Add(token.Name);
        }
    }

    private static void CloseOpenInlineHtml(List<OpenInlineHtmlTag> openTags)
    {
        var last = openTags[^1];
        openTags.RemoveAt(openTags.Count - 1);
        last.Node.Text = GetInlineText(last.Node);
    }

    /// <summary>块结束时仍在栈上的标签自动闭合（不跨块），并逐条留诊断。</summary>
    private static void CloseUnclosedInlineHtml(
        List<OpenInlineHtmlTag> openTags,
        ICollection<DiagnosticMessage> diagnostics,
        string scope,
        SourceRange? fallbackRange = null)
    {
        for (var index = openTags.Count - 1; index >= 0; index--)
        {
            var open = openTags[index];
            open.Node.Text = GetInlineText(open.Node);

            diagnostics.Add(new DiagnosticMessage
            {
                Severity = DiagnosticSeverity.Warning,
                Code = "INLINE_HTML_UNCLOSED_TAG",
                Message = $"{scope} HTML 标签 <{open.Name}> 未闭合，已在块结束时自动闭合。",
                Range = fallbackRange ?? open.Node.Range
            });
        }

        openTags.Clear();
    }

    /// <summary>
    /// 块级 HTML 的解析期净化：把 <c>HtmlBlock</c> 原文按与行内同一套标签解析器、
    /// 同一份策略收敛成子树。<b>只认 <c>&lt;block-html&gt;</c> 声明</b>，不与
    /// <c>&lt;inline-html&gt;</c> 取并集；块内 markdown 不解析（CommonMark 语义）。
    /// 未声明 <c>&lt;block-html&gt;</c> 时保持翻案前行为：原文留在 <c>Text</c> 上整段转义。
    /// </summary>
    private void PopulateHtmlBlock(
        MarkdownNode node,
        string htmlText,
        SourceRange blockRange,
        ICollection<DiagnosticMessage> diagnostics)
    {
        var policy = _blockHtml;
        if (policy is null || htmlText.Length == 0)
        {
            return;
        }

        var activeParent = node;
        var openTags = new List<OpenInlineHtmlTag>();
        var stripTags = new List<string>();
        var depthReported = false;
        var text = new StringBuilder();

        var index = 0;
        while (index < htmlText.Length)
        {
            if (htmlText[index] != '<' || !TryReadTagSpan(htmlText, index, out var tagEnd))
            {
                if (stripTags.Count == 0)
                {
                    text.Append(htmlText[index]);
                }

                index++;
                continue;
            }

            AddBlockHtmlText(activeParent, text);

            var rawTag = htmlText[index..tagEnd];
            if (!InlineHtmlTagParser.TryParse(rawTag, policy.MaxTagNameLength, out var token))
            {
                // 注释、声明、处理指令：不是元素标签，整段丢弃。
                index = tagEnd;
                continue;
            }

            if (stripTags.Count > 0)
            {
                ConsumeStripToken(token, stripTags);
                index = tagEnd;
                continue;
            }

            HandleInlineHtml(
                rawTag,
                node,
                ref activeParent,
                openTags,
                stripTags,
                diagnostics,
                blockRange,
                ref depthReported,
                policy,
                BlockScope,
                BlockSectionName);

            index = tagEnd;
        }

        AddBlockHtmlText(activeParent, text);
        CloseUnclosedInlineHtml(openTags, diagnostics, BlockScope, blockRange);
    }

    /// <summary>
    /// 把一段块内文本落成 <c>Text</c> 节点：先做一次实体解码，交给渲染器时再统一转义，
    /// 避免 <c>&amp;amp;</c> 被二次转义。<c>strip</c> 段的文字不会走到这里。
    /// </summary>
    private void AddBlockHtmlText(MarkdownNode parent, StringBuilder text)
    {
        if (text.Length == 0)
        {
            return;
        }

        var value = WebUtility.HtmlDecode(text.ToString());
        text.Clear();

        if (value.Length == 0)
        {
            return;
        }

        parent.AddChild(_nodeFactory.Create(NodeType.Text, NodeCategory.Inline, text: value));
    }

    /// <summary>
    /// 从 <paramref name="start"/> 起读出一个标签跨度（含结尾 <c>&gt;</c>）。
    /// 引号内的 <c>&gt;</c> 不算结束；注释按 <c>--&gt;</c> 收口；
    /// 不是标签起点的 <c>&lt;</c>（如 <c>a &lt; b</c>）返回 <c>false</c>，按普通文字处理。
    /// </summary>
    private static bool TryReadTagSpan(string text, int start, out int end)
    {
        end = start;
        if (start < 0 || start + 1 >= text.Length || text[start] != '<')
        {
            return false;
        }

        var next = text[start + 1];
        if (next is '!' or '?')
        {
            if (text.AsSpan(start).StartsWith("<!--", StringComparison.Ordinal))
            {
                var commentEnd = text.IndexOf("-->", start + 4, StringComparison.Ordinal);
                if (commentEnd < 0)
                {
                    return false;
                }

                end = commentEnd + 3;
                return true;
            }

            var declarationEnd = text.IndexOf('>', start + 2);
            if (declarationEnd < 0)
            {
                return false;
            }

            end = declarationEnd + 1;
            return true;
        }

        var nameIndex = next == '/' ? start + 2 : start + 1;
        if (nameIndex >= text.Length || !IsAsciiLetter(text[nameIndex]))
        {
            return false;
        }

        var quote = '\0';
        for (var index = start + 1; index < text.Length; index++)
        {
            var ch = text[index];
            if (quote != '\0')
            {
                if (ch == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (ch is '"' or '\'')
            {
                quote = ch;
                continue;
            }

            if (ch == '>')
            {
                end = index + 1;
                return true;
            }

            if (ch == '<')
            {
                return false; // 前一个标签没有闭合：把这整段按普通文字处理
            }
        }

        return false;
    }

    private static bool IsAsciiLetter(char ch) => ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z';

    private static string TruncateForDiagnostic(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return value.Length <= 64 ? value : value[..64] + "…";
    }

}
