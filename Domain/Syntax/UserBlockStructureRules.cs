using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;

namespace CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax;

/// <summary>
/// 结构声明白名单与规范化。渲染、序列化与指纹三处共用这一份规则，
/// 保证“定义里写什么”与“输出什么”不会各自解释。
///
/// 安全边界：标签名只允许白名单内的无脚本标签；属性名只允许 <c>class</c> 与
/// <c>style</c>；类名按 token 净化（只留字母、数字、<c>-</c>、<c>_</c>）；
/// <c>style</c> 只保留 <see cref="UserBlockStyleRules"/> 白名单内的盒子属性并规范化。
/// 因此定义里写 <c>script</c>、<c>onclick</c>、<c>url()</c>、<c>expression()</c>
/// 都无路可走——要么被丢弃，要么根本不输出。
/// </summary>
public static partial class UserBlockStructureRules
{
    /// <summary>纯包裹层的槽位 token：不承载任何内容，只提供一层标签。</summary>
    public const string WrapperPart = "wrapper";

    /// <summary>
    /// <c>&lt;include ref="…"/&gt;</c> 占位节点的 <see cref="UserBlockPart.Part"/> 取值。
    /// 它不参与槽位判定，也不是可渲染槽名；展开后整个节点被片段根部件替换。
    /// </summary>
    public const string IncludePartToken = "include";

    /// <summary>结构最大嵌套深度：超过即丢弃该部件，避免无限深树拖垮渲染。</summary>
    public const int MaxDepth = 8;

    /// <summary>结构最大部件数：超过即丢弃后续部件。</summary>
    public const int MaxParts = 64;

    /// <summary>标签模板字面前缀的长度上限（按展开后的完整标签仍受白名单二次约束）。</summary>
    public const int MaxTagPrefixLength = 16;

    /// <summary>条件表达式两侧的分隔符：只允许相等比较，不提供取反/逻辑组合。</summary>
    public const string WhenSeparator = "==";

    /// <summary>条件右值的长度上限；右值只允许安全 token 字符。</summary>
    public const int MaxWhenValueLength = 32;

    /// <summary>条件类名（<c>name?field==value</c>）的分隔符。</summary>
    public const char ConditionalClassSeparator = '?';

    /// <summary>重复上限缺省值：定义未写 <c>max</c> 时的固定上限。</summary>
    public const int DefaultRepeatMax = 64;

    /// <summary>重复上限的最小值。</summary>
    public const int MinRepeatMax = 1;

    /// <summary>
    /// 允许作为重复来源的派生集合：固定枚举，顺序即诊断文案顺序。
    /// 前五项是解析器派生数据通道（诗句、诗节、图片行、回链、时间线标签）；
    /// <c>children</c>（直属块级子节点）与 <c>body-lines</c>（块源文本按非空行切分）
    /// 是不依赖具体元素类型的通用结构来源。集合名不是属性字段，新增集合名属于机制变更，
    /// 必须单独立项，不能靠定义文件混入。
    /// </summary>
    private static readonly string[] RepeatCollectionOrder =
    [
        "lines",
        "stanzas",
        "images",
        "backrefs",
        "timeline-tags",
        "children",
        "body-lines",
    ];

    private static readonly HashSet<string> AllowedRepeatCollections =
        new(RepeatCollectionOrder, StringComparer.Ordinal);

    /// <summary>
    /// 允许的源数据条件：固定枚举，顺序即诊断文案顺序。只按解析结果判定，
    /// 不接受字段名、表达式、组合或类型名；命中才发射，不命中时本部件及其子树零发射。
    /// <c>body-*</c> 读块源文本（与 <c>raw</c>/<c>generator</c> 同源），<c>children-*</c> 数直属块级子节点，
    /// <c>images-any</c> 复用 <c>repeat="images"</c> 的同一来源。
    /// </summary>
    private static readonly string[] WhenSourceOrder =
    [
        "body-empty",
        "body-any",
        "children-empty",
        "children-any",
        "images-any",
    ];

    private static readonly HashSet<string> AllowedWhenSources =
        new(WhenSourceOrder, StringComparer.Ordinal);

    /// <summary>生成器参数串的长度上限；参数只允许 <c>k=v</c> 以 <c>;</c> 分隔。</summary>
    public const int MaxGeneratorParamsLength = 128;

    /// <summary>
    /// 命名生成器注册表：生成器名 → 允许的参数名 → 值域。
    /// 这是固定枚举原语，新增生成器或参数属于机制变更，必须单独立项，不能靠定义文件混入。
    /// 参数为空表表示该生成器不接受任何参数（源内容走 raw 槽，由 P5 承载）。
    /// </summary>
    private static readonly Dictionary<string, IReadOnlyDictionary<string, GeneratorParameterRule>>
        AllowedGenerators = new(StringComparer.Ordinal)
        {
            ["math"] = new Dictionary<string, GeneratorParameterRule>(StringComparer.Ordinal),
            ["mermaid"] = new Dictionary<string, GeneratorParameterRule>(StringComparer.Ordinal),
            ["image-matrix"] = new Dictionary<string, GeneratorParameterRule>(StringComparer.Ordinal),
            ["color-chip"] = new Dictionary<string, GeneratorParameterRule>(StringComparer.Ordinal),
            ["color-block"] = new Dictionary<string, GeneratorParameterRule>(StringComparer.Ordinal),
            ["anchor-matrix"] = new Dictionary<string, GeneratorParameterRule>(StringComparer.Ordinal),
            ["qrcode"] = new Dictionary<string, GeneratorParameterRule>(StringComparer.Ordinal)
            {
                ["ecc"] = new(0, 0, new HashSet<string>(StringComparer.Ordinal) { "l", "m", "q", "h" }),
                ["border"] = new(0, 16, null),
            },
            ["radar"] = new Dictionary<string, GeneratorParameterRule>(StringComparer.Ordinal)
            {
                ["labels"] = new(0, 0, new HashSet<string>(StringComparer.Ordinal) { "show", "hide" }),
                ["legend"] = new(0, 0, new HashSet<string>(StringComparer.Ordinal) { "show", "hide" }),
                ["fill"] = new(0, 100, null),
                ["scale"] = new(1, 1000, null),
            },
            ["code-highlight"] = new Dictionary<string, GeneratorParameterRule>(StringComparer.Ordinal)
            {
                // 语言是封闭枚举：定义只能在这几种里选，不能引入任意语法名。
                ["lang"] = new(0, 0, new HashSet<string>(StringComparer.Ordinal)
                {
                    "text",
                    "csharp",
                    "javascript",
                    "json",
                    "xml",
                    "bash",
                }),
                ["linenums"] = new(0, 0, new HashSet<string>(StringComparer.Ordinal) { "on", "off" }),
            },
        };

    /// <summary>
    /// 必填参数：缺失即拒绝保存/加载。code-highlight 必须写明 <c>lang</c>，
    /// 不允许“没写语言就输出无高亮纯文本”的静默降级。
    /// </summary>
    private static readonly Dictionary<string, IReadOnlySet<string>> RequiredGeneratorParams =
        new(StringComparer.Ordinal)
        {
            ["code-highlight"] = new HashSet<string>(StringComparer.Ordinal) { "lang" },
        };

    private readonly record struct GeneratorParameterRule(
        int Min,
        int Max,
        IReadOnlySet<string>? AllowedValues)
    {
        public bool IsValid(string value) => AllowedValues is not null
            ? AllowedValues.Contains(value)
            : int.TryParse(
                  value,
                  NumberStyles.Integer,
                  CultureInfo.InvariantCulture,
                  out var number)
              && number >= Min
              && number <= Max;
    }

    /// <summary>引用索引的固定取值：只读派生值，不接受字段名或表达式。</summary>
    private static readonly HashSet<string> AllowedRefs = new(StringComparer.Ordinal)
    {
        "slug",
        "ordinal",
        "backrefs",
    };

    /// <summary>安全策略的固定取值：定义只引用策略名，实现留在代码。</summary>
    private static readonly HashSet<string> AllowedPolicies = new(StringComparer.Ordinal)
    {
        "link",
        "backlink",
        "image",
        "control",
        "html",
        "text",
    };

    /// <summary>策略允许的标签；受控标签（a/img/input）只有在匹配策略下才放行。</summary>
    private static readonly Dictionary<string, HashSet<string>> PolicyTags =
        new(StringComparer.Ordinal)
        {
            ["link"] = new(StringComparer.Ordinal) { "a" },
            ["backlink"] = new(StringComparer.Ordinal) { "a" },
            ["image"] = new(StringComparer.Ordinal) { "img" },
            ["control"] = new(StringComparer.Ordinal) { "input" },
            ["html"] = new(StringComparer.Ordinal) { "div", "span" },
        };

    /// <summary>受控标签 → 可匹配的策略；没有匹配策略时整部件拒绝。</summary>
    private static readonly Dictionary<string, HashSet<string>> ControlledTagPolicies =
        new(StringComparer.Ordinal)
        {
            ["a"] = new(StringComparer.Ordinal) { "link", "backlink" },
            ["img"] = new(StringComparer.Ordinal) { "image" },
            ["input"] = new(StringComparer.Ordinal) { "control" },
        };

    /// <summary>任何策略都不放行的标签；即使写成定义也直接拒绝。</summary>
    private static readonly HashSet<string> ForbiddenTags = new(StringComparer.Ordinal)
    {
        "script",
        "style",
        "iframe",
        "object",
        "embed",
        "form",
        "textarea",
        "meta",
        "link",
        "base",
        "svg",
    };


    /// <summary>内建槽位：历史七个加上本档新增的三个（footer/badge/meta）。</summary>
    private static readonly HashSet<string> BuiltInParts = new(StringComparer.Ordinal)
    {
        "root",
        "icon",
        "title",
        "title-text",
        "body",
        "content",
        WrapperPart,
        "footer",
        "badge",
        "meta",
    };

    /// <summary>自定义槽名长度上限（含连字符，按规范化后的小写计）。</summary>
    public const int MaxSlotNameLength = 32;

    /// <summary>单个定义最多可声明的自定义槽位数。</summary>
    public const int MaxCustomSlots = 16;

    /// <summary>内建槽位名（只读；新增内建槽位仍属于代码变更，必须单独立项）。</summary>
    public static IReadOnlySet<string> BuiltInSlotNames => BuiltInParts;

    /// <summary>
    /// 允许出现在结构里的标签。全部是无脚本、无外链、无表单能力的排版标签；
    /// script/style/iframe/object/embed/form/input/a/img/link/meta/svg 等一律不在表内。
    /// </summary>
    private static readonly HashSet<string> AllowedTags = new(StringComparer.Ordinal)
    {
        "div", "span", "section", "header", "footer", "main", "article", "aside", "nav",
        "p", "h1", "h2", "h3", "h4", "h5", "h6",
        "strong", "em", "b", "i", "u", "s", "small", "mark", "code", "pre", "br", "hr",
        "del", "ins",
        "ul", "ol", "li", "dl", "dt", "dd",
        "table", "thead", "tbody", "tfoot", "tr", "th", "td", "caption", "colgroup", "col",
        "blockquote", "figure", "figcaption", "details", "summary", "label", "time",
        "abbr", "kbd", "sub", "sup", "q", "cite", "dfn", "var", "samp",
    };

    /// <summary>受控 URL 绑定的固定属性名：只开这两个，不开任意 DOM 属性通道。</summary>
    public const string HrefAttribute = "href";

    /// <summary>受控图片 URL 绑定的固定属性名。</summary>
    public const string SrcAttribute = "src";

    /// <summary>受控 URL 绑定的值长度上限；超长直接拒绝，不做截断。</summary>
    public const int MaxBoundUrlLength = 2048;

    /// <summary>部件上允许出现的属性名；其余一律忽略并报问题。</summary>
    public static IReadOnlySet<string> AllowedPartAttributes { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "slot", "tag", "class", "style", "addressable", "when", "when-source", "repeat", "repeat-max", "generator", "generator-params", "ref", "policy", "raw", "text", "href", "src", "content", "css", "class-recipe", "tag-if", "no-identity", "self-closing", "suppress-style", "emit-node-style", "emit", "attr", "role", "attrs-after-identity", "source-condition", "child-collection", "emit-when-collection", "empty-collection" };

    /// <summary>schema v3 命名内容槽：写入器名字的封闭集合。</summary>
    public static IReadOnlySet<string> ContentWriters { get; } =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "inline", "text", "code-block", "tight-children", "children",
            "link", "footnote-label", "backref-icon", "space", "task-list", "nothing",
            "current-node-text", "timeline-time", "repeat-item", "poem-meta-break",
            "admonition-icon", "admonition-title-text", "custom-block-icon",
            "collapse-title",
        };

    /// <summary>schema v3 命名内联样式配方：按块求值的封闭集合。</summary>
    public static IReadOnlySet<string> CssRecipes { get; } =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "align-block", "align-inline", "table-row-vars", "cell-align",
            "math-vars", "matrix-vars", "anchor-matrix-vars",
            "accent-adm", "accent-cb", "timeline-vars",
        };

    /// <summary>schema v3 命名条件类名配方：按块求值的封闭集合。</summary>
    public static IReadOnlySet<string> ClassRecipes { get; } =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "language", "kind", "mermaid-state", "matrix-state", "qrcode-state", "radar-state",
            "poem-state", "timeline-time-state", "admonition-kind", "kind-minimal", "timeline-layout",
            "collapse-state", "tocpic-state", "color-block-state", "divider-line-state",
        };

    /// <summary>schema v3 显式属性绑定允许的输出属性名（无事件、无内联样式、无类名通道）。</summary>
    private static readonly HashSet<string> AllowedBoundAttributeNames = new(StringComparer.Ordinal)
    {
        "id", "href", "src", "alt", "title", "loading", "role", "tabindex", "aria-label", "aria-hidden",
        "data-footnote-target", "data-side", "data-anchor-index", "open",
    };

}
