using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Mailien.Intelligence;

public sealed record HtmlStyleInfo(
    string? Color = null,
    string? BackgroundColor = null,
    bool Bold = false,
    bool Italic = false,
    bool Underline = false,
    bool Strike = false,
    bool Monospace = false,
    double? FontSizePx = null,
    string? TextAlign = null,
    int? PaddingTopPx = null,
    int? PaddingRightPx = null,
    int? PaddingBottomPx = null,
    int? PaddingLeftPx = null,
    int? BorderRadiusPx = null,
    int? MaxWidthPx = null,
    bool CenterBox = false)
{
    public static HtmlStyleInfo Empty { get; } = new();

    public bool HasPadding =>
        PaddingTopPx is > 0 || PaddingRightPx is > 0 || PaddingBottomPx is > 0 || PaddingLeftPx is > 0;

    public bool HasBoxStyle =>
        BackgroundColor is not null
        || TextAlign is not null
        || HasPadding
        || BorderRadiusPx is > 0
        || MaxWidthPx is > 0
        || CenterBox;

    public bool IsEmpty =>
        Color is null
        && BackgroundColor is null
        && !Bold
        && !Italic
        && !Underline
        && !Strike
        && !Monospace
        && FontSizePx is null
        && TextAlign is null
        && !HasPadding
        && BorderRadiusPx is null
        && MaxWidthPx is null
        && !CenterBox;
}

public abstract record HtmlEmailNode;

public sealed record HtmlContainerNode(IReadOnlyList<HtmlEmailNode> Children, HtmlStyleInfo Style) : HtmlEmailNode;

public sealed record HtmlHeadingNode(int Level, IReadOnlyList<HtmlEmailNode> Children, HtmlStyleInfo Style) : HtmlEmailNode;

public sealed record HtmlParagraphNode(IReadOnlyList<HtmlEmailNode> Children, HtmlStyleInfo Style) : HtmlEmailNode;

public sealed record HtmlTextRunNode(string Text, HtmlStyleInfo Style) : HtmlEmailNode;

public sealed record HtmlLinkNode(string Href, IReadOnlyList<HtmlEmailNode> Children, HtmlStyleInfo Style) : HtmlEmailNode;

public sealed record HtmlLineBreakNode() : HtmlEmailNode;

public sealed record HtmlRuleNode() : HtmlEmailNode;

public sealed record HtmlCodeBlockNode(string Text, HtmlStyleInfo Style) : HtmlEmailNode;

public sealed record HtmlListNode(bool Ordered, IReadOnlyList<HtmlListItemNode> Items, HtmlStyleInfo Style) : HtmlEmailNode;

public sealed record HtmlListItemNode(IReadOnlyList<HtmlEmailNode> Children, HtmlStyleInfo Style) : HtmlEmailNode;

public sealed record HtmlBlockquoteNode(IReadOnlyList<HtmlEmailNode> Children, HtmlStyleInfo Style, bool IsTopLevelQuote = false) : HtmlEmailNode;

public sealed record HtmlTableNode(IReadOnlyList<HtmlTableRowNode> Rows, HtmlStyleInfo Style, bool IsDataTable = true) : HtmlEmailNode;

public sealed record HtmlTableRowNode(IReadOnlyList<HtmlTableCellNode> Cells, HtmlStyleInfo Style) : HtmlEmailNode;

public sealed record HtmlTableCellNode(bool IsHeader, IReadOnlyList<HtmlEmailNode> Children, HtmlStyleInfo Style, int ColSpan = 1, int? WidthPx = null) : HtmlEmailNode;

public sealed record HtmlImageNode(string? Src, string? BlockedSrc, string Alt, int? Width, int? Height, HtmlStyleInfo Style) : HtmlEmailNode;

/// <summary>
/// Parses sanitized email HTML into a safe, immutable AST for native rendering
/// without requiring an embedded WebView.
/// </summary>
public static partial class HtmlEmailDocumentParser
{
    private const int MaxDepth = 24;

    private static readonly HashSet<string> SkippedTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "STYLE", "SCRIPT", "HEAD", "META", "LINK", "TITLE", "NOSCRIPT",
        "IFRAME", "OBJECT", "EMBED", "APPLET", "SVG", "FORM", "TEMPLATE"
    };

    private static readonly HashSet<string> InlineWrapperTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "SPAN", "B", "STRONG", "I", "EM", "U", "S", "DEL", "STRIKE",
        "CODE", "KBD", "TT", "SAMP", "FONT", "SMALL", "BIG", "SUB", "SUP", "LABEL"
    };

    private static readonly HashSet<string> QuoteClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "gmail_quote", "yahoo_quoted", "protonmail_quote", "moz-cite-prefix"
    };

    private static readonly HashSet<string> AllowedAlignValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "left", "center", "right", "justify"
    };

    public static IReadOnlyList<HtmlEmailNode> Parse(string? sanitizedHtml)
    {
        if (string.IsNullOrWhiteSpace(sanitizedHtml))
            return [];

        var parser = new HtmlParser();
        using var document = parser.ParseDocument(sanitizedHtml);
        if (document.Body is null)
            return [];

        var nodes = ParseChildNodes(document.Body.ChildNodes, HtmlStyleInfo.Empty, depth: 0, insideQuote: false, preserveBlockWhitespace: false);
        return PruneAndCollapseList(nodes);
    }

    public static string StripLeadingMimeHeaders(string? bodyText)
    {
        if (string.IsNullOrEmpty(bodyText))
            return string.Empty;

        var lines = bodyText.Split('\n');
        var index = 0;
        var strippedAny = false;

        while (index < lines.Length)
        {
            var rawLine = lines[index].TrimEnd('\r');
            if (LeadingMimeHeaderRegex().IsMatch(rawLine))
            {
                strippedAny = true;
                index++;
                while (index < lines.Length)
                {
                    var cont = lines[index].TrimEnd('\r');
                    if (cont.Length > 0 && (cont[0] == ' ' || cont[0] == '\t'))
                        index++;
                    else
                        break;
                }
                continue;
            }

            if (strippedAny && string.IsNullOrWhiteSpace(rawLine))
            {
                index++;
                continue;
            }

            break;
        }

        if (!strippedAny)
            return bodyText;

        if (index >= lines.Length)
            return string.Empty;

        return string.Join('\n', lines, index, lines.Length - index);
    }

    private static List<HtmlEmailNode> ParseChildNodes(
        INodeList childNodes,
        HtmlStyleInfo inheritedStyle,
        int depth,
        bool insideQuote,
        bool preserveBlockWhitespace)
    {
        var result = new List<HtmlEmailNode>();
        AppendChildNodes(childNodes, result, inheritedStyle, depth, insideQuote, preserveBlockWhitespace);

        // Trim trailing space-only inline text runs.
        while (result.Count > 0 && result[^1] is HtmlTextRunNode tail && string.IsNullOrWhiteSpace(tail.Text))
            result.RemoveAt(result.Count - 1);

        if (result.Count > 0 && result[^1] is HtmlTextRunNode lastRun && !preserveBlockWhitespace)
        {
            var trimmed = lastRun.Text.TrimEnd(' ');
            if (trimmed.Length == 0)
                result.RemoveAt(result.Count - 1);
            else if (trimmed.Length != lastRun.Text.Length)
                result[^1] = lastRun with { Text = trimmed };
        }

        return result;
    }

    private static void AppendChildNodes(
        INodeList childNodes,
        List<HtmlEmailNode> result,
        HtmlStyleInfo inheritedStyle,
        int depth,
        bool insideQuote,
        bool preserveBlockWhitespace)
    {
        if (depth > MaxDepth)
            return;

        foreach (var child in childNodes)
        {
            if (child is IText textNode)
            {
                var raw = textNode.TextContent ?? string.Empty;
                var normalized = preserveBlockWhitespace ? raw : WhitespaceRegex().Replace(raw, " ");
                if (normalized.Length == 0)
                    continue;
                if (!preserveBlockWhitespace && string.IsNullOrWhiteSpace(normalized))
                {
                    // Keep a single space only when separating inline siblings (not at start of block or after break/block).
                    if (result.Count == 0 || IsBlockOrBreak(result[^1]))
                        continue;
                    if (result[^1] is HtmlTextRunNode prevRun && prevRun.Text.EndsWith(' '))
                        continue;
                    normalized = " ";
                }
                else if (!preserveBlockWhitespace && (result.Count == 0 || IsBlockOrBreak(result[^1])))
                {
                    normalized = normalized.TrimStart(' ');
                }

                if (normalized.Length > 0)
                    result.Add(new HtmlTextRunNode(normalized, inheritedStyle));
            }
            else if (child is IElement el)
            {
                if (SkippedTags.Contains(el.TagName) || IsElementHidden(el))
                    continue;

                if (InlineWrapperTags.Contains(el.TagName)
                    || (el.TagName.Equals("A", StringComparison.OrdinalIgnoreCase)
                        && !IsSafeLinkHref(el.GetAttribute("href")?.Trim())))
                {
                    var inlineStyle = ApplyTagAndAttributeStyles(el, inheritedStyle);
                    AppendChildNodes(el.ChildNodes, result, inlineStyle, depth + 1, insideQuote, preserveBlockWhitespace);
                    continue;
                }

                var parsed = ParseElement(el, inheritedStyle, depth + 1, insideQuote);
                if (parsed is not null)
                    result.Add(parsed);
            }
        }
    }

    private static HtmlEmailNode? ParseElement(IElement el, HtmlStyleInfo parentStyle, int depth, bool insideQuote)
    {
        if (depth > MaxDepth)
            return null;

        var tag = el.TagName;
        if (SkippedTags.Contains(tag) || IsElementHidden(el))
            return null;

        var style = ApplyTagAndAttributeStyles(el, parentStyle);

        switch (tag.ToUpperInvariant())
        {
            case "BR":
                return new HtmlLineBreakNode();

            case "HR":
                return new HtmlRuleNode();

            case "PRE":
            {
                var raw = el.TextContent ?? string.Empty;
                return string.IsNullOrWhiteSpace(raw) ? null : new HtmlCodeBlockNode(raw.TrimEnd('\r', '\n'), style with { Monospace = true });
            }

            case "IMG":
                return ParseImage(el, style);

            case "H1":
            case "H2":
            case "H3":
            case "H4":
            case "H5":
            case "H6":
            {
                var level = tag[1] - '0';
                var children = PruneAndCollapseList(ParseChildNodes(el.ChildNodes, style with { Bold = true }, depth, insideQuote, false));
                return children.Count == 0 ? null : new HtmlHeadingNode(level, children, style with { Bold = true });
            }

            case "P":
            {
                var children = PruneAndCollapseList(ParseChildNodes(el.ChildNodes, style, depth, insideQuote, false));
                return children.Count == 0 ? null : new HtmlParagraphNode(children, style);
            }

            case "A":
            {
                var href = el.GetAttribute("href")?.Trim();
                var children = PruneAndCollapseList(ParseChildNodes(el.ChildNodes, style with { Underline = true }, depth, insideQuote, false));
                if (children.Count == 0)
                    return null;
                if (IsSafeLinkHref(href))
                    return new HtmlLinkNode(href!, children, style with { Underline = true });
                return CollapseContainer(children, style);
            }

            case "UL":
            case "OL":
                return ParseList(el, ordered: tag.Equals("OL", StringComparison.OrdinalIgnoreCase), style, depth, insideQuote);

            case "LI":
            {
                var children = PruneAndCollapseList(ParseChildNodes(el.ChildNodes, style, depth, insideQuote, false));
                return children.Count == 0 ? null : new HtmlListItemNode(children, style);
            }

            case "BLOCKQUOTE":
            {
                var children = PruneAndCollapseList(ParseChildNodes(el.ChildNodes, style, depth, insideQuote: true, false));
                return children.Count == 0 ? null : new HtmlBlockquoteNode(children, style, IsTopLevelQuote: !insideQuote);
            }

            case "TABLE":
                return ParseTable(el, parentStyle, depth, insideQuote);

            case "DIV":
            case "SECTION":
            case "ARTICLE":
            case "MAIN":
            case "HEADER":
            case "FOOTER":
            case "ASIDE":
            case "CENTER":
            {
                var isQuoteDiv = HasQuoteClass(el);
                var children = PruneAndCollapseList(ParseChildNodes(el.ChildNodes, style, depth, insideQuote || isQuoteDiv, false));
                if (children.Count == 0)
                    return null;
                if (isQuoteDiv)
                    return new HtmlBlockquoteNode(children, style, IsTopLevelQuote: !insideQuote);
                return CollapseContainer(children, style);
            }

            case "B":
            case "STRONG":
            case "I":
            case "EM":
            case "U":
            case "S":
            case "DEL":
            case "STRIKE":
            case "CODE":
            case "KBD":
            case "TT":
            case "SAMP":
            case "SPAN":
            case "FONT":
            case "SMALL":
            case "BIG":
            case "SUB":
            case "SUP":
            case "LABEL":
            default:
            {
                var children = PruneAndCollapseList(ParseChildNodes(el.ChildNodes, style, depth, insideQuote, false));
                if (children.Count == 0)
                    return null;
                return CollapseContainer(children, style);
            }
        }
    }

    private static HtmlEmailNode? ParseList(IElement el, bool ordered, HtmlStyleInfo style, int depth, bool insideQuote)
    {
        var items = new List<HtmlListItemNode>();
        foreach (var child in el.Children)
        {
            if (child.TagName.Equals("LI", StringComparison.OrdinalIgnoreCase))
            {
                var liStyle = ApplyTagAndAttributeStyles(child, style);
                var liChildren = PruneAndCollapseList(ParseChildNodes(child.ChildNodes, liStyle, depth + 1, insideQuote, false));
                if (liChildren.Count > 0)
                    items.Add(new HtmlListItemNode(liChildren, liStyle));
            }
            else
            {
                var other = ParseElement(child, style, depth + 1, insideQuote);
                if (other is not null)
                    items.Add(new HtmlListItemNode([other], style));
            }
        }

        return items.Count == 0 ? null : new HtmlListNode(ordered, items, style);
    }

    private static HtmlEmailNode? ParseTable(IElement tableEl, HtmlStyleInfo parentStyle, int depth, bool insideQuote)
    {
        // Preserve text-align inheritance in HTML5 standards mode (how Gmail Web centers logos/headlines
        // inside nested layout tables), unless an inner table/cell explicitly overrides align/text-align.
        // Do not inherit box-level background/padding/border-radius/max-width onto child cells automatically.
        var inheritedForTable = ClearBoxProperties(parentStyle);
        var style = ApplyTagAndAttributeStyles(tableEl, inheritedForTable);
        var tableWidth = ParseDimensionPx(tableEl.GetAttribute("width")) ?? style.MaxWidthPx;
        if (tableWidth is >= 420 and <= 760)
        {
            var centerTable = style.CenterBox
                || string.Equals(parentStyle.TextAlign, "center", StringComparison.OrdinalIgnoreCase);
            style = style with { MaxWidthPx = tableWidth, CenterBox = centerTable };
        }
        var rows = new List<HtmlTableRowNode>();
        var hasHeaderCells = false;
        var hasExplicitBorder = ParsePositiveInt(tableEl.GetAttribute("border")) is > 0;
        var maxCols = 0;

        foreach (var tr in CollectTableRows(tableEl))
        {
            var rowStyle = ApplyTagAndAttributeStyles(tr, style);
            var cells = new List<HtmlTableCellNode>();
            var colCount = 0;

            foreach (var cellEl in tr.Children)
            {
                var isTh = cellEl.TagName.Equals("TH", StringComparison.OrdinalIgnoreCase);
                var isTd = cellEl.TagName.Equals("TD", StringComparison.OrdinalIgnoreCase);
                if (!isTh && !isTd)
                    continue;

                if (isTh)
                    hasHeaderCells = true;

                var cellStyle = ApplyTagAndAttributeStyles(cellEl, rowStyle);
                if (isTh)
                    cellStyle = cellStyle with { Bold = true };

                var colspan = ParsePositiveInt(cellEl.GetAttribute("colspan")) ?? 1;
                colspan = Math.Clamp(colspan, 1, 16);
                colCount += colspan;

                var cellInlineCss = cellEl.GetAttribute("style") ?? string.Empty;
                var widthPx = ParseDimensionPx(cellEl.GetAttribute("width")) ?? ParseCssDimensionPx(cellInlineCss, "width");

                var cellChildren = PruneAndCollapseList(ParseChildNodes(cellEl.ChildNodes, cellStyle, depth + 2, insideQuote, false));
                cells.Add(new HtmlTableCellNode(isTh, cellChildren, cellStyle, colspan, widthPx));
            }

            if (cells.Count > 0 && cells.Any(c => c.Children.Count > 0))
            {
                if (colCount > maxCols)
                    maxCols = colCount;
                rows.Add(new HtmlTableRowNode(cells, rowStyle));
            }
        }

        if (rows.Count == 0)
            return null;

        // For non-header layout tables (common in marketing & transactional HTML emails),
        // strip empty spacer <td> cells from every row so empty columns never steal 50% width
        // and smash real content to the right-hand side.
        if (!hasHeaderCells)
        {
            rows = rows
                .Select(r => r with { Cells = r.Cells.Where(c => c.Children.Count > 0).ToList() })
                .Where(r => r.Cells.Count > 0)
                .ToList();

            if (rows.Count == 0)
                return null;

            if (rows.All(r => r.Cells.Count <= 1))
            {
                var flattened = new List<HtmlEmailNode>();
                foreach (var row in rows)
                {
                    var cell = row.Cells[0];
                    flattened.Add(CollapseContainer(cell.Children, cell.Style));
                }

                var collapsed = PruneAndCollapseList(flattened);
                return collapsed.Count == 0 ? null : CollapseContainer(collapsed, style);
            }
        }

        var isDataTable = hasHeaderCells || hasExplicitBorder;
        return new HtmlTableNode(rows, style, IsDataTable: isDataTable);
    }

    private static IEnumerable<IElement> CollectTableRows(IElement tableEl)
    {
        foreach (var child in tableEl.Children)
        {
            var tag = child.TagName.ToUpperInvariant();
            if (tag == "TR")
            {
                yield return child;
            }
            else if (tag is "THEAD" or "TBODY" or "TFOOT")
            {
                foreach (var row in child.Children)
                {
                    if (row.TagName.Equals("TR", StringComparison.OrdinalIgnoreCase))
                        yield return row;
                }
            }
        }
    }

    private static HtmlImageNode? ParseImage(IElement el, HtmlStyleInfo style)
    {
        var rawSrc = el.GetAttribute("src")?.Trim();
        var rawBlocked = el.GetAttribute("data-blocked-src")?.Trim();
        var src = IsSafeImageSrc(rawSrc) ? rawSrc : null;
        var blockedSrc = IsHttpUrl(rawBlocked) ? rawBlocked : null;

        if (src is null && blockedSrc is null)
            return null;

        var alt = (el.GetAttribute("alt") ?? string.Empty).Trim();
        var inlineStyle = el.GetAttribute("style") ?? string.Empty;
        var width = ParseDimensionPx(el.GetAttribute("width")) ?? ParseCssDimensionPx(inlineStyle, "width");
        var height = ParseDimensionPx(el.GetAttribute("height")) ?? ParseCssDimensionPx(inlineStyle, "height");

        // Skip 1x1 / 2x2 tracking pixels.
        if ((width.HasValue && width.Value <= 2) || (height.HasValue && height.Value <= 2))
            return null;

        return new HtmlImageNode(src, blockedSrc, alt, width, height, style);
    }

    private static HtmlStyleInfo ClearBoxProperties(HtmlStyleInfo style) =>
        style with
        {
            BackgroundColor = null,
            PaddingTopPx = null,
            PaddingRightPx = null,
            PaddingBottomPx = null,
            PaddingLeftPx = null,
            BorderRadiusPx = null,
            MaxWidthPx = null,
            CenterBox = false
        };

    private static HtmlStyleInfo ApplyTagAndAttributeStyles(IElement el, HtmlStyleInfo baseStyle)
    {
        // Box-only properties (padding, border-radius, background, max-width, center-box) apply to this element only.
        var s = ClearBoxProperties(baseStyle);
        var tagUpper = el.TagName.ToUpperInvariant();
        switch (tagUpper)
        {
            case "B":
            case "STRONG":
                s = s with { Bold = true };
                break;
            case "I":
            case "EM":
                s = s with { Italic = true };
                break;
            case "U":
                s = s with { Underline = true };
                break;
            case "S":
            case "DEL":
            case "STRIKE":
                s = s with { Strike = true };
                break;
            case "CODE":
            case "KBD":
            case "TT":
            case "SAMP":
            case "PRE":
                s = s with { Monospace = true };
                break;
            case "CENTER":
                s = s with { TextAlign = "center" };
                break;
        }

        // Legacy HTML attributes.
        var bgAttr = SanitizeColorValue(el.GetAttribute("bgcolor"));
        if (bgAttr is not null)
            s = s with { BackgroundColor = bgAttr };

        var colorAttr = tagUpper == "FONT"
            ? SanitizeColorValue(el.GetAttribute("color"))
            : null;
        if (colorAttr is not null)
            s = s with { Color = colorAttr };

        var alignAttr = el.GetAttribute("align")?.Trim().ToLowerInvariant();
        if (alignAttr is not null && AllowedAlignValues.Contains(alignAttr))
        {
            if (tagUpper == "TABLE")
            {
                if (alignAttr == "center")
                    s = s with { CenterBox = true };
            }
            else
            {
                s = s with { TextAlign = alignAttr };
            }
        }

        // Safe inline CSS subset (reject url(...) declarations).
        var css = el.GetAttribute("style");
        if (!string.IsNullOrWhiteSpace(css))
        {
            var marginLeftAuto = false;
            var marginRightAuto = false;

            foreach (var decl in css.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var colon = decl.IndexOf(':');
                if (colon <= 0)
                    continue;

                var prop = decl[..colon].Trim().ToLowerInvariant();
                var rawVal = decl[(colon + 1)..].Trim();
                if (rawVal.Length == 0 || rawVal.Contains("url(", StringComparison.OrdinalIgnoreCase))
                    continue;

                var val = rawVal.Contains("!important", StringComparison.OrdinalIgnoreCase)
                    ? rawVal.Replace("!important", string.Empty, StringComparison.OrdinalIgnoreCase).Trim()
                    : rawVal;
                if (val.Length == 0)
                    continue;

                switch (prop)
                {
                    case "color":
                        if (SanitizeColorValue(val) is { } fg)
                            s = s with { Color = fg };
                        break;

                    case "background-color":
                    case "background":
                        if (SanitizeColorValue(val) is { } bg)
                            s = s with { BackgroundColor = bg };
                        break;

                    case "font":
                        s = ApplyFontShorthand(val, s);
                        break;

                    case "font-weight":
                    {
                        var lw = val.ToLowerInvariant();
                        if (lw is "bold" or "bolder")
                            s = s with { Bold = true };
                        else if (lw is "normal" or "lighter")
                            s = s with { Bold = false };
                        else if (int.TryParse(lw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var weight))
                            s = s with { Bold = weight >= 600 };
                        break;
                    }

                    case "font-style":
                    {
                        var ls = val.ToLowerInvariant();
                        if (ls is "italic" or "oblique")
                            s = s with { Italic = true };
                        else if (ls == "normal")
                            s = s with { Italic = false };
                        break;
                    }

                    case "font-size":
                        if (ParseFontSizePx(val) is { } px)
                            s = s with { FontSizePx = px };
                        break;

                    case "text-align":
                    {
                        var ta = val.ToLowerInvariant();
                        if (AllowedAlignValues.Contains(ta))
                            s = s with { TextAlign = ta };
                        break;
                    }

                    case "text-decoration":
                    case "text-decoration-line":
                    {
                        var td = val.ToLowerInvariant();
                        if (td.Contains("none", StringComparison.Ordinal))
                            s = s with { Underline = false, Strike = false };
                        else
                        {
                            if (td.Contains("underline", StringComparison.Ordinal))
                                s = s with { Underline = true };
                            if (td.Contains("line-through", StringComparison.Ordinal))
                                s = s with { Strike = true };
                        }
                        break;
                    }

                    case "font-family":
                        if (val.Contains("mono", StringComparison.OrdinalIgnoreCase)
                            || val.Contains("courier", StringComparison.OrdinalIgnoreCase)
                            || val.Contains("consolas", StringComparison.OrdinalIgnoreCase)
                            || val.Contains("menlo", StringComparison.OrdinalIgnoreCase))
                        {
                            s = s with { Monospace = true };
                        }
                        break;

                    case "padding":
                        s = ApplyPaddingShorthand(val, s);
                        break;
                    case "padding-top":
                        if (ParseDimensionPx(val) is { } pt)
                            s = s with { PaddingTopPx = Math.Clamp(pt, 0, 28) };
                        break;
                    case "padding-right":
                        if (ParseDimensionPx(val) is { } pr)
                            s = s with { PaddingRightPx = Math.Clamp(pr, 0, 28) };
                        break;
                    case "padding-bottom":
                        if (ParseDimensionPx(val) is { } pb)
                            s = s with { PaddingBottomPx = Math.Clamp(pb, 0, 28) };
                        break;
                    case "padding-left":
                        if (ParseDimensionPx(val) is { } pl)
                            s = s with { PaddingLeftPx = Math.Clamp(pl, 0, 28) };
                        break;

                    case "border-radius":
                        if (ParseFirstPxToken(val) is { } rad)
                            s = s with { BorderRadiusPx = Math.Clamp(rad, 0, 24) };
                        break;

                    case "max-width":
                        if (ParseDimensionPx(val) is >= 420 and <= 760 and var mw)
                            s = s with { MaxWidthPx = mw };
                        break;

                    case "width":
                        if (s.MaxWidthPx is null
                            && tagUpper is "DIV" or "TABLE" or "SECTION" or "MAIN" or "CENTER"
                            && ParseDimensionPx(val) is >= 420 and <= 760 and var bw)
                        {
                            s = s with { MaxWidthPx = bw };
                        }
                        break;

                    case "margin":
                    {
                        var tokens = val.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                        if (tokens.Length == 1 && tokens[0].Equals("auto", StringComparison.OrdinalIgnoreCase))
                        {
                            marginLeftAuto = true;
                            marginRightAuto = true;
                        }
                        else if (tokens.Length is 2 or 3 && tokens[1].Equals("auto", StringComparison.OrdinalIgnoreCase))
                        {
                            marginLeftAuto = true;
                            marginRightAuto = true;
                        }
                        else if (tokens.Length >= 4
                                 && tokens[1].Equals("auto", StringComparison.OrdinalIgnoreCase)
                                 && tokens[3].Equals("auto", StringComparison.OrdinalIgnoreCase))
                        {
                            marginLeftAuto = true;
                            marginRightAuto = true;
                        }
                        break;
                    }

                    case "margin-left":
                        if (val.Equals("auto", StringComparison.OrdinalIgnoreCase))
                            marginLeftAuto = true;
                        break;

                    case "margin-right":
                        if (val.Equals("auto", StringComparison.OrdinalIgnoreCase))
                            marginRightAuto = true;
                        break;
                }
            }

            if (marginLeftAuto && marginRightAuto)
                s = s with { CenterBox = true };
        }

        return s;
    }

    private static HtmlStyleInfo ApplyFontShorthand(string value, HtmlStyleInfo style)
    {
        var s = style;
        var tokens = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        foreach (var token in tokens)
        {
            var lt = token.ToLowerInvariant();
            if (lt is "bold" or "bolder")
                s = s with { Bold = true };
            else if (lt is "italic" or "oblique")
                s = s with { Italic = true };
            else if (int.TryParse(lt, NumberStyles.Integer, CultureInfo.InvariantCulture, out var weight) && weight is >= 100 and <= 900)
                s = s with { Bold = weight >= 600 };
            else
            {
                var slash = lt.IndexOf('/');
                var sizeToken = slash > 0 ? lt[..slash] : lt;
                if (ParseFontSizePx(sizeToken) is { } px)
                    s = s with { FontSizePx = px };
            }
        }
        return s;
    }

    private static HtmlStyleInfo ApplyPaddingShorthand(string value, HtmlStyleInfo style)
    {
        var tokens = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var values = new List<int>(4);
        foreach (var t in tokens.Take(4))
        {
            if (ParseDimensionPx(t) is { } px)
                values.Add(Math.Clamp(px, 0, 28));
            else
                return style;
        }

        return values.Count switch
        {
            1 => style with { PaddingTopPx = values[0], PaddingRightPx = values[0], PaddingBottomPx = values[0], PaddingLeftPx = values[0] },
            2 => style with { PaddingTopPx = values[0], PaddingRightPx = values[1], PaddingBottomPx = values[0], PaddingLeftPx = values[1] },
            3 => style with { PaddingTopPx = values[0], PaddingRightPx = values[1], PaddingBottomPx = values[2], PaddingLeftPx = values[1] },
            4 => style with { PaddingTopPx = values[0], PaddingRightPx = values[1], PaddingBottomPx = values[2], PaddingLeftPx = values[3] },
            _ => style
        };
    }

    private static List<HtmlEmailNode> PruneAndCollapseList(List<HtmlEmailNode> nodes)
    {
        var output = new List<HtmlEmailNode>(nodes.Count);
        foreach (var node in nodes)
        {
            if (node is HtmlContainerNode c)
            {
                var pruned = PruneAndCollapseList(c.Children.ToList());
                if (pruned.Count == 0)
                    continue;
                if (pruned.Count == 1 && !IsInlineAstNode(pruned[0]) && !c.Style.HasBoxStyle)
                {
                    output.Add(pruned[0]);
                }
                else
                {
                    output.Add(c with { Children = pruned });
                }
            }
            else if (node is HtmlParagraphNode p)
            {
                var pruned = PruneAndCollapseList(p.Children.ToList());
                if (pruned.Count > 0)
                    output.Add(p with { Children = pruned });
            }
            else
            {
                output.Add(node);
            }
        }
        return output;
    }

    private static HtmlEmailNode CollapseContainer(IReadOnlyList<HtmlEmailNode> children, HtmlStyleInfo style)
    {
        if (children.Count == 1 && !IsInlineAstNode(children[0]) && !style.HasBoxStyle)
            return children[0];
        return new HtmlContainerNode(children, style);
    }

    private static bool IsElementHidden(IElement el)
    {
        if (el.HasAttribute("hidden"))
            return true;

        var css = el.GetAttribute("style");
        if (string.IsNullOrWhiteSpace(css))
            return false;

        string? maxHeight = null;
        string? width = null;
        string? height = null;
        string? overflow = null;

        foreach (var decl in css.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = decl.IndexOf(':');
            if (colon <= 0)
                continue;

            var prop = decl[..colon].Trim().ToLowerInvariant();
            var val = decl[(colon + 1)..]
                .Replace("!important", string.Empty, StringComparison.OrdinalIgnoreCase)
                .Trim()
                .ToLowerInvariant();

            switch (prop)
            {
                case "display" when val == "none":
                    return true;
                case "visibility" when val == "hidden":
                    return true;
                case "mso-hide" when val == "all":
                    return true;
                case "opacity" when val is "0" or "0.0":
                    return true;
                case "max-height":
                    maxHeight = val;
                    break;
                case "width":
                    width = val;
                    break;
                case "height":
                    height = val;
                    break;
                case "overflow":
                    overflow = val;
                    break;
            }
        }

        if (overflow == "hidden")
        {
            if (maxHeight is "0" or "0px")
                return true;
            if (width is "0" or "0px" && height is "0" or "0px")
                return true;
        }

        return false;
    }

    private static bool IsInlineAstNode(HtmlEmailNode node) =>
        node is HtmlTextRunNode or HtmlLineBreakNode or HtmlLinkNode;

    private static bool IsBlockOrBreak(HtmlEmailNode node) => node is not HtmlTextRunNode and not HtmlLinkNode and not HtmlImageNode;

    private static bool HasQuoteClass(IElement el)
    {
        var cls = el.GetAttribute("class");
        if (string.IsNullOrWhiteSpace(cls))
            return false;

        foreach (var token in cls.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (QuoteClasses.Contains(token))
                return true;
        }
        return false;
    }

    private static bool IsSafeLinkHref(string? href) =>
        !string.IsNullOrWhiteSpace(href)
        && Uri.TryCreate(href, UriKind.Absolute, out var uri)
        && (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            || uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            || uri.Scheme.Equals("mailto", StringComparison.OrdinalIgnoreCase));

    private static bool IsHttpUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url)
        && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            || uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase));

    private static bool IsSafeImageSrc(string? src)
    {
        if (string.IsNullOrWhiteSpace(src))
            return false;

        if (IsHttpUrl(src))
            return true;

        return src.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
               && !src.StartsWith("data:image/svg", StringComparison.OrdinalIgnoreCase);
    }

    private static string? SanitizeColorValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();
        if (trimmed.Contains("!important", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed.Replace("!important", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();

        return SafeColorRegex().IsMatch(trimmed) ? trimmed : null;
    }

    private static double? ParseFontSizePx(string value)
    {
        var m = FontSizeRegex().Match(value.Trim());
        if (!m.Success)
            return null;

        if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
            return null;

        var unit = m.Groups[2].Value.ToLowerInvariant();
        var px = unit switch
        {
            "pt" => num * (96.0 / 72.0),
            "em" or "rem" => num * 14.0,
            _ => num
        };

        return Math.Clamp(px, 10.0, 44.0);
    }

    private static int? ParseFirstPxToken(string value)
    {
        var first = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return ParseDimensionPx(first);
    }

    private static int? ParsePositiveInt(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        return int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;
    }

    private static int? ParseDimensionPx(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        if (trimmed.EndsWith('%'))
            return null;

        var m = DimensionRegex().Match(trimmed);
        if (!m.Success)
            return null;

        return int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v >= 0
            ? v
            : null;
    }

    private static int? ParseCssDimensionPx(string style, string property)
    {
        if (string.IsNullOrWhiteSpace(style))
            return null;

        foreach (var decl in style.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = decl.IndexOf(':');
            if (colon <= 0)
                continue;
            var prop = decl[..colon].Trim();
            if (prop.Equals(property, StringComparison.OrdinalIgnoreCase))
                return ParseDimensionPx(decl[(colon + 1)..]);
        }
        return null;
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"^(?:Content-Type|Content-Transfer-Encoding|MIME-Version|Content-Disposition|Content-ID)\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LeadingMimeHeaderRegex();

    [GeneratedRegex(@"^(?:#[0-9a-fA-F]{3,8}|(?:rgb|rgba|hsl|hsla)\([0-9.,%\s/]+\)|[a-zA-Z]{3,24})$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeColorRegex();

    [GeneratedRegex(@"^([0-9]+(?:\.[0-9]+)?)\s*(px|pt|em|rem)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FontSizeRegex();

    [GeneratedRegex(@"^([0-9]+)(?:\.[0-9]+)?\s*(?:px)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DimensionRegex();
}
