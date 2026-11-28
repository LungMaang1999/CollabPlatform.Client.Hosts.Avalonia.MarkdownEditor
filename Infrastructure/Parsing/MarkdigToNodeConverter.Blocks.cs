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
    internal List<MarkdownNode> ConvertBlocks(
        ContainerBlock rootContainer,
        ICollection<DiagnosticMessage> diagnostics,
        string source)
    {
        ArgumentNullException.ThrowIfNull(rootContainer);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(source);

        if (!ParsedDocumentPipeline.IsEnriched(rootContainer))
        {
            throw new InvalidOperationException(
                "Markdig 文档未经 ParsedDocumentPipeline 的解析侧标记，禁止直接转换；请改走 ParsedDocumentPipeline.ParseAndConvert。");
        }

        CollectFootnoteDefinitions(rootContainer);
        var resultNodes = ConvertChildren(rootContainer, diagnostics, source);

        // 预处理器为让定义进入 FootnoteGroup 追加的隐藏引用段落只用于解析，
        // 不进文档树，否则会多出可见段落与多余回链。
        resultNodes.RemoveAll(IsHiddenFootnoteCarrier);

        foreach (var node in resultNodes)
        {
            PopulateRawMarkdown(node, source);
        }

        // 脚注角标锚点与回链要覆盖「Markdig 原生引用 + 逗号展开出来的引用」，
        // 统一在整棵转换完成后按文档顺序编号，避免两套编号互相撞号。
        AssignFootnoteAnchors(resultNodes);

        return resultNodes;
    }

    private static bool IsHiddenFootnoteCarrier(MarkdownNode node)
    {
        if (node.Type != NodeType.Paragraph || node.Children.Count == 0)
        {
            return false;
        }

        var first = node.Children[0];
        return first.Type == NodeType.Text
            && first.Text is { Length: > 0 } text
            && text[0] == FootnoteReferencePreprocessor.HiddenMarker;
    }

    private List<MarkdownNode> ConvertChildren(
        ContainerBlock rootContainer,
        ICollection<DiagnosticMessage> diagnostics,
        string source)
    {
        var resultNodes = new List<MarkdownNode>();

        foreach (var block in rootContainer)
        {
            try
            {
                var node = ConvertBlock(block, diagnostics, source);
                if (node is not null)
                {
                    if (UnclosedBlockMarker.IsUnclosed(block))
                    {
                        node.SetDerivedAttribute(MarkdownAttributes.Unclosed, "true");
                        if (TryGetUnclosedFenceLabel(block, out var fenceLabel))
                        {
                            diagnostics.Add(new DiagnosticMessage
                            {
                                Severity = DiagnosticSeverity.Warning,
                                Code = "FENCED_BLOCK_UNCLOSED",
                                Message = $"{fenceLabel}围栏未闭合，已按到文档末尾处理；补上闭合引号行后恢复。",
                                Range = node.Range
                            });
                        }
                    }

                    resultNodes.Add(node);
                }
            }
            catch (Exception ex)
            {
                diagnostics.Add(new DiagnosticMessage
                {
                    Severity = DiagnosticSeverity.Warning,
                    Code = "BLOCK_CONVERSION_FAILED",
                    Message = $"Failed to convert block {block.GetType().FullName}: {ex.Message}",
                    Range = BlockRangeProjector.Get(block)
                });
            }
        }

        return resultNodes;
    }

    /// <summary>未闭合围栏块的中文名，用于诊断文案；其余块不额外报诊断。</summary>
    private static bool TryGetUnclosedFenceLabel(Block block, out string label)
    {
        switch (block)
        {
            case CollapseBlock:
                label = "折叠块";
                return true;
            case TocpicBlock:
                label = "目录块";
                return true;
            case ColorBlock:
                label = "颜色块";
                return true;
            default:
                label = string.Empty;
                return false;
        }
    }

    /// <summary>块内列表的最大嵌套层数；无序、有序列表同等计入。</summary>
    private static int ComputeListDepth(IReadOnlyList<MarkdownNode> nodes)
    {
        var depth = 0;
        foreach (var node in nodes)
        {
            // 只沿“列表 → 列表项 → 子列表”这条链数层级；
            // 列表项里嵌的折叠/引用等容器不参与目录深度。
            var current = node.Type switch
            {
                NodeType.UnorderedList or NodeType.OrderedList => 1 + ComputeListDepth(node.Children),
                NodeType.ListItem or NodeType.TaskListItem => ComputeListDepth(node.Children),
                _ => 0,
            };
            if (current > depth)
            {
                depth = current;
            }
        }

        return depth;
    }

    private MarkdownNode? ConvertBlock(
        Block block,
        ICollection<DiagnosticMessage> diagnostics,
        string source)
    {
        var range = BlockRangeProjector.Get(block);

        switch (block)
        {
            case HeadingBlock heading:
                var headingNode = _nodeFactory.Create(NodeType.Heading, NodeCategory.Block, range: range);
                headingNode.Level = heading.Level;
                ProcessInlines(heading.Inline, headingNode, diagnostics);
                headingNode.Text = GetInlineText(headingNode);
                return headingNode;

            case ParagraphBlock paragraph:
                var paragraphNode = _nodeFactory.Create(NodeType.Paragraph, NodeCategory.Block, range: range);
                ProcessInlines(paragraph.Inline, paragraphNode, diagnostics);
                paragraphNode.Text = GetInlineText(paragraphNode);
                return paragraphNode;

            case ListBlock listBlock:
                var listType = listBlock.IsOrdered
                     ? NodeType.OrderedList
                     : NodeType.UnorderedList;

                var listNode = _nodeFactory.Create(
                    listType,
                    NodeCategory.Container,
                    range: range);

                foreach (var item in listBlock)
                {
                    if (item is not ListItemBlock listItem)
                    {
                        continue;
                    }

                    var isTaskItem = TryGetTaskState(listItem, out var isChecked);
                    var itemNode = _nodeFactory.Create(
                        isTaskItem ? NodeType.TaskListItem : NodeType.ListItem,
                        NodeCategory.Container,
                        range: BlockRangeProjector.Get(listItem));

                    if (isTaskItem)
                    {
                        itemNode.SetDerivedAttribute("checked", isChecked ? "true" : "false");
                    }

                    var itemChildren = ConvertChildren(listItem, diagnostics, source);
                    foreach (var child in itemChildren)
                    {
                        itemNode.AddChild(child);
                    }

                    itemNode.Text = GetInlineText(itemNode);
                    listNode.AddChild(itemNode);
                }

                return listNode;

            case QuoteBlock quoteBlock:
                {
                    var quoteChildren = ConvertChildren(quoteBlock, diagnostics, source);

                    // 类型在节点创建前定下，此后不再改 Type/Category。
                    var classification = QuoteLabelClassifier.Classify(ReadFirstLineText(quoteChildren));
                    var quoteType = classification.Kind == QuoteLabelKind.CustomBlock
                        ? NodeType.Custom
                        : NodeType.Quote;
                    var quoteCategory = classification.Kind == QuoteLabelKind.CustomBlock
                        ? NodeCategory.Block
                        : NodeCategory.Container;

                    var quoteNode = _nodeFactory.Create(quoteType, quoteCategory, range: range);
                    foreach (var child in quoteChildren)
                    {
                        quoteNode.AddChild(child);
                    }

                    ApplyQuoteLabel(quoteNode, quoteChildren, classification);
                    return quoteNode;
                }

            case CollapseBlock collapseBlock:
                {
                    var collapseNode = _nodeFactory.Create(
                        NodeType.Collapse,
                        NodeCategory.Container,
                        range: range);

                    var collapseTitle = string.IsNullOrWhiteSpace(collapseBlock.Title)
                        ? "详细信息"
                        : collapseBlock.Title.Trim();
                    collapseNode.SetDerivedAttribute("collapse-title", collapseTitle);
                    if (collapseBlock.Open)
                    {
                        // 只有显式 open 才落属性：缺省即收起，渲染层据此输出裸 open 属性。
                        collapseNode.SetDerivedAttribute("collapse-open", "true");
                    }

                    collapseNode.Text = collapseTitle;

                    var collapseChildren = ConvertChildren(collapseBlock, diagnostics, source);
                    foreach (var child in collapseChildren)
                    {
                        collapseNode.AddChild(child);
                    }

                    return collapseNode;
                }

            case TocpicBlock tocpicBlock:
                {
                    var tocpicNode = _nodeFactory.Create(
                        NodeType.Tocpic,
                        NodeCategory.Container,
                        range: range);

                    var tocpicChildren = ConvertChildren(tocpicBlock, diagnostics, source);
                    foreach (var child in tocpicChildren)
                    {
                        tocpicNode.AddChild(child);
                    }

                    tocpicNode.Text = GetInlineText(tocpicNode);

                    // 目录深度＝块内列表的最大嵌套层数（无序/有序都算），供属性面板只读项展示。
                    var tocDepth = ComputeListDepth(tocpicChildren);
                    if (tocDepth > 0)
                    {
                        tocpicNode.SetDerivedAttribute("toc-depth", tocDepth.ToString(CultureInfo.InvariantCulture));
                    }

                    return tocpicNode;
                }

            case Table tableBlock:
                var tableNode = _nodeFactory.Create(
                    NodeType.Table,
                    NodeCategory.Container,
                    range: range);

                // 列对齐：Markdig 会把分隔行的 :--- / ---: / :---: 解析到 ColumnDefinitions。
                // 渲染层需要每个单元格知道自己的对齐方式，这里在解析期直接下推到 TableCell 节点。
                var columnAligns = tableBlock.ColumnDefinitions;

                foreach (var rowObj in tableBlock)
                {
                    if (rowObj is not TableRow rowBlock)
                    {
                        continue;
                    }

                    var rowNode = _nodeFactory.Create(
                        NodeType.TableRow,
                        NodeCategory.Container,
                        range: BlockRangeProjector.Get(rowBlock));

                    int colIndex = 0;
                    foreach (var cellObj in rowBlock)
                    {
                        if (cellObj is not TableCell cellBlock)
                        {
                            continue;
                        }

                        var cellNode = _nodeFactory.Create(
                            NodeType.TableCell,
                            NodeCategory.Container,
                            range: BlockRangeProjector.Get(cellBlock));

                        cellNode.IsTableHeader = rowBlock.IsHeader;

                        // 把该单元格所在列的对齐方式记下来：渲染时据此加 text-align。
                        if (columnAligns is not null
                            && colIndex < columnAligns.Count)
                        {
                            var align = columnAligns[colIndex].Alignment switch
                            {
                                TableColumnAlign.Left => "left",
                                TableColumnAlign.Right => "right",
                                TableColumnAlign.Center => "center",
                                _ => null
                            };
                            if (align is not null)
                            {
                                cellNode.SetDerivedAttribute("column-align", align);
                            }
                        }

                        var cellChildren = ConvertChildren(cellBlock, diagnostics, source);
                        foreach (var child in cellChildren)
                        {
                            cellNode.AddChild(child);
                        }

                        cellNode.Text = GetInlineText(cellNode);
                        rowNode.AddChild(cellNode);
                        colIndex++;
                    }

                    // 表格行内的裸 `||` 会先被表格切成空单元格，剧透无法成立。
                    // 只看源文本是否真含裸 `||`：合法空单元格（`| a |  | b |`）本来就没有 `||`，
                    // 不能因为单元格文本为空就误报；`\|\|` 是作者显式转义，也不算裸管道。
                    // 这里只提示、不改写原文：改写会改变作者声明的列数。
                    var rowRange = BlockRangeProjector.Get(rowBlock);
                    if (!rowBlock.IsHeader && ContainsBareDoublePipe(ExtractRaw(source, rowRange)))
                    {
                        diagnostics.Add(new DiagnosticMessage
                        {
                            Severity = DiagnosticSeverity.Warning,
                            Code = "SPOILER_PIPE_IN_TABLE",
                            Message = "表格行内的裸 `||` 已按列分隔处理；如需剧透请写成 `\\|\\|内容\\|\\|`。",
                            Range = rowRange
                        });
                    }

                    tableNode.AddChild(rowNode);
                }

                return tableNode;

            case FootnoteGroup footnoteGroup:
                {
                    var groupNode = _nodeFactory.Create(
                        NodeType.FootnoteGroup,
                        NodeCategory.Container,
                        range: range);

                    foreach (var blockObj in footnoteGroup)
                    {
                        if (blockObj is not Footnote footnoteBlock)
                        {
                            continue;
                        }

                        var footnoteNode = _nodeFactory.Create(
                            NodeType.Footnote,
                            NodeCategory.Container,
                            range: BlockRangeProjector.Get(footnoteBlock));

                        // 保留用户原始标签作为显示文本（数字 42、字母 alpha 等），
                        // 锚点用确定性 slug；多处引用时 backrefs 记录每个引用的锚点。
                        var label = ExtractFootnoteLabel(footnoteBlock.Label);
                        var slug = BuildFootnoteSlug(label, footnoteBlock.Order);

                        footnoteNode.SetDerivedAttribute("label", label);
                        footnoteNode.SetDerivedAttribute("slug", slug);
                        footnoteNode.SetDerivedAttribute("id", "fn-" + slug);

                        var children = ConvertChildren(footnoteBlock, diagnostics, source);
                        foreach (var child in children)
                        {
                            footnoteNode.AddChild(child);
                        }

                        groupNode.AddChild(footnoteNode);
                    }

                    return groupNode;
                }

            case UserBlock userBlock:
                return BuildUserBlock(userBlock, diagnostics, source);

            case MathBlock mathBlock:
                return _nodeFactory.Create(
                    NodeType.MathBlock,
                    NodeCategory.Block,
                    text: mathBlock.Lines.ToString().TrimEnd('\r', '\n'),
                    range: range);

            case ImageMatrixBlock matrixBlock:
                return _nodeFactory.Create(
                    NodeType.ImageMatrix,
                    NodeCategory.Block,
                    text: matrixBlock.Lines.ToString().TrimEnd('\r', '\n'),
                    range: range);

            case PoemBlock poemBlock:
                {
                    var poemNode = _nodeFactory.Create(
                        NodeType.PoemBlock,
                        NodeCategory.Block,
                        text: poemBlock.Lines.ToString().TrimEnd('\r', '\n'),
                        range: range);
                    poemNode.SetDerivedAttribute("poem-type", poemBlock.PoemType.ToString());
                    poemNode.SetDerivedAttribute("poem-alias", poemBlock.Alias);
                    ApplyPoemLayout(poemNode, poemBlock.Layout);
                    return poemNode;
                }

            case TimelineBlock timelineBlock:
                return BuildTimeline(timelineBlock, range, diagnostics);

            case RadarBlock radarBlock:
                return BuildRadar(radarBlock, range);

            case ColorBlock colorBlock:
                return _nodeFactory.Create(
                    NodeType.ColorBlock,
                    NodeCategory.Block,
                    text: colorBlock.Lines.ToString().TrimEnd('\r', '\n'),
                    range: range);

            case FencedCodeBlock codeBlock:
                {
                    var codeText = codeBlock.Lines.ToString();

                    var infoToken = codeBlock.Info?
                        .Trim()
                        .Split(InfoStringSeparators, StringSplitOptions.RemoveEmptyEntries)
                        .FirstOrDefault();

                    var fenceEntry = _fenceKeywords.ResolveExact(FenceFamily.CodeFence, infoToken);

                    if (fenceEntry?.Target is FenceTarget.Math)
                    {
                        return _nodeFactory.Create(
                            NodeType.MathBlock,
                            NodeCategory.Block,
                            text: codeText.TrimEnd('\r', '\n'),
                            range: range);
                    }

                    if (fenceEntry?.Target is FenceTarget.Mermaid)
                    {
                        return _nodeFactory.Create(
                            NodeType.Mermaid,
                            NodeCategory.Block,
                            text: codeText.TrimEnd('\r', '\n'),
                            range: range);
                    }

                    if (fenceEntry?.Target is FenceTarget.ImageMatrix)
                    {
                        return _nodeFactory.Create(
                            NodeType.ImageMatrix,
                            NodeCategory.Block,
                            text: codeText.TrimEnd('\r', '\n'),
                            range: range);
                    }

                    if (fenceEntry?.Target is FenceTarget.QrCode)
                    {
                        var qrNode = _nodeFactory.Create(
                            NodeType.QrCode,
                            NodeCategory.Block,
                            text: codeText.TrimEnd('\r', '\n'),
                            range: range);

                        // Markdig 把围栏 info 拆为 Info（首词）与 Arguments（其余部分），
                        // 选项解析器负责合并；产物按源码顺序落属性，顺序影响渲染字节。
                        foreach (var option in QrInfoOptionsParser.Parse(codeBlock.Info, codeBlock.Arguments))
                        {
                            qrNode.SetDerivedAttribute(option.Key, option.Value);
                        }

                        return qrNode;
                    }

                    var codeNode = _nodeFactory.Create(
                        NodeType.CodeBlock,
                        NodeCategory.Block,
                        text: codeText,
                        range: range);

                    if (!string.IsNullOrWhiteSpace(infoToken))
                    {
                        codeNode.SetDerivedAttribute("language", infoToken);
                    }

                    return codeNode;
                }

            case YamlFrontMatterBlock yamlBlock:
                {
                    var yamlText = yamlBlock.Lines.ToString();

                    return _nodeFactory.Create(
                        NodeType.YamlFrontMatter,
                        NodeCategory.Block,
                        text: yamlText,
                        range: range);
                }

            case HtmlBlock htmlBlock when htmlBlock.Type == HtmlBlockType.Comment:
                // 注释不是内容：整块丢弃，源码仍保留在编辑区。
                return null;

            case HtmlBlock htmlBlock:
                {
                    var htmlText = htmlBlock.Lines.ToString();
                    var node = _nodeFactory.Create(
                        NodeType.HtmlBlock,
                        NodeCategory.Block,
                        text: htmlText,
                        range: range);

                    PopulateHtmlBlock(node, htmlText, range, diagnostics);

                    return node;
                }

            case DividerBlock dividerBlock:
                {
                    var dividerNode = _nodeFactory.Create(
                        NodeType.Divider,
                        NodeCategory.Leaf,
                        text: dividerBlock.Label,
                        range: range);

                    dividerNode.SetDerivedAttribute(DividerSyntax.TextAttribute, dividerBlock.Label);
                    dividerNode.SetDerivedAttribute(
                        DividerSyntax.LineAttribute,
                        dividerBlock.Dashed ? DividerSyntax.LineDashed : DividerSyntax.LineSolid);
                    return dividerNode;
                }

            case AnchorMatrixBlock anchorMatrix:
                {
                    var matrixNode = _nodeFactory.Create(
                        NodeType.AnchorMatrix,
                        NodeCategory.Leaf,
                        text: anchorMatrix.RawText,
                        range: range);

                    matrixNode.SetDerivedAttribute(
                        AnchorMatrixSyntax.DepthAttribute,
                        anchorMatrix.Depth.ToString());
                    matrixNode.SetDerivedAttribute(
                        AnchorMatrixSyntax.ColsAttribute,
                        anchorMatrix.Cols.ToString());
                    return matrixNode;
                }

            case ThematicBreakBlock:
                return _nodeFactory.Create(NodeType.ThematicBreak, NodeCategory.Leaf, range: range);

            case LinkReferenceDefinitionGroup:
                return null;

            default:
                diagnostics.Add(new DiagnosticMessage
                {
                    Severity = DiagnosticSeverity.Warning,
                    Code = "UNSUPPORTED_BLOCK_TYPE",
                    Message = $"Unsupported block element: {block.GetType().FullName}",
                    Range = range
                });

                return null;
        }
    }

    /// <summary>
    /// 用户块落到 <see cref="NodeType.Custom"/>：custom-kind 取定义 Id，
    /// 行内 key=value 原样落属性，EOF 未闭合额外落 unclosed。
    /// 定义声明的属性约束（默认值/取值/必填/未知键）与内容模型在此生效。
    /// </summary>
    private MarkdownNode BuildUserBlock(
        UserBlock userBlock,
        ICollection<DiagnosticMessage> diagnostics,
        string source)
    {
        var node = _nodeFactory.Create(
            NodeType.Custom,
            NodeCategory.Container,
            range: userBlock.Range);

        node.Text = userBlock.Header;

        var headerLine = Math.Max(1, userBlock.Line + 1);
        var headerColumn = Math.Max(1, userBlock.Column + 1);
        var headerRange = new SourceRange
        {
            StartOffset = Math.Max(0, userBlock.Span.Start),
            Length = userBlock.Header.Length,
            StartLine = headerLine,
            StartColumn = headerColumn,
            EndLine = headerLine,
            EndColumn = headerColumn + userBlock.Header.Length
        };

        var sourceAttributes = new List<KeyValuePair<string, string>>(userBlock.Attributes.Count);
        foreach (var attribute in userBlock.Attributes)
        {
            // 派生键由解析结果决定，不接受源码覆盖。
            if (attribute.Key is "custom-kind" or MarkdownAttributes.Unclosed)
            {
                continue;
            }
            // 来源标记 Source：这是源码内联值，重解析后优先级最高。
            node.SetSourceAttribute(attribute.Key, attribute.Value);
            sourceAttributes.Add(attribute);
        }

        UserBlockConstraintValidator.ApplyAttributes(
            userBlock.Definition,
            sourceAttributes,
            node,
            diagnostics,
            headerRange);

        node.SetDerivedAttribute("custom-kind", userBlock.Definition.Id);

        if (!userBlock.Closed)
        {
            node.SetDerivedAttribute(MarkdownAttributes.Unclosed, "true");
        }

        foreach (var child in ConvertChildren(userBlock, diagnostics, source))
        {
            node.AddChild(child);
        }

        UserBlockConstraintValidator.ValidateContent(userBlock.Definition, node, diagnostics);

        return node;
    }

    // ── 时间线围栏展开 ────────────────────────────────────────────────

    /// <summary>
    /// 把首行标签的识别结果落到已创建好的节点上。识别本身在
    /// <see cref="QuoteLabelClassifier"/>，这里只做结构性消费。
    /// </summary>
    private static void ApplyQuoteLabel(
        MarkdownNode quoteNode,
        List<MarkdownNode> quoteChildren,
        QuoteLabelClassification classification)
    {
        if (classification.Kind == QuoteLabelKind.None)
        {
            return;
        }

        var firstParagraph = quoteChildren
            .FirstOrDefault(child => child.Type == NodeType.Paragraph);
        if (firstParagraph is null)
        {
            return;
        }

        if (classification.Kind == QuoteLabelKind.CustomBlock)
        {
            quoteNode.SetDerivedAttribute("custom-kind", classification.MappedKind);
        }
        else
        {
            quoteNode.SetDerivedAttribute("admonition", classification.MappedKind);
            quoteNode.SetDerivedAttribute("admonition-title", classification.Title);
        }

        ConsumeInlinePrefix(firstParagraph, classification.PrefixLength);
        RemoveLeadingLineBreaks(firstParagraph);

        if (classification.Kind == QuoteLabelKind.CustomBlock)
        {
            firstParagraph.Text = BuildInlineText(firstParagraph.Children);
            quoteNode.Text = GetInlineText(quoteNode);
        }
    }

    private static string? ReadFirstLineText(List<MarkdownNode> children)
    {
        var firstParagraph = children.FirstOrDefault(child => child.Type == NodeType.Paragraph);
        return firstParagraph is null ? null : ReadFirstLineText(firstParagraph);
    }

    private static void ConsumeInlinePrefix(MarkdownNode firstParagraph, int remaining)
    {
        while (remaining > 0 && firstParagraph.Children.Count > 0)
        {
            var child = firstParagraph.Children[0];

            if (child.Type == NodeType.LineBreak || child.Type != NodeType.Text)
            {
                break;
            }

            if (child.Text.Length <= remaining)
            {
                remaining -= child.Text.Length;
                firstParagraph.RemoveChild(child);
            }
            else
            {
                child.Text = child.Text.Substring(remaining);
                remaining = 0;
            }
        }
    }

    private static void RemoveLeadingLineBreaks(MarkdownNode firstParagraph)
    {
        while (firstParagraph.Children.Count > 0 &&
               firstParagraph.Children[0].Type == NodeType.LineBreak)
        {
            firstParagraph.RemoveChild(firstParagraph.Children[0]);
        }
    }

    private static string? ReadFirstLineText(MarkdownNode paragraph)
    {
        var builder = new System.Text.StringBuilder();

        foreach (var child in paragraph.Children)
        {
            if (child.Type == NodeType.LineBreak)
            {
                break;
            }

            if (child.Type == NodeType.Text)
            {
                builder.Append(child.Text);
            }
        }

        var line = builder.ToString();
        return line.Length == 0 ? null : line;
    }


}
