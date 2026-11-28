using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Application.Abstractions.Diagnostics;
using System.Globalization;
using System.Net;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Domain.Syntax.Factories;
using CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.SyntaxTakeover;
using System.Text;
using System.Text.RegularExpressions;
using Markdig.Extensions.Footnotes;
using Markdig.Extensions.Mathematics;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Extensions.Yaml;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace CollabPlatform.Client.Hosts.Avalonia.MarkdownEditor.Infrastructure.Parsing;

public sealed partial class MarkdigToNodeConverter
{
    /// <summary>
    /// 把雷达图围栏转为 Radar 容器节点：表格原文存于 node.Text，开围栏选项落属性，
    /// 渲染时再解析表格并生成内联 SVG（与二维码同思路，不拆子节点）。
    /// </summary>
    private MarkdownNode BuildRadar(RadarBlock radarBlock, SourceRange range)
    {
        var radar = _nodeFactory.Create(
            NodeType.Radar,
            NodeCategory.Block,
            text: radarBlock.Lines.ToString().TrimEnd('\r', '\n'),
            range: range);

        var info = radarBlock.Options;
        if (info.Title.Length > 0)
        {
            radar.SetDerivedAttribute("radar-title", info.Title);
        }
        if (info.ShowLabels)
        {
            radar.SetDerivedAttribute("radar-labels", "show");
        }
        if (info.MaxScale is double maxScale)
        {
            radar.SetDerivedAttribute("radar-scale", "max:" + maxScale.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        if (!info.ShowLegend)
        {
            radar.SetDerivedAttribute("radar-legend", "hide");
        }
        if (info.FillOpacity != RadarMarker.DefaultFillOpacity)
        {
            radar.SetDerivedAttribute("radar-fill", info.FillOpacity.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        if (!string.Equals(info.Size, RadarMarker.SizeMedium, StringComparison.Ordinal))
        {
            radar.SetDerivedAttribute("radar-size", info.Size);
        }

        return radar;
    }

    /// <summary>
    /// 把时间线围栏展开为 Timeline + TimelineItem 虚拟节点序列：@@ 行解析为
    /// 时间/标签/侧别属性，节点正文递归走完整 Markdown 管线，局部坐标平移到全文。
    /// </summary>
    private MarkdownNode BuildTimeline(
        TimelineBlock timelineBlock,
        SourceRange range,
        ICollection<DiagnosticMessage> diagnostics)
    {
        var timeline = _nodeFactory.Create(
            NodeType.Timeline,
            NodeCategory.Block,
            text: timelineBlock.Lines.ToString().TrimEnd('\r', '\n'),
            range: range);

        // 条目切分由 parser 侧完成（TimelineBlock.Items），转换器只消费切片。
        var records = timelineBlock.Items.ToList();

        // 默认即中轴双列：侧别缺省的节点按序左右交替，与属性面板“自动”一致。
        timeline.SetDerivedAttribute("timeline-layout", "axis");

        // 开围栏选项：line=solid|dashed、gap=2..24（仅虚线时落属性）、sort=asc|desc
        var fenceInfo = TimelineMarker.ParseFenceInfo(timelineBlock.Info);
        if (fenceInfo.LineStyle == TimelineMarker.LineDashed)
        {
            timeline.SetDerivedAttribute("timeline-line", TimelineMarker.LineDashed);
            if (fenceInfo.Gap is int gap)
            {
                timeline.SetDerivedAttribute("timeline-gap", gap.ToString());
            }
        }

        // 排序：仅当显式设置 sort=asc|desc 时按时间排序；缺省保持源码顺序（向后兼容）。
        // 时间能解析为日期则按日期排序，解析失败的节点排在末尾并保持源码相对顺序（稳定排序）。
        var sortDesc = string.Equals(fenceInfo.Sort, TimelineMarker.SortDesc, StringComparison.OrdinalIgnoreCase);
        var sortAsc = string.Equals(fenceInfo.Sort, TimelineMarker.SortAsc, StringComparison.OrdinalIgnoreCase);
        if (sortDesc)
        {
            timeline.SetDerivedAttribute("timeline-sort", TimelineMarker.SortDesc);
            records = SortTimelineRecords(records, sortDesc: true);
        }
        else if (sortAsc)
        {
            timeline.SetDerivedAttribute("timeline-sort", TimelineMarker.SortAsc);
            records = SortTimelineRecords(records, sortDesc: false);
        }

        for (var index = 0; index < records.Count; index++)
        {
            var record = records[index];
            var effectiveSide = record.Info.Side ?? (index % 2 == 0 ? "right" : "left");

            var item = _nodeFactory.Create(
                NodeType.TimelineItem,
                NodeCategory.Container,
                text: record.Info.Time,
                range: record.Range);
            item.IsSynthetic = true;
            item.RawMarkdown = record.RawMarkdown;
            item.SetDerivedAttribute("timeline-time", record.Info.Time);
            if (record.Info.Tags.Count > 0)
            {
                item.SetDerivedAttribute("timeline-tags", TimelineMarker.JoinTags(record.Info.Tags));
            }
            if (record.Info.Side is not null)
            {
                item.SetDerivedAttribute("timeline-side", record.Info.Side);
            }
            item.SetDerivedAttribute("timeline-side-effective", effectiveSide);

            if (record.BodyLength > 0)
            {
                // 正文切片与再解析是解析侧产物（TimelineBodyResolver），这里只消费。
                var body = timelineBlock.GetBody(record)
                    ?? throw new InvalidOperationException("时间线条目正文未在解析侧展开。");
                if (body.Error is not null)
                {
                    // 保持旧顺序：正文解析失败时所属时间线块整体失败。
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(body.Error).Throw();
                }

                var bodyNodes = ConvertBlocks(body.Document!, diagnostics, body.Text!);

                // 正文子树坐标相对节点正文切片，统一平移到全文。
                var bodyLineDelta = record.BodyStartLine - 1;
                foreach (var bodyNode in bodyNodes)
                {
                    ShiftTimelineBodyRange(bodyNode, record.BodyStart, bodyLineDelta);
                    item.AddChild(bodyNode);
                }
            }

            timeline.AddChild(item);
        }

        return timeline;
    }

    /// <summary>
    /// 按时间节点排序：desc 时按日期从晚到早，否则从早到晚。
    /// 时间无法解析为日期的节点统一排到末尾，保持源码相对顺序（LINQ OrderBy 稳定排序）。
    /// </summary>
    private static List<TimelineItemSlice> SortTimelineRecords(List<TimelineItemSlice> records, bool sortDesc)
    {
        if (records.Count <= 1)
        {
            return records;
        }

        // asc：可解析的按日期升序，不可解析的 DateTime.MaxValue 沉底；
        // desc：可解析的按日期降序，不可解析的 DateTime.MinValue 沉底。
        return sortDesc
            ? records
                .OrderByDescending(r => TryParseTimelineDate(r.Info.Time) ?? DateTime.MinValue)
                .ToList()
            : records
                .OrderBy(r => TryParseTimelineDate(r.Info.Time) ?? DateTime.MaxValue)
                .ToList();
    }

    private static DateTime? TryParseTimelineDate(string? time)
    {
        if (string.IsNullOrWhiteSpace(time))
        {
            return null;
        }

        return DateTime.TryParse(time.Trim(),
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeLocal,
            out var date)
            ? date
            : null;
    }

    // 时间线节点正文子树在正文切片内是局部坐标，统一平移为全文坐标。
    private static void ShiftTimelineBodyRange(MarkdownNode node, int offsetDelta, int lineDelta)
    {
        var current = node.Range;
        var hasRange = current.StartOffset != 0 || current.Length != 0 || current.StartLine > 1;
        if (hasRange)
        {
            node.Range = new SourceRange
            {
                StartOffset = current.StartOffset + offsetDelta,
                Length = current.Length,
                StartLine = current.StartLine + lineDelta,
                StartColumn = current.StartColumn,
                EndLine = current.EndLine + lineDelta,
                EndColumn = current.EndColumn
            };
        }

        foreach (var child in node.Children)
        {
            ShiftTimelineBodyRange(child, offsetDelta, lineDelta);
        }
    }

    /// <summary>
    /// 按 parser 侧给出的诗体切片建虚拟子部件（标题/作者/朝代/体裁 +
    /// 诗句组/诗句 + 出处/说明）。子节点 IsSynthetic、共享古诗块源码区间，
    /// 仅承载各自 LocalStyle；切分规则已移出转换器。
    /// </summary>
    private void ApplyPoemLayout(MarkdownNode poemNode, PoemLayout layout)
    {
        MarkdownNode CreatePart(NodeType type, NodeCategory category, string text, SourceRange range)
        {
            var part = _nodeFactory.Create(type, category, text: text, range: range);
            part.IsSynthetic = true;
            return part;
        }

        foreach (var field in layout.Header)
        {
            poemNode.AddChild(CreatePart(MapPoemField(field.Kind), NodeCategory.Inline, field.Text, field.Range));
        }

        foreach (var stanza in layout.Stanzas)
        {
            var stanzaNode = CreatePart(NodeType.PoemStanza, NodeCategory.Container, string.Empty, stanza.Range);
            poemNode.AddChild(stanzaNode);
            foreach (var line in stanza.Lines)
            {
                stanzaNode.AddChild(CreatePart(NodeType.PoemLine, NodeCategory.Inline, line.Text, line.Range));
            }
        }

        foreach (var field in layout.Footer)
        {
            poemNode.AddChild(CreatePart(MapPoemField(field.Kind), NodeCategory.Inline, field.Text, field.Range));
        }
    }

    private static NodeType MapPoemField(PoemFieldKind kind) => kind switch
    {
        PoemFieldKind.Title => NodeType.PoemTitle,
        PoemFieldKind.Author => NodeType.PoemAuthor,
        PoemFieldKind.Dynasty => NodeType.PoemDynasty,
        PoemFieldKind.Form => NodeType.PoemForm,
        PoemFieldKind.Source => NodeType.PoemSource,
        _ => NodeType.PoemNote
    };

    // ── 脚注标签 / slug ──────────────────────────────────────────────

    // Markdig 的 Footnote.Label 带前导 '^'（如 "^42"），去掉它得到用户
    // 原始标签，作为正文角标与脚注列表共同显示的文本。
}
