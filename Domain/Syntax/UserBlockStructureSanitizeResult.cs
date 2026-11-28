using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;

namespace CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax;

/// <summary>结构净化结果：净化后的结构与过程中被拒绝的项。</summary>
public sealed record UserBlockStructureSanitizeResult(
    UserBlockStructure Structure,
    IReadOnlyList<UserBlockStructureIssue> Issues)
{
    public static UserBlockStructureSanitizeResult Empty { get; } =
        new(UserBlockStructure.Empty, Array.Empty<UserBlockStructureIssue>());
}
