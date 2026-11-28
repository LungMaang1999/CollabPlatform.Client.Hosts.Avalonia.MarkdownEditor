using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Application.Abstractions.Diagnostics;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Application.Abstractions.Rendering;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Application.Rendering.Graph;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Documents;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Graph;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Styling;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Exporting.Html;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Parsing;
using ExportingCssStyleBuilder = CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Exporting.Html.CssStyleBuilder;

namespace CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Rendering.Html;

internal sealed partial class HtmlRenderer
{
    private void AppendStyle(MarkdownNode node, StringBuilder html, string? extraCss = null)
    {
        // 旁路「解样式」的实验态：结构照常，内联样式不参与。
        if (_fragmentOptions.SuppressInlineStyle)
        {
            return;
        }

        var css = BuildNodeInlineCss(node, extraCss);
        if (!string.IsNullOrWhiteSpace(css))
        {
            html.Append(" style=\"").Append(WebUtility.HtmlEncode(css)).Append('"');
        }
    }

    /// <summary>
    /// 按「前者为基底、后者可覆盖」的顺序拼接两段内联 CSS。
    /// 任一为空时返回另一段原文，保证无布局定义的历史输出逐字节不变。
    /// </summary>
    private static string? MergeCss(string? baseCss, string? overrideCss)
    {
        var hasBase = !string.IsNullOrWhiteSpace(baseCss);
        var hasOverride = !string.IsNullOrWhiteSpace(overrideCss);

        return (hasBase, hasOverride) switch
        {
            // 基底声明串不带结尾分号：直接拼空格会把最后一条声明和后续 CSS 糊成一条非法声明。
            (true, true) => baseCss!.TrimEnd().EndsWith(';')
                ? baseCss + " " + overrideCss
                : baseCss + "; " + overrideCss,
            (true, false) => baseCss,
            (false, true) => overrideCss,
            _ => null,
        };
    }

    /// <summary>
    /// 节点当前样式对应的完整内联 CSS（含按块类型追加的变量/单边外边距），
    /// 与全量帧写到该节点 style 属性上的内容逐字一致。无任何声明时返回 null。
    /// </summary>
    public string? BuildNodeInlineCss(MarkdownNode node) =>
        BuildNodeInlineCss(node, BuildNodeExtraInlineCss(node));

    private string? BuildNodeInlineCss(MarkdownNode node, string? extraCss)
    {
        // 只有节点自身显式设了前景色才补 inline color:；类型/继承来的颜色只输出 --node-color。
        var emitInlineColor = !string.IsNullOrWhiteSpace(node.LocalStyle.ForegroundColor);
        var css = _cssStyleBuilder.Build(_styleResolver.Resolve(node), emitInlineColor);
        if (!string.IsNullOrWhiteSpace(extraCss))
        {
            css = string.IsNullOrWhiteSpace(css) ? extraCss.Trim() : css + " " + extraCss.Trim();
        }

        return string.IsNullOrWhiteSpace(css) ? null : css;
    }

    /// <summary>
    /// 各块在基础样式之外追加的内联声明。取值一律来自该类型解析后的模板根：
    /// 局部 CSS 直写通道与全量渲染共用同一份 <see cref="PartTemplate.ExtraCss"/>，
    /// 避免在补丁通道里再维护一份按类型的样式分派。
    /// </summary>
    private string? BuildNodeExtraInlineCss(MarkdownNode node)
    {
        var variant = ResolveTemplateVariant(node);

        ElementTemplate? template = null;
        if (_templateSelectors.TryGetValue(node.Type, out var selector))
        {
            var match = ResolveSelectorMatch(selector.Key, node);
            if (!TryGetSelectedTemplate(node.Type, match, variant, out template)
                && selector.FallbackMatch != match)
            {
                return null;
            }
        }

        template ??= _templates.TryGetValue((node.Type, variant), out var found) ? found : null;
        return template?.Root.ExtraCss?.Invoke(node);
    }

    // 虚线间隙由属性面板写入围栏 info（gap=），渲染为容器级 CSS 变量，
    // 供主轴与短支线的 repeating-linear-gradient 消费。
    private static string? BuildTimelineStyleVars(MarkdownNode node)
    {
        if (GetAttributeStatic(node, "timeline-line") != "dashed")
        {
            return null;
        }

        var gapText = GetAttributeStatic(node, "timeline-gap");
        if (int.TryParse(gapText, out var gap)
            && gap is >= TimelineMarker.MinLineGap and <= TimelineMarker.MaxLineGap)
        {
            return $"--tl-gap:{gap.ToString(CultureInfo.InvariantCulture)}px;";
        }

        return null;
    }

    private static string? GetAttributeStatic(MarkdownNode node, string key) =>
        node.Attributes.TryGetValue(key, out var value) ? value : null;

    // 先按行收集格子：图片格宽度恒按“单行最多图片数”N 等分；
    // 文本格只以 auto 宽度吸收剩余空间（必要时自动折行），绝不挤压图片尺寸。
    private static List<List<string>> CollectMatrixRows(MarkdownNode node) =>
        CollectMatrixRows(node.Text);

    private static List<List<string>> CollectMatrixRows(string? source)
    {
        var lines = (source ?? string.Empty).Replace("\r\n", "\n").Split('\n');

        var rows = new List<List<string>>();
        var currentRow = new List<string>();

        foreach (var raw in lines)
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                if (currentRow.Count > 0)
                {
                    rows.Add(currentRow);
                    currentRow = new List<string>();
                }

                continue;
            }

            // 围栏开/关标记行（'''image、''' 等）不是内容格，必须跳过。
            if (trimmed.StartsWith("'''", StringComparison.Ordinal))
            {
                continue;
            }

            currentRow.AddRange(SplitMatrixCells(trimmed));
        }

        if (currentRow.Count > 0)
        {
            rows.Add(currentRow);
        }

        return rows;
    }

    private static int CountMatrixColumns(List<List<string>> rows)
    {
        var columnCount = 1;
        foreach (var row in rows)
        {
            var imageCount = 0;
            foreach (var cell in row)
            {
                if (IsSafeUrl(cell))
                {
                    imageCount++;
                }
            }

            if (imageCount > columnCount)
            {
                columnCount = imageCount;
            }
        }

        return columnCount;
    }

    // 格间距与对齐经自定义变量/单边外边距注入：--matrix-gap 贯通外层、行与图片格基准，
    // 对齐对替换型容器走 auto 外边距（见 BuildReplacedAlignment）。
    private string BuildMatrixExtraCss(MarkdownNode node, int columnCount)
    {
        var resolved = _styleResolver.Resolve(node);
        var matrixExtra = new StringBuilder("--matrix-cols:").Append(columnCount);
        if (resolved.Gap is > 0)
        {
            matrixExtra.Append("; --matrix-gap:")
                .Append(resolved.Gap.Value.ToString("0.##", CultureInfo.InvariantCulture))
                .Append("px");
        }

        var matrixAlign = BuildReplacedAlignment(resolved.TextAlign, forceBlockDisplay: false);
        if (!string.IsNullOrEmpty(matrixAlign))
        {
            matrixExtra.Append("; ").Append(matrixAlign);
        }

        return matrixExtra.ToString();
    }

    private string? ResolveReplacedAlignmentCss(MarkdownNode node, bool forceBlockDisplay)
    {
        var resolved = _styleResolver.Resolve(node);
        return BuildReplacedAlignment(resolved.TextAlign, forceBlockDisplay);
    }

    /// <summary>
    /// 替换型内容（图片 / Mermaid / 公式块 / 图片矩阵）无法用 text-align 定位，
    /// 改为写水平 auto 外边距；图片默认行内级，必须先 display:block 才生效。
    /// 片段经 extraCss 追加在主样式之后，单边 longhand 仅覆盖左右、保留显式上下外边距。
    /// </summary>
    private static string? BuildReplacedAlignment(string? textAlign, bool forceBlockDisplay)
    {
        if (string.IsNullOrWhiteSpace(textAlign))
            return null;

        var prefix = forceBlockDisplay ? "display:block; " : string.Empty;

        return textAlign.Trim().ToLowerInvariant() switch
        {
            "center" => prefix + "margin-left:auto;margin-right:auto",
            "left" => prefix + "margin-left:0;margin-right:auto",
            "right" => prefix + "margin-left:auto;margin-right:0",
            _ => null
        };
    }

    /// <summary>
    /// 渲染链判定：提示块/自定义引用块默认按 kind 用语义色驱动左边条、图标与标题；
    /// 仅当用户（或样式表）显式定义了边框色时，把同色写入语义变量，让细条、图标、
    /// 标题与用户边框保持同色；只改背景色时语义色仍按 kind 保留。
    /// </summary>
    private string? ResolveSemanticAccentCss(MarkdownNode node, string variableName)
    {
        var style = _styleResolver.Resolve(node);
        if (style is null || string.IsNullOrWhiteSpace(style.BorderColor))
        {
            return null;
        }

        return variableName + ": " + style.BorderColor.Trim() + ";";
    }

    private static void AppendNodeAttributes(MarkdownNode node, StringBuilder html)
    {
        html.Append(" data-node-id=\"").Append(WebUtility.HtmlEncode(node.Id)).Append('"');

        if (node.Range.StartLine > 0)
        {
            html.Append(" data-line-start=\"").Append(node.Range.StartLine).Append('"');
            html.Append(" data-line-end=\"")
                .Append(Math.Max(node.Range.StartLine, node.Range.EndLine)).Append('"');
        }

        if (node.Attributes.ContainsKey(MarkdownAttributes.Unclosed))
        {
            html.Append(" data-block-unclosed=\"1\"");
        }
    }

    private static string? GetAttribute(MarkdownNode node, string name) =>
        node.Attributes.TryGetValue(name, out var val) && !string.IsNullOrWhiteSpace(val) ? val : null;

    /// <summary>
    /// 属性面板写入的自定义图标为 4~6 位十六进制 Unicode 码点；
    /// 校验通过才输出，非法值回退到 kind 默认图标，避免破坏 HTML。
    /// </summary>
    private static string? TryBuildIconGlyph(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var hex = raw.Trim();
        if (hex.Length is < 4 or > 6
            || !int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var codePoint)
            || codePoint is < 0x20 or > 0x10FFFF
            || (codePoint >= 0xD800 && codePoint <= 0xDFFF))
        {
            return null;
        }

        return $"&#x{hex.ToLowerInvariant()};";
    }

    /// <summary>
    /// 图片专用放行规则：在通用 scheme 白名单之外，允许 data:image/ 内联图片。
    /// 内联图片由文档自带字节，不发网络请求，也不具备脚本能力（只作为 &lt;img src&gt; 使用）；
    /// 其他 data: 仍然拒绝，链接（a href）也仍然只走通用白名单。
    /// </summary>
    private static bool IsSafeImageUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;

        var trimmed = url.Trim();
        if (trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
                && !UnsafeUriCharRegex.IsMatch(trimmed);
        }

        return IsSafeUrl(trimmed);
    }

    private static bool IsSafeUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;

        var trimmed = url.Trim();

        if (trimmed.StartsWith("//", StringComparison.Ordinal) || UnsafeUriCharRegex.IsMatch(trimmed))
            return false;

        if (trimmed.StartsWith('#') || trimmed.StartsWith('/') ||
            trimmed.StartsWith("./", StringComparison.Ordinal) || trimmed.StartsWith("../", StringComparison.Ordinal))
        {
            return true;
        }

        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && AllowedUriSchemes.Contains(uri.Scheme);
    }

    private static void AppendEncoded(StringBuilder html, string value) =>
        html.Append(WebUtility.HtmlEncode(value));
}
