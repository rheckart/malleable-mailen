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
        var normalized = ProtocolRelativeAttrRegex().Replace(html, "$1$2https://");
        normalized = ProtocolRelativeCssRegex().Replace(normalized, "$1https://");
        if (normalized.Contains("<style", StringComparison.OrdinalIgnoreCase))
            normalized = ApplyStaticStyleDisplayNone(normalized);

        var blockedUrls = new List<string>();
        var blockedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var linkHosts = new List<string>();
        var linkHostSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void RecordBlocked(string url)
        {
            var trimmed = url.Trim();
            if (!string.IsNullOrEmpty(trimmed) && blockedSet.Add(trimmed))
                blockedUrls.Add(trimmed);
        }

        var sanitizer = new HtmlSanitizer();
        // Enforce strict allowlist: explicitly remove dangerous tags even if defaults ever change.
        foreach (var tag in new[] { "script", "iframe", "object", "embed", "applet", "base", "meta", "noscript", "form", "input", "button", "textarea", "select", "link" })
            sanitizer.AllowedTags.Remove(tag);

        // Allow safe email layout/formatting tags and data-blocked-src marker.
        sanitizer.AllowedAttributes.Add("data-blocked-src");
        sanitizer.AllowedAttributes.Add("background");
        sanitizer.AllowedAttributes.Add("bgcolor");
        sanitizer.AllowedAttributes.Add("cellpadding");
        sanitizer.AllowedAttributes.Add("cellspacing");
        sanitizer.AllowedAttributes.Add("border");
        sanitizer.AllowedAttributes.Add("align");
        sanitizer.AllowedAttributes.Add("valign");
        sanitizer.AllowedAttributes.Add("width");
        sanitizer.AllowedAttributes.Add("height");
        sanitizer.AllowedAttributes.Add("alt");
        sanitizer.AllowedAttributes.Add("title");

        sanitizer.AllowedSchemes.Clear();
        sanitizer.AllowedSchemes.Add("http");
        sanitizer.AllowedSchemes.Add("https");
        sanitizer.AllowedSchemes.Add("mailto");
        sanitizer.AllowedSchemes.Add("cid");
        sanitizer.AllowedSchemes.Add("data"); // restricted below to image/* only!

        sanitizer.AllowDataAttributes = false;
        sanitizer.KeepChildNodes = false;

        // Filter out javascript:, vbscript:, and non-image data: URIs (such as data:text/html).
        sanitizer.FilterUrl += (_, args) =>
        {
            var url = (args.OriginalUrl ?? string.Empty).Trim();
            if (url.Length == 0)
                return;

            var compact = Regex.Replace(url, @"\s+", string.Empty);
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
                var host = linkUri.Host.ToLowerInvariant();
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
                foreach (var name in toRemove)
                    el.RemoveAttribute(name);

                // Extract link hosts and enforce safe target attributes.
                if (el.NodeName.Equals("A", StringComparison.OrdinalIgnoreCase))
                {
                    var href = el.GetAttribute("href")?.Trim();
                    if (!string.IsNullOrEmpty(href)
                        && Uri.TryCreate(href, UriKind.Absolute, out var uri)
                        && (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                            || uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
                    {
                        var host = uri.Host.ToLowerInvariant();
                        if (!string.IsNullOrEmpty(host) && linkHostSet.Add(host))
                            linkHosts.Add(host);
                        el.SetAttribute("rel", "noopener noreferrer nofollow");
                        el.SetAttribute("target", "_blank");
                    }
                }

                // Detect and optionally block external <img> src/srcset.
                if (el.NodeName.Equals("IMG", StringComparison.OrdinalIgnoreCase))
                {
                    var src = el.GetAttribute("src")?.Trim();
                    if (IsRemoteHttpUrl(src))
                    {
                        if (!allowRemoteImages)
                        {
                            RecordBlocked(src!);
                            el.RemoveAttribute("src");
                            el.SetAttribute("data-blocked-src", src!);
                        }
                    }

                    var srcset = el.GetAttribute("srcset")?.Trim();
                    if (!string.IsNullOrEmpty(srcset) && ContainsRemoteHttpUrl(srcset))
                    {
                        if (!allowRemoteImages)
                        {
                            foreach (Match m in RemoteUrlInTextRegex().Matches(srcset))
                                RecordBlocked(m.Value);
                            el.RemoveAttribute("srcset");
                        }
                    }
                }

                // Block remote background/poster attributes.
                foreach (var mediaAttr in new[] { "background", "poster" })
                {
                    var val = el.GetAttribute(mediaAttr)?.Trim();
                    if (IsRemoteHttpUrl(val) && !allowRemoteImages)
                    {
                        RecordBlocked(val!);
                        el.RemoveAttribute(mediaAttr);
                    }
                }

                // Block remote CSS url(https://...) inside inline style attributes.
                var style = el.GetAttribute("style");
                if (!string.IsNullOrEmpty(style) && CssRemoteUrlRegex().IsMatch(style) && !allowRemoteImages)
                {
                    foreach (Match m in CssRemoteUrlRegex().Matches(style))
                    {
                        var url = m.Groups[1].Value.Trim().Trim('"', '\'');
                        if (IsRemoteHttpUrl(url))
                            RecordBlocked(url);
                    }
                    el.SetAttribute("style", CssRemoteUrlRegex().Replace(style, "none"));
                }
            }
        };

        var sanitized = sanitizer.Sanitize(normalized);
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
        var allow = defaultAllowRemoteImages;

        if (!allow && !string.IsNullOrWhiteSpace(senderEmail))
        {
            var normalized = senderEmail.Trim().ToLowerInvariant();
            allow = await store.IsRemoteImageAllowedAsync("sender", normalized, ct).ConfigureAwait(false);
            if (!allow)
            {
                var at = normalized.LastIndexOf('@');
                if (at >= 0 && at < normalized.Length - 1)
                {
                    var domain = normalized[(at + 1)..];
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
    /// (such as Starling.Engine) while preserving &lt;style&gt; rules, tables, and @media queries.
    /// Injects a strict Content-Security-Policy meta tag that disables scripts and optionally
    /// blocks all remote images/subresources.
    /// </summary>
    public static SanitizedHtmlResult SanitizeForWebEngine(string html, bool allowRemoteImages = false)
    {
        if (string.IsNullOrWhiteSpace(html))
            return new SanitizedHtmlResult(string.Empty, false, [], []);

        var normalized = ProtocolRelativeAttrRegex().Replace(html, "$1$2https://");
        normalized = ProtocolRelativeCssRegex().Replace(normalized, "$1https://");

        var blockedUrls = new List<string>();
        var blockedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var linkHosts = new List<string>();
        var linkHostSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void RecordBlocked(string url)
        {
            var trimmed = url.Trim();
            if (!string.IsNullOrEmpty(trimmed) && blockedSet.Add(trimmed))
                blockedUrls.Add(trimmed);
        }

        void RecordLinkHost(string href)
        {
            if (Uri.TryCreate(href, UriKind.Absolute, out var uri)
                && (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                    || uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
            {
                var host = uri.Host.ToLowerInvariant();
                if (!string.IsNullOrEmpty(host) && linkHostSet.Add(host))
                    linkHosts.Add(host);
            }
        }

        var parser = new HtmlParser();
        using var doc = parser.ParseDocument(normalized);

        var forbiddenTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "SCRIPT", "IFRAME", "FRAME", "FRAMESET", "OBJECT", "EMBED", "APPLET",
            "BASE", "FORM", "INPUT", "BUTTON", "TEXTAREA", "SELECT", "LINK",
            "NOSCRIPT", "SVG", "MATH"
        };

        var toRemove = new List<IElement>();
        foreach (var el in doc.QuerySelectorAll("*"))
        {
            if (forbiddenTags.Contains(el.TagName))
            {
                toRemove.Add(el);
                continue;
            }

            if (el.TagName.Equals("META", StringComparison.OrdinalIgnoreCase))
            {
                var equiv = el.GetAttribute("http-equiv")?.Trim();
                if (string.Equals(equiv, "refresh", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(equiv, "content-security-policy", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(equiv, "content-security-policy-report-only", StringComparison.OrdinalIgnoreCase))
                {
                    toRemove.Add(el);
                }
            }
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
            foreach (var name in attrsToRemove)
                el.RemoveAttribute(name);

            foreach (var navAttr in new[] { "href", "action", "formaction" })
            {
                var val = el.GetAttribute(navAttr)?.Trim();
                if (string.IsNullOrEmpty(val))
                    continue;

                if (val.StartsWith('#'))
                    continue;

                var compact = Regex.Replace(val, @"\s+", string.Empty);
                if (compact.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
                    || compact.StartsWith("vbscript:", StringComparison.OrdinalIgnoreCase)
                    || compact.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                    || compact.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                    || !Uri.TryCreate(val, UriKind.Absolute, out var navUri)
                    || (!navUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                        && !navUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
                        && !navUri.Scheme.Equals("mailto", StringComparison.OrdinalIgnoreCase)))
                {
                    el.RemoveAttribute(navAttr);
                }
                else
                {
                    RecordLinkHost(val);
                }
            }

            if (el.TagName.Equals("IMG", StringComparison.OrdinalIgnoreCase))
            {
                var src = el.GetAttribute("src")?.Trim();
                if (!string.IsNullOrEmpty(src))
                {
                    var compact = Regex.Replace(src, @"\s+", string.Empty);
                    if (compact.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
                        || compact.StartsWith("vbscript:", StringComparison.OrdinalIgnoreCase)
                        || compact.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                        || compact.StartsWith("data:image/svg", StringComparison.OrdinalIgnoreCase)
                        || (compact.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                            && !compact.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)))
                    {
                        el.RemoveAttribute("src");
                    }
                    else if (IsRemoteHttpUrl(src) && !allowRemoteImages)
                    {
                        RecordBlocked(src);
                        el.RemoveAttribute("src");
                        el.SetAttribute("data-blocked-src", src);
                    }
                }

                var srcset = el.GetAttribute("srcset")?.Trim();
                if (!string.IsNullOrEmpty(srcset))
                {
                    if (!allowRemoteImages && ContainsRemoteHttpUrl(srcset))
                    {
                        foreach (Match m in RemoteUrlInTextRegex().Matches(srcset))
                            RecordBlocked(m.Value);
                        el.RemoveAttribute("srcset");
                    }
                    else if (srcset.Contains("javascript:", StringComparison.OrdinalIgnoreCase)
                             || srcset.Contains("data:image/svg", StringComparison.OrdinalIgnoreCase)
                             || srcset.Contains("file:", StringComparison.OrdinalIgnoreCase))
                    {
                        el.RemoveAttribute("srcset");
                    }
                }
            }

            foreach (var mediaAttr in new[] { "background", "poster" })
            {
                var val = el.GetAttribute(mediaAttr)?.Trim();
                if (string.IsNullOrEmpty(val))
                    continue;

                var compact = Regex.Replace(val, @"\s+", string.Empty);
                if (compact.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
                    || compact.StartsWith("vbscript:", StringComparison.OrdinalIgnoreCase)
                    || compact.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                    || compact.StartsWith("data:image/svg", StringComparison.OrdinalIgnoreCase)
                    || (compact.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                        && !compact.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)))
                {
                    el.RemoveAttribute(mediaAttr);
                }
                else if (IsRemoteHttpUrl(val) && !allowRemoteImages)
                {
                    RecordBlocked(val);
                    el.RemoveAttribute(mediaAttr);
                }
            }

            var styleAttr = el.GetAttribute("style");
            if (!string.IsNullOrEmpty(styleAttr))
            {
                var cleanedStyle = SanitizeCssText(styleAttr, allowRemoteImages, RecordBlocked);
                if (cleanedStyle.Length == 0)
                    el.RemoveAttribute("style");
                else if (!string.Equals(cleanedStyle, styleAttr, StringComparison.Ordinal))
                    el.SetAttribute("style", cleanedStyle);
            }
        }

        foreach (var styleEl in doc.QuerySelectorAll("style"))
        {
            var css = styleEl.TextContent ?? string.Empty;
            styleEl.TextContent = SanitizeCssText(css, allowRemoteImages, RecordBlocked);
        }

        IElement? head = doc.Head;
        if (head is null)
        {
            head = doc.CreateElement("head");
            if (doc.DocumentElement is not null)
                doc.DocumentElement.InsertBefore(head, doc.DocumentElement.FirstChild);
        }

        var baseStyle = doc.CreateElement("style");
        baseStyle.TextContent = """
            html, body { margin: 0; padding: 12px; font-family: system-ui, -apple-system, sans-serif; font-size: 14px; line-height: 1.5; background-color: #ffffff; color: #1a1d21; word-wrap: break-word; overflow-wrap: break-word; }
            img { max-width: 100%; height: auto; }
            a { color: #1d4ed8; }
            @media (prefers-color-scheme: dark) {
              html, body { background-color: #161b18; color: #e4ece7; }
              a { color: #7ab89d; }
            }
            """;

        var cspMeta = doc.CreateElement("meta");
        cspMeta.SetAttribute("http-equiv", "Content-Security-Policy");
        cspMeta.SetAttribute("content", allowRemoteImages
            ? "default-src 'none'; script-src 'none'; style-src 'unsafe-inline'; img-src data: http: https:; font-src data:;"
            : "default-src 'none'; script-src 'none'; style-src 'unsafe-inline'; img-src data:; font-src data:;");

        var charsetMeta = doc.CreateElement("meta");
        charsetMeta.SetAttribute("charset", "utf-8");

        var firstChild = head.FirstChild;
        head.InsertBefore(charsetMeta, firstChild);
        head.InsertBefore(cspMeta, firstChild);
        head.InsertBefore(baseStyle, firstChild);

        return new SanitizedHtmlResult(
            Html: doc.DocumentElement?.OuterHtml ?? string.Empty,
            HasBlockedRemoteImages: blockedUrls.Count > 0,
            BlockedImageUrls: blockedUrls,
            LinkHosts: linkHosts);
    }

    private static string SanitizeCssText(string css, bool allowRemoteImages, Action<string> recordBlocked)
    {
        if (string.IsNullOrWhiteSpace(css))
            return string.Empty;

        var cleaned = CssImportRegex().Replace(css, string.Empty);
        cleaned = CssUnsafeExprRegex().Replace(cleaned, string.Empty);
        cleaned = CssRemoteUrlRegex().Replace(cleaned, match =>
        {
            var inner = match.Groups[1].Value.Trim().Trim('"', '\'');
            var compact = Regex.Replace(inner, @"\s+", string.Empty);
            if (IsRemoteHttpUrl(inner))
            {
                if (!allowRemoteImages)
                {
                    recordBlocked(inner);
                    return "none";
                }
                return match.Value;
            }

            if (compact.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
                && !compact.StartsWith("data:image/svg", StringComparison.OrdinalIgnoreCase))
            {
                return match.Value;
            }

            return "none";
        });

        return cleaned;
    }

    [GeneratedRegex(@"@import\b[^;]*;?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssImportRegex();

    [GeneratedRegex(@"(?:expression\s*\([^)]*\)|behavior\s*:[^;}]*|-moz-binding\s*:[^;}]*|javascript\s*:[^;}]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssUnsafeExprRegex();

    private static bool IsRemoteHttpUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url)
        && (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    private static bool ContainsRemoteHttpUrl(string text) =>
        text.Contains("http://", StringComparison.OrdinalIgnoreCase)
        || text.Contains("https://", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"(\b(?:src|poster|background|href|action|formaction)\s*=\s*)([""'])\s*//", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProtocolRelativeAttrRegex();

    [GeneratedRegex(@"(url\(\s*[""']?)\s*//", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProtocolRelativeCssRegex();

    private static string ApplyStaticStyleDisplayNone(string html)
    {
        var parser = new HtmlParser();
        using var doc = parser.ParseDocument(html);
        if (doc.Body is null)
            return html;

        var hiddenClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hiddenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var styleEl in doc.QuerySelectorAll("style"))
        {
            var css = styleEl.TextContent;
            if (string.IsNullOrWhiteSpace(css))
                continue;

            var stripped = StripCssCommentsAndAtBlocks(css);
            foreach (Match ruleMatch in CssRuleBlockRegex().Matches(stripped))
            {
                var selectorList = ruleMatch.Groups[1].Value;
                var declarations = ruleMatch.Groups[2].Value;
                if (!CssDisplayNoneRegex().IsMatch(declarations))
                    continue;

                foreach (var rawSelector in selectorList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (SimpleClassSelectorRegex().IsMatch(rawSelector))
                        hiddenClasses.Add(rawSelector[1..]);
                    else if (SimpleIdSelectorRegex().IsMatch(rawSelector))
                        hiddenIds.Add(rawSelector[1..]);
                }
            }
        }

        if (hiddenClasses.Count == 0 && hiddenIds.Count == 0)
            return html;

        var changed = false;
        foreach (var el in doc.Body.QuerySelectorAll("*"))
        {
            var matched = false;
            if (!string.IsNullOrEmpty(el.Id) && hiddenIds.Contains(el.Id))
            {
                matched = true;
            }
            else if (hiddenClasses.Count > 0 && el.ClassList.Length > 0)
            {
                foreach (var cls in el.ClassList)
                {
                    if (hiddenClasses.Contains(cls))
                    {
                        matched = true;
                        break;
                    }
                }
            }

            if (!matched)
                continue;

            var inlineStyle = el.GetAttribute("style") ?? string.Empty;
            if (HasNonNoneInlineDisplay(inlineStyle))
                continue;

            var updatedStyle = string.IsNullOrWhiteSpace(inlineStyle)
                ? "display:none;"
                : inlineStyle.TrimEnd().EndsWith(';')
                    ? $"{inlineStyle}display:none;"
                    : $"{inlineStyle};display:none;";
            el.SetAttribute("style", updatedStyle);
            changed = true;
        }

        return changed ? doc.Body.InnerHtml : html;
    }

    private static string StripCssCommentsAndAtBlocks(string css)
    {
        var noComments = CssCommentRegex().Replace(css, string.Empty);
        var sb = new System.Text.StringBuilder(noComments.Length);
        var i = 0;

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

                var depth = 0;
                while (i < noComments.Length)
                {
                    if (noComments[i] == '{')
                        depth++;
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

            sb.Append(noComments[i]);
            i++;
        }

        return sb.ToString();
    }

    private static bool HasNonNoneInlineDisplay(string inlineStyle)
    {
        if (string.IsNullOrWhiteSpace(inlineStyle))
            return false;

        foreach (var decl in inlineStyle.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = decl.IndexOf(':');
            if (colon <= 0)
                continue;

            var prop = decl[..colon].Trim();
            if (!prop.Equals("display", StringComparison.OrdinalIgnoreCase))
                continue;

            var val = decl[(colon + 1)..].Replace("!important", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
            if (!val.Equals("none", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    [GeneratedRegex(@"/\*[\s\S]*?\*/", RegexOptions.CultureInvariant)]
    private static partial Regex CssCommentRegex();

    [GeneratedRegex(@"([^{}]+)\{([^{}]*)\}", RegexOptions.CultureInvariant)]
    private static partial Regex CssRuleBlockRegex();

    [GeneratedRegex(@"(?:^|;)\s*display\s*:\s*none(?:\s*!important)?\s*(?:;|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssDisplayNoneRegex();

    [GeneratedRegex(@"^\.[a-zA-Z_-][a-zA-Z0-9_-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex SimpleClassSelectorRegex();

    [GeneratedRegex(@"^#[a-zA-Z_-][a-zA-Z0-9_-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex SimpleIdSelectorRegex();

    [GeneratedRegex(@"url\(\s*([^)]+)\s*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssRemoteUrlRegex();

    [GeneratedRegex(@"https?://[^\s,]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RemoteUrlInTextRegex();
}
