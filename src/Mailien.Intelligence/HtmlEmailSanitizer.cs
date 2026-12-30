using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Ganss.Xss;
using Mailien.Domain.Contracts;

namespace Mailien.Intelligence;

/// <summary>
/// Sanitizes untrusted email HTML using HtmlSanitizer (AngleSharp DOM parser),
/// stripping scripts, event handlers, dangerous URI schemes, embeds/objects/iframes,
/// and blocking remote images unless explicitly allowlisted.
/// </summary>
public sealed partial class HtmlEmailSanitizer : IHtmlEmailSanitizer
{
    public SanitizedHtmlResult Sanitize(string html, bool allowRemoteImages = false)
    {
        if (string.IsNullOrWhiteSpace(html))
            return new SanitizedHtmlResult(string.Empty, false, [], []);

        // Pre-normalize protocol-relative URLs (//host/...) so AngleSharp resolves them as https://.
        string normalized = ProtocolRelativeAttrRegex().Replace(html, "$1$2https://");
        normalized = ProtocolRelativeCssRegex().Replace(normalized, "$1https://");
        if (normalized.Contains("<style", StringComparison.OrdinalIgnoreCase))
            normalized = InlineStaticStyleRules(normalized);

        var blockedUrls = new List<string>();
        var blockedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var linkHosts = new List<string>();
        var linkHostSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void RecordBlocked(string url)
        {
            string trimmed = url.Trim();
            if (!string.IsNullOrEmpty(trimmed) && blockedSet.Add(trimmed))
                blockedUrls.Add(trimmed);
        }

        var sanitizer = new HtmlSanitizer();
        // Enforce strict allowlist: explicitly remove dangerous tags even if defaults ever change.
        foreach (string? tag in new[] { "script", "iframe", "object", "embed", "applet", "base", "meta", "noscript", "form", "input", "button", "textarea", "select", "link" })
            _ = sanitizer.AllowedTags.Remove(tag);

        // Allow safe email layout/formatting tags and data-blocked-src marker.
        _ = sanitizer.AllowedAttributes.Add("data-blocked-src");
        _ = sanitizer.AllowedAttributes.Add("background");
        _ = sanitizer.AllowedAttributes.Add("bgcolor");
        _ = sanitizer.AllowedAttributes.Add("cellpadding");
        _ = sanitizer.AllowedAttributes.Add("cellspacing");
        _ = sanitizer.AllowedAttributes.Add("border");
        _ = sanitizer.AllowedAttributes.Add("align");
        _ = sanitizer.AllowedAttributes.Add("valign");
        _ = sanitizer.AllowedAttributes.Add("width");
        _ = sanitizer.AllowedAttributes.Add("height");
        _ = sanitizer.AllowedAttributes.Add("alt");
        _ = sanitizer.AllowedAttributes.Add("title");
        _ = sanitizer.AllowedAttributes.Add("role");

        foreach (string cssProp in SafeInlinedCssProperties)
            _ = sanitizer.AllowedCssProperties.Add(cssProp);

        sanitizer.AllowedSchemes.Clear();
        _ = sanitizer.AllowedSchemes.Add("http");
        _ = sanitizer.AllowedSchemes.Add("https");
        _ = sanitizer.AllowedSchemes.Add("mailto");
        _ = sanitizer.AllowedSchemes.Add("cid");
        _ = sanitizer.AllowedSchemes.Add("data"); // restricted below to image/* only!

        sanitizer.AllowDataAttributes = false;
        sanitizer.KeepChildNodes = false;

        // Filter out javascript:, vbscript:, and non-image data: URIs (such as data:text/html).
        sanitizer.FilterUrl += (_, args) =>
        {
            string url = (args.OriginalUrl ?? string.Empty).Trim();
            if (url.Length == 0)
                return;

            string compact = WhitespaceRegex().Replace(url, string.Empty);
            if (compact.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
                || compact.StartsWith("vbscript:", StringComparison.OrdinalIgnoreCase)
                || (compact.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                    && !compact.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)))
            {
                args.SanitizedUrl = null;
                return;
            }

            if (compact.StartsWith("data:image/svg", StringComparison.OrdinalIgnoreCase))
            {
                // Block SVG data URIs because SVGs can carry active content/scripts.
                args.SanitizedUrl = null;
                return;
            }

            if (args.Tag is { NodeName: "A" }
                && Uri.TryCreate(url, UriKind.Absolute, out var linkUri)
                && (linkUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                    || linkUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
            {
                string host = linkUri.Host.ToLowerInvariant();
                if (!string.IsNullOrEmpty(host) && linkHostSet.Add(host))
                    linkHosts.Add(host);
            }
        };

        sanitizer.PostProcessDom += (_, args) =>
        {
            var doc = args.Document;

            // Remove any residual inline event handler attributes as defense-in-depth.
            foreach (var el in doc.QuerySelectorAll("*"))
            {
                var toRemove = new List<string>();
                foreach (var attr in el.Attributes)
                {
                    if (attr.Name.StartsWith("on", StringComparison.OrdinalIgnoreCase))
                        toRemove.Add(attr.Name);
                }
                foreach (string name in toRemove)
                    _ = el.RemoveAttribute(name);

                // Extract link hosts and enforce safe target attributes.
                if (el.NodeName.Equals("A", StringComparison.OrdinalIgnoreCase))
                {
                    string? href = el.GetAttribute("href")?.Trim();
                    if (!string.IsNullOrEmpty(href)
                        && Uri.TryCreate(href, UriKind.Absolute, out var uri)
                        && (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                            || uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
                    {
                        string host = uri.Host.ToLowerInvariant();
                        if (!string.IsNullOrEmpty(host) && linkHostSet.Add(host))
                            linkHosts.Add(host);
                        el.SetAttribute("rel", "noopener noreferrer nofollow");
                        el.SetAttribute("target", "_blank");
                    }
                }

                // Detect and optionally block external <img> src/srcset.
                if (el.NodeName.Equals("IMG", StringComparison.OrdinalIgnoreCase))
                {
                    string? src = el.GetAttribute("src")?.Trim();
                    if (IsRemoteHttpUrl(src))
                    {
                        if (!allowRemoteImages)
                        {
                            RecordBlocked(src!);
                            _ = el.RemoveAttribute("src");
                            el.SetAttribute("data-blocked-src", src!);
                        }
                    }

                    string? srcset = el.GetAttribute("srcset")?.Trim();
                    if (!string.IsNullOrEmpty(srcset) && ContainsRemoteHttpUrl(srcset))
                    {
                        if (!allowRemoteImages)
                        {
                            foreach (Match m in RemoteUrlInTextRegex().Matches(srcset))
                                RecordBlocked(m.Value);
                            _ = el.RemoveAttribute("srcset");
                        }
                    }
                }

                // Block remote background/poster attributes.
                foreach (string? mediaAttr in new[] { "background", "poster" })
                {
                    string? val = el.GetAttribute(mediaAttr)?.Trim();
                    if (IsRemoteHttpUrl(val) && !allowRemoteImages)
                    {
                        RecordBlocked(val!);
                        _ = el.RemoveAttribute(mediaAttr);
                    }
                }

                // Block remote CSS url(https://...) inside inline style attributes.
                string? style = el.GetAttribute("style");
                if (!string.IsNullOrEmpty(style) && CssRemoteUrlRegex().IsMatch(style) && !allowRemoteImages)
                {
                    foreach (Match m in CssRemoteUrlRegex().Matches(style))
                    {
                        string url = m.Groups[1].Value.Trim().Trim('"', '\'');
                        if (IsRemoteHttpUrl(url))
                            RecordBlocked(url);
                    }
                    el.SetAttribute("style", CssRemoteUrlRegex().Replace(style, "none"));
                }
            }
        };

        string sanitized = sanitizer.Sanitize(normalized);
        return new SanitizedHtmlResult(
            Html: sanitized,
            HasBlockedRemoteImages: blockedUrls.Count > 0,
            BlockedImageUrls: blockedUrls,
            LinkHosts: linkHosts);
    }

    public async Task<SanitizedHtmlResult> SanitizeForSenderAsync(
        string html,
        string senderEmail,
        string? threadId,
        ILocalStore store,
        bool defaultAllowRemoteImages = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        bool allow = defaultAllowRemoteImages;

        if (!allow && !string.IsNullOrWhiteSpace(senderEmail))
        {
            string normalized = senderEmail.Trim().ToLowerInvariant();
            allow = await store.IsRemoteImageAllowedAsync("sender", normalized, ct).ConfigureAwait(false);
            if (!allow)
            {
                int at = normalized.LastIndexOf('@');
                if (at >= 0 && at < normalized.Length - 1)
                {
                    string domain = normalized[(at + 1)..];
                    allow = await store.IsRemoteImageAllowedAsync("domain", domain, ct).ConfigureAwait(false);
                }
            }
        }

        if (!allow && !string.IsNullOrWhiteSpace(threadId))
            allow = await store.IsRemoteImageAllowedAsync("thread", threadId.Trim(), ct).ConfigureAwait(false);

        return Sanitize(html, allow);
    }

    /// <summary>
    /// Sanitizes untrusted email HTML for rendering inside a CSS-capable web engine
    /// while preserving &lt;style&gt; rules, tables, and @media queries.
    /// Injects a strict Content-Security-Policy meta tag that disables scripts and optionally
    /// blocks all remote images/subresources.
    /// </summary>
    public static SanitizedHtmlResult SanitizeForWebEngine(string html, bool allowRemoteImages = false)
    {
        if (string.IsNullOrWhiteSpace(html))
            return new SanitizedHtmlResult(string.Empty, false, [], []);

        string normalized = ProtocolRelativeAttrRegex().Replace(html, "$1$2https://");
        normalized = ProtocolRelativeCssRegex().Replace(normalized, "$1https://");

        var blockedUrls = new List<string>();
        var blockedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var linkHosts = new List<string>();
        var linkHostSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void RecordBlocked(string url)
        {
            string trimmed = url.Trim();
            if (!string.IsNullOrEmpty(trimmed) && blockedSet.Add(trimmed))
                blockedUrls.Add(trimmed);
        }

        void RecordLinkHost(string href)
        {
            if (Uri.TryCreate(href, UriKind.Absolute, out var uri)
                && (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                    || uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
            {
                string host = uri.Host.ToLowerInvariant();
                if (!string.IsNullOrEmpty(host) && linkHostSet.Add(host))
                    linkHosts.Add(host);
            }
        }

        var parser = new HtmlParser();
        using var doc = parser.ParseDocument(normalized);

        var forbiddenTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "SCRIPT", "IFRAME", "FRAME", "FRAMESET", "OBJECT", "EMBED", "APPLET",
            "BASE", "INPUT", "BUTTON", "TEXTAREA", "SELECT", "LINK",
            "NOSCRIPT", "SVG", "MATH"
        };

        var toRemove = new List<IElement>();
        var toUnwrap = new List<IElement>();
        foreach (var el in doc.QuerySelectorAll("*"))
        {
            if (el.TagName.Equals("FORM", StringComparison.OrdinalIgnoreCase))
            {
                toUnwrap.Add(el);
                continue;
            }

            if (forbiddenTags.Contains(el.TagName))
            {
                toRemove.Add(el);
                continue;
            }

            if (el.TagName.Equals("META", StringComparison.OrdinalIgnoreCase))
            {
                string? equiv = el.GetAttribute("http-equiv")?.Trim();
                if (string.Equals(equiv, "refresh", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(equiv, "content-security-policy", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(equiv, "content-security-policy-report-only", StringComparison.OrdinalIgnoreCase))
                {
                    toRemove.Add(el);
                }
            }
        }
        foreach (var el in toUnwrap)
        {
            if (el.Parent is { } parent)
            {
                while (el.FirstChild is { } child)
                    _ = parent.InsertBefore(child, el);
            }
            el.Remove();
        }
        foreach (var el in toRemove)
            el.Remove();

        foreach (var el in doc.QuerySelectorAll("*"))
        {
            // Strip inline event handlers and srcdoc.
            var attrsToRemove = new List<string>();
            foreach (var attr in el.Attributes)
            {
                if (attr.Name.StartsWith("on", StringComparison.OrdinalIgnoreCase)
                    || attr.Name.Equals("srcdoc", StringComparison.OrdinalIgnoreCase))
                {
                    attrsToRemove.Add(attr.Name);
                }
            }
            foreach (string name in attrsToRemove)
                _ = el.RemoveAttribute(name);

            foreach (string? navAttr in new[] { "href", "action", "formaction" })
            {
                string? val = el.GetAttribute(navAttr)?.Trim();
                if (string.IsNullOrEmpty(val))
                    continue;

                if (val.StartsWith('#'))
                    continue;

                string compact = WhitespaceRegex().Replace(val, string.Empty);
                if (compact.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
                    || compact.StartsWith("vbscript:", StringComparison.OrdinalIgnoreCase)
                    || compact.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                    || compact.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                    || !Uri.TryCreate(val, UriKind.Absolute, out var navUri)
                    || (!navUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                        && !navUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
                        && !navUri.Scheme.Equals("mailto", StringComparison.OrdinalIgnoreCase)))
                {
                    _ = el.RemoveAttribute(navAttr);
                }
                else
                {
                    RecordLinkHost(val);
                    if (navAttr == "href" && el.TagName.Equals("A", StringComparison.OrdinalIgnoreCase))
                    {
                        el.SetAttribute("target", "_blank");
                        el.SetAttribute("rel", "noopener noreferrer nofollow");
                    }
                }
            }

            if (el.TagName.Equals("IMG", StringComparison.OrdinalIgnoreCase))
            {
                string? src = el.GetAttribute("src")?.Trim();
                if (!string.IsNullOrEmpty(src))
                {
                    string compact = WhitespaceRegex().Replace(src, string.Empty);
                    if (compact.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
                        || compact.StartsWith("vbscript:", StringComparison.OrdinalIgnoreCase)
                        || compact.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                        || compact.StartsWith("data:image/svg", StringComparison.OrdinalIgnoreCase)
                        || (compact.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                            && !compact.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)))
                    {
                        _ = el.RemoveAttribute("src");
                    }
                    else if (IsRemoteHttpUrl(src) && !allowRemoteImages)
                    {
                        RecordBlocked(src);
                        _ = el.RemoveAttribute("src");
                        el.SetAttribute("data-blocked-src", src);
                    }
                }

                string? srcset = el.GetAttribute("srcset")?.Trim();
                if (!string.IsNullOrEmpty(srcset))
                {
                    if (!allowRemoteImages && ContainsRemoteHttpUrl(srcset))
                    {
                        foreach (Match m in RemoteUrlInTextRegex().Matches(srcset))
                            RecordBlocked(m.Value);
                        _ = el.RemoveAttribute("srcset");
                    }
                    else if (srcset.Contains("javascript:", StringComparison.OrdinalIgnoreCase)
                             || srcset.Contains("data:image/svg", StringComparison.OrdinalIgnoreCase)
                             || srcset.Contains("file:", StringComparison.OrdinalIgnoreCase))
                    {
                        _ = el.RemoveAttribute("srcset");
                    }
                }
            }

            foreach (string? mediaAttr in new[] { "background", "poster" })
            {
                string? val = el.GetAttribute(mediaAttr)?.Trim();
                if (string.IsNullOrEmpty(val))
                    continue;

                string compact = WhitespaceRegex().Replace(val, string.Empty);
                if (compact.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
                    || compact.StartsWith("vbscript:", StringComparison.OrdinalIgnoreCase)
                    || compact.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                    || compact.StartsWith("data:image/svg", StringComparison.OrdinalIgnoreCase)
                    || (compact.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                        && !compact.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)))
                {
                    _ = el.RemoveAttribute(mediaAttr);
                }
                else if (IsRemoteHttpUrl(val) && !allowRemoteImages)
                {
                    RecordBlocked(val);
                    _ = el.RemoveAttribute(mediaAttr);
                }
            }

            string? styleAttr = el.GetAttribute("style");
            if (!string.IsNullOrEmpty(styleAttr))
            {
                string cleanedStyle = SanitizeCssText(styleAttr, allowRemoteImages, RecordBlocked);
                if (cleanedStyle.Length == 0)
                    _ = el.RemoveAttribute("style");
                else if (!string.Equals(cleanedStyle, styleAttr, StringComparison.Ordinal))
                    el.SetAttribute("style", cleanedStyle);
            }
        }

        foreach (var styleEl in doc.QuerySelectorAll("style"))
        {
            string css = styleEl.TextContent ?? string.Empty;
            styleEl.TextContent = SanitizeCssText(css, allowRemoteImages, RecordBlocked);
        }

        IElement? head = doc.Head;
        if (head is null)
        {
            head = doc.CreateElement("head");
            if (doc.DocumentElement is not null)
                _ = doc.DocumentElement.InsertBefore(head, doc.DocumentElement.FirstChild);
        }

        var baseStyle = doc.CreateElement("style");
        baseStyle.TextContent = """
            * { box-sizing: border-box; }
            html, body { margin: 0; padding: 10px; font-family: system-ui, -apple-system, sans-serif; font-size: 14px; line-height: 1.5; background-color: #ffffff; color: #1a1d21; color-scheme: light; word-wrap: break-word; overflow-wrap: break-word; -webkit-text-size-adjust: 100%; }
            img { max-width: 100% !important; height: auto !important; }
            table { max-width: 100% !important; }
            a { color: #1d4ed8; }
            """;

        var viewportMeta = doc.CreateElement("meta");
        viewportMeta.SetAttribute("name", "viewport");
        viewportMeta.SetAttribute("content", "width=device-width, initial-scale=1.0");

        var cspMeta = doc.CreateElement("meta");
        cspMeta.SetAttribute("http-equiv", "Content-Security-Policy");
        cspMeta.SetAttribute("content", allowRemoteImages
            ? "default-src 'none'; script-src 'none'; style-src 'unsafe-inline'; img-src data: http: https:; font-src data:;"
            : "default-src 'none'; script-src 'none'; style-src 'unsafe-inline'; img-src data:; font-src data:;");

        var charsetMeta = doc.CreateElement("meta");
        charsetMeta.SetAttribute("charset", "utf-8");

        var firstChild = head.FirstChild;
        _ = head.InsertBefore(charsetMeta, firstChild);
        _ = head.InsertBefore(viewportMeta, firstChild);
        _ = head.InsertBefore(cspMeta, firstChild);
        _ = head.InsertBefore(baseStyle, firstChild);

        return new SanitizedHtmlResult(
            Html: doc.DocumentElement?.OuterHtml ?? string.Empty,
            HasBlockedRemoteImages: blockedUrls.Count > 0,
            BlockedImageUrls: blockedUrls,
            LinkHosts: linkHosts);
    }

    static string SanitizeCssText(string css, bool allowRemoteImages, Action<string> recordBlocked)
    {
        if (string.IsNullOrWhiteSpace(css))
            return string.Empty;

        string cleaned = CssImportRegex().Replace(css, string.Empty);
        cleaned = CssUnsafeExprRegex().Replace(cleaned, string.Empty);
        cleaned = CssRemoteUrlRegex().Replace(cleaned, match =>
        {
            string inner = match.Groups[1].Value.Trim().Trim('"', '\'');
            string compact = WhitespaceRegex().Replace(inner, string.Empty);
            if (IsRemoteHttpUrl(inner))
            {
                if (!allowRemoteImages)
                {
                    recordBlocked(inner);
                    return "none";
                }
                return match.Value;
            }

            return compact.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
                && !compact.StartsWith("data:image/svg", StringComparison.OrdinalIgnoreCase)
                ? match.Value
                : "none";
        });

        return cleaned;
    }

    [GeneratedRegex(@"@import\b[^;]*;?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssImportRegex();

    [GeneratedRegex(@"(?:expression\s*\([^)]*\)|behavior\s*:[^;}]*|-moz-binding\s*:[^;}]*|javascript\s*:[^;}]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssUnsafeExprRegex();

    static bool IsRemoteHttpUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url)
        && (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    static bool ContainsRemoteHttpUrl(string text) =>
        text.Contains("http://", StringComparison.OrdinalIgnoreCase)
        || text.Contains("https://", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"(\b(?:src|poster|background|href|action|formaction)\s*=\s*)([""'])\s*//", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProtocolRelativeAttrRegex();

    [GeneratedRegex(@"(url\(\s*[""']?)\s*//", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProtocolRelativeCssRegex();

    static readonly HashSet<string> SafeInlinedCssProperties =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "display",
        "visibility",
        "opacity",
        "color",
        "background-color",
        "background",
        "font",
        "font-size",
        "font-weight",
        "font-style",
        "font-family",
        "text-align",
        "text-decoration",
        "text-decoration-line",
        "text-transform",
        "line-height",
        "padding",
        "padding-top",
        "padding-right",
        "padding-bottom",
        "padding-left",
        "margin",
        "margin-top",
        "margin-right",
        "margin-bottom",
        "margin-left",
        "border-radius",
        "width",
        "max-width",
        "height"
    ];

    static string InlineStaticStyleRules(string html)
    {
        var parser = new HtmlParser();
        using var doc = parser.ParseDocument(html);
        if (doc.Body is null)
            return html;

        var rules = new List<(string Selector, (int Ids, int Classes, int Tags) Specificity, int Order, List<(string Prop, string Value, bool Important)> Declarations)>();
        int order = 0;
        foreach (var styleEl in doc.QuerySelectorAll("style"))
        {
            string css = styleEl.TextContent;
            if (string.IsNullOrWhiteSpace(css))
                continue;

            string stripped = StripCssCommentsAndAtBlocks(css);
            foreach (Match ruleMatch in CssRuleBlockRegex().Matches(stripped))
            {
                string selectorList = ruleMatch.Groups[1].Value;
                string rawDecls = ruleMatch.Groups[2].Value;
                var safeDecls = ParseSafeStaticDeclarations(rawDecls);
                if (safeDecls.Count == 0)
                    continue;

                foreach (string rawSelector in selectorList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (rawSelector.Length == 0 || rawSelector.Contains(':', StringComparison.Ordinal))
                        continue;
                    rules.Add((rawSelector, ComputeSelectorSpecificity(rawSelector), order++, safeDecls));
                }
            }
        }

        if (rules.Count == 0)
            return html;

        // Sort in ascending CSS cascade order: lowest specificity first, document order for ties.
        rules.Sort((a, b) =>
        {
            int cmp = a.Specificity.Ids.CompareTo(b.Specificity.Ids);
            if (cmp != 0) return cmp;
            cmp = a.Specificity.Classes.CompareTo(b.Specificity.Classes);
            if (cmp != 0) return cmp;
            cmp = a.Specificity.Tags.CompareTo(b.Specificity.Tags);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        });

        var appliedByElement = new Dictionary<IElement, Dictionary<string, (string Value, bool Important)>>();
        foreach (var (selector, _, _, decls) in rules)
        {
            IHtmlCollection<IElement> matches;
            try
            {
                matches = doc.Body.QuerySelectorAll(selector);
            }
            catch
            {
                continue;
            }

            foreach (var el in matches)
            {
                if (!appliedByElement.TryGetValue(el, out var map))
                {
                    map = [with(StringComparer.OrdinalIgnoreCase)];
                    appliedByElement[el] = map;
                }

                foreach (var (prop, val, important) in decls)
                {
                    if (!map.TryGetValue(prop, out var existing) || important || !existing.Important)
                        map[prop] = (val, important);
                }
            }
        }

        if (appliedByElement.Count == 0)
            return html;

        bool changed = false;
        foreach (var (el, map) in appliedByElement)
        {
            string inlineStyle = el.GetAttribute("style") ?? string.Empty;
            bool hasNonNoneDisplay = HasNonNoneInlineDisplay(inlineStyle);

            var normalSb = new System.Text.StringBuilder();
            var importantSb = new System.Text.StringBuilder();
            foreach (var (prop, (val, important)) in map)
            {
                if (prop.Equals("display", StringComparison.OrdinalIgnoreCase)
                    && val.Equals("none", StringComparison.OrdinalIgnoreCase)
                    && hasNonNoneDisplay)
                {
                    continue;
                }

                if (important && !HasImportantInlineProperty(inlineStyle, prop))
                    _ = importantSb.Append(prop).Append(':').Append(val).Append(';');
                else
                    _ = normalSb.Append(prop).Append(':').Append(val).Append(';');
            }

            if (normalSb.Length == 0 && importantSb.Length == 0)
                continue;

            // Normal <style> declarations precede inline style="...", while !important <style> rules
            // follow non-important inline styles to match standard CSS cascade behavior.
            string merged = string.IsNullOrWhiteSpace(inlineStyle)
                ? $"{normalSb}{importantSb}"
                : $"{normalSb}{inlineStyle.TrimEnd(';')};{importantSb}";
            el.SetAttribute("style", merged);
            changed = true;
        }

        return changed ? doc.Body.InnerHtml : html;
    }

    static (int Ids, int Classes, int Tags) ComputeSelectorSpecificity(string selector)
    {
        int ids = 0;
        int classes = 0;
        int tags = 0;
        int i = 0;
        while (i < selector.Length)
        {
            char ch = selector[i];
            if (ch == '#')
            {
                ids++;
                i++;
                while (i < selector.Length && IsIdentChar(selector[i])) i++;
            }
            else if (ch == '.')
            {
                classes++;
                i++;
                while (i < selector.Length && IsIdentChar(selector[i])) i++;
            }
            else if (ch == '[')
            {
                classes++;
                int close = selector.IndexOf(']', i + 1);
                i = close >= 0 ? close + 1 : selector.Length;
            }
            else if (char.IsLetter(ch))
            {
                tags++;
                while (i < selector.Length && IsIdentChar(selector[i])) i++;
            }
            else
            {
                i++;
            }
        }
        return (ids, classes, tags);
    }

    static bool IsIdentChar(char ch) => char.IsLetterOrDigit(ch) || ch is '-' or '_';

    static bool HasImportantInlineProperty(string inlineStyle, string property)
    {
        if (string.IsNullOrWhiteSpace(inlineStyle))
            return false;

        foreach (string decl in inlineStyle.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = decl.IndexOf(':');
            if (colon <= 0)
                continue;

            string prop = decl[..colon].Trim();
            if (prop.Equals(property, StringComparison.OrdinalIgnoreCase)
                && decl[(colon + 1)..].Contains("!important", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    static List<(string Prop, string Value, bool Important)> ParseSafeStaticDeclarations(string rawDecls)
    {
        var list = new List<(string Prop, string Value, bool Important)>();
        foreach (string decl in rawDecls.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = decl.IndexOf(':');
            if (colon <= 0)
                continue;

            string prop = decl[..colon].Trim().ToLowerInvariant();
            if (!SafeInlinedCssProperties.Contains(prop))
                continue;

            string rawVal = decl[(colon + 1)..].Trim();
            if (rawVal.Length == 0
                || rawVal.Contains("url(", StringComparison.OrdinalIgnoreCase)
                || rawVal.Contains("expression(", StringComparison.OrdinalIgnoreCase)
                || rawVal.Contains("javascript:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            bool important = rawVal.Contains("!important", StringComparison.OrdinalIgnoreCase);
            string cleanVal = important
                ? rawVal.Replace("!important", string.Empty, StringComparison.OrdinalIgnoreCase).Trim()
                : rawVal;
            if (cleanVal.Length == 0)
                continue;

            // Only inline display:none from stylesheets (avoids overriding block/table semantics).
            if (prop == "display" && !cleanVal.Equals("none", StringComparison.OrdinalIgnoreCase))
                continue;

            list.Add((prop, cleanVal, important));
        }
        return list;
    }

    static string StripCssCommentsAndAtBlocks(string css)
    {
        string noComments = CssCommentRegex().Replace(css, string.Empty);
        var sb = new System.Text.StringBuilder(noComments.Length);
        int i = 0;

        while (i < noComments.Length)
        {
            if (noComments[i] == '@')
            {
                // Skip @media/@supports/@keyframes blocks or single-line @import/@charset statements.
                while (i < noComments.Length && noComments[i] != '{' && noComments[i] != ';')
                    i++;
                if (i >= noComments.Length)
                    break;
                if (noComments[i] == ';')
                {
                    i++;
                    continue;
                }

                int depth = 0;
                while (i < noComments.Length)
                {
                    if (noComments[i] == '{')
                    {
                        depth++;
                    }
                    else if (noComments[i] == '}')
                    {
                        depth--;
                        if (depth == 0)
                        {
                            i++;
                            break;
                        }
                    }
                    i++;
                }
                continue;
            }

            _ = sb.Append(noComments[i]);
            i++;
        }

        return sb.ToString();
    }

    static bool HasNonNoneInlineDisplay(string inlineStyle)
    {
        if (string.IsNullOrWhiteSpace(inlineStyle))
            return false;

        foreach (string decl in inlineStyle.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = decl.IndexOf(':');
            if (colon <= 0)
                continue;

            string prop = decl[..colon].Trim();
            if (!prop.Equals("display", StringComparison.OrdinalIgnoreCase))
                continue;

            string val = decl[(colon + 1)..].Replace("!important", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
            if (!val.Equals("none", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    [GeneratedRegex(@"/\*[\s\S]*?\*/", RegexOptions.CultureInvariant)]
    private static partial Regex CssCommentRegex();

    [GeneratedRegex(@"([^{}]+)\{([^{}]*)\}", RegexOptions.CultureInvariant)]
    private static partial Regex CssRuleBlockRegex();

    [GeneratedRegex(@"url\(\s*([^)]+)\s*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssRemoteUrlRegex();

    [GeneratedRegex(@"https?://[^\s,]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RemoteUrlInTextRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
