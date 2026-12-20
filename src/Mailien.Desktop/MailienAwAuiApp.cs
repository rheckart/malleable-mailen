using AwAUI.Platform;
using AwAUI.Shadcn;
using AwAUI.UI;
using Mailien.Desktop.Components;

namespace Mailien.Desktop;

public sealed class MailienAwAuiApp : Application
{
    private readonly MailienAwAuiHost _host;

    public MailienAwAuiApp(MailienAwAuiHost host)
    {
        _host = host;
    }

    public override void Initialize()
    {
        ShadcnTheme.Register();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        switch (Lifetime)
        {
            case DesktopApplicationLifetime desktop:
                desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
                desktop.MainWindow = new Window(new WindowOptions
                {
                    Title = _host.Options.Demo ? "Mailien — AwAUI (Demo)" : "Mailien — AwAUI",
                    Size = new global::AwAUI.Size(1340, 860)
                })
                {
                    Content = Context.Provide(_host, new MailienShell())
                };
                break;

            case SingleViewApplicationLifetime singleView:
                singleView.MainView = Context.Provide(_host, new MailienShell());
                break;
        }
    }
}
