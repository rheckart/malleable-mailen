using Mailien.Data;
using Mailien.Desktop;
using Mailien.Domain.Contracts;
using Mailien.UI.Services;

namespace Mailien.Mobile;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        _ = builder.UseMauiApp<App>();

        string dataDir = FileSystem.AppDataDirectory;
        _ = Directory.CreateDirectory(dataDir);
        string dbPath = Path.Combine(dataDir, "mailien.db");
        string packsDir = Path.Combine(dataDir, "packs");
        _ = Directory.CreateDirectory(packsDir);

        // Register mobile-specific SQLite location, Android Keystore / iOS Keychain secret store,
        // and user packs directory before DesktopCoreServices wires all shared mail/sync/AI services.
        _ = builder.Services.AddSingleton(_ => new LocalDbStore(dbPath));
        _ = builder.Services.AddSingleton<ISecretStore, MauiSecureSecretStore>();
        _ = builder.Services.AddSingleton(_ => new StarterPackCatalog(packsDir));

        DesktopCoreServices.RegisterCoreServices(
            builder.Services,
            new DesktopLaunchOptions(Demo: false, Mcp: false, Background: false));

        _ = builder.Services.AddMauiBlazorWebView();

        return builder.Build();
    }
}
