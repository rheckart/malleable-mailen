using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using AwAUI.Imaging;
using AwAUI.Shadcn;
using AwAUI.UI;
using Mailien.Intelligence;
using UIText = AwAUI.UI.Text;

namespace Mailien.Desktop.Components;

public sealed class HtmlEmailView : Component
{
    static readonly ConcurrentDictionary<string, (ImageSource Source, int Width, int Height)?> DataImageCache = new(StringComparer.Ordinal);

    string? lastHtml;
    IReadOnlyList<HtmlEmailNode> cachedAst = [];
    readonly HashSet<int> expandedQuotes = [];
    readonly HashSet<string> requestedUrls = [with(StringComparer.Ordinal)];
    int quoteCounter;
    bool unmounted;

    public string Html { get; set; } = string.Empty;
    public IReadOnlyList<HtmlEmailNode>? PreParsedAst { get; set; }
    public bool PaperSurface { get; set; } = true;
    public EmailImageLoader? ImageLoader { get; set; }
    public Action<string>? OnOpenLink { get; set; }

    protected override void OnUnmount() => unmounted = true;

    protected override bool PropsEqual(Component other) => other is HtmlEmailView o
            && string.Equals(Html, o.Html, StringComparison.Ordinal)
            && PaperSurface == o.PaperSurface
            && ReferenceEquals(ImageLoader, o.ImageLoader)
            && ReferenceEquals(PreParsedAst, o.PreParsedAst);

    protected override void AdoptProps(Component other)
    {
        if (other is not HtmlEmailView o)
            return;
        bool htmlChanged = !string.Equals(Html, o.Html, StringComparison.Ordinal);
        Html = o.Html;
        PreParsedAst = o.PreParsedAst;
        PaperSurface = o.PaperSurface;
        ImageLoader = o.ImageLoader;
        OnOpenLink = o.OnOpenLink;
        if (htmlChanged)
        {
            expandedQuotes.Clear();
            requestedUrls.Clear();
        }
    }

    protected override Node Build()
    {
        if (!string.Equals(lastHtml, Html, StringComparison.Ordinal))
        {
            lastHtml = Html;
            cachedAst = PreParsedAst ?? HtmlEmailDocumentParser.Parse(Html);
        }

        quoteCounter = 0;
        var children = RenderNodeList(cachedAst);

        return new Div
        {
            Class = PaperSurface ? "mln-aw-html-surface" : "mln-aw-html-surface dark",
            Children = [.. children]
        };
    }

    List<Node> RenderNodeList(IReadOnlyList<HtmlEmailNode> nodes, HtmlStyleInfo? parentStyle = null)
    {
        var output = new List<Node>();
        var inlineBuffer = new List<HtmlEmailNode>();

        void FlushInline()
        {
            if (inlineBuffer.Count == 0)
                return;

            // Skip whitespace-only standalone buffered runs.
            bool hasVisible = inlineBuffer.Any(n =>
                n is HtmlLinkNode or HtmlImageNode
                || (n is HtmlTextRunNode r && !string.IsNullOrWhiteSpace(r.Text)));
            if (hasVisible)
                output.Add(BuildParagraphFromInline(inlineBuffer, parentStyle));
            inlineBuffer.Clear();
        }

        foreach (var node in nodes)
        {
            if (IsInlineNode(node))
            {
                inlineBuffer.Add(node);
            }
            else
            {
                FlushInline();
                if (RenderBlockNode(node) is { } rendered)
                    output.Add(rendered);
            }
        }

        FlushInline();
        return output;
    }

    Node? RenderBlockNode(HtmlEmailNode node)
    {
        switch (node)
        {
            case HtmlContainerNode c:
            {
                var div = new Div
                {
                    Class = c.Style.ShrinkBox ? "mln-aw-html-block mln-aw-html-shrink" : "mln-aw-html-block",
                    Children = [.. RenderNodeList(c.Children, c.Style)]
                };
                string css = BuildBlockStyle(c.Style, PaperSurface);
                if (css.Length > 0)
                    div.Style = css;
                return div;
            }

            case HtmlHeadingNode h:
            {
                    int level = Math.Clamp(h.Level, 1, 6);
                return BuildMixedFlow(h.Children, $"mln-aw-html-h{level}", h.Style);
            }

            case HtmlParagraphNode p:
                return BuildMixedFlow(p.Children, "mln-aw-html-p", p.Style);

            case HtmlListNode list:
            {
                var items = new List<Node>(list.Items.Count);
                for (int i = 0; i < list.Items.Count; i++)
                {
                    string marker = list.Ordered
                        ? $"{(i + 1).ToString(CultureInfo.InvariantCulture)}."
                        : "•";
                    var itemStyle = list.Items[i].Style;
                    string markerCss = BuildListMarkerStyle(itemStyle, list.Style, PaperSurface);
                    var markerNode = new Div
                    {
                        Class = "mln-aw-html-li-marker",
                        Children = [with([new UIText(marker)])]
                    };
                    if (markerCss.Length > 0)
                        markerNode.Style = markerCss;
                    var liBody = new Div
                    {
                        Class = "mln-aw-html-li-body",
                        Children = [.. RenderNodeList(list.Items[i].Children, itemStyle)]
                    };
                    items.Add(new Div
                    {
                        Class = "mln-aw-html-li",
                        Children = [with([markerNode, liBody])]
                    });
                }

                var listDiv = new Div
                {
                    Class = "mln-aw-html-list",
                    Children = [.. items]
                };
                if (list.Style.HasBoxStyle)
                {
                    var effectiveListStyle = list.Style.HasPadding && list.Style.PaddingLeftPx is null or 0
                        ? list.Style with { PaddingLeftPx = 14 }
                        : list.Style;
                    string listCss = BuildBlockStyle(effectiveListStyle, PaperSurface);
                    if (listCss.Length > 0)
                        listDiv.Style = listCss;
                }
                return listDiv;
            }

            case HtmlBlockquoteNode q:
            {
                if (q.IsTopLevelQuote)
                {
                        int quoteId = quoteCounter++;
                        bool isExpanded = expandedQuotes.Contains(quoteId);
                    var toggleBtn = UiHelpers.Btn(
                        isExpanded ? "Hide quoted text" : "Show quoted text",
                        () =>
                        {
                            if (!expandedQuotes.Add(quoteId))
                                _ = expandedQuotes.Remove(quoteId);
                            Invalidate();
                        },
                        ButtonVariant.Ghost,
                        ButtonSize.Xs);

                            return !isExpanded
                            ? toggleBtn
                            : new Div
                    {
                        Class = "mln-aw-html-block",
                        Children = new NodeList([
                            toggleBtn,
                            new Div
                            {
                                Class = "mln-aw-html-quote",
                                Children = new NodeList(RenderNodeList(q.Children))
                            }
                        ])
                    };
                    }

                    return new Div
                {
                    Class = "mln-aw-html-quote",
                    Children = [.. RenderNodeList(q.Children)]
                    };
            }

            case HtmlCodeBlockNode code:
                return new Div
                {
                    Class = "mln-aw-html-code",
                    Children = [with([new UIText(code.Text)])]
                };

            case HtmlRuleNode:
                return new Div { Class = "mln-aw-html-hr" };

            case HtmlTableNode table:
            {
                string tableClass = table.IsDataTable ? "mln-aw-html-table" : "mln-aw-html-layout-table";
                string rowClass = table.IsDataTable ? "mln-aw-html-tr" : "mln-aw-html-layout-tr";
                string tdClass = table.IsDataTable ? "mln-aw-html-td" : "mln-aw-html-layout-td";

                var rowNodes = new List<Node>(table.Rows.Count);
                foreach (var row in table.Rows)
                {
                    string effectiveRowClass = rowClass;
                    string rowStyle = string.Empty;
                    if (!table.IsDataTable)
                    {
                        if (table.IsCompactInlineRow)
                        {
                            effectiveRowClass = "mln-aw-html-layout-tr mln-aw-html-compact-row";
                            if (table.Style.CenterBox || string.Equals(table.Style.TextAlign, "center", StringComparison.OrdinalIgnoreCase))
                                rowStyle = "justify-content:center;";
                            else if (string.Equals(table.Style.TextAlign, "right", StringComparison.OrdinalIgnoreCase))
                                rowStyle = "justify-content:flex-end;";
                        }
                        else if (row.Cells.Count > 1 && row.Cells[0].ShrinkToFit)
                        {
                            bool hasBuiltInGap = row.Cells[0].Style.PaddingRightPx is >= 4 || row.Cells[0].WidthPx is >= 16;
                            effectiveRowClass = hasBuiltInGap
                                ? "mln-aw-html-layout-tr mln-aw-html-layout-tr-flush"
                                : "mln-aw-html-layout-tr mln-aw-html-layout-tr-tight";
                        }
                    }

                    var cellNodes = new List<Node>(row.Cells.Count);
                    foreach (var cell in row.Cells)
                    {
                        string cellClass = table.IsDataTable && cell.IsHeader ? "mln-aw-html-th" : tdClass;
                        if (!table.IsDataTable && cell.ShrinkToFit)
                        {
                            cellClass += " mln-aw-html-layout-td-shrink";
                            if (cell.WidthPx is null)
                                cellClass += " mln-aw-html-layout-td-nowrap";
                        }

                        var cellDiv = new Div
                        {
                            Class = cellClass,
                            Children = [.. RenderNodeList(cell.Children, cell.Style)]
                        };
                        string cellStyle = BuildCellStyle(cell, table.IsDataTable, row.Cells.Count, PaperSurface);
                        if (cellStyle.Length > 0)
                            cellDiv.Style = cellStyle;
                        cellNodes.Add(cellDiv);
                    }

                    var rowDiv = new Div
                    {
                        Class = effectiveRowClass,
                        Children = [.. cellNodes]
                    };
                    if (rowStyle.Length > 0)
                        rowDiv.Style = rowStyle;
                    rowNodes.Add(rowDiv);
                }

                var tableDiv = new Div
                {
                    Class = tableClass,
                    Children = [.. rowNodes]
                };
                string tableCss = BuildBlockStyle(table.Style, PaperSurface);
                if (tableCss.Length > 0)
                    tableDiv.Style = tableCss;
                return tableDiv;
            }

            case HtmlImageNode img:
                return RenderImage(img);

            case HtmlLinkNode link:
                return RenderLinkBlock(link);

            case HtmlTextRunNode run:
                return BuildParagraphFromInline([run]);

            case HtmlLineBreakNode:
                return new Div();

            default:
                return null;
        }
    }

    Node BuildMixedFlow(IReadOnlyList<HtmlEmailNode> children, string className, HtmlStyleInfo style)
    {
        if (children.All(IsInlineNode))
        {
            var p = BuildParagraphFromInline(children, style);
            p.Class = className;
            string blockCss = BuildBlockStyle(style, PaperSurface) + BuildParagraphTypographyStyle(children, style);
            if (blockCss.Length > 0)
                p.Style = blockCss;
            return p;
        }

        var container = new Div
        {
            Class = className,
            Children = [.. RenderNodeList(children, style)]
        };
        string css = BuildBlockStyle(style, PaperSurface);
        if (css.Length > 0)
            container.Style = css;
        return container;
    }

    Paragraph BuildParagraphFromInline(IReadOnlyList<HtmlEmailNode> nodes, HtmlStyleInfo? parentStyle = null)
    {
        var inlines = new List<Node>();
        foreach (var node in nodes)
            AppendInlineNode(inlines, node);

        var p = new Paragraph
        {
            Class = "mln-aw-html-p",
            Children = [.. inlines]
        };

        var sb = new StringBuilder();
        string? align = parentStyle?.TextAlign ?? FindInlineTextAlign(nodes);
        if (!string.IsNullOrWhiteSpace(align))
            _ = sb.Append("text-align:").Append(align).Append(';');
        _ = sb.Append(BuildParagraphTypographyStyle(nodes, parentStyle));
        if (sb.Length > 0)
            p.Style = sb.ToString();
        return p;
    }

    static string? FindInlineTextAlign(IReadOnlyList<HtmlEmailNode> nodes)
    {
        foreach (var node in nodes)
        {
            string? align = node switch
            {
                HtmlTextRunNode r when !string.IsNullOrWhiteSpace(r.Text) => r.Style.TextAlign,
                HtmlLinkNode l => l.Style.TextAlign ?? FindInlineTextAlign(l.Children),
                HtmlContainerNode c => c.Style.TextAlign ?? FindInlineTextAlign(c.Children),
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(align))
                return align;
        }
        return null;
    }

    static string BuildParagraphTypographyStyle(IReadOnlyList<HtmlEmailNode> nodes, HtmlStyleInfo? parentStyle)
    {
        double maxFont = parentStyle?.FontSizePx ?? 0;
        CollectMaxFontSize(nodes, ref maxFont);
        if (maxFont < 18)
            return string.Empty;

        string lh = maxFont >= 24 ? "1.22" : "1.3";
        return $"font-size:{Math.Round(maxFont, 1).ToString(CultureInfo.InvariantCulture)}px;line-height:{lh};";
    }

    static void CollectMaxFontSize(IReadOnlyList<HtmlEmailNode> nodes, ref double maxFont)
    {
        foreach (var node in nodes)
        {
            switch (node)
            {
                case HtmlTextRunNode r when !string.IsNullOrWhiteSpace(r.Text) && r.Style.FontSizePx is { } px && px > maxFont:
                    maxFont = px;
                    break;
                case HtmlLinkNode l:
                    if (l.Style.FontSizePx is { } lpx && lpx > maxFont)
                        maxFont = lpx;
                    CollectMaxFontSize(l.Children, ref maxFont);
                    break;
                case HtmlContainerNode c:
                    if (c.Style.FontSizePx is { } cpx && cpx > maxFont)
                        maxFont = cpx;
                    CollectMaxFontSize(c.Children, ref maxFont);
                    break;
                default:
                    break;
            }
        }
    }

    void AppendInlineNode(List<Node> target, HtmlEmailNode node)
    {
        switch (node)
        {
            case HtmlTextRunNode run:
                {
                    string css = BuildInlineStyle(run.Style, PaperSurface);
                    if (css.Length == 0)
                    {
                        target.Add(new UIText(run.Text));
                    }
                    else
                    {
                        target.Add(new Span
                        {
                            Style = css,
                            Children = [with([new UIText(run.Text)])]
                        });
                    }
                    break;
                }

            case HtmlLineBreakNode:
                target.Add(new UIText("\n"));
                break;

            case HtmlLinkNode link:
                {
                    var linkChildren = new List<Node>();
                    foreach (var child in link.Children)
                        AppendInlineNode(linkChildren, child);
                    var span = new Span
                    {
                        Class = "mln-aw-html-link",
                        OnClick = _ => OnOpenLink?.Invoke(link.Href),
                        Children = [.. linkChildren]
                    };
                    string css = BuildInlineStyle(link.Style, PaperSurface);
                    if (css.Length > 0)
                        span.Style = css;
                    target.Add(span);
                    break;
                }

            case HtmlContainerNode c:
                foreach (var child in c.Children)
                    AppendInlineNode(target, child);
                break;
            default:
                break;
        }
    }

    Node RenderLinkBlock(HtmlLinkNode link)
    {
        if (IsInlineOnly(link.Children))
        {
            return BuildParagraphFromInline([link], link.Style);
        }

        var div = new Div
        {
            Class = "mln-aw-html-link-block",
            OnClick = _ => OnOpenLink?.Invoke(link.Href),
            Children = [.. RenderNodeList(link.Children, link.Style)]
        };
        string css = BuildBlockStyle(link.Style, PaperSurface);
        if (css.Length > 0)
            div.Style = css;
        return div;
    }

    Node? RenderImage(HtmlImageNode img)
    {
        if (!string.IsNullOrWhiteSpace(img.BlockedSrc) && string.IsNullOrWhiteSpace(img.Src))
            return BuildImagePlaceholder(img.Alt, "Image");

        if (string.IsNullOrWhiteSpace(img.Src))
            return null;

        if (img.Src.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
            && !img.Src.StartsWith("data:image/svg", StringComparison.OrdinalIgnoreCase))
        {
            var decoded = TryDecodeDataImage(img.Src);
            return decoded is null
                ? BuildImagePlaceholder(img.Alt, "Image")
                : BuildImageNode(decoded.Value.Source, img, decoded.Value.Width, decoded.Value.Height);
        }

        if (img.Src.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || img.Src.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var loader = ImageLoader;
            if (loader is null)
                return BuildImagePlaceholder(img.Alt, "Image");

            var state = loader.TryGet(img.Src);
            if (state.Succeeded && state.Source is not null)
                return BuildImageNode(state.Source, img, state.NaturalWidth, state.NaturalHeight);

            if (!state.IsCompleted)
            {
                if (requestedUrls.Add(img.Src))
                    _ = FetchRemoteImageAsync(loader, img.Src);
                return BuildImagePlaceholder(img.Alt, "Loading");
            }

            return BuildImagePlaceholder(img.Alt, "Image");
        }

        return BuildImagePlaceholder(img.Alt, "Image");
    }

    async Task FetchRemoteImageAsync(EmailImageLoader loader, string url)
    {
        _ = await loader.LoadAsync(url).ConfigureAwait(false);
        MailienAwAuiHost.PostToUi(Root, () =>
        {
            if (!unmounted)
                Invalidate();
        });
    }

    static Span? BuildImagePlaceholder(string alt, string prefix)
    {
        if (string.IsNullOrWhiteSpace(alt))
            return null;

        string label = prefix == "Loading" ? $"Loading: {alt}" : $"[Image: {alt}]";
        return new Span
        {
            Class = "mln-aw-html-img-placeholder",
            Children = [with([new UIText(label)])]
        };
    }

    static Image BuildImageNode(ImageSource source, HtmlImageNode img, int naturalWidth, int naturalHeight)
    {
        var node = new Image
        {
            Source = source,
            Alt = img.Alt,
            Class = "mln-aw-html-img"
        };

        bool hasNatural = naturalWidth > 0 && naturalHeight > 0;
        var sb = new StringBuilder("object-fit:contain;");
        if (img.Style.CenterBox || string.Equals(img.Style.TextAlign, "center", StringComparison.OrdinalIgnoreCase))
            _ = sb.Append("align-self:center;");
        else if (string.Equals(img.Style.TextAlign, "right", StringComparison.OrdinalIgnoreCase))
            _ = sb.Append("align-self:flex-end;");
        else
            _ = sb.Append("align-self:flex-start;");

        if (img.Width is > 0 && img.Height is > 0 && img.Width <= 200 && img.Height <= 200)
        {
            _ = sb.Append("width:").Append(img.Width.Value.ToString(CultureInfo.InvariantCulture))
              .Append("px;height:").Append(img.Height.Value.ToString(CultureInfo.InvariantCulture))
              .Append("px;max-width:100%;");
        }
        else if (img.Width is > 0 and <= 680)
        {
            _ = sb.Append("width:").Append(img.Width.Value.ToString(CultureInfo.InvariantCulture))
              .Append("px;max-width:100%;height:auto;");
            if (hasNatural)
            {
                _ = sb.Append("aspect-ratio:").Append(naturalWidth.ToString(CultureInfo.InvariantCulture))
                  .Append('/').Append(naturalHeight.ToString(CultureInfo.InvariantCulture)).Append(';');
            }
        }
        else if (img.Height is > 0 and <= 400)
        {
            if (hasNatural)
            {
                int scaledW = Math.Max(1, (int)Math.Round(img.Height.Value * ((double)naturalWidth / naturalHeight)));
                _ = sb.Append("width:").Append(scaledW.ToString(CultureInfo.InvariantCulture))
                  .Append("px;max-width:100%;height:auto;aspect-ratio:")
                  .Append(naturalWidth.ToString(CultureInfo.InvariantCulture)).Append('/')
                  .Append(naturalHeight.ToString(CultureInfo.InvariantCulture)).Append(';');
            }
            else
            {
                _ = sb.Append("width:auto;max-width:100%;height:")
                  .Append(img.Height.Value.ToString(CultureInfo.InvariantCulture)).Append("px;");
            }
        }
        else if (hasNatural)
        {
            // Explicit aspect-ratio ensures AwAUI recomputes height proportionally when wide/high-DPI
            // product photos (e.g. 1200x1200) are constrained into narrower email columns.
            if (naturalWidth <= 260)
            {
                _ = sb.Append("width:").Append(naturalWidth.ToString(CultureInfo.InvariantCulture))
                  .Append("px;max-width:100%;height:auto;");
            }
            else
            {
                _ = sb.Append("width:100%;max-width:")
                  .Append(Math.Min(naturalWidth, 720).ToString(CultureInfo.InvariantCulture))
                  .Append("px;height:auto;");
            }
            _ = sb.Append("aspect-ratio:").Append(naturalWidth.ToString(CultureInfo.InvariantCulture))
              .Append('/').Append(naturalHeight.ToString(CultureInfo.InvariantCulture)).Append(';');
        }
        else
        {
            _ = sb.Append("width:100%;max-width:100%;height:auto;");
        }

        node.Style = sb.ToString();
        return node;
    }

    static (ImageSource Source, int Width, int Height)? TryDecodeDataImage(string dataUri)
    {
        int comma = dataUri.IndexOf(',');
        if (comma <= 0)
            return null;

        string header = dataUri[..comma];
        if (!header.Contains(";base64", StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            string base64 = dataUri[(comma + 1)..];
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(base64)));
            if (DataImageCache.TryGetValue(hash, out var cached))
                return cached;

            if (DataImageCache.Count > 256)
                DataImageCache.Clear();

            byte[] bytes = Convert.FromBase64String(base64);
            if (bytes.Length == 0 || ImageDecoder.DetectFormat(bytes) == ImageFormat.Unknown)
            {
                DataImageCache[hash] = null;
                return null;
            }
            _ = EmailImageLoader.TryReadImageDimensions(bytes, out int w, out int h);
            (ImageSource Source, int Width, int Height)? decoded = (ImageSource.FromBytes(bytes, $"email-img-{hash}"), w, h);
            DataImageCache[hash] = decoded;
            return decoded;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    static bool IsInlineNode(HtmlEmailNode node) =>
        node is HtmlTextRunNode or HtmlLineBreakNode
        || (node is HtmlLinkNode link && IsInlineOnly(link.Children));

    static bool IsInlineOnly(IReadOnlyList<HtmlEmailNode> nodes) =>
        nodes.All(n =>
            n is HtmlTextRunNode or HtmlLineBreakNode
            || (n is HtmlContainerNode c && IsInlineOnly(c.Children))
            || (n is HtmlLinkNode l && IsInlineOnly(l.Children)));

    static string BuildInlineStyle(HtmlStyleInfo style, bool paperSurface)
    {
        if (style.IsEmpty)
            return string.Empty;

        var sb = new StringBuilder();
        if (paperSurface && !string.IsNullOrWhiteSpace(style.Color))
            _ = sb.Append("color:").Append(style.Color).Append(';');
        if (paperSurface && !string.IsNullOrWhiteSpace(style.BackgroundColor))
            _ = sb.Append("background-color:").Append(style.BackgroundColor).Append(';');
        if (style.Bold)
            _ = sb.Append("font-weight:700;");
        if (style.Italic)
            _ = sb.Append("font-style:italic;");
        if (style.Underline && style.Strike)
            _ = sb.Append("text-decoration:underline line-through;");
        else if (style.Underline)
            _ = sb.Append("text-decoration:underline;");
        else if (style.Strike)
            _ = sb.Append("text-decoration:line-through;");
        else if (style.UnderlineNone)
            _ = sb.Append("text-decoration:none;");
        if (!string.IsNullOrWhiteSpace(style.TextTransform))
            _ = sb.Append("text-transform:").Append(style.TextTransform).Append(';');
        if (style.Monospace)
            _ = sb.Append("font-family:ui-monospace,SFMono-Regular,Menlo,Monaco,Consolas,monospace;");
        if (style.FontSizePx is { } px)
        {
            _ = sb.Append("font-size:").Append(Math.Round(px, 1).ToString(CultureInfo.InvariantCulture)).Append("px;");
            if (px >= 22)
                _ = sb.Append("line-height:1.25;");
        }
        return sb.ToString();
    }

    static string BuildBlockStyle(HtmlStyleInfo style, bool paperSurface)
    {
        var sb = new StringBuilder();
        if (paperSurface && !string.IsNullOrWhiteSpace(style.BackgroundColor))
            _ = sb.Append("background-color:").Append(style.BackgroundColor).Append(';');
        if (style.HasPadding)
        {
            _ = sb.Append("padding:")
              .Append((style.PaddingTopPx ?? 0).ToString(CultureInfo.InvariantCulture)).Append("px ")
              .Append((style.PaddingRightPx ?? 0).ToString(CultureInfo.InvariantCulture)).Append("px ")
              .Append((style.PaddingBottomPx ?? 0).ToString(CultureInfo.InvariantCulture)).Append("px ")
              .Append((style.PaddingLeftPx ?? 0).ToString(CultureInfo.InvariantCulture)).Append("px;");
        }
        if (style.BorderRadiusPx is > 0)
            _ = sb.Append("border-radius:").Append(style.BorderRadiusPx.Value.ToString(CultureInfo.InvariantCulture)).Append("px;");
        if (style.MaxWidthPx is > 0)
            _ = sb.Append("max-width:").Append(style.MaxWidthPx.Value.ToString(CultureInfo.InvariantCulture)).Append("px;");
        if (style.CenterBox)
            _ = sb.Append("align-self:center;");
        if (!string.IsNullOrWhiteSpace(style.TextAlign))
        {
            _ = sb.Append("text-align:").Append(style.TextAlign).Append(';');
            if (string.Equals(style.TextAlign, "center", StringComparison.OrdinalIgnoreCase))
                _ = sb.Append("align-items:center;");
            else if (string.Equals(style.TextAlign, "right", StringComparison.OrdinalIgnoreCase))
                _ = sb.Append("align-items:flex-end;");
            else if (string.Equals(style.TextAlign, "left", StringComparison.OrdinalIgnoreCase))
                _ = sb.Append("align-items:flex-start;");
        }
        return sb.ToString();
    }

    static string BuildListMarkerStyle(HtmlStyleInfo itemStyle, HtmlStyleInfo listStyle, bool paperSurface)
    {
        var sb = new StringBuilder();
        string? color = paperSurface ? (itemStyle.Color ?? listStyle.Color) : null;
        if (!string.IsNullOrWhiteSpace(color))
            _ = sb.Append("color:").Append(color).Append(';');
        double? fontSize = itemStyle.FontSizePx ?? listStyle.FontSizePx;
        if (fontSize is { } px)
            _ = sb.Append("font-size:").Append(Math.Round(px, 1).ToString(CultureInfo.InvariantCulture)).Append("px;");
        return sb.ToString();
    }

    static string BuildCellStyle(HtmlTableCellNode cell, bool isDataTable, int rowCellCount, bool paperSurface)
    {
        var sb = new StringBuilder(BuildBlockStyle(cell.Style, paperSurface));
        if (!isDataTable && rowCellCount > 1 && cell.ShrinkToFit)
        {
            if (cell.WidthPx is > 0 and <= 160)
                _ = sb.Append("flex:0 0 auto;width:").Append(cell.WidthPx.Value.ToString(CultureInfo.InvariantCulture)).Append("px;");
            else
                _ = sb.Append("flex:0 0 auto;width:auto;");
        }
        else if (!isDataTable && rowCellCount > 1 && cell.WidthPx is > 0 and <= 96)
        {
            _ = sb.Append("flex:0 0 auto;width:").Append(cell.WidthPx.Value.ToString(CultureInfo.InvariantCulture)).Append("px;");
        }
        else if (cell.ColSpan > 1)
        {
            _ = sb.Append("flex:").Append(cell.ColSpan.ToString(CultureInfo.InvariantCulture)).Append(" 1 0;");
        }
        return sb.ToString();
    }

    public static bool TryOpenExternalUrl(string? rawUrl, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            error = "Empty URL.";
            return false;
        }

        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri)
            || (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                && !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
                && !uri.Scheme.Equals("mailto", StringComparison.OrdinalIgnoreCase)))
        {
            error = "Only http, https, and mailto links can be opened.";
            return false;
        }

        try
        {
            ProcessStartInfo psi;
            if (OperatingSystem.IsLinux())
            {
                psi = new ProcessStartInfo
                {
                    FileName = "xdg-open",
                    UseShellExecute = false
                };
                psi.ArgumentList.Add(uri.AbsoluteUri);
            }
            else if (OperatingSystem.IsMacOS())
            {
                psi = new ProcessStartInfo
                {
                    FileName = "open",
                    UseShellExecute = false
                };
                psi.ArgumentList.Add(uri.AbsoluteUri);
            }
            else
            {
                psi = new ProcessStartInfo
                {
                    FileName = uri.AbsoluteUri,
                    UseShellExecute = true
                };
            }

            _ = Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
