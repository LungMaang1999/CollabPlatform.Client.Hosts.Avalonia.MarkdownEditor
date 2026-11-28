using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;

namespace CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax;

public static partial class UserBlockStructureRules
{
    /// <summary>
    /// 结构的规范文本，用于指纹与模板缓存键。<b>子部件顺序参与</b>——顺序即 DOM 顺序，
    /// 语义不同就必须得到不同的串；类名顺序同样参与（直接决定 class 属性字节）。
    /// </summary>
    public static string Describe(UserBlockStructure? structure)
    {
        if (structure?.Root is null)
        {
            return string.Empty;
        }

        var useV2 = UsesSchemaV2(structure);
        var builder = new StringBuilder(128);
        builder.Append(useV2 ? "structure{v=2;" : "structure{v=1;");
        // 自定义槽位声明进指纹：增删/改名/改顺序都必须换缓存键；历史定义没有这一段。
        if (useV2 && structure.Slots.Count > 0)
        {
            builder.Append("slots=").Append(string.Join(',', structure.Slots)).Append(';');
        }

        AppendPart(builder, structure.Root, useV2);
        builder.Append('}');
        return builder.ToString();
    }

    private static void AppendPart(StringBuilder builder, UserBlockPart part, bool useV2)
    {
        builder.Append("part=").Append(part.Part).Append(';');
        builder.Append("tag=").Append(part.Tag).Append(';');
        // v2 指纹显式记录模板前缀，前缀变更必须换缓存键；v1 串不出现该字段。
        if (useV2 && TryGetTagPrefix(part.Tag, out var prefix) && prefix.Length > 0)
        {
            builder.Append("prefix=").Append(prefix).Append(';');
        }

        // 只在 v2 且显式关闭时追加：v1 串与“开寻址”的 v2 串都不多一个字段。
        if (useV2 && !part.Addressable)
        {
            builder.Append("addr=0;");
        }

        // 条件参与指纹：改条件必须换缓存键；v1 串不出现该字段。
        if (useV2 && part.When is not null)
        {
            builder.Append("when=").Append(part.When).Append(';');
        }

        // 源数据条件参与指纹：换条件必须换缓存键；v1 串不出现该字段。
        if (useV2 && part.WhenSource is not null)
        {
            builder.Append("when-source=").Append(part.WhenSource).Append(';');
        }

        // 重复与上限参与指纹：改集合或改上限都必须换缓存键；v1 串不出现该字段。
        if (useV2 && part.Repeat is not null)
        {
            builder.Append("repeat=").Append(part.Repeat).Append(';');
            builder.Append("repeat-max=")
                .Append(part.RepeatMax.ToString(CultureInfo.InvariantCulture))
                .Append(';');
        }

        // 生成器与参数参与指纹：换算法或换参数都必须换缓存键；v1 串不出现该字段。
        if (useV2 && part.Generator is not null)
        {
            builder.Append("generator=").Append(part.Generator).Append(';');
            if (part.GeneratorParams is not null)
            {
                builder.Append("generator-params=").Append(part.GeneratorParams).Append(';');
            }
        }

        // 引用索引与安全策略参与指纹：换引用值或换策略都必须换缓存键。
        if (useV2 && part.Ref is not null)
        {
            builder.Append("ref=").Append(part.Ref).Append(';');
        }

        if (useV2 && part.Policy is not null)
        {
            builder.Append("policy=").Append(part.Policy).Append(';');
        }

        // 原文槽参与指纹：启用/关闭原文槽必须换缓存键；v1 串不出现该字段。
        if (useV2 && part.Raw)
        {
            builder.Append("raw=1;");
        }

        // 槽位文本参与指纹：引用的字段名与启用状态都必须换缓存键。
        if (useV2 && part.Text is not null)
        {
            builder.Append("text=").Append(part.Text).Append(';');
        }

        // 受控 URL 绑定参与指纹：换字段或从无到有都必须换缓存键。
        if (useV2 && part.Href is not null)
        {
            builder.Append("href=").Append(part.Href).Append(';');
        }

        if (useV2 && part.Src is not null)
        {
            builder.Append("src=").Append(part.Src).Append(';');
        }

        // schema v3 原语参与指纹：换内容槽/配方/标志/属性绑定都必须换缓存键。
        if (useV2 && part.Content is not null)
        {
            builder.Append("content=").Append(part.Content).Append(';');
        }

        if (useV2 && part.Css is not null)
        {
            builder.Append("css=").Append(part.Css).Append(';');
        }

        if (useV2 && part.ClassRecipe is not null)
        {
            builder.Append("class-recipe=").Append(part.ClassRecipe).Append(';');
        }

        if (useV2 && part.TagCondition is not null)
        {
            builder.Append("tag-if=").Append(part.TagCondition).Append(';');
        }

        if (useV2 && part.Role is not null)
        {
            builder.Append("role=").Append(part.Role).Append(';');
        }

        if (useV2 && part.AttributesAfterIdentity)
        {
            builder.Append("attrs-after-identity=1;");
        }

        if (useV2 && part.SourceCondition is not null)
        {
            builder.Append("source-condition=").Append(part.SourceCondition).Append(';');
        }

        if (useV2 && part.ChildCollection is not null)
        {
            builder.Append("child-collection=").Append(part.ChildCollection).Append(';');
        }

        if (useV2 && part.EmitWhenCollection is not null)
        {
            builder.Append("emit-when-collection=").Append(part.EmitWhenCollection).Append(';');
        }

        if (useV2 && part.EmptyCollection is not null)
        {
            builder.Append("empty-collection=").Append(part.EmptyCollection).Append(';');
        }

        // 透明部件参与指纹：tag=null 与 tag= 空串必须区分。
        if (useV2 && part.Tag is null)
        {
            builder.Append("tag=none;");
        }

        if (useV2 && !part.EmitNodeIdentity)
        {
            builder.Append("no-identity=1;");
        }

        if (useV2 && part.SelfClosing)
        {
            builder.Append("self-closing=1;");
        }

        if (useV2 && part.SuppressNodeStyle)
        {
            builder.Append("suppress-style=1;");
        }

        if (useV2 && part.EmitNodeStyle)
        {
            builder.Append("emit-node-style=1;");
        }

        if (useV2 && part.EmitNone)
        {
            builder.Append("emit=none;");
        }

        foreach (var binding in part.Attributes)
        {
            builder.Append("attr=").Append(binding.Name).Append('<').Append(binding.Source).Append(';');
        }

        builder.Append("class=");
        if (part.Class is null)
        {
            builder.Append("-1;");
        }
        else
        {
            builder.Append(part.Class.Length).Append(':').Append(part.Class).Append(';');
        }

        // 只有写了布局才追加 style 段：历史定义（无 style）的指纹与缓存键保持原样。
        if (part.Style is not null)
        {
            builder.Append("style=").Append(part.Style.Length).Append(':').Append(part.Style).Append(';');
        }

        builder.Append('[');
        foreach (var child in part.Children)
        {
            AppendPart(builder, child, useV2);
            builder.Append('|');
        }

        builder.Append(']');
    }
}
