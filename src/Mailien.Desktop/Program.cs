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
using Photino.Blazor;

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
}

public static class Program
{
    public static Action<IServiceCollection>? AdditionalServiceConfigurator { get; set; }

    [STAThread]
    public static int Main(string[] args)
    {
        var options = DesktopLaunchOptions.ParseArgs(args);
        if (options.Mcp)
            return RunMcpModeAsync(options).GetAwaiter().GetResult();

        return RunDesktopMode(options);
    }

    private static string ResolveDatabasePath(DesktopLaunchOptions options)
    {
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

    private static void RegisterCoreServices(IServiceCollection services, DesktopLaunchOptions options)
    {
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
        services.TryAddSingleton<ISyncEngine>(sp => new SyncEngine(sp.GetRequiredService<ILocalStore>(), []));
        services.TryAddSingleton<LocalDesktopSettingsService>();
        services.TryAddSingleton<ISettingsService>(sp => sp.GetRequiredService<LocalDesktopSettingsService>());
        services.TryAddSingleton<IMailienUiDataAdapter, LocalCoreUiDataAdapter>();
        services.AddMailienUiServices();
        services.TryAddSingleton<IMcpStdioRunner, LocalCoreMcpStdioRunner>();
    }

    private static async Task<int> RunMcpModeAsync(DesktopLaunchOptions options)
    {
        var services = new ServiceCollection();
        RegisterCoreServices(services, options);
        AdditionalServiceConfigurator?.Invoke(services);

        await using var provider = services.BuildServiceProvider();
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        var runner = provider.GetRequiredService<IMcpStdioRunner>();
        return await runner.RunAsync(Console.In, Console.Out, cts.Token);
    }

    private static int RunDesktopMode(DesktopLaunchOptions options)
    {
        var appBuilder = PhotinoBlazorAppBuilder.CreateDefault(Array.Empty<string>());
        RegisterCoreServices(appBuilder.Services, options);
        appBuilder.Services.TryAddSingleton<OmarchyThemeWatcher>();
        appBuilder.Services.TryAddSingleton<LinuxDesktopBridge>();
        AdditionalServiceConfigurator?.Invoke(appBuilder.Services);

        appBuilder.RootComponents.Add<App>("#app");

        var app = appBuilder.Build();
        app.MainWindow
            .SetTitle(options.Demo ? "Mailien (Demo)" : "Mailien")
            .SetUseOsDefaultSize(false)
            .SetSize(1280, 820)
            .Center();
        app.MainWindow.ContextMenuEnabled = false;

        if (options.Background)
            app.MainWindow.SetMinimized(true);

        var settingsService = app.Services.GetRequiredService<LocalDesktopSettingsService>();
        settingsService.LoadAndApplySavedAiConfigAsync().GetAwaiter().GetResult();

        var themeWatcher = app.Services.GetRequiredService<OmarchyThemeWatcher>();
        var workspaceState = app.Services.GetRequiredService<WorkspaceStateService>();
        themeWatcher.AttachToWorkspace(workspaceState);

        var desktopBridge = app.Services.GetRequiredService<LinuxDesktopBridge>();
        _ = desktopBridge.TryConnectAsync();

        app.Run();
        return 0;
    }
}
