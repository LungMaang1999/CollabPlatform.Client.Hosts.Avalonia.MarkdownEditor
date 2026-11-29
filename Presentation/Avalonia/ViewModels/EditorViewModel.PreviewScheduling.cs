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
    /// 请求一帧强制全量预览（WebView 刷新/补丁 reset/丢帧自愈）：
    /// 重置渲染器增量基线并立即调度，下一帧必为全量。
    /// </summary>
    public void RequestFullPreviewRender()
    {
        if (_isDisposed || ActiveDocument is null) return;

        Interlocked.Exchange(ref _forceFullPreviewRender, 1);
        if (_activeRenderer is IIncrementalPreviewRenderer incremental)
        {
            incremental.ResetIncrementalBaseline();
        }

        ScheduleUpdatePreview(immediate: true);
    }

    public void ScheduleUpdatePreview(bool immediate = false)
    {
        if (_isDisposed || ActiveDocument is null) return;

        CancellationToken token;
        var previewVersion = Interlocked.Increment(ref _previewVersion);

        lock (_ctsLock)
        {
            if (_isDisposed) return;

            _previewCts?.Cancel();
            _previewCts?.Dispose();
            _previewCts = new CancellationTokenSource();
            token = _previewCts.Token;
        }

        var doc = ActiveDocument.Document;
        var renderer = _activeRenderer ??= _rendererFactory.CreatePreview(doc);
        var requireFull = Interlocked.Exchange(ref _forceFullPreviewRender, 0) != 0;

        _ = Task.Run(async () =>
        {
            try
            {
                if (!immediate)
                {
                    await Task.Delay(_previewDebounceDelay, token).ConfigureAwait(false);
                }

                token.ThrowIfCancellationRequested();

                // 串行化渲染：基线读改写在 HtmlRenderer 内部跨方法、无法与取消协作，
                // 只能在门内完成，再由 UI 线程版本检查决定发布。
                await _previewRenderGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    token.ThrowIfCancellationRequested();

                    // 上一帧渲染产物未发布（被丢弃或渲染异常），渲染器基线已
                    // 推进到宿主未收到的状态：重置基线强制全量。
                    var effectiveFull = requireFull;
                    if (!effectiveFull
                        && _lastRenderedPreviewVersion != 0
                        && _lastRenderedPreviewVersion != _lastPublishedRenderVersion)
                    {
                        effectiveFull = true;
                        (renderer as IIncrementalPreviewRenderer)?.ResetIncrementalBaseline();
                    }

                    // 渲染不长持文档锁（大文档整篇 HTML 生成可达数百毫秒）。
                    // 安全前提：已发布树只读、Root 原子切换、样式整体替换引用、
                    // StyleResolver 内部自取锁。稳态帧只产块级补丁。
                    string? fullHtml = null;
                    string? patchJson = null;
                    IReadOnlyList<DiagnosticMessage> renderDiags = [];
                    if (!effectiveFull && renderer is IIncrementalPreviewRenderer incrementalRenderer)
                    {
                        var incremental = incrementalRenderer.RenderIncremental(doc);
                        renderDiags = incremental.Diagnostics;
                        if (incremental.IsPatch)
                        {
                            patchJson = incremental.Patch!.ToPayloadJson();
                        }
                        else
                        {
                            fullHtml = incremental.FullHtml;
                        }
                    }
                    else
                    {
                        var full = renderer.Render(doc);
                        fullHtml = full.Html;
                        renderDiags = full.Diagnostics;
                    }

                    _lastRenderedPreviewVersion = previewVersion;
                    token.ThrowIfCancellationRequested();

                    RunOnUIThread(() =>
                    {
                        if (token.IsCancellationRequested || previewVersion != Volatile.Read(ref _previewVersion) || _isDisposed)
                            return;

                        // 渲染期诊断与加载期合并。
                        _renderDiagnostics = renderDiags;
                        ApplyDiagnostics();

                        _lastPublishedRenderVersion = previewVersion;
                        _publishedPreviewVersion++;
                        if (patchJson is not null)
                        {
                            // 补丁同样不能按字符串相等抑制通知：剪贴/剪切等操作可能
                            // 产出与上一帧相同的补丁载荷，但版本号已经推进，宿主必须
                            // 重新对一遍 DOM，否则大纲已更新而预览停在旧状态。
                            var patchChanged = !string.Equals(_htmlPatch, patchJson, StringComparison.Ordinal);
                            HtmlPatch = patchJson;
                            if (!patchChanged)
                            {
                                OnPropertyChanged(nameof(HtmlPatch));
                            }
                        }
                        else
                        {
                            var fullHtmlValue = fullHtml!;
                            var changed = !string.Equals(_htmlPreview, fullHtmlValue, StringComparison.Ordinal);
                            HtmlPreview = fullHtmlValue;
                            // 全量正文即使与上一次全量完全相同，也必须通知预览宿主：
                            // 中间可能已经叠加过补丁，预览 DOM 早已不等于这份全量 HTML。
                            // 典型场景：新增标题后删除该标题，正文回到旧全量快照，
                            // 若按字符串相等抑制通知，锚点矩阵等派生内容会停在补丁后的旧值。
                            if (!changed)
                            {
                                OnPropertyChanged(nameof(HtmlPreview));
                            }
                            HtmlPatch = null;
                        }

                        OnPropertyChanged(nameof(PublishedPreviewVersion));
                    });
                }
                finally
                {
                    _previewRenderGate.Release();
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                // 标记本帧“渲染而未发布”：下一帧检测到不一致会重置基线并全量。
                Volatile.Write(ref _lastRenderedPreviewVersion, previewVersion);
                RunOnUIThread(() =>
                {
                    if (!_isDisposed && previewVersion == Volatile.Read(ref _previewVersion))
                    {
                        ErrorMessage = $"Render preview error: {ex.Message}";
                    }
                });
            }
        }, token);
    }

    private bool UseBackgroundParsing(MarkdownDocument document) =>
        _editorOptions.BackgroundParsing == BackgroundParsingMode.On
        || (_editorOptions.BackgroundParsing == BackgroundParsingMode.Auto
            && document.SourceMarkdown.Length >= _editorOptions.BackgroundParsingThresholdChars);

    private void InvalidatePendingParses() => Interlocked.Increment(ref _parseVersion);

    private void ParseAndCommitInline(MarkdownDocument document)
    {
        var tree = _parser.ParseTree(
            document.SourceMarkdown,
            document.Root,
            document.LastParsedSource,
            document.EffectiveUserBlockDefinitions);
        document.ReplaceParsedRoot(tree, document.SourceMarkdown, markChanged: false);
        // 新树只带源码/派生值；显式声明的定义默认要在渲染前补进生效属性。
        document.ApplyDeclaredAttributeDefaults();
    }

    private void RequestBackgroundParse(MarkdownDocument document)
    {
        var seq = Interlocked.Increment(ref _parseVersion);

        string source;
        string? previousSource;
        MarkdownNode previousRoot;
        IReadOnlyList<UserBlockDefinition> userBlocks;
        lock (document)
        {
            // Root 与 LastParsedSource 必须在同一把锁内成对快照：二者描述同一棵已提交树。
            source = document.SourceMarkdown;
            previousRoot = document.Root;
            previousSource = document.LastParsedSource;
            userBlocks = document.EffectiveUserBlockDefinitions;
        }

        // 单消费者串行链：同一时刻最多一个解析在跑，旧轮次提交时被版本号丢弃。
        Task round;
        lock (_parseChainLock)
        {
            round = _parseChain.ContinueWith(
                _ => RunBackgroundParseRound(document, seq, source, previousSource, previousRoot, userBlocks),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default).Unwrap();
            _parseChain = round;
        }
    }

    private async Task RunBackgroundParseRound(
        MarkdownDocument document,
        long seq,
        string source,
        string? previousSource,
        MarkdownNode previousRoot,
        IReadOnlyList<UserBlockDefinition> userBlocks)
    {
        try
        {
            // 纯函数解析：不触碰 document，可在后台线程安全执行。
            var tree = _parser.ParseTree(source, previousRoot, previousSource, userBlocks);

            // 写文档只能在 UI 线程的 lock 内；Post + TCS 让保存屏障等到树已替换。
            var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            RunOnUIThread(() =>
            {
                try
                {
                    CommitBackgroundParse(document, seq, source, tree);
                    committed.SetResult();
                }
                catch (Exception ex)
                {
                    committed.SetException(ex);
                }
            });

            await committed.Task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            RunOnUIThread(() =>
            {
                if (!_isDisposed)
                {
                    ErrorMessage = $"Parse error: {ex.Message}";
                }
            });
        }
    }

    private void CommitBackgroundParse(
        MarkdownDocument document,
        long seq,
        string source,
        MarkdownNode tree)
    {
        lock (document)
        {
            if (_isDisposed || !ReferenceEquals(_activeDocument?.Document, document)) return;
            if (Volatile.Read(ref _parseVersion) != seq) return;
            if (!string.Equals(document.SourceMarkdown, source, StringComparison.Ordinal)) return;

            // source 已由命令提交（修订号已计），这里只换树。
            document.ReplaceParsedRoot(tree, source, markChanged: false);
            document.ApplyDeclaredAttributeDefaults();
            ActiveDocument!.RefreshAst();
            document.NormalizeEditorState();

            if (!string.IsNullOrWhiteSpace(document.EditorState.SelectedNodeId))
            {
                SelectionService.SelectById(document, document.EditorState.SelectedNodeId);
            }

            ResyncSelectionAfterAstChange();
        }

        ScheduleUpdatePreview();
        OnPropertyChanged(nameof(IsModified));
        OnPropertyChanged(nameof(ActiveDocument));
        OnPropertyChanged(nameof(RootNode));
        OnPropertyChanged(nameof(CurrentSourceMarkdown));
        OnPropertyChanged(nameof(DocumentRootNode));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
    }

    internal Task PendingParseCompletionAsync()
    {
        lock (_parseChainLock)
        {
            return _parseChain;
        }
    }

}
