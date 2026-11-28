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
    private static readonly char[] InfoStringSeparators = { ' ', '\t' };

    private readonly NodeFactory _nodeFactory;
    private readonly UserBlockRegistry? _userBlocks;
    private readonly FenceKeywordRegistry _fenceKeywords;
    private readonly InlineHtmlPolicy? _inlineHtml;
    private readonly InlineHtmlPolicy? _blockHtml;

    // 本次转换可见的脚注定义（标签 → 定义块），用于展开 [^1,2] 这类多引用。
    private readonly Dictionary<string, Footnote> _footnotesByLabel = new(StringComparer.OrdinalIgnoreCase);

    public MarkdigToNodeConverter(
        NodeFactory? nodeFactory = null,
        UserBlockRegistry? userBlocks = null,
        FenceKeywordRegistry? fenceKeywords = null,
        InlineHtmlDefinition? inlineHtml = null,
        InlineHtmlDefinition? blockHtml = null)
    {
        _nodeFactory = nodeFactory ?? new NodeFactory();
        _userBlocks = userBlocks;
        _fenceKeywords = fenceKeywords ?? FenceKeywordRegistry.BuiltIn;
        _inlineHtml = inlineHtml is null || inlineHtml.IsEmpty
            ? null
            : new InlineHtmlPolicy(inlineHtml);

        // 块级不按 IsEmpty 关通道：空词表 = “一条标签都不放行”，标签就地展开、文字保留；
        // 若这里回落 null，模板是 content="children" 就会连文字一起丢。
        _blockHtml = blockHtml is null ? null : new InlineHtmlPolicy(blockHtml);
    }

    /// <summary>本次运行时使用的围栏关键字表，供解析前的围栏预扫描复用同一份判定。</summary>
    internal FenceKeywordRegistry KeywordRegistry => _fenceKeywords;

}
