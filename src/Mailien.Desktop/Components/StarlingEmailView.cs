using System;
using System.Threading;
using System.Threading.Tasks;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;
using Mailien.Intelligence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Css.Media;
using Starling.Engine;
using StarlingRenderOptions = Starling.Engine.RenderOptions;
using UIText = AwAUI.UI.Text;

namespace Mailien.Desktop.Components;

public sealed record StarlingRenderedDocument(
    LaidOutPage Page,
    ImageSource ImageSource,
    int CssWidth,
    int CssHeight) : IDisposable
{
    public void Dispose() => Page.Dispose();
}

/// <summary>
/// Thread-safe, bounded renderer wrapping <see cref="StarlingEngine"/> to lay out and
/// rasterize CSP-sandboxed email HTML into AwAUI bitmaps with link hit-testing.
/// </summary>
public sealed class StarlingEmailRenderer : IDisposable
{
    readonly StarlingEngine engine;
    readonly ServiceProvider? ownedProvider;
    readonly SemaphoreSlim concurrency = new(2, 2);

    public StarlingEmailRenderer(StarlingEngine? engine = null)
    {
        if (engine is not null)
        {
            this.engine = engine;
        }
        else
        {
            var services = new ServiceCollection();
            _ = services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
            _ = services.AddStarlingEngine();
            ownedProvider = services.BuildServiceProvider();
            this.engine = ownedProvider.GetRequiredService<StarlingEngine>();
        }
    }

    public async Task<(StarlingRenderedDocument? Document, string? Error)> RenderAsync(
        string rawOrSanitizedHtml,
        bool allowRemoteImages,
        bool paperSurface,
        int viewportWidth = 720,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawOrSanitizedHtml))
            return (null, "Empty HTML document.");

        string docHtml = rawOrSanitizedHtml.Contains("http-equiv=\"Content-Security-Policy\"", StringComparison.OrdinalIgnoreCase)
            ? rawOrSanitizedHtml
            : HtmlEmailSanitizer.SanitizeForWebEngine(rawOrSanitizedHtml, allowRemoteImages).Html;

        if (string.IsNullOrWhiteSpace(docHtml))
            return (null, "Sanitized HTML document is empty.");

        string dataUrl = $"data:text/html;charset=utf-8,{Uri.EscapeDataString(docHtml)}";
        int width = Math.Clamp(viewportWidth, 360, 1200);
        var opts = new StarlingRenderOptions(new ViewportSize(width, 900), 16f)
        {
            PreferredColorScheme = paperSurface ? ColorScheme.Light : ColorScheme.Dark,
            DeviceScaleFactor = 1.0
        };

        await concurrency.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(async () =>
            {
                LaidOutPage? page = null;
                try
                {
                    var layoutResult = await engine.LayoutPageAsync(dataUrl, opts, ct).ConfigureAwait(false);
                    if (!layoutResult.IsOk)
                        return (null, layoutResult.Error?.ToString() ?? "Starling layout failed.");

                    page = layoutResult.Value;
                    if (page is null)
                        return (null, "Starling returned an empty page.");

                    double measured = Math.Max(page.DocumentHeight, page.Root.Frame.Height);
                    int fullHeight = (int)Math.Ceiling(Math.Clamp(measured + 16.0, 120.0, 8192.0));
                    if (fullHeight != opts.Viewport.Height)
                    {
                        var relaid = engine.RelayoutPage(page, opts with { Viewport = new ViewportSize(width, fullHeight) });
                        if (!ReferenceEquals(relaid, page))
                        {
                            page.Dispose();
                            page = relaid;
                        }
                    }

                    using var rendered = engine.RenderViewport(page, 1f, null);
                    if (rendered.Width <= 0 || rendered.Height <= 0 || rendered.Rgba.Length == 0)
                    {
                        page.Dispose();
                        page = null;
                        return (null, "Starling returned an empty bitmap.");
                    }

                    var awBitmap = Bitmap.FromRgbaUnpremultiplied(
                        rendered.Rgba,
                        new PixelSize(rendered.Width, rendered.Height),
                        PixelFormat.Rgba8888);
                    var source = ImageSource.FromBitmap(awBitmap);

                    var doc = new StarlingRenderedDocument(page, source, width, fullHeight);
                    page = null;
                    return (doc, (string?)null);
                }
                catch (OperationCanceledException)
                {
                    page?.Dispose();
                    throw;
                }
                catch (Exception ex)
                {
                    page?.Dispose();
                    return ((StarlingRenderedDocument?)null, ex.Message);
                }
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _ = concurrency.Release();
        }
    }

    public static string? HitTestLinkHref(LaidOutPage page, double docX, double docY)
    {
        var hit = BoxHitTester.HitTest(page.Root, docX, docY);
        string? href = hit.LinkAnchor?.GetAttribute("href");
        return string.IsNullOrWhiteSpace(href) ? null : href;
    }

    public void Dispose()
    {
        concurrency.Dispose();
        ownedProvider?.Dispose();
    }
}

public sealed class StarlingEmailView : Component
{
    StarlingRenderedDocument? rendered;
    CancellationTokenSource? cts;
    int generation;
    bool loading;
    bool unmounted;
    string? error;
    string? hoveredHref;

    public string Html { get; set; } = string.Empty;
    public string FallbackNativeHtml { get; set; } = string.Empty;
    public bool AllowRemoteImages { get; set; }
    public bool PaperSurface { get; set; } = true;
    public StarlingEmailRenderer? Renderer { get; set; }
    public EmailImageLoader? FallbackImageLoader { get; set; }
    public Action<string>? OnOpenLink { get; set; }

    protected override void OnMount() => StartRender();

    protected override void OnUnmount()
    {
        unmounted = true;
        CancelAndDisposeRender();
    }

    protected override bool PropsEqual(Component other) => other is StarlingEmailView o
            && string.Equals(Html, o.Html, StringComparison.Ordinal)
            && AllowRemoteImages == o.AllowRemoteImages
            && PaperSurface == o.PaperSurface
            && ReferenceEquals(Renderer, o.Renderer);

    protected override void AdoptProps(Component other)
    {
        if (other is not StarlingEmailView o)
            return;

        bool needsRender = !string.Equals(Html, o.Html, StringComparison.Ordinal)
                          || AllowRemoteImages != o.AllowRemoteImages
                          || PaperSurface != o.PaperSurface
                          || !ReferenceEquals(Renderer, o.Renderer);

        Html = o.Html;
        FallbackNativeHtml = o.FallbackNativeHtml;
        AllowRemoteImages = o.AllowRemoteImages;
        PaperSurface = o.PaperSurface;
        Renderer = o.Renderer;
        FallbackImageLoader = o.FallbackImageLoader;
        OnOpenLink = o.OnOpenLink;

        if (needsRender)
            StartRender();
    }

    void StartRender()
    {
        CancelPending();
        var renderer = Renderer;
        if (renderer is null)
        {
            error = "Starling renderer is not configured.";
            loading = false;
            return;
        }

        string html = Html;
        bool allowImages = AllowRemoteImages;
        bool paper = PaperSurface;
        var cts = new CancellationTokenSource();
        this.cts = cts;
        int gen = ++generation;
        loading = true;
        error = null;
        hoveredHref = null;

        _ = RenderCoreAsync(renderer, html, allowImages, paper, gen, cts);
    }

    async Task RenderCoreAsync(
        StarlingEmailRenderer renderer,
        string html,
        bool allowImages,
        bool paper,
        int gen,
        CancellationTokenSource cts)
    {
        try
        {
            var (doc, error) = await renderer.RenderAsync(html, allowImages, paper, 720, cts.Token).ConfigureAwait(false);
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                if (unmounted || gen != generation || cts.IsCancellationRequested)
                {
                    doc?.Dispose();
                    return;
                }

                rendered?.Dispose();
                rendered = doc;
                this.error = error;
                loading = false;
                Invalidate();
            });
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer render or unmount.
        }
        catch (Exception ex)
        {
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                if (unmounted || gen != generation)
                    return;

                this.error = ex.Message;
                loading = false;
                Invalidate();
            });
        }
    }

    void CancelPending()
    {
        if (cts is { } old)
        {
            cts = null;
            old.Cancel();
            old.Dispose();
        }
    }

    void CancelAndDisposeRender()
    {
        CancelPending();
        rendered?.Dispose();
        rendered = null;
    }

    protected override Node Build()
    {
        if (error is not null)
        {
            return new Div
            {
                Class = "mln-aw-col",
                Children = [with([
                    UiHelpers.Label($"Starling fallback: {error}", "mln-aw-muted"),
                    new HtmlEmailView
                    {
                        Html = !string.IsNullOrWhiteSpace(FallbackNativeHtml) ? FallbackNativeHtml : Html,
                        PaperSurface = PaperSurface,
                        ImageLoader = FallbackImageLoader,
                        OnOpenLink = OnOpenLink
                    }
                ])]
            };
        }

        string surfaceClass = PaperSurface ? "mln-aw-starling-surface" : "mln-aw-starling-surface dark";
        if (rendered is null)
        {
            return new Div
            {
                Class = surfaceClass,
                Children = [with([
                    new Div
                    {
                        Class = "mln-aw-empty",
                        Children = [with([new UIText(loading ? "Rendering with Starling..." : "Preparing email view...")])]
                    }
                ])]
            };
        }

        var doc = rendered;
        bool hasHoveredLink = !string.IsNullOrWhiteSpace(hoveredHref);
        var img = new Image
        {
            Source = doc.ImageSource,
            Alt = "Rendered email",
            Class = hasHoveredLink ? "mln-aw-starling-img link-hover" : "mln-aw-starling-img",
            Style = $"width:100%;max-width:{doc.CssWidth}px;height:auto;flex-shrink:0;cursor:{(hasHoveredLink ? "pointer" : "default")};",
            OnClick = HandleClick,
            OnPointerMove = HandlePointerMove,
            OnPointerLeave = _ => ClearHoveredHref()
        };

        return string.IsNullOrWhiteSpace(hoveredHref)
            ? new Div
            {
                Class = surfaceClass,
                Children = [with([img])]
            }
            : new Div
        {
            Class = surfaceClass,
            Children = [with([
                img,
                new Div
                {
                    Class = "mln-aw-starling-statusbar",
                    Children = [with([new UIText(hoveredHref)])]
                }
            ])]
        };
    }

    void HandleClick(PointerEvent e)
    {
        if (TryHitTestHref(e, out string? href) && !string.IsNullOrWhiteSpace(href))
            OnOpenLink?.Invoke(href);
    }

    void HandlePointerMove(PointerEvent e)
    {
        _ = TryHitTestHref(e, out string? href);
        if (!string.Equals(hoveredHref, href, StringComparison.Ordinal))
        {
            hoveredHref = href;
            Invalidate();
        }
    }

    void ClearHoveredHref()
    {
        if (hoveredHref is not null)
        {
            hoveredHref = null;
            Invalidate();
        }
    }

    bool TryHitTestHref(PointerEvent e, out string? href)
    {
        href = null;
        var doc = rendered;
        var rect = e.CurrentTarget?.BoundingRect ?? default;
        if (doc is null || rect.Width <= 0 || rect.Height <= 0)
            return false;

        float docX = (e.Position.X - rect.X) * (doc.CssWidth / rect.Width);
        float docY = (e.Position.Y - rect.Y) * (doc.CssHeight / rect.Height);
        href = StarlingEmailRenderer.HitTestLinkHref(doc.Page, docX, docY);
        return true;
    }
}
