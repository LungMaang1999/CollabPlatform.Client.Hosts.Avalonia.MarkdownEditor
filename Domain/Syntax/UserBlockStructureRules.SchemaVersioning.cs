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
    /// 结构是否使用了 schema v2 字段。v1 定义（无插值、全部可寻址）必须继续产出 v1 文本与 v1 指纹，
    /// 保证历史定义字节与缓存键不变。
    /// </summary>
    public static bool UsesSchemaV2(UserBlockStructure? structure) =>
        structure?.Root is not null
        && (structure.Slots.Count > 0 || PartUsesSchemaV2(structure.Root));

    private static bool PartUsesSchemaV2(UserBlockPart part) =>
        !part.Addressable
        || part.When is not null
        || part.WhenSource is not null
        || part.Repeat is not null
        || part.Generator is not null
        || part.Ref is not null
        || part.Policy is not null
        || part.Raw
        || part.Text is not null
        || part.Href is not null
        || part.Src is not null
        || part.Content is not null
        || part.Css is not null
        || part.ClassRecipe is not null
        || part.TagCondition is not null
        || part.Role is not null
        || part.AttributesAfterIdentity
        || part.SourceCondition is not null
        || part.ChildCollection is not null
        || part.EmitWhenCollection is not null
        || part.EmptyCollection is not null
        || !part.EmitNodeIdentity
        || part.SelfClosing
        || part.SuppressNodeStyle
        || part.EmitNodeStyle
        || part.EmitNone
        || part.Attributes.Count > 0
        || IsTagExpression(part.Tag)
        || part.Children.Any(PartUsesSchemaV2);

    /// <summary>结构里是否声明了正文槽位（body 或 content）。</summary>
    public static bool HasContentSlot(UserBlockStructure? structure) =>
        structure?.Root is not null && ContainsContentSlot(structure.Root);

    private static bool ContainsContentSlot(UserBlockPart part)
    {
        if (string.Equals(part.Part, "body", StringComparison.Ordinal)
            || string.Equals(part.Part, "content", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var child in part.Children)
        {
            if (ContainsContentSlot(child))
            {
                return true;
            }
        }

        return false;
    }

}
