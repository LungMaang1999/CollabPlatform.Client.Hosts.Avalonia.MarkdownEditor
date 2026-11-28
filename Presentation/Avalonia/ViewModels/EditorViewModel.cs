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
    private readonly IDocumentService _documentService;
    private readonly IDocumentRendererFactory _rendererFactory;
    private readonly IMarkdownSourceEditor _sourceEditor;
    private readonly IMarkdownEditApplier _editApplier;
    private readonly IMarkdownParser _parser;
    private readonly IUiThreadDispatcher? _uiDispatcher;
    private readonly IStylePreviewRenderer? _stylePreviewRenderer;
    private readonly MarkdownEditorOptions _editorOptions;
    private readonly CommandManager _commandManager = new();

    private DocumentViewModel? _activeDocument;
    private string _htmlPreview = string.Empty;
    private string? _htmlPatch;
    private IDocumentRenderer? _activeRenderer;
    private bool _isBusy;
    private string? _errorMessage;

    // 综合诊断集合：加载期 + 渲染期两路汇聚，宿主消费此集合而不是 StatusText 字符串。
    private IReadOnlyList<DiagnosticMessage> _loadDiagnostics = [];
    private IReadOnlyList<DiagnosticMessage> _renderDiagnostics = [];
    private IReadOnlyList<DiagnosticMessage> _currentDiagnostics = [];

    // 1 = 下一帧必须输出全量（页面刷新/JS reset 自愈），由渲染任务消费。
    private int _forceFullPreviewRender;
    // 每次成功发布（全量或补丁）单调递增：宿主据此发现丢帧并请求全量自愈。
    private long _publishedPreviewVersion;

    private readonly object _ctsLock = new();
    private CancellationTokenSource? _previewCts;
    private readonly TimeSpan _previewDebounceDelay = TimeSpan.FromMilliseconds(300);
    private bool _isDisposed;
    private long _previewVersion;

    // 预览渲染串行门：RenderIncremental 的基线读改写不是原子的，且需借此
    // 识别“已渲染但从未发布”的丢弃帧（基线被推进过，下一帧须重置并全量）。
    private readonly SemaphoreSlim _previewRenderGate = new(1, 1);
    private long _lastRenderedPreviewVersion;
    private long _lastPublishedRenderVersion;

    // 后台解析调度：单消费者串行链（不并发跑 Markdig），版本号丢弃过期结果。
    private readonly object _parseChainLock = new();
    private Task _parseChain = Task.CompletedTask;
    private long _parseVersion;

    public event PropertyChangedEventHandler? PropertyChanged;

    internal DocumentViewModel? ActiveDocument
    {
        get => _activeDocument;
        private set
        {
            if (ReferenceEquals(_activeDocument, value)) return;

            if (_activeDocument is not null)
            {
                _activeDocument.StyleMutated -= OnActiveDocumentStyleMutated;
                _activeDocument.StyleEditor.StyleCommitted -= ApplyNodeStyle;
                _activeDocument.Document.UserBlockDefinitionsChanged -= OnActiveDocumentDefinitionsChanged;
                _activeDocument.Dispose();
            }

            _activeDocument = value;

            if (_activeDocument is not null)
            {
                _activeDocument.StyleMutated += OnActiveDocumentStyleMutated;
                _activeDocument.StyleEditor.StyleCommitted += ApplyNodeStyle;
                _activeDocument.Document.UserBlockDefinitionsChanged += OnActiveDocumentDefinitionsChanged;
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(HasActiveDocument));
            OnPropertyChanged(nameof(DocumentTitle));
            OnPropertyChanged(nameof(IsModified));
            OnPropertyChanged(nameof(HasFilePath));
            OnPropertyChanged(nameof(CurrentFilePath));
            OnPropertyChanged(nameof(RootNode));
            OnPropertyChanged(nameof(ActiveStyleEditor));
            OnPropertyChanged(nameof(CurrentSourceMarkdown));
            OnPropertyChanged(nameof(DocumentRootNode));
            OnPropertyChanged(nameof(CanUndo));
            OnPropertyChanged(nameof(CanRedo));
            TypeDefinitionsChanged?.Invoke();
        }
    }

    public NodeViewModel? RootNode => _activeDocument?.RootNode;
    public MarkdownNode? DocumentRootNode => _activeDocument?.Document.Root;

    /// <summary>当前文档模型；画布求值需要它读取样式链与类型声明。</summary>
    public MarkdownDocument? Document => _activeDocument?.Document;
    public string CurrentSourceMarkdown => _activeDocument?.Document.SourceMarkdown ?? string.Empty;

    public StyleEditorViewModel? ActiveStyleEditor => _activeDocument?.StyleEditor;

    private MarkdownDocument? _effectiveStyleDocument;
    private StyleResolver? _effectiveStyleResolver;

    public bool HasActiveDocument => _activeDocument is not null;
    public string DocumentTitle => _activeDocument?.Document.Metadata.Title is { Length: > 0 } title ? title : "Untitled";
    public bool IsModified => _activeDocument?.Document.IsModified ?? false;

    public bool HasFilePath => !string.IsNullOrWhiteSpace(_activeDocument?.FilePath);

    /// <summary>当前文档的磁盘路径；无本地文件（浏览器通道/新建未保存）时返回 null。</summary>
    public string? CurrentFilePath => _activeDocument?.FilePath;

    public string HtmlPreview
    {
        get => _htmlPreview;
        private set => SetField(ref _htmlPreview, value);
    }

    /// <summary>
    /// 最近一次发布的增量补丁载荷 JSON；null 表示最近一次发布是全量（HtmlPreview）。
    /// </summary>
    public string? HtmlPatch
    {
        get => _htmlPatch;
        private set => SetField(ref _htmlPatch, value);
    }

    /// <summary>
    /// 样式提交后发布的局部 CSS 直写载荷：(节点 Id, 该节点当前完整内联 CSS)。
    /// css 为 null 表示节点已无内联声明，预览应撤销此前的直写覆盖。
    /// 消费端据此在 300ms 防抖全量帧落地前即时更新 DOM，全量帧到达后自然对齐。
    /// </summary>
    public event Action<string, string?>? NodeStyleInlineCssPublished;

    /// <summary>预览发布版本号：每次全量/补丁成功发布到 UI 时单调 +1。</summary>
    public long PublishedPreviewVersion => _publishedPreviewVersion;

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetField(ref _isBusy, value);
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        private set => SetField(ref _errorMessage, value);
    }

    /// <summary>
    /// 当前综合诊断集合（加载期 + 最近一次渲染期）。按严重度降序、Range 升序排列。
    /// 宿主消费此集合渲染诊断列表，不再依赖 StatusText 拼接字符串。
    /// </summary>
    public IReadOnlyList<DiagnosticMessage> CurrentDiagnostics => _currentDiagnostics;

    public int DiagnosticCount => _currentDiagnostics.Count;

    public bool HasDiagnostics => _currentDiagnostics.Count > 0;

    public CommandManager CommandManager => _commandManager;
    public SelectionService SelectionService { get; } = new();
    public bool CanUndo => _commandManager.CanUndo;
    public bool CanRedo => _commandManager.CanRedo;

    public EditorViewModel(
        IDocumentService documentService,
        IDocumentRendererFactory rendererFactory,
        IMarkdownSourceEditor sourceEditor,
        IMarkdownEditApplier editApplier,
        IMarkdownParser parser,
        IUiThreadDispatcher? uiDispatcher = null,
        IStylePreviewRenderer? stylePreviewRenderer = null,
        MarkdownEditorOptions? editorOptions = null)
    {
        _documentService = documentService ?? throw new ArgumentNullException(nameof(documentService));
        _rendererFactory = rendererFactory ?? throw new ArgumentNullException(nameof(rendererFactory));
        _sourceEditor = sourceEditor ?? throw new ArgumentNullException(nameof(sourceEditor));
        _editApplier = editApplier ?? throw new ArgumentNullException(nameof(editApplier));
        _parser = parser ?? throw new ArgumentNullException(nameof(parser));
        _uiDispatcher = uiDispatcher;
        _stylePreviewRenderer = stylePreviewRenderer;
        _editorOptions = editorOptions ?? new MarkdownEditorOptions();

        _commandManager.CommandStateChanged += OnCommandStateChanged;
        _documentService.CurrentDocumentChanged += OnCurrentDocumentChanged;
        _documentService.HasUnsavedChangesChanged += OnHasUnsavedChangesChanged;
        SelectionService.SelectedNodeChanged += OnSelectionChanged;
    }

    /// <summary>类型级定义（样式/声明/行为）在撤销重做或切换文档后变化时触发。</summary>
    public event Action? TypeDefinitionsChanged;

}
