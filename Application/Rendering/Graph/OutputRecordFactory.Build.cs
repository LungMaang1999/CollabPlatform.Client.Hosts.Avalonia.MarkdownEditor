using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Application.Abstractions.Rendering;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Documents;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Graph;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Styling;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Rendering.Html;

namespace CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Application.Rendering.Graph;

public static partial class OutputRecordFactory
{
    public static OutputRecord Build(
        GraphEvaluationResult result,
        NodeGraph graph,
        MarkdownNode node,
        MarkdownDocument document,
        ElementDefinitionFingerprintSet? definitions = null,
        string? sourceFile = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(document);

        definitions ??= ElementDefinitionFingerprint.ComputeSet(
            document.StyleSheet,
            document.EffectiveUserBlockDefinitions,
            document.GraphStages);

        var kind = ElementKind.Resolve(node);
        var definition = HtmlRenderer.ResolveTypeDefinition(document.StyleSheet, node.Type, kind);
        var diagnostics = new List<OutputRecordDiagnostic>();
        diagnostics.AddRange(MapDiagnostics(result));

        // 汇点口径与求值器共用：顶层 emit 优先；被复合节点顶替时读包装节点的 html 输出；
        // 歧义时不选任何一个，产物留空并沿用求值阶段已报的 graph.composite_sink_ambiguous。
        var sink = GraphSinkResolver.Resolve(graph, document.GraphStages);
        var emitNode = sink.Node;
        var html = emitNode is null ? null : ReadHtml(result, emitNode.Id);
        var rootAttributes = ParseFirstTagAttributes(html);

        // 签名只读产物：product 里没有就留空并报错，不重算。
        var blockSig = rootAttributes.TryGetValue("data-block-sig", out var sig) ? sig ?? string.Empty : string.Empty;
        if (string.IsNullOrEmpty(blockSig))
        {
            diagnostics.Add(new OutputRecordDiagnostic(
                "error",
                "output_record.block_sig_unavailable",
                "发射产物中没有可读取的 data-block-sig；记录不使用重算值。",
                new OutputRecordDiagnosticAnchor(GraphNode: emitNode?.Id, Port: "html")));
        }

        definitions.TryGetTypeFingerprint(node.Type, kind, out var fingerprint);
        if (string.IsNullOrEmpty(fingerprint))
        {
            diagnostics.Add(new OutputRecordDiagnostic(
                "info",
                "output_record.definition_fingerprint_missing",
                $"类型 {node.Type} 未登记定义指纹，记录无法判断定义是否变化。"));
        }

        var templateParts = ReadParts(result, graph, NodeGraphStageLibrary.TemplateStage, "parts");
        var bindingParts = ReadParts(result, graph, NodeGraphStageLibrary.BindingsStage, "parts");
        var styledParts = ReadParts(result, graph, NodeGraphStageLibrary.StyleStage, "styled");
        var effectiveParts = styledParts.Count > 0
            ? styledParts
            : bindingParts.Count > 0
                ? bindingParts
                : templateParts;

        var presentation = new List<OutputRecordPresentation>();
        CollectKindRootClass(node, kind, effectiveParts, templateParts, graph, presentation, diagnostics);
        CollectDefaultIcon(node, templateParts, kind, graph, presentation);
        CollectBindingProvenance(node, definition, templateParts, bindingParts, graph, presentation, diagnostics);

        var attributes = BuildAttributes(node, definition, kind, presentation);
        var cssProperties = BuildCssProvenance(node, document);
        var parts = BuildPartTree(
            effectiveParts,
            IndexByPath(templateParts),
            IndexByPath(bindingParts),
            rootAttributes,
            cssProperties);

        return new OutputRecord(
            OutputRecord.SchemaVersion,
            BuildIdentity(result, graph, node, kind, blockSig, definitions, fingerprint),
            parts,
            attributes,
            presentation,
            diagnostics,
            BuildAnchors(graph, node, kind, sourceFile));
    }

    private static OutputRecordIdentity BuildIdentity(
        GraphEvaluationResult result,
        NodeGraph graph,
        MarkdownNode node,
        string? kind,
        string blockSig,
        ElementDefinitionFingerprintSet definitions,
        string? fingerprint) =>
        new(
            node.Id,
            node.Type.ToString(),
            kind,
            new OutputRecordSourceRange(node.Range.StartLine, node.Range.EndLine),
            blockSig,
            new OutputRecordDefinitions(
                string.IsNullOrEmpty(fingerprint) ? null : fingerprint,
                ElementDefinitionFingerprint.Version,
                UserBlockSyntaxFingerprint.Version,
                definitions.Aggregate,
                definitions.DocumentLevel),
            new OutputRecordEvaluation(
                DescribeGraph(graph, node.Type, kind),
                result.Status.ToString(),
                result.ExecutionOrder.ToArray()));

    private static string DescribeGraph(NodeGraph graph, NodeType type, string? kind)
    {
        if (!string.IsNullOrWhiteSpace(graph.Id) && !IsGeneratedId(graph.Id))
        {
            return graph.Id;
        }

        var typeToken = type.ToString().ToLowerInvariant();
        var kindToken = ElementKind.NormalizeToken(kind);
        return kindToken is null ? $"builtin:{typeToken}" : $"builtin:{typeToken}/{kindToken}";
    }

    private static bool IsGeneratedId(string id) =>
        id.Length == 32 && id.All(char.IsAsciiHexDigit);

    private static IReadOnlyList<OutputRecordDiagnostic> MapDiagnostics(GraphEvaluationResult result)
    {
        var mapped = new List<OutputRecordDiagnostic>(result.Diagnostics.Count);
        foreach (var diagnostic in result.Diagnostics)
        {
            mapped.Add(new OutputRecordDiagnostic(
                IsErrorCode(diagnostic.Code) ? "error" : "warning",
                diagnostic.Code,
                diagnostic.Message,
                new OutputRecordDiagnosticAnchor(
                    GraphNode: diagnostic.NodeId,
                    Port: diagnostic.PortName)));
        }

        return mapped;
    }

    private static bool IsErrorCode(string code) =>
        code is "graph.duplicate_node" or "graph.unknown_node" or "graph.unknown_port"
            or "graph.edge_kind_mismatch" or "graph.input_occupied" or "graph.cycle"
            or "graph.unknown_definition" or "graph.node_failed"
            or GraphSinkResolver.AmbiguousCode;

    private static string? ReadHtml(GraphEvaluationResult result, string nodeId)
    {
        var value = result.GetOutput(nodeId, "html");
        return value.Kind == GraphValueKind.Html ? value.AsHtml() : null;
    }

    private static IReadOnlyList<OutputRecordCssProperty> BuildCssProvenance(
        MarkdownNode node,
        MarkdownDocument document)
    {
        var resolver = new StyleResolver(document);
        return resolver.ResolveProvenance(node)
            .Select(item => new OutputRecordCssProperty(item.Property, item.Value, item.Source, item.Chain))
            .ToArray();
    }

}
