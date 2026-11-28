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
    /// 解析指定节点的【生效计算样式】（已含默认兜底、祖先继承、类型/命名样式）。
    /// 供属性面板展示“未覆盖时实际生效值”。resolver 随活动文档复用，文档切换时重建。
    /// </summary>
    public ComputedStyle? ResolveEffectiveStyle(MarkdownNode node)
    {
        var document = _activeDocument?.Document;
        if (document is null || node is null)
            return null;

        if (!ReferenceEquals(_effectiveStyleDocument, document) || _effectiveStyleResolver is null)
        {
            _effectiveStyleDocument = document;
            _effectiveStyleResolver = new StyleResolver(document);
        }

        return _effectiveStyleResolver.Resolve(node);
    }

    private void OnActiveDocumentStyleMutated()
    {
        RunOnUIThread(() =>
        {
            OnPropertyChanged(nameof(IsModified));
            ScheduleUpdatePreview();
        });
    }

    /// <summary>
    /// 用户块定义变更（元素定义页保存 / 导入 / 结构图变更）：解析器已经按
    /// “变化定义 + 引用块”收敛了重解析范围，这里同步视图树并强制一帧预览。
    /// 预览走既有的增量通道——签名未变的块由 HtmlPatch 原样保留，
    /// 源码与编辑区光标都不受影响。
    /// </summary>
    private void OnActiveDocumentDefinitionsChanged(object? sender, EventArgs e)
    {
        RunOnUIThread(() =>
        {
            if (_isDisposed || _activeDocument is null) return;

            _activeDocument.RefreshAst();
            RaiseSourceAndTreeChanged();
            ScheduleUpdatePreview(immediate: true);
            TypeDefinitionsChanged?.Invoke();
        });
    }

    private void ApplyNodeStyle(MarkdownNode node, NodeStyle newStyle)
    {
        if (_isDisposed || _activeDocument is null) return;
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(newStyle);

        var document = _activeDocument.Document;
        MarkdownNode target;

        lock (document)
        {
            target = document.FindNode(node.Id) ?? node;
            if (StyleEquals(target.LocalStyle, newStyle)) return;

            var command = new ChangeStyleCommand(document, target, newStyle);
            _commandManager.Execute(command);

            _activeDocument.NotifyNodeStyleChanged(target.Id);
        }

        PublishNodeStyleInlineCss(target);
        ScheduleUpdatePreview();
        OnPropertyChanged(nameof(IsModified));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
    }

    /// <summary>
    /// 把提交后的节点内联 CSS 立即广播给预览（不等 300ms 全量帧）。直写只是
    /// 全量帧落地前的加速预览，解析失败不影响权威帧，绝不抛出。
    /// </summary>
    private void PublishNodeStyleInlineCss(MarkdownNode node)
    {
        string? css;
        try
        {
            css = _activeRenderer?.BuildNodeInlineCss(node);
        }
        catch
        {
            css = null;
        }

        NodeStyleInlineCssPublished?.Invoke(node.Id, css);
    }

    /// <summary>
    /// 供宿主层投影节点（大纲搜索结果、标题树等裸构造 NodeViewModel）提交
    /// 样式修改的公开入口：与主树节点共用同一命令管线（可撤销、刷新预览）。
    /// </summary>
    public void CommitNodeStyle(MarkdownNode node, NodeStyle newStyle) =>
        ApplyNodeStyle(node, newStyle);

    /// <summary>
    /// 供宿主层投影节点提交块属性修改的公开入口，语义同 <see cref="CommitNodeStyle"/>。
    /// </summary>
    public void CommitNodeAttribute(MarkdownNode node, string key, string? value) =>
        ApplyNodeAttribute(node, key, value);

    /// <summary>
    /// “恢复默认”操作：删除面板写入的实例值，让源码值或定义默认值重新生效。
    /// 与“显式设成默认值”（来源 Instance）不同，恢复后来源回到 DefinitionDefault。
    /// </summary>
    public void RestoreNodeAttributeDefault(MarkdownNode node, string key) =>
        ApplyNodeAttribute(node, key, null);

    /// <summary>按节点类型查找类型样式定义；不存在返回 null。</summary>
    public StyleDefinition? FindTypeStyle(NodeType type, string? kind)
    {
        var document = _activeDocument?.Document;
        if (document is null) return null;

        // kind 限定优先于同类型未限定定义，与渲染器 / StyleResolver 同一优先级。
        var styles = document.StyleSheet.Styles;
        StyleDefinition? fallback = null;
        for (var i = 0; i < styles.Count; i++)
        {
            var definition = styles[i];
            if (string.Equals(definition.Id, "default", StringComparison.Ordinal)
                || definition.AppliesTo != type)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(kind)
                && string.Equals(definition.AppliesToKind, kind.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return definition;
            }

            if (string.IsNullOrWhiteSpace(definition.AppliesToKind))
            {
                fallback ??= definition;
            }
        }

        return fallback;
    }

    public StyleDefinition? FindTypeStyle(NodeType type)
    {
        var document = _activeDocument?.Document;
        if (document is null) return null;

        var styles = document.StyleSheet.Styles;
        for (var i = 0; i < styles.Count; i++)
        {
            var definition = styles[i];
            if (!string.Equals(definition.Id, "default", StringComparison.Ordinal)
                && definition.AppliesTo == type)
            {
                return definition;
            }
        }

        return null;
    }

    /// <summary>写入类型级样式；首次写入时创建类型样式定义，可撤销。</summary>
    public void ApplyTypeStyle(NodeType type, NodeStyle style) =>
        CommitTypeDefinition(type, style, null, null);

    /// <summary>写入类型级渲染行为（当前仅帧策略）。</summary>
    public void ApplyTypeBehavior(NodeType type, ElementRenderBehavior behavior) =>
        CommitTypeDefinition(type, null, behavior, null);

    /// <summary>写入类型级属性声明表。</summary>
    public void ApplyTypeAttributes(
        NodeType type,
        IReadOnlyList<ElementAttributeDeclaration> attributes) =>
        CommitTypeDefinition(type, null, null, attributes);

    /// <summary>
    /// 用当前样式表渲染一段样例源码，供类型页预览。
    /// 复用与正文一致的解析器与预览渲染器，保证结构/样式口径相同。
    /// </summary>
    public string RenderSampleHtml(string markdown)
    {
        if (_isDisposed || _activeDocument is null || string.IsNullOrWhiteSpace(markdown))
        {
            return string.Empty;
        }

        var document = _activeDocument.Document;
        try
        {
            var sample = _parser.Parse(markdown).Document;
            // 样例预览与正文预览走同一条口径：把当前文档的生效定义（已展开）挂到样例树上，
            // 否则 applies-to 覆盖定义不参与模板选择，设计面永远只看到内置结构。
            sample.ApplyUserBlockDefinitions(document.EffectiveUserBlockDefinitions);
            sample.RestoreLoadedState(
                markdown,
                sample.Root,
                document.StyleSheet,
                sample.Metadata,
                sample.EditorState,
                id: null,
                filePath: null);
            // 共享当前样式表后补一次定义默认注入，样例预览与正文渲染口径一致。
            sample.ApplyDeclaredAttributeDefaults();

            var renderer = _rendererFactory.CreatePreview(sample);
            return renderer.Render(sample).Html;
        }
        catch
        {
            // 样例源码由类型目录提供，渲染失败不应阻断编辑页。
            return string.Empty;
        }
    }

    private void CommitTypeDefinition(
        NodeType type,
        NodeStyle? style,
        ElementRenderBehavior? behavior,
        IReadOnlyList<ElementAttributeDeclaration>? attributes)
    {
        if (_isDisposed || _activeDocument is null) return;

        var document = _activeDocument.Document;
        lock (document)
        {
            var existing = FindTypeStyle(type);
            var styleId = existing?.Id ?? $"type:{type}";
            var oldState = ElementTypeDefinitionState.Capture(document.StyleSheet, existing?.Id);
            var baseline = oldState ?? ElementTypeDefinitionState.Empty();
            var newState = new ElementTypeDefinitionState(
                style?.Clone() ?? baseline.Style.Clone(),
                behavior?.Clone() ?? baseline.Behavior.Clone(),
                attributes ?? baseline.Attributes);

            if (ElementTypeDefinitionState.AreEqual(oldState, newState)) return;

            var command = new ChangeTypeDefinitionCommand(
                document,
                styleId,
                type,
                $"类型 · {type}",
                oldState,
                newState);
            _commandManager.Execute(command);
        }

        // 类型声明变化后要通知实例面板重建生成区；撤销/重做不经过这里，
        // 由宿主在选中节点/文档变化时再刷新一次。
        TypeDefinitionsChanged?.Invoke();

        ScheduleUpdatePreview();
        OnPropertyChanged(nameof(IsModified));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
    }

    /// <summary>
    /// 块参数（如自定义图标）走属性命令栈：可撤销、立即重渲染预览。
    /// 与源码派生键不同，这类用户属性在重解析身份匹配时会被继承。
    /// </summary>
    private void ApplyNodeAttribute(MarkdownNode node, string key, string? value)
    {
        if (_isDisposed || _activeDocument is null) return;
        ArgumentNullException.ThrowIfNull(node);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var document = _activeDocument.Document;

        lock (document)
        {
            var target = document.FindNode(node.Id) ?? node;
            var hasValue = target.Attributes.TryGetValue(key, out var oldValue);
            if (value is null)
            {
                // “恢复默认”：没有实例层条目可删时（本来就没设过）无需入栈。
                if (!target.InstanceAttributes.ContainsKey(key))
                {
                    return;
                }
            }
            else if (hasValue
                     && string.Equals(oldValue, value, StringComparison.Ordinal)
                     && target.GetAttributeSource(key) != AttributeValueSource.DefinitionDefault)
            {
                // 值没变且来源也不是定义默认：无事可做。定义默认 → 显式同值
                // 必须放行，否则“显式设成默认值”和“从没设过”无法区分。
                return;
            }

            var command = new ChangeAttributeCommand(document, target, key, value);
            _commandManager.Execute(command);

            _activeDocument.NotifyNodeAttributeChanged(target.Id);
        }

        ScheduleUpdatePreview();
        OnPropertyChanged(nameof(IsModified));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
    }

    private static bool StyleEquals(NodeStyle a, NodeStyle b) =>
        string.Equals(a.FontFamily, b.FontFamily, StringComparison.Ordinal)
        && a.FontSize == b.FontSize
        && NullableEquals(a.LineHeight, b.LineHeight)
        && string.Equals(a.TextAlign, b.TextAlign, StringComparison.Ordinal)
        && string.Equals(a.VerticalAlign, b.VerticalAlign, StringComparison.Ordinal)
        && a.Bold == b.Bold
        && a.Italic == b.Italic
        && string.Equals(a.ForegroundColor, b.ForegroundColor, StringComparison.Ordinal)
        && string.Equals(a.BackgroundColor, b.BackgroundColor, StringComparison.Ordinal)
        && string.Equals(a.BorderColor, b.BorderColor, StringComparison.Ordinal)
        && NullableEquals(a.BorderWidth, b.BorderWidth)
        && NullableEquals(a.BorderRadius, b.BorderRadius)
        && NullableEquals(a.Width, b.Width)
        && NullableEquals(a.Gap, b.Gap)
        && Equals(a.Margin, b.Margin)
        && Equals(a.Padding, b.Padding)
        && string.Equals(a.CustomCss, b.CustomCss, StringComparison.Ordinal);

    private static bool NullableEquals(double? a, double? b) =>
        a.HasValue == b.HasValue && (!a.HasValue || Math.Abs(a.Value - b!.Value) < 0.000001d);

}
