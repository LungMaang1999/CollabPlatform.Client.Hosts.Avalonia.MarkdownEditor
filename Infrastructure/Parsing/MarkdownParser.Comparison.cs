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
    private static bool MiddleMatchesProbe(
        IReadOnlyList<MarkdownNode> probe,
        IReadOnlyList<MarkdownNode> middle,
        int probeIndex,
        int count,
        int probeStart,
        int probeStartLine,
        int middleStart,
        int middleStartLine)
    {
        if (count != middle.Count || probeIndex + count > probe.Count) return false;

        for (var i = 0; i < count; i++)
        {
            var m = middle[i];
            var expected = new ExpectedBlock(
                m,
                middleStart + m.Range.StartOffset,
                middleStartLine + m.Range.StartLine - 1,
                middleStartLine + m.Range.EndLine - 1);
            if (!BlockSubtreeEqual(expected, probe[probeIndex + i], probeStart, probeStartLine))
            {
                return false;
            }
        }

        return true;
    }

    // 探测切片的开头是否依次出现期望的旧块（结构与相对坐标完全一致，忽略 Id/样式）。
    private static bool BlocksPrefixEqual(
        IReadOnlyList<MarkdownNode> probe,
        IReadOnlyList<ExpectedBlock> expected,
        int sliceStart,
        int sliceStartLine)
    {
        if (probe.Count < expected.Count) return false;
        for (var i = 0; i < expected.Count; i++)
        {
            if (!BlockSubtreeEqual(expected[i], probe[i], sliceStart, sliceStartLine)) return false;
        }
        return true;
    }

    // 探测切片的结尾是否依次出现期望的旧块。
    private static bool BlocksSuffixEqual(
        IReadOnlyList<MarkdownNode> probe,
        IReadOnlyList<ExpectedBlock> expected,
        int sliceStart,
        int sliceStartLine)
    {
        if (probe.Count < expected.Count) return false;
        var offset = probe.Count - expected.Count;
        for (var i = 0; i < expected.Count; i++)
        {
            if (!BlockSubtreeEqual(expected[i], probe[offset + i], sliceStart, sliceStartLine)) return false;
        }
        return true;
    }

    // 探测切片与旧树的等价比较必须忽略文档级派生的锚点属性：
    // 切片按局部算序号，旧树是整文档算的，两边本来就不该相等。
    private static bool IsDocumentDerivedAnchorKey(string key) =>
        string.Equals(key, "slug", StringComparison.Ordinal)
        || string.Equals(key, "anchor-index", StringComparison.Ordinal)
        || string.Equals(key, "anchor-group-size", StringComparison.Ordinal)
        || string.Equals(key, "anchor-group-ids", StringComparison.Ordinal);

    private static int CountComparableAttributes(MarkdownNode node)
    {
        var count = node.Attributes.Count;
        foreach (var key in node.Attributes.Keys)
        {
            if (IsDocumentDerivedAnchorKey(key))
            {
                count--;
            }
        }

        return count;
    }

    // 块结构等价：类型/层级/文本/Raw/属性/全部后代一致，且切片局部坐标与
    // 期望的新文档坐标一致（不含 Id/样式）。
    private static bool BlockSubtreeEqual(
        ExpectedBlock expected,
        MarkdownNode actual,
        int sliceStart,
        int sliceStartLine)
    {
        var node = expected.Node;
        var range = actual.Range;
        var rangeMatches = range.StartOffset == expected.NewStart - sliceStart
            && range.Length == node.Range.Length
            && range.StartLine == expected.NewStartLine - sliceStartLine + 1
            && range.EndLine == expected.NewEndLine - sliceStartLine + 1
            && range.StartColumn == node.Range.StartColumn
            && range.EndColumn == node.Range.EndColumn;

        if (!rangeMatches
            || node.Type != actual.Type
            || node.Category != actual.Category
            || node.Level != actual.Level
            || !string.Equals(node.Text, actual.Text, StringComparison.Ordinal)
            || !string.Equals(node.RawMarkdown, actual.RawMarkdown, StringComparison.Ordinal)
            || CountComparableAttributes(node) != CountComparableAttributes(actual)
            || node.Children.Count != actual.Children.Count)
        {
            return false;
        }

        foreach (var pair in node.Attributes)
        {
            // 标题锚点是文档级派生值：探测切片按局部算会得到不同序号，
            // 这里跳过它们，最终树拼好后再统一重算。
            if (IsDocumentDerivedAnchorKey(pair.Key))
            {
                continue;
            }

            if (!actual.Attributes.TryGetValue(pair.Key, out var value)
                || !string.Equals(value, pair.Value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        // 后代期望坐标 = 旧坐标叠加与块首相同的整体平移量，递归沿用。
        var offsetShift = expected.NewStart - node.Range.StartOffset;
        var lineShift = expected.NewStartLine - node.Range.StartLine;
        for (var i = 0; i < node.Children.Count; i++)
        {
            var child = node.Children[i];
            var expectedChild = new ExpectedBlock(
                child,
                child.Range.StartOffset + offsetShift,
                child.Range.StartLine + lineShift,
                child.Range.EndLine + lineShift);
            if (!BlockSubtreeEqual(expectedChild, actual.Children[i], sliceStart, sliceStartLine))
            {
                return false;
            }
        }

        return true;
    }

    // 递归检测块子树内是否存在未闭合围栏（含嵌套在列表/引用中的围栏）。
    // 以 unclosed 属性为准：代码/公式/图片矩阵/诗词/时间线/雷达图由解析侧
    // UnclosedBlockMarker 标记，用户自定义块由 UserBlock.Closed 标记；新增类型无需改动这里。
    private static bool ContainsUnclosedFence(IEnumerable<MarkdownNode> nodes)
    {
        foreach (var node in nodes)
        {
            if (node.Attributes.ContainsKey(MarkdownAttributes.Unclosed))
            {
                return true;
            }
            if (ContainsUnclosedFence(node.Children)) return true;
        }
        return false;
    }

    // 从行首 pos 起跨过所有连续的纯空白空行，返回第一个非空行行首（或 EOF）。
    private static int ConsumeBlankLines(string text, int pos)
    {
        while (pos < text.Length && IsBlankLineAt(text, pos))
        {
            pos = SkipLine(text, pos);
        }
        return pos;
    }

    // pos 是否位于一条纯空白（空格/制表符）空行的行首（含文档末尾）。
    private static bool IsBlankLineAt(string text, int pos)
    {
        if (pos >= text.Length) return true;
        var p = pos;
        while (p < text.Length && (text[p] == ' ' || text[p] == '\t')) p++;
        return p >= text.Length || text[p] == '\n' || text[p] == '\r';
    }

    // 返回从行首 pos 开始的下一非空行行首（跨过整行含换行符）。
    private static int SkipLine(string text, int pos)
    {
        var p = pos;
        while (p < text.Length && text[p] != '\n') p++;
        return p >= text.Length ? text.Length : p + 1;
    }

    private static int GetLineStartAfter(string text, int offset)
    {
        var pos = Math.Clamp(offset, 0, text.Length);
        while (pos < text.Length && text[pos] != '\n')
        {
            pos++;
        }
        return pos >= text.Length ? text.Length : pos + 1;
    }

    // 深克隆块子树并在同一趟递归里平移坐标，规则与 ShiftBlockRange 一致：
    // 默认空 Range 不平移；子节点“起点在父块之前”的伪坐标按轴跳过。
    private static MarkdownNode CloneAndShiftBlock(MarkdownNode node, int offsetDelta, int lineDelta)
    {
        var range = node.Range;
        SourceRange shifted = range;
        var hasRange = range.StartOffset != 0 || range.Length != 0 || range.StartLine > 1;
        if (range.StartOffset >= 0 && hasRange)
        {
            shifted = new SourceRange
            {
                StartOffset = range.StartOffset + offsetDelta,
                Length = range.Length,
                StartLine = range.StartLine + lineDelta,
                StartColumn = range.StartColumn,
                EndLine = range.EndLine + lineDelta,
                EndColumn = range.EndColumn
            };
        }

        var clone = new MarkdownNode(node.Id, node.LocalStyle)
        {
            Type = node.Type,
            Category = node.Category,
            Text = node.Text,
            RawMarkdown = node.RawMarkdown,
            Level = node.Level,
            Range = shifted,
            StyleId = node.StyleId,
            IsTableHeader = node.IsTableHeader,
            IsSynthetic = node.IsSynthetic
        };

        foreach (var pair in node.Attributes)
        {
            clone.Attributes[pair.Key] = pair.Value;
        }

        // 来源与实例回退层必须一并克隆：否则被复用的旧块会退化成“来源未知的实例值”，
        // 在重解析时错误地压过定义默认值。
        foreach (var pair in node.AttributeSources)
        {
            clone.AttributeSources[pair.Key] = pair.Value;
        }

        foreach (var pair in node.InstanceAttributes)
        {
            clone.InstanceAttributes[pair.Key] = pair.Value;
        }

        // 手动挂接：AddChild 会把孩子从旧树摘除。包含判定用原始坐标。
        foreach (var child in node.Children)
        {
            var cr = child.Range;
            var childOffsetDelta = cr.StartOffset < range.StartOffset ? 0 : offsetDelta;
            var childLineDelta = cr.StartLine < range.StartLine ? 0 : lineDelta;
            var childClone = CloneAndShiftBlock(child, childOffsetDelta, childLineDelta);
            childClone.Parent = clone;
            clone.Children.Add(childClone);
        }

        return clone;
    }

    private static List<MarkdownNode> FlattenConcreteBlocks(MarkdownNode node)
    {
        var result = new List<MarkdownNode>();
        CollectConcreteBlocks(node, result);
        return result;
    }

    private static void CollectConcreteBlocks(MarkdownNode node, List<MarkdownNode> result)
    {
        foreach (var child in node.Children)
        {
            if (child.Type is NodeType.Document or NodeType.Section)
            {
                CollectConcreteBlocks(child, result);
            }
            else
            {
                result.Add(child);
            }
        }
    }

    private static int GetLineStart(string source, int offset)
    {
        var start = Math.Clamp(offset, 0, source.Length);
        while (start > 0 && source[start - 1] != '\n')
        {
            start--;
        }
        return start;
    }

    private static int CountLineBreaks(ReadOnlySpan<char> text)
    {
        var count = 0;
        foreach (var c in text)
        {
            if (c == '\n') count++;
        }
        return count;
    }

    private static void ShiftBlockRange(MarkdownNode node, int offsetDelta, int lineDelta)
    {
        var range = node.Range;
        // 默认空 Range（0:0/ln1，如空表格单元格）不平移，与全量解析保持一致。
        var hasRange = range.StartOffset != 0 || range.Length != 0 || range.StartLine > 1;
        if (range.StartOffset >= 0 && hasRange)
        {
            node.Range = new SourceRange
            {
                StartOffset = range.StartOffset + offsetDelta,
                Length = range.Length,
                StartLine = range.StartLine + lineDelta,
                StartColumn = range.StartColumn,
                EndLine = range.EndLine + lineDelta,
                EndColumn = range.EndColumn
            };
        }

        foreach (var child in node.Children)
        {
            // 跨行未闭合行内结构可能产生“起点在父块之前”的伪坐标（行号仍
            // 有效），偏移与行号分别判定；子节点超出只覆盖首行的父块是正常的。
            var cr = child.Range;
            var offsetStartsOutside = cr.StartOffset < range.StartOffset;
            var lineStartsOutside = cr.StartLine < range.StartLine;
            ShiftBlockRange(
                child,
                offsetStartsOutside ? 0 : offsetDelta,
                lineStartsOutside ? 0 : lineDelta);
        }
    }

}
