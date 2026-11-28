using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Application.Abstractions.Diagnostics;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Application.Abstractions.Documents;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Application.Abstractions.Editing;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Application.Abstractions.Parsing;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Application.Abstractions.Rendering;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Application.Abstractions.Threading;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Application.Editing.Commands;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Documents;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Styling;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Presentation.Avalonia.Composition;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Presentation.Avalonia.Services;

namespace CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Presentation.Avalonia.ViewModels;

public sealed partial class EditorViewModel : INotifyPropertyChanged, IDisposable
{
    public void SelectNodeById(string nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId) || _activeDocument is null) return;
        SelectionService.SelectById(_activeDocument.Document, nodeId);
    }

    public void SetCaretOffset(int offset)
    {
        if (_activeDocument?.Document is { } doc)
        {
            lock (doc)
            {
                doc.EditorState.CaretOffset = offset;
            }
        }
    }

    private static void CalculateLineAndColumnRange(
        string text,
        int startOffset,
        int endOffset,
        out int startLine,
        out int startColumn,
        out int endLine,
        out int endColumn)
    {
        int start = Math.Clamp(startOffset, 0, text.Length);
        int end = Math.Clamp(endOffset, 0, text.Length);
        if (end < start)
            end = start;

        int line = 1;
        int lastLineBreak = -1;
        for (int i = 0; i < start; i++)
        {
            if (text[i] == '\n')
            {
                line++;
                lastLineBreak = i;
            }
        }

        startLine = line;
        startColumn = Math.Max(1, start - lastLineBreak);
        endLine = line;
        endColumn = Math.Max(1, start - lastLineBreak);

        for (int i = start; i < end; i++)
        {
            if (text[i] == '\n')
            {
                endLine++;
                endColumn = 1;
            }
            else
            {
                endColumn++;
            }
        }
    }

    private void OnSelectionChanged(MarkdownNode? node)
    {
        RunOnUIThread(() =>
        {
            if (_isDisposed) return;
            _activeDocument?.StyleEditor.Bind(node);
        });
    }

    private void ResyncSelectionAfterAstChange()
    {
        if (_activeDocument is null) return;

        var document = _activeDocument.Document;
        var selected = SelectionService.SelectedNode;

        if (selected is null)
        {
            _activeDocument.StyleEditor.Bind(null);
            return;
        }

        var fresh = document.FindNode(selected.Id);
        if (ReferenceEquals(fresh, selected))
        {
            _activeDocument.StyleEditor.Bind(fresh, forceReload: true);
            _activeDocument.NotifyNodeStyleChanged(fresh!.Id);
        }
        else
        {
            SelectionService.Select(fresh);
        }
    }

}
