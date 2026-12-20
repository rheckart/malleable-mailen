using Mailien.AI;
using Mailien.Data;
using Mailien.Domain.Contracts;
using Mailien.Intelligence;
using Mailien.Providers;
using Mailien.Query;
using Mailien.UI.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Mailien.Desktop;

public interface IMcpStdioRunner
{
    Task<int> RunAsync(TextReader input, TextWriter output, CancellationToken ct = default);
}

public sealed class DelegateMcpStdioRunner : IMcpStdioRunner
{
    private readonly Func<TextReader, TextWriter, CancellationToken, Task<int>> _handler;

    public DelegateMcpStdioRunner(Func<TextReader, TextWriter, CancellationToken, Task<int>> handler)
    {
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
    }

    public Task<int> RunAsync(TextReader input, TextWriter output, CancellationToken ct = default) =>
        _handler(input, output, ct);
}

public sealed class DefaultMcpStdioRunner : IMcpStdioRunner
{
    public async Task<int> RunAsync(TextReader input, TextWriter output, CancellationToken ct = default)
    {
        await output.WriteLineAsync(
            """{"jsonrpc":"2.0","error":{"code":-32000,"message":"MCP transport not registered in standalone desktop build."},"id":null}""");
        await output.FlushAsync(ct);
        return 1;
    }
}

public sealed record DesktopLaunchOptions(bool Demo, bool Mcp, bool Background)
{
    public static DesktopLaunchOptions ParseArgs(string[] args)
    {
        bool demo = false;
        bool mcp = false;
        bool background = false;
        foreach (var arg in args)
        {
            if (string.Equals(arg, "--demo", StringComparison.OrdinalIgnoreCase))
                demo = true;
            else if (string.Equals(arg, "--mcp", StringComparison.OrdinalIgnoreCase))
                mcp = true;
            else if (string.Equals(arg, "--background", StringComparison.OrdinalIgnoreCase))
                background = true;
        }
        return new DesktopLaunchOptions(demo, mcp, background);
    }

    public static string[] FilterOutMailienFlags(string[] args) =>
        args.Where(arg =>
                !string.Equals(arg, "--demo", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(arg, "--mcp", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(arg, "--background", StringComparison.OrdinalIgnoreCase))
            .ToArray();
}

public static class DesktopCoreServices
{
    public static string ResolveDatabasePath(DesktopLaunchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Demo)
            return ":memory:";

        var xdgData = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var baseDir = !string.IsNullOrWhiteSpace(xdgData)
            ? xdgData
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "mailien");

        var mailienDir = !string.IsNullOrWhiteSpace(xdgData) ? Path.Combine(baseDir, "mailien") : baseDir;
        Directory.CreateDirectory(mailienDir);
        return Path.Combine(mailienDir, "mailien.db");
    }

    public static void RegisterCoreServices(IServiceCollection services, DesktopLaunchOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        services.AddSingleton(options);
        services.TryAddSingleton(_ => new LocalDbStore(ResolveDatabasePath(options)));
        services.TryAddSingleton<ILocalStore>(sp => sp.GetRequiredService<LocalDbStore>());
        services.TryAddSingleton<IQueryEngine>(sp => new ReactiveQueryService(sp.GetRequiredService<LocalDbStore>()));
        services.TryAddSingleton<ISecretStore>(_ => new LinuxSecretServiceStore(new InMemorySecretStore()));
        services.TryAddSingleton<ConfigurableChatClient>();
        services.TryAddSingleton<IChatClient>(sp => sp.GetRequiredService<ConfigurableChatClient>());
        services.TryAddSingleton(sp => new ScamShieldAiAnalyzer(sp.GetRequiredService<IChatClient>()));
        services.TryAddSingleton<IHtmlEmailSanitizer, HtmlEmailSanitizer>();
        services.TryAddSingleton<IDomainIntelChecker>(sp => new DomainIntelChecker(sp.GetRequiredService<ILocalStore>(), new HttpClient()));
        services.TryAddSingleton<IScamShieldEngine>(sp => new ScamShieldEngine(
            sp.GetRequiredService<ILocalStore>(),
            sp.GetRequiredService<IDomainIntelChecker>(),
            sp.GetRequiredService<ScamShieldAiAnalyzer>()));
        services.TryAddSingleton<LensRuntime>();
        services.TryAddSingleton<ILensRuntime>(sp => sp.GetRequiredService<LensRuntime>());

        services.TryAddSingleton(_ => CreateProviderHttpClient());
        services.TryAddSingleton(sp => new FastmailJmapProvider(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ISecretStore>()));
        services.TryAddSingleton(sp => new GmailApiProvider(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ISecretStore>()));
        services.TryAddSingleton(sp => new ImapSmtpProvider(sp.GetRequiredService<ISecretStore>()));
        services.TryAddSingleton(sp => new CalDavProvider(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ISecretStore>()));
        services.TryAddSingleton(sp => new GoogleCalendarProvider(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ISecretStore>()));
        services.TryAddSingleton(sp => new CardDavProvider(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ISecretStore>()));
        services.TryAddSingleton(sp => new GoogleContactsProvider(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ISecretStore>()));

        if (!services.Any(d => d.ServiceType == typeof(IMailProvider)))
        {
            services.AddSingleton<IMailProvider>(sp => sp.GetRequiredService<FastmailJmapProvider>());
            services.AddSingleton<IMailProvider>(sp => sp.GetRequiredService<GmailApiProvider>());
            services.AddSingleton<IMailProvider>(sp => sp.GetRequiredService<ImapSmtpProvider>());
        }

        if (!services.Any(d => d.ServiceType == typeof(ICalendarProvider)))
        {
            services.AddSingleton<ICalendarProvider>(sp => sp.GetRequiredService<CalDavProvider>());
            services.AddSingleton<ICalendarProvider>(sp => sp.GetRequiredService<GoogleCalendarProvider>());
        }

        if (!services.Any(d => d.ServiceType == typeof(IContactsProvider)))
        {
            services.AddSingleton<IContactsProvider>(sp => sp.GetRequiredService<CardDavProvider>());
            services.AddSingleton<IContactsProvider>(sp => sp.GetRequiredService<GoogleContactsProvider>());
        }

        services.TryAddSingleton(sp => new SyncEngine(
            sp.GetRequiredService<ILocalStore>(),
            sp.GetServices<IMailProvider>(),
            calendarProviders: sp.GetServices<ICalendarProvider>(),
            contactsProviders: sp.GetServices<IContactsProvider>(),
            secrets: sp.GetRequiredService<ISecretStore>()));
        services.TryAddSingleton<ISyncEngine>(sp => sp.GetRequiredService<SyncEngine>());

        // Register WorkspaceStateService as singleton in the desktop root container (before AddMailienUiServices)
        // so DesktopCloudSyncService resolves cleanly even when scope validation is enabled.
        services.TryAddSingleton(_ => new StarterPackCatalog());
        services.TryAddSingleton(sp => new WorkspaceStateService(
            sp.GetService<StarterPackCatalog>(),
            sp.GetService<ILocalStore>()));
        services.TryAddSingleton(sp => new DesktopCloudSyncService(
            sp.GetRequiredService<LocalDbStore>(),
            sp.GetRequiredService<ISecretStore>(),
            sp.GetRequiredService<WorkspaceStateService>()));

        services.TryAddSingleton(sp => new LocalDesktopSettingsService(
            sp.GetRequiredService<LocalDbStore>(),
            sp.GetRequiredService<ISecretStore>(),
            sp.GetRequiredService<ConfigurableChatClient>(),
            sp.GetRequiredService<ISyncEngine>(),
            sp.GetRequiredService<DesktopCloudSyncService>()));
        services.TryAddSingleton<ISettingsService>(sp => sp.GetRequiredService<LocalDesktopSettingsService>());
        services.TryAddSingleton<IMailienUiDataAdapter, LocalCoreUiDataAdapter>();
        services.AddMailienUiServices();
        services.TryAddSingleton<IMcpStdioRunner, LocalCoreMcpStdioRunner>();
        services.TryAddSingleton<OmarchyThemeWatcher>();
        services.TryAddSingleton<LinuxDesktopBridge>();
    }

    private static HttpClient CreateProviderHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mailien/1.0");
        return client;
    }
}
