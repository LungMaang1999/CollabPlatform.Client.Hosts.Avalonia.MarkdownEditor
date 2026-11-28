using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Application.Abstractions.Diagnostics;
using System.Globalization;
using System.Net;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax.Factories;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.SyntaxTakeover;
using System.Text;
using System.Text.RegularExpressions;
using Markdig.Extensions.Footnotes;
using Markdig.Extensions.Mathematics;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Extensions.Yaml;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Parsing;

public sealed partial class MarkdigToNodeConverter
{
    private static void PopulateRawMarkdown(MarkdownNode node, string source)
    {
        if (string.IsNullOrEmpty(node.RawMarkdown))
        {
            var raw = ExtractRaw(source, node.Range);
            if (!string.IsNullOrEmpty(raw))
            {
                node.RawMarkdown = raw;
            }
        }

        foreach (var child in node.Children)
        {
            PopulateRawMarkdown(child, source);
        }
    }

    private static string ExtractRaw(string source, SourceRange range)
    {
        if (range.StartOffset < 0 || range.Length <= 0 || range.StartOffset >= source.Length)
        {
            return string.Empty;
        }

        var length = Math.Min(range.Length, source.Length - range.StartOffset);
        return source.AsSpan(range.StartOffset, length).TrimEnd('\n').TrimEnd('\r').ToString();
    }

    /// <summary>源文本里是否存在未被反斜杠转义的裸 <c>||</c>。</summary>
    private static bool ContainsBareDoublePipe(string text)
    {
        for (var i = 0; i + 1 < text.Length; i++)
        {
            if (text[i] != '|' || text[i + 1] != '|')
            {
                continue;
            }

            if (i == 0 || text[i - 1] != '\\')
            {
                return true;
            }
        }

        return false;
    }

}
