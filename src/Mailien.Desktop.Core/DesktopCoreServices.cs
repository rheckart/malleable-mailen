using System.Runtime.InteropServices;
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

public sealed class DelegateMcpStdioRunner(Func<TextReader, TextWriter, CancellationToken, Task<int>> handler) : IMcpStdioRunner
{
    readonly Func<TextReader, TextWriter, CancellationToken, Task<int>> handler = handler ?? throw new ArgumentNullException(nameof(handler));

    public Task<int> RunAsync(TextReader input, TextWriter output, CancellationToken ct = default) =>
        this.handler(input, output, ct);
}

public sealed class DefaultMcpStdioRunner : IMcpStdioRunner
{
    public async Task<int> RunAsync(TextReader input, TextWriter output, CancellationToken ct = default)
    {
        await output.WriteLineAsync(
            /*lang=json,strict*/
                                 """{"jsonrpc":"2.0","error":{"code":-32000,"message":"MCP transport not registered in standalone desktop build."},"id":null}""".AsMemory(),
            ct);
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
        foreach (string arg in args)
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
        [.. args.Where(arg =>
                !string.Equals(arg, "--demo", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(arg, "--mcp", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(arg, "--background", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(arg, "--gpu", StringComparison.OrdinalIgnoreCase))];
}

public static partial class DesktopCoreServices
{
    public static string ResolveDataDirectory(DesktopLaunchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        string? xdgData = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        string baseDir = !string.IsNullOrWhiteSpace(xdgData)
            ? xdgData
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "mailien");

        return !string.IsNullOrWhiteSpace(xdgData) ? Path.Combine(baseDir, "mailien") : baseDir;
    }

    public static string ResolveDatabasePath(DesktopLaunchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Demo)
            return ":memory:";

        string mailienDir = ResolveDataDirectory(options);
        _ = Directory.CreateDirectory(mailienDir);
        return Path.Combine(mailienDir, "mailien.db");
    }

    public static string? ResolveUserPacksDirectory(DesktopLaunchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Demo)
            return null;

        string packsDir = Path.Combine(ResolveDataDirectory(options), "packs");
        _ = Directory.CreateDirectory(packsDir);
        return packsDir;
    }

    [LibraryImport("libc", EntryPoint = "setenv", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int NativeSetEnv(string name, string value, int overwrite);

    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint NativeGetEuid();

    static void SetProcessEnvironmentVariable(string name, string value)
    {
        Environment.SetEnvironmentVariable(name, value);
        if (OperatingSystem.IsLinux())
        {
            try
            {
                _ = NativeSetEnv(name, value, 1);
            }
            catch (DllNotFoundException)
            {
            }
            catch (EntryPointNotFoundException)
            {
            }
        }
    }

    public static (string? WaylandDisplay, string? X11Display) ResolveLinuxDisplayFallbacks(
        string? currentWaylandDisplay,
        string? currentDisplay,
        string? xdgRuntimeDir,
        string x11SocketDir = "/tmp/.X11-unix")
    {
        string? waylandDisplay = null;
        if (string.IsNullOrWhiteSpace(currentWaylandDisplay) &&
            !string.IsNullOrWhiteSpace(xdgRuntimeDir) &&
            Directory.Exists(xdgRuntimeDir))
        {
            var waylandCandidates = Directory.EnumerateFileSystemEntries(xdgRuntimeDir, "wayland-*")
                .Where(entry =>
                {
                    if (Directory.Exists(entry))
                        return false;
                    string name = Path.GetFileName(entry);
                    return !name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase);
                })
                .Select(entry => (Name: Path.GetFileName(entry), HasLock: File.Exists($"{entry}.lock")))
                .OrderByDescending(c => c.HasLock)
                .ThenBy(c => c.Name, StringComparer.Ordinal)
                .ToList();

            if (waylandCandidates.Count > 0)
                waylandDisplay = waylandCandidates[0].Name;
        }

        string? x11Display = null;
        if (string.IsNullOrWhiteSpace(currentDisplay) &&
            !string.IsNullOrWhiteSpace(x11SocketDir) &&
            Directory.Exists(x11SocketDir))
        {
            var x11Displays = new List<int>();
            foreach (string entry in Directory.EnumerateFileSystemEntries(x11SocketDir, "X*"))
            {
                if (Directory.Exists(entry))
                    continue;
                string name = Path.GetFileName(entry);
                if (name.Length < 2 || name[0] != 'X')
                    continue;
                var suffix = name.AsSpan(1);
                bool allDigits = true;
                for (int i = 0; i < suffix.Length; i++)
                {
                    if (!char.IsAsciiDigit(suffix[i]))
                    {
                        allDigits = false;
                        break;
                    }
                }
                if (allDigits && int.TryParse(suffix, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int displayNum))
                    x11Displays.Add(displayNum);
            }

            if (x11Displays.Count > 0)
            {
                x11Displays.Sort();
                x11Display = $":{x11Displays[0]}";
            }
        }

        return (waylandDisplay, x11Display);
    }

    public static (string? Variable, string? Value) ResolveLinuxDisplayFallback(
        string? currentWaylandDisplay,
        string? currentDisplay,
        string? xdgRuntimeDir,
        string x11SocketDir = "/tmp/.X11-unix")
    {
        if (!string.IsNullOrWhiteSpace(currentWaylandDisplay) || !string.IsNullOrWhiteSpace(currentDisplay))
            return (null, null);

        var (waylandDisplay, x11Display) = ResolveLinuxDisplayFallbacks(
            currentWaylandDisplay,
            currentDisplay,
            xdgRuntimeDir,
            x11SocketDir);

        if (waylandDisplay is not null)
            return ("WAYLAND_DISPLAY", waylandDisplay);
        if (x11Display is not null)
            return ("DISPLAY", x11Display);
        return (null, null);
    }

    public static bool ShouldPreferSoftwareRendererOnLinux() =>
        OperatingSystem.IsLinux()
        && ShouldPreferSoftwareRendererOnLinux(Environment.GetEnvironmentVariable("AWAUI_RENDERER"));

    public static bool ShouldPreferSoftwareRendererOnLinux(
        string? explicitAwAuiRenderer,
        string drmClassDirectory = "/sys/class/drm",
        string moduleDirectory = "/sys/module") =>
        string.IsNullOrWhiteSpace(explicitAwAuiRenderer)
        && HasNvidiaLinuxGpu(drmClassDirectory, moduleDirectory);

    public static bool HasNvidiaLinuxGpu(
        string drmClassDirectory = "/sys/class/drm",
        string moduleDirectory = "/sys/module")
    {
        if (!string.IsNullOrWhiteSpace(drmClassDirectory) && Directory.Exists(drmClassDirectory))
        {
            try
            {
                foreach (string entry in Directory.EnumerateDirectories(drmClassDirectory, "card*"))
                {
                    string name = Path.GetFileName(entry);
                    if (name.Length < 5 || !IsCardDeviceDirectoryName(name))
                        continue;

                    string vendorPath = Path.Combine(entry, "device", "vendor");
                    if (!File.Exists(vendorPath))
                        continue;

                    string vendor = File.ReadAllText(vendorPath).Trim();
                    if (string.Equals(vendor, "0x10de", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        if (!string.IsNullOrWhiteSpace(moduleDirectory) && Directory.Exists(moduleDirectory))
        {
            if (Directory.Exists(Path.Combine(moduleDirectory, "nvidia"))
                || Directory.Exists(Path.Combine(moduleDirectory, "nvidia_drm"))
                || Directory.Exists(Path.Combine(moduleDirectory, "nouveau")))
            {
                return true;
            }
        }

        return false;
    }

    static bool IsCardDeviceDirectoryName(string name)
    {
        if (!name.StartsWith("card", StringComparison.Ordinal) || name.Length <= 4)
            return false;
        for (int i = 4; i < name.Length; i++)
        {
            if (!char.IsAsciiDigit(name[i]))
                return false;
        }
        return true;
    }

    public static bool EnsureLinuxDisplayEnvironment()
    {
        if (!OperatingSystem.IsLinux())
            return true;

        string? runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (string.IsNullOrWhiteSpace(runtimeDir))
        {
            try
            {
                string candidate = $"/run/user/{NativeGetEuid()}";
                if (Directory.Exists(candidate))
                {
                    runtimeDir = candidate;
                    SetProcessEnvironmentVariable("XDG_RUNTIME_DIR", runtimeDir);
                }
            }
            catch (DllNotFoundException)
            {
            }
            catch (EntryPointNotFoundException)
            {
            }
        }

        string? wayland = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
        string? display = Environment.GetEnvironmentVariable("DISPLAY");
        if (string.IsNullOrWhiteSpace(wayland) && string.IsNullOrWhiteSpace(display))
        {
            var (waylandFallback, x11Fallback) = ResolveLinuxDisplayFallbacks(wayland, display, runtimeDir);
            if (waylandFallback is not null)
                SetProcessEnvironmentVariable("WAYLAND_DISPLAY", waylandFallback);
            if (x11Fallback is not null)
                SetProcessEnvironmentVariable("DISPLAY", x11Fallback);
        }

        return !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) ||
               !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY"));
    }

    public static void RegisterCoreServices(IServiceCollection services, DesktopLaunchOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        _ = services.AddSingleton(options);
        services.TryAddSingleton(_ => new LocalDbStore(ResolveDatabasePath(options)));
        services.TryAddSingleton<ILocalStore>(sp => sp.GetRequiredService<LocalDbStore>());
        services.TryAddSingleton<IQueryEngine>(sp => new ReactiveQueryService(sp.GetRequiredService<LocalDbStore>()));
        services.TryAddSingleton<ISecretStore>(_ => options.Demo
            ? new InMemorySecretStore()
            : new LinuxSecretServiceStore(new InMemorySecretStore()));
        services.TryAddSingleton<ConfigurableChatClient>();
        services.TryAddSingleton<IChatClient>(sp => sp.GetRequiredService<ConfigurableChatClient>());
        services.TryAddSingleton<GeminiDecisionsKeyProvider>();
        services.TryAddSingleton<IGeminiDecisionsClient>(sp => new GeminiDecisionsClient(
            sp.GetRequiredService<HttpClient>(),
            () => sp.GetRequiredService<GeminiDecisionsKeyProvider>().GetEffectiveApiKey()));
        services.TryAddSingleton(sp => new TwoStageEmailLabelClassifier(
            sp.GetRequiredService<IGeminiDecisionsClient>(),
            sp.GetRequiredService<IChatClient>()));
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
        services.TryAddSingleton(sp => new CalDavProvider(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ISecretStore>(), sp.GetService<ILocalStore>()));
        services.TryAddSingleton(sp => new GoogleCalendarProvider(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ISecretStore>()));
        services.TryAddSingleton(sp => new CardDavProvider(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ISecretStore>(), sp.GetService<ILocalStore>()));
        services.TryAddSingleton(sp => new GoogleContactsProvider(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ISecretStore>()));

        if (!services.Any(d => d.ServiceType == typeof(IMailProvider)))
        {
            _ = services.AddSingleton<IMailProvider>(sp => sp.GetRequiredService<FastmailJmapProvider>());
            _ = services.AddSingleton<IMailProvider>(sp => sp.GetRequiredService<GmailApiProvider>());
            _ = services.AddSingleton<IMailProvider>(sp => sp.GetRequiredService<ImapSmtpProvider>());
        }

        if (!services.Any(d => d.ServiceType == typeof(ICalendarProvider)))
        {
            _ = services.AddSingleton<ICalendarProvider>(sp => sp.GetRequiredService<CalDavProvider>());
            _ = services.AddSingleton<ICalendarProvider>(sp => sp.GetRequiredService<GoogleCalendarProvider>());
        }

        if (!services.Any(d => d.ServiceType == typeof(IContactsProvider)))
        {
            _ = services.AddSingleton<IContactsProvider>(sp => sp.GetRequiredService<CardDavProvider>());
            _ = services.AddSingleton<IContactsProvider>(sp => sp.GetRequiredService<GoogleContactsProvider>());
        }

        services.TryAddSingleton(sp => new SyncEngine(
            sp.GetRequiredService<ILocalStore>(),
            sp.GetServices<IMailProvider>(),
            calendarProviders: sp.GetServices<ICalendarProvider>(),
            contactsProviders: sp.GetServices<IContactsProvider>(),
            secrets: sp.GetRequiredService<ISecretStore>()));
        services.TryAddSingleton<ISyncEngine>(sp => sp.GetRequiredService<SyncEngine>());
        services.TryAddSingleton(sp => new WorkspaceRuleExecutionEngine(
            sp.GetRequiredService<ILocalStore>(),
            sp.GetRequiredService<ISyncEngine>(),
            sp.GetRequiredService<TwoStageEmailLabelClassifier>()));

        // Register WorkspaceStateService as singleton in the desktop root container (before AddMailienUiServices)
        // so DesktopCloudSyncService resolves cleanly even when scope validation is enabled.
        services.TryAddSingleton(_ => new StarterPackCatalog(ResolveUserPacksDirectory(options)));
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
            sp.GetRequiredService<DesktopCloudSyncService>(),
            sp.GetRequiredService<WorkspaceRuleExecutionEngine>(),
            sp.GetRequiredService<WorkspaceStateService>(),
            sp.GetRequiredService<GeminiDecisionsKeyProvider>(),
            sp.GetRequiredService<DesktopLaunchOptions>()));
        services.TryAddSingleton<ISettingsService>(sp => sp.GetRequiredService<LocalDesktopSettingsService>());
        services.TryAddSingleton<IMailienUiDataAdapter, LocalCoreUiDataAdapter>();
        _ = services.AddMailienUiServices();
        services.TryAddSingleton<IMcpStdioRunner, LocalCoreMcpStdioRunner>();
        services.TryAddSingleton<OmarchyThemeWatcher>();
        services.TryAddSingleton<LinuxDesktopBridge>();
        services.TryAddSingleton<IDesktopNotificationSink>(sp => sp.GetRequiredService<LinuxDesktopBridge>());
        services.TryAddSingleton(sp => new DesktopNotificationCoordinator(
            sp.GetRequiredService<ILocalStore>(),
            sp.GetRequiredService<SyncEngine>(),
            sp.GetRequiredService<IDesktopNotificationSink>(),
            sp.GetRequiredService<IMailienUiDataAdapter>()));
    }

    static HttpClient CreateProviderHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = false
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mailien/1.0");
        return client;
    }
}
