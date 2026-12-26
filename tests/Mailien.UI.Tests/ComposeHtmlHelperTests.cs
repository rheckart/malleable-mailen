using Mailien.Domain;
using Mailien.UI.Services;
using Xunit;

namespace Mailien.UI.Tests;

public sealed class ComposeHtmlHelperTests
{
    [Fact]
    public void ParseAddressList_HandlesDisplayNamesQuotedCommasAndSemicolons()
    {
        var parsed = ComposeHtmlHelper.ParseAddressList("\"Doe, Jane\" <jane@example.org>, Bob Smith <bob@example.com>; alice@test.dev");
        Assert.Equal(3, parsed.Count);
        Assert.Equal("Doe, Jane", parsed[0].Name);
        Assert.Equal("jane@example.org", parsed[0].Email);
        Assert.Equal("Bob Smith", parsed[1].Name);
        Assert.Equal("bob@example.com", parsed[1].Email);
        Assert.Equal(string.Empty, parsed[2].Name);
        Assert.Equal("alice@test.dev", parsed[2].Email);

        Assert.True(ComposeHtmlHelper.IsValidEmail("jane@example.org"));
        Assert.False(ComposeHtmlHelper.IsValidEmail("not-an-email"));
        Assert.False(ComposeHtmlHelper.IsValidEmail("bad @example.org"));
        Assert.False(ComposeHtmlHelper.IsValidEmail("missing-dot@localhost"));

        Assert.Equal("\"Doe, Jane\" <jane@example.org>, Bob Smith <bob@example.com>", ComposeHtmlHelper.FormatAddressList([parsed[0], parsed[1]]));
    }

    [Fact]
    public void BuildEmailHtml_ConvertsRichMarkdownAndPreservesInlineHtmlAndFullDocuments()
    {
        string rich = "# Quarterly Update\n\nHello **Team**, check [docs](https://example.org/docs) and <u>this note</u>.\n\n- Alpha\n- Beta\n\n> Quoted line";
        string html = ComposeHtmlHelper.BuildEmailHtml(rich);

        Assert.Contains("<h1", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Quarterly Update", html, StringComparison.Ordinal);
        Assert.Contains("<strong>Team</strong>", html, StringComparison.Ordinal);
        Assert.Contains("<a href=\"https://example.org/docs\"", html, StringComparison.Ordinal);
        Assert.Contains("<u>this note</u>", html, StringComparison.Ordinal);
        Assert.Contains("<ul", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<li>Alpha</li>", html, StringComparison.Ordinal);
        Assert.Contains("<blockquote", html, StringComparison.OrdinalIgnoreCase);

        const string fullDoc = "<!DOCTYPE html><html><head><style>body{color:#111;}</style></head><body><table><tr><td>Hi</td></tr></table></body></html>";
        Assert.True(ComposeHtmlHelper.IsFullHtmlDocument(fullDoc));
        Assert.Equal(fullDoc, ComposeHtmlHelper.BuildEmailHtml(fullDoc));
    }

    [Fact]
    public void HtmlToPlainText_And_CidPreviewResolution_WorkCleanly()
    {
        const string html = "<html><head><style>.x{color:red;}</style></head><body><h1>Hello</h1><p>Read <a href=\"https://example.org\">our guide</a>.</p><ul><li>One</li><li>Two</li></ul><img src=\"cid:logo@mailien\" alt=\"Logo\" /></body></html>";
        string plain = ComposeHtmlHelper.HtmlToPlainText(html);

        Assert.DoesNotContain("color:red", plain, StringComparison.Ordinal);
        Assert.Contains("Hello", plain, StringComparison.Ordinal);
        Assert.Contains("our guide (https://example.org)", plain, StringComparison.Ordinal);
        Assert.Contains("• One", plain, StringComparison.Ordinal);
        Assert.Contains("• Two", plain, StringComparison.Ordinal);

        byte[] png = [137, 80, 78, 71];
        string resolved = ComposeHtmlHelper.ResolveInlineCidImagesForPreview(html, [
            new UiComposeAttachment("logo.png", "image/png", png, IsInline: true, ContentId: "logo@mailien")
        ]);
        Assert.Contains($"data:image/png;base64,{Convert.ToBase64String(png)}", resolved, StringComparison.Ordinal);
    }

    [Fact]
    public void TableCtaSelectionHelpers_ProduceValidHtml()
    {
        string table = ComposeHtmlHelper.BuildHtmlTableSnippet(3, 2, includeHeader: true);
        Assert.Contains("<table", table, StringComparison.Ordinal);
        Assert.Contains("<th", table, StringComparison.Ordinal);
        Assert.Contains("Header 2", table, StringComparison.Ordinal);
        Assert.Contains("Row 2, Col 2", table, StringComparison.Ordinal);

        string cta = ComposeHtmlHelper.BuildCtaButtonSnippet("Open App", "https://mailien.dev", "#123456");
        Assert.Contains("href=\"https://mailien.dev\"", cta, StringComparison.Ordinal);
        Assert.Contains("background-color:#123456", cta, StringComparison.Ordinal);

        string unsafeCta = ComposeHtmlHelper.BuildCtaButtonSnippet("Bad", "javascript:alert(1)", "expression(1)");
        Assert.DoesNotContain("javascript:", unsafeCta, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("expression(", unsafeCta, StringComparison.OrdinalIgnoreCase);

        var (wrapped, ns, ne) = ComposeHtmlHelper.WrapSelection("Hello world", 6, 11, "<strong>", "</strong>", "text");
        Assert.Equal("Hello <strong>world</strong>", wrapped);
        Assert.Equal("world", wrapped[ns..ne]);
    }

    [Fact]
    public void ReplyForwardMailtoAndAttachmentHint_WorkAsExpected()
    {
        var msg = new UiMessageView(
            Id: "m-42",
            ThreadId: "th-42",
            From: new EmailAddress("Clara Vance", "clara@example.org"),
            To: [new EmailAddress("Rob", "rob@example.org"), new EmailAddress("Devon", "devon@example.org")],
            Cc: [new EmailAddress("Soren", "soren@example.org")],
            Subject: "Roadmap Review",
            BodyText: "See notes below.",
            SanitizedHtml: "<p>See notes below.</p>",
            Date: DateTimeOffset.UtcNow,
            IsRead: true,
            IsStarred: false,
            HasListUnsubscribe: false,
            AuthResults: string.Empty,
            HasBlockedRemoteImages: false,
            BlockedImageUrls: [],
            Attachments: [],
            Labels: ["Inbox"],
            LocalScamScore: 0,
            HasHtmlBody: true,
            AccountId: "acct-1");

        var reply = ComposeHtmlHelper.BuildReplyRequest(msg, replyAll: false, selfEmail: "rob@example.org");
        Assert.Equal("Re: Roadmap Review", reply.Subject);
        Assert.Equal("Clara Vance <clara@example.org>", reply.To);
        Assert.Equal(string.Empty, reply.Cc);
        Assert.Equal("m-42", reply.ReplyToMessageId);
        Assert.Equal("th-42", reply.ReplyToThreadId);
        Assert.Contains("<blockquote", reply.BodyHtml!, StringComparison.Ordinal);

        var replyAll = ComposeHtmlHelper.BuildReplyRequest(msg, replyAll: true, selfEmail: "rob@example.org");
        Assert.Contains("devon@example.org", replyAll.Cc, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("soren@example.org", replyAll.Cc, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("rob@example.org", replyAll.Cc, StringComparison.OrdinalIgnoreCase);

        var fwd = ComposeHtmlHelper.BuildForwardRequest(msg);
        Assert.Equal("Fwd: Roadmap Review", fwd.Subject);
        Assert.Contains("Forwarded message", fwd.BodyHtml!, StringComparison.Ordinal);

        Assert.True(ComposeHtmlHelper.TryParseMailtoUri("mailto:bob@example.org?cc=carol@example.org&subject=Hello%20World&body=Hi%20there", out var mailto));
        Assert.NotNull(mailto);
        Assert.Equal("bob@example.org", mailto!.To);
        Assert.Equal("carol@example.org", mailto.Cc);
        Assert.Equal("Hello World", mailto.Subject);
        Assert.Equal("Hi there", mailto.BodyText);

        Assert.True(ComposeHtmlHelper.DetectMissingAttachmentHint("Report", "Please find attached the PDF.", 0));
        Assert.False(ComposeHtmlHelper.DetectMissingAttachmentHint("Report", "Please find attached the PDF.", 1));
    }

    [Theory]
    [InlineData("pic.png", "image/png")]
    [InlineData("photo.jpg", "image/jpeg")]
    [InlineData("photo.JPEG", "image/jpeg")]
    [InlineData("anim.gif", "image/gif")]
    [InlineData("hero.webp", "image/webp")]
    [InlineData("logo.svg", "image/svg+xml")]
    [InlineData("/tmp/docs/report.pdf", "application/pdf")]
    [InlineData("notes.txt", "text/plain")]
    [InlineData("app.log", "text/plain")]
    [InlineData("README.MD", "text/markdown")]
    [InlineData("data.csv", "text/csv")]
    [InlineData("index.html", "text/html")]
    [InlineData("page.htm", "text/html")]
    [InlineData("config.json", "application/json")]
    [InlineData("feed.xml", "application/xml")]
    [InlineData("archive.zip", "application/zip")]
    [InlineData("invite.ics", "text/calendar")]
    [InlineData("letter.doc", "application/msword")]
    [InlineData("letter.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document")]
    [InlineData("sheet.xls", "application/vnd.ms-excel")]
    [InlineData("sheet.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")]
    [InlineData("deck.ppt", "application/vnd.ms-powerpoint")]
    [InlineData("deck.pptx", "application/vnd.openxmlformats-officedocument.presentationml.presentation")]
    [InlineData("file.unknownext", "application/octet-stream")]
    [InlineData("noextension", "application/octet-stream")]
    [InlineData("", "application/octet-stream")]
    [InlineData(null, "application/octet-stream")]
    public void InferMimeType_MapsAllKnownExtensionsAndFallbacks(string? filename, string expected) =>
        Assert.Equal(expected, ComposeHtmlHelper.InferMimeType(filename));
}
