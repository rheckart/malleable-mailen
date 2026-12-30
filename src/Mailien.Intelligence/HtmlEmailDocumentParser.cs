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
    bool CenterBox = false,
    bool UnderlineNone = false,
    string? TextTransform = null,
    bool ShrinkBox = false)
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
        || CenterBox
        || ShrinkBox;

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
        && !CenterBox
        && !UnderlineNone
        && TextTransform is null
        && !ShrinkBox;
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

public sealed record HtmlTableNode(IReadOnlyList<HtmlTableRowNode> Rows, HtmlStyleInfo Style, bool IsDataTable = true, bool IsCompactInlineRow = false) : HtmlEmailNode;

public sealed record HtmlTableRowNode(IReadOnlyList<HtmlTableCellNode> Cells, HtmlStyleInfo Style) : HtmlEmailNode;

public sealed record HtmlTableCellNode(bool IsHeader, IReadOnlyList<HtmlEmailNode> Children, HtmlStyleInfo Style, int ColSpan = 1, int? WidthPx = null, bool ShrinkToFit = false) : HtmlEmailNode;

public sealed record HtmlImageNode(string? Src, string? BlockedSrc, string Alt, int? Width, int? Height, HtmlStyleInfo Style) : HtmlEmailNode;

/// <summary>
/// Parses sanitized email HTML into a safe, immutable AST for native rendering
/// without requiring an embedded WebView.
/// </summary>
public static partial class HtmlEmailDocumentParser
{
    const int MaxDepth = 24;

    static readonly HashSet<string> SkippedTags =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "STYLE", "SCRIPT", "HEAD", "META", "LINK", "TITLE", "NOSCRIPT",
        "IFRAME", "OBJECT", "EMBED", "APPLET", "SVG", "FORM", "TEMPLATE"
    ];

    static readonly HashSet<string> InlineWrapperTags =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "SPAN", "B", "STRONG", "I", "EM", "U", "S", "DEL", "STRIKE",
        "CODE", "KBD", "TT", "SAMP", "FONT", "SMALL", "BIG", "SUB", "SUP", "LABEL"
    ];

    static readonly HashSet<string> QuoteClasses =
    [
with(StringComparer.OrdinalIgnoreCase),         "gmail_quote", "yahoo_quoted", "protonmail_quote", "moz-cite-prefix"
    ];

    static readonly HashSet<string> AllowedAlignValues =
    [
with(StringComparer.OrdinalIgnoreCase),         "left", "center", "right", "justify"
    ];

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

        string[] lines = bodyText.Split('\n');
        int index = 0;
        bool strippedAny = false;

        while (index < lines.Length)
        {
            string rawLine = lines[index].TrimEnd('\r');
            if (LeadingMimeHeaderRegex().IsMatch(rawLine))
            {
                strippedAny = true;
                index++;
                while (index < lines.Length)
                {
                    string cont = lines[index].TrimEnd('\r');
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

        return index >= lines.Length ? string.Empty : string.Join('\n', lines, index, lines.Length - index);
    }

    static List<HtmlEmailNode> ParseChildNodes(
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
            string trimmed = lastRun.Text.TrimEnd(' ');
            if (trimmed.Length == 0)
                result.RemoveAt(result.Count - 1);
            else if (trimmed.Length != lastRun.Text.Length)
                result[^1] = lastRun with { Text = trimmed };
        }

        return result;
    }

    static void AppendChildNodes(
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
                string raw = textNode.TextContent ?? string.Empty;
                string normalized = preserveBlockWhitespace ? raw : WhitespaceRegex().Replace(raw, " ");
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

    static HtmlEmailNode? ParseElement(IElement el, HtmlStyleInfo parentStyle, int depth, bool insideQuote)
    {
        if (depth > MaxDepth)
            return null;

        string tag = el.TagName;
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
                    string raw = el.TextContent ?? string.Empty;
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
                    int level = tag[1] - '0';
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
                string? href = el.GetAttribute("href")?.Trim();
                var children = PruneAndCollapseList(ParseChildNodes(el.ChildNodes, style, depth, insideQuote, false));
                if (children.Count == 0)
                    return null;
                return IsSafeLinkHref(href) ? new HtmlLinkNode(href!, children, style) : CollapseContainer(children, style);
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
                    bool isQuoteDiv = HasQuoteClass(el);
                var children = PruneAndCollapseList(ParseChildNodes(el.ChildNodes, style, depth, insideQuote || isQuoteDiv, false));
                if (children.Count == 0)
                    return null;
                    return isQuoteDiv ? new HtmlBlockquoteNode(children, style, IsTopLevelQuote: !insideQuote) : CollapseContainer(children, style);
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
                    return children.Count == 0 ? null : CollapseContainer(children, style);
                }
        }
    }

    static HtmlListNode? ParseList(IElement el, bool ordered, HtmlStyleInfo style, int depth, bool insideQuote)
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

    static HtmlEmailNode? ParseTable(IElement tableEl, HtmlStyleInfo parentStyle, int depth, bool insideQuote)
    {
        // Preserve text-align inheritance in HTML5 standards mode (how Gmail Web centers logos/headlines
        // inside nested layout tables), unless an inner table/cell explicitly overrides align/text-align.
        // Do not inherit box-level background/padding/border-radius/max-width onto child cells automatically.
        var inheritedForTable = ClearBoxProperties(parentStyle);
        var style = ApplyTagAndAttributeStyles(tableEl, inheritedForTable);
        string? roleAttr = tableEl.GetAttribute("role")?.Trim();
        bool isPresentationRole = string.Equals(roleAttr, "presentation", StringComparison.OrdinalIgnoreCase)
            || string.Equals(roleAttr, "none", StringComparison.OrdinalIgnoreCase);
        string tableInlineCss = tableEl.GetAttribute("style") ?? string.Empty;
        int? tableWidth = ParseDimensionPx(tableEl.GetAttribute("width")) ?? style.MaxWidthPx;
        int? tableCssWidth = ParseCssDimensionPx(tableInlineCss, "width");
        bool hasExplicitWideOrPercentWidth = HasPercentWidth(tableEl)
            || tableWidth is >= 420
            || tableCssWidth is >= 420;
        if (tableWidth is >= 420 and <= 760)
        {
            bool centerTable = style.CenterBox
                || string.Equals(parentStyle.TextAlign, "center", StringComparison.OrdinalIgnoreCase);
            style = style with { MaxWidthPx = tableWidth, CenterBox = centerTable };
        }
        var rows = new List<HtmlTableRowNode>();
        bool hasHeaderCells = false;
        bool hasDataCells = false;
        bool hasExplicitBorder = ParsePositiveInt(tableEl.GetAttribute("border")) is > 0;
        int maxCols = 0;

        foreach (var tr in CollectTableRows(tableEl))
        {
            var rowStyle = ApplyTagAndAttributeStyles(tr, style);
            var cells = new List<HtmlTableCellNode>();
            int colCount = 0;

            foreach (var cellEl in tr.Children)
            {
                bool isTh = cellEl.TagName.Equals("TH", StringComparison.OrdinalIgnoreCase);
                bool isTd = cellEl.TagName.Equals("TD", StringComparison.OrdinalIgnoreCase);
                if (!isTh && !isTd)
                    continue;

                if (isTh)
                    hasHeaderCells = true;
                else
                    hasDataCells = true;

                var cellBaseStyle = isTh ? rowStyle with { Bold = true } : rowStyle;
                var cellStyle = ApplyTagAndAttributeStyles(cellEl, cellBaseStyle);

                int colspan = ParsePositiveInt(cellEl.GetAttribute("colspan")) ?? 1;
                colspan = Math.Clamp(colspan, 1, 16);
                colCount += colspan;

                string cellInlineCss = cellEl.GetAttribute("style") ?? string.Empty;
                int? widthPx = ParseDimensionPx(cellEl.GetAttribute("width")) ?? ParseCssDimensionPx(cellInlineCss, "width");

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

        bool isDataTable = !isPresentationRole && (hasExplicitBorder || (hasHeaderCells && hasDataCells));

        // For non-data layout tables (common in marketing & transactional HTML emails),
        // strip empty spacer cells from every row so empty columns never steal 50% width
        // and smash real content to the right-hand side.
        if (!isDataTable)
        {
            rows = [.. rows
                .Select(r => r with { Cells = [.. r.Cells.Where(c => c.Children.Count > 0)] })
                .Where(r => r.Cells.Count > 0)];

            if (rows.Count == 0)
                return null;

            if (rows.All(r => r.Cells.Count <= 1))
            {
                if (rows.Count == 1
                    && !hasExplicitWideOrPercentWidth
                    && (style.CenterBox || string.Equals(parentStyle.TextAlign, "center", StringComparison.OrdinalIgnoreCase))
                    && (style.BackgroundColor is not null
                        || style.BorderRadiusPx is > 0
                        || rows[0].Cells[0].Style.BackgroundColor is not null
                        || rows[0].Cells[0].Style.BorderRadiusPx is > 0)
                    && TryExtractPlainInlineText(rows[0].Cells[0].Children, out string btnText, out bool multiBlock)
                    && !multiBlock
                    && btnText.Length is > 0 and <= 64)
                {
                    style = style with { ShrinkBox = true, CenterBox = true };
                }

                var flattened = new List<HtmlEmailNode>();
                foreach (var row in rows)
                {
                    var cell = row.Cells[0];
                    flattened.Add(CollapseContainer(cell.Children, cell.Style));
                }

                var collapsed = PruneAndCollapseList(flattened);
                return collapsed.Count == 0 ? null : CollapseContainer(collapsed, style);
            }

            bool isCompactInlineRow = rows.Count == 1
                && rows[0].Cells.Count >= 2
                && !hasExplicitWideOrPercentWidth
                && rows[0].Cells.All(cell =>
                    TryExtractSingleSmallIconSize(cell.Children, out _)
                    || (TryExtractPlainInlineText(cell.Children, out string t, out bool mb) && !mb && t.Length is > 0 and <= 28)
                    || cell.WidthPx is > 0 and <= 120);

            if (isCompactInlineRow)
            {
                rows[0] = rows[0] with
                {
                    Cells = [.. rows[0].Cells.Select(c => c with { IsHeader = false, ShrinkToFit = true })]
                };
            }
            else
            {
                for (int r = 0; r < rows.Count; r++)
                {
                    var row = rows[r];
                    if (row.Cells.Count > 1)
                    {
                        bool[] candidates = new bool[row.Cells.Count];
                        bool hasNonCandidate = false;
                        for (int c = 0; c < row.Cells.Count; c++)
                        {
                            var cell = row.Cells[c];
                            bool isCandidate = cell.WidthPx is > 0 and <= 160
                                || IsMarkerOrSeparatorCell(cell)
                                || TryExtractSingleSmallIconSize(cell.Children, out _);
                            candidates[c] = isCandidate;
                            if (!isCandidate)
                                hasNonCandidate = true;
                        }

                        var updatedCells = new List<HtmlTableCellNode>(row.Cells.Count);
                        for (int c = 0; c < row.Cells.Count; c++)
                        {
                            bool shrink = hasNonCandidate && candidates[c];
                            updatedCells.Add(row.Cells[c] with { IsHeader = false, ShrinkToFit = shrink });
                        }

                        rows[r] = row with { Cells = updatedCells };
                    }
                    else
                    {
                        rows[r] = row with
                        {
                            Cells = [.. row.Cells.Select(c => c with { IsHeader = false })]
                        };
                    }
                }
            }

            return new HtmlTableNode(rows, style, IsDataTable: false, IsCompactInlineRow: isCompactInlineRow);
        }

        return new HtmlTableNode(rows, style, IsDataTable: true);
    }

    static IEnumerable<IElement> CollectTableRows(IElement tableEl)
    {
        foreach (var child in tableEl.Children)
        {
            string tag = child.TagName.ToUpperInvariant();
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

    static HtmlImageNode? ParseImage(IElement el, HtmlStyleInfo style)
    {
        string? rawSrc = el.GetAttribute("src")?.Trim();
        string? rawBlocked = el.GetAttribute("data-blocked-src")?.Trim();
        string? src = IsSafeImageSrc(rawSrc) ? rawSrc : null;
        string? blockedSrc = IsHttpUrl(rawBlocked) ? rawBlocked : null;

        if (src is null && blockedSrc is null)
            return null;

        string alt = (el.GetAttribute("alt") ?? string.Empty).Trim();
        string inlineStyle = el.GetAttribute("style") ?? string.Empty;
        int? width = ParseDimensionPx(el.GetAttribute("width")) ?? ParseCssDimensionPx(inlineStyle, "width");
        int? height = ParseDimensionPx(el.GetAttribute("height")) ?? ParseCssDimensionPx(inlineStyle, "height");

        // Skip 1x1 / 2x2 tracking pixels.
        return (width.HasValue && width.Value <= 2) || (height.HasValue && height.Value <= 2)
            ? null
            : new HtmlImageNode(src, blockedSrc, alt, width, height, style);
    }

    static HtmlStyleInfo ClearBoxProperties(HtmlStyleInfo style) =>
        style with
        {
            BackgroundColor = null,
            PaddingTopPx = null,
            PaddingRightPx = null,
            PaddingBottomPx = null,
            PaddingLeftPx = null,
            BorderRadiusPx = null,
            MaxWidthPx = null,
            CenterBox = false,
            ShrinkBox = false
        };

    static HtmlStyleInfo ApplyTagAndAttributeStyles(IElement el, HtmlStyleInfo baseStyle)
    {
        // Box-only properties (padding, border-radius, background, max-width, center-box) apply to this element only.
        var s = ClearBoxProperties(baseStyle);
        string tagUpper = el.TagName.ToUpperInvariant();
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
                s = s with { Underline = true, UnderlineNone = false };
                break;
            case "A":
                if (IsSafeLinkHref(el.GetAttribute("href")?.Trim()))
                    s = s with { Underline = true, UnderlineNone = false };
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
            default:
                break;
        }

        // Legacy HTML attributes.
        string? bgAttr = SanitizeColorValue(el.GetAttribute("bgcolor"));
        if (bgAttr is not null)
            s = s with { BackgroundColor = bgAttr };

        string? colorAttr = tagUpper == "FONT"
            ? SanitizeColorValue(el.GetAttribute("color"))
            : null;
        if (colorAttr is not null)
            s = s with { Color = colorAttr };

        string? alignAttr = el.GetAttribute("align")?.Trim().ToLowerInvariant();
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
        string? css = el.GetAttribute("style");
        if (!string.IsNullOrWhiteSpace(css))
        {
            bool marginLeftAuto = false;
            bool marginRightAuto = false;

            foreach (string decl in css.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                int colon = decl.IndexOf(':');
                if (colon <= 0)
                    continue;

                string prop = decl[..colon].Trim().ToLowerInvariant();
                string rawVal = decl[(colon + 1)..].Trim();
                if (rawVal.Length == 0 || rawVal.Contains("url(", StringComparison.OrdinalIgnoreCase))
                    continue;

                string val = rawVal.Contains("!important", StringComparison.OrdinalIgnoreCase)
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
                            string lw = val.ToLowerInvariant();
                            if (lw is "bold" or "bolder")
                                s = s with { Bold = true };
                            else if (lw is "normal" or "lighter")
                                s = s with { Bold = false };
                            else if (int.TryParse(lw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int weight))
                                s = s with { Bold = weight >= 600 };
                            break;
                        }

                    case "font-style":
                        {
                            string ls = val.ToLowerInvariant();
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
                            string ta = val.ToLowerInvariant();
                            if (AllowedAlignValues.Contains(ta))
                                s = s with { TextAlign = ta };
                            break;
                        }

                    case "text-decoration":
                    case "text-decoration-line":
                        {
                            string td = val.ToLowerInvariant();
                            if (td.Contains("none", StringComparison.Ordinal))
                            {
                                s = s with { Underline = false, Strike = false, UnderlineNone = true };
                            }
                            else
                            {
                                if (td.Contains("underline", StringComparison.Ordinal))
                                    s = s with { Underline = true, UnderlineNone = false };
                                if (td.Contains("line-through", StringComparison.Ordinal))
                                    s = s with { Strike = true };
                            }
                            break;
                        }

                    case "text-transform":
                        {
                            string tt = val.ToLowerInvariant();
                            if (tt is "uppercase" or "lowercase" or "capitalize")
                                s = s with { TextTransform = tt };
                            else if (tt == "none")
                                s = s with { TextTransform = null };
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
                            string[] tokens = val.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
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
                    default:
                        break;
                }
            }

            if (marginLeftAuto && marginRightAuto)
                s = s with { CenterBox = true };
        }

        return s;
    }

    static HtmlStyleInfo ApplyFontShorthand(string value, HtmlStyleInfo style)
    {
        var s = style;
        string[] tokens = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        foreach (string token in tokens)
        {
            string lt = token.ToLowerInvariant();
            if (lt is "bold" or "bolder")
            {
                s = s with { Bold = true };
            }
            else if (lt is "italic" or "oblique")
            {
                s = s with { Italic = true };
            }
            else if (int.TryParse(lt, NumberStyles.Integer, CultureInfo.InvariantCulture, out int weight) && weight is >= 100 and <= 900)
            {
                s = s with { Bold = weight >= 600 };
            }
            else
            {
                int slash = lt.IndexOf('/');
                string sizeToken = slash > 0 ? lt[..slash] : lt;
                if (ParseFontSizePx(sizeToken) is { } px)
                    s = s with { FontSizePx = px };
            }
        }
        return s;
    }

    static HtmlStyleInfo ApplyPaddingShorthand(string value, HtmlStyleInfo style)
    {
        string[] tokens = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var values = new List<int>(4);
        foreach (string? t in tokens.Take(4))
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

    static List<HtmlEmailNode> PruneAndCollapseList(List<HtmlEmailNode> nodes)
    {
        var output = new List<HtmlEmailNode>(nodes.Count);
        foreach (var node in nodes)
        {
            if (node is HtmlContainerNode c)
            {
                var pruned = PruneAndCollapseList([.. c.Children]);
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
                var pruned = PruneAndCollapseList([.. p.Children]);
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

    static HtmlEmailNode CollapseContainer(IReadOnlyList<HtmlEmailNode> children, HtmlStyleInfo style) =>
        children.Count == 1 && !IsInlineAstNode(children[0]) && !style.HasBoxStyle
            ? children[0]
            : new HtmlContainerNode(children, style);

    static bool IsElementHidden(IElement el)
    {
        if (el.HasAttribute("hidden"))
            return true;

        string? css = el.GetAttribute("style");
        if (string.IsNullOrWhiteSpace(css))
            return false;

        string? maxHeight = null;
        string? width = null;
        string? height = null;
        string? overflow = null;

        foreach (string decl in css.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = decl.IndexOf(':');
            if (colon <= 0)
                continue;

            string prop = decl[..colon].Trim().ToLowerInvariant();
            string val = decl[(colon + 1)..]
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
                default:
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

    static bool IsInlineAstNode(HtmlEmailNode node) =>
        node is HtmlTextRunNode or HtmlLineBreakNode or HtmlLinkNode;

    static bool IsBlockOrBreak(HtmlEmailNode node) => node is not HtmlTextRunNode and not HtmlLinkNode and not HtmlImageNode;

    static bool HasQuoteClass(IElement el)
    {
        string? cls = el.GetAttribute("class");
        if (string.IsNullOrWhiteSpace(cls))
            return false;

        foreach (string token in cls.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (QuoteClasses.Contains(token))
                return true;
        }
        return false;
    }

    static bool IsSafeLinkHref(string? href) =>
        !string.IsNullOrWhiteSpace(href)
        && Uri.TryCreate(href, UriKind.Absolute, out var uri)
        && (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            || uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            || uri.Scheme.Equals("mailto", StringComparison.OrdinalIgnoreCase));

    static bool IsHttpUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url)
        && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            || uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase));

    static bool IsSafeImageSrc(string? src)
    {
        if (string.IsNullOrWhiteSpace(src))
            return false;

        return IsHttpUrl(src)
            || (src.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
                && !src.StartsWith("data:image/svg", StringComparison.OrdinalIgnoreCase));
    }

    static string? SanitizeColorValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        string trimmed = value.Trim();
        if (trimmed.Contains("!important", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed.Replace("!important", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();

        return SafeColorRegex().IsMatch(trimmed) ? trimmed : null;
    }

    static double? ParseFontSizePx(string value)
    {
        var m = FontSizeRegex().Match(value.Trim());
        if (!m.Success)
            return null;

        if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double num))
            return null;

        string unit = m.Groups[2].Value.ToLowerInvariant();
        double px = unit switch
        {
            "pt" => num * (96.0 / 72.0),
            "em" or "rem" => num * 14.0,
            _ => num
        };

        return Math.Clamp(px, 10.0, 44.0);
    }

    static int? ParseFirstPxToken(string value)
    {
        string? first = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return ParseDimensionPx(first);
    }

    static int? ParsePositiveInt(string? raw) =>
        string.IsNullOrWhiteSpace(raw)
            ? null
            : int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) && v > 0 ? v : null;

    static int? ParseDimensionPx(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        string trimmed = raw.Trim();
        if (trimmed.EndsWith('%'))
            return null;

        var m = DimensionRegex().Match(trimmed);
        return !m.Success
            ? null
            : int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) && v >= 0
            ? v
            : null;
    }

    static bool TryExtractSingleSmallIconSize(IReadOnlyList<HtmlEmailNode> children, out int iconPx)
    {
        iconPx = 0;
        int imageCount = 0;
        int detectedSize = 0;

        bool Visit(IReadOnlyList<HtmlEmailNode> nodes)
        {
            foreach (var node in nodes)
            {
                switch (node)
                {
                    case HtmlTextRunNode r:
                        if (!string.IsNullOrWhiteSpace(TrimZeroWidth(r.Text)))
                            return false;
                        break;
                    case HtmlImageNode img:
                        bool small = img.Width is > 0 and <= 56
                            || (img.Height is > 0 and <= 56 && img.Width is null or <= 56);
                        if (!small)
                            return false;
                        imageCount++;
                        if (imageCount > 1)
                            return false;
                        detectedSize = Math.Max(img.Width ?? 0, img.Height ?? 0);
                        break;
                    case HtmlContainerNode c:
                        if (!Visit(c.Children))
                            return false;
                        break;
                    case HtmlParagraphNode p:
                        if (!Visit(p.Children))
                            return false;
                        break;
                    case HtmlLinkNode l:
                        if (!Visit(l.Children))
                            return false;
                        break;
                    default:
                        return false;
                }
            }
            return true;
        }

        if (!Visit(children) || imageCount != 1)
            return false;

        iconPx = detectedSize;
        return true;
    }

    static bool TryExtractPlainInlineText(IReadOnlyList<HtmlEmailNode> children, out string text, out bool hasMultipleBlocks)
    {
        var sb = new System.Text.StringBuilder();
        int blockCount = 0;

        bool Visit(IReadOnlyList<HtmlEmailNode> nodes)
        {
            foreach (var node in nodes)
            {
                switch (node)
                {
                    case HtmlTextRunNode r:
                        _ = sb.Append(r.Text);
                        break;
                    case HtmlContainerNode c:
                        if (!Visit(c.Children))
                            return false;
                        break;
                    case HtmlParagraphNode p:
                        blockCount++;
                        if (!Visit(p.Children))
                            return false;
                        break;
                    case HtmlLinkNode l:
                        if (!Visit(l.Children))
                            return false;
                        break;
                    default:
                        return false;
                }
            }
            return true;
        }

        if (!Visit(children))
        {
            text = string.Empty;
            hasMultipleBlocks = false;
            return false;
        }

        text = TrimZeroWidth(sb.ToString()).Trim();
        hasMultipleBlocks = blockCount > 1;
        return true;
    }

    static string TrimZeroWidth(string value) =>
        value
            .Replace("\u200B", string.Empty, StringComparison.Ordinal)
            .Replace("\uFEFF", string.Empty, StringComparison.Ordinal)
            .Replace("\u034F", string.Empty, StringComparison.Ordinal)
            .Trim();

    static bool IsMarkerOrSeparatorCell(HtmlTableCellNode cell) =>
        TryExtractPlainInlineText(cell.Children, out string text, out bool multiBlock)
        && !multiBlock
        && text.Length > 0
        && IsBulletOrMarkerText(text);

    static bool IsBulletOrMarkerText(string text)
    {
        if (text.Length == 0)
            return false;

        if (ListMarkerRegex().IsMatch(text))
            return true;

        int elementCount = StringInfo.ParseCombiningCharacters(text).Length;
        return elementCount is >= 1 and <= 2 && !text.Any(char.IsAsciiLetterOrDigit);
    }

    static bool HasPercentWidth(IElement el)
    {
        string? widthAttr = el.GetAttribute("width")?.Trim();
        if (widthAttr is not null && widthAttr.EndsWith('%'))
            return true;

        string? style = el.GetAttribute("style");
        if (string.IsNullOrWhiteSpace(style))
            return false;

        foreach (string decl in style.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = decl.IndexOf(':');
            if (colon <= 0)
                continue;

            string prop = decl[..colon].Trim();
            if (!prop.Equals("width", StringComparison.OrdinalIgnoreCase))
                continue;

            string val = decl[(colon + 1)..]
                .Replace("!important", string.Empty, StringComparison.OrdinalIgnoreCase)
                .Trim();
            if (val.EndsWith('%'))
                return true;
        }

        return false;
    }

    static int? ParseCssDimensionPx(string style, string property)
    {
        if (string.IsNullOrWhiteSpace(style))
            return null;

        foreach (string decl in style.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = decl.IndexOf(':');
            if (colon <= 0)
                continue;
            string prop = decl[..colon].Trim();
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

    [GeneratedRegex(@"^(?:\(?\d{1,3}[.)]?|\(?[a-zA-Z][.)]|\[[xX✓✔\s]?\])$", RegexOptions.CultureInvariant)]
    private static partial Regex ListMarkerRegex();
}
