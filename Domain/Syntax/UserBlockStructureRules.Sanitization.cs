using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;

namespace CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax;

public static partial class UserBlockStructureRules
{
    /// <summary>
    /// 类名净化：按空白切 token，只保留 <c>[A-Za-z0-9_-]</c> 组成的 token，
    /// 去重且保持书写顺序。含引号、尖括号、分号等字符的 token 会被整段丢弃。
    /// </summary>
    public static string? SanitizeClass(string? value, ICollection<string>? rejected = null)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var tokens = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!TryNormalizeClassToken(raw, out var token))
            {
                rejected?.Add(raw);
                continue;
            }

            if (seen.Add(token))
            {
                tokens.Add(token);
            }
        }

        return tokens.Count == 0 ? null : string.Join(' ', tokens);
    }

    /// <summary>
    /// 单个类名 token 的规范化：普通 token 原样保留；条件 token
    /// <c>name?field==value</c> 的类名部分按类名规则净化、条件部分按条件文法规范化。
    /// 任一非法即整 token 拒绝。
    /// </summary>
    private static bool TryNormalizeClassToken(string raw, out string token)
    {
        token = raw;
        if (!TrySplitConditionalClassToken(raw, out var name, out var condition))
        {
            return IsSafeClassToken(raw);
        }

        if (!IsSafeClassToken(name) || !IsWhenExpression(condition))
        {
            return false;
        }

        token = name + ConditionalClassSeparator + NormalizeWhen(condition);
        return true;
    }

    private static bool IsSafeClassToken(string token)
    {
        if (token.Length == 0 || token.Length > 64)
        {
            return false;
        }

        foreach (var c in token)
        {
            if (!char.IsLetterOrDigit(c) && c is not ('-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 递归净化结构：丢弃白名单外的标签/槽位、重复槽位、超深与超量部件。
    /// 任一部件被丢弃时其子树一并丢弃，绝不做“就近塞入”的猜测。
    /// <paramref name="allowUndeclaredSlots"/> 供继承定义使用：自定义槽位可能由父定义声明，
    /// 本定义读入/写回时先受理，合并后再按父链并集统一校验。
    /// </summary>
    public static UserBlockStructureSanitizeResult Sanitize(
        UserBlockStructure? structure,
        bool allowUndeclaredSlots = false)
    {
        if (structure?.Root is null)
        {
            return UserBlockStructureSanitizeResult.Empty;
        }

        var issues = new List<UserBlockStructureIssue>();
        var slots = NormalizeSlotDeclarations(structure.Slots, issues);
        var state = new SanitizeState(issues, slots, structure.AllowTransparentParts, allowUndeclaredSlots);
        var root = SanitizePart(structure.Root, depth: 1, state);

        return root is null
            ? new UserBlockStructureSanitizeResult(UserBlockStructure.Empty, issues)
            : new UserBlockStructureSanitizeResult(
                new UserBlockStructure
                {
                    Root = root,
                    Slots = slots,
                    AllowTransparentParts = structure.AllowTransparentParts,
                },
                issues);
    }

    private sealed class SanitizeState(
        List<UserBlockStructureIssue> issues,
        IReadOnlyList<string> customSlots,
        bool allowTransparent,
        bool allowUndeclaredSlots)
    {
        public List<UserBlockStructureIssue> Issues { get; } = issues;

        public IReadOnlyList<string> CustomSlots { get; } = customSlots;

        public bool AllowTransparent { get; } = allowTransparent;

        public bool AllowUndeclaredSlots { get; } = allowUndeclaredSlots;

        public HashSet<string> Slots { get; } = new(StringComparer.Ordinal);

        public int Count { get; set; }
    }

    private static UserBlockPart? SanitizePart(UserBlockPart part, int depth, SanitizeState state)
    {
        if (depth > MaxDepth)
        {
            state.Issues.Add(new UserBlockStructureIssue(
                "USER_ELEMENTS_STRUCTURE_TOO_DEEP",
                $"结构嵌套超过 {MaxDepth} 层，已丢弃更深处的部件。"));
            return null;
        }

        if (state.Count >= MaxParts)
        {
            state.Issues.Add(new UserBlockStructureIssue(
                "USER_ELEMENTS_STRUCTURE_TOO_MANY",
                $"结构部件数超过 {MaxParts}，已丢弃超出的部件。"));
            return null;
        }

        // 片段引用是装载期占位符：不校验标签/策略/槽位，交由组合校验统一判环、缺引用与部件碰撞。
        if (part.Include is not null)
        {
            state.Count++;
            return part;
        }

        // 安全策略先于标签解析：受控标签（a/img/input）只有在匹配策略下才被标签白名单放行。
        var policy = part.Policy;
        if (!string.IsNullOrWhiteSpace(policy))
        {
            if (!TryNormalizePolicy(policy, out var normalizedPolicy))
            {
                state.Issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_POLICY_UNKNOWN",
                    $"结构部件安全策略 '{policy}' 不在允许的枚举内，已丢弃该策略。"));
                policy = null;
            }
            else
            {
                policy = normalizedPolicy;
            }
        }
        else
        {
            policy = null;
        }

        if (IsForbiddenTag(part.Tag))
        {
            state.Issues.Add(new UserBlockStructureIssue(
                "USER_ELEMENTS_STRUCTURE_POLICY_TAG_FORBIDDEN",
                $"结构标签 '{part.Tag}' 被安全策略禁止，已丢弃该部件及其子部件。"));
            return null;
        }

        var transparent = string.IsNullOrWhiteSpace(part.Tag) && state.AllowTransparent;
        string? tag = null;
        if (!transparent)
        {
            if (!TryNormalizeTag(part.Tag, policy, out var normalizedTag))
            {
                state.Issues.Add(new UserBlockStructureIssue(
                    IsControlledTag(part.Tag)
                        ? "USER_ELEMENTS_STRUCTURE_POLICY_TAG_MISMATCH"
                        : "USER_ELEMENTS_STRUCTURE_TAG_INVALID",
                    IsControlledTag(part.Tag)
                        ? $"受控标签 '{part.Tag}' 缺少匹配的安全策略，已丢弃该部件及其子部件。"
                        : $"结构标签 '{part.Tag}' 不在白名单内，已丢弃该部件及其子部件。"));
                return null;
            }

            tag = normalizedTag;
        }

        if (tag is not null && policy is not null && !PolicyAllowsTag(policy, tag))
        {
            state.Issues.Add(new UserBlockStructureIssue(
                "USER_ELEMENTS_STRUCTURE_POLICY_TAG_MISMATCH",
                $"安全策略 '{policy}' 与标签 '{tag}' 不匹配，已丢弃该策略（标签仍按通用部件处理）。"));
            policy = null;
        }

        if (!TryNormalizePart(part.Part, state.CustomSlots, state.AllowUndeclaredSlots, out var slot))
        {
            // 格式合法的未登记槽名与“格式非法”分开报码：前者是声明缺失，后者是拼写/字符面不合法。
            var undeclared = TryNormalizeSlotName(part.Part, out _);
            state.Issues.Add(new UserBlockStructureIssue(
                undeclared
                    ? "USER_ELEMENTS_STRUCTURE_SLOT_UNDECLARED"
                    : "USER_ELEMENTS_STRUCTURE_SLOT_INVALID",
                undeclared
                    ? $"结构槽位 '{part.Part}' 未在定义级 slots 中声明，已丢弃该部件及其子部件。"
                    : $"结构槽位 '{part.Part}' 未知，已丢弃该部件及其子部件。"));
            return null;
        }

        if (slot != WrapperPart && !state.Slots.Add(slot))
        {
            state.Issues.Add(new UserBlockStructureIssue(
                "USER_ELEMENTS_STRUCTURE_SLOT_DUPLICATE",
                $"结构槽位 '{slot}' 重复声明，已保留首次出现的部件并丢弃重复项。"));
            return null;
        }

        state.Count++;

        var rejected = new List<string>();
        var sanitizedClass = SanitizeClass(part.Class, rejected);
        if (rejected.Count > 0)
        {
            state.Issues.Add(new UserBlockStructureIssue(
                "USER_ELEMENTS_STRUCTURE_CLASS_INVALID",
                $"类名 '{string.Join(' ', rejected)}' 含非法字符，已丢弃该 token。"));
        }

        var rejectedStyle = new List<string>();
        var sanitizedStyle = UserBlockStyleRules.Normalize(part.Style, rejectedStyle);
        if (rejectedStyle.Count > 0)
        {
            state.Issues.Add(new UserBlockStructureIssue(
                "USER_ELEMENTS_STRUCTURE_STYLE_INVALID",
                $"布局声明 '{string.Join('；', rejectedStyle)}' 不在白名单内，已丢弃该声明。"));
        }

        var when = part.When;
        if (!string.IsNullOrWhiteSpace(when))
        {
            var normalizedWhen = NormalizeWhen(when);
            if (normalizedWhen is null)
            {
                state.Issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_WHEN_TEMPLATE_INVALID",
                    $"结构部件 '{slot}' 的条件 '{when}' 非法，已丢弃该条件（部件仍按无条件处理）。"));
            }

            when = normalizedWhen;
        }
        else
        {
            when = null;
        }

        // 源数据条件：非法值丢弃（部件仍按无条件发射）；与字段条件并存时丢弃源数据条件，
        // 因为一个部件只有一个条件槽位，叠加会变成隐式 AND。
        var whenSource = part.WhenSource;
        if (!string.IsNullOrWhiteSpace(whenSource))
        {
            if (!TryNormalizeWhenSource(whenSource, out var normalizedWhenSource))
            {
                state.Issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_WHEN_SOURCE_UNKNOWN",
                    $"结构部件 '{slot}' 的源数据条件 '{whenSource}' 不在允许的枚举内，已丢弃该条件（部件仍按无条件处理）。"));
                whenSource = null;
            }
            else if (when is not null)
            {
                state.Issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_WHEN_SOURCE_CONFLICT",
                    $"结构部件 '{slot}' 同时声明了字段条件与源数据条件，已丢弃源数据条件（只保留一个条件槽位）。"));
                whenSource = null;
            }
            else
            {
                whenSource = normalizedWhenSource;
            }
        }
        else
        {
            whenSource = null;
        }

        // 重复集合非法时丢弃重复声明；上限非法时回落到缺省上限（仍有界）。
        // 保存路径另由 ValidateRepeatFields 整条阻断，读取路径保留可渲染的最小安全结构。
        var repeat = part.Repeat;
        var repeatMax = part.RepeatMax;
        if (!string.IsNullOrWhiteSpace(repeat))
        {
            if (!TryNormalizeRepeat(repeat, out var normalizedRepeat))
            {
                state.Issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_REPEAT_COLLECTION_UNKNOWN",
                    $"结构部件 '{slot}' 的重复集合 '{repeat}' 不在允许的派生集合内，已丢弃该重复声明。"));
                repeat = null;
                repeatMax = DefaultRepeatMax;
            }
            else
            {
                repeat = normalizedRepeat;
                if (!IsValidRepeatMax(repeatMax))
                {
                    state.Issues.Add(new UserBlockStructureIssue(
                        "USER_ELEMENTS_STRUCTURE_REPEAT_MAX_INVALID",
                        $"结构部件 '{slot}' 的重复上限 {repeatMax} 越界，已回落到 {DefaultRepeatMax}。"));
                    repeatMax = DefaultRepeatMax;
                }
            }
        }
        else
        {
            repeat = null;
            repeatMax = DefaultRepeatMax;
        }

        // 生成器名必须在固定注册表内；名字非法即丢弃生成器与参数，
        // 参数非法只丢参数（生成器本身仍可用，保持最小安全结构）。
        var generator = part.Generator;
        var generatorParams = part.GeneratorParams;
        if (!string.IsNullOrWhiteSpace(generator))
        {
            if (!TryNormalizeGenerator(generator, out var normalizedGenerator))
            {
                state.Issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_GENERATOR_UNKNOWN",
                    $"结构部件 '{slot}' 的生成器 '{generator}' 不在允许的注册表内，已丢弃该生成器声明。"));
                generator = null;
                generatorParams = null;
            }
            else
            {
                generator = normalizedGenerator;
                if (!TryNormalizeGeneratorParams(
                        generator,
                        generatorParams,
                        out var normalizedParams,
                        out var errorCode))
                {
                    state.Issues.Add(new UserBlockStructureIssue(
                        errorCode!,
                        $"结构部件 '{slot}' 的生成器参数 '{generatorParams}' 非法，已丢弃参数。"));
                    generatorParams = null;
                }
                else
                {
                    generatorParams = normalizedParams;
                }
            }
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(generatorParams))
            {
                state.Issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_GENERATOR_PARAMS_WITHOUT_GENERATOR",
                    $"结构部件 '{slot}' 的生成器参数缺少生成器声明，已丢弃。"));
            }

            generator = null;
            generatorParams = null;
        }

        // 引用索引值只能是固定三个派生值，且引用部件必须是叶子（引用值替换内容，不承载子结构）。
        var reference = part.Ref;
        if (!string.IsNullOrWhiteSpace(reference))
        {
            if (!TryNormalizeRef(reference, out var normalizedRef))
            {
                state.Issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_REF_UNKNOWN",
                    $"结构部件 '{slot}' 的引用值 '{reference}' 不在允许的枚举内，已丢弃该引用。"));
                reference = null;
            }
            else if (part.Children.Count > 0)
            {
                state.Issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_REF_REQUIRES_LEAF",
                    $"结构部件 '{slot}' 声明了引用 {normalizedRef} 但仍含子部件，已丢弃该引用。"));
                reference = null;
            }
            else
            {
                reference = normalizedRef;
            }
        }
        else
        {
            reference = null;
        }

        // 原文槽与引用/重复/生成器互斥：它们都在替换同一份内容，叠加只会产生“谁生效”的隐式语义。
        // 原文槽必须是叶子；内容由渲染器转义写入，透传标签只能走 policy。
        var raw = part.Raw;
        if (raw)
        {
            if (reference is not null || repeat is not null || generator is not null)
            {
                state.Issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_RAW_CONFLICT",
                    $"结构部件 '{slot}' 同时声明了原文槽与引用/重复/生成器，已丢弃原文槽（内容源互斥）。"));
                raw = false;
            }
            else if (part.Children.Count > 0)
            {
                state.Issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_RAW_REQUIRES_LEAF",
                    $"结构部件 '{slot}' 声明了原文槽但仍含子部件，已丢弃原文槽（原文替换内容，不承载子结构）。"));
                raw = false;
            }
        }

        // 槽位文本：必须是 {field} 单洞模板，取已声明字段的值并转义写入；
        // 与 raw/ref/repeat/generator 同属内容源，互斥且必须为叶子。
        var text = part.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            text = null;
        }
        else if (!TryParseFieldTemplate(text, out _))
        {
            state.Issues.Add(new UserBlockStructureIssue(
                "USER_ELEMENTS_STRUCTURE_TEXT_TEMPLATE_INVALID",
                $"结构部件 '{slot}' 的槽位文本 '{text}' 不是 '{{field}}' 形式，已丢弃。"));
            text = null;
        }
        else if (raw || reference is not null || repeat is not null || generator is not null)
        {
            state.Issues.Add(new UserBlockStructureIssue(
                "USER_ELEMENTS_STRUCTURE_TEXT_CONFLICT",
                $"结构部件 '{slot}' 同时声明了槽位文本与原文槽/引用/重复/生成器，已丢弃槽位文本（内容源互斥）。"));
            text = null;
        }
        else if (part.Children.Count > 0)
        {
            state.Issues.Add(new UserBlockStructureIssue(
                "USER_ELEMENTS_STRUCTURE_TEXT_REQUIRES_LEAF",
                $"结构部件 '{slot}' 声明了槽位文本但仍含子部件，已丢弃槽位文本（字段值替换内容，不承载子结构）。"));
            text = null;
        }

        // 受控 URL 绑定：只开 a→href、img→src 两个固定组合，值必须是纯洞 {field}。
        // 声明非法时丢弃该绑定（部件本身保留，标签/内容不受影响）；保存路径另由
        // ValidateBindingFields 整条阻断，读取路径保留可渲染的最小安全结构。
        var href = tag is null ? null : SanitizeBound(part, HrefAttribute, part.Href, tag, state.Issues);
        var src = tag is null ? null : SanitizeBound(part, SrcAttribute, part.Src, tag, state.Issues);
        if (src is not null && part.Children.Count > 0)
        {
            state.Issues.Add(new UserBlockStructureIssue(
                "USER_ELEMENTS_STRUCTURE_BIND_REQUIRES_LEAF",
                $"结构部件 '{slot}' 声明了图片地址绑定但仍含子部件，已丢弃该绑定（img 必须是叶子）。"));
            src = null;
        }

        // 命名内容槽/配方：取值必须命中固定注册表，未命中即丢弃该声明（部件本身保留）。
        var content = SanitizeRecipeName(part.Content, "content", "USER_ELEMENTS_STRUCTURE_CONTENT_UNKNOWN",
            TryNormalizeContentWriter, slot, state.Issues);
        var css = SanitizeRecipeName(part.Css, "css", "USER_ELEMENTS_STRUCTURE_CSS_UNKNOWN",
            TryNormalizeCssRecipe, slot, state.Issues);
        var classRecipe = SanitizeRecipeName(part.ClassRecipe, "class-recipe", "USER_ELEMENTS_STRUCTURE_CLASS_RECIPE_UNKNOWN",
            TryNormalizeClassRecipe, slot, state.Issues);
        var tagCondition = SanitizeRecipeName(part.TagCondition, "tag-if", "USER_ELEMENTS_STRUCTURE_TAG_CONDITION_UNKNOWN",
            TryNormalizeTagCondition, slot, state.Issues);
        var role = SanitizeRecipeName(part.Role, "role", "USER_ELEMENTS_STRUCTURE_ROLE_UNKNOWN",
            TryNormalizePartRole, slot, state.Issues);
        var sourceCondition = SanitizeRecipeName(part.SourceCondition, "source-condition",
            "USER_ELEMENTS_STRUCTURE_SOURCE_CONDITION_UNKNOWN", TryNormalizeSourceCondition, slot, state.Issues);
        var childCollection = SanitizeRecipeName(part.ChildCollection, "child-collection",
            "USER_ELEMENTS_STRUCTURE_CHILD_COLLECTION_UNKNOWN", TryNormalizeCollection, slot, state.Issues);
        var emitWhenCollection = SanitizeRecipeName(part.EmitWhenCollection, "emit-when-collection",
            "USER_ELEMENTS_STRUCTURE_EMIT_WHEN_COLLECTION_UNKNOWN", TryNormalizeCollection, slot, state.Issues);
        var emptyCollection = SanitizeRecipeName(part.EmptyCollection, "empty-collection",
            "USER_ELEMENTS_STRUCTURE_EMPTY_COLLECTION_UNKNOWN", TryNormalizeEmptyCollection, slot, state.Issues);

        // 空集合占位只在有成员收集声明时生效，单独出现属于自相矛盾的结构。
        if (emptyCollection is not null && childCollection is null)
        {
            state.Issues.Add(new UserBlockStructureIssue(
                "USER_ELEMENTS_STRUCTURE_EMPTY_COLLECTION_ORPHAN",
                $"结构部件 '{slot}' 声明了空集合占位但没有成员收集，已丢弃该占位。"));
            emptyCollection = null;
        }

        // 命名内容槽与其它内容源互斥：一个部件只能有一个内容源。
        // repeat 只是驱动（每个重复项各写一次），与“写什么内容”正交，故不在此列。
        if (content is not null
            && (raw || reference is not null || generator is not null || text is not null))
        {
            state.Issues.Add(new UserBlockStructureIssue(
                "USER_ELEMENTS_STRUCTURE_CONTENT_CONFLICT",
                $"结构部件 '{slot}' 同时声明了命名内容槽与原文槽/引用/生成器/槽位文本，已丢弃命名内容槽（内容源互斥）。"));
            content = null;
        }

        var attributes = new List<UserBlockPartAttribute>();
        foreach (var binding in part.Attributes)
        {
            if (TryNormalizeAttributeBinding($"{binding.Source}@{binding.Name}", out var normalizedBinding))
            {
                attributes.Add(normalizedBinding);
            }
            else
            {
                state.Issues.Add(new UserBlockStructureIssue(
                    "USER_ELEMENTS_STRUCTURE_ATTRIBUTE_BINDING_INVALID",
                    $"结构部件 '{slot}' 的属性绑定 '{binding.Name}@{binding.Source}' 不在允许的取值器/属性名内，已丢弃。"));
            }
        }

        var children = new List<UserBlockPart>(part.Children.Count);
        foreach (var child in part.Children)
        {
            var sanitized = SanitizePart(child, depth + 1, state);
            if (sanitized is not null)
            {
                children.Add(sanitized);
            }
        }

        return new UserBlockPart
        {
            Part = slot,
            Tag = tag,
            Addressable = part.Addressable,
            When = when,
            WhenSource = whenSource,
            Repeat = repeat,
            RepeatMax = repeatMax,
            Generator = generator,
            GeneratorParams = generatorParams,
            Ref = reference,
            Policy = policy,
            Raw = raw,
            Text = text,
            Href = href,
            Src = src,
            Class = sanitizedClass,
            Style = sanitizedStyle,
            Content = content,
            Css = css,
            ClassRecipe = classRecipe,
            TagCondition = tagCondition,
            Role = role,
            AttributesAfterIdentity = part.AttributesAfterIdentity,
            SourceCondition = sourceCondition,
            ChildCollection = childCollection,
            EmitWhenCollection = emitWhenCollection,
            EmptyCollection = emptyCollection,
            EmitNodeIdentity = part.EmitNodeIdentity,
            SelfClosing = part.SelfClosing,
            SuppressNodeStyle = part.SuppressNodeStyle,
            EmitNodeStyle = part.EmitNodeStyle,
            EmitNone = part.EmitNone,
            Attributes = attributes,
            Children = children,
            // 声明面必须随净化一起带过去：继承合并按“源 XML 是否出现该属性”判断覆盖。
            DeclaredFields = part.DeclaredFields,
        };
    }

    private static string? SanitizeRecipeName(
        string? value,
        string attributeName,
        string errorCode,
        RecipeNormalizer normalize,
        string slot,
        List<UserBlockStructureIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (normalize(value, out var normalized))
        {
            return normalized;
        }

        issues.Add(new UserBlockStructureIssue(
            errorCode,
            $"结构部件 '{slot}' 的命名{attributeName}取值 '{value}' 不在允许的注册表内，已丢弃该声明。"));
        return null;
    }

    private static string? SanitizeBound(
        UserBlockPart part,
        string attributeName,
        string? template,
        string tag,
        List<UserBlockStructureIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return null;
        }

        if (TryNormalizeBoundAttribute(tag, attributeName, template, out var normalized, out var errorCode))
        {
            return normalized;
        }

        issues.Add(new UserBlockStructureIssue(
            errorCode!,
            $"结构部件 '{part.Part}' 的 {attributeName} 绑定 '{template}' 非法，已丢弃该绑定。"));
        return null;
    }

}
