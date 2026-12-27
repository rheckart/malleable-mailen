using System;
using System.IO;
using AwAUI.Graphics;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.Shadcn;
using AwAUI.UI;
using Mailien.Desktop.Components;

namespace Mailien.Desktop;

public static class MailienAppIcon
{
    public const string ResourceName = "Mailien.Desktop.Assets.mailien-icon.png";

    static readonly Lazy<byte[]?> IconBytes = new(LoadEmbeddedBytes);
    static readonly Lazy<ImageSource?> CachedTopbarSource = new(() =>
    {
        byte[]? bytes = IconBytes.Value;
        return bytes is { Length: > 0 } ? ImageSource.FromBytes(bytes, "mailien-app-icon") : null;
    });

    public static ImageSource? TopbarImageSource => CachedTopbarSource.Value;

    public static Bitmap? LoadWindowBitmap()
    {
        byte[]? bytes = IconBytes.Value;
        if (bytes is not { Length: > 0 })
            return null;

        try
        {
            return ImageDecoder.Decode(bytes);
        }
        catch
        {
            return null;
        }
    }

    static byte[]? LoadEmbeddedBytes()
    {
        using var stream = typeof(MailienAppIcon).Assembly.GetManifestResourceStream(ResourceName);
        if (stream is null)
            return null;
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }
}

public sealed partial class MailienBrandIcon : Component
{
    protected override Node Build()
    {
        var src = MailienAppIcon.TopbarImageSource;
        return src is null
            ? new Div()
            : new Image
        {
            Source = src,
            Alt = "Mailien",
            Class = "mln-aw-brand-icon"
        };
    }
}

public sealed class MailienAwAuiApp(MailienAwAuiHost host) : Application
{
    readonly MailienAwAuiHost host = host;

    public override void Initialize() => ShadcnTheme.Register();

    public override void OnFrameworkInitializationCompleted()
    {
        switch (Lifetime)
        {
            case DesktopApplicationLifetime desktop:
                desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
                desktop.MainWindow = new Window(new WindowOptions
                {
                    Title = this.host.Options.Demo ? "Mailien — AwAUI (Demo)" : "Mailien — AwAUI",
                    AppId = "mailien",
                    Icon = MailienAppIcon.LoadWindowBitmap(),
                    Size = new AwAUI.Size(1340, 860)
                })
                {
                    Content = Context.Provide(this.host, new MailienShell())
                };
                break;

            case SingleViewApplicationLifetime singleView:
                singleView.MainView = Context.Provide(this.host, new MailienShell());
                break;
            default:
                break;
        }
    }
}
