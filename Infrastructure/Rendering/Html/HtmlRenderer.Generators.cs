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
    /// <summary>
    /// <c>color-chip</c> 生成器：输出色块 + 等宽大写色值 + 可选名称。
    /// 色值已在解析阶段限定为十六进制并转大写，这里不做任何二次解释，避免把任意字符串写进样式。
    /// </summary>
    private static void WriteColorChipGenerator(PartGeneratorContext context)
    {
        if (context.Phase == PartGeneratorPhase.Attributes)
        {
            return;
        }

        var value = GetAttribute(context.Node, "color-value") ?? string.Empty;
        var name = GetAttribute(context.Node, "color-name");

        context.Html.Append("<span class=\"md-color-swatch\" style=\"background:")
            .Append(value)
            .Append("\"></span>");
        context.Html.Append("<code class=\"md-color-value\">").Append(value).Append("</code>");

        if (!string.IsNullOrEmpty(name))
        {
            context.Html.Append("<span class=\"md-color-name\">")
                .Append(WebUtility.HtmlEncode(name))
                .Append("</span>");
        }
    }

    /// <summary>
    /// <c>color-block</c> 生成器：一行一色、空行分行，按行渲染为色卡矩阵。
    /// 非法行不丢弃内容，原样作为普通文本单元格输出并给出一条警告诊断。
    /// </summary>
    private static void WriteColorBlockGenerator(PartGeneratorContext context)
    {
        if (context.Phase == PartGeneratorPhase.Attributes)
        {
            return;
        }

        var rows = new List<List<(string? Value, string Name, string Raw)>>();
        var current = new List<(string? Value, string Name, string Raw)>();

        foreach (var rawLine in (context.Source ?? string.Empty).Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                if (current.Count > 0)
                {
                    rows.Add(current);
                    current = new List<(string? Value, string Name, string Raw)>();
                }

                continue;
            }

            if (ColorValueParser.TryParseEntry(line, out var value, out var name))
            {
                current.Add((value, name, line));
            }
            else
            {
                current.Add((null, string.Empty, line));
                context.Diagnostics.Add(new DiagnosticMessage
                {
                    Severity = DiagnosticSeverity.Warning,
                    Code = "COLOR_VALUE_INVALID",
                    Message = "颜色声明里有一行不是合法色值，已按原文输出：" + line,
                });
            }
        }

        if (current.Count > 0)
        {
            rows.Add(current);
        }

        context.Html.Append("<div class=\"md-color-rows\">");
        foreach (var row in rows)
        {
            context.Html.Append("<div class=\"md-color-row\">");
            foreach (var (value, name, raw) in row)
            {
                if (value is null)
                {
                    context.Html.Append("<span class=\"md-color-cell md-color-cell-raw\"><code>")
                        .Append(WebUtility.HtmlEncode(raw))
                        .Append("</code></span>");
                    continue;
                }

                context.Html.Append("<span class=\"md-color-cell\"><span class=\"md-color-swatch\" style=\"background:")
                    .Append(value)
                    .Append("\"></span><code class=\"md-color-value\">")
                    .Append(value)
                    .Append("</code>");

                if (!string.IsNullOrEmpty(name))
                {
                    context.Html.Append("<span class=\"md-color-name\">")
                        .Append(WebUtility.HtmlEncode(name))
                        .Append("</span>");
                }

                context.Html.Append("</span>");
            }

            context.Html.Append("</div>");
        }

        context.Html.Append("</div>");
    }

    /// <summary>公式生成器：原文进 <c>data-tex</c>，正文是原文（转义由生成器负责）。</summary>
    private static void WriteMathGenerator(PartGeneratorContext context)
    {
        var formula = context.Source ?? string.Empty;

        if (context.Phase == PartGeneratorPhase.Attributes)
        {
            context.AppendAttribute("data-tex", formula);
            return;
        }

        context.Html.Append(WebUtility.HtmlEncode(formula));
    }

    /// <summary>
    /// <c>code-highlight</c> 生成器：源文本取块体，语言是封闭枚举（<c>lang</c> 必填），
    /// 输出只含受控 token 标签且文本统一转义。语言缺失/非法时直接给固定诊断码，
    /// 绝不退化成“无高亮的纯文本”并当作成功。
    /// </summary>
    private static void WriteCodeHighlightGenerator(PartGeneratorContext context)
    {
        var language = context.Parameter("lang");
        if (string.IsNullOrEmpty(language) || !UserBlockStructureRules.IsCodeHighlightLanguage(language))
        {
            if (context.Phase == PartGeneratorPhase.Attributes)
            {
                return;
            }

            context.Diagnostics.Add(new DiagnosticMessage
            {
                Severity = DiagnosticSeverity.Error,
                Code = "ELEMENT_GENERATOR_LANG_INVALID",
                Message = "code-highlight 必须声明封闭枚举内的 lang；本次不输出内容。",
            });
            return;
        }

        var lineNumbers = string.Equals(
            context.Parameter("linenums"),
            "on",
            StringComparison.OrdinalIgnoreCase);

        if (context.Phase == PartGeneratorPhase.Attributes)
        {
            context.AppendAttribute("data-lang", language);
            if (lineNumbers)
            {
                context.AppendAttribute("data-linenums", "on");
            }

            return;
        }

        var source = context.Source;
        if (string.IsNullOrEmpty(source))
        {
            return;
        }

        CodeHighlighter.Write(source, language, lineNumbers, context.Html);
    }

    /// <summary>
    /// KaTeX 注入的 .katex 元素自带 font-family/text-align，容器直接属性无法继承穿透；
    /// 用户设置改写为 --math-* 变量由预览 CSS 消费，未设置时回退 KaTeX 默认。
    /// </summary>
    private string? BuildMathStyleVars(MarkdownNode node)
    {
        var resolved = _styleResolver.Resolve(node);
        StringBuilder? vars = null;

        var align = resolved.TextAlign?.Trim().ToLowerInvariant();
        if (align is "left" or "right" or "center")
        {
            vars = new StringBuilder();
            vars.Append("--math-align: ").Append(align).Append(';');
        }

        // KaTeX 暗色主题规则（html[data-theme="dark"] .katex）特异性高于
        // 普通 .katex 取色规则，会顶掉继承下来的 --node-color；显式色
        // 改写为 --math-color 由 .math-block 专属规则消费。
        var color = resolved.ForegroundColor?.Trim();
        // 与 PreviewCssStyleBuilder 的基线剥离保持一致：生效值等于文档默认
        // 文字色（#333333 等）时只是默认基线而非用户显式设置，不输出变量，
        // 否则暗色主题下公式被默认深灰锁死（灰底灰字）。
        var defaultColor = _defaultStyle?.ForegroundColor?.Trim();
        if (!string.IsNullOrWhiteSpace(color) && !SameHexColor(color, defaultColor))
        {
            vars ??= new StringBuilder();
            vars.Append("--math-color: ").Append(color).Append(';');
        }

        var fontFamily = resolved.FontFamily?.Trim();
        // 与 PreviewCssStyleBuilder 的基线剥离保持一致：生效值等于文档默认
        // 字体（Arial 等）时视为用户未显式设置，不输出变量，交由 KaTeX 默认。
        var defaultFontFamily = _defaultStyle?.FontFamily?.Trim();
        if (!string.IsNullOrWhiteSpace(fontFamily)
            && !string.Equals(fontFamily, defaultFontFamily, StringComparison.OrdinalIgnoreCase))
        {
            vars ??= new StringBuilder();
            vars.Append("--math-font-family: ")
                .Append(fontFamily)
                .Append(';');
        }

        return vars?.ToString();
    }

    // 颜色字面量等价比较：#abc 展开为 #aabbcc，与 PreviewCssStyleBuilder
    // 的归一化规则一致。任一为空视为不等。
    private static bool SameHexColor(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
        {
            return false;
        }

        return string.Equals(NormalizeHexColor(a), NormalizeHexColor(b), StringComparison.Ordinal);
    }

    private static string NormalizeHexColor(string color)
    {
        var c = color.Trim().ToLowerInvariant();
        if (c.Length == 4 && c[0] == '#')
        {
            c = "#" + c[1] + c[1] + c[2] + c[2] + c[3] + c[3];
        }

        return c;
    }

    /// <summary>Mermaid 生成器：源文本进 <c>data-diagram</c>，正文是源文本。</summary>
    private static void WriteMermaidGenerator(PartGeneratorContext context)
    {
        var source = (context.Source ?? string.Empty).TrimEnd('\r', '\n');

        if (context.Phase == PartGeneratorPhase.Attributes)
        {
            context.AppendAttribute("data-diagram", source);
            return;
        }

        context.Html.Append(WebUtility.HtmlEncode(source));
    }

    /// <summary>图片矩阵生成器：按行/格产出内容；外层容器与状态类由描述负责。</summary>
    private static void WriteImageMatrixGenerator(PartGeneratorContext context)
    {
        if (context.Phase == PartGeneratorPhase.Attributes)
        {
            return;
        }

        var rows = CollectMatrixRows(context.Source ?? string.Empty);
        foreach (var row in rows)
        {
            context.Html.Append("<div class=\"image-matrix-row\">");
            foreach (var cell in row)
            {
                AppendMatrixCell(context.Html, cell);
            }

            context.Html.Append("</div>");
        }
    }

    /// <summary>
    /// 锚点矩阵生成器：从整篇文档收集标题，按 depth 截断，输出「序号 + 标题」的整格链接。
    /// 与目录同源：slug 与同名标题规则由 <see cref="Domain.Syntax.HeadingAnchorResolver"/> 统一写入。
    /// </summary>
    private static void WriteAnchorMatrixGenerator(PartGeneratorContext context)
    {
        if (context.Phase == PartGeneratorPhase.Attributes)
        {
            return;
        }

        var depth = ParseIntAttribute(
            context.Node,
            AnchorMatrixSyntax.DepthAttribute,
            AnchorMatrixSyntax.DefaultDepth);
        depth = Math.Clamp(depth, AnchorMatrixSyntax.MinDepth, AnchorMatrixSyntax.MaxDepth);

        var root = context.Node;
        while (root.Parent is not null)
        {
            root = root.Parent;
        }

        var headings = new List<MarkdownNode>();
        CollectAnchorMatrixHeadings(root, depth, headings);
        if (headings.Count == 0)
        {
            context.Html.Append("<div class=\"md-anchor-matrix-empty\">当前文档还没有标题</div>");
            return;
        }

        var index = 0;
        var html = context.Html;
        foreach (var heading in headings)
        {
            var slug = GetAttribute(heading, "slug");
            if (string.IsNullOrEmpty(slug))
            {
                continue;
            }

            index++;
            html.Append("<a class=\"md-anchor-matrix-cell\" href=\"#");
            AppendEncoded(html, slug);
            html.Append("\"><span class=\"md-anchor-matrix-index\">")
                .Append(index)
                .Append("</span><span class=\"md-anchor-matrix-title\">");
            AppendEncoded(html, (heading.Text ?? string.Empty).Trim());
            html.Append("</span></a>");
        }
    }

    private static void CollectAnchorMatrixHeadings(
        MarkdownNode node,
        int depth,
        List<MarkdownNode> result)
    {
        foreach (var child in node.Children)
        {
            if (child.Type == NodeType.Heading && (child.Level ?? 1) <= depth)
            {
                result.Add(child);
            }

            CollectAnchorMatrixHeadings(child, depth, result);
        }
    }

    private static string BuildAnchorMatrixVars(MarkdownNode node)
    {
        var cols = ParseIntAttribute(node, AnchorMatrixSyntax.ColsAttribute, AnchorMatrixSyntax.DefaultCols);
        cols = Math.Clamp(cols, AnchorMatrixSyntax.MinCols, AnchorMatrixSyntax.MaxCols);
        return "--md-anchor-matrix-cols: " + cols + ";";
    }

    private static int ParseIntAttribute(MarkdownNode node, string key, int fallback) =>
        int.TryParse(GetAttribute(node, key), out var value) ? value : fallback;

    /// <summary>二维码生成器：完整内容进 <c>data-tip</c>，正文是 SVG/占位/错误块。</summary>
    private static void WriteQrCodeGenerator(PartGeneratorContext context)
    {
        // 块体文本即二维码承载内容（链接 / 任意文本）。
        var content = (context.Source ?? string.Empty).Trim();

        if (context.Phase == PartGeneratorPhase.Attributes)
        {
            // 完整内容进 data-tip 由预览 CSS 画主题化气泡（原生 title 样式系统级不可控）。
            if (content.Length > 0)
            {
                context.AppendAttribute("data-tip", content);
            }

            return;
        }

        var html = context.Html;
        if (content.Length == 0)
        {
            html.Append("<div class=\"qrcode-placeholder\">")
                .Append("<span class=\"qrcode-placeholder-icon\" aria-hidden=\"true\">&#9638;</span>")
                .Append("<span>在围栏内输入二维码内容（链接或文本）</span>")
                .Append("</div>");
            return;
        }

        try
        {
            // 定义声明的封闭参数优先；未声明参数的内置描述仍读节点属性。
            var eccValue = context.Parameter("ecc")
                           ?? (context.Node.Attributes.TryGetValue("qr-ecc", out var eccAttr) ? eccAttr : null);
            var borderValue = context.Parameter("border")
                              ?? (context.Node.Attributes.TryGetValue("qr-border", out var borderAttr) ? borderAttr : null);

            var ecc = ResolveQrEcc(eccValue);
            var border = ResolveQrBorder(borderValue);

            // 必须关闭 ECC 提升（boostEcl）：默认会把等级向上提升，
            // 短内容选 L/M/Q 最终都被提升到 Q。关闭后严格按所选等级编码。
            var qr = Net.Codecrete.QrCodeGenerator.QrCode.EncodeTextAdvanced(
                content,
                ecc,
                boostEcl: false,
                minVersion: 1,
                maxVersion: 40,
                eci: Net.Codecrete.QrCodeGenerator.ECI.Automatic,
                encoding: null,
                kanjiStrategy: Net.Codecrete.QrCodeGenerator.KanjiStrategy.Automatic,
                encodingInfo: null);

            var svg = qr.ToSvgString(border, "currentColor", "transparent");

            // 去掉 ToSvgString 自带的 <?xml?> 声明与 <!DOCTYPE>，
            // 只保留 <svg>…</svg> 以便内联嵌入。
            var svgStart = svg.IndexOf("<svg", StringComparison.Ordinal);
            if (svgStart > 0)
                svg = svg.Substring(svgStart);

            html.Append("<div class=\"qrcode-svg\">")
                .Append(svg)
                .Append("</div>")
                // 显示文本由 CSS 两行截断，超长链接不会在卡片下堆成高文字块。
                .Append("<figcaption>")
                .Append(WebUtility.HtmlEncode(content))
                .Append("</figcaption>");
        }
        catch (Net.Codecrete.QrCodeGenerator.DataTooLongException)
        {
            html.Append("<div class=\"qrcode-error\" role=\"alert\">")
                .Append("内容过长，无法生成二维码，请缩短内容")
                .Append("</div>");
        }
    }

    private static Net.Codecrete.QrCodeGenerator.QrCode.Ecc ResolveQrEcc(string? value) =>
        value switch
        {
            "L" => Net.Codecrete.QrCodeGenerator.QrCode.Ecc.Low,
            "Q" => Net.Codecrete.QrCodeGenerator.QrCode.Ecc.Quartile,
            "H" => Net.Codecrete.QrCodeGenerator.QrCode.Ecc.High,
            _ => Net.Codecrete.QrCodeGenerator.QrCode.Ecc.Medium
        };

    private static int ResolveQrBorder(string? value) =>
        int.TryParse(value, out var modules) && modules is >= 0 and <= 10
            ? modules
            : 2;

    /// <summary>
    /// 拆分图片矩阵一行中的格子。以空白分隔，但双引号内的空格不参与分隔，
    /// 因此 <c>T:"山居 秋暝"</c> 这样的含空格文本可作为单个文本格。
    /// 引号本身不作为内容保留。
    /// </summary>
    private static List<string> SplitMatrixCells(string line)
    {
        var cells = new List<string>();
        var builder = new StringBuilder();
        var inCell = false;
        var inQuote = false;

        foreach (var ch in line)
        {
            if (inQuote)
            {
                if (ch == '"')
                {
                    inQuote = false;
                }
                else
                {
                    builder.Append(ch);
                }

                continue;
            }

            if (ch == '"')
            {
                inQuote = true;
                inCell = true;
                continue;
            }

            if (ch == ' ' || ch == '\t')
            {
                if (inCell)
                {
                    cells.Add(builder.ToString());
                    builder.Clear();
                    inCell = false;
                }

                continue;
            }

            builder.Append(ch);
            inCell = true;
        }

        // 引号未闭合时也保留已读取的内容。
        if (inCell)
        {
            cells.Add(builder.ToString());
        }

        return cells;
    }

    /// <summary>
    /// 输出图片矩阵中的一个格子：
    /// 显式 <c>T:文字</c>（含空文本占位）或普通纯文本渲染为文本格，
    /// 安全 URL 渲染为图片格；合法但 scheme 不被允许的 URI（如 javascript:）直接忽略。
    /// </summary>
    private static void AppendMatrixCell(
        StringBuilder html,
        string token)
    {
        string? text;

        if (token.StartsWith("T:", StringComparison.OrdinalIgnoreCase))
        {
            // 显式文本标记，冒号后即文本内容（引号已在拆分阶段去除）。
            text = token.Substring(2);
        }
        else if (IsSafeUrl(token))
        {
            html.Append("<figure class=\"image-matrix-cell image-matrix-cell-image\"><img src=\"")
                .Append(WebUtility.HtmlEncode(token))
                .Append("\" loading=\"lazy\" alt=\"\" /></figure>");
            return;
        }
        else if (Uri.TryCreate(token, UriKind.Absolute, out _))
        {
            // 形如绝对 URI 但 scheme 不在允许名单（javascript:/data:/vbscript: 等），
            // 既不作为图片也不作为文本，直接丢弃，防止危险内容注入。
            return;
        }
        else
        {
            // 非 URI 的普通文字，兼容为文本格。
            text = token;
        }

        var isEmpty = string.IsNullOrWhiteSpace(text);

        html.Append(
            "<figure class=\"image-matrix-cell image-matrix-text\"><div class=\"image-matrix-text-inner");

        if (isEmpty)
        {
            html.Append(" image-matrix-text-empty");
        }

        html.Append("\">");

        // 零宽空格保证空文本格仍占据与图片一致的 4:3 盒高度，不塌陷。
        html.Append(
            isEmpty
                ? "&#8203;"
                : WebUtility.HtmlEncode(text));

        html.Append("</div></figure>");
    }

    // 雷达图系列配色（循环使用）。
    /// <summary>
    /// 渲染雷达图：解析围栏内表格，生成内联 SVG（同心网格 + 轴线 + 系列多边形 + 可选数值标签），
    /// 标题与底部图例用 HTML 承载以便文本排版。数据非法时显示占位提示。
    /// </summary>
    /// <summary>雷达图生成器：解析围栏内表格并生成图表内容；外层 figure 由描述负责。</summary>
    private static void WriteRadarGenerator(PartGeneratorContext context)
    {
        if (context.Phase == PartGeneratorPhase.Attributes)
        {
            return;
        }

        var node = context.Node;
        var html = context.Html;

        var title = GetAttribute(node, "radar-title") ?? string.Empty;
        var showLabels = context.Parameter("labels") == "show"
                         || (context.Parameter("labels") is null
                             && GetAttribute(node, "radar-labels") == "show");
        var showLegend = context.Parameter("legend") != "hide"
                         && (context.Parameter("legend") == "show"
                             || GetAttribute(node, "radar-legend") != "hide");
        var fillOpacity = RadarMarker.DefaultFillOpacity;
        if (int.TryParse(context.Parameter("fill") ?? GetAttribute(node, "radar-fill"),
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var fill)
            && fill is >= RadarMarker.MinFillOpacity and <= RadarMarker.MaxFillOpacity)
        {
            fillOpacity = fill;
        }

        var table = RadarMarker.ParseTable(context.Source ?? string.Empty);

        if (table is null || table.Axes.Count < 3)
        {
            html.Append("<div class=\"md-radar-placeholder\">")
                .Append("<span class=\"md-radar-placeholder-icon\" aria-hidden=\"true\">◎</span>")
                .Append("<span>用表格定义雷达图：首行系列名，首列轴名，单元格填数值</span>")
                .Append("</div>");
            return;
        }

        var seriesCount = table.SeriesNames.Count;
        var axisCount = table.Axes.Count;

        // 量程：定义参数或显式 max 优先，否则取数据最大值向上取整到"好看"的数。
        double maxScale;
        var scaleParam = context.Parameter("scale");
        var scaleAttr = GetAttribute(node, "radar-scale");
        if (double.TryParse(scaleParam,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var paramMax)
            && paramMax > 0)
        {
            maxScale = paramMax;
        }
        else if (!string.IsNullOrWhiteSpace(scaleAttr)
            && scaleAttr.StartsWith("max:", StringComparison.Ordinal)
            && scaleAttr.Length > 4
            && double.TryParse(scaleAttr.Substring(4), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var explicitMax)
            && explicitMax > 0)
        {
            maxScale = explicitMax;
        }
        else
        {
            var dataMax = 0.0;
            foreach (var axis in table.Axes)
                foreach (var v in axis.Values)
                    if (v > dataMax) dataMax = v;
            maxScale = NiceRadarMax(dataMax);
        }

        // SVG 坐标系：根据 size 选项选择 viewBox/圆心/半径，四周留标签空间。
        var sizeAttr = GetAttribute(node, "radar-size");
        var size = string.IsNullOrWhiteSpace(sizeAttr) ? RadarMarker.SizeMedium : sizeAttr.Trim();
        var (viewBox, cx, cy, r) = RadarMarker.SizeGeometry(size);
        const int gridLevels = 5;

        html.Append("<div class=\"md-radar-chart\">")
            .Append("<svg class=\"md-radar-svg\" width=\"")
            .Append(viewBox.ToString(CultureInfo.InvariantCulture))
            .Append("\" height=\"")
            .Append(viewBox.ToString(CultureInfo.InvariantCulture))
            .Append("\" viewBox=\"0 0 ")
            .Append(viewBox.ToString(CultureInfo.InvariantCulture)).Append(' ')
            .Append(viewBox.ToString(CultureInfo.InvariantCulture))
            .Append("\" role=\"img\"");

        if (title.Length > 0)
            html.Append(" aria-label=\"").Append(WebUtility.HtmlEncode(title)).Append('"');

        html.Append(">");

        // 同心网格多边形（从外到内，外层先画避免遮挡）。
        for (var level = gridLevels; level >= 1; level--)
        {
            var frac = (double)level / gridLevels;
            html.Append("<polygon class=\"md-radar-grid\" points=\"");
            for (var i = 0; i < axisCount; i++)
            {
                var (px, py) = RadarPoint(cx, cy, r * frac, i, axisCount);
                html.Append(px.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
                    .Append(',')
                    .Append(py.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
                    .Append(' ');
            }
            html.Append("\" />");
        }

        // 轴线（中心到各顶点）。
        for (var i = 0; i < axisCount; i++)
        {
            var (px, py) = RadarPoint(cx, cy, r, i, axisCount);
            html.Append("<line class=\"md-radar-axis\" x1=\"")
                .Append(cx.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
                .Append("\" y1=\"")
                .Append(cy.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
                .Append("\" x2=\"")
                .Append(px.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
                .Append("\" y2=\"")
                .Append(py.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
                .Append("\" />");
        }

        // 轴标签（顶点外侧）。
        for (var i = 0; i < axisCount; i++)
        {
            var (px, py) = RadarPoint(cx, cy, r + 18, i, axisCount);
            var anchor = RadarLabelAnchor(i, axisCount);
            html.Append("<text class=\"md-radar-label\" x=\"")
                .Append(px.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
                .Append("\" y=\"")
                .Append(py.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
                .Append("\" text-anchor=\"").Append(anchor).Append("\">")
                .Append(WebUtility.HtmlEncode(table.Axes[i].Label))
                .Append("</text>");
        }

        // 系列多边形。
        for (var s = 0; s < seriesCount; s++)
        {
            var color = RadarSeriesColors[s % RadarSeriesColors.Length];
            html.Append("<polygon class=\"md-radar-series\" fill=\"").Append(color)
                .Append("\" fill-opacity=\"").Append((fillOpacity / 100.0).ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
                .Append("\" stroke=\"").Append(color).Append("\" points=\"");
            for (var i = 0; i < axisCount; i++)
            {
                var v = table.Axes[i].Values[s];
                var frac = maxScale > 0 ? Math.Clamp(v / maxScale, 0, 1) : 0;
                var (px, py) = RadarPoint(cx, cy, r * frac, i, axisCount);
                html.Append(px.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
                    .Append(',')
                    .Append(py.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
                    .Append(' ');
            }
            html.Append("\" />");
        }

        // 数据点与可选数值标签。
        for (var s = 0; s < seriesCount; s++)
        {
            var color = RadarSeriesColors[s % RadarSeriesColors.Length];
            for (var i = 0; i < axisCount; i++)
            {
                var v = table.Axes[i].Values[s];
                var frac = maxScale > 0 ? Math.Clamp(v / maxScale, 0, 1) : 0;
                var (px, py) = RadarPoint(cx, cy, r * frac, i, axisCount);
                html.Append("<circle class=\"md-radar-dot\" cx=\"")
                    .Append(px.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
                    .Append("\" cy=\"")
                    .Append(py.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
                    .Append("\" r=\"3\" fill=\"").Append(color).Append("\" />");

                if (showLabels)
                {
                    // 数值标签：放在数据点沿径向外移的位置，同轴线不同系列按系列索引
                    // 递增偏移量（8 + s*5），沿径向均匀错开避免重叠。数字用系列颜色，
                    // 与对应多边形同色，用户通过颜色即可识别归属。
                    var offset = 8 + s * 5;
                    var (lx, ly) = RadarPoint(cx, cy, r * frac + offset, i, axisCount);
                    var anchor = RadarLabelAnchor(i, axisCount);
                    html.Append("<text class=\"md-radar-value\" fill=\"").Append(color)
                        .Append("\" x=\"")
                        .Append(lx.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
                        .Append("\" y=\"")
                        .Append(ly.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
                        .Append("\" text-anchor=\"").Append(anchor).Append("\">")
                        .Append(v.ToString("G", System.Globalization.CultureInfo.InvariantCulture))
                        .Append("</text>");
                }
            }
        }

        html.Append("</svg></div>");

        if (title.Length > 0)
        {
            html.Append("<figcaption class=\"md-radar-title\">")
                .Append(WebUtility.HtmlEncode(title))
                .Append("</figcaption>");
        }

        if (showLegend && seriesCount > 0)
        {
            html.Append("<div class=\"md-radar-legend\">");
            for (var s = 0; s < seriesCount; s++)
            {
                var color = RadarSeriesColors[s % RadarSeriesColors.Length];
                html.Append("<span class=\"md-radar-legend-item\">")
                    .Append("<span class=\"md-radar-legend-swatch\" style=\"background:").Append(color).Append("\"></span>")
                    .Append("<span class=\"md-radar-legend-name\">")
                    .Append(WebUtility.HtmlEncode(table.SeriesNames[s]))
                    .Append("</span></span>");
            }
            html.Append("</div>");
        }
    }

    // 第 i 个轴（0-based，共 n 个）在半径 rad 处的坐标；起始于正上方，顺时针分布。
    private static (double x, double y) RadarPoint(double cx, double cy, double rad, int i, int n)
    {
        var angle = -Math.PI / 2 + i * (2 * Math.PI / n);
        return (cx + rad * Math.Cos(angle), cy + rad * Math.Sin(angle));
    }

    // 轴标签的 text-anchor：右侧轴用 start，左侧用 end，上下用 middle。
    private static string RadarLabelAnchor(int i, int n)
    {
        var angle = -Math.PI / 2 + i * (2 * Math.PI / n);
        var cos = Math.Cos(angle);
        if (cos > 0.2) return "start";
        if (cos < -0.2) return "end";
        return "middle";
    }

    // 将数据最大值向上取整到 1/2/5×10^n 形式的"好看"量程上限。
    private static double NiceRadarMax(double value)
    {
        if (value <= 0) return 1;
        var exp = Math.Floor(Math.Log10(value));
        var base10 = Math.Pow(10, exp);
        var norm = value / base10;
        double nice = norm switch
        {
            <= 1 => 1,
            <= 2 => 2,
            <= 5 => 5,
            _ => 10
        };
        return nice * base10;
    }

}
