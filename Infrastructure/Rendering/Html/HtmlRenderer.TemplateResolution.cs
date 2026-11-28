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
    /// 用图产出的部件树渲染单块：只替换模板根，槽位填充器复用该类型解析后的模板，
    /// 因此图标、标题、正文与节点身份属性的产出路径与模板渲染完全一致。
    /// </summary>
    private void RenderStructureOverride(
        MarkdownNode node,
        ElementStructureNode structure,
        StringBuilder html,
        List<DiagnosticMessage> diagnostics)
    {
        var variant = ResolveTemplateVariant(node);
        ElementTemplate? baseTemplate = node.Type == NodeType.Custom
            ? ResolveStructureTemplate(node, variant, diagnostics)
            : null;

        baseTemplate ??= ResolveBaseTemplate(node, variant);

        var template = new ElementTemplate
        {
            NodeType = node.Type,
            Variant = variant,
            Root = ToPartTemplate(structure, variant: variant),
        };

        if (baseTemplate is not null)
        {
            foreach (var slot in baseTemplate.Slots)
            {
                template.Slots[slot.Key] = slot.Value;
            }
        }

        var context = new TemplateRenderContext
        {
            Node = node,
            CurrentNode = node,
            Html = html,
            Diagnostics = diagnostics,
        };
        RenderPart(context, template.Root, template);
    }

    private PartTemplate ToPartTemplate(
        ElementStructureNode node,
        Func<MarkdownNode, string?>? extraClass = null,
        Func<MarkdownNode, string?>? extraCss = null,
        ElementTemplateVariant variant = ElementTemplateVariant.Default)
    {
        var styleCss = string.IsNullOrWhiteSpace(node.StyleCss) ? null : node.StyleCss;
        var template = CreateDeclaredPartTemplate(
            node.Part,
            // 插值原文优先：TagTemplate 非空时 Tag 应保持虚拟，由渲染期求值。
            node.TagTemplate ?? node.Tag,
            node.RawClass ?? node.Class,
            style: null,
            node.Addressable,
            node.When,
            node.WhenSource,
            node.Repeat,
            node.RepeatMax,
            node.Generator,
            node.GeneratorParams,
            node.Role,
            extraClass,
            (extraCss, styleCss) switch
            {
                (null, null) => null,
                (null, _) => _ => styleCss,
                (_, null) => extraCss,
                _ => node => extraCss(node) + styleCss,
            },
            variant: variant);

        // 引用、原文槽与重复都是“按数据产出内容”，优先于图上的固定槽内容。
        if (node.Ref is not null)
        {
            var reference = node.Ref;
            template.Content = context => WriteReferenceValue(context, reference);
        }
        else if (node.Raw)
        {
            template.Content = WriteRawContent;
        }
        else if (node.Text is not null && UserBlockStructureRules.TryParseFieldTemplate(node.Text, out var textField))
        {
            template.Content = context => WriteDeclaredTextContent(context, textField);
        }
        else if (node.Repeat is not null)
        {
            template.Content = WriteRepeatEntryContent;
        }
        else if (!string.IsNullOrEmpty(node.SlotHtml))
        {
            var slotHtml = node.SlotHtml;
            template.Content = context => context.Html.Append(slotHtml);
        }

        // 受控 URL 绑定：图路径与声明路径走同一个属性模板与同一个安全判定，
        // 属性名固定为 href/src，值在渲染期按解码后的协议白名单校验并走属性转义。
        if (node.Href is not null && UserBlockStructureRules.TryParseFieldTemplate(node.Href, out var hrefField))
        {
            template.Attributes.Add(new PartAttributeTemplate(
                UserBlockStructureRules.HrefAttribute,
                PartAttributeValueSource.DeclaredFieldUrl,
                hrefField));
        }

        if (node.Src is not null && UserBlockStructureRules.TryParseFieldTemplate(node.Src, out var srcField))
        {
            template.Attributes.Add(new PartAttributeTemplate(
                UserBlockStructureRules.SrcAttribute,
                PartAttributeValueSource.DeclaredFieldUrl,
                srcField));
            template.SelfClosing = true;
        }

        foreach (var child in node.Children)
        {
            template.Children.Add(ToPartTemplate(child, variant: variant));
        }

        return template;
    }

    private ElementTemplateVariant ResolveTemplateVariant(MarkdownNode node)
    {
        var requested = ElementTemplateVariant.Default;
        var kind = ElementKind.Resolve(node);
        var sheet = _activeStyleSheet;
        if (sheet is not null)
        {
            _activeTypeDefinitions ??= TypeDefinitionIndex.Build(sheet);
            if (_activeTypeDefinitions.TryGet(node.Type, kind, out var definition))
            {
                requested = definition.Behavior.TemplateVariant;
            }
        }

        // 变体不在白名单内时回落 Default，由页面侧给出可见提示。
        return TemplateVariantCatalog.Resolve(node.Type, kind, requested).Effective;
    }

    /// <summary>
    /// 定义声明了结构时，把声明树翻译成与内置模板同构的 <see cref="ElementTemplate"/>；
    /// 未声明结构（或净化后不可用）返回 null，由调用方回退内置模板。
    /// </summary>
    private ElementTemplate? ResolveStructureTemplate(
        MarkdownNode node,
        ElementTemplateVariant variant,
        List<DiagnosticMessage> diagnostics)
    {
        var blocks = _activeUserBlocks;
        if (blocks is null || blocks.Count == 0)
        {
            return null;
        }

        var kind = ElementKind.NormalizeToken(ElementKind.Resolve(node));
        if (kind is null || !blocks.TryGetValue(kind, out var definition))
        {
            return null;
        }

        if (ResolveGraphStructure(node, definition) is { } graphStructure)
        {
            if (!HasGraphContentSlot(graphStructure))
            {
                // 图产出的结构同样不能没有正文槽位，否则正文会凭空消失。
                diagnostics.Add(new DiagnosticMessage
                {
                    Severity = DiagnosticSeverity.Warning,
                    Code = "USER_ELEMENTS_GRAPH_NO_CONTENT",
                    Message = $"自定义元素 '{kind}' 的结构图缺少正文槽位（body/content），已回退结构声明或内置模板。",
                    Range = node.Range,
                });
            }
            else
            {
                return BuildGraphStructureTemplate(graphStructure, variant);
            }
        }

        if (definition.Structure.IsEmpty)
        {
            return null;
        }

        var sanitized = UserBlockStructureRules.Sanitize(definition.Structure).Structure;
        if (sanitized.Root is null)
        {
            return null;
        }

        if (!UserBlockStructureRules.HasContentSlot(sanitized))
        {
            // 正文槽位缺失：正文无处可放。明确回退内置模板并给出诊断，不静默丢弃正文。
            diagnostics.Add(new DiagnosticMessage
            {
                Severity = DiagnosticSeverity.Warning,
                Code = "USER_ELEMENTS_STRUCTURE_NO_CONTENT",
                Message = $"自定义元素 '{kind}' 的结构缺少正文槽位（body/content），已回退内置模板。",
                Range = node.Range,
            });
            return null;
        }

        var key = (kind, variant, UserBlockStructureRules.Describe(sanitized));
        if (_structureTemplates.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var template = BuildCustomStructureTemplate(sanitized, variant);
        _structureTemplates[key] = template;
        return template;
    }

    /// <summary>
    /// 把结构声明翻译成模板：标签/类名/层级来自定义，槽位填充器复用内置实现
    /// （图标、标题文字、正文子节点）。根部件承担节点属性与内联样式，与内置模板一致。
    /// </summary>
    /// <summary>
    /// 图产出的结构与声明结构共用同一套槽位填充器；kind 类名与强调色仍挂根上。
    /// 槽位覆盖在填充器之后注册，图里写死的槽内容优先。
    /// </summary>
    private ElementTemplate BuildGraphStructureTemplate(ElementStructureNode structure, ElementTemplateVariant variant)
    {
        var root = ToPartTemplate(
            structure,
            ResolveCustomBlockKindClass,
            node => ResolveSemanticAccentCss(node, "--cb-accent"),
            variant);

        var template = new ElementTemplate
        {
            NodeType = NodeType.Custom,
            Variant = variant,
            Root = root,
        };

        template.Slots[PartTokens.Icon] = WriteCustomBlockIcon;
        template.Slots[PartTokens.TitleText] = WriteCustomBlockTitleText;

        PartWriter contentWriter = context => RenderChildren(context.Node, context.Html, context.Diagnostics);
        template.Slots[PartTokens.Body] = contentWriter;
        template.Slots[PartTokens.Content] = contentWriter;

        return template;
    }

    /// <summary>
    /// 求值元素结构图；显式结构覆盖（画布发射）优先，且同一节点在求值途中不再二次求值。
    /// </summary>
    private ElementStructureNode? ResolveGraphStructure(MarkdownNode node, UserBlockDefinition definition)
    {
        if (_fragmentOptions.Structure is not null
            || definition.StructureGraph is not { } graph
            || _activeDocument is not { } document)
        {
            return null;
        }

        if (!ElementGraphStructureResolver.TryEnter(node))
        {
            return null;
        }

        try
        {
            return ElementGraphStructureResolver.TryResolve(document, node, graph);
        }
        finally
        {
            ElementGraphStructureResolver.Exit(node);
        }
    }

    private static bool HasGraphContentSlot(ElementStructureNode node) =>
        node.Part is PartTokens.Body or PartTokens.Content
        || node.Children.Any(HasGraphContentSlot);

    private ElementTemplate BuildCustomStructureTemplate(
        UserBlockStructure structure,
        ElementTemplateVariant variant)
    {
        var root = BuildStructurePart(structure.Root!, isRoot: true);
        var template = new ElementTemplate
        {
            NodeType = NodeType.Custom,
            Variant = variant,
            Root = root,
        };

        template.Slots[PartTokens.Icon] = WriteCustomBlockIcon;

        // 只有 title-text 是“文本槽”；title 是头部容器，只承载子部件。
        // 否则“头部里再放图标/标题文本”的结构会把标题文本重复写进容器开头。
        template.Slots[PartTokens.TitleText] = WriteCustomBlockTitleText;

        PartWriter contentWriter = context => RenderChildren(context.Node, context.Html, context.Diagnostics);
        template.Slots[PartTokens.Body] = contentWriter;
        template.Slots[PartTokens.Content] = contentWriter;

        return template;
    }

    private ElementTemplate? ResolveBuiltInDefinitionTemplate(
        MarkdownNode node,
        ElementTemplateVariant variant)
    {
        if (_activeDocument is not { } document || document.EffectiveUserBlockDefinitions.Count == 0)
        {
            return null;
        }

        var typeName = node.Type.ToString();
        foreach (var definition in document.EffectiveUserBlockDefinitions)
        {
            if (!string.Equals(definition.AppliesTo, typeName, StringComparison.Ordinal)
                || definition.Structure?.Root is not { } rootPart)
            {
                continue;
            }

            // 选择器只按“已声明属性是否存在”选结构，不做类型判断：
            // admonition:present/absent 决定这条定义对当前节点是否适用。
            if (definition.Selector is { } selector
                && !SelectorMatches(selector, node))
            {
                continue;
            }

            var root = BuildStructurePart(rootPart, isRoot: true);

            var template = new ElementTemplate
            {
                NodeType = node.Type,
                Variant = variant,
                Root = root,
                RenderEnabled = definition.RenderEnabled ?? true,
                StructureKey = string.Equals(definition.StructureKey, "poem", StringComparison.Ordinal)
                    ? ElementStructureKey.Poem
                    : ElementStructureKey.None,
            };

            // 槽位写入器沿用该类型的内置模板：重写只换结构，不换“标题/正文/图标”的语义。
            if (ResolveBaseTemplate(node, variant) is { } baseTemplate)
            {
                foreach (var slot in baseTemplate.Slots)
                {
                    template.Slots[slot.Key] = slot.Value;
                }
            }

            // 根部既没写内容槽也没有子部件时，按内置容器语义渲染子节点——与 M(...) 的默认内容一致；
            // 有子部件时正文由子部件承载，不能再叠一层 RenderChildren，否则正文会重复。
            if (root.Content is null && !root.SelfClosing && root.Children.Count == 0)
            {
                root.Content = context => RenderChildren(context.Node, context.Html, context.Diagnostics);
            }

            return template;
        }

        return null;
    }

    /// <summary>选择器求值：目前只有 admonition:present/absent。</summary>
    private static bool SelectorMatches(string selector, MarkdownNode node) => selector switch
    {
        "admonition:present" => node.Attributes.ContainsKey("admonition"),
        "admonition:absent" => !node.Attributes.ContainsKey("admonition"),
        "none" => true,
        _ => false,
    };

    private PartTemplate BuildStructurePart(
        UserBlockPart part,
        bool isRoot,
        bool customKind = true,
        ElementTemplateVariant variant = ElementTemplateVariant.Default)
    {
        var template = CreateDeclaredPartTemplate(
            part.Part,
            part.Tag,
            part.Class,
            part.Style,
            part.Addressable,
            part.When,
            part.WhenSource,
            part.Repeat,
            part.RepeatMax,
            part.Generator,
            part.GeneratorParams,
            ResolveDeclaredPartRole(part, isRoot),
            // kind 类名与强调色变量仍挂在根上：kind 级样式/图标作用域不因换结构而失效。
            isRoot && customKind ? ResolveCustomBlockKindClass : null,
            isRoot && customKind ? node => ResolveSemanticAccentCss(node, "--cb-accent") : null,
            part.Content,
            part.Css,
            part.ClassRecipe,
            part.TagCondition,
            part.AttributesAfterIdentity,
            part.SourceCondition,
            part.ChildCollection,
            part.EmitWhenCollection,
            part.EmptyCollection,
            part.EmitNodeIdentity,
            part.SelfClosing,
            part.SuppressNodeStyle,
            part.EmitNodeStyle,
            part.EmitNone,
            part.Attributes,
            variant);

        // 引用值替换内容，因此引用部件是叶子；原文槽把块源文本转义写入；
        // 重复部件按当前项写内容。三者都由定义字段驱动，不按 kind/槽位名分派。
        if (part.Ref is not null)
        {
            var reference = part.Ref;
            template.Content = context => WriteReferenceValue(context, reference);
        }
        else if (part.Raw)
        {
            template.Content = WriteRawContent;
        }
        else if (part.Text is not null && UserBlockStructureRules.TryParseFieldTemplate(part.Text, out var textField))
        {
            template.Content = context => WriteDeclaredTextContent(context, textField);
        }
        else if (part.Repeat is not null && part.Content is null)
        {
            template.Content = WriteRepeatEntryContent;
        }

        // 受控 URL 绑定：只把定义里的 {field} 翻译成“已声明字段”来源，
        // 属性名固定为 href/src，值在渲染期按解码后的协议白名单校验并走属性转义。
        if (part.Href is not null && UserBlockStructureRules.TryParseFieldTemplate(part.Href, out var hrefField))
        {
            template.Attributes.Add(new PartAttributeTemplate(
                UserBlockStructureRules.HrefAttribute,
                PartAttributeValueSource.DeclaredFieldUrl,
                hrefField));
        }

        if (part.Src is not null && UserBlockStructureRules.TryParseFieldTemplate(part.Src, out var srcField))
        {
            template.Attributes.Add(new PartAttributeTemplate(
                UserBlockStructureRules.SrcAttribute,
                PartAttributeValueSource.DeclaredFieldUrl,
                srcField));
            template.SelfClosing = true;
        }

        foreach (var child in part.Children)
        {
            template.Children.Add(BuildStructurePart(child, isRoot: false, variant: variant));
        }

        return template;
    }

    /// <summary>
    /// v2 字段的唯一构造入口：定义声明路径与图结构路径都走这里，
    /// 保证两边的标签插值、条件类名、when、repeat、generator 语义逐字一致。
    /// </summary>
    private PartTemplate CreateDeclaredPartTemplate(
        string part,
        string? tag,
        string? rawClass,
        string? style,
        bool addressable,
        string? when,
        string? whenSource,
        string? repeat,
        int repeatMax,
        string? generator,
        string? generatorParams,
        ElementPartRole role,
        Func<MarkdownNode, string?>? extraClass,
        Func<MarkdownNode, string?>? extraCss,
        string? content = null,
        string? css = null,
        string? classRecipe = null,
        string? tagCondition = null,
        bool attributesAfterIdentity = false,
        string? sourceCondition = null,
        string? childCollection = null,
        string? emitWhenCollection = null,
        string? emptyCollection = null,
        bool emitNodeIdentity = true,
        bool selfClosing = false,
        bool suppressNodeStyle = false,
        bool emitNodeStyle = false,
        bool emitNone = false,
        IReadOnlyList<UserBlockPartAttribute>? attributes = null,
        ElementTemplateVariant variant = ElementTemplateVariant.Default)
    {
        var isTagExpression = UserBlockStructureRules.IsTagExpression(tag);
        var resolvedExtraCss = ComposeExtraCss(extraCss, css);
        var resolvedExtraClass = ComposeExtraClass(extraClass, classRecipe, variant);
        var template = new PartTemplate
        {
            Part = part,
            // 标签插值在渲染期按块属性展开；展开不出来时按虚拟部件处理，
            // 绝不把 "{field}" 写进 HTML 标签位。
            Tag = isTagExpression ? null : tag,
            TagTemplate = isTagExpression ? node => ResolveDeclaredTag(tag!, node) : null,
            // 条件类名在渲染期求值；静态 token 同时保留在 Class 里供快照/绑定使用。
            Class = UserBlockStructureRules.StripConditionalClasses(rawClass),
            ConditionalClass = HasConditionalClassTokens(rawClass)
                ? node => ResolveDeclaredClass(rawClass, node)
                : null,
            Style = style,
            Addressable = addressable,
            EmitCondition = BuildWhenCondition(when),
            WhenSource = whenSource,
            RepeatCollection = repeat,
            RepeatMax = repeatMax,
            Generator = generator,
            GeneratorParams = generatorParams,
            Role = role,
            ExtraClass = resolvedExtraClass,
            ExtraCss = resolvedExtraCss,
            Emit = emitNone ? PartEmitMode.None : PartEmitMode.Emit,
            AttributesAfterIdentity = attributesAfterIdentity,
            SourceCondition = ResolveSourceCondition(sourceCondition),
            ChildCollection = childCollection,
            EmitWhenCollection = emitWhenCollection,
            EmptyCollectionHtml = emptyCollection is null ? null : ResolveEmptyCollection(emptyCollection),
        };

        ApplyDeclaredPrimitives(
            template,
            content,
            tagCondition,
            emitNodeIdentity,
            selfClosing,
            suppressNodeStyle,
            emitNodeStyle,
            attributes);
        return template;
    }

    /// <summary>来源子节点条件名 → 固定枚举；缺省 always（无约束）。</summary>
    private static PartSourceCondition ResolveSourceCondition(string? name) => name switch
    {
        "poem-title" => PartSourceCondition.PoemTitle,
        "poem-author" => PartSourceCondition.PoemAuthor,
        "poem-dynasty" => PartSourceCondition.PoemDynasty,
        "poem-form" => PartSourceCondition.PoemForm,
        "poem-source" => PartSourceCondition.PoemSource,
        "poem-note" => PartSourceCondition.PoemNote,
        "poem-header" => PartSourceCondition.PoemHeader,
        "poem-author-line" => PartSourceCondition.PoemAuthorLine,
        "poem-source-and-note" => PartSourceCondition.PoemSourceAndNote,
        _ => PartSourceCondition.Always,
    };

    /// <summary>空集合占位名 → 固定 HTML 片段；字面量只在代码里，定义只写名字。</summary>
    private static string? ResolveEmptyCollection(string name) => name switch
    {
        "timeline-empty" => "<div class=\"md-tl-empty\">在 @@ 行添加时间节点，空行后书写正文</div>",
        _ => null,
    };

    /// <summary>部件角色：定义声明优先，缺省按部件名推导。</summary>
    private ElementPartRole ResolveDeclaredPartRole(UserBlockPart part, bool isRoot)
    {
        if (isRoot)
        {
            return ElementPartRole.Root;
        }

        if (part.Role is not null
            && Enum.TryParse<ElementPartRole>(part.Role, ignoreCase: true, out var declared)
            && Enum.IsDefined(declared))
        {
            return declared;
        }

        return ResolveStructurePartRole(part.Part);
    }

    private Func<MarkdownNode, string?>? ComposeExtraCss(
        Func<MarkdownNode, string?>? existing,
        string? recipe)
    {
        var added = recipe is null ? null : ResolveCssRecipe(recipe);
        if (added is null)
        {
            return existing;
        }

        return existing is null ? added : node => existing(node) + added(node);
    }

    private Func<MarkdownNode, string?>? ComposeExtraClass(
        Func<MarkdownNode, string?>? existing,
        string? recipe,
        ElementTemplateVariant variant)
    {
        var added = recipe is null ? null : ResolveClassRecipe(recipe, variant);
        if (added is null)
        {
            return existing;
        }

        return existing is null
            ? added
            : node =>
            {
                var head = existing(node);
                var tail = added(node);
                return head is null || head.Length == 0
                    ? tail
                    : tail is null || tail.Length == 0
                        ? head
                        : head + " " + tail;
            };
    }

    /// <summary>
    /// schema v3 原语的唯一落地处：定义只写注册表里的名字与标志，
    /// 写入器/配方实现留在代码，两侧（定义路径与图路径）共用同一份映射。
    /// </summary>
    private void ApplyDeclaredPrimitives(
        PartTemplate template,
        string? content,
        string? tagCondition,
        bool emitNodeIdentity,
        bool selfClosing,
        bool suppressNodeStyle,
        bool emitNodeStyle,
        IReadOnlyList<UserBlockPartAttribute>? attributes)
    {
        if (content is not null && ResolveNamedContentWriter(content) is { } writer)
        {
            template.Content = writer;
        }

        if (string.Equals(tagCondition, "inline-style", StringComparison.Ordinal))
        {
            template.TagCondition = PartTagCondition.HasInlineStyle;
        }

        if (!emitNodeIdentity)
        {
            template.EmitNodeIdentity = false;
        }

        if (selfClosing)
        {
            template.SelfClosing = true;
        }

        if (suppressNodeStyle)
        {
            template.SuppressNodeStyle = true;
        }

        if (emitNodeStyle)
        {
            template.EmitNodeStyle = true;
        }

        if (attributes is { Count: > 0 })
        {
            foreach (var binding in attributes)
            {
                if (TryMapBoundAttribute(binding) is { } attributeTemplate)
                {
                    template.Attributes.Add(attributeTemplate);
                }
            }
        }
    }

    /// <summary>命名内容槽 → 写入器。名字是封闭集合，取值由结构校验保证。</summary>
    private PartWriter? ResolveNamedContentWriter(string name) => name switch
    {
        "inline" => WriteInlineContent,
        "text" => context => AppendEncoded(context.Html, context.Node.Text),
        "code-block" => WriteCodeBlockText,
        "tight-children" => context => RenderTightContainerChildren(context.Node, context.Html, context.Diagnostics),
        "children" => context => RenderChildren(context.Node, context.Html, context.Diagnostics),
        "link" => WriteLinkContent,
        "footnote-label" => WriteFootnoteLabel,
        "backref-icon" => context => context.Html.Append('↩'),
        "space" => context => context.Html.Append(' '),
        "task-list" => WriteTaskListItemContent,
        "nothing" => _ => { },
        "current-node-text" => WriteCurrentNodeText,
        "timeline-time" => WriteTimelineTime,
        "repeat-item" => static context => AppendEncoded(context.Html, context.RepeatItem ?? string.Empty),
        "poem-meta-break" => static context => context.Html.Append("<br class=\"poem-meta-break\"/>"),
        "admonition-icon" => WriteAdmonitionIcon,
        "admonition-title-text" => WriteAdmonitionTitleText,
        "collapse-title" => WriteCollapseTitle,
        "custom-block-icon" => WriteCustomBlockIcon,
        _ => null,
    };

    /// <summary>命名内联样式配方 → 按块求值的 CSS 片段。</summary>
    private Func<MarkdownNode, string?>? ResolveCssRecipe(string name) => name switch
    {
        "align-block" => node => ResolveReplacedAlignmentCss(node, forceBlockDisplay: true),
        "align-inline" => node => ResolveReplacedAlignmentCss(node, forceBlockDisplay: false),
        "table-row-vars" => BuildTableRowCascadeVars,
        "cell-align" => node =>
            node.Attributes.TryGetValue("column-align", out var align) && !string.IsNullOrEmpty(align)
                ? "text-align: " + align + ";"
                : null,
        "math-vars" => BuildMathStyleVars,
        "matrix-vars" => node => BuildMatrixExtraCss(node, CountMatrixColumns(CollectMatrixRows(node))),
        "anchor-matrix-vars" => BuildAnchorMatrixVars,
        "accent-adm" => node => ResolveSemanticAccentCss(node, "--adm-accent"),
        "accent-cb" => node => ResolveSemanticAccentCss(node, "--cb-accent"),
        "timeline-vars" => BuildTimelineStyleVars,
        _ => null,
    };

    /// <summary>命名条件类名配方 → 按块求值的类名片段；需要档位的配方按 <paramref name="variant"/> 求值。</summary>
    private Func<MarkdownNode, string?>? ResolveClassRecipe(string name, ElementTemplateVariant variant) => name switch
    {
        "language" => ResolveLanguageClass,
        "kind" => ResolveCustomBlockKindClass,
        "mermaid-state" => node => node.Attributes.ContainsKey(MarkdownAttributes.Unclosed) ? "mermaid-pending" : null,
        "matrix-state" => node => node.Attributes.ContainsKey(MarkdownAttributes.Unclosed) ? "image-matrix-pending" : null,
        "qrcode-state" => ResolveQrCodeStateClass,
        "radar-state" => ResolveRadarStateClass,
        "poem-state" => node => node.Attributes.ContainsKey(MarkdownAttributes.Unclosed) ? "poem-pending" : null,
        "timeline-time-state" => node => string.IsNullOrEmpty(GetAttribute(node, "timeline-time"))
            ? "md-tl-time-empty"
            : null,
        "admonition-kind" => node => ResolveAdmonitionKind(
            node.Attributes.GetValueOrDefault("admonition") ?? string.Empty),
        "kind-minimal" => node => ResolveCustomBlockKindClass(node) + " custom-block-minimal",
        "timeline-layout" => node => BuildTimelineVariantClass(node, variant),
        "collapse-state" => node => node.Attributes.ContainsKey(MarkdownAttributes.Unclosed) ? "md-block-pending" : null,
        "tocpic-state" => node => node.Attributes.ContainsKey(MarkdownAttributes.Unclosed) ? "md-block-pending" : null,
        "color-block-state" => node => node.Attributes.ContainsKey(MarkdownAttributes.Unclosed) ? "md-block-pending" : null,
        "divider-line-state" => node => string.Equals(
            GetAttribute(node, DividerSyntax.LineAttribute),
            DividerSyntax.LineDashed,
            StringComparison.OrdinalIgnoreCase)
            ? "md-divider--dashed"
            : null,
        _ => null,
    };

    /// <summary>显式属性绑定 → 属性模板。取值器是封闭枚举，名字与来源已在结构校验里过白名单。</summary>
    private static PartAttributeTemplate? TryMapBoundAttribute(UserBlockPartAttribute binding)
    {
        var (source, value) = binding.Source switch
        {
            "node-text" => (PartAttributeValueSource.NodeText, (string?)null),
            "node:anchor" => (PartAttributeValueSource.NodeAttribute, "anchor"),
            "node:id" => (PartAttributeValueSource.NodeAttribute, "id"),
            "node:href:backlink" => (PartAttributeValueSource.NodeAttribute, "href"),
            "node:timeline-side-effective" => (PartAttributeValueSource.NodeAttribute, "timeline-side-effective"),
            "node:slug" => (PartAttributeValueSource.NodeAttribute, "slug"),
            "node:anchor-index" => (PartAttributeValueSource.NodeAttribute, "anchor-index"),
            // 折叠块默认展开：布尔存在型属性，命中时输出裸 open。
            "presence:collapse-open" => (PartAttributeValueSource.NodeAttributePresence, "collapse-open"),
            "node:url:link" => (PartAttributeValueSource.DeclaredFieldUrl, "url"),
            // 图片走内置的 image 策略（允许 data:image），与用户定义的元素绑定同一口径。
            "node:url:image" => (PartAttributeValueSource.NodeAttribute, "url"),
            "ref:target" => (PartAttributeValueSource.RefTarget, null),
            "ref:backref-href" => (PartAttributeValueSource.RefBackrefHref, null),
            "ref:backref-item" => (PartAttributeValueSource.RefBackrefItem, null),
            "ref:backref-title" => (PartAttributeValueSource.RefBackrefTitle, null),
            "ref:backref-aria-label" => (PartAttributeValueSource.RefBackrefAriaLabel, null),
            _ => (PartAttributeValueSource.Constant, (string?)null),
        };

        var literal = binding.Source.StartsWith("literal:", StringComparison.Ordinal)
            ? binding.Source["literal:".Length..]
            : value;

        // 受控 URL 绑定必须带上对应的安全策略，否则 image 绑定会退化成受限的通用 URL 校验。
        var policy = binding.Source switch
        {
            "node:url:link" => "link",
            "node:url:image" => "image",
            "node:href:backlink" => "backlink",
            "ref:backref-href" => "backlink",
            _ => null,
        };

        return new PartAttributeTemplate(binding.Name, source, literal, policy);
    }

    /// <summary>
    /// 按节点已声明字段求值标签插值；字段缺失或展开后不在标签白名单内时返回 null（按虚拟部件处理）。
    /// </summary>
    private static string? ResolveDeclaredTag(string tag, MarkdownNode node)
    {
        if (!UserBlockStructureRules.TryGetTagField(tag, out var field))
        {
            return null;
        }

        var value = ResolveDeclaredField(node, field);
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        UserBlockStructureRules.TryGetTagPrefix(tag, out var prefix);
        var expanded = prefix + value;
        return UserBlockStructureRules.TryNormalizeTag(expanded, out var normalized)
               && !UserBlockStructureRules.IsTagExpression(normalized)
            ? normalized
            : null;
    }

    /// <summary>
    /// 只读字段求值：先取节点已声明的属性（定义声明的枚举字段），
    /// 再回落到内置派生字段。两条来源都不成立时返回 null，绝不猜测。
    /// </summary>
    private static string? ResolveDeclaredField(MarkdownNode node, string field)
    {
        if (node.Attributes.TryGetValue(field, out var declared)
            && !string.IsNullOrWhiteSpace(declared))
        {
            return declared.Trim();
        }

        foreach (var pair in node.Attributes)
        {
            if (string.Equals(pair.Key, field, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(pair.Value))
            {
                return pair.Value.Trim();
            }
        }

        return ResolveDerivedField(node, field);
    }

    /// <summary>部件条件：只做“字段值是否等于声明值”的相等判断，字段缺失视为不成立。</summary>
    private static Func<MarkdownNode, bool>? BuildWhenCondition(string? when)
    {
        if (when is null || !UserBlockStructureRules.TryParseWhen(when, out var field, out var expected))
        {
            return null;
        }

        return node => string.Equals(
            ResolveDeclaredField(node, field),
            expected,
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasConditionalClassTokens(string? className)
    {
        foreach (var token in UserBlockStructureRules.EnumerateClassTokens(className))
        {
            if (UserBlockStructureRules.TrySplitConditionalClassToken(token, out _, out var condition)
                && condition.Length > 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 条件类名求值：按声明顺序输出无条件 token 与命中条件的 token；
    /// 条件不成立时该 token 整条跳过，绝不把条件文法写进 class 字节。
    /// </summary>
    private static string? ResolveDeclaredClass(string? className, MarkdownNode node)
    {
        var tokens = new List<string>();
        foreach (var token in UserBlockStructureRules.EnumerateClassTokens(className))
        {
            if (!UserBlockStructureRules.TrySplitConditionalClassToken(token, out var name, out var condition)
                || condition.Length == 0)
            {
                tokens.Add(token);
                continue;
            }

            if (UserBlockStructureRules.TryParseWhen(condition, out var field, out var expected)
                && string.Equals(
                    ResolveDeclaredField(node, field),
                    expected,
                    StringComparison.OrdinalIgnoreCase))
            {
                tokens.Add(name);
            }
        }

        return tokens.Count == 0 ? null : string.Join(' ', tokens);
    }

    /// <summary>槽位 token → 部件角色；角色只决定“是否写得进节点属性/样式”，不改变填充器。</summary>
    private static ElementPartRole ResolveStructurePartRole(string part) => part switch
    {
        PartTokens.Icon => ElementPartRole.Icon,
        PartTokens.Title => ElementPartRole.Header,
        PartTokens.TitleText => ElementPartRole.Title,
        PartTokens.Body or PartTokens.Content => ElementPartRole.Content,
        PartTokens.Footer => ElementPartRole.Tail,
        PartTokens.Badge or PartTokens.Meta => ElementPartRole.Meta,
        _ => ElementPartRole.Wrapper,
    };

    /// <summary>用户元素定义索引：键为定义 Id（即节点 custom-kind），重复 Id 保留首条。</summary>
    private static IReadOnlyDictionary<string, UserBlockDefinition> BuildUserBlockIndex(
        IReadOnlyList<UserBlockDefinition>? definitions)
    {
        var index = new Dictionary<string, UserBlockDefinition>(StringComparer.Ordinal);
        if (definitions is null)
        {
            return index;
        }

        foreach (var definition in definitions)
        {
            index.TryAdd(definition.Id, definition);
        }

        return index;
    }

    /// <summary>当前渲染的整篇文档的引用索引；首次使用时建立，渲染结束随文档状态一起丢弃。</summary>
    private DocumentRefIndex? CurrentDocumentRefIndex()
    {
        if (_activeDocument is null)
        {
            return null;
        }

        return _documentRefIndex ??= DocumentRefIndex.Build(_activeDocument.Root);
    }

    /// <summary>节点的结构声明是否使用引用字段；用于让引用派生值参与块签名。</summary>
    private bool NodeStructureUsesRef(MarkdownNode node)
    {
        if (_activeUserBlocks is null)
        {
            return false;
        }

        var kind = ElementKind.NormalizeToken(ElementKind.Resolve(node));
        if (kind is null || !_activeUserBlocks.TryGetValue(kind, out var definition))
        {
            return false;
        }

        if (_structureUsesRef is null)
        {
            _structureUsesRef = new Dictionary<string, bool>(StringComparer.Ordinal);
        }

        if (!_structureUsesRef.TryGetValue(kind, out var usesRef))
        {
            // 声明与结构图都算：画布可能只改图常量，不回写结构声明。
            usesRef = StructureUsesRef(definition.Structure.Root)
                || GraphStructureUsesRef(definition.StructureGraph);
            _structureUsesRef[kind] = usesRef;
        }

        return usesRef;
    }

    private static bool StructureUsesRef(UserBlockPart? part) =>
        part is not null
        && (part.Ref is not null || part.Children.Any(StructureUsesRef));

    /// <summary>结构图常量里的部件树是否使用 ref；没有结构常量时视为不使用。</summary>
    private static bool GraphStructureUsesRef(NodeGraph? graph)
    {
        var constant = graph?
            .FindNode(NodeGraphMigration.TemplateNodeId)?
            .FindInput(ElementDefinitionGraphCodec.StructurePort)?
            .Constant;
        if (constant is not { Kind: GraphValueKind.PartTree } || string.IsNullOrEmpty(constant.Raw))
        {
            return false;
        }

        var value = UserBlockStructureGraph.ToValue(constant.Raw);
        return !value.IsNone && PartsUseRef(value.AsParts());
    }

    private static bool PartsUseRef(IReadOnlyList<GraphPart> parts) =>
        parts.Any(part => part.Ref is not null || PartsUseRef(part.Children));

    /// <summary>
    /// 按“类型 + kind”取类型级定义：带 kind 的定义优先，其次同类型未限定定义。
    /// 渲染器、检查器与指纹共用这一处优先级，不许各自 FirstOrDefault。
    /// </summary>
    public static StyleDefinition? ResolveTypeDefinition(StyleSheet sheet, NodeType type, string? kind)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        var index = TypeDefinitionIndex.Build(sheet);
        return index.TryGet(type, kind, out var definition) ? definition : null;
    }

}
