using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Application.Abstractions.Diagnostics;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Parsing;
using static CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Persistence.Serialization.InlineHtmlAllowlistSerializer;
using static CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Persistence.Serialization.UserBlockElementsReader;

namespace CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Persistence.Serialization;

/// <summary>Deterministic XML writer for user block element definitions.</summary>
internal static class UserBlockElementsWriter
{
    internal static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// 把定义集合序列化成确定性的 XML 文本。
    /// 组合单元（属性组 / 结构片段）按 Id 排序写在元素之后；没有单元时不写任何节点，
    /// 因此历史定义文件的字节表示保持不变。
    /// </summary>
    internal static string Serialize(
        IEnumerable<UserBlockDefinition>? definitions,
        UserBlockComposition? composition = null)
    {
        var ordered = definitions?.ToList() ?? [];
        ordered.Sort((left, right) => string.CompareOrdinal(left.Id, right.Id));

        var settings = new XmlWriterSettings
        {
            Indent = true,
            IndentChars = "  ",
            NewLineChars = "\n",
            NewLineHandling = NewLineHandling.Replace,
            Encoding = Utf8NoBom,
            OmitXmlDeclaration = false
        };

        using var stream = new MemoryStream();
        using (var writer = XmlWriter.Create(stream, settings))
        {
            writer.WriteStartDocument();
            writer.WriteStartElement("elements");
            writer.WriteAttributeString("version", UserBlockElementsSerializer.CurrentVersion.ToString(CultureInfo.InvariantCulture));

            foreach (var definition in ordered)
            {
                WriteDefinition(writer, definition);
            }

            WriteComposition(writer, composition);

            writer.WriteEndElement();
            writer.WriteEndDocument();
        }

        return Utf8NoBom.GetString(stream.ToArray());
    }

    internal static void WriteDefinition(XmlWriter writer, UserBlockDefinition definition)
    {
        writer.WriteStartElement("element");
        writer.WriteAttributeString("id", definition.Id);
        // extends 固定在 id 之后、name 之前：位置稳定，save→load→save 不漂移。
        if (definition.Extends is not null)
        {
            writer.WriteAttributeString("extends", definition.Extends);
        }

        writer.WriteAttributeString("name", definition.Name);
        // 别名只在声明时写，历史定义文件的字节表示保持不变。
        if (definition.Aliases.Count > 0)
        {
            writer.WriteAttributeString("keywords", string.Join(",", definition.Aliases));
        }

        // 内置类型重写定义没有围栏形态：写 applies-to 即可，围栏字段一律省略。
        if (definition.AppliesTo is not null)
        {
            writer.WriteAttributeString("applies-to", definition.AppliesTo);

            // 只在显式声明时写：缺省语义（参与渲染、无结构键、无选择器）不落字节。
            if (definition.RenderEnabled is { } renderEnabled)
            {
                writer.WriteAttributeString("render", renderEnabled ? "true" : "false");
            }

            if (definition.StructureKey is not null)
            {
                writer.WriteAttributeString("structure-key", definition.StructureKey);
            }

            if (definition.Selector is not null)
            {
                writer.WriteAttributeString("selector", definition.Selector);
            }

            if (definition.Variant is not null)
            {
                writer.WriteAttributeString("variant", definition.Variant);
            }

            if (definition.ItemMarker is not null)
            {
                writer.WriteAttributeString("item-marker", definition.ItemMarker);
            }

            // 首词分派声明与被打开的块类型成对出现：缺围栏字符或关键字则不成立。
            if (definition.Opens is not null)
            {
                writer.WriteAttributeString("opens", definition.Opens);

                // 继承定义没写围栏字符时不落字节：父定义的围栏字符要在重载后继续生效。
                if (definition.Extends is null
                    || IsDeclared(definition, "fence-char")
                    || IsDeclared(definition, "fence-chars")
                    || definition.FenceChars.Count > 1)
                {
                    WriteFenceCharacters(writer, definition);
                }
            }
        }
        else if (definition.FenceChars.Count > 1
                 || (definition.FenceChars.Count == 1 && IsDeclared(definition, "fence-chars")))
        {
            // 多字符定义写 fence-chars（逗号分隔）；显式声明 fence-chars 时即使单字符也原样写回，
            // 否则重载后 fence-chars="@" 会退化成 fence-char，覆盖被静默改写。
            writer.WriteAttributeString("fence-chars", string.Join(",", definition.FenceChars));
        }
        else if (!IsDeclared(definition, "fence-char") && definition.Extends is not null)
        {
            // 继承定义没写 fence-char：写出来会变成“显式覆盖父值”，破坏 save→load→save 的继承语义。
        }
        else
        {
            writer.WriteAttributeString("fence-char", definition.FenceChar.ToString());
        }

        if (definition.AppliesTo is null)
        {
            // 同上：继承定义没写的围栏长度/优先级不落字节，否则缺省值会在往返后变成显式覆盖。
            if (definition.Extends is null || IsDeclared(definition, "fence-length"))
            {
                writer.WriteAttributeString("fence-length", definition.FenceLength.ToString(CultureInfo.InvariantCulture));
            }

            if (definition.Extends is null || IsDeclared(definition, "priority"))
            {
                writer.WriteAttributeString("priority", definition.Priority.ToString(CultureInfo.InvariantCulture));
            }
        }

        // 属性组引用按声明顺序写在属性声明之前：读回时顺序不变，save→load→save 稳定。
        foreach (var groupId in definition.AttributeGroups)
        {
            writer.WriteStartElement("uses");
            writer.WriteAttributeString("ref", groupId);
            writer.WriteEndElement();
        }

        WriteAttributes(writer, definition.Attributes);

        if (!definition.Content.AllowsAnyBlock || !definition.Content.AllowsAnyInline)
        {
            writer.WriteStartElement("content");
            foreach (var block in definition.Content.AllowedBlocks.OrderBy(value => (int)value))
            {
                writer.WriteStartElement("block");
                writer.WriteAttributeString("type", block.ToString());
                writer.WriteEndElement();
            }

            foreach (var inline in definition.Content.AllowedInlines.OrderBy(value => (int)value))
            {
                writer.WriteStartElement("inline");
                writer.WriteAttributeString("type", inline.ToString());
                writer.WriteEndElement();
            }

            writer.WriteEndElement();
        }

        WriteStructure(writer, definition.Structure, allowUndeclaredSlots: definition.Extends is not null);

        WriteHtmlAllowlist(writer, definition.InlineHtml, InlineHtmlSectionName);
        WriteHtmlAllowlist(writer, definition.BlockHtml, BlockHtmlSectionName);

        writer.WriteEndElement();
    }

    /// <summary>围栏字符的规范写法：多字符用 <c>fence-chars</c>，单字符用 <c>fence-char</c>。</summary>
    internal static void WriteFenceCharacters(XmlWriter writer, UserBlockDefinition definition)
    {
        if (definition.FenceChars.Count > 1)
        {
            writer.WriteAttributeString("fence-chars", string.Join(",", definition.FenceChars));
        }
        else
        {
            writer.WriteAttributeString("fence-char", definition.FenceChar.ToString());
        }
    }

    /// <summary>写一组属性声明（元素自有与属性组共用同一段字节口径）。</summary>
    internal static void WriteAttributes(XmlWriter writer, IReadOnlyList<UserBlockAttributeDeclaration> attributes)
    {
        if (attributes.Count == 0)
        {
            return;
        }

        writer.WriteStartElement("attributes");
        foreach (var attribute in attributes.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            writer.WriteStartElement("attribute");
            writer.WriteAttributeString("key", attribute.Key);
            writer.WriteAttributeString("kind", attribute.Kind.ToString());
            if (attribute.DefaultValue is not null)
            {
                writer.WriteAttributeString("default", attribute.DefaultValue);
            }

            writer.WriteAttributeString("required", attribute.Required ? "true" : "false");

            // 允许值按声明顺序书写；无允许值时 XmlWriter 仍输出自闭合标签，
            // 既有定义文件的字节表示保持不变。
            foreach (var allowedValue in attribute.AllowedValues)
            {
                writer.WriteStartElement("allowed");
                writer.WriteAttributeString("value", allowedValue);
                writer.WriteEndElement();
            }

            writer.WriteEndElement();
        }

        writer.WriteEndElement();
    }

    /// <summary>写组合单元：属性组在前、结构片段在后，各自按 Id 排序；空组合不写节点。</summary>
    internal static void WriteComposition(XmlWriter writer, UserBlockComposition? composition)
    {
        if (composition is null || composition.IsEmpty)
        {
            return;
        }

        foreach (var group in composition.AttributeGroups.OrderBy(item => item.Id, StringComparer.Ordinal))
        {
            writer.WriteStartElement("attribute-group");
            writer.WriteAttributeString("id", group.Id);
            WriteAttributes(writer, group.Attributes);
            writer.WriteEndElement();
        }

        foreach (var fragment in composition.Fragments.OrderBy(item => item.Id, StringComparer.Ordinal))
        {
            writer.WriteStartElement("fragment");
            writer.WriteAttributeString("id", fragment.Id);
            if (fragment.Root is not null)
            {
                WritePart(writer, fragment.Root);
            }

            writer.WriteEndElement();
        }
    }

    /// <summary>
    /// 写结构声明。未声明结构时不输出任何节点——历史定义文件的字节表示保持不变。
    /// 部件事先净化并按声明顺序输出，保证同一份定义永远产出同一串字节。
    /// </summary>
    internal static void WriteStructure(
        XmlWriter writer,
        UserBlockStructure structure,
        bool allowUndeclaredSlots = false)
    {
        // 继承定义的自定义槽位可能只声明在父定义里，净化面不能比读取时更窄，否则部件会被写丢。
        var sanitized = UserBlockStructureRules.Sanitize(structure, allowUndeclaredSlots).Structure;
        if (sanitized.Root is null)
        {
            return;
        }

        writer.WriteStartElement("structure");

        // 自定义槽位只在声明时写，且保持声明顺序；历史定义没有该属性，字节不变。
        if (sanitized.Slots.Count > 0)
        {
            writer.WriteAttributeString("slots", string.Join(',', sanitized.Slots));
        }

        WritePart(writer, sanitized.Root);
        writer.WriteEndElement();
    }

    internal static void WritePart(XmlWriter writer, UserBlockPart part)
    {
        // 片段引用按来源形态写回：save→load→save 不会把展开后的部件树写进去。
        if (part.Include is not null)
        {
            writer.WriteStartElement("include");
            writer.WriteAttributeString("ref", part.Include);
            writer.WriteEndElement();
            return;
        }

        // 继承语义是“子没写才沿用父”，所以源 XML 里显式声明过的字段即使等于缺省值也必须写回，
        // 否则重载后会退化成“没写”→ 静默继承父值，显式覆盖丢失。
        // DeclaredFields 为 null（代码内手工构造）时保持最小字节输出，历史行为不变。
        var declared = part.DeclaredFields;
        bool Explicit(string field) => declared is not null && declared.Contains(field);

        writer.WriteStartElement("part");
        writer.WriteAttributeString("slot", part.Part);

        // 透明部件（仅内置重写定义）不写 tag：读到缺省 tag 时按同一 flag 还原。
        if (part.Tag is not null)
        {
            writer.WriteAttributeString("tag", part.Tag);
        }
        else if (Explicit("tag"))
        {
            // tag="" 是“透明部件”的真实取值，显式声明过就必须写出来。
            writer.WriteAttributeString("tag", string.Empty);
        }

        if (part.Class is not null)
        {
            writer.WriteAttributeString("class", part.Class);
        }

        if (part.Style is not null)
        {
            writer.WriteAttributeString("style", part.Style);
        }

        // 只在显式关闭时写：v1 定义的字节表示与历史文件保持不变。
        if (!part.Addressable)
        {
            writer.WriteAttributeString("addressable", "false");
        }
        else if (Explicit("addressable"))
        {
            writer.WriteAttributeString("addressable", "true");
        }

        // 无条件时不写：历史定义的字节表示保持不变。
        if (part.When is not null)
        {
            writer.WriteAttributeString("when", part.When);
        }

        // 源数据条件只在声明时写：历史定义字节不变。
        if (part.WhenSource is not null)
        {
            writer.WriteAttributeString("when-source", part.WhenSource);
        }

        // 重复与上限只在声明了重复时写；上限等于缺省值时不写，保持最小字节表示。
        if (part.Repeat is not null)
        {
            writer.WriteAttributeString("repeat", part.Repeat);
            if (part.RepeatMax != UserBlockStructureRules.DefaultRepeatMax || Explicit("repeat-max"))
            {
                writer.WriteAttributeString(
                    "repeat-max",
                    part.RepeatMax.ToString(CultureInfo.InvariantCulture));
            }
        }

        // 生成器与参数：只在声明了生成器时写；参数已按注册表规范化、按键排序。
        if (part.Generator is not null)
        {
            writer.WriteAttributeString("generator", part.Generator);
            if (part.GeneratorParams is not null)
            {
                writer.WriteAttributeString("generator-params", part.GeneratorParams);
            }
        }

        // 引用索引与安全策略：只在声明时写，历史定义字节不变。
        if (part.Ref is not null)
        {
            writer.WriteAttributeString("ref", part.Ref);
        }

        if (part.Policy is not null)
        {
            writer.WriteAttributeString("policy", part.Policy);
        }

        // 原文槽与槽位文本：只在显式声明时写，历史定义字节不变。
        if (part.Raw)
        {
            writer.WriteAttributeString("raw", "true");
        }
        else if (Explicit("raw"))
        {
            writer.WriteAttributeString("raw", "false");
        }

        if (part.Text is not null)
        {
            writer.WriteAttributeString("text", part.Text);
        }

        // 受控 URL 绑定只在声明时写：历史定义字节不变。
        if (part.Href is not null)
        {
            writer.WriteAttributeString(UserBlockStructureRules.HrefAttribute, part.Href);
        }

        if (part.Src is not null)
        {
            writer.WriteAttributeString(UserBlockStructureRules.SrcAttribute, part.Src);
        }

        // schema v3 原语：只在声明时写，历史定义字节不变。
        if (part.Content is not null)
        {
            writer.WriteAttributeString("content", part.Content);
        }

        if (part.Css is not null)
        {
            writer.WriteAttributeString("css", part.Css);
        }

        if (part.ClassRecipe is not null)
        {
            writer.WriteAttributeString("class-recipe", part.ClassRecipe);
        }

        if (part.TagCondition is not null)
        {
            writer.WriteAttributeString("tag-if", part.TagCondition);
        }

        if (part.Role is not null)
        {
            writer.WriteAttributeString("role", part.Role);
        }

        if (part.AttributesAfterIdentity)
        {
            writer.WriteAttributeString("attrs-after-identity", "true");
        }
        else if (Explicit("attrs-after-identity"))
        {
            writer.WriteAttributeString("attrs-after-identity", "false");
        }

        if (part.SourceCondition is not null)
        {
            writer.WriteAttributeString("source-condition", part.SourceCondition);
        }

        if (part.ChildCollection is not null)
        {
            writer.WriteAttributeString("child-collection", part.ChildCollection);
        }

        if (part.EmitWhenCollection is not null)
        {
            writer.WriteAttributeString("emit-when-collection", part.EmitWhenCollection);
        }

        if (part.EmptyCollection is not null)
        {
            writer.WriteAttributeString("empty-collection", part.EmptyCollection);
        }

        if (!part.EmitNodeIdentity)
        {
            writer.WriteAttributeString("no-identity", "true");
        }
        else if (Explicit("no-identity"))
        {
            writer.WriteAttributeString("no-identity", "false");
        }

        if (part.SelfClosing)
        {
            writer.WriteAttributeString("self-closing", "true");
        }
        else if (Explicit("self-closing"))
        {
            writer.WriteAttributeString("self-closing", "false");
        }

        if (part.SuppressNodeStyle)
        {
            writer.WriteAttributeString("suppress-style", "true");
        }
        else if (Explicit("suppress-style"))
        {
            writer.WriteAttributeString("suppress-style", "false");
        }

        if (part.EmitNodeStyle)
        {
            writer.WriteAttributeString("emit-node-style", "true");
        }
        else if (Explicit("emit-node-style"))
        {
            writer.WriteAttributeString("emit-node-style", "false");
        }

        if (part.EmitNone)
        {
            writer.WriteAttributeString("emit", "none");
        }
        else if (Explicit("emit"))
        {
            // 读取端 emit/emit="none" 都认；显式声明过就写回，避免重载后退回父值。
            writer.WriteAttributeString("emit", "emit");
        }

        if (part.Attributes.Count > 0)
        {
            writer.WriteAttributeString(
                "attr",
                string.Join(' ', part.Attributes.Select(item => $"{item.Source}@{item.Name}")));
        }

        foreach (var child in part.Children)
        {
            WritePart(writer, child);
        }

        writer.WriteEndElement();
    }

}
