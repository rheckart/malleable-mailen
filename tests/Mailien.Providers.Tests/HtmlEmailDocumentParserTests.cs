using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Mailien.Domain;
using Mailien.Intelligence;
using Xunit;

namespace Mailien.Providers.Tests;

public sealed class HtmlEmailDocumentParserTests
{
    [Fact]
    public void Parse_ExtractsHeadingsInlineStylesLinksListsAndRejectsCssUrls()
    {
        const string html = """
            <div>
              <style>.x { color: red; }</style>
              <script>alert(1)</script>
              <h2 style="color:#123456;background-image:url(https://evil.test/x.png);font-size:18px;">Monthly Update</h2>
              <p>Hello <strong>World</strong> and <em>Team</em> — <a href="https://example.org/docs">Read Docs</a></p>
              <ul>
                <li>First item</li>
                <li>Second item</li>
              </ul>
              <pre>line 1
              line 2</pre>
            </div>
            """;

        var nodes = HtmlEmailDocumentParser.Parse(html);

        var heading = Flatten<HtmlHeadingNode>(nodes).Single();
        Assert.Equal(2, heading.Level);
        Assert.Equal("#123456", heading.Style.Color);
        Assert.Equal(18.0, heading.Style.FontSizePx);
        Assert.Null(heading.Style.BackgroundColor);

        var para = Flatten<HtmlParagraphNode>(nodes).Single();
        Assert.Contains(para.Children, n => n is HtmlTextRunNode r && r.Text.Contains("World") && r.Style.Bold);
        Assert.Contains(para.Children, n => n is HtmlTextRunNode r && r.Text.Contains("Team") && r.Style.Italic);
        Assert.Contains(para.Children, n => n is HtmlLinkNode l && l.Href == "https://example.org/docs");

        var list = Flatten<HtmlListNode>(nodes).Single();
        Assert.False(list.Ordered);
        Assert.Equal(2, list.Items.Count);

        var code = Flatten<HtmlCodeBlockNode>(nodes).Single();
        Assert.Contains("line 1\n  line 2", code.Text.Replace("\r\n", "\n"));
    }

    [Fact]
    public void Parse_KeepsInlineWrappersInline_AndPreservesDivLineBreaks()
    {
        const string inlineHtml = "<p>Hello <span>foo <b>bar</b></span> baz</p>";
        var inlineNodes = HtmlEmailDocumentParser.Parse(inlineHtml);
        var para = Assert.Single(inlineNodes.OfType<HtmlParagraphNode>());
        Assert.All(para.Children, n => Assert.IsType<HtmlTextRunNode>(n));
        string combined = string.Concat(para.Children.Cast<HtmlTextRunNode>().Select(r => r.Text));
        Assert.Equal("Hello foo bar baz", combined);
        Assert.Contains(para.Children.Cast<HtmlTextRunNode>(), r => r.Text.Contains("bar") && r.Style.Bold);

        const string divHtml = "<div>Line 1</div><div>Line 2</div>";
        var divNodes = HtmlEmailDocumentParser.Parse(divHtml);
        Assert.Equal(2, divNodes.Count);
        Assert.All(divNodes, n => Assert.IsType<HtmlContainerNode>(n));
        Assert.Contains(Flatten<HtmlTextRunNode>([divNodes[0]]), r => r.Text.Contains("Line 1"));
        Assert.Contains(Flatten<HtmlTextRunNode>([divNodes[1]]), r => r.Text.Contains("Line 2"));
    }

    [Fact]
    public void Parse_UnwrapsSingleColumnLayoutTable_AndPreservesMultiColumnTable()
    {
        const string layoutHtml = """
            <table>
              <tr><td><p>Single column wrapper</p></td></tr>
              <tr><td><p>Second row</p></td></tr>
            </table>
            """;
        var layoutNodes = HtmlEmailDocumentParser.Parse(layoutHtml);
        Assert.DoesNotContain(layoutNodes, n => n is HtmlTableNode);
        Assert.Equal(2, Flatten<HtmlParagraphNode>(layoutNodes).Count());

        const string dataTableHtml = """
            <table>
              <tr><th>Item</th><th>Price</th></tr>
              <tr><td>Plan</td><td>$49</td></tr>
            </table>
            """;
        var dataNodes = HtmlEmailDocumentParser.Parse(dataTableHtml);
        var table = Assert.Single(dataNodes.OfType<HtmlTableNode>());
        Assert.Equal(2, table.Rows.Count);
        Assert.Equal(2, table.Rows[0].Cells.Count);
        Assert.True(table.Rows[0].Cells[0].IsHeader);

        // Layout table with empty left/right spacer <td> columns (common in USPS / transactional emails)
        // must unwrap cleanly instead of pushing content to the right half.
        const string spacerLayoutHtml = """
            <table width="100%">
              <tr>
                <td width="20">&nbsp;</td>
                <td align="center"><p>Expected Delivery On</p></td>
                <td width="20"></td>
              </tr>
              <tr>
                <td></td>
                <td><p>USPS expects to deliver your package.</p></td>
                <td>&nbsp;</td>
              </tr>
            </table>
            """;
        var spacerNodes = HtmlEmailDocumentParser.Parse(spacerLayoutHtml);
        Assert.DoesNotContain(spacerNodes, n => n is HtmlTableNode);
        var paragraphs = Flatten<HtmlParagraphNode>(spacerNodes).ToList();
        Assert.Equal(2, paragraphs.Count);
        Assert.Equal("center", paragraphs[0].Style.TextAlign);
        Assert.Null(paragraphs[1].Style.TextAlign);

        // Mixed-row marketing table (2-col product row + footer row with empty left spacer cell)
        // must strip empty spacer cells per row and mark borderless tables as IsDataTable = false.
        const string mixedMarketingHtml = """
            <table width="600">
              <tr>
                <td><p>Pixel 9a</p></td>
                <td><p>Pixel 10</p></td>
              </tr>
              <tr>
                <td>&nbsp;</td>
                <td><p>Footer legal text</p></td>
              </tr>
            </table>
            """;
        var mixedNodes = HtmlEmailDocumentParser.Parse(mixedMarketingHtml);
        var mixedTable = Assert.Single(mixedNodes.OfType<HtmlTableNode>());
        Assert.False(mixedTable.IsDataTable);
        Assert.Equal(2, mixedTable.Rows[0].Cells.Count);
        _ = Assert.Single(mixedTable.Rows[1].Cells);
    }

    [Fact]
    public void Parse_HandlesBlockedAndAllowedImages_FiltersTrackingPixels_AndFlagsTopLevelQuotes()
    {
        const string html = """
            <div>
              <img data-blocked-src="https://cdn.example/banner.png" alt="Banner" width="600" height="120" />
              <img src="https://cdn.example/logo.png" alt="Logo" width="120" height="40" />
              <img data-blocked-src="https://track.example/pixel.gif" width="1" height="1" alt="" />
              <img src="https://track.example/pixel2.gif" width="2" height="2" alt="" />
              <div class="gmail_quote">
                <p>Outer quote</p>
                <blockquote>Inner nested quote</blockquote>
              </div>
            </div>
            """;

        var nodes = HtmlEmailDocumentParser.Parse(html);
        var images = Flatten<HtmlImageNode>(nodes).ToList();
        Assert.Equal(2, images.Count);
        Assert.Contains(images, i => i.BlockedSrc == "https://cdn.example/banner.png" && i.Alt == "Banner");
        Assert.Contains(images, i => i.Src == "https://cdn.example/logo.png" && i.Alt == "Logo");

        var quotes = Flatten<HtmlBlockquoteNode>(nodes).ToList();
        _ = Assert.Single(quotes, q => q.IsTopLevelQuote);
        _ = Assert.Single(quotes, q => !q.IsTopLevelQuote);
    }

    [Fact]
    public void StripLeadingMimeHeaders_RemovesStrayHeadersOnlyAtStart()
    {
        const string raw = "Content-Type: text/plain; charset=UTF-8\r\nContent-Transfer-Encoding: 7bit\r\n\r\nHello Maya!\nContent-Type: keep-me-in-body";
        Assert.Equal("Hello Maya!\nContent-Type: keep-me-in-body", HtmlEmailDocumentParser.StripLeadingMimeHeaders(raw));
        Assert.Equal("Normal body text", HtmlEmailDocumentParser.StripLeadingMimeHeaders("Normal body text"));
    }

    [Fact]
    public void SanitizeAndParse_HidesStaticStyleDisplayNoneAndInlineHiddenElements_WhilePreservingLightMode()
    {
        const string html = """
            <html>
              <head>
                <style>
                  .dark-logo { display: none !important; }
                  @media (prefers-color-scheme: dark) {
                    .light-logo { display: none !important; }
                    .dark-logo { display: block !important; }
                  }
                </style>
              </head>
              <body>
                <div style="display:none;max-height:0px;overflow:hidden;">Hidden preheader</div>
                <img class="light-logo" src="https://cdn.example/light.png" alt="Logo Light" width="120" height="36" />
                <img class="dark-logo" src="https://cdn.example/dark.png" alt="Logo Dark" width="120" height="36" />
              </body>
            </html>
            """;

        var sanitized = new HtmlEmailSanitizer().Sanitize(html, allowRemoteImages: true);
        var nodes = HtmlEmailDocumentParser.Parse(sanitized.Html);

        var texts = Flatten<HtmlTextRunNode>(nodes).Select(r => r.Text).ToList();
        Assert.DoesNotContain(texts, t => t.Contains("Hidden preheader", StringComparison.Ordinal));

        var images = Flatten<HtmlImageNode>(nodes).ToList();
        _ = Assert.Single(images);
        Assert.Equal("Logo Light", images[0].Alt);
        Assert.Equal("https://cdn.example/light.png", images[0].Src);
    }

    [Fact]
    public void SanitizeAndParse_InlinesStaticStyleClasses_PreservesCenteringHeadlinePaddingAndBlocksUnsafeCss()
    {
        const string html = """
            <html>
              <head>
                <style>
                  .credit-banner {
                    background-color: #f8f9fa;
                    padding: 14px 20px;
                    border-radius: 12px;
                    text-align: center;
                  }
                  .hero-headline {
                    font-size: 36px !important;
                    font-weight: 700;
                    text-align: center;
                    background: url(https://evil.test/track.png);
                  }
                  /* Lower-specificity tag rule after class rule must NOT overwrite .hero-headline */
                  td {
                    font-size: 14px;
                  }
                </style>
              </head>
              <body>
                <table width="100%">
                  <tr>
                    <td align="center">
                      <table width="600" align="center">
                        <tr>
                          <td class="credit-banner">You have $15.00 in Google Store credit.</td>
                        </tr>
                        <tr>
                          <td align="center">
                            <a href="https://store.google.com">
                              <img src="https://cdn.example/google-store.png" alt="Google Store" width="140" />
                            </a>
                          </td>
                        </tr>
                        <tr>
                          <td class="hero-headline">These deals won't be around much longer.</td>
                        </tr>
                      </table>
                    </td>
                  </tr>
                </table>
              </body>
            </html>
            """;

        var sanitized = new HtmlEmailSanitizer().Sanitize(html, allowRemoteImages: true);
        Assert.DoesNotContain("evil.test", sanitized.Html, StringComparison.OrdinalIgnoreCase);

        var nodes = HtmlEmailDocumentParser.Parse(sanitized.Html);

        // Centered 600px container preserved
        var outerContainer = Flatten<HtmlContainerNode>(nodes).FirstOrDefault(c => c.Style.MaxWidthPx == 600);
        Assert.NotNull(outerContainer);
        Assert.True(outerContainer!.Style.CenterBox);

        // Credit banner preserves background, padding, border-radius, and center alignment
        var bannerRun = Flatten<HtmlTextRunNode>(nodes).First(r => r.Text.Contains("$15.00", StringComparison.Ordinal));
        Assert.Equal("center", bannerRun.Style.TextAlign);
        var bannerContainer = Flatten<HtmlContainerNode>(nodes).FirstOrDefault(c => c.Style.BorderRadiusPx == 12);
        Assert.NotNull(bannerContainer);
        Assert.False(string.IsNullOrWhiteSpace(bannerContainer!.Style.BackgroundColor));
        Assert.Equal(14, bannerContainer.Style.PaddingTopPx);
        Assert.Equal(20, bannerContainer.Style.PaddingLeftPx);
        Assert.Equal(12, bannerContainer.Style.BorderRadiusPx);

        // Linked logo inherits center alignment
        var logoImg = Assert.Single(Flatten<HtmlImageNode>(nodes));
        Assert.Equal("center", logoImg.Style.TextAlign);

        // Headline retains class specificity over later td rule: 36px, bold, centered
        var headlineRun = Flatten<HtmlTextRunNode>(nodes).First(r => r.Text.Contains("These deals won't be around much longer.", StringComparison.Ordinal));
        Assert.Equal(36.0, headlineRun.Style.FontSizePx);
        Assert.True(headlineRun.Style.Bold);
        Assert.Equal("center", headlineRun.Style.TextAlign);
    }

    [Fact]
    public void SanitizeForWebEngine_PreservesStyles_StripsScriptsAndMetaCsp_AndBlocksRemoteImagesByDefault()
    {
        const string html = """
            <html>
              <head>
                <meta http-equiv="Content-Security-Policy" content="default-src *;">
                <meta http-equiv="refresh" content="0;url=https://evil.test">
                <style>
                  @import url("https://evil.test/tracker.css");
                  .hero { background-image: url(https://cdn.example/bg.png); color: #111; }
                  @media (prefers-color-scheme: dark) { .hero { color: #eee; } }
                </style>
              </head>
              <body>
                <script>document.title = 'PWNED';</script>
                <iframe src="https://evil.test/frame"></iframe>
                <div class="hero" onclick="alert(1)">
                  <img src="https://cdn.example/pic.png" alt="Pic" />
                  <a href="javascript:alert(2)">Bad</a>
                  <a href="https://example.org/ok">Good</a>
                </div>
              </body>
            </html>
            """;

        var blocked = HtmlEmailSanitizer.SanitizeForWebEngine(html, allowRemoteImages: false);
        Assert.True(blocked.HasBlockedRemoteImages);
        Assert.Contains("https://cdn.example/pic.png", blocked.BlockedImageUrls);
        Assert.Contains("https://cdn.example/bg.png", blocked.BlockedImageUrls);
        Assert.Contains("img-src data:;", blocked.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("default-src *;", blocked.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("http-equiv=\"refresh\"", blocked.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script", blocked.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<iframe", blocked.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("@import", blocked.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onclick=", blocked.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", blocked.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("@media (prefers-color-scheme: dark)", blocked.Html, StringComparison.Ordinal);
        Assert.Contains("https://example.org/ok", blocked.Html, StringComparison.Ordinal);

        var allowed = HtmlEmailSanitizer.SanitizeForWebEngine(html, allowRemoteImages: true);
        Assert.False(allowed.HasBlockedRemoteImages);
        Assert.Contains("img-src data: http: https:;", allowed.Html, StringComparison.Ordinal);
        Assert.Contains("src=\"https://cdn.example/pic.png\"", allowed.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("url(https://cdn.example/bg.png)", allowed.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("name=\"viewport\"", allowed.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("color-scheme: light", allowed.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("target=\"_blank\"", allowed.Html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SanitizeForWebEngine_UnwrapsFormTagsWithoutDroppingInnerText()
    {
        const string html = """
            <html><body>
              <form action="https://evil.test/submit">
                <p>Your monthly balance is $142.00 due Jan 1.</p>
                <input type="text" name="cc" />
              </form>
            </body></html>
            """;

        var result = HtmlEmailSanitizer.SanitizeForWebEngine(html, allowRemoteImages: false);
        Assert.DoesNotContain("<form", result.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<input", result.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Your monthly balance is $142.00 due Jan 1.", result.Html, StringComparison.Ordinal);
    }

    [Fact]
    public void SanitizeAndParse_TableBulletLists_MarkOnlyMarkerAndIconColumnsShrinkToFit()
    {
        const string html = """
            <html>
              <body>
                <table cellpadding="0" cellspacing="0" border="0" width="100%">
                  <tr>
                    <td style="padding-right:8px;vertical-align:top;"><p>&bull;</p></td>
                    <td><p>Your new cycle will begin on <strong>January 4, 2027</strong>.</p></td>
                  </tr>
                  <tr>
                    <td><p>1.</p></td>
                    <td><p>First numbered step with details.</p></td>
                  </tr>
                  <tr>
                    <td><p>2.</p></td>
                    <td><p>Second numbered step with details.</p></td>
                  </tr>
                  <tr>
                    <td><img src="https://cdn.example/check.png" alt="Check" width="20" height="20" /></td>
                    <td><p>Icon bullet item text that should expand across the row.</p></td>
                  </tr>
                </table>
              </body>
            </html>
            """;

        var sanitized = new HtmlEmailSanitizer().Sanitize(html, allowRemoteImages: true);
        var nodes = HtmlEmailDocumentParser.Parse(sanitized.Html);
        var table = Assert.Single(Flatten<HtmlTableNode>(nodes));

        Assert.False(table.IsDataTable);
        Assert.False(table.IsCompactInlineRow);
        Assert.Equal(4, table.Rows.Count);
        foreach (var row in table.Rows)
        {
            Assert.Equal(2, row.Cells.Count);
            Assert.True(row.Cells[0].ShrinkToFit);
            Assert.False(row.Cells[1].ShrinkToFit);
        }
    }

    [Fact]
    public void SanitizeAndParse_HeaderOnlyNavBarAndPresentationTable_AreLayoutTablesNotDataTables()
    {
        const string navHtml = """
            <html>
              <head>
                <style>
                  th { font-weight: normal; }
                </style>
              </head>
              <body>
                <table align="center" cellpadding="0" cellspacing="0" border="0">
                  <tr>
                    <th><p><a href="https://example.org/dashboard">Dashboard</a></p></th>
                    <th><p>|</p></th>
                    <th><p><a href="https://example.org/help">Help Center</a></p></th>
                    <th><p>|</p></th>
                    <th><p><a href="https://example.org/chat">Chat</a></p></th>
                  </tr>
                </table>
                <table role="presentation" border="0" cellpadding="0" cellspacing="0">
                  <tr>
                    <th><p>Left column copy</p></th>
                    <td><p>Right column copy</p></td>
                  </tr>
                </table>
              </body>
            </html>
            """;

        var sanitized = new HtmlEmailSanitizer().Sanitize(navHtml, allowRemoteImages: true);
        var nodes = HtmlEmailDocumentParser.Parse(sanitized.Html);
        var tables = Flatten<HtmlTableNode>(nodes).ToList();
        Assert.Equal(2, tables.Count);

        var navTable = tables[0];
        Assert.False(navTable.IsDataTable);
        Assert.True(navTable.IsCompactInlineRow);
        _ = Assert.Single(navTable.Rows);
        Assert.Equal(5, navTable.Rows[0].Cells.Count);
        Assert.All(navTable.Rows[0].Cells, cell =>
        {
            Assert.False(cell.IsHeader);
            Assert.True(cell.ShrinkToFit);
            Assert.False(cell.Style.Bold);
        });

        var presentationTable = tables[1];
        Assert.False(presentationTable.IsDataTable);
        Assert.All(presentationTable.Rows[0].Cells, cell => Assert.False(cell.IsHeader));
    }

    [Fact]
    public void SanitizeAndParse_LinkTextDecorationNoneTextTransformAndCenteredCtaButton()
    {
        const string html = """
            <html>
              <body>
                <p>Regular <a href="https://example.org/regular">underlined link</a>.</p>
                <table width="600" align="center" cellpadding="0" cellspacing="0" border="0">
                  <tr>
                    <td style="text-align:center;">
                      <table align="center" cellpadding="0" cellspacing="0" border="0" style="background-color:#1D5FF6;border-radius:5px;">
                        <tr>
                          <td style="padding:16px 32px;text-align:center;font-weight:bold;text-transform:uppercase;">
                            <a href="https://example.org/line" style="color:#ffffff;text-decoration:none;text-transform:uppercase;">go to my line</a>
                          </td>
                        </tr>
                      </table>
                    </td>
                  </tr>
                </table>
              </body>
            </html>
            """;

        var sanitized = new HtmlEmailSanitizer().Sanitize(html, allowRemoteImages: true);
        var nodes = HtmlEmailDocumentParser.Parse(sanitized.Html);
        var links = Flatten<HtmlLinkNode>(nodes).ToList();
        Assert.Equal(2, links.Count);

        var regularLink = links.Single(l => l.Href == "https://example.org/regular");
        Assert.True(regularLink.Style.Underline);
        Assert.False(regularLink.Style.UnderlineNone);

        var ctaLink = links.Single(l => l.Href == "https://example.org/line");
        Assert.False(ctaLink.Style.Underline);
        Assert.True(ctaLink.Style.UnderlineNone);
        Assert.Equal("uppercase", ctaLink.Style.TextTransform);

        var ctaBox = Flatten<HtmlContainerNode>(nodes).FirstOrDefault(c => c.Style.ShrinkBox);
        Assert.NotNull(ctaBox);
        Assert.True(ctaBox!.Style.CenterBox);
        Assert.Equal("rgba(29, 95, 246, 1)", ctaBox.Style.BackgroundColor);
    }

    [Fact]
    public async Task FastmailAndGmailProviders_PreserveBodyHtml()
    {
        var fmSecrets = new InMemorySecretStore();
        await fmSecrets.SetAsync("fm1:api_token", "tok");
        var fmHandler = new MockHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get)
            {
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """
                    {
                      "apiUrl": "https://api.fastmail.test/jmap/api/",
                      "primaryAccounts": { "urn:ietf:params:jmap:mail": "u1" }
                    }
                    """);
            }

            string body = req.Content is null ? string.Empty : req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            var doc = JsonNode.Parse(body)!.AsObject();
            var responses = new JsonArray();
            foreach (var call in doc["methodCalls"]!.AsArray())
            {
                var c = call!.AsArray();
                string name = c[0]!.GetValue<string>();
                string callId = c[2]!.GetValue<string>();
                if (name == "Mailbox/get")
                {
                    responses.Add(new JsonArray(name, JsonNode.Parse("""{ "list": [{ "id": "mb_inbox", "name": "Inbox", "role": "inbox" }] }"""), callId));
                }
                else if (name == "Email/query")
                {
                    responses.Add(new JsonArray(name, JsonNode.Parse("""{ "ids": ["e1"], "queryState": "s1" }"""), callId));
                }
                else if (name == "Email/get")
                {
                    responses.Add(new JsonArray(name, JsonNode.Parse("""
                    { "list": [{
                        "id": "e1", "threadId": "t1", "subject": "HTML",
                        "from": [{ "name": "A", "email": "a@example.org" }],
                        "mailboxIds": { "mb_inbox": true },
                        "receivedAt": "2026-12-20T12:00:00Z",
                        "textBody": [{ "partId": "p1" }],
                        "htmlBody": [{ "partId": "p2" }],
                        "bodyValues": {
                          "p1": { "value": "Plain body" },
                          "p2": { "value": "<h1>HTML body</h1>" }
                        }
                    }]}
                    """), callId));
                }
                else if (name == "Thread/get")
                {
                    responses.Add(new JsonArray(name, JsonNode.Parse("""{ "list": [{ "id": "t1", "emailIds": ["e1"] }] }"""), callId));
                }
            }
            return MockHttpMessageHandler.JsonResponse(new JsonObject { ["methodResponses"] = responses }.ToJsonString());
        });

        using var fmHttp = new HttpClient(fmHandler);
        var fm = new FastmailJmapProvider(fmHttp, fmSecrets);
        var now = DateTimeOffset.UtcNow;
        var fmSync = await fm.SyncAsync(
            new AccountRecord("fm1", "maya@fastmail.example", "Maya", "fastmail_jmap", "https://api.fastmail.test/jmap/session", null, true, now, now, SupportsJmap: true),
            null);
        Assert.Equal("<h1>HTML body</h1>", Assert.Single(fmSync.Messages).BodyHtml);

        var gmSecrets = new InMemorySecretStore();
        await gmSecrets.SetAsync("gm1:oauth_access_token", "gm-token");
        string htmlB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("<p><b>Gmail HTML</b></p>")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        string plainB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("Gmail plain")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var gmHandler = new MockHttpMessageHandler((req, _) =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/labels", StringComparison.Ordinal))
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"labels":[{"id":"INBOX","name":"INBOX"}]}""");
            if (path.EndsWith("/messages", StringComparison.Ordinal) && req.Method == HttpMethod.Get)
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"messages":[{"id":"m1","threadId":"th1"}],"historyId":"200"}""");
            return path.EndsWith("/messages/m1", StringComparison.Ordinal)
                ? MockHttpMessageHandler.JsonResponse($$"""
                {
                  "id":"m1","threadId":"th1","snippet":"Gmail plain","internalDate":"1734700000000",
                  "labelIds":["INBOX"],
                  "payload":{
                    "headers":[{"name":"From","value":"A <a@example.org>"},{"name":"Subject","value":"Hi"}],
                    "mimeType":"multipart/alternative",
                    "parts":[
                      {"mimeType":"text/plain","body":{"data":"{{plainB64}}"} },
                      {"mimeType":"text/html","body":{"data":"{{htmlB64}}"} }
                    ]
                  }
                }
                """)
                : MockHttpMessageHandler.JsonResponse("{}", HttpStatusCode.NotFound);
        });
        using var gmHttp = new HttpClient(gmHandler);
        var gm = new GmailApiProvider(gmHttp, gmSecrets, "https://gmail.test/gmail/v1");
        var gmSync = await gm.SyncAsync(
            new AccountRecord("gm1", "maya@gmail.example", "Maya", "gmail_oauth", null, null, true, now, now),
            null);
        Assert.Equal("<p><b>Gmail HTML</b></p>", Assert.Single(gmSync.Messages).BodyHtml);
    }

    static IEnumerable<T> Flatten<T>(IEnumerable<HtmlEmailNode> nodes) where T : HtmlEmailNode
    {
        foreach (var n in nodes)
        {
            if (n is T match)
                yield return match;
            var children = n switch
            {
                HtmlContainerNode c => c.Children,
                HtmlHeadingNode h => h.Children,
                HtmlParagraphNode p => p.Children,
                HtmlLinkNode l => l.Children,
                HtmlListNode list => list.Items,
                HtmlListItemNode li => li.Children,
                HtmlBlockquoteNode bq => bq.Children,
                HtmlTableNode t => t.Rows.SelectMany(r => r.Cells).SelectMany(c => c.Children),
                _ => null
            };
            if (children is not null)
            {
                foreach (var childMatch in Flatten<T>(children))
                    yield return childMatch;
            }
        }
    }
}
