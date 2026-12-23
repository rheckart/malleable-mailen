using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Mailien.Domain;
using Mailien.Intelligence;
using Mailien.Providers;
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
        var combined = string.Concat(para.Children.Cast<HtmlTextRunNode>().Select(r => r.Text));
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
        Assert.Single(quotes, q => q.IsTopLevelQuote);
        Assert.Single(quotes, q => !q.IsTopLevelQuote);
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
        Assert.Single(images);
        Assert.Equal("Logo Light", images[0].Alt);
        Assert.Equal("https://cdn.example/light.png", images[0].Src);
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
    }

    [Fact]
    public async Task FastmailAndGmailProviders_PreserveBodyHtml()
    {
        var fmSecrets = new InMemorySecretStore();
        await fmSecrets.SetAsync("fm1:api_token", "tok");
        var fmHandler = new MockHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get)
                return MockHttpMessageHandler.JsonResponse("""
                    {
                      "apiUrl": "https://api.fastmail.test/jmap/api/",
                      "primaryAccounts": { "urn:ietf:params:jmap:mail": "u1" }
                    }
                    """);
            var body = req.Content is null ? string.Empty : req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            var doc = JsonNode.Parse(body)!.AsObject();
            var responses = new JsonArray();
            foreach (var call in doc["methodCalls"]!.AsArray())
            {
                var c = call!.AsArray();
                var name = c[0]!.GetValue<string>();
                var callId = c[2]!.GetValue<string>();
                if (name == "Mailbox/get")
                    responses.Add(new JsonArray(name, JsonNode.Parse("""{ "list": [{ "id": "mb_inbox", "name": "Inbox", "role": "inbox" }] }"""), callId));
                else if (name == "Email/query")
                    responses.Add(new JsonArray(name, JsonNode.Parse("""{ "ids": ["e1"], "queryState": "s1" }"""), callId));
                else if (name == "Email/get")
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
                else if (name == "Thread/get")
                    responses.Add(new JsonArray(name, JsonNode.Parse("""{ "list": [{ "id": "t1", "emailIds": ["e1"] }] }"""), callId));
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
        var htmlB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("<p><b>Gmail HTML</b></p>")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var plainB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("Gmail plain")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var gmHandler = new MockHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/labels"))
                return MockHttpMessageHandler.JsonResponse("""{"labels":[{"id":"INBOX","name":"INBOX"}]}""");
            if (path.EndsWith("/messages") && req.Method == HttpMethod.Get)
                return MockHttpMessageHandler.JsonResponse("""{"messages":[{"id":"m1","threadId":"th1"}],"historyId":"200"}""");
            if (path.EndsWith("/messages/m1"))
                return MockHttpMessageHandler.JsonResponse($$"""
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
                """);
            return MockHttpMessageHandler.JsonResponse("{}", HttpStatusCode.NotFound);
        });
        using var gmHttp = new HttpClient(gmHandler);
        var gm = new GmailApiProvider(gmHttp, gmSecrets, "https://gmail.test/gmail/v1");
        var gmSync = await gm.SyncAsync(
            new AccountRecord("gm1", "maya@gmail.example", "Maya", "gmail_oauth", null, null, true, now, now),
            null);
        Assert.Equal("<p><b>Gmail HTML</b></p>", Assert.Single(gmSync.Messages).BodyHtml);
    }

    private static IEnumerable<T> Flatten<T>(IEnumerable<HtmlEmailNode> nodes) where T : HtmlEmailNode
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
