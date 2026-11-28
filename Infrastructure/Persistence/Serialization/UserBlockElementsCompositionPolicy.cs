using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Application.Abstractions.Diagnostics;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Parsing;
using static CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Persistence.Serialization.UserBlockElementsReader;

namespace CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Persistence.Serialization;

/// <summary>Composition load policy for user block element definitions.</summary>
internal static class UserBlockElementsCompositionPolicy
{
    /// <summary>
    /// 装载期的组合/继承策略：逐条校验，通过的保留“来源形态”（ref/extends 原文不动，供 save→load→save），
    /// 不通过的丢弃并给固定诊断码。级联：父定义被丢后，继承它的定义也以 MISSING_REF 丢掉。
    /// </summary>
    internal static IReadOnlyList<UserBlockDefinition> ApplyCompositionLoadPolicy(
        IReadOnlyList<UserBlockDefinition> definitions,
        UserBlockComposition composition,
        List<DiagnosticMessage> diagnostics)
    {
        if (composition.IsEmpty && definitions.All(definition =>
                definition.AttributeGroups.Count == 0
                && !UserBlockCompositionRules.UsesInheritance(definition)
                && !UserBlockCompositionRules.ContainsInclude(definition.Structure.Root)))
        {
            // 没有组合/继承的历史文件：不做任何额外校验，读入字节与行为完全不变。
            return definitions;
        }

        var kept = new List<UserBlockDefinition>(definitions.Count);
        foreach (var definition in definitions)
        {
            if (definition.AttributeGroups.Count == 0
                && !UserBlockCompositionRules.UsesInheritance(definition)
                && !UserBlockCompositionRules.ContainsInclude(definition.Structure.Root))
            {
                kept.Add(definition);
                continue;
            }

            // 与保存期是同一个重载：本地定义集合就是父链的解析域。
            var issues = UserBlockCompositionRules.Validate(definition, composition, definitions);
            if (issues.Count == 0)
            {
                issues = ValidateExpandedStructure(definition, composition, definitions);
            }

            if (issues.Count > 0)
            {
                foreach (var issue in issues)
                {
                    diagnostics.Add(Diagnostic(
                        DiagnosticSeverity.Error,
                        issue.Code,
                        $"用户元素 '{definition.Id}'：{issue.Message}已跳过该定义。"));
                }

                continue;
            }

            kept.Add(definition with
            {
                CompositionRefs = UserBlockCompositionRules.CollectReferenceIds(
                    definition,
                    composition,
                    definitions)
            });
        }

        return DropOrphanedInheritors(kept, diagnostics);
    }

    /// <summary>
    /// 继承的级联剔除：某条定义因自身问题被丢后，<c>extends</c> 它的定义也以 MISSING_REF 丢掉，
    /// 避免留下指向不存在父定义的“半继承”定义。反复剔除直到保留集合不再变化（不动点）。
    /// </summary>
    internal static IReadOnlyList<UserBlockDefinition> DropOrphanedInheritors(
        List<UserBlockDefinition> kept,
        List<DiagnosticMessage> diagnostics)
    {
        if (!kept.Any(UserBlockCompositionRules.UsesInheritance))
        {
            return kept;
        }

        var keptIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in kept)
        {
            keptIds.Add(definition.Id);
        }

        var dropped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var definition in kept)
            {
                if (dropped.Contains(definition.Id)) continue;
                if (definition.Extends is not { Length: > 0 } parentId) continue;
                if (keptIds.Contains(parentId)) continue;

                diagnostics.Add(Diagnostic(
                    DiagnosticSeverity.Error,
                    UserBlockCompositionRules.MissingRefCode,
                    $"用户元素 '{definition.Id}'：继承的父定义 '{parentId}' 不存在，无法展开。已跳过该定义。"));
                dropped.Add(definition.Id);
                keptIds.Remove(definition.Id);
                changed = true;
            }
        }

        return dropped.Count == 0
            ? kept
            : kept.Where(definition => !dropped.Contains(definition.Id)).ToList();
    }

    /// <summary>
    /// 展开后才有意义的校验：属性组把属性合并进来，片段把部件拼进来，继承把父定义铺平，
    /// 因此标签插值/条件/重复/生成器/引用/策略只能在展开结果上判。
    /// </summary>
    internal static IReadOnlyList<UserBlockStructureIssue> ValidateExpandedStructure(
        UserBlockDefinition definition,
        UserBlockComposition composition,
        IReadOnlyList<UserBlockDefinition>? scope = null)
    {
        var expanded = UserBlockCompositionRules.Expand(definition, composition, scope);
        var attributes = expanded.Attributes;
        var issues = new List<UserBlockStructureIssue>();

        issues.AddRange(UserBlockStructureRules.ValidateWhenSourceFields(expanded.Structure));
        issues.AddRange(UserBlockStructureRules.ValidateTagFields(expanded.Structure, attributes));
        issues.AddRange(UserBlockStructureRules.ValidateWhenFields(expanded.Structure, attributes));
        issues.AddRange(UserBlockStructureRules.ValidateRepeatFields(expanded.Structure, expanded.StructureKey));
        issues.AddRange(UserBlockStructureRules.ValidateGeneratorFields(expanded.Structure));
        issues.AddRange(UserBlockStructureRules.ValidateRefFields(expanded.Structure));
        issues.AddRange(UserBlockStructureRules.ValidatePolicyFields(expanded.Structure));

        // 正文槽位：围栏定义必须能放正文（继承/组合展开后重新判，父部件也可能提供 body）。
        if (expanded.AppliesTo is null && !UserBlockStructureRules.HasContentSlot(expanded.Structure))
        {
            issues.Add(new UserBlockStructureIssue(
                "USER_ELEMENTS_STRUCTURE_NO_CONTENT",
                "结构缺少正文槽位（body/content）。"));
        }

        if (issues.Count > 0)
        {
            return issues;
        }

        // 片段里的自定义槽位必须由引用者在 slots 里登记：展开后按引用者的声明面再净化一次。
        var sanitized = UserBlockStructureRules.Sanitize(expanded.Structure);
        return sanitized.Issues;
    }

}
