using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Application.Abstractions.Diagnostics;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Application.Abstractions.Parsing;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Documents;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax.Factories;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax.Matching;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Persistence.Serialization;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Rendering.Html;
using Markdig;
using Markdig.Parsers;
namespace CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Parsing;

public sealed partial class MarkdownParser : IMarkdownParser
{
    /// <summary>一份用户块定义对应的管线/转换器/注册表，创建后只读。</summary>
    private sealed class ParseRuntime
    {
        public ParseRuntime(
            MarkdownPipeline pipeline,
            MarkdigToNodeConverter converter,
            UserBlockRegistry registry,
            IReadOnlyList<UserBlockDefinition> allDefinitions)
        {
            Pipeline = pipeline;
            Converter = converter;
            Registry = registry;
            AllDefinitions = allDefinitions;
        }

        public MarkdownPipeline Pipeline { get; }

        public MarkdigToNodeConverter Converter { get; }

        public UserBlockRegistry Registry { get; }

        /// <summary>
        /// 传入本次运行时的完整定义，含只重写内置类型结构、不参与围栏竞争的
        /// <c>applies-to</c> 定义。<see cref="Registry"/> 只保留围栏定义，不能用于回写文档。
        /// </summary>
        public IReadOnlyList<UserBlockDefinition> AllDefinitions { get; }
    }

    private ParseRuntime GetRuntime(IReadOnlyList<UserBlockDefinition>? userBlocks)
    {
        var definitions = userBlocks ?? _options.UserBlocks;
        var key = ComputeRuntimeKey(definitions);
        return _runtimes.GetOrAdd(key, _ => CreateRuntime(definitions));
    }

    /// <summary>
    /// 运行时缓存键 = 语法指纹 + 结构指纹。语法指纹按设计只折叠影响解析产物的
    /// 字段（围栏/属性/内容模型），不含 <see cref="UserBlockPart"/> 结构；而运行时
    /// 携带完整定义并会被写回文档，渲染侧从文档定义读结构。只追加结构维度，
    /// 不改 <see cref="UserBlockSyntaxFingerprint"/> 的既有语义。
    /// </summary>
    internal static string ComputeRuntimeKey(IReadOnlyList<UserBlockDefinition>? definitions)
    {
        var syntax = UserBlockSyntaxFingerprint.ComputeSet(definitions);
        if (definitions is null || definitions.Count == 0)
        {
            return syntax;
        }

        var builder = new StringBuilder(syntax.Length + definitions.Count * 96);
        builder.Append(syntax).Append("|structure[");

        // 与语法指纹一致：书写顺序不影响运行时，按 Id 排序后折叠。
        foreach (var definition in definitions.OrderBy(item => item.Id, StringComparer.Ordinal))
        {
            var structure = UserBlockStructureRules.Describe(definition.Structure);
            builder.Append(definition.Id.Length).Append(':').Append(definition.Id)
                .Append('=').Append(structure.Length).Append(':').Append(structure).Append(';');
        }

        builder.Append(']');

        // 关键字集合单独进缓存键：定义改了名称/围栏族但语法指纹恰好没换维度时，
        // 旧运行时会带着旧的“可识别围栏集合”继续命中，属于静默出错。
        // 这里按族显式折叠 (围栏字符, 名称/别名)，定义关键字变化必然换运行时。
        builder.Append("|keywords[");
        foreach (var definition in definitions.OrderBy(item => item.Id, StringComparer.Ordinal))
        {
            // 多字符定义要逐个字符折叠，任一围栏字符变化都必须换运行时；
            // 别名同样进缓存键，否则改了别名仍会命中旧运行时。
            foreach (var fenceChar in definition.EffectiveFenceChars.OrderBy(item => item))
            {
                foreach (var keyword in definition.EffectiveKeywords)
                {
                    builder.Append(fenceChar).Append(':')
                        .Append(keyword.Length).Append(':').Append(keyword).Append(';');
                }
            }
        }

        builder.Append(']');
        return builder.ToString();
    }

    private ParseRuntime CreateRuntime(IReadOnlyList<UserBlockDefinition> definitions)
    {
        var pipelineBuilder = new MarkdownPipelineBuilder();
        if (_options.EnablePipeTables) pipelineBuilder.UsePipeTables();
        if (_options.EnableTaskLists) pipelineBuilder.UseTaskLists();
        if (_options.EnableFootnotes) pipelineBuilder.UseFootnotes();
        if (_options.EnableYamlFrontMatter) pipelineBuilder.UseYamlFrontMatter();
        if (_options.EnableEmphasisExtras) pipelineBuilder.UseEmphasisExtras();
        if (_options.EnableAutoLinks) pipelineBuilder.UseAutoLinks();
        if (_options.EnableMathematics)
        {
            pipelineBuilder.UseMathematics();
            pipelineBuilder.BlockParsers.Insert(0, new LatexBlockMathParser());
        }

        // 行内 parser（行内公式 / 代码段）只有这一个注册入口，与影子管线共用，次序一致。
        InlineParserRegistration.Apply(pipelineBuilder, _options);

        // 带中间文字的分割线 `--- 文本 ---`：必须在 ThematicBreakParser 之前看到同一行；
        // 标签为空时 TryOpen 返回 None，普通 `---` 的输出与解析结果保持原样。
        pipelineBuilder.BlockParsers.Insert(0, new DividerParser());
        pipelineBuilder.BlockParsers.Insert(0, new AnchorMatrixParser());

        // 解析声明的唯一装载路径：内置数据面（builtin-elements.xml）与文档定义先合并，
        // 再同时喂给关键字表与条目标记表。内置与用户不是两套入口，差别只在合并顺序：
        // 文档定义在前（同目标同变体时优先），内置声明补足缺省。
        var declarations = MergeBuiltInDeclarations(_builtInDeclarations, definitions);

        // 围栏关键字注册表按运行时重建（不是静态查表）：内置声明打底，定义声明的首词追加在后。
        // 转换器与块解析器共用这一份，定义改了关键字必然换运行时。
        var fenceKeywords = FenceKeywordRegistry.Create(declarations);

        // 三单引号族只有一个分派解析器：关键字→目标来自数据面，目标→块类型走块工厂表。
        var primeFenceParser = new FenceDispatchParser(fenceKeywords, ResolveItemMarkers(declarations));

        // 折叠块是容器块，必须比单引号分派器先看到 `'''collapse`；其余三引号关键字仍交回分派器。
        pipelineBuilder.BlockParsers.Insert(0, primeFenceParser);
        pipelineBuilder.BlockParsers.Insert(0, new CollapseParser());
        // 目录块同样是容器块：正文按普通 Markdown 解析，条目链接天然带结构。
        pipelineBuilder.BlockParsers.Insert(0, new TocpicParser());
        // 颜色围栏是叶子块（正文按纯文本逐行读）：单引号与反引号两种围栏都认。
        pipelineBuilder.BlockParsers.Insert(0, new ColorFenceParser());

        // 定义在构造期校验；无定义时不注册解析器，保持旧管线逐字节一致。
        var registry = new UserBlockRegistry(definitions);

        // 围栏字符由定义数据决定，注册次序按族固定：单引号族在内置分派器之后（内置优先），
        // 代码围栏族在 Markdig FencedCodeBlockParser 之前（定义优先），其余字符最高优先。
        // 新增一个围栏字符只加定义数据，这里不新增按元素的判断。
        UserBlockParser? codeFenceParser = null;
        foreach (var fenceChar in registry.DeclaredFenceChars.Distinct())
        {
            if (fenceChar == UserBlockRegistry.PrimeFenceChar)
            {
                var primeIndex = IndexOfParser(pipelineBuilder.BlockParsers, primeFenceParser) + 1;
                pipelineBuilder.BlockParsers.Insert(primeIndex, new UserBlockParser(registry, fenceChar));
                continue;
            }

            var userBlockParser = new UserBlockParser(registry, fenceChar);
            if (fenceChar is UserBlockRegistry.BacktickFenceChar or UserBlockRegistry.TildeFenceChar)
            {
                codeFenceParser = userBlockParser;
            }

            pipelineBuilder.BlockParsers.Insert(0, userBlockParser);
        }

        // 显式契约：代码围栏族的定义解析器必须位于 FencedCodeBlockParser 之前。
        // 位移顺序若被未来的插入改动破坏，这里立即失败，而不是让定义静默退回代码块。
        if (codeFenceParser is not null)
        {
            var userIndex = IndexOfParser(pipelineBuilder.BlockParsers, codeFenceParser);
            var fencedIndex = IndexOfParser(pipelineBuilder.BlockParsers, typeof(FencedCodeBlockParser));
            if (userIndex < 0 || fencedIndex < 0 || userIndex > fencedIndex)
            {
                throw new InvalidOperationException(
                    "代码围栏族定义解析器必须先于 Markdig FencedCodeBlockParser："
                    + $"user={userIndex}, fenced={fencedIndex}。");
            }
        }

        var pipeline = pipelineBuilder.Build();

        // 转换器需要 pipeline 以递归解析时间线节点正文。
        var converter = new MarkdigToNodeConverter(
            _nodeFactory,
            registry,
            fenceKeywords,
            ResolveInlineHtmlDefinition(declarations),
            ResolveBlockHtmlDefinition(declarations));
        return new ParseRuntime(pipeline, converter, registry, definitions);
    }

    /// <summary>
    /// 行内 HTML 白名单的解析侧取值：文档定义在前、内置兜底，取首条
    /// <c>applies-to="HtmlInline"</c> 且带 <c>&lt;inline-html&gt;</c> 声明的定义。
    /// 没有声明时返回 <c>null</c>，转换器保持翻案前的“标签丢弃、保留文字”。
    /// </summary>
    internal static InlineHtmlDefinition? ResolveInlineHtmlDefinition(
        IReadOnlyList<UserBlockDefinition>? definitions)
    {
        if (definitions is null)
        {
            return null;
        }

        foreach (var definition in definitions)
        {
            if (!string.Equals(definition.AppliesTo, nameof(NodeType.HtmlInline), StringComparison.OrdinalIgnoreCase)
                || definition.RenderEnabled == false
                || definition.InlineHtml is null)
            {
                continue;
            }

            return definition.InlineHtml;
        }

        return null;
    }

    /// <summary>
    /// 块级 HTML 白名单的解析侧取值：文档定义在前、内置兜底，取首条
    /// <c>applies-to="HtmlBlock"</c> 且带 <c>&lt;block-html&gt;</c> 声明的定义。
    /// 没有声明时返回 <c>null</c>，转换器保持翻案前的“整段转义”。
    /// </summary>
    internal static InlineHtmlDefinition? ResolveBlockHtmlDefinition(
        IReadOnlyList<UserBlockDefinition>? definitions)
    {
        if (definitions is null)
        {
            return null;
        }

        foreach (var definition in definitions)
        {
            if (!string.Equals(definition.AppliesTo, nameof(NodeType.HtmlBlock), StringComparison.OrdinalIgnoreCase)
                || definition.RenderEnabled == false
                || definition.BlockHtml is null)
            {
                continue;
            }

            return definition.BlockHtml;
        }

        return null;
    }

    /// <summary>
    /// 解析侧的唯一声明来源：文档定义在前、内置数据面在后。两者走同一条装载路径，
    /// 内置不再有第二套硬编码（解析相关字段只从这条合并结果读取）。
    /// 文档定义在前意味着同目标同变体时文档定义优先；内置补足文档未覆盖的目标。
    /// </summary>
    internal static IReadOnlyList<UserBlockDefinition> MergeBuiltInDeclarations(
        IReadOnlyList<UserBlockDefinition> builtIns,
        IReadOnlyList<UserBlockDefinition>? definitions)
    {
        ArgumentNullException.ThrowIfNull(builtIns);
        if (definitions is null || definitions.Count == 0)
        {
            return builtIns;
        }

        var merged = new List<UserBlockDefinition>(definitions.Count + builtIns.Count);
        merged.AddRange(definitions);
        merged.AddRange(builtIns);
        return merged;
    }

    /// <summary>
    /// 容器条目标记来自定义声明的 <c>item-marker</c>：按定义声明的目标类型（<c>applies-to</c>）
    /// 建表，同一目标有多档定义时以 <c>default</c> 变体为准；时间线未声明时回落 <c>@@</c>
    /// （旧行为逐字节不变）。查的是数据，不按元素类型写分支。
    /// </summary>
    internal static IReadOnlyDictionary<FenceTarget, string> ResolveItemMarkers(
        IReadOnlyList<UserBlockDefinition>? definitions)
    {
        var markers = new Dictionary<FenceTarget, string>();
        var defaults = new Dictionary<FenceTarget, bool>();

        foreach (var definition in definitions ?? [])
        {
            if (definition.ItemMarker is null || definition.AppliesTo is null
                || !FenceOpenTargets.TryGetTarget(definition.AppliesTo, out var target))
            {
                continue;
            }

            var isDefault = string.Equals(
                definition.Variant ?? "default",
                "default",
                StringComparison.OrdinalIgnoreCase);
            var hasExisting = markers.ContainsKey(target);
            if (!hasExisting || (isDefault && !defaults[target]))
            {
                markers[target] = definition.ItemMarker;
                defaults[target] = isDefault;
            }
        }

        // 时间线标记的历史缺省：未声明时逐字节沿用 @@。
        markers.TryAdd(FenceTarget.Timeline, TimelineMarker.DefaultMarker);
        return markers;
    }

    private static int IndexOfParser(IList<BlockParser> parsers, BlockParser parser)
    {
        for (var i = 0; i < parsers.Count; i++)
        {
            if (ReferenceEquals(parsers[i], parser))
            {
                return i;
            }
        }

        return -1;
    }

    private static int IndexOfParser(IList<BlockParser> parsers, Type parserType)
    {
        for (var i = 0; i < parsers.Count; i++)
        {
            if (parsers[i].GetType() == parserType)
            {
                return i;
            }
        }

        return -1;
    }

}
