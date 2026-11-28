using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;

namespace CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax;

/// <summary>
/// 结构中的一个部件：一个标签 + 可选类名 + 可选槽位 + 子部件。
/// <see cref="Part"/> 是槽位 token（root/icon/title/title-text/body/content），
/// 纯包裹层的 <see cref="Part"/> 为 <see cref="UserBlockStructureRules.WrapperPart"/>，不承载内容。
/// </summary>
public sealed record UserBlockPart
{
    /// <summary>槽位 token 或包裹层 token，取值必须来自 <see cref="UserBlockStructureRules"/>。</summary>
    public required string Part { get; init; }

    /// <summary>
    /// 结构片段引用：<c>&lt;include ref="…"/&gt;</c> 的片段 Id。非 null 时本节点是占位符，
    /// 装载期被展开为片段根部件；展开后的结构里不再出现该字段，
    /// 因此渲染器与解析器永远看不到引用。此时 <see cref="Part"/> 取
    /// <see cref="UserBlockStructureRules.IncludePartToken"/>，不代表真实槽位。
    /// </summary>
    public string? Include { get; init; }

    /// <summary>
    /// 白名单内的标签名（小写），或 schema v2 的受控插值 <c>{field}</c> /
    /// <c>前缀{field}</c>（如 <c>h{level}</c>）。当前只允许一个洞；
    /// 前缀限安全字符且不超长，展开后的完整标签仍须落在标签白名单内。
    /// </summary>
    /// <summary>
    /// 输出标签；<c>null</c> 表示透明部件（只走内容/子部件，不发标签）。
    /// 只有内置重写定义允许透明部件，自定义元素仍必须给出标签。
    /// </summary>
    public string? Tag { get; init; }

    /// <summary>
    /// 是否输出 <c>data-part</c>。schema v1 缺省为 true，历史结构因此逐字节不变；
    /// 仅当定义显式写 <c>addressable="false"</c> 时才为 false（如 Heading 的 <c>h{level}</c>）。</summary>
    public bool Addressable { get; init; } = true;

    /// <summary>
    /// schema v2 条件：<c>{field}=={value}</c>（已规范化）。null 表示无条件。
    /// 条件只允许“已声明枚举字段 + 枚举值”，不含表达式、取反或脚本；
    /// 为 false 时整个部件（含子部件）不发射。
    /// </summary>
    public string? When { get; init; }

    /// <summary>
    /// schema v2 源数据条件：按<b>解析结果</b>（正文是否为空、是否有块级子节点、是否有图片）
    /// 决定是否发射本部件及其子树。取值是固定枚举（<see cref="UserBlockStructureRules.WhenSources"/>），
    /// 不接受字段名、表达式或组合；不命中时本部件及子树<b>零发射</b>（不保留空壳）。
    /// 与 <see cref="When"/> 互斥：同一个部件只能有一个条件槽位。
    /// </summary>
    public string? WhenSource { get; init; }

    /// <summary>
    /// schema v2 重复：固定派生集合名（<c>lines</c>/<c>stanzas</c>/<c>images</c>/<c>backrefs</c>/
    /// <c>timeline-tags</c>/<c>children</c>/<c>body-lines</c>），null 表示不重复。
    /// 集合名不是属性字段名，也不是表达式——重复源只能来自解析器派生数据，
    /// 属性声明里没有集合类型，因此这里不接受任意字段。
    /// </summary>
    public string? Repeat { get; init; }

    /// <summary>
    /// 重复上限（1..<see cref="UserBlockStructureRules.DefaultRepeatMax"/>）；
    /// 无重复时恒为缺省值，不参与字节与指纹。
    /// </summary>
    public int RepeatMax { get; init; } = UserBlockStructureRules.DefaultRepeatMax;

    /// <summary>
    /// schema v2 生成器：固定注册表内的命名算法（<c>math</c>/<c>mermaid</c>/<c>image-matrix</c>/
    /// <c>qrcode</c>/<c>radar</c>/<c>code-highlight</c>），null 表示不生成。
    /// 定义只声明“用哪个生成器 + 封闭参数”，算法本身留在代码注册表里。
    /// </summary>
    public string? Generator { get; init; }

    /// <summary>
    /// 已规范化的生成器参数（<c>k=v;k=v</c>，按键排序）。只允许注册表里该生成器声明的参数；
    /// 未声明生成器时恒为 null，不参与字节与指纹。
    /// </summary>
    public string? GeneratorParams { get; init; }

    /// <summary>
    /// schema v2 引用索引原语：<c>slug</c> / <c>ordinal</c>（出现序号）/ <c>backrefs</c>。
    /// 只读派生值，只能由引用索引提供；null 表示该部件不引用。引用部件必须是叶子。
    /// </summary>
    public string? Ref { get; init; }

    /// <summary>
    /// schema v2 安全策略：<c>link</c>/<c>backlink</c>/<c>image</c>/<c>control</c>/<c>html</c>/<c>text</c>。
    /// 定义只引用策略名，URL 白名单、转义与受控元素实现全部留在代码；null 表示通用部件。
    /// </summary>
    public string? Policy { get; init; }

    /// <summary>
    /// schema v2 原文槽：把块的源文本以<b>转义文本</b>写入该部件内容。
    /// 源文本与 <c>generator</c> 同源（围栏取正文，容器取块体子文本），不裁剪首尾；
    /// 空或纯空白时部件保留但内容为零。原文槽永不解码 HTML，透传受控标签只能走 <see cref="Policy"/>。
    /// </summary>
    public bool Raw { get; init; }

    /// <summary>
    /// schema v2 槽位文本：<c>{field}</c> 形式，取该块<b>已声明属性</b>的值并以转义文本写入。
    /// 与 <see cref="Raw"/> 的区别：<c>raw</c> 取块源文本（正文），<c>text</c> 取节点字段值；
    /// 两者都只输出转义文本，都不解析 HTML；空值/纯空白都零内容（同一口径）。
    /// </summary>
    public string? Text { get; init; }

    /// <summary>
    /// schema v2 受控链接绑定：<c>href="{field}"</c>，只允许出现在 <c>a</c> 部件上。
    /// 值只能来自该块<b>已声明字段</b>，不接受表达式、拼接或模板嵌套；
    /// 渲染期按解码后的协议白名单校验，输出统一走属性上下文转义。
    /// </summary>
    public string? Href { get; init; }

    /// <summary>
    /// schema v2 受控图片绑定：<c>src="{field}"</c>，只允许出现在 <c>img</c> 部件上。
    /// 与 <see cref="Href"/> 同一套字段来源、协议白名单与转义规则。
    /// </summary>
    public string? Src { get; init; }

    /// <summary>已净化的类名列表（空格分隔）；null 表示不输出 class。</summary>
    public string? Class { get; init; }

    /// <summary>
    /// 已规范化的盒子布局声明（<see cref="UserBlockStyleRules"/> 白名单子集）；
    /// null 表示不输出 style 属性。空值不输出，历史定义渲染结果因此保持逐字节不变。
    /// </summary>
    public string? Style { get; init; }

    /// <summary>
    /// schema v3 部件角色：<c>role="root|header|title|icon|content|meta|rail|dot|tail|wrapper"</c>。
    /// 非根部件的角色决定样式作用域与结构约束，缺省按部件名推导。
    /// </summary>
    public string? Role { get; init; }

    /// <summary>schema v3 部件标志：属性写在节点身份/内联样式之后（链接、图片的直出顺序）。</summary>
    public bool AttributesAfterIdentity { get; init; }

    /// <summary>
    /// schema v3 来源子节点条件：<c>source-condition="always|poem-title|…|poem-source-and-note"</c>。
    /// 固定枚举，不命中时本部件及其子树零发射。
    /// </summary>
    public string? SourceCondition { get; init; }

    /// <summary>
    /// schema v3 成员收集：<c>child-collection="timeline-items"</c>；部件只渲染该固定集合的子节点。
    /// </summary>
    public string? ChildCollection { get; init; }

    /// <summary>schema v3 集合存在条件：<c>emit-when-collection="timeline-tags"</c>。</summary>
    public string? EmitWhenCollection { get; init; }

    /// <summary>schema v3 空集合占位的注册表名（如 <c>timeline-empty</c>），HTML 字面量留在代码。</summary>
    public string? EmptyCollection { get; init; }

    /// <summary>
    /// schema v3 命名内容槽：<c>content="inline|text|code-block|tight-children|children|link|footnote-label|backref-icon|space|task-list|nothing"</c>。
    /// 取值是渲染器注册表里的固定写入器名字，定义只声明“用哪个”，写入算法留在代码。
    /// </summary>
    public string? Content { get; init; }

    /// <summary>
    /// schema v3 命名内联样式配方：<c>css="align-block|align-inline|table-row-vars|math-vars|matrix-vars"</c>。
    /// 与 <see cref="Style"/> 的区别：<see cref="Style"/> 是静态白名单声明，本项是按块求值的代码配方。
    /// </summary>
    public string? Css { get; init; }

    /// <summary>
    /// schema v3 命名条件类名配方：<c>class-recipe="language|kind|mermaid-state|matrix-state|qrcode-state|radar-state|divider-line-state"</c>。
    /// </summary>
    public string? ClassRecipe { get; init; }

    /// <summary>schema v3 标签发射条件：<c>tag-if="inline-style"</c>；null 表示总是发射标签。</summary>
    public string? TagCondition { get; init; }

    /// <summary>schema v3 部件标志：是否写节点身份属性（默认写）。</summary>
    public bool EmitNodeIdentity { get; init; } = true;

    /// <summary>schema v3 部件标志：以空元素收尾（<c>&lt;br /&gt;</c>）。</summary>
    public bool SelfClosing { get; init; }

    /// <summary>schema v3 部件标志：根部件只承担节点身份，不写实例样式。</summary>
    public bool SuppressNodeStyle { get; init; }

    /// <summary>schema v3 部件标志：非根部件也要写节点实例样式。</summary>
    public bool EmitNodeStyle { get; init; }

    /// <summary>schema v3 部件标志：本部件及其子树零发射（<c>emit="none"</c>）。</summary>
    public bool EmitNone { get; init; }

    /// <summary>
    /// schema v3 显式属性绑定：<c>attr="id@anchor href@href:backlink"</c>。
    /// 名字是输出属性名，来源是注册表里的固定取值器；定义里不出现任何字面量 URL 或脚本。
    /// </summary>
    public IReadOnlyList<UserBlockPartAttribute> Attributes { get; init; } = [];

    public IReadOnlyList<UserBlockPart> Children { get; init; } = [];

    /// <summary>
    /// 源 XML 里该部件实际出现的属性名（小写，<c>attr</c> 绑定记为 <c>"attr"</c>）；
    /// <c>null</c> 表示“未知”，按全部字段都已声明处理（只用于代码内手工构造的部件）。
    /// 继承合并靠它区分“子写了默认值”与“子压根没写”：未写的字段沿用父值；
    /// 净化时必须原样带过去，否则继承会退化成“子覆盖一切”。
    /// </summary>
    public IReadOnlySet<string>? DeclaredFields { get; init; }
}
