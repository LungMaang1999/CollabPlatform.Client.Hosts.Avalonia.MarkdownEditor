using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Application.Abstractions.Diagnostics;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Parsing;
using static CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Persistence.Serialization.UserBlockElementsReader;
using static CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Persistence.Serialization.UserBlockElementsWriter;

namespace CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Persistence.Serialization;

/// <summary>Inline HTML allowlist read/write helpers.</summary>
internal static class InlineHtmlAllowlistSerializer
{
    internal const string InlineHtmlSectionName = "inline-html";
    internal const string BlockHtmlSectionName = "block-html";

    /// <summary>
    /// 读取 <c>&lt;inline-html&gt;</c> 或 <c>&lt;block-html&gt;</c> 声明。整节非法时回落空声明
    /// （等价于翻案前的“全部不保留”），单个标签/属性非法时只丢该条并留诊断，
    /// 不在代码里放一份白名单。<paramref name="sectionName"/> 只决定读哪一节与诊断文案。
    /// </summary>
    internal static InlineHtmlDefinition? ReadHtmlAllowlist(
        XElement element,
        string definitionId,
        List<DiagnosticMessage> diagnostics,
        string sectionName)
    {
        var section = element.Elements().FirstOrDefault(child =>
            string.Equals(child.Name.LocalName, sectionName, StringComparison.Ordinal));
        if (section is null)
        {
            return null;
        }

        InlineHtmlDefinition Invalid(string detail)
        {
            diagnostics.Add(Diagnostic(
                DiagnosticSeverity.Error,
                "INLINE_HTML_DEFINITION_INVALID",
                $"定义 '{definitionId}' 的 {sectionName} 声明无效：{detail}。该节已丢弃，行为回落到“全部不保留”。"));
            return InlineHtmlDefinition.Empty;
        }

        var unknownAttribute = section.Attribute("unknown-attribute")?.Value?.Trim();
        if (unknownAttribute is not null
            && !string.Equals(unknownAttribute, "drop", StringComparison.OrdinalIgnoreCase))
        {
            return Invalid($"unknown-attribute='{unknownAttribute}' 只能取 drop");
        }

        var defaultDisposition = InlineHtmlDisposition.Unwrap;
        var dispositionText = section.Attribute("default-disposition")?.Value?.Trim();
        if (dispositionText is not null && !TryParseDisposition(dispositionText, out defaultDisposition))
        {
            return Invalid($"default-disposition='{dispositionText}' 不是 allow/unwrap/strip");
        }

        var maxDepth = ReadInt(section, "max-depth", InlineHtmlDefinition.DefaultMaxDepth);
        var maxAttributes = ReadInt(section, "max-attributes", InlineHtmlDefinition.DefaultMaxAttributes);
        var maxAttributeLength = ReadInt(section, "max-attribute-length", InlineHtmlDefinition.DefaultMaxAttributeLength);
        var maxTagNameLength = ReadInt(section, "max-tag-name-length", InlineHtmlDefinition.DefaultMaxTagNameLength);

        if (maxDepth is < 1 or > 32)
        {
            return Invalid($"max-depth={maxDepth} 越界（1~32）");
        }

        if (maxAttributes is < 1 or > 32)
        {
            return Invalid($"max-attributes={maxAttributes} 越界（1~32）");
        }

        if (maxAttributeLength is < 1 or > 4096)
        {
            return Invalid($"max-attribute-length={maxAttributeLength} 越界（1~4096）");
        }

        if (maxTagNameLength is < 1 or > 32)
        {
            return Invalid($"max-tag-name-length={maxTagNameLength} 越界（1~32）");
        }

        var tags = new List<InlineHtmlTagDefinition>();
        foreach (var tagElement in section.Elements())
        {
            if (!string.Equals(tagElement.Name.LocalName, "tag", StringComparison.Ordinal))
            {
                continue;
            }

            var tagName = tagElement.Attribute("name")?.Value?.Trim();
            if (!InlineHtmlRules.IsValidTagName(tagName, maxTagNameLength))
            {
                diagnostics.Add(Diagnostic(
                    DiagnosticSeverity.Error,
                    "INLINE_HTML_DEFINITION_INVALID",
                    $"定义 '{definitionId}' 的 {sectionName} 标签名 '{tagName}' 非法（字母开头，仅字母/数字/连字符，最长 {maxTagNameLength}），该条已忽略。"));
                continue;
            }

            // 标签自身缺省是“放行”；default-disposition 管的是“未声明的标签”。
            var tagDisposition = InlineHtmlDisposition.Allow;
            var tagDispositionText = tagElement.Attribute("disposition")?.Value?.Trim();
            if (tagDispositionText is not null && !TryParseDisposition(tagDispositionText, out tagDisposition))
            {
                diagnostics.Add(Diagnostic(
                    DiagnosticSeverity.Error,
                    "INLINE_HTML_DEFINITION_INVALID",
                    $"定义 '{definitionId}' 的 {sectionName} 标签 '{tagName}' 的 disposition='{tagDispositionText}' 非法，该条已忽略。"));
                continue;
            }

            // 机制地板：script/iframe/svg 这类标签声明成 allow 也只是“看起来放行”，
            // 解析期仍会被强制 strip。这里在装载期就把话说清楚：报错且该条不装载。
            // 声明成 strip/unwrap 是合法用法（显式收窄），不受此限。
            if (tagDisposition == InlineHtmlDisposition.Allow
                && InlineHtmlRules.IsForbiddenTag(tagName!))
            {
                diagnostics.Add(Diagnostic(
                    DiagnosticSeverity.Error,
                    "INLINE_HTML_DEFINITION_INVALID",
                    $"定义 '{definitionId}' 的 {sectionName} 标签 '{tagName}' 被机制地板永久禁止放行，该条不装载。"));
                continue;
            }

            var isVoid = string.Equals(
                tagElement.Attribute("void")?.Value?.Trim(),
                "true",
                StringComparison.OrdinalIgnoreCase);

            // style 不走属性声明，只能由标签开关放行；开关值只认 true/false。
            var styleLayout = false;
            var styleLayoutText = tagElement.Attribute("style-layout")?.Value?.Trim();
            if (styleLayoutText is not null)
            {
                if (string.Equals(styleLayoutText, "true", StringComparison.OrdinalIgnoreCase))
                {
                    styleLayout = true;
                }
                else if (!string.Equals(styleLayoutText, "false", StringComparison.OrdinalIgnoreCase))
                {
                    diagnostics.Add(Diagnostic(
                        DiagnosticSeverity.Error,
                        "INLINE_HTML_DEFINITION_INVALID",
                        $"定义 '{definitionId}' 的 {sectionName} 标签 '{tagName}' 的 style-layout='{styleLayoutText}' 非法（只认 true/false），该条已忽略。"));
                    continue;
                }
            }

            var attributes = new List<InlineHtmlAttributeDefinition>();
            foreach (var attributeElement in tagElement.Elements())
            {
                if (!string.Equals(attributeElement.Name.LocalName, "attribute", StringComparison.Ordinal))
                {
                    continue;
                }

                var attributeName = attributeElement.Attribute("name")?.Value?.Trim()?.ToLowerInvariant();
                if (!InlineHtmlRules.IsValidAttributeName(attributeName))
                {
                    diagnostics.Add(Diagnostic(
                        DiagnosticSeverity.Error,
                        "INLINE_HTML_DEFINITION_INVALID",
                        $"定义 '{definitionId}' 的 {sectionName} 标签 '{tagName}' 的属性名 '{attributeName}' 非法，该条已忽略。"));
                    continue;
                }

                // style 不走属性声明：只能由标签上的 style-layout 开关放行，
                // 且值必须过布局子集校验；声明成实例属性一律不装载。
                if (InlineHtmlRules.IsStyleAttribute(attributeName))
                {
                    diagnostics.Add(Diagnostic(
                        DiagnosticSeverity.Error,
                        "INLINE_HTML_DEFINITION_INVALID",
                        $"定义 '{definitionId}' 的 {sectionName} 标签 '{tagName}' 把 style 声明成实例属性；style 只能通过标签的 style-layout 开关放行，该条已忽略。"));
                    continue;
                }

                // 机制地板：危险属性（on*/class/id/data-* 等）即使声明了也不收。
                if (InlineHtmlRules.IsForbiddenAttribute(attributeName!))
                {
                    diagnostics.Add(Diagnostic(
                        DiagnosticSeverity.Error,
                        "INLINE_HTML_DEFINITION_INVALID",
                        $"定义 '{definitionId}' 的 {sectionName} 标签 '{tagName}' 声明了机制地板禁止的属性 '{attributeName}'，该条已忽略。"));
                    continue;
                }

                // 机制层常量通道：值由定义给出，不接受实例值。
                var valueSource = attributeElement.Attribute("value-source")?.Value?.Trim()?.ToLowerInvariant()
                    ?? InlineHtmlAttributeDefinition.InstanceValueSource;
                if (!string.Equals(valueSource, InlineHtmlAttributeDefinition.InstanceValueSource, StringComparison.Ordinal)
                    && !string.Equals(valueSource, InlineHtmlAttributeDefinition.ConstantValueSource, StringComparison.Ordinal))
                {
                    diagnostics.Add(Diagnostic(
                        DiagnosticSeverity.Error,
                        "INLINE_HTML_DEFINITION_INVALID",
                        $"定义 '{definitionId}' 的 {sectionName} 属性 '{attributeName}' 的 value-source='{valueSource}' 非法（instance/constant），该条已忽略。"));
                    continue;
                }

                if (string.Equals(valueSource, InlineHtmlAttributeDefinition.ConstantValueSource, StringComparison.Ordinal))
                {
                    var constant = attributeElement.Attribute("constant")?.Value?.Trim();
                    if (!InlineHtmlRules.IsSafeConstantValue(constant)
                        || constant!.Length > maxAttributeLength)
                    {
                        diagnostics.Add(Diagnostic(
                            DiagnosticSeverity.Error,
                            "INLINE_HTML_DEFINITION_INVALID",
                            $"定义 '{definitionId}' 的 {sectionName} 属性 '{attributeName}' 的 constant 值缺失、过长或含不安全字符，该条已忽略。"));
                        continue;
                    }

                    var when = attributeElement.Attribute("when")?.Value?.Trim()?.ToLowerInvariant();
                    if (when is not null
                        && !string.Equals(when, InlineHtmlAttributeDefinition.AbsoluteHttpCondition, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Diagnostic(
                            DiagnosticSeverity.Error,
                            "INLINE_HTML_DEFINITION_INVALID",
                            $"定义 '{definitionId}' 的 {sectionName} 属性 '{attributeName}' 的 when='{when}' 非法（只认 absolute-http），该条已忽略。"));
                        continue;
                    }

                    attributes.Add(new InlineHtmlAttributeDefinition
                    {
                        Name = attributeName!,
                        Constant = constant,
                        ConstantWhen = when,
                    });
                    continue;
                }

                // target / rel 只能走常量通道：作者写实例值一律拒绝。
                if (InlineHtmlRules.IsMechanismConstantAttribute(attributeName))
                {
                    diagnostics.Add(Diagnostic(
                        DiagnosticSeverity.Error,
                        "INLINE_HTML_DEFINITION_INVALID",
                        $"定义 '{definitionId}' 的 {sectionName} 属性 '{attributeName}' 只能以 value-source=\"constant\" 声明，作者不可写实例值，该条已忽略。"));
                    continue;
                }

                var kind = attributeElement.Attribute("kind")?.Value?.Trim()?.ToLowerInvariant()
                    ?? InlineHtmlAttributeDefinition.TextKind;
                if (!string.Equals(kind, InlineHtmlAttributeDefinition.TextKind, StringComparison.Ordinal)
                    && !string.Equals(kind, InlineHtmlAttributeDefinition.UrlKind, StringComparison.Ordinal)
                    && !string.Equals(kind, InlineHtmlAttributeDefinition.IntegerKind, StringComparison.Ordinal))
                {
                    diagnostics.Add(Diagnostic(
                        DiagnosticSeverity.Error,
                        "INLINE_HTML_DEFINITION_INVALID",
                        $"定义 '{definitionId}' 的 {sectionName} 属性 '{attributeName}' 的 kind='{kind}' 非法（text/url/integer），该条已忽略。"));
                    continue;
                }

                var min = ReadInt(attributeElement, "min", InlineHtmlAttributeDefinition.DefaultIntegerMin);
                var max = ReadInt(attributeElement, "max", InlineHtmlAttributeDefinition.DefaultIntegerMax);
                var isInteger = string.Equals(kind, InlineHtmlAttributeDefinition.IntegerKind, StringComparison.Ordinal);
                if (isInteger && (min < 0 || max <= min || max > 1_000_000))
                {
                    diagnostics.Add(Diagnostic(
                        DiagnosticSeverity.Error,
                        "INLINE_HTML_DEFINITION_INVALID",
                        $"定义 '{definitionId}' 的 {sectionName} 属性 '{attributeName}' 的 min/max 越界（0≤min<max≤1000000），该条已忽略。"));
                    continue;
                }

                var protocols = new List<string>();
                var protocolsText = attributeElement.Attribute("protocols")?.Value;
                if (!string.IsNullOrWhiteSpace(protocolsText))
                {
                    foreach (var part in protocolsText.Split(','))
                    {
                        var protocol = part.Trim().ToLowerInvariant();
                        if (protocol.Length == 0)
                        {
                            continue;
                        }

                        if (!InlineHtmlRules.IsValidProtocolName(protocol))
                        {
                            diagnostics.Add(Diagnostic(
                                DiagnosticSeverity.Error,
                                "INLINE_HTML_DEFINITION_INVALID",
                                $"定义 '{definitionId}' 的 {sectionName} 属性 '{attributeName}' 的协议 '{protocol}' 非法，该条已忽略。"));
                            protocol = string.Empty;
                            continue;
                        }

                        // 机制地板：javascript/data/vbscript 等永远不可放行。
                        if (InlineHtmlRules.IsForbiddenProtocol(protocol))
                        {
                            diagnostics.Add(Diagnostic(
                                DiagnosticSeverity.Error,
                                "INLINE_HTML_DEFINITION_INVALID",
                                $"定义 '{definitionId}' 的 {sectionName} 属性 '{attributeName}' 声明了机制地板禁止的协议 '{protocol}'，该条已剔除。"));
                            protocol = string.Empty;
                            continue;
                        }

                        if (!protocols.Contains(protocol, StringComparer.Ordinal))
                        {
                            protocols.Add(protocol);
                        }
                    }
                }

                attributes.Add(new InlineHtmlAttributeDefinition
                {
                    Name = attributeName!,
                    Kind = kind,
                    Protocols = protocols,
                    MaxLength = ReadInt(attributeElement, "max-length", 0),
                    Min = min,
                    Max = max,
                });
            }

            tags.Add(new InlineHtmlTagDefinition
            {
                Name = tagName!.ToLowerInvariant(),
                Disposition = tagDisposition,
                IsVoid = isVoid,
                StyleLayout = styleLayout,
                Attributes = attributes,
            });
        }

        return new InlineHtmlDefinition
        {
            DefaultDisposition = defaultDisposition,
            MaxDepth = maxDepth,
            MaxAttributes = maxAttributes,
            MaxAttributeLength = maxAttributeLength,
            MaxTagNameLength = maxTagNameLength,
            Tags = tags,
        };
    }

    internal static bool TryParseDisposition(string text, out InlineHtmlDisposition disposition)
    {
        switch (text.Trim().ToLowerInvariant())
        {
            case "allow":
                disposition = InlineHtmlDisposition.Allow;
                return true;
            case "unwrap":
                disposition = InlineHtmlDisposition.Unwrap;
                return true;
            case "strip":
                disposition = InlineHtmlDisposition.Strip;
                return true;
            default:
                disposition = InlineHtmlDisposition.Unwrap;
                return false;
        }
    }

    /// <summary>
    /// 写回 <c>&lt;inline-html&gt;</c> / <c>&lt;block-html&gt;</c>：缺省值不落字节，
    /// 保证 save→load→save 稳定。
    /// </summary>
    internal static void WriteHtmlAllowlist(
        XmlWriter writer,
        InlineHtmlDefinition? definition,
        string sectionName)
    {
        if (definition is null)
        {
            return;
        }

        writer.WriteStartElement(sectionName);

        if (definition.DefaultDisposition != InlineHtmlDisposition.Unwrap)
        {
            writer.WriteAttributeString(
                "default-disposition",
                definition.DefaultDisposition == InlineHtmlDisposition.Allow ? "allow" : "strip");
        }

        WriteIntIfNotDefault(writer, "max-depth", definition.MaxDepth, InlineHtmlDefinition.DefaultMaxDepth);
        WriteIntIfNotDefault(writer, "max-attributes", definition.MaxAttributes, InlineHtmlDefinition.DefaultMaxAttributes);
        WriteIntIfNotDefault(
            writer,
            "max-attribute-length",
            definition.MaxAttributeLength,
            InlineHtmlDefinition.DefaultMaxAttributeLength);
        WriteIntIfNotDefault(
            writer,
            "max-tag-name-length",
            definition.MaxTagNameLength,
            InlineHtmlDefinition.DefaultMaxTagNameLength);

        foreach (var tag in definition.Tags)
        {
            writer.WriteStartElement("tag");
            writer.WriteAttributeString("name", tag.Name);

            if (tag.Disposition != InlineHtmlDisposition.Allow)
            {
                writer.WriteAttributeString(
                    "disposition",
                    tag.Disposition == InlineHtmlDisposition.Unwrap ? "unwrap" : "strip");
            }

            if (tag.IsVoid)
            {
                writer.WriteAttributeString("void", "true");
            }

            if (tag.StyleLayout)
            {
                writer.WriteAttributeString("style-layout", "true");
            }

            foreach (var attribute in tag.Attributes)
            {
                writer.WriteStartElement("attribute");
                writer.WriteAttributeString("name", attribute.Name);

                if (attribute.IsConstant)
                {
                    writer.WriteAttributeString("value-source", InlineHtmlAttributeDefinition.ConstantValueSource);
                    writer.WriteAttributeString("constant", attribute.Constant!);

                    if (attribute.ConstantWhen is not null)
                    {
                        writer.WriteAttributeString("when", attribute.ConstantWhen);
                    }

                    writer.WriteEndElement();
                    continue;
                }

                if (!string.Equals(attribute.Kind, InlineHtmlAttributeDefinition.TextKind, StringComparison.Ordinal))
                {
                    writer.WriteAttributeString("kind", attribute.Kind);
                }

                if (attribute.Protocols.Count > 0)
                {
                    writer.WriteAttributeString("protocols", string.Join(",", attribute.Protocols));
                }

                if (attribute.MaxLength > 0)
                {
                    writer.WriteAttributeString(
                        "max-length",
                        attribute.MaxLength.ToString(CultureInfo.InvariantCulture));
                }

                if (attribute.IsInteger)
                {
                    WriteIntIfNotDefault(
                        writer,
                        "min",
                        attribute.Min,
                        InlineHtmlAttributeDefinition.DefaultIntegerMin);
                    WriteIntIfNotDefault(
                        writer,
                        "max",
                        attribute.Max,
                        InlineHtmlAttributeDefinition.DefaultIntegerMax);
                }

                writer.WriteEndElement();
            }

            writer.WriteEndElement();
        }

        writer.WriteEndElement();
    }

    internal static void WriteIntIfNotDefault(XmlWriter writer, string name, int value, int defaultValue)
    {
        if (value != defaultValue)
        {
            writer.WriteAttributeString(name, value.ToString(CultureInfo.InvariantCulture));
        }
    }
}
