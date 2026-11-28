using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;

namespace CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax;

/// <summary>结构部件上的一条显式属性绑定：输出属性名 + 固定取值来源 + 可选安全策略。</summary>
public sealed record UserBlockPartAttribute(string Name, string Source, string? Policy = null);
