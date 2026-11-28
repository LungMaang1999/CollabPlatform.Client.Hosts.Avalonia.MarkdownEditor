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

/// <summary>
/// 在求值出口按产物纯派生输出记录。工厂只读：不写回图、不写缓存、不改变 HTML 与块签名。
/// <para>
/// 取法约定：<c>blockSig</c> 只从 emit 产物里读，绝不重算；CSS 值分别取
/// template（declared）/ bindings（bound）/ style（effective）三个阶段的产物；
/// 逐属性 CSS 来源走 <see cref="StyleResolver.ResolveProvenance"/> 的同层序影子重放。
/// </para>
/// </summary>
public static partial class OutputRecordFactory
{
    private const string AttributePositionUnavailable = "parser.attribute-position-unavailable";

    private static readonly Regex GlyphHexRegex = new(
        "&#x([0-9a-fA-F]+);",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex DecimalGlyphRegex = new(
        "&#([0-9]+);",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex CssVariableRegex = new(
        @"--([A-Za-z0-9-]+)\s*:\s*([^;]+);",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

}
