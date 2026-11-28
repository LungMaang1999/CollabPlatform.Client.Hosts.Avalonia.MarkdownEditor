using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;

namespace CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax;

public static partial class UserBlockStructureRules
{
    /// <summary>命名取值规范化委托：命中返回 true 并给出规范名。</summary>
    public delegate bool RecipeNormalizer(string? value, out string normalized);

    /// <summary>命名内容槽规范化：只接受注册表内的写入器名。</summary>
    public static bool TryNormalizeContentWriter(string? value, out string normalized) =>
        TryNormalizeFromSet(value, ContentWriters, out normalized);

    /// <summary>命名样式配方规范化：只接受注册表内的配方名。</summary>
    public static bool TryNormalizeCssRecipe(string? value, out string normalized) =>
        TryNormalizeFromSet(value, CssRecipes, out normalized);

    /// <summary>命名类名配方规范化：只接受注册表内的配方名。</summary>
    public static bool TryNormalizeClassRecipe(string? value, out string normalized) =>
        TryNormalizeFromSet(value, ClassRecipes, out normalized);

    /// <summary>标签发射条件规范化：当前只有 inline-style 一个固定取值。</summary>
    public static bool TryNormalizeTagCondition(string? value, out string normalized) =>
        TryNormalizeFromSet(value, TagConditions, out normalized);

    private static readonly HashSet<string> TagConditions = new(StringComparer.Ordinal) { "inline-style" };

    /// <summary>部件角色名：与渲染层 <c>ElementPartRole</c> 一一对应的固定枚举名（小写）。</summary>
    public static bool TryNormalizePartRole(string? value, out string normalized) =>
        TryNormalizeFromSet(value, PartRoles, out normalized);

    private static readonly HashSet<string> PartRoles = new(StringComparer.Ordinal)
    {
        "root", "header", "title", "icon", "content", "meta", "rail", "dot", "tail", "wrapper",
    };

    /// <summary>结构键：当前只有 <c>poem</c> 放开诗体的两级重复。</summary>
    public static bool TryNormalizeStructureKey(string? value, out string normalized) =>
        TryNormalizeFromSet(value, StructureKeys, out normalized);

    private static readonly HashSet<string> StructureKeys = new(StringComparer.Ordinal) { "poem" };

    /// <summary>来源子节点条件：固定枚举，kebab 名。</summary>
    public static bool TryNormalizeSourceCondition(string? value, out string normalized) =>
        TryNormalizeFromSet(value, SourceConditions, out normalized);

    private static readonly HashSet<string> SourceConditions = new(StringComparer.Ordinal)
    {
        "always", "poem-title", "poem-author", "poem-dynasty", "poem-form",
        "poem-source", "poem-note", "poem-header", "poem-author-line", "poem-source-and-note",
    };

    /// <summary>固定集合名：repeat / child-collection / emit-when-collection 共用。</summary>
    public static bool TryNormalizeCollection(string? value, out string normalized) =>
        TryNormalizeFromSet(value, Collections, out normalized);

    private static readonly HashSet<string> Collections = new(StringComparer.Ordinal)
    {
        "backrefs", "timeline-tags", "timeline-items", "stanzas", "lines",
    };

    /// <summary>结构变体：与渲染层 <c>ElementTemplateVariant</c> 的显式档位一一对应（小写）。</summary>
    public static bool TryNormalizeVariant(string? value, out string normalized) =>
        TryNormalizeFromSet(value, Variants, out normalized);

    /// <summary>
    /// 容器条目行的起始标记（如 <c>@@</c>）：≤4 个非空白、非字母数字字符。
    /// 空值不合法；未声明时由解析器回落 <c>@@</c>，旧行为逐字节不变。
    /// </summary>
    public static bool TryNormalizeItemMarker(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (trimmed.Length > 4)
        {
            return false;
        }

        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch) || char.IsLetterOrDigit(ch))
            {
                return false;
            }
        }

        normalized = trimmed;
        return true;
    }

    private static readonly HashSet<string> Variants = new(StringComparer.Ordinal)
    {
        "default", "card", "minimal", "left", "right", "center",
    };

    /// <summary>空集合占位：只接受注册表里的名字，HTML 字面量留在代码。</summary>
    public static bool TryNormalizeEmptyCollection(string? value, out string normalized) =>
        TryNormalizeFromSet(value, EmptyCollections, out normalized);

    private static readonly HashSet<string> EmptyCollections = new(StringComparer.Ordinal) { "timeline-empty" };

    /// <summary>模板选择器：<c>admonition:present|absent</c>（按已声明属性是否存在选结构）。</summary>
    public static bool TryNormalizeSelector(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var text = value.Trim().ToLowerInvariant();
        if (text is not ("admonition:present" or "admonition:absent" or "none"))
        {
            return false;
        }

        normalized = text;
        return true;
    }

    private static bool TryNormalizeFromSet(string? value, IReadOnlySet<string> allowed, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var candidate = value.Trim().ToLowerInvariant();
        if (!allowed.Contains(candidate))
        {
            return false;
        }

        normalized = candidate;
        return true;
    }

    /// <summary>
    /// 显式属性绑定规范化：<c>{source}@{name}</c>，来源是封闭枚举，名字走安全白名单。
    /// 来源里的冒号只用于固定参数（如 <c>node:url:link</c>），不接受任意字段名。
    /// </summary>
    public static bool TryNormalizeAttributeBinding(
        string? token,
        out UserBlockPartAttribute attribute)
    {
        attribute = null!;
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var text = token.Trim();
        var at = text.IndexOf('@');
        if (at <= 0 || at == text.Length - 1)
        {
            return false;
        }

        var source = text[..at].Trim().ToLowerInvariant();
        var name = text[(at + 1)..].Trim().ToLowerInvariant();
        if (!AllowedBoundAttributeNames.Contains(name) || !IsKnownAttributeSource(source))
        {
            return false;
        }

        var policy = source switch
        {
            "node:url:link" => "link",
            "node:url:image" => "image",
            "node:href:backlink" => "backlink",
            "ref:backref-href" => "backlink",
            _ => null,
        };

        attribute = new UserBlockPartAttribute(name, source, policy);
        return true;
    }

    private static bool IsKnownAttributeSource(string source) => source switch
    {
        "node-text" or "node:anchor" or "node:id" or "node:url:link" or "node:url:image"
            or "node:href:backlink" or "node:timeline-side-effective"
            or "node:slug" or "node:anchor-index"
            or "presence:collapse-open"
            or "ref:target" or "ref:backref-href" or "ref:backref-item"
            or "ref:backref-title" or "ref:backref-aria-label" => true,
        _ => IsLiteralAttributeSource(source),
    };

    /// <summary>常量属性值只允许短标识符（如 <c>lazy</c>），不接受引号、空格或任何可执行片段。</summary>
    private static bool IsLiteralAttributeSource(string source)
    {
        const string prefix = "literal:";
        if (!source.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var value = source[prefix.Length..];
        if (value.Length is 0 or > 32)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!char.IsAsciiLetterLower(ch) && !char.IsAsciiDigit(ch) && ch is not '-' and not '_')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>槽位 token 规范化；只接受内建槽位（调用方丢弃该部件）。</summary>
    public static bool TryNormalizePart(string? part, out string normalized) =>
        TryNormalizePart(part, null, out normalized);

    /// <summary>
    /// 槽位 token 规范化：内建槽位或定义级已声明的自定义槽位才受理；
    /// <paramref name="customSlots"/> 为 null 表示只看内建槽位。
    /// </summary>
    public static bool TryNormalizePart(
        string? part,
        IReadOnlyCollection<string>? customSlots,
        out string normalized) =>
        TryNormalizePart(part, customSlots, allowUndeclared: false, out normalized);

    /// <summary>
    /// <paramref name="allowUndeclared"/> 为 true 时，格式合法的自定义槽位即使没在本定义声明也受理：
    /// 继承定义的自定义槽位可能只声明在父定义里，读入/写回时要等到合并后再判。
    /// </summary>
    public static bool TryNormalizePart(
        string? part,
        IReadOnlyCollection<string>? customSlots,
        bool allowUndeclared,
        out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(part))
        {
            return false;
        }

        var value = part.Trim().ToLowerInvariant();
        if (!BuiltInParts.Contains(value))
        {
            if (allowUndeclared && TryNormalizeSlotName(value, out var accepted))
            {
                normalized = accepted;
                return true;
            }

            if (customSlots is null || !customSlots.Contains(value))
            {
                return false;
            }
        }

        normalized = value;
        return true;
    }

    /// <summary>槽位名是否内建。</summary>
    public static bool IsBuiltInSlot(string? name) =>
        !string.IsNullOrWhiteSpace(name) && BuiltInParts.Contains(name.Trim().ToLowerInvariant());

    /// <summary>
    /// 自定义槽名格式：小写字母开头，后续小写字母/数字/连字符，长度 1..
    /// <see cref="MaxSlotNameLength"/>。输入先裁剪并转小写。
    /// </summary>
    public static bool TryNormalizeSlotName(string? name, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var value = name.Trim().ToLowerInvariant();
        if (value.Length is 0 or > MaxSlotNameLength || !char.IsAsciiLetterLower(value[0]))
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-')
            {
                return false;
            }
        }

        normalized = value;
        return true;
    }

    /// <summary>
    /// 规范化定义级自定义槽位声明：格式非法、与内建槽位冲突、重复、超过上限的条目
    /// 一律丢弃并给出固定诊断码，保留首次出现的合法条目与声明顺序。
    /// </summary>
    public static IReadOnlyList<string> NormalizeSlotDeclarations(
        IEnumerable<string>? slots,
        ICollection<UserBlockStructureIssue>? issues)
    {
        var result = new List<string>();
        if (slots is null)
        {
            return result;
        }

        foreach (var raw in slots)
        {
            if (result.Count >= MaxCustomSlots)
            {
                issues?.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_SLOT_LIMIT",
                    $"自定义槽位超过 {MaxCustomSlots} 个，已丢弃后续声明。"));
                break;
            }

            if (!TryNormalizeSlotName(raw, out var name))
            {
                issues?.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_SLOT_NAME_INVALID",
                    $"自定义槽位名 '{raw}' 非法：需小写字母开头，仅含小写字母、数字或连字符，最长 {MaxSlotNameLength}。"));
                continue;
            }

            if (BuiltInParts.Contains(name))
            {
                issues?.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_SLOT_NAME_RESERVED",
                    $"自定义槽位名 '{name}' 与内建槽位冲突，已忽略该声明。"));
                continue;
            }

            if (result.Contains(name, StringComparer.Ordinal))
            {
                issues?.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_SLOT_DUPLICATE",
                    $"自定义槽位名 '{name}' 重复声明，已保留首次出现的条目。"));
                continue;
            }

            result.Add(name);
        }

        return result;
    }

    /// <summary>
    /// 标签名规范化：白名单内返回 true；schema v2 的受控插值（<c>{field}</c> 或
    /// <c>前缀{field}</c>）按同一入口受理，前缀与字段名都规范化为小写。
    /// 前缀的字符面与展开是否合法由 <see cref="ValidateTagFields"/> 在保存时校验。
    /// </summary>
    public static bool TryNormalizeTag(string? tag, out string normalized) =>
        TryNormalizeTag(tag, null, out normalized);

    /// <summary>
    /// 带策略的标签规范化：受控标签 <c>a</c>/<c>img</c>/<c>input</c> 只有在该策略下才放行；
    /// 其余标签仍走通用白名单。策略本身由 <see cref="TryNormalizePolicy"/> 先行校验。
    /// </summary>
    public static bool TryNormalizeTag(string? tag, string? policy, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(tag))
        {
            return false;
        }

        var value = tag.Trim();
        if (TryParseTagTemplate(value, out var prefix, out var field))
        {
            normalized = prefix + "{" + field + "}";
            return true;
        }

        value = value.ToLowerInvariant();
        if (AllowedTags.Contains(value))
        {
            normalized = value;
            return true;
        }

        if (policy is not null
            && ControlledTagPolicies.TryGetValue(value, out var policies)
            && policies.Contains(policy))
        {
            normalized = value;
            return true;
        }

        return false;
    }

    /// <summary>引用索引取值规范化：只接受 <c>slug</c>/<c>ordinal</c>/<c>backrefs</c>。</summary>
    public static bool TryNormalizeRef(string? reference, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(reference))
        {
            return false;
        }

        var value = reference.Trim().ToLowerInvariant();
        if (!AllowedRefs.Contains(value))
        {
            return false;
        }

        normalized = value;
        return true;
    }

    /// <summary>安全策略名规范化：只接受固定枚举内的策略。</summary>
    public static bool TryNormalizePolicy(string? policy, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(policy))
        {
            return false;
        }

        var value = policy.Trim().ToLowerInvariant();
        if (!AllowedPolicies.Contains(value))
        {
            return false;
        }

        normalized = value;
        return true;
    }

    /// <summary>标签是否属于受控元素（<c>a</c>/<c>img</c>/<c>input</c>）。</summary>
    public static bool IsControlledTag(string? tag) =>
        !string.IsNullOrWhiteSpace(tag)
        && ControlledTagPolicies.ContainsKey(tag.Trim().ToLowerInvariant());

    /// <summary>标签是否被任何策略禁止（脚本、样式、嵌入、表单等）。</summary>
    public static bool IsForbiddenTag(string? tag) =>
        !string.IsNullOrWhiteSpace(tag)
        && ForbiddenTags.Contains(tag.Trim().ToLowerInvariant());

    /// <summary>策略是否允许该标签：受控标签必须精确匹配，<c>text</c> 只允许通用白名单标签。</summary>
    public static bool PolicyAllowsTag(string policy, string tag)
    {
        var value = tag.Trim().ToLowerInvariant();
        if (string.Equals(policy, "text", StringComparison.Ordinal))
        {
            return AllowedTags.Contains(value);
        }

        return PolicyTags.TryGetValue(policy, out var tags) && tags.Contains(value);
    }

    /// <summary>
    /// 标签是否为受控插值模板：<c>{field}</c> 或“字面前缀 + 单个 <c>{field}</c>”（如 <c>h{level}</c>）。
    /// 当前只允许一个洞；多个洞、拆段拼接、表达式一律不算模板。
    /// </summary>
    public static bool IsTagExpression(string? tag) => TryParseTagTemplate(tag, out _, out _);

    /// <summary>取插值字段名（小写）；不是合法模板时返回 false。</summary>
    public static bool TryGetTagField(string? tag, out string field)
    {
        if (TryParseTagTemplate(tag, out _, out field))
        {
            return true;
        }

        field = string.Empty;
        return false;
    }

    /// <summary>
    /// 槽位文本模板：只允许<b>纯洞</b> <c>{field}</c>（不接受字面前缀）。
    /// 与标签插值共用字段名规则，但语义是“把字段值写进内容”，不是“拼标签名”。
    /// </summary>
    public static bool TryParseFieldTemplate(string? text, out string field)
    {
        if (TryParseTagTemplate(text, out var prefix, out field) && prefix.Length == 0)
        {
            return true;
        }

        field = string.Empty;
        return false;
    }

    /// <summary>
    /// 受控 URL 绑定的声明规范化：<c>href</c> 只允许配 <c>a</c>，<c>src</c> 只允许配 <c>img</c>；
    /// 取值必须是纯洞 <c>{field}</c>。只做声明层校验，URL 值的安全校验在渲染期按解码后结果做。
    /// </summary>
    public static bool TryNormalizeBoundAttribute(
        string? tag,
        string? attributeName,
        string? template,
        out string normalized,
        out string? errorCode)
    {
        normalized = string.Empty;
        errorCode = null;

        var name = attributeName?.Trim().ToLowerInvariant();
        if (name is not (HrefAttribute or SrcAttribute))
        {
            errorCode = "USER_ELEMENTS_STRUCTURE_BIND_ATTRIBUTE_UNKNOWN";
            return false;
        }

        var expectedTag = string.Equals(name, HrefAttribute, StringComparison.Ordinal) ? "a" : "img";
        var actualTag = tag?.Trim().ToLowerInvariant();
        if (!string.Equals(actualTag, expectedTag, StringComparison.Ordinal))
        {
            errorCode = "USER_ELEMENTS_STRUCTURE_BIND_TAG_MISMATCH";
            return false;
        }

        if (!TryParseFieldTemplate(template, out var field))
        {
            errorCode = "USER_ELEMENTS_STRUCTURE_BIND_TEMPLATE_INVALID";
            return false;
        }

        normalized = "{" + field + "}";
        return true;
    }

    /// <summary>取模板字面前缀（小写）；静态标签返回 false，空前缀返回 true 且为空串。</summary>
    public static bool TryGetTagPrefix(string? tag, out string prefix)    {
        if (TryParseTagTemplate(tag, out prefix, out _))
        {
            return true;
        }

        prefix = string.Empty;
        return false;
    }

    /// <summary>标签前缀允许的字符：字母开头，后续字母/数字/<c>-</c>；语义上限见 <see cref="MaxTagPrefixLength"/>。</summary>
    public static bool IsValidTagPrefix(string? prefix)
    {
        if (string.IsNullOrEmpty(prefix))
        {
            return true;
        }

        if (!char.IsAsciiLetter(prefix[0]))
        {
            return false;
        }

        foreach (var c in prefix)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '-')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 条件表达式是否是合法形态：<c>{field}=={value}</c>。
    /// 字段名按属性键规则（字母开头、字母/数字/<c>-</c>/<c>_</c>，最长 64）；
    /// 右值只允许字母、数字、<c>-</c>、<c>_</c>（最长 <see cref="MaxWhenValueLength"/>），
    /// 因此不可能拼出表达式、取反、函数调用或脚本。
    /// </summary>
    public static bool TryParseWhen(string? when, out string field, out string value)
    {
        field = string.Empty;
        value = string.Empty;
        if (string.IsNullOrWhiteSpace(when))
        {
            return false;
        }

        var text = when.Trim();
        var separator = text.IndexOf(WhenSeparator, StringComparison.Ordinal);
        if (separator <= 0)
        {
            return false;
        }

        // 只允许一个比较符：字段名与右值都不允许再出现 '='，避免拼出链式条件。
        if (text.IndexOf(WhenSeparator, separator + WhenSeparator.Length, StringComparison.Ordinal) >= 0)
        {
            return false;
        }

        var fieldText = text[..separator];
        var valueText = text[(separator + WhenSeparator.Length)..];
        if (!IsSafeWhenField(fieldText) || !IsSafeWhenValue(valueText))
        {
            return false;
        }

        field = fieldText.ToLowerInvariant();
        value = valueText;
        return true;
    }

    /// <summary>条件表达式是否合法；不做字段是否已声明的判断（那属于保存期校验）。</summary>
    public static bool IsWhenExpression(string? when) => TryParseWhen(when, out _, out _);

    /// <summary>规范化条件表达式（字段小写、去空白）；非法时返回 null。</summary>
    public static string? NormalizeWhen(string? when) =>
        TryParseWhen(when, out var field, out var value) ? field + WhenSeparator + value : null;

    /// <summary>重复集合名规范化：只接受固定枚举内的派生集合，按小写返回。</summary>
    public static bool TryNormalizeRepeat(string? repeat, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(repeat))
        {
            return false;
        }

        var value = repeat.Trim().ToLowerInvariant();
        if (!AllowedRepeatCollections.Contains(value))
        {
            return false;
        }

        normalized = value;
        return true;
    }

    /// <summary>重复上限是否在 1..<see cref="DefaultRepeatMax"/> 之间。</summary>
    public static bool IsValidRepeatMax(int max) => max is >= MinRepeatMax and <= DefaultRepeatMax;

    /// <summary>允许的重复集合名（只读；供文档与测试核对，不接受定义侧扩展）。</summary>
    public static IReadOnlySet<string> RepeatCollections => AllowedRepeatCollections;

    /// <summary>允许的重复集合名，按诊断文案顺序排列。</summary>
    public static IReadOnlyList<string> RepeatCollectionNames => RepeatCollectionOrder;

    /// <summary>源数据条件规范化：只接受固定枚举内的取值，按小写返回。</summary>
    public static bool TryNormalizeWhenSource(string? condition, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(condition))
        {
            return false;
        }

        var value = condition.Trim().ToLowerInvariant();
        if (!AllowedWhenSources.Contains(value))
        {
            return false;
        }

        normalized = value;
        return true;
    }

    /// <summary>允许的源数据条件取值集合（只读；供文档与测试核对，不接受定义侧扩展）。</summary>
    public static IReadOnlySet<string> WhenSources => AllowedWhenSources;

    /// <summary>允许的源数据条件，按诊断文案顺序排列。</summary>
    public static IReadOnlyList<string> WhenSourceNames => WhenSourceOrder;

    /// <summary>生成器名规范化：只接受固定注册表内的名字（按小写返回）。</summary>
    public static bool TryNormalizeGenerator(string? generator, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(generator))
        {
            return false;
        }

        var value = generator.Trim().ToLowerInvariant();
        if (!AllowedGenerators.ContainsKey(value))
        {
            return false;
        }

        normalized = value;
        return true;
    }

    /// <summary>注册表内的生成器名（只读；供文档与测试核对，不接受定义侧扩展）。</summary>
    public static IReadOnlyCollection<string> GeneratorNames => AllowedGenerators.Keys;

    /// <summary>
    /// <c>code-highlight</c> 的封闭语言枚举判定：渲染器与校验共用同一份值域，
    /// 不在枚举内的语言不会被当成“无高亮纯文本”继续输出。
    /// </summary>
    public static bool IsCodeHighlightLanguage(string? language)
    {
        return !string.IsNullOrWhiteSpace(language)
               && AllowedGenerators.TryGetValue("code-highlight", out var rules)
               && rules.TryGetValue("lang", out var rule)
               && rule.AllowedValues is { } values
               && values.Contains(language.Trim().ToLowerInvariant());
    }

    /// <summary>
    /// 规范化生成器参数：只允许该生成器声明的参数名，值按枚举或整数区间校验；
    /// 按键排序输出（确定性）。未知键、重复键、值越界、格式错误一律拒绝并给出固定诊断码。
    /// </summary>
    public static bool TryNormalizeGeneratorParams(
        string? generator,
        string? parameters,
        out string? normalized,
        out string? errorCode)
    {
        normalized = null;
        errorCode = null;
        if (string.IsNullOrWhiteSpace(generator)
            || !AllowedGenerators.TryGetValue(generator, out var rules))
        {
            errorCode = "USER_ELEMENTS_STRUCTURE_GENERATOR_UNKNOWN";
            return false;
        }

        if (string.IsNullOrWhiteSpace(parameters))
        {
            if (RequiredGeneratorParams.TryGetValue(generator, out var requiredWhenEmpty)
                && requiredWhenEmpty.Count > 0)
            {
                errorCode = "USER_ELEMENTS_STRUCTURE_GENERATOR_PARAM_REQUIRED";
                return false;
            }

            return true;
        }

        var pairs = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in parameters.Split(';'))
        {
            var token = raw.Trim();
            if (token.Length == 0)
            {
                continue;
            }

            var separator = token.IndexOf('=');
            if (separator <= 0)
            {
                errorCode = "USER_ELEMENTS_STRUCTURE_GENERATOR_PARAM_MALFORMED";
                return false;
            }

            var key = token[..separator].Trim().ToLowerInvariant();
            var value = token[(separator + 1)..].Trim().ToLowerInvariant();
            if (!rules.TryGetValue(key, out var rule))
            {
                errorCode = "USER_ELEMENTS_STRUCTURE_GENERATOR_PARAM_UNKNOWN";
                return false;
            }

            if (pairs.ContainsKey(key))
            {
                errorCode = "USER_ELEMENTS_STRUCTURE_GENERATOR_PARAM_DUPLICATE";
                return false;
            }

            if (!rule.IsValid(value))
            {
                errorCode = "USER_ELEMENTS_STRUCTURE_GENERATOR_PARAM_VALUE_INVALID";
                return false;
            }

            pairs[key] = value;
        }

        if (RequiredGeneratorParams.TryGetValue(generator, out var required))
        {
            foreach (var key in required)
            {
                if (!pairs.ContainsKey(key))
                {
                    errorCode = "USER_ELEMENTS_STRUCTURE_GENERATOR_PARAM_REQUIRED";
                    return false;
                }
            }
        }

        if (pairs.Count == 0)
        {
            return true;
        }

        var builder = new StringBuilder();
        foreach (var pair in pairs)
        {
            if (builder.Length > 0)
            {
                builder.Append(';');
            }

            builder.Append(pair.Key).Append('=').Append(pair.Value);
        }

        var text = builder.ToString();
        if (text.Length > MaxGeneratorParamsLength)
        {
            errorCode = "USER_ELEMENTS_STRUCTURE_GENERATOR_PARAM_MALFORMED";
            return false;
        }

        normalized = text;
        return true;
    }

    private static bool IsSafeWhenField(string field)
    {
        if (field.Length is 0 or > 64 || !char.IsAsciiLetter(field[0]))
        {
            return false;
        }

        foreach (var c in field)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSafeWhenValue(string value)
    {
        if (value.Length is 0 or > MaxWhenValueLength)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 拆分条件类名：<c>name?field==value</c>。普通类名返回 false 且 <paramref name="condition"/> 为空。
    /// 条件类名与条件部件共用同一条件文法与校验码。
    /// </summary>
    public static bool TrySplitConditionalClassToken(
        string? token,
        out string name,
        out string condition)
    {
        name = token ?? string.Empty;
        condition = string.Empty;
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        var separator = token.IndexOf(ConditionalClassSeparator);
        if (separator < 0)
        {
            return false;
        }

        name = token[..separator];
        condition = token[(separator + 1)..];
        return true;
    }

    /// <summary>
    /// 去掉类名里的条件后缀，只保留无条件 token。求值消费落地前，
    /// 任何投影（图/模板）都必须经这里过滤，绝不把 <c>?field==value</c> 写进 HTML class。
    /// </summary>
    public static string? StripConditionalClasses(string? className)
    {
        if (string.IsNullOrWhiteSpace(className))
        {
            return null;
        }

        var tokens = new List<string>();
        foreach (var token in className.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!TrySplitConditionalClassToken(token, out _, out var condition) || condition.Length == 0)
            {
                tokens.Add(token);
            }
        }

        return tokens.Count == 0 ? null : string.Join(' ', tokens);
    }

    /// <summary>枚举类名中的全部 token（含条件 token），供保存期校验逐条检查条件。</summary>
    public static IReadOnlyList<string> EnumerateClassTokens(string? className) =>
        string.IsNullOrWhiteSpace(className)
            ? Array.Empty<string>()
            : className.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static bool TryParseTagTemplate(string? tag, out string prefix, out string field)
    {
        prefix = string.Empty;
        field = string.Empty;
        if (string.IsNullOrWhiteSpace(tag))
        {
            return false;
        }

        var value = tag.Trim();
        var open = value.IndexOf('{');
        if (open < 0 || value.IndexOf('{', open + 1) >= 0)
        {
            return false;
        }

        // 洞必须在末尾：前缀只能是字面量，洞后不允许再拼接。
        if (value.IndexOf('}') != value.Length - 1)
        {
            return false;
        }

        var name = value[(open + 1)..^1];
        if (name.Length is 0 or > 64 || !char.IsAsciiLetter(name[0]))
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
            {
                return false;
            }
        }

        var literal = value[..open];
        // 净化层只保证文本语法可逆（不含分段符、尖括号、引号等）；
        // 前缀的语义字符面与长度由 ValidateTagFields 阻断保存。
        if (literal.Length > MaxTagPrefixLength * 4)
        {
            return false;
        }

        foreach (var c in literal)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))
            {
                return false;
            }
        }

        prefix = literal.ToLowerInvariant();
        field = name.ToLowerInvariant();
        return true;
    }

}
