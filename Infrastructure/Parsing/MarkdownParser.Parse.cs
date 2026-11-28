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
    public ParseResult Parse(
        string source,
        MarkdownDocument? previous = null,
        ParseMode mode = ParseMode.Editing,
        IReadOnlyList<UserBlockDefinition>? userBlocks = null,
        IReadOnlyList<UserBlockDefinition>? sourceUserBlocks = null,
        UserBlockComposition? composition = null)
    {
        source ??= string.Empty;

        // 显式定义 > previous 记录的定义 > 解析器配置；previous 是空集合时不能把它
        // 当作“无定义”，否则配置里定义的用户块会在第二次解析时消失。
        // 这里要的是“展开形态”：组合引用不能留到解析运行时。
        var definitions = userBlocks
            ?? (previous is not null && previous.EffectiveUserBlockDefinitions.Count > 0
                ? previous.EffectiveUserBlockDefinitions
                : null);
        var runtime = GetRuntime(definitions);
        var diagnostics = new List<DiagnosticMessage>();
        var root = ParseTreeCore(source, previous?.Root, diagnostics, previous?.SourceMarkdown, runtime);

        var document = previous ?? new MarkdownDocument();
        document.ReplaceParsedRoot(root, source, markChanged: mode == ParseMode.Editing);

        // 组合单元先落地：定义集合一经写入就要按新单元展开，
        // 否则 EffectiveUserBlockDefinitions 会对着旧单元算。
        if (composition is not null)
        {
            document.ApplyUserBlockComposition(composition);
        }

        // 文档记住本次解析实际使用的定义，后续编辑原样带上。必须用调用方本次
        // 传入的定义，不能用缓存运行时的定义：运行时按语法+结构命中，但写回
        // 陈旧定义会让“只改结构”在重开文档时被静默回退。
        // sourceUserBlocks 是“来源形态”：装载期从这里保留 ref，落盘不写展开结果。
        document.ApplyUserBlockDefinitions(sourceUserBlocks ?? definitions ?? runtime.AllDefinitions);

        if (mode == ParseMode.Loading)
        {
            // 重开文档包：文件里不为“定义默认”单独落盘，按“值 = 定义默认”反推来源（近似，见方法注释）。
            document.InferAttributeSourcesFromDefinitions();
        }

        // 显式声明了 DefaultValue 的定义默认注入生效属性，渲染层只读 Attributes 也能拿到；
        // 没有声明的键保持缺席，继续走渲染器内置默认。
        document.ApplyDeclaredAttributeDefaults();

        if (mode == ParseMode.Loading)
        {
            document.MarkSaved();
        }

        return new ParseResult(document, diagnostics);
    }

    public MarkdownNode ParseTree(
        string source,
        MarkdownNode? previousRoot,
        string? previousSource = null,
        IReadOnlyList<UserBlockDefinition>? userBlocks = null)
    {
        source ??= string.Empty;
        var diagnostics = new List<DiagnosticMessage>();
        return ParseTreeCore(source, previousRoot, diagnostics, previousSource, GetRuntime(userBlocks));
    }

    private MarkdownNode ParseTreeCore(
        string source,
        MarkdownNode? previousRoot,
        ICollection<DiagnosticMessage> diagnostics,
        string? previousSource,
        ParseRuntime runtime)
    {
        var root = ParseTreeCoreInner(source, previousRoot, diagnostics, previousSource, runtime);

        // 标题锚点是文档级派生数据：增量解析会复用旧子树，必须在整棵树拼好之后统一重算，
        // 否则切片里各自编号会让同名角标与锚点链接前后不一致。
        HeadingAnchorResolver.Apply(root, diagnostics);
        return root;
    }

    private MarkdownNode ParseTreeCoreInner(
        string source,
        MarkdownNode? previousRoot,
        ICollection<DiagnosticMessage> diagnostics,
        string? previousSource,
        ParseRuntime runtime)
    {
        if (previousRoot is not null
            && TryParseAppendedSuffix(source, previousSource, previousRoot, diagnostics, runtime, out var incrementalRoot))
        {
            return incrementalRoot;
        }

        if (previousRoot is not null
            && TryParseModifiedRegion(source, previousSource, previousRoot, diagnostics, runtime, out incrementalRoot))
        {
            return incrementalRoot;
        }

        var blocks = ParseBlocks(source, diagnostics, runtime);
        var root = _sectionBuilder.Build(blocks);

        if (previousRoot is not null)
        {
            // Matcher 只写新树，previousRoot 保持只读。
            _identityMatcher.Match(previousRoot, root);
        }

        return root;
    }

    // 链接引用定义 [id]: 与脚注定义 [^id]:（含冒号前可选空白）。
    private IReadOnlyList<MarkdownNode> ParseBlocks(
        string source,
        ICollection<DiagnosticMessage> diagnostics,
        ParseRuntime runtime)
    {
        try
        {
            // 引用式注释（[//]: # ... / [comment]: # ...）不能打断段落，
            // 紧贴正文书写时会被 Markdig 当段落文字；这里先整行遮蔽再解析。
            // 等长空格不改变偏移与行数，document.SourceMarkdown 仍是原始源码。
            return ParsedDocumentPipeline.ParseAndConvert(
                ReferenceCommentMasker.Mask(source),
                runtime.Pipeline,
                runtime.Converter,
                runtime.Registry,
                diagnostics);
        }
        catch (ParsedDocumentException ex) when (ex.Stage == ParsedDocumentStage.Parse)
        {
            diagnostics.Add(new DiagnosticMessage
            {
                Severity = DiagnosticSeverity.Error,
                Code = "MARKDOWN_PARSE_FAILED",
                Message = ex.Message,
                Range = SourceRange.Empty()
            });

            return Array.Empty<MarkdownNode>();
        }
        catch (Exception ex)
        {
            diagnostics.Add(new DiagnosticMessage
            {
                Severity = DiagnosticSeverity.Error,
                Code = "MARKDOWN_CONVERSION_FAILED",
                Message = ex.Message,
                Range = SourceRange.Empty()
            });

            return Array.Empty<MarkdownNode>();
        }
    }
}
