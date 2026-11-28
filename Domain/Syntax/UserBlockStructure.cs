using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;

namespace CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax;

/// <summary>
/// 用户元素的结构声明：由“部件 + 槽位”组成的声明树，描述这个元素由哪些标签、
/// 哪些槽位构成、槽位里放什么。与渲染侧的 <c>PartTemplate</c> / <c>ElementTemplate</c>
/// 一一对应，渲染时直接翻译成同一套模板，不另开渲染路径。
///
/// 空结构（<see cref="Empty"/>）表示“未声明结构”，渲染回退到内置模板，输出逐字节不变。
/// </summary>
public sealed record UserBlockStructure
{
    /// <summary>未声明结构的单例：所有历史定义都取它，保证回退路径一致。</summary>
    public static UserBlockStructure Empty { get; } = new();

    /// <summary>结构根部件；为 null 表示没有结构声明。</summary>
    public UserBlockPart? Root { get; init; }

    /// <summary>
    /// 定义级自定义槽位声明（按声明顺序）。内建槽位（root/icon/title/title-text/body/content/wrapper，
    /// 以及 footer/badge/meta）不需要在这里登记；未登记的自定义槽名出现在部件上会被拒绝。
    /// 默认空表，历史定义因此不写 <c>slots</c> 属性、字节保持不变。
    /// </summary>
    public IReadOnlyList<string> Slots { get; init; } = [];

    /// <summary>
    /// 允许无标签部件（透明部件）。只有重写内置类型的定义置 true：
    /// <c>Document</c>/<c>Section</c>、<c>YamlFrontMatter</c>、无标签的脚注 repeat 部件
    /// 在直出代码里就是“只走内容、不发标签”，数据面必须能表达同一种形态。
    /// 用户自定义元素仍要求标签，历史定义的拒绝行为不变。
    /// </summary>
    public bool AllowTransparentParts { get; init; }

    public bool IsEmpty => Root is null;
}
