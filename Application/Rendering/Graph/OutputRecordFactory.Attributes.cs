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
    private static void CollectBindingProvenance(
        MarkdownNode node,
        StyleDefinition? definition,
        IReadOnlyList<GraphPart> templateParts,
        IReadOnlyList<GraphPart> bindingParts,
        NodeGraph graph,
        ICollection<OutputRecordPresentation> presentation,
        ICollection<OutputRecordDiagnostic> diagnostics)
    {
        if (definition is null || bindingParts.Count == 0)
        {
            return;
        }

        var declaredMap = IndexByPath(templateParts);
        var boundMap = IndexByPath(bindingParts);

        foreach (var (path, boundPart) in boundMap)
        {
            declaredMap.TryGetValue(path, out var declaredPart);
            var graphRef = StageGraphRef(graph, NodeGraphStageLibrary.BindingsStage, "parts");

            CollectClassBindings(node, definition, path, declaredPart, boundPart, graphRef, presentation, diagnostics);
            CollectCssVariableBindings(node, definition, path, declaredPart, boundPart, graphRef, presentation, diagnostics);
            CollectDataAttributeBindings(node, definition, path, declaredPart, boundPart, graphRef, presentation, diagnostics);
        }
    }

    private static void CollectClassBindings(
        MarkdownNode node,
        StyleDefinition definition,
        string path,
        GraphPart? declaredPart,
        GraphPart boundPart,
        OutputRecordGraphRef? graphRef,
        ICollection<OutputRecordPresentation> presentation,
        ICollection<OutputRecordDiagnostic> diagnostics)
    {
        if (string.Equals(declaredPart?.CssClass, boundPart.CssClass, StringComparison.Ordinal))
        {
            return;
        }

        var baseTokens = SplitClasses(declaredPart?.CssClass);
        var boundTokens = SplitClasses(boundPart.CssClass);
        var added = boundTokens
            .Where(token => !baseTokens.Contains(token, StringComparer.Ordinal))
            .ToArray();

        foreach (var token in added)
        {
            var key = FindDeclarationKey(
                node,
                definition,
                path,
                ElementAttributeBindingTarget.ClassToken,
                preferredName: token);

            presentation.Add(new OutputRecordPresentation(
                path,
                "class",
                declaredPart?.CssClass,
                boundPart.CssClass,
                "driver",
                new OutputRecordPresentationRef(
                    "element-binding",
                    DefinitionId: definition.Id,
                    DeclarationKey: key,
                    Name: token,
                    Target: "class",
                    Graph: graphRef)));

            if (key is null)
            {
                diagnostics.Add(new OutputRecordDiagnostic(
                    "warning",
                    "output_record.binding_unattributed",
                    $"部件「{path}」新增类名「{token}」找不到对应的绑定声明。",
                    new OutputRecordDiagnosticAnchor(Part: path, GraphNode: graphRef?.Node, Port: graphRef?.Port)));
            }
        }
    }

    private static void CollectCssVariableBindings(
        MarkdownNode node,
        StyleDefinition definition,
        string path,
        GraphPart? declaredPart,
        GraphPart boundPart,
        OutputRecordGraphRef? graphRef,
        ICollection<OutputRecordPresentation> presentation,
        ICollection<OutputRecordDiagnostic> diagnostics)
    {
        var declaredVariables = ParseCssVariables(declaredPart?.BindingCss);
        var boundVariables = ParseCssVariables(boundPart.BindingCss);

        foreach (var (name, value) in boundVariables)
        {
            if (declaredVariables.TryGetValue(name, out var previous) &&
                string.Equals(previous, value, StringComparison.Ordinal))
            {
                continue;
            }

            var key = FindDeclarationKey(
                node,
                definition,
                path,
                ElementAttributeBindingTarget.CssVar,
                preferredName: name);

            presentation.Add(new OutputRecordPresentation(
                path,
                "css-var",
                previous is null ? null : $"{name}: {previous};",
                $"{name}: {value};",
                "driver",
                new OutputRecordPresentationRef(
                    "element-binding",
                    DefinitionId: definition.Id,
                    DeclarationKey: key,
                    Name: name,
                    Target: "css-var",
                    Graph: graphRef)));

            if (key is null)
            {
                diagnostics.Add(new OutputRecordDiagnostic(
                    "warning",
                    "output_record.binding_unattributed",
                    $"部件「{path}」写入的 CSS 变量「{name}」找不到对应的绑定声明。",
                    new OutputRecordDiagnosticAnchor(Part: path, GraphNode: graphRef?.Node, Port: graphRef?.Port)));
            }
        }
    }

    private static void CollectDataAttributeBindings(
        MarkdownNode node,
        StyleDefinition definition,
        string path,
        GraphPart? declaredPart,
        GraphPart boundPart,
        OutputRecordGraphRef? graphRef,
        ICollection<OutputRecordPresentation> presentation,
        ICollection<OutputRecordDiagnostic> diagnostics)
    {
        var declaredAttributes = ToAttributeMap(declaredPart?.Attributes);
        var boundAttributes = ToAttributeMap(boundPart.Attributes);

        foreach (var (name, value) in boundAttributes)
        {
            if (declaredAttributes.TryGetValue(name, out var previous) &&
                string.Equals(previous, value, StringComparison.Ordinal))
            {
                continue;
            }

            var key = FindDeclarationKey(
                node,
                definition,
                path,
                ElementAttributeBindingTarget.DataAttribute,
                preferredName: name);

            presentation.Add(new OutputRecordPresentation(
                path,
                "attribute",
                previous,
                value ?? string.Empty,
                "driver",
                new OutputRecordPresentationRef(
                    "element-binding",
                    DefinitionId: definition.Id,
                    DeclarationKey: key,
                    Name: name,
                    Target: "data-attribute",
                    Graph: graphRef)));

            if (key is null)
            {
                diagnostics.Add(new OutputRecordDiagnostic(
                    "warning",
                    "output_record.binding_unattributed",
                    $"部件「{path}」写入的 data 属性「{name}」找不到对应的绑定声明。",
                    new OutputRecordDiagnosticAnchor(Part: path, GraphNode: graphRef?.Node, Port: graphRef?.Port)));
            }
        }
    }

    private static string? FindDeclarationKey(
        MarkdownNode node,
        StyleDefinition definition,
        string partPath,
        ElementAttributeBindingTarget target,
        string? preferredName)
    {
        string? fallback = null;
        foreach (var declaration in definition.Attributes)
        {
            var binding = declaration.Binding;
            if (binding is null || binding.Target != target)
            {
                continue;
            }

            if (!ElementRenderBindingRules.Validate(node.Type, declaration, binding).IsValid)
            {
                continue;
            }

            var bindingPart = string.IsNullOrWhiteSpace(binding.Part) ? PartTokens.Root : binding.Part.Trim();
            if (!string.Equals(bindingPart, partPath, StringComparison.Ordinal))
            {
                continue;
            }

            if (preferredName is not null && string.Equals(binding.Name, preferredName, StringComparison.Ordinal))
            {
                return declaration.Key;
            }

            fallback ??= declaration.Key;
        }

        return fallback;
    }

    private static Dictionary<string, string?> ToAttributeMap(IReadOnlyList<GraphAttribute>? attributes)
    {
        var map = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (attributes is null)
        {
            return map;
        }

        foreach (var attribute in attributes)
        {
            map[attribute.Name] = attribute.Value;
        }

        return map;
    }

    // ── attributes：四层覆盖链 ────────────────────────────────────────────

    private static IReadOnlyList<OutputRecordAttribute> BuildAttributes(
        MarkdownNode node,
        StyleDefinition? definition,
        string? kind,
        IReadOnlyList<OutputRecordPresentation> presentation)
    {
        var keys = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (definition is not null)
        {
            foreach (var declaration in definition.Attributes)
            {
                if (seen.Add(declaration.Key))
                {
                    keys.Add(declaration.Key);
                }
            }
        }

        foreach (var key in node.Attributes.Keys)
        {
            if (seen.Add(key))
            {
                keys.Add(key);
            }
        }

        foreach (var key in node.InstanceAttributes.Keys)
        {
            if (seen.Add(key))
            {
                keys.Add(key);
            }
        }

        var result = new List<OutputRecordAttribute>(keys.Count);
        foreach (var key in keys)
        {
            result.Add(BuildAttribute(node, definition, kind, key, presentation));
        }

        return result;
    }

    private static OutputRecordAttribute BuildAttribute(
        MarkdownNode node,
        StyleDefinition? definition,
        string? kind,
        string key,
        IReadOnlyList<OutputRecordPresentation> presentation)
    {
        var declaration = definition?.FindAttribute(key);
        var attributeSource = node.GetAttributeSource(key);
        var effective = node.Attributes.TryGetValue(key, out var value) ? value : null;

        var hasSource = attributeSource == AttributeValueSource.Source && effective is not null;
        var hasInstance = node.InstanceAttributes.TryGetValue(key, out var instanceValue);
        var defaultValue = attributeSource == AttributeValueSource.DefinitionDefault
            ? effective
            : declaration?.DefaultValue;
        var hasDefault = defaultValue is not null;

        var chain = new List<OutputRecordAttributeLayer>(4)
        {
            new("source", hasSource, hasSource ? effective : null, null, BuildSourceRef(node, key, hasSource)),
            new("instance", hasInstance, hasInstance ? instanceValue : null, null, hasInstance
                ? new OutputRecordAnchorRef(InstanceKey: node.Id, Field: "attributes." + key)
                : null),
            new("driver", false, null, null, null),
            new("definition-default", hasDefault, defaultValue, null, hasDefault && declaration is not null
                ? new OutputRecordAnchorRef(
                    DefinitionId: kind ?? definition?.Id,
                    Field: "attributes." + key + ".default")
                : null),
        };

        // 生效层从链里推，而不是相信单一来源枚举，保证 chain 与 effective 不会各说一套。
        var winnerIndex = chain.FindIndex(layer => layer.Present);
        if (winnerIndex < 0)
        {
            winnerIndex = chain.Count - 1;
        }

        for (var index = 0; index < chain.Count; index++)
        {
            if (!chain[index].Present)
            {
                continue;
            }

            var overriddenBy = index == winnerIndex ? null : chain[winnerIndex].Layer;
            chain[index] = chain[index] with { OverriddenBy = overriddenBy };
        }

        return new OutputRecordAttribute(
            key,
            declaration is not null,
            ResolveValueKind(declaration, effective),
            effective,
            chain[winnerIndex].Layer,
            ResolveOrigin(key, attributeSource),
            chain,
            BuildDrives(key, presentation));
    }

    private static string ResolveOrigin(string key, AttributeValueSource source) =>
        source switch
        {
            AttributeValueSource.Source => MarkdownAttributes.SourceDerivedKeys.Contains(key) ? "derived" : "inline",
            AttributeValueSource.Instance => "panel",
            _ => "default",
        };

    private static string ResolveValueKind(ElementAttributeDeclaration? declaration, string? effective)
    {
        if (declaration is not null)
        {
            return declaration.ValueKind.ToString();
        }

        if (bool.TryParse(effective, out _))
        {
            return "Boolean";
        }

        return double.TryParse(effective, NumberStyles.Float, CultureInfo.InvariantCulture, out _)
            ? "Number"
            : "Text";
    }

    private static IReadOnlyList<OutputRecordDrive>? BuildDrives(
        string key,
        IReadOnlyList<OutputRecordPresentation> presentation)
    {
        if (!string.Equals(key, ElementKind.AttributeKey, StringComparison.Ordinal))
        {
            return null;
        }

        var drives = presentation
            .Where(item => item.Ref.Rule == "kind-root-class" && item.Ref.Name is not null)
            .Select(item => new OutputRecordDrive(
                "part:" + item.Part + "/class",
                item.Ref.Name!,
                item.Ref.Rule))
            .ToArray();

        return drives.Length > 0 ? drives : null;
    }

    // ── 锚点 ──────────────────────────────────────────────────────────────

    private static string[] SplitClasses(string? cssClass) =>
        string.IsNullOrWhiteSpace(cssClass)
            ? []
            : cssClass.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

}
