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
    public IncrementalRenderResult RenderIncremental(MarkdownDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        // 一次渲染只取一次图标快照：纪元指纹与后续字形都从它读，避免不同源。
        var icons = _iconOptions.Snapshot();
        var definitions = GetDefinitions(document);
        var hasKindScopedElements = HasKindScopedElements(document.Root);
        var epoch = CreateEpoch(definitions, icons, hasKindScopedElements);

        IncrementalBaseline? baseline;
        lock (_blockCacheGate)
        {
            baseline = _baseline;
            if (_forceFullNext || baseline is null || !baseline.Epoch.Equals(epoch))
            {
                baseline = null;
            }
        }

        // 无基线 / 文档级定义或图标配置变化 / 显式要求：输出全量并重建基线。
        // 类型/命名样式等局部定义不进纪元，由各自的块签名决定是否失效。
        if (baseline is null)
        {
            var full = Render(document);
            LastIncrementalStats = new IncrementalCounters(0, 0, 0, 0, FullFallback: true);
            return IncrementalRenderResult.Full(full.Html, full.Diagnostics);
        }

        var ctx = RenderCore(document, assembleHtml: false, icons, definitions, hasKindScopedElements);
        var prefixCount = _prefixCursor;
        var reuseFrame = _reuseFrame;
        LastBlockCacheStats = ctx.Counters;

        // 类型级帧策略：本帧变更块只要包含 ForceFull 类型，就放弃补丁帧改走全量。
        if (HasForceFullChange(document, ctx))
        {
            var forced = Render(document);
            LastIncrementalStats = new IncrementalCounters(
                ctx.Counters.MemoHits, ctx.Counters.MemoMisses, 0, 0, FullFallback: true);
            return IncrementalRenderResult.Full(forced.Html, forced.Diagnostics);
        }

        // 出现无法按 id 寻址的块（空/非元素片段）或补丁性价比不足时回退全量。
        if (!ctx.SawNonCacheableBlock)
        {
            if (!TryBuildSuffixPatch(baseline, ctx, prefixCount, out var ops, out var payloadChars))
            {
                var blocks = MaterializeFrameBlocks(reuseFrame, prefixCount, ctx.FrameBlocks);
                ops = BuildPatchOps(baseline, ctx.OrderedIds, blocks, out payloadChars);
            }

            var fullLengthEstimate = PrefixFragmentChars(reuseFrame, prefixCount);
            foreach (var fb in ctx.FrameBlocks)
            {
                fullLengthEstimate += fb.Fragment.Length;
            }

            var tooManyOps = ops.Count > Math.Max(1, ctx.OrderedIds.Count) * PatchMaxOpRatio;
            var tooLargePayload =
                payloadChars > (long)Math.Max(16, fullLengthEstimate) * PatchMaxPayloadRatio;

            if (!tooManyOps && !tooLargePayload)
            {
                lock (_blockCacheGate)
                {
                    _baseline = new IncrementalBaseline
                    {
                        Epoch = ctx.Epoch,
                        OrderedIds = ctx.OrderedIds
                    };
                }

                var patch = new PreviewPatch(ops);
                LastIncrementalStats = new IncrementalCounters(
                    ctx.Counters.MemoHits, ctx.Counters.MemoMisses, ops.Count, payloadChars, false);
                return IncrementalRenderResult.Incremental(patch, ctx.Diagnostics);
            }
        }

        var fallback = Render(document);
        LastIncrementalStats = new IncrementalCounters(
            ctx.Counters.MemoHits, ctx.Counters.MemoMisses, 0, 0, FullFallback: true);
        return IncrementalRenderResult.Full(fallback.Html, fallback.Diagnostics);
    }

    public void ResetIncrementalBaseline()
    {
        lock (_blockCacheGate)
        {
            _baseline = null;
            _prefixFrame = null;
            _kindScopeWitness = null;
            _forceFullNext = true;
        }
    }

    /// <summary>
    /// 判断本帧的变更块是否命中 ForceFull 类型：命中时补丁帧不足以安全表达
    /// 该类型的变化，调用方应输出全量帧。
    /// </summary>
    private static bool HasForceFullChange(MarkdownDocument document, RenderContext ctx)
    {
        var forceFullTypes = CollectForceFullTypes(document);
        if (forceFullTypes.Count == 0) return false;

        for (var i = 0; i < ctx.FrameBlocks.Count; i++)
        {
            var block = ctx.FrameBlocks[i];
            if (block.SignatureChanged && ContainsType(block.Node, forceFullTypes))
            {
                return true;
            }
        }

        return false;
    }

    private static HashSet<NodeType> CollectForceFullTypes(MarkdownDocument document)
    {
        var result = new HashSet<NodeType>();
        var styles = document.StyleSheet.Styles;
        for (var i = 0; i < styles.Count; i++)
        {
            var definition = styles[i];
            // kind 限定的 ForceFull 定义只作用于该 kind，但按类型放弃补丁帧是安全侧近似：
            // 宁可多一次全量，也不让需要整篇替换的变体走补丁。
            if (definition.AppliesTo is { } type
                && definition.Behavior.FrameStrategy == ElementFrameStrategy.ForceFull)
            {
                result.Add(type);
            }
        }

        return result;
    }

    private static bool ContainsType(MarkdownNode node, HashSet<NodeType> types)
    {
        if (types.Contains(node.Type)) return true;
        for (var i = 0; i < node.Children.Count; i++)
        {
            if (ContainsType(node.Children[i], types)) return true;
        }

        return false;
    }

    /// <summary>
    /// 构造缓存纪元。图标分两种作用域：
    /// <list type="bullet">
    /// <item>文档里没有“按 kind 寻址”的自定义元素时（含全部内置类型与内置自定义内容块），
    /// 整份图标指纹进纪元——与历史行为逐字节一致，基线不受影响；</item>
    /// <item>存在按 kind 寻址的自定义元素时，图标配置改为逐节点折叠（见
    /// <see cref="FoldNodeIcons"/>），纪元不再含图标指纹。否则改一个 kind 的图标
    /// 会让整篇失效，达不到“只失效含该 kind 的块”。</item>
    /// </list>
    /// </summary>
    private static CacheEpoch CreateEpoch(
        ElementDefinitionFingerprintSet definitions,
        IconConfig icons,
        bool hasKindScopedElements) =>
        new(definitions.DocumentLevel, hasKindScopedElements ? string.Empty : icons.Fingerprint);

    /// <summary>
    /// 判断文档是否需要“kind 级图标作用域”：存在 custom-kind 不属于内置自定义内容块类别的
    /// 自定义元素。内置类别（info/success/...）沿用旧的全局图标纪元，保证既有输出与基线不变。
    /// </summary>
    private ElementDefinitionFingerprintSet GetDefinitions(MarkdownDocument document)
    {
        var sheet = document.StyleSheet;
        var blocks = document.EffectiveUserBlockDefinitions;
        var stages = document.GraphStages;
        // 缺省样式是指纹输入的一部分；必须先补齐，否则命中判断看到的集合和 ComputeSet 不一致。
        sheet.GetOrCreateDefault();
        if (_definitionSet is not null
            && _definitionStamp is not null
            && _definitionStamp.Matches(sheet, blocks, stages))
        {
            return _definitionSet;
        }

        var set = ElementDefinitionFingerprint.ComputeSet(sheet, blocks, stages);
        _definitionStamp = ElementDefinitionInputStamp.Capture(sheet, blocks, stages);
        _definitionSet = set;
        return set;
    }

    /// <summary>
    /// 判断文档是否需要“kind 级图标作用域”。上一帧的 witness 只有在仍挂在当前根的子节点链上，
    /// 且 kind 仍是非内置自定义 kind 时才能短路；上一帧为 false 不能跳过，流式追加会加节点。
    /// 直接 <c>Children.Remove</c> 不会清 Parent，所以父链之外还要核对每一跳仍在 Children 里。
    /// </summary>
    private bool HasKindScopedElements(MarkdownNode root)
    {
        var witness = _kindScopeWitness;
        if (witness is not null && IsKindScoped(witness) && IsAttached(witness, root))
        {
            return true;
        }

        witness = FindKindScopeWitness(root);
        _kindScopeWitness = witness;
        return witness is not null;
    }

    private static bool IsKindScoped(MarkdownNode node)
    {
        if (node.Type != NodeType.Custom)
        {
            return false;
        }

        var kind = ElementKind.Resolve(node);
        return kind is not null && !AdmonitionCatalog.CustomBlockKinds.Contains(kind);
    }

    private static bool IsAttached(MarkdownNode node, MarkdownNode root)
    {
        const int maxParentHops = 1024;
        var hops = 0;
        for (var current = node; current is not null; current = current.Parent)
        {
            if (ReferenceEquals(current, root))
            {
                return true;
            }

            var parent = current.Parent;
            if (parent is null || !ContainsChild(parent, current) || ++hops > maxParentHops)
            {
                return false;
            }
        }

        return false;
    }

    private static bool ContainsChild(MarkdownNode parent, MarkdownNode child)
    {
        var children = parent.Children;
        for (var i = 0; i < children.Count; i++)
        {
            if (ReferenceEquals(children[i], child))
            {
                return true;
            }
        }

        return false;
    }

    private static MarkdownNode? FindKindScopeWitness(MarkdownNode node)
    {
        if (IsKindScoped(node))
        {
            return node;
        }

        for (var i = 0; i < node.Children.Count; i++)
        {
            var found = FindKindScopeWitness(node.Children[i]);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private void BeginPrefixReuse(MarkdownDocument document, RenderContext ctx)
    {
        PrefixFrame? frame;
        lock (_blockCacheGate)
        {
            frame = _prefixFrame;
        }

        _reuseFrame = frame;
        _prefixCursor = 0;
        _prefixOpen = frame is not null
            && ReferenceEquals(frame.Document, document)
            && frame.Epoch.Equals(ctx.Epoch)
            && frame.StyleRevision == ctx.StyleRevision
            && string.Equals(frame.DefinitionAggregate, ctx.Definitions.Aggregate, StringComparison.Ordinal)
            && string.Equals(frame.IconStamp, IconStampFor(ctx), StringComparison.Ordinal)
            && frame.ScopeIconsPerBlock == ctx.ScopeIconsPerBlock;
    }

    /// <summary>
    /// 前缀未断且节点仍是上一帧那个对象时，片段与签名都不可能变。
    /// 引用结构依赖同 kind 出现顺序，不能纳入这条路径。
    /// </summary>
    private bool TryReusePrefixBlock(MarkdownNode node, RenderContext ctx, bool usesDocumentOutline)
    {
        if (!_prefixOpen || _reuseFrame is not { } frame)
        {
            return false;
        }

        // 大纲派生块的片段依赖子树之外的标题；即便节点对象被增量解析复用也不能走前缀快照，
        // 否则它的旧片段会一路原样复用。关闭本帧前缀复用，交给块缓存 + 大纲戳判定。
        if (usesDocumentOutline)
        {
            _prefixOpen = false;
            return false;
        }

        if (_prefixCursor >= frame.Count
            || !ReferenceEquals(frame.NodeAt(_prefixCursor), node)
            || NodeStructureUsesRef(node))
        {
            _prefixOpen = false;
            return false;
        }

        var index = _prefixCursor++;
        ctx.Counters = ctx.Counters with
        {
            MemoHits = ctx.Counters.MemoHits + 1,
            FromCache = ctx.Counters.FromCache + 1
        };
        if (ctx.AssembleHtml)
        {
            ctx.Html!.Append(frame.FragmentAt(index));
        }

        var id = frame.IdAt(index);
        ctx.LiveIds.Add(id);
        ctx.OrderedIds.Add(id);
        return true;
    }

    private void PublishPrefixFrame(MarkdownDocument document, RenderContext ctx)
    {
        if (ctx.SawNonCacheableBlock || ctx.OrderedIds.Count != _prefixCursor + ctx.FrameBlocks.Count)
        {
            lock (_blockCacheGate)
            {
                _prefixFrame = null;
            }

            return;
        }

        if (_prefixCursor == ctx.OrderedIds.Count && _reuseFrame is not null && _prefixOpen)
        {
            return;
        }

        var count = ctx.OrderedIds.Count;
        var chunkCount = (count + PrefixChunkMask) >> PrefixChunkShift;
        var nodes = new MarkdownNode[chunkCount][];
        var ids = new string[chunkCount][];
        var fragments = new string[chunkCount][];
        var signatures = new string[chunkCount][];
        var reuse = _prefixCursor > 0 ? _reuseFrame : null;
        for (var chunk = 0; chunk < chunkCount; chunk++)
        {
            var start = chunk << PrefixChunkShift;
            var length = Math.Min(PrefixChunkSize, count - start);
            if (reuse is not null
                && length == PrefixChunkSize
                && start + PrefixChunkSize <= _prefixCursor
                && start + PrefixChunkSize <= reuse.Count
                && chunk < reuse.Nodes.Length
                && reuse.Nodes[chunk].Length == PrefixChunkSize)
            {
                nodes[chunk] = reuse.Nodes[chunk];
                ids[chunk] = reuse.Ids[chunk];
                fragments[chunk] = reuse.Fragments[chunk];
                signatures[chunk] = reuse.Signatures[chunk];
                continue;
            }

            var chunkNodes = new MarkdownNode[length];
            var chunkIds = new string[length];
            var chunkFragments = new string[length];
            var chunkSignatures = new string[length];
            var copied = reuse is null ? 0 : Math.Min(length, Math.Max(0, _prefixCursor - start));
            for (var i = 0; i < copied; i++)
            {
                var index = start + i;
                chunkNodes[i] = reuse!.NodeAt(index);
                chunkIds[i] = reuse.IdAt(index);
                chunkFragments[i] = reuse.FragmentAt(index);
                chunkSignatures[i] = reuse.SignatureAt(index);
            }

            for (var i = copied; i < length; i++)
            {
                var block = ctx.FrameBlocks[start + i - _prefixCursor];
                chunkNodes[i] = block.Node;
                chunkIds[i] = block.Id;
                chunkFragments[i] = block.Fragment;
                chunkSignatures[i] = block.Signature;
            }

            nodes[chunk] = chunkNodes;
            ids[chunk] = chunkIds;
            fragments[chunk] = chunkFragments;
            signatures[chunk] = chunkSignatures;
        }

        var published = new PrefixFrame
        {
            Document = document,
            Epoch = ctx.Epoch,
            StyleRevision = ctx.StyleRevision,
            DefinitionAggregate = ctx.Definitions.Aggregate,
            IconStamp = IconStampFor(ctx),
            ScopeIconsPerBlock = ctx.ScopeIconsPerBlock,
            Nodes = nodes,
            Ids = ids,
            Fragments = fragments,
            Signatures = signatures,
            Count = count
        };

        lock (_blockCacheGate)
        {
            _prefixFrame = published;
        }
    }

    /// <summary>
    /// 只在“公共前缀之后的旧块全部消失”时生成补丁。此时幸存块相对顺序不变，
    /// 与 <see cref="BuildPatchOps"/> 一样只有 Remove 和 Upsert，没有 Move。
    /// 中间插入、删除或换序返回 false，调用方回退全量比较。
    /// </summary>
    private static bool TryBuildSuffixPatch(
        IncrementalBaseline baseline,
        RenderContext ctx,
        int prefixCount,
        out List<PreviewPatchOp> ops,
        out long payloadChars)
    {
        ops = new List<PreviewPatchOp>();
        payloadChars = 0;
        var previous = baseline.OrderedIds;
        var current = ctx.OrderedIds;
        if (prefixCount < 0 || ctx.FrameBlocks.Count != current.Count - prefixCount)
        {
            return false;
        }

        var common = 0;
        var limit = Math.Min(previous.Count, current.Count);
        while (common < limit
               && string.Equals(previous[common], current[common], StringComparison.Ordinal))
        {
            common++;
        }

        // 复用前缀必须也是基线 Id 前缀；否则幸存块的 PreviousSignature 不在这条路径上。
        if (common < prefixCount)
        {
            return false;
        }

        for (var i = common; i < previous.Count; i++)
        {
            if (ctx.LiveIds.Contains(previous[i]))
            {
                return false;
            }
        }

        for (var i = common; i < previous.Count; i++)
        {
            ops.Add(new PreviewPatchOp(previous[i], PreviewPatchOpKind.Remove));
            payloadChars += EstimatedOpOverhead;
        }

        for (var i = prefixCount; i < current.Count; i++)
        {
            var block = ctx.FrameBlocks[i - prefixCount];
            if (i < common && !block.SignatureChanged)
            {
                continue;
            }

            var afterId = i > 0 ? current[i - 1] : null;
            ops.Add(new PreviewPatchOp(block.Id, PreviewPatchOpKind.Upsert, afterId, block.Fragment));
            payloadChars += EstimatedOpOverhead + block.Fragment.Length;
        }

        return true;
    }

    private static List<FrameBlock> MaterializeFrameBlocks(
        PrefixFrame? reuseFrame,
        int prefixCount,
        List<FrameBlock> tail)
    {
        if (prefixCount == 0 || reuseFrame is null)
        {
            return tail;
        }

        var merged = new List<FrameBlock>(prefixCount + tail.Count);
        for (var i = 0; i < prefixCount; i++)
        {
            merged.Add(new FrameBlock
            {
                Id = reuseFrame.IdAt(i),
                Fragment = reuseFrame.FragmentAt(i),
                Signature = reuseFrame.SignatureAt(i),
                Node = reuseFrame.NodeAt(i),
                PreviousSignature = reuseFrame.SignatureAt(i)
            });
        }

        merged.AddRange(tail);
        return merged;
    }

    private static long PrefixFragmentChars(PrefixFrame? reuseFrame, int prefixCount)
    {
        if (reuseFrame is null || prefixCount <= 0)
        {
            return 0;
        }

        long total = 0;
        var count = Math.Min(prefixCount, reuseFrame.Count);
        for (var i = 0; i < count; i++)
        {
            total += reuseFrame.FragmentAt(i).Length;
        }

        return total;
    }

    // 比较上一帧与本帧的有序块序列，生成最小块级操作：先删除消失块，
    // 再按文档顺序 upsert（新增/签名变化）或 move（仅幸存块相对顺序改变）。
    // 被删块不留空位、新插入块按 after 锚点自然挤位，都不产生 move。
    private static List<PreviewPatchOp> BuildPatchOps(
        IncrementalBaseline baseline,
        List<string> orderedIds,
        List<FrameBlock> blocks,
        out long payloadChars)
    {
        var prevIds = baseline.OrderedIds;
        var prevIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < prevIds.Count; i++)
        {
            prevIndex[prevIds[i]] = i;
        }

        var currentIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < orderedIds.Count; i++)
        {
            currentIndex[orderedIds[i]] = i;
        }

        // 旧序列中每个幸存块的前一个幸存块（跳过本帧将被删除的块）。
        var oldSurvivorPredecessor = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? lastOldSurvivor = null;
        foreach (var id in prevIds)
        {
            if (currentIndex.ContainsKey(id))
            {
                oldSurvivorPredecessor[id] = lastOldSurvivor;
                lastOldSurvivor = id;
            }
        }

        var ops = new List<PreviewPatchOp>();
        payloadChars = 0;

        foreach (var id in prevIds)
        {
            if (!currentIndex.ContainsKey(id))
            {
                ops.Add(new PreviewPatchOp(id, PreviewPatchOpKind.Remove));
                payloadChars += EstimatedOpOverhead;
            }
        }

        string? lastCurrentSurvivor = null;
        for (var i = 0; i < blocks.Count; i++)
        {
            var fb = blocks[i];
            var afterId = i > 0 ? orderedIds[i - 1] : null;
            var existedBefore = prevIndex.ContainsKey(fb.Id);

            if (!existedBefore || fb.SignatureChanged)
            {
                ops.Add(new PreviewPatchOp(fb.Id, PreviewPatchOpKind.Upsert, afterId, fb.Fragment));
                payloadChars += EstimatedOpOverhead + fb.Fragment.Length;
                if (existedBefore)
                {
                    lastCurrentSurvivor = fb.Id;
                }

                continue;
            }

            // 幸存且未变：相对其它幸存块的前驱是否改变。
            var oldPredecessor = oldSurvivorPredecessor.GetValueOrDefault(fb.Id);
            if (!string.Equals(oldPredecessor, lastCurrentSurvivor, StringComparison.Ordinal))
            {
                ops.Add(new PreviewPatchOp(fb.Id, PreviewPatchOpKind.Move, afterId));
                payloadChars += EstimatedOpOverhead;
            }

            lastCurrentSurvivor = fb.Id;
        }

        return ops;
    }

    private void SweepStaleBlockFragments(HashSet<string> liveBlockIds)
    {
        List<string>? stale = null;

        lock (_blockCacheGate)
        {
            foreach (var key in _blockCache.Keys)
            {
                if (!liveBlockIds.Contains(key))
                {
                    (stale ??= new List<string>()).Add(key);
                }
            }

            if (stale is not null)
            {
                foreach (var key in stale)
                {
                    _blockCache.Remove(key);
                }
            }
        }
    }

}
