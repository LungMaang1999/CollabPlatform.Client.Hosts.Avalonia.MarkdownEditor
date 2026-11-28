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
    /// <summary>
    /// 打开期的伴随文件/自定义元素诊断：保存到综合集合并触发合并；
    /// 状态栏 ErrorMessage 仍保留聚合摘要供向后兼容。
    /// </summary>
    private void ReportLoadDiagnostics()
    {
        _loadDiagnostics = _documentService.CurrentLoadDiagnostics;
        ApplyDiagnostics();

        if (_loadDiagnostics.Count > 0)
        {
            ErrorMessage = _documentService.CurrentLoadDiagnosticsSummary
                ?? string.Join(" | ", _loadDiagnostics.Select(message => message.Message));
        }
    }

    /// <summary>
    /// 刷新综合诊断集合：合并加载期与渲染期两路，排序并触发 PropertyChanged。
    /// 每次任一路更新后必须在 UI 线程调用。
    /// </summary>
    private void ApplyDiagnostics()
    {
        var combined = _loadDiagnostics
            .Concat(_renderDiagnostics)
            .OrderByDescending(d => d.Severity)
            .ThenBy(d => d.Range.StartLine)
            .ThenBy(d => d.Range.StartColumn)
            .ToArray();

        _currentDiagnostics = combined;
        OnPropertyChanged(nameof(CurrentDiagnostics));
        OnPropertyChanged(nameof(DiagnosticCount));
        OnPropertyChanged(nameof(HasDiagnostics));
    }

    public Task OpenDocumentAsync(string filePath, CancellationToken ct = default) =>
        OpenDocumentAsync(filePath, loadStyle: true, ct);

    /// <summary>
    /// 打开文档。loadStyle=false 用于用户在确认框中拒绝载入同名伴随样式文件的场景。
    /// </summary>
    public async Task OpenDocumentAsync(string filePath, bool loadStyle, CancellationToken ct = default)
    {
        try
        {
            RunOnUIThread(() =>
            {
                IsBusy = true;
                ErrorMessage = null;
            });

            await _documentService.OpenAsync(filePath, loadStyle, ct).ConfigureAwait(false);
            _commandManager.Clear();

            RunOnUIThread(() =>
            {
                OnPropertyChanged(nameof(CanUndo));
                OnPropertyChanged(nameof(CanRedo));
                ReportLoadDiagnostics();
            });
        }
        catch (Exception ex)
        {
            RunOnUIThread(() => ErrorMessage = $"Failed to open file: {ex.Message}");
            throw;
        }
        finally
        {
            RunOnUIThread(() => IsBusy = false);
        }
    }

    /// <summary>
    /// 探测指定 markdown 文件是否存在同名伴随样式文件；存在返回实际路径（兼容旧命名）。
    /// UI 层在打开前调用，据此弹出“是否载入样式文件”确认框。
    /// </summary>
    public string? FindStyleCompanion(string markdownFilePath) =>
        _documentService.FindStyleCompanion(markdownFilePath);

    /// <summary>
    /// 从内存文本载入（浏览器端打开本地文件的通道）：无文件路径，
    /// 保存时必须走另存。
    /// </summary>
    public Task OpenFromTextAsync(string markdown, CancellationToken ct = default) =>
        OpenFromTextAsync(markdown, styleXml: null, ct);

    /// <summary>
    /// 从内存文本载入并附带伴随样式 XML 文本（浏览器端多文件选择配对通道）：
    /// styleXml 为 null 时按纯 Markdown 载入。无文件路径，保存时必须走另存。
    /// </summary>
    public Task OpenFromTextAsync(string markdown, string? styleXml, CancellationToken ct = default) =>
        OpenFromTextAsync(markdown, styleXml, elementsXml: null, ct);

    /// <summary>
    /// 从内存文本载入并同时附带样式段与元素定义段（服务端文章通道）：
    /// 定义段参与解析，决定自定义块是否按声明渲染。
    /// </summary>
    public async Task OpenFromTextAsync(
        string markdown,
        string? styleXml,
        string? elementsXml,
        CancellationToken ct = default)
    {
        try
        {
            RunOnUIThread(() =>
            {
                IsBusy = true;
                ErrorMessage = null;
            });

            await _documentService.OpenFromTextAsync(markdown, styleXml, elementsXml, ct).ConfigureAwait(false);
            _commandManager.Clear();

            RunOnUIThread(() =>
            {
                OnPropertyChanged(nameof(CanUndo));
                OnPropertyChanged(nameof(CanRedo));
                ReportLoadDiagnostics();
            });
        }
        catch (Exception ex)
        {
            RunOnUIThread(() => ErrorMessage = $"Failed to open file: {ex.Message}");
            throw;
        }
        finally
        {
            RunOnUIThread(() => IsBusy = false);
        }
    }

    /// <summary>
    /// 导出当前文档样式包 XML（.md.styles.xml 同格式）；无打开文档时返回空串。
    /// </summary>
    public string ExportStyleXml() => _documentService.ExportCurrentStyleXml();

    /// <summary>
    /// 将当前文档的 Markdown 内容写入指定流（浏览器端另存通道），写完后
    /// 标记文档为已保存。调用方负责释放流。
    /// </summary>
    public async Task WriteMarkdownToStreamAsync(
        Stream target,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);

        var doc = _documentService.CurrentDocument
            ?? throw new InvalidOperationException("No document is currently open.");

        var bytes = Encoding.UTF8.GetBytes(doc.SourceMarkdown);
        await target.WriteAsync(bytes, ct).ConfigureAwait(false);
        await target.FlushAsync(ct).ConfigureAwait(false);

        _documentService.MarkCurrentSaved();

        RunOnUIThread(() => OnPropertyChanged(nameof(IsModified)));
    }

    public void NewDocument()
    {
        _documentService.NewDocument();
        _commandManager.Clear();
        ErrorMessage = null;

        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
    }

    public async Task SaveDocumentAsync(CancellationToken ct = default)
    {
        try
        {
            RunOnUIThread(() =>
            {
                IsBusy = true;
                ErrorMessage = null;
            });

            // 屏障：保存前确保在途后台解析已换树，避免 Validate/序列化读到旧 AST。
            await PendingParseCompletionAsync().ConfigureAwait(false);
            await _documentService.SaveAsync(ct).ConfigureAwait(false);
            RunOnUIThread(() =>
            {
                OnPropertyChanged(nameof(IsModified));
                OnPropertyChanged(nameof(HasFilePath));
            OnPropertyChanged(nameof(CurrentFilePath));
            });
        }
        catch (Exception ex)
        {
            RunOnUIThread(() => ErrorMessage = $"Failed to save document: {ex.Message}");
            throw;
        }
        finally
        {
            RunOnUIThread(() => IsBusy = false);
        }
    }

    public async Task SaveDocumentAsAsync(string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        try
        {
            RunOnUIThread(() =>
            {
                IsBusy = true;
                ErrorMessage = null;
            });

            await PendingParseCompletionAsync().ConfigureAwait(false);
            await _documentService.SaveAsAsync(filePath, ct).ConfigureAwait(false);
            RunOnUIThread(() =>
            {
                OnPropertyChanged(nameof(IsModified));
                OnPropertyChanged(nameof(HasFilePath));
            OnPropertyChanged(nameof(CurrentFilePath));
                OnPropertyChanged(nameof(DocumentTitle));
            });
        }
        catch (Exception ex)
        {
            RunOnUIThread(() => ErrorMessage = $"Failed to save document: {ex.Message}");
            throw;
        }
        finally
        {
            RunOnUIThread(() => IsBusy = false);
        }
    }

    private void EnsureEditableDocument()
    {
        if (ActiveDocument is not null) return;

        NewDocument();
    }

    private void OnHasUnsavedChangesChanged(object? sender, bool hasChanges)
    {
        RunOnUIThread(() => OnPropertyChanged(nameof(IsModified)));
    }

    private void OnCurrentDocumentChanged(object? sender, MarkdownDocument? doc)
    {
        RunOnUIThread(() =>
        {
            // 旧文档的在途解析提交一律作废（提交时也会再比对文档引用，双保险）。
            InvalidatePendingParses();

            if (doc is null)
            {
                ActiveDocument = null;
                _activeRenderer = null;
                SelectionService.Select(null);
                HtmlPreview = string.Empty;
                HtmlPatch = null;
            }
            else
            {
                ActiveDocument = new DocumentViewModel(doc, _uiDispatcher, _stylePreviewRenderer, ApplyNodeStyle, ApplyNodeAttribute);
                _activeRenderer = _rendererFactory.CreatePreview(doc);
                SelectionService.Select(null);
                ScheduleUpdatePreview(immediate: true);
            }
            OnPropertyChanged(nameof(CanUndo));
            OnPropertyChanged(nameof(CanRedo));
        });
    }

}
