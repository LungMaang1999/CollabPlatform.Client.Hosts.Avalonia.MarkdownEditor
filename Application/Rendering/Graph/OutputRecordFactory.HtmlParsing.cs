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
    private static string? ExtractGlyph(string? slotHtml)
    {
        if (string.IsNullOrEmpty(slotHtml))
        {
            return null;
        }

        var hex = GlyphHexRegex.Match(slotHtml);
        if (hex.Success)
        {
            return hex.Groups[1].Value.ToLowerInvariant();
        }

        var dec = DecimalGlyphRegex.Match(slotHtml);
        if (dec.Success && int.TryParse(dec.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code))
        {
            return code.ToString("x", CultureInfo.InvariantCulture);
        }

        return null;
    }

    private static Dictionary<string, string> ParseCssVariables(string? css)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(css))
        {
            return result;
        }

        foreach (Match match in CssVariableRegex.Matches(css))
        {
            result["--" + match.Groups[1].Value] = match.Groups[2].Value.Trim();
        }

        return result;
    }

    private static Dictionary<string, string?> ParseFirstTagAttributes(string? html)
    {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(html) || html[0] != '<')
        {
            return result;
        }

        var end = FindTagEnd(html);
        if (end <= 1)
        {
            return result;
        }

        var index = 1;
        while (index < end && !char.IsWhiteSpace(html[index]) && html[index] is not ('/' or '>'))
        {
            index++;
        }

        while (index < end)
        {
            while (index < end && char.IsWhiteSpace(html[index]))
            {
                index++;
            }

            if (index >= end || html[index] == '/')
            {
                break;
            }

            var nameStart = index;
            while (index < end && !char.IsWhiteSpace(html[index]) && html[index] != '=')
            {
                index++;
            }

            var name = html[nameStart..index];
            while (index < end && char.IsWhiteSpace(html[index]))
            {
                index++;
            }

            string? value = null;
            if (index < end && html[index] == '=')
            {
                index++;
                while (index < end && char.IsWhiteSpace(html[index]))
                {
                    index++;
                }

                if (index < end && html[index] is '"' or '\'')
                {
                    var quote = html[index++];
                    var valueStart = index;
                    while (index < end && html[index] != quote)
                    {
                        index++;
                    }

                    value = html[valueStart..index];
                    if (index < end)
                    {
                        index++;
                    }
                }
                else
                {
                    var valueStart = index;
                    while (index < end && !char.IsWhiteSpace(html[index]))
                    {
                        index++;
                    }

                    value = html[valueStart..index];
                }
            }

            if (name.Length > 0)
            {
                result[name] = value;
            }
        }

        return result;
    }

    private static int FindTagEnd(string html)
    {
        var quote = '\0';
        for (var index = 1; index < html.Length; index++)
        {
            var c = html[index];
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == '>')
            {
                return index;
            }
        }

        return -1;
    }
}
