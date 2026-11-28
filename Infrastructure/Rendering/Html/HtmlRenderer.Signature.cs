using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Application.Abstractions.Diagnostics;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Application.Abstractions.Rendering;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Application.Rendering.Graph;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Documents;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Graph;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Styling;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Exporting.Html;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Parsing;
using ExportingCssStyleBuilder = CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Exporting.Html.CssStyleBuilder;

namespace CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Rendering.Html;

internal sealed partial class HtmlRenderer
{
    /// <summary>
    /// 图标戳：只在 kind 级图标作用域下有意义（纪元不含图标指纹）。
    /// 改动任一图标都会让戳失效，从而重算签名；块是否复用仍由签名逐块决定。
    /// </summary>
    private static string IconStampFor(RenderContext ctx) =>
        ctx.ScopeIconsPerBlock ? ctx.Icons.Fingerprint : string.Empty;

    /// <summary>
    /// 块签名 = 文档级定义/图标指纹 + 块边界之上的祖先定义 + 整块子树
    /// （节点局部样式/类型定义/命名样式/类型/层级/属性/Text/RawMarkdown，递归子孙）
    /// 的 FNV-1a 64 位哈希。任何可见输入变化都会改签名；无关类型的定义变化不会。
    /// </summary>
    private string ComputeBlockSignature(MarkdownNode node, RenderContext ctx)
    {
        var hash = HashString(FnvOffsetBasis, ctx.Epoch.Prefix);

        // 块边界之上的 Document/Section 是透明容器，其类型/命名/局部样式会沿继承链
        // 传进块内，必须折叠进签名；否则祖先定义变化时后代块不会失效。
        for (var ancestor = node.Parent; ancestor is not null; ancestor = ancestor.Parent)
        {
            hash = FoldNodeStyleInputs(hash, ancestor, ctx);
        }

        hash = FoldNodeSignature(hash, node, ctx);

        // 引用派生值也是可见输出的一部分：同 kind 的出现序号由文档顺序决定，
        // 折叠进来后“前面插入同 kind 块”会只让后续引用块换签名，
        // 而改 A 定义不会动 B 的引用值，失效范围仍按 kind 收敛。
        if (NodeStructureUsesRef(node) && CurrentDocumentRefIndex()?.Find(node) is { } refEntry)
        {
            hash = Mix(hash, (ulong)refEntry.Ordinal);
            hash = HashString(hash, refEntry.Slug);
            hash = HashString(hash, refEntry.Backrefs);
        }

        return hash.ToString("x16", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 块（含任意层级子树）是否从整篇文档的标题大纲派生内容。锚点矩阵是内置生成器，
    /// 它在渲染时遍历文档根收集标题，输出不属于自身子树；这类块的失效输入必须
    /// 显式带上大纲戳，不能只由子树签名或节点引用决定。
    /// </summary>
    private static bool SubtreeUsesDocumentOutline(MarkdownNode node)
    {
        if (node.Type == NodeType.AnchorMatrix)
        {
            return true;
        }

        for (var i = 0; i < node.Children.Count; i++)
        {
            if (SubtreeUsesDocumentOutline(node.Children[i]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 整篇标题大纲的规范串：按文档顺序折叠每个标题的层级、slug 与文本。
    /// 一帧内只计算一次；只在大纲派生块出现时才需要。
    /// </summary>
    private string GetOutlineStamp(RenderContext ctx)
    {
        if (ctx.OutlineStamp is not null)
        {
            return ctx.OutlineStamp;
        }

        var root = _activeDocument?.Root;
        if (root is null)
        {
            return ctx.OutlineStamp = string.Empty;
        }

        var builder = new StringBuilder();
        AppendOutlineStamp(root, builder);
        return ctx.OutlineStamp = builder.ToString();
    }

    private static void AppendOutlineStamp(MarkdownNode node, StringBuilder builder)
    {
        for (var i = 0; i < node.Children.Count; i++)
        {
            var child = node.Children[i];
            if (child.Type == NodeType.Heading)
            {
                builder.Append(child.Level ?? 0).Append('\u001f')
                    .Append(GetAttribute(child, "slug") ?? string.Empty).Append('\u001f')
                    .Append((child.Text ?? string.Empty).Trim()).Append('\u001e');
            }

            AppendOutlineStamp(child, builder);
        }
    }

    // 递归折叠整棵子树：未闭合围栏等块节点自身 RawMarkdown 只有开栏行
    // （转换器伪 Range），实际内容在子节点上，不递归会命中陈旧片段。
    private ulong FoldNodeSignature(
        ulong hash,
        MarkdownNode node,
        RenderContext ctx)
    {
        hash = FoldNodeStyleInputs(hash, node, ctx);

        hash = Mix(hash, (ulong)(int)node.Type);
        hash = Mix(hash, (ulong)(node.Level ?? 0));
        hash = Mix(hash, (ulong)(node.IsSynthetic ? 1 : 0));
        hash = HashString(hash, CanonicalNodeText(node));
        hash = HashString(hash, CanonicalRawMarkdown(node));

        if (node.Attributes.Count > 0)
        {
            var sorted = new List<KeyValuePair<string, string>>(node.Attributes);
            sorted.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));

            foreach (var pair in sorted)
            {
                hash = HashString(hash, pair.Key);
                hash = Mix(hash, '=');
                hash = HashString(hash, pair.Value);
                hash = Mix(hash, ';');
            }
        }

        foreach (var child in node.Children)
        {
            hash = FoldNodeSignature(hash, child, ctx);
        }

        return hash;
    }

    /// <summary>
    /// 用户块头文本：<c>node.Text</c> 是开围栏首词及其后的属性原文，
    /// 签名折叠时同样把别名规范成本名，保证同一元素的不同写法产出同一签名。
    /// </summary>
    private string? CanonicalNodeText(MarkdownNode node)
    {
        var text = node.Text;
        if (string.IsNullOrEmpty(text) || !TryGetAliasedDefinition(node, out var definition))
        {
            return text;
        }

        var pos = 0;
        while (pos < text.Length && !char.IsWhiteSpace(text[pos])) pos++;
        if (pos == 0) return text;

        var keyword = text[..pos];
        return string.Equals(keyword, definition.Name, StringComparison.Ordinal)
               || !definition.MatchesKeyword(keyword)
            ? text
            : string.Concat(definition.Name, text[pos..]);
    }

    private bool TryGetAliasedDefinition(MarkdownNode node, out UserBlockDefinition definition)
    {
        definition = null!;
        if (node.Type != NodeType.Custom) return false;

        var blocks = _activeUserBlocks;
        if (blocks is null || blocks.Count == 0) return false;

        var kind = ElementKind.NormalizeToken(ElementKind.Resolve(node));
        return kind is not null
               && blocks.TryGetValue(kind, out definition!)
               && definition.Aliases.Count > 0;
    }

    /// <summary>
    /// 签名折叠用的块源码：把开围栏首词从“实际写出的别名”规范成本名。
    /// 别名只是同一元素的另一种写法，渲染产物必须逐字节一致，块签名也不该因写法不同而变；
    /// 不含别名的定义直接返回原串，历史定义的签名逐字节不变。
    /// </summary>
    private string? CanonicalRawMarkdown(MarkdownNode node)
    {
        var raw = node.RawMarkdown;
        if (raw is null || !TryGetAliasedDefinition(node, out var definition))
        {
            return raw;
        }

        // 围栏字符与别名关键字都是写法差异（~~~ 与 :::、bc 与 briefcard 是同一个元素的合法写法），
        // 一并规范成定义的主围栏字符与本名，否则同一块体换个写法签名就会漂移。
        // 开围栏行带关键字，收围栏行只有围栏字符，两处都要规范化。
        var lines = raw.Split('\n');
        var changed = false;
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            var carriage = line.EndsWith('\r') ? "\r" : string.Empty;
            var text = carriage.Length == 0 ? line : line[..^1];

            var contentEnd = text.Length;
            while (contentEnd > 0 && text[contentEnd - 1] == ' ') contentEnd--;
            var content = text[..contentEnd];

            var pos = 0;
            while (pos < 3 && pos < content.Length && content[pos] == ' ') pos++;
            var fenceStart = pos;
            while (pos < content.Length && IsDeclaredFenceChar(definition, content[pos])) pos++;
            if (pos == fenceStart) continue;
            var fenceLength = pos - fenceStart;

            string replacement;
            if (pos == content.Length)
            {
                replacement = string.Concat(
                    content[..fenceStart],
                    new string(definition.FenceChar, fenceLength));
            }
            else
            {
                if (index != 0) continue;

                var keywordStart = pos;
                while (pos < content.Length && !char.IsWhiteSpace(content[pos])) pos++;
                if (pos == keywordStart) continue;

                var keyword = content[keywordStart..pos];
                if (string.Equals(keyword, definition.Name, StringComparison.Ordinal)
                    || !definition.MatchesKeyword(keyword))
                {
                    continue;
                }

                replacement = string.Concat(
                    content[..fenceStart],
                    new string(definition.FenceChar, fenceLength),
                    definition.Name,
                    content[pos..]);
            }

            lines[index] = replacement + text[contentEnd..] + carriage;
            changed = true;
        }

        return changed ? string.Join('\n', lines) : raw;
    }

    private static bool IsDeclaredFenceChar(UserBlockDefinition definition, char value)
    {
        for (var index = 0; index < definition.EffectiveFenceChars.Count; index++)
        {
            if (definition.EffectiveFenceChars[index] == value) return true;
        }

        return false;
    }

    /// <summary>
    /// 折叠节点样式输入：局部样式、类型定义（含 kind 限定）、命名样式（StyleId）各自的指纹。
    /// 都是“语义规范串”，定义文件的书写顺序不会改变结果。
    /// 交互态（选中/悬停等）不属于这些输入，因此天然不进签名。
    /// </summary>
    private static ulong FoldNodeStyleInputs(
        ulong hash,
        MarkdownNode node,
        RenderContext ctx)
    {
        hash = Mix(hash, NodeLocalStyleMarker);
        hash = HashString(hash, ElementDefinitionFingerprint.DescribeNodeStyle(node.LocalStyle));

        var kind = ElementKind.Resolve(node);
        if (ctx.Definitions.TryGetTypeFingerprint(node.Type, kind, out var typeFingerprint))
        {
            hash = Mix(hash, NodeTypeDefinitionMarker);
            hash = HashString(hash, typeFingerprint);
        }

        if (ctx.Definitions.TryGetStyleFingerprint(node.StyleId, out var styleFingerprint))
        {
            hash = Mix(hash, NodeNamedStyleMarker);
            hash = HashString(hash, styleFingerprint);
        }

        if (ctx.ScopeIconsPerBlock)
        {
            hash = FoldNodeIcons(hash, node, kind, ctx.Icons);
        }

        return hash;
    }

    /// <summary>
    /// kind 级图标作用域下，把节点实际用到的字形折叠进签名：改一个 kind 的图标
    /// 只让该 kind 的块失效。提示块与自定义块各取自己的字形体系；
    /// 其它类型不消费图标，不折叠。节点上的 <c>icon</c> 属性覆盖已随属性折叠进签名。
    /// </summary>
    private static ulong FoldNodeIcons(
        ulong hash,
        MarkdownNode node,
        string? kind,
        IconConfig icons)
    {
        string? glyph = null;

        if (node.Type == NodeType.Custom)
        {
            glyph = icons.GetCustomBlockIcon(kind ?? AdmonitionCatalog.DefaultCustomBlockKind);
        }
        else if (node.Type == NodeType.Quote && node.Attributes.ContainsKey("admonition"))
        {
            var safeKind = node.Attributes.TryGetValue("admonition", out var admonition)
                           && AdmonitionCatalog.AdmonitionKinds.Contains(admonition)
                ? admonition
                : AdmonitionCatalog.DefaultAdmonitionKind;
            glyph = icons.GetAdmonitionIcon(safeKind);
        }

        if (glyph is null)
        {
            return hash;
        }

        hash = Mix(hash, NodeKindIconMarker);
        hash = HashString(hash, kind);
        hash = Mix(hash, '=');
        return HashString(hash, glyph);
    }

    private static string? InjectBlockSignature(string fragment, string signature)
    {
        if (fragment.Length == 0 || fragment[0] != '<')
        {
            return null;
        }

        var tagEnd = fragment.IndexOf('>');
        if (tagEnd <= 1)
        {
            return null;
        }

        return string.Concat(
            fragment.AsSpan(0, tagEnd),
            $" data-block-sig=\"{signature}\"",
            fragment.AsSpan(tagEnd));
    }

    private static ulong Mix(ulong hash, ulong value)
    {
        hash ^= value;
        hash *= FnvPrime;
        return hash;
    }

    private static ulong HashString(ulong hash, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return hash;
        }

        foreach (var c in value)
        {
            hash ^= (ulong)c & 0xFFUL;
            hash *= FnvPrime;
            hash ^= ((ulong)c >> 8) & 0xFFUL;
            hash *= FnvPrime;
        }

        return hash;
    }


}
