using System.Text.RegularExpressions;
using AngleSharp.Dom;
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

    [GeneratedRegex(@"url\(\s*([^)]+)\s*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssRemoteUrlRegex();

    [GeneratedRegex(@"https?://[^\s,]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RemoteUrlInTextRegex();
}
