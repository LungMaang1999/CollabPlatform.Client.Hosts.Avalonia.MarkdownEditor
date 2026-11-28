using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;

namespace CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax;

/// <summary>结构校验产生的一条问题；由序列化层翻译成诊断，渲染层静默消费。</summary>
public sealed record UserBlockStructureIssue(string Code, string Message);
