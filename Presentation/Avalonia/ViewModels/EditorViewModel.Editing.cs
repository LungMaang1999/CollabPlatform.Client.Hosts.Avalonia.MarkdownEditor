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
    public void ExecuteTextChange(SourceRange range, string? replacement)
    {
        ArgumentNullException.ThrowIfNull(range);
        EnsureEditableDocument();

        var document = ActiveDocument!.Document;
        var cmd = new ChangeTextCommand(document, _editApplier, _sourceEditor, range, replacement ?? string.Empty);
        var useBackground = UseBackgroundParsing(document);
        var sourceChanged = false;

        lock (document)
        {
            var sourceBefore = document.SourceMarkdown;
            _commandManager.Execute(cmd);
            sourceChanged = !string.Equals(sourceBefore, document.SourceMarkdown, StringComparison.Ordinal);

            if (!useBackground)
            {
                // 同步路径：立即解析换树。
                ParseAndCommitInline(document);
                ActiveDocument.RefreshAst();
                document.NormalizeEditorState();

                if (!string.IsNullOrWhiteSpace(document.EditorState.SelectedNodeId))
                {
                    SelectionService.SelectById(document, document.EditorState.SelectedNodeId);
                }

                ResyncSelectionAfterAstChange();
            }
        }

        if (useBackground)
        {
            // source 立即生效，AST 在后台解析提交后的 UI 帧换树；无变化不调度。
            if (sourceChanged)
            {
                RequestBackgroundParse(document);
            }

            // 换树前不刷新预览，提交成功后由 CommitBackgroundParse 调度。
        }
        else
        {
            ScheduleUpdatePreview();
        }

        OnPropertyChanged(nameof(IsModified));
        OnPropertyChanged(nameof(ActiveDocument));
        OnPropertyChanged(nameof(CurrentSourceMarkdown));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));

        if (!useBackground)
        {
            OnPropertyChanged(nameof(RootNode));
            OnPropertyChanged(nameof(DocumentRootNode));
        }
    }

    /// <summary>
    /// 修改标题等级（H1–H6），经可撤销的 ChangeHeadingLevelCommand 改源码；
    /// 无实际等级变化时不产生命令。属性面板标题等级控件调用。
    /// </summary>
    public void ChangeHeadingLevel(MarkdownNode heading, int newLevel)
    {
        ArgumentNullException.ThrowIfNull(heading);
        EnsureEditableDocument();

        newLevel = Math.Clamp(newLevel, 1, 6);
        if (heading.Type != NodeType.Heading || heading.Level == newLevel)
        {
            return;
        }

        var document = ActiveDocument!.Document;
        var cmd = new ChangeHeadingLevelCommand(document, _editApplier, _sourceEditor, heading, newLevel);
        var useBackground = UseBackgroundParsing(document);
        var sourceChanged = false;

        lock (document)
        {
            var sourceBefore = document.SourceMarkdown;
            _commandManager.Execute(cmd);
            sourceChanged = !string.Equals(sourceBefore, document.SourceMarkdown, StringComparison.Ordinal);

            if (!useBackground)
            {
                ParseAndCommitInline(document);
                ActiveDocument.RefreshAst();
                document.NormalizeEditorState();

                if (!string.IsNullOrWhiteSpace(document.EditorState.SelectedNodeId))
                {
                    SelectionService.SelectById(document, document.EditorState.SelectedNodeId);
                }

                ResyncSelectionAfterAstChange();
            }
        }

        if (useBackground)
        {
            if (sourceChanged)
            {
                RequestBackgroundParse(document);
            }
        }
        else
        {
            ScheduleUpdatePreview();
        }

        OnPropertyChanged(nameof(IsModified));
        OnPropertyChanged(nameof(ActiveDocument));
        OnPropertyChanged(nameof(CurrentSourceMarkdown));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));

        if (!useBackground)
        {
            OnPropertyChanged(nameof(RootNode));
            OnPropertyChanged(nameof(DocumentRootNode));
        }
    }

    public void ApplySourceText(string? source)
    {
        EnsureEditableDocument();

        source ??= string.Empty;
        var document = ActiveDocument!.Document;
        var currentSource = document.SourceMarkdown ?? string.Empty;

        if (string.Equals(currentSource, source, StringComparison.Ordinal))
            return;

        int prefixLen = 0;
        int maxPrefix = Math.Min(currentSource.Length, source.Length);
        while (prefixLen < maxPrefix && currentSource[prefixLen] == source[prefixLen])
        {
            prefixLen++;
        }

        if (prefixLen > 0 && prefixLen < currentSource.Length && char.IsLowSurrogate(currentSource[prefixLen]))
        {
            prefixLen--;
        }

        int suffixLen = 0;
        int maxSuffix = Math.Min(currentSource.Length - prefixLen, source.Length - prefixLen);
        while (suffixLen < maxSuffix && currentSource[currentSource.Length - 1 - suffixLen] == source[source.Length - 1 - suffixLen])
        {
            suffixLen++;
        }

        if (suffixLen > 0 && currentSource.Length - suffixLen > 0 && char.IsHighSurrogate(currentSource[currentSource.Length - suffixLen - 1]))
        {
            suffixLen--;
        }

        int startOffset = prefixLen;
        int oldLength = currentSource.Length - prefixLen - suffixLen;
        int newLength = source.Length - prefixLen - suffixLen;

        var replacement = source.Substring(startOffset, newLength);

        CalculateLineAndColumnRange(currentSource, startOffset, startOffset + oldLength,
            out int startLine, out int startCol, out int endLine, out int endCol);

        var changeRange = new SourceRange
        {
            StartOffset = startOffset,
            Length = oldLength,
            StartLine = startLine,
            StartColumn = startCol,
            EndLine = endLine,
            EndColumn = endCol
        };

        ExecuteTextChange(changeRange, replacement);
    }

    public void WrapSelection(int selectionStart, int selectionLength, string prefix, string suffix)
    {
        EnsureEditableDocument();
        var doc = ActiveDocument!.Document;
        var source = doc.SourceMarkdown ?? string.Empty;

        if (selectionStart < 0 || selectionStart > source.Length) return;

        int safeStart = selectionStart;
        if (safeStart > 0 && safeStart < source.Length && char.IsLowSurrogate(source[safeStart]))
        {
            safeStart--;
        }

        int safeEnd = Math.Min(source.Length, safeStart + Math.Max(0, selectionLength));
        if (safeEnd > 0 && safeEnd < source.Length && char.IsHighSurrogate(source[safeEnd - 1]))
        {
            safeEnd++;
        }

        int length = safeEnd - safeStart;
        var selectedText = source.Substring(safeStart, length);
        string replacement;

        if (selectedText.StartsWith(prefix, StringComparison.Ordinal) && selectedText.EndsWith(suffix, StringComparison.Ordinal) &&
            selectedText.Length >= prefix.Length + suffix.Length)
        {
            replacement = selectedText.Substring(prefix.Length, selectedText.Length - prefix.Length - suffix.Length);
        }
        else
        {
            replacement = $"{prefix}{selectedText}{suffix}";
        }

        CalculateLineAndColumnRange(source, safeStart, safeEnd,
            out int startLine, out int startCol, out int endLine, out int endCol);

        var range = new SourceRange
        {
            StartOffset = safeStart,
            Length = length,
            StartLine = startLine,
            StartColumn = startCol,
            EndLine = endLine,
            EndColumn = endCol
        };

        ExecuteTextChange(range, replacement);
    }

    public void ToggleBold(int selectionStart, int selectionLength) => WrapSelection(selectionStart, selectionLength, "**", "**");
    public void ToggleItalic(int selectionStart, int selectionLength) => WrapSelection(selectionStart, selectionLength, "*", "*");
    public void ToggleCode(int selectionStart, int selectionLength) => WrapSelection(selectionStart, selectionLength, "`", "`");

    public MarkdownEditResult ApplySyntax(
        int selectionStart,
        int selectionLength,
        MarkdownSyntaxType syntax)
    {
        EnsureEditableDocument();

        var document = ActiveDocument!.Document;
        string source = document.SourceMarkdown ?? string.Empty;

        var plan = MarkdownSyntaxPlanner.Build(
            source,
            selectionStart,
            selectionLength,
            syntax);

        ExecuteTextChange(plan.Range, plan.Replacement);

        return new MarkdownEditResult(plan.SelectionStart, plan.SelectionLength);
    }

    public void Undo()
    {
        if (ActiveDocument is null) return;
        var doc = ActiveDocument.Document;

        // 撤销/重做必须同步收敛 AST（void 契约，且调用方在锁外立即读树）；
        // 先作废旧版本，在途后台解析的提交会被版本号挡下。
        InvalidatePendingParses();

        lock (doc)
        {
            if (!_commandManager.Undo()) return;
            ParseAndCommitInline(doc);
            ActiveDocument.RefreshAst();
            ResyncSelectionAfterAstChange();
        }

        ScheduleUpdatePreview();
        RaiseSourceAndTreeChanged();
        TypeDefinitionsChanged?.Invoke();
    }

    public void Redo()
    {
        if (ActiveDocument is null) return;
        var doc = ActiveDocument.Document;

        InvalidatePendingParses();

        lock (doc)
        {
            if (!_commandManager.Redo()) return;
            ParseAndCommitInline(doc);
            ActiveDocument.RefreshAst();
            ResyncSelectionAfterAstChange();
        }

        ScheduleUpdatePreview();
        RaiseSourceAndTreeChanged();
        TypeDefinitionsChanged?.Invoke();
    }

    private void RaiseSourceAndTreeChanged()
    {
        OnPropertyChanged(nameof(IsModified));
        OnPropertyChanged(nameof(RootNode));
        OnPropertyChanged(nameof(CurrentSourceMarkdown));
        OnPropertyChanged(nameof(DocumentRootNode));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
    }

}
