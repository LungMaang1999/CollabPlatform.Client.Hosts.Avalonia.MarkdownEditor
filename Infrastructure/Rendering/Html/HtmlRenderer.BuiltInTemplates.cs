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
    /// 原文槽内容：取与 <c>generator</c> 相同的块源文本，<b>整段转义</b>后写入。
    /// 空或纯空白时不写任何内容（部件本身仍发射）；绝不把源文本当 HTML 解码。
    /// </summary>
    private static void WriteRawContent(TemplateRenderContext context)
    {
        var source = ResolveGeneratorSource(context.CurrentNode);
        if (string.IsNullOrWhiteSpace(source))
        {
            return;
        }

        context.Html.Append(WebUtility.HtmlEncode(source));
    }

    /// <summary>
    /// 槽位文本内容：取块上<b>已声明属性</b>的值（精确匹配优先，其次忽略大小写），
    /// 转义后写入；字段未声明、值为空或纯空白时零内容（与 <c>raw</c> 同一口径，
    /// 避免纯空白在行内布局里显形）。与 <c>raw</c> 的区别只是数据源为实例字段。
    /// </summary>
    private static void WriteDeclaredTextContent(TemplateRenderContext context, string field)
    {
        var value = ResolveDeclaredFieldValue(context.CurrentNode, field);
        if (!string.IsNullOrWhiteSpace(value))
        {
            context.Html.Append(WebUtility.HtmlEncode(value));
        }
    }

    private static string? ResolveDeclaredFieldValue(MarkdownNode? node, string field)
    {
        if (node is null)
        {
            return null;
        }

        foreach (var pair in node.Attributes)
        {
            if (string.Equals(pair.Key, field, StringComparison.Ordinal))
            {
                return pair.Value;
            }
        }

        foreach (var pair in node.Attributes)
        {
            if (string.Equals(pair.Key, field, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
    }

    /// <summary>引用值内容：只写派生值本身（转义文本），不写锚点/href，也不改部件属性。</summary>
    private void WriteReferenceValue(TemplateRenderContext context, string reference)
    {
        if (CurrentDocumentRefIndex()?.Find(context.Node) is not { } entry)
        {
            return;
        }

        var value = reference switch
        {
            "slug" => entry.Slug,
            "ordinal" => entry.Ordinal.ToString(CultureInfo.InvariantCulture),
            "backrefs" => entry.Backrefs,
            _ => null,
        };

        if (!string.IsNullOrEmpty(value))
        {
            context.Html.Append(WebUtility.HtmlEncode(value));
        }
    }

    /// <summary>
    /// 标题槽位的填充器：写节点 <c>title</c> 属性文本（已转义）。
    /// 没有标题槽位的结构不会调用到这里——标题不会被塞进正文或图标位。
    /// </summary>
    private static void WriteCustomBlockTitleText(TemplateRenderContext context)
    {
        if (context.Node.Attributes.TryGetValue(CustomTitleAttribute, out var title)
            && !string.IsNullOrWhiteSpace(title))
        {
            context.Html.Append(WebUtility.HtmlEncode(title.Trim()));
        }
    }

    private void RegisterTemplates()
    {
        // 全部内置结构都来自嵌入的数据面 builtin-elements.xml（含提示块的属性变体、
        // 自定义块档位与时间线布局）；这里只把定义编译成模板并登记，
        // 不再有任何按类型构造结构的代码。
        RegisterBuiltInDefinitions();
    }

    /// <summary>
    /// 内置结构描述全部来自嵌入的数据面 <c>builtin-elements.xml</c>：
    /// 这里只把定义编译成模板并登记，结构、条件、重复、内容槽与配方都由数据声明。
    /// 与用户定义的图路径共用同一个 <see cref="CreateDeclaredPartTemplate"/>。
    /// </summary>
    private void RegisterBuiltInDefinitions() => RegisterBuiltInDefinitions(BuiltInElementDefinitions.Load());

    /// <summary>
    /// 内置结构描述全部来自嵌入的数据面 <c>builtin-elements.xml</c>：
    /// 这里只把定义编译成模板并登记，结构、条件、重复、内容槽与配方都由数据声明。
    /// 与用户定义的图路径共用同一个 <see cref="CreateDeclaredPartTemplate"/>。
    /// </summary>
    /// <remarks>
    /// <b>没有结构声明（<see cref="UserBlockStructure.Root"/> 为 null）的定义不注册模板</b>：
    /// 这类定义只服务数据面本身（例如行内 HTML 的解析期白名单），外形由实例决定，
    /// 没有可编译的静态模板。判据只看数据，不认类型名。
    /// </remarks>
    internal void RegisterBuiltInDefinitions(IEnumerable<UserBlockDefinition> definitions)
    {
        foreach (var definition in definitions)
        {
            if (!Enum.TryParse<NodeType>(definition.AppliesTo, ignoreCase: true, out var nodeType))
            {
                throw new InvalidOperationException(
                    $"内置元素描述指向未知类型：{definition.Id}（applies-to={definition.AppliesTo}）。");
            }

            if (definition.Structure.Root is not { } root)
            {
                continue;
            }

            var variant = ResolveDeclaredVariant(definition.Variant);
            var template = new ElementTemplate
            {
                NodeType = nodeType,
                Variant = variant,
                Root = BuildStructurePart(root, isRoot: true, customKind: false, variant),
                RenderEnabled = definition.RenderEnabled ?? true,
                StructureKey = string.Equals(definition.StructureKey, "poem", StringComparison.Ordinal)
                    ? ElementStructureKey.Poem
                    : ElementStructureKey.None,
            };

            InheritNamedSlotWriters(template.Root, template);

            if (definition.Selector is not { } selector)
            {
                _templates[(nodeType, variant)] = template;
                continue;
            }

            if (!TryParseSelector(selector, out var key, out var match))
            {
                throw new InvalidOperationException(
                    $"内置元素描述的选择器无法解析：{definition.Id}（selector={selector}）。");
            }

            // 命中侧没有专属结构时回落到 (类型, 变体) 注册表：admonition 的存在侧就是通用形态。
            RegisterTemplateSelector(nodeType, key, TemplateSelectorMatch.Present);
            RegisterSelectedTemplate(nodeType, match, variant, template);
        }
    }

    /// <summary>测试用探针：查询某个 (类型, 变体) 是否登记了块模板。</summary>
    internal ElementTemplate? FindRegisteredTemplate(NodeType nodeType, ElementTemplateVariant variant) =>
        _templates.TryGetValue((nodeType, variant), out var template) ? template : null;

    /// <summary>定义里的档位名 → 模板变体；缺省为 Default，非法值在加载阶段已被结构校验拒绝。</summary>
    private static ElementTemplateVariant ResolveDeclaredVariant(string? variant) =>
        variant is not null
        && Enum.TryParse<ElementTemplateVariant>(variant, ignoreCase: true, out var parsed)
        && Enum.IsDefined(parsed)
            ? parsed
            : ElementTemplateVariant.Default;

    /// <summary>选择器名 → 固定选择键 + 命中侧；名字由结构校验保证是封闭集合。</summary>
    private static bool TryParseSelector(
        string selector,
        out TemplateSelectorKey key,
        out TemplateSelectorMatch match)
    {
        key = TemplateSelectorKey.Admonition;
        switch (selector)
        {
            case "admonition:present":
                match = TemplateSelectorMatch.Present;
                return true;
            case "admonition:absent":
                match = TemplateSelectorMatch.Absent;
                return true;
            default:
                match = TemplateSelectorMatch.Absent;
                return false;
        }
    }

    /// <summary>
    /// 部件自带的命名内容写入器同时登记为该槽位的共享写入器：
    /// 用户定义重写内置类型结构时按槽位名继承，换结构不丢“图标/标题/正文”的语义。
    /// </summary>
    private static void InheritNamedSlotWriters(
        PartTemplate part,
        ElementTemplate template,
        bool isRoot = true)
    {
        if (!isRoot && part.Content is { } writer)
        {
            template.Slots[part.Part] = writer;
        }

        foreach (var child in part.Children)
        {
            InheritNamedSlotWriters(child, template, isRoot: false);
        }
    }

    /// <summary>行内部件内容：有子节点写子节点，无子节点写节点文本（与直出 RenderInline 一致）。</summary>
    private void WriteInlineContent(TemplateRenderContext context)
    {
        if (context.Node.Children.Count == 0)
        {
            context.Html.Append(WebUtility.HtmlEncode(context.Node.Text));
        }
        else
        {
            RenderChildren(context.Node, context.Html, context.Diagnostics);
        }
    }

    /// <summary>任务列表正文：固定 checkbox + 空格 + 紧容器子节点。</summary>
    private void WriteTaskListItemContent(TemplateRenderContext context)
    {
        var isChecked = context.Node.Attributes.TryGetValue("checked", out var checkedValue)
                        && string.Equals(checkedValue, "true", StringComparison.OrdinalIgnoreCase);

        context.Html.Append("<input type=\"checkbox\" disabled");
        if (isChecked) context.Html.Append(" checked");
        context.Html.Append("> ");

        RenderTightContainerChildren(context.Node, context.Html, context.Diagnostics);
    }

    /// <summary>代码块正文：子节点文本拼接（无子节点用节点文本），去尾部换行后转义。</summary>
    private static void WriteCodeBlockText(TemplateRenderContext context)
    {
        var code = new StringBuilder();

        if (context.Node.Children.Count == 0)
        {
            code.Append(context.Node.Text);
        }
        else
        {
            for (int i = 0; i < context.Node.Children.Count; i++)
            {
                code.Append(context.Node.Children[i].Text);
            }
        }

        AppendEncoded(context.Html, code.ToString().TrimEnd('\r', '\n'));
    }

    /// <summary>脚注序号/引用显示文本：优先 label，其次 slug，最后节点文本。</summary>
    private static void WriteFootnoteLabel(TemplateRenderContext context)
    {
        AppendEncoded(
            context.Html,
            GetAttribute(context.Node, "label")
            ?? GetAttribute(context.Node, "slug")
            ?? context.Node.Text);
    }

    /// <summary>链接正文：有文本用文本，否则渲染子节点（与直出分支同序）。</summary>
    private void WriteLinkContent(TemplateRenderContext context)
    {
        if (!string.IsNullOrEmpty(context.Node.Text))
        {
            context.Html.Append(WebUtility.HtmlEncode(context.Node.Text));
        }
        else
        {
            RenderChildren(context.Node, context.Html, context.Diagnostics);
        }
    }

    /// <summary>
    /// 同名组锚点链接（[文字](#标题) 命中 n≥2 个同名标题）默认只渲染链接本身，
    /// 把 1..n 个入口放进 .md-anchor-set，由外壳样式在悬停/聚焦时浮出。
    /// 入口是主链接的兄弟节点而非子节点（HTML 不允许嵌套 &lt;a&gt;），
    /// 因此用一个 position:relative 的 span 包住两者作为定位容器。
    /// </summary>
    private static void AppendAnchorGroupJumps(MarkdownNode node, StringBuilder html, int nodeStart)
    {
        if (node.Type != NodeType.Link
            || !node.Attributes.TryGetValue("anchor-group-ids", out var raw)
            || string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        var ids = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (ids.Length < 2)
        {
            return;
        }

        var title = WebUtility.HtmlEncode(node.Text ?? string.Empty);
        html.Insert(nodeStart, "<span class=\"md-anchor-ref\">");
        html.Append("<span class=\"md-anchor-set\">");
        for (int i = 0; i < ids.Length; i++)
        {
            // 文案已写明「第 N 处」，不再挂 title：否则浏览器会再叠一层系统 tooltip。
            var label = "第 " + (i + 1).ToString(CultureInfo.InvariantCulture) + " 处";
            var accessibleName = string.IsNullOrEmpty(title) ? label : label + "「" + title + "」";
            html.Append("<a class=\"md-anchor-jump\" href=\"#")
                .Append(WebUtility.HtmlEncode(ids[i]))
                .Append("\" aria-label=\"")
                .Append(accessibleName)
                .Append("\">")
                .Append(label)
                .Append("</a>");
        }

        html.Append("</span></span>");
    }

    /// <summary>代码块语言类：与渲染分支同一取值规则（首词、去空白）。</summary>
    private static string? ResolveLanguageClass(MarkdownNode node)
    {
        if (!node.Attributes.TryGetValue("language", out var language)
            || string.IsNullOrWhiteSpace(language))
        {
            return null;
        }

        var tokens = language.Trim()
            .Split(LanguageSeparators, StringSplitOptions.RemoveEmptyEntries);
        return tokens.Length == 0 ? null : "language-" + tokens[0];
    }

    /// <summary>二维码状态类：未闭合与空内容各自追加，取值与渲染分支一致。</summary>
    private static string? ResolveQrCodeStateClass(MarkdownNode node)
    {
        var pending = node.Attributes.ContainsKey(MarkdownAttributes.Unclosed);
        var empty = string.IsNullOrWhiteSpace(node.Text);
        return (pending, empty) switch
        {
            (true, true) => "qrcode-block-pending qrcode-block-empty",
            (true, false) => "qrcode-block-pending",
            (false, true) => "qrcode-block-empty",
            _ => null,
        };
    }

    /// <summary>雷达图状态类：未闭合与数据不可解析各自追加。</summary>
    private static string? ResolveRadarStateClass(MarkdownNode node)
    {
        var pending = node.Attributes.ContainsKey(MarkdownAttributes.Unclosed);
        var empty = RadarMarker.ParseTable(node.Text) is null;
        return (pending, empty) switch
        {
            (true, true) => "md-radar-pending md-radar-empty",
            (true, false) => "md-radar-pending",
            (false, true) => "md-radar-empty",
            _ => null,
        };
    }

    /// <summary>固定选择键求值：只判断属性存在/缺失，不接受取值、表达式或组合键。</summary>
    private static TemplateSelectorMatch ResolveSelectorMatch(TemplateSelectorKey key, MarkdownNode node) =>
        key switch
        {
            TemplateSelectorKey.Admonition => node.Attributes.ContainsKey("admonition")
                ? TemplateSelectorMatch.Present
                : TemplateSelectorMatch.Absent,
            _ => TemplateSelectorMatch.Absent,
        };

    /// <summary>
    /// 选择结构按变体登记：某一变体没有专属结构时沿用 Default 变体的同一匹配结构，
    /// 与历史“选择器结构不分变体”的行为一致。
    /// </summary>
    private bool TryGetSelectedTemplate(
        NodeType type,
        TemplateSelectorMatch match,
        ElementTemplateVariant variant,
        [NotNullWhen(true)] out ElementTemplate? template)
    {
        if (_selectedTemplates.TryGetValue((type, match, variant), out template))
        {
            return true;
        }

        return variant != ElementTemplateVariant.Default
               && _selectedTemplates.TryGetValue((type, match, ElementTemplateVariant.Default), out template);
    }

    /// <summary>该节点实际使用的内置模板：选择器命中的结构优先，未命中回落 (类型, 变体) 注册表。</summary>
    private ElementTemplate? ResolveBaseTemplate(MarkdownNode node, ElementTemplateVariant variant)
    {
        if (_templateSelectors.TryGetValue(node.Type, out var selector))
        {
            var match = ResolveSelectorMatch(selector.Key, node);
            if (TryGetSelectedTemplate(node.Type, match, variant, out var selected))
            {
                return selected;
            }

            if (selector.FallbackMatch != match)
            {
                return null;
            }
        }

        return _templates.TryGetValue((node.Type, variant), out var template) ? template : null;
    }

    /// <summary>声明类型使用哪个固定选择键；未声明的类型不会命中任何选择结构。</summary>
    private void RegisterTemplateSelector(
        NodeType type,
        TemplateSelectorKey key,
        TemplateSelectorMatch fallbackMatch) =>
        _templateSelectors[type] = new TemplateSelectorBinding(key, fallbackMatch);

    /// <summary>登记选择器命中的结构；未声明选择器的类型直接拒绝，避免变成全局开关。</summary>
    private void RegisterSelectedTemplate(
        NodeType type,
        TemplateSelectorMatch match,
        ElementTemplateVariant variant,
        ElementTemplate template)
    {
        if (!_templateSelectors.ContainsKey(type))
        {
            throw new InvalidOperationException("未声明结构选择器的类型不得注册选择结构：" + type);
        }

        _selectedTemplates[(type, match, variant)] = template;
    }

    private void WriteAdmonitionIcon(TemplateRenderContext context)
    {
        var safeKind = ResolveAdmonitionKind(
            context.Node.Attributes.GetValueOrDefault("admonition") ?? string.Empty);
        var icon = ResolveAdmonitionIcon(context.Node, safeKind);
        context.Html.Append("<span class=\"md-icon\" aria-hidden=\"true\">")
            .Append(icon)
            .Append("</span>");
    }

    private void WriteAdmonitionTitleText(TemplateRenderContext context)
    {
        var safeKind = ResolveAdmonitionKind(
            context.Node.Attributes.GetValueOrDefault("admonition") ?? string.Empty);
        context.Html.Append(WebUtility.HtmlEncode(ResolveAdmonitionTitle(context.Node, safeKind)));
    }

    /// <summary>折叠块标题：解析期已规范化（空标题给默认话术），这里只做编码。</summary>
    private static void WriteCollapseTitle(TemplateRenderContext context)
    {
        var title = context.Node.Attributes.GetValueOrDefault("collapse-title");
        context.Html.Append(WebUtility.HtmlEncode(
            string.IsNullOrWhiteSpace(title) ? "详细信息" : title));
    }

    private static string ResolveAdmonitionKind(string kind) =>
        AdmonitionCatalog.AdmonitionKinds.Contains(kind)
            ? kind
            : AdmonitionCatalog.DefaultAdmonitionKind;

    private static string ResolveAdmonitionTitle(MarkdownNode node, string safeKind) =>
        node.Attributes.TryGetValue("admonition-title", out var titleValue)
        && !string.IsNullOrWhiteSpace(titleValue)
            ? titleValue.Trim()
            : AdmonitionCatalog.GetDefaultTitle(safeKind);

    private string ResolveAdmonitionIcon(MarkdownNode node, string safeKind) =>
        TryBuildIconGlyph(node.Attributes.GetValueOrDefault(MarkdownAttributes.Icon))
        ?? _activeIcons.GetAdmonitionIcon(safeKind);

    /// <summary>来源部件正文：写当前来源节点的文本（已转义）。</summary>
    private static void WriteCurrentNodeText(TemplateRenderContext context) =>
        AppendEncoded(context.Html, context.CurrentNode.Text ?? string.Empty);

    /// <summary>时间线条目时间：空时间写固定占位，非空写原文（已转义）。</summary>
    private static void WriteTimelineTime(TemplateRenderContext context)
    {
        var time = GetAttributeStatic(context.Node, "timeline-time");
        AppendEncoded(
            context.Html,
            string.IsNullOrWhiteSpace(time) ? "未设置时间" : time);
    }

    /// <summary>时间线主轴类：档位决定主轴位置（edge/axis），再叠加变体、虚线与未闭合标记。</summary>
    private static string BuildTimelineVariantClass(MarkdownNode node, ElementTemplateVariant variant)
    {
        var builder = new StringBuilder(
            variant is ElementTemplateVariant.Left or ElementTemplateVariant.Right
                ? "md-timeline-edge"
                : "md-timeline-axis");

        switch (variant)
        {
            case ElementTemplateVariant.Left:
                builder.Append(" md-timeline-variant-left");
                break;
            case ElementTemplateVariant.Right:
                builder.Append(" md-timeline-variant-right");
                break;
            case ElementTemplateVariant.Center:
                builder.Append(" md-timeline-variant-center");
                break;
        }

        if (GetAttributeStatic(node, "timeline-line") == "dashed")
        {
            builder.Append(" md-timeline-line-dashed");
        }

        if (node.Attributes.ContainsKey(MarkdownAttributes.Unclosed))
        {
            builder.Append(" md-timeline-pending");
        }

        return builder.ToString();
    }

    private void WriteCustomBlockIcon(TemplateRenderContext context)
    {
        var kind = ResolveCustomBlockKind(context.Node);
        var icon = TryBuildIconGlyph(context.Node.Attributes.GetValueOrDefault(MarkdownAttributes.Icon))
            ?? _activeIcons.GetCustomBlockIcon(kind);
        context.Html.Append("<span class=\"md-icon\" aria-hidden=\"true\">")
            .Append(icon)
            .Append("</span>");
    }

    // 自定义元素的 kind 直接取节点属性：不再夹取到内置类别集合，
    // 否则用户定义的 kind（如 note / callout）会被归并成同一类别而失去独立性。
    // 只做 class/字典键所需的安全规范化；非法字符回退默认 kind，避免拼进 HTML。
    private static string ResolveCustomBlockKind(MarkdownNode node) =>
        ElementKind.NormalizeToken(ElementKind.Resolve(node))
            ?? AdmonitionCatalog.DefaultCustomBlockKind;

    private static string ResolveCustomBlockKindClass(MarkdownNode node) =>
        "custom-" + ResolveCustomBlockKind(node);

}
