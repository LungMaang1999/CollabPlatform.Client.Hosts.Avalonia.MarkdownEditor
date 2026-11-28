using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Application.Abstractions.Diagnostics;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Parsing;

namespace CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Persistence.Serialization;

/// <summary>
/// <c>.md.elements.xml</c>（用户块定义伴随文件）的独立读写实现。
/// 与图序列化器、样式包序列化器互不复用：本文件的唯一职责是表达
/// “允许用户定义哪些围栏块”，格式变化不牵动其它伴随文件。
///
/// 写入确定性：元素按 Id、属性声明按 Key、内容模型按枚举值排序，
/// 属性/子元素的书写顺序固定，同一份定义永远产出同一串字节。
/// 读取容错：缺失文件 = 无定义；XML 损坏 = 一条错误诊断 + 空定义；
/// 单条定义非法 = 跳过该条并保留其余定义，绝不让文档打不开。
/// </summary>
public static class UserBlockElementsSerializer
{
    public const string FileSuffix = ".elements.xml";

    /// <summary>当前定义文件格式版本，写在根元素的 version 属性上。</summary>
    public const int CurrentVersion = 1;

    /// <summary>
    /// 把定义集合序列化成确定性的 XML 文本。
    /// 组合单元（属性组 / 结构片段）按 Id 排序写在元素之后；没有单元时不写任何节点，
    /// 因此历史定义文件的字节表示保持不变。
    /// </summary>
    public static string Serialize(
        IEnumerable<UserBlockDefinition>? definitions,
        UserBlockComposition? composition = null)
        => UserBlockElementsWriter.Serialize(definitions, composition);

    /// <summary>读取定义文件；文件不存在时返回空集合且不产生诊断。</summary>
    public static UserBlockElementsFile LoadFile(string elementsFilePath)
        => UserBlockElementsReader.LoadFile(elementsFilePath);

    /// <summary>解析定义 XML 文本；任何损坏都转成诊断，不抛异常。</summary>
    public static UserBlockElementsFile Deserialize(string? xml)
        => UserBlockElementsReader.Deserialize(xml);
}
