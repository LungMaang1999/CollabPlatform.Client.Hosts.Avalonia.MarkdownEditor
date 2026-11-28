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

internal sealed partial class HtmlRenderer : IDocumentRenderer, IIncrementalPreviewRenderer
{
    private static readonly HashSet<string> AllowedUriSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "http", "https", "mailto", "tel"
    };

    private static readonly Regex UnsafeUriCharRegex = new(@"[\u0000-\u001F\u007F\s]", RegexOptions.Compiled);

    private static readonly char[] LanguageSeparators = { ' ', '\t' };

    private readonly IStyleResolver _styleResolver;
    private readonly ICssStyleBuilder _cssStyleBuilder;
    private readonly AdmonitionIconOptions _iconOptions;
    private readonly NodeStyle? _defaultStyle;

    // 模板注册表从第一天起按 (NodeType, Variant) 建键，避免后续从单变体回改。
    private readonly Dictionary<(NodeType NodeType, ElementTemplateVariant Variant), ElementTemplate> _templates = new();

    // 属性驱动的结构变体：只有显式声明选择器的类型才会命中，未声明的类型完全不受影响。
    // 键 = 类型 + 固定选择键；值 = “缺少该属性时是否回落到按请求变体的模板”。
    private readonly Dictionary<NodeType, TemplateSelectorBinding> _templateSelectors = new();

    // 选择器命中的结构；键 = 类型 + 匹配结果（仅存在/缺失两种）+ 变体。
    // 变体只改外形：同一匹配下缺某个变体时沿用 Default 变体的结构（与历史单模板行为一致）。
    private readonly Dictionary<(NodeType NodeType, TemplateSelectorMatch Match, ElementTemplateVariant Variant), ElementTemplate> _selectedTemplates = new();

    // 命名生成器注册表：渲染路径只按名字取算法，不出现按 NodeType 的分派。
    private readonly Dictionary<string, PartGenerator> _generators = new(StringComparer.Ordinal);

    private sealed record TemplateSelectorBinding(
        TemplateSelectorKey Key,
        TemplateSelectorMatch FallbackMatch);

    // 自定义元素的结构模板缓存：键为 (kind, 变体, 结构规范串)。
    // 结构规范串是纯内容键，因此“定义换了个实例但内容相同”不会重复构建。
    private readonly Dictionary<(string Kind, ElementTemplateVariant Variant, string Structure), ElementTemplate> _structureTemplates = new();

    // 渲染期间挂载当前文档的样式表与用户元素定义，供变体解析与结构渲染使用；渲染是同步的，结束后恢复。
    private StyleSheet? _activeStyleSheet;
    private TypeDefinitionIndex? _activeTypeDefinitions;
    private IReadOnlyDictionary<string, UserBlockDefinition>? _activeUserBlocks;

    // kind → 结构（声明或结构图）是否使用 ref；随文档状态重建，避免每个块重复解析结构图常量。
    private Dictionary<string, bool>? _structureUsesRef;
    private MarkdownDocument? _activeDocument;
    private IconConfig _activeIcons = IconConfig.Default;
    private RenderFragmentOptions _fragmentOptions = RenderFragmentOptions.None;

    /// <summary>
    /// 引用索引：整份文档渲染期间建立一次，键为节点 Id。范围是“本次渲染的整篇文档”，
    /// 渲染结束即丢弃；下一次渲染（含单块渲染）重建，因此文档树或定义变化自然失效。
    /// 索引只读节点已生效的属性与 kind，不写回节点。
    /// </summary>
    private DocumentRefIndex? _documentRefIndex;


    /// <summary>结构覆盖只作用于单块渲染的目标节点，子节点仍按各自模板渲染。</summary>
    private MarkdownNode? _structureOverrideNode;
    private ElementDefinitionInputStamp? _definitionStamp;
    private ElementDefinitionFingerprintSet? _definitionSet;
    private MarkdownNode? _kindScopeWitness;

    public HtmlRenderer(
        IStyleResolver styleResolver,
        ICssStyleBuilder? cssStyleBuilder = null,
        AdmonitionIconOptions? iconOptions = null,
        NodeStyle? defaultStyle = null)
    {
        _styleResolver = styleResolver ?? throw new ArgumentNullException(nameof(styleResolver));
        _cssStyleBuilder = cssStyleBuilder ?? new ExportingCssStyleBuilder();
        _iconOptions = iconOptions ?? new AdmonitionIconOptions();
        _defaultStyle = defaultStyle;

        RegisterGenerators();
        RegisterTemplates();
    }

    /// <summary>
    /// 生成算法注册表。键固定为 <c>UserBlockStructure</c> 中的生成器名；
    /// 算法只写内容与生成属性，不接管标签/class/节点身份。
    /// </summary>
    private void RegisterGenerators()
    {
        _generators["math"] = WriteMathGenerator;
        _generators["mermaid"] = WriteMermaidGenerator;
        _generators["image-matrix"] = WriteImageMatrixGenerator;
        _generators["qrcode"] = WriteQrCodeGenerator;
        _generators["radar"] = WriteRadarGenerator;
        _generators["code-highlight"] = WriteCodeHighlightGenerator;
        _generators["color-chip"] = WriteColorChipGenerator;
        _generators["color-block"] = WriteColorBlockGenerator;
        _generators["anchor-matrix"] = WriteAnchorMatrixGenerator;
    }

    public RenderResult Render(MarkdownDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        var icons = _iconOptions.Snapshot();
        var definitions = GetDefinitions(document);
        var hasKindScopedElements = HasKindScopedElements(document.Root);
        var ctx = RenderCore(document, assembleHtml: true, icons, definitions, hasKindScopedElements);

        // 任何全量渲染都重建增量基线：补丁必须以一份完整 DOM 为起点。
        lock (_blockCacheGate)
        {
            _baseline = new IncrementalBaseline
            {
                Epoch = ctx.Epoch,
                OrderedIds = ctx.OrderedIds
            };
            _forceFullNext = false;
        }

        LastBlockCacheStats = ctx.Counters;
        return new RenderResult(ctx.Html!.ToString(), ctx.Diagnostics);
    }

    /// <summary>最近一次 Render 的块缓存命中情况（供性能验证/基准测试读取）。</summary>
    internal BlockCounters LastBlockCacheStats { get; private set; }

    /// <summary>最近一次 RenderIncremental 的补丁统计（供基准测试读取）。</summary>
    internal IncrementalCounters LastIncrementalStats { get; private set; }

    internal readonly record struct BlockCounters(int Total, int FromCache, int MemoHits, int MemoMisses)
    {
        public double HitRate => Total == 0 ? 0 : (double)FromCache / Total;
    }

    internal readonly record struct IncrementalCounters(
        int MemoHits, int MemoMisses, int Ops, long PayloadChars, bool FullFallback);

    private const double PatchMaxOpRatio = 0.5;
    private const double PatchMaxPayloadRatio = 0.5;
    private const int EstimatedOpOverhead = 32;

    // 缓存纪元只由“对整篇都生效的输入”决定：文档级定义指纹 + 图标配置内容指纹。
    // 类型/命名样式等局部定义不再进纪元，而是折叠进各自块的签名，实现“改一处只失效相关块”。
    // 两者都用内容指纹而非递增计数器，重复下发同一配置（顺序/次数不同）不会改变签名。
    private readonly record struct CacheEpoch(string DocumentDefinitionFingerprint, string IconFingerprint)
    {
        public string Prefix { get; } =
            string.Concat(DocumentDefinitionFingerprint, "|", IconFingerprint, "|");
    }

    private sealed record BlockEntry(
        string Signature,
        string Html,
        MarkdownNode Node,
        CacheEpoch Epoch,
        string DefinitionStamp,
        long StyleRevision,
        string IconStamp,
        // 依赖全文档标题大纲的块（如锚点矩阵）必须记住上一帧的大纲戳：
        // 大纲变化时即便自身子树没变也要重渲染，不能靠签名或前缀复用来判定。
        string OutlineStamp);

    private sealed class IncrementalBaseline
    {
        public required CacheEpoch Epoch { get; init; }
        public required List<string> OrderedIds { get; init; }
    }

    private sealed class FrameBlock
    {
        public required string Id { get; init; }
        public required string Fragment { get; init; }
        public required string Signature { get; init; }
        public required MarkdownNode Node { get; init; }
        public string? PreviousSignature { get; init; }
        public bool SignatureChanged =>
            PreviousSignature is null || !string.Equals(PreviousSignature, Signature, StringComparison.Ordinal);
    }

    private sealed class RenderContext
    {
        public required CacheEpoch Epoch { get; init; }
        public required ElementDefinitionFingerprintSet Definitions { get; init; }
        public required IconConfig Icons { get; init; }

        /// <summary>true 时图标不进纪元，改由每个块折叠自己用到的字形。</summary>
        public required bool ScopeIconsPerBlock { get; init; }
        public required long StyleRevision { get; init; }
        public required List<DiagnosticMessage> Diagnostics { get; init; }
        public required bool AssembleHtml { get; init; }
        public StringBuilder? Html { get; set; }
        public HashSet<string> LiveIds { get; } = new(StringComparer.Ordinal);
        public List<string> OrderedIds { get; } = new();
        public List<FrameBlock> FrameBlocks { get; } = new();
        public BlockCounters Counters { get; set; }
        public bool SawNonCacheableBlock { get; set; }

        /// <summary>整篇标题大纲的规范串：只为一帧内出现“大纲派生块”时懒计算一次。</summary>
        public string? OutlineStamp { get; set; }
    }

    private readonly object _blockCacheGate = new();
    private readonly Dictionary<string, BlockEntry> _blockCache = new(StringComparer.Ordinal);
    private IncrementalBaseline? _baseline;
    private PrefixFrame? _prefixFrame;
    private PrefixFrame? _reuseFrame;
    private int _prefixCursor;
    private bool _prefixOpen;
    private bool _forceFullNext;

    private RenderContext RenderCore(
        MarkdownDocument document,
        bool assembleHtml,
        IconConfig icons,
        ElementDefinitionFingerprintSet definitions,
        bool hasKindScopedElements)
    {
        var ctx = CreateContext(document, assembleHtml, icons, definitions, hasKindScopedElements);
        BeginPrefixReuse(document, ctx);

        // 模板变体与图标快照都来自当前文档/当前配置；渲染同步执行，结束后恢复外层状态。
        ExecuteWithDocumentState(document, icons, () =>
        {
            ctx.Html?.AppendLine("<article class=\"markdown-document\">");
            RenderBlockBoundaries(document.Root, ctx);
            ctx.Html?.AppendLine("</article>");
        });

        SweepStaleBlockFragments(ctx.LiveIds);
        PublishPrefixFrame(document, ctx);
        return ctx;
    }

    /// <summary>
    /// 挂载“当前文档的样式表 / 类型定义 / 用户元素定义 / 图标快照”，执行完恢复。
    /// 整篇渲染、单块渲染与模板描述都走这一处，避免各自挂一半状态。
    /// </summary>
    private void ExecuteWithDocumentState(MarkdownDocument document, IconConfig icons, Action action)
    {
        var previousSheet = _activeStyleSheet;
        var previousDefinitions = _activeTypeDefinitions;
        var previousUserBlocks = _activeUserBlocks;
        var previousDocument = _activeDocument;
        var previousIcons = _activeIcons;
        var previousRefIndex = _documentRefIndex;
        var previousStructureUsesRef = _structureUsesRef;
        _activeStyleSheet = document.StyleSheet;
        _activeTypeDefinitions = null;
        _activeUserBlocks = BuildUserBlockIndex(document.EffectiveUserBlockDefinitions);
        _activeDocument = document;
        _activeIcons = icons;
        _documentRefIndex = null;
        _structureUsesRef = null;

        try
        {
            action();
        }
        finally
        {
            _activeStyleSheet = previousSheet;
            _activeTypeDefinitions = previousDefinitions;
            _activeUserBlocks = previousUserBlocks;
            _activeDocument = previousDocument;
            _activeIcons = previousIcons;
            _documentRefIndex = previousRefIndex;
            _structureUsesRef = previousStructureUsesRef;
        }
    }

    /// <summary>
    /// 渲染单个块，与整篇渲染共用同一套样式/模板/图标/结构/签名。
    /// 供画布检查器等“只要一个节点 HTML”的调用方使用，杜绝第二套求值。
    /// </summary>
    public string RenderFragment(MarkdownDocument document, MarkdownNode node) =>
        RenderFragment(document, node, RenderFragmentOptions.None);

    /// <summary>
    /// 渲染单个块并应用降级开关（画布旁路阶段的实验态）。
    /// 开关只关闭渲染器本来会做的加工，不改变模板选择之外的任何求值，
    /// 因此“无开关”调用与整篇渲染仍然逐字节一致。
    /// </summary>
    public string RenderFragment(
        MarkdownDocument document,
        MarkdownNode node,
        RenderFragmentOptions options)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(node);

        var icons = _iconOptions.Snapshot();
        var definitions = GetDefinitions(document);
        var ctx = CreateContext(document, assembleHtml: true, icons, definitions, HasKindScopedElements(document.Root));

        ExecuteWithDocumentState(document, icons, () =>
        {
            var previous = _fragmentOptions;
            var previousOverrideNode = _structureOverrideNode;
            _fragmentOptions = options ?? RenderFragmentOptions.None;
            _structureOverrideNode = _fragmentOptions.Structure is null ? null : node;
            try
            {
                RenderBlockBoundary(node, ctx);
            }
            finally
            {
                _fragmentOptions = previous;
                _structureOverrideNode = previousOverrideNode;
            }
        });

        // 单块渲染不动整篇块缓存：不清扫，避免把整篇预览的热块踢掉。
        return ctx.Html?.ToString() ?? string.Empty;
    }

    /// <summary>
    /// 描述该节点最终使用的模板（部件树 + 类名 + 根部件内联样式 + 图标/标题槽成品 HTML）。
    /// 这是检查器“看结构”的唯一来源：模板、变体与 kind 解析都来自渲染器本身，
    /// 不再维护第二份模板表。
    /// </summary>
    public ElementTemplateSnapshot? DescribeTemplate(MarkdownDocument document, MarkdownNode node)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(node);

        var icons = _iconOptions.Snapshot();
        var definitions = GetDefinitions(document);
        ElementTemplateSnapshot? snapshot = null;

        ExecuteWithDocumentState(document, icons, () =>
        {
            var variant = ResolveTemplateVariant(node);
            var template = node.Type == NodeType.Custom
                ? ResolveStructureTemplate(node, variant, [])
                : null;

            // 数据面优先：applies-to 定义命中时覆盖内置描述（选择器不命中则返回 null，保持原样）。
            template = ResolveBuiltInDefinitionTemplate(node, variant) ?? template;

            // 描述与渲染同源：选择器命中的结构优先，未命中回落 (类型, 变体) 注册表。
            template ??= ResolveBaseTemplate(node, variant);

            if (template is null)
            {
                return;
            }

            snapshot = new ElementTemplateSnapshot(
                variant.ToString(),
                ElementKind.Resolve(node),
                BuildSnapshotPart(template.Root, template, node));
        });

        return snapshot;
    }

    private ElementPartSnapshot BuildSnapshotPart(PartTemplate part, ElementTemplate template, MarkdownNode node)
    {
        var extraClass = part.ExtraClass?.Invoke(node);
        var classValue = part.ConditionalClass is not null
            ? part.ConditionalClass(node)
            : part.Class;
        var cssClass = string.IsNullOrEmpty(classValue)
            ? extraClass
            : string.IsNullOrEmpty(extraClass) ? classValue : classValue + " " + extraClass;
        var declaredTag = part.Tag ?? part.TagTemplate?.Invoke(node);

        string? slotHtml = null;
        if (declaredTag is not null
            && part.Part is PartTokens.Icon or PartTokens.TitleText
            && template.Slots.TryGetValue(part.Part, out var writer))
        {
            var buffer = new StringBuilder();
            writer(new TemplateRenderContext
            {
                Node = node,
                CurrentNode = node,
                Html = buffer,
                Diagnostics = new List<DiagnosticMessage>(),
            });
            slotHtml = buffer.ToString();
        }

        var children = new List<ElementPartSnapshot>(part.Children.Count);
        foreach (var child in part.Children)
        {
            children.Add(BuildSnapshotPart(child, template, node));
        }

        return new ElementPartSnapshot(
            part.Part,
            ResolveDescriptionTag(declaredTag, node),
            part.Role,
            part.Addressable,
            cssClass,
            part.Role == ElementPartRole.Root ? BuildNodeInlineCss(node, part.ExtraCss?.Invoke(node)) : null,
            slotHtml,
            children);
    }

    /// <summary>
    /// 描述里的标签模板按节点取值展开（<c>h{level}</c>、<c>{header-tag}</c>）。
    /// 只解析已登记的只读派生字段；字段未知时原样返回，绝不猜测或回退到按类型分支。
    /// </summary>
    private static string? ResolveDescriptionTag(string? tag, MarkdownNode node)
    {
        if (tag is null || tag.IndexOf('{') < 0
            || !UserBlockStructureRules.TryGetTagField(tag, out var field))
        {
            return tag;
        }

        var value = ResolveDerivedField(node, field);
        if (value is null)
        {
            return tag;
        }

        UserBlockStructureRules.TryGetTagPrefix(tag, out var prefix);
        return prefix + value;
    }

    /// <summary>只读派生字段：只允许从节点已解析语义取值，不从定义层传入。</summary>
    private static string? ResolveDerivedField(MarkdownNode node, string field) => field switch
    {
        "level" => Math.Clamp(node.Level ?? 1, 1, 6).ToString(CultureInfo.InvariantCulture),
        "header-tag" => node.IsTableHeader ? "th" : "td",
        _ => null,
    };

    private RenderContext CreateContext(
        MarkdownDocument document,
        bool assembleHtml,
        IconConfig icons,
        ElementDefinitionFingerprintSet definitions,
        bool hasKindScopedElements) =>
        new()
        {
            Epoch = CreateEpoch(definitions, icons, hasKindScopedElements),
            Definitions = definitions,
            Icons = icons,
            ScopeIconsPerBlock = hasKindScopedElements,
            StyleRevision = document.StyleRevision,
            Diagnostics = new List<DiagnosticMessage>(),
            AssembleHtml = assembleHtml,
            Html = assembleHtml
                ? new StringBuilder(Math.Max(1024, (document.SourceMarkdown?.Length ?? 512) * 2))
                : null
        };

    private void RenderBlockBoundaries(MarkdownNode parent, RenderContext ctx)
    {
        for (int i = 0; i < parent.Children.Count; i++)
        {
            var child = parent.Children[i];
            if (child.Type is NodeType.Document or NodeType.Section)
            {
                // 透明容器自身不产生元素，其子节点继续作为缓存边界。
                RenderBlockBoundaries(child, ctx);
            }
            else
            {
                RenderBlockBoundary(child, ctx);
            }
        }
    }

    private void RenderBlockBoundary(MarkdownNode node, RenderContext ctx)
    {
        ctx.Counters = ctx.Counters with { Total = ctx.Counters.Total + 1 };

        // 输出依赖全文档标题大纲的块（子树含锚点矩阵）：大纲是它的输入之一，
        // 不能只靠节点引用或自身子树签名判断复用，否则改标题后矩阵仍停在旧标题。
        var usesDocumentOutline = SubtreeUsesDocumentOutline(node);
        var outlineStamp = usesDocumentOutline ? GetOutlineStamp(ctx) : string.Empty;

        if (TryReusePrefixBlock(node, ctx, usesDocumentOutline))
        {
            return;
        }

        BlockEntry? entry;
        lock (_blockCacheGate)
        {
            _blockCache.TryGetValue(node.Id, out entry);
        }

        var outlineChanged = usesDocumentOutline
            && entry is not null
            && !string.Equals(entry.OutlineStamp, outlineStamp, StringComparison.Ordinal);

        // 引用级签名备忘：同节点对象 + 同纪元 + 同定义聚合指纹 + 同修订号 + 同图标快照时，
        // 子树内容与元素定义都未变，跳过整棵子树哈希（大文档流式追加帧的主要 O(N) 成本之一）。
        // 定义聚合指纹兜住“定义被就地修改但调用方没递增修订号”；修订号兜住
        // “节点属性/局部样式被就地修改”（这类修改不换节点引用，也不改变定义）；
        // 图标戳在 kind 级图标作用域下兜住“图标配置变了但纪元不含图标”的情况——
        // 只让备忘失效、重新算签名，块是否复用仍由签名决定，因此不会扩大失效范围。
        string signature;
        if (entry is not null
            && entry.Epoch.Equals(ctx.Epoch)
            && string.Equals(entry.DefinitionStamp, ctx.Definitions.Aggregate, StringComparison.Ordinal)
            && entry.StyleRevision == ctx.StyleRevision
            && string.Equals(entry.IconStamp, IconStampFor(ctx), StringComparison.Ordinal)
            && ReferenceEquals(entry.Node, node)
            // 大纲派生块的可见输入在子树之外：大纲变了必须重算，不能照抄上一帧签名。
            && !outlineChanged
            // 引用派生值（序号/slug）依赖整篇文档里同 kind 的出现顺序：
            // 前面插入/删除同 kind 块不改变本节点的字节，却会改变引用值，必须跳过备忘重算签名。
            && !NodeStructureUsesRef(node))
        {
            ctx.Counters = ctx.Counters with { MemoHits = ctx.Counters.MemoHits + 1 };
            signature = entry.Signature;
        }
        else
        {
            ctx.Counters = ctx.Counters with { MemoMisses = ctx.Counters.MemoMisses + 1 };
            signature = ComputeBlockSignature(node, ctx);
        }

        if (entry is not null && entry.Signature == signature && !outlineChanged)
        {
            if (ctx.AssembleHtml)
            {
                ctx.Html!.Append(entry.Html);
            }

            ctx.LiveIds.Add(node.Id);
            ctx.OrderedIds.Add(node.Id);
            ctx.FrameBlocks.Add(new FrameBlock
            {
                Id = node.Id,
                Fragment = entry.Html,
                Signature = signature,
                Node = node,
                PreviousSignature = entry.Signature
            });
            ctx.Counters = ctx.Counters with { FromCache = ctx.Counters.FromCache + 1 };
            return;
        }

        var rawLength = node.RawMarkdown?.Length ?? 0;
        var blockBuffer = new StringBuilder(Math.Max(64, rawLength * 2));
        var blockDiagnostics = new List<DiagnosticMessage>();
        RenderNode(node, blockBuffer, blockDiagnostics);
        ctx.Diagnostics.AddRange(blockDiagnostics);

        var rawFragment = blockBuffer.ToString();
        var fragmentHtml = InjectBlockSignature(rawFragment, signature);

        lock (_blockCacheGate)
        {
            if (fragmentHtml is null)
            {
                _blockCache.Remove(node.Id);
            }
            else
            {
                _blockCache[node.Id] = new BlockEntry(
                    signature,
                    fragmentHtml,
                    node,
                    ctx.Epoch,
                    ctx.Definitions.Aggregate,
                    ctx.StyleRevision,
                    IconStampFor(ctx),
                    outlineStamp);
            }
        }

        if (fragmentHtml is null)
        {
            // 空片段或非元素开头：无法按 id 寻址，标记后由 RenderIncremental 回退全量。
            if (ctx.AssembleHtml)
            {
                ctx.Html!.Append(rawFragment);
            }

            ctx.LiveIds.Add(node.Id);
            ctx.SawNonCacheableBlock = true;
            return;
        }

        if (ctx.AssembleHtml)
        {
            ctx.Html!.Append(fragmentHtml);
        }

        ctx.LiveIds.Add(node.Id);
        ctx.OrderedIds.Add(node.Id);
        ctx.FrameBlocks.Add(new FrameBlock
        {
            Id = node.Id,
            Fragment = fragmentHtml,
            Signature = signature,
            Node = node,
            // 大纲变化时签名哈希本身可以不变（哈希不折叠大纲），必须显式标记为“已变”，
            // 否则补丁链会把它当幸存未变块而漏发 upsert。
            PreviousSignature = outlineChanged ? null : entry?.Signature
        });
    }

    // 已发布的完整块按 64 个一组冻结。整组都落在未断开的复用前缀里时直接共享数组，
    // 只为变化边界重新分配。已发布的组不能原地改：本帧补丁失败时还要读上一帧。
    private const int PrefixChunkShift = 6;
    private const int PrefixChunkSize = 1 << PrefixChunkShift;
    private const int PrefixChunkMask = PrefixChunkSize - 1;

    /// <summary>
    /// 上一帧具体块的扁平快照。流式解析按引用复用未变前缀时，下一帧直接复用片段，
    /// 不再逐块加锁、查缓存或分配 <see cref="FrameBlock"/>。
    /// </summary>
    private sealed class PrefixFrame
    {
        public required MarkdownDocument Document { get; init; }
        public required CacheEpoch Epoch { get; init; }
        public required long StyleRevision { get; init; }
        public required string DefinitionAggregate { get; init; }
        public required string IconStamp { get; init; }
        public required bool ScopeIconsPerBlock { get; init; }
        public required MarkdownNode[][] Nodes { get; init; }
        public required string[][] Ids { get; init; }
        public required string[][] Fragments { get; init; }
        public required string[][] Signatures { get; init; }
        public required int Count { get; init; }

        public MarkdownNode NodeAt(int index)
            => Nodes[index >> PrefixChunkShift][index & PrefixChunkMask];

        public string IdAt(int index)
            => Ids[index >> PrefixChunkShift][index & PrefixChunkMask];

        public string FragmentAt(int index)
            => Fragments[index >> PrefixChunkShift][index & PrefixChunkMask];

        public string SignatureAt(int index)
            => Signatures[index >> PrefixChunkShift][index & PrefixChunkMask];
    }

    private const ulong NodeLocalStyleMarker = 0x4C53_5459_4C45UL; // 'LSTYLE'
    private const ulong NodeTypeDefinitionMarker = 0x5459_5045_4446UL; // 'TYPEDF'
    private const ulong NodeNamedStyleMarker = 0x4E41_4D45_4446UL; // 'NAMEDF'
    private const ulong NodeKindIconMarker = 0x4B49_4E44_4943UL; // 'KINDIC'

    private const ulong FnvOffsetBasis = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;

    /// <summary>定义缺失时的固定诊断码：迁移过的类型不得静默回退。</summary>
    internal const string DefinitionMissingDiagnosticCode = "ELEMENT_DEFINITION_MISSING";

    /// <summary>发射策略自相矛盾（既有标签又声明不发射）时的固定诊断码：整块拒绝，不静默丢弃。</summary>
    internal const string EmitConflictDiagnosticCode = "ELEMENT_EMIT_CONFLICT";

    /// <summary>
    /// 已完成定义驱动迁移的类型集合。它们不再有 <c>case NodeType.</c> 直出分支，
    /// 一旦定义缺失/停用，必须留下明确诊断，而不是悄悄按默认路径渲染子节点。
    /// 这里只做“缺定义即报错”的守卫，不参与任何类型专属渲染逻辑。
    /// </summary>
    private static readonly HashSet<NodeType> DefinitionDrivenTypes =
    [
        NodeType.Paragraph,
        NodeType.LineBreak,
        NodeType.ThematicBreak,
        NodeType.Divider,
        NodeType.FootnoteGroup,
        NodeType.UnorderedList,
        NodeType.OrderedList,
        NodeType.ListItem,
        NodeType.Strong,
        NodeType.Emphasis,
        NodeType.Delete,
        NodeType.Subscript,
        NodeType.Superscript,
        NodeType.Inserted,
        NodeType.Marked,
        NodeType.InlineCode,
        NodeType.Heading,
        NodeType.HtmlBlock,
        NodeType.Footnote,
        NodeType.FootnoteLink,
        NodeType.Link,
        NodeType.Image,
        NodeType.Text,
        NodeType.CodeBlock,
        NodeType.TableRow,
        NodeType.TableCell,
        NodeType.TaskListItem,
        NodeType.Table,
        NodeType.Quote,
        NodeType.MathInline,
        NodeType.MathBlock,
        NodeType.Mermaid,
        NodeType.ImageMatrix,
        NodeType.QrCode,
        NodeType.Radar,
        NodeType.Timeline,
        NodeType.Custom,
        NodeType.PoemBlock,
        NodeType.TimelineItem,
        NodeType.Collapse,
        NodeType.Spoiler,
        NodeType.Tocpic,
        NodeType.ColorChip,
        NodeType.ColorBlock,
        NodeType.YamlFrontMatter,
    ];

    private void RenderNode(MarkdownNode node, StringBuilder html, List<DiagnosticMessage> diagnostics)
    {
        try
        {
            // 已登记结构模板的类型走模板渲染；未登记或变体缺失时回落到既有 switch。
            var nodeStart = html.Length;
            if (TryRenderTemplate(node, html, diagnostics))
            {
                AppendAnchorGroupJumps(node, html, nodeStart);
                return;
            }

            if (DefinitionDrivenTypes.Contains(node.Type))
            {
                diagnostics.Add(new DiagnosticMessage
                {
                    Severity = DiagnosticSeverity.Error,
                    Code = DefinitionMissingDiagnosticCode,
                    Message = "类型已迁移为定义驱动但缺少可用定义：" + node.Type,
                });
            }

            switch (node.Type)
            {
                // 行内 HTML：标签名与已放行属性来自节点数据（实例驱动），
                // 不走静态结构描述；净化和白名单判定已经在解析期完成。
                case NodeType.HtmlInline:
                    RenderInlineHtml(node, html, diagnostics);
                    break;

                // 内核层 K3：Document/Section 是透明容器，穿过即可，不产生元素外形。
                case NodeType.Document:
                case NodeType.Section:
                default:
                    RenderChildren(node, html, diagnostics);
                    break;
            }
        }
        catch (StyleResolutionException ex)
        {
            diagnostics.Add(new DiagnosticMessage
            {
                Severity = DiagnosticSeverity.Error,
                Code = "STYLE_CYCLE",
                Message = ex.Message,
                Range = node.Range
            });
            RenderChildren(node, html, diagnostics);
        }
    }

    private string? BuildTableRowCascadeVars(MarkdownNode node)
    {
        var resolved = _styleResolver.Resolve(node);

        var bg = resolved.BackgroundColor?.Trim();
        return string.IsNullOrWhiteSpace(bg) ? null : "--row-bg: " + bg + ';';
    }

    // ── 结构模板 ────────────────────────────────────────────────────────

    private bool TryRenderTemplate(
        MarkdownNode node,
        StringBuilder html,
        List<DiagnosticMessage> diagnostics)
    {
        // 旁路「取结构」只跳过“定义/图提供的结构”，内置描述模板仍照常发射：
        // 直出分支已全部删除，内置模板是唯一发射器；连它一起跳过会让诗体、时间线
        // 这类“结构即内容”的类型静默变成空串，属于行为回退。
        var suppressDefinitionStructure = _fragmentOptions.SuppressTemplate;

        // 图给出了结构：用它的部件树替换模板根，槽位与身份属性仍由这里产出。
        if (_fragmentOptions.Structure is { } structure && ReferenceEquals(node, _structureOverrideNode))
        {
            RenderStructureOverride(node, structure, html, diagnostics);
            return true;
        }

        var variant = ResolveTemplateVariant(node);

        ElementTemplate? template = null;

        // 属性驱动的结构选择：只对显式声明选择器的类型生效（表驱动，不按类型名分派）。
        if (_templateSelectors.TryGetValue(node.Type, out var selector))
        {
            var match = ResolveSelectorMatch(selector.Key, node);
            if (!TryGetSelectedTemplate(node.Type, match, variant, out template)
                && selector.FallbackMatch != match)
            {
                return false;
            }
        }

        // 自定义元素：定义里声明了结构时优先用定义结构（同一套模板机制），
        // 未声明结构时仍走既有内置模板，输出逐字节不变。
        template ??= node.Type == NodeType.Custom && !suppressDefinitionStructure
            ? ResolveStructureTemplate(node, variant, diagnostics)
            : null;

        // 内置类型的定义重写：applies-to 命中时优先于选择器命中的内置模板，走同一套结构编译路径。
        if (ResolveBuiltInDefinitionTemplate(node, variant) is { } definitionTemplate)
        {
            template = definitionTemplate;
        }

        if (template is null && !_templates.TryGetValue((node.Type, variant), out template))
        {
            return false;
        }

        // 描述已登记但该类型尚未迁移：只服务 DescribeTemplate，渲染仍走既有直出分支。
        if (!template.RenderEnabled)
        {
            return false;
        }

        // P7：声明“不发射”的部件不得同时带标签——两者矛盾时拒绝整块，不静默丢标签。
        if (FindEmitConflict(template.Root) is { } conflicting)
        {
            diagnostics.Add(new DiagnosticMessage
            {
                Severity = DiagnosticSeverity.Error,
                Code = EmitConflictDiagnosticCode,
                Message = "部件同时声明了标签与不发射：" + conflicting,
            });
            return true;
        }

        var context = new TemplateRenderContext
        {
            Node = node,
            CurrentNode = node,
            Html = html,
            Diagnostics = diagnostics,
        };
        RenderPart(context, template.Root, template);
        return true;
    }

    /// <summary>
    /// 文档级引用索引：为每个自定义节点记录同 kind 的出现序号、slug 与回链文本。
    /// 建立范围是整篇文档（按文档顺序一次扫描），因此跨块引用在任意块渲染时都可读；
    /// 渲染结束即丢弃，下一次渲染重建——文档树变化后不会残留旧序号。
    /// </summary>
    private sealed class DocumentRefIndex
    {
        private readonly Dictionary<string, Entry> _byNodeId = new(StringComparer.Ordinal);

        public static DocumentRefIndex Build(MarkdownNode root)
        {
            var index = new DocumentRefIndex();
            var ordinals = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var node in root.Descendants())
            {
                if (node.Type != NodeType.Custom)
                {
                    continue;
                }

                var kind = ElementKind.NormalizeToken(ElementKind.Resolve(node)) ?? "custom";
                ordinals.TryGetValue(kind, out var ordinal);
                ordinal++;
                ordinals[kind] = ordinal;

                var slug = GetAttribute(node, "slug");
                if (string.IsNullOrWhiteSpace(slug))
                {
                    slug = "custom-" + kind + "-" + ordinal.ToString(CultureInfo.InvariantCulture);
                }

                var backrefs = GetAttribute(node, "backrefs");
                index._byNodeId[node.Id] = new Entry(
                    ordinal,
                    SanitizeRefToken(slug),
                    string.Join(", ", SplitRefTokens(backrefs)));
            }

            return index;
        }

        public Entry? Find(MarkdownNode node) =>
            _byNodeId.TryGetValue(node.Id, out var entry) ? entry : null;

        private static IEnumerable<string> SplitRefTokens(string? raw)
        {
            if (string.IsNullOrEmpty(raw))
            {
                yield break;
            }

            foreach (var token in raw.Split(','))
            {
                var value = token.Trim();
                if (value.Length > 0)
                {
                    yield return value;
                }
            }
        }

        /// <summary>slug 只作为文本内容输出，按标识符字符面净化，避免空白与尖括号混入。</summary>
        private static string SanitizeRefToken(string value)
        {
            var builder = new StringBuilder(value.Length);
            foreach (var c in value.Trim())
            {
                builder.Append(char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-');
            }

            return builder.Length == 0 ? "custom" : builder.ToString();
        }

        public readonly record struct Entry(int Ordinal, string Slug, string Backrefs);
    }

    private const string CustomTitleAttribute = "title";

    /// <summary>
    /// 类型定义索引：kind 限定的定义优先于同类型不限 kind 的定义，
    /// 与 <see cref="StyleResolver"/> 的覆盖顺序一致。
    /// </summary>
    private sealed class TypeDefinitionIndex
    {
        private readonly Dictionary<NodeType, StyleDefinition> _byType = new();
        private readonly Dictionary<(NodeType, string), StyleDefinition> _byKind =
            new(ElementKind.KeyComparer);

        public static TypeDefinitionIndex Build(StyleSheet sheet)
        {
            var index = new TypeDefinitionIndex();
            foreach (var definition in sheet.Styles)
            {
                if (string.Equals(definition.Id, "default", StringComparison.Ordinal)
                    || !definition.AppliesTo.HasValue)
                {
                    continue;
                }

                var type = definition.AppliesTo.Value;
                if (string.IsNullOrWhiteSpace(definition.AppliesToKind))
                {
                    index._byType.TryAdd(type, definition);
                }
                else
                {
                    index._byKind.TryAdd((type, definition.AppliesToKind.Trim()), definition);
                }
            }

            return index;
        }

        public bool TryGet(NodeType type, string? kind, out StyleDefinition definition)
        {
            if (!string.IsNullOrWhiteSpace(kind)
                && _byKind.TryGetValue((type, kind.Trim()), out definition!))
            {
                return true;
            }

            return _byType.TryGetValue(type, out definition!);
        }
    }

    /// <summary>repeat 展开项：token 集合只带字符串，节点集合带节点（样式与文本随节点走）。</summary>
    private readonly record struct RepeatEntry(MarkdownNode? Node, string? Token);

    /// <summary>单块重复的总展开上限：外层 ≤32、内层 ≤64、合计 ≤1024。</summary>
    private const int MaxRepeatExpansion = 1024;

    private static readonly List<(string Name, string Value, bool Presence)> EmptyAttributes = [];

    private readonly record struct PartBinding(
        ElementAttributeBindingTarget Target,
        string Name,
        string Value);

    private void RenderInline(MarkdownNode node, string tag, StringBuilder html, List<DiagnosticMessage> diagnostics)
    {
        html.Append('<').Append(tag);
        AppendNodeAttributes(node, html);
        AppendStyle(node, html);
        html.Append('>');
        if (node.Children.Count == 0)
        {
            html.Append(WebUtility.HtmlEncode(node.Text));
        }
        else
        {
            RenderChildren(node, html, diagnostics);
        }
        html.Append("</").Append(tag).Append('>');
    }

    private static readonly string[] RadarSeriesColors =
    {
        "#ef4444", "#3b82f6", "#22c55e", "#f59e0b",
        "#8b5cf6", "#06b6d4", "#ec4899", "#84cc16",
    };

    private void RenderChildren(MarkdownNode node, StringBuilder html, List<DiagnosticMessage> diagnostics)
    {
        for (int i = 0; i < node.Children.Count; i++)
            RenderNode(node.Children[i], html, diagnostics);
    }

    /// <summary>
    /// 行内 HTML 的发射器：只按“已验证的标签名 + 已放行的属性名 + 已转义的值”
    /// 重新拼装，永不回写解析期的原始标签串。标签名/属性名在解析期已按名法校验，
    /// 值一律实体转义，因此这里不需要也不允许再做一次白名单判断。
    /// </summary>
    private void RenderInlineHtml(MarkdownNode node, StringBuilder html, List<DiagnosticMessage> diagnostics)
    {
        if (!node.Attributes.TryGetValue("html-tag", out var tag) || string.IsNullOrEmpty(tag))
        {
            RenderChildren(node, html, diagnostics);
            return;
        }

        var isVoid = node.Attributes.TryGetValue("html-void", out var voidFlag)
            && string.Equals(voidFlag, "1", StringComparison.Ordinal);

        html.Append('<').Append(tag);
        foreach (var attribute in node.Attributes)
        {
            if (string.Equals(attribute.Key, "html-tag", StringComparison.Ordinal)
                || string.Equals(attribute.Key, "html-void", StringComparison.Ordinal))
            {
                continue;
            }

            html.Append(' ')
                .Append(attribute.Key)
                .Append("=\"")
                .Append(WebUtility.HtmlEncode(attribute.Value))
                .Append('"');
        }

        html.Append('>');

        if (isVoid)
        {
            return;
        }

        RenderChildren(node, html, diagnostics);
        html.Append("</").Append(tag).Append('>');
    }

    private void RenderTightContainerChildren(MarkdownNode node, StringBuilder html, List<DiagnosticMessage> diagnostics)
    {
        foreach (var child in node.Children)
        {
            if (child.Type == NodeType.Paragraph)
            {
                RenderChildren(child, html, diagnostics);
            }
            else
            {
                RenderNode(child, html, diagnostics);
            }
        }
    }

}
