# 旧 MarkdownEditor 解析器复用评估

> 范围：只评估 `CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor` 的**解析与渲染**能力，不看编辑器 UI 控件。
> 方式：纯只读。未修改任何源码，未提交。本文件为唯一新增产物（`_eval/` 未跟踪目录，可直接删除）。
> 结论先行：**有条件 Go —— 建议复用「领域 AST + 解析器」，但「Avalonia 渲染器」并不存在，HTML 渲染器需改造后才能复用。**

---

## 0. 一句话结论

| 资产 | 判定 | 理由 |
|---|---|---|
| 领域 AST（`MarkdownNode`，57 种节点） | **Go，直接复用** | 无 UI 依赖，是真正的差异资产 |
| 解析器（`Infrastructure/Parsing`，10.3k 行） | **Go，切边后复用** | 零 Avalonia；但要多带 2.8k 行定义反序列化 |
| HTML 渲染器（7.5k 行） | **Conditional，需改造** | `internal`、强绑样式系统、不产完整文档、无 rel/target |
| Avalonia 渲染器 | **No-Go（不存在）** | 全仓库无任何 Avalonia 控件或渲染器，只有 HTML 字符串渲染器 |
| 「零改动抽库」 | **No-Go** | Domain 层存在双向循环，Application 反向依赖 Infrastructure |

---

## 1. 解析链路

### 1.1 入口

| 环节 | 文件 | 关键类型 |
|---|---|---|
| 对外契约 | [IMarkdownParser.cs](file:///workspace/CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor-uq46hfge/Application/Abstractions/Parsing/IMarkdownParser.cs) | `IMarkdownParser`：`Parse` / `ParseTree` / `ReparseForUserBlockChange` / `UpdateUserBlockDefinitions` |
| 实现（partial，6 文件） | `Infrastructure/Parsing/MarkdownParser*.cs` | `MarkdownParser`（`sealed partial`） |
| 唯一解析+转换入口 | [ParsedDocumentPipeline.cs](file:///workspace/CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor-uq46hfge/Infrastructure/Parsing/ParsedDocumentPipeline.cs) | `ParsedDocumentPipeline.ParseAndConvert` / `ParseEnriched` / `EnrichDocument` |
| 应用门面 | [DocumentService.cs](file:///workspace/CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor-uq46hfge/Application/Documents/DocumentService.cs) | `DocumentService` |
| DI 装配 | [MarkdownEditorServiceCollectionExtensions.cs](file:///workspace/CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor-uq46hfge/Presentation/Avalonia/Composition/MarkdownEditorServiceCollectionExtensions.cs) | `AddMarkdownEditor` |

### 1.2 词法 / 语法

**不是自研词法器。** 词法与块/行内切分完全交给 **Markdig 1.6.0**（`Directory.Packages.props`），旧项目在其管线前后插桩。

管线配置唯一落点：[MarkdownParser.Runtime.cs#L102-L194](file:///workspace/CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor-uq46hfge/Infrastructure/Parsing/MarkdownParser.Runtime.cs#L102-L194)

| 阶段 | 组件 | 文件 |
|---|---|---|
| 预处理（源码等长遮蔽） | `ReferenceCommentMasker`（`[//]: # ...` 引用式注释）、`FootnoteReferencePreprocessor`（`[^1,2]` 多引用占位） | `Infrastructure/Parsing/` |
| 围栏预扫描 | `FenceStateScanner` → `FenceNestingPlan`（决定每行开/闭围栏、最内层闭合） | `FenceStateScanner.cs`、`FenceNestingPlan.cs` |
| Markdig 内置扩展 | `UsePipeTables` / `UseTaskLists` / `UseFootnotes` / `UseYamlFrontMatter` / `UseEmphasisExtras` / `UseAutoLinks` / `UseMathematics` | [MarkdownParser.Runtime.cs#L105-L115](file:///workspace/CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor-uq46hfge/Infrastructure/Parsing/MarkdownParser.Runtime.cs#L105-L115) |
| 自定义 BlockParser | `DividerParser`、`AnchorMatrixParser`、`CollapseParser`、`TocpicParser`、`ColorFenceParser`、`FenceDispatchParser`、`UserBlockParser`、`LatexBlockMathParser` | 各同名文件 |
| 自定义 InlineParser | `SpoilerInlineParser`（`\|\|文字\|\|`）、`InlineCodeSpanParser`（接管代码段）、`LatexInlineMathParser` | `SpoilerInline.cs`、`InlineCodeSpanParser.cs`、`LatexInlineMathParser.cs` |
| 关键约束 | 代码围栏族定义解析器**必须**排在 Markdig `FencedCodeBlockParser` 之前，运行时断言 | [MarkdownParser.Runtime.cs#L170-L182](file:///workspace/CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor-uq46hfge/Infrastructure/Parsing/MarkdownParser.Runtime.cs#L170-L182) |

### 1.3 AST

- 领域 AST：[MarkdownNode.cs](file:///workspace/CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor-uq46hfge/Domain/Syntax/MarkdownNode.cs) —— `Id` / `Type` / `Category` / `Text` / `RawMarkdown` / `Parent` / `Children` / `Level` / `Range`（源码区间）/ `StyleId` / `LocalStyle` / `Attributes`（三来源合并）/ `InstanceAttributes`。
- 节点类型：[NodeType.cs](file:///workspace/CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor-uq46hfge/Domain/Syntax/NodeType.cs)，**57 种**（枚举值参与块签名哈希，只能追加）。
- 聚合根：[MarkdownDocument.cs](file:///workspace/CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor-uq46hfge/Domain/Documents/MarkdownDocument.cs)（720 行）承载 AST + 样式表 + 元数据 + 编辑器状态 + 用户块定义 + 图定义 + 修订号。
- Markdig AST → 领域 AST：`MarkdigToNodeConverter`（7 个 partial 文件，2379 行）。
- 解析后置处理（`EnrichDocument`）：`UnclosedBlockMarker` → `UserBlockRangeResolver` → `BlockRangeProjector` → `TimelineBodyResolver`；整树拼装后再 `HeadingAnchorResolver.Apply`。

### 1.4 渲染器

**只有一种渲染器：输出 HTML 字符串。没有 Avalonia/WPF/Skia 渲染器。**

| 环节 | 文件 | 说明 |
|---|---|---|
| 接口 | [IDocumentRenderer.cs](file:///workspace/CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor-uq46hfge/Application/Abstractions/Rendering/IDocumentRenderer.cs) | `Render(MarkdownDocument)` + `BuildNodeInlineCss(node)` |
| 实现 | [HtmlRenderer.cs](file:///workspace/CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor-uq46hfge/Infrastructure/Rendering/Html/HtmlRenderer.cs) | `internal sealed partial class HtmlRenderer : IDocumentRenderer, IIncrementalPreviewRenderer`，1087 行 + 8 个 partial |
| 工厂 | [HtmlRendererFactory.cs](file:///workspace/CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor-uq46hfge/Infrastructure/Rendering/Html/HtmlRendererFactory.cs) | `Create`（导出）/ `CreatePreview`（预览，剥默认基线 CSS） |
| 模板数据面 | [builtin-elements.xml](file:///workspace/CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor-uq46hfge/Infrastructure/Rendering/Html/builtin-elements.xml) | 829 行，63 条 `applies-to` 声明，**模板的唯一来源** |
| 内容生成器 | `HtmlRenderer.Generators.cs` | 9 个具名生成器：`math`/`mermaid`/`image-matrix`/`qrcode`/`radar`/`code-highlight`/`color-chip`/`color-block`/`anchor-matrix` |
| 增量补丁 | `HtmlRenderer.Incremental.cs`、`PreviewPatch.cs` | 块级 upsert/move/remove，稳态只发数百字节 |
| CSS | [ICssStyleBuilder.cs](file:///workspace/CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor-uq46hfge/Infrastructure/Exporting/ICssStyleBuilder.cs) | `buildin-elements.xml` 之外的样式内联 |

输出形态：`<article class="markdown-document">…</article>` 片段，**不含 `<!DOCTYPE>`、`<html>`、`<style>`**，宿主必须自带样式与运行时。

### 1.5 支持的语法与扩展

**标准 Markdown**：ATX/Setext 标题、段落、引用、有序/无序列表、代码块、分隔线、链接、图片、强调/加粗/删除线、表格、任务列表、脚注、YAML Front Matter。

**Markdig 扩展（已启用）**：PipeTables、TaskLists、Footnotes、YamlFrontMatter、EmphasisExtras（下标/上标/插入/标记）、AutoLinks、Mathematics。

**自研扩展（差异资产，Markdig 没有）**：

| 语法 | 标记 | 节点类型 |
|---|---|---|
| 三单引号围栏族 | `'''poem` `'''shi` `'''ci` `'''qu` `'''ancient-poetry` `'''timeline` `'''radar`/`'''spider` `'''image` | `PoemBlock`（含 8 个虚拟部件节点）/ `Timeline` + `TimelineItem` / `Radar` / `ImageMatrix` |
| 反引号围栏扩展 | ```` ```math ````/```` ```latex ````、```` ```mermaid ````、```` ```qrcode ````/```` ```qr ```` | `MathBlock`、`Mermaid`、`QrCode` |
| 折叠块 | `'''collapse open 标题` | `Collapse` |
| 目录块 | `'''tocpic` | `Tocpic` |
| 颜色围栏 | 单引号 / 反引号双族 | `ColorBlock`、`ColorChip` |
| 带文字分割线 | `--- 文本 ---` | `Divider` |
| 锚点矩阵 | `[ANCHORMATRIX depth=2 cols=3]` | `AnchorMatrix` |
| 剧透 | `\|\|文字\|\|` | `Spoiler` |
| 提示块 Admonition | `[!NOTE]` 等 8 类 + 23 个别名 | `Quote` + `kind` 属性 |
| 自定义内容块 | `xxx:` 语法，优先级高于提示块 | `Custom` |
| 数学 | `$...$`、`$$...$$`、`\[...\]` | `MathInline`、`MathBlock` |
| 自定义元素定义系统 | XML 驱动：`variant`、`selector`、`applies-to`、结构指纹 | `Custom` + `builtin-elements.xml` |

围栏关键字表：`FenceKeywordRegistry.Declared`（`brew` 表见 [docs/claims/generated/keyword-tables.txt](file:///workspace/CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor-uq46hfge/docs/claims/generated/keyword-tables.txt)）。

### 1.6 测试与基准语料

**没有。零测试、零基准、零语料。**

- 仓库无 `tests/` 目录；`git log --all -- tests/*` 为空 —— 从未有过测试。
- `.csproj` 里有 `<Compile Remove="tests\**\*.cs" />` 与 `InternalsVisibleTo("…Tests")`，说明曾规划过测试工程，但工程本体与用例均不在本仓库。
- `docs/claims/generated/*.txt` 是**特性清单快照**（节点类型、围栏关键字、样式键），不是可执行断言。
- 代码里有 `LastBlockCacheStats` / `LastIncrementalStats` 等"供基准读取"的计数器，但**没有对应的基准工程**。
- 结论：**抽取时必须从零建 golden 语料 + 快照测试**，否则无法证明"逐字节不变"这一贯穿全代码库的设计前提。

---

## 2. 耦合度

### 2.1 UI 框架耦合：几乎为零

| 依赖 | 命中文件 | 结论 |
|---|---|---|
| `using Avalonia` | **仅 1 个**：[AvaloniaUiThreadDispatcher.cs](file:///workspace/CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor-uq46hfge/Presentation/Avalonia/Services/AvaloniaUiThreadDispatcher.cs)（`Avalonia.Threading.Dispatcher`） | 只在 Presentation |
| WPF / `System.Windows` | 0 | 无 |
| Skia / SkiaSharp | 0 | 无 |
| Avalonia 控件（`UserControl`/`Control`/`StyledElement`） | **0** | 无任何 UI 控件 |
| `INotifyPropertyChanged` | 6 个 ViewModel（Presentation） | 纯 BCL，可替换 |

`Domain`、`Application`、`Infrastructure` 三层**完全不含 Avalonia 类型**。`IUiThreadDispatcher`（[Application/Abstractions/Threading/IUiThreadDispatcher.cs](file:///workspace/CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor-uq46hfge/Application/Abstractions/Threading/IUiThreadDispatcher.cs)）已把线程调度抽象掉了。

第三方包：`Avalonia`、`Markdig`、`Microsoft.Extensions.DependencyInjection`、`Net.Codecrete.QrCodeGenerator`（纯托管，产 SVG 字符串）。**无 UI 渲染型依赖**。

### 2.2 真正的耦合（与 UI 无关，但阻碍抽库）

```
Domain/Syntax ──uses──▶ Domain/Styling      (MarkdownNode.LocalStyle : NodeStyle)
Domain/Styling ──uses──▶ Domain/Documents   (StyleResolver(MarkdownDocument))
Domain/Documents ──uses──▶ Domain/Styling
Domain/Syntax ──uses──▶ Domain/Documents    (TimelineItemSlice)
Domain/Styling ──uses──▶ Domain/Graph
Domain/Graph ──uses──▶ Domain/Documents / Domain/Syntax / Domain/Styling
```
→ **Domain 内部是一个四向循环**（Syntax ↔ Styling ↔ Documents ↔ Graph）。

```
Application/Abstractions ──uses──▶ Infrastructure/Persistence/Serialization   ← 分层倒置
Infrastructure/Parsing ──uses──▶ Infrastructure/Persistence/Serialization      (UserBlockElementsSerializer)
Infrastructure/Parsing ──uses──▶ Infrastructure/Rendering/Html                 (BuiltInElementDefinitions.Load)
Infrastructure/Persistence/Serialization ──uses──▶ Infrastructure/Parsing      (循环)
```

解析器对 Persistence 的**具体**引用只有两处：
- `MarkdownParser.cs:43` → `BuiltInElementDefinitions.Load()`（读嵌入 XML）
- `MarkdownParser.Definitions.cs:156-157` → `UserBlockElementsSerializer.Serialize(...)`（组合差异比对）

代价：`BuiltInElementDefinitions` → `UserBlockElementsSerializer.Deserialize` → `UserBlockElementsReader`(2093 行) + 4 个同族文件 = **2805 行**，必须一起带走。

### 2.3 能否单独编译成 net11.0 类库？

| 检查项 | 结果 |
|---|---|
| 当前 TFM | `net10.0`（[.csproj](file:///workspace/CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor-uq46hfge/CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.csproj) 第 4 行） |
| TFM 改 `net11.0` | 源码层面是一行改动；`ImplicitUsings` + `Nullable` 已开 |
| 是否用到 net10+ 专属 API | 仅 `[]` 集合表达式、`char.IsAsciiDigit`、`record struct` 等，**无 net10 独占 API**，向下也基本兼容 |
| 实际能否编译 | **本沙箱无 dotnet SDK，未验证**。`Avalonia 12.1.6` / `Markdig 1.6.0` / `Microsoft.Extensions.DependencyInjection 10.0.0` 在 net11.0 下的兼容性需在目标环境实测 |
| 拆分后能否独立编译 | **可以，但必须先切 3 处边**（见 3.2） |

必须拆/改的文件：

| 文件 | 问题 | 处置 |
|---|---|---|
| `Domain/Syntax/MarkdownNode.cs` | `LocalStyle : NodeStyle` 把 Styling 拖进来 | `LocalStyle` 改为可空或抽接口；或在 AST 包里保留一个精简 `NodeStyle` |
| `Domain/Documents/MarkdownDocument.cs` | 引用 `StyleSheet`/`DocumentMetadata`/`EditorState`/`GraphStages` | 不进入 AST 包；`Parse()` 改为返回 `MarkdownNode`（已有 `ParseTree` 就是纯函数版） |
| `Application/Abstractions/Documents/*` 3 个文件 | 反向 `using Infrastructure.Persistence.Serialization` | 把 DTO 上移到 `Application/Abstractions/Documents/Dto/` |
| `Infrastructure/Parsing/MarkdownParser.cs:43` | 依赖 `Rendering.Html.BuiltInElementDefinitions` | 抽 `IBuiltInElementDeclarationSource`，默认实现留在渲染包 |
| `Infrastructure/Parsing/MarkdownParser.Definitions.cs` | 依赖 `UserBlockElementsSerializer` | 同上，注入接口 |
| `Infrastructure/Rendering/Html/BuiltInElementDefinitions.cs` | 跨层读 Persistence | 移到解析/定义包里，或保留在共享定义包 |

---

## 3. 复用方案

### 3.1 目标形态（3 个包）

```
Markdown.Ast          (≈8.3k 行，从 Domain/Syntax 抽，剥离 NodeStyle 强依赖)
        ▲
Markdown.Parser       (≈10.3k 行 Infrastructure/Parsing + 2.8k 定义反序列化 + Markdig 1.6.0)
        ▲
Markdown.Rendering.Html (≈7.5k 行 Infrastructure/Rendering/Html + builtin-elements.xml + Exporting/CssStyleBuilder)
```

**关键澄清：用户设想的 "AST + Avalonia 渲染器 + HTML 渲染器" 中，Avalonia 渲染器要从零写。** 仓库里没有它，Presentation 层只有 ViewModel + Dispatcher。若 lungmaang-next 需要原生控件渲染（而非 WebView 承载 HTML），那是**新开发**，不是复用。

### 3.2 复用步骤清单

1. **建骨架**：`Markdown.Ast` / `Markdown.Parser` / `Markdown.Rendering.Html` 三个 `net11.0` 类库（`Nullable=enable`、`ImplicitUsings=enable`）。
2. **搬 AST**：`Domain/Syntax/*` → `Markdown.Ast`，命名空间统一改写；保留 `NodeType` 枚举顺序（注释明确"枚举值参与块签名哈希"）。
3. **切 Syntax→Styling**：把 `MarkdownNode.LocalStyle` 从 `NodeStyle` 改为 `object?`/接口，或在 Ast 包内放一个最小 `NodeStyle`。这是**唯一需要改语义的切割点**，需回归样式相关输出。
4. **解 Persistence 反向依赖**：把 `UserBlockElements*` 的 5 个文件（2805 行）迁到 `Markdown.Parser` 内部命名空间，消除 `Persistence → Parsing` 与 `Parsing → Persistence` 双向边。
5. **解 Rendering 依赖**：把 `BuiltInElementDefinitions` 与 `builtin-elements.xml` 迁到 `Markdown.Parser`（或独立的 `Markdown.Definitions` 包），`MarkdownParser.cs:43` 不再 `using ...Rendering.Html`。
6. **搬解析器**：`Infrastructure/Parsing/*`（48 文件）→ `Markdown.Parser`；保留 `IMarkdownParser` 的 4 个方法签名不变（团队规范：保持既有接口稳定）。
7. **降级 `Parse()`**：`Parse()` 依赖 `MarkdownDocument` 聚合根 → 在共享库里只暴露 `ParseTree()`（纯函数、可后台线程调用），`Parse()` 留在宿主侧薄包装。
8. **搬渲染器**：`Infrastructure/Rendering/Html/*` → `Markdown.Rendering.Html`；`HtmlRenderer` 从 `internal` 改 `public`（或保留 `internal` + `public` 工厂，与现状一致）。
9. **补 HTML 文档壳**：新增 `RenderPage()`（`<!DOCTYPE>` + `<style>` + 主题 CSS 变量注入）；现状只有 `<article>` 片段。
10. **补链接策略**：为外链统一加 `rel="noopener noreferrer"`（现状 0 处 `rel`/`target`）。
11. **建测试基线**（必做，见 3.4）：golden 语料 + 快照测试 + `docs/claims` 转成可执行断言。
12. **宿主接入**：DI 注册替换掉 `AddMarkdownEditor`（其中含 Avalonia 依赖），只保留 Parser/Renderer 注册。

### 3.3 缺口与风险

| # | 缺口 | 严重度 | 说明 |
|---|---|---|---|
| 1 | **零测试** | **高** | 53k 行代码、全库以"逐字节不变"为正确性契约，却无任何自动化验证。抽库后任何回归都只能靠肉眼 |
| 2 | **Domain 四向循环** | **高** | Syntax/Styling/Documents/Graph 互相引用，无法按"AST 单独成包"干净切分，需改代码语义 |
| 3 | **Avalonia 渲染器不存在** | **高** | 若新宿主需要原生控件渲染，等于全新技术投入；若接受 WebView/HTML，则可用 HtmlRenderer |
| 4 | HTML 渲染器 `internal` | 中 | 需改可见性，或沿用工厂 |
| 5 | 渲染器不产完整文档 | 中 | 无 `<style>`/`<html>`；Mermaid 与公式只输出 `data-diagram`/`data-tex` 惰性属性，前端必须自带 KaTeX/Mermaid 运行时 |
| 6 | CSS 两套 builder | 中 | `CssStyleBuilder` 与 `PreviewCssStyleBuilder`（剥默认基线），行为差异需测试锁定 |
| 7 | 转义 | 低 | 统一 `WebUtility.HtmlEncode`，未见遗漏；属性值同样编码 |
| 8 | 链接策略 | 中 | scheme 白名单 `http/https/mailto/tel`，拒绝 `//` 与控制字符、允许 `#`/`/`/`./`/`../`；**无 `rel`/`target`**，外链 tabnabbing 风险由宿主承担 |
| 9 | 清洗 | **中高** | 自研 `InlineHtmlPolicy`（数据声明 ∩ 机制地板）+ `style` 只走布局子集白名单，**未用 AngleSharp/HtmlSanitizer**。自研 = 攻击面自负，且无 fuzz 测试 |
| 10 | 内联 `style` 注入面 | 中 | 样式系统把用户样式串内联进 `style="…"`；虽有 `UserBlockStyleRules.Normalize` 白名单，但同属自研，需独立安全评审 |
| 11 | TFM 升级未验证 | 中 | 沙箱无 SDK；Avalonia 12.1.6 / Markdig 1.6.0 在 net11.0 的兼容性未实测 |
| 12 | 增量解析复杂度 | 中 | `MarkdownParser.Incremental.cs` 776 行 + `Comparison.cs` 356 行（探测切片等价比较），是全库最难维护部分，且无测试覆盖 |

### 3.4 「不能抽」时的移植边界

若决定不抽库、只移植解析核心，边界如下（最小可编译闭包）：

- **必须移植**：`Domain/Syntax/*`（40 文件，8271 行）+ `Infrastructure/Parsing/*`（48 文件，10229 行）+ `Infrastructure/SyntaxTakeover/*`（872 行）+ `UserBlockElements*` 5 文件（2805 行）+ `builtin-elements.xml`。
- **可以砍掉**：`Domain/Graph`、`Application/Rendering/Graph`（4870 行，"节点图"实验特性）、`Infrastructure/Persistence` 除 5 个 elements 文件外的全部、`Domain/Styling` 大部分、`Presentation` 全部、`Application/Editing`（编辑命令）、`SchemaMigrator`。
- **必须替换**：`MarkdownParser.Parse()` 里的 `MarkdownDocument` 写回逻辑（改为返回 AST）。
- 粗算移植面：**≈ 22k 行 / 88 文件**，占全库 41%；剥离 Graph + 完整 Persistence + ViewModels 后复杂度下降明显。

---

## 4. 与 Markdig 功能对比

### 4.1 旧解析器独有（Markdig 无对应实现）

| 能力 | 价值 |
|---|---|
| 三单引号围栏族（诗词 8 变体 / 时间线 / 雷达图 / 图片矩阵） | **高** —— 内容型产品的差异化语法 |
| 自定义元素定义系统（XML 声明 → 结构模板 → 生成器注册表 → 结构指纹） | **高** —— 用户可扩展、无需改代码 |
| 折叠块 / 目录块 / 颜色围栏 / 带文字分割线 / 锚点矩阵 / 剧透 | 中高 —— 产品向语法糖 |
| Admonition 8 类 + 23 别名（提示块另有一套 23 别名的自定义块） | 中 —— Markdig 需自写 |
| **增量解析**（尾部追加复用、中部编辑前缀/后缀克隆、定义变化定向重解析） | **高** —— 大文档编辑体验的关键 |
| **块级增量预览补丁协议**（upsert/move/remove，数百字节/帧） | **高** —— 实时预览的传输优化 |
| 未闭合围栏/公式门控 | 中 —— 流式输入的稳定性 |
| 领域 AST + 三来源属性合并 + 节点身份匹配（编辑期 Id 稳定） | **高** —— 支撑结构化编辑与撤销 |
| 样式系统（StyleSheet / 计算样式 / 局部样式 / 指纹） | 中高 —— 所见即所得 |

### 4.2 Markdig 独有（旧项目**未启用**）

- `GenericAttributes` `{...}`、`Abbreviations`、`DefinitionLists`、`GridTables`、`JiraLinks`、`MediaLinks`、`SmartyPants`、`NonAsciiNoEscape`、`AutoIdentifiers`、`Emoji`、`Bootstrap`、`CustomContainers`、`Diagrams`（Mermaid 官方扩展）、`Footnotes` 完整语义、`AutoLinks` 的 Email 变体、`.UseAdvancedExtensions()` 全家桶。
- 官方 `HtmlRenderer`（完整文档、`<style>`、`rel` 策略、可插拔）与 `MarkdownDocument`→`TextWriter` 流式输出。

### 4.3 行为差异（同一输入，两套引擎输出不同）

| 输入 | 旧项目 | Markdig |
|---|---|---|
| `[//]: # 注释` | 整行遮蔽，不进正文 | 当普通段落文字 |
| `[^1,2]` 多引用脚注 | 预处理展开 | 只认 `[^1]`，`[^1,2]` 解析异常/漏字 |
| `` `code` `` | 被 `InlineCodeSpanParser` 接管（自定义边界规则） | 原生 CommonMark 规则 |
| `$$...$$` | `LatexBlockMathParser` 接管，其中 `\[...\]` 也认 | Markdig 原生 Mathematics 规则 |
| `'''x` | 三单引号围栏族 | 视为普通文本 / 段落 |
| `--- 文本 ---` | `Divider` 节点 | 普通段落或 Setext |
| `||文字||` | `Spoiler` 节点 | 表格分隔符或纯文本 |
| 未闭合 ```` ``` ```` | 标记 `unclosed` 属性、门控渲染 | 当作未闭合代码块直接渲染 |
| 代码围栏内定义关键字 | 优先于 `FencedCodeBlockParser` | 不适用 |

**兼容性风险**：`'''`、`||`、`--- 文本 ---`、`[//]:` 这 4 类在 Markdig 下语义完全不同。若 lungmaang-next 期望"标准 Markdown 语料互通"，会有反向不兼容 —— **旧项目是超集，但不是 CommonMark 超集**。

---

## 5. Go / No-Go 建议

### 结论：**有条件 GO**

| 决策 | 建议 |
|---|---|
| 复用领域 AST | ✅ **Go**。57 类型、源码区间、三来源属性、身份匹配，是 2 年沉淀的真资产，重写成本极高 |
| 复用解析器 | ✅ **Go（切边后）**。零 Avalonia、零 Skia，切 3 处边即可独立成包 |
| 复用 HTML 渲染器 | ⚠️ **Conditional**。需去 `internal`、补文档壳、补 `rel`、补测试。清洗与链接策略需安全评审后放行 |
| 复用「Avalonia 渲染器」 | ❌ **No-Go**。不存在。要么接受 HTML/WebView，要么立新项目 |
| 原样整仓抽库 | ❌ **No-Go**。Domain 四向循环 + Application 反向依赖 Infrastructure，必须改代码才能分层 |

### 建议路径（按优先级）

1. **先补测试，再动代码**：用现网文档造 30–50 份 golden 语料，对 `ParseTree` + `Render` 做快照，锁定当前行为。这是所有后续动作的前提。
2. **抽 `Markdown.Ast` + `Markdown.Parser`**（不含渲染），先只服务一个消费方，验证 `ParseTree` 纯函数契约。
3. **渲染层二选一**：
   - 接受 WebView/HTML → 搬 `HtmlRenderer`，补齐文档壳与链接策略，成本可控。
   - 需要原生控件 → 基于 AST 重写渲染层，旧 `HtmlRenderer` 只作为"正确输出"的对照基准。
4. **安全专项**：`InlineHtmlPolicy`、`UserBlockStyleRules.Normalize`、`IsSafeUrl`、`IsSafeImageUrl`（`data:image/` 放行）四处是本项目自研的信任边界，需独立评审 + fuzz 测试。
5. **明确砍掉**：`Domain/Graph` 与 `Application/Rendering/Graph`（4870 行节点图特性）在共享库中无消费方，不要带入。

### 主要异议/风险提示

- **"逐字节不变"是无法兑现的验收口径**：全库注释反复以此为保证，但无测试。抽库后应改为"golden 快照一致"，并在 CI 固化。
- **增量解析是双刃剑**：价值高（大文档体验），但 1132 行无测试的等价比较逻辑，任何 AST 改动都可能静默退化。建议抽库时先**关闭增量路径**（全量解析）跑通，再单独开启并比对。
- **`Parse()` 与 `ParseTree()` 职责分裂**：前者写聚合根、后者纯函数。共享库只应暴露后者，否则会把 `MarkdownDocument` 整个拖进依赖图。

---

## 附录 A：依赖图（命名空间级，箭头 = using）

```
Presentation/Avalonia  ──▶ Application/{Abstractions,Documents,Editing}
                       ──▶ Domain/{Documents,Styling,Syntax}
                       ──▶ Infrastructure/{Parsing,Persistence,Rendering}
                       ──▶ Avalonia.Threading        ★全仓唯一 Avalonia 引用

Application/Abstractions ──▶ Domain/{Documents,Styling,Syntax}
                        ──▶ Infrastructure/Persistence/Serialization   ⚠️分层倒置

Application/Documents   ──▶ Application/{Abstractions,Editing}
                        ──▶ Domain/{Documents,Syntax}
                        ──▶ Infrastructure/{Parsing,Persistence}

Application/Editing     ──▶ Application/{Abstractions,Documents}
                        ──▶ Domain/{Documents,Styling,Syntax}
                        ──▶ Infrastructure/Persistence

Application/Rendering   ──▶ Domain/{Documents,Graph,Styling,Syntax}
                        ──▶ Infrastructure/Rendering

Domain/Documents        ──▶ Domain/{Graph,Styling,Syntax,Validation}   ┐
Domain/Graph            ──▶ Domain/{Documents,Styling,Syntax}         │ 四向循环
Domain/Styling          ──▶ Domain/{Documents,Graph,Syntax}           │
Domain/Syntax           ──▶ Domain/{Documents,Graph,Styling}          ┘

Infrastructure/Parsing  ──▶ Application/Abstractions
                        ──▶ Domain/{Documents,Syntax}
                        ──▶ Infrastructure/Persistence/Serialization  ⚠️
                        ──▶ Infrastructure/Rendering/Html            ⚠️
                        ──▶ Infrastructure/SyntaxTakeover
                        ──▶ Markdig 1.6.0

Infrastructure/Persistence ──▶ … ──▶ Infrastructure/Parsing          ⚠️反向
Infrastructure/Rendering   ──▶ Infrastructure/{Exporting,Parsing,Persistence}
```

## 附录 B：代码规模

| 目录 | 行数 | 文件数 | 复用判定 |
|---|---:|---:|---|
| `Infrastructure/Parsing` | 10,277 | 48 | ✅ 核心复用 |
| `Infrastructure/Persistence` | 8,476 | 24 | ⚠️ 仅 elements 5 文件（2,805 行）需要 |
| `Domain/Syntax` | 8,311 | 40 | ✅ 核心复用（含 `UserBlock*` 6,214 行） |
| `Infrastructure/Rendering` | 7,587 | 17 | ⚠️ 改造后复用 |
| `Application/Rendering` | 4,891 | 20 | ❌ Graph 特性，不带 |
| `Presentation/Avalonia` | 3,608 | 19 | ❌ 编辑器 UI |
| `Domain/Styling` | 3,516 | 20 | ⚠️ 最多 1 个 `NodeStyle` 精简副本 |
| `Application/Abstractions` | 1,488 | 30 | ⚠️ 接口，需随包切分 |
| `Application/Documents` | 1,379 | 5 | ❌ 应用编排 |
| `Application/Editing` | 1,288 | 15 | ❌ 编辑命令 |
| `Infrastructure/SyntaxTakeover` | 872 | 6 | ✅ 随解析器 |
| `Domain/Graph` | 869 | 4 | ❌ |
| `Domain/Documents` | 744 | 3 | ⚠️ 仅 `MarkdownNode` 相关 |
| `Infrastructure/Exporting` | 247 | 1 | ✅ 随渲染器 |
| `Infrastructure/Schema` | 75 | 1 | ❌ |
| `Domain/Validation` | 22 | 3 | ⚠️ 可选 |
| **合计** | **53,396** | **254** | |

渲染模板数据：`builtin-elements.xml` 829 行 / 63 条 `applies-to` 声明。

## 附录 C：关键类型速查

| 类型 | 位置 | 职责 |
|---|---|---|
| `IMarkdownParser` | `Application/Abstractions/Parsing/` | 解析契约（4 方法） |
| `MarkdownParser` | `Infrastructure/Parsing/MarkdownParser*.cs` | 实现（6 partial，2,236 行） |
| `MarkdownParserOptions` | `Infrastructure/Parsing/` | 7 个 Markdig 扩展开关 + 行内接管开关 + 用户块定义 |
| `ParsedDocumentPipeline` | `Infrastructure/Parsing/` | 唯一 Parse→Convert 门，文档盖章 |
| `MarkdigToNodeConverter` | `Infrastructure/Parsing/` | Markdig AST → 领域 AST（7 partial，2,379 行） |
| `MarkdownNode` / `NodeType` | `Domain/Syntax/` | 领域 AST / 57 种节点 |
| `MarkdownDocument` | `Domain/Documents/` | 聚合根（720 行） |
| `HtmlRenderer` / `HtmlRendererFactory` | `Infrastructure/Rendering/Html/` | 唯一渲染器（internal）/ 公开工厂 |
| `BuiltInElementDefinitions` | `Infrastructure/Rendering/Html/` | 嵌入 XML → 定义模型（解析侧也依赖它）⚠️ |
| `InlineHtmlPolicy` | `Infrastructure/Parsing/` | HTML 白名单 + 协议 + style 子集 |
| `FenceKeywordRegistry` / `FenceOpenTargets` | `Infrastructure/Parsing/` | 围栏关键字 → 目标的唯一数据面 |
| `UserBlockDefinition` / `UserBlockStructure` | `Domain/Syntax/` | 自定义元素定义模型 |
