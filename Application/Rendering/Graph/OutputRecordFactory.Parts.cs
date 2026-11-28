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
    private static IReadOnlyList<GraphPart> ReadParts(
        GraphEvaluationResult result,
        NodeGraph graph,
        string stageDefinitionId,
        string portName)
    {
        var stage = graph.Nodes.FirstOrDefault(item =>
            string.Equals(item.DefinitionId, stageDefinitionId, StringComparison.Ordinal));
        if (stage is null)
        {
            return [];
        }

        var value = result.GetOutput(stage.Id, portName);
        return value.Kind is GraphValueKind.PartTree or GraphValueKind.StyledPartTree
            ? value.AsParts()
            : [];
    }

    // ── 部件树 ────────────────────────────────────────────────────────────

    private static IReadOnlyList<OutputRecordPart> BuildPartTree(
        IReadOnlyList<GraphPart> parts,
        IReadOnlyDictionary<string, GraphPart> declared,
        IReadOnlyDictionary<string, GraphPart> bound,
        IReadOnlyDictionary<string, string?> rootAttributes,
        IReadOnlyList<OutputRecordCssProperty> cssProperties)
    {
        var result = new List<OutputRecordPart>(parts.Count);
        foreach (var part in parts)
        {
            result.Add(BuildPart(part, parentPath: null, declared, bound, rootAttributes, cssProperties));
        }

        return result;
    }

    private static OutputRecordPart BuildPart(
        GraphPart part,
        string? parentPath,
        IReadOnlyDictionary<string, GraphPart> declared,
        IReadOnlyDictionary<string, GraphPart> bound,
        IReadOnlyDictionary<string, string?> rootAttributes,
        IReadOnlyList<OutputRecordCssProperty> cssProperties)
    {
        var path = parentPath is null ? part.Name : parentPath + "/" + part.Name;
        var isRoot = string.Equals(path, PartTokens.Root, StringComparison.Ordinal);

        declared.TryGetValue(path, out var declaredPart);
        bound.TryGetValue(path, out var boundPart);

        var classes = isRoot && rootAttributes.TryGetValue("class", out var rootClass)
            ? SplitClasses(rootClass)
            : SplitClasses(part.CssClass);

        var attrs = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (isRoot && rootAttributes.Count > 0)
        {
            foreach (var (name, value) in rootAttributes)
            {
                if (name is "class" or "style")
                {
                    continue;
                }

                attrs[name] = value;
            }
        }
        else
        {
            attrs["data-part"] = part.Name;
            if (part.Attributes is not null)
            {
                foreach (var attribute in part.Attributes)
                {
                    attrs[attribute.Name] = attribute.Value;
                }
            }
        }

        var children = new List<OutputRecordPart>(part.Children.Count);
        foreach (var child in part.Children)
        {
            children.Add(BuildPart(child, path, declared, bound, rootAttributes, []));
        }

        return new OutputRecordPart(
            path,
            part.Tag,
            classes,
            attrs,
            new OutputRecordCss(
                declaredPart?.StyleCss,
                boundPart?.BindingCss,
                part.StyleCss,
                isRoot ? cssProperties : []),
            ReadContent(part),
            children);
    }

    private static OutputRecordContent? ReadContent(GraphPart part)
    {
        if (part.SlotText is not null)
        {
            return new OutputRecordContent("text", part.SlotText);
        }

        return part.SlotHtml is not null ? new OutputRecordContent("html", part.SlotHtml) : null;
    }

    private static Dictionary<string, GraphPart> IndexByPath(IReadOnlyList<GraphPart> parts)
    {
        var map = new Dictionary<string, GraphPart>(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            IndexPart(part, parentPath: null, map);
        }

        return map;
    }

    private static void IndexPart(GraphPart part, string? parentPath, IDictionary<string, GraphPart> map)
    {
        var path = parentPath is null ? part.Name : parentPath + "/" + part.Name;
        map[path] = part;
        foreach (var child in part.Children)
        {
            IndexPart(child, path, map);
        }
    }

    // ── presentation：驱动层溯源 ──────────────────────────────────────────

    private static void CollectKindRootClass(
        MarkdownNode node,
        string? kind,
        IReadOnlyList<GraphPart> effectiveParts,
        IReadOnlyList<GraphPart> declaredParts,
        NodeGraph graph,
        ICollection<OutputRecordPresentation> presentation,
        ICollection<OutputRecordDiagnostic> diagnostics)
    {
        if (kind is null || effectiveParts.Count == 0)
        {
            return;
        }

        var normalized = ElementKind.NormalizeToken(kind);
        if (normalized is null)
        {
            return;
        }

        // 只认渲染器用过的那个 token：找不到就报出来，不臆造一条“应该有的”类名。
        var token = "custom-" + normalized;
        var root = effectiveParts[0];
        var classes = SplitClasses(root.CssClass);
        if (!classes.Contains(token, StringComparer.Ordinal))
        {
            if (node.Type == NodeType.Custom)
            {
                diagnostics.Add(new OutputRecordDiagnostic(
                    "info",
                    "output_record.kind_root_class_unattributed",
                    $"根部件类名中没有找到 kind 根类「{token}」，记录不臆造驱动来源。",
                    new OutputRecordDiagnosticAnchor(Part: PartTokens.Root)));
            }

            return;
        }

        var declaredClasses = declaredParts.Count > 0
            ? SplitClasses(declaredParts[0].CssClass)
            : classes;
        var baseClasses = declaredClasses
            .Where(item => !string.Equals(item, token, StringComparison.Ordinal))
            .ToArray();

        presentation.Add(new OutputRecordPresentation(
            PartTokens.Root,
            "class",
            baseClasses.Length > 0 ? string.Join(' ', baseClasses) : null,
            string.Join(' ', classes),
            "driver",
            new OutputRecordPresentationRef(
                "kind-root-class",
                DefinitionId: kind,
                Name: token,
                Graph: StageGraphRef(graph, NodeGraphStageLibrary.TemplateStage, "parts"))));
    }

    private static void CollectDefaultIcon(
        MarkdownNode node,
        IReadOnlyList<GraphPart> templateParts,
        string? kind,
        NodeGraph graph,
        ICollection<OutputRecordPresentation> presentation)
    {
        // 用户指定了 icon 时，图标来自属性而不是渲染器的默认值，这里不冒充驱动。
        if (node.Attributes.ContainsKey(MarkdownAttributes.Icon))
        {
            return;
        }

        var icon = FindFirstPart(templateParts, parentPath: null, part => part.Slot == GraphPartSlot.Icon);
        if (icon is not { } iconPart)
        {
            return;
        }

        var glyph = ExtractGlyph(iconPart.Part.SlotHtml);
        if (glyph is null)
        {
            return;
        }

        presentation.Add(new OutputRecordPresentation(
            iconPart.Path,
            "glyph",
            null,
            glyph,
            "driver",
            new OutputRecordPresentationRef(
                "element-default-icon",
                DefinitionId: kind,
                Graph: StageGraphRef(graph, NodeGraphStageLibrary.TemplateStage, "parts"))));
    }

    private static (string Path, GraphPart Part)? FindFirstPart(
        IReadOnlyList<GraphPart> parts,
        string? parentPath,
        Func<GraphPart, bool> predicate)
    {
        foreach (var part in parts)
        {
            var path = parentPath is null ? part.Name : parentPath + "/" + part.Name;
            if (predicate(part))
            {
                return (path, part);
            }

            var child = FindFirstPart(part.Children, path, predicate);
            if (child is not null)
            {
                return child;
            }
        }

        return null;
    }

}
