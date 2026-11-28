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
    /// <summary>重复项内容：token 项写转义文本，节点项按节点自身模板渲染。</summary>
    private void WriteRepeatEntryContent(TemplateRenderContext context)
    {
        if (context.RepeatItem is { } token)
        {
            context.Html.Append(WebUtility.HtmlEncode(token));
            return;
        }

        if (context.CurrentNode is { } item && !ReferenceEquals(item, context.Node))
        {
            RenderNode(item, context.Html, context.Diagnostics);
        }
    }

    private void RenderPart(
        TemplateRenderContext context,
        PartTemplate part,
        ElementTemplate template)
    {
        // P7：定义显式声明不发射——本部件及其子树不产出任何字节。
        if (part.Emit == PartEmitMode.None)
        {
            return;
        }

        // 定义里的部件条件：只决定是否发射本部件及其子树，不改变结构形态。
        // 条件读整块的已声明字段（context.Node），repeat 展开时也按块取值。
        if (part.EmitCondition is not null && !part.EmitCondition(context.Node))
        {
            return;
        }

        // 源数据条件：固定枚举，按当前节点的解析结果判定；不命中时本部件及子树零发射。
        if (part.WhenSource is not null && !MatchesWhenSource(part.WhenSource, context.CurrentNode))
        {
            return;
        }

        if (part.RepeatCollection is not null)
        {
            RenderRepeatedPart(context, part, template);
            return;
        }

        RenderPartCore(context, part, template);
    }

    /// <summary>P7：找出第一个“既声明标签又声明不发射”的部件；没有则返回 null。</summary>
    private static string? FindEmitConflict(PartTemplate part)
    {
        if (part.Emit == PartEmitMode.None && part.Tag is not null)
        {
            return part.Part + "（" + part.Tag + "）";
        }

        foreach (var child in part.Children)
        {
            if (FindEmitConflict(child) is { } conflict)
            {
                return conflict;
            }
        }

        return null;
    }

    /// <summary>
    /// 按固定派生集合展开部件。集合名只能是枚举里的名字；上限越界直接拒绝（不做截断）。
    /// 嵌套 repeat 只在声明了 <see cref="ElementStructureKey.Poem"/> 的模板内、
    /// 且严格为“外层 stanzas → 内层 lines”两级时放行；第三级与其它组合一律拒绝。
    /// </summary>
    private void RenderRepeatedPart(
        TemplateRenderContext context,
        PartTemplate part,
        ElementTemplate template)
    {
        if (context.RepeatDepth > 0)
        {
            if (template.StructureKey != ElementStructureKey.Poem
                || context.RepeatDepth >= 2)
            {
                context.Diagnostics.Add(new DiagnosticMessage
                {
                    Severity = DiagnosticSeverity.Error,
                    Code = context.RepeatDepth >= 2 ? "ELEMENT_REPEAT_DEPTH_EXCEEDED" : "ELEMENT_REPEAT_NESTED",
                    Message = template.StructureKey == ElementStructureKey.Poem
                        ? "repeat 只允许两级（外层 stanzas、内层 lines）；已跳过：" + part.Part
                        : "非诗体结构不允许嵌套 repeat；已跳过：" + part.Part,
                });
                return;
            }

            if (!string.Equals(context.RepeatCollection, "stanzas", StringComparison.Ordinal)
                || !string.Equals(part.RepeatCollection, "lines", StringComparison.Ordinal))
            {
                context.Diagnostics.Add(new DiagnosticMessage
                {
                    Severity = DiagnosticSeverity.Error,
                    Code = "ELEMENT_REPEAT_NESTED",
                    Message = "诗体只允许“外层 stanzas → 内层 lines”这一固定配对；已跳过：" + part.Part,
                });
                return;
            }
        }

        if (part.RepeatMax is < 1 or > 64)
        {
            context.Diagnostics.Add(new DiagnosticMessage
            {
                Severity = DiagnosticSeverity.Error,
                Code = "ELEMENT_REPEAT_MAX_INVALID",
                Message = "repeat 上限必须是 1..64；已拒绝：" + part.Part,
            });
            return;
        }

        var entries = ResolveRepeatEntries(context.CurrentNode, part.RepeatCollection!);
        if (entries is null)
        {
            context.Diagnostics.Add(new DiagnosticMessage
            {
                Severity = DiagnosticSeverity.Error,
                Code = "ELEMENT_REPEAT_COLLECTION_UNSUPPORTED",
                Message = "不支持在渲染期消费的派生集合：" + part.RepeatCollection,
            });
            return;
        }

        if (entries.Count > part.RepeatMax)
        {
            context.Diagnostics.Add(new DiagnosticMessage
            {
                Severity = DiagnosticSeverity.Error,
                Code = "ELEMENT_REPEAT_LIMIT_EXCEEDED",
                Message = $"repeat 展开项数 {entries.Count} 超过上限 {part.RepeatMax}；已拒绝而非截断：" + part.Part,
            });
            return;
        }

        if (context.RepeatDepth == 0
            && CountRepeatExpansion(part, context.CurrentNode) > MaxRepeatExpansion)
        {
            context.Diagnostics.Add(new DiagnosticMessage
            {
                Severity = DiagnosticSeverity.Error,
                Code = "ELEMENT_REPEAT_EXPANSION_EXCEEDED",
                Message = $"重复总展开超过 {MaxRepeatExpansion} 项；已拒绝而非截断：" + part.Part,
            });
            return;
        }

        var previousItem = context.RepeatItem;
        var previousOrdinal = context.RepeatOrdinal;
        var previousNode = context.CurrentNode;
        var previousCollection = context.RepeatCollection;

        try
        {
            context.RepeatCollection = part.RepeatCollection;
            for (var index = 0; index < entries.Count; index++)
            {
                context.RepeatItem = entries[index].Token;
                context.RepeatOrdinal = index + 1;
                if (entries[index].Node is { } itemNode)
                {
                    context.CurrentNode = itemNode;
                }

                context.RepeatDepth++;
                try
                {
                    RenderPartCore(context, part, template);
                }
                finally
                {
                    context.RepeatDepth--;
                }
            }
        }
        finally
        {
            context.RepeatItem = previousItem;
            context.RepeatOrdinal = previousOrdinal;
            context.CurrentNode = previousNode;
            context.RepeatCollection = previousCollection;
        }
    }

    /// <summary>预检：本次节点上该部件子树会展开的总项数；未知集合返回超限值。</summary>
    private static long CountRepeatExpansion(PartTemplate part, MarkdownNode node)
    {
        if (part.RepeatCollection is null)
        {
            long nested = 0;
            foreach (var child in part.Children)
            {
                nested += CountRepeatExpansion(child, node);
            }

            return nested;
        }

        var entries = ResolveRepeatEntries(node, part.RepeatCollection);
        if (entries is null || entries.Count > part.RepeatMax)
        {
            return long.MaxValue;
        }

        long total = entries.Count;
        foreach (var entry in entries)
        {
            var itemNode = entry.Node ?? node;
            foreach (var child in part.Children)
            {
                total += CountRepeatExpansion(child, itemNode);
            }
        }

        return total;
    }

    /// <summary>
    /// 派生集合只开放已声明且语义确定的项；未知集合返回 null 由上层报诊断。
    /// 集合名是固定枚举，成员筛选由集合名而不是渲染期类型分支决定。
    /// </summary>
    private static List<RepeatEntry>? ResolveRepeatEntries(MarkdownNode node, string collection)
    {
        var entries = new List<RepeatEntry>();

        switch (collection)
        {
            case "backrefs":
            {
                var raw = GetAttribute(node, "backrefs");
                if (string.IsNullOrEmpty(raw))
                {
                    return entries;
                }

                foreach (var token in raw.Split(','))
                {
                    var item = token.Trim();
                    if (item.Length > 0)
                    {
                        entries.Add(new RepeatEntry(null, item));
                    }
                }

                return entries;
            }

            case "timeline-tags":
            {
                foreach (var tag in TimelineMarker.SplitTags(
                             node.Attributes.TryGetValue("timeline-tags", out var raw) ? raw : null))
                {
                    entries.Add(new RepeatEntry(null, tag));
                }

                return entries;
            }

            case "stanzas":
                AddNodeEntries(node, NodeType.PoemStanza, entries);
                // 非诗体结构没有诗节节点：回落到“直属块级子节点”，
                // 这是结构位置规则，不按元素类型名分派。
                if (entries.Count == 0)
                {
                    AddBlockChildEntries(node, entries);
                }

                return entries;

            case "lines":
                AddNodeEntries(node, NodeType.PoemLine, entries);
                if (entries.Count == 0)
                {
                    AddBlockChildEntries(node, entries);
                }

                return entries;

            case "images":
                AddDescendantEntries(node, NodeType.Image, entries);
                return entries;

            // 通用结构来源：直属块级子节点。不按元素类型名筛选，只看节点分类。
            case "children":
                AddBlockChildEntries(node, entries);
                return entries;

            // 通用结构来源：块源文本按非空行切分，每行一个转义文本项。
            case "body-lines":
            {
                foreach (var line in ResolveGeneratorSource(node).Split('\n'))
                {
                    var item = line.TrimEnd('\r');
                    if (!string.IsNullOrWhiteSpace(item))
                    {
                        entries.Add(new RepeatEntry(null, item));
                    }
                }

                return entries;
            }

            default:
                return null;
        }
    }

    private static void AddNodeEntries(MarkdownNode node, NodeType type, List<RepeatEntry> entries)
    {
        foreach (var child in node.Children)
        {
            if (child.Type == type)
            {
                entries.Add(new RepeatEntry(child, null));
            }
        }
    }

    private static void AddDescendantEntries(MarkdownNode node, NodeType type, List<RepeatEntry> entries)
    {
        foreach (var descendant in node.Descendants())
        {
            if (descendant.Type == type)
            {
                entries.Add(new RepeatEntry(descendant, null));
            }
        }
    }

    /// <summary>直属块级子节点：只按节点分类筛选，不识别具体元素类型名。</summary>
    private static void AddBlockChildEntries(MarkdownNode node, List<RepeatEntry> entries)
    {
        foreach (var child in node.Children)
        {
            if (child.Category is NodeCategory.Block or NodeCategory.Container)
            {
                entries.Add(new RepeatEntry(child, null));
            }
        }
    }

    /// <summary>
    /// 源数据条件求值：只读解析结果，不读字段、不做类型名分派。
    /// 未知取值一律判不命中（零发射），绝不因为“没看懂”就默认发射。
    /// </summary>
    private static bool MatchesWhenSource(string condition, MarkdownNode node) => condition switch
    {
        "body-empty" => string.IsNullOrWhiteSpace(ResolveGeneratorSource(node)),
        "body-any" => !string.IsNullOrWhiteSpace(ResolveGeneratorSource(node)),
        "children-empty" => !HasBlockChildren(node),
        "children-any" => HasBlockChildren(node),
        "images-any" => ResolveRepeatEntries(node, "images") is { Count: > 0 },
        _ => false,
    };

    /// <summary>是否有直属块级子节点：只看节点分类，不看元素类型名。</summary>
    private static bool HasBlockChildren(MarkdownNode node)
    {
        foreach (var child in node.Children)
        {
            if (child.Category is NodeCategory.Block or NodeCategory.Container)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 部件发射前检查：来源子节点条件与集合存在条件只决定“是否发射这个部件及其子树”，
    /// 不改变结构形态。命中单个来源节点时把当前节点切换为该来源节点。
    /// </summary>
    private static bool ShouldEmitPart(PartTemplate part, TemplateRenderContext context)
    {
        if (part.EmitWhenCollection is { } collection
            && ResolveRepeatEntries(context.CurrentNode, collection) is { Count: 0 })
        {
            return false;
        }

        switch (part.SourceCondition)
        {
            case PartSourceCondition.Always:
                return true;
            case PartSourceCondition.PoemHeader:
                return HasAnyChild(
                    context.Node,
                    NodeType.PoemTitle,
                    NodeType.PoemAuthor,
                    NodeType.PoemDynasty,
                    NodeType.PoemForm);
            case PartSourceCondition.PoemAuthorLine:
                return HasAnyChild(context.Node, NodeType.PoemAuthor, NodeType.PoemDynasty);
            case PartSourceCondition.PoemSourceAndNote:
                return FindChild(context.Node, NodeType.PoemSource) is not null
                       && FindChild(context.Node, NodeType.PoemNote) is not null;
        }

        var sourceType = part.SourceCondition switch
        {
            PartSourceCondition.PoemTitle => NodeType.PoemTitle,
            PartSourceCondition.PoemAuthor => NodeType.PoemAuthor,
            PartSourceCondition.PoemDynasty => NodeType.PoemDynasty,
            PartSourceCondition.PoemForm => NodeType.PoemForm,
            PartSourceCondition.PoemSource => NodeType.PoemSource,
            PartSourceCondition.PoemNote => NodeType.PoemNote,
            _ => (NodeType?)null,
        };

        if (sourceType is null)
        {
            return true;
        }

        var source = FindChild(context.Node, sourceType.Value);
        if (source is null)
        {
            return false;
        }

        context.CurrentNode = source;
        return true;
    }

    private static MarkdownNode? FindChild(MarkdownNode node, NodeType type)
    {
        foreach (var child in node.Children)
        {
            if (child.Type == type)
            {
                return child;
            }
        }

        return null;
    }

    private static bool HasAnyChild(MarkdownNode node, params NodeType[] types)
    {
        foreach (var child in node.Children)
        {
            foreach (var type in types)
            {
                if (child.Type == type)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void RenderPartCore(
        TemplateRenderContext context,
        PartTemplate part,
        ElementTemplate template)
    {
        var previousNode = context.CurrentNode;
        if (!ShouldEmitPart(part, context))
        {
            return;
        }

        try
        {
            RenderPartBody(context, part, template);
        }
        finally
        {
            context.CurrentNode = previousNode;
        }
    }

    private void RenderPartBody(
        TemplateRenderContext context,
        PartTemplate part,
        ElementTemplate template)
    {
        var generator = ResolvePartGenerator(context, part);

        // 标签插值：定义驱动的部件在渲染期求值；求不出来即按虚拟部件处理。
        var declaredTag = part.Tag ?? part.TagTemplate?.Invoke(context.CurrentNode);
        if (declaredTag is null)
        {
            if (part.ChildCollection is not null)
            {
                RenderChildCollection(context, part);
                return;
            }

            if (part.Content is not null)
            {
                part.Content(context);
            }
            else if (template.Slots.TryGetValue(part.Part, out var virtualWriter))
            {
                virtualWriter(context);
            }

            foreach (var child in part.Children)
            {
                RenderPart(context, child, template);
            }

            return;
        }

        var html = context.Html;
        var attributes = BuildPartAttributes(context, part);
        if (attributes is null)
        {
            // 图片 URL 不安全或缺失：整个部件不发射，绝不输出没有 src 的 <img>。
            return;
        }

        // 标签模板按节点派生字段展开（h{level}）；派生不成立时原样使用描述标签。
        var tag = ResolveDescriptionTag(declaredTag, context.CurrentNode) ?? declaredTag;

        // 条件标签只决定“是否发射外层标签”：不成立时只写内容，不做结构切换。
        if (!ShouldEmitPartTag(part.TagCondition, context.CurrentNode))
        {
            RenderPartContentOnly(context, part, template);
            return;
        }

        html.Append('<').Append(tag);

        var bindings = ResolvePartBindings(context, template.NodeType, part.Part);
        var bindingClasses = BuildBindingClassTokens(bindings);
        var bindingCss = BuildBindingCss(bindings);

        var extraClass = part.ExtraClass?.Invoke(context.CurrentNode);
        // 条件类名与标题类名一样按整块取值（repeat 内不按当前项误读条件字段）。
        var classValue = part.ConditionalClass is not null
            ? part.ConditionalClass(context.Node)
            : part.Class;
        if (!string.IsNullOrEmpty(classValue)
            || !string.IsNullOrEmpty(extraClass)
            || !string.IsNullOrEmpty(bindingClasses))
        {
            html.Append(" class=\"").Append(classValue);
            if (!string.IsNullOrEmpty(extraClass))
            {
                if (!string.IsNullOrEmpty(classValue))
                {
                    html.Append(' ');
                }

                html.Append(extraClass);
            }

            if (!string.IsNullOrEmpty(bindingClasses))
            {
                if (!string.IsNullOrEmpty(classValue) || !string.IsNullOrEmpty(extraClass))
                {
                    html.Append(' ');
                }

                html.Append(bindingClasses);
            }

            html.Append('"');
        }

        if (!part.AttributesAfterIdentity)
        {
            AppendPartAttributes(attributes, html);
        }

        if (part.Addressable)
        {
            html.Append(" data-part=\"").Append(part.Part).Append('"');
        }

        AppendBindingDataAttributes(bindings, html);

        if (part.Role == ElementPartRole.Root)
        {
            if (!part.EmitNodeIdentity)
            {
                // 直出分支对这类根不写节点身份与实例样式（br / 脚注组），模板保持同一字节形态。
                if (!string.IsNullOrEmpty(part.Style) && !_fragmentOptions.SuppressInlineStyle)
                {
                    html.Append(" style=\"").Append(WebUtility.HtmlEncode(part.Style)).Append('"');
                }
            }
            else
            {
                AppendNodeAttributes(context.CurrentNode, html);

                if (part.SuppressNodeStyle)
                {
                    // 该根只承担节点身份，实例样式由内部受控元素输出。
                }
                else
                {
                    var extraCss = part.ExtraCss?.Invoke(context.CurrentNode);
                    var tail = string.IsNullOrEmpty(bindingCss)
                        ? extraCss
                        : string.IsNullOrEmpty(extraCss) ? bindingCss : extraCss + " " + bindingCss;

                    if (string.IsNullOrEmpty(part.Style))
                    {
                        AppendStyle(context.CurrentNode, html, tail);
                    }
                    else if (!_fragmentOptions.SuppressInlineStyle)
                    {
                        // 元素定义里的布局是基底：实例样式（节点样式 / 强调色变量）排在后面，可覆盖它。
                        var merged = MergeCss(part.Style, BuildNodeInlineCss(context.CurrentNode, tail));
                        if (!string.IsNullOrWhiteSpace(merged))
                        {
                            html.Append(" style=\"").Append(WebUtility.HtmlEncode(merged)).Append('"');
                        }
                    }
                }
            }
        }
        else
        {
            if (!_fragmentOptions.SuppressInlineStyle)
            {
                var merged = MergeCss(part.Style, bindingCss);
                if (!string.IsNullOrEmpty(merged))
                {
                    html.Append(" style=\"").Append(WebUtility.HtmlEncode(merged)).Append('"');
                }
            }

            if (part.EmitNodeStyle)
            {
                AppendStyle(context.CurrentNode, html);
            }
        }

        if (part.AttributesAfterIdentity)
        {
            AppendPartAttributes(attributes, html);
        }

        if (generator is { } generatorSpec)
        {
            // 生成属性排在所有常规属性与内联样式之后、开标签收尾之前，
            // 与直出分支的「节点属性 → style → 生成属性」顺序一致。
            generatorSpec.Writer(new PartGeneratorContext
            {
                Node = context.CurrentNode,
                Source = ResolveGeneratorSource(context.CurrentNode),
                Html = html,
                Diagnostics = context.Diagnostics,
                Parameters = generatorSpec.Parameters,
                Phase = PartGeneratorPhase.Attributes,
                AttributeSink = (name, value) =>
                    html.Append(' ').Append(name).Append("=\"").Append(WebUtility.HtmlEncode(value)).Append('"'),
            });
        }

        if (part.SelfClosing)
        {
            html.Append(" />");
            return;
        }

        html.Append('>');

        if (generator is { } contentGenerator)
        {
            contentGenerator.Writer(new PartGeneratorContext
            {
                Node = context.CurrentNode,
                Source = ResolveGeneratorSource(context.CurrentNode),
                Html = html,
                Diagnostics = context.Diagnostics,
                Parameters = contentGenerator.Parameters,
                Phase = PartGeneratorPhase.Content,
            });
        }
        else if (part.Content is not null)
        {
            part.Content(context);
        }
        else if (template.Slots.TryGetValue(part.Part, out var writer))
        {
            writer(context);
        }

        if (generator is null)
        {
            foreach (var child in part.Children)
            {
                RenderPart(context, child, template);
            }
        }

        html.Append("</").Append(tag).Append('>');
    }

    /// <summary>
    /// 虚拟容器按“成员收集声明”渲染子节点：只收集集合定义的类型，
    /// 不再在渲染期写 <c>child.Type != X</c>；集合为空时写固定占位。
    /// </summary>
    private void RenderChildCollection(TemplateRenderContext context, PartTemplate part)
    {
        var rendered = false;
        foreach (var child in context.CurrentNode.Children)
        {
            if (!IsCollectionMember(part.ChildCollection!, child))
            {
                continue;
            }

            rendered = true;
            RenderNode(child, context.Html, context.Diagnostics);
        }

        if (!rendered && part.EmptyCollectionHtml is not null)
        {
            context.Html.Append(part.EmptyCollectionHtml);
        }
    }

    /// <summary>成员收集声明的固定映射：集合名 → 唯一成员类型（结构约束，不是元素外形）。</summary>
    private static bool IsCollectionMember(string collection, MarkdownNode child) =>
        collection switch
        {
            "timeline-items" => child.Type == NodeType.TimelineItem,
            _ => false,
        };

    /// <summary>
    /// 生成器源文本：围栏类节点取自身正文；容器节点（如自定义元素）取块体内容。
    /// 这是结构事实（块体在子节点上），不按元素类型名分派。
    /// </summary>
    private static string ResolveGeneratorSource(MarkdownNode node)
    {
        if (node.Category != NodeCategory.Container)
        {
            return node.Text ?? string.Empty;
        }

        var builder = new StringBuilder();
        foreach (var child in node.Children)
        {
            var text = child.Text;
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append('\n');
            }

            builder.Append(text.TrimEnd('\r', '\n'));
        }

        return builder.ToString();
    }

    /// <summary>
    /// 按名字取生成算法并解析封闭参数。名字/参数非法只影响本部件，不改变类型分派：
    /// 名字非法 → 丢弃生成器；参数非法 → 只丢参数。任何情况下都不回退到按类型写的分支。
    /// </summary>
    private (PartGenerator Writer, IReadOnlyDictionary<string, string> Parameters)? ResolvePartGenerator(
        TemplateRenderContext context,
        PartTemplate part)
    {
        if (string.IsNullOrEmpty(part.Generator))
        {
            return null;
        }

        if (!UserBlockStructureRules.TryNormalizeGenerator(part.Generator, out var name))
        {
            context.Diagnostics.Add(new DiagnosticMessage
            {
                Severity = DiagnosticSeverity.Error,
                Code = "ELEMENT_GENERATOR_UNKNOWN",
                Message = "生成器名不在固定注册表：" + part.Generator,
            });
            return null;
        }

        if (!_generators.TryGetValue(name, out var writer))
        {
            context.Diagnostics.Add(new DiagnosticMessage
            {
                Severity = DiagnosticSeverity.Error,
                Code = "ELEMENT_GENERATOR_UNIMPLEMENTED",
                Message = "生成器已在注册表声明但渲染器未实现：" + name,
            });
            return null;
        }

        string? normalizedParams = null;
        if (!UserBlockStructureRules.TryNormalizeGeneratorParams(
                name,
                part.GeneratorParams,
                out normalizedParams,
                out var errorCode))
        {
            context.Diagnostics.Add(new DiagnosticMessage
            {
                Severity = DiagnosticSeverity.Error,
                Code = errorCode ?? "ELEMENT_GENERATOR_PARAMS_INVALID",
                Message = "生成器参数被封闭参数表拒绝：" + name,
            });
        }

        return (writer, ParseGeneratorParameters(normalizedParams));
    }

    private static IReadOnlyDictionary<string, string> ParseGeneratorParameters(string? normalized)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(normalized))
        {
            return result;
        }

        foreach (var token in normalized.Split(';'))
        {
            var separator = token.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            result[token[..separator]] = token[(separator + 1)..];
        }

        return result;
    }

    /// <summary>条件标签求值：只读节点已解析样式，不引入按类型的判断。</summary>
    private bool ShouldEmitPartTag(PartTagCondition condition, MarkdownNode node) => condition switch
    {
        PartTagCondition.HasInlineStyle => !_fragmentOptions.SuppressInlineStyle
            && !string.IsNullOrWhiteSpace(_cssStyleBuilder.Build(_styleResolver.Resolve(node))),
        _ => true,
    };

    /// <summary>条件不成立时只写部件内容与子部件，不发射标签与属性。</summary>
    private void RenderPartContentOnly(
        TemplateRenderContext context,
        PartTemplate part,
        ElementTemplate template)
    {
        if (part.Content is not null)
        {
            part.Content(context);
        }
        else if (template.Slots.TryGetValue(part.Part, out var writer))
        {
            writer(context);
        }

        foreach (var child in part.Children)
        {
            RenderPart(context, child, template);
        }
    }

    /// <summary>
    /// 解析部件动态属性。返回 null 表示整个部件不得发射（图片 URL 不安全）；
    /// 非法属性名/非法 URL 逐条诊断后跳过，不改变其余输出。
    /// </summary>
    private List<(string Name, string Value, bool Presence)>? BuildPartAttributes(
        TemplateRenderContext context,
        PartTemplate part)
    {
        if (part.Attributes.Count == 0)
        {
            return EmptyAttributes;
        }

        List<(string Name, string Value, bool Presence)>? values = null;

        foreach (var attribute in part.Attributes)
        {
            if (!PartAttributeRules.IsAllowedName(attribute.Name))
            {
                context.Diagnostics.Add(new DiagnosticMessage
                {
                    Severity = DiagnosticSeverity.Error,
                    Code = PartAttributeRules.ForbiddenNameCode,
                    Message = "动态属性名不在白名单：" + attribute.Name,
                });
                continue;
            }

            if (!PartAttributeRules.IsAllowedSource(attribute))
            {
                context.Diagnostics.Add(new DiagnosticMessage
                {
                    Severity = DiagnosticSeverity.Error,
                    Code = PartAttributeRules.ForbiddenSourceCode,
                    Message = "动态属性取值来源被固定枚举拒绝：" + attribute.Name,
                });

                if (string.Equals(attribute.Policy, "image", StringComparison.Ordinal))
                {
                    return null;
                }

                continue;
            }

            if (!TryResolvePartAttributeValue(context, attribute, out var value))
            {
                // 受控 URL 绑定取不到值（字段缺失/为空）：
                // href 只跳过该属性，部件照常发射；src 则整个部件不发射，绝不输出无 src 的 <img>。
                if (attribute.Source == PartAttributeValueSource.DeclaredFieldUrl)
                {
                    if (string.Equals(attribute.Name, UserBlockStructureRules.SrcAttribute, StringComparison.Ordinal))
                    {
                        return null;
                    }

                    continue;
                }

                // 图片没有可用的 URL 与直出分支的“整段不发射”同义，不能退化成无 src 的 img。
                if (string.Equals(attribute.Policy, "image", StringComparison.Ordinal))
                {
                    return null;
                }

                continue;
            }

            if (!PartAttributeRules.IsAllowedValue(attribute, value))
            {
                // 固定名对应的值域被钉死（如 data-side 只接受 left/right），越界即丢该属性。
                context.Diagnostics.Add(new DiagnosticMessage
                {
                    Severity = DiagnosticSeverity.Error,
                    Code = PartAttributeRules.ForbiddenSourceCode,
                    Message = "动态属性取值超出固定值域：" + attribute.Name,
                });
                continue;
            }

            if (PartAttributeRules.IsUrlAttribute(attribute.Name))
            {
                // 受控 URL 绑定走解码后的协议白名单（HTML 实体/百分号/控制字符/大小写变形都先归一）；
                // 内置模板仍走既有 URL 策略，两类通道互不替代。
                var isBoundUrl = attribute.Source == PartAttributeValueSource.DeclaredFieldUrl;
                var safe = isBoundUrl
                    ? UserBlockStructureRules.IsSafeBoundUrl(value)
                    : string.Equals(attribute.Policy, "image", StringComparison.Ordinal)
                        ? IsSafeImageUrl(value)
                        : IsSafeUrl(value);

                if (!safe)
                {
                    context.Diagnostics.Add(new DiagnosticMessage
                    {
                        Severity = DiagnosticSeverity.Error,
                        Code = isBoundUrl
                            ? "USER_ELEMENTS_STRUCTURE_BIND_URL_UNSAFE"
                            : PartAttributeRules.UnsafeUrlCode,
                        Message = "动态属性 URL 被安全策略拒绝：" + attribute.Name,
                    });

                    if (isBoundUrl
                        && string.Equals(attribute.Name, UserBlockStructureRules.SrcAttribute, StringComparison.Ordinal))
                    {
                        // 受控 src 不安全：整个部件不发射，与“没有可用图片 URL”同口径。
                        return null;
                    }

                    if (!isBoundUrl && string.Equals(attribute.Policy, "image", StringComparison.Ordinal))
                    {
                        return null;
                    }

                    continue;
                }
            }

            (values ??= []).Add((
                attribute.Name,
                value!,
                attribute.Source == PartAttributeValueSource.NodeAttributePresence));
        }

        return values ?? EmptyAttributes;
    }

    /// <summary>固定枚举求值：不含表达式、拼接模板或格式化字符串。</summary>
    private static bool TryResolvePartAttributeValue(
        TemplateRenderContext context,
        PartAttributeTemplate attribute,
        out string? value)
    {
        value = attribute.Source switch
        {
            PartAttributeValueSource.Constant => attribute.Value,
            PartAttributeValueSource.NodeAttribute => attribute.Value is null
                ? null
                : GetAttribute(context.CurrentNode, attribute.Value),
            PartAttributeValueSource.NodeAttributePresence => attribute.Value is not null
                && string.Equals(
                    GetAttribute(context.CurrentNode, attribute.Value),
                    "true",
                    StringComparison.OrdinalIgnoreCase)
                    ? "true"
                    : null,
            PartAttributeValueSource.DeclaredFieldUrl => attribute.Value is null
                ? null
                : ResolveDeclaredField(context.CurrentNode, attribute.Value),
            PartAttributeValueSource.NodeText => context.CurrentNode.Text ?? string.Empty,
            PartAttributeValueSource.RefBackrefItem => context.RepeatItem,
            PartAttributeValueSource.RefBackrefHref => context.RepeatItem is null
                ? null
                : "#" + context.RepeatItem,
            PartAttributeValueSource.RefBackrefTitle => context.RepeatOrdinal is int titleOrdinal
                ? "返回第" + titleOrdinal + "处引用"
                : null,
            PartAttributeValueSource.RefBackrefAriaLabel => context.RepeatOrdinal is int labelOrdinal
                ? "返回第" + labelOrdinal + "处正文引用"
                : null,
            PartAttributeValueSource.RefTarget => "fn-"
                + (GetAttribute(context.CurrentNode, "slug") ?? context.CurrentNode.Text),
            _ => null,
        };

        return value is not null;
    }

    private static void AppendPartAttributes(
        List<(string Name, string Value, bool Presence)> attributes,
        StringBuilder html)
    {
        foreach (var (name, value, presence) in attributes)
        {
            // 存在型属性（如 open）只写名字，其余即使值为空也要保留等号。
            if (presence)
            {
                html.Append(' ').Append(name);
                continue;
            }

            html.Append(' ').Append(name).Append("=\"").Append(WebUtility.HtmlEncode(value)).Append('"');
        }
    }

    /// <summary>
    /// 取该部件命中的类型级绑定。绑定只决定“往已有部件上写什么”，
    /// 不会增删部件；任何一项校验失败都整条拒绝。
    /// </summary>
    private List<PartBinding>? ResolvePartBindings(
        TemplateRenderContext context,
        NodeType nodeType,
        string partName)
    {
        // 旁路「绑属性」的实验态：模板照常，但类型级属性绑定不参与。
        if (_fragmentOptions.SuppressBindings)
        {
            return null;
        }

        if (_activeTypeDefinitions is null
            || !_activeTypeDefinitions.TryGet(nodeType, ElementKind.Resolve(context.Node), out var definition)
            || definition.Attributes.Count == 0)
        {
            return null;
        }

        List<PartBinding>? result = null;

        // 校验与部件无关：在根部件上把所有非法绑定报一次，避免逐部件/逐实例重复提示。
        if (string.Equals(partName, PartTokens.Root, StringComparison.Ordinal))
        {
            foreach (var candidate in definition.Attributes)
            {
                var candidateBinding = candidate.Binding;
                if (candidateBinding is null || candidateBinding.IsEmpty)
                {
                    continue;
                }

                var validation = ElementRenderBindingRules.Validate(
                    nodeType,
                    candidate,
                    candidateBinding);
                if (!validation.IsValid)
                {
                    context.Diagnostics.Add(new DiagnosticMessage
                    {
                        Severity = DiagnosticSeverity.Warning,
                        Code = "BINDING_INVALID",
                        Message = $"属性「{candidate.Key}」的呈现绑定被拒绝：{validation.Message}",
                        Range = context.Node.Range,
                    });
                }
            }
        }

        foreach (var declaration in definition.Attributes)
        {
            var binding = declaration.Binding;
            if (binding is null || binding.IsEmpty)
            {
                continue;
            }

            var targetPart = string.IsNullOrWhiteSpace(binding.Part)
                ? PartTokens.Root
                : binding.Part.Trim();
            if (!string.Equals(targetPart, partName, StringComparison.Ordinal))
            {
                continue;
            }

            if (!ElementRenderBindingRules.Validate(nodeType, declaration, binding).IsValid)
            {
                continue;
            }

            var raw = context.Node.Attributes.TryGetValue(declaration.Key, out var value)
                ? value
                : declaration.DefaultValue;
            var resolved = ElementRenderBindingRules.ResolveValue(
                binding.Target,
                binding.ValueMap,
                raw);
            if (resolved is null)
            {
                continue;
            }

            (result ??= new List<PartBinding>(4))
                .Add(new PartBinding(binding.Target, binding.Name, resolved));
        }

        return result;
    }

    private static string? BuildBindingClassTokens(List<PartBinding>? bindings)
    {
        if (bindings is null) return null;

        StringBuilder? builder = null;
        foreach (var binding in bindings)
        {
            if (binding.Target != ElementAttributeBindingTarget.ClassToken) continue;
            builder ??= new StringBuilder();
            if (builder.Length > 0) builder.Append(' ');
            builder.Append(binding.Value);
        }

        return builder?.ToString();
    }

    private static string? BuildBindingCss(List<PartBinding>? bindings)
    {
        if (bindings is null) return null;

        StringBuilder? builder = null;
        foreach (var binding in bindings)
        {
            if (binding.Target != ElementAttributeBindingTarget.CssVar) continue;
            builder ??= new StringBuilder();
            if (builder.Length > 0) builder.Append(' ');
            builder.Append(binding.Name).Append(": ").Append(binding.Value).Append(';');
        }

        return builder?.ToString();
    }

    private static void AppendBindingDataAttributes(List<PartBinding>? bindings, StringBuilder html)
    {
        if (bindings is null) return;

        foreach (var binding in bindings)
        {
            if (binding.Target != ElementAttributeBindingTarget.DataAttribute) continue;
            html.Append(' ')
                .Append(binding.Name)
                .Append("=\"")
                .Append(WebUtility.HtmlEncode(binding.Value))
                .Append('"');
        }
    }

}
