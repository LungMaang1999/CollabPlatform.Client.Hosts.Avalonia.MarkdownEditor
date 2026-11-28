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
    /// <summary>
    /// 定义变更后的定向重解析：只重解析源码里出现“变化定义”围栏、或旧树里
    /// 带变化 custom-kind 的顶层块，其余块按引用复用。
    /// </summary>
    public MarkdownNode ReparseForUserBlockChange(
        string source,
        MarkdownNode previousRoot,
        UserBlockSyntaxChange change)
    {
        var root = ReparseForUserBlockChangeInner(source, previousRoot, change);

        // 定义变更只会重解析部分块，但锚点与锚点链接仍是文档级派生数据，统一重算。
        HeadingAnchorResolver.Apply(root);
        return root;
    }

    private MarkdownNode ReparseForUserBlockChangeInner(
        string source,
        MarkdownNode previousRoot,
        UserBlockSyntaxChange change)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(previousRoot);
        ArgumentNullException.ThrowIfNull(change);

        var runtime = GetRuntime(change.Definitions);
        if (!change.HasChanges)
        {
            return previousRoot;
        }

        var previousBlocks = FlattenConcreteBlocks(previousRoot);
        if (previousBlocks.Count == 0)
        {
            return previousRoot;
        }

        var changedDefinitions = change.Definitions
            .Where(definition => change.ChangedIds.Contains(definition.Id))
            .ToList();

        // 首词分派声明一变，旧树里“本来不是块”的行可能变成块，而这些行没有旧块可失效。
        // 增量失效兜不住，只能整篇重建；否则新形态在增量解析里静默不生效。
        // 只看定义声明（opens），不针对具体元素写分支。
        if (changedDefinitions.Any(definition => !string.IsNullOrEmpty(definition.Opens)))
        {
            return FullRebuildForDefinitions(source, previousRoot, runtime);
        }

        var invalidated = new bool[previousBlocks.Count];
        for (var i = 0; i < previousBlocks.Count; i++)
        {
            invalidated[i] = ReferencesChangedDefinition(previousBlocks[i], change.ChangedIds)
                || ContainsChangedFence(source, previousBlocks[i].Range, changedDefinitions)
                || MatchesChangedAppliesTo(previousBlocks[i], changedDefinitions);
        }

        if (!invalidated.Any(flag => flag))
        {
            // 没有任何块依赖变化的定义：整棵树原样复用，连 Section 都不重建。
            return previousRoot;
        }

        var merged = new List<MarkdownNode>(previousBlocks.Count + 4);
        var priorTreeNodes = new HashSet<MarkdownNode>();

        var index = 0;
        while (index < previousBlocks.Count)
        {
            if (!invalidated[index])
            {
                merged.Add(previousBlocks[index]);
                priorTreeNodes.Add(previousBlocks[index]);
                index++;
                continue;
            }

            var last = index;
            while (last + 1 < previousBlocks.Count && invalidated[last + 1])
            {
                last++;
            }

            var sliceStart = GetLineStart(source, previousBlocks[index].Range.StartOffset);
            var sliceEnd = GetLineStartAfter(source, previousBlocks[last].Range.EndOffset);
            if (sliceStart < 0 || sliceEnd < sliceStart || sliceEnd > source.Length)
            {
                return FullRebuildForDefinitions(source, previousRoot, runtime);
            }

            var sliceBlocks = TryConvertSlice(source.Substring(sliceStart, sliceEnd - sliceStart), runtime);
            if (sliceBlocks is null)
            {
                return FullRebuildForDefinitions(source, previousRoot, runtime);
            }

            var lineDelta = CountLineBreaks(source.AsSpan(0, sliceStart));
            foreach (var block in sliceBlocks)
            {
                ShiftBlockRange(block, sliceStart, lineDelta);
            }

            merged.AddRange(sliceBlocks);
            index = last + 1;
        }

        var root = _sectionBuilder.Build(merged, priorTreeNodes);
        _identityMatcher.Match(previousRoot, root);
        return root;
    }

    public MarkdownNode UpdateUserBlockDefinitions(
        MarkdownDocument document,
        IReadOnlyList<UserBlockDefinition> definitions,
        UserBlockComposition? composition = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(definitions);

        var nextComposition = composition ?? document.Composition;

        // 定义集合存“来源形态”（ref 原文保留），解析运行时要“展开形态”（渲染器/解析器不见 ref）。
        var expanded = UserBlockCompositionRules.ExpandAll(definitions, nextComposition);

        var changedIds = new HashSet<string>(
            UserBlockSyntaxFingerprint.ComputeChangedIds(document.UserBlockDefinitions, definitions),
            StringComparer.OrdinalIgnoreCase);

        // 继承传播：父定义变化时，所有继承它的后代都要进 changedIds，
        // 否则只改父定义（围栏字符/别名/属性……）时子定义会留在旧解析树上。
        // 用新旧两套 Extends 关系做传递闭包，覆盖“父改名/换父”这些边也变了的场景。
        PropagateInheritedChanges(changedIds, document.UserBlockDefinitions, definitions);

        // 只改组合单元（片段内容/属性组）时，没有任何一条源定义的语法指纹变化，
        // 但引用者的展开结构变了。按单元本身的规范文本判一次：变了就把全部定义记为
        // 已变更，让引用者整体失效（variant 与 opens 都在“键没带依赖”上栽过）。
        // 只改定义自身的结构不走这条：那由渲染器按结构指纹重渲，不需要重解析。
        if (!string.Equals(
                UserBlockElementsSerializer.Serialize([], document.Composition),
                UserBlockElementsSerializer.Serialize([], nextComposition),
                StringComparison.Ordinal))
        {
            foreach (var definition in definitions)
            {
                changedIds.Add(definition.Id);
            }

            foreach (var definition in document.UserBlockDefinitions)
            {
                changedIds.Add(definition.Id);
            }
        }

        var change = new UserBlockSyntaxChange(expanded, changedIds);
        var root = ReparseForUserBlockChange(document.SourceMarkdown, document.Root, change);

        document.ReplaceParsedRoot(root, document.SourceMarkdown, markChanged: false);
        document.ApplyUserBlockComposition(nextComposition);
        document.ApplyUserBlockDefinitions(definitions);

        // 与编辑命令同一顺序：先按新定义补/清声明默认值，再广播变更，
        // 订阅方（已打开的编辑器）读到的就是“定义 + 默认 + 重解析”的完整状态。
        document.ApplyDeclaredAttributeDefaults();
        document.NotifyUserBlockDefinitionsChanged();
        return root;
    }

    // 继承传播：把 changedIds 沿 Extends 关系做传递闭包（新旧两套关系都算）。
    private static void PropagateInheritedChanges(
        HashSet<string> changedIds,
        IEnumerable<UserBlockDefinition>? previous,
        IEnumerable<UserBlockDefinition>? current)
    {
        if (changedIds.Count == 0) return;

        var relations = new List<(string Child, string Parent)>();
        AddRelations(previous, relations);
        AddRelations(current, relations);
        if (relations.Count == 0) return;

        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var (child, parent) in relations)
            {
                if (changedIds.Contains(parent) && changedIds.Add(child))
                {
                    changed = true;
                }
            }
        }

        static void AddRelations(
            IEnumerable<UserBlockDefinition>? definitions,
            List<(string Child, string Parent)> target)
        {
            if (definitions is null) return;
            foreach (var definition in definitions)
            {
                if (!string.IsNullOrEmpty(definition.Extends))
                {
                    target.Add((definition.Id, definition.Extends!));
                }
            }
        }
    }

    private MarkdownNode FullRebuildForDefinitions(
        string source,
        MarkdownNode previousRoot,
        ParseRuntime runtime)
    {
        var blocks = ParseBlocks(source, new List<DiagnosticMessage>(), runtime);
        var root = _sectionBuilder.Build(blocks);
        _identityMatcher.Match(previousRoot, root);
        return root;
    }

    // 旧树里是否有节点由变化定义产生（含被删除/改名的定义）。
    private static bool ReferencesChangedDefinition(MarkdownNode node, IReadOnlySet<string> changedIds)
    {
        if (node.Type == NodeType.Custom
            && node.Attributes.TryGetValue("custom-kind", out var kind)
            && changedIds.Contains(kind))
        {
            return true;
        }

        foreach (var child in node.Children)
        {
            if (ReferencesChangedDefinition(child, changedIds))
            {
                return true;
            }
        }

        return false;
    }

    // 定义声明的内置目标类型与块类型一致时，该块整体失效：applies-to 定义可以改变
    // 解析产物（如容器的 item-marker），不能只按 custom-kind 或围栏关键字判断。
    // 判定只看定义声明，不针对具体元素写分支。
    private static bool MatchesChangedAppliesTo(
        MarkdownNode node,
        IReadOnlyList<UserBlockDefinition> changedDefinitions)
    {
        foreach (var definition in changedDefinitions)
        {
            if (definition.AppliesTo is not null
                && string.Equals(node.Type.ToString(), definition.AppliesTo, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    // 块源码里是否出现变化定义能识别（或曾经识别）的开围栏行。
    // 只扫变化定义，未变化的元素不会让任何块失效。
    private static bool ContainsChangedFence(
        string source,
        SourceRange range,
        IReadOnlyList<UserBlockDefinition> changedDefinitions)
    {
        if (changedDefinitions.Count == 0 || range.StartOffset < 0)
        {
            return false;
        }

        var start = Math.Clamp(range.StartOffset, 0, source.Length);
        var end = Math.Clamp(range.EndOffset, start, source.Length);

        var pos = start;
        while (pos <= end && pos < source.Length)
        {
            var lineEnd = source.IndexOf('\n', pos);
            if (lineEnd < 0 || lineEnd > end) lineEnd = end;

            if (TryReadUserFenceName(source, pos, lineEnd, out var fenceChar, out var fenceLength, out var name))
            {
                foreach (var definition in changedDefinitions)
                {
                    // 同名跨族互不影响：围栏字符必须在该定义声明的集合内才算命中；
                    // 别名与本名同等参与失效判定（新增别名也要让旧块重扫）。
                    if (definition.UsesFenceChar(fenceChar)
                        && fenceLength >= definition.FenceLength
                        && definition.MatchesKeyword(name))
                    {
                        return true;
                    }
                }
            }

            if (lineEnd >= end) break;
            pos = lineEnd + 1;
        }

        return false;
    }

    // 与 UserBlockParser 相同的开围栏读取：最多三空格缩进 + 定义声明的围栏符 + 名称整词。
    // 围栏符可声明，这里只做“是否可能是围栏符”的粗筛，具体归属由变化定义逐条判定。
    private static bool TryReadUserFenceName(
        string source,
        int lineStart,
        int lineEnd,
        out char fenceChar,
        out int fenceLength,
        out string name)
    {
        fenceChar = '\0';
        fenceLength = 0;
        name = string.Empty;

        var i = lineStart;
        var spaces = 0;
        while (i < lineEnd && source[i] == ' ' && spaces < 3)
        {
            i++;
            spaces++;
        }

        if (i >= lineEnd || !UserBlockRegistry.IsSupportedFenceChar(source[i]))
        {
            return false;
        }

        fenceChar = source[i];
        var fenceStart = i;
        while (i < lineEnd && source[i] == fenceChar)
        {
            i++;
        }

        fenceLength = i - fenceStart;
        if (fenceLength < UserBlockRegistry.MinFenceLength) return false;

        while (i < lineEnd && (source[i] == ' ' || source[i] == '\t')) i++;

        var nameStart = i;
        while (i < lineEnd && !char.IsWhiteSpace(source[i])) i++;
        if (i == nameStart) return false;

        name = source.Substring(nameStart, i - nameStart);
        return true;
    }

}
