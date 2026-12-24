using System;
using System.Threading;
using System.Threading.Tasks;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Shadcn;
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
    public void Dispose()
    {
        Page.Dispose();
    }
}

/// <summary>
/// Thread-safe, bounded renderer wrapping <see cref="StarlingEngine"/> to lay out and
/// rasterize CSP-sandboxed email HTML into AwAUI bitmaps with link hit-testing.
/// </summary>
public sealed class StarlingEmailRenderer : IDisposable
{
    private readonly StarlingEngine _engine;
    private readonly ServiceProvider? _ownedProvider;
    private readonly SemaphoreSlim _concurrency = new(2, 2);

    public StarlingEmailRenderer(StarlingEngine? engine = null)
    {
        if (engine is not null)
        {
            _engine = engine;
        }
        else
        {
            var services = new ServiceCollection();
            services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
            services.AddStarlingEngine();
            _ownedProvider = services.BuildServiceProvider();
            _engine = _ownedProvider.GetRequiredService<StarlingEngine>();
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

        var docHtml = rawOrSanitizedHtml.Contains("http-equiv=\"Content-Security-Policy\"", StringComparison.OrdinalIgnoreCase)
            ? rawOrSanitizedHtml
            : HtmlEmailSanitizer.SanitizeForWebEngine(rawOrSanitizedHtml, allowRemoteImages).Html;

        if (string.IsNullOrWhiteSpace(docHtml))
            return (null, "Sanitized HTML document is empty.");

        var dataUrl = $"data:text/html;charset=utf-8,{Uri.EscapeDataString(docHtml)}";
        var width = Math.Clamp(viewportWidth, 360, 1200);
        var opts = new StarlingRenderOptions(new ViewportSize(width, 900), 16f)
        {
            PreferredColorScheme = paperSurface ? ColorScheme.Light : ColorScheme.Dark,
            DeviceScaleFactor = 1.0
        };

        await _concurrency.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(async () =>
            {
                LaidOutPage? page = null;
                try
                {
                    var layoutResult = await _engine.LayoutPageAsync(dataUrl, opts, ct).ConfigureAwait(false);
                    if (!layoutResult.IsOk)
                        return (null, layoutResult.Error?.ToString() ?? "Starling layout failed.");

                    page = layoutResult.Value;
                    if (page is null)
                        return (null, "Starling returned an empty page.");

                    var measured = Math.Max(page.DocumentHeight, page.Root.Frame.Height);
                    var fullHeight = (int)Math.Ceiling(Math.Clamp(measured + 16.0, 120.0, 8192.0));
                    if (fullHeight != opts.Viewport.Height)
                    {
                        var relaid = _engine.RelayoutPage(page, opts with { Viewport = new ViewportSize(width, fullHeight) });
                        if (!ReferenceEquals(relaid, page))
                        {
                            page.Dispose();
                            page = relaid;
                        }
                    }

                    using var rendered = _engine.RenderViewport(page, 1f, null);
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
            _concurrency.Release();
        }
    }

    public static string? HitTestLinkHref(LaidOutPage page, double docX, double docY)
    {
        var hit = BoxHitTester.HitTest(page.Root, docX, docY);
        var href = hit.LinkAnchor?.GetAttribute("href");
        return string.IsNullOrWhiteSpace(href) ? null : href;
    }

    public void Dispose()
    {
        _concurrency.Dispose();
        _ownedProvider?.Dispose();
    }
}

public sealed class StarlingEmailView : Component
{
    private StarlingRenderedDocument? _rendered;
    private CancellationTokenSource? _cts;
    private int _generation;
    private bool _loading;
    private bool _unmounted;
    private string? _error;
    private string? _hoveredHref;

    public string Html { get; set; } = string.Empty;
    public string FallbackNativeHtml { get; set; } = string.Empty;
    public bool AllowRemoteImages { get; set; }
    public bool PaperSurface { get; set; } = true;
    public StarlingEmailRenderer? Renderer { get; set; }
    public EmailImageLoader? FallbackImageLoader { get; set; }
    public Action<string>? OnOpenLink { get; set; }

    protected override void OnMount()
    {
        StartRender();
    }

    protected override void OnUnmount()
    {
        _unmounted = true;
        CancelAndDisposeRender();
    }

    protected override bool PropsEqual(Component other)
    {
        if (other is not StarlingEmailView o)
            return false;
        return string.Equals(Html, o.Html, StringComparison.Ordinal)
               && AllowRemoteImages == o.AllowRemoteImages
               && PaperSurface == o.PaperSurface
               && ReferenceEquals(Renderer, o.Renderer);
    }

    protected override void AdoptProps(Component other)
    {
        if (other is not StarlingEmailView o)
            return;

        var needsRender = !string.Equals(Html, o.Html, StringComparison.Ordinal)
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

    private void StartRender()
    {
        CancelPending();
        var renderer = Renderer;
        if (renderer is null)
        {
            _error = "Starling renderer is not configured.";
            _loading = false;
            return;
        }

        var html = Html;
        var allowImages = AllowRemoteImages;
        var paper = PaperSurface;
        var cts = new CancellationTokenSource();
        _cts = cts;
        var gen = ++_generation;
        _loading = true;
        _error = null;
        _hoveredHref = null;

        _ = RenderCoreAsync(renderer, html, allowImages, paper, gen, cts);
    }

    private async Task RenderCoreAsync(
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
                if (_unmounted || gen != _generation || cts.IsCancellationRequested)
                {
                    doc?.Dispose();
                    return;
                }

                _rendered?.Dispose();
                _rendered = doc;
                _error = error;
                _loading = false;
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
                if (_unmounted || gen != _generation)
                    return;

                _error = ex.Message;
                _loading = false;
                Invalidate();
            });
        }
    }

    private void CancelPending()
    {
        if (_cts is { } old)
        {
            _cts = null;
            old.Cancel();
            old.Dispose();
        }
    }

    private void CancelAndDisposeRender()
    {
        CancelPending();
        _rendered?.Dispose();
        _rendered = null;
    }

    protected override Node Build()
    {
        if (_error is not null)
        {
            return new Div
            {
                Class = "mln-aw-col",
                Children = new NodeList([
                    UiHelpers.Label($"Starling fallback: {_error}", "mln-aw-muted"),
                    new HtmlEmailView
                    {
                        Html = !string.IsNullOrWhiteSpace(FallbackNativeHtml) ? FallbackNativeHtml : Html,
                        PaperSurface = PaperSurface,
                        ImageLoader = FallbackImageLoader,
                        OnOpenLink = OnOpenLink
                    }
                ])
            };
        }

        var surfaceClass = PaperSurface ? "mln-aw-starling-surface" : "mln-aw-starling-surface dark";
        if (_rendered is null)
        {
            return new Div
            {
                Class = surfaceClass,
                Children = new NodeList([
                    new Div
                    {
                        Class = "mln-aw-empty",
                        Children = new NodeList([new UIText(_loading ? "Rendering with Starling..." : "Preparing email view...")])
                    }
                ])
            };
        }

        var doc = _rendered;
        var hasHoveredLink = !string.IsNullOrWhiteSpace(_hoveredHref);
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

        if (string.IsNullOrWhiteSpace(_hoveredHref))
        {
            return new Div
            {
                Class = surfaceClass,
                Children = new NodeList([img])
            };
        }

        return new Div
        {
            Class = surfaceClass,
            Children = new NodeList([
                img,
                new Div
                {
                    Class = "mln-aw-starling-statusbar",
                    Children = new NodeList([new UIText(_hoveredHref)])
                }
            ])
        };
    }

    private void HandleClick(PointerEvent e)
    {
        if (TryHitTestHref(e, out var href) && !string.IsNullOrWhiteSpace(href))
            OnOpenLink?.Invoke(href);
    }

    private void HandlePointerMove(PointerEvent e)
    {
        TryHitTestHref(e, out var href);
        if (!string.Equals(_hoveredHref, href, StringComparison.Ordinal))
        {
            _hoveredHref = href;
            Invalidate();
        }
    }

    private void ClearHoveredHref()
    {
        if (_hoveredHref is not null)
        {
            _hoveredHref = null;
            Invalidate();
        }
    }

    private bool TryHitTestHref(PointerEvent e, out string? href)
    {
        href = null;
        var doc = _rendered;
        var rect = e.CurrentTarget?.BoundingRect ?? default;
        if (doc is null || rect.Width <= 0 || rect.Height <= 0)
            return false;

        var docX = (e.Position.X - rect.X) * (doc.CssWidth / rect.Width);
        var docY = (e.Position.Y - rect.Y) * (doc.CssHeight / rect.Height);
        href = StarlingEmailRenderer.HitTestLinkHref(doc.Page, docX, docY);
        return true;
    }
}
