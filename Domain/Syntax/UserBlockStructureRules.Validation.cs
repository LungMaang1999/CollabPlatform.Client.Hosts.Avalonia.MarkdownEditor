using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;

namespace CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax;

public static partial class UserBlockStructureRules
{
    /// <summary>槽位文本引用的是否为已声明字段；保存期校验用。</summary>
    public static IReadOnlyList<UserBlockStructureIssue> ValidateTextField(
        UserBlockStructure? structure,
        IReadOnlyList<UserBlockAttributeDeclaration>? attributes)
    {
        if (structure?.Root is null)
        {
            return [];
        }

        var issues = new List<UserBlockStructureIssue>();
        ValidateTextField(structure.Root, attributes, issues);
        return issues;

        static void ValidateTextField(
            UserBlockPart part,
            IReadOnlyList<UserBlockAttributeDeclaration>? attributes,
            List<UserBlockStructureIssue> issues)
        {
            if (part.Text is not null && TryParseFieldTemplate(part.Text, out var field))
            {
                var declared = attributes is not null
                    && attributes.Any(attribute =>
                        string.Equals(attribute.Key, field, StringComparison.OrdinalIgnoreCase));
                if (!declared)
                {
                    issues.Add(new UserBlockStructureIssue(
                        "USER_ELEMENTS_STRUCTURE_TEXT_FIELD_UNKNOWN",
                        $"结构部件 '{part.Part}' 的槽位文本引用了未声明字段 '{field}'，运行时将输出空内容。"));
                }
            }

            foreach (var child in part.Children)
            {
                ValidateTextField(child, attributes, issues);
            }
        }
    }

    /// <summary>
    /// 保存期校验：受控 URL 绑定必须与标签配对、必须是 <c>{field}</c> 纯洞模板、
    /// 字段必须已声明；<c>img</c> 的绑定部件必须是叶子。任一不满足即整条拒绝。
    /// </summary>
    public static IReadOnlyList<UserBlockStructureIssue> ValidateBindingFields(
        UserBlockStructure? structure,
        IReadOnlyList<UserBlockAttributeDeclaration>? attributes)
    {
        if (structure?.Root is null)
        {
            return [];
        }

        var issues = new List<UserBlockStructureIssue>();
        CollectBindingIssues(structure.Root, attributes, issues);
        return issues;

        static void CollectBindingIssues(
            UserBlockPart part,
            IReadOnlyList<UserBlockAttributeDeclaration>? attributes,
            List<UserBlockStructureIssue> issues)
        {
            ValidateBound(part, HrefAttribute, part.Href, attributes, issues);
            ValidateBound(part, SrcAttribute, part.Src, attributes, issues);

            if (part.Src is not null && part.Children.Count > 0)
            {
                issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_BIND_REQUIRES_LEAF",
                    $"结构部件 '{part.Part}' 声明了图片地址绑定但仍含子部件：img 必须是叶子。"));
            }

            foreach (var child in part.Children)
            {
                CollectBindingIssues(child, attributes, issues);
            }
        }

        static void ValidateBound(
            UserBlockPart part,
            string attributeName,
            string? template,
            IReadOnlyList<UserBlockAttributeDeclaration>? attributes,
            List<UserBlockStructureIssue> issues)
        {
            if (template is null)
            {
                return;
            }

            if (!TryNormalizeBoundAttribute(part.Tag, attributeName, template, out var normalized, out var errorCode))
            {
                issues.Add(new UserBlockStructureIssue(
                    errorCode!,
                    $"结构部件 '{part.Part}' 的 {attributeName} 绑定 '{template}' 非法："
                    + (string.Equals(attributeName, HrefAttribute, StringComparison.Ordinal)
                        ? "href 只允许出现在 a 部件上。"
                        : "src 只允许出现在 img 部件上。")));
                return;
            }

            TryParseFieldTemplate(normalized, out var field);
            var declared = attributes is not null
                && attributes.Any(attribute =>
                    string.Equals(attribute.Key, field, StringComparison.OrdinalIgnoreCase));
            if (!declared)
            {
                issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_BIND_FIELD_UNKNOWN",
                    $"结构部件 '{part.Part}' 的 {attributeName} 绑定引用了未声明字段 '{field}'。"));
            }
        }
    }

    /// <summary>
    /// 受控 URL 绑定的值检查：先做有界解码（HTML 实体 → 百分号，循环到稳定），
    /// 再剔除控制/格式/空白字符，最后只按<b>规范化后的协议</b>判定。
    /// 允许 <c>http</c>/<c>https</c>/<c>mailto</c>、相对路径与锚点 <c>#</c>；
    /// 其余协议（<c>javascript</c>/<c>data</c>/<c>vbscript</c>/<c>file</c> 等）一律拒绝。
    /// 超长值直接拒绝，不做截断。
    /// </summary>
    public static bool IsSafeBoundUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxBoundUrlLength)
        {
            return false;
        }

        var decoded = value;
        for (var pass = 0; pass < 4; pass++)
        {
            var next = WebUtility.HtmlDecode(decoded);
            next = TryUnescapePercent(next);
            if (string.Equals(next, decoded, StringComparison.Ordinal))
            {
                break;
            }

            decoded = next;
            if (decoded.Length > MaxBoundUrlLength)
            {
                return false;
            }
        }

        var probe = new StringBuilder(decoded.Length);
        foreach (var c in decoded)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (char.IsWhiteSpace(c)
                || category is UnicodeCategory.Control
                    or UnicodeCategory.Format
                    or UnicodeCategory.SpaceSeparator
                    or UnicodeCategory.LineSeparator
                    or UnicodeCategory.ParagraphSeparator)
            {
                continue;
            }

            probe.Append(c);
        }

        if (probe.Length == 0 || probe.Length > MaxBoundUrlLength)
        {
            return false;
        }

        var normalized = probe.ToString();

        // 协议相对地址（//host）与反斜杠变形都按外部地址处理，不在白名单内。
        if (normalized.StartsWith("//", StringComparison.Ordinal)
            || normalized.Contains('\\'))
        {
            return false;
        }

        var colon = normalized.IndexOf(':');
        if (colon >= 0)
        {
            var pathStart = FirstIndex(normalized, '/', '?', '#');
            if (pathStart < 0 || colon < pathStart)
            {
                var scheme = normalized[..colon];
                if (!IsValidSchemeToken(scheme))
                {
                    return false;
                }

                return scheme.ToLowerInvariant() is "http" or "https" or "mailto";
            }
        }

        // 没有协议：相对路径、锚点、查询串都按相对地址放行。
        return true;

        static int FirstIndex(string text, params char[] chars)
        {
            var result = -1;
            foreach (var c in chars)
            {
                var index = text.IndexOf(c);
                if (index >= 0 && (result < 0 || index < result))
                {
                    result = index;
                }
            }

            return result;
        }

        static bool IsValidSchemeToken(string scheme) =>
            scheme.Length > 0
            && char.IsAsciiLetter(scheme[0])
            && scheme.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.');

        static string TryUnescapePercent(string text)
        {
            try
            {
                return Uri.UnescapeDataString(text);
            }
            catch (UriFormatException)
            {
                return text;
            }
        }
    }

    /// <summary>
    /// 保存期校验：源数据条件必须是固定枚举值，且不能与字段条件 <c>when</c> 同时声明——
    /// 一个部件只有一个条件槽位，叠加会变成隐式 AND。任一不满足即整条拒绝。
    /// </summary>
    public static IReadOnlyList<UserBlockStructureIssue> ValidateWhenSourceFields(UserBlockStructure? structure)
    {
        if (structure?.Root is null)
        {
            return Array.Empty<UserBlockStructureIssue>();
        }

        var issues = new List<UserBlockStructureIssue>();
        CollectWhenSourceIssues(structure.Root, issues);
        return issues;
    }

    private static void CollectWhenSourceIssues(UserBlockPart part, List<UserBlockStructureIssue> issues)
    {
        if (part.WhenSource is not null)
        {
            if (!TryNormalizeWhenSource(part.WhenSource, out _))
            {
                issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_WHEN_SOURCE_UNKNOWN",
                    $"结构部件 '{part.Part}' 的源数据条件 '{part.WhenSource}' 不在允许的枚举内"
                    + $"（{string.Join('、', WhenSourceOrder)}）。"));
            }
            else if (part.When is not null)
            {
                issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_WHEN_SOURCE_CONFLICT",
                    $"结构部件 '{part.Part}' 同时声明了字段条件 '{part.When}' 与源数据条件 "
                    + $"'{part.WhenSource}'：一个部件只允许一个条件槽位。"));
            }
        }

        foreach (var child in part.Children)
        {
            CollectWhenSourceIssues(child, issues);
        }
    }

    /// <summary>
    /// 保存期校验：每个插值都必须命中已声明的枚举字段；前缀必须是安全字符且不超长；
    /// 字段的每个允许值与前缀拼出的完整标签都必须落在标签白名单内。
    /// 任一条件不满足即整条拒绝（调用方不得降级为“保留其余部件”）。
    /// </summary>
    public static IReadOnlyList<UserBlockStructureIssue> ValidateTagFields(
        UserBlockStructure? structure,
        IReadOnlyList<UserBlockAttributeDeclaration>? attributes)
    {
        if (structure?.Root is null)
        {
            return Array.Empty<UserBlockStructureIssue>();
        }

        var byKey = new Dictionary<string, UserBlockAttributeDeclaration>(StringComparer.OrdinalIgnoreCase);
        foreach (var attribute in attributes ?? [])
        {
            byKey.TryAdd(attribute.Key, attribute);
        }

        var issues = new List<UserBlockStructureIssue>();
        CollectTagFieldIssues(structure.Root, byKey, issues);
        return issues;
    }

    private static void CollectTagFieldIssues(
        UserBlockPart part,
        IReadOnlyDictionary<string, UserBlockAttributeDeclaration> attributes,
        List<UserBlockStructureIssue> issues)
    {
        // 含花括号但拼不成模板：多个洞、洞不在末尾、字段名非法——保存前阻断，不能静默丢部件。
        if (!TryParseTagTemplate(part.Tag, out var prefix, out var field))
        {
            if (part.Tag is { } tagText && (tagText.Contains('{') || tagText.Contains('}')))
            {
                issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_TAG_TEMPLATE_INVALID",
                    $"结构部件 '{part.Part}' 的标签模板 '{part.Tag}' 非法：只允许“字面前缀 + 单个 {{field}}”且洞必须在末尾。"));
            }
        }
        else
        {
            if (!IsValidTagPrefix(prefix))
            {
                issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_TAG_PREFIX_INVALID",
                    $"结构部件 '{part.Part}' 的标签前缀 '{prefix}' 含非法字符：只允许字母、数字与 '-'，且以字母开头。"));
            }
            else if (prefix.Length > MaxTagPrefixLength)
            {
                issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_TAG_PREFIX_TOO_LONG",
                    $"结构部件 '{part.Part}' 的标签前缀 '{prefix}' 超过 {MaxTagPrefixLength} 个字符。"));
            }
            else if (!attributes.TryGetValue(field, out var declaration))
            {
                issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_TAG_FIELD_UNKNOWN",
                    $"结构部件 '{part.Part}' 的标签插值 '{{{field}}}' 未在属性声明中定义。"));
            }
            else if (declaration.Kind != UserBlockAttributeKind.Enum || declaration.AllowedValues.Count == 0)
            {
                issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_TAG_FIELD_NOT_ENUM",
                    $"结构部件 '{part.Part}' 的标签插值 '{{{field}}}' 要求该字段声明为带允许值的 Enum。"));
            }
            else
            {
                foreach (var value in declaration.AllowedValues)
                {
                    if (!TryNormalizeTag(prefix + value.Trim(), out var tag) || IsTagExpression(tag))
                    {
                        issues.Add(new UserBlockStructureIssue(
                            "USER_ELEMENTS_STRUCTURE_TAG_VALUE_INVALID",
                            $"结构部件 '{part.Part}' 的标签插值 '{prefix}{{{field}}}' 的允许值 '{value}' 展开后不在标签白名单内。"));
                        break;
                    }
                }
            }
        }

        foreach (var child in part.Children)
        {
            CollectTagFieldIssues(child, attributes, issues);
        }
    }

    /// <summary>
    /// 保存期校验：条件部件与条件类名的条件必须命中已声明枚举字段，且右值在枚举内。
    /// 条件形态非法同样整条拒绝，不允许降级为“忽略该条件”。
    /// </summary>
    public static IReadOnlyList<UserBlockStructureIssue> ValidateWhenFields(
        UserBlockStructure? structure,
        IReadOnlyList<UserBlockAttributeDeclaration>? attributes)
    {
        if (structure?.Root is null)
        {
            return Array.Empty<UserBlockStructureIssue>();
        }

        var byKey = new Dictionary<string, UserBlockAttributeDeclaration>(StringComparer.OrdinalIgnoreCase);
        foreach (var attribute in attributes ?? [])
        {
            byKey.TryAdd(attribute.Key, attribute);
        }

        var issues = new List<UserBlockStructureIssue>();
        CollectWhenIssues(structure.Root, byKey, issues);
        return issues;
    }

    private static void CollectWhenIssues(
        UserBlockPart part,
        IReadOnlyDictionary<string, UserBlockAttributeDeclaration> attributes,
        List<UserBlockStructureIssue> issues)
    {
        if (part.When is not null)
        {
            CollectSingleWhenIssue(part.When, $"结构部件 '{part.Part}'", attributes, issues);
        }

        foreach (var token in EnumerateClassTokens(part.Class))
        {
            if (!TrySplitConditionalClassToken(token, out var name, out var condition))
            {
                continue;
            }

            if (!IsSafeClassToken(name))
            {
                issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_CLASS_INVALID",
                    $"条件类名 '{token}' 的类名部分非法：只允许字母、数字、'-' 与 '_'。"));
                continue;
            }

            CollectSingleWhenIssue(condition, $"结构部件 '{part.Part}' 的类名 '{name}'", attributes, issues);
        }

        foreach (var child in part.Children)
        {
            CollectWhenIssues(child, attributes, issues);
        }
    }

    private static void CollectSingleWhenIssue(
        string when,
        string target,
        IReadOnlyDictionary<string, UserBlockAttributeDeclaration> attributes,
        List<UserBlockStructureIssue> issues)
    {
        if (!TryParseWhen(when, out var field, out var value))
        {
            issues.Add(new UserBlockStructureIssue(
                "USER_ELEMENTS_STRUCTURE_WHEN_TEMPLATE_INVALID",
                $"{target} 的条件 '{when}' 非法：只允许 \"字段==枚举值\"，两侧只能用字母、数字、'-' 与 '_'。"));
            return;
        }

        if (!attributes.TryGetValue(field, out var declaration))
        {
            issues.Add(new UserBlockStructureIssue(
                "USER_ELEMENTS_STRUCTURE_WHEN_FIELD_UNKNOWN",
                $"{target} 的条件字段 '{field}' 未在属性声明中定义。"));
            return;
        }

        if (declaration.Kind != UserBlockAttributeKind.Enum || declaration.AllowedValues.Count == 0)
        {
            issues.Add(new UserBlockStructureIssue(
                "USER_ELEMENTS_STRUCTURE_WHEN_FIELD_NOT_ENUM",
                $"{target} 的条件字段 '{field}' 要求该字段声明为带允许值的 Enum。"));
            return;
        }

        if (!declaration.AllowedValues.Contains(value, StringComparer.OrdinalIgnoreCase))
        {
            issues.Add(new UserBlockStructureIssue(
                "USER_ELEMENTS_STRUCTURE_WHEN_VALUE_INVALID",
                $"{target} 的条件值 '{value}' 不在字段 '{field}' 的允许值内（{string.Join('、', declaration.AllowedValues)}）。"));
        }
    }

    /// <summary>
    /// 保存期校验：重复集合必须是固定枚举内的派生集合，上限必须在 1..64，
    /// 不允许嵌套重复（只允许单层），也不允许重复根部件（会产生多个根，结构无法表达）。
    /// 任一不满足即整条拒绝，不允许降级为“忽略重复”。
    /// </summary>
    public static IReadOnlyList<UserBlockStructureIssue> ValidateRepeatFields(
        UserBlockStructure? structure,
        string? structureKey = null)
    {
        if (structure?.Root is null)
        {
            return Array.Empty<UserBlockStructureIssue>();
        }

        var issues = new List<UserBlockStructureIssue>();
        // 结构键声明了诗体时放行固定的一层嵌套（stanzas → lines）；其余结构仍只允许单层重复。
        var allowNested = string.Equals(structureKey, "poem", StringComparison.Ordinal);
        CollectRepeatIssues(structure.Root, repeatDepth: 0, allowNested, issues);
        return issues;
    }

    private static void CollectRepeatIssues(
        UserBlockPart part,
        int repeatDepth,
        bool allowNested,
        List<UserBlockStructureIssue> issues)
    {
        var hasRepeat = part.Repeat is not null;
        if (hasRepeat)
        {
            if (!TryNormalizeRepeat(part.Repeat, out var collection))
            {
                issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_REPEAT_COLLECTION_UNKNOWN",
                    $"结构部件 '{part.Part}' 的重复集合 '{part.Repeat}' 不在允许的派生集合内（{string.Join('、', RepeatCollectionOrder)}）。"));
            }
            else if (!IsValidRepeatMax(part.RepeatMax))
            {
                issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_REPEAT_MAX_INVALID",
                    $"结构部件 '{part.Part}' 的重复上限 {part.RepeatMax} 越界：允许 {MinRepeatMax}~{DefaultRepeatMax}。"));
            }
            else if (repeatDepth > (allowNested ? 1 : 0))
            {
                issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_REPEAT_NESTED",
                    $"结构部件 '{part.Part}' 在重复部件内再次声明重复（{collection}）：只允许单层重复。"));
            }
            else if (string.Equals(part.Part, "root", StringComparison.Ordinal))
            {
                issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_REPEAT_ROOT",
                    "结构根部件不允许重复：一根结构只能有一个顶层部件。"));
            }
        }

        foreach (var child in part.Children)
        {
            CollectRepeatIssues(child, repeatDepth + (hasRepeat ? 1 : 0), allowNested, issues);
        }
    }

    /// <summary>
    /// 保存期校验：生成器必须在固定注册表内，参数必须是该生成器声明的键与值域；
    /// 参数不能脱离生成器单独存在。任一不满足即整条拒绝，不允许降级为“忽略参数”。
    /// </summary>
    public static IReadOnlyList<UserBlockStructureIssue> ValidateGeneratorFields(UserBlockStructure? structure)
    {
        if (structure?.Root is null)
        {
            return Array.Empty<UserBlockStructureIssue>();
        }

        var issues = new List<UserBlockStructureIssue>();
        CollectGeneratorIssues(structure.Root, issues);
        return issues;
    }

    private static void CollectGeneratorIssues(UserBlockPart part, List<UserBlockStructureIssue> issues)
    {
        if (!string.IsNullOrWhiteSpace(part.Generator))
        {
            if (!TryNormalizeGenerator(part.Generator, out var generator))
            {
                issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_GENERATOR_UNKNOWN",
                    $"结构部件 '{part.Part}' 的生成器 '{part.Generator}' 不在允许的注册表内。"));
            }
            else if (!TryNormalizeGeneratorParams(
                         generator,
                         part.GeneratorParams,
                         out _,
                         out var errorCode))
            {
                issues.Add(new UserBlockStructureIssue(
                    errorCode!,
                    $"结构部件 '{part.Part}' 的生成器参数 '{part.GeneratorParams}' 非法："
                    + "只允许该生成器声明的参数名与封闭值域。"));
            }
        }
        else if (!string.IsNullOrWhiteSpace(part.GeneratorParams))
        {
            issues.Add(new UserBlockStructureIssue(
                "USER_ELEMENTS_STRUCTURE_GENERATOR_PARAMS_WITHOUT_GENERATOR",
                $"结构部件 '{part.Part}' 写了生成器参数但没有声明生成器。"));
        }

        foreach (var child in part.Children)
        {
            CollectGeneratorIssues(child, issues);
        }
    }

    /// <summary>
    /// 保存期校验：引用值只能是 <c>slug</c>/<c>ordinal</c>/<c>backrefs</c>，且引用部件必须是叶子。
    /// 任一不满足即整条拒绝，不允许降级为“忽略引用”。
    /// </summary>
    public static IReadOnlyList<UserBlockStructureIssue> ValidateRefFields(UserBlockStructure? structure)
    {
        if (structure?.Root is null)
        {
            return Array.Empty<UserBlockStructureIssue>();
        }

        var issues = new List<UserBlockStructureIssue>();
        CollectRefIssues(structure.Root, issues);
        return issues;
    }

    private static void CollectRefIssues(UserBlockPart part, List<UserBlockStructureIssue> issues)
    {
        if (!string.IsNullOrWhiteSpace(part.Ref))
        {
            if (!TryNormalizeRef(part.Ref, out _))
            {
                issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_REF_UNKNOWN",
                    $"结构部件 '{part.Part}' 的引用值 '{part.Ref}' 不在允许的枚举内。"));
            }
            else if (part.Children.Count > 0)
            {
                issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_REF_REQUIRES_LEAF",
                    $"结构部件 '{part.Part}' 声明了引用 {part.Ref} 但仍含子部件：引用部件必须是叶子。"));
            }
        }

        foreach (var child in part.Children)
        {
            CollectRefIssues(child, issues);
        }
    }

    /// <summary>
    /// 保存期校验：策略必须在固定枚举内，标签必须被该策略允许，受控标签不得缺少策略，
    /// 脚本/样式/嵌入/表单类标签任何策略都不放行。任一不满足即整条拒绝，宁可拒绝也不放行。
    /// </summary>
    public static IReadOnlyList<UserBlockStructureIssue> ValidatePolicyFields(UserBlockStructure? structure)
    {
        if (structure?.Root is null)
        {
            return Array.Empty<UserBlockStructureIssue>();
        }

        var issues = new List<UserBlockStructureIssue>();
        CollectPolicyIssues(structure.Root, issues);
        return issues;
    }

    private static void CollectPolicyIssues(UserBlockPart part, List<UserBlockStructureIssue> issues)
    {
        if (IsForbiddenTag(part.Tag))
        {
            issues.Add(new UserBlockStructureIssue(
                "USER_ELEMENTS_STRUCTURE_POLICY_TAG_FORBIDDEN",
                $"结构标签 '{part.Tag}' 被安全策略禁止。"));
        }
        else if (!string.IsNullOrWhiteSpace(part.Policy))
        {
            if (!TryNormalizePolicy(part.Policy, out var policy))
            {
                issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_POLICY_UNKNOWN",
                    $"结构部件 '{part.Part}' 的安全策略 '{part.Policy}' 不在允许的枚举内。"));
            }
            else if (part.Tag is not null && !PolicyAllowsTag(policy, part.Tag))
            {
                issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_POLICY_TAG_MISMATCH",
                    $"安全策略 '{policy}' 不允许标签 '{part.Tag}'。"));
            }
        }
        else if (IsControlledTag(part.Tag))
        {
            issues.Add(new UserBlockStructureIssue(
                "USER_ELEMENTS_STRUCTURE_POLICY_TAG_MISMATCH",
                $"受控标签 '{part.Tag}' 必须声明匹配的安全策略（a→link/backlink、img→image、input→control）。"));
        }

        foreach (var child in part.Children)
        {
            CollectPolicyIssues(child, issues);
        }
    }

}
