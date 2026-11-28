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
    private static OutputRecordAnchorRef? BuildSourceRef(MarkdownNode node, string key, bool present)
    {
        if (!present)
        {
            return null;
        }

        // 解析器目前只给块级 Range。属性名/值列号拿不到就留空并写明原因，
        // 不拿块级行号冒充属性级位置。
        return new OutputRecordAnchorRef(
            SourceLine: null,
            SourceColumn: null,
            UnavailableReason: AttributePositionUnavailable,
            Syntax: MarkdownAttributes.SourceDerivedKeys.Contains(key) ? "derived" : "fence.attribute",
            NodeId: node.Id);
    }

    private static OutputRecordAnchors BuildAnchors(
        NodeGraph graph,
        MarkdownNode node,
        string? kind,
        string? sourceFile)
    {
        var nodes = new Dictionary<string, string>(StringComparer.Ordinal);
        var ports = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in graph.Nodes)
        {
            var stageName = item.DefinitionId.StartsWith("stage.", StringComparison.Ordinal)
                ? item.DefinitionId["stage.".Length..]
                : item.DefinitionId;
            nodes[stageName] = item.Id;
            foreach (var port in item.Outputs)
            {
                ports[stageName + "/" + port.Name] = port.Name;
            }
        }

        return new OutputRecordAnchors(
            new OutputRecordSourceAnchor(sourceFile, node.Range.StartLine, node.Range.EndLine),
            kind is null
                ? null
                : new OutputRecordDefinitionAnchor(
                    kind,
                    Field: null,
                    FingerprintVersion: ElementDefinitionFingerprint.Version),
            new OutputRecordInstanceAnchor(node.Id),
            new OutputRecordGraphAnchors(nodes, ports));
    }

    private static OutputRecordGraphRef? StageGraphRef(NodeGraph graph, string stageDefinitionId, string portName)
    {
        var stage = graph.Nodes.FirstOrDefault(item =>
            string.Equals(item.DefinitionId, stageDefinitionId, StringComparison.Ordinal));
        return stage is null ? null : new OutputRecordGraphRef(stage.Id, portName);
    }

    // ── 小工具 ────────────────────────────────────────────────────────────

}
