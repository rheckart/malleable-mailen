using System;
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
    private string? _lastHtml;
    private IReadOnlyList<HtmlEmailNode> _cachedAst = [];
    private readonly HashSet<int> _expandedQuotes = new();
    private readonly HashSet<string> _requestedUrls = new(StringComparer.Ordinal);
    private int _quoteCounter;
    private bool _unmounted;

    public string Html { get; set; } = string.Empty;
    public bool PaperSurface { get; set; } = true;
    public EmailImageLoader? ImageLoader { get; set; }
    public Action<string>? OnOpenLink { get; set; }

    protected override void OnUnmount()
    {
        _unmounted = true;
    }

    protected override bool PropsEqual(Component other)
    {
        if (other is not HtmlEmailView o)
            return false;
        return string.Equals(Html, o.Html, StringComparison.Ordinal)
               && PaperSurface == o.PaperSurface
               && ReferenceEquals(ImageLoader, o.ImageLoader);
    }

    protected override void AdoptProps(Component other)
    {
        if (other is not HtmlEmailView o)
            return;
        var htmlChanged = !string.Equals(Html, o.Html, StringComparison.Ordinal);
        Html = o.Html;
        PaperSurface = o.PaperSurface;
        ImageLoader = o.ImageLoader;
        OnOpenLink = o.OnOpenLink;
        if (htmlChanged)
        {
            _expandedQuotes.Clear();
            _requestedUrls.Clear();
        }
    }

    protected override Node Build()
    {
        if (!string.Equals(_lastHtml, Html, StringComparison.Ordinal))
        {
            _lastHtml = Html;
            _cachedAst = HtmlEmailDocumentParser.Parse(Html);
        }

        _quoteCounter = 0;
        var children = RenderNodeList(_cachedAst);

        return new Div
        {
            Class = PaperSurface ? "mln-aw-html-surface" : "mln-aw-html-surface dark",
            Children = new NodeList(children)
        };
    }

    private List<Node> RenderNodeList(IReadOnlyList<HtmlEmailNode> nodes)
    {
        var output = new List<Node>();
        var inlineBuffer = new List<HtmlEmailNode>();

        void FlushInline()
        {
            if (inlineBuffer.Count == 0)
                return;

            // Skip whitespace-only standalone buffered runs.
            var hasVisible = inlineBuffer.Any(n =>
                n is HtmlLinkNode or HtmlImageNode
                || (n is HtmlTextRunNode r && !string.IsNullOrWhiteSpace(r.Text)));
            if (hasVisible)
                output.Add(BuildParagraphFromInline(inlineBuffer));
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

    private Node? RenderBlockNode(HtmlEmailNode node)
    {
        switch (node)
        {
            case HtmlContainerNode c:
            {
                var div = new Div
                {
                    Class = "mln-aw-html-block",
                    Children = new NodeList(RenderNodeList(c.Children))
                };
                var css = BuildBlockStyle(c.Style, PaperSurface);
                if (css.Length > 0)
                    div.Style = css;
                return div;
            }

            case HtmlHeadingNode h:
            {
                var level = Math.Clamp(h.Level, 1, 6);
                return BuildMixedFlow(h.Children, $"mln-aw-html-h{level}", h.Style);
            }

            case HtmlParagraphNode p:
                return BuildMixedFlow(p.Children, "mln-aw-html-p", p.Style);

            case HtmlListNode list:
            {
                var items = new List<Node>(list.Items.Count);
                for (int i = 0; i < list.Items.Count; i++)
                {
                    var marker = list.Ordered
                        ? $"{(i + 1).ToString(CultureInfo.InvariantCulture)}."
                        : "•";
                    var liBody = new Div
                    {
                        Class = "mln-aw-html-li-body",
                        Children = new NodeList(RenderNodeList(list.Items[i].Children))
                    };
                    items.Add(new Div
                    {
                        Class = "mln-aw-html-li",
                        Children = new NodeList([
                            new UIText(marker) { Class = "mln-aw-html-li-marker" },
                            liBody
                        ])
                    });
                }

                return new Div
                {
                    Class = "mln-aw-html-list",
                    Children = new NodeList(items)
                };
            }

            case HtmlBlockquoteNode q:
            {
                if (q.IsTopLevelQuote)
                {
                    var quoteId = _quoteCounter++;
                    var isExpanded = _expandedQuotes.Contains(quoteId);
                    var toggleBtn = UiHelpers.Btn(
                        isExpanded ? "Hide quoted text" : "Show quoted text",
                        () =>
                        {
                            if (!_expandedQuotes.Add(quoteId))
                                _expandedQuotes.Remove(quoteId);
                            Invalidate();
                        },
                        ButtonVariant.Ghost,
                        ButtonSize.Xs);

                    if (!isExpanded)
                        return toggleBtn;

                    return new Div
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
                    Children = new NodeList(RenderNodeList(q.Children))
                };
            }

            case HtmlCodeBlockNode code:
                return new Div
                {
                    Class = "mln-aw-html-code",
                    Children = new NodeList([new UIText(code.Text)])
                };

            case HtmlRuleNode:
                return new Div { Class = "mln-aw-html-hr" };

            case HtmlTableNode table:
            {
                var rowNodes = new List<Node>(table.Rows.Count);
                foreach (var row in table.Rows)
                {
                    var cellNodes = new List<Node>(row.Cells.Count);
                    foreach (var cell in row.Cells)
                    {
                        var cellDiv = new Div
                        {
                            Class = cell.IsHeader ? "mln-aw-html-th" : "mln-aw-html-td",
                            Children = new NodeList(RenderNodeList(cell.Children))
                        };
                        var cellStyle = BuildCellStyle(cell.Style, cell.ColSpan, PaperSurface);
                        if (cellStyle.Length > 0)
                            cellDiv.Style = cellStyle;
                        cellNodes.Add(cellDiv);
                    }

                    rowNodes.Add(new Div
                    {
                        Class = "mln-aw-html-tr",
                        Children = new NodeList(cellNodes)
                    });
                }

                return new Div
                {
                    Class = "mln-aw-html-table",
                    Children = new NodeList(rowNodes)
                };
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

    private Node BuildMixedFlow(IReadOnlyList<HtmlEmailNode> children, string className, HtmlStyleInfo style)
    {
        if (children.All(IsInlineNode))
        {
            var p = BuildParagraphFromInline(children);
            p.Class = className;
            var blockCss = BuildBlockStyle(style, PaperSurface);
            if (blockCss.Length > 0)
                p.Style = blockCss;
            return p;
        }

        var container = new Div
        {
            Class = className,
            Children = new NodeList(RenderNodeList(children))
        };
        var css = BuildBlockStyle(style, PaperSurface);
        if (css.Length > 0)
            container.Style = css;
        return container;
    }

    private Paragraph BuildParagraphFromInline(IReadOnlyList<HtmlEmailNode> nodes)
    {
        var inlines = new List<Node>();
        foreach (var node in nodes)
            AppendInlineNode(inlines, node);

        return new Paragraph
        {
            Class = "mln-aw-html-p",
            Children = new NodeList(inlines)
        };
    }

    private void AppendInlineNode(List<Node> target, HtmlEmailNode node)
    {
        switch (node)
        {
            case HtmlTextRunNode run:
            {
                var css = BuildInlineStyle(run.Style, PaperSurface);
                if (css.Length == 0)
                {
                    target.Add(new UIText(run.Text));
                }
                else
                {
                    target.Add(new Span
                    {
                        Style = css,
                        Children = new NodeList([new UIText(run.Text)])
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
                    Children = new NodeList(linkChildren)
                };
                var css = BuildInlineStyle(link.Style, PaperSurface);
                if (css.Length > 0)
                    span.Style = css;
                target.Add(span);
                break;
            }

            case HtmlContainerNode c:
                foreach (var child in c.Children)
                    AppendInlineNode(target, child);
                break;
        }
    }

    private Node RenderLinkBlock(HtmlLinkNode link)
    {
        if (IsInlineOnly(link.Children))
        {
            var p = BuildParagraphFromInline([link]);
            return p;
        }

        return new Div
        {
            Class = "mln-aw-html-link",
            OnClick = _ => OnOpenLink?.Invoke(link.Href),
            Children = new NodeList(RenderNodeList(link.Children))
        };
    }

    private Node? RenderImage(HtmlImageNode img)
    {
        if (!string.IsNullOrWhiteSpace(img.BlockedSrc) && string.IsNullOrWhiteSpace(img.Src))
            return BuildImagePlaceholder(img.Alt, "Image");

        if (string.IsNullOrWhiteSpace(img.Src))
            return null;

        if (img.Src.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
            && !img.Src.StartsWith("data:image/svg", StringComparison.OrdinalIgnoreCase))
        {
            var dataSource = TryDecodeDataImage(img.Src);
            return dataSource is null
                ? BuildImagePlaceholder(img.Alt, "Image")
                : BuildImageNode(dataSource, img);
        }

        if (img.Src.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || img.Src.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var loader = ImageLoader;
            if (loader is null)
                return BuildImagePlaceholder(img.Alt, "Image");

            var state = loader.TryGet(img.Src);
            if (state.Succeeded && state.Source is not null)
                return BuildImageNode(state.Source, img);

            if (!state.IsCompleted)
            {
                if (_requestedUrls.Add(img.Src))
                    _ = FetchRemoteImageAsync(loader, img.Src);
                return BuildImagePlaceholder(img.Alt, "Loading");
            }

            return BuildImagePlaceholder(img.Alt, "Image");
        }

        return BuildImagePlaceholder(img.Alt, "Image");
    }

    private async Task FetchRemoteImageAsync(EmailImageLoader loader, string url)
    {
        await loader.LoadAsync(url).ConfigureAwait(false);
        MailienAwAuiHost.PostToUi(Root, () =>
        {
            if (!_unmounted)
                Invalidate();
        });
    }

    private static Node? BuildImagePlaceholder(string alt, string prefix)
    {
        if (string.IsNullOrWhiteSpace(alt))
            return null;

        var label = prefix == "Loading" ? $"Loading: {alt}" : $"[Image: {alt}]";
        return new Span
        {
            Class = "mln-aw-html-img-placeholder",
            Children = new NodeList([new UIText(label)])
        };
    }

    private static Image BuildImageNode(ImageSource source, HtmlImageNode img)
    {
        var node = new Image
        {
            Source = source,
            Alt = img.Alt,
            Class = "mln-aw-html-img"
        };

        if (img.Width is > 0 && img.Height is > 0 && img.Width <= 64 && img.Height <= 64)
        {
            node.Style = $"max-width:100%;width:{img.Width.Value}px;height:{img.Height.Value}px;";
        }
        else if (img.Width is > 0 and <= 480)
        {
            node.Style = $"max-width:100%;width:{img.Width.Value}px;height:auto;";
        }

        return node;
    }

    private static ImageSource? TryDecodeDataImage(string dataUri)
    {
        var comma = dataUri.IndexOf(',');
        if (comma <= 0)
            return null;

        var header = dataUri[..comma];
        if (!header.Contains(";base64", StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            var bytes = Convert.FromBase64String(dataUri[(comma + 1)..]);
            if (bytes.Length == 0 || ImageDecoder.DetectFormat(bytes) == ImageFormat.Unknown)
                return null;
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            return ImageSource.FromBytes(bytes, $"email-img-{hash}");
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static bool IsInlineNode(HtmlEmailNode node) =>
        node is HtmlTextRunNode or HtmlLineBreakNode
        || (node is HtmlLinkNode link && IsInlineOnly(link.Children));

    private static bool IsInlineOnly(IReadOnlyList<HtmlEmailNode> nodes) =>
        nodes.All(n =>
            n is HtmlTextRunNode or HtmlLineBreakNode
            || (n is HtmlContainerNode c && IsInlineOnly(c.Children))
            || (n is HtmlLinkNode l && IsInlineOnly(l.Children)));

    private static string BuildInlineStyle(HtmlStyleInfo style, bool paperSurface)
    {
        if (style.IsEmpty)
            return string.Empty;

        var sb = new StringBuilder();
        if (paperSurface && !string.IsNullOrWhiteSpace(style.Color))
            sb.Append("color:").Append(style.Color).Append(';');
        if (paperSurface && !string.IsNullOrWhiteSpace(style.BackgroundColor))
            sb.Append("background-color:").Append(style.BackgroundColor).Append(';');
        if (style.Bold)
            sb.Append("font-weight:700;");
        if (style.Italic)
            sb.Append("font-style:italic;");
        if (style.Underline && style.Strike)
            sb.Append("text-decoration:underline line-through;");
        else if (style.Underline)
            sb.Append("text-decoration:underline;");
        else if (style.Strike)
            sb.Append("text-decoration:line-through;");
        if (style.Monospace)
            sb.Append("font-family:ui-monospace,SFMono-Regular,Menlo,Monaco,Consolas,monospace;");
        if (style.FontSizePx is { } px)
            sb.Append("font-size:").Append(Math.Round(px, 1).ToString(CultureInfo.InvariantCulture)).Append("px;");
        return sb.ToString();
    }

    private static string BuildBlockStyle(HtmlStyleInfo style, bool paperSurface)
    {
        var sb = new StringBuilder();
        if (paperSurface && !string.IsNullOrWhiteSpace(style.BackgroundColor))
            sb.Append("background-color:").Append(style.BackgroundColor).Append(';');
        if (!string.IsNullOrWhiteSpace(style.TextAlign))
            sb.Append("text-align:").Append(style.TextAlign).Append(';');
        return sb.ToString();
    }

    private static string BuildCellStyle(HtmlStyleInfo style, int colSpan, bool paperSurface)
    {
        var sb = new StringBuilder(BuildBlockStyle(style, paperSurface));
        if (colSpan > 1)
            sb.Append("flex:").Append(colSpan.ToString(CultureInfo.InvariantCulture)).Append(" 1 0;");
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

            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
