using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Mailien.Domain;

namespace Mailien.UI.Services;

public static partial class ComposeHtmlHelper
{
    public const string DefaultFontFamily = "system-ui, -apple-system, BlinkMacSystemFont, 'Segoe UI', Arial, sans-serif";
    public const string DefaultFontSize = "14px";

    public static EmailAddress ParseSingleAddress(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new EmailAddress(string.Empty, string.Empty);

        var trimmed = raw.Trim();
        var lt = trimmed.LastIndexOf('<');
        var gt = trimmed.LastIndexOf('>');
        if (lt >= 0 && gt > lt)
        {
            var name = trimmed[..lt].Trim().Trim('"');
            var email = trimmed[(lt + 1)..gt].Trim();
            return new EmailAddress(name, email);
        }

        return new EmailAddress(string.Empty, trimmed.Trim('"'));
    }

    public static IReadOnlyList<EmailAddress> ParseAddressList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        var result = new List<EmailAddress>();
        var current = new StringBuilder();
        var inQuotes = false;

        void Flush()
        {
            var part = current.ToString().Trim();
            current.Clear();
            if (part.Length == 0)
                return;
            var addr = ParseSingleAddress(part);
            if (!string.IsNullOrWhiteSpace(addr.Email) || !string.IsNullOrWhiteSpace(addr.Name))
                result.Add(addr);
        }

        foreach (var ch in raw)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                current.Append(ch);
            }
            else if (!inQuotes && ch is ',' or ';' or '\n' or '\r')
            {
                Flush();
            }
            else
            {
                current.Append(ch);
            }
        }

        Flush();
        return result;
    }

    public static bool IsValidEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
            return false;

        var trimmed = email.Trim();
        if (trimmed.Any(char.IsWhiteSpace))
            return false;

        var at = trimmed.IndexOf('@');
        if (at <= 0 || at != trimmed.LastIndexOf('@') || at >= trimmed.Length - 1)
            return false;

        var local = trimmed[..at];
        var domain = trimmed[(at + 1)..];
        if (local.Length > 64 || domain.Length > 253)
            return false;

        var dot = domain.LastIndexOf('.');
        return dot > 0 && dot < domain.Length - 1 && !domain.Contains("..", StringComparison.Ordinal);
    }

    public static string FormatAddressList(IReadOnlyList<EmailAddress> addresses)
    {
        if (addresses.Count == 0)
            return string.Empty;

        return string.Join(", ", addresses
            .Where(a => !string.IsNullOrWhiteSpace(a.Email) || !string.IsNullOrWhiteSpace(a.Name))
            .Select(FormatSingleAddress));
    }

    private static string FormatSingleAddress(EmailAddress address)
    {
        var email = address.Email.Trim();
        var name = address.Name.Trim();
        if (string.IsNullOrWhiteSpace(name))
            return email;
        if (name.IndexOfAny([',', ';', '"', '<', '>']) >= 0)
            name = $"\"{name.Replace("\"", "\\\"", StringComparison.Ordinal)}\"";
        return $"{name} <{email}>";
    }

    public static bool IsFullHtmlDocument(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return false;

        return FullHtmlDocRegex().IsMatch(input);
    }

    public static bool ContainsHtmlMarkup(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return false;

        return HtmlTagRegex().IsMatch(input);
    }

    public static string BuildEmailHtml(
        string? richOrHtmlBody,
        string fontFamily = DefaultFontFamily,
        string fontSize = DefaultFontSize)
    {
        if (string.IsNullOrWhiteSpace(richOrHtmlBody))
            return string.Empty;

        if (IsFullHtmlDocument(richOrHtmlBody))
            return richOrHtmlBody;

        var normalized = richOrHtmlBody.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var sb = new StringBuilder();
        var listKind = string.Empty; // "ul" or "ol"
        var quoteLines = new List<string>();
        var inRawBlock = false;
        var rawBlockTag = string.Empty;
        var rawBlockDepth = 0;

        void CloseList()
        {
            if (listKind.Length > 0)
            {
                sb.Append("</").Append(listKind).Append('>');
                listKind = string.Empty;
            }
        }

        void FlushQuote()
        {
            if (quoteLines.Count == 0)
                return;

            sb.Append("<blockquote style=\"margin:8px 0;padding:6px 12px;border-left:3px solid #9ca3af;color:#4b5563;\">");
            for (var i = 0; i < quoteLines.Count; i++)
            {
                if (i > 0)
                    sb.Append("<br />");
                sb.Append(FormatInline(quoteLines[i]));
            }
            sb.Append("</blockquote>");
            quoteLines.Clear();
        }

        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();

            if (inRawBlock)
            {
                sb.Append(rawLine).Append('\n');
                rawBlockDepth += CountTagOpenings(rawLine, rawBlockTag) - CountTagClosings(rawLine, rawBlockTag);
                if (rawBlockDepth <= 0)
                {
                    inRawBlock = false;
                    rawBlockTag = string.Empty;
                    rawBlockDepth = 0;
                }
                continue;
            }

            if (trimmed.Length == 0)
            {
                CloseList();
                FlushQuote();
                continue;
            }

            // Detect multi-line raw HTML block elements (table, pre, div, blockquote, ul, ol, etc.).
            var openBlockMatch = OpenContainerBlockRegex().Match(trimmed);
            if (openBlockMatch.Success)
            {
                CloseList();
                FlushQuote();
                var tag = openBlockMatch.Groups[1].Value.ToLowerInvariant();
                var balance = CountTagOpenings(rawLine, tag) - CountTagClosings(rawLine, tag);
                sb.Append(rawLine);
                if (balance > 0)
                {
                    sb.Append('\n');
                    inRawBlock = true;
                    rawBlockTag = tag;
                    rawBlockDepth = balance;
                }
                continue;
            }

            if (SelfClosingOrSingleBlockHtmlRegex().IsMatch(trimmed))
            {
                CloseList();
                FlushQuote();
                sb.Append(rawLine);
                continue;
            }

            if (HorizontalRuleRegex().IsMatch(trimmed))
            {
                CloseList();
                FlushQuote();
                sb.Append("<hr style=\"border:none;border-top:1px solid #d1d5db;margin:12px 0;\" />");
                continue;
            }

            var headingMatch = MarkdownHeadingRegex().Match(trimmed);
            if (headingMatch.Success)
            {
                CloseList();
                FlushQuote();
                var level = Math.Clamp(headingMatch.Groups[1].Value.Length, 1, 6);
                var content = headingMatch.Groups[2].Value;
                sb.Append($"<h{level} style=\"margin:10px 0 6px;\">{FormatInline(content)}</h{level}>");
                continue;
            }

            if (trimmed.StartsWith("> ", StringComparison.Ordinal) || string.Equals(trimmed, ">", StringComparison.Ordinal))
            {
                CloseList();
                quoteLines.Add(trimmed.Length > 2 ? trimmed[2..] : string.Empty);
                continue;
            }

            var bulletMatch = BulletItemRegex().Match(trimmed);
            if (bulletMatch.Success)
            {
                FlushQuote();
                if (!string.Equals(listKind, "ul", StringComparison.Ordinal))
                {
                    CloseList();
                    listKind = "ul";
                    sb.Append("<ul style=\"margin:8px 0;padding-left:20px;\">");
                }
                sb.Append($"<li>{FormatInline(bulletMatch.Groups[1].Value)}</li>");
                continue;
            }

            var orderedMatch = OrderedItemRegex().Match(trimmed);
            if (orderedMatch.Success)
            {
                FlushQuote();
                if (!string.Equals(listKind, "ol", StringComparison.Ordinal))
                {
                    CloseList();
                    listKind = "ol";
                    sb.Append("<ol style=\"margin:8px 0;padding-left:20px;\">");
                }
                sb.Append($"<li>{FormatInline(orderedMatch.Groups[1].Value)}</li>");
                continue;
            }

            CloseList();
            FlushQuote();
            sb.Append($"<p style=\"margin:0 0 10px;\">{FormatInline(rawLine)}</p>");
        }

        CloseList();
        FlushQuote();

        var safeFont = string.IsNullOrWhiteSpace(fontFamily) ? DefaultFontFamily : fontFamily.Trim();
        var safeSize = string.IsNullOrWhiteSpace(fontSize) ? DefaultFontSize : fontSize.Trim();
        return $"<div style=\"font-family:{WebUtility.HtmlEncode(safeFont)};font-size:{WebUtility.HtmlEncode(safeSize)};line-height:1.5;\">{sb}</div>";
    }

    private static string FormatInline(string line)
    {
        if (string.IsNullOrEmpty(line))
            return string.Empty;

        // Split around existing HTML tags so inline HTML (<strong>, <a>, <span>, <img>, etc.) stays intact
        // while plain text segments still get HTML escaping and Markdown inline formatting.
        var sb = new StringBuilder(line.Length + 32);
        var lastIndex = 0;
        foreach (Match tagMatch in InlineHtmlTagRegex().Matches(line))
        {
            if (tagMatch.Index > lastIndex)
                sb.Append(FormatPlainInlineSegment(line[lastIndex..tagMatch.Index]));
            sb.Append(tagMatch.Value);
            lastIndex = tagMatch.Index + tagMatch.Length;
        }

        if (lastIndex < line.Length)
            sb.Append(FormatPlainInlineSegment(line[lastIndex..]));

        return sb.ToString();
    }

    private static string FormatPlainInlineSegment(string segment)
    {
        if (string.IsNullOrEmpty(segment))
            return string.Empty;

        var encoded = WebUtility.HtmlEncode(segment);
        encoded = MarkdownCodeRegex().Replace(encoded, "<code style=\"background:#f3f4f6;padding:1px 4px;border-radius:3px;font-family:monospace;\">$1</code>");
        encoded = MarkdownLinkRegex().Replace(encoded, m =>
        {
            var label = m.Groups[1].Value;
            var url = WebUtility.HtmlDecode(m.Groups[2].Value).Trim();
            if (!IsSafeHref(url))
                return m.Value;
            return $"<a href=\"{WebUtility.HtmlEncode(url)}\" style=\"color:#1d4ed8;text-decoration:underline;\">{label}</a>";
        });
        encoded = MarkdownBoldRegex().Replace(encoded, "<strong>$1</strong>");
        encoded = MarkdownItalicRegex().Replace(encoded, "<em>$1</em>");
        return encoded;
    }

    private static bool IsSafeHref(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;
        return url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
               || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
               || url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase);
    }

    private static int CountTagOpenings(string line, string tag)
    {
        var matches = Regex.Matches(line, $@"<\s*{Regex.Escape(tag)}\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var count = 0;
        foreach (Match m in matches)
        {
            if (!m.Value.EndsWith("/>", StringComparison.Ordinal))
                count++;
        }
        return count;
    }

    private static int CountTagClosings(string line, string tag) =>
        Regex.Matches(line, $@"</\s*{Regex.Escape(tag)}\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Count;

    public static string HtmlToPlainText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return string.Empty;

        var text = html;
        // Strip non-content blocks.
        text = StripNonContentBlocksRegex().Replace(text, string.Empty);

        // Preserve meaningful link destinations when distinct from anchor text.
        text = AnchorTagRegex().Replace(text, m =>
        {
            var href = WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
            var inner = StripTagsRegex().Replace(m.Groups[2].Value, string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(inner))
                return href;
            if (string.IsNullOrWhiteSpace(href)
                || string.Equals(inner, href, StringComparison.OrdinalIgnoreCase)
                || !IsSafeHref(href))
                return inner;
            return $"{inner} ({href})";
        });

        text = LineBreakTagRegex().Replace(text, "\n");
        text = ListItemOpenRegex().Replace(text, "\n• ");
        text = HorizontalRuleTagRegex().Replace(text, "\n---\n");
        text = TableCellCloseRegex().Replace(text, "\t");
        text = BlockCloseTagRegex().Replace(text, "\n");
        text = StripTagsRegex().Replace(text, string.Empty);
        text = WebUtility.HtmlDecode(text);
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        text = TrailingSpacePerLineRegex().Replace(text, string.Empty);
        text = ExcessiveNewlinesRegex().Replace(text, "\n\n");
        return text.Trim();
    }

    public static string ResolveInlineCidImagesForPreview(string html, IReadOnlyList<UiComposeAttachment> attachments)
    {
        if (string.IsNullOrWhiteSpace(html) || attachments.Count == 0)
            return html;

        var byCid = new Dictionary<string, UiComposeAttachment>(StringComparer.OrdinalIgnoreCase);
        foreach (var att in attachments)
        {
            if (att.IsInline && !string.IsNullOrWhiteSpace(att.ContentId) && att.Content.Length > 0)
            {
                var mime = string.IsNullOrWhiteSpace(att.MimeType) ? "application/octet-stream" : att.MimeType.Trim();
                if (mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                    && !mime.StartsWith("image/svg", StringComparison.OrdinalIgnoreCase))
                {
                    byCid[att.ContentId.Trim().Trim('<', '>')] = att;
                }
            }
        }

        if (byCid.Count == 0)
            return html;

        return CidSrcAttrRegex().Replace(html, m =>
        {
            var cid = m.Groups[2].Value.Trim().Trim('<', '>');
            if (!byCid.TryGetValue(cid, out var att))
                return m.Value;
            var b64 = Convert.ToBase64String(att.Content);
            return $"{m.Groups[1].Value}data:{att.MimeType};base64,{b64}{m.Groups[3].Value}";
        });
    }

    public static string BuildHtmlTableSnippet(int rows, int cols, bool includeHeader = true)
    {
        var rCount = Math.Clamp(rows, 1, 10);
        var cCount = Math.Clamp(cols, 1, 8);
        var sb = new StringBuilder();
        sb.AppendLine("<table style=\"border-collapse:collapse;width:100%;margin:12px 0;font-size:14px;\">");
        if (includeHeader)
        {
            sb.Append("  <tr>");
            for (var c = 1; c <= cCount; c++)
                sb.Append($"<th style=\"border:1px solid #d1d5db;background:#f3f4f6;padding:8px;text-align:left;\">Header {c}</th>");
            sb.AppendLine("</tr>");
        }

        var bodyRows = includeHeader ? Math.Max(1, rCount - 1) : rCount;
        for (var r = 1; r <= bodyRows; r++)
        {
            sb.Append("  <tr>");
            for (var c = 1; c <= cCount; c++)
                sb.Append($"<td style=\"border:1px solid #d1d5db;padding:8px;\">Row {r}, Col {c}</td>");
            sb.AppendLine("</tr>");
        }
        sb.Append("</table>");
        return sb.ToString();
    }

    public static string BuildCtaButtonSnippet(
        string label,
        string url,
        string bgColor = "#2563eb",
        string textColor = "#ffffff")
    {
        var safeLabel = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(label) ? "Click here" : label.Trim());
        var safeUrl = IsSafeHref(url) ? url.Trim() : "https://example.org";
        var safeBg = SanitizeCssColor(bgColor, "#2563eb");
        var safeText = SanitizeCssColor(textColor, "#ffffff");
        return $"<p style=\"margin:14px 0;\"><a href=\"{WebUtility.HtmlEncode(safeUrl)}\" style=\"display:inline-block;padding:10px 20px;background-color:{safeBg};color:{safeText};text-decoration:none;border-radius:6px;font-weight:600;\">{safeLabel}</a></p>";
    }

    public static string SanitizeCssColor(string? color, string fallback)
    {
        if (string.IsNullOrWhiteSpace(color))
            return fallback;
        var trimmed = color.Trim();
        return CssColorRegex().IsMatch(trimmed) ? trimmed : fallback;
    }

    public static (string NewText, int NewSelStart, int NewSelEnd) WrapSelection(
        string text,
        int selStart,
        int selEnd,
        string prefix,
        string suffix,
        string placeholder)
    {
        text ??= string.Empty;
        var start = Math.Clamp(Math.Min(selStart, selEnd), 0, text.Length);
        var end = Math.Clamp(Math.Max(selStart, selEnd), start, text.Length);
        var selected = text[start..end];
        var inner = selected.Length > 0 ? selected : placeholder;
        var replacement = $"{prefix}{inner}{suffix}";
        var updated = string.Concat(text.AsSpan(0, start), replacement, text.AsSpan(end));
        var newStart = start + prefix.Length;
        var newEnd = newStart + inner.Length;
        return (updated, newStart, newEnd);
    }

    public static (string NewText, int NewSelStart, int NewSelEnd) PrefixSelectedLines(
        string text,
        int selStart,
        int selEnd,
        string itemTag,
        string? listTag = null)
    {
        text ??= string.Empty;
        var start = Math.Clamp(Math.Min(selStart, selEnd), 0, text.Length);
        var end = Math.Clamp(Math.Max(selStart, selEnd), start, text.Length);
        var selected = start == end ? "Item" : text[start..end];
        var lines = selected.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(listTag))
            sb.Append($"<{listTag}>\n");
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
                continue;
            sb.Append($"  <{itemTag}>{trimmed}</{itemTag}>\n");
        }
        if (!string.IsNullOrWhiteSpace(listTag))
            sb.Append($"</{listTag}>");

        var snippet = sb.ToString().TrimEnd('\n');
        var updated = string.Concat(text.AsSpan(0, start), snippet, text.AsSpan(end));
        return (updated, start, start + snippet.Length);
    }

    public static string StripHtmlTags(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;
        return WebUtility.HtmlDecode(StripTagsRegex().Replace(input, string.Empty));
    }

    public static UiComposeRequest BuildReplyRequest(UiMessageView target, bool replyAll, string? selfEmail = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        var subject = EnsureSubjectPrefix(target.Subject, "Re:");
        var toList = new List<EmailAddress> { target.From };
        var ccList = new List<EmailAddress>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(target.From.Email))
            seen.Add(target.From.Email.Trim());
        if (!string.IsNullOrWhiteSpace(selfEmail))
            seen.Add(selfEmail.Trim());

        if (replyAll)
        {
            foreach (var recipient in target.To.Concat(target.Cc))
            {
                var email = recipient.Email.Trim();
                if (string.IsNullOrWhiteSpace(email) || !seen.Add(email))
                    continue;
                ccList.Add(recipient);
            }
        }

        var dateText = target.Date.ToLocalTime().ToString("f");
        var senderText = WebUtility.HtmlEncode(target.From.Formatted);
        var quotedHtml = !string.IsNullOrWhiteSpace(target.SanitizedHtml)
            ? target.SanitizedHtml
            : WebUtility.HtmlEncode(target.BodyText).Replace("\n", "<br />", StringComparison.Ordinal);

        var bodyHtml = $"<p></p>\n<p style=\"color:#6b7280;font-size:12px;margin:16px 0 6px;\">On {WebUtility.HtmlEncode(dateText)}, {senderText} wrote:</p>\n<blockquote style=\"margin:0;padding:8px 12px;border-left:3px solid #9ca3af;color:#4b5563;\">\n{quotedHtml}\n</blockquote>";
        var bodyText = $"\n\nOn {dateText}, {target.From.Formatted} wrote:\n> {target.BodyText.Replace("\n", "\n> ", StringComparison.Ordinal)}";

        return new UiComposeRequest(
            Kind: replyAll ? "reply_all" : "reply",
            AccountId: target.AccountId,
            To: FormatAddressList(toList),
            Cc: FormatAddressList(ccList),
            Subject: subject,
            BodyText: bodyText,
            BodyHtml: bodyHtml,
            ReplyToThreadId: target.ThreadId,
            ReplyToMessageId: target.Id,
            References: target.Id);
    }

    public static UiComposeRequest BuildForwardRequest(UiMessageView target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var subject = EnsureSubjectPrefix(target.Subject, "Fwd:");
        var dateText = target.Date.ToLocalTime().ToString("f");
        var quotedHtml = !string.IsNullOrWhiteSpace(target.SanitizedHtml)
            ? target.SanitizedHtml
            : WebUtility.HtmlEncode(target.BodyText).Replace("\n", "<br />", StringComparison.Ordinal);

        var headerHtml = $"""
            <p></p>
            <div style="margin:16px 0 8px;padding-top:10px;border-top:1px solid #d1d5db;color:#4b5563;font-size:12px;">
              <strong>---------- Forwarded message ---------</strong><br />
              <strong>From:</strong> {WebUtility.HtmlEncode(target.From.Formatted)}<br />
              <strong>Date:</strong> {WebUtility.HtmlEncode(dateText)}<br />
              <strong>Subject:</strong> {WebUtility.HtmlEncode(target.Subject)}<br />
              <strong>To:</strong> {WebUtility.HtmlEncode(FormatAddressList(target.To))}
            </div>
            <div>{quotedHtml}</div>
            """;

        var headerText = $"\n\n---------- Forwarded message ---------\nFrom: {target.From.Formatted}\nDate: {dateText}\nSubject: {target.Subject}\nTo: {FormatAddressList(target.To)}\n\n{target.BodyText}";

        return new UiComposeRequest(
            Kind: "forward",
            AccountId: target.AccountId,
            Subject: subject,
            BodyText: headerText,
            BodyHtml: headerHtml,
            ReplyToThreadId: target.ThreadId);
    }

    public static string EnsureSubjectPrefix(string? subject, string prefix)
    {
        var trimmed = (subject ?? string.Empty).Trim();
        if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return trimmed;
        return string.IsNullOrEmpty(trimmed) ? prefix : $"{prefix} {trimmed}";
    }

    public static bool TryParseMailtoUri(string? uri, out UiComposeRequest? request)
    {
        request = null;
        if (string.IsNullOrWhiteSpace(uri) || !uri.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            return false;

        var remainder = uri["mailto:".Length..];
        var qIdx = remainder.IndexOf('?');
        var toPart = Uri.UnescapeDataString(qIdx >= 0 ? remainder[..qIdx] : remainder).Trim();
        var cc = string.Empty;
        var bcc = string.Empty;
        var subject = string.Empty;
        var body = string.Empty;

        if (qIdx >= 0 && qIdx + 1 < remainder.Length)
        {
            foreach (var pair in remainder[(qIdx + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                if (eq <= 0)
                    continue;
                var k = Uri.UnescapeDataString(pair[..eq]).Trim().ToLowerInvariant();
                var v = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
                switch (k)
                {
                    case "to":
                        toPart = string.IsNullOrWhiteSpace(toPart) ? v : $"{toPart}, {v}";
                        break;
                    case "cc":
                        cc = v;
                        break;
                    case "bcc":
                        bcc = v;
                        break;
                    case "subject":
                        subject = v;
                        break;
                    case "body":
                        body = v;
                        break;
                }
            }
        }

        request = new UiComposeRequest(
            Kind: "new",
            To: toPart,
            Cc: cc,
            Bcc: bcc,
            Subject: subject,
            BodyText: body);
        return true;
    }

    public static bool DetectMissingAttachmentHint(string? subject, string? bodyText, int attachmentCount)
    {
        if (attachmentCount > 0)
            return false;
        var combined = $"{subject}\n{bodyText}";
        return AttachmentHintRegex().IsMatch(combined);
    }

    public static string BuildSnippet(string? text, int maxChars = 140)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        var collapsed = WhitespaceRegex().Replace(text, " ").Trim();
        return collapsed.Length <= maxChars ? collapsed : collapsed[..maxChars].TrimEnd() + "…";
    }

    public static string InferMimeType(string? filename)
    {
        var ext = Path.GetExtension(filename ?? string.Empty).ToLowerInvariant();
        return ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".svg" => "image/svg+xml",
            ".pdf" => "application/pdf",
            ".txt" or ".log" => "text/plain",
            ".md" => "text/markdown",
            ".csv" => "text/csv",
            ".html" or ".htm" => "text/html",
            ".json" => "application/json",
            ".xml" => "application/xml",
            ".zip" => "application/zip",
            ".ics" => "text/calendar",
            ".doc" => "application/msword",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".xls" => "application/vnd.ms-excel",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".ppt" => "application/vnd.ms-powerpoint",
            ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            _ => "application/octet-stream"
        };
    }

    public static string FormatFileSize(long bytes)
    {
        if (bytes < 1024)
            return $"{bytes} B";
        if (bytes < 1024 * 1024)
            return $"{bytes / 1024.0:0.0} KB";
        return $"{bytes / (1024.0 * 1024.0):0.0} MB";
    }

    [GeneratedRegex(@"^\s*(?:<!doctype\s+html|<\s*html\b|<\s*head\b|<\s*body\b)|<\s*style\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FullHtmlDocRegex();

    [GeneratedRegex(@"<\s*/?\s*(?:p|div|br|hr|table|thead|tbody|tr|td|th|a|img|h[1-6]|ul|ol|li|strong|b|em|i|u|s|del|code|pre|blockquote|span|html|head|body|style)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"^<\s*(table|pre|div|blockquote|ul|ol|style|section|article|header|footer|center)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OpenContainerBlockRegex();

    [GeneratedRegex(@"^<\s*(?:h[1-6]|p|hr|img)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SelfClosingOrSingleBlockHtmlRegex();

    [GeneratedRegex(@"^(?:---+|\*\*\*+|___+)$", RegexOptions.CultureInvariant)]
    private static partial Regex HorizontalRuleRegex();

    [GeneratedRegex(@"^(#{1,6})\s+(.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownHeadingRegex();

    [GeneratedRegex(@"^[-*+]\s+(.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex BulletItemRegex();

    [GeneratedRegex(@"^\d+\.\s+(.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex OrderedItemRegex();

    [GeneratedRegex(@"</?\s*[a-zA-Z][a-zA-Z0-9-]*(?:\s+[^<>]*)?\s*/?>", RegexOptions.CultureInvariant)]
    private static partial Regex InlineHtmlTagRegex();

    [GeneratedRegex(@"`([^`]+)`", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownCodeRegex();

    [GeneratedRegex(@"\[([^\]]+)\]\(([^)\s]+)\)", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"\*\*([^*]+)\*\*", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownBoldRegex();

    [GeneratedRegex(@"(?<!\*)\*([^*\n]+)\*(?!\*)", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownItalicRegex();

    [GeneratedRegex(@"<(?:style|script|head)\b[^>]*>[\s\S]*?</(?:style|script|head)>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StripNonContentBlocksRegex();

    [GeneratedRegex(@"<a\b[^>]*href\s*=\s*[""']([^""']+)[""'][^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnchorTagRegex();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LineBreakTagRegex();

    [GeneratedRegex(@"<li\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ListItemOpenRegex();

    [GeneratedRegex(@"<hr\s*/?>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HorizontalRuleTagRegex();

    [GeneratedRegex(@"</t[dh]>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TableCellCloseRegex();

    [GeneratedRegex(@"</?(?:p|div|tr|h[1-6]|ul|ol|li|blockquote|pre|table|thead|tbody|tfoot|section|article|header|footer)\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BlockCloseTagRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex StripTagsRegex();

    [GeneratedRegex(@"[ \t]+\n", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingSpacePerLineRegex();

    [GeneratedRegex(@"\n{3,}", RegexOptions.CultureInvariant)]
    private static partial Regex ExcessiveNewlinesRegex();

    [GeneratedRegex(@"(\bsrc\s*=\s*[""'])cid:([^""']+?)([""'])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CidSrcAttrRegex();

    [GeneratedRegex(@"^(?:#[0-9a-fA-F]{3,8}|[a-zA-Z]{3,20})$", RegexOptions.CultureInvariant)]
    private static partial Regex CssColorRegex();

    [GeneratedRegex(@"\b(?:attach(?:ed|ment|ments|ing)?|enclosed|see\s+attached|find\s+attached)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AttachmentHintRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
